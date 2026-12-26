using System.Numerics;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

/// <summary>
/// Adaptive 1€ smoothing filter matching NoteApp's handwriting filter in app.js.
/// Operates in screen DIPs and event timestamps so smoothing feels identical across zoom levels
/// and stylus polling rates. Above 50% smoothing, blends in a cascaded second low-pass stage.
/// </summary>
public sealed class OneEuroStrokeFilter
{
    private const float MinScreenStepDip = 0.8f;
    private const float CatchUpThresholdDip = 0.5f;
    private const int CatchUpMaxSteps = 400;
    private const double CatchUpStepMs = 4.0;
    private const float StraightSnapAngleDeg = 4.0f;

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

    public List<StrokePoint> Points { get; }
    public Vector2 StartScreen { get; }
    public Vector2 LastRawScreen { get; private set; }
    public float LastPressure { get; private set; }
    public double LastTimeMs { get; private set; }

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
            _enabled = true;
            if (smooth <= 0.5f)
            {
                float t = smooth / 0.5f;
                _fmin = LogLerp(120f, 17.3f, t);
                _beta = LogLerp(0.08f, 0.0475f, t);
                _dcut = 8f;
                _w2 = 0f;
            }
            else
            {
                float clamped = MathF.Min(smooth, 1f);
                float t = MathF.Sqrt((clamped - 0.5f) / 0.5f);
                _fmin = LogLerp(17.3f, 1.5f, t);
                _beta = LogLerp(0.0475f, 0.005f, t);
                _dcut = LogLerp(8f, 0.5f, t);
                _w2 = t;
            }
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

    public static float LogLerp(float a, float b, float t)
        => a * MathF.Pow(b / a, t);

    public static float AlphaOf(float fc, float dt)
        => 1f / (1f + 1f / (2f * MathF.PI * fc * dt));

    public bool AddSample(float sx, float sy, float pressure, double timeMs)
    {
        LastRawScreen = new Vector2(sx, sy);
        LastPressure = pressure;
        LastTimeMs = timeMs;

        FilterStep(sx, sy, pressure, timeMs);
        return PushFiltered();
    }

    public void CatchUp()
    {
        if (!_enabled)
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

    public List<StrokePoint> MakeStraightPoints()
    {
        Vector2 p0 = _screenToWorld(StartScreen.X, StartScreen.Y);
        Vector2 p1 = _screenToWorld(LastRawScreen.X, LastRawScreen.Y);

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
