#!/usr/bin/env python3
"""The series runner of the Atmospheres work: builds the worktree WITH deploy, starts KSP, restores, and prints one fixed table.
Stdlib only.

  python tools/atmo_series.py run <series> [--start <id>] [--who <id>] [--ksp <KSP folder>]
  python tools/atmo_series.py run <series> --dry --log <recorded KSP.log> [--start <id>]
  python tools/atmo_series.py preflight <series> [--start <id>] [--ksp <KSP folder>]
  python tools/atmo_series.py prebuild <series> [--start <id>] [--who <id>]   (the shader bundle ahead of a run; no GPU lock)
  python tools/atmo_series.py validate [<series>]
  python tools/atmo_series.py modset-restore [--ksp <KSP folder>]
  python tools/atmo_series.py selftest

This is the only place that builds with deploy, deploys and starts the game; every other build and test uses
-p:DeployToGameData=false (tools/dotnet_test.py). Before anything is touched, `run` calls the offline preflight
(tools/atmo_preflight.py, also `preflight <series>`): runner = worktree version, series valid, the planned KSP command line, the pins, the
snapshot round trip, KSP/orphans/VMs/RAM/locks, deploy and mod-set plans, KSPCF's PNG texture cache, the probe's save, craft and scene
guard; any FAIL refuses the run. BEFORE the GPU lock (GATE-DATA-REUSE (g)), a series with "bundle": true gets its shader bundle: reused
when build/atmospheres.shaders.inputs.json matches the digest of unity/Assets, ProjectSettings, Packages and the build script, else built
under the unity lock once no KSP_x64 / WeatherPlayer runs (GATE-HOLD); a failed build refuses the run without taking the GPU lock. Then,
inside the GPU lock (tools/gpu_lock.py, exclusive for a timing series):

  (between 1 and 2) a series with "fieldTablesWarm": true warms the field-tables store, skipped when warm-up.stamp.json in the store matches the code and
     inputs of the last successful warm-up and its tables file stands there (GATE-DATA-REUSE (f); a start with "fieldTablesWarmAlways"
     always warms);
  1. refuses while KSP_x64 runs (every start is written to MAINREPO/.local/work/atmo-series-starts.jsonl);
  2. builds src/ReDefinition.csproj of THIS worktree in the configuration of the definition ("configuration": "Debug" by default,
     "Release" for a series whose rows are Release limits, such as K-W3a with the audio CPU budget; a start may carry its own
     "configuration" over the series', e.g. K-S0's k20 with its fps rows; the selected starts must agree; the report names the
     configuration that ran) with the default deploy into the KSP folder (a series with "bundle": true and no bundle after the
     step before the lock is refused), then compares the deployed DLLs
     (Main, Common, Planner, Dashboard, Atmospheres) and the shader bundle (build/atmospheres.shaders, installed into the game by this
     tool) with the worktree's by SHA-256, and refuses on any difference;
  3. snapshots the side files (every PluginData folder of ReDefinition, KSP's own PluginData and settings.cfg, the probe save, the files
     the Medium profile overwrites), applies the Medium profile from MAINREPO/.local/work/profile-cache, starts from an empty set of
     side files (settings.cfg stays), and puts everything back byte for byte in a finally;
  4. stops the game-server VM before (when it runs) and starts it again after, also on failure; needs >= 9 GB free memory by default (owner 2026-11-26; the series' freeMemoryGb);
  5. per start: moves the GameData folders of the mods the start disables out of GameData (and back in a finally), starts the game with
     -atmoSeries <name> -atmoStart <id> [-atmoVariants a,b], ends it on the probe's verdict line, after the time limit (at most 20
     minutes), or when it quits, and reads KSP.log;
  6. collects the ATMORESULT {json} lines and the files the series names into the worktree, prints ONE table (metric, value,
     threshold, PASS/FAIL), writes build/atmo-series/<series>-<time>.json, and exits 0 only if every row passed, every expected
     line was present and the probe said PASSED.

Series definitions are tests/series/K-*.json, rows tests/series/rows/<Id>.json, both validated against tests/series/schema.json.
"""
import argparse
import hashlib
import importlib.util
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
import threading
import time

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import atmo_logguard  # noqa: E402
import gpu_lock  # noqa: E402

DEFAULT_REPO = os.path.dirname(HERE)
DEFAULT_KSP = r"C:\Program Files (x86)\Steam\steamapps\common\Kerbal Space Program"
DEFAULT_DOTNET = os.path.join(os.path.expanduser("~"), ".dotnet", "dotnet.exe")
MAX_MINUTES = 20
PROFILE_CACHE_REL = (".local", "work", "profile-cache")
# A start that judges the ground loads the save into the space centre and flies the pad vessel from there (src/Probe/SceneProbe.cs): the KSC ground renders green that way and
# grey-blue when the save loads straight into the flight. The series' keys are the defaults of their starts.
SCENE_PATH_KEYS = ("viaSpaceCentre", "judgesGround")
VIA_SPACE_CENTRE_ARG = "-redefinitionProbeViaSpaceCentre"
STARTS_LOG_REL = (".local", "work", "atmo-series-starts.jsonl")
DISABLED_DIR = "_atmo_disabled"
PROBE_GRACE_SECONDS = 90
# A bundle build whose wall time exceeds, by more than this many seconds, the time Unity's own log says the build took is flagged as idle.
# The margin is a judgement value: Unity's start and quit overhead and the log's last write differ by a few seconds on a healthy build.
BUNDLE_IDLE_MARGIN_SECONDS = 30

# The mods the mod-set manager can move away: logical name -> the GameData folders (or files) that belong to it. [VERIFY] against the
# installed GameData: StockVolumetricClouds, ScattererAtmosphereCache, StockScattererConfigs and the Parallax_Stock* folders are taken
# to be the configurations and caches of EVE, Scatterer and Parallax.
MOD_FOLDERS = {
    "EVE": ["EnvironmentalVisualEnhancements", "StockVolumetricClouds"],
    "Scatterer": ["scatterer", "ScattererAtmosphereCache", "StockScattererConfigs"],
    "Deferred": ["zzz_Deferred"],
    "TUFX": ["TUFX", "Blackrack_TUFX.cfg"],
    # Throws a NullReferenceException every few seconds in the flight scene (RealMaxAtmosphereAltitude, 96 a run in K-T2 start 42): CPU load that hides GPU cost.
    "Trajectories": ["Trajectories"],
    "Parallax": ["ParallaxContinued", "Parallax_StockPlanetTextures", "Parallax_StockScatterTextures", "Parallax_StockTerrainTextures"],
    # S0-PLAN 3 (K-START PRECONDITIONS): the shipped cloud config of the old layer pass moved out for every S0 start and restored. A file under
    # a folder that stays: the store keeps its relative path (ModSets creates the folders and removes them again).
    "OwnCloudsCfg": ["ReDefinition/Atmospheres/Clouds/Clouds-Kerbin.cfg"],
}

# S0 (DECISIONS D-TABLES-1): the game host's tables cache, and the store the runner warms before a start (in the main repository's .local).
FIELD_TABLES_REL = "GameData/ReDefinition/Atmospheres/PluginData/field-tables"
FIELD_TABLES_STORE_REL = (".local", "work", "s0", "field-tables")
FIELD_TABLES_VAR = "REDEFINITION_S0_TABLES_DIR"
FIELD_TABLES_TEST = "FullyQualifiedName~S0TablesWarmUp"
# S0 P11 (D9-WP2 P-3): the game's terrain raster cache, kept between starts in the main repository's .local (the snapshot puts the game's
# PluginData back after each start); the tables warm-up reads the home raster's hash from it (REDEFINITION_S0_TERRAIN_DIR).
TERRAIN_REL = "GameData/ReDefinition/Atmospheres/PluginData/terrain"
TERRAIN_STORE_REL = (".local", "work", "s0", "terrain")
TERRAIN_VAR = "REDEFINITION_S0_TERRAIN_DIR"
# GPF-1 item 1 (D-GF-33): the raster's face size is compile-time (L0Cube.N); a build at another N than 256 keeps its rasters in its own
# store (terrain-<N>), so that branches at 256 and at 512 never overwrite each other's files (the game rejects another layout and rebuilds)
L0CUBE_SRC = ("src", "Atmospheres", "BodyParameters", "Raster", "L0Cube.cs")


def terrain_store_rel(repo):
    """The terrain store of the worktree's L0Cube.N: (.local, work, s0, terrain) at 256, (..., terrain-<N>) otherwise."""
    try:
        with open(os.path.join(repo, *L0CUBE_SRC), encoding="utf-8") as f:
            m = re.search(r"internal const int N = (\d+);", f.read())
        n = int(m.group(1)) if m else 256
    except OSError:
        n = 256
    return TERRAIN_STORE_REL if n == 256 else TERRAIN_STORE_REL[:-1] + ("terrain-%d" % n,)

# What a build deploys and what the worktree built: (worktree file, file in the KSP folder).
BUILD_ARTIFACTS = [
    ("build/ReDefinition.dll", "GameData/ReDefinition/Main/Plugins/ReDefinition.dll"),
    ("build/ReDefinition.Common.dll", "GameData/ReDefinition/Common/Plugins/ReDefinition.Common.dll"),
    ("build/ReDefinition.Planner.dll", "GameData/ReDefinition/Planner/Plugins/ReDefinition.Planner.dll"),
    ("build/ReDefinition.Dashboard.dll", "GameData/ReDefinition/Dashboard/Plugins/ReDefinition.Dashboard.dll"),
    ("build/ReDefinition.Atmospheres.dll", "GameData/ReDefinition/Atmospheres/Plugins/ReDefinition.Atmospheres.dll"),
    # The probes and the test tooling (cleanup 2 C, 2026-11-23): their own DLL, which the release never packs; without it no series probe runs.
    ("build/ReDefinition.Atmospheres.Probes.dll", "GameData/ReDefinition/Atmospheres/Plugins/ReDefinition.Atmospheres.Probes.dll"),
]
BUNDLE = ("build/atmospheres.shaders", "GameData/ReDefinition/Atmospheres/Shaders/atmospheres.shaders")
ATMO_PLUGINDATA = "GameData/ReDefinition/Atmospheres/PluginData"
SCATTERER_CONFIG = "GameData/scatterer/config/config.cfg"


class Refusal(Exception):
    """The run does not start (or does not go on) for a stated reason."""


# ---------------------------------------------------------------- small helpers

def sha256(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def ksp_running_tasklist():
    """Whether KSP_x64.exe runs, as tasklist sees it; False where tasklist cannot be run."""
    try:
        out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq KSP_x64.exe"], capture_output=True, text=True).stdout
    except OSError:
        return False
    return tasklist_has_ksp(out)


def tasklist_has_ksp(text):
    """Whether tasklist's output names KSP_x64.exe."""
    return "KSP_x64.exe" in text


def free_memory_gb():
    """Available physical memory in GB (Windows)."""
    import ctypes

    class Mem(ctypes.Structure):
        _fields_ = [("length", ctypes.c_ulong), ("load", ctypes.c_ulong), ("total", ctypes.c_ulonglong), ("avail", ctypes.c_ulonglong),
                    ("totalPage", ctypes.c_ulonglong), ("availPage", ctypes.c_ulonglong), ("totalVirtual", ctypes.c_ulonglong),
                    ("availVirtual", ctypes.c_ulonglong), ("ext", ctypes.c_ulonglong)]
    mem = Mem()
    mem.length = ctypes.sizeof(Mem)
    ctypes.windll.kernel32.GlobalMemoryStatusEx(ctypes.byref(mem))
    return mem.avail / 2 ** 30


def norm_name(name):
    """A series name as the probe compares it: K-pre, Kpre and kpre are the same."""
    return re.sub(r"[-_ ]", "", name).lower()


# ---------------------------------------------------------------- schema validation (the subset the schema file uses)

def validate_schema(data, schema, root, path="$"):
    """Errors of data against a schema node (type, enum, pattern, minimum, maximum, minItems, items, required, properties,
    additionalProperties, $ref into #/definitions)."""
    errors = []
    if "$ref" in schema:
        target = root
        for part in schema["$ref"].lstrip("#/").split("/"):
            target = target[part]
        return validate_schema(data, target, root, path)
    if "enum" in schema and data not in schema["enum"]:
        errors.append("%s: %r is not one of %s" % (path, data, schema["enum"]))
        return errors
    kind = schema.get("type")
    if kind:
        ok = {"object": isinstance(data, dict), "array": isinstance(data, list), "string": isinstance(data, str),
              "boolean": isinstance(data, bool), "integer": isinstance(data, int) and not isinstance(data, bool),
              "number": isinstance(data, (int, float)) and not isinstance(data, bool)}[kind]
        if not ok:
            return ["%s: expected %s, got %s" % (path, kind, type(data).__name__)]
    if isinstance(data, str) and "pattern" in schema and not re.search(schema["pattern"], data):
        errors.append("%s: %r does not match %s" % (path, data, schema["pattern"]))
    if isinstance(data, (int, float)) and not isinstance(data, bool):
        if "minimum" in schema and data < schema["minimum"]:
            errors.append("%s: %r is below %r" % (path, data, schema["minimum"]))
        if "maximum" in schema and data > schema["maximum"]:
            errors.append("%s: %r is above %r" % (path, data, schema["maximum"]))
    if isinstance(data, list):
        if "minItems" in schema and len(data) < schema["minItems"]:
            errors.append("%s: fewer than %d items" % (path, schema["minItems"]))
        if "items" in schema:
            for i, item in enumerate(data):
                errors += validate_schema(item, schema["items"], root, "%s[%d]" % (path, i))
    if isinstance(data, dict):
        for key in schema.get("required", []):
            if key not in data:
                errors.append("%s: missing %s" % (path, key))
        props = schema.get("properties", {})
        for key, value in data.items():
            if key in props:
                errors += validate_schema(value, props[key], root, "%s.%s" % (path, key))
            elif schema.get("additionalProperties") is False:
                errors.append("%s: unknown key %s" % (path, key))
    return errors


# ---------------------------------------------------------------- series definitions

def read_json(path):
    with open(path, "r", encoding="utf-8") as f:
        return json.load(f)


def load_schema(repo):
    return read_json(os.path.join(repo, "tests", "series", "schema.json"))


def series_path(repo, name):
    return os.path.join(repo, "tests", "series", name + ".json")


def check_definition(defn, rows_by_package, schema):
    """Errors of a series definition (already merged with its row files): schema, unique ids, thresholds, names in the rows."""
    errors = validate_schema(defn, schema, schema)
    if errors:
        return errors
    pin_lists = [("settings", defn.get("settings", []))] + [("starts[%s].settings" % s.get("id"), s.get("settings", [])) for s in defn["starts"]]
    for where, entries in pin_lists:
        for i, entry in enumerate(entries):
            for key, value in entry["set"].items():
                if not re.match(r"^[A-Za-z0-9_.]+$", key) or isinstance(value, (dict, list)) or value is None:
                    errors.append("%s[%d]: %s must be a plain key with a string, number or boolean value" % (where, i, key))
    ids = [s["id"] for s in defn["starts"]]
    if len(set(ids)) != len(ids):
        errors.append("starts: duplicate id")
    sections = [s["id"] for s in defn.get("sections", [])]
    if len(set(sections)) != len(sections):
        errors.append("sections: duplicate id")
    seen = set()
    for i, row in enumerate(defn.get("rows", [])):
        where = "rows[%d] %s" % (i, row.get("metric"))
        if "start" in row and row["start"] not in ids:
            errors.append("%s: unknown start %s" % (where, row["start"]))
        if "section" in row and sections and row["section"] not in sections:
            errors.append("%s: unknown section %s" % (where, row["section"]))
        if "min" in row and "max" in row and row["min"] > row["max"]:
            errors.append("%s: min above max" % where)
        if "equals" in row and ("min" in row or "max" in row):
            errors.append("%s: equals with min or max" % where)
        if "tolerance" in row and "equals" not in row:
            errors.append("%s: tolerance without equals" % where)
        key = (row["metric"], row.get("start"), row.get("variant"))
        if key in seen:
            errors.append("%s: duplicate row" % where)
        seen.add(key)
    return errors


def load_series(repo, name):
    """The series definition with the rows of all row files merged in. Returns (definition, errors)."""
    schema = load_schema(repo)
    path = series_path(repo, name)
    if not os.path.exists(path):
        raise Refusal("no series definition " + path)
    defn = read_json(path)
    errors = []
    if defn.get("name") != name:
        errors.append("name %r does not match the file %s" % (defn.get("name"), name))
    rows_dir = os.path.join(repo, "tests", "series", "rows")
    if os.path.isdir(rows_dir):
        for fname in sorted(os.listdir(rows_dir)):
            if not fname.endswith(".json"):
                continue
            rpath = os.path.join(rows_dir, fname)
            try:
                rows = read_json(rpath)
            except ValueError as e:
                errors.append("%s: not JSON (%s)" % (fname, e))
                continue
            sub = dict(schema["definitions"]["rowFile"])
            errs = validate_schema(rows, sub, schema, fname)
            errors += errs
            if errs:
                continue
            for row in rows["rows"]:
                if row.get("series") != name:
                    continue
                row = dict(row)
                row.pop("series", None)
                row.setdefault("package", rows["package"])
                defn.setdefault("rows", []).append(row)
    sections = [s["id"] for s in defn.get("sections", [])]
    for row in defn.get("rows", []):
        if "section" not in row:
            row["section"] = row.get("package") if row.get("package") in sections else (sections[0] if sections else "main")
    errors += check_definition(defn, None, schema)
    # The scene-path keys of the series are the defaults of its starts (a start's own key wins).
    for key in SCENE_PATH_KEYS:
        if key in defn:
            for st in defn.get("starts", []):
                st.setdefault(key, defn[key])
    return defn, errors


# ---------------------------------------------------------------- the log

RESULT_RE = re.compile(r"ATMORESULT\s*(\{.*\})\s*$")
PROBE_RE = re.compile(r"Probe:\s*(PASSED|FAILED)")
# A fault of a side task of the probe (the pictures of K-T2) that does not fail the series: "Probe: warning <name>: <detail>".
# The marks of a start's log that the phase timing looks for: the scene change into the flight, the probe's own lines.
FLIGHT_RE = re.compile(r"Probe: in flight|Scene Change\s*:.*->\s*FLIGHT")
PROBE_LINE_RE = re.compile(r"Probe: ")
PROBE_WARNING_RE = re.compile(r"Probe: warning (\S+): (.*)$")


def parse_log(text, series):
    """The ATMORESULT lines of one series and the probe's verdict in a log. Returns (results, warnings, verdict) where verdict is
    'PASSED', 'FAILED' or None. A malformed line is ignored with a warning."""
    results, warnings = [], []
    verdict = None
    want = norm_name(series)
    for number, line in enumerate(text.splitlines(), 1):
        m = PROBE_RE.search(line)
        if m:
            verdict = "FAILED" if (m.group(1) == "FAILED" or verdict == "FAILED") else "PASSED"
        m = PROBE_WARNING_RE.search(line)
        if m:
            warnings.append("probe warning %s: %s" % (m.group(1), m.group(2).strip()))
            continue
        if "ATMORESULT" not in line:
            continue
        m = RESULT_RE.search(line)
        if not m:
            warnings.append("line %d: ATMORESULT without a JSON object" % number)
            continue
        try:
            obj = json.loads(m.group(1))
        except ValueError:
            warnings.append("line %d: malformed ATMORESULT JSON ignored" % number)
            continue
        if not isinstance(obj, dict) or "metric" not in obj or "value" not in obj or not isinstance(obj["metric"], str):
            warnings.append("line %d: ATMORESULT without metric and value ignored" % number)
            continue
        if norm_name(str(obj.get("series", ""))) != want:
            continue
        results.append({"metric": obj["metric"], "value": obj["value"], "variant": obj.get("variant"), "line": number})
    return results, warnings, verdict


def metric_results(repo, defn, texts):
    """The result lines the series' metric scripts ("metrics": [{"script": "tools/..."}]) compute from the logs of all starts, texts being
    {start id: log text}. A script defines series_results(texts) -> [{metric, value, variant}] and may fill a module list NOTES.
    Returns (results, notes, failures); a script that cannot run or answers wrongly is a failure of the run, not a silent gap."""
    results, notes, failures = [], [], []
    for item in defn.get("metrics", []):
        path = os.path.join(repo, *item["script"].split("/"))
        try:
            spec = importlib.util.spec_from_file_location("atmo_metric_" + re.sub(r"\W", "_", item["script"]), path)
            module = importlib.util.module_from_spec(spec)
            spec.loader.exec_module(module)
            for r in module.series_results(texts):
                if not isinstance(r, dict) or "metric" not in r or r.get("value") is None:
                    continue
                results.append({"metric": r["metric"], "value": r["value"], "variant": r.get("variant"), "line": 0})
            notes += list(getattr(module, "NOTES", []))
        except Exception as e:  # a metric script is code of the series: its failure fails the run with the reason
            failures.append(("metrics@" + item["script"], "%s: %s" % (type(e).__name__, e)))
    return results, notes, failures


# ---------------------------------------------------------------- evaluation and the table

def number_of(value):
    if isinstance(value, bool):
        return 1.0 if value else 0.0
    if isinstance(value, (int, float)):
        return float(value)
    return None


def threshold_text(row):
    if "equals" in row:
        t = row.get("tolerance", 0)
        return "== %g%s" % (row["equals"], " +-%g" % t if t else "")
    if "min" in row and "max" in row:
        return "[%g, %g]" % (row["min"], row["max"])
    if "min" in row:
        return ">= %g" % row["min"]
    if "max" in row:
        return "<= %g" % row["max"]
    return "present"


def aggregate(values, how):
    if how == "min":
        return min(values)
    if how == "max":
        return max(values)
    if how == "mean":
        return sum(values) / len(values)
    if how == "sum":
        return sum(values)
    if how == "count":
        return float(len(values))
    return values[-1]


def evaluate_row(row, results):
    """(value text, status) of one row against the results of the starts. status: PASS, FAIL or SKIP."""
    cands = [r for r in results if r["metric"] == row["metric"] and (row.get("start") is None or r.get("start") == row["start"])
             and (row.get("variant") is None or r.get("variant") == row["variant"])]
    if not cands:
        return "(no line)", ("FAIL" if row.get("required", True) else "SKIP")
    how = row.get("agg", "last")
    numbers = [number_of(r["value"]) for r in cands]
    if any(n is None for n in numbers):
        if how != "count" and ("min" in row or "max" in row or "equals" in row):
            return str(cands[-1]["value"]), "FAIL"
        if how != "count":
            return str(cands[-1]["value"]), "PASS"
        numbers = [0.0 for _ in cands]
    value = aggregate(numbers, how)
    ok = True
    if "equals" in row:
        ok = abs(value - row["equals"]) <= row.get("tolerance", 0) + 1e-12
    if "min" in row and value < row["min"]:
        ok = False
    if "max" in row and value > row["max"]:
        ok = False
    return "%.6g" % value, ("PASS" if ok else "FAIL")


def evaluate(defn, results, verdicts, extra_failures=(), ran=None):
    """The table: a list of dicts (section, metric, value, threshold, status), and whether the series passed. Rows bound to a start
    that did not run (ran lists the ones that did) are left out."""
    sections = [s["id"] for s in defn.get("sections", [])] or ["main"]
    titles = {s["id"]: s.get("title", s["id"]) for s in defn.get("sections", [])}
    table = []
    for sec in sections:
        for row in defn.get("rows", []):
            if row.get("section", sections[0]) != sec:
                continue
            if ran is not None and row.get("start") is not None and row["start"] not in ran:
                continue
            value, status = evaluate_row(row, results)
            label = row["metric"] + ("@" + row["start"] if row.get("start") else "") + ("#" + row["variant"] if row.get("variant") else "")
            table.append({"section": titles.get(sec, sec), "metric": label, "value": value, "threshold": threshold_text(row), "status": status})
    if defn.get("expectProbeLine", True):
        for sid, verdict in verdicts.items():
            table.append({"section": "probe", "metric": "Probe@" + sid, "value": verdict or "(no line)", "threshold": "PASSED",
                          "status": "PASS" if verdict == "PASSED" else "FAIL"})
    for name, why in extra_failures:
        table.append({"section": "run", "metric": name, "value": why, "threshold": "ok", "status": "FAIL"})
    ok = bool(table) and all(r["status"] in ("PASS", "SKIP") for r in table)
    return table, ok


def format_table(series, table, unlisted=()):
    lines = ["Series %s" % series, "%-52s %-16s %-18s %s" % ("metric", "value", "threshold", "result"), "-" * 96]
    last = None
    for r in table:
        if r["section"] != last:
            last = r["section"]
            lines.append("== %s" % last)
        lines.append("%-52s %-16s %-18s %s" % (r["metric"][:52], str(r["value"])[:16], r["threshold"][:18], r["status"]))
    if unlisted:
        lines.append("== lines without a row (not judged): " + ", ".join(sorted(unlisted)[:20]) + (" ..." if len(unlisted) > 20 else ""))
    lines.append("-" * 96)
    lines.append("RESULT: %s" % ("PASS" if all(r["status"] != "FAIL" for r in table) and table else "FAIL"))
    return "\n".join(lines)


# ---------------------------------------------------------------- side files, profile, mod sets, VM

class Snapshot:
    """Side files put back byte for byte: folders are mirrored (files made since are removed), single files restored or removed."""

    def __init__(self, ksp, store):
        self.ksp = ksp
        self.store = store
        self.dirs = []
        self.files = []
        self.manifest = {}

    def path(self, rel):
        return os.path.join(self.ksp, *rel.replace("\\", "/").split("/"))

    def add_dir(self, rel):
        if rel not in self.dirs:
            self.dirs.append(rel)

    def add_file(self, rel):
        if rel not in self.files:
            self.files.append(rel)

    def take(self):
        """Copies the protected paths into the store and records their hashes."""
        for rel in self.dirs:
            live = self.path(rel)
            if not os.path.isdir(live):
                continue
            for root, _dirs, names in os.walk(live):
                for n in names:
                    src = os.path.join(root, n)
                    r = os.path.relpath(src, self.ksp)
                    dst = os.path.join(self.store, r)
                    os.makedirs(os.path.dirname(dst), exist_ok=True)
                    shutil.copy2(src, dst)
                    self.manifest[r] = sha256(src)
        for rel in self.files:
            live = self.path(rel)
            if os.path.isfile(live):
                r = os.path.relpath(live, self.ksp)
                dst = os.path.join(self.store, r)
                os.makedirs(os.path.dirname(dst), exist_ok=True)
                shutil.copy2(live, dst)
                self.manifest[r] = sha256(live)

    def restore(self):
        """Puts the protected paths back. Returns the list of mismatches left (empty when every file equals its original)."""
        for rel in self.dirs:
            live = self.path(rel)
            prefix = os.path.normpath(rel)
            if os.path.isdir(live):
                for root, _dirs, names in os.walk(live):
                    for n in names:
                        p = os.path.join(root, n)
                        if os.path.relpath(p, self.ksp) not in self.manifest:
                            os.remove(p)
            for r, digest in self.manifest.items():
                if os.path.normpath(r).startswith(prefix + os.sep) or os.path.normpath(r) == prefix:
                    self._put_back(r, digest)
        for rel in self.files:
            live = self.path(rel)
            r = os.path.relpath(live, self.ksp)
            if r in self.manifest:
                self._put_back(r, self.manifest[r])
            elif os.path.isfile(live):
                os.remove(live)
        bad = []
        for r, digest in self.manifest.items():
            live = os.path.join(self.ksp, r)
            if not os.path.isfile(live) or sha256(live) != digest:
                bad.append(r)
        return bad

    def _put_back(self, r, digest):
        live = os.path.join(self.ksp, r)
        if os.path.isfile(live) and sha256(live) == digest:
            return
        os.makedirs(os.path.dirname(live), exist_ok=True)
        shutil.copy2(os.path.join(self.store, r), live)


def tree_files(root):
    """The files under a folder, relative to it, with forward slashes."""
    out = []
    for r, _d, names in os.walk(root):
        for n in names:
            out.append(os.path.relpath(os.path.join(r, n), root).replace("\\", "/"))
    return sorted(out)


def apply_profile(cache, ksp):
    """Copies the files of the profile cache over the KSP folder (the Medium settings of the mods). KSPCF's texture cache files are
    never copied: a bare index without its data files made the loader of K-T2 starts 37 and 38 fail. Returns the skipped files."""
    skipped = []
    for rel in tree_files(cache):
        if is_texture_cache_file(rel):
            skipped.append(rel)
            print("apply_profile: skipped %s (KSPCF texture cache files are not injected)" % rel, flush=True)
            continue
        dst = os.path.join(ksp, *rel.split("/"))
        os.makedirs(os.path.dirname(dst), exist_ok=True)
        shutil.copy2(os.path.join(cache, *rel.split("/")), dst)
    return skipped


def is_texture_cache_file(rel):
    """Whether a path relative to the KSP folder (or the profile cache) is KSPCF's PNG texture cache: the index or a data file."""
    low = rel.replace("\\", "/").lower()
    return low.endswith("/texturedata.json") or low == "texturedata.json" or "/texturecache/" in "/" + low or low.endswith("/texturecache")


def settings_text(value):
    """A settings value as the files write it (True/False capitalised)."""
    return str(value)


def merge_settings(*lists):
    """Merges pin lists (series-wide first, then a start's own): per file, a later list adds keys and overrides the value of a key
    an earlier one set. Returns a new list of {"file", "set"} entries, one per file, in order of first appearance."""
    merged = {}
    for entries in lists:
        for entry in entries or []:
            merged.setdefault(entry["file"], {}).update(entry["set"])
    return [{"file": f, "set": dict(keys)} for f, keys in merged.items()]


def effective_settings(defn, st):
    """The pins one start runs with: the series' pins, overridden and extended by the start's own ("settings" of the start)."""
    return merge_settings(defn.get("settings"), st.get("settings"))


def apply_settings(ksp, settings):
    """Pins the keys a series names ("settings" in its definition): each key must already stand in the file as 'key = value'
    (first match, indent kept). Returns the lines written, 'file: key = value'. Raises Refusal for a missing file or key."""
    written = []
    for entry in settings or []:
        path = os.path.join(ksp, *entry["file"].split("/"))
        if not os.path.isfile(path):
            raise Refusal("the series pins settings in %s, which does not exist" % entry["file"])
        with open(path, "r", encoding="utf-8", newline="") as f:
            lines = f.read().split("\n")
        for key, value in entry["set"].items():
            hit = None
            for i, line in enumerate(lines):
                m = re.match(r"^(\s*)%s\s*=" % re.escape(key), line)
                if m:
                    hit = i
                    lines[i] = "%s%s = %s%s" % (m.group(1), key, settings_text(value), "\r" if line.endswith("\r") else "")
                    break
            if hit is None:
                raise Refusal("the series pins %s in %s, which has no such key" % (key, entry["file"]))
            written.append("%s: %s = %s" % (entry["file"], key, settings_text(value)))
        with open(path, "w", encoding="utf-8", newline="") as f:
            f.write("\n".join(lines))
    return written


def clean_side_files(ksp):
    """Removes the side files the Atmospheres left in their PluginData (checkpoints, caches); settings.cfg stays. Returns the count."""
    folder = os.path.join(ksp, *ATMO_PLUGINDATA.split("/"))
    count = 0
    if not os.path.isdir(folder):
        return 0
    for root, _d, names in os.walk(folder):
        for n in names:
            if os.path.normcase(os.path.join(root, n)) == os.path.normcase(os.path.join(folder, "settings.cfg")):
                continue
            os.remove(os.path.join(root, n))
            count += 1
    return count


class ModSets:
    """Moves the GameData folders of mods out of GameData (into <ksp>/_atmo_disabled, a rename on the same volume) and back. The journal
    in that folder lets modset-restore put them back after a crash of the runner."""

    def __init__(self, ksp, ksp_running, folders=None):
        self.ksp = ksp
        self.running = ksp_running
        self.folders = folders or MOD_FOLDERS
        self.store = os.path.join(ksp, DISABLED_DIR)
        self.journal = os.path.join(self.store, "journal.json")

    def pending(self):
        return os.path.exists(self.journal)

    def disable(self, names):
        if not names:
            return []
        if self.running():
            raise Refusal("KSP_x64 runs; mod folders are not moved while it does")
        if self.pending():
            raise Refusal("an earlier run left mod folders in %s; run: atmo_series.py modset-restore" % self.store)
        unknown = [n for n in names if n not in self.folders]
        if unknown:
            raise Refusal("unknown mod set name(s): " + ", ".join(unknown))
        os.makedirs(self.store, exist_ok=True)
        moved = []
        self._write(moved)
        for name in names:
            for folder in self.folders[name]:
                src = os.path.join(self.ksp, "GameData", folder)
                dst = os.path.join(self.store, folder)
                if os.path.exists(src):
                    os.makedirs(os.path.dirname(dst), exist_ok=True)  # an entry below GameData's top level (OwnCloudsCfg)
                    os.rename(src, dst)
                    moved.append([folder, name])
                    self._write(moved)
        return moved

    def restore(self):
        """Moves everything back. Raises where KSP still runs (after a wait) or a folder cannot go back."""
        if not self.pending():
            return []
        deadline = time.time() + 30
        while self.running() and time.time() < deadline:
            time.sleep(0.5)
        if self.running():
            raise Refusal("KSP_x64 still runs; mod folders stay in %s (atmo_series.py modset-restore puts them back)" % self.store)
        moved = read_json(self.journal)
        back = []
        for folder, _name in reversed(moved):
            src = os.path.join(self.store, folder)
            dst = os.path.join(self.ksp, "GameData", folder)
            if os.path.exists(src):
                if os.path.exists(dst):
                    raise Refusal("cannot put back %s: %s exists" % (folder, dst))
                os.makedirs(os.path.dirname(dst), exist_ok=True)
                os.rename(src, dst)
                back.append(folder)
        os.remove(self.journal)
        # the folders an entry below GameData's top level left in the store (empty after the moves back)
        for r, dirs, names in os.walk(self.store, topdown=False):
            if not names and not os.listdir(r) and os.path.normcase(r) != os.path.normcase(self.store):
                try:
                    os.rmdir(r)
                except OSError:
                    pass
        try:
            os.rmdir(self.store)
        except OSError:
            pass
        return back

    def _write(self, moved):
        with open(self.journal, "w", encoding="utf-8") as f:
            json.dump(moved, f)


class VmControl:
    """The game-server VM: stopped before the run when it runs, started again after. A failing command is a warning; the memory check
    decides whether the run can go on."""

    def __init__(self, name="gameserver", runner=None, log=print):
        self.name = name
        self.run = runner or self._powershell
        self.log = log
        self.stopped = False

    @staticmethod
    def _powershell(command):
        r = subprocess.run(["powershell", "-NoProfile", "-Command", command], capture_output=True, text=True, timeout=300)
        return r.returncode, r.stdout.strip()

    def begin(self):
        try:
            code, out = self.run("(Get-VM -Name %s).State" % self.name)
        except (OSError, subprocess.TimeoutExpired) as e:
            self.log("VM: state unknown (%s); left alone" % e)
            return
        if code != 0:
            self.log("VM: state unknown (exit %s); left alone" % code)
            return
        if "Running" not in out:
            self.log("VM: %s is not running (%s); left alone" % (self.name, out or "?"))
            return
        try:
            code, out = self.run("Stop-VM -Name %s -Force" % self.name)
        except (OSError, subprocess.TimeoutExpired) as e:
            self.log("VM: stop failed (%s)" % e)
            return
        if code != 0:
            self.log("VM: stop failed (exit %s) %s" % (code, out))
            return
        self.stopped = True
        self.log("VM: %s stopped" % self.name)

    def end(self):
        if not self.stopped:
            return
        try:
            code, out = self.run("Start-VM -Name %s" % self.name)
            self.log("VM: %s started again" % self.name if code == 0 else "VM: start failed (exit %s) %s" % (code, out))
        except (OSError, subprocess.TimeoutExpired) as e:
            self.log("VM: start failed (%s)" % e)
        self.stopped = False


# ---------------------------------------------------------------- phase timing

def format_phases(phases, title="phases"):
    """The compact table of the phases of a start: name and seconds, with the total."""
    rows = [(n, "%.1f" % sec) for n, sec in phases] + [("total", "%.1f" % sum(sec for _n, sec in phases))]
    width = max(len(n) for n, _s in rows)
    return "\n".join([title] + ["  %-*s %8s s" % (width, n, v) for n, v in rows])


def idle_warning(wall_seconds, unity_seconds, margin=BUNDLE_IDLE_MARGIN_SECONDS):
    """The WARN line when the bundle build's wall time exceeds, by more than the margin, the time Unity's log says the build took; None else."""
    if unity_seconds is None or wall_seconds - unity_seconds <= margin:
        return None
    return "WARN: the bundle build took %.0f s of wall time but Unity's log ends after %.0f s: about %.0f s idle (lock wait, a slow start of powershell or Unity, or a hung quit)" % (
        wall_seconds, unity_seconds, wall_seconds - unity_seconds)


class LogMarks(threading.Thread):
    """Watches the log of a running start and records, with the clock, when it first had a line, the flight scene, a probe line and the
    probe's verdict. Reads only what was appended."""

    def __init__(self, path, clock=time.time, poll=0.5):
        super().__init__(daemon=True)
        self.path, self.clock, self.poll = path, clock, poll
        self.marks = {}
        self.stop_event = threading.Event()
        self.offset = 0
        self.rest = ""

    def step(self):
        try:
            with open(self.path, "rb") as f:
                f.seek(self.offset)
                data = f.read()
        except OSError:
            return
        if not data:
            return
        self.offset += len(data)
        now = self.clock()
        self.marks.setdefault("first", now)
        lines = (self.rest + data.decode("utf-8", errors="replace")).split("\n")
        self.rest = lines.pop()
        for line in lines:
            for key, rx in (("flight", FLIGHT_RE), ("probe", PROBE_LINE_RE), ("verdict", PROBE_RE)):
                if key not in self.marks and rx.search(line):
                    self.marks[key] = now

    def run(self):
        while not self.stop_event.is_set():
            self.step()
            self.stop_event.wait(self.poll)

    def finish(self):
        self.stop_event.set()
        self.join(5)
        self.step()


def launch_phases(t0, marks, end):
    """The game's phases of one start from the clock readings: launch to the first log line, game start to the flight scene (only where
    the log shows it), the probe from its first line to the verdict, the game's exit from the verdict to the end of the launch call."""
    out = []
    first, flight, probe, verdict = (marks.get(k) for k in ("first", "flight", "probe", "verdict"))
    out.append(("game launch to first log line", (first if first is not None else end) - t0))
    if first is not None and flight is not None:
        out.append(("game start to FLIGHT", flight - first))
    if probe is not None and verdict is not None:
        out.append(("probe", verdict - probe))
    if verdict is not None:
        out.append(("game exit", end - verdict))
    return out


# ---------------------------------------------------------------- build and launch

def start_selected(only_start, sid):
    """Whether --start selects the start sid: no --start selects every start, else one id or several separated by commas (run in the series' order inside
    one GPU lock, so nothing else measures or builds between them). The same rule as atmo_preflight.start_selected."""
    return only_start is None or sid in [x.strip() for x in only_start.split(",")]


def run_configuration(defn, starts):
    """The build configuration of a run: a start's own "configuration" over the series' (default Debug). The run builds once, so the
    selected starts must agree; returns (configuration, None) or (None, the refusal text)."""
    configs = sorted({s.get("configuration", defn.get("configuration", "Debug")) for s in starts})
    if len(configs) > 1:
        return None, "the selected starts ask for different build configurations (%s); run them separately" % ", ".join(
            "%s %s" % (s["id"], s.get("configuration", defn.get("configuration", "Debug"))) for s in starts)
    return (configs[0] if configs else defn.get("configuration", "Debug")), None


def build_command(repo, ksp, dotnet, configuration="Debug"):
    """The command line of the build with deploy, in the given configuration."""
    return [dotnet, "build", os.path.join(repo, "src", "ReDefinition.csproj"), "-c", configuration, "-nologo", "-v:minimal",
            "-p:KspRoot=" + ksp]


def build_with_deploy(repo, ksp, dotnet, configuration="Debug"):
    """Builds src/ReDefinition.csproj of the worktree with the default deploy into the KSP folder, in the given configuration (Debug
    unless the series definition says "configuration": "Release"). Returns the exit code."""
    return subprocess.call(build_command(repo, ksp, dotnet, configuration), cwd=repo)


def build_bundle_with_lock(repo, ksp, who):
    """Builds build/atmospheres.shaders of the worktree with Unity in batch mode (tools/build_atmospheres_bundle.ps1) inside the
    unity lock, which is a second lock next to the gpu lock the run already holds. Returns the exit code."""
    out = os.path.join(repo, *BUNDLE[0].split("/"))
    os.makedirs(os.path.dirname(out), exist_ok=True)
    path = gpu_lock.lock_path("unity")
    info = gpu_lock.wait_acquire(path, who, 25, False, "unity", os.getpid(), "build_atmospheres_bundle")
    try:
        command = ["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", os.path.join(repo, "tools", "build_atmospheres_bundle.ps1"),
                   "-Ksp", ksp, "-Output", out]
        return subprocess.call(command, cwd=repo)
    finally:
        gpu_lock.release(path, who, os.getpid(), info["since"])


# GATE-DATA-REUSE (g): what the shader bundle is built from. The bundle is reused when these files and the bundle are unchanged since the
# last successful build; Unity's own incremental build took 12 s on a no-op, a shader change 769 s (k20b, 2026-12-21).
BUNDLE_INPUT_DIRS = (("unity", "Assets"), ("unity", "ProjectSettings"), ("unity", "Packages"))
BUNDLE_INPUT_FILES = (("tools", "build_atmospheres_bundle.ps1"),)
BUNDLE_STAMP = BUNDLE[0] + ".inputs.json"


def files_digest(root, dirs, files=(), suffixes=None, skip_dirs=("bin", "obj", "Library", "Temp")):
    """SHA-256 over the relative path and the content of every file below root/<dir> (optionally only the given suffixes) and of the named
    files; None when none of the folders exists."""
    h = hashlib.sha256()
    found = False
    for d in dirs:
        base = os.path.join(root, *d)
        if not os.path.isdir(base):
            continue
        found = True
        for here, sub, names in os.walk(base):
            sub[:] = sorted(s for s in sub if s not in skip_dirs)
            for n in sorted(names):
                if suffixes and not n.endswith(suffixes):
                    continue
                p = os.path.join(here, n)
                h.update(os.path.relpath(p, root).replace("\\", "/").encode("utf-8") + b"\0" + sha256(p).encode("ascii"))
    for f in files:
        p = os.path.join(root, *f)
        if os.path.isfile(p):
            h.update("/".join(f).encode("utf-8") + b"\0" + sha256(p).encode("ascii"))
    return h.hexdigest() if found else None


def bundle_inputs_digest(repo):
    """The digest of the bundle's inputs (unity/Assets, ProjectSettings, Packages, the build script); None without unity/Assets."""
    if not os.path.isdir(os.path.join(repo, "unity", "Assets")):
        return None
    return files_digest(repo, BUNDLE_INPUT_DIRS, BUNDLE_INPUT_FILES)


def bundle_current(repo, digest):
    """Whether build/atmospheres.shaders was built from the inputs with this digest and is unchanged since (its stamp)."""
    bundle, stamp = os.path.join(repo, *BUNDLE[0].split("/")), os.path.join(repo, *BUNDLE_STAMP.split("/"))
    if not digest or not os.path.isfile(bundle) or not os.path.isfile(stamp):
        return False
    try:
        s = read_json(stamp)
    except (OSError, ValueError):
        return False
    return s.get("inputs") == digest and s.get("bundle") == sha256(bundle)


def write_bundle_stamp(repo, digest):
    with open(os.path.join(repo, *BUNDLE_STAMP.split("/")), "w", encoding="utf-8") as f:
        json.dump({"inputs": digest, "bundle": sha256(os.path.join(repo, *BUNDLE[0].split("/"))), "time": time.strftime("%Y-%m-%d %H:%M:%S")}, f)


GPU_PROCESSES = ("KSP_x64.exe", "WeatherPlayer.exe")


def gpu_process_running():
    """The name of a running game or weather player (a GPU measurement), or None; None where tasklist cannot be run."""
    for name in GPU_PROCESSES:
        try:
            out = subprocess.run(["tasklist", "/FI", "IMAGENAME eq " + name], capture_output=True, text=True).stdout
        except OSError:
            return None
        if name in out:
            return name
    return None


BUNDLE_WAIT_LIMIT_S = 180 * 60  # as gpu_lock.wait_acquire's default wait


def launch_game(ksp, args, timeout, log_path, exe_prefix=None, grace=PROBE_GRACE_SECONDS, poll=2.0):
    """Starts the game from its folder and waits: until it quits, until the probe's verdict line has been in the log for the grace
    time, or until the timeout. Returns (how it ended, exit code or None)."""
    command = (exe_prefix or [os.path.join(ksp, "KSP_x64.exe")]) + args
    # A start that names several probes (-atmoProbe A,B) ends after the verdict line of each of them.
    expected = 1
    if "-atmoProbe" in args and args.index("-atmoProbe") + 1 < len(args):
        expected = max(1, len([p for p in args[args.index("-atmoProbe") + 1].split(",") if p.strip()]))
    proc = subprocess.Popen(command, cwd=ksp, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
    stop = threading.Event()
    foreground = None
    if exe_prefix is None:
        try:
            # Frame generation produces nothing while the game's window is not in front: the benchmark tool's helper keeps it there.
            from benchmark_matrix_lib.install import Foreground
            foreground = Foreground(proc.pid)
        except Exception:
            foreground = None
    if foreground is not None and not os.environ.get("REDEFINITION_BENCH_NO_FOREGROUND"):
        def keep():
            while not stop.wait(2.0):
                try:
                    foreground.keep()
                except Exception:
                    pass
        threading.Thread(target=keep, daemon=True).start()
    started = time.time()
    verdict_at = None
    guard = atmo_logguard.LogGuard(started)
    tail = atmo_logguard.LogTail(log_path)
    try:
        while True:
            code = proc.poll()
            if code is not None:
                return "quit", code
            now = time.time()
            reason = guard.feed_text(tail.read_new(), now)
            if reason:
                gpu_lock.kill_tree(proc.pid)
                proc.wait()
                return "aborted: " + reason, None
            if now - started > timeout:
                gpu_lock.kill_tree(proc.pid)
                proc.wait()
                return "timeout after %d s" % timeout, None
            try:
                with open(log_path, "r", encoding="utf-8", errors="replace") as f:
                    seen = len(PROBE_RE.findall(f.read())) >= expected
            except OSError:
                seen = False
            if seen and verdict_at is None:
                verdict_at = now
            if verdict_at is not None and now - verdict_at > grace:
                gpu_lock.kill_tree(proc.pid)
                proc.wait()
                return "ended after the verdict line", None
            time.sleep(poll)
    finally:
        stop.set()
        if proc.poll() is None:
            gpu_lock.kill_tree(proc.pid)


# ---------------------------------------------------------------- the runner

def plan_args(name, st):
    """The command line arguments of one start (what Runner.execute passes to KSP_x64.exe). The default window size only where the
    start names none: a switch twice on the command line has no documented winner."""
    args = ["-popupwindow"]
    if "-screen-width" not in st.get("probeArgs", []):
        args += ["-screen-width", "1600", "-screen-height", "900"]
    args += ["-atmoSeries", name, "-atmoStart", st["id"]]
    if st.get("variants"):
        args += ["-atmoVariants", ",".join(st["variants"])]
    args += st.get("probeArgs", [])
    if st.get("viaSpaceCentre") and VIA_SPACE_CENTRE_ARG not in args:
        args.append(VIA_SPACE_CENTRE_ARG)
    return args


def warm_tables_command(repo, dotnet):
    """The S0 tables warm-up (D-TABLES-1): the env-gated test S0TablesWarmUp, built in Release without deploy. dotnet test is called
    directly, not through tools/dotnet_test.py, which waits while an exclusive lock is held (the runner holds it)."""
    project = os.path.join(repo, "tests", "ReDefinition.Tests", "ReDefinition.Tests.csproj")
    return [dotnet, "test", project, "-c", "Release", "-p:DeployToGameData=false", "--filter", FIELD_TABLES_TEST]


WARM_TABLES_TIMEOUT_S = 900  # the test build + a cold calibration took 120 s on 2026-12-10 (112.6 s calibration); ~7x margin


def warm_tables_result(store, since):
    """Whether the warm-up wrote its note after `since` and the tables file it names stands in the store: (ok, why)."""
    note = os.path.join(store, "warm-up.txt")
    if not os.path.isfile(note) or os.path.getmtime(note) < since:
        return False, "no warm-up note written (did the filter match the test?)"
    with open(note, "r", encoding="utf-8") as f:
        text = f.read()
    m = re.search(r"file (field-tables-[0-9a-f]{16}\.bin)", text)
    if not m or not os.path.isfile(os.path.join(store, m.group(1))):
        return False, "the note names no tables file in the store: " + text.strip()
    return True, text.strip()


def warm_tables(repo, dotnet, store, run=subprocess.run, timeout=WARM_TABLES_TIMEOUT_S, terrain_store=None):
    """Runs the warm-up into the store (P08-CHECK N3: with a time limit; exit 0 counts only with a fresh note and its tables file).
    S0 P11: with terrain_store the warm-up reads the home raster's hash from it (the game's definition hash).
    Returns 0 or a non-zero code (124 on the time limit, 3 when no test wrote the note)."""
    os.makedirs(store, exist_ok=True)
    env = dict(os.environ)
    env[FIELD_TABLES_VAR] = store
    if terrain_store:
        env[TERRAIN_VAR] = terrain_store
    since = time.time() - 1.0
    try:
        code = run(warm_tables_command(repo, dotnet), cwd=repo, env=env, timeout=timeout).returncode
    except subprocess.TimeoutExpired:
        print("tables warm-up: no end within %d s" % timeout, flush=True)
        return 124
    if code != 0:
        return code
    ok, why = warm_tables_result(store, since)
    print("tables warm-up: " + why, flush=True)
    return 0 if ok else 3


def tables_into_game(store, ksp):
    """Copies the store's table files into the game's cache folder (after the side files were cleaned). Returns the names copied."""
    dst = os.path.join(ksp, *FIELD_TABLES_REL.split("/"))
    copied = []
    if not os.path.isdir(store):
        return copied
    for name in sorted(os.listdir(store)):
        if name.startswith("field-tables-") and name.endswith(".bin"):
            os.makedirs(dst, exist_ok=True)
            shutil.copy2(os.path.join(store, name), os.path.join(dst, name))
            copied.append(name)
    return copied


FIELD_INPUTS_FILE = "field-inputs.txt"  # S0 P20 R3: the game host's build inputs (FieldBuildInputs.RecordFile), the warm-up's inputs


def tables_back_to_store(ksp, store):
    """Copies a table file the game wrote (a miss in the game) and its key trace (field-tables-<key>.key.txt) into the store, before the
    snapshot removes them; S0 P20 R3: and the game's build inputs record (field-inputs.txt, the newest replaces the stored one), from which
    the next warm-up builds the game's key. Returns the names copied."""
    src = os.path.join(ksp, *FIELD_TABLES_REL.split("/"))
    copied = []
    if not os.path.isdir(src):
        return copied
    for name in sorted(os.listdir(src)):
        new_file = name.startswith("field-tables-") and (name.endswith(".bin") or name.endswith(".key.txt"))
        if (new_file and not os.path.exists(os.path.join(store, name))) or name == FIELD_INPUTS_FILE:
            os.makedirs(store, exist_ok=True)
            shutil.copy2(os.path.join(src, name), os.path.join(store, name))
            copied.append(name)
    return copied


# GATE-DATA-REUSE (f): the warm-up is skipped when the store holds the tables file of a successful warm-up on the same code and the same
# inputs. Its result (the key, hence the file the game's host reads as a hit) is a function of exactly these: the source the key is
# computed by (src/**/*.cs and *.csproj, the warm-up's own folder), the game's build inputs record (field-inputs.txt, replaced after a
# start that wrote a new one) and the terrain store's rasters (the home raster's hash). Any change runs the warm-up again. A start with
# "fieldTablesWarmAlways" (k20t: the cold fill on purpose) always runs it.
WARM_STAMP = "warm-up.stamp.json"
WARM_TEST_DIR = ("tests", "ReDefinition.Tests", "Atmospheres", "S0Probe")


def warm_inputs_digest(repo, store, terrain_store):
    """The digest of everything the warm-up's key depends on (see WARM_STAMP); None without the worktree's src folder."""
    code = files_digest(repo, [("src",), WARM_TEST_DIR], suffixes=(".cs", ".csproj"))
    if code is None:
        return None
    h = hashlib.sha256(code.encode("ascii"))
    inputs = os.path.join(store, FIELD_INPUTS_FILE)
    h.update(b"inputs\0" + (sha256(inputs).encode("ascii") if os.path.isfile(inputs) else b"none"))
    if terrain_store and os.path.isdir(terrain_store):
        for n in sorted(os.listdir(terrain_store)):
            if n.startswith("terrain-") and n.endswith(".bin"):
                h.update(b"terrain\0" + n.encode("utf-8") + b"\0" + sha256(os.path.join(terrain_store, n)).encode("ascii"))
    return h.hexdigest()


def warm_skip_file(store, digest):
    """The tables file a matching earlier warm-up left in the store (the skip), or None (the warm-up runs)."""
    stamp = os.path.join(store, WARM_STAMP)
    if not digest or not os.path.isfile(stamp):
        return None
    try:
        s = read_json(stamp)
    except (OSError, ValueError):
        return None
    name = s.get("file")
    if s.get("inputs") != digest or not name or not os.path.isfile(os.path.join(store, name)):
        return None
    return name


def write_warm_stamp(store, digest):
    """After a successful warm-up: the stamp of its inputs and the tables file its note names (none without a note)."""
    note = os.path.join(store, "warm-up.txt")
    if not os.path.isfile(note):
        return
    with open(note, "r", encoding="utf-8") as f:
        m = re.search(r"file (field-tables-[0-9a-f]{16}\.bin)", f.read())
    if digest and m:
        with open(os.path.join(store, WARM_STAMP), "w", encoding="utf-8") as f:
            json.dump({"inputs": digest, "file": m.group(1), "time": time.strftime("%Y-%m-%d %H:%M:%S")}, f)


def warm_always(starts):
    """Whether a selected start asks for the warm-up in any case (fieldTablesWarmAlways)."""
    return any(st.get("fieldTablesWarmAlways") for st in starts)


def terrain_into_game(store, ksp):
    """S0 P11: copies the store's terrain raster files into the game's cache folder (after the side files were cleaned), so that a start
    after the one that built them loads them (fingerprint and key checked by the game). Returns the names copied."""
    dst = os.path.join(ksp, *TERRAIN_REL.split("/"))
    copied = []
    if not os.path.isdir(store):
        return copied
    for name in sorted(os.listdir(store)):
        if name.startswith("terrain-") and name.endswith(".bin"):
            os.makedirs(dst, exist_ok=True)
            shutil.copy2(os.path.join(store, name), os.path.join(dst, name))
            copied.append(name)
    return copied


def terrain_back_to_store(ksp, store):
    """S0 P11: copies every terrain raster file the game holds after a start into the store (a rebuilt file replaces the old one), before
    the snapshot removes them. Returns the names copied (new or changed)."""
    src = os.path.join(ksp, *TERRAIN_REL.split("/"))
    copied = []
    if not os.path.isdir(src):
        return copied
    for name in sorted(os.listdir(src)):
        if not (name.startswith("terrain-") and name.endswith(".bin")):
            continue
        dst = os.path.join(store, name)
        if os.path.isfile(dst) and sha256(dst) == sha256(os.path.join(src, name)):
            continue
        os.makedirs(store, exist_ok=True)
        shutil.copy2(os.path.join(src, name), dst)
        copied.append(name)
    return copied


def free_disk_gb(path):
    """The free space of the drive that holds path, GiB."""
    return shutil.disk_usage(path).free / float(1024 ** 3)


def prune_oldest(folder, cap_bytes):
    """Removes the oldest files of a folder (by modification time, then name) until it holds at most cap_bytes. Returns the paths removed."""
    files = []
    for r, _d, names in os.walk(folder):
        for n in names:
            p = os.path.join(r, n)
            files.append((os.path.getmtime(p), p, os.path.getsize(p)))
    total = sum(f[2] for f in files)
    removed = []
    for _t, p, size in sorted(files):
        if total <= cap_bytes:
            break
        os.remove(p)
        total -= size
        removed.append(p)
    return removed


class Runner:
    def __init__(self, repo, ksp, mainrepo, who="series", dotnet=DEFAULT_DOTNET, hooks=None, log=print):
        self.repo = repo
        self.ksp = ksp
        self.mainrepo = mainrepo
        self.who = who
        self.dotnet = dotnet
        self.log = log
        h = hooks or {}
        self.ksp_running = h.get("ksp_running", ksp_running_tasklist)
        # The configuration of the build in force: set from the series definition just before the build, read by the default hook.
        self.configuration = "Debug"
        self.build = h.get("build", lambda: build_with_deploy(repo, ksp, dotnet, self.configuration))
        self.build_bundle = h.get("build_bundle", lambda: build_bundle_with_lock(repo, ksp, who))
        self.launch = h.get("launch", lambda args, timeout, log_path: launch_game(ksp, args, timeout, log_path))
        self.vm = h.get("vm") or VmControl(log=log)
        self.free_gb = h.get("free_gb", free_memory_gb)
        self.profile_cache = h.get("profile_cache", os.path.join(mainrepo, *PROFILE_CACHE_REL))
        self.starts_log = h.get("starts_log", os.path.join(mainrepo, *STARTS_LOG_REL))
        self.mod_folders = h.get("mod_folders")
        self.now = h.get("now", time.time)
        # The clock of the phase timing, and the log Unity writes the bundle build into.
        self.clock = h.get("clock", time.time)
        self.bundle_log = h.get("bundle_log", os.path.join(repo, "build", "atmospheres-bundle.log"))
        # S0: the tables warm-up (D-TABLES-1), its store, and the free disk space of the game's drive (S0-PLAN 3: >= 40 GB).
        self.tables_store = h.get("tables_store", os.path.join(mainrepo, *FIELD_TABLES_STORE_REL))
        # S0 P11: the terrain store (the game's raster cache between starts); the warm-up reads the home raster's hash from it.
        self.terrain_store = h.get("terrain_store", os.path.join(mainrepo, *terrain_store_rel(repo)))
        self.warm_tables = h.get("warm_tables", lambda store: warm_tables(repo, dotnet, store, terrain_store=self.terrain_store))
        self.free_disk = h.get("free_disk", lambda: free_disk_gb(ksp))
        # GATE-DATA-REUSE (f): the digest of the warm-up's inputs (None: no skip).
        self.warm_digest = h.get("warm_digest", lambda: warm_inputs_digest(repo, self.tables_store, self.terrain_store))
        # GATE-DATA-REUSE (g): the bundle's inputs (None: no reuse), and a running GPU measurement the bundle build waits for (GATE-HOLD: no
        # build beside a game or player run).
        self.bundle_digest = h.get("bundle_digest", lambda: bundle_inputs_digest(repo))
        self.gpu_busy = h.get("gpu_busy", gpu_process_running)
        self.sleep = h.get("sleep", time.sleep)
        self.bundle_ready = False
        self.bundle_phases = []
        self.bundle_warnings = []
        # The phases before the runner (preflight, bundle build, lock wait), set by cmd_run: seconds each.
        self.lead_phases = []

    def prepare_bundle(self):
        """GATE-DATA-REUSE (g): the shader bundle, BEFORE the GPU lock (cmd_run, prebuild): reused when its stamp matches the inputs, else
        built under the unity lock once no game or player runs. Records its phase and idle warning; raises Refusal when the build fails."""
        t = self.clock()
        digest = self.bundle_digest()
        if bundle_current(self.repo, digest):
            self.log("bundle: %s is current (inputs %s); no Unity build" % (BUNDLE[0], digest[:12]))
            self.bundle_phases.append(("bundle reused", self.clock() - t))
            self.bundle_ready = True
            return
        waited, busy = 0.0, self.gpu_busy()
        if busy:
            self.log("bundle: %s runs; the bundle build waits for its end (GATE-HOLD)" % busy)
        while busy:
            if waited >= BUNDLE_WAIT_LIMIT_S:
                raise Refusal("the bundle build waited %d min for %s to end" % (waited // 60, busy))
            self.sleep(10.0)
            waited += 10.0
            busy = self.gpu_busy()
        if waited:
            self.bundle_phases.append(("bundle wait (GPU run)", self.clock() - t))
        t, wall0 = self.clock(), time.time()
        code = self.build_bundle()
        wall = self.clock() - t
        self.bundle_phases.append(("bundle build", wall))
        try:
            unity = os.path.getmtime(self.bundle_log) - wall0
        except OSError:
            unity = None
        if unity is not None and unity < 0:
            unity = None  # the log is older than this build: Unity wrote nothing
        warn = idle_warning(wall, unity)
        if warn:
            self.log(warn)
            self.bundle_warnings.append(warn)
        if code != 0:
            raise Refusal("the shader bundle build failed (exit %s); see build/atmospheres-bundle.log" % code)
        # The digest AFTER the build: Unity writes .meta files and Packages/packages-lock.json into the inputs on its first build of a worktree.
        digest = self.bundle_digest()
        if digest and os.path.isfile(os.path.join(self.repo, *BUNDLE[0].split("/"))):
            write_bundle_stamp(self.repo, digest)
        self.bundle_ready = True

    # -- the log of the starts
    def record_start(self, series, start, how):
        os.makedirs(os.path.dirname(self.starts_log), exist_ok=True)
        with open(self.starts_log, "a", encoding="utf-8") as f:
            f.write(json.dumps({"time": time.strftime("%Y-%m-%d %H:%M:%S"), "series": series, "start": start, "who": self.who, "how": how}) + "\n")

    def verify_hashes(self, install_bundle=True, require_bundle=False):
        """Compares the deployed DLLs and the bundle with the worktree's; installs the bundle first. Returns the list of
        (file, worktree hash, deployed hash) and raises Refusal on any difference."""
        pairs = list(BUILD_ARTIFACTS)
        wt_bundle = os.path.join(self.repo, *BUNDLE[0].split("/"))
        game_bundle = os.path.join(self.ksp, *BUNDLE[1].split("/"))
        if os.path.isfile(wt_bundle):
            if install_bundle and (not os.path.isfile(game_bundle) or sha256(game_bundle) != sha256(wt_bundle)):
                os.makedirs(os.path.dirname(game_bundle), exist_ok=True)
                shutil.copy2(wt_bundle, game_bundle)
            pairs.append(BUNDLE)
        elif require_bundle or not os.path.isfile(game_bundle):
            raise Refusal("no shader bundle: %s is not in the worktree and the game has none (set \"bundle\": true in the series "
                          "definition or run tools/build_atmospheres_bundle.ps1 -Output %s under the unity lock)" % (BUNDLE[0], BUNDLE[0]))
        else:
            self.log("bundle: %s is not in the worktree; the game's own bundle is used" % BUNDLE[0])
        hashes, bad = [], []
        for wt, game in pairs:
            wp, gp = os.path.join(self.repo, *wt.split("/")), os.path.join(self.ksp, *game.split("/"))
            wh = sha256(wp) if os.path.isfile(wp) else None
            gh = sha256(gp) if os.path.isfile(gp) else None
            hashes.append({"file": game, "worktree": wh, "deployed": gh})
            if wh is None or gh is None or wh != gh:
                bad.append("%s: worktree %s, deployed %s" % (game, (wh or "missing")[:12], (gh or "missing")[:12]))
        if bad:
            raise Refusal("the deployed files are not the worktree's build:\n  " + "\n  ".join(bad))
        return hashes

    def snapshot_plan(self, store):
        snap = Snapshot(self.ksp, store)
        gd = os.path.join(self.ksp, "GameData", "ReDefinition")
        if os.path.isdir(gd):
            for name in sorted(os.listdir(gd)):
                if os.path.isdir(os.path.join(gd, name, "PluginData")):
                    snap.add_dir("GameData/ReDefinition/%s/PluginData" % name)
        snap.add_dir(ATMO_PLUGINDATA)
        snap.add_dir("PluginData")
        # The shader bundle is not protected: it stays deployed together with the DLLs the build deployed.
        for f in ("settings.cfg", "saves/ReDefinitionProbe/persistent.sfs"):
            snap.add_file(f)
        # Scatterer's main settings, which a diagnosis start may pin (schema.json; master plan 46.1, PRUEFPROTOKOLL 280): put back byte for byte.
        if os.path.isfile(os.path.join(self.ksp, SCATTERER_CONFIG)):
            snap.add_file(SCATTERER_CONFIG)
        if os.path.isdir(self.profile_cache):
            for rel in tree_files(self.profile_cache):
                if not is_texture_cache_file(rel):  # apply_profile never copies these
                    snap.add_file(rel)
        return snap

    # -- the run
    def execute(self, defn, only_start=None, mods_ok=True):
        """Runs the series. Returns the report dict (table, ok, starts, hashes, warnings)."""
        name = defn["name"]
        starts = [s for s in defn["starts"] if start_selected(only_start, s["id"])]
        if not starts:
            raise Refusal("the series has no start %s" % only_start)
        if self.ksp_running():
            raise Refusal("KSP_x64 runs: a build with deploy is refused while the game runs")
        if not os.path.isdir(self.profile_cache):
            raise Refusal("no profile cache %s (start the Medium profile once by hand and copy its files there)" % self.profile_cache)
        modsets = ModSets(self.ksp, self.ksp_running, self.mod_folders)
        if modsets.pending():
            raise Refusal("an earlier run left mod folders in %s; run: atmo_series.py modset-restore" % modsets.store)

        stamp = time.strftime("%Y%m%d-%H%M%S", time.localtime(self.now()))
        out_dir = os.path.join(self.repo, "build", "atmo-series")
        os.makedirs(out_dir, exist_ok=True)
        configuration, refusal = run_configuration(defn, starts)
        if refusal:
            raise Refusal(refusal)
        self.configuration = configuration
        self.log("build: configuration %s" % self.configuration)
        # The run's phases before the first game start; the first start's record carries them, so that its table is the whole story.
        run_phases = list(self.lead_phases)
        if defn.get("bundle") and not self.bundle_ready:
            # cmd_run builds the bundle before it takes the GPU lock; a caller without cmd_run (the selftest) builds it here, first.
            self.prepare_bundle()
            run_phases += self.bundle_phases
        idle_warnings = list(self.bundle_warnings)
        need_disk = defn.get("minFreeDiskGb")
        if need_disk is not None:
            disk = self.free_disk()
            if disk < need_disk:
                raise Refusal("only %.1f GB are free on the game's drive (%g needed, S0-PLAN 3)" % (disk, need_disk))
        if defn.get("fieldTablesWarm"):
            # BEFORE the deploying build: the warm-up's Release build writes the same build/ folder, which the Debug build then overwrites and
            # deploys, so that the hash check compares the deployed build (D-TABLES-1: the runner warms the cache before K1). Inside the GPU
            # lock: the store is shared by every worktree's run (tables_into_game / tables_back_to_store read and write it in the lock).
            t = self.clock()
            digest = self.warm_digest()
            skip = None if warm_always(starts) else warm_skip_file(self.tables_store, digest)
            if skip:
                self.log("tables warm-up: skipped; the store holds %s from a warm-up on the same code and inputs (%s)" % (skip, WARM_STAMP))
                run_phases.append(("tables warm-up skipped", self.clock() - t))
            else:
                code = self.warm_tables(self.tables_store)
                run_phases.append(("tables warm-up", self.clock() - t))
                if code != 0:
                    raise Refusal("the field-tables warm-up failed (exit %s): %s" % (code, " ".join(warm_tables_command(self.repo, self.dotnet))))
                write_warm_stamp(self.tables_store, digest)
        t = self.clock()
        code = self.build()
        run_phases.append(("build", self.clock() - t))
        if code != 0:
            raise Refusal("the %s build with deploy failed (exit %s)" % (self.configuration, code))
        store = tempfile.mkdtemp(prefix="atmo-snap-")
        snap = self.snapshot_plan(store)
        snap.take()
        report = {"series": name, "time": stamp, "configuration": self.configuration, "starts": [], "warnings": [], "hashes": [],
                  "restore_mismatches": [], "notes": [], "phase_warnings": idle_warnings}
        all_results, verdicts, failures, texts = [], {}, [], {}
        try:
            t = self.clock()
            report["hashes"] = self.verify_hashes(require_bundle=bool(defn.get("bundle")))
            run_phases.append(("hash verify / install", self.clock() - t))
            apply_profile(self.profile_cache, self.ksp)
            for line in apply_settings(self.ksp, defn.get("settings")):
                self.log("pinned %s" % line)
            # The files the starts pin on their own, as the series-wide pins left them: every start begins from this state, so that a
            # key one start pinned does not stay in the file for the next.
            own_files = sorted({e["file"] for s in starts for e in s.get("settings", [])})
            base_files = {}
            for rel in own_files:
                path = os.path.join(self.ksp, *rel.split("/"))
                if os.path.isfile(path):
                    with open(path, "rb") as f:
                        base_files[rel] = f.read()
            self.vm.begin()
            try:
                for st in starts:
                    info = {"id": st["id"], "how": None, "exit": None, "seconds": None}
                    report["starts"].append(info)
                    phases, run_phases = run_phases, []
                    c1 = None
                    info["phases"] = phases
                    try:
                        for rel, data in base_files.items():
                            with open(os.path.join(self.ksp, *rel.split("/")), "wb") as f:
                                f.write(data)
                        for line in apply_settings(self.ksp, st.get("settings")):
                            self.log("pinned for %s: %s" % (st["id"], line))
                        modsets.disable(st.get("disableMods", []))
                        removed = clean_side_files(self.ksp)
                        if defn.get("fieldTablesWarm"):
                            warmed = tables_into_game(self.tables_store, self.ksp)
                            self.log("start %s: field tables from the store: %s" % (st["id"], ", ".join(warmed) or "none"))
                            info["tables_in"] = warmed
                        if defn.get("terrainCache"):
                            rasters = terrain_into_game(self.terrain_store, self.ksp)
                            self.log("start %s: terrain rasters from the store: %s" % (st["id"], ", ".join(rasters) or "none"))
                            info["terrain_in"] = rasters
                        need = defn.get("freeMemoryGb", 9)
                        free = self.free_gb()
                        if free < need:
                            raise Refusal("only %.1f GB of memory are free (%g needed); close Rider, OneDrive, Toolbox, Edge" % (free, need))
                        args = plan_args(name, st)
                        timeout = min(defn.get("maxMinutes", MAX_MINUTES), MAX_MINUTES) * 60
                        ksp_log = os.path.join(self.ksp, "KSP.log")
                        if os.path.exists(ksp_log):
                            os.remove(ksp_log)
                        self.record_start(name, st["id"], "series")
                        t0 = time.time()
                        self.log("start %s: %d side files removed; KSP up to %d s" % (st["id"], removed, timeout))
                        c0 = self.clock()
                        watch = LogMarks(ksp_log, self.clock)
                        watch.start()
                        try:
                            how, exit_code = self.launch(args, timeout, ksp_log)
                        finally:
                            c1 = self.clock()
                            watch.finish()
                        phases += launch_phases(c0, watch.marks, c1)
                        info.update({"how": how, "exit": exit_code, "seconds": round(time.time() - t0, 1)})
                        text = ""
                        if os.path.exists(ksp_log):
                            with open(ksp_log, "r", encoding="utf-8", errors="replace") as f:
                                text = f.read()
                            shutil.copy2(ksp_log, os.path.join(out_dir, "%s-%s-%s.log" % (name, stamp, st["id"])))
                        # The D3D12 proxy's own log (frame times, GPU load, device state) is rewritten at every game start: kept next to the KSP.log of the start, so that a
                        # driver reset during a run can be read on both sides afterwards.
                        proxy_log = os.path.join(self.ksp, "ReDefinitionProxy.log")
                        if os.path.exists(proxy_log) and os.path.getmtime(proxy_log) >= t0:
                            shutil.copy2(proxy_log, os.path.join(out_dir, "%s-%s-%s-proxy.log" % (name, stamp, st["id"])))
                        texts[st["id"]] = text
                        results, warnings, verdict = parse_log(text, name)
                        for r in results:
                            r["start"] = st["id"]
                        all_results += results
                        verdicts[st["id"]] = verdict
                        report["warnings"] += ["%s: %s" % (st["id"], w) for w in warnings]
                        if how.startswith("timeout") or how.startswith("aborted"):
                            failures.append(("start@" + st["id"], how))
                        self.collect(defn, report, "%s-%s" % (stamp, st["id"]))
                    finally:
                        if defn.get("fieldTablesWarm"):
                            try:
                                info["tables_back"] = tables_back_to_store(self.ksp, self.tables_store)
                            except OSError as e:
                                report["warnings"].append("%s: the game's table files could not be kept (%s)" % (st["id"], e))
                        if defn.get("terrainCache"):
                            try:
                                info["terrain_back"] = terrain_back_to_store(self.ksp, self.terrain_store)
                            except OSError as e:
                                report["warnings"].append("%s: the game's terrain rasters could not be kept (%s)" % (st["id"], e))
                        if c1 is not None:
                            phases.append(("collect / report", self.clock() - c1))
                        self.log(format_phases(phases, "start %s phases" % st["id"]))
                        info["phases"] = [{"phase": n, "seconds": round(sec, 1)} for n, sec in phases]
                        modsets.restore()
            finally:
                self.vm.end()
        except Refusal as e:
            failures.append(("run", str(e).splitlines()[0]))
            report["notes"].append(str(e))
            if not report["starts"] and run_phases:
                report["run_phases"] = run_phases
                self.log(format_phases(run_phases, "run phases before the refusal"))
        finally:
            try:
                modsets.restore()  # before the side files, so that nothing is written into a folder that is still away
            except Refusal as e:
                failures.append(("modset", str(e).splitlines()[0]))
            bad = snap.restore()
            report["restore_mismatches"] = bad
            shutil.rmtree(store, ignore_errors=True)
            if bad:
                failures.append(("restore", "not equal to the original: " + ", ".join(bad)))
        measured, measure_notes, measure_failures = metric_results(self.repo, defn, texts) if texts else ([], [], [])
        all_results += measured
        failures += measure_failures
        report["notes"] += measure_notes
        report["measures"] = measured
        table, ok = evaluate(defn, all_results, {s["id"]: verdicts.get(s["id"]) for s in starts if s["id"] in verdicts} if verdicts else {}, failures,
                             ran=[s["id"] for s in starts])
        listed = {r["metric"] for r in defn.get("rows", [])}
        unlisted = {r["metric"] for r in all_results if r["metric"] not in listed}
        report.update({"table": table, "ok": ok and not failures, "unlisted": sorted(unlisted)})
        with open(os.path.join(out_dir, "%s-%s.json" % (name, stamp)), "w", encoding="utf-8") as f:
            json.dump(report, f, indent=1)
        return report

    def collect(self, defn, report, start_folder=None):
        for item in defn.get("collect", []):
            src = os.path.join(self.ksp, *item["from"].split("/"))
            # Paths under .local/ belong to the main repository (the worktrees have none); everything else is the worktree's.
            base = self.mainrepo if item["to"].startswith(".local/") else self.repo
            dst = os.path.join(base, *item["to"].split("/"))
            # A capped item goes into its own folder per start (<time>-<start>), and the cap prunes only that folder: earlier starts'
            # sidecars, pictures and baselines are never removed (P08-CHECK N5).
            capped = item.get("capGb") is not None and bool(start_folder) and os.path.isdir(src)
            if capped:
                dst = os.path.join(dst, start_folder)
            if not os.path.exists(src):
                if not item.get("optional"):
                    report["warnings"].append("collect: %s is missing" % item["from"])
                continue
            collected = report.setdefault("collected", [])
            if os.path.isdir(src):
                for rel in tree_files(src):
                    target = os.path.join(dst, *rel.split("/"))
                    try:
                        os.makedirs(os.path.dirname(target), exist_ok=True)
                        shutil.copy2(os.path.join(src, *rel.split("/")), target)
                    except OSError as e:
                        report["warnings"].append("collect: %s could not be copied to %s (%s)" % (rel, item["to"], e))
                        continue
                    collected.append({"file": rel, "to": item["to"], "bytes": os.path.getsize(target)})
                if capped:
                    pruned = prune_oldest(dst, int(item["capGb"] * 1024 ** 3))
                    if pruned:
                        report["warnings"].append("collect: %d oldest file(s) of %s removed (cap %g GB)" % (len(pruned), item["to"], item["capGb"]))
            else:
                os.makedirs(os.path.dirname(dst), exist_ok=True)
                shutil.copy2(src, dst)
                collected.append({"file": os.path.basename(dst), "to": os.path.dirname(item["to"]) or ".", "bytes": os.path.getsize(dst)})


# ---------------------------------------------------------------- commands

def cmd_validate(args):
    repo = os.path.abspath(args.worktree)
    names = [args.series] if args.series else sorted(f[:-5] for f in os.listdir(os.path.join(repo, "tests", "series")) if re.match(r"K-.*\.json$", f))
    bad = 0
    for name in names:
        try:
            defn, errors = load_series(repo, name)
        except Refusal as e:
            errors = [str(e)]
        print("%-8s %s" % (name, "ok (%d rows)" % len(defn.get("rows", [])) if not errors else "%d error(s)" % len(errors)))
        for e in errors:
            print("   " + e)
        bad += bool(errors)
    return 1 if bad else 0


def collected_lines(collected):
    """The files the run copied out of the game (the pictures of K-T2 among them): one summary line per target folder, then every file with its size."""
    lines = []
    for to in sorted({c["to"] for c in collected}):
        files = sorted({c["file"]: c["bytes"] for c in collected if c["to"] == to}.items())
        lines.append("collected: %d file(s), %.1f MB into %s" % (len(files), sum(b for _f, b in files) / 1048576.0, to))
        for f, b in files:
            lines.append("  %s (%.0f KB)" % (f, b / 1024.0))
    return lines


def print_report(report, defn):
    print(format_table(report["series"], report["table"], report.get("unlisted", ())))
    if report.get("configuration"):
        print("build: %s" % report["configuration"])
    for w in report["warnings"]:
        print("warning: " + w)
    for n in report.get("notes", []):
        print("note: " + n)
    for line in collected_lines(report.get("collected", [])):
        print(line)


def cmd_run(args):
    repo = os.path.abspath(args.worktree)
    defn, errors = load_series(repo, args.series)
    if errors:
        print("The series definition is not valid:")
        for e in errors:
            print("   " + e)
        return 2
    if args.dry:
        if not args.log:
            print("--dry needs --log <recorded KSP.log>")
            return 2
        with open(args.log, "r", encoding="utf-8", errors="replace") as f:
            log_text = f.read()
        results, warnings, verdict = parse_log(log_text, defn["name"])
        sid = args.start or defn["starts"][0]["id"]
        for r in results:
            r["start"] = sid
        measured, notes, measure_failures = metric_results(repo, defn, {sid: log_text})
        results += measured
        table, ok = evaluate(defn, results, {sid: verdict}, measure_failures, ran=[sid])
        listed = {r["metric"] for r in defn.get("rows", [])}
        print_report({"series": defn["name"], "table": table, "warnings": ["dry: " + w for w in warnings], "notes": notes,
                      "unlisted": sorted({r["metric"] for r in results if r["metric"] not in listed})}, defn)
        return 0 if ok else 1
    # ONE KSP START PER TEST (the owner 2026-11-29: "verboten, KSP während einer Prüfung mehrmals neu zu starten ... Alles andere MUSS in einem Lauf einstellbar
    # sein"; "Ja, blockiere das so"): a run starts exactly one start of the series; everything a test needs is switched inside that start (the probe's variants and
    # its -t09Skies). The hook .claude/hooks/one_game_start.py blocks the same at the command line.
    selected = [s["id"] for s in defn["starts"] if start_selected(args.start, s["id"])]
    if len(selected) != 1:
        print("REFUSED: one KSP start per test; --start must select exactly one start (selected: %s). Switch everything inside that start." %
              (", ".join(selected) if selected else "none"))
        return 2
    ksp = args.ksp or os.environ.get("KspRoot") or DEFAULT_KSP
    mainrepo = gpu_lock.main_repo()
    who = args.who or "series-" + defn["name"]
    # Before anything is touched (lock, build, deploy): the offline preflight; any FAIL refuses the run.
    import atmo_preflight
    t = time.time()
    # --free-memory-gb: the free RAM the preflight and the run ask for, for this run only (the series' freeMemoryGb, default 9 (owner 2026-11-26), otherwise; the file is not changed).
    if args.free_memory_gb is not None:
        defn["freeMemoryGb"] = args.free_memory_gb
        print("free RAM limit for this run: %g GB (--free-memory-gb)" % args.free_memory_gb)
    results = atmo_preflight.run_preflight(repo, defn["name"], args.start, ksp, mainrepo, who, dotnet=_dotnet(), need_free_gb=args.free_memory_gb)
    preflight_seconds = time.time() - t
    if not atmo_preflight.preflight_ok(results):
        print(atmo_preflight.format_preflight(defn["name"], results))
        print("REFUSED: the preflight has FAIL(s); nothing was touched")
        return 2
    print(atmo_preflight.format_preflight(defn["name"], results))
    minutes = min(defn.get("maxMinutes", MAX_MINUTES), MAX_MINUTES) * len([s for s in defn["starts"] if start_selected(args.start, s["id"])]) + 15
    path = gpu_lock.lock_path("gpu")
    runner = Runner(repo, ksp, mainrepo, who, _dotnet())
    try:
        info, lock_seconds = prepare_then_lock(runner, defn, lambda: gpu_lock.wait_acquire(
            path, who, minutes, defn.get("exclusive", False), "gpu", os.getpid(), "atmo_series run " + defn["name"]))
    except Refusal as e:
        print("REFUSED (before the GPU lock): %s" % e)
        return 2
    try:
        runner.lead_phases = [("preflight", preflight_seconds)] + runner.bundle_phases + [("lock wait", lock_seconds)]
        report = runner.execute(defn, args.start)
    except Refusal as e:
        print("REFUSED: %s" % e)
        return 2
    finally:
        gpu_lock.release(path, who, os.getpid(), info["since"])
    print_report(report, defn)
    return 0 if report["ok"] else 1


def prepare_then_lock(runner, defn, take_lock, clock=time.time):
    """GATE-DATA-REUSE (g): the steps that need no GPU run BEFORE the GPU lock: the shader bundle (a Unity shader recompile took 769 s
    inside the lock in k20b, 2026-12-21, with the GPU idle and every other GPU run waiting). A failed build raises Refusal and the lock is
    never taken. Inside the lock stay what touches the game or the shared stores: the tables warm-up (the store), the build with deploy,
    the hash check and install, the game. Returns (the lock's info, the lock wait in seconds)."""
    if defn.get("bundle"):
        runner.prepare_bundle()
    t = clock()
    info = take_lock()
    return info, clock() - t


def cmd_prebuild(args):
    """Builds the series' shader bundle ahead of a run, without the GPU lock (unity lock only); reused when the inputs are unchanged."""
    repo = os.path.abspath(args.worktree)
    defn, errors = load_series(repo, args.series)
    if errors:
        print("The series definition is not valid:")
        for e in errors:
            print("   " + e)
        return 2
    if args.start and not [s for s in defn["starts"] if start_selected(args.start, s["id"])]:
        print("the series has no start %s" % args.start)
        return 2
    if not defn.get("bundle"):
        print("%s needs no shader bundle (no \"bundle\": true): nothing to build" % defn["name"])
        return 0
    ksp = args.ksp or os.environ.get("KspRoot") or DEFAULT_KSP
    runner = Runner(repo, ksp, gpu_lock.main_repo(), args.who or "prebuild-" + defn["name"], _dotnet())
    try:
        runner.prepare_bundle()
    except Refusal as e:
        print("REFUSED: %s" % e)
        return 2
    print(format_phases(runner.bundle_phases, "prebuild %s phases" % defn["name"]))
    print("prebuild: %s ready; the run reuses it while the inputs are unchanged (%s)" % (BUNDLE[0], BUNDLE_STAMP))
    return 0


def _dotnet():
    return DEFAULT_DOTNET if os.path.exists(DEFAULT_DOTNET) else "dotnet"


def cmd_preflight(args):
    """Prints the offline preflight of a series (or one start); exit 0 when there is no FAIL."""
    import atmo_preflight
    repo = os.path.abspath(args.worktree)
    ksp = args.ksp or os.environ.get("KspRoot") or DEFAULT_KSP
    mainrepo = gpu_lock.main_repo()
    results = atmo_preflight.run_preflight(repo, args.series, args.start, ksp, mainrepo, args.who or "series-" + args.series, dotnet=_dotnet())
    print(atmo_preflight.format_preflight(args.series, results))
    return 0 if atmo_preflight.preflight_ok(results) else 1


def cmd_modset_restore(args):
    ksp = args.ksp or os.environ.get("KspRoot") or DEFAULT_KSP
    try:
        back = ModSets(ksp, ksp_running_tasklist).restore()
    except Refusal as e:
        print("REFUSED: %s" % e)
        return 2
    print("put back: %s" % (", ".join(back) if back else "nothing"))
    return 0


# ---------------------------------------------------------------- self test

STUB_KSP = '''import os, sys, time
ksp = os.getcwd()
mode = os.environ.get("ATMO_STUB_MODE", "pass")
log = open(os.path.join(ksp, "KSP.log"), "w")
log.write("start %s\\n" % " ".join(sys.argv[1:]))
log.flush()
# the run changes what it must not leave behind
os.makedirs(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData"), exist_ok=True)
open(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "settings.cfg"), "w").write("raytracing = Off\\n")
open(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "checkpoint.bin"), "wb").write(b"run")
open(os.path.join(ksp, "saves", "ReDefinitionProbe", "persistent.sfs"), "w").write("changed by the run")
if mode == "hang":
    time.sleep(120)
for i in range(1, 21):
    log.write('ATMORESULT {"series":"K-test","metric":"m%d","value":%d}\\n' % (i, i))
log.write('ATMORESULT {"series":"K-test","metric":"broken","value":}\\n')
log.write('ATMORESULT {"series":"K-other","metric":"foreign","value":1}\\n')
log.write("Probe: PASSED\\n" if mode == "pass" else "Probe: FAILED\\n")
log.close()
'''


def _selftest():
    failures = []

    def check(name, ok, detail=""):
        print("selftest %-62s %s %s" % (name, "PASS" if ok else "FAIL", detail), flush=True)
        if not ok:
            failures.append(name)

    root = tempfile.mkdtemp(prefix="atmo series selftest ")  # a space in the path on purpose
    try:
        py = sys.executable
        repo = os.path.join(root, "work tree")
        ksp = os.path.join(root, "Kerbal Space Program")
        main = os.path.join(root, "main repo")
        os.makedirs(os.path.join(repo, "tests", "series", "rows"))
        os.makedirs(os.path.join(repo, "build"))
        shutil.copy2(os.path.join(DEFAULT_REPO, "tests", "series", "schema.json"), os.path.join(repo, "tests", "series", "schema.json"))
        stub = os.path.join(root, "stub_ksp.py")
        with open(stub, "w") as f:
            f.write(STUB_KSP)

        def write(path, text, binary=False):
            os.makedirs(os.path.dirname(path), exist_ok=True)
            with open(path, "wb" if binary else "w") as f:
                f.write(text)

        def fresh_ksp():
            shutil.rmtree(ksp, ignore_errors=True)
            for mod in ("EnvironmentalVisualEnhancements", "scatterer", "zzz_Deferred", "TUFX", "ParallaxContinued"):
                write(os.path.join(ksp, "GameData", mod, "mod.cfg"), mod)
            write(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "settings.cfg"), "raytracing = Light\nenabled = True\n")
            write(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "sim.chk"), b"\x00\x01side file", True)
            write(os.path.join(ksp, "GameData", "ReDefinition", "Main", "PluginData", "settings.cfg"), "graphicsProfile = High\n")
            write(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "Shaders", "atmospheres.shaders"), b"old bundle", True)
            write(os.path.join(ksp, "saves", "ReDefinitionProbe", "persistent.sfs"), "GAME { original }\n")
            write(os.path.join(ksp, "settings.cfg"), "SCREEN_RESOLUTION = 1920,1080\n")

        def fake_build(good=True):
            def build():
                for wt, game in BUILD_ARTIFACTS:
                    write(os.path.join(repo, *wt.split("/")), ("dll " + wt).encode(), True)
                    write(os.path.join(ksp, *game.split("/")), ("dll " + wt).encode() if good or "Atmospheres" not in wt else b"tampered", True)
                write(os.path.join(repo, *BUNDLE[0].split("/")), b"new bundle", True)
                return 0
            return build

        cache = os.path.join(main, ".local", "work", "profile-cache")
        write(os.path.join(cache, "GameData", "ReDefinition", "Main", "PluginData", "settings.cfg"), "graphicsProfile = Medium\n")
        write(os.path.join(cache, "GameData", "OtherMod", "PluginData", "set.cfg"), "medium\n")

        definition = {
            "name": "K-test", "owner": "A02", "description": "selftest", "plannedStarts": 1,
            "starts": [{"id": "run1"}, {"id": "run2", "disableMods": ["EVE", "Scatterer"]}],
            "collect": [{"from": "GameData/ReDefinition/Atmospheres/PluginData/checkpoint.bin", "to": "tests/data/test/checkpoint.bin"}],
            "rows": [{"metric": "m%d" % i, "min": i, "max": i} for i in range(1, 21)],
        }
        write(os.path.join(repo, "tests", "series", "K-test.json"), json.dumps(definition))
        write(os.path.join(repo, "tests", "series", "rows", "T01.json"), json.dumps({"package": "T01", "rows": [
            {"series": "K-test", "metric": "m1", "start": "run1", "min": 1}, {"series": "K-other", "metric": "zzz"}]}))

        # stand-in for KSP_x64: the real launcher with a stub in place of the exe
        def launcher(mode, grace=0.1):
            def launch(args, timeout, log_path):
                os.environ["ATMO_STUB_MODE"] = mode
                return launch_game(ksp, args, timeout, log_path, exe_prefix=[py, stub], grace=grace, poll=0.2)
            return launch

        class FakeVm:
            def __init__(self, fail=False):
                self.calls, self.fail = [], fail
            def __call__(self, command):
                self.calls.append(command)
                if self.fail and "Stop-VM" in command:
                    return 1, "access denied"
                return 0, "Running" if "State" in command else ""

        def runner(build=None, launch=None, vm=None, running=lambda: False, free=lambda: 40.0, build_bundle=None):
            vmc = VmControl("gameserver", vm or FakeVm(), log=lambda s: None)
            hooks = {
                "ksp_running": running, "build": build or fake_build(), "launch": launch or launcher("pass"), "vm": vmc, "free_gb": free,
                "starts_log": os.path.join(main, "starts.jsonl"), "profile_cache": cache, "gpu_busy": lambda: None}
            if build_bundle:
                hooks["build_bundle"] = build_bundle
            return Runner(repo, ksp, main, "selftest", hooks=hooks, log=lambda s: None)

        defn, errs = load_series(repo, "K-test")
        check("series definition and row file validate against the schema", not errs, "; ".join(errs[:3]))
        check("rows of a row file are merged by series name", any(r["metric"] == "m1" and r.get("start") == "run1" for r in defn["rows"])
              and not any(r["metric"] == "zzz" for r in defn["rows"]))
        write(os.path.join(repo, "tools", "metric_stub.py"),
              "NOTES = []\ndef series_results(texts):\n    NOTES.append('n=%d' % len(texts))\n    return [{'metric': 'calc', 'value': 2.5, 'variant': 'v'}, {'metric': 'none', 'value': None}]\n")
        got, got_notes, got_fail = metric_results(repo, {"metrics": [{"script": "tools/metric_stub.py"}]}, {"a": "x", "b": "y"})
        check("a metric script's lines join the results, a null value is left out, its notes come back",
              [r["metric"] for r in got] == ["calc"] and got_notes == ["n=2"] and not got_fail)
        _r, _n, got_fail = metric_results(repo, {"metrics": [{"script": "tools/missing_metric.py"}]}, {})
        check("a metric script that cannot run fails the run", len(got_fail) == 1)
        bad = dict(definition, maxMinutes=45)
        check("the schema rejects a start above 20 minutes", bool(validate_schema(bad, load_schema(repo), load_schema(repo))))
        for name in sorted(f[:-5] for f in os.listdir(os.path.join(DEFAULT_REPO, "tests", "series")) if re.match(r"K-.*\.json$", f)):
            _d, e = load_series(DEFAULT_REPO, name)
            check("repository series %s is valid" % name, not e, "; ".join(e[:2]))
        kt3, _e = load_series(DEFAULT_REPO, "K-T3")
        t18_rows = [r for r in kt3.get("rows", []) if r["metric"].startswith("T18.")]
        t18_start = next((s for s in kt3["starts"] if s["id"] == "t18"), None)
        check("K-T3 has a T18 section and its T18 rows are bound to a start that runs T18Probe",
              bool(t18_rows) and any(s["id"] == "T18" for s in kt3.get("sections", [])) and t18_start is not None
              and "T18Probe" in t18_start.get("probeArgs", []) and all(r.get("start") == "t18" and r.get("section") == "T18" for r in t18_rows))

        # 1. A full run: 20 sample lines parsed, the malformed one ignored with a warning, the foreign series ignored.
        fresh_ksp()
        before = {r: sha256(os.path.join(ksp, r)) for r in ["GameData/ReDefinition/Atmospheres/PluginData/settings.cfg", "GameData/ReDefinition/Atmospheres/PluginData/sim.chk",
                  "GameData/ReDefinition/Main/PluginData/settings.cfg", "saves/ReDefinitionProbe/persistent.sfs", "settings.cfg"]}
        vm = FakeVm()
        rep = runner(vm=vm).execute(defn)
        rows_ok = sum(1 for r in rep["table"] if r["section"] != "probe" and r["status"] == "PASS")
        check("20 sample result lines are parsed and judged", rows_ok == 21, "%d rows PASS" % rows_ok)  # 20 rows + the extra m1@run1 row
        check("a malformed JSON line is ignored with a warning", any("malformed" in w for w in rep["warnings"]), str(rep["warnings"][:1]))
        check("the series passes with every line and the probe verdict", rep["ok"], "")
        after = {r: sha256(os.path.join(ksp, r)) for r in before}
        check("side files and settings equal the originals byte for byte after the run", before == after and not rep["restore_mismatches"])
        check("the file the series collects is in the worktree", os.path.isfile(os.path.join(repo, "tests", "data", "test", "checkpoint.bin")))
        check("the collected files are listed in the report and printed", any(c["file"] == "checkpoint.bin" for c in rep.get("collected", []))
              and any("checkpoint.bin" in line for line in collected_lines(rep.get("collected", []))))
        _r, probe_warnings, _v = parse_log("12:00 [ReDefinition] Probe: warning capture_failed: ground plain natural: the read gave no picture\n", "K-test")
        check("a probe warning line is a warning of the report with its name and detail", probe_warnings == ["probe warning capture_failed: ground plain natural: the read gave no picture"])
        pictures = os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "series-pictures")
        write(os.path.join(pictures, "t09-own1707-ground-off-1707x960-natural.png"), b"png", True)
        write(os.path.join(pictures, "t09-own1707-ground-plain-1707x960-aid-opticaldepth-half.png"), b"png2", True)
        pic_report = {"warnings": []}
        runner().collect({"collect": [{"from": "GameData/ReDefinition/Atmospheres/PluginData/series-pictures", "to": ".local/work/series-pictures/K-test", "optional": True}]}, pic_report)
        picture_lines = collected_lines(pic_report["collected"])
        check("a pictures folder is copied next to the logs and every picture is listed with its target",
              os.path.isfile(os.path.join(main, ".local", "work", "series-pictures", "K-test", "t09-own1707-ground-off-1707x960-natural.png"))
              and picture_lines[0].startswith("collected: 2 file(s)") and any("aid-opticaldepth-half.png" in line for line in picture_lines))
        shutil.rmtree(pictures)
        check("mod folders are back after a run with disabled mods", all(os.path.isdir(os.path.join(ksp, "GameData", m)) for m in ("EnvironmentalVisualEnhancements", "scatterer"))
              and not os.path.exists(os.path.join(ksp, DISABLED_DIR)))
        check("the VM was stopped and started again", any("Stop-VM" in c for c in vm.calls) and any("Start-VM" in c for c in vm.calls))
        check("the report file is written", any(f.startswith("K-test-") and f.endswith(".json") for f in os.listdir(os.path.join(repo, "build", "atmo-series"))))
        check("the report records the build configuration (Debug by default)", rep.get("configuration") == "Debug")
        release_command = build_command("wt", "ksp", "dotnet", "Release")
        check("the build command carries the configuration of the definition", release_command[release_command.index("-c") + 1] == "Release"
              and build_command("wt", "ksp", "dotnet")[release_command.index("-c") + 1] == "Debug")
        cdef = {"configuration": "Debug"}
        check("a start's own configuration wins over the series'", run_configuration(cdef, [{"id": "a", "configuration": "Release"}]) == ("Release", None)
              and run_configuration({}, [{"id": "a"}]) == ("Debug", None) and run_configuration({"configuration": "Release"}, [{"id": "a"}]) == ("Release", None))
        check("starts that disagree on the configuration are refused", run_configuration(cdef, [{"id": "a"}, {"id": "b", "configuration": "Release"}])[0] is None)
        text = format_table("K-test", rep["table"])
        check("the table has the fixed columns", text.splitlines()[1].split() == ["metric", "value", "threshold", "result"])

        # 1b. Pinned settings: written after the profile, restored byte for byte, a missing key refuses.
        fresh_ksp()
        pins = [{"file": "GameData/ReDefinition/Main/PluginData/settings.cfg", "set": {"graphicsProfile": "High"}},
                {"file": "settings.cfg", "set": {"SCREEN_RESOLUTION": "1,1"}}]
        seen = []
        def pin_launch(args, timeout, log_path):
            seen.append((open(os.path.join(ksp, "GameData", "ReDefinition", "Main", "PluginData", "settings.cfg")).read(),
                         open(os.path.join(ksp, "settings.cfg")).read()))
            return launcher("pass")(args, timeout, log_path)
        d1b = json.loads(json.dumps(defn))
        d1b["settings"] = pins
        rep = runner(launch=pin_launch).execute(d1b)
        check("pinned settings are in the files while the game runs", seen and "graphicsProfile = High" in seen[0][0] and "SCREEN_RESOLUTION = 1,1" in seen[0][1])
        check("pinned settings are restored byte for byte", sha256(os.path.join(ksp, "settings.cfg")) == before["settings.cfg"]
              and sha256(os.path.join(ksp, "GameData/ReDefinition/Main/PluginData/settings.cfg")) == before["GameData/ReDefinition/Main/PluginData/settings.cfg"])
        # 1c. Per-start pins: merged over the series' pins, written per start (no key leaks into the next start), root settings.cfg
        # (CRLF, like KSP's own file) back byte for byte.
        root_cfg = b"SYNC_VBL = 1\r\nSCREEN_RESOLUTION_WIDTH = 2560\r\nSCREEN_RESOLUTION_HEIGHT = 1440\r\nFULLSCREEN = True\r\nEXTRA = 7\r\nTAIL = 1"
        fresh_ksp()
        write(os.path.join(ksp, "settings.cfg"), root_cfg, True)
        root_before = sha256(os.path.join(ksp, "settings.cfg"))
        win = lambda w, h: {"file": "settings.cfg", "set": {"SCREEN_RESOLUTION_WIDTH": w, "SCREEN_RESOLUTION_HEIGHT": h, "FULLSCREEN": False}}
        d1c = json.loads(json.dumps(defn))
        d1c["settings"] = [{"file": "settings.cfg", "set": {"SYNC_VBL": 0, "SCREEN_RESOLUTION_WIDTH": 1}}]
        d1c["starts"] = [dict(d1c["starts"][0], settings=[win(1707, 960), {"file": "settings.cfg", "set": {"EXTRA": 9}}]),
                         dict(d1c["starts"][1], settings=[win(2560, 1440)])]
        merged = effective_settings(d1c, d1c["starts"][0])
        check("per-start pins override and extend the series' pins", merged == [{"file": "settings.cfg", "set": {
              "SYNC_VBL": 0, "SCREEN_RESOLUTION_WIDTH": 1707, "SCREEN_RESOLUTION_HEIGHT": 960, "FULLSCREEN": False, "EXTRA": 9}}], str(merged))
        check("the series' own list is not changed by the merge", d1c["settings"][0]["set"] == {"SYNC_VBL": 0, "SCREEN_RESOLUTION_WIDTH": 1})
        seen_cfg = []
        def start_launch(args, timeout, log_path):
            with open(os.path.join(ksp, "settings.cfg"), "rb") as f:
                seen_cfg.append(f.read())
            return launcher("pass")(args, timeout, log_path)
        rep = runner(launch=start_launch).execute(d1c)
        first, second = (seen_cfg + [b"", b""])[:2]
        check("the first start runs with its own window size, the extra key and the series pin",
              b"SCREEN_RESOLUTION_WIDTH = 1707\r\n" in first and b"SCREEN_RESOLUTION_HEIGHT = 960\r\n" in first and b"FULLSCREEN = False\r\n" in first
              and b"EXTRA = 9\r\n" in first and b"SYNC_VBL = 0\r\n" in first)
        check("the second start has its own size and the first start's extra key is back to the original",
              b"SCREEN_RESOLUTION_WIDTH = 2560\r\n" in second and b"SCREEN_RESOLUTION_HEIGHT = 1440\r\n" in second and b"EXTRA = 7\r\n" in second
              and b"SYNC_VBL = 0\r\n" in second)
        check("the pinned files keep their CRLF line endings and the missing final newline", first.count(b"\r\n") == root_cfg.count(b"\r\n")
              and not first.endswith(b"\n"))
        check("the root settings.cfg is back byte for byte after a run with per-start pins", sha256(os.path.join(ksp, "settings.cfg")) == root_before
              and not rep["restore_mismatches"])
        d1c["starts"][0]["settings"] = [{"file": "settings.cfg", "set": {"NO_SUCH_KEY": 1}}]
        rep = runner(launch=start_launch).execute(d1c)
        check("a per-start pin of a missing key refuses the run and the file is still restored", not rep["ok"]
              and sha256(os.path.join(ksp, "settings.cfg")) == root_before)
        fresh_ksp()
        refused = ""
        try:
            apply_settings(ksp, [{"file": "settings.cfg", "set": {"NO_SUCH_KEY": 1}}])
        except Refusal as e:
            refused = str(e)
        check("a pinned key that is not in the file refuses", "no such key" in refused)
        check("the schema rejects a pinned file outside the snapshot", bool(validate_schema(dict(defn, settings=[{"file": "../x.cfg", "set": {}}]), load_schema(repo), load_schema(repo))))

        # 2. A missing expected line is a FAIL.
        d2 = json.loads(json.dumps(defn))
        d2["rows"].append({"metric": "never_emitted", "min": 0, "section": "main"})
        fresh_ksp()
        rep = runner().execute(d2)
        miss = [r for r in rep["table"] if r["metric"] == "never_emitted"]
        check("a missing expected line is a FAIL and fails the series", miss and miss[0]["status"] == "FAIL" and not rep["ok"])

        # 3. Probe FAILED fails the series.
        fresh_ksp()
        rep = runner(launch=launcher("fail")).execute(defn)
        check("a probe verdict FAILED fails the series", not rep["ok"] and any(r["metric"].startswith("Probe") and r["status"] == "FAIL" for r in rep["table"]))

        # 4. Timeout: the game is ended, the run reports it, files are restored.
        fresh_ksp()
        short = json.loads(json.dumps(defn))
        short["starts"] = [{"id": "run1"}]
        def hang_launch(args, timeout, log_path):
            os.environ["ATMO_STUB_MODE"] = "hang"
            return launch_game(ksp, args, 3, log_path, exe_prefix=[py, stub], grace=0.1, poll=0.2)
        rep = runner(launch=hang_launch).execute(short)
        check("a timeout is handled: reported as FAIL, side files restored", not rep["ok"] and any("timeout" in str(r["value"]) for r in rep["table"])
              and sha256(os.path.join(ksp, "saves/ReDefinitionProbe/persistent.sfs")) == before["saves/ReDefinitionProbe/persistent.sfs"])

        # 5. Hash mismatch refuses the run before the game starts.
        fresh_ksp()
        started = []
        rep = runner(build=fake_build(good=False), launch=lambda a, t, p: started.append(1) or ("quit", 0)).execute(defn)
        check("a hash mismatch refuses the run (no start)", not started and not rep["ok"] and any("not the worktree" in n for n in rep["notes"]))
        check("side files are restored after a refused run", sha256(os.path.join(ksp, "settings.cfg")) == before["settings.cfg"])

        # 5b. A series with "bundle": true builds the bundle first and refuses the run when the build fails or leaves none.
        fresh_ksp()
        d5 = json.loads(json.dumps(defn))
        d5["bundle"] = True
        built = []
        b5 = fake_build()
        rep = runner(build=lambda: built.append("build") or b5(), build_bundle=lambda: built.append("bundle") or 0).execute(d5)
        check("a bundle series calls the bundle build once, before the build", built == ["bundle", "build"] and rep["ok"], str(built))

        # 5c. Phase timing: the marks of a log, the phases of a start, the idle warning of the bundle build.
        ticks = [0.0]
        def tick():
            ticks[0] += 40.0
            return ticks[0]
        fresh_ksp()
        def quick_bundle():
            qlog = os.path.join(repo, "build", "atmospheres-bundle.log")
            with open(qlog, "w") as f:
                f.write("Unity says it was quick\n")
            # the file system's mtime may lie a few ms before time.time() (read as "Unity wrote nothing"): 1 s after now, as Unity's own log
            os.utime(qlog, (time.time() + 1.0, time.time() + 1.0))
            return 0
        logged = []
        timed = Runner(repo, ksp, main, "selftest", log=logged.append, hooks={
            "ksp_running": lambda: False, "build": fake_build(), "launch": launcher("pass"), "vm": VmControl("gameserver", FakeVm(), log=lambda s: None),
            "free_gb": lambda: 40.0, "starts_log": os.path.join(main, "starts.jsonl"), "profile_cache": cache, "build_bundle": quick_bundle, "clock": tick,
            "gpu_busy": lambda: None})
        timed.lead_phases = [("lock wait", 1.0), ("preflight", 2.0)]
        rep = timed.execute(d5)
        names = [p["phase"] for p in rep["starts"][0]["phases"]]
        check("the first start's phases carry the run's phases in order", names[:5] == ["lock wait", "preflight", "bundle build", "build", "hash verify / install"]
              and names[-1] == "collect / report" and "game launch to first log line" in names, str(names))
        check("the phases are written into the run's JSON record", any(
            f.startswith("K-test-") and f.endswith(".json") and "phases" in read_json(os.path.join(repo, "build", "atmo-series", f))["starts"][0]
            for f in os.listdir(os.path.join(repo, "build", "atmo-series"))))
        check("the table of a start is printed with a total", any("phases" in line and "total" in line for line in logged))
        check("a bundle build much longer than Unity's log says is flagged as idle", any(line.startswith("WARN: the bundle build") for line in logged)
              and len(rep["phase_warnings"]) == 1)
        check("a bundle build within the margin is not flagged", idle_warning(100.0, 80.0) is None and idle_warning(100.0, 60.0) is not None
              and idle_warning(10.0, None) is None)
        marks_file = os.path.join(root, "marks.log")
        write(marks_file, "[LOG] boot\n[LOG] [ReDefinition] Probe: in flight with Kerbal X.\n[LOG] [ReDefinition] Probe: PASSED\n")
        clock = iter([10.0])
        watch = LogMarks(marks_file, lambda: next(clock))
        watch.step()
        check("the log marks find the first line, the flight, the probe and the verdict at the poll that saw them", watch.marks == {"first": 10.0, "flight": 10.0, "probe": 10.0, "verdict": 10.0}, str(watch.marks))
        check("the game's phases come from the marks and leave out a flight the log does not show",
              launch_phases(0.0, {"first": 5.0, "flight": 20.0, "probe": 20.0, "verdict": 50.0}, 60.0) == [
                  ("game launch to first log line", 5.0), ("game start to FLIGHT", 15.0), ("probe", 30.0), ("game exit", 10.0)]
              and [n for n, _s in launch_phases(0.0, {"first": 5.0, "probe": 20.0, "verdict": 50.0}, 60.0)] == [
                  "game launch to first log line", "probe", "game exit"])
        fresh_ksp()
        started = []
        refused = ""
        try:
            runner(build_bundle=lambda: 1, launch=lambda a, t, p: started.append(1) or ("quit", 0)).execute(d5)
        except Refusal as e:
            refused = str(e)
        check("a failed bundle build refuses the run (no start)", not started and "bundle build failed" in refused)
        fresh_ksp()
        os.remove(os.path.join(repo, *BUNDLE[0].split("/")))
        os.remove(os.path.join(ksp, *BUNDLE[1].split("/")))
        started = []

        def build_without_bundle():
            for wt, game in BUILD_ARTIFACTS:
                write(os.path.join(repo, *wt.split("/")), ("dll " + wt).encode(), True)
                write(os.path.join(ksp, *game.split("/")), ("dll " + wt).encode(), True)
            return 0
        rep = runner(build=build_without_bundle, build_bundle=lambda: 0, launch=lambda a, t, p: started.append(1) or ("quit", 0)).execute(d5)
        check("no bundle anywhere refuses the run (no start)", not started and not rep["ok"] and any("no shader bundle" in n for n in rep["notes"]))

        # 6. A killed game (crash mid-run) and an exception: files and mod folders are restored.
        fresh_ksp()
        def crash_launch(args, timeout, log_path):
            write(os.path.join(ksp, "saves", "ReDefinitionProbe", "persistent.sfs"), "half written")
            write(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "new side file.bin"), b"x", True)
            raise RuntimeError("boom")
        try:
            runner(launch=crash_launch).execute(defn)
            raised = False
        except RuntimeError:
            raised = True
        check("an exception mid-run propagates", raised)
        check("side files are restored after the exception", sha256(os.path.join(ksp, "saves/ReDefinitionProbe/persistent.sfs")) == before["saves/ReDefinitionProbe/persistent.sfs"]
              and not os.path.exists(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "new side file.bin"))
              and os.path.exists(os.path.join(ksp, "GameData", "ReDefinition", "Atmospheres", "PluginData", "sim.chk")))
        # the exception came in start run1; run2 (with the disabled mods) never began. Provoke it in run2.
        fresh_ksp()
        calls = {"n": 0}
        def crash_second(args, timeout, log_path):
            calls["n"] += 1
            if calls["n"] == 2:
                assert not os.path.isdir(os.path.join(ksp, "GameData", "scatterer")), "mods should be away during run2"
                raise RuntimeError("boom in run2")
            return launcher("pass")(args, timeout, log_path)
        try:
            runner(launch=crash_second).execute(defn)
        except RuntimeError:
            pass
        check("mod folders are renamed back after an exception", os.path.isdir(os.path.join(ksp, "GameData", "scatterer"))
              and os.path.isdir(os.path.join(ksp, "GameData", "EnvironmentalVisualEnhancements")) and not os.path.exists(os.path.join(ksp, DISABLED_DIR)))

        # 7. A deploy is refused while the stand-in KSP runs.
        fresh_ksp()
        standin = subprocess.Popen([py, "-c", "import time; time.sleep(60)"])
        try:
            started = []
            rep_err = None
            try:
                runner(running=lambda: gpu_lock.pid_alive(standin.pid), build=lambda: started.append("build") or 0).execute(defn)
            except Refusal as e:
                rep_err = str(e)
            check("a deploy is refused while the stand-in KSP runs", rep_err is not None and "runs" in rep_err and not started)
            mods = ModSets(ksp, lambda: gpu_lock.pid_alive(standin.pid))
            try:
                mods.disable(["EVE"])
                refused = False
            except Refusal:
                refused = True
            check("mod folders are not moved while the stand-in KSP runs", refused and os.path.isdir(os.path.join(ksp, "GameData", "EnvironmentalVisualEnhancements")))
        finally:
            standin.kill()
            standin.wait()
        check("tasklist output is read for KSP_x64.exe", tasklist_has_ksp("KSP_x64.exe   1234 Console") and not tasklist_has_ksp("INFO: No tasks are running"))

        # 8. A failing VM command does not stop the restore.
        fresh_ksp()
        rep = runner(vm=FakeVm(fail=True)).execute(defn)
        check("a failing VM stop does not stop the run or the restore", rep["ok"] and sha256(os.path.join(ksp, "settings.cfg")) == before["settings.cfg"])

        # 9. Memory below the limit refuses the start and still restores.
        fresh_ksp()
        started = []
        vm = FakeVm()
        rep = runner(free=lambda: 8.0, vm=vm, launch=lambda a, t, p: started.append(1) or ("quit", 0)).execute(defn)
        check("less than 12 GB free refuses the start", not started and not rep["ok"] and any("GB" in n for n in rep["notes"]))
        check("the VM is started again after a refused start", any("Start-VM" in c for c in vm.calls))

        # 10. The dry run validates against a recorded log.
        sample = os.path.join(root, "recorded.log")
        with open(sample, "w") as f:
            f.write("".join('noise\nATMORESULT {"series":"K-test","metric":"m%d","value":%d}\n' % (i, i) for i in range(1, 21)) + "Probe: PASSED\n")
        class A: pass
        a = A()
        a.worktree, a.series, a.dry, a.log, a.start, a.ksp, a.who = repo, "K-test", True, sample, "run1", None, None
        import io, contextlib
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            code = cmd_run(a)
        check("--dry judges a recorded log with the same table", code == 0 and "RESULT: PASS" in buf.getvalue(), buf.getvalue().splitlines()[-1])

        # 12. Aggregates and thresholds.
        r = evaluate_row({"metric": "x", "agg": "max", "max": 3}, [{"metric": "x", "value": 2}, {"metric": "x", "value": 5}])
        check("an aggregate and a threshold are judged", r[1] == "FAIL")
        r = evaluate_row({"metric": "x", "equals": 1.0, "tolerance": 0.1}, [{"metric": "x", "value": 1.05}])
        check("equals with a tolerance passes inside it", r[1] == "PASS")
        r = evaluate_row({"metric": "x", "required": False}, [])
        check("a missing optional line is SKIP", r[1] == "SKIP")

        # 13. The offline preflight (tools/atmo_preflight.py): every check with a failing and a passing fixture.
        import atmo_preflight
        atmo_preflight.selftest(check)

        # 14. apply_profile never injects KSPCF texture cache files; the loader guard ends a lost load.
        pcache = os.path.join(root, "pc14")
        pksp = os.path.join(root, "ksp14")
        tcrel = "GameData/KSPCommunityFixes/PluginData/TextureCache"
        for rel in (tcrel + "/textureData.json", tcrel + "/12345", "GameData/Other/a.cfg"):
            os.makedirs(os.path.dirname(os.path.join(pcache, *rel.split("/"))), exist_ok=True)
            with open(os.path.join(pcache, *rel.split("/")), "w") as f:
                f.write("x")
        with contextlib.redirect_stdout(io.StringIO()) as out14:
            skipped = apply_profile(pcache, pksp)
        check("apply_profile skips the KSPCF texture cache files and logs them",
              len(skipped) == 2 and not os.path.exists(os.path.join(pksp, *tcrel.split("/"))) and "skipped" in out14.getvalue()
              and os.path.isfile(os.path.join(pksp, "GameData", "Other", "a.cfg")))
        g = atmo_logguard.LogGuard(0)
        check("loader guard: 20 LOAD FAILED lines pass, 21 abort",
              g.feed_text("LOAD FAILED x\n" * 20, 1) is None and g.feed_text("LOAD FAILED x\n", 2) is not None)
        g = atmo_logguard.LogGuard(0)
        check("loader guard: a healthy load passes", g.feed_text("[LOG] a\n[LOG] b\n", 5) is None and g.tick(100) is None)
        g = atmo_logguard.LogGuard(0)
        g.feed_text("[LOG] a\n", 200)
        check("loader guard: 240 s of loading with 60 s silence aborts", g.tick(250) is None and g.tick(260) is None and g.tick(261) is not None)
        g = atmo_logguard.LogGuard(0)
        g.feed_text("Scene Change : From LOADING to MAINMENU\n", 10)
        check("loader guard: silence after the loading scene does not abort", g.tick(1000) is None)
        script = os.path.join(root, "fake_ksp.py")
        flog = os.path.join(root, "fake.log")
        with open(script, "w") as f:
            f.write("import sys,time\nwith open(sys.argv[1],'w') as g:\n    for i in range(50):\n        g.write('LOAD FAILED : x\\n'); g.flush()\n"
                    "time.sleep(60)\n")
        t14 = time.time()
        how, code = launch_game(root, [flog], 55, flog, exe_prefix=[sys.executable, script], poll=0.1)
        check("launch_game kills the game on the guard and says why", how.startswith("aborted: ") and time.time() - t14 < 30, how)

        # 15. S0 P08: the mod set of a single file below GameData's top level (OwnCloudsCfg), the field-tables store in and out, the cap of a
        # collected folder, the warm-up's command.
        k15 = os.path.join(root, "ksp15")
        cfg = os.path.join(k15, "GameData", "ReDefinition", "Atmospheres", "Clouds", "Clouds-Kerbin.cfg")
        write(cfg, "CLOUDS { }\n")
        write(os.path.join(k15, "GameData", "ReDefinition", "Atmospheres", "Clouds", "Other.cfg"), "x\n")
        ms = ModSets(k15, lambda: False)
        moved = ms.disable(["OwnCloudsCfg"])
        check("OwnCloudsCfg moves only Clouds-Kerbin.cfg out", moved == [["ReDefinition/Atmospheres/Clouds/Clouds-Kerbin.cfg", "OwnCloudsCfg"]]
              and not os.path.exists(cfg) and os.path.isfile(os.path.join(k15, "GameData", "ReDefinition", "Atmospheres", "Clouds", "Other.cfg")))
        ms.restore()
        check("OwnCloudsCfg comes back and the store is gone", os.path.isfile(cfg) and not os.path.exists(os.path.join(k15, DISABLED_DIR)))
        store15 = os.path.join(root, "store15")
        write(os.path.join(store15, "field-tables-00000000000000aa.bin"), b"tables", True)
        write(os.path.join(store15, "warm-up.txt"), "note\n")
        into = tables_into_game(store15, k15)
        game_tables = os.path.join(k15, *FIELD_TABLES_REL.split("/"))
        check("the store's table files go into the game's cache folder", into == ["field-tables-00000000000000aa.bin"]
              and os.path.isfile(os.path.join(game_tables, "field-tables-00000000000000aa.bin")) and not os.path.exists(os.path.join(game_tables, "warm-up.txt")))
        write(os.path.join(game_tables, "field-tables-00000000000000bb.bin"), b"game miss", True)
        back = tables_back_to_store(k15, store15)
        check("a table file the game wrote comes back into the store, the others stay", back == ["field-tables-00000000000000bb.bin"]
              and os.path.isfile(os.path.join(store15, "field-tables-00000000000000bb.bin")))
        # S0 P20 R3: the game's build inputs record comes back every time (the newest replaces the stored one), a key trace once
        write(os.path.join(store15, FIELD_INPUTS_FILE), "old\n")
        write(os.path.join(game_tables, FIELD_INPUTS_FILE), "game inputs\n")
        write(os.path.join(game_tables, "field-tables-00000000000000bb.key.txt"), "key bb\n")
        back2 = tables_back_to_store(k15, store15)
        with open(os.path.join(store15, FIELD_INPUTS_FILE), "r", encoding="utf-8") as f:
            inputs_now = f.read()
        check("the game's build inputs record replaces the store's, its key trace comes back once",
              back2 == [FIELD_INPUTS_FILE, "field-tables-00000000000000bb.key.txt"] and inputs_now == "game inputs\n", "%s %r" % (back2, inputs_now))
        # S0 P11: the terrain store in and out (a rebuilt file replaces the stored one; an unchanged one is not copied)
        tstore15 = os.path.join(root, "tstore15")
        write(os.path.join(tstore15, "terrain-Home.bin"), b"raster v1", True)
        tin = terrain_into_game(tstore15, k15)
        game_terrain = os.path.join(k15, *TERRAIN_REL.split("/"))
        check("the store's terrain rasters go into the game's cache folder", tin == ["terrain-Home.bin"]
              and os.path.isfile(os.path.join(game_terrain, "terrain-Home.bin")))
        tback_same = terrain_back_to_store(k15, tstore15)
        write(os.path.join(game_terrain, "terrain-Home.bin"), b"raster v2", True)
        write(os.path.join(game_terrain, "terrain-Other.bin"), b"other", True)
        tback = terrain_back_to_store(k15, tstore15)
        with open(os.path.join(tstore15, "terrain-Home.bin"), "rb") as f:
            home_now = f.read()
        check("terrain rasters come back: unchanged ones stay, a rebuilt one replaces the stored one, a new one is added",
              tback_same == [] and tback == ["terrain-Home.bin", "terrain-Other.bin"] and home_now == b"raster v2", "%s %s" % (tback_same, tback))
        cap15 = os.path.join(root, "cap15")
        for i, n in enumerate(("a.png", "b.png", "c.json")):
            write(os.path.join(cap15, n), b"x" * 100, True)
            os.utime(os.path.join(cap15, n), (1000000 + i, 1000000 + i))
        gone = prune_oldest(cap15, 150)
        check("the cap removes the oldest files first", [os.path.basename(p) for p in gone] == ["a.png", "b.png"]
              and os.path.isfile(os.path.join(cap15, "c.json")))
        cmd15 = warm_tables_command(repo, "dotnet")
        check("the warm-up builds without deploy and runs only the warm-up", "-p:DeployToGameData=false" in cmd15 and FIELD_TABLES_TEST in cmd15
              and "dotnet_test.py" not in " ".join(cmd15))
        # P08-CHECK N3: the warm-up's time limit and its proof of work
        class _Done:
            def __init__(self, code):
                self.returncode = code
        wstore = os.path.join(root, "wstore15")

        def run_nothing(cmd, **kw):
            return _Done(0)

        def run_hangs(cmd, **kw):
            raise subprocess.TimeoutExpired(cmd, kw.get("timeout"))

        def run_writes(cmd, **kw):
            store = kw["env"][FIELD_TABLES_VAR]
            write(os.path.join(store, "field-tables-00000000000000cc.bin"), b"t", True)
            write(os.path.join(store, "warm-up.txt"), "S0 tables warm-up: hit; definition hash 0; file field-tables-00000000000000cc.bin; 1.0 s\n")
            return _Done(0)
        with contextlib.redirect_stdout(io.StringIO()):
            c_none = warm_tables(repo, "dotnet", wstore, run=run_nothing)
            c_hang = warm_tables(repo, "dotnet", wstore, run=run_hangs, timeout=1)
            c_ok = warm_tables(repo, "dotnet", wstore, run=run_writes)
        check("the warm-up fails when no test wrote its note (filter matched nothing)", c_none == 3, str(c_none))
        check("the warm-up fails on its time limit", c_hang == 124, str(c_hang))
        check("the warm-up passes with a fresh note and its tables file", c_ok == 0, str(c_ok))
        seen_env = {}

        def run_sees(cmd, **kw):
            seen_env.update(kw["env"])
            return run_writes(cmd, **kw)
        with contextlib.redirect_stdout(io.StringIO()):
            warm_tables(repo, "dotnet", wstore, run=run_sees, terrain_store=tstore15)
        check("S0 P11: the warm-up gets the terrain store (home raster hash)", seen_env.get(TERRAIN_VAR) == tstore15)
        # P08-CHECK N5: the collect cap prunes only this start's folder
        kc = os.path.join(root, "kspc15")
        mc = os.path.join(root, "mainc15")
        for n in ("a.png", "b.png"):
            write(os.path.join(kc, "GameData", "s0", n), b"y" * 100, True)
        old = os.path.join(mc, ".local", "work", "s0", "series", "K-S0", "20261201-000000-k1", "old.json")
        write(old, b"z" * 500, True)
        rc = Runner(repo, kc, mc, hooks={"vm": object()}, log=lambda *a: None)
        rep15 = {"warnings": []}
        rc.collect({"collect": [{"from": "GameData/s0", "to": ".local/work/s0/series/K-S0", "capGb": 150.0 / 1024 ** 3}]}, rep15, "20261210-120000-k1")
        newdir = os.path.join(mc, ".local", "work", "s0", "series", "K-S0", "20261210-120000-k1")
        check("the collect cap keeps earlier starts and caps this start's own folder",
              os.path.isfile(old) and os.path.isdir(newdir) and sum(os.path.getsize(os.path.join(newdir, n)) for n in os.listdir(newdir)) <= 150)
        ok15, errs15 = True, []
        try:
            d15, errs15 = load_series(DEFAULT_REPO, "K-S0")
            pins15 = {e["file"]: e["set"] for e in effective_settings(d15, d15["starts"][0])}
            ok15 = not errs15 and d15.get("fieldTablesWarm") is True and d15.get("minFreeDiskGb") == 40 and d15.get("nativeCost") is True \
                and "OwnCloudsCfg" in d15["starts"][0].get("disableMods", []) \
                and pins15.get("GameData/ReDefinition/Main/PluginData/settings.cfg", {}).get("enabled") is False \
                and pins15.get("settings.cfg", {}).get("SCREEN_RESOLUTION_WIDTH") == 1920 and pins15.get("settings.cfg", {}).get("SCREEN_RESOLUTION_HEIGHT") == 1080
        except Refusal as e:
            ok15, errs15 = False, [str(e)]
        check("K-S0 is valid: warm-up, 40 GB, cloud config out, native 1920x1080 without upscaler (D-S0-BASE)", ok15, "; ".join(errs15))
        check("K-S0: only k20t warms in any case (fieldTablesWarmAlways)", ok15 and [s["id"] for s in d15["starts"] if warm_always([s])] == ["k20t"])

        # 16. GATE-DATA-REUSE (g): the bundle before the GPU lock, its reuse, its wait for a running GPU measurement; (f) the warm-up's skip.
        order = []

        class _Prep:
            bundle_phases = []

            def __init__(self, fail=False):
                self.fail = fail

            def prepare_bundle(self):
                order.append("bundle")
                if self.fail:
                    raise Refusal("the shader bundle build failed (exit 1)")
        info16, _w = prepare_then_lock(_Prep(), {"bundle": True}, lambda: order.append("lock") or {"since": 1})
        check("(g) the bundle is built before the GPU lock is taken", order == ["bundle", "lock"] and info16 == {"since": 1}, str(order))
        order[:] = []
        try:
            prepare_then_lock(_Prep(fail=True), {"bundle": True}, lambda: order.append("lock"))
        except Refusal:
            pass
        check("(g) a failed bundle build never takes the GPU lock", order == ["bundle"], str(order))
        order[:] = []
        prepare_then_lock(_Prep(), {}, lambda: order.append("lock"))
        check("(g) a series without a bundle only takes the lock", order == ["lock"], str(order))

        repo16 = os.path.join(root, "repo16")
        write(os.path.join(repo16, "unity", "Assets", "S", "a.shader"), "Shader \"A\" {}")
        write(os.path.join(repo16, "tools", "build_atmospheres_bundle.ps1"), "# script")
        builds16, busy16, slept16 = [], [], []

        def build16():
            builds16.append(1)
            write(os.path.join(repo16, *BUNDLE[0].split("/")), b"bundle %d" % len(builds16), True)
            return 0

        def r16():
            return Runner(repo16, ksp, main, "selftest", log=lambda s: None, hooks={
                "vm": object(), "build_bundle": build16, "gpu_busy": lambda: busy16.pop(0) if busy16 else None, "sleep": slept16.append,
                "bundle_log": os.path.join(repo16, "build", "none.log")})
        r16().prepare_bundle()
        ra = r16()
        ra.prepare_bundle()
        check("(g) an unchanged bundle is reused (no second Unity build)", len(builds16) == 1 and [n for n, _s in ra.bundle_phases] == ["bundle reused"]
              and ra.bundle_ready, str(ra.bundle_phases))
        write(os.path.join(repo16, "unity", "Assets", "S", "a.shader"), "Shader \"A\" { changed }")
        r16().prepare_bundle()
        check("(g) a changed shader builds the bundle again", len(builds16) == 2)
        write(os.path.join(repo16, *BUNDLE[0].split("/")), b"replaced by hand", True)
        r16().prepare_bundle()
        check("(g) a bundle changed since its stamp is built again", len(builds16) == 3)
        write(os.path.join(repo16, "unity", "Assets", "S", "a.shader"), "Shader \"A\" { changed twice }")
        busy16[:] = ["KSP_x64.exe", "WeatherPlayer.exe"]
        rb = r16()
        rb.prepare_bundle()
        check("(g) the bundle build waits while a game or player runs (GATE-HOLD)", len(builds16) == 4 and slept16 == [10.0, 10.0]
              and [n for n, _s in rb.bundle_phases] == ["bundle wait (GPU run)", "bundle build"], str(rb.bundle_phases))
        check("(g) without unity/Assets there is no reuse", bundle_inputs_digest(os.path.join(root, "nothing")) is None
              and not bundle_current(os.path.join(root, "nothing"), None))

        store16 = os.path.join(root, "store16")
        terr16 = os.path.join(root, "terrain16")
        write(os.path.join(repo16, "src", "A.cs"), "class A {}")
        write(os.path.join(store16, FIELD_INPUTS_FILE), "inputs 1\n")
        write(os.path.join(terr16, "terrain-Kerbin.bin"), b"raster", True)
        dg = warm_inputs_digest(repo16, store16, terr16)
        check("(f) no stamp: the warm-up runs", dg is not None and warm_skip_file(store16, dg) is None)
        write(os.path.join(store16, "field-tables-00000000000000dd.bin"), b"t", True)
        write(os.path.join(store16, "warm-up.txt"), "S0 tables warm-up: hit; file field-tables-00000000000000dd.bin; 1.0 s\n")
        write_warm_stamp(store16, dg)
        check("(f) same code and inputs with the tables file in the store: skipped", warm_skip_file(store16, warm_inputs_digest(repo16, store16, terr16))
              == "field-tables-00000000000000dd.bin")
        for label, change, undo in (
                ("a source change", lambda: write(os.path.join(repo16, "src", "A.cs"), "class A { int x; }"), lambda: write(os.path.join(repo16, "src", "A.cs"), "class A {}")),
                ("a new field-inputs.txt", lambda: write(os.path.join(store16, FIELD_INPUTS_FILE), "inputs 2\n"), lambda: write(os.path.join(store16, FIELD_INPUTS_FILE), "inputs 1\n")),
                ("a new terrain raster", lambda: write(os.path.join(terr16, "terrain-Kerbin.bin"), b"raster 2", True), lambda: write(os.path.join(terr16, "terrain-Kerbin.bin"), b"raster", True)),
                ("a missing tables file", lambda: os.remove(os.path.join(store16, "field-tables-00000000000000dd.bin")),
                 lambda: write(os.path.join(store16, "field-tables-00000000000000dd.bin"), b"t", True))):
            change()
            check("(f) %s runs the warm-up again" % label, warm_skip_file(store16, warm_inputs_digest(repo16, store16, terr16)) is None)
            undo()
        warmed16 = []

        def warm16(store):
            warmed16.append(1)
            write(os.path.join(store, "field-tables-00000000000000ee.bin"), b"t", True)
            write(os.path.join(store, "warm-up.txt"), "S0 tables warm-up: hit; file field-tables-00000000000000ee.bin; 1.0 s\n")
            return 0
        d16 = json.loads(json.dumps(defn))
        d16["fieldTablesWarm"] = True
        store16b = os.path.join(root, "store16b")

        def run16(d):
            fresh_ksp()
            rr = Runner(repo, ksp, main, "selftest", log=lambda s: None, hooks={
                "ksp_running": lambda: False, "build": fake_build(), "launch": launcher("pass"), "vm": VmControl("gameserver", FakeVm(), log=lambda s: None),
                "free_gb": lambda: 40.0, "starts_log": os.path.join(main, "starts.jsonl"), "profile_cache": cache, "gpu_busy": lambda: None,
                "warm_tables": warm16, "warm_digest": lambda: "digest16", "tables_store": store16b})
            return rr.execute(d, "run1")
        p1 = [p["phase"] for p in run16(d16)["starts"][0]["phases"]]
        rep16 = run16(d16)
        p2 = [p["phase"] for p in rep16["starts"][0]["phases"]]
        check("(f) the run warms once, then skips on the same inputs and still copies the tables into the game",
              len(warmed16) == 1 and "tables warm-up" in p1 and "tables warm-up skipped" in p2
              and rep16["starts"][0].get("tables_in") == ["field-tables-00000000000000ee.bin"], "%s / %s" % (p1, p2))
        d16["starts"][0]["fieldTablesWarmAlways"] = True
        run16(d16)
        check("(f) a start with fieldTablesWarmAlways warms in any case (k20t)", len(warmed16) == 2)
    finally:
        shutil.rmtree(root, ignore_errors=True)
    print("selftest: %s" % ("PASSED" if not failures else "FAILED (%s)" % ", ".join(failures)))
    return 0 if not failures else 1


def main(argv):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("--worktree", default=DEFAULT_REPO, help="the worktree to build and read series from (default: this script's)")
    sub = p.add_subparsers(dest="cmd", required=True)
    s = sub.add_parser("run")
    s.add_argument("series")
    s.add_argument("--start")
    s.add_argument("--who")
    s.add_argument("--ksp")
    s.add_argument("--dry", action="store_true")
    s.add_argument("--log")
    s.add_argument("--free-memory-gb", type=float, default=None, help="the free RAM the preflight and the run ask for, this run only (default: the series' freeMemoryGb, 9)")
    s = sub.add_parser("preflight")
    s.add_argument("series")
    s.add_argument("--start")
    s.add_argument("--who")
    s.add_argument("--ksp")
    s = sub.add_parser("prebuild", help="build the series' shader bundle ahead of a run (unity lock, no GPU lock)")
    s.add_argument("series")
    s.add_argument("--start")
    s.add_argument("--who")
    s.add_argument("--ksp")
    s = sub.add_parser("validate")
    s.add_argument("series", nargs="?")
    s = sub.add_parser("modset-restore")
    s.add_argument("--ksp")
    sub.add_parser("selftest")
    args = p.parse_args(argv)
    if args.cmd == "selftest":
        return _selftest()
    if args.cmd == "validate":
        return cmd_validate(args)
    if args.cmd == "preflight":
        return cmd_preflight(args)
    if args.cmd == "modset-restore":
        return cmd_modset_restore(args)
    if args.cmd == "prebuild":
        return cmd_prebuild(args)
    return cmd_run(args)


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
