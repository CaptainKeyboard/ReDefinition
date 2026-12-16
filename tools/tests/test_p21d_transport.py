"""Synthetic NCEP rows for the Python/Node boundary. No external data."""
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import unittest

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import p21d_transport as transport


@unittest.skipUnless(shutil.which('node'), 'Requires Node.js for the transport worker')
class TransportTests(unittest.TestCase):
    def test_profile_and_held_out_diagonal(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            rows = np.zeros((2, 34), dtype='<f8')
            rows[:, :6] = [5120, 0, 0, 309, 101325, 100]
            rows[1, 5] = 0
            rows[:, 6:16] = [110, 750, 1500, 3000, 4200, 5600, 7200, 9300, 10500, 12000]
            rows[:, 16:26] = np.maximum(210, 309 - rows[:, 6:16] * .009)
            rows[:, 26:] = 90
            rows.tofile(root / 'columns_2013.bin')
            transport.run_node(root, 'profiles', [2013])
            profiles = np.fromfile(root / 'profiles_2013.bin', '<f8').reshape(-1, 36)
            np.testing.assert_array_equal(profiles[:, 3], [0, 5000])
            self.assertAlmostEqual(profiles[0, 34], 264)
            self.assertGreater(profiles[0, 14], .8)
            # Vary the histogram by fold to also test the binary stride.
            p = np.zeros((12000, 101, 10), dtype='<f8')
            p[:, 90, :] = 1
            p[:, 90, 2] = 0
            p[:, 40, 2] = 1
            p.tofile(root / 'midpoint.bin')
            transport.run_node(root, 'flux', [2013])
            flux = np.fromfile(root / 'flux_2013.bin', '<f8').reshape(-1, 10)
            np.testing.assert_array_equal(flux[1], 0)
            self.assertEqual(flux[0, 0], 0)
            self.assertGreater(flux[0, 1], 0)
            self.assertLess(flux[0, 2], flux[0, 1])
            np.testing.assert_array_equal(flux[0, 3:], flux[0, 1])

    def test_incomplete_surface_row_fails_before_output(self):
        with tempfile.TemporaryDirectory() as name:
            root = Path(name)
            np.zeros(33, dtype='<f8').tofile(root / 'columns_2013.bin')
            result = subprocess.run(['node', str(Path(transport.__file__).with_suffix('.mjs')),
                                     name, 'profiles', '2013'], capture_output=True)
            self.assertNotEqual(result.returncode, 0)
            self.assertFalse((root / 'profiles_2013.bin').exists())
