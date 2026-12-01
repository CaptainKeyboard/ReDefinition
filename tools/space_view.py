"""The look from space, offline (WOLKEN-KONZEPT ORDER 11-30 item 0): measures of a picture of the planet seen from space, the same for our game pictures
and for the reference photos, so that a change can be judged against the references without a KSP start; and (with a map dump) the layer maps projected
into the dump's camera, beside the picture.

Usage:
  python tools/space_view.py measure <picture> [<picture> ...]          the measures of each picture (the disc found by its brightness against black space)
  python tools/space_view.py sheet <dump dir> <picture> <out.png>        the dump's layer maps (type, cover) projected into the dump's camera beside the picture
  python tools/space_view.py maps <pass.json> <cover pattern>            the layer covers ({layer} in the pattern) seen from that camera: mean cover per layer, the
                                                                         opaque layers' union as clear / partial / closed shares (offline maps: SkyMapsExplore)

The measures over the planet's disc (pixels brighter than space), from the colour of each pixel:
  white   share of the disc that is bright and nearly grey: an opaque, sunlit cloud body (luminance above 0.62 of the disc's 99th percentile, saturation below 0.25)
  milky   share that is middle-bright and grey: a translucent veil over the surface (luminance 0.35 to 0.62 of it, saturation below 0.18)
  surface share where the surface shows: saturated (above 0.25) or dark (luminance below 0.35 of it)
  contrast the standard deviation of the luminance over the disc, over its mean
  slope   the slope of the luminance's radial power spectrum between 4 and 64 pixels (a fractal field about -2 to -3; a smooth veil steeper)
The thresholds are relative to the picture's own bright end, so a photo's exposure and ours compare. They are a measure of the look, not of physics.
"""
import json
import math
import sys

import numpy as np
from PIL import Image, ImageDraw, ImageFont


def disc_mask(rgb):
    lum = rgb.mean(axis=2)
    m = lum > 0.06 * np.percentile(lum, 99.5)
    # (item 2 step 1: the disc alone: eroded by 3 px and its largest connected part kept, so stars, the rain streaks drawn in space and the black sky
    # around do not count; a photo filled with the surface keeps its whole frame)
    try:
        from scipy import ndimage
        e = ndimage.binary_erosion(m, iterations=3)
        lab, n = ndimage.label(e)
        if n > 1:
            sizes = ndimage.sum(e, lab, range(1, n + 1))
            e = lab == (int(np.argmax(sizes)) + 1)
        if e.sum() > 0.2 * m.sum():
            m = e
    except ImportError:
        pass
    return m


def measures(path):
    im = Image.open(path).convert("RGB")
    if max(im.size) > 1600:
        s = 1600.0 / max(im.size)
        im = im.resize((int(im.width * s), int(im.height * s)), Image.LANCZOS)
    rgb = np.asarray(im).astype(np.float32) / 255.0
    mask = disc_mask(rgb)
    lum = rgb.mean(axis=2)
    mx, mn = rgb.max(axis=2), rgb.min(axis=2)
    sat = np.where(mx > 1e-3, (mx - mn) / np.maximum(mx, 1e-3), 0.0)
    # the luminance placed between the disc's dark end (2nd percentile: the clear surface) and its bright end (99th: a sunlit cloud top)
    lo = np.percentile(lum[mask], 2) if mask.any() else 0.0
    top = np.percentile(lum[mask], 99) if mask.any() else 1.0
    rel = (lum - lo) / max(top - lo, 1e-3)
    n = max(int(mask.sum()), 1)
    white = ((rel > 0.7) & (sat < 0.25) & mask).sum() / n
    milky = ((rel >= 0.3) & (rel <= 0.7) & (sat < 0.25) & mask).sum() / n
    surface = (((rel < 0.3) | (sat >= 0.25)) & mask).sum() / n
    contrast = float(lum[mask].std() / max(lum[mask].mean(), 1e-3)) if mask.any() else 0.0
    # the radial spectrum of the luminance inside the disc's bounding box (outside the disc: the disc's mean)
    ys, xs = np.nonzero(mask)
    slope = float("nan")
    if ys.size > 1000:
        box = np.where(mask, lum, lum[mask].mean())[ys.min():ys.max() + 1, xs.min():xs.max() + 1]
        box = box - box.mean()
        f = np.abs(np.fft.fftshift(np.fft.fft2(box))) ** 2
        cy, cx = f.shape[0] // 2, f.shape[1] // 2
        yy, xx = np.indices(f.shape)
        r = np.hypot((yy - cy) / f.shape[0], (xx - cx) / f.shape[1])
        ks, ps = [], []
        for lam in np.geomspace(4, 64, 9):
            k = 1.0 / lam
            sel = (r > k / 1.2) & (r < k * 1.2)
            if sel.any():
                ks.append(math.log(k))
                ps.append(math.log(f[sel].mean() + 1e-12))
        if len(ks) >= 4:
            slope = float(np.polyfit(ks, ps, 1)[0])
    # item 2 step 1 (G1): the thick tops against the open sea, in LINEAR luminance (sRGB decoded, so a photo and ours compare): the mean of the brightest
    # tenth of the white (cloud body) pixels over the mean of the darkest tenth of the surface pixels
    lin = np.where(rgb <= 0.04045, rgb / 12.92, ((rgb + 0.055) / 1.055) ** 2.4)
    llum = 0.2126 * lin[..., 0] + 0.7152 * lin[..., 1] + 0.0722 * lin[..., 2]
    cloud_px = llum[(rel > 0.7) & (sat < 0.25) & mask]
    sea_px = llum[((rel < 0.3) | (sat >= 0.25)) & mask]
    topsea = float("nan")
    if cloud_px.size >= 50 and sea_px.size >= 50:
        top_t = cloud_px[cloud_px >= np.percentile(cloud_px, 90)].mean()
        sea_d = sea_px[sea_px <= np.percentile(sea_px, 10)].mean()
        topsea = float(top_t / max(sea_d, 1e-4))
    # the same by WINDOWS (the concept's crops, found automatically): windows of 2 % of the disc's width wholly inside the disc; the brightest grey one
    # (a thick top) over the darkest one (open sea); single pixels, JPEG black and the limb weigh less than in the deciles above
    topsea_w = float("nan")
    try:
        from scipy import ndimage
        ys, xs = np.nonzero(mask)
        if ys.size > 1000:
            win = max(6, int(0.02 * (xs.max() - xs.min())))
            inside = ndimage.uniform_filter(mask.astype(np.float32), win) > 0.999
            mean_l = ndimage.uniform_filter(llum, win)
            mean_s = ndimage.uniform_filter(sat.astype(np.float32), win)
            tops = mean_l[inside & (mean_s < 0.2)]
            seas = mean_l[inside]
            if tops.size and seas.size:
                topsea_w = float(tops.max() / max(seas.min(), 1e-4))
    except ImportError:
        pass
    return {"picture": path, "disc_px": int(mask.sum()), "white": round(float(white), 3), "milky": round(float(milky), 3),
            "surface": round(float(surface), 3), "contrast": round(contrast, 3), "slope": round(slope, 2), "topsea": round(topsea, 1), "topsea_w": round(topsea_w, 1)}


def project(d, W, H):
    """The map texel (ix, iy) each pixel of the dump's camera sees on the planet (2 km up), and where the planet is hit."""
    cam = d["camera"]
    pos, fw, rt, up = (np.array(cam[k]) for k in ("position", "forward", "right", "up"))
    R = d["planetRadius"] + 2000.0
    m = np.array(d["worldToMap"])[:3, :3]
    tanY = math.tan(math.radians(cam["fov"]) / 2)
    tanX = tanY * cam["width"] / cam["height"]
    X, Y = np.meshgrid((np.arange(W) + 0.5) / W * 2 - 1, 1 - (np.arange(H) + 0.5) / H * 2)
    dirs = fw[None, None, :] + X[..., None] * tanX * rt[None, None, :] + Y[..., None] * tanY * up[None, None, :]
    dirs /= np.linalg.norm(dirs, axis=2, keepdims=True)
    b = dirs @ pos
    disc = b * b - (pos @ pos - R * R)
    hit = disc > 0
    t = -b - np.sqrt(np.where(hit, disc, 0))
    hit &= t > 0
    n = (pos[None, None, :] + dirs * t[..., None]) @ m.T
    n /= np.linalg.norm(n, axis=2, keepdims=True)
    lat = np.degrees(np.arcsin(np.clip(n[..., 2], -1, 1)))
    lon = np.degrees(np.arctan2(n[..., 1], n[..., 0]))
    ix = np.clip((((lon + 180) / 360) % 1.0 * 512).astype(int), 0, 511)
    iy = np.clip(((90 - lat) / 180 * 256).astype(int), 0, 255)
    return ix, iy, hit


def maps(passjson, pattern):
    """The layer covers (pattern with {layer}: a path of a u8 512 x 256 map) seen from the dump's camera: per layer the mean cover over the visible disc, and the
    union of the layers that are opaque bodies (all but the cirrus) as clear (< 0.1), partial and closed (> 0.9) shares; the cirrus on its own."""
    d = json.load(open(passjson))
    ix, iy, hit = project(d, 854, 480)
    res, union = {}, None
    for layer in d["layers"]:
        name = layer["name"]
        try:
            a = np.fromfile(pattern.format(layer=name), dtype=np.uint8).reshape(256, 512) / 255.0
        except (IOError, ValueError):
            continue
        v = a[iy, ix][hit]
        res[name] = round(float(v.mean()), 3)
        if "cirrus" not in name:
            union = v if union is None else 1.0 - (1.0 - union) * (1.0 - v)
    if union is not None:
        res["opaque_clear"] = round(float((union < 0.1).mean()), 3)
        res["opaque_partial"] = round(float(((union >= 0.1) & (union <= 0.9)).mean()), 3)
        res["opaque_closed"] = round(float((union > 0.9).mean()), 3)
        res["opaque_mean"] = round(float(union.mean()), 3)
    return res


def sheet(dump, pic, out):
    d = json.load(open(dump + "/pass.json"))
    cam = d["camera"]
    W, H = 854, 480
    pos, fw, rt, up = (np.array(cam[k]) for k in ("position", "forward", "right", "up"))
    R = d["planetRadius"] + 2000.0
    m = np.array(d["worldToMap"])[:3, :3]
    tanY = math.tan(math.radians(cam["fov"]) / 2)
    tanX = tanY * cam["width"] / cam["height"]
    X, Y = np.meshgrid((np.arange(W) + 0.5) / W * 2 - 1, 1 - (np.arange(H) + 0.5) / H * 2)
    dirs = fw[None, None, :] + X[..., None] * tanX * rt[None, None, :] + Y[..., None] * tanY * up[None, None, :]
    dirs /= np.linalg.norm(dirs, axis=2, keepdims=True)
    b = dirs @ pos
    disc = b * b - (pos @ pos - R * R)
    hit = disc > 0
    t = -b - np.sqrt(np.where(hit, disc, 0))
    hit &= t > 0
    n = (pos[None, None, :] + dirs * t[..., None]) @ m.T
    n /= np.linalg.norm(n, axis=2, keepdims=True)
    lat = np.degrees(np.arcsin(np.clip(n[..., 2], -1, 1)))
    lon = np.degrees(np.arctan2(n[..., 1], n[..., 0]))
    ix = np.clip((((lon + 180) / 360) % 1.0 * 512).astype(int), 0, 511)
    iy = np.clip(((90 - lat) / 180 * 256).astype(int), 0, 255)
    tiles = [(Image.open(pic).convert("RGB").resize((W, H)), "game picture")]
    pal = np.random.RandomState(3).randint(40, 255, size=(256, 3)).astype(np.uint8)
    for layer in d["layers"]:
        name = layer["name"]
        for kind in ("type", "cover"):
            try:
                a = np.fromfile("%s/%s-%s.u8" % (dump, name, kind), dtype=np.uint8).reshape(256, 512)
            except (IOError, ValueError):
                continue
            v = a[iy, ix]
            img = pal[v] if kind == "type" else np.repeat(v[..., None], 3, axis=2)
            img = img.copy()
            img[~hit] = 0
            tiles.append((Image.fromarray(img.astype(np.uint8)), name + " " + kind))
    cols = 3
    rows = (len(tiles) + cols - 1) // cols
    out_im = Image.new("RGB", (W * cols, (H + 26) * rows), "black")
    dr = ImageDraw.Draw(out_im)
    font = ImageFont.truetype("arial.ttf", 18)
    for k, (im, label) in enumerate(tiles):
        x, y = (k % cols) * W, (k // cols) * (H + 26)
        out_im.paste(im, (x, y + 26))
        dr.text((x + 6, y + 4), label, fill="white", font=font)
    out_im.save(out)
    print("wrote", out)


def main():
    if len(sys.argv) >= 3 and sys.argv[1] == "measure":
        for p in sys.argv[2:]:
            print(json.dumps(measures(p)))
    elif len(sys.argv) == 4 and sys.argv[1] == "maps":
        print(json.dumps(maps(sys.argv[2], sys.argv[3])))
    elif len(sys.argv) == 5 and sys.argv[1] == "sheet":
        sheet(sys.argv[2], sys.argv[3], sys.argv[4])
    else:
        print(__doc__)
        return 2
    return 0


if __name__ == "__main__":
    sys.exit(main())
