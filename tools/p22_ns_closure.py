"""P22 round 2 (D-P22-R2-2): Earth's tropical column for the ONE closure of the Ns rain law's ascent constant K.

The Ns rain law (P2-v4 R21 kept): r_Ns = K x rho x dq_s(Ns base -> Ns top) x 3600 mm/h, K replacing Eff x w_mid. K is closed ONCE so that
Earth's tropical column gives Schumacher and Houze 2003 Table 1's stratiform conditional rain rate, 1.8 mm/h. This script writes the
column (the area-weighted mean temperature and geopotential height at eight pressure levels, 20S-20N, ocean grid points, NCEP/NCAR R1
MAM+SON 2013-2022, four samples a day); the C# test P22RainLawTests.TheNsAscentConstantIsClosedOnEarthsTropicalColumn builds the column
from that table and computes K with the generator's own functions (RegimeDiagnosis.Qs, the composition's R_d).

Inputs: the P21D NCEP cache (tools/p21d_trigger_spread.py writes ncep_<year>_<season>.npz, profile_hgt_<year>_<season>.npy, surface.npz).
Usage: python tools/p22_ns_closure.py CACHE OUT.txt
Data provided by the NOAA PSL, Boulder, Colorado, USA, from their website at https://psl.noaa.gov.
"""
import os
import sys
import numpy as np

LEVELS = [1000.0, 925.0, 850.0, 700.0, 600.0, 500.0, 400.0, 300.0]
YEARS = range(2013, 2023)


def main(cache, out):
    lat = np.linspace(90.0, -90.0, 73)
    surface = np.load(os.path.join(cache, "surface.npz"))
    ocean = ~surface["land"]
    band = (np.abs(lat) <= 20.0)[:, None] & np.ones((1, 144), bool)
    w = np.cos(np.deg2rad(lat))[:, None] * np.ones((1, 144)) * (band & ocean)
    w = w / w.sum()
    t_sum = np.zeros(8)
    z_sum = np.zeros(8)
    steps = 0
    for year in YEARS:
        for season in ("MAM", "SON"):
            d = np.load(os.path.join(cache, "ncep_%d_%s.npz" % (year, season)))
            low = np.load(os.path.join(cache, "profile_hgt_%d_%s.npy" % (year, season)))
            up = np.load(os.path.join(cache, "upper200_%d_%s.npz" % (year, season)))
            t = d["t"].astype(np.float64)                                   # 1000 .. 300 hPa
            z = np.concatenate((low, d["z"], up["hgt"][:, :1]), axis=1).astype(np.float64)   # 1000 .. 300 hPa
            assert t.shape[1] == 8 and z.shape[1] == 8
            t_sum += np.einsum("tkij,ij->k", t, w)
            z_sum += np.einsum("tkij,ij->k", z, w)
            steps += t.shape[0]
    t_mean = t_sum / steps
    z_mean = z_sum / steps
    with open(out, "w", newline="\n") as f:
        f.write("# Earth tropical ocean column, NCEP/NCAR R1 MAM+SON 2013-2022, 20S-20N ocean, cos(lat) weights, %d samples\n" % steps)
        f.write("# p_hPa z_m T_K\n")
        for p, z, t in zip(LEVELS, z_mean, t_mean):
            f.write("%.1f %.3f %.4f\n" % (p, z, t))
    print(open(out).read())


if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
