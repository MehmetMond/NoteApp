using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using NotizenWinUI.Models;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Delegate used by <see cref="OverviewCache"/> to paint a list of items onto the overview render target.
/// Parameters: <c>(ds, creator, items, worldToTarget, deviceScale, highQuality)</c>.
/// </summary>
public delegate void OverviewPaintItemsDelegate(
    CanvasDrawingSession ds,
    ICanvasResourceCreator creator,
    IReadOnlyList<CanvasItem> items,
    Matrix3x2 worldToTarget,
    float deviceScale,
    bool highQuality);

/// <summary>
/// Low-resolution whole-page GPU overview cache (<c>CanvasRenderTarget</c>) matching NoteApp v1.6.4's
/// <c>ov</c> (<c>OV_PX = 3_000_000</c>, <c>OV_DIM = 8192</c>, infinite reserve margin 400..1500).
/// Drawn underneath missing tiles during rapid pan/zoom so 50+ slide PDFs never flash blank white.
/// Supports zero-rebuild incremental stroke appending while writing and debounced idle rebuilds after edits.
/// </summary>
public sealed class OverviewCache : IDisposable
{
    public const double MaxOverviewPixels = 3_000_000.0;
    public const int MaxOverviewDim = 8192;
    public const float MinInfiniteReserve = 400f;
    public const float MaxInfiniteReserve = 1500f;
    public const float DinMargin = 24f;
    public const int InitialBuildDelayMs = 300;
    public const int EditRebuildDelayMs = 1200;

    private CanvasRenderTarget? _target;
    private CanvasDevice? _device;
    private WorldRect _worldBox = WorldRect.Empty;
    private float _scale;
    private string? _pageId;
    private IReadOnlyList<CanvasItem>? _snapshotItems;
    private int _snapshotCount;
    private bool _darkMode;
    private bool _cornellHidden;
    private bool _dirty = true;
    private CancellationTokenSource? _idleCts;
    private bool _disposed;

    public bool HasTarget => _target != null;
    public WorldRect WorldBounds => _worldBox;
    public float Scale => _scale;
    public bool IsDirty => _dirty;

    /// <summary>
    /// True when the overview is completely up to date with <paramref name="doc"/>'s current items and theme.
    /// </summary>
    public bool IsUpToDateFor(DocumentState doc)
    {
        if (_disposed || _target == null || _dirty)
            return false;

        string? pageId = doc.CurrentPage?.Id;
        bool corHidden = doc.CornellHideNotes && doc.Paper.IsCornell;
        return string.Equals(_pageId, pageId, StringComparison.Ordinal)
               && _darkMode == doc.DarkMode
               && _cornellHidden == corHidden
               && ReferenceEquals(_snapshotItems, doc.Items)
               && _snapshotCount == doc.Items.Count;
    }

    /// <summary>
    /// True when a drawable overview exists for the same page and theme (even if pending an idle refresh).
    /// </summary>
    public bool CanDrawFor(DocumentState doc)
    {
        if (_disposed || _target == null)
            return false;

        string? pageId = doc.CurrentPage?.Id;
        bool corHidden = doc.CornellHideNotes && doc.Paper.IsCornell;
        return string.Equals(_pageId, pageId, StringComparison.Ordinal)
               && _darkMode == doc.DarkMode
               && _cornellHidden == corHidden;
    }

    /// <summary>
    /// Marks the overview stale so the next idle cycle rebuilds it, while keeping the current bitmap
    /// visible underneath missing tiles in the meantime.
    /// </summary>
    public void MarkDirty()
    {
        _dirty = true;
    }

    /// <summary>
    /// Incrementally draws a newly committed stroke directly onto the existing overview target
    /// if it fits within <see cref="WorldBounds"/> (zero full rebuild during handwriting!).
    /// Returns <c>true</c> if appended cleanly; <c>false</c> if a full rebuild was marked dirty instead.
    /// </summary>
    public bool AppendStroke(
        ICanvasResourceCreator creator,
        DocumentState doc,
        StrokeItem stroke,
        OverviewPaintItemsDelegate paintItems)
    {
        ArgumentNullException.ThrowIfNull(stroke);
        return TryAppendItems(creator, doc, [stroke], paintItems);
    }

    /// <summary>
    /// Incrementally draws newly appended items onto the existing overview target if they fit within
    /// <see cref="WorldBounds"/> and do not disturb earlier Z-order layers.
    /// </summary>
    public bool TryAppendItems(
        ICanvasResourceCreator creator,
        DocumentState doc,
        IReadOnlyList<CanvasItem> addedItems,
        OverviewPaintItemsDelegate paintItems)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(addedItems);
        ArgumentNullException.ThrowIfNull(paintItems);

        if (_disposed || addedItems.Count == 0)
            return false;

        if (_target == null || _dirty || !CanDrawFor(doc) || !ReferenceEquals(_device, creator.Device))
        {
            _dirty = true;
            return false;
        }

        // Verify all added items fit strictly inside the cached overview bounds and don't insert under strokes (images/hl)
        for (int i = 0; i < addedItems.Count; i++)
        {
            CanvasItem item = addedItems[i];
            if (item is ImageItem)
            {
                _dirty = true;
                return false;
            }
            if (item is StrokeItem st && st.IsHighlighterStroke)
            {
                // Highlighters belong below regular pen strokes in Z-order; rebuild on idle for exact order
                _dirty = true;
                return false;
            }
            WorldRect b = item.Bounds;
            if (!b.IsEmpty && (b.Left < _worldBox.Left || b.Top < _worldBox.Top ||
                               b.Right > _worldBox.Right || b.Bottom > _worldBox.Bottom))
            {
                _dirty = true;
                return false;
            }
        }

        Matrix3x2 worldToOverview =
            Matrix3x2.CreateScale(_scale) *
            Matrix3x2.CreateTranslation(-_worldBox.Left * _scale, -_worldBox.Top * _scale);

        using (CanvasDrawingSession ds = _target.CreateDrawingSession())
        {
            ds.Antialiasing = CanvasAntialiasing.Antialiased;
            paintItems(ds, creator, addedItems, worldToOverview, _scale, highQuality: false);
        }

        _snapshotItems = doc.Items;
        _snapshotCount = doc.Items.Count;
        return true;
    }

    /// <summary>
    /// Rebuilds the entire overview <see cref="CanvasRenderTarget"/> immediately on the calling thread.
    /// </summary>
    public void RebuildNow(
        ICanvasResourceCreator creator,
        DocumentState doc,
        OverviewPaintItemsDelegate paintItems)
    {
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(doc);
        ArgumentNullException.ThrowIfNull(paintItems);

        if (_disposed)
            return;

        CancelPendingIdle();

        WorldRect contentBox = ComputeContentBox(doc.Items);
        if (contentBox.IsEmpty)
        {
            Drop();
            _pageId = doc.CurrentPage?.Id;
            _darkMode = doc.DarkMode;
            _cornellHidden = doc.CornellHideNotes && doc.Paper.IsCornell;
            _snapshotItems = doc.Items;
            _snapshotCount = doc.Items.Count;
            _dirty = false;
            return;
        }

        WorldRect box = ComputeOverviewWorldBox(contentBox, doc.Paper);
        float w = MathF.Max(1f, box.Width);
        float h = MathF.Max(1f, box.Height);

        double areaScale = Math.Sqrt(MaxOverviewPixels / ((double)w * h));
        float scale = MathF.Min(1f, MathF.Min((float)areaScale, MathF.Min(MaxOverviewDim / w, MaxOverviewDim / h)));
        scale = MathF.Max(scale, 0.001f);

        int pxW = Math.Clamp((int)MathF.Ceiling(w * scale - 1e-6f), 1, MaxOverviewDim);
        int pxH = Math.Clamp((int)MathF.Ceiling(h * scale - 1e-6f), 1, MaxOverviewDim);

        CanvasDevice device = creator.Device;
        var nextTarget = new CanvasRenderTarget(device, pxW, pxH, 96f);

        try
        {
            Matrix3x2 worldToOverview =
                Matrix3x2.CreateScale(scale) *
                Matrix3x2.CreateTranslation(-box.Left * scale, -box.Top * scale);

            using (CanvasDrawingSession ds = nextTarget.CreateDrawingSession())
            {
                ds.Clear(Color.FromArgb(0, 0, 0, 0));
                ds.Antialiasing = CanvasAntialiasing.Antialiased;
                paintItems(ds, creator, doc.Items, worldToOverview, scale, highQuality: false);
            }

            _target?.Dispose();
            _target = nextTarget;
            _device = device;
            _worldBox = box;
            _scale = scale;
            _pageId = doc.CurrentPage?.Id;
            _darkMode = doc.DarkMode;
            _cornellHidden = doc.CornellHideNotes && doc.Paper.IsCornell;
            _snapshotItems = doc.Items;
            _snapshotCount = doc.Items.Count;
            _dirty = false;
        }
        catch
        {
            nextTarget.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Schedules a debounced idle rebuild on <paramref name="dispatcher"/> matching NoteApp's
    /// <c>overviewCheck</c> (300 ms on new page, 1200 ms after edits). Re-defers if <paramref name="isBusy"/>
    /// reports an active gesture or stroke.
    /// </summary>
    public void ScheduleIdleRebuild(
        DispatcherQueue? dispatcher,
        Func<ICanvasResourceCreator?> creatorProvider,
        DocumentState doc,
        Func<bool> isBusy,
        OverviewPaintItemsDelegate paintItems,
        int? delayOverrideMs = null)
    {
        if (_disposed || IsUpToDateFor(doc))
            return;

        if (_idleCts != null)
            return; // Already scheduled

        bool samePage = _target != null && string.Equals(_pageId, doc.CurrentPage?.Id, StringComparison.Ordinal);
        int delayMs = delayOverrideMs ?? (samePage ? EditRebuildDelayMs : InitialBuildDelayMs);

        var cts = new CancellationTokenSource();
        _idleCts = cts;

        _ = Task.Delay(delayMs, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed)
                return;

            void RunOnUi()
            {
                if (_disposed || !ReferenceEquals(_idleCts, cts))
                    return;

                _idleCts = null;
                cts.Dispose();

                if (IsUpToDateFor(doc))
                    return;

                if (isBusy())
                {
                    ScheduleIdleRebuild(dispatcher, creatorProvider, doc, isBusy, paintItems, EditRebuildDelayMs);
                    return;
                }

                ICanvasResourceCreator? creator = creatorProvider();
                if (creator == null)
                    return;

                try
                {
                    RebuildNow(creator, doc, paintItems);
                }
                catch
                {
                    // Ignore transient device loss; next draw will recover
                    _dirty = true;
                }
            }

            if (dispatcher != null)
                dispatcher.TryEnqueue(RunOnUi);
            else
                RunOnUi();
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// Draws the overview bitmap in screen DIPs beneath missing tiles.
    /// </summary>
    public void Draw(
        CanvasDrawingSession ds,
        DocumentState doc,
        float viewportWidthDip,
        float viewportHeightDip)
    {
        if (!CanDrawFor(doc) || _target == null || _worldBox.IsEmpty)
            return;

        float zoom = doc.View.Zoom;
        float x = _worldBox.Left * zoom + doc.View.Tx;
        float y = _worldBox.Top * zoom + doc.View.Ty;
        float w = _worldBox.Width * zoom;
        float h = _worldBox.Height * zoom;

        if (w <= 0f || h <= 0f ||
            x > viewportWidthDip || y > viewportHeightDip ||
            x + w < 0f || y + h < 0f)
        {
            return;
        }

        var prev = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;
            ds.DrawImage(_target, new Rect(x, y, w, h), _target.Bounds, 1.0f, CanvasImageInterpolation.Linear);
        }
        finally
        {
            ds.Transform = prev;
        }
    }

    public static WorldRect ComputeOverviewWorldBox(WorldRect contentBox, PaperConfig paper)
    {
        if (paper.HasFixedPaper)
        {
            WorldRect first = paper.SheetRect(0);
            WorldRect last = paper.SheetRect(paper.EffectiveSheetCount - 1);
            return contentBox.Union(first).Union(last).Expand(DinMargin);
        }

        float reserve = Math.Clamp(MathF.Max(contentBox.Width, contentBox.Height) * 0.25f, MinInfiniteReserve, MaxInfiniteReserve);
        return contentBox.Expand(reserve);
    }

    private static WorldRect ComputeContentBox(IReadOnlyList<CanvasItem> items)
    {
        var box = WorldRect.Empty;
        for (int i = 0; i < items.Count; i++)
            box = box.Union(items[i].Bounds);
        return box;
    }

    public void Drop()
    {
        CancelPendingIdle();
        _target?.Dispose();
        _target = null;
        _device = null;
        _worldBox = WorldRect.Empty;
        _scale = 0f;
        _snapshotItems = null;
        _snapshotCount = 0;
        _dirty = true;
    }

    public void OnDeviceChanged()
    {
        Drop();
    }

    private void CancelPendingIdle()
    {
        if (_idleCts != null)
        {
            try { _idleCts.Cancel(); } catch { }
            _idleCts.Dispose();
            _idleCts = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Drop();
    }
}
