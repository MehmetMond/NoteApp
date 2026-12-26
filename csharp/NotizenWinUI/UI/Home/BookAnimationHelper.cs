using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.UI.ViewManagement;
using UiColor = Windows.UI.Color;

namespace NotizenWinUI.UI.Home;

/// <summary>
/// Orchestrates smooth 3D book-open, book-close, and subtle staggered grid entrance transitions
/// matching NoteApp v1.6.4. Automatically respects Windows <see cref="UISettings.AnimationsEnabled"/>.
/// </summary>
public static class BookAnimationHelper
{
    private static CancellationTokenSource? _activeCts;

    /// <summary>
    /// Returns true when Windows system animations are enabled (<see cref="UISettings.AnimationsEnabled"/>).
    /// When false, all book and entrance transitions are skipped immediately.
    /// </summary>
    public static bool AnimationsEnabled
    {
        get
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
    }

    /// <summary>Cancels any currently running book transition and cleans up its overlay.</summary>
    public static void CancelActive()
    {
        if (_activeCts != null)
        {
            try { _activeCts.Cancel(); } catch { }
            _activeCts.Dispose();
            _activeCts = null;
        }
    }

    /// <summary>
    /// Plays the 3D book-open transition: the clicked shelf cover springs to center stage,
    /// hinges open to reveal dotted facing pages, zooms gently forward and dissolves as the
    /// book header and page cards glide smoothly into place.
    /// </summary>
    public static async Task AnimateBookOpenAsync(
        Canvas fxOverlay,
        UIElement? sourceCover,
        BookEntry book,
        bool darkMode,
        Action switchToBookView,
        UIElement headerElement,
        Func<IReadOnlyList<UIElement>> getPageElements)
    {
        if (!AnimationsEnabled
            || sourceCover == null
            || fxOverlay.ActualWidth < 80
            || fxOverlay.ActualHeight < 80)
        {
            switchToBookView();
            return;
        }

        Rect r0 = GetRectRelativeTo(sourceCover, fxOverlay);
        if (r0.Width < 20 || r0.Height < 20)
        {
            switchToBookView();
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        CancellationToken ct = cts.Token;

        double hostW = fxOverlay.ActualWidth;
        double hostH = fxOverlay.ActualHeight;
        Rect r1 = ComputeStageRect(r0, hostW, hostH);
        Rect r2 = ComputeGrownRect(r1, 1.09);

        // Prepare overlay backdrop & 3D book actor
        fxOverlay.Children.Clear();
        fxOverlay.Visibility = Visibility.Visible;

        var backdrop = new Border
        {
            Width = hostW,
            Height = hostH,
            Background = HomeThemePalette.Brush(HomeThemePalette.Bg(darkMode)),
            Opacity = 0.94
        };
        Canvas.SetLeft(backdrop, 0);
        Canvas.SetTop(backdrop, 0);
        fxOverlay.Children.Add(backdrop);

        var actor = CreateAnimatedBookActor(book, r0, darkMode);
        Canvas.SetLeft(actor.Root, r0.Left);
        Canvas.SetTop(actor.Root, r0.Top);
        fxOverlay.Children.Add(actor.Root);

        // Switch underlying HomeView to Book mode and hide items until reveal phase
        switchToBookView();

        IReadOnlyList<UIElement> items = getPageElements();
        headerElement.Opacity = 0;
        var headerTf = EnsureCompositeTransform(headerElement);
        headerTf.TranslateY = -6;

        var itemTransforms = new List<(UIElement Element, CompositeTransform Transform)>(items.Count);
        foreach (UIElement item in items)
        {
            item.Opacity = 0;
            var tf = EnsureCompositeTransform(item);
            tf.TranslateY = 14;
            itemTransforms.Add((item, tf));
        }

        try
        {
            const double flyMs = 460;
            const double openDelay = 85;
            const double openDur = 480;
            const double fadeDelay = openDelay + openDur - 110;
            const double fadeDur = 360;
            const double headDelay = 160;
            const double headDur = 300;
            const double totalMs = fadeDelay + fadeDur + 120;

            await RunFrameLoopAsync(totalMs, elapsed =>
            {
                // 1. Backdrop fades out smoothly
                double bT = Math.Clamp(elapsed / 240.0, 0.0, 1.0);
                backdrop.Opacity = 0.94 * (1.0 - EaseOutQuad(bT));

                // 2. Book position & scale: spring r0 -> r1, then gently approach r2
                double flyP = EvaluateSpring(elapsed / 1000.0, bounce: 0.06, responseMs: flyMs);
                double curLeft = Lerp(r0.Left, r1.Left, flyP);
                double curTop = Lerp(r0.Top, r1.Top, flyP);
                double curScale = Lerp(1.0, r1.Width / r0.Width, flyP);

                if (elapsed > fadeDelay)
                {
                    double gT = Math.Clamp((elapsed - fadeDelay) / (fadeDur + 120.0), 0.0, 1.0);
                    double gE = EvaluateCubicBezier(gT, 0.2, 0.7, 0.2, 1.0);
                    curLeft = Lerp(curLeft, r2.Left, gE);
                    curTop = Lerp(curTop, r2.Top, gE);
                    curScale = Lerp(curScale, r2.Width / r0.Width, gE);
                }

                actor.RootTransform.TranslateX = curLeft - r0.Left;
                actor.RootTransform.TranslateY = curTop - r0.Top;
                actor.RootTransform.ScaleX = curScale;
                actor.RootTransform.ScaleY = curScale;

                // 3. Lid hinges open (0 -> 180 deg)
                double lidT = Math.Clamp((elapsed - openDelay) / openDur, 0.0, 1.0);
                double lidE = EvaluateCubicBezier(lidT, 0.45, 0.05, 0.2, 1.0);
                actor.SetOpenProgress(lidE);

                // 4. Book dissolves into the open page grid
                if (elapsed >= fadeDelay)
                {
                    double fT = Math.Clamp((elapsed - fadeDelay) / fadeDur, 0.0, 1.0);
                    actor.Root.Opacity = 1.0 - EaseOutQuad(fT);
                }

                // 5. Header glides in
                if (elapsed >= headDelay)
                {
                    double hT = Math.Clamp((elapsed - headDelay) / headDur, 0.0, 1.0);
                    double hE = EvaluateCubicBezier(hT, 0.2, 0.7, 0.2, 1.0);
                    headerElement.Opacity = hE;
                    headerTf.TranslateY = Lerp(-6, 0, hE);
                }

                // 6. Page cards stagger in smoothly
                for (int i = 0; i < itemTransforms.Count; i++)
                {
                    double delay = fadeDelay + 45 + Math.Min(i, 10) * 28;
                    if (elapsed >= delay)
                    {
                        double iT = Math.Clamp((elapsed - delay) / 340.0, 0.0, 1.0);
                        double iE = EvaluateCubicBezier(iT, 0.2, 0.7, 0.2, 1.0);
                        itemTransforms[i].Element.Opacity = iE;
                        itemTransforms[i].Transform.TranslateY = Lerp(14, 0, iE);
                    }
                }
            }, ct);
        }
        finally
        {
            headerElement.Opacity = 1;
            headerTf.TranslateY = 0;
            foreach (var (el, tf) in itemTransforms)
            {
                el.Opacity = 1;
                tf.TranslateY = 0;
            }

            if (_activeCts == cts)
            {
                fxOverlay.Children.Clear();
                fxOverlay.Visibility = Visibility.Collapsed;
                _activeCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Plays the 3D book-close transition: the open book appears at center stage, closes its cover,
    /// and springs cleanly back into its shelf slot while the bookshelf fades into view.
    /// </summary>
    public static async Task AnimateBookCloseAsync(
        Canvas fxOverlay,
        BookEntry book,
        bool darkMode,
        Action switchToShelfView,
        Func<string, UIElement?> findTargetCover,
        UIElement headerElement,
        Func<IReadOnlyList<UIElement>> getOtherShelfElements)
    {
        if (!AnimationsEnabled
            || fxOverlay.ActualWidth < 80
            || fxOverlay.ActualHeight < 80)
        {
            switchToShelfView();
            return;
        }

        CancelActive();
        var cts = new CancellationTokenSource();
        _activeCts = cts;
        CancellationToken ct = cts.Token;

        double hostW = fxOverlay.ActualWidth;
        double hostH = fxOverlay.ActualHeight;

        fxOverlay.Children.Clear();
        fxOverlay.Visibility = Visibility.Visible;

        var backdrop = new Border
        {
            Width = hostW,
            Height = hostH,
            Background = HomeThemePalette.Brush(HomeThemePalette.Bg(darkMode)),
            Opacity = 0.94
        };
        Canvas.SetLeft(backdrop, 0);
        Canvas.SetTop(backdrop, 0);
        fxOverlay.Children.Add(backdrop);

        // Switch underlying view to Shelf and force layout so target cover rect is measured
        switchToShelfView();
        fxOverlay.UpdateLayout();

        UIElement? targetCover = findTargetCover(book.Id);
        if (targetCover == null)
        {
            fxOverlay.Children.Clear();
            fxOverlay.Visibility = Visibility.Collapsed;
            _activeCts = null;
            cts.Dispose();
            return;
        }

        Rect r0 = GetRectRelativeTo(targetCover, fxOverlay);
        if (r0.Width < 20 || r0.Height < 20)
        {
            fxOverlay.Children.Clear();
            fxOverlay.Visibility = Visibility.Collapsed;
            _activeCts = null;
            cts.Dispose();
            return;
        }

        Rect r1 = ComputeStageRect(r0, hostW, hostH);
        Rect r2 = ComputeGrownRect(r1, 1.09);

        targetCover.Opacity = 0;

        headerElement.Opacity = 0;
        var headerTf = EnsureCompositeTransform(headerElement);
        headerTf.TranslateY = -5;

        IReadOnlyList<UIElement> others = getOtherShelfElements();
        var otherTransforms = new List<(UIElement Element, CompositeTransform Transform)>(others.Count);
        foreach (UIElement el in others)
        {
            el.Opacity = 0;
            var tf = EnsureCompositeTransform(el);
            tf.TranslateY = 8;
            otherTransforms.Add((el, tf));
        }

        var actor = CreateAnimatedBookActor(book, r0, darkMode);
        actor.SetOpenProgress(1.0);
        actor.Root.Opacity = 0;
        actor.RootTransform.TranslateX = r2.Left - r0.Left;
        actor.RootTransform.TranslateY = r2.Top - r0.Top;
        double s2 = r2.Width / r0.Width;
        double s1 = r1.Width / r0.Width;
        actor.RootTransform.ScaleX = s2;
        actor.RootTransform.ScaleY = s2;

        Canvas.SetLeft(actor.Root, r0.Left);
        Canvas.SetTop(actor.Root, r0.Top);
        fxOverlay.Children.Add(actor.Root);

        try
        {
            const double enterDur = 240;
            const double closeDelay = 190;
            const double closeDur = 400;
            const double backDelay = closeDelay + closeDur * 0.62;
            const double backSpringMs = 430;
            const double totalMs = backDelay + 440;

            await RunFrameLoopAsync(totalMs, elapsed =>
            {
                // 1. Backdrop fades away
                double bT = Math.Clamp(elapsed / 260.0, 0.0, 1.0);
                backdrop.Opacity = 0.94 * (1.0 - EaseOutQuad(bT));

                // 2. Open book fades in & settles from r2 -> r1
                double inT = Math.Clamp(elapsed / enterDur, 0.0, 1.0);
                double inE = EvaluateCubicBezier(inT, 0.2, 0.7, 0.2, 1.0);
                actor.Root.Opacity = Math.Min(1.0, inT * 1.35);

                double curLeft = Lerp(r2.Left, r1.Left, inE);
                double curTop = Lerp(r2.Top, r1.Top, inE);
                double curScale = Lerp(s2, s1, inE);

                // 3. Lid closes (180 -> 0 deg)
                if (elapsed >= closeDelay)
                {
                    double cT = Math.Clamp((elapsed - closeDelay) / closeDur, 0.0, 1.0);
                    double cE = EvaluateCubicBezier(cT, 0.45, 0.05, 0.2, 1.0);
                    actor.SetOpenProgress(1.0 - cE);
                }

                // 4. Closed book springs back into shelf slot r0
                if (elapsed >= backDelay)
                {
                    double bP = EvaluateSpring((elapsed - backDelay) / 1000.0, bounce: 0.07, responseMs: backSpringMs);
                    curLeft = Lerp(r1.Left, r0.Left, bP);
                    curTop = Lerp(r1.Top, r0.Top, bP);
                    curScale = Lerp(s1, 1.0, bP);
                }

                actor.RootTransform.TranslateX = curLeft - r0.Left;
                actor.RootTransform.TranslateY = curTop - r0.Top;
                actor.RootTransform.ScaleX = curScale;
                actor.RootTransform.ScaleY = curScale;

                // 5. Header reveals
                if (elapsed >= 180)
                {
                    double hT = Math.Clamp((elapsed - 180) / 300.0, 0.0, 1.0);
                    double hE = EvaluateCubicBezier(hT, 0.2, 0.7, 0.2, 1.0);
                    headerElement.Opacity = hE;
                    headerTf.TranslateY = Lerp(-5, 0, hE);
                }

                // 6. Sibling books stagger in
                for (int i = 0; i < otherTransforms.Count; i++)
                {
                    double d = backDelay + Math.Min(i, 8) * 24;
                    if (elapsed >= d)
                    {
                        double oT = Math.Clamp((elapsed - d) / 300.0, 0.0, 1.0);
                        double oE = EvaluateCubicBezier(oT, 0.2, 0.7, 0.2, 1.0);
                        otherTransforms[i].Element.Opacity = oE;
                        otherTransforms[i].Transform.TranslateY = Lerp(8, 0, oE);
                    }
                }
            }, ct);
        }
        finally
        {
            targetCover.Opacity = 1;
            headerElement.Opacity = 1;
            headerTf.TranslateY = 0;
            foreach (var (el, tf) in otherTransforms)
            {
                el.Opacity = 1;
                tf.TranslateY = 0;
            }

            if (_activeCts == cts)
            {
                fxOverlay.Children.Clear();
                fxOverlay.Visibility = Visibility.Collapsed;
                _activeCts = null;
            }
            cts.Dispose();
        }
    }

    /// <summary>
    /// Subtle staggered entrance fade-up for grid items (skipped when Windows animations are disabled).
    /// </summary>
    public static void AnimateGridEntrance(IReadOnlyList<UIElement> items)
    {
        if (!AnimationsEnabled || items.Count == 0) return;

        var tracked = new List<(UIElement Element, CompositeTransform Transform)>(Math.Min(items.Count, 16));
        int count = Math.Min(items.Count, 16);
        for (int i = 0; i < count; i++)
        {
            UIElement el = items[i];
            el.Opacity = 0;
            var tf = EnsureCompositeTransform(el);
            tf.TranslateY = 9;
            tracked.Add((el, tf));
        }

        double totalMs = 280 + (count - 1) * 16;
        _ = RunEntranceAsync(tracked, totalMs);
    }

    private static async Task RunEntranceAsync(
        List<(UIElement Element, CompositeTransform Transform)> tracked,
        double totalMs)
    {
        try
        {
            await RunFrameLoopAsync(totalMs, elapsed =>
            {
                for (int i = 0; i < tracked.Count; i++)
                {
                    double delay = i * 16.0;
                    if (elapsed < delay) continue;
                    double t = Math.Clamp((elapsed - delay) / 260.0, 0.0, 1.0);
                    double e = EvaluateCubicBezier(t, 0.2, 0.7, 0.3, 1.0);
                    tracked[i].Element.Opacity = e;
                    tracked[i].Transform.TranslateY = Lerp(9, 0, e);
                }
            }, CancellationToken.None);
        }
        finally
        {
            foreach (var (el, tf) in tracked)
            {
                el.Opacity = 1;
                tf.TranslateY = 0;
            }
        }
    }

    // ---------- 3D Animated Book Actor ----------

    private sealed class AnimatedBookActor
    {
        public required Grid Root { get; init; }
        public required CompositeTransform RootTransform { get; init; }
        public required PlaneProjection LidProjection { get; init; }
        public required UIElement FrontFace { get; init; }
        public required UIElement InnerLeftPage { get; init; }
        public required UIElement LeftShadow { get; init; }
        public required UIElement RightGutterShade { get; init; }

        public void SetOpenProgress(double progress)
        {
            double p = Math.Clamp(progress, 0.0, 1.0);
            double deg = p * 180.0;
            LidProjection.RotationY = deg;

            bool pastMid = deg >= 90.0;
            FrontFace.Visibility = pastMid ? Visibility.Collapsed : Visibility.Visible;
            InnerLeftPage.Visibility = pastMid ? Visibility.Visible : Visibility.Collapsed;

            // Left page table shadow appears smoothly in final 35% of opening
            double shT = Math.Clamp((p - 0.65) / 0.35, 0.0, 1.0);
            LeftShadow.Opacity = shT;

            // Spine gutter crease shadow strengthens as book opens
            RightGutterShade.Opacity = Math.Clamp(p * 1.2, 0.0, 1.0);
        }
    }

    private static AnimatedBookActor CreateAnimatedBookActor(BookEntry book, Rect r0, bool darkMode)
    {
        double w = r0.Width;
        double h = r0.Height;
        BookCoverColor palette = BookCoverPalette.Resolve(book.ColorKey);
        UiColor pageBg = HomeThemePalette.Page(darkMode);
        UiColor pageEdge = HomeThemePalette.PageEdge(darkMode);

        var rootTf = new CompositeTransform();
        var root = new Grid
        {
            Width = w,
            Height = h,
            RenderTransformOrigin = new Point(0, 0),
            RenderTransform = rootTf,
            IsHitTestVisible = false
        };

        // Soft shadow beneath left half when opened
        var leftShadow = new Border
        {
            Width = w,
            Height = h,
            Margin = new Thickness(-w + 4, 14, 0, -10),
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(12, 4, 4, 12),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(darkMode ? (byte)130 : (byte)55, 0, 0, 0)),
            Opacity = 0
        };
        root.Children.Add(leftShadow);

        // Soft shadow beneath right half
        var rightShadow = new Border
        {
            Margin = new Thickness(4, 14, -4, -10),
            CornerRadius = new CornerRadius(4, 12, 12, 4),
            Background = HomeThemePalette.Brush(UiColor.FromArgb(darkMode ? (byte)130 : (byte)55, 0, 0, 0))
        };
        root.Children.Add(rightShadow);

        // Right half: Back cover + right cream dotted page
        var backBrush = new LinearGradientBrush
        {
            StartPoint = new Point(0.15, 0),
            EndPoint = new Point(0.85, 1)
        };
        backBrush.GradientStops.Add(new GradientStop { Color = HomeThemePalette.Mix(palette.LightColor, palette.DarkColor, 0.75), Offset = 0 });
        backBrush.GradientStops.Add(new GradientStop { Color = palette.DarkColor, Offset = 1 });

        var backCover = new Border
        {
            CornerRadius = new CornerRadius(4, 12, 12, 4),
            Background = backBrush,
            Padding = new Thickness(0, 5, 6, 5)
        };

        var rightPageGrid = new Grid();
        var rightPage = new Border
        {
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Background = HomeThemePalette.Brush(pageBg),
            BorderThickness = new Thickness(0, 0.5, 1, 0.5),
            BorderBrush = HomeThemePalette.Brush(pageEdge)
        };
        rightPageGrid.Children.Add(rightPage);
        rightPageGrid.Children.Add(CreateSubtleDotOverlay(w - 6, h - 10, pageEdge));

        // Spine gutter shadow on left edge of right page
        var rightGutter = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Max(14, w * 0.14),
            Opacity = 0,
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops =
                {
                    new GradientStop { Color = UiColor.FromArgb(88, 0, 0, 0), Offset = 0 },
                    new GradientStop { Color = UiColor.FromArgb(24, 0, 0, 0), Offset = 0.45 },
                    new GradientStop { Color = UiColor.FromArgb(0, 0, 0, 0), Offset = 1 }
                }
            }
        };
        rightPageGrid.Children.Add(rightGutter);
        backCover.Child = rightPageGrid;
        root.Children.Add(backCover);

        // Hinged Front Lid (rotates around left spine edge CenterOfRotationX = 0)
        var lidProjection = new PlaneProjection
        {
            CenterOfRotationX = 0.0,
            CenterOfRotationY = 0.5,
            RotationY = 0.0
        };
        var lidGrid = new Grid
        {
            Width = w,
            Height = h,
            Projection = lidProjection
        };

        // Front side of lid: exact tactile book cover
        var frontCover = new BookCoverControl
        {
            Width = w,
            Height = h,
            BookName = book.Name,
            ColorKey = book.ColorKey,
            IsDarkMode = darkMode,
            IsInteractive = false,
            EnforceAspectRatio = false
        };
        lidGrid.Children.Add(frontCover);

        // Back side of lid (revealed past 90 deg): inner cover + left dotted page
        var innerLeftContainer = new Border
        {
            CornerRadius = new CornerRadius(4, 12, 12, 4),
            Background = backBrush,
            Padding = new Thickness(0, 5, 6, 5),
            Visibility = Visibility.Collapsed
        };

        var leftPageGrid = new Grid();
        leftPageGrid.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(0, 6, 6, 0),
            Background = HomeThemePalette.Brush(pageBg),
            BorderThickness = new Thickness(0, 0.5, 1, 0.5),
            BorderBrush = HomeThemePalette.Brush(pageEdge)
        });
        leftPageGrid.Children.Add(CreateSubtleDotOverlay(w - 6, h - 10, pageEdge));
        // Gutter shadow sits at local x=0 (which maps to the center spine crease when rotated 180 deg!)
        leftPageGrid.Children.Add(new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            Width = Math.Max(14, w * 0.14),
            Background = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0),
                GradientStops =
                {
                    new GradientStop { Color = UiColor.FromArgb(95, 0, 0, 0), Offset = 0 },
                    new GradientStop { Color = UiColor.FromArgb(28, 0, 0, 0), Offset = 0.45 },
                    new GradientStop { Color = UiColor.FromArgb(0, 0, 0, 0), Offset = 1 }
                }
            }
        });
        innerLeftContainer.Child = leftPageGrid;
        lidGrid.Children.Add(innerLeftContainer);

        root.Children.Add(lidGrid);

        return new AnimatedBookActor
        {
            Root = root,
            RootTransform = rootTf,
            LidProjection = lidProjection,
            FrontFace = frontCover,
            InnerLeftPage = innerLeftContainer,
            LeftShadow = leftShadow,
            RightGutterShade = rightGutter
        };
    }

    private static Microsoft.UI.Xaml.Shapes.Path CreateSubtleDotOverlay(double w, double h, UiColor dotColor)
    {
        var group = new GeometryGroup();
        double step = 12.0;
        for (double y = step; y < h - 4; y += step)
        {
            for (double x = step; x < w - 4; x += step)
            {
                group.Children.Add(new EllipseGeometry
                {
                    Center = new Point(x, y),
                    RadiusX = 0.75,
                    RadiusY = 0.75
                });
            }
        }

        return new Microsoft.UI.Xaml.Shapes.Path
        {
            Data = group,
            Fill = HomeThemePalette.Brush(HomeThemePalette.WithAlpha(dotColor, 145)),
            IsHitTestVisible = false
        };
    }

    // ---------- Geometry & Easing Helpers ----------

    private static Rect GetRectRelativeTo(UIElement element, UIElement reference)
    {
        try
        {
            GeneralTransform gt = element.TransformToVisual(reference);
            Point topLeft = gt.TransformPoint(new Point(0, 0));
            if (element is FrameworkElement fe)
                return new Rect(topLeft.X, topLeft.Y, fe.ActualWidth, fe.ActualHeight);
            return new Rect(topLeft.X, topLeft.Y, 0, 0);
        }
        catch
        {
            return new Rect(0, 0, 0, 0);
        }
    }

    private static Rect ComputeStageRect(Rect r0, double hostW, double hostH)
    {
        double aspect = r0.Height / Math.Max(1.0, r0.Width);
        double maxWByH = Math.Max(120.0, (hostH - 180.0) / aspect);
        double w = Math.Min(r0.Width * 1.28, Math.Min(hostW * 0.42, maxWByH));
        double h = w * aspect;
        return new Rect(
            hostW * 0.5 - w * 0.04,
            Math.Max(96.0, (hostH - h) * 0.5),
            w,
            h);
    }

    private static Rect ComputeGrownRect(Rect r, double k)
        => new(r.Left, r.Top + r.Height * (1.0 - k) * 0.5, r.Width * k, r.Height * k);

    private static CompositeTransform EnsureCompositeTransform(UIElement element)
    {
        if (element.RenderTransform is CompositeTransform ct)
            return ct;
        var created = new CompositeTransform();
        element.RenderTransform = created;
        return created;
    }

    private static Task RunFrameLoopAsync(double durationMs, Action<double> onTick, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        var sw = Stopwatch.StartNew();

        void OnRender(object? sender, object args)
        {
            if (ct.IsCancellationRequested)
            {
                CompositionTarget.Rendering -= OnRender;
                tcs.TrySetResult(false);
                return;
            }

            double elapsed = sw.Elapsed.TotalMilliseconds;
            if (elapsed >= durationMs)
            {
                onTick(durationMs);
                CompositionTarget.Rendering -= OnRender;
                tcs.TrySetResult(true);
            }
            else
            {
                onTick(elapsed);
            }
        }

        CompositionTarget.Rendering += OnRender;
        return tcs.Task;
    }

    private static double Lerp(double a, double b, double t) => a + (b - a) * t;

    private static double EaseOutQuad(double t) => 1.0 - (1.0 - t) * (1.0 - t);

    /// <summary>Matches NoteApp's spring(bounce, ms) analytical response curve.</summary>
    private static double EvaluateSpring(double tSec, double bounce, double responseMs)
    {
        if (tSec <= 0) return 0;
        double w = 2.0 * Math.PI / (responseMs / 1000.0);
        double z = Math.Clamp(1.0 - bounce, 0.05, 1.0);
        if (z >= 0.9999)
            return 1.0 - Math.Exp(-w * tSec) * (1.0 + w * tSec);
        double wd = w * Math.Sqrt(Math.Max(1e-9, 1.0 - z * z));
        return 1.0 - Math.Exp(-z * w * tSec) * (Math.Cos(wd * tSec) + (z * w / wd) * Math.Sin(wd * tSec));
    }

    /// <summary>Evaluates CSS cubic-bezier(x1, y1, x2, y2) at normalized time t in [0..1].</summary>
    private static double EvaluateCubicBezier(double t, double x1, double y1, double x2, double y2)
    {
        if (t <= 0) return 0;
        if (t >= 1) return 1;

        static double Sample(double u, double p1, double p2)
            => ((1.0 - 3.0 * p2 + 3.0 * p1) * u + (3.0 * p2 - 6.0 * p1)) * u * u + 3.0 * p1 * u;

        static double Deriv(double u, double p1, double p2)
            => (3.0 * (1.0 - 3.0 * p2 + 3.0 * p1) * u + 2.0 * (3.0 * p2 - 6.0 * p1)) * u + 3.0 * p1;

        double u = t;
        for (int i = 0; i < 6; i++)
        {
            double err = Sample(u, x1, x2) - t;
            if (Math.Abs(err) < 1e-5) break;
            double d = Deriv(u, x1, x2);
            if (Math.Abs(d) < 1e-6) break;
            u = Math.Clamp(u - err / d, 0.0, 1.0);
        }

        return Sample(u, y1, y2);
    }
}
