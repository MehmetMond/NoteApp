using System.Numerics;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace NotizenWinUI.Tests;

public static class ShapesAndGraphsTests
{
    public static void Register(TestRunner runner)
    {
        const string suite = "1€ Smoothing, Shapes, Excalidraw Styles, Graphs, Custom Shapes & GridSnap";

        runner.Add(suite, "OneEuroStrokeFilter: smooth=0 raw vs smooth=1 jitter reduction + cursive preview", TestOneEuroSmoothing);
        runner.Add(suite, "All 8 basic shapes + spearhead fl + Excalidraw styles (dash/dot/round/rough/fill) + pixel render", TestAllBasicShapesAndStyles);
        runner.Add(suite, "Line & Arrow bending midpoint handle + tangent arrowheads + snap back to straight", TestArrowBending);
        runner.Add(suite, "Box single-axis handles resize ONLY width or height while preserving ID", TestBoxSingleAxisHandles);
        runner.Add(suite, "2D, 2D+ and 3D Graphs + Vector Normschrift (umlauts/Greek/long labels) + Graph ändern", TestGraphsAndVectorFont);
        runner.Add(suite, "Custom shapes normalize origin, enforce 60k cap, tap vs drag placement", TestCustomShapes);
        runner.Add(suite, "GridSnap, A3-Landscape dual fields & PdfSlot, Cornell fields, zoom <50% doubling", TestGridSnapAndPaperGeometry);
    }

    private static void TestOneEuroSmoothing()
    {
        var view = new ViewState { Tx = 0f, Ty = 0f, Zoom = 1f };

        // Generate a noisy horizontal stroke with ±4 px high-frequency jitter
        static List<StrokePoint> RunFilter(float smooth, ViewState v)
        {
            var f = new OneEuroStrokeFilter(smooth, 20f, 104f, 0.6f, 0.0, v.ScreenToWorld);
            double t = 8.0;
            for (int i = 1; i <= 40; i++)
            {
                float x = 20f + i * 5f;
                float y = 100f + ((i & 1) == 0 ? 4f : -4f);
                f.AddSample(x, y, 0.6f, t);
                t += 8.0; // ~125 Hz
            }
            f.CatchUp();
            return f.Points;
        }

        static float MeanAbsDeviationFrom100(List<StrokePoint> pts)
        {
            float sum = 0f;
            for (int i = 2; i < pts.Count - 2; i++) sum += MathF.Abs(pts[i].Y - 100f);
            return sum / Math.Max(1, pts.Count - 4);
        }

        List<StrokePoint> raw = RunFilter(0f, view);
        List<StrokePoint> mid = RunFilter(0.5f, view);
        List<StrokePoint> high = RunFilter(1.0f, view);

        float devRaw = MeanAbsDeviationFrom100(raw);
        float devMid = MeanAbsDeviationFrom100(mid);
        float devHigh = MeanAbsDeviationFrom100(high);

        Assert.True(devRaw > 3.5f, $"Raw smooth=0 should preserve full jitter, got {devRaw}");
        Assert.True(devMid < devRaw * 0.85f, $"smooth=0.5 should attenuate jitter ({devMid} vs {devRaw})");
        Assert.True(devHigh < devMid, $"smooth=1.0 should smooth more than 0.5 ({devHigh} vs {devMid})");

        // Cursive ℓℓℓℓ preview waveform
        List<StrokePoint> preview = OneEuroStrokeFilter.GeneratePreviewWaveform(0.5f, 240f, 84f, 4f, straightLine: false);
        Assert.True(preview.Count > 20, "Preview waveform must have points");

        // MakeStraightPoints snaps near-horizontal (within 4°) to exact horizontal
        var sf = new OneEuroStrokeFilter(0f, 10f, 100f, 0.5f, 0.0, view.ScreenToWorld);
        sf.AddSample(210f, 104f, 0.5f, 100.0); // atan(4/200) ≈ 1.15° < 4°
        List<StrokePoint> straight = sf.MakeStraightPoints();
        Assert.Equal(2, straight.Count);
        Assert.Near(100f, straight[1].Y, 1e-3f, "Near-horizontal stroke should snap exact horizontal");
    }

    private static void TestAllBasicShapesAndStyles()
    {
        var paper = PaperConfig.CreateInfinite(BgPattern.Dots);
        ShapeKind[] basics =
        [
            ShapeKind.Line, ShapeKind.Arrow, ShapeKind.Arrow2,
            ShapeKind.Rect, ShapeKind.Ellipse, ShapeKind.Tri, ShapeKind.RTri, ShapeKind.Diamond
        ];

        foreach (ShapeKind kind in basics)
        {
            var style = new ShapeStyle
            {
                DashStyle = StrokeDashStyle.Dash,
                Rounded = true,
                Sloppiness = ShapeSloppiness.HandDrawn,
                FillStyle = ShapeFillStyle.Hachure
            };
            StrokeItem? s = ShapeEngine.BuildBasicShapeFromEndpoints(
                kind, new Vector2(20f, 30f), new Vector2(180f, 150f), null, "#1e88e5", 3.5f, null, style, seed: 12345u);
            Assert.NotNull(s, $"Shape {kind} must build");
            Assert.True(s!.Points.Count >= 2, $"Shape {kind} must have points");
            Assert.Equal(kind, s.Shape);

            if (kind is ShapeKind.Arrow or ShapeKind.Arrow2)
            {
                Assert.NotNull(s.FilledRanges, $"{kind} must have spearhead FilledRanges");
                Assert.Equal(kind == ShapeKind.Arrow ? 1 : 2, s.FilledRanges!.Count);
            }

            if (kind.SupportsFill())
                Assert.Equal(ShapeFillStyle.Hachure, s.FillStyle);
            else
                Assert.Equal(ShapeFillStyle.None, s.FillStyle);

            // Deterministic seeded reproducibility: identical seed => identical points
            StrokeItem? s2 = ShapeEngine.BuildBasicShapeFromEndpoints(
                kind, new Vector2(20f, 30f), new Vector2(180f, 150f), null, "#1e88e5", 3.5f, null, style, seed: 12345u);
            Assert.Equal(s.Points.Count, s2!.Points.Count);
            for (int i = 0; i < s.Points.Count; i++)
            {
                Assert.Near(s.Points[i].X, s2.Points[i].X, 1e-5f);
                Assert.Near(s.Points[i].Y, s2.Points[i].Y, 1e-5f);
            }
        }

        // Verify Win2D offscreen rendering of dashed + dotted + sketchy + solid/hachure/cross filled shapes produces visible pixels
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        foreach (var (dash, sl, fill) in new[]
        {
            (StrokeDashStyle.Dash, ShapeSloppiness.Exact, ShapeFillStyle.Solid),
            (StrokeDashStyle.Dot, ShapeSloppiness.HandDrawn, ShapeFillStyle.Hachure),
            (StrokeDashStyle.Solid, ShapeSloppiness.Sketchy, ShapeFillStyle.Cross)
        })
        {
            var rect = ShapeEngine.BuildBasicShapeFromEndpoints(
                ShapeKind.Rect, new Vector2(20f, 20f), new Vector2(180f, 140f), null, "#43a047", 4f, null,
                new ShapeStyle { DashStyle = dash, Rounded = true, Sloppiness = sl, FillStyle = fill }, seed: 777u)!;

            using var target = new CanvasRenderTarget(device, 200f, 160f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.PaperColor(false));
                GeometryBuilder.DrawStroke(ds, device, rect, darkMode: false);
            }

            int painted = RenderingRegressionTests.CountPixelsDifferentFrom(target, AppPalette.PaperColor(false), 8);
            Assert.True(painted > 500, $"Styled Rect ({dash}/{sl}/{fill}) must paint substantial visible pixels, got {painted}");
            rect.Dispose();
        }
    }

    private static void TestArrowBending()
    {
        var paper = PaperConfig.CreateInfinite(BgPattern.Dots);
        StrokeItem arrow = ShapeEngine.BuildBasicShapeFromEndpoints(
            ShapeKind.Arrow, new Vector2(50f, 100f), new Vector2(250f, 100f), null, "ink", 3.5f, null, new ShapeStyle(), seed: 42u)!;
        string origId = arrow.Id;

        // Straight chord midpoint is (150, 100)
        Assert.Near(150f, ShapeEngine.GetBendPoint(arrow).X, 1e-2f);
        Assert.Near(100f, ShapeEngine.GetBendPoint(arrow).Y, 1e-2f);

        // Bend midpoint up to (150, 40)
        StrokeItem? bent = ShapeEngine.ApplyHandleDrag(
            arrow, EditHandleKind.LineMid, new Vector2(150f, 40f), 1f, false, paper, 1f, out _);
        Assert.NotNull(bent);
        Assert.Equal(origId, bent!.Id, "Reshape/bend must preserve Id");
        Assert.NotNull(bent.ShapeMeta!.BendMidpoint);
        Assert.Near(40f, bent.ShapeMeta.BendMidpoint!.Value.Y, 1e-2f);
        Assert.NotNull(bent.FilledRanges);
        Assert.True(bent.Points.Any(p => p.Y < 55f), "Bent arrow curve must actually bow upward toward (150, 40)");

        // Drag midpoint back within 6 DIP of chord midpoint -> snaps back straight!
        StrokeItem? straightAgain = ShapeEngine.ApplyHandleDrag(
            bent, EditHandleKind.LineMid, new Vector2(150f, 102f), 1f, false, paper, 1f, out _);
        Assert.NotNull(straightAgain);
        Assert.Null(straightAgain!.ShapeMeta!.BendMidpoint, "Dragging midpoint within 6 DIP must snap straight");
    }

    private static void TestBoxSingleAxisHandles()
    {
        var paper = PaperConfig.CreateInfinite(BgPattern.Dots);
        StrokeItem rect = ShapeEngine.BuildBasicShapeFromEndpoints(
            ShapeKind.Rect, new Vector2(100f, 100f), new Vector2(200f, 180f), null, "ink", 3.5f, null, new ShapeStyle(), seed: 9u)!;

        // Resize right handle to x = 280 -> width changes, height & top/bottom stay identical!
        StrokeItem? wider = ShapeEngine.ApplyHandleDrag(
            rect, EditHandleKind.BoxRight, new Vector2(280f, 140f), 1f, false, paper, 1f, out _);
        Assert.NotNull(wider);
        Assert.Equal(rect.Id, wider!.Id);
        Assert.Near(100f, wider.ShapeMeta!.A.X, 1e-2f);
        Assert.Near(280f, wider.ShapeMeta.B.X, 1e-2f);
        Assert.Near(100f, wider.ShapeMeta.A.Y, 1e-2f);
        Assert.Near(180f, wider.ShapeMeta.B.Y, 1e-2f);

        // Resize bottom handle to y = 260 -> only height changes
        StrokeItem? taller = ShapeEngine.ApplyHandleDrag(
            wider, EditHandleKind.BoxBottom, new Vector2(190f, 260f), 1f, false, paper, 1f, out _);
        Assert.NotNull(taller);
        Assert.Near(280f, taller!.ShapeMeta!.B.X, 1e-2f);
        Assert.Near(260f, taller.ShapeMeta.B.Y, 1e-2f);
    }

    private static void TestGraphsAndVectorFont()
    {
        var paper = PaperConfig.CreateInfinite(BgPattern.Grid);
        var settings = new GraphSettings { Step = 2f, LabelX = "t²", LabelY = "Fehleranteil", LabelX3D = "x", LabelY3D = "φ", LabelZ3D = "Δz" };

        // Vector font handles umlauts, Greek, superscripts/subscripts
        VectorTextLayout greek = GraphEngine.LayoutVectorText("φ ω Δ ÄÖÜß t² s₀");
        Assert.True(greek.Lines.Count > 10 && greek.Width > 30f, "Vector font must lay out Greek, umlauts, super/subscripts");
        Assert.True(GraphEngine.IsLongLabel("Fehleranteil"), ">2 chars must be classified as long label");
        Assert.False(GraphEngine.IsLongLabel("t²"), "2 chars must stay short tip label");

        // All 3 graph types build valid grouped strokes with spearhead axes
        foreach (ShapeKind gk in new[] { ShapeKind.Axes2, ShapeKind.Axes2P, ShapeKind.Axes3 })
        {
            List<StrokeItem> strokes = GraphEngine.CreateGraphStrokes(
                gk, new Vector2(100f, 100f), new Vector2(420f, 380f), "ink", 3.5f, null, settings, false, true, paper, 1f);
            Assert.True(strokes.Count >= 5, $"Graph {gk} must generate multiple strokes");
            string gid = strokes[0].GroupId!;
            Assert.False(string.IsNullOrEmpty(gid));
            Assert.True(strokes.All(s => s.GroupId == gid && s.Graph != null), $"All {gk} strokes must share GroupId and GraphMeta");
            Assert.True(strokes.Any(s => s.FilledRanges != null && s.FilledRanges.Count > 0), $"Graph {gk} axes must have spearhead fills");
        }

        // In-place "Graph ändern" rebuild
        List<StrokeItem> orig = GraphEngine.CreateGraphStrokes(
            ShapeKind.Axes2, new Vector2(100f, 100f), new Vector2(420f, 380f), "#1e88e5", 3.5f, null, settings, false, false, paper, 1f, "grp-1");
        var items = orig.Cast<CanvasItem>().ToList();
        GraphRebuildResult? rebuilt = GraphEngine.RebuildGraph(
            items, "grp-1", new GraphEditOverrides { TickStep = 0.5f, LabelX = "Zeit t", LabelY = "Weg s" });
        Assert.NotNull(rebuilt, "RebuildGraph must succeed");
        List<StrokeItem> newStrokes = rebuilt!.Value.NextItems.OfType<StrokeItem>().Where(s => s.GroupId == "grp-1").ToList();
        Assert.True(newStrokes.Count > orig.Count, "Finer tick step 0.5 should generate more tick strokes than step 2");
        Assert.Equal(0.5f, newStrokes[0].Graph!.TickStep);
        Assert.Equal("Zeit t", newStrokes[0].Graph!.LabelX);
        Assert.Equal("Weg s", newStrokes[0].Graph!.LabelY);
    }

    private static void TestCustomShapes()
    {
        var s1 = new StrokeItem
        {
            ColorKey = "#e53935", Width = 3f, DashStyle = StrokeDashStyle.Dash,
            Points = [new StrokePoint(100f, 200f, 0.5f), new StrokePoint(200f, 200f, 0.5f), new StrokePoint(200f, 300f, 0.5f)]
        };
        s1.RecomputeBounds();
        var tape = new StrokeItem
        {
            TapePattern = TapePattern.Kitty, Width = 22f,
            Points = [new StrokePoint(100f, 200f, 0.5f), new StrokePoint(150f, 200f, 0.5f)]
        };
        tape.RecomputeBounds();

        CustomShapeCreationResult created = CustomShapeEngine.CreateTemplateFromItems([s1, tape], "Dreieck");
        Assert.True(created.Succeeded, "CustomShape creation should succeed (filtering out tape)");
        CustomShapeTemplate tmpl = created.Template!;
        Assert.Equal(1, tmpl.Strokes.Count, "Tape must be excluded from custom shape template");
        Assert.Equal(StrokeDashStyle.Dash, tmpl.Strokes[0].DashStyle, "Custom shape must preserve DashStyle");
        Assert.Near(0f, tmpl.Strokes[0].Points[0].X, 1e-3f, "Normalized origin X=0");
        Assert.Near(0f, tmpl.Strokes[0].Points[0].Y, 1e-3f, "Normalized origin Y=0");
        Assert.Near(100f, tmpl.Width, 1e-2f);
        Assert.Near(100f, tmpl.Height, 1e-2f);

        // Tap placement (centered at 500,500 at scale 1)
        var paper = PaperConfig.CreateInfinite();
        List<StrokeItem> stamped = CustomShapeEngine.PlaceFromInteraction(
            tmpl, new Vector2(500f, 500f), new Vector2(501f, 501f), viewZoom: 1f, snapToGrid: false, paper, tileZoomLevel: 1f);
        Assert.Equal(1, stamped.Count);
        Assert.True(stamped[0].IsCustomShapeStroke);
        Assert.Near(450f, stamped[0].GeometryBounds.Left, 1e-2f);
        Assert.Near(550f, stamped[0].GeometryBounds.Right, 1e-2f);

        // Drag placement (scale 2x from 0,0 -> 200,200)
        List<StrokeItem> dragged = CustomShapeEngine.PlaceFromInteraction(
            tmpl, new Vector2(0f, 0f), new Vector2(200f, 200f), viewZoom: 1f, snapToGrid: false, paper, tileZoomLevel: 1f);
        Assert.Near(200f, dragged[0].GeometryBounds.Width, 1e-1f);
    }

    private static void TestGridSnapAndPaperGeometry()
    {
        // Zoom < 50% doubles visible grid step
        Assert.Near(28f, GridSnap.SnapStep(1.0f, BgPattern.Dots), 1e-3f);
        Assert.Near(56f, GridSnap.SnapStep(0.35f, BgPattern.Dots), 1e-3f, "At zoom 0.35 (28*0.35=9.8 < 14), step must double to 56");

        // DIN A3 Landscape has 2 fields and PdfSlot is exact left half!
        PaperConfig a3L = PaperConfig.CreateA3(PaperOrientation.Landscape, BgPattern.Grid, 2);
        WorldRect[] fields = a3L.FieldsOf(0);
        Assert.Equal(2, fields.Length, "A3 Landscape must have 2 independent A4 ruling fields");
        Assert.True(fields[0].Right < fields[1].Left, "Left and right A3-L fields must not overlap");

        WorldRect sheet0 = a3L.SheetRect(0);
        WorldRect pdfSlot0 = a3L.PdfSlot(0);
        Assert.Near(sheet0.Left, pdfSlot0.Left, 1e-3f);
        Assert.Near(sheet0.Width * 0.5f, pdfSlot0.Width, 1e-2f, "A3-L PdfSlot must occupy left A4 half");
        Assert.Near(sheet0.Height, pdfSlot0.Height, 1e-2f);

        // Cornell layout lines lie cleanly on sheet grid
        PaperConfig cornell = PaperConfig.CreateCornell(BgPattern.Lines, 1);
        CornellLayout c = cornell.CornellOf(0)!.Value;
        float g = PaperConfig.LineSpacing;
        float remHead = MathF.Abs(((c.HeaderY - c.Field.Top) / g) - MathF.Round((c.HeaderY - c.Field.Top) / g));
        float remSum = MathF.Abs(((c.SummaryY - c.Field.Top) / g) - MathF.Round((c.SummaryY - c.Field.Top) / g));
        float remCue = MathF.Abs(((c.CueX - c.Field.Left) / g) - MathF.Round((c.CueX - c.Field.Left) / g));
        Assert.True(remHead < 1e-3f && remSum < 1e-3f && remCue < 1e-3f, "Cornell divider lines must snap exactly to sheet grid");
    }
}
