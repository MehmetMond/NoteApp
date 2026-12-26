using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using System.Numerics;
using Windows.Foundation;
using Windows.UI;

namespace NotizenWinUI.Models;

public enum ToolKind
{
    Pen,
    Highlighter,
    Shape,
    Eraser,
    Hand
}

public enum ShapeKind
{
    Line,
    Arrow,
    Arrow2,
    Rect,
    Ellipse,
    Tri,
    Diamond
}

public enum PaperFormat
{
    Infinite,
    A4
}

public enum BgPattern
{
    Dots,
    Grid,
    Lines,
    Blank
}

public enum RenderMode
{
    TileCache,
    DirectVector
}

public readonly record struct StrokePoint(float X, float Y, float Pressure);

public readonly record struct WorldRect(float Left, float Top, float Right, float Bottom)
{
    public static readonly WorldRect Empty = new(float.PositiveInfinity, float.PositiveInfinity, float.NegativeInfinity, float.NegativeInfinity);

    public float Width => Right - Left;
    public float Height => Bottom - Top;
    public bool IsEmpty => Right <= Left || Bottom <= Top;

    public bool Intersects(WorldRect other)
        => !IsEmpty && !other.IsEmpty
           && Left <= other.Right && Right >= other.Left
           && Top <= other.Bottom && Bottom >= other.Top;

    public bool Contains(float x, float y)
        => x >= Left && x <= Right && y >= Top && y <= Bottom;

    public WorldRect Expand(float pad)
        => IsEmpty ? this : new WorldRect(Left - pad, Top - pad, Right + pad, Bottom + pad);

    public WorldRect Union(WorldRect other)
    {
        if (IsEmpty) return other;
        if (other.IsEmpty) return this;
        return new WorldRect(
            MathF.Min(Left, other.Left),
            MathF.Min(Top, other.Top),
            MathF.Max(Right, other.Right),
            MathF.Max(Bottom, other.Bottom));
    }

    public Rect ToRect() => IsEmpty ? new Rect(0, 0, 0, 0) : new Rect(Left, Top, Width, Height);
}

public sealed class StrokeItem : IDisposable
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public List<StrokePoint> Points { get; set; } = new();
    public string ColorKey { get; set; } = "ink";
    public float Width { get; set; } = 3.5f;
    public float Opacity { get; set; } = 1.0f;
    public bool IsHighlighter { get; set; }
    public ShapeKind? Shape { get; set; }
    public List<List<Vector2>>? FilledPolygons { get; set; }

    public WorldRect Bounds { get; private set; } = WorldRect.Empty;

    // GPU-gecachte Direct2D-Geometrie (lazy erstellt pro CanvasDevice)
    public CanvasGeometry? CachedGeometry { get; set; }
    public CanvasGeometry? CachedFillGeometry { get; set; }
    public ICanvasResourceCreator? CachedCreator { get; set; }

    public void RecomputeBounds()
    {
        float x0 = float.PositiveInfinity, y0 = float.PositiveInfinity;
        float x1 = float.NegativeInfinity, y1 = float.NegativeInfinity;

        for (int i = 0; i < Points.Count; i++)
        {
            var p = Points[i];
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }

        if (FilledPolygons != null)
        {
            foreach (var poly in FilledPolygons)
            {
                foreach (var pt in poly)
                {
                    if (pt.X < x0) x0 = pt.X;
                    if (pt.Y < y0) y0 = pt.Y;
                    if (pt.X > x1) x1 = pt.X;
                    if (pt.Y > y1) y1 = pt.Y;
                }
            }
        }

        if (float.IsInfinity(x0))
        {
            Bounds = WorldRect.Empty;
            return;
        }

        float pad = MathF.Max(Width * 0.85f, 2f);
        Bounds = new WorldRect(x0 - pad, y0 - pad, x1 + pad, y1 + pad);
    }

    public void InvalidateGeometry()
    {
        DisposeGeometry();
        RecomputeBounds();
    }

    public void DisposeGeometry()
    {
        CachedGeometry?.Dispose();
        CachedGeometry = null;
        CachedFillGeometry?.Dispose();
        CachedFillGeometry = null;
        CachedCreator = null;
    }

    public void Dispose()
    {
        DisposeGeometry();
    }
}

public sealed class PdfPageItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];
    public int PageIndex { get; set; }
    public WorldRect Bounds { get; set; }
    public float OriginalWidth { get; set; }
    public float OriginalHeight { get; set; }
}

public sealed class ViewState
{
    public const float MinZoom = 0.15f;
    public const float MaxZoom = 8.0f;

    public float Tx { get; set; }
    public float Ty { get; set; }
    public float Zoom { get; set; } = 1.0f;

    public Vector2 ScreenToWorld(float sx, float sy)
        => new((sx - Tx) / Zoom, (sy - Ty) / Zoom);

    public Vector2 WorldToScreen(float wx, float wy)
        => new(wx * Zoom + Tx, wy * Zoom + Ty);

    public WorldRect ScreenRectToWorld(float widthDip, float heightDip)
        => new(-Tx / Zoom, -Ty / Zoom, (widthDip - Tx) / Zoom, (heightDip - Ty) / Zoom);

    public Matrix3x2 GetWorldToScreenMatrix()
        => Matrix3x2.CreateScale(Zoom) * Matrix3x2.CreateTranslation(Tx, Ty);

    public void ZoomAt(float screenX, float screenY, float newZoom)
    {
        newZoom = Math.Clamp(newZoom, MinZoom, MaxZoom);
        float wx = (screenX - Tx) / Zoom;
        float wy = (screenY - Ty) / Zoom;
        Zoom = newZoom;
        Tx = screenX - wx * Zoom;
        Ty = screenY - wy * Zoom;
    }
}

public sealed class PaperConfig
{
    public const float MmToDip = 96f / 25.4f;
    public const float A4Width = 210f * MmToDip;   // 793.7008
    public const float A4Height = 297f * MmToDip;  // 1122.5197
    public const float SheetGap = 40f;
    public const float GridSpacing = 28f;
    public const float LineSpacing = 34f;

    public PaperFormat Format { get; set; } = PaperFormat.A4;
    public BgPattern Pattern { get; set; } = BgPattern.Dots;
    public int SheetCount { get; set; } = 1;

    public WorldRect SheetRect(int index)
    {
        float y = index * (A4Height + SheetGap);
        return new WorldRect(0, y, A4Width, y + A4Height);
    }

    public int SheetAtY(float wy)
    {
        int idx = (int)MathF.Floor((wy + SheetGap * 0.5f) / (A4Height + SheetGap));
        return Math.Clamp(idx, 0, Math.Max(0, SheetCount - 1));
    }

    public float SnapStep => Pattern == BgPattern.Lines ? LineSpacing : GridSpacing;
}

public static class AppPalette
{
    public static readonly string[] Palette =
    [
        "ink",
        "#e53935",
        "#fb8c00",
        "#fdd835",
        "#43a047",
        "#1e88e5",
        "#8e24aa"
    ];

    public static readonly float[] PenWidths = [1f, 2f, 3.5f, 6f, 10f];
    public static readonly float[] HighlighterWidths = [8f, 14f, 22f, 32f];

    public const float HighlighterAlphaLight = 0.42f;
    public const float HighlighterAlphaDark = 0.45f;

    public static Color ResolveColor(string key, bool dark)
    {
        if (string.Equals(key, "ink", StringComparison.OrdinalIgnoreCase))
            return dark ? Color.FromArgb(255, 0xF1, 0xF1, 0xF1) : Color.FromArgb(255, 0x1B, 0x1B, 0x1D);
        return ParseHex(key);
    }

    public static Color ParseHex(string hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return Color.FromArgb(255, 0x1B, 0x1B, 0x1D);
        ReadOnlySpan<char> s = hex.AsSpan().TrimStart('#');
        if (s.Length == 6 &&
            byte.TryParse(s[0..2], System.Globalization.NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(s[2..4], System.Globalization.NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(s[4..6], System.Globalization.NumberStyles.HexNumber, null, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }
        return Color.FromArgb(255, 0x1B, 0x1B, 0x1D);
    }

    public static Color PaperColor(bool dark)
        => dark ? Color.FromArgb(255, 0x1C, 0x1D, 0x20) : Color.FromArgb(255, 0xFC, 0xFC, 0xFA);

    public static Color DeskColor(bool dark)
        => dark ? Color.FromArgb(255, 0x11, 0x12, 0x14) : Color.FromArgb(255, 0xDC, 0xDD, 0xD8);

    public static Color PatternColor(bool dark)
        => dark ? Color.FromArgb(255, 0x43, 0x46, 0x4C) : Color.FromArgb(255, 0xC9, 0xC9, 0xC4);

    public static Color SheetBorderColor(bool dark)
        => dark ? Color.FromArgb(45, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0);

    public static float HighlighterEffectiveAlpha(bool dark, float baseAlpha)
        => dark ? MathF.Min(1f, baseAlpha * (HighlighterAlphaDark / HighlighterAlphaLight)) : baseAlpha;
}

public enum UndoKind
{
    AddStrokes,
    RemoveStrokes,
    ReplaceAll
}

public sealed record UndoEntry(
    UndoKind Kind,
    List<StrokeItem> Strokes,
    List<StrokeItem>? PreviousAll = null);

public sealed class DocumentState
{
    public List<StrokeItem> Strokes { get; } = new();
    public List<PdfPageItem> PdfPages { get; } = new();
    public PaperConfig Paper { get; } = new();
    public ViewState View { get; } = new();
    public bool DarkMode { get; set; } = true;

    public ToolKind ActiveTool { get; set; } = ToolKind.Pen;
    public ShapeKind ActiveShape { get; set; } = ShapeKind.Rect;
    public RenderMode RenderMode { get; set; } = RenderMode.TileCache;

    public string PenColor { get; set; } = "ink";
    public string HighlighterColor { get; set; } = "#fdd835";
    public float PenWidth { get; set; } = 3.5f;
    public float HighlighterWidth { get; set; } = 14f;
    public float PenOpacity { get; set; } = 1.0f;
    public float HighlighterOpacity { get; set; } = AppPalette.HighlighterAlphaLight;
    public float Smoothing { get; set; } = 0.5f;

    public bool SnapToGrid { get; set; }
    public bool FingerDraw { get; set; }
    public bool ShowPerfHud { get; set; } = true;

    public Stack<UndoEntry> UndoStack { get; } = new();
    public Stack<UndoEntry> RedoStack { get; } = new();

    public string ActiveColorKey => ActiveTool == ToolKind.Highlighter ? HighlighterColor : PenColor;
    public float ActiveWidth => ActiveTool == ToolKind.Highlighter ? HighlighterWidth : PenWidth;

    public void PushUndo(UndoEntry entry)
    {
        UndoStack.Push(entry);
        RedoStack.Clear();
    }

    public int TotalPoints
    {
        get
        {
            int total = 0;
            for (int i = 0; i < Strokes.Count; i++) total += Strokes[i].Points.Count;
            return total;
        }
    }

    public WorldRect ContentBounds()
    {
        var rect = WorldRect.Empty;
        for (int i = 0; i < PdfPages.Count; i++)
            rect = rect.Union(PdfPages[i].Bounds);
        for (int i = 0; i < Strokes.Count; i++)
            rect = rect.Union(Strokes[i].Bounds);
        if (rect.IsEmpty && Paper.Format == PaperFormat.A4)
            rect = Paper.SheetRect(0);
        return rect;
    }

    public void DisposeAllGeometries()
    {
        for (int i = 0; i < Strokes.Count; i++)
            Strokes[i].DisposeGeometry();
    }
}
