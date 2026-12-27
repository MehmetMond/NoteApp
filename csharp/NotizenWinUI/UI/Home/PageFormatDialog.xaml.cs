using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.Foundation;
using UiColor = Windows.UI.Color;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// NoteApp v1.6.4 New Page dialog with title input, 4 visual paper format cards
/// (Unendlich, DIN A4, DIN A3, Cornell), orientation toggle, and live German guidance hints.
/// Preselects <see cref="AppSettings.LastPaper"/>.
/// </summary>
public sealed partial class PageFormatDialog : ContentDialog
{
    private readonly string _fallbackTitle;
    private readonly BgPattern _defaultPattern;
    private readonly bool _darkMode;

    private PaperFormat _format;
    private PaperOrientation _orientation;
    private PaperTemplate _template;

    public PageFormatDialog()
        : this("Seite 1", new LastPaperPreference(), BgPattern.Dots, false)
    {
    }

    public PageFormatDialog(
        string suggestedTitle,
        LastPaperPreference? lastPaper,
        BgPattern defaultPattern,
        bool darkMode)
    {
        InitializeComponent();

        _fallbackTitle = string.IsNullOrWhiteSpace(suggestedTitle) ? "Seite 1" : suggestedTitle.Trim();
        _defaultPattern = defaultPattern;
        _darkMode = darkMode;

        TitleInput.Text = _fallbackTitle;
        TitleInput.PlaceholderText = _fallbackTitle;

        if (lastPaper != null)
        {
            _format = lastPaper.Format;
            _orientation = lastPaper.Orientation;
            _template = lastPaper.Template;
            if (_template == PaperTemplate.Cornell)
            {
                _format = PaperFormat.A4;
                _orientation = PaperOrientation.Portrait;
            }
        }
        else
        {
            _format = PaperFormat.Infinite;
            _orientation = PaperOrientation.Portrait;
            _template = PaperTemplate.Standard;
        }

        ApplyThemeVisuals();
        UpdateSelectionVisuals();

        Opened += OnDialogOpened;
        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    /// <summary>Final trimmed page title (falls back to suggested title if blank).</summary>
    public string PageTitle { get; private set; } = "Seite 1";

    /// <summary>Constructed <see cref="PaperConfig"/> matching the selected format &amp; orientation.</summary>
    public PaperConfig ResultPaper { get; private set; } = PaperConfig.CreateInfinite();

    /// <summary>Selected <see cref="LastPaperPreference"/> to persist back to <see cref="AppSettings.LastPaper"/>.</summary>
    public LastPaperPreference ResultPreference { get; private set; } = new();

    /// <summary>True if the user confirmed the dialog.</summary>
    public bool IsConfirmed { get; private set; }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        TitleInput.Focus(FocusState.Programmatic);
        TitleInput.SelectAll();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        string trimmed = (TitleInput.Text ?? string.Empty).Trim();
        PageTitle = string.IsNullOrEmpty(trimmed) ? _fallbackTitle : trimmed;

        if (_template == PaperTemplate.Cornell)
        {
            ResultPaper = PaperConfig.CreateCornell(_defaultPattern);
            ResultPreference = new LastPaperPreference
            {
                Format = PaperFormat.A4,
                Orientation = PaperOrientation.Portrait,
                Template = PaperTemplate.Cornell
            };
        }
        else if (_format == PaperFormat.A4)
        {
            ResultPaper = PaperConfig.CreateA4(_orientation, _defaultPattern);
            ResultPreference = new LastPaperPreference
            {
                Format = PaperFormat.A4,
                Orientation = _orientation,
                Template = PaperTemplate.Standard
            };
        }
        else if (_format == PaperFormat.A3)
        {
            ResultPaper = PaperConfig.CreateA3(_orientation, _defaultPattern);
            ResultPreference = new LastPaperPreference
            {
                Format = PaperFormat.A3,
                Orientation = _orientation,
                Template = PaperTemplate.Standard
            };
        }
        else
        {
            ResultPaper = PaperConfig.CreateInfinite(_defaultPattern);
            ResultPreference = new LastPaperPreference
            {
                Format = PaperFormat.Infinite,
                Orientation = _orientation,
                Template = PaperTemplate.Standard
            };
        }

        IsConfirmed = true;
    }

    private void FormatCard_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;

        switch (tag)
        {
            case "cornell":
                _format = PaperFormat.A4;
                _orientation = PaperOrientation.Portrait;
                _template = PaperTemplate.Cornell;
                break;
            case "a4":
                _format = PaperFormat.A4;
                _template = PaperTemplate.Standard;
                break;
            case "a3":
                _format = PaperFormat.A3;
                _template = PaperTemplate.Standard;
                break;
            default:
                _format = PaperFormat.Infinite;
                _template = PaperTemplate.Standard;
                break;
        }

        UpdateSelectionVisuals();
    }

    private void Orientation_Click(object sender, RoutedEventArgs e)
    {
        if (_format == PaperFormat.Infinite || _template == PaperTemplate.Cornell) return;
        if (sender is not Button btn || btn.Tag is not string tag) return;

        _orientation = tag == "l" ? PaperOrientation.Landscape : PaperOrientation.Portrait;
        UpdateSelectionVisuals();
    }

    private void UpdateSelectionVisuals()
    {
        bool isCornell = _template == PaperTemplate.Cornell;
        bool isInf = _format == PaperFormat.Infinite && !isCornell;
        bool isA4 = _format == PaperFormat.A4 && !isCornell;
        bool isA3 = _format == PaperFormat.A3 && !isCornell;
        bool isLandscape = _orientation == PaperOrientation.Landscape && !isCornell;

        StyleFormatCard(BtnInf, LblInfTitle, isInf);
        StyleFormatCard(BtnA4, LblA4Title, isA4);
        StyleFormatCard(BtnA3, LblA3Title, isA3);
        StyleFormatCard(BtnCornell, LblCornellTitle, isCornell);

        // Update A4 & A3 preview dimensions for Portrait vs Landscape
        double a4W = isLandscape ? 59 : 42;
        double a4H = isLandscape ? 42 : 59;
        A4SheetBorder.Width = a4W;
        A4SheetBorder.Height = a4H;
        A4DotsPath.Data = BuildDotGridGeometry(a4W - 2, a4H - 2, 7.0);

        double a3W = isLandscape ? 71 : 50;
        double a3H = isLandscape ? 50 : 71;
        A3SheetBorder.Width = a3W;
        A3SheetBorder.Height = a3H;
        A3DotsPath.Data = BuildDotGridGeometry(a3W - 2, a3H - 2, 7.0);
        A3LandscapePdfHalf.Visibility = isLandscape ? Visibility.Visible : Visibility.Collapsed;
        A3LandscapePdfHalf.Width = Math.Round((a3W - 2) * 0.5);

        // Orientation toggle: hidden for Unendlich, auto-Portrait & disabled for Cornell
        if (isInf)
        {
            OrientationBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            OrientationBar.Visibility = Visibility.Visible;
            bool enabled = !isCornell;
            BtnPortrait.IsEnabled = enabled;
            BtnLandscape.IsEnabled = enabled;
            OrientationBar.Opacity = enabled ? 1.0 : 0.48;

            bool portraitSelected = isCornell || _orientation == PaperOrientation.Portrait;
            StyleOrientationButton(BtnPortrait, IconPortraitRect, portraitSelected);
            StyleOrientationButton(BtnLandscape, IconLandscapeRect, !portraitSelected);
        }

        // Exact NoteApp German format hints
        HintText.Text = isInf
            ? "Freie Fläche ohne Rand, sie wächst in alle Richtungen."
            : isCornell
                ? "Cornell: rechts mitschreiben, danach links Stichworte und Fragen, unten eine kurze Zusammenfassung. Zum Lernen die Notizen verdecken und die Fragen aus dem Kopf beantworten."
                : isA3 && isLandscape
                    ? "Jede PDF-Seite kommt auf die linke Hälfte eines Blatts, rechts bleibt eine A4-Seite frei für Notizen."
                    : "Mehrere Blätter untereinander; ein PDF kommt Seite für Seite auf eigene Blätter.";
    }

    private void StyleFormatCard(Button card, TextBlock titleBlock, bool selected)
    {
        UiColor bg = selected ? HomeThemePalette.AccentSoft(_darkMode) : HomeThemePalette.Bg(_darkMode);
        UiColor hoverBg = selected ? HomeThemePalette.AccentSoft(_darkMode) : HomeThemePalette.Hover(_darkMode);
        UiColor border = selected ? HomeThemePalette.Accent(_darkMode) : HomeThemePalette.Border(_darkMode);
        UiColor fg = selected ? HomeThemePalette.Accent(_darkMode) : HomeThemePalette.Text(_darkMode);

        card.Background = HomeThemePalette.Brush(bg);
        card.BorderBrush = HomeThemePalette.Brush(border);
        card.BorderThickness = new Thickness(selected ? 2 : 1);
        card.Resources["ButtonBackground"] = HomeThemePalette.Brush(bg);
        card.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hoverBg);
        card.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(hoverBg);
        card.Resources["ButtonBorderBrush"] = HomeThemePalette.Brush(border);
        card.Resources["ButtonBorderBrushPointerOver"] = HomeThemePalette.Brush(border);
        card.Resources["ButtonBorderBrushPressed"] = HomeThemePalette.Brush(border);
        titleBlock.Foreground = HomeThemePalette.Brush(fg);
    }

    private void StyleOrientationButton(Button btn, Border iconRect, bool selected)
    {
        UiColor clear = UiColor.FromArgb(0, 0, 0, 0);
        UiColor bg = selected ? HomeThemePalette.Panel(_darkMode) : clear;
        UiColor hoverBg = selected ? HomeThemePalette.Panel(_darkMode) : HomeThemePalette.Hover(_darkMode);
        UiColor fg = selected ? HomeThemePalette.Text(_darkMode) : HomeThemePalette.Muted(_darkMode);

        btn.Background = HomeThemePalette.Brush(bg);
        btn.Foreground = HomeThemePalette.Brush(fg);
        btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(bg);
        btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(hoverBg);
        btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(hoverBg);
        btn.Resources["ButtonForeground"] = HomeThemePalette.Brush(fg);
        btn.Resources["ButtonForegroundPointerOver"] = HomeThemePalette.Brush(fg);
        btn.Resources["ButtonForegroundPressed"] = HomeThemePalette.Brush(fg);
        iconRect.BorderBrush = HomeThemePalette.Brush(fg);
    }

    private void ApplyThemeVisuals()
    {
        RequestedTheme = _darkMode ? ElementTheme.Dark : ElementTheme.Light;
        Background = HomeThemePalette.Brush(HomeThemePalette.Panel(_darkMode));
        BorderBrush = HomeThemePalette.Brush(HomeThemePalette.Border(_darkMode));

        UiColor accent = HomeThemePalette.Accent(_darkMode);
        UiColor accentHover = HomeThemePalette.Mix(accent, UiColor.FromArgb(255, 255, 255, 255), 0.90);
        UiColor accentPressed = HomeThemePalette.Mix(accent, UiColor.FromArgb(255, 0, 0, 0), 0.88);
        UiColor white = UiColor.FromArgb(255, 255, 255, 255);
        Resources["AccentButtonBackground"] = HomeThemePalette.Brush(accent);
        Resources["AccentButtonBackgroundPointerOver"] = HomeThemePalette.Brush(accentHover);
        Resources["AccentButtonBackgroundPressed"] = HomeThemePalette.Brush(accentPressed);
        Resources["AccentButtonForeground"] = HomeThemePalette.Brush(white);
        Resources["AccentButtonForegroundPointerOver"] = HomeThemePalette.Brush(white);
        Resources["AccentButtonForegroundPressed"] = HomeThemePalette.Brush(white);

        var mutedBrush = HomeThemePalette.Brush(HomeThemePalette.Muted(_darkMode));
        var paperBrush = HomeThemePalette.Brush(HomeThemePalette.Paper(_darkMode));
        var borderBrush = HomeThemePalette.Brush(HomeThemePalette.Border(_darkMode));
        var dotBrush = HomeThemePalette.Brush(HomeThemePalette.Dot(_darkMode));

        TitleLabel.Foreground = mutedBrush;
        FormatLabel.Foreground = mutedBrush;
        HintText.Foreground = mutedBrush;

        LblInfSub.Foreground = mutedBrush;
        LblA4Sub.Foreground = mutedBrush;
        LblA3Sub.Foreground = mutedBrush;
        LblCornellSub.Foreground = mutedBrush;

        OrientationBar.Background = HomeThemePalette.Brush(HomeThemePalette.Bg(_darkMode));
        OrientationBar.BorderBrush = borderBrush;

        // Paper previews
        InfSheetBorder.Background = paperBrush;
        InfDotsPath.Fill = dotBrush;
        InfDotsPath.Data = BuildDotGridGeometry(66, 50, 7.0);

        // Soft edge fade on Unendlich preview to signify an unbounded surface
        UiColor fadeBg = HomeThemePalette.Bg(_darkMode);
        var radialFade = new RadialGradientBrush
        {
            Center = new Point(0.5, 0.5),
            GradientOrigin = new Point(0.5, 0.5),
            RadiusX = 0.58,
            RadiusY = 0.58
        };
        radialFade.GradientStops.Add(new GradientStop { Color = UiColor.FromArgb(0, fadeBg.R, fadeBg.G, fadeBg.B), Offset = 0.60 });
        radialFade.GradientStops.Add(new GradientStop { Color = HomeThemePalette.WithAlpha(fadeBg, 220), Offset = 1.0 });
        InfFadeBorder.Background = radialFade;

        A4SheetBorder.Background = paperBrush;
        A4SheetBorder.BorderBrush = borderBrush;
        A4DotsPath.Fill = dotBrush;

        A3SheetBorder.Background = paperBrush;
        A3SheetBorder.BorderBrush = borderBrush;
        A3DotsPath.Fill = dotBrush;
        A3LandscapePdfHalf.Background = HomeThemePalette.Brush(
            HomeThemePalette.WithAlpha(accent, 42));

        CornellSheetBorder.Background = paperBrush;
        CornellSheetBorder.BorderBrush = borderBrush;
        var clBrush = HomeThemePalette.Brush(HomeThemePalette.CornellLine(_darkMode));
        var cltBrush = HomeThemePalette.Brush(HomeThemePalette.CornellTint(_darkMode));
        CornellCueTint.Fill = cltBrush;
        CornellSummaryTint.Fill = cltBrush;
        CornellHeaderLine.Fill = clBrush;
        CornellSummaryLine.Fill = clBrush;
        CornellCueLine.Fill = clBrush;
        CornellDotsPath.Fill = dotBrush;
        CornellDotsPath.Data = BuildDotGridGeometry(26, 36, 6.5, offsetX: 13.5, offsetY: 9.0);
    }

    private static GeometryGroup BuildDotGridGeometry(
        double width,
        double height,
        double spacing,
        double offsetX = 0,
        double offsetY = 0)
    {
        var group = new GeometryGroup();
        for (double y = spacing * 0.7; y < height - 2; y += spacing)
        {
            for (double x = spacing * 0.7; x < width - 2; x += spacing)
            {
                group.Children.Add(new EllipseGeometry
                {
                    Center = new Point(offsetX + x, offsetY + y),
                    RadiusX = 0.85,
                    RadiusY = 0.85
                });
            }
        }
        return group;
    }
}
