using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// Shared NoteApp v1.6.4 theme tokens and HSV color conversion helpers for all editor popups.
/// Matches <c>:root</c> and <c>html.dark</c> CSS variables in <c>app.src.html</c>.
/// </summary>
internal static class PopupThemeHelper
{
    public static Color PanelColor(bool dark)
        => dark ? Color.FromArgb(255, 0x23, 0x24, 0x27) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    public static Color FieldBgColor(bool dark)
        => dark ? Color.FromArgb(255, 0x15, 0x16, 0x18) : Color.FromArgb(255, 0xF2, 0xF2, 0xEF);

    public static Color PaperColor(bool dark) => AppPalette.PaperColor(dark);

    public static Color TextColor(bool dark)
        => dark ? Color.FromArgb(255, 0xEC, 0xEC, 0xEC) : Color.FromArgb(255, 0x1D, 0x1D, 0x1F);

    public static Color MutedColor(bool dark)
        => dark ? Color.FromArgb(255, 0x9A, 0x9A, 0xA0) : Color.FromArgb(255, 0x6B, 0x6B, 0x70);

    public static Color BorderColor(bool dark)
        => dark ? Color.FromArgb(255, 0x36, 0x38, 0x3C) : Color.FromArgb(255, 0xE0, 0xE0, 0xDC);

    public static Color AccentColor(bool dark)
        => dark ? Color.FromArgb(255, 0x6B, 0x97, 0xFF) : Color.FromArgb(255, 0x2F, 0x6F, 0xED);

    public static Color AccentSoftColor(bool dark)
        => dark ? Color.FromArgb(255, 0x2A, 0x35, 0x50) : Color.FromArgb(255, 0xE6, 0xEE, 0xFE);

    public static Color HoverColor(bool dark)
        => dark ? Color.FromArgb(255, 0x2F, 0x31, 0x35) : Color.FromArgb(255, 0xEC, 0xEC, 0xEA);

    public static Color DangerColor(bool dark)
        => dark ? Color.FromArgb(255, 0xFF, 0x6B, 0x5E) : Color.FromArgb(255, 0xD9, 0x30, 0x25);

    public static Color SubtleRingColor(bool dark)
        => dark ? Color.FromArgb(46, 255, 255, 255) : Color.FromArgb(36, 0, 0, 0);

    public static SolidColorBrush Brush(Color c) => new(c);

    public static void ApplyCardChrome(Border card, bool dark)
    {
        card.RequestedTheme = dark ? ElementTheme.Dark : ElementTheme.Light;
        card.Background = Brush(PanelColor(dark));
        card.BorderBrush = Brush(BorderColor(dark));
    }

    public static void StyleChipButton(Button btn, bool active, bool dark)
    {
        btn.Background = Brush(active ? AccentSoftColor(dark) : Color.FromArgb(0, 0, 0, 0));
        btn.BorderBrush = Brush(active ? AccentColor(dark) : BorderColor(dark));
        btn.BorderThickness = new Thickness(1);
        btn.Foreground = Brush(active ? AccentColor(dark) : TextColor(dark));
        btn.FontWeight = active
            ? Microsoft.UI.Text.FontWeights.SemiBold
            : Microsoft.UI.Text.FontWeights.Normal;
    }

    public static void StyleSegmentButton(Button btn, bool active, bool dark)
    {
        btn.Background = Brush(active ? AccentSoftColor(dark) : Color.FromArgb(0, 0, 0, 0));
        btn.BorderThickness = new Thickness(0);
        btn.Foreground = Brush(active ? AccentColor(dark) : TextColor(dark));
    }

    /// <summary>Converts HSV (h: 0..360, s: 0..1, v: 0..1) to Windows.UI.Color (matches <c>hsvHex</c> in <c>app.js</c>).</summary>
    public static Color HsvToColor(float h, float s, float v)
    {
        h = ((h % 360f) + 360f) % 360f;
        s = Math.Clamp(s, 0f, 1f);
        v = Math.Clamp(v, 0f, 1f);

        float Channel(float n)
        {
            float k = (n + h / 60f) % 6f;
            return v - v * s * MathF.Max(0f, MathF.Min(MathF.Min(k, 4f - k), 1f));
        }

        byte r = (byte)Math.Clamp((int)MathF.Round(Channel(5f) * 255f), 0, 255);
        byte g = (byte)Math.Clamp((int)MathF.Round(Channel(3f) * 255f), 0, 255);
        byte b = (byte)Math.Clamp((int)MathF.Round(Channel(1f) * 255f), 0, 255);
        return Color.FromArgb(255, r, g, b);
    }

    public static string HsvToHex(float h, float s, float v)
        => AppPalette.ToHex(HsvToColor(h, s, v));

    /// <summary>
    /// Converts RGB color to HSV, preserving <paramref name="fallbackHue"/> when chroma is near zero
    /// (matches <c>cpFrom</c> in <c>app.js</c>).
    /// </summary>
    public static (float H, float S, float V) ColorToHsv(Color c, float fallbackHue)
    {
        float r = c.R / 255f;
        float g = c.G / 255f;
        float b = c.B / 255f;
        float max = MathF.Max(r, MathF.Max(g, b));
        float min = MathF.Min(r, MathF.Min(g, b));
        float d = max - min;

        float h = fallbackHue;
        if (d > 1e-4f)
        {
            if (max == r) h = 60f * (((g - b) / d + 6f) % 6f);
            else if (max == g) h = 60f * ((b - r) / d + 2f);
            else h = 60f * ((r - g) / d + 4f);
        }

        float s = max > 0f ? d / max : 0f;
        return (h, s, max);
    }
}
