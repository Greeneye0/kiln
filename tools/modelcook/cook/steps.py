# SPDX-License-Identifier: MIT
"""The cook steps behind the CLI and cook.json recipes. Each step reads vanilla inputs from the installed game (read
only) and returns the bytes it produced plus the kiln.assets entries that serve them (file names relative to the
mod's assets/ folder)."""
import hashlib
import json
import os
import re
import struct
from dataclasses import replace
from pathlib import Path

from kfc.archive import ResourceKey
from kfc.blob import Decoder
from kfc.blobwrite import Encoder
from kfc.util import guid_bytes, guid_text

from . import chains as CH, fabric as FB, features as FT, geometry as G, gltf, material as MB, physics as PH, rendermodel as RM, skin as SK
from .reuse import Mesh, Shared
from .validate import AWAY, validate


class StepError(Exception):
    pass


# The one skeleton of the player, for both bodies, and the animation graph that says which of its joints a slot is.
PLAYER_SKELETON = "87b29df6-6518-43ef-9298-e3f85a6204b9"
GRAPH_TYPE = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0"
SHAPED_NEEDS = '"shapedInPose" is for a model weighted to the bones of a "skeleton": name the skeleton in the step, and leave "attach" out'


def _norm_guid(g):
    return guid_text(guid_bytes(g))


def _material_entry(k, t, guid, base_materials, own=None, shared=None):
    """A model's RenderModelMaterial: a MaterialBlock of this mod by name (own: {"blocks", "mod"}), or a game material by GUID."""
    if not MB.GUID.match(str(guid)):
        try:
            got = MB.entry(guid, own["blocks"], own["mod"]) if own else None
        except MB.MaterialError as e:
            raise StepError(str(e)) from e
        if got is None:
            raise StepError(f"material {guid!r} is neither a GUID nor a block kiln.vfx takes from the \"materials\" section of this mod's blocks/*.json or blocks/generated/*.json")
        return got
    guid = _norm_guid(guid)
    for m in base_materials:
        if m["material"] == guid:
            return dict(m)
    th = t.get("keen::RenderMaterialResource")["hash"]
    key = ResourceKey(guid, th, 0)
    if not k.has(key):
        raise StepError(f"material {guid} is not a keen::RenderMaterialResource in {k.path}")
    v = (shared or Shared()).once(("material", guid), lambda: Decoder(t).decode(th, k.read(key)))
    return {"material": guid, "renderEffectId": v["effectId"], "materialFlags": v["flags"]}


def game_target(k, t, guid):
    """A skeleton of the installed game, for binding a mesh to it."""
    ht = t.get("keen::ModelHierarchyResource")
    key = ResourceKey(guid, ht["hash"], 0)
    if not k.has(key):
        raise StepError(f"skeleton {guid} is not a keen::ModelHierarchyResource of this game")
    return SK.Target.from_game(Decoder(t, max_array=1 << 26).decode(ht, k.read(key)), key.guid)


def player_target(k, t):
    """The player's skeleton with its parents, for a mod's own bones to hang below (cook/boneset.py). game_target leaves them out: nothing of the game's swings."""
    ht = t.get("keen::ModelHierarchyResource")
    key = ResourceKey(PLAYER_SKELETON, ht["hash"], 0)
    if not k.has(key):
        raise StepError(f"the player's skeleton {PLAYER_SKELETON} is not in this game")
    value = Decoder(t, max_array=1 << 26).decode(ht, k.read(key))
    out = SK.Target.from_game(value, key.guid)
    out.parents = [None if p == 0xFFFF else p for p in value["jointParentIndices"][:len(out)]]
    out.hierarchy = value
    return out


def _graph_slots(value):
    """(skeleton, slotBoneIndexMapping) of a decoded AnimationGraphResource2_0."""
    for v in (value, *[x for x in value.values() if isinstance(x, dict)]):
        if "hierarchy" in v:
            return v["hierarchy"], v.get("slotBoneIndexMapping")
    return None, None


def slot_joints(k, t, skeleton):
    """{keen::AttachmentSlot name: joint} of a skeleton, from the first of the game's animation graphs on it. Slots no graph sets are left out, as is Root."""
    gt = t.get(GRAPH_TYPE)
    if gt is None:
        return {}
    names = [v["name"] for v in t.get("keen::AttachmentSlot")["values"]]
    dec = Decoder(t, max_array=1 << 26)
    for key in k.resources_of_type(gt["hash"]):
        hierarchy, table = _graph_slots(dec.decode(gt["hash"], k.read(key)))
        if hierarchy == skeleton and table:
            return {names[i]: j for i, j in enumerate(table) if j and i < len(names) and names[i] != "Count"}
    return {}


def attach_joint(k, t, target, name):
    """What "attach" says: a slot's name, as the game calls them (any case), j<index>, or a bone of the mod's own."""
    if isinstance(name, str) and name[:1] in "jJ" and name[1:].isdigit():
        return int(name[1:])
    slots = slot_joints(k, t, target.game_guid or target.guid)
    for slot, joint in slots.items():
        if slot.lower() == str(name).lower():
            return joint
    if target.game_joints is not None:
        if target.index.get(name, -1) >= target.game_joints:
            return target.index[name]
        own = target.names[target.game_joints:]
        raise StepError(f"attach: {name!r} is neither a bone of the set ({', '.join(own[:8])}{' ...' if len(own) > 8 else ''}) nor a slot of the player's skeleton "
                        f"({', '.join(sorted(slots)) or 'none'}), and no j<index> either")
    raise StepError(f"attach: {name!r} is not a slot of skeleton {target.guid}; there are {', '.join(sorted(slots)) or 'none'}, or say j<index>")


def body_parts(k, t, body):
    """The meshes of the player's bare body ("male" or "female") in this game, a kfc.mesh.Tris each, in the game's space."""
    from kfc import mesh as M
    th = t.get("keen::ItemInfo")["hash"]
    mh = t.get("keen::RenderModel")["hash"]
    dec = Decoder(t)
    female = body == "female"
    want = re.compile(rf"^VC_Body_(Head_{'Female' if female else 'Male'}_01_.*|(?!Head)\w+_01)$")
    out = []
    for key in k.resources_of_type(th):
        v = dec.decode(th, k.read(key))
        if not want.match(v.get("debugName") or ""):
            continue
        eq = v["equipment"]
        model = eq.get("visualModel")
        if female:
            model = next((m["model"] for m in eq.get("visualModels") or [] if "Female" in m["mask"]), model)
        if model and k.has(ResourceKey(model, mh, 0)):
            out.append(M.triangles(M.load_render_model(k, t, model), 0))
    if not out:
        raise StepError("no body parts found in this game (VC_Body_*): say --body none")
    return out


def player_reference(k, t, out, body="male"):
    """The player's skeleton as a glTF to weight against, from the installed game, with a body in it to model around unless body is None. Joints are named j<index>, and j<index>_<slot> where a
    slot sits. The body is a mesh node named reference_body, which a cook leaves out of a model (`kiln pack` warns of a file that still holds it). Returns what it wrote: {"joints", "named", "body_parts", "vertices"}."""
    from kfc import mesh as M
    h = M.load_hierarchy(k, t, PLAYER_SKELETON)
    names = {i: f"j{i}" for i in range(h["jointCount"])}
    named = {}
    for slot, joint in slot_joints(k, t, PLAYER_SKELETON).items():
        if joint not in named and not slot.startswith("Generic"):
            named[joint] = slot
            names[joint] = f"j{joint}_{slot}"
    tri = M.Tris()
    parts = body_parts(k, t, body) if body else []
    for part in parts:
        tri.submeshes += M.to_rh(part).submeshes
    M.write_gltf(tri, out, name="reference_body", skeleton=M.skeleton_rh(h), joint_names=names)
    return {"joints": h["jointCount"], "named": {names[j]: s for j, s in named.items()}, "body_parts": len(parts), "vertices": tri.vertex_count}


def global_scale_of(k, t, hierarchy):
    """The value the game's models on a skeleton carry: one per skeleton, in all 249 that have models. The renderer doesn't apply it (docs/re/models.md 5)."""
    th = t.get("keen::RenderModel")
    for key in k.resources_of_type(th["hash"]):
        raw = k.read(key)
        if guid_text(raw[0x80:0x90]) == hierarchy:
            return struct.unpack_from("<f", raw, 0x9C)[0]
    return 1.0


def model_entries(out_guid, mode, fb, fo):
    """The kiln.assets entries of a cooked model: its render data blob and its RenderModel, which names the blob. They follow from the step alone
    (GUID, mode, file names), so a cook that makes no model (a dedicated server's) knows them as a client's cook writes them."""
    return [{"kind": "blob", "file": fo},
            {"kind": "resource", "guid": out_guid, "type": "keen::RenderModel", "part": 0, "file": fb,
             "mode": mode, "patch": [{"offset": RM.RENDER_DATA_OFFSET, "blob": fo}]}]


def model_identity(guid, base_guid, mode):
    """(GUID, mode) of the model a step makes, from its `guid` (None: the base's) and `mode` (None: override when it is the base's GUID, else new)."""
    out_guid = _norm_guid(guid) if guid else _norm_guid(base_guid)
    return out_guid, mode or ("override" if base_guid and out_guid == _norm_guid(base_guid) else "new")


def _target_id(target):
    """A skeleton to bind to, by everything a binding follows from."""
    if target is None:
        return None
    bind = tuple(x for m in target.bind for row in m for x in row)
    return target.guid, tuple(target.names), bind, tuple(target.parents or ()), target.source, target.joint_count, (target.bone_set or {}).get("name")


def mesh_id(gltf_files, base=None, target=None, attach=None, pixel_sizes=None, bounds=None, global_scale=None, physics=None, features=frozenset(), mod=None,
            animated=None, shaped_in_pose=False):
    """What the vertex and index data of a model step, and everything checked about them, follow from, apart from the step's materials and its name.
    Two steps with the same value have the same mesh. Whatever is not in here but changes what a step makes must be worked out for each step."""
    files = tuple(os.path.normcase(os.path.abspath(f)) for f in gltf_files)
    return (files, _norm_guid(base) if base else None, _target_id(target), repr(attach), json.dumps(pixel_sizes), json.dumps(bounds, sort_keys=True),
            json.dumps(global_scale), (PH.spec_hash(physics), physics.model, physics.where) if physics is not None else None, tuple(sorted(features)), mod,
            json.dumps(animated, sort_keys=True), bool(shaped_in_pose))


def joint_index(target, name):
    """A skeleton joint by name: as the skeleton names it, or j<index> (j17, j17_Head), as tools/kfc and `kiln skeleton player` write them. None when it has none."""
    j = target.index.get(name)
    if j is None and (m := re.fullmatch(r"j(\d+)(_.*)?", name)):
        j = int(m[1])
        if target.game_joints is not None and j >= target.game_joints:  # a bone of the mod's own goes by its name
            return None
    return j if j is not None and 0 <= j < len(target) else None


def _collider_skin(target, joint, where):
    if target is None:
        if joint is not None:
            raise StepError(f"{where}.joint: {joint!r}: the model has no skeleton, so a collider follows no joint: leave \"joint\" out (or null)")
        return {"jointIndices": [0, 0, 0, 0], "jointWeights": [0, 0, 0, 0]}
    if joint is None:
        raise StepError(f"{where}.joint: the model is skinned: name the joint the collider follows")
    j = joint_index(target, joint)
    if j is None:
        raise StepError(f"{where}.joint: {joint!r} is not a joint of skeleton {target.guid} ({target.source}, {len(target)} joints)")
    if j > 255:
        raise StepError(f"{where}.joint: {joint!r} is joint {j}: a collider's skin holds joints below 256")
    if j >= target.joint_count:  # every bone of a set that only swings: the pose a ball follows has the player's joints alone
        raise StepError(f"{where}.joint: {joint!r} is a bone of your own that swings, and a ball follows the animated pose: put it on a bone of the player's")
    return {"jointIndices": [j, 0, 0, 0], "jointWeights": [255, 0, 0, 0]}


def _with_its_joint(moves, target, joint, at, where, said):
    """A collider's point (glTF space) of a model shaped in a pose, at the rest pose. moves: skin.rest_moves, or None for a model shaped at rest."""
    if moves is None or joint is None:
        return at
    j = joint_index(target, joint)
    if j is None:
        return at  # refused by name, _collider_skin
    if j not in moves:
        said.append(f"{where}: joint {joint!r} is not in the model's file, so its pose there is not known: the collider is placed as if the bone were at rest. "
                    "Keep the bone in the file")
        return at
    return gltf._xf_point(moves[j], at)


def _colliders(physics, target, offset=(0.0, 0.0, 0.0), moves=None, said=None):
    """The model's keen::RenderModelClothColliderData: every cloth entry's colliders once (bind pose, the game's axes), and per cloth mesh an
    instance naming its own (as the game's models have one per cloth mesh). offset: what the model's vertices moved by (glTF space): a model
    attached to one joint has its file's origin at the joint, and its colliders go with its vertices. moves: as _with_its_joint, which adds to said."""
    ox, oy, oz = offset
    spheres, capsules, where = [], [], {}
    for ci, c in enumerate(physics.cloth):
        for i, x in enumerate(c.colliders):
            where.setdefault(x, f"{c.where}.colliders[{i}]")
    for x in physics.colliders():
        w = where[x]

        def at(p, joint=x.joint, w=w):
            return FB._v3(FB.to_game(_with_its_joint(moves, target, joint, (p.x + ox, p.y + oy, p.z + oz), w, said)))
        if isinstance(x, PH.Sphere):
            spheres.append((x, {"center": at(x), "radius": x.radius, "skinningData": _collider_skin(target, x.joint, w)}))
        else:
            capsules.append((x, {"center0": at(x.a), "radius0": x.a.radius,
                                 "center1": at(x.b), "radius1": x.b.radius,
                                 "skinningData": _collider_skin(target, x.joint, w + ".a")}))
    if not spheres and not capsules:
        return dict(RM.NO_COLLIDER)
    s_at = {x: i for i, (x, _) in enumerate(spheres)}
    c_at = {x: i for i, (x, _) in enumerate(capsules)}
    instances = [{"sphereIndices": [s_at[x] for x in c.colliders if x in s_at], "capsuleIndices": [c_at[x] for x in c.colliders if x in c_at]} for c in physics.cloth]
    return {"hasSkinning": target is not None, "ignoreClothCollider": False, "spheres": [r for _, r in spheres], "capsules": [r for _, r in capsules],
            "instances": instances}


def _chain_collider(chain, target, swinging, moves=None):
    """One chain's keen::RenderModelColliderData: its spheres in the bind pose, written as a cloth's. -> (collider, warnings).
    swinging: {skeleton joint: the chain that swings it} of the model: the game moves a sphere with its joint's animated pose, so one on a swinging joint warns. moves: as _with_its_joint."""
    if not chain.colliders:
        return dict(CH.EMPTY_COLLIDER), []
    warns = []
    for i, x in enumerate(chain.colliders):
        j = joint_index(target, x.joint) if x.joint is not None else None
        if j in swinging:
            warns.append(f"{chain.where}.colliders[{i}].joint: joint {x.joint!r} swings in {swinging[j]}: cooked as asked, but a sphere follows "
                         "its joint's animated pose, not the swing")
    spheres = [{"center": FB._v3(FB.to_game(_with_its_joint(moves, target, x.joint, (x.x, x.y, x.z), f"{chain.where}.colliders[{i}]", warns))), "radius": x.radius,
                "skinningData": _collider_skin(target, x.joint, f"{chain.where}.colliders[{i}]")} for i, x in enumerate(chain.colliders)]
    return {"hasSkinning": True, "spheres": spheres, "capsules": []}, warns


def _cloth(t, doc, lod0, physics, target, features, global_scale, swinging=None, offset=(0.0, 0.0, 0.0), moves=None, shapes=0):
    """The cloth of a model step: (rendermodel.cloth_block, warnings). doc: LOD 0's glTF, bound; lod0: its prepared primitives (game space).
    swinging: {skeleton joint: the chain that swings it} of the same model: a cloth vertex weighted to one warns (the cloth's simulation skin
    follows the joint's animated pose, not the swing). moves: as _with_its_joint.
    shapes: how many blend shapes the model's other primitives give it."""
    where = physics.where
    try:
        FT.require(PH.CLOTH, features, f"{where}.cloth")
    except FT.FeatureOff as e:
        raise StepError(str(e)) from e
    problems = RM.layout_problems(t, "cloth")
    if problems:
        raise StepError(f"{where}.cloth: this game's cloth types differ from the ones this cook writes ({problems[0]}{f'; {len(problems) - 1} more' if len(problems) > 1 else ''}): "
                        "it writes no cloth for this build. The mod's other models cook as before")
    warns = []
    if global_scale not in (None, 1.0):
        warns.append(f"{where}.cloth: the model's globalScale is {global_scale:g}: cloth is known to work at scale 1; "
                     "the game scales cloth colliders by globalScale, so colliders and simulation may sit wrong")
    meshes, primitives = [], {}
    for ci, c in enumerate(physics.cloth):
        at = [pi for pi, p in enumerate(doc["primitives"]) if p.get("mesh") == c.mesh and p.get("primitive") == c.primitive]
        if not at:
            raise StepError(f"{c.where}: {doc['file']} has no mesh {c.mesh} with a primitive {c.primitive} in its scene (reference_* nodes are left out)")
        if len(at) > 1:
            raise StepError(f"{c.where}: mesh {c.mesh} of {doc['file']} is used by {len(at)} nodes: cloth is one primitive in one place, make the copies meshes of their own")
        pi = at[0]
        prim = doc["primitives"][pi]
        if prim.get("morphs"):
            raise StepError(f"{c.where}: the primitive has morph targets ({', '.join(sorted(prim['morphs']))}): cloth with morph targets is not written in this version")
        if target is not None and target.joint_count < len(target):  # a set's bones that all swing are not in the pose the cloth's simulation reads
            beyond = next((j for inf in prim["influences"] for j, _ in inf if j >= target.joint_count), None)
            if beyond is not None:
                raise StepError(f"{c.where}: the cloth is weighted to {target.names[beyond]!r}, which swings by itself, and cloth follows the animated pose only: "
                                "weight it to the player's bones, or give the set one bone that does not swing (it then has a pose of its own)")
        sw_hits = {}
        for v, inf in enumerate((prim.get("influences") or []) if swinging else []):
            for j, _ in inf:
                if j in swinging:
                    first_v, count = sw_hits.get(j, (v, 0))
                    sw_hits[j] = (first_v, count + 1)
        for j, (first_v, count) in sw_hits.items():
            warns.append(f"{c.where}: {count} vertex(es) (first: vertex {first_v}) weighted to joint {target.names[j]!r}, which swings in {swinging[j]}: "
                         "cooked as asked, but the cloth's simulation skin follows the joint's animated pose, not the swing")
        try:
            mesh = PH.physical_mesh(c, prim["positions"], prim["indices"], prim.get("influences") if target is not None else None)
            result = FB.cook(mesh.positions, mesh.triangles, mesh.pin, c.mass_kg)
            res = FB.mesh_resource(mesh, result, prim["positions"], lod0[pi]["uvs"], prim["indices"], skin=mesh.influences if target is not None else None,
                                   shapes=shapes)
        except PH.PhysicsError as e:
            raise StepError(str(e)) from e
        except FB.FabricError as e:
            raise StepError(f"{c.where}: {e}") from e
        meshes.append(FB.cloth_mesh(c, res))
        primitives[pi] = ci + 1
    if moves is not None:
        warns.append(f"{where}.cloth: the model was shaped in a pose (\"shapedInPose\"), and the cloth's lengths are measured on it in the skeleton's rest pose: "
                     "where the cloth hangs between several bones it can be longer or shorter than you modeled it")
    colliders = _colliders(physics, target, offset, moves, warns)
    return RM.cloth_block(meshes, primitives, colliders, target is not None), warns


def taken_chains(plan, weighted):
    """The chains of a plan that a model has whose vertices hang on the joints `weighted`, None for none: its own, and of a bone set's lines, which are every
    model's of the set, the ones it has weight on."""
    kept = [x for x in plan.chains if not x[0].from_set or not weighted.isdisjoint(x[1])]
    return CH.Plan(kept) if kept else None


def chain_palette(weighted, plan):
    """chains.palette of a model whose vertices hang on the joints `weighted`."""
    return CH.palette([[{"influences": [[(j, 1) for j in weighted]]}]], plan)


def _chains(t, physics, target, attach, weighted, features, global_scale, mod, animated, moves=None):
    """The bone chains of a model step (cook/chains.py): its palette, ChainData and warnings, for rendermodel.build. weighted: the joints that carry weight."""
    where = physics.where
    try:
        FT.require(PH.CHAINS, features, f"{where}.chains")
    except FT.FeatureOff as e:
        raise StepError(str(e)) from e
    problems = RM.layout_problems(t, "chains2")
    if problems:
        raise StepError(f"{where}.chains: this game's chain types differ from the ones this cook writes ({problems[0]}{f'; {len(problems) - 1} more' if len(problems) > 1 else ''}): "
                        "it writes no chains for this build. The mod's other models cook as before")
    if target is None:
        raise StepError(f"{where}.chains: bone chains swing joints of the model's skeleton: the model is not skinned (name its \"skeleton\")")
    if attach is not None and not all(c.from_set for c in physics.chains):
        raise StepError(f"{where}.chains: the model is attached to one joint (\"attach\"), so no vertex follows a chain's joints")
    warns = []
    if global_scale not in (None, 1.0):
        warns.append(f"{where}.chains: the model's globalScale is {global_scale:g}: chains are known to work at scale 1; non-unit scale is untested with chains")
    try:
        plan = CH.plan(physics, target, where)
        said, plan = plan.warnings, taken_chains(plan, weighted)
        if plan is None:
            return None
        # What is said of a bone set's line was said of the set
        warns.extend(w for w in said if any(w.startswith(f"{c.where}:") for c, _, _ in plan.chains if not c.from_set))
        for j in plan.simulated:
            name = target.names[j]
            if name in (animated or {}):
                c = next(c for c, path, _ in plan.chains if j in path)
                warns.append(f"{c.where}: joint {name!r} swings in this chain and {animated[name][0]} animates it: "
                             "cooked as asked, but the game simulates swinging joints instead of playing their clip channels")
        smap, index = chain_palette(weighted, plan)
        data, report, data_warns = CH.chain_data(plan, target, index, mod, physics.model)
        warns.extend(data_warns)
        swinging = {j: c.where for c, path, _ in plan.chains for j in path}
        cols = []
        for c, _, _ in plan.chains:
            col, cw = _chain_collider(c, target, swinging, moves)
            cols.append(col)
            warns.extend(cw)
        data["chainColliders"] = cols
    except CH.ChainError as e:
        raise StepError(str(e)) from e
    ordinary = smap[:len(smap) - len(plan.simulated)]
    return {"data": data, "smap": smap, "model_index": index, "report": report, "palette": ordinary + plan.simulated, "swinging": swinging, "warnings": warns}


def _bound(k, t, gltf_files, target, attach, shared, sources=None, shaped_in_pose=False):
    """A model step's glTF files, bound to its skeleton. sources: a set that takes the files beside them that were read. shaped_in_pose: as model's.
    -> (docs, the joint "attach" names, warnings)"""
    docs = [gltf.read(f, sources=sources, check_vertices=RM.check_vertices) for f in gltf_files]
    warnings = []
    if attach is not None and target is None:
        raise StepError(f"attach: {attach!r} is a joint of a skeleton: name it with \"skeleton\" in the step")
    if shaped_in_pose and (target is None or attach is not None):
        raise StepError(SHAPED_NEEDS)
    joint = shared.once(("joint", target.guid, attach), lambda: attach_joint(k, t, target, attach)) if attach is not None else None
    for doc in docs:
        skinned = any("skin" in p for p in doc["primitives"])
        if joint is not None:
            warnings += SK.attach(doc, target, joint)
        elif target is not None:
            warnings += SK.bind(doc, target, shaped_in_pose)
        elif skinned:
            raise StepError(f"{doc['file']} has a skinned mesh: name its skeleton with \"skeleton\" in the step")
    return docs, joint, warnings


def _exact_box(lods):
    """The box of a model's vertices in game space, which a body of the mod's own is sized and aimed at by."""
    mn, mx = G.bounds([q for lod in lods for p in lod for q in p["positions"]])
    return {"min": dict(zip("xyz", map(float, mn))), "max": dict(zip("xyz", map(float, mx)))}


def _own_physics(physics):
    """A model's physics without a bone set's lines, which are said of the set and asked for by nothing else."""
    return replace(physics, chains=tuple(c for c in physics.chains if not c.from_set)) if physics is not None else None


def _asked(side, attach, physics):
    """What the side file says of the step beside the model itself."""
    if attach is not None:
        side["attach"] = str(attach)
    asked = _own_physics(physics)
    if asked is not None and (asked.cloth or asked.chains):  # what Kiln.Blocks checks a body's cloth and chains against (physics.spec_hash): a body asks for what was cooked, or is refused
        side["physics"] = {"spec": PH.spec_hash(asked), "cloth": len(asked.cloth), "chains": len(asked.chains)}
        if asked.cloth and side.get("morphs"):  # the cloth has a row for each shape: without this Kiln cooks the mod again (kiln-manage cook.rs)
            side["physics"]["shapeRows"] = len(side["morphs"])
    return json.dumps(side, indent=1).encode() + b"\n"


def server_side(k, t, gltf_files, guid, name, target, attach=None, physics=None, shared=None, sources=None, shaped_in_pose=False):
    """<stem>.model.json as a dedicated server writes it, which makes no model: what Kiln.Blocks reads of it to define a body (its id, skeleton,
    exact box, and the cloth and chains it was asked for), worked out from the same files in the same way as a client's cook does (model). The
    creature's template carries the box, so without it the server could not define a creature its players have. sources: as model's."""
    shared = shared or Shared()

    def box():
        docs, _, _ = _bound(k, t, gltf_files, target, attach, shared, sources=sources, shaped_in_pose=shaped_in_pose)
        return _exact_box([[RM.prepare(p) for p in doc["primitives"]] for doc in docs])
    exact_box = shared.once(("box", tuple(gltf_files), _target_id(target), repr(attach), bool(shaped_in_pose)), box)
    return _asked({"format": 1, "tool": "modelcook", "guid": guid, "name": name, "skeleton": target.guid, "boundingBox": exact_box, "skipped": "server"},
                  attach, physics)


def model(k, t, gltf_files, base, guid=None, mode=None, name=None, material=None, material_map=None,
          pixel_sizes=None, stem=None, subdir="cooked", target=None, global_scale=None, own_materials=None, attach=None,
          physics=None, features=frozenset(), mod=None, animated=None, sources=None, bounds=None, shared=None, mesh=None, shaped_in_pose=False):
    """glTF (one file per LOD, LOD 0 first) -> RenderModel .bin + renderData .blob. `base` is a game model whose materials are the defaults, or None. With `target`
    (a skin.Target) the model is skinned on that skeleton, and with `attach` too (a slot's name or j<index>) rigid on one of its joints. Morph targets named as keen::BlendShapeFlags
    become blend shapes. own_materials {"blocks", "mod"}: the mod's MaterialBlocks, which material and material_map may name.
    physics: the model's physics.ModelPhysics (cloth: one LOD, no morph target on a cloth primitive; chains: a skeleton of the
    mod's own); features: the cook features the recipe turns on (cook/features.py), which have to include the ones the physics needs. mod: the
    mod's id (a chain's GUID follows from it); animated: {joint name: [clip, ...]} of the clips cooked for this skeleton: a swinging
    joint in one is warned about. bounds: {"min", "max"} in the file's axes that the model's stored box, spheres and radius are widened to (rendermodel.build);
    the side file keeps the exact box, which creature blocks size and aim by. shared: the cook's reuse.Shared; mesh: this step's mesh_id(), so the
    looks of one mesh read, bind, build and check it once. Without them every call starts from the files. sources: a set that takes the files beside the
    glTF its numbers were read from (a .bin), also those of a mesh an earlier look read. shaped_in_pose: the model was shaped in the pose its file is
    bound in, not the skeleton's rest pose, and is stored in the rest pose (skin._to_rest); its boxes are the stored model's.
    Returns (files {relative name: bytes}, entries, report)."""
    shared = shared or Shared()
    if physics is not None and physics.cloth and len(gltf_files) > 1:
        raise StepError(f"{physics.where}.cloth: the model has {len(gltf_files) - 1} more LOD file(s): a model with cloth has one LOD in this version")
    th = t.get("keen::RenderModel")["hash"]
    base_desc, base_key = {"materials": []}, None
    if base is not None:
        base_key = ResourceKey(base, th, 0)
        if not k.has(base_key):
            raise StepError(f"base {base} is not a keen::RenderModel of this game")
        base_desc = shared.once(("model", base_key), lambda: Decoder(t).decode(th, k.read(base_key)))
    elif not guid:
        raise StepError("a model step without a base needs a guid")
    out_guid, mode = model_identity(guid, base_key.guid if base_key else None, mode)
    if mode == "override" and not k.has(ResourceKey(out_guid, th, 0)):
        raise StepError(f"mode override: {out_guid} is not a game RenderModel")
    if mode == "new" and k.by_guid(out_guid):
        raise StepError(f"mode new: {out_guid} already names a game resource")
    mmap = dict(material_map or {})
    slots, materials = {}, []

    def slot_for(prim):
        key = prim["material_name"] if prim["material_name"] is not None else f"#{prim['material']}"
        if key not in slots:
            slot_of(key)
        return slots[key]

    def slot_of(key):
        g = mmap.get(key) or material or (base_desc["materials"] and base_desc["materials"][min(len(slots), len(base_desc["materials"]) - 1)]["material"])
        if not g:
            raise StepError(f"glTF material {key!r} has no game material: give \"material\", \"materialMap\" or a \"base\" model")
        slots[key] = len(materials)
        materials.append(_material_entry(k, t, g, base_desc["materials"], own_materials, shared))

    made = shared.mesh(mesh) if mesh is not None else None
    if made is not None:  # the parts are read: this step's materials, in the slots they have
        for key in made.slot_keys:
            slot_of(key)
        made = shared.mesh(mesh, RM.half_slots(materials))
        if made is None:  # another look's materials draw them, in other vertex formats: a mesh of its own
            slots.clear()
            materials.clear()
    packed = shared.compiled.take(mesh) if made is None and shared.compiled else None
    if packed is not None:
        docs, joint, warnings, read = packed.docs, packed.joint, packed.warnings, packed.read
        lods = [doc["primitives"] for doc in docs]
        for lod in lods:
            for p in lod:
                p["material_slot"] = slot_for(p)
        if RM.half_slots(materials):  # transparent surfaces use a different vertex format
            packed = None
            slots.clear()
            materials.clear()
    if made is None and packed is None:
        read = set()
        docs, joint, warnings = _bound(k, t, gltf_files, target, attach, shared, sources=read, shaped_in_pose=shaped_in_pose)
        lods = []
        for doc in docs:
            lod = []
            for prim in doc["primitives"]:
                p = RM.prepare(prim)
                p["material_slot"] = slot_for(prim)
                lod.append(p)
            lods.append(lod)
    elif made is not None:
        docs, lods, joint, target, warnings, read = made.docs, made.lods, made.joint, made.target, list(made.warnings), made.read
        packed = made.packed
    if sources is not None:
        sources |= read
    warnings += [w for w in SK.check_limits(lods, pixel_sizes, materials, skinned=target is not None) if w not in warnings]
    if physics is not None:
        warnings += [w for w in PH.warnings(_own_physics(physics)) if w not in warnings]
    name = name or Path(gltf_files[0]).stem
    if made is None:
        morphs = []
        if target is not None:
            morphs, more = SK.morph_names(lods)
            warnings += more
        elif any(p.get("morphs") for lod in lods for p in lod):
            warnings.append("morph targets are left out: the game raises them on worn models only, which name a \"skeleton\"")
    else:
        morphs = made.morphs
    if target is not None:
        see_through = next((m["material"] for m in materials if m["renderEffectId"] in RM.HALF_EFFECTS), None)
        if see_through:  # its vertices are positions alone (format P): no room for joints and weights
            raise StepError(f"material {see_through} is transparent: a transparent material draws on rigid models only, and this step names a \"skeleton\"")
        warnings += [w for w in dict.fromkeys(f"material {m['material']} has effect {m['renderEffectId']}: cooked, but not known to work, every skinned model of the game uses Pbr"
                                              for m in materials if m["renderEffectId"] != "Pbr") if w not in warnings]
    if made is None:
        skin = None
        if target is not None:
            if global_scale is None:
                of = target.game_guid or target.guid  # a bone set's skeleton is the player's size
                global_scale = base_desc["globalScale"] if base_desc.get("hierarchy") == target.guid else \
                    shared.once(("scale", of), lambda: global_scale_of(k, t, of)) if k.by_guid(of) else 1.0
            skin = {"hierarchy": target.guid, "hierarchyJointCount": target.joint_count, "globalScale": global_scale}
        moves = SK.rest_moves(docs[0], target) if shaped_in_pose and physics is not None else None
        chains = None
        if physics is not None and physics.chains:
            weighted = set(packed.weighted) if packed else {j for lod in lods for p in lod for inf in p.get("influences", ()) for j, _ in inf}
            chains = _chains(t, physics, target, attach, weighted, features, global_scale, mod, animated, moves)
        if chains:
            warnings += [w for w in chains["warnings"] if w not in warnings]
        attach_offset = (-target.bind[joint][0][3], target.bind[joint][1][3], target.bind[joint][2][3]) if joint is not None else (0.0, 0.0, 0.0)  # as skin.attach
        cloth, cloth_warnings = _cloth(t, docs[0], lods[0], physics, target, features, global_scale, chains["swinging"] if chains else None, attach_offset, moves, len(morphs)) \
            if physics is not None and physics.cloth else (None, [])
        warnings += [w for w in cloth_warnings if w not in warnings]
        exact_box = {"min": RM._vec(packed.lo), "max": RM._vec(packed.hi)} if packed else _exact_box(lods)
        if bounds and joint is not None:  # "bounds" is in the file's axes, and an attached model's file has its origin at the joint
            bounds = {side: [float(v) + o for v, o in zip(bounds[side], attach_offset)] for side in ("min", "max")}
        desc, blob = RM.build(lods, materials, base_desc, name, pixel_sizes, skin=skin, morphs=morphs, cloth=cloth, chains=chains, bounds=bounds, packed=packed)
        made = Mesh(docs=docs, lods=lods, joint=joint, target=target, warnings=list(warnings), slot_keys=list(slots), morphs=morphs, cloth=cloth,
                    chains=chains, exact_box=exact_box, desc=desc, blob=blob, bounds=bounds, read=read, half=RM.half_slots(materials), packed=packed)
        if mesh is not None:
            shared.keep(mesh, made)
    else:
        cloth, chains, exact_box, blob, bounds = made.cloth, made.chains, made.exact_box, made.blob, made.bounds
        desc = dict(made.desc, materials=materials, debugName=name)  # all of a RenderModel that the looks of one mesh differ in
    data = RM.encode(t, desc)
    stem = stem or name
    fb, fo = f"{subdir}/{stem}.bin", f"{subdir}/{stem}.blob"
    own_guids = {m["material"] for m in materials if not k.has(ResourceKey(m["material"], t.get("keen::RenderMaterialResource")["hash"], 0))} if own_materials else ()
    report = validate(k, t, data, blob, against=base_key.guid if base_key else None, gltf_docs=docs, target=target, own_materials=own_guids,
                      palette=chains["palette"] if chains else None, memo=made.memo, packed=packed)
    failed = sorted(c for c, ok in report["checks"].items() if c.startswith(("cloth_", "chain_")) and not ok)
    if failed:  # physics the game would read wrong is not written: no file of this model leaves the step
        raise StepError(f"{(physics.where + ': ') if physics is not None else ''}the cooked model's cloth or chains did not read back as written "
                        f"({', '.join(failed)}): nothing of it is written. This is a bug of the cook: please report it with the model")
    if report["faces_away"] is not None and report["faces_away"] >= AWAY:
        warnings = warnings + [f"{report['faces_away']:.0%} of the faces point away from their normals: cooked as it is. If the model looks inside out or has "
                               "holes in the game, turn those faces round or recalculate the normals"]
    report.update({"op": "model", "guid": out_guid, "mode": mode, "base": base_key.guid if base_key else None, "bin": fb, "blob": fo,
                   "bin_size": len(data), "blob_size": len(blob), "content_hash": desc["renderData"]["hash"],
                   "materials": materials, "warnings": warnings})
    if any(m["renderEffectId"] == "Grid" and m["material"] in own_guids for m in materials):
        report["usesGridBlock"] = True
    if cloth:
        report["cloth"] = {"meshes": [{"particles": m["data"]["fabric"]["numParticles"], "renderVertices": len(m["data"]["renderPositions"]),
                                       "phases": len(m["data"]["fabric"]["sets"]), "pinned": len(m["data"]["skinnedVertexIndices"])} for m in cloth["data"]["meshes"]],
                           "spheres": len(cloth["collider"]["spheres"]), "capsules": len(cloth["collider"]["capsules"]), "skinned": cloth["data"]["hasSkinning"]}
    if chains:
        report["chains"] = chains["report"]
    if bounds:
        report["bounds"] = desc["boundingBox"]  # the box that is stored: the exact one, widened
    entries = model_entries(out_guid, mode, fb, fo)
    files = {fb: data, fo: blob}
    if target is not None:
        side = {"format": 1, "tool": "modelcook", "guid": out_guid, "name": name, "skeleton": target.guid, "joints": desc["skinningMap"], "lods": len(desc["lods"]),
                "materials": [m["material"] for m in materials], "boundingBox": exact_box, "globalScale": desc["globalScale"], "morphs": morphs}
        if target.bone_set is not None:  # which set it was cooked for, which Kiln.Blocks checks a look against
            side["boneSet"] = target.bone_set
        files[f"{subdir}/{stem}.model.json"] = _asked(side, attach, physics)
    return files, entries, report


def visual(k, t, base, model_guid, guid, name=None, stem=None, subdir="cooked"):
    """A new visual template: a copy of a vanilla keen::ecs::TemplateResource (an item's equipment.visualEntity)
    whose single ecs::ModelResource points at `model_guid`."""
    th = t.get("keen::ecs::TemplateResource")["hash"]
    key = ResourceKey(base, th, 0)
    if not k.has(key):
        raise StepError(f"{base} is not a keen::ecs::TemplateResource")
    guid = _norm_guid(guid)
    if k.by_guid(guid):
        raise StepError(f"{guid} already names a game resource: pick a new GUID")
    dec = Decoder(t)
    v = dec.decode(th, k.read(key))
    swapped = 0
    for c in v["components"]:
        if c and c.get("$type") == "keen::ecs::ModelResource":
            c["value"]["model"] = _norm_guid(model_guid)
            swapped += 1
    if swapped != 1:
        raise StepError(f"template {key.guid} has {swapped} ModelResource components (expected 1)")
    v["name"] = name or v["name"] + "_Kiln"
    data = Encoder(t).encode(th, v)
    ok = Encoder(t).encode(th, dec.decode(th, data)) == data
    stem = stem or v["name"]
    fb = f"{subdir}/{stem}.bin"
    report = {"op": "visual", "guid": guid, "name": v["name"], "model": _norm_guid(model_guid), "base": key.guid,
              "components": [c["$type"] for c in v["components"] if c], "bin": fb, "bin_size": len(data),
              "checks": {"reencodes_byte_exact": ok}, "ok": ok}
    entries = [{"kind": "resource", "guid": guid, "type": "keen::ecs::TemplateResource", "part": 0, "file": fb,
                "mode": "new"}]
    return {fb: data}, entries, report


def gltf_blocks(gltf_file, mod_dir, stem, out, *, sources=None, mapped=()):
    """The glTF's own materials as MaterialBlocks: the file of blocks and any PNGs embedded in it, for kiln.vfx to build at boot.
    -> ({glTF material: block name}, {block name: block}, files {path relative to the mod: bytes}, warnings)."""
    try:
        names, blocks, images, warnings = MB.from_gltf(gltf_file, mod_dir, stem, out, sources=sources, mapped=mapped)
    except MB.MaterialError as e:
        raise StepError(str(e)) from e
    # Write even an empty set when the last default was mapped away. Boot would still see the previous file.
    files = dict(images)
    files[f"blocks/{stem}.materials.json"] = MB.blocks_file(blocks, Path(gltf_file).name).encode()
    return names, blocks, files, warnings


def region(k, t, spec, subdir="cooked", shared=None, say=None):
    """A region of the game's body that a mod hides (cook/region.py, the "bodyRegions" blocks): one file per model of its slot. It serves nothing through kiln.assets,
    so it has no entries: kiln.visuals reads the files of a mod's assets/cooked. Returns (files {relative name: bytes}, [], report)."""
    from . import region as RG
    try:
        files, report = RG.cook(k, t, spec, shared, say)
    except RG.RegionError as e:
        raise StepError(str(e)) from e
    return {f"{subdir}/{name}": data for name, data in files.items()}, [], report


def sha256(b):
    return hashlib.sha256(b).hexdigest()
