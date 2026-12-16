#!/usr/bin/env python3
"""Sequential live runtime benchmark runner for bench-awaui (.NET 11 NativeAOT & JIT, macOS)."""

import json
import pathlib
import re
import statistics
import subprocess
import sys
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
AWA_JIT = ROOT / "bench-awaui" / "bin" / "Release" / "net11.0" / "bench-awaui"
AWA_AOT = ROOT / "bench-awaui" / "publish-aot" / "bench-awaui"
OUT_PATH = ROOT / "results_awaui.json"

FOOTPRINT_RE = re.compile(r"Footprint:\s+([0-9.]+)\s*(B|KB|MB|GB)")


def sample_memory(pid: int):
    rss_mb = None
    fp_mb = None
    try:
        out = subprocess.check_output(
            ["ps", "-o", "rss=", "-p", str(pid)], text=True, stderr=subprocess.DEVNULL
        ).strip()
        if out:
            rss_mb = int(out) / 1024.0
    except Exception:
        pass
    try:
        out = subprocess.check_output(
            ["footprint", str(pid)], text=True, stderr=subprocess.DEVNULL
        )
        m = FOOTPRINT_RE.search(out)
        if m:
            val = float(m.group(1))
            unit = m.group(2)
            mult = {"B": 1 / (1024 * 1024), "KB": 1 / 1024, "MB": 1.0, "GB": 1024.0}[unit]
            fp_mb = val * mult
    except Exception:
        pass
    return rss_mb, fp_mb


def run_trial(cmd, sample_at_s=3.5, timeout_s=30.0):
    proc = subprocess.Popen(
        [str(c) for c in cmd], stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True
    )
    t_start = time.monotonic()
    rss_mb = None
    fp_mb = None
    sampled = False
    while proc.poll() is None:
        elapsed = time.monotonic() - t_start
        if not sampled and elapsed >= sample_at_s:
            rss_mb, fp_mb = sample_memory(proc.pid)
            sampled = True
        if elapsed > timeout_s:
            proc.kill()
            raise RuntimeError(f"Timeout running {cmd}")
        time.sleep(0.05)
    stdout, stderr = proc.communicate()
    if proc.returncode != 0:
        raise RuntimeError(f"Failed ({proc.returncode}) {cmd}:\n{stdout}\n{stderr}")
    res = None
    for line in stdout.splitlines():
        if line.startswith("BENCH_RESULT="):
            res = json.loads(line.split("BENCH_RESULT=", 1)[1])
    if res is None:
        raise RuntimeError(f"No BENCH_RESULT in output for {cmd}:\n{stdout}\n{stderr}")
    res["live_rss_mb"] = round(rss_mb, 2) if rss_mb is not None else None
    res["phys_footprint_mb"] = round(fp_mb, 2) if fp_mb is not None else None
    return res


def med(vals):
    clean = [v for v in vals if v is not None]
    return round(statistics.median(clean), 3) if clean else None


def main():
    for path in (AWA_JIT, AWA_AOT):
        if not path.exists():
            sys.exit(
                f"Missing binary: {path}\n"
                "Build JIT (`dotnet build -c Release`) and NativeAOT (`dotnet publish -c Release -r osx-x64 -p:PublishAot=true -o bench-awaui/publish-aot`) first."
            )

    all_results = {"startup": {}, "scenarios": {}}

    print("=== AwAUI Startup Latency (5 trials, idle mode) ===", flush=True)
    for name, bin_path, warmup in [("awaui-aot", AWA_AOT, "0.6"), ("awaui-jit", AWA_JIT, "1.8")]:
        trials = []
        for _ in range(5):
            r = run_trial([bin_path, "--mode=idle", f"--warmup={warmup}", "--duration=0.1"], sample_at_s=99.0)
            trials.append(r)
            time.sleep(0.4)
        all_results["startup"][name] = {
            "trials": trials,
            "first_build_ms_med": med([t["first_build_ms"] for t in trials]),
            "first_frame_ms_med": med([t["first_frame_ms"] for t in trials]),
        }
        print(
            f"  {name:10s}: first_build={all_results['startup'][name]['first_build_ms_med']:.1f} ms, "
            f"first_frame={all_results['startup'][name]['first_frame_ms_med']:.1f} ms",
            flush=True,
        )

    scenarios = [
        ("idle", "awaui-aot", [AWA_AOT, "--mode=idle", "--warmup=1.5", "--duration=4.0"], 3.5),
        ("idle", "awaui-jit", [AWA_JIT, "--mode=idle", "--warmup=2.5", "--duration=4.0"], 4.5),
        ("grid", "awaui-aot", [AWA_AOT, "--mode=grid", "--warmup=1.5", "--duration=4.0"], 3.5),
        ("grid", "awaui-jit", [AWA_JIT, "--mode=grid", "--warmup=2.5", "--duration=4.0"], 4.5),
        ("meters", "awaui-aot", [AWA_AOT, "--mode=meters", "--warmup=1.5", "--duration=4.0"], 3.5),
        ("meters", "awaui-aot-live", [AWA_AOT, "--mode=meters", "--live", "--warmup=1.5", "--duration=4.0"], 3.5),
        ("meters", "awaui-jit", [AWA_JIT, "--mode=meters", "--warmup=2.5", "--duration=4.0"], 4.5),
        ("meters", "awaui-jit-live", [AWA_JIT, "--mode=meters", "--live", "--warmup=2.5", "--duration=4.0"], 4.5),
        ("stress", "awaui-aot", [AWA_AOT, "--mode=stress", "--warmup=1.5", "--duration=4.0"], 3.5),
        ("stress", "awaui-jit", [AWA_JIT, "--mode=stress", "--warmup=2.5", "--duration=4.0"], 4.5),
    ]

    print("\n=== AwAUI Steady-State Benchmarks (3 trials, duration=4.0s) ===", flush=True)
    for mode, fw, cmd, sample_at in scenarios:
        key = f"{mode}:{fw}"
        trials = []
        for _ in range(3):
            r = run_trial(cmd, sample_at_s=sample_at)
            trials.append(r)
            time.sleep(0.5)
        summary = {
            "mode": mode,
            "framework": fw,
            "backend": trials[0].get("backend"),
            "fps_med": med([t["fps"] for t in trials]),
            "frame_ms_avg_med": med([t["frame_ms_avg"] for t in trials]),
            "frame_ms_p50_med": med([t["frame_ms_p50"] for t in trials]),
            "frame_ms_p95_med": med([t["frame_ms_p95"] for t in trials]),
            "frame_ms_p99_med": med([t["frame_ms_p99"] for t in trials]),
            "build_us_avg_med": med([t["build_us_avg"] for t in trials]),
            "build_us_p50_med": med([t["build_us_p50"] for t in trials]),
            "build_us_p95_med": med([t["build_us_p95"] for t in trials]),
            "cpu_pct_med": med([t["cpu_pct"] for t in trials]),
            "cpu_user_s_med": med([t["cpu_user_s"] for t in trials]),
            "cpu_sys_s_med": med([t["cpu_sys_s"] for t in trials]),
            "max_rss_mb_med": med([t["max_rss_mb"] for t in trials]),
            "live_rss_mb_med": med([t["live_rss_mb"] for t in trials]),
            "phys_footprint_mb_med": med([t["phys_footprint_mb"] for t in trials]),
            "trials": trials,
        }
        all_results["scenarios"][key] = summary
        print(
            f"  {mode:6s} | {fw:14s} | fps={summary['fps_med']:6.2f} | "
            f"p50={summary['frame_ms_p50_med']:6.2f}ms p95={summary['frame_ms_p95_med']:6.2f}ms p99={summary['frame_ms_p99_med']:6.2f}ms | "
            f"build_p50={summary['build_us_p50_med']:7.1f}us | "
            f"cpu={summary['cpu_pct_med']:6.2f}% | "
            f"rss={summary['live_rss_mb_med']}MB fp={summary['phys_footprint_mb_med']}MB",
            flush=True,
        )

    OUT_PATH.write_text(json.dumps(all_results, indent=2) + "\n")
    print(f"\nSaved results to {OUT_PATH}", flush=True)


if __name__ == "__main__":
    main()
