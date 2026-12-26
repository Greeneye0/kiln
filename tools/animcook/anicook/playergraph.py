# SPDX-License-Identifier: MIT
"""Mods' player states merged into the player's animation graph, one override for every loaded mod. The reference for the native
merge, which is compared with this one byte for byte: every step below is written in the order a port follows, and nothing in it
depends on the order mods or files are given.

    merge(raw, types, mods, clip_facts) -> (merged graph bytes or None, report)
    ClipFacts(types, mod_asset_dirs, kfc)  the facts of a clip from the mods' assets/assets.json, else from the installed game

What the merge does for a new state N whose neighbour (`like`) is L in machine M, in this order:
 1. clip: a copy of L's clip node (the first SampleAnimationClip under L's pose, depth first, POSE_INPUTS in field order) with the
    clip's GUID and hash, animationDuration = frameCount / fps (float32), root motion and hasSequences from the clip's resources,
    every gender alternative cleared, loop from the definition or the clip's flag, the additive reference = the clip itself when the
    node is not additive, the raw speed multiplier from the definition. Every other field stays L's.
 2. pose: a PoseResult over the clip; when L's PoseResult reads a LayerBlend over a UseCachedPose, over a copy of that LayerBlend
    with the clip as its layer.
 3. state: a copy of L's state node: its own id, debugName "<mod>.<name>", the new pose, retriggerBlendDuration = blendIn if given.
 4. entry: one global transition of M to N, a copy of L's first (or, L having none, duration and modes of the first local
    transition into L on an id), with duration = blendIn if given and a new condition on N's own id.
 5. local transitions: M's transitions out of L copied out of N with the same condition; those into L on L's id copied into N on a
    new condition on N's id.
 6. N's id appended to every list on the state input in the graph that holds all of L's entry ids, except L's own entry condition;
    then to usedInputIds.
 7. a SelectPoseByParameterId on the state input outside L's own pose that holds one of L's entry ids takes N's id with that pose.
 8. more than MAX_GLOBAL global transitions in M: all of M's new states go into nested machines of at most MAX_GLOBAL states each, in
    the states' order, each behind a wrapper state of M entered on the list of its states' ids. When M has fewer free global transitions
    than that takes, there is a second level: M's free ones enter outer machines of at most MAX_GLOBAL nested ones (free x 34 x 34
    states), each behind a wrapper entered on the list of all the ids below. Nested states get rule 4 in their machine and no local
    transitions. The graph as a whole has room too, shared by the machines in graph order: the game counts its state machines, saved
    poses and direct-blending blend spaces in 8 bits (MAX_COUNTED) and numbers its nodes in 16 (MAX_NODES). The second level is taken
    when it then holds more states than one level. What fits nowhere is refused; a machine with no nested one left to take puts what
    its free global transitions hold straight into M.
 9. new nodes go just before M, in the order made: per state clip, layer, pose, state, condition, then the transitions out of N, then
    for each transition into N its condition and itself; a nested machine after its states, then its pose, wrapper and list, and an
    outer one the same way after its nested ones.
10. node ids: FNV-1a-32 of "kiln.player.<mod>.<state>.<role>", nested machines "kiln.player.nest.<machine>.<group>.<role>", outer ones
    "kiln.player.nest.<machine>.outer.<number>.<role>". Group numbers count through the outer machines.
11. machines in the order of their nodes in the graph, in a machine the states by mod id, then name, as UTF-8 bytes.
12. no state accepted: "untouched", no graph.
13. a pose with a blend: instead of rule 1's clip a BlendSpace_1D by the blend's number, a copy of the graph's first one with every field that
    says what it mixes and how written; an item is a clip, or ("Advanced") the blend in it, whose node comes before. Roles "blend",
    then "blend.<item>" for the ones inside. A number the graph does not list yet goes to the end of floatParameters.
14. a pose placed by the server's clock (played once, or "timed"): first a copy of the graph's first FloatParameter, role "start", that
    reads the seconds since the pose began (graphgen.progress_id); every clip is a node of its own that reads its place from it
    (progressionPin, loopMode Auto), in a blend too: roles "clip.<item>", items "Advanced". That number goes into floatParameters.
15. a pose that begins in the stride ("sync"): its state node has syncStartTime, so the game starts its clip as far through as the state
    before was through its own. Between two states of one machine the target's flag decides; into another nested machine the flag of that
    machine's wrapper does, and into another outer one the outer wrapper's (read from the game's code, docs/re/). So when rule 8 nests,
    these states have nested and outer machines of their own, whose wrappers have the flag: after the others, numbered on from theirs.
    Both poses stand still while they are faded, so the way into such a machine takes the shortest blendIn of its states, not a neighbour's.
A neighbour has a kind (SUPPORTED): "state" (entered when the state input holds its id) or "overlay" (entered when an overlay is
active, IsOverlayActive). For an overlay neighbour the conditions of rules 4 to 6 are IsOverlayActive and IsOverlayActiveList on N's id
(the same FNV-1a of its GUID), rule 7 does not apply, nothing goes into usedInputIds, and rule 8 does not nest: states past the machine's
free global transitions are refused. Overlay states that cannot be neighbours (OverlayEntry.refusal): the rest state, a state holding a
nested machine, a state with no overlay condition of its own, a state entered on a list of overlays.
Every new node is a copy of a node of the game's graph with named fields changed, so a field the game adds is carried: the clip, layer
blend, PoseResult and state node are copies of the neighbour's, a condition is a copy of the graph's first node of its type, a nested
machine a copy of M, its wrapper a copy of the group's first neighbour's state node.
Then the result is checked (validate()) and any failure turns the whole merge off: no graph, every state reported unavailable.
"""
import copy
import hashlib
import struct

from kfc.adding import sum  # match Python 3.14 float rounding across 3.10+
from kfc.animgraph import MAX_GLOBAL, NODE, STATE_INPUT, ZERO, fnv_guid
from kfc.archive import ResourceKey
from kfc.blob import Decoder, DecodeError
from kfc.blobwrite import Encoder, EncodeError
from kfc.util import fnv1a32

from . import playerstates as PS

PLAYER_GRAPH = "21319e83-5087-4fff-8795-22997843649e"  # the player's AnimationGraphResource2_0: the resource this merge reads and serves
GRAPH_TYPE = NODE + "AnimationGraphResource2_0"
GT_TYPE = NODE + "StateMachineGlobalTransitionInfo"
JOINT_ANIM, ROOT_MOTION, SEQUENCES = "keen::JointAnimation", "keen::RootMotionAnimation", "keen::AnimationSequenceContainer"
MAX_ARRAY = 1 << 26

# The neighbours a mod's state may be like, with the kind of entry they take: every state of a machine (None), or in SM_Main the
# states named. One table, and the only names of the game in this code.
SUPPORTED = {
    "SM_Attack_Unarmed_FullBody": ("state", None),
    "SM_Attack_Sword_Shield_FullBody": ("state", None),
    "SM_Attack_Hammer_FullBody": ("state", None),
    "SM_Attack_Greatsword_FullBody": ("state", None),
    "SM_Attack_Dual_Daggers_FullBody": ("state", None),
    "SM_Jump_Attack_FullBody": ("state", None),
    "SM_Main": ("state", ("Block_FullBody", "Parry_FullBody", "DodgeRoll_FullBody", "Dodge_Attack_FullBody", "Sneak_Attack_FullBody",
                          "Attack_Skill_Kick_FullBody")),
    "SM_Attack_Staff_FullBody": ("state", None),
    "SM_Attack_Wand_FullBody": ("state", None),
    # overlay machines: every state with a global transition on an IsOverlayActive of its own (OverlayEntry.refusal says which are not)
    "SM_Staff_Overlay": ("overlay", None),
    "SM_Wand_Overlay": ("overlay", None),
    "SM_Ground_Bow_Overlay": ("overlay", None),
    "SM_Air_Bow_Overlay": ("overlay", None),
    "SM_Ranged_Attack_Additive": ("overlay", None),
}
# The villagers' graph (merge's villagers=True): its combat machine (villagergraph.py) holds what the player's SM_Main does.
VILLAGER_COMBAT = "kiln.villager.Combat"
HINTS = {
    "Idle_Block": "the legs while blocking, chosen by movement (a float input), never by a state id; a block pose of your own is "
                  "\"like\": \"Block_FullBody\", which keeps the legs and plays your clip as the guard",
    "Move_Block": "the legs while blocking, chosen by movement (a float input), never by a state id; a block pose of your own is "
                  "\"like\": \"Block_FullBody\", which keeps the legs and plays your clip as the guard",
}

# Rule 1: the inputs a walk from a state's pose follows, in field order. Any other node kind ends the walk: a UseCachedPose is a pose
# cached elsewhere, a StateMachine has states of its own, a BlendSpace_1D names its clips by GUID.
POSE_INPUTS = {"PoseResult": ("input",), "LayerBlend": ("base", "layer"), "SelectPoseByBool": ("inputA", "inputB"),
               "SelectPoseByParameterId": ("inputPoses[]",)}
# The fields of each node kind that hold a node id. Every non-zero value of these in the game's graph resolves to a node and points
# back in nodeDefinitions, except the two parent links in PARENT_REFS; no other field's values do (checked on the game's graph).
REFS = {
    "AnimationStateProgression": ("nodeStateHash",),
    "BipedFeetIKSolver": ("inputPose", "disableIK", "allowAdvancedFootPosition"),
    "BlendSpace_1D": ("items[].inputId", "parameterPinInputHash", "speedController.rawValueController.inputHash"),
    "BoolAnd": ("lhs", "rhs"),
    "BoolNegate": ("input",),
    "BoolOr": ("lhs", "rhs"),
    "BoolOrMultiple": ("entries[]",),
    "ConstraintOrientation": ("inputPose", "constraintAxisWS"),
    "Container": ("poseResult",),
    "ContainerInput": ("inputPose",),
    "FloatEqualsConstant": ("input",),
    "FloatGreaterThanConstant": ("input",),
    "FloatLessThanConstant": ("input",),
    "FloatMultiply": ("lhs", "rhs"),
    "LayerBlend": ("base", "layer"),
    "OffsetBone": ("inputPose", "offset"),
    "PoseResult": ("input",),
    "RelevantAnimTimeRemainingRatio": ("nodeStateHash",),
    "RetargetSolver": ("inputPose", "applyLeftHandIk", "applyRightHandIk"),
    "SampleAnimationClip": ("progressionPin", "speedController.rawValueController.inputHash"),
    "SaveCachedFloatValue": ("inputValueId",),
    "SaveCachedPose": ("inputPose",),
    "SelectPoseByBool": ("inputA", "inputB", "selectA"),
    "SelectPoseByParameterId": ("inputPoses[]",),
    "StateMachine": ("states[]", "transitions[]", "entryState", "parentStateMachineStateId", "globalTransitions[].toState",
                     "globalTransitions[].conditionNode"),
    "StateMachineState": ("poseResult", "parentStateMachineId"),
    "StateMachineTransition": ("fromState", "toState", "conditionNode"),
    "UseCachedFloatValue": ("cachedFloatValueId",),
    "UseCachedPose": ("cachedPose",),
}
PARENT_REFS = {("StateMachineState", "parentStateMachineId"), ("StateMachine", "parentStateMachineStateId")}
HEADER_REFS = ("rootNode", "postProcessRootNode", "bipedFeetIkNodeId", "genericFeetIkNodeId")
GENDER_GUIDS = ("animationGenderAlternative", "rootMotionAnimationGenderAlternative", "additiveReferenceAnimationGenderAlternative")
GENDER_HASHES = tuple(f + "Hash" for f in GENDER_GUIDS)
STATE_FIELDS = ("id", "type", "debugName", "poseResult", "parentStateMachineId", "retriggerBlendDuration", "restartOnRetrigger")
MACHINE_FIELDS = ("id", "type", "states", "transitions", "transitionRefInfo", "entryState", "parentStateMachineStateId",
                  "globalTransitions", "numGlobalTransitions", "globalTransitionNodeId", "debugName")
GT_FIELDS = ("toState", "duration", "rootMotionMode", "eventMode", "conditionNode", "blendCurve", "blendProfile")
GT_FROM_LOCAL = ("duration", "rootMotionMode", "eventMode", "blendCurve", "blendProfile")  # rule 4 without a global transition
# Every field the merge reads or writes, by type: checked against the reflection before anything is merged, so a field the game
# renamed stops the merge instead of vanishing from the copy.
USES = {
    GRAPH_TYPE: ("usedInputIds", "nodeDefinitions", "syncNodes") + HEADER_REFS,
    NODE + "ParameterList": ("parameterIds",),
    NODE + "SyncNodesItem_Runtime": ("node1", "node2"),
    NODE + "SampleAnimationClipNodeDefinition": ("id", "type", "loop", "animationDuration", "animation", "animationHash",
                                                 "rootMotionAnimation", "rootMotionAnimationHash", "additiveType",
                                                 "additiveReferenceAnimation", "additiveReferenceAnimationHash", "hasSequences",
                                                 "speedController") + GENDER_GUIDS + GENDER_HASHES,
    "keen::anim_graph::AnimationSpeedController": ("rawValueController",),
    "keen::anim_graph::AnimationSpeedControllerRawValue": ("speedMultiplier",),
    NODE + "PoseResultNodeDefinition": ("id", "type", "input"),
    NODE + "LayerBlendNodeDefinition": ("id", "type", "base", "layer", "blendOptions"),
    NODE + "UseCachedPoseNodeDefinition": ("id", "type"),
    NODE + "StateMachineStateNodeDefinition": STATE_FIELDS,
    NODE + "StateMachineNodeDefinition": MACHINE_FIELDS,
    NODE + "TransitionRefInfo": ("fromState", "toState", "duration"),
    GT_TYPE: GT_FIELDS,
    NODE + "StateMachineTransitionNodeDefinition": ("id", "type", "fromState", "toState", "conditionNode") + GT_FROM_LOCAL,
    NODE + "IdParameterEqualsConstantNodeDefinition": ("id", "type", "parameterHash", "parameterId", "value", "ignoreForAnimationSequences"),
    NODE + "IdParameterEqualsConstantListNodeDefinition": ("id", "type", "parameterHash", "parameterId", "values",
                                                           "ignoreForAnimationSequences"),
    NODE + "SelectPoseByParameterIdNodeDefinition": ("id", "type", "parameterHash", "inputPoses", "values"),
    NODE + "IsOverlayActiveNodeDefinition": ("id", "type", "overlay"),
    NODE + "IsOverlayActiveListNodeDefinition": ("id", "type", "overlays"),
}
# What rule 13 writes besides: a field the game renamed refuses the poses with a blend, and only those.
USES_BLEND = {
    GRAPH_TYPE: ("floatParameters",),
    NODE + "BlendSpace_1DNodeDefinition": ("id", "type", "items", "useParameterInputPin", "parameterHash", "parameterPinInputHash", "loopMode", "additiveType",
                                           "additiveReferenceAnimation", "additiveReferenceAnimationGenderAlternative", "additiveReferenceAnimationHash",
                                           "additiveReferenceAnimationGenderAlternativeHash", "additiveReferenceFrame", "speedController",
                                           "interpolationSpeed", "keepInputValueFixed", "circularInputValue", "allowDirectBlending", "loop",
                                           "animationContentAdditive"),
    NODE + "BlendSpace_1DItemRuntime": ("mode", "parameterValue", "applySpeedMultiplier", "animationDuration", "animation", "animationGenderAlternative",
                                        "animationHash", "animationGenderAlternativeHash", "hasSequences", "inputId"),
    "keen::anim_graph::AnimationSpeedController": ("useInputId", "rawValueController"),
    "keen::anim_graph::AnimationSpeedControllerRawValue": ("speedMultiplier", "exposeAsPin", "inputHash"),
}
# What rule 14 writes besides.
USES_TIMED = {
    GRAPH_TYPE: ("floatParameters",),
    NODE + "FloatParameterNodeDefinition": ("id", "type", "parameterHash"),
    NODE + "SampleAnimationClipNodeDefinition": ("progressionPin", "loopMode"),
}
# What rule 15 writes besides.
USES_SYNC = {NODE + "StateMachineStateNodeDefinition": ("syncStartTime",)}
# Numbers the game gives every player's graph although nothing in the graph reads them: their places are where a pose's own numbers go
# (native/services/playeranim/numbers.cpp). spare_floats() asks the merged graph, so an update or a mod that reads one takes it off.
SPARE_FLOATS = (0x8A0FF150, 0x168AF2E0, 0x232A4502)  # targetLookYaw, ledgeHeight, hitDirection


class MergeOff(Exception):
    """The merge cannot be proven: nothing is served."""


# What one graph can hold. The game counts the state machines, saved poses and blend spaces that allow direct blending in 8 bits (client
# 0x94c5f6, server 0x785e76) and gives each instance that many places for kept poses, 64 at most: 256 wraps to none, and no saved pose or
# interrupted fade could be kept. It numbers the nodes in 16 bits (0x922170). The stack the poses are worked out on is another one, of a fixed
# size (posestack.py; the depth it leaves: playerstates.BLEND_DEPTH_MOST).
MAX_COUNTED = 255
MAX_NODES = 1 << 16


def counted_nodes(nodes):
    """How many of the (wrapped) nodes the game counts for its places for kept poses."""
    return len([1 for n in nodes if n["value"]["type"] in ("StateMachine", "SaveCachedPose")
                or n["value"]["type"] == "BlendSpace_1D" and n["value"].get("allowDirectBlending")])


def _outers(n, plain):
    """The outer machines the first `n` nested ones take, one per MAX_GLOBAL of them; the first `plain` are not in stride (rule 15), and
    the two kinds never share one."""
    return -(-min(n, plain) // MAX_GLOBAL) + -(-max(n - plain, 0) // MAX_GLOBAL)


def _two_levels(want, plain, free, counted):
    """The most of `want` nested machines that two levels hold: each outer one on a free global transition, and `counted` more machines fit."""
    n = max(0, min(want, free * MAX_GLOBAL))
    while n > 0 and (_outers(n, plain) > free or n + _outers(n, plain) > counted):
        n -= 1
    return n


def node_id(*parts):
    """Rule 10: FNV-1a-32 of "kiln.player.<parts joined by dots>"."""
    return fnv1a32(".".join(("kiln", "player") + tuple(str(p) for p in parts)).encode())


def full_type(kind):
    return NODE + kind + "NodeDefinition"


def _h(x):
    return f"0x{x:08x}"


class StateEntry:
    """Kind "state": a state is entered when the state input holds its id. Its conditions are IdParameterEqualsConstant and
    IdParameterEqualsConstantList on STATE_INPUT, and SelectPoseByParameterId nodes on STATE_INPUT pick poses by it. A second kind
    (an overlay machine: IsOverlayActive and IsOverlayActiveList) is a second class with the same members."""
    kind = "state"
    single, multi, values = "IdParameterEqualsConstant", "IdParameterEqualsConstantList", "values"
    selects = True  # rule 7
    used_ids = True  # the id goes into usedInputIds
    nests = True  # rule 8: past 34, nested machines

    def refusal(self, g, state, machine, gts):
        """Why a state of a supported machine cannot be a neighbour of this kind, before rules 1 to 7 look at it; None: it can."""
        return None

    def ids(self, node):
        """The ids a condition node compares on this kind's input, or None when it is no such compare."""
        if node is None or node.get("parameterHash", {}).get("value") != STATE_INPUT:
            return None
        if node["type"] == self.single:
            return [node["value"]["value"]]
        if node["type"] == self.multi:
            return [x["value"] for x in node["values"]]
        return None

    def is_list(self, node):
        return node["type"] == self.multi and node["parameterHash"]["value"] == STATE_INPUT

    def new(self, template, nid, value):
        """A condition on `value`: a copy of `template` (the graph's first node of the single type), so a field the game adds is carried.
        ignoreForAnimationSequences is set false as well: a sequence has to be able to enter the state."""
        w = copy.deepcopy(template)
        c = w["value"]
        c["id"], c["parameterHash"], c["parameterId"], c["value"] = {"value": nid}, {"value": STATE_INPUT}, {"value": STATE_INPUT}, {"value": value}
        c["ignoreForAnimationSequences"] = False
        return w

    def new_list(self, template, nid, values):
        w = copy.deepcopy(template)
        c = w["value"]
        c["id"], c["parameterHash"], c["parameterId"] = {"value": nid}, {"value": STATE_INPUT}, {"value": STATE_INPUT}
        c["values"] = [{"value": v} for v in values]
        c["ignoreForAnimationSequences"] = False
        return w


class OverlayEntry:
    """Kind "overlay": a state of an overlay machine is entered when an overlay is active (a sequence's SetAnimationOverlayEvent.overlayName,
    a GUID, whose FNV-1a-32 is the overlay id). Conditions: IsOverlayActive and IsOverlayActiveList. No select picks a pose by an
    overlay, overlay ids are not in usedInputIds (0 of 35 in the game's graph), and an overlay machine does not nest: a nested state could
    not go back to the machine's rest state, local transitions do not cross machines."""
    kind = "overlay"
    single, multi, values = "IsOverlayActive", "IsOverlayActiveList", "overlays"
    selects = False
    used_ids = False
    nests = False

    def ids(self, node):
        if node is None:
            return None
        if node["type"] == self.single:
            return [node["overlay"]["value"]]
        if node["type"] == self.multi:
            return [x["value"] for x in node["overlays"]]
        return None

    def is_list(self, node):
        return node["type"] == self.multi

    def refusal(self, g, state, machine, gts):
        pose = g.by_id.get(state["poseResult"]["value"])
        top = g.by_id.get(pose["input"]["value"]) if pose and pose["type"] == "PoseResult" else None
        if top is not None and top["type"] == "StateMachine":
            return f"it holds the nested machine {top['debugName']}: a state can be like one of that machine's states"
        if not gts:
            if machine["entryState"]["value"] == state["id"]["value"]:
                return f"it is the rest state of {machine['debugName']}: no overlay enters it, the overlay states go back to it when they end"
            return "it has no overlay condition of its own: it is entered only from other states, by local transitions"
        if not any((g.by_id.get(e["conditionNode"]["value"]) or {}).get("type") == self.single for e in gts):
            return "it is entered on a list of overlays (IsOverlayActiveList), not on an overlay of its own"
        return None

    def new(self, template, nid, value):
        """An IsOverlayActive on overlay `value`: a copy of the graph's first IsOverlayActive with id and overlay set."""
        w = copy.deepcopy(template)
        w["value"]["id"], w["value"]["overlay"] = {"value": nid}, {"value": value}
        return w

    def new_list(self, template, nid, values):
        w = copy.deepcopy(template)
        w["value"]["id"], w["value"]["overlays"] = {"value": nid}, [{"value": v} for v in values]
        return w


ENTRIES = {"state": StateEntry(), "overlay": OverlayEntry()}


# ---- the graph, indexed ----

def _get_path(value, path):
    """The {"value": id} leaves at `path` ("a.b", "a[].b", "a[]")."""
    cur = [value]
    for seg in path.split("."):
        arr = seg.endswith("[]")
        name = seg[:-2] if arr else seg
        nxt = []
        for c in cur:
            x = c.get(name) if isinstance(c, dict) else None
            if x is None:
                continue
            nxt.extend(x if arr else [x])
        cur = nxt
    return [c["value"] for c in cur if isinstance(c, dict) and "value" in c]


class Graph:
    def __init__(self, value):
        self.value = value
        self.wrapped = value["nodeDefinitions"]
        self.nodes = [n["value"] for n in self.wrapped]
        self.by_id, self.pos = {}, {}
        for i, v in enumerate(self.nodes):
            nid = v["id"]["value"]
            if nid in self.by_id:
                raise MergeOff(f"the game's graph has node id {_h(nid)} twice")
            self.by_id[nid], self.pos[nid] = v, i
        self.machines = [v for v in self.nodes if v["type"] == "StateMachine"]
        self.first = {}  # node kind -> the first node of that kind (wrapped): the template new nodes of the kind are copied from
        for w in self.wrapped:
            self.first.setdefault(w["value"]["type"], w)
        self.ids = set(self.by_id) | {m["globalTransitionNodeId"]["value"] for m in self.machines}
        self.transitions = [v for v in self.nodes if v["type"] == "StateMachineTransition"]
        compared = {x["value"] for x in value["usedInputIds"]["parameterIds"]}
        for v in self.nodes:
            t = v["type"]
            if t in ("IdParameterEqualsConstant",):
                compared.add(v["value"]["value"])
            elif t in ("IdParameterEqualsConstantList", "SelectPoseByParameterId"):
                compared.update(x["value"] for x in v["values"])
            elif t == "IsOverlayActive":
                compared.add(v["overlay"]["value"])
            elif t == "IsOverlayActiveList":
                compared.update(x["value"] for x in v["overlays"])
        self.compared = compared

    def machine_of(self, state):
        return self.by_id.get(state["parentStateMachineId"]["value"])

    def states_named(self, name, machine=None):
        out = []
        for v in self.nodes:
            if v["type"] != "StateMachineState" or v["debugName"] != name:
                continue
            m = self.machine_of(v)
            if m is None or m["type"] != "StateMachine":
                continue
            if machine is None or m["debugName"] == machine:
                out.append((v, m))
        return out

    def machine_transitions(self, m):
        return [self.by_id[t["value"]] for t in m["transitions"]]

    def walk(self, pose_id, stop_at_clip):
        """Node ids reached from `pose_id` through POSE_INPUTS, depth first in field order. With stop_at_clip: the first clip's id."""
        seen, order = set(), []

        def go(nid):
            if nid in seen or nid not in self.by_id:
                return None
            seen.add(nid)
            order.append(nid)
            v = self.by_id[nid]
            if v["type"] == "SampleAnimationClip" and stop_at_clip:
                return nid
            for path in POSE_INPUTS.get(v["type"], ()):
                for r in _get_path(v, path):
                    hit = go(r)
                    if hit is not None:
                        return hit
            return None
        hit = go(pose_id)
        return hit if stop_at_clip else order


class Neighbour:
    """What rules 1 to 7 take from a neighbour L in machine M (read from the game's graph as decoded, never from merged nodes)."""

    own_ways = False  # True (graphfrom.py): the state is entered by copies of L's local transitions alone, without a global one

    def __init__(self, g, state, machine, kind):
        self.state, self.machine, self.kind = state, machine, kind
        self.error = None
        cond = ENTRIES[kind]
        sid = state["id"]["value"]
        gts = [e for e in machine["globalTransitions"][:machine["numGlobalTransitions"]] if e["toState"]["value"] == sid]
        self.error = cond.refusal(g, state, machine, gts)
        if self.error:
            return
        # rules 1, 2
        pose = g.by_id.get(state["poseResult"]["value"])
        if pose is None or pose["type"] != "PoseResult":
            self.error = "its pose is not a PoseResult"
            return
        self.pose = pose
        top = g.by_id.get(pose["input"]["value"])
        clip = g.walk(pose["id"]["value"], stop_at_clip=True)
        if clip is None:
            self.error = "no SampleAnimationClip under its pose (its clip is not played by a clip node)"
            return
        self.clip = g.by_id[clip]
        self.layer = None
        if top is not None and top["type"] == "LayerBlend":
            base = g.by_id.get(top["base"]["value"])
            if base is None or base["type"] != "UseCachedPose":
                self.error = f"its pose is a LayerBlend over a {base['type'] if base else 'missing node'}, not over a cached pose"
                return
            self.layer = top
        # rule 4
        trans = g.machine_transitions(machine)
        if gts:
            self.entry = gts[0]
            self.entry_local = None
            ids = [i for e in gts for i in (cond.ids(g.by_id.get(e["conditionNode"]["value"])) or [])]
        else:
            ins = [t for t in trans if t["toState"]["value"] == sid and cond.ids(g.by_id.get(t["conditionNode"]["value"]))]
            if not ins:
                self.error = "it has no global transition and no local transition into it on an id"
                return
            self.entry, self.entry_local = None, ins[0]
            ids = [i for t in ins for i in cond.ids(g.by_id[t["conditionNode"]["value"]])]
        self.entry_ids = list(dict.fromkeys(ids))
        if not self.entry_ids:
            self.error = f"its entry condition does not compare the {kind} input"
            return
        entry_set = set(self.entry_ids)
        own = {e["conditionNode"]["value"] for e in gts} | {t["conditionNode"]["value"] for t in g.transitions if t["toState"]["value"] == sid}
        # rule 5
        self.outs = [t for t in trans if t["fromState"]["value"] == sid]
        self.ins = []
        for t in trans:
            if t["toState"]["value"] != sid:
                continue
            c = cond.ids(g.by_id.get(t["conditionNode"]["value"]))
            if c and set(c) <= entry_set:
                self.ins.append(t)
        # rule 6
        self.lists = [v for v in g.nodes if cond.is_list(v) and v["id"]["value"] not in own and entry_set <= {x["value"] for x in v[cond.values]}]
        # rule 7
        self.selects = []
        if cond.selects:
            mine = set(g.walk(pose["id"]["value"], stop_at_clip=False))
            for v in g.nodes:
                if v["type"] != "SelectPoseByParameterId" or v["parameterHash"]["value"] != STATE_INPUT or v["id"]["value"] in mine:
                    continue
                at = next((i for i, x in enumerate(v["values"]) if x["value"] in entry_set), None)
                if at is not None:
                    self.selects.append((v, v["inputPoses"][at]["value"]))

    def roles(self):
        """The role names of a state beside this neighbour, as if it is not nested (a superset of a nested state's)."""
        r = ["clip"] + (["layer"] if self.layer is not None else []) + ["pose", "state", "cond"]
        r += [f"out.{i}" for i in range(len(self.outs))]
        for i in range(len(self.ins)):
            r += [f"in.{i}.cond", f"in.{i}"]
        return r

    def entry_fields(self):
        """Rule 4's transition to copy, as a global transition entry (toState and conditionNode still L's or 0)."""
        if self.entry is not None:
            return copy.deepcopy(self.entry)
        t = self.entry_local
        e = {"toState": {"value": 0}, "conditionNode": {"value": 0}}
        for f in GT_FROM_LOCAL:
            e[f] = copy.deepcopy(t[f])
        return {f: e[f] for f in GT_FIELDS}


def resolve_like(g, like, villagers=False, pose=False):
    """-> ((state node, machine node), None) or (None, why)."""
    if "/" in like:
        mname, sname = like.split("/", 1)
        if villagers and mname == "SM_Main":
            mname = VILLAGER_COMBAT
        found = g.states_named(sname, mname)
    else:
        sname = like
        found = g.states_named(sname)
    # a pose's neighbour is Parry_FullBody (PlayerAnimStates.DefinePlayerPose): villagers have no parry, their hit state is alike
    if not found and villagers and pose and sname == "Parry_FullBody":
        found = g.states_named("Hit_FullBody", VILLAGER_COMBAT)
    if not found and villagers:
        return None, (f"like {like!r}: no state of the villagers' graph has that name (of the player's states it has the unarmed, sword "
                      "and shield, greatsword, hammer, dual daggers, ranged attacks and Block_FullBody)")
    if not found:
        hint = f" ({HINTS[sname]})" if sname in HINTS else ""
        return None, f"like {like!r}: no state of the player's graph has that name{hint}"
    if len(found) > 1:
        names = ", ".join(sorted(f"{m['debugName']}/{s['debugName']}" for s, m in found))
        return None, f"like {like!r}: several states have that name: {names}; write Machine/State"
    return found[0], None


def support(state, machine, villagers=False, pose=False):
    """-> (kind, None) or (None, why)."""
    mname, sname = machine["debugName"], state["debugName"]
    if villagers:
        if mname == VILLAGER_COMBAT:
            if pose and sname == "Hit_FullBody":
                return "state", None
            mname = "SM_Main"
        row = SUPPORTED.get(mname)
        if row is not None and (row[1] is None or sname in row[1]):
            return row[0], None
        return None, (f"{machine['debugName']}/{sname} cannot be a neighbour in the villagers' graph: a state may be like any state of "
                      "SM_Attack_Unarmed_FullBody, SM_Attack_Sword_Shield_FullBody, SM_Attack_Hammer_FullBody, "
                      "SM_Attack_Greatsword_FullBody, SM_Attack_Dual_Daggers_FullBody, a supported ranged machine, or Block_FullBody")
    row = SUPPORTED.get(mname)
    if row is not None and (row[1] is None or sname in row[1]):
        return row[0], None
    if sname in HINTS:
        return None, f"{mname}/{sname} is {HINTS[sname]}"
    allowed = ", ".join(m for m, r in SUPPORTED.items() if r[1] is None)
    main = "; ".join(f"in {m}: {', '.join(r[1])}" for m, r in SUPPORTED.items() if r[1] is not None)
    return None, f"{mname}/{sname} cannot be a neighbour yet: a state may be like any state of {allowed}; {main}"


# ---- checks ----

def uses_missing(types, uses):
    """The first type of `uses` the reflection does not have as written there, in words, or None."""
    for tname, fields in uses.items():
        t = types.get(tname)
        if t is None:
            return f"the game's reflection has no {tname}"
        have = {f["name"] for f in types.all_fields(t)}
        missing = [f for f in fields if f not in have]
        if missing:
            return f"the game's {tname} has no field {', '.join(missing)} (renamed?)"
    return None


def check_uses(types):
    why = uses_missing(types, USES)
    if why:
        raise MergeOff(why + (": the merge would lose it" if why.endswith("(renamed?)") else ""))


def spare_floats(value):
    """The SPARE_FLOATS no field of the decoded graph `value` holds: nothing in it reads them."""
    found = set()

    def walk(v):
        if isinstance(v, dict):
            for x in v.values():
                walk(x)
        elif isinstance(v, list):
            for x in v:
                walk(x)
        elif isinstance(v, int) and not isinstance(v, bool) and v in SPARE_FLOATS:
            found.add(v)
    walk(value)
    return [x for x in SPARE_FLOATS if x not in found]


def check_shape(types, t, v, where):
    """A value has exactly the fields of its type, all the way down (a renamed field in a copy must not vanish)."""
    from kfc import refl as R
    t = types.resolve(t)
    if t is None:
        return
    k = t["kind"]
    if k == R.K_STRUCT:
        want = [f["name"] for f in types.all_fields(t)]
        if not isinstance(v, dict) or set(v) != set(want):
            got = set(v) if isinstance(v, dict) else set()
            raise MergeOff(f"{where}: fields differ from {t['name']}'s: {sorted(set(want) ^ got)}")
        for f in types.all_fields(t):
            check_shape(types, types.get(f["type"]), v[f["name"]], f"{where}.{f['name']}")
    elif k in (R.K_STATIC_ARRAY, R.K_BLOB_ARRAY):
        if isinstance(v, dict) and "bytes" in v:
            return
        if not isinstance(v, list) or (k == R.K_STATIC_ARRAY and len(v) != t["count"]):
            raise MergeOff(f"{where}: not an array of {t['name']}")
        el = types.get(t["inner"])
        for i, x in enumerate(v):
            check_shape(types, el, x, f"{where}[{i}]")
    elif k == R.K_BLOB_VARIANT:
        if v is not None:
            check_shape(types, types.get(v["$type"]), v["value"], where)


def validate(types, pristine, merged, touched_machines, touched_lists, touched_selects, new_ids):
    """The checks of the merged graph. Raises MergeOff with the first failure."""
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
        for path in REFS.get(v["type"], ()):
            for r in _get_path(v, path):
                if r == 0:
                    continue
                if r not in pos:
                    raise MergeOff(f"{v['type']} {_h(v['id']['value'])}: {path} = {_h(r)} is no node")
                if pos[r] >= i and (v["type"], path) not in PARENT_REFS:
                    raise MergeOff(f"{v['type']} {_h(v['id']['value'])}: {path} points forward")
    for f in HEADER_REFS:
        r = merged[f]["value"]
        if r and r not in pos:
            raise MergeOff(f"{f} = {_h(r)} is no node")
    for s in merged["syncNodes"]:
        for f in ("node1", "node2"):
            if s[f]["value"] and s[f]["value"] not in pos:
                raise MergeOff(f"syncNodes: {f} = {_h(s[f]['value'])} is no node")
    for what, have, was, most in (("state machines and saved poses", counted_nodes(merged["nodeDefinitions"]),
                                   counted_nodes(pristine["nodeDefinitions"]), MAX_COUNTED),
                                  ("nodes", len(nodes), len(pristine["nodeDefinitions"]), MAX_NODES)):
        if have > max(was, most):
            raise MergeOff(f"{have} {what}, the game holds {most}")
    gtt = types.get(GT_TYPE)
    blank = Decoder(types).decode(gtt, b"\0" * gtt["size"])
    for v in nodes:
        if v["type"] != "StateMachine":
            continue
        n = v["numGlobalTransitions"]
        if n > MAX_GLOBAL or len(v["globalTransitions"]) != MAX_GLOBAL:
            raise MergeOff(f"machine {v['debugName']}: {n} global transitions, the game holds {MAX_GLOBAL}")
        if any(e["toState"]["value"] == 0 for e in v["globalTransitions"][:n]) or any(e != blank for e in v["globalTransitions"][n:]):
            raise MergeOff(f"machine {v['debugName']}: numGlobalTransitions {n} does not match its entries")
    # the game's nodes: all there, in order, equal but for what took states and ids
    before = pristine["nodeDefinitions"]
    by_pos = [n for n in merged["nodeDefinitions"] if n["value"]["id"]["value"] not in new_ids]
    if len(by_pos) != len(before):
        raise MergeOff(f"{len(before)} nodes in the game's graph, {len(by_pos)} of them after the merge")
    lists = {e.multi: (e.values,) for e in ENTRIES.values()}  # the list kinds that may take ids, and their field
    grow = dict({"StateMachine": ("states", "transitions"), "SelectPoseByParameterId": ("values", "inputPoses")}, **lists)
    for a, b in zip(before, by_pos):
        va, vb = a["value"], b["value"]
        nid = va["id"]["value"]
        if a["$type"] != b["$type"] or nid != vb["id"]["value"]:
            raise MergeOff(f"node {_h(nid)} moved or changed its type")
        if va == vb:
            continue
        allowed = ((nid in touched_machines and va["type"] == "StateMachine") or (nid in touched_lists and va["type"] in lists)
                   or (nid in touched_selects and va["type"] == "SelectPoseByParameterId"))
        if not allowed:
            raise MergeOff(f"the game's {va['type']} {_h(nid)} changed")
        fields = grow[va["type"]] + (("globalTransitions", "numGlobalTransitions") if va["type"] == "StateMachine" else ())
        for f in va:
            if f not in fields and va[f] != vb[f]:
                raise MergeOff(f"the game's {va['type']} {_h(nid)}: {f} changed")
        for f in grow[va["type"]]:
            if vb[f][:len(va[f])] != va[f]:
                raise MergeOff(f"the game's {va['type']} {_h(nid)}: {f} lost or reordered entries")
        if va["type"] == "StateMachine":
            n = va["numGlobalTransitions"]
            if vb["globalTransitions"][:n] != va["globalTransitions"][:n] or vb["numGlobalTransitions"] < n:
                raise MergeOff(f"machine {va['debugName']}: its own global transitions changed")
    for f in pristine:
        if f in ("nodeDefinitions", "usedInputIds", "floatParameters"):
            continue
        if pristine[f] != merged[f]:
            raise MergeOff(f"the graph's {f} changed")
    for f in ("usedInputIds", "floatParameters"):
        if f not in pristine:
            continue
        ua, ub = pristine[f]["parameterIds"], merged[f]["parameterIds"]
        if ub[:len(ua)] != ua:
            raise MergeOff(f"{f} lost or reordered entries")
    for n in merged["nodeDefinitions"]:
        if n["value"]["id"]["value"] in new_ids or n["value"]["id"]["value"] in touched_machines | touched_lists | touched_selects:
            check_shape(types, types.get(n["$type"]), n["value"], f"{n['value']['type']} {_h(n['value']['id']['value'])}")
    for f in ("usedInputIds", "floatParameters"):
        if f in merged:
            check_shape(types, types.get(NODE + "ParameterList"), merged[f], f)


# ---- the merge ----

def graph_hash(data):
    """The report's graphHash (the runtime sends it at join): the first 8 bytes of SHA-256 over the merged graph, 16 hex digits."""
    return hashlib.sha256(data).digest()[:8].hex() if data is not None else "0" * 16


def _new_report():
    return {"format": 1, "graph": "untouched", "reason": None, "graphHash": "0" * 16, "states": [], "errors": [], "machines": [], "nodesAdded": 0,
            "lists": 0, "listEntries": 0, "selects": 0, "usedInputIds": 0, "bytes": {"before": None, "after": None}}


def _finish(report, states, graph, reason=None, raw=None, out=None):
    if graph != "merged":
        report.update({k: v for k, v in _new_report().items() if k in ("machines", "nodesAdded", "lists", "listEntries", "selects", "usedInputIds")})
    for st in states:
        if st.status is None:
            st.status, st.reason = ("live", None) if graph == "merged" else ("refused", f"mod {st.mod}, state {st.name}: the merge is off: {reason}")
    report["graph"], report["reason"] = graph, reason
    report["graphHash"] = graph_hash(out if graph == "merged" else None)
    report["states"] = [st.entry() for st in sorted(states, key=PS.State.key)]
    report["bytes"] = {"before": len(raw) if isinstance(raw, (bytes, bytearray)) else None, "after": len(out) if graph == "merged" else None}
    return (out if graph == "merged" else None), report


def merge(raw, types, mods, clip_facts, villagers=False):
    """`raw`: the game's graph bytes, or a function that returns them (called only when a state is left to merge). `mods`:
    playerstates.ModStates. `clip_facts(guid)` -> {hierarchyHash, jointCount, fps, frameCount, loop, rootMotion, sequences} or None.
    `villagers`: `raw` is the villagers' graph with the player's combat machines in it (villagergraph.py).
    -> (merged bytes or None, report)."""
    report = _new_report()
    copies = [(m, [copy.copy(st) for st in m.states]) for m in mods]  # the definitions are not changed: they can be merged again
    states = [st for _, sts in copies for st in sts]
    by_mod = {}
    for m, sts in copies:
        by_mod.setdefault(m.mod, []).append((m, sts))
    for mod, ms in by_mod.items():
        if len(ms) > 1:
            where = ", ".join(sorted(str(m.source) for m, _ in ms))
            for _, sts in ms:
                for st in sts:
                    st.refuse(f"mod {mod} is given more than once ({where})")
    if not any(st.status is None for st in states):
        return _finish(report, states, "untouched", raw=raw)
    if callable(raw):
        try:
            raw = raw()
        except (OSError, KeyError, ValueError) as e:
            return _finish(report, states, "off", f"the game's graph cannot be read: {e}")
    if raw is None:
        return _finish(report, states, "off", "no graph to merge into")
    dec, enc = Decoder(types, max_array=MAX_ARRAY), Encoder(types)
    try:
        if types.get(GRAPH_TYPE) is None:
            raise MergeOff(f"the reflection has no {GRAPH_TYPE}")
        check_uses(types)
        value = dec.decode(GRAPH_TYPE, raw)
        if enc.encode(GRAPH_TYPE, value) != raw:
            raise MergeOff("the game's graph does not encode back to its own bytes with this reflection")
        pristine = dec.decode(GRAPH_TYPE, raw)
        g = Graph(value)
        accepted = _accept(g, types, states, clip_facts, report, villagers)
        if not accepted:
            return _finish(report, states, "untouched", raw=raw)
        out = _build(g, types, accepted, report)
        new_ids, tm, tl, ts = out
        validate(types, pristine, value, tm, tl, ts, new_ids)
        merged = enc.encode(GRAPH_TYPE, value)
        back = dec.decode(GRAPH_TYPE, merged)
        if back != value or enc.encode(GRAPH_TYPE, back) != merged:
            raise MergeOff("the merged graph does not decode to itself")
    except MergeOff as e:
        return _finish(report, states, "off", str(e), raw=raw)
    except (DecodeError, EncodeError, KeyError, TypeError, ValueError, IndexError, struct.error) as e:
        return _finish(report, states, "off", f"{type(e).__name__}: {e}", raw=raw)
    return _finish(report, states, "merged", raw=raw, out=merged)


def _source_roles(st):
    """The roles of the nodes a state's clips and blends take, in the order they are written: what a node reads comes before it."""
    out = ["start"] if st.timed else []
    if st.blend is None:
        return out + ["clip"]

    def add(b, path):
        for i, (_, _, what) in enumerate(b.items):
            if isinstance(what, PS.Blend):
                add(what, f"{path}.{i}")
            elif st.timed:
                out.append(f"clip{path}.{i}")
        out.append("blend" + path)
    add(st.blend, "")
    return out


def _timed_missing(g, types):
    """Why no pose can be placed by the clock in this graph, or None."""
    why = uses_missing(types, USES_TIMED)
    if why:
        return why + ": a pose cannot be placed by the server's clock"
    if "FloatParameter" not in g.first:
        return "the game's graph has no FloatParameter node to copy: a pose cannot be placed by the server's clock"
    return None


def _sync_missing(types):
    """Why no pose can begin in the stride in this graph, or None."""
    why = uses_missing(types, USES_SYNC)
    return why + ": a pose cannot begin in the stride" if why else None


def _blend_missing(g, types):
    """Why no blend can be written into this graph, or None."""
    why = uses_missing(types, USES_BLEND)
    if why:
        return why + ": a blend cannot be written"
    if "BlendSpace_1D" not in g.first or not g.first["BlendSpace_1D"]["value"]["items"]:
        return "the game's graph has no BlendSpace_1D node with a clip to copy as a blend"
    return None


def _accept(g, types, states, clip_facts, report, villagers=False, rules=None):
    """Rules on each state alone, then between states, then per machine (rule 8). -> {machine id: (machine, [(state, neighbour)],
    nested groups or None)} of what is left. `rules`: (like -> state, state -> kind, neighbour) for a graph that is not the player's
    (graphfrom.py)."""
    find, kind_of, neighbour = rules or (None, None, Neighbour)
    neighbours = {}
    pending = []
    for st in sorted((s for s in states if s.status is None), key=PS.State.key):
        found, why = find(g, st.like) if rules else resolve_like(g, st.like, villagers, st.pose)
        if why:
            st.refuse(why)
            continue
        L, M = found
        st.machine = M["debugName"]
        kind, why = kind_of(L, M) if rules else support(L, M, villagers, st.pose)
        if why:
            st.refuse(f"like {st.like!r}: {why}")
            continue
        if st.pose and (kind != "state" or st.machine != (VILLAGER_COMBAT if villagers else "SM_Main")):
            st.refuse("a pose needs a full-body neighbour in SM_Main")
            continue
        st.kind = "pose" if st.pose else kind
        lid = L["id"]["value"]
        if lid not in neighbours:
            neighbours[lid] = neighbour(g, L, M, kind)
        nb = neighbours[lid]
        if nb.error:
            st.refuse(f"like {st.like!r} ({M['debugName']}/{L['debugName']}) cannot be a neighbour: {nb.error}")
            continue
        if st.pose and (nb.layer is not None or nb.clip["additiveType"] != "None"):
            st.refuse("a pose needs a whole-body clip with no additive layer")
            continue
        if ENTRIES[kind].single not in g.first:
            st.refuse(f"the game's graph has no {ENTRIES[kind].single} node to copy as its condition")
            continue
        why = _blend_missing(g, types) if st.blend is not None else None
        if not why and st.timed:
            why = _timed_missing(g, types)
        if not why and st.sync:
            why = _sync_missing(types)
        if why:
            st.refuse(why)
            continue
        st.facts = {}
        for ref, guid in st.clips():
            why = _check_clip(st, nb, ref, guid, clip_facts)
            if why:
                break
        if why:
            st.refuse(why)
            continue
        if st.id in g.compared:
            st.refuse(f"its state id 0x{st.id:08x} is an id the game's graph already compares: rename the state")
            continue
        roles = _source_roles(st) + nb.roles()[1:]
        rids = [node_id(st.mod, st.name, r) for r in roles]
        if len(set(rids)) != len(rids) or any(r in g.ids for r in rids):
            st.refuse("one of its node ids is taken in the game's graph: rename the state")
            continue
        st.rids = dict(zip(roles, rids))
        pending.append((st, nb))
    # between states (rule 10): two of ours alike refuses all of them
    for what, key in (("state id", lambda st: [st.id]), ("node id", lambda st: list(st.rids.values()))):
        by = {}
        for st, _ in pending:
            for x in key(st):
                by.setdefault(x, []).append(st)
        for same in by.values():
            names = sorted({(s.mod.encode(), s.name.encode(), s.mod, s.name) for s in same})
            if len(names) < 2:
                continue
            for s in same:
                others = ", ".join(f"{m}/{n}" for _, _, m, n in names if (m, n) != (s.mod, s.name))
                s.refuse(f"its {what} is the same as {others}'s: rename one")
    pending = [(st, nb) for st, nb in pending if st.status is None]
    # rule 8, per machine in graph order
    taken = {r for st, _ in pending for r in st.rids.values()}
    plan = {}
    for st, nb in pending:
        plan.setdefault(nb.machine["id"]["value"], []).append((st, nb))
    out = {}
    counted = MAX_COUNTED - counted_nodes(g.wrapped)  # what the graph has left, for the machines in graph order
    room = MAX_NODES - len(g.wrapped)
    for M in g.machines:
        mid = M["id"]["value"]
        if mid not in plan:
            continue
        items = [x for x in plan[mid] if not x[1].own_ways]
        name = M["debugName"]
        num = M["numGlobalTransitions"]
        free = MAX_GLOBAL - num
        nests = all(ENTRIES[nb.kind].nests for _, nb in items)
        # the nested machines of all of them, those of the states that begin in the stride after the others (rule 15)
        kinds = [[x for x in items if x[0].sync == sync] for sync in (False, True)]
        groups = [part[i:i + MAX_GLOBAL] for part in kinds for i in range(0, len(part), MAX_GLOBAL)]
        plain = -(-len(kinds[0]) // MAX_GLOBAL)  # how many of them are of the others
        want = len(groups)
        one = max(0, min(want, free, counted))
        two = _two_levels(want, plain, free, counted) if want > free > 0 else 0
        full = (f"machine {name} is full: {num} global transitions of its own, {free} left, each for up to {MAX_GLOBAL} nested machines of "
                f"{MAX_GLOBAL} states ({free * MAX_GLOBAL * MAX_GLOBAL} states), and the states before this one in mod and name order fill them")
        whose = "villagers'" if villagers else "player's"
        crowded = (f"machine {name}: the {whose} graph is full: the game counts its state machines and saved poses in 8 bits "
                   f"({MAX_COUNTED} at most), and the states before this one in mod and name order take what was left")
        numbered = (f"machine {name}: the {whose} graph is full: the game numbers its nodes in 16 bits ({MAX_NODES} at most), and the "
                    f"states before this one in mod and name order take what was left")
        own_ways = []
        for st, nb in plan[mid]:
            if not nb.own_ways:
                continue
            cost = _nodes_of(st, True)
            if cost > room:
                st.refuse(numbered)
                continue
            room -= cost
            own_ways.append((st, nb))
        if own_ways:
            out[mid] = (M, own_ways, None, None)
        if not items:
            continue
        if len(items) <= free or not nests or not (one or two):  # straight into M
            why = (f"machine {name} has room for {free} new states across all mods ({MAX_GLOBAL} global transitions, {num} its own) and "
                   f"an overlay machine does not nest: the states before this one in mod and name order take them") if not nests else crowded if free > 0 else full
            for st, _ in items[max(free, 0):]:
                st.refuse(why)
            kept = []
            for st, nb in items[:max(free, 0)]:
                cost = _nodes_of(st, True)
                if cost > room:
                    st.refuse(numbered)
                    continue
                room -= cost
                kept.append((st, nb))
            if kept:
                out[mid] = (M, own_ways + kept, None, None)
            continue
        levels, n_groups = (2, two) if two > one else (1, one)
        apart = (f"machine {name} has no room for a pose that begins in the stride: it needs a nested machine apart from the other states, "
                 f"and those take the free global transitions")
        kept, outers = [], {}
        for gi, group in enumerate(groups):
            if gi >= n_groups:
                why = full if levels == 2 and n_groups == free * MAX_GLOBAL else crowded
                if 0 < plain <= gi and (_outers(gi + 1, plain) if levels == 2 else gi + 1) > free:
                    why = apart
                for st, _ in group:
                    st.refuse(why)
                continue
            multi = ENTRIES[group[0][1].kind].multi
            if multi not in g.first:
                for st, _ in group:
                    st.refuse(f"machine {name} is full and the game's graph has no {multi} node to copy for a nested machine's entry")
                continue
            roles = ("machine", "pose", "wrapper", "list", "global")
            nids = [node_id("nest", name, gi, r) for r in roles]
            k = _outers(gi + 1, plain) - 1  # its outer machine, at two levels
            onids = [node_id("nest", name, "outer", k, r) for r in roles] if levels == 2 and k not in outers else []
            ids = nids + onids
            if len(set(ids)) != len(ids) or any(r in g.ids or r in taken for r in ids):
                for st, _ in group:
                    st.refuse(f"the node ids of nested machine {gi} of {name} are taken in the game's graph")
                continue
            over = 4 + (4 if onids else 0)  # its pose, wrapper, list and itself, and an outer machine's
            fit = []
            for st, nb in group:
                cost = _nodes_of(st, False)
                if over + cost > room:
                    st.refuse(numbered)
                    continue
                over += cost
                fit.append((st, nb))
            if not fit:
                continue
            room -= over
            taken.update(ids)
            if onids:
                outers[k] = onids
            kept.append((gi, fit, nids, k))
        counted -= len(kept) + len(outers)
        if kept:
            out[mid] = (M, own_ways + [x for _, grp, _, _ in kept for x in grp], kept, outers if levels == 2 else None)
    return out


def _nodes_of(st, local):
    """How many nodes a state takes: one per role, a nested one none of the local transitions'."""
    return len([r for r in st.rids if local or not r.startswith(("out.", "in."))])


def _check_clip(st, nb, ref, guid, clip_facts):
    """Why a clip of the state cannot be played, or None; keeps its facts."""
    facts = clip_facts(guid)
    if facts is None:
        return f"clip {ref!r} ({guid}) is not served: no {JOINT_ANIM} under that GUID in the mods' assets or the game"
    if not facts.get("fps"):
        return f"clip {ref!r} ({guid}) has 0 frames a second"
    if st.pose and facts.get("rootMotion"):
        return "a player pose cannot have root motion"
    own = clip_facts(nb.clip["animation"])
    if own is None:
        return f"the neighbour's clip {nb.clip['animation']} cannot be read, so the skeleton cannot be checked"
    if (facts["hierarchyHash"], facts["jointCount"]) != (own["hierarchyHash"], own["jointCount"]):
        return (f"clip {ref!r} ({guid}) is made for another skeleton: hierarchyHash 0x{facts['hierarchyHash']:016x}, "
                f"{facts['jointCount']} joints; the player's is 0x{own['hierarchyHash']:016x}, {own['jointCount']} joints")
    st.facts[guid] = facts
    return None


def _clip_node(st, nb, clip, role):
    w = {"$type": full_type("SampleAnimationClip"), "value": copy.deepcopy(nb.clip)}
    c = w["value"]
    f = st.facts[clip]
    h = fnv_guid(clip)
    c["id"] = {"value": st.rids[role]}
    c["animation"], c["animationHash"] = clip, {"value": h}
    c["animationDuration"] = PS.f32(f["frameCount"] / f["fps"])
    c["rootMotionAnimation"] = clip if f["rootMotion"] else ZERO
    c["rootMotionAnimationHash"] = {"value": h if f["rootMotion"] else 0}
    c["hasSequences"] = bool(f["sequences"])
    for x in GENDER_GUIDS:
        c[x] = ZERO
    for x in GENDER_HASHES:
        c[x] = {"value": 0}
    c["loop"] = st.loop if st.loop is not None else bool(f["loop"])
    if c["additiveType"] == "None":
        c["additiveReferenceAnimation"], c["additiveReferenceAnimationHash"] = clip, {"value": h}
    if st.timed:
        c["progressionPin"], c["loopMode"] = {"value": st.rids["start"]}, "Auto"  # its place in seconds; past the end the last picture, or round again
    if st.speed is not None:
        c["speedController"]["rawValueController"]["speedMultiplier"] = st.speed
    return w


def _start_node(g, st):
    """Rule 14: the seconds since the pose began, on the server's clock."""
    w = copy.deepcopy(g.first["FloatParameter"])
    w["value"]["id"], w["value"]["parameterHash"] = {"value": st.rids["start"]}, {"value": PS.progress_id(st.id)}
    return w


def _blend_node(g, st, b, path):
    """Rule 13, one blend: every field that says what is mixed and how is written, the rest is the graph's first BlendSpace_1D's."""
    w = copy.deepcopy(g.first["BlendSpace_1D"])
    c = w["value"]
    item = c["items"][0]
    items = []
    for i, (value, _, what) in enumerate(b.items):
        x = copy.deepcopy(item)
        node = f"blend{path}.{i}" if isinstance(what, PS.Blend) else f"clip{path}.{i}" if st.timed else None  # an item that is a node of its own
        clip = None if node else what
        f = st.facts[clip] if clip else None
        x["mode"], x["parameterValue"], x["applySpeedMultiplier"] = "Regular" if clip else "Advanced", value, True
        x["animationDuration"] = PS.f32(f["frameCount"] / f["fps"]) if clip else 0.0
        x["animation"], x["animationHash"] = clip or ZERO, {"value": fnv_guid(clip) if clip else 0}
        x["animationGenderAlternative"], x["animationGenderAlternativeHash"] = ZERO, {"value": 0}
        x["hasSequences"] = bool(f["sequences"]) if clip else False
        x["inputId"] = {"value": st.rids[node] if node else 0}
        items.append(x)
    c["id"], c["items"] = {"value": st.rids["blend" + path]}, items
    c["useParameterInputPin"], c["parameterHash"], c["parameterPinInputHash"] = False, {"value": b.number}, {"value": 0}
    c["loopMode"], c["loop"], c["additiveType"], c["additiveReferenceFrame"] = "Auto", st.loop, "None", 0
    for x in ("additiveReferenceAnimation", "additiveReferenceAnimationGenderAlternative"):
        c[x], c[x + "Hash"] = ZERO, {"value": 0}
    speed = c["speedController"]
    speed["useInputId"] = False
    # the outermost blend carries the state's speed: it plays the ones in it as well
    speed["rawValueController"].update(speedMultiplier=st.speed if st.speed is not None and b is st.blend else 1.0, exposeAsPin=False, inputHash={"value": 0})
    c["interpolationSpeed"], c["circularInputValue"] = b.smoothing, b.circular
    c["keepInputValueFixed"] = c["allowDirectBlending"] = c["animationContentAdditive"] = False
    return w


def _source_nodes(g, st, nb):
    """The nodes of rule 1, or of rules 13 and 14 for a blend and a pose on the clock. -> (nodes, the id of the one the state plays)."""
    nodes = [_start_node(g, st)] if st.timed else []
    if st.blend is None:
        return nodes + [_clip_node(st, nb, st.clip, "clip")], st.rids["clip"]

    def add(b, path):
        for i, (_, _, what) in enumerate(b.items):
            if isinstance(what, PS.Blend):
                add(what, f"{path}.{i}")
            elif st.timed:
                nodes.append(_clip_node(st, nb, what, f"clip{path}.{i}"))
        nodes.append(_blend_node(g, st, b, path))
    add(st.blend, "")
    return nodes, st.rids["blend"]


def _copy_of(kind, node, **fields):
    """A wrapped copy of a decoded node with the named fields replaced: every other field, including one the game adds later, is kept."""
    v = copy.deepcopy(node)
    v.update(fields)
    return {"$type": full_type(kind), "value": v}


def _state_nodes(g, st, nb, parent, local):
    """Rules 1 to 5 for one state. -> (nodes in rule 9's order, its global transition entry, its new transition ids)."""
    entry = ENTRIES[nb.kind]
    nodes, top = _source_nodes(g, st, nb)
    if nb.layer is not None:
        lb = copy.deepcopy(nb.layer)
        lb["id"], lb["layer"] = {"value": st.rids["layer"]}, {"value": st.rids["clip"]}
        nodes.append({"$type": full_type("LayerBlend"), "value": lb})
        top = st.rids["layer"]
    nodes.append(_copy_of("PoseResult", nb.pose, id={"value": st.rids["pose"]}, input={"value": top}))
    s = copy.deepcopy(nb.state)
    s["id"], s["debugName"], s["poseResult"] = {"value": st.rids["state"]}, f"{st.mod}.{st.name}", {"value": st.rids["pose"]}
    s["parentStateMachineId"] = {"value": parent}
    if st.blend_in is not None:
        s["retriggerBlendDuration"] = st.blend_in
    if st.sync:
        s["syncStartTime"] = True
    nodes.append({"$type": full_type("StateMachineState"), "value": s})
    nodes.append(entry.new(g.first[entry.single], st.rids["cond"], st.id))
    gt = nb.entry_fields()
    gt["toState"], gt["conditionNode"] = {"value": st.rids["state"]}, {"value": st.rids["cond"]}
    if st.blend_in is not None:
        gt["duration"] = st.blend_in
    trans = []
    if local:
        for i, t in enumerate(nb.outs):
            c = copy.deepcopy(t)
            c["id"], c["fromState"] = {"value": st.rids[f"out.{i}"]}, {"value": st.rids["state"]}
            nodes.append({"$type": full_type("StateMachineTransition"), "value": c})
            trans.append(st.rids[f"out.{i}"])
        for i, t in enumerate(nb.ins):
            nodes.append(entry.new(g.first[entry.single], st.rids[f"in.{i}.cond"], st.id))
            c = copy.deepcopy(t)
            c["id"], c["toState"], c["conditionNode"] = {"value": st.rids[f"in.{i}"]}, {"value": st.rids["state"]}, {"value": st.rids[f"in.{i}.cond"]}
            nodes.append({"$type": full_type("StateMachineTransition"), "value": c})
            trans.append(st.rids[f"in.{i}"])
    return nodes, gt, trans


def _nest(g, M, blank, parent, name, nids, states, entries, first_nb, ids, fade):
    """A copy of M named `name` holding `states`, entered by the global transitions `entries`, behind a wrapper state of the machine
    `parent` that is entered when the state input is one of `ids`. `fade`: the seconds that takes when its states begin in the stride
    (rule 15), else None. -> (the nodes in rule 9's order, the wrapper's global transition)."""
    inner_id, pose_id, wrapper_id, list_id, global_id = nids
    ref = copy.deepcopy(M["transitionRefInfo"])
    ref.update(fromState=[], toState=[], duration=[])
    inner = _copy_of("StateMachine", M, id={"value": inner_id}, states=[{"value": x} for x in states], transitions=[],
                     transitionRefInfo=ref, entryState={"value": states[0]}, parentStateMachineStateId={"value": wrapper_id},
                     globalTransitions=entries + [copy.deepcopy(blank) for _ in range(MAX_GLOBAL - len(entries))],
                     numGlobalTransitions=len(entries), globalTransitionNodeId={"value": global_id}, debugName=name)
    wgt = first_nb.entry_fields()
    wgt["toState"], wgt["conditionNode"] = {"value": wrapper_id}, {"value": list_id}
    if fade is not None:
        wgt["duration"] = fade
    wrapper = _copy_of("StateMachineState", first_nb.state, id={"value": wrapper_id}, debugName=name, poseResult={"value": pose_id},
                       parentStateMachineId={"value": parent}, retriggerBlendDuration=wgt["duration"], restartOnRetrigger=False,
                       **({"syncStartTime": True} if fade is not None else {}))
    entry = ENTRIES[first_nb.kind]
    return [inner, _copy_of("PoseResult", first_nb.pose, id={"value": pose_id}, input={"value": inner_id}), wrapper,
            entry.new_list(g.first[entry.multi], list_id, ids)], wgt


def _build(g, types, plan, report):
    """Writes the accepted states into the graph (g.value). -> (new node ids, touched machines, lists, selects)."""
    gtt = types.get(GT_TYPE)
    blank = Decoder(types).decode(gtt, b"\0" * gtt["size"])
    blocks, new_ids = {}, set()
    touched_lists, touched_selects = {}, {}
    used = g.value["usedInputIds"]["parameterIds"]
    used_before = len(used)

    def take_ids(st, nb):
        entry = ENTRIES[nb.kind]
        for lst in nb.lists:
            lst[entry.values].append({"value": st.id})
            touched_lists[lst["id"]["value"]] = touched_lists.get(lst["id"]["value"], 0) + 1
        for sel, pose in nb.selects:
            sel["values"].append({"value": st.id})
            sel["inputPoses"].append({"value": pose})
            touched_selects[sel["id"]["value"]] = touched_selects.get(sel["id"]["value"], 0) + 1
        if entry.used_ids:
            used.append({"value": st.id})
        read = [PS.progress_id(st.id)] if st.timed else []
        for number in read + ([b.number for b in st.blend.blends()] if st.blend is not None else []):
            floats = g.value["floatParameters"]["parameterIds"]
            if not any(x["value"] == number for x in floats):
                floats.append({"value": number})

    for M in g.machines:  # rule 11: machines in graph order
        mid = M["id"]["value"]
        if mid not in plan:
            continue
        _, items, groups, outers = plan[mid]
        block, gts, new_states, new_trans = [], [], [], []
        for st, nb in items:
            if groups is not None and not nb.own_ways:
                continue
            nodes, gt, trans = _state_nodes(g, st, nb, mid, local=True)
            block += nodes
            if not nb.own_ways:
                gts.append(gt)
            new_states.append(st.rids["state"])
            new_trans += trans
            take_ids(st, nb)
        if groups is not None:
            below = []  # the nested machines of the outer one being filled: (wrapper id, its global transition, first neighbour, ids, fade)
            for at, (gi, group, nids, k) in enumerate(groups):
                parent = mid if outers is None else outers[k][0]
                inner_gts, inner_states = [], []
                for st, nb in group:
                    nodes, gt, _ = _state_nodes(g, st, nb, nids[0], local=False)
                    block += nodes
                    inner_gts.append(gt)
                    inner_states.append(st.rids["state"])
                    take_ids(st, nb)
                first_nb, ids = group[0][1], [st.id for st, _ in group]
                fade = min(st.blend_in for st, _ in group) if group[0][0].sync else None  # one kind to a group
                nodes, wgt = _nest(g, M, blank, parent, f"kiln.nest.{M['debugName']}.{gi}", nids, inner_states, inner_gts, first_nb, ids, fade)
                block += nodes
                if outers is None:
                    gts.append(wgt)
                    new_states.append(nids[2])
                    continue
                below.append((nids[2], wgt, first_nb, ids, fade))
                if at + 1 < len(groups) and groups[at + 1][3] == k:
                    continue
                nodes, wgt = _nest(g, M, blank, mid, f"kiln.nest.{M['debugName']}.outer.{k}", outers[k], [x[0] for x in below],
                                   [x[1] for x in below], below[0][2], [i for x in below for i in x[3]],
                                   None if fade is None else min(x[4] for x in below))
                block += nodes
                gts.append(wgt)
                new_states.append(outers[k][2])
                below = []
        num = M["numGlobalTransitions"]
        if num + len(gts) > MAX_GLOBAL:
            raise MergeOff(f"machine {M['debugName']}: {num + len(gts)} global transitions")
        M["states"] += [{"value": x} for x in new_states]
        M["transitions"] += [{"value": x} for x in new_trans]
        M["globalTransitions"][num:num + len(gts)] = gts
        M["numGlobalTransitions"] = num + len(gts)
        blocks[mid] = block
        new_ids.update(n["value"]["id"]["value"] for n in block)
        report["machines"].append({"machine": M["debugName"], "states": len(items), "nested": len(groups) if groups else 0,
                                   **({"outer": len(outers)} if outers else {}),
                                   "globalTransitions": [num, num + len(gts)], "nodesAdded": len(block)})
    merged = []
    for n in g.wrapped:
        b = blocks.get(n["value"]["id"]["value"])
        if b is not None and n["value"]["type"] == "StateMachine":
            merged += b
        merged.append(n)
    g.value["nodeDefinitions"] = merged
    report["nodesAdded"] = len(new_ids)
    report["lists"], report["listEntries"] = len(touched_lists), sum(touched_lists.values())
    report["selects"] = len(touched_selects)
    report["usedInputIds"] = len(used) - used_before
    return new_ids, set(blocks), set(touched_lists), set(touched_selects)


# ---- clip facts ----

def _scalars(types, type_name, raw, names):
    """Scalar fields of a reflected struct at the start of `raw`, by name (no blob is decoded)."""
    from kfc import refl as R
    t = types.get(type_name)
    fmt = {R.K_U8: "<B", R.K_U16: "<H", R.K_U32: "<I", R.K_U64: "<Q", R.K_BOOL: "<?"}
    out = {}
    for f in types.all_fields(t):
        if f["name"] in names:
            ft = types.resolve(types.get(f["type"]))
            out[f["name"]] = struct.unpack_from(fmt[ft["kind"]], raw, f["offset"])[0]
    missing = [n for n in names if n not in out]
    if missing:
        raise MergeOff(f"the game's {type_name} has no field {', '.join(missing)}")
    return out


def _type_hash(types, name):
    if isinstance(name, str) and name.startswith("0x"):
        if not name[2:] or any(c not in "0123456789abcdefABCDEF" for c in name[2:]):
            raise ValueError(f"invalid 32-bit resource type {name}")
        value = int(name, 16)
        if value > 0xffffffff:
            raise ValueError(f"invalid 32-bit resource type {name}")
        return value
    t = types.get(name)
    return t["hash"] if t else fnv1a32(name.encode())


class ClipFacts:
    """clip_facts(guid) for the merge: a JointAnimation a mod serves (shared assets/assets.json "resource" entries), else the installed
    game's. A one-sided clip, root motion or sequences entry refuses that GUID on both sides. Root motion and sequences: a RootMotionAnimation or an
    AnimationSequenceContainer under the GUID served by any of them. Two mods serving the same clip with other facts: None (which one
    the game would get is not a rule of the merge)."""

    def __init__(self, types, mod_asset_dirs=(), kfc=None):
        import json
        import re
        import uuid
        self.types, self.kfc = types, kfc
        self.hashes = {n: _type_hash(types, n) for n in (JOINT_ANIM, ROOT_MOTION, SEQUENCES)}
        self.served = {}  # (guid, type hash) -> [file paths]
        self.one_sided = set()  # do not sample a clip whose resources can differ between server and client
        self.warnings = []
        for d in mod_asset_dirs:
            p = d / "assets.json"
            if not p.exists():
                continue
            doc = json.loads(re.sub(r"^\s*//.*$", "", p.read_text(encoding="utf-8"), flags=re.M))
            for index, e in enumerate(doc.get("entries", [])):
                if e.get("kind") != "resource" or int(e.get("part", 0)) != 0:
                    continue
                if not isinstance(e.get("guid"), str) or not isinstance(e.get("type"), str) or not isinstance(e.get("file"), str):
                    continue
                try:
                    guid = str(uuid.UUID(e["guid"]))
                except ValueError:
                    continue
                try:
                    th = _type_hash(types, e["type"])
                except ValueError as error:
                    self.warnings.append(f"{p}: entry {index} ({guid}): {error}")
                    continue
                if th in self.hashes.values():
                    if e.get("side") in ("client", "server"):
                        self.one_sided.add(guid)
                        continue
                    self.served.setdefault((guid, th), []).append(d / e["file"])
        self.cache = {}

    def _game_has(self, guid, th):
        return self.kfc is not None and self.kfc.has(ResourceKey(guid, th, 0))

    def _header(self, raw):
        v = _scalars(self.types, JOINT_ANIM, raw, ("hierarchyHash", "fps", "frameCount", "jointCount", "flags"))
        return {"hierarchyHash": v["hierarchyHash"], "jointCount": v["jointCount"], "fps": v["fps"], "frameCount": v["frameCount"],
                "loop": bool(v["flags"] & 1)}

    def __call__(self, guid):
        guid = guid.lower()
        if guid in self.one_sided:
            return None
        if guid in self.cache:
            return self.cache[guid]
        ja, rm, sq = self.hashes[JOINT_ANIM], self.hashes[ROOT_MOTION], self.hashes[SEQUENCES]
        files = self.served.get((guid, ja), [])
        facts = None
        if files:
            heads = []
            for f in files:
                try:
                    heads.append(self._header(f.read_bytes()))
                except (OSError, struct.error, MergeOff):
                    heads.append(None)
            if heads and all(h is not None and h == heads[0] for h in heads):
                facts = heads[0]
        elif self._game_has(guid, ja):
            facts = self._header(self.kfc.read(ResourceKey(guid, ja, 0)))
        if facts is not None:
            facts["rootMotion"] = bool(self.served.get((guid, rm))) or self._game_has(guid, rm)
            facts["sequences"] = bool(self.served.get((guid, sq))) or self._game_has(guid, sq)
        self.cache[guid] = facts
        return facts


def read_game_graph(kfc, types):
    """The player's graph bytes from the installed game."""
    return kfc.read(ResourceKey(PLAYER_GRAPH, types.get(GRAPH_TYPE)["hash"], 0))
