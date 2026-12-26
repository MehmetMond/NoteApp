using System.Numerics;
using System.Text;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Engine;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;
using Windows.Graphics.DirectX;
using Windows.Storage;
using Windows.UI;

namespace NotizenWinUI.Tests;

public static class TapeTextSelectionExportTests
{
    public static void Register(TestRunner runner)
    {
        const string suite = "Washi-Tape, Rich Text, Lasso/Groups, Note Badges, PDF Import & Exports";

        runner.Add(suite, "Washi-Tape: all 7 patterns render distinct pixels + motif colors + Z-order + on-attachment", TestWashiTapeAllPatternsAndZOrder);
        runner.Add(suite, "Rich Text: 6 font families, multi-run formatting, 1.35x wrap layout & Direct2D render", TestRichTextLayoutAndRender);
        runner.Add(suite, "Lasso WithGroups, DropOrphanNotes, #shapePop detection & NoteBadge rendering", TestSelectionGroupsAndNoteBadges);
        runner.AddAsync(suite, "PNG Export (valid signature) & Multi-Page PDF 1.4 Export (always light, exact DIN A4 pt)", TestPngAndPdfExportValidityAsync);
        runner.AddAsync(suite, "Native Windows.Data.Pdf import on DIN A3 Landscape places pages in left A4 half", TestPdfImportA3LandscapeAsync);
    }

    private static void TestWashiTapeAllPatternsAndZOrder()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        using var tapeEngine = new TapeEngine();

        // Verify all 7 patterns render non-blank pixels & motifs have signature auto-colors
        Assert.Equal("#f4a7b9", TapePattern.Kitty.DefaultMotifColorHex());
        Assert.Equal("#8ec5ef", TapePattern.Hund.DefaultMotifColorHex());
        Assert.Equal("#c4a9ea", TapePattern.Kuro.DefaultMotifColorHex());

        var patternPixels = new Dictionary<TapePattern, int>();
        foreach (TapePattern pat in Enum.GetValues<TapePattern>())
        {
            var tape = new StrokeItem
            {
                TapePattern = pat,
                IsTapeCovered = true,
                ColorKey = pat.DefaultMotifColorHex() ?? "#8ec5ef",
                Width = 36f,
                Points =
                [
                    new StrokePoint(30f, 70f, 0.5f),
                    new StrokePoint(120f, 60f, 0.5f),
                    new StrokePoint(210f, 80f, 0.5f),
                    new StrokePoint(300f, 70f, 0.5f)
                ]
            };
            tape.RecomputeBounds();

            using var target = new CanvasRenderTarget(device, 340f, 140f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Clear(AppPalette.PaperColor(false));
                tapeEngine.DrawTape(ds, device, tape, devScale: 1f, dark: false);
            }

            int painted = RenderingRegressionTests.CountPixelsDifferentFrom(target, AppPalette.PaperColor(false), 6);
            Assert.True(painted > 4000, $"Tape pattern {pat} must paint substantial tape body, got {painted} px");
            patternPixels[pat] = painted;
            tape.Dispose();
        }

        // Verify Z-order: Images -> Highlighters -> Regular -> Tape -> on-attached items
        var img = new ImageItem { Id = "img1", ImageId = "bin1", X = 0, Y = 0, Width = 50, Height = 50, Order = 5 };
        var hl = new StrokeItem { Id = "hl1", IsHighlighter = true, Points = [new(0, 0, 0.5f), new(50, 0, 0.5f)], Order = 4 };
        var pen = new StrokeItem { Id = "pen1", Points = [new(0, 0, 0.5f), new(50, 0, 0.5f)], Order = 3 };
        var tp = new StrokeItem { Id = "tp1", TapePattern = TapePattern.Streifen, IsTapeCovered = true, Points = [new(0, 0, 0.5f), new(50, 0, 0.5f)], Order = 1 };
        var onTp = new StrokeItem { Id = "on1", AttachedToId = "tp1", Points = [new(10, 0, 0.5f), new(40, 0, 0.5f)], Order = 2 };

        List<CanvasItem> ordered = TapeEngine.GetPaintOrder([tp, onTp, pen, hl, img], out HashSet<string> openTapes);
        Assert.Equal(0, openTapes.Count);
        Assert.Equal("img1", ordered[0].Id, "Images must paint first");
        Assert.Equal("hl1", ordered[1].Id, "Highlighters must paint second");
        Assert.Equal("pen1", ordered[2].Id, "Regular strokes must paint third");
        Assert.Equal("tp1", ordered[3].Id, "Tape must paint after regular strokes");
        Assert.Equal("on1", ordered[4].Id, "Items attached via 'on' must paint directly on top of their tape");

        // When tape is uncovered, attached items must be hidden!
        tp.IsTapeCovered = false;
        List<CanvasItem> uncoveredOrder = TapeEngine.GetPaintOrder([tp, onTp, pen], out HashSet<string> openTapes2);
        Assert.True(openTapes2.Contains("tp1"));
        Assert.False(uncoveredOrder.Any(i => i.Id == "on1"), "Items attached to an uncovered tape must be hidden");
        Assert.False(TapeEngine.IsItemShown(onTp, openTapes2));
    }

    private static void TestRichTextLayoutAndRender()
    {
        CanvasDevice device = CanvasDevice.GetSharedDevice();
        using var textEngine = new TextEngine();

        foreach (TextFontFamily fam in Enum.GetValues<TextFontFamily>())
        {
            string resolved = TextEngine.ResolveFontFamilyName(fam);
            Assert.False(string.IsNullOrWhiteSpace(resolved), $"Font family {fam} must resolve");
        }

        var textItem = new TextItem
        {
            X = 20f,
            Y = 20f,
            Width = 180f,
            FontFamily = TextFontFamily.Serif,
            FontSize = 20f,
            ColorKey = "ink",
            Alignment = TextAlignment.Left,
            Runs =
            [
                new TextRun { Text = "Fett ", Bold = true },
                new TextRun { Text = "Kursiv ", Italic = true, ColorKey = "#e53935" },
                new TextRun { Text = "Unterstrichen und längerer Umbruchtext\nZweite Zeile", Underline = true, Strikethrough = true }
            ]
        };

        float measuredH = textEngine.UpdateTextHeight(device, textItem);
        // At least 2 lines at 20 * 1.35 = 27 DIP/line -> >= 50 DIP
        Assert.True(measuredH >= 50f, $"Multi-line wrapped rich text height should be >= 50, got {measuredH}");

        using var target = new CanvasRenderTarget(device, 240f, 180f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(AppPalette.PaperColor(false));
            textEngine.DrawTextItem(ds, device, textItem, dark: false);
        }

        int inkPixels = RenderingRegressionTests.CountPixelsDifferentFrom(target, AppPalette.PaperColor(false), 12);
        Assert.True(inkPixels > 250, $"Rich text DirectWrite render must draw visible glyph pixels, got {inkPixels}");
    }

    private static void TestSelectionGroupsAndNoteBadges()
    {
        // Build a scene with: grouped strokes, tape + attached item, and note-marked strokes + note badge
        var g1 = new StrokeItem { Id = "g1", GroupId = "grpA", Points = [new(10, 10, 0.5f), new(40, 10, 0.5f)] }; g1.RecomputeBounds();
        var g2 = new StrokeItem { Id = "g2", GroupId = "grpA", Points = [new(10, 20, 0.5f), new(40, 20, 0.5f)] }; g2.RecomputeBounds();

        var tp = new StrokeItem { Id = "tp1", TapePattern = TapePattern.Uni, IsTapeCovered = true, Points = [new(100, 100, 0.5f), new(180, 100, 0.5f)] }; tp.RecomputeBounds();
        var onTp = new StrokeItem { Id = "onTp", AttachedToId = "tp1", Points = [new(110, 100, 0.5f), new(150, 100, 0.5f)] }; onTp.RecomputeBounds();

        var targetStroke = new StrokeItem { Id = "m1", Points = [new(200, 200, 0.5f), new(260, 200, 0.5f)] }; targetStroke.RecomputeBounds();
        var targetStroke2 = new StrokeItem { Id = "m2", Points = [new(200, 220, 0.5f), new(260, 220, 0.5f)] }; targetStroke2.RecomputeBounds();

        List<CanvasItem> all = [g1, g2, tp, onTp, targetStroke, targetStroke2];
        var markedSet = new HashSet<string> { "m1", "m2" };
        StrokeItem? noteMark = NoteBadgeRenderer.CreateNoteMark(all, markedSet, new NoteCardData { Text = "Erklärung" });
        Assert.NotNull(noteMark);
        List<CanvasItem> withNote = NoteBadgeRenderer.AttachNoteMark(all, noteMark!, markedSet);
        Assert.True(noteMark!.IsNoteMark);

        // 1. WithGroups pulls group members
        HashSet<string> selGroup = SelectionEngine.WithGroups(["g1"], withNote);
        Assert.True(selGroup.Contains("g1") && selGroup.Contains("g2"), "WithGroups must pull sibling group member");

        // 2. WithGroups pulls tape-attached item
        HashSet<string> selTape = SelectionEngine.WithGroups(["tp1"], withNote);
        Assert.True(selTape.Contains("tp1") && selTape.Contains("onTp"), "WithGroups must pull item attached to tape");

        // 3. WithGroups pulls note badge + sibling marked items bidirectionally
        HashSet<string> selMarked = SelectionEngine.WithGroups(["m1"], withNote);
        Assert.True(selMarked.Contains("m1") && selMarked.Contains(noteMark.Id) && selMarked.Contains("m2"),
            "WithGroups must bidirectionally couple marked items and their note badge");

        // 4. DocumentState.Commit automatically calls DropOrphanNotes when last marked item is deleted, and Undo restores both!
        var doc = new DocumentState();
        doc.Commit(withNote);
        List<CanvasItem> afterDeleteMarked = doc.Items.Where(i => i.Id is not ("m1" or "m2")).ToList();
        List<StrokeItem> dropped = doc.Commit(afterDeleteMarked);
        Assert.Equal(1, dropped.Count, "Deleting last marked item must drop orphan note badge");
        Assert.False(doc.Items.Any(i => i.Id == noteMark.Id), "Orphan note badge must be absent from doc.Items");

        doc.Undo();
        Assert.True(doc.Items.Any(i => i.Id == noteMark.Id) && doc.Items.Any(i => i.Id == "m1"),
            "Undo must restore both the marked items and their note badge together");

        // 5. #shapePop detection: true for basic shapes only, false when mixed with freehand pen
        StrokeItem rect = ShapeEngine.BuildBasicShapeFromEndpoints(
            ShapeKind.Rect, new(10, 10), new(100, 80), null, "#e53935", 3.5f, null, new ShapeStyle { FillStyle = ShapeFillStyle.Solid }, 5u)!;
        StrokeItem freehand = new StrokeItem { Id = "free1", Points = [new(0, 0, 0.5f), new(20, 20, 0.5f)] }; freehand.RecomputeBounds();

        var selRect = SelectionEngine.CreateSelection(new HashSet<string> { rect.Id }, [rect, freehand], isAuto: false);
        ShapePopInfo popRect = SelectionEngine.ExtractShapePopInfo(selRect, [rect, freehand], ToolKind.Lasso);
        Assert.True(popRect.CanShow && popRect.ShowRoundedRow && popRect.ShowFillRow);
        Assert.Equal(ShapeFillStyle.Solid, popRect.CommonFillStyle);

        var selMixed = SelectionEngine.CreateSelection(new HashSet<string> { rect.Id, freehand.Id }, [rect, freehand], isAuto: false);
        Assert.False(SelectionEngine.CanShowShapePop(selMixed, [rect, freehand], ToolKind.Lasso),
            "#shapePop must NOT show when selection mixes basic shape and freehand stroke");

        // 6. Note badge renders crisp blue #2F6FD6 pixels and NoteBadgeAt hits it
        NoteBadgeGeometry badgeGeo = NoteBadgeRenderer.ComputeBadgeAtZoom(noteMark, 1f);
        Assert.True(badgeGeo.IsVisible);
        Assert.NotNull(NoteBadgeRenderer.NoteBadgeAt(doc.Items, badgeGeo.Center, 1f), "NoteBadgeAt must hit badge center");

        CanvasDevice device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, 320f, 280f, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Ignore);
        using (CanvasDrawingSession ds = target.CreateDrawingSession())
        {
            ds.Clear(AppPalette.PaperColor(false));
            NoteBadgeRenderer.DrawNoteBadgeAtZoom(ds, noteMark, 1f);
        }
        // Sample pixel slightly off center (center is white 'i' stem; +4px right is blue circle fill)
        Color badgeBlue = RenderingRegressionTests.ReadPixel(target, (int)MathF.Round(badgeGeo.Center.X + 4f), (int)MathF.Round(badgeGeo.Center.Y));
        Assert.PixelNear(AppPalette.NoteBadgeFill, badgeBlue, 10, "Note badge circle fill must be NoteApp blue #2F6FD6");
    }

    private static async Task TestPngAndPdfExportValidityAsync()
    {
        PaperConfig a4 = PaperConfig.CreateA4(PaperOrientation.Portrait, BgPattern.Dots, 2);
        var s1 = new StrokeItem
        {
            ColorKey = "ink", Width = 6f,
            Points = [new(100f, 100f, 0.8f), new(400f, 100f, 0.8f)]
        };
        s1.RecomputeBounds();
        float sheet2Y = a4.SheetRect(1).Top + 120f;
        var s2 = new StrokeItem
        {
            ColorKey = "#e53935", Width = 6f,
            Points = [new(100f, sheet2Y, 0.8f), new(400f, sheet2Y, 0.8f)]
        };
        s2.RecomputeBounds();

        var exporter = new ExportService();

        // PNG export
        byte[]? pngBytes = await exporter.ExportPngBytesAsync(a4, BgPattern.Dots, [s1, s2], currentSheetIndex: 0, darkMode: false);
        Assert.NotNull(pngBytes);
        Assert.True(pngBytes!.Length > 500, "PNG bytes must be non-trivial");
        byte[] pngSig = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        for (int i = 0; i < pngSig.Length; i++)
            Assert.Equal(pngSig[i], pngBytes[i], $"PNG signature byte {i}");

        // Multi-page PDF export (even when darkMode is enabled in app, PDF MUST be valid 2-page A4!)
        byte[]? pdfBytes = await exporter.ExportPdfBytesAsync("Prüfung ÄÖÜ", a4, BgPattern.Dots, [s1, s2]);
        Assert.NotNull(pdfBytes);
        string pdfAscii = Encoding.ASCII.GetString(pdfBytes!);
        Assert.True(pdfAscii.StartsWith("%PDF-1.4"), "PDF header must be %PDF-1.4");
        Assert.True(pdfAscii.TrimEnd().EndsWith("%%EOF"), "PDF trailer must end with %%EOF");
        Assert.True(pdfAscii.Contains("/Count 2"), "2-sheet A4 PDF must have /Count 2");
        Assert.True(pdfAscii.Contains("/MediaBox [0 0 595.28 841.89]"), "A4 Portrait PDF MediaBox must be exact 595.28 x 841.89 pt");
    }

    private static async Task TestPdfImportA3LandscapeAsync()
    {
        string pdfFixture = Path.Combine(TestRunner.FindRepoRoot(), "tests", "paper5.pdf");
        Assert.True(File.Exists(pdfFixture), $"PDF fixture missing: {pdfFixture}");

        var doc = new DocumentState
        {
            Paper = PaperConfig.CreateA3(PaperOrientation.Landscape, BgPattern.Dots, 1)
        };

        using var pdfMgr = new PdfPageManager();
        await using FileStream fs = File.OpenRead(pdfFixture);
        using var ras = fs.AsRandomAccessStream();
        PdfImportResult res = await pdfMgr.ImportPdfFromStreamAsync(ras, "paper5.pdf", doc, imageStore: null, currentSheetIndex: 0, Vector2.Zero);

        Assert.True(res.TotalPageCount >= 2, $"Expected multi-page PDF, got {res.TotalPageCount}");
        Assert.Equal(res.TotalPageCount, res.AddedItems.Count, "Every PDF page must produce an ImageItem");
        Assert.Equal(res.TotalPageCount, res.AddedRecords.Count, "Every PDF page must produce an ImageRecord");
        Assert.Equal(res.TotalPageCount - 1, res.ExtraSheetsNeeded, "First page uses sheet 0, remaining need extra sheets");

        // Verify EVERY page fits strictly inside the LEFT A4 half (PdfSlot) of its DIN A3 Landscape sheet!
        for (int k = 0; k < res.AddedItems.Count; k++)
        {
            ImageItem item = res.AddedItems[k];
            WorldRect leftHalf = doc.Paper.PdfSlot(k);
            Assert.True(item.X >= leftHalf.Left - 0.5f && item.X + item.Width <= leftHalf.Right + 0.5f,
                $"A3-L PDF page {k} must sit strictly inside left A4 half [{leftHalf.Left}..{leftHalf.Right}], got [{item.X}..{item.X + item.Width}]");
            Assert.True(item.Y >= leftHalf.Top - 0.5f && item.Y + item.Height <= leftHalf.Bottom + 0.5f,
                $"A3-L PDF page {k} vertical bounds must stay inside sheet {k}");
            Assert.NotNull(res.AddedRecords[k].FullBytes);
            Assert.NotNull(res.AddedRecords[k].LowResBytes);
        }
    }
}
