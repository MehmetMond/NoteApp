using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using NotizenWinUI.Models;

namespace NotizenWinUI.Storage;

/// <summary>
/// Shared 1:1 NoteApp v1.6.4 wire-format JSON codec used by both
/// <see cref="LocalLibraryStore"/> and <see cref="BackupV3Service"/>.
/// Guarantees exact compatibility with Electron NoteApp IndexedDB v4 records
/// and <c>.notizen</c> Backup v1 / v2 / v3 archives.
/// </summary>
public static class WireJsonCodec
{
    public static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static readonly JsonWriterOptions CompactWriterOptions = new()
    {
        Indented = false,
        SkipValidation = false
    };

    public static readonly JsonDocumentOptions LenientDocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    // ---------- Data URL & MIME Helpers ----------

    /// <summary>
    /// Decodes a <c>data:[mime][;base64],&lt;payload&gt;</c> URI into raw bytes and MIME type,
    /// matching <c>dataURLToBlob</c> in <c>app.js</c>.
    /// </summary>
    public static (byte[] Bytes, string MimeType) DecodeDataUrl(string dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl))
            throw new FormatException("Leere Data-URL.");

        int comma = dataUrl.IndexOf(',');
        if (comma < 0)
            throw new FormatException("Ungültige Data-URL (kein Komma gefunden).");

        string head = dataUrl[..comma];
        string body = dataUrl[(comma + 1)..];

        string mime = "application/octet-stream";
        if (head.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            string rest = head[5..];
            int semi = rest.IndexOf(';');
            string parsedMime = (semi >= 0 ? rest[..semi] : rest).Trim();
            if (!string.IsNullOrEmpty(parsedMime))
                mime = parsedMime;
        }

        byte[] bytes;
        if (head.Contains(";base64", StringComparison.OrdinalIgnoreCase))
        {
            bytes = Convert.FromBase64String(body.Trim());
        }
        else
        {
            bytes = Utf8NoBom.GetBytes(Uri.UnescapeDataString(body));
        }

        if (string.Equals(mime, "application/octet-stream", StringComparison.OrdinalIgnoreCase))
        {
            string sniffed = SniffImageMimeType(bytes);
            if (!string.IsNullOrEmpty(sniffed))
                mime = sniffed;
        }

        return (bytes, mime);
    }

    public static string EncodeDataUrl(byte[] bytes, string? mimeType)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        string mime = string.IsNullOrWhiteSpace(mimeType)
            ? SniffImageMimeType(bytes)
            : mimeType.Trim();
        if (string.IsNullOrEmpty(mime))
            mime = "application/octet-stream";

        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    public static string SniffImageMimeType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 8
            && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A)
            return "image/png";

        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return "image/jpeg";

        if (bytes.Length >= 4 && bytes[0] == (byte)'G' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'8')
            return "image/gif";

        if (bytes.Length >= 12
            && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
            && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P')
            return "image/webp";

        if (bytes.Length >= 2 && bytes[0] == (byte)'B' && bytes[1] == (byte)'M')
            return "image/bmp";

        if (bytes.Length >= 4)
        {
            int idx = 0;
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                idx = 3;
            while (idx < bytes.Length && (bytes[idx] == ' ' || bytes[idx] == '\t' || bytes[idx] == '\r' || bytes[idx] == '\n'))
                idx++;
            if (idx + 4 <= bytes.Length && bytes[idx] == (byte)'<')
            {
                string prefix = Encoding.ASCII.GetString(bytes.Slice(idx, Math.Min(32, bytes.Length - idx)));
                if (prefix.StartsWith("<svg", StringComparison.OrdinalIgnoreCase)
                    || prefix.StartsWith("<?xml", StringComparison.OrdinalIgnoreCase))
                    return "image/svg+xml";
            }
        }

        return "application/octet-stream";
    }

    // ---------- Book Serialization ----------

    public static void WriteBook(Utf8JsonWriter w, BookEntry book, bool includeWireKind, bool includeLocalMeta)
    {
        w.WriteStartObject();
        if (includeWireKind) w.WriteString("k", "book");
        w.WriteString("id", book.Id);
        w.WriteString("name", string.IsNullOrWhiteSpace(book.Name) ? BookCoverPalette.DefaultBookName : book.Name);
        w.WriteString("color", BookCoverPalette.IsValidKey(book.ColorKey) ? book.ColorKey : BookCoverPalette.DefaultColorKey);
        w.WriteNumber("created", book.CreatedMs);
        if (includeLocalMeta)
        {
            w.WriteNumber("order", book.Order);
            w.WriteNumber("updated", book.UpdatedMs);
        }
        w.WriteEndObject();
    }

    public static bool TryParseBook(JsonElement el, out BookEntry book)
    {
        book = new BookEntry();
        if (el.ValueKind != JsonValueKind.Object)
            return false;

        string? id = GetString(el, "id");
        if (string.IsNullOrEmpty(id))
            return false;

        string name = GetString(el, "name") ?? "Buch";
        if (string.IsNullOrEmpty(name))
            name = "Buch";

        string? rawColor = GetString(el, "color");
        string color = BookCoverPalette.IsValidKey(rawColor) ? rawColor! : BookCoverPalette.DefaultColorKey;

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long created = GetInt64(el, "created", now);
        if (created == 0 && !el.TryGetProperty("created", out _))
            created = now;

        long updated = GetInt64(el, "updated", created);
        int order = GetInt32(el, "order", 0);

        book = new BookEntry
        {
            Id = id,
            Name = name,
            ColorKey = color,
            CreatedMs = created,
            UpdatedMs = updated,
            Order = order
        };
        return true;
    }

    // ---------- Custom Shape Serialization ----------

    public static void WriteCustomShape(Utf8JsonWriter w, CustomShapeTemplate shape, bool includeWireKind, bool roundPoints)
    {
        w.WriteStartObject();
        if (includeWireKind) w.WriteString("k", "shape");
        w.WriteString("id", shape.Id);
        w.WriteString("name", string.IsNullOrWhiteSpace(shape.Name) ? "Form" : shape.Name);
        w.WriteNumber("created", shape.CreatedMs);
        w.WriteNumber("w", SanitizeDouble(shape.Width, 0.0));
        w.WriteNumber("h", SanitizeDouble(shape.Height, 0.0));
        w.WritePropertyName("strokes");
        w.WriteStartArray();
        for (int i = 0; i < shape.Strokes.Count; i++)
        {
            CustomShapeStroke st = shape.Strokes[i];
            w.WriteStartObject();
            w.WriteString("c", string.IsNullOrWhiteSpace(st.ColorKey) ? "ink" : st.ColorKey);
            w.WriteNumber("w", SanitizeDouble(st.Width, 2.0));
            w.WriteBoolean("hl", st.IsHighlighter);
            WritePointsArray(w, "pts", st.Points, roundPoints);
            if (st.CustomOpacity is > 0f and <= 1f)
                w.WriteNumber("al", SanitizeDouble(st.CustomOpacity.Value, 1.0));
            if (HasValidFilledRanges(st.FilledRanges, st.Points.Count))
                WriteFilledRanges(w, st.FilledRanges!, st.Points.Count);
            if (st.DashStyle != StrokeDashStyle.Solid)
                w.WriteString("ds", st.DashStyle.ToWireKey());
            if (st.FillStyle != ShapeFillStyle.None)
                w.WriteString("fs", st.FillStyle.ToWireKey());
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>
    /// Validates and normalizes a custom shape record from backup or local storage.
    /// Exact 1:1 port of <c>shapeFromBackup(r)</c> in <c>app.js</c> lines 6237-6247.
    /// </summary>
    public static CustomShapeTemplate? TryParseCustomShape(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;

        string? id = GetString(el, "id");
        if (string.IsNullOrEmpty(id))
            return null;

        if (!el.TryGetProperty("strokes", out JsonElement strokesEl) || strokesEl.ValueKind != JsonValueKind.Array)
            return null;

        var strokes = new List<CustomShapeStroke>();
        foreach (JsonElement stEl in strokesEl.EnumerateArray())
        {
            if (stEl.ValueKind != JsonValueKind.Object)
                continue;

            List<StrokePoint>? pts = TryParsePointsStrict(stEl);
            if (pts == null || pts.Count == 0)
                continue;

            string color = GetString(stEl, "c") ?? "ink";
            float rawW = GetFloat(stEl, "w", 2f);
            float width = float.IsFinite(rawW) && rawW > 0f ? rawW : 2f;
            bool hl = GetBool(stEl, "hl", false);

            float? customOpacity = null;
            if (stEl.TryGetProperty("al", out JsonElement alEl) && TryGetFiniteFloat(alEl, out float alVal) && alVal > 0f && alVal <= 1f)
                customOpacity = alVal;

            List<PointRange>? fl = ParseValidFilledRanges(stEl, pts.Count);

            StrokeDashStyle ds = StrokeDashStyle.Solid;
            string? dsStr = GetString(stEl, "ds");
            if (dsStr is "dash" or "dot" && ModelWireKeys.TryParseDashStyle(dsStr, out StrokeDashStyle parsedDs))
                ds = parsedDs;

            ShapeFillStyle fs = ShapeFillStyle.None;
            string? fsStr = GetString(stEl, "fs");
            if (fsStr is "hachure" or "cross" or "solid" && ModelWireKeys.TryParseFillStyle(fsStr, out ShapeFillStyle parsedFs))
                fs = parsedFs;

            strokes.Add(new CustomShapeStroke
            {
                ColorKey = color,
                Width = width,
                IsHighlighter = hl,
                Points = pts,
                CustomOpacity = customOpacity,
                FilledRanges = fl,
                DashStyle = ds,
                FillStyle = fs
            });
        }

        if (strokes.Count == 0)
            return null;

        string rawName = GetString(el, "name") ?? "Form";
        if (string.IsNullOrEmpty(rawName))
            rawName = "Form";
        if (rawName.Length > CustomShapeTemplate.MaxNameLength)
            rawName = rawName[..CustomShapeTemplate.MaxNameLength];

        long created = GetInt64(el, "created", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        if (created == 0)
            created = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        var template = new CustomShapeTemplate
        {
            Id = id,
            Name = rawName,
            CreatedMs = created,
            Strokes = strokes
        };
        template.NormalizeOriginAndSize();
        return template;
    }

    // ---------- Page / Note Index Serialization ----------

    public static void WritePageIndex(
        Utf8JsonWriter w,
        PageIndexEntry page,
        bool includeWireKind,
        bool includeThumbField,
        string? thumbDataUrlOverride = null)
    {
        w.WriteStartObject();
        if (includeWireKind) w.WriteString("k", "note");
        w.WriteString("id", page.Id);
        w.WriteString("name", string.IsNullOrEmpty(page.Name) ? "Notiz" : page.Name);
        w.WriteNumber("created", page.CreatedMs);
        w.WriteNumber("updated", page.UpdatedMs);

        if (includeThumbField)
        {
            string? thumb = thumbDataUrlOverride ?? page.ThumbnailDataUrl;
            if (!string.IsNullOrEmpty(thumb))
                w.WriteString("thumb", thumb);
            else
                w.WriteNull("thumb");
        }

        w.WriteString("bg", page.Background.ToWireKey());

        if (page.View != null)
        {
            w.WritePropertyName("view");
            w.WriteStartObject();
            w.WriteNumber("tx", SanitizeDouble(page.View.Tx, 0.0));
            w.WriteNumber("ty", SanitizeDouble(page.View.Ty, 0.0));
            w.WriteNumber("z", Math.Clamp(SanitizeDouble(page.View.Zoom, 1.0), ViewState.MinZoom, ViewState.MaxZoom));
            w.WriteEndObject();
        }
        else if (includeWireKind)
        {
            w.WriteNull("view");
        }

        if (!string.IsNullOrEmpty(page.BookId))
            w.WriteString("book", page.BookId);

        if (page.Paper.HasFixedPaper)
        {
            w.WritePropertyName("paper");
            w.WriteStartObject();
            w.WriteString("f", page.Paper.Format.ToWireKey());
            w.WriteString("o", page.Paper.Orientation.ToWireKey());
            w.WriteNumber("n", page.Paper.EffectiveSheetCount);
            if (page.Paper.IsCornell)
                w.WriteString("t", "cornell");
            w.WriteEndObject();
        }

        w.WriteEndObject();
    }

    public static bool TryParsePageIndex(JsonElement el, out PageIndexEntry page, out bool hasBookProperty)
    {
        page = new PageIndexEntry();
        hasBookProperty = false;
        if (el.ValueKind != JsonValueKind.Object)
            return false;

        string? id = GetString(el, "id");
        if (string.IsNullOrEmpty(id))
            id = IdGenerator.NewId();

        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long updated = GetInt64(el, "updated", now);
        long created = GetInt64(el, "created", updated);

        string name = GetString(el, "name") ?? "Notiz";
        if (string.IsNullOrEmpty(name))
            name = "Notiz";

        BgPattern bg = BgPattern.Dots;
        if (ModelWireKeys.TryParseBgPattern(GetString(el, "bg"), out BgPattern parsedBg))
            bg = parsedBg;

        PaperConfig paper = PaperConfig.CreateInfinite(bg);
        if (el.TryGetProperty("paper", out JsonElement paperEl) && paperEl.ValueKind == JsonValueKind.Object)
        {
            string? fStr = GetString(paperEl, "f");
            if (ModelWireKeys.TryParsePaperFormat(fStr, out PaperFormat fmt) && fmt != PaperFormat.Infinite)
            {
                ModelWireKeys.TryParsePaperOrientation(GetString(paperEl, "o"), out PaperOrientation ori);
                int sheets = Math.Max(1, GetInt32(paperEl, "n", 1));
                ModelWireKeys.TryParsePaperTemplate(GetString(paperEl, "t"), out PaperTemplate tmpl);
                if (tmpl == PaperTemplate.Cornell && (fmt != PaperFormat.A4 || ori != PaperOrientation.Portrait))
                    tmpl = PaperTemplate.Standard;

                paper = new PaperConfig
                {
                    Format = fmt,
                    Orientation = ori,
                    Template = tmpl,
                    Pattern = bg,
                    SheetCount = sheets
                };
            }
        }

        ViewState? view = null;
        if (el.TryGetProperty("view", out JsonElement viewEl) && viewEl.ValueKind == JsonValueKind.Object)
        {
            float tx = GetFloat(viewEl, "tx", 0f);
            float ty = GetFloat(viewEl, "ty", 0f);
            float z = Math.Clamp(GetFloat(viewEl, "z", 1f), ViewState.MinZoom, ViewState.MaxZoom);
            view = new ViewState { Tx = tx, Ty = ty, Zoom = z };
        }
        else if (paper.IsInfinite)
        {
            view = new ViewState();
        }

        string bookId = string.Empty;
        if (el.TryGetProperty("book", out JsonElement bookEl))
        {
            hasBookProperty = true;
            if (bookEl.ValueKind == JsonValueKind.String)
                bookId = bookEl.GetString() ?? string.Empty;
        }

        string? thumb = GetString(el, "thumb");

        page = new PageIndexEntry
        {
            Id = id,
            BookId = bookId,
            Name = name,
            CreatedMs = created,
            UpdatedMs = updated,
            Background = bg,
            Paper = paper,
            View = view,
            ThumbnailDataUrl = thumb
        };
        return true;
    }

    // ---------- CanvasItem Serialization ----------

    public static void WriteCanvasItem(Utf8JsonWriter w, CanvasItem item, string? pageId, bool roundPoints)
    {
        switch (item)
        {
            case StrokeItem s:
                WriteStrokeItem(w, s, pageId, roundPoints);
                break;
            case ImageItem img:
                WriteImageItem(w, img, pageId);
                break;
            case TextItem txt:
                WriteTextItem(w, txt, pageId);
                break;
            default:
                throw new NotSupportedException($"Nicht unterstützter Elementtyp: {item.GetType().Name}");
        }
    }

    private static void WriteStrokeItem(Utf8JsonWriter w, StrokeItem s, string? pageId, bool roundPoints)
    {
        if (s.Bounds.IsEmpty && s.Points.Count > 0)
            s.RecomputeBounds();

        w.WriteStartObject();
        w.WriteString("t", "s");
        w.WriteString("id", s.Id);
        w.WriteString("c", string.IsNullOrWhiteSpace(s.ColorKey) ? "ink" : s.ColorKey);
        w.WriteNumber("w", SanitizeDouble(s.Width, 3.5));
        w.WriteBoolean("hl", s.IsHighlighter);
        WritePointsArray(w, "pts", s.Points, roundPoints);

        if (!s.Bounds.IsEmpty)
        {
            w.WritePropertyName("bb");
            w.WriteStartArray();
            w.WriteNumberValue(SanitizeDouble(s.Bounds.Left, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Bounds.Top, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Bounds.Right, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Bounds.Bottom, 0.0));
            w.WriteEndArray();
        }

        if (s.CustomOpacity is > 0f and <= 1f)
            w.WriteNumber("al", SanitizeDouble(s.CustomOpacity.Value, 1.0));

        if (s.TapePattern.HasValue)
        {
            w.WriteString("tp", s.TapePattern.Value.ToWireKey());
            w.WriteBoolean("hid", s.IsTapeCovered);
        }

        string? wireKind = s.WireKind;
        if (!string.IsNullOrEmpty(wireKind))
            w.WriteString("k", wireKind);

        if (s.DashStyle != StrokeDashStyle.Solid)
            w.WriteString("ds", s.DashStyle.ToWireKey());

        if (s.FillStyle != ShapeFillStyle.None)
            w.WriteString("fs", s.FillStyle.ToWireKey());

        if (HasValidFilledRanges(s.FilledRanges, s.Points.Count))
            WriteFilledRanges(w, s.FilledRanges!, s.Points.Count);

        if (s.ShapeMeta != null)
        {
            w.WritePropertyName("sh");
            w.WriteStartObject();
            WriteVec2(w, "a", s.ShapeMeta.A);
            WriteVec2(w, "b", s.ShapeMeta.B);
            w.WriteNumber("rnd", s.ShapeMeta.Rounded ? 1 : 0);
            w.WriteNumber("sl", (int)s.ShapeMeta.Sloppiness);
            w.WriteNumber("seed", s.ShapeMeta.Seed);
            if (s.ShapeMeta.BendMidpoint.HasValue)
                WriteVec2(w, "m", s.ShapeMeta.BendMidpoint.Value);
            w.WriteEndObject();
        }

        if (s.Graph != null)
        {
            w.WritePropertyName("gr");
            w.WriteStartObject();
            w.WriteString("k", s.Graph.Kind.ToWireKey());
            w.WritePropertyName("b");
            w.WriteStartArray();
            w.WriteNumberValue(SanitizeDouble(s.Graph.Box.Left, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Graph.Box.Top, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Graph.Box.Right, 0.0));
            w.WriteNumberValue(SanitizeDouble(s.Graph.Box.Bottom, 0.0));
            w.WriteEndArray();
            WriteVec2(w, "o", s.Graph.Origin);
            w.WriteNumber("G", SanitizeDouble(s.Graph.GridSpacing, PaperConfig.GridSpacing));
            w.WriteNumber("f", SanitizeDouble(s.Graph.ScaleFactor, 1.0));
            w.WriteNumber("step", SanitizeDouble(s.Graph.TickStep, 1.0));
            w.WriteString("lx", s.Graph.LabelX ?? string.Empty);
            w.WriteString("ly", s.Graph.LabelY ?? string.Empty);
            w.WriteString("lz", s.Graph.LabelZ ?? string.Empty);
            w.WriteEndObject();
        }

        if (s.Note != null)
        {
            w.WritePropertyName("nt");
            w.WriteStartObject();
            w.WriteString("text", s.Note.Text ?? string.Empty);
            w.WritePropertyName("imgs");
            w.WriteStartArray();
            for (int i = 0; i < s.Note.ImageIds.Count; i++)
                w.WriteStringValue(s.Note.ImageIds[i]);
            w.WriteEndArray();
            w.WritePropertyName("ink");
            w.WriteStartArray();
            for (int i = 0; i < s.Note.InkStrokes.Count; i++)
            {
                NoteInkStroke ink = s.Note.InkStrokes[i];
                w.WriteStartObject();
                if (!string.IsNullOrEmpty(ink.Id))
                    w.WriteString("id", ink.Id);
                w.WriteString("c", string.IsNullOrWhiteSpace(ink.ColorKey) ? "ink" : ink.ColorKey);
                w.WriteNumber("w", SanitizeDouble(ink.Width, 3.5));
                WritePointsArray(w, "pts", ink.Points, roundPoints);
                if (ink.IsHighlighter)
                    w.WriteBoolean("hl", true);
                if (ink.TapePattern.HasValue)
                {
                    w.WriteString("tp", ink.TapePattern.Value.ToWireKey());
                    w.WriteBoolean("hid", ink.IsTapeCovered);
                }
                else if (ink.CustomOpacity is > 0f and <= 1f)
                {
                    w.WriteNumber("al", SanitizeDouble(ink.CustomOpacity.Value, 1.0));
                }
                if (!string.IsNullOrEmpty(ink.AttachedToId))
                    w.WriteString("on", ink.AttachedToId);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }

        WriteCommonItemFooter(w, s, pageId);
        w.WriteEndObject();
    }

    private static void WriteImageItem(Utf8JsonWriter w, ImageItem img, string? pageId)
    {
        w.WriteStartObject();
        w.WriteString("t", "i");
        w.WriteString("id", img.Id);
        w.WriteString("img", img.ImageId);
        w.WriteNumber("x", SanitizeDouble(img.X, 0.0));
        w.WriteNumber("y", SanitizeDouble(img.Y, 0.0));
        w.WriteNumber("w", SanitizeDouble(img.Width, 0.0));
        w.WriteNumber("h", SanitizeDouble(img.Height, 0.0));
        if (!string.IsNullOrEmpty(img.PdfFileName))
            w.WriteString("pdf", img.PdfFileName);
        if (img.PdfPageNumber.HasValue)
            w.WriteNumber("page", img.PdfPageNumber.Value);
        WriteCommonItemFooter(w, img, pageId);
        w.WriteEndObject();
    }

    private static void WriteTextItem(Utf8JsonWriter w, TextItem txt, string? pageId)
    {
        w.WriteStartObject();
        w.WriteString("t", "x");
        w.WriteString("id", txt.Id);
        w.WriteNumber("x", SanitizeDouble(txt.X, 0.0));
        w.WriteNumber("y", SanitizeDouble(txt.Y, 0.0));
        w.WriteNumber("w", SanitizeDouble(txt.Width, 240.0));
        w.WriteNumber("h", SanitizeDouble(txt.Height, 27.0));
        w.WriteString("ff", txt.FontFamily.ToWireKey());
        w.WriteNumber("fs", SanitizeDouble(txt.FontSize, 20.0));
        w.WriteString("c", string.IsNullOrWhiteSpace(txt.ColorKey) ? "ink" : txt.ColorKey);
        if (txt.Alignment != TextAlignment.Left)
            w.WriteString("al", txt.Alignment.ToWireKey());

        w.WritePropertyName("runs");
        w.WriteStartArray();
        for (int i = 0; i < txt.Runs.Count; i++)
        {
            TextRun run = txt.Runs[i];
            w.WriteStartObject();
            w.WriteString("s", run.Text ?? string.Empty);
            if (run.Bold) w.WriteBoolean("b", true);
            if (run.Italic) w.WriteBoolean("i", true);
            if (run.Underline) w.WriteBoolean("u", true);
            if (run.Strikethrough) w.WriteBoolean("k", true);
            if (!string.IsNullOrEmpty(run.ColorKey)) w.WriteString("c", run.ColorKey);
            w.WriteEndObject();
        }
        w.WriteEndArray();

        WriteCommonItemFooter(w, txt, pageId);
        w.WriteEndObject();
    }

    private static void WriteCommonItemFooter(Utf8JsonWriter w, CanvasItem item, string? pageId)
    {
        if (!string.IsNullOrEmpty(item.GroupId))
            w.WriteString("g", item.GroupId);
        if (!string.IsNullOrEmpty(item.AttachedToId))
            w.WriteString("on", item.AttachedToId);
        w.WriteNumber("o", double.IsFinite(item.Order) ? item.Order : 0.0);
        if (!string.IsNullOrEmpty(pageId))
            w.WriteString("n", pageId);
    }

    public static CanvasItem? TryParseCanvasItem(JsonElement el, double fallbackOrder = 0.0, Func<string, string>? remapImageId = null)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;

        string? t = GetString(el, "t");
        if (string.Equals(t, "i", StringComparison.Ordinal))
            return ParseImageItem(el, fallbackOrder, remapImageId);
        if (string.Equals(t, "x", StringComparison.Ordinal))
            return ParseTextItem(el, fallbackOrder);

        // Matches app.js `isBox`: anything other than 'i' and 'x' (including omitted 't') is a stroke.
        return ParseStrokeItem(el, fallbackOrder, remapImageId);
    }

    private static ImageItem ParseImageItem(JsonElement el, double fallbackOrder, Func<string, string>? remapImageId)
    {
        string rawImg = GetString(el, "img") ?? string.Empty;
        string imgId = !string.IsNullOrEmpty(rawImg) && remapImageId != null ? remapImageId(rawImg) : rawImg;

        int? pdfPage = null;
        if (el.TryGetProperty("page", out JsonElement pageEl) && pageEl.ValueKind == JsonValueKind.Number && pageEl.TryGetInt32(out int p))
            pdfPage = p;

        return new ImageItem
        {
            Id = GetNonEmptyString(el, "id") ?? IdGenerator.NewId(),
            ImageId = imgId,
            X = GetFloat(el, "x", 0f),
            Y = GetFloat(el, "y", 0f),
            Width = MathF.Max(0f, GetFloat(el, "w", 0f)),
            Height = MathF.Max(0f, GetFloat(el, "h", 0f)),
            PdfFileName = GetString(el, "pdf"),
            PdfPageNumber = pdfPage,
            GroupId = GetNonEmptyString(el, "g"),
            AttachedToId = GetNonEmptyString(el, "on"),
            Order = GetDouble(el, "o", fallbackOrder)
        };
    }

    private static TextItem ParseTextItem(JsonElement el, double fallbackOrder)
    {
        ModelWireKeys.TryParseTextFontFamily(GetString(el, "ff"), out TextFontFamily ff);
        ModelWireKeys.TryParseTextAlignment(GetString(el, "al"), out TextAlignment al);

        float fs = GetFloat(el, "fs", 20f);
        if (!float.IsFinite(fs) || fs <= 0f) fs = 20f;

        var runs = new List<TextRun>();
        if (el.TryGetProperty("runs", out JsonElement runsEl) && runsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement rEl in runsEl.EnumerateArray())
            {
                if (rEl.ValueKind != JsonValueKind.Object) continue;
                runs.Add(new TextRun
                {
                    Text = GetString(rEl, "s") ?? string.Empty,
                    Bold = GetBool(rEl, "b", false),
                    Italic = GetBool(rEl, "i", false),
                    Underline = GetBool(rEl, "u", false),
                    Strikethrough = GetBool(rEl, "k", false),
                    ColorKey = GetNonEmptyString(rEl, "c")
                });
            }
        }

        return new TextItem
        {
            Id = GetNonEmptyString(el, "id") ?? IdGenerator.NewId(),
            X = GetFloat(el, "x", 0f),
            Y = GetFloat(el, "y", 0f),
            Width = MathF.Max(1f, GetFloat(el, "w", 240f)),
            Height = MathF.Max(1f, GetFloat(el, "h", fs * AppPalette.TextLineHeightMultiplier)),
            FontFamily = ff,
            FontSize = fs,
            ColorKey = GetNonEmptyString(el, "c") ?? "ink",
            Alignment = al,
            Runs = runs,
            GroupId = GetNonEmptyString(el, "g"),
            AttachedToId = GetNonEmptyString(el, "on"),
            Order = GetDouble(el, "o", fallbackOrder)
        };
    }

    private static StrokeItem? ParseStrokeItem(JsonElement el, double fallbackOrder, Func<string, string>? remapImageId)
    {
        List<StrokePoint> pts = ParsePointsLenient(el);
        if (pts.Count == 0 && !el.TryGetProperty("nt", out _))
            return null;

        float width = GetFloat(el, "w", 3.5f);
        if (!float.IsFinite(width) || width <= 0f) width = 3.5f;

        float? customOpacity = null;
        if (el.TryGetProperty("al", out JsonElement alEl) && TryGetFiniteFloat(alEl, out float alVal) && alVal > 0f && alVal <= 1f)
            customOpacity = alVal;

        TapePattern? tapePattern = null;
        string? tpStr = GetString(el, "tp");
        if (!string.IsNullOrEmpty(tpStr) && ModelWireKeys.TryParseTapePattern(tpStr, out TapePattern parsedTp))
            tapePattern = parsedTp;

        // Matches app.js `covered(it)`: true unless hid === false
        bool tapeCovered = GetBool(el, "hid", true);

        StrokeDashStyle ds = StrokeDashStyle.Solid;
        if (ModelWireKeys.TryParseDashStyle(GetString(el, "ds"), out StrokeDashStyle parsedDs))
            ds = parsedDs;

        ShapeFillStyle fs = ShapeFillStyle.None;
        if (ModelWireKeys.TryParseFillStyle(GetString(el, "fs"), out ShapeFillStyle parsedFs))
            fs = parsedFs;

        List<PointRange>? fl = ParseValidFilledRanges(el, pts.Count);
        ShapeMeta? shapeMeta = ParseShapeMeta(el);
        GraphMeta? graphMeta = ParseGraphMeta(el);
        NoteCardData? noteData = ParseNoteCardData(el, remapImageId);

        var stroke = new StrokeItem
        {
            Id = GetNonEmptyString(el, "id") ?? IdGenerator.NewId(),
            Points = pts,
            ColorKey = GetNonEmptyString(el, "c") ?? "ink",
            Width = width,
            CustomOpacity = customOpacity,
            IsHighlighter = GetBool(el, "hl", false),
            TapePattern = tapePattern,
            IsTapeCovered = tapeCovered,
            DashStyle = ds,
            FillStyle = fs,
            FilledRanges = fl,
            ShapeMeta = shapeMeta,
            Graph = graphMeta,
            Note = noteData,
            GroupId = GetNonEmptyString(el, "g"),
            AttachedToId = GetNonEmptyString(el, "on"),
            Order = GetDouble(el, "o", fallbackOrder)
        };

        stroke.SetWireKind(GetString(el, "k"));
        stroke.RecomputeBounds();
        return stroke;
    }

    private static ShapeMeta? ParseShapeMeta(JsonElement strokeEl)
    {
        if (!strokeEl.TryGetProperty("sh", out JsonElement shEl) || shEl.ValueKind != JsonValueKind.Object)
            return null;

        if (!TryGetVec2(shEl, "a", out Vector2 a) || !TryGetVec2(shEl, "b", out Vector2 b))
            return null;

        bool rounded = false;
        if (shEl.TryGetProperty("rnd", out JsonElement rndEl))
        {
            rounded = rndEl.ValueKind == JsonValueKind.True
                || (rndEl.ValueKind == JsonValueKind.Number && rndEl.TryGetDouble(out double rv) && rv != 0.0);
        }

        int slInt = GetInt32(shEl, "sl", 0);
        ShapeSloppiness sl = slInt switch
        {
            1 => ShapeSloppiness.HandDrawn,
            2 => ShapeSloppiness.Sketchy,
            _ => ShapeSloppiness.Exact
        };

        uint seed = 1u;
        if (shEl.TryGetProperty("seed", out JsonElement seedEl) && seedEl.ValueKind == JsonValueKind.Number)
        {
            if (seedEl.TryGetUInt32(out uint u))
                seed = u;
            else if (seedEl.TryGetInt64(out long l))
                seed = unchecked((uint)l);
            else if (seedEl.TryGetDouble(out double d) && double.IsFinite(d))
                seed = unchecked((uint)(long)d);
        }

        Vector2? bendMid = TryGetVec2(shEl, "m", out Vector2 m) ? m : null;

        return new ShapeMeta
        {
            A = a,
            B = b,
            Rounded = rounded,
            Sloppiness = sl,
            Seed = seed,
            BendMidpoint = bendMid
        };
    }

    private static GraphMeta? ParseGraphMeta(JsonElement strokeEl)
    {
        if (!strokeEl.TryGetProperty("gr", out JsonElement grEl) || grEl.ValueKind != JsonValueKind.Object)
            return null;

        ShapeKind kind = ShapeKind.Axes2;
        if (ModelWireKeys.TryParseShapeKind(GetString(grEl, "k"), out ShapeKind parsedKind) && parsedKind.IsGraph())
            kind = parsedKind;

        WorldRect box = WorldRect.Empty;
        if (grEl.TryGetProperty("b", out JsonElement bEl) && bEl.ValueKind == JsonValueKind.Array && bEl.GetArrayLength() >= 4)
        {
            if (TryGetFiniteFloat(bEl[0], out float x0)
                && TryGetFiniteFloat(bEl[1], out float y0)
                && TryGetFiniteFloat(bEl[2], out float x1)
                && TryGetFiniteFloat(bEl[3], out float y1))
            {
                box = new WorldRect(x0, y0, x1, y1);
            }
        }

        TryGetVec2(grEl, "o", out Vector2 origin);
        float gridSpacing = GetFloat(grEl, "G", PaperConfig.GridSpacing);
        if (!float.IsFinite(gridSpacing) || gridSpacing <= 0f) gridSpacing = PaperConfig.GridSpacing;
        float scaleFactor = GetFloat(grEl, "f", 1f);
        if (!float.IsFinite(scaleFactor) || scaleFactor <= 0f) scaleFactor = 1f;
        float step = GetFloat(grEl, "step", 1f);
        if (!float.IsFinite(step) || step <= 0f) step = 1f;

        return new GraphMeta
        {
            Kind = kind,
            Box = box,
            Origin = origin,
            GridSpacing = gridSpacing,
            ScaleFactor = scaleFactor,
            TickStep = step,
            LabelX = GetString(grEl, "lx") ?? "x",
            LabelY = GetString(grEl, "ly") ?? "y",
            LabelZ = GetString(grEl, "lz") ?? "z"
        };
    }

    private static NoteCardData? ParseNoteCardData(JsonElement strokeEl, Func<string, string>? remapImageId)
    {
        if (!strokeEl.TryGetProperty("nt", out JsonElement ntEl) || ntEl.ValueKind != JsonValueKind.Object)
            return null;

        string text = GetString(ntEl, "text") ?? string.Empty;
        var imageIds = new List<string>();

        if (ntEl.TryGetProperty("imgs", out JsonElement imgsEl) && imgsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement idEl in imgsEl.EnumerateArray())
            {
                if (idEl.ValueKind == JsonValueKind.String)
                {
                    string? rawId = idEl.GetString();
                    if (!string.IsNullOrEmpty(rawId))
                        imageIds.Add(remapImageId != null ? remapImageId(rawId) : rawId);
                }
            }
        }
        else if (ntEl.TryGetProperty("img", out JsonElement singleImgEl) && singleImgEl.ValueKind == JsonValueKind.String)
        {
            // Backward compatibility: earlier NoteApp versions stored a single `nt.img` string.
            string? rawId = singleImgEl.GetString();
            if (!string.IsNullOrEmpty(rawId))
                imageIds.Add(remapImageId != null ? remapImageId(rawId) : rawId);
        }

        var inkStrokes = new List<NoteInkStroke>();
        if (ntEl.TryGetProperty("ink", out JsonElement inkEl) && inkEl.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement sEl in inkEl.EnumerateArray())
            {
                if (sEl.ValueKind != JsonValueKind.Object) continue;
                List<StrokePoint> pts = ParsePointsLenient(sEl);
                if (pts.Count == 0) continue;

                float w = GetFloat(sEl, "w", 3.5f);
                if (!float.IsFinite(w) || w <= 0f) w = 3.5f;

                float? customOpacity = null;
                if (sEl.TryGetProperty("al", out JsonElement alEl) && TryGetFiniteFloat(alEl, out float alVal) && alVal > 0f && alVal <= 1f)
                    customOpacity = alVal;

                TapePattern? tp = null;
                string? tpStr = GetString(sEl, "tp");
                if (!string.IsNullOrEmpty(tpStr) && ModelWireKeys.TryParseTapePattern(tpStr, out TapePattern parsedTp))
                    tp = parsedTp;

                inkStrokes.Add(new NoteInkStroke
                {
                    Id = GetNonEmptyString(sEl, "id"),
                    Points = pts,
                    ColorKey = GetNonEmptyString(sEl, "c") ?? "ink",
                    Width = w,
                    IsHighlighter = GetBool(sEl, "hl", false),
                    CustomOpacity = customOpacity,
                    TapePattern = tp,
                    IsTapeCovered = GetBool(sEl, "hid", true),
                    AttachedToId = GetNonEmptyString(sEl, "on")
                });
            }
        }

        return new NoteCardData
        {
            Text = text,
            ImageIds = imageIds,
            InkStrokes = inkStrokes
        };
    }

    // ---------- AppSettings Serialization (for library.json) ----------

    public static void WriteAppSettings(Utf8JsonWriter w, AppSettings s)
    {
        w.WriteStartObject();
        w.WriteBoolean("darkMode", s.DarkMode);
        w.WriteBoolean("fingerDraw", s.FingerDraw);
        w.WriteBoolean("snapToGrid", s.SnapToGrid);
        WriteFloatArray(w, "smoothPresets", s.SmoothPresets);
        w.WriteNumber("smoothIndex", s.SmoothIndex);
        w.WriteNumber("penOpacity", SanitizeDouble(s.PenOpacity, AppPalette.PenAlphaDefault));
        w.WriteNumber("highlighterOpacity", SanitizeDouble(s.HighlighterOpacity, AppPalette.HighlighterAlphaLight));
        w.WriteString("penColor", s.PenColor);
        w.WriteString("highlighterColor", s.HighlighterColor);
        w.WriteString("tapeColor", s.TapeColor);
        WriteFloatArray(w, "penWidthPresets", s.PenWidthPresets);
        WriteFloatArray(w, "highlighterWidthPresets", s.HighlighterWidthPresets);
        WriteFloatArray(w, "tapeWidthPresets", s.TapeWidthPresets);
        w.WriteNumber("penSizeIndex", s.PenSizeIndex);
        w.WriteNumber("highlighterSizeIndex", s.HighlighterSizeIndex);
        w.WriteNumber("tapeSizeIndex", s.TapeSizeIndex);
        w.WriteString("tapePattern", s.TapePattern.ToWireKey());
        w.WriteBoolean("highlighterStraight", s.HighlighterStraight);
        w.WriteBoolean("tapeStraight", s.TapeStraight);
        w.WriteString("activeShapeKey", s.ActiveShapeKey);

        w.WritePropertyName("graph");
        w.WriteStartObject();
        w.WriteNumber("step", SanitizeDouble(s.Graph.Step, 1.0));
        w.WriteString("lx", s.Graph.LabelX);
        w.WriteString("ly", s.Graph.LabelY);
        w.WriteString("lx3", s.Graph.LabelX3D);
        w.WriteString("ly3", s.Graph.LabelY3D);
        w.WriteString("lz", s.Graph.LabelZ3D);
        w.WriteEndObject();

        w.WritePropertyName("shapeStyle");
        w.WriteStartObject();
        w.WriteString("ds", s.ShapeStyle.DashStyle.ToWireKey());
        w.WriteNumber("rnd", s.ShapeStyle.Rounded ? 1 : 0);
        w.WriteNumber("sl", (int)s.ShapeStyle.Sloppiness);
        w.WriteString("fs", s.ShapeStyle.FillStyle.ToWireKey());
        w.WriteEndObject();

        w.WritePropertyName("text");
        w.WriteStartObject();
        w.WriteString("ff", s.Text.FontFamily.ToWireKey());
        w.WriteNumber("fs", SanitizeDouble(s.Text.FontSize, 20.0));
        w.WriteString("al", s.Text.Alignment.ToWireKey());
        w.WriteEndObject();

        w.WritePropertyName("lastPaper");
        w.WriteStartObject();
        w.WriteString("f", s.LastPaper.Format.ToWireKey());
        w.WriteString("o", s.LastPaper.Orientation.ToWireKey());
        if (s.LastPaper.Template == PaperTemplate.Cornell)
            w.WriteString("t", "cornell");
        w.WriteEndObject();

        w.WritePropertyName("recentColors");
        w.WriteStartArray();
        for (int i = 0; i < s.RecentColors.Count; i++)
            w.WriteStringValue(s.RecentColors[i]);
        w.WriteEndArray();

        w.WriteBoolean("showPerfHud", s.ShowPerfHud);
        w.WriteEndObject();
    }

    public static AppSettings ParseAppSettings(JsonElement el)
    {
        var s = new AppSettings();
        if (el.ValueKind != JsonValueKind.Object)
        {
            s.Sanitize();
            return s;
        }

        s.DarkMode = GetBool(el, "darkMode", s.DarkMode);
        s.FingerDraw = GetBool(el, "fingerDraw", s.FingerDraw);
        s.SnapToGrid = GetBool(el, "snapToGrid", s.SnapToGrid);

        if (TryReadFloatArray(el, "smoothPresets", out float[] smoothPresets))
            s.SmoothPresets = smoothPresets;
        s.SmoothIndex = GetInt32(el, "smoothIndex", s.SmoothIndex);
        s.PenOpacity = GetFloat(el, "penOpacity", s.PenOpacity);
        s.HighlighterOpacity = GetFloat(el, "highlighterOpacity", s.HighlighterOpacity);
        s.PenColor = GetNonEmptyString(el, "penColor") ?? s.PenColor;
        s.HighlighterColor = GetNonEmptyString(el, "highlighterColor") ?? s.HighlighterColor;
        s.TapeColor = GetNonEmptyString(el, "tapeColor") ?? s.TapeColor;

        if (TryReadFloatArray(el, "penWidthPresets", out float[] penPresets))
            s.PenWidthPresets = penPresets;
        if (TryReadFloatArray(el, "highlighterWidthPresets", out float[] hlPresets))
            s.HighlighterWidthPresets = hlPresets;
        if (TryReadFloatArray(el, "tapeWidthPresets", out float[] tapePresets))
            s.TapeWidthPresets = tapePresets;

        s.PenSizeIndex = GetInt32(el, "penSizeIndex", s.PenSizeIndex);
        s.HighlighterSizeIndex = GetInt32(el, "highlighterSizeIndex", s.HighlighterSizeIndex);
        s.TapeSizeIndex = GetInt32(el, "tapeSizeIndex", s.TapeSizeIndex);

        if (ModelWireKeys.TryParseTapePattern(GetString(el, "tapePattern"), out TapePattern tp))
            s.TapePattern = tp;
        s.HighlighterStraight = GetBool(el, "highlighterStraight", s.HighlighterStraight);
        s.TapeStraight = GetBool(el, "tapeStraight", s.TapeStraight);
        s.ActiveShapeKey = GetNonEmptyString(el, "activeShapeKey") ?? s.ActiveShapeKey;

        if (el.TryGetProperty("graph", out JsonElement gEl) && gEl.ValueKind == JsonValueKind.Object)
        {
            s.Graph.Step = GetFloat(gEl, "step", s.Graph.Step);
            s.Graph.LabelX = GetString(gEl, "lx") ?? s.Graph.LabelX;
            s.Graph.LabelY = GetString(gEl, "ly") ?? s.Graph.LabelY;
            s.Graph.LabelX3D = GetString(gEl, "lx3") ?? s.Graph.LabelX3D;
            s.Graph.LabelY3D = GetString(gEl, "ly3") ?? s.Graph.LabelY3D;
            s.Graph.LabelZ3D = GetString(gEl, "lz") ?? s.Graph.LabelZ3D;
        }

        if (el.TryGetProperty("shapeStyle", out JsonElement ssEl) && ssEl.ValueKind == JsonValueKind.Object)
        {
            if (ModelWireKeys.TryParseDashStyle(GetString(ssEl, "ds"), out StrokeDashStyle ds))
                s.ShapeStyle.DashStyle = ds;
            if (ssEl.TryGetProperty("rnd", out JsonElement rEl))
                s.ShapeStyle.Rounded = rEl.ValueKind == JsonValueKind.True || (rEl.ValueKind == JsonValueKind.Number && rEl.TryGetDouble(out double rv) && rv != 0);
            int slInt = GetInt32(ssEl, "sl", 0);
            s.ShapeStyle.Sloppiness = slInt switch { 1 => ShapeSloppiness.HandDrawn, 2 => ShapeSloppiness.Sketchy, _ => ShapeSloppiness.Exact };
            if (ModelWireKeys.TryParseFillStyle(GetString(ssEl, "fs"), out ShapeFillStyle fs))
                s.ShapeStyle.FillStyle = fs;
        }

        if (el.TryGetProperty("text", out JsonElement txEl) && txEl.ValueKind == JsonValueKind.Object)
        {
            if (ModelWireKeys.TryParseTextFontFamily(GetString(txEl, "ff"), out TextFontFamily ff))
                s.Text.FontFamily = ff;
            s.Text.FontSize = GetFloat(txEl, "fs", s.Text.FontSize);
            if (ModelWireKeys.TryParseTextAlignment(GetString(txEl, "al"), out TextAlignment al))
                s.Text.Alignment = al;
        }

        if (el.TryGetProperty("lastPaper", out JsonElement lpEl) && lpEl.ValueKind == JsonValueKind.Object)
        {
            if (ModelWireKeys.TryParsePaperFormat(GetString(lpEl, "f"), out PaperFormat fmt))
                s.LastPaper.Format = fmt;
            if (ModelWireKeys.TryParsePaperOrientation(GetString(lpEl, "o"), out PaperOrientation ori))
                s.LastPaper.Orientation = ori;
            if (ModelWireKeys.TryParsePaperTemplate(GetString(lpEl, "t"), out PaperTemplate tmpl))
                s.LastPaper.Template = tmpl;
        }

        if (el.TryGetProperty("recentColors", out JsonElement rcEl) && rcEl.ValueKind == JsonValueKind.Array)
        {
            s.RecentColors.Clear();
            foreach (JsonElement cEl in rcEl.EnumerateArray())
            {
                if (cEl.ValueKind == JsonValueKind.String && cEl.GetString() is { Length: > 0 } hex)
                    s.RecentColors.Add(hex);
            }
        }

        s.ShowPerfHud = GetBool(el, "showPerfHud", s.ShowPerfHud);
        s.Sanitize();
        return s;
    }

    // ---------- Internal Primitive Helpers ----------

    private static void WritePointsArray(Utf8JsonWriter w, string propName, List<StrokePoint> pts, bool roundPoints)
    {
        w.WritePropertyName(propName);
        w.WriteStartArray();
        for (int i = 0; i < pts.Count; i++)
        {
            StrokePoint p = pts[i];
            if (roundPoints)
            {
                w.WriteNumberValue(Round2(p.X));
                w.WriteNumberValue(Round2(p.Y));
                w.WriteNumberValue(Round2(Math.Clamp(SanitizeFloat(p.Pressure, 0.5f), 0.01f, 1f)));
            }
            else
            {
                w.WriteNumberValue(SanitizeDouble(p.X, 0.0));
                w.WriteNumberValue(SanitizeDouble(p.Y, 0.0));
                w.WriteNumberValue(Math.Clamp(SanitizeDouble(p.Pressure, 0.5), 0.01, 1.0));
            }
        }
        w.WriteEndArray();
    }

    private static List<StrokePoint>? TryParsePointsStrict(JsonElement obj)
    {
        if (!obj.TryGetProperty("pts", out JsonElement ptsEl) || ptsEl.ValueKind != JsonValueKind.Array)
            return null;

        int len = ptsEl.GetArrayLength();
        if (len < 3 || len % 3 != 0)
            return null;

        var list = new List<StrokePoint>(len / 3);
        int i = 0;
        float x = 0f, y = 0f;
        foreach (JsonElement n in ptsEl.EnumerateArray())
        {
            if (!TryGetFiniteFloat(n, out float val))
                return null;
            int rem = i % 3;
            if (rem == 0) x = val;
            else if (rem == 1) y = val;
            else list.Add(new StrokePoint(x, y, Math.Clamp(val, 0.01f, 1f)));
            i++;
        }

        return list;
    }

    private static List<StrokePoint> ParsePointsLenient(JsonElement obj)
    {
        var list = new List<StrokePoint>();
        if (!obj.TryGetProperty("pts", out JsonElement ptsEl) || ptsEl.ValueKind != JsonValueKind.Array)
            return list;

        int len = ptsEl.GetArrayLength();
        if (len < 3) return list;

        list.Capacity = len / 3;
        int i = 0;
        float x = 0f, y = 0f;
        foreach (JsonElement n in ptsEl.EnumerateArray())
        {
            float val = TryGetFiniteFloat(n, out float parsed) ? parsed : (i % 3 == 2 ? 0.5f : 0f);
            int rem = i % 3;
            if (rem == 0) x = val;
            else if (rem == 1) y = val;
            else list.Add(new StrokePoint(x, y, Math.Clamp(val, 0.01f, 1f)));
            i++;
        }

        return list;
    }

    private static bool HasValidFilledRanges(List<PointRange>? ranges, int pointCount)
    {
        if (ranges == null || ranges.Count == 0) return false;
        for (int i = 0; i < ranges.Count; i++)
        {
            if (ranges[i].IsValid(pointCount))
                return true;
        }
        return false;
    }

    private static void WriteFilledRanges(Utf8JsonWriter w, List<PointRange> ranges, int pointCount)
    {
        w.WritePropertyName("fl");
        w.WriteStartArray();
        for (int i = 0; i < ranges.Count; i++)
        {
            PointRange r = ranges[i];
            if (!r.IsValid(pointCount)) continue;
            w.WriteStartArray();
            w.WriteNumberValue(r.Start);
            w.WriteNumberValue(r.End);
            w.WriteEndArray();
        }
        w.WriteEndArray();
    }

    private static List<PointRange>? ParseValidFilledRanges(JsonElement obj, int pointCount)
    {
        if (!obj.TryGetProperty("fl", out JsonElement flEl) || flEl.ValueKind != JsonValueKind.Array)
            return null;

        int count = flEl.GetArrayLength();
        if (count == 0) return null;

        var ranges = new List<PointRange>(count);
        foreach (JsonElement rEl in flEl.EnumerateArray())
        {
            if (rEl.ValueKind != JsonValueKind.Array || rEl.GetArrayLength() < 2)
                return null;
            if (!TryGetExactInt32(rEl[0], out int a) || !TryGetExactInt32(rEl[1], out int b))
                return null;
            var pr = new PointRange(a, b);
            if (!pr.IsValid(pointCount))
                return null;
            ranges.Add(pr);
        }

        return ranges.Count > 0 ? ranges : null;
    }

    private static void WriteVec2(Utf8JsonWriter w, string propName, Vector2 v)
    {
        w.WritePropertyName(propName);
        w.WriteStartArray();
        w.WriteNumberValue(SanitizeDouble(v.X, 0.0));
        w.WriteNumberValue(SanitizeDouble(v.Y, 0.0));
        w.WriteEndArray();
    }

    private static bool TryGetVec2(JsonElement obj, string propName, out Vector2 v)
    {
        v = Vector2.Zero;
        if (!obj.TryGetProperty(propName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() < 2)
            return false;
        if (!TryGetFiniteFloat(arr[0], out float x) || !TryGetFiniteFloat(arr[1], out float y))
            return false;
        v = new Vector2(x, y);
        return true;
    }

    private static void WriteFloatArray(Utf8JsonWriter w, string propName, float[] values)
    {
        w.WritePropertyName(propName);
        w.WriteStartArray();
        for (int i = 0; i < values.Length; i++)
            w.WriteNumberValue(SanitizeDouble(values[i], 0.0));
        w.WriteEndArray();
    }

    private static bool TryReadFloatArray(JsonElement obj, string propName, out float[] values)
    {
        values = Array.Empty<float>();
        if (!obj.TryGetProperty(propName, out JsonElement arr) || arr.ValueKind != JsonValueKind.Array)
            return false;

        int len = arr.GetArrayLength();
        var list = new float[len];
        int i = 0;
        foreach (JsonElement item in arr.EnumerateArray())
        {
            if (!TryGetFiniteFloat(item, out float f))
                return false;
            list[i++] = f;
        }
        values = list;
        return true;
    }

    public static double Round2(float v)
    {
        if (!float.IsFinite(v)) return 0.0;
        double r = Math.Floor((double)v * 100.0 + 0.5) / 100.0;
        return r == 0.0 ? 0.0 : r;
    }

    private static double SanitizeDouble(double v, double fallback)
        => double.IsFinite(v) ? (v == 0.0 ? 0.0 : v) : fallback;

    private static float SanitizeFloat(float v, float fallback)
        => float.IsFinite(v) ? v : fallback;

    public static string? GetString(JsonElement obj, string prop)
        => obj.TryGetProperty(prop, out JsonElement el) && el.ValueKind == JsonValueKind.String
            ? el.GetString()
            : null;

    public static string? GetNonEmptyString(JsonElement obj, string prop)
    {
        string? s = GetString(obj, prop);
        return string.IsNullOrEmpty(s) ? null : s;
    }

    public static bool GetBool(JsonElement obj, string prop, bool fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
            return fallback;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when el.TryGetDouble(out double d) => d != 0.0,
            _ => fallback
        };
    }

    public static int GetInt32(JsonElement obj, string prop, int fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Number)
            return fallback;
        if (el.TryGetInt32(out int i)) return i;
        if (el.TryGetDouble(out double d) && double.IsFinite(d)) return (int)Math.Truncate(d);
        return fallback;
    }

    public static long GetInt64(JsonElement obj, string prop, long fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Number)
            return fallback;
        if (el.TryGetInt64(out long l)) return l;
        if (el.TryGetDouble(out double d) && double.IsFinite(d)) return (long)Math.Truncate(d);
        return fallback;
    }

    public static float GetFloat(JsonElement obj, string prop, float fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el))
            return fallback;
        return TryGetFiniteFloat(el, out float f) ? f : fallback;
    }

    public static double GetDouble(JsonElement obj, string prop, double fallback)
    {
        if (!obj.TryGetProperty(prop, out JsonElement el) || el.ValueKind != JsonValueKind.Number)
            return fallback;
        return el.TryGetDouble(out double d) && double.IsFinite(d) ? d : fallback;
    }

    private static bool TryGetFiniteFloat(JsonElement el, out float value)
    {
        value = 0f;
        if (el.ValueKind != JsonValueKind.Number)
            return false;
        if (el.TryGetDouble(out double d) && double.IsFinite(d))
        {
            float f = (float)d;
            if (float.IsFinite(f))
            {
                value = f;
                return true;
            }
        }
        return false;
    }

    private static bool TryGetExactInt32(JsonElement el, out int value)
    {
        value = 0;
        if (el.ValueKind != JsonValueKind.Number)
            return false;
        if (el.TryGetInt32(out value))
            return true;
        if (el.TryGetDouble(out double d) && double.IsFinite(d) && Math.Truncate(d) == d && d >= int.MinValue && d <= int.MaxValue)
        {
            value = (int)d;
            return true;
        }
        return false;
    }
}
