# UI Toy Benchmark: Rust Rune vs Rust GPUI Kit vs C# AwAUI (.NET 11) vs Blood vs C# CushtyUI (.NET 11)

A small, self-contained, apples-to-apples desktop UI benchmark comparing five GPU-accelerated cross-platform UI frameworks implementing the exact same interactive 1000×700 desktop application:

- **[Rune](https://github.com/anomalyco/rune)** (`bench-rune/`, Rust — `wgpu` backend + Windfoil/Parley text)
- **[GPUI Kit](https://gpui-kit.com)** (`bench-gpui/`, Rust — `gpui-kit` / `gpui` native renderer + `gpui-component`)
- **[AwAUI](https://awaui.com)** (`bench-awaui/`, C# / .NET 11 — pure C# code-first `Component.Build()`, measured under **both NativeAOT and JIT**)
- **[Blood](https://blood-lang.org/)** (`bench-blood/`, Blood — its first-party `ui` package, Direct3D 12 + DirectWrite on Windows). Blood describes itself as early pre-alpha, and its Windows support as experimental.
- **[CushtyUI](https://github.com/Geevo/CushtyUI)** (`bench-cushty/`, C# / .NET 11 — pure C# immediate-style `Render()` over a retained tree, Direct3D 11 on Windows, drawn on its own render thread; measured under **both NativeAOT and JIT**). CushtyUI is at version 0.3 and says its API may change before 1.0.

The [results](#windows-results) are from Windows in January 2027, using the latest version of each framework at the time.

---

## Identical App & Workloads

Each implementation renders the same 1000×700 dark UI (`#111318` canvas, `#1a1e26` cards, `#2a3140` borders) with a top header bar (interactive `-`/`+`/`Reset` counter, 4 mode switchers, frame counter) and 4 benchmark modes selectable via `--mode=<mode>`:

1. **`idle`** — 12 static KPI cards (3×4 grid), zero background timers or frame wakes. Measures idle CPU and baseline memory footprint.
2. **`grid`** — 200 static scrollable clickable cards (4×50 grid) with status dots, badges, progress bars, and formatted numeric labels.
3. **`meters`** — 4 summary KPI tiles + 32 live-animated vertical level meters with peak-hold markers and dB readouts updating every VSync frame.
   - Tested both with **standard full-tree rebuild** (`view()` / `render()` / `Build()`) and, where supported, with **zero-rebuild live bindings** (`--live`: Rune's `Live<f32>` + `LiveText` and AwAUI's `Element.SetVisualOverride(in VisualProps)` + `Text.BindFormatted<T>`). Blood's equivalent, `apply_live`, updates boxes but not text, so it does less work than the others and is reported separately. GPUI Kit and CushtyUI have no equivalent: CushtyUI always describes the whole window again when an app value changes.
4. **`stress`** — The 200-card scrollable grid with **all 200 cards** updating their value bar, active indicator, and formatted percentage/dB string on every frame.

---

## Windows Results

### Environment

- **Machine:** AMD Ryzen 7 8845HS (8C/16T), 31 GB RAM, Radeon 780M (driver 32.0.31021.5001), 60 Hz display at 175% scaling, so the 1000×700 window is 1750×1225 physical pixels
- **OS:** Windows 11 Pro 10.0.26300 (`x86_64`)
- **Toolchains:** `rustc 1.100.1`, `.NET SDK 11.0.101`, Blood `0.0.30` with Visual Studio's Clang `22.1.3`, MSVC 14.52
- **Framework versions:**
  - `rune` @ `anomalyco/rune` rev `09d65b0d22b6017ebb33a4d1a5957f12b458c108` (`dev`, 2 Jan 2027)
  - `gpui-kit` `1.2.0`
  - `AwAUI.Desktop.Windows` `0.4.3`
  - Blood `ui` from the `v0.0.30` release (`anomalyco/blood` rev `c28f09053cb2fdabfd3bd6ee6aa8222ad3614309`, 31 Dec 2026), built with the released 0.0.30 Windows compiler
  - `CushtyUI` `0.3.0`
- **Methodology:** Startup latency is the median of 5 trials. Steady-state metrics are the median of 3 trials of 4.0 seconds each, after a warmup of 1.5 s (2.5 s for JIT builds). Trials are interleaved across frameworks. Each one starts only when the PC is quiet, and is rerun if other programs used more than 10% of the CPU (20% for the one-second startup trials, because launching an app causes some system load itself) or, in animated modes, if the window lost focus. CPU time comes from `GetProcessTimes`, whose 15.6 ms resolution makes 0.39% the smallest non-zero reading. Raw per-trial data is in [`results/windows-x86_64-ryzen7-8845HS/`](results/windows-x86_64-ryzen7-8845HS/).

### 1. Build & Binary Metrics (release builds, warm package cache)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood | CushtyUI NativeAOT | CushtyUI JIT |
|---|---:|---:|---:|---:|---:|---:|---:|
| Packages locked | 80 crates | 804 crates | 20 NuGet pkgs | 20 NuGet pkgs | 10 Blood pkgs | **1 NuGet pkg** | **1 NuGet pkg** |
| Clean release build | 3m 42s | 3m 06s | 14.3s | **3.0s** | 13.4s | 10.0s | **3.2s** |
| Incremental release rebuild (median) | 9.4s | 4.2s | 10.2s | **0.72s** | 4.7s | 6.0s | **0.63s** |
| Binary size | 49.45 MiB | 17.87 MiB | 10.41 MiB | 5.92 MiB* (25 files) | **1.55 MiB** | 5.61 MiB | 4.82 MiB* (14 files) |
| Source LOC | 907 | 903 | 962 | 962 | **589** | 632 | 632 |

> \* Also requires the .NET 11 runtime. Sizes leave out debug symbols. Builds ran one at a time on a quiet machine on 2 January 2027. Rust clean builds are single runs; the others are medians of three, with the C# compiler started cold and Blood's build cache emptied. Each incremental rebuild follows an edit to one string in the app. The two JIT builds' times are too close to call, so both are in bold. Blood's figures use its prebuilt standard library, as a normal install would. Raw times are in [`build_times.json`](results/windows-x86_64-ryzen7-8845HS/build_times.json).

### 2. Startup Latency (5-trial median, `idle` mode)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood | CushtyUI NativeAOT | CushtyUI JIT |
|---|---:|---:|---:|---:|---:|---:|---:|
| `main()` → first `view()`/`render()`/`Build()`/`draw()`/`Render()` | 14.5 ms | 241.7 ms | **14.2 ms** | 158.6 ms | 182.6 ms | 23.0 ms | 130.1 ms |
| `main()` → first frame | **41.1 ms** | 260.4 ms | 103.3 ms | 535.7 ms | 236.7 ms | 98.3 ms | 332.5 ms |

> The clock starts in each app's `main()`, so process and runtime loading is not included. That flatters the JIT builds the most. CushtyUI's first frame is the first one with the page in it: under JIT it presents an empty window about 220 ms earlier, which is not counted.

### 3. Steady-State Runtime Performance & Resources (3-trial median, 4.0s window)

CPU is a percentage of one core.

| Workload | Framework | FPS | Frame p50 / p95 / p99 | Tree Build p50 | Process CPU% | Working set | Private working set |
|---|---|---:|---|---:|---:|---:|---:|
| **`idle`** (12 KPI cards) | **Rune** | 0.00 | — | 0 µs | 0.00% | 131.2 MB | 82.3 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.00% | 66.1 MB | 30.8 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | 58.4 MB | 24.8 MB |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.00% | 89.2 MB | 32.5 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 165.9 MB | 138.3 MB |
| | **CushtyUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **49.1 MB** | **21.4 MB** |
| | **CushtyUI JIT** | 0.00 | — | 0 µs | 0.00% | 74.4 MB | 26.5 MB |
| **`grid`** (200 static cards) | **Rune** | 0.00 | — | 0 µs | 0.00% | 131.4 MB | 82.0 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.00% | 76.3 MB | 41.1 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | 66.2 MB | **32.5 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.00% | 96.9 MB | 39.9 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 168.4 MB | 140.8 MB |
| | **CushtyUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **62.0 MB** | 34.2 MB |
| | **CushtyUI JIT** | 0.00 | — | 0 µs | 0.00% | 87.4 MB | 39.3 MB |
| **`meters`** (32 live meters, full rebuild) | **Rune** | 59.99 | 16.60 / 18.64 / 19.55 ms | 85.7 µs | 35.79% | 142.8 MB | 93.8 MB |
| | **GPUI Kit** | 59.99 | 16.54 / 19.06 / 20.12 ms | 190.1 µs | 13.62% | 67.3 MB | 31.9 MB |
| | **AwAUI NativeAOT** | 58.88 | 17.02 / 18.61 / 19.35 ms | 79.7 µs | 9.34% | 79.5 MB | 45.7 MB |
| | **AwAUI JIT** | 58.88 | 16.99 / 18.61 / 19.58 ms | 58.5 µs | 16.78% | 124.5 MB | 62.1 MB |
| | **Blood** | 59.99 | 16.68 / 18.26 / 20.46 ms | 48.6 µs | 25.39% | 169.9 MB | 142.2 MB |
| | **CushtyUI NativeAOT** | 59.99 | **16.64 / 17.08 / 17.19 ms** | **46.7 µs** | **5.86%** | **53.5 MB** | **25.9 MB** |
| | **CushtyUI JIT** | 59.84 | 16.69 / 17.12 / 17.24 ms | 48.2 µs | 7.01% | 90.7 MB | 39.7 MB |
| **`meters` zero-rebuild fast path** | **Rune (`Live<T>` + `LiveText`)** | 59.98 | 16.66 / 18.52 / 19.59 ms | 0.0 µs | 31.23% | 142.6 MB | 92.9 MB |
| | **AwAUI NativeAOT (`SetVisualOverride` + `BindFormatted`)** | 60.00 | 16.62 / 17.39 / 17.92 ms | 0.0 µs | **4.67%** | **59.4 MB** | **25.9 MB** |
| | **AwAUI JIT (`SetVisualOverride` + `BindFormatted`)** | 60.00 | **16.62 / 17.35 / 17.74 ms** | 0.0 µs | 5.45% | 96.7 MB | 37.0 MB |
| | **Blood (`apply_live`, boxes only)†** | 59.99 | 16.64 / 17.76 / 18.90 ms | 0.0 µs | 24.22% | 169.4 MB | 141.7 MB |
| **`stress`** (200 live cards updating every frame) | **Rune** | 60.00 | 16.54 / 19.34 / 20.83 ms | 468.9 µs | 56.22% | 140.5 MB | 91.3 MB |
| | **GPUI Kit** | 60.00 | 16.64 / 18.43 / 19.48 ms | 1,197.2 µs | 72.65% | 78.7 MB | 43.5 MB |
| | **AwAUI NativeAOT** | 58.80 | 16.95 / 19.91 / 21.73 ms | 289.5 µs | 22.64% | 74.2 MB | 40.4 MB |
| | **AwAUI JIT** | 58.05 | 17.03 / 20.18 / 35.90 ms | **212.9 µs** | 42.84% | 123.6 MB | 61.0 MB |
| | **Blood** | 59.98 | 16.62 / 19.09 / 19.93 ms | 305.7 µs | 38.10% | 174.7 MB | 146.9 MB |
| | **CushtyUI NativeAOT** | 59.99 | **16.66 / 17.10 / 17.18 ms** | 361.1 µs | 21.09% | **65.8 MB** | **38.0 MB** |
| | **CushtyUI JIT** | 59.82 | 16.70 / 17.11 / 17.23 ms | 296.9 µs | **15.97%** | 102.6 MB | 51.6 MB |

> † Blood's meter bars move but its dB labels and counters stay still, so this row does less work than the others and is left out of the bold comparisons.

### CPU use just after launch

The animated trials start measuring 1.5 s after launch (2.5 s for JIT builds), and several apps are still doing one-off start-up work then. We measured them again with an 8 s warmup, otherwise unchanged (3-trial medians, standard → 8 s warmup):

| Framework | `meters` CPU | `stress` CPU |
|---|---:|---:|
| Rune | 35.8% → 13.6% | 56.2% → 36.5% |
| GPUI Kit | 13.6% → 10.5% | 72.7% → 73.2% |
| AwAUI NativeAOT | 9.3% → 8.2% | 22.6% → 20.3% |
| AwAUI JIT | 16.8% → 6.6% | 42.8% → 17.1% |
| Blood | 25.4% → 7.0% | 38.1% → 16.0% |
| CushtyUI NativeAOT | 5.9% → 4.3% | 21.1% → 11.7% |
| CushtyUI JIT | 7.0% → 4.3% | 16.0% → 12.5% |

So the main table overstates what some apps use once they have settled, most of all for Rune, Blood and AwAUI's JIT build. It keeps the original warmup so that it can be compared with earlier runs. Raw data is in [`long_warmup.json`](results/windows-x86_64-ryzen7-8845HS/long_warmup.json); to reproduce a trial, run an app with `--mode=meters --warmup=8 --duration=4`.

### Blood before and after the VSync fix

This comparison is from 23 December 2026. While adding Blood we found that its UI thread used a full core whenever it animated, because it waited for VSync inside `Present`. We reported this as [anomalyco/blood#1405](https://github.com/anomalyco/blood/issues/1405), and it was fixed in [anomalyco/blood#1449](https://github.com/anomalyco/blood/pull/1449), after 0.0.19 was released. The same app built with each version of the `ui` package (3-trial medians):

| Workload | `ui` from release 0.0.19 | `ui` from `dev` (`0121ca7`) |
|---|---:|---:|
| `meters` CPU | 99.60% | **24.61%** |
| `stress` CPU | 100.38% | **36.71%** |

Both versions held 60 fps. The `dev` package also contains other changes, so the whole difference may not come from that one fix. Blood 0.0.30, used for the results above, includes the fix.

### Observations

- **Every framework held or came close to 60 fps** in both animated workloads (AwAUI's full-rebuild runs were the lowest, at 58–59 fps), so CPU, frame pacing and memory separate them better than frame rate does.
- **CushtyUI** used the least CPU in full-rebuild `meters` (**6–7%** of a core) and, with its JIT build, in `stress` (**16%**). It had the steadiest frames in both (p99 about **17.2 ms**), and its NativeAOT build had the smallest working set in every full-rebuild and static workload. The uneven NativeAOT frames we saw with 0.1.0 (p95 30 ms in `stress`) are gone in 0.3.0, and its tree builds are faster.
- **AwAUI** has the cheapest zero-rebuild path (about **5%** CPU). In full-rebuild `meters` its CPU use fell from 14% to **9%** (NativeAOT) and from 36% to **17%** (JIT) since 0.3.10. In `stress` it no longer runs ahead of the display, and its NativeAOT build's CPU use rose from 17% to 23%.
- **Blood** still produces by far the smallest binary (**1.55 MiB**), and its clean builds are much faster than the Rust apps'. Its working set grew by about half since December, to 166–175 MB, and is now the largest here. Once settled it uses about as little CPU as AwAUI.
- **Rune** was the fastest to its first frame (**41 ms**, down from 57 ms). It has the largest binary, and its CPU use drops a lot after the first few seconds (36% to 14% in `meters`).
- **GPUI Kit** used the most CPU in `stress` (**73%**), and a longer warmup does not change that: its tree builds there are the slowest (1.2 ms).

Comparisons with December are between single benchmark sessions, so treat small differences as noise. The December data is in this repo's history at commit `6e8438a`.

---

## Reproducing the Benchmarks (macOS)

These steps cover Rune, GPUI Kit and AwAUI. They have not been tried on macOS with the current framework versions.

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

Blood needs its compiler installed first: download `blood-0.0.30-windows-x86_64.zip` from the [0.0.30 release](https://github.com/anomalyco/blood/releases/tag/v0.0.30), check its SHA-256 and unpack it. It also needs Visual Studio's C++ tools and Clang. Two things to know:

- Build from Visual Studio's x64 Native Tools prompt. In an ordinary shell, Clang did not find the Windows SDK headers.
- Write the output to an NTFS drive. Linking straight to an exFAT drive failed with `errno 1`; if the repo is on one, build elsewhere and copy the `.exe` to `bench-blood\target`.

```powershell
# 1. Build the Rust apps
cargo build --release --locked --manifest-path bench-rune\Cargo.toml
cargo build --release --locked --manifest-path bench-gpui\Cargo.toml

# 2. Build AwAUI (.NET 11 JIT + NativeAOT)
dotnet build -c Release bench-awaui\bench-awaui.csproj
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o bench-awaui\publish-aot bench-awaui\bench-awaui.csproj

# 3. Build CushtyUI (.NET 11 JIT + NativeAOT)
dotnet build -c Release bench-cushty\bench-cushty.csproj
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o bench-cushty\publish-aot bench-cushty\bench-cushty.csproj

# 4. Build Blood (inside bench-blood, from the x64 Native Tools prompt)
blood build --release bench.app.main -o target\bench-blood.exe

# 5. Run everything. Test windows open and take focus; an interrupted run continues where it stopped.
python scripts\run_bench_windows.py --out results\my-pc\results.json
```

### Caveats
This is intentionally a **toy benchmark** covering a single 1000×700 synthetic dashboard/meter/card-grid app on one Windows PC. Real-world applications will vary substantially depending on text complexity, custom vector/shader rendering, virtualization (`ItemsRepeater` / virtual lists), accessibility trees, and platform GPU drivers (Apple Silicon, other Windows GPUs, Linux Vulkan/GLES, WebAssembly).

The five apps share one layout spec but are not pixel-identical. On Windows, GPUI Kit's buttons follow the system's light theme, Rune's colors are clearly paler, and AwAUI shows a horizontal scrollbar in `meters`, where the shared layout makes the 32nd meter overflow slightly. AwAUI also squeezes the cards' 6 px value bars to about 1 px. CushtyUI adjusts text colors to keep a minimum contrast, so its active mode button has a dark label. Its default spring animations are turned off, because the other apps have no transitions.
