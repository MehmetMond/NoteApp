using System.Numerics;
using Windows.Foundation;

namespace NotizenWinUI.Models;

/// <summary>
/// Generates compact, collision-resistant alphanumeric identifiers compatible with
/// NoteApp v1.6.4 IndexedDB keys and <c>.notizen</c> Backup v3 records.
/// </summary>
public static class IdGenerator
{
    private const string Alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";

    /// <summary>
    /// Creates a new lowercase base-36-style identifier (14 characters).
    /// </summary>
    public static string NewId()
    {
        Span<char> chars = stackalloc char[14];
        ulong rand = (ulong)Random.Shared.NextInt64();
        ulong time = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        for (int i = 0; i < 7; i++)
        {
            chars[i] = Alphabet[(int)(rand % 36UL)];
            rand /= 36UL;
        }

        for (int i = 13; i >= 7; i--)
        {
            chars[i] = Alphabet[(int)(time % 36UL)];
            time /= 36UL;
        }

        return new string(chars);
    }
}

/// <summary>
/// Editor tools matching NoteApp v1.6.4 toolbar and keyboard shortcuts (P, M, X, F, T, E, L, H).
/// </summary>
public enum ToolKind
{
    Pen,
    Highlighter,
    Text,
    Shape,
    Tape,
    Eraser,
    Lasso,
    Hand
}

/// <summary>
/// Tools available inside an Explanation / Note card writing canvas (<c>NC_TOOLS</c>).
/// </summary>
public enum NoteCardToolKind
{
    Pen,
    Highlighter,
    Tape,
    Eraser
}

/// <summary>
/// Discriminator for items stored on a canvas page (<c>t: 's' | 'i' | 'x'</c>).
/// </summary>
public enum ItemKind
{
    Stroke,
    Image,
    Text
}

/// <summary>
/// All 11 built-in shapes and coordinate systems (<c>SHAPE_KINDS</c> in <c>app.js</c>).
/// </summary>
public enum ShapeKind
{
    Line,
    Arrow,
    Arrow2,
    Rect,
    Ellipse,
    Tri,
    RTri,
    Diamond,
    Axes2,
    Axes2P,
    Axes3
}

/// <summary>
/// Contour dash style for basic shapes (<c>ds: 'solid' | 'dash' | 'dot'</c>).
/// Omitted on wire when <see cref="Solid"/>.
/// </summary>
public enum StrokeDashStyle
{
    Solid,
    Dash,
    Dot
}

/// <summary>
/// Interior fill style for closed basic shapes (<c>fs: 'none' | 'hachure' | 'cross' | 'solid'</c>).
/// Omitted on wire when <see cref="None"/>.
/// </summary>
public enum ShapeFillStyle
{
    None,
    Hachure,
    Cross,
    Solid
}

/// <summary>
/// Excalidraw-style hand-drawn sloppiness level (<c>sl: 0 | 1 | 2</c>).
/// </summary>
public enum ShapeSloppiness
{
    Exact = 0,
    HandDrawn = 1,
    Sketchy = 2
}

/// <summary>
/// All 7 Washi-Tape patterns including the 3 stamped motif figures (<c>TAPE_PATTERNS</c>).
/// </summary>
public enum TapePattern
{
    Uni,
    Streifen,
    Punkte,
    Karo,
    Kitty,
    Hund,
    Kuro
}

/// <summary>
/// All 6 rich-text font families (<c>TEXT_FONTS</c> in <c>app.js</c>).
/// </summary>
public enum TextFontFamily
{
    Sans,
    Calibri,
    Serif,
    Mono,
    Hand,
    Comic
}

/// <summary>
/// Horizontal alignment for <see cref="TextItem"/> (<c>al: 'l' | 'c' | 'r'</c>).
/// Omitted on wire when <see cref="Left"/>.
/// </summary>
public enum TextAlignment
{
    Left,
    Center,
    Right
}

/// <summary>
/// Page sheet format (<c>paper.f: 'a4' | 'a3'</c>, or omitted for <see cref="Infinite"/>).
/// </summary>
public enum PaperFormat
{
    Infinite,
    A4,
    A3
}

/// <summary>
/// DIN sheet orientation (<c>paper.o: 'p' | 'l'</c>).
/// </summary>
public enum PaperOrientation
{
    Portrait,
    Landscape
}

/// <summary>
/// Optional page template (<c>paper.t: 'cornell'</c>, valid with DIN A4 Portrait).
/// </summary>
public enum PaperTemplate
{
    Standard,
    Cornell
}

/// <summary>
/// Canvas background ruling pattern (<c>bg: 'dots' | 'grid' | 'lines' | 'blank'</c>).
/// </summary>
public enum BgPattern
{
    Dots,
    Grid,
    Lines,
    Blank
}

/// <summary>
/// Rendering strategy toggle for diagnostics / performance verification.
/// </summary>
public enum RenderMode
{
    TileCache,
    DirectVector
}

/// <summary>
/// Interactive geometry edit handles shown when a single restylable basic shape is selected.
/// </summary>
public enum EditHandleKind
{
    None,
    LineStart,
    LineEnd,
    LineMid,
    BoxLeft,
    BoxRight,
    BoxTop,
    BoxBottom
}

/// <summary>
/// 1:1 wire-key mappings and classification helpers matching <c>app.js</c> v1.6.4 constants.
/// </summary>
public static class ModelWireKeys
{
    public static bool IsInkTool(this ToolKind tool)
        => tool is ToolKind.Pen or ToolKind.Highlighter or ToolKind.Tape;

    public static string ToWireKey(this ToolKind tool) => tool switch
    {
        ToolKind.Pen => "pen",
        ToolKind.Highlighter => "hl",
        ToolKind.Text => "text",
        ToolKind.Shape => "shape",
        ToolKind.Tape => "tape",
        ToolKind.Eraser => "eraser",
        ToolKind.Lasso => "lasso",
        ToolKind.Hand => "hand",
        _ => "pen"
    };

    public static bool TryParseToolKind(string? key, out ToolKind tool)
    {
        switch (key)
        {
            case "pen": tool = ToolKind.Pen; return true;
            case "hl": tool = ToolKind.Highlighter; return true;
            case "text": tool = ToolKind.Text; return true;
            case "shape": tool = ToolKind.Shape; return true;
            case "tape": tool = ToolKind.Tape; return true;
            case "eraser": tool = ToolKind.Eraser; return true;
            case "lasso": tool = ToolKind.Lasso; return true;
            case "hand": tool = ToolKind.Hand; return true;
            default: tool = ToolKind.Pen; return false;
        }
    }

    public static string ToWireKey(this ItemKind kind) => kind switch
    {
        ItemKind.Stroke => "s",
        ItemKind.Image => "i",
        ItemKind.Text => "x",
        _ => "s"
    };

    public static bool TryParseItemKind(string? key, out ItemKind kind)
    {
        switch (key)
        {
            case "s": kind = ItemKind.Stroke; return true;
            case "i": kind = ItemKind.Image; return true;
            case "x": kind = ItemKind.Text; return true;
            default: kind = ItemKind.Stroke; return false;
        }
    }

    /// <summary><c>LINE_SHAPES</c>: line, arrow, arrow2 (bendable with start/end/mid handles).</summary>
    public static bool IsLine(this ShapeKind kind)
        => kind is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.Arrow2;

    /// <summary><c>SHAPE_BASIC</c>: the 8 restylable geometric shapes (excludes coordinate systems).</summary>
    public static bool IsBasic(this ShapeKind kind)
        => kind is ShapeKind.Line or ShapeKind.Arrow or ShapeKind.Arrow2
            or ShapeKind.Rect or ShapeKind.Ellipse or ShapeKind.Tri
            or ShapeKind.RTri or ShapeKind.Diamond;

    /// <summary><c>SHAPE_CLOSED</c>: closed polygon shapes that support rounded corners (<c>rnd</c>).</summary>
    public static bool IsClosedPolygon(this ShapeKind kind)
        => kind is ShapeKind.Rect or ShapeKind.Tri or ShapeKind.RTri or ShapeKind.Diamond;

    /// <summary><c>SHAPE_FILL</c>: box-like shapes supporting interior fill (<c>fs</c>) and side resize handles.</summary>
    public static bool SupportsFill(this ShapeKind kind)
        => kind is ShapeKind.Rect or ShapeKind.Ellipse or ShapeKind.Tri or ShapeKind.RTri or ShapeKind.Diamond;

    /// <summary><c>SQUARE_MAGNET</c>: shapes with soft 8% equal-side magnetic snapping.</summary>
    public static bool HasSquareMagnet(this ShapeKind kind)
        => kind is ShapeKind.Rect or ShapeKind.Ellipse or ShapeKind.Diamond;

    /// <summary><c>GRAPHS</c>: 2D, 2D positive-only, and 3D coordinate systems.</summary>
    public static bool IsGraph(this ShapeKind kind)
        => kind is ShapeKind.Axes2 or ShapeKind.Axes2P or ShapeKind.Axes3;

    public static string ToWireKey(this ShapeKind kind) => kind switch
    {
        ShapeKind.Line => "line",
        ShapeKind.Arrow => "arrow",
        ShapeKind.Arrow2 => "arrow2",
        ShapeKind.Rect => "rect",
        ShapeKind.Ellipse => "ellipse",
        ShapeKind.Tri => "tri",
        ShapeKind.RTri => "rtri",
        ShapeKind.Diamond => "diamond",
        ShapeKind.Axes2 => "axes2",
        ShapeKind.Axes2P => "axes2p",
        ShapeKind.Axes3 => "axes3",
        _ => "rect"
    };

    public static bool TryParseShapeKind(string? key, out ShapeKind kind)
    {
        switch (key)
        {
            case "line": kind = ShapeKind.Line; return true;
            case "arrow": kind = ShapeKind.Arrow; return true;
            case "arrow2": kind = ShapeKind.Arrow2; return true;
            case "rect": kind = ShapeKind.Rect; return true;
            case "ellipse": kind = ShapeKind.Ellipse; return true;
            case "tri": kind = ShapeKind.Tri; return true;
            case "rtri": kind = ShapeKind.RTri; return true;
            case "diamond": kind = ShapeKind.Diamond; return true;
            case "axes2": kind = ShapeKind.Axes2; return true;
            case "axes2p": kind = ShapeKind.Axes2P; return true;
            case "axes3": kind = ShapeKind.Axes3; return true;
            default: kind = ShapeKind.Rect; return false;
        }
    }

    public static string ToWireKey(this StrokeDashStyle style) => style switch
    {
        StrokeDashStyle.Dash => "dash",
        StrokeDashStyle.Dot => "dot",
        _ => "solid"
    };

    public static bool TryParseDashStyle(string? key, out StrokeDashStyle style)
    {
        switch (key)
        {
            case "solid": style = StrokeDashStyle.Solid; return true;
            case "dash": style = StrokeDashStyle.Dash; return true;
            case "dot": style = StrokeDashStyle.Dot; return true;
            default: style = StrokeDashStyle.Solid; return false;
        }
    }

    public static string ToWireKey(this ShapeFillStyle style) => style switch
    {
        ShapeFillStyle.Hachure => "hachure",
        ShapeFillStyle.Cross => "cross",
        ShapeFillStyle.Solid => "solid",
        _ => "none"
    };

    public static bool TryParseFillStyle(string? key, out ShapeFillStyle style)
    {
        switch (key)
        {
            case "none": style = ShapeFillStyle.None; return true;
            case "hachure": style = ShapeFillStyle.Hachure; return true;
            case "cross": style = ShapeFillStyle.Cross; return true;
            case "solid": style = ShapeFillStyle.Solid; return true;
            default: style = ShapeFillStyle.None; return false;
        }
    }

    public static bool IsMotif(this TapePattern pattern)
        => pattern is TapePattern.Kitty or TapePattern.Hund or TapePattern.Kuro;

    public static string? DefaultMotifColorHex(this TapePattern pattern) => pattern switch
    {
        TapePattern.Kitty => "#f4a7b9",
        TapePattern.Hund => "#8ec5ef",
        TapePattern.Kuro => "#c4a9ea",
        _ => null
    };

    public static string DisplayName(this TapePattern pattern) => pattern switch
    {
        TapePattern.Uni => "Uni",
        TapePattern.Streifen => "Streifen",
        TapePattern.Punkte => "Punkte",
        TapePattern.Karo => "Karo",
        TapePattern.Kitty => "Kätzchen",
        TapePattern.Hund => "Hündchen",
        TapePattern.Kuro => "Teufelchen",
        _ => "Uni"
    };

    public static string ToWireKey(this TapePattern pattern) => pattern switch
    {
        TapePattern.Uni => "uni",
        TapePattern.Streifen => "streifen",
        TapePattern.Punkte => "punkte",
        TapePattern.Karo => "karo",
        TapePattern.Kitty => "kitty",
        TapePattern.Hund => "hund",
        TapePattern.Kuro => "kuro",
        _ => "uni"
    };

    public static bool TryParseTapePattern(string? key, out TapePattern pattern)
    {
        switch (key)
        {
            case "uni": pattern = TapePattern.Uni; return true;
            case "streifen": pattern = TapePattern.Streifen; return true;
            case "punkte": pattern = TapePattern.Punkte; return true;
            case "karo": pattern = TapePattern.Karo; return true;
            case "kitty": pattern = TapePattern.Kitty; return true;
            case "hund": pattern = TapePattern.Hund; return true;
            case "kuro": pattern = TapePattern.Kuro; return true;
            default: pattern = TapePattern.Uni; return false;
        }
    }

    public static string ToWireKey(this TextFontFamily family) => family switch
    {
        TextFontFamily.Sans => "sans",
        TextFontFamily.Calibri => "calibri",
        TextFontFamily.Serif => "serif",
        TextFontFamily.Mono => "mono",
        TextFontFamily.Hand => "hand",
        TextFontFamily.Comic => "comic",
        _ => "sans"
    };

    public static string DisplayName(this TextFontFamily family) => family switch
    {
        TextFontFamily.Sans => "Standard",
        TextFontFamily.Calibri => "Calibri",
        TextFontFamily.Serif => "Times",
        TextFontFamily.Mono => "Schreibmaschine",
        TextFontFamily.Hand => "Handschrift",
        TextFontFamily.Comic => "Comic",
        _ => "Standard"
    };

    public static string PrimaryFontName(this TextFontFamily family) => family switch
    {
        TextFontFamily.Sans => "Segoe UI",
        TextFontFamily.Calibri => "Calibri",
        TextFontFamily.Serif => "Times New Roman",
        TextFontFamily.Mono => "Consolas",
        TextFontFamily.Hand => "Ink Free",
        TextFontFamily.Comic => "Comic Sans MS",
        _ => "Segoe UI"
    };

    public static bool TryParseTextFontFamily(string? key, out TextFontFamily family)
    {
        switch (key)
        {
            case "sans": family = TextFontFamily.Sans; return true;
            case "calibri": family = TextFontFamily.Calibri; return true;
            case "serif": family = TextFontFamily.Serif; return true;
            case "mono": family = TextFontFamily.Mono; return true;
            case "hand": family = TextFontFamily.Hand; return true;
            case "comic": family = TextFontFamily.Comic; return true;
            default: family = TextFontFamily.Sans; return false;
        }
    }

    public static string ToWireKey(this TextAlignment alignment) => alignment switch
    {
        TextAlignment.Center => "c",
        TextAlignment.Right => "r",
        _ => "l"
    };

    public static bool TryParseTextAlignment(string? key, out TextAlignment alignment)
    {
        switch (key)
        {
            case "l": alignment = TextAlignment.Left; return true;
            case "c": alignment = TextAlignment.Center; return true;
            case "r": alignment = TextAlignment.Right; return true;
            default: alignment = TextAlignment.Left; return false;
        }
    }

    public static string ToWireKey(this PaperFormat format) => format switch
    {
        PaperFormat.A4 => "a4",
        PaperFormat.A3 => "a3",
        _ => "inf"
    };

    public static bool TryParsePaperFormat(string? key, out PaperFormat format)
    {
        switch (key)
        {
            case "a4": format = PaperFormat.A4; return true;
            case "a3": format = PaperFormat.A3; return true;
            case "inf": format = PaperFormat.Infinite; return true;
            default: format = PaperFormat.Infinite; return false;
        }
    }

    public static string ToWireKey(this PaperOrientation orientation)
        => orientation == PaperOrientation.Landscape ? "l" : "p";

    public static bool TryParsePaperOrientation(string? key, out PaperOrientation orientation)
    {
        switch (key)
        {
            case "l": orientation = PaperOrientation.Landscape; return true;
            case "p": orientation = PaperOrientation.Portrait; return true;
            default: orientation = PaperOrientation.Portrait; return false;
        }
    }

    public static string? ToWireKey(this PaperTemplate template)
        => template == PaperTemplate.Cornell ? "cornell" : null;

    public static bool TryParsePaperTemplate(string? key, out PaperTemplate template)
    {
        if (string.Equals(key, "cornell", StringComparison.Ordinal))
        {
            template = PaperTemplate.Cornell;
            return true;
        }

        template = PaperTemplate.Standard;
        return string.IsNullOrEmpty(key) || string.Equals(key, "standard", StringComparison.Ordinal);
    }

    public static string ToWireKey(this BgPattern bg) => bg switch
    {
        BgPattern.Dots => "dots",
        BgPattern.Grid => "grid",
        BgPattern.Lines => "lines",
        BgPattern.Blank => "blank",
        _ => "dots"
    };

    public static bool TryParseBgPattern(string? key, out BgPattern bg)
    {
        switch (key)
        {
            case "dots": bg = BgPattern.Dots; return true;
            case "grid": bg = BgPattern.Grid; return true;
            case "lines": bg = BgPattern.Lines; return true;
            case "blank": bg = BgPattern.Blank; return true;
            default: bg = BgPattern.Dots; return false;
        }
    }
}

/// <summary>
/// A single stroke sample in world coordinates (1 unit = 1/96 inch) with normalized pen pressure [0.05..1].
/// Serialized in <c>.notizen</c> v3 as 3 consecutive floats <c>[x, y, pressure]</c>.
/// </summary>
public readonly record struct StrokePoint(float X, float Y, float Pressure)
{
    public Vector2 Position => new(X, Y);
}

/// <summary>
/// Inclusive point index range <c>[Start, End]</c> within <see cref="StrokeItem.Points"/>
/// describing a closed filled contour (e.g. a spearhead arrowhead in <c>fl</c>).
/// </summary>
public readonly record struct PointRange(int Start, int End)
{
    /// <summary>
    /// Validates the range against <paramref name="pointCount"/> matching <c>validFl</c> in <c>app.js</c>.
    /// </summary>
    public bool IsValid(int pointCount)
        => Start >= 0 && End > Start + 1 && End < pointCount;
}

/// <summary>
/// Axis-aligned bounding rectangle in world coordinates (1 unit = 1/96 inch).
/// </summary>
public readonly record struct WorldRect(float Left, float Top, float Right, float Bottom)
{
    public static readonly WorldRect Empty = new(
        float.PositiveInfinity,
        float.PositiveInfinity,
        float.NegativeInfinity,
        float.NegativeInfinity);

    public float Width => IsEmpty ? 0f : Right - Left;
    public float Height => IsEmpty ? 0f : Bottom - Top;
    public bool IsEmpty => float.IsInfinity(Left) || float.IsInfinity(Top) || !(Right >= Left && Bottom >= Top);
    public bool HasPositiveArea => !IsEmpty && Right > Left && Bottom > Top;
    public float CenterX => (Left + Right) * 0.5f;
    public float CenterY => (Top + Bottom) * 0.5f;
    public Vector2 Center => new(CenterX, CenterY);

    public static WorldRect FromPoints(float x0, float y0, float x1, float y1)
        => new(MathF.Min(x0, x1), MathF.Min(y0, y1), MathF.Max(x0, x1), MathF.Max(y0, y1));

    public static WorldRect FromXYWH(float x, float y, float w, float h)
        => FromPoints(x, y, x + w, y + h);

    public bool Intersects(WorldRect other)
        => !IsEmpty && !other.IsEmpty
           && Left <= other.Right && Right >= other.Left
           && Top <= other.Bottom && Bottom >= other.Top;

    public bool Contains(float x, float y)
        => !IsEmpty && x >= Left && x <= Right && y >= Top && y <= Bottom;

    public bool Contains(Vector2 pt) => Contains(pt.X, pt.Y);

    public bool IsNear(float x, float y, float radius)
        => !IsEmpty && x >= Left - radius && x <= Right + radius && y >= Top - radius && y <= Bottom + radius;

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

    public WorldRect Union(float x, float y)
        => IsEmpty
            ? new WorldRect(x, y, x, y)
            : new WorldRect(MathF.Min(Left, x), MathF.Min(Top, y), MathF.Max(Right, x), MathF.Max(Bottom, y));

    public WorldRect Intersect(WorldRect other)
    {
        if (IsEmpty || other.IsEmpty) return Empty;
        float l = MathF.Max(Left, other.Left);
        float t = MathF.Max(Top, other.Top);
        float r = MathF.Min(Right, other.Right);
        float b = MathF.Min(Bottom, other.Bottom);
        return r >= l && b >= t ? new WorldRect(l, t, r, b) : Empty;
    }

    public WorldRect Translate(float dx, float dy)
        => IsEmpty ? this : new WorldRect(Left + dx, Top + dy, Right + dx, Bottom + dy);

    public WorldRect ScaleAround(Vector2 anchor, float scale)
        => IsEmpty
            ? this
            : FromPoints(
                anchor.X + (Left - anchor.X) * scale,
                anchor.Y + (Top - anchor.Y) * scale,
                anchor.X + (Right - anchor.X) * scale,
                anchor.Y + (Bottom - anchor.Y) * scale);

    public Rect ToRect() => IsEmpty ? new Rect(0, 0, 0, 0) : new Rect(Left, Top, Width, Height);
}

/// <summary>
/// Geometry of a Cornell Notes sheet (Walter Pauk layout on DIN A4 Portrait), aligned to the sheet grid.
/// Matches <c>cornellOf(k, n)</c> in <c>app.js</c>.
/// </summary>
public readonly record struct CornellLayout(
    WorldRect Field,
    WorldRect Sheet,
    float HeaderY,
    float SummaryY,
    float CueX)
{
    /// <summary>Top header area (THEMA), left unpatterned.</summary>
    public WorldRect HeaderRect => new(Sheet.Left, Sheet.Top, Sheet.Right, HeaderY);

    /// <summary>Left keywords/questions column (STICHWORTE &amp; FRAGEN), subtly tinted.</summary>
    public WorldRect CueRect => new(Sheet.Left, HeaderY, CueX, SummaryY);

    /// <summary>Right notes column (NOTIZEN), blurred when <c>CornellHideNotes</c> is enabled.</summary>
    public WorldRect NotesRect => new(CueX, HeaderY, Sheet.Right, SummaryY);

    /// <summary>Bottom summary band (ZUSAMMENFASSUNG), subtly tinted.</summary>
    public WorldRect SummaryRect => new(Sheet.Left, SummaryY, Sheet.Right, Sheet.Bottom);
}

/// <summary>
/// Viewport pan/zoom transform mapping world coordinates to DIP screen coordinates (<c>{ tx, ty, z }</c>).
/// </summary>
public sealed class ViewState
{
    public const float MinZoom = 0.10f;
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

    public ViewState Clone() => new() { Tx = Tx, Ty = Ty, Zoom = Zoom };
}

/// <summary>
/// Page geometry configuration supporting Infinite canvas, DIN A4/A3 Portrait/Landscape,
/// A3-Landscape dual-field halves, and Cornell Notes template (<c>paper: { f, o, n, t? }</c>).
/// </summary>
public sealed class PaperConfig
{
    public const float MmToDip = 96f / 25.4f;

    // Exact DIN dimensions at 96 DIP/inch (matching PAPER in app.js)
    public const float A4PortraitWidth = 210f * MmToDip;   // 793.7008
    public const float A4PortraitHeight = 297f * MmToDip;  // 1122.5197
    public const float A3PortraitWidth = 297f * MmToDip;   // 1122.5197
    public const float A3PortraitHeight = 420f * MmToDip;  // 1587.4016

    // Compatibility aliases
    public const float A4Width = A4PortraitWidth;
    public const float A4Height = A4PortraitHeight;

    public const float SheetGap = 40f;
    public const float GridSpacing = 28f;
    public const float LineSpacing = 34f;

    public const float CornellHeaderMm = 24f;
    public const float CornellSummaryFromBottomMm = 50f;
    public const float CornellCueWidthMm = 63.5f;

    public PaperFormat Format { get; set; } = PaperFormat.Infinite;
    public PaperOrientation Orientation { get; set; } = PaperOrientation.Portrait;
    public PaperTemplate Template { get; set; } = PaperTemplate.Standard;
    public BgPattern Pattern { get; set; } = BgPattern.Dots;
    public int SheetCount { get; set; } = 1;

    public bool IsInfinite => Format == PaperFormat.Infinite;
    public bool HasFixedPaper => Format != PaperFormat.Infinite;
    public bool IsCornell => Template == PaperTemplate.Cornell && Format == PaperFormat.A4 && Orientation == PaperOrientation.Portrait;
    public bool IsA3Landscape => Format == PaperFormat.A3 && Orientation == PaperOrientation.Landscape;
    public int EffectiveSheetCount => Math.Max(1, SheetCount);

    public float SheetWidth
    {
        get
        {
            return Format switch
            {
                PaperFormat.A4 => Orientation == PaperOrientation.Landscape ? A4PortraitHeight : A4PortraitWidth,
                PaperFormat.A3 => Orientation == PaperOrientation.Landscape ? A3PortraitHeight : A3PortraitWidth,
                _ => 0f
            };
        }
    }

    public float SheetHeight
    {
        get
        {
            return Format switch
            {
                PaperFormat.A4 => Orientation == PaperOrientation.Landscape ? A4PortraitWidth : A4PortraitHeight,
                PaperFormat.A3 => Orientation == PaperOrientation.Landscape ? A3PortraitWidth : A3PortraitHeight,
                _ => 0f
            };
        }
    }

    public float SheetStepY => SheetHeight + SheetGap;

    public float SnapStep => GridSize(Pattern);

    public string DisplayName => Format switch
    {
        PaperFormat.Infinite => "Unendlich",
        PaperFormat.A4 when IsCornell => "Cornell (DIN A4)",
        PaperFormat.A4 => Orientation == PaperOrientation.Landscape ? "DIN A4 quer" : "DIN A4 hoch",
        PaperFormat.A3 => Orientation == PaperOrientation.Landscape ? "DIN A3 quer" : "DIN A3 hoch",
        _ => "Unendlich"
    };

    public static PaperConfig CreateInfinite(BgPattern bg = BgPattern.Dots) => new()
    {
        Format = PaperFormat.Infinite,
        Orientation = PaperOrientation.Portrait,
        Template = PaperTemplate.Standard,
        Pattern = bg,
        SheetCount = 1
    };

    public static PaperConfig CreateA4(PaperOrientation orientation = PaperOrientation.Portrait, BgPattern bg = BgPattern.Dots, int sheets = 1) => new()
    {
        Format = PaperFormat.A4,
        Orientation = orientation,
        Template = PaperTemplate.Standard,
        Pattern = bg,
        SheetCount = Math.Max(1, sheets)
    };

    public static PaperConfig CreateA3(PaperOrientation orientation = PaperOrientation.Portrait, BgPattern bg = BgPattern.Dots, int sheets = 1) => new()
    {
        Format = PaperFormat.A3,
        Orientation = orientation,
        Template = PaperTemplate.Standard,
        Pattern = bg,
        SheetCount = Math.Max(1, sheets)
    };

    public static PaperConfig CreateCornell(BgPattern bg = BgPattern.Dots, int sheets = 1) => new()
    {
        Format = PaperFormat.A4,
        Orientation = PaperOrientation.Portrait,
        Template = PaperTemplate.Cornell,
        Pattern = bg,
        SheetCount = Math.Max(1, sheets)
    };

    /// <summary>Base grid spacing in world units: 34 for lines, 28 for dots/grid/blank.</summary>
    public static float GridSize(BgPattern bg) => bg == BgPattern.Lines ? LineSpacing : GridSpacing;

    /// <summary>
    /// Visible grid snap step at <paramref name="zoomLevel"/>, doubling while spacing &lt; 14 DIP
    /// so snapping aligns strictly with visible dots/lines (<c>snapStep</c> in <c>app.js</c>).
    /// </summary>
    public static float VisibleSnapStep(float zoomLevel, BgPattern bg)
    {
        float g = GridSize(bg);
        float z = MathF.Max(zoomLevel, 0.01f);
        float m = 1f;
        while (g * m * z < 14f) m *= 2f;
        return g * m;
    }

    public WorldRect SheetRect(int index)
    {
        if (IsInfinite) return WorldRect.Empty;
        float w = SheetWidth;
        float h = SheetHeight;
        float y = index * (h + SheetGap);
        return new WorldRect(0f, y, w, y + h);
    }

    public int SheetAtY(float wy)
    {
        if (IsInfinite) return 0;
        float h = SheetHeight;
        int idx = (int)MathF.Floor((wy + SheetGap * 0.5f) / (h + SheetGap));
        return Math.Clamp(idx, 0, EffectiveSheetCount - 1);
    }

    /// <summary>
    /// Returns the inner ruling field rectangle(s) for sheet <paramref name="sheetIndex"/>,
    /// centered with balanced margins of 0.6..1.1 grid cells.
    /// For DIN A3 Landscape, returns two A4-sized halves (left &amp; right); otherwise one field.
    /// Exact port of <c>fieldsOf(k, n)</c> in <c>app.js</c>.
    /// </summary>
    public WorldRect[] FieldsOf(int sheetIndex, BgPattern? bgOverride = null)
    {
        if (IsInfinite) return Array.Empty<WorldRect>();

        float w = SheetWidth;
        float h = SheetHeight;
        float g = GridSize(bgOverride ?? Pattern);
        float y = sheetIndex * (h + SheetGap);

        static float EdgeMargin(float len, float grid)
            => (len - MathF.Max(1f, MathF.Floor((len - 1.2f * grid) / grid)) * grid) * 0.5f;

        float my = EdgeMargin(h, g);
        if (IsA3Landscape)
        {
            float halfW = w * 0.5f;
            float mx = EdgeMargin(halfW, g);
            return
            [
                new WorldRect(mx, y + my, halfW - mx, y + h - my),
                new WorldRect(halfW + mx, y + my, w - mx, y + h - my)
            ];
        }
        else
        {
            float mx = EdgeMargin(w, g);
            return [new WorldRect(mx, y + my, w - mx, y + h - my)];
        }
    }

    /// <summary>
    /// Target PDF placement slot for sheet <paramref name="sheetIndex"/>:
    /// left A4 half on DIN A3 Landscape, full sheet otherwise (<c>pdfSlot</c> in <c>app.js</c>).
    /// </summary>
    public WorldRect PdfSlot(int sheetIndex)
    {
        if (IsInfinite) return WorldRect.Empty;
        WorldRect r = SheetRect(sheetIndex);
        return IsA3Landscape
            ? new WorldRect(r.Left, r.Top, (r.Left + r.Right) * 0.5f, r.Bottom)
            : r;
    }

    /// <summary>
    /// Computes grid-aligned Cornell divider lines for sheet <paramref name="sheetIndex"/>,
    /// or <c>null</c> if this page is not a Cornell template (<c>cornellOf</c> in <c>app.js</c>).
    /// </summary>
    public CornellLayout? CornellOf(int sheetIndex, BgPattern? bgOverride = null)
    {
        if (!IsCornell) return null;

        BgPattern bg = bgOverride ?? Pattern;
        WorldRect f = FieldsOf(sheetIndex, bg)[0];
        WorldRect r = SheetRect(sheetIndex);
        float g = GridSize(bg);

        // Matches JS Math.round(x) = floor(x + 0.5)
        static float SnapOn(float v, float origin, float grid)
            => origin + MathF.Floor((v - origin) / grid + 0.5f) * grid;

        float headerY = SnapOn(r.Top + CornellHeaderMm * MmToDip, f.Top, g);
        float summaryY = SnapOn(r.Top + (297f - CornellSummaryFromBottomMm) * MmToDip, f.Top, g);
        float cueX = SnapOn(CornellCueWidthMm * MmToDip, f.Left, g);
        return new CornellLayout(f, r, headerY, summaryY, cueX);
    }

    /// <summary>
    /// Returns the Notes column rect of a Cornell sheet, or <see cref="WorldRect.Empty"/> if not Cornell.
    /// </summary>
    public WorldRect CornellNotesRect(int sheetIndex, BgPattern? bgOverride = null)
        => CornellOf(sheetIndex, bgOverride)?.NotesRect ?? WorldRect.Empty;

    /// <summary>
    /// Returns the sheet index if <c>(wx, wy)</c> falls inside a Cornell Notes column, else <c>-1</c>.
    /// </summary>
    public int CornellNotesSheetAt(float wx, float wy, BgPattern? bgOverride = null)
    {
        if (!IsCornell) return -1;
        int k = SheetAtY(wy);
        WorldRect b = CornellNotesRect(k, bgOverride);
        return b.Contains(wx, wy) ? k : -1;
    }

    /// <summary>
    /// Returns the grid origin along <paramref name="axis"/> (<c>0 = X, 1 = Y</c>) at <paramref name="value"/>.
    /// Exact port of <c>gridOrigin(ax, v)</c> in <c>app.js</c>.
    /// </summary>
    public float GridOrigin(int axis, float value, BgPattern? bgOverride = null)
    {
        if (IsInfinite) return 0f;
        BgPattern bg = bgOverride ?? Pattern;
        if (axis != 0)
            return FieldsOf(SheetAtY(value), bg)[0].Top;

        WorldRect[] fs = FieldsOf(0, bg);
        if (fs.Length > 1 && value >= fs[1].Left - (fs[1].Left - fs[0].Right) * 0.5f)
            return fs[1].Left;
        return fs[0].Left;
    }

    public PaperConfig Clone() => new()
    {
        Format = Format,
        Orientation = Orientation,
        Template = Template,
        Pattern = Pattern,
        SheetCount = SheetCount
    };
}
