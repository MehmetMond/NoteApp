using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using NotizenWinUI.Models;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI;

namespace NotizenWinUI.Engine;

public sealed class PdfPageManager : IDisposable
{
    private const float LowResWidth = 420f;
    private const float MaxHighResWidth = 2400f;
    private const float UpgradeThreshold = 0.72f;
    private const int MaxHighResEntries = 14;
    private const int MaxLowResEntries = 80;
    private const int MaxConcurrentRenders = 2;

    private sealed class HighResEntry
    {
        public HighResEntry(CanvasBitmap bitmap, float pixelWidth, long lastUsedTick)
        {
            Bitmap = bitmap;
            PixelWidth = pixelWidth;
            LastUsedTick = lastUsedTick;
        }

        public CanvasBitmap Bitmap { get; }
        public float PixelWidth { get; }
        public long LastUsedTick { get; set; }
    }

    private readonly Dictionary<int, CanvasBitmap> _lowRes = new();
    private readonly Dictionary<int, long> _lowResTicks = new();
    private readonly Dictionary<int, HighResEntry> _highRes = new();
    private readonly Dictionary<int, WorldRect> _pageBounds = new();
    private readonly HashSet<int> _inFlight = new();
    private readonly HashSet<int> _failedPages = new();
    private readonly SemaphoreSlim _renderSemaphore = new(MaxConcurrentRenders, MaxConcurrentRenders);

    private PdfDocument? _document;
    private CanvasDevice? _activeDevice;
    private DispatcherQueue? _dispatcher;
    private int _docGeneration;
    private int _cacheGeneration;
    private long _tick;
    private bool _disposed;

    public event Action<WorldRect>? PageRendered;

    public bool HasDocument => _document != null;
    public int PageCount => _document != null ? (int)_document.PageCount : 0;
    public int CachedBitmapCount => _lowRes.Count + _highRes.Count;
    public string? FileName { get; private set; }

    public async Task<List<PdfPageItem>> LoadPdfAsync(
        StorageFile file,
        ICanvasResourceCreator creator,
        DispatcherQueue dispatcher)
    {
        ArgumentNullException.ThrowIfNull(file);
        ArgumentNullException.ThrowIfNull(creator);
        ArgumentNullException.ThrowIfNull(dispatcher);
        ObjectDisposedException.ThrowIf(_disposed, this);

        Clear();

        int docGen = _docGeneration;
        _dispatcher = dispatcher;
        _activeDevice = creator.Device;

        PdfDocument loadedDoc = await PdfDocument.LoadFromFileAsync(file);

        if (_disposed || _docGeneration != docGen)
        {
            return new List<PdfPageItem>();
        }

        _document = loadedDoc;
        FileName = file.Name;

        int count = (int)loadedDoc.PageCount;
        var pages = new List<PdfPageItem>(count);
        _pageBounds.Clear();

        float currentY = 0f;
        for (int i = 0; i < count; i++)
        {
            using PdfPage page = loadedDoc.GetPage((uint)i);
            double origW = page.Size.Width;
            double origH = page.Size.Height;

            float width = PaperConfig.A4Width;
            float height = origW > 0.001
                ? (float)(PaperConfig.A4Width * (origH / origW))
                : PaperConfig.A4Height;

            var bounds = new WorldRect(0f, currentY, width, currentY + height);
            pages.Add(new PdfPageItem
            {
                PageIndex = i,
                Bounds = bounds,
                OriginalWidth = (float)origW,
                OriginalHeight = (float)origH
            });

            _pageBounds[i] = bounds;
            currentY += height + PaperConfig.SheetGap;
        }

        return pages;
    }

    public CanvasBitmap? GetBitmapForPage(int pageIndex, float desiredPixelWidth, ICanvasResourceCreator creator)
    {
        if (_disposed || _document == null || _dispatcher == null)
            return null;
        if (pageIndex < 0 || pageIndex >= PageCount)
            return null;

        CanvasDevice device = creator.Device;
        if (_activeDevice != null && !ReferenceEquals(_activeDevice, device))
        {
            OnDeviceChanged();
        }
        _activeDevice = device;

        float targetWidth = Math.Clamp(desiredPixelWidth, LowResWidth, MaxHighResWidth);

        HighResEntry? hi = null;
        if (_highRes.TryGetValue(pageIndex, out HighResEntry? foundHi))
        {
            foundHi.LastUsedTick = ++_tick;
            hi = foundHi;
        }

        CanvasBitmap? lo = null;
        if (_lowRes.TryGetValue(pageIndex, out CanvasBitmap? foundLo))
        {
            _lowResTicks[pageIndex] = ++_tick;
            lo = foundLo;
        }

        if (!_inFlight.Contains(pageIndex) && !_failedPages.Contains(pageIndex))
        {
            if (hi == null && lo == null)
            {
                // Render fast ~420px preview first so pages never stay blank while scrolling
                ScheduleRender(pageIndex, LowResWidth, isLowRes: true, device);
            }
            else if (hi == null)
            {
                if (LowResWidth < targetWidth * UpgradeThreshold)
                {
                    ScheduleRender(pageIndex, targetWidth, isLowRes: false, device);
                }
            }
            else if (hi.PixelWidth < targetWidth * UpgradeThreshold)
            {
                ScheduleRender(pageIndex, targetWidth, isLowRes: false, device);
            }
        }

        return hi?.Bitmap ?? lo;
    }

    private void ScheduleRender(int pageIndex, float renderWidth, bool isLowRes, CanvasDevice device)
    {
        PdfDocument? doc = _document;
        DispatcherQueue? dispatcher = _dispatcher;
        if (doc == null || dispatcher == null)
            return;

        int cacheGen = _cacheGeneration;
        _inFlight.Add(pageIndex);

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _renderSemaphore.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (_disposed || Volatile.Read(ref _cacheGeneration) != cacheGen)
                    return;

                using PdfPage pdfPage = doc.GetPage((uint)pageIndex);
                double origW = pdfPage.Size.Width;
                double origH = pdfPage.Size.Height;
                double aspect = origW > 0.001
                    ? origH / origW
                    : (double)PaperConfig.A4Height / PaperConfig.A4Width;

                uint destW = (uint)Math.Clamp((int)MathF.Round(renderWidth), 64, 4096);
                uint destH = (uint)Math.Max(1, (int)MathF.Round((float)(destW * aspect)));

                if (_disposed || Volatile.Read(ref _cacheGeneration) != cacheGen)
                    return;

                using var stream = new InMemoryRandomAccessStream();
                var options = new PdfPageRenderOptions
                {
                    DestinationWidth = destW,
                    DestinationHeight = destH,
                    BackgroundColor = Color.FromArgb(255, 255, 255, 255)
                };

                await pdfPage.RenderToStreamAsync(stream, options);

                if (_disposed || Volatile.Read(ref _cacheGeneration) != cacheGen)
                    return;

                stream.Seek(0);
                CanvasBitmap bitmap = await CanvasBitmap.LoadAsync(device, stream);

                if (_disposed || Volatile.Read(ref _cacheGeneration) != cacheGen)
                {
                    bitmap.Dispose();
                    return;
                }

                bool enqueued = dispatcher.TryEnqueue(() =>
                {
                    if (_disposed || _cacheGeneration != cacheGen)
                    {
                        bitmap.Dispose();
                        return;
                    }

                    _inFlight.Remove(pageIndex);

                    if (isLowRes)
                    {
                        if (_lowRes.TryGetValue(pageIndex, out CanvasBitmap? oldLo))
                        {
                            oldLo.Dispose();
                        }
                        _lowRes[pageIndex] = bitmap;
                        _lowResTicks[pageIndex] = ++_tick;
                        EvictLowResIfNeeded(pageIndex);
                    }
                    else
                    {
                        if (_highRes.TryGetValue(pageIndex, out HighResEntry? oldHi))
                        {
                            oldHi.Bitmap.Dispose();
                        }
                        _highRes[pageIndex] = new HighResEntry(bitmap, destW, ++_tick);
                        EvictHighResIfNeeded(pageIndex);
                    }

                    if (_pageBounds.TryGetValue(pageIndex, out WorldRect bounds))
                    {
                        PageRendered?.Invoke(bounds);
                    }
                });

                if (!enqueued)
                {
                    bitmap.Dispose();
                }
            }
            catch (Exception)
            {
                if (!_disposed && Volatile.Read(ref _cacheGeneration) == cacheGen)
                {
                    dispatcher.TryEnqueue(() =>
                    {
                        if (!_disposed && _cacheGeneration == cacheGen)
                        {
                            _inFlight.Remove(pageIndex);
                            _failedPages.Add(pageIndex);
                        }
                    });
                }
            }
            finally
            {
                if (acquired)
                {
                    try
                    {
                        _renderSemaphore.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Disposed while render task was completing
                    }
                }
            }
        });
    }

    private void EvictHighResIfNeeded(int protectedPageIndex)
    {
        while (_highRes.Count > MaxHighResEntries)
        {
            int victimIndex = -1;
            long oldestTick = long.MaxValue;

            foreach (var kvp in _highRes)
            {
                if (kvp.Key == protectedPageIndex)
                    continue;
                if (kvp.Value.LastUsedTick < oldestTick)
                {
                    oldestTick = kvp.Value.LastUsedTick;
                    victimIndex = kvp.Key;
                }
            }

            if (victimIndex < 0)
                break;

            if (_highRes.Remove(victimIndex, out HighResEntry? victim))
            {
                victim.Bitmap.Dispose();
            }
        }
    }

    private void EvictLowResIfNeeded(int protectedPageIndex)
    {
        while (_lowRes.Count > MaxLowResEntries)
        {
            int victimIndex = -1;
            long oldestTick = long.MaxValue;

            foreach (var kvp in _lowResTicks)
            {
                if (kvp.Key == protectedPageIndex)
                    continue;
                if (kvp.Value < oldestTick)
                {
                    oldestTick = kvp.Value;
                    victimIndex = kvp.Key;
                }
            }

            if (victimIndex < 0)
                break;

            _lowResTicks.Remove(victimIndex);
            if (_lowRes.Remove(victimIndex, out CanvasBitmap? victim))
            {
                victim.Dispose();
            }
        }
    }

    public void Clear()
    {
        Interlocked.Increment(ref _docGeneration);
        OnDeviceChanged();
        _document = null;
        _pageBounds.Clear();
        FileName = null;
    }

    public void OnDeviceChanged()
    {
        Interlocked.Increment(ref _cacheGeneration);

        foreach (CanvasBitmap bmp in _lowRes.Values)
        {
            bmp.Dispose();
        }
        _lowRes.Clear();
        _lowResTicks.Clear();

        foreach (HighResEntry entry in _highRes.Values)
        {
            entry.Bitmap.Dispose();
        }
        _highRes.Clear();

        _inFlight.Clear();
        _failedPages.Clear();
        _activeDevice = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Clear();
        _dispatcher = null;
        _renderSemaphore.Dispose();
    }
}
