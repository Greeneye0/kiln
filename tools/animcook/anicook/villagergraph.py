# SPDX-License-Identifier: MIT
"""The player's melee, block, hit, stun and die machines and the tools' harvest states merged into the villager's animation graph, so
a villager on the player's skeleton can play the player's own combat moves (villager combat, docs/re/villager-combat.md §4.2) and a
chop (docs/kiln/services/villager-moves.md, the harvest swing). The reference for the native merge
(native/services/playeranim/villager.cpp), which is compared with this one byte for byte: every step below is written in the order a
port follows.

    merge(villager_raw, player_raw, types) -> (merged villager graph bytes or None, report)

The villager graph 402df515 belongs to the game's villagers alone (39 templates on the player's skeleton 87b29df6). Its machine Main
has room for a few global transitions but not one per combat state, so the combat states go in as one nested machine, the way the
player's graph nests its melee machines:
 1. the villager's root machine (Main, no parent) and the player's states of TRANSPLANT, each with the global transition of its machine
    that enters it (the first one), and the player's overlay machine OVERLAY (the hit flinch of the player's HitReactionBehavior);
    the two graphs on one skeleton.
 2. copies: every node reached from those states, their entry conditions and the overlay machine through REFS (parent links not
    followed), in the player's node order, each keeping its id and every field, but the transplanted states' parentStateMachineId (the
    new machine) and the overlay machine's parentStateMachineStateId (the new wrapper state).
 3. Kiln's nodes, ids FNV-1a-32 of "kiln.villager.<role>": the nested machine (a copy of Main: the transplanted states, entered from
    the first, their global transitions copied as they are), the layer (a copy of the villager's own additive layer over Main: the
    overlay over the nested machine), its PoseResult (a copy of the player's first), the wrapper state in Main (a copy of the player's
    melee state) and its entry list (a copy of the player's first IdParameterEqualsConstantList: every id that enters a transplanted
    state, in TRANSPLANT order, each once).
 4. Main: the wrapper appended to its states, one global transition on the list (a copy of the one that enters the player's melee
    state) appended to its own.
 5. the copies, then Kiln's nodes (machine, layer, pose, wrapper, list) go just before Main.
 6. the graph's inputs: every float, uint, int, bool and id input the player's graph declares and the villager's does not, appended in
    the player's order; usedInputIds is the game's rule over the merged nodes (every IdParameterEqualsConstant value and
    IdParameterEqualsConstantList value, node by node; the game's own graph must follow it); the player's syncNodes between two copies,
    appended in its order.
 7. fails closed: a name not found once, an id of the copies or Kiln's taken in the villager's graph, an entry id the villager's graph
    already compares, a missing field, a graph that does not encode back to its own bytes, a merged graph that fails validate(): no graph.
    used_rule / inputs / syncNodes follow; the villager's own nodes stay byte for byte, except Main (whose states and global
    transitions grow, and whose Run global transition accepts Sprint too when absent), Walk's SelectPoseByBool (whose male and female
    inputs become speed-driven Walk-to-Run-to-Sprint BlendSpace_1D nodes on the game's smoothed speed parameter 0x251ea4f4) and Run's
    SelectPoseByBool (whose male and female inputs become speed-driven Run-to-Sprint BlendSpace_1D nodes synced with Walk's).
 8. a villager graph with one of Kiln's nodes in it is a copy that was made with these moves (a cook's copy of the game's graph has them,
    and so has a dump from a running game): it is served as it is, its bytes untouched, when the moves in it are whole: Kiln's combat nodes
    there and linked as rule 3 links them, Main entering the wrapper on the list, every id of rule 3 on the list, every transplanted
    state entered as the player's graph enters it, every node of rule 2 there. What else the copy holds or changed (states of its own,
    other blend times, its walk) is its author's. The report has "already": true and counts nothing as added."""
import copy
import hashlib
import struct

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import MAX_GLOBAL, NODE, STATE_INPUT, ZERO
from kfc.blob import DecodeError, Decoder
from kfc.blobwrite import EncodeError, Encoder
from kfc.util import fnv1a32

from . import playergraph as PG

VILLAGER_GRAPH = "402df515-5965-4b01-a17b-17d482a91af4"  # the villagers' AnimationGraphResource2_0: the resource this merge serves
GRAPH_TYPE = PG.GRAPH_TYPE
VILLAGER_MAIN = "Main"
VILLAGER_WALK = "Walk"
VILLAGER_RUN = "Run"
PLAYER_SPRINT_MACHINE = "SM_Locomotion_Sprint_FullBody"
PLAYER_SPRINT_STATE = "Sprint_F_FullBody"
WEAPON_SET_INPUT = 0x6287FE46
UNARMED_WEAPON_SET = 0x72B9B21E
# Smoothed ground speed written every tick by locomotion_animation (0x1404411ff) and lerped by client_animationgraph_input_lerp.
SPEED_INPUT = 0x251EA4F4
# State-input id emitted by locomotion_animation above sprintSpeed; 402df515 has no Sprint state, so Main/Run accepts it too.
SPRINT_INPUT = 0x25369C6D
# Exact f32 thresholds: vanilla villager walk (2.3 m/s) stays 100% Walk at 1.0x; Run (4.5 m/s, matching ClientLocomotion.runSpeed)
# plays Villager_Run at 1.125x (0.593 s); villager chase speed (7.5 m/s) blends into the player's forward Sprint (0.517 s) by 6.75 m/s.
WALK_SPEED = 2.625
RUN_SPEED = 4.5
SPRINT_SPEED = 6.75
RUN_SPEED_MULTIPLIER = 1.125
WALK_RUN_INTERP = 0.125
# The player's states that go in, in this order: (machine, state). The first is the nested machine's entry; the second holds the
# player's melee machine (one state per weapon style). The last is the tools' harvest states (since 0.2.0-dev.33.3): the player's
# SM_Use_Tools_Items_FullBody/Mine holds SM_Mine_FullBody, the axe's chop (Mine_Wood_Loop, Mine_Wood_End: the states a chop sequence
# names) and a player's ore swing (MineOre: the state locomotion_animation sets while a player is Mining; a lab saw it never written for
# a villager). Only that state: the machine's others (Sleep, Sit, ...) enter on ids the villager's own states use.
TRANSPLANT = (("SM_Idle_FullBody", "Idle_Combat_FullBody"), ("SM_Main", "Melee_Attack_FullBody"), ("SM_Main", "Block_FullBody"),
              ("SM_Main", "Hit_FullBody"), ("SM_Main", "Stun_FullBody"), ("SM_Main", "Die_FullBody"), ("SM_Main", "Die_Idle_Fullbody"),
              ("SM_Use_Tools_Items_FullBody", "Mine"))
WRAPPER_FROM = 1  # the transplanted state whose state node and entry the wrapper copies (the melee wrapper of SM_Main)
OVERLAY = "SM_Overlay"
MELEE_MACHINE = "SM_Melee_Attack_FullBody"
# VillagerFightStyle, in its order: the style's state in the player's melee machine.
STYLES = (("unarmed", "Attack_Unarmed_FullBody"), ("swordAndShield", "Attack_Sword_Shield_FullBody"), ("greatsword", "Attack_Greatsword_FullBody"),
          ("hammer", "Attack_Hammer_FullBody"), ("dualDaggers", "Attack_Dual_Daggers_FullBody"))
NAME = "kiln.villager.Combat"  # the nested machine's and the wrapper's debugName
ROLES = ("machine", "global", "layer", "pose", "wrapper", "list", "walkrun.a", "walkrun.b", "run.a", "run.b", "run.list")
PARAMS = ("floatParameters", "uintParameters", "intParameters", "boolParameters", "idParameters")
# Every field the merge reads or writes beyond playergraph's, by type.
USES = {
    GRAPH_TYPE: ("hierarchy",) + PARAMS,
    "keen::anim_graph::AnimationSpeedController": ("useInputId", "rawValueController"),
    "keen::anim_graph::AnimationSpeedControllerRawValue": ("speedMultiplier", "exposeAsPin", "inputHash"),
    NODE + "BoolOrMultipleNodeDefinition": ("id", "type", "entries"),
    NODE + "BoolNegateNodeDefinition": ("id", "type", "input"),
    NODE + "BoolParameterNodeDefinition": ("id", "type", "parameterHash"),
    NODE + "SelectPoseByBoolNodeDefinition": ("id", "type", "inputA", "inputB", "selectA"),
    NODE + "SampleAnimationClipNodeDefinition": ("animationDuration", "animation", "animationGenderAlternative", "animationHash",
                                                 "animationGenderAlternativeHash", "hasSequences", "speedController"),
    NODE + "BlendSpace_1DNodeDefinition": ("id", "type", "items", "useParameterInputPin", "parameterHash", "parameterPinInputHash",
                                           "loopMode", "additiveType", "additiveReferenceAnimation", "additiveReferenceAnimationGenderAlternative",
                                           "additiveReferenceAnimationHash", "additiveReferenceAnimationGenderAlternativeHash",
                                           "additiveReferenceFrame", "speedController", "eventBehaviour", "interpolationSpeed",
                                           "keepInputValueFixed", "circularInputValue", "allowDirectBlending", "loop",
                                           "animationContentAdditive", "preventFromRest"),
    NODE + "BlendSpace_1DItemRuntime": ("mode", "parameterValue", "applySpeedMultiplier", "animationDuration", "animation",
                                        "animationGenderAlternative", "animationHash", "animationGenderAlternativeHash",
                                        "hasSequences", "inputId"),
}


# Rule 8: Kiln's combat nodes and their kinds.
KINDS = {"machine": "StateMachine", "layer": "LayerBlend", "pose": "PoseResult", "wrapper": "StateMachineState",
         "list": "IdParameterEqualsConstantList"}


class MergeOff(PG.MergeOff):
    """The merge cannot be proven: nothing is served."""


def node_id(role):
    """Rule 3: FNV-1a-32 of "kiln.villager.<role>"."""
    return fnv1a32(f"kiln.villager.{role}".encode())


_h = PG._h


def _check_uses(types):
    try:
        PG.check_uses(types)
    except PG.MergeOff as e:
        raise MergeOff(str(e)) from None
    for tname, fields in USES.items():
        t = types.get(tname)
        if t is None:
            raise MergeOff(f"the game's reflection has no {tname}")
        have = {f["name"] for f in types.all_fields(t)}
        missing = [f for f in fields if f not in have]
        if missing:
            raise MergeOff(f"the game's {tname} has no field {', '.join(missing)} (renamed?): the merge would lose it")


def used_rule(nodes):
    """The game's usedInputIds: every IdParameterEqualsConstant value and IdParameterEqualsConstantList value, node by node."""
    out = []
    for v in nodes:
        if v["type"] == "IdParameterEqualsConstant":
            out.append(v["value"]["value"])
        elif v["type"] == "IdParameterEqualsConstantList":
            out += [x["value"] for x in v["values"]]
    return out


def _refs(v):
    """The node ids a node holds (REFS), parent links left out, in field order."""
    out = []
    for path in PG.REFS.get(v["type"], ()):
        if (v["type"], path) in PG.PARENT_REFS:
            continue
        out += [r for r in PG._get_path(v, path) if r]
    return out


def _closure(g, roots):
    """Rule 2: the ids reached from `roots` (parent links not followed), as a set; a reference to no node is MergeOff."""
    seen, todo = set(), list(roots)
    while todo:
        nid = todo.pop()
        if nid in seen:
            continue
        v = g.by_id.get(nid)
        if v is None:
            raise MergeOff(f"the player's graph has no node {_h(nid)}")
        seen.add(nid)
        todo += _refs(v)
    return seen


def _entry_ids(g, cond, where):
    """Rule 3: the state-input ids a condition enters on (IdParameterEqualsConstant, IdParameterEqualsConstantList, BoolOrMultiple of
    them), in order."""
    todo, seen, out = [cond], set(), []
    while todo:
        current = todo.pop()
        if current is None:
            raise MergeOff(f"{where}: its entry has no condition")
        nid = current["id"]["value"]
        if nid in seen:
            continue
        seen.add(nid)
        t = current["type"]
        if t in ("IdParameterEqualsConstant", "IdParameterEqualsConstantList"):
            if current["parameterHash"]["value"] != STATE_INPUT:
                raise MergeOff(f"{where}: its entry compares input {_h(current['parameterHash']['value'])}, not the state input")
            out += [current["value"]["value"]] if t == "IdParameterEqualsConstant" else [x["value"] for x in current["values"]]
        elif t == "BoolOrMultiple":
            for e in reversed(current["entries"]):
                child = g.by_id.get(e["value"])
                if child and g.pos[e["value"]] >= g.pos[nid]:
                    raise MergeOff(f"{where}: its entry points forward")
                todo.append(child)
        else:
            raise MergeOff(f"{where}: its entry is a {t}, not a compare of the state input")
    return out


def _one(found, what):
    if len(found) != 1:
        raise MergeOff(f"{what}: {'not found' if not found else f'{len(found)} of them'} in the game's graph")
    return found[0]


def _bool_key(g, nid):
    """Polarity and parameter hash of a gender SelectPoseByBool's selectA condition (BoolParameter or BoolNegate of one)."""
    v = g.by_id.get(nid)
    if v is None:
        return None
    if v["type"] == "BoolParameter":
        return (False, v["parameterHash"]["value"])
    if v["type"] == "BoolNegate":
        inner = g.by_id.get(v["input"]["value"])
        if inner is not None and inner["type"] == "BoolParameter":
            return (True, inner["parameterHash"]["value"])
    return None


def _gender_pose(gv, sname):
    """A villager state in Main whose pose is PoseResult -> SelectPoseByBool(SampleAnimationClip, SampleAnimationClip)."""
    state, _ = _one(gv.states_named(sname, VILLAGER_MAIN), f"the villager's state {VILLAGER_MAIN}/{sname}")
    where = f"the villager's state {VILLAGER_MAIN}/{sname}"
    pose = gv.by_id.get(state["poseResult"]["value"])
    if pose is None or pose["type"] != "PoseResult":
        raise MergeOff(f"{where}: its poseResult is not a PoseResult")
    sel = gv.by_id.get(pose["input"]["value"])
    if sel is None or sel["type"] != "SelectPoseByBool":
        raise MergeOff(f"{where}: its pose is not a SelectPoseByBool")
    ca, cb = gv.by_id.get(sel["inputA"]["value"]), gv.by_id.get(sel["inputB"]["value"])
    if ca is None or ca["type"] != "SampleAnimationClip" or cb is None or cb["type"] != "SampleAnimationClip":
        raise MergeOff(f"{where}: its SelectPoseByBool does not hold two SampleAnimationClips")
    key = _bool_key(gv, sel["selectA"]["value"])
    if key is None:
        raise MergeOff(f"{where}: its SelectPoseByBool condition is not a bool parameter")
    return state, pose, sel, ca, cb, key


def _sprint_clip(gp):
    """The player's forward unarmed Sprint SampleAnimationClip (male animation + female animationGenderAlternative)."""
    where = f"the player's state {PLAYER_SPRINT_MACHINE}/{PLAYER_SPRINT_STATE}"
    state, _ = _one(gp.states_named(PLAYER_SPRINT_STATE, PLAYER_SPRINT_MACHINE), where)
    pose = gp.by_id.get(state["poseResult"]["value"])
    if pose is None or pose["type"] != "PoseResult":
        raise MergeOff(f"{where}: its poseResult is not a PoseResult")
    cur = gp.by_id.get(pose["input"]["value"])
    for _ in range(8):
        if cur is None:
            raise MergeOff(f"{where}: its forward sprint clip is missing")
        t = cur["type"]
        if t == "SampleAnimationClip":
            break
        if t == "BlendSpace_1D":
            centers = [it for it in cur["items"] if it["mode"] == "Advanced" and it["parameterValue"] == 0.0 and it["inputId"]["value"] != 0]
            center = _one(centers, f"{where}: its center BlendSpace_1D item")
            cur = gp.by_id.get(center["inputId"]["value"])
        elif t == "SelectPoseByParameterId":
            if cur["parameterHash"]["value"] != WEAPON_SET_INPUT:
                raise MergeOff(f"{where}: its SelectPoseByParameterId is not on the weapon set input")
            matches = [cur["inputPoses"][i]["value"] for i, val in enumerate(cur["values"])
                       if i < len(cur["inputPoses"]) and val["value"] == UNARMED_WEAPON_SET]
            cur = gp.by_id.get(_one(matches, f"{where}: its unarmed sprint clip"))
        else:
            raise MergeOff(f"{where}: unexpected node {t} before its sprint clip")
    if cur is None or cur["type"] != "SampleAnimationClip":
        raise MergeOff(f"{where}: its forward sprint clip was not found")
    if cur["animation"] == ZERO or cur["animationGenderAlternative"] == ZERO:
        raise MergeOff(f"{where}: its sprint clip lacks male or female animation")
    return cur


def _find(gv, gp, types, already=False):
    """Rule 1. -> (Main, [(state, machine, entry)], overlay machine, villager layer over Main, loco dict; None when `already`)."""
    if gv.value["hierarchy"] != gp.value["hierarchy"]:
        raise MergeOff(f"the villager's graph is on skeleton {gv.value['hierarchy']}, the player's on {gp.value['hierarchy']}")
    main = _one([m for m in gv.machines if m["debugName"] == VILLAGER_MAIN and m["parentStateMachineStateId"]["value"] == 0],
                f"the villager's root machine {VILLAGER_MAIN}")
    picked = []
    for mname, sname in TRANSPLANT:
        state, machine = _one(gp.states_named(sname, mname), f"the player's state {mname}/{sname}")
        sid = state["id"]["value"]
        gts = [e for e in machine["globalTransitions"][:machine["numGlobalTransitions"]] if e["toState"]["value"] == sid]
        if not gts:
            raise MergeOff(f"the player's state {mname}/{sname} has no global transition")
        picked.append((state, machine, gts[0]))
    overlay = _one([m for m in gp.machines if m["debugName"] == OVERLAY], f"the player's machine {OVERLAY}")
    layers = [v for v in gv.nodes if v["type"] == "LayerBlend" and v["base"]["value"] == main["id"]["value"]]
    layer = _one(layers, f"the villager's layer over {VILLAGER_MAIN}")
    if layer["blendOptions"]["blendMode"] != "Additive":
        raise MergeOff(f"the villager's layer over {VILLAGER_MAIN} is {layer['blendOptions']['blendMode']}, not Additive")
    melee = _one([m for m in gp.machines if m["debugName"] == MELEE_MACHINE], f"the player's machine {MELEE_MACHINE}")
    for _, sname in STYLES:
        names = [gp.by_id[s["value"]]["debugName"] for s in melee["states"] if s["value"] in gp.by_id]
        if sname not in names:
            raise MergeOff(f"the player's machine {MELEE_MACHINE} has no state {sname}")
    if "IdParameterEqualsConstantList" not in gp.first or "PoseResult" not in gp.first:
        raise MergeOff("the player's graph has no IdParameterEqualsConstantList or PoseResult to copy")
    if "BlendSpace_1D" not in gv.first or not gv.first["BlendSpace_1D"]["value"]["items"]:
        raise MergeOff("the villager's graph has no BlendSpace_1D to copy")
    if already:
        return main, picked, overlay, layer, None
    _, walk_pose, walk_sel, walk_a, walk_b, walk_key = _gender_pose(gv, VILLAGER_WALK)
    run_state, run_pose, run_sel, run_a, run_b, run_key = _gender_pose(gv, VILLAGER_RUN)
    if walk_key != run_key:
        raise MergeOff(f"the villager's {VILLAGER_MAIN}/{VILLAGER_WALK} and {VILLAGER_MAIN}/{VILLAGER_RUN} select gender differently")
    wsid = walk_sel["id"]["value"]
    wpid = walk_pose["id"]["value"]
    for v in gv.nodes:
        if v["id"]["value"] != wpid and wsid in _refs(v):
            raise MergeOff(f"the villager's {VILLAGER_MAIN}/{VILLAGER_WALK} pose selector {_h(wsid)} is shared")
    rsel_id = run_sel["id"]["value"]
    rpid = run_pose["id"]["value"]
    for v in gv.nodes:
        if v["id"]["value"] != rpid and rsel_id in _refs(v):
            raise MergeOff(f"the villager's {VILLAGER_MAIN}/{VILLAGER_RUN} pose selector {_h(rsel_id)} is shared")
    if wsid == rsel_id:
        raise MergeOff(f"the villager's {VILLAGER_MAIN}/{VILLAGER_WALK} pose selector {_h(wsid)} is shared")
    sprint = _sprint_clip(gp)
    run_gt_idx = run_entry_id = None
    if SPRINT_INPUT not in gv.compared:  # Run's entry is read only when it gets Sprint: the game's own Sprint compare leaves it as it is
        rsid = run_state["id"]["value"]
        run_gts = [(i, e) for i, e in enumerate(main["globalTransitions"][:main["numGlobalTransitions"]]) if e["toState"]["value"] == rsid]
        run_gt_idx, run_gt = _one(run_gts, f"the villager's global transition to {VILLAGER_MAIN}/{VILLAGER_RUN}")
        run_cond = gv.by_id.get(run_gt["conditionNode"]["value"])
        if run_cond is None or run_cond["type"] != "IdParameterEqualsConstant" or run_cond["parameterHash"]["value"] != STATE_INPUT:
            raise MergeOff(f"the villager's {VILLAGER_MAIN}/{VILLAGER_RUN}: its entry is not a compare of the state input")
        run_entry_id = run_cond["value"]["value"]
    # inputA is taken while selectA holds: a plain gender bool (the game's female flag) puts the female clip on A, a negated one the male
    loco = {"proto_bs": gv.first["BlendSpace_1D"]["value"], "walk_sel": walk_sel, "walk_a": walk_a, "walk_b": walk_b,
            "run_sel": run_sel, "run_a": run_a, "run_b": run_b, "sprint": sprint, "a_female": not walk_key[0], "run_gt_idx": run_gt_idx,
            "run_entry_id": run_entry_id}
    return main, picked, overlay, layer, loco


def _already(gv, gp, types, report):
    """Rule 8. False when the graph holds none of Kiln's nodes; True when it holds the moves whole."""
    if not any(node_id(r) in gv.by_id for r in ROLES):
        return False
    here = {r: gv.by_id.get(node_id(r)) for r in KINDS}
    broken = "the graph holds Kiln's moves already, but not whole: "
    for r, kind in KINDS.items():
        if here[r] is None or here[r]["type"] != kind:
            raise MergeOff(f"{broken}no {kind} kiln.villager.{r}")
    main, picked, overlay, _, _ = _find(gv, gp, types, already=True)

    def entered(machine, sid, cond):
        return {"value": sid} in machine["states"] and any(e["toState"]["value"] == sid and e["conditionNode"]["value"] == cond
                                                            for e in machine["globalTransitions"][:machine["numGlobalTransitions"]])

    for r, field, to in (("wrapper", "poseResult", node_id("pose")), ("pose", "input", node_id("layer")), ("layer", "base", node_id("machine")),
                         ("layer", "layer", overlay["id"]["value"])):
        if here[r][field]["value"] != to:
            raise MergeOff(f"{broken}{field} of kiln.villager.{r} is {_h(here[r][field]['value'])}, not {_h(to)}")
    if not entered(main, node_id("wrapper"), node_id("list")):
        raise MergeOff(f"{broken}{VILLAGER_MAIN} does not enter {NAME}")
    entry_ids = []
    for state, machine, entry in picked:
        where = f"{machine['debugName']}/{state['debugName']}"
        if not entered(here["machine"], state["id"]["value"], entry["conditionNode"]["value"]):
            raise MergeOff(f"{broken}{NAME} does not enter {where} as the player's graph does")
        for x in _entry_ids(gp, gp.by_id.get(entry["conditionNode"]["value"]), f"the player's state {where}"):
            if x not in entry_ids:
                entry_ids.append(x)
    used = {x["value"] for x in here["list"]["values"]} & {x["value"] for x in gv.value["usedInputIds"]["parameterIds"]}
    for x in entry_ids:
        if x not in used:
            raise MergeOff(f"{broken}{NAME} is not entered on {_h(x)}")
    reached = _closure(gp, [x for state, _, entry in picked for x in (state["id"]["value"], entry["conditionNode"]["value"])] + [overlay["id"]["value"]])
    for v in gp.nodes:
        x = v["id"]["value"]
        if x in reached and (x not in gv.by_id or gv.by_id[x]["type"] != v["type"]):
            raise MergeOff(f"{broken}the {v['type']} {_h(x)} of the player's graph is not in it")
    report["machine"] = VILLAGER_MAIN
    report["states"] = [f"{m['debugName']}/{s['debugName']}" for s, m, _ in picked]
    report["styles"] = [k for k, _ in STYLES]
    report["entryIds"] = len(entry_ids)
    report["copies"] = len(reached)
    report["already"] = True
    return True


def _check_villager_used(gv):
    if [x["value"] for x in gv.value["usedInputIds"]["parameterIds"]] != used_rule(gv.nodes):
        raise MergeOff("the villager's usedInputIds do not follow the game's rule (every id compare, node by node)")


def validate(types, pristine, player, merged, copies, kiln, main_id, changed_parents, walk_sel_id, run_sel_id, run_gt_idx):
    """The checks of the merged graph. `copies`: the copied ids; `kiln`: Kiln's ids; `changed_parents`: {id: field} of the copies whose
    parent link was set; `walk_sel_id`/`run_sel_id`: Walk's and Run's SelectPoseByBool ids; `run_gt_idx`: Main's Run global transition
    index when updated for Sprint (else None). Raises MergeOff with the first failure."""
    try:
        _validate(types, pristine, player, merged, copies, kiln, main_id, changed_parents, walk_sel_id, run_sel_id, run_gt_idx)
    except PG.MergeOff as e:
        raise MergeOff(str(e)) from None


def _links(types, merged):
    nodes = [n["value"] for n in merged["nodeDefinitions"]]
    pos = {}
    for i, v in enumerate(nodes):
        nid = v["id"]["value"]
        if nid in pos:
            raise MergeOff(f"node id {_h(nid)} twice")
        pos[nid] = i
    gtn = set()
    for v in nodes:
        if v["type"] == "StateMachine":
            x = v["globalTransitionNodeId"]["value"]
            if x in pos or x in gtn:
                raise MergeOff(f"machine {v['debugName']}: globalTransitionNodeId {_h(x)} is not unique")
            gtn.add(x)
    for i, v in enumerate(nodes):
        for path in PG.REFS.get(v["type"], ()):
            for r in PG._get_path(v, path):
                if r == 0:
                    continue
                if r not in pos:
                    raise MergeOff(f"{v['type']} {_h(v['id']['value'])}: {path} = {_h(r)} is no node")
                if pos[r] >= i and (v["type"], path) not in PG.PARENT_REFS:
                    raise MergeOff(f"{v['type']} {_h(v['id']['value'])}: {path} points forward")
    for f in PG.HEADER_REFS:
        r = merged[f]["value"]
        if r and r not in pos:
            raise MergeOff(f"{f} = {_h(r)} is no node")
    for s in merged["syncNodes"]:
        for f in ("node1", "node2"):
            if s[f]["value"] and s[f]["value"] not in pos:
                raise MergeOff(f"syncNodes: {f} = {_h(s[f]['value'])} is no node")
    gtt = types.get(PG.GT_TYPE)
    blank = Decoder(types).decode(gtt, b"\0" * gtt["size"])
    for v in nodes:
        if v["type"] != "StateMachine":
            continue
        n = v["numGlobalTransitions"]
        if n > MAX_GLOBAL or len(v["globalTransitions"]) != MAX_GLOBAL:
            raise MergeOff(f"machine {v['debugName']}: {n} global transitions, the game holds {MAX_GLOBAL}")
        if any(e["toState"]["value"] == 0 for e in v["globalTransitions"][:n]) or any(e != blank for e in v["globalTransitions"][n:]):
            raise MergeOff(f"machine {v['debugName']}: numGlobalTransitions {n} does not match its entries")
    return nodes


def _validate(types, pristine, player, merged, copies, kiln, main_id, changed_parents, walk_sel_id, run_sel_id, run_gt_idx):
    nodes = _links(types, merged)
    # the villager's nodes: all there, in order, equal except Walk/Run's SelectPoseByBool (inputA/inputB) and Main (states/globalTransitions)
    before = pristine["nodeDefinitions"]
    added = copies | kiln
    by_pos = [n for n in merged["nodeDefinitions"] if n["value"]["id"]["value"] not in added]
    if len(by_pos) != len(before):
        raise MergeOff(f"{len(before)} nodes in the villager's graph, {len(by_pos)} of them after the merge")
    for a, b in zip(before, by_pos):
        va, vb = a["value"], b["value"]
        nid = va["id"]["value"]
        if a["$type"] != b["$type"] or nid != vb["id"]["value"]:
            raise MergeOff(f"node {_h(nid)} moved or changed its type")
        if va == vb:
            continue
        if nid == walk_sel_id or nid == run_sel_id:
            sname, role_a, role_b = (VILLAGER_WALK, "walkrun.a", "walkrun.b") if nid == walk_sel_id else (VILLAGER_RUN, "run.a", "run.b")
            for f in va:
                if f not in ("inputA", "inputB") and va[f] != vb[f]:
                    raise MergeOff(f"the villager's {VILLAGER_MAIN}/{sname}: {f} changed")
            if vb["inputA"] != {"value": node_id(role_a)} or vb["inputB"] != {"value": node_id(role_b)}:
                raise MergeOff(f"the villager's {VILLAGER_MAIN}/{sname}: its BlendSpace_1D inputs do not match Kiln's")
            continue
        if nid != main_id:
            raise MergeOff(f"the villager's {va['type']} {_h(nid)} changed")
        for f in va:
            if f not in ("states", "globalTransitions", "numGlobalTransitions") and va[f] != vb[f]:
                raise MergeOff(f"the villager's {VILLAGER_MAIN}: {f} changed")
        n = va["numGlobalTransitions"]
        gts_ok = True
        for k in range(n):
            ga, gb = va["globalTransitions"][k], vb["globalTransitions"][k]
            if run_gt_idx is not None and k == run_gt_idx:
                if any(ga[f] != gb[f] for f in ga if f != "conditionNode") or gb["conditionNode"] != {"value": node_id("run.list")}:
                    gts_ok = False
            elif ga != gb:
                gts_ok = False
        if vb["states"][:len(va["states"])] != va["states"] or not gts_ok or vb["numGlobalTransitions"] < n:
            raise MergeOff(f"the villager's {VILLAGER_MAIN}: its own states or global transitions changed")
    # the copies: the player's nodes, equal but the parent links set
    theirs = {n["value"]["id"]["value"]: n for n in player["nodeDefinitions"]}
    for n in merged["nodeDefinitions"]:
        nid = n["value"]["id"]["value"]
        if nid not in copies:
            continue
        p = theirs.get(nid)
        if p is None or p["$type"] != n["$type"]:
            raise MergeOff(f"copy {_h(nid)} is no node of the player's graph")
        field = changed_parents.get(nid)
        for f in p["value"]:
            if f != field and p["value"][f] != n["value"][f]:
                raise MergeOff(f"copy {p['value']['type']} {_h(nid)}: {f} differs from the player's")
        if set(p["value"]) != set(n["value"]):
            raise MergeOff(f"copy {p['value']['type']} {_h(nid)}: its fields differ from the player's")
    for f in pristine:
        if f in ("nodeDefinitions", "usedInputIds", "syncNodes") + PARAMS:
            continue
        if pristine[f] != merged[f]:
            raise MergeOff(f"the graph's {f} changed")
    for f in ("usedInputIds", "syncNodes") + PARAMS:
        a, b = (pristine[f], merged[f]) if f == "syncNodes" else (pristine[f]["parameterIds"], merged[f]["parameterIds"])
        if b[:len(a)] != a:
            raise MergeOff(f"{f} lost or reordered entries")
    if [x["value"] for x in merged["usedInputIds"]["parameterIds"]] != used_rule(nodes):
        raise MergeOff("usedInputIds do not follow the game's rule after the merge")
    for n in merged["nodeDefinitions"]:
        nid = n["value"]["id"]["value"]
        if nid in kiln or nid == main_id or nid == walk_sel_id or nid == run_sel_id:
            PG.check_shape(types, types.get(n["$type"]), n["value"], f"{n['value']['type']} {_h(nid)}")
    for s in merged["syncNodes"]:
        PG.check_shape(types, types.get(NODE + "SyncNodesItem_Runtime"), s, "syncNodes")
    for f in ("usedInputIds",) + PARAMS:
        PG.check_shape(types, types.get(NODE + "ParameterList"), merged[f], f)


def _new_report():
    return {"format": 1, "graph": "off", "reason": None, "graphHash": "0" * 16, "machine": None, "states": [], "styles": [],
            "entryIds": 0, "nodesAdded": 0, "copies": 0, "inputs": {f: 0 for f in PARAMS}, "usedInputIds": 0,
            "syncNodes": {"added": 0, "dropped": 0}, "genderAlternatives": 0, "bytes": {"before": None, "after": None}}


def _finish(report, graph, reason=None, raw=None, out=None):
    report["graph"], report["reason"] = graph, reason
    if graph != "merged":
        fresh = _new_report()
        for k in ("machine", "states", "styles", "entryIds", "nodesAdded", "copies", "inputs", "usedInputIds", "syncNodes", "genderAlternatives"):
            report[k] = fresh[k]
    report["graphHash"] = PG.graph_hash(out if graph == "merged" else None)
    report["bytes"] = {"before": len(raw) if isinstance(raw, (bytes, bytearray)) else None, "after": len(out) if graph == "merged" else None}
    return (out if graph == "merged" else None), report


# Ranged overlays are driven by SetAnimationOverlayEvent even when Main is still in Idle.
# Use the player's two blend modes (including the wand's upper-body mask) over the finished
# villager pose. This separate pass can also extend a graph with the 33.x merge already in it.
def _ranged(types, value, gp, report):
    places = gp.states_named("Ranged_FullBody", "SM_GroundedLocomotion")
    layers = ("SM_Ranged_Attack_Additive", "SM_UpperBodyOverride")
    if not places and not any(m["debugName"] in layers for m in gp.machines):
        return  # older player graph with no ranged states
    gv = PG.Graph(value)
    state, parent = _one(places, "the player's grounded ranged state")
    sid = state["id"]["value"]
    entry = _one([gt for gt in parent["globalTransitions"][:parent["numGlobalTransitions"]] if gt["toState"] == state["id"]],
                 "the player's grounded ranged transition")
    cond = entry["conditionNode"]["value"]
    keys = list(dict.fromkeys(_entry_ids(gp, gp.by_id.get(cond), "the player's grounded ranged state")))
    machines = [_one([m for m in gp.machines if m["debugName"] == name], f"the player's machine {name}") for name in layers]
    roots = [m["id"]["value"] for m in machines]
    if any(m["parentStateMachineStateId"]["value"] for m in machines):
        raise MergeOff("the player's ranged layers are not root machines")
    reached = _closure(gp, [sid, cond] + roots)
    # The moving pickaxe overlay uses the pose already copied with the full-body Mine.
    # Share that cache only if every node still means exactly the same thing.
    for mid in roots:
        for x in _closure(gp, [mid]):
            v = gp.by_id[x]
            if v["type"] == "SaveCachedPose" and v.get("debugName") == "Mining" and x in gv.by_id:
                shared = _closure(gp, [x])
                if any(gv.by_id.get(y) != gp.by_id[y] for y in shared):
                    raise MergeOff("the villager's mining pose differs from the player's")
                reached -= shared
    # Give ranged its own entry in Main. Appending it to the combat machine
    # would shift mod poses next to Block or Hit compared with their 33.x indices.
    combat = gv.by_id[gv.by_id[node_id("wrapper")]["parentStateMachineId"]["value"]]
    root = gv.by_id[value["rootNode"]["value"]]
    if root["type"] != "PoseResult":
        raise MergeOff("the villager's root is not a pose")
    a, b = node_id("ranged"), node_id("upper")
    report["states"].append("SM_GroundedLocomotion/Ranged_FullBody")
    report["entryIds"] += len(keys)
    report["copies"] += len(reached)
    if a in gv.ids or b in gv.ids:
        if not (root["input"]["value"] == b and b in gv.by_id and a in gv.by_id and
                gv.by_id[b].get("base") == {"value": a} and gv.by_id[b].get("layer") == machines[1]["id"] and
                gv.by_id[a].get("layer") == machines[0]["id"] and entry in combat["globalTransitions"][:combat["numGlobalTransitions"]] and
                state["id"] in combat["states"] and reached <= gv.by_id.keys()):
            raise MergeOff("the villager's ranged states are incomplete")
        _links(types, value)
        return
    if (reached & gv.ids) or a in reached or b in reached or gv.compared.intersection(keys):
        raise MergeOff("the villager's graph already uses a ranged node or state id")
    n = combat["numGlobalTransitions"]
    if n >= MAX_GLOBAL:
        raise MergeOff("the villager's Main has no room for a ranged transition")
    combat["states"].append({"value": sid})
    combat["globalTransitions"][n] = copy.deepcopy(entry)
    combat["numGlobalTransitions"] += 1
    block = [copy.deepcopy(w) for w in gp.wrapped if w["value"]["id"]["value"] in reached]
    for w in block:
        if w["value"]["id"]["value"] == sid:
            w["value"]["parentStateMachineId"] = combat["id"]
    # The ordinary villager lean uses Additive/LocalSpace. For the override use the
    # player's actual layer over the UpperBodyOverride container, with its bone mask.
    lean = gv.by_id[root["input"]["value"]]
    if lean["type"] != "LayerBlend" or lean["blendOptions"]["blendMode"] != "Additive":
        raise MergeOff("the villager's lean is not an additive layer")
    upper = _one([v for v in gp.nodes if v["type"] == "LayerBlend" and
                  gp.by_id.get(v["layer"]["value"], {}).get("debugName") == "UpperBodyOverride" and
                  v["blendOptions"]["blendMode"] == "Override"], "the player's upper-body layer")
    pair = [PG._copy_of("LayerBlend", lean, id={"value": a}, base=lean["id"], layer=machines[0]["id"]),
            PG._copy_of("LayerBlend", upper, id={"value": b}, base={"value": a}, layer=machines[1]["id"])]
    root["input"] = {"value": b}
    nodes = []
    for w in gv.wrapped:
        if w["value"] is combat:
            nodes += block
        if w["value"] is root:
            nodes += pair
        nodes.append(w)
    value["nodeDefinitions"] = nodes
    used = value["usedInputIds"]
    new = [{"value": x} for x in used_rule([w["value"] for w in nodes])]
    report["usedInputIds"] += len(new) - len(used["parameterIds"])
    used["parameterIds"] = new
    for link in gp.value["syncNodes"]:
        x, y = link["node1"]["value"], link["node2"]["value"]
        if x in reached or y in reached:
            if x in reached and y in reached:
                value["syncNodes"].append(copy.deepcopy(link))
                report["syncNodes"]["added"] += 1
            else:
                report["syncNodes"]["dropped"] += 1
    report["nodesAdded"] += len(block) + len(pair)
    report.pop("already", None)
    _links(types, value)


def merge(villager_raw, player_raw, types):
    """`villager_raw`, `player_raw`: the game's two graphs as bytes (None: not there). -> (merged villager graph or None, report)."""
    report = _new_report()
    if villager_raw is None:
        return _finish(report, "off", "the villager's graph is not there")
    if player_raw is None:
        return _finish(report, "off", "the player's graph is not there", raw=villager_raw)
    dec, enc = Decoder(types, max_array=PG.MAX_ARRAY), Encoder(types)
    try:
        if types.get(GRAPH_TYPE) is None:
            raise MergeOff(f"the reflection has no {GRAPH_TYPE}")
        _check_uses(types)
        value = dec.decode(GRAPH_TYPE, villager_raw)
        if enc.encode(GRAPH_TYPE, value) != villager_raw:
            raise MergeOff("the villager's graph does not encode back to its own bytes with this reflection")
        player = dec.decode(GRAPH_TYPE, player_raw)
        if enc.encode(GRAPH_TYPE, player) != player_raw:
            raise MergeOff("the player's graph does not encode back to its own bytes with this reflection")
        pristine = dec.decode(GRAPH_TYPE, villager_raw)
        try:
            gv, gp = PG.Graph(value), PG.Graph(player)
        except PG.MergeOff as e:
            raise MergeOff(str(e)) from None
        if not _already(gv, gp, types, report):
            _check_villager_used(gv)
            main, picked, overlay, layer, loco = _find(gv, gp, types)
            out = _build(gv, gp, types, main, picked, overlay, layer, loco, report)
            copies, kiln, changed, walk_sel_id, run_sel_id, run_gt_idx = out
            validate(types, pristine, player, value, copies, kiln, main["id"]["value"], changed, walk_sel_id, run_sel_id, run_gt_idx)
        _ranged(types, value, gp, report)
        merged = enc.encode(GRAPH_TYPE, value)
        back = dec.decode(GRAPH_TYPE, merged)
        if back != value or enc.encode(GRAPH_TYPE, back) != merged:
            raise MergeOff("the merged graph does not decode to itself")
    except PG.MergeOff as e:
        return _finish(report, "off", str(e), raw=villager_raw)
    except (DecodeError, EncodeError, KeyError, TypeError, ValueError, IndexError, struct.error) as e:
        return _finish(report, "off", f"{type(e).__name__}: {e}", raw=villager_raw)
    return _finish(report, "merged", raw=villager_raw, out=merged)


def _clip_item(proto_item, speed, apply_speed, clip):
    it = copy.deepcopy(proto_item)
    it["mode"] = "Regular"
    it["parameterValue"] = speed
    it["applySpeedMultiplier"] = apply_speed
    it["animationDuration"] = clip["animationDuration"]
    it["animation"] = clip["animation"]
    it["animationGenderAlternative"] = clip["animationGenderAlternative"]
    it["animationHash"] = copy.deepcopy(clip["animationHash"])
    it["animationGenderAlternativeHash"] = copy.deepcopy(clip["animationGenderAlternativeHash"])
    it["hasSequences"] = clip["hasSequences"]
    it["inputId"] = {"value": 0}
    return it


def _sprint_item(proto_item, speed, sprint_clip, female):
    it = copy.deepcopy(proto_item)
    it["mode"] = "Regular"
    it["parameterValue"] = speed
    it["applySpeedMultiplier"] = False
    it["animationDuration"] = sprint_clip["animationDuration"]
    it["animation"] = sprint_clip["animationGenderAlternative"] if female else sprint_clip["animation"]
    it["animationGenderAlternative"] = ZERO
    it["animationHash"] = copy.deepcopy(sprint_clip["animationGenderAlternativeHash"] if female else sprint_clip["animationHash"])
    it["animationGenderAlternativeHash"] = {"value": 0}
    it["hasSequences"] = sprint_clip["hasSequences"]
    it["inputId"] = {"value": 0}
    return it


def _make_loco_blend(proto_bs, nid, proto_speed, items):
    """Build a non-additive Regular BlendSpace_1D on SPEED_INPUT; items with applySpeedMultiplier=True run at RUN_SPEED_MULTIPLIER."""
    sc = copy.deepcopy(proto_speed)
    sc["useInputId"] = False
    sc["rawValueController"]["speedMultiplier"] = RUN_SPEED_MULTIPLIER
    sc["rawValueController"]["exposeAsPin"] = False
    sc["rawValueController"]["inputHash"] = {"value": 0}
    return PG._copy_of("BlendSpace_1D", proto_bs, id={"value": nid}, items=items,
                       useParameterInputPin=False, parameterHash={"value": SPEED_INPUT}, parameterPinInputHash={"value": 0},
                       loopMode="Auto", additiveType="None", additiveReferenceAnimation=ZERO,
                       additiveReferenceAnimationGenderAlternative=ZERO, additiveReferenceAnimationHash={"value": 0},
                       additiveReferenceAnimationGenderAlternativeHash={"value": 0}, additiveReferenceFrame=0,
                       speedController=sc, eventBehaviour="SendHigherPriorityEvents",
                       interpolationSpeed=WALK_RUN_INTERP, keepInputValueFixed=False, circularInputValue=False,
                       allowDirectBlending=False, loop=True, animationContentAdditive=False, preventFromRest=False)


def _build(gv, gp, types, main, picked, overlay, layer, loco, report):
    """Rules 2 to 6 on gv.value. -> (copied ids, Kiln's ids, {copy id: the parent field set}, walk_sel_id, run_sel_id, run_gt_idx or None)."""
    ids = {r: node_id(r) for r in ROLES}
    all_kiln = set(ids.values())
    if len(all_kiln) != len(ROLES):
        raise MergeOff("Kiln's node ids collide")
    add_sprint = SPRINT_INPUT not in gv.compared
    kiln = {ids[r] for r in ROLES if r != "run.list" or add_sprint}
    # rule 2
    roots = []
    for state, _, entry in picked:
        roots += [state["id"]["value"], entry["conditionNode"]["value"]]
    roots.append(overlay["id"]["value"])
    reached = _closure(gp, roots)
    order = [v for v in gp.nodes if v["id"]["value"] in reached]
    copies = {v["id"]["value"] for v in order}
    taken = gv.ids
    for v in order:
        if v["id"]["value"] in taken or v["id"]["value"] in all_kiln:
            raise MergeOff(f"the player's {v['type']} {_h(v['id']['value'])} has an id the villager's graph or Kiln's nodes use")
        if v["type"] == "StateMachine":
            x = v["globalTransitionNodeId"]["value"]
            if x in taken or x in all_kiln or x in copies:
                raise MergeOff(f"the player's machine {v['debugName']}: its globalTransitionNodeId {_h(x)} is taken")
    for r, x in ids.items():
        if x in taken:
            raise MergeOff(f"Kiln's node kiln.villager.{r} {_h(x)}: the id is taken in the villager's graph")
    entry_ids = []
    for state, machine, entry in picked:
        for x in _entry_ids(gp, gp.by_id.get(entry["conditionNode"]["value"]), f"the player's state {machine['debugName']}/{state['debugName']}"):
            if x not in entry_ids:
                entry_ids.append(x)
    for x in entry_ids:
        if x in gv.compared:
            raise MergeOff(f"the villager's graph already enters a state on {_h(x)}")
    wrapped = {w["value"]["id"]["value"]: w for w in gp.wrapped}
    block = [copy.deepcopy(wrapped[v["id"]["value"]]) for v in order]
    mine = {w["value"]["id"]["value"]: w["value"] for w in block}
    changed = {}
    for state, _, _ in picked:
        mine[state["id"]["value"]]["parentStateMachineId"] = {"value": ids["machine"]}
        changed[state["id"]["value"]] = "parentStateMachineId"
    mine[overlay["id"]["value"]]["parentStateMachineStateId"] = {"value": ids["wrapper"]}
    changed[overlay["id"]["value"]] = "parentStateMachineStateId"
    # rule 3
    gtt = types.get(PG.GT_TYPE)
    blank = Decoder(types).decode(gtt, b"\0" * gtt["size"])
    sids = [s["id"]["value"] for s, _, _ in picked]
    gts = [copy.deepcopy(e) for _, _, e in picked]
    ref = copy.deepcopy(main["transitionRefInfo"])
    ref.update(fromState=[], toState=[], duration=[])
    machine = PG._copy_of("StateMachine", main, id={"value": ids["machine"]}, states=[{"value": x} for x in [sids[0]] + sids], transitions=[],
                          transitionRefInfo=ref, entryState={"value": sids[0]}, parentStateMachineStateId={"value": ids["wrapper"]},
                          globalTransitions=gts + [copy.deepcopy(blank) for _ in range(MAX_GLOBAL - len(gts))], numGlobalTransitions=len(gts),
                          globalTransitionNodeId={"value": ids["global"]}, debugName=NAME)
    lb = PG._copy_of("LayerBlend", layer, id={"value": ids["layer"]}, base={"value": ids["machine"]}, layer={"value": overlay["id"]["value"]})
    pose = PG._copy_of("PoseResult", gp.first["PoseResult"]["value"], id={"value": ids["pose"]}, input={"value": ids["layer"]})
    wstate, _, wentry = picked[WRAPPER_FROM]
    wgt = copy.deepcopy(wentry)
    wgt["toState"], wgt["conditionNode"] = {"value": ids["wrapper"]}, {"value": ids["list"]}
    wrapper = PG._copy_of("StateMachineState", wstate, id={"value": ids["wrapper"]}, debugName=NAME, poseResult={"value": ids["pose"]},
                          parentStateMachineId={"value": main["id"]["value"]}, retriggerBlendDuration=wgt["duration"], restartOnRetrigger=False)
    lst = PG.ENTRIES["state"].new_list(gp.first["IdParameterEqualsConstantList"], ids["list"], entry_ids)
    block += [machine, lb, pose, wrapper, lst]
    proto_item = loco["proto_bs"]["items"][0]
    walkrun_a = _make_loco_blend(loco["proto_bs"], ids["walkrun.a"], loco["walk_a"]["speedController"],
                                 [_clip_item(proto_item, WALK_SPEED, False, loco["walk_a"]),
                                  _clip_item(proto_item, RUN_SPEED, True, loco["run_a"]),
                                  _sprint_item(proto_item, SPRINT_SPEED, loco["sprint"], loco["a_female"])])
    walkrun_b = _make_loco_blend(loco["proto_bs"], ids["walkrun.b"], loco["walk_b"]["speedController"],
                                 [_clip_item(proto_item, WALK_SPEED, False, loco["walk_b"]),
                                  _clip_item(proto_item, RUN_SPEED, True, loco["run_b"]),
                                  _sprint_item(proto_item, SPRINT_SPEED, loco["sprint"], not loco["a_female"])])
    walk_sel = loco["walk_sel"]
    walk_sel["inputA"] = {"value": ids["walkrun.a"]}
    walk_sel["inputB"] = {"value": ids["walkrun.b"]}
    run_a = _make_loco_blend(loco["proto_bs"], ids["run.a"], loco["run_a"]["speedController"],
                             [_clip_item(proto_item, RUN_SPEED, True, loco["run_a"]),
                              _sprint_item(proto_item, SPRINT_SPEED, loco["sprint"], loco["a_female"])])
    run_b = _make_loco_blend(loco["proto_bs"], ids["run.b"], loco["run_b"]["speedController"],
                             [_clip_item(proto_item, RUN_SPEED, True, loco["run_b"]),
                              _sprint_item(proto_item, SPRINT_SPEED, loco["sprint"], not loco["a_female"])])
    run_sel = loco["run_sel"]
    run_sel["inputA"] = {"value": ids["run.a"]}
    run_sel["inputB"] = {"value": ids["run.b"]}
    run_gt_idx = None
    if add_sprint:
        run_lst = PG.ENTRIES["state"].new_list(gp.first["IdParameterEqualsConstantList"], ids["run.list"], [loco["run_entry_id"], SPRINT_INPUT])
        block.append(run_lst)
        run_gt_idx = loco["run_gt_idx"]
        main["globalTransitions"][run_gt_idx]["conditionNode"] = {"value": ids["run.list"]}
    # rule 4
    num = main["numGlobalTransitions"]
    if num + 1 > MAX_GLOBAL:
        raise MergeOff(f"the villager's {VILLAGER_MAIN} has no room for a global transition ({num} of {MAX_GLOBAL})")
    main["states"].append({"value": ids["wrapper"]})
    main["globalTransitions"][num] = wgt
    main["numGlobalTransitions"] = num + 1
    # rule 5
    walk_sel_id = walk_sel["id"]["value"]
    run_sel_id = run_sel["id"]["value"]
    merged = []
    for n in gv.wrapped:
        nid = n["value"]["id"]["value"]
        if nid == walk_sel_id:
            merged += [walkrun_a, walkrun_b]
        if nid == run_sel_id:
            merged += [run_a, run_b]
        if nid == main["id"]["value"]:
            merged += block
        merged.append(n)
    gv.value["nodeDefinitions"] = merged
    # rule 6
    for f in PARAMS:
        have = {x["value"] for x in gv.value[f]["parameterIds"]}
        add = [copy.deepcopy(x) for x in gp.value[f]["parameterIds"] if x["value"] not in have]
        gv.value[f]["parameterIds"] += add
        report["inputs"][f] = len(add)
    if not any(x["value"] == SPEED_INPUT for x in gv.value["floatParameters"]["parameterIds"]):
        gv.value["floatParameters"]["parameterIds"].append({"value": SPEED_INPUT})
        report["inputs"]["floatParameters"] += 1
    used = gv.value["usedInputIds"]["parameterIds"]
    before = len(used)
    gv.value["usedInputIds"]["parameterIds"] = [{"value": x} for x in used_rule([n["value"] for n in merged])]
    added = dropped = 0
    for s in gp.value["syncNodes"]:
        a, b = s["node1"]["value"], s["node2"]["value"]
        if a in copies and b in copies:
            gv.value["syncNodes"].append(copy.deepcopy(s))
            added += 1
        elif a in copies or b in copies:
            dropped += 1
    st = types.get(NODE + "SyncNodesItem_Runtime")
    sync_blank = Decoder(types).decode(st, b"\0" * st["size"])
    for a_role, b_role in (("walkrun.a", "run.a"), ("walkrun.b", "run.b")):
        entry = copy.deepcopy(sync_blank)
        entry["node1"] = {"value": ids[a_role]}
        entry["node2"] = {"value": ids[b_role]}
        gv.value["syncNodes"].append(entry)
        added += 1
    gender = 0
    for v in order:
        if v["type"] == "SampleAnimationClip" and v["animationGenderAlternative"] != ZERO:
            gender += 1
        elif v["type"] == "BlendSpace_1D":
            gender += sum(1 for it in v["items"] if it["animationGenderAlternative"] != ZERO)
    report["machine"] = VILLAGER_MAIN
    report["states"] = [f"{m['debugName']}/{s['debugName']}" for s, m, _ in picked]
    report["styles"] = [k for k, _ in STYLES]
    report["entryIds"] = len(entry_ids)
    report["nodesAdded"] = len(block) + 4
    report["copies"] = len(order)
    report["usedInputIds"] = len(gv.value["usedInputIds"]["parameterIds"]) - before
    report["syncNodes"] = {"added": added, "dropped": dropped}
    report["genderAlternatives"] = gender
    return copies, kiln, changed, walk_sel_id, run_sel_id, run_gt_idx


def entry_ids(villager_merged_raw, types):
    """The state-input ids the merged villager graph enters a state on (the lookup's set), from its bytes."""
    v = Decoder(types, max_array=PG.MAX_ARRAY).decode(GRAPH_TYPE, villager_merged_raw)
    return sorted({x["value"] for x in v["usedInputIds"]["parameterIds"]})
