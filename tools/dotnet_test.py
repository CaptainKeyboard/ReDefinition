#!/usr/bin/env python3
"""dotnet test for the Atmospheres work, the way agents run it. Stdlib only.

  python tools/dotnet_test.py [--smoke] [--filter EXPR] [--include CATEGORY ...] [--project PATH] [--workers N | --serial]
                              [-- extra dotnet test arguments]

It waits while an exclusive timing lock is held (tools/gpu_lock.py status shows who), refuses to build while KSP_x64 runs, and passes
  -p:DeployToGameData=false          (the main project deploys into the game by default, and the test project builds it)
  --filter "TestCategory!=Docs&TestCategory!=Bench&TestCategory!=Explore&TestCategory!=Profile"
                                     (Docs runs once per merge, by the orchestrator; Bench holds wall-clock gates that are judged only
                                     under the exclusive timing lock; Explore and Profile are measurement runs that need their
                                     environment variables)
  -c Release                         (the Atmospheres half took 13 min 35 s in Debug and 3 min 27 s in Release on 2026-11-24, all passed in
                                     both; the players get Release; --debug runs Debug)
  --logger trx                       (every run leaves its durations in TestResults)
unless the caller gives its own. --include CATEGORY takes one of those four back into the default filter (repeatable), e.g. under the
exclusive lock: python tools/gpu_lock.py run --exclusive ... -- python tools/dotnet_test.py --include Bench. --smoke runs only the
category Smoke.

Without --filter (and without --smoke or a --filter after "--") the suite runs SHARDED (2026-12-18): one build, then the disjoint shards of
SHARDS (each a filter on top of the default filter; the last two shards are "the rest of Atmospheres" and "everything outside
Atmospheres", so every test of the default filter runs exactly once) as separate `dotnet test --no-build` processes, --workers at a time
(default: logical CPUs / 2). Why: the test host runs the tests one after the other on one core (sum of the trx durations = wall time;
measured 2026-12-18: the whole machine at 10-25 % CPU on 12 logical CPUs during the Atmospheres half), and the cost sits in a few
classes whose fixtures are built once per class (P20RegimeTests, GridRdfTests, P18SkeletonTests, the DensityField fields, ...). Separate
processes keep the test statics apart, so no test shares state with a test of another shard. A shard that touches a fixture of another
shard builds its own copy (more CPU, same result). Each shard writes its output to TestResults/shards/<stamp>/<shard>.log and its trx to
TestResults/<stamp>_<shard>.trx; the failed tests of a shard are echoed. --serial keeps the earlier way: the two halves (Atmospheres, then
the others) one after the other in one process each, because one test host crashed after about 2955 tests when it ran everything.
The exit code is non-zero if any shard or half fails, crashes ("Test host process crashed", "test run was aborted") or prints no summary
line; a crash is reported as such. --filter or --smoke keeps a single run, whose exit code gets the same crash check. --halves A B (for
checking the script) replaces the two default filter expressions of --serial.

 The dotnet SDK is .dotnet\\dotnet.exe in the user's profile where it
exists. The test project is relative to this script's worktree.
"""
import argparse
import concurrent.futures
import os
import re
import subprocess
import sys
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import gpu_lock  # noqa: E402

DEFAULT_PROJECT = os.path.join(os.path.dirname(HERE), "tests", "ReDefinition.Tests", "ReDefinition.Tests.csproj")
DEFAULT_DOTNET = os.path.join(os.path.expanduser("~"), ".dotnet", "dotnet.exe")
NO_DEPLOY = "-p:DeployToGameData=false"
EXCLUDED = ("Docs", "Bench", "Explore", "Profile")

# The shards of the default suite, longest first (the seconds are the summed trx durations of the Atmospheres half, 2026-12-18 16:48,
# a run that shared the machine with a second suite). Each entry: (name, list of FullyQualifiedName~ fragments, OR-ed). A fragment is
# ".Class." or ".Class.Method" or ".Namespace.", so it cannot catch a longer class name. Tests of one class that share a static fixture
# stay in one shard, except GridRdfTests (550 s in one class in the solo run of 2026-12-18 18:39), whose step-doubling gate and float-twin
# parity test get their own processes (each builds the shared raster cache again).
SHARDS = (
    ("p20-regime", [".P20RegimeTests."]),                                                                   # 383 s, one fixture
    ("grid-stepdoubling", [".GridRdfTests.TheGriddedStepDoublingErrorIsWithinAQuarterTexelOn10000ArrivalsPerLevel"]),  # 235 s
    ("p18-skeleton", [".P18SkeletonTests."]),                                                              # 294 s
    ("densityfield-slice", [".DensityFieldSliceTests.", ".FarShareRangeTests.", ".FieldLightTests."]),     # ~210 s
    ("densityfield-fs", [".Fs6FieldTests.", ".Fs7FieldTests."]),                                           # 230 s
    ("grid-floattwin", [".GridRdfTests.TheFloatTwinMeetsTheCountFormParityBar"]),                         # 157 s (solo run 12-18)
    ("grid-rest", [".GridRdfTests."]),                                                                     # 170 s (the other GridRdfTests)
    ("t09", [".T09."]),                                                                                    # 360 s
    ("s0series", [".S0Series."]),                                                                          # 217 s
    ("weatherstate-p21d", [".WeatherState.", ".P21DBandShareTests."]),                                     # 233 s
    ("b12-c25", [".B12.", ".C25.", ".Modularity."]),                                                       # 222 s
)
# fragments that also match the tests of an earlier shard are taken out of the later shard (grid-rest without the step doubling)
REST_ATMOSPHERES = "atmospheres-rest"
OTHERS = "others"


def default_filter(include=()):
    """The default filter: every category of EXCLUDED left out but those in include."""
    return "&".join("TestCategory!=" + c for c in EXCLUDED if c not in include)


def halves_of(filt):
    """The two halves of the suite under a filter: the tests of Atmospheres, then all the others."""
    return ((filt + "&" if filt else "") + "FullyQualifiedName~Atmospheres", (filt + "&" if filt else "") + "FullyQualifiedName!~Atmospheres")


def shard_filters(filt):
    """(name, filter) of every shard under the base filter. The shards are disjoint and together give exactly the tests of filt: shard i
    takes its fragments minus the fragments of the shards before it; the rest of Atmospheres takes none of them; the last takes the tests
    outside Atmospheres."""
    base = (filt + "&") if filt else ""
    out, earlier = [], []
    for name, fragments in SHARDS:
        any_of = "|".join("FullyQualifiedName~" + f for f in fragments)
        none_of = "".join("&FullyQualifiedName!~" + f for f in earlier)
        out.append((name, base + "FullyQualifiedName~Atmospheres&(" + any_of + ")" + none_of))
        earlier.extend(fragments)
    out.append((REST_ATMOSPHERES, base + "FullyQualifiedName~Atmospheres" + "".join("&FullyQualifiedName!~" + f for f in earlier)))
    out.append((OTHERS, base + "FullyQualifiedName!~Atmospheres"))
    return out


DEFAULT_FILTER = default_filter()
HALVES = halves_of(DEFAULT_FILTER)
SUMMARY = re.compile(r"(Passed|Failed)!\s+-\s+Failed:\s*(\d+),\s*Passed:\s*(\d+),\s*Skipped:\s*(\d+),\s*Total:\s*(\d+)")
CRASH = ("test host process crashed", "test run was aborted", "the active test run was aborted")
NO_MATCH = "no test matches the given testcase filter"
FAILED_LINE = re.compile(r"^\s*Failed\s+\S")


def ksp_running():
    """Whether KSP_x64.exe runs, as tasklist sees it; False where tasklist cannot be run."""
    try:
        out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq KSP_x64.exe"], capture_output=True, text=True).stdout
    except OSError:
        return False
    return "KSP_x64.exe" in out


def wait_while_exclusive(path, poll):
    """Blocks while a live exclusive lock is held; says so every 30 seconds."""
    last = 0.0
    while True:
        holder = gpu_lock.exclusive_holder(path)
        if holder is None:
            return
        if time.time() - last >= 30 or last == 0.0:
            last = time.time()
            print("dotnet_test: waits for the exclusive run of %s (%s)" % (holder.get("id"), gpu_lock.describe(holder)), flush=True)
        time.sleep(poll)


def build_command(dotnet, project, filt, smoke, extra, configuration="Release"):
    """The dotnet test command line."""
    if smoke:
        filt = "TestCategory=Smoke"
    command = [dotnet, "test", project]
    flags = " ".join(extra)
    if "--filter" not in extra and not any(a.startswith("--filter") for a in extra):
        command += ["--filter", filt]
    if "DeployToGameData" not in flags:
        command.append(NO_DEPLOY)
    if not any(a in ("-c", "--configuration") or a.startswith("--configuration=") for a in extra):
        command += ["-c", configuration]
    if not any(a == "--logger" or a.startswith("--logger") or a == "-l" for a in extra):
        command += ["--logger", "trx"]
    return command + list(extra)


def scan(lines):
    """(crashed, counts, no_match) of the output lines of one dotnet test."""
    crashed, counts, no_match = False, None, False
    for line in lines:
        low = line.lower()
        if any(c in low for c in CRASH):
            crashed = True
        if NO_MATCH in low:
            no_match = True
        m = SUMMARY.search(line)
        if m:
            counts = tuple(int(m.group(i)) for i in (2, 3, 4, 5))
    return crashed, counts, no_match


def judge(code, crashed, counts):
    """The exit code of one dotnet test: non-zero on a crash, a missing summary line or a failed test."""
    if crashed:
        print("dotnet_test: CRASH: the test host crashed or the run was aborted", flush=True)
    elif counts is None and code == 0:
        print("dotnet_test: no summary line found; treated as a failure", flush=True)
    if (crashed or counts is None) and code == 0:
        code = 1
    if counts and counts[0] > 0 and code == 0:
        code = 1
    return code


def run_checked(command):
    """Runs one dotnet test, echoing its output. Returns (exit code, crashed, (failed, passed, skipped, total) or None).
    A crash or a missing summary line makes the code non-zero even where dotnet itself returned 0."""
    proc = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    seen = []
    for line in proc.stdout:
        sys.stdout.write(line)
        sys.stdout.flush()
        seen.append(line)
    crashed, counts, _ = scan(seen)
    code = judge(proc.wait(), crashed, counts)
    return code, crashed, counts


def run_halves(dotnet, project, halves, extra, configuration="Release"):
    """Runs the halves one after the other; prints a total; returns the worst exit code."""
    total, worst, lines = [0, 0, 0, 0], 0, []
    for i, filt in enumerate(halves, 1):
        print("dotnet_test: half %d/%d: --filter \"%s\"" % (i, len(halves), filt), flush=True)
        code, crashed, counts = run_checked(build_command(dotnet, project, filt, False, extra, configuration))
        if counts:
            total = [a + b for a, b in zip(total, counts)]
        status = "CRASHED" if crashed else ("ok" if code == 0 else "FAILED (exit %d)" % code)
        lines.append("half %d: %s%s" % (i, status, "" if counts is None else " - Failed: %d, Passed: %d, Skipped: %d, Total: %d" % counts))
        worst = worst or code
    for line in lines:
        print("dotnet_test: " + line, flush=True)
    print("dotnet_test: total - Failed: %d, Passed: %d, Skipped: %d, Total: %d" % tuple(total), flush=True)
    return worst


def run_shards(dotnet, project, shards, extra, configuration, workers):
    """Builds once, then runs the shards as separate test processes, `workers` at a time; prints one line per shard as it ends (with the
    failed tests of a failed shard) and a total; returns the worst exit code."""
    started = time.time()
    build = [dotnet, "build", project, "-c", configuration, NO_DEPLOY, "-v", "q", "-nologo"]
    print("dotnet_test: build: " + " ".join(build), flush=True)
    result = subprocess.run(build, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
    if result.returncode != 0:
        sys.stdout.write(result.stdout[-6000:])
        print("dotnet_test: build FAILED (exit %d)" % result.returncode, flush=True)
        return result.returncode
    print("dotnet_test: build ok (%.0f s); %d shards, %d at a time" % (time.time() - started, len(shards), workers), flush=True)
    stamp = time.strftime("%Y-%m-%d_%H_%M_%S")
    results_dir = os.path.join(os.path.dirname(os.path.abspath(project)), "TestResults")
    log_dir = os.path.join(results_dir, "shards", stamp)
    os.makedirs(log_dir, exist_ok=True)
    own_logger = any(a == "--logger" or a.startswith("--logger") or a == "-l" for a in extra)
    printing = threading.Lock()

    def one(name, filt):
        t0 = time.time()
        shard_extra = list(extra) + ["--no-build"]
        if not own_logger:
            shard_extra += ["--logger", "trx;LogFileName=%s_%s.trx" % (stamp, name)]
        command = build_command(dotnet, project, filt, False, shard_extra, configuration)
        log = os.path.join(log_dir, name + ".log")
        with open(log, "w", encoding="utf-8", errors="replace") as out:
            out.write(" ".join(command) + "\n")
            out.flush()
            code = subprocess.run(command, stdout=out, stderr=subprocess.STDOUT).returncode
        with open(log, encoding="utf-8", errors="replace") as f:
            lines = f.readlines()
        crashed, counts, no_match = scan(lines)
        if counts is None and no_match and not crashed and code == 0:
            counts = (0, 0, 0, 0)
        with printing:
            code = judge(code, crashed, counts)
            status = "CRASHED" if crashed else ("ok" if code == 0 else "FAILED (exit %d)" % code)
            print("dotnet_test: shard %s: %s%s (%.0f s)" % (name, status, "" if counts is None else
                  " - Failed: %d, Passed: %d, Skipped: %d, Total: %d" % counts, time.time() - t0), flush=True)
            if code != 0:
                for line in lines:
                    if FAILED_LINE.match(line):
                        print("dotnet_test:   " + line.strip(), flush=True)
                print("dotnet_test:   log: " + log, flush=True)
        return name, code, crashed, counts

    with concurrent.futures.ThreadPoolExecutor(max_workers=workers) as pool:
        done = list(pool.map(lambda s: one(*s), shards))
    total, worst = [0, 0, 0, 0], 0
    for _, code, _, counts in done:
        if counts:
            total = [a + b for a, b in zip(total, counts)]
        worst = worst or code
    print("dotnet_test: logs: " + log_dir, flush=True)
    print("dotnet_test: wall %.0f s" % (time.time() - started), flush=True)
    print("dotnet_test: total - Failed: %d, Passed: %d, Skipped: %d, Total: %d" % tuple(total), flush=True)
    return worst


def main(argv):
    extra = []
    if "--" in argv:
        i = argv.index("--")
        argv, extra = argv[:i], argv[i + 1:]
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--project", default=DEFAULT_PROJECT)
    p.add_argument("--filter", default=None, help="one run with this filter; default: the shards")
    p.add_argument("--halves", nargs=2, metavar=("A", "B"), help="two filter expressions to run as the halves (for checking the script)")
    p.add_argument("--serial", action="store_true", help="the two halves one after the other instead of the shards")
    p.add_argument("--workers", type=int, default=max(1, (os.cpu_count() or 2) // 2),
                   help="shards at a time (default: logical CPUs / 2, the physical cores on an SMT machine; 11 at a time on the 6-core "
                        "5600X made each shard 2-3.5x slower than alone, 2026-12-18)")
    p.add_argument("--smoke", action="store_true", help="only the category Smoke")
    p.add_argument("--debug", action="store_true", help="build and run the Debug configuration (default: Release)")
    p.add_argument("--include", action="append", default=[], choices=EXCLUDED, metavar="CATEGORY",
                   help="take a category the default filter leaves out (%s) back in; repeatable" % ", ".join(EXCLUDED))
    p.add_argument("--dotnet", default=DEFAULT_DOTNET if os.path.exists(DEFAULT_DOTNET) else "dotnet")
    p.add_argument("--poll", type=float, default=5.0)
    p.add_argument("--selftest", action="store_true", help="allows --lock-path and --print-command")
    p.add_argument("--lock-path", help="a temporary lock; only with --selftest")
    p.add_argument("--print-command", action="store_true", help="print the command instead of running it (selftest)")
    args = p.parse_args(argv)
    if (args.lock_path or args.print_command) and not args.selftest:
        sys.exit("dotnet_test: --lock-path and --print-command are accepted only together with --selftest")

    wait_while_exclusive(gpu_lock.lock_path("gpu", args.lock_path), args.poll)
    configuration = "Debug" if args.debug else "Release"
    own_filter = args.filter is not None or any(a.startswith("--filter") for a in extra)
    base = default_filter(args.include)
    default_run = not own_filter and not args.smoke
    halves = list(args.halves) if args.halves else (list(halves_of(base)) if default_run and args.serial else None)
    shards = shard_filters(base) if default_run and not halves else None
    if args.print_command:
        if shards:
            for name, filt in shards:
                print(name + ": " + " ".join(build_command(args.dotnet, args.project, filt, False, extra + ["--no-build"], configuration)))
        else:
            for filt in halves or [args.filter or base]:
                print(" ".join(build_command(args.dotnet, args.project, filt, args.smoke, extra, configuration)))
        return 0
    if ksp_running():
        print("dotnet_test: KSP_x64 runs; a build must not run beside it", file=sys.stderr)
        return 3
    if shards:
        return run_shards(args.dotnet, args.project, shards, extra, configuration, max(1, min(args.workers, len(shards))))
    if halves:
        return run_halves(args.dotnet, args.project, halves, extra, configuration)
    code, _, _ = run_checked(build_command(args.dotnet, args.project, args.filter or base, args.smoke, extra, configuration))
    return code


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
