# SPDX-License-Identifier: MIT
"""How many poses an animation graph stacks at most on one creature while the game works it out, and how many have room.

Read in the client (svn 27410447, the War Horse mod's reading): every animated creature gets 131,072 bytes for them (0x920670, the server the same),
whatever its skeleton. A pose takes 48 bytes for each joint, joints rounded up to four, and 16 more. Nothing checks the end. What a node costs:
a clip one pose, two if it is additive; a blend by a number its two neighbours one after the other, the first lying there while the second is worked
out, one more if it blends directly or is additive; a state machine one more than its deepest state, however many of its changes run (they are worked
off one after the other), and one more on top if a change takes no time; a layer the body while the layer is worked out; a leg solver and a choice of
poses one more. A node of a kind not read is not counted: it is named."""

ROOM_BYTES = 131072
CLOSE = 3  # fewer poses than this to spare is close
# kind -> the field of its one pose input, for the nodes that add nothing of their own
SAME = {"PoseResult": "input", "StateMachineState": "poseResult", "CharacterToLocalPose": "inputPoseCS", "LocalToCharacterPose": "inputPoseLS",
        "SaveCachedPose": "inputPose"}
ONE = ("EmptyOverridePose", "EmptyAdditivePose", "PostProcessInput", "UseCachedPose")


class Unknown(Exception):
    """The graph holds a node whose cost has not been read."""


def pose_bytes(joints):
    return 48 * ((joints + 3) // 4 * 4) + 16


def room(joints):
    return ROOM_BYTES // pose_bytes(joints)


def most(value):
    """The most poses an AnimationGraphResource2_0 value (cooked or decoded) holds at once. Raises Unknown."""
    nodes = {n["value"]["id"]["value"]: n["value"] for n in value["nodeDefinitions"]}
    done, open_ = {}, set()

    def of(ref):
        i = ref["value"] if isinstance(ref, dict) else ref
        if i not in nodes:
            return 0
        if i in open_:
            raise Unknown("a node that leads back to itself")
        if i not in done:
            open_.add(i)
            done[i] = depth(nodes[i])
            open_.discard(i)
        return done[i]

    def after(first, second):
        """`first` is worked out and stays while `second` is worked out."""
        return max(first, second + 1)

    def depth(v):
        kind = v["type"]
        if kind in ONE:
            return 1
        if kind in SAME:
            return of(v[SAME[kind]])
        if kind == "SampleAnimationClip":
            return 1 if v.get("additiveType", "None") == "None" else 2
        if kind == "BlendSpace_1D":
            items = [of(it["inputId"]) if it["inputId"]["value"] else 1 for it in v["items"]]
            pairs = list(zip(items, items[1:])) + ([(items[-1], items[0])] if v.get("circularInputValue") and len(items) > 1 else [])
            deep = max((after(*p) for p in pairs), default=items[0] if items else 1)
            return deep + bool(v.get("allowDirectBlending")) + (v.get("additiveType", "None") != "None")
        if kind == "StateMachine":
            changes = list(v.get("globalTransitions", [])[:v.get("numGlobalTransitions", 0)])
            changes += [nodes[t["value"]] for t in v.get("transitions", []) if t["value"] in nodes]
            deep = max((of(s) for s in v["states"]), default=0)
            return deep + 1 + any(t["duration"] <= 0 for t in changes)
        if kind in ("LayerBlend", "LayerBlendCharacterSpace"):
            base, layer = (("baseCS", "layerCS") if "baseCS" in v else ("base", "layer"))
            return after(of(v[base]), of(v[layer]))
        if kind == "SelectPoseByBool":
            return max(of(v["inputA"]), of(v["inputB"])) + 1
        if kind in ("SelectPoseByParameterId", "SelectPoseByUint"):
            return max((of(x) for x in v["inputPoses"]), default=1) + 1
        if kind in ("GenericFeetIKSolver", "BipedFeetIKSolver"):
            return of(next((x for k, x in v.items() if k.startswith("inputPose")), 0)) + 1
        raise Unknown(f"a node of the kind {kind}")

    deep = of(value["rootNode"])
    finished = value.get("postProcessRootNode") or {}
    if finished.get("value"):
        deep = max(deep, of(finished) + 1)  # the finished pose lies there while the legs are solved
    return deep


def new_shapes(value):
    """The graph holds something no cook before 0.2.0-dev.33.28 wrote: a blend inside a blend, or a foot solver. Only such a graph may be refused."""
    return bool((value.get("genericFeetIkNodeId") or {}).get("value")) or \
        any(it["inputId"]["value"] for n in value["nodeDefinitions"] if n["value"]["type"] == "BlendSpace_1D" for it in n["value"]["items"])


def check(value, joints, raw=False):
    """-> ({"most", "room"}, the message to say or None, whether the cook refuses). raw: a graph the mod wrote node by node. It may leave out
    fields (they are 0 in the game's bytes) and could hold a blend inside a blend before 0.2.0-dev.33.28: it is counted if it can be, never refused."""
    try:
        deep = most(value)
    except Unknown as e:
        return {"room": room(joints)}, f"poses: not counted, the graph holds {e}", False
    except (KeyError, TypeError, AttributeError, RecursionError) as e:
        if not raw:
            raise
        said = f"a node or the graph has no {e}" if isinstance(e, KeyError) else "its nodes are not written as tools/kfc decodes them"
        return {"room": room(joints)}, f"poses: not counted, {said}", False
    info = {"most": deep, "room": room(joints)}
    if info["room"] - deep >= CLOSE:
        return info, None, False
    over = deep > info["room"]
    message = (f"poses: up to {deep} stacked at once; {joints} joints have room for {info['room']}" +
               (". The game does not check: a creature that needs more writes past its memory" if over else ". Close to the end") +
               ". Fewer blends inside blends, layers or joints make room")
    return info, message, over and not raw and new_shapes(value)
