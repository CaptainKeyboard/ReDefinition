"""The photon-walk references of the cloud light (E40 ML light): the walks against what they must reproduce. The light's law is checked against the walks in C#
(tests/ReDefinition.Tests/Atmospheres/T03/CloudLightLawTests.cs).

    python -m unittest tools.tests.test_light_mc
"""
import math
import os
import sys
import unittest

sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))

from weather_metrics import light_mc_slab as L  # noqa: E402
from weather_metrics import light_mc_sphere as S  # noqa: E402


class PhotonWalk(unittest.TestCase):
    def test_a_thick_sphere_sends_most_of_the_light_back_and_the_front_is_brighter_than_the_shadow_side(self):
        res = S.run(60.0, 20000, seed=4)
        front = S.stats(res["img1"][0] + res["img2"][0])[0]
        back = S.stats(res["img1"][6] + res["img2"][6])[0]
        self.assertGreater(front, 5.0 * back)
        # the sunlit centre of a thick cell reads like a card facing the sun (0.5 to 1.1 W)
        centre = S.centre(res["img1"][0] + res["img2"][0])
        self.assertTrue(0.5 < centre < 1.1, centre)

    def test_a_thinner_sphere_scatters_a_larger_share_of_its_light_once(self):
        # optical depth 2 across: 0.41 of the front's light is scattered once (measured, 20000 photons); at 60 far less
        share = {}
        for tau in (2.0, 60.0):
            res = S.run(tau, 20000, seed=3)
            share[tau] = S.stats(res["img1"][0])[0] / S.stats(res["img1"][0] + res["img2"][0])[0]
        self.assertGreater(share[2.0], 2.0 * share[60.0])

    def test_the_top_of_a_thick_slab_brightens_with_the_sun(self):
        # the flux through the top grows with the sine of the sun's elevation: about 2 from 30 to 70 degrees
        k = L.VIEWS.index((53, 0))
        walk = {sun: L.run(100.0, sun, 20000, seed=7) for sun in (30.0, 70.0)}
        w = {sun: float(r["L1"][k] + r["L2"][k]) for sun, r in walk.items()}
        self.assertGreater(w[70.0] / w[30.0], 1.7)
        self.assertLess(w[70.0] / w[30.0], math.sin(math.radians(70.0)) / math.sin(math.radians(30.0)) * 1.2)


if __name__ == "__main__":
    unittest.main()
