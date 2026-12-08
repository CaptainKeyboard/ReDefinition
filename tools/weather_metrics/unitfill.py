"""The GPU fill of the cumulus units against the CPU fill (AKTUELLER-PLAN H, B4.1).

  python tools/build_weather_player.py --series unit-fill   the scene unit-fill: parity cell by cell, then GPU milliseconds (exclusive GPU lock)

The player's scene unit-fill (tests/WeatherPlayer/Assets/Runner/UnitFillScene.cs) fills a periodic block of 256 x 256 x 90 cells of 40 m
with 600 cumulus units on the CPU (src/Atmospheres/Units/UnitFill.cs) and on the GPU (the shader Hidden/ReDefinition/Atmospheres/UnitFill)
from the same domes and noise, compares the two cell by cell and times the GPU passes. It needs the proxy beside the player for the times.
"""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

from weather_metrics import Stage, register_series  # noqa: E402
from weather_metrics.core import player_judged  # noqa: E402

register_series("unit-fill", [Stage("scene", ["-mode", "scene", "-scene", "unit-fill"])], player_judged("scene"), exclusive=True, who="unit-fill")
# B4.2b: the units' light on the GPU against the CPU twin (tests/WeatherPlayer/Assets/Runner/UnitLightScene.cs)
register_series("unit-light", [Stage("scene", ["-mode", "scene", "-scene", "unit-light"])], player_judged("scene"), exclusive=True, who="unit-light")
# B4.3b: the march through two nested volumes (tests/WeatherPlayer/Assets/Runner/NestedMarchScene.cs)
register_series("nested-march", [Stage("scene", ["-mode", "scene", "-scene", "nested-march"])], player_judged("scene"), exclusive=True, who="nested-march")
# B4.4b: the coarse light's factor on the GPU against the C# twin (tests/WeatherPlayer/Assets/Runner/CoarseLightScene.cs)
register_series("coarse-light", [Stage("scene", ["-mode", "scene", "-scene", "coarse-light"])], player_judged("scene"), exclusive=False, who="coarse-light")
