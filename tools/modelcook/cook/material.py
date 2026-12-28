# SPDX-License-Identifier: MIT
"""Materials of a model step. A model draws with a game material by GUID, with a MaterialBlock of the mod by name (the "materials" section of
blocks/*.json or blocks/generated/*.json, docs/kiln/modding/materials.md), or with blocks made here from the glTF's own materials (`"materials": "gltf"`).

kiln.vfx builds the blocks at boot from the same JSON. A model only needs a block's GUID and the flags that pick its pipeline, so they are worked out
here; tools/modelcook/tests holds this table to the builder's.
"""
import json
import math
import re
import struct
import uuid
from pathlib import Path

from kfc import modjson as J

from . import gltf

NAMESPACE = uuid.UUID("6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77")  # Kiln.Blocks' BlockIds
GUID = re.compile(r"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")
PNG_MAGIC = b"\x89PNG\r\n\x1a\n"
WRAP = 10497
# RenderMaterialFlag names by what a kind turns on
KINDS = {
    "opaque": {},
    "metal": {},
    "cutout": {"alphaTest": True},
    "foliage": {"alphaTest": True, "doubleSided": True, "translucent": 1},
    "cloth": {"doubleSided": True},
    "emissive": {},
    "dithered": {"hashed": True},
    "transparent": {},
}
# The effect a kind draws with. A transparent block is a keen::GridRfxRenderMaterial on effect Grid with no flags: of the game's model pipelines only its transparent
# pass takes that pair (docs/re/shaders.md 2). Every other kind is Pbr. kiln.vfx's builder makes the same choice (material.cpp, material_effect).
EFFECTS = {"transparent": "Grid"}


class MaterialError(Exception):
    pass


def block_guid(mod, name):
    return str(uuid.uuid5(NAMESPACE, f"{mod}:material:{name}"))


def effect_of(block):
    """keen::RenderEffectId name of the material a block builds."""
    kind = block.get("kind", "opaque")
    return EFFECTS.get(kind, "Pbr") if isinstance(kind, str) else "Pbr"


def flags_of(block):
    """keen::RenderMaterialFlag names, as the builder sets them. Those that reach a model's pipelineBits decide what it draws with.
    A transparent block has none: any flag moves its draw off the one pass that takes effect Grid."""
    if effect_of(block) != "Pbr":
        return []
    kind = KINDS.get(block.get("kind", "opaque"), {})
    alpha = block.get("alphaTest", kind.get("alphaTest", False))
    hashed = kind.get("hashed", False)
    out = []
    if alpha is not False or hashed:
        out.append("AlphaTested")
    if block.get("doubleSided", kind.get("doubleSided", False)):
        out.append("DoubleSided")
    if block.get("shadows", True) is False:
        out.append("DisableShadows")
    if block.get("dissolve", False) is not False:
        out.append("CanDissolve")
    if block.get("translucent", kind.get("translucent", 0)) > 0:
        out.append("Translucent")
    out.append("Foliage")
    if hashed:
        out.append("HashedAlpha")
    return out


def mod_id(doc, mod_dir):
    """What a block's id follows from: the recipe's "mod", or the mod's manifest."""
    if doc.get("mod"):
        return doc["mod"]
    manifest = Path(mod_dir) / "kiln.mod.json"
    if not manifest.exists():
        raise MaterialError(f"no \"mod\" in the recipe and no {manifest}: a block's id needs the mod's id")
    return J.read(manifest)["id"]


def block_files(mod_dir, gltf_files=()):
    """Match kiln.vfx read_mod: authored data first, then the SDK bake, sorted within each folder."""
    root = Path(mod_dir) / "blocks"
    for folder, planned in ((root, gltf_files), (root / "generated", ())):
        yield from J.files(folder, planned)


def _material_candidate(b):
    """Match the definition check before cook_mods reserves a name (define.cpp, parse_material).

    Only needed when claims can change a Grid pairing. The standalone model tools
    have no VFX builder. Texture reads and hook checks happen *after* name selection.
    """
    def finite_f32(x):
        if type(x) not in (int, float) or not math.isfinite(x):
            return None
        try:
            f, = struct.unpack("<f", struct.pack("<f", x))
        except OverflowError:
            return None
        return f if math.isfinite(f) else None

    def constant(x):
        return finite_f32(x) is not None

    def number(x, lo=0, hi=1, *, positive=False):
        f = finite_f32(x)
        return f is not None and lo <= f <= hi and (not positive or f > 0)

    def nonneg(x):
        f = finite_f32(x)
        return f is not None and f >= 0

    def positive_inv(x):
        f = finite_f32(x)
        return f is not None and f > 0 and finite_f32(1.0 / f) is not None

    def color(x):
        return isinstance(x, str) and re.fullmatch(r"#?(?:[a-fA-F0-9]{3}){1,2}", x)

    def path(x):
        return isinstance(x, str) and bool(x)

    def fields(obj, rules):
        return isinstance(obj, dict) and all(k == "comment" or k in rules and rules[k](v) for k, v in obj.items())

    if not isinstance(b, dict) or not isinstance(b.get("kind", "opaque"), str) or b.get("kind", "opaque") not in KINDS:
        return False
    if "was" in b and not path(b["was"]):
        return False
    if "tint" in b and not color(b["tint"]):
        return False
    common = {"kind", "was", "tint", "comment"}
    if effect_of(b) == "Grid":
        shader, constants = b.get("shader"), b.get("shaderConstants", [])
        return (b.keys() <= common | {"shader", "shaderConstants"} and path(shader) and len(shader) > 4 and shader.lower().endswith(".spv")
                and isinstance(constants, list) and len(constants) <= 16 and all(map(constant, constants)))

    if "params" in b and ("metallicRoughness" in b or "occlusion" in b):
        return False

    def flag(x):
        return isinstance(x, bool)

    def normal(x):
        return path(x) or fields(x, {"map": path, "strength": nonneg, "yDown": flag}) and "map" in x

    def emissive(x):
        if isinstance(x, str):
            return not x.startswith("#") or color(x)
        return fields(x, {"map": path, "color": color, "strength": nonneg, "exposure": constant})

    def anisotropy(x):
        return number(x) or path(x) or fields(x, {"map": path, "strength": number, "rotation": lambda r: number(r, -1e6, 1e6)})

    def dissolve(x):
        return flag(x) or fields(x, {"color": color, "width": positive_inv, "noiseTiling": nonneg, "noiseBlend": nonneg})

    return fields({k: v for k, v in b.items() if k not in common}, {
        "albedo": path, "tintMask": path, "normal": normal, "params": path, "metallicRoughness": path, "occlusion": path,
        "roughness": number, "metallic": number, "reflectance": lambda x: nonneg(x) or x == "params" and "params" in b,
        "emissive": emissive, "alphaTest": lambda x: flag(x) or number(x, positive=True),
        "doubleSided": flag, "shadows": flag, "contactShadows": flag, "frost": flag, "snow": flag, "wetness": flag,
        "vertexColor": flag, "vertexAlpha": flag, "flipBackNormals": flag, "gradient": flag, "anisotropy": anisotropy, "height": path, "translucent": nonneg, "dissolve": dissolve,
        "uvScale": lambda x: nonneg(x) or isinstance(x, list) and len(x) == 2 and all(map(nonneg, x)),
        "replaces": lambda x: "was" not in b and isinstance(x, str) and GUID.fullmatch(x),
    })


def read_blocks(mod_dir, gltf_blocks=None, *, resolve_replacement=None):
    """Every material block of a mod: {name: (block, file)}. The first parsed definition wins at boot. A name only a file has that boot passes over
    whole is {name: (why, file)}: `entry` refuses it."""
    definitions, blocks, repeated, grid_ids, passed_over = [], {}, set(), set(), {}
    gltf_blocks = gltf_blocks or {}
    for f in block_files(mod_dir, gltf_blocks):
        materials = gltf_blocks.get(f)
        version = 1
        if materials is None:
            why = None
            try:
                try:
                    doc = J.read(f, finite=True)
                except ValueError as e:  # a byte that is not UTF-8, or 1e999: Kiln.Blocks reads the file, so its other blocks work
                    doc, why = J.read(f), e
            except ValueError as e:
                raise MaterialError(f"{f}: {e}") from e
            materials = doc.get("materials") or {} if isinstance(doc, dict) else None
            if not isinstance(materials, dict):
                raise MaterialError(f"{f}: expected an object whose \"materials\" are blocks by name")
            if why:
                passed_over.update({name: (why, f) for name in materials if name not in passed_over})
                continue
            version = doc.get("format", 1)
        for name, block in materials.items():
            old = block.get("was") if isinstance(block, dict) else None
            key = old if isinstance(old, str) and old else name  # a malformed "was" asks for no id
            if isinstance(block, dict) and block.get("kind") == "transparent":
                grid_ids.add(key)
            if name in blocks:
                repeated.add(name)
            definitions.append((name, block, f, version, key))
            blocks.setdefault(name, (block, f))

    # A mesh needs the id boot serves a name under, also in a mod with no Grid: a replacement's, or that of a later
    # definition whose first one boot refuses. Admit the definitions in boot order, then look at what is left.
    first, blocks = blocks, {}
    claimed, conflicts, contested = {}, {}, set()
    for name, block, f, version, key in definitions:
        if name in blocks:
            continue
        replaces = isinstance(block, dict) and "replaces" in block
        contests = replaces and bool(grid_ids) or key in grid_ids
        if type(version) is not int or version != 1 or not re.fullmatch(r"[a-zA-Z0-9_.-]+", name) or not _material_candidate(block):
            if isinstance(block, dict) and block.get("kind") == "transparent" and block.get("replaces") is not None:
                conflicts[name] = (block, f)
            if contests:
                contested.add(name)
            continue
        identity = ("game", block["replaces"].lower()) if replaces else ("mod", key)
        if identity in claimed:
            # A name with another definition may be served under that one: only a single one is an alias.
            if replaces or name in repeated:
                if contests:
                    contested.add(name)
            elif "Grid" in (claimed[identity], effect_of(block)):
                conflicts[name] = (block, f)
            continue
        # Only a client resolving the actual mesh has the original game's material keys.
        if replaces and resolve_replacement and not resolve_replacement(name, block["replaces"]):
            if contests:
                contested.add(name)
            continue
        claimed[identity] = effect_of(block)
        blocks[name] = (block, f)
    # entry says why an incompatible replacement or either side of a live Grid alias can't be used.
    for name, conflict in conflicts.items():
        blocks.setdefault(name, conflict)
    # An ordinary block boot refuses is the author's error there, as in a mod with no Grid: it doesn't stop the cook, unless it
    # would replace a game material or a transparent block asks for its id too. A refused transparent block has no resource at all.
    for name, (block, f) in first.items():
        if name not in contested and not (isinstance(block, dict) and block.get("kind") == "transparent"):
            blocks.setdefault(name, (block, f))
    return {**passed_over, **blocks}


def entry(name, blocks, mod):
    """The RenderModelMaterial of a block by name, or None when there's no such block."""
    if name not in blocks:
        return None
    block = blocks[name][0]
    if isinstance(block, ValueError):
        raise MaterialError(f"material {name!r} in {blocks[name][1]}: {block}")
    if not isinstance(block, dict):
        raise MaterialError(f"material {name!r} in {blocks[name][1]}: expected an object, got {block!r}")
    replaces = block.get("replaces")
    if replaces is not None and effect_of(block) != "Pbr":
        raise MaterialError(f"material {name!r} in {blocks[name][1]}: a transparent material can't replace one of the game's: it draws on another effect")
    try:
        flags = flags_of(block)
    except TypeError as e:
        raise MaterialError(f"material {name!r} in {blocks[name][1]}: \"kind\" is a word and \"translucent\" a number") from e
    if isinstance(replaces, str) and GUID.fullmatch(replaces):  # boot serves it as the game's material, under that one's id and no other
        return {"material": replaces.lower(), "renderEffectId": "Pbr", "materialFlags": flags}
    identity = block.get("was") or name
    # kiln.vfx keeps just one resource per id. A mesh naming either alias could get the
    # other one's effect or hook, even when the model draws only one of them.
    for other, (value, file) in blocks.items():
        if other == name or not isinstance(value, dict) or value.get("replaces") is not None:
            continue
        if (value.get("was") or other) == identity and (effect_of(block) == "Grid" or effect_of(value) == "Grid"):
            raise MaterialError(f"material {name!r} in {blocks[name][1]} and {other!r} in {file} have the same material id: check 'was'")
    return {"material": block_guid(mod, identity), "renderEffectId": effect_of(block), "materialFlags": flags}


# ---- a glTF material -> a block ---------------------------------------------------------------------------------------------------------------
def _hex(rgb):
    """Linear glTF factors -> "#rrggbb" in sRGB."""
    def channel(v):
        v = max(0.0, min(1.0, float(v)))
        s = v * 12.92 if v <= 0.0031308 else 1.055 * v ** (1 / 2.4) - 0.055
        return int(round(s * 255))
    return "#" + "".join(f"{channel(v):02x}" for v in rgb[:3])


def _png_size(data):
    return struct.unpack(">II", data[16:24])


def _sane(name):
    return re.sub(r"[^A-Za-z0-9_.-]", "_", name)


class _Images:
    """A glTF's images as files in the mod: a PNG beside the glTF stays where it is, an embedded one is written out once."""

    def __init__(self, doc, buffers, gltf_path, mod_dir, out_rel, stem):
        self.doc, self.buffers, self.gltf_path, self.mod_dir, self.out_rel, self.stem = doc, buffers, Path(gltf_path), Path(mod_dir), out_rel, stem
        self.files = {}  # relative to the mod -> bytes to write
        self.warnings = []

    def _bytes(self, image):
        if "bufferView" in image:
            view = self.doc["bufferViews"][image["bufferView"]]
            at = view.get("byteOffset", 0)
            return bytes(self.buffers[view.get("buffer", 0)][at:at + view["byteLength"]])
        uri = image.get("uri", "")
        if uri.startswith("data:"):
            import base64
            return base64.b64decode(uri.split(",", 1)[1])
        return (self.gltf_path.parent / uri).read_bytes()

    def path(self, texture_info, where):
        """A textureInfo -> a PNG's path relative to the mod."""
        tex = self.doc["textures"][texture_info["index"]]
        if texture_info.get("texCoord", 0) != 0:
            raise MaterialError(f"{where}: uses UV set {texture_info['texCoord']}: the game's models have one")
        sampler = self.doc.get("samplers", [{}])[tex["sampler"]] if "sampler" in tex else {}
        if sampler.get("wrapS", WRAP) != WRAP or sampler.get("wrapT", WRAP) != WRAP:
            self.warnings.append(f"{where}: its sampler doesn't repeat, and a game material's always does")
        if "source" not in tex:
            raise MaterialError(f"{where}: its texture names no image")
        index = tex["source"]
        image = self.doc["images"][index]
        data = self._bytes(image)
        name = image.get("name") or Path(image.get("uri", "")).stem or f"image{index}"
        if data[:8] != PNG_MAGIC:
            raise MaterialError(f"{where}: image {name!r} is not a PNG: export PNG textures")
        w, h = _png_size(data)
        if w & (w - 1) or h & (h - 1) or min(w, h) < 4 or max(w, h) > 16384:
            raise MaterialError(f"{where}: image {name!r} is {w}x{h}: a material's textures are a power of two on both sides, 4 to 16384")
        if max(w, h) > 4096:
            self.warnings.append(
                f"{where}: image {name!r} is {w}x{h}: above 4096, the most every graphics card is promised to hold "
                f"(more VRAM, and may fail on older cards)"
            )
        uri = image.get("uri", "")
        if uri and not uri.startswith("data:"):
            full = (self.gltf_path.parent / uri).resolve()
            try:
                return full.relative_to(self.mod_dir.resolve()).as_posix()
            except ValueError:
                raise MaterialError(f"{where}: image {uri!r} is outside the mod's folder") from None
        rel = f"{self.out_rel}/{self.stem}/{_sane(name)}.png"
        self.files[rel] = data
        return rel


def _transform_scale(info, into, where, warnings):
    t = (info.get("extensions") or {}).get("KHR_texture_transform")
    if not t:
        return
    if t.get("offset", [0, 0]) != [0, 0] or t.get("rotation", 0):
        warnings.append(f"{where}: a texture offset or rotation has no place in a game material: only its scale is kept")
    if t.get("scale"):
        into.setdefault("uvScale", list(t["scale"]))


def block_from_gltf(doc, index, images, has_vertex_colors, where):
    """One entry of a glTF's "materials" as a MaterialBlock. What the game can't draw warns by name."""
    m = doc["materials"][index]
    warnings = images.warnings
    pbr = m.get("pbrMetallicRoughness") or {}
    block = {}
    factor = pbr.get("baseColorFactor", [1, 1, 1, 1])
    if pbr.get("baseColorTexture"):
        block["albedo"] = images.path(pbr["baseColorTexture"], f"{where}.baseColorTexture")
        _transform_scale(pbr["baseColorTexture"], block, f"{where}.baseColorTexture", warnings)
    if list(factor[:3]) != [1, 1, 1] or "albedo" not in block:
        block["tint"] = _hex(factor)
    if pbr.get("metallicRoughnessTexture"):
        block["metallicRoughness"] = images.path(pbr["metallicRoughnessTexture"], f"{where}.metallicRoughnessTexture")
        if pbr.get("roughnessFactor", 1) != 1:
            block["roughness"] = pbr["roughnessFactor"]
        if pbr.get("metallicFactor", 1) != 1:
            block["metallic"] = pbr["metallicFactor"]
    else:
        block["roughness"] = pbr.get("roughnessFactor", 1)
        block["metallic"] = pbr.get("metallicFactor", 1)
    if m.get("occlusionTexture"):
        block["occlusion"] = images.path(m["occlusionTexture"], f"{where}.occlusionTexture")
        if m["occlusionTexture"].get("strength", 1) != 1:
            warnings.append(f"{where}.occlusionTexture: its strength is not kept: bake it into the image")
    if m.get("normalTexture"):
        path = images.path(m["normalTexture"], f"{where}.normalTexture")
        scale = m["normalTexture"].get("scale", 1)
        block["normal"] = path if scale == 1 else {"map": path, "strength": scale}
    emissive = m.get("emissiveFactor", [0, 0, 0])
    strength = ((m.get("extensions") or {}).get("KHR_materials_emissive_strength") or {}).get("emissiveStrength", 1)
    if m.get("emissiveTexture") or any(v > 0 for v in emissive):
        e = {"color": _hex(emissive), "strength": strength}
        if m.get("emissiveTexture"):
            e["map"] = images.path(m["emissiveTexture"], f"{where}.emissiveTexture")
        block["emissive"] = e
    kind = "opaque"
    mode = m.get("alphaMode", "OPAQUE")
    if mode == "MASK":
        kind = "cutout"
        block["alphaTest"] = m.get("alphaCutoff", 0.5)
    elif mode == "BLEND":
        kind = "dithered"
        warnings.append(f"{where}: alphaMode BLEND uses dithering. For a rigid model, materialMap can name a transparent material with a surface shader.")
    elif "emissive" in block:
        kind = "emissive"
    elif block.get("metallic", 0) >= 0.5 and "metallicRoughness" not in block:
        kind = "metal"
    if kind != "opaque":
        block["kind"] = kind
    if m.get("doubleSided"):
        block["doubleSided"] = True
    if has_vertex_colors:
        block["vertexColor"] = True
    if (m.get("extensions") or {}).get("KHR_materials_unlit") is not None:
        warnings.append(f"{where}: KHR_materials_unlit has no game shader: it draws lit")
    return block


def _vertex_colored(doc, buffers):
    """Material indices whose primitives carry a COLOR_0 that isn't all white."""
    out = set()
    for mesh in doc.get("meshes", []):
        for p in mesh.get("primitives", []):
            if "COLOR_0" in p.get("attributes", {}) and p.get("material") is not None:
                if any(any(c < 0.999 for c in v[:3]) for v in gltf._accessor(doc, buffers, p["attributes"]["COLOR_0"])):
                    out.add(p["material"])
    return out


def from_gltf(gltf_path, mod_dir, stem, out_rel, *, sources=None, mapped=()):
    """Blocks for the glTF materials without an explicit transparent mapping.
    -> ({glTF material name: block name}, {block name: block}, {path relative to the mod: PNG bytes}, warnings). Names are <stem>.<material>."""
    doc, buffers = gltf._load(gltf_path, sources=sources)
    if not doc.get("materials"):
        raise MaterialError(f"{gltf_path}: it has no materials to make blocks from")
    images = _Images(doc, buffers, gltf_path, mod_dir, out_rel, stem)
    colored = _vertex_colored(doc, buffers)
    names, blocks = {}, {}
    for i, m in enumerate(doc.get("materials", [])):
        key = m.get("name", f"material{i}")
        if key in mapped:
            continue
        name = f"{_sane(stem)}.{_sane(key)}"
        blocks[name] = block_from_gltf(doc, i, images, i in colored, f"glTF material {key!r}")
        names[key] = name
    return names, blocks, images.files, images.warnings


def blocks_file(blocks, source):
    doc = {"format": 1, "comment": f"Made by tools/modelcook from {source}. Change the glTF and cook again, or copy a block to a file of your own and name it in the recipe.",
           "materials": blocks}
    return json.dumps(doc, indent=2) + "\n"
