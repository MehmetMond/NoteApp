using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;

namespace NotizenWinUI.Models;

/// <summary>
/// Excalidraw-inspired style settings applied to newly drawn basic shapes (<c>S.shapeStyle</c>).
/// </summary>
public sealed class ShapeStyle
{
    public StrokeDashStyle DashStyle { get; set; } = StrokeDashStyle.Solid;
    public bool Rounded { get; set; }
    public ShapeSloppiness Sloppiness { get; set; } = ShapeSloppiness.Exact;
    public ShapeFillStyle FillStyle { get; set; } = ShapeFillStyle.None;

    public ShapeStyle Clone() => new()
    {
        DashStyle = DashStyle,
        Rounded = Rounded,
        Sloppiness = Sloppiness,
        FillStyle = FillStyle
    };
}

/// <summary>
/// Generative metadata stored on basic geometric shapes (<c>sh: { a, b, rnd, sl, seed, m? }</c>)
/// enabling lossless restyling, line/arrow bending, and box side-handle resizing.
/// </summary>
public sealed class ShapeMeta
{
    /// <summary>Start point / first dragged corner (<c>a</c>).</summary>
    public Vector2 A { get; set; }

    /// <summary>End point / arrow tip / opposite corner (<c>b</c>).</summary>
    public Vector2 B { get; set; }

    /// <summary>Rounded corners flag (<c>rnd: 0 | 1</c>) for closed polygons.</summary>
    public bool Rounded { get; set; }

    /// <summary>Hand-drawn sloppiness level (<c>sl: 0 | 1 | 2</c>).</summary>
    public ShapeSloppiness Sloppiness { get; set; } = ShapeSloppiness.Exact;

    /// <summary>
    /// Deterministic xorshift32 RNG seed (<c>seed</c>, unsigned 32-bit as written by JS <c>&gt;&gt;&gt; 0</c>).
    /// </summary>
    public uint Seed { get; set; } = 1u;

    /// <summary>
    /// Optional bend midpoint (<c>m</c>) for curved lines/arrows (quadratic curve passes through <c>m</c> at t = 0.5).
    /// </summary>
    public Vector2? BendMidpoint { get; set; }

    public ShapeMeta Clone() => new()
    {
        A = A,
        B = B,
        Rounded = Rounded,
        Sloppiness = Sloppiness,
        Seed = Seed,
        BendMidpoint = BendMidpoint
    };
}

/// <summary>
/// Generative metadata stored on every stroke belonging to a coordinate system / graph
/// (<c>gr: { k, b, o, G, f, step, lx, ly, lz }</c>) enabling in-place "Graph ändern" rebuilds.
/// </summary>
public sealed class GraphMeta
{
    /// <summary>Graph type (<c>k: 'axes2' | 'axes2p' | 'axes3'</c>).</summary>
    public ShapeKind Kind { get; set; } = ShapeKind.Axes2;

    /// <summary>Dragged bounding rectangle (<c>b: [x0, y0, x1, y1]</c>).</summary>
    public WorldRect Box { get; set; } = WorldRect.Empty;

    /// <summary>Coordinate origin in world space (<c>o: [ox, oy]</c>).</summary>
    public Vector2 Origin { get; set; }

    /// <summary>Grid cell spacing at creation time (<c>G</c>: 28 or 34).</summary>
    public float GridSpacing { get; set; } = PaperConfig.GridSpacing;

    /// <summary>Cumulative scale factor (<c>f</c>, starts at 1, scales with lasso transforms).</summary>
    public float ScaleFactor { get; set; } = 1f;

    /// <summary>Tick interval in grid cells (<c>step</c>: 0.5, 1, 2, 3, 4, 5).</summary>
    public float TickStep { get; set; } = 1f;

    /// <summary>X-axis label (<c>lx</c>, max 16 chars).</summary>
    public string LabelX { get; set; } = "x";

    /// <summary>Y-axis label (<c>ly</c>, max 16 chars).</summary>
    public string LabelY { get; set; } = "y";

    /// <summary>Z-axis label for 3D graphs (<c>lz</c>, max 16 chars).</summary>
    public string LabelZ { get; set; } = "z";

    public GraphMeta Clone() => new()
    {
        Kind = Kind,
        Box = Box,
        Origin = Origin,
        GridSpacing = GridSpacing,
        ScaleFactor = ScaleFactor,
        TickStep = TickStep,
        LabelX = LabelX,
        LabelY = LabelY,
        LabelZ = LabelZ
    };
}

/// <summary>
/// A stroke drawn inside an Explanation / Note card writing canvas (<c>nt.ink</c>),
/// supporting pen, highlighter, Washi-Tape (<c>tp, hid, id</c>), and strokes written onto a tape (<c>on</c>).
/// Coordinates are in the note card's local ink space.
/// </summary>
public sealed class NoteInkStroke
{
    public string? Id { get; set; }
    public List<StrokePoint> Points { get; set; } = new();
    public string ColorKey { get; set; } = "ink";
    public float Width { get; set; } = 3.5f;
    public bool IsHighlighter { get; set; }
    public float? CustomOpacity { get; set; }
    public TapePattern? TapePattern { get; set; }
    public bool IsTapeCovered { get; set; } = true;
    public string? AttachedToId { get; set; }

    public bool IsTape => TapePattern.HasValue;
    public bool IsHighlighterStroke => IsHighlighter && !IsTape;

    public float EffectiveOpacity(bool dark)
    {
        if (IsHighlighter)
        {
            float baseHl = AppPalette.HighlighterAlpha(dark);
            return CustomOpacity.HasValue
                ? MathF.Min(1f, CustomOpacity.Value * baseHl / AppPalette.HighlighterAlphaLight)
                : baseHl;
        }

        return CustomOpacity is > 0f and < 1f ? CustomOpacity.Value : 1f;
    }

    public WorldRect ComputeBounds()
    {
        if (Points.Count == 0) return WorldRect.Empty;
        float x0 = float.PositiveInfinity, y0 = float.PositiveInfinity;
        float x1 = float.NegativeInfinity, y1 = float.NegativeInfinity;
        for (int i = 0; i < Points.Count; i++)
        {
            StrokePoint p = Points[i];
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }

        float pad = MathF.Max(Width, 2f);
        return new WorldRect(x0 - pad, y0 - pad, x1 + pad, y1 + pad);
    }

    public NoteInkStroke Clone() => new()
    {
        Id = Id,
        Points = new List<StrokePoint>(Points),
        ColorKey = ColorKey,
        Width = Width,
        IsHighlighter = IsHighlighter,
        CustomOpacity = CustomOpacity,
        TapePattern = TapePattern,
        IsTapeCovered = IsTapeCovered,
        AttachedToId = AttachedToId
    };
}

/// <summary>
/// Content payload of an Explanation / Note card attached to a <see cref="StrokeItem"/> with <c>k == "note"</c>
/// (<c>nt: { text, imgs, ink }</c>; legacy <c>nt.img</c> is normalized into <see cref="ImageIds"/>).
/// </summary>
public sealed class NoteCardData
{
    public const string MarkColorKey = "#7fb0ff";
    public const float MarkPadding = 6f;

    public string Text { get; set; } = string.Empty;
    public List<string> ImageIds { get; set; } = new();
    public List<NoteInkStroke> InkStrokes { get; set; } = new();

    public bool IsEmpty => string.IsNullOrWhiteSpace(Text) && ImageIds.Count == 0 && InkStrokes.Count == 0;

    public NoteCardData Clone()
    {
        var copy = new NoteCardData
        {
            Text = Text,
            ImageIds = new List<string>(ImageIds),
            InkStrokes = new List<NoteInkStroke>(InkStrokes.Count)
        };
        for (int i = 0; i < InkStrokes.Count; i++)
            copy.InkStrokes.Add(InkStrokes[i].Clone());
        return copy;
    }
}

/// <summary>
/// A single normalized stroke inside a saved <see cref="CustomShapeTemplate"/>.
/// Points are relative to the template's geometric top-left corner <c>(0, 0)</c>.
/// </summary>
public sealed class CustomShapeStroke
{
    public string ColorKey { get; set; } = "ink";
    public float Width { get; set; } = 3.5f;
    public bool IsHighlighter { get; set; }
    public List<StrokePoint> Points { get; set; } = new();
    public float? CustomOpacity { get; set; }
    public List<PointRange>? FilledRanges { get; set; }
    public StrokeDashStyle DashStyle { get; set; } = StrokeDashStyle.Solid;
    public ShapeFillStyle FillStyle { get; set; } = ShapeFillStyle.None;

    public WorldRect ComputeGeometryBounds()
    {
        if (Points.Count == 0) return WorldRect.Empty;
        float x0 = float.PositiveInfinity, y0 = float.PositiveInfinity;
        float x1 = float.NegativeInfinity, y1 = float.NegativeInfinity;
        for (int i = 0; i < Points.Count; i++)
        {
            StrokePoint p = Points[i];
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }
        return new WorldRect(x0, y0, x1, y1);
    }

    public CustomShapeStroke Clone() => new()
    {
        ColorKey = ColorKey,
        Width = Width,
        IsHighlighter = IsHighlighter,
        Points = new List<StrokePoint>(Points),
        CustomOpacity = CustomOpacity,
        FilledRanges = FilledRanges != null ? new List<PointRange>(FilledRanges) : null,
        DashStyle = DashStyle,
        FillStyle = FillStyle
    };
}

/// <summary>
/// A user-saved custom shape template stored in the global <c>shapes</c> library
/// (<c>{ id, name, created, w, h, strokes }</c>).
/// </summary>
public sealed class CustomShapeTemplate
{
    public const int MaxTotalPoints = 60_000;
    public const int MaxNameLength = 80;

    public string Id { get; set; } = IdGenerator.NewId();
    public string Name { get; set; } = "Form";
    public long CreatedMs { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public float Width { get; set; }
    public float Height { get; set; }
    public List<CustomShapeStroke> Strokes { get; set; } = new();

    /// <summary>Shape-selector key used in <c>AppSettings.ActiveShapeKey</c> (<c>"custom:&lt;id&gt;"</c>).</summary>
    public string ShapeSelectionKey => "custom:" + Id;

    public int TotalPoints
    {
        get
        {
            int count = 0;
            for (int i = 0; i < Strokes.Count; i++) count += Strokes[i].Points.Count;
            return count;
        }
    }

    /// <summary>
    /// Shifts all points so the geometric top-left corner is at <c>(0, 0)</c> and updates <see cref="Width"/>/<see cref="Height"/>.
    /// Matches <c>shapeFromBackup</c> and <c>saveCustomShape</c> in <c>app.js</c>.
    /// </summary>
    public void NormalizeOriginAndSize()
    {
        var box = WorldRect.Empty;
        for (int i = 0; i < Strokes.Count; i++)
            box = box.Union(Strokes[i].ComputeGeometryBounds());

        if (box.IsEmpty)
        {
            Width = 0f;
            Height = 0f;
            return;
        }

        if (box.Left != 0f || box.Top != 0f)
        {
            for (int i = 0; i < Strokes.Count; i++)
            {
                List<StrokePoint> pts = Strokes[i].Points;
                for (int j = 0; j < pts.Count; j++)
                {
                    StrokePoint p = pts[j];
                    pts[j] = new StrokePoint(p.X - box.Left, p.Y - box.Top, p.Pressure);
                }
            }
        }

        Width = box.Width;
        Height = box.Height;
    }

    public CustomShapeTemplate Clone()
    {
        var copy = new CustomShapeTemplate
        {
            Id = Id,
            Name = Name,
            CreatedMs = CreatedMs,
            Width = Width,
            Height = Height,
            Strokes = new List<CustomShapeStroke>(Strokes.Count)
        };
        for (int i = 0; i < Strokes.Count; i++)
            copy.Strokes.Add(Strokes[i].Clone());
        return copy;
    }
}

/// <summary>
/// A styled text run inside a <see cref="TextItem"/> (<c>{ s, b?, i?, u?, k?, c? }</c>).
/// Newlines (<c>'\n'</c>) separate lines.
/// </summary>
public sealed class TextRun
{
    public string Text { get; set; } = string.Empty;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Underline { get; set; }
    public bool Strikethrough { get; set; }

    /// <summary>Optional color override (<c>"ink"</c> or hex); <c>null</c> inherits <see cref="TextItem.ColorKey"/>.</summary>
    public string? ColorKey { get; set; }

    public bool HasSameFormatting(TextRun other)
        => Bold == other.Bold
           && Italic == other.Italic
           && Underline == other.Underline
           && Strikethrough == other.Strikethrough
           && string.Equals(ColorKey, other.ColorKey, StringComparison.Ordinal);

    public TextRun Clone() => new()
    {
        Text = Text,
        Bold = Bold,
        Italic = Italic,
        Underline = Underline,
        Strikethrough = Strikethrough,
        ColorKey = ColorKey
    };
}

/// <summary>
/// Base class for all elements stored in a page's ordered item list (<c>S.items</c>).
/// </summary>
public abstract class CanvasItem
{
    public string Id { get; set; } = IdGenerator.NewId();

    /// <summary>
    /// Monotonic sort key (<c>o</c> in IndexedDB). May be fractional when images or rebuilt graphs are spliced in.
    /// </summary>
    public double Order { get; set; }

    /// <summary>
    /// Optional group ID (<c>g</c>) tying together strokes of a coordinate system or placed custom shape.
    /// </summary>
    public string? GroupId { get; set; }

    /// <summary>
    /// Optional attachment parent ID (<c>on</c>): either the ID of a Washi-Tape this item was drawn onto,
    /// or the ID of a Note/Explanation mark (<c>k == "note"</c>) that annotates this item.
    /// </summary>
    public string? AttachedToId { get; set; }

    public abstract ItemKind ItemKind { get; }

    /// <summary>Visual bounding box including stroke width / text overhang (<c>itemBox</c> in <c>app.js</c>).</summary>
    public abstract WorldRect Bounds { get; }

    /// <summary>Geometric bounding box without stroke width padding (<c>geoBox</c> in <c>app.js</c>).</summary>
    public abstract WorldRect GeometryBounds { get; }

    /// <summary>True for rectangular box items (images and text), matching <c>isBox(it)</c>.</summary>
    public bool IsBoxItem => ItemKind is ItemKind.Image or ItemKind.Text;

    /// <summary>Creates an independent deep copy of this item (optionally assigning a new ID).</summary>
    public abstract CanvasItem DeepClone(string? newId = null);
}

/// <summary>
/// Unified stroke item (<c>t: 's'</c>) covering freehand pen, highlighter, Washi-Tape,
/// basic shapes, coordinate system strokes, custom shape strokes, and Explanation/Note marks.
/// </summary>
public sealed class StrokeItem : CanvasItem, IDisposable
{
    private WorldRect _bounds = WorldRect.Empty;
    private WorldRect _geoBounds = WorldRect.Empty;

    public override ItemKind ItemKind => ItemKind.Stroke;

    public List<StrokePoint> Points { get; set; } = new();
    public string ColorKey { get; set; } = "ink";
    public float Width { get; set; } = 3.5f;

    /// <summary>
    /// Explicit opacity override (<c>al</c> in wire format). <c>null</c> means default
    /// (1.0 for pen, 0.42 light / 0.45 dark for highlighter).
    /// </summary>
    public float? CustomOpacity { get; set; }

    /// <summary>
    /// Convenience opacity accessor (light-mode nominal value). Setting to the tool default clears <see cref="CustomOpacity"/>.
    /// </summary>
    public float Opacity
    {
        get => CustomOpacity ?? (IsHighlighter ? AppPalette.HighlighterAlphaLight : AppPalette.PenAlphaDefault);
        set
        {
            float clamped = Math.Clamp(value, 0.1f, 1f);
            float def = IsHighlighter ? AppPalette.HighlighterAlphaLight : AppPalette.PenAlphaDefault;
            CustomOpacity = MathF.Abs(clamped - def) < 1e-4f ? null : clamped;
        }
    }

    public bool IsHighlighter { get; set; }

    // Washi-Tape properties (tp, hid)
    public TapePattern? TapePattern { get; set; }
    public bool IsTapeCovered { get; set; } = true;

    // Shape / Graph / Custom shape properties (k, ds, fs, fl, sh, gr)
    public ShapeKind? Shape { get; set; }
    public bool IsCustomShapeStroke { get; set; }
    public StrokeDashStyle DashStyle { get; set; } = StrokeDashStyle.Solid;
    public ShapeFillStyle FillStyle { get; set; } = ShapeFillStyle.None;
    public List<PointRange>? FilledRanges { get; set; }
    public ShapeMeta? ShapeMeta { get; set; }
    public GraphMeta? Graph { get; set; }

    // Explanation / Note card payload (k == "note", nt)
    public NoteCardData? Note { get; set; }

    // Role predicates (1:1 with app.js)
    public bool IsTape => TapePattern.HasValue;
    public bool IsNoteMark => Note != null;
    public bool IsHighlighterStroke => IsHighlighter && !IsTape && !IsNoteMark;
    public bool IsGraphStroke => Graph != null || (Shape is { } gk && gk.IsGraph());
    public bool IsBasicShape => Shape is { } sk && sk.IsBasic() && !IsTape && !IsNoteMark;
    public bool IsFreehandPen => !IsHighlighter && !IsTape && !IsNoteMark && Shape == null && !IsCustomShapeStroke;

    /// <summary>Wire discriminator <c>k</c> (<c>"note"</c>, <c>"custom"</c>, shape wire key, or <c>null</c>).</summary>
    public string? WireKind => IsNoteMark
        ? "note"
        : IsCustomShapeStroke
            ? "custom"
            : Shape?.ToWireKey();

    /// <summary>Applies a deserialized wire <c>k</c> discriminator to <see cref="Shape"/> / <see cref="IsCustomShapeStroke"/>.</summary>
    public void SetWireKind(string? wireKind)
    {
        Shape = null;
        IsCustomShapeStroke = false;
        if (string.IsNullOrEmpty(wireKind) || string.Equals(wireKind, "note", StringComparison.Ordinal))
            return;

        if (string.Equals(wireKind, "custom", StringComparison.Ordinal))
        {
            IsCustomShapeStroke = true;
            return;
        }

        if (ModelWireKeys.TryParseShapeKind(wireKind, out ShapeKind parsed))
            Shape = parsed;
    }

    /// <summary>
    /// Computes effective rendering alpha accounting for dark-mode highlighter boost (<c>strokeAlpha</c> in <c>app.js</c>).
    /// </summary>
    public float EffectiveOpacity(bool dark)
    {
        if (IsHighlighter)
        {
            float baseHl = AppPalette.HighlighterAlpha(dark);
            return CustomOpacity.HasValue
                ? MathF.Min(1f, CustomOpacity.Value * baseHl / AppPalette.HighlighterAlphaLight)
                : baseHl;
        }

        return CustomOpacity is > 0f and < 1f ? CustomOpacity.Value : 1f;
    }

    public override WorldRect Bounds => _bounds;
    public override WorldRect GeometryBounds => _geoBounds;

    // Lazy GPU-cached Direct2D geometries (owned per CanvasDevice; disposed via DisposeGeometry)
    public CanvasGeometry? CachedGeometry { get; set; }
    public CanvasGeometry? CachedFillGeometry { get; set; }
    public CanvasGeometry? CachedHatchGeometry { get; set; }
    public CanvasGeometry? CachedTapeOutline { get; set; }
    public CanvasGeometry? CachedTapeTeeth { get; set; }
    public ICanvasResourceCreator? CachedCreator { get; set; }

    public void RecomputeBounds()
    {
        if (Points.Count == 0)
        {
            _geoBounds = WorldRect.Empty;
            _bounds = WorldRect.Empty;
            return;
        }

        float x0 = float.PositiveInfinity, y0 = float.PositiveInfinity;
        float x1 = float.NegativeInfinity, y1 = float.NegativeInfinity;

        for (int i = 0; i < Points.Count; i++)
        {
            StrokePoint p = Points[i];
            if (p.X < x0) x0 = p.X;
            if (p.Y < y0) y0 = p.Y;
            if (p.X > x1) x1 = p.X;
            if (p.Y > y1) y1 = p.Y;
        }

        _geoBounds = new WorldRect(x0, y0, x1, y1);
        float pad = MathF.Max(Width, 2f);
        _bounds = _geoBounds.Expand(pad);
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
        CachedHatchGeometry?.Dispose();
        CachedHatchGeometry = null;
        CachedTapeOutline?.Dispose();
        CachedTapeOutline = null;
        CachedTapeTeeth?.Dispose();
        CachedTapeTeeth = null;
        CachedCreator = null;
    }

    public void Dispose() => DisposeGeometry();

    public override CanvasItem DeepClone(string? newId = null)
    {
        var copy = new StrokeItem
        {
            Id = newId ?? Id,
            Order = Order,
            GroupId = GroupId,
            AttachedToId = AttachedToId,
            Points = new List<StrokePoint>(Points),
            ColorKey = ColorKey,
            Width = Width,
            CustomOpacity = CustomOpacity,
            IsHighlighter = IsHighlighter,
            TapePattern = TapePattern,
            IsTapeCovered = IsTapeCovered,
            Shape = Shape,
            IsCustomShapeStroke = IsCustomShapeStroke,
            DashStyle = DashStyle,
            FillStyle = FillStyle,
            FilledRanges = FilledRanges != null ? new List<PointRange>(FilledRanges) : null,
            ShapeMeta = ShapeMeta?.Clone(),
            Graph = Graph?.Clone(),
            Note = Note?.Clone(),
            _bounds = _bounds,
            _geoBounds = _geoBounds
        };
        return copy;
    }
}

/// <summary>
/// Rich text box item (<c>t: 'x'</c>) supporting 6 font families, alignment, and per-run formatting.
/// </summary>
public sealed class TextItem : CanvasItem
{
    public override ItemKind ItemKind => ItemKind.Text;

    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; } = 240f;
    public float Height { get; set; } = 27f;
    public TextFontFamily FontFamily { get; set; } = TextFontFamily.Sans;
    public float FontSize { get; set; } = 20f;
    public string ColorKey { get; set; } = "ink";
    public TextAlignment Alignment { get; set; } = TextAlignment.Left;
    public List<TextRun> Runs { get; set; } = new();

    /// <summary>Exact match to <c>itemBox</c> in <c>app.js</c> for italic/glyph overhang.</summary>
    public override WorldRect Bounds => new(X - 2f, Y - 2f, X + Width + FontSize * 0.3f, Y + Height + 2f);

    public override WorldRect GeometryBounds => new(X, Y, X + Width, Y + Height);

    public string PlainText => string.Concat(Runs.Select(r => r.Text));
    public bool IsEmpty => !Runs.Any(r => !string.IsNullOrWhiteSpace(r.Text));

    public override CanvasItem DeepClone(string? newId = null)
    {
        var copy = new TextItem
        {
            Id = newId ?? Id,
            Order = Order,
            GroupId = GroupId,
            AttachedToId = AttachedToId,
            X = X,
            Y = Y,
            Width = Width,
            Height = Height,
            FontFamily = FontFamily,
            FontSize = FontSize,
            ColorKey = ColorKey,
            Alignment = Alignment,
            Runs = new List<TextRun>(Runs.Count)
        };
        for (int i = 0; i < Runs.Count; i++)
            copy.Runs.Add(Runs[i].Clone());
        return copy;
    }
}

/// <summary>
/// Raster image or imported PDF page image item (<c>t: 'i'</c>).
/// Image binary data lives in the image store referenced by <see cref="ImageId"/>.
/// </summary>
public sealed class ImageItem : CanvasItem
{
    public override ItemKind ItemKind => ItemKind.Image;

    public string ImageId { get; set; } = string.Empty;
    public float X { get; set; }
    public float Y { get; set; }
    public float Width { get; set; }
    public float Height { get; set; }

    /// <summary>Original PDF filename when imported from a PDF (<c>pdf</c>).</summary>
    public string? PdfFileName { get; set; }

    /// <summary>1-based PDF page number when imported from a PDF (<c>page</c>).</summary>
    public int? PdfPageNumber { get; set; }

    public bool IsPdfPage => !string.IsNullOrEmpty(PdfFileName) || PdfPageNumber.HasValue;

    public override WorldRect Bounds => new(X, Y, X + Width, Y + Height);
    public override WorldRect GeometryBounds => Bounds;

    public override CanvasItem DeepClone(string? newId = null) => new ImageItem
    {
        Id = newId ?? Id,
        Order = Order,
        GroupId = GroupId,
        AttachedToId = AttachedToId,
        ImageId = ImageId,
        X = X,
        Y = Y,
        Width = Width,
        Height = Height,
        PdfFileName = PdfFileName,
        PdfPageNumber = PdfPageNumber
    };
}
