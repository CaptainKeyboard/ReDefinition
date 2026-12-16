#!/usr/bin/env python3
"""P21D: the deep trigger's unresolved spread from NCEP/NCAR Reanalysis 1 (D-P21D-1..3; .local/work/s0/P21D-DESIGN.md section 3.1 with
the fixes of P21D-DESIGN-CHECK F2 / F3). Deterministic; needs numpy and netCDF4 (OPeNDAP); the data are read from NOAA PSL's THREDDS.

  python tools/p21d_trigger_spread.py --cache DIR [--years 2013-2022] [--out LOG]

WHAT IS COMPUTED, per 10-degree |lat| band and surface class (NCEP land mask, land > 0.5), MAM+SON 4xdaily:
  Delta h = cp T0 + g z0 + Lv q0 - (cp T5 + g (z0 + 5000) + Lv q_s(T5, p5))      (J/kg; water Magnus, Bolton 1980)
      T0 air.sig995, q0 from rhum.sig995 and pres.sfc, z0 hgt.sfc; T5 and ln p5 linear in height between the bracketing pressure levels
      (700 .. 200 hPa geopotential) at 5 000 m above local ground (RegimeReference.CapeDepthE).
  r = W / W*  (Bretherton, Peters and Back 2004, p. 1519): W pr_wtr.eatm; W* = sum over 1000 .. 300 hPa of q_s,ref(T_k, p_k) dp_k / g,
      layer edges at the mid points between the levels, the lowest edge the surface pressure, the top edge 300 hPa [CLAUDE: the layers];
      q_s,ref the mixed-phase reference of the model (Condensable.MixingRatioRef: IFS Cy49r1 eqs. 7.99 / 7.101, WMO-No. 8 4.B.3).
  All terrain is included. Additional upper levels are cached separately for reuse of the original P21D inputs.
THE SPREAD DEFINITION (P21D-DESIGN-CHECK F2, fixed before the download):
  - the seasonal march within MAM and within SON is removed: per grid point and season a quadratic in the day of the season fitted to all
    years' 4xdaily values (the point's smooth daily climatology); the diurnal samples stay in the anomaly (S0 stubs the diurnal cycle);
  - the hemispheric mean difference is removed: every statistic is formed per block (hemisphere x season) about that block's class mean,
    then the blocks are pooled (folded) with their area weights;
  - kept on purpose: (c) the stationary within-class contrast (each point's season mean about its row's class mean). The target contains
    Earth's geography. Kerbin has its own stationary contrasts, including terrain. The variance subtraction below accounts for resolved
    variability in aggregate, without matching terrain or separating stationary from transient contributions;
  - not present: (e) variance below the 2.5-degree grid (an under-estimate, named); (d) only 4 diurnal samples.
  Per block, class c and 2.5-degree latitude row (the meridional gradient inside a band is the model's own: its column is per latitude):
  deviation d = x - fit_p(t) + (mean_p - M_c,row); sd and correlation from the pooled d of the band's rows (area weights); the class
  OFFSET o_c = M_c,row - M_all,row (M_all,row the mean over all points of the row), area-averaged over the band. The model's own class difference and resolved variance are
  subtracted in the C# table (ClimateTable.TriggerOceanDerived and TriggerLandDerived, P21DProbeExplore.TheGeneratorsOwnTriggerSpread).
Output: the log (inputs, per band and class: n, offsets, sds, rho) and the table text with its SHA-256.
"""
import argparse
import datetime as dt
import hashlib
import os
import sys

import numpy as np

BASE = "https://psl.noaa.gov/thredds/dodsC/Datasets/ncep.reanalysis/"
CP, G, LV, EPS = 1004.0, 9.81, 2.5e6, 0.622
MAG_A, MAG_B, MAG_C, T0K = 6.112, 17.67, 243.5, 273.15
ICE_B, ICE_C, ICE_K, MIX_TOP = 22.46, 272.62, 250.16, 273.16
LEVELS = [1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0]
ZM = 5000.0
BANDS = 9


def es_water(t):
    tc = t - T0K
    return MAG_A * np.exp(MAG_B * tc / (tc + MAG_C))


def es_ref(t):
    tc = t - T0K
    ew = MAG_A * np.exp(MAG_B * tc / (tc + MAG_C))
    ei = MAG_A * np.exp(ICE_B * tc / (tc + ICE_C))
    a = np.clip((t - ICE_K) / (MIX_TOP - ICE_K), 0.0, 1.0) ** 2
    return a * ew + (1.0 - a) * ei


def mix(es, p):
    return EPS * es / np.maximum(p - (1.0 - EPS) * es, 1e-3)


def season_steps(year, months):
    t0 = dt.datetime(year, 1, 1)
    a = dt.datetime(year, months[0], 1)
    b = dt.datetime(year, months[-1] + 1, 1) if months[-1] < 12 else dt.datetime(year + 1, 1, 1)
    return int((a - t0).total_seconds() // 21600), int((b - t0).total_seconds() // 21600)


def read_steps(file, var, year, months, levels=None):
    """Check coordinate conventions before slicing by integer index."""
    import netCDF4
    i0, i1 = season_steps(year, months)
    units = {"air": "degK", "rhum": "%", "pres": "Pascals", "pr_wtr": "kg/m^2", "hgt": "m"}
    with netCDF4.Dataset(BASE + file) as ds:
        v = ds[var]
        dims = ("time", "level", "lat", "lon") if levels else ("time", "lat", "lon")
        if v.dimensions != dims or v.units != units[var]:
            raise ValueError(f"Unexpected {var} dimensions or units in {file}")
        np.testing.assert_array_equal(ds["lat"][:], np.arange(90, -91, -2.5))
        np.testing.assert_array_equal(ds["lon"][:], np.arange(0, 360, 2.5))
        time = ds["time"]
        start = netCDF4.date2num(dt.datetime(year, months[0], 1), time.units)
        if not time.units.startswith("hours since"):
            raise ValueError(f"Unexpected time units in {file}")
        np.testing.assert_array_equal(time[i0:i1], start + 6*np.arange(i1-i0))
        if levels:
            lev = slice(*levels)
            np.testing.assert_array_equal(ds["level"][lev], (LEVELS + [250., 200.])[lev])
            x = v[i0:i1, lev]
        else:
            x = v[i0:i1]
        if np.ma.is_masked(x) or not np.isfinite(x).all():
            raise ValueError(f"Missing {var} in {file}")
        return np.asarray(x, dtype=np.float32)


def fetch(cache, year, season, months):
    path = os.path.join(cache, "ncep_%d_%s.npz" % (year, season))
    if os.path.exists(path):
        with np.load(path) as data:
            return dict(data)

    def get(f, var, lev=None):
        return read_steps(f, var, year, months, lev)

    out = {
        "t0": get("surface/air.sig995.%d.nc" % year, "air"),
        "rh0": get("surface/rhum.sig995.%d.nc" % year, "rhum"),
        "ps": get("surface/pres.sfc.%d.nc" % year, "pres"),
        "pw": get("surface/pr_wtr.eatm.%d.nc" % year, "pr_wtr"),
        "t": get("pressure/air.%d.nc" % year, "air", (0, 8)),
        "z": get("pressure/hgt.%d.nc" % year, "hgt", (3, 7)),
    }
    np.savez(path, **out)
    return out


def upper(cache, year, season, months):
    """Additional pressure levels needed over high terrain (P21D-2)."""
    path = os.path.join(cache, "upper200_%d_%s.npz" % (year, season))
    if not os.path.exists(path):
        out = {}
        for var, start in (("hgt", 7), ("air", 8)):
            out[var] = read_steps("pressure/%s.%d.nc" % (var, year), var, year, months, (start, 10))
        np.savez(path + ".tmp.npz", **out)
        os.replace(path + ".tmp.npz", path)
    with np.load(path) as data:
        return dict(data)


def fields(d, zs, extra):
    """Delta h (J/kg) and r for every step and point."""
    # Cached arrays bypass read_steps. Reject a missing axis or truncated
    # field before broadcasting, clipping or level selection can hide it.
    if zs.ndim != 2 or not np.isfinite(zs).all():
        raise ValueError("Invalid NCEP terrain")
    if "t" not in d or d["t"].ndim != 4 or d["t"].shape[0] == 0:
        raise ValueError("Invalid NCEP temperature profile")
    steps = d["t"].shape[0]
    for data, counts in ((d, {"t0": 0, "rh0": 0, "pw": 0, "ps": 0, "t": 8, "z": 4}),
                         (extra, {"hgt": 3, "air": 2})):
        for key, levels in counts.items():
            shape = ((steps, levels) if levels else (steps,)) + zs.shape
            if key not in data or data[key].shape != shape or not np.isfinite(data[key]).all():
                raise ValueError(f"Invalid NCEP {key}, expected finite values of shape {shape}")
    t0, ps = d["t0"].astype(np.float64), d["ps"].astype(np.float64) / 100.0
    # Apply the same RH-to-specific-humidity convention as Convective (rhLow * Qs).
    rh0 = np.clip(d["rh0"].astype(np.float64), 0.0, 100.0) / 100.0
    q0 = rh0 * mix(es_water(t0), ps)
    hb = CP * t0 + G * zs[None] + LV * q0
    t = d["t"].astype(np.float64)
    z = np.concatenate((d["z"], extra["hgt"]), axis=1).astype(np.float64)
    tl = np.concatenate((t[:, 3:], extra["air"]), axis=1)
    lp = np.log(LEVELS[3:] + [250.0, 200.0])
    zm = zs[None] + ZM
    tm = np.full(t0.shape, np.nan)
    pm = np.full(t0.shape, np.nan)
    for k in range(len(lp) - 1):
        za, zb = z[:, k], z[:, k + 1]
        sel = (za <= zm) & (zb >= zm)
        f = (zm - za) / (zb - za)
        tk = tl[:, k] + f * (tl[:, k + 1] - tl[:, k])
        pk = np.exp(lp[k] + f * (lp[k + 1] - lp[k]))
        put = sel & np.isnan(tm)
        tm[put] = tk[put]
        pm[put] = pk[put]
    if not np.isfinite(tm).all():
        raise ValueError("Unbracketed ground-relative mid level")
    qm = mix(es_water(tm), pm)
    hm = CP * tm + G * zm + LV * qm
    dh = hb - hm
    edges = [None] + [0.5 * (LEVELS[k] + LEVELS[k + 1]) for k in range(7)] + [300.0]
    ws = np.zeros(t0.shape)
    for k in range(8):
        lo = ps if k == 0 else np.minimum(edges[k], ps)
        hi = np.minimum(edges[k + 1], ps)
        ws += mix(es_ref(t[:, k]), LEVELS[k]) * np.maximum(0.0, lo - hi) * 100.0 / G
    # r clipped to [0, 1] like the model's column RH (a weighted mean of clamped level RHs); over cold high ice sheets W* is tiny and the
    # ratio of two analysed fields exceeds 1 by noise [CLAUDE]
    r = np.clip(d["pw"].astype(np.float64) / np.maximum(ws, 1e-6), 0.0, 1.0)
    return dh, r, tm, qm


def detrend(x):
    """x - its per-point quadratic in the day of the season (all years pooled) and the per-point mean of the fit."""
    n_year, n_t = x.shape[0], x.shape[1]
    day = (np.arange(n_t) // 4).astype(np.float64)
    day = (day - day.mean()) / max(1.0, day.std())
    X = np.stack([np.ones(n_t), day, day * day], axis=1)
    P = np.linalg.solve(X.T @ X * n_year, X.T)       # 3 x n_t
    y = x.sum(axis=0)                                 # pooled over years (the same design per year)
    coef = np.tensordot(P, y, axes=([1], [0]))        # 3 x lat x lon
    fit = np.tensordot(X, coef, axes=([1], [0]))      # n_t x lat x lon
    mean = coef[0] + coef[2] * (day * day).mean()
    return x - fit[None], mean


def row_weights(lat):
    """Area in each folded 10-degree band of each 2.5-degree row, in sphere fractions."""
    edges = np.arange(0, 91, 10)[:, None]
    weights = np.zeros((BANDS, len(lat)))
    for centre in (lat, -lat):
        bounds = np.clip(edges, centre - 1.25, centre + 1.25)
        weights += .5 * np.diff(np.sin(np.radians(bounds)), axis=0)
    np.testing.assert_allclose(weights.sum(axis=1), np.diff(np.sin(np.radians(edges[:, 0]))))
    return weights


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--cache", required=True)
    ap.add_argument("--years", default="2013-2022")
    ap.add_argument("--out", default=None)
    a = ap.parse_args()
    y0, y1 = (int(s) for s in a.years.split("-"))
    years = list(range(y0, y1 + 1))
    os.makedirs(a.cache, exist_ok=True)
    import netCDF4
    st = netCDF4.Dataset(BASE + "surface/hgt.sfc.nc")
    zs = np.asarray(st["hgt"][0], dtype=np.float64)
    lat = np.asarray(st["lat"][:], dtype=np.float64)
    st.close()
    lm = netCDF4.Dataset(BASE + "surface/land.nc")
    land = np.asarray(lm["land"][0], dtype=np.float64) > 0.5
    lm.close()
    weights = row_weights(lat)
    ok = np.isfinite(zs)
    # per (band, class) pooled sums over the 4 blocks: area, M_c - M_all, and the deviation moments
    S = {k: np.zeros((BANDS, 2)) for k in ("w", "oh", "or", "hh", "rr", "hr", "n")}
    Z = {k: np.zeros(BANDS) for k in ("w", "h", "r")}
    for season, months in (("MAM", (3, 4, 5)), ("SON", (9, 10, 11))):
        dhs, rs = [], []
        for yr in years:
            d = fetch(a.cache, yr, season, months)
            dh, r, tm, qm = fields(d, zs, upper(a.cache, yr, season, months))
            dhs.append(dh)
            rs.append(r)
            print("read", yr, season, file=sys.stderr)
        n_t = min(x.shape[0] for x in dhs)
        dh_a, dh_m = detrend(np.stack([x[:n_t] for x in dhs]))
        r_a, r_m = detrend(np.stack([x[:n_t] for x in rs]))
        # the class means are taken PER LATITUDE ROW (2.5 deg): the meridional gradient inside a band is the model's own (its column is
        # per latitude), so only the longitude (stationary) contrast and the transient anomaly form the spread
        for b, j in zip(*np.nonzero(weights)):
            okj = ok[j] & np.isfinite(dh_m[j]) & np.isfinite(r_m[j])
            wl = weights[b, j]
            if not okj.any() or wl <= 0.0:
                continue
            mh_all = dh_m[j][okj].mean()
            mr_all = r_m[j][okj].mean()
            # The zonal means use the same partial rows as the class moments.
            Z["w"][b] += wl
            Z["h"][b] += wl * mh_all
            Z["r"][b] += wl * mr_all
            for c, cls in enumerate((~land[j], land[j])):
                m = okj & cls
                if not m.any():
                    continue
                mh = dh_m[j][m].mean()
                mr = r_m[j][m].mean()
                dev_h = dh_a[:, :, j][:, :, m] + (dh_m[j][m] - mh)[None, None]
                dev_r = r_a[:, :, j][:, :, m] + (r_m[j][m] - mr)[None, None]
                good = np.isfinite(dev_h) & np.isfinite(dev_r)
                dev_h = np.where(good, dev_h, 0.0)
                dev_r = np.where(good, dev_r, 0.0)
                wc = wl * m.sum()
                ng = max(1, good.sum())
                S["w"][b, c] += wc
                S["oh"][b, c] += wc * (mh - mh_all)
                S["or"][b, c] += wc * (mr - mr_all)
                S["hh"][b, c] += wc * (dev_h * dev_h).sum() / ng
                S["rr"][b, c] += wc * (dev_r * dev_r).sum() / ng
                S["hr"][b, c] += wc * (dev_h * dev_r).sum() / ng
                S["n"][b, c] += good.sum()
        del dhs, rs, dh_a, r_a
    w = np.maximum(S["w"], 1e-300)
    oh, orr = S["oh"] / w, S["or"] / w
    sh, sr = np.sqrt(S["hh"] / w), np.sqrt(S["rr"] / w)
    rho = (S["hr"] / w) / np.maximum(sh * sr, 1e-300)
    lines = []
    for c, name in enumerate(("Ocean", "Land")):
        for key, arr, fmt in (("Oh", oh, "%.1f"), ("Sh", sh, "%.1f"), ("Or", orr, "%.4f"), ("Sr", sr, "%.4f"), ("Rho", rho, "%.4f")):
            vals = [fmt % (arr[b, c] if S["w"][b, c] > 0 else 0.0) for b in range(BANDS)]
            lines.append("%s %s: %s" % (name, key, ", ".join(vals)))
    table = "\n".join(lines) + "\n"
    sha = hashlib.sha256(table.encode("ascii")).hexdigest()
    log = ["# p21d_trigger_spread.py: NCEP/NCAR R1 4xdaily MAM+SON %d-%d, %s" % (y0, y1, BASE),
           "# 5000 m above ground, all terrain. Columns |lat| bands 0-10 .. 80-90; Oh / Or class offset about each row mean (J/kg, r),",
           "# Sh / Sr the within-class sd about the point's smooth seasonal climatology plus its stationary offset (J/kg, r), Rho corr",
           "# area weight per band and class (ocean, land): " + "; ".join("%.3f/%.3f" % (S["w"][b, 0] / max(1e-9, S["w"][b].sum()), S["w"][b, 1] / max(1e-9, S["w"][b].sum())) for b in range(BANDS)),
           "# samples touching each band (ocean, land; boundary rows shared in proportion to area): " + "; ".join("%d/%d" % (S["n"][b, 0], S["n"][b, 1]) for b in range(BANDS)),
           table.rstrip("\n"),
           "# table sha256 " + sha,
           "# zonal (all-surface) mean Delta h per band (J/kg): " + ", ".join("%.1f" % (Z["h"][b] / max(1e-300, Z["w"][b])) for b in range(BANDS)),
           "# zonal (all-surface) mean r per band: " + ", ".join("%.4f" % (Z["r"][b] / max(1e-300, Z["w"][b])) for b in range(BANDS))]
    text = "\n".join(log) + "\n"
    print(text)
    if a.out:
        with open(a.out, "w", encoding="ascii", newline="\n") as f:
            f.write(text)


if __name__ == "__main__":
    main()
