#!/usr/bin/env python3
"""Benchmark runner for all six frameworks on Windows (Rune, GPUI Kit, AwAUI, Blood, CushtyUI, WinUI 3; C# as AOT and JIT).

Same workloads, trial counts, warmups and window as the macOS harnesses. Trials are interleaved
(round-robin over frameworks) so thermal or background drift hits every framework alike. Each trial
records the window's physical client size, whether it held the foreground, and how much of the machine
other processes used. A trial waits for a quiet machine and a pause in keyboard/mouse use, and is
rerun if something else got busy. Finished trials are saved as they complete, so an interrupted run
continues where it stopped (as long as the binaries are unchanged).
"""

import argparse
import ctypes
import ctypes.wintypes as wt
import json
import os
import pathlib
import statistics
import subprocess
import sys
import tempfile
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
TARGET = pathlib.Path(os.environ["CARGO_TARGET_DIR"]) if "CARGO_TARGET_DIR" in os.environ else None
BINS = {
    "rune": (TARGET or ROOT / "bench-rune" / "target") / "release" / "bench-rune.exe",
    "gpui-kit": (TARGET or ROOT / "bench-gpui" / "target") / "release" / "bench-gpui.exe",
    "awaui-aot": ROOT / "bench-awaui" / "publish-aot" / "bench-awaui.exe",
    "awaui-jit": ROOT / "bench-awaui" / "bin" / "Release" / "net11.0" / "bench-awaui.exe",
    "blood": ROOT / "bench-blood" / "target" / "bench-blood.exe",
    "cushty-aot": ROOT / "bench-cushty" / "publish-aot" / "bench-cushty.exe",
    "cushty-jit": ROOT / "bench-cushty" / "bin" / "Release" / "net11.0" / "bench-cushty.exe",
    "winui-aot": ROOT / "bench-winui" / "publish-aot" / "bench-winui.exe",
    "winui-jit": ROOT / "bench-winui" / "bin" / "Release" / "net11.0-windows10.0.26100.0" / "bench-winui.exe",
}
LIVE_NAME = {"blood": "blood-live-boxes"}  # Blood's paint-only path cannot update text.
LIVE = ["rune", "awaui-aot", "awaui-jit", "blood", "winui-aot", "winui-jit"]  # GPUI Kit and CushtyUI have no equivalent.
MODES = ["idle", "grid", "meters", "stress"]
METRICS = [
    "fps", "frame_ms_avg", "frame_ms_p50", "frame_ms_p95", "frame_ms_p99",
    "build_us_avg", "build_us_p50", "build_us_p95", "cpu_pct", "cpu_user_s", "cpu_sys_s",
    "max_rss_mb", "working_set_mb", "private_ws_mb", "private_commit_mb",
]

QUIET_PCT, NOISY_PCT = 12.0, 10.0  # percent of all logical processors
# A startup trial lasts about a second, and launching any app makes Defender, Explorer and the window
# manager work, which alone reads as roughly 8-13%. Allow for that; the wait beforehand is unchanged.
STARTUP_NOISY_PCT = 20.0
QUIET_WAIT_S, MAX_ATTEMPTS = 7200, 40
INPUT_IDLE_S = 8  # do not open a window over someone who is typing or clicking

k32 = ctypes.WinDLL("kernel32", use_last_error=True)
u32 = ctypes.WinDLL("user32", use_last_error=True)
k32.OpenProcess.restype = wt.HANDLE
u32.SetProcessDpiAwarenessContext.argtypes = [ctypes.c_void_p]
u32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))  # per-monitor v2: read true pixel sizes


class MemCountersEx2(ctypes.Structure):
    _fields_ = [("cb", wt.DWORD), ("faults", wt.DWORD)] + [
        (n, ctypes.c_size_t)
        for n in ("peak_ws", "ws", "peak_paged", "paged", "peak_nonpaged", "nonpaged",
                  "pagefile", "peak_pagefile", "private_commit", "private_ws")
    ] + [("shared_commit", ctypes.c_uint64)]


def sample_memory(pid):
    h = k32.OpenProcess(0x1000, False, pid)  # PROCESS_QUERY_LIMITED_INFORMATION
    if not h:
        return {}
    try:
        m = MemCountersEx2()
        m.cb = ctypes.sizeof(m)
        if not k32.K32GetProcessMemoryInfo(wt.HANDLE(h), ctypes.byref(m), m.cb):
            return {}
        return {k: round(v / 1048576, 2) for k, v in (
            ("working_set_mb", m.ws), ("private_ws_mb", m.private_ws), ("private_commit_mb", m.private_commit))}
    finally:
        k32.CloseHandle(wt.HANDLE(h))


def sample_window(pid):
    """Physical client size of the process's largest visible window, and whether it is foreground."""
    best = [0, None, None]

    @ctypes.WINFUNCTYPE(wt.BOOL, wt.HWND, wt.LPARAM)
    def each(hwnd, _):
        owner = wt.DWORD()
        u32.GetWindowThreadProcessId(hwnd, ctypes.byref(owner))
        if owner.value == pid and u32.IsWindowVisible(hwnd):
            r = wt.RECT()
            u32.GetClientRect(hwnd, ctypes.byref(r))
            if r.right * r.bottom > best[0]:
                best[:] = [r.right * r.bottom, [r.right, r.bottom], hwnd]
        return True

    u32.EnumWindows(each, 0)
    owner = wt.DWORD()
    u32.GetWindowThreadProcessId(u32.GetForegroundWindow(), ctypes.byref(owner))
    return {"client_px": best[1], "foreground": owner.value == pid}


def system_times():
    """(idle, total) CPU seconds summed over all logical processors."""
    t = [wt.FILETIME() for _ in range(3)]
    k32.GetSystemTimes(*(ctypes.byref(x) for x in t))
    idle, kernel, user = (((x.dwHighDateTime << 32) | x.dwLowDateTime) / 1e7 for x in t)
    return idle, kernel + user  # kernel time includes idle


def process_cpu_s(proc):
    t = [wt.FILETIME() for _ in range(4)]
    k32.GetProcessTimes(wt.HANDLE(int(proc._handle)), *(ctypes.byref(x) for x in t))
    return sum(((x.dwHighDateTime << 32) | x.dwLowDateTime) / 1e7 for x in t[2:])


class LastInput(ctypes.Structure):
    _fields_ = [("cb", wt.UINT), ("tick", wt.DWORD)]


def input_idle_s():
    li = LastInput(ctypes.sizeof(LastInput))
    u32.GetLastInputInfo(ctypes.byref(li))
    return ((k32.GetTickCount() - li.tick) & 0xFFFFFFFF) / 1000


def wait_quiet():
    """Block until two consecutive seconds pass under QUIET_PCT busy with nobody using the machine."""
    start, calm, told = time.monotonic(), 0, False
    while calm < 2:
        i0, t0 = system_times()
        time.sleep(1.0)
        i1, t1 = system_times()
        busy = 100 * (1 - (i1 - i0) / (t1 - t0))
        calm = calm + 1 if busy < QUIET_PCT and input_idle_s() >= INPUT_IDLE_S else 0
        if time.monotonic() - start > QUIET_WAIT_S:
            sys.exit(f"Machine still busy after {QUIET_WAIT_S // 60} min. Rerun the same command to continue.")
        if not told and time.monotonic() - start > 20:
            told = True
            print("  waiting for the machine to go quiet...", flush=True)


def run_quiet(cmd, sample_at_s, noisy_pct=NOISY_PCT, need_focus=False):
    for _ in range(MAX_ATTEMPTS):
        wait_quiet()
        t = run_trial(cmd, sample_at_s)
        if not t.get("first_frame_ms"):
            sys.exit(f"No first frame recorded by {cmd}; no results written.")
        unfocused = need_focus and not t.get("foreground")  # e.g. GPUI drops to 30 fps without focus
        if t["background_cpu_pct"] <= noisy_pct and not unfocused:
            return t
        why = "lost focus" if unfocused else f"{t['background_cpu_pct']}% background CPU"
        print(f"  rerun ({why}): {cmd[0].parent.parent.name}/{cmd[0].stem} {' '.join(cmd[1:])}", flush=True)
    sys.exit(f"Background load or focus changes kept interrupting {cmd}. Rerun the same command to continue.")


def run_trial(cmd, sample_at_s, timeout_s=30.0):
    # Output goes to files: a full pipe must never be able to stall the app under test.
    with tempfile.TemporaryFile("w+", encoding="utf-8", errors="replace") as out, \
            tempfile.TemporaryFile("w+", encoding="utf-8", errors="replace") as err:
        t0, (idle0, total0) = time.monotonic(), system_times()
        proc = subprocess.Popen([str(c) for c in cmd], stdout=out, stderr=err)
        extra = None
        while proc.poll() is None:
            t = time.monotonic() - t0
            if extra is None and t >= sample_at_s:
                extra = {**sample_memory(proc.pid), **sample_window(proc.pid)}
            if t > timeout_s:
                proc.kill()
                raise RuntimeError(f"Timeout running {cmd}")
            time.sleep(0.05)
        idle1, total1 = system_times()
        busy = (total1 - total0) - (idle1 - idle0) - process_cpu_s(proc)
        background = round(max(0.0, 100 * busy / (total1 - total0)), 2)
        out.seek(0)
        err.seek(0)
        stdout, stderr = out.read(), err.read()
    for line in stdout.splitlines():
        if line.startswith("BENCH_RESULT="):
            return {**json.loads(line.split("=", 1)[1]), **(extra or {}), "background_cpu_pct": background, "exit_code": proc.returncode}
    raise RuntimeError(f"No BENCH_RESULT ({proc.returncode}) from {cmd}:\n{stdout}\n{stderr}")


def med(trials, key):
    vals = [t[key] for t in trials if t.get(key) is not None]
    return round(statistics.median(vals), 3) if vals else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--only", nargs="*", choices=list(BINS), default=list(BINS))
    ap.add_argument("--modes", nargs="*", choices=MODES, default=MODES)
    ap.add_argument("--trials", type=int, default=3)
    ap.add_argument("--startup-trials", type=int, default=5)
    ap.add_argument("--duration", type=float, default=4.0)
    ap.add_argument("--out", type=pathlib.Path, default=ROOT / "results_windows.json")
    a = ap.parse_args()
    missing = [str(BINS[n]) for n in a.only if not BINS[n].exists()]
    if missing:
        sys.exit("Missing binaries (see README, Reproducing on Windows):\n  " + "\n  ".join(missing))

    # Progress file: {"key": what is being measured, "done": {trial id: trial}}
    partial = a.out.with_suffix(".partial.json")
    key = [a.duration, [[n, BINS[n].stat().st_size, BINS[n].stat().st_mtime_ns] for n in a.only]]
    done = {}
    if partial.exists():
        saved = json.loads(partial.read_text(encoding="utf-8"))
        if saved["key"] == key:
            done = saved["done"]
            print(f"Continuing: {len(done)} trials already finished.", flush=True)

    def trial(tid, *args, **kw):
        if tid not in done:
            done[tid] = run_quiet(*args, **kw)
            partial.parent.mkdir(parents=True, exist_ok=True)
            partial.write_text(json.dumps({"key": key, "done": done}), encoding="utf-8")
            time.sleep(0.5)
        return done[tid]

    startup = {n: [] for n in a.only}
    print(f"=== Startup ({a.startup_trials} interleaved trials, idle mode) ===", flush=True)
    for i in range(a.startup_trials):
        for n in a.only:
            warm = "1.8" if n.endswith("-jit") else "0.6"
            startup[n].append(trial(f"startup:{n}:{i}", [BINS[n], "--mode=idle", f"--warmup={warm}", "--duration=0.1"], 99.0, STARTUP_NOISY_PCT))
    results = {"startup": {}, "scenarios": {}}
    for n, t in startup.items():
        r = results["startup"][n] = {
            "first_build_ms_med": med(t, "first_build_ms"), "first_frame_ms_med": med(t, "first_frame_ms"), "trials": t}
        print(f"  {n:10s} first_build={r['first_build_ms_med']:7.1f} ms  first_frame={r['first_frame_ms_med']:7.1f} ms", flush=True)

    plan = []
    for mode in a.modes:
        plan += [(mode, n, False) for n in a.only]
        if mode == "meters":
            plan += [(mode, n, True) for n in a.only if n in LIVE]
    trials = {}
    print(f"\n=== Steady state ({a.trials} interleaved trials x {a.duration}s) ===", flush=True)
    for i in range(a.trials):
        for mode, n, live in plan:
            warm = 2.5 if n.endswith("-jit") else 1.5
            cmd = [BINS[n], f"--mode={mode}", f"--warmup={warm}", f"--duration={a.duration}"] + (["--live"] if live else [])
            name = LIVE_NAME.get(n, f"{n}-live") if live else n
            trials.setdefault((mode, name), []).append(trial(
                f"{mode}:{name}:{i}", cmd, warm + a.duration / 2, need_focus=mode in ("meters", "stress")))
        print(f"  round {i + 1}/{a.trials} done", flush=True)
    for (mode, name), t in trials.items():
        s = {"mode": mode, "framework": name, **{f"{k}_med": med(t, k) for k in METRICS}, "trials": t}
        results["scenarios"][f"{mode}:{name}"] = s
        bg = max(x["background_cpu_pct"] for x in t)
        fg = sum(bool(x.get("foreground")) for x in t)
        print(
            f"  {mode:6s} | {name:16s} | fps={s['fps_med']:6.2f} | p50={s['frame_ms_p50_med']:6.2f} "
            f"p95={s['frame_ms_p95_med']:6.2f} p99={s['frame_ms_p99_med']:6.2f} ms | build={s['build_us_p50_med']:7.1f} us | "
            f"cpu={s['cpu_pct_med']:6.2f}% | ws={s['working_set_mb_med']} priv={s['private_ws_mb_med']} MB | "
            f"{t[0].get('client_px')} fg={fg}/{len(t)} bg<={bg}%", flush=True)
    a.out.parent.mkdir(parents=True, exist_ok=True)
    a.out.write_text(json.dumps(results, indent=2) + "\n", encoding="utf-8")
    partial.unlink(missing_ok=True)
    print(f"\nSaved {a.out}", flush=True)


if __name__ == "__main__":
    main()
