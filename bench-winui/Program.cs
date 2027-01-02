using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Media;
using Windows.UI.Text;

namespace BenchWinUI;

internal enum BenchMode
{
    Idle,
    Meters,
    Grid,
    Stress,
}

internal sealed record BenchConfig(BenchMode Mode, bool UseLive, double? DurationS, double WarmupS)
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
        bool useLive = false;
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
            else if (arg == "--live")
            {
                useLive = true;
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

        return new BenchConfig(mode, useLive, durationS, warmupS);
    }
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

internal static partial class Native
{
    [LibraryImport("kernel32.dll")]
    private static partial int GetProcessTimes(nint process, out long created, out long exited, out long kernel, out long user);

    [LibraryImport("kernel32.dll", EntryPoint = "K32GetProcessMemoryInfo")]
    private static partial int GetProcessMemoryInfo(nint process, out MemCounters counters, uint cb);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    public static RusageSnap ReadUsage()
    {
        const nint self = -1; // GetCurrentProcess()
        _ = GetProcessTimes(self, out _, out _, out long kernel, out long user);
        _ = GetProcessMemoryInfo(self, out var mem, (uint)Marshal.SizeOf<MemCounters>());
        return new RusageSnap(user * 1e-7, kernel * 1e-7, mem.PeakWorkingSet);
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
            if (_measureStartTicks.HasValue) _buildUs.Add(elapsedUs);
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

    public void StartIdleMeasure()
    {
        lock (_lock) StartLocked(Stopwatch.GetTimestamp());
    }

    /// <summary>One paced frame. Returns true once the measured window is complete and reported.</summary>
    public bool RecordFrame()
    {
        long now = Stopwatch.GetTimestamp();
        lock (_lock)
        {
            if (_reported || (now - tMainTicks) * TicksToS < cfg.WarmupS) return false;
            if (!_measureStartTicks.HasValue)
            {
                StartLocked(now);
                return false;
            }

            _frameDtsMs.Add((now - _lastFrameTicks) * TicksToMs);
            _lastFrameTicks = now;
            if (cfg.DurationS is { } duration && (now - _measureStartTicks.Value) * TicksToS >= duration)
            {
                EmitReportLocked(now);
                return true;
            }
            return false;
        }
    }

    public void EmitReport()
    {
        lock (_lock) EmitReportLocked(Stopwatch.GetTimestamp());
    }

    private void StartLocked(long now)
    {
        _measureStartTicks = now;
        _lastFrameTicks = now;
        _startRusage = Native.ReadUsage();
    }

    private void EmitReportLocked(long now)
    {
        if (_reported) return;
        _reported = true;
        double elapsedS = Math.Max(1e-6, (now - (_measureStartTicks ?? tMainTicks)) * TicksToS);
        var ruEnd = Native.ReadUsage();
        double cpuUserS = Math.Max(0.0, ruEnd.UserS - _startRusage.UserS);
        double cpuSysS = Math.Max(0.0, ruEnd.SysS - _startRusage.SysS);
        double cpuPct = 100.0 * (cpuUserS + cpuSysS) / elapsedS;
        double maxRssMb = ruEnd.MaxRssBytes / (1024.0 * 1024.0);

        int frames = _frameDtsMs.Count;
        double fps = frames / elapsedS;
        var (ftAvg, ftP50, ftP95, ftP99) = ComputeStats(_frameDtsMs);
        var (bAvg, bP50, bP95, _) = ComputeStats(_buildUs);

        Console.WriteLine(FormattableString.Invariant(
            $"BENCH_RESULT={{\"framework\":\"{frameworkName}\",\"mode\":\"{cfg.ModeName}\",\"first_build_ms\":{_firstBuildMs ?? 0.0:F3},\"first_frame_ms\":{_firstFrameMs ?? 0.0:F3},\"frames\":{frames},\"elapsed_s\":{elapsedS:F3},\"fps\":{fps:F2},\"frame_ms_avg\":{ftAvg:F3},\"frame_ms_p50\":{ftP50:F3},\"frame_ms_p95\":{ftP95:F3},\"frame_ms_p99\":{ftP99:F3},\"build_us_avg\":{bAvg:F2},\"build_us_p50\":{bP50:F2},\"build_us_p95\":{bP95:F2},\"cpu_user_s\":{cpuUserS:F4},\"cpu_sys_s\":{cpuSysS:F4},\"cpu_pct\":{cpuPct:F2},\"max_rss_mb\":{maxRssMb:F2}}}"));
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

/// <summary>The shared palette, as brushes that every element reuses.</summary>
internal sealed class Palette
{
    public readonly SolidColorBrush Bright = Rgb(0xf8fafc);
    public readonly SolidColorBrush CardName = Rgb(0xf1f5f9);
    public readonly SolidColorBrush Counter = Rgb(0xe2e8f0);
    public readonly SolidColorBrush Muted = Rgb(0x94a3b8);
    public readonly SolidColorBrush Faint = Rgb(0x64748b);
    public readonly SolidColorBrush Canvas = Rgb(0x111318);
    public readonly SolidColorBrush Card = Rgb(0x1a1e26);
    public readonly SolidColorBrush CardBorder = Rgb(0x2a3140);
    public readonly SolidColorBrush Selected = Rgb(0x1e293b);
    public readonly SolidColorBrush Pill = Rgb(0x242a36);
    public readonly SolidColorBrush PillBorder = Rgb(0x333c4d);
    public readonly SolidColorBrush Blue = Rgb(0x3b82f6);
    public readonly SolidColorBrush BlueLight = Rgb(0x60a5fa);
    public readonly SolidColorBrush TagText = Rgb(0x93c5fd);
    public readonly SolidColorBrush Track = Rgb(0x0d1015);
    public readonly SolidColorBrush TrackBorder = Rgb(0x1f2633);
    public readonly SolidColorBrush DotOff = Rgb(0x475569);
    public readonly SolidColorBrush Green = Rgb(0x22c55e);
    public readonly SolidColorBrush Amber = Rgb(0xf59e0b);
    public readonly SolidColorBrush Red = Rgb(0xef4444);

    public SolidColorBrush Level(float v) => v >= 0.90f ? Red : v >= 0.70f ? Amber : Green;

    private static SolidColorBrush Rgb(uint hex) =>
        new(Windows.UI.Color.FromArgb(255, (byte)(hex >> 16), (byte)(hex >> 8), (byte)hex));
}

internal sealed class CardItem
{
    public required string Name { get; init; }
    public required string Tag { get; init; }
    public float Value { get; set; }
    public bool Active { get; set; }
}

/// <summary>
/// The window's content. WinUI keeps its elements, so there is no tree to rebuild: each mode's elements are created once
/// and a frame sets every changing property on them. In --live mode the meters skip layout as well, by scaling each
/// bar's composition Visual. That used about a fifth less CPU here than setting UIElement.Scale.
/// </summary>
internal sealed partial class BenchView : Grid
{
    /// <summary>A box whose fill is only set when it changes, as data binding would do.</summary>
    private sealed class Paint(Border box)
    {
        private Brush? _brush;

        public Border Box => box;

        public void Set(Brush brush)
        {
            if (!ReferenceEquals(_brush, brush)) box.Background = _brush = brush;
        }
    }

    private sealed record MeterParts(TextBlock Db, Paint Fill, Border? Peak, Visual? LiveFill);

    private sealed record CardParts(Border Root, Paint Dot, Paint Bar, TextBlock Readout);

    private const float TrackH = 338f; // inside the track's 1 px border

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

    private readonly Palette _p = new();
    private readonly BenchConfig _cfg;
    private readonly BenchMetrics _metrics;
    private readonly long _t0Ticks;
    private readonly float[] _meters = new float[32];
    private readonly float[] _peaks = new float[32];
    private readonly CardItem[] _cards = new CardItem[200];

    private readonly TextBlock _counterText;
    private readonly TextBlock _status;
    private readonly Dictionary<BenchMode, Button> _modeButtons = [];
    private readonly MeterParts[] _meterParts = new MeterParts[32];
    private readonly CardParts[] _cardParts = new CardParts[200];
    private TextBlock? _average, _peak, _counterCopy;

    private FrameworkElement? _body;
    private BenchMode _mode;
    private int _counter;
    private int _selectedCard;
    private long _frameIdx;

    public BenchView(BenchConfig cfg, BenchMetrics metrics, long t0Ticks)
    {
        _cfg = cfg;
        _metrics = metrics;
        _t0Ticks = t0Ticks;
        long tStart = Stopwatch.GetTimestamp();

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

        Background = _p.Canvas;
        Padding = new Thickness(16);
        RowSpacing = 12;
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(48) });
        RowDefinitions.Add(new RowDefinition());

        _counterText = Label("Count: 0", 12, FontWeights.SemiBold, _p.Counter);
        _status = Label("Frame #0", 12, FontWeights.Medium, _p.Muted);
        Children.Add(Header());
        Show(cfg.Mode);
        metrics.RecordBuild(Stopwatch.GetElapsedTime(tStart).TotalMicroseconds);
    }

    public bool IsAnimated => _mode is BenchMode.Meters or BenchMode.Stress;

    /// <summary>Advances the animation and writes the new values into the elements.</summary>
    public void StepFrame()
    {
        float t = (float)Stopwatch.GetElapsedTime(_t0Ticks).TotalSeconds;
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

        long tStart = Stopwatch.GetTimestamp();
        _status.Text = string.Create(Invariant, $"Frame #{_frameIdx}");
        if (_mode == BenchMode.Stress) UpdateCards();
        else if (_cfg.UseLive) UpdateMetersLive();
        else UpdateMeters();
        _metrics.RecordBuild(Stopwatch.GetElapsedTime(tStart).TotalMicroseconds);
    }

    private void UpdateMeters()
    {
        float sum = 0, peak = 0;
        for (int i = 0; i < 32; i++)
        {
            float lvl = _meters[i];
            sum += lvl;
            peak = MathF.Max(peak, lvl);

            MeterParts m = _meterParts[i];
            m.Db.Text = Decibels(lvl).ToString("+0;-0;0", Invariant);
            m.Fill.Box.Height = MathF.Max(2f, lvl * TrackH);
            m.Fill.Set(_p.Level(lvl));
            m.Peak!.Margin = new Thickness(0, Math.Clamp((1f - _peaks[i]) * (TrackH - 4f), 0f, TrackH - 4f), 0, 0);
        }
        _average!.Text = string.Create(Invariant, $"{sum / 32f * 100f:F1}%");
        _peak!.Text = string.Create(Invariant, $"{peak * 100f:F1}%");
    }

    /// <summary>The same work as Rune's and AwAUI's --live modes: bars, dB labels and the frame counter.</summary>
    private void UpdateMetersLive()
    {
        for (int i = 0; i < 32; i++)
        {
            _meterParts[i].Db.Text = Decibels(_meters[i]).ToString("+0;-0;0", Invariant);
            _meterParts[i].LiveFill!.Scale = new Vector3(1, _meters[i], 1);
        }
    }

    private void UpdateCards()
    {
        for (int i = 0; i < 200; i++)
        {
            CardItem item = _cards[i];
            CardParts c = _cardParts[i];
            c.Dot.Set(item.Active ? _p.Green : _p.DotOff);
            c.Bar.Box.Width = MathF.Max(4f, item.Value * 195f);
            c.Bar.Set(_p.Level(item.Value));
            c.Readout.Text = string.Create(Invariant, $"{item.Value * 100f,5:F1}%   {Decibels(item.Value),5:F1} dB");
        }
    }

    private static double Decibels(float v) => 20.0 * Math.Log10(Math.Max(v, 0.001f));

    private void Count(int step)
    {
        _counter = step == 0 ? 0 : _counter + step;
        _counterText.Text = string.Create(Invariant, $"Count: {_counter}");
        if (_counterCopy is not null) _counterCopy.Text = _counter.ToString(Invariant);
    }

    private void Show(BenchMode mode)
    {
        _mode = mode;
        foreach (var (m, button) in _modeButtons)
        {
            button.Background = m == mode ? _p.Blue : _p.Pill;
            button.BorderBrush = m == mode ? _p.BlueLight : _p.PillBorder;
        }

        if (_body is not null) Children.Remove(_body);
        _counterCopy = null;
        _body = mode switch
        {
            BenchMode.Idle => IdleBody(),
            BenchMode.Meters => MetersBody(),
            _ => CardsBody(),
        };
        SetRow(_body, 1);
        Children.Add(_body);

        CompositionTarget.Rendering -= OnRendering;
        if (IsAnimated) CompositionTarget.Rendering += OnRendering;
    }

    /// <summary>Raised once per frame, before layout and drawing, for as long as something listens.</summary>
    private void OnRendering(object? sender, object e)
    {
        if (_metrics.RecordFrame())
        {
            CompositionTarget.Rendering -= OnRendering;
            Application.Current.Exit();
            return;
        }
        StepFrame();
    }

    // --- Elements ---------------------------------------------------------------------------------

    private static TextBlock Label(string text, double size, FontWeight weight, Brush color) => new()
    {
        Text = text,
        FontSize = size,
        FontWeight = weight,
        Foreground = color,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private Border Panel(double radius, Thickness pad, UIElement child) => new()
    {
        Background = _p.Card,
        BorderBrush = _p.CardBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(radius),
        Padding = pad,
        Child = child,
    };

    private static Border Badge(string text, double size, Brush color, Brush fill, double radius, Thickness pad) => new()
    {
        Background = fill,
        CornerRadius = new CornerRadius(radius),
        Padding = pad,
        HorizontalAlignment = HorizontalAlignment.Right,
        Child = Label(text, size, FontWeights.Bold, color),
    };

    /// <summary>A grid of equal columns (and rows, if more than one).</summary>
    private static Grid Cells(int columns, int rows, double spacing)
    {
        var grid = new Grid { ColumnSpacing = spacing, RowSpacing = spacing };
        for (int i = 0; i < columns; i++) grid.ColumnDefinitions.Add(new ColumnDefinition());
        for (int i = 0; rows > 1 && i < rows; i++) grid.RowDefinitions.Add(new RowDefinition());
        return grid;
    }

    private static void Put(Grid grid, FrameworkElement child, int column, int row = 0)
    {
        SetColumn(child, column);
        SetRow(child, row);
        grid.Children.Add(child);
    }

    private Button Pill(string label, Action onClick)
    {
        var button = new Button
        {
            Content = label,
            Height = 28,
            MinWidth = 0,
            Padding = new Thickness(10, 0, 10, 0),
            CornerRadius = new CornerRadius(6),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Foreground = _p.CardName,
            Background = _p.Pill,
            BorderBrush = _p.PillBorder,
            BorderThickness = new Thickness(1),
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private Button ModeButton(string label, BenchMode mode) => _modeButtons[mode] = Pill(label, () => Show(mode));

    private Border Header()
    {
        _status.MinWidth = 82;
        _status.Margin = new Thickness(8, 0, 0, 0);
        _status.TextAlignment = TextAlignment.Right;
        TextBlock title = Label(_cfg.UseLive ? "BenchApp — WinUI 3 (Live)" : "BenchApp — WinUI 3", 14, FontWeights.Bold, _p.Bright);
        title.Margin = new Thickness(0, 0, 12, 0);

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                title,
                Pill("-", () => Count(-1)),
                _counterText,
                Pill("+", () => Count(1)),
                Pill("Reset", () => Count(0)),
            },
        };
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                ModeButton("Idle", BenchMode.Idle),
                ModeButton("Meters (32)", BenchMode.Meters),
                ModeButton("Grid (200)", BenchMode.Grid),
                ModeButton("Stress (200)", BenchMode.Stress),
                _status,
            },
        };
        return Panel(8, new Thickness(14, 0, 14, 0), new Grid { Children = { left, right } });
    }

    private Grid IdleBody()
    {
        Grid grid = Cells(4, 3, 12);
        for (int i = 0; i < Kpis.Length; i++)
        {
            var (title, val, sub, badge) = Kpis[i];
            TextBlock value = Label(val, 22, FontWeights.Bold, _p.Bright);
            if (i == 10)
            {
                _counterCopy = value;
                value.Text = _counter.ToString(Invariant);
            }
            else if (i == 11)
            {
                value.Text = string.Create(Invariant, $"#{_selectedCard + 1:D3}");
            }

            var top = new Grid
            {
                Children =
                {
                    Label(title, 12, FontWeights.Medium, _p.Muted),
                    Badge(badge, 10, _p.BlueLight, _p.Selected, 4, new Thickness(6, 2, 6, 2)),
                },
            };
            var stack = new StackPanel { Spacing = 8, Children = { top, value, Label(sub, 11, FontWeights.Normal, _p.Faint) } };
            Put(grid, Panel(8, new Thickness(14), stack), i % 4, i / 4);
        }
        return grid;
    }

    private TextBlock SummaryTile(Grid grid, int column, string title, string val)
    {
        TextBlock value = Label(val, 18, FontWeights.Bold, _p.Bright);
        var stack = new StackPanel { Spacing = 4, Children = { Label(title, 11, FontWeights.Medium, _p.Muted), value } };
        Put(grid, Panel(8, new Thickness(12), stack), column);
        return value;
    }

    private Grid MetersBody()
    {
        Grid summary = Cells(4, 1, 12);
        _average = SummaryTile(summary, 0, "Average Level", "35.0%");
        _peak = SummaryTile(summary, 1, "Peak Level", "35.0%");
        SummaryTile(summary, 2, "Channels", "32 Active");
        _counterCopy = SummaryTile(summary, 3, "Counter", _counter.ToString(Invariant));

        Grid strips = Cells(32, 1, 6);
        strips.VerticalAlignment = VerticalAlignment.Center;
        for (int i = 0; i < 32; i++)
        {
            var fill = new Border
            {
                CornerRadius = new CornerRadius(3),
                Background = _p.Green,
                Height = TrackH,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            var track = new Grid { Children = { fill } };
            Border? peak = null;
            Visual? liveFill = null;
            if (_cfg.UseLive)
            {
                liveFill = ElementCompositionPreview.GetElementVisual(fill);
                liveFill.CenterPoint = new Vector3(0, TrackH, 0);
                liveFill.Scale = new Vector3(1, _meters[i], 1);
            }
            else
            {
                peak = new Border { Height = 3, Background = _p.Bright, VerticalAlignment = VerticalAlignment.Top };
                track.Children.Add(peak);
            }

            TextBlock db = Label("-9", 9, FontWeights.Medium, _p.Muted);
            db.HorizontalAlignment = HorizontalAlignment.Center;
            TextBlock channel = Label(string.Create(Invariant, $"{i + 1:D2}"), 10, FontWeights.SemiBold, _p.Faint);
            channel.HorizontalAlignment = HorizontalAlignment.Center;
            _meterParts[i] = new MeterParts(db, new Paint(fill), peak, liveFill);

            Put(strips, new StackPanel
            {
                Spacing = 6,
                Children =
                {
                    db,
                    new Border
                    {
                        Width = 20,
                        Height = 340,
                        Background = _p.Track,
                        BorderBrush = _p.TrackBorder,
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(4),
                        Child = track,
                    },
                    channel,
                },
            }, i);
        }
        if (!_cfg.UseLive) UpdateMeters();

        var body = new Grid { RowSpacing = 12 };
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(74) });
        body.RowDefinitions.Add(new RowDefinition());
        Put(body, summary, 0);
        Put(body, Panel(8, new Thickness(16), strips), 0, 1);
        return body;
    }

    private ScrollViewer CardsBody()
    {
        var rows = new StackPanel { Spacing = 8 };
        for (int r = 0; r < 50; r++)
        {
            Grid row = Cells(4, 1, 8);
            for (int c = 0; c < 4; c++) Put(row, CardView(r * 4 + c), c);
            rows.Children.Add(row);
        }
        UpdateCards();
        Select(_selectedCard);
        return new ScrollViewer { Content = rows };
    }

    private Border CardView(int idx)
    {
        CardItem item = _cards[idx];
        var dot = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center };
        var name = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Children = { dot, Label(item.Name, 12, FontWeights.SemiBold, _p.CardName) },
        };
        var bar = new Border { Height = 6, CornerRadius = new CornerRadius(3), HorizontalAlignment = HorizontalAlignment.Left };
        TextBlock readout = Label("", 10, FontWeights.Medium, _p.Muted);

        var stack = new StackPanel
        {
            Spacing = 6,
            Children =
            {
                new Grid { Children = { name, Badge(item.Tag, 9, _p.TagText, _p.Pill, 3, new Thickness(5, 1, 5, 1)) } },
                new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = _p.Track, Child = bar },
                readout,
            },
        };
        Border card = Panel(6, new Thickness(10), stack);
        card.Height = 76;
        card.Tapped += (_, _) => Select(idx);
        _cardParts[idx] = new CardParts(card, new Paint(dot), new Paint(bar), readout);
        return card;
    }

    private void Select(int card)
    {
        Highlight(_selectedCard, false);
        _selectedCard = card;
        Highlight(card, true);
    }

    private void Highlight(int card, bool on)
    {
        _cardParts[card].Root.Background = on ? _p.Selected : _p.Card;
        _cardParts[card].Root.BorderBrush = on ? _p.Blue : _p.CardBorder;
    }
}

public partial class App : Application
{
    private readonly BenchConfig _cfg;
    private readonly BenchMetrics _metrics;
    private readonly long _t0Ticks;
    private Window? _window;

    internal App(BenchConfig cfg, BenchMetrics metrics, long t0Ticks)
    {
        _cfg = cfg;
        _metrics = metrics;
        _t0Ticks = t0Ticks;
        InitializeComponent();
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var view = new BenchView(_cfg, _metrics, _t0Ticks);
        _window = new Window { Title = "BenchApp — WinUI 3", Content = view };
        double scale = Native.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(_window)) / 96.0;
        _window.AppWindow.ResizeClient(new Windows.Graphics.SizeInt32((int)(1000 * scale), (int)(700 * scale)));

        // The first frame is the first one drawn after the page has been laid out.
        void FirstFrame(object? sender, RenderedEventArgs e)
        {
            if (!view.IsLoaded || view.ActualWidth <= 0) return;
            CompositionTarget.Rendered -= FirstFrame;
            _metrics.RecordFirstFrame();
        }
        CompositionTarget.Rendered += FirstFrame;
        _window.Activate();

        // Non-animated modes: measure on a timer without waking frames.
        if (!view.IsAnimated && _cfg.DurationS is { } duration)
        {
            DispatcherQueue queue = DispatcherQueue.GetForCurrentThread();
            _ = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(_cfg.WarmupS)).ConfigureAwait(false);
                _metrics.StartIdleMeasure();
                await Task.Delay(TimeSpan.FromSeconds(duration)).ConfigureAwait(false);
                _metrics.EmitReport();
                queue.TryEnqueue(Exit);
            });
        }
    }
}

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        long tMain = Stopwatch.GetTimestamp();
        var cfg = BenchConfig.Parse(args);
        var metrics = new BenchMetrics(tMain, cfg, RuntimeFeature.IsDynamicCodeSupported ? "winui-jit" : "winui-aot");

        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(start =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App(cfg, metrics, tMain);
        });
    }
}
