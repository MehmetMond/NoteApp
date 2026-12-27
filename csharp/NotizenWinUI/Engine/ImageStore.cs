using Microsoft.Graphics.Canvas;
using Microsoft.UI.Dispatching;
using NotizenWinUI.Models;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI;

namespace NotizenWinUI.Engine;

public enum ImageLoadState
{
    NotLoaded,
    Loading,
    Loaded,
    Missing,
    Error
}

/// <summary>
/// Two-tier Win2D GPU <see cref="CanvasBitmap"/> cache (<c>low</c> preview + <c>full</c> bitmap)
/// matching NoteApp v1.6.4's <c>IM</c> image cache (<c>loadLow</c>, <c>wantFull</c>, <c>evictFull</c>).
/// Decodes images off the UI thread from <see cref="ImageRecord"/> bytes or disk files and raises
/// <see cref="ImageDecoded"/> on the UI <see cref="DispatcherQueue"/> when a bitmap becomes ready.
/// </summary>
public sealed class ImageStore : IDisposable
{
    public const int MaxFullBitmaps = 18;
    public const int MaxLowBitmaps = 120;
    private const int MaxConcurrentDecodes = 3;
    private const float FullUpgradeRatio = 1.3f;

    private sealed class CacheEntry
    {
        public string Id { get; }
        public ImageRecord? Record { get; set; }
        public CanvasBitmap? Low { get; set; }
        public CanvasBitmap? Full { get; set; }
        public ImageLoadState LowState { get; set; } = ImageLoadState.NotLoaded;
        public bool FullLoading { get; set; }
        public bool FullFailed { get; set; }
        public long LastUsedTick { get; set; }

        public CacheEntry(string id) => Id = id;

        public void DisposeBitmaps()
        {
            Low?.Dispose();
            Low = null;
            Full?.Dispose();
            Full = null;
            LowState = ImageLoadState.NotLoaded;
            FullLoading = false;
            FullFailed = false;
        }
    }

    private readonly Dictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _decodeSemaphore = new(MaxConcurrentDecodes, MaxConcurrentDecodes);

    private CanvasDevice? _activeDevice;
    private DispatcherQueue? _dispatcher;
    private Func<string, Task<ImageRecord?>>? _recordLoader;
    private int _deviceGeneration;
    private long _tick;
    private bool _disposed;

    /// <summary>
    /// Raised on the configured UI <see cref="DispatcherQueue"/> (or inline if headless)
    /// whenever an image's low-res or full-res GPU bitmap finishes decoding or fails.
    /// </summary>
    public event Action<string>? ImageDecoded;

    /// <summary>
    /// Optional async loader wired to <c>LocalLibraryStore</c> to resolve <see cref="ImageRecord"/>s
    /// not yet registered in memory.
    /// </summary>
    public Func<string, Task<ImageRecord?>>? RecordLoader
    {
        get => _recordLoader;
        set => _recordLoader = value;
    }

    public int CachedLowCount
    {
        get
        {
            int count = 0;
            foreach (var e in _entries.Values)
                if (e.Low != null) count++;
            return count;
        }
    }

    public int CachedFullCount
    {
        get
        {
            int count = 0;
            foreach (var e in _entries.Values)
                if (e.Full != null) count++;
            return count;
        }
    }

    public int CachedBitmapCount => CachedLowCount + CachedFullCount;

    public ImageStore(DispatcherQueue? dispatcher = null, Func<string, Task<ImageRecord?>>? recordLoader = null)
    {
        _dispatcher = dispatcher;
        _recordLoader = recordLoader;
    }

    public void Configure(DispatcherQueue? dispatcher, Func<string, Task<ImageRecord?>>? recordLoader = null)
    {
        _dispatcher = dispatcher;
        if (recordLoader != null)
            _recordLoader = recordLoader;
    }

    /// <summary>
    /// Registers or updates an <see cref="ImageRecord"/> in the store so it can be decoded on demand.
    /// </summary>
    public void RegisterRecord(ImageRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (_disposed || string.IsNullOrEmpty(record.Id))
            return;

        if (!_entries.TryGetValue(record.Id, out CacheEntry? entry))
        {
            entry = new CacheEntry(record.Id);
            _entries[record.Id] = entry;
        }
        else if (!ReferenceEquals(entry.Record, record))
        {
            entry.DisposeBitmaps();
        }

        entry.Record = record;
    }

    public void RegisterRecords(IEnumerable<ImageRecord> records)
    {
        foreach (var rec in records)
            RegisterRecord(rec);
    }

    public void RemoveRecord(string imageId)
    {
        if (string.IsNullOrEmpty(imageId)) return;
        if (_entries.Remove(imageId, out CacheEntry? entry))
        {
            entry.DisposeBitmaps();
        }
    }

    public bool TryGetRecord(string imageId, out ImageRecord? record)
    {
        if (!string.IsNullOrEmpty(imageId) && _entries.TryGetValue(imageId, out CacheEntry? entry) && entry.Record != null)
        {
            record = entry.Record;
            return true;
        }

        record = null;
        return false;
    }

    public async Task<ImageRecord?> GetOrLoadRecordAsync(string imageId, CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(imageId))
            return null;

        if (_entries.TryGetValue(imageId, out CacheEntry? existing) && existing.Record != null)
            return existing.Record;

        var loader = _recordLoader;
        if (loader == null)
            return null;

        ImageRecord? loaded = await loader(imageId).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        if (loaded != null && !_disposed)
        {
            if (!_entries.TryGetValue(imageId, out CacheEntry? entry))
            {
                entry = new CacheEntry(imageId);
                _entries[imageId] = entry;
            }
            entry.Record ??= loaded;
        }

        return loaded;
    }

    /// <summary>
    /// Returns the best currently available GPU <see cref="CanvasBitmap"/> for <paramref name="imageId"/>
    /// and schedules background decode of low-res preview or full-res upgrade as needed.
    /// </summary>
    public CanvasBitmap? GetBitmapForDraw(
        string imageId,
        float desiredDeviceWidthPx,
        ICanvasResourceCreator creator,
        bool allowFullQuality,
        out ImageLoadState state)
    {
        state = ImageLoadState.NotLoaded;
        if (_disposed || string.IsNullOrEmpty(imageId))
            return null;

        CanvasDevice device = creator.Device;
        if (_activeDevice != null && !ReferenceEquals(_activeDevice, device))
        {
            OnDeviceChanged();
        }
        _activeDevice = device;

        if (!_entries.TryGetValue(imageId, out CacheEntry? entry))
        {
            entry = new CacheEntry(imageId);
            _entries[imageId] = entry;
        }

        entry.LastUsedTick = ++_tick;

        // First trigger low-res load if not started yet
        if (entry.Low == null && entry.LowState == ImageLoadState.NotLoaded)
        {
            ScheduleLowDecode(entry, device);
        }

        state = entry.LowState;

        if (entry.Low != null && (!allowFullQuality || desiredDeviceWidthPx <= entry.Low.SizeInPixels.Width * FullUpgradeRatio))
        {
            return entry.Low;
        }

        if (allowFullQuality && entry.Full == null && !entry.FullLoading && !entry.FullFailed && entry.Record != null)
        {
            ScheduleFullDecode(entry, device);
        }

        return entry.Full ?? entry.Low;
    }

    /// <summary>
    /// Synchronously (awaitably) loads a full-resolution <see cref="CanvasBitmap"/> for deterministic
    /// PNG/PDF export and thumbnail generation. Caller owns the returned bitmap ONLY if not cached —
    /// wait: to avoid ownership confusion, this returns a freshly loaded <see cref="CanvasBitmap"/>
    /// that the caller MUST dispose!
    /// </summary>
    public async Task<CanvasBitmap?> LoadFullBitmapForExportAsync(
        string imageId,
        ICanvasResourceCreator creator,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrEmpty(imageId))
            return null;

        ImageRecord? record = await GetOrLoadRecordAsync(imageId, ct).ConfigureAwait(false);
        if (record == null)
            return null;

        byte[]? bytes = await ReadFullBytesAsync(record, ct).ConfigureAwait(false);
        if (bytes == null || bytes.Length == 0)
            return null;

        return await DecodeBytesAsync(creator.Device, bytes).ConfigureAwait(false);
    }

    /// <summary>
    /// Draws an <see cref="ImageItem"/> in world space onto <paramref name="ds"/>,
    /// showing a subtle placeholder (or error cross) while loading or missing (1:1 with <c>drawImageItem</c>).
    /// </summary>
    public void DrawImageItem(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        ImageItem item,
        float deviceScale,
        bool highQuality = true)
    {
        float desiredPxW = item.Width * MathF.Max(deviceScale, 0.01f);
        CanvasBitmap? bmp = GetBitmapForDraw(item.ImageId, desiredPxW, creator, highQuality, out ImageLoadState state);
        var destRect = new Rect(item.X, item.Y, item.Width, item.Height);

        if (bmp != null)
        {
            var interp = highQuality ? CanvasImageInterpolation.HighQualityCubic : CanvasImageInterpolation.Linear;
            ds.DrawImage(bmp, destRect, bmp.Bounds, 1.0f, interp);
            return;
        }

        // Loading / error placeholder matching app.js drawImageItem
        ds.FillRectangle(destRect, Color.FromArgb(38, 128, 128, 128));
        if (state is ImageLoadState.Error or ImageLoadState.Missing)
        {
            float strokeW = 2f / MathF.Max(deviceScale, 0.01f);
            Color crossColor = Color.FromArgb(153, 128, 128, 128);
            ds.DrawLine(item.X, item.Y, item.X + item.Width, item.Y + item.Height, crossColor, strokeW);
            ds.DrawLine(item.X + item.Width, item.Y, item.X, item.Y + item.Height, crossColor, strokeW);
        }
    }

    /// <summary>
    /// Downscales <paramref name="fullBytes"/> on GPU to a compact JPEG preview (max <paramref name="maxWidth"/> px wide)
    /// and returns the preview bytes alongside the original pixel dimensions.
    /// </summary>
    public static async Task<(byte[] LowBytes, int PixelWidth, int PixelHeight)> CreateLowResPreviewAsync(
        byte[] fullBytes,
        ICanvasResourceCreator creator,
        int maxWidth = ImageRecord.LowResMaxWidth)
    {
        ArgumentNullException.ThrowIfNull(fullBytes);
        ArgumentNullException.ThrowIfNull(creator);

        using CanvasBitmap full = await DecodeBytesAsync(creator.Device, fullBytes).ConfigureAwait(false);
        int origW = (int)full.SizeInPixels.Width;
        int origH = (int)full.SizeInPixels.Height;

        if (origW <= maxWidth)
        {
            using var sameStream = new InMemoryRandomAccessStream();
            await full.SaveAsync(sameStream, CanvasBitmapFileFormat.Jpeg, 0.85f);
            return (await ReadStreamAllBytesAsync(sameStream).ConfigureAwait(false), origW, origH);
        }

        int targetW = Math.Max(1, maxWidth);
        int targetH = Math.Max(1, (int)MathF.Round(origH * ((float)targetW / origW)));

        using var rt = new CanvasRenderTarget(creator.Device, targetW, targetH, 96f);
        using (var ds = rt.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(255, 255, 255, 255));
            ds.DrawImage(full, new Rect(0, 0, targetW, targetH), full.Bounds, 1.0f, CanvasImageInterpolation.HighQualityCubic);
        }

        using var outStream = new InMemoryRandomAccessStream();
        await rt.SaveAsync(outStream, CanvasBitmapFileFormat.Jpeg, 0.85f);
        byte[] lowBytes = await ReadStreamAllBytesAsync(outStream).ConfigureAwait(false);
        return (lowBytes, origW, origH);
    }

    private void ScheduleLowDecode(CacheEntry entry, CanvasDevice device)
    {
        entry.LowState = ImageLoadState.Loading;
        int gen = Volatile.Read(ref _deviceGeneration);
        string id = entry.Id;
        ImageRecord? knownRecord = entry.Record;
        var loader = _recordLoader;

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _decodeSemaphore.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (_disposed || Volatile.Read(ref _deviceGeneration) != gen)
                    return;

                ImageRecord? rec = knownRecord;
                if (rec == null && loader != null)
                {
                    rec = await loader(id).ConfigureAwait(false);
                }

                if (_disposed || Volatile.Read(ref _deviceGeneration) != gen)
                    return;

                if (rec == null)
                {
                    PostToUi(() =>
                    {
                        if (_disposed || _deviceGeneration != gen) return;
                        if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                        {
                            cur.LowState = ImageLoadState.Missing;
                            ImageDecoded?.Invoke(id);
                        }
                    });
                    return;
                }

                byte[]? lowBytes = rec.LowResBytes;
                CanvasBitmap? decodedLow = null;

                if (lowBytes != null && lowBytes.Length > 0)
                {
                    decodedLow = await DecodeBytesAsync(device, lowBytes).ConfigureAwait(false);
                }
                else
                {
                    byte[]? fullBytes = await ReadFullBytesAsync(rec, CancellationToken.None).ConfigureAwait(false);
                    if (fullBytes == null || fullBytes.Length == 0)
                    {
                        PostToUi(() =>
                        {
                            if (_disposed || _deviceGeneration != gen) return;
                            if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                            {
                                cur.Record = rec;
                                cur.LowState = ImageLoadState.Missing;
                                ImageDecoded?.Invoke(id);
                            }
                        });
                        return;
                    }

                    CanvasBitmap? fullBmp = await DecodeBytesAsync(device, fullBytes).ConfigureAwait(false);
                    try
                    {
                        int pw = (int)fullBmp.SizeInPixels.Width;
                        int ph = (int)fullBmp.SizeInPixels.Height;
                        if (rec.PixelWidth <= 0) rec.PixelWidth = pw;
                        if (rec.PixelHeight <= 0) rec.PixelHeight = ph;

                        if (pw <= ImageRecord.LowResMaxWidth)
                        {
                            // Reuse decoded bitmap directly without decoding fullBytes twice
                            decodedLow = fullBmp;
                            fullBmp = null;
                        }
                        else
                        {
                            int tw = ImageRecord.LowResMaxWidth;
                            int th = Math.Max(1, (int)MathF.Round(ph * ((float)tw / pw)));
                            var rt = new CanvasRenderTarget(device, tw, th, 96f);
                            using (var ds = rt.CreateDrawingSession())
                            {
                                ds.Clear(Color.FromArgb(0, 0, 0, 0));
                                ds.DrawImage(fullBmp, new Rect(0, 0, tw, th), fullBmp.Bounds, 1.0f, CanvasImageInterpolation.HighQualityCubic);
                            }
                            decodedLow = rt;
                        }
                    }
                    finally
                    {
                        fullBmp?.Dispose();
                    }
                }

                if (_disposed || Volatile.Read(ref _deviceGeneration) != gen)
                {
                    decodedLow.Dispose();
                    return;
                }

                PostToUi(() =>
                {
                    if (_disposed || _deviceGeneration != gen)
                    {
                        decodedLow.Dispose();
                        return;
                    }

                    if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                    {
                        cur.Record = rec;
                        cur.Low?.Dispose();
                        cur.Low = decodedLow;
                        cur.LowState = ImageLoadState.Loaded;
                        cur.LastUsedTick = ++_tick;
                        EvictLowIfNeeded(id);
                        ImageDecoded?.Invoke(id);
                    }
                    else
                    {
                        decodedLow.Dispose();
                    }
                });
            }
            catch
            {
                if (!_disposed && Volatile.Read(ref _deviceGeneration) == gen)
                {
                    PostToUi(() =>
                    {
                        if (_disposed || _deviceGeneration != gen) return;
                        if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                        {
                            cur.LowState = ImageLoadState.Error;
                            ImageDecoded?.Invoke(id);
                        }
                    });
                }
            }
            finally
            {
                if (acquired)
                {
                    try { _decodeSemaphore.Release(); } catch (ObjectDisposedException) { }
                }
            }
        });
    }

    private void ScheduleFullDecode(CacheEntry entry, CanvasDevice device)
    {
        entry.FullLoading = true;
        int gen = Volatile.Read(ref _deviceGeneration);
        string id = entry.Id;
        ImageRecord? rec = entry.Record;
        if (rec == null)
        {
            entry.FullLoading = false;
            return;
        }

        _ = Task.Run(async () =>
        {
            bool acquired = false;
            try
            {
                await _decodeSemaphore.WaitAsync().ConfigureAwait(false);
                acquired = true;

                if (_disposed || Volatile.Read(ref _deviceGeneration) != gen)
                    return;

                byte[]? fullBytes = await ReadFullBytesAsync(rec, CancellationToken.None).ConfigureAwait(false);
                if (fullBytes == null || fullBytes.Length == 0)
                {
                    PostToUi(() =>
                    {
                        if (_disposed || _deviceGeneration != gen) return;
                        if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                        {
                            cur.FullLoading = false;
                            cur.FullFailed = true;
                        }
                    });
                    return;
                }

                CanvasBitmap fullBmp = await DecodeBytesAsync(device, fullBytes).ConfigureAwait(false);
                if (_disposed || Volatile.Read(ref _deviceGeneration) != gen)
                {
                    fullBmp.Dispose();
                    return;
                }

                PostToUi(() =>
                {
                    if (_disposed || _deviceGeneration != gen)
                    {
                        fullBmp.Dispose();
                        return;
                    }

                    if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                    {
                        cur.Full?.Dispose();
                        cur.Full = fullBmp;
                        cur.FullLoading = false;
                        cur.LastUsedTick = ++_tick;
                        EvictFullIfNeeded(id);
                        ImageDecoded?.Invoke(id);
                    }
                    else
                    {
                        fullBmp.Dispose();
                    }
                });
            }
            catch
            {
                if (!_disposed && Volatile.Read(ref _deviceGeneration) == gen)
                {
                    PostToUi(() =>
                    {
                        if (_disposed || _deviceGeneration != gen) return;
                        if (_entries.TryGetValue(id, out var cur) && ReferenceEquals(cur, entry))
                        {
                            cur.FullLoading = false;
                            cur.FullFailed = true;
                        }
                    });
                }
            }
            finally
            {
                if (acquired)
                {
                    try { _decodeSemaphore.Release(); } catch (ObjectDisposedException) { }
                }
            }
        });
    }

    private void EvictFullIfNeeded(string protectedId)
    {
        while (CachedFullCount > MaxFullBitmaps)
        {
            CacheEntry? victim = null;
            long oldest = long.MaxValue;

            foreach (var e in _entries.Values)
            {
                if (e.Full == null || string.Equals(e.Id, protectedId, StringComparison.Ordinal))
                    continue;
                if (e.LastUsedTick < oldest)
                {
                    oldest = e.LastUsedTick;
                    victim = e;
                }
            }

            if (victim == null) break;
            victim.Full?.Dispose();
            victim.Full = null;
        }
    }

    private void EvictLowIfNeeded(string protectedId)
    {
        while (CachedLowCount > MaxLowBitmaps)
        {
            CacheEntry? victim = null;
            long oldest = long.MaxValue;

            foreach (var e in _entries.Values)
            {
                if (e.Low == null || string.Equals(e.Id, protectedId, StringComparison.Ordinal))
                    continue;
                if (e.LastUsedTick < oldest)
                {
                    oldest = e.LastUsedTick;
                    victim = e;
                }
            }

            if (victim == null) break;
            victim.Low?.Dispose();
            victim.Low = null;
            victim.LowState = ImageLoadState.NotLoaded;
        }
    }

    private void PostToUi(Action action)
    {
        var disp = _dispatcher;
        if (disp == null)
        {
            action();
            return;
        }

        disp.TryEnqueue(() => action());
    }

    private static async Task<byte[]?> ReadFullBytesAsync(ImageRecord record, CancellationToken ct)
    {
        if (record.FullBytes is { Length: > 0 })
            return record.FullBytes;

        if (!string.IsNullOrEmpty(record.LocalFilePath) && File.Exists(record.LocalFilePath))
            return await File.ReadAllBytesAsync(record.LocalFilePath, ct).ConfigureAwait(false);

        return record.LowResBytes;
    }

    private static async Task<CanvasBitmap> DecodeBytesAsync(CanvasDevice device, byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        return await CanvasBitmap.LoadAsync(device, stream);
    }

    private static async Task<byte[]> ReadStreamAllBytesAsync(IRandomAccessStream stream)
    {
        stream.Seek(0);
        ulong size = stream.Size;
        if (size == 0) return Array.Empty<byte>();
        byte[] buffer = new byte[size];
        await stream.ReadAsync(buffer.AsBuffer(), (uint)size, InputStreamOptions.None);
        return buffer;
    }

    /// <summary>
    /// Releases decoded GPU bitmaps for all images not belonging to <paramref name="keepPageId"/>
    /// (or all bitmaps when <paramref name="keepPageId"/> is <c>null</c>). Keeps <see cref="ImageRecord"/> metadata intact.
    /// </summary>
    public void ReleaseBitmaps(string? keepPageId = null)
    {
        Interlocked.Increment(ref _deviceGeneration);

        foreach (var e in _entries.Values)
        {
            if (keepPageId != null && e.Record != null && string.Equals(e.Record.PageId, keepPageId, StringComparison.Ordinal))
                continue;
            e.DisposeBitmaps();
        }
    }

    /// <summary>
    /// Disposes all GPU bitmaps on DirectX device loss / DPI change while preserving <see cref="ImageRecord"/> metadata
    /// so images transparently re-decode on the new device.
    /// </summary>
    public void OnDeviceChanged()
    {
        Interlocked.Increment(ref _deviceGeneration);
        foreach (var e in _entries.Values)
        {
            e.DisposeBitmaps();
        }
        _activeDevice = null;
    }

    public void Clear()
    {
        Interlocked.Increment(ref _deviceGeneration);
        foreach (var e in _entries.Values)
        {
            e.DisposeBitmaps();
        }
        _entries.Clear();
        _activeDevice = null;
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Clear();
        _dispatcher = null;
        _recordLoader = null;
        _decodeSemaphore.Dispose();
    }
}
