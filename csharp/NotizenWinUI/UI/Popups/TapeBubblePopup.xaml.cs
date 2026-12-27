using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// 1:1 NoteApp v1.6.4 floating bubble popup at a tapped Washi-Tape (<c>#tapeMenu</c>):
/// animated cover/uncover toggle switch, trash delete button with danger hover, tape color swatches,
/// and 7 tilted pattern buttons (motif patterns automatically carry their signature color).
/// </summary>
public sealed partial class TapeBubblePopup : UserControl
{
    private bool _darkMode;
    private bool _deleteHovered;
    private string _colorKey = "#8ec5ef";
    private TapePattern _pattern = TapePattern.Streifen;
    private bool _isCovered = true;

    private readonly List<(Button Button, Border Ring, Border Inner, string ColorHex)> _colorButtons = new();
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
        bool sameTape = string.Equals(TapeId, tape.Id, StringComparison.Ordinal);
        bool coverChanged = sameTape && _isCovered != tape.IsTapeCovered;

        TapeId = tape.Id;
        _colorKey = tape.ColorKey;
        _pattern = tape.TapePattern ?? TapePattern.Uni;
        _isCovered = tape.IsTapeCovered;
        _darkMode = darkMode;

        ApplyTheme(darkMode);
        SyncState(animateSwitch: coverChanged);
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        TxtCover.Foreground = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        SepBorder.Background = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        DividerBorder.Background = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        DeleteIconPath.Stroke = PopupThemeHelper.Brush(_deleteHovered
            ? PopupThemeHelper.DangerColor(darkMode)
            : PopupThemeHelper.MutedColor(darkMode));

        SyncState(animateSwitch: false);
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
            PopupThemeHelper.AttachHoverScale(btn, 1.12f);
            btn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(TapeId)) return;
                PopupThemeHelper.AnimatePopBounce(btn, 0.76f);
                _colorKey = hex;
                SyncState(animateSwitch: false);
                ColorChanged?.Invoke(TapeId, hex);
            };

            ColorsPanel.Children.Add(btn);
            _colorButtons.Add((btn, ring, inner, hex));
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
            PopupThemeHelper.AttachHoverLift(btn, cv, -1.5f);
            btn.Click += (_, _) =>
            {
                if (string.IsNullOrEmpty(TapeId)) return;
                _pattern = desc.Pattern;
                if (desc.DefaultColorHex != null)
                    _colorKey = desc.DefaultColorHex;
                SyncState(animateSwitch: false);
                PatternChanged?.Invoke(TapeId, desc.Pattern, desc.DefaultColorHex);
            };

            PatternsPanel.Children.Add(btn);
            _patternCanvases.Add((pat, cv, tilt));
        }
    }

    private void SyncState(bool animateSwitch)
    {
        SwitchTrack.Background = PopupThemeHelper.Brush(_isCovered
            ? PopupThemeHelper.AccentColor(_darkMode)
            : PopupThemeHelper.BorderColor(_darkMode));
        PopupThemeHelper.AnimateSlideX(SwitchThumb, _isCovered ? 16f : 0f, animate: animateSwitch);
        ToolTipService.SetToolTip(BtnCover, _isCovered ? "Dieses Tape aufdecken" : "Dieses Tape wieder abdecken");

        var accentBrush = PopupThemeHelper.Brush(PopupThemeHelper.AccentColor(_darkMode));
        var transparentBrush = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0));
        var subtleBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(_darkMode));

        for (int i = 0; i < _colorButtons.Count; i++)
        {
            bool active = string.Equals(_colorButtons[i].ColorHex, _colorKey, StringComparison.OrdinalIgnoreCase);
            _colorButtons[i].Ring.BorderBrush = active ? accentBrush : transparentBrush;
            _colorButtons[i].Inner.BorderBrush = subtleBrush;
        }

        HeaderSwatchCanvas.Invalidate();
        for (int i = 0; i < _patternCanvases.Count; i++)
            _patternCanvases[i].Canvas.Invalidate();
    }

    private void HeaderSwatchCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        Color col = AppPalette.ResolveColor(_colorKey, _darkMode);
        DrawSwatchWithTilt(sender, args, _pattern, col, selected: false, tilt: -4f);
    }

    private void DrawPatternSwatch(CanvasControl sender, CanvasDrawEventArgs args, TapePattern pat, float tilt)
    {
        bool selected = _pattern == pat;
        string colKey = pat.DefaultMotifColorHex() ?? _colorKey;
        Color col = AppPalette.ResolveColor(colKey, _darkMode);
        DrawSwatchWithTilt(sender, args, pat, col, selected, tilt);
    }

    private void DrawSwatchWithTilt(
        CanvasControl sender,
        CanvasDrawEventArgs args,
        TapePattern pat,
        Color col,
        bool selected,
        float tilt)
    {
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
            CustomTapeSwatchRenderer(args.DrawingSession, sender, pat, col, w, h, selected, _darkMode);
            args.DrawingSession.Transform = saved;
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
        SyncState(animateSwitch: true);
        CoverToggled?.Invoke(TapeId, _isCovered);
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(TapeId)) return;
        DeleteRequested?.Invoke(TapeId);
    }

    private void BtnDelete_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch) return;
        _deleteHovered = true;
        DeleteIconPath.Stroke = PopupThemeHelper.Brush(PopupThemeHelper.DangerColor(_darkMode));
    }

    private void BtnDelete_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        _deleteHovered = false;
        DeleteIconPath.Stroke = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(_darkMode));
    }
}
