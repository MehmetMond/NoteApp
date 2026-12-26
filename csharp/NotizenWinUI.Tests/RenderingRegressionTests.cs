using System.Numerics;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using Windows.Graphics.DirectX;
using Windows.UI;

namespace NotizenWinUI.Tests;

public static class RenderingRegressionTests
{
    public static void Register(TestRunner runner)
    {
        const string suite = "Win2D Offscreen Pixel & Surface Pro 11 Regressions";

        runner.Add(suite, "Infinite Light/Dark paper background is exact paper color (never #000000)", TestInfinitePaperNotBlack);
        runner.Add(suite, "DIN A4 Light/Dark @ 192 DPI renders exact desk & paper colors (never #000000)", TestDinA4DeskAndPaperAt192Dpi);
        runner.Add(suite, "Committed stroke persists in TileCache @ 192 DPI (never vanishes after commit)", TestCommittedStrokePersistsAt192Dpi);
        runner.Add(suite, "Committed stroke persists in DirectVector mode and OverviewCache fallback", TestDirectVectorAndOverviewFallback);
        runner.Add(suite, "Highlighter same-alpha overlap does NOT double-darken and sits under ink", TestHighlighterNonDarkeningAndUnderInk);
        runner.Add(suite, "Cornell template renders sharp cues + blurred notes when CornellHideNotes=true", TestCornellBlurRendering);
        runner.AddAsync(suite, "Cornell PDF export is ALWAYS sharp & light-mode even when blurred + dark", TestCornellPdfAlwaysSharpAndLightAsync);
    }

    internal static Color ReadPixel(CanvasRenderTarget target, int px, int py)
    {
        byte[] bytes = target.GetPixelBytes(px, py, 1, 1);
        // Win2D B8G8R8A8UIntNormalized -> [B, G, R, A]
        return Color.FromArgb(bytes[3], bytes[2], bytes[1], bytes[0]);
    }

    internal static int CountPixelsDifferentFrom(CanvasRenderTarget target, Color reference, int threshold = 10)
    {
        byte[] bytes = target.GetPixelBytes();
        int count = 0;
        for (int i = 0; i < bytes.Length; i += 4)
        {
            int db = Math.Abs(bytes[i] - reference.B);
            int dg = Math.Abs(bytes[i + 1] - reference.G);
            int dr = Math.Abs(bytes[i + 2] - reference.R);
            if (dr > threshold || dg > threshold || db > threshold)
                count++;
        }
        return count;
    }

    private static void TestInfinitePaperNotBlack()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        foreach (bool dark in new[] { false, true })
        {
            var doc = new DocumentState
            {
                Paper = PaperConfig.CreateInfinite(BgPattern.Blank),
                DarkMode = dark
            };
            using var bg = new BackgroundRenderer();
            using var tiles = new TileCache();
            using var target = new CanvasRenderTarget(device, 400f, 300f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.DeskColor(dark));
                tiles.DrawScene(ds, device, doc, bg, null, null, 400f, 300f, 96f, 16, out bool pending);
                Assert.False(pending, "All tiles should finish within budget 16 on 400x300.");
            }

            Color expectedPaper = AppPalette.PaperColor(dark);
            Color center = ReadPixel(target, 200, 150);
            Color corner = ReadPixel(target, 10, 10);

            Assert.PixelNotBlack(center, $"Infinite dark={dark} center must not be black");
            Assert.PixelNotBlack(corner, $"Infinite dark={dark} corner must not be black");
            Assert.PixelNear(expectedPaper, center, 2, $"Infinite dark={dark} center paper color");
            Assert.PixelNear(expectedPaper, corner, 2, $"Infinite dark={dark} corner paper color");
        }
    }

    private static void TestDinA4DeskAndPaperAt192Dpi()
    {
        // Surface Pro 11 runs at 200% scaling = 192 DPI
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        const float dpi = 192f;
        const float widthDip = 500f;
        const float heightDip = 400f;

        foreach (bool dark in new[] { false, true })
        {
            var doc = new DocumentState
            {
                Paper = PaperConfig.CreateA4(PaperOrientation.Portrait, BgPattern.Blank, 1),
                DarkMode = dark
            };
            // Position sheet left edge at x = 100 DIP so x = 20 DIP is desk and x = 250 DIP is paper
            doc.View.Tx = 100f;
            doc.View.Ty = 40f;
            doc.View.Zoom = 0.5f;

            using var bg = new BackgroundRenderer();
            using var tiles = new TileCache();
            using var target = new CanvasRenderTarget(device, widthDip, heightDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.DeskColor(dark));
                tiles.DrawScene(ds, device, doc, bg, null, null, widthDip, heightDip, dpi, 16, out _);
            }

            // At 192 DPI (2x), 20 DIP -> 40 px, 250 DIP -> 500 px
            Color deskPx = ReadPixel(target, 40, 200);
            Color paperPx = ReadPixel(target, 500, 240);

            Assert.PixelNotBlack(deskPx, $"DIN A4 dark={dark} desk must not be black");
            Assert.PixelNotBlack(paperPx, $"DIN A4 dark={dark} paper must not be black");
            Assert.PixelNear(AppPalette.DeskColor(dark), deskPx, 2, $"DIN A4 dark={dark} desk color @ 192 DPI");
            Assert.PixelNear(AppPalette.PaperColor(dark), paperPx, 2, $"DIN A4 dark={dark} paper color @ 192 DPI");
        }
    }

    private static void TestCommittedStrokePersistsAt192Dpi()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        const float dpi = 192f;
        const float wDip = 400f;
        const float hDip = 300f;

        foreach (bool dark in new[] { false, true })
        {
            var doc = new DocumentState
            {
                Paper = PaperConfig.CreateInfinite(BgPattern.Blank),
                DarkMode = dark
            };
            using var bg = new BackgroundRenderer();
            using var tiles = new TileCache();
            using var target = new CanvasRenderTarget(device, wDip, hDip, dpi, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

            // Step 1: Initial empty scene render (populates tile cache)
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.DeskColor(dark));
                tiles.DrawScene(ds, device, doc, bg, null, null, wDip, hDip, dpi, 16, out _);
            }

            // Step 2: Simulate pen-up stroke commit across y=120 from x=60..320 (bright red #e53935 & width 10)
            var stroke = new StrokeItem
            {
                ColorKey = "#e53935",
                Width = 10f,
                Points =
                [
                    new StrokePoint(60f, 120f, 0.8f),
                    new StrokePoint(140f, 120f, 0.8f),
                    new StrokePoint(220f, 120f, 0.8f),
                    new StrokePoint(320f, 120f, 0.8f)
                ]
            };
            stroke.RecomputeBounds();
            doc.Commit(doc.AppendItems([stroke]));
            tiles.InvalidateBox(stroke.Bounds);

            // Step 3: Re-render committed scene (simulating frame immediately after pen-up!)
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.DeskColor(dark));
                tiles.DrawScene(ds, device, doc, bg, null, null, wDip, hDip, dpi, 16, out bool pending, commitStaleBudget: TileCache.DefaultCommitStaleBudget);
                Assert.False(pending, "Committed stroke tiles should all update immediately on pen-up.");
            }

            // At 192 DPI (2x), world (180, 120) -> pixel (360, 240); untouched background (180, 40) -> pixel (360, 80)
            Color strokePx = ReadPixel(target, 360, 240);
            Color bgPx = ReadPixel(target, 360, 80);

            Assert.PixelNear(AppPalette.ParseHex("#e53935"), strokePx, 4, $"Committed red stroke must persist (dark={dark})");
            Assert.PixelNear(AppPalette.PaperColor(dark), bgPx, 2, $"Background outside stroke must remain paper color (dark={dark})");

            doc.DisposeAllGeometries();
        }
    }

    private static void TestDirectVectorAndOverviewFallback()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateInfinite(BgPattern.Blank),
            DarkMode = false
        };
        var stroke = new StrokeItem
        {
            ColorKey = "#1e88e5",
            Width = 12f,
            Points = [new StrokePoint(50f, 100f, 0.9f), new StrokePoint(250f, 100f, 0.9f)]
        };
        stroke.RecomputeBounds();
        doc.Commit(doc.AppendItems([stroke]));

        using var bg = new BackgroundRenderer();
        using var tiles = new TileCache();
        using var overview = new OverviewCache();
        using var target = new CanvasRenderTarget(device, 300f, 200f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

        // DirectVector mode
        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            tiles.DrawDirectVector(ds, device, doc, bg, null, 300f, 200f, 96f, backingTarget: target);
        }
        Assert.PixelNear(AppPalette.ParseHex("#1e88e5"), ReadPixel(target, 150, 100), 4, "DirectVector blue stroke pixel");
        Assert.PixelNear(AppPalette.PaperColor(false), ReadPixel(target, 150, 20), 2, "DirectVector paper pixel");

        // OverviewCache rebuild + draw fallback (with maxNewTilesPerFrame = 0 forcing overview fallback!)
        overview.RebuildNow(device, doc, tiles.CreateOverviewPainter(doc, null));
        Assert.True(overview.CanDrawFor(doc), "OverviewCache must be drawable after RebuildNow");

        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(AppPalette.DeskColor(false));
            tiles.DrawScene(ds, device, doc, bg, null, overview, 300f, 200f, 96f, maxNewTilesPerFrame: 0, out bool pending);
            Assert.True(pending, "maxNewTilesPerFrame=0 should report pending tiles while showing overview fallback");
        }
        Color fallbackStrokePx = ReadPixel(target, 150, 100);
        Assert.PixelNotBlack(fallbackStrokePx, "Overview fallback must not be black");
        // Blue stroke should be visible in overview fallback (significantly bluer than paper)
        Assert.True(fallbackStrokePx.B > fallbackStrokePx.R + 40,
            $"Expected blue overview fallback stroke pixel, got RGB({fallbackStrokePx.R},{fallbackStrokePx.G},{fallbackStrokePx.B})");

        doc.DisposeAllGeometries();
    }

    private static void TestHighlighterNonDarkeningAndUnderInk()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateInfinite(BgPattern.Blank),
            DarkMode = false
        };

        // Two crossing yellow highlighters of identical opacity (#fdd835)
        var hl1 = new StrokeItem
        {
            ColorKey = "#fdd835",
            Width = 28f,
            IsHighlighter = true,
            Points = [new StrokePoint(40f, 120f, 0.5f), new StrokePoint(260f, 120f, 0.5f)]
        };
        hl1.RecomputeBounds();

        var hl2 = new StrokeItem
        {
            ColorKey = "#fdd835",
            Width = 28f,
            IsHighlighter = true,
            Points = [new StrokePoint(150f, 30f, 0.5f), new StrokePoint(150f, 210f, 0.5f)]
        };
        hl2.RecomputeBounds();

        // Dark ink pen stroke drawn BEFORE highlighters in order? No, even if drawn before, highlighters sit UNDER ink!
        var ink = new StrokeItem
        {
            ColorKey = "ink",
            Width = 8f,
            IsHighlighter = false,
            Points = [new StrokePoint(90f, 60f, 0.8f), new StrokePoint(90f, 180f, 0.8f)]
        };
        ink.RecomputeBounds();

        // Intentionally append ink first, highlighters second -> paint order MUST still put ink ABOVE highlighters!
        doc.Commit(doc.AppendItems([ink, hl1, hl2]));

        using var bg = new BackgroundRenderer();
        using var tiles = new TileCache();
        using var target = new CanvasRenderTarget(device, 300f, 240f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            tiles.DrawScene(ds, device, doc, bg, null, null, 300f, 240f, 96f, 16, out _);
        }

        Color singleHl = ReadPixel(target, 210, 120);   // only hl1
        Color overlapHl = ReadPixel(target, 150, 120);  // hl1 ∩ hl2
        Color inkOverHl = ReadPixel(target, 90, 120);   // ink ∩ hl1

        // 1. Overlap must equal single highlighter pixel (no double darkening!)
        Assert.PixelNear(singleHl, overlapHl, 3, "Crossing highlighters with same alpha must NOT double-darken");

        // 2. Single highlighter on #FCFCFA paper should be visibly yellow (R~251, G~236, B~167)
        Assert.True(singleHl.R > 235 && singleHl.G > 220 && singleHl.B < 190,
            $"Expected yellow multiply highlighter pixel on paper, got RGB({singleHl.R},{singleHl.G},{singleHl.B})");

        // 3. Ink crossing highlighter must remain crisp dark ink (#1B1B1D) on top
        Assert.PixelNear(AppPalette.ResolveColor("ink", false), inkOverHl, 5, "Ink must render ON TOP of highlighter");

        doc.DisposeAllGeometries();
    }

    private static void TestCornellBlurRendering()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateCornell(BgPattern.Blank, 1),
            DarkMode = false,
            CornellHideNotes = false
        };

        CornellLayout? layout = doc.Paper.CornellOf(0, BgPattern.Blank);
        Assert.NotNull(layout, "CornellOf(0) must return layout for Cornell page");
        CornellLayout c = layout!.Value;

        // Place one crisp red stroke in Cue column and one crisp red stroke in Notes column
        float cueX = c.CueRect.CenterX;
        float notesX = c.NotesRect.Left + 80f;
        float midY = (c.HeaderY + c.SummaryY) * 0.5f;

        var cueStroke = new StrokeItem
        {
            ColorKey = "#e53935",
            Width = 6f,
            Points = [new StrokePoint(cueX - 30f, midY, 0.8f), new StrokePoint(cueX + 30f, midY, 0.8f)]
        };
        cueStroke.RecomputeBounds();

        var notesStroke = new StrokeItem
        {
            ColorKey = "#e53935",
            Width = 6f,
            Points = [new StrokePoint(notesX - 30f, midY, 0.8f), new StrokePoint(notesX + 30f, midY, 0.8f)]
        };
        notesStroke.RecomputeBounds();

        doc.Commit(doc.AppendItems([cueStroke, notesStroke]));
        doc.View.Tx = 0f;
        doc.View.Ty = -(midY - 120f);
        doc.View.Zoom = 1.0f;

        using var bg = new BackgroundRenderer();
        using var tiles = new TileCache();
        using var sharpTarget = new CanvasRenderTarget(device, 600f, 240f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        using var blurTarget = new CanvasRenderTarget(device, 600f, 240f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);

        // Render unblurred
        using (CanvasDrawingSession ds = sharpTarget.CreateDrawingSession())
            tiles.DrawScene(ds, device, doc, bg, null, null, 600f, 240f, 96f, 16, out _);

        // Enable Cornell blur
        doc.CornellHideNotes = true;
        using (CanvasDrawingSession ds = blurTarget.CreateDrawingSession())
            tiles.DrawScene(ds, device, doc, bg, null, null, 600f, 240f, 96f, 16, out _);

        int sxCue = (int)MathF.Round(cueX);
        int sxNotes = (int)MathF.Round(notesX);
        int sy = 120;

        Color sharpCue = ReadPixel(sharpTarget, sxCue, sy);
        Color blurCue = ReadPixel(blurTarget, sxCue, sy);
        Color sharpNotes = ReadPixel(sharpTarget, sxNotes, sy);
        Color blurNotes = ReadPixel(blurTarget, sxNotes, sy);

        // Cue column stays crisp & unchanged
        Assert.PixelNear(AppPalette.ParseHex("#e53935"), sharpCue, 4, "Sharp Cue stroke");
        Assert.PixelNear(sharpCue, blurCue, 2, "Cue column must stay unblurred when CornellHideNotes=true");

        // Notes column becomes noticeably softened/blurred (center red channel drops or G/B rise substantially toward paper)
        Assert.PixelNear(AppPalette.ParseHex("#e53935"), sharpNotes, 4, "Sharp Notes stroke");
        int blurDelta = Math.Abs(blurNotes.G - sharpNotes.G) + Math.Abs(blurNotes.B - sharpNotes.B);
        Assert.True(blurDelta > 40, $"Notes stroke must be blurred when CornellHideNotes=true (G/B delta={blurDelta}, sharp={sharpNotes}, blur={blurNotes})");

        doc.DisposeAllGeometries();
    }

    private static async Task TestCornellPdfAlwaysSharpAndLightAsync()
    {
        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateCornell(BgPattern.Dots, 1),
            DarkMode = true,
            CornellHideNotes = true
        };
        CornellLayout c = doc.Paper.CornellOf(0, BgPattern.Dots)!.Value;
        var notesStroke = new StrokeItem
        {
            ColorKey = "ink",
            Width = 6f,
            Points = [new StrokePoint(c.NotesRect.Left + 50f, c.HeaderY + 80f, 0.8f), new StrokePoint(c.NotesRect.Left + 180f, c.HeaderY + 80f, 0.8f)]
        };
        notesStroke.RecomputeBounds();
        doc.Commit(doc.AppendItems([notesStroke]));

        var exportService = new ExportService();
        byte[]? pdfBytes = await exportService.ExportPdfBytesAsync("Cornell Test", doc.Paper, doc.Paper.Pattern, doc.Items);
        Assert.NotNull(pdfBytes, "Cornell PDF export must succeed");
        string ascii = System.Text.Encoding.ASCII.GetString(pdfBytes!);
        Assert.True(ascii.StartsWith("%PDF-1.4"), "PDF must start with %PDF-1.4");
        Assert.True(ascii.Contains("%%EOF"), "PDF must contain %%EOF");
        Assert.True(ascii.Contains("/Count 1"), "1-sheet Cornell PDF must have /Count 1");

        doc.DisposeAllGeometries();
    }
}
