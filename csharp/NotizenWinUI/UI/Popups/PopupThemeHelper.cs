using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using NotizenWinUI.Models;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// Shared NoteApp v1.6.4 theme tokens, HSV color conversion helpers, card elevation,
/// and 120Hz WinUI Composition micro-animations (respecting Windows <see cref="UISettings.AnimationsEnabled"/>).
/// Matches <c>:root</c> and <c>html.dark</c> CSS variables in <c>app.src.html</c>.
/// </summary>
internal static class PopupThemeHelper
{
    private static readonly UISettings s_uiSettings = new();

    public static bool AnimationsEnabled
    {
        get
        {
            try { return s_uiSettings.AnimationsEnabled; }
            catch { return true; }
        }
    }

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

        if (card.Shadow == null)
        {
            card.Shadow = new ThemeShadow();
            card.Translation = new Vector3(0f, 0f, 16f);
        }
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

    // =========================================================================
    // 120Hz WinUI Composition Micro-Animations (NoteApp v1.5.9+ parity)
    // =========================================================================

    /// <summary>
    /// Plays NoteApp v1.5.9's signature staggered pop-in for color swatch grids
    /// (<c>scale(0.3) + opacity 0 -&gt; scale(1.0) + opacity 1</c>, 14 ms stagger per dot).
    /// Respects Windows <see cref="UISettings.AnimationsEnabled"/>.
    /// </summary>
    public static void AnimateStaggeredPopIn(IReadOnlyList<FrameworkElement> elements, int staggerMs = 14, int initialDelayMs = 28)
    {
        if (elements.Count == 0) return;

        if (!AnimationsEnabled)
        {
            for (int i = 0; i < elements.Count; i++)
            {
                Visual v = ElementCompositionPreview.GetElementVisual(elements[i]);
                v.StopAnimation("Scale");
                v.StopAnimation("Opacity");
                v.Scale = Vector3.One;
                v.Opacity = 1f;
            }
            return;
        }

        for (int i = 0; i < elements.Count; i++)
        {
            FrameworkElement el = elements[i];
            Visual visual = ElementCompositionPreview.GetElementVisual(el);
            Compositor comp = visual.Compositor;

            float w = el.Width > 0 ? (float)el.Width : (float)Math.Max(el.ActualWidth, 26.0);
            float h = el.Height > 0 ? (float)el.Height : (float)Math.Max(el.ActualHeight, 26.0);
            visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

            int delay = initialDelayMs + Math.Min(i, 32) * staggerMs;
            CubicBezierEasingFunction springEase = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.34f, 1.56f),
                new Vector2(0.64f, 1.0f));

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.Duration = TimeSpan.FromMilliseconds(240);
            scaleAnim.DelayTime = TimeSpan.FromMilliseconds(delay);
            scaleAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.32f, 0.32f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, springEase);

            ScalarKeyFrameAnimation opacityAnim = comp.CreateScalarKeyFrameAnimation();
            opacityAnim.Duration = TimeSpan.FromMilliseconds(140);
            opacityAnim.DelayTime = TimeSpan.FromMilliseconds(delay);
            opacityAnim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f);

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
        }
    }

    /// <summary>
    /// Tactile spring pop bounce matching <c>cpPop(el, from)</c> in <c>app.js</c>
    /// (swatch tap feedback and newly added recent color pop-in).
    /// </summary>
    public static void AnimatePopBounce(FrameworkElement element, float fromScale = 0.72f)
    {
        if (!AnimationsEnabled) return;
        Visual visual = ElementCompositionPreview.GetElementVisual(element);
        Compositor comp = visual.Compositor;

        float w = element.Width > 0 ? (float)element.Width : (float)Math.Max(element.ActualWidth, 26.0);
        float h = element.Height > 0 ? (float)element.Height : (float)Math.Max(element.ActualHeight, 26.0);
        visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

        CubicBezierEasingFunction bounceEase = comp.CreateCubicBezierEasingFunction(
            new Vector2(0.34f, 1.62f),
            new Vector2(0.64f, 1.0f));

        Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
        scaleAnim.Duration = TimeSpan.FromMilliseconds(260);
        scaleAnim.InsertKeyFrame(0f, new Vector3(fromScale, fromScale, 1f));
        scaleAnim.InsertKeyFrame(1f, Vector3.One, bounceEase);
        visual.StartAnimation("Scale", scaleAnim);
    }

    /// <summary>
    /// Smoothly animates a toggle switch thumb along X (matches <c>.tmsw::after</c> in <c>app.src.html</c>).
    /// </summary>
    public static void AnimateSlideX(UIElement element, float targetX, bool animate = true)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        Visual visual = ElementCompositionPreview.GetElementVisual(element);

        if (!animate || !AnimationsEnabled)
        {
            visual.StopAnimation("Translation.X");
            visual.Properties.InsertVector3("Translation", new Vector3(targetX, 0f, 0f));
            return;
        }

        Compositor comp = visual.Compositor;
        CubicBezierEasingFunction ease = comp.CreateCubicBezierEasingFunction(
            new Vector2(0.30f, 1.40f),
            new Vector2(0.50f, 1.00f));

        ScalarKeyFrameAnimation anim = comp.CreateScalarKeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(200);
        anim.InsertKeyFrame(1f, targetX, ease);
        visual.StartAnimation("Translation.X", anim);
    }

    /// <summary>
    /// Attaches subtle 1.1x hover scale for mouse/pen pointers only (matches <c>@media (hover:hover)</c> in <c>app.src.html</c>).
    /// </summary>
    public static void AttachHoverScale(FrameworkElement button, float hoverScale = 1.10f)
    {
        button.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch || !AnimationsEnabled) return;
            AnimateScaleTo(button, hoverScale, 120);
        };
        button.PointerExited += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            AnimateScaleTo(button, 1.0f, 120);
        };
        button.PointerCaptureLost += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            AnimateScaleTo(button, 1.0f, 120);
        };
    }

    /// <summary>
    /// Attaches subtle -1.5 DIP vertical hover lift for Washi-Tape pattern swatches (matches <c>app.src.html</c>).
    /// </summary>
    public static void AttachHoverLift(UIElement trigger, UIElement liftedContent, float liftY = -1.5f)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(liftedContent, true);
        trigger.PointerEntered += (_, e) =>
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Touch || !AnimationsEnabled) return;
            AnimateTranslateY(liftedContent, liftY, 160);
        };
        trigger.PointerExited += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            AnimateTranslateY(liftedContent, 0f, 160);
        };
        trigger.PointerCaptureLost += (_, _) =>
        {
            if (!AnimationsEnabled) return;
            AnimateTranslateY(liftedContent, 0f, 160);
        };
    }

    private static void AnimateScaleTo(FrameworkElement el, float scale, int durationMs)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(el);
        Compositor comp = visual.Compositor;

        float w = el.Width > 0 ? (float)el.Width : (float)Math.Max(el.ActualWidth, 26.0);
        float h = el.Height > 0 ? (float)el.Height : (float)Math.Max(el.ActualHeight, 26.0);
        visual.CenterPoint = new Vector3(w * 0.5f, h * 0.5f, 0f);

        Vector3KeyFrameAnimation anim = comp.CreateVector3KeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.InsertKeyFrame(1f, new Vector3(scale, scale, 1f));
        visual.StartAnimation("Scale", anim);
    }

    private static void AnimateTranslateY(UIElement el, float targetY, int durationMs)
    {
        Visual visual = ElementCompositionPreview.GetElementVisual(el);
        Compositor comp = visual.Compositor;

        ScalarKeyFrameAnimation anim = comp.CreateScalarKeyFrameAnimation();
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.InsertKeyFrame(1f, targetY);
        visual.StartAnimation("Translation.Y", anim);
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
