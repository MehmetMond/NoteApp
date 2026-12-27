using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using NotizenWinUI.Models;
using Windows.UI;

namespace NotizenWinUI.UI.Popups;

/// <summary>
/// Self-contained Win2D Direct2D preview renderer for NoteApp v1.6.4 popups:
/// HSV color field &amp; hue slider, 7 Washi-Tape patterns (incl. Kätzchen/Hündchen/Teufelchen motifs
/// and 16-direction selection silhouette), 1€-filtered cursive <c>ℓℓℓℓ</c> smoothing sample,
/// and 2D/2D+/3D coordinate system preview with spearhead arrows and rotated axis labels.
/// </summary>
internal static class PopupPreviewRenderer
{
    private const float HeadW = 0.42f;
    private const float HeadN = 0.12f;
    private const int HeadSeg = 4;

    private static readonly CanvasStrokeStyle s_roundStyle = new()
    {
        StartCap = CanvasCapStyle.Round,
        EndCap = CanvasCapStyle.Round,
        LineJoin = CanvasLineJoin.Round
    };

    private static readonly CanvasStrokeStyle s_buttRoundStyle = new()
    {
        StartCap = CanvasCapStyle.Flat,
        EndCap = CanvasCapStyle.Flat,
        LineJoin = CanvasLineJoin.Round
    };

    // =========================================================================
    // 1. HSV Color Field & Hue Spectrum Slider (ColorPickerPopup)
    // =========================================================================

    public static void DrawHsvField(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        float width,
        float height,
        float hueDeg,
        float sat,
        float val,
        bool isDragging)
    {
        ds.Clear(Color.FromArgb(0, 0, 0, 0));
        if (width < 4f || height < 4f) return;

        const float pad = 1f;
        float rw = width - 2f * pad;
        float rh = height - 2f * pad;
        const float radius = 12f;

        Color pureHue = PopupThemeHelper.HsvToColor(hueDeg, 1f, 1f);
        using var clip = CanvasGeometry.CreateRoundedRectangle(creator, pad, pad, rw, rh, radius, radius);
        using (ds.CreateLayer(1f, clip))
        {
            ds.FillRectangle(pad, pad, rw, rh, pureHue);

            using (var whiteGrad = new CanvasLinearGradientBrush(creator,
                Color.FromArgb(255, 255, 255, 255),
                Color.FromArgb(0, 255, 255, 255))
            {
                StartPoint = new Vector2(pad, pad),
                EndPoint = new Vector2(pad + rw, pad)
            })
            {
                ds.FillRectangle(pad, pad, rw, rh, whiteGrad);
            }

            using (var blackGrad = new CanvasLinearGradientBrush(creator,
                Color.FromArgb(0, 0, 0, 0),
                Color.FromArgb(255, 0, 0, 0))
            {
                StartPoint = new Vector2(pad, pad),
                EndPoint = new Vector2(pad, pad + rh)
            })
            {
                ds.FillRectangle(pad, pad, rw, rh, blackGrad);
            }
        }

        ds.DrawRoundedRectangle(pad + 0.5f, pad + 0.5f, rw - 1f, rh - 1f, radius, radius,
            Color.FromArgb(30, 0, 0, 0), 1f);

        float kx = pad + Math.Clamp(sat, 0f, 1f) * rw;
        float ky = pad + (1f - Math.Clamp(val, 0f, 1f)) * rh;
        Color picked = PopupThemeHelper.HsvToColor(hueDeg, sat, val);
        DrawPickerKnob(ds, kx, ky, picked, isDragging ? 13.5f : 11f);
    }

    public static void DrawHueSlider(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        float width,
        float height,
        float hueDeg,
        bool isDragging)
    {
        ds.Clear(Color.FromArgb(0, 0, 0, 0));
        if (width < 24f || height < 14f) return;

        const float marginX = 12f;
        float barW = MathF.Max(1f, width - 2f * marginX);
        const float barH = 14f;
        float barY = (height - barH) * 0.5f;

        CanvasGradientStop[] stops =
        [
            new() { Position = 0f / 6f, Color = Color.FromArgb(255, 255, 0, 0) },
            new() { Position = 1f / 6f, Color = Color.FromArgb(255, 255, 255, 0) },
            new() { Position = 2f / 6f, Color = Color.FromArgb(255, 0, 255, 0) },
            new() { Position = 3f / 6f, Color = Color.FromArgb(255, 0, 255, 255) },
            new() { Position = 4f / 6f, Color = Color.FromArgb(255, 0, 0, 255) },
            new() { Position = 5f / 6f, Color = Color.FromArgb(255, 255, 0, 255) },
            new() { Position = 6f / 6f, Color = Color.FromArgb(255, 255, 0, 0) }
        ];

        using (var rainbow = new CanvasLinearGradientBrush(creator, stops)
        {
            StartPoint = new Vector2(marginX, barY),
            EndPoint = new Vector2(marginX + barW, barY)
        })
        {
            ds.FillRoundedRectangle(marginX, barY, barW, barH, 7f, 7f, rainbow);
        }

        ds.DrawRoundedRectangle(marginX + 0.5f, barY + 0.5f, barW - 1f, barH - 1f, 7f, 7f,
            Color.FromArgb(30, 0, 0, 0), 1f);

        float t = Math.Clamp(((hueDeg % 360f) + 360f) % 360f / 360f, 0f, 1f);
        float kx = marginX + t * barW;
        float ky = height * 0.5f;
        DrawPickerKnob(ds, kx, ky, PopupThemeHelper.HsvToColor(hueDeg, 1f, 1f), isDragging ? 13.5f : 11f);
    }

    private static void DrawPickerKnob(CanvasDrawingSession ds, float x, float y, Color fill, float r)
    {
        ds.FillCircle(x, y + 1.5f, r + 1.2f, Color.FromArgb(64, 0, 0, 0));
        ds.FillCircle(x, y, r, fill);
        ds.DrawCircle(x, y, r - 1.5f, Color.FromArgb(255, 255, 255, 255), 3f);
        ds.DrawCircle(x, y, r, Color.FromArgb(55, 0, 0, 0), 1f);
    }

    // =========================================================================
    // 2. Washi-Tape Swatch (ToolTunePopup & TapeBubblePopup)
    // =========================================================================

    public static void DrawTapeSwatch(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        Color baseColor,
        float width,
        float height,
        bool selected,
        bool darkMode,
        float tiltDegrees = 0f)
    {
        ds.Clear(Color.FromArgb(0, 0, 0, 0));
        if (width < 10f || height < 8f) return;

        float pad = MathF.Max(3.5f, height * 0.16f);
        float tapeW = MathF.Max(6f, width - 2f * pad - 4f);
        float tapeH = MathF.Max(6f, MathF.Min(height - 2f * pad, height * 0.62f));
        float cx = width * 0.5f;
        float cy = height * 0.5f;

        Matrix3x2 saved = ds.Transform;
        if (MathF.Abs(tiltDegrees) > 0.01f)
        {
            ds.Transform = Matrix3x2.CreateRotation(tiltDegrees * MathF.PI / 180f, new Vector2(cx, cy)) * saved;
        }

        DrawHorizontalTapeStrip(ds, creator, pattern, baseColor, cx - tapeW * 0.5f, cx + tapeW * 0.5f, cy, tapeH, selected, darkMode);
        ds.Transform = saved;
    }

    public static void DrawHorizontalTapeStrip(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        Color baseColor,
        float x0,
        float x1,
        float cy,
        float tapeHeight,
        bool selectedOutline,
        bool darkMode,
        bool flatShadow = false)
    {
        float halfH = tapeHeight * 0.5f;
        int teethCount = Math.Max(3, (int)MathF.Round(tapeHeight / 6f));
        float toothDepth = MathF.Min(tapeHeight * 0.12f, 4f);

        using var tapeGeo = BuildHorizontalTapeGeometry(creator, x0, x1, cy, halfH, teethCount, toothDepth);

        if (selectedOutline)
        {
            Color accent = PopupThemeHelper.AccentColor(darkMode);
            float outlineR = MathF.Max(1.6f, tapeHeight * 0.10f);
            Matrix3x2 orig = ds.Transform;
            for (int i = 0; i < 16; i++)
            {
                float ang = i * (MathF.PI / 8f);
                ds.Transform = Matrix3x2.CreateTranslation(MathF.Cos(ang) * outlineR, MathF.Sin(ang) * outlineR) * orig;
                ds.FillGeometry(tapeGeo, accent);
            }
            ds.Transform = orig;
        }
        else if (!flatShadow)
        {
            Matrix3x2 orig = ds.Transform;
            ds.Transform = Matrix3x2.CreateTranslation(tapeHeight * 0.04f, tapeHeight * 0.13f) * orig;
            ds.FillGeometry(tapeGeo, darkMode ? Color.FromArgb(140, 0, 0, 0) : Color.FromArgb(80, 0, 0, 0));
            ds.Transform = orig;
        }

        ds.FillGeometry(tapeGeo, baseColor);

        using (ds.CreateLayer(1f, tapeGeo))
        {
            if (pattern.IsMotif())
            {
                DrawTapeMotifsHorizontal(ds, creator, pattern, x0, x1, cy, tapeHeight);
            }
            else if (pattern != TapePattern.Uni)
            {
                DrawTapeGeometricPattern(ds, pattern, x0 - toothDepth - 2f, cy - halfH - 2f, (x1 - x0) + 2f * toothDepth + 4f, tapeHeight + 4f);
            }
        }
    }

    private static CanvasGeometry BuildHorizontalTapeGeometry(
        ICanvasResourceCreator creator,
        float x0,
        float x1,
        float cy,
        float halfH,
        int k,
        float dep)
    {
        using var pb = new CanvasPathBuilder(creator);
        pb.BeginFigure(x0, cy - halfH);
        pb.AddLine(x1, cy - halfH);

        // Right jagged edge (top to bottom)
        for (int j = 0; j <= 2 * k; j++)
        {
            float y = (cy - halfH) + j * (halfH / k);
            float x = x1 + ((j % 2 == 1) ? dep : 0f);
            pb.AddLine(x, y);
        }

        pb.AddLine(x0, cy + halfH);

        // Left jagged edge (bottom to top)
        for (int j = 2 * k; j >= 0; j--)
        {
            float y = (cy - halfH) + j * (halfH / k);
            float x = x0 - ((j % 2 == 1) ? dep : 0f);
            pb.AddLine(x, y);
        }

        pb.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(pb);
    }

    private static void DrawTapeGeometricPattern(
        CanvasDrawingSession ds,
        TapePattern pattern,
        float left,
        float top,
        float width,
        float height)
    {
        Color patCol = Color.FromArgb(107, 255, 255, 255); // rgba(255,255,255,.42)
        const float n = 16f;
        float right = left + width;
        float bottom = top + height;

        if (pattern == TapePattern.Streifen)
        {
            float startX = MathF.Floor((left - height) / n) * n;
            for (float x = startX; x < right + height; x += n)
                ds.DrawLine(x - 4f, bottom + 4f, x + height + 4f, top - 4f, patCol, 3.4f);
        }
        else if (pattern == TapePattern.Punkte)
        {
            float sx = MathF.Floor(left / n) * n;
            float sy = MathF.Floor(top / n) * n;
            for (float y = sy; y < bottom + n; y += n)
            {
                for (float x = sx; x < right + n; x += n)
                {
                    ds.FillCircle(x + 4f, y + 4f, 1.9f, patCol);
                    ds.FillCircle(x + 12f, y + 12f, 1.9f, patCol);
                }
            }
        }
        else if (pattern == TapePattern.Karo)
        {
            float sx = MathF.Floor(left / n) * n;
            float sy = MathF.Floor(top / n) * n;
            for (float y = sy; y < bottom + n; y += n)
                ds.FillRectangle(left, y, width, 2f, patCol);
            for (float x = sx; x < right + n; x += n)
                ds.FillRectangle(x, top, 2f, height, patCol);
        }
    }

    private static void DrawTapeMotifsHorizontal(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        float x0,
        float x1,
        float cy,
        float tapeW)
    {
        float total = x1 - x0;
        if (total <= 0.5f) return;

        (float mw, float aw) = pattern switch
        {
            TapePattern.Kitty => (1.42f, 1.4f),
            TapePattern.Hund => (1.95f, 1.0f),
            _ => (1.16f, 0.9f)
        };

        float h = 0.72f * tapeW;
        float ha = 0.30f * tapeW;
        float lm = h * mw;
        float la = ha * aw;
        float sp = lm * 1.18f + la;

        if (total < sp)
        {
            DrawMotifStamp(ds, creator, pattern, false, x0 + total * 0.5f, cy, h);
        }
        else
        {
            for (float d = sp * 0.5f; d - lm * 0.5f < total; d += sp)
            {
                DrawMotifStamp(ds, creator, pattern, false, x0 + d, cy, h);
                if (d + sp * 0.5f - la * 0.5f < total)
                    DrawMotifStamp(ds, creator, pattern, true, x0 + d + sp * 0.5f, cy, ha);
            }
        }
    }

    private static void DrawMotifStamp(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        TapePattern pattern,
        bool isAccent,
        float cx,
        float cy,
        float scale)
    {
        Matrix3x2 saved = ds.Transform;
        ds.Transform = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(cx, cy) * saved;

        switch (pattern)
        {
            case TapePattern.Kitty:
                if (isAccent) DrawKittyBowAccent(ds, creator);
                else DrawKittyHead(ds, creator);
                break;
            case TapePattern.Hund:
                if (isAccent) DrawHundStarAccent(ds, creator);
                else DrawHundCharacter(ds, creator);
                break;
            case TapePattern.Kuro:
                if (isAccent) DrawKuroSkullAccent(ds, creator);
                else DrawKuroCharacter(ds, creator);
                break;
        }

        ds.Transform = saved;
    }

    private static void DrawKittyHead(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color black = Color.FromArgb(255, 0x11, 0x11, 0x11);
        Color pink = Color.FromArgb(255, 0xE5, 0x19, 0x5E);
        Color white = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        Color yellow = Color.FromArgb(255, 0xF6, 0xC5, 0x00);

        // Head contour (mirrored exact bezier points from app.js TAPE_MOTIFS.kitty)
        float[][] rSegs =
        [
            [0.40f, 0.458f, 0.537f, 0.35f, 0.537f, 0.095f],
            [0.537f, 0.02f, 0.507f, -0.06f, 0.498f, -0.10f],
            [0.515f, -0.22f, 0.50f, -0.42f, 0.405f, -0.428f],
            [0.35f, -0.432f, 0.28f, -0.37f, 0.22f, -0.346f]
        ];

        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(0f, 0.458f);
            for (int i = 0; i < rSegs.Length; i++)
                pb.AddCubicBezier(new(rSegs[i][0], rSegs[i][1]), new(rSegs[i][2], rSegs[i][3]), new(rSegs[i][4], rSegs[i][5]));
            pb.AddCubicBezier(new(0.08f, -0.362f), new(-0.08f, -0.362f), new(-0.22f, -0.346f));
            for (int i = rSegs.Length - 1; i >= 0; i--)
            {
                float[] s = rSegs[i];
                float px = i > 0 ? rSegs[i - 1][4] : 0f;
                float py = i > 0 ? rSegs[i - 1][5] : 0.458f;
                pb.AddCubicBezier(new(-s[2], s[3]), new(-s[0], s[1]), new(-px, py));
            }
            pb.EndFigure(CanvasFigureLoop.Closed);
            using var head = CanvasGeometry.CreatePath(pb);
            ds.FillGeometry(head, white);
            ds.DrawGeometry(head, black, 0.05f, s_roundStyle);
        }

        // Whiskers
        for (int side = -1; side <= 1; side += 2)
        {
            ds.DrawLine(side * 0.45f, 0.115f, side * 0.67f, 0.125f, black, 0.044f, s_roundStyle);
            ds.DrawLine(side * 0.455f, 0.22f, side * 0.612f, 0.25f, black, 0.044f, s_roundStyle);
            ds.DrawLine(side * 0.40f, 0.305f, side * 0.565f, 0.39f, black, 0.044f, s_roundStyle);
        }

        // Eyes & yellow nose
        ds.FillEllipse(-0.276f, 0.162f, 0.046f, 0.063f, black);
        ds.FillEllipse(0.276f, 0.162f, 0.046f, 0.063f, black);
        ds.DrawEllipse(0f, 0.252f, 0.05f, 0.034f, black, 0.044f);
        ds.FillEllipse(0f, 0.252f, 0.05f, 0.034f, yellow);

        // Pink bow at right ear
        using var bowPb = new CanvasPathBuilder(creator);
        AddKittyWing(bowPb, 0.27f, -0.205f, -2.58f, 0.30f, 0.15f, 0.15f, 0.17f);
        AddKittyWing(bowPb, 0.27f, -0.205f, 0.35f, 0.29f, 0.15f, 0.15f, 0.16f);
        using var bowGeo = CanvasGeometry.CreatePath(bowPb);
        ds.DrawGeometry(bowGeo, black, 0.10f, s_roundStyle);
        ds.FillGeometry(bowGeo, pink);
        ds.FillCircle(0.27f, -0.205f, 0.094f, pink);
        ds.DrawCircle(0.27f, -0.205f, 0.094f, black, 0.05f);
    }

    private static void AddKittyWing(CanvasPathBuilder pb, float ox, float oy, float a, float len, float p, float q, float m)
    {
        float c = MathF.Cos(a), s = MathF.Sin(a);
        Vector2 Q(float x, float y) => new(ox + c * x - s * y, oy + s * x + c * y);
        pb.BeginFigure(ox, oy);
        pb.AddCubicBezier(Q(p, -q), Q(len, -m), Q(len, 0f));
        pb.AddCubicBezier(Q(len, m), Q(p, q), new(ox, oy));
        pb.EndFigure(CanvasFigureLoop.Closed);
    }

    private static void DrawKittyBowAccent(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color black = Color.FromArgb(255, 0x11, 0x11, 0x11);
        Color pink = Color.FromArgb(255, 0xE5, 0x19, 0x5E);
        using var pb = new CanvasPathBuilder(creator);
        for (int s = -1; s <= 1; s += 2)
        {
            pb.BeginFigure(0f, 0.06f);
            pb.AddCubicBezier(new(s * 0.26f, -0.48f), new(s * 0.62f, -0.46f), new(s * 0.60f, -0.02f));
            pb.AddCubicBezier(new(s * 0.58f, 0.44f), new(s * 0.26f, 0.48f), new(0f, 0.06f));
            pb.EndFigure(CanvasFigureLoop.Closed);
        }
        using var geo = CanvasGeometry.CreatePath(pb);
        ds.DrawGeometry(geo, black, 0.15f, s_roundStyle);
        ds.FillGeometry(geo, pink);
        ds.FillCircle(0f, 0.05f, 0.155f, pink);
        ds.DrawCircle(0f, 0.05f, 0.155f, black, 0.075f);
    }

    private static void DrawHundCharacter(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color blue = Color.FromArgb(255, 0x3F, 0x8F, 0xDC);
        Color white = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);
        Color cheek = Color.FromArgb(255, 0xF7, 0xAE, 0xC3);
        Color eye = Color.FromArgb(255, 0x2F, 0x7F, 0xD4);

        float[] e = [0.2962f, -0.3528f, 0.45f, -0.372f, 0.697f, -0.071f, 0.856f, 0.051f, 0.988f, 0.152f, 0.836f, 0.351f, 0.704f, 0.249f, 0.585f, 0.158f, 0.509f, 0.091f, 0.4403f, 0.0386f];
        using (var pb = new CanvasPathBuilder(creator))
        {
            pb.BeginFigure(e[0], e[1]);
            for (int i = 2; i < 20; i += 6)
                pb.AddCubicBezier(new(e[i], e[i + 1]), new(e[i + 2], e[i + 3]), new(e[i + 4], e[i + 5]));
            pb.AddCubicBezier(new(0.3878f, 0.1538f), new(0.224f, 0.205f), new(0f, 0.205f));
            pb.AddCubicBezier(new(-0.224f, 0.205f), new(-0.3878f, 0.1538f), new(-e[18], e[19]));
            for (int i = 16; i > 0; i -= 6)
                pb.AddCubicBezier(new(-e[i], e[i + 1]), new(-e[i - 2], e[i - 1]), new(-e[i - 4], e[i - 3]));
            pb.AddCubicBezier(new(-0.1361f, -0.456f), new(0.1361f, -0.456f), new(e[0], e[1]));
            pb.EndFigure(CanvasFigureLoop.Closed);

            pb.BeginFigure(0f, 0.05f);
            pb.AddCubicBezier(new(0.14f, 0.05f), new(0.21f, 0.13f), new(0.24f, 0.25f));
            pb.AddCubicBezier(new(0.275f, 0.39f), new(0.22f, 0.437f), new(0.12f, 0.437f));
            pb.AddCubicBezier(new(0.06f, 0.437f), new(0.025f, 0.43f), new(0f, 0.408f));
            pb.AddCubicBezier(new(-0.025f, 0.43f), new(-0.06f, 0.437f), new(-0.12f, 0.437f));
            pb.AddCubicBezier(new(-0.22f, 0.437f), new(-0.275f, 0.39f), new(-0.24f, 0.25f));
            pb.AddCubicBezier(new(-0.21f, 0.13f), new(-0.14f, 0.05f), new(0f, 0.05f));
            pb.EndFigure(CanvasFigureLoop.Closed);

            using var body = CanvasGeometry.CreatePath(pb);
            ds.DrawGeometry(body, blue, 0.092f, s_roundStyle);
            ds.FillGeometry(body, white);
        }

        // Curly tail & cheeks & eyes & mouth
        ds.DrawCircle(-0.24f, 0.332f, 0.105f, blue, 0.046f);
        ds.FillCircle(-0.24f, 0.332f, 0.105f, white);
        ds.FillEllipse(-0.31f, 0.06f, 0.08f, 0.045f, cheek);
        ds.FillEllipse(0.31f, 0.06f, 0.08f, 0.045f, cheek);
        ds.FillEllipse(-0.225f, -0.03f, 0.046f, 0.067f, eye);
        ds.FillEllipse(0.225f, -0.03f, 0.046f, 0.067f, eye);

        using var mouthPb = new CanvasPathBuilder(creator);
        mouthPb.BeginFigure(-0.07f, 0f);
        mouthPb.AddQuadraticBezier(new(-0.035f, 0.065f), new(0f, 0.015f));
        mouthPb.AddQuadraticBezier(new(0.035f, 0.065f), new(0.07f, 0f));
        mouthPb.EndFigure(CanvasFigureLoop.Open);
        using var mouth = CanvasGeometry.CreatePath(mouthPb);
        ds.DrawGeometry(mouth, blue, 0.037f, s_roundStyle);
    }

    private static void DrawHundStarAccent(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color fill = Color.FromArgb(255, 0xF8, 0xEC, 0x9A);
        Color stroke = Color.FromArgb(255, 0x3F, 0x8F, 0xDC);
        using var pb = new CanvasPathBuilder(creator);
        for (int k = 0; k < 10; k++)
        {
            float a = -MathF.PI * 0.5f + k * (MathF.PI / 5f) - 0.22f;
            float r = (k % 2 == 1) ? 0.215f : 0.43f;
            float x = 0.03f + r * MathF.Cos(a);
            float y = 0.012f + r * MathF.Sin(a);
            if (k == 0) pb.BeginFigure(x, y); else pb.AddLine(x, y);
        }
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var star = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(star, fill);
        ds.DrawGeometry(star, stroke, 0.10f, s_roundStyle);
    }

    private static void DrawKuroCharacter(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color dark = Color.FromArgb(255, 0x1B, 0x18, 0x1E);
        Color hood = Color.FromArgb(255, 0x46, 0x42, 0x4C);
        Color pink = Color.FromArgb(255, 0xF4, 0xA3, 0xC4);
        Color white = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

        // Pointed hood ears + balls at tips
        for (int s = -1; s <= 1; s += 2)
        {
            using var earPb = new CanvasPathBuilder(creator);
            earPb.BeginFigure(s * 0.15f, 0f);
            earPb.AddLine(s * 0.185f, -0.235f);
            earPb.AddLine(s * 0.49f, -0.405f);
            earPb.AddLine(s * 0.43f, 0f);
            earPb.AddLine(s * 0.30f, 0.08f);
            earPb.EndFigure(CanvasFigureLoop.Closed);
            using var ear = CanvasGeometry.CreatePath(earPb);
            ds.DrawGeometry(ear, dark, 0.096f, s_roundStyle);
            ds.FillGeometry(ear, hood);
            ds.FillCircle(s * 0.49f, -0.405f, 0.055f, hood);
            ds.DrawCircle(s * 0.49f, -0.405f, 0.055f, dark, 0.048f);
        }

        // Hood dome
        using (var hoodPb = new CanvasPathBuilder(creator))
        {
            hoodPb.BeginFigure(-0.24f, 0.376f);
            hoodPb.AddCubicBezier(new(-0.47f, 0.43f), new(-0.43f, -0.19f), new(0f, -0.19f));
            hoodPb.AddCubicBezier(new(0.43f, -0.19f), new(0.47f, 0.43f), new(0.24f, 0.376f));
            hoodPb.EndFigure(CanvasFigureLoop.Closed);
            using var hoodGeo = CanvasGeometry.CreatePath(hoodPb);
            ds.DrawGeometry(hoodGeo, dark, 0.096f, s_roundStyle);
            ds.FillGeometry(hoodGeo, hood);
        }

        // White face
        using (var facePb = new CanvasPathBuilder(creator))
        {
            facePb.BeginFigure(0f, 0.168f);
            facePb.AddCubicBezier(new(0.045f, 0.158f), new(0.10f, 0.112f), new(0.15f, 0.112f));
            facePb.AddCubicBezier(new(0.31f, 0.112f), new(0.41f, 0.448f), new(0f, 0.448f));
            facePb.AddCubicBezier(new(-0.41f, 0.448f), new(-0.31f, 0.112f), new(-0.15f, 0.112f));
            facePb.AddCubicBezier(new(-0.10f, 0.112f), new(-0.045f, 0.158f), new(0f, 0.168f));
            facePb.EndFigure(CanvasFigureLoop.Closed);
            using var faceGeo = CanvasGeometry.CreatePath(facePb);
            ds.DrawGeometry(faceGeo, dark, 0.096f, s_roundStyle);
            ds.FillGeometry(faceGeo, white);
        }

        // Eyes & pink nose & hood skull
        ds.FillEllipse(-0.17f, 0.285f, 0.048f, 0.060f, dark);
        ds.FillEllipse(0.17f, 0.285f, 0.048f, 0.060f, dark);
        ds.FillEllipse(0f, 0.334f, 0.036f, 0.025f, dark);
        ds.FillEllipse(0f, 0.334f, 0.025f, 0.015f, pink);

        // Pink skull on hood
        ds.FillEllipse(0f, -0.012f, 0.118f, 0.09f, pink);
        ds.FillRectangle(-0.047f, 0.044f, 0.094f, 0.06f, pink);
        ds.FillEllipse(-0.054f, 0.004f, 0.030f, 0.035f, hood);
        ds.FillEllipse(0.054f, 0.004f, 0.030f, 0.035f, hood);
    }

    private static void DrawKuroSkullAccent(CanvasDrawingSession ds, ICanvasResourceCreator creator)
    {
        Color dark = Color.FromArgb(255, 0x1B, 0x18, 0x1E);
        Color pink = Color.FromArgb(255, 0xF4, 0xA3, 0xC4);
        ds.DrawEllipse(0f, -0.07f, 0.36f, 0.30f, dark, 0.14f);
        ds.DrawRectangle(-0.19f, 0.06f, 0.38f, 0.29f, dark, 0.14f);
        ds.FillEllipse(0f, -0.07f, 0.36f, 0.30f, pink);
        ds.FillRectangle(-0.19f, 0.06f, 0.38f, 0.29f, pink);
        ds.FillEllipse(-0.15f, -0.03f, 0.105f, 0.125f, dark);
        ds.FillEllipse(0.15f, -0.03f, 0.105f, 0.125f, dark);
    }

    // =========================================================================
    // 3. 1€-Filtered Cursive "ℓℓℓℓ" Smoothing & Width Preview (ToolTunePopup)
    // =========================================================================

    public static void DrawToolPreview(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        ToolKind tool,
        float width,
        float height,
        float strokeWidthWorld,
        float viewportZoom,
        float smoothing,
        float opacity,
        Color color,
        TapePattern tapePattern,
        bool straight,
        bool darkMode)
    {
        ds.Clear(PopupThemeHelper.PaperColor(darkMode));
        if (width < 20f || height < 20f) return;

        float w = Math.Clamp(strokeWidthWorld * MathF.Max(viewportZoom, 0.1f), 1f, height * 0.6f);
        float margin = MathF.Max(12f, w * 0.5f + 6f);
        float amp = MathF.Max(3f, (height * 0.5f - margin) * 0.75f);

        if (tool == ToolKind.Tape)
        {
            DrawHorizontalTapeStrip(ds, creator, tapePattern, color, margin, width - margin, height * 0.5f, w, false, darkMode, flatShadow: true);
            return;
        }

        if (tool == ToolKind.Highlighter && straight)
        {
            float effA = AppPalette.HighlighterEffectiveAlpha(darkMode, opacity);
            Color c = Color.FromArgb((byte)Math.Clamp((int)MathF.Round(effA * 255f), 0, 255), color.R, color.G, color.B);
            ds.DrawLine(margin, height * 0.5f, width - margin, height * 0.5f, c, w, s_buttRoundStyle);
            return;
        }

        // Exact 4-loop cursive "ℓℓℓℓ" sample filtered through NoteApp's 1€ filter (app.js lines 3628-3641)
        const int n = 240;
        const int loops = 4;
        float spanX = MathF.Max(10f, width - 2f * margin - 24f);
        float adv = spanX / loops;
        long seed = 7;

        float NextRand()
        {
            seed = (seed * 16807L) % 2147483647L;
            return (float)(seed / 2147483647.0 - 0.5);
        }

        var pts = new List<StrokePoint>(n + 16);
        bool useFilter = smoothing > 0.001f;
        (float fmin, float beta, float dcut, float w2) = ComputeSmoothParams(smoothing);
        float fx = 0f, fy = 0f, gx = 0f, gy = 0f, vx = 0f, vy = 0f, fp = 0.5f;
        float ft = 0f, t = 0f;
        float lastRawX = 0f, lastRawY = 0f, lastRawP = 0.5f, lastRawT = 0f;

        for (int i = 0; i <= n; i++)
        {
            float u = (float)i / n;
            float ph = 2f * MathF.PI * loops * u;
            float x = margin + 12f + u * spanX - adv * 0.32f * MathF.Sin(ph) + 0.45f * NextRand();
            float y = height * 0.5f - amp * 0.95f * MathF.Cos(ph) * (0.75f + 0.25f * MathF.Sin(u * MathF.PI)) + 0.45f * NextRand();
            float p = 0.45f + 0.20f * MathF.Sin(u * MathF.PI) + 0.08f * MathF.Sin(ph);
            t += 4f * (1f + 0.35f * MathF.Abs(MathF.Sin(ph)));

            if (i == 0)
            {
                fx = gx = x;
                fy = gy = y;
                fp = p;
                ft = 0f;
                pts.Add(new StrokePoint(gx, gy, fp));
            }
            else
            {
                fp += (p - fp) * 0.35f;
                if (!useFilter)
                {
                    fx = gx = x;
                    fy = gy = y;
                }
                else
                {
                    float dt = Math.Clamp((t - ft) / 1000f, 0.001f, 0.05f);
                    ft = t;
                    float ad = AlphaOf(dcut, dt);
                    vx += ((x - fx) / dt - vx) * ad;
                    vy += ((y - fy) / dt - vy) * ad;
                    float speed = MathF.Sqrt(vx * vx + vy * vy);
                    float al = AlphaOf(fmin + beta * speed, dt);
                    float a2 = 1f - (1f - al) * w2;
                    fx += (x - fx) * al;
                    fy += (y - fy) * al;
                    gx += (fx - gx) * a2;
                    gy += (fy - gy) * a2;
                }

                StrokePoint prev = pts[^1];
                if (Hypot(gx - prev.X, gy - prev.Y) >= 0.4f)
                    pts.Add(new StrokePoint(gx, gy, fp));
            }

            lastRawX = x; lastRawY = y; lastRawP = p; lastRawT = t;
        }

        // Catch-up to final pen tip (catchUp in app.js)
        if (useFilter)
        {
            for (int k = 0; k < 12; k++)
            {
                float dist = Hypot(lastRawX - gx, lastRawY - gy);
                if (dist < 0.35f) break;
                lastRawT += 8f;
                float dt = 0.008f;
                float ad = AlphaOf(dcut, dt);
                vx += ((lastRawX - fx) / dt - vx) * ad;
                vy += ((lastRawY - fy) / dt - vy) * ad;
                float al = AlphaOf(fmin + beta * MathF.Sqrt(vx * vx + vy * vy), dt);
                float a2 = 1f - (1f - al) * w2;
                fx += (lastRawX - fx) * al;
                fy += (lastRawY - fy) * al;
                gx += (fx - gx) * a2;
                gy += (fy - gy) * a2;
                pts.Add(new StrokePoint(gx, gy, lastRawP));
            }
        }

        float effAlpha = tool == ToolKind.Highlighter
            ? AppPalette.HighlighterEffectiveAlpha(darkMode, opacity)
            : Math.Clamp(opacity, 0.1f, 1f);

        using (ds.CreateLayer(effAlpha))
        {
            if (tool == ToolKind.Highlighter)
            {
                using var pb = new CanvasPathBuilder(creator);
                pb.BeginFigure(pts[0].X, pts[0].Y);
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    float mx = (pts[i].X + pts[i + 1].X) * 0.5f;
                    float my = (pts[i].Y + pts[i + 1].Y) * 0.5f;
                    pb.AddQuadraticBezier(new(pts[i].X, pts[i].Y), new(mx, my));
                }
                pb.AddLine(pts[^1].X, pts[^1].Y);
                pb.EndFigure(CanvasFigureLoop.Open);
                using var geo = CanvasGeometry.CreatePath(pb);
                ds.DrawGeometry(geo, color, w, s_buttRoundStyle);
            }
            else
            {
                // Variable-width pen outline matching solidPath in app.js (fast joint triangles + circles on sharp turns > 20 deg)
                float cos20 = MathF.Cos(20f * MathF.PI / 180f);
                using var pb = new CanvasPathBuilder(creator);
                pb.SetFilledRegionDetermination(CanvasFilledRegionDetermination.Winding);

                bool hasPrev = false;
                float prevUx = 0f, prevUy = 0f;

                static void AddCircle(CanvasPathBuilder builder, float cx, float cy, float radius)
                {
                    builder.BeginFigure(cx + radius, cy);
                    builder.AddArc(new Vector2(cx - radius, cy), radius, radius, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
                    builder.AddArc(new Vector2(cx + radius, cy), radius, radius, 0f, CanvasSweepDirection.Clockwise, CanvasArcSize.Small);
                    builder.EndFigure(CanvasFigureLoop.Closed);
                }

                static void AddJointTri(CanvasPathBuilder builder, float cx, float cy, float ax, float ay, float bx, float by)
                {
                    if ((ax - cx) * (by - cy) - (ay - cy) * (bx - cx) < 0f)
                    {
                        (ax, bx) = (bx, ax);
                        (ay, by) = (by, ay);
                    }
                    builder.BeginFigure(cx, cy);
                    builder.AddLine(ax, ay);
                    builder.AddLine(bx, by);
                    builder.EndFigure(CanvasFigureLoop.Closed);
                }

                for (int i = 1; i < pts.Count; i++)
                {
                    StrokePoint prev = pts[i - 1];
                    StrokePoint cur = pts[i];
                    float dx = cur.X - prev.X, dy = cur.Y - prev.Y;
                    float len = MathF.Sqrt(dx * dx + dy * dy);
                    if (len <= 0.01f) continue;

                    float ux = dx / len, uy = dy / len;
                    float nx = -uy, ny = ux;
                    float r0 = MathF.Max(0.3f, w * 0.5f * (0.45f + prev.Pressure * 1.1f));
                    float r1 = MathF.Max(0.3f, w * 0.5f * (0.45f + cur.Pressure * 1.1f));

                    pb.BeginFigure(prev.X + nx * r0, prev.Y + ny * r0);
                    pb.AddLine(prev.X - nx * r0, prev.Y - ny * r0);
                    pb.AddLine(cur.X - nx * r1, cur.Y - ny * r1);
                    pb.AddLine(cur.X + nx * r1, cur.Y + ny * r1);
                    pb.EndFigure(CanvasFigureLoop.Closed);

                    if (hasPrev)
                    {
                        if (prevUx * ux + prevUy * uy < cos20)
                        {
                            AddCircle(pb, prev.X, prev.Y, r0);
                        }
                        else
                        {
                            float qx = -prevUy, qy = prevUx;
                            AddJointTri(pb, prev.X, prev.Y, prev.X + qx * r0, prev.Y + qy * r0, prev.X + nx * r0, prev.Y + ny * r0);
                            AddJointTri(pb, prev.X, prev.Y, prev.X - qx * r0, prev.Y - qy * r0, prev.X - nx * r0, prev.Y - ny * r0);
                        }
                    }

                    prevUx = ux;
                    prevUy = uy;
                    hasPrev = true;
                }

                if (pts.Count > 0)
                {
                    AddCircle(pb, pts[0].X, pts[0].Y, MathF.Max(0.3f, w * 0.5f * (0.45f + pts[0].Pressure * 1.1f)));
                    if (pts.Count > 1)
                        AddCircle(pb, pts[^1].X, pts[^1].Y, MathF.Max(0.3f, w * 0.5f * (0.45f + pts[^1].Pressure * 1.1f)));
                }

                using var geo = CanvasGeometry.CreatePath(pb);
                ds.FillGeometry(geo, color);
            }
        }
    }

    private static float LogLerp(float a, float b, float t) => a * MathF.Pow(b / a, t);

    private static (float FMin, float Beta, float DCut, float W2) ComputeSmoothParams(float s)
    {
        if (s <= 0.5f)
        {
            float t = s / 0.5f;
            return (LogLerp(120f, 17.3f, t), LogLerp(0.08f, 0.0475f, t), 8f, 0f);
        }
        else
        {
            float t = MathF.Sqrt((s - 0.5f) / 0.5f);
            return (LogLerp(17.3f, 1.5f, t), LogLerp(0.0475f, 0.005f, t), LogLerp(8f, 0.5f, t), t);
        }
    }

    private static float AlphaOf(float fc, float dt)
        => 1f / (1f + 1f / (2f * MathF.PI * fc * dt));

    // =========================================================================
    // 4. Coordinate System Preview (GraphSettingsPopup)
    // =========================================================================

    public static void DrawGraphPreview(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        ShapeKind kind,
        float tickStep,
        string labelX,
        string labelY,
        string labelZ,
        Color strokeColor,
        float strokeWidth,
        float opacity,
        float width,
        float height,
        bool darkMode)
    {
        ds.Clear(PopupThemeHelper.PaperColor(darkMode));
        if (width < 30f || height < 30f) return;

        const float pad = 10f;
        const float z = 0.6f;
        float w = Math.Clamp(strokeWidth, 1.2f, 6f);
        float x0 = 0f, y0 = 0f;
        float x1 = (width - 2f * pad) / z;
        float y1 = (height - 2f * pad) / z;
        float ox = kind == ShapeKind.Axes3 ? x0 + 0.40f * (x1 - x0)
            : kind == ShapeKind.Axes2P ? x0
            : (x0 + x1) * 0.5f;
        float oy = kind == ShapeKind.Axes3 ? y0 + 0.60f * (y1 - y0)
            : kind == ShapeKind.Axes2P ? y1
            : (y0 + y1) * 0.5f;

        float u = MathF.Max(0.25f, tickStep) * PaperConfig.GridSpacing;
        float th = MathF.Max(4f, w * 1.5f);
        float cap = 10f + w * 2.5f;
        float labelH = 13f + MathF.Max(0f, w - 2f) * 2.2f;
        float gx = 7f + w;
        float gy = 8f + w;

        using var fmt = new CanvasTextFormat
        {
            FontFamily = "Segoe UI",
            FontSize = labelH * 1.15f,
            HorizontalAlignment = CanvasHorizontalAlignment.Left,
            VerticalAlignment = CanvasVerticalAlignment.Top,
            WordWrapping = CanvasWordWrapping.NoWrap
        };

        // Pre-measure axis labels so we can auto-fit axes + labels cleanly with zero clipping (matches app.js drawGraphPreview)
        string sxTrim = (labelX ?? string.Empty).Trim();
        string syTrim = (labelY ?? string.Empty).Trim();
        string szTrim = (labelZ ?? string.Empty).Trim();

        (float W, float H) MeasureLabel(string s)
        {
            if (s.Length == 0) return (0f, 0f);
            using var l = new CanvasTextLayout(creator, s, fmt, 600f, 80f);
            return ((float)l.LayoutBounds.Width, (float)l.LayoutBounds.Height);
        }

        var mX = MeasureLabel(sxTrim);
        var mY = MeasureLabel(syTrim);
        var mZ = MeasureLabel(szTrim);

        // Compute world bounding box of axes + labels
        float minX = x0, minY = y0, maxX = x1, maxY = y1;
        if (kind == ShapeKind.Axes3)
        {
            float d = MathF.Max(0f, MathF.Min(ox - x0, y1 - oy));
            minX = MathF.Min(minX, ox - d - gy - mX.W);
            maxY = MathF.Max(maxY, oy + d + mX.H * 0.5f);
            if (mY.W > 0f)
            {
                maxY = MathF.Max(maxY, oy + MathF.Max(th, cap * HeadW) + gx * 0.6f + mY.H);
                if (syTrim.Length > 2)
                    maxX = MathF.Max(maxX, MathF.Max((ox + x1) * 0.5f, ox + th + gx + mY.W * 0.5f) + mY.W * 0.5f);
            }
            if (mZ.W > 0f)
            {
                if (szTrim.Length <= 2)
                    minX = MathF.Min(minX, ox - MathF.Max(th, cap * HeadW) - gy - mZ.W);
                else
                {
                    minX = MathF.Min(minX, ox - th - gy - mZ.H);
                    minY = MathF.Min(minY, MathF.Min((oy + y0) * 0.5f, oy - th - gx - mZ.W * 0.5f) - mZ.W * 0.5f);
                }
            }
        }
        else
        {
            bool pos = kind == ShapeKind.Axes2P;
            if (mX.W > 0f)
            {
                maxY = MathF.Max(maxY, oy + MathF.Max(th, cap * HeadW) + gx * 0.6f + mX.H);
                if (sxTrim.Length > 2)
                {
                    float lo = pos ? ox : ox + th + gx;
                    float cx = MathF.Max((ox + x1) * 0.5f, lo + mX.W * 0.5f);
                    maxX = MathF.Max(maxX, cx + mX.W * 0.5f);
                }
            }
            if (mY.W > 0f)
            {
                if (syTrim.Length <= 2)
                    minX = MathF.Min(minX, ox - MathF.Max(th, cap * HeadW) - gy - mY.W);
                else
                {
                    minX = MathF.Min(minX, ox - th - gy - mY.H);
                    float hi = pos ? oy : oy - th - gx;
                    float cy = MathF.Min((oy + y0) * 0.5f, hi - mY.W * 0.5f);
                    minY = MathF.Min(minY, cy - mY.W * 0.5f);
                }
            }
        }

        float bw = MathF.Max(1f, (maxX - minX) + w);
        float bh = MathF.Max(1f, (maxY - minY) + w);
        float fitScale = MathF.Min(z, MathF.Min((width - 2f * pad) / bw, (height - 2f * pad) / bh));
        float txFit = (width - bw * fitScale) * 0.5f - (minX - w * 0.5f) * fitScale;
        float tyFit = (height - bh * fitScale) * 0.5f - (minY - w * 0.5f) * fitScale;

        Matrix3x2 saved = ds.Transform;
        ds.Transform = Matrix3x2.CreateScale(fitScale) * Matrix3x2.CreateTranslation(txFit, tyFit) * saved;

        using (ds.CreateLayer(Math.Clamp(opacity, 0.1f, 1f)))
        {

            float DrawAxis(float ax0, float ay0, float ax1, float ay1)
            {
                float len = Hypot(ax1 - ax0, ay1 - ay0);
                if (len < 1f) return -1f;
                float headLen = MathF.Min(len * 0.35f, cap);
                float ux = (ax1 - ax0) / len, uy = (ay1 - ay0) / len;
                float notchX = ax1 - ux * headLen * (1f - HeadN);
                float notchY = ay1 - uy * headLen * (1f - HeadN);
                ds.DrawLine(ax0, ay0, notchX, notchY, strokeColor, w, s_roundStyle);
                DrawSpearhead(ds, creator, ax1, ay1, ux, uy, headLen, strokeColor);
                return headLen;
            }

            void DrawLabelX(string? txt, float tx, float headLen, bool corner)
            {
                string s = (txt ?? string.Empty).Trim();
                if (s.Length == 0) return;
                using var layout = new CanvasTextLayout(creator, s, fmt, 400f, 60f);
                float tw = (float)layout.LayoutBounds.Width;
                float halfHead = MathF.Max(th, headLen * HeadW);
                if (s.Length <= 2)
                {
                    ds.DrawTextLayout(layout, new Vector2(tx - tw, oy + halfHead + gx * 0.6f), strokeColor);
                }
                else
                {
                    float lo = corner ? ox : ox + th + gx;
                    float cx = MathF.Max((ox + tx) * 0.5f, lo + tw * 0.5f);
                    ds.DrawTextLayout(layout, new Vector2(cx - tw * 0.5f, oy + th + gx * 0.6f), strokeColor);
                }
            }

            void DrawLabelY(string? txt, float ty, float headLen, bool corner)
            {
                string s = (txt ?? string.Empty).Trim();
                if (s.Length == 0) return;
                using var layout = new CanvasTextLayout(creator, s, fmt, 400f, 60f);
                float tw = (float)layout.LayoutBounds.Width;
                float thText = (float)layout.LayoutBounds.Height;
                float halfHead = MathF.Max(th, headLen * HeadW);
                if (s.Length <= 2)
                {
                    ds.DrawTextLayout(layout, new Vector2(ox - halfHead - gy - tw, ty), strokeColor);
                }
                else
                {
                    float hi = corner ? oy : oy - th - gx;
                    float cy = MathF.Min((oy + ty) * 0.5f, hi - tw * 0.5f);
                    Matrix3x2 beforeRot = ds.Transform;
                    ds.Transform = Matrix3x2.CreateRotation(-MathF.PI * 0.5f)
                                   * Matrix3x2.CreateTranslation(ox - th - gy - thText, cy + tw * 0.5f)
                                   * beforeRot;
                    ds.DrawTextLayout(layout, Vector2.Zero, strokeColor);
                    ds.Transform = beforeRot;
                }
            }

            if (kind == ShapeKind.Axes3)
            {
                float d = MathF.Max(0f, MathF.Min(ox - x0, y1 - oy));
                const float r = 0.70710678f;
                float hz = DrawAxis(ox, oy, ox, y0);
                float hy = DrawAxis(ox, oy, x1, oy);
                float hx = DrawAxis(ox, oy, ox - d, oy + d);

                if (hy >= 0f)
                {
                    int nY = (int)MathF.Floor((x1 - ox - hy - 3f) / u);
                    for (int i = 1; i <= nY; i++)
                        ds.DrawLine(ox + i * u, oy - th, ox + i * u, oy + th, strokeColor, w, s_roundStyle);
                    DrawLabelX(labelY, x1, hy, false);
                }

                if (hz >= 0f)
                {
                    int nZ = (int)MathF.Floor((oy - y0 - hz - 3f) / u);
                    for (int i = 1; i <= nZ; i++)
                        ds.DrawLine(ox - th, oy - i * u, ox + th, oy - i * u, strokeColor, w, s_roundStyle);
                    DrawLabelY(labelZ, y0, hz, false);
                }

                if (hx >= 0f)
                {
                    int nX = (int)MathF.Floor((d * 1.41421356f - hx - 3f) / (u * r));
                    for (int i = 1; i <= nX; i++)
                    {
                        float px = ox - i * u * 0.5f;
                        float py = oy + i * u * 0.5f;
                        ds.DrawLine(px - th * r, py - th * r, px + th * r, py + th * r, strokeColor, w, s_roundStyle);
                    }
                    string sx = (labelX ?? string.Empty).Trim();
                    if (sx.Length > 0)
                    {
                        using var lxLayout = new CanvasTextLayout(creator, sx, fmt, 200f, 60f);
                        ds.DrawTextLayout(lxLayout,
                            new Vector2(ox - d - gy - (float)lxLayout.LayoutBounds.Width, oy + d - (float)lxLayout.LayoutBounds.Height * 0.5f),
                            strokeColor);
                    }
                }
            }
            else
            {
                bool pos = kind == ShapeKind.Axes2P;
                float hx = DrawAxis(pos ? ox : x0, oy, x1, oy);
                float hy = DrawAxis(ox, pos ? oy : y1, ox, y0);

                int nx = (int)MathF.Floor((x1 - ox - hx - 3f) / u);
                int ny = (int)MathF.Floor((oy - y0 - hy - 3f) / u);
                if (!pos)
                {
                    nx = Math.Min(nx, (int)MathF.Floor((ox - x0 - hx - 3f) / u));
                    ny = Math.Min(ny, (int)MathF.Floor((y1 - oy - hy - 3f) / u));
                }

                if (hx >= 0f)
                {
                    for (int i = pos ? 1 : -nx; i <= nx; i++)
                        if (i != 0)
                            ds.DrawLine(ox + i * u, oy - th, ox + i * u, oy + th, strokeColor, w, s_roundStyle);
                    DrawLabelX(labelX, x1, hx, pos);
                }

                if (hy >= 0f)
                {
                    for (int i = pos ? 1 : -ny; i <= ny; i++)
                        if (i != 0)
                            ds.DrawLine(ox - th, oy - i * u, ox + th, oy - i * u, strokeColor, w, s_roundStyle);
                    DrawLabelY(labelY, y0, hy, pos);
                }
            }
        }

        ds.Transform = saved;
    }

    private static void DrawSpearhead(
        CanvasDrawingSession ds,
        ICanvasResourceCreator creator,
        float tx,
        float ty,
        float ux,
        float uy,
        float headLen,
        Color color)
    {
        float nx = -uy, ny = ux;
        float halfW = headLen * HeadW;
        float notch = headLen * HeadN;

        Vector2 PointAt(float t)
        {
            float s = 1f - t;
            float a = (s * s + t * t) * headLen + 2f * s * t * (headLen - 2f * notch);
            float b = (s * s - t * t) * halfW;
            return new Vector2(tx - ux * a + nx * b, ty - uy * a + ny * b);
        }

        using var pb = new CanvasPathBuilder(creator);
        Vector2 p0 = PointAt(0.5f);
        pb.BeginFigure(p0);
        for (int k = 1; k <= HeadSeg; k++) pb.AddLine(PointAt(0.5f - 0.5f * k / HeadSeg));
        pb.AddLine(tx, ty);
        for (int k = 0; k <= HeadSeg; k++) pb.AddLine(PointAt(1f - 0.5f * k / HeadSeg));
        pb.EndFigure(CanvasFigureLoop.Closed);
        using var geo = CanvasGeometry.CreatePath(pb);
        ds.FillGeometry(geo, color);
    }

    private static float Hypot(float dx, float dy) => MathF.Sqrt(dx * dx + dy * dy);
}
