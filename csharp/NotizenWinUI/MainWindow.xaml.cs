using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI;
using WinRT.Interop;

namespace NotizenWinUI;

public sealed partial class MainWindow : Window
{
    private readonly SceneRenderer _renderer;
    private readonly DispatcherTimer _hudTimer;
    private readonly DispatcherTimer _toastTimer;
    private readonly List<(string ColorKey, Button Btn, Ellipse Dot)> _colorButtons = new();
    private readonly List<(float Width, ToggleButton Btn)> _widthButtons = new();
    private bool _updatingUi = true;

    public MainWindow()
    {
        InitializeComponent();

        // Fenster komfortabel groß öffnen
        try
        {
            IntPtr hwnd = WindowNative.GetWindowHandle(this);
            WindowId winId = Win32Interop.GetWindowIdFromWindow(hwnd);
            AppWindow appWin = AppWindow.GetFromWindowId(winId);
            appWin.Resize(new Windows.Graphics.SizeInt32(1400, 900));
            if (appWin.Presenter is OverlappedPresenter op)
                op.Maximize();
        }
        catch
        {
            // Ignorieren, falls Fenstergröße nicht gesetzt werden kann
        }

        _renderer = new SceneRenderer(MainCanvas, LivePanel, InputSurface, DispatcherQueue);
        _renderer.StateChanged += SyncUiState;
        _renderer.ToastRequested += ShowToast;

        BuildColorSwatches();
        RebuildWidthButtons();
        ApplyThemeVisuals();
        _updatingUi = false;
        SyncUiState();

        _hudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _hudTimer.Tick += (_, _) => UpdatePerfHud();
        _hudTimer.Start();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
        _toastTimer.Tick += (_, _) =>
        {
            _toastTimer.Stop();
            ToastBorder.Visibility = Visibility.Collapsed;
        };

        Closed += OnWindowClosed;
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        _hudTimer.Stop();
        _toastTimer.Stop();
        _renderer.Dispose();
    }

    // ---------- Dynamische Farb- & Dicken-Buttons ----------

    private void BuildColorSwatches()
    {
        ColorPalettePanel.Children.Clear();
        _colorButtons.Clear();

        foreach (string key in AppPalette.Palette)
        {
            var dot = new Ellipse
            {
                Width = 18,
                Height = 18,
                StrokeThickness = 1.5
            };
            var btn = new Button
            {
                Width = 30,
                Height = 30,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(15),
                Background = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(2),
                Content = dot,
                Tag = key
            };
            ToolTipService.SetToolTip(btn, key == "ink" ? "Tinte (passt sich Hell/Dunkel an)" : key);
            btn.Click += ColorButton_Click;
            ColorPalettePanel.Children.Add(btn);
            _colorButtons.Add((key, btn, dot));
        }
    }

    private void RebuildWidthButtons()
    {
        WidthPalettePanel.Children.Clear();
        _widthButtons.Clear();

        bool isHl = _renderer.Doc.ActiveTool == ToolKind.Highlighter;
        float[] widths = isHl ? AppPalette.HighlighterWidths : AppPalette.PenWidths;

        foreach (float w in widths)
        {
            double diameter = isHl
                ? Math.Clamp(w * 0.45, 7, 17)
                : Math.Clamp(w * 1.6 + 3.5, 5, 17);

            UIElement glyph = isHl
                ? new Border
                {
                    Width = 18,
                    Height = Math.Clamp(w * 0.35, 5, 13),
                    CornerRadius = new CornerRadius(2),
                    Background = new SolidColorBrush(AppPalette.ResolveColor(_renderer.Doc.HighlighterColor, _renderer.Doc.DarkMode)),
                    Opacity = 0.85
                }
                : new Ellipse
                {
                    Width = diameter,
                    Height = diameter,
                    Fill = new SolidColorBrush(AppPalette.ResolveColor(_renderer.Doc.PenColor, _renderer.Doc.DarkMode))
                };

            var btn = new ToggleButton
            {
                Width = 32,
                Height = 32,
                Padding = new Thickness(0),
                Content = glyph,
                Tag = w
            };
            ToolTipService.SetToolTip(btn, $"Dicke {w:0.#} px");
            btn.Click += WidthButton_Click;
            WidthPalettePanel.Children.Add(btn);
            _widthButtons.Add((w, btn));
        }
    }

    private void SyncUiState()
    {
        if (_updatingUi) return;
        _updatingUi = true;
        try
        {
            var doc = _renderer.Doc;

            BtnPen.IsChecked = doc.ActiveTool == ToolKind.Pen;
            BtnHl.IsChecked = doc.ActiveTool == ToolKind.Highlighter;
            BtnShape.IsChecked = doc.ActiveTool == ToolKind.Shape;
            BtnEraser.IsChecked = doc.ActiveTool == ToolKind.Eraser;
            BtnHand.IsChecked = doc.ActiveTool == ToolKind.Hand;

            ShapeSubBar.Visibility = doc.ActiveTool == ToolKind.Shape
                ? Visibility.Visible
                : Visibility.Collapsed;

            ShLine.IsChecked = doc.ActiveShape == ShapeKind.Line;
            ShArrow.IsChecked = doc.ActiveShape == ShapeKind.Arrow;
            ShArrow2.IsChecked = doc.ActiveShape == ShapeKind.Arrow2;
            ShRect.IsChecked = doc.ActiveShape == ShapeKind.Rect;
            ShEllipse.IsChecked = doc.ActiveShape == ShapeKind.Ellipse;
            ShTri.IsChecked = doc.ActiveShape == ShapeKind.Tri;
            ShDiamond.IsChecked = doc.ActiveShape == ShapeKind.Diamond;

            string activeColor = doc.ActiveColorKey;
            Color accent = Color.FromArgb(255, 0x4E, 0x9F, 0xFF);
            Color subtleStroke = doc.DarkMode
                ? Color.FromArgb(90, 255, 255, 255)
                : Color.FromArgb(70, 0, 0, 0);

            foreach (var (key, btn, dot) in _colorButtons)
            {
                dot.Fill = new SolidColorBrush(AppPalette.ResolveColor(key, doc.DarkMode));
                dot.Stroke = new SolidColorBrush(subtleStroke);
                btn.BorderBrush = string.Equals(key, activeColor, StringComparison.OrdinalIgnoreCase)
                    ? new SolidColorBrush(accent)
                    : new SolidColorBrush(Colors.Transparent);
            }

            float activeW = doc.ActiveWidth;
            foreach (var (w, btn) in _widthButtons)
            {
                btn.IsChecked = MathF.Abs(w - activeW) < 0.05f;
            }

            SldSmooth.Value = Math.Round(doc.Smoothing * 100);
            TxtSmoothVal.Text = $"{(int)Math.Round(doc.Smoothing * 100)} %";

            float op = doc.ActiveTool == ToolKind.Highlighter ? doc.HighlighterOpacity : doc.PenOpacity;
            SldOpacity.Value = Math.Round(op * 100);
            TxtOpacityVal.Text = $"{(int)Math.Round(op * 100)} %";

            SwFingerDraw.IsOn = doc.FingerDraw;
            SwSnap.IsOn = doc.SnapToGrid;
            CmbRenderMode.SelectedIndex = doc.RenderMode == RenderMode.TileCache ? 0 : 1;

            BtnUndo.IsEnabled = doc.UndoStack.Count > 0;
            BtnRedo.IsEnabled = doc.RedoStack.Count > 0;

            TxtZoom.Text = $"{Math.Round(doc.View.Zoom * 100)} %";

            string fmt = doc.Paper.Format == PaperFormat.A4
                ? (doc.Paper.SheetCount > 1 ? $"A4 ({doc.Paper.SheetCount})" : "A4")
                : "Unendlich";
            string pat = doc.Paper.Pattern switch
            {
                BgPattern.Dots => "Punkte",
                BgPattern.Grid => "Kariert",
                BgPattern.Lines => "Liniert",
                _ => "Leer"
            };
            TxtPaperBtn.Text = $"{fmt} · {pat}";

            PerfHudBorder.Visibility = doc.ShowPerfHud ? Visibility.Visible : Visibility.Collapsed;
            BtnHud.IsChecked = doc.ShowPerfHud;
        }
        finally
        {
            _updatingUi = false;
        }
    }

    private void ApplyThemeVisuals()
    {
        bool dark = _renderer.Doc.DarkMode;
        RootGrid.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = new SolidColorBrush(AppPalette.DeskColor(dark));
        ToolbarBorder.Background = new SolidColorBrush(dark
            ? Color.FromArgb(255, 0x1E, 0x1F, 0x23)
            : Color.FromArgb(255, 0xF5, 0xF5, 0xF2));
        ToolbarBorder.BorderBrush = new SolidColorBrush(dark
            ? Color.FromArgb(255, 0x2E, 0x30, 0x36)
            : Color.FromArgb(255, 0xD8, 0xD8, 0xD2));
        ShapeSubBar.Background = new SolidColorBrush(dark
            ? Color.FromArgb(235, 0x1E, 0x1F, 0x23)
            : Color.FromArgb(240, 0xFA, 0xFA, 0xF8));
        ShapeSubBar.BorderBrush = new SolidColorBrush(dark
            ? Color.FromArgb(255, 0x38, 0x3A, 0x42)
            : Color.FromArgb(255, 0xD0, 0xD0, 0xCA));
        IcoDark.Glyph = dark ? "\uE706" : "\uE708";
    }

    private void UpdatePerfHud()
    {
        if (!_renderer.Doc.ShowPerfHud) return;
        var s = _renderer.Perf.GetSnapshot(
            _renderer.Doc,
            _renderer.CachedTileCount,
            _renderer.CachedPdfBitmapCount,
            _renderer.DpiScale);

        HudArch.Text = s.Architecture;
        if (s.IsIdle)
        {
            HudFps.Text = "Status: Ruhe (0 Hz · 0 % GPU)";
            HudFps.Foreground = new SolidColorBrush(Color.FromArgb(255, 0x7C, 0xE3, 0x8B));
        }
        else
        {
            HudFps.Text = $"Status: Aktiv · {s.ActiveFps:0} FPS";
            HudFps.Foreground = new SolidColorBrush(s.ActiveFps >= 55
                ? Color.FromArgb(255, 0x7C, 0xE3, 0x8B)
                : Color.FromArgb(255, 0xFF, 0xD4, 0x79));
        }

        HudFrame.Text = $"Frame: {s.AvgFrameMs:0.00} ms · P95: {s.P95FrameMs:0.00} ms";
        HudLatency.Text = s.AvgPenLatencyMs > 0.01
            ? $"Stift-Latenz: {s.LastPenLatencyMs:0.1} ms (Ø {s.AvgPenLatencyMs:0.1} ms)"
            : "Stift-Latenz: -- ms (schreiben zum Messen)";
        HudRam.Text = $"RAM: {s.WorkingSetMb:0.0} MB (Heap: {s.ManagedHeapMb:0.0} MB)";
        HudScene.Text = $"Striche: {s.StrokeCount} · Punkte: {s.PointCount} · Kacheln: {s.GpuTileCount}" +
                        (s.PdfBitmapCount > 0 ? $" · PDF: {s.PdfBitmapCount}" : "");
        HudMode.Text = $"Modus: {s.RenderModeLabel} · {Math.Round(s.DpiScale * 100)} % DPI";
    }

    private void ShowToast(string message)
    {
        TxtToast.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ---------- Toolbar-Events ----------

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string tag && Enum.TryParse<ToolKind>(tag, out var tool))
        {
            bool changedHlMode = (tool == ToolKind.Highlighter) != (_renderer.Doc.ActiveTool == ToolKind.Highlighter);
            _renderer.Doc.ActiveTool = tool;
            if (changedHlMode) RebuildWidthButtons();
            SyncUiState();
        }
    }

    private void ShapeButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string tag && Enum.TryParse<ShapeKind>(tag, out var shape))
        {
            _renderer.Doc.ActiveShape = shape;
            SyncUiState();
        }
    }

    private void ColorButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string colorKey)
        {
            if (_renderer.Doc.ActiveTool == ToolKind.Highlighter)
                _renderer.Doc.HighlighterColor = colorKey;
            else
                _renderer.Doc.PenColor = colorKey;

            RebuildWidthButtons();
            SyncUiState();
        }
    }

    private void WidthButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is float width)
        {
            if (_renderer.Doc.ActiveTool == ToolKind.Highlighter)
                _renderer.Doc.HighlighterWidth = width;
            else
                _renderer.Doc.PenWidth = width;
            SyncUiState();
        }
    }

    private void SldSmooth_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingUi || _renderer == null) return;
        _renderer.Doc.Smoothing = (float)(e.NewValue / 100.0);
        if (TxtSmoothVal != null)
            TxtSmoothVal.Text = $"{(int)Math.Round(e.NewValue)} %";
    }

    private void SldOpacity_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_updatingUi || _renderer == null) return;
        float op = (float)(e.NewValue / 100.0);
        if (_renderer.Doc.ActiveTool == ToolKind.Highlighter)
            _renderer.Doc.HighlighterOpacity = op;
        else
            _renderer.Doc.PenOpacity = op;
        if (TxtOpacityVal != null)
            TxtOpacityVal.Text = $"{(int)Math.Round(e.NewValue)} %";
    }

    private void SwFingerDraw_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _renderer == null) return;
        _renderer.Doc.FingerDraw = SwFingerDraw.IsOn;
    }

    private void SwSnap_Toggled(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _renderer == null) return;
        _renderer.Doc.SnapToGrid = SwSnap.IsOn;
    }

    private void CmbRenderMode_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingUi || _renderer == null) return;
        _renderer.SetRenderMode(CmbRenderMode.SelectedIndex == 0 ? RenderMode.TileCache : RenderMode.DirectVector);
    }

    private async void BtnPdf_Click(object sender, RoutedEventArgs e) => await PickAndImportPdfAsync();

    private async Task PickAndImportPdfAsync()
    {
        try
        {
            var picker = new FileOpenPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var file = await picker.PickSingleFileAsync();
            if (file != null)
                await _renderer.ImportPdfAsync(file);
        }
        catch (Exception ex)
        {
            ShowToast($"PDF-Fehler: {ex.Message}");
        }
    }

    private void PaperA4_Click(object sender, RoutedEventArgs e) => _renderer.SetPaperFormat(PaperFormat.A4);
    private void PaperInfinite_Click(object sender, RoutedEventArgs e) => _renderer.SetPaperFormat(PaperFormat.Infinite);
    private void AddSheet_Click(object sender, RoutedEventArgs e) => _renderer.AddSheet();

    private void PatternDots_Click(object sender, RoutedEventArgs e) => _renderer.SetPattern(BgPattern.Dots);
    private void PatternGrid_Click(object sender, RoutedEventArgs e) => _renderer.SetPattern(BgPattern.Grid);
    private void PatternLines_Click(object sender, RoutedEventArgs e) => _renderer.SetPattern(BgPattern.Lines);
    private void PatternBlank_Click(object sender, RoutedEventArgs e) => _renderer.SetPattern(BgPattern.Blank);

    private void BtnUndo_Click(object sender, RoutedEventArgs e) => _renderer.Undo();
    private void BtnRedo_Click(object sender, RoutedEventArgs e) => _renderer.Redo();
    private void BtnZoom_Click(object sender, RoutedEventArgs e) => _renderer.ResetZoom();

    private void BtnDark_Click(object sender, RoutedEventArgs e)
    {
        _renderer.SetDarkMode(!_renderer.Doc.DarkMode);
        ApplyThemeVisuals();
        RebuildWidthButtons();
        SyncUiState();
    }

    private void BtnHud_Click(object sender, RoutedEventArgs e)
    {
        _renderer.Doc.ShowPerfHud = BtnHud.IsChecked == true;
        SyncUiState();
        if (_renderer.Doc.ShowPerfHud) UpdatePerfHud();
    }

    private void Stress500_Click(object sender, RoutedEventArgs e) => _renderer.AddStressStrokes(500);
    private void Stress2000_Click(object sender, RoutedEventArgs e) => _renderer.AddStressStrokes(2000);
    private void FitContent_Click(object sender, RoutedEventArgs e) => _renderer.FitToContent();
    private void ClearPdf_Click(object sender, RoutedEventArgs e) => _renderer.ClearPdf();
    private void ClearPage_Click(object sender, RoutedEventArgs e) => _renderer.ClearPage();

    private async void SaveNote_Click(object sender, RoutedEventArgs e) => await PickAndSaveNoteAsync();

    private async Task PickAndSaveNoteAsync()
    {
        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = "Notiz-Benchmark"
            };
            picker.FileTypeChoices.Add("Notizen JSON", [".json"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var file = await picker.PickSaveFileAsync();
            if (file != null)
                await _renderer.SaveNoteAsync(file.Path);
        }
        catch (Exception ex)
        {
            ShowToast($"Speicherfehler: {ex.Message}");
        }
    }

    private async void LoadNote_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".json");
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));

            var file = await picker.PickSingleFileAsync();
            if (file != null)
            {
                await _renderer.LoadNoteAsync(file.Path);
                ApplyThemeVisuals();
                RebuildWidthButtons();
                SyncUiState();
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Ladefehler: {ex.Message}");
        }
    }

    // ---------- Tastenkürzel ----------

    private async void RootGrid_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) { _renderer.SpacePressed = true; return; }
        if (e.Key == VirtualKey.Shift) { _renderer.ShiftPressed = true; return; }
        if (e.Key == VirtualKey.Control) { _renderer.CtrlPressed = true; return; }

        bool ctrl = _renderer.CtrlPressed ||
                    Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control)
                        .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        bool shift = _renderer.ShiftPressed ||
                     Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift)
                         .HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

        if (ctrl)
        {
            switch (e.Key)
            {
                case VirtualKey.Z:
                    if (shift) _renderer.Redo(); else _renderer.Undo();
                    e.Handled = true;
                    break;
                case VirtualKey.Y:
                    _renderer.Redo();
                    e.Handled = true;
                    break;
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    _renderer.ResetZoom();
                    e.Handled = true;
                    break;
                case VirtualKey.O:
                    e.Handled = true;
                    await PickAndImportPdfAsync();
                    break;
                case VirtualKey.S:
                    e.Handled = true;
                    await PickAndSaveNoteAsync();
                    break;
            }
            return;
        }

        switch (e.Key)
        {
            case VirtualKey.P:
                _renderer.Doc.ActiveTool = ToolKind.Pen;
                RebuildWidthButtons();
                SyncUiState();
                e.Handled = true;
                break;
            case VirtualKey.M:
                _renderer.Doc.ActiveTool = ToolKind.Highlighter;
                RebuildWidthButtons();
                SyncUiState();
                e.Handled = true;
                break;
            case VirtualKey.F:
                _renderer.Doc.ActiveTool = ToolKind.Shape;
                RebuildWidthButtons();
                SyncUiState();
                e.Handled = true;
                break;
            case VirtualKey.E:
                _renderer.Doc.ActiveTool = ToolKind.Eraser;
                SyncUiState();
                e.Handled = true;
                break;
            case VirtualKey.H:
                _renderer.Doc.ActiveTool = ToolKind.Hand;
                SyncUiState();
                e.Handled = true;
                break;
            case VirtualKey.G:
                _renderer.Doc.SnapToGrid = !_renderer.Doc.SnapToGrid;
                SyncUiState();
                ShowToast(_renderer.Doc.SnapToGrid ? "Am Raster ausrichten: ein" : "Am Raster ausrichten: aus");
                e.Handled = true;
                break;
        }
    }

    private void RootGrid_KeyUp(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) _renderer.SpacePressed = false;
        else if (e.Key == VirtualKey.Shift) _renderer.ShiftPressed = false;
        else if (e.Key == VirtualKey.Control) _renderer.CtrlPressed = false;
    }
}
