using System.Numerics;
using NotizenWinUI.Models;

namespace NotizenWinUI.Storage;

/// <summary>
/// Deterministic benchmark stroke generator (+500 / +2000 strokes) supporting
/// Infinite canvas as well as DIN A4/A3 (Portrait, Landscape, and Cornell) sheets.
/// </summary>
public static class StressTestGenerator
{
    private static readonly string[] PenStressColors =
    [
        "ink",
        "ink",
        "ink",
        "ink",
        "#1e88e5",
        "#e53935",
        "#43a047",
        "#8e24aa"
    ];

    private static readonly string[] HighlighterStressColors =
    [
        "#fdd835",
        "#fdd835",
        "#fdd835",
        "#43a047",
        "#1e88e5",
        "#fb8c00",
        "#8e24aa"
    ];

    private static readonly float[] PenStressWidths = [1.8f, 2.5f, 3.2f, 4.0f];
    private static readonly float[] HighlighterStressWidths = [10f, 14f, 18f, 22f];

    /// <summary>
    /// Generates <paramref name="count"/> realistic cursive, highlighter, rectangle, and arrow strokes
    /// distributed neatly across DIN sheets (auto-expanding <see cref="PaperConfig.SheetCount"/>)
    /// or a 1600×2400 region on an infinite canvas.
    /// </summary>
    public static List<StrokeItem> GenerateStrokes(int count, PaperConfig paper, int seed = 42)
    {
        ArgumentNullException.ThrowIfNull(paper);
        if (count <= 0)
            return new List<StrokeItem>();

        var rng = new Random(seed);
        var result = new List<StrokeItem>(count);

        bool fixedPaper = paper.HasFixedPaper;
        int colsPerSheet = paper.IsA3Landscape ? 10 : (paper.Orientation == PaperOrientation.Landscape ? 7 : 5);
        int rowsPerSheet = paper.Format == PaperFormat.A3 && paper.Orientation == PaperOrientation.Portrait ? 34 : 24;
        int strokesPerSheet = colsPerSheet * rowsPerSheet;

        const float sheetMarginX = 52f;
        const float sheetMarginTop = 58f;
        const float sheetMarginBottom = 52f;

        const float infWidth = 1600f;
        const float infHeight = 2400f;
        const float infMargin = 40f;
        const int infCols = 10;
        const int infRows = 58;
        const int infSlotsPerPass = infCols * infRows;

        if (fixedPaper)
        {
            int requiredSheets = Math.Max(1, (int)Math.Ceiling(count / (double)strokesPerSheet));
            if (paper.SheetCount < requiredSheets)
                paper.SheetCount = requiredSheets;
        }

        for (int i = 0; i < count; i++)
        {
            float baseX;
            float baseY;
            float cellW;
            float cellH;

            if (fixedPaper)
            {
                int sheetIdx = i / strokesPerSheet;
                int localIdx = i % strokesPerSheet;
                WorldRect sheet = paper.SheetRect(sheetIdx);

                int row = localIdx / colsPerSheet;
                int col = localIdx % colsPerSheet;

                cellW = MathF.Max(40f, (sheet.Width - 2f * sheetMarginX) / colsPerSheet);
                cellH = MathF.Max(20f, (sheet.Height - sheetMarginTop - sheetMarginBottom) / rowsPerSheet);
                baseX = sheet.Left + sheetMarginX + col * cellW + NextFloat(rng, 2f, 10f);
                baseY = sheet.Top + sheetMarginTop + (row + 0.5f) * cellH + NextFloat(rng, -3f, 3f);
            }
            else
            {
                int pass = i / infSlotsPerPass;
                int localIdx = i % infSlotsPerPass;
                int row = localIdx / infCols;
                int col = localIdx % infCols;

                cellW = (infWidth - 2f * infMargin) / infCols;
                cellH = (infHeight - 2f * infMargin) / infRows;

                float passJitterX = (pass % 3) * 8f;
                float passJitterY = ((pass / 3) % 3) * 9f;

                baseX = infMargin + col * cellW + passJitterX + NextFloat(rng, 2f, 8f);
                baseY = infMargin + (row + 0.5f) * cellH + passJitterY + NextFloat(rng, -3f, 3f);

                baseX = Math.Clamp(baseX, infMargin, infWidth - infMargin - cellW * 0.75f);
                baseY = Math.Clamp(baseY, infMargin + 16f, infHeight - infMargin - 16f);
            }

            double roll = rng.NextDouble();
            StrokeItem stroke = roll < 0.78
                ? CreateCursiveWordStroke(rng, baseX, baseY, cellW, cellH)
                : roll < 0.92
                    ? CreateHighlighterStroke(rng, baseX, baseY, cellW)
                    : roll < 0.96
                        ? CreateRectStroke(rng, baseX, baseY, cellW, cellH)
                        : CreateArrowStroke(rng, baseX, baseY, cellW, cellH);

            stroke.Order = i + 1;
            stroke.RecomputeBounds();
            result.Add(stroke);
        }

        return result;
    }

    /// <summary>
    /// Convenience wrapper returning the generated strokes as <see cref="CanvasItem"/> entries
    /// ready to be passed to <see cref="DocumentState.AppendItems"/>.
    /// </summary>
    public static List<CanvasItem> GenerateItems(int count, PaperConfig paper, int seed = 42)
    {
        List<StrokeItem> strokes = GenerateStrokes(count, paper, seed);
        var items = new List<CanvasItem>(strokes.Count);
        for (int i = 0; i < strokes.Count; i++)
            items.Add(strokes[i]);
        return items;
    }

    private static StrokeItem CreateCursiveWordStroke(Random rng, float baseX, float baseY, float cellW, float cellH)
    {
        int pointCount = rng.Next(20, 46);
        float wordWidth = cellW * NextFloat(rng, 0.56f, 0.86f);
        float ampY = MathF.Min(cellH * 0.24f, NextFloat(rng, 4.5f, 9.5f));
        float cycles = NextFloat(rng, 3.0f, 7.5f);
        float phase = NextFloat(rng, 0f, MathF.Tau);
        float harmonicPhase = NextFloat(rng, 0f, MathF.Tau);
        float slant = NextFloat(rng, -0.04f, 0.04f);

        var points = new List<StrokePoint>(pointCount);
        for (int p = 0; p < pointCount; p++)
        {
            float t = pointCount > 1 ? p / (float)(pointCount - 1) : 0f;
            float angle = t * cycles * MathF.Tau + phase;

            float loopX = MathF.Cos(angle) * (wordWidth / (cycles * 6.5f));
            float x = baseX + t * wordWidth + loopX;
            float envelope = 0.55f + 0.45f * MathF.Sin(t * MathF.PI);
            float y = baseY
                + slant * (x - baseX)
                + MathF.Sin(angle) * ampY * envelope
                + MathF.Sin(angle * 0.47f + harmonicPhase) * (ampY * 0.45f);

            float downstrokeBias = 0.5f + 0.5f * MathF.Cos(angle);
            float pressure = Math.Clamp(0.30f + 0.42f * envelope + 0.18f * downstrokeBias, 0.3f, 0.9f);
            points.Add(new StrokePoint(x, y, pressure));
        }

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = PenStressWidths[rng.Next(PenStressWidths.Length)],
            IsHighlighter = false
        };
    }

    private static StrokeItem CreateHighlighterStroke(Random rng, float baseX, float baseY, float cellW)
    {
        int pointCount = rng.Next(15, 27);
        float length = cellW * NextFloat(rng, 0.65f, 0.92f);
        float yOffset = NextFloat(rng, 2f, 6f);
        float wobblePhase = NextFloat(rng, 0f, MathF.Tau);
        float driftY = NextFloat(rng, -2.5f, 2.5f);

        var points = new List<StrokePoint>(pointCount);
        for (int p = 0; p < pointCount; p++)
        {
            float t = pointCount > 1 ? p / (float)(pointCount - 1) : 0f;
            float x = baseX + t * length;
            float y = baseY + yOffset + t * driftY + MathF.Sin(t * MathF.PI * 2.5f + wobblePhase) * 1.4f;
            float pressure = Math.Clamp(0.45f + 0.25f * MathF.Sin(t * MathF.PI) + NextFloat(rng, -0.05f, 0.05f), 0.3f, 0.9f);
            points.Add(new StrokePoint(x, y, pressure));
        }

        return new StrokeItem
        {
            Points = points,
            ColorKey = HighlighterStressColors[rng.Next(HighlighterStressColors.Length)],
            Width = HighlighterStressWidths[rng.Next(HighlighterStressWidths.Length)],
            IsHighlighter = true
        };
    }

    private static StrokeItem CreateRectStroke(Random rng, float baseX, float baseY, float cellW, float cellH)
    {
        float w = cellW * NextFloat(rng, 0.55f, 0.82f);
        float h = MathF.Min(cellH * 0.72f, NextFloat(rng, 18f, 30f));
        float x0 = baseX;
        float y0 = baseY - h * 0.5f;
        float x1 = x0 + w;
        float y1 = y0 + h;

        var points = new List<StrokePoint>(5)
        {
            new(x0, y0, 0.5f),
            new(x1, y0, 0.5f),
            new(x1, y1, 0.5f),
            new(x0, y1, 0.5f),
            new(x0, y0, 0.5f)
        };

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = rng.NextDouble() < 0.5 ? 2.2f : 3.0f,
            IsHighlighter = false,
            Shape = ShapeKind.Rect,
            ShapeMeta = new ShapeMeta
            {
                A = new Vector2(x0, y0),
                B = new Vector2(x1, y1),
                Rounded = false,
                Sloppiness = ShapeSloppiness.Exact,
                Seed = unchecked((uint)rng.Next()) | 1u
            }
        };
    }

    private static StrokeItem CreateArrowStroke(Random rng, float baseX, float baseY, float cellW, float cellH)
    {
        float length = cellW * NextFloat(rng, 0.60f, 0.86f);
        float dy = NextFloat(rng, -cellH * 0.22f, cellH * 0.22f);
        float strokeWidth = rng.NextDouble() < 0.5 ? 2.5f : 3.5f;

        Vector2 start = new(baseX, baseY - dy * 0.5f);
        Vector2 tip = new(baseX + length, baseY + dy * 0.5f);
        Vector2 dir = tip - start;
        float dist = MathF.Max(dir.Length(), 1f);
        Vector2 u = dir / dist;
        Vector2 n = new(-u.Y, u.X);

        float headLen = MathF.Min(dist * 0.35f, 10f + strokeWidth * 3.2f);
        float headHalfW = headLen * 0.42f;
        float notchBack = headLen * 0.88f;
        Vector2 shaftEnd = tip - u * notchBack;
        Vector2 backCenter = tip - u * headLen;
        Vector2 wingL = backCenter + n * headHalfW;
        Vector2 wingR = backCenter - n * headHalfW;

        // Wire-compatible spearhead encoding: shaft (0 -> 1), then closed filled head range [1..5]
        var points = new List<StrokePoint>(6)
        {
            new(start.X, start.Y, 0.5f),
            new(shaftEnd.X, shaftEnd.Y, 0.5f),
            new(wingL.X, wingL.Y, 0.5f),
            new(tip.X, tip.Y, 0.5f),
            new(wingR.X, wingR.Y, 0.5f),
            new(shaftEnd.X, shaftEnd.Y, 0.5f)
        };

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = strokeWidth,
            IsHighlighter = false,
            Shape = ShapeKind.Arrow,
            FilledRanges = [new PointRange(1, 5)],
            ShapeMeta = new ShapeMeta
            {
                A = start,
                B = tip,
                Rounded = false,
                Sloppiness = ShapeSloppiness.Exact,
                Seed = unchecked((uint)rng.Next()) | 1u
            }
        };
    }

    private static float NextFloat(Random rng, float min, float max)
        => min + (float)rng.NextDouble() * (max - min);
}
