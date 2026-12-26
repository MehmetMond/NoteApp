using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

public static class NoteStorage
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false
    };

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

    public static string GetDefaultAutoSavePath()
        => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NotizenWinUI",
            "autosave.notizen.json");

    public static async Task SaveAsync(string filePath, DocumentState doc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(doc);

        // Snapshot document synchronously on caller's thread so async I/O never races with UI mutations.
        NoteDocumentDto dto = CreateDto(doc);

        string fullPath = Path.GetFullPath(filePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        string tempPath = Path.Combine(
            directory ?? Path.GetTempPath(),
            $".{Path.GetFileName(fullPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var fs = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 65536,
                useAsync: true))
            {
                await JsonSerializer.SerializeAsync(fs, dto, JsonOptions).ConfigureAwait(false);
                await fs.FlushAsync().ConfigureAwait(false);
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        catch
        {
            TryDeleteFile(tempPath);
            throw;
        }
    }

    public static async Task LoadAsync(string filePath, DocumentState doc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(doc);

        NoteDocumentDto? dto;
        await using (var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 65536,
            useAsync: true))
        {
            dto = await JsonSerializer.DeserializeAsync<NoteDocumentDto>(fs, JsonOptions);
        }

        if (dto is null)
            return;

        List<StrokeItem> loadedStrokes = BuildStrokes(dto.Strokes);

        DisposeAllTrackedGeometries(doc);
        doc.Strokes.Clear();
        doc.UndoStack.Clear();
        doc.RedoStack.Clear();

        doc.Strokes.AddRange(loadedStrokes);

        if (dto.Paper is not null)
        {
            if (!string.IsNullOrWhiteSpace(dto.Paper.Format)
                && Enum.TryParse<PaperFormat>(dto.Paper.Format, ignoreCase: true, out PaperFormat format))
            {
                doc.Paper.Format = format;
            }

            if (!string.IsNullOrWhiteSpace(dto.Paper.Pattern)
                && Enum.TryParse<BgPattern>(dto.Paper.Pattern, ignoreCase: true, out BgPattern pattern))
            {
                doc.Paper.Pattern = pattern;
            }

            doc.Paper.SheetCount = Math.Max(1, dto.Paper.SheetCount);
        }

        doc.DarkMode = dto.DarkMode;

        if (dto.View is not null)
        {
            doc.View.Tx = SanitizeFinite(dto.View.Tx, 0f);
            doc.View.Ty = SanitizeFinite(dto.View.Ty, 0f);
            doc.View.Zoom = Math.Clamp(SanitizeFinite(dto.View.Z, 1.0f), ViewState.MinZoom, ViewState.MaxZoom);
        }
    }

    public static List<StrokeItem> GenerateStressStrokes(int count, PaperConfig paper, int seed = 42)
    {
        ArgumentNullException.ThrowIfNull(paper);
        if (count <= 0)
            return new List<StrokeItem>();

        var rng = new Random(seed);
        var result = new List<StrokeItem>(count);

        const int strokesPerSheet = 120;
        const int a4Cols = 5;
        const int a4Rows = 24;
        const float a4MarginX = 52f;
        const float a4MarginTop = 58f;
        const float a4MarginBottom = 52f;

        const float infWidth = 1600f;
        const float infHeight = 2400f;
        const float infMargin = 40f;
        const int infCols = 10;
        const int infRows = 58;
        const int infSlotsPerPass = infCols * infRows;

        if (paper.Format == PaperFormat.A4)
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

            if (paper.Format == PaperFormat.A4)
            {
                int sheetIdx = i / strokesPerSheet;
                int localIdx = i % strokesPerSheet;
                WorldRect sheet = paper.SheetRect(sheetIdx);

                int row = localIdx / a4Cols;
                int col = localIdx % a4Cols;

                cellW = (sheet.Width - 2f * a4MarginX) / a4Cols;
                cellH = (sheet.Height - a4MarginTop - a4MarginBottom) / a4Rows;
                baseX = sheet.Left + a4MarginX + col * cellW + NextFloat(rng, 2f, 10f);
                baseY = sheet.Top + a4MarginTop + (row + 0.5f) * cellH + NextFloat(rng, -3f, 3f);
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

                // Keep every generated stroke comfortably inside the 1600x2400 area.
                baseX = Math.Clamp(baseX, infMargin, infWidth - infMargin - cellW * 0.75f);
                baseY = Math.Clamp(baseY, infMargin + 16f, infHeight - infMargin - 16f);
            }

            double roll = rng.NextDouble();
            StrokeItem stroke;
            if (roll < 0.78)
            {
                stroke = CreateCursiveWordStroke(rng, baseX, baseY, cellW, cellH);
            }
            else if (roll < 0.92)
            {
                stroke = CreateHighlighterStroke(rng, baseX, baseY, cellW);
            }
            else if (roll < 0.96)
            {
                stroke = CreateRectStroke(rng, baseX, baseY, cellW, cellH);
            }
            else
            {
                stroke = CreateArrowStroke(rng, baseX, baseY, cellW, cellH);
            }

            stroke.RecomputeBounds();
            result.Add(stroke);
        }

        return result;
    }

    private static StrokeItem CreateCursiveWordStroke(Random rng, float baseX, float baseY, float cellW, float cellH)
    {
        int pointCount = rng.Next(20, 46); // 20..45 points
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

            // Cursive loops: horizontal advance with subtle backward loop modulation + ascender/descender wave.
            float loopX = MathF.Cos(angle) * (wordWidth / (cycles * 6.5f));
            float x = baseX + t * wordWidth + loopX;
            float envelope = 0.55f + 0.45f * MathF.Sin(t * MathF.PI);
            float y = baseY
                + slant * (x - baseX)
                + MathF.Sin(angle) * ampY * envelope
                + MathF.Sin(angle * 0.47f + harmonicPhase) * (ampY * 0.45f);

            // Realistic pen pressure: light touch-down/lift-off, heavier on downstrokes (0.3..0.9).
            float downstrokeBias = 0.5f + 0.5f * MathF.Cos(angle);
            float pressure = 0.30f + 0.42f * envelope + 0.18f * downstrokeBias;
            pressure = Math.Clamp(pressure, 0.3f, 0.9f);

            points.Add(new StrokePoint(x, y, pressure));
        }

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = PenStressWidths[rng.Next(PenStressWidths.Length)],
            Opacity = 1.0f,
            IsHighlighter = false
        };
    }

    private static StrokeItem CreateHighlighterStroke(Random rng, float baseX, float baseY, float cellW)
    {
        int pointCount = rng.Next(15, 27); // 15..26 points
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
            float pressure = 0.45f + 0.25f * MathF.Sin(t * MathF.PI) + NextFloat(rng, -0.05f, 0.05f);
            pressure = Math.Clamp(pressure, 0.3f, 0.9f);

            points.Add(new StrokePoint(x, y, pressure));
        }

        return new StrokeItem
        {
            Points = points,
            ColorKey = HighlighterStressColors[rng.Next(HighlighterStressColors.Length)],
            Width = HighlighterStressWidths[rng.Next(HighlighterStressWidths.Length)],
            Opacity = AppPalette.HighlighterAlphaLight,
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

        const int segsPerEdge = 5; // 4 * 5 + 1 = 21 points (within 15..45)
        var points = new List<StrokePoint>(segsPerEdge * 4 + 1);

        ReadOnlySpan<Vector2> corners =
        [
            new Vector2(x0, y0),
            new Vector2(x1, y0),
            new Vector2(x1, y1),
            new Vector2(x0, y1),
            new Vector2(x0, y0)
        ];

        for (int edge = 0; edge < 4; edge++)
        {
            Vector2 a = corners[edge];
            Vector2 b = corners[edge + 1];
            int stepCount = edge == 3 ? segsPerEdge + 1 : segsPerEdge;
            for (int s = 0; s < stepCount; s++)
            {
                float t = s / (float)segsPerEdge;
                Vector2 pt = Vector2.Lerp(a, b, t);
                float pressure = Math.Clamp(0.48f + 0.16f * MathF.Sin(t * MathF.PI), 0.3f, 0.9f);
                points.Add(new StrokePoint(pt.X, pt.Y, pressure));
            }
        }

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = rng.NextDouble() < 0.5 ? 2.2f : 3.0f,
            Opacity = 1.0f,
            IsHighlighter = false,
            Shape = ShapeKind.Rect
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

        int pointCount = rng.Next(16, 23); // 16..22 points (within 15..45)
        var points = new List<StrokePoint>(pointCount);
        for (int p = 0; p < pointCount; p++)
        {
            float t = pointCount > 1 ? p / (float)(pointCount - 1) : 0f;
            Vector2 pt = Vector2.Lerp(start, shaftEnd, t);
            float pressure = Math.Clamp(0.45f + 0.30f * MathF.Sin(t * MathF.PI), 0.3f, 0.9f);
            points.Add(new StrokePoint(pt.X, pt.Y, pressure));
        }

        Vector2 backCenter = tip - u * headLen;
        var headPoly = new List<Vector2>(4)
        {
            tip,
            backCenter + n * headHalfW,
            shaftEnd,
            backCenter - n * headHalfW
        };

        return new StrokeItem
        {
            Points = points,
            ColorKey = PenStressColors[rng.Next(PenStressColors.Length)],
            Width = strokeWidth,
            Opacity = 1.0f,
            IsHighlighter = false,
            Shape = ShapeKind.Arrow,
            FilledPolygons = [headPoly]
        };
    }

    private static NoteDocumentDto CreateDto(DocumentState doc)
    {
        var strokeDtos = new List<StrokeDto>(doc.Strokes.Count);
        for (int i = 0; i < doc.Strokes.Count; i++)
        {
            StrokeItem s = doc.Strokes[i];
            float[] flatPoints = new float[s.Points.Count * 3];
            for (int p = 0; p < s.Points.Count; p++)
            {
                StrokePoint pt = s.Points[p];
                int idx = p * 3;
                flatPoints[idx] = SanitizeFinite(pt.X, 0f);
                flatPoints[idx + 1] = SanitizeFinite(pt.Y, 0f);
                flatPoints[idx + 2] = Math.Clamp(SanitizeFinite(pt.Pressure, 0.5f), 0.01f, 1.0f);
            }

            List<float[]>? polygons = null;
            if (s.FilledPolygons is { Count: > 0 })
            {
                polygons = new List<float[]>(s.FilledPolygons.Count);
                for (int k = 0; k < s.FilledPolygons.Count; k++)
                {
                    List<Vector2> poly = s.FilledPolygons[k];
                    if (poly.Count == 0)
                        continue;

                    float[] flatPoly = new float[poly.Count * 2];
                    for (int v = 0; v < poly.Count; v++)
                    {
                        flatPoly[v * 2] = SanitizeFinite(poly[v].X, 0f);
                        flatPoly[v * 2 + 1] = SanitizeFinite(poly[v].Y, 0f);
                    }
                    polygons.Add(flatPoly);
                }

                if (polygons.Count == 0)
                    polygons = null;
            }

            strokeDtos.Add(new StrokeDto
            {
                Id = s.Id,
                Points = flatPoints,
                ColorKey = s.ColorKey,
                Width = SanitizeFinite(s.Width, 3.5f),
                Opacity = Math.Clamp(SanitizeFinite(s.Opacity, 1.0f), 0.01f, 1.0f),
                IsHighlighter = s.IsHighlighter,
                Shape = s.Shape?.ToString(),
                FilledPolygons = polygons
            });
        }

        return new NoteDocumentDto
        {
            Version = 1,
            Paper = new PaperDto
            {
                Format = doc.Paper.Format.ToString(),
                Pattern = doc.Paper.Pattern.ToString(),
                SheetCount = Math.Max(1, doc.Paper.SheetCount)
            },
            DarkMode = doc.DarkMode,
            View = new ViewDto
            {
                Tx = SanitizeFinite(doc.View.Tx, 0f),
                Ty = SanitizeFinite(doc.View.Ty, 0f),
                Z = Math.Clamp(SanitizeFinite(doc.View.Zoom, 1.0f), ViewState.MinZoom, ViewState.MaxZoom)
            },
            Strokes = strokeDtos
        };
    }

    private static List<StrokeItem> BuildStrokes(List<StrokeDto>? strokeDtos)
    {
        if (strokeDtos is null || strokeDtos.Count == 0)
            return new List<StrokeItem>();

        var strokes = new List<StrokeItem>(strokeDtos.Count);
        for (int i = 0; i < strokeDtos.Count; i++)
        {
            StrokeDto dto = strokeDtos[i];
            var points = new List<StrokePoint>(dto.Points is not null ? dto.Points.Length / 3 : 0);
            if (dto.Points is not null)
            {
                for (int p = 0; p + 2 < dto.Points.Length; p += 3)
                {
                    float x = SanitizeFinite(dto.Points[p], 0f);
                    float y = SanitizeFinite(dto.Points[p + 1], 0f);
                    float pressure = Math.Clamp(SanitizeFinite(dto.Points[p + 2], 0.5f), 0.01f, 1.0f);
                    points.Add(new StrokePoint(x, y, pressure));
                }
            }

            List<List<Vector2>>? filledPolygons = null;
            if (dto.FilledPolygons is { Count: > 0 })
            {
                filledPolygons = new List<List<Vector2>>(dto.FilledPolygons.Count);
                for (int k = 0; k < dto.FilledPolygons.Count; k++)
                {
                    float[]? flatPoly = dto.FilledPolygons[k];
                    if (flatPoly is null || flatPoly.Length < 2)
                        continue;

                    var poly = new List<Vector2>(flatPoly.Length / 2);
                    for (int v = 0; v + 1 < flatPoly.Length; v += 2)
                    {
                        poly.Add(new Vector2(
                            SanitizeFinite(flatPoly[v], 0f),
                            SanitizeFinite(flatPoly[v + 1], 0f)));
                    }

                    if (poly.Count > 0)
                        filledPolygons.Add(poly);
                }

                if (filledPolygons.Count == 0)
                    filledPolygons = null;
            }

            ShapeKind? shape = null;
            if (!string.IsNullOrWhiteSpace(dto.Shape)
                && Enum.TryParse<ShapeKind>(dto.Shape, ignoreCase: true, out ShapeKind parsedShape))
            {
                shape = parsedShape;
            }

            float defaultOpacity = dto.IsHighlighter ? AppPalette.HighlighterAlphaLight : 1.0f;
            var item = new StrokeItem
            {
                Id = string.IsNullOrWhiteSpace(dto.Id) ? Guid.NewGuid().ToString("N")[..10] : dto.Id,
                Points = points,
                ColorKey = string.IsNullOrWhiteSpace(dto.ColorKey) ? "ink" : dto.ColorKey,
                Width = Math.Clamp(SanitizeFinite(dto.Width, 3.5f), 0.25f, 200f),
                Opacity = Math.Clamp(SanitizeFinite(dto.Opacity, defaultOpacity), 0.01f, 1.0f),
                IsHighlighter = dto.IsHighlighter,
                Shape = shape,
                FilledPolygons = filledPolygons
            };

            item.RecomputeBounds();
            strokes.Add(item);
        }

        return strokes;
    }

    private static void DisposeAllTrackedGeometries(DocumentState doc)
    {
        doc.DisposeAllGeometries();

        foreach (UndoEntry entry in doc.UndoStack)
            DisposeUndoEntry(entry);

        foreach (UndoEntry entry in doc.RedoStack)
            DisposeUndoEntry(entry);
    }

    private static void DisposeUndoEntry(UndoEntry entry)
    {
        for (int i = 0; i < entry.Strokes.Count; i++)
            entry.Strokes[i].DisposeGeometry();

        if (entry.PreviousAll is not null)
        {
            for (int i = 0; i < entry.PreviousAll.Count; i++)
                entry.PreviousAll[i].DisposeGeometry();
        }
    }

    private static float NextFloat(Random rng, float min, float max)
        => min + (float)rng.NextDouble() * (max - min);

    private static float SanitizeFinite(float value, float fallback)
        => float.IsFinite(value) ? value : fallback;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Ignore cleanup failure on error path.
        }
    }

    private sealed class NoteDocumentDto
    {
        public int Version { get; set; } = 1;
        public PaperDto? Paper { get; set; }
        public bool DarkMode { get; set; } = true;
        public ViewDto? View { get; set; }
        public List<StrokeDto>? Strokes { get; set; }
    }

    private sealed class PaperDto
    {
        public string? Format { get; set; }
        public string? Pattern { get; set; }
        public int SheetCount { get; set; } = 1;
    }

    private sealed class ViewDto
    {
        public float Tx { get; set; }
        public float Ty { get; set; }
        public float Z { get; set; } = 1.0f;
    }

    private sealed class StrokeDto
    {
        public string? Id { get; set; }
        public float[]? Points { get; set; }
        public string? ColorKey { get; set; }
        public float Width { get; set; } = 3.5f;
        public float Opacity { get; set; } = 1.0f;
        public bool IsHighlighter { get; set; }
        public string? Shape { get; set; }
        public List<float[]>? FilledPolygons { get; set; }
    }
}
