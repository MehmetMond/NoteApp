using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Windows.UI.ViewManagement;

namespace NotizenWinUI.UI;

/// <summary>
/// Hardware-accelerated WinUI 3 Composition animation helpers running on the compositor thread at 120Hz.
/// Mirrors NoteApp v1.6.4's springy pop-in/pop-out curves (<c>cubic-bezier(0.22, 1.35, 0.36, 1)</c>),
/// honors Windows <see cref="UISettings.AnimationsEnabled"/>, and uses per-element generation counters so
/// rapidly re-opening a closing popup cancels stale hide callbacks and never leaves elements stuck invisible.
/// </summary>
public static class AnimationHelper
{
    private sealed class AnimState
    {
        public int Generation;
    }

    private static readonly ConditionalWeakTable<UIElement, AnimState> s_states = new();

    private static int NextGeneration(UIElement element)
    {
        AnimState state = s_states.GetOrCreateValue(element);
        return ++state.Generation;
    }

    private static bool IsCurrentGeneration(UIElement element, int generation)
        => s_states.TryGetValue(element, out AnimState? state) && state.Generation == generation;

    public static bool AreAnimationsEnabled()
    {
        try
        {
            return new UISettings().AnimationsEnabled;
        }
        catch
        {
            return true;
        }
    }

    /// <summary>
    /// Cancels any pending exit callback and resets Composition scale, translation, and opacity to identity.
    /// </summary>
    public static void ResetVisual(UIElement element)
    {
        if (element == null) return;
        NextGeneration(element);

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Scale = Vector3.One;
            visual.Opacity = 1f;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
        }
        catch
        {
            // Element may not yet be attached to a visual tree
        }
    }

    /// <summary>
    /// NoteApp's signature springy pop-in (<c>0.86 -> 1.0</c> with overshoot <c>0.22, 1.35, 0.36, 1</c> + opacity fade)
    /// anchored at <paramref name="originNormalized"/> (e.g. <c>(0.5, 0)</c> for dropdown below trigger).
    /// </summary>
    public static void PopIn(UIElement element, Vector2 originNormalized, int durationMs = 210)
    {
        if (element == null) return;
        int gen = NextGeneration(element);
        element.Visibility = Visibility.Visible;

        if (!AreAnimationsEnabled())
        {
            ResetVisual(element);
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            ApplyCenterPoint(element, visual, originNormalized);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);

            CubicBezierEasingFunction springEase = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.22f, 1.35f),
                new Vector2(0.36f, 1.0f));
            CubicBezierEasingFunction fadeEase = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.20f, 0.0f),
                new Vector2(0.20f, 1.0f));

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.86f, 0.86f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, springEase);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opacityAnim = comp.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, fadeEase);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(Math.Max(90, (int)(durationMs * 0.65)));

            visual.Scale = new Vector3(0.86f, 0.86f, 1f);
            visual.Opacity = 0f;
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);

            // Re-apply center point on next layout tick if element was just made visible with ActualSize == 0
            if (element is FrameworkElement fe && (fe.ActualWidth < 1 || fe.ActualHeight < 1))
            {
                fe.DispatcherQueue?.TryEnqueue(() =>
                {
                    if (!IsCurrentGeneration(element, gen)) return;
                    ApplyCenterPoint(element, visual, originNormalized);
                });
            }
        }
        catch
        {
            ResetVisual(element);
        }
    }

    /// <summary>
    /// Crisp 120ms shrink-out (<c>1.0 -> 0.90</c> + opacity <c>1 -> 0</c>) with generation-guarded completion.
    /// </summary>
    public static void PopOut(
        UIElement element,
        Vector2 originNormalized,
        Action? onComplete = null,
        int durationMs = 120)
    {
        if (element == null)
        {
            onComplete?.Invoke();
            return;
        }

        int gen = NextGeneration(element);

        if (!AreAnimationsEnabled() || element.Visibility != Visibility.Visible)
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            ApplyCenterPoint(element, visual, originNormalized);
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");

            CubicBezierEasingFunction easeOut = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.4f, 0.0f),
                new Vector2(1.0f, 1.0f));

            CompositionScopedBatch batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1f, new Vector3(0.90f, 0.90f, 1f), easeOut);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opacityAnim = comp.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(1f, 0f, easeOut);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                if (!IsCurrentGeneration(element, gen)) return;
                element.Visibility = Visibility.Collapsed;
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                onComplete?.Invoke();
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
        }
    }

    /// <summary>
    /// Smooth slide + subtle scale + fade entrance for floating bars (<c>#shapeBar</c>, <c>#selbar</c>,
    /// <c>#shapePop</c>, <c>#tapeMenu</c>, <c>#pasteMenu</c>).
    /// </summary>
    public static void AnimateBarIn(UIElement element, float slideY = -6f, int durationMs = 185)
    {
        if (element == null) return;
        NextGeneration(element);
        element.Visibility = Visibility.Visible;

        if (!AreAnimationsEnabled())
        {
            ResetVisual(element);
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            ApplyCenterPoint(element, visual, new Vector2(0.5f, slideY < 0f ? 0f : 1f));
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            CubicBezierEasingFunction springEase = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.22f, 1.24f),
                new Vector2(0.36f, 1.0f));
            CubicBezierEasingFunction smoothOut = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.30f, 1.0f));

            Vector3KeyFrameAnimation transAnim = comp.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0f, new Vector3(0f, slideY, 0f));
            transAnim.InsertKeyFrame(1f, Vector3.Zero, smoothOut);
            transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(0.95f, 0.95f, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, springEase);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opacityAnim = comp.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(0f, 0f);
            opacityAnim.InsertKeyFrame(1f, 1f, smoothOut);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(Math.Max(90, (int)(durationMs * 0.7)));

            visual.Properties.InsertVector3("Translation", new Vector3(0f, slideY, 0f));
            visual.Scale = new Vector3(0.95f, 0.95f, 1f);
            visual.Opacity = 0f;

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
        }
        catch
        {
            ResetVisual(element);
        }
    }

    /// <summary>
    /// Crisp bar exit animation with generation-guarded hide callback.
    /// </summary>
    public static void AnimateBarOut(
        UIElement element,
        float slideY = -4f,
        Action? onComplete = null,
        int durationMs = 115)
    {
        if (element == null)
        {
            onComplete?.Invoke();
            return;
        }

        int gen = NextGeneration(element);

        if (!AreAnimationsEnabled() || element.Visibility != Visibility.Visible)
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            ApplyCenterPoint(element, visual, new Vector2(0.5f, slideY < 0f ? 0f : 1f));
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            CubicBezierEasingFunction easeIn = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.4f, 0.0f),
                new Vector2(1.0f, 1.0f));

            CompositionScopedBatch batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);

            Vector3KeyFrameAnimation transAnim = comp.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(1f, new Vector3(0f, slideY, 0f), easeIn);
            transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(1f, new Vector3(0.96f, 0.96f, 1f), easeIn);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opacityAnim = comp.CreateScalarKeyFrameAnimation();
            opacityAnim.InsertKeyFrame(1f, 0f, easeIn);
            opacityAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opacityAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                if (!IsCurrentGeneration(element, gen)) return;
                element.Visibility = Visibility.Collapsed;
                visual.Scale = Vector3.One;
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                onComplete?.Invoke();
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
        }
    }

    /// <summary>Smooth slide + fade-in for toast pills and transient indicators.</summary>
    public static void FadeIn(UIElement element, float slideY = 8f, int durationMs = 180)
    {
        if (element == null) return;
        NextGeneration(element);
        element.Visibility = Visibility.Visible;

        if (!AreAnimationsEnabled())
        {
            ResetVisual(element);
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            CubicBezierEasingFunction ease = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.30f, 1.0f));

            Vector3KeyFrameAnimation transAnim = comp.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(0f, new Vector3(0f, slideY, 0f));
            transAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opAnim = comp.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0f, 0f);
            opAnim.InsertKeyFrame(1f, 1f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            visual.Properties.InsertVector3("Translation", new Vector3(0f, slideY, 0f));
            visual.Opacity = 0f;
            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opAnim);
        }
        catch
        {
            ResetVisual(element);
        }
    }

    /// <summary>Smooth slide + fade-out for toast pills with cancellation guard.</summary>
    public static void FadeOut(UIElement element, float slideY = 6f, Action? onComplete = null, int durationMs = 140)
    {
        if (element == null)
        {
            onComplete?.Invoke();
            return;
        }

        int gen = NextGeneration(element);

        if (!AreAnimationsEnabled() || element.Visibility != Visibility.Visible)
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
            return;
        }

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(element, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(element);
            Compositor comp = visual.Compositor;

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");

            CubicBezierEasingFunction ease = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.4f, 0.0f),
                new Vector2(1.0f, 1.0f));

            CompositionScopedBatch batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);

            Vector3KeyFrameAnimation transAnim = comp.CreateVector3KeyFrameAnimation();
            transAnim.InsertKeyFrame(1f, new Vector3(0f, slideY, 0f), ease);
            transAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            ScalarKeyFrameAnimation opAnim = comp.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(1f, 0f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(durationMs);

            visual.StartAnimation("Translation", transAnim);
            visual.StartAnimation("Opacity", opAnim);
            batch.End();

            batch.Completed += (_, _) =>
            {
                if (!IsCurrentGeneration(element, gen)) return;
                element.Visibility = Visibility.Collapsed;
                visual.Opacity = 1f;
                visual.Properties.InsertVector3("Translation", Vector3.Zero);
                onComplete?.Invoke();
            };
        }
        catch
        {
            element.Visibility = Visibility.Collapsed;
            ResetVisual(element);
            onComplete?.Invoke();
        }
    }

    /// <summary>
    /// Smooth 180ms Home &lt;-&gt; Editor view transition (subtle zoom + opacity crossfade, zero layout jank).
    /// </summary>
    public static void AnimatePageCrossfade(UIElement entering, UIElement? leaving = null, bool toEditor = true)
    {
        if (entering == null) return;

        if (!AreAnimationsEnabled())
        {
            if (leaving != null)
            {
                leaving.Visibility = Visibility.Collapsed;
                ResetVisual(leaving);
            }
            entering.Visibility = Visibility.Visible;
            ResetVisual(entering);
            return;
        }

        if (leaving != null)
        {
            leaving.Visibility = Visibility.Collapsed;
            ResetVisual(leaving);
        }

        NextGeneration(entering);
        entering.Visibility = Visibility.Visible;

        try
        {
            ElementCompositionPreview.SetIsTranslationEnabled(entering, true);
            Visual visual = ElementCompositionPreview.GetElementVisual(entering);
            Compositor comp = visual.Compositor;

            ApplyCenterPoint(entering, visual, new Vector2(0.5f, 0.5f));
            visual.StopAnimation("Scale");
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            visual.Properties.InsertVector3("Translation", Vector3.Zero);

            float startScale = toEditor ? 0.985f : 1.015f;
            CubicBezierEasingFunction ease = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.16f, 1.0f),
                new Vector2(0.30f, 1.0f));

            Vector3KeyFrameAnimation scaleAnim = comp.CreateVector3KeyFrameAnimation();
            scaleAnim.InsertKeyFrame(0f, new Vector3(startScale, startScale, 1f));
            scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
            scaleAnim.Duration = TimeSpan.FromMilliseconds(200);

            ScalarKeyFrameAnimation opAnim = comp.CreateScalarKeyFrameAnimation();
            opAnim.InsertKeyFrame(0f, 0f);
            opAnim.InsertKeyFrame(1f, 1f, ease);
            opAnim.Duration = TimeSpan.FromMilliseconds(160);

            visual.Scale = new Vector3(startScale, startScale, 1f);
            visual.Opacity = 0f;
            visual.StartAnimation("Scale", scaleAnim);
            visual.StartAnimation("Opacity", opAnim);
        }
        catch
        {
            ResetVisual(entering);
        }
    }

    /// <summary>
    /// Attaches a tactile 120Hz Composition spring hover/press scale effect to a button or card.
    /// </summary>
    public static void AttachHoverSpring(UIElement element, float hoverScale = 1.04f, float pressScale = 0.96f)
    {
        if (element == null) return;

        void AnimateScale(float target)
        {
            if (!AreAnimationsEnabled()) return;
            try
            {
                Visual visual = ElementCompositionPreview.GetElementVisual(element);
                Compositor comp = visual.Compositor;
                ApplyCenterPoint(element, visual, new Vector2(0.5f, 0.5f));

                SpringVector3NaturalMotionAnimation spring = comp.CreateSpringVector3Animation();
                spring.Target = "Scale";
                spring.FinalValue = new Vector3(target, target, 1f);
                spring.DampingRatio = 0.65f;
                spring.Period = TimeSpan.FromMilliseconds(45);
                visual.StartAnimation("Scale", spring);
            }
            catch { }
        }

        element.PointerEntered += (_, _) => AnimateScale(hoverScale);
        element.PointerExited += (_, _) => AnimateScale(1f);
        element.PointerPressed += (_, _) => AnimateScale(pressScale);
        element.PointerReleased += (_, _) => AnimateScale(1f);
        element.PointerCaptureLost += (_, _) => AnimateScale(1f);
    }

    private static void ApplyCenterPoint(UIElement element, Visual visual, Vector2 originNormalized)
    {
        float w = 0f;
        float h = 0f;
        if (element is FrameworkElement fe)
        {
            w = (float)(fe.ActualWidth > 1 ? fe.ActualWidth : fe.DesiredSize.Width);
            h = (float)(fe.ActualHeight > 1 ? fe.ActualHeight : fe.DesiredSize.Height);
        }
        visual.CenterPoint = new Vector3(w * originNormalized.X, h * originNormalized.Y, 0f);
    }
}
