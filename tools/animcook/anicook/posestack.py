# SPDX-License-Identifier: MIT
"""How many poses an animation graph stacks at most on one creature while the game blends, and how many have room.

Read in the client (svn 27410447): every animated creature gets 131,072 bytes for it (0x920670), whatever its skeleton. A pose takes 48 bytes for
each joint, joints rounded up to four, and 16 more. A clip puts one pose on the stack, a blend takes two and puts one back, and every blend inside a
blend, every layer and every change of state still running holds one more. Nothing checks the end. How many changes of one state machine can run at
once has not been read yet: CHANGES is assumed."""

ROOM_BYTES = 131072
CHANGES = 3  # changes of one state machine (or pose selector) assumed to run at the same time
CLOSE = 2    # this few poses of room left is close


def pose_bytes(joints):
    return 48 * ((joints + 3) // 4 * 4) + 16


def room(joints):
    return ROOM_BYTES // pose_bytes(joints)


def most(value, changes=CHANGES):
    """The most poses an AnimationGraphResource2_0 value (cooked or decoded) holds at once, `changes` changes running in every state machine."""
    nodes = {n["value"]["id"]["value"]: n["value"] for n in value["nodeDefinitions"]}
    states = {}  # machine id -> its state ids
    for i, v in nodes.items():
        if v["type"] == "StateMachine":
            states[i] = [s["value"] for s in v["states"]]
    done, open_ = {}, set()

    def of(ref):
        i = ref["value"] if isinstance(ref, dict) else ref
        if i not in nodes or i in open_:
            return 0
        if i not in done:
            open_.add(i)
            done[i] = depth(i, nodes[i])
            open_.discard(i)
        return done[i]

    def depth(i, v):
        kind = v["type"]
        if kind == "BlendSpace_1D":
            items = [of(it["inputId"]) if it["inputId"]["value"] else 1 for it in v["items"]]
            return max(items, default=1) + (len(items) > 1)  # one side is held while the other is made
        if kind == "LayerBlend" or kind == "LayerBlendCharacterSpace":
            return max(of(v["base"]), 1 + of(v["layer"]))
        if kind == "StateMachine":
            each = [of(nodes[s]["poseResult"]) for s in states[i] if s in nodes]
            return max(each, default=1) + (changes if len(each) > 1 else 0)
        if kind in ("SelectPoseByParameterId", "SelectPoseByUint"):
            each = [of(x) for x in v["inputPoses"]]
            return max(each, default=1) + (changes if len(each) > 1 else 0)
        if kind == "SelectPoseByBool":
            return max(of(v["inputA"]), of(v["inputB"]), 1) + changes
        for field in ("input", "inputPose", "inputPoseCS", "inputPoseLS"):
            if field in v:
                return max(of(v[field]), 1)
        return 1  # a clip, an empty or a cached pose

    return of(value["rootNode"])


def new_shapes(value):
    """The graph holds something no cook before 0.2.0-dev.33.28 wrote: a blend inside a blend. Only such a graph may be refused."""
    return any(it["inputId"]["value"] for n in value["nodeDefinitions"] if n["value"]["type"] == "BlendSpace_1D" for it in n["value"]["items"])


def check(value, joints, changes=CHANGES):
    """-> ({"most", "room", "changesAssumed"}, the message to say or None, whether the cook refuses)."""
    info = {"most": most(value, changes), "room": room(joints), "changesAssumed": changes}
    if info["most"] <= info["room"] - CLOSE:
        return info, None, False
    over = info["most"] > info["room"]
    message = (f"poses: up to {info['most']} stacked at once with {changes} changes of state running in every state machine; "
               f"{joints} joints have room for {info['room']}" + (". The game does not check: a creature that needs more writes past its memory"
                                                                 if over else ". Close to the end") +
               ". Fewer blends inside blends, layers or joints make room")
    return info, message, over and new_shapes(value)
