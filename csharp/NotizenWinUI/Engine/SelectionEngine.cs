using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Summary of selection capabilities driving the floating selection bar (<c>#selbar</c>)
/// and single-shape geometry edit handles.
/// </summary>
public sealed record SelectionFacts(
    IReadOnlyList<CanvasItem> SelectedItems,
    bool HasStrokes,
    bool CanAttachNote,
    string? SingleGraphGroupId,
    StrokeItem? SingleEditShape);

/// <summary>
/// Common property summary extracted for the floating basic-shape restyle popup (<c>#shapePop</c>).
/// Nullable properties are <c>null</c> when the selected shapes have mixed values.
/// </summary>
public sealed record ShapePopInfo(
    bool CanShow,
    IReadOnlyList<StrokeItem> Shapes,
    string? CommonColorKey,
    float? CommonWidth,
    StrokeDashStyle? CommonDashStyle,
    bool ShowRoundedRow,
    bool? CommonRounded,
    ShapeSloppiness? CommonSloppiness,
    bool ShowFillRow,
    ShapeFillStyle? CommonFillStyle)
{
    public static readonly ShapePopInfo Hidden = new(
        CanShow: false,
        Shapes: Array.Empty<StrokeItem>(),
        CommonColorKey: null,
        CommonWidth: null,
        CommonDashStyle: null,
        ShowRoundedRow: false,
        CommonRounded: null,
        CommonSloppiness: null,
        ShowFillRow: false,
        CommonFillStyle: null);
}

/// <summary>
/// Y-band spatially accelerated polygon containment tester (1:1 port of <c>polyTester(P)</c> in <c>app.js</c>).
/// Partitions polygon edges into up to 64 horizontal bands so testing thousands of stroke samples is O(1) per sample.
/// </summary>
public sealed class FastPolygonTester
{
    private readonly Vector2[] _poly;
    private readonly float _y0;
    private readonly float _y1;
    private readonly float _bandHeight;
    private readonly int _bandCount;
    private readonly List<int>[] _bands; // interleaved edge endpoint index pairs (i, j)

    public FastPolygonTester(IReadOnlyList<Vector2> polygon)
    {
        int count = polygon.Count;
        _poly = new Vector2[count];

        float y0 = float.PositiveInfinity;
        float y1 = float.NegativeInfinity;
        for (int i = 0; i < count; i++)
        {
            Vector2 p = polygon[i];
            _poly[i] = p;
            if (p.Y < y0) y0 = p.Y;
            if (p.Y > y1) y1 = p.Y;
        }

        _y0 = y0;
        _y1 = y1;
        _bandCount = Math.Clamp(count >> 2, 1, 64);
        float span = y1 - y0;
        _bandHeight = span > 1e-6f ? span / _bandCount : 1f;
        _bands = new List<int>[_bandCount];
        for (int b = 0; b < _bandCount; b++)
            _bands[b] = new List<int>();

        if (count < 3) return;

        for (int i = 0, j = count - 1; i < count; j = i++)
        {
            float minY = MathF.Min(_poly[i].Y, _poly[j].Y);
            float maxY = MathF.Max(_poly[i].Y, _poly[j].Y);
            int a = BandIndex(minY);
            int b = BandIndex(maxY);
            for (int k = a; k <= b; k++)
            {
                _bands[k].Add(i);
                _bands[k].Add(j);
            }
        }
    }

    private int BandIndex(float y)
        => Math.Clamp((int)MathF.Floor((y - _y0) / _bandHeight), 0, _bandCount - 1);

    public bool Contains(float x, float y)
    {
        if (_poly.Length < 3 || !(y >= _y0 && y <= _y1))
            return false;

        List<int> edges = _bands[BandIndex(y)];
        bool inside = false;
        for (int q = 0; q < edges.Count; q += 2)
        {
            Vector2 pi = _poly[edges[q]];
            Vector2 pj = _poly[edges[q + 1]];
            if ((pi.Y > y) != (pj.Y > y) &&
                x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    public bool Contains(Vector2 pt) => Contains(pt.X, pt.Y);
}

/// <summary>
/// Complete 1:1 NoteApp v1.6.4 Lasso Selection, Group/Tape/Note Transitive Closure,
/// Transform Operations (Move, Scale with Grid Snap, Duplicate, Recolor+Opacity, Resize Width,
/// Orphan Note Cleanup), and Basic-Shape Restyling Detection (<c>#shapePop</c>).
/// </summary>
public static class SelectionEngine
{
    public const float MinScaleFactor = 0.05f;
    public const float MaxScaleFactor = 50f;
    public const float TapMaxScreenLength = 12f;
    public const float ScaleHandleRadiusDip = 9f;
    public const float ScaleHandleHitRadiusDip = 14f;

    // -------------------------------------------------------------------------
    // Polygon Containment & Hit-Testing
    // -------------------------------------------------------------------------

    /// <summary>Even-odd ray-cast point-in-polygon test (<c>pointInPoly</c> in <c>app.js</c>).</summary>
    public static bool PolyContains(float x, float y, IReadOnlyList<Vector2> polygon)
    {
        int n = polygon.Count;
        if (n < 3) return false;

        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Vector2 pi = polygon[i];
            Vector2 pj = polygon[j];
            if ((pi.Y > y) != (pj.Y > y) &&
                x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>Zero-allocation span overload of <see cref="PolyContains(float, float, IReadOnlyList{Vector2})"/>.</summary>
    public static bool PolyContains(float x, float y, ReadOnlySpan<Vector2> polygon)
    {
        int n = polygon.Length;
        if (n < 3) return false;

        bool inside = false;
        for (int i = 0, j = n - 1; i < n; j = i++)
        {
            Vector2 pi = polygon[i];
            Vector2 pj = polygon[j];
            if ((pi.Y > y) != (pj.Y > y) &&
                x < (pj.X - pi.X) * (y - pi.Y) / (pj.Y - pi.Y) + pi.X)
            {
                inside = !inside;
            }
        }
        return inside;
    }

    /// <summary>Euclidean distance from point <paramref name="p"/> to line segment <paramref name="a"/>–<paramref name="b"/>.</summary>
    public static float DistanceToSegment(Vector2 p, Vector2 a, Vector2 b)
    {
        float dx = b.X - a.X;
        float dy = b.Y - a.Y;
        float lenSq = dx * dx + dy * dy;
        float t = lenSq > 0f ? ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / lenSq : 0f;
        t = Math.Clamp(t, 0f, 1f);
        float rx = p.X - a.X - t * dx;
        float ry = p.Y - a.Y - t * dy;
        return MathF.Sqrt(rx * rx + ry * ry);
    }

    /// <summary>
    /// Hit-tests a stroke polyline against <paramref name="worldPt"/> with hit tolerance <paramref name="tolerance"/>
    /// (<c>hitStroke</c> in <c>app.js</c>).
    /// </summary>
    public static bool HitStroke(StrokeItem stroke, Vector2 worldPt, float tolerance)
    {
        if (stroke.Points.Count == 0)
            return false;

        WorldRect bounds = stroke.Bounds;
        if (bounds.IsEmpty)
        {
            stroke.RecomputeBounds();
            bounds = stroke.Bounds;
        }

        if (!bounds.IsNear(worldPt.X, worldPt.Y, tolerance))
            return false;

        float lim = tolerance + stroke.Width * 0.5f;
        List<StrokePoint> pts = stroke.Points;
        if (pts.Count == 1)
            return Vector2.Distance(worldPt, pts[0].Position) < lim;

        for (int i = 1; i < pts.Count; i++)
        {
            if (DistanceToSegment(worldPt, pts[i - 1].Position, pts[i].Position) < lim)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Nonzero-winding point-in-polygon test for filled shapes (matches Canvas2D <c>isPointInPath(fillGeo(it).P, x, y)</c>,
    /// so even double-pass sketchy filled shapes remain solidly hit-testable inside).
    /// </summary>
    public static bool PointInFilledShape(StrokeItem stroke, Vector2 worldPt)
    {
        if (stroke.FillStyle == ShapeFillStyle.None || stroke.Points.Count < 3)
            return false;

        WorldRect bounds = stroke.Bounds;
        if (!bounds.IsEmpty && !bounds.Contains(worldPt))
            return false;

        List<StrokePoint> pts = stroke.Points;
        int n = pts.Count;
        int winding = 0;

        for (int i = 0; i < n; i++)
        {
            Vector2 a = pts[i].Position;
            Vector2 b = pts[(i + 1) % n].Position;

            if (a.Y <= worldPt.Y)
            {
                if (b.Y > worldPt.Y && CrossZ(a, b, worldPt) > 0f)
                    winding++;
            }
            else
            {
                if (b.Y <= worldPt.Y && CrossZ(a, b, worldPt) < 0f)
                    winding--;
            }
        }

        return winding != 0;
    }

    private static float CrossZ(Vector2 a, Vector2 b, Vector2 p)
        => (b.X - a.X) * (p.Y - a.Y) - (p.X - a.X) * (b.Y - a.Y);

    /// <summary>
    /// Tests whether a single tap at <paramref name="worldPt"/> hits <paramref name="item"/>
    /// (box containment for text/images, stroke hit or filled-shape interior for strokes).
    /// </summary>
    public static bool HitItem(CanvasItem item, Vector2 worldPt, float zoom)
    {
        if (item.IsBoxItem)
            return item.GeometryBounds.Contains(worldPt);

        if (item is StrokeItem s)
        {
            float tol = 8f / MathF.Max(zoom, 0.01f);
            return HitStroke(s, worldPt, tol) ||
                   (s.FillStyle != ShapeFillStyle.None && PointInFilledShape(s, worldPt));
        }

        return false;
    }

    // -------------------------------------------------------------------------
    // Lasso Selection, Tap Selection & Transitive Group Expansion
    // -------------------------------------------------------------------------

    /// <summary>
    /// If the lasso gesture was a short tap (&lt; 12 DIP) directly on an Explanation/Note <c>"i"</c> badge,
    /// returns that note mark (matching <c>lassoBadge(P)</c> in <c>app.js</c>).
    /// </summary>
    public static StrokeItem? LassoTapNoteBadge(
        IReadOnlyList<Vector2> lassoWorldPts,
        IReadOnlyList<CanvasItem> items,
        float zoom)
    {
        if (lassoWorldPts.Count == 0) return null;
        float len = PolylineLength(lassoWorldPts);
        return len * MathF.Max(zoom, 0.01f) < TapMaxScreenLength
            ? NoteBadgeRenderer.NoteBadgeAt(items, lassoWorldPts[0], zoom)
            : null;
    }

    /// <summary>
    /// Executes lasso selection (tap-to-select when path length &lt; 12 DIP; otherwise fast Y-band polygon containment
    /// with the majority-of-points-inside rule for strokes and center-inside rule for text/images),
    /// then transitively expands via <see cref="WithGroups"/>.
    /// </summary>
    public static HashSet<string> LassoSelect(
        IReadOnlyList<Vector2> lassoWorldPts,
        IReadOnlyList<CanvasItem> items,
        float zoom)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (lassoWorldPts.Count == 0 || items.Count == 0)
            return ids;

        float safeZoom = MathF.Max(zoom, 0.01f);
        float len = PolylineLength(lassoWorldPts);

        if (len * safeZoom < TapMaxScreenLength)
            return TapSelect(lassoWorldPts[0], items, safeZoom);

        HashSet<string> openTapes = TapeEngine.GetOpenTapeIds(items);

        var lb = WorldRect.Empty;
        for (int i = 0; i < lassoWorldPts.Count; i++)
            lb = lb.Union(lassoWorldPts[i].X, lassoWorldPts[i].Y);

        var tester = new FastPolygonTester(lassoWorldPts);

        for (int idx = 0; idx < items.Count; idx++)
        {
            CanvasItem it = items[idx];
            if (!TapeEngine.IsItemShown(it, openTapes) || !it.Bounds.Intersects(lb))
                continue;

            if (it.IsBoxItem)
            {
                WorldRect gb = it.GeometryBounds;
                if (tester.Contains(gb.CenterX, gb.CenterY))
                    ids.Add(it.Id);
                continue;
            }

            if (it is StrokeItem s)
            {
                int n = s.Points.Count;
                if (n == 0) continue;

                int step = Math.Max(1, n / 40);
                int total = (n + step - 1) / step;
                int inside = 0;
                int tested = 0;

                for (int i = 0; i < n; i += step)
                {
                    tested++;
                    StrokePoint pt = s.Points[i];
                    if (tester.Contains(pt.X, pt.Y))
                        inside++;

                    if (inside * 2 >= total || (tested - inside) * 2 > total)
                        break;
                }

                if (inside * 2 >= total)
                    ids.Add(s.Id);
            }
        }

        return WithGroups(ids, items);
    }

    /// <summary>
    /// Selects the topmost visible item at <paramref name="worldPt"/> (including filled shapes)
    /// and expands it via <see cref="WithGroups"/>.
    /// </summary>
    public static HashSet<string> TapSelect(
        Vector2 worldPt,
        IReadOnlyList<CanvasItem> items,
        float zoom)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        HashSet<string> openTapes = TapeEngine.GetOpenTapeIds(items);

        for (int k = items.Count - 1; k >= 0; k--)
        {
            CanvasItem it = items[k];
            if (!TapeEngine.IsItemShown(it, openTapes))
                continue;

            if (HitItem(it, worldPt, zoom))
            {
                ids.Add(it.Id);
                break;
            }
        }

        return WithGroups(ids, items);
    }

    /// <summary>
    /// Transitively expands <paramref name="seedIds"/> to pull in:
    /// (1) all items sharing a <see cref="CanvasItem.GroupId"/> (graphs, custom shapes),
    /// (2) all items attached to a selected Washi-Tape via <see cref="CanvasItem.AttachedToId"/>, and
    /// (3) bidirectional coupling between Explanation/Note badges (<see cref="StrokeItem.IsNoteMark"/>)
    /// and every item marked by them (<c>AttachedToId == note.Id</c>).
    /// Matches <c>withGroups(ids)</c> in <c>app.js</c> with full fixed-point transitivity.
    /// </summary>
    public static HashSet<string> WithGroups(HashSet<string> seedIds, IReadOnlyList<CanvasItem> items)
    {
        if (seedIds.Count == 0 || items.Count == 0)
            return seedIds;

        HashSet<string>? noteMarkIds = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && s.IsNoteMark)
                (noteMarkIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(s.Id);
        }

        var groups = new HashSet<string>(StringComparer.Ordinal);
        bool changed;
        do
        {
            changed = false;

            // 1. Collect group IDs of currently selected items
            for (int i = 0; i < items.Count; i++)
            {
                CanvasItem it = items[i];
                if (!string.IsNullOrEmpty(it.GroupId) && seedIds.Contains(it.Id))
                    groups.Add(it.GroupId);
            }

            if (groups.Count > 0)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    CanvasItem it = items[i];
                    if (!string.IsNullOrEmpty(it.GroupId) && groups.Contains(it.GroupId))
                    {
                        if (seedIds.Add(it.Id)) changed = true;
                    }
                }
            }

            // 2. Marked item -> pulls in its Explanation/Note badge
            if (noteMarkIds != null)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    CanvasItem it = items[i];
                    if (it.AttachedToId != null && seedIds.Contains(it.Id) && noteMarkIds.Contains(it.AttachedToId))
                    {
                        if (seedIds.Add(it.AttachedToId)) changed = true;
                    }
                }
            }

            // 3. Selected Tape or Note badge -> pulls in all items attached to it (on)
            for (int i = 0; i < items.Count; i++)
            {
                CanvasItem it = items[i];
                if (it.AttachedToId != null && seedIds.Contains(it.AttachedToId))
                {
                    if (seedIds.Add(it.Id)) changed = true;
                }
            }
        }
        while (changed);

        return seedIds;
    }

    /// <summary>Creates a <see cref="SelectionState"/> for the given IDs, or <c>null</c> if none exist in <paramref name="items"/>.</summary>
    public static SelectionState? CreateSelection(
        IReadOnlySet<string> ids,
        IReadOnlyList<CanvasItem> items,
        bool isAuto = false)
    {
        if (ids.Count == 0) return null;

        var sel = new SelectionState { IsAuto = isAuto };
        var bb = WorldRect.Empty;

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (ids.Contains(it.Id))
            {
                sel.Ids.Add(it.Id);
                bb = bb.Union(it.Bounds);
            }
        }

        if (sel.Ids.Count == 0) return null;
        sel.Bounds = bb;
        return sel;
    }

    /// <summary>Recomputes bounds and strips deleted IDs from an active selection.</summary>
    public static SelectionState? RefreshSelection(SelectionState? selection, IReadOnlyList<CanvasItem> items)
        => selection == null || selection.IsEmpty ? null : CreateSelection(selection.Ids, items, selection.IsAuto);

    /// <summary>Returns true if <paramref name="worldPt"/> is inside the active selection's bounding box.</summary>
    public static bool HitSelectionBox(SelectionState? selection, Vector2 worldPt)
        => selection != null && !selection.IsEmpty && selection.Bounds.Contains(worldPt);

    /// <summary>Returns true if <paramref name="screenPt"/> hits the bottom-right uniform scale handle.</summary>
    public static bool HitScaleHandle(
        SelectionState? selection,
        Vector2 screenPt,
        ViewState view,
        ToolKind activeTool)
    {
        if (selection == null || selection.IsEmpty || (selection.IsAuto && activeTool == ToolKind.Shape))
            return false;

        Vector2 handleScreen = view.WorldToScreen(selection.Bounds.Right, selection.Bounds.Bottom);
        return Vector2.Distance(screenPt, handleScreen) <= ScaleHandleHitRadiusDip;
    }

    // -------------------------------------------------------------------------
    // Bounding Boxes & Grid-Snap Math (1:1 port of geoBox / shaftOf / gridBox / snapRef / snapScale)
    // -------------------------------------------------------------------------

    /// <summary>Union of visual bounds (<c>itemBox</c>) of <paramref name="items"/>.</summary>
    public static WorldRect ContentBox(IEnumerable<CanvasItem> items)
    {
        var box = WorldRect.Empty;
        foreach (CanvasItem it in items)
            box = box.Union(it.Bounds);
        return box;
    }

    /// <summary>Union of geometric bounds without stroke width padding (<c>geoBox</c> in <c>app.js</c>).</summary>
    public static WorldRect GeometryBox(IEnumerable<CanvasItem> items)
    {
        var box = WorldRect.Empty;
        foreach (CanvasItem it in items)
            box = box.Union(it.GeometryBounds);
        return box;
    }

    /// <summary>
    /// Extracts the shaft start and tip point indices for arrows and coordinate axes
    /// (exact port of <c>shaftOf(it)</c> in <c>app.js</c> lines 1906-1922).
    /// </summary>
    public static (int StartIndex, int EndIndex)? ShaftOf(StrokeItem stroke)
    {
        List<StrokePoint> p = stroke.Points;
        int n = p.Count;
        ShapeKind? k = stroke.Shape;
        if (!k.HasValue || n < 2) return null;

        bool Same(int i, int j)
            => i >= 0 && j >= 0 && i < n && j < n && p[i].X == p[j].X && p[i].Y == p[j].Y;

        if (stroke.FilledRanges != null && stroke.FilledRanges.Count > 0)
        {
            int TipIndex(PointRange r)
            {
                if (r.Start < 0 || r.End >= n || r.Start > r.End) return -1;
                int best = -1;
                float maxDist = -1f;
                Vector2 notch = p[r.Start].Position;
                for (int i = r.Start; i <= r.End; i++)
                {
                    float d = Vector2.Distance(p[i].Position, notch);
                    if (d > maxDist)
                    {
                        maxDist = d;
                        best = i;
                    }
                }
                return best;
            }

            if (k == ShapeKind.Arrow2 && stroke.FilledRanges.Count == 2)
            {
                int a = TipIndex(stroke.FilledRanges[0]);
                int b = TipIndex(stroke.FilledRanges[1]);
                return a >= 0 && b >= 0 ? (a, b) : null;
            }

            if (k == ShapeKind.Arrow || k.Value.IsGraph())
            {
                int b = TipIndex(stroke.FilledRanges[0]);
                return b >= 0 ? (0, b) : null;
            }

            return null;
        }

        // Legacy 5-point arrow / 8-point double arrow format
        if ((k == ShapeKind.Arrow || k.Value.IsGraph()) && n == 5 && Same(1, 3))
            return (0, 1);

        if (k == ShapeKind.Arrow2 && n == 8 && Same(1, 3) && Same(4, 6))
            return (1, 4);

        return null;
    }

    /// <summary>
    /// Computes the grid-alignment bounding box (images/text edges, graph dragged box, arrow shafts without protruding wings,
    /// excluding note marks). Exact port of <c>gridBox(items)</c> in <c>app.js</c>.
    /// </summary>
    public static WorldRect GridBox(IEnumerable<CanvasItem> items)
    {
        var box = WorldRect.Empty;
        foreach (CanvasItem it in items)
        {
            if (it.IsBoxItem)
            {
                box = box.Union(it.GeometryBounds);
                continue;
            }

            if (it is StrokeItem s)
            {
                if (s.Graph != null && !s.Graph.Box.IsEmpty)
                {
                    box = box.Union(s.Graph.Box);
                    continue;
                }

                var shaft = ShaftOf(s);
                if (shaft.HasValue)
                {
                    Vector2 a = s.Points[shaft.Value.StartIndex].Position;
                    Vector2 b = s.Points[shaft.Value.EndIndex].Position;
                    box = box.Union(a.X, a.Y).Union(b.X, b.Y);
                    continue;
                }

                if (s.IsGraphStroke || s.IsNoteMark)
                    continue;

                box = box.Union(s.GeometryBounds);
            }
        }

        return !box.IsEmpty ? box : GeometryBox(items);
    }

    /// <summary>
    /// Returns the grid-snap reference point for moving/duplicating a selection:
    /// the coordinate origin if a graph is selected, otherwise the top-left corner of <see cref="GridBox"/>.
    /// </summary>
    public static Vector2 SnapReferencePoint(
        IReadOnlyList<CanvasItem> selectedItems,
        IReadOnlyList<CanvasItem> allItems)
    {
        for (int i = 0; i < selectedItems.Count; i++)
        {
            if (selectedItems[i] is StrokeItem s && !string.IsNullOrEmpty(s.GroupId) && s.IsGraphStroke)
            {
                GraphMeta? gm = FindGraphMeta(s.GroupId, allItems);
                if (gm != null) return gm.Origin;
            }
        }

        WorldRect gb = GridBox(selectedItems);
        return gb.IsEmpty ? Vector2.Zero : new Vector2(gb.Left, gb.Top);
    }

    /// <summary>Snaps a single coordinate along <paramref name="axis"/> (0 = X, 1 = Y) to the visible grid.</summary>
    public static float SnapAxis(PaperConfig paper, float tileZoomLevel, int axis, float value)
    {
        float step = PaperConfig.VisibleSnapStep(tileZoomLevel, paper.Pattern);
        float origin = paper.GridOrigin(axis, value, paper.Pattern);
        return origin + MathF.Floor((value - origin) / step + 0.5f) * step;
    }

    /// <summary>Snaps a move delta so the selection's <see cref="SnapReferencePoint"/> lands cleanly on a visible grid point.</summary>
    public static Vector2 ComputeSnappedMoveDelta(
        Vector2 rawDelta,
        IReadOnlyList<CanvasItem> selectedItems,
        IReadOnlyList<CanvasItem> allItems,
        PaperConfig paper,
        float tileZoomLevel)
    {
        Vector2 r = SnapReferencePoint(selectedItems, allItems);
        float dx = SnapAxis(paper, tileZoomLevel, 0, r.X + rawDelta.X) - r.X;
        float dy = SnapAxis(paper, tileZoomLevel, 1, r.Y + rawDelta.Y) - r.Y;
        return new Vector2(dx, dy);
    }

    /// <summary>
    /// Snaps uniform scaling so the geometric right edge (or bottom edge for tall selections) lands on the visible grid.
    /// Exact port of <c>snapScale(a)</c> in <c>app.js</c> lines 2891-2898.
    /// </summary>
    public static float ComputeSnappedScale(
        float rawScale,
        Vector2 anchor,
        WorldRect selectionGridBox,
        PaperConfig paper,
        float tileZoomLevel)
    {
        float clamped = Math.Clamp(rawScale, MinScaleFactor, MaxScaleFactor);
        if (selectionGridBox.IsEmpty) return clamped;

        float step = PaperConfig.VisibleSnapStep(tileZoomLevel, paper.Pattern);
        float ex = selectionGridBox.Right - anchor.X;
        float ey = selectionGridBox.Bottom - anchor.Y;
        float extent = MathF.Max(ex, ey);
        bool horizontal = ex >= ey;
        float o = horizontal ? anchor.X : anchor.Y;

        if (!(extent >= step * 0.5f))
            return clamped;

        float target = SnapAxis(paper, tileZoomLevel, horizontal ? 0 : 1, o + extent * clamped);
        while (target <= o + 1e-6f)
            target += step;

        return Math.Clamp((target - o) / extent, MinScaleFactor, MaxScaleFactor);
    }

    // -------------------------------------------------------------------------
    // Transform & Edit Operations (1:1 port of transformItem / sDup / sColor / sSize / sDel / dropOrphanNotes)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns a cloned copy of <paramref name="item"/> uniformly scaled by <paramref name="scale"/>
    /// around <paramref name="origin"/> and translated by <paramref name="delta"/>.
    /// Matches <c>transformItem</c> in <c>app.js</c> lines 1987-1997.
    /// </summary>
    public static CanvasItem TransformItem(CanvasItem item, float scale, Vector2 origin, Vector2 delta)
    {
        float Fx(float x) => origin.X + (x - origin.X) * scale + delta.X;
        float Fy(float y) => origin.Y + (y - origin.Y) * scale + delta.Y;
        Vector2 Fp(Vector2 v) => new(Fx(v.X), Fy(v.Y));

        if (item is StrokeItem s)
        {
            var clone = (StrokeItem)s.DeepClone();
            List<StrokePoint> pts = clone.Points;
            for (int i = 0; i < pts.Count; i++)
            {
                StrokePoint p = pts[i];
                pts[i] = new StrokePoint(Fx(p.X), Fy(p.Y), p.Pressure);
            }

            clone.Width = s.Width * scale;
            clone.RecomputeBounds();

            if (clone.Graph != null)
            {
                GraphMeta g = clone.Graph;
                if (!g.Box.IsEmpty)
                    g.Box = WorldRect.FromPoints(Fx(g.Box.Left), Fy(g.Box.Top), Fx(g.Box.Right), Fy(g.Box.Bottom));
                g.Origin = Fp(g.Origin);
                g.ScaleFactor = (g.ScaleFactor > 0f ? g.ScaleFactor : 1f) * scale;
            }

            if (clone.ShapeMeta != null)
            {
                clone.ShapeMeta.A = Fp(clone.ShapeMeta.A);
                clone.ShapeMeta.B = Fp(clone.ShapeMeta.B);
                if (clone.ShapeMeta.BendMidpoint.HasValue)
                    clone.ShapeMeta.BendMidpoint = Fp(clone.ShapeMeta.BendMidpoint.Value);
            }

            return clone;
        }

        if (item is TextItem tx)
        {
            var clone = (TextItem)tx.DeepClone();
            clone.X = Fx(tx.X);
            clone.Y = Fy(tx.Y);
            clone.Width = tx.Width * scale;
            clone.Height = tx.Height * scale;
            clone.FontSize = tx.FontSize * scale;
            return clone;
        }

        if (item is ImageItem img)
        {
            var clone = (ImageItem)img.DeepClone();
            clone.X = Fx(img.X);
            clone.Y = Fy(img.Y);
            clone.Width = img.Width * scale;
            clone.Height = img.Height * scale;
            return clone;
        }

        return item.DeepClone();
    }

    /// <summary>Moves all selected items by <paramref name="delta"/>, returning a new immutable snapshot list.</summary>
    public static List<CanvasItem> MoveSelection(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        Vector2 delta)
    {
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            next.Add(selectedIds.Contains(it.Id)
                ? TransformItem(it, 1f, Vector2.Zero, delta)
                : it);
        }
        return next;
    }

    /// <summary>Uniformly scales all selected items by <paramref name="scale"/> around <paramref name="anchor"/>.</summary>
    public static List<CanvasItem> ScaleSelection(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        float scale,
        Vector2 anchor)
    {
        float clamped = Math.Clamp(scale, MinScaleFactor, MaxScaleFactor);
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            next.Add(selectedIds.Contains(it.Id)
                ? TransformItem(it, clamped, anchor, Vector2.Zero)
                : it);
        }
        return next;
    }

    /// <summary>
    /// Duplicates all selected items offset by +1 visible grid step (when <paramref name="snapToGrid"/> is enabled)
    /// or <c>24 / zoom</c> world units, remapping IDs, <c>AttachedToId</c> parent references within the selection,
    /// and fresh <c>GroupId</c>s. Splices image copies after existing images and appends non-images at the end.
    /// Exact 1:1 port of <c>#sDup</c> in <c>app.js</c> lines 4218-4233.
    /// </summary>
    public static List<CanvasItem> DuplicateSelection(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        float zoom,
        bool snapToGrid,
        PaperConfig paper,
        float tileZoomLevel,
        out HashSet<string> duplicatedIds)
    {
        duplicatedIds = new HashSet<string>(StringComparer.Ordinal);
        var selected = new List<CanvasItem>();
        for (int i = 0; i < items.Count; i++)
        {
            if (selectedIds.Contains(items[i].Id))
                selected.Add(items[i]);
        }

        if (selected.Count == 0)
            return new List<CanvasItem>(items);

        float safeZoom = MathF.Max(zoom, 0.01f);
        Vector2 offset;
        if (snapToGrid)
        {
            Vector2 r = SnapReferencePoint(selected, items);
            float st = PaperConfig.VisibleSnapStep(tileZoomLevel, paper.Pattern);
            offset = new Vector2(
                SnapAxis(paper, tileZoomLevel, 0, r.X + st) - r.X,
                SnapAxis(paper, tileZoomLevel, 1, r.Y + st) - r.Y);
        }
        else
        {
            float d = 24f / safeZoom;
            offset = new Vector2(d, d);
        }

        var idMap = new Dictionary<string, string>(selected.Count, StringComparer.Ordinal);
        for (int i = 0; i < selected.Count; i++)
            idMap[selected[i].Id] = IdGenerator.NewId();

        var groupMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var imageCopies = new List<ImageItem>();
        var otherCopies = new List<CanvasItem>();

        for (int i = 0; i < selected.Count; i++)
        {
            CanvasItem orig = selected[i];
            CanvasItem copy = TransformItem(orig, 1f, Vector2.Zero, offset);
            copy.Id = idMap[orig.Id];
            duplicatedIds.Add(copy.Id);

            if (copy.AttachedToId != null && idMap.TryGetValue(copy.AttachedToId, out string? mappedParent))
                copy.AttachedToId = mappedParent;

            if (!string.IsNullOrEmpty(copy.GroupId))
            {
                if (!groupMap.TryGetValue(copy.GroupId, out string? mappedGroup))
                {
                    mappedGroup = IdGenerator.NewId();
                    groupMap[copy.GroupId] = mappedGroup;
                }
                copy.GroupId = mappedGroup;
            }

            if (copy is ImageItem imgCopy)
                imageCopies.Add(imgCopy);
            else
                otherCopies.Add(copy);
        }

        // Splice image copies right after existing images, then append non-images at the end
        List<CanvasItem> withImgs = SpliceImages(items, imageCopies);
        double baseOrder = withImgs.Count > 0 ? withImgs[^1].Order : 0.0;
        for (int i = 0; i < otherCopies.Count; i++)
        {
            otherCopies[i].Order = baseOrder + i + 1;
            withImgs.Add(otherCopies[i]);
        }

        return withImgs;
    }

    /// <summary>
    /// Applies active tool color and opacity (Pen, Highlighter, or Tape) to all selected non-note strokes
    /// (exact port of <c>#sColor</c> in <c>app.js</c> lines 4236-4244).
    /// </summary>
    public static List<CanvasItem> ApplyColorAndOpacity(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        AppSettings settings)
    {
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!selectedIds.Contains(it.Id) || it is not StrokeItem s || s.IsNoteMark)
            {
                next.Add(it);
                continue;
            }

            var clone = (StrokeItem)s.DeepClone();
            if (clone.IsTape)
            {
                clone.ColorKey = settings.TapeColor;
            }
            else if (clone.IsHighlighter)
            {
                clone.ColorKey = settings.HighlighterColor;
                clone.CustomOpacity = MathF.Abs(settings.HighlighterOpacity - AppPalette.HighlighterAlphaLight) > 1e-4f
                    ? settings.HighlighterOpacity
                    : null;
            }
            else
            {
                clone.ColorKey = settings.PenColor;
                clone.CustomOpacity = MathF.Abs(settings.PenOpacity - AppPalette.PenAlphaDefault) > 1e-4f
                    ? settings.PenOpacity
                    : null;
            }

            next.Add(clone);
        }

        return next;
    }

    /// <summary>
    /// Applies active tool stroke width (Pen, Highlighter, or Tape) to all selected non-note strokes
    /// and recomputes their bounds (exact port of <c>#sSize</c> in <c>app.js</c> lines 4245-4251).
    /// </summary>
    public static List<CanvasItem> ApplyStrokeWidth(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        AppSettings settings)
    {
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!selectedIds.Contains(it.Id) || it is not StrokeItem s || s.IsNoteMark)
            {
                next.Add(it);
                continue;
            }

            var clone = (StrokeItem)s.DeepClone();
            clone.Width = clone.IsTape
                ? settings.TapeWidth
                : clone.IsHighlighter
                    ? settings.HighlighterWidth
                    : settings.PenWidth;
            clone.RecomputeBounds();
            next.Add(clone);
        }

        return next;
    }

    /// <summary>
    /// Deletes all items in <paramref name="selectedIds"/> and automatically drops any orphaned Explanation/Note marks.
    /// </summary>
    public static List<CanvasItem> DeleteSelection(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds,
        out List<StrokeItem> droppedOrphanNotes)
    {
        var remaining = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (!selectedIds.Contains(items[i].Id))
                remaining.Add(items[i]);
        }

        return DropOrphanNotes(items, remaining, out droppedOrphanNotes);
    }

    /// <summary>
    /// Removes Explanation/Note marks whose last attached target item disappeared between
    /// <paramref name="previous"/> and <paramref name="next"/> (<c>dropOrphanNotes</c> in <c>app.js</c>).
    /// </summary>
    public static List<CanvasItem> DropOrphanNotes(
        IReadOnlyList<CanvasItem> previous,
        List<CanvasItem> next,
        out List<StrokeItem> droppedNotes)
        => DocumentState.DropOrphanNotes(previous, next, out droppedNotes);

    // -------------------------------------------------------------------------
    // Restylable-Shapes Detection & #shapePop Common Property Extraction
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns <see cref="StrokeItem.ShapeMeta"/> if present, or reconstructs corner/endpoint metadata
    /// from legacy basic shapes that lack <c>sh</c> (exact port of <c>shOf(it)</c> in <c>app.js</c>).
    /// </summary>
    public static ShapeMeta? InferShapeMeta(StrokeItem item)
    {
        if (item.ShapeMeta != null)
            return item.ShapeMeta;

        if (item.Shape is not { } kind || !kind.IsBasic() || item.Points.Count < 2)
            return null;

        static ShapeMeta? Keep(Vector2 a, Vector2 b)
            => Vector2.Distance(a, b) > 4f
                ? new ShapeMeta { A = a, B = b, Rounded = false, Sloppiness = ShapeSloppiness.Exact, Seed = 1u }
                : null;

        List<StrokePoint> p = item.Points;
        int n = p.Count;

        if (kind.IsLine())
        {
            if (kind == ShapeKind.Line)
                return Keep(p[0].Position, p[n - 1].Position);

            var sh = ShaftOf(item);
            return sh.HasValue ? Keep(p[sh.Value.StartIndex].Position, p[sh.Value.EndIndex].Position) : null;
        }

        if ((kind == ShapeKind.Rect && n == 5) || (kind == ShapeKind.RTri && n == 4))
            return Keep(p[0].Position, p[2].Position);

        WorldRect g = item.GeometryBounds;
        if (g.IsEmpty)
        {
            item.RecomputeBounds();
            g = item.GeometryBounds;
        }
        return g.IsEmpty ? null : Keep(new Vector2(g.Left, g.Top), new Vector2(g.Right, g.Bottom));
    }

    /// <summary>
    /// True if <paramref name="item"/> is an ungrouped basic geometric shape eligible for lossless restyling
    /// (exact port of <c>restylable</c> in <c>app.js</c> line 2272).
    /// </summary>
    public static bool IsRestylable(CanvasItem? item)
        => item is StrokeItem s
           && s.Shape is { } kind
           && kind.IsBasic()
           && string.IsNullOrEmpty(s.GroupId)
           && !s.IsTape
           && !s.IsNoteMark
           && InferShapeMeta(s) != null;

    /// <summary>True if <paramref name="item"/> is a restylable line/arrow that supports midpoint bending.</summary>
    public static bool IsBendable(CanvasItem? item)
        => IsRestylable(item) && ((StrokeItem)item!).Shape!.Value.IsLine();

    /// <summary>
    /// If exactly one coordinate system / graph is present in <paramref name="selectedIds"/>
    /// (other non-graph items may also be selected), returns its <c>GroupId</c>; otherwise <c>null</c>.
    /// Exact port of <c>selGraph()</c> in <c>app.js</c> line 3912.
    /// </summary>
    public static string? GetSingleGraphGroupId(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> selectedIds)
    {
        string? groupId = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && selectedIds.Contains(s.Id) &&
                !string.IsNullOrEmpty(s.GroupId) && s.IsGraphStroke)
            {
                if (groupId != null && !string.Equals(groupId, s.GroupId, StringComparison.Ordinal))
                    return null;
                groupId = s.GroupId;
            }
        }

        return groupId != null && FindGraphMeta(groupId, items) != null ? groupId : null;
    }

    /// <summary>Computes toolbar visibility facts for <paramref name="selection"/> (<c>selFacts</c> in <c>app.js</c>).</summary>
    public static SelectionFacts GetSelectionFacts(
        SelectionState? selection,
        IReadOnlyList<CanvasItem> items)
    {
        if (selection == null || selection.IsEmpty)
            return new SelectionFacts(Array.Empty<CanvasItem>(), false, false, null, null);

        var sel = new List<CanvasItem>(selection.Ids.Count);
        bool hasStrokes = false;
        bool canNote = false;

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!selection.Ids.Contains(it.Id)) continue;
            sel.Add(it);

            if (it is StrokeItem s)
            {
                hasStrokes = true;
                if (!s.IsTape) canNote = true;
            }
            else
            {
                canNote = true;
            }
        }

        StrokeItem? singleEdit = sel.Count == 1 && IsRestylable(sel[0]) ? (StrokeItem)sel[0] : null;
        string? graphGroup = GetSingleGraphGroupId(items, selection.Ids);
        return new SelectionFacts(sel, hasStrokes, canNote, graphGroup, singleEdit);
    }

    /// <summary>
    /// Returns true if the floating basic-shape restyle popup (<c>#shapePop</c>) should be shown:
    /// non-empty manual lasso selection outside the Shape tool where EVERY selected item is restylable.
    /// Exact port of <c>popShapes()</c> in <c>app.js</c> line 3817.
    /// </summary>
    public static bool CanShowShapePop(
        SelectionState? selection,
        IReadOnlyList<CanvasItem> items,
        ToolKind activeTool)
    {
        if (selection == null || selection.IsEmpty || selection.IsAuto || activeTool == ToolKind.Shape)
            return false;

        int found = 0;
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!selection.Ids.Contains(it.Id)) continue;
            if (!IsRestylable(it)) return false;
            found++;
        }

        return found > 0;
    }

    /// <summary>
    /// Extracts common color, stroke width, dash style, rounded corners, sloppiness, and fill style
    /// across all selected restylable shapes for <c>#shapePop</c> (exact port of <c>placeShapePop</c>).
    /// </summary>
    public static ShapePopInfo ExtractShapePopInfo(
        SelectionState? selection,
        IReadOnlyList<CanvasItem> items,
        ToolKind activeTool)
    {
        if (selection == null || selection.IsEmpty || selection.IsAuto || activeTool == ToolKind.Shape)
            return ShapePopInfo.Hidden;

        var shapes = new List<StrokeItem>(selection.Ids.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!selection.Ids.Contains(it.Id)) continue;
            if (!IsRestylable(it)) return ShapePopInfo.Hidden;
            shapes.Add((StrokeItem)it);
        }

        if (shapes.Count == 0)
            return ShapePopInfo.Hidden;

        string? commonColor = shapes[0].ColorKey;
        int commonWidthCents = (int)MathF.Round(shapes[0].Width * 100f);
        bool widthMixed = false;
        StrokeDashStyle? commonDash = shapes[0].DashStyle;
        ShapeSloppiness? commonSl = InferShapeMeta(shapes[0])!.Sloppiness;

        bool hasClosed = false;
        bool? commonRounded = null;
        bool roundedMixed = false;

        bool hasFillable = false;
        ShapeFillStyle? commonFill = null;
        bool fillMixed = false;

        for (int i = 0; i < shapes.Count; i++)
        {
            StrokeItem s = shapes[i];
            ShapeKind kind = s.Shape!.Value;
            ShapeMeta meta = InferShapeMeta(s)!;

            if (commonColor != null && !string.Equals(commonColor, s.ColorKey, StringComparison.Ordinal))
                commonColor = null;

            if (!widthMixed && (int)MathF.Round(s.Width * 100f) != commonWidthCents)
                widthMixed = true;

            if (commonDash.HasValue && commonDash.Value != s.DashStyle)
                commonDash = null;

            if (commonSl.HasValue && commonSl.Value != meta.Sloppiness)
                commonSl = null;

            if (kind.IsClosedPolygon())
            {
                if (!hasClosed)
                {
                    hasClosed = true;
                    commonRounded = meta.Rounded;
                }
                else if (!roundedMixed && commonRounded != meta.Rounded)
                {
                    roundedMixed = true;
                    commonRounded = null;
                }
            }

            if (kind.SupportsFill())
            {
                if (!hasFillable)
                {
                    hasFillable = true;
                    commonFill = s.FillStyle;
                }
                else if (!fillMixed && commonFill != s.FillStyle)
                {
                    fillMixed = true;
                    commonFill = null;
                }
            }
        }

        return new ShapePopInfo(
            CanShow: true,
            Shapes: shapes,
            CommonColorKey: commonColor,
            CommonWidth: widthMixed ? null : commonWidthCents / 100f,
            CommonDashStyle: commonDash,
            ShowRoundedRow: hasClosed,
            CommonRounded: hasClosed && !roundedMixed ? commonRounded : null,
            CommonSloppiness: commonSl,
            ShowFillRow: hasFillable,
            CommonFillStyle: hasFillable && !fillMixed ? commonFill : null);
    }

    // -------------------------------------------------------------------------
    // Live Overlay Rendering (Lasso Polygon + Selection Frame & Scale Handle)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Draws the live lasso polygon in world space (translucent blue fill + dashed blue border).
    /// </summary>
    public static void DrawLassoOverlay(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<Vector2> lassoWorldPts,
        float zoom,
        bool dark)
    {
        if (lassoWorldPts.Count < 2) return;

        float safeZoom = MathF.Max(zoom, 0.01f);
        Color blue = AppPalette.SelectionBlue(dark);

        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(lassoWorldPts[0]);
        for (int i = 1; i < lassoWorldPts.Count; i++)
            pb.AddLine(lassoWorldPts[i]);
        pb.EndFigure(CanvasFigureLoop.Closed);

        using CanvasGeometry geom = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geom, AppPalette.SelectionLassoFill);

        float strokeW = 1.5f / safeZoom;
        using var dashStyle = new CanvasStrokeStyle
        {
            CustomDashStyle = [6f / 1.5f, 5f / 1.5f],
            LineJoin = CanvasLineJoin.Round
        };
        ds.DrawGeometry(geom, blue, strokeW, dashStyle);
    }

    /// <summary>
    /// Draws the dashed blue selection rectangle and bottom-right uniform scale handle in world space.
    /// </summary>
    public static void DrawSelectionFrame(
        CanvasDrawingSession ds,
        SelectionState selection,
        float zoom,
        bool dark,
        ToolKind activeTool,
        Vector2? moveDelta = null,
        (float Scale, Vector2 Anchor)? liveScale = null)
    {
        if (selection.IsEmpty || selection.Bounds.IsEmpty)
            return;

        float safeZoom = MathF.Max(zoom, 0.01f);
        float a0 = selection.Bounds.Left;
        float b0 = selection.Bounds.Top;
        float a1 = selection.Bounds.Right;
        float b1 = selection.Bounds.Bottom;

        if (moveDelta.HasValue)
        {
            a0 += moveDelta.Value.X;
            a1 += moveDelta.Value.X;
            b0 += moveDelta.Value.Y;
            b1 += moveDelta.Value.Y;
        }
        else if (liveScale.HasValue)
        {
            Vector2 anchor = liveScale.Value.Anchor;
            float s = liveScale.Value.Scale;
            a0 = anchor.X + (a0 - anchor.X) * s;
            b0 = anchor.Y + (b0 - anchor.Y) * s;
            a1 = anchor.X + (a1 - anchor.X) * s;
            b1 = anchor.Y + (b1 - anchor.Y) * s;
        }

        Color blue = AppPalette.SelectionBlue(dark);
        float strokeW = 1.5f / safeZoom;
        using var dashStyle = new CanvasStrokeStyle
        {
            CustomDashStyle = [6f / 1.5f, 5f / 1.5f]
        };

        float rx = MathF.Min(a0, a1);
        float ry = MathF.Min(b0, b1);
        float rw = MathF.Abs(a1 - a0);
        float rh = MathF.Abs(b1 - b0);
        ds.DrawRectangle(rx, ry, rw, rh, blue, strokeW, dashStyle);

        if (!(selection.IsAuto && activeTool == ToolKind.Shape))
        {
            float handleR = ScaleHandleRadiusDip / safeZoom;
            ds.FillCircle(a1, b1, handleR, blue);
            ds.DrawCircle(a1, b1, handleR, Color.FromArgb(255, 255, 255, 255), 2f / safeZoom);
        }
    }

    // -------------------------------------------------------------------------
    // Internal Helpers
    // -------------------------------------------------------------------------

    private static float PolylineLength(IReadOnlyList<Vector2> pts)
    {
        float len = 0f;
        for (int i = 1; i < pts.Count; i++)
            len += Vector2.Distance(pts[i], pts[i - 1]);
        return len;
    }

    private static GraphMeta? FindGraphMeta(string groupId, IReadOnlyList<CanvasItem> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s &&
                string.Equals(s.GroupId, groupId, StringComparison.Ordinal) &&
                s.Graph != null && !s.Graph.Box.IsEmpty)
            {
                return s.Graph;
            }
        }
        return null;
    }

    private static List<CanvasItem> SpliceImages(IReadOnlyList<CanvasItem> items, List<ImageItem> added)
    {
        if (added.Count == 0)
            return new List<CanvasItem>(items);

        int k = 0;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].ItemKind == ItemKind.Image)
                k = i + 1;
        }

        double lo = k > 0 ? items[k - 1].Order : (items.Count > 0 ? items[0].Order - added.Count - 1 : 0.0);
        double hi = k < items.Count ? items[k].Order : lo + added.Count + 1;

        for (int m = 0; m < added.Count; m++)
            added[m].Order = lo + (hi - lo) * (m + 1) / (added.Count + 1);

        var next = new List<CanvasItem>(items.Count + added.Count);
        for (int i = 0; i < k; i++) next.Add(items[i]);
        for (int i = 0; i < added.Count; i++) next.Add(added[i]);
        for (int i = k; i < items.Count; i++) next.Add(items[i]);
        return next;
    }
}
