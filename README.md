# UI Toy Benchmark: Rust Rune vs Rust GPUI Kit vs C# AwAUI (.NET 11) vs Blood vs C# CushtyUI (.NET 11) vs C# WinUI 3 (.NET 11)

A small, self-contained, apples-to-apples desktop UI benchmark comparing six GPU-accelerated UI frameworks (all cross-platform except WinUI 3) implementing the exact same interactive 1000×700 desktop application:

- **[Rune](https://github.com/anomalyco/rune)** (`bench-rune/`, Rust — `wgpu` backend + Windfoil/Parley text)
- **[GPUI Kit](https://gpui-kit.com)** (`bench-gpui/`, Rust — `gpui-kit` / `gpui` native renderer + `gpui-component`)
- **[AwAUI](https://awaui.com)** (`bench-awaui/`, C# / .NET 11 — pure C# code-first `Component.Build()`, measured under **both NativeAOT and JIT**)
- **[Blood](https://blood-lang.org/)** (`bench-blood/`, Blood — its first-party `ui` package, Direct3D 12 + DirectWrite on Windows). Blood describes itself as early pre-alpha, and its Windows support as experimental.
- **[CushtyUI](https://github.com/Geevo/CushtyUI)** (`bench-cushty/`, C# / .NET 11 — pure C# immediate-style `Render()` over a retained tree, Direct3D 11 on Windows, drawn on its own render thread; measured under **both NativeAOT and JIT**). CushtyUI is at version 0.3 and says its API may change before 1.0.
- **[WinUI 3](https://learn.microsoft.com/windows/apps/winui/winui3/)** (`bench-winui/`, C# / .NET 11 — Microsoft's own Windows UI framework, from the Windows App SDK; retained XAML elements created in C# and updated in place, measured under **both NativeAOT and JIT**). Windows only. Built unpackaged, with the Windows App SDK included beside the app.

The [results](#windows-results) are from Windows in January 2027, using the latest version of each framework at the time.

---

## Identical App & Workloads

Each implementation renders the same 1000×700 dark UI (`#111318` canvas, `#1a1e26` cards, `#2a3140` borders) with a top header bar (interactive `-`/`+`/`Reset` counter, 4 mode switchers, frame counter) and 4 benchmark modes selectable via `--mode=<mode>`:

1. **`idle`** — 12 static KPI cards (3×4 grid), zero background timers or frame wakes. Measures idle CPU and baseline memory footprint.
2. **`grid`** — 200 static scrollable clickable cards (4×50 grid) with status dots, badges, progress bars, and formatted numeric labels.
3. **`meters`** — 4 summary KPI tiles + 32 live-animated vertical level meters with peak-hold markers and dB readouts updating every VSync frame.
   - Tested both with **standard full-tree rebuild** (`view()` / `render()` / `Build()`) and, where supported, with **zero-rebuild live bindings** (`--live`: Rune's `Live<f32>` + `LiveText` and AwAUI's `Element.SetVisualOverride(in VisualProps)` + `Text.BindFormatted<T>`). Blood's equivalent, `apply_live`, updates boxes but not text, so it does less work than the others and is reported separately. WinUI 3 never rebuilds a tree: its standard mode sets new sizes, colors and text on existing elements, which runs layout, and its `--live` mode scales each bar's composition `Visual` instead, which does not. GPUI Kit and CushtyUI have no equivalent: CushtyUI always describes the whole window again when an app value changes.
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
  - `Microsoft.WindowsAppSDK.WinUI` `2.7.2`
- **Methodology:** Startup latency is the median of 5 trials. Steady-state metrics are the median of 3 trials of 4.0 seconds each, after a warmup of 1.5 s (2.5 s for JIT builds). Trials are interleaved across frameworks. All of them ran on 2 January 2027; `meters` ran in a second session later that day, after a fix to the WinUI 3 app's fast path. Each one starts only when the PC is quiet, and is rerun if other programs used more than 10% of the CPU (20% for the one-second startup trials, because launching an app causes some system load itself) or, in animated modes, if the window lost focus. CPU time comes from `GetProcessTimes`, whose 15.6 ms resolution makes 0.39% the smallest non-zero reading. Raw per-trial data is in [`results/windows-x86_64-ryzen7-8845HS/`](results/windows-x86_64-ryzen7-8845HS/).

### 1. Build & Binary Metrics (release builds, warm package cache)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood | CushtyUI NativeAOT | CushtyUI JIT | WinUI 3 NativeAOT | WinUI 3 JIT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| Packages locked | 80 crates | 804 crates | 20 NuGet pkgs | 20 NuGet pkgs | 10 Blood pkgs | **1 NuGet pkg** | **1 NuGet pkg** | 7 NuGet pkgs | 7 NuGet pkgs |
| Clean release build | 3m 42s | 3m 06s | 14.3s | **3.0s** | 13.4s | 10.0s | **3.2s** | 21.4s | 13.1s |
| Incremental release rebuild (median) | 9.4s | 4.2s | 10.2s | **0.72s** | 4.7s | 6.0s | **0.63s** | 13.2s | 8.4s |
| Binary size | 49.45 MiB | 17.87 MiB | 10.41 MiB | 5.92 MiB* (25 files) | **1.55 MiB** | 5.61 MiB | 4.82 MiB* (14 files) | 60.8 MiB§ (235 files) | 95.1 MiB*§ (265 files) |
| Source LOC | 907 | 903 | 962 | 962 | **589** | 632 | 632 | 833 | 833 |

> \* Also requires the .NET 11 runtime. Sizes leave out debug symbols. Builds ran one at a time on a quiet machine on 2 January 2027. Rust clean builds are single runs; the others are medians of three, with the C# compiler started cold and Blood's build cache emptied. Each incremental rebuild follows an edit to one string in the app. AwAUI's and CushtyUI's JIT build times are too close to call, so both are in bold. Blood's figures use its prebuilt standard library, as a normal install would. Raw times are in [`build_times.json`](results/windows-x86_64-ryzen7-8845HS/build_times.json).
>
> § WinUI 3's size is the whole output folder, because its native libraries ship beside the app. The NativeAOT `.exe` alone is 4.92 MiB.

### 2. Startup Latency (5-trial median, `idle` mode)

| Metric | Rune | GPUI Kit | AwAUI NativeAOT | AwAUI JIT | Blood | CushtyUI NativeAOT | CushtyUI JIT | WinUI 3 NativeAOT | WinUI 3 JIT |
|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|
| `main()` → first `view()`/`render()`/`Build()`/`draw()`/`Render()` | **13.1 ms** | 247.1 ms | 13.3 ms | 168.7 ms | 200.6 ms | 22.4 ms | 139.7 ms | 41.9 ms | 172.9 ms |
| `main()` → first frame | **40.2 ms** | 255.4 ms | 105.3 ms | 591.2 ms | 242.0 ms | 92.2 ms | 354.9 ms | 160.1 ms | 279.0 ms |

> The clock starts in each app's `main()`, so process and runtime loading is not included. That flatters the JIT builds the most. CushtyUI's first frame is the first one with the page in it: under JIT it presents an empty window about 220 ms earlier, which is not counted.

### 3. Steady-State Runtime Performance & Resources (3-trial median, 4.0s window)

CPU is a percentage of one core.

| Workload | Framework | FPS | Frame p50 / p95 / p99 | Tree Build p50 | Process CPU% | Working set | Private working set |
|---|---|---:|---|---:|---:|---:|---:|
| **`idle`** (12 KPI cards) | **Rune** | 0.00 | — | 0 µs | 0.39% | 122.8 MB | 73.8 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.78% | 66.2 MB | 30.8 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | 58.3 MB | 24.8 MB |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.00% | 89.5 MB | 32.8 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 166.0 MB | 138.3 MB |
| | **CushtyUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **48.9 MB** | **21.3 MB** |
| | **CushtyUI JIT** | 0.00 | — | 0 µs | 0.00% | 74.3 MB | 26.5 MB |
| | **WinUI 3 NativeAOT** | 0.00 | — | 0 µs | 0.00% | 95.0 MB | 40.8 MB |
| | **WinUI 3 JIT** | 0.00 | — | 0 µs | 0.00% | 131.0 MB | 48.2 MB |
| **`grid`** (200 static cards) | **Rune** | 0.00 | — | 0 µs | 0.00% | 125.7 MB | 76.3 MB |
| | **GPUI Kit** | 0.00 | — | 0 µs | 0.39% | 76.3 MB | 41.1 MB |
| | **AwAUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | 66.1 MB | **32.4 MB** |
| | **AwAUI JIT** | 0.00 | — | 0 µs | 0.00% | 97.0 MB | 40.0 MB |
| | **Blood** | 0.00 | — | 0 µs | 0.00% | 168.4 MB | 140.8 MB |
| | **CushtyUI NativeAOT** | 0.00 | — | 0 µs | 0.00% | **61.9 MB** | 34.1 MB |
| | **CushtyUI JIT** | 0.00 | — | 0 µs | 0.00% | 87.2 MB | 39.1 MB |
| | **WinUI 3 NativeAOT** | 0.00 | — | 0 µs | 0.00% | 132.3 MB | 77.2 MB |
| | **WinUI 3 JIT** | 0.00 | — | 0 µs | 0.00% | 168.6 MB | 84.5 MB |
| **`meters`** (32 live meters, full rebuild) | **Rune** | 59.99 | 16.60 / 18.51 / 19.63 ms | 105.9 µs | 41.01% | 148.9 MB | 99.8 MB |
| | **GPUI Kit** | 60.00 | 16.64 / 19.83 / 20.29 ms | 274.3 µs | 12.11% | 71.1 MB | 35.9 MB |
| | **AwAUI NativeAOT** | 58.92 | 17.00 / 18.66 / 19.41 ms | 80.4 µs | 9.76% | 79.5 MB | 45.7 MB |
| | **AwAUI JIT** | 58.70 | 17.02 / 18.61 / 19.37 ms | 63.4 µs | 16.38% | 124.3 MB | 62.0 MB |
| | **Blood** | 59.93 | 16.58 / 19.79 / 21.69 ms | **50.4 µs** | 30.43% | 174.0 MB | 146.2 MB |
| | **CushtyUI NativeAOT** | 59.99 | 16.65 / 17.06 / 17.17 ms | 51.5 µs | 6.25% | **53.5 MB** | **25.9 MB** |
| | **CushtyUI JIT** | 59.84 | 16.69 / 17.13 / 17.26 ms | 52.5 µs | **4.67%** | 90.8 MB | 39.8 MB |
| | **WinUI 3 NativeAOT** | 60.00 | 16.67 / 16.98 / 17.16 ms | 209.0 µs‡ | 66.01% | 105.6 MB | 51.2 MB |
| | **WinUI 3 JIT** | 60.00 | **16.67 / 16.94 / 17.14 ms** | 213.5 µs‡ | 62.50% | 143.7 MB | 60.3 MB |
| **`meters` zero-rebuild fast path** | **Rune (`Live<T>` + `LiveText`)** | 59.99 | 16.66 / 18.37 / 19.14 ms | 0.0 µs | 38.28% | 149.4 MB | 99.6 MB |
| | **AwAUI NativeAOT (`SetVisualOverride` + `BindFormatted`)** | 60.00 | 16.63 / 17.47 / 18.15 ms | 0.0 µs | **2.72%** | **69.3 MB** | **35.7 MB** |
| | **AwAUI JIT (`SetVisualOverride` + `BindFormatted`)** | 60.00 | 16.62 / 17.26 / 17.62 ms | 0.0 µs | 6.25% | 106.4 MB | 46.9 MB |
| | **Blood (`apply_live`, boxes only)†** | 59.99 | 16.49 / 19.38 / 21.35 ms | 0.0 µs | 23.83% | 173.4 MB | 145.7 MB |
| | **WinUI 3 NativeAOT (`Visual.Scale` + `TextBlock.Text`)** | 60.00 | **16.67 / 16.81 / 16.97 ms** | 118.7 µs‡ | 34.37% | 111.9 MB | 57.6 MB |
| | **WinUI 3 JIT (`Visual.Scale` + `TextBlock.Text`)** | 60.00 | 16.67 / 16.85 / 16.99 ms | 113.3 µs‡ | 35.15% | 143.4 MB | 60.4 MB |
| **`stress`** (200 live cards updating every frame) | **Rune** | 59.96 | 16.45 / 20.13 / 21.34 ms | 515.2 µs | 65.96% | 132.2 MB | 83.0 MB |
| | **GPUI Kit** | 60.00 | 16.70 / 19.55 / 20.52 ms | 1,189.1 µs | 75.34% | 78.7 MB | 43.5 MB |
| | **AwAUI NativeAOT** | 58.77 | 16.96 / 20.50 / 22.03 ms | 287.7 µs | 24.96% | 74.2 MB | 40.4 MB |
| | **AwAUI JIT** | 58.30 | 16.98 / 20.97 / 31.03 ms | **214.5 µs** | 50.61% | 122.1 MB | 59.5 MB |
| | **Blood** | 59.98 | 16.75 / 19.13 / 20.37 ms | 311.7 µs | 44.52% | 174.8 MB | 147.1 MB |
| | **CushtyUI NativeAOT** | 59.99 | **16.66 / 17.09 / 17.19 ms** | 366.1 µs | 19.92% | **65.8 MB** | **38.0 MB** |
| | **CushtyUI JIT** | 59.82 | 16.70 / 17.15 / 17.28 ms | 340.0 µs | **19.86%** | 102.6 MB | 51.7 MB |
| | **WinUI 3 NativeAOT** | 27.87 | 35.80 / 36.92 / 37.78 ms | 876.6 µs‡ | 109.63% | 134.5 MB | 79.4 MB |
| | **WinUI 3 JIT** | 27.03 | 36.73 / 38.77 / 40.20 ms | 849.6 µs‡ | 112.06% | 172.3 MB | 87.8 MB |

> † Blood's meter bars move but its dB labels and counters stay still, so this row does less work than the others and is left out of the bold comparisons.
>
> ‡ WinUI 3 keeps its elements instead of rebuilding a tree, so this is the time to set the changed values on them; layout and drawing come afterwards and are not included. The other apps do not time the equivalent step in the fast path.

### CPU use just after launch

The animated trials start measuring 1.5 s after launch (2.5 s for JIT builds), and several apps are still doing one-off start-up work then. We measured them again with an 8 s warmup, otherwise unchanged (3-trial medians, standard → 8 s warmup):

| Framework | `meters` CPU | `stress` CPU |
|---|---:|---:|
| Rune | 41.0% → 20.2% | 66.0% → 45.1% |
| GPUI Kit | 12.1% → 11.3% | 75.3% → 69.2% |
| AwAUI NativeAOT | 9.8% → 9.0% | 25.0% → 24.2% |
| AwAUI JIT | 16.4% → 7.8% | 50.6% → 21.4% |
| Blood | 30.4% → 12.1% | 44.5% → 28.0% |
| CushtyUI NativeAOT | 6.2% → 9.4% | 19.9% → 21.0% |
| CushtyUI JIT | 4.7% → 5.1% | 19.9% → 19.5% |
| WinUI 3 NativeAOT | 66.0% → 66.4% | 109.6% → 110.5% |
| WinUI 3 JIT | 62.5% → 67.2% | 112.1% → 111.4% |

So the main table overstates what Rune, Blood and AwAUI's JIT build use once they have settled. It keeps the original warmup so that it can be compared with earlier runs. The settled figures vary between sessions: in three sessions on the same day, Rune's `meters` CPU came out at 14%, 27% and 20%, and Blood's at 7%, 16% and 12%. Treat them as a guide to how much is start-up work, not as a ranking. Raw data is in [`long_warmup.json`](results/windows-x86_64-ryzen7-8845HS/long_warmup.json); to reproduce a trial, run an app with `--mode=meters --warmup=8 --duration=4`.

### Blood before and after the VSync fix

This comparison is from 23 December 2026. While adding Blood we found that its UI thread used a full core whenever it animated, because it waited for VSync inside `Present`. We reported this as [anomalyco/blood#1405](https://github.com/anomalyco/blood/issues/1405), and it was fixed in [anomalyco/blood#1449](https://github.com/anomalyco/blood/pull/1449), after 0.0.19 was released. The same app built with each version of the `ui` package (3-trial medians):

| Workload | `ui` from release 0.0.19 | `ui` from `dev` (`0121ca7`) |
|---|---:|---:|
| `meters` CPU | 99.60% | **24.61%** |
| `stress` CPU | 100.38% | **36.71%** |

Both versions held 60 fps. The `dev` package also contains other changes, so the whole difference may not come from that one fix. Blood 0.0.30, used for the results above, includes the fix.

### Observations

- **Five of the six frameworks held or came close to 60 fps** in both animated workloads (AwAUI's full-rebuild runs were the lowest of them, at 58–59 fps), so CPU, frame pacing and memory separate those better than frame rate does. WinUI 3 held 60 fps in `meters` but not in `stress`.
- **CushtyUI** used the least CPU in full-rebuild `meters` (**5–6%** of a core) and in `stress` (**20%**). It had the steadiest `stress` frames (p99 about **17.2 ms**), and its NativeAOT build had the smallest working set in every full-rebuild and static workload. The uneven NativeAOT frames we saw with 0.1.0 (p95 30 ms in `stress`) are gone in 0.3.0, and its tree builds are faster.
- **AwAUI** has the cheapest zero-rebuild path (**3–6%** CPU). In full-rebuild `meters` its CPU use fell from 14% to **10%** (NativeAOT) and from 36% to **16%** (JIT) since 0.3.10. In `stress` it no longer runs ahead of the display, and its NativeAOT build's CPU use rose from 17% to 25%.
- **Blood** still produces by far the smallest binary (**1.55 MiB**), and its clean builds are much faster than the Rust apps'. Its working set grew by about half since December, to 166–175 MB. Much of its CPU use in the main table is start-up work.
- **Rune** was the fastest to its first frame (**40 ms**, down from 57 ms). It has the largest single binary, and its CPU use also drops a lot after the first few seconds.
- **GPUI Kit** holds 60 fps in `stress` but uses a lot of CPU for it (**75%**), and a longer warmup changes that little: its tree builds there are the slowest (1.2 ms).
- **WinUI 3** has very even frames in `meters` (p99 about **17.2 ms**, level with CushtyUI), and its JIT build is the fastest JIT build to a first frame (**279 ms**). Updating many elements is expensive, though: it used the most CPU in both animated workloads (**63–66%** in `meters`, 34–35% on its fast path), and `stress` needed more than a full core and still ran at only **27–28 fps**. Our code setting the values takes only 0.9 ms of each 36 ms frame; the rest is WinUI's own work afterwards. In separate tests, leaving out the text, bar-width or color changes each raised the frame rate, so no single one is to blame. Using `Rectangle` and `Ellipse` instead of `Border`, or setting brushes only when they change, did not noticeably raise the frame rate. Like the other apps, it does not virtualize the list, which a real WinUI app with this many cards should.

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

# 4. Build WinUI 3 (.NET 11 JIT + NativeAOT)
dotnet build -c Release bench-winui\bench-winui.csproj
dotnet publish -c Release -r win-x64 -p:PublishAot=true -o bench-winui\publish-aot bench-winui\bench-winui.csproj

# 5. Build Blood (inside bench-blood, from the x64 Native Tools prompt)
blood build --release bench.app.main -o target\bench-blood.exe

# 6. Run everything. Test windows open and take focus; an interrupted run continues where it stopped.
python scripts\run_bench_windows.py --out results\my-pc\results.json
```

### Caveats
This is intentionally a **toy benchmark** covering a single 1000×700 synthetic dashboard/meter/card-grid app on one Windows PC. Real-world applications will vary substantially depending on text complexity, custom vector/shader rendering, virtualization (`ItemsRepeater` / virtual lists), accessibility trees, and platform GPU drivers (Apple Silicon, other Windows GPUs, Linux Vulkan/GLES, WebAssembly).

The six apps share one layout spec but are not pixel-identical. On Windows, GPUI Kit's buttons follow the system's light theme, Rune's colors are clearly paler, and AwAUI shows a horizontal scrollbar in `meters`, where the shared layout makes the 32nd meter overflow slightly (WinUI 3 fits all 32 by narrowing the columns). AwAUI also squeezes the cards' 6 px value bars to about 1 px. CushtyUI adjusts text colors to keep a minimum contrast, so its active mode button has a dark label. Its default spring animations are turned off, because the other apps have no transitions.
