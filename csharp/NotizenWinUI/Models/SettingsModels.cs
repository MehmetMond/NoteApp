using System.Globalization;
using Windows.UI;

namespace NotizenWinUI.Models;

/// <summary>
/// Metadata for a Washi-Tape pattern entry in toolbars and popups.
/// </summary>
public readonly record struct TapePatternDescriptor(
    TapePattern Pattern,
    string WireKey,
    string DisplayName,
    bool IsMotif,
    string? DefaultColorHex,
    float SwatchTiltDegrees);

/// <summary>
/// Metadata for a rich-text font family entry (<c>TEXT_FONTS</c>).
/// </summary>
public readonly record struct TextFontDescriptor(
    TextFontFamily Family,
    string WireKey,
    string DisplayName,
    string PrimaryFontName,
    string[] FallbackFontNames);

/// <summary>
/// Exact NoteApp v1.6.4 color palettes, stroke width presets, opacity constants,
/// tape patterns, font descriptors, and theme color resolvers.
/// </summary>
public static class AppPalette
{
    // Pen & Highlighter standard palette (PALETTE in app.js)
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

    // Washi-Tape palette (TAPE_PALETTE in app.js)
    public static readonly string[] TapePalette =
    [
        "#f4a7b9",
        "#f6c86e",
        "#9fd6aa",
        "#8ec5ef",
        "#c4a9ea",
        "#b8bec7"
    ];

    // 24 curated custom color picker suggestions: vibrant, pastel, muted (CP_SUGGEST in app.js)
    public static readonly string[] CustomColorSuggestions =
    [
        "#dc4a4a", "#e8793a", "#e3a72f", "#4c9a4f", "#1f9a8f", "#3576d4", "#6a5acd", "#c7457f",
        "#f3a5a5", "#f6c29a", "#f2dc85", "#b4dba6", "#a3dbd3", "#a9c7ee", "#c8bdf0", "#efb6d3",
        "#8c6a54", "#b39672", "#7f8f62", "#5d8a87", "#617b9b", "#83769f", "#9b6f84", "#7c8189"
    ];

    // Default stroke width presets (SIZES, SIZE_DEFAULT, SIZE_RANGE in app.js)
    public static readonly float[] PenWidths = [1f, 2f, 3.5f, 6f, 10f];
    public static readonly float[] HighlighterWidths = [8f, 14f, 22f, 32f];
    public static readonly float[] TapeWidths = [14f, 22f, 32f, 48f];

    public const int DefaultPenSizeIndex = 2;
    public const int DefaultHighlighterSizeIndex = 1;
    public const int DefaultTapeSizeIndex = 1;

    public const float PenWidthMin = 0.5f;
    public const float PenWidthMax = 30f;
    public const float HighlighterWidthMin = 4f;
    public const float HighlighterWidthMax = 80f;
    public const float TapeWidthMin = 6f;
    public const float TapeWidthMax = 120f;

    // Handwriting 1€ smoothing presets (SMOOTH_PRESETS, SMOOTH_IDX in app.js)
    public static readonly float[] SmoothPresets = [0f, 0.25f, 0.5f, 0.75f, 1f];
    public const int DefaultSmoothIndex = 2;

    // Opacity & fill constants (HL_ALPHA, ALPHA_DEFAULT, FILL_A in app.js)
    public const float PenAlphaDefault = 1.0f;
    public const float HighlighterAlphaLight = 0.42f;
    public const float HighlighterAlphaDark = 0.45f;
    public const float MinOpacity = 0.10f;
    public const float ShapeSolidFillAlpha = 0.25f;
    public const float TapeUncoveredAlpha = 0.16f;
    public const float EraserRadiusDip = 12f;

    // Graph defaults (GRAPH_STEPS, GRAPH_PAIRS, LABEL_MAX in app.js)
    public static readonly float[] GraphSteps = [0.5f, 1f, 2f, 3f, 4f, 5f];
    public const int GraphLabelMaxLength = 16;
    public static readonly (string X, string Y)[] GraphDefaultPairs =
    [
        ("x", "y"),
        ("t", "s"),
        ("t", "v"),
        ("x", "f(x)")
    ];

    // Rich text constants (TEXT_SIZES, TEXT_FONTS in app.js)
    public static readonly float[] TextSizes = [10f, 12f, 14f, 16f, 18f, 20f, 24f, 28f, 32f, 40f, 48f, 64f, 80f];
    public const float TextLineHeightMultiplier = 1.35f;

    public static readonly IReadOnlyList<TextFontDescriptor> TextFonts =
    [
        new(TextFontFamily.Sans,    "sans",    "Standard",        "Segoe UI",        ["Segoe UI Variable", "Roboto", "Arial"]),
        new(TextFontFamily.Calibri, "calibri", "Calibri",         "Calibri",         ["Carlito", "Segoe UI"]),
        new(TextFontFamily.Serif,   "serif",   "Times",           "Times New Roman", ["Liberation Serif", "Georgia"]),
        new(TextFontFamily.Mono,    "mono",    "Schreibmaschine", "Consolas",        ["Cascadia Mono", "Courier New"]),
        new(TextFontFamily.Hand,    "hand",    "Handschrift",     "Ink Free",        ["Segoe Print", "Bradley Hand"]),
        new(TextFontFamily.Comic,   "comic",   "Comic",           "Comic Sans MS",   ["Comic Neue", "Segoe Print"])
    ];

    // Washi-Tape pattern descriptors (TAPE_PATTERNS, TAPE_MOTIFS, TAPE_TILT in app.js)
    public static readonly IReadOnlyList<TapePatternDescriptor> TapePatterns =
    [
        new(TapePattern.Uni,      "uni",      "Uni",        false, null,      -4f),
        new(TapePattern.Streifen, "streifen", "Streifen",   false, null,       3f),
        new(TapePattern.Punkte,   "punkte",   "Punkte",     false, null,      -2f),
        new(TapePattern.Karo,     "karo",     "Karo",       false, null,       4f),
        new(TapePattern.Kitty,    "kitty",    "Kätzchen",   true,  "#f4a7b9", -3f),
        new(TapePattern.Hund,     "hund",     "Hündchen",   true,  "#8ec5ef",  2f),
        new(TapePattern.Kuro,     "kuro",     "Teufelchen", true,  "#c4a9ea", -4f)
    ];

    public const int MaxRecentColors = 8;

    public static Color ResolveColor(string? key, bool dark)
    {
        if (string.Equals(key, "ink", StringComparison.OrdinalIgnoreCase))
            return dark ? Color.FromArgb(255, 0xF1, 0xF1, 0xF1) : Color.FromArgb(255, 0x1B, 0x1B, 0x1D);
        return ParseHex(key);
    }

    public static Color ParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex))
            return Color.FromArgb(255, 0x1B, 0x1B, 0x1D);

        ReadOnlySpan<char> s = hex.AsSpan().Trim().TrimStart('#');
        if (s.Length == 3 &&
            byte.TryParse(s[0..1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r3) &&
            byte.TryParse(s[1..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g3) &&
            byte.TryParse(s[2..3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b3))
        {
            return Color.FromArgb(255, (byte)(r3 * 17), (byte)(g3 * 17), (byte)(b3 * 17));
        }

        if (s.Length == 6 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b))
        {
            return Color.FromArgb(255, r, g, b);
        }

        if (s.Length == 8 &&
            byte.TryParse(s[0..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte a) &&
            byte.TryParse(s[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte r8) &&
            byte.TryParse(s[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte g8) &&
            byte.TryParse(s[6..8], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b8))
        {
            return Color.FromArgb(a, r8, g8, b8);
        }

        return Color.FromArgb(255, 0x1B, 0x1B, 0x1D);
    }

    public static string ToHex(Color color)
        => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    public static bool IsValidHex6(string? hex)
    {
        if (string.IsNullOrEmpty(hex) || hex.Length != 7 || hex[0] != '#')
            return false;
        for (int i = 1; i < 7; i++)
        {
            char c = hex[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        return true;
    }

    // Exact canvas & chrome colors from app.js and app.src.html
    public static Color PaperColor(bool dark)
        => dark ? Color.FromArgb(255, 0x1C, 0x1D, 0x20) : Color.FromArgb(255, 0xFC, 0xFC, 0xFA);

    public static Color DeskColor(bool dark)
        => dark ? Color.FromArgb(255, 0x11, 0x12, 0x14) : Color.FromArgb(255, 0xDC, 0xDD, 0xD8);

    public static Color PatternColor(bool dark)
        => dark ? Color.FromArgb(255, 0x43, 0x46, 0x4C) : Color.FromArgb(255, 0xC9, 0xC9, 0xC4);

    public static Color SheetShadowColor(bool dark)
        => dark ? Color.FromArgb(140, 0, 0, 0) : Color.FromArgb(41, 0, 0, 0);

    public static Color SheetBorderColor(bool dark)
        => dark ? Color.FromArgb(45, 255, 255, 255) : Color.FromArgb(32, 0, 0, 0);

    public static Color SelectionBlue(bool dark)
        => dark ? Color.FromArgb(255, 0x8F, 0xB0, 0xFF) : Color.FromArgb(255, 0x2F, 0x6F, 0xED);

    public static Color SelectionLassoFill => Color.FromArgb(20, 80, 130, 255);

    public static Color CornellTintColor(bool dark)
        => dark ? Color.FromArgb(14, 150, 175, 225) : Color.FromArgb(13, 70, 110, 175);

    public static Color CornellLineColor(bool dark)
        => dark ? Color.FromArgb(92, 150, 175, 225) : Color.FromArgb(107, 50, 95, 165);

    public static Color CornellLabelColor(bool dark)
        => dark ? Color.FromArgb(140, 170, 190, 230) : Color.FromArgb(140, 55, 85, 135);

    public static Color NoteBadgeFill => Color.FromArgb(255, 0x2F, 0x6F, 0xD6);
    public static Color NoteBadgeStroke => Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    public static float HighlighterAlpha(bool dark)
        => dark ? HighlighterAlphaDark : HighlighterAlphaLight;

    public static float HighlighterEffectiveAlpha(bool dark, float baseAlpha)
        => dark ? MathF.Min(1f, baseAlpha * (HighlighterAlphaDark / HighlighterAlphaLight)) : baseAlpha;

    public static (float Min, float Max) WidthRangeFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => (HighlighterWidthMin, HighlighterWidthMax),
        ToolKind.Tape => (TapeWidthMin, TapeWidthMax),
        _ => (PenWidthMin, PenWidthMax)
    };

    /// <summary>Matches <c>dotPx(k, v)</c> in <c>app.js</c> for toolbar size chips.</summary>
    public static float DotPreviewSizeDip(ToolKind tool, float width) => tool switch
    {
        ToolKind.Tape => Math.Clamp(2f + width * 0.42f, 6f, 26f),
        ToolKind.Highlighter => Math.Clamp(2f + width * 0.55f, 4f, 26f),
        _ => Math.Clamp(1.5f + width * 1.65f, 3f, 24f)
    };

    /// <summary>Logarithmic slider conversion matching <c>sizeToT(k, v)</c> (0..1000).</summary>
    public static int WidthValueToSlider(ToolKind tool, float value)
    {
        var (lo, hi) = WidthRangeFor(tool);
        float clamped = Math.Clamp(value, lo, hi);
        return (int)MathF.Round(MathF.Log(clamped / lo) / MathF.Log(hi / lo) * 1000f);
    }

    /// <summary>Logarithmic slider inverse matching <c>tToSize(k, t)</c>.</summary>
    public static float WidthSliderToValue(ToolKind tool, int sliderValue)
    {
        var (lo, hi) = WidthRangeFor(tool);
        float t = Math.Clamp(sliderValue, 0, 1000);
        float v = lo * MathF.Pow(hi / lo, t / 1000f);
        return v < 10f ? MathF.Round(v * 10f) / 10f : MathF.Round(v * 2f) / 2f;
    }

    public static string FormatWidthGerman(float value)
        => value.ToString("0.#", CultureInfo.GetCultureInfo("de-DE"));

    public static string FormatSmoothGerman(float smoothing)
        => smoothing <= 0.001f ? "Aus" : $"{MathF.Round(smoothing * 100f):0} %";

    public static string FormatGraphStepGerman(float step)
        => (MathF.Abs(step - 0.5f) < 0.01f ? "½" : step.ToString("0.#", CultureInfo.GetCultureInfo("de-DE"))) + " Kästchen";
}

/// <summary>
/// Persisted default settings for newly drawn coordinate systems (<c>S.graph</c>).
/// </summary>
public sealed class GraphSettings
{
    public float Step { get; set; } = 1f;
    public string LabelX { get; set; } = "x";
    public string LabelY { get; set; } = "y";
    public string LabelX3D { get; set; } = "x";
    public string LabelY3D { get; set; } = "y";
    public string LabelZ3D { get; set; } = "z";

    public GraphSettings Clone() => new()
    {
        Step = Step,
        LabelX = LabelX,
        LabelY = LabelY,
        LabelX3D = LabelX3D,
        LabelY3D = LabelY3D,
        LabelZ3D = LabelZ3D
    };
}

/// <summary>
/// Persisted default formatting for newly created <see cref="TextItem"/> boxes (<c>S.text</c>).
/// </summary>
public sealed class TextToolSettings
{
    public TextFontFamily FontFamily { get; set; } = TextFontFamily.Sans;
    public float FontSize { get; set; } = 20f;
    public TextAlignment Alignment { get; set; } = TextAlignment.Left;

    public TextToolSettings Clone() => new()
    {
        FontFamily = FontFamily,
        FontSize = FontSize,
        Alignment = Alignment
    };
}

/// <summary>
/// Last chosen paper format in the "Neue Seite" dialog (<c>store.get('paper')</c>).
/// </summary>
public sealed class LastPaperPreference
{
    public PaperFormat Format { get; set; } = PaperFormat.Infinite;
    public PaperOrientation Orientation { get; set; } = PaperOrientation.Portrait;
    public PaperTemplate Template { get; set; } = PaperTemplate.Standard;

    public LastPaperPreference Clone() => new()
    {
        Format = Format,
        Orientation = Orientation,
        Template = Template
    };
}

/// <summary>
/// All user-persisted NoteApp preferences matching <c>localStorage</c> keys in <c>app.js</c>.
/// </summary>
public sealed class AppSettings
{
    public bool DarkMode { get; set; }
    public bool FingerDraw { get; set; }
    public bool SnapToGrid { get; set; }

    public float[] SmoothPresets { get; set; } = [.. AppPalette.SmoothPresets];
    public int SmoothIndex { get; set; } = AppPalette.DefaultSmoothIndex;

    public float PenOpacity { get; set; } = AppPalette.PenAlphaDefault;
    public float HighlighterOpacity { get; set; } = AppPalette.HighlighterAlphaLight;

    public string PenColor { get; set; } = "ink";
    public string HighlighterColor { get; set; } = "#fdd835";
    public string TapeColor { get; set; } = "#8ec5ef";

    public float[] PenWidthPresets { get; set; } = [.. AppPalette.PenWidths];
    public float[] HighlighterWidthPresets { get; set; } = [.. AppPalette.HighlighterWidths];
    public float[] TapeWidthPresets { get; set; } = [.. AppPalette.TapeWidths];

    public int PenSizeIndex { get; set; } = AppPalette.DefaultPenSizeIndex;
    public int HighlighterSizeIndex { get; set; } = AppPalette.DefaultHighlighterSizeIndex;
    public int TapeSizeIndex { get; set; } = AppPalette.DefaultTapeSizeIndex;

    public TapePattern TapePattern { get; set; } = TapePattern.Streifen;
    public bool HighlighterStraight { get; set; }
    public bool TapeStraight { get; set; }

    /// <summary>Active shape wire key (<c>"rect"</c>, <c>"axes2"</c>, or <c>"custom:&lt;id&gt;"</c>).</summary>
    public string ActiveShapeKey { get; set; } = "rect";

    public GraphSettings Graph { get; set; } = new();
    public ShapeStyle ShapeStyle { get; set; } = new();
    public TextToolSettings Text { get; set; } = new();
    public LastPaperPreference LastPaper { get; set; } = new();

    /// <summary>Up to 8 recently picked custom hex colors (<c>recentColors</c>).</summary>
    public List<string> RecentColors { get; set; } = new();

    public bool ShowPerfHud { get; set; }

    public float Smoothing => SmoothPresets[Math.Clamp(SmoothIndex, 0, SmoothPresets.Length - 1)];
    public float PenWidth => PenWidthPresets[Math.Clamp(PenSizeIndex, 0, PenWidthPresets.Length - 1)];
    public float HighlighterWidth => HighlighterWidthPresets[Math.Clamp(HighlighterSizeIndex, 0, HighlighterWidthPresets.Length - 1)];
    public float TapeWidth => TapeWidthPresets[Math.Clamp(TapeSizeIndex, 0, TapeWidthPresets.Length - 1)];

    public string GetColorFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterColor,
        ToolKind.Tape => TapeColor,
        _ => PenColor
    };

    public void SetColorFor(ToolKind tool, string colorKey)
    {
        switch (tool)
        {
            case ToolKind.Highlighter: HighlighterColor = colorKey; break;
            case ToolKind.Tape: TapeColor = colorKey; break;
            default: PenColor = colorKey; break;
        }
    }

    public float GetWidthFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterWidth,
        ToolKind.Tape => TapeWidth,
        _ => PenWidth
    };

    public float[] GetWidthPresetsFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterWidthPresets,
        ToolKind.Tape => TapeWidthPresets,
        _ => PenWidthPresets
    };

    public int GetSizeIndexFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterSizeIndex,
        ToolKind.Tape => TapeSizeIndex,
        _ => PenSizeIndex
    };

    public void SetSizeIndexFor(ToolKind tool, int index)
    {
        float[] presets = GetWidthPresetsFor(tool);
        int clamped = Math.Clamp(index, 0, presets.Length - 1);
        switch (tool)
        {
            case ToolKind.Highlighter: HighlighterSizeIndex = clamped; break;
            case ToolKind.Tape: TapeSizeIndex = clamped; break;
            default: PenSizeIndex = clamped; break;
        }
    }

    public void SetCurrentPresetWidthFor(ToolKind tool, float width)
    {
        var (lo, hi) = AppPalette.WidthRangeFor(tool);
        float[] presets = GetWidthPresetsFor(tool);
        int idx = Math.Clamp(GetSizeIndexFor(tool), 0, presets.Length - 1);
        presets[idx] = Math.Clamp(width, lo, hi);
    }

    public float GetOpacityFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterOpacity,
        ToolKind.Tape => 1f,
        _ => PenOpacity
    };

    public void SetOpacityFor(ToolKind tool, float opacity)
    {
        float clamped = Math.Clamp(opacity, AppPalette.MinOpacity, 1f);
        if (tool == ToolKind.Highlighter) HighlighterOpacity = clamped;
        else if (tool != ToolKind.Tape) PenOpacity = clamped;
    }

    public bool IsStraightFor(ToolKind tool) => tool switch
    {
        ToolKind.Highlighter => HighlighterStraight,
        ToolKind.Tape => TapeStraight,
        _ => false
    };

    /// <summary>
    /// Prepends <paramref name="hex"/> to <see cref="RecentColors"/> (max 8), replacing the front entry
    /// if the Manhattan RGB distance is &lt; 24 (matches <c>cpRemember</c> in <c>app.js</c>).
    /// </summary>
    public void RememberRecentColor(string hex)
    {
        if (!AppPalette.IsValidHex6(hex)) return;
        string normalized = hex.ToLowerInvariant();
        if (RecentColors.Count > 0)
        {
            Color first = AppPalette.ParseHex(RecentColors[0]);
            Color next = AppPalette.ParseHex(normalized);
            int dist = Math.Abs(first.R - next.R) + Math.Abs(first.G - next.G) + Math.Abs(first.B - next.B);
            if (dist < 24)
                RecentColors.RemoveAt(0);
        }

        RecentColors.RemoveAll(c => string.Equals(c, normalized, StringComparison.OrdinalIgnoreCase));
        RecentColors.Insert(0, normalized);
        if (RecentColors.Count > AppPalette.MaxRecentColors)
            RecentColors.RemoveRange(AppPalette.MaxRecentColors, RecentColors.Count - AppPalette.MaxRecentColors);
    }

    /// <summary>
    /// Validates and repairs all settings fields after deserialization (matches <c>app.js</c> startup guards).
    /// </summary>
    public void Sanitize()
    {
        if (SmoothPresets == null || SmoothPresets.Length != AppPalette.SmoothPresets.Length)
            SmoothPresets = [.. AppPalette.SmoothPresets];
        else
            for (int i = 0; i < SmoothPresets.Length; i++)
                SmoothPresets[i] = float.IsFinite(SmoothPresets[i]) ? Math.Clamp(SmoothPresets[i], 0f, 1f) : AppPalette.SmoothPresets[i];
        SmoothIndex = Math.Clamp(SmoothIndex, 0, SmoothPresets.Length - 1);

        PenOpacity = float.IsFinite(PenOpacity) ? Math.Clamp(PenOpacity, AppPalette.MinOpacity, 1f) : AppPalette.PenAlphaDefault;
        HighlighterOpacity = float.IsFinite(HighlighterOpacity) ? Math.Clamp(HighlighterOpacity, AppPalette.MinOpacity, 1f) : AppPalette.HighlighterAlphaLight;

        PenWidthPresets = SanitizePresets(PenWidthPresets, AppPalette.PenWidths, AppPalette.PenWidthMin, AppPalette.PenWidthMax);
        HighlighterWidthPresets = SanitizePresets(HighlighterWidthPresets, AppPalette.HighlighterWidths, AppPalette.HighlighterWidthMin, AppPalette.HighlighterWidthMax);
        TapeWidthPresets = SanitizePresets(TapeWidthPresets, AppPalette.TapeWidths, AppPalette.TapeWidthMin, AppPalette.TapeWidthMax);

        PenSizeIndex = Math.Clamp(PenSizeIndex, 0, PenWidthPresets.Length - 1);
        HighlighterSizeIndex = Math.Clamp(HighlighterSizeIndex, 0, HighlighterWidthPresets.Length - 1);
        TapeSizeIndex = Math.Clamp(TapeSizeIndex, 0, TapeWidthPresets.Length - 1);

        if (string.IsNullOrWhiteSpace(PenColor)) PenColor = "ink";
        if (string.IsNullOrWhiteSpace(HighlighterColor)) HighlighterColor = "#fdd835";
        if (string.IsNullOrWhiteSpace(TapeColor)) TapeColor = "#8ec5ef";

        bool validCustom = ActiveShapeKey != null
            && ActiveShapeKey.StartsWith("custom:", StringComparison.Ordinal)
            && ActiveShapeKey.Length > "custom:".Length;
        if (!validCustom && !ModelWireKeys.TryParseShapeKind(ActiveShapeKey, out _))
        {
            ActiveShapeKey = "rect";
        }

        Graph ??= new GraphSettings();
        if (!Array.Exists(AppPalette.GraphSteps, s => MathF.Abs(s - Graph.Step) < 0.01f))
            Graph.Step = 1f;
        Graph.LabelX = TrimLabel(Graph.LabelX);
        Graph.LabelY = TrimLabel(Graph.LabelY);
        Graph.LabelX3D = TrimLabel(Graph.LabelX3D);
        Graph.LabelY3D = TrimLabel(Graph.LabelY3D);
        Graph.LabelZ3D = TrimLabel(Graph.LabelZ3D);

        ShapeStyle ??= new ShapeStyle();
        Text ??= new TextToolSettings();
        if (!float.IsFinite(Text.FontSize) || Text.FontSize <= 4f || Text.FontSize >= 400f)
            Text.FontSize = 20f;

        LastPaper ??= new LastPaperPreference();
        RecentColors = (RecentColors ?? new List<string>())
            .Where(AppPalette.IsValidHex6)
            .Select(c => c.ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .Take(AppPalette.MaxRecentColors)
            .ToList();
    }

    private static float[] SanitizePresets(float[]? values, float[] defaults, float lo, float hi)
    {
        if (values == null || values.Length != defaults.Length)
            return [.. defaults];
        var result = new float[defaults.Length];
        for (int i = 0; i < defaults.Length; i++)
            result[i] = float.IsFinite(values[i]) ? Math.Clamp(values[i], lo, hi) : defaults[i];
        return result;
    }

    private static string TrimLabel(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.Length > AppPalette.GraphLabelMaxLength ? s[..AppPalette.GraphLabelMaxLength] : s;
    }

    public AppSettings Clone() => new()
    {
        DarkMode = DarkMode,
        FingerDraw = FingerDraw,
        SnapToGrid = SnapToGrid,
        SmoothPresets = [.. SmoothPresets],
        SmoothIndex = SmoothIndex,
        PenOpacity = PenOpacity,
        HighlighterOpacity = HighlighterOpacity,
        PenColor = PenColor,
        HighlighterColor = HighlighterColor,
        TapeColor = TapeColor,
        PenWidthPresets = [.. PenWidthPresets],
        HighlighterWidthPresets = [.. HighlighterWidthPresets],
        TapeWidthPresets = [.. TapeWidthPresets],
        PenSizeIndex = PenSizeIndex,
        HighlighterSizeIndex = HighlighterSizeIndex,
        TapeSizeIndex = TapeSizeIndex,
        TapePattern = TapePattern,
        HighlighterStraight = HighlighterStraight,
        TapeStraight = TapeStraight,
        ActiveShapeKey = ActiveShapeKey,
        Graph = Graph.Clone(),
        ShapeStyle = ShapeStyle.Clone(),
        Text = Text.Clone(),
        LastPaper = LastPaper.Clone(),
        RecentColors = new List<string>(RecentColors),
        ShowPerfHud = ShowPerfHud
    };
}

/// <summary>
/// Active lasso / shape selection state (<c>S.sel</c>).
/// </summary>
public sealed class SelectionState
{
    public HashSet<string> Ids { get; } = new(StringComparer.Ordinal);
    public WorldRect Bounds { get; set; } = WorldRect.Empty;

    /// <summary>
    /// True immediately after drawing a shape in the Shape tool (no selection toolbar;
    /// restyling applies to this shape and switching tools clears it).
    /// </summary>
    public bool IsAuto { get; set; }

    public bool IsEmpty => Ids.Count == 0;
}

/// <summary>
/// Snapshot entry in the undo/redo timeline (<c>S.undo</c> / <c>S.redo</c>),
/// preserving both the ordered item list and DIN sheet count.
/// </summary>
public sealed record UndoEntry(
    List<CanvasItem> ItemsSnapshot,
    int SheetCount);

/// <summary>
/// Runtime state of the currently open note page in the editor (<c>S</c> in <c>app.js</c>).
/// </summary>
public sealed class DocumentState
{
    public const int MaxUndoDepth = 150;

    public PageIndexEntry? CurrentPage { get; set; }
    public List<CanvasItem> Items { get; private set; } = new();
    public PaperConfig Paper { get; set; } = PaperConfig.CreateInfinite();
    public ViewState View { get; set; } = new();
    public float TileZoomLevel { get; set; } = 1.0f;
    public AppSettings Settings { get; set; } = new();

    public ToolKind ActiveTool { get; set; } = ToolKind.Pen;
    public RenderMode RenderMode { get; set; } = RenderMode.TileCache;
    public SelectionState? Selection { get; set; }

    /// <summary>
    /// Per-session Cornell blur toggle for the Notes column (<c>S.cornellHide</c>, intentionally not persisted).
    /// </summary>
    public bool CornellHideNotes { get; set; }

    public bool IsDirty { get; set; }
    public bool ThumbnailDirty { get; set; }

    public List<UndoEntry> UndoHistory { get; } = new();
    public List<UndoEntry> RedoHistory { get; } = new();

    public bool CanUndo => UndoHistory.Count > 0;
    public bool CanRedo => RedoHistory.Count > 0;

    // Convenience forwarding properties to Settings
    public bool DarkMode { get => Settings.DarkMode; set => Settings.DarkMode = value; }
    public bool SnapToGrid { get => Settings.SnapToGrid; set => Settings.SnapToGrid = value; }
    public bool FingerDraw { get => Settings.FingerDraw; set => Settings.FingerDraw = value; }
    public bool ShowPerfHud { get => Settings.ShowPerfHud; set => Settings.ShowPerfHud = value; }

    public ShapeKind? ActiveBuiltInShape
        => ModelWireKeys.TryParseShapeKind(Settings.ActiveShapeKey, out ShapeKind kind) ? kind : null;

    public string? ActiveCustomShapeId
        => Settings.ActiveShapeKey.StartsWith("custom:", StringComparison.Ordinal)
            ? Settings.ActiveShapeKey["custom:".Length..]
            : null;

    public string ActiveColorKey => Settings.GetColorFor(ActiveTool);
    public float ActiveWidth => Settings.GetWidthFor(ActiveTool);
    public float ActiveOpacity => Settings.GetOpacityFor(ActiveTool);

    public void ReplaceItems(List<CanvasItem> nextItems)
    {
        Items = nextItems;
    }

    /// <summary>
    /// Removes Explanation/Note marks whose last attached target item was removed between
    /// <paramref name="previous"/> and <paramref name="next"/> (<c>dropOrphanNotes</c> in <c>app.js</c>).
    /// </summary>
    public static List<CanvasItem> DropOrphanNotes(
        IReadOnlyList<CanvasItem> previous,
        List<CanvasItem> next,
        out List<StrokeItem> droppedNotes)
    {
        droppedNotes = new List<StrokeItem>();
        HashSet<string>? noteIds = null;
        for (int i = 0; i < next.Count; i++)
        {
            if (next[i] is StrokeItem s && s.IsNoteMark)
                (noteIds ??= new HashSet<string>(StringComparer.Ordinal)).Add(s.Id);
        }

        if (noteIds == null) return next;

        var stillLinked = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < next.Count; i++)
        {
            string? on = next[i].AttachedToId;
            if (on != null && noteIds.Contains(on))
                stillLinked.Add(on);
        }

        var goneNoteIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < previous.Count; i++)
        {
            string? on = previous[i].AttachedToId;
            if (on != null && noteIds.Contains(on) && !stillLinked.Contains(on))
                goneNoteIds.Add(on);
        }

        if (goneNoteIds.Count == 0) return next;

        var filtered = new List<CanvasItem>(next.Count - goneNoteIds.Count);
        for (int i = 0; i < next.Count; i++)
        {
            CanvasItem item = next[i];
            if (goneNoteIds.Contains(item.Id) && item is StrokeItem noteStroke)
                droppedNotes.Add(noteStroke);
            else
                filtered.Add(item);
        }

        return filtered;
    }

    /// <summary>
    /// Commits a new immutable item snapshot to the document, pushing the previous state onto <see cref="UndoHistory"/>.
    /// Automatically drops orphaned note marks when items are removed.
    /// </summary>
    public List<StrokeItem> Commit(List<CanvasItem> nextItems, int? newSheetCount = null)
    {
        List<StrokeItem> droppedNotes;
        if (nextItems.Count < Items.Count)
            nextItems = DropOrphanNotes(Items, nextItems, out droppedNotes);
        else
            droppedNotes = new List<StrokeItem>();

        UndoHistory.Add(new UndoEntry(Items, Paper.EffectiveSheetCount));
        if (UndoHistory.Count > MaxUndoDepth)
            UndoHistory.RemoveAt(0);

        RedoHistory.Clear();
        Items = nextItems;
        if (newSheetCount.HasValue && Paper.HasFixedPaper)
            Paper.SheetCount = Math.Max(1, newSheetCount.Value);

        MarkDirty();
        return droppedNotes;
    }

    public UndoEntry? Undo() => StepHistory(UndoHistory, RedoHistory);
    public UndoEntry? Redo() => StepHistory(RedoHistory, UndoHistory);

    private UndoEntry? StepHistory(List<UndoEntry> from, List<UndoEntry> to)
    {
        if (from.Count == 0) return null;

        to.Add(new UndoEntry(Items, Paper.EffectiveSheetCount));
        UndoEntry entry = from[^1];
        from.RemoveAt(from.Count - 1);

        Items = entry.ItemsSnapshot;
        if (Paper.HasFixedPaper)
            Paper.SheetCount = Math.Max(1, entry.SheetCount);

        // Preserve selection for items that still exist after undo/redo (stepHistory in app.js)
        if (Selection != null)
        {
            var liveIds = new HashSet<string>(Items.Select(i => i.Id), StringComparer.Ordinal);
            Selection.Ids.IntersectWith(liveIds);
            if (Selection.Ids.Count == 0)
            {
                Selection = null;
            }
            else
            {
                var bb = WorldRect.Empty;
                for (int i = 0; i < Items.Count; i++)
                    if (Selection.Ids.Contains(Items[i].Id))
                        bb = bb.Union(Items[i].Bounds);
                Selection.Bounds = bb;
            }
        }

        MarkDirty();
        return entry;
    }

    public void MarkDirty()
    {
        IsDirty = true;
        ThumbnailDirty = true;
        if (CurrentPage != null)
            CurrentPage.UpdatedMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }

    /// <summary>
    /// Returns a new list with <paramref name="added"/> appended and assigned strictly increasing <see cref="CanvasItem.Order"/>.
    /// Matches <c>appendItems</c> in <c>app.js</c>.
    /// </summary>
    public List<CanvasItem> AppendItems(IEnumerable<CanvasItem> added)
    {
        double baseOrder = Items.Count > 0 ? Items[^1].Order : 0.0;
        var next = new List<CanvasItem>(Items);
        int idx = 0;
        foreach (CanvasItem item in added)
        {
            item.Order = baseOrder + (++idx);
            next.Add(item);
        }
        return next;
    }

    /// <summary>
    /// Splices new <see cref="ImageItem"/>s directly after existing images (beneath ink strokes)
    /// using fractional <see cref="CanvasItem.Order"/> keys. Matches <c>withImages</c> in <c>app.js</c>.
    /// </summary>
    public List<CanvasItem> InsertImages(IReadOnlyList<ImageItem> added)
    {
        if (added.Count == 0) return new List<CanvasItem>(Items);

        int k = 0;
        for (int i = 0; i < Items.Count; i++)
            if (Items[i].ItemKind == ItemKind.Image)
                k = i + 1;

        double lo = k > 0 ? Items[k - 1].Order : (Items.Count > 0 ? Items[0].Order - added.Count - 1 : 0.0);
        double hi = k < Items.Count ? Items[k].Order : lo + added.Count + 1;

        for (int m = 0; m < added.Count; m++)
            added[m].Order = lo + (hi - lo) * (m + 1) / (added.Count + 1);

        var next = new List<CanvasItem>(Items.Count + added.Count);
        for (int i = 0; i < k; i++) next.Add(Items[i]);
        for (int i = 0; i < added.Count; i++) next.Add(added[i]);
        for (int i = k; i < Items.Count; i++) next.Add(Items[i]);
        return next;
    }

    public int TotalPoints
    {
        get
        {
            int total = 0;
            for (int i = 0; i < Items.Count; i++)
                if (Items[i] is StrokeItem s)
                    total += s.Points.Count;
            return total;
        }
    }

    public WorldRect ContentBounds()
    {
        var rect = WorldRect.Empty;
        for (int i = 0; i < Items.Count; i++)
            rect = rect.Union(Items[i].Bounds);
        if (rect.IsEmpty && Paper.HasFixedPaper)
            rect = Paper.SheetRect(0);
        return rect;
    }

    public IEnumerable<StrokeItem> EnumerateStrokes()
    {
        for (int i = 0; i < Items.Count; i++)
            if (Items[i] is StrokeItem s)
                yield return s;
    }

    public IEnumerable<ImageItem> EnumerateImages()
    {
        for (int i = 0; i < Items.Count; i++)
            if (Items[i] is ImageItem img)
                yield return img;
    }

    public IEnumerable<TextItem> EnumerateTexts()
    {
        for (int i = 0; i < Items.Count; i++)
            if (Items[i] is TextItem txt)
                yield return txt;
    }

    public CanvasItem? FindItemById(string id)
    {
        for (int i = 0; i < Items.Count; i++)
            if (string.Equals(Items[i].Id, id, StringComparison.Ordinal))
                return Items[i];
        return null;
    }

    /// <summary>
    /// Deterministically disposes all Win2D GPU geometries cached on items in the active page
    /// and in undo/redo snapshots.
    /// </summary>
    public void DisposeAllGeometries()
    {
        var visited = new HashSet<object?>(ReferenceEqualityComparer.Instance);

        void DisposeList(List<CanvasItem> list)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] is StrokeItem s && visited.Add(s))
                    s.DisposeGeometry();
            }
        }

        DisposeList(Items);
        for (int i = 0; i < UndoHistory.Count; i++) DisposeList(UndoHistory[i].ItemsSnapshot);
        for (int i = 0; i < RedoHistory.Count; i++) DisposeList(RedoHistory[i].ItemsSnapshot);
    }

    public void ResetForPage(PageIndexEntry page, List<CanvasItem> items)
    {
        DisposeAllGeometries();
        CurrentPage = page;
        Items = items;
        Paper = page.Paper.Clone();
        Paper.Pattern = page.Background;
        View = page.View?.Clone() ?? new ViewState();
        TileZoomLevel = View.Zoom;
        Selection = null;
        CornellHideNotes = false;
        UndoHistory.Clear();
        RedoHistory.Clear();
        IsDirty = false;
        ThumbnailDirty = false;
    }
}
