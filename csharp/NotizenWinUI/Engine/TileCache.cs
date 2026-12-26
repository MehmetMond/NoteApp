using Microsoft.Graphics.Canvas;
using NotizenWinUI.Models;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Engine;

public sealed class TileCache : IDisposable
{
    public const int TileSizePx = 512;
    public const int MaxTiles = 120;

    private const int MaxPoolSize = 40;
    private const int MaxVisibleTileSlots = 400;

    private static readonly float[] Levels =
        [0.25f, 0.35f, 0.5f, 0.71f, 1.0f, 1.41f, 2.0f, 2.83f, 4.0f, 5.66f, 8.0f];

    private readonly record struct TileKey(float Level, int I, int J);
    private readonly record struct MissingTile(int I, int J, bool IsStale, float DistSq);

    private sealed class TileEntry
    {
        public TileEntry(CanvasRenderTarget target, float level, WorldRect worldBounds, long lastUsedTick)
        {
            Target = target;
            Level = level;
            WorldBounds = worldBounds;
            LastUsedTick = lastUsedTick;
        }

        public CanvasRenderTarget Target { get; }
        public float Level { get; }
        public WorldRect WorldBounds { get; }
        public long LastUsedTick { get; set; }
    }

    private readonly Dictionary<TileKey, TileEntry> _tiles = new();
    private readonly Dictionary<TileKey, TileEntry> _stale = new();
    private readonly Stack<CanvasRenderTarget> _pool = new();

    private readonly List<MissingTile> _missingBuffer = new();
    private readonly List<TileKey> _keyBuffer = new();
    private readonly List<StrokeItem> _highlighterBuffer = new();

    private CanvasRenderTarget? _tileScratch;
    private CanvasRenderTarget? _directScratch;
    private CanvasDevice? _device;
    private float _dpi;
    private long _tick;
    private float _lastDirectZoom;

    private bool _hasRenderedOnce;
    private bool _lastDarkMode;
    private PaperFormat _lastPaperFormat;
    private BgPattern _lastPaperPattern;
    private int _lastSheetCount;
    private bool _disposed;

    public int ActiveTileCount => _tiles.Count;
    public float CurrentLevel { get; private set; } = 1.0f;
    public float? FallbackLevel { get; private set; }

    public static float QuantizeLevel(float zoom)
    {
        if (zoom <= Levels[0] || !float.IsFinite(zoom))
            return Levels[0];
        if (zoom >= Levels[^1])
            return Levels[^1];

        for (int i = 0; i < Levels.Length - 1; i++)
        {
            float lo = Levels[i];
            float hi = Levels[i + 1];
            if (zoom <= hi)
            {
                // Slightly bias geometric midpoint toward higher level so text & ink stay crisp
                float threshold = MathF.Sqrt(lo * hi) * 0.95f;
                return zoom >= threshold ? hi : lo;
            }
        }

        return Levels[^1];
    }

    public void EnsureLevel(float zoom, WorldRect visibleWorld)
    {
        float nextL = QuantizeLevel(zoom);
        if (MathF.Abs(nextL - CurrentLevel) < 1e-4f)
            return;

        if (!FallbackLevel.HasValue ||
            LevelCoverage(CurrentLevel, visibleWorld) >= LevelCoverage(FallbackLevel.Value, visibleWorld) - 1f)
        {
            FallbackLevel = CurrentLevel;
        }

        CurrentLevel = nextL;

        if (FallbackLevel.HasValue && MathF.Abs(FallbackLevel.Value - CurrentLevel) < 1e-4f)
        {
            FallbackLevel = null;
        }
    }

    public void InvalidateAll()
    {
        foreach (TileEntry tile in _tiles.Values)
        {
            ReturnToPool(tile);
        }
        _tiles.Clear();

        foreach (TileEntry tile in _stale.Values)
        {
            ReturnToPool(tile);
        }
        _stale.Clear();

        FallbackLevel = null;
    }

    public void InvalidateBox(WorldRect worldBox)
    {
        if (worldBox.IsEmpty)
            return;

        _keyBuffer.Clear();
        foreach (var kvp in _tiles)
        {
            if (kvp.Value.WorldBounds.Intersects(worldBox))
            {
                _keyBuffer.Add(kvp.Key);
            }
        }

        for (int idx = 0; idx < _keyBuffer.Count; idx++)
        {
            TileKey key = _keyBuffer[idx];
            if (!_tiles.Remove(key, out TileEntry? tile))
                continue;

            if (MathF.Abs(tile.Level - CurrentLevel) < 1e-4f)
            {
                if (_stale.TryGetValue(key, out TileEntry? prevStale))
                {
                    ReturnToPool(prevStale);
                }
                _stale[key] = tile;
            }
            else
            {
                ReturnToPool(tile);
            }
        }
    }

    public void OnDeviceChanged()
    {
        foreach (TileEntry tile in _tiles.Values)
        {
            tile.Target.Dispose();
        }
        _tiles.Clear();

        foreach (TileEntry tile in _stale.Values)
        {
            tile.Target.Dispose();
        }
        _stale.Clear();

        while (_pool.Count > 0)
        {
            _pool.Pop().Dispose();
        }

        _tileScratch?.Dispose();
        _tileScratch = null;

        _directScratch?.Dispose();
        _directScratch = null;

        FallbackLevel = null;
        _device = null;
        _dpi = 0f;
    }

    public void DrawScene(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        PdfPageManager pdf,
        float viewportWidthDip,
        float viewportHeightDip,
        float dpi,
        int maxNewTilesPerFrame,
        out bool hasPendingTiles)
    {
        hasPendingTiles = false;
        if (_disposed || viewportWidthDip <= 0f || viewportHeightDip <= 0f)
            return;
        if (dpi <= 0f)
            dpi = 96f;

        EnsureDeviceAndDpi(creator.Device, dpi);

        // Automatically invalidate cached tiles if theme or paper settings changed
        if (_hasRenderedOnce &&
            (_lastDarkMode != doc.DarkMode ||
             _lastPaperFormat != doc.Paper.Format ||
             _lastPaperPattern != doc.Paper.Pattern ||
             _lastSheetCount != doc.Paper.SheetCount))
        {
            InvalidateAll();
        }
        _hasRenderedOnce = true;
        _lastDarkMode = doc.DarkMode;
        _lastPaperFormat = doc.Paper.Format;
        _lastPaperPattern = doc.Paper.Pattern;
        _lastSheetCount = doc.Paper.SheetCount;

        WorldRect visibleWorld = doc.View.ScreenRectToWorld(viewportWidthDip, viewportHeightDip);
        EnsureLevel(doc.View.Zoom, visibleWorld);

        float level = CurrentLevel;
        float dpiScale = dpi / 96f;
        float tileDipSize = TileSizePx * 96f / dpi;
        float tileWorldSize = tileDipSize / level;

        int i0 = (int)MathF.Floor(visibleWorld.Left / tileWorldSize);
        int i1 = (int)MathF.Floor(visibleWorld.Right / tileWorldSize);
        int j0 = (int)MathF.Floor(visibleWorld.Top / tileWorldSize);
        int j1 = (int)MathF.Floor(visibleWorld.Bottom / tileWorldSize);

        long slotCount = (long)(i1 - i0 + 1) * (j1 - j0 + 1);
        if (slotCount <= 0 || slotCount > MaxVisibleTileSlots)
        {
            DrawDirectVector(ds, creator, doc, bg, pdf, viewportWidthDip, viewportHeightDip, dpi);
            return;
        }

        // Collect missing current-level tiles prioritized by stale first, then closest to viewport center
        float ci = (visibleWorld.Left + visibleWorld.Right) * 0.5f / tileWorldSize - 0.5f;
        float cj = (visibleWorld.Top + visibleWorld.Bottom) * 0.5f / tileWorldSize - 0.5f;

        _missingBuffer.Clear();
        for (int j = j0; j <= j1; j++)
        {
            for (int i = i0; i <= i1; i++)
            {
                var key = new TileKey(level, i, j);
                if (!_tiles.ContainsKey(key))
                {
                    float dx = i - ci;
                    float dy = j - cj;
                    bool isStale = _stale.ContainsKey(key);
                    _missingBuffer.Add(new MissingTile(i, j, isStale, dx * dx + dy * dy));
                }
            }
        }

        int budget = Math.Max(0, maxNewTilesPerFrame);
        int renderedCount = 0;

        if (_missingBuffer.Count > 0)
        {
            _missingBuffer.Sort(CompareMissingTiles);

            int toRender = Math.Min(budget, _missingBuffer.Count);
            for (int n = 0; n < toRender; n++)
            {
                MissingTile m = _missingBuffer[n];
                RenderTile(creator, doc, bg, pdf, level, m.I, m.J, tileDipSize, dpi);
                renderedCount++;
            }
        }

        int remainingMissing = _missingBuffer.Count - renderedCount;
        hasPendingTiles = remainingMissing > 0;

        // Prune off-screen or wrong-level stale placeholders
        if (_stale.Count > 0)
        {
            _keyBuffer.Clear();
            foreach (var kvp in _stale)
            {
                TileKey k = kvp.Key;
                if (MathF.Abs(k.Level - level) > 1e-4f ||
                    k.I < i0 || k.I > i1 || k.J < j0 || k.J > j1)
                {
                    _keyBuffer.Add(k);
                }
            }

            for (int p = 0; p < _keyBuffer.Count; p++)
            {
                if (_stale.Remove(_keyBuffer[p], out TileEntry? oldStale))
                {
                    ReturnToPool(oldStale);
                }
            }
        }

        // Check if any visible tile has neither a fresh tile nor a stale placeholder
        bool hasUncoveredGap = false;
        if (hasPendingTiles)
        {
            for (int n = renderedCount; n < _missingBuffer.Count; n++)
            {
                MissingTile m = _missingBuffer[n];
                if (!_stale.ContainsKey(new TileKey(level, m.I, m.J)))
                {
                    hasUncoveredGap = true;
                    break;
                }
            }
        }

        var prevTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;

            if (hasUncoveredGap)
            {
                bg.DrawBackground(
                    ds,
                    creator,
                    doc.Paper,
                    doc.DarkMode,
                    doc.View.Zoom,
                    doc.View.Tx,
                    doc.View.Ty,
                    viewportWidthDip,
                    viewportHeightDip);

                if (FallbackLevel.HasValue && MathF.Abs(FallbackLevel.Value - level) > 1e-4f)
                {
                    DrawFallbackLevel(ds, FallbackLevel.Value, visibleWorld, doc.View, tileDipSize, dpiScale);
                }
            }

            // Draw current-level tiles (fresh or stale placeholder)
            for (int j = j0; j <= j1; j++)
            {
                for (int i = i0; i <= i1; i++)
                {
                    var key = new TileKey(level, i, j);
                    if (_tiles.TryGetValue(key, out TileEntry? tile))
                    {
                        tile.LastUsedTick = ++_tick;
                        DrawTileToScreen(ds, tile.Target, i, j, tileDipSize, level, doc.View, dpiScale);
                    }
                    else if (_stale.TryGetValue(key, out TileEntry? staleTile))
                    {
                        DrawTileToScreen(ds, staleTile.Target, i, j, tileDipSize, level, doc.View, dpiScale);
                    }
                }
            }

            if (!hasPendingTiles && FallbackLevel.HasValue)
            {
                FallbackLevel = null;
            }
        }
        finally
        {
            ds.Transform = prevTransform;
        }

        EvictIfNeeded();
    }

    public void DrawDirectVector(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        PdfPageManager pdf,
        float viewportWidthDip,
        float viewportHeightDip,
        float dpi)
    {
        if (_disposed || viewportWidthDip <= 0f || viewportHeightDip <= 0f)
            return;
        if (dpi <= 0f)
            dpi = 96f;

        EnsureDeviceAndDpi(creator.Device, dpi);

        bool isZooming = _lastDirectZoom > 0f && MathF.Abs(doc.View.Zoom - _lastDirectZoom) > 0.0001f;
        _lastDirectZoom = doc.View.Zoom;

        WorldRect visibleWorld = doc.View.ScreenRectToWorld(viewportWidthDip, viewportHeightDip);
        Matrix3x2 worldToScreen = doc.View.GetWorldToScreenMatrix();

        var prevTransform = ds.Transform;
        try
        {
            DrawContent(
                ds,
                creator,
                doc,
                bg,
                pdf,
                visibleWorld,
                worldToScreen,
                doc.View.Zoom,
                doc.View.Tx,
                doc.View.Ty,
                viewportWidthDip,
                viewportHeightDip,
                dpi,
                isTile: false,
                isZooming: isZooming);
        }
        finally
        {
            ds.Transform = prevTransform;
        }
    }

    private void RenderTile(
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        PdfPageManager pdf,
        float level,
        int tileI,
        int tileJ,
        float tileDipSize,
        float dpi)
    {
        float tileWorldSize = tileDipSize / level;
        var tileWb = new WorldRect(
            tileI * tileWorldSize,
            tileJ * tileWorldSize,
            (tileI + 1) * tileWorldSize,
            (tileJ + 1) * tileWorldSize);

        float offsetX = -tileI * tileDipSize;
        float offsetY = -tileJ * tileDipSize;
        Matrix3x2 worldToTile =
            Matrix3x2.CreateScale(level) *
            Matrix3x2.CreateTranslation(offsetX, offsetY);

        CanvasRenderTarget target = AcquireRenderTarget(creator, tileDipSize, dpi);

        using (var tds = target.CreateDrawingSession())
        {
            DrawContent(
                tds,
                creator,
                doc,
                bg,
                pdf,
                tileWb,
                worldToTile,
                level,
                offsetX,
                offsetY,
                tileDipSize,
                tileDipSize,
                dpi,
                isTile: true,
                isZooming: false);
        }

        var key = new TileKey(level, tileI, tileJ);
        if (_stale.Remove(key, out TileEntry? oldStale))
        {
            ReturnToPool(oldStale);
        }

        if (_tiles.TryGetValue(key, out TileEntry? existing))
        {
            ReturnToPool(existing);
        }

        _tiles[key] = new TileEntry(target, level, tileWb, ++_tick);
    }

    private void DrawContent(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        DocumentState doc,
        BackgroundRenderer bg,
        PdfPageManager pdf,
        WorldRect renderBounds,
        Matrix3x2 worldToTarget,
        float renderZoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip,
        float dpi,
        bool isTile,
        bool isZooming)
    {
        // 1. Paper / Background
        bg.DrawBackground(
            ds,
            creator,
            doc.Paper,
            doc.DarkMode,
            renderZoom,
            offsetX,
            offsetY,
            targetWidthDip,
            targetHeightDip);

        // 2. Intersecting PDF pages
        if (doc.PdfPages.Count > 0)
        {
            float dpiScale = dpi / 96f;
            ds.Transform = worldToTarget;
            var pdfInterp = (!isTile && isZooming)
                ? CanvasImageInterpolation.Linear
                : CanvasImageInterpolation.HighQualityCubic;

            for (int i = 0; i < doc.PdfPages.Count; i++)
            {
                PdfPageItem page = doc.PdfPages[i];
                if (!page.Bounds.Intersects(renderBounds))
                    continue;

                Rect pageRect = page.Bounds.ToRect();
                float desiredPxWidth = page.Bounds.Width * renderZoom * dpiScale;
                CanvasBitmap? bmp = pdf.GetBitmapForPage(page.PageIndex, desiredPxWidth, creator);
                if (bmp != null)
                {
                    ds.DrawImage(bmp, pageRect, bmp.Bounds, 1.0f, pdfInterp);
                }
                else
                {
                    ds.FillRectangle(pageRect, Color.FromArgb(255, 255, 255, 255));
                    ds.DrawRectangle(
                        pageRect,
                        AppPalette.SheetBorderColor(doc.DarkMode),
                        1f / MathF.Max(renderZoom, 0.01f));
                }
            }
        }

        // 3. Highlighters: group consecutive strokes of matching rounded opacity into a scratch target
        _highlighterBuffer.Clear();
        for (int i = 0; i < doc.Strokes.Count; i++)
        {
            StrokeItem stroke = doc.Strokes[i];
            if (!stroke.IsHighlighter)
                continue;
            if (stroke.Bounds.Intersects(renderBounds))
            {
                _highlighterBuffer.Add(stroke);
            }
        }

        if (_highlighterBuffer.Count > 0)
        {
            CanvasRenderTarget scratch = isTile
                ? EnsureTileScratch(creator, targetWidthDip, dpi)
                : EnsureDirectScratch(creator, targetWidthDip, targetHeightDip, dpi);

            var compRect = new Rect(0, 0, targetWidthDip, targetHeightDip);
            int idx = 0;

            while (idx < _highlighterBuffer.Count)
            {
                float groupAlpha = Math.Clamp(
                    AppPalette.HighlighterEffectiveAlpha(doc.DarkMode, _highlighterBuffer[idx].Opacity),
                    0f,
                    1f);
                int groupKey = (int)MathF.Round(groupAlpha * 100f);

                int end = idx + 1;
                while (end < _highlighterBuffer.Count)
                {
                    float nextAlpha = Math.Clamp(
                        AppPalette.HighlighterEffectiveAlpha(doc.DarkMode, _highlighterBuffer[end].Opacity),
                        0f,
                        1f);
                    if ((int)MathF.Round(nextAlpha * 100f) != groupKey)
                        break;
                    end++;
                }

                using (var sds = scratch.CreateDrawingSession())
                {
                    sds.Clear(Color.FromArgb(0, 0, 0, 0));
                    sds.Transform = worldToTarget;
                    sds.Antialiasing = CanvasAntialiasing.Antialiased;

                    for (int k = idx; k < end; k++)
                    {
                        StrokeItem hl = _highlighterBuffer[k];
                        GeometryBuilder.EnsureGeometry(creator, hl);
                        GeometryBuilder.DrawStroke(sds, creator, hl, doc.DarkMode, alphaOverride: 1.0f);
                    }
                }

                ds.Transform = Matrix3x2.Identity;
                ds.DrawImage(scratch, compRect, compRect, groupAlpha);

                idx = end;
                if (idx < _highlighterBuffer.Count)
                {
                    // Submit draw using scratch before clearing & reusing it for the next opacity group
                    ds.Flush();
                }
            }
        }

        // 4. Regular pen & shape strokes
        ds.Transform = worldToTarget;
        ds.Antialiasing = CanvasAntialiasing.Antialiased;

        for (int i = 0; i < doc.Strokes.Count; i++)
        {
            StrokeItem stroke = doc.Strokes[i];
            if (stroke.IsHighlighter)
                continue;
            if (!stroke.Bounds.Intersects(renderBounds))
                continue;

            GeometryBuilder.EnsureGeometry(creator, stroke);
            GeometryBuilder.DrawStroke(ds, creator, stroke, doc.DarkMode);
        }
    }

    private void DrawFallbackLevel(
        CanvasDrawingSession ds,
        float fallbackLevel,
        WorldRect visibleWorld,
        ViewState view,
        float tileDipSize,
        float dpiScale)
    {
        float fbWorldSize = tileDipSize / fallbackLevel;
        int fi0 = (int)MathF.Floor(visibleWorld.Left / fbWorldSize);
        int fi1 = (int)MathF.Floor(visibleWorld.Right / fbWorldSize);
        int fj0 = (int)MathF.Floor(visibleWorld.Top / fbWorldSize);
        int fj1 = (int)MathF.Floor(visibleWorld.Bottom / fbWorldSize);

        long count = (long)(fi1 - fi0 + 1) * (fj1 - fj0 + 1);
        if (count <= 0 || count > MaxVisibleTileSlots)
            return;

        for (int j = fj0; j <= fj1; j++)
        {
            for (int i = fi0; i <= fi1; i++)
            {
                var key = new TileKey(fallbackLevel, i, j);
                if (_tiles.TryGetValue(key, out TileEntry? tile))
                {
                    tile.LastUsedTick = ++_tick;
                    DrawTileToScreen(ds, tile.Target, i, j, tileDipSize, fallbackLevel, view, dpiScale);
                }
                else if (_stale.TryGetValue(key, out TileEntry? staleTile))
                {
                    DrawTileToScreen(ds, staleTile.Target, i, j, tileDipSize, fallbackLevel, view, dpiScale);
                }
            }
        }
    }

    private static void DrawTileToScreen(
        CanvasDrawingSession ds,
        CanvasRenderTarget tileTarget,
        int tileI,
        int tileJ,
        float tileDipSize,
        float level,
        ViewState view,
        float dpiScale)
    {
        float k = view.Zoom / level;
        float pxX0 = MathF.Floor((tileI * tileDipSize * k + view.Tx) * dpiScale);
        float pxX1 = MathF.Floor(((tileI + 1) * tileDipSize * k + view.Tx) * dpiScale);
        float pxY0 = MathF.Floor((tileJ * tileDipSize * k + view.Ty) * dpiScale);
        float pxY1 = MathF.Floor(((tileJ + 1) * tileDipSize * k + view.Ty) * dpiScale);

        float wDip = (pxX1 - pxX0) / dpiScale;
        float hDip = (pxY1 - pxY0) / dpiScale;
        if (wDip <= 0f || hDip <= 0f)
            return;

        var destRect = new Rect(pxX0 / dpiScale, pxY0 / dpiScale, wDip, hDip);
        var srcRect = new Rect(0, 0, tileDipSize, tileDipSize);
        ds.DrawImage(tileTarget, destRect, srcRect, 1.0f, CanvasImageInterpolation.Linear);
    }

    private float LevelCoverage(float level, WorldRect visibleWorld)
    {
        if (visibleWorld.IsEmpty)
            return 0f;

        float area = 0f;
        foreach (TileEntry tile in _tiles.Values)
        {
            if (MathF.Abs(tile.Level - level) < 1e-4f)
            {
                area += IntersectionArea(visibleWorld, tile.WorldBounds);
            }
        }

        foreach (TileEntry tile in _stale.Values)
        {
            if (MathF.Abs(tile.Level - level) < 1e-4f)
            {
                area += IntersectionArea(visibleWorld, tile.WorldBounds);
            }
        }

        return area;
    }

    private static float IntersectionArea(WorldRect a, WorldRect b)
    {
        float w = MathF.Min(a.Right, b.Right) - MathF.Max(a.Left, b.Left);
        if (w <= 0f) return 0f;
        float h = MathF.Min(a.Bottom, b.Bottom) - MathF.Max(a.Top, b.Top);
        return h > 0f ? w * h : 0f;
    }

    private static int CompareMissingTiles(MissingTile a, MissingTile b)
    {
        if (a.IsStale != b.IsStale)
            return a.IsStale ? -1 : 1;
        return a.DistSq.CompareTo(b.DistSq);
    }

    private void EnsureDeviceAndDpi(CanvasDevice device, float dpi)
    {
        if ((_device != null && !ReferenceEquals(_device, device)) ||
            (_dpi > 0f && MathF.Abs(_dpi - dpi) > 0.1f))
        {
            OnDeviceChanged();
        }
        _device = device;
        _dpi = dpi;
    }

    private CanvasRenderTarget AcquireRenderTarget(ICanvasResourceCreator creator, float tileDipSize, float dpi)
    {
        while (_pool.Count > 0)
        {
            CanvasRenderTarget rt = _pool.Pop();
            if (ReferenceEquals(rt.Device, creator.Device) &&
                MathF.Abs(rt.Dpi - dpi) < 0.1f &&
                rt.SizeInPixels.Width == (uint)TileSizePx &&
                rt.SizeInPixels.Height == (uint)TileSizePx)
            {
                return rt;
            }
            rt.Dispose();
        }

        return new CanvasRenderTarget(creator, tileDipSize, tileDipSize, dpi);
    }

    private CanvasRenderTarget EnsureTileScratch(ICanvasResourceCreator creator, float tileDipSize, float dpi)
    {
        if (_tileScratch != null &&
            ReferenceEquals(_tileScratch.Device, creator.Device) &&
            MathF.Abs(_tileScratch.Dpi - dpi) < 0.1f &&
            _tileScratch.SizeInPixels.Width == (uint)TileSizePx &&
            _tileScratch.SizeInPixels.Height == (uint)TileSizePx)
        {
            return _tileScratch;
        }

        _tileScratch?.Dispose();
        _tileScratch = new CanvasRenderTarget(creator, tileDipSize, tileDipSize, dpi);
        return _tileScratch;
    }

    private CanvasRenderTarget EnsureDirectScratch(
        ICanvasResourceCreator creator,
        float widthDip,
        float heightDip,
        float dpi)
    {
        float dpiScale = dpi / 96f;
        uint reqW = (uint)Math.Max(1, (int)MathF.Ceiling(widthDip * dpiScale));
        uint reqH = (uint)Math.Max(1, (int)MathF.Ceiling(heightDip * dpiScale));

        if (_directScratch != null &&
            ReferenceEquals(_directScratch.Device, creator.Device) &&
            MathF.Abs(_directScratch.Dpi - dpi) < 0.1f &&
            _directScratch.SizeInPixels.Width == reqW &&
            _directScratch.SizeInPixels.Height == reqH)
        {
            return _directScratch;
        }

        _directScratch?.Dispose();
        _directScratch = new CanvasRenderTarget(creator, reqW / dpiScale, reqH / dpiScale, dpi);
        return _directScratch;
    }

    private void EvictIfNeeded()
    {
        while (_tiles.Count > MaxTiles)
        {
            TileKey oldestKey = default;
            long oldestTick = long.MaxValue;
            bool found = false;

            foreach (var kvp in _tiles)
            {
                if (kvp.Value.LastUsedTick < oldestTick)
                {
                    oldestTick = kvp.Value.LastUsedTick;
                    oldestKey = kvp.Key;
                    found = true;
                }
            }

            if (!found)
                break;

            if (_tiles.Remove(oldestKey, out TileEntry? evicted))
            {
                ReturnToPool(evicted);
            }
        }
    }

    private void ReturnToPool(TileEntry tile)
    {
        if (_pool.Count < MaxPoolSize)
        {
            _pool.Push(tile.Target);
        }
        else
        {
            tile.Target.Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        OnDeviceChanged();
    }
}
