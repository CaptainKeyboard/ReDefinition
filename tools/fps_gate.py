"""The fps gate: no view below 50 fps at 1920x1080 (owner), whatever draws the clouds.

    python tools/fps_gate.py report [LOG]            judges the newest series log of this worktree (or LOG) and prints one line per view
    python tools/fps_gate.py record <commit> [LOG]   the same, and appends the views to the history under that commit
    python tools/fps_gate.py selftest

It starts nothing. The numbers come from a normal series start (tools/atmo_series.py run K-S0 --start <id>): every result line whose metric ends in
".fps" is a view. The renderer's name plays no part, so the gate serves the dome field today and the new clouds as soon as their start writes
such a line. The rules:

  a view below 50 fps fails;
  a view NO row names is judged like the others (a new view cannot slip past because its row was forgotten);
  a view whose row carries no bar is a record, not a view of the product (a comparison state, a picture without clouds), and is listed as such;
  a row of the start with a bar below 50 fails (nobody lowers the floor in a row);
  a row of the start whose line is missing fails;
  THE ONE ALLOWANCE (owner 12-19, 12-21: about 45 fps only while the weather is first built, at most 3 s) belongs to the windows named in ALLOWED:
  45 fps are enough there, and only while the window is no longer than 3 s. No row and no other view can claim it.

The kinds of sky the views covered are named at the end: a kind nobody measured is said, never assumed. The history is
.local/work/fps-gate-history.jsonl of the main checkout (one line per commit and start). Exit code 0 only if every view holds. Stdlib only.
"""
import glob
import json
import os
import re
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.dirname(HERE)
sys.path.insert(0, HERE)
import gpu_lock  # noqa: E402

FLOOR = 50.0
# The initial build of the weather after a revert (S0Probe.Reset.cs: the window from the reset to its end or 3 s, whichever comes first): its fps line and
# the line that counts its frames, from which its length follows.
ALLOWED = {"S0.cell.a2.reset.initial.fps": "S0.cell.a2.reset.initial.pot.frames"}
ALLOWED_FPS, ALLOWED_S = 45.0, 3.0
MARK = "ATMORESULT"
NAME = re.compile(r"^(K-[A-Za-z0-9]+)-\d{8}-\d{6}-([A-Za-z0-9_-]+)\.log$")
# a kind of sky and what a view's name holds when it is under it; a view that matches none is natural weather
SKIES = (("overcast", re.compile(r"overcast|dense")), ("storm", re.compile(r"storm|gewitter")), ("warp", re.compile(r"warp")))


def newest_log(repo=REPO):
    """The newest log the series runner kept (build/atmo-series/<series>-<time>-<start>.log), or None."""
    # beside each game log lies the graphics proxy's (<..>-proxy.log), which holds no result lines
    logs = [f for f in glob.glob(os.path.join(repo, "build", "atmo-series", "K-*.log")) if NAME.match(os.path.basename(f)) and not f.endswith("-proxy.log")]
    return max(logs, key=os.path.getmtime) if logs else None


def result_lines(text):
    """{metric: value} of the numeric result lines of a log, the last line of a metric winning."""
    out = {}
    for line in text.splitlines():
        at = line.find(MARK + " {")
        if at < 0:
            continue
        try:
            d = json.loads(line[at + len(MARK) + 1:])
        except ValueError:
            continue
        if isinstance(d, dict) and isinstance(d.get("value"), (int, float)) and not isinstance(d.get("value"), bool) and "metric" in d:
            out[d["metric"]] = float(d["value"])
    return out


def rows_of(series, start, repo=REPO):
    """The rows of the start (its own and those bound to no start), from the series file and every row file."""
    rows = []
    files = [os.path.join(repo, "tests", "series", series + ".json")] + sorted(glob.glob(os.path.join(repo, "tests", "series", "rows", "*.json")))
    for path in files:
        if not os.path.isfile(path):
            continue
        with open(path, "r", encoding="utf-8") as f:
            for r in json.load(f).get("rows", []):
                if r.get("series", series) == series and r.get("start", start) == start:
                    rows.append(r)
    return rows


def judge(values, rows):
    """[(view, fps or None, one-percent low or None, status, why)] in the order of the fps, the failures first."""
    named = {r["metric"]: r for r in rows if r["metric"].endswith(".fps")}
    out = []
    for metric in sorted(set(named) | {m for m in values if m.endswith(".fps")}):
        view, fps, row = metric[:-len(".fps")], values.get(metric), named.get(metric)
        low = values.get(metric + "_1pct_low")
        bar = row.get("min") if row else FLOOR
        if row is not None and bar is None:
            if fps is not None:
                out.append((view, fps, low, "record", "its row has no bar"))
        elif bar < FLOOR:
            out.append((view, fps, low, "FAIL", "its row's bar %g is below %g" % (bar, FLOOR)))
        elif fps is None:
            if row.get("required", True):
                out.append((view, None, low, "FAIL", "not measured"))
        elif not fps >= FLOOR and fps >= ALLOWED_FPS and metric in ALLOWED:
            seconds = values.get(ALLOWED[metric], float("inf")) / fps
            # half a frame of slack for the window's own rounding
            if seconds <= ALLOWED_S + 0.5 / fps:
                out.append((view, fps, low, "ok", "the first build of the weather, %.1f s: %g fps allowed" % (seconds, ALLOWED_FPS)))
            else:
                out.append((view, fps, low, "FAIL", "below %g for %.1f s, allowed are %g s" % (FLOOR, seconds, ALLOWED_S)))
        elif not fps >= FLOOR:
            out.append((view, fps, low, "FAIL", "below %g" % FLOOR))
        else:
            out.append((view, fps, low, "ok", "" if row else "no row names it"))
    order = {"FAIL": 0, "ok": 1, "record": 2}
    return sorted(out, key=lambda v: (order[v[3]], v[1] if v[1] is not None else -1.0))


def skies(views):
    """{kind: measured views} over SKIES and "natural"; records do not count."""
    out = {"natural": 0}
    out.update((name, 0) for name, _p in SKIES)
    for view, fps, _low, status, _why in views:
        if status == "record" or fps is None:
            continue
        kinds = [name for name, p in SKIES if p.search(view)] or ["natural"]
        for k in kinds:
            out[k] += 1
    return out


def holds(views):
    judged = [v for v in views if v[3] != "record"]
    return bool(judged) and all(v[3] == "ok" for v in judged)


def report(log, repo=REPO, say=print):
    m = NAME.match(os.path.basename(log))
    if not m:
        raise SystemExit("fps_gate: %s is no log of the series runner (<series>-<time>-<start>.log)" % log)
    series, start = m.group(1), m.group(2)
    with open(log, "r", encoding="utf-8", errors="replace") as f:
        views = judge(result_lines(f.read()), rows_of(series, start, repo))
    say("%s, start %s (%s)" % (series, start, os.path.basename(log)))
    for view, fps, low, status, why in views:
        say("  %-6s %7s fps  1%% low %7s  %s%s" % (status, "-" if fps is None else "%.1f" % fps, "-" if low is None else "%.1f" % low, view, "  (%s)" % why if why else ""))
    covered = skies(views)
    say("  skies: " + ", ".join("%s %d" % kv for kv in covered.items()))
    missing = [k for k, n in covered.items() if n == 0]
    if missing:
        say("  NOT MEASURED in this start: " + ", ".join(missing))
    ok = holds(views)
    under = sum(1 for v in views if v[3] == "ok" and v[1] < FLOOR)
    say("fps gate: " + ("every view holds %g fps" % FLOOR + (", %d under the first build's allowance" % under if under else "") if ok else "FAILED" if views else "FAILED: the log holds no view"))
    return ok, {"series": series, "start": start, "log": os.path.basename(log), "ok": ok, "fps": {v[0]: v[1] for v in views if v[3] != "record"}, "skies": covered}


def selftest():
    def line(metric, value):
        return "[LOG 12:00] %s %s" % (MARK, json.dumps({"series": "K-X", "metric": metric, "value": value}))
    text = "\n".join([line("a.fps", 60.0), line("a.fps_1pct_low", 48.0), line("b_overcast.fps", 49.9), line("new.fps", 40.0), line("off.fps", 20.0), line("a.fps", 55.0),
                      MARK + " {broken", line("a.fps_note", "text")])
    values = result_lines(text)
    rows = [{"metric": "a.fps", "min": 50}, {"metric": "b_overcast.fps", "min": 50}, {"metric": "off.fps"}, {"metric": "gone.fps", "min": 50},
            {"metric": "low.fps", "min": 30}, {"metric": "maybe.fps", "min": 50, "required": False}, {"metric": "a.ms", "max": 3}]
    got = {v[0]: v[3] for v in judge(values, rows)}
    first = "S0.cell.a2.reset.initial.fps"
    allowed = lambda fps, frames: judge({first: fps, ALLOWED[first]: frames}, [])[0][3]
    checks = [
        ("the first build may run at 45 fps for 3 s", allowed(46.33, 139.0) == "ok"),
        ("the first build under 45 fps fails", allowed(44.9, 100.0) == "FAIL"),
        ("the first build longer than 3 s fails", allowed(46.0, 200.0) == "FAIL"),
        ("the first build of unknown length fails", judge({first: 46.0}, [])[0][3] == "FAIL"),
        ("no other view has the allowance", judge({"S0.cell.a2.reset.catch_up.fps": 46.0, ALLOWED[first]: 1.0}, [])[0][3] == "FAIL"),
        ("the last line of a metric counts and a broken line is passed over", values["a.fps"] == 55.0 and "a.fps_note" not in values),
        ("a view at its bar holds", got["a"] == "ok"),
        ("a view under the floor fails", got["b_overcast"] == "FAIL"),
        ("a view no row names is judged", got["new"] == "FAIL"),
        ("a row without a bar is a record", got["off"] == "record"),
        ("a required view without a line fails", got["gone"] == "FAIL"),
        ("a bar below the floor fails", got["low"] == "FAIL"),
        ("an optional view without a line is left out", "maybe" not in got),
        ("not a number is no 50 fps", judge({"n.fps": float("nan")}, [])[0][3] == "FAIL"),
        ("nothing measured does not hold", not holds([]) and not holds(judge({"off.fps": 90.0}, [{"metric": "off.fps"}]))),
        ("the skies are counted without the records", skies(judge(values, rows)) == {"natural": 2, "overcast": 1, "storm": 0, "warp": 0}),
        ("no row of the repository lowers the floor", not [r["metric"] for s in glob.glob(os.path.join(REPO, "tests", "series", "K-S0.json"))
                                                          for start in json.load(open(s, encoding="utf-8"))["starts"]
                                                          for r in rows_of("K-S0", start["id"]) if r["metric"].endswith(".fps") and r.get("min", FLOOR) < FLOOR]),
    ]
    for name, ok in checks:
        print("selftest %-75s %s" % (name, "PASS" if ok else "FAIL"))
    return all(ok for _n, ok in checks)


def main(argv):
    if argv[:1] == ["selftest"]:
        return 0 if selftest() else 1
    if argv[:1] not in (["report"], ["record"]) or len(argv) > (2 if argv[0] == "report" else 3) or argv == ["record"]:
        print(__doc__)
        return 2
    rest = argv[1:] if argv[0] == "report" else argv[2:]
    log = rest[0] if rest else newest_log()
    if not log or not os.path.isfile(log):
        print("fps_gate: no series log" + (" at %s" % log if log else " under build/atmo-series"))
        return 2
    ok, entry = report(log)
    if argv[0] == "record":
        entry["commit"] = argv[1]
        with open(os.path.join(gpu_lock.main_repo(), ".local", "work", "fps-gate-history.jsonl"), "a", encoding="utf-8") as f:
            f.write(json.dumps(entry) + "\n")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
