"""A photon walk through a sunlit plane-parallel slab: a reference of the cloud light (E40 ML light).

The same reference as light_mc_sphere.py for the local question: what does the lit side of a thick cloud return, for a surface lit at an incidence angle and seen from a
direction? A uniform slab of optical depth tau (infinite horizontally, thickness H m), a droplet's dual-lobe Henyey-Greenstein phase, no absorption (albedo 0.9999), a parallel sun at
elevation e0. Every collision sends its share to a set of cameras above and below (next event estimation), so the walk gives, per view:

    L(view)       the radiance leaving the top (the base) in W, the radiance of a white card facing the sun (irradiance pi W): the lit side of the cloud
    J(depth, view) the source function (radiance scattered towards the view per unit extinction, all orders) per optical depth below the top

A view is named by its elevation and by its azimuth against the sun: 0 = the camera on the sun's side of the surface normal (the sun behind it), 90 = side, 180 = the camera
on the far side (it looks towards the sun: the forward lobe). The light's law is checked against these walks in C# (tests/ReDefinition.Tests/Atmospheres/T03/
CloudLightLawTests.cs, the walk tables); the numpy mirror of the old light model this file compared with went with that model on 2026-11-28.

    python tools/weather_metrics/light_mc_slab.py run --tau 100 --sun 45 --photons 400000 --out DIR
    python tools/weather_metrics/light_mc_slab.py show DIR
"""
import argparse
import math
import os
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

from weather_metrics import light_mc_sphere as S  # noqa: E402

# (view elevation deg, azimuth against the sun deg); elevation > 0 above the top looking down, < 0 below the base looking up
VIEWS = [(90, 0), (53, 0), (53, 90), (53, 180), (20, 0), (20, 90), (20, 180), (-53, 0), (-53, 180), (-90, 0)]
NBINS = 12


def cam(elev, az):
    e, a = math.radians(elev), math.radians(az)
    return np.array([math.cos(e) * math.cos(a), math.cos(e) * math.sin(a), math.sin(e)])


def run(tau, sun_elev, photons, g1=0.85, g2=-0.3, w1=0.92, albedo=0.9999, seed=5, height=1200.0, batch=200000, sky=False, droplet=0.0):
    """sky (master plan 47.1 A1, PRUEFPROTOKOLL 366): the slab under a uniform sky instead of the sun. The photons enter cosine-weighted over the upper hemisphere
    (the flux of a sky of radiance L_sky through the top is pi L_sky), and the radiances are over L_sky: what a white card facing up shows under that sky. L1 is
    then the sky's light scattered once, L2 the rest; sun_elev is not used.
    droplet above 0: the droplets' phase of that diameter in um (light_mc_sphere.phase_droplet, WOLKEN-KONZEPT F7a) instead of the dual lobe; tau is the TRUE depth."""
    sigma = tau / height
    rng = np.random.default_rng(seed)
    mu0 = 1.0 if sky else math.sin(math.radians(sun_elev))
    ldir = np.array([math.cos(math.radians(sun_elev)), 0.0, mu0])
    cams = [cam(e, a) for e, a in VIEWS]
    L1 = np.zeros(len(cams))
    L2 = np.zeros(len(cams))
    edges = np.linspace(0.0, tau, NBINS + 1)
    jsum = np.zeros((len(cams), NBINS))
    done = 0
    while done < photons:
        n = min(batch, photons - done)
        done += n
        z = np.full(n, height)
        if sky:
            ct = np.sqrt(rng.uniform(size=n))
            st = np.sqrt(np.maximum(1.0 - ct * ct, 0.0))
            ph = rng.uniform(size=n) * 2.0 * math.pi
            d = np.stack([st * np.cos(ph), st * np.sin(ph), -ct], axis=1)
        else:
            d = np.tile(-ldir, (n, 1))
        order = 0
        pos = np.zeros((n, 3))
        pos[:, 2] = z
        while len(pos) > 0 and order < 5000:
            step = -np.log(1.0 - rng.uniform(size=len(pos))) / sigma
            pos = pos + d * step[:, None]
            inside = (pos[:, 2] > 0.0) & (pos[:, 2] < height)
            pos, d = pos[inside], d[inside]
            if len(pos) == 0:
                break
            order += 1
            depth = (height - pos[:, 2]) * sigma
            dbin = np.clip(np.searchsorted(edges, depth, side="right") - 1, 0, NBINS - 1)
            for k, c in enumerate(cams):
                p = S.phase_droplet(d @ c, droplet) if droplet > 0.0 else S.phase(d @ c, g1, g2, w1)
                dist = (height - pos[:, 2]) / c[2] if c[2] > 0 else pos[:, 2] / -c[2]
                t = np.exp(-sigma * dist)
                val = albedo * p
                s = float(np.sum(val * t))
                if order == 1:
                    L1[k] += s
                else:
                    L2[k] += s
                jsum[k] += np.bincount(dbin, weights=val, minlength=NBINS)
            if droplet > 0.0:
                cos_s = S.sample_droplet(droplet, rng, len(pos))
            else:
                cos_s = np.where(rng.uniform(size=len(pos)) < w1, S.sample_hg(g1, rng.uniform(size=len(pos))), S.sample_hg(g2, rng.uniform(size=len(pos))))
            d = S.rotate(d, cos_s, rng.uniform(size=len(pos)) * 2.0 * math.pi)
            d /= np.linalg.norm(d, axis=1, keepdims=True)
    mu_v = np.array([abs(c[2]) for c in cams])
    scale = math.pi * mu0 / photons
    # J (W per unit extinction): sum E mu0 / (N sigma dz) with dz = tau / NBINS / sigma -> E mu0 NBINS / (N tau)
    return dict(tau=tau, sun=sun_elev, L1=L1 * scale / mu_v, L2=L2 * scale / mu_v, jtab=jsum * math.pi * mu0 * NBINS / (photons * tau), edges=edges,
                photons=photons, g1=g1, g2=g2, w1=w1, albedo=albedo, droplet=droplet)


def print_reference(res):
    medium = ("droplets %g um" % res["droplet"]) if res.get("droplet", 0.0) > 0.0 else ("g %.2f %.2f %.2f" % (res["g1"], res["g2"], res["w1"]))
    print("slab tau %g sun %g deg (a horizontal card shows %.3f W)   %s   photons %d" % (res["tau"], res["sun"], math.sin(math.radians(res["sun"])), medium, res["photons"]))
    for k, (e, a) in enumerate(VIEWS):
        print("  view %4d %4d : %.3f W   (single scattering %.3f)" % (e, a, float(res["L1"][k] + res["L2"][k]), float(res["L1"][k])))


def cmd_run(a):
    res = run(a.tau, a.sun, a.photons, g1=a.g1, g2=a.g2, w1=a.w1, seed=a.seed, sky=a.sky, droplet=a.droplet)
    os.makedirs(a.out, exist_ok=True)
    if a.sky:
        # Its own name (not slab_*: show reads those as the sun's walks).
        np.savez(os.path.join(a.out, "sky_tau%g.npz" % a.tau), **res)
        print("tau %g under a uniform sky: radiance over the sky's (a white card facing up: 1); views %s" % (a.tau, VIEWS))
        print("  " + " ".join("%.4f" % v for v in (res["L1"] + res["L2"])))
        return
    np.savez(os.path.join(a.out, "slab_tau%g_sun%g.npz" % (a.tau, a.sun)), **res)
    print_reference(res)


def load(path):
    d = np.load(path)
    res = {k: d[k] for k in d.files}
    for k in ("tau", "sun", "photons", "g1", "g2", "w1", "albedo", "droplet"):
        if k in res:
            res[k] = float(res[k])
    return res


def cmd_show(a):
    for f in sorted(os.listdir(a.dir)):
        if f.startswith("slab_") and f.endswith(".npz"):
            print_reference(load(os.path.join(a.dir, f)))


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run")
    r.add_argument("--tau", type=float, default=100.0)
    r.add_argument("--sun", type=float, default=45.0)
    r.add_argument("--photons", type=int, default=400000)
    r.add_argument("--g1", type=float, default=0.85)
    r.add_argument("--g2", type=float, default=-0.3)
    r.add_argument("--w1", type=float, default=0.92)
    r.add_argument("--seed", type=int, default=5)
    r.add_argument("--sky", action="store_true", help="a uniform sky instead of the sun (the radiances over the sky's)")
    r.add_argument("--droplet", type=float, default=0.0, help="the droplets' phase of this diameter in um (Jendersie and d'Eon 2023) instead of the dual lobe")
    r.add_argument("--out", required=True)
    c = sub.add_parser("show")
    c.add_argument("dir")
    a = ap.parse_args()
    {"run": cmd_run, "show": cmd_show}[a.cmd](a)


if __name__ == "__main__":
    main()
