"""Rebuild P21D-2 climate inputs from NCEP R1 only.

Usage: python tools/p21d_transport.py ROOT
       python tools/p21d_transport.py ROOT --fit
ROOT/ncep contains the p21d_trigger_spread.py cache. Missing NOAA
profiles are downloaded using its reader. Use a fresh output directory.
Run --fit only after all ten years exist. Node.js is required for the
entraining plume calculation. Use --years 2013 ... to build a subset.
NCEP/NCAR Reanalysis 1 data provided by NOAA PSL, Boulder, Colorado, USA.
"""
import argparse
import hashlib
from pathlib import Path
import subprocess

import numpy as np

import p21d_trigger_spread as spread
from p21d_earth_closure import geography
from p21d_spatial_response import YEARS

SEASONS = (('MAM', (3, 4, 5)), ('SON', (9, 10, 11)))
SITES = 73 * 144
BINS = 100 * 20 * 32


def source_digest(cache):
    """Hash decoded arrays in fixed order, excluding ZIP metadata."""
    digest = hashlib.sha256()
    files = [cache / 'surface.npz']
    for year in YEARS:
        for season, _ in SEASONS:
            for name in ('ncep', 'upper200', 'profile_hgt', 'profile_rhum'):
                suffix = 'npy' if name.startswith('profile_') else 'npz'
                files.append(cache / f'{name}_{year}_{season}.{suffix}')

    def update(key, a):
        digest.update(f'{key} {a.dtype.str} {a.shape}\n'.encode('ascii'))
        digest.update(memoryview(np.ascontiguousarray(a)).cast('B'))

    for file in files:
        digest.update(file.name.encode('ascii'))
        if file.suffix == '.npy':
            update('data', np.load(file, mmap_mode='r'))
        else:
            with np.load(file) as data:
                for key in sorted(data.files):
                    update(key, data[key])
    return digest.hexdigest()


def profile(cache, var, year, season, months, levels):
    file = cache / f'profile_{var}_{year}_{season}.npy'
    if not file.exists():
        values = spread.read_steps(f'pressure/{var}.{year}.nc', var, year, months, (0, levels))
        with file.open('xb') as f:
            np.save(f, values)
    values = np.load(file)
    first, last = spread.season_steps(year, months)
    if values.shape != (last-first, levels, 73, 144) or not np.isfinite(values).all():
        raise ValueError(f'Incomplete pressure profile: {file}')
    return values


def export(root, year):
    cache = root / 'ncep'
    cache.mkdir(parents=True, exist_ok=True)
    z, land = geography(cache)
    with (root / f'columns_{year}.bin').open('xb') as out:
        for season, months in SEASONS:
            args = cache, year, season, months
            d, upper = spread.fetch(*args), spread.upper(*args)
            h, r, t, _ = spread.fields(d, z, upper)
            lo = profile(cache, 'hgt', year, season, months, 3)
            humidity = profile(cache, 'rhum', year, season, months, 8)
            if h.shape[0] != len(lo):
                raise ValueError('Missing surface time steps')
            with (root / f'lapse125_{year}_{season}.npz').open('xb') as f:
                np.savez(f, h=h, r=r, t=t)
            # Only positive excess events have support. Keep the original
            # time and cell ordering, including positive events of zero flux.
            for start in range(0, len(h), 16):
                ts, lat, lon = np.nonzero(h[start:start+16] > 0)
                ts += start
                values = [lat*144+lon, z[lat, lon], land[lat, lon]]
                values.extend(d[name][ts, lat, lon] for name in ('t0', 'ps', 'rh0'))
                for field in (lo, d['z'], upper['hgt'], d['t'], upper['air'], humidity):
                    values.extend(field[ts, :, lat, lon].T)
                row = np.column_stack(values).astype('<f8', copy=False)
                if row.shape != (len(ts), 34) or not np.isfinite(row).all():
                    raise ValueError('Invalid input row')
                row.tofile(out)
            print(year, season, 'positive', np.count_nonzero(h > 0), flush=True)


def code(h, r, t):
    ix = (h / 2500).astype(int) * 20 + np.minimum(19, (np.clip(r, 0, 1)*20).astype(int))
    return ix * 32 + np.clip(((t - 160) / 5).astype(int), 0, 31)


def weather(root, year, season):
    with np.load(root / f'lapse125_{year}_{season}.npz') as raw:
        return [raw[k] for k in ('h', 'r', 't')]

def midpoint(root):
    """Distribution of midpoint humidity by surface, low and middle
    humidity, surface humidity and lapse. Each training key has a vote
    in its own distribution. Keys without any samples have no effect.
    """
    weight = np.repeat(spread.row_weights(np.linspace(90, -90, 73)).sum(axis=0), 144) / 144
    hist = []
    for year in YEARS:
        rows = np.memmap(root / f'profiles_{year}.bin', '<f8', 'r').reshape(-1, 36)
        def bucket(col, n):
            return np.minimum(n-1, (rows[:, col]*n).astype(int))
        key = ((10*bucket(6, 10)+bucket(7, 10))*60 + 12*bucket(5, 5)
               + np.clip(np.floor((rows[:, 1]-rows[:, 34])/5).astype(int), 0, 11))
        key = (key*2 + rows[:, 4].astype(int))*101 + np.rint(rows[:, 9]*100).astype(int)
        votes = weight[rows[:, 0].astype(int)]*(rows[:, 3] < 5000)
        hist.append(np.bincount(key, votes, minlength=12000*101).reshape(12000, 101))
    prob = np.zeros((12000, 101, len(YEARS)))
    for j in range(len(YEARS)):
        train = sum(a for i, a in enumerate(hist) if i != j)
        total = train.sum(axis=1, keepdims=True)
        np.divide(train, total, out=prob[:, :, j], where=total > 0)
    with (root / 'midpoint.bin').open('xb') as f:
        prob.astype('<f8', copy=False).tofile(f)


def conditional_flux(root):
    weight = np.repeat(spread.row_weights(np.linspace(90, -90, 73)).sum(axis=0), 144) / 144
    amount = np.zeros((len(YEARS), BINS))
    freq = np.zeros_like(amount)
    for j, year in enumerate(YEARS):
        a = np.memmap(root / f'flux_{year}.bin', '<f8', 'r').reshape(-1, len(YEARS))
        rows = np.memmap(root / f'profiles_{year}.bin', '<f8', 'r').reshape(-1, 36)
        if len(a) != len(rows) or not np.isfinite(a).all() or a.min() < 0 or a[:, j].any():
            raise ValueError(f'Invalid transport in {year}')
        start = 0
        for season, _ in SEASONS:
            h, r, t = weather(root, year, season)
            pos = np.flatnonzero(h > 0)
            end = start+len(pos)
            site = pos % SITES
            np.testing.assert_array_equal(rows[start:end, 0], site)
            ix = code(h.ravel()[pos], r.ravel()[pos], t.ravel()[pos])
            votes = np.bincount(ix, weight[site], minlength=BINS)
            for k in range(len(YEARS)):
                if k != j:
                    freq[k] += votes
                    amount[k] += np.bincount(ix, weight[site]*a[start:end, k], minlength=BINS)
            start = end
        if start != len(a):
            raise ValueError(f'Unexpected trailing profiles in {year}')
    return np.divide(amount, freq, out=np.zeros_like(amount), where=freq > 0)


def fit(root):
    # For a permanent equinox use the local seasonal mean plus residual
    # weather about the quadratic seasonal cycle. Training and evaluation
    # support use actual positive cases. Keep the two separate.
    table = conditional_flux(root)
    result = np.zeros((10, 2, 4, SITES))
    for u, (season, _) in enumerate(SEASONS):
        raw = [weather(root, year, season) for year in YEARS]
        for j in range(len(YEARS)):
            train = [row for i, row in enumerate(raw) if j != i]
            (dh, h), (dr, r) = (spread.detrend(np.stack(v)) for v in list(zip(*train))[:2])
            t = np.mean([v[2].mean(axis=0) for v in train], axis=0).ravel()
            result[j, u, 0] = (raw[j][0] > 0).sum(axis=0).ravel()
            for a, b in zip(dh, dr):
                x = (a+h).ravel()
                pos = np.flatnonzero(x > 0)
                site = pos % SITES
                key = code(x[pos], (b+r).ravel()[pos], t[site])
                result[j, u, 1] += np.bincount(site, minlength=SITES)
                # Index 2 reserved for the direct-profile diagnostic.
                result[j, u, 3] += np.bincount(site, table[j, key], minlength=SITES)
            del dh, dr
        del raw, train
        print(season, 'fitted', flush=True)
    with (root / 'holdout149.npy').open('xb') as f:
        np.save(f, result)


def run_node(root, phase, years):
    subprocess.run(['node', str(Path(__file__).with_suffix('.mjs')), str(root),
                    phase, *map(str, years)], check=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('root', type=Path)
    parser.add_argument('--years', type=int, nargs='+', choices=YEARS)
    parser.add_argument('--fit', action='store_true')
    parser.add_argument('--digest', action='store_true', help='print the NOAA input hash only')
    args = parser.parse_args()
    if args.digest:
        print(source_digest(args.root / 'ncep'))
        raise SystemExit(0)
    for year in args.years or ([] if args.fit else YEARS):
        export(args.root, year)
        run_node(args.root, 'profiles', [year])
    if args.fit:
        midpoint(args.root)
        run_node(args.root, 'flux', YEARS)
        fit(args.root)
