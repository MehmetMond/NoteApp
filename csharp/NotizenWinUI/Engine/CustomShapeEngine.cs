using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Computed scale factor and top-left world origin for placing a <see cref="CustomShapeTemplate"/>
/// (<c>stampPlace</c> in <c>app.js</c>).
/// </summary>
public readonly record struct CustomShapePlacement(
    float Scale,
    Vector2 Origin,
    bool IsTap);

/// <summary>
/// Result of validating and creating a <see cref="CustomShapeTemplate"/> from selected canvas items.
/// </summary>
public readonly record struct CustomShapeCreationResult(
    CustomShapeTemplate? Template,
    string? ErrorMessage,
    int TotalPoints)
{
    public bool Succeeded => Template != null;
}

/// <summary>
/// 1:1 port of NoteApp v1.6.4 Custom Shapes library engine (<c>app.js</c> lines 2728–2890 &amp; 4033–4105):
/// creating normalized <see cref="CustomShapeTemplate"/>s from selected strokes, placing by tap
/// (original size centered) or drag (uniform scale fitted to dragged box without flipping),
/// grid-snap alignment, fast GPU preview caching for large shapes (&gt; 4000 points), and 56-DIP thumbnail rendering.
/// </summary>
public static class CustomShapeEngine
{
    /// <summary>Point threshold above which live drag preview scales prebuilt geometries (<c>STAMP_BIG</c>).</summary>
    public const int BigStampPointThreshold = 4000;

    /// <summary>Screen drag distance below which placement is treated as a tap-to-stamp in original size.</summary>
    public const float TapThresholdDip = 6f;

    /// <summary>Default square thumbnail size in DIPs for the Custom Shapes grid (<c>customThumb</c>).</summary>
    public const float DefaultThumbnailSizeDip = 56f;

    /// <summary>
    /// Suggests the next free default name <c>"Form N"</c> avoiding collisions with existing library templates.
    /// </summary>
    public static string SuggestDefaultName(IReadOnlyList<CustomShapeTemplate> existing)
    {
        int k = existing.Count + 1;
        while (ContainsName(existing, $"Form {k}"))
        {
            k++;
        }

        return $"Form {k}";

        static bool ContainsName(IReadOnlyList<CustomShapeTemplate> list, string name)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i].Name, name, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Creates a normalized <see cref="CustomShapeTemplate"/> from selected items, ignoring images, text,
    /// Washi-Tapes, and Note/Explanation marks (<c>saveCustomShape</c> in <c>app.js</c> lines 4042–4065).
    /// Enforces <see cref="CustomShapeTemplate.MaxTotalPoints"/> (60,000 points).
    /// </summary>
    public static CustomShapeCreationResult CreateTemplateFromItems(
        IEnumerable<CanvasItem> selectedItems,
        string? name,
        IReadOnlyList<CustomShapeTemplate>? existingLibrary = null)
    {
        var eligible = new List<StrokeItem>();
        int totalPoints = 0;

        foreach (CanvasItem item in selectedItems)
        {
            if (item is StrokeItem s && !s.IsTape && !s.IsNoteMark && s.Points.Count > 0)
            {
                eligible.Add(s);
                totalPoints += s.Points.Count;
            }
        }

        if (eligible.Count == 0)
        {
            return new CustomShapeCreationResult(null, "Keine speicherbaren Striche ausgewählt.", 0);
        }

        if (totalPoints > CustomShapeTemplate.MaxTotalPoints)
        {
            string msg = string.Format(
                System.Globalization.CultureInfo.GetCultureInfo("de-DE"),
                "Die Auswahl ist zu groß für eine Form ({0:N0} Punkte, höchstens {1:N0})",
                totalPoints,
                CustomShapeTemplate.MaxTotalPoints);
            return new CustomShapeCreationResult(null, msg, totalPoints);
        }

        WorldRect box = GridSnap.GeoBox(eligible);
        if (box.IsEmpty)
        {
            return new CustomShapeCreationResult(null, "Die Auswahl enthält keine gültigen Punkte.", totalPoints);
        }

        float x0 = box.Left;
        float y0 = box.Top;

        var templateStrokes = new List<CustomShapeStroke>(eligible.Count);
        for (int i = 0; i < eligible.Count; i++)
        {
            StrokeItem s = eligible[i];
            var normalizedPts = new List<StrokePoint>(s.Points.Count);
            for (int j = 0; j < s.Points.Count; j++)
            {
                StrokePoint p = s.Points[j];
                normalizedPts.Add(new StrokePoint(p.X - x0, p.Y - y0, p.Pressure));
            }

            templateStrokes.Add(new CustomShapeStroke
            {
                ColorKey = s.ColorKey,
                Width = s.Width,
                IsHighlighter = s.IsHighlighter,
                Points = normalizedPts,
                CustomOpacity = s.CustomOpacity,
                FilledRanges = s.FilledRanges != null ? new List<PointRange>(s.FilledRanges) : null,
                DashStyle = s.DashStyle,
                FillStyle = s.FillStyle
            });
        }

        string fallbackName = existingLibrary != null ? SuggestDefaultName(existingLibrary) : "Form 1";
        string finalName = string.IsNullOrWhiteSpace(name) ? fallbackName : name.Trim();
        if (finalName.Length > CustomShapeTemplate.MaxNameLength)
        {
            finalName = finalName[..CustomShapeTemplate.MaxNameLength];
        }

        var template = new CustomShapeTemplate
        {
            Id = IdGenerator.NewId(),
            Name = finalName,
            CreatedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Width = box.Width,
            Height = box.Height,
            Strokes = templateStrokes
        };

        return new CustomShapeCreationResult(template, null, totalPoints);
    }

    /// <summary>True if the pointer gesture stayed below 6 screen DIPs (stamp at original size centered).</summary>
    public static bool IsTapPlacement(Vector2 startWorld, Vector2 endWorld, float viewZoom)
        => Vector2.Distance(endWorld, startWorld) * viewZoom < TapThresholdDip;

    /// <summary>
    /// Computes uniform placement scale and top-left world origin for a tap or drag gesture
    /// (<c>stampPlace</c> in <c>app.js</c> lines 2733–2752).
    /// Tap places at scale 1 centered on <paramref name="startWorld"/>; drag uniformly scales inside
    /// the dragged rectangle anchored at top-left without mirroring.
    /// </summary>
    public static CustomShapePlacement ComputePlacement(
        CustomShapeTemplate template,
        Vector2 startWorld,
        Vector2 endWorld,
        float viewZoom,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel)
    {
        bool tap = IsTapPlacement(startWorld, endWorld, viewZoom);
        float g = GridSnap.SnapStep(tileZoomLevel, paper.Pattern);

        if (tap)
        {
            float x = startWorld.X - template.Width * 0.5f;
            float y = startWorld.Y - template.Height * 0.5f;
            if (snapToGrid)
            {
                x = GridSnap.SnapX(paper, tileZoomLevel, x);
                y = GridSnap.SnapY(paper, tileZoomLevel, y);
            }

            return new CustomShapePlacement(1f, new Vector2(x, y), IsTap: true);
        }

        float ax = snapToGrid ? GridSnap.SnapX(paper, tileZoomLevel, startWorld.X) : startWorld.X;
        float ay = snapToGrid ? GridSnap.SnapY(paper, tileZoomLevel, startWorld.Y) : startWorld.Y;
        float bx = snapToGrid ? GridSnap.SnapX(paper, tileZoomLevel, endWorld.X) : endWorld.X;
        float by = snapToGrid ? GridSnap.SnapY(paper, tileZoomLevel, endWorld.Y) : endWorld.Y;

        float dx = MathF.Abs(bx - ax);
        float dy = MathF.Abs(by - ay);
        if (snapToGrid)
        {
            dx = MathF.Max(dx, g);
            dy = MathF.Max(dy, g);
        }

        float maxDim = MathF.Max(template.Width, template.Height);
        float scale = 1f;
        if (maxDim > 0.5f)
        {
            float sx = template.Width > 0.01f ? dx / template.Width : float.PositiveInfinity;
            float sy = template.Height > 0.01f ? dy / template.Height : float.PositiveInfinity;
            float rawScale = MathF.Min(sx, sy);
            float minScale = MathF.Min(1f, MathF.Max(0.05f, 12f / MathF.Max(viewZoom, 0.01f) / maxDim));
            scale = Math.Clamp(rawScale, minScale, 50f);
        }

        return new CustomShapePlacement(scale, new Vector2(MathF.Min(ax, bx), MathF.Min(ay, by)), IsTap: false);
    }

    /// <summary>
    /// Instantiates grouped <see cref="StrokeItem"/>s for <paramref name="template"/> at the given
    /// uniform <paramref name="scale"/> and top-left <paramref name="origin"/> (<c>stampStrokes</c> in <c>app.js</c>).
    /// </summary>
    public static List<StrokeItem> PlaceStrokes(
        CustomShapeTemplate template,
        float scale,
        Vector2 origin,
        string? groupId = null)
    {
        string sharedGroup = groupId ?? IdGenerator.NewId();
        var result = new List<StrokeItem>(template.Strokes.Count);

        for (int i = 0; i < template.Strokes.Count; i++)
        {
            CustomShapeStroke src = template.Strokes[i];
            var pts = new List<StrokePoint>(src.Points.Count);
            for (int j = 0; j < src.Points.Count; j++)
            {
                StrokePoint p = src.Points[j];
                pts.Add(new StrokePoint(
                    origin.X + p.X * scale,
                    origin.Y + p.Y * scale,
                    p.Pressure));
            }

            var stroke = new StrokeItem
            {
                Id = IdGenerator.NewId(),
                Points = pts,
                ColorKey = src.ColorKey,
                Width = src.Width * scale,
                CustomOpacity = src.CustomOpacity,
                IsHighlighter = src.IsHighlighter,
                IsCustomShapeStroke = true,
                GroupId = sharedGroup,
                DashStyle = src.DashStyle,
                FillStyle = src.FillStyle,
                FilledRanges = src.FilledRanges != null ? new List<PointRange>(src.FilledRanges) : null
            };
            stroke.RecomputeBounds();
            result.Add(stroke);
        }

        return result;
    }

    /// <summary>
    /// Convenience helper combining <see cref="ComputePlacement"/> and <see cref="PlaceStrokes"/>.
    /// </summary>
    public static List<StrokeItem> PlaceFromInteraction(
        CustomShapeTemplate template,
        Vector2 startWorld,
        Vector2 endWorld,
        float viewZoom,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel,
        string? groupId = null)
    {
        CustomShapePlacement placement = ComputePlacement(
            template,
            startWorld,
            endWorld,
            viewZoom,
            snapToGrid,
            paper,
            tileZoomLevel);
        return PlaceStrokes(template, placement.Scale, placement.Origin, groupId);
    }

    /// <summary>
    /// Draws a centered, aspect-preserving thumbnail of <paramref name="template"/> into <paramref name="ds"/>
    /// (<c>customThumb</c> in <c>app.js</c> lines 4077–4087), ensuring hairline strokes stay visible.
    /// </summary>
    public static void DrawThumbnail(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CustomShapeTemplate template,
        bool darkMode,
        float sizeDip = DefaultThumbnailSizeDip)
    {
        if (template.Strokes.Count == 0 || sizeDip <= 0f)
        {
            return;
        }

        float room = MathF.Max(4f, sizeDip - 10f);
        float maxW = 0f;
        for (int i = 0; i < template.Strokes.Count; i++)
        {
            if (template.Strokes[i].Width > maxW) maxW = template.Strokes[i].Width;
        }

        float mw = maxW * 0.8f;
        float denomW = MathF.Max(template.Width + 2f * mw, 0.01f);
        float denomH = MathF.Max(template.Height + 2f * mw, 0.01f);
        float k = MathF.Min(MathF.Min(room / denomW, room / denomH), 6f);
        float tx = sizeDip * 0.5f - template.Width * 0.5f * k;
        float ty = sizeDip * 0.5f - template.Height * 0.5f * k;

        Matrix3x2 prev = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.CreateScale(k) * Matrix3x2.CreateTranslation(tx, ty) * prev;

            for (int i = 0; i < template.Strokes.Count; i++)
            {
                CustomShapeStroke st = template.Strokes[i];
                float minVisibleW = (st.IsHighlighter ? 3f : 1.3f) / k;
                float drawW = MathF.Max(st.Width, minVisibleW);

                using var temp = new StrokeItem
                {
                    Points = st.Points,
                    ColorKey = st.ColorKey,
                    Width = drawW,
                    CustomOpacity = st.CustomOpacity,
                    IsHighlighter = st.IsHighlighter,
                    DashStyle = st.DashStyle,
                    FillStyle = st.FillStyle,
                    FilledRanges = st.FilledRanges
                };
                temp.RecomputeBounds();
                GeometryBuilder.DrawStroke(ds, creator, temp, darkMode);
            }
        }
        finally
        {
            ds.Transform = prev;
        }
    }
}

/// <summary>
/// GPU-cached preview helper for large <see cref="CustomShapeTemplate"/>s (&gt; 4000 points),
/// building each template stroke geometry once and applying a fast <see cref="Matrix3x2"/> transform
/// during live drag preview without per-frame geometry allocation.
/// </summary>
public sealed class CustomShapePreviewCache : IDisposable
{
    private string? _templateId;
    private ICanvasResourceCreator? _device;
    private readonly List<StrokeItem> _cachedStrokes = new();
    private bool _disposed;

    /// <summary>
    /// Draws a live preview of <paramref name="template"/> at <paramref name="placement"/> in world coordinates.
    /// </summary>
    public void DrawLivePreview(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        CustomShapeTemplate template,
        CustomShapePlacement placement,
        bool darkMode)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        ICanvasResourceCreator device = creator.Device ?? creator;
        EnsureTemplateLoaded(device, template);

        Matrix3x2 prev = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.CreateScale(placement.Scale)
                           * Matrix3x2.CreateTranslation(placement.Origin.X, placement.Origin.Y)
                           * prev;

            for (int i = 0; i < _cachedStrokes.Count; i++)
            {
                GeometryBuilder.DrawStroke(ds, device, _cachedStrokes[i], darkMode);
            }
        }
        finally
        {
            ds.Transform = prev;
        }
    }

    private void EnsureTemplateLoaded(ICanvasResourceCreator device, CustomShapeTemplate template)
    {
        if (string.Equals(_templateId, template.Id, StringComparison.Ordinal)
            && _device != null
            && (ReferenceEquals(_device, device) || Equals(_device, device)))
        {
            return;
        }

        Clear();
        _templateId = template.Id;
        _device = device;

        for (int i = 0; i < template.Strokes.Count; i++)
        {
            CustomShapeStroke st = template.Strokes[i];
            var item = new StrokeItem
            {
                Points = st.Points,
                ColorKey = st.ColorKey,
                Width = st.Width,
                CustomOpacity = st.CustomOpacity,
                IsHighlighter = st.IsHighlighter,
                DashStyle = st.DashStyle,
                FillStyle = st.FillStyle,
                FilledRanges = st.FilledRanges
            };
            item.RecomputeBounds();
            GeometryBuilder.EnsureGeometry(device, item);
            _cachedStrokes.Add(item);
        }
    }

    public void Clear()
    {
        for (int i = 0; i < _cachedStrokes.Count; i++)
        {
            _cachedStrokes[i].Dispose();
        }

        _cachedStrokes.Clear();
        _templateId = null;
        _device = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Clear();
    }
}
