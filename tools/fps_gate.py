"""The fps gate (owner 2026-11-27): every view of every sky kind holds 48 fps, before every commit that touches the cloud pass.

    python tools/fps_gate.py run [--who <id>]      keeps the pictures of the runs before, runs the gate's ONE start, prints the table
    python tools/fps_gate.py report                the table from the newest log of the start (no run)
    python tools/fps_gate.py record <commit>       appends the newest log's numbers to the history under that commit (after the commit is made)

ONE KSP START (the owner 2026-11-29: "Ich hatte schon mal gesagt, dass es verboten ist, KSP während einer Prüfung mehrmals neu zu starten ... Alles andere MUSS
in einem Lauf einstellbar sein"): the start perfNpic2560dlssq48gate of series K-T2 runs the four sky kinds one after another in the one game (the probe's
-t09Skies: the standard sky, the dense sky under rain, the storm, the view from space; plain and plain2 each), and this tool splits its log by the lines
"T09 sky: <name>". Until 2026-11-29 the gate started KSP four times, one start per sky. A package measured on one sky alone is not measured: between 2026-11-23
and 2026-11-26 the dense sky fell from 54 to 40 fps and nobody saw it for four days, because every change was run on the standard sky only.

The table holds, per sky: the fps of every view of every variant (FAIL below 48), the cloud pass's GPU time (the mean of "ReDefinition clouds" over the GPU
profiler's FLIGHT windows in that sky's part of the log) and that time at the last recorded commit, so a rise shows on the day it comes. Exit code 0 only if
every view holds 48 fps, every sky was measured and the start's probe passed. The history is .local/work/fps-gate-history.jsonl (one line per commit and sky).
Stdlib only.
"""
import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import sys
import time

REPO = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
SERIES = "K-T2"
# The gate's one start, and its sky kinds: (the probe's sky name, the table's name, the former start of that sky, whose history lines stand until the new ones exist).
START = "perfNpic2560dlssq48gate"
SKIES = (
    ("standard", "standard", "perfNpic2560dlssq48mshadow"),
    ("dense", "dense under rain", "perfNpic2560dlssq48mdeck"),
    ("storm", "storm", "perfNpic2560dlssq48mstorm"),
    ("space", "from space", "dist2560dlssqair2"),
)
SKY_LINE = re.compile(r"T09 sky: (\S+)")
MIN_FPS = 48.0
sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import gpu_lock  # noqa: E402

# The history and the pictures live in the MAIN repository (the runner collects the pictures there, the worktrees have no .local; until 2026-11-30 they
# were looked for in the run worktree, so the pictures of the runs before were never kept and were overwritten, PRUEFPROTOKOLL 454).
MAIN = gpu_lock.main_repo()
HISTORY = os.path.join(MAIN, ".local", "work", "fps-gate-history.jsonl")
PICTURES = os.path.join(MAIN, ".local", "work", "series-pictures", SERIES)
KEPT = os.path.join(MAIN, ".local", "work", "series-pictures", SERIES + "-kept")

FPS = re.compile(r'"metric":"T09\.view\.([a-z0-9_]+)\.fps","value":([0-9.]+),"variant":"([a-z0-9]+)"')
FLIGHT = "GPU profiler: FLIGHT"
CLOUDS = re.compile(r"^    ReDefinition clouds ([0-9.]+) ms")
VERDICT = re.compile(r"^Probe@(\S+)\s+(\S+)")


def newest_log(start):
    """The newest KSP log the series runner kept for the start (build/atmo-series/<series>-<time>-<start>.log), or None."""
    logs = glob.glob(os.path.join(REPO, "build", "atmo-series", "%s-*-%s.log" % (SERIES, start)))
    return max(logs, key=os.path.getmtime) if logs else None


def read_log(path):
    """Per sky of the log (the lines "T09 sky: <name>" begin a sky's part): {sky: (fps by variant in the order run: [(variant, [(view, fps)])], cloud pass ms or
    None, FLIGHT windows counted)}."""
    parts, sky = {}, None
    state = None

    def begin(name):
        return {"fps": {}, "order": [], "clouds": [], "windows": 0, "pending": 0}

    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            m = SKY_LINE.search(line)
            if m:
                sky = m.group(1)
                state = parts.setdefault(sky, begin(sky))
                continue
            if state is None:
                continue
            m = FPS.search(line)
            if m:
                view, value, variant = m.group(1), float(m.group(2)), m.group(3)
                if variant not in state["fps"]:
                    state["fps"][variant] = []
                    state["order"].append(variant)
                state["fps"][variant].append((view, value))
                continue
            if FLIGHT in line:
                state["windows"] += 1
                state["pending"] = 16   # the table's rows follow within a few lines
                continue
            if state["pending"]:
                state["pending"] -= 1
                m = CLOUDS.match(line)
                if m:
                    state["clouds"].append(float(m.group(1)))
                    state["pending"] = 0
    out = {}
    for name, s in parts.items():
        # The first window of a sky holds the time jump and the placement (as the runs of 2026-11-27 were read): from the second window on.
        used = s["clouds"][1:19] if len(s["clouds"]) > 2 else s["clouds"]
        out[name] = ([(v, s["fps"][v]) for v in s["order"]], (sum(used) / len(used) if used else None), s["windows"])
    return out


def probe_verdict(start):
    """The probe's verdict from the runner's report beside the log (the json of the same time stamp), or None."""
    log = newest_log(start)
    if not log:
        return None
    report = log[:-len("-%s.log" % start)] + ".json"
    try:
        with open(report, encoding="utf-8") as f:
            d = json.load(f)
        for row in d.get("table", []):
            if row.get("metric") == "Probe@" + start:
                return str(row.get("value"))
    except (OSError, ValueError):
        pass
    return None


def last_recorded(keys):
    """The newest history line of the first of the keys that has one (the sky's key in the one start, then its former start), or None."""
    if not os.path.exists(HISTORY):
        return None
    last = {}
    with open(HISTORY, encoding="utf-8") as f:
        for line in f:
            try:
                d = json.loads(line)
            except ValueError:
                continue
            if d.get("start") in keys:
                last[d.get("start")] = d
    for k in keys:
        if k in last:
            return last[k]
    return None


def table():
    """Prints the gate's table from the newest log of the one start; returns (ok, rows for the history)."""
    ok, rows = True, []
    print("%-18s %-10s %-44s %-9s %-22s %s" % ("sky", "variant", "fps by view", "lowest", "cloud pass ms (last)", "verdict"))
    log = newest_log(START)
    if not log:
        print("no log of %s" % START)
        print("FPS GATE: FAIL")
        return False, rows
    skies = read_log(log)
    verdict = probe_verdict(START)
    for sky, kind, former in SKIES:
        key = START + "/" + sky
        if sky not in skies:
            print("%-18s %-10s not measured in %s" % (kind, "-", os.path.basename(log)))
            ok = False
            continue
        variants, clouds, windows = skies[sky]
        last = last_recorded([key, former])
        lowest_all = None
        if not variants:
            print("%-18s %-10s no fps line in %s" % (kind, "-", os.path.basename(log)))
            ok = False
        for i, (variant, views) in enumerate(variants):
            low = min(v for _, v in views)
            lowest_all = low if lowest_all is None else min(lowest_all, low)
            good = low >= MIN_FPS
            ok = ok and good
            text = " ".join("%s %.1f" % (view, v) for view, v in views)
            pass_text = ""
            if i == 0:
                pass_text = ("%.2f" % clouds if clouds is not None else "none")
                if last and last.get("cloud_pass_ms") is not None:
                    pass_text += " (%.2f at %s)" % (last["cloud_pass_ms"], last.get("commit", "?"))
            print("%-18s %-10s %-44s %-9.1f %-22s %s" % (kind if i == 0 else "", variant, text, low, pass_text, "ok" if good else "BELOW %g" % MIN_FPS))
        print("%-18s %-10s %d flight windows" % ("", "", windows))
        rows.append({"start": key, "sky": kind, "log": os.path.basename(log), "cloud_pass_ms": None if clouds is None else round(clouds, 3),
                     "lowest_fps": lowest_all, "fps": {variant: {view: v for view, v in views} for variant, views in variants}, "windows": windows})
    # The log's own time: a start that was not run again shows an old one (a number of another build).
    print("one start %s from %s" % (START, time.strftime("%Y-%m-%d %H:%M", time.localtime(os.path.getmtime(log)))))
    if verdict != "PASSED":
        print("the probe's verdict: %s" % verdict)
        ok = False
    print("FPS GATE: %s" % ("PASS" if ok else "FAIL"))
    return ok, rows


def keep_pictures():
    """Copies the pictures of the gate's starts that exist now into a folder of their own: a run overwrites them by name."""
    if not os.path.isdir(PICTURES):
        return None
    # the pictures are named t09-<start>_<sky>-<view>-... since the one-start gate (until 12-01 this looked for "-<start>-" and kept nothing)
    names = [n for n in os.listdir(PICTURES) if ("-%s_" % START) in n or ("-%s-" % START) in n]
    if not names:
        return None
    target = os.path.join(KEPT, time.strftime("%Y%m%d-%H%M") + "-before-gate")
    os.makedirs(target, exist_ok=True)
    for n in names:
        shutil.copy2(os.path.join(PICTURES, n), os.path.join(target, n))
    return target


def machine_load():
    """The processes that take the CPU right now (a two-second sample), printed before the run (WOLKEN-KONZEPT ORDER 11-30 item 0, measurement hygiene):
    on 2026-11-30 Windows Defender took a core and the same build lost 9 fps from space between two runs (PRUEFPROTOKOLL 457)."""
    ps = ("$c = Get-Counter '\\Process(*)\\% Processor Time' -SampleInterval 2 -MaxSamples 1; "
          "$c.CounterSamples | Where-Object { $_.InstanceName -ne '_total' -and $_.InstanceName -ne 'idle' } | "
          "Sort-Object CookedValue -Descending | Select-Object -First 5 | ForEach-Object { '{0} {1:0}%' -f $_.InstanceName, $_.CookedValue }")
    try:
        out = subprocess.run(["powershell", "-NoProfile", "-Command", ps], capture_output=True, text=True, timeout=30).stdout.strip()
    except (OSError, subprocess.SubprocessError) as e:
        out = "not read (%s)" % e
    return " / ".join(line.strip() for line in out.splitlines() if line.strip())


def cmd_run(args):
    kept = keep_pictures()
    if kept:
        print("pictures of the runs before kept in %s" % kept)
    print("machine load before the run (one core = 100 %%): %s" % machine_load(), flush=True)
    print("run %s (one KSP start, the four skies in it) ..." % START, flush=True)
    out = os.path.join(REPO, ".local", "work", "fps-gate-%s.log" % START)
    with open(out, "w", encoding="utf-8") as f:
        # The runner's exit code is 1 when rows of other starts have no line: the probe's verdict and the fps decide here.
        subprocess.call([sys.executable, os.path.join(REPO, "tools", "atmo_series.py"), "run", SERIES, "--start", START, "--who", args.who], cwd=REPO, stdout=f,
                        stderr=subprocess.STDOUT)
    with open(out, encoding="utf-8", errors="replace") as f:
        text = f.read()
    if "REFUSED" in text:
        print("REFUSED: %s (see %s); nothing was run" % (START, out))
        return 2
    ok, _ = table()
    return 0 if ok else 1


def cmd_report(args):
    ok, _ = table()
    return 0 if ok else 1


def cmd_record(args):
    ok, rows = table()
    os.makedirs(os.path.dirname(HISTORY), exist_ok=True)
    with open(HISTORY, "a", encoding="utf-8") as f:
        for row in rows:
            row["commit"] = args.commit
            row["recorded"] = time.strftime("%Y-%m-%d %H:%M")
            f.write(json.dumps(row) + "\n")
    print("recorded %d start(s) under %s" % (len(rows), args.commit))
    return 0 if ok else 1


def main():
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="command", required=True)
    r = sub.add_parser("run")
    r.add_argument("--who", default="fps-gate")
    r.set_defaults(func=cmd_run)
    sub.add_parser("report").set_defaults(func=cmd_report)
    c = sub.add_parser("record")
    c.add_argument("commit")
    c.set_defaults(func=cmd_record)
    args = p.parse_args()
    sys.exit(args.func(args))


if __name__ == "__main__":
    main()
