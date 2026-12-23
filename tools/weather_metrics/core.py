"""The collector every package's series uses (a scene that judges itself) and the two series of the player's own checks."""
from weather_metrics import Metric, Stage, register_series


def player_judged(label):
    """A collector for a scene that judges itself: its {metric,value,limit,pass} lines as they are, the player's verdict included."""
    def collect(ctx):
        return [Metric.given(name, value, limit, verdict) for name, (value, limit, verdict) in ctx.player_metrics(label).items()]
    return collect


register_series("world", [Stage("scene", ["-mode", "scene", "-scene", "world-check"])], player_judged("scene"), exclusive=False)


register_series("contrib", [Stage("scene", ["-mode", "scene", "-scene", "contrib-check"])], player_judged("scene"), exclusive=False)
