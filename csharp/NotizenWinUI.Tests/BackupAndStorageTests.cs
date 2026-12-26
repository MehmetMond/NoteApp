using System.Text.Json;
using NotizenWinUI.Models;
using NotizenWinUI.Storage;

namespace NotizenWinUI.Tests;

public static class BackupAndStorageTests
{
    public static void Register(TestRunner runner)
    {
        const string suite = "Backup v3 Compatibility & LocalLibraryStore";

        runner.AddAsync(suite, "Real Electron integ-backup.notizen import + v3 export + re-import zero data loss", TestIntegBackupRoundTripAsync);
        runner.AddAsync(suite, "Real Electron custom-backup.notizen import + v3 export + re-import zero data loss", TestCustomBackupRoundTripAsync);
        runner.AddAsync(suite, "Legacy nt.img migration, conflict-copy image ID remapping & v1 backup import", TestLegacyAndConflictCopyAsync);
        runner.AddAsync(suite, "LocalLibraryStore default book, atomic persistence & reload", TestLocalLibraryStoreCrudAsync);
    }

    private static string CreateTempDir(string tag)
    {
        string path = Path.Combine(Path.GetTempPath(), "NotizenWinUI.Tests", $"{tag}_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    private static async Task TestIntegBackupRoundTripAsync()
    {
        string fixture = Path.Combine(TestRunner.FindRepoRoot(), "tests", "integ-backup.notizen");
        Assert.True(File.Exists(fixture), $"Fixture missing: {fixture}");

        string dir1 = CreateTempDir("integ_1");
        string dir2 = CreateTempDir("integ_2");
        string exportedPath = Path.Combine(dir1, "roundtrip-integ.notizen");

        try
        {
            var backup = new BackupV3Service();
            using var store1 = new LocalLibraryStore(dir1);
            await store1.InitializeAsync(createDefaultBookIfEmpty: false);

            // 1. Import real Electron backup
            BackupImportSummary imp1 = await backup.ImportFromFileAsync(store1, fixture);
            Assert.Equal(1, imp1.BooksImported, "integ-backup has 1 book (Mathe)");
            Assert.Equal(2, imp1.PagesRestored, "integ-backup has 2 pages");

            LibrarySnapshot lib1 = await store1.LoadLibraryAsync();
            Assert.Equal(1, lib1.Books.Count);
            Assert.Equal("Mathe", lib1.Books[0].Name);
            Assert.Equal("teal", lib1.Books[0].ColorKey);
            Assert.Equal(2, lib1.Pages.Count);

            PageIndexEntry p1 = lib1.Pages.Single(p => p.Name == "Seite 1");
            PageIndexEntry p2 = lib1.Pages.Single(p => p.Name == "Seite 2");
            Assert.Equal(BgPattern.Lines, p1.Background);

            List<CanvasItem> items1 = await store1.LoadPageItemsAsync(p1.Id);
            List<CanvasItem> items2 = await store1.LoadPageItemsAsync(p2.Id);
            Assert.True(items1.Count >= 20, $"Expected >=20 items on Seite 1 (graph+shapes+pen), got {items1.Count}");
            Assert.Equal(1, items2.Count, "Seite 2 has 1 rect");

            // Verify uint seed > Int32.MaxValue survived intact!
            StrokeItem rectP2 = (StrokeItem)items2[0];
            Assert.Equal(ShapeKind.Rect, rectP2.Shape);
            Assert.NotNull(rectP2.ShapeMeta);
            Assert.Equal(2954501584u, rectP2.ShapeMeta!.Seed, "uint seed > Int32.MaxValue must round-trip exactly");

            // Verify arrow FilledRanges (fl) and Axes2 GraphMeta survived intact!
            StrokeItem arrowP1 = items1.OfType<StrokeItem>().Single(s => s.Shape == ShapeKind.Arrow);
            Assert.NotNull(arrowP1.FilledRanges);
            Assert.Equal(1, arrowP1.FilledRanges!.Count);
            Assert.Equal(new PointRange(1, 11), arrowP1.FilledRanges[0]);
            Assert.Equal(3256028031u, arrowP1.ShapeMeta!.Seed);

            List<StrokeItem> graphStrokes1 = items1.OfType<StrokeItem>().Where(s => s.Shape == ShapeKind.Axes2).ToList();
            Assert.True(graphStrokes1.Count >= 15, "Axes2 graph strokes must be loaded");
            Assert.NotNull(graphStrokes1[0].Graph);
            Assert.Equal("x", graphStrokes1[0].Graph!.LabelX);
            Assert.Equal("y", graphStrokes1[0].Graph!.LabelY);

            // 2. Re-export to v3
            BackupExportResult exp = await backup.ExportToFileAsync(store1, exportedPath);
            Assert.Equal(1, exp.BooksExported);
            Assert.Equal(2, exp.PagesExported);
            Assert.True(exp.BytesWritten > 1000);

            string firstLine = (await File.ReadAllLinesAsync(exportedPath))[0];
            using (JsonDocument headerDoc = JsonDocument.Parse(firstLine))
            {
                Assert.Equal("notizen", headerDoc.RootElement.GetProperty("app").GetString());
                Assert.Equal(3, headerDoc.RootElement.GetProperty("format").GetInt32());
            }

            // 3. Re-import exported v3 into clean store2 and assert ZERO data loss!
            using var store2 = new LocalLibraryStore(dir2);
            await store2.InitializeAsync(createDefaultBookIfEmpty: false);
            BackupImportSummary imp2 = await backup.ImportFromFileAsync(store2, exportedPath);
            Assert.Equal(1, imp2.BooksImported);
            Assert.Equal(2, imp2.PagesRestored);

            LibrarySnapshot lib2 = await store2.LoadLibraryAsync();
            Assert.Equal(lib1.Books.Count, lib2.Books.Count);
            Assert.Equal(lib1.Books[0].Id, lib2.Books[0].Id);
            Assert.Equal(lib1.Books[0].Name, lib2.Books[0].Name);
            Assert.Equal(lib1.Books[0].ColorKey, lib2.Books[0].ColorKey);
            Assert.Equal(lib1.Pages.Count, lib2.Pages.Count);

            List<CanvasItem> rtItems1 = await store2.LoadPageItemsAsync(p1.Id);
            List<CanvasItem> rtItems2 = await store2.LoadPageItemsAsync(p2.Id);
            Assert.Equal(items1.Count, rtItems1.Count, "Seite 1 item count after round-trip");
            Assert.Equal(items2.Count, rtItems2.Count, "Seite 2 item count after round-trip");

            StrokeItem rtRectP2 = (StrokeItem)rtItems2[0];
            Assert.Equal(rectP2.ShapeMeta!.Seed, rtRectP2.ShapeMeta!.Seed);
            Assert.Equal(rectP2.Points.Count, rtRectP2.Points.Count);
            for (int i = 0; i < rectP2.Points.Count; i++)
            {
                Assert.Near(rectP2.Points[i].X, rtRectP2.Points[i].X, 0.02f);
                Assert.Near(rectP2.Points[i].Y, rtRectP2.Points[i].Y, 0.02f);
            }

            StrokeItem rtArrowP1 = rtItems1.OfType<StrokeItem>().Single(s => s.Shape == ShapeKind.Arrow);
            Assert.Equal(arrowP1.FilledRanges![0], rtArrowP1.FilledRanges![0]);
            Assert.Equal(arrowP1.ShapeMeta!.Seed, rtArrowP1.ShapeMeta!.Seed);
        }
        finally
        {
            TryDeleteDir(dir1);
            TryDeleteDir(dir2);
        }
    }

    private static async Task TestCustomBackupRoundTripAsync()
    {
        string fixture = Path.Combine(TestRunner.FindRepoRoot(), "tests", "custom-backup.notizen");
        Assert.True(File.Exists(fixture), $"Fixture missing: {fixture}");

        string dir1 = CreateTempDir("custom_1");
        string dir2 = CreateTempDir("custom_2");
        string exportedPath = Path.Combine(dir1, "roundtrip-custom.notizen");

        try
        {
            var backup = new BackupV3Service();
            using var store1 = new LocalLibraryStore(dir1);
            await store1.InitializeAsync(createDefaultBookIfEmpty: false);

            BackupImportSummary imp1 = await backup.ImportFromFileAsync(store1, fixture);
            Assert.True(imp1.BooksImported >= 2, $"Expected >=2 books in custom-backup, got {imp1.BooksImported}");
            Assert.True(imp1.ShapesImported >= 6, $"Expected >=6 custom shapes in custom-backup, got {imp1.ShapesImported}");
            Assert.True(imp1.PagesRestored >= 2, $"Expected >=2 pages in custom-backup, got {imp1.PagesRestored}");

            LibrarySnapshot lib1 = await store1.LoadLibraryAsync();
            Assert.True(lib1.CustomShapes.Any(s => s.Name == "Haus"), "Custom shape 'Haus' must exist");
            Assert.True(lib1.CustomShapes.Any(s => s.Name == "Stern"), "Custom shape 'Stern' must exist");
            Assert.True(lib1.CustomShapes.Any(s => s.Name == "Herz"), "Custom shape 'Herz' must exist");

            // Verify placed custom shape strokes on pages
            int totalCustomStrokes = 0;
            foreach (PageIndexEntry page in lib1.Pages)
            {
                List<CanvasItem> items = await store1.LoadPageItemsAsync(page.Id);
                totalCustomStrokes += items.OfType<StrokeItem>().Count(s => s.IsCustomShapeStroke);
            }
            Assert.True(totalCustomStrokes > 0, "Placed custom shape strokes (k:'custom') must be imported");

            // Export -> re-import into store2
            BackupExportResult exp = await backup.ExportToFileAsync(store1, exportedPath);
            Assert.Equal(lib1.CustomShapes.Count, exp.ShapesExported);
            Assert.Equal(lib1.Books.Count, exp.BooksExported);
            Assert.Equal(lib1.Pages.Count, exp.PagesExported);

            using var store2 = new LocalLibraryStore(dir2);
            await store2.InitializeAsync(createDefaultBookIfEmpty: false);
            BackupImportSummary imp2 = await backup.ImportFromFileAsync(store2, exportedPath);
            Assert.Equal(lib1.CustomShapes.Count, imp2.ShapesImported);
            Assert.Equal(lib1.Pages.Count, imp2.PagesRestored);

            LibrarySnapshot lib2 = await store2.LoadLibraryAsync();
            Assert.Equal(lib1.CustomShapes.Count, lib2.CustomShapes.Count);
            foreach (CustomShapeTemplate s1 in lib1.CustomShapes)
            {
                CustomShapeTemplate s2 = lib2.CustomShapes.Single(x => x.Id == s1.Id);
                Assert.Equal(s1.Name, s2.Name);
                Assert.Equal(s1.Strokes.Count, s2.Strokes.Count);
                Assert.Near(s1.Width, s2.Width, 0.05f);
                Assert.Near(s1.Height, s2.Height, 0.05f);
            }
        }
        finally
        {
            TryDeleteDir(dir1);
            TryDeleteDir(dir2);
        }
    }

    private static async Task TestLegacyAndConflictCopyAsync()
    {
        string dir = CreateTempDir("legacy_conflict");
        try
        {
            using var store = new LocalLibraryStore(dir);
            await store.InitializeAsync(createDefaultBookIfEmpty: false);
            var backup = new BackupV3Service();

            // Construct a v3 backup containing a NoteCard with legacy singular `nt.img` + an image record
            string tinyPngB64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";
            string backupText = string.Join("\n",
            [
                "{\"app\":\"notizen\",\"format\":3,\"saved\":1700000000000}",
                "{\"k\":\"book\",\"id\":\"bk1\",\"name\":\"Legacy\",\"color\":\"purple\",\"created\":1700000000001}",
                "{\"k\":\"note\",\"id\":\"pg1\",\"name\":\"Notiz 1\",\"created\":1700000000002,\"updated\":1700000000010,\"bg\":\"dots\",\"paper\":{\"f\":\"a4\",\"o\":\"p\",\"n\":1,\"t\":\"cornell\"},\"book\":\"bk1\"}",
                "{\"k\":\"items\",\"n\":\"pg1\",\"items\":[{\"t\":\"s\",\"id\":\"st1\",\"c\":\"ink\",\"w\":3,\"pts\":[10,10,0.5,50,50,0.5],\"on\":\"nt1\",\"o\":1},{\"t\":\"s\",\"id\":\"nt1\",\"c\":\"#7fb0ff\",\"w\":2,\"pts\":[4,4,0.5,56,4,0.5,56,56,0.5,4,56,0.5,4,4,0.5],\"k\":\"note\",\"nt\":{\"text\":\"Hallo\",\"img\":\"img1\",\"ink\":[]},\"o\":2},{\"t\":\"i\",\"id\":\"im1\",\"x\":100,\"y\":100,\"w\":50,\"h\":50,\"img\":\"img1\",\"o\":3}]}",
                $"{{\"k\":\"img\",\"id\":\"img1\",\"n\":\"pg1\",\"data\":\"data:image/png;base64,{tinyPngB64}\",\"w\":1,\"h\":1}}"
            ]);

            using (var ms = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(backupText)))
            {
                BackupImportSummary imp = await backup.ImportFromStreamAsync(store, ms);
                Assert.Equal(1, imp.PagesRestored);
                Assert.Equal(1, imp.ImagesImported);
            }

            List<CanvasItem> items = await store.LoadPageItemsAsync("pg1");
            StrokeItem noteMark = items.OfType<StrokeItem>().Single(s => s.IsNoteMark);
            Assert.NotNull(noteMark.Note);
            Assert.Equal("Hallo", noteMark.Note!.Text);
            Assert.Equal(1, noteMark.Note.ImageIds.Count, "Legacy nt.img must migrate into NoteCardData.ImageIds");
            Assert.Equal("img1", noteMark.Note.ImageIds[0]);

            // Update local page timestamp to newer -> re-importing older backup must create conflict copy with remapped IDs!
            PageIndexEntry? localPage = await store.GetPageIndexAsync("pg1");
            Assert.NotNull(localPage);
            Assert.True(localPage!.Paper.IsCornell, "Cornell paper template must round-trip");
            localPage.UpdatedMs = 1700000099999;
            await store.SavePageIndexAsync(localPage);

            using (var ms2 = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(backupText)))
            {
                BackupImportSummary impConflict = await backup.ImportFromStreamAsync(store, ms2);
                Assert.Equal(1, impConflict.PagesRestored, "Older backup vs newer local page should import as conflict copy");
            }

            LibrarySnapshot lib = await store.LoadLibraryAsync();
            Assert.Equal(2, lib.Pages.Count, "Original + conflict copy should both exist");
            PageIndexEntry copyPage = lib.Pages.Single(p => p.Id != "pg1");
            Assert.True(copyPage.Name.Contains("Sicherung"), $"Conflict copy name should contain 'Sicherung', got '{copyPage.Name}'");

            List<CanvasItem> copyItems = await store.LoadPageItemsAsync(copyPage.Id);
            ImageItem copyImg = copyItems.OfType<ImageItem>().Single();
            StrokeItem copyNote = copyItems.OfType<StrokeItem>().Single(s => s.IsNoteMark);
            Assert.NotEqual("img1", copyImg.ImageId, "Conflict copy must remap ImageId");
            Assert.Equal(copyImg.ImageId, copyNote.Note!.ImageIds[0], "Conflict copy must remap nt.imgs consistently with ImageItem");
            Assert.NotNull(await store.LoadImageAsync(copyImg.ImageId), "Remapped image bytes must exist in store");
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }

    private static async Task TestLocalLibraryStoreCrudAsync()
    {
        string dir = CreateTempDir("store_crud");
        try
        {
            using (var store = new LocalLibraryStore(dir))
            {
                LibrarySnapshot snap = await store.InitializeAsync(createDefaultBookIfEmpty: true);
                Assert.Equal(1, snap.Books.Count);
                Assert.Equal(BookCoverPalette.DefaultBookName, snap.Books[0].Name);

                snap.Settings.DarkMode = true;
                snap.Settings.RememberRecentColor("#3a7bd5");
                await store.SaveSettingsAsync(snap.Settings);

                PageIndexEntry page = await store.CreatePageAsync(snap.Books[0].Id, "A3 Seite", PaperConfig.CreateA3(PaperOrientation.Landscape, BgPattern.Grid, 2));
                var text = new TextItem
                {
                    X = 40f, Y = 50f, Width = 200f, Height = 30f,
                    FontFamily = TextFontFamily.Mono, FontSize = 18f, Alignment = TextAlignment.Center,
                    Runs = [new TextRun { Text = "Hallo Welt", Bold = true, Underline = true, ColorKey = "#e53935" }]
                };
                await store.SavePageAsync(page, [text]);
                await store.FlushAsync();
            }

            // Reopen from disk to prove atomic persistence
            using (var storeReload = new LocalLibraryStore(dir))
            {
                LibrarySnapshot reloaded = await storeReload.LoadLibraryAsync();
                Assert.True(reloaded.Settings.DarkMode);
                Assert.True(reloaded.Settings.RecentColors.Contains("#3a7bd5"));
                Assert.Equal(1, reloaded.Pages.Count);
                Assert.True(reloaded.Pages[0].Paper.IsA3Landscape);
                Assert.Equal(2, reloaded.Pages[0].Paper.SheetCount);

                List<CanvasItem> items = await storeReload.LoadPageItemsAsync(reloaded.Pages[0].Id);
                Assert.Equal(1, items.Count);
                TextItem rtText = (TextItem)items[0];
                Assert.Equal("Hallo Welt", rtText.PlainText);
                Assert.Equal(TextFontFamily.Mono, rtText.FontFamily);
                Assert.Equal(TextAlignment.Center, rtText.Alignment);
                Assert.True(rtText.Runs[0].Bold && rtText.Runs[0].Underline);
            }
        }
        finally
        {
            TryDeleteDir(dir);
        }
    }
}
