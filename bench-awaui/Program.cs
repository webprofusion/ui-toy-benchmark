using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AwAUI;
using AwAUI.Desktop;
using AwAUI.Platform;
using AwAUI.UI;

namespace BenchAwAUI;

internal enum BenchMode
{
    Idle,
    Meters,
    Grid,
    Stress,
}

internal sealed record BenchConfig(BenchMode Mode, double? DurationS, double WarmupS, bool UseLive, bool ForceSoftware)
{
    public bool IsAnimated => Mode is BenchMode.Meters or BenchMode.Stress;

    public string ModeName => Mode switch
    {
        BenchMode.Idle => "idle",
        BenchMode.Meters => "meters",
        BenchMode.Grid => "grid",
        BenchMode.Stress => "stress",
        _ => "meters",
    };

    public static BenchConfig Parse(string[] args)
    {
        var mode = BenchMode.Meters;
        double? durationS = null;
        double warmupS = 1.0;
        bool useLive = false;
        bool forceSoftware = false;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--mode=", StringComparison.Ordinal))
            {
                mode = arg["--mode=".Length..] switch
                {
                    "idle" => BenchMode.Idle,
                    "meters" => BenchMode.Meters,
                    "grid" => BenchMode.Grid,
                    "stress" => BenchMode.Stress,
                    _ => BenchMode.Meters,
                };
            }
            else if (arg.StartsWith("--duration=", StringComparison.Ordinal) &&
                     double.TryParse(arg["--duration=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
            {
                durationS = d;
            }
            else if (arg.StartsWith("--warmup=", StringComparison.Ordinal) &&
                     double.TryParse(arg["--warmup=".Length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var w))
            {
                warmupS = w;
            }
            else if (arg == "--live")
            {
                useLive = true;
            }
            else if (arg == "--software")
            {
                forceSoftware = true;
            }
        }

        return new BenchConfig(mode, durationS, warmupS, useLive, forceSoftware);
    }
}

[StructLayout(LayoutKind.Sequential)]
internal struct TimeVal
{
    public long TvSec;
    public int TvUsec;
    public int _pad;
}

[StructLayout(LayoutKind.Sequential)]
internal struct RusageMac
{
    public TimeVal RuUtime;
    public TimeVal RuStime;
    public long RuMaxrss;
    public long RuIxrss;
    public long RuIdrss;
    public long RuIsrss;
    public long RuMinflt;
    public long RuMajflt;
    public long RuNswap;
    public long RuInblock;
    public long RuOublock;
    public long RuMsgsnd;
    public long RuMsgrcv;
    public long RuNsignals;
    public long RuNvcsw;
    public long RuNivcsw;
}

/// <summary>Win32 PROCESS_MEMORY_COUNTERS.</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct MemCounters
{
    public uint Cb;
    public uint PageFaultCount;
    public nuint PeakWorkingSet;
    public nuint WorkingSet;
    public nuint QuotaPeakPagedPool;
    public nuint QuotaPagedPool;
    public nuint QuotaPeakNonPagedPool;
    public nuint QuotaNonPagedPool;
    public nuint Pagefile;
    public nuint PeakPagefile;
}

internal readonly record struct RusageSnap(double UserS, double SysS, ulong MaxRssBytes);

internal static partial class NativeRusage
{
    [LibraryImport("libSystem.B.dylib", EntryPoint = "getrusage")]
    private static partial int GetRusageNative(int who, out RusageMac usage);

    [LibraryImport("kernel32.dll", EntryPoint = "GetProcessTimes")]
    private static partial int GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static partial int GetProcessMemoryInfo(nint process, out MemCounters counters, uint cb);

    public static RusageSnap Read()
    {
        if (OperatingSystem.IsWindows())
        {
            const nint self = -1; // GetCurrentProcess()
            _ = GetProcessTimes(self, out _, out _, out long kernel, out long user);
            _ = GetProcessMemoryInfo(self, out var mem, (uint)Marshal.SizeOf<MemCounters>());
            return new RusageSnap(user * 1e-7, kernel * 1e-7, mem.PeakWorkingSet);
        }
        if (GetRusageNative(0 /* RUSAGE_SELF */, out var ru) == 0)
        {
            double u = ru.RuUtime.TvSec + ru.RuUtime.TvUsec * 1e-6;
            double s = ru.RuStime.TvSec + ru.RuStime.TvUsec * 1e-6;
            return new RusageSnap(u, s, (ulong)Math.Max(0L, ru.RuMaxrss));
        }
        return default;
    }
}

internal sealed class BenchMetrics
{
    private readonly object _lock = new();
    private readonly long _tMainTicks;
    private readonly double _warmupS;
    private readonly double? _durationS;
    private readonly string _modeName;
    private readonly string _frameworkName;
    private string _backendName = "unknown";

    private double? _firstBuildMs;
    private double? _firstFrameMs;
    private long? _measureStartTicks;
    private RusageSnap _startRusage;
    private long? _lastFrameTicks;
    private readonly List<double> _frameDtsMs = new(2048);
    private readonly List<double> _buildUs = new(2048);
    private bool _reported;

    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly double TicksToS = 1.0 / Stopwatch.Frequency;

    public BenchMetrics(long tMainTicks, BenchConfig cfg, string frameworkTag)
    {
        _tMainTicks = tMainTicks;
        _warmupS = cfg.WarmupS;
        _durationS = cfg.DurationS;
        _modeName = cfg.ModeName;
        _frameworkName = cfg.UseLive ? $"{frameworkTag}-live" : frameworkTag;
    }

    public void SetBackendName(string name)
    {
        lock (_lock) _backendName = name;
    }

    public void RecordBuild(double elapsedUs)
    {
        lock (_lock)
        {
            _firstBuildMs ??= (Stopwatch.GetTimestamp() - _tMainTicks) * TicksToMs;
            if (_measureStartTicks.HasValue)
            {
                _buildUs.Add(elapsedUs);
            }
        }
    }

    public void StartIdleMeasure()
    {
        lock (_lock)
        {
            if (!_measureStartTicks.HasValue)
            {
                _measureStartTicks = Stopwatch.GetTimestamp();
                _startRusage = NativeRusage.Read();
            }
        }
    }

    public bool RecordFrame()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (!_firstFrameMs.HasValue)
            {
                _firstFrameMs = (now - _tMainTicks) * TicksToMs;
                Console.WriteLine(FormattableString.Invariant(
                    $"READY backend={_backendName} first_build_ms={_firstBuildMs ?? 0.0:F3} first_frame_ms={_firstFrameMs.Value:F3}"));
            }

            double sinceStart = (now - _tMainTicks) * TicksToS;
            if (sinceStart >= _warmupS)
            {
                if (!_measureStartTicks.HasValue)
                {
                    _measureStartTicks = now;
                    _startRusage = NativeRusage.Read();
                    _lastFrameTicks = now;
                    return false;
                }
                if (_lastFrameTicks.HasValue)
                {
                    _frameDtsMs.Add((now - _lastFrameTicks.Value) * TicksToMs);
                }
                _lastFrameTicks = now;

                if (_durationS.HasValue && !_reported)
                {
                    double elapsedS = (now - _measureStartTicks.Value) * TicksToS;
                    if (elapsedS >= _durationS.Value)
                    {
                        EmitReportLocked(now);
                        return true;
                    }
                }
            }
            return false;
        }
    }

    public void EmitReport()
    {
        lock (_lock) EmitReportLocked(Stopwatch.GetTimestamp());
    }

    private void EmitReportLocked(long now)
    {
        if (_reported) return;
        _reported = true;
        long ms = _measureStartTicks ?? _tMainTicks;
        double elapsedS = Math.Max(1e-6, (now - ms) * TicksToS);
        var ruEnd = NativeRusage.Read();
        double cpuUserS = Math.Max(0.0, ruEnd.UserS - _startRusage.UserS);
        double cpuSysS = Math.Max(0.0, ruEnd.SysS - _startRusage.SysS);
        double cpuPct = 100.0 * (cpuUserS + cpuSysS) / elapsedS;
        double maxRssMb = ruEnd.MaxRssBytes / (1024.0 * 1024.0);

        int frames = _frameDtsMs.Count;
        double fps = frames / elapsedS;
        var (ftAvg, ftP50, ftP95, ftP99) = ComputeStats(_frameDtsMs);
        var (bAvg, bP50, bP95, _) = ComputeStats(_buildUs);

        Console.WriteLine(FormattableString.Invariant(
            $"BENCH_RESULT={{\"framework\":\"{_frameworkName}\",\"backend\":\"{_backendName}\",\"mode\":\"{_modeName}\",\"first_build_ms\":{_firstBuildMs ?? 0.0:F3},\"first_frame_ms\":{_firstFrameMs ?? 0.0:F3},\"frames\":{frames},\"elapsed_s\":{elapsedS:F3},\"fps\":{fps:F2},\"frame_ms_avg\":{ftAvg:F3},\"frame_ms_p50\":{ftP50:F3},\"frame_ms_p95\":{ftP95:F3},\"frame_ms_p99\":{ftP99:F3},\"build_us_avg\":{bAvg:F2},\"build_us_p50\":{bP50:F2},\"build_us_p95\":{bP95:F2},\"cpu_user_s\":{cpuUserS:F4},\"cpu_sys_s\":{cpuSysS:F4},\"cpu_pct\":{cpuPct:F2},\"max_rss_mb\":{maxRssMb:F2}}}"));
    }

    private static (double Avg, double P50, double P95, double P99) ComputeStats(List<double> vals)
    {
        if (vals.Count == 0) return (0, 0, 0, 0);
        double sum = 0;
        for (int i = 0; i < vals.Count; i++) sum += vals[i];
        double avg = sum / vals.Count;
        var s = new double[vals.Count];
        vals.CopyTo(s);
        Array.Sort(s);
        double Pct(double p) => s[Math.Min(s.Length - 1, (int)Math.Round((s.Length - 1) * p))];
        return (avg, Pct(0.50), Pct(0.95), Pct(0.99));
    }
}

internal sealed class CardItem
{
    public required string Name { get; init; }
    public required string Tag { get; init; }
    public float Value { get; set; }
    public bool Active { get; set; }
}

internal sealed class BenchComponent : Component
{
    private static readonly string[] Tags = ["DSP", "EQ", "DYN", "MOD"];

    public Action? Built;

    private static readonly (string Title, string Val, string Sub, string Badge)[] Kpis =
    [
        ("Sample Rate", "48.0 kHz", "CoreAudio / Metal", "OK"),
        ("Buffer Size", "128 smp", "2.67 ms roundtrip", "LOW"),
        ("DSP Load", "14.2%", "6 active nodes", "OK"),
        ("Active Preset", "Studio Clean", "Bank A • Slot 04", "SAVED"),
        ("Input Gain", "-0.5 dB", "Auto-level armed", "IN"),
        ("Noise Gate", "-58.0 dB", "Threshold locked", "OPEN"),
        ("Cab IR A", "4x12 V30", "48kHz 24-bit WAV", "IR"),
        ("Cab IR B", "2x12 Green", "Phase aligned", "IR"),
        ("Output Peak", "-4.2 dBFS", "Limiter idle", "SAFE"),
        ("MIDI Clock", "120.0 BPM", "Internal sync", "SYNC"),
        ("Counter Val", "Interactive", "Use +/- in header", "UI"),
        ("Selected Card", "Grid Index", "Click any card", "SEL"),
    ];

    private readonly BenchConfig _cfg;
    private readonly BenchMetrics _metrics;
    private readonly long _t0Ticks;
    private readonly State<BenchMode> _mode;
    private readonly State<int> _counter = new(0);
    private readonly State<int> _selectedCard = new(0);
    private readonly State<long> _frameIdx = new(0);

    private readonly float[] _meters = new float[32];
    private readonly float[] _peaks = new float[32];
    private readonly CardItem[] _cards = new CardItem[200];

    // Zero-rebuild fast-path bindings for --live mode on Meters
    private readonly Ref<Element>[] _meterFillRefs = new Ref<Element>[32];
    private readonly State<double>[] _liveMeterDb = new State<double>[32];
    private readonly State<long> _liveFrameIdx = new(0);
    private readonly string[] _chLabels = new string[32];
    private readonly string[] _meterBarClasses = new string[32];

    public BenchComponent(BenchConfig cfg, BenchMetrics metrics, long t0Ticks)
    {
        _cfg = cfg;
        _metrics = metrics;
        _t0Ticks = t0Ticks;
        _mode = new State<BenchMode>(cfg.Mode);

        for (int i = 0; i < 32; i++)
        {
            _meters[i] = 0.35f;
            _peaks[i] = 0.35f;
            _meterFillRefs[i] = new Ref<Element>();
            _liveMeterDb[i] = new State<double>(-9.1);
            _chLabels[i] = (i + 1).ToString("D2", CultureInfo.InvariantCulture);
            _meterBarClasses[i] = "mfill m-green";
        }

        for (int i = 0; i < 200; i++)
        {
            float v = Math.Clamp(MathF.Sin(i * 0.37f) * 0.5f + 0.5f, 0.05f, 0.98f);
            _cards[i] = new CardItem
            {
                Name = $"Strip #{i + 1:D3}",
                Tag = Tags[i % 4],
                Value = v,
                Active = i % 3 != 0,
            };
        }
    }

    public bool IsAnimated => _mode.Peek() is BenchMode.Meters or BenchMode.Stress;

    public void StepFrame()
    {
        float t = (float)((Stopwatch.GetTimestamp() - _t0Ticks) / (double)Stopwatch.Frequency);
        var mode = _mode.Peek();

        if (mode == BenchMode.Meters)
        {
            if (_cfg.UseLive)
            {
                long nextFrame = _liveFrameIdx.Peek() + 1;
                Reactive.Batch(() =>
                {
                    for (int i = 0; i < 32; i++)
                    {
                        float v = Math.Clamp(
                            0.5f + 0.45f * MathF.Sin(t * 2.3f + i * 0.41f) * MathF.Abs(MathF.Cos(t * 0.7f + i * 0.19f)),
                            0.02f, 0.99f);
                        _meters[i] = v;
                        _peaks[i] = MathF.Max(_peaks[i] - 0.004f, v);
                        if (_meterFillRefs[i].Current is { IsAttached: true } el)
                        {
                            var vp = VisualProps.Identity;
                            vp.OriginX = 0.5f;
                            vp.OriginY = 1.0f;
                            vp.ScaleY = v;
                            el.SetVisualOverride(in vp);
                        }
                        double db = 20.0 * Math.Log10(Math.Max(v, 0.001f));
                        _liveMeterDb[i].Value = db;
                    }
                    _liveFrameIdx.Value = nextFrame;
                });
                return;
            }

            for (int i = 0; i < 32; i++)
            {
                float v = Math.Clamp(
                    0.5f + 0.45f * MathF.Sin(t * 2.3f + i * 0.41f) * MathF.Abs(MathF.Cos(t * 0.7f + i * 0.19f)),
                    0.02f, 0.99f);
                _meters[i] = v;
                _peaks[i] = MathF.Max(_peaks[i] - 0.004f, v);
            }
            _frameIdx.Value = _frameIdx.Peek() + 1;
        }
        else if (mode == BenchMode.Stress)
        {
            for (int i = 0; i < 200; i++)
            {
                float v = Math.Clamp(0.5f + 0.48f * MathF.Sin(t * 2.1f + i * 0.23f), 0.02f, 0.99f);
                _cards[i].Value = v;
                _cards[i].Active = v > 0.35f;
            }
            _frameIdx.Value = _frameIdx.Peek() + 1;
        }
    }

    protected override string? GlobalStyleSheet => """
        * { box-sizing: border-box; }
        .root {
            width: 100%; height: 100%;
            display: flex; flex-direction: column;
            padding: 16px; gap: 12px;
            background-color: #111318;
            color: #f8fafc;
            font-family: -apple-system, BlinkMacSystemFont, "SF Pro Text", "Inter", sans-serif;
        }
        .header {
            width: 100%; height: 48px; flex-shrink: 0;
            display: flex; flex-direction: row; align-items: center;
            padding: 0 14px; gap: 10px;
            background-color: #1a1e26;
            border: 1px solid #2a3140; border-radius: 8px;
        }
        .title { font-size: 14px; font-weight: 700; color: #f8fafc; }
        .spacer-12 { width: 12px; height: 1px; }
        .spacer-8 { width: 8px; height: 1px; }
        .grow { flex: 1; }
        .counter-txt { font-size: 12px; font-weight: 600; color: #e2e8f0; font-variant-numeric: tabular-nums; }
        .status-txt { font-size: 12px; font-weight: 500; color: #94a3b8; font-variant-numeric: tabular-nums; min-width: 82px; text-align: right; contain: layout size; }
        .pill-btn {
            height: 28px; padding: 0 10px; border-radius: 6px;
            background-color: #242a36; border: 1px solid #333c4d;
            color: #f1f5f9; font-size: 12px; font-weight: 600;
            display: flex; align-items: center; justify-content: center;
        }
        .pill-btn-active {
            background-color: #3b82f6; border-color: #60a5fa;
        }

        .idle-grid { width: 100%; flex: 1; min-height: 0; display: flex; flex-direction: column; gap: 12px; }
        .idle-row { width: 100%; flex: 1; min-height: 0; display: flex; flex-direction: row; gap: 12px; }
        .kpi-card {
            flex: 1; height: 100%;
            display: flex; flex-direction: column;
            padding: 14px; gap: 8px;
            background-color: #1a1e26; border: 1px solid #2a3140; border-radius: 8px;
        }
        .kpi-top { width: 100%; display: flex; flex-direction: row; align-items: center; }
        .kpi-title { font-size: 12px; font-weight: 500; color: #94a3b8; }
        .kpi-badge {
            padding: 2px 6px; border-radius: 4px;
            background-color: #1e293b; color: #60a5fa;
            font-size: 10px; font-weight: 700;
        }
        .kpi-val { font-size: 22px; font-weight: 700; color: #f8fafc; font-variant-numeric: tabular-nums; }
        .kpi-sub { font-size: 11px; color: #64748b; }

        .meters-body { width: 100%; flex: 1; min-height: 0; display: flex; flex-direction: column; gap: 12px; }
        .summary-row { width: 100%; height: 74px; flex-shrink: 0; display: flex; flex-direction: row; gap: 12px; }
        .summary-tile {
            flex: 1; height: 100%;
            display: flex; flex-direction: column;
            padding: 12px; gap: 4px;
            background-color: #1a1e26; border: 1px solid #2a3140; border-radius: 8px;
        }
        .sum-title { font-size: 11px; font-weight: 500; color: #94a3b8; }
        .sum-val { font-size: 18px; font-weight: 700; color: #f8fafc; font-variant-numeric: tabular-nums; }

        .meter-strips {
            width: 100%; flex: 1; min-height: 0;
            display: flex; flex-direction: row; justify-content: space-between; align-items: center;
            padding: 16px; gap: 6px;
            background-color: #1a1e26; border: 1px solid #2a3140; border-radius: 8px;
        }
        .mcol { width: 24px; display: flex; flex-direction: column; align-items: center; gap: 6px; }
        .mdb { font-size: 9px; font-weight: 500; color: #94a3b8; font-variant-numeric: tabular-nums; height: 13px; width: 24px; text-align: center; contain: layout size; }
        .mch { font-size: 10px; font-weight: 600; color: #64748b; font-variant-numeric: tabular-nums; }
        .mtrack {
            position: relative; width: 20px; height: 340px;
            background-color: #0d1015; border: 1px solid #1f2633; border-radius: 4px;
            overflow: hidden;
        }
        .mfill { position: absolute; left: 0; width: 18px; border-radius: 3px; }
        .mfill-live { position: absolute; left: 0; top: 0; width: 18px; height: 338px; border-radius: 3px; background-color: #22c55e; will-change: transform; }
        .m-green { background-color: #22c55e; }
        .m-amber { background-color: #f59e0b; }
        .m-red { background-color: #ef4444; }
        .mpk { position: absolute; left: 0; width: 18px; height: 3px; background-color: #f8fafc; }

        .card-scroll { width: 100%; flex: 1; min-height: 0; overflow-y: auto; }
        .card-rows { width: 100%; display: flex; flex-direction: column; gap: 8px; }
        .card-row { width: 100%; display: flex; flex-direction: row; gap: 8px; }
        .card {
            flex: 1; height: 76px;
            display: flex; flex-direction: column;
            padding: 10px; gap: 6px;
            background-color: #1a1e26; border: 1px solid #2a3140; border-radius: 6px;
        }
        .card-sel { background-color: #1e293b; border-color: #3b82f6; }
        .card-top { width: 100%; display: flex; flex-direction: row; align-items: center; gap: 6px; }
        .dot { width: 8px; height: 8px; border-radius: 4px; flex-shrink: 0; }
        .dot-on { background-color: #22c55e; }
        .dot-off { background-color: #475569; }
        .card-name { font-size: 12px; font-weight: 600; color: #f1f5f9; }
        .card-tag {
            padding: 1px 5px; border-radius: 3px;
            background-color: #242a36; color: #93c5fd;
            font-size: 9px; font-weight: 700;
        }
        .bar-track { width: 100%; height: 6px; border-radius: 3px; background-color: #0d1015; overflow: hidden; }
        .bar-fill { height: 6px; border-radius: 3px; }
        .card-val { font-size: 10px; font-weight: 500; color: #94a3b8; font-variant-numeric: tabular-nums; }
        """;

    private static string MeterColorClass(float v) =>
        v >= 0.90f ? "m-red" : v >= 0.70f ? "m-amber" : "m-green";

    private Button PillBtn(string key, string label, bool active, Action onClick) =>
        new(label)
        {
            Key = key,
            Class = active ? "pill-btn pill-btn-active" : "pill-btn",
            OnClick = _ => onClick(),
        };

    private Div BuildHeader(BenchMode mode, int counter, long frameIdx)
    {
        Text statusEl;
        if (_cfg.UseLive && mode == BenchMode.Meters)
        {
            statusEl = Text.BindFormatted(() => _liveFrameIdx.Value, "'Frame #'0", CultureInfo.InvariantCulture);
            statusEl.Key = "status-txt";
            statusEl.Class = "status-txt";
        }
        else
        {
            statusEl = new Text($"Frame #{frameIdx}") { Key = "status-txt", Class = "status-txt" };
        }

        return new Div
        {
            Key = "header",
            Class = "header",
            Children =
            [
                new Text(_cfg.UseLive ? "BenchApp — AwAUI (Live)" : "BenchApp — AwAUI") { Class = "title" },
                new Div { Class = "spacer-12" },
                PillBtn("btn-dec", "-", false, () => _counter.Value = _counter.Peek() - 1),
                new Text($"Count: {counter}") { Key = "counter-txt", Class = "counter-txt" },
                PillBtn("btn-inc", "+", false, () => _counter.Value = _counter.Peek() + 1),
                PillBtn("btn-rst", "Reset", false, () => _counter.Value = 0),
                new Div { Class = "grow" },
                PillBtn("m-idle", "Idle", mode == BenchMode.Idle, () => _mode.Value = BenchMode.Idle),
                PillBtn("m-meters", "Meters (32)", mode == BenchMode.Meters, () => _mode.Value = BenchMode.Meters),
                PillBtn("m-grid", "Grid (200)", mode == BenchMode.Grid, () => _mode.Value = BenchMode.Grid),
                PillBtn("m-stress", "Stress (200)", mode == BenchMode.Stress, () => _mode.Value = BenchMode.Stress),
                new Div { Class = "spacer-8" },
                statusEl,
            ],
        };
    }

    private Div BuildIdle(int counter, int selectedCard)
    {
        var grid = new Div { Key = "idle-grid", Class = "idle-grid" };
        for (int r = 0; r < 3; r++)
        {
            var row = new Div { Key = $"idle-r-{r}", Class = "idle-row" };
            for (int c = 0; c < 4; c++)
            {
                int idx = r * 4 + c;
                var (title, val, sub, badge) = Kpis[idx];
                string dynVal = idx == 10
                    ? counter.ToString(CultureInfo.InvariantCulture)
                    : idx == 11
                        ? $"#{selectedCard + 1:D3}"
                        : val;

                row.Children.Add(new Div
                {
                    Key = $"kpi-{idx}",
                    Class = "kpi-card",
                    Children =
                    [
                        new Div
                        {
                            Class = "kpi-top",
                            Children =
                            [
                                new Text(title) { Class = "kpi-title" },
                                new Div { Class = "grow" },
                                new Text(badge) { Class = "kpi-badge" },
                            ],
                        },
                        new Text(dynVal) { Class = "kpi-val" },
                        new Text(sub) { Class = "kpi-sub" },
                    ],
                });
            }
            grid.Children.Add(row);
        }
        return grid;
    }

    private static Div SummaryTile(string key, string title, string val) =>
        new()
        {
            Key = key,
            Class = "summary-tile",
            Children =
            [
                new Text(title) { Class = "sum-title" },
                new Text(val) { Class = "sum-val" },
            ],
        };

    private Div BuildMeters(int counter)
    {
        float sum = 0, peak = 0;
        for (int i = 0; i < 32; i++)
        {
            sum += _meters[i];
            if (_meters[i] > peak) peak = _meters[i];
        }
        float avg = sum / 32f;

        var summary = new Div
        {
            Key = "meter-summary",
            Class = "summary-row",
            Children =
            [
                SummaryTile("m-avg", "Average Level", FormattableString.Invariant($"{avg * 100f:F1}%")),
                SummaryTile("m-pk", "Peak Level", FormattableString.Invariant($"{peak * 100f:F1}%")),
                SummaryTile("m-ch", "Channels", "32 Active"),
                SummaryTile("m-cnt", "Counter", counter.ToString(CultureInfo.InvariantCulture)),
            ],
        };

        const float trackH = 338f;
        var strips = new Div { Key = "meter-strips", Class = "meter-strips" };

        for (int i = 0; i < 32; i++)
        {
            int idx = i;
            float lvl = _meters[i];
            float pk = _peaks[i];
            float barH = MathF.Max(2f, lvl * trackH);
            float peakY = Math.Clamp((1f - pk) * (trackH - 4f), 0f, trackH - 4f);
            double db = 20.0 * Math.Log10(Math.Max(lvl, 0.001f));

            Text dbEl;
            if (_cfg.UseLive)
            {
                dbEl = Text.BindFormatted(() => _liveMeterDb[idx].Value, "+0;-0;0", CultureInfo.InvariantCulture);
                dbEl.Key = $"mdb-{i}";
                dbEl.Class = "mdb";
            }
            else
            {
                dbEl = new Text(db.ToString("+0;-0;0", CultureInfo.InvariantCulture)) { Key = $"mdb-{i}", Class = "mdb" };
            }

            Div track;
            if (_cfg.UseLive)
            {
                track = new Div
                {
                    Key = $"mtrack-{i}",
                    Class = "mtrack",
                    Children =
                    [
                        new Div
                        {
                            Key = $"mfill-{i}",
                            Ref = _meterFillRefs[i],
                            Class = "mfill-live",
                        },
                    ],
                };
            }
            else
            {
                track = new Div
                {
                    Key = $"mtrack-{i}",
                    Class = "mtrack",
                    Children =
                    [
                        new Div
                        {
                            Key = $"mfill-{i}",
                            Class = $"mfill {MeterColorClass(lvl)}",
                            Style = FormattableString.Invariant($"top: {trackH - barH:F1}px; height: {barH:F1}px;"),
                        },
                        new Div
                        {
                            Key = $"mpk-{i}",
                            Class = "mpk",
                            Style = FormattableString.Invariant($"top: {peakY:F1}px;"),
                        },
                    ],
                };
            }

            strips.Children.Add(new Div
            {
                Key = $"mcol-{i}",
                Class = "mcol",
                Children =
                [
                    dbEl,
                    track,
                    new Text(_chLabels[i]) { Class = "mch" },
                ],
            });
        }

        return new Div
        {
            Key = "meters-body",
            Class = "meters-body",
            Children = [summary, strips],
        };
    }

    private Div BuildCards(int selectedCard)
    {
        var rows = new Div { Key = "card-rows", Class = "card-rows" };
        for (int r = 0; r < 50; r++)
        {
            var line = new Div { Key = $"crow-{r}", Class = "card-row" };
            for (int c = 0; c < 4; c++)
            {
                int idx = r * 4 + c;
                var item = _cards[idx];
                bool selected = selectedCard == idx;
                float barW = MathF.Max(4f, item.Value * 195f);
                double db = 20.0 * Math.Log10(Math.Max(item.Value, 0.001f));

                line.Children.Add(new Div
                {
                    Key = $"card-{idx}",
                    Class = selected ? "card card-sel" : "card",
                    OnClick = _ => _selectedCard.Value = idx,
                    Children =
                    [
                        new Div
                        {
                            Class = "card-top",
                            Children =
                            [
                                new Div { Class = item.Active ? "dot dot-on" : "dot dot-off" },
                                new Text(item.Name) { Class = "card-name" },
                                new Div { Class = "grow" },
                                new Text(item.Tag) { Class = "card-tag" },
                            ],
                        },
                        new Div
                        {
                            Class = "bar-track",
                            Children =
                            [
                                new Div
                                {
                                    Class = $"bar-fill {MeterColorClass(item.Value)}",
                                    Style = FormattableString.Invariant($"width: {barW:F1}px;"),
                                },
                            ],
                        },
                        new Text(FormattableString.Invariant($"{item.Value * 100f,5:F1}%   {db,+5:F1} dB"))
                        {
                            Class = "card-val",
                        },
                    ],
                });
            }
            rows.Children.Add(line);
        }

        return new Div
        {
            Key = "card-scroll",
            Class = "card-scroll",
            Children = [rows],
        };
    }

    protected override Node Build()
    {
        long tStart = Stopwatch.GetTimestamp();
        var mode = _mode.Value;
        int counter = _counter.Value;
        int selected = _selectedCard.Value;
        long frameIdx = _frameIdx.Value;

        Div body = mode switch
        {
            BenchMode.Idle => BuildIdle(counter, selected),
            BenchMode.Meters => BuildMeters(counter),
            BenchMode.Grid or BenchMode.Stress => BuildCards(selected),
            _ => BuildMeters(counter),
        };

        var root = new Div
        {
            Key = "root",
            Class = "root",
            Children =
            [
                BuildHeader(mode, counter, frameIdx),
                body,
            ],
        };

        double elapsedUs = (Stopwatch.GetTimestamp() - tStart) * 1_000_000.0 / Stopwatch.Frequency;
        _metrics.RecordBuild(elapsedUs);
        Built?.Invoke();
        return root;
    }
}

internal sealed class BenchApplication : Application
{
    public static BenchConfig Config { get; set; } = null!;
    public static BenchMetrics Metrics { get; set; } = null!;
    public static long T0Ticks { get; set; }

    private int _done;

    public override void OnFrameworkInitializationCompleted()
    {
        if (Lifetime is DesktopApplicationLifetime desktop)
        {
            var component = new BenchComponent(Config, Metrics, T0Ticks);
            var win = new Window(new WindowOptions
            {
                Title = "BenchApp — AwAUI",
                Size = new Size(1000, 700),
            })
            {
                Content = component,
            };
            desktop.MainWindow = win;

            // Listen from the first Build(): the first frame can complete before Opened is raised.
            UIHost? hooked = null;
            void HookFrames()
            {
                if (hooked is not null || win.Host is not { } host) return;
                hooked = host;
                Metrics.SetBackendName(host.BackendName);
                host.FrameCompleted += h =>
                {
                    if (Volatile.Read(ref _done) != 0) return;
                    bool finished = Metrics.RecordFrame();
                    if (finished)
                    {
                        if (Interlocked.Exchange(ref _done, 1) == 0)
                        {
                            h.Dispatcher?.Post(() => desktop.Shutdown(0));
                        }
                        return;
                    }

                    if (component.IsAnimated)
                    {
                        // Schedule the next VSync frame cleanly on the UI dispatcher
                        h.Dispatcher?.Post(() =>
                        {
                            if (Volatile.Read(ref _done) != 0) return;
                            component.StepFrame();
                            h.RequestFrame();
                        });
                    }
                };
            }
            component.Built = HookFrames;

            win.Opened += w =>
            {
                w.Activate();
                var host = w.Host;
                if (host is null) return;
                if (hooked is null)
                {
                    // Too late to see the first frame, so ask for another one to start the loop.
                    HookFrames();
                    host.RequestFrame();
                }

                // Non-animated modes: measure on a timer without waking frames
                if (!Config.IsAnimated && Config.DurationS is double dur)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Config.WarmupS)).ConfigureAwait(false);
                        Metrics.StartIdleMeasure();
                        await Task.Delay(TimeSpan.FromSeconds(dur)).ConfigureAwait(false);
                        if (Interlocked.Exchange(ref _done, 1) == 0)
                        {
                            Metrics.EmitReport();
                            host.Dispatcher?.Post(() => desktop.Shutdown(0));
                        }
                    });
                }
            };
        }
    }
}

internal static class Program
{
    private static int Main(string[] args)
    {
        long tMain = Stopwatch.GetTimestamp();
        var cfg = BenchConfig.Parse(args);
        string tag = System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported
            ? "awaui-jit"
            : "awaui-aot";
        var metrics = new BenchMetrics(tMain, cfg, tag);

        BenchApplication.Config = cfg;
        BenchApplication.Metrics = metrics;
        BenchApplication.T0Ticks = tMain;

        return AwAppBuilder.Create()
            .UseGpuRenderer(!cfg.ForceSoftware)
            .Run<BenchApplication>(args);
    }
}
