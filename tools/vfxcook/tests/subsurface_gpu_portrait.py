# SPDX-License-Identifier: MIT
"""Headless portrait. Rasterize the client's mesh into a synthetic G-buffer,
then let DeferredLighting do all the lighting, including the highlights.
"""
import ctypes
import math
import numpy as np
from PIL import Image, ImageDraw, ImageFont

from subsurface_gpu_cases import DEFAULT, R32UI, RGBA32F, RGBA8UI, encode, light, pixel_word, unit
from subsurface_gpu_reference import display, finite, smooth

# kiln-game-value: kept: the client RenderModel selected for this optional art test.
HEAD = "305177e3-bee8-49eb-aa1f-9170a4eaa4e7"
SIZE, DISTANCE = 768, .86
SCENES = ("Side sun", "Backlight", "Warm lamp")


def tints(g):
    from kfc.characterlooks import build
    rows, fixed = [], {}
    for kind, index, _, _, fields in build(g.kfc, g.types):
        if kind not in ("eyes", "eyebrows", "skin"):
            continue
        rgb = np.array(list(bytes.fromhex(fields[1])))/255
        if (kind, index) in (("eyes", 4), ("eyebrows", 5)):
            fixed[kind] = rgb
        if kind == "skin":
            rows.append((rgb @ [.2126, .7152, .0722], index, fields[1], rgb))
    rows.sort(key=lambda row: row[0])
    return [rows[0], rows[len(rows)//2], rows[-1]], fixed


def raster(r, vertices, faces, side):
    f = r.lib.skin_raster
    f.argtypes = [ctypes.c_void_p]*2 + [ctypes.c_int]*3 + [ctypes.c_void_p]*3
    f.restype = None
    v = np.ascontiguousarray(vertices, np.float32)
    tri = np.ascontiguousarray(faces, np.int32)
    assert tri.shape[1] == 3 and v.shape[1] == 3 and tri.min() >= 0 and tri.max() < len(v)
    z = np.full((side, side), -np.inf, np.float32)
    idx = np.full((side, side), -1, np.int32)
    bc = np.empty((side, side, 2), np.float32)
    f(v.ctypes.data, tri.ctypes.data, len(tri), side, side, z.ctypes.data, idx.ctypes.data, bc.ctypes.data)
    return z, idx, bc


def sample(g, image, uv):
    from kfc.archive import ContentHash
    tex = image["texture"]
    fmt = tex["format"].split("_")[0]
    code = int(fmt[2])
    mode = {1: "RGBA", 4: "L", 5: "RGB", 7: "RGBA"}[code]
    data = g.kfc.read_content(ContentHash(tex["content"]["hash"]))
    size = tex["width"], tex["height"]
    a = np.asarray(Image.frombytes(mode, size, data, "bcn", (code, fmt))).reshape(*size[::-1], -1)
    xy = uv*size-.5
    i, j = np.floor(xy).astype(int).T
    u, v = (xy - np.floor(xy)).T[:, :, None]
    def row(y):
        return (1-u)*a[y % size[1], i % size[0]] + u*a[y % size[1], (i+1) % size[0]]
    return ((1-v)*row(j)+v*row(j+1)).astype(np.float32)/255


def geometry(r, fixed):
    from kfc import mesh
    from kfc.archive import ResourceKey
    g = r.gpc
    model = mesh.load_render_model(g.kfc, g.types, HEAD)
    parts = mesh.to_rh(mesh.triangles(model)).submeshes
    # Perspective projection in camera coordinates. Omit the separate cutout lash cards.
    angle = math.radians(31)
    s, c = math.sin(angle), math.cos(angle)
    rotation = np.array([[c, 0, s], [0, 1, 0], [-s, 0, c]])
    focal = SIZE * DISTANCE/.317
    vs, fs, mats, attrs = [], [], [], []
    for part in parts:
        key = ResourceKey(part["material"], g.types.get("keen::RenderMaterialResource")["hash"], 0)
        mat = g.dec.decode("keen::RenderMaterialResource", g.kfc.read(key))
        if "eyelash" in mat["debugName"]:
            continue
        v = np.array(part["positions"])
        fs.append(np.array(part["indices"]).reshape(-1, 3)+sum(map(len, vs)))
        vs.append((v-[0, 1.730, .012]) @ rotation)
        mats.append(mat)
        tangent = np.array(part["tangents"])
        attrs.append(np.column_stack((np.array(part["normals"])[:, :3] @ rotation, tangent[:, :3] @ rotation,
                                      tangent[:, 3], part["uvs"])))
    v, faces = np.concatenate(vs), np.concatenate(fs)
    mat_id = np.repeat(np.arange(len(fs)), list(map(len, fs)))
    dist = DISTANCE-v[:, 2]
    projection = np.column_stack((SIZE/2+v[:, 0]*focal/dist, SIZE/2-v[:, 1]*focal/dist, .1/dist))
    depth, idx, bc = raster(r, projection, faces, SIZE)
    obj = idx >= 0
    depth[~obj] = 0
    corners = faces[idx[obj]]
    b = np.column_stack((1-bc[obj].sum(1), bc[obj]))/dist[corners]
    b /= b.sum(axis=1, keepdims=True)
    def interpolate(a):
        return (a[corners] * b[..., None]).sum(axis=1).astype(np.float32)
    p = interpolate(v)
    a = interpolate(np.concatenate(attrs))
    normal, tangent, uv = unit(a[:, :3]), unit(a[:, 3:6]), a[:, 7:9]
    bitangent = np.cross(normal, tangent)*a[:, 6:7]
    base = np.ones((SIZE, SIZE, 4), np.float32)
    tint = np.zeros((SIZE, SIZE, 1), np.float32)
    n = np.zeros_like(base)
    skin = np.zeros_like(obj)
    for i, mat in enumerate(mats):
        sel = mat_id[idx[obj]] == i
        visible = obj & (mat_id[idx] == i)
        tex = {im["dataOffset"]: sample(g, im, uv[sel]) for im in mat["images"] if im["dataOffset"] in (20, 28, 44, 112, 116, 120)}
        rgb = tex[20][:, :3]
        base[visible, :3] = np.where(rgb <= .04045, rgb/12.92, ((rgb+.055)/1.055)**2.4)
        base[visible, 3] = tex[44][:, 2]
        xy = tex[28][:, :2]*2-1
        nz = np.sqrt(np.maximum(0, 1-(xy**2).sum(1)))
        nn = unit(tangent[sel]*xy[:, :1] + bitangent[sel]*xy[:, 1:] + normal[sel]*nz[:, None])
        n[visible] = encode(nn, np.clip(tex[44][:, 1], .18, .95))
        for offset, kind in ((116, "eyebrows"), (120, "eyes")):
            if offset in tex:
                base[visible, :3] *= 1 + tex[offset]*(fixed[kind]-1)
        if 112 in tex:
            tint[visible] = tex[112]
            skin[visible] = True
    thin = np.zeros_like(depth)
    # Paint the outer rim of each ear thin. The skull beside it is thick bone.
    x, y, z = (p @ rotation.T + [0, 1.730, .012]).T
    thin[obj] = smooth(abs(x), .086, .104) * smooth(y, 1.688, 1.700) * (1-smooth(y, 1.736, 1.747))
    thin[obj] *= 1-smooth(abs(z+.030), .022, .040)
    thin[~skin] = 0
    assert skin.any() and thin.max() > .7
    print(f"{model.desc['debugName']}, {skin.sum()} skin pixels, {(thin > 0).sum()} thin")
    r.image("sceneDepth", depth)
    r.image("gbuffer1", n, RGBA32F)
    return focal, v, faces, p, normal, obj, base, tint, skin, thin


def visibility(r, v, faces, p, normal, obj, thin, sun):
    # A synthetic filtered shadow test, including potential blockers behind thin surfaces.
    side = 1536
    x = unit(np.cross([0, 1, 0], sun))
    axes = np.column_stack((x, np.cross(sun, x), sun))
    def project(q):
        return (q @ axes)*[side/.41, side/.41, 1] + [side/2, side/2, 0]
    depth = raster(r, project(v), faces, side)[0]
    u, v, d = project(p + normal*.0015).T
    result = np.zeros_like(obj, np.float32)
    weight = np.zeros(len(d))
    bias = np.where(thin[obj] > 0, .022, .0018)
    for dx, dy in ((0, 0), (4, 1), (-1, 4), (-4, -1), (1, -4), (3, 5), (-5, 3), (-3, -5), (5, -3)):
        weight += depth[np.clip(v.astype(int)+dy, 0, side-1), np.clip(u.astype(int)+dx, 0, side-1)] < d+bias
    result[obj] = weight/9
    return result


def portraits(r, out):
    palette, fixed = tints(r.gpc)
    focal, v, faces, p, normal, obj, base, tint, skin, thin = geometry(r, fixed)
    game, patched = r.pipes[0]
    print("Creator skin tints", [(i, color) for _, i, color, _ in palette])
    blank = np.zeros_like(skin, np.uint32)
    m = np.zeros_like(base, np.uint8)
    m[..., 1] = 127
    pairs, tuning = [], []
    for index, scene in enumerate(SCENES):
        sun = unit(np.array([(-1, .32, .16), (.69, .22, -.81), (-1, .4, .1)][index]))
        rgb = [(7.7, 7.1, 6.4), (10, 8.7, 7.4), (0, 0, 0)][index]
        r.setup(SIZE, SIZE, focal, sun, rgb, 13 if index < 2 else 29)
        if index == 2:
            light(r, (-.31, .055, -.73), (1.9, .87, .31))
        shadow = visibility(r, v, faces, p, normal, obj, thin, sun)
        r.image("shadowMask", shadow)
        gi = np.ones_like(base)
        gi[obj, :3] = ((.78+.22*normal[:, 1:2]) * ([.57, .70, .93] if index < 2 else [.14, .2, .36]))
        r.image("giIrradianceMap", gi, RGBA32F)
        row = []
        # The black diffuse control isolates highlights from both shaders.
        for _, number, _, col in [(0, 0, "", None)] + palette:
            albedo = base.copy()
            albedo[..., :3] *= 0 if col is None else 1 + tint*(col-1)
            r.image("gbuffer0", albedo, RGBA32F)
            m[..., 2:] = 0
            r.image("gbuffer2", m, RGBA8UI)
            r.image("gbuffer3", blank, R32UI)
            before = r.draw(game)
            m[skin, 3] = 128
            m[..., 2] = np.rint(thin*255)
            r.image("gbuffer2", m, RGBA8UI)
            r.image("gbuffer3", np.where(skin, pixel_word(DEFAULT), 0), R32UI)
            after = r.draw(patched)
            finite(before)
            finite(after)
            a, b = (q["sceneColor"][..., :3] for q in (before, after))
            assert np.array_equal(a[~skin].view("u2"), b[~skin].view("u2"))
            if col is None:
                assert np.array_equal(a.view("u2"), b.view("u2")) and a.max() > .1, scene
                print(f"{scene} specular control bit-identical, peak {a.max():.4f}")
                continue
            l, h = [display(q.astype(np.float32)) for q in (a, b)]
            delta = (h-l)[skin]
            print(f"{scene} skin {number} p99 RGB gain {np.percentile(delta, 99, axis=0)}, "
                  f"ear red mean {(h-l)[thin > .6, 0].mean():.4f}")
            row.append(tuple(Image.fromarray(np.rint(q*255).astype(np.uint8)) for q in (l, h)))
            if index == 0:
                # Same colour and radius, strength 20/31 instead of 31/31.
                r.image("gbuffer3", np.where(skin, pixel_word(DEFAULT-(11 << 15)), 0), R32UI)
                softer = r.draw(patched)
                finite(softer)
                tuned = display(softer["sceneColor"][..., :3].astype(np.float32))
                tuning.append((*row[-1], Image.fromarray(np.rint(tuned*255).astype(np.uint8))))
        pairs.append(row)
    sheet(pairs, palette, tuning, out)


def sheet(pairs, palette, tuning, out):
    bg, ink = (23, 26, 30), (245, 241, 232)
    def font(n):
        return ImageFont.load_default(n)
    tile, gap = 328, 18
    canvas = Image.new("RGB", (tile*6+gap*4+12, 3*(tile+42)+100), bg)
    d = ImageDraw.Draw(canvas)
    d.text((gap, 14), "Light under the skin", fill=ink, font=font(30))
    d.text((canvas.width-gap, 24), "Headless lighting test   /   Original on the left, scattering on the right",
           anchor="ra", fill=ink, font=font(18))
    for i, (_, number, color, _) in enumerate(palette):
        x = gap + i*(tile*2+gap+4)
        d.text((x+tile, 71), f"Skin {number:02}   /   #{color.upper()}", anchor="mm", font=font(19), fill=ink)
        for j, name in enumerate(SCENES):
            y = 99+j*(tile+42)
            if i == 0:
                d.text((gap, y), name, fill=(236, 184, 119), font=font(18))
            for k, image in enumerate(pairs[j][i]):
                canvas.paste(image.resize((tile, tile), Image.Resampling.LANCZOS), (x+k*(tile+4), y+26))
    canvas.save(out/"before-after.png")
    for label, j, box in (("edge", 0, (184, 250, 536, 602)), ("ear", 1, (432, 301, 748, 617))):
        side = box[2]-box[0]
        detail = Image.new("RGB", (side*2+gap*3, side*3+gap*4+42), bg)
        draw = ImageDraw.Draw(detail)
        for k, name in enumerate(("Original", "Scattering")):
            draw.text((gap+k*(side+gap), gap), name, font=font(21), fill=ink)
            for i in range(3):
                detail.paste(pairs[j][i][k].crop(box), (gap+k*(side+gap), 42+gap+i*(gap+side)))
        detail.save(out/f"{label}.png")

    sample = Image.new("RGB", (3*352+gap*4, 3*352+gap*4+42), bg)
    draw = ImageDraw.Draw(sample)
    for k, name in enumerate(("Original", "Strength 1.0", "Strength 0.65")):
        x = gap + k*(352+gap)
        draw.text((x, gap), name, font=font(21), fill=ink)
        for i in range(3):
            sample.paste(tuning[i][k].crop((184, 250, 536, 602)), (x, 42+gap+i*(gap+352)))
    sample.save(out/"strength.png")
