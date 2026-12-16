"""D-P21D-6. CPU diagnostic only. Keep WWLLN inputs and derivatives out of the product.

python tools/p21d_earth_closure.py --cache DIR --wwlln DIR [--years 2013-2022]
Inputs: p21d_trigger_spread.py cache and WWLLN_th_{2023,2024}.nc from
https://wwlln.net/climate/th_yr/data/ (K. Virts, UAH, non-commercial research).
--match-years additionally checks the NCEP years against the corresponding WWLLN
monthly files (.nc or .nc.zip). It does not replace the 2023+2024 test target.
--spatial DIR evaluates P21D-2 with the nested training cache, observed
current excess and no extra spread. Omit it for the original P21D law.
--check requires the full 2013-2022 model sample and returns exit code 1 if any
of the seven fixed-reference drive ratios is outside [0.70, 1.30].
NCEP/NCAR Reanalysis 1 data provided by NOAA PSL, Boulder, Colorado, USA (https://psl.noaa.gov).
The authors wish to thank the World Wide Lightning Location Network (http://wwlln.net),
a collaboration among over 50 universities and institutions, for providing the lightning
data used in this paper.
"""
import argparse
from pathlib import Path
from zipfile import ZipFile

import numpy as np

import p21d_trigger_spread as spread


def geography(cache):
    path = cache / "surface.npz"
    cached = path.exists()
    if cached:
        with np.load(path) as data:
            z, land = data["z"], data["land"]
    else:
        import netCDF4
        with netCDF4.Dataset(spread.BASE + "surface/hgt.sfc.nc") as ds:
            z = np.ma.asarray(ds["hgt"][0], dtype=float).filled(np.nan)
            lat, lon = ds["lat"][:], ds["lon"][:]
        with netCDF4.Dataset(spread.BASE + "surface/land.nc") as ds:
            np.testing.assert_array_equal(ds["lat"][:], lat)
            np.testing.assert_array_equal(ds["lon"][:], lon)
            raw = np.ma.asarray(ds["land"][0], dtype=float).filled(np.nan)
            if not np.isfinite(raw).all() or (raw < 0).any() or (raw > 1).any():
                raise ValueError("Invalid NCEP land fractions")
            land = raw > 0.5
        np.testing.assert_array_equal(lat, np.arange(90, -91, -2.5))
        np.testing.assert_array_equal(lon, np.arange(0, 360, 2.5))
    if z.shape != (73, 144) or not np.isfinite(z).all():
        raise ValueError(f"Invalid NCEP terrain in {path}")
    # class_sum uses ~land. Integer inversion silently changes the selected rows.
    if land.shape != z.shape or land.dtype != np.bool_:
        raise ValueError(f"Invalid NCEP land mask in {path}")
    if not cached:
        np.savez(path, z=z, land=land)
    return z, land


def monthly(directory, year):
    import netCDF4
    path = directory / f"WWLLN_th_{year}.nc"
    if path.exists():
        return netCDF4.Dataset(path)
    with ZipFile(str(path) + ".zip") as archive:
        return netCDF4.Dataset(path.name, memory=archive.read(path.name))


def thunder(directory, land, years):
    # Each WWLLN pixel takes the nearest NCEP grid point. Use the same assignment
    # to integrate NCEP across partial rows at every 10 degree boundary and pole.
    area = np.zeros((9, *land.shape))
    hours = np.zeros((len(years), 2, *area.shape))
    for i, year in enumerate(years):
        with monthly(directory, year) as ds:
            np.testing.assert_array_equal(ds["mon"][:], np.arange(1, 13))
            lat = np.asarray(ds["lat"][:], dtype=float)
            lon = np.asarray(ds["lon"][:], dtype=float)
            np.testing.assert_allclose(lat, 89.975 - np.arange(3600) * .05, atol=2e-5)
            np.testing.assert_allclose(lon, -179.975 + np.arange(7200) * .05, atol=2e-5)
            if ds["thunder_hours"].shape != (len(lon), len(lat), 12):
                raise ValueError(f"Expected longitude, latitude, month axes in {year}")
            row = np.rint((90 - lat) / 2.5).astype(int)
            col = np.rint(lon / 2.5).astype(int) % land.shape[1]
            weight = np.cos(np.radians(lat))
            for start in range(0, len(lon), 200):
                sl = slice(start, start + 200)
                raw = ds["thunder_hours"][sl, :, :]
                if np.ma.is_masked(raw) or not np.isfinite(raw).all() or raw.min() < 0:
                    raise ValueError(f"Incomplete thunder hours in {year} at longitude index {start}")
                idx = row[None, :] * land.shape[1] + col[sl, None]
                code = (np.abs(lat) // 10).astype(int) * land.size + idx
                def integrate(values):
                    return np.bincount(code.ravel(), weights=(weight * values).ravel(),
                                       minlength=area.size).reshape(area.shape)
                if i == 0:
                    area += integrate(np.ones(idx.shape))
                for s, m in enumerate((2, 8)):
                    h = integrate(np.asarray(raw[:, :, m:m+3]).sum(axis=2))
                    hours[i, s] += h
    area /= area.sum()
    np.testing.assert_allclose(area.sum(axis=2), spread.row_weights(np.arange(90, -91, -2.5)), atol=1e-10)
    np.testing.assert_allclose(area.sum(axis=(1, 2)), np.diff(np.sin(np.radians(np.arange(0, 91, 10)))))
    return area, hours / (7200 * weight.sum())


def class_sum(x, land):
    return np.stack([x[:, mask].sum(axis=1) for mask in (~land, land)], axis=1)


def report_matched(model, obs, land):
    """Compare equal years, seasons and grid cells. Always use global totals for contributions."""
    def report(name, m, o):
        print(name, "ratios", (m / m.sum()).sum(axis=(1, 2))[:7] / (o / o.sum()).sum(axis=(1, 2))[:7])

    for i, name in enumerate(("MAM", "SON")):
        report(name, model[:, i].sum(axis=0), obs[:, i].sum(axis=0))
    m, o = model.sum(axis=(0, 1)), obs.sum(axis=(0, 1))
    report("matched", m, o)
    # An interior grid point has all eight neighbours in its class (wrap longitude only).
    padded = np.pad(land, ((1, 1), (0, 0)), mode="edge")
    interior = np.ones_like(land)
    for row in range(3):
        for col in (-1, 0, 1):
            interior &= land == np.roll(padded[row:row+len(land)], col, axis=1)
    for name, mask in (("land", land), ("ocean", ~land)):
        a = (m / m.sum())[:, mask].sum(axis=1)
        b = (o / o.sum())[:, mask].sum(axis=1)
        print(name, "global shares", a.sum(), b.sum(), "ratio within class", a[:7] / a.sum() / (b[:7] / b.sum()))
        for loc, use in (("interior", interior), ("coastal", ~interior)):
            deficit = (o / o.sum() - m / m.sum())[:, mask & use].sum(axis=1)
            print(name, loc, "deficit as fraction of global total", deficit[:7])
    annual = obs.sum(axis=(1, 3, 4))
    annual /= annual.sum(axis=1, keepdims=True)
    print("annual equinox share min/max", annual.min(axis=0)[:7], annual.max(axis=0)[:7])
    print("annual equinox share relative sd", annual.std(axis=0)[:7] / annual.mean(axis=0)[:7])
    # Paired leave-one-year-out checks never separate the model and observed years.
    for i in range(len(model)):
        report(f"omit index {i}", m - model[i].sum(axis=0), o - obs[i].sum(axis=0))


def terms(dh, r, tm, qm):
    # RegimeDiagnosis.Convective + DeepDrive with zero additional spread:
    # the NCEP samples already contain the variability being integrated.
    cp_m = spread.CP + spread.LV**2 * qm * spread.EPS / (287.0 * tm**2)
    cape = spread.G * spread.ZM * np.maximum(dh, 0) / (cp_m * tm)
    x = np.minimum(1, cape / 800)
    ramp = x*x*(3 - 2*x)
    moisture = np.minimum(1, np.exp(15.6*(r - .603)) / 8)
    return {"positive": dh > 0, "ramp": ramp, "drive": ramp * moisture}


def band_ratios(model, observed):
    """Keep both polar bands in the global totals. Only 0-70 degrees is tested."""
    shares = []
    for data in (model, observed):
        x = np.asarray(data, dtype=float)
        if x.shape != (9, 2) or not np.isfinite(x).all() or (x < 0).any():
            raise ValueError("Expected nine finite nonnegative ocean/land pairs")
        total = x.sum()
        if not np.isfinite(total) or total <= 0:
            raise ValueError("Missing global total")
        shares.append(x[:7].sum(axis=1) / total)
    if (shares[1] <= 0).any():
        raise ValueError("Missing thunder hours in a tested band")
    return shares[0] / shares[1]


def within_bar(ratio):
    return (ratio >= .70) & (ratio <= 1.30)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cache", type=Path, required=True)
    ap.add_argument("--wwlln", type=Path, required=True)
    ap.add_argument("--years", default="2013-2022")
    ap.add_argument("--target-only", action="store_true")
    ap.add_argument("--spatial", type=Path)
    ap.add_argument("--match-years", action="store_true")
    ap.add_argument("--check", action="store_true", help="require the full fixed-reference Earth comparison")
    a = ap.parse_args()
    if a.spatial and (a.target_only or a.years != "2013-2022"):
        ap.error("--spatial requires all ten evaluation years")
    if a.check and (a.target_only or a.years != "2013-2022"):
        ap.error("--check requires the model and the complete 2013-2022 period")
    zs, land = geography(a.cache)
    area, pixels = thunder(a.wwlln, land, (2023, 2024))
    hours = np.stack([class_sum(x, land) for x in pixels.mean(axis=0)])
    by_class = class_sum(area, land)
    np.set_printoptions(precision=9, linewidth=150)
    print("Earth land fraction", by_class[:, 1] / by_class.sum(axis=1))
    for name, h in zip(("MAM", "SON", "MAM+SON"), (*hours, hours.sum(axis=0))):
        target = h.sum(axis=1) / h.sum()
        print(name, "share", target)
        print(name, "ocean, land hours per unit area", (h / by_class).T)
    if a.target_only:
        return
    y0, y1 = map(int, a.years.split("-"))
    years = range(y0, y1 + 1)
    if not years or (a.match_years and len(years) < 2):
        ap.error("Select an ordered range and at least two years for paired diagnostics")
    model = np.zeros((len(years), 2, *area.shape))
    if a.spatial:
        from p21d_spatial_response import held_out_rates
        rates = held_out_rates(a.spatial)
        with np.load(a.spatial / 'ncep' / 'surface.npz') as surface:
            np.testing.assert_array_equal(surface['land'], land)
        print("P21D-2 held-out activation, observed current excess")
    sums = {}
    for i, year in enumerate(years):
        for j, (season, months) in enumerate((("MAM", (3, 4, 5)), ("SON", (9, 10, 11)))):
            args = (a.cache, year, season, months)
            data = spread.fields(spread.fetch(*args), zs, spread.upper(*args))
            if a.check:
                first, last = spread.season_steps(year, months)
                expected = (last-first, 73, 144)
                if any(x.shape != expected or not np.isfinite(x).all() for x in data):
                    raise ValueError(f"Incomplete input for {year} {season}, expected {expected}")
            fields = terms(*data)
            if a.spatial:
                with np.load(a.spatial / f'lapse125_{year}_{season}.npz') as raw:
                    for name, field in zip(('h', 'r', 't'), data):
                        np.testing.assert_allclose(field, raw[name], rtol=0, atol=1e-8)
                fields['original'] = fields['drive']
                fields['drive'] = (data[0] > 0) * (np.floor(rates[i] * 1024) / 1024)
            for key, x in fields.items():
                sums.setdefault(key, np.zeros_like(by_class))
                total = area * x.sum(axis=0)
                sums[key] += class_sum(total, land)
                if key == "drive":
                    model[i, j] = total
    observed = hours.sum(axis=0)
    for key, value in sums.items():
        share = value.sum(axis=1) / value.sum()
        ratio = band_ratios(value, observed)
        print(key, "share", share, "ratio", ratio, "bands within 30%", within_bar(ratio).sum())
        totals = value[:7].sum(axis=1)
        print(key, "land share within band", np.divide(value[:7, 1], totals,
              out=np.full(7, np.nan), where=totals > 0))
    print("WWLLN land share within band", observed[:7, 1] / observed[:7].sum(axis=1))
    if a.match_years:
        _, obs = thunder(a.wwlln, land, years)
        report_matched(model, obs, land)
    if a.check:
        ratio = band_ratios(sums["drive"], observed)
        failed = np.flatnonzero(~within_bar(ratio))
        for i in failed:
            print(f"FAIL Earth drive {10*i}-{10*i+10} degrees: {ratio[i]:.9f}")
        print(f"Earth closure: {7-len(failed)}/7")
        return int(len(failed) != 0)


if __name__ == "__main__":
    raise SystemExit(main())
