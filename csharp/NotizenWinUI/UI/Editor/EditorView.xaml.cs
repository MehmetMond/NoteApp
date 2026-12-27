using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using NotizenWinUI.UI;
using NotizenWinUI.UI.Popups;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;
using Windows.UI.Core;
using WinRT.Interop;
using XamlPath = Microsoft.UI.Xaml.Shapes.Path;

namespace NotizenWinUI.UI.Editor;

/// <summary>
/// Complete 1:1 NoteApp v1.6.4 Editor view integrating:
/// - Single opaque <see cref="Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel"/> via <see cref="SceneRenderer"/>
/// - Single-row responsive floating toolbar, dynamic Color/Width/Tape swatches, and Shape sub-bar (<c>#shapeBar</c>)
/// - All peer popups and overlays: <see cref="ColorPickerPopup"/>, <see cref="ToolTunePopup"/>,
///   <see cref="GraphSettingsPopup"/>, <see cref="TapeBubblePopup"/>, <see cref="ShapeStylePopup"/>,
///   <see cref="CustomShapesPopup"/>, <see cref="TextEditorOverlay"/>, <see cref="NoteCardOverlay"/>
/// - Clipboard / File / Drag &amp; Drop Image &amp; PDF insertion, PNG &amp; PDF 1.4 export, 4:3 thumbnail generation
/// - Toggleable live Performance HUD (0% idle overhead) and full keyboard shortcut handling.
/// </summary>
public sealed partial class EditorView : UserControl
{
    private static readonly HashSet<string> SupportedImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif"
    };

    // Guard initialized true BEFORE InitializeComponent() to prevent WinUI 3 startup crashes
    private bool _updatingUi = true;
    private bool _disposed;
    private bool _isFullscreen;

    private readonly SceneRenderer _renderer;
    private LocalLibraryStore? _store;
    private ExportService? _exportService;
    private IntPtr _windowHandle;
    private List<CustomShapeTemplate> _customShapes = new();

    // Hosted peer popups & overlays
    private readonly ColorPickerPopup _colorPopup = new();
    private readonly ToolTunePopup _tunePopup = new();
    private readonly GraphSettingsPopup _graphPopup = new();
    private readonly TapeBubblePopup _tapeBubblePopup = new();
    private readonly ShapeStylePopup _shapeStylePopup = new();
    private readonly CustomShapesPopup _customShapesPopup = new();
    private readonly TextEditorOverlay _textOverlay = new();
    private readonly NoteCardOverlay _noteCardOverlay = new();

    private UIElement? _openAnchoredPopup;
    private FrameworkElement? _anchoredPopupOwner;
    private Vector2 _anchoredPopupOrigin = new(0.5f, 0f);

    // Live editing & animation visibility tracking
    private bool _graphEditCommittedInSession;
    private HashSet<string>? _pendingNoteTargetIds;
    private string? _activeTapeBubbleId;
    private Vector2 _pendingPasteWorld;
    private bool _shapeBarShown;
    private bool _selBarShown;
    private bool _shapePopShown;
    private bool _toastShown;
    private string _lastZoomText = string.Empty;
    private string _lastSheetText = string.Empty;
    private bool _lastHoverEraser;
    private Color _lastHoverColor;
    private float _lastHoverRadius = -1f;

    // Toolbar dynamic controls
    private Button? _customColorBtn;

    // Timers (Perf HUD runs ONLY when ShowPerfHud == true; toast timer auto-stops)
    private DispatcherTimer? _perfHudTimer;
    private DispatcherTimer? _toastTimer;

    // Public events consumed by MainWindow
    public event Action? BackRequested;
    public event Action<bool>? ToggleDarkModeRequested;
    public event Action? ToggleFullscreenRequested;
    public event Action? SettingsChanged;
    public event Action<IReadOnlyList<CustomShapeTemplate>>? CustomShapesChanged;

    public bool IsBusyImporting { get; private set; }

    public bool HasActiveOverlayOrSelection
        => _noteCardOverlay.IsOpen
           || _textOverlay.IsOpen
           || _openAnchoredPopup != null
           || TapeBubbleHost.Visibility == Visibility.Visible
           || PasteMenuBorder.Visibility == Visibility.Visible
           || _renderer.Doc.Selection != null
           || _renderer.HasActiveAction;

    public DocumentState Doc => _renderer.Doc;

    public EditorView()
    {
        _updatingUi = true;
        InitializeComponent();

        _renderer = new SceneRenderer(ScenePanel, InputSurface, DispatcherQueue);
        WireRendererEvents();
        WirePopupsAndOverlays();

        try
        {
            if (Resources["FloatingChromeShadow"] is ThemeShadow shadow)
                shadow.Receivers.Add(InputSurface);
        }
        catch { }

        HudArch.Text = RuntimeInformation.ProcessArchitecture.ToString();
        SizeChanged += EditorView_SizeChanged;

        ApplyThemeInternal(false);
        RebuildColorPalette();
        RebuildWidthPalette();
        UpdateToolbarState();

        _updatingUi = false;
    }

    // =========================================================================
    // Public Shell Integration API (called by MainWindow)
    // =========================================================================

    public void InitializeServices(
        LocalLibraryStore store,
        ExportService exportService,
        AppSettings settings,
        IReadOnlyList<CustomShapeTemplate> customShapes,
        IntPtr windowHandle)
    {
        _store = store;
        _exportService = exportService;
        _windowHandle = windowHandle;
        _noteCardOverlay.WindowHandle = windowHandle;

        _renderer.Doc.Settings = settings.Clone();
        _renderer.Doc.Settings.Sanitize();
        _renderer.ConfigureImageRecordLoader(id => _store.LoadImageAsync(id, includeBytes: true));

        UpdateCustomShapes(customShapes);
        ApplyThemeInternal(_renderer.Doc.Settings.DarkMode);
        UpdateToolbarState();
    }

    public Task OpenPageAsync(
        PageIndexEntry page,
        List<CanvasItem> items,
        List<ImageRecord> images,
        AppSettings settings,
        IReadOnlyList<CustomShapeTemplate> customShapes)
    {
        CloseAllTransientUi(commitText: false, commitNote: false);

        _renderer.Doc.Settings = settings.Clone();
        _renderer.Doc.Settings.Sanitize();
        _customShapes = customShapes != null ? new List<CustomShapeTemplate>(customShapes) : new List<CustomShapeTemplate>();
        _renderer.SetCustomShapes(_customShapes);
        _customShapesPopup.SetShapes(_customShapes, _renderer.Doc.Settings.ActiveShapeKey, _renderer.Doc.Settings.DarkMode);

        _renderer.TopSafeInsetDip = GetTopSafeInset();
        _renderer.OpenPage(page, items, images);
        _renderer.SetDarkMode(_renderer.Doc.Settings.DarkMode);

        _updatingUi = true;
        try
        {
            TxtPageTitle.Text = page.Name ?? string.Empty;
        }
        finally
        {
            _updatingUi = false;
        }

        ApplyThemeInternal(_renderer.Doc.DarkMode);
        RebuildColorPalette();
        RebuildWidthPalette();
        UpdateToolbarState();
        UpdateSelectionOverlays();
        UpdateCornellButton();
        UpdatePerfHudVisibility();
        return Task.CompletedTask;
    }

    public async Task<string?> CloseAndFlushPageAsync()
    {
        CloseAllTransientUi(commitText: true, commitNote: true);

        string? bookId = _renderer.Doc.CurrentPage?.BookId;
        string? pageId = _renderer.Doc.CurrentPage?.Id;

        if (_store != null && !string.IsNullOrEmpty(pageId))
        {
            await _store.FlushAsync(_renderer.Doc);
            await UpdatePageThumbnailIfNeededAsync(pageId);
            await _store.PruneUnusedImagesForPageAsync(pageId, _renderer.Doc.Items);
        }

        _renderer.ClosePage();
        StopPerfHudTimer();
        return bookId;
    }

    public async Task FlushBeforeCloseAsync()
    {
        CloseAllTransientUi(commitText: true, commitNote: true);

        string? pageId = _renderer.Doc.CurrentPage?.Id;
        if (_store != null && !string.IsNullOrEmpty(pageId))
        {
            await _store.FlushAsync(_renderer.Doc);
            await UpdatePageThumbnailIfNeededAsync(pageId);
        }
    }

    public void ApplyTheme(bool darkMode)
    {
        _renderer.Doc.Settings.DarkMode = darkMode;
        _renderer.SetDarkMode(darkMode);
        ApplyThemeInternal(darkMode);
        RebuildColorPalette();
        RebuildWidthPalette();
        UpdateToolbarState();
        UpdateSelectionOverlays();
        UpdateCornellButton();
    }

    public void SetFullscreenState(bool isFullscreen)
    {
        _isFullscreen = isFullscreen;
        MnuFullscreen.Text = isFullscreen ? "Vollbild beenden (F11)" : "Vollbild (F11)";
    }

    public void UpdateCustomShapes(IReadOnlyList<CustomShapeTemplate> shapes)
    {
        _customShapes = shapes != null ? new List<CustomShapeTemplate>(shapes) : new List<CustomShapeTemplate>();
        _renderer.SetCustomShapes(_customShapes);
        _customShapesPopup.SetShapes(_customShapes, _renderer.Doc.Settings.ActiveShapeKey, _renderer.Doc.DarkMode);
        UpdateShapeBarVisuals();
        UpdateShapeButtonIcon();
    }

    public void DisposeResources()
    {
        if (_disposed) return;
        _disposed = true;
        StopPerfHudTimer();
        _toastTimer?.Stop();
        _renderer.Dispose();
    }

    // =========================================================================
    // Wiring: SceneRenderer & Peer Popups / Overlays
    // =========================================================================

    private void WireRendererEvents()
    {
        _renderer.StateChanged += () =>
        {
            UpdateToolbarState();
            UpdateSelectionOverlays();
            UpdateCornellButton();
        };

        _renderer.ViewChanged += () =>
        {
            UpdateZoomAndSheetCounter();
            RepositionSelectionOverlaysFast();
            UpdateCornellButton();
            if (_textOverlay.IsOpen)
                _textOverlay.UpdateTransform(_renderer.Doc.View);
            if (_activeTapeBubbleId != null && TapeBubbleHost.Visibility == Visibility.Visible)
                PositionActiveTapeBubble();
            if (_noteCardOverlay.IsOpen && _noteCardOverlay.ActiveNoteItem != null)
                _noteCardOverlay.UpdateAnchor(WorldRectToScreen(_noteCardOverlay.ActiveNoteItem.Bounds));
            if (_store != null && _renderer.Doc.CurrentPage != null)
                _store.MarkViewChanged(_renderer.Doc);
        };

        _renderer.HoverCursorChanged += OnHoverCursorChanged;

        _renderer.SelectionChanged += () =>
        {
            UpdateToolbarState();
            UpdateSelectionOverlays();
        };

        _renderer.DocumentMutated += isPenDown =>
        {
            if (_store != null && _renderer.Doc.CurrentPage != null)
                _store.MarkPageDirty(_renderer.Doc, isPenDown);
        };

        _renderer.ToastRequested += ShowToast;
        _renderer.NoteCardRequested += OnNoteCardRequested;
        _renderer.TapeMenuRequested += OnTapeMenuRequested;
        _renderer.TextEditorRequested += OnTextEditorRequested;
        _renderer.PasteMenuRequested += OnPasteMenuRequested;
        _renderer.PointerInteractionStarted += () =>
        {
            if (_openAnchoredPopup != null) CloseAnchoredPopup();
            HideTapeBubble();
            HidePasteMenu();
            if (_textOverlay.IsOpen)
                _textOverlay.CommitAndClose();
        };
    }

    private void WirePopupsAndOverlays()
    {
        // 1. ColorPickerPopup
        _colorPopup.ColorChanged += hex => ApplyColorChoice(hex, commitToRecents: false);
        _colorPopup.ColorCommitted += hex => ApplyColorChoice(hex, commitToRecents: true);

        // 2. ToolTunePopup
        _tunePopup.CustomTapeSwatchRenderer = DrawEngineTapeSwatchForPopup;
        _tunePopup.WidthChanged += (tool, width) =>
        {
            _renderer.Doc.Settings.SetCurrentPresetWidthFor(tool, width);
            RebuildWidthPalette();
            if (tool == ToolKind.Pen && _renderer.Doc.ActiveTool == ToolKind.Shape && _renderer.Doc.Selection?.IsAuto == true)
                _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { Width = width });
            NotifySettingsChanged();
        };
        _tunePopup.OpacityChanged += (tool, opacity) =>
        {
            _renderer.Doc.Settings.SetOpacityFor(tool, opacity);
            RebuildWidthPalette();
            NotifySettingsChanged();
        };
        _tunePopup.SmoothPresetSelected += (idx, val) =>
        {
            _renderer.Doc.Settings.SmoothIndex = Math.Clamp(idx, 0, _renderer.Doc.Settings.SmoothPresets.Length - 1);
            _renderer.Doc.Settings.SmoothPresets[_renderer.Doc.Settings.SmoothIndex] = val;
            NotifySettingsChanged();
        };
        _tunePopup.SmoothValueChanged += (idx, val) =>
        {
            int clamped = Math.Clamp(idx, 0, _renderer.Doc.Settings.SmoothPresets.Length - 1);
            _renderer.Doc.Settings.SmoothPresets[clamped] = val;
            NotifySettingsChanged();
        };
        _tunePopup.TapePatternChanged += (pat, motifColor) =>
        {
            _renderer.Doc.Settings.TapePattern = pat;
            if (!string.IsNullOrEmpty(motifColor))
                _renderer.Doc.Settings.TapeColor = motifColor;
            RebuildColorPalette();
            RebuildWidthPalette();
            NotifySettingsChanged();
        };
        _tunePopup.StraightToggled += (tool, straight) =>
        {
            if (tool == ToolKind.Highlighter) _renderer.Doc.Settings.HighlighterStraight = straight;
            else if (tool == ToolKind.Tape) _renderer.Doc.Settings.TapeStraight = straight;
            NotifySettingsChanged();
        };
        _tunePopup.AllTapesCoverRequested += covered =>
        {
            _renderer.SetAllTapesCovered(covered);
            CloseAnchoredPopup();
        };

        // 3. GraphSettingsPopup
        _graphPopup.SettingsChanged += OnGraphSettingsChanged;

        // 4. TapeBubblePopup
        _tapeBubblePopup.CustomTapeSwatchRenderer = DrawEngineTapeSwatchForPopup;
        _tapeBubblePopup.CoverToggled += (tapeId, covered) =>
        {
            _renderer.SetTapeCovered(tapeId, covered);
            if (_renderer.Doc.FindItemById(tapeId) is StrokeItem updated && updated.IsTape)
                _tapeBubblePopup.BindTape(updated, _renderer.Doc.DarkMode);
        };
        _tapeBubblePopup.ColorChanged += (tapeId, hex) =>
        {
            _renderer.RecolorTape(tapeId, hex);
            if (_renderer.Doc.FindItemById(tapeId) is StrokeItem updated && updated.IsTape)
                _tapeBubblePopup.BindTape(updated, _renderer.Doc.DarkMode);
        };
        _tapeBubblePopup.PatternChanged += (tapeId, pat, motifColor) =>
        {
            if (!string.IsNullOrEmpty(motifColor))
                _renderer.RecolorTape(tapeId, motifColor);
            _renderer.RepatternTape(tapeId, pat);
            if (_renderer.Doc.FindItemById(tapeId) is StrokeItem updated && updated.IsTape)
                _tapeBubblePopup.BindTape(updated, _renderer.Doc.DarkMode);
        };
        _tapeBubblePopup.DeleteRequested += tapeId =>
        {
            HideTapeBubble();
            _renderer.DeleteTape(tapeId);
        };
        TapeBubbleHost.Children.Add(_tapeBubblePopup);

        // 5. ShapeStylePopup (#shapePop)
        _shapeStylePopup.StylePatchRequested += patch =>
        {
            var ov = new ShapeReshapeOverrides
            {
                ColorKey = patch.ColorKey,
                Width = patch.Width,
                DashStyle = patch.DashStyle,
                Rounded = patch.Rounded,
                Sloppiness = patch.Sloppiness,
                FillStyle = patch.FillStyle
            };
            _renderer.RestyleSelectedShapes(ov, allowOutsideShapeTool: true);
        };
        ShapePopHost.Children.Add(_shapeStylePopup);

        // 6. CustomShapesPopup (#shapeMenu)
        _customShapesPopup.ShapeSelected += tpl =>
        {
            SelectShapeKey(tpl.ShapeSelectionKey);
            CloseAnchoredPopup();
        };
        _customShapesPopup.ShapeDeleted += async tpl =>
        {
            await DeleteCustomShapeAsync(tpl);
        };

        // 7. TextEditorOverlay (#txEd + #txBar)
        _textOverlay.TextCommitted += OnTextOverlayCommitted;
        _textOverlay.TextChangedLive += _ =>
        {
            if (_store != null && _renderer.Doc.CurrentPage != null)
                _store.MarkPageDirty(_renderer.Doc, isPenDown: false);
        };
        TextEditorHost.Children.Add(_textOverlay);

        // 8. NoteCardOverlay (#noteCard + #ncDim + Glance)
        _noteCardOverlay.NoteSaved += OnNoteCardSaved;
        _noteCardOverlay.ImageAdded += OnNoteCardImageAdded;
        _noteCardOverlay.ToolSettingsChanged += () =>
        {
            RebuildColorPalette();
            RebuildWidthPalette();
            NotifySettingsChanged();
        };
        NoteCardHost.Children.Add(_noteCardOverlay);
    }

    private void DrawEngineTapeSwatchForPopup(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        Color color,
        float w,
        float h,
        bool selected,
        bool dark)
    {
        float dpiScale = MathF.Max(1f, _renderer.DpiScale);
        float innerW = MathF.Max(12f, w - 12f);
        float innerH = MathF.Max(8f, h - 10f);
        var (cw, ch, _) = TapeEngine.GetSwatchSize(innerW, innerH);
        float x = (w - cw) * 0.5f;
        float y = (h - ch) * 0.5f;
        string hex = AppPalette.ToHex(color);

        _renderer.TapeEngine.DrawTapeSwatch(
            ds,
            creator,
            pattern,
            x,
            y,
            widthDip: innerW,
            heightDip: innerH,
            selected: selected,
            colorOverride: hex,
            activeTapeColor: hex,
            dark: dark,
            dpiScale: dpiScale);
    }

    // =========================================================================
    // Toolbar Actions & Dynamic Palettes
    // =========================================================================

    private ToolKind ActivePaletteTool
        => _renderer.Doc.ActiveTool is ToolKind.Highlighter or ToolKind.Tape
            ? _renderer.Doc.ActiveTool
            : ToolKind.Pen;

    private void BtnBack_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        BackRequested?.Invoke();
    }

    private void TxtPageTitle_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_updatingUi || _renderer.Doc.CurrentPage == null) return;
        _renderer.Doc.CurrentPage.Name = TxtPageTitle.Text?.Trim() ?? string.Empty;
        _renderer.Doc.MarkDirty();
        _store?.MarkPageDirty(_renderer.Doc, isPenDown: false);
    }

    private void TxtPageTitle_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key is VirtualKey.Enter or VirtualKey.Escape)
        {
            Focus(FocusState.Programmatic);
            e.Handled = true;
        }
    }

    private void ToolButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string tag) return;
        if (!Enum.TryParse(tag, out ToolKind tool)) return;
        SelectTool(tool);
    }

    private void SelectTool(ToolKind tool)
    {
        CloseAnchoredPopup();
        HideTapeBubble();
        HidePasteMenu();

        if (_textOverlay.IsOpen && tool != ToolKind.Text)
            _textOverlay.CommitAndClose();

        _renderer.SetTool(tool);
        _renderer.TopSafeInsetDip = GetTopSafeInset();

        RebuildColorPalette();
        RebuildWidthPalette();
        UpdateToolbarState();
        UpdateSelectionOverlays();
        UpdateCornellButton();
    }

    private void ShapePick_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string key) return;
        SelectShapeKey(key);
    }

    private void SelectShapeKey(string key)
    {
        _renderer.Doc.Settings.ActiveShapeKey = key;
        if (_renderer.Doc.ActiveTool != ToolKind.Shape)
            _renderer.SetTool(ToolKind.Shape);
        else if (_renderer.Doc.Selection?.IsAuto == true)
            _renderer.ClearSelection();

        UpdateShapeBarVisuals();
        UpdateShapeButtonIcon();
        NotifySettingsChanged();
    }

    private void ShapeDash_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string tag) return;
        StrokeDashStyle ds = tag switch
        {
            "dash" => StrokeDashStyle.Dash,
            "dot" => StrokeDashStyle.Dot,
            _ => StrokeDashStyle.Solid
        };
        _renderer.Doc.Settings.ShapeStyle.DashStyle = ds;
        _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { DashStyle = ds });
        UpdateShapeBarVisuals();
        NotifySettingsChanged();
    }

    private void ShapeRound_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string tag) return;
        bool rounded = tag == "1";
        _renderer.Doc.Settings.ShapeStyle.Rounded = rounded;
        _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { Rounded = rounded });
        UpdateShapeBarVisuals();
        NotifySettingsChanged();
    }

    private void ShapeSlop_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string tag) return;
        ShapeSloppiness sl = tag switch
        {
            "1" => ShapeSloppiness.HandDrawn,
            "2" => ShapeSloppiness.Sketchy,
            _ => ShapeSloppiness.Exact
        };
        _renderer.Doc.Settings.ShapeStyle.Sloppiness = sl;
        _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { Sloppiness = sl });
        UpdateShapeBarVisuals();
        NotifySettingsChanged();
    }

    private void ShapeFill_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not Button btn || btn.Tag is not string tag) return;
        ShapeFillStyle fs = tag switch
        {
            "hachure" => ShapeFillStyle.Hachure,
            "cross" => ShapeFillStyle.Cross,
            "solid" => ShapeFillStyle.Solid,
            _ => ShapeFillStyle.None
        };
        _renderer.Doc.Settings.ShapeStyle.FillStyle = fs;
        _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { FillStyle = fs });
        UpdateShapeBarVisuals();
        NotifySettingsChanged();
    }

    private void BtnTune_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;

        // If Shape tool + Graph active, Tune opens GraphSettingsPopup (matches app.js #tune)
        if (_renderer.Doc.ActiveTool == ToolKind.Shape &&
            ModelWireKeys.TryParseShapeKind(_renderer.Doc.Settings.ActiveShapeKey, out ShapeKind sk) &&
            sk.IsGraph())
        {
            OpenGraphSettingsForNew(BtnTune, sk);
            return;
        }

        OpenToolTunePopup(BtnTune);
    }

    private void BtnGraphSettings_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        ShapeKind sk = ModelWireKeys.TryParseShapeKind(_renderer.Doc.Settings.ActiveShapeKey, out ShapeKind parsed) && parsed.IsGraph()
            ? parsed
            : ShapeKind.Axes2;
        OpenGraphSettingsForNew(BtnGraphSettings, sk);
    }

    private void BtnCustomShapes_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        if (_openAnchoredPopup == _customShapesPopup)
        {
            CloseAnchoredPopup();
            return;
        }

        _customShapesPopup.SetShapes(_customShapes, _renderer.Doc.Settings.ActiveShapeKey, _renderer.Doc.DarkMode);
        OpenAnchoredPopup(_customShapesPopup, BtnCustomShapes);
    }

    private void OpenToolTunePopup(FrameworkElement anchor)
    {
        if (_openAnchoredPopup == _tunePopup && _anchoredPopupOwner == anchor)
        {
            CloseAnchoredPopup();
            return;
        }

        _tunePopup.Configure(ActivePaletteTool, _renderer.Doc.Settings, _renderer.Doc.View.Zoom, _renderer.Doc.DarkMode);
        OpenAnchoredPopup(_tunePopup, anchor);
    }

    private void OpenGraphSettingsForNew(FrameworkElement anchor, ShapeKind graphKind)
    {
        if (_openAnchoredPopup == _graphPopup && !_graphPopup.IsEditingExistingGraph)
        {
            CloseAnchoredPopup();
            return;
        }

        _graphEditCommittedInSession = false;
        _graphPopup.ConfigureForNewGraph(graphKind, _renderer.Doc.Settings, _renderer.Doc.DarkMode);
        OpenAnchoredPopup(_graphPopup, anchor);
    }

    private void OpenColorPickerPopup(FrameworkElement anchor)
    {
        if (_openAnchoredPopup == _colorPopup)
        {
            CloseAnchoredPopup();
            return;
        }

        ToolKind tool = ActivePaletteTool;
        string current = _renderer.Doc.Settings.GetColorFor(tool);
        _colorPopup.Configure(current, _renderer.Doc.Settings.RecentColors, _renderer.Doc.DarkMode);
        OpenAnchoredPopup(_colorPopup, anchor);
    }

    private void ApplyColorChoice(string colorKey, bool commitToRecents)
    {
        ToolKind tool = ActivePaletteTool;
        _renderer.Doc.Settings.SetColorFor(tool, colorKey);

        if (commitToRecents && AppPalette.IsValidHex6(colorKey))
        {
            string[] basePal = tool == ToolKind.Tape ? AppPalette.TapePalette : AppPalette.Palette;
            if (!basePal.Any(c => string.Equals(c, colorKey, StringComparison.OrdinalIgnoreCase)))
            {
                _renderer.Doc.Settings.RememberRecentColor(colorKey);
                _colorPopup.UpdateRecentColors(_renderer.Doc.Settings.RecentColors);
            }
        }

        if (_renderer.Doc.ActiveTool == ToolKind.Shape && _renderer.Doc.Selection?.IsAuto == true)
            _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { ColorKey = colorKey });

        RebuildColorPalette();
        RebuildWidthPalette();
        if (_openAnchoredPopup == _tunePopup)
            _tunePopup.Configure(tool, _renderer.Doc.Settings, _renderer.Doc.View.Zoom, _renderer.Doc.DarkMode);

        NotifySettingsChanged();
    }

    private void RebuildColorPalette()
    {
        ColorPalettePanel.Children.Clear();
        ToolKind tool = ActivePaletteTool;
        bool dark = _renderer.Doc.DarkMode;
        string activeKey = _renderer.Doc.Settings.GetColorFor(tool);
        string[] swatches = tool == ToolKind.Tape ? AppPalette.TapePalette : AppPalette.Palette;
        Color activeRing = AppPalette.SelectionBlue(dark);
        Color subtleRing = dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(40, 0, 0, 0);

        bool matchedPreset = false;
        for (int i = 0; i < swatches.Length; i++)
        {
            string key = swatches[i];
            bool isSel = string.Equals(activeKey, key, StringComparison.OrdinalIgnoreCase);
            if (isSel) matchedPreset = true;

            Color c = AppPalette.ResolveColor(key, dark);
            var dot = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = new SolidColorBrush(c),
                BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(subtleRing)
            };

            var ring = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                BorderThickness = new Thickness(isSel ? 2 : 0),
                BorderBrush = new SolidColorBrush(activeRing),
                Padding = new Thickness(1),
                Child = dot
            };

            var btn = new Button
            {
                Width = 28,
                Height = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Content = ring
            };
            ToolTipService.SetToolTip(btn, key == "ink" ? "Standardfarbe (Stift)" : key);
            string captured = key;
            btn.Click += (_, _) => ApplyColorChoice(captured, commitToRecents: false);
            ColorPalettePanel.Children.Add(btn);
        }

        // Rainbow custom color picker button (shows custom ring & center fill when custom color active)
        var rainbowStops = new GradientStopCollection
        {
            new GradientStop { Color = Color.FromArgb(255, 229, 57, 53), Offset = 0.0 },
            new GradientStop { Color = Color.FromArgb(255, 251, 140, 0), Offset = 0.2 },
            new GradientStop { Color = Color.FromArgb(255, 253, 216, 53), Offset = 0.38 },
            new GradientStop { Color = Color.FromArgb(255, 67, 160, 71), Offset = 0.56 },
            new GradientStop { Color = Color.FromArgb(255, 30, 136, 229), Offset = 0.78 },
            new GradientStop { Color = Color.FromArgb(255, 142, 36, 170), Offset = 1.0 }
        };
        var rainbowBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            GradientStops = rainbowStops
        };

        bool isCustom = !matchedPreset && AppPalette.IsValidHex6(activeKey);
        var customInner = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = isCustom ? new SolidColorBrush(AppPalette.ResolveColor(activeKey, dark)) : rainbowBrush,
            BorderThickness = new Thickness(isCustom ? 2 : 1),
            BorderBrush = isCustom ? rainbowBrush : new SolidColorBrush(subtleRing)
        };

        var customRing = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(isCustom ? 2 : 0),
            BorderBrush = new SolidColorBrush(activeRing),
            Padding = new Thickness(1),
            Child = customInner
        };

        var customBtn = new Button
        {
            Width = 28,
            Height = 32,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(14),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
            Content = customRing
        };
        ToolTipService.SetToolTip(customBtn, "Eigene Farbe wählen …");
        customBtn.Click += (_, _) => OpenColorPickerPopup(customBtn);
        _customColorBtn = customBtn;
        ColorPalettePanel.Children.Add(customBtn);
    }

    private void RebuildWidthPalette()
    {
        WidthPalettePanel.Children.Clear();
        ToolKind tool = ActivePaletteTool;
        bool dark = _renderer.Doc.DarkMode;
        AppSettings settings = _renderer.Doc.Settings;
        float[] presets = settings.GetWidthPresetsFor(tool);
        int activeIdx = settings.GetSizeIndexFor(tool);
        Color activeBg = dark ? Color.FromArgb(52, 92, 168, 255) : Color.FromArgb(40, 29, 111, 214);
        Color transparent = Color.FromArgb(0, 0, 0, 0);
        Color strokeColor = AppPalette.ResolveColor(settings.GetColorFor(tool), dark);
        float opacity = settings.GetOpacityFor(tool);

        for (int i = 0; i < presets.Length; i++)
        {
            int idx = i;
            float w = presets[i];
            bool isActive = idx == activeIdx;

            UIElement content;
            if (tool == ToolKind.Tape)
            {
                content = CreateTapeWidthChipVisual(w, isActive, dark);
            }
            else if (tool == ToolKind.Highlighter)
            {
                double sw = Math.Clamp(w * 0.42, 4.5, 13.0);
                var canvas = new Canvas { Width = 30, Height = 26 };
                var line = new Line
                {
                    X1 = 6,
                    Y1 = 19,
                    X2 = 24,
                    Y2 = 7,
                    Stroke = new SolidColorBrush(strokeColor),
                    StrokeThickness = sw,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Opacity = Math.Clamp(opacity, 0.22, 0.85)
                };
                canvas.Children.Add(line);
                content = canvas;
            }
            else
            {
                double d = Math.Clamp(3.5 + Math.Sqrt(w) * 4.2, 4.0, 17.5);
                content = new Ellipse
                {
                    Width = d,
                    Height = d,
                    Fill = new SolidColorBrush(strokeColor),
                    Opacity = Math.Clamp(opacity, 0.25, 1.0)
                };
            }

            var btn = new Button
            {
                Width = 38,
                Height = 36,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(0),
                Background = new SolidColorBrush(isActive ? activeBg : transparent),
                Content = content
            };
            ToolTipService.SetToolTip(btn, $"Dicke {w:0.#} (erneut tippen: anpassen)");
            btn.Click += (_, _) =>
            {
                if (_renderer.Doc.Settings.GetSizeIndexFor(tool) == idx)
                {
                    OpenToolTunePopup(btn);
                    return;
                }

                _renderer.Doc.Settings.SetSizeIndexFor(tool, idx);
                if (tool == ToolKind.Pen && _renderer.Doc.ActiveTool == ToolKind.Shape && _renderer.Doc.Selection?.IsAuto == true)
                    _renderer.RestyleSelectedShapes(new ShapeReshapeOverrides { Width = _renderer.Doc.Settings.PenWidth });
                RebuildWidthPalette();
                NotifySettingsChanged();
            };
            WidthPalettePanel.Children.Add(btn);
        }
    }

    private UIElement CreateTapeWidthChipVisual(float widthWorld, bool isActive, bool dark)
    {
        float hDip = Math.Clamp(6f + widthWorld * 0.22f, 7f, 16f);
        float wDip = 22f;
        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            float dpiScale = MathF.Max(1f, _renderer.DpiScale);
            using CanvasRenderTarget rt = _renderer.TapeEngine.RenderTapeSwatch(
                device,
                _renderer.Doc.Settings.TapePattern,
                widthDip: wDip,
                heightDip: hDip,
                selected: isActive,
                colorOverride: null,
                activeTapeColor: _renderer.Doc.Settings.TapeColor,
                dark: dark,
                dpiScale: dpiScale);

            int pw = (int)rt.SizeInPixels.Width;
            int ph = (int)rt.SizeInPixels.Height;
            if (pw > 0 && ph > 0)
            {
                byte[] pixels = rt.GetPixelBytes();
                var wb = new WriteableBitmap(pw, ph);
                using (Stream s = wb.PixelBuffer.AsStream())
                    s.Write(pixels, 0, pixels.Length);
                wb.Invalidate();

                return new Image
                {
                    Source = wb,
                    Width = rt.Size.Width,
                    Height = rt.Size.Height,
                    Stretch = Stretch.Uniform
                };
            }
        }
        catch
        {
            // Fallback to colored strip if device temporarily lost
        }

        return new Border
        {
            Width = 22,
            Height = hDip,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(AppPalette.ResolveColor(_renderer.Doc.Settings.TapeColor, dark))
        };
    }

    // =========================================================================
    // Right Toolbar Controls (Insert, Sheet, Background, Snap, Undo/Redo, Zoom, Dark, More)
    // =========================================================================

    private async void MnuImgClip_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        await PasteFromClipboardAsync(atWorld: null);
    }

    private async void MnuImgFile_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary
            };
            picker.FileTypeFilter.Add(".png");
            picker.FileTypeFilter.Add(".jpg");
            picker.FileTypeFilter.Add(".jpeg");
            picker.FileTypeFilter.Add(".webp");
            picker.FileTypeFilter.Add(".bmp");
            picker.FileTypeFilter.Add(".gif");
            if (_windowHandle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, _windowHandle);

            IReadOnlyList<StorageFile> files = await picker.PickMultipleFilesAsync();
            if (files == null || files.Count == 0) return;

            await ImportImageFilesAsync(files, atWorld: null);
        }
        catch (Exception ex)
        {
            ShowToast($"Bild konnte nicht geöffnet werden: {ex.Message}");
        }
    }

    private async void MnuImgPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        try
        {
            var picker = new FileOpenPicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary
            };
            picker.FileTypeFilter.Add(".pdf");
            if (_windowHandle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, _windowHandle);

            StorageFile? file = await picker.PickSingleFileAsync();
            if (file == null) return;

            await ImportPdfFileAsync(file, atWorld: null);
        }
        catch (Exception ex)
        {
            ShowToast($"PDF konnte nicht geöffnet werden: {ex.Message}");
        }
    }

    private void BtnAddSheet_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.AddSheet();
    }

    private void BgFlyout_Opening(object sender, object e)
    {
        BgPattern cur = _renderer.Doc.Paper.Pattern;
        MnuBgDots.IsChecked = cur == BgPattern.Dots;
        MnuBgGrid.IsChecked = cur == BgPattern.Grid;
        MnuBgLines.IsChecked = cur == BgPattern.Lines;
        MnuBgBlank.IsChecked = cur == BgPattern.Blank;
    }

    private void BgMenuItem_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || sender is not ToggleMenuFlyoutItem item || item.Tag is not string tag) return;
        if (Enum.TryParse(tag, out BgPattern pat))
            _renderer.SetPattern(pat);
    }

    private void BtnSnap_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        ToggleSnapToGrid();
    }

    private void ToggleSnapToGrid()
    {
        _renderer.Doc.SnapToGrid = !_renderer.Doc.SnapToGrid;
        UpdateToolbarState();
        ShowToast(_renderer.Doc.SnapToGrid ? "Am Raster ausrichten: ein" : "Am Raster ausrichten: aus");
    }

    private void BtnUndo_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.Undo();
    }

    private void BtnRedo_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.Redo();
    }

    private void BtnZoom_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.ResetZoom();
    }

    private void BtnDark_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        ToggleDarkModeRequested?.Invoke(!_renderer.Doc.DarkMode);
    }

    private void MoreFlyout_Opening(object sender, object e)
    {
        MnuFit.Text = _renderer.Doc.Paper.HasFixedPaper ? "Ganzes Blatt" : "Alles anzeigen";
        MnuFinger.Text = _renderer.Doc.FingerDraw ? "Mit dem Finger zeichnen: ein" : "Mit dem Finger zeichnen: aus";
        MnuFullscreen.Text = _isFullscreen ? "Vollbild beenden (F11)" : "Vollbild (F11)";
        MnuPerfHud.IsChecked = _renderer.Doc.ShowPerfHud;
    }

    private void MnuFit_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.FitToContent();
    }

    private void MnuFinger_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.Doc.FingerDraw = !_renderer.Doc.FingerDraw;
        ShowToast(_renderer.Doc.FingerDraw ? "Mit dem Finger zeichnen: ein" : "Mit dem Finger zeichnen: aus");
    }

    private void MnuFullscreen_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        ToggleFullscreenRequested?.Invoke();
    }

    private async void MnuExportPdf_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _exportService == null || _store == null) return;
        if (_renderer.Doc.Paper.IsInfinite && _renderer.Doc.Items.Count == 0)
        {
            ShowToast("Die Seite ist leer");
            return;
        }

        try
        {
            string baseName = SanitizeExportFileName(_renderer.Doc.CurrentPage?.Name ?? "Notiz");
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = baseName
            };
            picker.FileTypeChoices.Add("PDF-Dokument", new List<string> { ".pdf" });
            if (_windowHandle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, _windowHandle);

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file == null) return;

            ShowToast("PDF wird erstellt …");
            var progress = new Progress<(int CurrentPage, int TotalPages)>(p =>
            {
                if (p.TotalPages > 1)
                    ShowToast($"PDF wird erstellt ({p.CurrentPage} / {p.TotalPages}) …");
            });

            ExportRenderOptions opts = _renderer.CreateExportRenderOptions(_store);
            int pages = await _exportService.ExportPdfToFileAsync(
                file.Path,
                _renderer.Doc.CurrentPage?.Name ?? "Notiz",
                _renderer.Doc.Paper,
                _renderer.Doc.Paper.Pattern,
                _renderer.Doc.Items,
                opts,
                progress);

            ShowToast(pages > 0
                ? $"PDF gespeichert ({pages} {(pages == 1 ? "Seite" : "Seiten")})"
                : "Die Seite ist leer");
        }
        catch (Exception ex)
        {
            ShowToast($"PDF-Export fehlgeschlagen: {ex.Message}");
        }
    }

    private async void MnuExportPng_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _exportService == null || _store == null) return;
        if (_renderer.Doc.Paper.IsInfinite && _renderer.Doc.Items.Count == 0)
        {
            ShowToast("Die Seite ist leer");
            return;
        }

        try
        {
            string baseName = SanitizeExportFileName(_renderer.Doc.CurrentPage?.Name ?? "Notiz");
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.PicturesLibrary,
                SuggestedFileName = baseName
            };
            picker.FileTypeChoices.Add("PNG-Bild", new List<string> { ".png" });
            if (_windowHandle != IntPtr.Zero)
                InitializeWithWindow.Initialize(picker, _windowHandle);

            StorageFile? file = await picker.PickSaveFileAsync();
            if (file == null) return;

            ShowToast("Bild wird gespeichert …");
            ExportRenderOptions opts = _renderer.CreateExportRenderOptions(_store);
            bool ok = await _exportService.ExportPngToFileAsync(
                file.Path,
                _renderer.Doc.Paper,
                _renderer.Doc.Paper.Pattern,
                _renderer.Doc.Items,
                _renderer.CurrentSheetIndex,
                _renderer.Doc.DarkMode,
                forceLightMode: false,
                opts);

            ShowToast(ok ? "PNG gespeichert" : "Die Seite ist leer");
        }
        catch (Exception ex)
        {
            ShowToast($"PNG-Export fehlgeschlagen: {ex.Message}");
        }
    }

    private void MnuPerfHud_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.Doc.ShowPerfHud = !_renderer.Doc.ShowPerfHud;
        UpdatePerfHudVisibility();
    }

    private void MnuStress500_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.AddStressStrokes(500);
    }

    private void MnuStress2000_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.AddStressStrokes(2000);
    }

    private async void MnuClearPage_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi || _renderer.Doc.Items.Count == 0) return;
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Seite leeren?",
            Content = "Alle Inhalte dieser Seite werden entfernt. Mit Rückgängig (Strg+Z) kannst du sie wiederherstellen.",
            PrimaryButtonText = "Seite leeren",
            CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Close
        };

        if (await dlg.ShowAsync() == ContentDialogResult.Primary)
            _renderer.ClearPage();
    }

    private void BtnCornell_Click(object sender, RoutedEventArgs e)
    {
        if (_updatingUi) return;
        _renderer.SetCornellHide(!_renderer.Doc.CornellHideNotes);
    }

    // =========================================================================
    // Floating Selection Bar (#selbar), Graph Live Edit, Note Card & Custom Shapes
    // =========================================================================

    private void BtnSelColor_Click(object sender, RoutedEventArgs e) => _renderer.ApplyColorToSelection();
    private void BtnSelSize_Click(object sender, RoutedEventArgs e) => _renderer.ApplySizeToSelection();
    private void BtnSelDup_Click(object sender, RoutedEventArgs e) => _renderer.DuplicateSelection();
    private void BtnSelDelete_Click(object sender, RoutedEventArgs e) => _renderer.DeleteSelection();

    private void BtnSelGraph_Click(object sender, RoutedEventArgs e)
    {
        SelectionState? sel = _renderer.Doc.Selection;
        if (sel == null || sel.IsEmpty) return;

        string? groupId = SelectionEngine.GetSingleGraphGroupId(_renderer.Doc.Items, sel.Ids);
        if (string.IsNullOrEmpty(groupId)) return;

        GraphMeta? meta = GraphEngine.GetGraphData(groupId, _renderer.Doc.Items, _renderer.Doc.Paper.Pattern);
        if (meta == null) return;

        // Find primary axis stroke for color/width preview
        string colorKey = _renderer.Doc.Settings.PenColor;
        float width = _renderer.Doc.Settings.PenWidth;
        float opacity = _renderer.Doc.Settings.PenOpacity;
        for (int i = 0; i < _renderer.Doc.Items.Count; i++)
        {
            if (_renderer.Doc.Items[i] is StrokeItem st &&
                string.Equals(st.GroupId, groupId, StringComparison.Ordinal) &&
                st.Graph != null)
            {
                colorKey = st.ColorKey;
                width = st.Width;
                opacity = st.CustomOpacity ?? AppPalette.PenAlphaDefault;
                break;
            }
        }

        _graphEditCommittedInSession = false;
        _graphPopup.ConfigureForExistingGraph(groupId, meta, colorKey, width, opacity, _renderer.Doc.DarkMode);
        OpenAnchoredPopup(_graphPopup, BtnSelGraph);
    }

    private void OnGraphSettingsChanged(GraphSettingsChange change)
    {
        if (change.IsEditMode && !string.IsNullOrEmpty(change.EditingGroupId))
        {
            var overrides = new GraphEditOverrides
            {
                TickStep = change.TickStep,
                LabelX = change.LabelX,
                LabelY = change.LabelY,
                LabelZ = change.LabelZ
            };
            bool ok = _renderer.RebuildGraphInPlace(
                change.EditingGroupId,
                overrides,
                mergeIntoCurrentUndoStep: _graphEditCommittedInSession);
            if (ok)
                _graphEditCommittedInSession = true;
            return;
        }

        GraphSettings gs = _renderer.Doc.Settings.Graph;
        gs.Step = change.TickStep;
        if (change.GraphKind == ShapeKind.Axes3)
        {
            gs.LabelX3D = change.LabelX;
            gs.LabelY3D = change.LabelY;
            gs.LabelZ3D = change.LabelZ;
        }
        else
        {
            gs.LabelX = change.LabelX;
            gs.LabelY = change.LabelY;
        }

        UpdateShapeBarVisuals();
        NotifySettingsChanged();
    }

    private void BtnSelNote_Click(object sender, RoutedEventArgs e)
    {
        SelectionState? sel = _renderer.Doc.Selection;
        if (sel == null || sel.IsEmpty) return;

        // Check if selection already includes an existing note mark
        StrokeItem? existingNote = null;
        for (int i = 0; i < _renderer.Doc.Items.Count; i++)
        {
            if (_renderer.Doc.Items[i] is StrokeItem st && st.IsNoteMark && sel.Ids.Contains(st.Id))
            {
                existingNote = st;
                break;
            }
        }

        if (existingNote != null)
        {
            _pendingNoteTargetIds = null;
            OpenNoteCardForItem(existingNote, existingNote.Bounds);
            return;
        }

        // Create a temporary note mark around selected eligible items; commit on NoteSaved if non-empty
        var targetIds = new HashSet<string>(sel.Ids, StringComparer.Ordinal);
        StrokeItem? mark = NoteBadgeRenderer.CreateNoteMark(_renderer.Doc.Items, targetIds, new NoteCardData());
        if (mark == null)
        {
            ShowToast("Für diese Auswahl kann keine Notiz angeheftet werden");
            return;
        }

        _pendingNoteTargetIds = targetIds;
        OpenNoteCardForItem(mark, mark.Bounds);
    }

    private async void BtnSelSaveShape_Click(object sender, RoutedEventArgs e)
    {
        SelectionState? sel = _renderer.Doc.Selection;
        if (sel == null || sel.IsEmpty || _store == null) return;

        var selectedItems = new List<CanvasItem>();
        for (int i = 0; i < _renderer.Doc.Items.Count; i++)
        {
            if (sel.Ids.Contains(_renderer.Doc.Items[i].Id))
                selectedItems.Add(_renderer.Doc.Items[i]);
        }

        string defaultName = CustomShapeEngine.SuggestDefaultName(_customShapes);
        var tb = new TextBox
        {
            Text = defaultName,
            PlaceholderText = "Name der Form",
            SelectionStart = 0,
            SelectionLength = defaultName.Length
        };

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "Als eigene Form speichern",
            Content = tb,
            PrimaryButtonText = "Speichern",
            CloseButtonText = "Abbrechen",
            DefaultButton = ContentDialogButton.Primary
        };

        if (await dlg.ShowAsync() != ContentDialogResult.Primary)
            return;

        string chosenName = string.IsNullOrWhiteSpace(tb.Text) ? defaultName : tb.Text.Trim();
        CustomShapeCreationResult created = CustomShapeEngine.CreateTemplateFromItems(selectedItems, chosenName, _customShapes);
        if (!created.Succeeded || created.Template == null)
        {
            ShowToast(created.ErrorMessage ?? "Form konnte nicht gespeichert werden");
            return;
        }

        await _store.SaveCustomShapeAsync(created.Template);
        _customShapes = await _store.GetCustomShapesAsync();
        _renderer.SetCustomShapes(_customShapes);
        _customShapesPopup.InvalidatePreviewCache(created.Template.Id);
        _customShapesPopup.SetShapes(_customShapes, _renderer.Doc.Settings.ActiveShapeKey, _renderer.Doc.DarkMode);
        CustomShapesChanged?.Invoke(_customShapes);
        ShowToast($"Form „{created.Template.Name}“ gespeichert");
    }

    private async Task DeleteCustomShapeAsync(CustomShapeTemplate tpl)
    {
        if (_store == null) return;
        await _store.DeleteCustomShapeAsync(tpl.Id);
        _customShapes = await _store.GetCustomShapesAsync();
        _renderer.SetCustomShapes(_customShapes);
        _customShapesPopup.InvalidatePreviewCache(tpl.Id);

        if (string.Equals(_renderer.Doc.Settings.ActiveShapeKey, tpl.ShapeSelectionKey, StringComparison.Ordinal))
        {
            _renderer.Doc.Settings.ActiveShapeKey = "rect";
            NotifySettingsChanged();
        }

        _customShapesPopup.SetShapes(_customShapes, _renderer.Doc.Settings.ActiveShapeKey, _renderer.Doc.DarkMode);
        UpdateShapeBarVisuals();
        UpdateShapeButtonIcon();
        CustomShapesChanged?.Invoke(_customShapes);
        ShowToast($"Form „{tpl.Name}“ gelöscht");
    }

    // =========================================================================
    // Note Card, Tape Bubble, Text Editor & Paste Menu Callbacks
    // =========================================================================

    private void OnNoteCardRequested(StrokeItem noteItem, WorldRect box)
    {
        _pendingNoteTargetIds = null;
        OpenNoteCardForItem(noteItem, box);
    }

    private void OpenNoteCardForItem(StrokeItem noteItem, WorldRect box)
    {
        CloseAnchoredPopup();
        HideTapeBubble();
        HidePasteMenu();
        if (_textOverlay.IsOpen) _textOverlay.CommitAndClose();

        _noteCardOverlay.WindowHandle = _windowHandle;
        _noteCardOverlay.TopSafeInset = GetTopSafeInset();
        NoteCardHost.Visibility = Visibility.Visible;
        _noteCardOverlay.Open(noteItem, WorldRectToScreen(box), _renderer.Doc, _renderer.Images);
    }

    private void OnNoteCardSaved(StrokeItem savedItem, bool isDeleted)
    {
        NoteCardHost.Visibility = Visibility.Collapsed;

        HashSet<string>? pendingTargets = _pendingNoteTargetIds;
        _pendingNoteTargetIds = null;

        if (pendingTargets != null)
        {
            if (isDeleted)
                return;

            List<CanvasItem> next = NoteBadgeRenderer.AttachNoteMark(_renderer.Doc.Items, savedItem, pendingTargets);
            _renderer.CommitItems(next, dirtyBoxes: [savedItem.Bounds.Expand(12f)]);
            _renderer.ClearSelection();
            return;
        }

        if (isDeleted)
        {
            WorldRect oldBox = savedItem.Bounds;
            List<CanvasItem> next = NoteBadgeRenderer.DropNoteMark(_renderer.Doc.Items, savedItem.Id);
            _renderer.CommitItems(next, dirtyBoxes: [oldBox.Expand(12f)]);
            _renderer.ClearSelection();
            ShowToast("Notiz gelöscht");
            return;
        }

        // Update existing note mark in place
        var updatedList = new List<CanvasItem>(_renderer.Doc.Items.Count);
        bool replaced = false;
        for (int i = 0; i < _renderer.Doc.Items.Count; i++)
        {
            CanvasItem it = _renderer.Doc.Items[i];
            if (string.Equals(it.Id, savedItem.Id, StringComparison.Ordinal))
            {
                updatedList.Add(savedItem.DeepClone());
                replaced = true;
            }
            else
            {
                updatedList.Add(it);
            }
        }

        if (replaced)
            _renderer.CommitItems(updatedList, dirtyBoxes: [savedItem.Bounds.Expand(12f)]);
    }

    private async void OnNoteCardImageAdded(ImageRecord rec)
    {
        if (string.IsNullOrEmpty(rec.PageId) && _renderer.Doc.CurrentPage != null)
            rec.PageId = _renderer.Doc.CurrentPage.Id;

        _renderer.Images.RegisterRecord(rec);
        if (_store != null)
        {
            try { await _store.SaveImageAsync(rec); }
            catch { }
        }
    }

    private void OnHoverCursorChanged(Vector2? posDip, float radiusDip, bool isEraser, bool isLasso)
    {
        if (!posDip.HasValue || _renderer.SpacePressed || (!isEraser && (isLasso || !_renderer.Doc.ActiveTool.IsInkTool())))
        {
            if (HoverCursorDot.Visibility != Visibility.Collapsed)
                HoverCursorDot.Visibility = Visibility.Collapsed;
            return;
        }

        float r = isEraser ? AppPalette.EraserRadiusDip : Math.Clamp(radiusDip, 1.8f, 24f);
        Color targetColor = isEraser
            ? Color.FromArgb(200, 229, 57, 53)
            : AppPalette.ResolveColor(_renderer.Doc.ActiveColorKey, _renderer.Doc.DarkMode);

        if (MathF.Abs(r - _lastHoverRadius) > 0.15f)
        {
            HoverCursorDot.Width = r * 2.0;
            HoverCursorDot.Height = r * 2.0;
            _lastHoverRadius = r;
        }

        if (isEraser != _lastHoverEraser || targetColor != _lastHoverColor)
        {
            _lastHoverEraser = isEraser;
            _lastHoverColor = targetColor;
            if (isEraser)
            {
                HoverCursorDot.Fill = new SolidColorBrush(Color.FromArgb(26, 229, 57, 53));
                HoverCursorDot.Stroke = new SolidColorBrush(Color.FromArgb(190, 229, 57, 53));
            }
            else
            {
                HoverCursorDot.Fill = new SolidColorBrush(Color.FromArgb(115, targetColor.R, targetColor.G, targetColor.B));
                HoverCursorDot.Stroke = new SolidColorBrush(Color.FromArgb(215, targetColor.R, targetColor.G, targetColor.B));
            }
        }

        HoverDotTransform.X = posDip.Value.X - r;
        HoverDotTransform.Y = posDip.Value.Y - r;
        if (HoverCursorDot.Visibility != Visibility.Visible)
            HoverCursorDot.Visibility = Visibility.Visible;
    }

    private void OnTapeMenuRequested(StrokeItem tape)
    {
        CloseAnchoredPopup();
        HidePasteMenu();

        bool wasOpen = _activeTapeBubbleId != null && TapeBubbleHost.Visibility == Visibility.Visible;
        _activeTapeBubbleId = tape.Id;
        _tapeBubblePopup.BindTape(tape, _renderer.Doc.DarkMode);
        TapeBubbleHost.Visibility = Visibility.Visible;
        bool placedAbove = PositionActiveTapeBubble();
        if (!wasOpen)
            AnimationHelper.PopIn(TapeBubbleHost, new Vector2(0.5f, placedAbove ? 1f : 0f), durationMs: 195);
    }

    private bool PositionActiveTapeBubble()
    {
        if (string.IsNullOrEmpty(_activeTapeBubbleId))
        {
            HideTapeBubble();
            return true;
        }

        if (_renderer.Doc.FindItemById(_activeTapeBubbleId) is not StrokeItem tape || !tape.IsTape)
        {
            HideTapeBubble();
            return true;
        }

        Rect sr = WorldRectToScreen(tape.Bounds);
        double hostW = ActualWidth > 1 ? ActualWidth : 1280;
        double hostH = ActualHeight > 1 ? ActualHeight : 800;
        double top = GetTopSafeInset();

        double bw = TapeBubbleHost.ActualWidth > 10 ? TapeBubbleHost.ActualWidth : 0;
        double bh = TapeBubbleHost.ActualHeight > 10 ? TapeBubbleHost.ActualHeight : 0;
        if (bw < 10 || bh < 10)
        {
            TapeBubbleHost.Measure(new Size(hostW, hostH));
            bw = TapeBubbleHost.DesiredSize.Width > 10 ? TapeBubbleHost.DesiredSize.Width : 280;
            bh = TapeBubbleHost.DesiredSize.Height > 10 ? TapeBubbleHost.DesiredSize.Height : 108;
        }

        double x = Math.Clamp((sr.Left + sr.Right - bw) * 0.5, 8.0, Math.Max(8.0, hostW - bw - 8.0));
        double y = sr.Top - bh - 12.0;
        bool placedAbove = true;
        if (y < top)
        {
            y = sr.Bottom + 12.0;
            placedAbove = false;
        }
        y = Math.Clamp(y, top, Math.Max(top, hostH - bh - 8.0));

        Canvas.SetLeft(TapeBubbleHost, x);
        Canvas.SetTop(TapeBubbleHost, y);
        return placedAbove;
    }

    private void HideTapeBubble(bool immediate = false)
    {
        bool wasOpen = _activeTapeBubbleId != null || TapeBubbleHost.Visibility == Visibility.Visible;
        _activeTapeBubbleId = null;
        if (!wasOpen) return;

        if (immediate)
        {
            AnimationHelper.ResetVisual(TapeBubbleHost);
            TapeBubbleHost.Visibility = Visibility.Collapsed;
        }
        else
        {
            AnimationHelper.PopOut(TapeBubbleHost, new Vector2(0.5f, 1f), durationMs: 115);
        }
    }

    private void OnTextEditorRequested(TextItem? existing, Vector2 worldPos, float? dragWidth)
    {
        CloseAnchoredPopup();
        HideTapeBubble();
        HidePasteMenu();
        if (_textOverlay.IsOpen) _textOverlay.CommitAndClose();

        bool isNew = existing == null;
        TextItem target;
        if (existing != null)
        {
            target = (TextItem)existing.DeepClone();
        }
        else
        {
            float w = dragWidth.HasValue ? MathF.Max(120f, dragWidth.Value) : 280f;
            float fs = _renderer.Doc.Settings.Text.FontSize;
            target = new TextItem
            {
                Id = IdGenerator.NewId(),
                X = worldPos.X,
                Y = worldPos.Y,
                Width = w,
                Height = fs * 1.35f,
                FontFamily = _renderer.Doc.Settings.Text.FontFamily,
                FontSize = fs,
                ColorKey = _renderer.Doc.Settings.PenColor,
                Alignment = NotizenWinUI.Models.TextAlignment.Left,
                Runs = new List<TextRun>()
            };
        }

        _textOverlay.TopSafeInset = GetTopSafeInset();
        TextEditorHost.Visibility = Visibility.Visible;
        _renderer.EditingTextItemId = target.Id;
        _textOverlay.Open(target, _renderer.Doc.View, _renderer.Doc, isNew);
    }

    private void OnTextOverlayCommitted(TextItem committed, bool isEmptyOrDeleted)
    {
        bool wasNew = _textOverlay.IsNewItem;
        _renderer.EditingTextItemId = null;
        TextEditorHost.Visibility = Visibility.Collapsed;

        // Remember user's chosen text font & size
        _renderer.Doc.Settings.Text.FontFamily = committed.FontFamily;
        _renderer.Doc.Settings.Text.FontSize = committed.FontSize;
        NotifySettingsChanged();

        if (isEmptyOrDeleted)
        {
            if (wasNew) return;
            CanvasItem? old = _renderer.Doc.FindItemById(committed.Id);
            if (old == null) return;

            var ids = new HashSet<string>(StringComparer.Ordinal) { committed.Id };
            List<CanvasItem> next = SelectionEngine.DeleteSelection(_renderer.Doc.Items, ids, out List<StrokeItem> dropped);
            var dirty = new List<WorldRect> { old.Bounds.Expand(12f) };
            for (int i = 0; i < dropped.Count; i++) dirty.Add(dropped[i].Bounds.Expand(12f));
            _renderer.CommitItems(next, dirtyBoxes: dirty);
            return;
        }

        if (wasNew)
        {
            List<CanvasItem> next = _renderer.Doc.AppendItems([committed]);
            _renderer.CommitItems(next, dirtyBoxes: [committed.Bounds.Expand(12f)]);
        }
        else
        {
            var next = new List<CanvasItem>(_renderer.Doc.Items.Count);
            WorldRect dirty = committed.Bounds;
            for (int i = 0; i < _renderer.Doc.Items.Count; i++)
            {
                CanvasItem it = _renderer.Doc.Items[i];
                if (string.Equals(it.Id, committed.Id, StringComparison.Ordinal))
                {
                    dirty = dirty.Union(it.Bounds);
                    next.Add(committed);
                }
                else
                {
                    next.Add(it);
                }
            }
            _renderer.CommitItems(next, dirtyBoxes: [dirty.Expand(12f)]);
        }
    }

    private void OnPasteMenuRequested(Vector2 screenPos, Vector2 worldPos)
    {
        CloseAnchoredPopup();
        HideTapeBubble();

        _pendingPasteWorld = worldPos;
        PasteMenuBorder.Visibility = Visibility.Visible;
        PasteMenuBorder.Measure(new Size(300, 100));
        double bw = PasteMenuBorder.DesiredSize.Width > 10 ? PasteMenuBorder.DesiredSize.Width : 120;
        double bh = PasteMenuBorder.DesiredSize.Height > 10 ? PasteMenuBorder.DesiredSize.Height : 44;

        double hostW = ActualWidth > 1 ? ActualWidth : 1280;
        double hostH = ActualHeight > 1 ? ActualHeight : 800;
        double top = GetTopSafeInset();

        double x = Math.Clamp(screenPos.X - bw * 0.5, 8.0, Math.Max(8.0, hostW - bw - 8.0));
        double y = Math.Clamp(screenPos.Y - bh - 14.0, top, Math.Max(top, hostH - bh - 8.0));
        Canvas.SetLeft(PasteMenuBorder, x);
        Canvas.SetTop(PasteMenuBorder, y);
        AnimationHelper.PopIn(PasteMenuBorder, new Vector2(0.5f, 1f), durationMs: 185);
    }

    private void HidePasteMenu(bool immediate = false)
    {
        if (PasteMenuBorder.Visibility != Visibility.Visible) return;
        if (immediate)
        {
            AnimationHelper.ResetVisual(PasteMenuBorder);
            PasteMenuBorder.Visibility = Visibility.Collapsed;
        }
        else
        {
            AnimationHelper.PopOut(PasteMenuBorder, new Vector2(0.5f, 1f), durationMs: 110);
        }
    }

    private async void BtnPasteHere_Click(object sender, RoutedEventArgs e)
    {
        Vector2 world = _pendingPasteWorld;
        HidePasteMenu();
        await PasteFromClipboardAsync(world);
    }

    // =========================================================================
    // Image & PDF Insertion (Clipboard, File Picker, Drag & Drop)
    // =========================================================================

    private void InputSurface_DragOver(object sender, DragEventArgs e)
    {
        if (e.DataView.Contains(StandardDataFormats.StorageItems) || e.DataView.Contains(StandardDataFormats.Bitmap))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = "Bild oder PDF einfügen";
            e.DragUIOverride.IsCaptionVisible = true;
            e.DragUIOverride.IsGlyphVisible = true;
        }
    }

    private async void InputSurface_Drop(object sender, DragEventArgs e)
    {
        Point pos = e.GetPosition(InputSurface);
        Vector2 dropWorld = _renderer.Doc.View.ScreenToWorld((float)pos.X, (float)pos.Y);

        if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            IReadOnlyList<IStorageItem> items = await e.DataView.GetStorageItemsAsync();
            var imgFiles = new List<StorageFile>();
            StorageFile? pdfFile = null;

            foreach (IStorageItem item in items)
            {
                if (item is not StorageFile sf) continue;
                string ext = System.IO.Path.GetExtension(sf.Name);
                if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
                    pdfFile ??= sf;
                else if (SupportedImageExtensions.Contains(ext))
                    imgFiles.Add(sf);
            }

            if (imgFiles.Count > 0)
                await ImportImageFilesAsync(imgFiles, dropWorld);
            if (pdfFile != null)
                await ImportPdfFileAsync(pdfFile, dropWorld);
            return;
        }

        if (e.DataView.Contains(StandardDataFormats.Bitmap))
        {
            RandomAccessStreamReference bmpRef = await e.DataView.GetBitmapAsync();
            using IRandomAccessStreamWithContentType stream = await bmpRef.OpenReadAsync();
            byte[] bytes = await ReadAllBytesAsync(stream);
            if (bytes.Length > 0)
                await InsertImagesFromBlobsAsync([(bytes, stream.ContentType)], dropWorld);
        }
    }

    private async Task PasteFromClipboardAsync(Vector2? atWorld)
    {
        try
        {
            DataPackageView content = Clipboard.GetContent();

            if (content.Contains(StandardDataFormats.StorageItems))
            {
                IReadOnlyList<IStorageItem> items = await content.GetStorageItemsAsync();
                var imgFiles = new List<StorageFile>();
                StorageFile? pdfFile = null;
                foreach (IStorageItem it in items)
                {
                    if (it is not StorageFile sf) continue;
                    string ext = System.IO.Path.GetExtension(sf.Name);
                    if (string.Equals(ext, ".pdf", StringComparison.OrdinalIgnoreCase))
                        pdfFile ??= sf;
                    else if (SupportedImageExtensions.Contains(ext))
                        imgFiles.Add(sf);
                }

                if (imgFiles.Count > 0)
                {
                    await ImportImageFilesAsync(imgFiles, atWorld);
                    return;
                }
                if (pdfFile != null)
                {
                    await ImportPdfFileAsync(pdfFile, atWorld);
                    return;
                }
            }

            if (content.Contains(StandardDataFormats.Bitmap))
            {
                RandomAccessStreamReference bmpRef = await content.GetBitmapAsync();
                using IRandomAccessStreamWithContentType stream = await bmpRef.OpenReadAsync();
                byte[] bytes = await ReadAllBytesAsync(stream);
                if (bytes.Length > 0)
                {
                    string mime = string.IsNullOrWhiteSpace(stream.ContentType) ? "image/png" : stream.ContentType;
                    await InsertImagesFromBlobsAsync([(bytes, mime)], atWorld);
                    return;
                }
            }

            if (content.Contains(StandardDataFormats.Text))
            {
                string text = (await content.GetTextAsync())?.Trim() ?? string.Empty;
                if (!string.IsNullOrEmpty(text))
                {
                    InsertPastedTextBox(text, atWorld);
                    return;
                }
            }

            ShowToast("Kein Bild oder Text in der Zwischenablage");
        }
        catch
        {
            ShowToast("Zwischenablage konnte nicht gelesen werden");
        }
    }

    private void InsertPastedTextBox(string text, Vector2? atWorld)
    {
        Vector2 center = atWorld ?? _renderer.GetViewCenterWorld(GetTopSafeInset());
        float width = Math.Clamp(text.Length * 11f, 220f, 520f);
        float fs = _renderer.Doc.Settings.Text.FontSize;
        var item = new TextItem
        {
            Id = IdGenerator.NewId(),
            X = center.X - width * 0.5f,
            Y = center.Y - fs * 0.7f,
            Width = width,
            Height = fs * 1.35f,
            FontFamily = _renderer.Doc.Settings.Text.FontFamily,
            FontSize = fs,
            ColorKey = _renderer.Doc.Settings.PenColor,
            Alignment = NotizenWinUI.Models.TextAlignment.Left,
            Runs = [new TextRun { Text = text }]
        };

        try
        {
            CanvasDevice device = CanvasDevice.GetSharedDevice();
            item.Height = _renderer.TextEngine.MeasureTextHeight(device, item);
        }
        catch { }

        List<CanvasItem> next = _renderer.Doc.AppendItems([item]);
        _renderer.CommitItems(next, dirtyBoxes: [item.Bounds.Expand(12f)]);
        _renderer.SetSelection(new HashSet<string>(StringComparer.Ordinal) { item.Id }, isAuto: false);
        ShowToast("Text eingefügt");
    }

    private async Task ImportImageFilesAsync(IReadOnlyList<StorageFile> files, Vector2? atWorld)
    {
        var blobs = new List<(byte[] Bytes, string Mime)>(files.Count);
        foreach (StorageFile sf in files)
        {
            using IRandomAccessStreamWithContentType stream = await sf.OpenReadAsync();
            byte[] bytes = await ReadAllBytesAsync(stream);
            if (bytes.Length > 0)
            {
                string mime = string.IsNullOrWhiteSpace(stream.ContentType)
                    ? WireJsonCodec.SniffImageMimeType(bytes)
                    : stream.ContentType;
                blobs.Add((bytes, mime));
            }
        }

        if (blobs.Count > 0)
            await InsertImagesFromBlobsAsync(blobs, atWorld);
    }

    private async Task InsertImagesFromBlobsAsync(List<(byte[] Bytes, string Mime)> blobs, Vector2? atWorld)
    {
        if (blobs.Count == 0 || _renderer.Doc.CurrentPage == null) return;
        IsBusyImporting = true;
        try
        {
            Vector2 origin = atWorld ?? _renderer.GetViewCenterWorld(GetTopSafeInset());
            string pageId = _renderer.Doc.CurrentPage.Id;
            var addedItems = new List<ImageItem>(blobs.Count);
            var addedIds = new HashSet<string>(StringComparer.Ordinal);
            var dirtyBoxes = new List<WorldRect>(blobs.Count);

            float offsetStep = 24f;
            for (int i = 0; i < blobs.Count; i++)
            {
                (byte[] bytes, string mime) = blobs[i];
                (int pxW, int pxH, byte[]? lowBytes) = await DecodeImageMetaAndLowResAsync(bytes);
                if (pxW <= 0 || pxH <= 0)
                {
                    pxW = 640;
                    pxH = 480;
                }

                var rec = new ImageRecord
                {
                    Id = IdGenerator.NewId(),
                    PageId = pageId,
                    MimeType = string.IsNullOrWhiteSpace(mime) ? WireJsonCodec.SniffImageMimeType(bytes) : mime,
                    PixelWidth = pxW,
                    PixelHeight = pxH,
                    FullBytes = bytes,
                    LowResBytes = lowBytes
                };

                if (_store != null)
                    await _store.SaveImageAsync(rec);
                _renderer.Images.RegisterRecord(rec);

                // Reasonable world size (~480 DIP max initial edge, scaled to fit DIN sheet if fixed paper)
                float maxEdge = _renderer.Doc.Paper.HasFixedPaper ? 560f : 520f;
                float scale = MathF.Min(1f, maxEdge / MathF.Max(pxW, pxH));
                float worldW = MathF.Max(48f, pxW * scale);
                float worldH = MathF.Max(48f, pxH * scale);

                float x = origin.X - worldW * 0.5f + i * offsetStep;
                float y = origin.Y - worldH * 0.5f + i * offsetStep;

                var imgItem = new ImageItem
                {
                    Id = IdGenerator.NewId(),
                    ImageId = rec.Id,
                    X = x,
                    Y = y,
                    Width = worldW,
                    Height = worldH
                };
                addedItems.Add(imgItem);
                addedIds.Add(imgItem.Id);
                dirtyBoxes.Add(imgItem.Bounds.Expand(12f));
            }

            // Splice images behind strokes (same Z-order rule as app.js)
            List<CanvasItem> next = SpliceImagesIntoItems(_renderer.Doc.Items, addedItems);
            _renderer.CommitItems(next, dirtyBoxes: dirtyBoxes);
            _renderer.SetSelection(addedIds, isAuto: false);
            ShowToast(addedItems.Count == 1 ? "Bild eingefügt" : $"{addedItems.Count} Bilder eingefügt");
        }
        finally
        {
            IsBusyImporting = false;
        }
    }

    private async Task ImportPdfFileAsync(StorageFile file, Vector2? atWorld)
    {
        if (_renderer.Doc.CurrentPage == null) return;
        IsBusyImporting = true;
        try
        {
            ShowToast("PDF wird eingefügt …");
            int curSheet = _renderer.CurrentSheetIndex;
            Vector2 origin = atWorld ?? _renderer.GetViewCenterWorld(GetTopSafeInset());

            var progress = new Progress<(int CurrentPage, int TotalPages)>(p =>
            {
                if (p.TotalPages > 1)
                    ShowToast($"PDF wird eingefügt ({p.CurrentPage} / {p.TotalPages}) …");
            });

            PdfImportResult res = await _renderer.Pdf.ImportPdfAsync(
                file,
                _renderer.Doc,
                _renderer.Images,
                curSheet,
                origin,
                persistRecordAsync: rec => _store != null ? _store.SaveImageAsync(rec) : Task.CompletedTask,
                progress: progress);

            if (res.AddedItems.Count > 0)
            {
                List<CanvasItem> baseItems = res.ExtraSheetsNeeded > 0 && _renderer.Doc.Paper.HasFixedPaper
                    ? PdfPageManager.ShiftItemsBelowSheet(_renderer.Doc.Items, _renderer.Doc.Paper, curSheet, res.ExtraSheetsNeeded)
                    : new List<CanvasItem>(_renderer.Doc.Items);

                List<CanvasItem> next = SpliceImagesIntoItems(baseItems, res.AddedItems);
                int? newSheets = _renderer.Doc.Paper.HasFixedPaper
                    ? _renderer.Doc.Paper.EffectiveSheetCount + res.ExtraSheetsNeeded
                    : null;

                _renderer.CommitItems(next, newSheetCount: newSheets, invalidateAll: true);
                if (_renderer.Doc.Paper.HasFixedPaper)
                    _renderer.ShowSheet(res.FirstSheetIndex);
            }

            ShowToast(res.FormatGermanToast(_renderer.Doc.Paper.HasFixedPaper));
        }
        catch (Exception ex)
        {
            ShowToast($"PDF-Import fehlgeschlagen: {ex.Message}");
        }
        finally
        {
            IsBusyImporting = false;
        }
    }

    private static List<CanvasItem> SpliceImagesIntoItems(IReadOnlyList<CanvasItem> existing, IReadOnlyList<ImageItem> addedImages)
    {
        int insertAt = 0;
        while (insertAt < existing.Count && existing[insertAt] is ImageItem)
            insertAt++;

        var next = new List<CanvasItem>(existing.Count + addedImages.Count);
        for (int i = 0; i < insertAt; i++)
            next.Add(existing[i]);
        for (int i = 0; i < addedImages.Count; i++)
            next.Add(addedImages[i]);
        for (int i = insertAt; i < existing.Count; i++)
            next.Add(existing[i]);

        for (int i = 0; i < next.Count; i++)
            next[i].Order = i + 1;
        return next;
    }

    private static async Task<(int Width, int Height, byte[]? LowResBytes)> DecodeImageMetaAndLowResAsync(byte[] bytes)
    {
        try
        {
            using var ms = new InMemoryRandomAccessStream();
            await ms.WriteAsync(bytes.AsBuffer());
            ms.Seek(0);
            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(ms);
            int w = (int)decoder.PixelWidth;
            int h = (int)decoder.PixelHeight;

            if (w <= ImageRecord.LowResMaxWidth)
                return (w, h, null);

            uint lowW = ImageRecord.LowResMaxWidth;
            uint lowH = (uint)Math.Max(1, (int)Math.Round(h * ((double)lowW / w)));
            using var outStream = new InMemoryRandomAccessStream();
            BitmapEncoder encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, outStream);
            SoftwareBitmap sb = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
            using (sb)
            {
                encoder.SetSoftwareBitmap(sb);
                encoder.BitmapTransform.ScaledWidth = lowW;
                encoder.BitmapTransform.ScaledHeight = lowH;
                encoder.BitmapTransform.InterpolationMode = BitmapInterpolationMode.Linear;
                await encoder.FlushAsync();
            }

            outStream.Seek(0);
            byte[] lowBytes = await ReadAllBytesAsync(outStream);
            return (w, h, lowBytes);
        }
        catch
        {
            return (0, 0, null);
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        ulong size = stream.Size;
        if (size == 0) return Array.Empty<byte>();
        byte[] buffer = new byte[size];
        await stream.ReadAsync(buffer.AsBuffer(), (uint)size, InputStreamOptions.None);
        return buffer;
    }

    private async Task UpdatePageThumbnailIfNeededAsync(string pageId)
    {
        if (_store == null || _exportService == null) return;
        try
        {
            if (_renderer.Doc.Items.Count == 0)
            {
                _store.DeleteThumbnail(pageId);
                _renderer.Doc.ThumbnailDirty = false;
                return;
            }

            bool exists = _store.FindExistingThumbnailPath(pageId) != null;
            if (!_renderer.Doc.ThumbnailDirty && exists)
                return;

            ExportRenderOptions opts = _renderer.CreateExportRenderOptions(_store);
            byte[]? png = await _exportService.RenderThumbnailPngAsync(
                _renderer.Doc.Paper,
                _renderer.Doc.Paper.Pattern,
                _renderer.Doc.Items,
                darkMode: false,
                options: opts);

            if (png != null && png.Length > 0)
                await _store.SaveThumbnailPngAsync(pageId, png);

            _renderer.Doc.ThumbnailDirty = false;
        }
        catch
        {
            // Never block navigation/close on thumbnail generation failure
        }
    }

    // =========================================================================
    // Anchored Popups Host & Positioning
    // =========================================================================

    private void OpenAnchoredPopup(UIElement popup, FrameworkElement anchor)
    {
        CloseAnchoredPopup(immediate: true);
        HideTapeBubble();
        HidePasteMenu();

        _openAnchoredPopup = popup;
        _anchoredPopupOwner = anchor;
        PopupDismissBackdrop.Visibility = Visibility.Visible;
        if (!AnchoredPopupCanvas.Children.Contains(popup))
            AnchoredPopupCanvas.Children.Add(popup);

        AnimationHelper.ResetVisual(popup);
        bool flippedAbove = PositionAnchoredPopup(popup, anchor);
        _anchoredPopupOrigin = new Vector2(0.5f, flippedAbove ? 1f : 0f);
        AnimationHelper.PopIn(popup, _anchoredPopupOrigin, durationMs: 210);

        DispatcherQueue.TryEnqueue(() =>
        {
            if (_openAnchoredPopup == popup && _anchoredPopupOwner == anchor)
                PositionAnchoredPopup(popup, anchor);
        });
    }

    private bool PositionAnchoredPopup(UIElement popup, FrameworkElement anchor)
    {
        double hostW = ActualWidth > 1 ? ActualWidth : 1280;
        double hostH = ActualHeight > 1 ? ActualHeight : 800;

        popup.Measure(new Size(hostW, hostH));
        double pw = popup.DesiredSize.Width > 10 ? popup.DesiredSize.Width : 280;
        double ph = popup.DesiredSize.Height > 10 ? popup.DesiredSize.Height : 220;

        Point pt = anchor.TransformToVisual(EditorRoot).TransformPoint(new Point(0, 0));
        double ax = pt.X;
        double ay = pt.Y;
        double aw = anchor.ActualWidth;
        double ah = anchor.ActualHeight;

        double x = Math.Clamp(ax + (aw - pw) * 0.5, 10.0, Math.Max(10.0, hostW - pw - 10.0));
        double y = ay + ah + 8.0;
        bool flippedAbove = false;
        if (y + ph > hostH - 10.0)
        {
            y = Math.Max(10.0, ay - ph - 8.0);
            flippedAbove = true;
        }

        Canvas.SetLeft(popup, x);
        Canvas.SetTop(popup, y);
        return flippedAbove;
    }

    private void CloseAnchoredPopup(bool immediate = false)
    {
        UIElement? closing = _openAnchoredPopup;
        _openAnchoredPopup = null;
        _anchoredPopupOwner = null;
        PopupDismissBackdrop.Visibility = Visibility.Collapsed;

        if (closing == null) return;

        if (immediate)
        {
            AnimationHelper.ResetVisual(closing);
            AnchoredPopupCanvas.Children.Remove(closing);
            return;
        }

        AnimationHelper.PopOut(closing, _anchoredPopupOrigin, onComplete: () =>
        {
            if (_openAnchoredPopup != closing)
                AnchoredPopupCanvas.Children.Remove(closing);
        }, durationMs: 120);
    }

    private void PopupDismissBackdrop_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        CloseAnchoredPopup();
        e.Handled = true;
    }

    private void CloseAllTransientUi(bool commitText, bool commitNote)
    {
        CloseAnchoredPopup(immediate: true);
        HideTapeBubble(immediate: true);
        HidePasteMenu(immediate: true);
        HoverCursorDot.Visibility = Visibility.Collapsed;

        _selBarShown = false;
        _shapePopShown = false;
        AnimationHelper.ResetVisual(SelBar);
        SelBar.Visibility = Visibility.Collapsed;
        AnimationHelper.ResetVisual(ShapePopHost);
        ShapePopHost.Visibility = Visibility.Collapsed;

        if (_textOverlay.IsOpen)
        {
            if (commitText) _textOverlay.CommitAndClose();
            else
            {
                _renderer.EditingTextItemId = null;
                TextEditorHost.Visibility = Visibility.Collapsed;
            }
        }

        if (_noteCardOverlay.IsOpen)
        {
            if (commitNote) _noteCardOverlay.Close();
            else NoteCardHost.Visibility = Visibility.Collapsed;
        }
    }

    // =========================================================================
    // Dynamic Overlays: Selection Bar (#selbar), ShapePop (#shapePop) & Cornell Button
    // =========================================================================

    private void UpdateSelectionOverlays()
    {
        SelectionState? sel = _renderer.Doc.Selection;
        bool hideSelUi = sel == null
                         || sel.IsEmpty
                         || sel.IsAuto
                         || _renderer.IsTransformingSelection
                         || _renderer.Doc.ActiveTool == ToolKind.Shape;

        if (hideSelUi)
        {
            if (_selBarShown)
            {
                _selBarShown = false;
                AnimationHelper.AnimateBarOut(SelBar, slideY: -4f, durationMs: 110);
            }
            if (_shapePopShown)
            {
                _shapePopShown = false;
                AnimationHelper.PopOut(ShapePopHost, new Vector2(0f, 0.25f), durationMs: 115);
            }
            return;
        }

        SelectionFacts facts = SelectionEngine.GetSelectionFacts(sel, _renderer.Doc.Items);
        BtnSelColor.Visibility = facts.HasStrokes ? Visibility.Visible : Visibility.Collapsed;
        BtnSelSize.Visibility = facts.HasStrokes ? Visibility.Visible : Visibility.Collapsed;
        BtnSelGraph.Visibility = !string.IsNullOrEmpty(facts.SingleGraphGroupId) ? Visibility.Visible : Visibility.Collapsed;
        BtnSelNote.Visibility = facts.CanAttachNote ? Visibility.Visible : Visibility.Collapsed;

        bool canSaveShape = facts.SelectedItems.Any(it => it is StrokeItem s && !s.IsTape && !s.IsNoteMark);
        BtnSelSaveShape.Visibility = canSaveShape ? Visibility.Visible : Visibility.Collapsed;

        bool showShapePop = SelectionEngine.CanShowShapePop(sel, _renderer.Doc.Items, _renderer.Doc.ActiveTool);
        if (showShapePop)
        {
            var basicShapes = new List<StrokeItem>();
            for (int i = 0; i < facts.SelectedItems.Count; i++)
                if (facts.SelectedItems[i] is StrokeItem st && SelectionEngine.IsRestylable(st))
                    basicShapes.Add(st);
            _shapeStylePopup.BindSelection(basicShapes, _renderer.Doc.Settings, _renderer.Doc.DarkMode);
        }

        bool animateSelIn = !_selBarShown;
        _selBarShown = true;
        SelBar.Visibility = Visibility.Visible;

        bool animatePopIn = showShapePop && !_shapePopShown;
        if (showShapePop)
        {
            _shapePopShown = true;
            ShapePopHost.Visibility = Visibility.Visible;
        }
        else if (_shapePopShown)
        {
            _shapePopShown = false;
            AnimationHelper.PopOut(ShapePopHost, new Vector2(0f, 0.25f), durationMs: 115);
        }

        PositionSelectionOverlaysCore(sel!, showShapePop, measureIfZero: true);

        if (animateSelIn)
            AnimationHelper.AnimateBarIn(SelBar, slideY: 6f, durationMs: 180);
        if (animatePopIn)
            AnimationHelper.PopIn(ShapePopHost, new Vector2(0f, 0.2f), durationMs: 195);
    }

    /// <summary>
    /// Fast viewport-only reposition called on 120Hz pan/zoom/wheel without re-running
    /// SelectionFacts or re-binding ShapeStylePopup!
    /// </summary>
    private void RepositionSelectionOverlaysFast()
    {
        if (!_selBarShown) return;
        SelectionState? sel = _renderer.Doc.Selection;
        if (sel == null || sel.IsEmpty) return;
        PositionSelectionOverlaysCore(sel, _shapePopShown, measureIfZero: false);
    }

    private void PositionSelectionOverlaysCore(SelectionState sel, bool positionShapePop, bool measureIfZero)
    {
        double hostW = ActualWidth > 1 ? ActualWidth : 1280;
        double hostH = ActualHeight > 1 ? ActualHeight : 800;
        double top = GetTopSafeInset();

        Rect sr = WorldRectToScreen(sel.Bounds);
        double bw = SelBar.ActualWidth;
        double bh = SelBar.ActualHeight;
        if (measureIfZero || bw < 10 || bh < 10)
        {
            SelBar.Measure(new Size(hostW, hostH));
            bw = SelBar.DesiredSize.Width > 10 ? SelBar.DesiredSize.Width : 340;
            bh = SelBar.DesiredSize.Height > 10 ? SelBar.DesiredSize.Height : 42;
        }

        double x = Math.Clamp((sr.Left + sr.Right - bw) * 0.5, 10.0, Math.Max(10.0, hostW - bw - 10.0));
        double y = sr.Top - bh - 12.0;
        if (y < top) y = sr.Bottom + 12.0;
        y = Math.Clamp(y, top, Math.Max(top, hostH - bh - 10.0));

        Canvas.SetLeft(SelBar, x);
        Canvas.SetTop(SelBar, y);

        if (positionShapePop)
        {
            double pw = ShapePopHost.ActualWidth;
            double ph = ShapePopHost.ActualHeight;
            if (measureIfZero || pw < 10 || ph < 10)
            {
                ShapePopHost.Measure(new Size(hostW, hostH));
                pw = ShapePopHost.DesiredSize.Width > 10 ? ShapePopHost.DesiredSize.Width : 230;
                ph = ShapePopHost.DesiredSize.Height > 10 ? ShapePopHost.DesiredSize.Height : 250;
            }

            double px = sr.Right + 14.0;
            if (px + pw > hostW - 10.0) px = sr.Left - pw - 14.0;
            px = Math.Clamp(px, 10.0, Math.Max(10.0, hostW - pw - 10.0));
            double py = Math.Clamp(sr.Top, top, Math.Max(top, hostH - ph - 10.0));

            Canvas.SetLeft(ShapePopHost, px);
            Canvas.SetTop(ShapePopHost, py);
        }
    }

    private void UpdateCornellButton()
    {
        if (!_renderer.Doc.Paper.IsCornell)
        {
            BtnCornell.Visibility = Visibility.Collapsed;
            return;
        }

        double hostW = ActualWidth > 1 ? ActualWidth : 1280;
        double hostH = ActualHeight > 1 ? ActualHeight : 800;
        double top = GetTopSafeInset();

        int sheetIdx = _renderer.CurrentSheetIndex;
        if (_renderer.Doc.Paper.CornellOf(sheetIdx) is not { } cl)
        {
            BtnCornell.Visibility = Visibility.Collapsed;
            return;
        }
        WorldRect notes = cl.NotesRect;

        Vector2 tr = _renderer.Doc.View.WorldToScreen(notes.Right, notes.Top);
        Vector2 tl = _renderer.Doc.View.WorldToScreen(notes.Left, notes.Top);
        Vector2 bl = _renderer.Doc.View.WorldToScreen(notes.Left, notes.Bottom);

        BtnCornell.Visibility = Visibility.Visible;
        TxtCornellLabel.Text = _renderer.Doc.CornellHideNotes ? "Aufdecken" : "Verdecken";
        ApplyCornellButtonTheme();

        BtnCornell.Measure(new Size(200, 48));
        double bw = BtnCornell.DesiredSize.Width > 10 ? BtnCornell.DesiredSize.Width : 112;
        double bh = BtnCornell.DesiredSize.Height > 10 ? BtnCornell.DesiredSize.Height : 32;

        if (tr.X - tl.X < bw + 14.0 || bl.Y < top || tr.Y > hostH)
        {
            BtnCornell.Visibility = Visibility.Collapsed;
            return;
        }

        double x = Math.Clamp(tr.X - bw - 10.0, Math.Max(8.0, tl.X + 8.0), Math.Max(8.0, hostW - bw - 8.0));
        double y = Math.Clamp(tr.Y + 8.0, top + 4.0, Math.Max(top + 4.0, bl.Y - bh - 8.0));
        Canvas.SetLeft(BtnCornell, x);
        Canvas.SetTop(BtnCornell, y);
    }

    // =========================================================================
    // Toolbar Visual Sync, Shape Icons & Theme
    // =========================================================================

    private void UpdateToolbarState()
    {
        ToolKind tool = _renderer.Doc.ActiveTool;
        bool dark = _renderer.Doc.DarkMode;
        Color activeBg = dark ? Color.FromArgb(56, 92, 168, 255) : Color.FromArgb(42, 29, 111, 214);
        Color transparent = Color.FromArgb(0, 0, 0, 0);

        Button[] toolButtons = [BtnPen, BtnHl, BtnText, BtnShape, BtnLasso, BtnTape, BtnEraser, BtnHand];
        ToolKind[] toolKinds = [ToolKind.Pen, ToolKind.Highlighter, ToolKind.Text, ToolKind.Shape, ToolKind.Lasso, ToolKind.Tape, ToolKind.Eraser, ToolKind.Hand];

        for (int i = 0; i < toolButtons.Length; i++)
            toolButtons[i].Background = new SolidColorBrush(toolKinds[i] == tool ? activeBg : transparent);

        bool showShapeBar = tool == ToolKind.Shape;
        if (showShapeBar != _shapeBarShown)
        {
            _shapeBarShown = showShapeBar;
            if (showShapeBar)
                AnimationHelper.AnimateBarIn(ShapeSubBar, slideY: -6f, durationMs: 185);
            else
                AnimationHelper.AnimateBarOut(ShapeSubBar, slideY: -5f, durationMs: 115);
        }
        _renderer.TopSafeInsetDip = GetTopSafeInset();

        bool fixedPaper = _renderer.Doc.Paper.HasFixedPaper;
        BtnAddSheet.Visibility = fixedPaper ? Visibility.Visible : Visibility.Collapsed;
        TxtSheetCounter.Visibility = fixedPaper ? Visibility.Visible : Visibility.Collapsed;

        BtnSnap.Background = new SolidColorBrush(_renderer.Doc.SnapToGrid ? activeBg : transparent);
        BtnUndo.IsEnabled = _renderer.Doc.CanUndo;
        BtnUndo.Opacity = _renderer.Doc.CanUndo ? 1.0 : 0.35;
        BtnRedo.IsEnabled = _renderer.Doc.CanRedo;
        BtnRedo.Opacity = _renderer.Doc.CanRedo ? 1.0 : 0.35;

        UpdateZoomAndSheetCounter();
        UpdateShapeBarVisuals();
        UpdateShapeButtonIcon();
    }

    private void UpdateZoomAndSheetCounter()
    {
        string zoomText = $"{Math.Round(_renderer.Doc.View.Zoom * 100f)} %";
        if (!string.Equals(zoomText, _lastZoomText, StringComparison.Ordinal))
        {
            _lastZoomText = zoomText;
            TxtZoom.Text = zoomText;
        }

        if (_renderer.Doc.Paper.HasFixedPaper)
        {
            string sheetText = $"{_renderer.CurrentSheetIndex + 1} / {_renderer.Doc.Paper.EffectiveSheetCount}";
            if (!string.Equals(sheetText, _lastSheetText, StringComparison.Ordinal))
            {
                _lastSheetText = sheetText;
                TxtSheetCounter.Text = sheetText;
            }
        }
    }

    private void UpdateShapeBarVisuals()
    {
        bool dark = _renderer.Doc.DarkMode;
        Color activeBg = dark ? Color.FromArgb(56, 92, 168, 255) : Color.FromArgb(42, 29, 111, 214);
        Color transparent = Color.FromArgb(0, 0, 0, 0);
        string activeKey = _renderer.Doc.Settings.ActiveShapeKey;
        bool isCustom = activeKey.StartsWith("custom:", StringComparison.Ordinal);

        Button[] builtIns =
        [
            BtnShLine, BtnShArrow, BtnShArrow2, BtnShRect, BtnShEllipse, BtnShTri, BtnShRTri, BtnShDiamond,
            BtnShAxes2, BtnShAxes2P, BtnShAxes3
        ];

        for (int i = 0; i < builtIns.Length; i++)
        {
            bool active = !isCustom && string.Equals(builtIns[i].Tag as string, activeKey, StringComparison.Ordinal);
            builtIns[i].Background = new SolidColorBrush(active ? activeBg : transparent);
        }

        BtnCustomShapes.Background = new SolidColorBrush(isCustom ? activeBg : transparent);

        // Update Graph tooltips with custom axis labels
        GraphSettings g = _renderer.Doc.Settings.Graph;
        ToolTipService.SetToolTip(BtnShAxes2, $"Koordinatensystem ({g.LabelX}, {g.LabelY})");
        ToolTipService.SetToolTip(BtnShAxes2P, $"Nur positiv ({g.LabelX}, {g.LabelY})");
        ToolTipService.SetToolTip(BtnShAxes3, $"3D ({g.LabelX3D}, {g.LabelY3D}, {g.LabelZ3D})");

        // Inline style controls apply only to basic shapes (dimmed for Graph or Custom)
        bool isBasic = !isCustom && ModelWireKeys.TryParseShapeKind(activeKey, out ShapeKind sk) && sk.IsBasic();
        ShapeStylePanel.Opacity = isBasic ? 1.0 : 0.42;
        ShapeStylePanel.IsHitTestVisible = isBasic;

        ShapeStyle st = _renderer.Doc.Settings.ShapeStyle;
        BtnDsSolid.Background = new SolidColorBrush(st.DashStyle == StrokeDashStyle.Solid ? activeBg : transparent);
        BtnDsDash.Background = new SolidColorBrush(st.DashStyle == StrokeDashStyle.Dash ? activeBg : transparent);
        BtnDsDot.Background = new SolidColorBrush(st.DashStyle == StrokeDashStyle.Dot ? activeBg : transparent);

        BtnRnd0.Background = new SolidColorBrush(!st.Rounded ? activeBg : transparent);
        BtnRnd1.Background = new SolidColorBrush(st.Rounded ? activeBg : transparent);

        BtnSl0.Background = new SolidColorBrush(st.Sloppiness == ShapeSloppiness.Exact ? activeBg : transparent);
        BtnSl1.Background = new SolidColorBrush(st.Sloppiness == ShapeSloppiness.HandDrawn ? activeBg : transparent);
        BtnSl2.Background = new SolidColorBrush(st.Sloppiness == ShapeSloppiness.Sketchy ? activeBg : transparent);

        BtnFsNone.Background = new SolidColorBrush(st.FillStyle == ShapeFillStyle.None ? activeBg : transparent);
        BtnFsHachure.Background = new SolidColorBrush(st.FillStyle == ShapeFillStyle.Hachure ? activeBg : transparent);
        BtnFsCross.Background = new SolidColorBrush(st.FillStyle == ShapeFillStyle.Cross ? activeBg : transparent);
        BtnFsSolid.Background = new SolidColorBrush(st.FillStyle == ShapeFillStyle.Solid ? activeBg : transparent);
    }

    private void UpdateShapeButtonIcon()
    {
        BtnShapeIconHost.Children.Clear();
        string key = _renderer.Doc.Settings.ActiveShapeKey;
        bool dark = _renderer.Doc.DarkMode;
        Color ink = dark ? Color.FromArgb(255, 236, 236, 236) : Color.FromArgb(255, 31, 31, 31);

        if (key.StartsWith("custom:", StringComparison.Ordinal))
        {
            string customId = key["custom:".Length..];
            CustomShapeTemplate? tpl = _customShapes.Find(s => string.Equals(s.Id, customId, StringComparison.Ordinal));
            if (tpl != null)
            {
                try
                {
                    WriteableBitmap? bmp = CustomShapesPopup.RenderPreviewBitmap(tpl, 20, MathF.Max(1f, _renderer.DpiScale), dark);
                    if (bmp != null)
                    {
                        BtnShapeIconHost.Children.Add(new Image { Source = bmp, Width = 20, Height = 20, Stretch = Stretch.Uniform });
                        return;
                    }
                }
                catch { }
            }
        }

        // Vector icon matching the active built-in shape
        var c = new Canvas { Width = 24, Height = 24 };
        var brush = new SolidColorBrush(ink);
        switch (key)
        {
            case "line":
                c.Children.Add(MakeIconPath("M 4.5,19.5 L 19.5,4.5", brush, 1.9));
                break;
            case "arrow":
                c.Children.Add(MakeIconPath("M 4.5,19.5 L 14.2,9.8", brush, 1.9));
                c.Children.Add(MakeFilledIconPath("M 19.5,4.5 L 16,13 Q 14.9,9.1 11,8 Z", brush));
                break;
            case "arrow2":
                c.Children.Add(MakeIconPath("M 8.9,15.1 L 15.1,8.9", brush, 1.9));
                c.Children.Add(MakeFilledIconPath("M 19.5,4.5 L 16.6,11.5 Q 15.7,8.3 12.5,7.4 Z M 4.5,19.5 L 7.4,12.5 Q 8.3,15.7 11.5,16.6 Z", brush));
                break;
            case "ellipse":
                var el = new Ellipse { Width = 17.6, Height = 12.6, Stroke = brush, StrokeThickness = 1.9 };
                Canvas.SetLeft(el, 3.2); Canvas.SetTop(el, 5.7);
                c.Children.Add(el);
                break;
            case "tri":
                c.Children.Add(MakeIconPath("M 12,4.5 L 20.5,19.5 L 3.5,19.5 Z", brush, 1.9));
                break;
            case "rtri":
                c.Children.Add(MakeIconPath("M 5,4.5 L 5,19.5 L 19.5,19.5 Z M 5,16 L 8.5,16 L 8.5,19.5", brush, 1.9));
                break;
            case "diamond":
                c.Children.Add(MakeIconPath("M 12,3.5 L 19.5,12 L 12,20.5 L 4.5,12 Z", brush, 1.9));
                break;
            case "axes2":
                c.Children.Add(MakeIconPath("M 2.5,12 L 17.5,12 M 12,21.5 L 12,6.5", brush, 1.8));
                c.Children.Add(MakeFilledIconPath("M 21.5,12 L 17,10.1 Q 18.1,12 17,13.9 Z M 12,2.5 L 13.9,7 Q 12,5.9 10.1,7 Z", brush));
                break;
            case "axes2p":
                c.Children.Add(MakeIconPath("M 4.5,19.5 L 17.5,19.5 M 4.5,19.5 L 4.5,6.5", brush, 1.8));
                c.Children.Add(MakeFilledIconPath("M 21.5,19.5 L 17,17.6 Q 18.1,19.5 17,21.4 Z M 4.5,2.5 L 6.4,7 Q 4.5,5.9 2.6,7 Z", brush));
                break;
            case "axes3":
                c.Children.Add(MakeIconPath("M 10,14 L 10,6.5 M 10,14 L 17.5,14 M 10,14 L 5.8,18.2", brush, 1.8));
                c.Children.Add(MakeFilledIconPath("M 10,2.5 L 11.9,7 Q 10,5.9 8.1,7 Z M 21.5,14 L 17,12.1 Q 18.1,14 17,15.9 Z M 3,21 L 4.8,16.5 Q 5.4,18.6 7.5,19.2 Z", brush));
                break;
            default:
                var rect = new Rectangle { Width = 17, Height = 12, RadiusX = 1, RadiusY = 1, Stroke = brush, StrokeThickness = 1.9 };
                Canvas.SetLeft(rect, 3.5); Canvas.SetTop(rect, 6);
                c.Children.Add(rect);
                break;
        }

        BtnShapeIconHost.Children.Add(new Viewbox { Width = 20, Height = 20, Child = c });
    }

    private static XamlPath MakeIconPath(string data, Brush stroke, double thickness) => new()
    {
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data),
        Stroke = stroke,
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round
    };

    private static XamlPath MakeFilledIconPath(string data, Brush fill) => new()
    {
        Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data),
        Fill = fill
    };

    private void ApplyThemeInternal(bool dark)
    {
        Color surface = dark ? Color.FromArgb(250, 35, 36, 39) : Color.FromArgb(250, 255, 255, 255);
        Color border = dark ? Color.FromArgb(255, 54, 56, 60) : Color.FromArgb(255, 224, 224, 224);
        Color text = dark ? Color.FromArgb(255, 236, 236, 236) : Color.FromArgb(255, 31, 31, 31);
        Color muted = dark ? Color.FromArgb(255, 154, 154, 160) : Color.FromArgb(255, 102, 102, 102);
        Color desk = AppPalette.DeskColor(dark);

        var surfaceBrush = new SolidColorBrush(surface);
        var borderBrush = new SolidColorBrush(border);
        var textBrush = new SolidColorBrush(text);
        var mutedBrush = new SolidColorBrush(muted);

        EditorRoot.Background = new SolidColorBrush(desk);
        ToolbarBorder.Background = surfaceBrush;
        ToolbarBorder.BorderBrush = borderBrush;
        ShapeSubBar.Background = surfaceBrush;
        ShapeSubBar.BorderBrush = borderBrush;
        SelBar.Background = surfaceBrush;
        SelBar.BorderBrush = borderBrush;
        PasteMenuBorder.Background = surfaceBrush;
        PasteMenuBorder.BorderBrush = borderBrush;

        Sep1.Background = borderBrush;
        Sep2.Background = borderBrush;
        Sep3.Background = borderBrush;
        Sep4.Background = borderBrush;
        SbSep1.Background = borderBrush;
        SbSep2.Background = borderBrush;
        SbSep3.Background = borderBrush;

        GrpDash.BorderBrush = borderBrush;
        GrpRound.BorderBrush = borderBrush;
        GrpSlop.BorderBrush = borderBrush;
        GrpFill.BorderBrush = borderBrush;

        TxtPageTitle.Foreground = textBrush;
        TxtZoom.Foreground = mutedBrush;
        TxtSheetCounter.Foreground = mutedBrush;
        IcoDark.Glyph = dark ? "\uE706" : "\uE708";
        IcoDark.Foreground = textBrush;

        BtnSelColor.Foreground = textBrush;
        BtnSelSize.Foreground = textBrush;
        BtnSelGraph.Foreground = textBrush;
        BtnSelNote.Foreground = textBrush;
        BtnSelDup.Foreground = textBrush;
        BtnSelSaveShape.Foreground = textBrush;
        BtnPasteHere.Foreground = textBrush;

        // Recolor toolbar & sub-bar SVG icons
        RecolorVectorTree(ToolbarBorder, textBrush);
        RecolorVectorTree(ShapeSubBar, textBrush);
        ApplyCornellButtonTheme();

        // Propagate theme to all peer popups/overlays
        _colorPopup.ApplyTheme(dark);
        _tunePopup.ApplyTheme(dark);
        _graphPopup.ApplyTheme(dark);
        _tapeBubblePopup.ApplyTheme(dark);
        _shapeStylePopup.ApplyTheme(dark);
        _customShapesPopup.ApplyTheme(dark);
        _textOverlay.ApplyTheme(dark);
        _noteCardOverlay.ApplyTheme(dark);
    }

    private void ApplyCornellButtonTheme()
    {
        bool dark = _renderer.Doc.DarkMode;
        bool active = _renderer.Doc.CornellHideNotes;
        if (active)
        {
            Color accent = AppPalette.SelectionBlue(dark);
            BtnCornell.Background = new SolidColorBrush(accent);
            BtnCornell.BorderBrush = new SolidColorBrush(accent);
            var white = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
            TxtCornellLabel.Foreground = white;
            RecolorVectorTree(BtnCornell, white);
        }
        else
        {
            Color surface = dark ? Color.FromArgb(245, 35, 36, 39) : Color.FromArgb(245, 255, 255, 255);
            Color border = dark ? Color.FromArgb(255, 54, 56, 60) : Color.FromArgb(255, 224, 224, 224);
            Color text = dark ? Color.FromArgb(255, 236, 236, 236) : Color.FromArgb(255, 31, 31, 31);
            BtnCornell.Background = new SolidColorBrush(surface);
            BtnCornell.BorderBrush = new SolidColorBrush(border);
            var textBrush = new SolidColorBrush(text);
            TxtCornellLabel.Foreground = textBrush;
            RecolorVectorTree(BtnCornell, textBrush);
        }
    }

    private static void RecolorVectorTree(DependencyObject root, Brush brush)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Shape shape)
            {
                if (shape.Tag as string == "fill")
                    shape.Fill = brush;
                else if (shape.Stroke != null)
                    shape.Stroke = brush;
            }
            else
            {
                RecolorVectorTree(child, brush);
            }
        }
    }

    // =========================================================================
    // Keyboard Shortcuts (forwarded from MainWindow)
    // =========================================================================

    public bool HandleKeyDown(KeyRoutedEventArgs e)
    {
        // Note card handles Escape & Ctrl+V when open
        if (_noteCardOverlay.IsOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                _noteCardOverlay.HandleEscapeKey();
                return true;
            }
            bool ctrlDown = IsControlDown();
            if (ctrlDown && e.Key == VirtualKey.V && !IsTextInputFocused())
            {
                _ = _noteCardOverlay.HandlePasteAsync();
                return true;
            }
            return false;
        }

        // Inline TextEditor handles its own typing; Escape commits
        if (_textOverlay.IsOpen)
        {
            if (e.Key == VirtualKey.Escape)
            {
                _textOverlay.CommitAndClose();
                return true;
            }
            return false;
        }

        // Do not steal typing from TextBox / RichEditBox (e.g., page title or popup hex/label inputs)
        if (IsTextInputFocused())
        {
            if (e.Key == VirtualKey.Escape && _openAnchoredPopup != null)
            {
                CloseAnchoredPopup();
                return true;
            }
            return false;
        }

        if (e.Key == VirtualKey.Shift) _renderer.ShiftPressed = true;
        if (e.Key == VirtualKey.Control) _renderer.CtrlPressed = true;

        bool ctrl = IsControlDown();
        bool shift = IsShiftDown();

        if (ctrl)
        {
            switch (e.Key)
            {
                case VirtualKey.Z:
                    if (shift) _renderer.Redo();
                    else _renderer.Undo();
                    return true;
                case VirtualKey.Y:
                    _renderer.Redo();
                    return true;
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    _renderer.ResetZoom();
                    return true;
                case VirtualKey.Add:
                case (VirtualKey)187: // OEM_PLUS
                    _renderer.ZoomBy(1.25f);
                    return true;
                case VirtualKey.Subtract:
                case (VirtualKey)189: // OEM_MINUS
                    _renderer.ZoomBy(0.8f);
                    return true;
                case VirtualKey.V:
                    _ = PasteFromClipboardAsync(atWorld: null);
                    return true;
            }
        }

        switch (e.Key)
        {
            case VirtualKey.Space:
                _renderer.SpacePressed = true;
                return true;
            case VirtualKey.Delete:
            case VirtualKey.Back:
                if (_renderer.Doc.Selection != null)
                {
                    _renderer.DeleteSelection();
                    return true;
                }
                return false;
            case VirtualKey.Escape:
                if (_openAnchoredPopup != null) { CloseAnchoredPopup(); return true; }
                if (TapeBubbleHost.Visibility == Visibility.Visible) { HideTapeBubble(); return true; }
                if (PasteMenuBorder.Visibility == Visibility.Visible) { HidePasteMenu(); return true; }
                if (_renderer.HasActiveAction) { _renderer.CancelActiveAction(); return true; }
                if (_renderer.Doc.Selection != null) { _renderer.ClearSelection(); return true; }
                return false;
            case VirtualKey.P: SelectTool(ToolKind.Pen); return true;
            case VirtualKey.M: SelectTool(ToolKind.Highlighter); return true;
            case VirtualKey.X: SelectTool(ToolKind.Text); return true;
            case VirtualKey.F: SelectTool(ToolKind.Shape); return true;
            case VirtualKey.L: SelectTool(ToolKind.Lasso); return true;
            case VirtualKey.T: SelectTool(ToolKind.Tape); return true;
            case VirtualKey.E: SelectTool(ToolKind.Eraser); return true;
            case VirtualKey.H: SelectTool(ToolKind.Hand); return true;
            case VirtualKey.G: ToggleSnapToGrid(); return true;
        }

        return false;
    }

    public void HandleKeyUp(KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Space) _renderer.SpacePressed = false;
        if (e.Key == VirtualKey.Shift) _renderer.ShiftPressed = false;
        if (e.Key == VirtualKey.Control) _renderer.CtrlPressed = false;
    }

    private bool IsTextInputFocused()
    {
        object? focused = FocusManager.GetFocusedElement(XamlRoot);
        return focused is TextBox or RichEditBox or PasswordBox;
    }

    private static bool IsControlDown()
        => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);

    private static bool IsShiftDown()
        => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(CoreVirtualKeyStates.Down);

    // =========================================================================
    // Performance HUD (0% idle when hidden) & Helpers
    // =========================================================================

    private void UpdatePerfHudVisibility()
    {
        bool show = _renderer.Doc.ShowPerfHud;
        PerfHudBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show) StartPerfHudTimer();
        else StopPerfHudTimer();
    }

    private void StartPerfHudTimer()
    {
        if (_perfHudTimer == null)
        {
            _perfHudTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _perfHudTimer.Tick += (_, _) => UpdatePerfHudDisplay();
        }
        if (!_perfHudTimer.IsEnabled)
        {
            UpdatePerfHudDisplay();
            _perfHudTimer.Start();
        }
    }

    private void StopPerfHudTimer()
    {
        if (_perfHudTimer != null && _perfHudTimer.IsEnabled)
            _perfHudTimer.Stop();
    }

    private void UpdatePerfHudDisplay()
    {
        if (!_renderer.Doc.ShowPerfHud) return;
        PerfSnapshot snap = _renderer.Perf.GetSnapshot(
            _renderer.Doc,
            _renderer.CachedTileCount,
            _renderer.CachedImageCount,
            _renderer.DpiScale);

        HudFps.Text = snap.IsIdle
            ? "Status: Ruhe (0 Hz · 0 % GPU)"
            : $"FPS: {snap.ActiveFps:F0} Hz · Aktiv";
        HudFrame.Text = $"Frame: {snap.AvgFrameMs:F2} ms · P95: {snap.P95FrameMs:F2} ms";
        HudLatency.Text = snap.AvgPenLatencyMs > 0.01
            ? $"Stift-Latenz: {snap.AvgPenLatencyMs:F2} ms (E2P)"
            : "Stift-Latenz: -- ms";
        HudRam.Text = $"RAM: {snap.WorkingSetMb:F0} MB (Heap: {snap.ManagedHeapMb:F0} MB)";
        HudScene.Text = $"Elemente: {_renderer.Doc.Items.Count} ({snap.StrokeCount} Striche) · Punkte: {snap.PointCount} · Kacheln: {snap.GpuTileCount}";
        string mode = _renderer.Doc.RenderMode == RenderMode.TileCache ? "Kachel-Cache" : "Direkt-Vektor";
        HudMode.Text = $"Modus: {mode} · {snap.DpiScale * 100f:F0} % DPI";
    }

    private void EditorView_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        _renderer.TopSafeInsetDip = GetTopSafeInset();
        UpdateSelectionOverlays();
        UpdateCornellButton();
        if (_openAnchoredPopup != null && _anchoredPopupOwner != null)
            PositionAnchoredPopup(_openAnchoredPopup, _anchoredPopupOwner);
        if (TapeBubbleHost.Visibility == Visibility.Visible)
            PositionActiveTapeBubble();
    }

    private float GetTopSafeInset()
    {
        float barBottom = ToolbarBorder.ActualHeight > 1 ? (float)(ToolbarBorder.ActualHeight + 16.0) : 66f;
        if (_shapeBarShown)
            barBottom += ShapeSubBar.ActualHeight > 1 ? (float)(ShapeSubBar.ActualHeight + 10.0) : 54f;
        return barBottom;
    }

    private Rect WorldRectToScreen(WorldRect wr)
    {
        Vector2 tl = _renderer.Doc.View.WorldToScreen(wr.Left, wr.Top);
        Vector2 br = _renderer.Doc.View.WorldToScreen(wr.Right, wr.Bottom);
        return new Rect(tl.X, tl.Y, Math.Max(1.0, br.X - tl.X), Math.Max(1.0, br.Y - tl.Y));
    }

    private void NotifySettingsChanged() => SettingsChanged?.Invoke();

    private void ShowToast(string message)
    {
        TxtToast.Text = message;
        if (!_toastShown)
        {
            _toastShown = true;
            AnimationHelper.FadeIn(ToastBorder, slideY: 8f, durationMs: 175);
        }
        else
        {
            ToastBorder.Visibility = Visibility.Visible;
        }

        if (_toastTimer == null)
        {
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2200) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                _toastShown = false;
                AnimationHelper.FadeOut(ToastBorder, slideY: 6f, durationMs: 140);
            };
        }
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    private static string SanitizeExportFileName(string name)
    {
        string clean = string.IsNullOrWhiteSpace(name) ? "Notiz" : name.Trim();
        foreach (char bad in System.IO.Path.GetInvalidFileNameChars())
            clean = clean.Replace(bad, '_');
        return string.IsNullOrWhiteSpace(clean) ? "Notiz" : clean;
    }
}
