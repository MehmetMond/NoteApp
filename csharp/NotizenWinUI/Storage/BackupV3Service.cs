using System.Text.Json;
using NotizenWinUI.Models;

namespace NotizenWinUI.Storage;

/// <summary>
/// Result returned after exporting a <c>.notizen</c> Backup v3 archive.
/// </summary>
public sealed record BackupExportResult(
    int BooksExported,
    int PagesExported,
    int ShapesExported,
    int ImagesExported,
    long BytesWritten)
{
    public string FormatGermanSummary()
    {
        static string BooksWord(int n) => n == 1 ? "1 Buch" : $"{n} Bücher";
        static string PagesWord(int n) => n == 1 ? "1 Seite" : $"{n} Seiten";
        static string ShapesWord(int n) => n == 1 ? "1 eigene Form" : $"{n} eigene Formen";

        var parts = new List<string>(2);
        if (PagesExported > 0 || BooksExported > 0)
            parts.Add($"{BooksWord(BooksExported)} mit {PagesWord(PagesExported)}");
        if (ShapesExported > 0)
            parts.Add(ShapesWord(ShapesExported));

        return parts.Count > 0 ? $"{string.Join(" und ", parts)} gesichert" : "Es gibt noch nichts zu sichern";
    }
}

/// <summary>
/// 100% Electron NoteApp v1.6.4 compatible <c>.notizen</c> Backup v3 exporter and
/// v1 / v2 / v3 backward-compatible streaming importer.
/// Exact port of <c>app.js</c> lines 6199-6316.
/// </summary>
public sealed class BackupV3Service
{
    private const byte NewlineByte = (byte)'\n';

    // ---------- Export (.notizen Format 3 NDJSON) ----------

    public static string GetDefaultBackupFileName()
        => $"Notizen-Sicherung-{DateTime.UtcNow:yyyy-MM-dd}.notizen";

    /// <summary>
    /// Exports the entire library to a <c>.notizen</c> Format 3 file atomically.
    /// </summary>
    public async Task<BackupExportResult> ExportToFileAsync(
        LocalLibraryStore store,
        string filePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        string fullPath = Path.GetFullPath(filePath);
        string dir = Path.GetDirectoryName(fullPath) ?? Path.GetTempPath();
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            BackupExportResult result;
            await using (var fs = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                result = await ExportToStreamAsync(store, fs, ct).ConfigureAwait(false);
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
            return result;
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// Writes a valid NoteApp v1.6.4 <c>.notizen</c> Format 3 line-delimited JSON stream:
    /// header -> sorted <c>{k:'book'}</c> -> sorted <c>{k:'shape'}</c> ->
    /// per page: <c>{k:'note'}</c>, <c>{k:'items'}</c>, and <c>{k:'img'}</c> records.
    /// </summary>
    public async Task<BackupExportResult> ExportToStreamAsync(
        LocalLibraryStore store,
        Stream output,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(output);

        await store.FlushAsync(ct: ct).ConfigureAwait(false);

        var (books, pages) = await store.EnsureBooksAsync(ct).ConfigureAwait(false);
        List<CustomShapeTemplate> shapes = await store.GetCustomShapesAsync(ct).ConfigureAwait(false);

        long totalBytes = 0;
        int imagesExported = 0;

        using var lineBuf = new MemoryStream(65536);

        async Task FlushLineAsync()
        {
            lineBuf.WriteByte(NewlineByte);
            byte[] arr = lineBuf.GetBuffer();
            int len = (int)lineBuf.Length;
            await output.WriteAsync(arr.AsMemory(0, len), ct).ConfigureAwait(false);
            totalBytes += len;
            lineBuf.SetLength(0);
        }

        // 1. Header line
        using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
        {
            w.WriteStartObject();
            w.WriteString("app", "notizen");
            w.WriteNumber("format", 3);
            w.WriteNumber("saved", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            w.WriteEndObject();
        }
        await FlushLineAsync().ConfigureAwait(false);

        // 2. Book lines (first, sorted by creation time ascending — matches app.js & tests/books.js)
        for (int i = 0; i < books.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
                WireJsonCodec.WriteBook(w, books[i], includeWireKind: true, includeLocalMeta: false);
            await FlushLineAsync().ConfigureAwait(false);
        }

        // 3. Custom shapes (sorted by creation time ascending)
        for (int i = 0; i < shapes.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
                WireJsonCodec.WriteCustomShape(w, shapes[i], includeWireKind: true, roundPoints: true);
            await FlushLineAsync().ConfigureAwait(false);
        }

        // 4. Pages + Items + Images
        for (int i = 0; i < pages.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            PageIndexEntry page = pages[i];
            string? thumbDataUrl = await store.LoadThumbnailDataUrlAsync(page.Id, ct).ConfigureAwait(false);

            using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
                WireJsonCodec.WritePageIndex(w, page, includeWireKind: true, includeThumbField: true, thumbDataUrlOverride: thumbDataUrl);
            await FlushLineAsync().ConfigureAwait(false);

            List<CanvasItem> items = await store.LoadPageItemsAsync(page.Id, ct).ConfigureAwait(false);
            using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
            {
                w.WriteStartObject();
                w.WriteString("k", "items");
                w.WriteString("n", page.Id);
                w.WritePropertyName("items");
                w.WriteStartArray();
                for (int k = 0; k < items.Count; k++)
                    WireJsonCodec.WriteCanvasItem(w, items[k], pageId: page.Id, roundPoints: true);
                w.WriteEndArray();
                w.WriteEndObject();
            }
            await FlushLineAsync().ConfigureAwait(false);

            List<ImageRecord> images = await store.LoadImagesForPageAsync(page.Id, includeBytes: true, ct).ConfigureAwait(false);
            for (int k = 0; k < images.Count; k++)
            {
                ImageRecord im = images[k];
                if (im.FullBytes == null || im.FullBytes.Length == 0)
                    continue;

                string dataUrl = WireJsonCodec.EncodeDataUrl(im.FullBytes, im.MimeType);
                using (var w = new Utf8JsonWriter(lineBuf, WireJsonCodec.CompactWriterOptions))
                {
                    w.WriteStartObject();
                    w.WriteString("k", "img");
                    w.WriteString("id", im.Id);
                    w.WriteString("n", page.Id);
                    w.WriteNumber("w", im.PixelWidth);
                    w.WriteNumber("h", im.PixelHeight);
                    w.WriteString("data", dataUrl);
                    w.WriteEndObject();
                }
                await FlushLineAsync().ConfigureAwait(false);
                imagesExported++;
            }
        }

        return new BackupExportResult(
            BooksExported: books.Count,
            PagesExported: pages.Count,
            ShapesExported: shapes.Count,
            ImagesExported: imagesExported,
            BytesWritten: totalBytes);
    }

    // ---------- Import / Restore (.notizen Format 1, 2, 3) ----------

    public async Task<BackupImportSummary> ImportFromFileAsync(
        LocalLibraryStore store,
        string filePath,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true);

        return await ImportFromStreamAsync(store, fs, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams and restores a NoteApp <c>.notizen</c> archive (Format 1, 2, or 3) into <paramref name="store"/>,
    /// preserving exact Electron conflict/duplicate semantics:
    /// <list type="bullet">
    ///   <item>Existing local books keep their local name and color (only unknown book IDs are added).</item>
    ///   <item>Custom shapes are validated &amp; normalized via <see cref="WireJsonCodec.TryParseCustomShape"/>; only unknown shape IDs are added.</item>
    ///   <item>Pages with identical <c>updated</c> timestamp are skipped as unchanged.</item>
    ///   <item>Pages where the local copy is newer are imported as copies with new page/image IDs and <c>" (Sicherung)"</c> suffix.</item>
    ///   <item>Old <c>nt.img</c> is transparently migrated to <see cref="NoteCardData.ImageIds"/> and remapped when copied.</item>
    ///   <item>Orphan pages (e.g. Format 1/2 backups) are adopted into <c>"Meine Notizen"</c>.</item>
    /// </list>
    /// </summary>
    public async Task<BackupImportSummary> ImportFromStreamAsync(
        LocalLibraryStore store,
        Stream input,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(input);

        await store.FlushAsync(ct: ct).ConfigureAwait(false);

        int booksImported = 0;
        int pagesRestored = 0;
        int pagesUnchanged = 0;
        int shapesImported = 0;
        int imagesImported = 0;

        var noteMap = new Dictionary<string, BufferedNoteImport>(StringComparer.Ordinal);
        var imgMap = new Dictionary<(string OrigNoteId, string OrigImgId), string>();

        string MapImageId(string origNoteId, string origImgId)
        {
            if (!noteMap.TryGetValue(origNoteId, out BufferedNoteImport? noteInfo) || !noteInfo.IsCopy)
                return origImgId;

            var key = (origNoteId, origImgId);
            if (!imgMap.TryGetValue(key, out string? mapped))
            {
                mapped = IdGenerator.NewId();
                imgMap[key] = mapped;
            }
            return mapped;
        }

        using var reader = new StreamReader(input, WireJsonCodec.Utf8NoBom, detectEncodingFromByteOrderMarks: true, bufferSize: 65536, leaveOpen: true);
        bool firstLine = true;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            string? rawLine = await reader.ReadLineAsync(ct).ConfigureAwait(false);
            if (rawLine == null)
                break;

            string line = rawLine.Trim();
            if (line.Length == 0)
                continue;

            using JsonDocument doc = JsonDocument.Parse(line, WireJsonCodec.LenientDocumentOptions);
            JsonElement r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("Ungültiger Datensatz in der Sicherungsdatei.");

            if (firstLine)
            {
                firstLine = false;

                // Format 1 legacy backup: single JSON object containing { notes: [...] }
                if (r.TryGetProperty("notes", out JsonElement legacyNotes) && legacyNotes.ValueKind == JsonValueKind.Array)
                {
                    var (restored, imgs) = await ImportFormat1NotesAsync(store, legacyNotes, ct).ConfigureAwait(false);
                    pagesRestored += restored;
                    imagesImported += imgs;
                    break;
                }

                string? app = WireJsonCodec.GetString(r, "app");
                if (!string.Equals(app, "notizen", StringComparison.Ordinal))
                    throw new InvalidDataException("Keine Notizen-Sicherung.");
                continue;
            }

            string? kind = WireJsonCodec.GetString(r, "k");
            switch (kind)
            {
                case "book":
                {
                    if (WireJsonCodec.TryParseBook(r, out BookEntry book))
                    {
                        BookEntry? existing = await store.GetBookAsync(book.Id, ct).ConfigureAwait(false);
                        if (existing == null)
                        {
                            await store.SaveBookAsync(book, ct).ConfigureAwait(false);
                            booksImported++;
                        }
                    }
                    break;
                }

                case "shape":
                {
                    CustomShapeTemplate? shape = WireJsonCodec.TryParseCustomShape(r);
                    if (shape != null)
                    {
                        CustomShapeTemplate? existing = await store.GetCustomShapeAsync(shape.Id, ct).ConfigureAwait(false);
                        if (existing == null)
                        {
                            await store.SaveCustomShapeAsync(shape, ct).ConfigureAwait(false);
                            shapesImported++;
                        }
                    }
                    break;
                }

                case "note":
                {
                    if (!WireJsonCodec.TryParsePageIndex(r, out PageIndexEntry meta, out bool hasBookProp))
                        break;

                    string origId = meta.Id;
                    PageIndexEntry? existing = await store.GetPageIndexAsync(origId, ct).ConfigureAwait(false);
                    if (existing != null && existing.UpdatedMs == meta.UpdatedMs)
                    {
                        noteMap[origId] = new BufferedNoteImport(origId, origId, meta, isCopy: false, skip: true);
                        pagesUnchanged++;
                        break;
                    }

                    bool isCopy = existing != null && existing.UpdatedMs > meta.UpdatedMs;
                    string targetId = isCopy ? IdGenerator.NewId() : origId;
                    if (isCopy)
                        meta.Name += " (Sicherung)";
                    if (existing != null && !isCopy && !hasBookProp)
                        meta.BookId = existing.BookId;

                    meta.Id = targetId;
                    noteMap[origId] = new BufferedNoteImport(origId, targetId, meta, isCopy: isCopy, skip: false);
                    break;
                }

                case "items":
                {
                    string? origNoteId = WireJsonCodec.GetString(r, "n");
                    if (string.IsNullOrEmpty(origNoteId)
                        || !noteMap.TryGetValue(origNoteId, out BufferedNoteImport? buffered)
                        || buffered.Skip
                        || buffered.Done)
                        break;

                    var parsedItems = new List<CanvasItem>();
                    if (r.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
                    {
                        int idx = 0;
                        Func<string, string> remap = id => MapImageId(origNoteId, id);
                        foreach (JsonElement itEl in itemsEl.EnumerateArray())
                        {
                            CanvasItem? item = WireJsonCodec.TryParseCanvasItem(itEl, fallbackOrder: idx + 1, remapImageId: remap);
                            if (item != null)
                                parsedItems.Add(item);
                            idx++;
                        }
                    }

                    parsedItems.Sort(static (a, b) => a.Order.CompareTo(b.Order));
                    await store.SavePageAsync(buffered.Meta, parsedItems, ct).ConfigureAwait(false);
                    buffered.Done = true;
                    pagesRestored++;
                    break;
                }

                case "img":
                {
                    string? origNoteId = WireJsonCodec.GetString(r, "n");
                    string? origImgId = WireJsonCodec.GetString(r, "id");
                    string? dataUrl = WireJsonCodec.GetString(r, "data");
                    if (string.IsNullOrEmpty(origNoteId)
                        || string.IsNullOrEmpty(origImgId)
                        || string.IsNullOrEmpty(dataUrl)
                        || !noteMap.TryGetValue(origNoteId, out BufferedNoteImport? buffered)
                        || buffered.Skip)
                        break;

                    var (bytes, mime) = WireJsonCodec.DecodeDataUrl(dataUrl);
                    var record = new ImageRecord
                    {
                        Id = MapImageId(origNoteId, origImgId),
                        PageId = buffered.TargetId,
                        MimeType = mime,
                        PixelWidth = WireJsonCodec.GetInt32(r, "w", 0),
                        PixelHeight = WireJsonCodec.GetInt32(r, "h", 0),
                        FullBytes = bytes
                    };

                    await store.SaveImageAsync(record, ct).ConfigureAwait(false);
                    imagesImported++;
                    break;
                }
            }
        }

        if (firstLine)
            throw new InvalidDataException("Die Sicherungsdatei ist leer.");

        // Commit any pages that appeared as { k: 'note' } without a following { k: 'items' } line
        foreach (BufferedNoteImport buffered in noteMap.Values)
        {
            if (buffered.Skip || buffered.Done)
                continue;

            PageIndexEntry? existing = await store.GetPageIndexAsync(buffered.TargetId, ct).ConfigureAwait(false);
            if (existing == null)
            {
                await store.SavePageAsync(buffered.Meta, Array.Empty<CanvasItem>(), ct).ConfigureAwait(false);
                buffered.Done = true;
                pagesRestored++;
            }
        }

        // Adopt orphan pages (Format 1 / Format 2 backups without book IDs) into "Meine Notizen"
        await store.EnsureBooksAsync(ct).ConfigureAwait(false);

        return new BackupImportSummary(
            BooksImported: booksImported,
            PagesRestored: pagesRestored,
            PagesUnchanged: pagesUnchanged,
            ShapesImported: shapesImported,
            ImagesImported: imagesImported);
    }

    private static async Task<(int PagesRestored, int ImagesImported)> ImportFormat1NotesAsync(
        LocalLibraryStore store,
        JsonElement legacyNotes,
        CancellationToken ct)
    {
        int restored = 0;
        int imagesImported = 0;

        foreach (JsonElement nEl in legacyNotes.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (!WireJsonCodec.TryParsePageIndex(nEl, out PageIndexEntry meta, out _))
                continue;

            PageIndexEntry? existing = await store.GetPageIndexAsync(meta.Id, ct).ConfigureAwait(false);
            if (existing != null && existing.UpdatedMs > meta.UpdatedMs)
            {
                meta.Id = IdGenerator.NewId();
                meta.Name += " (Sicherung)";
            }

            var items = new List<CanvasItem>();
            var images = new List<ImageRecord>();
            var bySrc = new Dictionary<string, string>(StringComparer.Ordinal);

            if (nEl.TryGetProperty("items", out JsonElement itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
            {
                int idx = 0;
                foreach (JsonElement itEl in itemsEl.EnumerateArray())
                {
                    string? t = WireJsonCodec.GetString(itEl, "t");
                    if (string.Equals(t, "i", StringComparison.Ordinal))
                    {
                        string? src = WireJsonCodec.GetString(itEl, "src");
                        if (!string.IsNullOrEmpty(src))
                        {
                            if (!bySrc.TryGetValue(src, out string? imgId))
                            {
                                imgId = IdGenerator.NewId();
                                bySrc[src] = imgId;
                                var (bytes, mime) = WireJsonCodec.DecodeDataUrl(src);
                                images.Add(new ImageRecord
                                {
                                    Id = imgId,
                                    PageId = meta.Id,
                                    MimeType = mime,
                                    FullBytes = bytes
                                });
                            }

                            items.Add(new ImageItem
                            {
                                Id = WireJsonCodec.GetNonEmptyString(itEl, "id") ?? IdGenerator.NewId(),
                                ImageId = imgId,
                                X = WireJsonCodec.GetFloat(itEl, "x", 0f),
                                Y = WireJsonCodec.GetFloat(itEl, "y", 0f),
                                Width = MathF.Max(0f, WireJsonCodec.GetFloat(itEl, "w", 0f)),
                                Height = MathF.Max(0f, WireJsonCodec.GetFloat(itEl, "h", 0f)),
                                GroupId = WireJsonCodec.GetNonEmptyString(itEl, "g"),
                                AttachedToId = WireJsonCodec.GetNonEmptyString(itEl, "on"),
                                Order = idx
                            });
                        }
                    }
                    else
                    {
                        CanvasItem? item = WireJsonCodec.TryParseCanvasItem(itEl, fallbackOrder: idx);
                        if (item != null)
                        {
                            item.Order = idx;
                            items.Add(item);
                        }
                    }

                    idx++;
                }
            }

            await store.SavePageAsync(meta, items, ct).ConfigureAwait(false);
            for (int i = 0; i < images.Count; i++)
            {
                await store.SaveImageAsync(images[i], ct).ConfigureAwait(false);
                imagesImported++;
            }

            restored++;
        }

        return (restored, imagesImported);
    }

    private sealed class BufferedNoteImport
    {
        public string OrigId { get; }
        public string TargetId { get; }
        public PageIndexEntry Meta { get; }
        public bool IsCopy { get; }
        public bool Skip { get; }
        public bool Done { get; set; }

        public BufferedNoteImport(string origId, string targetId, PageIndexEntry meta, bool isCopy, bool skip)
        {
            OrigId = origId;
            TargetId = targetId;
            Meta = meta;
            IsCopy = isCopy;
            Skip = skip;
        }
    }
}
