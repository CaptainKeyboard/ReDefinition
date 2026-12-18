"""P22 round 2 GPU attempt: p20b-i1-parity, p21-t2 and the 480-key R0 capture in ONE player start (scene p22-round2)."""
import csv
import os

from build_weather_player import MAIN_ROOT
from weather_metrics import Metric, Stage, register_series

# The frozen 480 random keys of round 1 (p22-1697/frames.csv, group random; P22CatalogueExplore.RandomKeys).
with open(os.path.join(MAIN_ROOT, ".local", "work", "s0", "p22-1697", "frames.csv"), encoding="utf-8-sig") as _f:
    KEYS = [int(p["ut"]) for p in csv.DictReader(_f) if p["group"] == "random"]


def collect(ctx):
    rows = ctx.player_metrics("run")
    metrics = [Metric.given(name, *values) for name, values in sorted(rows.items())]
    for key in ("p22.complete", "p22.inputs", "i1.completed", "t2.completed"):
        metrics.append(Metric.flag("present." + key, rows.get(key, (0,))[0] == 1))
    return metrics


_args = ["-mode", "scene", "-scene", "p22-round2",
         "-terrainDir", os.path.join(MAIN_ROOT, ".local", "work", "s0", "terrain"),
         "-p22Keys", ",".join(map(str, KEYS))]
register_series("p22-round2-gpu2", [Stage("run", _args, size=(1920, 1080), timeout=5400)], collect, exclusive=True)
