using Microsoft.Graphics.Canvas;
using NotizenWinUI.Models;
using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Data.Pdf;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Outcome of importing a PDF document via native <see cref="PdfDocument"/>.
/// Produces standard <see cref="ImageItem"/>s + <see cref="ImageRecord"/>s matching NoteApp v1.6.4
/// for seamless persistence, Undo/Redo, and <c>.notizen</c> Backup v3 round-tripping.
/// </summary>
public sealed record PdfImportResult(
    List<ImageItem> AddedItems,
    List<ImageRecord> AddedRecords,
    int FirstSheetIndex,
    int ExtraSheetsNeeded,
    int TotalPageCount,
    List<int> FailedPages,
    string FileName)
{
    public string FormatGermanToast(bool hasFixedPaper)
    {
        string bad = FailedPages.Count > 0 ? $", Seite {string.Join(", ", FailedPages)} fehlerhaft" : string.Empty;
        if (AddedItems.Count == 0)
            return "Keine PDF-Seite eingefügt" + bad;

        if (hasFixedPaper)
        {
            int first = FirstSheetIndex + 1;
            int last = FirstSheetIndex + AddedItems.Count;
            string pages = AddedItems.Count == 1
                ? $"1 PDF-Seite auf Blatt {first}"
                : $"{AddedItems.Count} PDF-Seiten auf Blatt {first}–{last}";
            return pages + " eingefügt" + bad;
        }

        string count = AddedItems.Count == 1 ? "1 Seite" : $"{AddedItems.Count} Seiten";
        return count + " eingefügt" + bad;
    }
}

/// <summary>
/// Native <c>Windows.Data.Pdf</c> importer and sheet-layout helper matching NoteApp v1.6.4 1:1:
/// <list type="bullet">
/// <item>DIN A4 / A3 Portrait / Cornell: places each PDF page centered on its own sheet (starting on the current sheet if free, else inserting sheets behind).</item>
/// <item>DIN A3 Landscape: places each PDF page in the left A4 half (<see cref="PaperConfig.PdfSlot"/>), leaving the right A4 half free for handwritten notes.</item>
/// <item>Infinite canvas: stacks PDF pages vertically at 1.3× PDF points with 30-unit spacing.</item>
/// </list>
/// Renders both compact full-res JPEG (~2.2× retina, capped at 10 MP) and 640 px low-res JPEG previews
/// directly via <c>Windows.Data.Pdf</c> so 50+ page PDFs import fast and stay low-RAM with <see cref="ImageStore"/>.
/// </summary>
public sealed class PdfPageManager : IDisposable
{
    private const float InfiniteScale = 1.3f;
    private const float InfiniteGap = 30f;
    private const float MaxPixelsPerPage = 10_000_000f;
    private const float TargetRetinaMultiplier = 2.2f;
    private bool _disposed;

    /// <summary>
    /// Imports a PDF file into <paramref name="doc"/> layout coordinates and returns the generated
    /// <see cref="ImageItem"/>s and <see cref="ImageRecord"/>s (caller commits to <see cref="DocumentState"/> in one Undo step).
    /// </summary>
    public async Task<PdfImportResult> ImportPdfAsync(
        StorageFile file,
        DocumentState doc,
        ImageStore? imageStore,
        int currentSheetIndex,
        Vector2 infiniteOriginWorld,
        Func<ImageRecord, Task>? persistRecordAsync = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(doc);
        ObjectDisposedException.ThrowIf(_disposed, this);

        PdfDocument pdf = await PdfDocument.LoadFromFileAsync(file);
        return await ImportLoadedPdfAsync(
            pdf,
            file.Name,
            doc,
            imageStore,
            currentSheetIndex,
            infiniteOriginWorld,
            persistRecordAsync,
            progress,
            ct).ConfigureAwait(false);
    }

    public async Task<PdfImportResult> ImportPdfFromStreamAsync(
        IRandomAccessStream stream,
        string fileName,
        DocumentState doc,
        ImageStore? imageStore,
        int currentSheetIndex,
        Vector2 infiniteOriginWorld,
        Func<ImageRecord, Task>? persistRecordAsync = null,
        IProgress<(int CurrentPage, int TotalPages)>? progress = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(doc);
        ObjectDisposedException.ThrowIf(_disposed, this);

        PdfDocument pdf = await PdfDocument.LoadFromStreamAsync(stream);
        return await ImportLoadedPdfAsync(
            pdf,
            fileName,
            doc,
            imageStore,
            currentSheetIndex,
            infiniteOriginWorld,
            persistRecordAsync,
            progress,
            ct).ConfigureAwait(false);
    }

    private async Task<PdfImportResult> ImportLoadedPdfAsync(
        PdfDocument pdf,
        string fileName,
        DocumentState doc,
        ImageStore? imageStore,
        int currentSheetIndex,
        Vector2 infiniteOriginWorld,
        Func<ImageRecord, Task>? persistRecordAsync,
        IProgress<(int CurrentPage, int TotalPages)>? progress,
        CancellationToken ct)
    {
        int totalPages = (int)pdf.PageCount;
        string pageId = doc.CurrentPage?.Id ?? string.Empty;
        PaperConfig paper = doc.Paper;

        var addedItems = new List<ImageItem>(totalPages);
        var addedRecords = new List<ImageRecord>(totalPages);
        var failedPages = new List<int>();

        if (paper.HasFixedPaper)
        {
            int cur = Math.Clamp(currentSheetIndex, 0, paper.EffectiveSheetCount - 1);
            WorldRect curSlot = paper.PdfSlot(cur);
            bool curSlotFree = !HasImageIntersecting(doc.Items, curSlot);
            WorldRect slot0 = paper.PdfSlot(0);

            for (int i = 0; i < totalPages; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((i + 1, totalPages));

                try
                {
                    using PdfPage page = pdf.GetPage((uint)i);
                    float origW = MathF.Max(1f, (float)page.Size.Width);
                    float origH = MathF.Max(1f, (float)page.Size.Height);
                    WorldRect box = FitInto(slot0, origW, origH);

                    ImageRecord rec = await RenderPdfPageToRecordAsync(page, origW, origH, box.Width, pageId, ct)
                        .ConfigureAwait(false);

                    if (persistRecordAsync != null)
                        await persistRecordAsync(rec).ConfigureAwait(false);

                    imageStore?.RegisterRecord(rec);
                    addedRecords.Add(rec);
                    addedItems.Add(new ImageItem
                    {
                        Id = IdGenerator.NewId(),
                        ImageId = rec.Id,
                        X = box.Left,
                        Y = box.Top,
                        Width = box.Width,
                        Height = box.Height,
                        PdfFileName = fileName,
                        PdfPageNumber = i + 1
                    });
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    failedPages.Add(i + 1);
                }
            }

            int firstSheet = curSlotFree ? cur : cur + 1;
            int extraSheets = Math.Max(0, addedItems.Count - (curSlotFree ? 1 : 0));
            float stepY = paper.SheetStepY;

            for (int j = 0; j < addedItems.Count; j++)
            {
                addedItems[j].Y += (firstSheet + j) * stepY;
            }

            return new PdfImportResult(
                addedItems,
                addedRecords,
                firstSheet,
                extraSheets,
                totalPages,
                failedPages,
                fileName);
        }
        else
        {
            // Infinite canvas: stack vertically with 30-unit gap (matches app.js insertPdf)
            float y = doc.SnapToGrid
                ? SnapAxis(infiniteOriginWorld.Y, 1, paper, doc.TileZoomLevel, roundUp: false)
                : infiniteOriginWorld.Y;
            float? x = null;

            for (int i = 0; i < totalPages; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report((i + 1, totalPages));

                try
                {
                    using PdfPage page = pdf.GetPage((uint)i);
                    float origW = MathF.Max(1f, (float)page.Size.Width);
                    float origH = MathF.Max(1f, (float)page.Size.Height);
                    float worldW = origW * InfiniteScale;
                    float worldH = origH * InfiniteScale;

                    ImageRecord rec = await RenderPdfPageToRecordAsync(page, origW, origH, worldW, pageId, ct)
                        .ConfigureAwait(false);

                    if (persistRecordAsync != null)
                        await persistRecordAsync(rec).ConfigureAwait(false);

                    imageStore?.RegisterRecord(rec);
                    addedRecords.Add(rec);

                    x ??= FindFreeSpotX(doc.Items, infiniteOriginWorld.X - worldW * 0.5f, y, worldW, doc.SnapToGrid, paper, doc.TileZoomLevel);

                    addedItems.Add(new ImageItem
                    {
                        Id = IdGenerator.NewId(),
                        ImageId = rec.Id,
                        X = x.Value,
                        Y = y,
                        Width = worldW,
                        Height = worldH,
                        PdfFileName = fileName,
                        PdfPageNumber = i + 1
                    });

                    y += worldH + InfiniteGap;
                    if (doc.SnapToGrid)
                        y = SnapAxis(y, 1, paper, doc.TileZoomLevel, roundUp: true);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    failedPages.Add(i + 1);
                }
            }

            return new PdfImportResult(
                addedItems,
                addedRecords,
                FirstSheetIndex: 0,
                ExtraSheetsNeeded: 0,
                TotalPageCount: totalPages,
                FailedPages: failedPages,
                FileName: fileName);
        }
    }

    private static async Task<ImageRecord> RenderPdfPageToRecordAsync(
        PdfPage page,
        float origW,
        float origH,
        float worldWidth,
        string pageId,
        CancellationToken ct)
    {
        float scale = Math.Clamp(worldWidth * TargetRetinaMultiplier / origW, 0.5f, 4.0f);
        scale = MathF.Min(scale, MathF.Sqrt(MaxPixelsPerPage / MathF.Max(1f, origW * origH)));

        uint fullW = (uint)Math.Clamp((int)MathF.Round(origW * scale), 64, 4096);
        uint fullH = (uint)Math.Max(1, (int)MathF.Round(origH * scale));

        byte[] fullBytes = await RenderPageJpegBytesAsync(page, fullW, fullH, ct).ConfigureAwait(false);

        byte[] lowBytes;
        if (fullW <= ImageRecord.LowResMaxWidth)
        {
            lowBytes = fullBytes;
        }
        else
        {
            uint lowW = ImageRecord.LowResMaxWidth;
            uint lowH = (uint)Math.Max(1, (int)MathF.Round(fullH * ((float)lowW / fullW)));
            lowBytes = await RenderPageJpegBytesAsync(page, lowW, lowH, ct).ConfigureAwait(false);
        }

        return new ImageRecord
        {
            Id = IdGenerator.NewId(),
            PageId = pageId,
            MimeType = "image/jpeg",
            PixelWidth = (int)fullW,
            PixelHeight = (int)fullH,
            FullBytes = fullBytes,
            LowResBytes = lowBytes
        };
    }

    private static async Task<byte[]> RenderPageJpegBytesAsync(
        PdfPage page,
        uint destW,
        uint destH,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        using var stream = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH,
            BackgroundColor = Color.FromArgb(255, 255, 255, 255),
            BitmapEncoderId = BitmapEncoder.JpegEncoderId
        };

        await page.RenderToStreamAsync(stream, options);
        ct.ThrowIfCancellationRequested();

        stream.Seek(0);
        ulong size = stream.Size;
        byte[] bytes = new byte[size];
        if (size > 0)
            await stream.ReadAsync(bytes.AsBuffer(), (uint)size, InputStreamOptions.None);
        return bytes;
    }

    /// <summary>
    /// Fits a rectangle of <paramref name="sourceWidth"/> × <paramref name="sourceHeight"/> centered inside
    /// <paramref name="slot"/> while preserving aspect ratio (1:1 with <c>fitInto</c> in <c>app.js</c>).
    /// </summary>
    public static WorldRect FitInto(WorldRect slot, float sourceWidth, float sourceHeight)
    {
        if (slot.IsEmpty || sourceWidth <= 0f || sourceHeight <= 0f)
            return slot;

        float sw = slot.Width;
        float sh = slot.Height;
        float s = MathF.Min(sw / sourceWidth, sh / sourceHeight);
        float w = sourceWidth * s;
        float h = sourceHeight * s;
        float x = slot.Left + (sw - w) * 0.5f;
        float y = slot.Top + (sh - h) * 0.5f;
        return new WorldRect(x, y, x + w, y + h);
    }

    /// <summary>
    /// Inserts <paramref name="extraSheets"/> blank DIN sheets directly after <paramref name="afterSheetIndex"/>
    /// by translating all items whose top edge lies below that sheet downward by <c>extraSheets * SheetStepY</c>.
    /// Exact port of <c>withSheets(items, k, m)</c> in <c>app.js</c>.
    /// </summary>
    public static List<CanvasItem> ShiftItemsBelowSheet(
        IReadOnlyList<CanvasItem> items,
        PaperConfig paper,
        int afterSheetIndex,
        int extraSheets)
    {
        if (extraSheets <= 0 || paper.IsInfinite)
            return new List<CanvasItem>(items);

        float cutY = paper.SheetRect(afterSheetIndex).Bottom + PaperConfig.SheetGap * 0.5f;
        float dy = extraSheets * paper.SheetStepY;

        var result = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem item = items[i];
            if (!item.Bounds.IsEmpty && item.Bounds.Top >= cutY)
            {
                result.Add(TranslateItemY(item, dy));
            }
            else
            {
                result.Add(item);
            }
        }
        return result;
    }

    /// <summary>
    /// Creates an <see cref="ImageRecord"/> and positioned <see cref="ImageItem"/> from raw image bytes
    /// (clipboard paste, file picker, or drag-and-drop), matching <c>insertImages</c> sizing in <c>app.js</c>.
    /// </summary>
    public static async Task<(ImageRecord Record, ImageItem Item)> CreateImageItemFromBytesAsync(
        byte[] fullBytes,
        string mimeType,
        string pageId,
        Vector2 centerWorld,
        float viewportWidthDip,
        float viewportHeightDip,
        float dpiScale,
        float zoom,
        bool snapToGrid,
        PaperConfig paper,
        IReadOnlyList<CanvasItem> existingItems,
        ICanvasResourceCreator creator,
        float offsetDip = 0f)
    {
        var (lowBytes, pw, ph) = await ImageStore.CreateLowResPreviewAsync(fullBytes, creator).ConfigureAwait(false);

        var rec = new ImageRecord
        {
            Id = IdGenerator.NewId(),
            PageId = pageId,
            MimeType = string.IsNullOrWhiteSpace(mimeType) ? "image/png" : mimeType,
            PixelWidth = pw,
            PixelHeight = ph,
            FullBytes = fullBytes,
            LowResBytes = lowBytes
        };

        float safeDpr = MathF.Max(dpiScale, 1f);
        float safeZoom = MathF.Max(zoom, 0.05f);
        float sw = MathF.Min(pw / safeDpr, MathF.Min(viewportWidthDip * 0.5f, (viewportHeightDip * 0.6f) * pw / MathF.Max(1f, ph)));
        float worldW = MathF.Max(20f, sw / safeZoom);
        float worldH = worldW * ph / MathF.Max(1f, pw);
        float offWorld = offsetDip / safeZoom;

        float rawY = centerWorld.Y - worldH * 0.5f + offWorld;
        float y = snapToGrid ? SnapAxis(rawY, 1, paper, safeZoom, roundUp: false) : rawY;
        float x = FindFreeSpotX(existingItems, centerWorld.X - worldW * 0.5f + offWorld, y, worldW, snapToGrid, paper, safeZoom);

        var item = new ImageItem
        {
            Id = IdGenerator.NewId(),
            ImageId = rec.Id,
            X = x,
            Y = y,
            Width = worldW,
            Height = worldH
        };

        return (rec, item);
    }

    /// <summary>
    /// Avoids stacking newly inserted images directly atop an existing image at the same coordinates
    /// (matches <c>freeSpot</c> in <c>app.js</c>).
    /// </summary>
    public static float FindFreeSpotX(
        IReadOnlyList<CanvasItem> existingItems,
        float preferredX,
        float y,
        float width,
        bool snapToGrid,
        PaperConfig paper,
        float zoom)
    {
        float x = snapToGrid ? SnapAxis(preferredX, 0, paper, zoom, roundUp: false) : preferredX;
        const int maxAttempts = 20;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            bool collision = false;
            for (int i = 0; i < existingItems.Count; i++)
            {
                if (existingItems[i] is ImageItem img &&
                    MathF.Abs(img.X - x) < 16f &&
                    MathF.Abs(img.Y - y) < 16f)
                {
                    collision = true;
                    break;
                }
            }

            if (!collision)
                break;

            x += width + InfiniteGap;
            if (snapToGrid)
                x = SnapAxis(x, 0, paper, zoom, roundUp: true);
        }
        return x;
    }

    private static bool HasImageIntersecting(IReadOnlyList<CanvasItem> items, WorldRect slot)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is ImageItem img && img.Bounds.Intersects(slot))
                return true;
        }
        return false;
    }

    private static float SnapAxis(float value, int axis, PaperConfig paper, float zoom, bool roundUp)
    {
        float origin = paper.GridOrigin(axis, value);
        float step = PaperConfig.VisibleSnapStep(zoom, paper.Pattern);
        float steps = (value - origin) / step;
        return origin + (roundUp ? MathF.Ceiling(steps) : MathF.Floor(steps + 0.5f)) * step;
    }

    private static CanvasItem TranslateItemY(CanvasItem item, float dy)
    {
        CanvasItem copy = item.DeepClone();
        switch (copy)
        {
            case StrokeItem st:
                for (int i = 0; i < st.Points.Count; i++)
                {
                    StrokePoint p = st.Points[i];
                    st.Points[i] = new StrokePoint(p.X, p.Y + dy, p.Pressure);
                }
                if (st.ShapeMeta != null)
                {
                    st.ShapeMeta.A = new Vector2(st.ShapeMeta.A.X, st.ShapeMeta.A.Y + dy);
                    st.ShapeMeta.B = new Vector2(st.ShapeMeta.B.X, st.ShapeMeta.B.Y + dy);
                    if (st.ShapeMeta.BendMidpoint.HasValue)
                    {
                        var m = st.ShapeMeta.BendMidpoint.Value;
                        st.ShapeMeta.BendMidpoint = new Vector2(m.X, m.Y + dy);
                    }
                }
                if (st.Graph != null)
                {
                    st.Graph.Box = st.Graph.Box.Translate(0f, dy);
                    st.Graph.Origin = new Vector2(st.Graph.Origin.X, st.Graph.Origin.Y + dy);
                }
                st.RecomputeBounds();
                break;

            case ImageItem img:
                img.Y += dy;
                break;

            case TextItem txt:
                txt.Y += dy;
                break;
        }
        return copy;
    }

    public void Dispose()
    {
        _disposed = true;
    }
}
