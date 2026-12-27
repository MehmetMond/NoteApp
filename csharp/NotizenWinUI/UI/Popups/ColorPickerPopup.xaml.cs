using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// 1:1 NoteApp v1.6.4 custom HSV color picker popup (<c>#colorMenu</c>):
/// Win2D saturation/value gradient field, hue spectrum slider, hex input, recent custom colors,
/// 24 curated color suggestions, and staggered dot pop-in animation (respecting <c>AnimationsEnabled</c>).
/// </summary>
public sealed partial class ColorPickerPopup : UserControl
{
    private bool _suppressEvents = true;
    private bool _darkMode;
    private bool _pendingPopIn;
    private float _hue = 215f;
    private float _sat = 0.6f;
    private float _val = 0.8f;
    private string _currentHex = "#3576d4";
    private string? _lastRingActiveHex;

    private uint? _fieldPointerId;
    private uint? _huePointerId;

    // Cached brushes to keep 120Hz HSV/Hue drag allocation-free
    private SolidColorBrush _accentBrush = new(PopupThemeHelper.AccentColor(false));
    private SolidColorBrush _subtleRingBrush = new(PopupThemeHelper.SubtleRingColor(false));
    private readonly SolidColorBrush _transparentBrush = new(Color.FromArgb(0, 0, 0, 0));
    private readonly SolidColorBrush _chipBrush = new(AppPalette.ParseHex("#3576d4"));

    private readonly List<string> _recentColors = new();
    private readonly List<(Button Button, Border Ring, Border Inner, string Hex)> _suggestionButtons = new();
    private readonly List<(Button Button, Border Ring, Border Inner, string Hex)> _recentButtons = new();

    /// <summary>Fired continuously while dragging HSV/Hue or typing a valid hex value.</summary>
    public event Action<string>? ColorChanged;

    /// <summary>Fired when the user finishes a color selection (pointer up, swatch tap, or hex commit).</summary>
    public event Action<string>? ColorCommitted;

    public string CurrentHex => _currentHex;

    public ColorPickerPopup()
    {
        _suppressEvents = true;
        InitializeComponent();
        ChipBorder.Background = _chipBrush;
        BuildSuggestionsGrid();
        ApplyTheme(false);
        Loaded += ColorPickerPopup_Loaded;
        _suppressEvents = false;
    }

    private void ColorPickerPopup_Loaded(object sender, RoutedEventArgs e)
    {
        if (_pendingPopIn)
        {
            _pendingPopIn = false;
            PlaySwatchPopIn();
        }
    }

    public void Configure(string currentColorKey, IReadOnlyList<string> recentColors, bool darkMode)
    {
        _suppressEvents = true;
        _darkMode = darkMode;

        Color resolved = AppPalette.ResolveColor(currentColorKey, darkMode);
        (_hue, _sat, _val) = PopupThemeHelper.ColorToHsv(resolved, _hue);
        _currentHex = AppPalette.ToHex(resolved);
        _lastRingActiveHex = null;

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
        RebuildRecentRow(popFirst: false);
        SyncDisplay(forceRings: true);
        _suppressEvents = false;

        if (IsLoaded)
            PlaySwatchPopIn();
        else
            _pendingPopIn = true;
    }

    /// <summary>
    /// Plays NoteApp v1.5.9's staggered pop-in animation across recent and suggestion color dots.
    /// </summary>
    public void PlaySwatchPopIn()
    {
        var all = new List<FrameworkElement>(_recentButtons.Count + _suggestionButtons.Count);
        for (int i = 0; i < _recentButtons.Count; i++) all.Add(_recentButtons[i].Button);
        for (int i = 0; i < _suggestionButtons.Count; i++) all.Add(_suggestionButtons[i].Button);
        PopupThemeHelper.AnimateStaggeredPopIn(all, staggerMs: 12, initialDelayMs: 25);
    }

    public void UpdateRecentColors(IReadOnlyList<string> recentColors)
    {
        string? prevFirst = _recentColors.Count > 0 ? _recentColors[0] : null;
        _recentColors.Clear();
        if (recentColors != null)
        {
            for (int i = 0; i < recentColors.Count && i < AppPalette.MaxRecentColors; i++)
            {
                if (AppPalette.IsValidHex6(recentColors[i]))
                    _recentColors.Add(recentColors[i].ToLowerInvariant());
            }
        }

        bool popFirst = _recentColors.Count > 0 && !string.Equals(_recentColors[0], prevFirst, StringComparison.OrdinalIgnoreCase);
        RebuildRecentRow(popFirst);
        _lastRingActiveHex = null;
        UpdateSwatchSelectionRings(force: true);
    }

    public void ApplyTheme(bool darkMode)
    {
        _darkMode = darkMode;
        PopupThemeHelper.ApplyCardChrome(RootBorder, darkMode);

        _accentBrush = PopupThemeHelper.Brush(PopupThemeHelper.AccentColor(darkMode));
        _subtleRingBrush = PopupThemeHelper.Brush(PopupThemeHelper.SubtleRingColor(darkMode));

        var muted = PopupThemeHelper.Brush(PopupThemeHelper.MutedColor(darkMode));
        TxtTitle.Foreground = muted;
        TxtRecentLabel.Foreground = muted;
        TxtSuggLabel.Foreground = muted;
        TxtRecentEmpty.Foreground = muted;

        TxtHex.Foreground = PopupThemeHelper.Brush(PopupThemeHelper.TextColor(darkMode));
        TxtHex.Background = PopupThemeHelper.Brush(PopupThemeHelper.FieldBgColor(darkMode));
        TxtHex.BorderBrush = PopupThemeHelper.Brush(PopupThemeHelper.BorderColor(darkMode));
        ChipBorder.BorderBrush = _subtleRingBrush;

        UpdateSwatchSelectionRings(force: true);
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
            var entry = CreateSwatchButton(hex);
            Grid.SetRow(entry.Button, i / 8);
            Grid.SetColumn(entry.Button, i % 8);
            SuggGrid.Children.Add(entry.Button);
            _suggestionButtons.Add(entry);
        }
    }

    private void RebuildRecentRow(bool popFirst)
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
            var entry = CreateSwatchButton(hex);
            Grid.SetColumn(entry.Button, i);
            RecentGrid.Children.Add(entry.Button);
            _recentButtons.Add(entry);
        }

        if (popFirst && _recentButtons.Count > 0)
            PopupThemeHelper.AnimatePopBounce(_recentButtons[0].Button, fromScale: 0.25f);
    }

    private (Button Button, Border Ring, Border Inner, string Hex) CreateSwatchButton(string hex)
    {
        var inner = new Border
        {
            Width = 24,
            Height = 24,
            CornerRadius = new CornerRadius(12),
            Background = PopupThemeHelper.Brush(AppPalette.ParseHex(hex)),
            BorderThickness = new Thickness(1),
            BorderBrush = _subtleRingBrush
        };

        var ring = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(1),
            BorderThickness = new Thickness(2),
            BorderBrush = _transparentBrush,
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
            Background = _transparentBrush,
            BorderThickness = new Thickness(0),
            Content = ring,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        ToolTipService.SetToolTip(btn, hex.ToUpperInvariant());
        PopupThemeHelper.AttachHoverScale(btn, 1.12f);

        btn.Click += (_, _) =>
        {
            PopupThemeHelper.AnimatePopBounce(btn, fromScale: 0.72f);
            SelectExactHex(hex, commit: true);
        };
        return (btn, ring, inner, hex);
    }

    private void SelectExactHex(string hex, bool commit)
    {
        Color c = AppPalette.ParseHex(hex);
        (_hue, _sat, _val) = PopupThemeHelper.ColorToHsv(c, _hue);
        _currentHex = hex.ToLowerInvariant();
        SyncDisplay(forceRings: false);
        ColorChanged?.Invoke(_currentHex);
        if (commit) ColorCommitted?.Invoke(_currentHex);
    }

    private void SyncDisplay(bool forceRings)
    {
        _chipBrush.Color = AppPalette.ParseHex(_currentHex);

        if (TxtHex.FocusState == FocusState.Unfocused)
        {
            string upper = _currentHex.ToUpperInvariant();
            if (!string.Equals(TxtHex.Text, upper, StringComparison.Ordinal))
            {
                _suppressEvents = true;
                TxtHex.Text = upper;
                _suppressEvents = false;
            }
        }

        UpdateSwatchSelectionRings(forceRings);
        FieldCanvas.Invalidate();
        HueCanvas.Invalidate();
    }

    private void UpdateSwatchSelectionRings(bool force)
    {
        if (!force && string.Equals(_lastRingActiveHex, _currentHex, StringComparison.OrdinalIgnoreCase))
            return;

        _lastRingActiveHex = _currentHex;

        void ApplyTo(List<(Button Button, Border Ring, Border Inner, string Hex)> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                bool active = string.Equals(list[i].Hex, _currentHex, StringComparison.OrdinalIgnoreCase);
                list[i].Ring.BorderBrush = active ? _accentBrush : _transparentBrush;
                list[i].Inner.BorderBrush = _subtleRingBrush;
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

    private void FieldCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_fieldPointerId != e.Pointer.PointerId) return;
        _fieldPointerId = null;
        FieldCanvas.ReleasePointerCapture(e.Pointer);
        FieldCanvas.Invalidate();
        ColorCommitted?.Invoke(_currentHex);
        e.Handled = true;
    }

    private void UpdateFieldFromPoint(Point pt, bool commit)
    {
        float w = MathF.Max(1f, (float)FieldCanvas.ActualWidth - 2f);
        float h = MathF.Max(1f, (float)FieldCanvas.ActualHeight - 2f);
        _sat = Math.Clamp(((float)pt.X - 1f) / w, 0f, 1f);
        _val = Math.Clamp(1f - ((float)pt.Y - 1f) / h, 0f, 1f);
        _currentHex = PopupThemeHelper.HsvToHex(_hue, _sat, _val);
        SyncDisplay(forceRings: false);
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

    private void HueCanvas_PointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        if (_huePointerId != e.Pointer.PointerId) return;
        _huePointerId = null;
        HueCanvas.ReleasePointerCapture(e.Pointer);
        HueCanvas.Invalidate();
        ColorCommitted?.Invoke(_currentHex);
        e.Handled = true;
    }

    private void UpdateHueFromPoint(Point pt, bool commit)
    {
        const float marginX = 12f;
        float barW = MathF.Max(1f, (float)HueCanvas.ActualWidth - 2f * marginX);
        float t = Math.Clamp(((float)pt.X - marginX) / barW, 0f, 1f);
        _hue = t * 360f;
        _currentHex = PopupThemeHelper.HsvToHex(_hue, _sat, _val);
        SyncDisplay(forceRings: false);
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
