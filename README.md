# UI Toy Benchmark: Rust Rune vs Rust GPUI Kit vs C# AwAUI (.NET 11) vs Blood

A small, self-contained, apples-to-apples desktop UI benchmark comparing four GPU-accelerated cross-platform UI frameworks implementing the exact same interactive 1000×700 desktop application:

- **[Rune](https://github.com/anomalyco/rune)** (`bench-rune/`, Rust — `wgpu` backend + Windfoil/Parley text)
- **[GPUI Kit](https://gpui-kit.com)** (`bench-gpui/`, Rust — `gpui-kit` / `gpui` native renderer + `gpui-component`)
- **[AwAUI](https://awaui.com)** (`bench-awaui/`, C# / .NET 11 — pure C# code-first `Component.Build()`, measured under **both NativeAOT and JIT**)
- **[Blood](https://blood-lang.org/)** (`bench-blood/`, Blood — its first-party `ui` package, Direct3D 12 + DirectWrite on Windows). Windows only here: Blood has no Intel macOS build. Blood describes itself as early pre-alpha, and its Windows support as experimental.

There are two sets of results, and they are **not comparable with each other**: the machines, operating systems and framework versions all differ.

| Results | Frameworks | Versions |
|---|---|---|
| [Windows](#windows-results), December 2026 | All four | Latest at the time |
| [macOS](#macos-results) | Rune, GPUI Kit, AwAUI | Older (listed below) |

---

## Identical App & Workloads

Each implementation renders the same 1000×700 dark UI (`#111318` canvas, `#1a1e26` cards, `#2a3140` borders) with a top header bar (interactive `-`/`+`/`Reset` counter, 4 mode switchers, frame counter) and 4 benchmark modes selectable via `--mode=<mode>`:

1. **`idle`** — 12 static KPI cards (3×4 grid), zero background timers or frame wakes. Measures idle CPU and baseline memory footprint.
2. **`grid`** — 200 static scrollable clickable cards (4×50 grid) with status dots, badges, progress bars, and formatted numeric labels.
3. **`meters`** — 4 summary KPI tiles + 32 live-animated vertical level meters with peak-hold markers and dB readouts updating every VSync frame.
   - Tested both with **standard full-tree rebuild** (`view()` / `render()` / `Build()`) and, where supported, with **zero-rebuild live bindings** (`--live`: Rune's `Live<f32>` + `LiveText` and AwAUI's `Element.SetVisualOverride(in VisualProps)` + `Text.BindFormatted<T>`). Blood's equivalent, `apply_live`, updates boxes but not text, so it does less work than the others and is reported separately.
4. **`stress`** — The 200-card scrollable grid with **all 200 cards** updating their value bar, active indicator, and formatted percentage/dB string on every frame.

---

## Windows Results

### Environment

- **Machine:** AMD Ryzen 7 8845HS (8C/16T), 31 GB RAM, Radeon 780M (driver 32.0.31021.5001), 60 Hz display at 175% scaling, so the 1000×700 window is 1750×1225 physical pixels
- **OS:** Windows 11 Pro 10.0.26300 (`x86_64`)
- **Toolchains:** `rustc 1.100.1`, `.NET SDK 11.0.101`, Blood `0.0.19` with LLVM `23.1.7`, MSVC 14.29
- **Framework versions:**
  - `rune` @ `anomalyco/rune` rev `080b6271e3f0d3e15b2d7c0a718265217a6a8084` (`dev`, 22 Dec 2026)
  - `gpui-kit` `1.1.0`
  - `AwAUI.Desktop.Windows` `0.3.10`
  - Blood `ui` @ `anomalyco/blood` rev `0121ca79f9917b5666866230dedfb3e1eadce3dd` (`dev`, 23 Dec 2026), built with the released 0.0.19 compiler. The release's own `ui` package has a CPU problem on Windows that `dev` fixes; [see below](#blood-before-and-after-the-vsync-fix).
- **Methodology:** Same workloads, trial counts, warmups and durations as on macOS. Trials are interleaved across frameworks. Each one starts only when the PC is quiet, and is rerun if other programs used more than 10% of the CPU (20% for the one-second startup trials, because launching an app causes some system load itself) or, in animated modes, if the window lost focus. CPU time comes from `GetProcessTimes`, whose 15.6 ms resolution makes 0.39% the smallest non-zero reading. Raw per-trial data is in [`results/windows-x86_64-ryzen7-8845HS/`](results/windows-x86_64-ryzen7-8845HS/).

### 1. Build & Binary Metrics (release builds, warm package cache)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood |
|---|---:|---:|---:|---:|---:|
| Packages locked | 78 crates | 800 crates | 20 NuGet pkgs | 20 NuGet pkgs | **7 Blood pkgs** |
| Clean release build | 4m 48s | 3m 37s | 13.6s | **3.7s** | 8.1s |
| Incremental release rebuild (median) | 10.4s | 3.5s | 8.8s | **0.55s** | 2.3s |
| Binary size | 46.00 MiB | 17.00 MiB | 10.29 MiB | 5.52 MiB* (24 files) | **1.25 MiB** |
| Source LOC | 907 | 903 | 962 | 962 | **589** |

> \* Also requires the .NET 11 runtime. Build times are single clean builds, not medians. Other programs were using roughly 6–30% of the CPU during these builds (for AwAUI that includes .NET's own build servers), so treat the times as approximate. Blood's figures use a prebuilt standard library, as a normal toolchain install would.

### 2. Startup Latency (5-trial median, `idle` mode)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood |
|---|---:|---:|---:|---:|---:|
| `main()` → first `view()`/`render()`/`Build()`/`draw()` | **14.8 ms** | 217.7 ms | 18.5 ms | 219.6 ms | 187.7 ms |
| `main()` → first frame | **52.8 ms** | 228.1 ms | 97.3 ms | 557.4 ms | 201.0 ms |

> The clock starts in each app's `main()`, so process and runtime loading is not included. That flatters AwAUI JIT the most.

### 3. Steady-State Runtime Performance & Resources (3-trial median, 4.0s window)

CPU is a percentage of one core.

| Workload | Framework | FPS | Frame p50 / p95 / p99 | Tree Build p50 | Process CPU% | Working set | Private working set |
|---|---|---:|---|---:|---:|---:|---:|
| **`idle`** (12 KPI cards) | **Rune** | 0.00 | — | 0 µs | 0.00% | 130.8 MB | 82.6 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.00% | 66.3 MB | 30.8 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **59.3 MB** | **26.3 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.00% | 93.2 MB | 36.7 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 108.0 MB | 78.7 MB |
| **`grid`** (200 static cards) | **Rune** | 0.00 | — | 0 µs | 0.00% | 134.3 MB | 85.6 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.39% | 76.5 MB | 41.2 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **65.6 MB** | **32.4 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.39% | 99.1 MB | 42.3 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 110.4 MB | 81.2 MB |
| **`meters`** (32 live meters, full rebuild) | **Rune** | 60.00 | 16.66 / 17.73 / 18.45 ms | 83.8 µs | 39.45% | 133.5 MB | 84.9 MB |
| | **GPUI Kit** | 59.99 | 16.62 / 17.70 / 18.26 ms | 221.6 µs | 14.06% | **67.3 MB** | **31.9 MB** |
| | **AwAUI NativeAOT** | 59.18 | 17.00 / 18.00 / 26.07 ms | 83.1 µs | **13.25%** | 74.5 MB | 41.2 MB |
| | **AwAUI JIT** | 59.30 | 16.98 / 18.02 / 27.83 ms | 70.4 µs | 35.54% | 129.8 MB | 66.7 MB |
| | **Blood** | 59.99 | **16.62 / 17.37 / 17.68 ms** | **46.3 µs** | 24.60% | 112.2 MB | 82.8 MB |
| **`meters` zero-rebuild fast path** | **Rune (`Live<T>` + `LiveText`)** | 59.99 | 16.66 / 17.77 / 18.26 ms | 0.0 µs | 38.67% | 154.3 MB | 105.2 MB |
| | **AwAUI NativeAOT (`SetVisualOverride` + `BindFormatted`)** | 58.72 | 17.01 / 17.65 / 18.05 ms | 0.0 µs | **8.56%** | **65.8 MB** | **32.5 MB** |
| | **AwAUI JIT (`SetVisualOverride` + `BindFormatted`)** | 58.73 | **17.01 / 17.54 / 17.82 ms** | 0.0 µs | 9.75% | 111.3 MB | 50.6 MB |
| | **Blood (`apply_live`, boxes only)†** | 60.00 | 16.62 / 17.35 / 17.92 ms | 0.0 µs | 23.04% | 111.7 MB | 82.3 MB |
| **`stress`** (200 live cards updating every frame) | **Rune** | 60.00 | 16.65 / 18.68 / 19.15 ms | 428.2 µs | 56.61% | 139.5 MB | 91.0 MB |
| | **GPUI Kit** | 59.99 | **16.66 / 17.79 / 18.30 ms** | 1,345.6 µs | 77.32% | **78.7 MB** | **43.4 MB** |
| | **AwAUI NativeAOT** | 63.55‡ | 16.45 / 23.57 / 29.25 ms | 280.5 µs | **16.74%** | 86.7 MB | 53.2 MB |
| | **AwAUI JIT** | 61.86‡ | 16.50 / 24.49 / 34.17 ms | **228.2 µs** | 58.85% | 138.1 MB | 74.9 MB |
| | **Blood** | 60.00 | 16.65 / 17.73 / 18.56 ms | 267.6 µs | 34.76% | 115.8 MB | 86.4 MB |

> † Blood's meter bars move but its dB labels and counters stay still, so this row does less work than the others and is left out of the bold comparisons.
>
> ‡ Above the display's 60 Hz refresh rate, with less even frame times: these frames are not paced strictly to VSync, so this is not a win.

### Blood before and after the VSync fix

While adding Blood we found that its UI thread used a full core whenever it animated, because it waited for VSync inside `Present`. We reported this as [anomalyco/blood#1405](https://github.com/anomalyco/blood/issues/1405), and it was fixed in [anomalyco/blood#1449](https://github.com/anomalyco/blood/pull/1449), after 0.0.19 was released. The same app built with each version of the `ui` package (3-trial medians):

| Workload | `ui` from release 0.0.19 | `ui` from `dev` (`0121ca7`) |
|---|---:|---:|
| `meters` CPU | 99.60% | **24.61%** |
| `stress` CPU | 100.38% | **36.71%** |

Both versions held 60 fps. The `dev` package also contains other changes, so the whole difference may not come from that one fix.

### Observations

- **Every framework kept up with the 60 Hz display** in both animated workloads, so CPU, frame pacing and memory separate them better than frame rate does.
- **Blood** produced by far the smallest binary (**1.25 MiB**), the fastest `meters` tree builds (**46 µs**) and the steadiest `meters` frame pacing (p99 **17.68 ms**). It also built much faster than the Rust apps, both clean (**8.1s**) and incrementally (**2.3s**). Its CPU use is mid-pack, and it uses more memory than GPUI Kit or AwAUI NativeAOT.
- **AwAUI NativeAOT** used the least CPU in every animated workload and the least memory when static, but in the full-rebuild workloads its p99 frame times (**26–29 ms**) were worse than every framework's except its own JIT build.
- **Rune** was the fastest to its first frame (**53 ms**). It had the largest binary and working set.
- **GPUI Kit** used little CPU in `meters` (**14%**) and the least memory in both full-rebuild animated workloads, but the most CPU in `stress` (**77%**), where its tree builds are the slowest (1.3 ms).

---

## macOS Results

> Measured with older framework versions than this repo now builds. To reproduce these numbers, check out commit `a2ed621`. The macOS build has not been run since the versions were updated.

### Environment

- **Machine:** Mac mini — Intel Core i7-8700B @ 3.20 GHz (6C/12T), 64 GB RAM, Intel UHD Graphics 630 (Metal 3)
- **OS:** macOS 15.8.3 (`x86_64`)
- **Toolchains:** `rustc 1.100.0`, `.NET SDK 11.0.101` (`net11.0`)
- **Framework versions:**
  - `rune` @ `anomalyco/rune` rev `953f2b44b9e98c52f772ca8bb36fa5b6f326bfc1` (default features)
  - `gpui-kit` `1.0.0` (default features: `gpui-pre`, `component`, `assets`)
  - `AwAUI.Desktop.macOS` `0.2.19` (`AwAUIUseMarkup=false`, `GPU (Metal)` backend verified)
- **Methodology:** All runs executed strictly sequentially on an idle machine. Startup latency is the median of 5 trials. Steady-state runtime metrics are the median of 3 trials × 4.0 seconds (after 1.5s warmup for native/AOT binaries and 2.5s warmup for .NET JIT). Process CPU% is measured internally via `getrusage(RUSAGE_SELF)` over the measurement window; live RSS (`ps`) and macOS Physical Footprint (`footprint`) are sampled mid-run. Raw per-trial JSON files are committed under [`results/macos-x86_64-i7-8700B/`](results/macos-x86_64-i7-8700B/).

### 1. Build & Binary Metrics (`--release` / `-c Release`, warm package cache)

| Metric | Rune (Rust) | GPUI Kit (Rust) | AwAUI (.NET 11 NativeAOT) | AwAUI (.NET 11 JIT) |
|---|---:|---:|---:|---:|
| Packages locked | 456 crates | 803 crates | **20 NuGet pkgs** | **20 NuGet pkgs** |
| Clean release build | 9m 33s | 8m 33s | **23s** (`PublishAot=true`) | **0.28s** (precompiled IL) |
| Incremental release rebuild | 17.46s | 7.37s | ~23s (full AOT link) | **0.22s** |
| Standalone binary size (stripped) | 38.53 MiB | 12.69 MiB | **12.06 MiB** (single Mach-O) | 4.96 MiB* (22 files, requires .NET 11 runtime) |
| Source LOC | 857 | 852 | 919 | 919 |

> *Notes:* Rune's default features include `wgpu`, `naga`, `harfrust`/`parley`/`icu4x`, `embedded-fonts`, `resvg`, image codecs, and `rune-media`; disabling unused default features reduces Rune's build time and binary size. GPUI Kit on macOS calls native Metal and CoreText directly.

### 2. Startup Latency (5-trial median, `idle` mode)

| Metric | Rune | GPUI Kit | AwAUI (NativeAOT) | AwAUI (JIT) |
|---|---:|---:|---:|---:|
| Launch → first `view()`/`render()`/`Build()` | 324.3 ms | 365.4 ms | **175.5 ms** | 573.6 ms |
| Launch → first Metal frame | **358.3 ms** | 446.6 ms | 403.7 ms | 1,328.4 ms |

### 3. Steady-State Runtime Performance & Resources (3-trial median, 4.0s window)

| Workload | Framework | FPS | Frame p50 / p95 / p99 | Tree Build p50 | Process CPU% | Live RSS | macOS Footprint |
|---|---|---:|---|---:|---:|---:|---:|
| **`idle`** (12 KPI cards) | **Rune** | 0.00 | — | 0 µs | 0.02% | 48.1 MB | 33.0 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.02% | **42.8 MB** | 39.0 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | **0.01%** | 52.3 MB | **22.0 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.09% | 80.6 MB | 39.0 MB |
| **`grid`** (200 static cards) | **Rune** | 0.00 | — | 0 µs | 0.02% | **52.7 MB** | 36.0 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | **0.01%** | 56.9 MB | 52.0 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | **0.01%** | 57.5 MB | **27.0 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.09% | 85.9 MB | 44.0 MB |
| **`meters`** (32 live meters, full rebuild) | **Rune** | 59.98 | 16.71 / 18.01 / 18.89 ms | 129.9 µs | **25.86%** | 49.9 MB | **43.0 MB** |
| | **GPUI Kit** | **60.00** | **16.67 / 16.79 / 16.86 ms** | 178.9 µs | 29.54% | **45.4 MB** | **43.0 MB** |
| | **AwAUI NativeAOT** | 59.76 | 16.70 / 17.24 / 19.32 ms | **113.6 µs** | 26.53% | 71.1 MB | 53.0 MB |
| | **AwAUI JIT** | 59.03 | 16.69 / 17.75 / 25.43 ms | 108.7 µs | 124.91% | 112.7 MB | 75.0 MB |
| **`meters` zero-rebuild fast path** | **Rune (`Live<T>` + `LiveText`)** | 60.01 | 16.73 / 17.72 / 18.67 ms | 0.0 µs | 17.03% | **50.0 MB** | 41.0 MB |
| | **AwAUI NativeAOT (`SetVisualOverride` + `BindFormatted`)** | **60.00** | **16.68 / 17.11 / 17.58 ms** | 0.0 µs | **11.03%** | 56.7 MB | **26.0 MB** |
| | **AwAUI JIT (`SetVisualOverride` + `BindFormatted`)** | 60.00 | 16.69 / 17.20 / 17.87 ms | 0.0 µs | 47.71% | 89.8 MB | 48.0 MB |
| **`stress`** (200 live cards updating every frame) | **Rune** | 29.93 | 32.88 / 45.02 / 72.47 ms | 885.1 µs | **69.19%** | **65.2 MB** | **51.0 MB** |
| | **GPUI Kit** | 28.53 | 32.90 / 44.85 / 60.00 ms | 2,071.6 µs | 94.97% | 67.0 MB | 54.0 MB |
| | **AwAUI NativeAOT** | **59.49** | **16.68 / 21.96 / 25.80 ms** | **441.1 µs** | 76.40% | 79.5 MB | 61.0 MB |
| | **AwAUI JIT** | 42.82 | 20.09 / 40.51 / 55.87 ms | 1,539.9 µs | 159.49% | 113.2 MB | 74.0 MB |

### Observations

- **AwAUI (.NET 11 NativeAOT)** delivered the smallest standalone native binary (**12.06 MiB**), fastest clean release build (**23s**), lowest idle and zero-rebuild memory footprint (**22–26 MB** macOS physical footprint), lowest CPU on zero-rebuild 60 fps meters (**11.03%**), and **~60 fps** on the 200-card scrollable `stress` workload (benefiting from both fast `Build()` at 441 µs and monotonic viewport culling for offscreen scroll cards).
- **Rust Rune** delivered the fastest cold startup to first frame (**358 ms**), lowest CPU on full-rebuild 100%-visible 60 fps meters (**25.86%**), lowest memory on full-rebuild dynamic workloads (**43–51 MB** physical footprint) with zero GC pauses, and **17.03%** CPU with `Live<T>` + `LiveText` zero-rebuild bindings.
- **Rust GPUI Kit** delivered the tightest VSync frame pacing (`p99 = 16.86 ms` in `meters`), **2.4× faster** incremental Rust rebuilds and **3× smaller** binaries than default-feature Rune, and ships a rich pre-styled desktop component library out of the box. Note that GPUI automatically throttles unfocused windows to 30 fps unless the app activates its window (`cx.activate(true)`).
- **NativeAOT vs JIT on .NET 11:** JIT shines for sub-second inner-loop dev builds (`0.22s`), while NativeAOT cuts startup by **3.3×** (404 ms vs 1,328 ms), active 60 fps CPU by **4.3–4.7×**, and memory by **~1.5–1.8×**.

---

## Reproducing the Benchmarks (macOS)

```bash
# 1. Build Rust apps
cargo build --release --manifest-path bench-rune/Cargo.toml
cargo build --release --manifest-path bench-gpui/Cargo.toml

# 2. Build AwAUI (.NET 11 JIT + NativeAOT)
dotnet build -c Release bench-awaui/bench-awaui.csproj
dotnet publish -c Release -r osx-x64 -p:PublishAot=true \
  -o bench-awaui/publish-aot bench-awaui/bench-awaui.csproj

# 3. Run the sequential harnesses (keep machine idle, GUI session active)
python3 scripts/run_bench.py
python3 scripts/run_bench_awaui.py
```

## Reproducing the Benchmarks (Windows)

Blood has no Windows download for 0.0.19, so its compiler has to be bootstrapped from source first: follow Blood's [Windows bootstrap guide](https://github.com/anomalyco/blood/blob/v0.0.19/docs/windows-bootstrap.md). Two things to know:

- Keep LLVM, the project and Blood's caches on an NTFS drive. Blood failed to read clang's headers from an exFAT drive.
- These results used the cross-built stage-one compiler directly, without having it rebuild itself.

```powershell
# 1. Build the Rust apps
cargo build --release --locked --manifest-path bench-rune\Cargo.toml
cargo build --release --locked --manifest-path bench-gpui\Cargo.toml

# 2. Build AwAUI (.NET 11 JIT + NativeAOT)
dotnet build -c Release bench-awaui\bench-awaui.csproj
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o bench-awaui\publish-aot bench-awaui\bench-awaui.csproj

# 3. Build Blood (run inside bench-blood)
blood build --release bench.app.main -o target\bench-blood.exe

# 4. Run everything. Test windows open and take focus; an interrupted run continues where it stopped.
python scripts\run_bench_windows.py --out results\my-pc\results.json
```

### Caveats
This is intentionally a **toy benchmark** covering a single 1000×700 synthetic dashboard/meter/card-grid app on one Windows PC and one Intel Mac. Real-world applications will vary substantially depending on text complexity, custom vector/shader rendering, virtualization (`ItemsRepeater` / virtual lists), accessibility trees, and platform GPU drivers (Apple Silicon, other Windows GPUs, Linux Vulkan/GLES, WebAssembly).

The four apps share one layout spec but are not pixel-identical. On Windows, GPUI Kit's buttons follow the system's light theme, Rune's colors look slightly paler, and AwAUI shows a horizontal scrollbar in `meters`, where the shared layout makes the 32nd meter overflow slightly.
