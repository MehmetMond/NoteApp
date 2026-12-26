using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using System.Diagnostics;
using System.Numerics;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.UI;

namespace NotizenWinUI.Engine;

public sealed class SceneRenderer : IDisposable
{
    private const double PalmRejectWindowMs = 420.0;
    private const int HoldStraightenMs = 450;
    private const int MaxNewTilesPerFrame = 4;

    private readonly CanvasControl _mainCanvas;
    private readonly CanvasSwapChainPanel _livePanel;
    private readonly UIElement _inputSurface;
    private readonly DispatcherQueue _dispatcher;

    private readonly BackgroundRenderer _bg = new();
    private readonly TileCache _tiles = new();
    private readonly PdfPageManager _pdf = new();

    public DocumentState Doc { get; } = new();
    public PerfMonitor Perf { get; } = new();

    public event Action? StateChanged;
    public event Action<string>? ToastRequested;

    private CanvasSwapChain? _swapChain;
    private CanvasDevice? _swapDevice;
    private float _viewportW;
    private float _viewportH;
    private float _dpiScale = 1.0f;
    private bool _hasCenteredInitially;
    private bool _mainDeviceReady;
    private bool _pendingTileLoopAttached;
    private bool _liveHasContent;
    private bool _disposed;

    // Input state
    private enum ActionKind { None, Draw, Shape, Erase, Pan }

    private ActionKind _actionKind = ActionKind.None;
    private uint _activePointerId;
    private bool _activeActionIsTouch;
    private bool _activeIsHighlighter;
    private OneEuroStrokeFilter? _filter;
    private bool _straightened;
    private Vector2 _holdAnchorScreen;
    private CancellationTokenSource? _holdCts;

    private Vector2 _shapeStartWorld;
    private Vector2 _shapeEndWorld;
    private bool _shapeShift;

    private Vector2 _panStartScreen;
    private float _panStartTx;
    private float _panStartTy;

    private Vector2 _eraserLastWorld;
    private readonly List<StrokeItem> _erasedInAction = new();

    private Vector2? _hoverScreenPos;
    private float _hoverRadiusDip = 4f;
    private bool _hoverIsEraser;

    // Multi-touch tracking (manual for 0-delay pan/pinch + palm rejection)
    private sealed class TouchTrack
    {
        public float X;
        public float Y;
        public float StartX;
        public float StartY;
        public double StartTimeMs;
    }

    private readonly Dictionary<uint, TouchTrack> _touches = new();
    private bool _pinchActive;
    private float _pinchStartDist;
    private float _pinchStartZoom;
    private Vector2 _pinchStartWorldCenter;
    private double _twoFingerStartMs;
    private bool _twoFingerMoved;
    private double _penActiveUntilMs;

    public bool SpacePressed { get; set; }
    public bool ShiftPressed { get; set; }
    public bool CtrlPressed { get; set; }

    public int CachedTileCount => _tiles.ActiveTileCount;
    public int CachedPdfBitmapCount => _pdf.CachedBitmapCount;
    public float DpiScale => _dpiScale;

    public SceneRenderer(
        CanvasControl mainCanvas,
        CanvasSwapChainPanel livePanel,
        UIElement inputSurface,
        DispatcherQueue dispatcher)
    {
        _mainCanvas = mainCanvas;
        _livePanel = livePanel;
        _inputSurface = inputSurface;
        _dispatcher = dispatcher;

        _mainCanvas.CreateResources += OnMainCreateResources;
        _mainCanvas.Draw += OnMainDraw;
        _mainCanvas.SizeChanged += OnCanvasSizeChanged;

        _livePanel.SizeChanged += OnLiveSizeChanged;
        _livePanel.CompositionScaleChanged += OnLiveCompositionScaleChanged;

        _inputSurface.PointerPressed += OnPointerPressed;
        _inputSurface.PointerMoved += OnPointerMoved;
        _inputSurface.PointerReleased += OnPointerReleased;
        _inputSurface.PointerCanceled += OnPointerCanceled;
        _inputSurface.PointerCaptureLost += OnPointerCaptureLost;
        _inputSurface.PointerExited += OnPointerExited;
        _inputSurface.PointerWheelChanged += OnPointerWheelChanged;

        _pdf.PageRendered += OnPdfPageRendered;
    }

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);

    private float CurrentDpi()
    {
        float scale = _dpiScale;
        if (_mainCanvas.XamlRoot != null)
        {
            scale = (float)_mainCanvas.XamlRoot.RasterizationScale;
            if (scale > 0.1f) _dpiScale = scale;
        }
        return 96f * MathF.Max(0.5f, _dpiScale);
    }

    private CanvasDevice? TryGetMainDevice()
    {
        if (!_mainDeviceReady || _disposed) return null;
        try { return _mainCanvas.Device; }
        catch { return null; }
    }

    // ---------- Canvas Lifecycle ----------

    private void OnMainCreateResources(CanvasControl sender, CanvasCreateResourcesEventArgs args)
    {
        _mainDeviceReady = true;
        if (args.Reason == CanvasCreateResourcesReason.DpiChanged ||
            args.Reason == CanvasCreateResourcesReason.NewDevice)
        {
            HandleDeviceOrDpiChanged();
        }
        EnsureSwapChain();
    }

    private void HandleDeviceOrDpiChanged()
    {
        _bg.InvalidatePatterns();
        _tiles.OnDeviceChanged();
        _pdf.OnDeviceChanged();
        Doc.DisposeAllGeometries();
        DisposeSwapChain();
        EnsureSwapChain();
        RequestMainRedraw();
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _viewportW = (float)e.NewSize.Width;
        _viewportH = (float)e.NewSize.Height;

        if (!_hasCenteredInitially && _viewportW > 100f && _viewportH > 100f)
        {
            _hasCenteredInitially = true;
            CenterDefaultView();
        }

        EnsureSwapChain();
        RequestMainRedraw();
    }

    private void OnLiveSizeChanged(object sender, SizeChangedEventArgs e)
    {
        EnsureSwapChain();
    }

    private void OnLiveCompositionScaleChanged(Microsoft.UI.Xaml.Controls.SwapChainPanel sender, object args)
    {
        float s = MathF.Max(0.5f, sender.CompositionScaleX);
        if (MathF.Abs(s - _dpiScale) > 0.01f)
        {
            _dpiScale = s;
            EnsureSwapChain();
            RequestMainRedraw();
        }
    }

    private void EnsureSwapChain()
    {
        if (_disposed) return;

        float w = (float)_livePanel.ActualWidth;
        float h = (float)_livePanel.ActualHeight;
        if (w < 2f || h < 2f) return;

        float dpi = CurrentDpi();
        CanvasDevice? device = TryGetMainDevice();
        if (device == null) return;

        if (_swapChain != null && ReferenceEquals(_swapDevice, device))
        {
            if (MathF.Abs((float)_swapChain.Size.Width - w) > 0.5f ||
                MathF.Abs((float)_swapChain.Size.Height - h) > 0.5f ||
                MathF.Abs(_swapChain.Dpi - dpi) > 0.5f)
            {
                try
                {
                    _swapChain.ResizeBuffers(w, h, dpi);
                    ClearLiveLayer();
                }
                catch
                {
                    DisposeSwapChain();
                }
            }
            if (_swapChain != null) return;
        }

        DisposeSwapChain();
        try
        {
            _swapDevice = device;
            _swapChain = new CanvasSwapChain(
                device,
                w,
                h,
                dpi,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                2,
                CanvasAlphaMode.Premultiplied);
            _livePanel.SwapChain = _swapChain;
            ClearLiveLayer();
        }
        catch
        {
            DisposeSwapChain();
        }
    }

    private void DisposeSwapChain()
    {
        if (_livePanel != null)
        {
            try { _livePanel.SwapChain = null; } catch { }
        }
        _swapChain?.Dispose();
        _swapChain = null;
        _swapDevice = null;
        _liveHasContent = false;
    }

    // ---------- Main Scene Draw (On-Demand, 0% Idle) ----------

    public void RequestMainRedraw()
    {
        if (!_disposed)
            _mainCanvas.Invalidate();
    }

    private void OnMainDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        if (_disposed) return;
        _mainDeviceReady = true;

        long t0 = Stopwatch.GetTimestamp();
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;
        if (w < 1f || h < 1f) return;

        _viewportW = w;
        _viewportH = h;
        float dpi = CurrentDpi();

        bool hasPending = false;
        try
        {
            if (Doc.RenderMode == RenderMode.TileCache)
            {
                _tiles.DrawScene(
                    args.DrawingSession,
                    sender,
                    Doc,
                    _bg,
                    _pdf,
                    w,
                    h,
                    dpi,
                    MaxNewTilesPerFrame,
                    out hasPending);
            }
            else
            {
                _tiles.DrawDirectVector(
                    args.DrawingSession,
                    sender,
                    Doc,
                    _bg,
                    _pdf,
                    w,
                    h,
                    dpi);
            }
        }
        catch (Exception ex) when (TryGetMainDevice() is CanvasDevice dev && dev.IsDeviceLost(ex.HResult))
        {
            HandleDeviceOrDpiChanged();
            return;
        }

        double drawMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        Perf.RecordFrame(drawMs);

        SetPendingTileLoop(hasPending);
    }

    private void SetPendingTileLoop(bool active)
    {
        if (active == _pendingTileLoopAttached) return;
        _pendingTileLoopAttached = active;
        if (active)
            CompositionTarget.Rendering += OnCompositionTargetRendering;
        else
            CompositionTarget.Rendering -= OnCompositionTargetRendering;
    }

    private void OnCompositionTargetRendering(object? sender, object e)
    {
        if (_disposed || !_pendingTileLoopAttached)
        {
            SetPendingTileLoop(false);
            return;
        }
        _mainCanvas.Invalidate();
    }

    // ---------- Ultra-Low-Latency DirectX SwapChain Live Layer ----------

    private void RenderLiveLayer(ulong pointerTimestampUs = 0, long eventStartTick = 0)
    {
        if (_disposed) return;
        EnsureSwapChain();
        if (_swapChain == null) return;

        bool hasAnything =
            _actionKind == ActionKind.Draw ||
            _actionKind == ActionKind.Shape ||
            _actionKind == ActionKind.Erase ||
            _hoverScreenPos.HasValue;

        if (!hasAnything && !_liveHasContent) return;

        long drawStart = Stopwatch.GetTimestamp();
        try
        {
            using (CanvasDrawingSession ds = _swapChain.CreateDrawingSession(Colors.Transparent))
            {
                if (_actionKind == ActionKind.Draw && _filter != null)
                {
                    ds.Transform = Doc.View.GetWorldToScreenMatrix();
                    IReadOnlyList<StrokePoint> pts = _straightened
                        ? _filter.MakeStraightPoints()
                        : _filter.Points;
                    float op = _activeIsHighlighter ? Doc.HighlighterOpacity : Doc.PenOpacity;
                    GeometryBuilder.DrawLivePoints(
                        ds,
                        _swapChain,
                        pts,
                        _activeIsHighlighter ? Doc.HighlighterColor : Doc.PenColor,
                        _activeIsHighlighter ? Doc.HighlighterWidth : Doc.PenWidth,
                        op,
                        _activeIsHighlighter,
                        Doc.DarkMode);
                }
                else if (_actionKind == ActionKind.Shape)
                {
                    ds.Transform = Doc.View.GetWorldToScreenMatrix();
                    using var preview = GeometryBuilder.BuildShapeStroke(
                        Doc.ActiveShape,
                        _shapeStartWorld,
                        _shapeEndWorld,
                        Doc.PenColor,
                        Doc.PenWidth,
                        Doc.PenOpacity,
                        _shapeShift || ShiftPressed,
                        Doc.SnapToGrid,
                        Doc.Paper);
                    GeometryBuilder.DrawStroke(ds, _swapChain, preview, Doc.DarkMode);
                }
                else if (_actionKind == ActionKind.Erase)
                {
                    ds.Transform = Matrix3x2.Identity;
                    Vector2 sp = Doc.View.WorldToScreen(_eraserLastWorld.X, _eraserLastWorld.Y);
                    var ringColor = Doc.DarkMode
                        ? Color.FromArgb(200, 255, 120, 120)
                        : Color.FromArgb(210, 210, 50, 50);
                    ds.FillCircle(sp, 14f, Color.FromArgb(35, 229, 57, 53));
                    ds.DrawCircle(sp, 14f, ringColor, 1.5f);
                }

                // Crisp pen hover dot (screen DIP space)
                if (_hoverScreenPos.HasValue && _actionKind == ActionKind.None)
                {
                    ds.Transform = Matrix3x2.Identity;
                    Vector2 hp = _hoverScreenPos.Value;
                    if (_hoverIsEraser)
                    {
                        ds.DrawCircle(hp, 14f, Color.FromArgb(180, 229, 57, 53), 1.5f);
                    }
                    else
                    {
                        Color c = AppPalette.ResolveColor(Doc.ActiveColorKey, Doc.DarkMode);
                        float r = Math.Clamp(_hoverRadiusDip, 2.5f, 24f);
                        ds.FillCircle(hp, r, Color.FromArgb(90, c.R, c.G, c.B));
                        ds.DrawCircle(hp, r, Color.FromArgb(210, c.R, c.G, c.B), 1.2f);
                    }
                }
            }

            _swapChain.Present(0);
            _liveHasContent = hasAnything;

            long endTick = Stopwatch.GetTimestamp();
            double liveDrawMs = (endTick - drawStart) * 1000.0 / Stopwatch.Frequency;
            Perf.RecordFrame(liveDrawMs);

            if (eventStartTick > 0)
            {
                double procMs = (endTick - eventStartTick) * 1000.0 / Stopwatch.Frequency;
                Perf.RecordPenEventToPresent(procMs, pointerTimestampUs);
            }
        }
        catch (Exception ex) when (_swapDevice != null && _swapDevice.IsDeviceLost(ex.HResult))
        {
            HandleDeviceOrDpiChanged();
        }
    }

    private void ClearLiveLayer()
    {
        if (_swapChain == null) return;
        try
        {
            using (_swapChain.CreateDrawingSession(Colors.Transparent)) { }
            _swapChain.Present(0);
            _liveHasContent = false;
        }
        catch
        {
            DisposeSwapChain();
        }
    }

    // ---------- Pointer Input (Surface Pen, Multi-Touch, Mouse) ----------

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        long eventStartTick = Stopwatch.GetTimestamp();
        PointerPoint pt = e.GetCurrentPoint(_inputSurface);
        var devType = e.Pointer.PointerDeviceType;
        double now = NowMs();

        if (devType == PointerDeviceType.Pen)
        {
            _penActiveUntilMs = now + PalmRejectWindowMs;
            // Cancel any ongoing touch gesture immediately when pen touches down
            if (_pinchActive || _activeActionIsTouch)
            {
                CancelActiveAction();
                _touches.Clear();
                _pinchActive = false;
            }
        }
        else if (devType == PointerDeviceType.Touch)
        {
            // Palm rejection while pen is near or just lifted
            if (now < _penActiveUntilMs)
            {
                e.Handled = true;
                return;
            }

            HandleTouchPressed(e, pt, now);
            return;
        }

        _inputSurface.CapturePointer(e.Pointer);
        StartPointerAction(e, pt, devType, eventStartTick);
        e.Handled = true;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        long eventStartTick = Stopwatch.GetTimestamp();
        PointerPoint current = e.GetCurrentPoint(_inputSurface);
        var devType = e.Pointer.PointerDeviceType;
        double now = NowMs();

        if (devType == PointerDeviceType.Pen)
        {
            _penActiveUntilMs = now + PalmRejectWindowMs;

            // Hover feedback when pen tip isn't pressed
            if (!current.IsInContact && _actionKind == ActionKind.None)
            {
                _hoverScreenPos = new Vector2((float)current.Position.X, (float)current.Position.Y);
                _hoverIsEraser = current.Properties.IsEraser || Doc.ActiveTool == ToolKind.Eraser;
                _hoverRadiusDip = MathF.Max(2.5f, Doc.ActiveWidth * 0.5f * Doc.View.Zoom);
                RenderLiveLayer();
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

        _hoverScreenPos = null;

        if (_actionKind == ActionKind.Draw && _filter != null)
        {
            // Retrieve ALL high-frequency coalesced Surface Pen samples (120-240 Hz)!
            var intermediates = e.GetIntermediatePoints(_inputSurface);
            ulong latestTs = current.Timestamp;
            bool pushedAny = false;

            // GetIntermediatePoints returns newest-first in WinUI 3! Iterate in reverse (oldest -> newest).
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

                if (_activeIsHighlighter && !_straightened)
                {
                    if (Vector2.Distance(new Vector2(sx, sy), _holdAnchorScreen) > 5f)
                    {
                        _holdAnchorScreen = new Vector2(sx, sy);
                        ArmHoldStraighten();
                    }
                }
                latestTs = p.Timestamp;
            }

            if (pushedAny || _straightened)
            {
                RenderLiveLayer(latestTs, eventStartTick);
            }
        }
        else if (_actionKind == ActionKind.Shape)
        {
            _shapeEndWorld = Doc.View.ScreenToWorld((float)current.Position.X, (float)current.Position.Y);
            _shapeShift = ShiftPressed;
            RenderLiveLayer(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Erase)
        {
            var intermediates = e.GetIntermediatePoints(_inputSurface);
            bool erasedAny = false;
            for (int i = intermediates.Count - 1; i >= 0; i--)
            {
                var p = intermediates[i];
                Vector2 wpt = Doc.View.ScreenToWorld((float)p.Position.X, (float)p.Position.Y);
                if (EraseAlongSegment(_eraserLastWorld, wpt))
                    erasedAny = true;
                _eraserLastWorld = wpt;
            }
            if (erasedAny) RequestMainRedraw();
            RenderLiveLayer(current.Timestamp, eventStartTick);
        }
        else if (_actionKind == ActionKind.Pan)
        {
            float dx = (float)current.Position.X - _panStartScreen.X;
            float dy = (float)current.Position.Y - _panStartScreen.Y;
            Doc.View.Tx = _panStartTx + dx;
            Doc.View.Ty = _panStartTy + dy;
            RequestMainRedraw();
            StateChanged?.Invoke();
        }

        e.Handled = true;
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        var devType = e.Pointer.PointerDeviceType;
        if (devType == PointerDeviceType.Pen)
            _penActiveUntilMs = NowMs() + PalmRejectWindowMs;

        if (devType == PointerDeviceType.Touch && _touches.ContainsKey(e.Pointer.PointerId))
        {
            HandleTouchReleased(e, NowMs());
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
        if (_touches.Remove(e.Pointer.PointerId))
        {
            if (_touches.Count < 2) _pinchActive = false;
        }
        if (e.Pointer.PointerId == _activePointerId)
        {
            CancelActiveAction();
        }
        try { _inputSurface.ReleasePointerCapture(e.Pointer); } catch { }
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerId == _activePointerId && _actionKind != ActionKind.None)
        {
            FinishActiveAction();
        }
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_hoverScreenPos.HasValue)
        {
            _hoverScreenPos = null;
            if (_actionKind == ActionKind.None)
                ClearLiveLayer();
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        PointerPoint pt = e.GetCurrentPoint(_inputSurface);
        int delta = pt.Properties.MouseWheelDelta;
        if (delta == 0) return;

        bool isHorizontal = pt.Properties.IsHorizontalMouseWheel || ShiftPressed;

        if (CtrlPressed)
        {
            float factor = MathF.Pow(1.0016f, delta);
            Doc.View.ZoomAt((float)pt.Position.X, (float)pt.Position.Y, Doc.View.Zoom * factor);
        }
        else if (isHorizontal)
        {
            Doc.View.Tx += delta * 0.65f;
        }
        else
        {
            Doc.View.Ty += delta * 0.65f;
        }

        RequestMainRedraw();
        StateChanged?.Invoke();
        e.Handled = true;
    }

    // ---------- Multi-Touch (1-Finger Pan / 2-Finger Pinch-Zoom + 2-Finger Tap Undo) ----------

    private void HandleTouchPressed(PointerRoutedEventArgs e, PointerPoint pt, double now)
    {
        _inputSurface.CapturePointer(e.Pointer);
        float x = (float)pt.Position.X;
        float y = (float)pt.Position.Y;

        _touches[e.Pointer.PointerId] = new TouchTrack
        {
            X = x,
            Y = y,
            StartX = x,
            StartY = y,
            StartTimeMs = now
        };

        if (_touches.Count == 1)
        {
            if (Doc.FingerDraw)
            {
                StartPointerAction(e, pt, PointerDeviceType.Touch, Stopwatch.GetTimestamp());
                _activeActionIsTouch = true;
            }
            else
            {
                // 1-finger pan
                _actionKind = ActionKind.Pan;
                _activePointerId = e.Pointer.PointerId;
                _activeActionIsTouch = true;
                _panStartScreen = new Vector2(x, y);
                _panStartTx = Doc.View.Tx;
                _panStartTy = Doc.View.Ty;
            }
        }
        else if (_touches.Count == 2)
        {
            // Cancel accidental 1-finger draw/pan when 2nd finger lands
            CancelActiveAction();
            BeginPinch(now);
        }

        e.Handled = true;
    }

    private void BeginPinch(double now)
    {
        using var en = _touches.Values.GetEnumerator();
        if (!en.MoveNext()) return;
        var a = en.Current;
        if (!en.MoveNext()) return;
        var b = en.Current;

        float mx = (a.X + b.X) * 0.5f;
        float my = (a.Y + b.Y) * 0.5f;
        _pinchStartDist = MathF.Max(10f, Hypot(b.X - a.X, b.Y - a.Y));
        _pinchStartZoom = Doc.View.Zoom;
        _pinchStartWorldCenter = Doc.View.ScreenToWorld(mx, my);
        _pinchActive = true;
        _twoFingerStartMs = now;
        _twoFingerMoved = false;
    }

    private void HandleTouchMoved(PointerRoutedEventArgs e, PointerPoint pt, double now)
    {
        if (!_touches.TryGetValue(e.Pointer.PointerId, out var tr)) return;
        tr.X = (float)pt.Position.X;
        tr.Y = (float)pt.Position.Y;

        if (_pinchActive && _touches.Count >= 2)
        {
            using var en = _touches.Values.GetEnumerator();
            en.MoveNext();
            var a = en.Current;
            en.MoveNext();
            var b = en.Current;

            if (Hypot(a.X - a.StartX, a.Y - a.StartY) > 12f ||
                Hypot(b.X - b.StartX, b.Y - b.StartY) > 12f)
            {
                _twoFingerMoved = true;
            }

            float dist = MathF.Max(10f, Hypot(b.X - a.X, b.Y - a.Y));
            float mx = (a.X + b.X) * 0.5f;
            float my = (a.Y + b.Y) * 0.5f;

            float newZoom = Math.Clamp(_pinchStartZoom * (dist / _pinchStartDist), ViewState.MinZoom, ViewState.MaxZoom);
            Doc.View.Zoom = newZoom;
            Doc.View.Tx = mx - _pinchStartWorldCenter.X * newZoom;
            Doc.View.Ty = my - _pinchStartWorldCenter.Y * newZoom;

            RequestMainRedraw();
            StateChanged?.Invoke();
            e.Handled = true;
            return;
        }

        // Single finger active action delegates to normal move path
        if (_touches.Count == 1 && e.Pointer.PointerId == _activePointerId)
        {
            if (_actionKind == ActionKind.Pan)
            {
                Doc.View.Tx = _panStartTx + (tr.X - _panStartScreen.X);
                Doc.View.Ty = _panStartTy + (tr.Y - _panStartScreen.Y);
                RequestMainRedraw();
                StateChanged?.Invoke();
            }
            else if (_actionKind == ActionKind.Draw && _filter != null)
            {
                if (_filter.AddSample(tr.X, tr.Y, 0.5f, pt.Timestamp / 1000.0))
                    RenderLiveLayer(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Shape)
            {
                _shapeEndWorld = Doc.View.ScreenToWorld(tr.X, tr.Y);
                RenderLiveLayer(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            else if (_actionKind == ActionKind.Erase)
            {
                Vector2 wpt = Doc.View.ScreenToWorld(tr.X, tr.Y);
                if (EraseAlongSegment(_eraserLastWorld, wpt))
                    RequestMainRedraw();
                _eraserLastWorld = wpt;
                RenderLiveLayer(pt.Timestamp, Stopwatch.GetTimestamp());
            }
            e.Handled = true;
        }
    }

    private void HandleTouchReleased(PointerRoutedEventArgs e, double now)
    {
        _touches.Remove(e.Pointer.PointerId);
        try { _inputSurface.ReleasePointerCapture(e.Pointer); } catch { }

        if (_pinchActive)
        {
            if (_touches.Count == 0)
            {
                bool wasTap = !_twoFingerMoved && (now - _twoFingerStartMs) < 320.0;
                _pinchActive = false;
                if (wasTap)
                {
                    Undo();
                }
            }
            e.Handled = true;
            return;
        }

        if (e.Pointer.PointerId == _activePointerId && _actionKind != ActionKind.None)
        {
            FinishActiveAction();
        }
        e.Handled = true;
    }

    // ---------- Action Lifecycle ----------

    private void StartPointerAction(PointerRoutedEventArgs e, PointerPoint pt, PointerDeviceType devType, long eventStartTick)
    {
        float sx = (float)pt.Position.X;
        float sy = (float)pt.Position.Y;
        Vector2 world = Doc.View.ScreenToWorld(sx, sy);

        ToolKind tool = Doc.ActiveTool;

        // Surface Pen hardware tail eraser auto-overrides tool!
        if (devType == PointerDeviceType.Pen && pt.Properties.IsEraser)
            tool = ToolKind.Eraser;
        // Mouse middle/right button or Spacebar -> Pan
        else if (devType == PointerDeviceType.Mouse &&
                 (pt.Properties.IsMiddleButtonPressed || pt.Properties.IsRightButtonPressed || SpacePressed))
            tool = ToolKind.Hand;

        _activePointerId = e.Pointer.PointerId;
        _activeActionIsTouch = devType == PointerDeviceType.Touch;
        _hoverScreenPos = null;

        switch (tool)
        {
            case ToolKind.Pen:
            case ToolKind.Highlighter:
                _actionKind = ActionKind.Draw;
                _activeIsHighlighter = tool == ToolKind.Highlighter;
                _straightened = false;
                float pressure = devType == PointerDeviceType.Pen
                    ? Math.Clamp(pt.Properties.Pressure, 0.05f, 1f)
                    : 0.5f;
                _filter = new OneEuroStrokeFilter(
                    Doc.Smoothing,
                    sx,
                    sy,
                    pressure,
                    pt.Timestamp / 1000.0,
                    Doc.View.ScreenToWorld);
                _holdAnchorScreen = new Vector2(sx, sy);
                if (_activeIsHighlighter) ArmHoldStraighten();
                RenderLiveLayer(pt.Timestamp, eventStartTick);
                break;

            case ToolKind.Shape:
                _actionKind = ActionKind.Shape;
                _shapeStartWorld = world;
                _shapeEndWorld = world;
                _shapeShift = ShiftPressed;
                RenderLiveLayer(pt.Timestamp, eventStartTick);
                break;

            case ToolKind.Eraser:
                _actionKind = ActionKind.Erase;
                _erasedInAction.Clear();
                _eraserLastWorld = world;
                if (EraseAtWorld(world)) RequestMainRedraw();
                RenderLiveLayer(pt.Timestamp, eventStartTick);
                break;

            case ToolKind.Hand:
                _actionKind = ActionKind.Pan;
                _panStartScreen = new Vector2(sx, sy);
                _panStartTx = Doc.View.Tx;
                _panStartTy = Doc.View.Ty;
                break;
        }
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
                    RenderLiveLayer();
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
        _actionKind = ActionKind.None;
        _activeActionIsTouch = false;

        if (kind == ActionKind.Draw && _filter != null)
        {
            List<StrokePoint> pts;
            if (_straightened)
            {
                pts = _filter.MakeStraightPoints();
            }
            else
            {
                _filter.CatchUp();
                pts = _filter.Points;
            }

            if (pts.Count > 0)
            {
                var stroke = new StrokeItem
                {
                    Points = pts,
                    ColorKey = _activeIsHighlighter ? Doc.HighlighterColor : Doc.PenColor,
                    Width = _activeIsHighlighter ? Doc.HighlighterWidth : Doc.PenWidth,
                    Opacity = _activeIsHighlighter ? Doc.HighlighterOpacity : Doc.PenOpacity,
                    IsHighlighter = _activeIsHighlighter
                };
                stroke.RecomputeBounds();
                Doc.Strokes.Add(stroke);
                Doc.PushUndo(new UndoEntry(UndoKind.AddStrokes, [stroke]));
                _tiles.InvalidateBox(stroke.Bounds);
                RequestMainRedraw();
                StateChanged?.Invoke();
            }
            _filter = null;
            _straightened = false;
            ClearLiveLayer();
        }
        else if (kind == ActionKind.Shape)
        {
            if (Vector2.Distance(_shapeStartWorld, _shapeEndWorld) > 2f / Doc.View.Zoom)
            {
                var shape = GeometryBuilder.BuildShapeStroke(
                    Doc.ActiveShape,
                    _shapeStartWorld,
                    _shapeEndWorld,
                    Doc.PenColor,
                    Doc.PenWidth,
                    Doc.PenOpacity,
                    _shapeShift || ShiftPressed,
                    Doc.SnapToGrid,
                    Doc.Paper);
                Doc.Strokes.Add(shape);
                Doc.PushUndo(new UndoEntry(UndoKind.AddStrokes, [shape]));
                _tiles.InvalidateBox(shape.Bounds);
                RequestMainRedraw();
                StateChanged?.Invoke();
            }
            ClearLiveLayer();
        }
        else if (kind == ActionKind.Erase)
        {
            if (_erasedInAction.Count > 0)
            {
                Doc.PushUndo(new UndoEntry(UndoKind.RemoveStrokes, [.. _erasedInAction]));
                _erasedInAction.Clear();
                StateChanged?.Invoke();
            }
            ClearLiveLayer();
        }
    }

    private void CancelActiveAction()
    {
        CancelHoldStraighten();
        if (_actionKind == ActionKind.Erase && _erasedInAction.Count > 0)
        {
            // Restore erased strokes on cancel
            foreach (var s in _erasedInAction)
            {
                Doc.Strokes.Add(s);
                _tiles.InvalidateBox(s.Bounds);
            }
            _erasedInAction.Clear();
            RequestMainRedraw();
        }

        _actionKind = ActionKind.None;
        _activeActionIsTouch = false;
        _filter = null;
        _straightened = false;
        ClearLiveLayer();
    }

    private bool EraseAlongSegment(Vector2 a, Vector2 b)
    {
        float radius = 14f / Doc.View.Zoom;
        float dist = Vector2.Distance(a, b);
        int steps = Math.Clamp((int)MathF.Ceiling(dist / MathF.Max(2f, radius * 0.5f)), 1, 32);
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
        float radius = 14f / Doc.View.Zoom;
        bool removed = false;
        for (int i = Doc.Strokes.Count - 1; i >= 0; i--)
        {
            var st = Doc.Strokes[i];
            if (GeometryBuilder.HitTestStroke(st, worldPt, radius))
            {
                Doc.Strokes.RemoveAt(i);
                _erasedInAction.Add(st);
                _tiles.InvalidateBox(st.Bounds);
                removed = true;
            }
        }
        return removed;
    }

    // ---------- Public Commands ----------

    public void Undo()
    {
        if (Doc.UndoStack.Count == 0) return;
        var entry = Doc.UndoStack.Pop();
        Doc.RedoStack.Push(entry);

        switch (entry.Kind)
        {
            case UndoKind.AddStrokes:
                foreach (var s in entry.Strokes)
                {
                    Doc.Strokes.Remove(s);
                    _tiles.InvalidateBox(s.Bounds);
                }
                break;

            case UndoKind.RemoveStrokes:
                foreach (var s in entry.Strokes)
                {
                    Doc.Strokes.Add(s);
                    _tiles.InvalidateBox(s.Bounds);
                }
                break;

            case UndoKind.ReplaceAll:
                Doc.Strokes.Clear();
                if (entry.PreviousAll != null)
                    Doc.Strokes.AddRange(entry.PreviousAll);
                _tiles.InvalidateAll();
                break;
        }

        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke("Rückgängig");
    }

    public void Redo()
    {
        if (Doc.RedoStack.Count == 0) return;
        var entry = Doc.RedoStack.Pop();
        Doc.UndoStack.Push(entry);

        switch (entry.Kind)
        {
            case UndoKind.AddStrokes:
                foreach (var s in entry.Strokes)
                {
                    Doc.Strokes.Add(s);
                    _tiles.InvalidateBox(s.Bounds);
                }
                break;

            case UndoKind.RemoveStrokes:
                foreach (var s in entry.Strokes)
                {
                    Doc.Strokes.Remove(s);
                    _tiles.InvalidateBox(s.Bounds);
                }
                break;

            case UndoKind.ReplaceAll:
                Doc.Strokes.Clear();
                Doc.Strokes.AddRange(entry.Strokes);
                _tiles.InvalidateAll();
                break;
        }

        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke("Wiederholt");
    }

    public void ClearPage()
    {
        if (Doc.Strokes.Count == 0 && Doc.PdfPages.Count == 0) return;

        if (Doc.Strokes.Count > 0)
        {
            var prev = new List<StrokeItem>(Doc.Strokes);
            Doc.Strokes.Clear();
            Doc.PushUndo(new UndoEntry(UndoKind.ReplaceAll, new List<StrokeItem>(), prev));
        }

        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke("Striche geleert");
    }

    public void ClearPdf()
    {
        _pdf.Clear();
        Doc.PdfPages.Clear();
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void AddSheet()
    {
        Doc.Paper.Format = PaperFormat.A4;
        Doc.Paper.SheetCount++;
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke($"Blatt {Doc.Paper.SheetCount} hinzugefügt");
    }

    public void SetPaperFormat(PaperFormat format)
    {
        if (Doc.Paper.Format == format) return;
        Doc.Paper.Format = format;
        if (format == PaperFormat.A4) CenterDefaultView();
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void SetPattern(BgPattern pattern)
    {
        if (Doc.Paper.Pattern == pattern) return;
        Doc.Paper.Pattern = pattern;
        _bg.InvalidatePatterns();
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void SetDarkMode(bool dark)
    {
        if (Doc.DarkMode == dark) return;
        Doc.DarkMode = dark;
        _bg.InvalidatePatterns();
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void SetRenderMode(RenderMode mode)
    {
        if (Doc.RenderMode == mode) return;
        Doc.RenderMode = mode;
        Perf.ResetMetrics();
        if (mode == RenderMode.TileCache) _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke(mode == RenderMode.TileCache
            ? "Modus: Direct2D GPU Kachel-Cache"
            : "Modus: Direct2D GPU Direkt-Vektor");
    }

    public void CenterDefaultView()
    {
        Doc.View.Zoom = 1.0f;
        if (Doc.Paper.Format == PaperFormat.A4 && _viewportW > 50f)
        {
            Doc.View.Tx = MathF.Max(24f, (_viewportW - PaperConfig.A4Width) * 0.5f);
            Doc.View.Ty = 28f;
        }
        else
        {
            Doc.View.Tx = _viewportW * 0.5f;
            Doc.View.Ty = _viewportH * 0.5f;
        }
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void ResetZoom()
    {
        if (_viewportW > 10f && _viewportH > 10f)
            Doc.View.ZoomAt(_viewportW * 0.5f, _viewportH * 0.5f, 1.0f);
        else
            Doc.View.Zoom = 1.0f;
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void FitToContent()
    {
        var box = Doc.ContentBounds();
        if (box.IsEmpty || _viewportW < 40f || _viewportH < 40f)
        {
            CenterDefaultView();
            return;
        }

        float pad = 40f;
        float zx = (_viewportW - pad * 2f) / MathF.Max(10f, box.Width);
        float zy = (_viewportH - pad * 2f) / MathF.Max(10f, box.Height);
        float z = Math.Clamp(MathF.Min(zx, zy), ViewState.MinZoom, 2.0f);

        Doc.View.Zoom = z;
        Doc.View.Tx = (_viewportW - box.Width * z) * 0.5f - box.Left * z;
        Doc.View.Ty = (_viewportH - box.Height * z) * 0.5f - box.Top * z;
        RequestMainRedraw();
        StateChanged?.Invoke();
    }

    public void AddStressStrokes(int count)
    {
        var added = NoteStorage.GenerateStressStrokes(count, Doc.Paper, Environment.TickCount);
        Doc.Strokes.AddRange(added);
        Doc.PushUndo(new UndoEntry(UndoKind.AddStrokes, added));
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke($"+{count} Test-Striche erzeugt ({Doc.Strokes.Count} gesamt)");
    }

    public async Task ImportPdfAsync(StorageFile file)
    {
        if (TryGetMainDevice() == null) return;
        ToastRequested?.Invoke($"Lade PDF: {file.Name} …");

        var pages = await _pdf.LoadPdfAsync(file, _mainCanvas, _dispatcher);
        if (pages.Count == 0)
        {
            ToastRequested?.Invoke("PDF konnte nicht geladen werden");
            return;
        }

        Doc.PdfPages.Clear();
        Doc.PdfPages.AddRange(pages);
        Doc.Paper.Format = PaperFormat.Infinite;

        // Fit first page cleanly into viewport width
        var first = pages[0].Bounds;
        float targetZoom = _viewportW > 120f
            ? Math.Clamp((_viewportW - 80f) / first.Width, 0.4f, 1.5f)
            : 1.0f;
        Doc.View.Zoom = targetZoom;
        Doc.View.Tx = MathF.Max(20f, (_viewportW - first.Width * targetZoom) * 0.5f);
        Doc.View.Ty = 24f;

        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke($"PDF geladen: {pages.Count} Seiten ({file.Name})");
    }

    private void OnPdfPageRendered(WorldRect bounds)
    {
        if (_disposed) return;
        _tiles.InvalidateBox(bounds.Expand(4f));
        RequestMainRedraw();
    }

    public async Task SaveNoteAsync(string path)
    {
        await NoteStorage.SaveAsync(path, Doc);
        ToastRequested?.Invoke("Notiz gespeichert");
    }

    public async Task LoadNoteAsync(string path)
    {
        await NoteStorage.LoadAsync(path, Doc);
        _bg.InvalidatePatterns();
        _tiles.InvalidateAll();
        RequestMainRedraw();
        StateChanged?.Invoke();
        ToastRequested?.Invoke($"Geladen: {Doc.Strokes.Count} Striche");
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        SetPendingTileLoop(false);
        CancelHoldStraighten();

        _pdf.PageRendered -= OnPdfPageRendered;
        _mainCanvas.CreateResources -= OnMainCreateResources;
        _mainCanvas.Draw -= OnMainDraw;
        _mainCanvas.SizeChanged -= OnCanvasSizeChanged;
        _livePanel.SizeChanged -= OnLiveSizeChanged;
        _livePanel.CompositionScaleChanged -= OnLiveCompositionScaleChanged;

        _inputSurface.PointerPressed -= OnPointerPressed;
        _inputSurface.PointerMoved -= OnPointerMoved;
        _inputSurface.PointerReleased -= OnPointerReleased;
        _inputSurface.PointerCanceled -= OnPointerCanceled;
        _inputSurface.PointerCaptureLost -= OnPointerCaptureLost;
        _inputSurface.PointerExited -= OnPointerExited;
        _inputSurface.PointerWheelChanged -= OnPointerWheelChanged;

        DisposeSwapChain();
        _pdf.Dispose();
        _tiles.Dispose();
        _bg.Dispose();
        Doc.DisposeAllGeometries();
    }
}
