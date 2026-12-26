using System.Diagnostics;
using System.Runtime.InteropServices;
using NotizenWinUI.Models;

namespace NotizenWinUI.Engine;

public readonly record struct PerfSnapshot(
    double ActiveFps,
    bool IsIdle,
    double AvgFrameMs,
    double P95FrameMs,
    double AvgPenLatencyMs,
    double LastPenLatencyMs,
    double WorkingSetMb,
    double ManagedHeapMb,
    int StrokeCount,
    int PointCount,
    int GpuTileCount,
    int PdfBitmapCount,
    string Architecture,
    string RenderModeLabel,
    float DpiScale);

public sealed class PerfMonitor
{
    private const int FrameCapacity = 256;
    private const int StatWindow = 120;
    private const int PenCapacity = 64;
    private const double IdleThresholdMs = 350.0;
    private const double OneSecondMs = 1000.0;
    private const double MinValidHwLatencyMs = 0.1;
    private const double MaxValidHwLatencyMs = 250.0;
    private const double BytesPerMb = 1024.0 * 1024.0;

    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;
    private static readonly string ProcessArch = RuntimeInformation.ProcessArchitecture.ToString();

    private readonly object _sync = new();

    private readonly long[] _frameTimestamps = new long[FrameCapacity];
    private readonly double[] _frameDrawMs = new double[FrameCapacity];
    private readonly double[] _sortScratch = new double[StatWindow];
    private int _frameHead;
    private int _frameCount;
    private long _lastFrameTicks;

    private readonly double[] _penLatenciesMs = new double[PenCapacity];
    private int _penHead;
    private int _penCount;
    private double _lastPenLatencyMs;

    public void RecordFrame(double drawTimeMs)
    {
        long nowTicks = Stopwatch.GetTimestamp();
        if (double.IsNaN(drawTimeMs) || double.IsInfinity(drawTimeMs) || drawTimeMs < 0.0)
            drawTimeMs = 0.0;

        lock (_sync)
        {
            _frameTimestamps[_frameHead] = nowTicks;
            _frameDrawMs[_frameHead] = drawTimeMs;
            _frameHead = (_frameHead + 1) % FrameCapacity;
            if (_frameCount < FrameCapacity)
                _frameCount++;
            _lastFrameTicks = nowTicks;
        }
    }

    public void RecordPenEventToPresent(double processingAndPresentMs, ulong pointerTimestampUs = 0)
    {
        double latencyMs = processingAndPresentMs;
        if (double.IsNaN(latencyMs) || double.IsInfinity(latencyMs) || latencyMs < 0.0)
            latencyMs = 0.0;

        if (pointerTimestampUs > 0)
        {
            double nowUs = Stopwatch.GetTimestamp() * TicksToUs;
            double hwDeltaMs = (nowUs - pointerTimestampUs) / 1000.0;
            if (hwDeltaMs >= MinValidHwLatencyMs && hwDeltaMs <= MaxValidHwLatencyMs)
                latencyMs = hwDeltaMs;
        }

        lock (_sync)
        {
            _penLatenciesMs[_penHead] = latencyMs;
            _penHead = (_penHead + 1) % PenCapacity;
            if (_penCount < PenCapacity)
                _penCount++;
            _lastPenLatencyMs = latencyMs;
        }
    }

    public void ResetMetrics()
    {
        lock (_sync)
        {
            _frameHead = 0;
            _frameCount = 0;
            _lastFrameTicks = 0;
            _penHead = 0;
            _penCount = 0;
            _lastPenLatencyMs = 0.0;
        }
    }

    public PerfSnapshot GetSnapshot(DocumentState doc, int gpuTileCount, int pdfBitmapCount, float dpiScale)
    {
        ArgumentNullException.ThrowIfNull(doc);

        long nowTicks = Stopwatch.GetTimestamp();
        double nowMs = nowTicks * TicksToMs;

        bool isIdle;
        double activeFps = 0.0;
        double avgFrameMs = 0.0;
        double p95FrameMs = 0.0;
        double avgPenLatencyMs = 0.0;
        double lastPenLatencyMs;

        lock (_sync)
        {
            if (_frameCount == 0 || _lastFrameTicks == 0)
            {
                isIdle = true;
            }
            else
            {
                double lastFrameMs = _lastFrameTicks * TicksToMs;
                isIdle = (nowMs - lastFrameMs) > IdleThresholdMs;

                if (!isIdle)
                {
                    int framesInLastSecond = 0;
                    for (int i = 0; i < _frameCount; i++)
                    {
                        double frameMs = _frameTimestamps[i] * TicksToMs;
                        double ageMs = nowMs - frameMs;
                        if (ageMs >= 0.0 && ageMs <= OneSecondMs)
                            framesInLastSecond++;
                    }
                    activeFps = framesInLastSecond;
                }

                int sampleCount = Math.Min(_frameCount, StatWindow);
                double drawSum = 0.0;
                int idx = (_frameHead - 1 + FrameCapacity) % FrameCapacity;
                for (int i = 0; i < sampleCount; i++)
                {
                    double ms = _frameDrawMs[idx];
                    drawSum += ms;
                    _sortScratch[i] = ms;
                    idx = (idx - 1 + FrameCapacity) % FrameCapacity;
                }

                avgFrameMs = drawSum / sampleCount;
                Array.Sort(_sortScratch, 0, sampleCount);
                int p95Index = Math.Clamp((int)Math.Ceiling(sampleCount * 0.95) - 1, 0, sampleCount - 1);
                p95FrameMs = _sortScratch[p95Index];
            }

            if (_penCount > 0)
            {
                double penSum = 0.0;
                for (int i = 0; i < _penCount; i++)
                    penSum += _penLatenciesMs[i];
                avgPenLatencyMs = penSum / _penCount;
            }

            lastPenLatencyMs = _lastPenLatencyMs;
        }

        double workingSetMb = Environment.WorkingSet / BytesPerMb;
        double managedHeapMb = GC.GetTotalMemory(false) / BytesPerMb;
        string renderModeLabel = doc.RenderMode switch
        {
            RenderMode.TileCache => "Tile Cache",
            RenderMode.DirectVector => "Direct Vector",
            _ => doc.RenderMode.ToString()
        };

        int strokeCount = 0;
        for (int i = 0; i < doc.Items.Count; i++)
        {
            if (doc.Items[i] is StrokeItem)
                strokeCount++;
        }

        return new PerfSnapshot(
            ActiveFps: activeFps,
            IsIdle: isIdle,
            AvgFrameMs: avgFrameMs,
            P95FrameMs: p95FrameMs,
            AvgPenLatencyMs: avgPenLatencyMs,
            LastPenLatencyMs: lastPenLatencyMs,
            WorkingSetMb: workingSetMb,
            ManagedHeapMb: managedHeapMb,
            StrokeCount: strokeCount,
            PointCount: doc.TotalPoints,
            GpuTileCount: gpuTileCount,
            PdfBitmapCount: pdfBitmapCount,
            Architecture: ProcessArch,
            RenderModeLabel: renderModeLabel,
            DpiScale: dpiScale);
    }
}
