"""The FLIP criterion of S0's game-player parity test T3 (P9-v4 3.6 "FLIP mean > 0.01" fails; S0-PLAN P09).

Called by the weather player's p09-replay scene (S0 P09) for each image pair it compares, so that one verdict code
(S0T3.Compare in src/Atmospheres/Testing/S0/S0T3.cs) holds all four criteria. Images are float32 .npy files of shape
(height, width, channels) as the capture and the replay write them (rows bottom first; both the same, FLIP does not
care). Only the first three channels are used.

RANGE (stated, Claude): LDR-FLIP on the values clamped to [0, 1], read as sRGB display values. Reason: KSP renders in
Gamma colour space, the camera's target holds display-encoded values (the composited frame) and the cloud buffer holds
premultiplied colour in the same display law; neither is linear HDR radiance. Values above 1 (the half-float target
may hold them) are clamped and counted (reported as clamped_share per image) so the clamp is visible.

Usage: python tools/s0_t3_flip.py --pair NAME REFERENCE.npy TEST.npy [--pair ...] [--inject NAME REFERENCE.npy REL] --out RESULT.txt
  --inject compares REFERENCE against REFERENCE x (1 + REL) (the done criterion's injected change).
Writes one line per pair: "NAME mean clamped_share_reference clamped_share_test", and exits 0; 2 where an input is
unreadable or the shapes differ, 3 where flip_evaluator is missing.

FLIP: NVIDIA's reference implementation, Python package flip-evaluator (BSD-3-Clause; docs/credits-and-licences.md).
"""
import argparse
import sys

import numpy as np


def load_rgb(path):
    a = np.load(path).astype(np.float32)
    if a.ndim != 3 or a.shape[2] < 3:
        raise ValueError('%s: shape %s, not (h, w, >= 3)' % (path, a.shape))
    return a[:, :, :3]


def ldr(a):
    """Clamp to [0, 1] (NaN to 1: a non-finite value must show as an error) and the share of clamped values."""
    bad = ~np.isfinite(a)
    over = (a > 1.0) | (a < 0.0) | bad
    out = np.clip(np.where(bad, 1.0, a), 0.0, 1.0).astype(np.float32)
    return np.ascontiguousarray(out), float(over.mean())


def flip_mean(reference, test):
    import flip_evaluator as flip
    ref, cr = ldr(reference)
    tst, ct = ldr(test)
    _, mean, _ = flip.evaluate(ref, tst, 'LDR', inputsRGB=True, applyMagma=False, computeMeanError=True)
    return float(mean), cr, ct


def main(argv=None):
    p = argparse.ArgumentParser(description='FLIP means for S0 T3 (LDR, clamped to [0, 1])')
    p.add_argument('--pair', nargs=3, action='append', default=[], metavar=('NAME', 'REFERENCE', 'TEST'))
    p.add_argument('--inject', nargs=3, action='append', default=[], metavar=('NAME', 'REFERENCE', 'REL'))
    p.add_argument('--out', required=True)
    a = p.parse_args(argv)
    try:
        import flip_evaluator  # noqa: F401
    except ImportError:
        print('s0_t3_flip: flip_evaluator is not installed (pip install flip-evaluator)', file=sys.stderr)
        return 3
    lines = []
    try:
        for name, ref, tst in a.pair:
            r, t = load_rgb(ref), load_rgb(tst)
            if r.shape != t.shape:
                raise ValueError('%s: shapes %s and %s differ' % (name, r.shape, t.shape))
            m, cr, ct = flip_mean(r, t)
            lines.append('%s %.9g %.6g %.6g' % (name, m, cr, ct))
        for name, ref, rel in a.inject:
            r = load_rgb(ref)
            m, cr, ct = flip_mean(r, (r * np.float32(1.0 + float(rel))).astype(np.float32))
            lines.append('%s %.9g %.6g %.6g' % (name, m, cr, ct))
    except (OSError, ValueError) as e:
        print('s0_t3_flip: %s' % e, file=sys.stderr)
        return 2
    with open(a.out, 'w') as f:
        f.write('\n'.join(lines) + '\n')
    for line in lines:
        print('s0_t3_flip: ' + line)
    return 0


if __name__ == '__main__':
    sys.exit(main())
