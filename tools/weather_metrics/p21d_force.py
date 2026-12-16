"""P21D-2. Check both forced regime paths and retain the original I1 gates."""
import math
import os

from build_weather_player import MAIN_ROOT
from weather_metrics import Metric, Stage, register_series


TEXELS = 4096
CHANNELS = "Ci Cc Cs Ac As Ns Sc St Cu Cb total_cover".split()
# Fixed UT, three initial keyframes and one steady keyframe. Extra
# trace iterations can occur when the asynchronous counter lags.
MIN_DISPATCHES = {"cold": {"rdf": 1140, "regime": 192},
                  "steady": {"rdf": 157, "regime": 64}}


def requirements():
    """Yield the required rows and their inclusive numeric ranges."""
    for key in ("compute_loaded", "raster_loaded", "gpu_timer_available", "bracket_ready",
                "force.reachable", "force.keyframe_ready", "force.cu_solution", "force.cu_only",
                "force.packs_fit", "completed"):
        yield "i1." + key, 1, 1
    yield "i1.force.cover_miss_abs", 0, .05
    yield "i1.force.cu_reachable", 0, 1
    yield "i1.force.cu_reached", 0, 1
    yield "i1.force.cu_miss_abs", 0, 1
    yield "i1.pack_overflows", 0, 0
    yield "i1.keypack_overflow_frames", 0, 0
    yield "i1.gpu.load_blits", 200, 200
    yield "i1.cold.background_frames", 20, 20
    yield "i1.cold.queue_depth", 1, 1
    yield "i1.gpu.dispatch_max_ms", 0, .5
    for phase in ("cold", "steady"):
        yield "i1." + phase + ".guard_ok", 1, 1
        yield "i1." + phase + ".keyframes_ready", 3 if phase == "cold" else 1, math.inf
        yield "i1." + phase + ".load_measured", 1, 1
        yield "i1." + phase + ".load_median_ms", 3, math.inf
        for path in ("rdf", "regime"):
            part = phase + "." + path
            yield "i1.gpu." + part + ".count", MIN_DISPATCHES[phase][path], math.inf
            yield "i1.gpu." + part + ".max_ms", 0, .5
            yield "i1.gpu.lost." + part, 0, 0

    def errors(prefix, n=None):
        yield prefix + ".n", n or 1, n or math.inf
        yield prefix + ".max", 0, math.inf
        yield prefix + ".above_0_01", 0, n or math.inf
        yield prefix + ".mean", 0, .001
        yield prefix + ".share_above_0_01", 0, .001

    yield from errors("i1.g4", TEXELS)
    for channel in CHANNELS:
        yield from errors("i1.parity." + channel, TEXELS)
    for path in ("rdf", "w"):
        yield "i1.force." + path + ".ns_cu.cu_core_texels", 1, math.inf
        yield "i1.force." + path + ".ns_cu.cu_core_mean", .25, .35
        yield "i1.force." + path + ".ns_cu.cu_core_miss_abs", 0, .05
        yield "i1.force." + path + ".ns_cu.cu_foreign_max", 0, 0
        for order in ("ns_cu", "cu_ns"):
            prefix = "i1.force." + path + "." + order + "."
            yield prefix + "complete", 1, 1
            for group in ("edge", "overlap", "core_edge", "core"):
                base = prefix + group + "."
                yield base + "sampled", 1, 1
                for channel in CHANNELS:
                    yield from errors(base + channel)


def collect(ctx):
    rows = ctx.player_metrics("parity")
    metrics = [Metric.given(name, *values) for name, values in sorted(rows.items())]
    for name, lower, upper in requirements():
        value = rows[name][0] if name in rows else math.nan
        if not math.isfinite(value) or not lower <= value <= upper:
            metrics.append(Metric.flag("invalid." + name, False))
    return metrics


def profile(ctx):
    rows = ctx.player_metrics("parity")
    return collect(ctx) + [Metric.flag("split_load", rows.get("i1.gpu.load_parts", (0,))[0] == 100)]


_args = ["-mode", "scene", "-scene", "p20b-i1-parity",
         "-terrainDir", os.path.join(MAIN_ROOT, ".local", "work", "s0", "terrain"),
         "-i1Ut", "12445200", "-i1Texels", str(TEXELS), "-i1GpuLoadBlits", "200"]
register_series("p21d-force-parity", [Stage("parity", _args, size=(1920, 1080))], collect, exclusive=True)
register_series("p21d-force-profile", [
    Stage("parity", _args + ["-i1SplitLoad", "1"], size=(1920, 1080))
], profile, exclusive=True)
