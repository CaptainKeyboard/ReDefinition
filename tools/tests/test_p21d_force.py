"""Replay partial or broken metric streams without Unity."""
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from weather_metrics import Context, SERIES
from weather_metrics.p21d_force import collect, profile, requirements


class ForceSeriesTests(unittest.TestCase):
    def setUp(self):
        self.rows = {name: (minimum, "info") for name, minimum, _ in requirements()}

    def failures(self, collector=collect):
        lines = ["{%s,%s,-,%s}" % (name, value, verdict)
                 for name, (value, verdict) in self.rows.items()]
        metrics = collector(Context("p21d-force-parity", {}, {"parity": lines}, {}))
        return [m.name for m in metrics if not m.passed()]

    def test_complete(self):
        series = SERIES["p21d-force-parity"]
        self.assertTrue(series["exclusive"])
        self.assertEqual([(1920, 1080)], [s.size for s in series["stages"]])
        self.assertEqual(188, sum(k.endswith(".n") for k in self.rows))
        self.assertEqual([], self.failures())

    def test_partial(self):
        name = "i1.force.w.cu_ns.core_edge.Cb.n"
        del self.rows[name]
        self.assertEqual(["invalid." + name], self.failures())

    def test_diagnostic_requires_markers_and_keeps_dispatch_limit(self):
        trial = SERIES["p21d-force-profile"]
        self.assertTrue(trial["exclusive"])
        self.assertEqual((1920, 1080), trial["stages"][0].size)
        self.assertNotIn("-i1SplitLoad", SERIES["p21d-force-parity"]["stages"][0].extra)
        self.assertEqual(["split_load"], self.failures(profile))
        self.rows["i1.gpu.load_parts"] = (100, "info")
        self.assertEqual([], self.failures(profile))
        self.rows["i1.gpu.dispatch_max_ms"] = (.51, "true")
        self.assertEqual(["invalid.i1.gpu.dispatch_max_ms"], self.failures(profile))

    def test_invalid_values(self):
        for name, value in (("i1.g4.n", 4095), ("i1.parity.Ci.mean", "nan"),
                            ("i1.cold.background_frames", 19), ("i1.cold.queue_depth", 2),
                            ("i1.gpu.cold.rdf.count", 1139), ("i1.gpu.steady.regime.count", 63),
                            ("i1.gpu.lost.steady.rdf", 1), ("i1.gpu.dispatch_max_ms", .5001),
                            ("i1.force.rdf.ns_cu.edge.Ns.share_above_0_01", .0011)):
            self.rows[name] = (value, "true")
            self.assertIn("invalid." + name, self.failures())

    def test_preserve_player_failure(self):
        self.rows["additional"] = (0, "false")
        self.assertEqual(["additional"], self.failures())

    def test_saturated_cumulus_still_needs_cover_and_purity(self):
        self.rows["i1.force.cu_reachable"] = (0, "info")
        self.rows["i1.force.cu_reached"] = (.24562, "info")
        self.rows["i1.force.cu_miss_abs"] = (.05438, "info")
        self.assertEqual([], self.failures())
        for key, value in (("cu_solution", 0), ("w.ns_cu.cu_core_mean", .249),
                           ("w.ns_cu.cu_foreign_max", .001), ("rdf.ns_cu.cu_core_miss_abs", .051)):
            self.rows["i1.force." + key] = (value, "info")
            self.assertIn("invalid.i1.force." + key, self.failures())
