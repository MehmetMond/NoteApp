using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Result of laying out an axis label string in NoteApp's vector normschrift font units (x-height = 10).
/// </summary>
public readonly record struct VectorTextLayout(
    List<Vector2[]> Lines,
    float Width,
    float Top,
    float Bottom);

/// <summary>
/// Optional overrides passed to <see cref="GraphEngine.RebuildGraph"/> ("Graph ändern").
/// </summary>
public sealed class GraphEditOverrides
{
    public float? TickStep { get; init; }
    public string? LabelX { get; init; }
    public string? LabelY { get; init; }
    public string? LabelZ { get; init; }
}

/// <summary>
/// Result of in-place graph regeneration preserving z-order position and fractional <see cref="CanvasItem.Order"/>.
/// </summary>
public readonly record struct GraphRebuildResult(
    List<CanvasItem> NextItems,
    HashSet<string> OldIds,
    HashSet<string> NewIds);

/// <summary>
/// 1:1 port of NoteApp v1.6.4 coordinate systems (<c>axes2</c>, <c>axes2p</c>, <c>axes3</c>),
/// vector normschrift axis-label font (<c>FONT_SRC</c> incl. umlauts, Greek, superscripts/subscripts,
/// and 90°-rotated long y-axis labels), legacy graph recovery, and in-place "Graph ändern" rebuilds
/// (<c>app.js</c> lines 2486–2700 &amp; 3880–4025).
/// </summary>
public static partial class GraphEngine
{
    private readonly record struct VectorGlyph(Vector2[][] Lines, float Width);

    private static readonly Dictionary<char, VectorGlyph> s_font = BuildVectorFont();

    [GeneratedRegex(@"\([^)]*\)|-?[\d.]+,-?[\d.]+", RegexOptions.CultureInvariant)]
    private static partial Regex FontTokenRegex();

    // ---------- Vector Normschrift Font (exact 1:1 port of FONT_SRC in app.js) ----------

    /// <summary>
    /// Lays out <paramref name="text"/> as vector polylines in font units (x-height = 10, baseline = 0,
    /// caps/digits = -14, descenders up to +4). Unknown characters fall back to <c>'?'</c>.
    /// Matches <c>textPolys(str)</c> in <c>app.js</c>.
    /// </summary>
    public static VectorTextLayout LayoutVectorText(string? text)
    {
        var lines = new List<Vector2[]>();
        float x = 0f;
        float top = float.PositiveInfinity;
        float bot = float.NegativeInfinity;

        string trimmed = (text ?? string.Empty).Trim();
        for (int idx = 0; idx < trimmed.Length; idx++)
        {
            char ch = trimmed[idx];
            if (ch == ' ')
            {
                x += 5f;
                continue;
            }

            VectorGlyph glyph = s_font.TryGetValue(ch, out VectorGlyph found) ? found : s_font['?'];
            for (int l = 0; l < glyph.Lines.Length; l++)
            {
                Vector2[] src = glyph.Lines[l];
                var shifted = new Vector2[src.Length];
                for (int i = 0; i < src.Length; i++)
                {
                    float py = src[i].Y;
                    shifted[i] = new Vector2(src[i].X + x, py);
                    if (py < top) top = py;
                    if (py > bot) bot = py;
                }

                lines.Add(shifted);
            }

            x += glyph.Width + 2.6f;
        }

        return new VectorTextLayout(lines, MathF.Max(0f, x - 2.6f), top, bot);
    }

    /// <summary>True if the trimmed label exceeds 2 Unicode scalar values (placed centered along the axis).</summary>
    public static bool IsLongLabel(string? label)
    {
        string trimmed = (label ?? string.Empty).Trim();
        int count = 0;
        foreach (var _ in trimmed.EnumerateRunes())
        {
            if (++count > 2) return true;
        }

        return false;
    }

    /// <summary>
    /// Appends horizontal vector text polylines to <paramref name="output"/>
    /// (<c>placeText</c> in <c>app.js</c> lines 2557–2562).
    /// </summary>
    public static void PlaceText(
        List<ShapePolyline> output,
        string? text,
        float x,
        float y,
        float xHeight,
        float alignX,
        bool alignVerticalMid)
    {
        VectorTextLayout layout = LayoutVectorText(text);
        if (layout.Lines.Count == 0)
        {
            return;
        }

        float k = xHeight / 10f;
        float ox = x - alignX * layout.Width * k;
        float oy = alignVerticalMid
            ? y - (layout.Top + layout.Bottom) * 0.5f * k
            : y - layout.Top * k;

        for (int l = 0; l < layout.Lines.Count; l++)
        {
            Vector2[] src = layout.Lines[l];
            var pts = new List<Vector2>(src.Length);
            for (int i = 0; i < src.Length; i++)
            {
                pts.Add(new Vector2(ox + src[i].X * k, oy + src[i].Y * k));
            }

            output.Add(new ShapePolyline(pts));
        }
    }

    /// <summary>
    /// Appends 90° counter-clockwise rotated text (reading bottom-to-top along a vertical y-axis),
    /// vertically centered at <paramref name="centerY"/> with its baseline/descender edge at <paramref name="rightX"/>
    /// (<c>placeTextUp</c> in <c>app.js</c> lines 2565–2570).
    /// </summary>
    public static void PlaceTextUp(
        List<ShapePolyline> output,
        string? text,
        float rightX,
        float centerY,
        float xHeight)
    {
        VectorTextLayout layout = LayoutVectorText(text);
        if (layout.Lines.Count == 0)
        {
            return;
        }

        float k = xHeight / 10f;
        float bx = rightX - MathF.Max(0f, layout.Bottom) * k;

        for (int l = 0; l < layout.Lines.Count; l++)
        {
            Vector2[] src = layout.Lines[l];
            var pts = new List<Vector2>(src.Length);
            for (int i = 0; i < src.Length; i++)
            {
                pts.Add(new Vector2(
                    bx + src[i].Y * k,
                    centerY - (src[i].X - layout.Width * 0.5f) * k));
            }

            output.Add(new ShapePolyline(pts));
        }
    }

    // ---------- Coordinate System Generation ----------

    /// <summary>
    /// Builds initial <see cref="GraphMeta"/> parameters for a newly dragged coordinate system
    /// (<c>graphParams</c> + <c>newGraphSettings</c> in <c>app.js</c> lines 2633–2645).
    /// </summary>
    public static GraphMeta CreateGraphMeta(
        ShapeKind kind,
        WorldRect box,
        GraphSettings settings,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel)
    {
        if (!kind.IsGraph())
        {
            throw new ArgumentException($"ShapeKind.{kind} is not a coordinate system.", nameof(kind));
        }

        float SnX(float v) => snapToGrid ? GridSnap.SnapX(paper, tileZoomLevel, v) : v;
        float SnY(float v) => snapToGrid ? GridSnap.SnapY(paper, tileZoomLevel, v) : v;

        Vector2 origin = kind switch
        {
            ShapeKind.Axes3 => new Vector2(
                SnX(box.Left + 0.4f * box.Width),
                SnY(box.Top + 0.6f * box.Height)),
            ShapeKind.Axes2P => new Vector2(box.Left, box.Bottom),
            _ => new Vector2(
                SnX((box.Left + box.Right) * 0.5f),
                SnY((box.Top + box.Bottom) * 0.5f))
        };

        bool is3D = kind == ShapeKind.Axes3;
        return new GraphMeta
        {
            Kind = kind,
            Box = box,
            Origin = origin,
            GridSpacing = PaperConfig.GridSize(paper.Pattern),
            ScaleFactor = 1f,
            TickStep = settings.Step > 0f ? settings.Step : 1f,
            LabelX = is3D ? settings.LabelX3D : settings.LabelX,
            LabelY = is3D ? settings.LabelY3D : settings.LabelY,
            LabelZ = settings.LabelZ3D
        };
    }

    /// <summary>
    /// Generates all axis arrows, tick marks, and vector axis labels for <paramref name="meta"/>
    /// (<c>graphLines(p, w)</c> in <c>app.js</c> lines 2647–2691).
    /// </summary>
    public static List<ShapePolyline> BuildGraphPolylines(GraphMeta meta, float strokeWidth)
    {
        var output = new List<ShapePolyline>();
        if (meta.Box.IsEmpty)
        {
            return output;
        }

        float x0 = meta.Box.Left;
        float y0 = meta.Box.Top;
        float x1 = meta.Box.Right;
        float y1 = meta.Box.Bottom;
        float ox = meta.Origin.X;
        float oy = meta.Origin.Y;

        float f = meta.ScaleFactor > 0f ? meta.ScaleFactor : 1f;
        float w0 = strokeWidth / f;
        float step = meta.TickStep > 0f ? meta.TickStep : 1f;
        float grid = meta.GridSpacing > 0f ? meta.GridSpacing : PaperConfig.GridSpacing;
        float u = step * grid * f;

        float th = f * MathF.Max(4f, w0 * 1.5f);
        float labelH = f * (13f + MathF.Max(0f, w0 - 2f) * 2.5f);
        float margin = 3f * f;
        float cap = f * (10f + w0 * 2.5f);
        float gx = f * (7f + w0);
        float gy = f * (8f + w0);

        float HalfHead(float h) => MathF.Max(th, h * ShapeEngine.HeadWidthRatio);

        float EmitAxis(float fx, float fy, float tx, float ty)
        {
            float len = MathF.Sqrt((tx - fx) * (tx - fx) + (ty - fy) * (ty - fy));
            if (len < 0.5f * f) return -1f;
            float head = MathF.Min(len * 0.35f, cap);
            output.Add(ShapeEngine.BuildArrowLine(fx, fy, tx, ty, head));
            return head;
        }

        bool corner = meta.Kind == ShapeKind.Axes2P;

        void EmitLabelX(string? label, float tipX, float headLen)
        {
            if (!IsLongLabel(label))
            {
                PlaceText(output, label, tipX, oy + HalfHead(headLen) + gx, labelH, alignX: 1f, alignVerticalMid: false);
                return;
            }

            float wLabel = LayoutVectorText(label).Width * labelH / 10f;
            float lo = corner ? ox : ox + th + gx;
            PlaceText(output, label, MathF.Max((ox + tipX) * 0.5f, lo + wLabel * 0.5f), oy + th + gx, labelH, alignX: 0.5f, alignVerticalMid: false);
        }

        void EmitLabelY(string? label, float tipY, float headLen)
        {
            if (!IsLongLabel(label))
            {
                PlaceText(output, label, ox - HalfHead(headLen) - gy, tipY, labelH, alignX: 1f, alignVerticalMid: false);
                return;
            }

            float wLabel = LayoutVectorText(label).Width * labelH / 10f;
            float hi = corner ? oy : oy - th - gx;
            PlaceTextUp(output, label, ox - th - gx, MathF.Min((oy + tipY) * 0.5f, hi - wLabel * 0.5f), labelH);
        }

        if (meta.Kind == ShapeKind.Axes3)
        {
            float d = MathF.Max(0f, MathF.Min(ox - x0, y1 - oy));
            float invSqrt2 = MathF.Sqrt(0.5f);
            float sqrt2 = MathF.Sqrt(2f);

            // Order matches app.js: z up, y right, x forward-left at 45°
            float hz = EmitAxis(ox, oy, ox, y0);
            float hy = EmitAxis(ox, oy, x1, oy);
            float hx = EmitAxis(ox, oy, ox - d, oy + d);

            if (hy >= 0f)
            {
                int ny = (int)MathF.Floor((x1 - ox - hy - margin) / u);
                for (int i = 1; i <= ny; i++)
                {
                    output.Add(new ShapePolyline([new Vector2(ox + i * u, oy - th), new Vector2(ox + i * u, oy + th)]));
                }

                EmitLabelX(meta.LabelY, x1, hy);
            }

            if (hz >= 0f)
            {
                int nz = (int)MathF.Floor((oy - y0 - hz - margin) / u);
                for (int i = 1; i <= nz; i++)
                {
                    output.Add(new ShapePolyline([new Vector2(ox - th, oy - i * u), new Vector2(ox + th, oy - i * u)]));
                }

                EmitLabelY(meta.LabelZ, y0, hz);
            }

            if (hx >= 0f)
            {
                int nx = (int)MathF.Floor((d * sqrt2 - hx - margin) / (u * invSqrt2));
                for (int i = 1; i <= nx; i++)
                {
                    float px = ox - i * u * 0.5f;
                    float py = oy + i * u * 0.5f;
                    output.Add(new ShapePolyline([
                        new Vector2(px - th * invSqrt2, py - th * invSqrt2),
                        new Vector2(px + th * invSqrt2, py + th * invSqrt2)
                    ]));
                }

                PlaceText(output, meta.LabelX, ox - d - gy, oy + d, labelH, alignX: 1f, alignVerticalMid: true);
            }

            return output;
        }

        // 2D (axes2) and 2D positive-only (axes2p)
        float hx2 = EmitAxis(x0, oy, x1, oy);
        float hy2 = EmitAxis(ox, y1, ox, y0);

        int nX = (int)MathF.Floor((x1 - ox - hx2 - margin) / u);
        int nY = (int)MathF.Floor((oy - y0 - hy2 - margin) / u);
        if (!corner)
        {
            nX = Math.Min(nX, (int)MathF.Floor((ox - x0 - hx2 - margin) / u));
            nY = Math.Min(nY, (int)MathF.Floor((y1 - oy - hy2 - margin) / u));
        }

        if (hx2 >= 0f)
        {
            int startI = corner ? 1 : -nX;
            for (int i = startI; i <= nX; i++)
            {
                if (i != 0)
                {
                    output.Add(new ShapePolyline([new Vector2(ox + i * u, oy - th), new Vector2(ox + i * u, oy + th)]));
                }
            }

            EmitLabelX(meta.LabelX, x1, hx2);
        }

        if (hy2 >= 0f)
        {
            int startI = corner ? 1 : -nY;
            for (int i = startI; i <= nY; i++)
            {
                if (i != 0)
                {
                    output.Add(new ShapePolyline([new Vector2(ox - th, oy - i * u), new Vector2(ox + th, oy - i * u)]));
                }
            }

            EmitLabelY(meta.LabelY, y0, hy2);
        }

        return output;
    }

    /// <summary>
    /// Creates all grouped <see cref="StrokeItem"/>s for a newly dragged coordinate system.
    /// </summary>
    public static List<StrokeItem> CreateGraphStrokes(
        ShapeKind kind,
        Vector2 startWorld,
        Vector2 endWorld,
        string colorKey,
        float width,
        float? customOpacity,
        GraphSettings settings,
        bool shift,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel,
        string? groupId = null)
    {
        (Vector2 a, Vector2 b) = ShapeEngine.ComputeShapeEndpoints(kind, startWorld, endWorld, shift, snapToGrid, paper, tileZoomLevel);
        if (Vector2.Distance(a, b) < 1e-6f)
        {
            return new List<StrokeItem>();
        }

        WorldRect box = WorldRect.FromPoints(a.X, a.Y, b.X, b.Y);
        GraphMeta meta = CreateGraphMeta(kind, box, settings, snapToGrid, paper, tileZoomLevel);
        return BuildStrokesFromMeta(meta, colorKey, width, customOpacity, groupId ?? IdGenerator.NewId());
    }

    /// <summary>Builds all grouped <see cref="StrokeItem"/>s from an explicit <see cref="GraphMeta"/>.</summary>
    public static List<StrokeItem> BuildStrokesFromMeta(
        GraphMeta meta,
        string colorKey,
        float width,
        float? customOpacity,
        string groupId)
    {
        List<ShapePolyline> polylines = BuildGraphPolylines(meta, width);
        var strokes = new List<StrokeItem>(polylines.Count);
        for (int i = 0; i < polylines.Count; i++)
        {
            strokes.Add(ShapeEngine.ToShapeStroke(
                polylines[i],
                colorKey,
                width,
                customOpacity,
                meta.Kind,
                groupId,
                meta));
        }

        return strokes;
    }

    // ---------- Graph Inspection & "Graph ändern" In-Place Rebuild ----------

    /// <summary>
    /// Retrieves <see cref="GraphMeta"/> for group <paramref name="groupId"/>, falling back to
    /// <see cref="InferGraphFromLegacyStrokes"/> for pre-v1.5.11 graphs (<c>graphData</c> in <c>app.js</c>).
    /// </summary>
    public static GraphMeta? GetGraphData(
        string groupId,
        IReadOnlyList<CanvasItem> items,
        BgPattern fallbackBg = BgPattern.Dots)
    {
        var groupStrokes = new List<StrokeItem>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && string.Equals(s.GroupId, groupId, StringComparison.Ordinal))
            {
                if (s.Graph != null && !s.Graph.Box.IsEmpty)
                {
                    return s.Graph;
                }

                groupStrokes.Add(s);
            }
        }

        return InferGraphFromLegacyStrokes(groupStrokes, fallbackBg);
    }

    /// <summary>
    /// Infers <see cref="GraphMeta"/> from legacy coordinate system strokes saved without <c>gr</c>
    /// (<c>graphFromStrokes</c> in <c>app.js</c> lines 3892–3911).
    /// </summary>
    public static GraphMeta? InferGraphFromLegacyStrokes(
        IReadOnlyList<StrokeItem> strokes,
        BgPattern fallbackBg = BgPattern.Dots)
    {
        if (strokes.Count == 0 || strokes[0].Shape is not { } kind || !kind.IsGraph())
        {
            return null;
        }

        for (int i = 0; i < strokes.Count; i++)
        {
            if (strokes[i].Shape != kind) return null;
        }

        static bool IsLegacyArrow(StrokeItem s) => s.Points.Count == 5;

        var vertTicks = new List<StrokeItem>();
        for (int i = 0; i < strokes.Count; i++)
        {
            StrokeItem s = strokes[i];
            if (s.Points.Count == 2 && MathF.Abs(s.Points[0].X - s.Points[1].X) < 1e-3f)
            {
                vertTicks.Add(s);
            }
        }

        WorldRect box;
        Vector2 origin;
        var gaps = new List<float>();

        if (kind == ShapeKind.Axes3)
        {
            if (strokes.Count < 3 || !IsLegacyArrow(strokes[0]) || !IsLegacyArrow(strokes[1]) || !IsLegacyArrow(strokes[2]))
            {
                return null;
            }

            StrokeItem za = strokes[0];
            StrokeItem ya = strokes[1];
            StrokeItem xa = strokes[2];
            origin = za.Points[0].Position;
            float y0 = za.Points[1].Y;
            float x1 = ya.Points[1].X;
            Vector2 xTip = xa.Points[1].Position;
            box = new WorldRect(xTip.X, y0, x1, xTip.Y);

            for (int i = 0; i < vertTicks.Count; i++)
            {
                float d = vertTicks[i].Points[0].X - origin.X;
                if (d > 1e-3f) gaps.Add(d);
            }
        }
        else
        {
            if (strokes.Count < 2 || !IsLegacyArrow(strokes[0]) || !IsLegacyArrow(strokes[1]))
            {
                return null;
            }

            StrokeItem xa = strokes[0];
            StrokeItem ya = strokes[1];
            float x0 = xa.Points[0].X;
            float oy = xa.Points[0].Y;
            float x1 = xa.Points[1].X;
            float ox = ya.Points[0].X;
            float y1 = ya.Points[0].Y;
            float y0 = ya.Points[1].Y;
            origin = new Vector2(ox, oy);
            box = new WorldRect(x0, y0, x1, y1);

            for (int i = 0; i < vertTicks.Count; i++)
            {
                float d = MathF.Abs(vertTicks[i].Points[0].X - ox);
                if (d > 1e-3f) gaps.Add(d);
            }
        }

        float defaultGrid = PaperConfig.GridSize(fallbackBg);
        float ge = gaps.Count > 0 ? gaps.Min() : defaultGrid;
        float g = MathF.Abs(ge - PaperConfig.GridSpacing) < 0.05f
            ? PaperConfig.GridSpacing
            : MathF.Abs(ge - PaperConfig.LineSpacing) < 0.05f
                ? PaperConfig.LineSpacing
                : defaultGrid;

        return new GraphMeta
        {
            Kind = kind,
            Box = box,
            Origin = origin,
            TickStep = 1f,
            GridSpacing = g,
            ScaleFactor = ge / g,
            LabelX = "x",
            LabelY = "y",
            LabelZ = "z"
        };
    }

    /// <summary>
    /// Returns the group ID if the selection contains exactly one coordinate system (other non-graph items
    /// may be selected alongside it), otherwise <c>null</c> (<c>selGraph</c> in <c>app.js</c>).
    /// </summary>
    public static string? FindSelectedGraphGroup(
        IReadOnlySet<string> selectedIds,
        IReadOnlyList<CanvasItem> items,
        BgPattern fallbackBg = BgPattern.Dots)
    {
        if (selectedIds == null || selectedIds.Count == 0)
        {
            return null;
        }

        string? groupId = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s
                && selectedIds.Contains(s.Id)
                && !string.IsNullOrEmpty(s.GroupId)
                && s.IsGraphStroke)
            {
                if (groupId != null && !string.Equals(groupId, s.GroupId, StringComparison.Ordinal))
                {
                    return null;
                }

                groupId = s.GroupId;
            }
        }

        return groupId != null && GetGraphData(groupId, items, fallbackBg) != null ? groupId : null;
    }

    /// <summary>
    /// Regenerates an existing graph group in place with modified tick step or axis labels, preserving
    /// its color, stroke width, opacity, z-order slot, and fractional <see cref="CanvasItem.Order"/>
    /// (<c>rebuildGraph</c> in <c>app.js</c> lines 3919–3929).
    /// </summary>
    public static GraphRebuildResult? RebuildGraph(
        IReadOnlyList<CanvasItem> items,
        string groupId,
        GraphEditOverrides changes,
        BgPattern fallbackBg = BgPattern.Dots)
    {
        GraphMeta? existing = GetGraphData(groupId, items, fallbackBg);
        StrokeItem? first = null;
        var oldIds = new HashSet<string>(StringComparer.Ordinal);
        int firstIndex = -1;

        for (int i = 0; i < items.Count; i++)
        {
            if (string.Equals(items[i].GroupId, groupId, StringComparison.Ordinal))
            {
                if (firstIndex < 0) firstIndex = i;
                oldIds.Add(items[i].Id);
                if (first == null && items[i] is StrokeItem s) first = s;
            }
        }

        if (existing == null || first == null || firstIndex < 0)
        {
            return null;
        }

        GraphMeta nextMeta = existing.Clone();
        if (changes.TickStep.HasValue && changes.TickStep.Value > 0f) nextMeta.TickStep = changes.TickStep.Value;
        if (changes.LabelX != null) nextMeta.LabelX = TrimLabel(changes.LabelX);
        if (changes.LabelY != null) nextMeta.LabelY = TrimLabel(changes.LabelY);
        if (changes.LabelZ != null) nextMeta.LabelZ = TrimLabel(changes.LabelZ);

        List<StrokeItem> rebuilt = BuildStrokesFromMeta(nextMeta, first.ColorKey, first.Width, first.CustomOpacity, groupId);
        var newIds = new HashSet<string>(rebuilt.Count, StringComparer.Ordinal);

        var before = new List<CanvasItem>(firstIndex);
        for (int i = 0; i < firstIndex; i++) before.Add(items[i]);

        var after = new List<CanvasItem>(items.Count - firstIndex);
        for (int i = firstIndex; i < items.Count; i++)
        {
            if (!oldIds.Contains(items[i].Id)) after.Add(items[i]);
        }

        double lo = firstIndex > 0
            ? before[firstIndex - 1].Order
            : (after.Count > 0 ? after[0].Order - rebuilt.Count - 1 : 0.0);
        double hi = after.Count > 0 ? after[0].Order : lo + rebuilt.Count + 1;

        for (int m = 0; m < rebuilt.Count; m++)
        {
            rebuilt[m].Order = lo + (hi - lo) * (m + 1) / (rebuilt.Count + 1);
            rebuilt[m].AttachedToId = first.AttachedToId;
            newIds.Add(rebuilt[m].Id);
        }

        var nextItems = new List<CanvasItem>(before.Count + rebuilt.Count + after.Count);
        nextItems.AddRange(before);
        nextItems.AddRange(rebuilt);
        nextItems.AddRange(after);

        return new GraphRebuildResult(nextItems, oldIds, newIds);
    }

    /// <summary>
    /// Renders a scaled preview of a coordinate system for the Graph Settings / "Graph ändern" menu
    /// (<c>drawGraphPreview</c> in <c>app.js</c> lines 3972–3990).
    /// </summary>
    public static void DrawGraphPreview(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        GraphMeta settingsPreview,
        string colorKey,
        float strokeWidth,
        float? customOpacity,
        bool darkMode,
        float previewWidthDip,
        float previewHeightDip)
    {
        float pw = previewWidthDip > 0f ? previewWidthDip : 248f;
        float ph = previewHeightDip > 0f ? previewHeightDip : 120f;
        const float z = 0.6f;
        const float pad = 10f;

        float x1 = (pw - 2f * pad) / z;
        float y1 = (ph - 2f * pad) / z;
        Vector2 origin = settingsPreview.Kind switch
        {
            ShapeKind.Axes3 => new Vector2(0.4f * x1, 0.6f * y1),
            ShapeKind.Axes2P => new Vector2(0f, y1),
            _ => new Vector2(x1 * 0.5f, y1 * 0.5f)
        };

        var meta = settingsPreview.Clone();
        meta.Box = new WorldRect(0f, 0f, x1, y1);
        meta.Origin = origin;
        meta.ScaleFactor = 1f;

        List<ShapePolyline> lines = BuildGraphPolylines(meta, strokeWidth);
        if (lines.Count == 0)
        {
            return;
        }

        WorldRect bb = WorldRect.Empty;
        for (int i = 0; i < lines.Count; i++)
        {
            List<Vector2> pts = lines[i].Points;
            for (int j = 0; j < pts.Count; j++)
            {
                bb = bb.Union(pts[j].X, pts[j].Y);
            }
        }

        if (bb.IsEmpty)
        {
            return;
        }

        float bw = bb.Width + strokeWidth;
        float bh = bb.Height + strokeWidth;
        float scale = MathF.Min(z, MathF.Min((pw - 2f * pad) / MathF.Max(bw, 1f), (ph - 2f * pad) / MathF.Max(bh, 1f)));
        float tx = (pw - bw * scale) * 0.5f - (bb.Left - strokeWidth * 0.5f) * scale;
        float ty = (ph - bh * scale) * 0.5f - (bb.Top - strokeWidth * 0.5f) * scale;

        Matrix3x2 prev = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(tx, ty) * prev;
            for (int i = 0; i < lines.Count; i++)
            {
                using StrokeItem stroke = ShapeEngine.ToShapeStroke(
                    lines[i],
                    colorKey,
                    strokeWidth,
                    customOpacity,
                    meta.Kind);
                GeometryBuilder.DrawStroke(ds, creator, stroke, darkMode);
            }
        }
        finally
        {
            ds.Transform = prev;
        }
    }

    // ---------- FONT_SRC Construction ----------

    private static string TrimLabel(string value)
        => value.Length > AppPalette.GraphLabelMaxLength
            ? value[..AppPalette.GraphLabelMaxLength]
            : value;

    private static Dictionary<char, VectorGlyph> BuildVectorFont()
    {
        var raw = new (char Ch, string Src)[]
        {
            ('a', "(4,-5,4,5,0,360)|8,-10 8,0"),
            ('b', "0,-14 0,0|(4,-5,4,5,180,540)"),
            ('c', "(4.5,-5,4.5,5,320,40)"),
            ('d', "(4,-5,4,5,0,360)|8,-14 8,0"),
            ('e', "0.2,-5 8,-5 (4,-5,4,5,0,-320)"),
            ('f', "(5,-11,2.5,3,300,180) 2.5,0|0,-10 6,-10"),
            ('g', "(4,-5,4,5,0,360)|8,-10 8,1 (4,1,4,3,0,150)"),
            ('h', "0,-14 0,0|0,-6 (4,-6,4,4,180,360) 8,0"),
            ('i', "1,-10 1,0|1,-13.6 1,-13.2"),
            ('j', "2.5,-10 2.5,1 (0.5,1,2,3,0,150)|2.5,-13.6 2.5,-13.2"),
            ('k', "0,-14 0,0|7,-10 0,-3.5|2.4,-5.8 7.5,0"),
            ('l', "1,-14 1,0"),
            ('m', "0,-10 0,0|0,-7 (2.75,-7,2.75,3,180,360) 5.5,0|5.5,-7 (8.25,-7,2.75,3,180,360) 11,0"),
            ('n', "0,-10 0,0|0,-6 (4,-6,4,4,180,360) 8,0"),
            ('o', "(4.5,-5,4.5,5,0,360)"),
            ('p', "0,-10 0,4|(4,-5,4,5,180,540)"),
            ('q', "(4,-5,4,5,0,360)|8,-10 8,4"),
            ('r', "0,-10 0,0|0,-5.5 (4.5,-5.5,4.5,4.5,180,295)"),
            ('s', "(4,-7.5,3.5,2.5,330,90) (4,-2.5,4,2.5,270,510)"),
            ('t', "2.5,-13 2.5,-2 (5,-2,2.5,2,180,90)|0,-10 6,-10"),
            ('u', "0,-10 0,-4 (4,-4,4,4,180,0)|8,-10 8,0"),
            ('v', "0,-10 4,0 8,-10"),
            ('w', "0,-10 2.75,0 5.5,-10 8.25,0 11,-10"),
            ('x', "0,-10 8,0|8,-10 0,0"),
            ('y', "0,-10 5.6,-2.3|9,-10 3,3.5"),
            ('z', "0,-10 8,-10 0,0 8,0"),
            ('A', "0,0 5,-14 10,0|2,-5 8,-5"),
            ('B', "0,0 0,-14 5,-14 (5,-10.5,3.5,3.5,270,450) 0,-7|0,-7 5.5,-7 (5.5,-3.5,3.5,3.5,270,450) 0,0"),
            ('C', "(5.5,-7,5.5,7,318,42)"),
            ('D', "0,0 0,-14 3.5,-14 (3.5,-7,5.5,7,270,450) 0,0"),
            ('E', "9,-14 0,-14 0,0 9,0|0,-7 7,-7"),
            ('F', "9,-14 0,-14 0,0|0,-7 7,-7"),
            ('G', "(5.5,-7,5.5,7,318,0) 6.5,-7"),
            ('H', "0,-14 0,0|9,-14 9,0|0,-7 9,-7"),
            ('I', "1,-14 1,0"),
            ('J', "6,-14 6,-3.5 (3,-3.5,3,3.5,0,180)"),
            ('K', "0,-14 0,0|9,-14 0,-5|3.2,-8.4 9,0"),
            ('L', "0,-14 0,0 8,0"),
            ('M', "0,0 0,-14 5.5,-4 11,-14 11,0"),
            ('N', "0,0 0,-14 9,0 9,-14"),
            ('O', "(6,-7,6,7,0,360)"),
            ('P', "0,0 0,-14 5,-14 (5,-10.5,3.5,3.5,270,450) 0,-7"),
            ('Q', "(6,-7,6,7,0,360)|7.5,-3.5 11.5,0.5"),
            ('R', "0,0 0,-14 5,-14 (5,-10.5,3.5,3.5,270,450) 0,-7|4.5,-7 9,0"),
            ('S', "(5,-10.5,4.5,3.5,330,90) (5,-3.5,5,3.5,270,510)"),
            ('T', "0,-14 10,-14|5,-14 5,0"),
            ('U', "0,-14 0,-4.5 (4.5,-4.5,4.5,4.5,180,0) 9,-14"),
            ('V', "0,-14 5,0 10,-14"),
            ('W', "0,-14 3.5,0 7,-14 10.5,0 14,-14"),
            ('X', "0,-14 9,0|9,-14 0,0"),
            ('Y', "0,-14 5,-7 10,-14|5,-7 5,0"),
            ('Z', "0,-14 9,-14 0,0 9,0"),
            ('0', "(4.5,-7,4.5,7,0,360)"),
            ('1', "1.5,-11 5,-14 5,0"),
            ('2', "(4.5,-9.5,4.5,4.5,200,400) 0,0 9,0"),
            ('3', "(4.5,-10.5,4,3.5,200,450) (4.5,-3.5,4.5,3.5,270,520)"),
            ('4', "7,0 7,-14 0,-4 9.5,-4"),
            ('5', "8.5,-14 1,-14 0.5,-8 (4.5,-4.5,4.5,4.5,233,495)"),
            ('6', "(8,-5,8,9,258,180) (4.5,-4.5,4.5,4.5,180,540)"),
            ('7', "0,-14 9,-14 3,0"),
            ('8', "(4.5,-10.5,3.8,3.5,0,360)|(4.5,-3.5,4.5,3.5,0,360)"),
            ('9', "(4.5,-9.5,4.5,4.5,0,360)|(1,-9,8,9,0,78)"),
            ('-', "1,-5 7,-5"),
            ('−', "0,-5 8,-5"),
            ('+', "0,-5 8,-5|4,-9 4,-1"),
            ('=', "0,-7 8,-7|0,-3 8,-3"),
            ('(', "(5.5,-5.5,4.5,9,245,115)"),
            (')', "(0,-5.5,4.5,9,295,425)"),
            ('[', "4,-14 1,-14 1,3 4,3"),
            (']', "0,-14 3,-14 3,3 0,3"),
            ('/', "0,3 7,-14"),
            ('|', "1,-14 1,3"),
            (',', "1.4,-0.6 0,2.6"),
            ('.', "0.6,-0.4 0.6,0"),
            (':', "0.6,-9.6 0.6,-9.2|0.6,-0.4 0.6,0"),
            (';', "1.2,-9.6 1.2,-9.2|1.4,-0.6 0,2.6"),
            ('\'', "1.6,-14 0.6,-10.6"),
            ('°', "(2.2,-12,2.2,2.2,0,360)"),
            ('*', "3,-14 3,-8|0.4,-12.5 5.6,-9.5|5.6,-12.5 0.4,-9.5"),
            ('%', "(2,-11.5,2,2.5,0,360)|(8,-2.5,2,2.5,0,360)|9,-14 1,0"),
            ('<', "8,-10 0,-5 8,0"),
            ('>', "0,-10 8,-5 0,0"),
            ('!', "0.8,-14 0.8,-4|0.8,-0.4 0.8,0"),
            ('?', "(4,-10.5,4,3.5,200,450) 4,-4|4,-0.4 4,0"),
            ('_', "0,3 8,3"),
            ('^', "0,-10 3.5,-14 7,-10"),
            ('·', "0.6,-5.2 0.6,-4.8"),
            ('ß', "0,0 0,-11 (3,-11,3,3,180,450) 2,-8|2,-8 (3.5,-4,4,4,270,450) 0.8,0"),
            ('α', "(4,-5,4,5,0,360)|8.6,-10 7.8,-5 9.6,0"),
            ('β', "0,4 0,-11 (3,-11,3,3,180,450) 2,-8|2,-8 (3.5,-4,4,4,270,450) 0,-0.5"),
            ('γ', "0,-10 4,0 4,4|8,-10 4,0"),
            ('δ', "(4,-4.5,4,4.5,0,360)|4,-9 1.5,-11.5 3,-14 7.5,-14"),
            ('ε', "(4.5,-7.5,3.5,2.5,330,90) (4.5,-2.5,4.5,2.5,270,30)"),
            ('η', "0,-10 0,0|0,-6 (4,-6,4,4,180,360) 8,4"),
            ('θ', "(4,-7,4,7,0,360)|0,-7 8,-7"),
            ('λ', "0.5,-14 9,0|4.8,-7 0,0"),
            ('μ', "0,4 0,-10|0,-4 (4,-4,4,4,180,0)|8,-10 8,0"),
            ('π', "0,-10 10,-10|2.8,-10 2.8,0|7.2,-10 7.2,0"),
            ('ρ', "(4,-5,4,5,0,360)|0,-5 0,4"),
            ('σ', "(4,-5,4,5,0,360)|4,-10 10,-10"),
            ('τ', "0,-10 9,-10|4.5,-10 4.5,-2 (6.5,-2,2,2,180,90)"),
            ('φ', "(5,-5,4.5,5,0,360)|5,-13 5,4"),
            ('ψ', "0,-10 0,-6 (5,-6,5,4,180,0) 10,-10|5,-13 5,4"),
            ('ω', "0,-9 0,-4 (3,-4,3,4,180,0) 6,-7|6,-4 (9,-4,3,4,180,0) 12,-9"),
            ('Δ', "0,0 5.5,-14 11,0 0,0"),
            ('Σ', "9,-14 0,-14 5,-7 0,0 9,0"),
            ('Φ', "(6,-7,5,4.5,0,360)|6,-14 6,0"),
            ('Ω', "0,0 3.5,0 (6,-8,5.5,6,120,420) 8.5,0 12,0")
        };

        var font = new Dictionary<char, VectorGlyph>(raw.Length + 36);
        foreach (var (ch, src) in raw)
        {
            font[ch] = MakeGlyph(ParseGlyph(src));
        }

        // German umlauts: base glyph + two dots
        var umlauts = new (char Ch, char BaseCh, float X1, float X2, float Y)[]
        {
            ('ä', 'a', 2f, 6f, -13f),
            ('ö', 'o', 2.5f, 6.5f, -13f),
            ('ü', 'u', 2f, 6f, -13f),
            ('Ä', 'A', 3f, 7f, -17f),
            ('Ö', 'O', 3.5f, 8.5f, -17f),
            ('Ü', 'U', 2.5f, 6.5f, -17f)
        };

        foreach (var (ch, baseCh, x1, x2, y) in umlauts)
        {
            Vector2[][] baseLines = font[baseCh].Lines;
            var combined = new Vector2[baseLines.Length + 2][];
            Array.Copy(baseLines, combined, baseLines.Length);
            combined[baseLines.Length] = [new Vector2(x1, y), new Vector2(x1, y + 0.4f)];
            combined[baseLines.Length + 1] = [new Vector2(x2, y), new Vector2(x2, y + 0.4f)];
            font[ch] = MakeGlyph(combined);
        }

        // Superscript and subscript digits
        string[] digitTriples = ["0⁰₀", "1¹₁", "2²₂", "3³₃", "4⁴₄", "5⁵₅", "6⁶₆", "7⁷₇", "8⁸₈", "9⁹₉"];
        foreach (string triple in digitTriples)
        {
            VectorGlyph baseDigit = font[triple[0]];
            font[triple[1]] = ScaleGlyph(baseDigit, 0.55f, -6.5f);
            font[triple[2]] = ScaleGlyph(baseDigit, 0.55f, 3.5f);
        }

        // Unicode aliases
        font['∆'] = font['Δ'];
        font['µ'] = font['μ'];
        font['–'] = font['−'];

        // Balanced side-bearings for narrow characters
        var narrowWidths = new (char Ch, float Width)[]
        {
            ('i', 2f), ('l', 2f), ('I', 2f), ('j', 3.5f),
            ('!', 1.6f), ('.', 1.2f), (':', 1.2f), (';', 1.6f),
            ('·', 1.2f), ('|', 2f), ('\'', 2.2f)
        };

        foreach (var (ch, width) in narrowWidths)
        {
            font[ch] = font[ch] with { Width = width };
        }

        return font;
    }

    private static Vector2[][] ParseGlyph(string src)
    {
        string[] parts = src.Split('|');
        var result = new Vector2[parts.Length][];
        Regex regex = FontTokenRegex();

        for (int p = 0; p < parts.Length; p++)
        {
            var pts = new List<Vector2>();
            foreach (Match m in regex.Matches(parts[p]))
            {
                string tok = m.Value;
                if (tok[0] != '(')
                {
                    int comma = tok.IndexOf(',');
                    float x = float.Parse(tok.AsSpan(0, comma), CultureInfo.InvariantCulture);
                    float y = float.Parse(tok.AsSpan(comma + 1), CultureInfo.InvariantCulture);
                    pts.Add(new Vector2(x, y));
                }
                else
                {
                    string[] nums = tok[1..^1].Split(',');
                    float cx = float.Parse(nums[0], CultureInfo.InvariantCulture);
                    float cy = float.Parse(nums[1], CultureInfo.InvariantCulture);
                    float rx = float.Parse(nums[2], CultureInfo.InvariantCulture);
                    float ry = float.Parse(nums[3], CultureInfo.InvariantCulture);
                    float a0 = float.Parse(nums[4], CultureInfo.InvariantCulture);
                    float a1 = float.Parse(nums[5], CultureInfo.InvariantCulture);
                    int n = Math.Max(2, (int)MathF.Ceiling(MathF.Abs(a1 - a0) / 10f));
                    for (int i = 0; i <= n; i++)
                    {
                        float rad = (a0 + (a1 - a0) * i / n) * (MathF.PI / 180f);
                        pts.Add(new Vector2(cx + rx * MathF.Cos(rad), cy + ry * MathF.Sin(rad)));
                    }
                }
            }

            result[p] = pts.ToArray();
        }

        return result;
    }

    private static VectorGlyph MakeGlyph(Vector2[][] lines)
    {
        float w = 0f;
        for (int i = 0; i < lines.Length; i++)
        {
            Vector2[] line = lines[i];
            for (int j = 0; j < line.Length; j++)
            {
                if (line[j].X > w) w = line[j].X;
            }
        }

        return new VectorGlyph(lines, w);
    }

    private static VectorGlyph ScaleGlyph(VectorGlyph glyph, float scale, float dy)
    {
        var scaled = new Vector2[glyph.Lines.Length][];
        for (int i = 0; i < glyph.Lines.Length; i++)
        {
            Vector2[] src = glyph.Lines[i];
            var dst = new Vector2[src.Length];
            for (int j = 0; j < src.Length; j++)
            {
                dst[j] = new Vector2(src[j].X * scale, src[j].Y * scale + dy);
            }

            scaled[i] = dst;
        }

        return MakeGlyph(scaled);
    }
}
