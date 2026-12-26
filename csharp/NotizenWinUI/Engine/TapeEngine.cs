using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using NotizenWinUI.Models;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Engine;

/// <summary>
/// Computed placement of a single stamped Washi-Tape motif or accent along a tape centerline.
/// Exposed for deterministic geometry verification and testing.
/// </summary>
public readonly record struct MotifStampPlacement(
    bool IsAccent,
    Vector2 Position,
    float AngleRadians,
    float WorldHeight,
    bool RequiresEndClip);

/// <summary>
/// Complete 1:1 NoteApp v1.6.4 Washi-Tape engine:
/// torn/jagged ends, subtle drop shadow, translucent dashed outline when uncovered,
/// all 7 patterns (<c>uni</c>, <c>streifen</c>, <c>punkte</c>, <c>karo</c>, and the 3 motif figures
/// <c>kitty</c>, <c>hund</c>, <c>kuro</c> stamped upright along the centerline),
/// Z-order (<see cref="GetPaintOrder"/>), swatch rendering (<see cref="DrawTapeSwatch"/>),
/// and hit-testing (<see cref="TapeAt"/>).
/// </summary>
public sealed class TapeEngine : IDisposable
{
    private const float PatternTileWorldSize = 16f;
    private const int MaxMotifBitmaps = 48;

    private static readonly Color PatternInkColor = Color.FromArgb(107, 255, 255, 255); // rgba(255,255,255,0.42)
    private static readonly Color WhiteColor = Color.FromArgb(255, 255, 255, 255);

    private readonly record struct MotifSpec(float Width, float AccentWidth, string DefaultColorHex);

    private static readonly MotifSpec KittySpec = new(1.42f, 1.40f, "#f4a7b9");
    private static readonly MotifSpec HundSpec = new(1.95f, 1.00f, "#8ec5ef");
    private static readonly MotifSpec KuroSpec = new(1.16f, 0.90f, "#c4a9ea");

    private sealed class PatternEntry : IDisposable
    {
        public required CanvasRenderTarget Target { get; init; }
        public required CanvasImageBrush Brush { get; init; }

        public void Dispose()
        {
            Brush.Dispose();
            Target.Dispose();
        }
    }

    private sealed class MotifBitmapEntry : IDisposable
    {
        public required CanvasRenderTarget Target { get; init; }
        public required int Px { get; init; }
        public required int Width { get; init; }
        public required int Height { get; init; }

        public void Dispose() => Target.Dispose();
    }

    private readonly record struct PatternCacheKey(TapePattern Pattern, int HalfScale);
    private readonly record struct MotifCacheKey(TapePattern Pattern, bool IsAccent, int Px);

    // Per-StrokeItem simplified centerline Q (auto-collected when StrokeItem is GC'd)
    private static readonly ConditionalWeakTable<StrokeItem, Vector2[]> CenterlineCache = new();

    private CanvasDevice? _cachedDevice;
    private readonly Dictionary<PatternCacheKey, PatternEntry> _patternCache = new();
    private readonly Dictionary<MotifCacheKey, MotifBitmapEntry> _motifCache = new();
    private readonly LinkedList<MotifCacheKey> _motifLru = new();

    private readonly CanvasStrokeStyle _buttRoundStyle = new()
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Round
    };

    private readonly CanvasStrokeStyle _roundRoundStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    private readonly CanvasStrokeStyle _uncoveredDashStyle = new()
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        DashCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Round,
        // Win2D CustomDashStyle is in multiples of strokeWidth (5/1.3 and 4/1.3 -> 5 DIP dash, 4 DIP gap)
        CustomDashStyle = [5f / 1.3f, 4f / 1.3f]
    };

    private bool _disposed;

    // -------------------------------------------------------------------------
    // Z-Order & Visibility (1:1 port of tapeInfo / paintOrder / shown in app.js)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the IDs of all currently uncovered tapes (<c>IsTape &amp;&amp; !IsTapeCovered</c>).
    /// Items attached to any open tape via <see cref="CanvasItem.AttachedToId"/> are hidden.
    /// </summary>
    public static HashSet<string> GetOpenTapeIds(IReadOnlyList<CanvasItem> items)
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && s.IsTape && !s.IsTapeCovered)
                open.Add(s.Id);
        }
        return open;
    }

    /// <summary>
    /// Computes the exact NoteApp v1.6.4 render order:
    /// Images -&gt; Unattached Highlighters -&gt; Regular strokes/shapes/text/notes -&gt;
    /// Each Tape followed immediately by items attached to it via <c>AttachedToId == tape.Id</c>.
    /// Items attached to an uncovered tape are omitted.
    /// </summary>
    public static List<CanvasItem> GetPaintOrder(IReadOnlyList<CanvasItem> items)
        => GetPaintOrder(items, out _);

    /// <summary>
    /// Computes the exact NoteApp v1.6.4 render order and also outputs the set of open (uncovered) tape IDs.
    /// </summary>
    public static List<CanvasItem> GetPaintOrder(IReadOnlyList<CanvasItem> items, out HashSet<string> openTapeIds)
    {
        openTapeIds = new HashSet<string>(StringComparer.Ordinal);
        var tapeIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && s.IsTape)
            {
                tapeIds.Add(s.Id);
                if (!s.IsTapeCovered)
                    openTapeIds.Add(s.Id);
            }
        }

        var images = new List<CanvasItem>();
        var highlighters = new List<CanvasItem>();
        var rest = new List<CanvasItem>();
        var tapes = new List<StrokeItem>();
        Dictionary<string, List<CanvasItem>>? onTape = null;

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            string? on = it.AttachedToId;
            if (on != null && openTapeIds.Contains(on))
                continue;

            if (it is StrokeItem st && st.IsTape)
            {
                tapes.Add(st);
            }
            else if (on != null && tapeIds.Contains(on))
            {
                onTape ??= new Dictionary<string, List<CanvasItem>>(StringComparer.Ordinal);
                if (!onTape.TryGetValue(on, out List<CanvasItem>? list))
                {
                    list = new List<CanvasItem>();
                    onTape[on] = list;
                }
                list.Add(it);
            }
            else if (it.ItemKind == ItemKind.Image)
            {
                images.Add(it);
            }
            else if (it is StrokeItem hl && hl.IsHighlighter && on == null)
            {
                highlighters.Add(it);
            }
            else
            {
                rest.Add(it);
            }
        }

        var order = new List<CanvasItem>(items.Count);
        order.AddRange(images);
        order.AddRange(highlighters);
        order.AddRange(rest);

        for (int i = 0; i < tapes.Count; i++)
        {
            StrokeItem tape = tapes[i];
            order.Add(tape);
            if (onTape != null && onTape.TryGetValue(tape.Id, out List<CanvasItem>? attached))
                order.AddRange(attached);
        }

        return order;
    }

    /// <summary>
    /// Returns true if <paramref name="item"/> is currently visible (not hidden by an uncovered parent tape).
    /// </summary>
    public static bool IsItemShown(CanvasItem item, IReadOnlySet<string> openTapeIds)
        => item.AttachedToId == null || !openTapeIds.Contains(item.AttachedToId);

    /// <summary>
    /// Convenience visibility check computing open tapes from <paramref name="items"/>.
    /// </summary>
    public static bool IsItemShown(CanvasItem item, IReadOnlyList<CanvasItem> items)
    {
        if (item.AttachedToId == null) return true;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && s.IsTape && !s.IsTapeCovered
                && string.Equals(s.Id, item.AttachedToId, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Computes the paint order for strokes inside an Explanation/Note card ink canvas
    /// (highlighters -&gt; pen strokes -&gt; tapes with attached strokes, omitting items on uncovered tapes).
    /// </summary>
    public static List<NoteInkStroke> GetNoteInkPaintOrder(IReadOnlyList<NoteInkStroke> strokes)
    {
        var open = new HashSet<string>(StringComparer.Ordinal);
        var tapeIds = new HashSet<string>(StringComparer.Ordinal);

        for (int i = 0; i < strokes.Count; i++)
        {
            NoteInkStroke s = strokes[i];
            if (s.IsTape && !string.IsNullOrEmpty(s.Id))
            {
                tapeIds.Add(s.Id);
                if (!s.IsTapeCovered)
                    open.Add(s.Id);
            }
        }

        var hl = new List<NoteInkStroke>();
        var rest = new List<NoteInkStroke>();
        var tapes = new List<NoteInkStroke>();
        Dictionary<string, List<NoteInkStroke>>? onTape = null;

        for (int i = 0; i < strokes.Count; i++)
        {
            NoteInkStroke s = strokes[i];
            if (s.AttachedToId != null && open.Contains(s.AttachedToId))
                continue;

            if (s.IsTape)
            {
                tapes.Add(s);
            }
            else if (s.AttachedToId != null && tapeIds.Contains(s.AttachedToId))
            {
                onTape ??= new Dictionary<string, List<NoteInkStroke>>(StringComparer.Ordinal);
                if (!onTape.TryGetValue(s.AttachedToId, out List<NoteInkStroke>? list))
                {
                    list = new List<NoteInkStroke>();
                    onTape[s.AttachedToId] = list;
                }
                list.Add(s);
            }
            else if (s.IsHighlighter && s.AttachedToId == null)
            {
                hl.Add(s);
            }
            else
            {
                rest.Add(s);
            }
        }

        var order = new List<NoteInkStroke>(strokes.Count);
        order.AddRange(hl);
        order.AddRange(rest);
        for (int i = 0; i < tapes.Count; i++)
        {
            NoteInkStroke t = tapes[i];
            order.Add(t);
            if (!string.IsNullOrEmpty(t.Id) && onTape != null && onTape.TryGetValue(t.Id, out List<NoteInkStroke>? attached))
                order.AddRange(attached);
        }
        return order;
    }

    // -------------------------------------------------------------------------
    // Hit-Testing & Tape Mutations (1:1 port of tapeAt / setTapes / repatternTape / tmDel)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the topmost Washi-Tape under <paramref name="worldPt"/> with hit tolerance <c>4 / zoom</c>
    /// (matching <c>tapeAt(x, y)</c> in <c>app.js</c>).
    /// </summary>
    public static StrokeItem? TapeAt(IReadOnlyList<CanvasItem> items, Vector2 worldPt, float zoom)
    {
        float tol = 4f / MathF.Max(zoom, 0.01f);
        for (int k = items.Count - 1; k >= 0; k--)
        {
            if (items[k] is StrokeItem s && s.IsTape && SelectionEngine.HitStroke(s, worldPt, tol))
                return s;
        }
        return null;
    }

    /// <summary>
    /// Returns the topmost COVERED Washi-Tape under <paramref name="worldPt"/>, used when starting a pen/highlighter
    /// stroke to attach the new stroke via <see cref="CanvasItem.AttachedToId"/>.
    /// </summary>
    public static StrokeItem? FindCoveredTapeAt(IReadOnlyList<CanvasItem> items, Vector2 worldPt, float zoom)
    {
        float tol = 4f / MathF.Max(zoom, 0.01f);
        for (int k = items.Count - 1; k >= 0; k--)
        {
            if (items[k] is StrokeItem s && s.IsTape && s.IsTapeCovered && SelectionEngine.HitStroke(s, worldPt, tol))
                return s;
        }
        return null;
    }

    /// <summary>
    /// Hit-tests tapes inside a Note Card ink canvas.
    /// </summary>
    public static NoteInkStroke? NoteTapeAt(IReadOnlyList<NoteInkStroke> strokes, Vector2 localPt, float zoom)
    {
        float tol = 4f / MathF.Max(zoom, 0.01f);
        for (int k = strokes.Count - 1; k >= 0; k--)
        {
            NoteInkStroke s = strokes[k];
            if (s.IsTape && HitPointList(s.Points, s.Width, localPt, tol))
                return s;
        }
        return null;
    }

    /// <summary>
    /// Finds the topmost covered tape inside a Note Card ink canvas for <c>on</c>-attachment.
    /// </summary>
    public static NoteInkStroke? FindCoveredNoteTapeAt(IReadOnlyList<NoteInkStroke> strokes, Vector2 localPt, float zoom)
    {
        float tol = 4f / MathF.Max(zoom, 0.01f);
        for (int k = strokes.Count - 1; k >= 0; k--)
        {
            NoteInkStroke s = strokes[k];
            if (s.IsTape && s.IsTapeCovered && HitPointList(s.Points, s.Width, localPt, tol))
                return s;
        }
        return null;
    }

    /// <summary>
    /// Sets covered/uncovered state on all tapes matching <paramref name="tapeIds"/> (returns a new list if any changed,
    /// or <c>null</c> if unchanged). Collects bounding boxes of affected tapes and their attached items in
    /// <paramref name="dirtyBoxes"/>. Matches <c>setTapes</c> in <c>app.js</c> (not an undo step, marks dirty).
    /// </summary>
    public static List<CanvasItem>? SetTapesCovered(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> tapeIds,
        bool covered,
        out List<WorldRect> dirtyBoxes)
    {
        dirtyBoxes = new List<WorldRect>();
        bool changed = false;
        var next = new List<CanvasItem>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it is StrokeItem s && s.IsTape && tapeIds.Contains(s.Id) && s.IsTapeCovered != covered)
            {
                var clone = (StrokeItem)s.DeepClone();
                clone.IsTapeCovered = covered;
                next.Add(clone);
                dirtyBoxes.Add(s.Bounds);
                changed = true;
            }
            else
            {
                next.Add(it);
            }
        }

        if (!changed) return null;

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it.AttachedToId != null && tapeIds.Contains(it.AttachedToId))
                dirtyBoxes.Add(it.Bounds);
        }

        return next;
    }

    /// <summary>
    /// Toggles cover/uncover state for a single tape by ID.
    /// </summary>
    public static List<CanvasItem>? ToggleTape(
        IReadOnlyList<CanvasItem> items,
        string tapeId,
        out List<WorldRect> dirtyBoxes)
    {
        StrokeItem? tape = null;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StrokeItem s && s.IsTape && string.Equals(s.Id, tapeId, StringComparison.Ordinal))
            {
                tape = s;
                break;
            }
        }

        if (tape == null)
        {
            dirtyBoxes = new List<WorldRect>();
            return null;
        }

        var idSet = new HashSet<string>(StringComparer.Ordinal) { tapeId };
        return SetTapesCovered(items, idSet, !tape.IsTapeCovered, out dirtyBoxes);
    }

    /// <summary>
    /// Recolors a single tape, returning a new snapshot list ready for <see cref="DocumentState.Commit"/>.
    /// </summary>
    public static List<CanvasItem>? RecolorTape(IReadOnlyList<CanvasItem> items, string tapeId, string colorKey)
    {
        bool changed = false;
        var next = new List<CanvasItem>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it is StrokeItem s && s.IsTape && string.Equals(s.Id, tapeId, StringComparison.Ordinal))
            {
                if (string.Equals(s.ColorKey, colorKey, StringComparison.Ordinal))
                    return null;
                var clone = (StrokeItem)s.DeepClone();
                clone.ColorKey = colorKey;
                next.Add(clone);
                changed = true;
            }
            else
            {
                next.Add(it);
            }
        }

        return changed ? next : null;
    }

    /// <summary>
    /// Changes the pattern of a single tape; automatically sets the motif's matching default color
    /// when switching to <c>Kitty</c>, <c>Hund</c>, or <c>Kuro</c> (matching <c>repatternTape</c> in <c>app.js</c>).
    /// </summary>
    public static List<CanvasItem>? RepatternTape(IReadOnlyList<CanvasItem> items, string tapeId, TapePattern pattern)
    {
        bool changed = false;
        var next = new List<CanvasItem>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it is StrokeItem s && s.IsTape && string.Equals(s.Id, tapeId, StringComparison.Ordinal))
            {
                if (s.TapePattern == pattern)
                    return null;
                var clone = (StrokeItem)s.DeepClone();
                clone.TapePattern = pattern;
                string? motifColor = pattern.DefaultMotifColorHex();
                if (motifColor != null)
                    clone.ColorKey = motifColor;
                next.Add(clone);
                changed = true;
            }
            else
            {
                next.Add(it);
            }
        }

        return changed ? next : null;
    }

    /// <summary>
    /// Removes a tape and every item written onto it (<c>AttachedToId == tapeId</c>), matching <c>#tmDel</c>.
    /// </summary>
    public static List<CanvasItem>? DeleteTapeAndAttached(
        IReadOnlyList<CanvasItem> items,
        string tapeId,
        out List<WorldRect> dirtyBoxes)
    {
        dirtyBoxes = new List<WorldRect>();
        bool found = false;
        var next = new List<CanvasItem>(items.Count);

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (string.Equals(it.Id, tapeId, StringComparison.Ordinal) ||
                string.Equals(it.AttachedToId, tapeId, StringComparison.Ordinal))
            {
                dirtyBoxes.Add(it.Bounds);
                found = true;
            }
            else
            {
                next.Add(it);
            }
        }

        return found ? next : null;
    }

    // -------------------------------------------------------------------------
    // Tape Geometry (1:1 port of tapeGeo in app.js)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Simplifies the first and last segment (~0.6 * width) of a tape stroke into clean straight ends
    /// so pen touchdown/liftoff jitter never notches the torn ends.
    /// </summary>
    public static Vector2[] BuildSimplifiedCenterline(IReadOnlyList<StrokePoint> points, float width)
    {
        int n0 = points.Count;
        if (n0 == 0) return Array.Empty<Vector2>();
        if (n0 == 1)
        {
            var pt = points[0].Position;
            return [pt, pt];
        }

        float len = 0f;
        for (int i = 1; i < n0; i++)
            len += Vector2.Distance(points[i].Position, points[i - 1].Position);

        float dmin = MathF.Min(width * 0.6f, len / 3f);
        Vector2 pFirst = points[0].Position;
        Vector2 pLast = points[n0 - 1].Position;

        int a = 1;
        while (a < n0 - 1 && Vector2.Distance(points[a].Position, pFirst) < dmin) a++;

        int b = n0 - 2;
        while (b > 0 && Vector2.Distance(points[b].Position, pLast) < dmin) b--;

        if (a < b)
        {
            int count = (b - a + 1) + 2;
            var q = new Vector2[count];
            q[0] = pFirst;
            for (int i = a; i <= b; i++)
                q[i - a + 1] = points[i].Position;
            q[count - 1] = pLast;
            return q;
        }

        return [pFirst, pLast];
    }

    private readonly record struct TapeGeometryParts(
        CanvasGeometry Line,
        CanvasGeometry Teeth,
        CanvasGeometry TeethExact,
        CanvasGeometry Edge,
        Vector2[] Centerline);

    private static TapeGeometryParts BuildGeometryParts(
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width)
    {
        Vector2[] q = BuildSimplifiedCenterline(points, width);
        int n = q.Length;
        float h = width * 0.5f;

        Vector2 Dir(int i0, int i1)
        {
            Vector2 d = q[i1] - q[i0];
            float len = d.Length();
            return len > 1e-6f ? d / len : Vector2.UnitX;
        }

        Vector2 u0 = Dir(0, 1);
        Vector2 u1 = Dir(n - 2, n - 1);

        int k = Math.Max(3, (int)MathF.Floor(width / 6f + 0.5f));
        float dep = MathF.Min(width * 0.12f, 4f);

        Vector2[] BuildZig(Vector2 pt, Vector2 u, float outSign)
        {
            var pts = new Vector2[2 * k + 1];
            for (int j = 0; j <= 2 * k; j++)
            {
                float qOff = h - j * h / k;
                float o = (j & 1) != 0 ? outSign * dep : 0f;
                pts[j] = new Vector2(
                    pt.X - u.Y * qOff + u.X * o,
                    pt.Y + u.X * qOff + u.Y * o);
            }
            return pts;
        }

        Vector2[] z1 = BuildZig(q[n - 1], u1, 1f);
        Vector2[] z0 = BuildZig(q[0], u0, -1f);

        // 1. Centerline open path
        CanvasGeometry line;
        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(q[0], CanvasFigureFill.DoesNotAffectFills);
            for (int i = 1; i < n; i++)
                pb.AddLine(q[i]);
            pb.EndFigure(CanvasFigureLoop.Open);
            line = CanvasGeometry.CreatePath(pb);
        }

        // 2. Jagged teeth: Teeth extends 1.2 units into band (no seam); TeethExact is strictly flush (shadow & pattern)
        CanvasGeometry teeth;
        CanvasGeometry teethExact;
        using (var pbTeeth = new CanvasPathBuilder(creator))
        using (var pbExact = new CanvasPathBuilder(creator))
        {
            AddTeethPair(pbTeeth, pbExact, z0, u0, -1f);
            AddTeethPair(pbTeeth, pbExact, z1, u1, 1f);
            teeth = CanvasGeometry.CreatePath(pbTeeth);
            teethExact = CanvasGeometry.CreatePath(pbExact);
        }

        // 3. Closed outer perimeter (left side -> end teeth -> right side -> start teeth reversed)
        CanvasGeometry edge;
        using (var pb = new CanvasPathBuilder(creator))
        {
            Vector2 Side(int idx, float sg)
            {
                Vector2 u = idx == 0 ? u0
                    : idx == n - 1 ? u1
                    : Dir(Math.Max(0, idx - 2), Math.Min(n - 1, idx + 2));
                return new Vector2(q[idx].X - u.Y * h * sg, q[idx].Y + u.X * h * sg);
            }

            pb.BeginFigure(Side(0, 1f));
            for (int i = 1; i < n; i++)
                pb.AddLine(Side(i, 1f));
            for (int i = 0; i < z1.Length; i++)
                pb.AddLine(z1[i]);
            for (int i = n - 1; i >= 0; i--)
                pb.AddLine(Side(i, -1f));
            for (int i = z0.Length - 1; i >= 0; i--)
                pb.AddLine(z0[i]);
            pb.EndFigure(CanvasFigureLoop.Closed);
            edge = CanvasGeometry.CreatePath(pb);
        }

        return new TapeGeometryParts(line, teeth, teethExact, edge, q);
    }

    private static void AddTeethPair(
        CanvasPathBuilder pbTeeth,
        CanvasPathBuilder pbExact,
        Vector2[] z,
        Vector2 u,
        float outSign)
    {
        pbTeeth.BeginFigure(z[0]);
        pbExact.BeginFigure(z[0]);
        for (int i = 1; i < z.Length; i++)
        {
            pbTeeth.AddLine(z[i]);
            pbExact.AddLine(z[i]);
        }

        Vector2 a = z[0];
        Vector2 b = z[^1];
        float d = -outSign * 1.2f;
        pbTeeth.AddLine(new Vector2(b.X + u.X * d, b.Y + u.Y * d));
        pbTeeth.AddLine(new Vector2(a.X + u.X * d, a.Y + u.Y * d));
        pbTeeth.EndFigure(CanvasFigureLoop.Closed);
        pbExact.EndFigure(CanvasFigureLoop.Closed);
    }

    private static TapeGeometryParts GetOrBuildCachedGeometry(
        ICanvasResourceCreator creator,
        StrokeItem tape)
    {
        CanvasDevice device = creator.Device;
        if (tape.CachedGeometry != null &&
            tape.CachedTapeTeeth != null &&
            tape.CachedFillGeometry != null &&
            tape.CachedTapeOutline != null &&
            tape.CachedCreator != null &&
            ReferenceEquals(tape.CachedCreator.Device, device) &&
            CenterlineCache.TryGetValue(tape, out Vector2[]? cachedQ))
        {
            return new TapeGeometryParts(
                tape.CachedGeometry,
                tape.CachedTapeTeeth,
                tape.CachedFillGeometry,
                tape.CachedTapeOutline,
                cachedQ);
        }

        tape.DisposeGeometry();
        TapeGeometryParts built = BuildGeometryParts(creator, tape.Points, tape.Width);
        tape.CachedGeometry = built.Line;
        tape.CachedTapeTeeth = built.Teeth;
        tape.CachedFillGeometry = built.TeethExact;
        tape.CachedTapeOutline = built.Edge;
        tape.CachedCreator = device;
        CenterlineCache.AddOrUpdate(tape, built.Centerline);
        return built;
    }

    // -------------------------------------------------------------------------
    // Drawing (1:1 port of drawTape / drawMotifs / tapePattern / tapeSwatch)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Draws a persisted or live Washi-Tape <see cref="StrokeItem"/> onto <paramref name="ds"/>.
    /// </summary>
    public void DrawTape(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        StrokeItem tape,
        float devScale = 1f,
        bool dark = false,
        bool flat = false,
        bool isLive = false,
        WorldRect? cullBox = null,
        float dpiScale = 1f)
    {
        if (_disposed || tape.Points.Count == 0 || !tape.TapePattern.HasValue)
            return;

        EnsureDevice(creator.Device);

        if (isLive)
        {
            TapeGeometryParts temp = BuildGeometryParts(creator, tape.Points, tape.Width);
            try
            {
                DrawTapeCore(
                    ds, creator, temp,
                    tape.Width, tape.ColorKey, tape.TapePattern.Value,
                    tape.IsTapeCovered, devScale, dark, flat: true, isLive: true, cullBox, dpiScale);
            }
            finally
            {
                temp.Line.Dispose();
                temp.Teeth.Dispose();
                temp.TeethExact.Dispose();
                temp.Edge.Dispose();
            }
            return;
        }

        TapeGeometryParts geo = GetOrBuildCachedGeometry(creator, tape);
        DrawTapeCore(
            ds, creator, geo,
            tape.Width, tape.ColorKey, tape.TapePattern.Value,
            tape.IsTapeCovered, devScale, dark, flat, isLive: false, cullBox, dpiScale);
    }

    /// <summary>
    /// Draws a live in-progress tape stroke while dragging (no shadow, temporary geometries disposed immediately).
    /// </summary>
    public void DrawLiveTape(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        IReadOnlyList<StrokePoint> points,
        float width,
        string colorKey,
        TapePattern pattern,
        float devScale = 1f,
        bool dark = false,
        float dpiScale = 1f)
    {
        if (_disposed || points.Count == 0)
            return;

        EnsureDevice(creator.Device);

        TapeGeometryParts temp = BuildGeometryParts(creator, points, width);
        try
        {
            DrawTapeCore(
                ds, creator, temp,
                width, colorKey, pattern,
                covered: true, devScale, dark, flat: true, isLive: true, cullBox: null, dpiScale);
        }
        finally
        {
            temp.Line.Dispose();
            temp.Teeth.Dispose();
            temp.TeethExact.Dispose();
            temp.Edge.Dispose();
        }
    }

    /// <summary>
    /// Draws a Washi-Tape stroke inside an Explanation / Note card writing canvas.
    /// </summary>
    public void DrawNoteTape(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        NoteInkStroke tape,
        float devScale = 1f,
        bool dark = false,
        bool isLive = false,
        float dpiScale = 1f)
    {
        if (_disposed || tape.Points.Count == 0 || !tape.TapePattern.HasValue)
            return;

        EnsureDevice(creator.Device);

        TapeGeometryParts temp = BuildGeometryParts(creator, tape.Points, tape.Width);
        try
        {
            DrawTapeCore(
                ds, creator, temp,
                tape.Width, tape.ColorKey, tape.TapePattern.Value,
                tape.IsTapeCovered, devScale, dark, flat: isLive, isLive, cullBox: null, dpiScale);
        }
        finally
        {
            temp.Line.Dispose();
            temp.Teeth.Dispose();
            temp.TeethExact.Dispose();
            temp.Edge.Dispose();
        }
    }

    private void DrawTapeCore(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapeGeometryParts geo,
        float width,
        string colorKey,
        TapePattern pattern,
        bool covered,
        float devScale,
        bool dark,
        bool flat,
        bool isLive,
        WorldRect? cullBox,
        float dpiScale)
    {
        Color tapeColor = AppPalette.ResolveColor(colorKey, dark);
        float safeDevScale = MathF.Max(devScale, 0.05f);
        float safeDpiScale = MathF.Max(dpiScale, 0.5f);

        if (!covered)
        {
            // Uncovered: translucent tint (0.16) + crisp dashed outline along torn contour
            using (ds.CreateLayer(AppPalette.TapeUncoveredAlpha))
            {
                ds.DrawGeometry(geo.Line, tapeColor, width, _buttRoundStyle);
                ds.FillGeometry(geo.Teeth, tapeColor);
            }

            float worldPerDip = safeDpiScale / safeDevScale;
            float strokeW = 1.3f * worldPerDip;
            ds.DrawGeometry(geo.Edge, tapeColor, strokeW, _uncoveredDashStyle);
            return;
        }

        // Covered: subtle drop shadow below band (omitted while live-dragging or flat swatch)
        if (!flat && !isLive)
        {
            float shadowAlpha = dark ? 0.55f : 0.32f;
            float offX = width * 0.04f;
            float offY = width * 0.13f;
            float blur = width * 0.035f;
            Matrix3x2 savedTransform = ds.Transform;
            ds.Transform = Matrix3x2.CreateTranslation(offX, offY) * savedTransform;

            // Soft feathered two-pass drop shadow (zero offscreen allocation, crisp inside any tile clip)
            byte outerA = (byte)Math.Clamp((int)MathF.Round(shadowAlpha * 0.35f * 255f), 1, 255);
            byte innerA = (byte)Math.Clamp((int)MathF.Round(shadowAlpha * 0.65f * 255f), 1, 255);
            Color outerShadow = Color.FromArgb(outerA, 0, 0, 0);
            Color innerShadow = Color.FromArgb(innerA, 0, 0, 0);

            if (blur > 0.25f)
            {
                ds.DrawGeometry(geo.Line, outerShadow, width + blur * 2f, _buttRoundStyle);
            }
            ds.DrawGeometry(geo.Line, innerShadow, width, _buttRoundStyle);
            ds.FillGeometry(geo.TeethExact, innerShadow);

            ds.Transform = savedTransform;
        }

        // Base solid tape body + torn teeth
        ds.DrawGeometry(geo.Line, tapeColor, width, _buttRoundStyle);
        ds.FillGeometry(geo.Teeth, tapeColor);

        // Pattern or stamped motif overlay
        if (pattern.IsMotif())
        {
            DrawMotifs(ds, creator, geo, width, pattern, safeDevScale, cullBox);
        }
        else if (pattern != TapePattern.Uni)
        {
            CanvasImageBrush? brush = GetOrCreatePatternBrush(creator, pattern, safeDevScale);
            if (brush != null)
            {
                // Use TeethExact so translucent white pattern never double-blends over the band
                ds.DrawGeometry(geo.Line, brush, width, _buttRoundStyle);
                ds.FillGeometry(geo.TeethExact, brush);
            }
        }
    }

    // -------------------------------------------------------------------------
    // Tiled Patterns (streifen, punkte, karo)
    // -------------------------------------------------------------------------

    private CanvasImageBrush? GetOrCreatePatternBrush(
        ICanvasResourceCreator creator,
        TapePattern pattern,
        float devScale)
    {
        if (pattern == TapePattern.Uni || pattern.IsMotif())
            return null;

        float r = Math.Clamp(MathF.Floor(devScale * 2f + 0.5f) / 2f, 1f, 8f);
        int halfScale = (int)MathF.Round(r * 2f);
        var key = new PatternCacheKey(pattern, halfScale);

        if (_patternCache.TryGetValue(key, out PatternEntry? existing))
            return existing.Brush;

        int tilePx = Math.Max(8, (int)MathF.Round(PatternTileWorldSize * r));
        var target = new CanvasRenderTarget(creator, tilePx, tilePx, 96f);

        using (CanvasDrawingSession g = target.CreateDrawingSession())
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.Transform = Matrix3x2.CreateScale(r);

            if (pattern == TapePattern.Streifen)
            {
                using var pb = new CanvasPathBuilder(creator);
                ReadOnlySpan<float> offsets = [-PatternTileWorldSize, 0f, PatternTileWorldSize];
                foreach (float o in offsets)
                {
                    pb.BeginFigure(o - 4f, PatternTileWorldSize + 4f, CanvasFigureFill.DoesNotAffectFills);
                    pb.AddLine(o + PatternTileWorldSize + 4f, -4f);
                    pb.EndFigure(CanvasFigureLoop.Open);
                }
                using CanvasGeometry geom = CanvasGeometry.CreatePath(pb);
                g.DrawGeometry(geom, PatternInkColor, 3.4f);
            }
            else if (pattern == TapePattern.Punkte)
            {
                g.FillCircle(4f, 4f, 1.9f, PatternInkColor);
                g.FillCircle(12f, 12f, 1.9f, PatternInkColor);
            }
            else if (pattern == TapePattern.Karo)
            {
                // Split into two non-overlapping rectangles so the (0..2, 0..2) intersection is never double-bright
                g.FillRectangle(0f, 0f, PatternTileWorldSize, 2f, PatternInkColor);
                g.FillRectangle(0f, 2f, 2f, PatternTileWorldSize - 2f, PatternInkColor);
            }
        }

        var brush = new CanvasImageBrush(creator, target)
        {
            ExtendX = CanvasEdgeBehavior.Wrap,
            ExtendY = CanvasEdgeBehavior.Wrap,
            Transform = Matrix3x2.CreateScale(PatternTileWorldSize / tilePx)
        };

        _patternCache[key] = new PatternEntry { Target = target, Brush = brush };
        return brush;
    }

    // -------------------------------------------------------------------------
    // Motif Placement & Upright Centerline Stamping (kitty, hund, kuro)
    // -------------------------------------------------------------------------

    private static MotifSpec GetMotifSpec(TapePattern pattern) => pattern switch
    {
        TapePattern.Kitty => KittySpec,
        TapePattern.Hund => HundSpec,
        TapePattern.Kuro => KuroSpec,
        _ => KittySpec
    };

    /// <summary>
    /// Computes all upright motif and accent stamp placements along <paramref name="centerline"/>
    /// (exact 1:1 port of <c>drawMotifs</c> layout, upright flip hysteresis, hairpin culling, and end-clip detection).
    /// </summary>
    public static List<MotifStampPlacement> ComputeMotifPlacements(
        Vector2[] centerline,
        float width,
        TapePattern pattern)
    {
        var result = new List<MotifStampPlacement>();
        int n = centerline.Length;
        if (n < 2 || !pattern.IsMotif())
            return result;

        var arcLen = new float[n];
        arcLen[0] = 0f;
        for (int i = 1; i < n; i++)
            arcLen[i] = arcLen[i - 1] + Vector2.Distance(centerline[i], centerline[i - 1]);

        float total = arcLen[n - 1];
        if (!(total > 0f))
            return result;

        MotifSpec spec = GetMotifSpec(pattern);
        float h = 0.72f * width;
        float ha = 0.30f * width;
        float lm = h * spec.Width;
        float la = ha * spec.AccentWidth;
        float sp = lm * 1.18f + la;

        Vector2 Pos(float d)
        {
            int lo = 1, hi = n - 1;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (arcLen[mid] < d) lo = mid + 1;
                else hi = mid;
            }
            float segLen = arcLen[lo] - arcLen[lo - 1];
            float t = segLen > 0f ? (d - arcLen[lo - 1]) / segLen : 0f;
            return Vector2.Lerp(centerline[lo - 1], centerline[lo], t);
        }

        float? flip = null;
        float Angle(float d)
        {
            Vector2 a = Pos(d - sp * 0.5f);
            Vector2 b = Pos(d + sp * 0.5f);
            float r = MathF.Atan2(b.Y - a.Y, b.X - a.X);
            float c = MathF.Cos(r);
            if (!flip.HasValue)
            {
                flip = c > 0.3f ? 0f : (c < -0.3f || MathF.Sin(r) > 0f) ? MathF.PI : 0f;
            }
            else if (MathF.Cos(r + flip.Value) < -0.3f)
            {
                flip = flip.Value != 0f ? 0f : MathF.PI;
            }
            return r + flip.Value;
        }

        bool IsBent(float d)
        {
            Vector2 a = Pos(d - lm * 0.5f);
            Vector2 b = Pos(d + lm * 0.5f);
            return Vector2.Distance(a, b) < 0.7f * lm;
        }

        void Put(float d, float hw, float itemLen, bool isMainFigure)
        {
            // Always advance Angle(d) sequentially so flip hysteresis stays tile-independent
            float angle = Angle(d);
            if (isMainFigure && IsBent(d))
                return;

            Vector2 pos = Pos(d);
            bool endClip = (d - itemLen * 0.5f < 0f) || (d + itemLen * 0.5f > total);
            result.Add(new MotifStampPlacement(!isMainFigure, pos, angle, hw, endClip));
        }

        if (total < sp)
        {
            Put(total * 0.5f, h, lm, isMainFigure: true);
        }
        else
        {
            for (float d = sp * 0.5f; d - lm * 0.5f < total; d += sp)
            {
                Put(d, h, lm, isMainFigure: true);
                if (d + sp * 0.5f - la * 0.5f < total)
                    Put(d + sp * 0.5f, ha, la, isMainFigure: false);
            }
        }

        return result;
    }

    private void DrawMotifs(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapeGeometryParts geo,
        float width,
        TapePattern pattern,
        float devScale,
        WorldRect? cullBox)
    {
        List<MotifStampPlacement> placements = ComputeMotifPlacements(geo.Centerline, width, pattern);
        if (placements.Count == 0)
            return;

        MotifSpec spec = GetMotifSpec(pattern);
        float h = 0.72f * width;
        float ha = 0.30f * width;
        float cullPad = h * MathF.Max(spec.Width, 1f);
        WorldRect? expandedCull = cullBox.HasValue && !cullBox.Value.IsEmpty
            ? cullBox.Value.Expand(cullPad)
            : null;

        MotifBitmapEntry bm = GetOrCreateMotifBitmap(creator, pattern, isAccent: false, h * devScale);
        MotifBitmapEntry ba = GetOrCreateMotifBitmap(creator, pattern, isAccent: true, ha * devScale);

        Matrix3x2 savedTransform = ds.Transform;
        List<MotifStampPlacement>? endClips = null;

        void Stamp(MotifStampPlacement p)
        {
            MotifBitmapEntry bmp = p.IsAccent ? ba : bm;
            float k = p.WorldHeight / bmp.Px;
            float drawW = bmp.Width * k;
            float drawH = bmp.Height * k;
            ds.Transform = Matrix3x2.CreateRotation(p.AngleRadians)
                         * Matrix3x2.CreateTranslation(p.Position)
                         * savedTransform;
            ds.DrawImage(
                bmp.Target,
                new Rect(-drawW * 0.5f, -drawH * 0.5f, drawW, drawH),
                bmp.Target.Bounds,
                1f,
                CanvasImageInterpolation.Linear);
        }

        for (int i = 0; i < placements.Count; i++)
        {
            MotifStampPlacement p = placements[i];
            if (expandedCull.HasValue && !expandedCull.Value.Contains(p.Position))
                continue;

            if (p.RequiresEndClip)
            {
                (endClips ??= new List<MotifStampPlacement>()).Add(p);
            }
            else
            {
                Stamp(p);
            }
        }

        ds.Transform = savedTransform;

        if (endClips != null && endClips.Count > 0)
        {
            using (ds.CreateLayer(1f, geo.Edge))
            {
                for (int i = 0; i < endClips.Count; i++)
                    Stamp(endClips[i]);
                ds.Transform = savedTransform;
            }
        }
    }

    private MotifBitmapEntry GetOrCreateMotifBitmap(
        ICanvasResourceCreator creator,
        TapePattern pattern,
        bool isAccent,
        float heightPx)
    {
        int px = Math.Clamp((int)MathF.Ceiling(heightPx / 4f) * 4, 8, 512);
        var key = new MotifCacheKey(pattern, isAccent, px);

        if (_motifCache.TryGetValue(key, out MotifBitmapEntry? cached))
            return cached;

        MotifSpec spec = GetMotifSpec(pattern);
        const int pad = 2;
        int w = (int)MathF.Ceiling(px * (isAccent ? spec.AccentWidth : spec.Width)) + 2 * pad;
        int h = px + 2 * pad;

        var target = new CanvasRenderTarget(creator, w, h, 96f);
        using (CanvasDrawingSession g = target.CreateDrawingSession())
        {
            g.Clear(Color.FromArgb(0, 0, 0, 0));
            g.Transform = Matrix3x2.CreateScale(px) * Matrix3x2.CreateTranslation(w * 0.5f, h * 0.5f);

            switch (pattern)
            {
                case TapePattern.Kitty:
                    if (isAccent) DrawKittyAccent(g, creator);
                    else DrawKittyMain(g, creator);
                    break;
                case TapePattern.Hund:
                    if (isAccent) DrawHundAccent(g, creator);
                    else DrawHundMain(g, creator);
                    break;
                case TapePattern.Kuro:
                    if (isAccent) DrawKuroAccent(g, creator);
                    else DrawKuroMain(g, creator);
                    break;
            }
        }

        if (_motifCache.Count >= MaxMotifBitmaps && _motifLru.First != null)
        {
            MotifCacheKey oldest = _motifLru.First.Value;
            _motifLru.RemoveFirst();
            if (_motifCache.Remove(oldest, out MotifBitmapEntry? evicted))
                evicted.Dispose();
        }

        var entry = new MotifBitmapEntry { Target = target, Px = px, Width = w, Height = h };
        _motifCache[key] = entry;
        _motifLru.AddLast(key);
        return entry;
    }

    // -------------------------------------------------------------------------
    // Motif Vector Drawings (1:1 coordinates from TAPE_MOTIFS in app.js)
    // -------------------------------------------------------------------------

    private void DrawKittyMain(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color black = AppPalette.ParseHex("#111111");
        Color pink = AppPalette.ParseHex("#e5195e");
        Color yellow = AppPalette.ParseHex("#f6c500");
        const float t = 0.05f;

        // Mirrored head contour
        ReadOnlySpan<(float c1x, float c1y, float c2x, float c2y, float x, float y)> rightHalf =
        [
            (0.40f, 0.458f, 0.537f, 0.35f, 0.537f, 0.095f),
            (0.537f, 0.02f, 0.507f, -0.06f, 0.498f, -0.10f),
            (0.515f, -0.22f, 0.50f, -0.42f, 0.405f, -0.428f),
            (0.35f, -0.432f, 0.28f, -0.37f, 0.22f, -0.346f)
        ];

        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(0f, 0.458f);
            for (int i = 0; i < rightHalf.Length; i++)
            {
                var s = rightHalf[i];
                pb.AddCubicBezier(new Vector2(s.c1x, s.c1y), new Vector2(s.c2x, s.c2y), new Vector2(s.x, s.y));
            }
            pb.AddCubicBezier(new Vector2(0.08f, -0.362f), new Vector2(-0.08f, -0.362f), new Vector2(-0.22f, -0.346f));
            for (int i = rightHalf.Length - 1; i >= 0; i--)
            {
                var s = rightHalf[i];
                float prevX = i > 0 ? rightHalf[i - 1].x : 0f;
                float prevY = i > 0 ? rightHalf[i - 1].y : 0.458f;
                pb.AddCubicBezier(new Vector2(-s.c2x, s.c2y), new Vector2(-s.c1x, s.c1y), new Vector2(-prevX, prevY));
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using CanvasGeometry head = CanvasGeometry.CreatePath(pb);
            g.FillGeometry(head, WhiteColor);
            g.DrawGeometry(head, black, t, _roundRoundStyle);
        }

        // Whiskers (3 per side)
        using (var pb = new CanvasPathBuilder(creator))
        {
            ReadOnlySpan<float> sides = [-1f, 1f];
            foreach (float sg in sides)
            {
                pb.BeginFigure(sg * 0.45f, 0.115f, CanvasFigureFill.DoesNotAffectFills);
                pb.AddLine(sg * 0.67f, 0.125f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(sg * 0.455f, 0.22f, CanvasFigureFill.DoesNotAffectFills);
                pb.AddLine(sg * 0.612f, 0.25f);
                pb.EndFigure(CanvasFigureLoop.Open);

                pb.BeginFigure(sg * 0.40f, 0.305f, CanvasFigureFill.DoesNotAffectFills);
                pb.AddLine(sg * 0.565f, 0.39f);
                pb.EndFigure(CanvasFigureLoop.Open);
            }
            using CanvasGeometry whiskers = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(whiskers, black, 0.044f, _roundRoundStyle);
        }

        // Eyes
        g.FillEllipse(-0.276f, 0.162f, 0.046f, 0.063f, black);
        g.FillEllipse(0.276f, 0.162f, 0.046f, 0.063f, black);

        // Yellow nose (stroke first so outline sits outside)
        g.DrawEllipse(0f, 0.252f, 0.05f, 0.034f, black, 0.044f);
        g.FillEllipse(0f, 0.252f, 0.05f, 0.034f, yellow);

        // Bow on right ear
        Matrix3x2 saved = g.Transform;
        g.Transform = Matrix3x2.CreateTranslation(0.27f, -0.205f) * saved;

        static void AddWing(CanvasPathBuilder pb, float angle, float len, float p, float q, float m)
        {
            float c = MathF.Cos(angle), s = MathF.Sin(angle);
            Vector2 Rot(float x, float y) => new(c * x - s * y, s * x + c * y);
            pb.BeginFigure(0f, 0f);
            pb.AddCubicBezier(Rot(p, -q), Rot(len, -m), Rot(len, 0f));
            pb.AddCubicBezier(Rot(len, m), Rot(p, q), Vector2.Zero);
            pb.EndFigure(CanvasFigureLoop.Closed);
        }

        using (var pb = new CanvasPathBuilder(creator))
        {
            AddWing(pb, -2.58f, 0.30f, 0.15f, 0.15f, 0.17f);
            AddWing(pb, 0.35f, 0.29f, 0.15f, 0.15f, 0.16f);
            using CanvasGeometry wings = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(wings, black, 2f * t, _roundRoundStyle);
            g.FillGeometry(wings, pink);
        }

        g.FillCircle(0f, 0f, 0.094f, pink);
        g.DrawCircle(0f, 0f, 0.094f, black, t);
        g.Transform = saved;
    }

    private void DrawKittyAccent(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color black = AppPalette.ParseHex("#111111");
        Color pink = AppPalette.ParseHex("#e5195e");

        using (var pb = new CanvasPathBuilder(creator))
        {
            ReadOnlySpan<float> sides = [-1f, 1f];
            foreach (float sg in sides)
            {
                pb.BeginFigure(0f, 0.06f);
                pb.AddCubicBezier(
                    new Vector2(sg * 0.26f, -0.48f),
                    new Vector2(sg * 0.62f, -0.46f),
                    new Vector2(sg * 0.60f, -0.02f));
                pb.AddCubicBezier(
                    new Vector2(sg * 0.58f, 0.44f),
                    new Vector2(sg * 0.26f, 0.48f),
                    new Vector2(0f, 0.06f));
                pb.EndFigure(CanvasFigureLoop.Closed);
            }
            using CanvasGeometry wings = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(wings, black, 0.15f, _roundRoundStyle);
            g.FillGeometry(wings, pink);
        }

        g.FillCircle(0f, 0.05f, 0.155f, pink);
        g.DrawCircle(0f, 0.05f, 0.155f, black, 0.075f);
    }

    private void DrawHundMain(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color blue = AppPalette.ParseHex("#3f8fdc");
        Color cheek = AppPalette.ParseHex("#f7aec3");
        Color eye = AppPalette.ParseHex("#2f7fd4");
        const float t = 0.046f;

        ReadOnlySpan<float> e =
        [
            0.2962f, -0.3528f,
            0.45f, -0.372f, 0.697f, -0.071f, 0.856f, 0.051f,
            0.988f, 0.152f, 0.836f, 0.351f, 0.704f, 0.249f,
            0.585f, 0.158f, 0.509f, 0.091f, 0.4403f, 0.0386f
        ];

        // Outer merged silhouette: head+ears, seated body, curled tail (nonzero winding -> single white shape with soft outer blue border)
        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

            // Head + floppy ears
            pb.BeginFigure(e[0], e[1]);
            for (int i = 2; i < 20; i += 6)
                pb.AddCubicBezier(new Vector2(e[i], e[i + 1]), new Vector2(e[i + 2], e[i + 3]), new Vector2(e[i + 4], e[i + 5]));
            pb.AddCubicBezier(new Vector2(0.3878f, 0.1538f), new Vector2(0.224f, 0.205f), new Vector2(0f, 0.205f));
            pb.AddCubicBezier(new Vector2(-0.224f, 0.205f), new Vector2(-0.3878f, 0.1538f), new Vector2(-e[18], e[19]));
            for (int i = 16; i > 0; i -= 6)
                pb.AddCubicBezier(new Vector2(-e[i], e[i + 1]), new Vector2(-e[i - 2], e[i - 1]), new Vector2(-e[i - 4], e[i - 3]));
            pb.AddCubicBezier(new Vector2(-0.1361f, -0.456f), new Vector2(0.1361f, -0.456f), new Vector2(e[0], e[1]));
            pb.EndFigure(CanvasFigureLoop.Closed);

            // Seated body + two feet
            pb.BeginFigure(0f, 0.05f);
            pb.AddCubicBezier(new Vector2(0.14f, 0.05f), new Vector2(0.21f, 0.13f), new Vector2(0.24f, 0.25f));
            pb.AddCubicBezier(new Vector2(0.275f, 0.39f), new Vector2(0.22f, 0.437f), new Vector2(0.12f, 0.437f));
            pb.AddCubicBezier(new Vector2(0.06f, 0.437f), new Vector2(0.025f, 0.43f), new Vector2(0f, 0.408f));
            pb.AddCubicBezier(new Vector2(-0.025f, 0.43f), new Vector2(-0.06f, 0.437f), new Vector2(-0.12f, 0.437f));
            pb.AddCubicBezier(new Vector2(-0.22f, 0.437f), new Vector2(-0.275f, 0.39f), new Vector2(-0.24f, 0.25f));
            pb.AddCubicBezier(new Vector2(-0.21f, 0.13f), new Vector2(-0.14f, 0.05f), new Vector2(0f, 0.05f));
            pb.EndFigure(CanvasFigureLoop.Closed);

            // Curled tail circle (split into two PI arcs)
            pb.BeginFigure(-0.135f, 0.332f);
            pb.AddArc(new Vector2(-0.24f, 0.332f), 0.105f, 0.105f, 0f, MathF.PI);
            pb.AddArc(new Vector2(-0.24f, 0.332f), 0.105f, 0.105f, MathF.PI, MathF.PI);
            pb.EndFigure(CanvasFigureLoop.Closed);

            using CanvasGeometry silhouette = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(silhouette, blue, 2f * t, _roundRoundStyle);
            g.FillGeometry(silhouette, WhiteColor);
        }

        // Interior lines: chin, curled tail spiral, ear creases, "ω" mouth
        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(0.2246f, 0.2014f, CanvasFigureFill.DoesNotAffectFills);
            pb.AddQuadraticBezier(new Vector2(0f, 0.2454f), new Vector2(-0.2246f, 0.2014f));
            pb.AddLine(-0.24f, 0.2086f);
            pb.AddArc(new Vector2(-0.24f, 0.3228f), 0.1142f, 0.1142f, -MathF.PI * 0.5f, MathF.PI);
            pb.AddArc(new Vector2(-0.24f, 0.368f), 0.069f, 0.069f, MathF.PI * 0.5f, MathF.PI);
            pb.AddArc(new Vector2(-0.24f, 0.337f), 0.038f, 0.038f, MathF.PI * 1.5f, MathF.PI * 0.8f);
            pb.EndFigure(CanvasFigureLoop.Open);

            ReadOnlySpan<float> sides = [1f, -1f];
            foreach (float sg in sides)
            {
                pb.BeginFigure(sg * 0.4552f, 0.0502f, CanvasFigureFill.DoesNotAffectFills);
                pb.AddQuadraticBezier(new Vector2(sg * 0.4943f, -0.0964f), new Vector2(sg * 0.4579f, -0.1722f));
                pb.EndFigure(CanvasFigureLoop.Open);
            }

            pb.BeginFigure(-0.07f, 0f, CanvasFigureFill.DoesNotAffectFills);
            pb.AddQuadraticBezier(new Vector2(-0.035f, 0.065f), new Vector2(0f, 0.015f));
            pb.AddQuadraticBezier(new Vector2(0.035f, 0.065f), new Vector2(0.07f, 0f));
            pb.EndFigure(CanvasFigureLoop.Open);

            using CanvasGeometry details = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(details, blue, 0.8f * t, _roundRoundStyle);
        }

        // Rosy cheeks + blue eyes
        g.FillEllipse(-0.31f, 0.06f, 0.08f, 0.045f, cheek);
        g.FillEllipse(0.31f, 0.06f, 0.08f, 0.045f, cheek);
        g.FillEllipse(-0.225f, -0.03f, 0.046f, 0.067f, eye);
        g.FillEllipse(0.225f, -0.03f, 0.046f, 0.067f, eye);
    }

    private void DrawHundAccent(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color starFill = AppPalette.ParseHex("#f8ec9a");
        Color starStroke = AppPalette.ParseHex("#3f8fdc");

        Matrix3x2 saved = g.Transform;
        g.Transform = Matrix3x2.CreateRotation(-0.22f) * Matrix3x2.CreateTranslation(0.03f, 0.012f) * saved;

        using (var pb = new CanvasPathBuilder(creator))
        {
            for (int k = 0; k < 10; k++)
            {
                float a = -MathF.PI * 0.5f + k * MathF.PI / 5f;
                float r = (k & 1) != 0 ? 0.215f : 0.43f;
                var pt = new Vector2(r * MathF.Cos(a), r * MathF.Sin(a));
                if (k == 0) pb.BeginFigure(pt);
                else pb.AddLine(pt);
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using CanvasGeometry star = CanvasGeometry.CreatePath(pb);
            g.FillGeometry(star, starFill);
            g.DrawGeometry(star, starStroke, 0.1f, _roundRoundStyle);
        }

        g.Transform = saved;
    }

    private void DrawKuroMain(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color darkInk = AppPalette.ParseHex("#1b181e");
        Color hoodFill = AppPalette.ParseHex("#46424c");
        Color pink = AppPalette.ParseHex("#f4a3c4");
        const float t = 0.048f;

        // 1. Pointed jester ears with tip balls (behind hood)
        using (var pbOpen = new CanvasPathBuilder(creator))
        using (var pbClosed = new CanvasPathBuilder(creator))
        {
            ReadOnlySpan<float> sides = [1f, -1f];
            foreach (float sg in sides)
            {
                float a = sg > 0f ? 2.18f : MathF.PI - 2.18f;
                float sweep = sg * MathF.PI;
                var ballCenter = new Vector2(sg * 0.49f, -0.405f);

                void TraceEar(CanvasPathBuilder pb, CanvasFigureLoop loop)
                {
                    pb.BeginFigure(sg * 0.15f, 0f, loop == CanvasFigureLoop.Open ? CanvasFigureFill.DoesNotAffectFills : CanvasFigureFill.Default);
                    pb.AddLine(sg * 0.185f, -0.235f);
                    pb.AddArc(ballCenter, 0.037f, 0.037f, a, sweep);
                    pb.AddArc(ballCenter, 0.037f, 0.037f, a + sweep, sweep);
                    pb.AddLine(sg * 0.43f, 0f);
                    pb.AddLine(sg * 0.30f, 0.08f);
                    pb.EndFigure(loop);
                }

                TraceEar(pbOpen, CanvasFigureLoop.Open);
                TraceEar(pbClosed, CanvasFigureLoop.Closed);
            }

            using CanvasGeometry earsStroke = CanvasGeometry.CreatePath(pbOpen);
            using CanvasGeometry earsFill = CanvasGeometry.CreatePath(pbClosed);
            g.DrawGeometry(earsStroke, darkInk, 2f * t, _roundRoundStyle);
            g.FillGeometry(earsFill, hoodFill);
        }

        // 2. Dark hood dome (open stroke so bottom stays behind face, closed fill)
        using (var pbOpen = new CanvasPathBuilder(creator))
        using (var pbClosed = new CanvasPathBuilder(creator))
        {
            static void TraceHood(CanvasPathBuilder pb, CanvasFigureLoop loop)
            {
                pb.BeginFigure(-0.24f, 0.376f, loop == CanvasFigureLoop.Open ? CanvasFigureFill.DoesNotAffectFills : CanvasFigureFill.Default);
                pb.AddCubicBezier(new Vector2(-0.47f, 0.43f), new Vector2(-0.43f, -0.19f), new Vector2(0f, -0.19f));
                pb.AddCubicBezier(new Vector2(0.43f, -0.19f), new Vector2(0.47f, 0.43f), new Vector2(0.24f, 0.376f));
                pb.EndFigure(loop);
            }

            TraceHood(pbOpen, CanvasFigureLoop.Open);
            TraceHood(pbClosed, CanvasFigureLoop.Closed);
            using CanvasGeometry hoodStroke = CanvasGeometry.CreatePath(pbOpen);
            using CanvasGeometry hoodShape = CanvasGeometry.CreatePath(pbClosed);
            g.DrawGeometry(hoodStroke, darkInk, 2f * t, _roundRoundStyle);
            g.FillGeometry(hoodShape, hoodFill);
        }

        // 3. White face
        ReadOnlySpan<(float c1x, float c1y, float c2x, float c2y, float x, float y)> faceHalf =
        [
            (0.045f, 0.158f, 0.10f, 0.112f, 0.15f, 0.112f),
            (0.31f, 0.112f, 0.41f, 0.448f, 0f, 0.448f)
        ];

        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(0f, 0.168f);
            for (int i = 0; i < faceHalf.Length; i++)
            {
                var f = faceHalf[i];
                pb.AddCubicBezier(new Vector2(f.c1x, f.c1y), new Vector2(f.c2x, f.c2y), new Vector2(f.x, f.y));
            }
            for (int i = faceHalf.Length - 1; i >= 0; i--)
            {
                var f = faceHalf[i];
                float prevX = i > 0 ? faceHalf[i - 1].x : 0f;
                float prevY = i > 0 ? faceHalf[i - 1].y : 0.168f;
                pb.AddCubicBezier(new Vector2(-f.c2x, f.c2y), new Vector2(-f.c1x, f.c1y), new Vector2(-prevX, prevY));
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using CanvasGeometry face = CanvasGeometry.CreatePath(pb);
            g.DrawGeometry(face, darkInk, 2f * t, _roundRoundStyle);
            g.FillGeometry(face, WhiteColor);
        }

        // 4. Black nose rim, cheeky eyes with lashes, crooked grin
        g.FillEllipse(0f, 0.334f, 0.036f, 0.025f, darkInk);
        g.DrawEllipse(0f, 0.334f, 0.036f, 0.025f, darkInk, 0.012f);

        using (var pbFill = new CanvasPathBuilder(creator))
        using (var pbStroke = new CanvasPathBuilder(creator))
        {
            ReadOnlySpan<float> sides = [-1f, 1f];
            foreach (float sg in sides)
            {
                void TraceEye(CanvasPathBuilder pb, CanvasFigureLoop loop)
                {
                    pb.BeginFigure(sg * 0.232f, 0.212f);
                    pb.AddLine(sg * 0.125f, 0.254f);
                    pb.AddCubicBezier(
                        new Vector2(sg * 0.108f, 0.278f),
                        new Vector2(sg * 0.122f, 0.35f),
                        new Vector2(sg * 0.17f, 0.35f));
                    pb.AddCubicBezier(
                        new Vector2(sg * 0.208f, 0.35f),
                        new Vector2(sg * 0.228f, 0.30f),
                        new Vector2(sg * 0.218f, 0.25f));
                    pb.EndFigure(loop);
                }

                TraceEye(pbFill, CanvasFigureLoop.Closed);
                TraceEye(pbStroke, CanvasFigureLoop.Open);
            }

            // Crooked grin
            pbFill.BeginFigure(-0.042f, 0.388f);
            pbFill.AddCubicBezier(new Vector2(-0.01f, 0.402f), new Vector2(0.048f, 0.436f), new Vector2(0.058f, 0.377f));
            pbFill.EndFigure(CanvasFigureLoop.Closed);

            pbStroke.BeginFigure(-0.042f, 0.388f, CanvasFigureFill.DoesNotAffectFills);
            pbStroke.AddCubicBezier(new Vector2(-0.01f, 0.402f), new Vector2(0.048f, 0.436f), new Vector2(0.058f, 0.377f));
            pbStroke.EndFigure(CanvasFigureLoop.Open);

            using CanvasGeometry featuresFill = CanvasGeometry.CreatePath(pbFill);
            using CanvasGeometry featuresStroke = CanvasGeometry.CreatePath(pbStroke);
            g.FillGeometry(featuresFill, darkInk);
            g.DrawGeometry(featuresStroke, darkInk, 0.012f, _roundRoundStyle);
        }

        // 5. Pink skull on hood (eyes & tooth gaps punched out cleanly), pink nose center, tilted tongue
        using (CanvasGeometry cranium = CanvasGeometry.CreateEllipse(creator, 0f, -0.012f, 0.118f, 0.09f))
        using (CanvasGeometry jaw = CanvasGeometry.CreateRectangle(creator, new Rect(-0.047, 0.044, 0.094, 0.06)))
        using (CanvasGeometry skullBase = cranium.CombineWith(jaw, Matrix3x2.Identity, CanvasGeometryCombine.Union))
        using (CanvasGeometry eyeL = CanvasGeometry.CreateEllipse(creator, -0.054f, 0.004f, 0.033f, 0.038f))
        using (CanvasGeometry eyeR = CanvasGeometry.CreateEllipse(creator, 0.054f, 0.004f, 0.033f, 0.038f))
        using (CanvasGeometry gapL = CanvasGeometry.CreateRectangle(creator, new Rect(-0.0225, 0.082, 0.013, 0.022)))
        using (CanvasGeometry gapR = CanvasGeometry.CreateRectangle(creator, new Rect(0.0095, 0.082, 0.013, 0.022)))
        using (CanvasGeometry holes = CanvasGeometry.CreateGroup(creator, [eyeL, eyeR, gapL, gapR]))
        using (CanvasGeometry skull = skullBase.CombineWith(holes, Matrix3x2.Identity, CanvasGeometryCombine.Exclude))
        {
            g.FillGeometry(skull, pink);
        }

        g.FillEllipse(0f, 0.334f, 0.025f, 0.015f, pink);

        Matrix3x2 saved = g.Transform;
        g.Transform = Matrix3x2.CreateRotation(-0.25f) * Matrix3x2.CreateTranslation(0.027f, 0.403f) * saved;
        g.FillEllipse(0f, 0f, 0.019f, 0.0095f, pink);
        g.Transform = saved;
    }

    private void DrawKuroAccent(CanvasDrawingSession g, ICanvasResourceCreator creator)
    {
        Color darkInk = AppPalette.ParseHex("#1b181e");
        Color pink = AppPalette.ParseHex("#f4a3c4");

        using (CanvasGeometry cranium = CanvasGeometry.CreateEllipse(creator, 0f, -0.07f, 0.36f, 0.30f))
        using (CanvasGeometry jaw = CanvasGeometry.CreateRectangle(creator, new Rect(-0.19, 0.06, 0.38, 0.29)))
        using (CanvasGeometry skull = cranium.CombineWith(jaw, Matrix3x2.Identity, CanvasGeometryCombine.Union))
        {
            g.DrawGeometry(skull, darkInk, 0.14f, _roundRoundStyle);
            g.FillGeometry(skull, pink);
        }

        ReadOnlySpan<float> sides = [-1f, 1f];
        foreach (float sg in sides)
        {
            g.FillEllipse(sg * 0.15f, -0.03f, 0.105f, 0.125f, darkInk);
            g.FillRectangle(sg * 0.0625f - 0.0225f, 0.23f, 0.045f, 0.12f, darkInk);
        }
    }

    // -------------------------------------------------------------------------
    // Swatch Rendering Helper (toolbar width chips & pattern picker)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Computes the total swatch dimensions (including safe margin for torn ends, shadow, and selection outline)
    /// matching <c>tapeSwatch</c> in <c>app.js</c>.
    /// </summary>
    public static (float CanvasWidth, float CanvasHeight, float Padding) GetSwatchSize(float widthDip, float heightDip)
    {
        float pad = MathF.Max(2f, MathF.Round(heightDip * 0.18f));
        return (widthDip + 2f * pad, heightDip + 2f * pad, pad);
    }

    /// <summary>
    /// Draws a Washi-Tape swatch directly onto <paramref name="ds"/> at <c>(x, y)</c>
    /// (with jagged silhouette accent outline when <paramref name="selected"/> is true).
    /// </summary>
    public void DrawTapeSwatch(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        float x,
        float y,
        float widthDip = 20f,
        float heightDip = 12f,
        bool selected = false,
        string? colorOverride = null,
        string activeTapeColor = "#8ec5ef",
        bool dark = false,
        float dpiScale = 1f)
    {
        if (_disposed) return;

        EnsureDevice(creator.Device);

        var (_, _, pad) = GetSwatchSize(widthDip, heightDip);
        string colorKey = colorOverride ?? pattern.DefaultMotifColorHex() ?? activeTapeColor;
        float bandW = MathF.Max(2f, heightDip - 2f);
        float cy = pad + heightDip * 0.5f;

        StrokePoint[] pts =
        [
            new StrokePoint(pad + 1f, cy, 0.5f),
            new StrokePoint(pad + widthDip - 1f, cy, 0.5f)
        ];

        TapeGeometryParts geo = BuildGeometryParts(creator, pts, bandW);
        Matrix3x2 savedTransform = ds.Transform;
        try
        {
            ds.Transform = Matrix3x2.CreateTranslation(x, y) * savedTransform;

            if (selected)
            {
                // Accent silhouette following the torn tape edge (no shadow when selected)
                float outlineRadius = MathF.Max(1.5f, heightDip * 0.09f);
                Color accent = AppPalette.SelectionBlue(dark);
                ds.DrawGeometry(geo.Edge, accent, outlineRadius * 2f, _roundRoundStyle);
                ds.FillGeometry(geo.Edge, accent);
            }

            float safeDpi = MathF.Max(dpiScale, 0.5f);
            DrawTapeCore(
                ds, creator, geo,
                bandW, colorKey, pattern,
                covered: true,
                devScale: safeDpi,
                dark: dark,
                flat: selected,
                isLive: false,
                cullBox: null,
                dpiScale: safeDpi);
        }
        finally
        {
            ds.Transform = savedTransform;
            geo.Line.Dispose();
            geo.Teeth.Dispose();
            geo.TeethExact.Dispose();
            geo.Edge.Dispose();
        }
    }

    /// <summary>
    /// Renders a standalone <see cref="CanvasRenderTarget"/> swatch bitmap for toolbar chips and pattern pickers.
    /// Caller owns and must dispose the returned render target.
    /// </summary>
    public CanvasRenderTarget RenderTapeSwatch(
        ICanvasResourceCreator creator,
        TapePattern pattern,
        float widthDip = 20f,
        float heightDip = 12f,
        bool selected = false,
        string? colorOverride = null,
        string activeTapeColor = "#8ec5ef",
        bool dark = false,
        float dpiScale = 1f)
    {
        float safeDpi = MathF.Max(dpiScale, 0.5f);
        var (cw, ch, _) = GetSwatchSize(widthDip, heightDip);
        var rt = new CanvasRenderTarget(creator, cw, ch, 96f * safeDpi);

        using (CanvasDrawingSession ds = rt.CreateDrawingSession())
        {
            ds.Clear(Color.FromArgb(0, 0, 0, 0));
            DrawTapeSwatch(
                ds, creator, pattern,
                x: 0f, y: 0f,
                widthDip: widthDip, heightDip: heightDip,
                selected: selected,
                colorOverride: colorOverride,
                activeTapeColor: activeTapeColor,
                dark: dark,
                dpiScale: safeDpi);
        }

        return rt;
    }

    // -------------------------------------------------------------------------
    // Internal Helpers & Deterministic GPU Disposal
    // -------------------------------------------------------------------------

    private static bool HitPointList(IReadOnlyList<StrokePoint> pts, float width, Vector2 pt, float radius)
    {
        int n = pts.Count;
        if (n == 0) return false;
        float lim = radius + width * 0.5f;
        if (n == 1)
            return Vector2.Distance(pt, pts[0].Position) < lim;

        for (int i = 1; i < n; i++)
        {
            if (SelectionEngine.DistanceToSegment(pt, pts[i - 1].Position, pts[i].Position) < lim)
                return true;
        }
        return false;
    }

    private void EnsureDevice(CanvasDevice device)
    {
        if (_cachedDevice != null && !ReferenceEquals(_cachedDevice, device))
            InvalidateDeviceResources();
        _cachedDevice = device;
    }

    /// <summary>
    /// Disposes all cached pattern brushes and motif bitmaps (call on Direct2D device lost/changed).
    /// </summary>
    public void InvalidateDeviceResources()
    {
        foreach (PatternEntry entry in _patternCache.Values)
            entry.Dispose();
        _patternCache.Clear();

        foreach (MotifBitmapEntry entry in _motifCache.Values)
            entry.Dispose();
        _motifCache.Clear();
        _motifLru.Clear();

        _cachedDevice = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        InvalidateDeviceResources();
        _buttRoundStyle.Dispose();
        _roundRoundStyle.Dispose();
        _uncoveredDashStyle.Dispose();
    }
}
