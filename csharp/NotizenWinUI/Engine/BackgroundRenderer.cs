using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using NotizenWinUI.Models;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Engine;

public sealed class BackgroundRenderer : IDisposable
{
    private const int MaxCachedPatterns = 32;
    private const float SheetShadowMarginDip = 20f;

    private readonly record struct PatternKey(
        BgPattern Pattern,
        int CellPx,
        int DotRadiusTwentieth,
        bool DarkMode,
        int DpiInt);

    private sealed class PatternEntry : IDisposable
    {
        public PatternEntry(CanvasRenderTarget renderTarget, CanvasImageBrush brush, float cellDip)
        {
            RenderTarget = renderTarget;
            Brush = brush;
            CellDip = cellDip;
        }

        public CanvasRenderTarget RenderTarget { get; }
        public CanvasImageBrush Brush { get; }
        public float CellDip { get; }
        public long LastUsedTick { get; set; }

        public void Dispose()
        {
            Brush.Dispose();
            RenderTarget.Dispose();
        }
    }

    private readonly Dictionary<PatternKey, PatternEntry> _patternCache = new();
    private CanvasDevice? _cachedDevice;
    private long _tick;
    private bool _disposed;

    public void DrawBackground(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        PaperConfig paper,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip)
    {
        if (_disposed || targetWidthDip <= 0f || targetHeightDip <= 0f)
            return;

        var prevTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;

            var targetRect = new Rect(0, 0, targetWidthDip, targetHeightDip);

            if (paper.Format == PaperFormat.Infinite)
            {
                ds.FillRectangle(targetRect, AppPalette.PaperColor(darkMode));
                if (paper.Pattern != BgPattern.Blank)
                {
                    DrawPattern(ds, creator, paper.Pattern, darkMode, zoom, offsetX, offsetY, targetRect);
                }
                return;
            }

            // A4 sheet mode: desk background + shadowed paper sheets
            ds.FillRectangle(targetRect, AppPalette.DeskColor(darkMode));

            if (paper.SheetCount <= 0 || zoom <= 0.0001f || !float.IsFinite(zoom))
                return;

            float sheetW = PaperConfig.A4Width * zoom;
            float stepY = (PaperConfig.A4Height + PaperConfig.SheetGap) * zoom;

            if (offsetX > targetWidthDip + SheetShadowMarginDip ||
                offsetX + sheetW < -SheetShadowMarginDip ||
                stepY <= 0.0001f)
            {
                return;
            }

            int k0 = Math.Clamp((int)MathF.Floor((-offsetY - SheetShadowMarginDip) / stepY), 0, paper.SheetCount - 1);
            int k1 = Math.Clamp((int)MathF.Floor((targetHeightDip - offsetY + SheetShadowMarginDip) / stepY), 0, paper.SheetCount - 1);

            Color paperColor = AppPalette.PaperColor(darkMode);
            Color borderColor = AppPalette.SheetBorderColor(darkMode);
            Color shadowOuter = Color.FromArgb(darkMode ? (byte)28 : (byte)10, 0, 0, 0);
            Color shadowMid = Color.FromArgb(darkMode ? (byte)48 : (byte)16, 0, 0, 0);
            Color shadowInner = Color.FromArgb(darkMode ? (byte)70 : (byte)24, 0, 0, 0);

            for (int k = k0; k <= k1; k++)
            {
                WorldRect sr = paper.SheetRect(k);
                float sx = sr.Left * zoom + offsetX;
                float sy = sr.Top * zoom + offsetY;
                float sw = sr.Width * zoom;
                float sh = sr.Height * zoom;

                if (sy > targetHeightDip + SheetShadowMarginDip || sy + sh < -SheetShadowMarginDip)
                    continue;
                if (sw <= 0f || sh <= 0f)
                    continue;

                // Subtle layered drop shadow
                ds.FillRoundedRectangle(sx - 3f, sy + 1f, sw + 6f, sh + 7f, 4f, 4f, shadowOuter);
                ds.FillRoundedRectangle(sx - 1.5f, sy + 1.5f, sw + 3f, sh + 4.5f, 2.5f, 2.5f, shadowMid);
                ds.FillRectangle(sx - 0.5f, sy + 1.5f, sw + 1f, sh + 2.5f, shadowInner);

                var sheetScreenRect = new Rect(sx, sy, sw, sh);
                ds.FillRectangle(sheetScreenRect, paperColor);

                if (paper.Pattern != BgPattern.Blank)
                {
                    float clipL = MathF.Max(0f, sx);
                    float clipT = MathF.Max(0f, sy);
                    float clipR = MathF.Min(targetWidthDip, sx + sw);
                    float clipB = MathF.Min(targetHeightDip, sy + sh);

                    if (clipR > clipL && clipB > clipT)
                    {
                        var clipRect = new Rect(clipL, clipT, clipR - clipL, clipB - clipT);
                        using (ds.CreateLayer(1f, clipRect))
                        {
                            DrawPattern(ds, creator, paper.Pattern, darkMode, zoom, sx, sy, clipRect);
                        }
                    }
                }

                // Crisp 1 DIP border
                if (sw > 1f && sh > 1f)
                {
                    ds.DrawRectangle(sx + 0.5f, sy + 0.5f, sw - 1f, sh - 1f, borderColor, 1f);
                }
                else
                {
                    ds.DrawRectangle(sheetScreenRect, borderColor, 1f);
                }
            }
        }
        finally
        {
            ds.Transform = prevTransform;
        }
    }

    private void DrawPattern(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        BgPattern pattern,
        bool darkMode,
        float zoom,
        float originX,
        float originY,
        Rect fillRect)
    {
        if (pattern == BgPattern.Blank || zoom <= 0.0001f || !float.IsFinite(zoom))
            return;

        float baseSpacing = pattern == BgPattern.Lines ? PaperConfig.LineSpacing : PaperConfig.GridSpacing;
        float spacingDip = baseSpacing * zoom;
        if (spacingDip <= 0.0001f || !float.IsFinite(spacingDip))
            return;

        while (spacingDip < 14f)
            spacingDip *= 2f;

        float dpi = ds.Dpi > 0f ? ds.Dpi : 96f;
        float dpiScale = dpi / 96f;
        int cellPx = Math.Max(4, (int)MathF.Round(spacingDip * dpiScale));
        float dotRadiusDip = pattern == BgPattern.Dots
            ? Math.Clamp(1.25f * MathF.Sqrt(zoom), 0.8f, 2.2f)
            : 0f;
        int dotKey = pattern == BgPattern.Dots ? (int)MathF.Round(dotRadiusDip * 20f) : 0;

        CanvasDevice device = creator.Device;
        if (_cachedDevice != null && !ReferenceEquals(_cachedDevice, device))
        {
            InvalidatePatterns();
        }
        _cachedDevice = device;

        var key = new PatternKey(pattern, cellPx, dotKey, darkMode, (int)MathF.Round(dpi));
        if (!_patternCache.TryGetValue(key, out PatternEntry? entry))
        {
            entry = CreatePatternEntry(device, pattern, cellPx, dotKey, darkMode, dpi);
            if (_patternCache.Count >= MaxCachedPatterns)
            {
                EvictOldestPattern();
            }
            _patternCache[key] = entry;
        }

        entry.LastUsedTick = ++_tick;

        float scale = spacingDip / entry.CellDip;
        float ox = ((originX % spacingDip) + spacingDip) % spacingDip;
        float oy = ((originY % spacingDip) + spacingDip) % spacingDip;

        entry.Brush.Transform =
            Matrix3x2.CreateScale(scale) *
            Matrix3x2.CreateTranslation(ox - spacingDip * 0.5f, oy - spacingDip * 0.5f);

        ds.FillRectangle(fillRect, entry.Brush);
    }

    private static PatternEntry CreatePatternEntry(
        CanvasDevice device,
        BgPattern pattern,
        int cellPx,
        int dotKey,
        bool darkMode,
        float dpi)
    {
        float dpiScale = dpi / 96f;
        float cellDip = cellPx / dpiScale;
        var rt = new CanvasRenderTarget(device, cellDip, cellDip, dpi);

        try
        {
            using (var pds = rt.CreateDrawingSession())
            {
                pds.Clear(Color.FromArgb(0, 0, 0, 0));
                pds.Antialiasing = CanvasAntialiasing.Antialiased;

                Color patColor = AppPalette.PatternColor(darkMode);
                float half = cellDip * 0.5f;

                if (pattern == BgPattern.Dots)
                {
                    float radius = dotKey / 20f;
                    pds.FillCircle(half, half, radius, patColor);
                }
                else
                {
                    float lineW = MathF.Max(1f / dpiScale, 0.8f);
                    Color lineColor = Color.FromArgb(
                        (byte)Math.Clamp((int)MathF.Round(patColor.A * 0.75f), 0, 255),
                        patColor.R,
                        patColor.G,
                        patColor.B);

                    pds.FillRectangle(0f, half - lineW * 0.5f, cellDip, lineW, lineColor);
                    if (pattern == BgPattern.Grid)
                    {
                        pds.FillRectangle(half - lineW * 0.5f, 0f, lineW, cellDip, lineColor);
                    }
                }
            }

            var brush = new CanvasImageBrush(device, rt)
            {
                ExtendX = CanvasEdgeBehavior.Wrap,
                ExtendY = CanvasEdgeBehavior.Wrap,
                SourceRectangle = new Rect(0, 0, cellDip, cellDip),
                Interpolation = CanvasImageInterpolation.Linear
            };

            return new PatternEntry(rt, brush, cellDip);
        }
        catch
        {
            rt.Dispose();
            throw;
        }
    }

    private void EvictOldestPattern()
    {
        if (_patternCache.Count == 0)
            return;

        PatternKey oldestKey = default;
        long oldestTick = long.MaxValue;
        bool found = false;

        foreach (var kvp in _patternCache)
        {
            if (kvp.Value.LastUsedTick < oldestTick)
            {
                oldestTick = kvp.Value.LastUsedTick;
                oldestKey = kvp.Key;
                found = true;
            }
        }

        if (found && _patternCache.Remove(oldestKey, out PatternEntry? entry))
        {
            entry.Dispose();
        }
    }

    public void InvalidatePatterns()
    {
        foreach (var entry in _patternCache.Values)
        {
            entry.Dispose();
        }
        _patternCache.Clear();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        InvalidatePatterns();
        _cachedDevice = null;
    }
}
