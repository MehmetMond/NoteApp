using System.Numerics;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Rounding mode for grid axis snapping (<c>snapAx(ax, v, round)</c> in <c>app.js</c>).
/// </summary>
public enum SnapRounding
{
    Round,
    Ceiling,
    Floor
}

/// <summary>
/// 1:1 port of NoteApp v1.6.4 grid snapping (<c>snapStep</c>, <c>gridOrigin</c>, <c>snapX</c>,
/// <c>snapY</c>, <c>shaftOf</c>, <c>geoBox</c>, <c>gridBox</c>, <c>snapRef</c>, <c>snapScale</c>).
/// Respects visible doubled grid spacing when zoomed out &lt; 50%, DIN sheet field origins
/// (including DIN A3 landscape halves and Cornell fields), arrow shaft alignment, and graph origin alignment.
/// </summary>
public static class GridSnap
{
    /// <summary>Base grid spacing in world units (34 for lines, 28 for dots/grid/blank).</summary>
    public static float GridSize(BgPattern pattern) => PaperConfig.GridSize(pattern);

    /// <summary>
    /// Visible snap step at <paramref name="tileZoomLevel"/>, doubling while spacing &lt; 14 DIP
    /// so snapping always lands on visible pattern dots/lines (<c>snapStep</c> in <c>app.js</c>).
    /// </summary>
    public static float SnapStep(float tileZoomLevel, BgPattern pattern)
        => PaperConfig.VisibleSnapStep(tileZoomLevel, pattern);

    /// <summary>Visible snap step for the active document.</summary>
    public static float SnapStep(DocumentState doc)
        => SnapStep(EffectiveZoom(doc), doc.Paper.Pattern);

    /// <summary>
    /// Grid origin along <paramref name="axis"/> (<c>0 = X, 1 = Y</c>) at <paramref name="value"/>:
    /// 0 on infinite canvas, otherwise the inner field origin of the containing DIN sheet / A3-landscape half.
    /// </summary>
    public static float GridOrigin(PaperConfig paper, int axis, float value)
        => paper.GridOrigin(axis, value);

    /// <summary>
    /// Snaps a single coordinate along <paramref name="axis"/> (<c>0 = X, 1 = Y</c>) to the visible grid
    /// (<c>snapAx</c> in <c>app.js</c>). Uses JS <c>Math.round</c> semantics (<c>floor(x + 0.5)</c>).
    /// </summary>
    public static float SnapAxis(
        PaperConfig paper,
        float tileZoomLevel,
        int axis,
        float value,
        SnapRounding rounding = SnapRounding.Round)
    {
        float origin = paper.GridOrigin(axis, value);
        float step = SnapStep(tileZoomLevel, paper.Pattern);
        float q = (value - origin) / step;
        float snappedCells = rounding switch
        {
            SnapRounding.Ceiling => MathF.Ceiling(q),
            SnapRounding.Floor => MathF.Floor(q),
            _ => MathF.Floor(q + 0.5f)
        };
        return origin + snappedCells * step;
    }

    public static float SnapX(
        PaperConfig paper,
        float tileZoomLevel,
        float x,
        SnapRounding rounding = SnapRounding.Round)
        => SnapAxis(paper, tileZoomLevel, 0, x, rounding);

    public static float SnapY(
        PaperConfig paper,
        float tileZoomLevel,
        float y,
        SnapRounding rounding = SnapRounding.Round)
        => SnapAxis(paper, tileZoomLevel, 1, y, rounding);

    public static float SnapX(DocumentState doc, float x, SnapRounding rounding = SnapRounding.Round)
        => SnapX(doc.Paper, EffectiveZoom(doc), x, rounding);

    public static float SnapY(DocumentState doc, float y, SnapRounding rounding = SnapRounding.Round)
        => SnapY(doc.Paper, EffectiveZoom(doc), y, rounding);

    public static Vector2 SnapPoint(PaperConfig paper, float tileZoomLevel, Vector2 point)
        => new(SnapX(paper, tileZoomLevel, point.X), SnapY(paper, tileZoomLevel, point.Y));

    public static Vector2 SnapPoint(DocumentState doc, Vector2 point)
        => SnapPoint(doc.Paper, EffectiveZoom(doc), point);

    /// <summary>
    /// Returns the point indices <c>(StartIndex, EndIndex)</c> of the shaft of an arrow or graph axis
    /// (excluding arrowhead side wings), or <c>null</c> for non-arrow items (<c>shaftOf</c> in <c>app.js</c>).
    /// Handles both filled spearheads (<c>fl</c>) and legacy open-wing arrows.
    /// </summary>
    public static (int StartIndex, int EndIndex)? ShaftOf(StrokeItem stroke)
    {
        List<StrokePoint> pts = stroke.Points;
        int n = pts.Count;
        if (n < 2)
        {
            return null;
        }

        if (stroke.FilledRanges is { Count: > 0 } fl)
        {
            int TipOf(PointRange range)
            {
                if (range.Start < 0 || range.End >= n || range.End < range.Start)
                {
                    return -1;
                }

                StrokePoint anchor = pts[range.Start];
                int best = -1;
                float bestDistSq = -1f;
                for (int i = range.Start; i <= range.End; i++)
                {
                    float dx = pts[i].X - anchor.X;
                    float dy = pts[i].Y - anchor.Y;
                    float dSq = dx * dx + dy * dy;
                    if (dSq > bestDistSq)
                    {
                        bestDistSq = dSq;
                        best = i;
                    }
                }

                return best;
            }

            if (stroke.Shape == ShapeKind.Arrow2 && fl.Count == 2)
            {
                int a = TipOf(fl[0]);
                int b = TipOf(fl[1]);
                return a >= 0 && b >= 0 ? (a, b) : null;
            }

            if (stroke.Shape == ShapeKind.Arrow || (stroke.Shape is { } gk && gk.IsGraph()))
            {
                int b = TipOf(fl[0]);
                return b >= 0 ? (0, b) : null;
            }

            return null;
        }

        // Legacy open-wing arrows (before v1.5.11): [start, tip, wing1, tip, wing2] or double-arrow 8-point layout
        bool Same(int i, int j) => pts[i].X == pts[j].X && pts[i].Y == pts[j].Y;

        if ((stroke.Shape == ShapeKind.Arrow || (stroke.Shape is { } gk2 && gk2.IsGraph()))
            && n == 5 && Same(1, 3))
        {
            return (0, 1);
        }

        if (stroke.Shape == ShapeKind.Arrow2 && n == 8 && Same(1, 3) && Same(4, 6))
        {
            return (1, 4);
        }

        return null;
    }

    /// <summary>
    /// Geometric bounding box of <paramref name="items"/> without stroke-width padding (<c>geoBox</c> in <c>app.js</c>).
    /// </summary>
    public static WorldRect GeoBox(IEnumerable<CanvasItem> items)
    {
        WorldRect box = WorldRect.Empty;
        foreach (CanvasItem item in items)
        {
            if (item.IsBoxItem)
            {
                box = box.Union(item.GeometryBounds);
            }
            else if (item is StrokeItem s)
            {
                for (int i = 0; i < s.Points.Count; i++)
                {
                    StrokePoint p = s.Points[i];
                    box = box.Union(p.X, p.Y);
                }
            }
        }

        return box;
    }

    /// <summary>
    /// Grid-alignment bounding box of <paramref name="items"/> (<c>gridBox</c> in <c>app.js</c>):
    /// box edges for images/text, <see cref="GraphMeta.Box"/> for graphs, shaft endpoints only for arrows
    /// (so arrowhead wings do not offset alignment), and stroke points otherwise.
    /// </summary>
    public static WorldRect GridBox(IReadOnlyList<CanvasItem> items)
    {
        WorldRect box = WorldRect.Empty;
        for (int idx = 0; idx < items.Count; idx++)
        {
            CanvasItem item = items[idx];
            if (item.IsBoxItem)
            {
                box = box.Union(item.GeometryBounds);
                continue;
            }

            if (item is not StrokeItem s)
            {
                continue;
            }

            if (s.Graph != null && !s.Graph.Box.IsEmpty)
            {
                box = box.Union(s.Graph.Box);
                continue;
            }

            var shaft = ShaftOf(s);
            if (shaft.HasValue)
            {
                StrokePoint a = s.Points[shaft.Value.StartIndex];
                StrokePoint b = s.Points[shaft.Value.EndIndex];
                box = box.Union(a.X, a.Y).Union(b.X, b.Y);
                continue;
            }

            // Legacy graph ticks/labels and note marks are excluded from grid box alignment
            if (s.IsGraphStroke || s.IsNoteMark)
            {
                continue;
            }

            for (int i = 0; i < s.Points.Count; i++)
            {
                StrokePoint p = s.Points[i];
                box = box.Union(p.X, p.Y);
            }
        }

        return !box.IsEmpty ? box : GeoBox(items);
    }

    /// <summary>
    /// Reference point that lands on the grid when moving or duplicating a selection (<c>snapRef</c> in <c>app.js</c>):
    /// if the selection contains a coordinate system, its origin (so axes and ticks align across sheets);
    /// otherwise the top-left corner of <see cref="GridBox"/>.
    /// </summary>
    public static Vector2 SnapReferencePoint(
        IReadOnlyList<CanvasItem> selectedItems,
        IReadOnlyList<CanvasItem>? allItems = null)
    {
        for (int i = 0; i < selectedItems.Count; i++)
        {
            if (selectedItems[i] is StrokeItem s && !string.IsNullOrEmpty(s.GroupId) && s.IsGraphStroke)
            {
                GraphMeta? data = GraphEngine.GetGraphData(s.GroupId, allItems ?? selectedItems);
                if (data != null)
                {
                    return data.Origin;
                }
            }
        }

        WorldRect gb = GridBox(selectedItems);
        return gb.IsEmpty ? Vector2.Zero : new Vector2(gb.Left, gb.Top);
    }

    /// <summary>
    /// Adjusts a move delta so <paramref name="referencePoint"/> lands strictly on a grid intersection.
    /// </summary>
    public static Vector2 SnapMoveDelta(
        PaperConfig paper,
        float tileZoomLevel,
        Vector2 referencePoint,
        Vector2 rawDelta)
    {
        float dx = SnapX(paper, tileZoomLevel, referencePoint.X + rawDelta.X) - referencePoint.X;
        float dy = SnapY(paper, tileZoomLevel, referencePoint.Y + rawDelta.Y) - referencePoint.Y;
        return new Vector2(dx, dy);
    }

    /// <summary>
    /// Computes the duplicate offset (+1 visible grid step, snapped onto the grid) matching <c>app.js</c> line 4222.
    /// </summary>
    public static Vector2 SnapDuplicateOffset(
        PaperConfig paper,
        float tileZoomLevel,
        Vector2 referencePoint)
    {
        float step = SnapStep(tileZoomLevel, paper.Pattern);
        float dx = SnapX(paper, tileZoomLevel, referencePoint.X + step) - referencePoint.X;
        float dy = SnapY(paper, tileZoomLevel, referencePoint.Y + step) - referencePoint.Y;
        return new Vector2(dx, dy);
    }

    /// <summary>
    /// Snaps a uniform selection scale factor so the dominant geometric right/bottom edge aligns
    /// with the visible grid (<c>snapScale</c> in <c>app.js</c> lines 2891–2898).
    /// </summary>
    public static float SnapScaleFactor(
        PaperConfig paper,
        float tileZoomLevel,
        WorldRect gridBox,
        Vector2 anchor,
        float rawScale)
    {
        float g = SnapStep(tileZoomLevel, paper.Pattern);
        float ex = gridBox.Right - anchor.X;
        float ey = gridBox.Bottom - anchor.Y;
        float extent = MathF.Max(ex, ey);
        bool useX = ex >= ey;
        float origin = useX ? anchor.X : anchor.Y;

        if (!(extent >= g * 0.5f))
        {
            return rawScale;
        }

        float target = SnapAxis(paper, tileZoomLevel, useX ? 0 : 1, origin + extent * rawScale);
        while (target <= origin + 1e-6f)
        {
            target += g;
        }

        return Math.Clamp((target - origin) / extent, 0.05f, 50f);
    }

    internal static float EffectiveZoom(DocumentState doc)
        => doc.TileZoomLevel > 0.001f ? doc.TileZoomLevel : doc.View.Zoom;
}
