"""Synthetic D-P21D-6 tests. No network access or observational data required."""
import contextlib
import io
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import Mock, patch

import numpy as np

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import p21d_earth_closure as closure


class EarthClosureTests(unittest.TestCase):
    @staticmethod
    def columns():
        # Two times, with the upper comparison between 250 and 200 hPa.
        def levels(values):
            return np.tile(np.array(values, dtype=float)[None, :, None, None], (2, 1, 1, 1))

        one = np.ones((2, 1, 1))
        d = dict(t0=280*one, rh0=0*one, ps=50000*one, pw=one,
                 t=levels([300, 295, 290, 285, 280, 275, 260, 240]),
                 z=levels([3000, 4000, 5500, 7000]))
        extra = dict(hgt=levels([9000, 10000, 11500]), air=levels([230, 215]))
        return d, np.array([[5750.]]), extra

    def test_high_terrain_interpolates_temperature_and_log_pressure_above_250_hpa(self):
        s = closure.spread
        d, z, extra = self.columns()
        dh, _, tm, qm = s.fields(d, z, extra)
        q = s.mix(s.es_water(222.5), np.sqrt(250*200))
        np.testing.assert_array_equal(tm, 222.5)
        np.testing.assert_allclose(qm, q, rtol=1e-12)
        np.testing.assert_allclose(dh, s.CP*(280-222.5)-s.G*5000-s.LV*q, rtol=1e-12)
        with self.assertRaisesRegex(ValueError, "Unbracketed"):
            s.fields(d, z+1000, extra)

    def test_single_cached_frame_cannot_broadcast_across_times(self):
        for field in ("pw", "ps", "rh0", "t0"):
            with self.subTest(field=field):
                d, z, extra = self.columns()
                d[field] = d[field][:1]
                with self.assertRaisesRegex(ValueError, field):
                    closure.spread.fields(d, z, extra)

    def test_invalid_cached_values_cannot_disappear_in_clipping_or_interpolation(self):
        for field in ("pw", "rh0", "z", "hgt"):
            with self.subTest(field=field):
                d, z, extra = self.columns()
                (d if field in d else extra)[field].flat[0] = np.inf
                with self.assertRaisesRegex(ValueError, field):
                    closure.spread.fields(d, z, extra)

    def test_incomplete_cached_pressure_columns_are_rejected(self):
        for field in ("t", "z", "hgt", "air"):
            with self.subTest(field=field):
                d, z, extra = self.columns()
                data = d if field in d else extra
                data[field] = data[field][:, :-1]
                with self.assertRaisesRegex(ValueError, field):
                    closure.spread.fields(d, z, extra)
                del data[field]
                with self.assertRaisesRegex(ValueError, field):
                    closure.spread.fields(d, z, extra)

    def test_bad_first_import_never_populates_the_cache(self):
        axes = {"lat": np.arange(90, -91, -2.5), "lon": np.arange(0, 360, 2.5)}
        grid = np.zeros((1, 73, 144))
        masked = np.ma.array(grid, mask=grid == 0)
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            for z, land in ((masked, grid), (grid, masked), (grid, grid - 1), (grid, grid + 2),
                            (grid, grid + np.nan)):
                source = Mock()
                source.Dataset.side_effect = [
                    contextlib.nullcontext(dict(axes, hgt=z)),
                    contextlib.nullcontext(dict(axes, land=land))]
                with patch.dict(sys.modules, {"netCDF4": source}), self.assertRaises(ValueError):
                    closure.geography(root)
                self.assertFalse((root / "surface.npz").exists())

    def test_wrong_thunder_axes_fail_before_loading_pixels(self):
        ds = {"mon": np.arange(1, 13), "lat": 89.975 - np.arange(3600)*.05,
              "lon": -179.975 + np.arange(7200)*.05,
              "thunder_hours": np.broadcast_to(0., (3600, 7200, 12))}
        with patch.object(closure, "monthly", return_value=contextlib.nullcontext(ds)):
            with self.assertRaisesRegex(ValueError, "longitude, latitude, month"):
                closure.thunder(Path("."), np.zeros((73, 144), dtype=bool), [2023])

    def test_surface_cache_preserves_boolean_masks_and_finite_terrain(self):
        land = np.zeros((73, 144), dtype=bool)
        land[0, 0] = True
        z = np.zeros(land.shape)
        z[0, 0] = -12
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            path = root / "surface.npz"
            np.savez(path, z=z, land=land)
            terrain, mask = closure.geography(root)
            np.testing.assert_array_equal(terrain, z)
            np.testing.assert_array_equal(mask, land)
            for heights, classes in ((z.T, land), (z, land.T), (z, land.astype(int)),
                                     (np.where(land, np.nan, z), land)):
                np.savez(path, z=heights, land=classes)
                with self.assertRaises(ValueError):
                    closure.geography(root)

    def test_bad_monthly_input_is_rejected_before_binning(self):
        land = np.zeros((73, 144), dtype=bool)
        for value in (np.nan, np.inf, -1.0):
            ds = {"mon": np.arange(1, 13), "lat": 89.975 - np.arange(3600)*.05,
                  "lon": -179.975 + np.arange(7200)*.05,
                  "thunder_hours": np.broadcast_to(value, (7200, 3600, 12))}
            with patch.object(closure, "monthly", return_value=contextlib.nullcontext(ds)):
                with self.assertRaisesRegex(ValueError, "Incomplete thunder hours"):
                    closure.thunder(Path("."), land, [2023])

    def test_inclusive_limits_without_tolerance(self):
        x = np.array([np.nextafter(.70, 0), .70, 1, 1.30, np.nextafter(1.30, 2)])
        np.testing.assert_array_equal(closure.within_bar(x), [False, True, True, True, False])

    def test_global_normalisation_includes_both_polar_bands(self):
        observed = np.zeros((9, 2))
        observed[:7, 0] = 1
        model = observed[:, ::-1].copy()
        model[7:, 1] = [1, 2]
        np.testing.assert_allclose(closure.band_ratios(model, observed), [.7]*7)
        model[6, 1] = 0
        self.assertEqual(closure.band_ratios(model, observed)[6], 0)

    def test_missing_reference_or_invalid_data_cannot_pass(self):
        valid = np.ones((9, 2))
        for bad in (np.zeros_like(valid), valid[:7], -valid, valid*np.nan, valid*np.inf):
            with self.assertRaises(ValueError):
                closure.band_ratios(bad, valid)
            with self.assertRaises(ValueError):
                closure.band_ratios(valid, bad)
        ref = valid.copy()
        ref[6] = 0
        with self.assertRaises(ValueError):
            closure.band_ratios(valid, ref)

    def test_check_rejects_partial_or_target_only_before_io(self):
        for args in (["--target-only"], ["--years", "2013-2018"]):
            with patch.object(sys, "argv", ["test", "--cache", ".", "--wwlln", ".", "--check", *args]), \
                    contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit) as result:
                closure.main()
            self.assertEqual(result.exception.code, 2)

    def test_only_full_drive_against_combined_fixed_target_decides(self):
        land = np.zeros((73, 144), dtype=bool)
        land[:, 72:] = True
        area = np.zeros((9, 73, 144))
        for i in range(9):
            area[i, i, :] = 1 / (9*144)
        observations = np.tile(area, (2, 2, 1, 1, 1))
        observations[:, 0, 3] *= 1.8
        observations[:, 1, 3] *= .2
        x = np.ones((1, 73, 144))
        with contextlib.ExitStack() as stack:
            stack.enter_context(contextlib.redirect_stdout(io.StringIO()))
            stack.enter_context(patch.object(sys, "argv", ["test", "--cache", ".", "--wwlln", ".", "--check"]))
            stack.enter_context(patch.object(closure, "geography", return_value=(x[0], land)))
            stack.enter_context(patch.object(closure, "thunder", return_value=(area, observations)))
            for name in ("fetch", "upper", "fields", "season_steps"):
                result = {"fields": (x,)*4, "season_steps": (0, 1)}.get(name)
                stack.enter_context(patch.object(closure.spread, name, return_value=result))
            missed = x.copy()
            missed[:, 3] = 0
            with patch.object(closure, "terms", return_value={"positive": missed, "ramp": missed, "drive": x}):
                self.assertEqual(closure.main(), 0)
            with patch.object(closure, "terms", return_value={"positive": x, "ramp": x, "drive": missed}):
                self.assertEqual(closure.main(), 1)
            with patch.object(closure.spread, "fields", return_value=(x[:, :-1],)*4):
                with self.assertRaises(ValueError):
                    closure.main()


if __name__ == "__main__":
    unittest.main()
