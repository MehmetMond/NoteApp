using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.Foundation;
using UiColor = Windows.UI.Color;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// NoteApp v1.6.4 New / Edit Book dialog featuring a live tactile <see cref="BookCoverControl"/> preview,
/// title input, and 9-color <see cref="BookCoverPalette"/> swatch picker.
/// </summary>
public sealed partial class BookEditDialog : ContentDialog
{
    private readonly string _fallbackName;
    private readonly bool _darkMode;
    private readonly List<(string ColorKey, Button Button, Border Ring, FontIcon Check)> _swatches = new();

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
                Child = check
            };

            var ring = new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(22),
                Padding = new Thickness(2),
                BorderThickness = new Thickness(2),
                BorderBrush = HomeThemePalette.Brush(UiColor.FromArgb(0, 0, 0, 0)),
                Child = circle
            };

            var btn = new Button
            {
                Width = 44,
                Height = 44,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(22),
                Background = HomeThemePalette.Brush(UiColor.FromArgb(0, 0, 0, 0)),
                BorderThickness = new Thickness(0),
                Content = ring,
                Tag = color.Key
            };
            ToolTipService.SetToolTip(btn, color.DisplayName);
            btn.Click += SwatchButton_Click;

            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            SwatchesGrid.Children.Add(btn);
            _swatches.Add((color.Key, btn, ring, check));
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

        foreach (var (key, _, ring, check) in _swatches)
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
        NameLabel.Foreground = HomeThemePalette.Brush(HomeThemePalette.Muted(_darkMode));
        ColorLabel.Foreground = HomeThemePalette.Brush(HomeThemePalette.Muted(_darkMode));
        PreviewCover.IsDarkMode = _darkMode;
        UpdateSwatchSelection();
    }
}
