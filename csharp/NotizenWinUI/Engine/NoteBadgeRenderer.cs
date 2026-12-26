using System.Numerics;
using Microsoft.Graphics.Canvas;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Computed world-space circle placement for an Explanation/Note card <c>"i"</c> badge.
/// </summary>
public readonly record struct NoteBadgeGeometry(
    Vector2 Center,
    float Radius,
    WorldRect Box)
{
    public bool IsVisible => Radius > 0f && !Box.IsEmpty;
}

/// <summary>
/// 1:1 NoteApp v1.6.4 Explanation / Note card badge renderer, hit-tester, and mark lifecycle helper
/// (<c>drawNoteBadge</c>, <c>noteBadgeAt</c>, <c>noteAt</c>, <c>noteMark</c>, <c>dropNote</c> in <c>app.js</c>).
/// </summary>
public static class NoteBadgeRenderer
{
    /// <summary>Nominal screen diameter of the circular blue <c>"i"</c> badge (16 DIP -> radius 8 DIP).</summary>
    public const float NominalRadiusDip = 8f;

    /// <summary>Extra tap hit margin around the badge in screen DIPs (<c>6 / S.view.z</c>).</summary>
    public const float BadgeHitMarginDip = 6f;

    // -------------------------------------------------------------------------
    // Geometry & Direct2D Rendering
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the unpadded geometric rectangle of a note mark (<c>noteBox(it) = geoBox([it])</c> in <c>app.js</c>).
    /// </summary>
    public static WorldRect GetNoteBox(StrokeItem noteItem)
    {
        WorldRect gb = noteItem.GeometryBounds;
        if (!gb.IsEmpty) return gb;

        if (noteItem.Points.Count == 0)
            return WorldRect.Empty;

        noteItem.RecomputeBounds();
        return noteItem.GeometryBounds;
    }

    /// <summary>
    /// Computes the world-space position and radius of the circular <c>"i"</c> badge in the top-right corner
    /// of <paramref name="noteItem"/> (16 DIP on screen, never bigger than the box).
    /// Matches <c>noteBadge(it, devScale)</c> in <c>app.js</c> lines 4537-4540.
    /// </summary>
    /// <param name="noteItem">The note mark stroke (<see cref="StrokeItem.IsNoteMark"/>).</param>
    /// <param name="devScale">Device pixels per world unit (<c>zoom * dpiScale</c>).</param>
    /// <param name="dpiScale">Current display DPI scale (<c>DPR</c>, e.g. 2.0 on Surface Pro 11).</param>
    public static NoteBadgeGeometry ComputeBadge(StrokeItem noteItem, float devScale, float dpiScale = 1f)
    {
        WorldRect box = GetNoteBox(noteItem);
        if (box.IsEmpty)
            return new NoteBadgeGeometry(Vector2.Zero, 0f, WorldRect.Empty);

        float safeDevScale = MathF.Max(devScale, 1e-4f);
        float safeDpi = MathF.Max(dpiScale, 0.5f);
        float worldPerDip = safeDpi / safeDevScale;

        float r = MathF.Min(
            NominalRadiusDip * worldPerDip,
            MathF.Min(box.Width / 2.4f, box.Height / 2.4f));

        if (!(r > 0f))
            return new NoteBadgeGeometry(Vector2.Zero, 0f, box);

        var center = new Vector2(box.Right - r * 0.95f, box.Top + r * 0.95f);
        return new NoteBadgeGeometry(center, r, box);
    }

    /// <summary>
    /// Convenience overload computing badge placement directly from viewport <paramref name="zoom"/>
    /// (DIPs per world unit).
    /// </summary>
    public static NoteBadgeGeometry ComputeBadgeAtZoom(StrokeItem noteItem, float zoom)
        => ComputeBadge(noteItem, devScale: MathF.Max(zoom, 1e-4f), dpiScale: 1f);

    /// <summary>
    /// Renders the crisp blue circular <c>"i"</c> badge in the top-right corner of <paramref name="noteItem"/>
    /// onto <paramref name="ds"/> (exact port of <c>drawNoteBadge</c> in <c>app.js</c> lines 4541-4549).
    /// </summary>
    public static void DrawNoteBadge(
        CanvasDrawingSession ds,
        StrokeItem noteItem,
        float devScale,
        float dpiScale = 1f)
    {
        if (!noteItem.IsNoteMark)
            return;

        NoteBadgeGeometry badge = ComputeBadge(noteItem, devScale, dpiScale);
        if (!badge.IsVisible)
            return;

        float x = badge.Center.X;
        float y = badge.Center.Y;
        float r = badge.Radius;

        // Crisp blue filled circle with white ring
        ds.FillCircle(badge.Center, r, AppPalette.NoteBadgeFill);
        ds.DrawCircle(badge.Center, r, AppPalette.NoteBadgeStroke, r * 0.20f);

        // White "i" dot + stem
        ds.FillCircle(x, y - r * 0.42f, r * 0.19f, AppPalette.NoteBadgeStroke);
        ds.FillRectangle(x - r * 0.15f, y - r * 0.12f, r * 0.30f, r * 0.60f, AppPalette.NoteBadgeStroke);
    }

    /// <summary>Convenience overload rendering the badge using viewport <paramref name="zoom"/> directly.</summary>
    public static void DrawNoteBadgeAtZoom(CanvasDrawingSession ds, StrokeItem noteItem, float zoom)
        => DrawNoteBadge(ds, noteItem, devScale: MathF.Max(zoom, 1e-4f), dpiScale: 1f);

    // -------------------------------------------------------------------------
    // Hit-Testing (Pen/Lasso Tap on "i" Badge & Finger Tap on Marked Region)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the topmost note mark whose circular <c>"i"</c> badge is hit at <paramref name="worldPt"/>
    /// (with <c>6 / zoom</c> tap margin, matching <c>noteBadgeAt(x, y)</c> in <c>app.js</c>).
    /// </summary>
    public static StrokeItem? NoteBadgeAt(IReadOnlyList<CanvasItem> items, Vector2 worldPt, float zoom)
    {
        float safeZoom = MathF.Max(zoom, 0.01f);
        float margin = BadgeHitMarginDip / safeZoom;

        for (int k = items.Count - 1; k >= 0; k--)
        {
            if (items[k] is StrokeItem s && s.IsNoteMark)
            {
                NoteBadgeGeometry badge = ComputeBadgeAtZoom(s, safeZoom);
                if (badge.IsVisible && Vector2.Distance(worldPt, badge.Center) < badge.Radius + margin)
                    return s;
            }
        }
        return null;
    }

    /// <summary>
    /// Returns the topmost note mark whose marked bounding box contains <paramref name="worldPt"/>
    /// (for finger tap on the marked area, matching <c>noteAt(x, y)</c> in <c>app.js</c>).
    /// </summary>
    public static StrokeItem? NoteTargetAt(IReadOnlyList<CanvasItem> items, Vector2 worldPt)
    {
        for (int k = items.Count - 1; k >= 0; k--)
        {
            if (items[k] is StrokeItem s && s.IsNoteMark)
            {
                WorldRect box = GetNoteBox(s);
                if (!box.IsEmpty && box.Contains(worldPt))
                    return s;
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Note Mark Creation & Removal Helpers
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates an invisible note-mark rectangle stroke (<c>k == "note"</c>) 6 world units around
    /// all eligible target items in <paramref name="targetIds"/> (excluding tapes and existing note marks).
    /// Matches <c>noteMark(ids, nt)</c> in <c>app.js</c> lines 4531-4535.
    /// </summary>
    public static StrokeItem? CreateNoteMark(
        IReadOnlyList<CanvasItem> items,
        IReadOnlySet<string> targetIds,
        NoteCardData data)
    {
        var box = WorldRect.Empty;
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (!targetIds.Contains(it.Id)) continue;
            if (it is StrokeItem s && (s.IsTape || s.IsNoteMark)) continue;
            box = box.Union(it.GeometryBounds);
        }

        if (box.IsEmpty)
            return null;

        float p = NoteCardData.MarkPadding;
        float x0 = box.Left - p;
        float y0 = box.Top - p;
        float x1 = box.Right + p;
        float y1 = box.Bottom + p;

        var mark = new StrokeItem
        {
            ColorKey = NoteCardData.MarkColorKey,
            Width = 1f,
            IsHighlighter = false,
            Note = data,
            Points =
            [
                new StrokePoint(x0, y0, 0.5f),
                new StrokePoint(x1, y0, 0.5f),
                new StrokePoint(x1, y1, 0.5f),
                new StrokePoint(x0, y1, 0.5f),
                new StrokePoint(x0, y0, 0.5f)
            ]
        };
        mark.RecomputeBounds();
        return mark;
    }

    /// <summary>
    /// Appends <paramref name="noteMark"/> to <paramref name="items"/> and attaches every eligible item
    /// in <paramref name="targetIds"/> to <c>noteMark.Id</c> via <see cref="CanvasItem.AttachedToId"/>.
    /// </summary>
    public static List<CanvasItem> AttachNoteMark(
        IReadOnlyList<CanvasItem> items,
        StrokeItem noteMark,
        IReadOnlySet<string> targetIds)
    {
        var next = new List<CanvasItem>(items.Count + 1);
        double maxOrder = 0.0;

        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (it.Order > maxOrder) maxOrder = it.Order;

            if (targetIds.Contains(it.Id) && it is not StrokeItem { IsTape: true } && it is not StrokeItem { IsNoteMark: true })
            {
                CanvasItem clone = it.DeepClone();
                clone.AttachedToId = noteMark.Id;
                next.Add(clone);
            }
            else
            {
                next.Add(it);
            }
        }

        noteMark.Order = maxOrder + 1.0;
        next.Add(noteMark);
        return next;
    }

    /// <summary>
    /// Removes the note mark with ID <paramref name="noteId"/> and detaches all items that were linked to it
    /// (exact port of <c>dropNote(id)</c> in <c>app.js</c> line 4561).
    /// </summary>
    public static List<CanvasItem> DropNoteMark(IReadOnlyList<CanvasItem> items, string noteId)
    {
        var next = new List<CanvasItem>(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            CanvasItem it = items[i];
            if (string.Equals(it.Id, noteId, StringComparison.Ordinal))
                continue;

            if (string.Equals(it.AttachedToId, noteId, StringComparison.Ordinal))
            {
                CanvasItem clone = it.DeepClone();
                clone.AttachedToId = null;
                next.Add(clone);
            }
            else
            {
                next.Add(it);
            }
        }
        return next;
    }
}
