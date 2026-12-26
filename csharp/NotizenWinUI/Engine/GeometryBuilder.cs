using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Builds and draws GPU-cached Win2D Direct2D geometries for variable-width pen strokes,
/// flat-cap quadratic-smoothed highlighters, geometric shapes (including spearhead arrows),
/// and provides fast world-space hit testing for the eraser tool.
/// </summary>
public static class GeometryBuilder
{
    private const float HeadW = 0.42f;
    private const float HeadN = 0.12f;
    private const int HeadSeg = 4;
    private const float ShapePressure = 0.5f;
    private const int EllipseSegments = 64;

    private static readonly float Cos20 = MathF.Cos(20f * MathF.PI / 180f);
    private static readonly float SoftMagnetRad = 4f * MathF.PI / 180f;
    private static readonly CanvasStrokeStyle s_hlStyle = CreateHighlighterStrokeStyle();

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

    public static float RadiusAt(float pressure, float width, bool isHighlighter)
        => width * 0.5f * (isHighlighter ? 1f : (0.45f + Math.Clamp(pressure, 0.05f, 1f) * 1.1f));

    public static CanvasGeometry? BuildPenGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width)
    {
        if (points == null || points.Count == 0)
        {
            return null;
        }

        if (points.Count == 1)
        {
            float r = MathF.Max(0.1f, RadiusAt(points[0].Pressure, width, isHighlighter: false));
            return CanvasGeometry.CreateCircle(creator, points[0].X, points[0].Y, r);
        }

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        bool hasPrev = false;
        float prevUx = 0f;
        float prevUy = 0f;

        for (int i = 1; i < points.Count; i++)
        {
            StrokePoint p0 = points[i - 1];
            StrokePoint p1 = points[i];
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
            float r0 = MathF.Max(0.1f, RadiusAt(p0.Pressure, width, isHighlighter: false));
            float r1 = MathF.Max(0.1f, RadiusAt(p1.Pressure, width, isHighlighter: false));

            // Oriented quad with positive signed area (clockwise in y-down Direct2D coordinates)
            pb.BeginFigure(p0.X + nx * r0, p0.Y + ny * r0);
            pb.AddLine(p0.X - nx * r0, p0.Y - ny * r0);
            pb.AddLine(p1.X - nx * r1, p1.Y - ny * r1);
            pb.AddLine(p1.X + nx * r1, p1.Y + ny * r1);
            pb.EndFigure(CanvasFigureLoop.Closed);

            if (hasPrev)
            {
                float dot = prevUx * ux + prevUy * uy;
                if (dot < Cos20)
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

        AddCircleFigure(pb, points[0].X, points[0].Y, MathF.Max(0.1f, RadiusAt(points[0].Pressure, width, isHighlighter: false)));
        if (hasPrev)
        {
            StrokePoint last = points[^1];
            AddCircleFigure(pb, last.X, last.Y, MathF.Max(0.1f, RadiusAt(last.Pressure, width, isHighlighter: false)));
        }

        return CanvasGeometry.CreatePath(pb);
    }

    public static CanvasGeometry? BuildHighlighterGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width)
    {
        if (points == null || points.Count == 0)
        {
            return null;
        }

        int n = points.Count;
        float len = OneEuroStrokeFilter.ComputePathLength(points);

        using var pb = new CanvasPathBuilder(creator);

        // Tiny tap: horizontal segment of length `width` so Flat cap draws a crisp square
        if (!(len >= 0.5f))
        {
            float halfW = MathF.Max(width * 0.5f, 0.5f);
            pb.BeginFigure(points[0].X - halfW, points[0].Y, CanvasFigureFill.DoesNotAffectFills);
            pb.AddLine(points[0].X + halfW, points[0].Y);
            pb.EndFigure(CanvasFigureLoop.Open);
            return CanvasGeometry.CreatePath(pb);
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
        return CanvasGeometry.CreatePath(pb);
    }

    public static CanvasGeometry? BuildFilledPolygonsGeometry(
        ICanvasResourceCreator creator,
        IReadOnlyList<List<Vector2>> polygons)
    {
        if (polygons == null || polygons.Count == 0)
        {
            return null;
        }

        using var pb = new CanvasPathBuilder(creator);
        pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

        bool any = false;
        for (int p = 0; p < polygons.Count; p++)
        {
            List<Vector2>? poly = polygons[p];
            if (poly == null || poly.Count < 3)
            {
                continue;
            }

            int m = poly.Count;
            double signedArea = 0.0;
            for (int i = 0; i < m; i++)
            {
                int j = (i + 1) % m;
                signedArea += (double)poly[i].X * poly[j].Y - (double)poly[j].X * poly[i].Y;
            }

            if (signedArea >= 0.0)
            {
                pb.BeginFigure(poly[0].X, poly[0].Y);
                for (int i = 1; i < m; i++)
                {
                    pb.AddLine(poly[i].X, poly[i].Y);
                }
            }
            else
            {
                pb.BeginFigure(poly[m - 1].X, poly[m - 1].Y);
                for (int i = m - 2; i >= 0; i--)
                {
                    pb.AddLine(poly[i].X, poly[i].Y);
                }
            }

            pb.EndFigure(CanvasFigureLoop.Closed);
            any = true;
        }

        return any ? CanvasGeometry.CreatePath(pb) : null;
    }

    public static void EnsureGeometry(ICanvasResourceCreator creator, StrokeItem stroke)
    {
        ICanvasResourceCreator device = creator.Device ?? creator;
        if ((stroke.CachedGeometry != null || stroke.CachedFillGeometry != null)
            && (ReferenceEquals(stroke.CachedCreator, device)
                || ReferenceEquals(stroke.CachedCreator, creator)
                || Equals(stroke.CachedCreator, device)))
        {
            return;
        }

        stroke.DisposeGeometry();

        stroke.CachedGeometry = stroke.IsHighlighter
            ? BuildHighlighterGeometry(device, stroke.Points, stroke.Width)
            : BuildPenGeometry(device, stroke.Points, stroke.Width);

        if (stroke.FilledPolygons is { Count: > 0 })
        {
            stroke.CachedFillGeometry = BuildFilledPolygonsGeometry(device, stroke.FilledPolygons);
        }

        stroke.CachedCreator = device;
    }

    public static void DrawStroke(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem stroke,
        bool darkMode,
        float? alphaOverride = null)
    {
        EnsureGeometry(creator, stroke);

        Color baseColor = AppPalette.ResolveColor(stroke.ColorKey, darkMode);
        float alpha = alphaOverride ?? (stroke.IsHighlighter
            ? AppPalette.HighlighterEffectiveAlpha(darkMode, stroke.Opacity)
            : stroke.Opacity);
        Color color = WithAlpha(baseColor, alpha);

        if (stroke.IsHighlighter)
        {
            if (stroke.CachedGeometry != null)
            {
                ds.DrawGeometry(stroke.CachedGeometry, color, stroke.Width, s_hlStyle);
            }
        }
        else
        {
            if (stroke.CachedGeometry != null)
            {
                ds.FillGeometry(stroke.CachedGeometry, color);
            }

            if (stroke.CachedFillGeometry != null)
            {
                ds.FillGeometry(stroke.CachedFillGeometry, color);
            }
        }
    }

    public static void DrawLivePoints(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        string colorKey,
        float width,
        float opacity,
        bool isHighlighter,
        bool darkMode)
    {
        if (points == null || points.Count == 0)
        {
            return;
        }

        Color baseColor = AppPalette.ResolveColor(colorKey, darkMode);
        float alpha = isHighlighter
            ? AppPalette.HighlighterEffectiveAlpha(darkMode, opacity)
            : opacity;
        Color color = WithAlpha(baseColor, alpha);

        ICanvasResourceCreator device = creator.Device ?? creator;
        using CanvasGeometry? geo = isHighlighter
            ? BuildHighlighterGeometry(device, points, width)
            : BuildPenGeometry(device, points, width);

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

    public static StrokeItem BuildShapeStroke(
        ShapeKind kind,
        Vector2 a,
        Vector2 b,
        string colorKey,
        float width,
        float opacity,
        bool constrainShift,
        bool snapToGrid,
        PaperConfig paper)
    {
        float step = paper.SnapStep;
        float ax = snapToGrid && step > 0f ? SnapToStep(a.X, step) : a.X;
        float ay = snapToGrid && step > 0f ? SnapToStep(a.Y, step) : a.Y;
        float bx = b.X;
        float by = b.Y;

        bool isLineShape = kind is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.Arrow2;
        if (isLineShape)
        {
            float dx = bx - ax;
            float dy = by - ay;
            float ang = MathF.Atan2(dy, dx);

            if (constrainShift)
            {
                float q = MathF.Round(ang / (MathF.PI / 4f)) * (MathF.PI / 4f);
                (float ux, float uy) = CleanUnit(q);
                float projLen = MathF.Max(0f, dx * ux + dy * uy);
                if (snapToGrid && step > 0f)
                {
                    int k45 = (int)MathF.Round(q / (MathF.PI / 4f));
                    float st = (k45 & 1) != 0 ? step * MathF.Sqrt(2f) : step;
                    projLen = MathF.Round(projLen / st) * st;
                }

                bx = ax + projLen * ux;
                by = ay + projLen * uy;
                if (snapToGrid && step > 0f)
                {
                    bx = SnapToStep(bx, step);
                    by = SnapToStep(by, step);
                }
            }
            else if (snapToGrid && step > 0f)
            {
                bx = SnapToStep(bx, step);
                by = SnapToStep(by, step);
            }
            else
            {
                float q = MathF.Round(ang / (MathF.PI / 4f)) * (MathF.PI / 4f);
                if (MathF.Abs(ang - q) < SoftMagnetRad)
                {
                    float len = MathF.Sqrt(dx * dx + dy * dy);
                    (float ux, float uy) = CleanUnit(q);
                    bx = ax + len * ux;
                    by = ay + len * uy;
                }
            }
        }
        else
        {
            if (snapToGrid && step > 0f)
            {
                bx = SnapToStep(bx, step);
                by = SnapToStep(by, step);
            }

            if (constrainShift)
            {
                float dx = bx - ax;
                float dy = by - ay;
                float sx = dx < 0f ? -1f : 1f;
                float sy = dy < 0f ? -1f : 1f;
                float side = MathF.Max(MathF.Abs(dx), MathF.Abs(dy));
                bx = ax + sx * side;
                by = ay + sy * side;
            }
        }

        var stroke = new StrokeItem
        {
            ColorKey = colorKey,
            Width = width,
            Opacity = opacity,
            IsHighlighter = false,
            Shape = kind
        };

        float totalDx = bx - ax;
        float totalDy = by - ay;
        float totalLen = MathF.Sqrt(totalDx * totalDx + totalDy * totalDy);

        if (totalLen < 1e-4f)
        {
            stroke.Points.Add(new StrokePoint(ax, ay, ShapePressure));
            stroke.RecomputeBounds();
            return stroke;
        }

        switch (kind)
        {
            case ShapeKind.Line:
                stroke.Points.Add(new StrokePoint(ax, ay, ShapePressure));
                stroke.Points.Add(new StrokePoint(bx, by, ShapePressure));
                break;

            case ShapeKind.Arrow:
            {
                float ux = totalDx / totalLen;
                float uy = totalDy / totalLen;
                float headLen = MathF.Min(totalLen * 0.4f, 10f + width * 4f);
                float notchDist = headLen * (1f - HeadN);
                float notchX = bx - ux * notchDist;
                float notchY = by - uy * notchDist;

                stroke.Points.Add(new StrokePoint(ax, ay, ShapePressure));
                stroke.Points.Add(new StrokePoint(notchX, notchY, ShapePressure));
                stroke.FilledPolygons = new List<List<Vector2>>(1)
                {
                    BuildSpearheadPolygon(bx, by, ux, uy, headLen)
                };
                break;
            }

            case ShapeKind.Arrow2:
            {
                float ux = totalDx / totalLen;
                float uy = totalDy / totalLen;
                float headLen = MathF.Min(totalLen * 0.3f, 10f + width * 4f);
                float notchDist = headLen * (1f - HeadN);
                float notchAx = ax + ux * notchDist;
                float notchAy = ay + uy * notchDist;
                float notchBx = bx - ux * notchDist;
                float notchBy = by - uy * notchDist;

                stroke.Points.Add(new StrokePoint(notchAx, notchAy, ShapePressure));
                stroke.Points.Add(new StrokePoint(notchBx, notchBy, ShapePressure));
                stroke.FilledPolygons = new List<List<Vector2>>(2)
                {
                    BuildSpearheadPolygon(ax, ay, -ux, -uy, headLen),
                    BuildSpearheadPolygon(bx, by, ux, uy, headLen)
                };
                break;
            }

            case ShapeKind.Rect:
                stroke.Points.Add(new StrokePoint(ax, ay, ShapePressure));
                stroke.Points.Add(new StrokePoint(bx, ay, ShapePressure));
                stroke.Points.Add(new StrokePoint(bx, by, ShapePressure));
                stroke.Points.Add(new StrokePoint(ax, by, ShapePressure));
                stroke.Points.Add(new StrokePoint(ax, ay, ShapePressure));
                break;

            case ShapeKind.Ellipse:
            {
                float x0 = MathF.Min(ax, bx);
                float x1 = MathF.Max(ax, bx);
                float y0 = MathF.Min(ay, by);
                float y1 = MathF.Max(ay, by);
                float cx = (x0 + x1) * 0.5f;
                float cy = (y0 + y1) * 0.5f;
                float rx = (x1 - x0) * 0.5f;
                float ry = (y1 - y0) * 0.5f;

                stroke.Points.Capacity = EllipseSegments + 1;
                for (int i = 0; i <= EllipseSegments; i++)
                {
                    float t = (i % EllipseSegments) * (2f * MathF.PI / EllipseSegments);
                    stroke.Points.Add(new StrokePoint(
                        cx + rx * MathF.Cos(t),
                        cy + ry * MathF.Sin(t),
                        ShapePressure));
                }
                break;
            }

            case ShapeKind.Tri:
            {
                float x0 = MathF.Min(ax, bx);
                float x1 = MathF.Max(ax, bx);
                float y0 = MathF.Min(ay, by);
                float y1 = MathF.Max(ay, by);
                float cx = (x0 + x1) * 0.5f;

                stroke.Points.Add(new StrokePoint(cx, y0, ShapePressure));
                stroke.Points.Add(new StrokePoint(x1, y1, ShapePressure));
                stroke.Points.Add(new StrokePoint(x0, y1, ShapePressure));
                stroke.Points.Add(new StrokePoint(cx, y0, ShapePressure));
                break;
            }

            case ShapeKind.Diamond:
            {
                float x0 = MathF.Min(ax, bx);
                float x1 = MathF.Max(ax, bx);
                float y0 = MathF.Min(ay, by);
                float y1 = MathF.Max(ay, by);
                float cx = (x0 + x1) * 0.5f;
                float cy = (y0 + y1) * 0.5f;

                stroke.Points.Add(new StrokePoint(cx, y0, ShapePressure));
                stroke.Points.Add(new StrokePoint(x1, cy, ShapePressure));
                stroke.Points.Add(new StrokePoint(cx, y1, ShapePressure));
                stroke.Points.Add(new StrokePoint(x0, cy, ShapePressure));
                stroke.Points.Add(new StrokePoint(cx, y0, ShapePressure));
                break;
            }
        }

        stroke.RecomputeBounds();
        return stroke;
    }

    public static bool HitTestStroke(StrokeItem stroke, Vector2 worldPt, float eraserRadius)
    {
        if (stroke.Bounds.IsEmpty)
        {
            stroke.RecomputeBounds();
            if (stroke.Bounds.IsEmpty)
            {
                return false;
            }
        }

        if (!stroke.Bounds.Expand(eraserRadius).Contains(worldPt.X, worldPt.Y))
        {
            return false;
        }

        float hitDist = eraserRadius + stroke.Width * 0.5f;
        float hitDistSq = hitDist * hitDist;

        List<StrokePoint> pts = stroke.Points;
        if (pts.Count == 1)
        {
            float dx = worldPt.X - pts[0].X;
            float dy = worldPt.Y - pts[0].Y;
            if (dx * dx + dy * dy <= hitDistSq)
            {
                return true;
            }
        }
        else if (pts.Count >= 2)
        {
            for (int i = 1; i < pts.Count; i++)
            {
                var p0 = new Vector2(pts[i - 1].X, pts[i - 1].Y);
                var p1 = new Vector2(pts[i].X, pts[i].Y);
                if (DistanceToSegmentSquared(worldPt, p0, p1) <= hitDistSq)
                {
                    return true;
                }
            }
        }

        if (stroke.FilledPolygons is { Count: > 0 })
        {
            float edgeDistSq = eraserRadius * eraserRadius;
            for (int p = 0; p < stroke.FilledPolygons.Count; p++)
            {
                List<Vector2>? poly = stroke.FilledPolygons[p];
                if (poly == null || poly.Count < 3)
                {
                    continue;
                }

                if (PointInPolygon(worldPt, poly))
                {
                    return true;
                }

                if (eraserRadius > 0f)
                {
                    int m = poly.Count;
                    for (int i = 0, j = m - 1; i < m; j = i++)
                    {
                        if (DistanceToSegmentSquared(worldPt, poly[j], poly[i]) <= edgeDistSq)
                        {
                            return true;
                        }
                    }
                }
            }
        }

        return false;
    }

    private static List<Vector2> BuildSpearheadPolygon(float tipX, float tipY, float ux, float uy, float headLen)
    {
        float nx = -uy;
        float ny = ux;
        float halfW = headLen * HeadW;
        float notchDepth = headLen * HeadN;

        var poly = new List<Vector2>(HeadSeg * 2 + 2);

        Vector2 RearEdgeAt(float t)
        {
            float s = 1f - t;
            float back = (s * s + t * t) * headLen + 2f * s * t * (headLen - 2f * notchDepth);
            float side = (s * s - t * t) * halfW;
            return new Vector2(
                tipX - ux * back + nx * side,
                tipY - uy * back + ny * side);
        }

        // Curved rear edge from notch (t = 0.5) to first corner (t = 0)
        for (int k = 0; k <= HeadSeg; k++)
        {
            poly.Add(RearEdgeAt(0.5f - 0.5f * k / HeadSeg));
        }

        // Spearhead tip
        poly.Add(new Vector2(tipX, tipY));

        // Curved rear edge from second corner (t = 1) back toward notch (stop before duplicating t = 0.5)
        for (int k = 0; k < HeadSeg; k++)
        {
            poly.Add(RearEdgeAt(1f - 0.5f * k / HeadSeg));
        }

        return poly;
    }

    private static void AddCircleFigure(CanvasPathBuilder pb, float cx, float cy, float r)
    {
        if (r < 0.05f)
        {
            r = 0.05f;
        }

        // Two 180° clockwise arcs produce positive signed area in y-down coordinates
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

    private static Color WithAlpha(Color color, float alpha)
    {
        float clamped = Math.Clamp(alpha, 0f, 1f);
        byte a = (byte)Math.Clamp((int)MathF.Round(color.A * clamped), 0, 255);
        return Color.FromArgb(a, color.R, color.G, color.B);
    }

    private static float Distance(StrokePoint a, StrokePoint b)
    {
        float dx = a.X - b.X;
        float dy = a.Y - b.Y;
        return MathF.Sqrt(dx * dx + dy * dy);
    }

    private static float SnapToStep(float value, float step)
        => MathF.Round(value / step) * step;

    private static (float Ux, float Uy) CleanUnit(float angleRad)
    {
        float ux = MathF.Cos(angleRad);
        float uy = MathF.Sin(angleRad);
        if (MathF.Abs(ux) < 1e-6f) ux = 0f;
        if (MathF.Abs(uy) < 1e-6f) uy = 0f;
        return (ux, uy);
    }

    private static float DistanceToSegmentSquared(Vector2 p, Vector2 a, Vector2 b)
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

    private static bool PointInPolygon(Vector2 pt, IReadOnlyList<Vector2> poly)
    {
        int count = poly.Count;
        if (count < 3)
        {
            return false;
        }

        bool inside = false;
        for (int i = 0, j = count - 1; i < count; j = i++)
        {
            Vector2 pi = poly[i];
            Vector2 pj = poly[j];
            bool intersects = ((pi.Y > pt.Y) != (pj.Y > pt.Y))
                && (pt.X < (pj.X - pi.X) * (pt.Y - pi.Y) / (pj.Y - pi.Y) + pi.X);
            if (intersects)
            {
                inside = !inside;
            }
        }

        return inside;
    }
}
