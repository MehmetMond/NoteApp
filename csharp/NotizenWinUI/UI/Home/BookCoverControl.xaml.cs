using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.Foundation;
using UiColor = Windows.UI.Color;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// Exact NoteApp v1.6.4 Light &amp; Dark CSS theme tokens for the Home/Bookshelf UI.
/// </summary>
internal static class HomeThemePalette
{
    public static UiColor Bg(bool dark) => dark ? Hex(0x15, 0x16, 0x18) : Hex(0xF2, 0xF2, 0xEF);
    public static UiColor Panel(bool dark) => dark ? Hex(0x23, 0x24, 0x27) : Hex(0xFF, 0xFF, 0xFF);
    public static UiColor Text(bool dark) => dark ? Hex(0xEC, 0xEC, 0xEC) : Hex(0x1D, 0x1D, 0x1F);
    public static UiColor Muted(bool dark) => dark ? Hex(0x9A, 0x9A, 0xA0) : Hex(0x6B, 0x6B, 0x70);
    public static UiColor Border(bool dark) => dark ? Hex(0x36, 0x38, 0x3C) : Hex(0xE0, 0xE0, 0xDC);
    public static UiColor Accent(bool dark) => dark ? Hex(0x6B, 0x97, 0xFF) : Hex(0x2F, 0x6F, 0xED);
    public static UiColor AccentSoft(bool dark) => dark ? Hex(0x2A, 0x35, 0x50) : Hex(0xE6, 0xEE, 0xFE);
    public static UiColor Hover(bool dark) => dark ? Hex(0x2F, 0x31, 0x35) : Hex(0xEC, 0xEC, 0xEA);
    public static UiColor Paper(bool dark) => dark ? Hex(0x1C, 0x1D, 0x20) : Hex(0xFC, 0xFC, 0xFA);
    public static UiColor Danger(bool dark) => dark ? Hex(0xFF, 0x6B, 0x5E) : Hex(0xD9, 0x30, 0x25);
    public static UiColor Dot(bool dark) => dark ? Hex(0x3A, 0x3C, 0x41) : Hex(0xDC, 0xDC, 0xD6);
    public static UiColor Dash(bool dark) => dark ? Hex(0x44, 0x46, 0x4C) : Hex(0xCF, 0xCF, 0xC8);
    public static UiColor Page(bool dark) => dark ? Hex(0xD9, 0xD6, 0xCC) : Hex(0xFB, 0xFA, 0xF5);
    public static UiColor PageEdge(bool dark) => dark ? Hex(0xA9, 0xA5, 0x9A) : Hex(0xD9, 0xD5, 0xCA);
    public static UiColor Label(bool dark) => dark ? Hex(0xF1, 0xEF, 0xE8) : Hex(0xFB, 0xFA, 0xF6);
    public static UiColor Desk(bool dark) => dark ? Hex(0x11, 0x12, 0x14) : Hex(0xDC, 0xDD, 0xD8);
    public static UiColor CornellLine(bool dark) => dark
        ? UiColor.FromArgb(102, 150, 175, 225)
        : UiColor.FromArgb(115, 50, 95, 165);
    public static UiColor CornellTint(bool dark) => dark
        ? UiColor.FromArgb(26, 150, 175, 225)
        : UiColor.FromArgb(26, 70, 110, 175);

    public static UiColor WithAlpha(UiColor c, byte alpha) => UiColor.FromArgb(alpha, c.R, c.G, c.B);

    public static UiColor Mix(UiColor a, UiColor b, double weightA)
    {
        double wa = Math.Clamp(weightA, 0.0, 1.0);
        double wb = 1.0 - wa;
        return UiColor.FromArgb(
            (byte)Math.Round(a.A * wa + b.A * wb),
            (byte)Math.Round(a.R * wa + b.R * wb),
            (byte)Math.Round(a.G * wa + b.G * wb),
            (byte)Math.Round(a.B * wa + b.B * wb));
    }

    public static SolidColorBrush Brush(UiColor c) => new(c);

    private static UiColor Hex(byte r, byte g, byte b) => UiColor.FromArgb(255, r, g, b);
}

/// <summary>
/// Realistic tactile notebook cover control matching NoteApp v1.6.4's bookshelf covers,
/// mini header cover badge, and dialog live preview, with 120Hz Composition hover lift &amp; press feedback.
/// </summary>
public sealed partial class BookCoverControl : UserControl
{
    public static readonly DependencyProperty BookNameProperty =
        DependencyProperty.Register(nameof(BookName), typeof(string), typeof(BookCoverControl),
            new PropertyMetadata(BookCoverPalette.DefaultBookName, OnVisualPropertyChanged));

    public static readonly DependencyProperty ColorKeyProperty =
        DependencyProperty.Register(nameof(ColorKey), typeof(string), typeof(BookCoverControl),
            new PropertyMetadata(BookCoverPalette.DefaultColorKey, OnVisualPropertyChanged));

    public static readonly DependencyProperty PageCountProperty =
        DependencyProperty.Register(nameof(PageCount), typeof(int), typeof(BookCoverControl),
            new PropertyMetadata(-1, OnVisualPropertyChanged));

    public static readonly DependencyProperty ShowPageCountBadgeProperty =
        DependencyProperty.Register(nameof(ShowPageCountBadge), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsMiniProperty =
        DependencyProperty.Register(nameof(IsMini), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(false, OnLayoutPropertyChanged));

    public static readonly DependencyProperty IsDarkModeProperty =
        DependencyProperty.Register(nameof(IsDarkMode), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(false, OnVisualPropertyChanged));

    public static readonly DependencyProperty IsInteractiveProperty =
        DependencyProperty.Register(nameof(IsInteractive), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(false, OnInteractivePropertyChanged));

    public static readonly DependencyProperty EnforceAspectRatioProperty =
        DependencyProperty.Register(nameof(EnforceAspectRatio), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(true, OnLayoutPropertyChanged));

    public static readonly DependencyProperty ShowPageStackProperty =
        DependencyProperty.Register(nameof(ShowPageStack), typeof(bool), typeof(BookCoverControl),
            new PropertyMetadata(true, OnVisualPropertyChanged));

    private bool _isHovered;
    private bool _isPressed;

    public BookCoverControl()
    {
        InitializeComponent();
        SizeChanged += OnControlSizeChanged;
        Loaded += (_, _) =>
        {
            ConfigureTransitions();
            UpdateVisuals();
            UpdateProportionalLayout(ActualWidth, ActualHeight);
        };
    }

    public string BookName
    {
        get => (string)GetValue(BookNameProperty);
        set => SetValue(BookNameProperty, value);
    }

    public string ColorKey
    {
        get => (string)GetValue(ColorKeyProperty);
        set => SetValue(ColorKeyProperty, value);
    }

    public int PageCount
    {
        get => (int)GetValue(PageCountProperty);
        set => SetValue(PageCountProperty, value);
    }

    public bool ShowPageCountBadge
    {
        get => (bool)GetValue(ShowPageCountBadgeProperty);
        set => SetValue(ShowPageCountBadgeProperty, value);
    }

    public bool IsMini
    {
        get => (bool)GetValue(IsMiniProperty);
        set => SetValue(IsMiniProperty, value);
    }

    public bool IsDarkMode
    {
        get => (bool)GetValue(IsDarkModeProperty);
        set => SetValue(IsDarkModeProperty, value);
    }

    public bool IsInteractive
    {
        get => (bool)GetValue(IsInteractiveProperty);
        set => SetValue(IsInteractiveProperty, value);
    }

    public bool EnforceAspectRatio
    {
        get => (bool)GetValue(EnforceAspectRatioProperty);
        set => SetValue(EnforceAspectRatioProperty, value);
    }

    /// <summary>Controls visibility of the right-side stacked page edges (hidden inside 3D animation lid).</summary>
    public bool ShowPageStack
    {
        get => (bool)GetValue(ShowPageStackProperty);
        set => SetValue(ShowPageStackProperty, value);
    }

    /// <summary>Resets any transient hover/press visual transform (e.g. right before starting book-open flight).</summary>
    public void ResetHoverState()
    {
        _isHovered = false;
        _isPressed = false;
        RootContainer.Translation = Vector3.Zero;
        RootContainer.Scale = Vector3.One;
        ShadowHoverBorder.Opacity = 0;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (EnforceAspectRatio
            && double.IsNaN(Width)
            && double.IsNaN(Height)
            && !double.IsInfinity(availableSize.Width)
            && availableSize.Width > 0)
        {
            double w = availableSize.Width;
            double h = Math.Round(w * 4.0 / 3.0);
            base.MeasureOverride(new Size(w, h));
            return new Size(w, h);
        }

        return base.MeasureOverride(availableSize);
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BookCoverControl ctrl)
        {
            ctrl.UpdateVisuals();
            if (ctrl.ActualWidth > 0)
                ctrl.UpdateProportionalLayout(ctrl.ActualWidth, ctrl.ActualHeight);
        }
    }

    private static void OnLayoutPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BookCoverControl ctrl)
        {
            ctrl.InvalidateMeasure();
            ctrl.UpdateVisuals();
            if (ctrl.ActualWidth > 0)
                ctrl.UpdateProportionalLayout(ctrl.ActualWidth, ctrl.ActualHeight);
        }
    }

    private static void OnInteractivePropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is BookCoverControl ctrl)
        {
            ctrl.ConfigureTransitions();
            if (!ctrl.IsInteractive)
            {
                ctrl._isHovered = false;
                ctrl._isPressed = false;
                ctrl.ApplyLiftState();
            }
        }
    }

    private void ConfigureTransitions()
    {
        if (IsInteractive && BookAnimationHelper.AnimationsEnabled)
        {
            RootContainer.TranslationTransition = new Vector3Transition
            {
                Duration = TimeSpan.FromMilliseconds(200)
            };
            RootContainer.ScaleTransition = new Vector3Transition
            {
                Duration = TimeSpan.FromMilliseconds(150)
            };
            ShadowHoverBorder.OpacityTransition = new ScalarTransition
            {
                Duration = TimeSpan.FromMilliseconds(200)
            };
        }
        else
        {
            RootContainer.TranslationTransition = null;
            RootContainer.ScaleTransition = null;
            ShadowHoverBorder.OpacityTransition = null;
        }
    }

    private void OnControlSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RootContainer.CenterPoint = new Vector3(
            (float)(e.NewSize.Width * 0.5),
            (float)(e.NewSize.Height * 0.5),
            0f);
        UpdateProportionalLayout(e.NewSize.Width, e.NewSize.Height);
    }

    private void UpdateVisuals()
    {
        BookCoverColor palette = BookCoverPalette.Resolve(ColorKey);
        bool dark = IsDarkMode;

        // 165-deg tactile gradient cover (--c1 -> --c2)
        var coverBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0.14, 0.0),
            EndPoint = new Point(0.86, 1.0)
        };
        coverBrush.GradientStops.Add(new GradientStop { Color = palette.LightColor, Offset = 0.0 });
        coverBrush.GradientStops.Add(new GradientStop { Color = palette.DarkColor, Offset = 1.0 });
        CoverBorder.Background = coverBrush;

        // Top-left radial lighting sheen
        var sheen = new RadialGradientBrush
        {
            Center = new Point(0.22, 0.0),
            GradientOrigin = new Point(0.22, 0.0),
            RadiusX = 0.92,
            RadiusY = 0.65
        };
        sheen.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(64, 255, 255, 255), Offset = 0.0 });
        sheen.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(0, 255, 255, 255), Offset = 0.64 });
        SheenOverlay.Background = sheen;

        // Spine shadow gradient
        var spineBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        spineBrush.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(78, 0, 0, 0), Offset = 0.0 });
        spineBrush.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(44, 0, 0, 0), Offset = 0.72 });
        spineBrush.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(68, 0, 0, 0), Offset = 1.0 });
        SpineFillBorder.Background = spineBrush;

        // Stacked page edges on right (fine alternating --page / --page-edge stripes)
        PageStackBorder.Visibility = ShowPageStack ? Visibility.Visible : Visibility.Collapsed;
        UiColor pg = HomeThemePalette.Page(dark);
        UiColor pe = HomeThemePalette.PageEdge(dark);
        var pageBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 0)
        };
        const int stripes = 7;
        for (int i = 0; i < stripes; i++)
        {
            double s0 = i / (double)stripes;
            double s1 = (i + 0.58) / stripes;
            double s2 = (i + 1.0) / stripes;
            pageBrush.GradientStops.Add(new GradientStop { Color = pg, Offset = s0 });
            pageBrush.GradientStops.Add(new GradientStop { Color = pg, Offset = s1 });
            pageBrush.GradientStops.Add(new GradientStop { Color = pe, Offset = Math.Min(1.0, s1 + 0.01) });
            pageBrush.GradientStops.Add(new GradientStop { Color = pe, Offset = Math.Min(1.0, s2) });
        }
        PageStackBorder.Background = pageBrush;
        PageStackBorder.BorderBrush = HomeThemePalette.Brush(HomeThemePalette.WithAlpha(pe, 185));

        // White tactile label + accent underline
        LabelBorder.Background = HomeThemePalette.Brush(HomeThemePalette.Label(dark));
        LabelAccentBar.Background = HomeThemePalette.Brush(palette.LightColor);
        LabelText.Text = IsMini ? string.Empty : (BookName ?? string.Empty);
        LabelText.Visibility = IsMini ? Visibility.Collapsed : Visibility.Visible;
        LabelShadowBorder.Visibility = IsMini ? Visibility.Collapsed : Visibility.Visible;

        // Page count badge
        bool showBadge = ShowPageCountBadge && PageCount >= 0 && !IsMini;
        PageBadgeBorder.Visibility = showBadge ? Visibility.Visible : Visibility.Collapsed;
        if (showBadge)
        {
            PageBadgeText.Text = PageCount switch
            {
                0 => "Leer",
                1 => "1 Seite",
                _ => $"{PageCount} Seiten"
            };
        }

        UpdateShadowVisuals();
    }

    private void UpdateShadowVisuals()
    {
        bool dark = IsDarkMode;

        if (IsMini)
        {
            ShadowOuterBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(dark ? (byte)115 : (byte)52, 0, 0, 0));
            ShadowInnerBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(dark ? (byte)72 : (byte)30, 0, 0, 0));
            ShadowHoverBorder.Visibility = Visibility.Collapsed;
            ShadowOuterBorder.Margin = new Thickness(1, 3, 2, -2);
            ShadowInnerBorder.Margin = new Thickness(0, 1, 2, -1);
            return;
        }

        ShadowHoverBorder.Visibility = Visibility.Visible;
        ShadowOuterBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(dark ? (byte)128 : (byte)46, 0, 0, 0));
        ShadowInnerBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(dark ? (byte)85 : (byte)28, 0, 0, 0));
        ShadowHoverBorder.Background = HomeThemePalette.Brush(UiColor.FromArgb(dark ? (byte)115 : (byte)42, 0, 0, 0));
        ShadowOuterBorder.Margin = new Thickness(3, 9, 6, -6);
        ShadowInnerBorder.Margin = new Thickness(1, 3, 5, -1);
        ShadowHoverBorder.Margin = new Thickness(5, 15, 6, -12);
    }

    private void UpdateProportionalLayout(double totalW, double totalH)
    {
        if (totalW <= 1 || totalH <= 1) return;

        bool mini = IsMini || totalW < 56;
        double peek = !ShowPageStack
            ? 0.0
            : mini
                ? 3.0
                : Math.Clamp(Math.Round(totalW * 0.026), 4.0, 6.0);
        double coverW = Math.Max(12.0, totalW - peek);
        double coverH = totalH;

        CornerRadius coverRadius = mini
            ? new CornerRadius(2, 6, 6, 2)
            : totalW < 120
                ? new CornerRadius(3, 9, 9, 3)
                : new CornerRadius(4, 12, 12, 4);

        CoverBorder.Margin = new Thickness(0, 0, peek, 0);
        CoverBorder.CornerRadius = coverRadius;
        SheenOverlay.CornerRadius = coverRadius;
        GlossBorder.CornerRadius = coverRadius;
        ShadowOuterBorder.CornerRadius = coverRadius;
        ShadowInnerBorder.CornerRadius = coverRadius;
        ShadowHoverBorder.CornerRadius = coverRadius;
        SpineFillBorder.CornerRadius = new CornerRadius(coverRadius.TopLeft, 0, 0, coverRadius.BottomLeft);

        // Page stack peeking out on right
        double pgMarginY = Math.Max(2.0, Math.Round(coverH * 0.022));
        double pgWidth = mini ? 10.0 : Math.Clamp(Math.Round(coverW * 0.14), 16.0, 30.0);
        PageStackBorder.Width = pgWidth;
        PageStackBorder.Margin = new Thickness(0, pgMarginY, 0, pgMarginY);
        PageStackBorder.CornerRadius = mini ? new CornerRadius(0, 4, 4, 0) : new CornerRadius(0, 8, 8, 0);

        // Spine width = 13% of cover width
        double spineW = Math.Max(4.0, Math.Round(coverW * 0.13));
        SpineGrid.Width = spineW;
        SpineCreaseShadow.Margin = new Thickness(spineW, 0, 0, 0);

        // Elastic closure band: width 4.6%, right offset 9%
        double bandW = Math.Max(1.8, Math.Round(coverW * 0.046));
        double bandRight = Math.Max(3.0, Math.Round(coverW * 0.09));
        ElasticBand.Width = bandW;
        ElasticBand.Margin = new Thickness(0, 0, bandRight, 0);
        ElasticBandShadow.Width = bandW + 4.0;
        ElasticBandShadow.Margin = new Thickness(0, 0, Math.Max(1.0, bandRight - 2.0), 0);

        // White title label at 17% inset horizontally and 17% from top
        double lblInsetX = Math.Round(coverW * 0.17);
        double lblTop = Math.Round(coverH * 0.17);
        double lblCorner = mini ? 2.0 : Math.Clamp(Math.Round(coverW * 0.036), 3.0, 8.0);
        LabelBorder.CornerRadius = new CornerRadius(lblCorner);
        LabelShadowBorder.CornerRadius = new CornerRadius(lblCorner);
        LabelBorder.Margin = new Thickness(lblInsetX, lblTop, lblInsetX, 0);
        LabelShadowBorder.Margin = new Thickness(lblInsetX, lblTop + 2, lblInsetX, 0);

        if (mini)
        {
            LabelBorder.Padding = new Thickness(3, 3, 3, 3);
            LabelStack.Spacing = 2;
            LabelAccentBar.Width = Math.Max(8.0, Math.Round((coverW - 2 * lblInsetX) * 0.55));
            LabelAccentBar.Height = 1.5;
        }
        else
        {
            double padX = Math.Clamp(Math.Round(coverW * 0.043), 4.0, 10.0);
            double padTop = Math.Clamp(Math.Round(coverW * 0.055), 5.0, 13.0);
            double padBot = Math.Clamp(Math.Round(coverW * 0.060), 6.0, 14.0);
            LabelBorder.Padding = new Thickness(padX, padTop, padX, padBot);
            LabelStack.Spacing = Math.Clamp(Math.Round(coverW * 0.035), 3.0, 7.0);

            // Dynamic font scaling matching coverLabel() in app.js
            double baseFont = coverW < 120 ? coverW * 0.102 : coverW * 0.086;
            double availEm = coverW < 120 ? 5.3 : 6.7;
            double scale = ComputeLabelScale(BookName ?? string.Empty, availEm);
            double fontSize = Math.Clamp(baseFont * scale, 8.5, 22.0);

            LabelText.FontSize = fontSize;
            LabelText.LineHeight = Math.Round(fontSize * 1.26);

            double labelInnerW = Math.Max(20.0, coverW - 2 * lblInsetX - 2 * padX);
            LabelAccentBar.Width = Math.Max(16.0, Math.Round(labelInnerW * 0.36));
            LabelAccentBar.Height = Math.Max(1.5, Math.Round(coverW * 0.011));
        }

        // Badge position: clear of spine on bottom-left
        double badgeLeft = spineW + Math.Max(8.0, Math.Round(coverW * 0.055));
        double badgeBot = Math.Max(8.0, Math.Round(coverH * 0.045));
        PageBadgeBorder.Margin = new Thickness(badgeLeft, 0, bandRight + bandW + 6, badgeBot);
    }

    private static double ComputeLabelScale(string name, double availEm)
    {
        if (string.IsNullOrWhiteSpace(name)) return 1.0;

        static double EstimateEm(string s)
        {
            double em = 0;
            foreach (char c in s)
            {
                if (c is 'i' or 'l' or 'I' or 'j' or 't' or 'f' or '.' or ',' or '-' or '!' or ':')
                    em += 0.30;
                else if (c is 'm' or 'M' or 'w' or 'W' or 'G' or 'O' or 'Q')
                    em += 0.84;
                else if (char.IsUpper(c))
                    em += 0.66;
                else if (char.IsWhiteSpace(c))
                    em += 0.28;
                else
                    em += 0.54;
            }
            return em;
        }

        double usable = availEm * 0.93;
        double longest = 0;
        foreach (string word in name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            double w = EstimateEm(word);
            if (w > longest) longest = w;
        }

        double total = EstimateEm(name);
        double k = longest > usable ? usable / longest : 1.0;
        if (total > 2.2 * usable)
            k = Math.Min(k, 0.82);

        return Math.Clamp(k, 0.55, 1.0);
    }

    private void RootContainer_PointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (!IsInteractive) return;
        _isHovered = true;
        ApplyLiftState();
    }

    private void RootContainer_PointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (!IsInteractive) return;
        _isHovered = false;
        _isPressed = false;
        ApplyLiftState();
    }

    private void RootContainer_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!IsInteractive) return;
        _isPressed = true;
        ApplyLiftState();
    }

    private void RootContainer_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!IsInteractive) return;
        _isPressed = false;
        ApplyLiftState();
    }

    private void RootContainer_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (!IsInteractive) return;
        _isPressed = false;
        ApplyLiftState();
    }

    private void ApplyLiftState()
    {
        if (!IsInteractive || !BookAnimationHelper.AnimationsEnabled)
        {
            RootContainer.Translation = Vector3.Zero;
            RootContainer.Scale = Vector3.One;
            ShadowHoverBorder.Opacity = 0;
            return;
        }

        if (_isPressed)
        {
            RootContainer.Translation = new Vector3(0f, -2f, 0f);
            RootContainer.Scale = new Vector3(0.985f, 0.985f, 1f);
            ShadowHoverBorder.Opacity = 0.45f;
        }
        else if (_isHovered)
        {
            RootContainer.Translation = new Vector3(0f, -5f, 0f);
            RootContainer.Scale = Vector3.One;
            ShadowHoverBorder.Opacity = 1.0f;
        }
        else
        {
            RootContainer.Translation = Vector3.Zero;
            RootContainer.Scale = Vector3.One;
            ShadowHoverBorder.Opacity = 0;
        }
    }
}
