"""The cost of a small light network per march sample, measured in the weather player (AKTUELLER-PLAN A7 / A10 step 1).

  python tools/build_weather_player.py --series light-net-cost   the scene light-net-cost: GPU milliseconds (exclusive GPU lock)

A measuring series, not a check of the product: the player's scene light-net-cost (tests/WeatherPlayer/Assets/Runner/LightNetCostScene.cs)
times a full-screen pass that does, per march sample, the reads and the network the light candidate needs, at the production march's half
resolution and at the full internal picture. It writes lightnet.<w>x<h>.s<N>.reads_ms and .net_ms as info lines. It needs the proxy
beside the player for the GPU timestamps.
"""
import os
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

from weather_metrics import Stage, register_series  # noqa: E402
from weather_metrics.core import player_judged  # noqa: E402

register_series("light-net-cost", [Stage("scene", ["-mode", "scene", "-scene", "light-net-cost"])], player_judged("scene"), exclusive=True, who="light-net")
