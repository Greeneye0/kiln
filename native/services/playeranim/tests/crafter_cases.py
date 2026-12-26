#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Check the native crafter cook with the independent KFC decoder and sampler. All game data stays in the test directory."""
import json
import math
import re
import struct
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[3]
sys.path[:0] = [str(ROOT / "tools" / t) for t in ("animcook", "kfc", "modelcook")]
from anicook import playergraph as PG, villagergraph as VG, posestack
from kfc import anim, animgraph
from kfc.archive import Kfc, ResourceKey
from kfc.blob import Decoder
from kfc.refl import TypeDb
from kfc.util import fnv1a32

TYPES = TypeDb(json.loads((ROOT / "tools/animcook/types/anim-types.json").read_text()))
GRAPH = PG.GRAPH_TYPE
CLIP = "keen::JointAnimation"
MASK = "keen::anim_graph::BoneMaskResource"
RIG = "keen::ModelHierarchyResource"
SEQ = "keen::AnimationSequenceContainer"
RIGS = re.findall(r'constexpr Crafter \w+\{"([\da-f-]+)", "([\da-f-]+)"\}', (HERE.parents[1] / "villager_templates.h").read_text())
assert len(RIGS) == 8
OUT = Path(sys.argv[2])


def decode(data):
    return PG.Graph(Decoder(TYPES, max_array=100000).decode(TYPES.get(GRAPH), data))


def resources(v):
    if isinstance(v, dict):
        for k, x in v.items():
            if k in ("animation", "animationGenderAlternative", "additiveReferenceAnimation", "additiveReferenceAnimationGenderAlternative") and x != VG.ZERO:
                yield x, CLIP, v[k+"Hash"]["value"], v.get("hasSequences", False) and k == "animation"
            if k == "boneMask" and x != VG.ZERO:
                yield x, MASK, 0, False
            yield from resources(x)
    elif isinstance(v, list):
        for x in v:
            yield from resources(x)


def prepare():
    kfc = Kfc(Path(sys.argv[3]))

    def save(guid, kind):
        b = kfc.read((guid, fnv1a32(kind), 0))
        (OUT / f"{guid}-{fnv1a32(kind)}").write_bytes(b)
        return b

    src = save("402df515-5965-4b01-a17b-17d482a91af4", GRAPH)
    player = save("21319e83-5087-4fff-8795-22997843649e", GRAPH)
    merged, report = VG.merge(src, player, TYPES)
    assert merged, report
    (OUT / "combat").write_bytes(merged)
    save(decode(src).value["hierarchy"], RIG)
    clips = set(resources(decode(merged).nodes))
    for guid, kind, _, required in clips:
        save(guid, kind)
        if kind == CLIP and kfc.has(ResourceKey(guid, fnv1a32(SEQ), 0)):
            save(guid, SEQ)
        elif required:
            raise ValueError(f"missing original clip notifies for {guid}")
    for graph, rig in RIGS:
        save(graph, GRAPH)
        save(rig, RIG)


def check():
    total = 0
    for graph, rig in RIGS:
        old = decode((OUT / f"{graph}-{fnv1a32(GRAPH)}").read_bytes())
        new = decode((OUT / graph).read_bytes())
        assert new.value["hierarchy"] == rig
        main = next(n for n in new.machines if n["debugName"] == "Main")
        assert main["states"][:-3] == old.machines[0]["states"]
        assert main["numGlobalTransitions"] == 33
        assert {0x6390de69, 0xe62f5023, 0x25369c6d, 0x28689701, 0xa34996b4, 0x437eb54d, 0xc135ab10} <= new.compared
        for n in old.nodes:
            if n["type"] != "StateMachine" and n["id"] != old.value["rootNode"]:
                assert new.by_id[n["id"]["value"]] == n
        h = (OUT / f"{rig}-{fnv1a32(RIG)}").read_bytes()
        default = anim.parse_default_pose(h)
        joints = len(default[0])
        rel, count = struct.unpack_from("<iI", h, 16)
        hh = anim.hierarchy_hash(struct.unpack_from(f"<{count}I", h, 16+rel))
        assert all(0 < i < joints for i in new.value["slotBoneIndexMapping"][8:10])
        depth = posestack.most(new.value)
        assert depth <= posestack.room(joints)
        run = new.by_id[VG.node_id("run.a")]["items"][0]["animation"]
        seen = set()
        for guid, kind, key, seq in set(resources([n for n in new.nodes if n["id"]["value"] not in old.ids])):
            assert kind == MASK or key == animgraph.fnv_guid(guid)
            if seq:
                assert (OUT / f"{guid}-{fnv1a32(SEQ)}").exists(), guid
            if guid in seen:
                continue
            seen.add(guid)
            raw = (OUT / f"{guid}-{fnv1a32(kind)}").read_bytes()
            if kind == MASK:
                assert len(raw) == 8 + 8*joints
                continue
            clip = anim.parse(raw)
            assert anim.build(clip) == raw and clip.joint_count == joints and clip.hierarchy_hash == hh
            for t in [0, (clip.frame_count-1) / 2, clip.frame_count-1]:
                rot, pos, scale = anim.sample_frame(clip, t, default)
                assert all(abs(sum(x*x for x in q)-1) < .01 for q in rot)
                assert all(math.isfinite(x) for v in pos+scale for x in v)
                assert pos[2:] == [list(p) for p in default[1][2:]]
                if guid == run:
                    # In model space a root turn about Y leaves the hips above the feet.
                    # A direct copy of the carpenter's bind rotation would invert him.
                    x, y, z, w = rot[0]
                    a, b, c = pos[1]
                    height = 2*(x*y+w*z)*a + (1-2*(x*x+z*z))*b + 2*(y*z-w*x)*c
                    assert height > .2, (graph, guid, height)
            total += 1
        assert run in seen and len(seen) > 200
        assert any(n.get("debugName") == "Run" for n in new.nodes)
        print(graph, joints, "joints", depth, "poses", len(seen), "resources")
    print("crafter clips checked", total)


if __name__ == "__main__":
    prepare() if sys.argv[1] == "prepare" else check()
