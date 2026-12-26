using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// 1:1 NoteApp v1.6.4 custom HSV color picker popup (<c>#colorMenu</c>):
/// Win2D saturation/value gradient field, hue spectrum slider, hex input, recent custom colors,
/// and 24 curated color suggestions.
/// </summary>
public sealed partial class ColorPickerPopup : UserControl
{
    private bool _suppressEvents = true;
    private bool _darkMode;
    private float _hue = 215f;
    private float _sat = 0.6f;
    private float _val = 0.8f;
    private string _currentHex = "#3576d4";

    private uint? _fieldPointerId;
    private uint? _huePointerId;

    private readonly List<string> _recentColors = new();
    private readonly List<(Button Button, string Hex)> _suggestionButtons = new();
    private readonly List<(Button Button, string Hex)> _recentButtons = new();

    /// <summary>Fired continuously while dragging HSV/Hue or typing a valid hex value.</summary>
    public event Action<string>? ColorChanged;

    /// <summary>Fired when the user finishes a color selection (pointer up, swatch tap, or hex commit).</summary>
    public event Action<string>? ColorCommitted;

    public string CurrentHex => _currentHex;

    public ColorPickerPopup()
    {
        _suppressEvents = true;
        InitializeComponent();
        BuildSuggestionsGrid();
        ApplyTheme(false);
        _suppressEvents = false;
    }

    public void Configure(string currentColorKey, IReadOnlyList<string> recentColors, bool darkMode)
    {
        _suppressEvents = true;
        _darkMode = darkMode;

        Color resolved = AppPalette.ResolveColor(currentColorKey, darkMode);
        (_hue, _sat, _val) = PopupThemeHelper.ColorToHsv(resolved, _hue);
        _currentHex = AppPalette.ToHex(resolved);

        _recentColors.Clear();
        if (recentColors != null)
        {
            for (int i = 0; i < recentColors.Count && i < AppPalette.MaxRecentColors; i++)
            {
                if (AppPalette.IsValidHex6(recentColors[i]))
                    _recentColors.Add(recentColors[i].ToLowerInvariant());
            }
        }

        ApplyTheme(darkMode);
        RebuildRecentRow();
        SyncDisplay();
        _suppressEvents = false;
    }

    public void UpdateRecentColors(IReadOnlyList<string> recentColors)
    {
        _recentColors.Clear();
        if (recentColors != null)
        {
            for (int i = 0; i < recentColors.Count && i < AppPalette.MaxRecentColors; i++)
            {
                if (AppPalette.IsValidHex6(recentColors[i]))
                    _recentColors.Add(recentColors[i].ToLowerInvariant());
            }
        }
        RebuildRecentRow();
        UpdateSwatchSelectionRings();
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        var muted = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));
        TxtTitle.Foreground = muted;
        TxtRecentLabel.Foreground = muted;
        TxtSuggLabel.Foreground = muted;
        TxtRecentEmpty.Foreground = muted;

        TxtHex.Foreground = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        TxtHex.Background = PopupThemeHelper.Brush(PopupThemeHelper.FieldBgColor(darkMode));
        TxtHex.BorderBrush = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        ChipBorder.BorderBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(darkMode));

        UpdateSwatchSelectionRings();
        FieldCanvas.Invalidate();
        HueCanvas.Invalidate();
    }

    private void BuildSuggestionsGrid()
    {
        SuggGrid.ColumnDefinitions.Clear();
        SuggGrid.RowDefinitions.Clear();
        SuggGrid.Children.Clear();
        _suggestionButtons.Clear();

        for (int c = 0; c < 8; c++)
            SuggGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (int r = 0; r < 3; r++)
            SuggGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        for (int i = 0; i < AppPalette.CustomColorSuggestions.Length; i++)
        {
            string hex = AppPalette.CustomColorSuggestions[i].ToLowerInvariant();
            Button btn = CreateSwatchButton(hex);
            Grid.SetRow(btn, i / 8);
            Grid.SetColumn(btn, i % 8);
            SuggGrid.Children.Add(btn);
            _suggestionButtons.Add((btn, hex));
        }
    }

    private void RebuildRecentRow()
    {
        RecentGrid.ColumnDefinitions.Clear();
        RecentGrid.Children.Clear();
        _recentButtons.Clear();

        if (_recentColors.Count == 0)
        {
            TxtRecentEmpty.Visibility = Visibility.Visible;
            RecentGrid.Visibility = Visibility.Collapsed;
            return;
        }

        TxtRecentEmpty.Visibility = Visibility.Collapsed;
        RecentGrid.Visibility = Visibility.Visible;

        for (int c = 0; c < 8; c++)
            RecentGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        for (int i = 0; i < _recentColors.Count && i < 8; i++)
        {
            string hex = _recentColors[i];
            Button btn = CreateSwatchButton(hex);
            Grid.SetColumn(btn, i);
            RecentGrid.Children.Add(btn);
            _recentButtons.Add((btn, hex));
        }
    }

    private Button CreateSwatchButton(string hex)
    {
        var inner = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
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
            Content = ring,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        ToolTipService.SetToolTip(btn, hex.ToUpperInvariant());
        btn.Click += (_, _) =>
        {
            SelectExactHex(hex, commit: true);
        };
        return btn;
    }

    private void SelectExactHex(string hex, bool commit)
    {
        Color c = AppPalette.ParseHex(hex);
        (_hue, _sat, _val) = PopupThemeHelper.ColorToHsv(c, _hue);
        _currentHex = hex.ToLowerInvariant();
        SyncDisplay();
        ColorChanged?.Invoke(_currentHex);
        if (commit) ColorCommitted?.Invoke(_currentHex);
    }

    private void SyncDisplay()
    {
        Color cur = AppPalette.ParseHex(_currentHex);
        ChipBorder.Background = PopupThemeHelper.Brush(cur);

        if (TxtHex.FocusState == FocusState.Unfocused)
        {
            _suppressEvents = true;
            TxtHex.Text = _currentHex.ToUpperInvariant();
            _suppressEvents = false;
        }

        UpdateSwatchSelectionRings();
        FieldCanvas.Invalidate();
        HueCanvas.Invalidate();
    }

    private void UpdateSwatchSelectionRings()
    {
        Color accent = PopupThemeHelper.AccentColor(_darkMode);
        Color transparent = Color.FromArgb(0, 0, 0, 0);
        Color subtle = PopupThemeHelper.SubtleRingColor(_darkMode);

        void ApplyTo(List<(Button Button, string Hex)> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                bool active = string.Equals(list[i].Hex, _currentHex, StringComparison.OrdinalIgnoreCase);
                if (list[i].Button.Content is Border ring)
                {
                    ring.BorderBrush = PopupThemeHelper.Brush(active ? accent : transparent);
                    if (ring.Child is Border inner)
                        inner.BorderBrush = PopupThemeHelper.Brush(subtle);
                }
            }
        }

        ApplyTo(_recentButtons);
        ApplyTo(_suggestionButtons);
    }

    private void FieldCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        PopupPreviewRenderer.DrawHsvField(
            args.DrawingSession,
            sender,
            (float)sender.ActualWidth,
            (float)sender.ActualHeight,
            _hue,
            _sat,
            _val,
            _fieldPointerId.HasValue);
    }

    private void HueCanvas_Draw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        PopupPreviewRenderer.DrawHueSlider(
            args.DrawingSession,
            sender,
            (float)sender.ActualWidth,
            (float)sender.ActualHeight,
            _hue,
            _huePointerId.HasValue);
    }

    private void FieldCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_fieldPointerId.HasValue) return;
        _fieldPointerId = e.Pointer.PointerId;
        FieldCanvas.CapturePointer(e.Pointer);
        UpdateFieldFromPoint(e.GetCurrentPoint(FieldCanvas).Position, commit: false);
        e.Handled = true;
    }

    private void FieldCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_fieldPointerId != e.Pointer.PointerId) return;
        UpdateFieldFromPoint(e.GetCurrentPoint(FieldCanvas).Position, commit: false);
        e.Handled = true;
    }

    private void FieldCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_fieldPointerId != e.Pointer.PointerId) return;
        _fieldPointerId = null;
        FieldCanvas.ReleasePointerCapture(e.Pointer);
        UpdateFieldFromPoint(e.GetCurrentPoint(FieldCanvas).Position, commit: true);
        e.Handled = true;
    }

    private void UpdateFieldFromPoint(Point pt, bool commit)
    {
        float w = MathF.Max(1f, (float)FieldCanvas.ActualWidth - 2f);
        float h = MathF.Max(1f, (float)FieldCanvas.ActualHeight - 2f);
        _sat = Math.Clamp(((float)pt.X - 1f) / w, 0f, 1f);
        _val = Math.Clamp(1f - ((float)pt.Y - 1f) / h, 0f, 1f);
        _currentHex = PopupThemeHelper.HsvToHex(_hue, _sat, _val);
        SyncDisplay();
        ColorChanged?.Invoke(_currentHex);
        if (commit) ColorCommitted?.Invoke(_currentHex);
    }

    private void HueCanvas_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_huePointerId.HasValue) return;
        _huePointerId = e.Pointer.PointerId;
        HueCanvas.CapturePointer(e.Pointer);
        UpdateHueFromPoint(e.GetCurrentPoint(HueCanvas).Position, commit: false);
        e.Handled = true;
    }

    private void HueCanvas_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_huePointerId != e.Pointer.PointerId) return;
        UpdateHueFromPoint(e.GetCurrentPoint(HueCanvas).Position, commit: false);
        e.Handled = true;
    }

    private void HueCanvas_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_huePointerId != e.Pointer.PointerId) return;
        _huePointerId = null;
        HueCanvas.ReleasePointerCapture(e.Pointer);
        UpdateHueFromPoint(e.GetCurrentPoint(HueCanvas).Position, commit: true);
        e.Handled = true;
    }

    private void UpdateHueFromPoint(Point pt, bool commit)
    {
        const float marginX = 12f;
        float barW = MathF.Max(1f, (float)HueCanvas.ActualWidth - 2f * marginX);
        float t = Math.Clamp(((float)pt.X - marginX) / barW, 0f, 1f);
        _hue = t * 360f;
        _currentHex = PopupThemeHelper.HsvToHex(_hue, _sat, _val);
        SyncDisplay();
        ColorChanged?.Invoke(_currentHex);
        if (commit) ColorCommitted?.Invoke(_currentHex);
    }

    private void TxtHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressEvents) return;
        string raw = TxtHex.Text.Trim().ToLowerInvariant();
        if (raw.Length == 0) return;
        if (raw[0] != '#') raw = "#" + raw;

        if (raw.Length == 4)
        {
            string expanded = $"#{raw[1]}{raw[1]}{raw[2]}{raw[2]}{raw[3]}{raw[3]}";
            if (AppPalette.IsValidHex6(expanded))
                SelectExactHex(expanded, commit: false);
            return;
        }

        if (AppPalette.IsValidHex6(raw))
            SelectExactHex(raw, commit: false);
    }

    private void TxtHex_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            CommitHexInput();
            e.Handled = true;
        }
    }

    private void TxtHex_LostFocus(object sender, RoutedEventArgs e)
    {
        CommitHexInput();
    }

    private void CommitHexInput()
    {
        _suppressEvents = true;
        TxtHex.Text = _currentHex.ToUpperInvariant();
        _suppressEvents = false;
        ColorCommitted?.Invoke(_currentHex);
    }
}
