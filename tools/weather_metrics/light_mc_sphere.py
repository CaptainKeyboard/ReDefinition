"""A photon walk through a sunlit cumulus cell: a reference of the cloud light (E40 ML light).

The reference: a sphere of uniform extinction (radius R, optical depth of the diameter tau), a droplet's dual-lobe Henyey-Greenstein phase, no absorption
(albedo 0.9999), lit by a parallel sun. Photons enter over the sunlit disc, are followed by delta tracking through every scattering order, and each collision
sends its share to a set of orthographic cameras (next event estimation: weight x albedo x phase x transmission to the surface). The unit is W, the radiance of a white card facing the sun
(irradiance pi W): an image pixel is the radiance of the cell towards that camera in W. Two products:

    image(alpha)   the radiance image of the sphere for a camera whose direction from the cell is alpha away from the sun (0 = the sun behind the camera, the sunlit front;
                   90 = side; 180 = the camera behind the cell, the silver lining), split into single scattering and the rest
    source(alpha)  the source function J (radiance scattered per unit extinction, all orders) per bin of the optical depth towards the sun as the model's light march
                   reads it (4 taps, growing steps), for the same cameras

The light's law is checked against these walks in C# (tests/ReDefinition.Tests/Atmospheres/T03/CloudLightLawTests.cs, the walk tables). The numpy mirror of the
old light model that this file compared with (light_cpu.py and its fits) went with that model on 2026-11-28.

    python tools/weather_metrics/light_mc_sphere.py run --tau 50 --photons 200000 --out DIR      the reference of one optical depth
    python tools/weather_metrics/light_mc_sphere.py show DIR                                     the stored references, per view angle
"""
import argparse
import math
import os
import sys

import numpy as np

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, os.path.dirname(HERE))

RADIUS = 800.0                                     # m, the model's own units (powder length, sun march length are in m)
INV4PI = 1.0 / (4.0 * math.pi)
VIEWS = (0.0, 30.0, 60.0, 90.0, 120.0, 150.0, 180.0)   # degrees between the direction cell -> camera and the direction cell -> sun
NPIX = 41
BOUND = 1.05                                       # the shader clips the light march to the cell's bounding sphere (CellClip)
SUN_STEPS, TAP_RATIO, SUN_MARCH = 4, 2.0, 4000.0


def hg(mu, g):
    return (1.0 - g * g) / (4.0 * math.pi * np.maximum(1.0 + g * g - 2.0 * g * mu, 1e-6) ** 1.5)


def phase(mu, g1, g2, w1):
    return w1 * hg(mu, g1) + (1.0 - w1) * hg(mu, g2)


def sample_hg(g, u):
    if abs(g) < 1e-4:
        return 1.0 - 2.0 * u
    s = (1.0 - g * g) / (1.0 - g + 2.0 * g * u)
    return (1.0 + g * g - s * s) / (2.0 * g)


# THE DROPLETS' PHASE (WOLKEN-KONZEPT D14, F7a): Jendersie and d'Eon, "An Approximate Mie Scattering Function for Fog and Cloud Rendering" (SIGGRAPH 2023 Talks),
# supplemental eq. 7 to 10 for droplet diameters 5 to 50 um: p = (1 - w_D) HG(g_HG) + w_D Draine(g_D, alpha), Draine = HG(g) (1 + alpha mu^2) / (1 + alpha (1 + 2 g^2) / 3).
def droplet_params(d_um):
    g_hg = math.exp(-0.0990567 / (d_um - 1.67154))
    g_d = math.exp(-2.20679 / (d_um + 3.91029) - 0.428934)
    alpha = math.exp(3.62489 - 8.29288 / (d_um + 5.52825))
    w_d = math.exp(-0.599085 / (d_um - 0.641583) - 0.665888)
    return g_hg, g_d, alpha, w_d


def draine(mu, g, alpha):
    return hg(mu, g) * (1.0 + alpha * mu * mu) / (1.0 + alpha * (1.0 + 2.0 * g * g) / 3.0)


def phase_droplet(mu, d_um):
    g_hg, g_d, alpha, w_d = droplet_params(d_um)
    return (1.0 - w_d) * hg(mu, g_hg) + w_d * draine(mu, g_d, alpha)


def sample_draine(g, alpha, rng, n):
    """Rejection from HG(g): accept with (1 + alpha mu^2) / (1 + alpha), the Draine factor over its largest value."""
    out = np.empty(n)
    todo = np.arange(n)
    while len(todo) > 0:
        mu = sample_hg(g, rng.uniform(size=len(todo)))
        ok = rng.uniform(size=len(todo)) * (1.0 + alpha) < 1.0 + alpha * mu * mu
        out[todo[ok]] = mu[ok]
        todo = todo[~ok]
    return out


def sample_droplet(d_um, rng, n):
    g_hg, g_d, alpha, w_d = droplet_params(d_um)
    return np.where(rng.uniform(size=n) < w_d, sample_draine(g_d, alpha, rng, n), sample_hg(g_hg, rng.uniform(size=n)))


def rotate(d, cos_t, phi):
    """The direction at polar angle cos_t from d (N,3), azimuth phi."""
    sin_t = np.sqrt(np.maximum(1.0 - cos_t * cos_t, 0.0))
    a = np.where(np.abs(d[:, 2:3]) < 0.9, np.array([[0.0, 0.0, 1.0]]), np.array([[1.0, 0.0, 0.0]]))
    u = np.cross(d, a)
    u /= np.linalg.norm(u, axis=1, keepdims=True)
    v = np.cross(d, u)
    return d * cos_t[:, None] + (u * np.cos(phi)[:, None] + v * np.sin(phi)[:, None]) * sin_t[:, None]


def camera_axes(alpha_deg):
    """Direction cell -> camera c and the image plane's axes (e1 in the plane of sun and camera, e2 across)."""
    a = math.radians(alpha_deg)
    c = np.array([math.sin(a), 0.0, math.cos(a)])
    e1 = np.array([math.cos(a), 0.0, -math.sin(a)])
    e2 = np.array([0.0, 1.0, 0.0])
    return c, e1, e2


def tau_towards_sun(pos, sigma, taps=SUN_STEPS, ratio=TAP_RATIO, bound=BOUND, max_len=SUN_MARCH):
    """The model's LightTau for the hard sphere: growing taps from the point to the cell's bounding sphere along +z (the sun), at most max_len."""
    # exit of the bounding sphere along +z from pos
    rb = RADIUS * bound
    b = pos[:, 2]
    c = np.sum(pos * pos, axis=1) - rb * rb
    disc = np.maximum(b * b - c, 0.0)
    t1 = -b + np.sqrt(disc)
    t1 = np.minimum(np.maximum(t1, 0.0), max_len)
    norm = float(taps) if ratio == 1.0 else (ratio ** taps - 1.0) / (ratio - 1.0)
    prev = np.zeros(len(pos))
    gain = 1.0
    acc = np.zeros(len(pos))
    for _ in range(taps):
        ln = t1 * gain / norm
        edge = prev + ln
        mid = 0.5 * (prev + edge)
        q = pos.copy()
        q[:, 2] += mid
        inside = np.sum(q * q, axis=1) < RADIUS * RADIUS
        acc += np.where(inside, sigma, 0.0) * (edge - prev)
        prev = edge
        gain *= ratio
    return acc


TAU_EDGES = np.array([0.0, 0.5, 1.0, 2.0, 4.0, 8.0, 16.0, 32.0, 64.0, 1e9])


def run(tau_diam, photons, g1=0.85, g2=-0.3, w1=0.92, albedo=0.9999, seed=11, batch=100000):
    sigma = tau_diam / (2.0 * RADIUS)
    rng = np.random.default_rng(seed)
    nv = len(VIEWS)
    cams = [camera_axes(a) for a in VIEWS]
    img1 = np.zeros((nv, NPIX, NPIX))
    img2 = np.zeros((nv, NPIX, NPIX))
    pix = 2.0 * RADIUS / NPIX
    E = math.pi
    jsum = np.zeros((nv, len(TAU_EDGES) - 1))
    # uniform points for the volume of each tau bin
    pts = rng.uniform(-RADIUS, RADIUS, size=(400000, 3))
    pts = pts[np.sum(pts * pts, axis=1) < RADIUS * RADIUS]
    vol = np.histogram(tau_towards_sun(pts, sigma), bins=TAU_EDGES)[0] / len(pts)
    done = 0
    while done < photons:
        n = min(batch, photons - done)
        done += n
        rho = np.sqrt(rng.uniform(size=n)) * RADIUS
        ph = rng.uniform(size=n) * 2.0 * math.pi
        pos = np.stack([rho * np.cos(ph), rho * np.sin(ph), np.sqrt(RADIUS * RADIUS - rho * rho)], axis=1)
        d = np.tile(np.array([0.0, 0.0, -1.0]), (n, 1))
        w = np.full(n, E * math.pi * RADIUS * RADIUS / photons)
        order = 0
        while len(pos) > 0 and order < 3000:
            step = -np.log(1.0 - rng.uniform(size=len(pos))) / sigma
            pos = pos + d * step[:, None]
            inside = np.sum(pos * pos, axis=1) < RADIUS * RADIUS
            pos, d, w = pos[inside], d[inside], w[inside]
            if len(pos) == 0:
                break
            order += 1
            ts = tau_towards_sun(pos, sigma)
            tbin = np.clip(np.searchsorted(TAU_EDGES, ts, side="right") - 1, 0, len(TAU_EDGES) - 2)
            for k, (c, e1, e2) in enumerate(cams):
                cos_t = d @ c
                p = phase(cos_t, g1, g2, w1)
                b = pos @ c
                cc = np.sum(pos * pos, axis=1) - RADIUS * RADIUS
                texit = -b + np.sqrt(np.maximum(b * b - cc, 0.0))
                contrib = w * albedo * p * np.exp(-sigma * texit)
                iu = np.clip(((pos @ e1 + RADIUS) / pix).astype(int), 0, NPIX - 1)
                iv = np.clip(((pos @ e2 + RADIUS) / pix).astype(int), 0, NPIX - 1)
                flat = iu * NPIX + iv
                acc = np.bincount(flat, weights=contrib, minlength=NPIX * NPIX).reshape(NPIX, NPIX) / (pix * pix)
                if order == 1:
                    img1[k] += acc
                else:
                    img2[k] += acc
                jsum[k] += np.bincount(tbin, weights=w * albedo * p, minlength=len(TAU_EDGES) - 1)
            w = w * albedo
            cos_s = np.where(rng.uniform(size=len(pos)) < w1, sample_hg(g1, rng.uniform(size=len(pos))), sample_hg(g2, rng.uniform(size=len(pos))))
            d = rotate(d, cos_s, rng.uniform(size=len(pos)) * 2.0 * math.pi)
            d /= np.linalg.norm(d, axis=1, keepdims=True)
    vsph = 4.0 / 3.0 * math.pi * RADIUS ** 3
    # J per unit extinction: sum / (sigma V_bin); the photons carry the power of the whole disc
    with np.errstate(divide="ignore", invalid="ignore"):
        jtab = jsum / (sigma * vsph * vol[None, :])
    return dict(tau=tau_diam, img1=img1, img2=img2, jtab=jtab, vol=vol, photons=photons, g1=g1, g2=g2, w1=w1, albedo=albedo)


def stats(img, ref_disc=0.9):
    """The mean and the P90 of a radiance image over the pixels inside ref_disc of the radius."""
    pix = 2.0 * RADIUS / NPIX
    g = (np.arange(NPIX) + 0.5) * pix - RADIUS
    uu, vv = np.meshgrid(g, g, indexing="ij")
    m = (uu * uu + vv * vv) < (ref_disc * RADIUS) ** 2
    v = img[m]
    return float(v.mean()), float(np.percentile(v, 90)), float(v.max())


def centre(img):
    return float(img[NPIX // 2 - 1:NPIX // 2 + 2, NPIX // 2 - 1:NPIX // 2 + 2].mean())


def cmd_run(a):
    res = run(a.tau, a.photons, g1=a.g1, g2=a.g2, w1=a.w1, seed=a.seed)
    os.makedirs(a.out, exist_ok=True)
    np.savez(os.path.join(a.out, "mc_tau%g_g%g.npz" % (a.tau, a.g1)), **{k: v for k, v in res.items()})
    print_reference(res)


def print_reference(res):
    print("reference tau %g  g %.2f %.2f %.2f  photons %d   radiance in W (a white card facing the sun = 1)" % (res["tau"], res["g1"], res["g2"], res["w1"], res["photons"]))
    print(" alpha   centre  mean   P90   max   | single-scattering share of the mean")
    for k, a in enumerate(VIEWS):
        tot = res["img1"][k] + res["img2"][k]
        m, p90, mx = stats(tot)
        m1 = stats(res["img1"][k])[0]
        print(" %5.0f   %.3f  %.3f  %.3f %.3f | %.2f" % (a, centre(tot), m, p90, mx, m1 / m))


def print_source(res):
    """The source function per tau bin and view (W per unit extinction)."""
    mid = np.array([0.25, 0.75, 1.5, 3.0, 6.0, 12.0, 24.0, 48.0, 96.0])
    print("source function J (W per unit extinction) per optical depth towards the sun (bin centres %s)" % ", ".join("%g" % m for m in mid))
    for k, a in enumerate(VIEWS):
        print(" alpha %3.0f  %s" % (a, " ".join("%6.3f" % v for v in res["jtab"][k])))


def cmd_show(a):
    for f in sorted(os.listdir(a.dir)):
        if f.endswith(".npz") and f.startswith("mc_tau"):
            d = np.load(os.path.join(a.dir, f))
            res = {k: d[k] for k in d.files}
            for k in ("tau", "photons", "g1", "g2", "w1", "albedo"):
                res[k] = float(res[k])
            res["photons"] = int(res["photons"])
            print_reference(res)
            print_source(res)


def main():
    ap = argparse.ArgumentParser()
    sub = ap.add_subparsers(dest="cmd", required=True)
    r = sub.add_parser("run")
    r.add_argument("--tau", type=float, default=50.0)
    r.add_argument("--photons", type=int, default=200000)
    r.add_argument("--g1", type=float, default=0.85)
    r.add_argument("--g2", type=float, default=-0.3)
    r.add_argument("--w1", type=float, default=0.92)
    r.add_argument("--seed", type=int, default=11)
    r.add_argument("--out", required=True)
    c = sub.add_parser("show")
    c.add_argument("dir")
    a = ap.parse_args()
    {"run": cmd_run, "show": cmd_show}[a.cmd](a)


if __name__ == "__main__":
    main()
