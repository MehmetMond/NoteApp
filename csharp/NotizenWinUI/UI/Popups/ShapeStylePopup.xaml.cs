using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// Incremental restyle patch emitted by <see cref="ShapeStylePopup"/> when the user clicks
/// a color, width, dash, corner, sloppiness, or fill button (<c>restyleSel(o, true)</c> in <c>app.js</c>).
/// </summary>
public sealed class ShapeStylePatch
{
    public string? ColorKey { get; init; }
    public float? Width { get; init; }
    public StrokeDashStyle? DashStyle { get; init; }
    public bool? Rounded { get; init; }
    public ShapeSloppiness? Sloppiness { get; init; }
    public ShapeFillStyle? FillStyle { get; init; }
}

/// <summary>
/// 1:1 NoteApp v1.6.4 floating restyle popup (<c>#shapePop</c>) displayed beside lasso-selected
/// basic geometric shapes: Farbe, Dicke, Kontur, Kanten (when applicable), Sauberkeit, and Füllung (when applicable).
/// </summary>
public sealed partial class ShapeStylePopup : UserControl
{
    private bool _darkMode;
    private string? _commonColorKey;
    private float? _commonWidth;
    private StrokeDashStyle? _commonDash;
    private bool? _commonRounded;
    private ShapeSloppiness? _commonSloppiness;
    private ShapeFillStyle? _commonFill;
    private bool _showRoundedRow = true;
    private bool _showFillRow = true;
    private string _dynamicRowsSig = string.Empty;

    private float[] _penWidthPresets = [.. AppPalette.PenWidths];
    private readonly List<(Button Button, Border Ring, Border Inner, string ColorKey)> _colorButtons = new();
    private readonly List<(Button Button, Border Dot, float Width)> _widthButtons = new();

    public event Action<ShapeStylePatch>? StylePatchRequested;

    public ShapeStylePopup()
    {
        InitializeComponent();
        RebuildDynamicRowsIfNeeded(force: true);
        ApplyTheme(false);
    }

    /// <summary>
    /// Updates the popup from the currently lasso-selected restylable basic shapes.
    /// Extracts shared property values across all selected shapes, hides inapplicable rows cleanly,
    /// and avoids rebuilding color/width buttons unnecessarily so clicks stay flicker-free.
    /// </summary>
    public void BindSelection(IReadOnlyList<StrokeItem> selectedBasicShapes, AppSettings settings, bool darkMode)
    {
        _darkMode = darkMode;
        _penWidthPresets = [.. settings.PenWidthPresets];

        if (selectedBasicShapes.Count == 0)
        {
            _commonColorKey = null;
            _commonWidth = null;
            _commonDash = null;
            _commonRounded = null;
            _commonSloppiness = null;
            _commonFill = null;
            _showRoundedRow = false;
            _showFillRow = false;
        }
        else
        {
            _commonColorKey = ExtractCommon(selectedBasicShapes, s => s.ColorKey, StringComparer.OrdinalIgnoreCase);

            int? commonWidth100 = ExtractCommonStruct(selectedBasicShapes, s => (int)MathF.Round(s.Width * 100f));
            _commonWidth = commonWidth100.HasValue ? commonWidth100.Value / 100f : null;

            _commonDash = ExtractCommonStruct(selectedBasicShapes, s => s.DashStyle);
            _commonSloppiness = ExtractCommonStruct(selectedBasicShapes, s => s.ShapeMeta?.Sloppiness ?? ShapeSloppiness.Exact);

            var closedShapes = new List<StrokeItem>();
            var fillableShapes = new List<StrokeItem>();
            for (int i = 0; i < selectedBasicShapes.Count; i++)
            {
                StrokeItem s = selectedBasicShapes[i];
                if (s.Shape is { } sk)
                {
                    if (sk.IsClosedPolygon()) closedShapes.Add(s);
                    if (sk.SupportsFill()) fillableShapes.Add(s);
                }
            }

            _showRoundedRow = closedShapes.Count > 0;
            _commonRounded = _showRoundedRow
                ? ExtractCommonStruct(closedShapes, s => s.ShapeMeta?.Rounded ?? false)
                : null;

            _showFillRow = fillableShapes.Count > 0;
            _commonFill = _showFillRow
                ? ExtractCommonStruct(fillableShapes, s => s.FillStyle)
                : null;
        }

        RowRounded.Visibility = _showRoundedRow ? Visibility.Visible : Visibility.Collapsed;
        RowFill.Visibility = _showFillRow ? Visibility.Visible : Visibility.Collapsed;

        RebuildDynamicRowsIfNeeded(force: false);
        ApplyTheme(darkMode);
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        var muted = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));
        var pillBg = PopupThemeHelper.Brush(PopupThemeHelper.HoverColor(darkMode));

        LblColor.Foreground = muted;
        LblWidth.Foreground = muted;
        LblDash.Foreground = muted;
        LblRounded.Foreground = muted;
        LblSloppiness.Foreground = muted;
        LblFill.Foreground = muted;

        ColorsPill.Background = pillBg;
        WidthsPill.Background = pillBg;
        DashPill.Background = pillBg;
        RoundedPill.Background = pillBg;
        SlopPill.Background = pillBg;
        FillPill.Background = pillBg;

        UpdateAllSelectionStates();
    }

    private void RebuildDynamicRowsIfNeeded(bool force)
    {
        string? extraCustomColor = !string.IsNullOrEmpty(_commonColorKey) &&
            !AppPalette.Palette.Any(c => string.Equals(c, _commonColorKey, StringComparison.OrdinalIgnoreCase))
            ? _commonColorKey
            : null;

        string sig = $"{extraCustomColor ?? string.Empty}|{string.Join(',', _penWidthPresets)}";
        if (!force && string.Equals(sig, _dynamicRowsSig, StringComparison.Ordinal))
            return;

        _dynamicRowsSig = sig;

        // Color swatches: PALETTE + shared custom color if outside PALETTE
        ColorsPanel.Children.Clear();
        _colorButtons.Clear();

        var colors = new List<string>(AppPalette.Palette);
        if (extraCustomColor != null)
            colors.Add(extraCustomColor);

        for (int i = 0; i < colors.Count; i++)
        {
            string key = colors[i];
            var inner = new Border
            {
                Width = 20,
                Height = 20,
                CornerRadius = new CornerRadius(10),
                Background = PopupThemeHelper.Brush(AppPalette.ResolveColor(key, _darkMode)),
                BorderThickness = new Thickness(1),
                BorderBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(_darkMode))
            };

            var ring = new Border
            {
                Width = 26,
                Height = 26,
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(1),
                BorderThickness = new Thickness(2),
                BorderBrush = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                Child = inner
            };

            var btn = new Button
            {
                Width = 26,
                Height = 26,
                MinWidth = 26,
                MinHeight = 26,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(13),
                Background = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = ring
            };
            ToolTipService.SetToolTip(btn, string.Equals(key, "ink", StringComparison.OrdinalIgnoreCase) ? "Schwarz / Weiß" : key);
            PopupThemeHelper.AttachHoverScale(btn, 1.12f);
            btn.Click += (_, _) =>
            {
                PopupThemeHelper.AnimatePopBounce(btn, 0.76f);
                _commonColorKey = key;
                UpdateAllSelectionStates();
                StylePatchRequested?.Invoke(new ShapeStylePatch { ColorKey = key });
            };

            ColorsPanel.Children.Add(btn);
            _colorButtons.Add((btn, ring, inner, key));
        }

        // Width preset dot buttons
        WidthsPanel.Children.Clear();
        _widthButtons.Clear();

        for (int i = 0; i < _penWidthPresets.Length; i++)
        {
            float w = _penWidthPresets[i];
            float px = MathF.Min(16f, AppPalette.DotPreviewSizeDip(ToolKind.Pen, w));
            var dot = new Border
            {
                Width = px,
                Height = px,
                CornerRadius = new CornerRadius(px * 0.5f),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };

            var btn = new Button
            {
                Width = 32,
                Height = 32,
                MinWidth = 32,
                MinHeight = 32,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(9),
                BorderThickness = new Thickness(0),
                Content = dot
            };
            ToolTipService.SetToolTip(btn, "Dicke " + AppPalette.FormatWidthGerman(w));
            btn.Click += (_, _) =>
            {
                _commonWidth = w;
                UpdateAllSelectionStates();
                StylePatchRequested?.Invoke(new ShapeStylePatch { Width = w });
            };

            WidthsPanel.Children.Add(btn);
            _widthButtons.Add((btn, dot, w));
        }
    }

    private void UpdateAllSelectionStates()
    {
        var accentBrush = PopupThemeHelper.Brush(PopupThemeHelper.AccentColor(_darkMode));
        var textBrush = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(_darkMode));
        var subtleBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(_darkMode));
        var transparentBrush = PopupThemeHelper.Brush(Color.FromArgb(0, 0, 0, 0));

        // Colors
        for (int i = 0; i < _colorButtons.Count; i++)
        {
            string key = _colorButtons[i].ColorKey;
            bool active = _commonColorKey != null && string.Equals(key, _commonColorKey, StringComparison.OrdinalIgnoreCase);
            _colorButtons[i].Ring.BorderBrush = active ? accentBrush : transparentBrush;
            _colorButtons[i].Inner.Background = PopupThemeHelper.Brush(AppPalette.ResolveColor(key, _darkMode));
            _colorButtons[i].Inner.BorderBrush = subtleBrush;
        }

        // Width dots
        for (int i = 0; i < _widthButtons.Count; i++)
        {
            bool active = _commonWidth.HasValue && MathF.Abs(_widthButtons[i].Width - _commonWidth.Value) < 0.01f;
            PopupThemeHelper.StyleSegmentButton(_widthButtons[i].Button, active, _darkMode);
            _widthButtons[i].Dot.Background = active ? accentBrush : textBrush;
        }

        // Kontur
        StylePathSegment(BtnDashSolid, _commonDash == StrokeDashStyle.Solid, accentBrush, textBrush, IconDashSolid);
        StylePathSegment(BtnDashDash, _commonDash == StrokeDashStyle.Dash, accentBrush, textBrush, IconDashDash);
        StyleDotsSegment(BtnDashDot, _commonDash == StrokeDashStyle.Dot, accentBrush, textBrush, IconDot1, IconDot2, IconDot3, IconDot4);

        // Kanten
        StylePathSegment(BtnCornerSharp, _commonRounded == false, accentBrush, textBrush, IconCornerSharpBg, IconCornerSharpFg);
        StylePathSegment(BtnCornerRound, _commonRounded == true, accentBrush, textBrush, IconCornerRoundBg, IconCornerRoundFg);

        // Sauberkeit
        StylePathSegment(BtnSlopExact, _commonSloppiness == ShapeSloppiness.Exact, accentBrush, textBrush, IconSlopExact);
        StylePathSegment(BtnSlopHand, _commonSloppiness == ShapeSloppiness.HandDrawn, accentBrush, textBrush, IconSlopHand);
        StylePathSegment(BtnSlopSketchy, _commonSloppiness == ShapeSloppiness.Sketchy, accentBrush, textBrush, IconSlopSketchy1, IconSlopSketchy2);

        // Füllung
        StylePathSegment(BtnFillNone, _commonFill == ShapeFillStyle.None, accentBrush, textBrush, IconFillNone);
        StylePathSegment(BtnFillHachure, _commonFill == ShapeFillStyle.Hachure, accentBrush, textBrush, IconFillHachureBox, IconFillHachureLines);
        StylePathSegment(BtnFillCross, _commonFill == ShapeFillStyle.Cross, accentBrush, textBrush, IconFillCrossBox, IconFillCrossLines);

        bool solidActive = _commonFill == ShapeFillStyle.Solid;
        PopupThemeHelper.StyleSegmentButton(BtnFillSolid, solidActive, _darkMode);
        var solidBrush = solidActive ? accentBrush : textBrush;
        IconFillSolidBg.Fill = solidBrush;
        IconFillSolidBox.Stroke = solidBrush;
    }

    private void StylePathSegment(
        Button btn,
        bool active,
        Microsoft.UI.Xaml.Media.SolidColorBrush accentBrush,
        Microsoft.UI.Xaml.Media.SolidColorBrush textBrush,
        params Microsoft.UI.Xaml.Shapes.Path[] paths)
    {
        PopupThemeHelper.StyleSegmentButton(btn, active, _darkMode);
        var brush = active ? accentBrush : textBrush;
        for (int i = 0; i < paths.Length; i++)
            paths[i].Stroke = brush;
    }

    private void StyleDotsSegment(
        Button btn,
        bool active,
        Microsoft.UI.Xaml.Media.SolidColorBrush accentBrush,
        Microsoft.UI.Xaml.Media.SolidColorBrush textBrush,
        params Ellipse[] dots)
    {
        PopupThemeHelper.StyleSegmentButton(btn, active, _darkMode);
        var brush = active ? accentBrush : textBrush;
        for (int i = 0; i < dots.Length; i++)
            dots[i].Fill = brush;
    }

    private void BtnDash_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && ModelWireKeys.TryParseDashStyle(tag, out StrokeDashStyle ds))
        {
            _commonDash = ds;
            UpdateAllSelectionStates();
            StylePatchRequested?.Invoke(new ShapeStylePatch { DashStyle = ds });
        }
    }

    private void BtnRounded_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            bool rnd = tag == "1";
            _commonRounded = rnd;
            UpdateAllSelectionStates();
            StylePatchRequested?.Invoke(new ShapeStylePatch { Rounded = rnd });
        }
    }

    private void BtnSloppiness_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int v) && v is >= 0 and <= 2)
        {
            var sl = (ShapeSloppiness)v;
            _commonSloppiness = sl;
            UpdateAllSelectionStates();
            StylePatchRequested?.Invoke(new ShapeStylePatch { Sloppiness = sl });
        }
    }

    private void BtnFill_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && ModelWireKeys.TryParseFillStyle(tag, out ShapeFillStyle fs))
        {
            _commonFill = fs;
            UpdateAllSelectionStates();
            StylePatchRequested?.Invoke(new ShapeStylePatch { FillStyle = fs });
        }
    }

    private static string? ExtractCommon(
        IReadOnlyList<StrokeItem> items,
        Func<StrokeItem, string> selector,
        IEqualityComparer<string> comparer)
    {
        if (items.Count == 0) return null;
        string first = selector(items[0]);
        for (int i = 1; i < items.Count; i++)
        {
            if (!comparer.Equals(first, selector(items[i])))
                return null;
        }
        return first;
    }

    private static T? ExtractCommonStruct<T>(IReadOnlyList<StrokeItem> items, Func<StrokeItem, T> selector)
        where T : struct
    {
        if (items.Count == 0) return null;
        T first = selector(items[0]);
        for (int i = 1; i < items.Count; i++)
        {
            if (!EqualityComparer<T>.Default.Equals(first, selector(items[i])))
                return null;
        }
        return first;
    }
}
