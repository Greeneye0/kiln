# SPDX-License-Identifier: MIT
"""cook.json: how a mod's game-derived assets are made on the player's machine (docs/kiln/modding/models.md).

A mod ships its own sources (glTF, PNG, JSON) and this recipe, never game data. The cook runs locally against the
installed game. The files it writes go to `out` (default "cooked", gitignored) next to the recipe: the mod's
assets/cooked folder, or a folder in it. A recipe that names another place is refused (out_dir): assets/cooked is what
a mod never ships and what does not count as the mod (a server's and a player's cook differ there, and nowhere else).
The mod's committed assets/assets.json names the cooked files.

    {
      "format": 1,
      "tool": "modelcook",                  // the default cooker of the steps (absent: modelcook)
      "mod": "my-mod",                      // for ids that follow from names; default: the id in the nearest kiln.mod.json
      "out": "cooked",                      // relative to this file; in the mod's assets/cooked
      "game": { "side": "client", "madeOn": "1285601" },   // informational: the build the recipe was written on
      "inputs": {                           // vanilla inputs, by GUID + type (+ part): read from the installed game
        "bronze_model": { "guid": "9c38c7f0-…", "type": "keen::RenderModel" }
      },
      "steps": [
        { "op": "model", "gltf": "src/sword.gltf", "lods": ["src/sword_lod1.gltf"], "pixelSizes": [0, 0.02],
          "base": "bronze_model", "guid": "@bronze_model", "mode": "override", "name": "my_sword", "stem": "sword",
          "material": "@some_material", "materialMap": { "<glTF material name>": "<GUID, @input or a MaterialBlock's name>" } },
        { "op": "visual", "base": "bronze_visual", "model": "<GUID>", "guid": "<GUID>", "name": "Visuals_My_Sword",
          "stem": "sword_visual" },
        { "tool": "animcook", "op": "skeleton", "name": "golem", "gltf": "src/golem.glb" },
        { "op": "model", "gltf": "src/golem.glb", "skeleton": "golem", "material": "@some_material", "name": "golem" }
      ]
    }

"@id" means the GUID of input `id`. A step's `base` must be an input of the matching type. `material` and `materialMap` also take the name of a MaterialBlock in the
"materials" section of this mod's blocks/*.json. `"materials": "gltf"` makes a block of every glTF material the step doesn't otherwise map: blocks/<stem>.materials.json,
and any PNGs embedded in the glTF under <out>/materials (docs/kiln/modding/materials.md).

A model step with `skeleton` cooks a skinned model (docs/kiln/modding/models.md): `skeleton` names a `skeleton` step of this recipe, or is "@id" for one of the game's
skeletons. A step of this recipe is read directly from its glTF, so it makes no difference which tool runs first. `base` is optional when `material` or `materialMap`
says what to draw with; without `guid` such a model's GUID follows from <mod>:model:<name>, as the animation tools' ids do.

`"skeleton": "@player"` is the player's skeleton, with no input to declare. A model on it is worn: cook/worn.py has the "worn" step, and the steps a mod's blocks/*.json ask for by themselves.
A mod whose assets/cook.json runs no modelcook (cooks_models()), or that has none, still has those: looks_recipe() is the recipe they make on their own (`modelcook.py looks MODDIR`, which `kiln cook` runs), with its report in
cook-report.looks.json.

Cloth and bone chains (cook/physics.py, docs/kiln/modding/models.md#physics): the mod's assets/physics.json names them per model file (and a
body block's "cloth" and "chains" its model's), and the model step of that file writes them. They need the cook features modelcook.cloth and modelcook.chains2 (cook/features.py), on since 0.2.0-dev.31; while a release holds one,
`"experimental": ["modelcook.cloth", "modelcook.chains2"]` turns it on for this mod, with one warning line. A model with physics whose
feature is off, and physics for a model no step cooks, are refused by name.

A step may name its own cooker with `"tool"` (default: the file's `tool`), so one recipe can cook models and sounds:
`{ "tool": "soundcook", "op": "sound", ... }` is run by tools/soundcook. modelcook runs only its own steps (a step's
index stays its position in `steps`) and leaves the others to their tool (`modelcook.py recipe` starts them unless
`--no-dispatch`). Each tool writes its own report: `cook-report.json` for the file's default tool,
`cook-report.<tool>.json` for the others.

The runner writes `<out>/cook-report.json`, so a launcher can decide when to cook again. It records:
- the recipe's sha256;
- the game's .kfc version and exe sha256;
- each input's sha256 and type layout hash;
- every output's sha256.

Cook again when any of them differs, or when an output is missing.

On a dedicated server's files (`enshrouded_server.kfc`) the model steps (and worn and placed looks, which are model steps) are
skipped: a server has no RenderModel, and only a game client draws one (docs/kiln/modding/models.md, "On a dedicated server").
Of a model a body of the mod can have, a server's cook still writes <stem>.model.json (steps.server_side): Kiln.Blocks defines a
creature from it on both sides. An input of a type a server's files never hold (CLIENT_ONLY_TYPES) is then not read; any other
input still has to be there.
Everything else runs as on a client: a visual template is served on both sides, and the material blocks a step makes from its
glTF are blocks every machine reads. The manifest is the same file on both sides: a skipped step's entries are the ones a client's
cook writes (they follow from the step, steps.model_entries), so a server's cook finds the shipped assets.json complete and leaves
it alone, and writes the same entries a client would into a manifest that lacks them. kiln.assets on a server skips a model's
entries by what they are (assets.cpp, load_manifest). The cook of 0.2.0-dev.26 marked them "side": "client" in the server's copy
instead, which made that copy another file than the players'; a cook with update_manifest takes such a mark out again.

Model steps that make the same render data (the same glTF files, skeleton and "attach": looks of one mesh) name one .blob file in
assets.json and it is written once (cook/shared.py). A manifest that names a copy per model stays as it is, and a player's or a server's
copy of a mod is never changed to share.

Outside assets/cooked a cook writes only what follows from the mod's own files, the same bytes on every machine, and only when
they differ: the entries in assets/assets.json (update_manifest) and the material blocks made from a glTF
(blocks/<stem>.materials.json). A mod that ships them cooked once is not changed by a cook anywhere.
"""
import json
import math
import os
from dataclasses import replace
from pathlib import Path

from kfc import modjson as J
from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.archive import ResourceKey

from . import boneclip as BC, boneset as BS, cache as CA, cookpaths as CP, features as FT, material as MB, physics as PH, pool, reuse as RU, shared as SH, steps as S, worn as W
from . import native, region as RG
from .gltf import external_buffers

OPS = ("model", "visual", "worn", "region", "boneSet", "boneClip")
TOOL = "modelcook"
MATERIAL_SELECTION_VERSION = 6  # Older models could retain an id boot doesn't serve: an unadmitted definition's, or a replacement's own.
HIERARCHY = "keen::ModelHierarchyResource"
KNOWN_TOOLS = ("modelcook", "soundcook", "animcook")


SERVER_KFC = "enshrouded_server.kfc"
# Types a dedicated server's files never hold: what only a game client draws (none of them is in enshrouded_server.kfc, svn 1287369)
CLIENT_ONLY_TYPES = ("keen::RenderModel", "keen::RenderMaterialResource", "keen::RenderTextureResource", "keen::UiTextureResource")
CLIENT_ONLY_OPS = ("model",)  # a worn look and a placed thing are model steps too; a region step (of a client's game files too) is skipped by itself
SKIPPED = "skipped on a dedicated server: only a game client draws it"
COOKED = ("assets", "cooked")  # where every cook writes, from the mod's folder


class RecipeError(Exception):
    pass


def side_of(k):
    """'server' for a dedicated server's game files (enshrouded_server.kfc), else 'client'."""
    return "server" if k is not None and Path(k.path).name.lower() == SERVER_KFC else "client"


def _stem_of(st):
    """The file stem a model step writes (steps.model: stem, else name, else the glTF's)."""
    return st.get("stem") or st.get("name") or Path(st["gltf"]).stem


def _may_be_a_body(st):
    """A model step a body of the mod can have, which Kiln.Blocks defines on a dedicated server too: one on a skeleton of the mod's own, or on one of the
    game's ("@input"). Not on the player's: those are worn looks, as is a piece attached to a joint of a game skeleton."""
    skeleton = st.get("skeleton")
    return st.get("op") == "model" and isinstance(skeleton, str) and skeleton != "@player" and not (skeleton.startswith("@") and st.get("attach") is not None)


def _resolve(ref, inputs):
    if isinstance(ref, str) and ref.startswith("@"):
        if ref[1:] not in inputs:
            raise RecipeError(f"{ref}: no such input")
        return inputs[ref[1:]]["guid"]
    return ref


LOOKS_REPORT = "cook-report.looks.json"


def looks_recipe(mod_dir, mod=None):
    """The recipe of a mod with looks in blocks/*.json and no assets/cook.json of modelcook's: (where it would be, its document)."""
    doc = {"format": 1, "tool": TOOL, "out": "cooked", "steps": [], "looks": True}
    if mod:
        doc["mod"] = mod
    return Path(mod_dir) / "assets" / "cook.json", doc


def out_dir(path, doc, default="cooked"):
    """Where a recipe's cook writes: its "out", relative to the recipe. It is the mod's assets/cooked folder or a folder in it, by its spelling and
    with no link on the way (cookpaths), or the recipe is refused. The cook asks this (run, needs_cook and the command), not load: load reads a
    recipe's shape wherever the file lies, as kiln lint does."""
    try:
        return CP.out_dir(path, doc.get("out", default), default)
    except CP.Refused as e:
        raise RecipeError(f"{path}: {e}") from e


def _checked(path, check, *a):
    """A cookpaths check as a RecipeError."""
    try:
        return check(path, *a)
    except CP.Refused as e:
        raise RecipeError(f"{path}: {e}") from e


def _recipe_bytes(path, given=None):
    """What a report's recipe_sha256 is of: the file, or the document a recipe was made from."""
    return json.dumps(given, sort_keys=True).encode() if given is not None else Path(path).read_bytes()


def _check_bounds(i, b):
    def point(v):
        return isinstance(v, list) and len(v) == 3 and all(not isinstance(x, bool) and isinstance(x, (int, float)) and math.isfinite(x) for x in v)
    if not (isinstance(b, dict) and set(b) == {"min", "max"} and point(b["min"]) and point(b["max"]) and all(a <= z for a, z in zip(b["min"], b["max"]))):
        raise RecipeError(f'step {i} (model): bounds {b!r}: {{"min": [x, y, z], "max": [x, y, z]}} in metres, in the glTF file\'s axes, min not above max')


def _check_shaped(i, st):
    if not isinstance(st["shapedInPose"], bool):
        raise RecipeError(f"step {i} ({st['op']}): shapedInPose {st['shapedInPose']!r}: true (the model was shaped in the pose its file is bound in) or false")
    if st["shapedInPose"] and (st.get("attach") is not None or (st["op"] == "model" and not (st.get("skeleton") or st.get("bones")))):
        raise RecipeError(f"step {i} ({st['op']}): {S.SHAPED_NEEDS}")


def load(path, given=None, *, extra_looks=True):
    """A recipe: the file at `path`, or `given` as if it were there."""
    p = Path(path)
    try:
        doc = json.loads(json.dumps(given)) if given is not None else json.loads(p.read_text())
    except (OSError, ValueError) as e:  # not there, a comment, a byte order mark: said as soundcook and animcook say it
        raise RecipeError(f"{p}: {e}") from e
    if doc.get("format") != 1:
        raise RecipeError(f"{p}: format {doc.get('format')!r}, expected 1")
    if doc.get("tool", TOOL) not in KNOWN_TOOLS:
        raise RecipeError(f"{p}: tool {doc.get('tool')!r} (known: {', '.join(KNOWN_TOOLS)})")
    try:
        FT.experimental(doc, str(p))
    except FT.FeatureError as e:
        raise RecipeError(str(e)) from e
    for i, st in enumerate(doc.get("steps", [])):
        tool = tool_of(doc, st)
        if tool not in KNOWN_TOOLS:
            raise RecipeError(f"step {i}: tool {tool!r} (known: {', '.join(KNOWN_TOOLS)})")
        if tool == TOOL and st.get("op") not in OPS:
            raise RecipeError(f"step {i}: op {st.get('op')!r} (known: {', '.join(OPS)})")
        if tool == TOOL and st.get("op") == "region":
            _check_region(p, i, st)
        if tool == TOOL and st.get("op") in ("model", "worn") and "shapedInPose" in st:
            _check_shaped(i, st)
        if tool == TOOL and st.get("op") == "worn":
            st.pop("look", None)  # only the planner can mark a step as an extra look
            if "model" not in st:
                raise RecipeError(f"step {i} (worn): model missing: the glTF file, relative to the mod's folder")
        if tool == TOOL and st.get("op") == "model":
            st.pop("guidName", None)  # reserved for the planner's worn steps
            if "gltf" not in st:
                raise RecipeError(f"step {i} (model): gltf missing")
            if not any(x in st for x in ("base", "material", "materialMap", "materials")):
                raise RecipeError(f"step {i} (model): base, material or materialMap missing, or \"materials\": \"gltf\": nothing says what to draw it with")
            if st.get("materials", "gltf") != "gltf":
                raise RecipeError(f"step {i} (model): materials {st['materials']!r}: the only value is \"gltf\"")
            gs = st.get("globalScale")
            if gs is not None and (isinstance(gs, bool) or not isinstance(gs, (int, float)) or not math.isfinite(gs) or gs <= 0):
                raise RecipeError(f"step {i} (model): globalScale {gs!r}: a number above 0 (1 is the game's own size)")
            if "bounds" in st:
                _check_bounds(i, st["bounds"])
        if tool == TOOL and st.get("op") == "boneSet" and not all(isinstance(st.get(x), str) and st[x] for x in ("name", "model")):
            raise RecipeError(f"step {i} (boneSet): name and model, the glTF file relative to the mod's folder")
        if tool == TOOL and st.get("op") == "boneClip" and not all(isinstance(st.get(x), str) and st[x] for x in ("name", "gltf")):
            raise RecipeError(f"step {i} (boneClip): name and gltf, the file relative to the mod's folder")
    # what the mod's blocks ask for; a step of the recipe that names the same file says more, and wins
    own_worn = [st for st in doc.get("steps", []) if st.get("op") == "worn"]
    from . import placed as PL
    mod_dir = _mod_dir(p)
    blocks = []

    def read_blocks():
        # Let the first reader see each file before opening the next, so the same error wins.
        # Keep only the sections the other model steps read, and only for this load.
        sections = ("boneSets", "boneClips", RG.SECTION, "looks", *PL.SECTIONS)
        for f, block in J.block_documents(mod_dir):
            yield f, block
            rest = {k: block[k] for k in sections if k in block}
            if rest:
                blocks.append((f, rest))

    others = [] if extra_looks else None
    W.recipe_looks([(i, st) for i, st in own_steps(doc) if st.get("op") == "worn"], others)
    named = {st.get("model") for st in own_worn}
    try:
        looks = W.steps_from_blocks(mod_dir, own_worn, blocks=read_blocks(), others=others)
    except W.WornError as e:
        raise RecipeError(str(e)) from e
    sets = {st.get("name") for st in doc.get("steps", []) if st.get("op") == "boneSet" and tool_of(doc, st) == TOOL}
    clips = {st.get("name") for st in doc.get("steps", []) if st.get("op") == "boneClip" and tool_of(doc, st) == TOOL}
    # (modelcook's whatever the file's own tool is: without the name a recipe of animcook's or soundcook's would give them to that tool, which has no such step)
    doc["steps"] = doc.get("steps", []) + [dict(st, tool=TOOL) for st in looks if st["model"] not in named] \
        + [dict(st, tool=TOOL) for st in BS.steps_from_blocks(mod_dir, blocks=blocks) if st["name"] not in sets] \
        + [dict(st, tool=TOOL) for st in BC.steps_from_blocks(mod_dir, blocks=blocks) if st["name"] not in clips]
    # the models of placed things the blocks show; a model step of the recipe for the same file says more, and wins
    gltfs = {(p.parent / st["gltf"]).resolve() for st in doc["steps"] if st.get("op") == "model" and "gltf" in st}
    doc["steps"] += [st for st in PL.steps_from_blocks(mod_dir, p.parent, blocks=blocks) if (p.parent / st["gltf"]).resolve() not in gltfs]
    # the regions of the body the blocks hide (cook/region.py); a region step of the recipe of the same name says more, and wins
    regions = {st.get("name") for st in doc["steps"] if st.get("op") == "region"}
    doc["steps"] += [st for st in RG.steps_from_blocks(mod_dir, _left_out(), blocks=blocks) if st["name"] not in regions]
    blocks.clear()
    doc = _creature_blocks(doc, p)
    if others:  # last, so every other step keeps its number: a report of a cook that did not make these is of the same steps but for them
        doc["steps"] = doc["steps"] + [dict(st, tool=TOOL) for st in others]
    return doc


def _creature_blocks(doc, p):
    """The bodies and animations of the mod's blocks/*.json (tools/animcook/anicook/blocks.py): their model steps, and the skeleton steps those bind to."""
    try:
        from anicook import blocks as AB
    except ImportError:
        return doc
    try:
        return AB.add_to(doc, p)
    except AB.BlocksError as e:
        raise RecipeError(str(e)) from e


def _check_region(p, i, st):
    """A region step the recipe itself has: a name, what it hides, and (cook/region.py) numbers and files that read. A block's is read when it is cooked, so that
    a player's cook can go on without it."""
    if not isinstance(st.get("name"), str) or not st["name"]:
        raise RecipeError(f"step {i} (region): name missing: what messages call the region")
    if "of" not in st or not any(x in st for x in ("volumes", "model", "bone")):
        raise RecipeError(f"step {i} (region): \"of\" (the body slot) and one of \"volumes\", \"model\" or \"bone\" say which part of the body it is")
    try:
        RG.parse(st, _mod_dir(p), f"step {i} (region)")
    except RG.RegionError as e:
        raise RecipeError(str(e)) from e


def _left_out():
    """{(kind, name)} of the blocks this cook goes on without (tools/animcook/anicook/blocks.py `leaving_out`)."""
    try:
        from anicook import blocks as AB
    except ImportError:
        return {}
    return AB.left_out()


def _blame(AB, doc, st):
    """The blocks a step of the plan was made from, so a player's cook can go on without them."""
    if st.get("op") == "region":
        return [(RG.SECTION, st.get("name"))] if st.get("fromBlocks") else []
    return AB.blame(doc, st) if AB is not None else []


def tool_of(doc, st):
    """The cooker of a step: its own "tool", else the file's, else modelcook."""
    return st.get("tool", doc.get("tool", TOOL))


def own_steps(doc):
    """(index, step) of the steps modelcook runs."""
    return [(i, st) for i, st in enumerate(doc.get("steps", [])) if tool_of(doc, st) == TOOL]


def other_tools(doc):
    return sorted({tool_of(doc, st) for st in doc.get("steps", [])} - {TOOL})


def _refs(v, out):
    if isinstance(v, str) and v.startswith("@"):
        out.add(v[1:])
    elif isinstance(v, list):
        for x in v:
            _refs(x, out)
    elif isinstance(v, dict):
        for x in v.values():
            _refs(x, out)
    return out


def cooks_models(path):
    """Whether the cook of the recipe at `path` runs modelcook, which then makes every model the mod's blocks name beside the recipe's own steps (load):
    a recipe of modelcook's, or one whose own tool hands steps over. animcook sees the bodies of the blocks (its load), soundcook the file's steps only."""
    p = Path(path)
    try:
        doc = json.loads(p.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        return False
    except (OSError, ValueError) as e:
        raise RecipeError(f"{p}: {e}") from e
    if doc.get("tool", TOOL) == TOOL:
        return True
    if doc["tool"] == "animcook":
        doc = _creature_blocks(doc, p)
    return bool(own_steps(doc))


def _foreign_inputs(doc):
    """Inputs named ("@id" or "base") only by other tools' steps."""
    mine, theirs = set(), set()
    for st in doc.get("steps", []):
        s = mine if tool_of(doc, st) == TOOL else theirs
        _refs(st, s)
        if isinstance(st.get("base"), str):
            s.add(st["base"])
    return theirs - mine


def report_name(doc):
    if doc.get("looks"):
        return LOOKS_REPORT
    return "cook-report.json" if doc.get("tool", TOOL) == TOOL else f"cook-report.{TOOL}.json"


def _check_grid_owner(doc, mod_dir, steps):
    # A recipe can supply an id without a manifest. Once installed, kiln.vfx always
    # takes the owner from kiln.mod.json. A conflicting override would name a different
    # resource, possibly a Pbr of another mod, with the Grid vertex format.
    if not doc.get("mod") or not any(step.get("usesGridBlock") for step in steps):
        return
    if not (mod_dir / "kiln.mod.json").is_file():
        return
    owner = MB.mod_id({}, mod_dir)
    if doc["mod"] != owner:
        raise RecipeError(f'transparent material: recipe mod {doc["mod"]!r} must match kiln.mod.json id {owner!r}')


def needs_cook(path, given=None):
    """True when the outputs are missing or the report does not match this recipe (no game access needed)."""
    p = Path(path)
    # Older client reports know only the plain steps. Existing sources and outputs (including any extras)
    # are still checked below. Changes to the looks themselves change their blocks file or recipe.
    doc = load(p, given, extra_looks=False)
    out_dir(p, doc)
    if not own_steps(doc):
        return False
    rep = CP.fs_path(p.parent / doc.get("out", "cooked") / report_name(doc))
    if not rep.exists():
        return True
    try:
        r = json.loads(rep.read_text())
    except (OSError, ValueError):
        return True
    if not isinstance(r, dict) or r.get("recipe_sha256") != S.sha256(_recipe_bytes(p, given)) or not r.get("ok"):
        return True
    if _legacy_server_report(r):
        # a server's cook of 0.2.0-dev.26: it marked the models' entries in assets.json, which made the server's copy another mod than the
        # players'. This cook takes the marks out
        return True
    if r.get("game", {}).get("side") == "server":
        # a server's cook before 0.2.0-dev.33.28 wrote no side file of the models it skips, and no creature on one of them could be defined there
        said = {s.get("step"): s for s in r.get("steps", [])}
        if any(_may_be_a_body(st) and "sidecar" not in said.get(i, {}) for i, st in own_steps(doc)):
            return True
    # A new file can take precedence over a previous block and change the vertex format
    # even if every recorded source still matches. A glTF's own blocks are outputs.
    raw_sources = r.get("sources", {})
    raw_made = r.get("materialOutputs", {})
    if not isinstance(raw_sources, dict) or not isinstance(raw_made, dict):
        return True
    sources = _names(raw_sources, p.parent)
    made = _names(raw_made, p.parent)
    # The mod id participates in every named material GUID, even when the recipe
    # supplies an explicit model GUID and every block still has the same bytes.
    if "materialMod" in r or any(st["op"] == "model" and _names_blocks(st) for _, st in own_steps(doc)):
        try:
            mod_dir = _mod_dir(p)
            if r.get("materialSelectionVersion") != MATERIAL_SELECTION_VERSION or r.get("materialMod") != MB.mod_id(doc, mod_dir):
                return True
            _check_grid_owner(doc, mod_dir, r.get("steps", []))
        except (RecipeError, MB.MaterialError, KeyError, ValueError):
            return True
    # a step that report knows nothing of: a worn look of the blocks in a recipe of another tool's, which its cook left to the looks run before
    if {i for i, _ in own_steps(doc)} - {st.get("step") for st in r.get("steps", [])}:
        return True
    # Any newly added source (assets/physics.json, blocks/*.json, material blocks, a glTF's .bin) that was absent during the last cook.
    if any(f not in sources and f not in made for f in sources_of(doc, p)):
        return True
    try:
        from anicook import blocks as AB
    except ImportError:
        AB = None
    if AB is not None:
        try:
            mod_dir = _mod_dir(p)
            if AB.npc_bodies(mod_dir) and not CP.fs_path(mod_dir / "assets/cooked/npc-bodies.v1.json").is_file():
                return True
        except AB.BlocksError:
            return True
    if any(not CP.matches(p.parent / f, h) for f, h in made.items()):
        return True
    for src, h in sources.items():
        f = p.parent / src
        if not f.exists() or CP.file_sha256(f) != h:
            return True
    return any(not CP.matches(p.parent / o["file"], o["sha256"]) for o in r.get("outputs", []))


def _skeleton_step(doc, name):
    for _, st in enumerate(doc.get("steps", [])):
        if tool_of(doc, st) == "animcook" and st.get("op") == "skeleton" and st.get("name") == name:
            return st
    return None


def _target(doc, st, inputs, k, t, base_dir, path, sources=None):
    """What a model step binds to: a skin.Target, or None for a rigid model."""
    ref = st.get("skeleton")
    if ref is None:
        return None
    if ref == "@player" and "player" not in inputs:
        return S.game_target(k, t, S.PLAYER_SKELETON)
    if ref.startswith("@"):
        guid = _resolve(ref, inputs)
        if inputs[ref[1:]]["type"] != HIERARCHY:
            raise RecipeError(f"skeleton {ref} is a {inputs[ref[1:]]['type']}, needs {HIERARCHY}")
        return S.game_target(k, t, guid)
    sk_step = _skeleton_step(doc, ref)
    if sk_step is None:
        raise RecipeError(f"skeleton {ref!r}: no skeleton step of that name in this recipe, and not an @input")
    from anicook import recipe as anim_recipe, skeleton as K
    from anicook.gltfdoc import Doc
    from anicook.graphgen import derive
    try:
        sk = K.from_gltf(Doc(base_dir / sk_step["gltf"], sources=sources), skin=sk_step.get("skin"), root=sk_step.get("root"))
    except K.SkeletonError as e:
        raise RecipeError(f"skeleton {ref}: {e}") from e
    return S.SK.Target.from_skeleton(sk, sk_step.get("guid") or derive(anim_recipe.mod_id(doc, path), "skeleton", ref))


def _model_guid(doc, st, inputs, path):
    g = _resolve(st.get("guid"), inputs)
    if g or (st.get("base") is not None and st.get("mode") != "new"):
        return g
    from anicook import recipe as anim_recipe
    from anicook.graphgen import derive
    return derive(anim_recipe.mod_id(doc, path), "model", st.get("guidName") or st.get("name") or st.get("stem") or Path(st["gltf"]).stem)


def _mod_dir(path):
    """The folder of the mod a recipe belongs to: the nearest kiln.mod.json above it, or the recipe's parent's parent, as mods/<x>/assets/cook.json is."""
    p = Path(path).resolve()
    for d in p.parents:
        if (d / "kiln.mod.json").exists():
            return d
    return p.parent.parent


PHYSICS = ("assets", "physics.json")  # the mod's physics, from its folder


def physics_of(path, doc=None):
    """The physics of the mod a recipe belongs to as one tree (cook/physics.py): its assets/physics.json and the cloth and chains of its body
    blocks (the recipe's "blocksPhysics", tools/animcook/anicook/blocks.py). A model both name is refused."""
    parts = []
    f = _mod_dir(path).joinpath(*PHYSICS)
    try:
        if f.is_file():
            parts.append(PH.load(f, "/".join(PHYSICS)))
        for x in (doc or {}).get("blocksPhysics", []):
            parts.append(PH.Physics({x["model"]: PH.parse_model(x["model"], x["physics"], x["from"].split(":")[0], x["from"])}))
        return PH.merge(*parts)
    except PH.PhysicsError as e:
        raise RecipeError(str(e)) from e


def _animated(doc, st, base_dir):
    """{joint name: [where]} of what the recipe's clips (its own and its blocks') animate on a model step's skeleton: no bone chain may swing them."""
    from anicook import clips as AC
    out = {}
    for cst in doc.get("steps", []):
        if tool_of(doc, cst) != "animcook" or cst.get("op") != "clips" or cst.get("skeleton") != st.get("skeleton") or not cst.get("gltf"):
            continue
        names = [e.get("animation") for e in (cst.get("clips") or {}).values() if isinstance(e, dict) and e.get("animation")]
        rt = cst.get("retarget")
        try:
            moved = AC.animated_joints(Path(base_dir) / cst["gltf"], names or None, rt.get("map") if isinstance(rt, dict) else None)
        except (OSError, ValueError, KeyError, IndexError, TypeError, AttributeError, RecursionError) as e:  # a glTF that does not read
            detail = str(e) if isinstance(e, (OSError, ValueError)) else f"not a glTF its reader can read ({type(e).__name__}: {e})"
            raise RecipeError(f"clips {cst['gltf']}: {detail}") from e
        for joint, anims in moved.items():
            out.setdefault(joint, []).extend(f"clip {a!r} of {cst['gltf']}" for a in anims)
    return out


def _chain_mod(doc, path, mp):
    """The mod id a model's chain GUIDs follow from (as the animation tools' ids do), for a model with chains."""
    if mp is None or not mp.chains:
        return None
    from anicook import recipe as anim_recipe
    try:
        return anim_recipe.mod_id(doc, path)
    except anim_recipe.RecipeError as e:
        raise RecipeError(f"{mp.where}.chains: {e}") from e


def model_key(base_dir, gltf, mod_dir):
    """A model step's glTF as physics.json names it: its path in the mod's folder."""
    return Path(os.path.relpath((Path(base_dir) / gltf).resolve(), Path(mod_dir).resolve())).as_posix()


def own_material_guids(path):
    """The GUIDs of the MaterialBlocks of the mod a cooked file belongs to."""
    mod_dir = _mod_dir(path)
    try:
        mod = MB.mod_id({}, mod_dir)
        return {MB.block_guid(mod, b.get("was") or n) for n, (b, _) in MB.read_blocks(mod_dir).items()}
    except MB.MaterialError:
        return set()


def _names_blocks(st):
    """Whether a step may name MaterialBlocks."""
    if st.get("materials") == "gltf":
        return True
    values = [st.get("material")] + list(st.get("materialMap", {}).values())
    return any(isinstance(v, str) and not v.startswith("@") and not MB.GUID.match(v) for v in values)


def _rel(f, base):
    """A file's name in the report: relative to the recipe, with "/" on Windows too, so the report of one system reads on the other."""
    return Path(os.path.relpath(f, base)).as_posix()


def _name(f, base):
    """A file's name as _rel gives it. A recipe written on Windows may say "src\\a.glb", and the steps the blocks ask for do so there; elsewhere
    that is only changed when no file has this very name."""
    return f.replace("\\", "/") if "\\" in f and (os.sep == "\\" or not (base / f).exists()) else f


def _names(files, base):
    """A report's {file: hash} with the names _rel gives. A cook on Windows before 0.2.0-dev.33.30 wrote "..\\blocks\\a.json"."""
    return {_name(f, base): h for f, h in files.items()}


def _material_files(doc, path):
    """The mod's blocks files, when a step is made from them: a worn look, a bone set or clip, or a model that names a material block."""
    if path is None or not any(st["op"] in ("worn", "boneSet", "boneClip") or (st["op"] == "model" and _names_blocks(st)) for _, st in own_steps(doc)):
        return []
    base = Path(path).resolve().parent
    return [_rel(f, base) for f in MB.block_files(_mod_dir(path))]


def sources_of(doc, path=None):
    """The files a cook of this recipe's own steps reads, relative to the recipe: a change in one means a new cook."""
    out = set(doc.get("blocksSources", []))
    out.update(_material_files(doc, path))
    for _, st in own_steps(doc):
        if st.get("op") in ("worn", "boneSet", "boneClip") and path is not None:
            mod_dir = _mod_dir(path)
            base = Path(path).resolve().parent
            for f in [st["gltf" if st["op"] == "boneClip" else "model"], *st.get("lods", [])]:
                out.add(_rel(mod_dir / f, base))
            continue
        if st.get("op") == "region" and path is not None:
            mod_dir = _mod_dir(path)
            base = Path(path).resolve().parent
            if isinstance(st.get("model"), str) and (mod_dir / st["model"]).is_file():
                out.add(_rel(mod_dir / st["model"], base))
            if st.get("fromBlocks"):
                for f in sorted((mod_dir / "blocks").glob("*.json")):
                    out.add(_rel(f, base))
            continue
        if st.get("op") != "model":
            continue
        out.add(st["gltf"])
        out.update(st.get("lods", []))
        sk = _skeleton_step(doc, st.get("skeleton"))
        if sk:
            out.add(sk["gltf"])
    if path is not None and own_steps(doc):
        ph = _mod_dir(path).joinpath(*PHYSICS)
        if ph.is_file():
            out.add(_rel(ph, Path(path).resolve().parent))
    if path is not None:
        base = Path(path).resolve().parent
        for f in [f for f in out if f.lower().endswith((".gltf", ".glb"))]:
            out.update(external_buffers(base, f))
        out = {_name(f, base) for f in out}  # as needs_cook reads them out of a report: another spelling would be a new file at every start
    return sorted(out)


def _legacy_server_report(r):
    """Whether a cook report is the evidence that a cook marked the manifest: the report of a server's cook of 0.2.0-dev.26 (a server's report
    without the "marked" list this version writes), or a later report that found those marks and could not take them out (no update_manifest)."""
    man = (r or {}).get("manifest") or {}
    return ((r or {}).get("game") or {}).get("side") == "server" and ("marked" not in man or man.get("legacyMarks") is True)


def _is_marked(have, cooked):
    """Whether a manifest entry is a cooked model entry with nothing but "side": "client" added."""
    return (cooked is not None and have.get("side") == "client" and "side" not in cooked
            and (cooked["kind"] == "blob" or cooked.get("type") in CLIENT_ONLY_TYPES) and {k: v for k, v in have.items() if k != "side"} == cooked)


def _why_not(st, inputs, mod_dir, pictures, mod_files, defaults, sidecars):
    """Why the model of an extra look can't be made, as far as its step says; None when it can."""
    try:
        for ref in (st.get("material"), *st.get("materialMap", {}).values()):
            _resolve(ref, inputs)
        if st.get("materials") == "gltf":
            stem = st["materialsStem"]
            key = st["gltf"], stem
            rel = f"blocks/{stem}.materials.json"
            if key not in defaults:
                names, _, made, warnings = S.gltf_blocks(str(mod_dir / st["file"]), mod_dir, stem, pictures, sources=sidecars)
                defaults[key] = names, warnings, made[rel]
            expected = defaults[key][2]
            f = CP.fs_path(mod_dir / rel)
            if mod_files.get(rel) != expected and not (f.is_file() and f.read_bytes() == expected):
                return f"it draws with the glTF's own materials, which are in {rel}, and this look cannot add that file to the mod: map every material or give a default with '*'"
    except (RecipeError, S.StepError, ValueError, KeyError, IndexError, TypeError) as e:
        return str(e) if isinstance(e, (RecipeError, S.StepError)) else f"its glTF's materials do not read ({type(e).__name__}: {e})"
    return None


def _left_out_look(step, why):
    """The report of an extra look whose model is not made."""
    st = step["own"]
    return {"op": "model", "step": step["i"], "name": st["stem"], "ok": True, "skipped": f"its look shows what {st['first']} shows", "warnings": [
        f"{st['where']}: its look wears {st['file']} as {st['first']} does, with materials, a slot or levels of its own, and no model of its own could be made of it, so it shows the other's: {why}"]}


def _share_own_looks(own, looks, files):
    """The entries of the looks' own models: one whose mesh another model of this cook has names that one's .blob file, and its own copy goes from
    `files`. own: [(entries, report)] of the steps; looks: the ordinary models, placed (cook/shared.py)."""
    # Repeated steps for one file overwrite the same blob. Compare only the bytes that will ship.
    have = [(files[m.blob], m.blob) for m in looks if m.blob in files]
    out = []
    for (blob, resource), report in own:
        name, data = blob["file"], files[blob["file"]]
        shared = next((b for d, b in have if d is data or d == data), None)
        if shared is None:
            have.append((data, name))
        else:
            del files[name]
            report["sharedBlob"] = name = shared
        out.append(dict(resource, sha256=S.sha256(files[resource["file"]]), patch=[dict(resource["patch"][0], blob=name)]))
    return out


def _own_look_file(rel):
    """Whether an output's name is one of a look's own model, or of their list."""
    return bool(W.OWN_LOOK.search(rel)) or rel.rpartition("/")[2] == W.LOOKS_FILE


def _made_here(path, mod_dir, mod_files):
    """A blocks file this cook just wrote is an output, not a source."""
    try:
        return Path(path).resolve().relative_to(mod_dir).as_posix() in mod_files
    except ValueError:
        return False


def _json_list(file, key):
    """The objects of a list in a JSON file a cook wrote before; none when it is not there or does not read."""
    try:
        return [x for x in json.loads(CP.fs_path(file).read_text())[key] if isinstance(x, dict)]
    except (OSError, ValueError, KeyError, TypeError):
        return []


def _mesh_bytes(jobs, python_files=None):
    """{glTF file the model steps read: the bytes of numbers in it}, wherever they are kept (in it, or in a .bin beside it), without its pictures: what
    says whether helpers are worth starting, and how much memory one needs."""
    sizes, numbers = {"SCALAR": 1, "VEC2": 2, "VEC3": 3, "VEC4": 4, "MAT4": 16}, {5120: 1, 5121: 1, 5122: 2, 5123: 2}
    out = {}
    for f in dict.fromkeys(f for args, _, _ in jobs for f in args[0]):
        try:
            size = os.path.getsize(f)
            with open(f, "rb") as r:
                head = r.read(20)
                if head[:4] != b"glTF" and size > 8 << 20:  # its numbers are written out in it: not worth reading twice
                    out[f] = size
                    continue
                doc = json.loads(r.read(int.from_bytes(head[12:16], "little")) if head[:4] == b"glTF" else head + r.read())
            out[f] = sum(a["count"] * sizes.get(a["type"], 1) * numbers.get(a["componentType"], 4) for a in doc.get("accessors", []))
            if python_files is not None and native.needs_python(doc):
                python_files.add(f)
        except Exception:  # not there, or no glTF: the step that reads it says so
            out[f] = 0
    return out


def _bone_sets(doc, p, mod_dir, k, t):
    """The bone sets of the recipe's "boneSet" steps (cook/boneset.py), read before any model is cooked on one: {name: OwnSet}, and the player's
    skeleton they hang on, which "boneClip" steps need too."""
    steps = [(i, st) for i, st in own_steps(doc) if st["op"] == "boneSet"]
    if not steps and not any(st["op"] == "boneClip" for _, st in own_steps(doc)):
        return {}, None
    from anicook import recipe as anim_recipe
    try:
        mod = anim_recipe.mod_id(doc, p)
        player = S.player_target(k, t)
    except (anim_recipe.RecipeError, S.StepError) as e:
        raise RecipeError(f"{'boneSets' if steps else 'boneClips'}: {e}") from e
    out, numbers = {}, {}
    for i, st in steps:
        where = st.get("from") or f"step {i} (boneSet)"
        name = st["name"]
        if name in out:
            raise RecipeError(f"{where}: two steps name the bone set {name!r}")
        try:
            s = BS.read(mod_dir / _name(st["model"], mod_dir), player, mod, name, st.get("swing", []), st.get("was"), where)
        except BS.BoneSetError as e:
            raise RecipeError(str(e) if str(e).startswith(where) else f"{where}: {e}") from e
        if s.number in numbers:
            raise RecipeError(f"{where}: {s.full} and {numbers[s.number]} come to the same number in the game ({s.number:#010x}): rename one of them")
        numbers[s.number] = s.full
        if not s.swings_only:
            if k.by_guid(s.guid):
                raise RecipeError(f"{where}: {s.guid}, the GUID of its skeleton, already names a game resource: rename the set")
            if _skeleton_step(doc, name) is not None:
                raise RecipeError(f"{where}: a skeleton step of this mod is named {name!r} too, and both would write {name}.skeleton: rename one of them")
        out[name] = s
    return out, player


def _bone_clip(doc, p, mod_dir, i, st, sets, player, numbers):
    """What a "boneClip" step makes (cook/boneclip.py): (its bytes, its line of the report). numbers: {number: clip} of the clips before it."""
    from anicook import recipe as anim_recipe
    where = st.get("from") or f"step {i} (boneClip)"
    name = st["name"]
    try:
        mod = anim_recipe.mod_id(doc, p)
    except anim_recipe.RecipeError as e:
        raise RecipeError(f"{where}: {e}") from e
    full = f"{mod}:{name}"
    number = BS.number(full)
    if number in numbers:
        if numbers[number] == full:
            raise RecipeError(f"{where}: two steps name the clip {name!r}")
        raise RecipeError(f"{where}: {full} and {numbers[number]} come to the same number in the game ({number:#010x}): rename one of them")
    numbers[number] = full
    try:
        data, said = BC.read(mod_dir / _name(st["gltf"], mod_dir), player, mod, name, sets, st.get("animation"), st.get("set"), st.get("bones"),
                             st.get("keepsDirection"), st.get("loop", True), where)
    except (BC.BoneClipError, BS.BoneSetError) as e:
        raise RecipeError(str(e) if str(e).startswith(where) else f"{where}: {e}") from e
    return data, {"op": "boneClip", "number": number, "ok": True, **said}


def _set_of(i, st, sets):
    """The bone set a model step's "bones" names; None without one."""
    ref = st.get("bones")
    if ref is None:
        return None
    s = sets.get(str(ref).rpartition(":")[2])
    if s is None or ":" in str(ref) and s.full != ref:
        have = f"it has {', '.join(sorted(sets))}" if sets else 'name it under "boneSets" in a blocks/*.json'
        raise RecipeError(f"step {i} (model) {st.get('gltf')}: bones {ref!r}: this mod has no bone set of that name ({have}); a model is cooked "
                          "on a set of its own mod")
    if st.get("skeleton") not in (None, "@player"):
        raise RecipeError(f"step {i} (model) {st.get('gltf')}: bones {ref!r}: a set's bones hang on the player's skeleton: leave \"skeleton\" out")
    return s


def _set_physics(mp, s, model_file):
    """The physics of a model on a bone set: its own cloth, and the set's lines. Chains of its own are for the set to say."""
    if mp is not None and mp.chains:
        raise RecipeError(f"{mp.where}.chains: the model is on the bone set {s.full}, whose lines say what swings: move these to the set's \"swing\"")
    if not s.chains:
        return mp
    return replace(mp, chains=s.chains) if mp is not None else PH.ModelPhysics(model_file, chains=s.chains, source=s.where, where=s.where)


def _transparent(material, material_map, own):
    """Which of a model step's materials are transparent blocks of the mod, () when none is: those surfaces get vertex data of another format, so what
    this gives is part of what the mesh follows from (shared.mesh_key)."""
    def clear(name):
        block = own["blocks"].get(name, (None,))[0] if own else None
        return isinstance(block, dict) and MB.effect_of(block) == "Grid"

    named = {key: clear(name) for key, name in material_map.items()}
    rest = clear(material)
    return (rest, tuple(sorted(key for key, value in named.items() if value != rest))) if rest or any(named.values()) else ()


def _make_models(k, t, plan, jobs, say, sources, cache=None):
    """The plan's steps in order, each with what it made: (step of the plan, (files, entries, report) or None for a step that makes nothing here).
    Model steps of one mesh share it (cook/reuse.py), and with --jobs they are made side by side (cook/pool.py); which makes no difference to the result.
    With `cache` (a cache.ModelCache), unchanged models come back from disk without cooking again.
    sources: a set that takes the files beside the glTFs that were read (steps.model)."""
    models = [x["model"] for x in plan if "model" in x]
    keys = []
    hits = {}
    memo = RU.Shared()
    if cache is not None and models:
        blob_memo = {}
        for idx, (args, kwargs, _) in enumerate(models):
            ck, ext = CA.key(k, t, *args, memo=memo, **kwargs)
            keys.append((ck, ext))
            if ck is not None:
                got = cache.get(ck, args[0], blob_memo=blob_memo)
                if got is not None:
                    hits[idx] = got
        del blob_memo
    if cache is not None:
        cache.note_run(len(hits), len(models))
    misses = [(idx, job) for idx, job in enumerate(models) if idx not in hits]
    shared = RU.Shared(mesh for _, (_, _, mesh) in misses)
    shared.asked.update(memo.asked)
    miss_jobs = [job for _, job in misses]
    python_files = set() if os.environ.get("KILN_COOK_MODELS") else None
    sizes = _mesh_bytes(miss_jobs, python_files) if miss_jobs and jobs != 1 else {}
    compiled = shared.compiled = native.start(k, t, miss_jobs, jobs, sizes, python_files) if miss_jobs else None
    # Farm results use the index within its own list, even with hits and native jobs in between.
    python_jobs = [(idx, job) for idx, job in misses if not compiled or job[2] not in compiled.todo]
    farm_pos = {idx: pos for pos, (idx, _) in enumerate(python_jobs)}
    farm = pool.start_models(k, t, [job for _, job in python_jobs], jobs, sizes, alongside=compiled) if python_jobs and jobs != 1 else None
    if compiled:
        compiled.farm = farm
    n = 0
    attempted = False
    written_blobs = set()
    put_digest = CP.output_hasher()
    failed = []  # models of blocks a player's cook goes on without: all that fail are found in this pass
    try:
        for step in plan:
            if "model" in step:
                args, kwargs, mesh = step["model"]
                if say and len(models) > 1:
                    say(f"modelcook: model {n + 1} of {len(models)}")
                hit = hits.pop(n, None)
                if hit is not None:
                    *made, read = hit
                    sources |= read
                else:
                    try:
                        made = farm.result(farm_pos[n]) if farm and n in farm_pos else None
                        if made is None:
                            read = set()
                            made = S.model(k, t, *args, shared=shared, mesh=mesh, sources=read, **kwargs)
                        else:
                            *made, read = made
                    except Exception as e:
                        e.blocks = step["blocks"]
                        if "own" in step and not isinstance(e, (OSError, MemoryError)):
                            step["skipped"] = [], _left_out_look(step, e)
                        elif not e.blocks or isinstance(e, (OSError, MemoryError)):
                            raise
                        else:
                            from anicook import blocks as AB
                            if not AB.may_leave_out():
                                raise
                            failed.append(e)
                        made = None
                    shared.used(mesh)
                    if made is not None:
                        sources |= read
                        if cache is not None and keys[n][0] is not None and made[2].get("ok") and CA.sources_unchanged(args[0], memo):
                            attempted = True
                            cache.put(keys[n][0], made[0], made[1], made[2], keys[n][1],
                                      written=written_blobs, digest=put_digest)
                n += 1
                if made is not None or "skipped" in step:
                    yield step, made
            elif "region" in step:
                spec, subdir = step["region"]
                try:
                    made = S.region(k, t, spec, subdir, shared, say)
                except Exception as e:
                    e.blocks = step["blocks"]
                    if not e.blocks or isinstance(e, (OSError, MemoryError)):
                        raise
                    from anicook import blocks as AB
                    if not AB.may_leave_out():
                        raise
                    failed.append(e)
                    continue
                yield step, made
            elif "made" in step:  # a bone set, which was read before the models
                yield step, step["made"]
            elif "visual" in step:
                args, kwargs = step["visual"]
                yield step, S.visual(k, t, *args, **kwargs)
            else:
                yield step, None
        if failed:
            raise AB.all_failed(failed)
    finally:
        if farm:
            farm.close()
        if cache is not None and attempted:
            cache.prune()


def run(path, k, t, exe_sha256=None, update_manifest=False, given=None, jobs=1, say=None, cache=None):
    """Cooks a recipe. jobs: how many model steps may be made side by side (cook/pool.py): 1 none, 0 as the machine carries. say: takes one line of progress.
    cache: None/False disables the per-model cache (cook/cache.py); True uses the default cache folder; a path or ModelCache uses that folder."""
    model_cache = CA.resolve(cache)
    p = Path(path).absolute()  # cookpaths puts a relative path on the recipe's folder
    server = side_of(k) == "server"
    doc = load(p, given, extra_looks=not server)
    out_dir(p, doc)
    base_dir = p.parent
    out = doc.get("out", "cooked")
    inputs, in_report = {}, {}
    foreign = _foreign_inputs(doc)
    for iid, spec in doc.get("inputs", {}).items():
        if iid in foreign:
            continue  # used only by another tool's steps (e.g. a vanilla sound cue): that tool reads it
        tt = t.get(spec["type"])
        if tt is None:
            raise RecipeError(f"input {iid}: unknown type {spec['type']}")
        key = ResourceKey(spec["guid"], tt["hash"], spec.get("part", 0))
        if not k.has(key) and server and spec["type"] in CLIENT_ONLY_TYPES:
            # a dedicated server has none of these: only the client-only steps read it, and those are skipped here
            inputs[iid] = {"guid": key.guid, "type": spec["type"], "part": key[2]}
            in_report[iid] = dict(inputs[iid], available=False, why=f"a dedicated server's files have no {spec['type']}")
            continue
        if not k.has(key):
            raise RecipeError(f"input {iid}: {key} is not in {k.path} (game update or wrong side?)")
        bundle = k.bundles.get(tt["hash"], {})
        if bundle.get("layout") != tt["layout"]:
            raise RecipeError(f"input {iid}: {spec['type']} layout {tt['layout']:#x} != the data's {bundle.get('layout', 0):#x}")
        inputs[iid] = {"guid": key.guid, "type": spec["type"], "part": key[2]}
        in_report[iid] = dict(inputs[iid], sha256=S.sha256(k.read(key)), layout=f"0x{tt['layout']:08x}")

    files, entries, reports = {}, [], []
    looks = []  # the models' entries, for those that can share a mesh (cook/shared.py): an NPC body's deferred ones do not
    mod_dir = _mod_dir(p)
    # The native list and the side files Kiln.Blocks looks up have fixed locations, even if the
    # recipe writes ordinary models in a subfolder. Keep ordinary paths and assets.json as before.
    look_out = _rel(mod_dir.joinpath(*COOKED), base_dir.resolve()) if not server and out != "cooked" else out
    turned_on = FT.experimental(doc, str(p))
    physics = physics_of(p, doc)
    for key, mp in sorted(physics.models.items()):  # refused here, before any step: a server's cook refuses what a client's would
        for feature in mp.features():
            try:
                FT.require(feature, turned_on, f"{mp.where}.{'cloth' if feature == PH.CLOTH else 'chains'}")
            except FT.FeatureOff as e:
                raise RecipeError(str(e)) from e
    with_physics = set()
    try:
        from anicook import blocks as AB
    except ImportError:
        AB = None
    deferred_files = set()
    try:
        body_specs = AB.npc_bodies(mod_dir) if AB is not None else {}
    except AB.BlocksError as error:
        raise RecipeError(str(error)) from error
    if body_specs:
        _checked(p, CP.npc_manifest)
    # Resolve the files boot will see, including blocks written by a later step. A different
    # winner for the same name can switch the mesh between Pbr and Grid.
    steps, extra_steps = [], {}
    for i, st in own_steps(doc):
        if st["op"] == "worn":
            worn = st
            st = W.as_model_step(worn, base_dir.resolve(), mod_dir)
            if "look" in worn:
                extra_steps[i] = dict(st, file=worn["model"], where=worn["where"], first=worn["first"])
        steps.append((i, st))
    # Only ordinary steps can add blocks to the mod. Check an extra against those blocks once they are all known.
    gltf_steps = [(i, st, _stem_of(st)) for i, st in steps if i not in extra_steps and st["op"] == "model" and st.get("materials") == "gltf"]
    gltf_files = {mod_dir / "blocks" / f"{stem}.materials.json": {} for _, _, stem in gltf_steps}
    # Ignore previous copies of our own files when looking for explicit transparent mappings.
    # A generated Pbr default could hide the SDK definition or claim its old id. Keep the
    # shipped blocks of existing ordinary and skinned models byte for byte.
    grid_names = set()
    if any(st.get("materialMap") and not st.get("skeleton") for _, st, _ in gltf_steps):
        try:
            declared = MB.read_blocks(mod_dir, gltf_files)
        except MB.MaterialError as e:
            raise RecipeError(str(e)) from e
        grid_names = {n for n, (b, _) in declared.items() if isinstance(b, dict) and MB.effect_of(b) == "Grid"}
    gltf_maps = {}
    defaults = {}  # the glTF's own blocks, shared by all looks that leave materials unmapped
    sidecars = set()  # external buffers actually read for materials or any LOD
    mod_files = {}  # what goes in the mod's folder rather than beside the recipe: blocks made from a glTF, and PNGs that were embedded in it
    images = Path(os.path.relpath(base_dir / out / "materials", mod_dir)).as_posix()
    for i, st, stem in gltf_steps:
        mapped = {key for key, value in st.get("materialMap", {}).items() if not st.get("skeleton") and value in grid_names}
        try:
            names, blocks, made, warnings = S.gltf_blocks(str(base_dir / st["gltf"]), mod_dir, stem, images, sources=sidecars, mapped=mapped)
        except Exception as e:
            e.blocks = AB.blame(doc, st) if AB is not None else []
            raise
        gltf_files[mod_dir / "blocks" / f"{stem}.materials.json"] = blocks
        gltf_maps[i] = names, warnings
        if extra_steps and not mapped:
            defaults[st["gltf"], stem] = names, warnings, made[f"blocks/{stem}.materials.json"]
        mod_files.update(made)
    own = None

    def resolve_replacement(name, guid):
        # Boot accepts a replacement only under an original material key.
        return k.has(ResourceKey(guid, t.get("keen::RenderMaterialResource")["hash"], 0))

    # Every step is read first, then made: what a step needs from the recipe and the files beside it, in step order. A step that cannot be read
    # stops there, and is said after the steps before it are made, as it would be if each were read right before it is made.
    plan, unreadable = [], None
    sets, player = _bone_sets(doc, p, mod_dir, k, t)
    targets = {name: s.target(player) for name, s in sets.items()}
    clip_numbers = {}
    try:
        for i, st in steps:
            own_look = extra_steps.get(i)
            if own_look:
                why = _why_not(own_look, inputs, mod_dir, images, mod_files, defaults, sidecars)
                if why:
                    step = {"i": i, "op": "model", "st": st, "deferred": False, "blocks": [], "own": own_look}
                    plan.append(dict(step, skipped=([], _left_out_look(step, why))))
                    continue
                if st.get("materials") == "gltf":
                    gltf_maps[i] = defaults[st["gltf"], st["materialsStem"]][:2]
            op = st["op"]
            if op == "region":
                step = {"i": i, "op": op, "st": st, "deferred": False, "blocks": _blame(AB, doc, st)}
                if server:  # no models here: a client's cook makes the files
                    step["skipped"] = ([], {"op": op, "step": i, "name": st.get("name"), "ok": True, "skipped": SKIPPED, "warnings": []})
                else:
                    step["region"] = (RG.parse(st, mod_dir), _rel(mod_dir.joinpath(*COOKED), base_dir.resolve()))
                plan.append(step)
                continue
            if op == "boneClip":
                data, said = _bone_clip(doc, p, mod_dir, i, st, sets, player, clip_numbers)
                plan.append({"i": i, "op": op, "st": st, "deferred": False, "blocks": [], "made": ({f"{out}/{st['name']}.kbclip": data}, [], said)})
                continue
            if op == "boneSet":
                s = sets[st["name"]]
                said = {"op": op, "name": s.full, "number": s.number, "bones": len(s.names), "swinging": len(s.swinging), "ok": True, "warnings": s.warnings}
                made_files, made_entries = {f"{out}/{st['name']}.kbones": s.file()}, []
                if not s.swings_only:  # a pose of its own, and so a skeleton: a copy of the player's, made here from the game's data
                    rel = f"{out}/{st['name']}.skeleton"
                    made_files[rel] = BS.skeleton(s, t, player)
                    made_entries = [{"kind": "resource", "guid": s.guid, "type": HIERARCHY, "part": 0, "file": rel, "mode": "new"}]
                    said["skeleton"] = s.guid
                plan.append({"i": i, "op": op, "st": st, "deferred": False, "blocks": [], "made": (made_files, made_entries, said)})
                continue
            try:
                deferred = AB.body_step(p, st, body_specs) if AB is not None else False
            except AB.BlocksError as error:
                raise RecipeError(f"step {i} ({op}): {error}") from error
            base_id = st.get("base")
            if base_id not in inputs and not (op == "model" and base_id is None):
                raise RecipeError(f"step {i} ({op}): base {base_id!r} is not an input")
            want = {"model": "keen::RenderModel", "visual": "keen::ecs::TemplateResource"}[op]
            if base_id is not None and inputs[base_id]["type"] != want:
                raise RecipeError(f"step {i} ({op}): base {base_id} is a {inputs[base_id]['type']}, needs {want}")
            step = {"i": i, "op": op, "st": st, "deferred": deferred, "blocks": AB.blame(doc, st) if AB is not None else []}
            if own_look:
                step["own"] = own_look
            if op == "model":
                gl = [str(base_dir / st["gltf"])] + [str(base_dir / x) for x in st.get("lods", [])]
                model_file = model_key(base_dir, st["gltf"], mod_dir)  # the step's own name for it (a loop below takes "key")
                mine = physics.get(model_file)
                if mine is not None:
                    with_physics.add(model_file)
                bone_set = _set_of(i, st, sets)
                if bone_set is not None:
                    mine = _set_physics(mine, bone_set, model_file)
                mm = {n: _resolve(g, inputs) for n, g in st.get("materialMap", {}).items()}
                material = _resolve(st.get("material"), inputs)
                from_gltf = []
                if _names_blocks(st) and own is None:
                    try:
                        own = {"mod": MB.mod_id(doc, mod_dir),
                               "blocks": MB.read_blocks(mod_dir, gltf_files, resolve_replacement=None if server else resolve_replacement)}
                    except MB.MaterialError as e:
                        raise RecipeError(f"step {i} (model): {e}") from e
                if i in gltf_maps:
                    names, from_gltf = gltf_maps[i]
                    for key, name in names.items():
                        mm.setdefault(key, name)
                step["warnings"] = from_gltf
                step["key"] = SH.mesh_key(base_dir, st, _transparent(material, mm, own))
                if server and op in CLIENT_ONLY_OPS:
                    # no model is made here, and its entries in assets.json are still the ones a client's cook writes: the manifest is one file for both sides
                    stem = _stem_of(st)
                    for ext in ("bin", "blob"):  # the names its entries carry: checked like the files a client's cook writes
                        _checked(p, CP.cooked, base_dir / f"{out}/{stem}.{ext}", f"the output {out}/{stem}.{ext} of step {i}")
                    guid, mode = S.model_identity(_model_guid(doc, st, inputs, p), inputs[base_id]["guid"] if base_id else None, st.get("mode"))
                    step["skipped"] = (S.model_entries(guid, mode, f"{out}/{stem}.bin", f"{out}/{stem}.blob"),
                                       {"op": op, "step": i, "name": st.get("name") or stem, "guid": guid, "ok": True, "skipped": SKIPPED, "warnings": from_gltf})
                    if _may_be_a_body(st):  # a body of the mod may have it: what Kiln.Blocks reads of it, which both sides have to agree on
                        step["side"] = ((gl, guid, st.get("name") or Path(gl[0]).stem, _target(doc, st, inputs, k, t, base_dir, p, sources=sidecars)),
                                        dict(attach=st.get("attach"), physics=mine, shaped_in_pose=bool(st.get("shapedInPose"))))
                else:
                    base_guid = inputs[base_id]["guid"] if base_id else None
                    kwargs = dict(guid=_model_guid(doc, st, inputs, p), mode=st.get("mode"), name=st.get("name"), material=material,
                                  material_map=mm, pixel_sizes=st.get("pixelSizes"), stem=st.get("stem"), subdir=look_out if own_look else out,
                                  target=targets[bone_set.full.partition(":")[2]] if bone_set is not None else _target(doc, st, inputs, k, t, base_dir, p, sources=sidecars),
                                  global_scale=st.get("globalScale"), own_materials=own, attach=st.get("attach"), bounds=st.get("bounds"), physics=mine,
                                  shaped_in_pose=bool(st.get("shapedInPose")),
                                  features=turned_on, mod=_chain_mod(doc, p, mine),
                                  animated=_animated(doc, st, base_dir) if mine is not None and mine.chains and bone_set is None else None)
                    mesh = S.mesh_id(gl, base=base_guid, **{x: kwargs[x] for x in ("target", "attach", "pixel_sizes", "bounds", "global_scale", "physics",
                                                                                   "features", "mod", "animated", "shaped_in_pose")})
                    step["model"] = ((gl, base_guid), kwargs, mesh)
            else:
                step["visual"] = ((inputs[base_id]["guid"], _resolve(st["model"], inputs), _resolve(st["guid"], inputs)),
                                  dict(name=st.get("name"), stem=st.get("stem"), subdir=out))
            plan.append(step)
    except Exception as e:
        e.blocks = _blame(AB, doc, st)
        if e.blocks and AB is not None and AB.may_leave_out():
            raise  # the cook starts over without them: nothing is made first
        unreadable = e

    boxes = RU.Shared()  # a server's: one mesh's box for all its looks
    reserved = None
    own_looks, left_out = {}, []  # models beside the ones assets.json names (cook/worn.py): (entries, report); and what is said of those not made

    for step, made in _make_models(k, t, plan, jobs, say, sidecars, cache=model_cache):
        i, op, st, deferred = step["i"], step["op"], step["st"], step["deferred"]
        if made is None:  # a model or region step on a dedicated server
            generated, said = step["skipped"]
            reports.append(said)
            if "own" in step:
                left_out += said["warnings"]
                continue
            entries.extend(generated)
            if op == "region":
                continue
            if "side" in step:
                args, kwargs = step["side"]
                said["sidecar"] = f"{out}/{_stem_of(st)}.model.json"
                try:
                    files[said["sidecar"]] = S.server_side(k, t, *args, shared=boxes, sources=sidecars, **kwargs)
                except Exception as e:
                    e.blocks = step["blocks"]
                    raise
            if deferred:
                deferred_files.update(e["file"] for e in generated)
            else:
                looks.append(SH.Model(generated, step["key"], report=reports[-1]))
            continue
        f, e, r = made
        if op == "model":
            r["warnings"] = r.get("warnings", []) + step["warnings"]
        r["step"] = i
        if "own" in step and reserved is None:  # every ordinary output precedes the extras, including on a Linux authoring machine
            reserved = {Path(rel).name.casefold() for rel in files}
        if "own" in step and e[1]["file"] not in own_looks and any(Path(rel).name.casefold() in reserved for rel in f):
            said = _left_out_look(step, "another model already has that cooked name")
            reports.append(said)
            left_out += said["warnings"]
            continue
        files.update(f)
        if "own" in step:
            reserved.update(Path(rel).name.casefold() for rel in f)
            own_looks[e[1]["file"]] = (e, r)  # repeated recipe steps, last one wins
            reports.append(r)
            continue
        entries.extend(e)
        if deferred:
            deferred_files.update(entry["file"] for entry in e)
        elif op == "model":
            looks.append(SH.Model(e, step["key"], data=f[e[0]["file"]], report=r))
        reports.append(r)
    if unreadable is not None:
        raise unreadable

    if own is not None:
        _check_grid_owner(doc, mod_dir, reports)

    unused = sorted(set(physics.models) - with_physics)
    if unused:
        mp = physics.models[unused[0]]
        raise RecipeError(f"{mp.where}: no model step of this mod cooks {unused[0]} (a step's glTF, a worn look's or a body's model, by its path in the mod): "
                          "its cloth and chains would be lost")

    # Every file this cook writes is checked before the first one is written: a step's stem or name with ".." or a "/" in it, or a link in
    # the mod's folders, would lead out of assets/cooked. The blocks made from a glTF go to blocks/<stem>.materials.json and nowhere else.
    # Each is written to the path its check returned (normalised, every component looked at), never to the one it was given.
    outputs = {_checked(p, CP.cooked, base_dir / rel, f"the output {rel}"): data for rel, data in files.items()}
    own_files = {}
    for rel, data in mod_files.items():
        if Path(rel).parts[:1] == (CP.BLOCKS,):
            own_files[_checked(p, CP.blocks_file, mod_dir / rel)] = data
        else:
            outputs[_checked(p, CP.cooked, mod_dir / rel, f"the output {rel}")] = data
    mp = _checked(p, CP.manifest, base_dir / "assets.json")
    report_file = _checked(p, CP.cooked, base_dir / out / report_name(doc), "the cook's report")
    man = json.loads(mp.read_text()) if mp.exists() else {"format": 1, "entries": []}
    SH.place(looks, man.get("entries", []), CP.installed(p))
    entries = SH.entries(entries, looks)
    if own_looks:
        look_entries = _share_own_looks(own_looks.values(), looks, files)
        for rel in [e[0]["file"] for e, _ in own_looks.values() if e[0]["file"] not in files]:
            del outputs[_checked(p, CP.cooked, base_dir / rel, f"the output {rel}")]
        rel = f"{look_out}/{W.LOOKS_FILE}"
        files[rel] = (json.dumps({"format": 1, "entries": look_entries}, indent=2) + "\n").encode()
        outputs[_checked(p, CP.cooked, base_dir / rel, f"the output {rel}")] = files[rel]
    for f, data in outputs.items():
        _checked(f, CP.write, data)
    for f, data in own_files.items():
        # made from the mod's own glTF, the same bytes on every machine: written only when they differ, so a cook leaves a shipped file alone
        if not CP.fs_path(f).is_file() or CP.fs_path(f).read_bytes() != data:
            _checked(f, CP.write, data)

    # Roster resources are one deferred boot group. Other mods' assets.json is byte-for-byte the existing format.
    body_missing, body_mismatched = [], []
    if AB is not None:
        try:
            entries, body_missing, body_mismatched = AB.body_manifest(p, entries, update_manifest, deferred_files, TOOL, body_specs, server=server)
        except AB.BlocksError as e:
            raise RecipeError(str(e)) from e
    # the committed assets.json must name every ordinary output exactly as cooked: a client's outputs on either side
    eager = [e for e in man.get("entries", []) if e.get("file") in deferred_files]
    if eager and update_manifest:
        man["entries"] = [e for e in man["entries"] if e.get("file") not in deferred_files]
    want = {(e["kind"], e["file"]): e for e in entries}
    # "side": "client" on a model's entry, the entry otherwise as cooked. A server's cook of 0.2.0-dev.26 wrote that mark into its copy of the
    # file; a mod's author may have written it too. It is taken out only with evidence that a cook wrote it: that cook's report in this folder
    # (read here, before this run's report replaces it). Without it the mark stays and the entry counts as matching: the file is the mod's.
    marked = [x for x in man.get("entries", []) if _is_marked(x, want.get((x.get("kind"), x.get("file"))))]
    try:
        legacy = bool(marked) and _legacy_server_report(json.loads(CP.fs_path(report_file).read_text()))
    except (OSError, ValueError):
        legacy = False
    missing, mismatched = CP.compare(man.get("entries", []), entries, lambda x, e: x == e or _is_marked(x, e))
    unmarked = []
    heal = legacy and update_manifest
    if update_manifest and (missing or mismatched or heal or eager or deferred_files and not mp.exists()):
        if heal:
            for x in marked:
                del x["side"]  # in place and nothing else: a file the cook wrote before the mark is the shipped one again, byte for byte
            unmarked, marked = [x["file"] for x in marked], []
        if missing or mismatched:
            # the entries that differ are written as cooked; one that differs only by a mark the mod's author wrote keeps it (it counts
            # as matching above, and repairing another entry is no reason to take it out)
            authored = {(x.get("kind"), x.get("file")): x for x in marked}
            man["entries"] = SH.without_unused(CP.placed(man.get("entries", []), [authored.get((e["kind"], e["file"]), e) for e in entries]), looks)
        _checked(mp, CP.write, (json.dumps(man, indent=2) + "\n").encode())
        missing, mismatched = [], []

    # A copy nothing names any more (its mesh is stored once now, or its step is gone) is deleted: it would ship with the mod. A
    # server makes no meshes and judges none left over. Only the bytes a cook wrote are deleted, never another file of that name, and one
    # that cannot be (read-only, or open in another program) is no reason to fail: it is said, and the cook is good.
    left_over = []
    if not server:
        named = man.get("entries", []) + entries + _json_list(mod_dir / "assets/cooked/npc-bodies.v1.json", "entries")
        last = {o.get("file"): o.get("sha256") for o in _json_list(report_file, "outputs") if isinstance(o.get("file"), str)}
        theirs = {o["file"]: o.get("sha256") for n in (LOOKS_REPORT, "cook-report.json", f"cook-report.{TOOL}.json") if n != report_name(doc)
                  for o in _json_list(base_dir / out / n, "outputs") if isinstance(o.get("file"), str)}
        previous = {**{f: h for f, h in theirs.items() if _own_look_file(f)}, **last}
        # Stop advertising the old models before deleting any of their files. If the list itself is
        # locked, leave its resources intact. Never delete a list someone else has since changed.
        index = f"{look_out}/{W.LOOKS_FILE}"
        keep_meshes = False
        if index in previous and index not in files:
            digest = previous.pop(index)
            try:
                old = CP.cooked(p, base_dir / index, index)
                if CP.matches(old, digest):
                    try:
                        CP.fs_path(old).unlink()
                    except OSError:
                        CP.write(old, b'{"format":1,"entries":[]}\n')
                elif CP.fs_path(old).exists():
                    keep_meshes = True
            except (CP.Refused, OSError):
                keep_meshes = True
            if keep_meshes:
                left_over.append(f"{index}: the previous list changed or could not be removed, so its models and meshes were kept")
        for rel in sorted(SH.unnamed(looks, files, last, named)):
            if keep_meshes:
                continue
            try:
                gone = CP.cooked(p, base_dir / rel, rel)
            except CP.Refused:
                continue  # an old report names a file outside assets/cooked: not one of ours
            mine = files.pop(rel, None)
            outputs.pop(gone, None)
            try:
                if CP.fs_path(gone).is_file() and S.sha256(CP.fs_path(gone).read_bytes()) in (last.get(rel), S.sha256(mine or b"")):
                    CP.fs_path(gone).unlink()
            except OSError as e:
                left_over.append(f"{rel}: nothing names this mesh any more, and it could not be deleted ({e.strerror or e}): delete it before you ship the cooked files")

    if not server:  # a region's files are named by its content: what an earlier cook made of a region that changed or is gone goes too
        # and a look's own model by what the look says, also one a run under the other report's name made (the mod got or lost its recipe since)
        current = {f.casefold() for f in files}
        for rel, digest in previous.items():
            if not (str(rel).endswith(".region") or _own_look_file(rel)) or rel.casefold() in current:
                continue
            if keep_meshes and rel.endswith((".bin", ".blob")):
                continue  # retire the old side file so the client no longer chooses this model
            try:
                gone = CP.cooked(p, base_dir / rel, rel)
                if CP.fs_path(gone).is_file() and S.sha256(CP.fs_path(gone).read_bytes()) == digest:
                    CP.fs_path(gone).unlink()
            except CP.Refused:
                continue
            except OSError as e:
                left_over.append(f"{rel}: an earlier cook's {'region' if rel.endswith('.region') else 'look'} file could not be deleted ({e.strerror or e})")

    missing += body_missing
    mismatched += body_mismatched + ([] if update_manifest else eager)
    ok = all(r.get("ok") for r in reports) and not missing and not mismatched
    sources = set(sources_of(doc, p))
    sources.update(_rel(f, base_dir) for f in sidecars)
    output_digest = CP.output_hasher()
    report = {
        "recipe": CP.named(p), "recipe_sha256": S.sha256(_recipe_bytes(p, given)), "ok": ok,
        "game": dict({"kfc": Path(k.path).name, "version": k.version, "exe_sha256": exe_sha256}, **({"side": "server"} if server else {})),
        "inputs": in_report,
        "sources": {src: CP.file_sha256(base_dir / src) for src in sorted(sources) if not _made_here(base_dir / src, mod_dir, mod_files)},
        "outputs": [{"file": Path(os.path.relpath(f, base_dir.resolve())).as_posix(), "size": len(d), "sha256": output_digest(d)} for f, d in outputs.items()],
        "manifest": dict({"missing": missing, "mismatched": mismatched, "marked": [x["file"] for x in marked]}, **({"unmarked": unmarked} if unmarked else {}),
                         **({"legacyMarks": True} if legacy and marked else {})),
        "steps": reports,
    }
    if own is not None:
        report["materialMod"] = own["mod"]
        report["materialSelectionVersion"] = MATERIAL_SELECTION_VERSION
    if own_files:
        report["materialOutputs"] = {_rel(f, base_dir.resolve()): S.sha256(data) for f, data in own_files.items()}
    if turned_on:
        report["features"] = sorted(turned_on)
        warning = FT.warning(turned_on)
        if warning:
            report["warnings"] = [warning]
    if left_out or left_over:
        report["warnings"] = report.get("warnings", []) + left_out + left_over
    if v := CP.kiln_version():
        report["kiln"] = v
    if tid := CP.tool_id():
        report["tool_id"] = tid
    report = CP.private(report, p, CP.game_dir_of(getattr(k, "path", None)))  # it ships with a mod that ships its cooked files
    report_bytes = (json.dumps(report, indent=2) + "\n").encode()
    _checked(report_file, CP.write, report_bytes)
    # what this cook wrote into assets/cooked, recorded in the game it read: what that game's kiln.assets loads (cookpaths.receipt)
    try:
        game_dir = CP.game_dir_of(getattr(k, "path", None))
        CP.receipt(game_dir, p, "modelcook.looks" if doc.get("looks") else TOOL, {**outputs, report_file: report_bytes}, output_digest)
        if ok and AB is not None:
            try:
                AB.body_receipt(p, game_dir)
            except AB.BlocksError as error:
                raise RecipeError(str(error)) from error
    except (CP.Refused, OSError) as e:
        raise RecipeError(f"{p}: the cook's receipt (what this game loads of it) could not be written: {e}") from e
    return report
