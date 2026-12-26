using System.Numerics;
using System.Text;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using NotizenWinUI.Models;
using Windows.UI;
using Windows.UI.Text;

namespace NotizenWinUI.Engine;

/// <summary>
/// DirectWrite-powered rich-text layout, rendering, bounding-box measurement, and hit-testing engine
/// matching NoteApp v1.6.4 (<c>app.js</c> lines 669-725 and 5032-5245):
/// 6 font families, multi-run formatting (<c>Bold</c>, <c>Italic</c>, <c>Underline</c>,
/// <c>Strikethrough</c>, per-run <c>ColorKey</c>), CSS <c>pre-wrap</c> word wrapping,
/// <c>1.35</c> uniform line-height, and Left/Center/Right alignment.
/// </summary>
public sealed class TextEngine : IDisposable
{
    private const int MaxCachedLayouts = 160;

    private static readonly FontWeight NormalWeight = new() { Weight = 400 };
    private static readonly FontWeight BoldWeight = new() { Weight = 700 };

    private static readonly object FontLookupLock = new();
    private static Dictionary<TextFontFamily, string>? _resolvedFonts;

    private sealed class CachedLayoutEntry : IDisposable
    {
        public required CanvasTextLayout Layout { get; init; }
        public required string Signature { get; init; }
        public required bool Dark { get; init; }
        public required float MeasuredHeight { get; init; }

        public void Dispose() => Layout.Dispose();
    }

    private CanvasDevice? _cachedDevice;
    private readonly Dictionary<string, CachedLayoutEntry> _layoutCache = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _layoutLru = new();
    private bool _disposed;

    // -------------------------------------------------------------------------
    // Font Family Resolution (all 6 NoteApp families with installed-font fallback)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Resolves a <see cref="TextFontFamily"/> to the best installed Windows font family name
    /// matching NoteApp's 6 font stacks (<c>TEXT_FONTS</c> in <c>app.js</c>).
    /// </summary>
    public static string ResolveFontFamilyName(TextFontFamily family)
    {
        Dictionary<TextFontFamily, string>? map = _resolvedFonts;
        if (map == null)
        {
            lock (FontLookupLock)
            {
                map = _resolvedFonts;
                if (map == null)
                {
                    map = BuildFontMap();
                    _resolvedFonts = map;
                }
            }
        }

        return map.TryGetValue(family, out string? name) ? name : family.PrimaryFontName();
    }

    private static Dictionary<TextFontFamily, string> BuildFontMap()
    {
        HashSet<string>? installed = null;
        try
        {
            string[] systemFonts = CanvasTextFormat.GetSystemFontFamilies();
            installed = new HashSet<string>(systemFonts, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            // Headless / restricted environments gracefully fall back to primary font names
        }

        var map = new Dictionary<TextFontFamily, string>(AppPalette.TextFonts.Count);
        for (int i = 0; i < AppPalette.TextFonts.Count; i++)
        {
            TextFontDescriptor desc = AppPalette.TextFonts[i];
            string chosen = desc.PrimaryFontName;

            if (installed != null && !installed.Contains(chosen))
            {
                for (int j = 0; j < desc.FallbackFontNames.Length; j++)
                {
                    if (installed.Contains(desc.FallbackFontNames[j]))
                    {
                        chosen = desc.FallbackFontNames[j];
                        break;
                    }
                }
            }

            map[desc.Family] = chosen;
        }

        return map;
    }

    // -------------------------------------------------------------------------
    // DirectWrite Layout Construction & Measurement
    // -------------------------------------------------------------------------

    /// <summary>
    /// Creates a configured DirectWrite <see cref="CanvasTextLayout"/> for <paramref name="item"/>
    /// with 1:1 <c>pre-wrap</c> wrapping, <c>1.35x</c> uniform line height, alignment, and per-run styling.
    /// Caller owns and must dispose the returned <see cref="CanvasTextLayout"/>.
    /// </summary>
    public static CanvasTextLayout CreateTextLayout(
        ICanvasResourceCreator creator,
        TextItem item,
        bool dark)
    {
        float fontSize = MathF.Max(1f, item.FontSize);
        float layoutWidth = MathF.Max(1f, item.Width);
        float lineHeight = fontSize * AppPalette.TextLineHeightMultiplier;
        // Matches app.js baseline: (lh - asc - desc) / 2 + asc with asc ≈ 0.92*fs, desc ≈ 0.24*fs -> 1.015*fs
        float baseline = fontSize * 1.015f;

        using var format = new CanvasTextFormat
        {
            FontFamily = ResolveFontFamilyName(item.FontFamily),
            FontSize = fontSize,
            FontWeight = NormalWeight,
            FontStyle = FontStyle.Normal,
            WordWrapping = CanvasWordWrapping.Wrap,
            HorizontalAlignment = ToCanvasAlignment(item.Alignment),
            VerticalAlignment = CanvasVerticalAlignment.Top,
            LineSpacingMode = CanvasLineSpacingMode.Uniform,
            LineSpacing = lineHeight,
            LineSpacingBaseline = baseline
        };

        string fullText = BuildPlainText(item.Runs);
        var layout = new CanvasTextLayout(creator, fullText, format, layoutWidth, float.MaxValue);

        int offset = 0;
        for (int i = 0; i < item.Runs.Count; i++)
        {
            TextRun run = item.Runs[i];
            int len = run.Text?.Length ?? 0;
            if (len <= 0) continue;

            if (run.Bold)
                layout.SetFontWeight(offset, len, BoldWeight);
            if (run.Italic)
                layout.SetFontStyle(offset, len, FontStyle.Italic);
            if (run.Underline)
                layout.SetUnderline(offset, len, true);
            if (run.Strikethrough)
                layout.SetStrikethrough(offset, len, true);
            if (!string.IsNullOrEmpty(run.ColorKey))
                layout.SetColor(offset, len, AppPalette.ResolveColor(run.ColorKey, dark));

            offset += len;
        }

        return layout;
    }

    /// <summary>
    /// Measures the exact wrapped height of <paramref name="item"/> (<c>lineCount * fontSize * 1.35</c>),
    /// matching <c>textLayout(it).h</c> in <c>app.js</c>.
    /// </summary>
    public float MeasureTextHeight(ICanvasResourceCreator creator, TextItem item)
    {
        if (_disposed)
            return ComputeFallbackHeight(item);

        CachedLayoutEntry entry = GetOrBuildCachedLayout(creator, item, dark: false);
        return entry.MeasuredHeight;
    }

    /// <summary>
    /// Recomputes and stores <see cref="TextItem.Height"/> using DirectWrite layout metrics.
    /// </summary>
    public float UpdateTextHeight(ICanvasResourceCreator creator, TextItem item)
    {
        float h = MeasureTextHeight(creator, item);
        item.Height = h;
        return h;
    }

    /// <summary>
    /// Draws a <see cref="TextItem"/> onto <paramref name="ds"/> at <c>(item.X, item.Y)</c>
    /// using cached DirectWrite <see cref="CanvasTextLayout"/>.
    /// </summary>
    public void DrawTextItem(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TextItem item,
        bool dark)
    {
        if (_disposed || item.Runs.Count == 0)
            return;

        CachedLayoutEntry entry = GetOrBuildCachedLayout(creator, item, dark);
        Color baseColor = AppPalette.ResolveColor(item.ColorKey, dark);
        ds.DrawTextLayout(entry.Layout, item.X, item.Y, baseColor);
    }

    /// <summary>
    /// Maps a world-space tap point inside <paramref name="item"/> to a character caret index
    /// for click-to-edit cursor placement (matching <c>caretRangeFromPoint</c> in <c>app.js</c>).
    /// </summary>
    public int HitTestCaretIndex(ICanvasResourceCreator creator, TextItem item, Vector2 worldPt)
    {
        if (_disposed || item.Runs.Count == 0)
            return 0;

        CachedLayoutEntry entry = GetOrBuildCachedLayout(creator, item, dark: false);
        float localX = worldPt.X - item.X;
        float localY = worldPt.Y - item.Y;

        entry.Layout.HitTest(localX, localY, out CanvasTextLayoutRegion region, out bool isTrailing);
        int idx = region.CharacterIndex + (isTrailing ? region.CharacterCount : 0);
        int maxLen = BuildPlainText(item.Runs).Length;
        return Math.Clamp(idx, 0, maxLen);
    }

    // -------------------------------------------------------------------------
    // Bounding Box & Hit-Testing (1:1 port of itemBox & textAt in app.js)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Returns the visual bounding box of <paramref name="item"/> including italic/glyph overhang
    /// (<c>[x - 2, y - 2, x + w + fs * 0.3, y + h + 2]</c>).
    /// </summary>
    public static WorldRect ComputeBounds(TextItem item) => item.Bounds;

    /// <summary>
    /// Returns the exact geometric layout box <c>[x, y, x + w, y + h]</c>.
    /// </summary>
    public static WorldRect ComputeGeometryBounds(TextItem item) => item.GeometryBounds;

    /// <summary>
    /// Returns the topmost visible <see cref="TextItem"/> hit by <paramref name="worldPt"/>
    /// with 4 world-unit padding (matching <c>textAt(x, y)</c> in <c>app.js</c>).
    /// </summary>
    public static TextItem? TextAt(
        IReadOnlyList<CanvasItem> items,
        Vector2 worldPt,
        IReadOnlySet<string>? openTapeIds = null)
    {
        IReadOnlySet<string> open = openTapeIds ?? TapeEngine.GetOpenTapeIds(items);
        for (int k = items.Count - 1; k >= 0; k--)
        {
            if (items[k] is TextItem txt && TapeEngine.IsItemShown(txt, open))
            {
                if (worldPt.X >= txt.X - 4f && worldPt.X <= txt.X + txt.Width + 4f &&
                    worldPt.Y >= txt.Y - 4f && worldPt.Y <= txt.Y + txt.Height + 4f)
                {
                    return txt;
                }
            }
        }
        return null;
    }

    // -------------------------------------------------------------------------
    // Rich Text Run & Editing Helpers (1:1 with app.js text editor)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Concatenates all runs into a single plain-text string (normalizing CRLF/CR to LF).
    /// </summary>
    public static string BuildPlainText(IReadOnlyList<TextRun> runs)
    {
        if (runs.Count == 0) return string.Empty;
        if (runs.Count == 1)
            return NormalizeNewlines(runs[0].Text);

        var sb = new StringBuilder();
        for (int i = 0; i < runs.Count; i++)
            sb.Append(NormalizeNewlines(runs[i].Text));
        return sb.ToString();
    }

    /// <summary>
    /// Normalizes a sequence of rich-text runs matching <c>textRunsFrom</c> in <c>app.js</c>:
    /// drops empty runs, removes redundant color overrides matching <paramref name="baseColorKey"/>,
    /// merges adjacent runs with identical formatting, and trims trailing empty newlines.
    /// </summary>
    public static List<TextRun> NormalizeRuns(IEnumerable<TextRun> runs, string baseColorKey)
    {
        var result = new List<TextRun>();
        foreach (TextRun raw in runs)
        {
            string text = NormalizeNewlines(raw.Text);
            if (text.Length == 0) continue;

            string? colorKey = string.IsNullOrEmpty(raw.ColorKey) ||
                               string.Equals(raw.ColorKey, baseColorKey, StringComparison.OrdinalIgnoreCase)
                ? null
                : raw.ColorKey;

            var normalized = new TextRun
            {
                Text = text,
                Bold = raw.Bold,
                Italic = raw.Italic,
                Underline = raw.Underline,
                Strikethrough = raw.Strikethrough,
                ColorKey = colorKey
            };

            if (result.Count > 0 && result[^1].HasSameFormatting(normalized))
                result[^1].Text += normalized.Text;
            else
                result.Add(normalized);
        }

        // Trim trailing empty newlines (matches `while (runs.length) { l.s = l.s.replace(/\n+$/, ''); ... }`)
        while (result.Count > 0)
        {
            TextRun last = result[^1];
            string trimmed = last.Text.TrimEnd('\n');
            if (trimmed.Length > 0)
            {
                last.Text = trimmed;
                break;
            }
            result.RemoveAt(result.Count - 1);
        }

        return result;
    }

    /// <summary>
    /// Steps font size up (<paramref name="direction"/> &gt; 0) or down (&lt; 0) through <see cref="AppPalette.TextSizes"/>.
    /// Returns <c>null</c> if already at the min/max bound.
    /// </summary>
    public static float? StepFontSize(float currentSize, int direction)
    {
        float[] sizes = AppPalette.TextSizes;
        if (direction > 0)
        {
            for (int i = 0; i < sizes.Length; i++)
                if (sizes[i] > currentSize + 0.01f)
                    return sizes[i];
            return null;
        }

        for (int i = sizes.Length - 1; i >= 0; i--)
            if (sizes[i] < currentSize - 0.01f)
                return sizes[i];
        return null;
    }

    /// <summary>
    /// Creates a new <see cref="TextItem"/> positioned using the current tool defaults.
    /// </summary>
    public static TextItem CreateTextItem(
        float x,
        float y,
        float width,
        TextToolSettings toolSettings,
        string colorKey,
        IEnumerable<TextRun>? runs = null)
    {
        var item = new TextItem
        {
            X = x,
            Y = y,
            Width = MathF.Max(40f, width),
            FontFamily = toolSettings.FontFamily,
            FontSize = toolSettings.FontSize,
            ColorKey = colorKey,
            Alignment = toolSettings.Alignment,
            Runs = runs != null ? NormalizeRuns(runs, colorKey) : new List<TextRun>()
        };
        item.Height = ComputeFallbackHeight(item);
        return item;
    }

    /// <summary>
    /// Computes an approximate height without a DirectWrite device (counting explicit newlines).
    /// </summary>
    public static float ComputeFallbackHeight(TextItem item)
    {
        string text = BuildPlainText(item.Runs);
        int lines = 1;
        for (int i = 0; i < text.Length; i++)
            if (text[i] == '\n') lines++;
        return lines * MathF.Max(1f, item.FontSize) * AppPalette.TextLineHeightMultiplier;
    }

    // -------------------------------------------------------------------------
    // Layout Cache & Deterministic Disposal
    // -------------------------------------------------------------------------

    private CachedLayoutEntry GetOrBuildCachedLayout(
        ICanvasResourceCreator creator,
        TextItem item,
        bool dark)
    {
        CanvasDevice device = creator.Device;
        if (_cachedDevice != null && !ReferenceEquals(_cachedDevice, device))
            InvalidateDeviceResources();
        _cachedDevice = device;

        string sig = ComputeLayoutSignature(item);
        if (_layoutCache.TryGetValue(item.Id, out CachedLayoutEntry? existing) &&
            existing.Dark == dark &&
            string.Equals(existing.Signature, sig, StringComparison.Ordinal))
        {
            return existing;
        }

        if (existing != null)
        {
            existing.Dispose();
            _layoutCache.Remove(item.Id);
            _layoutLru.Remove(item.Id);
        }

        CanvasTextLayout layout = CreateTextLayout(creator, item, dark);
        int lineCount = Math.Max(1, layout.LineCount);
        float measuredHeight = lineCount * MathF.Max(1f, item.FontSize) * AppPalette.TextLineHeightMultiplier;

        if (_layoutCache.Count >= MaxCachedLayouts && _layoutLru.First != null)
        {
            string oldestId = _layoutLru.First.Value;
            _layoutLru.RemoveFirst();
            if (_layoutCache.Remove(oldestId, out CachedLayoutEntry? evicted))
                evicted.Dispose();
        }

        var entry = new CachedLayoutEntry
        {
            Layout = layout,
            Signature = sig,
            Dark = dark,
            MeasuredHeight = measuredHeight
        };

        _layoutCache[item.Id] = entry;
        _layoutLru.AddLast(item.Id);
        return entry;
    }

    private static string ComputeLayoutSignature(TextItem item)
    {
        var sb = new StringBuilder(64);
        sb.Append(item.Width.ToString("R"))
          .Append('|').Append((int)item.FontFamily)
          .Append('|').Append(item.FontSize.ToString("R"))
          .Append('|').Append(item.ColorKey)
          .Append('|').Append((int)item.Alignment);

        for (int i = 0; i < item.Runs.Count; i++)
        {
            TextRun r = item.Runs[i];
            sb.Append('\u001f')
              .Append(r.Bold ? 'B' : '-')
              .Append(r.Italic ? 'I' : '-')
              .Append(r.Underline ? 'U' : '-')
              .Append(r.Strikethrough ? 'K' : '-')
              .Append(r.ColorKey ?? string.Empty)
              .Append('\u001e')
              .Append(r.Text);
        }

        return sb.ToString();
    }

    private static CanvasHorizontalAlignment ToCanvasAlignment(TextAlignment alignment) => alignment switch
    {
        TextAlignment.Center => CanvasHorizontalAlignment.Center,
        TextAlignment.Right => CanvasHorizontalAlignment.Right,
        _ => CanvasHorizontalAlignment.Left
    };

    private static string NormalizeNewlines(string? s)
    {
        if (string.IsNullOrEmpty(s)) return string.Empty;
        return s.IndexOf('\r') >= 0 ? s.Replace("\r\n", "\n").Replace('\r', '\n') : s;
    }

    /// <summary>Evicts and disposes the cached layout for a single edited <see cref="TextItem"/>.</summary>
    public void InvalidateItem(string itemId)
    {
        if (_layoutCache.Remove(itemId, out CachedLayoutEntry? entry))
        {
            entry.Dispose();
            _layoutLru.Remove(itemId);
        }
    }

    /// <summary>Disposes all cached DirectWrite layouts.</summary>
    public void InvalidateCache()
    {
        foreach (CachedLayoutEntry entry in _layoutCache.Values)
            entry.Dispose();
        _layoutCache.Clear();
        _layoutLru.Clear();
    }

    /// <summary>Call when the Direct2D device is lost or recreated.</summary>
    public void InvalidateDeviceResources()
    {
        InvalidateCache();
        _cachedDevice = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        InvalidateDeviceResources();
    }
}
