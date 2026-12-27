using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.Foundation;
using UiColor = Windows.UI.Color;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// NoteApp v1.6.4 New / Edit Book dialog featuring a live tactile <see cref="BookCoverControl"/> preview,
/// title input, and 9-color <see cref="BookCoverPalette"/> swatch picker with smooth hover feedback.
/// </summary>
public sealed partial class BookEditDialog : ContentDialog
{
    private readonly string _fallbackName;
    private readonly bool _darkMode;
    private readonly List<(string ColorKey, Button Button, Border Ring, Border Circle, FontIcon Check)> _swatches = new();

    private string _selectedColorKey = BookCoverPalette.DefaultColorKey;

    public BookEditDialog()
        : this("Neues Buch", "Neues Buch", BookCoverPalette.DefaultColorKey, "Anlegen", false)
    {
    }

    public BookEditDialog(
        string dialogTitle,
        string initialName,
        string initialColorKey,
        string confirmButtonText,
        bool darkMode)
    {
        InitializeComponent();

        _darkMode = darkMode;
        _fallbackName = string.IsNullOrWhiteSpace(initialName) ? "Neues Buch" : initialName.Trim();
        _selectedColorKey = BookCoverPalette.IsValidKey(initialColorKey)
            ? initialColorKey
            : BookCoverPalette.DefaultColorKey;

        Title = dialogTitle;
        PrimaryButtonText = string.IsNullOrWhiteSpace(confirmButtonText) ? "OK" : confirmButtonText;
        CloseButtonText = "Abbrechen";

        NameInput.Text = initialName ?? string.Empty;
        NameInput.PlaceholderText = "Neues Buch";

        BuildColorSwatches();
        ApplyThemeVisuals();
        UpdatePreview();

        Opened += OnDialogOpened;
        PrimaryButtonClick += OnPrimaryButtonClick;
    }

    /// <summary>Live preview cover element (used to capture start bounds for the new-book flight animation).</summary>
    public UIElement CoverPreviewElement => PreviewCover;

    /// <summary>Raised right before the dialog closes on confirm while the visual tree is still live.</summary>
    public event Action<UIElement>? BeforeConfirmClose;

    /// <summary>Final trimmed book title (falls back to initial name or "Neues Buch").</summary>
    public string BookName { get; private set; } = BookCoverPalette.DefaultBookName;

    /// <summary>Selected <see cref="BookCoverPalette"/> color key.</summary>
    public string SelectedColorKey => _selectedColorKey;

    /// <summary>True if the user confirmed the dialog.</summary>
    public bool IsConfirmed { get; private set; }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        NameInput.Focus(FocusState.Programmatic);
        NameInput.SelectAll();
    }

    private void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        BeforeConfirmClose?.Invoke(PreviewCover);
        string trimmed = (NameInput.Text ?? string.Empty).Trim();
        BookName = string.IsNullOrEmpty(trimmed) ? _fallbackName : trimmed;
        IsConfirmed = true;
    }

    private void NameInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdatePreview();
    }

    private void BuildColorSwatches()
    {
        SwatchesGrid.Children.Clear();
        SwatchesGrid.ColumnDefinitions.Clear();
        SwatchesGrid.RowDefinitions.Clear();
        _swatches.Clear();

        const int cols = 5;
        int rows = (int)Math.Ceiling(BookCoverPalette.All.Count / (double)cols);
        for (int c = 0; c < cols; c++)
            SwatchesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int r = 0; r < rows; r++)
            SwatchesGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        bool animateHover = BookAnimationHelper.AnimationsEnabled;
        UiColor clear = UiColor.FromArgb(0, 0, 0, 0);

        for (int i = 0; i < BookCoverPalette.All.Count; i++)
        {
            BookCoverColor color = BookCoverPalette.All[i];

            var gradient = new LinearGradientBrush
            {
                StartPoint = new Point(0.15, 0),
                EndPoint = new Point(0.85, 1)
            };
            gradient.GradientStops.Add(new GradientStop { Color = color.LightColor, Offset = 0 });
            gradient.GradientStops.Add(new GradientStop { Color = color.DarkColor, Offset = 1 });

            var check = new FontIcon
            {
                Glyph = "\uE73E",
                FontSize = 16,
                FontWeight = Microsoft.UI.Text.FontWeights.Bold,
                Foreground = HomeThemePalette.Brush(UiColor.FromArgb(255, 255, 255, 255)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Visibility = Visibility.Collapsed
            };

            var circle = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(18),
                Background = gradient,
                BorderThickness = new Thickness(1),
                BorderBrush = HomeThemePalette.Brush(UiColor.FromArgb(36, 0, 0, 0)),
                CenterPoint = new Vector3(18f, 18f, 0f),
                Child = check
            };
            if (animateHover)
                circle.ScaleTransition = new Vector3Transition { Duration = TimeSpan.FromMilliseconds(140) };

            var ring = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(22),
                Padding = new Thickness(2),
                BorderThickness = new Thickness(2),
                BorderBrush = HomeThemePalette.Brush(clear),
                Child = circle
            };

            var btn = new Button
            {
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(22),
                Background = HomeThemePalette.Brush(clear),
                BorderThickness = new Thickness(0),
                Content = ring,
                Tag = color.Key
            };
            btn.Resources["ButtonBackground"] = HomeThemePalette.Brush(clear);
            btn.Resources["ButtonBackgroundPointerOver"] = HomeThemePalette.Brush(clear);
            btn.Resources["ButtonBackgroundPressed"] = HomeThemePalette.Brush(clear);

            btn.PointerEntered += (_, _) =>
            {
                if (BookAnimationHelper.AnimationsEnabled)
                    circle.Scale = new Vector3(1.08f, 1.08f, 1f);
            };
            btn.PointerExited += (_, _) => circle.Scale = Vector3.One;
            btn.PointerPressed += (_, _) =>
            {
                if (BookAnimationHelper.AnimationsEnabled)
                    circle.Scale = new Vector3(0.95f, 0.95f, 1f);
            };
            btn.PointerReleased += (_, _) => circle.Scale = Vector3.One;

            ToolTipService.SetToolTip(btn, color.DisplayName);
            btn.Click += SwatchButton_Click;

            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            SwatchesGrid.Children.Add(btn);
            _swatches.Add((color.Key, btn, ring, circle, check));
        }

        UpdateSwatchSelection();
    }

    private void SwatchButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string key && BookCoverPalette.IsValidKey(key))
        {
            _selectedColorKey = key;
            UpdateSwatchSelection();
            UpdatePreview();
        }
    }

    private void UpdateSwatchSelection()
    {
        UiColor accent = HomeThemePalette.Accent(_darkMode);
        UiColor transparent = UiColor.FromArgb(0, 0, 0, 0);

        foreach (var (key, _, ring, _, check) in _swatches)
        {
            bool selected = string.Equals(key, _selectedColorKey, StringComparison.Ordinal);
            ring.BorderBrush = HomeThemePalette.Brush(selected ? accent : transparent);
            check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void UpdatePreview()
    {
        string display = (NameInput.Text ?? string.Empty).Trim();
        PreviewCover.BookName = string.IsNullOrEmpty(display) ? "Neues Buch" : display;
        PreviewCover.ColorKey = _selectedColorKey;
        PreviewCover.IsDarkMode = _darkMode;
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

        NameLabel.Foreground = HomeThemePalette.Brush(HomeThemePalette.Muted(_darkMode));
        ColorLabel.Foreground = HomeThemePalette.Brush(HomeThemePalette.Muted(_darkMode));
        PreviewCover.IsDarkMode = _darkMode;
        UpdateSwatchSelection();
    }
}
