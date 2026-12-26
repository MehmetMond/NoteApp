using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// 1:1 NoteApp v1.6.4 floating bubble popup at a tapped Washi-Tape (<c>#tapeMenu</c>):
/// cover/uncover toggle switch, trash delete button, tape color swatches, and 7 pattern buttons
/// (motif patterns automatically include their signature color).
/// </summary>
public sealed partial class TapeBubblePopup : UserControl
{
    private bool _darkMode;
    private string _colorKey = "#8ec5ef";
    private TapePattern _pattern = TapePattern.Streifen;
    private bool _isCovered = true;

    private readonly List<(Button Button, string ColorHex)> _colorButtons = new();
    private readonly List<(TapePattern Pattern, CanvasControl Canvas, float Tilt)> _patternCanvases = new();

    public string? TapeId { get; private set; }

    public event Action<string, bool>? CoverToggled;
    public event Action<string, string>? ColorChanged;
    public event Action<string, TapePattern, string?>? PatternChanged;
    public event Action<string>? DeleteRequested;

    /// <summary>Optional external swatch drawer hook (falls back to <see cref="PopupPreviewRenderer.DrawTapeSwatch"/>).</summary>
    public Action<CanvasDrawingSession, ICanvasResourceCreator, TapePattern, Color, float, float, bool, bool>? CustomTapeSwatchRenderer { get; set; }

    public TapeBubblePopup()
    {
        InitializeComponent();
        BuildColorButtons();
        BuildPatternButtons();
        ApplyTheme(false);
    }

    public void BindTape(StrokeItem tape, bool darkMode)
    {
        TapeId = tape.Id;
        _colorKey = tape.ColorKey;
        _pattern = tape.TapePattern ?? TapePattern.Uni;
        _isCovered = tape.IsTapeCovered;
        _darkMode = darkMode;

        ApplyTheme(darkMode);
        SyncState();
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        TxtCover.Foreground = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        SepBorder.Background = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        DividerBorder.Background = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        DeleteIconPath.Stroke = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));

        SyncState();
    }

    private void BuildColorButtons()
    {
        ColorsPanel.Children.Clear();
        _colorButtons.Clear();

        for (int i = 0; i < AppPalette.TapePalette.Length; i++)
        {
            string hex = AppPalette.TapePalette[i];
            var inner = new Border
            {
                Width = 22,
                Height = 22,
                CornerRadius = new CornerRadius(11),
                Background = PopupThemeHelper.Brush(AppPalette.ParseHex(hex)),
                BorderThickness = new Thickness(1),
                BorderBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(_darkMode))
            };

            var ring = new Border
            {
                Width = 28,
                Height = 28,
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(1),
                BorderThickness = new Thickness(2),
                BorderBrush = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                Child = inner
            };

            var btn = new Button
            {
                Width = 28,
                Height = 28,
                MinWidth = 28,
                MinHeight = 28,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(14),
                Background = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = ring
            };
            ToolTipService.SetToolTip(btn, "Dieses Tape in dieser Farbe");
            btn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(TapeId)) return;
                _colorKey = hex;
                SyncState();
                ColorChanged?.Invoke(TapeId, hex);
            };

            ColorsPanel.Children.Add(btn);
            _colorButtons.Add((btn, hex));
        }
    }

    private void BuildPatternButtons()
    {
        PatternsPanel.Children.Clear();
        _patternCanvases.Clear();

        for (int i = 0; i < AppPalette.TapePatterns.Count; i++)
        {
            TapePatternDescriptor desc = AppPalette.TapePatterns[i];
            var cv = new CanvasControl
            {
                Width = 36,
                Height = 26,
                IsHitTestVisible = false
            };

            TapePattern pat = desc.Pattern;
            float tilt = desc.SwatchTiltDegrees;
            cv.Draw += (sender, args) => DrawPatternSwatch(sender, args, pat, tilt);

            var btn = new Button
            {
                Width = 38,
                Height = 30,
                MinWidth = 0,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Background = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = cv
            };
            ToolTipService.SetToolTip(btn, desc.DisplayName);
            btn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(TapeId)) return;
                _pattern = desc.Pattern;
                if (desc.DefaultColorHex != null)
                    _colorKey = desc.DefaultColorHex;
                SyncState();
                PatternChanged?.Invoke(TapeId, desc.Pattern, desc.DefaultColorHex);
            };

            PatternsPanel.Children.Add(btn);
            _patternCanvases.Add((pat, cv, tilt));
        }
    }

    private void SyncState()
    {
        SwitchTrack.Background = PopupThemeHelper.Brush(_isCovered
            ? PopupThemeHelper.AccentColor(_darkMode)
            : PopupThemeHelper.BorderColor(_darkMode));
        SwitchThumb.HorizontalAlignment = _isCovered ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        ToolTipService.SetToolTip(BtnCover, _isCovered ? "Dieses Tape aufdecken" : "Dieses Tape wieder abdecken");

        Color accent = PopupThemeHelper.AccentColor(_darkMode);
        Color transparent = Color.FromArgb(0, 0, 0, 0);
        Color subtle = PopupThemeHelper.SubtleRingColor(_darkMode);

        for (int i = 0; i < _colorButtons.Count; i++)
        {
            bool active = string.Equals(_colorButtons[i].ColorHex, _colorKey, StringComparison.OrdinalIgnoreCase);
            if (_colorButtons[i].Button.Content is Border ring)
            {
                ring.BorderBrush = PopupThemeHelper.Brush(active ? accent : transparent);
                if (ring.Child is Border inner)
                    inner.BorderBrush = PopupThemeHelper.Brush(subtle);
            }
        }

        HeaderSwatchCanvas.Invalidate();
        for (int i = 0; i < _patternCanvases.Count; i++)
            _patternCanvases[i].Canvas.Invalidate();
    }

    private void HeaderSwatchCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        Color col = AppPalette.ResolveColor(_colorKey, _darkMode);
        PopupPreviewRenderer.DrawTapeSwatch(
            args.DrawingSession,
            sender,
            _pattern,
            col,
            (float)sender.ActualWidth,
            (float)sender.ActualHeight,
            selected: false,
            _darkMode,
            tiltDegrees: -4f);
    }

    private void DrawPatternSwatch(CanvasControl sender, CanvasDrawEventArgs args, TapePattern pat, float tilt)
    {
        bool selected = _pattern == pat;
        string colKey = pat.DefaultMotifColorHex() ?? _colorKey;
        Color col = AppPalette.ResolveColor(colKey, _darkMode);
        float w = (float)sender.ActualWidth;
        float h = (float)sender.ActualHeight;

        if (CustomTapeSwatchRenderer != null)
        {
            CustomTapeSwatchRenderer(args.DrawingSession, sender, pat, col, w, h, selected, _darkMode);
        }
        else
        {
            PopupPreviewRenderer.DrawTapeSwatch(args.DrawingSession, sender, pat, col, w, h, selected, _darkMode, tilt);
        }
    }

    private void BtnCover_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TapeId)) return;
        _isCovered = !_isCovered;
        SyncState();
        CoverToggled?.Invoke(TapeId, _isCovered);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TapeId)) return;
        DeleteRequested?.Invoke(TapeId);
    }
}
