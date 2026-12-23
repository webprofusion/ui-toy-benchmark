use rune::{
    App, AppSpec, Color, Cx, El, Live, LiveText, ScrollSpec, TextStyle, Tx, col, el, row, text,
};
use std::sync::{
    Arc, Mutex, OnceLock,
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
    use_live: bool,
}

fn parse_config() -> Config {
    let mut mode = Mode::Meters;
    let mut duration_s = None;
    let mut warmup_s = 1.0;
    let mut use_live = false;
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
        } else if arg == "--live" {
            use_live = true;
        }
    }
    Config {
        mode,
        duration_s,
        warmup_s,
        use_live,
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
            framework_name: if cfg.use_live {
                "rune-live".to_string()
            } else {
                "rune".to_string()
            },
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

struct State {
    mode: Mode,
    use_live: bool,
    counter: i32,
    selected_card: usize,
    frame_idx: u64,
    phase: f32,
    meters: [f32; 32],
    peaks: [f32; 32],
    cards: Vec<CardItem>,
    // Live bindings for optional --live mode on meters
    live_meter_scale: [Live<f32>; 32],
    live_meter_db: [LiveText; 32],
    live_status: LiveText,
    metrics: Arc<Mutex<BenchMetrics>>,
    done: Arc<AtomicBool>,
    t0: Instant,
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

fn update_dynamic_values(s: &mut State, t: f32) {
    s.phase = t;
    s.frame_idx += 1;
    if s.mode == Mode::Meters {
        for i in 0..32 {
            let v = (0.5
                + 0.45 * (t * 2.3 + i as f32 * 0.41).sin()
                    * (t * 0.7 + i as f32 * 0.19).cos().abs())
            .clamp(0.02, 0.99);
            s.meters[i] = v;
            s.peaks[i] = (s.peaks[i] - 0.004).max(v);
            if s.use_live {
                s.live_meter_scale[i].set(v);
                let db = 20.0 * v.max(0.001).log10();
                s.live_meter_db[i].set(format!("{:+.1}", db));
            }
        }
        if s.use_live {
            s.live_status.set(format!("Frame #{}", s.frame_idx));
        }
    } else if s.mode == Mode::Stress {
        for (i, c) in s.cards.iter_mut().enumerate() {
            let v = (0.5 + 0.48 * (t * 2.1 + i as f32 * 0.23).sin()).clamp(0.02, 0.99);
            c.value = v;
            c.active = v > 0.35;
        }
    }
}

fn c_hex(hex: u32) -> Color {
    let r = ((hex >> 16) & 0xff) as f32 / 255.0;
    let g = ((hex >> 8) & 0xff) as f32 / 255.0;
    let b = (hex & 0xff) as f32 / 255.0;
    Color { r, g, b, a: 1.0 }
}

fn meter_color(v: f32) -> Color {
    if v >= 0.90 {
        c_hex(0xef4444)
    } else if v >= 0.70 {
        c_hex(0xf59e0b)
    } else {
        c_hex(0x22c55e)
    }
}

fn pill_btn(
    key: &'static str,
    label: &'static str,
    active: bool,
    on_press: impl Fn(&mut State) + 'static,
) -> El {
    el().key(key)
        .h(28.0)
        .px(10.0)
        .radius(6.0)
        .fill(if active {
            c_hex(0x3b82f6)
        } else {
            c_hex(0x242a36)
        })
        .border(
            1.0,
            if active {
                c_hex(0x60a5fa)
            } else {
                c_hex(0x333c4d)
            },
        )
        .center()
        .on_press(on_press)
        .child(
            text(label)
                .font(TextStyle::new(12.0, 600.0))
                .color(c_hex(0xf1f5f9)),
        )
}

fn view_header(s: &State) -> El {
    let status_el = if s.use_live && s.mode == Mode::Meters {
        text("Frame #0")
            .key("status-txt")
            .font(TextStyle::new(12.0, 500.0).features("'tnum' 1"))
            .color(c_hex(0x94a3b8))
            .live_text(&s.live_status)
    } else {
        text(format!("Frame #{}", s.frame_idx))
            .key("status-txt")
            .font(TextStyle::new(12.0, 500.0).features("'tnum' 1"))
            .color(c_hex(0x94a3b8))
    };

    row()
        .key("header")
        .w_full()
        .h(48.0)
        .px(14.0)
        .gap(10.0)
        .items_center()
        .radius(8.0)
        .fill(c_hex(0x1a1e26))
        .border(1.0, c_hex(0x2a3140))
        .child(
            text(if s.use_live {
                "BenchApp — Rune (Live)"
            } else {
                "BenchApp — Rune"
            })
            .font(TextStyle::new(14.0, 700.0))
            .color(c_hex(0xf8fafc)),
        )
        .child(el().w(12.0).h(1.0))
        .child(pill_btn("btn-dec", "-", false, |st| st.counter -= 1))
        .child(
            text(format!("Count: {}", s.counter))
                .key("counter-txt")
                .font(TextStyle::new(12.0, 600.0).features("'tnum' 1"))
                .color(c_hex(0xe2e8f0)),
        )
        .child(pill_btn("btn-inc", "+", false, |st| st.counter += 1))
        .child(pill_btn("btn-rst", "Reset", false, |st| st.counter = 0))
        .child(el().grow(1.0))
        .child(pill_btn("m-idle", "Idle", s.mode == Mode::Idle, |st| {
            st.mode = Mode::Idle
        }))
        .child(pill_btn(
            "m-meters",
            "Meters (32)",
            s.mode == Mode::Meters,
            |st| st.mode = Mode::Meters,
        ))
        .child(pill_btn("m-grid", "Grid (200)", s.mode == Mode::Grid, |st| {
            st.mode = Mode::Grid
        }))
        .child(pill_btn(
            "m-stress",
            "Stress (200)",
            s.mode == Mode::Stress,
            |st| st.mode = Mode::Stress,
        ))
        .child(el().w(8.0).h(1.0))
        .child(status_el)
}

fn view_idle(s: &State) -> El {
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
    let mut grid = col().key("idle-grid").w_full().grow(1.0).gap(12.0);
    for r in 0..3 {
        let mut line = row().key(format!("idle-r-{r}")).w_full().grow(1.0).gap(12.0);
        for c in 0..4 {
            let idx = r * 4 + c;
            let (title, val, sub, badge) = kpis[idx];
            let dynamic_val = if idx == 10 {
                format!("{}", s.counter)
            } else if idx == 11 {
                format!("#{:03}", s.selected_card + 1)
            } else {
                val.to_string()
            };
            let card = col()
                .key(format!("kpi-{idx}"))
                .grow(1.0)
                .h_full()
                .padding(14.0)
                .gap(8.0)
                .radius(8.0)
                .fill(c_hex(0x1a1e26))
                .border(1.0, c_hex(0x2a3140))
                .child(
                    row()
                        .w_full()
                        .items_center()
                        .child(
                            text(title)
                                .font(TextStyle::new(12.0, 500.0))
                                .color(c_hex(0x94a3b8)),
                        )
                        .child(el().grow(1.0))
                        .child(
                            el().px(6.0)
                                .py(2.0)
                                .radius(4.0)
                                .fill(c_hex(0x1e293b))
                                .child(
                                    text(badge)
                                        .font(TextStyle::new(10.0, 700.0))
                                        .color(c_hex(0x60a5fa)),
                                ),
                        ),
                )
                .child(
                    text(dynamic_val)
                        .font(TextStyle::new(22.0, 700.0).features("'tnum' 1"))
                        .color(c_hex(0xf8fafc)),
                )
                .child(
                    text(sub)
                        .font(TextStyle::new(11.0, 400.0))
                        .color(c_hex(0x64748b)),
                );
            line = line.child(card);
        }
        grid = grid.child(line);
    }
    grid
}

fn view_meters(s: &State) -> El {
    let avg = s.meters.iter().sum::<f32>() / 32.0;
    let peak = s.meters.iter().copied().fold(0.0f32, f32::max);
    let summary = row()
        .key("meter-summary")
        .w_full()
        .h(74.0)
        .gap(12.0)
        .child(summary_tile("m-avg", "Average Level", format!("{:.1}%", avg * 100.0)))
        .child(summary_tile("m-pk", "Peak Level", format!("{:.1}%", peak * 100.0)))
        .child(summary_tile("m-ch", "Channels", "32 Active".to_string()))
        .child(summary_tile("m-cnt", "Counter", format!("{}", s.counter)));

    let mut strips = row()
        .key("meter-strips")
        .w_full()
        .grow(1.0)
        .padding(16.0)
        .gap(6.0)
        .radius(8.0)
        .fill(c_hex(0x1a1e26))
        .border(1.0, c_hex(0x2a3140))
        .justify_between()
        .items_center();

    let track_h = 340.0f32;
    for i in 0..32 {
        let lvl = s.meters[i];
        let pk = s.peaks[i];
        let bar_h = (lvl * track_h).max(2.0);
        let peak_y = ((1.0 - pk) * (track_h - 4.0)).clamp(0.0, track_h - 4.0);
        let db = 20.0 * lvl.max(0.001).log10();

        let fill_el = if s.use_live {
            el().key(format!("mfill-{i}"))
                .w(20.0)
                .h(track_h)
                .radius(3.0)
                .fill(c_hex(0x22c55e))
                .origin(0.5, 1.0)
                .live_h_frac(&s.live_meter_scale[i])
        } else {
            el().key(format!("mfill-{i}"))
                .absolute(0.0, track_h - bar_h)
                .size(20.0, bar_h)
                .radius(3.0)
                .fill(meter_color(lvl))
        };

        let mut track = el()
            .key(format!("mtrack-{i}"))
            .size(20.0, track_h)
            .radius(4.0)
            .fill(c_hex(0x0d1015))
            .border(1.0, c_hex(0x1f2633))
            .child(fill_el);

        if !s.use_live {
            track = track.child(
                el().key(format!("mpk-{i}"))
                    .absolute(0.0, peak_y)
                    .size(20.0, 3.0)
                    .fill(c_hex(0xf8fafc)),
            );
        }

        let db_el = if s.use_live {
            text("-6.0")
                .key(format!("mdb-{i}"))
                .font(TextStyle::new(9.0, 500.0).features("'tnum' 1"))
                .color(c_hex(0x94a3b8))
                .live_text(&s.live_meter_db[i])
        } else {
            text(format!("{:+.0}", db))
                .key(format!("mdb-{i}"))
                .font(TextStyle::new(9.0, 500.0).features("'tnum' 1"))
                .color(c_hex(0x94a3b8))
        };

        let strip = col()
            .key(format!("mcol-{i}"))
            .w(24.0)
            .gap(6.0)
            .items_center()
            .child(db_el)
            .child(track)
            .child(
                text(format!("{:02}", i + 1))
                    .font(TextStyle::new(10.0, 600.0).features("'tnum' 1"))
                    .color(c_hex(0x64748b)),
            );
        strips = strips.child(strip);
    }

    col()
        .key("meters-body")
        .w_full()
        .grow(1.0)
        .gap(12.0)
        .child(summary)
        .child(strips)
}

fn summary_tile(key: &'static str, title: &'static str, val: String) -> El {
    col()
        .key(key)
        .grow(1.0)
        .h_full()
        .padding(12.0)
        .gap(4.0)
        .radius(8.0)
        .fill(c_hex(0x1a1e26))
        .border(1.0, c_hex(0x2a3140))
        .child(
            text(title)
                .font(TextStyle::new(11.0, 500.0))
                .color(c_hex(0x94a3b8)),
        )
        .child(
            text(val)
                .font(TextStyle::new(18.0, 700.0).features("'tnum' 1"))
                .color(c_hex(0xf8fafc)),
        )
}

fn view_cards(s: &State) -> El {
    let mut rows = col().key("card-rows").w_full().gap(8.0);
    for r in 0..50 {
        let mut line = row().key(format!("crow-{r}")).w_full().gap(8.0);
        for c in 0..4 {
            let idx = r * 4 + c;
            let item = &s.cards[idx];
            let selected = s.selected_card == idx;
            let bar_w = (item.value * 195.0).max(4.0);
            let db = 20.0 * item.value.max(0.001).log10();

            let card = col()
                .key(format!("card-{idx}"))
                .grow(1.0)
                .h(76.0)
                .padding(10.0)
                .gap(6.0)
                .radius(6.0)
                .fill(if selected {
                    c_hex(0x1e293b)
                } else {
                    c_hex(0x1a1e26)
                })
                .border(
                    1.0,
                    if selected {
                        c_hex(0x3b82f6)
                    } else {
                        c_hex(0x2a3140)
                    },
                )
                .on_press(move |st: &mut State| st.selected_card = idx)
                .child(
                    row()
                        .w_full()
                        .gap(6.0)
                        .items_center()
                        .child(
                            el().size(8.0, 8.0).radius(4.0).fill(if item.active {
                                c_hex(0x22c55e)
                            } else {
                                c_hex(0x475569)
                            }),
                        )
                        .child(
                            text(item.name.as_str())
                                .font(TextStyle::new(12.0, 600.0))
                                .color(c_hex(0xf1f5f9)),
                        )
                        .child(el().grow(1.0))
                        .child(
                            el().px(5.0)
                                .py(1.0)
                                .radius(3.0)
                                .fill(c_hex(0x242a36))
                                .child(
                                    text(item.tag)
                                        .font(TextStyle::new(9.0, 700.0))
                                        .color(c_hex(0x93c5fd)),
                                ),
                        ),
                )
                .child(
                    el().w_full()
                        .h(6.0)
                        .radius(3.0)
                        .fill(c_hex(0x0d1015))
                        .child(
                            el().size(bar_w, 6.0)
                                .radius(3.0)
                                .fill(meter_color(item.value)),
                        ),
                )
                .child(
                    text(format!("{:5.1}%   {:+5.1} dB", item.value * 100.0, db))
                        .font(TextStyle::new(10.0, 500.0).features("'tnum' 1"))
                        .color(c_hex(0x94a3b8)),
                );
            line = line.child(card);
        }
        rows = rows.child(line);
    }

    el().key("card-scroll")
        .w_full()
        .grow(1.0)
        .min_h(0.0)
        .scroll(ScrollSpec::default())
        .child(rows)
}

fn view(s: &State, _: &mut Cx<State>) -> El {
    let t_start = Instant::now();
    let body = match s.mode {
        Mode::Idle => view_idle(s),
        Mode::Meters => view_meters(s),
        Mode::Grid | Mode::Stress => view_cards(s),
    };
    let root = col()
        .key("root")
        .w_full()
        .h_full()
        .padding(16.0)
        .gap(12.0)
        .fill(c_hex(0x111318))
        .child(view_header(s))
        .child(body);
    let us = t_start.elapsed().as_secs_f64() * 1e6;
    if let Ok(mut m) = s.metrics.lock() {
        m.record_build(us);
    }
    root
}

fn poll(s: &mut State, _t: f64, tx: &mut Tx) -> bool {
    if s.done.load(Ordering::Relaxed) {
        tx.quit();
        return false;
    }
    if !s.mode.is_animated() {
        // In non-animated modes, wake exactly twice: at warmup_s and at warmup_s + duration_s (zero idle polling).
        let now = Instant::now();
        if let Ok(mut m) = s.metrics.lock() {
            if let Some(dur) = m.duration_s {
                let since_start = now.duration_since(m.t_main).as_secs_f64();
                if since_start < m.warmup_s {
                    tx.wake_after(Duration::from_secs_f64((m.warmup_s - since_start).max(0.005)));
                    return false;
                }
                if m.measure_start.is_none() {
                    m.measure_start = Some(now);
                    m.start_rusage = Some(read_rusage());
                    tx.wake_after(Duration::from_secs_f64(dur));
                    return false;
                }
                if let Some(ms) = m.measure_start {
                    let rem = dur - now.duration_since(ms).as_secs_f64();
                    if rem <= 0.002 {
                        m.emit_report(now);
                        s.done.store(true, Ordering::Relaxed);
                        tx.quit();
                        return false;
                    }
                    tx.wake_after(Duration::from_secs_f64(rem));
                }
            }
        }
        return false;
    }

    let elapsed = s.t0.elapsed().as_secs_f32();
    update_dynamic_values(s, elapsed);
    tx.instant();
    if s.use_live && s.mode == Mode::Meters {
        tx.live_only();
        // Re-schedule next animation frame at display cadence
        tx.wake_after(Duration::from_millis(1));
        false
    } else {
        // Schedule next frame right away; Rune paces to VSync
        tx.wake_after(Duration::from_millis(1));
        true
    }
}

struct InitContext {
    mode: Mode,
    use_live: bool,
    metrics: Arc<Mutex<BenchMetrics>>,
    done: Arc<AtomicBool>,
    t0: Instant,
}

static INIT_CTX: OnceLock<InitContext> = OnceLock::new();

fn init_state() -> State {
    let ctx = INIT_CTX.get().expect("INIT_CTX initialized");
    State {
        mode: ctx.mode,
        use_live: ctx.use_live,
        counter: 0,
        selected_card: 0,
        frame_idx: 0,
        phase: 0.0,
        meters: [0.35; 32],
        peaks: [0.35; 32],
        cards: make_cards(),
        live_meter_scale: std::array::from_fn(|_| Live::new(0.35)),
        live_meter_db: std::array::from_fn(|_| LiveText::new("-9.1")),
        live_status: LiveText::new("Frame #0"),
        metrics: ctx.metrics.clone(),
        done: ctx.done.clone(),
        t0: ctx.t0,
    }
}

fn main() {
    let t_main = Instant::now();
    let cfg = parse_config();
    let metrics = Arc::new(Mutex::new(BenchMetrics::new(t_main, &cfg)));
    let done = Arc::new(AtomicBool::new(false));

    let _ = INIT_CTX.set(InitContext {
        mode: cfg.mode,
        use_live: cfg.use_live,
        metrics: metrics.clone(),
        done: done.clone(),
        t0: t_main,
    });

    let spec = AppSpec::<State> {
        poll: Some(poll),
        setup: Some(|s: &mut State, wake: rune::Waker| {
            // Kick the poll loop once right after startup so animated/timed benchmarks start immediately
            if s.mode.is_animated() || s.metrics.lock().ok().and_then(|m| m.duration_s).is_some() {
                wake();
            }
        }),
        ..AppSpec::new("BenchApp — Rune", (1000.0, 700.0), init_state, view)
    };

    let metrics_cb = metrics.clone();
    let done_cb = done.clone();
    App::new(spec)
        .on_frame_encoded(move |fe| {
            if matches!(fe.outcome(), rune::FrameOutcome::Drawn) {
                if let Ok(mut m) = metrics_cb.lock() {
                    if m.record_frame() {
                        done_cb.store(true, Ordering::Relaxed);
                    }
                }
            }
        })
        .run();
}
