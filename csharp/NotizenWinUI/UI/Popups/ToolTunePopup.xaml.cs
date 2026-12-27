using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// 1:1 NoteApp v1.6.4 context-aware tool settings popup (<c>#sizeMenu</c>) for
/// Pen, Highlighter, and Washi-Tape: logarithmic width slider, opacity slider,
/// 5 1€ smoothing presets + fine slider + live Win2D <c>ℓℓℓℓ</c> smoothing preview,
/// 7 Washi-Tape pattern swatches (incl. motif figures), "Immer gerade", and "Alle aufdecken/abdecken".
/// </summary>
public sealed partial class ToolTunePopup : UserControl
{
    private bool _suppressEvents = true;
    private bool _darkMode;
    private ToolKind _tool = ToolKind.Pen;
    private float _viewportZoom = 1.0f;

    private float _width = 3.5f;
    private float _opacity = 1.0f;
    private float[] _smoothPresets = [.. AppPalette.SmoothPresets];
    private int _smoothIndex = AppPalette.DefaultSmoothIndex;
    private string _colorKey = "ink";
    private TapePattern _tapePattern = TapePattern.Streifen;
    private bool _straight;

    private readonly List<Button> _smoothButtons = new();
    private readonly List<(TapePattern Pattern, CanvasControl Canvas, float Tilt)> _tapeSwatchCanvases = new();

    public event Action<ToolKind, float>? WidthChanged;
    public event Action<ToolKind, float>? OpacityChanged;
    public event Action<int, float>? SmoothPresetSelected;
    public event Action<int, float>? SmoothValueChanged;
    public event Action<TapePattern, string?>? TapePatternChanged;
    public event Action<ToolKind, bool>? StraightToggled;
    public event Action<bool>? AllTapesCoverRequested;

    /// <summary>
    /// Optional external swatch drawer hook (e.g. delegating to <c>TapeEngine</c>);
    /// when <c>null</c>, uses the built-in 1:1 Direct2D renderer in <see cref="PopupPreviewRenderer"/>.
    /// </summary>
    public Action<CanvasDrawingSession, ICanvasResourceCreator, TapePattern, Color, float, float, bool, bool>? CustomTapeSwatchRenderer { get; set; }

    public ToolTunePopup()
    {
        _suppressEvents = true;
        InitializeComponent();
        BuildSmoothPresetButtons();
        BuildTapePatternButtons();
        ApplyTheme(false);
        _suppressEvents = false;
    }

    public void Configure(ToolKind tool, AppSettings settings, float viewportZoom, bool darkMode)
    {
        _suppressEvents = true;
        _tool = tool is ToolKind.Highlighter or ToolKind.Tape ? tool : ToolKind.Pen;
        _viewportZoom = MathF.Max(viewportZoom, 0.1f);
        _darkMode = darkMode;

        _width = settings.GetWidthFor(_tool);
        _opacity = settings.GetOpacityFor(_tool);
        _smoothPresets = [.. settings.SmoothPresets];
        _smoothIndex = Math.Clamp(settings.SmoothIndex, 0, _smoothPresets.Length - 1);
        _colorKey = settings.GetColorFor(_tool);
        _tapePattern = settings.TapePattern;
        _straight = settings.IsStraightFor(_tool);

        RootBorder.Width = _tool == ToolKind.Tape ? 356 : 280;

        bool isTape = _tool == ToolKind.Tape;
        bool isPen = _tool == ToolKind.Pen;
        OpacityPanel.Visibility = isTape ? Visibility.Collapsed : Visibility.Visible;
        SmoothPanel.Visibility = isTape ? Visibility.Collapsed : Visibility.Visible;
        TapePatternPanel.Visibility = isTape ? Visibility.Visible : Visibility.Collapsed;
        TapeAllPanel.Visibility = isTape ? Visibility.Visible : Visibility.Collapsed;
        StraightPanel.Visibility = isPen ? Visibility.Collapsed : Visibility.Visible;

        SldSize.Value = AppPalette.WidthValueToSlider(_tool, _width);
        if (!isTape)
            SldOpacity.Value = MathF.Round(_opacity * 100f);
        SldSmooth.Value = MathF.Round(CurrentSmoothing * 100f);

        ApplyTheme(darkMode);
        UpdateLabelsAndButtons();
        RefreshPreview();
        _suppressEvents = false;
    }

    public void RefreshPreview()
    {
        PreviewCanvas.Invalidate();
        for (int i = 0; i < _tapeSwatchCanvases.Count; i++)
            _tapeSwatchCanvases[i].Canvas.Invalidate();
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        var muted = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));
        var primary = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        var paper = PopupThemeHelper.Brush(PopupThemeHelper.PaperColor(darkMode));
        var border = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));

        TxtToolLabel.Foreground = muted;
        TxtOpacityLabel.Foreground = muted;
        TxtTapePatLabel.Foreground = muted;
        TxtSmoothLabel.Foreground = muted;
        TxtHint.Foreground = muted;

        TxtSizeVal.Foreground = primary;
        TxtOpacityVal.Foreground = primary;
        TxtTapePatName.Foreground = primary;
        TxtSmoothVal.Foreground = primary;

        PreviewBorder.Background = paper;
        PreviewBorder.BorderBrush = border;
        TapePatternHost.Background = paper;
        TapePatternHost.BorderBrush = border;

        PopupThemeHelper.StyleChipButton(BtnTapeShowAll, false, darkMode);
        PopupThemeHelper.StyleChipButton(BtnTapeHideAll, false, darkMode);

        UpdateLabelsAndButtons();
        RefreshPreview();
    }

    private float CurrentSmoothing => _smoothPresets[Math.Clamp(_smoothIndex, 0, _smoothPresets.Length - 1)];

    private void BuildSmoothPresetButtons()
    {
        SmoothPresetsGrid.ColumnDefinitions.Clear();
        SmoothPresetsGrid.Children.Clear();
        _smoothButtons.Clear();

        for (int i = 0; i < AppPalette.SmoothPresets.Length; i++)
        {
            int idx = i;
            SmoothPresetsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 34,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                FontSize = 12.5
            };
            btn.Click += (_, _) => OnSmoothPresetClicked(idx);
            Grid.SetColumn(btn, i);
            SmoothPresetsGrid.Children.Add(btn);
            _smoothButtons.Add(btn);
        }
    }

    private void BuildTapePatternButtons()
    {
        TapePatternsGrid.ColumnDefinitions.Clear();
        TapePatternsGrid.Children.Clear();
        _tapeSwatchCanvases.Clear();

        for (int i = 0; i < AppPalette.TapePatterns.Count; i++)
        {
            TapePatternDescriptor desc = AppPalette.TapePatterns[i];
            TapePatternsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var swatchCanvas = new CanvasControl
            {
                Width = 44,
                Height = 34,
                IsHitTestVisible = false
            };

            TapePattern pat = desc.Pattern;
            float tilt = desc.SwatchTiltDegrees;
            swatchCanvas.Draw += (sender, args) => DrawSingleTapePatternSwatch(sender, args, pat, tilt);

            var btn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 40,
                MinWidth = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                Background = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = swatchCanvas
            };

            ToolTipService.SetToolTip(btn, desc.DisplayName);
            PopupThemeHelper.AttachHoverLift(btn, swatchCanvas, -1.5f);
            btn.Click += (_, _) => OnTapePatternClicked(desc);

            Grid.SetColumn(btn, i);
            TapePatternsGrid.Children.Add(btn);
            _tapeSwatchCanvases.Add((pat, swatchCanvas, tilt));
        }
    }

    private void DrawSingleTapePatternSwatch(CanvasControl sender, CanvasDrawEventArgs args, TapePattern pat, float tilt)
    {
        bool selected = _tapePattern == pat;
        string colKey = pat.DefaultMotifColorHex() ?? _colorKey;
        Color baseColor = AppPalette.ResolveColor(colKey, _darkMode);
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;

        if (CustomTapeSwatchRenderer != null)
        {
            args.DrawingSession.Clear(Color.FromArgb(0, 0, 0, 0));
            Matrix3x2 saved = args.DrawingSession.Transform;
            if (MathF.Abs(tilt) > 0.01f)
            {
                args.DrawingSession.Transform = Matrix3x2.CreateRotation(
                    tilt * MathF.PI / 180f,
                    new Vector2(w * 0.5f, h * 0.5f)) * saved;
            }
            CustomTapeSwatchRenderer(args.DrawingSession, sender, pat, baseColor, w, h, selected, _darkMode);
            args.DrawingSession.Transform = saved;
        }
        else
        {
            PopupPreviewRenderer.DrawTapeSwatch(args.DrawingSession, sender, pat, baseColor, w, h, selected, _darkMode, tilt);
        }
    }

    private void UpdateLabelsAndButtons()
    {
        TxtToolLabel.Text = _tool switch
        {
            ToolKind.Highlighter => "Textmarker",
            ToolKind.Tape => "Tape",
            _ => "Stift"
        };

        TxtSizeVal.Text = AppPalette.FormatWidthGerman(_width);
        TxtOpacityVal.Text = $"{MathF.Round(_opacity * 100f):0} %";
        TxtSmoothVal.Text = AppPalette.FormatSmoothGerman(CurrentSmoothing);
        TxtTapePatName.Text = _tapePattern.DisplayName();

        for (int i = 0; i < _smoothButtons.Count && i < _smoothPresets.Length; i++)
        {
            string label = AppPalette.FormatSmoothGerman(_smoothPresets[i]);
            _smoothButtons[i].Content = label;
            ToolTipService.SetToolTip(_smoothButtons[i], "Glättung " + label);
            PopupThemeHelper.StyleChipButton(_smoothButtons[i], i == _smoothIndex, _darkMode);
        }

        PopupThemeHelper.StyleChipButton(BtnStraight, _straight, _darkMode);

        string hint = _tool switch
        {
            ToolKind.Tape => "Ein Tape antippen (auch mit dem Finger) deckt es auf oder wieder ab; die kleine Blase daran schaltet genau dieses Tape um oder entfernt es. Was auf dem Tape geschrieben steht, verschwindet beim Aufdecken mit. Am Ende kurz halten macht es gerade.",
            ToolKind.Highlighter => "Der Textmarker liegt unter der Schrift. Am Ende kurz halten macht die Linie gerade.",
            _ => string.Empty
        };

        TxtHint.Text = hint;
        TxtHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SldSize_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        _width = AppPalette.WidthSliderToValue(_tool, (int)MathF.Round((float)e.NewValue));
        TxtSizeVal.Text = AppPalette.FormatWidthGerman(_width);
        PreviewCanvas.Invalidate();
        WidthChanged?.Invoke(_tool, _width);
    }

    private void SldOpacity_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents || _tool == ToolKind.Tape) return;
        _opacity = Math.Clamp(MathF.Round((float)e.NewValue) / 100f, AppPalette.MinOpacity, 1f);
        TxtOpacityVal.Text = $"{MathF.Round(_opacity * 100f):0} %";
        PreviewCanvas.Invalidate();
        OpacityChanged?.Invoke(_tool, _opacity);
    }

    private void OnSmoothPresetClicked(int idx)
    {
        if (idx < 0 || idx >= _smoothPresets.Length) return;
        _smoothIndex = idx;
        _suppressEvents = true;
        SldSmooth.Value = MathF.Round(CurrentSmoothing * 100f);
        _suppressEvents = false;
        UpdateLabelsAndButtons();
        PreviewCanvas.Invalidate();
        SmoothPresetSelected?.Invoke(_smoothIndex, CurrentSmoothing);
    }

    private void SldSmooth_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_suppressEvents) return;
        float val = Math.Clamp((float)e.NewValue / 100f, 0f, 1f);
        _smoothPresets[_smoothIndex] = val;
        string label = AppPalette.FormatSmoothGerman(val);
        TxtSmoothVal.Text = label;
        if (_smoothIndex >= 0 && _smoothIndex < _smoothButtons.Count)
        {
            _smoothButtons[_smoothIndex].Content = label;
            ToolTipService.SetToolTip(_smoothButtons[_smoothIndex], "Glättung " + label);
        }
        PreviewCanvas.Invalidate();
        SmoothValueChanged?.Invoke(_smoothIndex, val);
    }

    private void OnTapePatternClicked(TapePatternDescriptor desc)
    {
        _tapePattern = desc.Pattern;
        if (desc.DefaultColorHex != null)
            _colorKey = desc.DefaultColorHex;
        UpdateLabelsAndButtons();
        RefreshPreview();
        TapePatternChanged?.Invoke(desc.Pattern, desc.DefaultColorHex);
    }

    private void BtnStraight_Click(object sender, RoutedEventArgs e)
    {
        _straight = !_straight;
        PopupThemeHelper.StyleChipButton(BtnStraight, _straight, _darkMode);
        PreviewCanvas.Invalidate();
        StraightToggled?.Invoke(_tool, _straight);
    }

    private void BtnTapeShowAll_Click(object sender, RoutedEventArgs e)
        => AllTapesCoverRequested?.Invoke(false);

    private void BtnTapeHideAll_Click(object sender, RoutedEventArgs e)
        => AllTapesCoverRequested?.Invoke(true);

    private void PreviewCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        PopupPreviewRenderer.DrawToolPreview(
            args.DrawingSession,
            sender,
            _tool,
            (float)sender.ActualWidth,
            (float)sender.ActualHeight,
            _width,
            _viewportZoom,
            CurrentSmoothing,
            _opacity,
            AppPalette.ResolveColor(_colorKey, _darkMode),
            _tapePattern,
            _straight,
            _darkMode);
    }
}
