using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace BenchCushty;

internal enum BenchMode
{
    Idle,
    Meters,
    Grid,
    Stress,
}

internal sealed record BenchConfig(BenchMode Mode, double? DurationS, double WarmupS)
{
    public string ModeName => Mode switch
    {
        BenchMode.Idle => "idle",
        BenchMode.Grid => "grid",
        BenchMode.Stress => "stress",
        _ => "meters",
    };

    public static BenchConfig Parse(string[] args)
    {
        var mode = BenchMode.Meters;
        double? durationS = null;
        double warmupS = 1.0;

        foreach (var arg in args)
        {
            if (arg.StartsWith("--mode=", StringComparison.Ordinal))
            {
                mode = arg["--mode=".Length..] switch
                {
                    "idle" => BenchMode.Idle,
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
        }

        return new BenchConfig(mode, durationS, warmupS);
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

internal sealed class BenchMetrics(long tMainTicks, BenchConfig cfg, string frameworkName)
{
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;
    private static readonly double TicksToS = 1.0 / Stopwatch.Frequency;

    private readonly object _lock = new();
    private double? _firstBuildMs;
    private double? _firstFrameMs;
    private long? _measureStartTicks;
    private long _startPresented;
    private RusageSnap _startRusage;
    private long _lastFrameTicks;
    private readonly List<double> _frameDtsMs = new(2048);
    private readonly List<double> _buildUs = new(2048);
    private bool _reported;

    public void RecordBuild(double elapsedUs)
    {
        lock (_lock)
        {
            _firstBuildMs ??= (Stopwatch.GetTimestamp() - tMainTicks) * TicksToMs;
            if (_measureStartTicks.HasValue)
            {
                _buildUs.Add(elapsedUs);
            }
        }
    }

    public void RecordFirstFrame()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            _firstFrameMs = (now - tMainTicks) * TicksToMs;
            Console.WriteLine(FormattableString.Invariant(
                $"READY first_build_ms={_firstBuildMs ?? 0.0:F3} first_frame_ms={_firstFrameMs.Value:F3}"));
        }
    }

    public void StartIdleMeasure(long presented)
    {
        lock (_lock) StartLocked(Stopwatch.GetTimestamp(), presented);
    }

    /// <summary>One paced frame. <paramref name="presented"/> is the framework's own count of frames shown so far.</summary>
    public bool RecordFrame(long presented)
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_reported || (now - tMainTicks) * TicksToS < cfg.WarmupS) return false;
            if (!_measureStartTicks.HasValue)
            {
                StartLocked(now, presented);
                return false;
            }

            _frameDtsMs.Add((now - _lastFrameTicks) * TicksToMs);
            _lastFrameTicks = now;
            if (cfg.DurationS is { } duration && (now - _measureStartTicks.Value) * TicksToS >= duration)
            {
                EmitReportLocked(now, presented);
                return true;
            }
            return false;
        }
    }

    public void EmitReport(long presented)
    {
        lock (_lock) EmitReportLocked(Stopwatch.GetTimestamp(), presented);
    }

    private void StartLocked(long now, long presented)
    {
        _measureStartTicks = now;
        _lastFrameTicks = now;
        _startPresented = presented;
        _startRusage = NativeRusage.Read();
    }

    private void EmitReportLocked(long now, long presented)
    {
        if (_reported) return;
        _reported = true;
        double elapsedS = Math.Max(1e-6, (now - (_measureStartTicks ?? tMainTicks)) * TicksToS);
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
            $"BENCH_RESULT={{\"framework\":\"{frameworkName}\",\"mode\":\"{cfg.ModeName}\",\"first_build_ms\":{_firstBuildMs ?? 0.0:F3},\"first_frame_ms\":{_firstFrameMs ?? 0.0:F3},\"frames\":{frames},\"presented_frames\":{presented - _startPresented},\"elapsed_s\":{elapsedS:F3},\"fps\":{fps:F2},\"frame_ms_avg\":{ftAvg:F3},\"frame_ms_p50\":{ftP50:F3},\"frame_ms_p95\":{ftP95:F3},\"frame_ms_p99\":{ftP99:F3},\"build_us_avg\":{bAvg:F2},\"build_us_p50\":{bP50:F2},\"build_us_p95\":{bP95:F2},\"cpu_user_s\":{cpuUserS:F4},\"cpu_sys_s\":{cpuSysS:F4},\"cpu_pct\":{cpuPct:F2},\"max_rss_mb\":{maxRssMb:F2}}}"));
    }

    private static (double Avg, double P50, double P95, double P99) ComputeStats(List<double> vals)
    {
        if (vals.Count == 0) return (0, 0, 0, 0);
        double sum = 0;
        foreach (double v in vals) sum += v;
        double[] s = [.. vals];
        Array.Sort(s);
        double Pct(double p) => s[Math.Min(s.Length - 1, (int)Math.Round((s.Length - 1) * p))];
        return (sum / s.Length, Pct(0.50), Pct(0.95), Pct(0.99));
    }
}

internal sealed class CardItem
{
    public required string Name { get; init; }
    public required string Tag { get; init; }
    public float Value { get; set; }
    public bool Active { get; set; }
}

internal static class Palette
{
    public static readonly ColorF Bright = ColorF.FromRgb(0xf8fafc);
    public static readonly ColorF CardName = ColorF.FromRgb(0xf1f5f9);
    public static readonly ColorF Counter = ColorF.FromRgb(0xe2e8f0);
    public static readonly ColorF Muted = ColorF.FromRgb(0x94a3b8);
    public static readonly ColorF Faint = ColorF.FromRgb(0x64748b);
    public static readonly ColorF Canvas = ColorF.FromRgb(0x111318);
    public static readonly ColorF Card = ColorF.FromRgb(0x1a1e26);
    public static readonly ColorF CardBorder = ColorF.FromRgb(0x2a3140);
    public static readonly ColorF Selected = ColorF.FromRgb(0x1e293b);
    public static readonly ColorF Pill = ColorF.FromRgb(0x242a36);
    public static readonly ColorF PillBorder = ColorF.FromRgb(0x333c4d);
    public static readonly ColorF Blue = ColorF.FromRgb(0x3b82f6);
    public static readonly ColorF BlueLight = ColorF.FromRgb(0x60a5fa);
    public static readonly ColorF TagText = ColorF.FromRgb(0x93c5fd);
    public static readonly ColorF Track = ColorF.FromRgb(0x0d1015);
    public static readonly ColorF TrackBorder = ColorF.FromRgb(0x1f2633);
    public static readonly ColorF DotOff = ColorF.FromRgb(0x475569);
    public static readonly ColorF Green = ColorF.FromRgb(0x22c55e);
    public static readonly ColorF Amber = ColorF.FromRgb(0xf59e0b);
    public static readonly ColorF Red = ColorF.FromRgb(0xef4444);

    public static ColorF Level(float v) => v >= 0.90f ? Red : v >= 0.70f ? Amber : Green;
}

internal sealed partial class BenchApp : App
{
    private static readonly string[] Tags = ["DSP", "EQ", "DYN", "MOD"];
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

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
    private readonly float[] _meters = new float[32];
    private readonly float[] _peaks = new float[32];
    private readonly CardItem[] _cards = new CardItem[200];

    private BenchMode _mode;
    private int _counter;
    private int _selectedCard;
    private long _frameIdx;
    private long _lastTick = -1;

    public BenchApp(BenchConfig cfg, BenchMetrics metrics, long t0Ticks)
    {
        _cfg = cfg;
        _metrics = metrics;
        _t0Ticks = t0Ticks;
        _mode = cfg.Mode;

        // The other apps have no transitions, so values are placed at once here too instead of springing.
        Motion = MotionMode.Off;
        Theme = Theme.Dark with
        {
            Background = Palette.Canvas,
            Surface = Palette.Card,
            Border = Palette.CardBorder,
            Text = Palette.Bright,
            MutedText = Palette.Muted,
        };

        Array.Fill(_meters, 0.35f);
        Array.Fill(_peaks, 0.35f);
        for (int i = 0; i < 200; i++)
        {
            _cards[i] = new CardItem
            {
                Name = $"Strip #{i + 1:D3}",
                Tag = Tags[i % 4],
                Value = Math.Clamp(MathF.Sin(i * 0.37f) * 0.5f + 0.5f, 0.05f, 0.98f),
                Active = i % 3 != 0,
            };
        }
    }

    private bool IsAnimated => _mode is BenchMode.Meters or BenchMode.Stress;

    protected override void Started(UiContext ui)
    {
        // Frames are presented on the framework's render thread, and nothing public is raised after the first one. That
        // one can also be an empty window: under JIT the thread is ready before this page is. So ask what was last
        // presented until the header is in it. The thread ends before any steady-state measurement starts.
        new Thread(() =>
        {
            while (ui.HitTest(500, 40) < 0) Thread.Sleep(0);
            _metrics.RecordFirstFrame();
        })
        { IsBackground = true }.Start();

        // Non-animated modes: measure on a timer without waking frames.
        if (!IsAnimated && _cfg.DurationS is { } duration)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(_cfg.WarmupS)).ConfigureAwait(false);
                _metrics.StartIdleMeasure(ui.PresentedFrame);
                await Task.Delay(TimeSpan.FromSeconds(duration)).ConfigureAwait(false);
                _metrics.EmitReport(ui.PresentedFrame);
                Post(FinishCommand);
            });
        }
    }

    [Command]
    private void Finish() => Quit();

    [Command]
    private void Count(int step) => _counter = step == 0 ? 0 : _counter + step;

    [Command]
    private void Show(BenchMode mode) => _mode = mode;

    [Command]
    private void Pick(int card) => _selectedCard = card;

    private void StepFrame()
    {
        float t = (float)((Stopwatch.GetTimestamp() - _t0Ticks) / (double)Stopwatch.Frequency);
        if (_mode == BenchMode.Meters)
        {
            for (int i = 0; i < 32; i++)
            {
                float v = Math.Clamp(
                    0.5f + 0.45f * MathF.Sin(t * 2.3f + i * 0.41f) * MathF.Abs(MathF.Cos(t * 0.7f + i * 0.19f)),
                    0.02f, 0.99f);
                _meters[i] = v;
                _peaks[i] = MathF.Max(_peaks[i] - 0.004f, v);
            }
        }
        else
        {
            for (int i = 0; i < 200; i++)
            {
                float v = Math.Clamp(0.5f + 0.48f * MathF.Sin(t * 2.1f + i * 0.23f), 0.02f, 0.99f);
                _cards[i].Value = v;
                _cards[i].Active = v > 0.35f;
            }
        }
        _frameIdx++;
    }

    protected override void Render()
    {
        // RenderNextFrame calls back once per paced frame; a render caused by input in between isn't a new frame.
        long tick = Context.PaceTick;
        if (IsAnimated && tick != _lastTick)
        {
            if (_lastTick >= 0)
            {
                if (_metrics.RecordFrame(Context.PresentedFrame)) Quit();
                StepFrame();
            }
            _lastTick = tick;
        }

        long tStart = Stopwatch.GetTimestamp();
        using (Content("BenchApp — CushtyUI").Pad(16).Gap(12))
        {
            Header();
            switch (_mode)
            {
                case BenchMode.Idle: IdleBody(); break;
                case BenchMode.Meters: MetersBody(); break;
                default: CardsBody(); break;
            }
        }
        _metrics.RecordBuild((Stopwatch.GetTimestamp() - tStart) * 1_000_000.0 / Stopwatch.Frequency);

        if (IsAnimated) RenderNextFrame();
    }

    private void Header()
    {
        using (Row().FillWidth().Height(48).KeepSize().PadX(14).Gap(10).ItemsCenter()
            .Fill(Palette.Card).Border(1, Palette.CardBorder).Radius(8))
        {
            Text("BenchApp — CushtyUI").FontSize(14).Bold().TextColor(Palette.Bright);
            Box().Decorative().Size(12, 1);
            PillButton("-", CountCommand(-1), false);
            Text(Invariant, $"Count: {_counter}").FontSize(12).Bold().TextColor(Palette.Counter);
            PillButton("+", CountCommand(1), false);
            PillButton("Reset", CountCommand(0), false);
            Spacer();
            PillButton("Idle", ShowCommand(BenchMode.Idle), _mode == BenchMode.Idle);
            PillButton("Meters (32)", ShowCommand(BenchMode.Meters), _mode == BenchMode.Meters);
            PillButton("Grid (200)", ShowCommand(BenchMode.Grid), _mode == BenchMode.Grid);
            PillButton("Stress (200)", ShowCommand(BenchMode.Stress), _mode == BenchMode.Stress);
            Box().Decorative().Size(8, 1);
            Text(Invariant, $"Frame #{_frameIdx}").MinWidth(82).FontSize(12).TextColor(Palette.Muted).TextAlign(TextAlign.End);
        }
    }

    private void PillButton(string label, Command command, bool active) =>
        Button(label, command, id: label).Height(28).PadX(10).PadY(0).FontSize(12).Bold().TextColor(Palette.CardName)
            .Fill(active ? Palette.Blue : Palette.Pill)
            .Border(1, active ? Palette.BlueLight : Palette.PillBorder)
            .Radius(6);

    private void IdleBody()
    {
        using (Column().FillWidth().Share().Gap(12))
        {
            for (int r = 0; r < 3; r++)
            {
                using (Row(id: r).FillWidth().Share().Gap(12))
                {
                    for (int c = 0; c < 4; c++)
                    {
                        int idx = r * 4 + c;
                        var (title, val, sub, badge) = Kpis[idx];
                        using (Column(id: idx).Share().Pad(14).Gap(8)
                            .Fill(Palette.Card).Border(1, Palette.CardBorder).Radius(8))
                        {
                            using (Row().FillWidth().ItemsCenter())
                            {
                                Text(title).FontSize(12).TextColor(Palette.Muted);
                                Spacer();
                                using (Row().PadX(6).PadY(2).Fill(Palette.Selected).Radius(4))
                                {
                                    Text(badge).FontSize(10).Bold().TextColor(Palette.BlueLight);
                                }
                            }

                            Element value = idx switch
                            {
                                10 => Text(Invariant, $"{_counter}"),
                                11 => Text(Invariant, $"#{_selectedCard + 1:D3}"),
                                _ => Text(val),
                            };
                            value.FontSize(22).Bold().TextColor(Palette.Bright);
                            Text(sub).FontSize(11).TextColor(Palette.Faint);
                        }
                    }
                }
            }
        }
    }

    private Container SummaryTile(string title)
    {
        Container tile = Column(id: title).Share().Pad(12).Gap(4)
            .Fill(Palette.Card).Border(1, Palette.CardBorder).Radius(8);
        Text(title).FontSize(11).TextColor(Palette.Muted);
        return tile;
    }

    private void MetersBody()
    {
        float sum = 0, peak = 0;
        foreach (float v in _meters)
        {
            sum += v;
            if (v > peak) peak = v;
        }

        using (Row().FillWidth().Height(74).KeepSize().Gap(12))
        {
            using (SummaryTile("Average Level")) SummaryValue(Text(Invariant, $"{sum / 32f * 100f:F1}%"));
            using (SummaryTile("Peak Level")) SummaryValue(Text(Invariant, $"{peak * 100f:F1}%"));
            using (SummaryTile("Channels")) SummaryValue(Text("32 Active"));
            using (SummaryTile("Counter")) SummaryValue(Text(Invariant, $"{_counter}"));
        }

        const float trackH = 338f; // inside the track's 1 px border
        using (Row().FillWidth().Share().Pad(16).Gap(6).Justify(Justify.SpaceBetween).ItemsCenter()
            .Fill(Palette.Card).Border(1, Palette.CardBorder).Radius(8))
        {
            for (int i = 0; i < 32; i++)
            {
                float lvl = _meters[i];
                float barH = MathF.Max(2f, lvl * trackH);
                float peakY = Math.Clamp((1f - _peaks[i]) * (trackH - 4f), 0f, trackH - 4f);
                double db = 20.0 * Math.Log10(Math.Max(lvl, 0.001f));

                using (Column(id: i).Width(24).Gap(6).ItemsCenter())
                {
                    Text(Invariant, $"{db:+0;-0;0}").FontSize(9).TextColor(Palette.Muted);
                    using (Column().Size(20, 340).Fill(Palette.Track).Border(1, Palette.TrackBorder).Radius(4).Clip())
                    {
                        Box().Decorative().Absolute(0, trackH - barH).Size(18, barH).Fill(Palette.Level(lvl)).Radius(3);
                        Box().Decorative().Absolute(0, peakY).Size(18, 3).Fill(Palette.Bright);
                    }
                    Text(Invariant, $"{i + 1:D2}").FontSize(10).Bold().TextColor(Palette.Faint);
                }
            }
        }
    }

    private static void SummaryValue(Element value) => value.FontSize(18).Bold().TextColor(Palette.Bright);

    private void CardsBody()
    {
        using (Column().FillWidth().Share().Gap(8).ScrollY())
        {
            for (int r = 0; r < 50; r++)
            {
                using (Row(id: r).FillWidth().KeepSize().Gap(8))
                {
                    for (int c = 0; c < 4; c++) CardView(r * 4 + c);
                }
            }
        }
    }

    private void CardView(int idx)
    {
        CardItem item = _cards[idx];
        bool selected = _selectedCard == idx;
        double db = 20.0 * Math.Log10(Math.Max(item.Value, 0.001f));

        using (Column(id: idx, label: item.Name).Share().Height(76).Pad(10).Gap(6)
            .Fill(selected ? Palette.Selected : Palette.Card)
            .Border(1, selected ? Palette.Blue : Palette.CardBorder)
            .Radius(6)
            .OnClick(PickCommand(idx)))
        {
            using (Row().FillWidth().Gap(6).ItemsCenter())
            {
                Box().Decorative().Size(8).Fill(item.Active ? Palette.Green : Palette.DotOff).Radius(4);
                Text(item.Name).FontSize(12).Bold().TextColor(Palette.CardName);
                Spacer();
                using (Row().PadX(5).PadY(1).Fill(Palette.Pill).Radius(3))
                {
                    Text(item.Tag).FontSize(9).Bold().TextColor(Palette.TagText);
                }
            }
            using (Row().FillWidth().Height(6).Fill(Palette.Track).Radius(3).Clip())
            {
                Box().Decorative().Size(MathF.Max(4f, item.Value * 195f), 6).Fill(Palette.Level(item.Value)).Radius(3);
            }

            // CushtyUI's text takes no alignment (",5"), so the other apps' leading spaces are written out.
            float pct = item.Value * 100f;
            string pctPad = pct < 9.95f ? "  " : " ";
            string dbPad = db > -9.95 ? " " : "";
            Text(Invariant, $"{pctPad}{pct:F1}%   {dbPad}{db:F1} dB").FontSize(10).TextColor(Palette.Muted);
        }
    }
}

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        long tMain = Stopwatch.GetTimestamp();
        var cfg = BenchConfig.Parse(args);
        var metrics = new BenchMetrics(tMain, cfg, RuntimeFeature.IsDynamicCodeSupported ? "cushty-jit" : "cushty-aot");
        return DesktopHost.Run(
            new BenchApp(cfg, metrics, tMain),
            new WindowOptions { Title = "BenchApp — CushtyUI", Width = 1000, Height = 700 },
            new DesktopOptions { LiveStats = false });
    }
}
