# SPDX-License-Identifier: MIT
"""Worn models: a look on the player's body. A WornLook in blocks/*.json is all a mod needs: the cook finds its files there (the "wornLooks" section, a cosmetic's or a piece of armor's look, and an armor set's
slots) and cooks each for the player's skeleton. A look written in code is not visible here, so its files are named by a "worn" step in assets/cook.json:

    { "op": "worn", "model": "models/frost-hood.glb", "attach": "Head", "lods": ["models/frost-hood_lod1.glb"], "pixelSizes": [0, 0.05], "materials": { "cloth": "frost_cloth" } }

`model` and `lods` are relative to the mod's folder, as in a block. `attach` makes a rigid model of a mesh with no skin: every vertex on that joint, the file's origin at the joint. `materials`
maps a glTF material to a game material's GUID or a MaterialBlock's name, and "*" is every material; a glTF material it leaves out becomes a block of its own ("materials": "gltf" in a model step).

A model's GUID follows from <mod>:model:<its path without the extension>, and Kiln.Blocks works out the same from the look (Items/CosmeticCompiler.cs). A second body is another file, so it has
another GUID: an item's `equipment.visualModels` names it.

Looks that wear one file in different ways (other materials, another "attach", other levels) each have a model of their own. The first
to name the file has the file's name, as every cook before gave it. The others' names end in "-look-" and a hash of what the look says
(look_key; Kiln.Blocks works out the same, Items/OwnLooks.cs, and the launcher's preview, gameart/modded_looks.rs). They are listed in
assets/cooked/looks.v1.json (LOOKS_FILE), which kiln.assets reads beside assets.json, and never in assets.json: that file is part of the
mod, the same on every machine, and an older Kiln's cook makes no such models. There such a look shows the first one's.
"""
import hashlib
import os
import re
import struct
from pathlib import Path

from kfc import modjson as J


class WornError(Exception):
    pass


LOOK_KEYS = ("attach", "bones", "lods", "pixelSizes", "materials")
LOOKS_FILE = "looks.v1.json"  # in assets/cooked: the models of looks that wear another look's file, entries as in assets.json
OWN_LOOK = re.compile(r"-look-[0-9a-f]{8}\.(bin|blob|model\.json)$")


def name_of(path):
    """What a model's GUID follows from: its path in the mod, without the extension."""
    p = Path(path).as_posix()
    return p[:p.rfind(".")] if "." in Path(p).name else p


def stem_of(path):
    """What its cooked files are called."""
    return name_of(path).replace("/", "_")


def _texts(v):
    return isinstance(v, (list, tuple)) and all(isinstance(x, str) for x in v)


def _reads(st):
    """Whether a step says its attach, materials and levels as a look can. What it says otherwise is the block's mistake, which the block loader names."""
    materials, sizes = st.get("materials"), st.get("pixelSizes")
    return isinstance(st.get("attach"), (str, type(None))) and (st.get("lods") is None or _texts(st["lods"])) \
        and (materials is None or isinstance(materials, dict) and _texts([*materials.values()])) \
        and (sizes is None or isinstance(sizes, list) and all(isinstance(x, (int, float)) and not isinstance(x, bool) and abs(x) < 1e6 for x in sizes))


def look_key(st):
    """What tells the looks of one file apart: a hash of the materials, slot and levels a look or its step says, as written. "bones" is not in it:
    a file has one skeleton. Kiln.Blocks and the launcher's preview work out the same."""
    said = ["attach", st.get("attach") or "", "lods", *(f.replace("\\", "/") for f in st.get("lods") or []),
            "pixelSizes", *(struct.pack(">f", x or 0).hex() for x in st.get("pixelSizes") or []), "materials"]
    for name, material in sorted((st.get("materials") or {}).items(), key=lambda m: m[0].encode()):
        said += [name, material]
    return hashlib.sha256("\0".join(said).encode()).hexdigest()[:8]


def _with_defaults(st, first):
    """Hash only what the look says (also all a reader has), but cook omitted fields as in the file's plain model."""
    fields = ("attach", "materials", "lods", "pixelSizes")
    if all(not st.get(k) or st[k] == first.get(k) for k in fields):
        return None
    # Recipe settings do not select a look. Preserve them when only the colour or levels change,
    # including an explicit false for shapedInPose. A rigid attachment cannot be shaped in a pose.
    extra = dict(st, look=look_key(st))
    for k in ("skeleton", "bones", "globalScale", "shapedInPose"):
        if k in first and k not in st and not (k == "shapedInPose" and st.get("attach")):
            extra[k] = first[k]
    for k in fields:
        if first.get(k) and not st.get(k):
            if k == "pixelSizes" and len(first[k]) != 1 + len(extra.get("lods") or []):
                continue  # another number of levels needs its own thresholds or the cook's defaults
            extra[k] = first[k]
    return extra


def recipe_looks(own, others):
    """Leave every explicit worn step in place, including its manifest entry and any material blocks it makes.
    The last step still writes the plain model. Earlier looks can also draw their own model on a client."""
    for _, st in own:
        _paths(st)
    if others is None:
        return
    last = {st.get("model"): (i, st) for i, st in own}
    for i, st in own:
        j, plain = last[st.get("model")]
        if i != j and _reads(st) and _reads(plain) and (extra := _with_defaults(st, plain)):
            others.append(dict(extra, where=f"assets/cook.json step {i}", first=f"assets/cook.json step {j}"))


def _files(look):
    """The file of a look, its second body and its variants. In JSON a look's fields are as C# names them, in camel case."""
    for f in (look.get("model"), look.get("female"), *(look.get("variants") or {}).values()):
        if isinstance(f, str) and f.lower().endswith((".glb", ".gltf")):
            yield f


def steps_of_look(look):
    """The worn steps a look asks for. Its lods, attach and materials are its model's; another body takes attach and materials, the rest of it has one level."""
    out = []
    for i, f in enumerate(_files(look)):
        st = {"op": "worn", "model": f, "fromBlocks": True}
        for k in LOOK_KEYS:
            if k in look and (k not in ("lods", "pixelSizes") or (i == 0 and f == look.get("model"))):
                st[k] = look[k]
        out.append(st)
    return out


def _paths(st):
    """WornLook file names always use the game's slash convention, including on a Linux cook."""
    if isinstance(st.get("model"), str):
        st["model"] = st["model"].replace("\\", "/")
    if st.get("lods") is None:
        st.pop("lods", None)
    elif _texts(st["lods"]):
        st["lods"] = [f.replace("\\", "/") for f in st["lods"]]


def _in_mod(mod_dir, f):
    """A file of the mod, there to read. One that isn't is the block's mistake, which the block loader and kiln lint name: the cook leaves it out rather than stop on it."""
    root = Path(mod_dir).resolve()
    p = (root / f).resolve()
    return p.is_relative_to(root) and p.is_file()


def _set_name(bones):
    return str(bones).rpartition(":")[2] if bones is not None else None


def _said(bones):
    return f"the bone set {bones!r}" if bones else "no \"bones\""


def steps_from_blocks(mod_dir, said=(), *, blocks=None, others=None):
    """The worn steps of every look in a mod's blocks/*.json, each file once, in file and name order. Files that aren't in the mod's folder are left out.
    said: the recipe's own worn steps, which a block's look of the same file has to agree with about "bones": a file is cooked on one skeleton.
    others: a list that takes the steps of the looks that wear a file in another way than the first look to name it: each with "look" (look_key),
    "where" it is and the "first" one. A file of the recipe's own steps has none: what the recipe says wins."""
    out, seen, apart = [], {}, set()
    recipes = {st.get("model") for st in said}
    on = {st.get("model"): (_set_name(st.get("bones")), "assets/cook.json") for st in said}
    for f, doc in J.block_documents(mod_dir) if blocks is None else blocks:
        looks = [(f"wornLooks.{n}", v) for n, v in (doc.get("wornLooks") or {}).items()]
        for section in ("cosmetics", "armor", "hair", "beards", "bodyParts"):
            looks += [(f"{section}.{n}", c["look"]) for n, c in (doc.get(section) or {}).items() if isinstance(c, dict) and isinstance(c.get("look"), dict)]
        looks += [(f"armorSets.{n}.{slot}", v) for n, st in (doc.get("armorSets") or {}).items() if isinstance(st, dict) for slot, v in st.items() if isinstance(v, dict)]
        for name, look in looks:
            if not isinstance(look, dict):
                continue
            for at, st in enumerate(steps_of_look(look)):
                _paths(st)
                if "lods" in st:
                    st["lods"] = [f for f in st["lods"] if _in_mod(mod_dir, f)]
                if not _in_mod(mod_dir, st["model"]):
                    continue
                bones, first = on.setdefault(st["model"], (_set_name(st.get("bones")), f"blocks/{f.name}"))
                if bones != _set_name(st.get("bones")):
                    raise WornError(f"{st['model']}: {first} wears it with {_said(bones)}, blocks/{f.name} with {_said(_set_name(st.get('bones')))}: "
                                    "one file is cooked on one skeleton, so give the other look a copy of the file")
                if st["model"] not in seen:
                    seen[st["model"]] = st, f"blocks/{f.name}, {name}"
                    out.append(st)
                    continue
                first, there = seen[st["model"]]
                if others is None or st["model"] in recipes or at and st["model"] == str(look.get("model")).replace("\\", "/") or not _reads(st) or not _reads(first) or not (extra := _with_defaults(st, first)):
                    continue
                key = extra["look"]
                if (st["model"], key) not in apart:
                    apart.add((st["model"], key))
                    others.append(dict(extra, where=f"blocks/{f.name}, {name}", first=there))
    return out


def _gltf_materials(path):
    from . import gltf
    doc, _ = gltf._load(path)
    return [m.get("name", f"material{i}") for i, m in enumerate(doc.get("materials", []))]


def as_model_step(st, base_dir, mod_dir):
    """A worn step as the model step it runs."""
    rel = lambda f: os.path.relpath(Path(mod_dir) / f, base_dir)  # noqa: E731
    out = {"op": "model", "gltf": rel(st["model"]), "lods": [rel(f) for f in st.get("lods", [])], "skeleton": st.get("skeleton", "@player"),
           "name": name_of(st["model"]), "stem": stem_of(st["model"]), "mode": "new"}
    for k in ("pixelSizes", "attach", "bones", "globalScale", "shapedInPose"):
        if k in st:
            out[k] = st[k]
    mapping = dict(st.get("materials") or {})
    if "*" in mapping:
        out["material"] = mapping.pop("*")
    if mapping:
        out["materialMap"] = mapping
    if "material" not in out:
        file = Path(mod_dir) / st["model"]
        if not file.exists() or any(m not in mapping for m in _gltf_materials(file)):
            out["materials"] = "gltf"
    if "look" in st:  # a model of its own beside the file's: what follows from the glTF alone (its materials' blocks) is the file's still
        out.update(look=st["look"], guidName=f"{out['name']}-look-{st['look']}", materialsStem=out["stem"], stem=f"{out['stem']}-look-{st['look']}")
    return out
