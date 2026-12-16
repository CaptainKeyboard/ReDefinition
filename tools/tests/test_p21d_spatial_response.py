from pathlib import Path
import sys
import unittest

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from p21d_spatial_response import translated_response


class SpatialResponseTests(unittest.TestCase):
    def setUp(self):
        self.climate = np.array([[-1., .42], [-2., .43], [100., .46], [2600., .51]])
        self.support = np.array([.25, .75, .9, 0.])
        self.demand = np.array([.5, .25, .45, .2])
        self.area = np.full((4, 9), 1 / 36)

    def derive(self):
        return translated_response(self.climate, self.support, self.demand, self.area)

    def test_zero_displacement_preserves_capped_site_mass(self):
        values = self.derive()
        self.assertEqual((9, 5, 5), values.shape)
        np.testing.assert_allclose(values[:, 2, 2], (.25 + .25 + .45) / 4)

    def test_relative_frequency_cannot_exceed_one(self):
        # The first two sites move into the third site's bin. Their relative
        # exposures are 0.5 and 1.5, destination frequency .9 and intensity .5.
        values = self.derive()
        np.testing.assert_allclose(values[:, 3, 3], (.45 + 1.) * .5 / 4)
        np.testing.assert_array_equal(values[:, 4, 4], 0.)

    def test_empty_activity_has_no_response(self):
        self.support[:] = 0
        np.testing.assert_array_equal(self.derive(), 0.)

    def test_invalid_inputs_are_rejected(self):
        self.demand[0] = np.nan
        with self.assertRaises(ValueError):
            self.derive()
        self.demand[0] = .25
        self.area[:, 0] = 0
        with self.assertRaises(ValueError):
            self.derive()
