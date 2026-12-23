extern crate gpui_kit as gpui;

use gpui_kit::component::button::{Button, ButtonVariants as _};
use gpui_kit::component::Sizable as _;
use gpui_kit::*;
use std::sync::{
    Arc, Mutex,
    atomic::{AtomicBool, Ordering},
};
use std::time::{Duration, Instant};

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
enum Mode {
    Idle,
    Meters,
    Grid,
    Stress,
}

impl Mode {
    fn as_str(self) -> &'static str {
        match self {
            Mode::Idle => "idle",
            Mode::Meters => "meters",
            Mode::Grid => "grid",
            Mode::Stress => "stress",
        }
    }

    fn is_animated(self) -> bool {
        matches!(self, Mode::Meters | Mode::Stress)
    }
}

struct Config {
    mode: Mode,
    duration_s: Option<f64>,
    warmup_s: f64,
}

fn parse_config() -> Config {
    let mut mode = Mode::Meters;
    let mut duration_s = None;
    let mut warmup_s = 1.0;
    for arg in std::env::args().skip(1) {
        if let Some(v) = arg.strip_prefix("--mode=") {
            mode = match v {
                "idle" => Mode::Idle,
                "meters" => Mode::Meters,
                "grid" => Mode::Grid,
                "stress" => Mode::Stress,
                _ => Mode::Meters,
            };
        } else if let Some(v) = arg.strip_prefix("--duration=") {
            duration_s = v.parse::<f64>().ok();
        } else if let Some(v) = arg.strip_prefix("--warmup=") {
            if let Ok(w) = v.parse::<f64>() {
                warmup_s = w;
            }
        }
    }
    Config {
        mode,
        duration_s,
        warmup_s,
    }
}

#[derive(Clone, Copy, Default)]
struct RusageSnap {
    user_s: f64,
    sys_s: f64,
    max_rss_bytes: u64,
}

#[cfg(windows)]
fn read_rusage() -> RusageSnap {
    #[repr(C)]
    #[derive(Default)]
    struct FileTime {
        lo: u32,
        hi: u32,
    }
    impl FileTime {
        fn secs(&self) -> f64 {
            (((self.hi as u64) << 32) | self.lo as u64) as f64 * 1e-7
        }
    }
    // PROCESS_MEMORY_COUNTERS
    #[repr(C)]
    #[derive(Default)]
    struct MemCounters {
        cb: u32,
        page_faults: u32,
        peak_working_set: usize,
        rest: [usize; 7],
    }
    #[link(name = "kernel32")]
    unsafe extern "system" {
        fn GetCurrentProcess() -> isize;
        fn GetProcessTimes(
            process: isize,
            created: *mut FileTime,
            exited: *mut FileTime,
            kernel: *mut FileTime,
            user: *mut FileTime,
        ) -> i32;
        fn K32GetProcessMemoryInfo(process: isize, counters: *mut MemCounters, cb: u32) -> i32;
    }
    let (mut created, mut exited) = (FileTime::default(), FileTime::default());
    let (mut kernel, mut user) = (FileTime::default(), FileTime::default());
    let cb = std::mem::size_of::<MemCounters>() as u32;
    let mut mem = MemCounters { cb, ..Default::default() };
    unsafe {
        let me = GetCurrentProcess();
        GetProcessTimes(me, &mut created, &mut exited, &mut kernel, &mut user);
        K32GetProcessMemoryInfo(me, &mut mem, cb);
    }
    RusageSnap {
        user_s: user.secs(),
        sys_s: kernel.secs(),
        max_rss_bytes: mem.peak_working_set as u64,
    }
}

#[cfg(unix)]
fn read_rusage() -> RusageSnap {
    unsafe {
        let mut ru: libc::rusage = std::mem::zeroed();
        if libc::getrusage(libc::RUSAGE_SELF, &mut ru) == 0 {
            let user_s = ru.ru_utime.tv_sec as f64 + ru.ru_utime.tv_usec as f64 * 1e-6;
            let sys_s = ru.ru_stime.tv_sec as f64 + ru.ru_stime.tv_usec as f64 * 1e-6;
            // On macOS, ru_maxrss is in bytes.
            let max_rss_bytes = ru.ru_maxrss as u64;
            RusageSnap {
                user_s,
                sys_s,
                max_rss_bytes,
            }
        } else {
            RusageSnap::default()
        }
    }
}

struct BenchMetrics {
    t_main: Instant,
    first_build_ms: Option<f64>,
    first_frame_ms: Option<f64>,
    warmup_s: f64,
    duration_s: Option<f64>,
    measure_start: Option<Instant>,
    start_rusage: Option<RusageSnap>,
    last_frame: Option<Instant>,
    frame_dts_ms: Vec<f64>,
    build_us: Vec<f64>,
    reported: bool,
    mode_name: String,
    framework_name: String,
}

impl BenchMetrics {
    fn new(t_main: Instant, cfg: &Config) -> Self {
        Self {
            t_main,
            first_build_ms: None,
            first_frame_ms: None,
            warmup_s: cfg.warmup_s,
            duration_s: cfg.duration_s,
            measure_start: None,
            start_rusage: None,
            last_frame: None,
            frame_dts_ms: Vec::with_capacity(2048),
            build_us: Vec::with_capacity(2048),
            reported: false,
            mode_name: cfg.mode.as_str().to_string(),
            framework_name: "gpui-kit".to_string(),
        }
    }

    fn record_build(&mut self, elapsed_us: f64) {
        if self.first_build_ms.is_none() {
            self.first_build_ms = Some(self.t_main.elapsed().as_secs_f64() * 1000.0);
        }
        if self.measure_start.is_some() {
            self.build_us.push(elapsed_us);
        }
    }

    fn record_frame(&mut self) -> bool {
        let now = Instant::now();
        if self.first_frame_ms.is_none() {
            self.first_frame_ms = Some(now.duration_since(self.t_main).as_secs_f64() * 1000.0);
            println!(
                "READY first_build_ms={:.3} first_frame_ms={:.3}",
                self.first_build_ms.unwrap_or(0.0),
                self.first_frame_ms.unwrap_or(0.0)
            );
        }
        let since_start = now.duration_since(self.t_main).as_secs_f64();
        if since_start >= self.warmup_s {
            if self.measure_start.is_none() {
                self.measure_start = Some(now);
                self.start_rusage = Some(read_rusage());
                self.last_frame = Some(now);
                return false;
            }
            if let Some(prev) = self.last_frame {
                self.frame_dts_ms
                    .push(now.duration_since(prev).as_secs_f64() * 1000.0);
            }
            self.last_frame = Some(now);
            if let Some(dur) = self.duration_s {
                if let Some(ms) = self.measure_start {
                    if now.duration_since(ms).as_secs_f64() >= dur && !self.reported {
                        self.emit_report(now);
                        return true;
                    }
                }
            }
        }
        false
    }

    fn start_idle_measure(&mut self) {
        if self.measure_start.is_none() {
            self.measure_start = Some(Instant::now());
            self.start_rusage = Some(read_rusage());
        }
    }

    fn emit_report(&mut self, now: Instant) {
        if self.reported {
            return;
        }
        self.reported = true;
        let ms = self.measure_start.unwrap_or(self.t_main);
        let elapsed_s = now.duration_since(ms).as_secs_f64().max(1e-6);
        let ru_start = self.start_rusage.unwrap_or_default();
        let ru_end = read_rusage();
        let cpu_user_s = (ru_end.user_s - ru_start.user_s).max(0.0);
        let cpu_sys_s = (ru_end.sys_s - ru_start.sys_s).max(0.0);
        let cpu_pct = 100.0 * (cpu_user_s + cpu_sys_s) / elapsed_s;
        let max_rss_mb = ru_end.max_rss_bytes as f64 / (1024.0 * 1024.0);

        let frames = self.frame_dts_ms.len();
        let fps = frames as f64 / elapsed_s;
        let (ft_avg, ft_p50, ft_p95, ft_p99) = stats(&self.frame_dts_ms);
        let (b_avg, b_p50, b_p95, _) = stats(&self.build_us);

        println!(
            "BENCH_RESULT={{\"framework\":\"{}\",\"mode\":\"{}\",\"first_build_ms\":{:.3},\"first_frame_ms\":{:.3},\"frames\":{},\"elapsed_s\":{:.3},\"fps\":{:.2},\"frame_ms_avg\":{:.3},\"frame_ms_p50\":{:.3},\"frame_ms_p95\":{:.3},\"frame_ms_p99\":{:.3},\"build_us_avg\":{:.2},\"build_us_p50\":{:.2},\"build_us_p95\":{:.2},\"cpu_user_s\":{:.4},\"cpu_sys_s\":{:.4},\"cpu_pct\":{:.2},\"max_rss_mb\":{:.2}}}",
            self.framework_name,
            self.mode_name,
            self.first_build_ms.unwrap_or(0.0),
            self.first_frame_ms.unwrap_or(0.0),
            frames,
            elapsed_s,
            fps,
            ft_avg,
            ft_p50,
            ft_p95,
            ft_p99,
            b_avg,
            b_p50,
            b_p95,
            cpu_user_s,
            cpu_sys_s,
            cpu_pct,
            max_rss_mb
        );
    }
}

fn stats(vals: &[f64]) -> (f64, f64, f64, f64) {
    if vals.is_empty() {
        return (0.0, 0.0, 0.0, 0.0);
    }
    let avg = vals.iter().sum::<f64>() / vals.len() as f64;
    let mut s = vals.to_vec();
    s.sort_unstable_by(f64::total_cmp);
    let pct = |p: f64| -> f64 {
        let idx = ((s.len() as f64 - 1.0) * p).round() as usize;
        s[idx.min(s.len() - 1)]
    };
    (avg, pct(0.50), pct(0.95), pct(0.99))
}

struct CardItem {
    name: String,
    tag: &'static str,
    value: f32,
    active: bool,
}

const TAGS: [&str; 4] = ["DSP", "EQ", "DYN", "MOD"];

fn make_cards() -> Vec<CardItem> {
    (0..200)
        .map(|i| CardItem {
            name: format!("Strip #{:03}", i + 1),
            tag: TAGS[i % 4],
            value: ((i as f32 * 0.37).sin() * 0.5 + 0.5).clamp(0.05, 0.98),
            active: i % 3 != 0,
        })
        .collect()
}

fn meter_color(v: f32) -> Rgba {
    if v >= 0.90 {
        rgb(0xef4444)
    } else if v >= 0.70 {
        rgb(0xf59e0b)
    } else {
        rgb(0x22c55e)
    }
}

struct BenchView {
    mode: Mode,
    counter: i32,
    selected_card: usize,
    frame_idx: u64,
    meters: [f32; 32],
    peaks: [f32; 32],
    cards: Vec<CardItem>,
    metrics: Arc<Mutex<BenchMetrics>>,
    done: Arc<AtomicBool>,
    t0: Instant,
    scroll_handle: ScrollHandle,
}

impl BenchView {
    fn update_dynamic_values(&mut self) {
        let t = self.t0.elapsed().as_secs_f32();
        self.frame_idx += 1;
        if self.mode == Mode::Meters {
            for i in 0..32 {
                let v = (0.5
                    + 0.45 * (t * 2.3 + i as f32 * 0.41).sin()
                        * (t * 0.7 + i as f32 * 0.19).cos().abs())
                .clamp(0.02, 0.99);
                self.meters[i] = v;
                self.peaks[i] = (self.peaks[i] - 0.004).max(v);
            }
        } else if self.mode == Mode::Stress {
            for (i, c) in self.cards.iter_mut().enumerate() {
                let v = (0.5 + 0.48 * (t * 2.1 + i as f32 * 0.23).sin()).clamp(0.02, 0.99);
                c.value = v;
                c.active = v > 0.35;
            }
        }
    }

    fn render_header(&self, cx: &mut Context<Self>) -> impl IntoElement {
        let title = "BenchApp — GPUI Kit";

        let mode_btn = |id: &'static str, label: &'static str, target: Mode| {
            let active = self.mode == target;
            let btn = Button::new(id).small().label(label);
            let btn = if active { btn.primary() } else { btn.ghost() };
            btn.on_click(cx.listener(move |this, _, _, cx| {
                this.mode = target;
                cx.notify();
            }))
        };

        div()
            .w_full()
            .h(px(48.0))
            .px(px(14.0))
            .gap(px(10.0))
            .flex()
            .flex_row()
            .items_center()
            .rounded(px(8.0))
            .bg(rgb(0x1a1e26))
            .border_1()
            .border_color(rgb(0x2a3140))
            .child(
                div()
                    .text_size(px(14.0))
                    .font_weight(FontWeight::BOLD)
                    .text_color(rgb(0xf8fafc))
                    .child(title),
            )
            .child(div().w(px(12.0)))
            .child(
                Button::new("btn-dec")
                    .small()
                    .ghost()
                    .label("-")
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.counter -= 1;
                        cx.notify();
                    })),
            )
            .child(
                div()
                    .text_size(px(12.0))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(0xe2e8f0))
                    .child(format!("Count: {}", self.counter)),
            )
            .child(
                Button::new("btn-inc")
                    .small()
                    .ghost()
                    .label("+")
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.counter += 1;
                        cx.notify();
                    })),
            )
            .child(
                Button::new("btn-rst")
                    .small()
                    .ghost()
                    .label("Reset")
                    .on_click(cx.listener(|this, _, _, cx| {
                        this.counter = 0;
                        cx.notify();
                    })),
            )
            .child(div().flex_1())
            .child(mode_btn("m-idle", "Idle", Mode::Idle))
            .child(mode_btn("m-meters", "Meters (32)", Mode::Meters))
            .child(mode_btn("m-grid", "Grid (200)", Mode::Grid))
            .child(mode_btn("m-stress", "Stress (200)", Mode::Stress))
            .child(div().w(px(8.0)))
            .child(
                div()
                    .text_size(px(12.0))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(rgb(0x94a3b8))
                    .child(format!("Frame #{}", self.frame_idx)),
            )
    }

    fn render_idle(&self) -> impl IntoElement {
        let kpis = [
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

        div()
            .flex()
            .flex_col()
            .w_full()
            .flex_1()
            .gap(px(12.0))
            .children((0..3).map(|r| {
                div()
                    .flex()
                    .flex_row()
                    .w_full()
                    .flex_1()
                    .gap(px(12.0))
                    .children((0..4).map(|c| {
                        let idx = r * 4 + c;
                        let (title, val, sub, badge) = kpis[idx];
                        let dynamic_val = if idx == 10 {
                            format!("{}", self.counter)
                        } else if idx == 11 {
                            format!("#{:03}", self.selected_card + 1)
                        } else {
                            val.to_string()
                        };
                        div()
                            .flex()
                            .flex_col()
                            .flex_1()
                            .h_full()
                            .p(px(14.0))
                            .gap(px(8.0))
                            .rounded(px(8.0))
                            .bg(rgb(0x1a1e26))
                            .border_1()
                            .border_color(rgb(0x2a3140))
                            .child(
                                div()
                                    .flex()
                                    .flex_row()
                                    .w_full()
                                    .items_center()
                                    .child(
                                        div()
                                            .text_size(px(12.0))
                                            .font_weight(FontWeight::MEDIUM)
                                            .text_color(rgb(0x94a3b8))
                                            .child(title),
                                    )
                                    .child(div().flex_1())
                                    .child(
                                        div()
                                            .px(px(6.0))
                                            .py(px(2.0))
                                            .rounded(px(4.0))
                                            .bg(rgb(0x1e293b))
                                            .text_size(px(10.0))
                                            .font_weight(FontWeight::BOLD)
                                            .text_color(rgb(0x60a5fa))
                                            .child(badge),
                                    ),
                            )
                            .child(
                                div()
                                    .text_size(px(22.0))
                                    .font_weight(FontWeight::BOLD)
                                    .text_color(rgb(0xf8fafc))
                                    .child(dynamic_val),
                            )
                            .child(
                                div()
                                    .text_size(px(11.0))
                                    .text_color(rgb(0x64748b))
                                    .child(sub),
                            )
                    }))
            }))
    }

    fn render_meters(&self) -> impl IntoElement {
        let avg = self.meters.iter().sum::<f32>() / 32.0;
        let peak = self.meters.iter().copied().fold(0.0f32, f32::max);
        let track_h = 340.0f32;

        let summary_tile = |title: &'static str, val: String| {
            div()
                .flex()
                .flex_col()
                .flex_1()
                .h_full()
                .p(px(12.0))
                .gap(px(4.0))
                .rounded(px(8.0))
                .bg(rgb(0x1a1e26))
                .border_1()
                .border_color(rgb(0x2a3140))
                .child(
                    div()
                        .text_size(px(11.0))
                        .font_weight(FontWeight::MEDIUM)
                        .text_color(rgb(0x94a3b8))
                        .child(title),
                )
                .child(
                    div()
                        .text_size(px(18.0))
                        .font_weight(FontWeight::BOLD)
                        .text_color(rgb(0xf8fafc))
                        .child(val),
                )
        };

        let summary = div()
            .flex()
            .flex_row()
            .w_full()
            .h(px(74.0))
            .gap(px(12.0))
            .child(summary_tile("Average Level", format!("{:.1}%", avg * 100.0)))
            .child(summary_tile("Peak Level", format!("{:.1}%", peak * 100.0)))
            .child(summary_tile("Channels", "32 Active".to_string()))
            .child(summary_tile("Counter", format!("{}", self.counter)));

        let strips = div()
            .flex()
            .flex_row()
            .w_full()
            .flex_1()
            .p(px(16.0))
            .gap(px(6.0))
            .rounded(px(8.0))
            .bg(rgb(0x1a1e26))
            .border_1()
            .border_color(rgb(0x2a3140))
            .justify_between()
            .items_center()
            .children((0..32).map(|i| {
                let lvl = self.meters[i];
                let pk = self.peaks[i];
                let bar_h = (lvl * track_h).max(2.0);
                let peak_y = ((1.0 - pk) * (track_h - 4.0)).clamp(0.0, track_h - 4.0);
                let db = 20.0 * lvl.max(0.001).log10();

                let track = div()
                    .relative()
                    .w(px(20.0))
                    .h(px(track_h))
                    .rounded(px(4.0))
                    .bg(rgb(0x0d1015))
                    .border_1()
                    .border_color(rgb(0x1f2633))
                    .child(
                        div()
                            .absolute()
                            .left(px(0.0))
                            .top(px(track_h - bar_h))
                            .w(px(20.0))
                            .h(px(bar_h))
                            .rounded(px(3.0))
                            .bg(meter_color(lvl)),
                    )
                    .child(
                        div()
                            .absolute()
                            .left(px(0.0))
                            .top(px(peak_y))
                            .w(px(20.0))
                            .h(px(3.0))
                            .bg(rgb(0xf8fafc)),
                    );

                div()
                    .flex()
                    .flex_col()
                    .w(px(24.0))
                    .gap(px(6.0))
                    .items_center()
                    .child(
                        div()
                            .text_size(px(9.0))
                            .font_weight(FontWeight::MEDIUM)
                            .text_color(rgb(0x94a3b8))
                            .child(format!("{:+.0}", db)),
                    )
                    .child(track)
                    .child(
                        div()
                            .text_size(px(10.0))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(0x64748b))
                            .child(format!("{:02}", i + 1)),
                    )
            }));

        div()
            .flex()
            .flex_col()
            .w_full()
            .flex_1()
            .gap(px(12.0))
            .child(summary)
            .child(strips)
    }

    fn render_cards(&self, cx: &mut Context<Self>) -> impl IntoElement {
        div()
            .id("card-scroll")
            .w_full()
            .flex_1()
            .overflow_y_scroll()
            .track_scroll(&self.scroll_handle)
            .child(
                div()
                    .flex()
                    .flex_col()
                    .w_full()
                    .gap(px(8.0))
                    .children((0..50).map(|r| {
                        div()
                            .flex()
                            .flex_row()
                            .w_full()
                            .gap(px(8.0))
                            .children((0..4).map(|c| {
                                let idx = r * 4 + c;
                                let item = &self.cards[idx];
                                let selected = self.selected_card == idx;
                                let bar_w = (item.value * 195.0).max(4.0);
                                let db = 20.0 * item.value.max(0.001).log10();

                                div()
                                    .id(("card", idx))
                                    .flex()
                                    .flex_col()
                                    .flex_1()
                                    .h(px(76.0))
                                    .p(px(10.0))
                                    .gap(px(6.0))
                                    .rounded(px(6.0))
                                    .bg(if selected {
                                        rgb(0x1e293b)
                                    } else {
                                        rgb(0x1a1e26)
                                    })
                                    .border_1()
                                    .border_color(if selected {
                                        rgb(0x3b82f6)
                                    } else {
                                        rgb(0x2a3140)
                                    })
                                    .on_click(cx.listener(move |this, _, _, cx| {
                                        this.selected_card = idx;
                                        cx.notify();
                                    }))
                                    .child(
                                        div()
                                            .flex()
                                            .flex_row()
                                            .w_full()
                                            .gap(px(6.0))
                                            .items_center()
                                            .child(
                                                div()
                                                    .w(px(8.0))
                                                    .h(px(8.0))
                                                    .rounded(px(4.0))
                                                    .bg(if item.active {
                                                        rgb(0x22c55e)
                                                    } else {
                                                        rgb(0x475569)
                                                    }),
                                            )
                                            .child(
                                                div()
                                                    .text_size(px(12.0))
                                                    .font_weight(FontWeight::SEMIBOLD)
                                                    .text_color(rgb(0xf1f5f9))
                                                    .child(item.name.clone()),
                                            )
                                            .child(div().flex_1())
                                            .child(
                                                div()
                                                    .px(px(5.0))
                                                    .py(px(1.0))
                                                    .rounded(px(3.0))
                                                    .bg(rgb(0x242a36))
                                                    .text_size(px(9.0))
                                                    .font_weight(FontWeight::BOLD)
                                                    .text_color(rgb(0x93c5fd))
                                                    .child(item.tag),
                                            ),
                                    )
                                    .child(
                                        div()
                                            .w_full()
                                            .h(px(6.0))
                                            .rounded(px(3.0))
                                            .bg(rgb(0x0d1015))
                                            .child(
                                                div()
                                                    .w(px(bar_w))
                                                    .h(px(6.0))
                                                    .rounded(px(3.0))
                                                    .bg(meter_color(item.value)),
                                            ),
                                    )
                                    .child(
                                        div()
                                            .text_size(px(10.0))
                                            .font_weight(FontWeight::MEDIUM)
                                            .text_color(rgb(0x94a3b8))
                                            .child(format!(
                                                "{:5.1}%   {:+5.1} dB",
                                                item.value * 100.0,
                                                db
                                            )),
                                    )
                            }))
                    })),
            )
    }
}

impl Render for BenchView {
    fn render(&mut self, window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let t_start = Instant::now();
        let header = self.render_header(cx);
        let root = div()
            .flex()
            .flex_col()
            .size_full()
            .p(px(16.0))
            .gap(px(12.0))
            .bg(rgb(0x111318))
            .child(header);
        let root = match self.mode {
            Mode::Idle => root.child(self.render_idle()),
            Mode::Meters => root.child(self.render_meters()),
            Mode::Grid | Mode::Stress => root.child(self.render_cards(cx)),
        };

        let us = t_start.elapsed().as_secs_f64() * 1e6;
        if let Ok(mut m) = self.metrics.lock() {
            m.record_build(us);
        }

        // Schedule post-render callback:
        // - Always once for first frame (to record first_frame_ms)
        // - Continuously when in animated mode (Meters / Stress)
        let is_first = self
            .metrics
            .lock()
            .map(|m| m.first_frame_ms.is_none())
            .unwrap_or(false);
        let animated = self.mode.is_animated();
        if (is_first || animated) && !self.done.load(Ordering::Relaxed) {
            let entity = cx.entity().clone();
            let metrics = self.metrics.clone();
            let done = self.done.clone();
            window.on_next_frame(move |_, cx| {
                let finished = metrics
                    .lock()
                    .map(|mut m| m.record_frame())
                    .unwrap_or(false);
                if finished {
                    done.store(true, Ordering::Relaxed);
                    cx.quit();
                } else if animated {
                    entity.update(cx, |this, cx| {
                        this.update_dynamic_values();
                        cx.notify();
                    });
                }
            });
        }

        root
    }
}

fn main() {
    let t_main = Instant::now();
    let cfg = parse_config();
    let metrics = Arc::new(Mutex::new(BenchMetrics::new(t_main, &cfg)));
    let done = Arc::new(AtomicBool::new(false));
    let mode = cfg.mode;
    let duration_s = cfg.duration_s;
    let warmup_s = cfg.warmup_s;

    gpui_kit::application()
        .with_assets(gpui_kit::assets::Assets)
        .run(move |cx| {
            gpui_kit::init(cx);
            cx.activate(true);

            let bounds = Bounds::centered(None, size(px(1000.0), px(700.0)), cx);
            let options = WindowOptions {
                window_bounds: Some(WindowBounds::Windowed(bounds)),
                titlebar: Some(TitlebarOptions {
                    title: Some("BenchApp — GPUI Kit".into()),
                    ..Default::default()
                }),
                ..Default::default()
            };

            let metrics_view = metrics.clone();
            let done_view = done.clone();
            gpui_kit::open_window(options, cx, move |_, cx| {
                cx.new(|_| BenchView {
                    mode,
                    counter: 0,
                    selected_card: 0,
                    frame_idx: 0,
                    meters: [0.35; 32],
                    peaks: [0.35; 32],
                    cards: make_cards(),
                    metrics: metrics_view,
                    done: done_view,
                    t0: t_main,
                    scroll_handle: ScrollHandle::new(),
                })
            })
            .detach_and_log_err(cx);

            // In non-animated timed modes (Idle / Grid), sleep without waking frames!
            if !mode.is_animated() {
                if let Some(dur) = duration_s {
                    let metrics_timer = metrics.clone();
                    let done_timer = done.clone();
                    cx.spawn(async move |cx| {
                        cx.background_executor()
                            .timer(Duration::from_secs_f64(warmup_s))
                            .await;
                        if let Ok(mut m) = metrics_timer.lock() {
                            m.start_idle_measure();
                        }
                        cx.background_executor()
                            .timer(Duration::from_secs_f64(dur))
                            .await;
                        if let Ok(mut m) = metrics_timer.lock() {
                            m.emit_report(Instant::now());
                        }
                        done_timer.store(true, Ordering::Relaxed);
                        cx.update(|cx| cx.quit());
                    })
                    .detach();
                }
            }
        });
}
