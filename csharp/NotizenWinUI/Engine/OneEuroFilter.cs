using System.Numerics;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Computed 1€ filter parameters for a given normalized smoothing level (<c>[0..1]</c>).
/// Matches <c>smoothParams(s)</c> in <c>app.js</c>.
/// </summary>
public readonly record struct SmoothParameters(
    float MinCutoffHz,
    float Beta,
    float DerivativeCutoffHz,
    float SecondStageWeight);

/// <summary>
/// Adaptive 1€ handwriting smoothing filter matching NoteApp v1.6.4 (<c>app.js</c> lines 2924–2980).
/// Operates in screen DIPs and event timestamps so smoothing feels identical across zoom levels
/// and stylus polling rates. Above 50% smoothing, blends in a cascaded second low-pass stage.
/// </summary>
public sealed class OneEuroStrokeFilter
{
    public const float MinScreenStepDip = 0.8f;
    public const float CatchUpThresholdDip = 0.5f;
    public const int CatchUpMaxSteps = 400;
    public const double CatchUpStepMs = 4.0;
    public const float StraightSnapAngleDeg = 4.0f;
    public const float TapMaxMoveDip = 6.0f;
    public const float TapMaxLengthDip = 12.0f;

    private readonly Func<float, float, Vector2> _screenToWorld;
    private readonly bool _enabled;
    private readonly float _fmin;
    private readonly float _beta;
    private readonly float _dcut;
    private readonly float _w2;

    // First-stage filter state (f)
    private float _fx;
    private float _fy;
    private float _fp;
    private double _ft;
    private float _vx;
    private float _vy;

    // Second-stage filter state (g)
    private float _gx;
    private float _gy;
    private float _gp;

    private Vector2 _lastPushedScreen;
    private bool _hasRawSample;

    public List<StrokePoint> Points { get; }
    public Vector2 StartScreen { get; }
    public Vector2 LastRawScreen { get; private set; }
    public Vector2 FilteredScreen => new(_gx, _gy);
    public float LastPressure { get; private set; }
    public float FilteredPressure => _gp;
    public double LastTimeMs { get; private set; }
    public bool HasRawSample => _hasRawSample;
    public bool IsSmoothingEnabled => _enabled;

    public OneEuroStrokeFilter(
        float smooth,
        float sx,
        float sy,
        float pressure,
        double timeMs,
        Func<float, float, Vector2> screenToWorld)
    {
        _screenToWorld = screenToWorld ?? throw new ArgumentNullException(nameof(screenToWorld));

        if (smooth > 0f)
        {
            SmoothParameters p = ComputeSmoothParameters(smooth);
            _enabled = true;
            _fmin = p.MinCutoffHz;
            _beta = p.Beta;
            _dcut = p.DerivativeCutoffHz;
            _w2 = p.SecondStageWeight;
        }
        else
        {
            _enabled = false;
        }

        _fx = sx;
        _fy = sy;
        _fp = pressure;
        _ft = timeMs;
        _vx = 0f;
        _vy = 0f;

        _gx = sx;
        _gy = sy;
        _gp = pressure;

        StartScreen = new Vector2(sx, sy);
        LastRawScreen = StartScreen;
        LastPressure = pressure;
        LastTimeMs = timeMs;
        _lastPushedScreen = StartScreen;

        Vector2 startWorld = _screenToWorld(sx, sy);
        Points = new List<StrokePoint>(64)
        {
            new StrokePoint(startWorld.X, startWorld.Y, pressure)
        };
    }

    public static SmoothParameters ComputeSmoothParameters(float smooth)
    {
        float clamped = Math.Clamp(smooth, 0f, 1f);
        if (clamped <= 0.5f)
        {
            float t = clamped / 0.5f;
            return new SmoothParameters(
                LogLerp(120f, 17.3f, t),
                LogLerp(0.08f, 0.0475f, t),
                8f,
                0f);
        }

        float t2 = MathF.Sqrt((clamped - 0.5f) / 0.5f);
        return new SmoothParameters(
            LogLerp(17.3f, 1.5f, t2),
            LogLerp(0.0475f, 0.005f, t2),
            LogLerp(8f, 0.5f, t2),
            t2);
    }

    public static float LogLerp(float a, float b, float t)
        => a * MathF.Pow(b / a, t);

    public static float AlphaOf(float fc, float dt)
        => 1f / (1f + 1f / (2f * MathF.PI * fc * dt));

    public bool AddSample(float sx, float sy, float pressure, double timeMs)
    {
        _hasRawSample = true;
        LastRawScreen = new Vector2(sx, sy);
        LastPressure = pressure;
        LastTimeMs = timeMs;

        FilterStep(sx, sy, pressure, timeMs);
        return PushFiltered();
    }

    /// <summary>
    /// Advances the filter at pointer-up so the finished stroke catches up to the lift position
    /// even at high smoothing levels (<c>catchUp</c> in <c>app.js</c>).
    /// </summary>
    public void CatchUp()
    {
        if (!_hasRawSample)
        {
            return;
        }

        float x = LastRawScreen.X;
        float y = LastRawScreen.Y;
        float p = LastPressure;
        double t = LastTimeMs;

        for (int i = 0; i < CatchUpMaxSteps; i++)
        {
            float dx = x - _gx;
            float dy = y - _gy;
            if (MathF.Sqrt(dx * dx + dy * dy) <= CatchUpThresholdDip)
            {
                break;
            }

            t += CatchUpStepMs;
            FilterStep(x, y, p, t);
            PushFiltered();
        }
    }

    /// <summary>
    /// Returns a 2-point straight stroke from the initial press to the latest raw pointer position,
    /// snapping within 4° of horizontal or vertical (<c>straightPts</c> in <c>app.js</c>).
    /// </summary>
    public List<StrokePoint> MakeStraightPoints()
    {
        Vector2 p0 = _screenToWorld(StartScreen.X, StartScreen.Y);
        Vector2 p1 = _hasRawSample ? _screenToWorld(LastRawScreen.X, LastRawScreen.Y) : p0;

        float dx = p1.X - p0.X;
        float dy = p1.Y - p0.Y;
        float ex = p1.X;
        float ey = p1.Y;

        if (dx != 0f || dy != 0f)
        {
            float angDeg = MathF.Abs(MathF.Atan2(dy, dx)) * (180f / MathF.PI);
            if (angDeg < StraightSnapAngleDeg || angDeg > 180f - StraightSnapAngleDeg)
            {
                ey = p0.Y;
            }
            else if (MathF.Abs(angDeg - 90f) < StraightSnapAngleDeg)
            {
                ex = p0.X;
            }
        }

        return new List<StrokePoint>(2)
        {
            new StrokePoint(p0.X, p0.Y, _gp),
            new StrokePoint(ex, ey, _gp)
        };
    }

    /// <summary>
    /// Returns true if the gesture stayed within a small tap radius and short screen path length
    /// (<c>tapTiny</c> in <c>app.js</c>).
    /// </summary>
    public bool IsTapTiny(float zoom)
    {
        float move = Vector2.Distance(LastRawScreen, StartScreen);
        return move < TapMaxMoveDip && ComputePathLength(Points) * zoom < TapMaxLengthDip;
    }

    public static float ComputePathLength(IReadOnlyList<StrokePoint> pts)
    {
        if (pts == null || pts.Count < 2)
        {
            return 0f;
        }

        float total = 0f;
        for (int i = 1; i < pts.Count; i++)
        {
            float dx = pts[i].X - pts[i - 1].X;
            float dy = pts[i].Y - pts[i - 1].Y;
            total += MathF.Sqrt(dx * dx + dy * dy);
        }

        return total;
    }

    /// <summary>
    /// Computes the preview stroke width in DIPs shown inside the Tune menu
    /// (<c>drawSizePreview</c> in <c>app.js</c>).
    /// </summary>
    public static float ComputePreviewStrokeWidth(float worldWidth, float zoom, float previewHeightDip)
        => Math.Clamp(worldWidth * zoom, 1f, MathF.Max(1f, previewHeightDip * 0.6f));

    /// <summary>
    /// Generates the cursive four-loop <c>ℓℓℓℓ</c> sample waveform run through <see cref="OneEuroStrokeFilter"/>
    /// for the Tune menu smoothing/width preview, matching <c>drawSizePreview</c> in <c>app.js</c> lines 3668–3691.
    /// When <paramref name="straightLine"/> is true (Tape or Straight Highlighter), returns a centered horizontal line.
    /// </summary>
    public static List<StrokePoint> GeneratePreviewWaveform(
        float smooth,
        float previewWidthDip,
        float previewHeightDip,
        float previewStrokeWidthDip,
        bool straightLine = false)
    {
        float w = previewWidthDip > 0f ? previewWidthDip : 248f;
        float h = previewHeightDip > 0f ? previewHeightDip : 84f;
        float sw = Math.Clamp(previewStrokeWidthDip, 1f, MathF.Max(1f, h * 0.6f));
        float m = MathF.Max(12f, sw * 0.5f + 6f);

        if (straightLine)
        {
            return new List<StrokePoint>(2)
            {
                new StrokePoint(m, h * 0.5f, 0.5f),
                new StrokePoint(MathF.Max(m + 1f, w - m), h * 0.5f, 0.5f)
            };
        }

        float amp = MathF.Max(3f, (h * 0.5f - m) * 0.75f);
        const int steps = 240;
        const int loops = 4;
        float spanX = w - 2f * m - 24f;
        float adv = spanX / loops;

        // Exact Park-Miller LCG matching app.js: seed = seed * 16807 % 2147483647
        long seed = 7L;
        float NextNoise()
        {
            seed = (seed * 16807L) % 2147483647L;
            return (float)(seed / 2147483647.0 - 0.5);
        }

        static Vector2 Identity(float x, float y) => new(x, y);

        OneEuroStrokeFilter? filter = null;
        double t = 0.0;

        for (int i = 0; i <= steps; i++)
        {
            float u = (float)i / steps;
            float ph = 2f * MathF.PI * loops * u;
            float x = m + 12f + u * spanX - adv * 0.32f * MathF.Sin(ph);
            float y = h * 0.5f - amp * 0.95f * MathF.Cos(ph) * (0.75f + 0.25f * MathF.Sin(u * MathF.PI));
            float p = 0.45f + 0.2f * MathF.Sin(u * MathF.PI) + 0.08f * MathF.Sin(ph);
            float jx = 0.45f * NextNoise();
            float jy = 0.45f * NextNoise();

            t += 4.0 * (1.0 + 0.35 * Math.Abs(Math.Sin(ph)));

            if (filter == null)
            {
                filter = new OneEuroStrokeFilter(smooth, x + jx, y + jy, p, 0.0, Identity);
                filter._hasRawSample = true;
                filter.LastRawScreen = new Vector2(x + jx, y + jy);
                filter.LastPressure = p;
                filter.LastTimeMs = t;
            }
            else
            {
                filter.AddSample(x + jx, y + jy, p, t);
            }
        }

        if (filter == null)
        {
            return new List<StrokePoint>();
        }

        filter.CatchUp();
        return filter.Points;
    }

    private void FilterStep(float sx, float sy, float pressure, double timeMs)
    {
        _fp += (pressure - _fp) * 0.35f;
        _gp = _fp;

        if (!_enabled)
        {
            _fx = _gx = sx;
            _fy = _gy = sy;
            _ft = timeMs;
            return;
        }

        float dt = (float)Math.Clamp((timeMs - _ft) / 1000.0, 0.001, 0.05);
        _ft = timeMs;

        float ad = AlphaOf(_dcut, dt);
        _vx += ((sx - _fx) / dt - _vx) * ad;
        _vy += ((sy - _fy) / dt - _vy) * ad;

        float speed = MathF.Sqrt(_vx * _vx + _vy * _vy);
        float al = AlphaOf(_fmin + _beta * speed, dt);
        float a2 = 1f - (1f - al) * _w2;

        _fx += (sx - _fx) * al;
        _fy += (sy - _fy) * al;
        _gx += (_fx - _gx) * a2;
        _gy += (_fy - _gy) * a2;
    }

    private bool PushFiltered()
    {
        float dx = _gx - _lastPushedScreen.X;
        float dy = _gy - _lastPushedScreen.Y;
        if (MathF.Sqrt(dx * dx + dy * dy) < MinScreenStepDip)
        {
            return false;
        }

        _lastPushedScreen = new Vector2(_gx, _gy);
        Vector2 world = _screenToWorld(_gx, _gy);
        Points.Add(new StrokePoint(world.X, world.Y, _gp));
        return true;
    }
}
