"""Derive the P21D spatial response to changes in the local climate.

NCEP/NCAR Reanalysis 1 data provided by NOAA PSL, Boulder, Colorado, USA.
The table contains mean full-lifetime activations, never lightning data.
The inputs are the nested leave-one-year-out transport and positive counts
and the 2013-22 MAM+SON near-surface energy and column humidity fields.
"""
import argparse
from pathlib import Path

import numpy as np

from p21d_trigger_spread import row_weights

YEARS = range(2013, 2023)
STEPS = 732
WIDTH = np.array([2500., .05])
# Engineering assumption: use 10 mm/h as the full-strength conversion
# for potential condensate transport, with linear sinusoidal ageing.
# The normalized integral of sin(pi * stage) over a life is 2/pi.
FULL_STRENGTH = 3600 / 10 * np.pi / 2


def translated_response(climate, support, demand, area):
    """Integer translations of the conditional climate law for one surface.

    support and demand are time fractions, area is [site, band]. A site
    retains its positive-event frequency relative to its original bin.
    Unsupported translated bins contribute zero, including beyond the grid.
    """
    if climate.shape != (len(support), 2) or area.shape != (len(support), 9):
        raise ValueError("Invalid climate or area shape")
    if not all(np.isfinite(v).all() for v in (climate, support, demand, area)):
        raise ValueError("Nonfinite climate inputs")
    if np.any((support < 0) | (support > 1) | (demand < 0)) or np.any(area < 0):
        raise ValueError("Invalid probability, demand or weight")
    key = np.floor(climate / WIDTH).astype(int)
    bins, index = np.unique(key, axis=0, return_inverse=True)
    index = index.ravel()
    weight = area.sum(axis=1)
    mass = np.bincount(index, weight)
    positive = np.bincount(index, weight * support)
    allocated = np.bincount(index, weight * np.minimum(demand, support))
    if (mass <= 0).any() or (area.sum(axis=0) <= 0).any():
        raise ValueError("Empty climate bin or surface band")
    freq = positive / mass
    valid = positive > 0
    intensity = allocated[valid] / positive[valid]
    span = bins.max(axis=0) - bins.min(axis=0)
    result = np.zeros((9, 2 * span[0] + 1, 2 * span[1] + 1))
    normalized = area / area.sum(axis=0)
    for k in np.flatnonzero(valid):
        use = index == k
        relative = support[use] / freq[k]
        activation = np.minimum(1, relative[:, None] * freq[valid]) * intensity
        offsets = bins[valid] - bins[k] + span
        result[:, offsets[:, 0], offsets[:, 1]] += normalized[use].T @ activation
    local = np.divide(allocated, positive, out=np.zeros_like(positive), where=valid)
    np.testing.assert_allclose(result[:, span[0], span[1]],
                               normalized.T @ (support * local[index]), atol=1e-12)
    return result


def read_climate(root):
    with np.load(root / 'ncep' / 'surface.npz') as data:
        land = data['land'].ravel()
    if land.size != 73 * 144 or not np.isin(land, [0, 1]).all():
        raise ValueError("Expected the NCEP R1 surface mask")
    area = np.repeat(row_weights(np.linspace(90, -90, 73)).T, 144, axis=0) / 144
    climate = np.zeros((len(YEARS), land.size, 2))
    raw = np.load(root / 'holdout149.npy')
    if raw.shape != (10, 2, 4, land.size) or not np.isfinite(raw).all() or raw.min() < 0:
        raise ValueError("Invalid nested transport cache")
    for j, year in enumerate(YEARS):
        for i, season in enumerate(('MAM', 'SON')):
            with np.load(root / f'lapse125_{year}_{season}.npz') as data:
                for k, name in enumerate(('h', 'r')):
                    values = data[name]
                    if values.shape != ((368, 364)[i], 73, 144):
                        raise ValueError("Incomplete NCEP season")
                    if k == 0:
                        np.testing.assert_array_equal((values > 0).sum(axis=0).ravel(), raw[j, i, 0])
                    climate[j, :, k] += values.sum(axis=0).ravel() / STEPS
    annual = raw.sum(axis=1)
    n = (len(YEARS) - 1) * STEPS
    available = annual[:, 0].sum(axis=0) - annual[:, 0]
    return land, area, climate, available / n, FULL_STRENGTH * annual[:, 3] / n


def held_out_rates(root):
    """Conditional activation on resolved Earth columns, excluding both
    seasons of the test year. Earth has zero climate displacement.
    """
    land, area, climate, support, demand = read_climate(root)
    pos = np.abs(np.linspace(90, -90, 73)) / 10 - .5
    base = np.floor(pos).astype(int)
    t = pos - base
    basis = np.zeros((73, 9))
    for k, v in enumerate((-t**3+2*t*t-t, 3*t**3-5*t*t+2, -3*t**3+4*t*t+t, t**3-t*t)):
        i = base + k - 1
        i = np.where(i < 0, -1-i, np.where(i > 8, 17-i, i))
        basis[np.arange(73), i] += v/2
    np.testing.assert_allclose(basis.sum(axis=1), 1)
    rates = np.zeros((len(YEARS), land.size))
    for surface in (0, 1):
        ids = land == surface
        a = area[ids]
        x = climate[:, ids]
        for j in range(len(YEARS)):
            train = (x.sum(axis=0) - x[j]) / (len(YEARS) - 1)
            table = translated_response(train, support[j, ids], demand[j, ids], a)
            allocation = table[:, table.shape[1]//2, table.shape[2]//2]
            capacity = (a.T @ support[j, ids]) / a.sum(axis=0)
            conditional = np.divide(allocation, capacity, out=np.zeros(9), where=capacity > 0)
            field = np.clip(basis @ np.minimum(1, conditional), 0, 1)
            rates[j, ids] = np.repeat(field, 144)[ids]
    return rates.reshape(len(YEARS), 73, 144)


def derive(root):
    land, area, climate, support, demand = read_climate(root)
    tables, means = [], []
    for surface in (0, 1):
        ids = land == surface
        a = area[ids]
        x = climate[:, ids]
        means.append((a / a.sum(axis=0)).T @ x.mean(axis=0))
        for j in range(len(YEARS)):
            train = (x.sum(axis=0) - x[j]) / (len(YEARS) - 1)
            tables.append(translated_response(train, support[j, ids], demand[j, ids], a))
    height, width = np.max([v.shape[1:] for v in tables], axis=0)
    table = np.zeros((2, 9, height, width))
    for j, v in enumerate(tables):
        i0, j0 = (height - v.shape[1]) // 2, (width - v.shape[2]) // 2
        table[j // len(YEARS), :, i0:i0+v.shape[1], j0:j0+v.shape[2]] += v / len(YEARS)
    return np.array(means), table


def write_csharp(path, means, table):
    """Emit only supported translations, in deterministic row-major order."""
    _, _, nh, nr = table.shape
    indices = np.flatnonzero(table)
    if table.size > 65536 or table.min() < 0 or table.max() > 1:
        raise ValueError("Invalid response table")
    with path.open('x', encoding='utf-8', newline='\n') as f:
        def line(s=''):
            print(s, file=f)

        def array(kind, name, values, n):
            line(f'        internal static readonly {kind}[] {name} =')
            line('        {')
            for i in range(0, len(values), n):
                line('            ' + ', '.join(values[i:i+n]) + ',')
            line('        };')

        line('// Generated by tools/p21d_spatial_response.py --csharp. Do not edit by hand.')
        line('// NCEP/NCAR Reanalysis 1 data provided by NOAA PSL, Boulder, Colorado, USA.')
        line('// Order: ocean then land, absolute latitude band, energy shift, humidity shift.')
        line('namespace ReDefinition.Atmospheres.Moisture')
        line('{')
        line('    internal static class DeepResponseData')
        line('    {')
        line(f'        internal const int EnergySteps = {nh}, HumiditySteps = {nr};')
        array('double', 'Climate', [format(v, '.15g') for v in means.ravel()], 4)
        array('ushort', 'Indices', list(map(str, indices)), 16)
        array('float', 'Response', [format(v, '.9g')+'f' for v in table.ravel()[indices]], 7)
        line('    }')
        line('}')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('cache', type=Path)
    parser.add_argument('out', type=Path)
    parser.add_argument('--csharp', action='store_true')
    args = parser.parse_args()
    means, table = derive(args.cache)
    print('shape', table.shape, 'nonzero', np.count_nonzero(table), 'maximum', table.max())
    if args.csharp:
        write_csharp(args.out, means, table)
    else:
        with args.out.open('xb') as output:
            np.savez_compressed(output, means=means, table=table)
