using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NotizenWinUI.Models;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// Event payload emitted by <see cref="GraphSettingsPopup"/> whenever tick spacing or axis labels change.
/// </summary>
public sealed record GraphSettingsChange(
    ShapeKind GraphKind,
    bool IsEditMode,
    string? EditingGroupId,
    float TickStep,
    string LabelX,
    string LabelY,
    string LabelZ);

/// <summary>
/// 1:1 NoteApp v1.6.4 coordinate system settings popup (<c>#graphMenu</c>):
/// tick spacing chips (½, 1, 2, 3, 4, 5), axis labels (x/y/z, max 16 chars), quick 2D pairs,
/// and live Win2D preview — supports both defaults for new graphs and live editing of a selected graph.
/// </summary>
public sealed partial class GraphSettingsPopup : UserControl
{
    private bool _suppressEvents = true;
    private bool _darkMode;
    private ShapeKind _graphKind = ShapeKind.Axes2;
    private float _tickStep = 1f;
    private string _lx = "x";
    private string _ly = "y";
    private string _lz = "z";
    private string _previewColorKey = "ink";
    private float _previewWidth = 3.5f;
    private float _previewOpacity = 1.0f;

    private readonly List<(Button Button, float Step)> _stepButtons = new();
    private readonly List<(Button Button, string X, string Y)> _pairButtons = new();

    public bool IsEditingExistingGraph { get; private set; }
    public string? EditingGroupId { get; private set; }

    public event Action<GraphSettingsChange>? SettingsChanged;

    public GraphSettingsPopup()
    {
        _suppressEvents = true;
        InitializeComponent();
        BuildStepButtons();
        BuildPairButtons();
        ApplyTheme(false);
        _suppressEvents = false;
    }

    public void ConfigureForNewGraph(ShapeKind graphKind, AppSettings settings, bool darkMode)
    {
        _suppressEvents = true;
        IsEditingExistingGraph = false;
        EditingGroupId = null;
        _graphKind = graphKind.IsGraph() ? graphKind : ShapeKind.Axes2;
        _darkMode = darkMode;

        bool is3D = _graphKind == ShapeKind.Axes3;
        _tickStep = settings.Graph.Step;
        _lx = is3D ? settings.Graph.LabelX3D : settings.Graph.LabelX;
        _ly = is3D ? settings.Graph.LabelY3D : settings.Graph.LabelY;
        _lz = settings.Graph.LabelZ3D;

        _previewColorKey = settings.PenColor;
        _previewWidth = settings.PenWidth;
        _previewOpacity = settings.PenOpacity;

        ApplyTheme(darkMode);
        SyncControlsFromState();
        _suppressEvents = false;
    }

    public void ConfigureForExistingGraph(
        string groupId,
        GraphMeta graphMeta,
        string strokeColorKey,
        float strokeWidth,
        float opacity,
        bool darkMode)
    {
        _suppressEvents = true;
        IsEditingExistingGraph = true;
        EditingGroupId = groupId;
        _graphKind = graphMeta.Kind.IsGraph() ? graphMeta.Kind : ShapeKind.Axes2;
        _darkMode = darkMode;

        _tickStep = graphMeta.TickStep > 0f ? graphMeta.TickStep : 1f;
        _lx = graphMeta.LabelX ?? string.Empty;
        _ly = graphMeta.LabelY ?? string.Empty;
        _lz = graphMeta.LabelZ ?? string.Empty;

        float scaleFactor = graphMeta.ScaleFactor > 0f ? graphMeta.ScaleFactor : 1f;
        _previewColorKey = strokeColorKey;
        _previewWidth = strokeWidth / scaleFactor;
        _previewOpacity = opacity;

        ApplyTheme(darkMode);
        SyncControlsFromState();
        _suppressEvents = false;
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        var primary = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        var muted = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));
        var fieldBg = PopupThemeHelper.Brush(PopupThemeHelper.FieldBgColor(darkMode));
        var border = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        var paper = PopupThemeHelper.Brush(PopupThemeHelper.PaperColor(darkMode));

        TxtTitle.Foreground = primary;
        TxtStepVal.Foreground = primary;
        TxtStepLabel.Foreground = muted;
        TxtAxisHeader.Foreground = muted;
        LblX.Foreground = muted;
        LblY.Foreground = muted;
        LblZ.Foreground = muted;
        TxtHint.Foreground = muted;

        foreach (TextBox tb in new[] { TxtLx, TxtLy, TxtLz })
        {
            tb.Foreground = primary;
            tb.Background = fieldBg;
            tb.BorderBrush = border;
        }

        PreviewBorder.Background = paper;
        PreviewBorder.BorderBrush = border;

        UpdateChipHighlights();
        GraphPreviewCanvas.Invalidate();
    }

    private void BuildStepButtons()
    {
        StepsGrid.ColumnDefinitions.Clear();
        StepsGrid.Children.Clear();
        _stepButtons.Clear();

        for (int i = 0; i < AppPalette.GraphSteps.Length; i++)
        {
            float step = AppPalette.GraphSteps[i];
            StepsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var btn = new Button
            {
                Content = MathF.Abs(step - 0.5f) < 0.01f ? "½" : step.ToString("0"),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                FontSize = 13
            };
            ToolTipService.SetToolTip(btn, AppPalette.FormatGraphStepGerman(step) + " zwischen den Teilstrichen");
            btn.Click += (_, _) =>
            {
                _tickStep = step;
                TxtStepVal.Text = AppPalette.FormatGraphStepGerman(_tickStep);
                UpdateChipHighlights();
                EmitChange();
            };

            Grid.SetColumn(btn, i);
            StepsGrid.Children.Add(btn);
            _stepButtons.Add((btn, step));
        }
    }

    private void BuildPairButtons()
    {
        PairsGrid.ColumnDefinitions.Clear();
        PairsGrid.Children.Clear();
        _pairButtons.Clear();

        for (int i = 0; i < AppPalette.GraphDefaultPairs.Length; i++)
        {
            var (x, y) = AppPalette.GraphDefaultPairs[i];
            PairsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var btn = new Button
            {
                Content = $"{x} · {y}",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                FontSize = 12.5
            };
            ToolTipService.SetToolTip(btn, $"Achsen {x} und {y}");
            btn.Click += (_, _) =>
            {
                _lx = x;
                _ly = y;
                _suppressEvents = true;
                TxtLx.Text = _lx;
                TxtLy.Text = _ly;
                _suppressEvents = false;
                UpdateChipHighlights();
                EmitChange();
            };

            Grid.SetColumn(btn, i);
            PairsGrid.Children.Add(btn);
            _pairButtons.Add((btn, x, y));
        }
    }

    private void SyncControlsFromState()
    {
        bool is3D = _graphKind == ShapeKind.Axes3;
        TxtTitle.Text = _graphKind switch
        {
            ShapeKind.Axes2P => "Koordinatensystem, nur positiv",
            ShapeKind.Axes3 => "Koordinatensystem 3D",
            _ => "Koordinatensystem"
        };

        TxtStepVal.Text = AppPalette.FormatGraphStepGerman(_tickStep);
        TxtLx.Text = _lx;
        TxtLy.Text = _ly;
        TxtLz.Text = _lz;

        RowLz.Visibility = is3D ? Visibility.Visible : Visibility.Collapsed;
        PairsGrid.Visibility = is3D ? Visibility.Collapsed : Visibility.Visible;

        TxtHint.Text = IsEditingExistingGraph
            ? "Ändert den ausgewählten Graphen."
            : "Gilt für neue Koordinatensysteme. Einen gezeichneten ändern: mit dem Lasso antippen, dann „Graph ändern“.";

        UpdateChipHighlights();
        GraphPreviewCanvas.Invalidate();
    }

    private void UpdateChipHighlights()
    {
        for (int i = 0; i < _stepButtons.Count; i++)
        {
            bool active = MathF.Abs(_stepButtons[i].Step - _tickStep) < 0.01f;
            PopupThemeHelper.StyleChipButton(_stepButtons[i].Button, active, _darkMode);
        }

        UpdatePairHighlights();
    }

    private void UpdatePairHighlights()
    {
        for (int i = 0; i < _pairButtons.Count; i++)
        {
            bool active = string.Equals(_pairButtons[i].X, _lx, StringComparison.Ordinal)
                       && string.Equals(_pairButtons[i].Y, _ly, StringComparison.Ordinal);
            PopupThemeHelper.StyleChipButton(_pairButtons[i].Button, active, _darkMode);
        }
    }

    private void TxtLabel_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _lx = TrimLabel(TxtLx.Text);
        _ly = TrimLabel(TxtLy.Text);
        _lz = TrimLabel(TxtLz.Text);
        UpdatePairHighlights();
        EmitChange();
    }

    private static string TrimLabel(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Length > AppPalette.GraphLabelMaxLength ? text[..AppPalette.GraphLabelMaxLength] : text;
    }

    private void EmitChange()
    {
        GraphPreviewCanvas.Invalidate();
        SettingsChanged?.Invoke(new GraphSettingsChange(
            _graphKind,
            IsEditingExistingGraph,
            EditingGroupId,
            _tickStep,
            _lx,
            _ly,
            _lz));
    }

    private void GraphPreviewCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        PopupPreviewRenderer.DrawGraphPreview(
            args.DrawingSession,
            sender,
            _graphKind,
            _tickStep,
            _lx,
            _ly,
            _lz,
            AppPalette.ResolveColor(_previewColorKey, _darkMode),
            _previewWidth,
            _previewOpacity,
            (float)sender.ActualWidth,
            (float)sender.ActualHeight,
            _darkMode);
    }
}
