using System.Globalization;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.Graphics.DirectX;
using Windows.Storage.Streams;
using Windows.UI;
using Windows.UI.Text;

namespace NotizenWinUI.Storage;

/// <summary>
/// Image encoding filter used inside exported PDF 1.4 page XObjects.
/// Defaults to lossless <see cref="FlateDecode"/> matching <c>app.js</c> <c>pdfImage</c>.
/// </summary>
public enum PdfImageEncoding
{
    FlateDecode,
    Jpeg
}

/// <summary>
/// Optional callback allowing the main rendering engine (e.g. <c>TileCache.RenderItemsToSession</c>)
/// to draw a single non-image item onto an export <see cref="CanvasDrawingSession"/>.
/// </summary>
public delegate void ExportItemDrawCallback(
    CanvasDrawingSession ds,
    ICanvasResourceCreator creator,
    CanvasItem item,
    float worldToPixelScale,
    bool darkMode,
    bool cheapPreview);

/// <summary>
/// Optional callback allowing the main rendering engine to render an entire scene box
/// (background, Cornell lines/labels, images, highlighters, strokes, tapes, text, badges)
/// onto the export target. Always respects <paramref name="darkMode"/> and keeps Cornell sharp.
/// </summary>
public delegate Task ExportSceneRenderCallback(
    CanvasRenderTarget target,
    WorldRect worldBox,
    float scale,
    PaperConfig paper,
    BgPattern background,
    IReadOnlyList<CanvasItem> items,
    bool darkMode,
    bool cheapPreview,
    CancellationToken ct);

/// <summary>
/// Configuration options for <see cref="ExportService"/>.
/// </summary>
public sealed class ExportRenderOptions
{
    /// <summary>Optional Win2D device; defaults to <see cref="CanvasDevice.GetSharedDevice()"/>.</summary>
    public CanvasDevice? Device { get; init; }

    /// <summary>Optional local store used to load full-resolution image bytes on demand.</summary>
    public LocalLibraryStore? Store { get; init; }

    /// <summary>Optional custom image-byte loader overriding <see cref="Store"/>.</summary>
    public Func<string, CancellationToken, Task<byte[]?>>? ImageBytesLoader { get; init; }

    /// <summary>Optional full-scene renderer override (e.g. wired to shared Engine renderer).</summary>
    public ExportSceneRenderCallback? CustomSceneRenderer { get; init; }

    /// <summary>Optional per-item renderer override for strokes/tapes/text/badges.</summary>
    public ExportItemDrawCallback? CustomItemRenderer { get; init; }

    /// <summary>PDF image stream compression (defaults to lossless <see cref="PdfImageEncoding.FlateDecode"/>).</summary>
    public PdfImageEncoding PdfEncoding { get; init; } = PdfImageEncoding.FlateDecode;

    /// <summary>JPEG quality (0.1..1.0) when <see cref="PdfEncoding"/> is <see cref="PdfImageEncoding.Jpeg"/>.</summary>
    public float JpegQuality { get; init; } = 0.92f;
}

/// <summary>
/// Encoded page image ready for embedding in a PDF 1.4 document.
/// </summary>
public sealed record PdfEncodedPage(
    int PixelWidth,
    int PixelHeight,
    double WidthPoints,
    double HeightPoints,
    string FilterName,
    byte[] EncodedBytes);

/// <summary>
/// Native Win2D offscreen <see cref="CanvasRenderTarget"/> renderer and exporter for:
/// <list type="bullet">
///   <item><b>PNG Export</b> — current DIN sheet or tight infinite content bounds (+40 pad), respecting theme (or forced light), Cornell always sharp.</item>
///   <item><b>Multi-Page PDF 1.4 Export</b> — pure C# minimal PDF 1.4 writer at ~240 DPI, ALWAYS light mode, exact DIN A4/A3 physical sizes in pt, lossless FlateDecode RGB (or JPEG), Cornell always sharp.</item>
///   <item><b>Page Thumbnails</b> — fast 320 px wide 4:3 PNG previews matching <c>makeThumb</c> in <c>app.js</c>.</item>
/// </list>
/// Matches <c>app.js</c> lines 5246-5429.
/// </summary>
public sealed class ExportService
{
    private const double WorldUnitToPoints = 0.75; // 1 world unit = 1/96 inch = 0.75 pt
    private const double MaxPdfPagePoints = 14400.0; // PDF 1.4 max page dimension: 200 inches
    private const float InfiniteExportPadding = 40f;
    private const float ThumbnailTargetWidth = 320f;
    private const int MaxCanvasDimensionPx = 16000;
    private const double MaxPngPixels = 120_000_000.0;
    private const double MaxPdfPixels = 24_000_000.0;

    // ---------- Public Export APIs: PNG ----------

    /// <summary>
    /// Renders the current DIN sheet (or tight infinite content bounds) to PNG bytes.
    /// Returns <c>null</c> if an infinite page is completely empty.
    /// </summary>
    public async Task<byte[]?> ExportPngBytesAsync(
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        int currentSheetIndex = 0,
        bool darkMode = false,
        bool? forceLightMode = null,
        ExportRenderOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(items);

        WorldRect box = ResolvePngExportBox(paper, items, currentSheetIndex);
        if (box.IsEmpty || !box.HasPositiveArea)
            return null;

        double bw = box.Width;
        double bh = box.Height;
        float scale = (float)Math.Min(
            2.0,
            Math.Min(MaxCanvasDimensionPx / Math.Max(bw, bh), Math.Sqrt(MaxPngPixels / (bw * bh))));
        scale = MathF.Max(0.05f, scale);

        bool renderDark = forceLightMode == true ? false : darkMode;
        List<CanvasItem> visible = FilterIntersectingItems(items, box);

        using CanvasRenderTarget target = await RenderToTargetAsync(
            visible, box, scale, paper, background, renderDark, cheapPreview: false, options, ct).ConfigureAwait(false);

        return await EncodeTargetAsync(target, CanvasBitmapFileFormat.Png, 1.0f, ct).ConfigureAwait(false);
    }

    public async Task<bool> ExportPngToFileAsync(
        string filePath,
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        int currentSheetIndex = 0,
        bool darkMode = false,
        bool? forceLightMode = null,
        ExportRenderOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[]? bytes = await ExportPngBytesAsync(
            paper, background, items, currentSheetIndex, darkMode, forceLightMode, options, ct).ConfigureAwait(false);
        if (bytes == null)
            return false;

        await LocalLibraryStore.WriteFileAtomicAsync(filePath, bytes, ct).ConfigureAwait(false);
        return true;
    }

    public Task<byte[]?> ExportPngBytesAsync(
        DocumentState doc,
        int currentSheetIndex = 0,
        bool? forceLightMode = null,
        ExportRenderOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        return ExportPngBytesAsync(
            doc.Paper, doc.Paper.Pattern, doc.Items, currentSheetIndex, doc.DarkMode, forceLightMode, options, ct);
    }

    // ---------- Public Export APIs: PDF 1.4 ----------

    /// <summary>
    /// Exports all DIN sheets (or tight infinite content bounds) as a valid PDF 1.4 byte array.
    /// Always renders in light mode with Cornell always sharp (~240 DPI).
    /// Returns <c>null</c> if an infinite page is completely empty.
    /// </summary>
    public async Task<byte[]?> ExportPdfBytesAsync(
        string title,
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        ExportRenderOptions? options = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        using var ms = new MemoryStream(65536);
        int pages = await ExportPdfToStreamAsync(ms, title, paper, background, items, options, progress, ct).ConfigureAwait(false);
        return pages > 0 ? ms.ToArray() : null;
    }

    public async Task<int> ExportPdfToFileAsync(
        string filePath,
        string title,
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        ExportRenderOptions? options = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        byte[]? bytes = await ExportPdfBytesAsync(title, paper, background, items, options, progress, ct).ConfigureAwait(false);
        if (bytes == null)
            return 0;

        await LocalLibraryStore.WriteFileAtomicAsync(filePath, bytes, ct).ConfigureAwait(false);
        return paper.HasFixedPaper ? paper.EffectiveSheetCount : 1;
    }

    public Task<byte[]?> ExportPdfBytesAsync(
        DocumentState doc,
        ExportRenderOptions? options = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(doc);
        string title = doc.CurrentPage?.Name ?? "Notiz";
        return ExportPdfBytesAsync(title, doc.Paper, doc.Paper.Pattern, doc.Items, options, progress, ct);
    }

    /// <summary>
    /// Streams a valid PDF 1.4 document to <paramref name="output"/>, rendering each sheet
    /// sequentially and disposing its GPU <see cref="CanvasRenderTarget"/> immediately so large
    /// multi-page documents stay low in GPU/system memory.
    /// Returns the number of exported PDF pages (0 if infinite canvas is empty).
    /// </summary>
    public async Task<int> ExportPdfToStreamAsync(
        Stream output,
        string title,
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        ExportRenderOptions? options = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(items);

        List<WorldRect> boxes = ResolvePdfExportBoxes(paper, items);
        if (boxes.Count == 0)
            return 0;

        PdfImageEncoding encoding = options?.PdfEncoding ?? PdfImageEncoding.FlateDecode;
        float jpegQuality = Math.Clamp(options?.JpegQuality ?? 0.92f, 0.1f, 1.0f);

        var encodedPages = new List<PdfEncodedPage>(boxes.Count);
        for (int k = 0; k < boxes.Count; k++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report((k + 1, boxes.Count));

            WorldRect box = boxes[k];
            double bw = box.Width;
            double bh = box.Height;
            float scale = (float)Math.Min(
                2.5,
                Math.Min(MaxCanvasDimensionPx / Math.Max(bw, bh), Math.Sqrt(MaxPdfPixels / (bw * bh))));
            scale = MathF.Max(0.05f, scale);

            double pt = WorldUnitToPoints * Math.Min(1.0, MaxPdfPagePoints / (WorldUnitToPoints * Math.Max(bw, bh)));
            double wPt = bw * pt;
            double hPt = bh * pt;

            List<CanvasItem> visible = FilterIntersectingItems(items, box);

            // PDF export is ALWAYS light mode and Cornell ALWAYS sharp (app.js lines 5327-5342)
            using CanvasRenderTarget target = await RenderToTargetAsync(
                visible, box, scale, paper, background, darkMode: false, cheapPreview: false, options, ct).ConfigureAwait(false);

            PdfEncodedPage pageImg = await EncodeTargetForPdfAsync(target, wPt, hPt, encoding, jpegQuality, ct).ConfigureAwait(false);
            encodedPages.Add(pageImg);
        }

        WritePdf14Document(output, encodedPages, string.IsNullOrWhiteSpace(title) ? "Notiz" : title);
        return encodedPages.Count;
    }

    // ---------- Public Export APIs: Page Thumbnail ----------

    /// <summary>
    /// Renders a crisp 320 px wide 4:3 PNG thumbnail matching <c>makeThumb</c> in <c>app.js</c> lines 5407-5428.
    /// Returns <c>null</c> when the page has no items.
    /// </summary>
    public async Task<byte[]?> RenderThumbnailPngAsync(
        PaperConfig paper,
        BgPattern background,
        IReadOnlyList<CanvasItem> items,
        bool darkMode = false,
        ExportRenderOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(paper);
        ArgumentNullException.ThrowIfNull(items);

        WorldRect content = ComputeContentBox(items);
        if (content.IsEmpty)
            return null;

        WorldRect box;
        if (paper.HasFixedPaper)
        {
            WorldRect pg = paper.SheetRect(0);
            float margin = 0.8f * PaperConfig.SheetGap;
            float cx = pg.CenterX;
            float cy = pg.CenterY;
            float w = pg.Width + 2f * margin;
            float h = pg.Height + 2f * margin;
            if (w / h > 4f / 3f) h = w * 3f / 4f;
            else w = h * 4f / 3f;
            box = new WorldRect(cx - w * 0.5f, cy - h * 0.5f, cx + w * 0.5f, cy + h * 0.5f);
        }
        else
        {
            const float pad = 20f;
            float x0 = content.Left - pad;
            float y0 = content.Top - pad;
            float w = content.Right + pad - x0;
            float h = content.Bottom + pad - y0;
            if (w / h > 4f / 3f)
            {
                h = w * 3f / 4f;
            }
            else
            {
                w = MathF.Min(w, h * 4f / 3f);
                h = w * 3f / 4f;
            }
            box = new WorldRect(x0, y0, x0 + MathF.Max(1f, w), y0 + MathF.Max(1f, h));
        }

        float scale = ThumbnailTargetWidth / MathF.Max(1f, box.Width);
        List<CanvasItem> visible = FilterIntersectingItems(items, box);

        using CanvasRenderTarget target = await RenderToTargetAsync(
            visible, box, scale, paper, background, darkMode, cheapPreview: true, options, ct).ConfigureAwait(false);

        return await EncodeTargetAsync(target, CanvasBitmapFileFormat.Png, 1.0f, ct).ConfigureAwait(false);
    }

    // ---------- Pure C# PDF 1.4 Writer ----------

    /// <summary>
    /// Builds a valid PDF 1.4 binary stream from pre-encoded page images.
    /// Exact byte-layout parity with <c>makePDF</c> in <c>app.js</c> lines 5368-5396:
    /// UTF-16BE BOM title hex string, exact 20-byte xref table entries, accurate MediaBox in points.
    /// </summary>
    public static void WritePdf14Document(Stream output, IReadOnlyList<PdfEncodedPage> pages, string title)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(pages);
        if (pages.Count == 0)
            throw new ArgumentException("PDF benötigt mindestens eine Seite.", nameof(pages));

        long pos = 0;
        int totalObjs = 4 + 3 * pages.Count;
        long[] offsets = new long[totalObjs];

        void PutBytes(ReadOnlySpan<byte> data)
        {
            output.Write(data);
            pos += data.Length;
        }

        void PutAscii(string s)
        {
            byte[] b = Encoding.ASCII.GetBytes(s);
            PutBytes(b);
        }

        void WriteObj(int num, Action writeBody)
        {
            offsets[num] = pos;
            PutAscii($"{num} 0 obj\n");
            writeBody();
            PutAscii("\nendobj\n");
        }

        static string FormatPt(double v)
        {
            double rounded = Math.Round(v * 100.0) / 100.0;
            return rounded.ToString("0.##", CultureInfo.InvariantCulture);
        }

        // Header + binary marker (%âãÏÓ)
        PutAscii("%PDF-1.4\n");
        PutBytes(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A });

        // 1: Catalog
        WriteObj(1, () => PutAscii("<< /Type /Catalog /Pages 2 0 R >>"));

        // 2: Pages tree
        var kids = new StringBuilder(pages.Count * 8);
        for (int k = 0; k < pages.Count; k++)
        {
            if (k > 0) kids.Append(' ');
            kids.Append(4 + 3 * k).Append(" 0 R");
        }
        WriteObj(2, () => PutAscii($"<< /Type /Pages /Kids [{kids}] /Count {pages.Count} >>"));

        // 3: Info dictionary (UTF-16BE hex title with BOM)
        DateTime now = DateTime.Now;
        string creationDate = now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        WriteObj(3, () => PutAscii($"<< /Title {EncodePdfUtf16Title(title)} /Producer (Notizen) /CreationDate (D:{creationDate}) >>"));

        // Per-page objects: P (Page), P+1 (Image XObject), P+2 (Content stream)
        for (int k = 0; k < pages.Count; k++)
        {
            PdfEncodedPage pg = pages[k];
            int pObj = 4 + 3 * k;
            string wStr = FormatPt(pg.WidthPoints);
            string hStr = FormatPt(pg.HeightPoints);
            string contentStream = $"q {wStr} 0 0 {hStr} 0 0 cm /Im0 Do Q";

            WriteObj(pObj, () => PutAscii(
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {wStr} {hStr}] /Resources << /XObject << /Im0 {pObj + 1} 0 R >> >> /Contents {pObj + 2} 0 R >>"));

            WriteObj(pObj + 1, () =>
            {
                PutAscii(
                    $"<< /Type /XObject /Subtype /Image /Width {pg.PixelWidth} /Height {pg.PixelHeight} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /{pg.FilterName} /Length {pg.EncodedBytes.Length} >>\nstream\n");
                PutBytes(pg.EncodedBytes);
                PutAscii("\nendstream");
            });

            WriteObj(pObj + 2, () => PutAscii($"<< /Length {contentStream.Length} >>\nstream\n{contentStream}\nendstream"));
        }

        // Cross-reference table (exact 20-byte rows matching PDF 1.4 spec & tests/paper.js)
        long xrefOffset = pos;
        PutAscii($"xref\n0 {totalObjs}\n0000000000 65535 f \n");
        for (int i = 1; i < totalObjs; i++)
            PutAscii($"{offsets[i].ToString("D10", CultureInfo.InvariantCulture)} 00000 n \n");

        PutAscii($"trailer\n<< /Size {totalObjs} /Root 1 0 R /Info 3 0 R >>\nstartxref\n{xrefOffset}\n%%EOF\n");
    }

    public static byte[] BuildPdf14Bytes(IReadOnlyList<PdfEncodedPage> pages, string title)
    {
        using var ms = new MemoryStream(65536);
        WritePdf14Document(ms, pages, title);
        return ms.ToArray();
    }

    /// <summary>
    /// Encodes a string as PDF UTF-16BE hexadecimal string with BOM (<c>&lt;FEFF...&gt;</c>).
    /// </summary>
    public static string EncodePdfUtf16Title(string title)
    {
        string safe = title ?? string.Empty;
        var sb = new StringBuilder(6 + safe.Length * 4);
        sb.Append("<FEFF");
        for (int i = 0; i < safe.Length; i++)
            sb.Append(((ushort)safe[i]).ToString("X4", CultureInfo.InvariantCulture));
        sb.Append('>');
        return sb.ToString();
    }

    // ---------- Bounds & Paint-Order Helpers ----------

    public static WorldRect ComputeContentBox(IReadOnlyList<CanvasItem> items)
    {
        var box = WorldRect.Empty;
        for (int i = 0; i < items.Count; i++)
            box = box.Union(items[i].Bounds);
        return box;
    }

    public static WorldRect ResolvePngExportBox(PaperConfig paper, IReadOnlyList<CanvasItem> items, int currentSheetIndex)
    {
        if (paper.HasFixedPaper)
        {
            int idx = Math.Clamp(currentSheetIndex, 0, paper.EffectiveSheetCount - 1);
            return paper.SheetRect(idx);
        }

        WorldRect content = ComputeContentBox(items);
        return content.IsEmpty ? WorldRect.Empty : content.Expand(InfiniteExportPadding);
    }

    public static List<WorldRect> ResolvePdfExportBoxes(PaperConfig paper, IReadOnlyList<CanvasItem> items)
    {
        var list = new List<WorldRect>();
        if (paper.HasFixedPaper)
        {
            int count = paper.EffectiveSheetCount;
            for (int k = 0; k < count; k++)
                list.Add(paper.SheetRect(k));
            return list;
        }

        WorldRect content = ComputeContentBox(items);
        if (!content.IsEmpty)
            list.Add(content.Expand(InfiniteExportPadding));
        return list;
    }

    /// <summary>
    /// Returns visible items in exact NoteApp Z-order (<c>paintOrder</c> in <c>app.js</c>):
    /// Images -> Highlighters -> Regular strokes/shapes/text -> each Washi-Tape followed immediately
    /// by items attached to it (<c>on == tape.Id</c>), omitting items attached to uncovered tapes.
    /// </summary>
    public static List<CanvasItem> GetPaintOrder(IReadOnlyList<CanvasItem> items)
    {
        var openTapes = new HashSet<string>(StringComparer.Ordinal);
        var allTapeIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem st && st.IsTape)
            {
                allTapeIds.Add(st.Id);
                if (!st.IsTapeCovered)
                    openTapes.Add(st.Id);
            }
        }

        var images = new List<CanvasItem>();
        var highlighters = new List<CanvasItem>();
        var regular = new List<CanvasItem>();
        var tapes = new List<StrokeItem>();
        var onTape = new Dictionary<string, List<CanvasItem>>(StringComparer.Ordinal);

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!string.IsNullOrEmpty(it.AttachedToId) && openTapes.Contains(it.AttachedToId))
                continue;

            if (it is StrokeItem st && st.IsTape)
            {
                tapes.Add(st);
            }
            else if (!string.IsNullOrEmpty(it.AttachedToId) && allTapeIds.Contains(it.AttachedToId))
            {
                if (!onTape.TryGetValue(it.AttachedToId, out List<CanvasItem>? bucket))
                    onTape[it.AttachedToId] = bucket = new List<CanvasItem>();
                bucket.Add(it);
            }
            else if (it.ItemKind == ItemKind.Image)
            {
                images.Add(it);
            }
            else if (it is StrokeItem hl && hl.IsHighlighterStroke && string.IsNullOrEmpty(hl.AttachedToId))
            {
                highlighters.Add(hl);
            }
            else
            {
                regular.Add(it);
            }
        }

        var ordered = new List<CanvasItem>(items.Count);
        ordered.AddRange(images);
        ordered.AddRange(highlighters);
        ordered.AddRange(regular);
        for (int i = 0; i < tapes.Count; i++)
        {
            StrokeItem tape = tapes[i];
            ordered.Add(tape);
            if (onTape.TryGetValue(tape.Id, out List<CanvasItem>? attached))
                ordered.AddRange(attached);
        }
        return ordered;
    }

    private static List<CanvasItem> FilterIntersectingItems(IReadOnlyList<CanvasItem> items, WorldRect box)
    {
        var result = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it.Bounds.Intersects(box))
                result.Add(it);
        }
        return result;
    }

    // ---------- Offscreen Win2D Rendering Engine ----------

    /// <summary>
    /// Renders <paramref name="worldBox"/> into a new offscreen <see cref="CanvasRenderTarget"/> at 96 DPI
    /// (1 DIP = 1 pixel). Caller owns and must dispose the returned <see cref="CanvasRenderTarget"/>.
    /// </summary>
    public async Task<CanvasRenderTarget> RenderToTargetAsync(
        IReadOnlyList<CanvasItem> items,
        WorldRect worldBox,
        float scale,
        PaperConfig paper,
        BgPattern background,
        bool darkMode,
        bool cheapPreview,
        ExportRenderOptions? options = null,
        CancellationToken ct = default)
    {
        int pixelW = Math.Max(1, (int)Math.Ceiling(worldBox.Width * scale));
        int pixelH = Math.Max(1, (int)Math.Ceiling(worldBox.Height * scale));

        CanvasDevice device = options?.Device ?? CanvasDevice.GetSharedDevice();
        var target = new CanvasRenderTarget(
            device,
            pixelW,
            pixelH,
            96f,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            CanvasAlphaMode.Premultiplied);

        try
        {
            if (options?.CustomSceneRenderer != null)
            {
                await options.CustomSceneRenderer(
                    target, worldBox, scale, paper, background, items, darkMode, cheapPreview, ct).ConfigureAwait(false);
                return target;
            }

            // 1. Background (desk, paper sheets, ruling fields, sharp Cornell template)
            using (CanvasDrawingSession ds = target.CreateDrawingSession())
            {
                ds.Antialiasing = CanvasAntialiasing.Antialiased;
                DrawExportBackground(ds, device, paper, background, worldBox, scale, pixelW, pixelH, darkMode);
            }

            // 2. Items in exact Z-order (split cleanly around async image loads & multiply-blended highlighter layers)
            List<CanvasItem> order = GetPaintOrder(items);
            Matrix3x2 worldToPx =
                Matrix3x2.CreateTranslation(-worldBox.Left, -worldBox.Top) *
                Matrix3x2.CreateScale(scale);

            int n = 0;
            while (n < order.Count)
            {
                ct.ThrowIfCancellationRequested();
                CanvasItem it = order[n];

                // Group consecutive highlighters into a single non-darkening layer (paintHl in app.js)
                if (!cheapPreview && it is StrokeItem firstHl && firstHl.IsHighlighterStroke)
                {
                    var hlGroup = new List<StrokeItem> { firstHl };
                    while (n + 1 < order.Count && order[n + 1] is StrokeItem nextHl && nextHl.IsHighlighterStroke)
                    {
                        hlGroup.Add(nextHl);
                        n++;
                    }
                    PaintHighlighterGroup(target, device, hlGroup, worldBox, scale, pixelW, pixelH, darkMode);
                    n++;
                    continue;
                }

                // Image items: load full-resolution bytes asynchronously, draw, dispose immediately
                if (it is ImageItem imgItem)
                {
                    byte[]? imgBytes = await LoadImageBytesAsync(imgItem.ImageId, options, ct).ConfigureAwait(false);
                    if (imgBytes is { Length: > 0 })
                    {
                        using var ms = new MemoryStream(imgBytes, writable: false);
                        using var bmp = await CanvasBitmap.LoadAsync(device, ms.AsRandomAccessStream()).AsTask(ct).ConfigureAwait(false);
                        using CanvasDrawingSession ds = target.CreateDrawingSession();
                        ds.Transform = worldToPx;
                        ds.Antialiasing = CanvasAntialiasing.Antialiased;
                        var dest = new Rect(imgItem.X, imgItem.Y, imgItem.Width, imgItem.Height);
                        var src = new Rect(0, 0, bmp.SizeInPixels.Width, bmp.SizeInPixels.Height);
                        ds.DrawImage(bmp, dest, src, 1f, CanvasImageInterpolation.HighQualityCubic);
                    }
                    else
                    {
                        using CanvasDrawingSession ds = target.CreateDrawingSession();
                        ds.Transform = worldToPx;
                        DrawMissingImagePlaceholder(ds, imgItem, scale);
                    }
                    n++;
                    continue;
                }

                // Batch consecutive synchronous items in a single DrawingSession for top speed
                using (CanvasDrawingSession ds = target.CreateDrawingSession())
                {
                    ds.Transform = worldToPx;
                    ds.Antialiasing = CanvasAntialiasing.Antialiased;

                    while (n < order.Count)
                    {
                        CanvasItem cur = order[n];
                        if (cur is ImageItem) break;
                        if (!cheapPreview && cur is StrokeItem hlCheck && hlCheck.IsHighlighterStroke) break;

                        if (options?.CustomItemRenderer != null)
                            options.CustomItemRenderer(ds, device, cur, scale, darkMode, cheapPreview);
                        else
                            DrawItemFallback(ds, device, cur, scale, darkMode, cheapPreview);

                        n++;
                    }
                }
            }

            return target;
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    private static async Task<byte[]?> LoadImageBytesAsync(string imageId, ExportRenderOptions? options, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(imageId)) return null;
        if (options?.ImageBytesLoader != null)
            return await options.ImageBytesLoader(imageId, ct).ConfigureAwait(false);

        if (options?.Store != null)
        {
            ImageRecord? rec = await options.Store.LoadImageAsync(imageId, includeBytes: true, ct).ConfigureAwait(false);
            return rec?.FullBytes ?? rec?.LowResBytes;
        }

        return null;
    }

    private static void DrawExportBackground(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        PaperConfig paper,
        BgPattern bg,
        WorldRect box,
        float scale,
        int pixelW,
        int pixelH,
        bool darkMode)
    {
        ds.Transform = Matrix3x2.Identity;
        float ToX(float wx) => (wx - box.Left) * scale;
        float ToY(float wy) => (wy - box.Top) * scale;

        if (paper.IsInfinite)
        {
            ds.Clear(AppPalette.PaperColor(darkMode));
            if (bg != BgPattern.Blank)
                DrawRulingPattern(ds, bg, darkMode, scale, ToX(0f), ToY(0f), new Rect(0, 0, pixelW, pixelH));
            return;
        }

        ds.Clear(AppPalette.DeskColor(darkMode));
        Color paperColor = AppPalette.PaperColor(darkMode);
        int count = paper.EffectiveSheetCount;

        for (int k = 0; k < count; k++)
        {
            WorldRect sheet = paper.SheetRect(k);
            if (!sheet.Intersects(box))
                continue;

            float sx = ToX(sheet.Left);
            float sy = ToY(sheet.Top);
            float sw = sheet.Width * scale;
            float sh = sheet.Height * scale;
            ds.FillRectangle(sx, sy, sw, sh, paperColor);

            CornellLayout? cor = paper.IsCornell ? paper.CornellOf(k, bg) : null;
            if (cor.HasValue)
                DrawCornellTint(ds, cor.Value, scale, ToX(0f), ToY(0f), darkMode);

            if (bg != BgPattern.Blank)
            {
                WorldRect[] fields = paper.FieldsOf(k, bg);
                const float pad = 2f;
                for (int fi = 0; fi < fields.Length; fi++)
                {
                    WorldRect f = fields[fi];
                    float clipX = ToX(f.Left) - pad;
                    float clipTop = cor.HasValue ? ToY(cor.Value.HeaderY) + pad : ToY(f.Top) - pad;
                    float clipW = f.Width * scale + 2f * pad;
                    float clipH = ToY(f.Bottom) + pad - clipTop;
                    if (clipW <= 0f || clipH <= 0f) continue;

                    var clipRect = new Rect(clipX, clipTop, clipW, clipH);
                    using (ds.CreateLayer(1f, clipRect))
                    {
                        DrawRulingPattern(ds, bg, darkMode, scale, ToX(f.Left), ToY(f.Top), clipRect);
                    }
                }
            }

            if (cor.HasValue)
                DrawCornellLinesAndLabels(ds, creator, cor.Value, scale, ToX(0f), ToY(0f), MathF.Max(1f, 0.5f * scale), darkMode);
        }
    }

    private static void DrawRulingPattern(
        CanvasDrawingSession ds,
        BgPattern bg,
        bool darkMode,
        float scale,
        float originX,
        float originY,
        Rect bounds)
    {
        float spacing = PaperConfig.GridSize(bg) * scale;
        if (spacing <= 0.001f || !float.IsFinite(spacing))
            return;

        while (spacing < 14f)
            spacing *= 2f;

        Color patColor = AppPalette.PatternColor(darkMode);
        float left = (float)bounds.Left;
        float top = (float)bounds.Top;
        float right = (float)bounds.Right;
        float bottom = (float)bounds.Bottom;

        if (bg == BgPattern.Dots)
        {
            float r = Math.Clamp(1.25f * MathF.Sqrt(scale), 0.8f, 3.0f);
            float startX = originX + MathF.Floor((left - originX) / spacing) * spacing;
            float startY = originY + MathF.Floor((top - originY) / spacing) * spacing;

            for (float y = startY; y <= bottom + r; y += spacing)
            {
                if (y < top - r) continue;
                for (float x = startX; x <= right + r; x += spacing)
                {
                    if (x < left - r) continue;
                    ds.FillCircle(x, y, r, patColor);
                }
            }
        }
        else
        {
            float lineW = MathF.Max(0.8f, 0.75f * MathF.Min(scale, 1.5f));
            Color lineColor = Color.FromArgb((byte)Math.Clamp((int)MathF.Round(patColor.A * 0.75f), 0, 255), patColor.R, patColor.G, patColor.B);

            float startY = originY + MathF.Floor((top - originY) / spacing) * spacing;
            for (float y = startY; y <= bottom + lineW; y += spacing)
            {
                if (y < top - lineW) continue;
                ds.FillRectangle(left, y - lineW * 0.5f, right - left, lineW, lineColor);
            }

            if (bg == BgPattern.Grid)
            {
                float startX = originX + MathF.Floor((left - originX) / spacing) * spacing;
                for (float x = startX; x <= right + lineW; x += spacing)
                {
                    if (x < left - lineW) continue;
                    ds.FillRectangle(x - lineW * 0.5f, top, lineW, bottom - top, lineColor);
                }
            }
        }
    }

    private static void DrawCornellTint(CanvasDrawingSession ds, CornellLayout c, float scale, float offX, float offY, bool darkMode)
    {
        float X(float v) => offX + v * scale;
        float Y(float v) => offY + v * scale;
        Color tint = AppPalette.CornellTintColor(darkMode);
        ds.FillRectangle(X(c.Sheet.Left), Y(c.HeaderY), (c.CueX - c.Sheet.Left) * scale, (c.SummaryY - c.HeaderY) * scale, tint);
        ds.FillRectangle(X(c.Sheet.Left), Y(c.SummaryY), c.Sheet.Width * scale, (c.Sheet.Bottom - c.SummaryY) * scale, tint);
    }

    private static void DrawCornellLinesAndLabels(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CornellLayout c,
        float scale,
        float offX,
        float offY,
        float lineWidth,
        bool darkMode)
    {
        float X(float v) => offX + v * scale;
        float Y(float v) => offY + v * scale;

        Color lineColor = AppPalette.CornellLineColor(darkMode);
        ds.FillRectangle(X(c.Sheet.Left), Y(c.HeaderY) - lineWidth * 0.5f, c.Sheet.Width * scale, lineWidth, lineColor);
        ds.FillRectangle(X(c.Sheet.Left), Y(c.SummaryY) - lineWidth * 0.5f, c.Sheet.Width * scale, lineWidth, lineColor);
        ds.FillRectangle(X(c.CueX) - lineWidth * 0.5f, Y(c.HeaderY), lineWidth, (c.SummaryY - c.HeaderY) * scale, lineColor);

        float fs = 9f * scale;
        if (fs < 4.5f) return;

        Color labelColor = AppPalette.CornellLabelColor(darkMode);
        using var fmt = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = fs,
            FontWeight = new FontWeight { Weight = 600 },
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        void DrawLabel(string text, float px, float py)
        {
            using var layout = new CanvasTextLayout(creator, text, fmt, 4000f, fs * 2f);
            layout.SetCharacterSpacing(0, text.Length, 0f, 1.3f * scale, 0f);
            ds.DrawTextLayout(layout, px, py, labelColor);
        }

        float p = 7f * scale;
        DrawLabel("THEMA", X(c.Field.Left) + p, Y(c.Field.Top) + p * 0.6f);
        DrawLabel("STICHWORTE & FRAGEN", X(c.Field.Left) + p, Y(c.HeaderY) + p);
        DrawLabel("NOTIZEN", X(c.CueX) + p, Y(c.HeaderY) + p);
        DrawLabel("ZUSAMMENFASSUNG", X(c.Field.Left) + p, Y(c.SummaryY) + p);
    }

    /// <summary>
    /// Paints consecutive highlighter strokes grouped by effective alpha onto a temporary target
    /// so overlapping strokes never darken, then composites with true Direct2D Multiply in light mode.
    /// Exact port of <c>paintHl</c> in <c>app.js</c> lines 533-556.
    /// </summary>
    private static void PaintHighlighterGroup(
        CanvasRenderTarget pageTarget,
        CanvasDevice device,
        List<StrokeItem> group,
        WorldRect worldBox,
        float scale,
        int pixelW,
        int pixelH,
        bool darkMode)
    {
        var byAlphaKey = new Dictionary<int, List<StrokeItem>>();
        for (int i = 0; i < group.Count; i++)
        {
            StrokeItem st = group[i];
            int ak = (int)MathF.Round(st.EffectiveOpacity(darkMode) * 1000f);
            if (!byAlphaKey.TryGetValue(ak, out List<StrokeItem>? list))
                byAlphaKey[ak] = list = new List<StrokeItem>();
            list.Add(st);
        }

        using var hlStyle = new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Flat,
            EndCap = CanvasCapStyle.Flat,
            LineJoin = CanvasLineJoin.Round
        };

        foreach (KeyValuePair<int, List<StrokeItem>> kvp in byAlphaKey)
        {
            float alpha = Math.Clamp(kvp.Key / 1000f, 0.01f, 1f);
            List<StrokeItem> strokes = kvp.Value;

            var bb = WorldRect.Empty;
            for (int i = 0; i < strokes.Count; i++)
                bb = bb.Union(strokes[i].Bounds);
            if (bb.IsEmpty) continue;

            int x0 = Math.Clamp((int)MathF.Floor((bb.Left - worldBox.Left) * scale) - 2, 0, pixelW);
            int y0 = Math.Clamp((int)MathF.Floor((bb.Top - worldBox.Top) * scale) - 2, 0, pixelH);
            int x1 = Math.Clamp((int)MathF.Ceiling((bb.Right - worldBox.Left) * scale) + 2, 0, pixelW);
            int y1 = Math.Clamp((int)MathF.Ceiling((bb.Bottom - worldBox.Top) * scale) + 2, 0, pixelH);

            int rw = x1 - x0;
            int rh = y1 - y0;
            if (rw <= 0 || rh <= 0) continue;

            using var hlTarget = new CanvasRenderTarget(
                device, rw, rh, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);

            using (CanvasDrawingSession g = hlTarget.CreateDrawingSession())
            {
                g.Clear(Color.FromArgb(0, 0, 0, 0));
                g.Antialiasing = CanvasAntialiasing.Antialiased;
                g.Transform =
                    Matrix3x2.CreateTranslation(-worldBox.Left, -worldBox.Top) *
                    Matrix3x2.CreateScale(scale) *
                    Matrix3x2.CreateTranslation(-x0, -y0);

                for (int i = 0; i < strokes.Count; i++)
                {
                    StrokeItem st = strokes[i];
                    if (st.Points.Count == 0) continue;
                    Color col = AppPalette.ResolveColor(st.ColorKey, darkMode);
                    using CanvasGeometry? path = BuildPolylineGeometry(device, st.Points, closed: false);
                    if (path != null)
                        g.DrawGeometry(path, col, st.Width, hlStyle);
                    else if (st.Points.Count == 1)
                        g.FillRectangle(st.Points[0].X - st.Width * 0.5f, st.Points[0].Y - st.Width * 0.5f, st.Width, st.Width, col);
                }
            }

            if (!darkMode)
            {
                using var bgCopy = new CanvasRenderTarget(
                    device, rw, rh, 96f, DirectXPixelFormat.B8G8R8A8UIntNormalized, CanvasAlphaMode.Premultiplied);
                bgCopy.CopyPixelsFromBitmap(pageTarget, 0, 0, x0, y0, rw, rh);

                using var blend = new BlendEffect
                {
                    Mode = BlendEffectMode.Multiply,
                    Background = bgCopy,
                    Foreground = hlTarget
                };

                using CanvasDrawingSession ds = pageTarget.CreateDrawingSession();
                ds.Transform = Matrix3x2.Identity;
                using (ds.CreateLayer(alpha, new Rect(x0, y0, rw, rh)))
                {
                    ds.DrawImage(blend, x0, y0);
                }
            }
            else
            {
                using CanvasDrawingSession ds = pageTarget.CreateDrawingSession();
                ds.Transform = Matrix3x2.Identity;
                ds.DrawImage(hlTarget, new Rect(x0, y0, rw, rh), new Rect(0, 0, rw, rh), alpha, CanvasImageInterpolation.NearestNeighbor);
            }
        }
    }

    private static void DrawItemFallback(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CanvasItem item,
        float scale,
        bool darkMode,
        bool cheapPreview)
    {
        switch (item)
        {
            case StrokeItem st:
                if (st.IsNoteMark) DrawNoteBadge(ds, st, scale);
                else if (st.IsTape) DrawTapeFallback(ds, creator, st, scale, darkMode, cheapPreview);
                else DrawStrokeFallback(ds, creator, st, darkMode, cheapPreview);
                break;

            case TextItem txt:
                DrawTextFallback(ds, creator, txt, darkMode);
                break;
        }
    }

    private static void DrawStrokeFallback(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem st,
        bool darkMode,
        bool cheapPreview)
    {
        if (st.Points.Count == 0) return;

        Color baseColor = AppPalette.ResolveColor(st.ColorKey, darkMode);
        float alpha = st.EffectiveOpacity(darkMode);
        Color color = WithAlpha(baseColor, alpha);

        // Interior shape fill (Solid / Hachure / Cross)
        if (st.FillStyle != ShapeFillStyle.None && st.Points.Count >= 3)
        {
            using CanvasGeometry? fillPoly = BuildPolylineGeometry(creator, st.Points, closed: true);
            if (fillPoly != null)
            {
                if (st.FillStyle == ShapeFillStyle.Solid)
                {
                    ds.FillGeometry(fillPoly, WithAlpha(baseColor, alpha * AppPalette.ShapeSolidFillAlpha));
                }
                else
                {
                    DrawHatchFillFallback(ds, creator, fillPoly, st.GeometryBounds, st.Width, st.FillStyle == ShapeFillStyle.Cross, WithAlpha(baseColor, alpha * 0.7f));
                }
            }
        }

        if (st.Points.Count == 1)
        {
            float r = st.Width * 0.5f * (0.55f + 0.9f * st.Points[0].Pressure);
            ds.FillCircle(st.Points[0].X, st.Points[0].Y, MathF.Max(0.5f, r), color);
            return;
        }

        // Determine segments excluded by filled ranges (fl spearhead polygons)
        int n = st.Points.Count;
        bool[] inFilled = new bool[n + 1];
        List<PointRange>? validRanges = null;
        if (st.FilledRanges is { Count: > 0 })
        {
            for (int r = 0; r < st.FilledRanges.Count; r++)
            {
                PointRange pr = st.FilledRanges[r];
                if (!pr.IsValid(n)) continue;
                (validRanges ??= new List<PointRange>()).Add(pr);
                for (int i = pr.Start + 1; i <= pr.End; i++)
                    inFilled[i] = true;
            }
        }

        bool useVariableRibbon = !cheapPreview
            && !st.IsHighlighter
            && st.DashStyle == StrokeDashStyle.Solid
            && HasPressureVariation(st.Points);

        using var strokeStyle = CreateStrokeStyle(st.Width, st.DashStyle, st.IsHighlighter);

        int segStart = 0;
        for (int i = 1; i <= n; i++)
        {
            if (i == n || inFilled[i])
            {
                if (i - 1 > segStart)
                {
                    int segLen = i - segStart;
                    if (useVariableRibbon)
                    {
                        DrawVariableWidthSegment(ds, creator, st.Points, segStart, segLen, st.Width, color);
                    }
                    else
                    {
                        int step = cheapPreview ? Math.Max(1, segLen / 20) : 1;
                        using CanvasGeometry? segGeo = BuildPolylineSegmentGeometry(creator, st.Points, segStart, segLen, step);
                        if (segGeo != null)
                            ds.DrawGeometry(segGeo, color, st.Width, strokeStyle);
                    }
                }
                segStart = i;
            }
        }

        // Filled polygons (e.g. spearhead arrowheads)
        if (validRanges != null)
        {
            for (int r = 0; r < validRanges.Count; r++)
            {
                PointRange pr = validRanges[r];
                using var pb = new CanvasPathBuilder(creator);
                pb.BeginFigure(st.Points[pr.Start].X, st.Points[pr.Start].Y);
                for (int i = pr.Start + 1; i <= pr.End; i++)
                    pb.AddLine(st.Points[i].X, st.Points[i].Y);
                pb.EndFigure(CanvasFigureLoop.Closed);
                using var poly = CanvasGeometry.CreatePath(pb);
                ds.FillGeometry(poly, color);
            }
        }
    }

    private static void DrawVariableWidthSegment(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        List<StrokePoint> pts,
        int start,
        int count,
        float baseWidth,
        Color color)
    {
        static float Rad(float p, float w) => MathF.Max(0.4f, w * 0.5f * (0.55f + 0.9f * Math.Clamp(p, 0.05f, 1f)));

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        for (int idx = start; idx < start + count - 1; idx++)
        {
            StrokePoint a = pts[idx];
            StrokePoint b = pts[idx + 1];
            float ra = Rad(a.Pressure, baseWidth);
            float rb = Rad(b.Pressure, baseWidth);
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float dist = MathF.Sqrt(dx * dx + dy * dy);
            if (dist < 0.001f) continue;

            float nx = -dy / dist;
            float ny = dx / dist;

            pb.BeginFigure(a.X + nx * ra, a.Y + ny * ra);
            pb.AddLine(b.X + nx * rb, b.Y + ny * rb);
            pb.AddLine(b.X - nx * rb, b.Y - ny * rb);
            pb.AddLine(a.X - nx * ra, a.Y - ny * ra);
            pb.EndFigure(CanvasFigureLoop.Closed);
        }

        using var geo = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geo, color);

        for (int idx = start; idx < start + count; idx++)
        {
            StrokePoint p = pts[idx];
            ds.FillCircle(p.X, p.Y, Rad(p.Pressure, baseWidth), color);
        }
    }

    private static void DrawHatchFillFallback(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CanvasGeometry clipGeo,
        WorldRect bounds,
        float strokeWidth,
        bool crossHatch,
        Color color)
    {
        float gap = MathF.Max(6f, strokeWidth * 3.2f);
        float hatchW = MathF.Max(0.9f, strokeWidth * 0.5f);
        float diag = bounds.Width + bounds.Height;

        using var pb = new CanvasPathBuilder(creator);
        for (float d = -bounds.Height; d <= diag; d += gap)
        {
            pb.BeginFigure(bounds.Left + d, bounds.Top);
            pb.AddLine(bounds.Left + d - bounds.Height, bounds.Bottom);
            pb.EndFigure(CanvasFigureLoop.Open);
        }

        if (crossHatch)
        {
            for (float d = -bounds.Height; d <= diag; d += gap)
            {
                pb.BeginFigure(bounds.Left + d, bounds.Bottom);
                pb.AddLine(bounds.Left + d - bounds.Height, bounds.Top);
                pb.EndFigure(CanvasFigureLoop.Open);
            }
        }

        using var lines = CanvasGeometry.CreatePath(pb);
        using (ds.CreateLayer(1f, clipGeo))
        {
            ds.DrawGeometry(lines, color, hatchW);
        }
    }

    private static void DrawTapeFallback(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem st,
        float scale,
        bool darkMode,
        bool cheapPreview)
    {
        if (st.Points.Count < 2) return;

        Color tapeColor = AppPalette.ResolveColor(st.ColorKey, darkMode);
        bool covered = st.IsTapeCovered;
        float alpha = covered ? 1.0f : AppPalette.TapeUncoveredAlpha;

        using var style = new CanvasStrokeStyle
        {
            StartCap = CanvasCapStyle.Flat,
            EndCap = CanvasCapStyle.Flat,
            LineJoin = CanvasLineJoin.Round
        };

        using CanvasGeometry? path = BuildPolylineGeometry(creator, st.Points, closed: false);
        if (path == null) return;

        if (covered && !cheapPreview)
        {
            var prev = ds.Transform;
            ds.Transform = Matrix3x2.CreateTranslation(st.Width * 0.04f, st.Width * 0.12f) * prev;
            Color shadow = Color.FromArgb(darkMode ? (byte)110 : (byte)55, 0, 0, 0);
            ds.DrawGeometry(path, shadow, st.Width, style);
            ds.Transform = prev;
        }

        ds.DrawGeometry(path, WithAlpha(tapeColor, alpha), st.Width, style);

        if (covered && !cheapPreview && st.TapePattern is { } pat && pat != TapePattern.Uni)
        {
            using CanvasGeometry strokeArea = path.Stroke(st.Width, style);
            using (ds.CreateLayer(1f, strokeArea))
            {
                DrawTapePatternOverlay(ds, creator, st.GeometryBounds.Expand(st.Width), pat, st.Width);
            }
        }
        else if (!covered)
        {
            float dashW = MathF.Max(1.0f, 1.3f / MathF.Max(0.2f, scale));
            using var outlineStyle = new CanvasStrokeStyle
            {
                CustomDashStyle = [5f / MathF.Max(0.5f, scale * dashW), 4f / MathF.Max(0.5f, scale * dashW)]
            };
            using CanvasGeometry edge = path.Stroke(st.Width, style);
            ds.DrawGeometry(edge, tapeColor, dashW, outlineStyle);
        }
    }

    private static void DrawTapePatternOverlay(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        WorldRect bb,
        TapePattern pattern,
        float tapeWidth)
    {
        Color accent = Color.FromArgb(95, 255, 255, 255);
        float step = MathF.Max(8f, tapeWidth * 0.45f);

        if (pattern == TapePattern.Streifen)
        {
            float diag = bb.Width + bb.Height;
            using var pb = new CanvasPathBuilder(creator);
            for (float d = -bb.Height; d <= diag; d += step)
            {
                pb.BeginFigure(bb.Left + d, bb.Top);
                pb.AddLine(bb.Left + d - bb.Height, bb.Bottom);
                pb.EndFigure(CanvasFigureLoop.Open);
            }
            using var geo = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(geo, accent, step * 0.34f);
        }
        else if (pattern == TapePattern.Punkte)
        {
            float r = step * 0.18f;
            for (float y = bb.Top; y <= bb.Bottom; y += step)
            {
                int row = (int)MathF.Floor((y - bb.Top) / step);
                float ox = (row & 1) == 1 ? step * 0.5f : 0f;
                for (float x = bb.Left + ox; x <= bb.Right; x += step)
                    ds.FillCircle(x, y, r, accent);
            }
        }
        else if (pattern == TapePattern.Karo)
        {
            float lineW = step * 0.28f;
            for (float x = bb.Left; x <= bb.Right; x += step)
                ds.FillRectangle(x, bb.Top, lineW, bb.Height, Color.FromArgb(65, 255, 255, 255));
            for (float y = bb.Top; y <= bb.Bottom; y += step)
                ds.FillRectangle(bb.Left, y, bb.Width, lineW, Color.FromArgb(65, 255, 255, 255));
        }
        else
        {
            // Soft motif dots fallback when CustomItemRenderer (TapeEngine) is not supplied
            float r = MathF.Max(2.2f, tapeWidth * 0.14f);
            float spacing = MathF.Max(14f, tapeWidth * 0.95f);
            for (float y = bb.Top + spacing * 0.5f; y <= bb.Bottom; y += spacing)
                for (float x = bb.Left + spacing * 0.5f; x <= bb.Right; x += spacing)
                    ds.FillCircle(x, y, r, Color.FromArgb(145, 255, 255, 255));
        }
    }

    private static void DrawTextFallback(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TextItem txt,
        bool darkMode)
    {
        if (txt.Runs.Count == 0) return;

        var fullText = new StringBuilder();
        var spans = new List<(int Start, int Length, TextRun Run)>(txt.Runs.Count);
        for (int i = 0; i < txt.Runs.Count; i++)
        {
            TextRun run = txt.Runs[i];
            int start = fullText.Length;
            string s = run.Text ?? string.Empty;
            fullText.Append(s);
            if (s.Length > 0)
                spans.Add((start, s.Length, run));
        }

        if (fullText.Length == 0) return;

        float lh = txt.FontSize * AppPalette.TextLineHeightMultiplier;
        using var fmt = new CanvasTextFormat
        {
            FontFamily = txt.FontFamily.PrimaryFontName(),
            FontSize = txt.FontSize,
            WordWrapping = CanvasWordWrapping.Wrap,
            LineSpacingMode = CanvasLineSpacingMode.Uniform,
            LineSpacing = lh,
            LineSpacingBaseline = txt.FontSize * 1.05f,
            HorizontalAlignment = txt.Alignment switch
            {
                TextAlignment.Center => CanvasHorizontalAlignment.Center,
                TextAlignment.Right => CanvasHorizontalAlignment.Right,
                _ => CanvasHorizontalAlignment.Left
            }
        };

        using var layout = new CanvasTextLayout(creator, fullText.ToString(), fmt, MathF.Max(1f, txt.Width), MathF.Max(lh, txt.Height * 2f));
        Color defaultColor = AppPalette.ResolveColor(txt.ColorKey, darkMode);

        for (int i = 0; i < spans.Count; i++)
        {
            var (start, len, run) = spans[i];
            if (run.Bold)
                layout.SetFontWeight(start, len, new FontWeight { Weight = 700 });
            if (run.Italic)
                layout.SetFontStyle(start, len, FontStyle.Italic);
            if (run.Underline)
                layout.SetUnderline(start, len, true);
            if (run.Strikethrough)
                layout.SetStrikethrough(start, len, true);
            if (!string.IsNullOrEmpty(run.ColorKey))
                layout.SetColor(start, len, AppPalette.ResolveColor(run.ColorKey, darkMode));
        }

        ds.DrawTextLayout(layout, txt.X, txt.Y, defaultColor);
    }

    private static void DrawNoteBadge(CanvasDrawingSession ds, StrokeItem st, float scale)
    {
        WorldRect b = st.GeometryBounds;
        if (b.IsEmpty) return;

        float r = MathF.Min(8f / MathF.Max(0.1f, scale), MathF.Min(b.Width / 2.4f, b.Height / 2.4f));
        if (!(r > 0f)) return;

        float x = b.Right - r * 0.95f;
        float y = b.Top + r * 0.95f;

        ds.FillCircle(x, y, r, AppPalette.NoteBadgeFill);
        ds.DrawCircle(x, y, r, AppPalette.NoteBadgeStroke, r * 0.2f);
        ds.FillCircle(x, y - r * 0.42f, r * 0.19f, AppPalette.NoteBadgeStroke);
        ds.FillRectangle(x - r * 0.15f, y - r * 0.12f, r * 0.30f, r * 0.60f, AppPalette.NoteBadgeStroke);
    }

    private static void DrawMissingImagePlaceholder(CanvasDrawingSession ds, ImageItem img, float scale)
    {
        var rect = new Rect(img.X, img.Y, img.Width, img.Height);
        ds.FillRectangle(rect, Color.FromArgb(38, 128, 128, 128));
        float lw = MathF.Max(1f, 2f / MathF.Max(0.1f, scale));
        Color stroke = Color.FromArgb(153, 128, 128, 128);
        ds.DrawLine(img.X, img.Y, img.X + img.Width, img.Y + img.Height, stroke, lw);
        ds.DrawLine(img.X + img.Width, img.Y, img.X, img.Y + img.Height, stroke, lw);
    }

    private static CanvasStrokeStyle CreateStrokeStyle(float width, StrokeDashStyle dashStyle, bool isHighlighter)
    {
        var style = new CanvasStrokeStyle
        {
            StartCap = isHighlighter ? CanvasCapStyle.Flat : CanvasCapStyle.Round,
            EndCap = isHighlighter ? CanvasCapStyle.Flat : CanvasCapStyle.Round,
            DashCap = CanvasCapStyle.Round,
            LineJoin = CanvasLineJoin.Round
        };

        float w = MathF.Max(0.25f, width);
        if (dashStyle == StrokeDashStyle.Dash)
        {
            float on = MathF.Max(6f, w * 3.4f);
            float gap = MathF.Max(4.5f, w * 2.3f);
            style.CustomDashStyle = [on / w, gap / w];
        }
        else if (dashStyle == StrokeDashStyle.Dot)
        {
            float gap = MathF.Max(4.5f, w * 2.9f);
            style.CustomDashStyle = [0.01f / w, gap / w];
        }

        return style;
    }

    private static CanvasGeometry? BuildPolylineGeometry(ICanvasResourceCreator creator, List<StrokePoint> pts, bool closed)
    {
        if (pts.Count < 2) return null;
        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(pts[0].X, pts[0].Y);
        for (int i = 1; i < pts.Count; i++)
            pb.AddLine(pts[i].X, pts[i].Y);
        pb.EndFigure(closed ? CanvasFigureLoop.Closed : CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static CanvasGeometry? BuildPolylineSegmentGeometry(
        ICanvasResourceCreator creator,
        List<StrokePoint> pts,
        int start,
        int count,
        int step)
    {
        if (count < 2) return null;
        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(pts[start].X, pts[start].Y);
        int end = start + count - 1;
        for (int i = start + step; i < end; i += step)
            pb.AddLine(pts[i].X, pts[i].Y);
        pb.AddLine(pts[end].X, pts[end].Y);
        pb.EndFigure(CanvasFigureLoop.Open);
        return CanvasGeometry.CreatePath(pb);
    }

    private static bool HasPressureVariation(List<StrokePoint> pts)
    {
        if (pts.Count < 2) return false;
        float first = pts[0].Pressure;
        for (int i = 1; i < pts.Count; i++)
            if (MathF.Abs(pts[i].Pressure - first) > 0.015f)
                return true;
        return false;
    }

    private static Color WithAlpha(Color c, float alpha)
        => Color.FromArgb((byte)Math.Clamp((int)MathF.Round(c.A * alpha), 0, 255), c.R, c.G, c.B);

    // ---------- Bitmap Encoding Helpers ----------

    private static async Task<byte[]> EncodeTargetAsync(
        CanvasRenderTarget target,
        CanvasBitmapFileFormat format,
        float quality,
        CancellationToken ct)
    {
        using var ras = new InMemoryRandomAccessStream();
        await target.SaveAsync(ras, format, quality).AsTask(ct).ConfigureAwait(false);
        ras.Seek(0);
        using Stream readStream = ras.AsStreamForRead();
        using var ms = new MemoryStream((int)Math.Min(ras.Size, int.MaxValue));
        await readStream.CopyToAsync(ms, ct).ConfigureAwait(false);
        return ms.ToArray();
    }

    private static async Task<PdfEncodedPage> EncodeTargetForPdfAsync(
        CanvasRenderTarget target,
        double widthPt,
        double heightPt,
        PdfImageEncoding encoding,
        float jpegQuality,
        CancellationToken ct)
    {
        int w = (int)target.SizeInPixels.Width;
        int h = (int)target.SizeInPixels.Height;

        if (encoding == PdfImageEncoding.Jpeg)
        {
            byte[] jpg = await EncodeTargetAsync(target, CanvasBitmapFileFormat.Jpeg, jpegQuality, ct).ConfigureAwait(false);
            return new PdfEncodedPage(w, h, widthPt, heightPt, "DCTDecode", jpg);
        }

        // Lossless 24-bit RGB compressed via RFC 1950 ZLibStream (/FlateDecode), banded to keep peak RAM low.
        // Win2D B8G8R8A8UIntNormalized pixel order: byte[0]=B, byte[1]=G, byte[2]=R, byte[3]=A.
        int bandRows = Math.Max(1, 1_000_000 / Math.Max(1, w));
        using var compressed = new MemoryStream(Math.Max(16384, w * h / 4));
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            byte[] rgbBand = new byte[w * Math.Min(bandRows, h) * 3];
            for (int y = 0; y < h; y += bandRows)
            {
                ct.ThrowIfCancellationRequested();
                int bh = Math.Min(bandRows, h - y);
                byte[] bgra = target.GetPixelBytes(0, y, w, bh);
                int rgbLen = w * bh * 3;
                for (int src = 0, dst = 0; src < bgra.Length; src += 4, dst += 3)
                {
                    rgbBand[dst] = bgra[src + 2];     // R
                    rgbBand[dst + 1] = bgra[src + 1]; // G
                    rgbBand[dst + 2] = bgra[src];     // B
                }
                zlib.Write(rgbBand, 0, rgbLen);
            }
        }

        return new PdfEncodedPage(w, h, widthPt, heightPt, "FlateDecode", compressed.ToArray());
    }
}
