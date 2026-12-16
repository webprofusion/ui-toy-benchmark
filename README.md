# UI Toy Benchmark: Rust Rune vs Rust GPUI Kit vs C# AwAUI (.NET 11)

A small, self-contained, apples-to-apples desktop UI benchmark comparing three GPU-accelerated cross-platform UI frameworks implementing the exact same interactive 1000×700 desktop application:

- **[Rune](https://github.com/anomalyco/rune)** (`bench-rune/`, Rust — `wgpu` Metal backend + Windfoil/Parley text)
- **[GPUI Kit](https://gpui-kit.com)** (`bench-gpui/`, Rust — `gpui-kit 1.0.0` / `gpui 0.3.0` native Metal + CoreText + `gpui-component`)
- **[AwAUI](https://awaui.com)** (`bench-awaui/`, C# / .NET 11 — `AwAUI.Desktop.macOS 0.2.19` pure C# code-first `Component.Build()` + Metal RHI, measured under **both NativeAOT and JIT**)

---

## Identical App & Workloads

Each implementation renders the same 1000×700 dark UI (`#111318` canvas, `#1a1e26` cards, `#2a3140` borders) with a top header bar (interactive `-`/`+`/`Reset` counter, 4 mode switchers, frame counter) and 4 benchmark modes selectable via `--mode=<mode>`:

1. **`idle`** — 12 static KPI cards (3×4 grid), zero background timers or frame wakes. Measures idle CPU and baseline memory footprint.
2. **`grid`** — 200 static scrollable clickable cards (4×50 grid) with status dots, badges, progress bars, and formatted numeric labels.
3. **`meters`** — 4 summary KPI tiles + 32 live-animated vertical level meters with peak-hold markers and dB readouts updating every VSync frame.
   - Tested both with **standard full-tree rebuild** (`view()` / `render()` / `Build()`) and, where supported, with **zero-rebuild live bindings** (`--live`: Rune's `Live<f32>` + `LiveText` and AwAUI's `Element.SetVisualOverride(in VisualProps)` + `Text.BindFormatted<T>`).
4. **`stress`** — The 200-card scrollable grid with **all 200 cards** updating their value bar, active indicator, and formatted percentage/dB string on every frame.

---

## Test Environment

- **Machine:** Mac mini — Intel Core i7-8700B @ 3.20 GHz (6C/12T), 64 GB RAM, Intel UHD Graphics 630 (Metal 3)
- **OS:** macOS 15.8.3 (`x86_64`)
- **Toolchains:** `rustc 1.100.0`, `.NET SDK 11.0.101` (`net11.0`)
- **Framework versions:**
  - `rune` @ `anomalyco/rune` rev `953f2b44b9e98c52f772ca8bb36fa5b6f326bfc1` (default features)
  - `gpui-kit` `1.0.0` (default features: `gpui-pre`, `component`, `assets`)
  - `AwAUI.Desktop.macOS` `0.2.19` (`AwAUIUseMarkup=false`, `GPU (Metal)` backend verified)
- **Methodology:** All runs executed strictly sequentially on an idle machine. Startup latency is the median of 5 trials. Steady-state runtime metrics are the median of 3 trials × 4.0 seconds (after 1.5s warmup for native/AOT binaries and 2.5s warmup for .NET JIT). Process CPU% is measured internally via `getrusage(RUSAGE_SELF)` over the measurement window; live RSS (`ps`) and macOS Physical Footprint (`footprint`) are sampled mid-run. Raw per-trial JSON files are committed under [`results/macos-x86_64-i7-8700B/`](results/macos-x86_64-i7-8700B/).

---

## Results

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

---

## Key Observations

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

### Caveats
This is intentionally a **toy benchmark** covering a single 1000×700 synthetic dashboard/meter/card-grid app on one Intel macOS machine. Real-world applications will vary substantially depending on text complexity, custom vector/shader rendering, virtualization (`ItemsRepeater` / virtual lists), accessibility trees, and platform GPU drivers (Apple Silicon, Windows DX11/DX12, Linux Vulkan/GLES, WebAssembly).
