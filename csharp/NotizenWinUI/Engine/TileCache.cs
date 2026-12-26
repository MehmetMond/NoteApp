using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using NotizenWinUI.Models;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Hardened 512×512 physical-pixel GPU tile cache and Direct2D scene compositor matching NoteApp v1.6.4:
/// <list type="bullet">
/// <item>Explicit <c>Clear</c> on pooled <see cref="CanvasRenderTarget"/>s (zero stale bleed).</item>
/// <item><c>tileTarget.Bounds</c> source rects for exact fractional DPI alignment (125/150/175/200%).</item>
/// <item>Coverage-based <see cref="FallbackLevel"/> + <see cref="OverviewCache"/> drawn beneath uncovered gaps.</item>
/// <item>Generous stale-tile commit budget (16) so committed strokes never flicker across tile seams.</item>
/// <item>Exact 1:1 paint order: Images -&gt; opacity-grouped Highlighters (GPU <c>BlendEffectMode.Multiply</c> in light mode!) -&gt;
/// Regular strokes/shapes/graphs/text -&gt; Washi-Tapes + <c>on</c> items -&gt; Note badges -&gt; Direct2D <see cref="GaussianBlurEffect"/>
/// on Cornell Notes column when <see cref="DocumentState.CornellHideNotes"/> is enabled.</item>
/// <item>Reusable <see cref="RenderItemsToSession"/> and <see cref="RenderRegionToTarget"/> helpers for Export &amp; Thumbnails.</item>
/// </list>
/// </summary>
public sealed class TileCache : IDisposable
{
    public const int TileSizePx = 512;
    public const int MaxTiles = 120;
    public const int DefaultCommitStaleBudget = 16;
    public const int InitialOpenTileBudget = 16;

    private const int MaxPoolSize = 40;
    private const int MaxVisibleTileSlots = 400;
    private const float CornellBlurSigmaWorld = 7f;

    private static readonly float[] Levels =
        [0.125f, 0.18f, 0.25f, 0.35f, 0.5f, 0.71f, 1.0f, 1.41f, 2.0f, 2.83f, 4.0f, 5.66f, 8.0f];

    private readonly record struct TileKey(float Level, int I, int J);
    private readonly record struct MissingTile(int I, int J, bool IsStale, float DistSq);

    private sealed class TileEntry
    {
        public TileEntry(CanvasRenderTarget target, float level, WorldRect worldBounds, long lastUsedTick)
        {
            Target = target;
            Level = level;
            WorldBounds = worldBounds;
            LastUsedTick = lastUsedTick;
        }

        public CanvasRenderTarget Target { get; }
        public float Level { get; }
        public WorldRect WorldBounds { get; }
        public long LastUsedTick { get; set; }
    }

    private readonly Dictionary<TileKey, TileEntry> _tiles = new();
    private readonly Dictionary<TileKey, TileEntry> _stale = new();
    private readonly Stack<CanvasRenderTarget> _pool = new();

    private readonly List<MissingTile> _missingBuffer = new();
    private readonly List<TileKey> _keyBuffer = new();
    private readonly List<StrokeItem> _hlBatchBuffer = new();
    private readonly Dictionary<int, List<StrokeItem>> _hlByAlpha = new();
    private readonly List<int> _hlAlphaOrder = new();

    private readonly bool _ownsTapeEngine;
    private readonly bool _ownsTextEngine;

    private CanvasRenderTarget? _tileScratch;
    private CanvasRenderTarget? _tileBgCopy;
    private CanvasRenderTarget? _tileBlurScratch;
    private CanvasRenderTarget? _directScratch;
    private CanvasRenderTarget? _directBgCopy;
    private CanvasRenderTarget? _directBlurScratch;

    private CanvasDevice? _device;
    private float _dpi;
    private long _tick;
    private float _lastDirectZoom;

    private bool _hasRenderedOnce;
    private string? _lastPageId;
    private bool _lastDarkMode;
    private PaperFormat _lastPaperFormat;
    private PaperOrientation _lastPaperOrientation;
    private PaperTemplate _lastPaperTemplate;
    private BgPattern _lastPaperPattern;
    private int _lastSheetCount;
    private bool _lastCornellHide;
    private bool _disposed;

    public TapeEngine TapeEngine { get; }
    public TextEngine TextEngine { get; }

    public int ActiveTileCount => _tiles.Count;
    public int StaleTileCount => _stale.Count;
    public float CurrentLevel { get; private set; } = 1.0f;
    public float? FallbackLevel { get; private set; }

    public TileCache(TapeEngine? tapeEngine = null, TextEngine? textEngine = null)
    {
        if (tapeEngine != null)
        {
            TapeEngine = tapeEngine;
            _ownsTapeEngine = false;
        }
        else
        {
            TapeEngine = new TapeEngine();
            _ownsTapeEngine = true;
        }

        if (textEngine != null)
        {
            TextEngine = textEngine;
            _ownsTextEngine = false;
        }
        else
        {
            TextEngine = new TextEngine();
            _ownsTextEngine = true;
        }
    }

    public static float QuantizeLevel(float zoom)
    {
        if (zoom <= Levels[0] || !float.IsFinite(zoom))
            return Levels[0];
        if (zoom >= Levels[^1])
            return Levels[^1];

        for (int i = 0; i < Levels.Length - 1; i++)
        {
            float lo = Levels[i];
            float hi = Levels[i + 1];
            if (zoom <= hi)
            {
                float threshold = MathF.Sqrt(lo * hi) * 0.95f;
                return zoom >= threshold ? hi : lo;
            }
        }

        return Levels[^1];
    }

    public void EnsureLevel(float zoom, WorldRect visibleWorld)
    {
        float nextL = QuantizeLevel(zoom);
        if (MathF.Abs(nextL - CurrentLevel) < 1e-4f)
            return;

        if (!FallbackLevel.HasValue ||
            LevelCoverage(CurrentLevel, visibleWorld) >= LevelCoverage(FallbackLevel.Value, visibleWorld) - 1f)
        {
            FallbackLevel = CurrentLevel;
        }

        CurrentLevel = nextL;

        if (FallbackLevel.HasValue && MathF.Abs(FallbackLevel.Value - CurrentLevel) < 1e-4f)
        {
            FallbackLevel = null;
        }
    }

    public void InvalidateAll()
    {
        foreach (TileEntry tile in _tiles.Values)
            ReturnToPool(tile);
        _tiles.Clear();

        foreach (TileEntry tile in _stale.Values)
            ReturnToPool(tile);
        _stale.Clear();

        FallbackLevel = null;
    }

    public void InvalidateBox(WorldRect worldBox)
    {
        if (worldBox.IsEmpty)
            return;

        _keyBuffer.Clear();
        foreach (var kvp in _tiles)
        {
            if (kvp.Value.WorldBounds.Intersects(worldBox))
                _keyBuffer.Add(kvp.Key);
        }

        for (int idx = 0; idx < _keyBuffer.Count; idx++)
        {
            TileKey key = _keyBuffer[idx];
            if (!_tiles.Remove(key, out TileEntry? tile))
                continue;

            if (MathF.Abs(tile.Level - CurrentLevel) < 1e-4f)
            {
                if (_stale.TryGetValue(key, out TileEntry? prevStale))
                    ReturnToPool(prevStale);
                _stale[key] = tile;
            }
            else
            {
                ReturnToPool(tile);
            }
        }
    }

    public void InvalidateBoxes(IEnumerable<WorldRect> boxes)
    {
        foreach (WorldRect b in boxes)
            InvalidateBox(b);
    }

    /// <summary>
    /// Invalidates all tiles intersecting any <see cref="ImageItem"/> referencing <paramref name="imageId"/>.
    /// </summary>
    public void InvalidateImage(DocumentState doc, string imageId)
    {
        if (string.IsNullOrEmpty(imageId)) return;
        for (int i = 0; i < doc.Items.Count; i++)
        {
            if (doc.Items[i] is ImageItem img && string.Equals(img.ImageId, imageId, StringComparison.Ordinal))
                InvalidateBox(img.Bounds.Expand(4f));
        }
    }

    public void OnDeviceChanged()
    {
        foreach (TileEntry tile in _tiles.Values)
            tile.Target.Dispose();
        _tiles.Clear();

        foreach (TileEntry tile in _stale.Values)
            tile.Target.Dispose();
        _stale.Clear();

        while (_pool.Count > 0)
            _pool.Pop().Dispose();

        DisposeScratchTargets();

        TapeEngine.InvalidateDeviceResources();
        TextEngine.InvalidateDeviceResources();

        FallbackLevel = null;
        _device = null;
        _dpi = 0f;
    }

    private void DisposeScratchTargets()
    {
        _tileScratch?.Dispose();
        _tileScratch = null;
        _tileBgCopy?.Dispose();
        _tileBgCopy = null;
        _tileBlurScratch?.Dispose();
        _tileBlurScratch = null;

        _directScratch?.Dispose();
        _directScratch = null;
        _directBgCopy?.Dispose();
        _directBgCopy = null;
        _directBlurScratch?.Dispose();
        _directBlurScratch = null;
    }

    /// <summary>
    /// Renders the committed scene using the 512×512 GPU tile cache, falling back seamlessly to
    /// <paramref name="overview"/> and <see cref="FallbackLevel"/> beneath uncovered tiles.
    /// </summary>
    public void DrawScene(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        ImageStore? images,
        OverviewCache? overview,
        float viewportWidthDip,
        float viewportHeightDip,
        float dpi,
        int maxNewTilesPerFrame,
        out bool hasPendingTiles,
        IReadOnlySet<string>? hiddenItemIds = null,
        int? commitStaleBudget = null)
    {
        hasPendingTiles = false;
        if (_disposed || viewportWidthDip <= 0f || viewportHeightDip <= 0f)
            return;
        if (dpi <= 0f)
            dpi = 96f;

        EnsureDeviceAndDpi(creator.Device, dpi);
        InvalidateIfVisualStateChanged(doc);

        WorldRect visibleWorld = doc.View.ScreenRectToWorld(viewportWidthDip, viewportHeightDip);
        EnsureLevel(doc.View.Zoom, visibleWorld);
        doc.TileZoomLevel = CurrentLevel;

        float level = CurrentLevel;
        float dpiScale = dpi / 96f;
        float tileDipSize = TileSizePx * 96f / dpi;
        float tileWorldSize = tileDipSize / level;

        int i0 = (int)MathF.Floor(visibleWorld.Left / tileWorldSize);
        int i1 = (int)MathF.Floor(visibleWorld.Right / tileWorldSize);
        int j0 = (int)MathF.Floor(visibleWorld.Top / tileWorldSize);
        int j1 = (int)MathF.Floor(visibleWorld.Bottom / tileWorldSize);

        long slotCount = (long)(i1 - i0 + 1) * (j1 - j0 + 1);
        if (slotCount <= 0 || slotCount > MaxVisibleTileSlots)
        {
            DrawDirectVector(
                ds, creator, doc, bg, images,
                viewportWidthDip, viewportHeightDip, dpi,
                backingTarget: null,
                hiddenItemIds: hiddenItemIds);
            return;
        }

        // Collect missing current-level tiles prioritized by stale first, then closest to viewport center
        float ci = (visibleWorld.Left + visibleWorld.Right) * 0.5f / tileWorldSize - 0.5f;
        float cj = (visibleWorld.Top + visibleWorld.Bottom) * 0.5f / tileWorldSize - 0.5f;

        _missingBuffer.Clear();
        int haveFresh = 0;
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                var key = new TileKey(level, i, j);
                if (!_tiles.ContainsKey(key))
                {
                    float dx = i - ci;
                    float dy = j - cj;
                    bool isStale = _stale.ContainsKey(key);
                    _missingBuffer.Add(new MissingTile(i, j, isStale, dx * dx + dy * dy));
                }
                else
                {
                    haveFresh++;
                }
            }
        }

        int renderedCount = 0;
        if (_missingBuffer.Count > 0)
        {
            _missingBuffer.Sort(CompareMissingTiles);

            // Compute separate budgets: stale tiles get generous commit budget so strokes commit atomically
            int staleBudget = Math.Max(maxNewTilesPerFrame, commitStaleBudget ?? DefaultCommitStaleBudget);
            bool isInitialOpen = haveFresh == 0 && !FallbackLevel.HasValue && (overview == null || !overview.CanDrawFor(doc));
            int freshBudget = isInitialOpen
                ? Math.Max(maxNewTilesPerFrame, InitialOpenTileBudget)
                : Math.Max(0, maxNewTilesPerFrame);

            int staleDone = 0;
            int freshDone = 0;
            List<CanvasItem>? cachedPaintOrder = null;

            for (int n = 0; n < _missingBuffer.Count; n++)
            {
                MissingTile m = _missingBuffer[n];
                if (m.IsStale)
                {
                    if (staleDone >= staleBudget) continue;
                    staleDone++;
                }
                else
                {
                    if (freshDone >= freshBudget) continue;
                    freshDone++;
                }

                cachedPaintOrder ??= TapeEngine.GetPaintOrder(doc.Items);
                RenderTile(creator, doc, cachedPaintOrder, bg, images, level, m.I, m.J, tileDipSize, dpi, hiddenItemIds);
                renderedCount++;
            }
        }

        int remainingMissing = _missingBuffer.Count - renderedCount;
        hasPendingTiles = remainingMissing > 0;

        // Prune off-screen or wrong-level stale placeholders
        if (_stale.Count > 0)
        {
            _keyBuffer.Clear();
            foreach (var kvp in _stale)
            {
                TileKey k = kvp.Key;
                if (MathF.Abs(k.Level - level) > 1e-4f ||
                    k.I < i0 || k.I > i1 || k.J < j0 || k.J > j1)
                {
                    _keyBuffer.Add(k);
                }
            }

            for (int p = 0; p < _keyBuffer.Count; p++)
            {
                if (_stale.Remove(_keyBuffer[p], out TileEntry? oldStale))
                    ReturnToPool(oldStale);
            }
        }

        // Determine if any visible tile slot is completely uncovered (neither fresh nor stale)
        bool hasUncoveredGap = false;
        if (hasPendingTiles)
        {
            for (int j = j0; j <= j1 && !hasUncoveredGap; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    var key = new TileKey(level, i, j);
                    if (!_tiles.ContainsKey(key) && !_stale.ContainsKey(key))
                    {
                        hasUncoveredGap = true;
                        break;
                    }
                }
            }
        }

        var prevTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;

            if (hasUncoveredGap)
            {
                bg.DrawBackground(
                    ds,
                    creator,
                    doc.Paper,
                    doc.DarkMode,
                    doc.View.Zoom,
                    doc.View.Tx,
                    doc.View.Ty,
                    viewportWidthDip,
                    viewportHeightDip);

                // Draw low-res whole-page OverviewCache beneath missing tiles so PDFs never flash blank
                overview?.Draw(ds, doc, viewportWidthDip, viewportHeightDip);

                if (FallbackLevel.HasValue && MathF.Abs(FallbackLevel.Value - level) > 1e-4f)
                {
                    DrawFallbackLevel(ds, FallbackLevel.Value, visibleWorld, doc.View, tileDipSize, dpiScale);
                }
            }

            // Draw current-level tiles (fresh or stale placeholder)
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    var key = new TileKey(level, i, j);
                    if (_tiles.TryGetValue(key, out TileEntry? tile))
                    {
                        tile.LastUsedTick = ++_tick;
                        DrawTileToScreen(ds, tile.Target, i, j, tileDipSize, level, doc.View, dpiScale);
                    }
                    else if (_stale.TryGetValue(key, out TileEntry? staleTile))
                    {
                        DrawTileToScreen(ds, staleTile.Target, i, j, tileDipSize, level, doc.View, dpiScale);
                    }
                }
            }

            if (!hasPendingTiles && FallbackLevel.HasValue)
            {
                FallbackLevel = null;
            }
        }
        finally
        {
            ds.Transform = prevTransform;
        }

        EvictIfNeeded();
    }

    /// <summary>
    /// Renders the committed scene directly without the tile cache (used for DirectVector diagnostic mode
    /// or extreme zoom-out exceeding <see cref="MaxVisibleTileSlots"/>).
    /// Pass <paramref name="backingTarget"/> when rendering into a <see cref="CanvasRenderTarget"/> (such as
    /// <c>_sceneCache</c>) to enable exact GPU <c>BlendEffectMode.Multiply</c> highlighters in light mode.
    /// </summary>
    public void DrawDirectVector(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        ImageStore? images,
        float viewportWidthDip,
        float viewportHeightDip,
        float dpi,
        CanvasRenderTarget? backingTarget = null,
        IReadOnlySet<string>? hiddenItemIds = null)
    {
        if (_disposed || viewportWidthDip <= 0f || viewportHeightDip <= 0f)
            return;
        if (dpi <= 0f)
            dpi = 96f;

        EnsureDeviceAndDpi(creator.Device, dpi);

        bool isZooming = _lastDirectZoom > 0f && MathF.Abs(doc.View.Zoom - _lastDirectZoom) > 0.0001f;
        _lastDirectZoom = doc.View.Zoom;

        WorldRect visibleWorld = doc.View.ScreenRectToWorld(viewportWidthDip, viewportHeightDip);
        Matrix3x2 worldToScreen = doc.View.GetWorldToScreenMatrix();
        List<CanvasItem> ordered = TapeEngine.GetPaintOrder(doc.Items);

        var prevTransform = ds.Transform;
        try
        {
            bg.DrawBackground(
                ds,
                creator,
                doc.Paper,
                doc.DarkMode,
                doc.View.Zoom,
                doc.View.Tx,
                doc.View.Ty,
                viewportWidthDip,
                viewportHeightDip);

            RenderItemsToSession(
                ds,
                creator,
                ordered,
                doc.Paper,
                bg,
                images,
                visibleWorld,
                worldToScreen,
                renderZoom: doc.View.Zoom,
                offsetX: doc.View.Tx,
                offsetY: doc.View.Ty,
                targetWidthDip: viewportWidthDip,
                targetHeightDip: viewportHeightDip,
                dpi: dpi,
                darkMode: doc.DarkMode,
                hideCornell: doc.CornellHideNotes && doc.Paper.IsCornell,
                highQuality: !isZooming,
                isTile: false,
                backingTarget: backingTarget,
                hiddenItemIds: hiddenItemIds);
        }
        finally
        {
            ds.Transform = prevTransform;
        }
    }

    /// <summary>
    /// Reusable full-scene region renderer for <c>ExportService</c> (PDF/PNG export with <c>lightOnly: true</c>,
    /// <c>hideCornell: false</c>) and Home bookshelf thumbnail generation.
    /// </summary>
    public void RenderRegionToTarget(
        CanvasRenderTarget target,
        IReadOnlyList<CanvasItem> items,
        PaperConfig paper,
        BackgroundRenderer bg,
        ImageStore? images,
        WorldRect worldBox,
        float scale,
        bool darkMode,
        bool hideCornell = false,
        bool drawDeskAndShadow = false,
        bool highQuality = true,
        bool drawNoteBadges = true,
        IReadOnlyDictionary<string, CanvasBitmap>? preloadedExportBitmaps = null,
        IReadOnlySet<string>? hiddenItemIds = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(bg);

        if (_disposed || worldBox.IsEmpty || scale <= 0f)
            return;

        float targetW = (float)target.Size.Width;
        float targetH = (float)target.Size.Height;
        float dpi = target.Dpi > 0f ? target.Dpi : 96f;
        EnsureDeviceAndDpi(target.Device, dpi);

        float offsetX = -worldBox.Left * scale;
        float offsetY = -worldBox.Top * scale;
        Matrix3x2 worldToTarget =
            Matrix3x2.CreateScale(scale) *
            Matrix3x2.CreateTranslation(offsetX, offsetY);

        List<CanvasItem> ordered = TapeEngine.GetPaintOrder(items);

        using CanvasDrawingSession ds = target.CreateDrawingSession();
        ds.Clear(drawDeskAndShadow && paper.HasFixedPaper
            ? AppPalette.DeskColor(darkMode)
            : AppPalette.PaperColor(darkMode));

        bg.DrawBackground(
            ds,
            target,
            paper,
            darkMode,
            scale,
            offsetX,
            offsetY,
            targetW,
            targetH,
            drawDeskAndShadow);

        RenderItemsToSession(
            ds,
            target,
            ordered,
            paper,
            bg,
            images,
            worldBox,
            worldToTarget,
            renderZoom: scale,
            offsetX: offsetX,
            offsetY: offsetY,
            targetWidthDip: targetW,
            targetHeightDip: targetH,
            dpi: dpi,
            darkMode: darkMode,
            hideCornell: hideCornell && paper.IsCornell,
            highQuality: highQuality,
            isTile: false,
            backingTarget: target,
            hiddenItemIds: hiddenItemIds,
            drawNoteBadges: drawNoteBadges,
            preloadedExportBitmaps: preloadedExportBitmaps);
    }

    /// <summary>
    /// Creates an <see cref="OverviewPaintItemsDelegate"/> bound to this cache's <see cref="TapeEngine"/>
    /// and <see cref="TextEngine"/> for use with <see cref="OverviewCache"/>.
    /// </summary>
    public OverviewPaintItemsDelegate CreateOverviewPainter(DocumentState doc, ImageStore? images)
    {
        return (ds, creator, items, worldToTarget, deviceScale, highQuality) =>
        {
            List<CanvasItem> ordered = TapeEngine.GetPaintOrder(items);
            RenderOrderedItemsCore(
                ds,
                creator,
                ordered,
                images,
                renderBounds: new WorldRect(float.NegativeInfinity, float.NegativeInfinity, float.PositiveInfinity, float.PositiveInfinity),
                worldToTarget: worldToTarget,
                deviceScale: deviceScale,
                dpiScale: 1f,
                targetWidthDip: 0f,
                targetHeightDip: 0f,
                dpi: 96f,
                darkMode: doc.DarkMode,
                highQuality: highQuality,
                isTile: false,
                backingTarget: null,
                hiddenItemIds: null,
                drawNoteBadges: true,
                preloadedExportBitmaps: null,
                useSimpleHighlighterLayer: true);
        };
    }

    /// <summary>
    /// Renders an already-ordered item list (from <see cref="TapeEngine.GetPaintOrder"/>) into
    /// <paramref name="ds"/> with exact NoteApp v1.6.4 layering, opacity-grouped highlighters
    /// (with GPU <see cref="BlendEffectMode.Multiply"/> in light mode when <paramref name="backingTarget"/> is supplied),
    /// and optional Direct2D <see cref="GaussianBlurEffect"/> on Cornell Notes columns.
    /// </summary>
    public void RenderItemsToSession(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<CanvasItem> orderedItems,
        PaperConfig paper,
        BackgroundRenderer? bg,
        ImageStore? images,
        WorldRect renderBounds,
        Matrix3x2 worldToTarget,
        float renderZoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip,
        float dpi,
        bool darkMode,
        bool hideCornell = false,
        bool highQuality = true,
        bool isTile = false,
        CanvasRenderTarget? backingTarget = null,
        IReadOnlySet<string>? hiddenItemIds = null,
        bool drawNoteBadges = true,
        IReadOnlyDictionary<string, CanvasBitmap>? preloadedExportBitmaps = null)
    {
        if (_disposed)
            return;

        float safeDpi = dpi > 0f ? dpi : 96f;
        float dpiScale = safeDpi / 96f;
        float deviceScale = renderZoom * dpiScale;

        EnsureDeviceAndDpi(creator.Device, safeDpi);

        RenderOrderedItemsCore(
            ds,
            creator,
            orderedItems,
            images,
            renderBounds,
            worldToTarget,
            deviceScale,
            dpiScale,
            targetWidthDip,
            targetHeightDip,
            safeDpi,
            darkMode,
            highQuality,
            isTile,
            backingTarget,
            hiddenItemIds,
            drawNoteBadges,
            preloadedExportBitmaps,
            useSimpleHighlighterLayer: targetWidthDip <= 0f || targetHeightDip <= 0f);

        // Direct2D GPU GaussianBlur on Cornell Notes column (1:1 with app.js paintTile lines 1267-1275)
        if (hideCornell && paper.IsCornell && bg != null && targetWidthDip > 0f && targetHeightDip > 0f)
        {
            ApplyCornellNotesBlur(
                ds,
                creator,
                orderedItems,
                paper,
                bg,
                images,
                renderBounds,
                worldToTarget,
                renderZoom,
                offsetX,
                offsetY,
                targetWidthDip,
                targetHeightDip,
                safeDpi,
                darkMode,
                highQuality,
                isTile,
                hiddenItemIds,
                drawNoteBadges,
                preloadedExportBitmaps);
        }
    }

    private void RenderTile(
        ICanvasResourceCreator creator,
        DocumentState doc,
        IReadOnlyList<CanvasItem> orderedItems,
        BackgroundRenderer bg,
        ImageStore? images,
        float level,
        int tileI,
        int tileJ,
        float tileDipSize,
        float dpi,
        IReadOnlySet<string>? hiddenItemIds)
    {
        float tileWorldSize = tileDipSize / level;
        var tileWb = new WorldRect(
            tileI * tileWorldSize,
            tileJ * tileWorldSize,
            (tileI + 1) * tileWorldSize,
            (tileJ + 1) * tileWorldSize);

        float offsetX = -tileI * tileDipSize;
        float offsetY = -tileJ * tileDipSize;
        Matrix3x2 worldToTile =
            Matrix3x2.CreateScale(level) *
            Matrix3x2.CreateTranslation(offsetX, offsetY);

        CanvasRenderTarget target = AcquireRenderTarget(creator, tileDipSize, dpi);

        using (CanvasDrawingSession tds = target.CreateDrawingSession())
        {
            // Explicit Clear prevents stale pixel bleed from pooled render targets
            tds.Clear(doc.Paper.IsInfinite
                ? AppPalette.PaperColor(doc.DarkMode)
                : AppPalette.DeskColor(doc.DarkMode));

            bg.DrawBackground(
                tds,
                creator,
                doc.Paper,
                doc.DarkMode,
                level,
                offsetX,
                offsetY,
                tileDipSize,
                tileDipSize);

            RenderItemsToSession(
                tds,
                creator,
                orderedItems,
                doc.Paper,
                bg,
                images,
                tileWb,
                worldToTile,
                renderZoom: level,
                offsetX: offsetX,
                offsetY: offsetY,
                targetWidthDip: tileDipSize,
                targetHeightDip: tileDipSize,
                dpi: dpi,
                darkMode: doc.DarkMode,
                hideCornell: doc.CornellHideNotes && doc.Paper.IsCornell,
                highQuality: true,
                isTile: true,
                backingTarget: target,
                hiddenItemIds: hiddenItemIds);
        }

        var key = new TileKey(level, tileI, tileJ);
        if (_stale.Remove(key, out TileEntry? oldStale))
            ReturnToPool(oldStale);

        if (_tiles.TryGetValue(key, out TileEntry? existing))
            ReturnToPool(existing);

        _tiles[key] = new TileEntry(target, level, tileWb, ++_tick);
    }

    private void RenderOrderedItemsCore(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<CanvasItem> orderedItems,
        ImageStore? images,
        WorldRect renderBounds,
        Matrix3x2 worldToTarget,
        float deviceScale,
        float dpiScale,
        float targetWidthDip,
        float targetHeightDip,
        float dpi,
        bool darkMode,
        bool highQuality,
        bool isTile,
        CanvasRenderTarget? backingTarget,
        IReadOnlySet<string>? hiddenItemIds,
        bool drawNoteBadges,
        IReadOnlyDictionary<string, CanvasBitmap>? preloadedExportBitmaps,
        bool useSimpleHighlighterLayer)
    {
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        bool checkBounds = !float.IsInfinity(renderBounds.Left);

        int count = orderedItems.Count;
        int i = 0;
        while (i < count)
        {
            CanvasItem it = orderedItems[i];
            if (IsSkipped(it, renderBounds, checkBounds, hiddenItemIds))
            {
                i++;
                continue;
            }

            if (it is StrokeItem hlFirst && hlFirst.IsHighlighterStroke)
            {
                _hlBatchBuffer.Clear();
                int j = i;
                for (; j < count; j++)
                {
                    CanvasItem q = orderedItems[j];
                    if (IsSkipped(q, renderBounds, checkBounds, hiddenItemIds))
                        continue;
                    if (q is StrokeItem hlNext && hlNext.IsHighlighterStroke)
                        _hlBatchBuffer.Add(hlNext);
                    else
                        break;
                }

                if (_hlBatchBuffer.Count > 0)
                {
                    if (useSimpleHighlighterLayer)
                    {
                        ds.Transform = worldToTarget;
                        GeometryBuilder.DrawHighlighterGroup(ds, creator, _hlBatchBuffer, darkMode);
                    }
                    else
                    {
                        DrawHighlighterBatch(
                            ds,
                            creator,
                            _hlBatchBuffer,
                            worldToTarget,
                            targetWidthDip,
                            targetHeightDip,
                            dpi,
                            darkMode,
                            isTile,
                            backingTarget);
                    }
                }

                i = j;
                continue;
            }

            ds.Transform = worldToTarget;
            DrawSingleNonHighlighterItem(
                ds,
                creator,
                it,
                images,
                deviceScale,
                dpiScale,
                darkMode,
                highQuality,
                renderBounds,
                checkBounds,
                drawNoteBadges,
                preloadedExportBitmaps);
            i++;
        }
    }

    private void DrawSingleNonHighlighterItem(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CanvasItem item,
        ImageStore? images,
        float deviceScale,
        float dpiScale,
        bool darkMode,
        bool highQuality,
        WorldRect renderBounds,
        bool hasRenderBounds,
        bool drawNoteBadges,
        IReadOnlyDictionary<string, CanvasBitmap>? preloadedExportBitmaps)
    {
        switch (item)
        {
            case ImageItem img:
                if (preloadedExportBitmaps != null && preloadedExportBitmaps.TryGetValue(img.ImageId, out CanvasBitmap? preloaded))
                {
                    var destRect = new Rect(img.X, img.Y, img.Width, img.Height);
                    var interp = highQuality ? CanvasImageInterpolation.HighQualityCubic : CanvasImageInterpolation.Linear;
                    ds.DrawImage(preloaded, destRect, preloaded.Bounds, 1.0f, interp);
                }
                else
                {
                    images?.DrawImageItem(ds, creator, img, deviceScale, highQuality);
                }
                break;

            case TextItem txt:
                TextEngine.DrawTextItem(ds, creator, txt, darkMode);
                break;

            case StrokeItem st:
                if (st.IsTape)
                {
                    TapeEngine.DrawTape(
                        ds,
                        creator,
                        st,
                        devScale: deviceScale,
                        dark: darkMode,
                        flat: false,
                        isLive: false,
                        cullBox: hasRenderBounds ? renderBounds : null,
                        dpiScale: dpiScale);
                }
                else if (st.IsNoteMark)
                {
                    if (drawNoteBadges)
                        NoteBadgeRenderer.DrawNoteBadge(ds, st, devScale: deviceScale, dpiScale: dpiScale);
                }
                else
                {
                    GeometryBuilder.DrawStroke(ds, creator, st, darkMode);
                }
                break;
        }
    }

    /// <summary>
    /// Draws a consecutive batch of highlighter strokes grouped by rounded effective opacity (<c>alKey</c>),
    /// using GPU <see cref="BlendEffectMode.Multiply"/> in light mode when <paramref name="backingTarget"/> is available
    /// so black PDF text stays jet-black under yellow highlighter!
    /// </summary>
    private void DrawHighlighterBatch(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        List<StrokeItem> batch,
        Matrix3x2 worldToTarget,
        float targetWidthDip,
        float targetHeightDip,
        float dpi,
        bool darkMode,
        bool isTile,
        CanvasRenderTarget? backingTarget)
    {
        // Group strokes by rounded effective alpha (1:1 with paintHl in app.js)
        _hlByAlpha.Clear();
        _hlAlphaOrder.Clear();

        for (int i = 0; i < batch.Count; i++)
        {
            StrokeItem st = batch[i];
            if (st.Points.Count == 0) continue;
            int key = (int)MathF.Round(st.EffectiveOpacity(darkMode) * 1000f);
            if (!_hlByAlpha.TryGetValue(key, out List<StrokeItem>? bucket))
            {
                bucket = new List<StrokeItem>();
                _hlByAlpha[key] = bucket;
                _hlAlphaOrder.Add(key);
            }
            bucket.Add(st);
        }

        if (_hlAlphaOrder.Count == 0)
            return;

        CanvasRenderTarget scratch = isTile
            ? EnsureTileScratch(creator, targetWidthDip, dpi)
            : EnsureDirectScratch(creator, targetWidthDip, targetHeightDip, dpi);

        bool useMultiply = !darkMode && backingTarget != null
            && backingTarget.SizeInPixels.Width == scratch.SizeInPixels.Width
            && backingTarget.SizeInPixels.Height == scratch.SizeInPixels.Height;

        CanvasRenderTarget? bgCopy = useMultiply
            ? (isTile
                ? EnsureTileBgCopy(creator, targetWidthDip, dpi)
                : EnsureDirectBgCopy(creator, targetWidthDip, targetHeightDip, dpi))
            : null;

        var compRect = new Rect(0, 0, targetWidthDip, targetHeightDip);

        for (int g = 0; g < _hlAlphaOrder.Count; g++)
        {
            int key = _hlAlphaOrder[g];
            float groupAlpha = Math.Clamp(key / 1000f, 0f, 1f);
            List<StrokeItem> strokes = _hlByAlpha[key];

            using (CanvasDrawingSession sds = scratch.CreateDrawingSession())
            {
                sds.Clear(Color.FromArgb(0, 0, 0, 0));
                sds.Transform = worldToTarget;
                sds.Antialiasing = CanvasAntialiasing.Antialiased;

                for (int k = 0; k < strokes.Count; k++)
                {
                    GeometryBuilder.DrawStrokeContourOnly(sds, creator, strokes[k], darkMode, alphaOverride: 1.0f);
                }
            }

            ds.Transform = Matrix3x2.Identity;

            if (useMultiply && bgCopy != null && backingTarget != null)
            {
                // Flush prior background + images into backingTarget, GPU-copy to bgCopy, then Multiply-blend!
                ds.Flush();
                bgCopy.CopyPixelsFromBitmap(backingTarget);

                using var opEffect = new OpacityEffect
                {
                    Source = scratch,
                    Opacity = groupAlpha
                };
                using var mulEffect = new BlendEffect
                {
                    Background = bgCopy,
                    Foreground = opEffect,
                    Mode = BlendEffectMode.Multiply
                };
                ds.DrawImage(mulEffect);
            }
            else
            {
                ds.DrawImage(scratch, compRect, scratch.Bounds, groupAlpha);
            }

            if (g + 1 < _hlAlphaOrder.Count)
            {
                // Flush before clearing & reusing scratch for the next distinct opacity group
                ds.Flush();
            }
        }
    }

    private void ApplyCornellNotesBlur(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<CanvasItem> orderedItems,
        PaperConfig paper,
        BackgroundRenderer bg,
        ImageStore? images,
        WorldRect renderBounds,
        Matrix3x2 worldToTarget,
        float renderZoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip,
        float dpi,
        bool darkMode,
        bool highQuality,
        bool isTile,
        IReadOnlySet<string>? hiddenItemIds,
        bool drawNoteBadges,
        IReadOnlyDictionary<string, CanvasBitmap>? preloadedExportBitmaps)
    {
        int k0 = paper.SheetAtY(renderBounds.Top);
        int k1 = paper.SheetAtY(renderBounds.Bottom);
        float dpiScale = dpi / 96f;
        float deviceScale = renderZoom * dpiScale;
        float blurAmount = Math.Clamp(CornellBlurSigmaWorld * renderZoom, 0.5f, 40f);

        CanvasRenderTarget? blurScratch = null;

        for (int k = k0; k <= k1; k++)
        {
            WorldRect notesWorld = paper.CornellNotesRect(k);
            if (notesWorld.IsEmpty || !notesWorld.Intersects(renderBounds))
                continue;

            float nl = MathF.Max(0f, notesWorld.Left * renderZoom + offsetX);
            float nt = MathF.Max(0f, notesWorld.Top * renderZoom + offsetY);
            float nr = MathF.Min(targetWidthDip, notesWorld.Right * renderZoom + offsetX);
            float nb = MathF.Min(targetHeightDip, notesWorld.Bottom * renderZoom + offsetY);
            if (nr <= nl || nb <= nt)
                continue;

            var notesTargetRect = new Rect(nl, nt, nr - nl, nb - nt);
            WorldRect notesClipWorld = notesWorld.Intersect(renderBounds);

            blurScratch ??= isTile
                ? EnsureTileBlurScratch(creator, targetWidthDip, dpi)
                : EnsureDirectBlurScratch(creator, targetWidthDip, targetHeightDip, dpi);

            // Render only items intersecting the Cornell Notes column onto the transparent blur scratch target
            using (CanvasDrawingSession bds = blurScratch.CreateDrawingSession())
            {
                bds.Clear(Color.FromArgb(0, 0, 0, 0));
                RenderOrderedItemsCore(
                    bds,
                    creator,
                    orderedItems,
                    images,
                    renderBounds: notesClipWorld,
                    worldToTarget: worldToTarget,
                    deviceScale: deviceScale,
                    dpiScale: dpiScale,
                    targetWidthDip: targetWidthDip,
                    targetHeightDip: targetHeightDip,
                    dpi: dpi,
                    darkMode: darkMode,
                    highQuality: highQuality,
                    isTile: isTile,
                    backingTarget: null,
                    hiddenItemIds: hiddenItemIds,
                    drawNoteBadges: drawNoteBadges,
                    preloadedExportBitmaps: preloadedExportBitmaps,
                    useSimpleHighlighterLayer: true);
            }

            // Clip strictly to the Cornell Notes column: crisp paper/dots underneath + blurred items on top!
            var prevTransform = ds.Transform;
            ds.Transform = Matrix3x2.Identity;
            using (ds.CreateLayer(1f, notesTargetRect))
            {
                bg.DrawBackground(
                    ds,
                    creator,
                    paper,
                    darkMode,
                    renderZoom,
                    offsetX,
                    offsetY,
                    targetWidthDip,
                    targetHeightDip);

                using var blurEffect = new GaussianBlurEffect
                {
                    Source = blurScratch,
                    BlurAmount = blurAmount,
                    BorderMode = EffectBorderMode.Soft,
                    Optimization = EffectOptimization.Balanced
                };
                ds.DrawImage(blurEffect);
            }
            ds.Transform = prevTransform;

            if (k < k1)
            {
                ds.Flush();
            }
        }
    }

    private static bool IsSkipped(
        CanvasItem item,
        WorldRect renderBounds,
        bool checkBounds,
        IReadOnlySet<string>? hiddenItemIds)
    {
        if (hiddenItemIds != null && hiddenItemIds.Contains(item.Id))
            return true;
        if (checkBounds && !item.Bounds.Intersects(renderBounds))
            return true;
        return false;
    }

    private void InvalidateIfVisualStateChanged(DocumentState doc)
    {
        string? pageId = doc.CurrentPage?.Id;
        bool cornellHide = doc.CornellHideNotes && doc.Paper.IsCornell;

        if (_hasRenderedOnce &&
            (!string.Equals(_lastPageId, pageId, StringComparison.Ordinal) ||
             _lastDarkMode != doc.DarkMode ||
             _lastPaperFormat != doc.Paper.Format ||
             _lastPaperOrientation != doc.Paper.Orientation ||
             _lastPaperTemplate != doc.Paper.Template ||
             _lastPaperPattern != doc.Paper.Pattern ||
             _lastSheetCount != doc.Paper.EffectiveSheetCount ||
             _lastCornellHide != cornellHide))
        {
            InvalidateAll();
        }

        _hasRenderedOnce = true;
        _lastPageId = pageId;
        _lastDarkMode = doc.DarkMode;
        _lastPaperFormat = doc.Paper.Format;
        _lastPaperOrientation = doc.Paper.Orientation;
        _lastPaperTemplate = doc.Paper.Template;
        _lastPaperPattern = doc.Paper.Pattern;
        _lastSheetCount = doc.Paper.EffectiveSheetCount;
        _lastCornellHide = cornellHide;
    }

    private void DrawFallbackLevel(
        CanvasDrawingSession ds,
        float fallbackLevel,
        WorldRect visibleWorld,
        ViewState view,
        float tileDipSize,
        float dpiScale)
    {
        float fbWorldSize = tileDipSize / fallbackLevel;
        int fi0 = (int)MathF.Floor(visibleWorld.Left / fbWorldSize);
        int fi1 = (int)MathF.Floor(visibleWorld.Right / fbWorldSize);
        int fj0 = (int)MathF.Floor(visibleWorld.Top / fbWorldSize);
        int fj1 = (int)MathF.Floor(visibleWorld.Bottom / fbWorldSize);

        long count = (long)(fi1 - fi0 + 1) * (fj1 - fj0 + 1);
        if (count <= 0 || count > MaxVisibleTileSlots)
            return;

        for (int j = fj0; j <= fj1; j++)
        {
            for (int i = fi0; i <= fi1; i++)
            {
                var key = new TileKey(fallbackLevel, i, j);
                if (_tiles.TryGetValue(key, out TileEntry? tile))
                {
                    tile.LastUsedTick = ++_tick;
                    DrawTileToScreen(ds, tile.Target, i, j, tileDipSize, fallbackLevel, view, dpiScale);
                }
                else if (_stale.TryGetValue(key, out TileEntry? staleTile))
                {
                    DrawTileToScreen(ds, staleTile.Target, i, j, tileDipSize, fallbackLevel, view, dpiScale);
                }
            }
        }
    }

    private static void DrawTileToScreen(
        CanvasDrawingSession ds,
        CanvasRenderTarget tileTarget,
        int tileI,
        int tileJ,
        float tileDipSize,
        float level,
        ViewState view,
        float dpiScale)
    {
        float k = view.Zoom / level;
        float pxX0 = MathF.Floor((tileI * tileDipSize * k + view.Tx) * dpiScale);
        float pxX1 = MathF.Floor(((tileI + 1) * tileDipSize * k + view.Tx) * dpiScale);
        float pxY0 = MathF.Floor((tileJ * tileDipSize * k + view.Ty) * dpiScale);
        float pxY1 = MathF.Floor(((tileJ + 1) * tileDipSize * k + view.Ty) * dpiScale);

        float wDip = (pxX1 - pxX0) / dpiScale;
        float hDip = (pxY1 - pxY0) / dpiScale;
        if (wDip <= 0f || hDip <= 0f)
            return;

        var destRect = new Rect(pxX0 / dpiScale, pxY0 / dpiScale, wDip, hDip);
        // Use tileTarget.Bounds directly so fractional DPIs (125/150/175%) never sample outside bounds
        ds.DrawImage(tileTarget, destRect, tileTarget.Bounds, 1.0f, CanvasImageInterpolation.Linear);
    }

    private float LevelCoverage(float level, WorldRect visibleWorld)
    {
        if (visibleWorld.IsEmpty)
            return 0f;

        float area = 0f;
        foreach (TileEntry tile in _tiles.Values)
            if (MathF.Abs(tile.Level - level) < 1e-4f)
                area += IntersectionArea(visibleWorld, tile.WorldBounds);

        foreach (TileEntry tile in _stale.Values)
            if (MathF.Abs(tile.Level - level) < 1e-4f)
                area += IntersectionArea(visibleWorld, tile.WorldBounds);

        return area;
    }

    private static float IntersectionArea(WorldRect a, WorldRect b)
    {
        float w = MathF.Min(a.Right, b.Right) - MathF.Max(a.Left, b.Left);
        if (w <= 0f) return 0f;
        float h = MathF.Min(a.Bottom, b.Bottom) - MathF.Max(a.Top, b.Top);
        return h > 0f ? w * h : 0f;
    }

    private static int CompareMissingTiles(MissingTile a, MissingTile b)
    {
        if (a.IsStale != b.IsStale)
            return a.IsStale ? -1 : 1;
        return a.DistSq.CompareTo(b.DistSq);
    }

    private void EnsureDeviceAndDpi(CanvasDevice device, float dpi)
    {
        if ((_device != null && !ReferenceEquals(_device, device)) ||
            (_dpi > 0f && MathF.Abs(_dpi - dpi) > 0.1f))
        {
            OnDeviceChanged();
        }
        _device = device;
        _dpi = dpi;
    }

    private CanvasRenderTarget AcquireRenderTarget(ICanvasResourceCreator creator, float tileDipSize, float dpi)
    {
        while (_pool.Count > 0)
        {
            CanvasRenderTarget rt = _pool.Pop();
            if (ReferenceEquals(rt.Device, creator.Device) &&
                MathF.Abs(rt.Dpi - dpi) < 0.1f &&
                rt.SizeInPixels.Width == (uint)TileSizePx &&
                rt.SizeInPixels.Height == (uint)TileSizePx)
            {
                return rt;
            }
            rt.Dispose();
        }

        return new CanvasRenderTarget(creator, tileDipSize, tileDipSize, dpi);
    }

    private CanvasRenderTarget EnsureTileScratch(ICanvasResourceCreator creator, float tileDipSize, float dpi)
        => EnsureSquareTarget(ref _tileScratch, creator, tileDipSize, dpi);

    private CanvasRenderTarget EnsureTileBgCopy(ICanvasResourceCreator creator, float tileDipSize, float dpi)
        => EnsureSquareTarget(ref _tileBgCopy, creator, tileDipSize, dpi);

    private CanvasRenderTarget EnsureTileBlurScratch(ICanvasResourceCreator creator, float tileDipSize, float dpi)
        => EnsureSquareTarget(ref _tileBlurScratch, creator, tileDipSize, dpi);

    private CanvasRenderTarget EnsureDirectScratch(ICanvasResourceCreator creator, float widthDip, float heightDip, float dpi)
        => EnsureSizedTarget(ref _directScratch, creator, widthDip, heightDip, dpi);

    private CanvasRenderTarget EnsureDirectBgCopy(ICanvasResourceCreator creator, float widthDip, float heightDip, float dpi)
        => EnsureSizedTarget(ref _directBgCopy, creator, widthDip, heightDip, dpi);

    private CanvasRenderTarget EnsureDirectBlurScratch(ICanvasResourceCreator creator, float widthDip, float heightDip, float dpi)
        => EnsureSizedTarget(ref _directBlurScratch, creator, widthDip, heightDip, dpi);

    private static CanvasRenderTarget EnsureSquareTarget(
        ref CanvasRenderTarget? slot,
        ICanvasResourceCreator creator,
        float tileDipSize,
        float dpi)
    {
        if (slot != null &&
            ReferenceEquals(slot.Device, creator.Device) &&
            MathF.Abs(slot.Dpi - dpi) < 0.1f &&
            slot.SizeInPixels.Width == (uint)TileSizePx &&
            slot.SizeInPixels.Height == (uint)TileSizePx)
        {
            return slot;
        }

        slot?.Dispose();
        slot = new CanvasRenderTarget(creator, tileDipSize, tileDipSize, dpi);
        return slot;
    }

    private static CanvasRenderTarget EnsureSizedTarget(
        ref CanvasRenderTarget? slot,
        ICanvasResourceCreator creator,
        float widthDip,
        float heightDip,
        float dpi)
    {
        float dpiScale = dpi / 96f;
        uint reqW = (uint)Math.Max(1, (int)MathF.Ceiling(widthDip * dpiScale));
        uint reqH = (uint)Math.Max(1, (int)MathF.Ceiling(heightDip * dpiScale));

        if (slot != null &&
            ReferenceEquals(slot.Device, creator.Device) &&
            MathF.Abs(slot.Dpi - dpi) < 0.1f &&
            slot.SizeInPixels.Width == reqW &&
            slot.SizeInPixels.Height == reqH)
        {
            return slot;
        }

        slot?.Dispose();
        slot = new CanvasRenderTarget(creator, reqW / dpiScale, reqH / dpiScale, dpi);
        return slot;
    }

    private void EvictIfNeeded()
    {
        while (_tiles.Count > MaxTiles)
        {
            TileKey oldestKey = default;
            long oldestTick = long.MaxValue;
            bool found = false;

            foreach (var kvp in _tiles)
            {
                if (kvp.Value.LastUsedTick < oldestTick)
                {
                    oldestTick = kvp.Value.LastUsedTick;
                    oldestKey = kvp.Key;
                    found = true;
                }
            }

            if (!found)
                break;

            if (_tiles.Remove(oldestKey, out TileEntry? evicted))
                ReturnToPool(evicted);
        }
    }

    private void ReturnToPool(TileEntry tile)
    {
        if (_pool.Count < MaxPoolSize)
            _pool.Push(tile.Target);
        else
            tile.Target.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        OnDeviceChanged();

        if (_ownsTapeEngine)
            TapeEngine.Dispose();
        if (_ownsTextEngine)
            TextEngine.Dispose();
    }
}
