using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Result of building a quadratic-smoothed highlighter centerline (<c>hlGeo</c> in <c>app.js</c>).
/// </summary>
public readonly record struct HighlighterGeometryInfo(
    CanvasGeometry? Geometry,
    int StraightEndIndex,
    float Length);

/// <summary>
/// Builds and draws GPU-cached Win2D Direct2D geometries matching <c>app.js</c> lines 376–668:
/// variable-width pen outlines, exact corner-distributed dashed &amp; dotted contours (<c>dashPath</c>),
/// quadratic-smoothed flat-cap highlighters (<c>hlGeo</c>), filled arrowhead polygons (<c>fl</c>),
/// clipped shape interior fills (solid / hachure / cross-hatch), and stroke/fill hit-testing.
/// </summary>
public static class GeometryBuilder
{
    private static readonly float Cos20 = MathF.Cos(20f * MathF.PI / 180f);
    private static readonly double Cos35 = Math.Cos(35.0 * Math.PI / 180.0);

    private static readonly CanvasStrokeStyle s_hlStyle = CreateHighlighterStrokeStyle();
    private static readonly CanvasStrokeStyle s_hatchStyle = CreateHatchStrokeStyle();

    public static CanvasStrokeStyle CreateHighlighterStrokeStyle()
        => new()
        {
            StartCap = CanvasCapStyle.Flat,
            EndCap = CanvasCapStyle.Flat,
            LineJoin = CanvasLineJoin.Round
        };

    public static CanvasStrokeStyle CreateShapeStrokeStyle()
        => new()
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
            LineJoin = CanvasLineJoin.Round
        };

    public static CanvasStrokeStyle CreateHatchStrokeStyle()
        => new()
        {
            StartCap = CanvasCapStyle.Round,
            EndCap = CanvasCapStyle.Round,
            LineJoin = CanvasLineJoin.Round
        };

    /// <summary>
    /// Pressure-dependent half-width matching <c>radAt(pts, i, w, hl)</c> in <c>app.js</c>.
    /// At pressure 0.5 (used by all geometric shapes), evaluates to exact <c>width / 2</c>.
    /// </summary>
    public static float RadiusAt(float pressure, float width, bool isHighlighter)
    {
        float p = Math.Clamp(pressure, 0f, 1f);
        return width * 0.5f * (isHighlighter ? 1f : (0.45f + p * 1.1f));
    }

    /// <summary>
    /// Builds the primary <see cref="CanvasGeometry"/> for a <see cref="StrokeItem"/>
    /// (centerline for highlighters; variable-width contour + dashed/dotted + filled <c>fl</c> polygons otherwise).
    /// </summary>
    public static CanvasGeometry? BuildStrokeGeometry(ICanvasResourceCreator creator, StrokeItem stroke)
    {
        if (stroke.Points.Count == 0)
        {
            return null;
        }

        if (stroke.IsHighlighter)
        {
            return BuildHighlighterGeometry(creator, stroke.Points, stroke.Width);
        }

        return BuildPenGeometry(creator, stroke.Points, stroke.Width, stroke.FilledRanges, stroke.DashStyle);
    }

    /// <summary>
    /// Builds a single winding-filled <see cref="CanvasGeometry"/> for a variable-width pen stroke,
    /// optionally with dashed/dotted contour and filled polygon ranges (<c>fl</c>, e.g. spearhead arrowheads).
    /// Exact port of <c>buildPath</c> / <c>solidPath</c> / <c>dashPath</c> in <c>app.js</c>.
    /// </summary>
    public static CanvasGeometry? BuildPenGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width,
        IReadOnlyList<PointRange>? filledRanges = null,
        StrokeDashStyle dashStyle = StrokeDashStyle.Solid,
        bool constantWidth = false)
    {
        if (points == null || points.Count == 0)
        {
            return null;
        }

        int n = points.Count;
        List<PointRange>? validRanges = null;
        if (filledRanges is { Count: > 0 })
        {
            for (int i = 0; i < filledRanges.Count; i++)
            {
                PointRange r = filledRanges[i];
                if (r.IsValid(n))
                {
                    (validRanges ??= new List<PointRange>(filledRanges.Count)).Add(r);
                }
            }
        }

        bool useDash = dashStyle is StrokeDashStyle.Dash or StrokeDashStyle.Dot;

        if (validRanges == null && n == 1)
        {
            float r = MathF.Max(0.05f, RadiusAt(points[0].Pressure, width, constantWidth));
            return CanvasGeometry.CreateCircle(creator, points[0].X, points[0].Y, r);
        }

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        if (validRanges == null)
        {
            if (useDash)
            {
                AddDashedContour(pb, points, 0, n, width, dashStyle, constantWidth);
            }
            else
            {
                AddSolidContour(pb, points, 0, n, width, constantWidth);
            }

            return CanvasGeometry.CreatePath(pb);
        }

        // Segments inside filled ranges are omitted from the stroked contour; only open spans outside are drawn
        bool[] inFilled = new bool[n + 1];
        for (int rIdx = 0; rIdx < validRanges.Count; rIdx++)
        {
            PointRange range = validRanges[rIdx];
            for (int i = range.Start + 1; i <= range.End; i++)
            {
                inFilled[i] = true;
            }
        }

        int spanStart = 0;
        for (int i = 1; i <= n; i++)
        {
            if (i == n || inFilled[i])
            {
                if (i - 1 > spanStart)
                {
                    int spanLen = i - spanStart;
                    if (useDash)
                    {
                        AddDashedContour(pb, points, spanStart, spanLen, width, dashStyle, constantWidth);
                    }
                    else
                    {
                        AddSolidContour(pb, points, spanStart, spanLen, width, constantWidth);
                    }
                }

                spanStart = i;
            }
        }

        // Append each filled polygon with positive signed winding (matching quad/circle orientation)
        for (int rIdx = 0; rIdx < validRanges.Count; rIdx++)
        {
            PointRange range = validRanges[rIdx];
            AddFilledPolygonRange(pb, points, range.Start, range.End);
        }

        return CanvasGeometry.CreatePath(pb);
    }

    /// <summary>
    /// Builds the quadratic-smoothed centerline for a highlighter stroke with straightened ends
    /// (<c>hlGeo</c> in <c>app.js</c> lines 476–489).
    /// </summary>
    public static CanvasGeometry? BuildHighlighterGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width)
        => BuildHighlighterGeometryInfo(creator, points, width).Geometry;

    /// <summary>
    /// Builds the quadratic-smoothed highlighter centerline and returns its straight-tail index and path length.
    /// </summary>
    public static HighlighterGeometryInfo BuildHighlighterGeometryInfo(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width)
    {
        if (points == null || points.Count == 0)
        {
            return new HighlighterGeometryInfo(null, 0, 0f);
        }

        int n = points.Count;
        float len = OneEuroStrokeFilter.ComputePathLength(points);

        using var pb = new CanvasPathBuilder(creator);

        // Single tap: horizontal segment of length `width` so Flat caps produce a crisp square
        if (!(len >= 0.5f))
        {
            float halfW = MathF.Max(width * 0.5f, 0.5f);
            pb.BeginFigure(points[0].X - halfW, points[0].Y, CanvasFigureFill.DoesNotAffectFills);
            pb.AddLine(points[0].X + halfW, points[0].Y);
            pb.EndFigure(CanvasFigureLoop.Open);
            return new HighlighterGeometryInfo(CanvasGeometry.CreatePath(pb), 0, float.IsFinite(len) ? len : 0f);
        }

        float dmin = MathF.Min(width * 0.5f, len / 3f);
        int a = 1;
        while (a < n - 1 && Distance(points[a], points[0]) < dmin)
        {
            a++;
        }

        int b = n - 2;
        while (b > 0 && Distance(points[b], points[n - 1]) < dmin)
        {
            b--;
        }

        int midCount = b >= a ? (b - a + 1) : 0;
        var q = new List<int>(midCount + 2) { 0 };
        for (int i = a; i <= b; i++)
        {
            q.Add(i);
        }

        q.Add(n - 1);

        pb.BeginFigure(points[0].X, points[0].Y, CanvasFigureFill.DoesNotAffectFills);
        for (int k = 1; k < q.Count - 1; k++)
        {
            StrokePoint pi = points[q[k]];
            StrokePoint pj = points[q[k + 1]];
            pb.AddQuadraticBezier(
                new Vector2(pi.X, pi.Y),
                new Vector2((pi.X + pj.X) * 0.5f, (pi.Y + pj.Y) * 0.5f));
        }

        pb.AddLine(points[n - 1].X, points[n - 1].Y);
        pb.EndFigure(CanvasFigureLoop.Open);
        return new HighlighterGeometryInfo(CanvasGeometry.CreatePath(pb), Math.Max(0, b), len);
    }

    /// <summary>
    /// Builds the closed nonzero-winding interior polygon of a fillable shape (<c>fillGeo(s).P</c>).
    /// </summary>
    public static CanvasGeometry? BuildFillGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points)
    {
        if (points == null || points.Count < 3)
        {
            return null;
        }

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);
        pb.BeginFigure(points[0].X, points[0].Y);
        for (int i = 1; i < points.Count; i++)
        {
            pb.AddLine(points[i].X, points[i].Y);
        }

        pb.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(pb);
    }

    /// <summary>
    /// Builds diagonal hatch lines (<c>/</c> for <see cref="ShapeFillStyle.Hachure"/>, plus <c>\</c> for
    /// <see cref="ShapeFillStyle.Cross"/>) to be clipped against <see cref="BuildFillGeometry"/> (<c>fillGeo(s).H</c>).
    /// </summary>
    public static CanvasGeometry? BuildHatchGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width,
        ShapeFillStyle fillStyle)
    {
        if (fillStyle is not (ShapeFillStyle.Hachure or ShapeFillStyle.Cross) || points == null || points.Count < 3)
        {
            return null;
        }

        float x0 = float.PositiveInfinity, y0 = float.PositiveInfinity;
        float x1 = float.NegativeInfinity, y1 = float.NegativeInfinity;
        for (int i = 0; i < points.Count; i++)
        {
            StrokePoint p = points[i];
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }

        if (!(x1 > x0 || y1 > y0))
        {
            return null;
        }

        float step = MathF.Max(6f, width * 3.2f) * MathF.Sqrt(2f);
        float a = x0 - 2f;
        float b = x1 + 2f;

        using var pb = new CanvasPathBuilder(creator);
        bool any = false;

        // "/" lines: y = c - x
        for (float c = x0 + y0 + step * 0.5f; c < x1 + y1; c += step)
        {
            pb.BeginFigure(a, c - a, CanvasFigureFill.DoesNotAffectFills);
            pb.AddLine(b, c - b);
            pb.EndFigure(CanvasFigureLoop.Open);
            any = true;
        }

        // "\" lines: y = x + c
        if (fillStyle == ShapeFillStyle.Cross)
        {
            for (float c = y0 - x1 + step * 0.5f; c < y1 - x0; c += step)
            {
                pb.BeginFigure(a, a + c, CanvasFigureFill.DoesNotAffectFills);
                pb.AddLine(b, b + c);
                pb.EndFigure(CanvasFigureLoop.Open);
                any = true;
            }
        }

        return any ? CanvasGeometry.CreatePath(pb) : null;
    }

    /// <summary>
    /// Lazily ensures the stroke's Direct2D GPU geometries exist on <paramref name="creator"/>'s device.
    /// </summary>
    public static void EnsureGeometry(ICanvasResourceCreator creator, StrokeItem stroke)
    {
        ICanvasResourceCreator device = creator.Device ?? creator;
        bool sameCreator = stroke.CachedCreator != null
            && (ReferenceEquals(stroke.CachedCreator, device)
                || ReferenceEquals(stroke.CachedCreator, creator)
                || Equals(stroke.CachedCreator, device));

        bool needsFill = !stroke.IsHighlighter && stroke.FillStyle != ShapeFillStyle.None && stroke.Points.Count >= 3;
        bool needsHatch = !stroke.IsHighlighter
            && stroke.FillStyle is ShapeFillStyle.Hachure or ShapeFillStyle.Cross
            && stroke.Points.Count >= 3;

        if (sameCreator
            && stroke.CachedGeometry != null
            && (!needsFill || stroke.CachedFillGeometry != null)
            && (!needsHatch || stroke.CachedHatchGeometry != null))
        {
            return;
        }

        if (!sameCreator)
        {
            stroke.DisposeGeometry();
        }

        stroke.CachedGeometry ??= BuildStrokeGeometry(device, stroke);

        if (needsFill && stroke.CachedFillGeometry == null)
        {
            stroke.CachedFillGeometry = BuildFillGeometry(device, stroke.Points);
        }

        if (needsHatch && stroke.CachedHatchGeometry == null)
        {
            stroke.CachedHatchGeometry = BuildHatchGeometry(device, stroke.Points, stroke.Width, stroke.FillStyle);
        }

        stroke.CachedCreator = device;
    }

    /// <summary>
    /// Draws a shape's interior fill (solid / hachure / cross-hatch) underneath its contour
    /// (<c>fillShape</c> in <c>app.js</c> lines 597–604).
    /// </summary>
    public static void DrawFill(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem stroke,
        bool darkMode,
        float? alphaOverride = null)
    {
        if (stroke.IsHighlighter || stroke.FillStyle == ShapeFillStyle.None || stroke.Points.Count < 3)
        {
            return;
        }

        EnsureGeometry(creator, stroke);
        if (stroke.CachedFillGeometry == null)
        {
            return;
        }

        Color baseColor = AppPalette.ResolveColor(stroke.ColorKey, darkMode);
        float al = alphaOverride ?? stroke.EffectiveOpacity(darkMode);

        if (stroke.FillStyle == ShapeFillStyle.Solid)
        {
            ds.FillGeometry(stroke.CachedFillGeometry, WithAlpha(baseColor, AppPalette.ShapeSolidFillAlpha * al));
        }
        else if (stroke.CachedHatchGeometry != null)
        {
            float hatchWidth = MathF.Max(0.8f, stroke.Width * 0.45f);
            // Opacity on the clipped layer ensures crossing hatch lines do not double-darken at intersections
            using (ds.CreateLayer(Math.Clamp(0.8f * al, 0f, 1f), stroke.CachedFillGeometry))
            {
                ds.DrawGeometry(stroke.CachedHatchGeometry, baseColor, hatchWidth, s_hatchStyle);
            }
        }
    }

    /// <summary>
    /// Draws a complete stroke (interior fill if present, then contour/highlighter) matching <c>shapeDraw</c> in <c>app.js</c>.
    /// </summary>
    public static void DrawStroke(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem stroke,
        bool darkMode,
        float? alphaOverride = null)
    {
        if (stroke.Points.Count == 0)
        {
            return;
        }

        EnsureGeometry(creator, stroke);

        if (!stroke.IsHighlighter && stroke.FillStyle != ShapeFillStyle.None)
        {
            DrawFill(ds, creator, stroke, darkMode, alphaOverride);
        }

        DrawStrokeContourOnly(ds, creator, stroke, darkMode, alphaOverride);
    }

    /// <summary>
    /// Draws only the stroke contour (or highlighter centerline) without shape interior fill.
    /// </summary>
    public static void DrawStrokeContourOnly(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem stroke,
        bool darkMode,
        float? alphaOverride = null)
    {
        if (stroke.Points.Count == 0)
        {
            return;
        }

        EnsureGeometry(creator, stroke);
        if (stroke.CachedGeometry == null)
        {
            return;
        }

        Color baseColor = AppPalette.ResolveColor(stroke.ColorKey, darkMode);
        float alpha = alphaOverride ?? stroke.EffectiveOpacity(darkMode);
        Color color = WithAlpha(baseColor, alpha);

        if (stroke.IsHighlighter)
        {
            ds.DrawGeometry(stroke.CachedGeometry, color, stroke.Width, s_hlStyle);
        }
        else
        {
            ds.FillGeometry(stroke.CachedGeometry, color);
        }
    }

    /// <summary>
    /// Groups consecutive highlighter strokes into alpha buckets (keyed by <c>round(alpha * 1000)</c>)
    /// in encounter order so callers can composite each bucket with either <see cref="DrawHighlighterGroup"/>
    /// or an offscreen Multiply blend in light mode (<c>paintHl</c> in <c>app.js</c>).
    /// </summary>
    public static List<(float Alpha, List<StrokeItem> Strokes)> GroupHighlightersByAlpha(
        IReadOnlyList<StrokeItem> group,
        bool darkMode)
    {
        var result = new List<(float Alpha, List<StrokeItem> Strokes)>();
        if (group == null || group.Count == 0)
        {
            return result;
        }

        var bucketIndex = new Dictionary<int, int>();
        for (int i = 0; i < group.Count; i++)
        {
            StrokeItem st = group[i];
            if (st.Points.Count == 0) continue;
            int key = (int)MathF.Round(st.EffectiveOpacity(darkMode) * 1000f);
            if (!bucketIndex.TryGetValue(key, out int idx))
            {
                idx = result.Count;
                bucketIndex[key] = idx;
                result.Add((Math.Clamp(key / 1000f, 0f, 1f), new List<StrokeItem>()));
            }

            result[idx].Strokes.Add(st);
        }

        return result;
    }

    /// <summary>
    /// Draws a same-opacity highlighter bucket at full opacity (1.0) into <paramref name="ds"/>
    /// (for compositing inside an opacity layer or offscreen Multiply blend target).
    /// </summary>
    public static void DrawHighlighterBucketOpaque(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokeItem> strokes,
        bool darkMode)
    {
        for (int i = 0; i < strokes.Count; i++)
        {
            StrokeItem st = strokes[i];
            if (st.Points.Count == 0) continue;
            EnsureGeometry(creator, st);
            if (st.CachedGeometry != null)
            {
                Color opaqueColor = AppPalette.ResolveColor(st.ColorKey, darkMode);
                ds.DrawGeometry(st.CachedGeometry, opaqueColor, st.Width, s_hlStyle);
            }
        }
    }

    /// <summary>
    /// Draws a consecutive batch of highlighter strokes grouped by effective opacity so overlapping
    /// strokes of identical opacity do not darken each other (<c>paintHl</c> in <c>app.js</c>).
    /// </summary>
    public static void DrawHighlighterGroup(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokeItem> group,
        bool darkMode)
    {
        var buckets = GroupHighlightersByAlpha(group, darkMode);
        for (int b = 0; b < buckets.Count; b++)
        {
            var (alpha, strokes) = buckets[b];
            using (ds.CreateLayer(alpha))
            {
                DrawHighlighterBucketOpaque(ds, creator, strokes, darkMode);
            }
        }
    }

    /// <summary>
    /// Draws ephemeral live-ink points during pointer dragging with deterministic GPU disposal.
    /// </summary>
    public static void DrawLivePoints(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        string colorKey,
        float width,
        float? customOpacity,
        bool isHighlighter,
        bool darkMode,
        IReadOnlyList<PointRange>? filledRanges = null,
        StrokeDashStyle dashStyle = StrokeDashStyle.Solid)
    {
        if (points == null || points.Count == 0)
        {
            return;
        }

        Color baseColor = AppPalette.ResolveColor(colorKey, darkMode);
        float alpha;
        if (isHighlighter)
        {
            float baseHl = AppPalette.HighlighterAlpha(darkMode);
            alpha = customOpacity.HasValue
                ? MathF.Min(1f, customOpacity.Value * baseHl / AppPalette.HighlighterAlphaLight)
                : baseHl;
        }
        else
        {
            alpha = customOpacity is > 0f and < 1f ? customOpacity.Value : 1f;
        }

        Color color = WithAlpha(baseColor, alpha);
        ICanvasResourceCreator device = creator.Device ?? creator;

        using CanvasGeometry? geo = isHighlighter
            ? BuildHighlighterGeometry(device, points, width)
            : BuildPenGeometry(device, points, width, filledRanges, dashStyle);

        if (geo == null)
        {
            return;
        }

        if (isHighlighter)
        {
            ds.DrawGeometry(geo, color, width, s_hlStyle);
        }
        else
        {
            ds.FillGeometry(geo, color);
        }
    }

    /// <summary>
    /// Draws a pen or highlighter stroke inside an Explanation / Note card canvas (<see cref="NoteInkStroke"/>).
    /// </summary>
    public static void DrawNoteInkStroke(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        NoteInkStroke stroke,
        bool darkMode)
    {
        if (stroke.Points.Count == 0 || stroke.IsTape)
        {
            return;
        }

        DrawLivePoints(
            ds,
            creator,
            stroke.Points,
            stroke.ColorKey,
            stroke.Width,
            stroke.CustomOpacity,
            stroke.IsHighlighter,
            darkMode);
    }

    /// <summary>
    /// Renders the Tune menu width/opacity/smoothing preview (<c>ℓℓℓℓ</c> waveform for Pen/Highlighter,
    /// straight flat-cap bar for Straight Highlighter) matching <c>drawSizePreview</c> in <c>app.js</c>.
    /// </summary>
    public static void DrawSmoothingPreview(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        ToolKind tool,
        float worldWidth,
        float zoom,
        float smooth,
        float opacity,
        string colorKey,
        bool darkMode,
        bool straight,
        float previewWidthDip,
        float previewHeightDip)
    {
        float w = OneEuroStrokeFilter.ComputePreviewStrokeWidth(worldWidth, zoom, previewHeightDip);
        bool isHl = tool == ToolKind.Highlighter;
        bool drawStraight = isHl && straight;

        List<StrokePoint> pts = OneEuroStrokeFilter.GeneratePreviewWaveform(
            smooth,
            previewWidthDip,
            previewHeightDip,
            w,
            drawStraight);

        if (pts.Count == 0)
        {
            return;
        }

        Color baseColor = AppPalette.ResolveColor(colorKey, darkMode);
        float alpha = isHl
            ? AppPalette.HighlighterEffectiveAlpha(darkMode, opacity)
            : Math.Clamp(opacity, AppPalette.MinOpacity, 1f);
        Color color = WithAlpha(baseColor, alpha);
        ICanvasResourceCreator device = creator.Device ?? creator;

        if (drawStraight)
        {
            using CanvasGeometry? geo = BuildHighlighterGeometry(device, pts, w);
            if (geo != null)
            {
                ds.DrawGeometry(geo, color, w, s_hlStyle);
            }
        }
        else
        {
            // Matches app.js line 3690: addPiece(P, a.pts, i, w, k === 'hl')
            using CanvasGeometry? geo = BuildPenGeometry(device, pts, w, constantWidth: isHl);
            if (geo != null)
            {
                ds.FillGeometry(geo, color);
            }
        }
    }

    /// <summary>
    /// Hit-tests a stroke contour (and any filled <c>fl</c> arrowhead polygons) in world space
    /// (<c>hitStroke</c> in <c>app.js</c> lines 2069–2075).
    /// </summary>
    public static bool HitTestStroke(StrokeItem stroke, Vector2 worldPt, float radius)
    {
        if (stroke.Bounds.IsEmpty)
        {
            stroke.RecomputeBounds();
            if (stroke.Bounds.IsEmpty)
            {
                return false;
            }
        }

        if (!stroke.Bounds.IsNear(worldPt.X, worldPt.Y, radius))
        {
            return false;
        }

        float lim = radius + stroke.Width * 0.5f;
        float limSq = lim * lim;

        List<StrokePoint> pts = stroke.Points;
        int n = pts.Count;
        if (n == 0)
        {
            return false;
        }

        if (n == 1)
        {
            float dx = worldPt.X - pts[0].X;
            float dy = worldPt.Y - pts[0].Y;
            return dx * dx + dy * dy < limSq;
        }

        for (int i = 1; i < n; i++)
        {
            var p0 = new Vector2(pts[i - 1].X, pts[i - 1].Y);
            var p1 = new Vector2(pts[i].X, pts[i].Y);
            if (DistanceToSegmentSquared(worldPt, p0, p1) < limSq)
            {
                return true;
            }
        }

        if (stroke.FilledRanges is { Count: > 0 })
        {
            for (int rIdx = 0; rIdx < stroke.FilledRanges.Count; rIdx++)
            {
                PointRange range = stroke.FilledRanges[rIdx];
                if (range.IsValid(n) && PointInPolygonWinding(worldPt, pts, range.Start, range.End))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Hit-tests both the stroke contour and (for filled shapes) the interior fill polygon,
    /// matching tap-to-select in <c>lassoSelect</c> (<c>app.js</c> line 2032).
    /// </summary>
    public static bool HitTestStrokeOrFill(StrokeItem stroke, Vector2 worldPt, float radius)
        => HitTestStroke(stroke, worldPt, radius)
           || (stroke.FillStyle != ShapeFillStyle.None && IsPointInFill(stroke, worldPt));

    /// <summary>
    /// Tests whether <paramref name="worldPt"/> lies inside the closed nonzero-winding fill polygon
    /// of <paramref name="stroke"/> (<c>hitCtx.isPointInPath(fillGeo(it).P, x, y)</c>).
    /// </summary>
    public static bool IsPointInFill(StrokeItem stroke, Vector2 worldPt)
    {
        if (stroke.Points.Count < 3)
        {
            return false;
        }

        if (stroke.Bounds.IsEmpty)
        {
            stroke.RecomputeBounds();
        }

        if (!stroke.GeometryBounds.Contains(worldPt))
        {
            return false;
        }

        return PointInPolygonWinding(worldPt, stroke.Points, 0, stroke.Points.Count - 1);
    }

    /// <summary>
    /// Nonzero winding-number point-in-polygon test over <c>points[startIndex..endIndex]</c>.
    /// Matches Canvas2D <c>nonzero</c> and Direct2D <see cref="CanvasFilledRegionDetermination.Winding"/>
    /// so sketchy double-pass shapes remain solidly filled.
    /// </summary>
    public static bool PointInPolygonWinding(
        Vector2 pt,
        IReadOnlyList<StrokePoint> points,
        int startIndex,
        int endIndex)
    {
        int count = endIndex - startIndex + 1;
        if (count < 3)
        {
            return false;
        }

        int winding = 0;
        for (int i = 0; i < count; i++)
        {
            StrokePoint a = points[startIndex + i];
            StrokePoint b = points[startIndex + ((i + 1) % count)];

            if (a.Y <= pt.Y)
            {
                if (b.Y > pt.Y && Cross(a, b, pt) > 0f)
                {
                    winding++;
                }
            }
            else
            {
                if (b.Y <= pt.Y && Cross(a, b, pt) < 0f)
                {
                    winding--;
                }
            }
        }

        return winding != 0;

        static float Cross(StrokePoint a, StrokePoint b, Vector2 p)
            => (b.X - a.X) * (p.Y - a.Y) - (p.X - a.X) * (b.Y - a.Y);
    }

    public static float DistanceToSegmentSquared(Vector2 p, Vector2 a, Vector2 b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float lenSq = dx * dx + dy * dy;
        if (lenSq <= 1e-10f)
        {
            float ex = p.X - a.X;
            float ey = p.Y - a.Y;
            return ex * ex + ey * ey;
        }

        float t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq, 0f, 1f);
        float projX = a.X + t * dx;
        float projY = a.Y + t * dy;
        float rx = p.X - projX;
        float ry = p.Y - projY;
        return rx * rx + ry * ry;
    }

    public static Color WithAlpha(Color color, float alpha)
    {
        float clamped = Math.Clamp(alpha, 0f, 1f);
        byte a = (byte)Math.Clamp((int)MathF.Round(color.A * clamped), 0, 255);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    // ---------- Internal Contour Builders (1:1 with solidPath, joinPiece, dashPath in app.js) ----------

    private static void AddSolidContour(
        CanvasPathBuilder pb,
        IReadOnlyList<StrokePoint> pts,
        int start,
        int count,
        float width,
        bool constantWidth)
    {
        if (count <= 0)
        {
            return;
        }

        bool hasPrev = false;
        float prevUx = 0f;
        float prevUy = 0f;

        for (int k = 1; k < count; k++)
        {
            StrokePoint p0 = pts[start + k - 1];
            StrokePoint p1 = pts[start + k];
            float dx = p1.X - p0.X;
            float dy = p1.Y - p0.Y;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            if (len <= 0.01f)
            {
                continue;
            }

            float ux = dx / len;
            float uy = dy / len;
            float nx = -uy;
            float ny = ux;
            float r0 = MathF.Max(0.05f, RadiusAt(p0.Pressure, width, constantWidth));
            float r1 = MathF.Max(0.05f, RadiusAt(p1.Pressure, width, constantWidth));

            pb.BeginFigure(p0.X + nx * r0, p0.Y + ny * r0);
            pb.AddLine(p0.X - nx * r0, p0.Y - ny * r0);
            pb.AddLine(p1.X - nx * r1, p1.Y - ny * r1);
            pb.AddLine(p1.X + nx * r1, p1.Y + ny * r1);
            pb.EndFigure(CanvasFigureLoop.Closed);

            if (hasPrev)
            {
                if (prevUx * ux + prevUy * uy < Cos20)
                {
                    AddCircleFigure(pb, p0.X, p0.Y, r0);
                }
                else
                {
                    float qx = -prevUy;
                    float qy = prevUx;
                    AddTriangleFigure(pb, p0.X, p0.Y, p0.X + qx * r0, p0.Y + qy * r0, p0.X + nx * r0, p0.Y + ny * r0);
                    AddTriangleFigure(pb, p0.X, p0.Y, p0.X - qx * r0, p0.Y - qy * r0, p0.X - nx * r0, p0.Y - ny * r0);
                }
            }

            prevUx = ux;
            prevUy = uy;
            hasPrev = true;
        }

        StrokePoint first = pts[start];
        AddCircleFigure(pb, first.X, first.Y, MathF.Max(0.05f, RadiusAt(first.Pressure, width, constantWidth)));
        if (count > 1)
        {
            StrokePoint last = pts[start + count - 1];
            AddCircleFigure(pb, last.X, last.Y, MathF.Max(0.05f, RadiusAt(last.Pressure, width, constantWidth)));
        }
    }

    private static void AddDashedContour(
        CanvasPathBuilder pb,
        IReadOnlyList<StrokePoint> pts,
        int start,
        int count,
        float width,
        StrokeDashStyle dashStyle,
        bool constantWidth)
    {
        if (count <= 0)
        {
            return;
        }

        double[] cum = new double[count];
        for (int i = 1; i < count; i++)
        {
            StrokePoint a = pts[start + i - 1];
            StrokePoint b = pts[start + i];
            cum[i] = cum[i - 1] + Math.Sqrt((double)(b.X - a.X) * (b.X - a.X) + (double)(b.Y - a.Y) * (b.Y - a.Y));
        }

        double totalLen = count > 1 ? cum[count - 1] : 0.0;
        bool isDot = dashStyle == StrokeDashStyle.Dot;
        bool closed = count > 2 && Distance(pts[start], pts[start + count - 1]) < 0.01f;
        double on = Math.Max(6.0, width * 3.4);
        double gap = isDot ? Math.Max(4.5, width * 2.9) : Math.Max(4.5, width * 2.3);
        float dotRadius = MathF.Max(0.9f, width * 0.62f);

        if (totalLen < (isDot ? 0.5 : on * 1.6))
        {
            AddSolidContour(pb, pts, start, count, width, constantWidth);
            return;
        }

        int cursor = 1;

        StrokePoint SampleAt(double d)
        {
            while (cursor < count - 1 && cum[cursor] < d)
            {
                cursor++;
            }

            double seg = cum[cursor] - cum[cursor - 1];
            double t = seg > 0.0 ? Math.Clamp((d - cum[cursor - 1]) / seg, 0.0, 1.0) : 0.0;
            StrokePoint p0 = pts[start + cursor - 1];
            StrokePoint p1 = pts[start + cursor];
            return new StrokePoint(
                (float)(p0.X + (p1.X - p0.X) * t),
                (float)(p0.Y + (p1.Y - p0.Y) * t),
                (float)(p0.Pressure + (p1.Pressure - p0.Pressure) * t));
        }

        var dashRun = new List<StrokePoint>(8);

        void EmitDash(double s, double e)
        {
            dashRun.Clear();
            dashRun.Add(SampleAt(s));
            for (int q = cursor; q < count - 1 && cum[q] < e; q++)
            {
                if (cum[q] > s)
                {
                    dashRun.Add(pts[start + q]);
                }
            }

            dashRun.Add(SampleAt(e));
            AddSolidContour(pb, dashRun, 0, dashRun.Count, width, constantWidth);
        }

        void EmitDot(double d)
        {
            StrokePoint pt = SampleAt(d);
            AddCircleFigure(pb, pt.X, pt.Y, dotRadius);
        }

        // Detect sharp corners (> 35°) to distribute dashes/dots per polygon edge
        var cuts = new List<int> { 0 };
        for (int i = 1; i < count - 1; i++)
        {
            StrokePoint prev = pts[start + i - 1];
            StrokePoint cur = pts[start + i];
            StrokePoint next = pts[start + i + 1];
            double ax = cur.X - prev.X;
            double ay = cur.Y - prev.Y;
            double bx = next.X - cur.X;
            double by = next.Y - cur.Y;
            double la = Math.Sqrt(ax * ax + ay * ay);
            double lb = Math.Sqrt(bx * bx + by * by);
            if (la > 1e-6 && lb > 1e-6 && (ax * bx + ay * by) / (la * lb) < Cos35)
            {
                cuts.Add(i);
            }
        }

        cuts.Add(count - 1);

        var edges = new List<(double A, double B)>(cuts.Count - 1);
        bool anyShortEdge = false;
        for (int k = 1; k < cuts.Count; k++)
        {
            double ea = cum[cuts[k - 1]];
            double eb = cum[cuts[k]];
            edges.Add((ea, eb));
            if (eb - ea < on + gap)
            {
                anyShortEdge = true;
            }
        }

        if (edges.Count < 2 || anyShortEdge)
        {
            // Single continuous distribution over the full path
            if (isDot)
            {
                int k = Math.Max(1, JsRound(totalLen / gap));
                int limit = closed ? k : k + 1;
                for (int i = 0; i < limit; i++)
                {
                    EmitDot(totalLen * i / k);
                }

                return;
            }

            double per = on + gap;
            int countDash = closed
                ? Math.Max(2, JsRound(totalLen / per))
                : Math.Max(1, JsRound((totalLen - on) / per));
            double f = totalLen / (closed ? countDash * per : countDash * per + on);
            int dashLimit = closed ? countDash : countDash + 1;
            for (int i = 0; i < dashLimit; i++)
            {
                double s = i * per * f;
                EmitDash(s, Math.Min(totalLen, s + on * f));
            }

            return;
        }

        // Exact polygon: distribute per edge with dots right on corners or half-dash L-angles at corners
        for (int k = 0; k < edges.Count; k++)
        {
            (double a, double b) = edges[k];
            double len = b - a;
            bool last = k == edges.Count - 1;

            if (isDot)
            {
                int m = Math.Max(1, JsRound(len / gap));
                int startIdx = k > 0 ? 1 : 0;
                for (int i = startIdx; i <= m; i++)
                {
                    if (!(closed && last && i == m))
                    {
                        EmitDot(a + len * i / m);
                    }
                }

                continue;
            }

            double d0 = (k > 0 || closed) ? on * 0.5 : on;
            double d1 = (!last || closed) ? on * 0.5 : on;
            int mDash = Math.Max(1, JsRound((len - d0 - d1 + on) / (on + gap)));
            double f = len / (d0 + d1 - on + mDash * (on + gap));
            double o = on * f;
            double g = gap * f;

            EmitDash(a, a + d0 * f);
            for (int i = 1; i <= mDash; i++)
            {
                double s = a + d0 * f + i * g + (i - 1) * o;
                EmitDash(s, i < mDash ? s + o : b);
            }
        }
    }

    private static void AddFilledPolygonRange(
        CanvasPathBuilder pb,
        IReadOnlyList<StrokePoint> pts,
        int a,
        int b)
    {
        double area = 0.0;
        for (int i = a; i <= b; i++)
        {
            int j = i == b ? a : i + 1;
            area += (double)pts[i].X * pts[j].Y - (double)pts[j].X * pts[i].Y;
        }

        int count = b - a + 1;
        if (area >= 0.0)
        {
            pb.BeginFigure(pts[a].X, pts[a].Y);
            for (int k = 1; k < count; k++)
            {
                StrokePoint p = pts[a + k];
                pb.AddLine(p.X, p.Y);
            }
        }
        else
        {
            pb.BeginFigure(pts[b].X, pts[b].Y);
            for (int k = 1; k < count; k++)
            {
                StrokePoint p = pts[b - k];
                pb.AddLine(p.X, p.Y);
            }
        }

        pb.EndFigure(CanvasFigureLoop.Closed);
    }

    private static void AddCircleFigure(CanvasPathBuilder pb, float cx, float cy, float r)
    {
        if (r < 0.05f)
        {
            r = 0.05f;
        }

        // Two 180° clockwise arcs produce positive signed area in y-down Direct2D coordinates
        pb.BeginFigure(cx + r, cy);
        pb.AddArc(new Vector2(cx - r, cy), r, r, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        pb.AddArc(new Vector2(cx + r, cy), r, r, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
        pb.EndFigure(CanvasFigureLoop.Closed);
    }

    private static void AddTriangleFigure(
        CanvasPathBuilder pb,
        float cx,
        float cy,
        float ax,
        float ay,
        float bx,
        float by)
    {
        float cross = (ax - cx) * (by - cy) - (ay - cy) * (bx - cx);
        if (MathF.Abs(cross) < 1e-6f)
        {
            return;
        }

        if (cross < 0f)
        {
            (ax, bx) = (bx, ax);
            (ay, by) = (by, ay);
        }

        pb.BeginFigure(cx, cy);
        pb.AddLine(ax, ay);
        pb.AddLine(bx, by);
        pb.EndFigure(CanvasFigureLoop.Closed);
    }

    private static float Distance(StrokePoint a, StrokePoint b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    /// <summary>Matches JavaScript <c>Math.round(x)</c> (rounds half toward +∞).</summary>
    private static int JsRound(double value) => (int)Math.Floor(value + 0.5);
}
