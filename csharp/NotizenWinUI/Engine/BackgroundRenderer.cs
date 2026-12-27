using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Text;
using NotizenWinUI.Models;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Text;

namespace NotizenWinUI.Engine;

/// <summary>
/// GPU-accelerated Direct2D paper, ruling pattern, DIN A4/A3 sheet (Portrait &amp; Landscape,
/// including A3-Landscape dual A4 fields), and Cornell Notes template renderer matching
/// NoteApp v1.6.4 (<c>fillBg</c>, <c>fillPattern</c>, <c>cornellTint</c>, <c>drawCornell</c>).
/// </summary>
public sealed class BackgroundRenderer : IDisposable
{
    private const int MaxCachedPatterns = 24;
    private const int MaxCachedCornellLabelSets = 8;
    private const float SheetShadowMarginDip = 40f;
    private const float FieldPatternPadDip = 3f;
    private const float MinCornellLabelSizeDip = 4.5f;

    // 6-layer feathered Gaussian-like drop shadow matching app.js (shadowBlur=16, shadowOffsetY=3, alpha=0.55 dark / 0.16 light)
    private static readonly (float Spread, float OffsetY, float Radius, float DarkAlpha, float LightAlpha)[] SheetShadowLayers =
    [
        (13.0f, 5.5f, 13.0f, 0.045f, 0.014f),
        (9.5f,  4.5f, 10.0f, 0.065f, 0.020f),
        (6.5f,  3.5f,  7.0f, 0.095f, 0.028f),
        (4.0f,  2.8f,  4.5f, 0.130f, 0.036f),
        (2.0f,  2.2f,  2.5f, 0.165f, 0.045f),
        (0.6f,  1.4f,  1.2f, 0.190f, 0.048f)
    ];

    private sealed class CornellLabelSet : IDisposable
    {
        public required CanvasTextLayout Thema { get; init; }
        public required CanvasTextLayout Cue { get; init; }
        public required CanvasTextLayout Notes { get; init; }
        public required CanvasTextLayout Summary { get; init; }

        public void Dispose()
        {
            Thema.Dispose();
            Cue.Dispose();
            Notes.Dispose();
            Summary.Dispose();
        }
    }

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
    private readonly Dictionary<int, CornellLabelSet> _cornellLabelCache = new();
    private CanvasDevice? _cachedDevice;
    private long _tick;
    private bool _disposed;

    /// <summary>
    /// Draws the page background (Infinite paper or DIN A4/A3/Cornell sheets over desk)
    /// into <paramref name="ds"/> covering <c>(0, 0, targetWidthDip, targetHeightDip)</c>.
    /// World point <c>(wx, wy)</c> maps to target DIP <c>(wx * zoom + offsetX, wy * zoom + offsetY)</c>.
    /// </summary>
    public void DrawBackground(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        PaperConfig paper,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip,
        bool drawDeskAndShadow = true)
    {
        if (_disposed || targetWidthDip <= 0f || targetHeightDip <= 0f)
            return;

        var prevTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;
            var targetRect = new Rect(0, 0, targetWidthDip, targetHeightDip);

            if (paper.IsInfinite)
            {
                ds.FillRectangle(targetRect, AppPalette.PaperColor(darkMode));
                if (paper.Pattern != BgPattern.Blank)
                {
                    DrawPattern(ds, creator, paper.Pattern, darkMode, zoom, offsetX, offsetY, targetRect);
                }
                return;
            }

            // Fixed DIN sheet mode: desk background + shadowed paper sheets
            if (drawDeskAndShadow)
            {
                ds.FillRectangle(targetRect, AppPalette.DeskColor(darkMode));
            }
            else
            {
                ds.FillRectangle(targetRect, AppPalette.PaperColor(darkMode));
            }

            int sheetCount = paper.EffectiveSheetCount;
            if (sheetCount <= 0 || zoom <= 0.0001f || !float.IsFinite(zoom))
                return;

            float sheetW = paper.SheetWidth * zoom;
            float stepY = paper.SheetStepY * zoom;

            if (offsetX > targetWidthDip + SheetShadowMarginDip ||
                offsetX + sheetW < -SheetShadowMarginDip ||
                stepY <= 0.0001f)
            {
                return;
            }

            int k0 = Math.Clamp((int)MathF.Floor((-offsetY - SheetShadowMarginDip) / stepY), 0, sheetCount - 1);
            int k1 = Math.Clamp((int)MathF.Floor((targetHeightDip - offsetY + SheetShadowMarginDip) / stepY), 0, sheetCount - 1);

            for (int k = k0; k <= k1; k++)
            {
                DrawSheet(
                    ds,
                    creator,
                    paper,
                    k,
                    darkMode,
                    zoom,
                    offsetX,
                    offsetY,
                    targetWidthDip,
                    targetHeightDip,
                    drawShadowAndBorder: drawDeskAndShadow);
            }
        }
        finally
        {
            ds.Transform = prevTransform;
        }
    }

    /// <summary>
    /// Draws a single DIN sheet's paper, Cornell tint, ruling pattern, and Cornell divider lines/labels
    /// without desk or drop shadow — ideal for single-page PDF/PNG export and thumbnails.
    /// </summary>
    public void DrawSingleSheetBackground(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        PaperConfig paper,
        int sheetIndex,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip)
    {
        if (_disposed || targetWidthDip <= 0f || targetHeightDip <= 0f)
            return;

        if (paper.IsInfinite)
        {
            DrawBackground(ds, creator, paper, darkMode, zoom, offsetX, offsetY, targetWidthDip, targetHeightDip, drawDeskAndShadow: false);
            return;
        }

        var prevTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.Identity;
            ds.FillRectangle(new Rect(0, 0, targetWidthDip, targetHeightDip), AppPalette.PaperColor(darkMode));
            DrawSheet(
                ds,
                creator,
                paper,
                sheetIndex,
                darkMode,
                zoom,
                offsetX,
                offsetY,
                targetWidthDip,
                targetHeightDip,
                drawShadowAndBorder: false);
        }
        finally
        {
            ds.Transform = prevTransform;
        }
    }

    private void DrawSheet(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        PaperConfig paper,
        int sheetIndex,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY,
        float targetWidthDip,
        float targetHeightDip,
        bool drawShadowAndBorder)
    {
        WorldRect sr = paper.SheetRect(sheetIndex);
        if (sr.IsEmpty)
            return;

        float sx = sr.Left * zoom + offsetX;
        float sy = sr.Top * zoom + offsetY;
        float sw = sr.Width * zoom;
        float sh = sr.Height * zoom;

        if (sy > targetHeightDip + SheetShadowMarginDip || sy + sh < -SheetShadowMarginDip)
            return;
        if (sx > targetWidthDip + SheetShadowMarginDip || sx + sw < -SheetShadowMarginDip)
            return;
        if (sw <= 0f || sh <= 0f)
            return;

        if (drawShadowAndBorder)
        {
            for (int i = 0; i < SheetShadowLayers.Length; i++)
            {
                var layer = SheetShadowLayers[i];
                byte a = (byte)Math.Clamp((int)MathF.Round((darkMode ? layer.DarkAlpha : layer.LightAlpha) * 255f), 1, 255);
                float sp = layer.Spread;
                ds.FillRoundedRectangle(
                    sx - sp,
                    sy - sp * 0.45f + layer.OffsetY,
                    sw + sp * 2f,
                    sh + sp * 1.45f,
                    layer.Radius,
                    layer.Radius,
                    Color.FromArgb(a, 0, 0, 0));
            }
        }

        var sheetRect = new Rect(sx, sy, sw, sh);
        ds.FillRectangle(sheetRect, AppPalette.PaperColor(darkMode));

        CornellLayout? cornell = paper.IsCornell ? paper.CornellOf(sheetIndex) : null;

        // 1. Subtle Cornell tint underneath the ruling pattern (Cue column + Summary band)
        if (cornell.HasValue)
        {
            DrawCornellTint(ds, cornell.Value, darkMode, zoom, offsetX, offsetY);
        }

        // 2. Ruling pattern inside each field (1 field on A4/A3-P, 2 A4 halves on A3-L)
        if (paper.Pattern != BgPattern.Blank)
        {
            WorldRect[] fields = paper.FieldsOf(sheetIndex);
            for (int fIdx = 0; fIdx < fields.Length; fIdx++)
            {
                WorldRect f = fields[fIdx];
                float fieldLeft = offsetX + f.Left * zoom - FieldPatternPadDip;
                float fieldRight = offsetX + f.Right * zoom + FieldPatternPadDip;
                // On Cornell sheets, keep the top Header area unpatterned (matches app.js fillBg)
                float fieldTop = cornell.HasValue
                    ? offsetY + cornell.Value.HeaderY * zoom + FieldPatternPadDip
                    : offsetY + f.Top * zoom - FieldPatternPadDip;
                float fieldBottom = offsetY + f.Bottom * zoom + FieldPatternPadDip;

                // Intersect with both target bounds and sheet bounds — no CreateLayer allocation needed!
                float clipL = MathF.Max(MathF.Max(0f, sx), fieldLeft);
                float clipT = MathF.Max(MathF.Max(0f, sy), fieldTop);
                float clipR = MathF.Min(MathF.Min(targetWidthDip, sx + sw), fieldRight);
                float clipB = MathF.Min(MathF.Min(targetHeightDip, sy + sh), fieldBottom);

                if (clipR > clipL && clipB > clipT)
                {
                    var clipRect = new Rect(clipL, clipT, clipR - clipL, clipB - clipT);
                    DrawPattern(
                        ds,
                        creator,
                        paper.Pattern,
                        darkMode,
                        zoom,
                        offsetX + f.Left * zoom,
                        offsetY + f.Top * zoom,
                        clipRect);
                }
            }
        }

        // 3. Cornell hairlines & subtle uppercase labels over the pattern
        if (cornell.HasValue)
        {
            DrawCornellLinesAndLabels(ds, creator, cornell.Value, darkMode, zoom, offsetX, offsetY, targetHeightDip);
        }

        // 4. Refined 1 DIP rim border (whisper-soft in light mode, subtle rim in dark mode)
        if (drawShadowAndBorder)
        {
            Color borderColor = darkMode
                ? Color.FromArgb(24, 255, 255, 255)
                : Color.FromArgb(16, 0, 0, 0);
            if (sw > 1f && sh > 1f)
            {
                ds.DrawRectangle(sx + 0.5f, sy + 0.5f, sw - 1f, sh - 1f, borderColor, 1f);
            }
            else
            {
                ds.DrawRectangle(sheetRect, borderColor, 1f);
            }
        }
    }

    private static void DrawCornellTint(
        CanvasDrawingSession ds,
        CornellLayout c,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY)
    {
        Color tint = AppPalette.CornellTintColor(darkMode);
        float sheetLeft = offsetX + c.Sheet.Left * zoom;
        float sheetW = (c.Sheet.Right - c.Sheet.Left) * zoom;
        float headY = offsetY + c.HeaderY * zoom;
        float sumY = offsetY + c.SummaryY * zoom;
        float cueW = (c.CueX - c.Sheet.Left) * zoom;
        float sumH = (c.Sheet.Bottom - c.SummaryY) * zoom;

        if (cueW > 0f && sumY > headY)
        {
            ds.FillRectangle(sheetLeft, headY, cueW, sumY - headY, tint);
        }

        if (sheetW > 0f && sumH > 0f)
        {
            ds.FillRectangle(sheetLeft, sumY, sheetW, sumH, tint);
        }
    }

    private void DrawCornellLinesAndLabels(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CornellLayout c,
        bool darkMode,
        float zoom,
        float offsetX,
        float offsetY,
        float targetHeightDip)
    {
        float dpiScale = ds.Dpi > 0f ? ds.Dpi / 96f : 1f;
        float lw = MathF.Max(1f / dpiScale, 1f);
        Color lineColor = AppPalette.CornellLineColor(darkMode);

        float sheetLeft = offsetX + c.Sheet.Left * zoom;
        float sheetW = (c.Sheet.Right - c.Sheet.Left) * zoom;
        float headY = offsetY + c.HeaderY * zoom;
        float sumY = offsetY + c.SummaryY * zoom;
        float cueX = offsetX + c.CueX * zoom;

        // Edge-to-edge hairlines matching app.js drawCornell
        ds.FillRectangle(sheetLeft, headY - lw * 0.5f, sheetW, lw, lineColor);
        ds.FillRectangle(sheetLeft, sumY - lw * 0.5f, sheetW, lw, lineColor);
        ds.FillRectangle(cueX - lw * 0.5f, headY, lw, sumY - headY, lineColor);

        float fontSize = 9f * zoom;
        if (fontSize < MinCornellLabelSizeDip)
            return;

        Color labelColor = AppPalette.CornellLabelColor(darkMode);
        float pad = 7f * zoom;
        float fieldLeft = offsetX + c.Field.Left * zoom;
        float fieldTop = offsetY + c.Field.Top * zoom;
        float labelH = fontSize * 1.8f;

        CornellLabelSet labels = GetOrCreateCornellLabels(creator.Device, fontSize, 1.3f * zoom);

        float yThema = fieldTop + pad * 0.6f;
        if (yThema + labelH >= 0f && yThema <= targetHeightDip)
            ds.DrawTextLayout(labels.Thema, fieldLeft + pad, yThema, labelColor);

        float yCueNotes = headY + pad;
        if (yCueNotes + labelH >= 0f && yCueNotes <= targetHeightDip)
        {
            ds.DrawTextLayout(labels.Cue, fieldLeft + pad, yCueNotes, labelColor);
            ds.DrawTextLayout(labels.Notes, cueX + pad, yCueNotes, labelColor);
        }

        float ySummary = sumY + pad;
        if (ySummary + labelH >= 0f && ySummary <= targetHeightDip)
            ds.DrawTextLayout(labels.Summary, fieldLeft + pad, ySummary, labelColor);
    }

    private CornellLabelSet GetOrCreateCornellLabels(CanvasDevice device, float fontSize, float trailingSpacing)
    {
        if (_cachedDevice != null && !ReferenceEquals(_cachedDevice, device))
        {
            InvalidatePatterns();
        }
        _cachedDevice = device;

        // Quantize to 0.25 DIP so zoom levels reuse cached DirectWrite layouts across all tiles
        int sizeKey = Math.Max(1, (int)MathF.Round(fontSize * 4f));
        if (_cornellLabelCache.TryGetValue(sizeKey, out CornellLabelSet? existing))
            return existing;

        if (_cornellLabelCache.Count >= MaxCachedCornellLabelSets)
        {
            foreach (var entry in _cornellLabelCache.Values)
                entry.Dispose();
            _cornellLabelCache.Clear();
        }

        float quantizedSize = sizeKey / 4f;
        using var format = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = quantizedSize,
            FontWeight = new FontWeight { Weight = 600 },
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        static CanvasTextLayout MakeLayout(CanvasDevice dev, string text, CanvasTextFormat fmt, float spacing)
        {
            var layout = new CanvasTextLayout(dev, text, fmt, 4096f, 256f);
            layout.SetCharacterSpacing(0, text.Length, 0f, spacing, 0f);
            return layout;
        }

        var created = new CornellLabelSet
        {
            Thema = MakeLayout(device, "THEMA", format, trailingSpacing),
            Cue = MakeLayout(device, "STICHWORTE & FRAGEN", format, trailingSpacing),
            Notes = MakeLayout(device, "NOTIZEN", format, trailingSpacing),
            Summary = MakeLayout(device, "ZUSAMMENFASSUNG", format, trailingSpacing)
        };
        _cornellLabelCache[sizeKey] = created;
        return created;
    }

    /// <summary>
    /// Fills <paramref name="fillRect"/> with the wrap-mode GPU ruling pattern (<see cref="BgPattern"/>)
    /// anchored at <c>(originX, originY)</c>, doubling visual spacing whenever it drops below 14 DIP.
    /// Reusable by both the main canvas and the NoteCard writing surface.
    /// </summary>
    public void DrawPattern(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        BgPattern pattern,
        bool darkMode,
        float zoom,
        float originX,
        float originY,
        Rect fillRect)
    {
        if (_disposed || pattern == BgPattern.Blank || zoom <= 0.0001f || !float.IsFinite(zoom))
            return;

        float baseSpacing = PaperConfig.GridSize(pattern);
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
                SourceRectangle = rt.Bounds,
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

        foreach (var labels in _cornellLabelCache.Values)
        {
            labels.Dispose();
        }
        _cornellLabelCache.Clear();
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
