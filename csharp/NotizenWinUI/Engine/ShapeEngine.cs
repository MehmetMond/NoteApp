using System.Numerics;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Deterministic 32-bit xorshift PRNG bit-for-bit identical to <c>seeded(seed)</c> in <c>app.js</c> line 2110.
/// </summary>
public struct SeededRng
{
    private uint _state;

    public SeededRng(uint seed)
    {
        _state = seed == 0u ? 1u : seed;
    }

    public double NextDouble()
    {
        uint x = _state;
        x ^= x << 13;
        x ^= x >> 17;
        x ^= x << 5;
        _state = x;
        return x / 4294967296.0;
    }

    public float NextFloat() => (float)NextDouble();
}

/// <summary>
/// Intermediate 2D polyline with optional filled polygon index ranges (<c>fl</c>, e.g. arrow spearheads).
/// </summary>
public sealed class ShapePolyline
{
    public List<Vector2> Points { get; }
    public List<PointRange>? FilledRanges { get; set; }

    public ShapePolyline(List<Vector2> points, List<PointRange>? filledRanges = null)
    {
        Points = points;
        FilledRanges = filledRanges;
    }
}

/// <summary>
/// Side handle positions on the bounding box of a basic box shape (<c>boxHandles</c> / <c>boxGrips</c>).
/// </summary>
public readonly record struct BoxHandlePositions(
    Vector2 Left,
    Vector2 Right,
    Vector2 Top,
    Vector2 Bottom)
{
    public Vector2 Get(EditHandleKind kind) => kind switch
    {
        EditHandleKind.BoxLeft => Left,
        EditHandleKind.BoxRight => Right,
        EditHandleKind.BoxTop => Top,
        EditHandleKind.BoxBottom => Bottom,
        _ => Vector2.Zero
    };
}

/// <summary>
/// Optional property overrides for <see cref="ShapeEngine.Reshape"/>.
/// Set <see cref="HasBendMidpoint"/> to <c>true</c> and <see cref="BendMidpoint"/> to <c>null</c>
/// to snap a curved line/arrow back to straight.
/// </summary>
public sealed class ShapeReshapeOverrides
{
    public string? ColorKey { get; init; }
    public float? Width { get; init; }
    public bool HasCustomOpacity { get; init; }
    public float? CustomOpacity { get; init; }
    public StrokeDashStyle? DashStyle { get; init; }
    public bool? Rounded { get; init; }
    public ShapeSloppiness? Sloppiness { get; init; }
    public ShapeFillStyle? FillStyle { get; init; }
    public Vector2? A { get; init; }
    public Vector2? B { get; init; }
    public bool HasBendMidpoint { get; init; }
    public Vector2? BendMidpoint { get; init; }
}

/// <summary>
/// 1:1 port of NoteApp v1.6.4 basic shapes, Excalidraw styles (dashed/dotted, rounded corners,
/// hand-drawn &amp; sketchy double-pass, interior fills), line/arrow bending, box width/height handles,
/// and lossless <see cref="Reshape"/> (<c>app.js</c> lines 2094–2630).
/// </summary>
public static class ShapeEngine
{
    public const float ShapePressure = 0.5f;
    public const float HeadWidthRatio = 0.42f;
    public const float HeadNotchRatio = 0.12f;
    public const int HeadSegments = 4;
    public const float MinDragScreenDip = 6f;
    public const float LineHandleHitDip = 11f;
    public const float BoxHandleHitDip = 9f;
    public const float StraightSnapMidDip = 6f;

    private const float SoftMagnetRad = 4f * MathF.PI / 180f;
    private const float SquareMagnetTolerance = 0.08f;

    /// <summary>Generates a non-zero random 32-bit unsigned seed for a newly drawn shape.</summary>
    public static uint NextRandomSeed()
    {
        uint seed = unchecked((uint)Random.Shared.NextInt64(0, 4294967296L));
        return seed == 0u ? 1u : seed;
    }

    /// <summary>Spearhead length capped by line length fraction and width (<c>headSize</c> in <c>app.js</c>).</summary>
    public static float HeadSize(float length, float width, float fraction)
        => MathF.Min(length * fraction, 10f + width * 4f);

    /// <summary>Returns true if the drag distance in screen DIPs is below the minimum creation threshold (6 px).</summary>
    public static bool IsDragTooSmall(Vector2 startWorld, Vector2 endWorld, float zoom)
        => Vector2.Distance(endWorld, startWorld) * zoom < MinDragScreenDip;

    /// <summary>
    /// Computes constrained/snapped shape endpoints matching <c>shapeEnds(a)</c> in <c>app.js</c> lines 2575–2607.
    /// Supports Shift 15° line steps, Shift square/circle/equilateral-triangle constraints,
    /// soft 4° line magnet, soft 8% square magnet (rect/ellipse/diamond only), and grid snapping.
    /// </summary>
    public static (Vector2 A, Vector2 B) ComputeShapeEndpoints(
        ShapeKind kind,
        Vector2 a0,
        Vector2 b0,
        bool shift,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel)
    {
        float g = GridSnap.SnapStep(tileZoomLevel, paper.Pattern);
        float ax = snapToGrid ? GridSnap.SnapX(paper, tileZoomLevel, a0.X) : a0.X;
        float ay = snapToGrid ? GridSnap.SnapY(paper, tileZoomLevel, a0.Y) : a0.Y;
        float bx = b0.X;
        float by = b0.Y;

        if (kind.IsLine())
        {
            float dx = bx - ax;
            float dy = by - ay;
            float ang = MathF.Atan2(dy, dx);

            if (shift)
            {
                // 15° increments (PI / 12)
                double q = JsRound(ang / (Math.PI / 12.0)) * (Math.PI / 12.0);
                (double ux, double uy) = CleanUnit(q);
                int k45 = JsRound(q / (Math.PI / 4.0));
                bool on45 = Math.Abs(q - k45 * (Math.PI / 4.0)) < 1e-9;

                double length = Math.Max(0.0, dx * ux + dy * uy);
                if (snapToGrid)
                {
                    double st = on45 && (k45 & 1) != 0 ? g * Math.Sqrt(2.0) : g;
                    length = JsRound(length / st) * st;
                }

                bx = (float)(ax + length * ux);
                by = (float)(ay + length * uy);
                if (snapToGrid && on45)
                {
                    bx = GridSnap.SnapX(paper, tileZoomLevel, bx);
                    by = GridSnap.SnapY(paper, tileZoomLevel, by);
                }
            }
            else if (snapToGrid)
            {
                bx = GridSnap.SnapX(paper, tileZoomLevel, bx);
                by = GridSnap.SnapY(paper, tileZoomLevel, by);
            }
            else
            {
                // Soft 4° magnetic alignment to horizontal, vertical, or 45° diagonal
                double q = JsRound(ang / (Math.PI / 4.0)) * (Math.PI / 4.0);
                if (Math.Abs(ang - q) < SoftMagnetRad)
                {
                    double length = Math.Sqrt((double)dx * dx + (double)dy * dy);
                    (double ux, double uy) = CleanUnit(q);
                    bx = (float)(ax + length * ux);
                    by = (float)(ay + length * uy);
                }
            }

            return (new Vector2(ax, ay), new Vector2(bx, by));
        }

        if (snapToGrid)
        {
            bx = GridSnap.SnapX(paper, tileZoomLevel, bx);
            by = GridSnap.SnapY(paper, tileZoomLevel, by);
        }

        float bdx = bx - ax;
        float bdy = by - ay;
        float sx = bdx < 0f ? -1f : 1f;
        float sy = bdy < 0f ? -1f : 1f;
        float adx = MathF.Abs(bdx);
        float ady = MathF.Abs(bdy);

        if (shift && kind == ShapeKind.Tri)
        {
            // Equilateral triangle
            float sqrt3 = MathF.Sqrt(3f);
            float side = MathF.Max(adx, ady * 2f / sqrt3);
            if (snapToGrid)
            {
                side = MathF.Max(g, JsRound(side / g) * g);
            }

            bdx = sx * side;
            bdy = sy * side * sqrt3 * 0.5f;
        }
        else if (shift
            || (kind.HasSquareMagnet()
                && adx > 0f
                && ady > 0f
                && MathF.Abs(adx - ady) <= SquareMagnetTolerance * MathF.Max(adx, ady)))
        {
            float side = MathF.Max(adx, ady);
            bdx = sx * side;
            bdy = sy * side;
        }

        return (new Vector2(ax, ay), new Vector2(ax + bdx, ay + bdy));
    }

    /// <summary>
    /// Appends the 11-point curved-rear spearhead polygon at <c>(tipX, tipY)</c> pointing along unit vector <c>(ux, uy)</c>
    /// (<c>headPts</c> in <c>app.js</c> lines 2461–2470). Returns its inclusive point index range <c>[Start, End]</c>.
    /// </summary>
    public static PointRange AppendHeadPoints(
        List<Vector2> output,
        float tipX,
        float tipY,
        float ux,
        float uy,
        float headLength)
    {
        float nx = -uy;
        float ny = ux;
        float halfW = headLength * HeadWidthRatio;
        float notchDepth = headLength * HeadNotchRatio;
        int startIndex = output.Count;

        void PushRearAt(float t)
        {
            float s = 1f - t;
            float back = (s * s + t * t) * headLength + 2f * s * t * (headLength - 2f * notchDepth);
            float side = (s * s - t * t) * halfW;
            output.Add(new Vector2(
                tipX - ux * back + nx * side,
                tipY - uy * back + ny * side));
        }

        for (int k = 0; k <= HeadSegments; k++)
        {
            PushRearAt(0.5f - 0.5f * k / HeadSegments);
        }

        output.Add(new Vector2(tipX, tipY));

        for (int k = 0; k <= HeadSegments; k++)
        {
            PushRearAt(1f - 0.5f * k / HeadSegments);
        }

        return new PointRange(startIndex, output.Count - 1);
    }

    /// <summary>Single-headed arrow polyline from <c>(ax, ay)</c> to <c>(bx, by)</c> with filled spearhead.</summary>
    public static ShapePolyline BuildArrowLine(float ax, float ay, float bx, float by, float headLength)
    {
        float len = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        if (len < 1e-6f)
        {
            return new ShapePolyline([new Vector2(ax, ay)]);
        }

        float ux = (bx - ax) / len;
        float uy = (by - ay) / len;
        var pts = new List<Vector2>(12) { new(ax, ay) };
        PointRange head = AppendHeadPoints(pts, bx, by, ux, uy, headLength);
        return new ShapePolyline(pts, new List<PointRange>(1) { head });
    }

    /// <summary>Double-headed arrow polyline between <c>(ax, ay)</c> and <c>(bx, by)</c> with two filled spearheads.</summary>
    public static ShapePolyline BuildArrow2Line(float ax, float ay, float bx, float by, float headLength)
    {
        float len = MathF.Sqrt((bx - ax) * (bx - ax) + (by - ay) * (by - ay));
        if (len < 1e-6f)
        {
            return new ShapePolyline([new Vector2(ax, ay)]);
        }

        float ux = (bx - ax) / len;
        float uy = (by - ay) / len;
        var pts = new List<Vector2>(22);
        PointRange headA = AppendHeadPoints(pts, ax, ay, -ux, -uy, headLength);
        PointRange headB = AppendHeadPoints(pts, bx, by, ux, uy, headLength);
        return new ShapePolyline(pts, new List<PointRange>(2) { headA, headB });
    }

    /// <summary>
    /// Builds the exact unstyled polyline for any of the 8 basic geometric shapes (<c>shapeLines</c> in <c>app.js</c>).
    /// </summary>
    public static ShapePolyline? BuildBasicRawPolyline(ShapeKind kind, Vector2 a, Vector2 b, float width)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float len = MathF.Sqrt(dx * dx + dy * dy);
        if (len < 1e-6f)
        {
            return null;
        }

        if (kind == ShapeKind.Line)
        {
            return new ShapePolyline(new List<Vector2>(2) { a, b });
        }

        if (kind == ShapeKind.Arrow)
        {
            return BuildArrowLine(a.X, a.Y, b.X, b.Y, HeadSize(len, width, 0.4f));
        }

        if (kind == ShapeKind.Arrow2)
        {
            return BuildArrow2Line(a.X, a.Y, b.X, b.Y, HeadSize(len, width, 0.3f));
        }

        float x0 = MathF.Min(a.X, b.X);
        float x1 = MathF.Max(a.X, b.X);
        float y0 = MathF.Min(a.Y, b.Y);
        float y1 = MathF.Max(a.Y, b.Y);
        float cx = (x0 + x1) * 0.5f;
        float cy = (y0 + y1) * 0.5f;

        switch (kind)
        {
            case ShapeKind.Rect:
                return new ShapePolyline(new List<Vector2>(5)
                {
                    new(a.X, a.Y),
                    new(b.X, a.Y),
                    new(b.X, b.Y),
                    new(a.X, b.Y),
                    new(a.X, a.Y)
                });

            case ShapeKind.Tri:
                return new ShapePolyline(new List<Vector2>(4)
                {
                    new(cx, y0),
                    new(x1, y1),
                    new(x0, y1),
                    new(cx, y0)
                });

            case ShapeKind.RTri:
                return new ShapePolyline(new List<Vector2>(4)
                {
                    new(a.X, a.Y),
                    new(a.X, b.Y),
                    new(b.X, b.Y),
                    new(a.X, a.Y)
                });

            case ShapeKind.Diamond:
                return new ShapePolyline(new List<Vector2>(5)
                {
                    new(cx, y0),
                    new(x1, cy),
                    new(cx, y1),
                    new(x0, cy),
                    new(cx, y0)
                });

            case ShapeKind.Ellipse:
            {
                float rx = (x1 - x0) * 0.5f;
                float ry = (y1 - y0) * 0.5f;
                double per = Math.PI * (3.0 * (rx + ry) - Math.Sqrt((3.0 * rx + ry) * (rx + 3.0 * ry)));
                int n = Math.Clamp(JsRound(per / 16.0) * 4, 36, 240);
                var pts = new List<Vector2>(n + 1);
                for (int i = 0; i < n; i++)
                {
                    double t = (double)i / n * Math.PI * 2.0;
                    pts.Add(new Vector2(
                        (float)(cx + rx * Math.Cos(t)),
                        (float)(cy + ry * Math.Sin(t))));
                }

                pts.Add(pts[0]);
                return new ShapePolyline(pts);
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Rounds the corners of a closed polygon (first point == last point) with quadratic arcs of radius
    /// up to 45% of adjacent edges (<c>roundCorners</c> in <c>app.js</c> lines 2112–2124).
    /// </summary>
    public static List<Vector2> RoundCorners(IReadOnlyList<Vector2> closedPoly, float radius)
    {
        int n = closedPoly.Count - 1;
        if (n < 3)
        {
            return new List<Vector2>(closedPoly);
        }

        var output = new List<Vector2>(n * 9 + 1);
        for (int i = 0; i < n; i++)
        {
            Vector2 a = closedPoly[(i - 1 + n) % n];
            Vector2 b = closedPoly[i];
            Vector2 c = closedPoly[(i + 1) % n];

            float l1 = Vector2.Distance(b, a);
            float l2 = Vector2.Distance(c, b);
            if (l1 < 1e-6f || l2 < 1e-6f)
            {
                continue;
            }

            float rr = MathF.Min(radius, MathF.Min(l1 * 0.45f, l2 * 0.45f));
            Vector2 p1 = new(b.X + (a.X - b.X) / l1 * rr, b.Y + (a.Y - b.Y) / l1 * rr);
            Vector2 p2 = new(b.X + (c.X - b.X) / l2 * rr, b.Y + (c.Y - b.Y) / l2 * rr);

            for (int k = 0; k <= 8; k++)
            {
                float t = k / 8f;
                float s = 1f - t;
                output.Add(new Vector2(
                    s * s * p1.X + 2f * s * t * b.X + t * t * p2.X,
                    s * s * p1.Y + 2f * s * t * b.Y + t * t * p2.Y));
            }
        }

        if (output.Count > 0)
        {
            output.Add(output[0]);
        }

        return output;
    }

    /// <summary>
    /// Applies Excalidraw rounded-corners and hand-drawn/sketchy styling to a basic shape polyline
    /// (<c>styledLines</c> in <c>app.js</c> lines 2376–2384).
    /// </summary>
    public static ShapePolyline ApplyStyle(
        ShapeKind kind,
        ShapePolyline raw,
        bool rounded,
        ShapeSloppiness sloppiness,
        uint seed,
        float width,
        WorldRect box)
    {
        if (!kind.IsBasic() || (!rounded && sloppiness == ShapeSloppiness.Exact))
        {
            return raw;
        }

        var rng = new SeededRng(seed);
        ShapePolyline current = raw;
        bool smooth = kind == ShapeKind.Ellipse;

        if (rounded && kind.IsClosedPolygon())
        {
            float r = Math.Clamp(MathF.Min(box.Width, box.Height) * 0.16f, 3f, 26f);
            current = new ShapePolyline(RoundCorners(current.Points, r), current.FilledRanges);
            smooth = true;
        }

        if (sloppiness != ShapeSloppiness.Exact)
        {
            if (current.FilledRanges is { Count: > 0 })
            {
                current = RoughArrow(current, sloppiness, ref rng, width);
            }
            else if (smooth)
            {
                current = new ShapePolyline(RoughSmooth(current.Points, sloppiness, ref rng, width));
            }
            else
            {
                current = new ShapePolyline(RoughEdges(current.Points, sloppiness, ref rng, width));
            }
        }

        return current;
    }

    /// <summary>
    /// Builds a straight or bent line/arrow polyline matching <c>lineXY</c> &amp; <c>bentLine</c> in <c>app.js</c>.
    /// </summary>
    public static ShapePolyline? BuildLinePolyline(
        ShapeKind kind,
        Vector2 a,
        Vector2 b,
        Vector2? bendMidpoint,
        float width,
        ShapeSloppiness sloppiness,
        uint seed)
    {
        if (!bendMidpoint.HasValue)
        {
            ShapePolyline? raw = BuildBasicRawPolyline(kind, a, b, width);
            if (raw == null) return null;
            return ApplyStyle(kind, raw, rounded: false, sloppiness, seed, width, WorldRect.FromPoints(a.X, a.Y, b.X, b.Y));
        }

        return BuildBentLine(kind, a, b, bendMidpoint.Value, width, sloppiness, seed);
    }

    /// <summary>
    /// Quadratic curve from <paramref name="a"/> to <paramref name="b"/> passing through <paramref name="m"/>
    /// at t = 0.5, with arrowheads aligned to the curve tangent and optional hand-drawn/sketchy shaft
    /// (<c>bentLine</c> in <c>app.js</c> lines 2216–2240).
    /// </summary>
    public static ShapePolyline BuildBentLine(
        ShapeKind kind,
        Vector2 a,
        Vector2 b,
        Vector2 m,
        float width,
        ShapeSloppiness sloppiness,
        uint seed)
    {
        Vector2 c = new(2f * m.X - (a.X + b.X) * 0.5f, 2f * m.Y - (a.Y + b.Y) * 0.5f);

        Vector2 CurveAt(float t)
        {
            float q = 1f - t;
            return new Vector2(
                q * q * a.X + 2f * q * t * c.X + t * t * b.X,
                q * q * a.Y + 2f * q * t * c.Y + t * t * b.Y);
        }

        float approxLen = 0f;
        Vector2 prev = a;
        for (int i = 1; i <= 32; i++)
        {
            Vector2 cur = CurveAt(i / 32f);
            approxLen += Vector2.Distance(cur, prev);
            prev = cur;
        }

        int n = Math.Clamp(JsRound(approxLen / 5.0), 16, 160);
        var curvePts = new Vector2[n + 1];
        for (int i = 0; i <= n; i++)
        {
            curvePts[i] = CurveAt((float)i / n);
        }

        bool two = kind == ShapeKind.Arrow2;
        bool hasHead = kind == ShapeKind.Arrow || two;
        float headLen = hasHead ? HeadSize(approxLen, width, two ? 0.3f : 0.4f) : 0f;
        float back = headLen * (1f - HeadNotchRatio);

        int i0 = 0;
        int i1 = n;
        if (hasHead)
        {
            while (i1 > 1 && Vector2.Distance(curvePts[i1], b) < back)
            {
                i1--;
            }
        }

        if (two)
        {
            while (i0 < i1 - 1 && Vector2.Distance(curvePts[i0], a) < back)
            {
                i0++;
            }
        }

        static Vector2 UnitDir(Vector2 p, Vector2 q)
        {
            float dx = q.X - p.X;
            float dy = q.Y - p.Y;
            float l = MathF.Sqrt(dx * dx + dy * dy);
            return l > 0f ? new Vector2(dx / l, dy / l) : Vector2.Zero;
        }

        Vector2 uB = UnitDir(curvePts[i1], b);
        Vector2 uA = UnitDir(curvePts[i0], a);

        var shaft = new List<Vector2>(i1 - i0 + 1);
        for (int i = i0; i <= i1; i++)
        {
            shaft.Add(curvePts[i]);
        }

        List<Vector2>? secondPass = null;
        if (sloppiness != ShapeSloppiness.Exact)
        {
            var rng = new SeededRng(seed);
            (shaft, secondPass) = RoughShaft(shaft, sloppiness, ref rng, width, fixStart: two, fixEnd: hasHead);
        }

        var output = new List<Vector2>(shaft.Count + (secondPass?.Count ?? 0) + (two ? 22 : hasHead ? 11 : 0));
        if (!hasHead)
        {
            output.AddRange(shaft);
            if (secondPass != null) output.AddRange(secondPass);
            return new ShapePolyline(output);
        }

        var fl = new List<PointRange>(two ? 2 : 1);
        if (two)
        {
            fl.Add(AppendHeadPoints(output, a.X, a.Y, uA.X, uA.Y, headLen));
        }

        output.AddRange(shaft);
        fl.Add(AppendHeadPoints(output, b.X, b.Y, uB.X, uB.Y, headLen));
        if (secondPass != null)
        {
            output.AddRange(secondPass);
        }

        return new ShapePolyline(output, fl);
    }

    /// <summary>
    /// Creates a basic geometric shape <see cref="StrokeItem"/> from drag coordinates, applying constraints,
    /// grid snapping, Excalidraw styles, and storing <see cref="ShapeMeta"/> for lossless editing/restyling.
    /// </summary>
    public static StrokeItem? CreateBasicShape(
        ShapeKind kind,
        Vector2 startWorld,
        Vector2 endWorld,
        string colorKey,
        float width,
        float? customOpacity,
        ShapeStyle style,
        uint seed,
        bool shift,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel,
        string? id = null)
    {
        if (!kind.IsBasic())
        {
            throw new ArgumentException($"ShapeKind.{kind} is not a basic geometric shape.", nameof(kind));
        }

        (Vector2 a, Vector2 b) = ComputeShapeEndpoints(kind, startWorld, endWorld, shift, snapToGrid, paper, tileZoomLevel);
        return BuildBasicShapeFromEndpoints(kind, a, b, bendMidpoint: null, colorKey, width, customOpacity, style, seed, id);
    }

    /// <summary>
    /// Builds a basic geometric shape directly from already-computed world endpoints <paramref name="a"/> and <paramref name="b"/>.
    /// </summary>
    public static StrokeItem? BuildBasicShapeFromEndpoints(
        ShapeKind kind,
        Vector2 a,
        Vector2 b,
        Vector2? bendMidpoint,
        string colorKey,
        float width,
        float? customOpacity,
        ShapeStyle style,
        uint seed,
        string? id = null)
    {
        if (!kind.IsBasic())
        {
            return null;
        }

        uint effectiveSeed = seed == 0u ? 1u : seed;
        WorldRect box = WorldRect.FromPoints(a.X, a.Y, b.X, b.Y);
        ShapePolyline? poly;

        if (kind.IsLine())
        {
            poly = BuildLinePolyline(kind, a, b, bendMidpoint, width, style.Sloppiness, effectiveSeed);
        }
        else
        {
            ShapePolyline? raw = BuildBasicRawPolyline(kind, a, b, width);
            poly = raw != null
                ? ApplyStyle(kind, raw, style.Rounded, style.Sloppiness, effectiveSeed, width, box)
                : null;
        }

        if (poly == null || poly.Points.Count < 2)
        {
            return null;
        }

        var stroke = ToShapeStroke(poly, colorKey, width, customOpacity, kind, groupId: null, graph: null, id: id);
        stroke.DashStyle = style.DashStyle;
        stroke.FillStyle = kind.SupportsFill() ? style.FillStyle : ShapeFillStyle.None;
        stroke.ShapeMeta = new ShapeMeta
        {
            A = a,
            B = b,
            Rounded = style.Rounded,
            Sloppiness = style.Sloppiness,
            Seed = effectiveSeed,
            BendMidpoint = kind.IsLine() ? bendMidpoint : null
        };
        stroke.RecomputeBounds();
        return stroke;
    }

    /// <summary>
    /// Converts a <see cref="ShapePolyline"/> into a <see cref="StrokeItem"/> with constant pressure 0.5
    /// (<c>shapeStroke</c> in <c>app.js</c> line 2692).
    /// </summary>
    public static StrokeItem ToShapeStroke(
        ShapePolyline poly,
        string colorKey,
        float width,
        float? customOpacity,
        ShapeKind kind,
        string? groupId = null,
        GraphMeta? graph = null,
        string? id = null)
    {
        var pts = new List<StrokePoint>(poly.Points.Count);
        for (int i = 0; i < poly.Points.Count; i++)
        {
            Vector2 v = poly.Points[i];
            pts.Add(new StrokePoint(v.X, v.Y, ShapePressure));
        }

        var stroke = new StrokeItem
        {
            Id = id ?? IdGenerator.NewId(),
            Points = pts,
            ColorKey = colorKey,
            Width = width,
            CustomOpacity = customOpacity,
            IsHighlighter = false,
            Shape = kind,
            GroupId = groupId,
            Graph = graph?.Clone(),
            FilledRanges = poly.FilledRanges != null ? new List<PointRange>(poly.FilledRanges) : null
        };
        stroke.RecomputeBounds();
        return stroke;
    }

    /// <summary>
    /// Returns the <see cref="ShapeMeta"/> of a basic shape, inferring fallback metadata from points
    /// for legacy shapes saved without <c>sh</c> (<c>shOf</c> in <c>app.js</c> lines 2260–2271).
    /// </summary>
    public static ShapeMeta? GetShapeMeta(StrokeItem item)
    {
        if (item.ShapeMeta != null)
        {
            return item.ShapeMeta;
        }

        if (item.Shape is not { } kind || !kind.IsBasic())
        {
            return null;
        }

        List<StrokePoint> pts = item.Points;
        int n = pts.Count;
        if (n < 2)
        {
            return null;
        }

        static ShapeMeta? KeepIfLarge(Vector2 a, Vector2 b)
            => Vector2.Distance(a, b) > 4f
                ? new ShapeMeta { A = a, B = b, Rounded = false, Sloppiness = ShapeSloppiness.Exact, Seed = 1u }
                : null;

        if (kind.IsLine())
        {
            if (kind == ShapeKind.Line)
            {
                return KeepIfLarge(pts[0].Position, pts[n - 1].Position);
            }

            var shaft = GridSnap.ShaftOf(item);
            return shaft.HasValue
                ? KeepIfLarge(pts[shaft.Value.StartIndex].Position, pts[shaft.Value.EndIndex].Position)
                : null;
        }

        if ((kind == ShapeKind.Rect && n == 5) || (kind == ShapeKind.RTri && n == 4))
        {
            return KeepIfLarge(pts[0].Position, pts[2].Position);
        }

        WorldRect g = GridSnap.GeoBox([item]);
        return g.IsEmpty ? null : KeepIfLarge(new Vector2(g.Left, g.Top), new Vector2(g.Right, g.Bottom));
    }

    /// <summary>True if <paramref name="item"/> is an ungrouped basic shape supporting restyling and geometry edits.</summary>
    public static bool IsRestylable(CanvasItem? item)
        => item is StrokeItem s
           && s.Shape is { } k
           && k.IsBasic()
           && string.IsNullOrEmpty(s.GroupId)
           && !s.IsTape
           && !s.IsNoteMark
           && GetShapeMeta(s) != null;

    /// <summary>True if <paramref name="item"/> is a bendable line/arrow/double-arrow.</summary>
    public static bool IsBendable(CanvasItem? item)
        => item is StrokeItem s && IsRestylable(s) && s.Shape is { } k && k.IsLine();

    /// <summary>Current bend handle position of a line/arrow (midpoint of chord when straight).</summary>
    public static Vector2 GetBendPoint(StrokeItem item)
    {
        ShapeMeta? sh = GetShapeMeta(item);
        if (sh == null) return Vector2.Zero;
        return sh.BendMidpoint ?? (sh.A + sh.B) * 0.5f;
    }

    /// <summary>
    /// Recomputes a basic shape with modified style, color, width, bend midpoint, or endpoints while
    /// preserving its <see cref="CanvasItem.Id"/>, <see cref="CanvasItem.Order"/>, attachment, and RNG seed
    /// (<c>reshape</c> in <c>app.js</c> lines 2306–2323).
    /// </summary>
    public static StrokeItem? Reshape(StrokeItem item, ShapeReshapeOverrides overrides)
    {
        ShapeMeta? sh = GetShapeMeta(item);
        if (sh == null || item.Shape is not { } kind || !kind.IsBasic())
        {
            return null;
        }

        bool isLine = kind.IsLine();
        float w = overrides.Width ?? item.Width;
        string c = overrides.ColorKey ?? item.ColorKey;
        float? customOpacity = overrides.HasCustomOpacity ? overrides.CustomOpacity : item.CustomOpacity;
        ShapeSloppiness sl = overrides.Sloppiness ?? sh.Sloppiness;
        bool rnd = overrides.Rounded ?? sh.Rounded;
        uint seed = sh.Seed == 0u ? 1u : sh.Seed;
        Vector2 a = overrides.A ?? sh.A;
        Vector2 b = overrides.B ?? sh.B;
        StrokeDashStyle ds = overrides.DashStyle ?? item.DashStyle;
        ShapeFillStyle fs = overrides.FillStyle ?? item.FillStyle;
        Vector2? m = overrides.HasBendMidpoint ? overrides.BendMidpoint : sh.BendMidpoint;

        var style = new ShapeStyle
        {
            DashStyle = ds,
            Rounded = rnd,
            Sloppiness = sl,
            FillStyle = fs
        };

        StrokeItem? rebuilt = BuildBasicShapeFromEndpoints(kind, a, b, isLine ? m : null, c, w, customOpacity, style, seed, item.Id);
        if (rebuilt == null)
        {
            return null;
        }

        rebuilt.Order = item.Order;
        rebuilt.GroupId = item.GroupId;
        rebuilt.AttachedToId = item.AttachedToId;
        return rebuilt;
    }

    /// <summary>
    /// Applies <paramref name="overrides"/> to every restylable selected basic shape in <paramref name="items"/>,
    /// returning a new list suitable for a single atomic <see cref="DocumentState.Commit"/> step
    /// (<c>restyleSel</c> in <c>app.js</c> lines 2326–2332).
    /// </summary>
    public static List<CanvasItem> RestyleSelectedShapes(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        ShapeReshapeOverrides overrides,
        out bool changed)
    {
        changed = false;
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (selectedIds.Contains(it.Id) && it is StrokeItem s && IsRestylable(s))
            {
                StrokeItem? reshaped = Reshape(s, overrides);
                if (reshaped != null)
                {
                    changed = true;
                    next.Add(reshaped);
                    continue;
                }
            }

            next.Add(it);
        }

        return next;
    }

    // ---------- Edit Handles (Lines/Arrows & Box Side Handles) ----------

    /// <summary>
    /// Hit-tests the start, end, and bend-midpoint handles of a line/arrow in screen DIPs
    /// (<c>lineHandleAt</c> in <c>app.js</c> lines 2277–2280).
    /// </summary>
    public static EditHandleKind HitTestLineHandle(StrokeItem item, Vector2 screenPt, ViewState view)
    {
        ShapeMeta? sh = GetShapeMeta(item);
        if (sh == null || item.Shape is not { } k || !k.IsLine())
        {
            return EditHandleKind.None;
        }

        bool Near(Vector2 worldPt) => Vector2.Distance(screenPt, view.WorldToScreen(worldPt.X, worldPt.Y)) < LineHandleHitDip;

        if (Near(sh.B)) return EditHandleKind.LineEnd;
        if (Near(sh.A)) return EditHandleKind.LineStart;
        if (Near(GetBendPoint(item))) return EditHandleKind.LineMid;
        return EditHandleKind.None;
    }

    /// <summary>Midpoints of all 4 edges of a box shape's corner rectangle (<c>boxHandles</c> in <c>app.js</c>).</summary>
    public static BoxHandlePositions GetBoxHandles(StrokeItem item)
    {
        ShapeMeta? sh = GetShapeMeta(item);
        if (sh == null)
        {
            return default;
        }

        float x0 = MathF.Min(sh.A.X, sh.B.X);
        float x1 = MathF.Max(sh.A.X, sh.B.X);
        float y0 = MathF.Min(sh.A.Y, sh.B.Y);
        float y1 = MathF.Max(sh.A.Y, sh.B.Y);
        float cx = (x0 + x1) * 0.5f;
        float cy = (y0 + y1) * 0.5f;
        return new BoxHandlePositions(
            new Vector2(x0, cy),
            new Vector2(x1, cy),
            new Vector2(cx, y0),
            new Vector2(cx, y1));
    }

    /// <summary>
    /// Visual grip positions placed slightly outside each box edge (<c>w / 2 + 10 / z</c>) so the edge itself
    /// remains free for dragging/moving (<c>boxGrips</c> in <c>app.js</c> lines 2287–2290).
    /// </summary>
    public static BoxHandlePositions GetBoxGrips(StrokeItem item, float zoom)
    {
        BoxHandlePositions h = GetBoxHandles(item);
        float offset = item.Width * 0.5f + 10f / MathF.Max(zoom, 0.01f);
        return new BoxHandlePositions(
            new Vector2(h.Left.X - offset, h.Left.Y),
            new Vector2(h.Right.X + offset, h.Right.Y),
            new Vector2(h.Top.X, h.Top.Y - offset),
            new Vector2(h.Bottom.X, h.Bottom.Y + offset));
    }

    /// <summary>Hit-tests the 4 side resize grips of a box shape in screen DIPs (<c>boxHandleAt</c> in <c>app.js</c>).</summary>
    public static EditHandleKind HitTestBoxHandle(StrokeItem item, Vector2 screenPt, ViewState view)
    {
        if (item.Shape is not { } k || !k.SupportsFill() || GetShapeMeta(item) == null)
        {
            return EditHandleKind.None;
        }

        BoxHandlePositions g = GetBoxGrips(item, view.Zoom);
        if (Vector2.Distance(screenPt, view.WorldToScreen(g.Right.X, g.Right.Y)) < BoxHandleHitDip) return EditHandleKind.BoxRight;
        if (Vector2.Distance(screenPt, view.WorldToScreen(g.Bottom.X, g.Bottom.Y)) < BoxHandleHitDip) return EditHandleKind.BoxBottom;
        if (Vector2.Distance(screenPt, view.WorldToScreen(g.Left.X, g.Left.Y)) < BoxHandleHitDip) return EditHandleKind.BoxLeft;
        if (Vector2.Distance(screenPt, view.WorldToScreen(g.Top.X, g.Top.Y)) < BoxHandleHitDip) return EditHandleKind.BoxTop;
        return EditHandleKind.None;
    }

    /// <summary>Unified hit-test for line endpoints/bend handle or box side handles (<c>editPartAt</c> in <c>app.js</c>).</summary>
    public static EditHandleKind HitTestEditHandle(StrokeItem item, Vector2 screenPt, ViewState view)
    {
        if (!IsRestylable(item) || item.Shape is not { } k)
        {
            return EditHandleKind.None;
        }

        if (k.IsLine()) return HitTestLineHandle(item, screenPt, view);
        if (k.SupportsFill()) return HitTestBoxHandle(item, screenPt, view);
        return EditHandleKind.None;
    }

    /// <summary>Returns the initial world anchor point for dragging <paramref name="handle"/>.</summary>
    public static Vector2 GetHandleAnchorWorld(StrokeItem item, EditHandleKind handle)
    {
        ShapeMeta? sh = GetShapeMeta(item);
        if (sh == null) return Vector2.Zero;

        return handle switch
        {
            EditHandleKind.LineStart => sh.A,
            EditHandleKind.LineEnd => sh.B,
            EditHandleKind.LineMid => GetBendPoint(item),
            EditHandleKind.BoxLeft or EditHandleKind.BoxRight or EditHandleKind.BoxTop or EditHandleKind.BoxBottom
                => GetBoxHandles(item).Get(handle),
            _ => Vector2.Zero
        };
    }

    /// <summary>
    /// Applies a live drag update to a line/arrow handle or box side handle (<c>moveBend</c> in <c>app.js</c> lines 2334–2354).
    /// Returns the reshaped preview <see cref="StrokeItem"/> (or <c>null</c> if box dimension would collapse below 4 px).
    /// </summary>
    public static StrokeItem? ApplyHandleDrag(
        StrokeItem original,
        EditHandleKind handle,
        Vector2 targetWorld,
        float viewZoom,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel,
        out Vector2 effectiveHandleWorld)
    {
        effectiveHandleWorld = targetWorld;
        ShapeMeta? sh = GetShapeMeta(original);
        if (sh == null)
        {
            return null;
        }

        switch (handle)
        {
            case EditHandleKind.BoxLeft:
            case EditHandleKind.BoxRight:
            case EditHandleKind.BoxTop:
            case EditHandleKind.BoxBottom:
            {
                bool horizontal = handle is EditHandleKind.BoxLeft or EditHandleKind.BoxRight;
                bool maxSide = handle is EditHandleKind.BoxRight or EditHandleKind.BoxBottom;
                float val = horizontal
                    ? (snapToGrid ? GridSnap.SnapX(paper, tileZoomLevel, targetWorld.X) : targetWorld.X)
                    : (snapToGrid ? GridSnap.SnapY(paper, tileZoomLevel, targetWorld.Y) : targetWorld.Y);

                Vector2 a = sh.A;
                Vector2 b = sh.B;
                if (horizontal)
                {
                    if ((a.X >= b.X) == maxSide) a = new Vector2(val, a.Y);
                    else b = new Vector2(val, b.Y);
                    if (MathF.Abs(a.X - b.X) * viewZoom < 4f) return null;
                    effectiveHandleWorld = new Vector2(val, targetWorld.Y);
                }
                else
                {
                    if ((a.Y >= b.Y) == maxSide) a = new Vector2(a.X, val);
                    else b = new Vector2(b.X, val);
                    if (MathF.Abs(a.Y - b.Y) * viewZoom < 4f) return null;
                    effectiveHandleWorld = new Vector2(targetWorld.X, val);
                }

                return Reshape(original, new ShapeReshapeOverrides { A = a, B = b });
            }

            case EditHandleKind.LineStart:
            {
                Vector2 pt = snapToGrid ? GridSnap.SnapPoint(paper, tileZoomLevel, targetWorld) : targetWorld;
                effectiveHandleWorld = pt;
                return Reshape(original, new ShapeReshapeOverrides { A = pt });
            }

            case EditHandleKind.LineEnd:
            {
                Vector2 pt = snapToGrid ? GridSnap.SnapPoint(paper, tileZoomLevel, targetWorld) : targetWorld;
                effectiveHandleWorld = pt;
                return Reshape(original, new ShapeReshapeOverrides { B = pt });
            }

            case EditHandleKind.LineMid:
            {
                Vector2 chordMid = (sh.A + sh.B) * 0.5f;
                bool straight = Vector2.Distance(targetWorld, chordMid) * viewZoom < StraightSnapMidDip;
                effectiveHandleWorld = straight ? chordMid : targetWorld;
                return Reshape(original, new ShapeReshapeOverrides
                {
                    HasBendMidpoint = true,
                    BendMidpoint = straight ? null : targetWorld
                });
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Draws interactive edit handles for a selected basic shape in world coordinates
    /// (<c>drawEditHandles</c> / <c>drawLineHandles</c> / <c>drawBoxHandles</c> in <c>app.js</c> lines 2356–2374).
    /// </summary>
    public static void DrawEditHandles(CanvasDrawingSession ds, StrokeItem item, float zoom, bool darkMode)
    {
        if (!IsRestylable(item) || item.Shape is not { } kind)
        {
            return;
        }

        float z = MathF.Max(zoom, 0.01f);
        Color fill = darkMode ? Color.FromArgb(255, 0x23, 0x24, 0x27) : Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        Color blue = AppPalette.SelectionBlue(darkMode);

        if (kind.IsLine())
        {
            ShapeMeta? sh = GetShapeMeta(item);
            if (sh == null) return;
            float r = 7f / z;
            float sw = 2.5f / z;
            Vector2 mid = GetBendPoint(item);

            DrawCircleHandle(ds, sh.A, r, sw, fill, blue);
            DrawCircleHandle(ds, sh.B, r, sw, fill, blue);
            DrawCircleHandle(ds, mid, r, sw, fill, blue);
        }
        else if (kind.SupportsFill())
        {
            BoxHandlePositions grips = GetBoxGrips(item, z);
            float r = 3.5f / z;
            float l = 8f / z;
            float sw = 2.2f / z;

            DrawPillHandle(ds, grips.Left, r, l, r, sw, fill, blue);
            DrawPillHandle(ds, grips.Right, r, l, r, sw, fill, blue);
            DrawPillHandle(ds, grips.Top, l, r, r, sw, fill, blue);
            DrawPillHandle(ds, grips.Bottom, l, r, r, sw, fill, blue);
        }
    }

    // ---------- Hand-Drawn / Sketchy Algorithms (1:1 with roughEdges, roughSmooth, roughArrow, roughShaft) ----------

    private static float RoughOffset(ref SeededRng rng, float width, float length)
        => (rng.NextDouble() < 0.5 ? -1f : 1f)
           * MathF.Min(2f + width * 1.25f, length * 0.07f)
           * (0.75f + 0.25f * rng.NextFloat());

    private static List<Vector2> RoughEdges(
        IReadOnlyList<Vector2> xy,
        ShapeSloppiness sl,
        ref SeededRng rng,
        float width)
    {
        int m = xy.Count;
        bool closed = m > 2 && xy[0].X == xy[m - 1].X && xy[0].Y == xy[m - 1].Y;
        float jAmp = (sl == ShapeSloppiness.HandDrawn ? 0.8f : 1.2f) + width * 0.12f;
        float bAmp = sl == ShapeSloppiness.HandDrawn ? 0.012f : 0.016f;
        var output = new List<Vector2>(m * 12);

        float Jit(ref SeededRng r) => (r.NextFloat() * 2f - 1f) * jAmp;

        int passes = sl == ShapeSloppiness.Sketchy ? 2 : 1;
        var curves = new (float Sx, float Sy, float Cx, float Cy, float Ex, float Ey, int Steps)?[Math.Max(0, m - 1)];

        for (int pass = 0; pass < passes; pass++)
        {
            bool back = pass > 0 && !closed;

            for (int e = 0; e + 1 < m; e++)
            {
                float x0 = xy[e].X;
                float y0 = xy[e].Y;
                float x1 = xy[e + 1].X;
                float y1 = xy[e + 1].Y;
                float len = MathF.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0));
                if (len < 0.5f)
                {
                    curves[e] = null;
                    continue;
                }

                float ux = (x1 - x0) / len;
                float uy = (y1 - y0) / len;
                float ov = MathF.Min(len * 0.05f, sl == ShapeSloppiness.HandDrawn ? 2.5f : 5f) * rng.NextFloat();
                float bow = len * bAmp * (0.35f + 0.65f * rng.NextFloat()) * (rng.NextDouble() < 0.5 ? -1f : 1f);
                float off = pass > 0 ? RoughOffset(ref rng, width, len) : 0f;

                float sx = x0 - uy * off + Jit(ref rng);
                float sy = y0 + ux * off + Jit(ref rng);
                float ex = x1 - uy * off + Jit(ref rng) + ux * ov;
                float ey = y1 + ux * off + Jit(ref rng) + uy * ov;
                float cx = (sx + ex) * 0.5f - uy * bow * 2f;
                float cy = (sy + ey) * 0.5f + ux * bow * 2f;
                int steps = Math.Clamp(JsRound(len / 10.0), 3, 40);
                curves[e] = (sx, sy, cx, cy, ex, ey, steps);
            }

            for (int k = 0; k < curves.Length; k++)
            {
                var curve = curves[back ? curves.Length - 1 - k : k];
                if (!curve.HasValue) continue;
                var (sx, sy, cx, cy, ex, ey, steps) = curve.Value;
                for (int s = 0; s <= steps; s++)
                {
                    float t = back ? 1f - (float)s / steps : (float)s / steps;
                    float q = 1f - t;
                    output.Add(new Vector2(
                        q * q * sx + 2f * q * t * cx + t * t * ex,
                        q * q * sy + 2f * q * t * cy + t * t * ey));
                }
            }
        }

        return output;
    }

    private static List<Vector2> RoughSmooth(
        IReadOnlyList<Vector2> xy,
        ShapeSloppiness sl,
        ref SeededRng rng,
        float width)
    {
        int m = xy.Count;
        if (m < 2)
        {
            return new List<Vector2>(xy);
        }

        double[] cum = new double[m];
        for (int i = 1; i < m; i++)
        {
            cum[i] = cum[i - 1] + Vector2.Distance(xy[i], xy[i - 1]);
        }

        double tot = cum[m - 1];
        if (!(tot > 1.0))
        {
            return new List<Vector2>(xy);
        }

        bool closed = Vector2.Distance(xy[0], xy[m - 1]) < 1e-6f;
        double amp = Math.Clamp(tot * (sl == ShapeSloppiness.HandDrawn ? 0.004 : 0.008), 0.7, sl == ShapeSloppiness.HandDrawn ? 2.6 : 5.0) + width * 0.1;

        (double X, double Y, double Nx, double Ny) At(double d)
        {
            int lo = 0;
            int hi = m - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (cum[mid] <= d) lo = mid;
                else hi = mid;
            }

            double sg = cum[hi] - cum[lo];
            if (sg == 0.0) sg = 1.0;
            double t = (d - cum[lo]) / sg;
            double x0 = xy[lo].X;
            double y0 = xy[lo].Y;
            double x1 = xy[hi].X;
            double y1 = xy[hi].Y;
            return (x0 + (x1 - x0) * t, y0 + (y1 - y0) * t, -(y1 - y0) / sg, (x1 - x0) / sg);
        }

        double f1 = 1.3 + rng.NextDouble() * 0.4;
        double f2 = 3.3 + rng.NextDouble() * 0.4;
        double p1 = rng.NextDouble() * 6.283;
        double p2 = rng.NextDouble() * 6.283;
        double d0 = closed ? rng.NextDouble() * tot : 0.0;
        double laps = closed
            ? (sl == ShapeSloppiness.Sketchy ? 2.0 : 1.0)
              + (sl == ShapeSloppiness.HandDrawn ? 0.04 : 0.08) * (0.6 + rng.NextDouble() * 0.8)
            : 1.0;
        double total = tot * laps;
        int steps = (int)Math.Ceiling(total / 5.0);

        var output = new List<Vector2>(steps + 1);
        for (int s = 0; s <= steps; s++)
        {
            double d = total * s / steps;
            double sampleD = closed ? (d0 + d) % tot : Math.Min(d, tot);
            var (x, y, nx, ny) = At(sampleD);
            double off = amp * (0.62 * Math.Sin(6.283 * f1 * d / tot + p1) + 0.38 * Math.Sin(6.283 * f2 * d / tot + p2));
            output.Add(new Vector2((float)(x + nx * off), (float)(y + ny * off)));
        }

        return output;
    }

    private static ShapePolyline RoughArrow(
        ShapePolyline poly,
        ShapeSloppiness sl,
        ref SeededRng rng,
        float width)
    {
        IReadOnlyList<Vector2> xy = poly.Points;
        List<PointRange> fl = poly.FilledRanges!;
        int m = xy.Count;
        int[] rid = new int[m];
        int[] map = new int[m];
        float bAmp = sl == ShapeSloppiness.HandDrawn ? 0.014f : 0.026f;
        float jAmp = (sl == ShapeSloppiness.HandDrawn ? 0.8f : 1.6f) + width * 0.12f;

        for (int k = 0; k < fl.Count; k++)
        {
            PointRange r = fl[k];
            for (int i = r.Start; i <= r.End && i < m; i++)
            {
                rid[i] = k + 1;
            }
        }

        var output = new List<Vector2>(m + 32);
        for (int i = 0; i < m; i++)
        {
            float x = xy[i].X;
            float y = xy[i].Y;
            if (i == 0 && rid[0] == 0)
            {
                x += (rng.NextFloat() * 2f - 1f) * jAmp;
                y += (rng.NextFloat() * 2f - 1f) * jAmp;
            }

            if (i > 0 && !(rid[i] != 0 && rid[i] == rid[i - 1]))
            {
                Vector2 prev = output[^1];
                float len = MathF.Sqrt((x - prev.X) * (x - prev.X) + (y - prev.Y) * (y - prev.Y));
                if (len > 1f)
                {
                    float bow = len * bAmp * (rng.NextFloat() * 2f - 1f);
                    float cx = (prev.X + x) * 0.5f - (y - prev.Y) / len * bow * 2f;
                    float cy = (prev.Y + y) * 0.5f + (x - prev.X) / len * bow * 2f;
                    int steps = Math.Clamp(JsRound(len / 10.0), 3, 40);
                    for (int s = 1; s < steps; s++)
                    {
                        float t = (float)s / steps;
                        float q = 1f - t;
                        output.Add(new Vector2(
                            q * q * prev.X + 2f * q * t * cx + t * t * x,
                            q * q * prev.Y + 2f * q * t * cy + t * t * y));
                    }
                }
            }

            map[i] = output.Count;
            output.Add(new Vector2(x, y));
        }

        if (sl == ShapeSloppiness.Sketchy)
        {
            int i = 1;
            while (i < m && rid[i] != 0 && rid[i] == rid[i - 1])
            {
                i++;
            }

            if (i < m)
            {
                Vector2 p0 = output[map[i - 1]];
                Vector2 p1 = output[map[i]];
                float len = Vector2.Distance(p0, p1);
                if (len > 1f)
                {
                    float ux = (p1.X - p0.X) / len;
                    float uy = (p1.Y - p0.Y) / len;
                    float off = RoughOffset(ref rng, width, len);
                    float bow = len * bAmp * (rng.NextFloat() * 2f - 1f);
                    int steps = Math.Clamp(JsRound(len / 10.0), 3, 40);

                    float sx = p1.X - uy * off;
                    float sy = p1.Y + ux * off;
                    float ex = p0.X - uy * off + (rng.NextFloat() * 2f - 1f) * jAmp;
                    float ey = p0.Y + ux * off + (rng.NextFloat() * 2f - 1f) * jAmp;
                    float cx = (sx + ex) * 0.5f - uy * bow * 2f;
                    float cy = (sy + ey) * 0.5f + ux * bow * 2f;

                    for (int s = 0; s <= steps; s++)
                    {
                        float t = (float)s / steps;
                        float q = 1f - t;
                        output.Add(new Vector2(
                            q * q * sx + 2f * q * t * cx + t * t * ex,
                            q * q * sy + 2f * q * t * cy + t * t * ey));
                    }
                }
            }
        }

        var mappedFl = new List<PointRange>(fl.Count);
        for (int k = 0; k < fl.Count; k++)
        {
            mappedFl.Add(new PointRange(map[fl[k].Start], map[fl[k].End]));
        }

        return new ShapePolyline(output, mappedFl);
    }

    private static (List<Vector2> Primary, List<Vector2>? Secondary) RoughShaft(
        List<Vector2> xy,
        ShapeSloppiness sl,
        ref SeededRng rng,
        float width,
        bool fixStart,
        bool fixEnd)
    {
        int m = xy.Count;
        if (m < 2)
        {
            return (xy, null);
        }

        double[] cum = new double[m];
        for (int i = 1; i < m; i++)
        {
            cum[i] = cum[i - 1] + Vector2.Distance(xy[i], xy[i - 1]);
        }

        double tot = cum[m - 1];
        if (!(tot > 1.0))
        {
            return (xy, null);
        }

        double amp = Math.Clamp(tot * (sl == ShapeSloppiness.HandDrawn ? 0.006 : 0.012), 0.6, sl == ShapeSloppiness.HandDrawn ? 3.0 : 6.0) + width * 0.1;
        double f1 = 1.0 + rng.NextDouble() * 0.6;
        double p1 = rng.NextDouble() * 6.283;
        double f2 = 2.2 + rng.NextDouble() * 0.8;
        double p2 = rng.NextDouble() * 6.283;
        double sep = sl == ShapeSloppiness.Sketchy ? RoughOffset(ref rng, width, (float)tot) : 0.0;

        double Window(double t)
        {
            double w = 1.0;
            if (fixStart) w = Math.Min(w, t / 0.2);
            if (fixEnd) w = Math.Min(w, (1.0 - t) / 0.2);
            return w;
        }

        (double Nx, double Ny) NormalAt(int i)
        {
            int a = Math.Max(0, i - 1);
            int b = Math.Min(m - 1, i + 1);
            double dx = xy[b].X - xy[a].X;
            double dy = xy[b].Y - xy[a].Y;
            double l = Math.Sqrt(dx * dx + dy * dy);
            if (l == 0.0) l = 1.0;
            return (-dy / l, dx / l);
        }

        List<Vector2> BuildPass(double phaseOffset, double separation, bool reverse)
        {
            var result = new List<Vector2>(m);
            for (int j = 0; j < m; j++)
            {
                int i = reverse ? m - 1 - j : j;
                double t = cum[i] / tot;
                var (nx, ny) = NormalAt(i);
                double win = Window(t);
                double o = amp * win * (0.65 * Math.Sin(6.283 * f1 * t + p1 + phaseOffset)
                                        + 0.35 * Math.Sin(6.283 * f2 * t + p2 + phaseOffset * 1.7))
                           + separation * (0.3 + 0.7 * win);
                result.Add(new Vector2((float)(xy[i].X + nx * o), (float)(xy[i].Y + ny * o)));
            }

            return result;
        }

        List<Vector2> primary = BuildPass(0.0, 0.0, reverse: false);
        List<Vector2>? secondary = sl == ShapeSloppiness.Sketchy ? BuildPass(2.1, sep, reverse: true) : null;
        return (primary, secondary);
    }

    private static void DrawCircleHandle(
        CanvasDrawingSession ds,
        Vector2 center,
        float radius,
        float strokeWidth,
        Color fill,
        Color stroke)
    {
        ds.FillCircle(center, radius, fill);
        ds.DrawCircle(center, radius, stroke, strokeWidth);
    }

    private static void DrawPillHandle(
        CanvasDrawingSession ds,
        Vector2 center,
        float halfW,
        float halfH,
        float cornerRadius,
        float strokeWidth,
        Color fill,
        Color stroke)
    {
        ds.FillRoundedRectangle(center.X - halfW, center.Y - halfH, halfW * 2f, halfH * 2f, cornerRadius, cornerRadius, fill);
        ds.DrawRoundedRectangle(center.X - halfW, center.Y - halfH, halfW * 2f, halfH * 2f, cornerRadius, cornerRadius, stroke, strokeWidth);
    }

    private static (double Ux, double Uy) CleanUnit(double angleRad)
    {
        double ux = Math.Cos(angleRad);
        double uy = Math.Sin(angleRad);
        if (Math.Abs(ux) < 1e-9) ux = 0.0;
        if (Math.Abs(uy) < 1e-9) uy = 0.0;
        return (ux, uy);
    }

    private static int JsRound(double value) => (int)Math.Floor(value + 0.5);
}
