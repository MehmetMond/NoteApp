using System.Diagnostics;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace NotizenWinUI.Tests;

public static class SmoothnessAndPerfTests
{
    public static void Register(TestRunner runner)
    {
        const string suite = "120Hz Smoothness, Pinch-Zoom Perf & Fractional DPI Seam Audit";

        runner.Add(suite, "Incremental 500-point live pen stroke stays < 2.0 ms/step on GPU", TestIncrementalLiveStrokePerf);
        runner.Add(suite, "Pinch-zoom (maxNewTiles=0) with 500+ strokes + Overview fallback stays < 2.0 ms/frame & zero black pixels", TestPinchZoom500StrokesPerf);
        runner.Add(suite, "Fractional DPI tile compositing (125%, 150%, 200%) has zero seam gaps or black lines under subpixel pan", TestFractionalDpiZeroSeams);
    }

    private static void TestIncrementalLiveStrokePerf()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        const float wDip = 960f;
        const float hDip = 600f;
        const float dpi = 192f; // Surface Pro 11 200% scale

        var view = new ViewState { Tx = 0f, Ty = 0f, Zoom = 1f };
        var filter = new OneEuroStrokeFilter(0.5f, 40f, 300f, 0.55f, 0.0, view.ScreenToWorld);

        using var sceneCache = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        using var liveLayer = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
        using var frameTarget = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

        using (CanvasDrawingSession sds = sceneCache.CreateDrawingSession())
            sds.Clear(AppPalette.PaperColor(false));
        using (CanvasDrawingSession lds = liveLayer.CreateDrawingSession())
            lds.Clear(Color.FromArgb(0, 0, 0, 0));

        // Warm up D2D pipeline with one dummy frame
        using (CanvasDrawingSession fds = frameTarget.CreateDrawingSession())
        {
            fds.DrawImage(sceneCache);
            fds.DrawImage(liveLayer);
        }

        Color inkColor = AppPalette.ResolveColor("ink", dark: false);
        int drawnCount = 1;
        var sw = Stopwatch.StartNew();
        const int totalSteps = 500;

        for (int i = 1; i <= totalSteps; i++)
        {
            float sx = 40f + i * 1.7f;
            float sy = 300f + MathF.Sin(i * 0.08f) * 90f;
            float p = 0.45f + 0.35f * MathF.Sin(i * 0.05f);
            filter.AddSample(sx, sy, p, i * 4.0); // 250 Hz Surface Pen cadence

            List<StrokePoint> pts = filter.Points;
            if (pts.Count > drawnCount)
            {
                // Draw ONLY newly added segment(s) onto incremental liveLayer (O(1) per sample)
                int segStart = Math.Max(0, drawnCount - 1);
                using (CanvasDrawingSession lds = liveLayer.CreateDrawingSession())
                {
                    lds.Transform = view.GetWorldToScreenMatrix();
                    using CanvasStrokeStyle style = new() { StartCap = CanvasCapStyle.Round, EndCap = CanvasCapStyle.Round, LineJoin = CanvasLineJoin.Round };
                    for (int k = segStart; k < pts.Count - 1; k++)
                    {
                        StrokePoint a = pts[k];
                        StrokePoint b = pts[k + 1];
                        float w = 3.5f * (0.45f + 0.55f * ((a.Pressure + b.Pressure) * 0.5f));
                        lds.DrawLine(a.Position, b.Position, inkColor, w, style);
                    }
                }
                drawnCount = pts.Count;
            }

            // Composite cached scene + incremental live layer (2 GPU blits, O(1))
            using (CanvasDrawingSession fds = frameTarget.CreateDrawingSession())
            {
                fds.DrawImage(sceneCache);
                fds.DrawImage(liveLayer);
            }
        }

        sw.Stop();
        double avgMs = sw.Elapsed.TotalMilliseconds / totalSteps;
        int painted = RenderingRegressionTests.CountPixelsDifferentFrom(frameTarget, AppPalette.PaperColor(false), 12);

        Assert.True(painted > 1500, $"500-point live stroke must paint substantial visible pixels, got {painted}");
        Assert.True(avgMs < 2.0, $"Incremental 500-point live stroke avg {avgMs:F3} ms/step exceeded 2.0 ms budget!");
    }

    private static void TestPinchZoom500StrokesPerf()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        const float wDip = 900f;
        const float hDip = 600f;
        const float dpi = 144f; // 150% DPI

        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateInfinite(BgPattern.Dots),
            DarkMode = false
        };
        List<StrokeItem> strokes = StressTestGenerator.GenerateStrokes(500, doc.Paper, seed: 42);
        doc.Commit(doc.AppendItems(strokes));
        doc.View.Tx = 0f;
        doc.View.Ty = 0f;
        doc.View.Zoom = 1.0f;

        using var bg = new BackgroundRenderer();
        using var tiles = new TileCache();
        using var overview = new OverviewCache();
        using var target = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

        // Build overview & warm initial tiles at zoom 1.0
        overview.RebuildNow(device, doc, tiles.CreateOverviewPainter(doc, null));
        Assert.True(overview.CanDrawFor(doc), "OverviewCache must be ready before pinch-zoom");

        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(AppPalette.DeskColor(false));
            tiles.DrawScene(ds, device, doc, bg, null, overview, wDip, hDip, dpi, maxNewTilesPerFrame: 32, out _);
        }

        // Simulate 24 continuous pinch-zoom frames (1.0 -> 2.4 -> 0.45) with maxNewTilesPerFrame = 0
        float[] zooms =
        [
            1.08f, 1.18f, 1.30f, 1.45f, 1.62f, 1.80f, 2.00f, 2.20f, 2.40f,
            2.15f, 1.90f, 1.65f, 1.40f, 1.15f, 0.95f, 0.80f, 0.68f, 0.58f, 0.50f, 0.45f,
            0.55f, 0.72f, 0.90f, 1.00f
        ];

        // Warm 1 pinch frame before timing
        doc.View.ZoomAt(wDip * 0.5f, hDip * 0.5f, 1.05f);
        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(AppPalette.DeskColor(false));
            tiles.DrawScene(ds, device, doc, bg, null, overview, wDip, hDip, dpi, maxNewTilesPerFrame: 0, out _);
        }

        var sw = Stopwatch.StartNew();
        for (int i = 0; i < zooms.Length; i++)
        {
            doc.View.ZoomAt(wDip * 0.5f, hDip * 0.5f, zooms[i]);
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.DeskColor(false));
                tiles.DrawScene(ds, device, doc, bg, null, overview, wDip, hDip, dpi, maxNewTilesPerFrame: 0, out _);
            }
        }
        sw.Stop();

        double avgMs = sw.Elapsed.TotalMilliseconds / zooms.Length;

        // Verify zero solid-black #000000 pixels across the entire viewport and non-blank content
        byte[] bytes = target.GetPixelBytes();
        int blackPixels = 0;
        int nonPaperPixels = 0;
        Color paper = AppPalette.PaperColor(false);
        for (int i = 0; i < bytes.Length; i += 4)
        {
            byte b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
            if (r == 0 && g == 0 && b == 0) blackPixels++;
            if (Math.Abs(r - paper.R) > 10 || Math.Abs(g - paper.G) > 10 || Math.Abs(b - paper.B) > 10)
                nonPaperPixels++;
        }

        Assert.Equal(0, blackPixels, $"Pinch-zoom frame must have ZERO #000000 black pixels, found {blackPixels}");
        Assert.True(nonPaperPixels > 500, $"Pinch-zoom frame must show strokes/dots (not blank), found {nonPaperPixels} non-paper px");
        Assert.True(avgMs < 2.0, $"Pinch-zoom (maxNewTiles=0, 500 strokes) avg {avgMs:F3} ms/frame exceeded 2.0 ms budget!");

        doc.DisposeAllGeometries();
    }

    private static void TestFractionalDpiZeroSeams()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        // Test 125% (120 DPI), 150% (144 DPI), and 200% (192 DPI) with fractional pan offsets crossing tile boundaries!
        float[] dpis = [120f, 144f, 192f];
        Vector2[] panOffsets = [new(-13.37f, -27.83f), new(128.4f, 64.6f), new(-255.7f, -191.2f)];

        foreach (float dpi in dpis)
        {
            foreach (bool dark in new[] { false, true })
            {
                var doc = new DocumentState
                {
                    Paper = PaperConfig.CreateInfinite(BgPattern.Blank),
                    DarkMode = dark
                };
                using var bg = new BackgroundRenderer();
                using var tiles = new TileCache();
                const float wDip = 640f;
                const float hDip = 480f;
                using var target = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

                Color expectedPaper = AppPalette.PaperColor(dark);

                foreach (Vector2 pan in panOffsets)
                {
                    doc.View.Tx = pan.X;
                    doc.View.Ty = pan.Y;
                    doc.View.Zoom = 1.0f;

                    // Deliberately clear target to bright magenta first: ANY 1px tile seam gap will immediately leak magenta!
                    using (CanvasDrawingSession ds = target.CreateDrawingSession())
                    {
                        ds.Clear(Color.FromArgb(255, 255, 0, 255));
                        tiles.DrawScene(ds, device, doc, bg, null, null, wDip, hDip, dpi, maxNewTilesPerFrame: 32, out bool pending);
                        Assert.False(pending, $"All tiles should finish on {wDip}x{hDip} @ {dpi} DPI");
                    }

                    byte[] bytes = target.GetPixelBytes();
                    int seamLeaks = 0;
                    int blackPixels = 0;
                    for (int i = 0; i < bytes.Length; i += 4)
                    {
                        byte b = bytes[i], g = bytes[i + 1], r = bytes[i + 2];
                        if (r == 0 && g == 0 && b == 0) blackPixels++;
                        if (Math.Abs(r - expectedPaper.R) > 3 ||
                            Math.Abs(g - expectedPaper.G) > 3 ||
                            Math.Abs(b - expectedPaper.B) > 3)
                        {
                            seamLeaks++;
                        }
                    }

                    Assert.Equal(0, blackPixels, $"DPI={dpi} dark={dark} pan={pan}: found {blackPixels} black pixels!");
                    Assert.Equal(0, seamLeaks, $"DPI={dpi} dark={dark} pan={pan}: found {seamLeaks} tile seam/gap pixels!");
                }
            }
        }
    }
}
