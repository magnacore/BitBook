// SPDX-License-Identifier: GPL-3.0-or-later
// V13 spike: process CPU, RSS, GPU busy (amdgpu sysfs) and frame-interval statistics.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace V13Spike;

internal sealed class Metrics
{
    private const string GpuBusyPath = "/sys/class/drm/card0/device/gpu_busy_percent";
    private readonly object _gate = new();
    private readonly List<double> _frameTimesMs = new();
    private readonly List<double> _extraLatencyMs = new();
    private readonly List<int> _gpuBusy = new();
    private readonly List<double> _avSync = new();
    private long _peakRss;
    private TimeSpan _cpuAtWarm;
    private double _wallAtWarm;

    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    private double _endMs = double.MaxValue;
    private TimeSpan _cpuAtEnd;

    /// <summary>Ends the measurement window: later frames and samples are ignored.</summary>
    public void Stop()
    {
        _cpuAtEnd = Process.GetCurrentProcess().TotalProcessorTime;
        _endMs = Clock.Elapsed.TotalMilliseconds;
    }

    private bool InWindow(double now) => now >= WarmupMs && now <= _endMs;
    public double? FirstFrameMs { get; private set; }
    public double WarmupMs { get; init; } = 3000;
    public Dictionary<string, object?> Extra { get; } = new();

    /// <summary>Called whenever a NEW video frame reaches the screen surface.</summary>
    public void FramePresented()
    {
        double now = Clock.Elapsed.TotalMilliseconds;
        lock (_gate)
        {
            FirstFrameMs ??= now;
            if (InWindow(now)) _frameTimesMs.Add(now);
        }
    }

    /// <summary>Delay our pipeline adds between the engine's display time and the UI drawing it.</summary>
    public void ExtraLatency(double ms)
    {
        if (!InWindow(Clock.Elapsed.TotalMilliseconds)) return;
        lock (_gate) _extraLatencyMs.Add(ms);
    }

    private long _skipped;

    /// <summary>Frames the engine advanced past without us presenting them.</summary>
    public void Skipped(long n)
    {
        if (InWindow(Clock.Elapsed.TotalMilliseconds)) System.Threading.Interlocked.Add(ref _skipped, n);
    }

    public void AvSync(double seconds)
    {
        if (!InWindow(Clock.Elapsed.TotalMilliseconds)) return;
        lock (_gate) _avSync.Add(seconds);
    }

    /// <summary>Sampled every 100 ms from a timer.</summary>
    public void Sample()
    {
        Process p = Process.GetCurrentProcess();
        _peakRss = Math.Max(_peakRss, p.WorkingSet64);
        double now = Clock.Elapsed.TotalMilliseconds;
        if (now >= WarmupMs && _wallAtWarm == 0)
        {
            _wallAtWarm = now;
            _cpuAtWarm = p.TotalProcessorTime;
        }
        if (InWindow(now) && File.Exists(GpuBusyPath) && int.TryParse(File.ReadAllText(GpuBusyPath).Trim(), out int busy))
        {
            lock (_gate) _gpuBusy.Add(busy);
        }
    }

    public string Report(string engine, string file)
    {
        Process p = Process.GetCurrentProcess();
        double wall = Math.Min(_endMs, Clock.Elapsed.TotalMilliseconds) - _wallAtWarm;
        TimeSpan cpuEnd = _endMs == double.MaxValue ? p.TotalProcessorTime : _cpuAtEnd;
        double cpuPct = 100.0 * (cpuEnd - _cpuAtWarm).TotalMilliseconds / wall;
        double[] intervals;
        lock (_gate) intervals = _frameTimesMs.Zip(_frameTimesMs.Skip(1), (a, b) => b - a).ToArray();
        Array.Sort(intervals);
        double median = Pct(intervals, 50);
        Dictionary<string, object?> r = new()
        {
            ["engine"] = engine,
            ["file"] = Path.GetFileName(file),
            ["first_frame_ms"] = FirstFrameMs is double f ? Math.Round(f) : null,
            ["measured_s"] = Math.Round(wall / 1000, 1),
            ["frames"] = _frameTimesMs.Count,
            ["fps"] = Math.Round(_frameTimesMs.Count / (wall / 1000), 2),
            ["interval_p50_ms"] = Math.Round(median, 2),
            ["interval_p95_ms"] = Math.Round(Pct(intervals, 95), 2),
            ["interval_p99_ms"] = Math.Round(Pct(intervals, 99), 2),
            ["interval_max_ms"] = intervals.Length > 0 ? Math.Round(intervals[^1], 2) : null,
            ["max_gap_at_ms"] = MaxGapAt(),
            ["skipped_frames"] = _skipped,
            ["hitches_gt_1_5x"] = intervals.Count(i => i > 1.5 * median),
            ["cpu_pct_of_one_core"] = Math.Round(cpuPct, 1),
            ["peak_rss_mib"] = _peakRss / (1024 * 1024),
            ["gpu_busy_avg_pct"] = _gpuBusy.Count > 0 ? Math.Round(_gpuBusy.Average(), 1) : null,
            ["extra_latency_p50_ms"] = _extraLatencyMs.Count > 0 ? Math.Round(Pct(Sorted(_extraLatencyMs), 50), 2) : null,
            ["extra_latency_p95_ms"] = _extraLatencyMs.Count > 0 ? Math.Round(Pct(Sorted(_extraLatencyMs), 95), 2) : null,
            ["avsync_max_abs_ms"] = _avSync.Count > 0 ? Math.Round(_avSync.Max(Math.Abs) * 1000, 2) : null,
        };
        foreach (KeyValuePair<string, object?> kv in Extra) r[kv.Key] = kv.Value;
        return JsonSerializer.Serialize(r, new JsonSerializerOptions { NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals });
    }

    private double? MaxGapAt()
    {
        lock (_gate)
        {
            double best = 0, at = 0;
            for (int i = 1; i < _frameTimesMs.Count; i++)
                if (_frameTimesMs[i] - _frameTimesMs[i - 1] > best) { best = _frameTimesMs[i] - _frameTimesMs[i - 1]; at = _frameTimesMs[i - 1]; }
            return _frameTimesMs.Count > 1 ? Math.Round(at) : null;
        }
    }

    private static double[] Sorted(List<double> list) { double[] a = list.ToArray(); Array.Sort(a); return a; }

    private static double Pct(double[] sorted, double pct) =>
        sorted.Length == 0 ? double.NaN : sorted[Math.Min(sorted.Length - 1, (int)(pct / 100 * sorted.Length))];
}
