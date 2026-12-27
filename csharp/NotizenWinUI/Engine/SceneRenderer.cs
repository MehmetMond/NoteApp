using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// High-performance Single <see cref="CanvasSwapChainPanel"/> (<see cref="CanvasAlphaMode.Ignore"/>)
/// + Viewport <c>_sceneCache</c> scene renderer and unified Surface Pen / Multi-Touch / Mouse
/// interaction controller for NoteApp v1.6.4.
/// Eliminates the WinUI 3 transparent SwapChainPanel black-cutout &amp; vanishing-stroke bug while
/// maintaining 120Hz pen latency (~1.9 ms/frame) and 0% idle GPU/CPU.
/// </summary>
public sealed class SceneRenderer : IDisposable
{
    private const double PalmRejectDownMs = 600.0;
    private const double PalmRejectMoveMs = 300.0;
    private const int HoldStraightenMs = 450;
    private const int PasteLongPressMs = 500;
    private const int MaxNewTilesPerFrame = 4;

    private readonly CanvasSwapChainPanel _scenePanel;
    private readonly UIElement _inputSurface;
    private readonly DispatcherQueue _dispatcher;

    public BackgroundRenderer Background { get; } = new();
    public TapeEngine TapeEngine { get; } = new();
    public TextEngine TextEngine { get; } = new();
    public TileCache Tiles { get; }
    public ImageStore Images { get; }
    public OverviewCache Overview { get; } = new();
    public PdfPageManager Pdf { get; } = new();
    public DocumentState Doc { get; } = new();
    public PerfMonitor Perf { get; } = new();

    private readonly CustomShapePreviewCache _customPreviewCache = new();
    private List<CustomShapeTemplate> _customShapes = new();

    // Events consumed by EditorView
    public event Action? StateChanged;
    public event Action? ViewChanged;
    public event Action? SelectionChanged;
    public event Action<bool>? DocumentMutated;
    public event Action<string>? ToastRequested;
    public event Action<StrokeItem, WorldRect>? NoteCardRequested;
    public event Action<StrokeItem>? TapeMenuRequested;
    public event Action<TextItem?, Vector2, float?>? TextEditorRequested;
    public event Action<Vector2, Vector2>? PasteMenuRequested;
    public event Action? PointerInteractionStarted;
    public event Action<Vector2?, float, bool, bool>? HoverCursorChanged;

    // Single opaque SwapChain + Viewport _sceneCache + O(1) incremental _liveStrokeTarget (architecture #12)
    private CanvasDevice? _device;
    private CanvasSwapChain? _swapChain;
    private CanvasRenderTarget? _sceneCache;
    private CanvasRenderTarget? _liveStrokeTarget;
    private int _liveStrokeDrawnCount;
    private bool _liveStrokeHasContent;
    private bool _liveStrokeWasStraightened;
    private readonly CanvasStrokeStyle _liveHlCapStyle = new()
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Round
    };
    private readonly CanvasStrokeStyle _liveRoundCapStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    private bool _sceneCacheDirty = true;
    private bool _vsyncLoopAttached;
    private bool _hasPendingTiles;
    private bool _frameDirty;
    private int _requestedMaxNewTiles = MaxNewTilesPerFrame;
    private int? _requestedCommitBudget;
    private bool _isPinching;
    private bool _isPanning;
    private bool _disposed;

    private float _viewportW;
    private float _viewportH;
    private float _dpiScale = 1.0f;
    private string? _editingTextItemId;

    // Wheel zoom settle timer
    private CancellationTokenSource? _wheelSettleCts;

    // Input action state
    private enum ActionKind { None, Draw, Shape, Erase, Pan, Lasso, Move, Scale, Bend, Text }

    private ActionKind _actionKind = ActionKind.None;
    private uint _activePointerId;
    private bool _activeActionIsTouch;
    private bool _activePanIsRightButton;

    // Active ink drawing
    private ToolKind _drawTool = ToolKind.Pen;
    private OneEuroStrokeFilter? _filter;
    private bool _straightened;
    private Vector2 _holdAnchorScreen;
    private CancellationTokenSource? _holdCts;
    private string? _drawAttachedTapeId;

    // Active shape / graph / custom shape drawing
    private string _activeShapeKey = "rect";
    private CustomShapeTemplate? _activeCustomTemplate;
    private Vector2 _shapeStartWorld;
    private Vector2 _shapeEndWorld;
    private bool _shapeShift;
    private uint _shapeSeed = 1u;

    // Active pan
    private Vector2 _panStartScreen;
    private float _panStartTx;
    private float _panStartTy;

    // Active erase
    private Vector2 _eraserLastWorld;
    private readonly HashSet<string> _erasedIds = new(StringComparer.Ordinal);

    // Active lasso
    private readonly List<Vector2> _lassoWorldPts = new();
    private Vector2 _lassoLastScreen;

    // Active move / scale
    private Vector2 _transformStartWorld;
    private Vector2 _transformStartScreen;
    private Vector2 _moveDelta;
    private bool _moveMoved;
    private Vector2 _scaleAnchor;
    private float _scaleFactor = 1f;
    private WorldRect _scaleGridBox = WorldRect.Empty;

    // Active bend / box-side resize
    private StrokeItem? _bendOriginal;
    private StrokeItem? _bendPreview;
    private EditHandleKind _bendHandle = EditHandleKind.None;
    private Vector2 _bendHandleOffsetWorld;
    private Vector2 _bendStartScreen;
    private bool _bendMoved;

    // Active text tap/drag
    private Vector2 _textStartScreen;
    private Vector2 _textEndScreen;
    private Vector2 _textStartWorld;

    // Hover feedback (Surface Pen)
    private Vector2? _hoverScreenPos;
    private float _hoverRadiusDip = 4f;
    private bool _hoverIsEraser;
    private bool _hoverIsLasso;

    // Multi-touch gesture tracking
    private sealed class TouchTrack
    {
        public float X;
        public float Y;
        public float StartX;
        public float StartY;
    }

    private readonly Dictionary<uint, TouchTrack> _touches = new();
    private bool _gestureActive;
    private int _gestureMaxFingers;
    private double _gestureStartMs;
    private bool _gestureMoved;
    private bool _gestureCancelled;
    private bool _gestureHeldPaste;
    private ViewState _gestureStartView = new();
    private Vector2 _gestureAnchorScreen;
    private float _gestureAnchorDist;
    private float _gestureAnchorTx;
    private float _gestureAnchorTy;
    private float _gestureAnchorZoom;
    private CancellationTokenSource? _pasteHoldCts;

    private double _penActiveUntilMs;

    // External state & keyboard modifiers
    public bool SpacePressed { get; set; }
    public bool ShiftPressed { get; set; }
    public bool CtrlPressed { get; set; }
    public float TopSafeInsetDip { get; set; } = 66f;

    public IReadOnlyList<CustomShapeTemplate> CustomShapes => _customShapes;
    public float ViewportWidth => _viewportW;
    public float ViewportHeight => _viewportH;
    public float DpiScale => _dpiScale;
    public int CachedTileCount => Tiles.ActiveTileCount;
    public int CachedImageCount => Images.CachedBitmapCount;
    public bool IsPenDown => _actionKind is ActionKind.Draw or ActionKind.Shape or ActionKind.Erase or ActionKind.Bend or ActionKind.Move or ActionKind.Scale;
    public bool IsTransformingSelection => _actionKind is ActionKind.Move or ActionKind.Scale or ActionKind.Bend;
    public bool HasActiveAction => _actionKind != ActionKind.None;

    public string? EditingTextItemId
    {
        get => _editingTextItemId;
        set
        {
            if (string.Equals(_editingTextItemId, value, StringComparison.Ordinal)) return;
            string? oldId = _editingTextItemId;
            _editingTextItemId = value;
            InvalidateItemById(oldId);
            InvalidateItemById(value);
            _sceneCacheDirty = true;
            RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        }
    }

    public int CurrentSheetIndex
    {
        get
        {
            if (Doc.Paper.IsInfinite) return 0;
            Vector2 center = GetViewCenterWorld(TopSafeInsetDip);
            return Doc.Paper.SheetAtY(center.Y);
        }
    }

    public SceneRenderer(
        CanvasSwapChainPanel scenePanel,
        UIElement inputSurface,
        DispatcherQueue dispatcher)
    {
        _scenePanel = scenePanel;
        _inputSurface = inputSurface;
        _dispatcher = dispatcher;

        Tiles = new TileCache(TapeEngine, TextEngine);
        Images = new ImageStore(dispatcher);
        Images.ImageDecoded += OnImageDecoded;

        _scenePanel.Loaded += OnScenePanelLoaded;
        _scenePanel.SizeChanged += OnScenePanelSizeChanged;
        _scenePanel.CompositionScaleChanged += OnScenePanelCompositionScaleChanged;

        _inputSurface.PointerPressed += OnPointerPressed;
        _inputSurface.PointerMoved += OnPointerMoved;
        _inputSurface.PointerReleased += OnPointerReleased;
        _inputSurface.PointerCanceled += OnPointerCanceled;
        _inputSurface.PointerCaptureLost += OnPointerCaptureLost;
        _inputSurface.PointerExited += OnPointerExited;
        _inputSurface.PointerWheelChanged += OnPointerWheelChanged;
    }

    public void SetCustomShapes(IReadOnlyList<CustomShapeTemplate> shapes)
    {
        _customShapes = shapes != null ? new List<CustomShapeTemplate>(shapes) : new List<CustomShapeTemplate>();
    }

    public void ConfigureImageRecordLoader(Func<string, Task<ImageRecord?>> loader)
    {
        Images.Configure(_dispatcher, loader);
    }

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    private float CurrentDpi()
    {
        float scale = _dpiScale;
        try
        {
            if (_scenePanel.CompositionScaleX > 0.1f)
                scale = _scenePanel.CompositionScaleX;
            else if (_scenePanel.XamlRoot != null && _scenePanel.XamlRoot.RasterizationScale > 0.1)
                scale = (float)_scenePanel.XamlRoot.RasterizationScale;
        }
        catch { }

        _dpiScale = MathF.Max(0.5f, scale);
        return 96f * _dpiScale;
    }

    // =========================================================================
    // Single CanvasSwapChainPanel (CanvasAlphaMode.Ignore) + _sceneCache Lifecycle
    // =========================================================================

    private void OnScenePanelLoaded(object sender, RoutedEventArgs e)
    {
        _viewportW = (float)_scenePanel.ActualWidth;
        _viewportH = (float)_scenePanel.ActualHeight;
        EnsureSwapChain();
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
    }

    private void OnScenePanelSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewportW = (float)e.NewSize.Width;
        _viewportH = (float)e.NewSize.Height;
        EnsureSwapChain();
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
        ViewChanged?.Invoke();
    }

    private void OnScenePanelCompositionScaleChanged(Microsoft.UI.Xaml.Controls.SwapChainPanel sender, object args)
    {
        float s = MathF.Max(0.5f, sender.CompositionScaleX);
        if (MathF.Abs(s - _dpiScale) > 0.01f)
        {
            _dpiScale = s;
            Background.InvalidatePatterns();
            Tiles.InvalidateAll();
            EnsureSwapChain();
            _sceneCacheDirty = true;
            RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
        }
    }

    private CanvasDevice? EnsureDevice()
    {
        if (_disposed) return null;
        try
        {
            CanvasDevice shared = CanvasDevice.GetSharedDevice();
            if (!ReferenceEquals(_device, shared))
            {
                if (_device != null)
                {
                    try { _device.DeviceLost -= OnDeviceLost; } catch { }
                }
                _device = shared;
                _device.DeviceLost += OnDeviceLost;
            }
            return _device;
        }
        catch
        {
            return null;
        }
    }

    private void OnDeviceLost(CanvasDevice sender, object args)
    {
        if (_disposed) return;
        _dispatcher.TryEnqueue(HandleDeviceLostRecovery);
    }

    private void HandleDeviceLostRecovery()
    {
        if (_disposed) return;

        Background.InvalidatePatterns();
        Tiles.OnDeviceChanged();
        Images.OnDeviceChanged();
        Overview.OnDeviceChanged();
        _customPreviewCache.Clear();
        Doc.DisposeAllGeometries();
        DisposeSwapChainAndCache();

        EnsureSwapChain();
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
    }

    private void EnsureSwapChain()
    {
        if (_disposed) return;

        float w = (float)_scenePanel.ActualWidth;
        float h = (float)_scenePanel.ActualHeight;
        if (w < 2f || h < 2f) return;

        _viewportW = w;
        _viewportH = h;
        float dpi = CurrentDpi();
        CanvasDevice? device = EnsureDevice();
        if (device == null) return;

        if (_swapChain != null && ReferenceEquals(_swapChain.Device, device))
        {
            if (MathF.Abs((float)_swapChain.Size.Width - w) > 0.5f ||
                MathF.Abs((float)_swapChain.Size.Height - h) > 0.5f ||
                MathF.Abs(_swapChain.Dpi - dpi) > 0.5f)
            {
                try
                {
                    _swapChain.ResizeBuffers(w, h, dpi);
                    DisposeSceneCache();
                }
                catch
                {
                    DisposeSwapChainAndCache();
                }
            }
            if (_swapChain != null) return;
        }

        DisposeSwapChainAndCache();
        try
        {
            // CRITICAL (#12): CanvasAlphaMode.Ignore = opaque flip-model SwapChain, zero black-cutout bug, ~1.9ms/frame @ 192 DPI!
            _swapChain = new CanvasSwapChain(
                device,
                w,
                h,
                dpi,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                CanvasAlphaMode.Ignore);
            _scenePanel.SwapChain = _swapChain;
            _sceneCacheDirty = true;
        }
        catch
        {
            DisposeSwapChainAndCache();
        }
    }

    private void EnsureSceneCache(CanvasDevice device, float w, float h, float dpi)
    {
        if (_sceneCache != null &&
            ReferenceEquals(_sceneCache.Device, device) &&
            MathF.Abs((float)_sceneCache.Size.Width - w) < 0.5f &&
            MathF.Abs((float)_sceneCache.Size.Height - h) < 0.5f &&
            MathF.Abs(_sceneCache.Dpi - dpi) < 0.5f)
        {
            return;
        }

        DisposeSceneCache();
        _sceneCache = new CanvasRenderTarget(device, w, h, dpi);
        _sceneCacheDirty = true;
    }

    private void EnsureLiveStrokeTarget(CanvasDevice device, float w, float h, float dpi)
    {
        if (_liveStrokeTarget != null &&
            ReferenceEquals(_liveStrokeTarget.Device, device) &&
            MathF.Abs((float)_liveStrokeTarget.Size.Width - w) < 0.5f &&
            MathF.Abs((float)_liveStrokeTarget.Size.Height - h) < 0.5f &&
            MathF.Abs(_liveStrokeTarget.Dpi - dpi) < 0.5f)
        {
            return;
        }

        _liveStrokeTarget?.Dispose();
        _liveStrokeTarget = new CanvasRenderTarget(device, w, h, dpi);
        _liveStrokeDrawnCount = 0;
        _liveStrokeHasContent = false;
        _liveStrokeWasStraightened = false;
    }

    private void ResetLiveStrokeBuffer()
    {
        _liveStrokeDrawnCount = 0;
        _liveStrokeHasContent = false;
        _liveStrokeWasStraightened = false;
    }

    private void DisposeSceneCache()
    {
        _sceneCache?.Dispose();
        _sceneCache = null;
        _liveStrokeTarget?.Dispose();
        _liveStrokeTarget = null;
        ResetLiveStrokeBuffer();
        _sceneCacheDirty = true;
    }

    private void DisposeSwapChainAndCache()
    {
        DisposeSceneCache();
        try { _scenePanel.SwapChain = null; } catch { }
        _swapChain?.Dispose();
        _swapChain = null;
    }

    private IReadOnlySet<string>? GetHiddenItemIds()
    {
        if (_actionKind == ActionKind.Erase && _erasedIds.Count > 0)
            return _erasedIds;
        if ((_actionKind == ActionKind.Move || _actionKind == ActionKind.Scale) && Doc.Selection != null)
            return Doc.Selection.Ids;
        if (_actionKind == ActionKind.Bend && _bendOriginal != null)
            return new HashSet<string>(StringComparer.Ordinal) { _bendOriginal.Id };
        if (!string.IsNullOrEmpty(_editingTextItemId))
            return new HashSet<string>(StringComparer.Ordinal) { _editingTextItemId };
        return null;
    }

    // =========================================================================
    // Rendering: Static Path (0% Idle) & 120Hz Live Path (_sceneCache blit + overlay)
    // =========================================================================

    public void RequestRedraw()
    {
        if (_disposed) return;
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame);
    }

    private void RenderCommittedSceneInto(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CanvasRenderTarget? backingTarget,
        float w,
        float h,
        float dpi,
        int maxNewTiles,
        int? commitStaleBudget,
        out bool hasPendingTiles)
    {
        hasPendingTiles = false;
        IReadOnlySet<string>? hiddenIds = GetHiddenItemIds();

        if (Doc.RenderMode == RenderMode.TileCache)
        {
            double rasterBudgetMs = _isPanning ? 3.5 : 5.0;
            Tiles.DrawScene(
                ds,
                creator,
                Doc,
                Background,
                Images,
                Overview,
                w,
                h,
                dpi,
                maxNewTiles,
                out hasPendingTiles,
                hiddenIds,
                commitStaleBudget,
                rasterBudgetMs);
        }
        else
        {
            Tiles.DrawDirectVector(
                ds,
                creator,
                Doc,
                Background,
                Images,
                w,
                h,
                dpi,
                backingTarget,
                hiddenIds);
        }
    }

    private void RenderStaticFrame(int maxNewTiles = MaxNewTilesPerFrame, int? commitStaleBudget = null)
    {
        if (_disposed) return;
        EnsureSwapChain();
        if (_swapChain == null || _viewportW < 2f || _viewportH < 2f) return;

        long t0 = Stopwatch.GetTimestamp();
        float dpi = CurrentDpi();
        bool hasPending = false;
        bool hasOverlay = Doc.Selection != null || _actionKind != ActionKind.None;

        try
        {
            if (hasOverlay && !(_isPinching || _isPanning))
            {
                // Refresh _sceneCache with committed scene, then composite + overlay in one atomic present
                EnsureSceneCache(_swapChain.Device, _viewportW, _viewportH, dpi);
                if (_sceneCache != null)
                {
                    using (CanvasDrawingSession cds = _sceneCache.CreateDrawingSession())
                    {
                        cds.Clear(AppPalette.DeskColor(Doc.DarkMode));
                        RenderCommittedSceneInto(
                            cds, _sceneCache, _sceneCache,
                            _viewportW, _viewportH, dpi,
                            maxNewTiles, commitStaleBudget,
                            out hasPending);
                    }
                    _sceneCacheDirty = false;

                    using (CanvasDrawingSession ds = _swapChain.CreateDrawingSession(AppPalette.DeskColor(Doc.DarkMode)))
                    {
                        ds.Transform = Matrix3x2.Identity;
                        ds.DrawImage(_sceneCache);
                        DrawLiveOverlay(ds, _swapChain, dpi);
                    }
                    _swapChain.Present(0);
                }
            }
            else
            {
                // Single-pass direct pan/zoom/static path straight into SwapChain (zero double-blit even with selection!)
                using (CanvasDrawingSession ds = _swapChain.CreateDrawingSession(AppPalette.DeskColor(Doc.DarkMode)))
                {
                    RenderCommittedSceneInto(
                        ds, _swapChain, backingTarget: null,
                        _viewportW, _viewportH, dpi,
                        maxNewTiles, commitStaleBudget,
                        out hasPending);
                    if (hasOverlay)
                        DrawLiveOverlay(ds, _swapChain, dpi);
                }
                _swapChain.Present(0);
                _sceneCacheDirty = true;
            }
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            HandleDeviceLostRecovery();
            return;
        }

        double drawMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        Perf.RecordFrame(drawMs);

        _hasPendingTiles = hasPending;
        if (hasPending || _frameDirty)
            EnsureVsyncLoop(true);
        else
            EnsureVsyncLoop(false);
        ScheduleOverviewRebuildIfNeeded();
    }

    private void RenderLiveFrame(ulong pointerTimestampUs = 0, long eventStartTick = 0)
    {
        if (_disposed) return;
        EnsureSwapChain();
        if (_swapChain == null || _viewportW < 2f || _viewportH < 2f) return;

        long drawStart = Stopwatch.GetTimestamp();
        float dpi = CurrentDpi();
        bool hasPending = false;

        try
        {
            EnsureSceneCache(_swapChain.Device, _viewportW, _viewportH, dpi);
            if (_sceneCache == null) return;

            if (_sceneCacheDirty)
            {
                using (CanvasDrawingSession cds = _sceneCache.CreateDrawingSession())
                {
                    cds.Clear(AppPalette.DeskColor(Doc.DarkMode));
                    RenderCommittedSceneInto(
                        cds, _sceneCache, _sceneCache,
                        _viewportW, _viewportH, dpi,
                        MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget,
                        out hasPending);
                }
                _sceneCacheDirty = false;
                if (hasPending)
                {
                    _hasPendingTiles = true;
                    EnsureVsyncLoop(true);
                }
            }

            // O(1) incremental live stroke update BEFORE opening SwapChain drawing session
            bool useIncrementalLive = _actionKind == ActionKind.Draw &&
                                      _filter != null &&
                                      (_drawTool == ToolKind.Pen || _drawTool == ToolKind.Highlighter);
            if (useIncrementalLive)
            {
                UpdateIncrementalLiveStroke(_swapChain.Device, dpi);
            }

            using (CanvasDrawingSession ds = _swapChain.CreateDrawingSession(AppPalette.DeskColor(Doc.DarkMode)))
            {
                ds.Transform = Matrix3x2.Identity;
                ds.DrawImage(_sceneCache);
                DrawLiveOverlay(ds, _swapChain, dpi);
            }

            _swapChain.Present(0);

            long endTick = Stopwatch.GetTimestamp();
            double frameMs = (endTick - drawStart) * 1000.0 / Stopwatch.Frequency;
            Perf.RecordFrame(frameMs);

            if (eventStartTick > 0)
            {
                double procMs = (endTick - eventStartTick) * 1000.0 / Stopwatch.Frequency;
                Perf.RecordPenEventToPresent(procMs, pointerTimestampUs);
            }
        }
        catch (Exception ex) when (_device != null && _device.IsDeviceLost(ex.HResult))
        {
            HandleDeviceLostRecovery();
        }
    }

    /// <summary>
    /// O(1) incremental live pen &amp; highlighter renderer: draws ONLY newly added segments
    /// onto <see cref="_liveStrokeTarget"/> at full opacity so compositing onto the SwapChain
    /// takes &lt; 0.4 ms regardless of stroke length (even 5,000+ points) and never darkens overlaps.
    /// </summary>
    private void UpdateIncrementalLiveStroke(CanvasDevice device, float dpi)
    {
        if (_filter == null) return;
        EnsureLiveStrokeTarget(device, _viewportW, _viewportH, dpi);
        if (_liveStrokeTarget == null) return;

        bool isHl = _drawTool == ToolKind.Highlighter;
        string colorKey = isHl ? Doc.Settings.HighlighterColor : Doc.Settings.PenColor;
        float width = isHl ? Doc.Settings.HighlighterWidth : Doc.Settings.PenWidth;
        Color baseColor = AppPalette.ResolveColor(colorKey, Doc.DarkMode);
        Color opaqueColor = Color.FromArgb(255, baseColor.R, baseColor.G, baseColor.B);

        if (_straightened)
        {
            IReadOnlyList<StrokePoint> straightPts = _filter.MakeStraightPoints();
            using CanvasDrawingSession lds = _liveStrokeTarget.CreateDrawingSession();
            lds.Clear(Color.FromArgb(0, 0, 0, 0));
            lds.Transform = Doc.View.GetWorldToScreenMatrix();
            if (straightPts.Count >= 2)
            {
                if (isHl)
                    lds.DrawLine(straightPts[0].Position, straightPts[^1].Position, opaqueColor, width, _liveHlCapStyle);
                else
                    DrawIncrementalPenSegment(lds, _liveStrokeTarget, straightPts[0], straightPts[^1], width, opaqueColor, drawStartCap: true);
            }
            else if (straightPts.Count == 1)
            {
                float r = GeometryBuilder.RadiusAt(straightPts[0].Pressure, width, isHl);
                lds.FillCircle(straightPts[0].Position, MathF.Max(0.25f, r), opaqueColor);
            }
            _liveStrokeWasStraightened = true;
            _liveStrokeHasContent = true;
            return;
        }

        IReadOnlyList<StrokePoint> pts = _filter.Points;
        int total = pts.Count;
        if (total == 0) return;

        bool fullRedraw = _liveStrokeWasStraightened || _liveStrokeDrawnCount == 0 || total < _liveStrokeDrawnCount;
        if (!fullRedraw && total == _liveStrokeDrawnCount)
            return;

        using (CanvasDrawingSession lds = _liveStrokeTarget.CreateDrawingSession())
        {
            if (fullRedraw)
            {
                lds.Clear(Color.FromArgb(0, 0, 0, 0));
                _liveStrokeDrawnCount = 0;
                _liveStrokeWasStraightened = false;
            }

            lds.Transform = Doc.View.GetWorldToScreenMatrix();

            if (total == 1)
            {
                float r = GeometryBuilder.RadiusAt(pts[0].Pressure, width, isHl);
                lds.FillCircle(pts[0].Position, MathF.Max(0.25f, r), opaqueColor);
            }
            else
            {
                int startIdx = Math.Max(1, _liveStrokeDrawnCount);
                if (isHl)
                {
                    for (int i = startIdx; i < total; i++)
                    {
                        lds.DrawLine(pts[i - 1].Position, pts[i].Position, opaqueColor, width, _liveHlCapStyle);
                    }
                }
                else
                {
                    for (int i = startIdx; i < total; i++)
                    {
                        DrawIncrementalPenSegment(
                            lds,
                            _liveStrokeTarget,
                            pts[i - 1],
                            pts[i],
                            width,
                            opaqueColor,
                            drawStartCap: i == 1 && _liveStrokeDrawnCount == 0);
                    }
                }
            }
        }

        _liveStrokeDrawnCount = total;
        _liveStrokeHasContent = true;
    }

    private void DrawIncrementalPenSegment(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokePoint a,
        StrokePoint b,
        float width,
        Color color,
        bool drawStartCap)
    {
        float ra = MathF.Max(0.2f, GeometryBuilder.RadiusAt(a.Pressure, width, false));
        float rb = MathF.Max(0.2f, GeometryBuilder.RadiusAt(b.Pressure, width, false));
        Vector2 pa = a.Position;
        Vector2 pb = b.Position;
        Vector2 d = pb - pa;
        float len = d.Length();

        if (len < 1e-3f)
        {
            ds.FillCircle(pb, MathF.Max(ra, rb), color);
            return;
        }

        if (MathF.Abs(ra - rb) < 0.08f)
        {
            ds.DrawLine(pa, pb, color, ra + rb, _liveRoundCapStyle);
            return;
        }

        Vector2 n = new(-d.Y / len, d.X / len);
        if (drawStartCap)
            ds.FillCircle(pa, ra, color);

        using (var pathBuilder = new CanvasPathBuilder(creator))
        {
            pathBuilder.BeginFigure(pa + n * ra);
            pathBuilder.AddLine(pb + n * rb);
            pathBuilder.AddLine(pb - n * rb);
            pathBuilder.AddLine(pa - n * ra);
            pathBuilder.EndFigure(CanvasFigureLoop.Closed);
            using CanvasGeometry quad = CanvasGeometry.CreatePath(pathBuilder);
            ds.FillGeometry(quad, color);
        }

        ds.FillCircle(pb, rb, color);
    }

    private void DrawLiveOverlay(CanvasDrawingSession ds, ICanvasResourceCreator creator, float dpi)
    {
        float dpiScale = dpi / 96f;
        float zoom = Doc.View.Zoom;
        float devScale = zoom * dpiScale;

        ds.Transform = Doc.View.GetWorldToScreenMatrix();

        // 1. Live Ink (O(1) Incremental Pen / Highlighter via _liveStrokeTarget, or live Washi-Tape)
        if (_actionKind == ActionKind.Draw && _filter != null)
        {
            if (_drawTool == ToolKind.Tape)
            {
                IReadOnlyList<StrokePoint> pts = _straightened
                    ? _filter.MakeStraightPoints()
                    : _filter.Points;
                if (_straightened || !_filter.IsTapTiny(zoom))
                {
                    TapeEngine.DrawLiveTape(
                        ds,
                        creator,
                        pts,
                        Doc.Settings.TapeWidth,
                        Doc.Settings.TapeColor,
                        Doc.Settings.TapePattern,
                        devScale,
                        Doc.DarkMode,
                        dpiScale);
                }
            }
            else if (_liveStrokeTarget != null && _liveStrokeHasContent)
            {
                float alpha = _drawTool == ToolKind.Highlighter
                    ? Math.Clamp(AppPalette.HighlighterEffectiveAlpha(Doc.DarkMode, Doc.Settings.HighlighterOpacity), 0.05f, 1f)
                    : Math.Clamp(Doc.Settings.PenOpacity, 0.05f, 1f);

                ds.Transform = Matrix3x2.Identity;
                ds.DrawImage(_liveStrokeTarget, 0f, 0f, _liveStrokeTarget.Bounds, alpha);
                ds.Transform = Doc.View.GetWorldToScreenMatrix();
            }
        }
        // 2. Live Shape / Graph / Custom Shape Preview
        else if (_actionKind == ActionKind.Shape)
        {
            DrawLiveShapePreview(ds, creator);
        }
        // 3. Live Lasso Polygon
        else if (_actionKind == ActionKind.Lasso && _lassoWorldPts.Count > 1)
        {
            SelectionEngine.DrawLassoOverlay(ds, creator, _lassoWorldPts, zoom, Doc.DarkMode);
        }
        // 4. Live Bend / Box Side Resize
        else if (_actionKind == ActionKind.Bend && (_bendPreview ?? _bendOriginal) is StrokeItem bendItem)
        {
            GeometryBuilder.DrawStroke(ds, creator, bendItem, Doc.DarkMode);
            WorldRect bb = bendItem.Bounds;
            if (!bb.IsEmpty)
            {
                var tempSel = new SelectionState { Bounds = bb, IsAuto = true };
                tempSel.Ids.Add(bendItem.Id);
                SelectionEngine.DrawSelectionFrame(ds, tempSel, zoom, Doc.DarkMode, ToolKind.Shape);
            }
            ShapeEngine.DrawEditHandles(ds, bendItem, zoom, Doc.DarkMode);
            return;
        }
        // 5. Live Eraser Ring
        else if (_actionKind == ActionKind.Erase)
        {
            ds.Transform = Matrix3x2.Identity;
            Vector2 sp = Doc.View.WorldToScreen(_eraserLastWorld.X, _eraserLastWorld.Y);
            Color ringColor = Doc.DarkMode
                ? Color.FromArgb(200, 200, 200, 200)
                : Color.FromArgb(200, 110, 110, 110);
            ds.FillCircle(sp, AppPalette.EraserRadiusDip, Color.FromArgb(26, 229, 57, 53));
            ds.DrawCircle(sp, AppPalette.EraserRadiusDip, ringColor, 1.2f);
            return;
        }

        // 6. Active Selection (resting or live Move / Scale)
        if (Doc.Selection != null && !Doc.Selection.IsEmpty)
        {
            bool moving = _actionKind == ActionKind.Move;
            bool scaling = _actionKind == ActionKind.Scale;

            if (moving || scaling)
            {
                DrawTransformedSelectionItems(ds, creator, devScale, dpiScale, moving, scaling);
                SelectionEngine.DrawSelectionFrame(
                    ds,
                    Doc.Selection,
                    zoom,
                    Doc.DarkMode,
                    Doc.ActiveTool,
                    moveDelta: moving ? _moveDelta : null,
                    liveScale: scaling ? (_scaleFactor, _scaleAnchor) : null);
            }
            else if (_actionKind != ActionKind.Draw && _actionKind != ActionKind.Shape)
            {
                SelectionEngine.DrawSelectionFrame(ds, Doc.Selection, zoom, Doc.DarkMode, Doc.ActiveTool);
                SelectionFacts facts = SelectionEngine.GetSelectionFacts(Doc.Selection, Doc.Items);
                if (facts.SingleEditShape != null)
                {
                    ShapeEngine.DrawEditHandles(ds, facts.SingleEditShape, zoom, Doc.DarkMode);
                }
            }
        }
    }

    private void DrawLiveShapePreview(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        if (_activeCustomTemplate != null)
        {
            CustomShapePlacement placement = CustomShapeEngine.ComputePlacement(
                _activeCustomTemplate,
                _shapeStartWorld,
                _shapeEndWorld,
                Doc.View.Zoom,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel);
            _customPreviewCache.DrawLivePreview(ds, creator, _activeCustomTemplate, placement, Doc.DarkMode);
            return;
        }

        if (!ModelWireKeys.TryParseShapeKind(_activeShapeKey, out ShapeKind kind))
            return;

        if (ShapeEngine.IsDragTooSmall(_shapeStartWorld, _shapeEndWorld, Doc.View.Zoom))
            return;

        float? customOp = MathF.Abs(Doc.Settings.PenOpacity - AppPalette.PenAlphaDefault) > 1e-4f
            ? Doc.Settings.PenOpacity
            : null;

        if (kind.IsGraph())
        {
            List<StrokeItem> strokes = GraphEngine.CreateGraphStrokes(
                kind,
                _shapeStartWorld,
                _shapeEndWorld,
                Doc.Settings.PenColor,
                Doc.Settings.PenWidth,
                customOp,
                Doc.Settings.Graph,
                _shapeShift || ShiftPressed,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel);

            for (int i = 0; i < strokes.Count; i++)
            {
                using StrokeItem s = strokes[i];
                GeometryBuilder.DrawStroke(ds, creator, s, Doc.DarkMode);
            }
        }
        else if (kind.IsBasic())
        {
            using StrokeItem? shape = ShapeEngine.CreateBasicShape(
                kind,
                _shapeStartWorld,
                _shapeEndWorld,
                Doc.Settings.PenColor,
                Doc.Settings.PenWidth,
                customOp,
                Doc.Settings.ShapeStyle,
                _shapeSeed,
                _shapeShift || ShiftPressed,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel);

            if (shape != null)
                GeometryBuilder.DrawStroke(ds, creator, shape, Doc.DarkMode);
        }
    }

    private void DrawTransformedSelectionItems(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        float devScale,
        float dpiScale,
        bool moving,
        bool scaling)
    {
        if (Doc.Selection == null) return;

        Matrix3x2 saved = ds.Transform;
        Matrix3x2 deltaXf = moving
            ? Matrix3x2.CreateTranslation(_moveDelta.X, _moveDelta.Y)
            : Matrix3x2.CreateTranslation(-_scaleAnchor.X, -_scaleAnchor.Y)
              * Matrix3x2.CreateScale(_scaleFactor)
              * Matrix3x2.CreateTranslation(_scaleAnchor.X, _scaleAnchor.Y);

        ds.Transform = deltaXf * saved;
        float effDevScale = devScale * (scaling ? _scaleFactor : 1f);

        List<CanvasItem> ordered = TapeEngine.GetPaintOrder(Doc.Items);
        for (int i = 0; i < ordered.Count; i++)
        {
            CanvasItem it = ordered[i];
            if (!Doc.Selection.Ids.Contains(it.Id)) continue;

            switch (it)
            {
                case ImageItem img:
                    Images.DrawImageItem(ds, creator, img, effDevScale, highQuality: false);
                    break;
                case TextItem txt:
                    TextEngine.DrawTextItem(ds, creator, txt, Doc.DarkMode);
                    break;
                case StrokeItem st when st.IsNoteMark:
                    NoteBadgeRenderer.DrawNoteBadge(ds, st, effDevScale, dpiScale);
                    break;
                case StrokeItem st when st.IsTape:
                    TapeEngine.DrawTape(ds, creator, st, effDevScale, Doc.DarkMode, flat: false, isLive: false, cullBox: null, dpiScale: dpiScale);
                    break;
                case StrokeItem st:
                    GeometryBuilder.DrawStroke(ds, creator, st, Doc.DarkMode);
                    break;
            }
        }

        ds.Transform = saved;
    }

    private void EnsureVsyncLoop(bool active)
    {
        if (active == _vsyncLoopAttached) return;
        _vsyncLoopAttached = active;
        if (active)
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        else
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void ScheduleVsyncFrame(int maxNewTiles, int? commitBudget = null)
    {
        if (_disposed) return;
        if (!_frameDirty)
        {
            _requestedMaxNewTiles = maxNewTiles;
            _requestedCommitBudget = commitBudget;
        }
        else
        {
            _requestedMaxNewTiles = _isPinching ? 0 : Math.Max(_requestedMaxNewTiles, maxNewTiles);
            if (commitBudget.HasValue)
                _requestedCommitBudget = Math.Max(_requestedCommitBudget ?? 0, commitBudget.Value);
        }

        _frameDirty = true;
        EnsureVsyncLoop(true);
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (_disposed || !_vsyncLoopAttached)
        {
            EnsureVsyncLoop(false);
            return;
        }

        if (!_frameDirty && !_hasPendingTiles)
        {
            EnsureVsyncLoop(false);
            return;
        }

        int budget = _isPinching
            ? 0
            : (_isPanning ? 1 : (_frameDirty ? _requestedMaxNewTiles : MaxNewTilesPerFrame));
        int? commitBudget = _frameDirty ? _requestedCommitBudget : null;

        _frameDirty = false;
        _requestedMaxNewTiles = MaxNewTilesPerFrame;
        _requestedCommitBudget = null;

        RenderStaticFrame(budget, commitBudget);
    }

    private void ScheduleOverviewRebuildIfNeeded()
    {
        if (_disposed || Doc.CurrentPage == null) return;
        Overview.ScheduleIdleRebuild(
            _dispatcher,
            () => (ICanvasResourceCreator?)_swapChain ?? _device,
            Doc,
            () => _actionKind != ActionKind.None || _gestureActive,
            Tiles.CreateOverviewPainter(Doc, Images));
    }

    private void OnImageDecoded(string imageId)
    {
        if (_disposed) return;
        Tiles.InvalidateImage(Doc, imageId);
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        // Coalesce multi-page PDF / image decode callbacks onto a single vblank redraw
        ScheduleVsyncFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
    }

    // =========================================================================
    // Unified Pointer Input (Surface Pen 120-240Hz, Multi-Touch, Mouse)
    // =========================================================================

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        long eventStartTick = Stopwatch.GetTimestamp();
        PointerPoint pt = e.GetCurrentPoint(_inputSurface);
        PointerDeviceType devType = e.Pointer.PointerDeviceType;
        double now = NowMs();

        if (devType == PointerDeviceType.Pen)
        {
            _penActiveUntilMs = Math.Max(_penActiveUntilMs, now + PalmRejectDownMs);
            OnPenArrived(now);
        }
        else if (devType == PointerDeviceType.Touch)
        {
            if (now < _penActiveUntilMs)
            {
                e.Handled = true;
                return;
            }

            PointerInteractionStarted?.Invoke();
            HandleTouchPressed(e, pt, now);
            return;
        }
        else if (devType == PointerDeviceType.Mouse)
        {
            // Ignore only extra XButton1/XButton2
            if (!pt.Properties.IsLeftButtonPressed &&
                !pt.Properties.IsMiddleButtonPressed &&
                !pt.Properties.IsRightButtonPressed)
                return;
        }

        PointerInteractionStarted?.Invoke();
        _inputSurface.CapturePointer(e.Pointer);
        StartPointerAction(e, pt, devType, eventStartTick);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        long eventStartTick = Stopwatch.GetTimestamp();
        PointerPoint current = e.GetCurrentPoint(_inputSurface);
        PointerDeviceType devType = e.Pointer.PointerDeviceType;
        double now = NowMs();

        if (devType == PointerDeviceType.Pen)
        {
            _penActiveUntilMs = Math.Max(_penActiveUntilMs, now + (_actionKind != ActionKind.None ? PalmRejectDownMs : PalmRejectMoveMs));
            if (_gestureActive && _actionKind == ActionKind.None)
                OnPenArrived(now);

            if (!current.IsInContact && _actionKind == ActionKind.None)
            {
                _hoverScreenPos = new Vector2((float)current.Position.X, (float)current.Position.Y);
                _hoverIsEraser = current.Properties.IsEraser || Doc.ActiveTool == ToolKind.Eraser;
                _hoverIsLasso = current.Properties.IsBarrelButtonPressed || current.Properties.IsRightButtonPressed || Doc.ActiveTool == ToolKind.Lasso;
                _hoverRadiusDip = MathF.Max(1.8f, Doc.ActiveWidth * 0.5f * Doc.View.Zoom);
                // Zero-redraw XAML hover dot: 0 GPU SwapChain blits while hovering at 240Hz!
                HoverCursorChanged?.Invoke(_hoverScreenPos, _hoverRadiusDip, _hoverIsEraser, _hoverIsLasso);
                return;
            }
        }
        else if (devType == PointerDeviceType.Touch)
        {
            if (now < _penActiveUntilMs)
            {
                e.Handled = true;
                return;
            }
            if (_touches.ContainsKey(e.Pointer.PointerId))
            {
                HandleTouchMoved(e, current, now);
                return;
            }
        }

        if (_actionKind == ActionKind.None || e.Pointer.PointerId != _activePointerId)
            return;

        if (_hoverScreenPos.HasValue)
        {
            _hoverScreenPos = null;
            HoverCursorChanged?.Invoke(null, 0f, false, false);
        }

        if (_actionKind == ActionKind.Draw && _filter != null)
        {
            // Retrieve ALL high-frequency coalesced Surface Pen samples (120-240Hz), reversed oldest -> newest!
            var intermediates = e.GetIntermediatePoints(_inputSurface);
            ulong latestTs = current.Timestamp;
            bool pushedAny = false;

            for (int i = intermediates.Count - 1; i >= 0; i--)
            {
                PointerPoint p = intermediates[i];
                float sx = (float)p.Position.X;
                float sy = (float)p.Position.Y;
                float pressure = devType == PointerDeviceType.Pen
                    ? Math.Clamp(p.Properties.Pressure, 0.05f, 1f)
                    : 0.5f;
                double tMs = p.Timestamp / 1000.0;

                if (_filter.AddSample(sx, sy, pressure, tMs))
                    pushedAny = true;

                if ((_drawTool == ToolKind.Highlighter || _drawTool == ToolKind.Tape) && !_straightened)
                {
                    if (Vector2.Distance(new Vector2(sx, sy), _holdAnchorScreen) > 4f)
                    {
                        _holdAnchorScreen = new Vector2(sx, sy);
                        ArmHoldStraighten();
                    }
                }
                latestTs = p.Timestamp;
            }

            if (pushedAny || _straightened)
                RenderLiveFrame(latestTs, eventStartTick);
        }
        else if (_actionKind == ActionKind.Shape)
        {
            _shapeEndWorld = Doc.View.ScreenToWorld((float)current.Position.X, (float)current.Position.Y);
            _shapeShift = ShiftPressed;
            RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Erase)
        {
            var intermediates = e.GetIntermediatePoints(_inputSurface);
            bool erasedAny = false;
            for (int i = intermediates.Count - 1; i >= 0; i--)
            {
                PointerPoint p = intermediates[i];
                Vector2 wpt = Doc.View.ScreenToWorld((float)p.Position.X, (float)p.Position.Y);
                if (EraseAlongSegment(_eraserLastWorld, wpt))
                    erasedAny = true;
                _eraserLastWorld = wpt;
            }
            if (erasedAny) _sceneCacheDirty = true;
            RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Pan)
        {
            float dx = (float)current.Position.X - _panStartScreen.X;
            float dy = (float)current.Position.Y - _panStartScreen.Y;
            Doc.View.Tx = _panStartTx + dx;
            Doc.View.Ty = _panStartTy + dy;
            _isPanning = true;
            _sceneCacheDirty = true;
            ScheduleVsyncFrame(maxNewTiles: 1);
            ViewChanged?.Invoke();
        }
        else if (_actionKind == ActionKind.Lasso)
        {
            var intermediates = e.GetIntermediatePoints(_inputSurface);
            bool added = false;
            for (int i = intermediates.Count - 1; i >= 0; i--)
            {
                float sx = (float)intermediates[i].Position.X;
                float sy = (float)intermediates[i].Position.Y;
                if (Vector2.Distance(new Vector2(sx, sy), _lassoLastScreen) >= 3f)
                {
                    _lassoLastScreen = new Vector2(sx, sy);
                    _lassoWorldPts.Add(Doc.View.ScreenToWorld(sx, sy));
                    added = true;
                }
            }
            if (added) RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Move && Doc.Selection != null)
        {
            float sx = (float)current.Position.X;
            float sy = (float)current.Position.Y;
            Vector2 wpt = Doc.View.ScreenToWorld(sx, sy);
            Vector2 rawDelta = wpt - _transformStartWorld;

            if (Doc.SnapToGrid)
            {
                var selectedItems = SelectionEngine.GetSelectionFacts(Doc.Selection, Doc.Items).SelectedItems;
                _moveDelta = SelectionEngine.ComputeSnappedMoveDelta(rawDelta, selectedItems, Doc.Items, Doc.Paper, Doc.TileZoomLevel);
            }
            else
            {
                _moveDelta = rawDelta;
            }

            if (Vector2.Distance(new Vector2(sx, sy), _transformStartScreen) > 3f)
                _moveMoved = true;

            RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Scale && Doc.Selection != null)
        {
            Vector2 wpt = Doc.View.ScreenToWorld((float)current.Position.X, (float)current.Position.Y);
            float d0 = Vector2.Distance(_transformStartWorld, _scaleAnchor);
            float d1 = Vector2.Distance(wpt, _scaleAnchor);
            float rawScale = d0 > 1e-4f ? Math.Clamp(d1 / d0, SelectionEngine.MinScaleFactor, SelectionEngine.MaxScaleFactor) : 1f;
            _scaleFactor = Doc.SnapToGrid
                ? SelectionEngine.ComputeSnappedScale(rawScale, _scaleAnchor, _scaleGridBox, Doc.Paper, Doc.TileZoomLevel)
                : rawScale;
            RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Bend && _bendOriginal != null)
        {
            float sx = (float)current.Position.X;
            float sy = (float)current.Position.Y;
            if (!_bendMoved && Vector2.Distance(new Vector2(sx, sy), _bendStartScreen) < 3f)
                return;
            _bendMoved = true;

            Vector2 targetWorld = Doc.View.ScreenToWorld(sx, sy) + _bendHandleOffsetWorld;
            StrokeItem? reshaped = ShapeEngine.ApplyHandleDrag(
                _bendOriginal,
                _bendHandle,
                targetWorld,
                Doc.View.Zoom,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel,
                out _);
            if (reshaped != null)
            {
                _bendPreview?.Dispose();
                _bendPreview = reshaped;
            }
            RenderLiveFrame(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Text)
        {
            _textEndScreen = new Vector2((float)current.Position.X, (float)current.Position.Y);
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        PointerDeviceType devType = e.Pointer.PointerDeviceType;
        if (devType == PointerDeviceType.Pen)
            _penActiveUntilMs = Math.Max(_penActiveUntilMs, NowMs() + 500.0);

        if (devType == PointerDeviceType.Touch && _touches.ContainsKey(e.Pointer.PointerId))
        {
            HandleTouchReleased(e, NowMs(), cancelled: false);
            return;
        }

        if (_actionKind != ActionKind.None && e.Pointer.PointerId == _activePointerId)
        {
            FinishActiveAction();
        }

        try { _inputSurface.ReleasePointerCapture(e.Pointer); } catch { }
        e.Handled = true;
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch && _touches.ContainsKey(e.Pointer.PointerId))
        {
            HandleTouchReleased(e, NowMs(), cancelled: true);
            return;
        }

        if (e.Pointer.PointerId == _activePointerId)
            CancelActiveAction();

        try { _inputSurface.ReleasePointerCapture(e.Pointer); } catch { }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _activePointerId && _actionKind != ActionKind.None)
            FinishActiveAction();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_hoverScreenPos.HasValue)
        {
            _hoverScreenPos = null;
            HoverCursorChanged?.Invoke(null, 0f, false, false);
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(_inputSurface);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        bool isHorizontal = pt.Properties.IsHorizontalMouseWheel || ShiftPressed;
        bool ctrl = CtrlPressed || Microsoft.UI.Input.InputKeyboardSource
            .GetKeyStateForCurrentThread(Windows.System.VirtualKey.Control)
            .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl)
        {
            float factor = MathF.Pow(1.0018f, delta);
            Doc.View.ZoomAt((float)pt.Position.X, (float)pt.Position.Y, Doc.View.Zoom * factor);
            _isPinching = true;
            ArmWheelZoomSettle();
        }
        else if (isHorizontal)
        {
            Doc.View.Tx += delta * 0.65f;
            _isPanning = true;
            ArmWheelZoomSettle();
        }
        else
        {
            Doc.View.Ty += delta * 0.65f;
            _isPanning = true;
            ArmWheelZoomSettle();
        }

        _sceneCacheDirty = true;
        ScheduleVsyncFrame(maxNewTiles: ctrl ? 0 : 1);
        ViewChanged?.Invoke();
        e.Handled = true;
    }

    private void ArmWheelZoomSettle()
    {
        _wheelSettleCts?.Cancel();
        _wheelSettleCts?.Dispose();
        var cts = new CancellationTokenSource();
        _wheelSettleCts = cts;
        _ = Task.Delay(140, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed) return;
                _isPinching = false;
                _isPanning = false;
                _sceneCacheDirty = true;
                ScheduleVsyncFrame(MaxNewTilesPerFrame);
            });
        }, TaskScheduler.Default);
    }

    // =========================================================================
    // Multi-Touch (Palm Rejection, 1-Finger Pan/Tap/Long-Press, 2-Finger Pinch & Undo)
    // =========================================================================

    private void OnPenArrived(double now)
    {
        CancelPasteHold();
        if (_gestureActive)
        {
            // Restore accidental palm-pan/zoom if pen arrived within 500ms (matches app.js penArrived!)
            if (now - _gestureStartMs < 500.0)
            {
                Doc.View.Tx = _gestureStartView.Tx;
                Doc.View.Ty = _gestureStartView.Ty;
                Doc.View.Zoom = _gestureStartView.Zoom;
                _sceneCacheDirty = true;
                RenderStaticFrame(MaxNewTilesPerFrame);
                ViewChanged?.Invoke();
            }
            _gestureActive = false;
            _touches.Clear();
        }
        if (_actionKind != ActionKind.None && _activeActionIsTouch)
            CancelActiveAction();
    }

    private void HandleTouchPressed(PointerRoutedEventArgs e, PointerPoint pt, double now)
    {
        if (_actionKind != ActionKind.None && !_activeActionIsTouch)
            return; // Pen or Mouse currently active

        _inputSurface.CapturePointer(e.Pointer);
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _touches[e.Pointer.PointerId] = new TouchTrack { X = x, Y = y, StartX = x, StartY = y };

        if (Doc.FingerDraw && _touches.Count == 1 && Doc.ActiveTool != ToolKind.Hand && !_gestureActive)
        {
            StartPointerAction(e, pt, PointerDeviceType.Touch, Stopwatch.GetTimestamp());
            _activeActionIsTouch = true;
            e.Handled = true;
            return;
        }

        // Second finger cancels active finger stroke and starts pinch-zoom gesture
        if (_actionKind != ActionKind.None && _activeActionIsTouch)
            CancelActiveAction();

        StartOrUpdateTouchGesture(now);
        if (_touches.Count == 1 && !Doc.FingerDraw)
            ArmPasteHold(x, y);
        else
            CancelPasteHold();

        e.Handled = true;
    }

    private void StartOrUpdateTouchGesture(double now)
    {
        if (_touches.Count == 0)
        {
            _gestureActive = false;
            return;
        }

        Vector2 center = ComputeTouchCenter(out float dist);
        if (!_gestureActive)
        {
            _gestureActive = true;
            _gestureStartMs = now;
            _gestureMaxFingers = _touches.Count;
            _gestureMoved = false;
            _gestureCancelled = false;
            _gestureHeldPaste = false;
            _gestureStartView = Doc.View.Clone();
        }
        else
        {
            _gestureMaxFingers = Math.Max(_gestureMaxFingers, _touches.Count);
        }

        _gestureAnchorScreen = center;
        _gestureAnchorDist = MathF.Max(10f, dist);
        _gestureAnchorTx = Doc.View.Tx;
        _gestureAnchorTy = Doc.View.Ty;
        _gestureAnchorZoom = Doc.View.Zoom;
    }

    private Vector2 ComputeTouchCenter(out float dist)
    {
        using var en = _touches.Values.GetEnumerator();
        if (!en.MoveNext()) { dist = 0f; return Vector2.Zero; }
        TouchTrack a = en.Current;
        if (!en.MoveNext()) { dist = 0f; return new Vector2(a.X, a.Y); }
        TouchTrack b = en.Current;
        dist = Hypot(b.X - a.X, b.Y - a.Y);
        return new Vector2((a.X + b.X) * 0.5f, (a.Y + b.Y) * 0.5f);
    }

    private void HandleTouchMoved(PointerRoutedEventArgs e, PointerPoint pt, double now)
    {
        if (!_touches.TryGetValue(e.Pointer.PointerId, out TouchTrack? tr)) return;
        tr.X = (float)pt.Position.X;
        tr.Y = (float)pt.Position.Y;

        if (_actionKind != ActionKind.None && _activeActionIsTouch && e.Pointer.PointerId == _activePointerId)
        {
            // Delegate single-finger drawing/tool move to normal path
            if (_actionKind == ActionKind.Draw && _filter != null)
            {
                if (_filter.AddSample(tr.X, tr.Y, 0.5f, pt.Timestamp / 1000.0))
                    RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Shape)
            {
                _shapeEndWorld = Doc.View.ScreenToWorld(tr.X, tr.Y);
                RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Erase)
            {
                Vector2 wpt = Doc.View.ScreenToWorld(tr.X, tr.Y);
                if (EraseAlongSegment(_eraserLastWorld, wpt)) _sceneCacheDirty = true;
                _eraserLastWorld = wpt;
                RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Lasso)
            {
                if (Vector2.Distance(new Vector2(tr.X, tr.Y), _lassoLastScreen) >= 3f)
                {
                    _lassoLastScreen = new Vector2(tr.X, tr.Y);
                    _lassoWorldPts.Add(Doc.View.ScreenToWorld(tr.X, tr.Y));
                    RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
                }
            }
            else if (_actionKind == ActionKind.Move && Doc.Selection != null)
            {
                Vector2 rawDelta = Doc.View.ScreenToWorld(tr.X, tr.Y) - _transformStartWorld;
                _moveDelta = Doc.SnapToGrid
                    ? SelectionEngine.ComputeSnappedMoveDelta(rawDelta, SelectionEngine.GetSelectionFacts(Doc.Selection, Doc.Items).SelectedItems, Doc.Items, Doc.Paper, Doc.TileZoomLevel)
                    : rawDelta;
                if (Vector2.Distance(new Vector2(tr.X, tr.Y), _transformStartScreen) > 3f) _moveMoved = true;
                RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Scale && Doc.Selection != null)
            {
                Vector2 wpt = Doc.View.ScreenToWorld(tr.X, tr.Y);
                float d0 = Vector2.Distance(_transformStartWorld, _scaleAnchor);
                float d1 = Vector2.Distance(wpt, _scaleAnchor);
                float rawS = d0 > 1e-4f ? Math.Clamp(d1 / d0, SelectionEngine.MinScaleFactor, SelectionEngine.MaxScaleFactor) : 1f;
                _scaleFactor = Doc.SnapToGrid
                    ? SelectionEngine.ComputeSnappedScale(rawS, _scaleAnchor, _scaleGridBox, Doc.Paper, Doc.TileZoomLevel)
                    : rawS;
                RenderLiveFrame(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Text)
            {
                _textEndScreen = new Vector2(tr.X, tr.Y);
            }
            e.Handled = true;
            return;
        }

        if (!_gestureActive) return;

        Vector2 center = ComputeTouchCenter(out float dist);
        if (Vector2.Distance(center, _gestureAnchorScreen) > 10f)
        {
            _gestureMoved = true;
            CancelPasteHold();
            if (_gestureHeldPaste)
            {
                _gestureHeldPaste = false;
                PointerInteractionStarted?.Invoke();
            }
        }

        if (_touches.Count >= 2 && _gestureAnchorDist > 0f)
        {
            if (MathF.Abs(dist - _gestureAnchorDist) > 12f)
                _gestureMoved = true;

            _isPinching = true;
            _isPanning = false;

            float z = Math.Clamp(_gestureAnchorZoom * (MathF.Max(10f, dist) / _gestureAnchorDist), ViewState.MinZoom, ViewState.MaxZoom);
            float wx = (_gestureAnchorScreen.X - _gestureAnchorTx) / _gestureAnchorZoom;
            float wy = (_gestureAnchorScreen.Y - _gestureAnchorTy) / _gestureAnchorZoom;
            Doc.View.Zoom = z;
            Doc.View.Tx = center.X - wx * z;
            Doc.View.Ty = center.Y - wy * z;
        }
        else
        {
            _isPinching = false;
            _isPanning = true;

            Doc.View.Tx = _gestureAnchorTx + (center.X - _gestureAnchorScreen.X);
            Doc.View.Ty = _gestureAnchorTy + (center.Y - _gestureAnchorScreen.Y);
        }

        _sceneCacheDirty = true;
        ScheduleVsyncFrame(maxNewTiles: _isPinching ? 0 : 1);
        ViewChanged?.Invoke();
        e.Handled = true;
    }

    private void HandleTouchReleased(PointerRoutedEventArgs e, double now, bool cancelled)
    {
        _touches.Remove(e.Pointer.PointerId);
        try { _inputSurface.ReleasePointerCapture(e.Pointer); } catch { }
        CancelPasteHold();

        if (_actionKind != ActionKind.None && _activeActionIsTouch && e.Pointer.PointerId == _activePointerId)
        {
            if (cancelled) CancelActiveAction();
            else FinishActiveAction();
            e.Handled = true;
            return;
        }

        if (!_gestureActive) { e.Handled = true; return; }
        if (cancelled) _gestureCancelled = true;

        if (_touches.Count == 0)
        {
            bool wasCancelled = _gestureCancelled;
            int maxFingers = _gestureMaxFingers;
            bool moved = _gestureMoved;
            double duration = now - _gestureStartMs;
            Vector2 tapScreen = _gestureAnchorScreen;
            _gestureActive = false;
            _isPinching = false;
            _isPanning = false;

            if (!wasCancelled && !moved && duration < 350.0)
            {
                if (maxFingers == 2)
                {
                    Undo();
                }
                else if (maxFingers == 1)
                {
                    HandleSingleFingerTap(tapScreen);
                }
            }

            _sceneCacheDirty = true;
            ScheduleVsyncFrame(MaxNewTilesPerFrame);
            ViewChanged?.Invoke();
        }
        else
        {
            // Smooth 2-to-1 finger transition: re-anchor remaining finger seamlessly for continuous 1-finger pan!
            _isPinching = _touches.Count >= 2;
            _isPanning = _touches.Count == 1;
            StartOrUpdateTouchGesture(now);
            _sceneCacheDirty = true;
            ScheduleVsyncFrame(maxNewTiles: _isPinching ? 0 : 1);
        }

        e.Handled = true;
    }

    private void HandleSingleFingerTap(Vector2 tapScreen)
    {
        Vector2 world = Doc.View.ScreenToWorld(tapScreen.X, tapScreen.Y);

        // 1. Text tool active -> tap creates or edits text
        if (Doc.ActiveTool == ToolKind.Text)
        {
            TextItem? existing = TextEngine.TextAt(Doc.Items, world);
            TextEditorRequested?.Invoke(existing, world, null);
            return;
        }

        // 2. Finger tap on marked Note content -> opens Note Card
        StrokeItem? note = NoteBadgeRenderer.NoteTargetAt(Doc.Items, world);
        if (note != null)
        {
            NoteCardRequested?.Invoke(note, NoteBadgeRenderer.GetNoteBox(note));
            return;
        }

        // 3. Finger tap on blurred Cornell notes column -> reveals
        if (Doc.CornellHideNotes && Doc.Paper.CornellNotesSheetAt(world.X, world.Y) >= 0)
        {
            SetCornellHide(false);
            return;
        }

        // 4. Finger tap on Washi-Tape -> toggles cover/uncover + opens TapeBubblePopup
        TryToggleTapeAt(world);
    }

    private void ArmPasteHold(float sx, float sy)
    {
        CancelPasteHold();
        var cts = new CancellationTokenSource();
        _pasteHoldCts = cts;
        _ = Task.Delay(PasteLongPressMs, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_disposed || !_gestureActive || _gestureMoved || _gestureCancelled || _touches.Count != 1 || _actionKind != ActionKind.None)
                    return;
                _gestureHeldPaste = true;
                Vector2 world = Doc.View.ScreenToWorld(sx, sy);
                PasteMenuRequested?.Invoke(new Vector2(sx, sy), world);
            });
        }, TaskScheduler.Default);
    }

    private void CancelPasteHold()
    {
        if (_pasteHoldCts != null)
        {
            try { _pasteHoldCts.Cancel(); } catch { }
            _pasteHoldCts.Dispose();
            _pasteHoldCts = null;
        }
    }

    // =========================================================================
    // Action Lifecycle (Draw, Shape, Erase, Lasso, Move, Scale, Bend, Text, Pan)
    // =========================================================================

    private enum SelectionHitKind { None, Move, Scale, Bend }

    private SelectionHitKind HitTestActiveSelection(Vector2 screenPt, Vector2 worldPt, out StrokeItem? editShape, out EditHandleKind editHandle)
    {
        editShape = null;
        editHandle = EditHandleKind.None;
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return SelectionHitKind.None;

        SelectionFacts facts = SelectionEngine.GetSelectionFacts(Doc.Selection, Doc.Items);
        if (facts.SingleEditShape != null)
        {
            EditHandleKind h = ShapeEngine.HitTestEditHandle(facts.SingleEditShape, screenPt, Doc.View);
            if (h != EditHandleKind.None)
            {
                editShape = facts.SingleEditShape;
                editHandle = h;
                return SelectionHitKind.Bend;
            }
        }

        if (SelectionEngine.HitScaleHandle(Doc.Selection, screenPt, Doc.View, Doc.ActiveTool))
            return SelectionHitKind.Scale;

        float margin = 6f / MathF.Max(Doc.View.Zoom, 0.01f);
        if (Doc.Selection.Bounds.Expand(margin).Contains(worldPt))
            return SelectionHitKind.Move;

        return SelectionHitKind.None;
    }

    private void StartPointerAction(PointerRoutedEventArgs e, PointerPoint pt, PointerDeviceType devType, long eventStartTick)
    {
        float sx = (float)pt.Position.X;
        float sy = (float)pt.Position.Y;
        var screenPt = new Vector2(sx, sy);
        Vector2 world = Doc.View.ScreenToWorld(sx, sy);

        ToolKind tool = Doc.ActiveTool;
        bool isPen = devType == PointerDeviceType.Pen;

        // Hardware Pen Tail -> Eraser; Pen Barrel Button -> Lasso!
        if (isPen && pt.Properties.IsEraser)
        {
            tool = ToolKind.Eraser;
        }
        else if (isPen && (pt.Properties.IsBarrelButtonPressed || pt.Properties.IsRightButtonPressed))
        {
            tool = ToolKind.Lasso;
        }
        else if (isPen && tool != ToolKind.Hand && !(tool == ToolKind.Shape && Doc.Selection?.IsAuto == true) &&
                 HitTestActiveSelection(screenPt, world, out _, out _) != SelectionHitKind.None)
        {
            // Pen inside existing non-auto selection moves/scales/bends it directly (like OneNote / NoteApp!)
            tool = ToolKind.Lasso;
        }

        // Mouse middle/right button or Spacebar -> Pan
        bool isMouseRight = devType == PointerDeviceType.Mouse && pt.Properties.IsRightButtonPressed;
        if (devType == PointerDeviceType.Mouse && (pt.Properties.IsMiddleButtonPressed || isMouseRight || SpacePressed))
        {
            tool = ToolKind.Hand;
        }

        _activePointerId = e.Pointer.PointerId;
        _activeActionIsTouch = devType == PointerDeviceType.Touch;
        _activePanIsRightButton = isMouseRight;
        if (_hoverScreenPos.HasValue)
        {
            _hoverScreenPos = null;
            HoverCursorChanged?.Invoke(null, 0f, false, false);
        }

        if (tool == ToolKind.Text)
        {
            ClearSelection();
            _actionKind = ActionKind.Text;
            _textStartScreen = screenPt;
            _textEndScreen = screenPt;
            _textStartWorld = world;
            return;
        }

        if (tool == ToolKind.Hand)
        {
            _actionKind = ActionKind.Pan;
            _panStartScreen = screenPt;
            _panStartTx = Doc.View.Tx;
            _panStartTy = Doc.View.Ty;
            return;
        }

        if (tool != ToolKind.Lasso && tool != ToolKind.Shape && Doc.Selection != null)
            ClearSelection();

        switch (tool)
        {
            case ToolKind.Pen:
            case ToolKind.Highlighter:
            case ToolKind.Tape:
            {
                _actionKind = ActionKind.Draw;
                _drawTool = tool;
                _straightened = Doc.Settings.IsStraightFor(tool);
                _drawAttachedTapeId = null;
                ResetLiveStrokeBuffer();

                if (tool != ToolKind.Tape)
                {
                    StrokeItem? coveredTape = TapeEngine.FindCoveredTapeAt(Doc.Items, world, Doc.View.Zoom);
                    if (coveredTape != null)
                        _drawAttachedTapeId = coveredTape.Id;
                }

                float pressure = isPen ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1f) : 0.5f;
                _filter = new OneEuroStrokeFilter(
                    Doc.Settings.Smoothing,
                    sx,
                    sy,
                    pressure,
                    pt.Timestamp / 1000.0,
                    Doc.View.ScreenToWorld);
                _holdAnchorScreen = screenPt;
                if (tool is ToolKind.Highlighter or ToolKind.Tape)
                    ArmHoldStraighten();

                RenderLiveFrame(pt.Timestamp, eventStartTick);
                break;
            }

            case ToolKind.Shape:
            {
                if (Doc.Selection != null)
                {
                    if (devType != PointerDeviceType.Touch &&
                        HitTestActiveSelection(screenPt, world, out StrokeItem? et, out EditHandleKind eh) == SelectionHitKind.Bend &&
                        et != null)
                    {
                        BeginBendAction(et, eh, screenPt, world);
                        return;
                    }
                    ClearSelection();
                }

                _activeShapeKey = Doc.Settings.ActiveShapeKey;
                _activeCustomTemplate = null;
                if (_activeShapeKey.StartsWith("custom:", StringComparison.Ordinal))
                {
                    string cid = _activeShapeKey["custom:".Length..];
                    _activeCustomTemplate = _customShapes.Find(s => string.Equals(s.Id, cid, StringComparison.Ordinal));
                    if (_activeCustomTemplate == null)
                    {
                        _activeShapeKey = "rect";
                        Doc.Settings.ActiveShapeKey = "rect";
                    }
                }

                _actionKind = ActionKind.Shape;
                _shapeStartWorld = world;
                _shapeEndWorld = world;
                _shapeShift = ShiftPressed;
                _shapeSeed = ShapeEngine.NextRandomSeed();
                RenderLiveFrame(pt.Timestamp, eventStartTick);
                break;
            }

            case ToolKind.Eraser:
            {
                _actionKind = ActionKind.Erase;
                _erasedIds.Clear();
                _eraserLastWorld = world;
                if (EraseAtWorld(world)) _sceneCacheDirty = true;
                RenderLiveFrame(pt.Timestamp, eventStartTick);
                break;
            }

            case ToolKind.Lasso:
            {
                if (Doc.Selection != null)
                {
                    SelectionHitKind hit = HitTestActiveSelection(screenPt, world, out StrokeItem? et, out EditHandleKind eh);
                    if (hit == SelectionHitKind.Bend && et != null)
                    {
                        BeginBendAction(et, eh, screenPt, world);
                        return;
                    }
                    if (hit == SelectionHitKind.Scale)
                    {
                        BeginScaleAction(world);
                        return;
                    }
                    if (hit == SelectionHitKind.Move)
                    {
                        BeginMoveAction(screenPt, world);
                        return;
                    }
                    ClearSelection();
                }

                _actionKind = ActionKind.Lasso;
                _lassoWorldPts.Clear();
                _lassoWorldPts.Add(world);
                _lassoLastScreen = screenPt;
                RenderLiveFrame(pt.Timestamp, eventStartTick);
                break;
            }
        }
    }

    private void BeginMoveAction(Vector2 screenPt, Vector2 worldPt)
    {
        if (Doc.Selection == null) return;
        _actionKind = ActionKind.Move;
        _transformStartScreen = screenPt;
        _transformStartWorld = worldPt;
        _moveDelta = Vector2.Zero;
        _moveMoved = false;

        InvalidateSelectedItemTiles();
        _sceneCacheDirty = true;
        SelectionChanged?.Invoke();
        RenderLiveFrame();
    }

    private void BeginScaleAction(Vector2 worldPt)
    {
        if (Doc.Selection == null) return;
        var selectedItems = SelectionEngine.GetSelectionFacts(Doc.Selection, Doc.Items).SelectedItems;
        _scaleGridBox = SelectionEngine.GridBox(selectedItems);
        WorldRect anchorBox = Doc.SnapToGrid && !_scaleGridBox.IsEmpty ? _scaleGridBox : Doc.Selection.Bounds;

        _actionKind = ActionKind.Scale;
        _scaleAnchor = new Vector2(anchorBox.Left, anchorBox.Top);
        _transformStartWorld = worldPt;
        _scaleFactor = 1f;

        InvalidateSelectedItemTiles();
        _sceneCacheDirty = true;
        SelectionChanged?.Invoke();
        RenderLiveFrame();
    }

    private void BeginBendAction(StrokeItem shape, EditHandleKind handle, Vector2 screenPt, Vector2 worldPt)
    {
        _actionKind = ActionKind.Bend;
        _bendOriginal = shape;
        _bendPreview?.Dispose();
        _bendPreview = null;
        _bendHandle = handle;
        Vector2 anchor = ShapeEngine.GetHandleAnchorWorld(shape, handle);
        _bendHandleOffsetWorld = anchor - worldPt;
        _bendStartScreen = screenPt;
        _bendMoved = false;

        Tiles.InvalidateBox(shape.Bounds.Expand(4f));
        _sceneCacheDirty = true;
        SelectionChanged?.Invoke();
        RenderLiveFrame();
    }

    private void ArmHoldStraighten()
    {
        CancelHoldStraighten();
        var cts = new CancellationTokenSource();
        _holdCts = cts;
        var filterRef = _filter;

        _ = Task.Delay(HoldStraightenMs, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled || _disposed) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (_actionKind == ActionKind.Draw && _filter == filterRef && _filter != null &&
                    !_straightened && _filter.Points.Count > 3)
                {
                    _straightened = true;
                    RenderLiveFrame();
                }
            });
        }, TaskScheduler.Default);
    }

    private void CancelHoldStraighten()
    {
        if (_holdCts != null)
        {
            try { _holdCts.Cancel(); } catch { }
            _holdCts.Dispose();
            _holdCts = null;
        }
    }

    private void FinishActiveAction()
    {
        CancelHoldStraighten();
        ActionKind kind = _actionKind;
        bool wasRightPan = _activePanIsRightButton;
        _actionKind = ActionKind.None;
        _activeActionIsTouch = false;
        _activePanIsRightButton = false;

        switch (kind)
        {
            case ActionKind.Draw when _filter != null:
            {
                ResetLiveStrokeBuffer();
                OneEuroStrokeFilter f = _filter;
                _filter = null;
                bool wasStraight = _straightened;
                _straightened = false;

                List<StrokePoint> pts;
                if (wasStraight)
                {
                    pts = f.MakeStraightPoints();
                }
                else
                {
                    f.CatchUp();
                    pts = f.Points;
                }

                // Tiny tap on Note "i" badge opens NoteCard instead of leaving a dot
                if (_drawTool != ToolKind.Tape && !wasStraight && f.IsTapTiny(Doc.View.Zoom))
                {
                    Vector2 tapWorld = Doc.View.ScreenToWorld(f.StartScreen.X, f.StartScreen.Y);
                    StrokeItem? badgeNote = NoteBadgeRenderer.NoteBadgeAt(Doc.Items, tapWorld, Doc.View.Zoom);
                    if (badgeNote != null)
                    {
                        RenderStaticFrame(MaxNewTilesPerFrame);
                        NoteCardRequested?.Invoke(badgeNote, NoteBadgeRenderer.GetNoteBox(badgeNote));
                        return;
                    }
                }

                // Tiny tap with Tape tool toggles existing tape + opens TapeBubblePopup
                if (_drawTool == ToolKind.Tape && !wasStraight && f.IsTapTiny(Doc.View.Zoom))
                {
                    Vector2 tapWorld = Doc.View.ScreenToWorld(f.StartScreen.X, f.StartScreen.Y);
                    RenderStaticFrame(MaxNewTilesPerFrame);
                    TryToggleTapeAt(tapWorld);
                    return;
                }

                if (pts.Count > 0)
                {
                    var stroke = new StrokeItem
                    {
                        Id = IdGenerator.NewId(),
                        Points = pts,
                        ColorKey = Doc.Settings.GetColorFor(_drawTool),
                        Width = Doc.Settings.GetWidthFor(_drawTool),
                        IsHighlighter = _drawTool == ToolKind.Highlighter,
                        TapePattern = _drawTool == ToolKind.Tape ? Doc.Settings.TapePattern : null,
                        IsTapeCovered = true,
                        AttachedToId = _drawTool == ToolKind.Tape ? null : _drawAttachedTapeId
                    };

                    if (_drawTool == ToolKind.Pen)
                        stroke.Opacity = Doc.Settings.PenOpacity;
                    else if (_drawTool == ToolKind.Highlighter)
                        stroke.Opacity = Doc.Settings.HighlighterOpacity;

                    stroke.RecomputeBounds();
                    List<CanvasItem> next = Doc.AppendItems([stroke]);
                    Doc.Commit(next);
                    Tiles.InvalidateBox(stroke.Bounds.Expand(4f));

                    // Incremental zero-rebuild update of OverviewCache when possible
                    if (_swapChain != null)
                    {
                        Overview.AppendStroke(_swapChain, Doc, stroke, Tiles.CreateOverviewPainter(Doc, Images));
                    }

                    CommitAndPresentAtomic();
                }
                else
                {
                    RenderStaticFrame(MaxNewTilesPerFrame);
                }
                break;
            }

            case ActionKind.Shape:
            {
                List<StrokeItem> created = BuildFinishedShapeStrokes();
                if (created.Count > 0)
                {
                    List<CanvasItem> next = Doc.AppendItems(created);
                    Doc.Commit(next);

                    var ids = new HashSet<string>(StringComparer.Ordinal);
                    for (int i = 0; i < created.Count; i++)
                    {
                        ids.Add(created[i].Id);
                        Tiles.InvalidateBox(created[i].Bounds.Expand(4f));
                    }

                    Overview.MarkDirty();
                    Doc.Selection = SelectionEngine.CreateSelection(
                        SelectionEngine.WithGroups(ids, Doc.Items),
                        Doc.Items,
                        isAuto: true);

                    CommitAndPresentAtomic();
                    SelectionChanged?.Invoke();
                }
                else
                {
                    RenderStaticFrame(MaxNewTilesPerFrame);
                }
                break;
            }

            case ActionKind.Erase:
            {
                if (_erasedIds.Count > 0)
                {
                    var idsCopy = new HashSet<string>(_erasedIds, StringComparer.Ordinal);
                    var dirtyBoxes = new List<WorldRect>();
                    var remaining = new List<CanvasItem>(Doc.Items.Count);
                    for (int i = 0; i < Doc.Items.Count; i++)
                    {
                        if (idsCopy.Contains(Doc.Items[i].Id))
                            dirtyBoxes.Add(Doc.Items[i].Bounds.Expand(4f));
                        else
                            remaining.Add(Doc.Items[i]);
                    }
                    _erasedIds.Clear();

                    List<StrokeItem> droppedNotes = Doc.Commit(remaining);
                    for (int i = 0; i < droppedNotes.Count; i++)
                        dirtyBoxes.Add(droppedNotes[i].Bounds.Expand(12f));

                    Tiles.InvalidateBoxes(dirtyBoxes);
                    Overview.MarkDirty();
                    CommitAndPresentAtomic();
                }
                else
                {
                    RenderStaticFrame(MaxNewTilesPerFrame);
                }
                break;
            }

            case ActionKind.Lasso:
            {
                StrokeItem? badgeNote = SelectionEngine.LassoTapNoteBadge(_lassoWorldPts, Doc.Items, Doc.View.Zoom);
                if (badgeNote != null)
                {
                    _lassoWorldPts.Clear();
                    RenderStaticFrame(MaxNewTilesPerFrame);
                    NoteCardRequested?.Invoke(badgeNote, NoteBadgeRenderer.GetNoteBox(badgeNote));
                    return;
                }

                HashSet<string> ids = SelectionEngine.LassoSelect(_lassoWorldPts, Doc.Items, Doc.View.Zoom);
                _lassoWorldPts.Clear();
                Doc.Selection = SelectionEngine.CreateSelection(ids, Doc.Items, isAuto: false);
                _sceneCacheDirty = true;
                RenderStaticFrame(MaxNewTilesPerFrame);
                SelectionChanged?.Invoke();
                break;
            }

            case ActionKind.Move:
            {
                if (Doc.Selection != null && _moveMoved && (_moveDelta.X != 0f || _moveDelta.Y != 0f))
                {
                    var oldBounds = Doc.Selection.Bounds;
                    List<CanvasItem> next = SelectionEngine.MoveSelection(Doc.Items, Doc.Selection.Ids, _moveDelta);
                    Doc.Commit(next);
                    Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);

                    Tiles.InvalidateBox(oldBounds.Expand(8f));
                    if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(8f));
                    Overview.MarkDirty();
                    CommitAndPresentAtomic();
                }
                else
                {
                    InvalidateSelectedItemTiles();
                    _sceneCacheDirty = true;
                    RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
                }
                SelectionChanged?.Invoke();
                break;
            }

            case ActionKind.Scale:
            {
                if (Doc.Selection != null && MathF.Abs(_scaleFactor - 1f) > 0.005f)
                {
                    var oldBounds = Doc.Selection.Bounds;
                    List<CanvasItem> next = SelectionEngine.ScaleSelection(Doc.Items, Doc.Selection.Ids, _scaleFactor, _scaleAnchor);
                    Doc.Commit(next);
                    Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);

                    Tiles.InvalidateBox(oldBounds.Expand(8f));
                    if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(8f));
                    Overview.MarkDirty();
                    CommitAndPresentAtomic();
                }
                else
                {
                    InvalidateSelectedItemTiles();
                    _sceneCacheDirty = true;
                    RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
                }
                SelectionChanged?.Invoke();
                break;
            }

            case ActionKind.Bend:
            {
                StrokeItem? orig = _bendOriginal;
                StrokeItem? prev = _bendPreview;
                _bendOriginal = null;
                _bendPreview = null;

                if (orig != null && _bendMoved && prev != null)
                {
                    var next = new List<CanvasItem>(Doc.Items.Count);
                    for (int i = 0; i < Doc.Items.Count; i++)
                        next.Add(string.Equals(Doc.Items[i].Id, orig.Id, StringComparison.Ordinal) ? prev : Doc.Items[i]);

                    Doc.Commit(next);
                    Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
                    Tiles.InvalidateBox(orig.Bounds.Expand(8f));
                    Tiles.InvalidateBox(prev.Bounds.Expand(8f));
                    Overview.MarkDirty();
                    CommitAndPresentAtomic();
                }
                else
                {
                    prev?.Dispose();
                    if (orig != null) Tiles.InvalidateBox(orig.Bounds.Expand(4f));
                    _sceneCacheDirty = true;
                    RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
                }
                SelectionChanged?.Invoke();
                break;
            }

            case ActionKind.Text:
            {
                float dragDxScreen = MathF.Abs(_textEndScreen.X - _textStartScreen.X);
                if (dragDxScreen < 14f)
                {
                    TextItem? existing = TextEngine.TextAt(Doc.Items, _textStartWorld);
                    TextEditorRequested?.Invoke(existing, _textStartWorld, null);
                }
                else
                {
                    float x0 = MathF.Min(_textStartScreen.X, _textEndScreen.X);
                    float y0 = _textStartScreen.Y;
                    Vector2 topLeftWorld = Doc.View.ScreenToWorld(x0, y0);
                    float widthWorld = MathF.Max(80f, dragDxScreen / MathF.Max(Doc.View.Zoom, 0.05f));
                    TextEditorRequested?.Invoke(null, topLeftWorld, widthWorld);
                }
                break;
            }

            case ActionKind.Pan:
            {
                _isPanning = false;
                bool didMove = MathF.Abs(Doc.View.Tx - _panStartTx) > 2f || MathF.Abs(Doc.View.Ty - _panStartTy) > 2f;
                if (wasRightPan && !didMove)
                {
                    Vector2 world = Doc.View.ScreenToWorld(_panStartScreen.X, _panStartScreen.Y);
                    PasteMenuRequested?.Invoke(_panStartScreen, world);
                }
                else if (didMove)
                {
                    _sceneCacheDirty = true;
                    ScheduleVsyncFrame(MaxNewTilesPerFrame);
                }
                ViewChanged?.Invoke();
                break;
            }
        }
    }

    private List<StrokeItem> BuildFinishedShapeStrokes()
    {
        if (_activeCustomTemplate != null)
        {
            return CustomShapeEngine.PlaceFromInteraction(
                _activeCustomTemplate,
                _shapeStartWorld,
                _shapeEndWorld,
                Doc.View.Zoom,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel);
        }

        if (!ModelWireKeys.TryParseShapeKind(_activeShapeKey, out ShapeKind kind))
            return new List<StrokeItem>();

        if (ShapeEngine.IsDragTooSmall(_shapeStartWorld, _shapeEndWorld, Doc.View.Zoom))
            return new List<StrokeItem>();

        float? customOp = MathF.Abs(Doc.Settings.PenOpacity - AppPalette.PenAlphaDefault) > 1e-4f
            ? Doc.Settings.PenOpacity
            : null;

        if (kind.IsGraph())
        {
            return GraphEngine.CreateGraphStrokes(
                kind,
                _shapeStartWorld,
                _shapeEndWorld,
                Doc.Settings.PenColor,
                Doc.Settings.PenWidth,
                customOp,
                Doc.Settings.Graph,
                _shapeShift || ShiftPressed,
                Doc.SnapToGrid,
                Doc.Paper,
                Doc.TileZoomLevel);
        }

        StrokeItem? basic = ShapeEngine.CreateBasicShape(
            kind,
            _shapeStartWorld,
            _shapeEndWorld,
            Doc.Settings.PenColor,
            Doc.Settings.PenWidth,
            customOp,
            Doc.Settings.ShapeStyle,
            _shapeSeed,
            _shapeShift || ShiftPressed,
            Doc.SnapToGrid,
            Doc.Paper,
            Doc.TileZoomLevel);

        return basic != null ? [basic] : new List<StrokeItem>();
    }

    public void CancelActiveAction()
    {
        CancelHoldStraighten();
        ActionKind kind = _actionKind;
        _actionKind = ActionKind.None;
        _activeActionIsTouch = false;

        if (kind == ActionKind.Erase && _erasedIds.Count > 0)
        {
            foreach (string id in _erasedIds) InvalidateItemById(id);
            _erasedIds.Clear();
        }
        else if (kind is ActionKind.Move or ActionKind.Scale)
        {
            InvalidateSelectedItemTiles();
        }
        else if (kind == ActionKind.Bend)
        {
            if (_bendOriginal != null) Tiles.InvalidateBox(_bendOriginal.Bounds.Expand(4f));
            _bendPreview?.Dispose();
            _bendPreview = null;
            _bendOriginal = null;
        }

        _filter = null;
        _straightened = false;
        _isPanning = false;
        _isPinching = false;
        ResetLiveStrokeBuffer();
        _lassoWorldPts.Clear();
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        SelectionChanged?.Invoke();
    }

    // =========================================================================
    // Eraser Hit-Testing
    // =========================================================================

    private bool EraseAlongSegment(Vector2 a, Vector2 b)
    {
        float radius = AppPalette.EraserRadiusDip / MathF.Max(Doc.View.Zoom, 0.05f);
        float dist = Vector2.Distance(a, b);
        int steps = Math.Clamp((int)MathF.Ceiling(dist / MathF.Max(2f, radius)), 1, 32);
        bool any = false;
        for (int s = 1; s <= steps; s++)
        {
            float t = (float)s / steps;
            if (EraseAtWorld(Vector2.Lerp(a, b, t)))
                any = true;
        }
        return any;
    }

    private bool EraseAtWorld(Vector2 worldPt)
    {
        float radius = AppPalette.EraserRadiusDip / MathF.Max(Doc.View.Zoom, 0.05f);
        HashSet<string> openTapes = TapeEngine.GetOpenTapeIds(Doc.Items);
        bool removed = false;

        for (int i = Doc.Items.Count - 1; i >= 0; i--)
        {
            if (Doc.Items[i] is not StrokeItem st || st.IsNoteMark || _erasedIds.Contains(st.Id))
                continue;
            if (!TapeEngine.IsItemShown(st, openTapes))
                continue;

            if (GeometryBuilder.HitTestStroke(st, worldPt, radius))
            {
                _erasedIds.Add(st.Id);
                Tiles.InvalidateBox(st.Bounds.Expand(4f));
                removed = true;

                // Erasing a tape also erases items written onto it
                if (st.IsTape)
                {
                    for (int j = 0; j < Doc.Items.Count; j++)
                    {
                        CanvasItem child = Doc.Items[j];
                        if (string.Equals(child.AttachedToId, st.Id, StringComparison.Ordinal) && _erasedIds.Add(child.Id))
                        {
                            Tiles.InvalidateBox(child.Bounds.Expand(4f));
                        }
                    }
                }
            }
        }

        return removed;
    }

    // =========================================================================
    // Public Document, View, Selection, Tape & Graph Commands
    // =========================================================================

    public void OpenPage(PageIndexEntry page, List<CanvasItem> items, List<ImageRecord> images)
    {
        CancelActiveAction();
        CancelPasteHold();
        _editingTextItemId = null;

        Images.Clear();
        Images.RegisterRecords(images);

        Doc.ResetForPage(page, items);
        Tiles.InvalidateAll();
        Overview.Drop();
        _sceneCacheDirty = true;

        if (page.View == null && Doc.Paper.HasFixedPaper && _viewportW > 40f && _viewportH > 40f)
        {
            FitToContent(sheetIndex: 0);
        }
        else
        {
            RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
            ViewChanged?.Invoke();
            StateChanged?.Invoke();
            SelectionChanged?.Invoke();
        }
    }

    public void ClosePage()
    {
        CancelActiveAction();
        CancelPasteHold();
        _editingTextItemId = null;
        Doc.Selection = null;
        Doc.CurrentPage = null;
        Doc.DisposeAllGeometries();
        Tiles.InvalidateAll();
        Overview.Drop();
        Images.Clear();
        _sceneCacheDirty = true;
    }

    private void CommitAndPresentAtomic()
    {
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        DocumentMutated?.Invoke(false);
        StateChanged?.Invoke();
    }

    public void CommitItems(
        List<CanvasItem> nextItems,
        int? newSheetCount = null,
        IEnumerable<WorldRect>? dirtyBoxes = null,
        bool invalidateAll = false)
    {
        List<StrokeItem> droppedNotes = Doc.Commit(nextItems, newSheetCount);
        if (invalidateAll)
        {
            Tiles.InvalidateAll();
        }
        else
        {
            if (dirtyBoxes != null) Tiles.InvalidateBoxes(dirtyBoxes);
            for (int i = 0; i < droppedNotes.Count; i++)
                Tiles.InvalidateBox(droppedNotes[i].Bounds.Expand(12f));
        }

        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
    }

    public void Undo()
    {
        CancelActiveAction();
        if (!Doc.CanUndo) return;
        Doc.Undo();
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
        ToastRequested?.Invoke("Rückgängig");
    }

    public void Redo()
    {
        CancelActiveAction();
        if (!Doc.CanRedo) return;
        Doc.Redo();
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
        ToastRequested?.Invoke("Wiederholt");
    }

    public void SetTool(ToolKind tool)
    {
        if (_actionKind != ActionKind.None && tool != Doc.ActiveTool)
            CancelActiveAction();

        Doc.ActiveTool = tool;
        if (tool != ToolKind.Lasso || Doc.Selection?.IsAuto == true)
            ClearSelection();
        else
            SelectionChanged?.Invoke();

        StateChanged?.Invoke();
    }

    public void SetPattern(BgPattern pattern)
    {
        if (Doc.Paper.Pattern == pattern) return;
        Doc.Paper.Pattern = pattern;
        if (Doc.CurrentPage != null)
            Doc.CurrentPage.Background = pattern;
        Doc.MarkDirty();
        Background.InvalidatePatterns();
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        CommitAndPresentAtomic();
    }

    public void SetDarkMode(bool dark)
    {
        if (Doc.DarkMode == dark) return;
        Doc.DarkMode = dark;
        Background.InvalidatePatterns();
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
        StateChanged?.Invoke();
    }

    public void SetRenderMode(RenderMode mode)
    {
        if (Doc.RenderMode == mode) return;
        Doc.RenderMode = mode;
        Perf.ResetMetrics();
        if (mode == RenderMode.TileCache) Tiles.InvalidateAll();
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
        StateChanged?.Invoke();
    }

    public void SetCornellHide(bool hide)
    {
        if (!Doc.Paper.IsCornell || Doc.CornellHideNotes == hide) return;
        Doc.CornellHideNotes = hide;
        for (int k = 0; k < Doc.Paper.EffectiveSheetCount; k++)
            Tiles.InvalidateBox(Doc.Paper.CornellNotesRect(k).Expand(8f));
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        ViewChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void AddSheet()
    {
        if (!Doc.Paper.HasFixedPaper) return;
        CancelActiveAction();
        ClearSelection();
        int cur = CurrentSheetIndex;
        List<CanvasItem> shifted = PdfPageManager.ShiftItemsBelowSheet(Doc.Items, Doc.Paper, cur, 1);
        Doc.Commit(shifted, Doc.Paper.EffectiveSheetCount + 1);
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        ShowSheet(cur + 1);
        DocumentMutated?.Invoke(false);
        StateChanged?.Invoke();
        ToastRequested?.Invoke($"Blatt {cur + 2} von {Doc.Paper.EffectiveSheetCount} eingefügt");
    }

    public void ShowSheet(int sheetIndex)
    {
        if (!Doc.Paper.HasFixedPaper) return;
        int clamped = Math.Clamp(sheetIndex, 0, Doc.Paper.EffectiveSheetCount - 1);
        WorldRect r = Doc.Paper.SheetRect(clamped);
        Doc.View.Ty = TopSafeInsetDip + 16f - r.Top * Doc.View.Zoom;
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget);
        ViewChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void ResetZoom()
    {
        if (_viewportW > 10f && _viewportH > 10f)
            Doc.View.ZoomAt(_viewportW * 0.5f, _viewportH * 0.5f, 1.0f);
        else
            Doc.View.Zoom = 1.0f;
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget);
        ViewChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void ZoomBy(float factor)
    {
        if (_viewportW > 10f && _viewportH > 10f)
            Doc.View.ZoomAt(_viewportW * 0.5f, _viewportH * 0.5f, Doc.View.Zoom * factor);
        else
            Doc.View.Zoom = Math.Clamp(Doc.View.Zoom * factor, ViewState.MinZoom, ViewState.MaxZoom);
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget);
        ViewChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public void FitToContent(int? sheetIndex = null)
    {
        WorldRect box = Doc.Paper.HasFixedPaper
            ? Doc.Paper.SheetRect(sheetIndex ?? CurrentSheetIndex)
            : Doc.ContentBounds();

        if (box.IsEmpty || _viewportW < 40f || _viewportH < 40f)
        {
            Doc.View.Tx = 0f;
            Doc.View.Ty = 0f;
            Doc.View.Zoom = 1f;
        }
        else
        {
            float top = TopSafeInsetDip + 20f;
            float zx = (_viewportW - 80f) / MathF.Max(10f, box.Width);
            float zy = (_viewportH - top - 40f) / MathF.Max(10f, box.Height);
            float z = Math.Clamp(MathF.Min(zx, zy), ViewState.MinZoom, 2.0f);

            Doc.View.Zoom = z;
            Doc.View.Tx = _viewportW * 0.5f - box.CenterX * z;
            Doc.View.Ty = top + (_viewportH - top) * 0.5f - box.CenterY * z;
        }

        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget);
        ViewChanged?.Invoke();
        StateChanged?.Invoke();
    }

    public Vector2 GetViewCenterWorld(float topInsetDip)
        => Doc.View.ScreenToWorld(_viewportW * 0.5f, topInsetDip + (_viewportH - topInsetDip) * 0.5f);

    public void ClearPage()
    {
        if (Doc.Items.Count == 0) return;
        CancelActiveAction();
        ClearSelection();
        Doc.Commit(new List<CanvasItem>());
        Tiles.InvalidateAll();
        Overview.Drop();
        CommitAndPresentAtomic();
        ToastRequested?.Invoke("Seite geleert");
    }

    // ---------- Selection Commands ----------

    public void ClearSelection()
    {
        if (_actionKind is ActionKind.Move or ActionKind.Scale or ActionKind.Bend)
            CancelActiveAction();
        if (Doc.Selection == null) return;
        Doc.Selection = null;
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame);
        SelectionChanged?.Invoke();
    }

    public void SetSelection(IReadOnlySet<string> ids, bool isAuto = false)
    {
        Doc.Selection = SelectionEngine.CreateSelection(ids, Doc.Items, isAuto);
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame);
        SelectionChanged?.Invoke();
    }

    public void RefreshSelection()
    {
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame);
        SelectionChanged?.Invoke();
    }

    public void DeleteSelection()
    {
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return;
        var ids = new HashSet<string>(Doc.Selection.Ids, StringComparer.Ordinal);
        WorldRect oldBounds = Doc.Selection.Bounds;
        ClearSelection();

        List<CanvasItem> next = SelectionEngine.DeleteSelection(Doc.Items, ids, out List<StrokeItem> dropped);
        Doc.Commit(next);
        Tiles.InvalidateBox(oldBounds.Expand(12f));
        for (int i = 0; i < dropped.Count; i++)
            Tiles.InvalidateBox(dropped[i].Bounds.Expand(12f));

        Overview.MarkDirty();
        CommitAndPresentAtomic();
    }

    public void DuplicateSelection()
    {
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return;
        List<CanvasItem> next = SelectionEngine.DuplicateSelection(
            Doc.Items,
            Doc.Selection.Ids,
            Doc.View.Zoom,
            Doc.SnapToGrid,
            Doc.Paper,
            Doc.TileZoomLevel,
            out HashSet<string> dupIds);

        Doc.Commit(next);
        Doc.Selection = SelectionEngine.CreateSelection(dupIds, Doc.Items, isAuto: false);
        if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(8f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
    }

    public void ApplyColorToSelection()
    {
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return;
        WorldRect b = Doc.Selection.Bounds;
        List<CanvasItem> next = SelectionEngine.ApplyColorAndOpacity(Doc.Items, Doc.Selection.Ids, Doc.Settings);
        Doc.Commit(next);
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        Tiles.InvalidateBox(b.Expand(8f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
    }

    public void ApplySizeToSelection()
    {
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return;
        WorldRect oldB = Doc.Selection.Bounds;
        List<CanvasItem> next = SelectionEngine.ApplyStrokeWidth(Doc.Items, Doc.Selection.Ids, Doc.Settings);
        Doc.Commit(next);
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        Tiles.InvalidateBox(oldB.Expand(12f));
        if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(12f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
    }

    public bool RestyleSelectedShapes(ShapeReshapeOverrides overrides, bool allowOutsideShapeTool = false)
    {
        if (Doc.Selection == null || Doc.Selection.IsEmpty) return false;
        if (!allowOutsideShapeTool && Doc.ActiveTool != ToolKind.Shape) return false;

        WorldRect oldB = Doc.Selection.Bounds;
        bool changed = false;
        var next = new List<CanvasItem>(Doc.Items.Count);
        for (int i = 0; i < Doc.Items.Count; i++)
        {
            CanvasItem it = Doc.Items[i];
            if (Doc.Selection.Ids.Contains(it.Id) && it is StrokeItem st && ShapeEngine.IsRestylable(st))
            {
                StrokeItem? reshaped = ShapeEngine.Reshape(st, overrides);
                if (reshaped != null)
                {
                    next.Add(reshaped);
                    changed = true;
                    continue;
                }
            }
            next.Add(it);
        }

        if (!changed) return false;
        Doc.Commit(next);
        Doc.Selection = SelectionEngine.RefreshSelection(Doc.Selection, Doc.Items);
        Tiles.InvalidateBox(oldB.Expand(12f));
        if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(12f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
        return true;
    }

    // ---------- Tape Commands ----------

    public bool TryToggleTapeAt(Vector2 worldPt)
    {
        StrokeItem? tape = TapeEngine.TapeAt(Doc.Items, worldPt, Doc.View.Zoom);
        if (tape == null) return false;

        List<CanvasItem>? next = TapeEngine.ToggleTape(Doc.Items, tape.Id, out List<WorldRect> dirtyBoxes);
        if (next != null)
        {
            Doc.ReplaceItems(next);
            Doc.MarkDirty();
            Tiles.InvalidateBoxes(dirtyBoxes);
            Overview.MarkDirty();
            _sceneCacheDirty = true;
            RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
            DocumentMutated?.Invoke(false);
        }

        if (Doc.FindItemById(tape.Id) is StrokeItem updated && updated.IsTape)
            TapeMenuRequested?.Invoke(updated);

        return true;
    }

    public void SetTapeCovered(string tapeId, bool covered)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal) { tapeId };
        List<CanvasItem>? next = TapeEngine.SetTapesCovered(Doc.Items, ids, covered, out List<WorldRect> dirtyBoxes);
        if (next == null) return;

        Doc.ReplaceItems(next);
        Doc.MarkDirty();
        Tiles.InvalidateBoxes(dirtyBoxes);
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        DocumentMutated?.Invoke(false);
    }

    public void SetAllTapesCovered(bool covered)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < Doc.Items.Count; i++)
        {
            if (Doc.Items[i] is StrokeItem st && st.IsTape)
                ids.Add(st.Id);
        }

        if (ids.Count == 0)
        {
            ToastRequested?.Invoke("Auf dieser Seite gibt es noch kein Tape");
            return;
        }

        List<CanvasItem>? next = TapeEngine.SetTapesCovered(Doc.Items, ids, covered, out List<WorldRect> dirtyBoxes);
        if (next == null) return;

        Doc.ReplaceItems(next);
        Doc.MarkDirty();
        Tiles.InvalidateBoxes(dirtyBoxes);
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        RenderStaticFrame(MaxNewTilesPerFrame, TileCache.DefaultCommitStaleBudget);
        DocumentMutated?.Invoke(false);
    }

    public void RecolorTape(string tapeId, string hex)
    {
        List<CanvasItem>? next = TapeEngine.RecolorTape(Doc.Items, tapeId, hex);
        if (next == null) return;

        WorldRect? box = Doc.FindItemById(tapeId)?.Bounds;
        Doc.Commit(next);
        if (box.HasValue) Tiles.InvalidateBox(box.Value.Expand(6f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
    }

    public void RepatternTape(string tapeId, TapePattern pattern)
    {
        List<CanvasItem>? next = TapeEngine.RepatternTape(Doc.Items, tapeId, pattern);
        if (next == null) return;

        WorldRect? box = Doc.FindItemById(tapeId)?.Bounds;
        Doc.Commit(next);
        if (box.HasValue) Tiles.InvalidateBox(box.Value.Expand(6f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
    }

    public void DeleteTape(string tapeId)
    {
        List<CanvasItem>? next = TapeEngine.DeleteTapeAndAttached(Doc.Items, tapeId, out List<WorldRect> dirtyBoxes);
        if (next == null) return;

        Doc.Commit(next);
        Tiles.InvalidateBoxes(dirtyBoxes);
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        ToastRequested?.Invoke("Tape entfernt · Rückgängig holt es zurück");
    }

    // ---------- Graph Live Edit ("Graph ändern") ----------

    public bool RebuildGraphInPlace(string groupId, GraphEditOverrides changes, bool mergeIntoCurrentUndoStep)
    {
        GraphRebuildResult? res = GraphEngine.RebuildGraph(Doc.Items, groupId, changes, Doc.Paper.Pattern);
        if (!res.HasValue) return false;

        WorldRect oldBounds = Doc.Selection?.Bounds ?? WorldRect.Empty;
        var keepIds = new HashSet<string>(StringComparer.Ordinal);
        if (Doc.Selection != null)
        {
            foreach (string id in Doc.Selection.Ids)
                if (!res.Value.OldIds.Contains(id))
                    keepIds.Add(id);
        }
        foreach (string id in res.Value.NewIds)
            keepIds.Add(id);

        if (mergeIntoCurrentUndoStep)
        {
            Doc.ReplaceItems(res.Value.NextItems);
            Doc.MarkDirty();
        }
        else
        {
            Doc.Commit(res.Value.NextItems);
        }

        Doc.Selection = SelectionEngine.CreateSelection(keepIds, Doc.Items, isAuto: false);
        if (!oldBounds.IsEmpty) Tiles.InvalidateBox(oldBounds.Expand(16f));
        if (Doc.Selection != null) Tiles.InvalidateBox(Doc.Selection.Bounds.Expand(16f));
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        SelectionChanged?.Invoke();
        return true;
    }

    // ---------- Stress Test & Export Helpers ----------

    public void AddStressStrokes(int count)
    {
        List<CanvasItem> added = StressTestGenerator.GenerateItems(count, Doc.Paper, Environment.TickCount);
        List<CanvasItem> next = Doc.AppendItems(added);
        Doc.Commit(next, Doc.Paper.EffectiveSheetCount);
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        CommitAndPresentAtomic();
        ToastRequested?.Invoke($"+{count} Test-Striche erzeugt ({Doc.Items.Count} Elemente gesamt)");
    }

    public void InvalidateAllAndRedraw()
    {
        Tiles.InvalidateAll();
        Overview.MarkDirty();
        _sceneCacheDirty = true;
        RenderStaticFrame(TileCache.InitialOpenTileBudget, TileCache.DefaultCommitStaleBudget);
    }

    private void InvalidateItemById(string? id)
    {
        if (string.IsNullOrEmpty(id)) return;
        CanvasItem? item = Doc.FindItemById(id);
        if (item != null)
            Tiles.InvalidateBox(item.Bounds.Expand(8f));
    }

    private void InvalidateSelectedItemTiles()
    {
        if (Doc.Selection == null) return;
        for (int i = 0; i < Doc.Items.Count; i++)
        {
            if (Doc.Selection.Ids.Contains(Doc.Items[i].Id))
                Tiles.InvalidateBox(Doc.Items[i].Bounds.Expand(6f));
        }
    }

    public ExportRenderOptions CreateExportRenderOptions(LocalLibraryStore store) => new()
    {
        Device = EnsureDevice(),
        Store = store,
        CustomSceneRenderer = (target, worldBox, scale, paper, bg, items, darkMode, cheapPreview, ct) =>
        {
            ct.ThrowIfCancellationRequested();
            PaperConfig renderPaper = paper.Pattern == bg
                ? paper
                : new PaperConfig
                {
                    Format = paper.Format,
                    Orientation = paper.Orientation,
                    Template = paper.Template,
                    Pattern = bg,
                    SheetCount = paper.SheetCount
                };

            Tiles.RenderRegionToTarget(
                target,
                items,
                renderPaper,
                Background,
                Images,
                worldBox,
                scale,
                darkMode,
                hideCornell: false,
                drawDeskAndShadow: false,
                highQuality: !cheapPreview,
                drawNoteBadges: !cheapPreview);
            return Task.CompletedTask;
        }
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        EnsureVsyncLoop(false);
        CancelHoldStraighten();
        CancelPasteHold();
        _wheelSettleCts?.Cancel();
        _wheelSettleCts?.Dispose();
        _bendPreview?.Dispose();
        _liveHlCapStyle.Dispose();
        _liveRoundCapStyle.Dispose();

        Images.ImageDecoded -= OnImageDecoded;
        _scenePanel.Loaded -= OnScenePanelLoaded;
        _scenePanel.SizeChanged -= OnScenePanelSizeChanged;
        _scenePanel.CompositionScaleChanged -= OnScenePanelCompositionScaleChanged;

        _inputSurface.PointerPressed -= OnPointerPressed;
        _inputSurface.PointerMoved -= OnPointerMoved;
        _inputSurface.PointerReleased -= OnPointerReleased;
        _inputSurface.PointerCanceled -= OnPointerCanceled;
        _inputSurface.PointerCaptureLost -= OnPointerCaptureLost;
        _inputSurface.PointerExited -= OnPointerExited;
        _inputSurface.PointerWheelChanged -= OnPointerWheelChanged;

        if (_device != null)
        {
            try { _device.DeviceLost -= OnDeviceLost; } catch { }
        }

        DisposeSwapChainAndCache();
        _customPreviewCache.Dispose();
        Overview.Dispose();
        Pdf.Dispose();
        Tiles.Dispose();
        Images.Dispose();
        TapeEngine.Dispose();
        TextEngine.Dispose();
        Background.Dispose();
        Doc.DisposeAllGeometries();
    }
}
