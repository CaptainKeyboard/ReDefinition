"""Before/after pictures of the same views: the luminance difference per view (S0 P20 R3, FIELD-I1-R3-REPORT).

For every PNG name present in both folders (optionally only names starting with --prefix): the Rec. 709 luminance of the
sRGB-coded pixels (0..1, imaging.luminance on the stored values) of each picture, then over all pixels the MEAN absolute
difference, the 99.9th percentile and the MAX absolute difference, and the share of pixels differing by more than --step
(default 2/255, one 8-bit step's worth with rounding). With --diff a folder receives <name>-delta.png: |delta| x --gain
as grey (the place of a change, e.g. rings around a core).

Usage: python tools/picture_delta.py <before folder> <after folder> [--prefix field-i1-] [--step 0.00784] [--diff <folder>]
       [--gain 20]

Prints one line per view and a last line with the largest mean and max. Exit 0 (a measurement, no bar), 2 when no common
picture exists.
"""
import argparse
import os
import sys

import numpy as np
from PIL import Image

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import imaging  # noqa: E402


def lum(path):
    a = np.asarray(Image.open(path).convert("RGB")).astype(np.float64) / 255.0
    return imaging.luminance(a)


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    p.add_argument("before")
    p.add_argument("after")
    p.add_argument("--prefix", default="")
    p.add_argument("--step", type=float, default=2.0 / 255.0)
    p.add_argument("--diff", default=None)
    p.add_argument("--gain", type=float, default=20.0)
    a = p.parse_args(argv)
    names = sorted(n for n in os.listdir(a.before)
                   if n.lower().endswith(".png") and n.startswith(a.prefix) and os.path.isfile(os.path.join(a.after, n)))
    if not names:
        print("no common pictures in %s and %s" % (a.before, a.after))
        return 2
    if a.diff:
        os.makedirs(a.diff, exist_ok=True)
    worst_mean = worst_max = 0.0
    for n in names:
        lb, la = lum(os.path.join(a.before, n)), lum(os.path.join(a.after, n))
        if lb.shape != la.shape:
            print("%s: sizes differ %s vs %s" % (n, lb.shape, la.shape))
            continue
        d = np.abs(la - lb)
        mean, mx, p999 = float(d.mean()), float(d.max()), float(np.percentile(d, 99.9))
        share = float((d > a.step).mean())
        worst_mean, worst_max = max(worst_mean, mean), max(worst_max, mx)
        print("%-40s mean |dL| %.5f  p99.9 %.4f  max %.4f  pixels > %.4f: %.3f %%" % (n, mean, p999, mx, a.step, 100.0 * share))
        if a.diff:
            img = np.clip(d * a.gain * 255.0, 0, 255).astype(np.uint8)
            Image.fromarray(img).save(os.path.join(a.diff, n[:-4] + "-delta.png"))
    print("largest mean |dL| %.5f, largest max %.4f over %d views" % (worst_mean, worst_max, len(names)))
    return 0


if __name__ == "__main__":
    sys.exit(main())
