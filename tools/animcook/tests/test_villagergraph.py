# SPDX-License-Identifier: MIT
"""The player's combat machines merged into the villager's graph (anicook/villagergraph.py), without game files: a small villager-like
graph and a small player-like graph written with kfc.animgraph.Nodes and the bundled reflection, the merge run on their bytes, the result
decoded and checked rule by rule. With KILN_VILLAGER_GRAPH and KILN_PLAYER_GRAPH (the game's two graphs, read by path; KILN_TYPES: a type
dump of the game's exe, else the bundled layouts) the real-graph case runs too. `python3 -m unittest discover -s tools/animcook/tests -p test_villagergraph.py`."""
import copy
import json
import os
import sys
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

from anicook import graphgen as G, playergraph as PG, playerstates as PS, villagergraph as VG  # noqa: E402
from kfc import animgraph as A  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")
GRAPH = PG.GRAPH_TYPE
SI, FAMILY, FEMALE, LEAN, AIM = A.STATE_INPUT, 0x6287FE46, 0xD62FDAD5, 0x399D81A5, 0xE8AAD2A8
MOVING = 0x0D5E0B74  # the game's bool from DynamicLocomotion.flags WantsToMove: MineOre's select
SKELETON = G.derive("game", "skeleton", "player")
ZERO = A.ZERO


def sid(name):
    return A.fnv_guid(G.derive("game", "state", name))


def cg(name):
    return G.derive("game", "clip", name)


def blank_unused(value):
    """The game's unused global transition entries are zero bytes (kfc.animgraph writes another eventMode in them)."""
    gtt = TYPES.get(PG.GT_TYPE)
    blank = Decoder(TYPES).decode(gtt, b"\0" * gtt["size"])
    for x in value["nodeDefinitions"]:
        v = x["value"]
        if v["type"] == "StateMachine":
            v["globalTransitions"][v["numGlobalTransitions"]:] = [dict(blank) for _ in range(A.MAX_GLOBAL - v["numGlobalTransitions"])]


def used_of(n):
    return VG.used_rule([x["value"] for x in n.nodes])


def encode(value):
    return Encoder(TYPES).encode(TYPES.get(GRAPH), value)


def decode(raw):
    return Decoder(TYPES, max_array=1 << 26).decode(TYPES.get(GRAPH), raw)


class Villager:
    """A villager-like graph: Main (no parent) with Idle, Walk, Run and a nested emote machine entered on a BoolOrMultiple, every pose a
    SelectPoseByBool over a male and a female clip on a negated bool; the root an additive layer of a lean blend space over Main.
    `fill`: how many more plain states Main has; `with_sprint`: a Sprint state of its own; `run_takes_sprint`: Run entered on a list of
    Run and Sprint (the game's own Sprint compare on Run's entry); `number`: a FloatParameter node, which a pose on the clock is copied from."""

    def __init__(self, fill=0, extra_ids=(), skeleton=SKELETON, with_sprint=False, run_takes_sprint=False, number=False):
        n = self.n = A.Nodes("villager")
        if number:
            n._add("FloatParameter", "number", parameterHash={"value": LEAN})
        self.female = n._add("BoolParameter", "b.female", parameterHash={"value": FEMALE})
        self.male = n._add("BoolNegate", "b.male", input={"value": self.female})
        names = ["Idle", "Walk", "Run"] + [f"Fill{i:02d}" for i in range(fill)] + list(extra_ids)
        if with_sprint:
            names.append("Sprint")
        states = {nm: n.state(f"s.{nm}", nm, n.pose(f"p.{nm}", self.gender(nm, dur=0.75 if nm == "Run" else 1.0)), "main", retrigger=0.3) for nm in names}
        e1 = n.state("s.e1", "Emote_Greet_01", n.pose("p.e1", self.gender("e1")), "emotes")
        e2 = n.state("s.e2", "Emote_Greet_02", n.pose("p.e2", self.gender("e2")), "emotes")
        c1, c2 = n.id_equals("c.e1", SI, sid("Emote_Greet_01")), n.id_equals("c.e2", SI, sid("Emote_Greet_02"))
        emotes = n.machine("emotes", "Emotes_Greed", [e1, e1, e2], e1, parent_state=n.nid("s.emotes"), global_transitions=[(e1, 0.3, c1), (e2, 0.3, c2)])
        s_em = n.state("s.emotes", "Emotes_Greed", n.pose("p.emotes", emotes), "main", restart=False)
        any_emote = n._add("BoolOrMultiple", "c.any.emote", entries=[{"value": n.id_equals("c.any.e1", SI, sid("Emote_Greet_01"))},
                                                                     {"value": n.id_equals("c.any.e2", SI, sid("Emote_Greet_02"))}])
        def entry(nm):
            if nm == "Run" and run_takes_sprint:
                return n.id_equals_any("c.Run", SI, [sid("Run"), VG.SPRINT_INPUT])
            return n.id_equals(f"c.{nm}", SI, VG.SPRINT_INPUT if nm == "Sprint" else sid(nm))
        gts = [(states[nm], 0.3, entry(nm)) for nm in names] + [(s_em, 0.3, any_emote)]
        self.main = n.machine("main", "Main", [states["Idle"]] + list(states.values()) + [s_em], states["Idle"], global_transitions=gts)
        lean = n.blend("lean", LEAN, [(-90.0, cg("lean.l"), 0.15, False), (90.0, cg("lean.r"), 0.15, False)])
        root = n.pose("root", n.layer("layer", self.main, lean))
        self.value = A.graph_value(n, skeleton, root, floats=(LEAN,), bools=(FEMALE,), ids=(SI,), used=used_of(n))
        self.value["clothColliderReference"] = G.derive("game", "cloth", "villager")
        blank_unused(self.value)
        G.check_fields(TYPES, self.value)

    def gender(self, name, dur=2.0):
        n = self.n
        return n._add("SelectPoseByBool", f"sel.{name}", inputA={"value": n.clip(f"clip.{name}.m", cg(name + ".m"), dur)},
                      inputB={"value": n.clip(f"clip.{name}.f", cg(name + ".f"), dur)}, selectA={"value": self.male}, blendTimeA=0.3,
                      blendTimeB=0.3, syncInputs=True, keepInputValueFixed=False, blendCurve="Linear", blendProfile=ZERO)

    def value_of(self, nid):
        return next(x["value"] for x in self.n.nodes if x["value"]["id"]["value"] == nid)

    def raw(self):
        return encode(self.value)


class Player:
    """A player-like graph with the shapes of the game's: SM_Main holding Hit, Block (an override layer of a select by weapon family over
    a cached block-legs machine), Stun and Die_Idle (machines), Die and the melee wrapper (an additive aim offset over SM_Melee_Attack_FullBody,
    one state per style, each a machine; the unarmed one entered by local transitions only) and Use_Tools_Items (SM_Use_Tools_Items_FullBody:
    Sleep and Mine, which holds SM_Mine_FullBody with the chop and ore states over cached machines), entered on lists and on BoolOrMultiples;
    SM_Idle_FullBody with Idle_Combat_FullBody; SM_Overlay (a rest state and a hit flinch on an overlay, an auto transition back) behind a
    cached layer; a sync pair inside the block legs and one with a node outside every copy; inputs the villager's graph does not declare."""

    STYLE_STATES = [s for _, s in VG.STYLES]

    def __init__(self, skip=(), entry_of_hit=None, sync_outside=True):
        n = self.n = A.Nodes("player")
        self.ids = {}
        # SM_Idle_FullBody
        s_ib = n.state("s.idle.base", "Idle_Base_FullBody", n.pose("p.idle.base", self.clip("idle.base", loop=True)), "sm.idle")
        s_ic = n.state("s.idle.combat", "Idle_Combat_FullBody", n.pose("p.idle.combat", self.by_family("idle.combat")), "sm.idle")
        m_idle = n.machine("sm.idle", "SM_Idle_FullBody", [s_ib, s_ib, s_ic], s_ib, parent_state=n.nid("s.grounded"),
                           global_transitions=[(s_ib, 0.3, n.id_equals("c.idle", SI, sid("Idle"))),
                                               (s_ic, 0.3, n.id_equals("c.idle.combat", SI, sid("IdleCombat")))])
        # the melee machines
        wrappers, all_ids = [], []
        for i, name in enumerate(self.STYLE_STATES):
            if name in skip:
                continue
            key = f"st{i}"
            a = n.state(f"s.{key}.a", f"Attack_{key}_01", n.pose(f"p.{key}.a", self.clip(f"{key}.a")), f"sm.{key}")
            b = n.state(f"s.{key}.b", f"Attack_{key}_02", n.pose(f"p.{key}.b", self.sel_bool(f"{key}.b")), f"sm.{key}")
            ida, idb = sid(f"{key}.a"), sid(f"{key}.b")
            if i == 0:  # unarmed: local transitions only
                tr = [n.transition(f"t.{key}.ab", a, b, 0.15, n.id_equals(f"c.{key}.ab", SI, idb)),
                      n.transition(f"t.{key}.ba", b, a, 0.15, n.id_equals(f"c.{key}.ba", SI, ida))]
                m = n.machine(f"sm.{key}", f"SM_{name}", [a, b], a, parent_state=n.nid(f"w.{key}"), transitions=tr)
            else:
                m = n.machine(f"sm.{key}", f"SM_{name}", [a, a, b], a, parent_state=n.nid(f"w.{key}"),
                              global_transitions=[(a, 0.15, n.id_equals(f"c.{key}.a", SI, ida)), (b, 0.15, n.id_equals(f"c.{key}.b", SI, idb))])
            w = n.state(f"w.{key}", name, n.pose(f"p.w.{key}", m), "sm.melee", restart=False)
            wrappers.append((w, n.id_equals_any(f"l.w.{key}", SI, [ida, idb])))
            all_ids.append([ida, idb])
        m_melee = n.machine("sm.melee", VG.MELEE_MACHINE, [wrappers[0][0]] + [w for w, _ in wrappers], wrappers[0][0], parent_state=n.nid("s.melee"),
                            global_transitions=[(w, 0.1, lst) for w, lst in wrappers])
        aim = n._add("FloatParameter", "f.aim", parameterHash={"value": AIM})
        aim_blend = n.blend("aim", 0, [(-1.0, cg("aim.d"), 0.1, False), (1.0, cg("aim.u"), 0.1, False)])
        n.value_of = None
        save_aim = self.save("save.aim", aim_blend, "Melee_AimOffset_Additive")
        use_aim = n._add("UseCachedPose", "use.aim", cachedPose={"value": save_aim}, cachedPoseDebugName="Melee_AimOffset_Additive")
        self.aim = aim
        p_melee = n.pose("p.melee", n.layer("lb.melee", m_melee, use_aim, weight=0.5))
        # the block legs, cached, with a sync pair
        legs_a, legs_b = self.clip("legs.a", loop=True), self.clip("legs.b", loop=True)
        s_la = n.state("s.legs.a", "Idle_Block", n.pose("p.legs.a", legs_a), "sm.legs")
        s_lb = n.state("s.legs.b", "Move_Block", n.pose("p.legs.b", legs_b), "sm.legs")
        m_legs = n.machine("sm.legs", "SM_Block_Locomotion", [s_la, s_la, s_lb], s_la, transitions=[n.transition("t.legs", s_la, s_lb, 0.2, 0, auto=True)])
        container = n._add("Container", "container.legs", poseResult={"value": n.pose("p.legs", m_legs)}, debugName="BlockLocomotion")
        save_legs = self.save("save.legs", container, "Block_Locomotion_Fullbody")
        use_legs = n._add("UseCachedPose", "use.legs", cachedPose={"value": save_legs}, cachedPoseDebugName="Block_Locomotion_Fullbody")
        p_block = n.pose("p.block", n.layer("lb.block", use_legs, self.by_family("block"), additive=False, bone_mask=G.derive("game", "mask", "upper")))
        # Stun, Die_Idle: machines
        st1 = n.state("s.stun.a", "Stun_Start_FullBody", n.pose("p.stun.a", self.by_family("stun.a")), "sm.stun")
        st2 = n.state("s.stun.b", "Stun_Loop_FullBody", n.pose("p.stun.b", self.by_family("stun.b")), "sm.stun")
        m_stun = n.machine("sm.stun", "SM_Stun_FullBody", [st1, st1, st2], st1, parent_state=n.nid("s.stun"),
                           global_transitions=[(st1, 0.1, n.id_equals("c.stun.a", SI, sid("StunStart"))), (st2, 0.1, n.id_equals("c.stun.b", SI, sid("Stun")))])
        dl = n.state("s.dl", "Death_Loop", n.pose("p.dl", self.by_family("dl")), "sm.dl")
        m_dl = n.machine("sm.dl", "SM_Die_Idle_Fullbody", [dl, dl], dl, parent_state=n.nid("s.dieidle"), global_transitions=[(dl, 0.3, n.id_equals("c.dl", SI, sid("DeathLoop")))])
        # the tools: SM_Use_Tools_Items_FullBody with Sleep (entered on an id a villager may use himself) and Mine, which holds
        # SM_Mine_FullBody: the chop loop and end, and MineOre, a select on WantsToMove over the cached tool legs and the cached
        # mining machine, as the game's
        m_tl = n.machine("sm.toollegs", "SM_LocomotionTools_LowerBody", [n.state("s.toollegs", "Idle", n.pose("p.toollegs", self.clip("toollegs", loop=True)),
                                                                                 "sm.toollegs")] * 2, n.nid("s.toollegs"))
        c_tl = n._add("Container", "container.toollegs", poseResult={"value": n.pose("p.toollegs.c", m_tl)}, debugName="LocomotionTools_LowerBody")
        u_tl = n._add("UseCachedPose", "use.toollegs", cachedPose={"value": self.save("save.toollegs", c_tl, "LocomotionTool_LowerBody")},
                      cachedPoseDebugName="LocomotionTool_LowerBody")
        s_mining = n.state("s.mining", "Mine", n.pose("p.mining", self.clip("mining", loop=True, dur=1.0)), "sm.mining")
        m_mining = n.machine("sm.mining", "SM_Mining", [s_mining], s_mining)
        c_mining = n._add("Container", "container.mining", poseResult={"value": n.pose("p.mining.c", m_mining)}, debugName="Mining")
        u_mining = n._add("UseCachedPose", "use.mining", cachedPose={"value": self.save("save.mining", c_mining, "Mining")}, cachedPoseDebugName="Mining")
        moving = n._add("BoolParameter", "b.moving", parameterHash={"value": MOVING})
        ore = n._add("SelectPoseByBool", "sel.ore", inputA={"value": u_tl}, inputB={"value": u_mining}, selectA={"value": moving}, blendTimeA=0.2,
                     blendTimeB=0.2, syncInputs=False, keepInputValueFixed=False, blendCurve="Linear", blendProfile=ZERO)
        mw_loop = n.state("s.mw.loop", "Mine_Wood_Loop", n.pose("p.mw.loop", self.clip("mw.loop", loop=True)), "sm.mine")
        mw_end = n.state("s.mw.end", "Mine_Wood_End", n.pose("p.mw.end", self.clip("mw.end")), "sm.mine")
        mw_ore = n.state("s.mw.ore", "MineOre", n.pose("p.mw.ore", ore), "sm.mine")
        m_mine = n.machine("sm.mine", "SM_Mine_FullBody", [mw_loop, mw_end, mw_loop, mw_ore], mw_loop, parent_state=n.nid("s.tools.mine"),
                           global_transitions=[(mw_end, 0.3, n.id_equals_any("l.mw.end", SI, [sid("MineWoodEnd")])),
                                               (mw_loop, 0.3, n.id_equals_any("l.mw.loop", SI, [sid("MineWoodLoop")])),
                                               (mw_ore, 0.3, n.id_equals_any("l.mw.ore", SI, [sid("MineOre")]))])
        t_sleep = n.state("s.tools.sleep", "Sleep", n.pose("p.tools.sleep", self.clip("sleep", loop=True)), "sm.tools")
        t_mine = n.state("s.tools.mine", "Mine", n.pose("p.tools.mine", m_mine), "sm.tools", restart=False)
        self.mine_ids = [sid("MineOre"), sid("MineWoodLoop"), sid("MineWoodEnd")]
        m_tools = n.machine("sm.tools", "SM_Use_Tools_Items_FullBody", [t_sleep, t_sleep, t_mine], t_sleep, parent_state=n.nid("s.tools"),
                            global_transitions=[(t_sleep, 0.3, n.id_equals_any("l.tools.sleep", SI, [sid("Sleep")])),
                                                (t_mine, 0.3, n.id_equals_any("l.tools.mine", SI, self.mine_ids))])
        # SM_Main
        main = {}
        main["g"] = n.state("s.grounded", "GroundedLocomotion_FullBody", n.pose("p.grounded", m_idle), "sm.main", restart=False)
        main["hit"] = n.state("s.hit", "Hit_FullBody", n.pose("p.hit", self.by_family("hit")), "sm.main", retrigger=0.01)
        main["block"] = n.state("s.block", "Block_FullBody", p_block, "sm.main")
        main["stun"] = n.state("s.stun", "Stun_FullBody", n.pose("p.stun", m_stun), "sm.main", restart=False)
        main["die"] = n.state("s.die", "Die_FullBody", n.pose("p.die", self.by_family("die")), "sm.main", retrigger=0.1)
        main["dieidle"] = n.state("s.dieidle", "Die_Idle_Fullbody", n.pose("p.dieidle", m_dl), "sm.main", retrigger=0.0, restart=False)
        main["melee"] = n.state("s.melee", "Melee_Attack_FullBody", p_melee, "sm.main", restart=False)
        main["tools"] = n.state("s.tools", "Use_Tools_Items", n.pose("p.tools", m_tools), "sm.main", restart=False)
        melee_any = n._add("BoolOrMultiple", "c.melee", entries=[{"value": n.id_equals_any(f"l.melee.{i}", SI, ids)} for i, ids in enumerate(all_ids)])
        tools_any = n._add("BoolOrMultiple", "c.tools", entries=[{"value": n.id_equals_any("l.tools.0", SI, [sid("Sleep")])},
                                                                 {"value": n.id_equals_any("l.tools.1", SI, self.mine_ids)}])
        hit_cond = entry_of_hit(n) if entry_of_hit else n.id_equals("c.hit", SI, sid("Hit"))
        gts = [(main["g"], 0.3, n.id_equals_any("l.g", SI, [sid("Idle"), sid("IdleCombat")])), (main["hit"], 0.01, hit_cond),
               (main["block"], 0.1, n.id_equals("c.block", SI, sid("Block"))), (main["stun"], 0.05, n.id_equals_any("l.stun", SI, [sid("StunStart"), sid("Stun")])),
               (main["dieidle"], 0.3, n.id_equals_any("l.dieidle", SI, [sid("DeathLoop")])), (main["melee"], 0.1, melee_any),
               (main["die"], 0.1, n.id_equals("c.die", SI, sid("Dead"))), (main["tools"], 0.3, tools_any)]
        t_out = n.transition("t.melee.out", main["melee"], main["g"], 0.3, n.id_equals("c.melee.out", SI, sid("Jump")))
        m_main = n.machine("sm.main", "SM_Main", [main["g"]] + list(main.values()), main["g"], global_transitions=gts, transitions=[t_out])
        # SM_Overlay behind a cached layer
        rest = n.state("s.ov.rest", "Empty_Overlay", n.pose("p.ov.rest", n.empty_additive("ov.empty")), "sm.ov")
        flinch = n.state("s.ov.hit", "Player_Hit_Overlay", n.pose("p.ov.hit", self.clip("ov.hit")), "sm.ov")
        m_ov = n.machine("sm.ov", VG.OVERLAY, [rest, rest, flinch], rest, global_transitions=[(flinch, 0.0, n.overlay_active("c.ov", 0xC6B6F9D4)),
                                                                                              (rest, 0.02, n.id_equals_any("l.ov.rest", SI, [sid("Jump")]))],
                         transitions=[n.transition("t.ov.back", flinch, rest, 0.15, 0, auto=True)])
        ov_save = self.save("save.ov", n.pose("p.ov", m_ov), "Overlay")
        ov_use = n._add("UseCachedPose", "use.ov", cachedPose={"value": ov_save}, cachedPoseDebugName="Overlay")
        # SM_Locomotion_Sprint_FullBody (not transplanted, read for forward male+female Sprint clips)
        sp_sel = self.by_family("sprint", dur=0.5, loop=True)
        sp_inner = self.advanced_blend("bs.sprint.inner", LEAN, [(-120.0, self.clip("sprint.l", loop=True)), (0.0, sp_sel), (120.0, self.clip("sprint.r", loop=True))])
        sp_outer = self.advanced_blend("bs.sprint.outer", AIM, [(-35.0, self.clip("sprint.tl", loop=True)), (0.0, sp_inner), (35.0, self.clip("sprint.tr", loop=True))])
        s_sp = n.state("s.sprint", VG.PLAYER_SPRINT_STATE, n.pose("p.sprint", sp_outer), "sm.sprint")
        n.machine("sm.sprint", VG.PLAYER_SPRINT_MACHINE, [s_sp, s_sp], s_sp)
        jump = self.clip("jump")
        root = n.pose("root", n.layer("lb.root", n.pose("p.main", m_main), ov_use))
        self.value = A.graph_value(n, SKELETON, root, floats=(0x28BB2FF6, LEAN, AIM), bools=(0x845B986E, FEMALE, MOVING), ids=(FAMILY, SI), used=used_of(n))
        self.value["hasGenderMapping"] = True
        sync = [{"node1": {"value": legs_a}, "node2": {"value": legs_b}}]
        if sync_outside:
            sync.append({"node1": {"value": jump}, "node2": {"value": legs_a}})
        self.value["syncNodes"] = sync
        blank_unused(self.value)
        G.check_fields(TYPES, self.value)

    def clip(self, name, loop=False, dur=1.5):
        return self.n.clip(f"clip.{name}", cg(name), dur, loop=loop, root_motion=True, has_sequences=True)

    def by_family(self, name, dur=1.5, loop=False):
        a, b = self.clip(name + ".unarmed", loop=loop, dur=dur), self.clip(name + ".sword", loop=loop, dur=dur)
        self.value_of(a)["animationGenderAlternative"] = cg(name + ".female")
        self.value_of(a)["animationGenderAlternativeHash"] = {"value": A.fnv_guid(cg(name + ".female"))}
        return self.n._add("SelectPoseByParameterId", f"sel.{name}", parameterHash={"value": FAMILY}, inputPoses=[{"value": a}, {"value": b}],
                           values=[{"value": 0x72B9B21E}, {"value": 0xF60BA591}], blendTime=0.2, syncInputs=False, keepInputValueFixed=False,
                           blendCurve="Linear", blendProfile=ZERO)

    def advanced_blend(self, name, input_hash, items):
        its = [{"mode": "Advanced", "parameterValue": float(v), "applySpeedMultiplier": True, "animationDuration": 0.0,
                "animation": ZERO, "animationGenderAlternative": ZERO, "animationHash": {"value": 0},
                "animationGenderAlternativeHash": {"value": 0}, "hasSequences": False, "inputId": {"value": nid}}
               for v, nid in items]
        return self.n._add("BlendSpace_1D", name, items=its, useParameterInputPin=False, parameterHash={"value": input_hash},
                           parameterPinInputHash={"value": 0}, loopMode="Auto", additiveType="None", additiveReferenceAnimation=ZERO,
                           additiveReferenceAnimationGenderAlternative=ZERO, additiveReferenceAnimationHash={"value": 0},
                           additiveReferenceAnimationGenderAlternativeHash={"value": 0}, additiveReferenceFrame=0,
                           speedController=A._SPEED, eventBehaviour="SendHigherPriorityEvents", interpolationSpeed=-1.0,
                           keepInputValueFixed=False, circularInputValue=False, allowDirectBlending=False, directBlendingThreshold=90.0,
                           directBlendingDuration=0.3, loop=True, animationContentAdditive=False, preventFromRest=False)

    def sel_bool(self, name):
        n = self.n
        b = n._add("BoolParameter", f"b.{name}", parameterHash={"value": 0x845B986E})
        return n._add("SelectPoseByBool", f"sel.{name}", inputA={"value": self.clip(name + ".x")}, inputB={"value": self.clip(name + ".y")},
                      selectA={"value": b}, blendTimeA=0.2, blendTimeB=0.2, syncInputs=True, keepInputValueFixed=False, blendCurve="Linear", blendProfile=ZERO)

    def save(self, name, pose, debug):
        return self.n._add("SaveCachedPose", name, inputPose={"value": pose}, debugName=debug, freezePoseAfterFirstEvaluation=False,
                           silentEvaluateWhileFrozen=False, preventFromRest=False)

    def value_of(self, nid):
        return next(x["value"] for x in self.n.nodes if x["value"]["id"]["value"] == nid)

    def raw(self):
        return encode(self.value)


class Base(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.v, cls.p = Villager(), Player()
        cls.vraw, cls.praw = cls.v.raw(), cls.p.raw()
        cls.vpristine, cls.ppristine = decode(cls.vraw), decode(cls.praw)

    def merged(self, vraw=None, praw=None, types=TYPES):
        out, rep = VG.merge(self.vraw if vraw is None else vraw, self.praw if praw is None else praw, types)
        self.assertEqual(rep["graph"], "merged", rep)
        return decode(out), rep, out

    def off(self, vraw=None, praw=None, word="", types=TYPES):
        out, rep = VG.merge(self.vraw if vraw is None else vraw, self.praw if praw is None else praw, types)
        self.assertIsNone(out)
        self.assertEqual(rep["graph"], "off", rep)
        self.assertIn(word, rep["reason"])
        self.assertEqual(rep["graphHash"], "0" * 16)
        self.assertEqual(rep["nodesAdded"], 0)
        return rep

    @staticmethod
    def by_id(v):
        return {n["value"]["id"]["value"]: n["value"] for n in v["nodeDefinitions"]}

    @staticmethod
    def machine(v, name):
        return next(n["value"] for n in v["nodeDefinitions"] if n["value"]["type"] == "StateMachine" and n["value"]["debugName"] == name)


class Rules(Base):
    def test_villager_nodes_stay_but_main(self):
        m, rep, _ = self.merged()
        added = {VG.node_id(r) for r in VG.ROLES}
        theirs = self.by_id(self.ppristine)
        mine = [n for n in m["nodeDefinitions"] if n["value"]["id"]["value"] not in added and n["value"]["id"]["value"] not in theirs]
        self.assertEqual(len(mine), len(self.vpristine["nodeDefinitions"]))
        main_id = self.v.main
        walk_sel_id = self.v.n.nid("sel.Walk")
        run_sel_id = self.v.n.nid("sel.Run")
        for a, b in zip(self.vpristine["nodeDefinitions"], mine):
            nid = a["value"]["id"]["value"]
            if nid not in (main_id, walk_sel_id, run_sel_id):
                self.assertEqual(a, b)
        for sel_id, roles in ((walk_sel_id, ("walkrun.a", "walkrun.b")), (run_sel_id, ("run.a", "run.b"))):
            s_before = self.by_id(self.vpristine)[sel_id]
            s_after = self.by_id(m)[sel_id]
            self.assertEqual({k: x for k, x in s_before.items() if k not in ("inputA", "inputB")},
                             {k: x for k, x in s_after.items() if k not in ("inputA", "inputB")})
            self.assertEqual((s_after["inputA"]["value"], s_after["inputB"]["value"]), (VG.node_id(roles[0]), VG.node_id(roles[1])))
        main = self.by_id(m)[main_id]
        before = self.by_id(self.vpristine)[main_id]
        self.assertEqual(main["states"][:-1], before["states"])
        self.assertEqual(main["states"][-1], {"value": VG.node_id("wrapper")})
        self.assertEqual(main["numGlobalTransitions"], before["numGlobalTransitions"] + 1)
        n = before["numGlobalTransitions"]
        run_sid = self.v.n.nid("s.Run")
        for k in range(n):
            if before["globalTransitions"][k]["toState"]["value"] == run_sid:
                self.assertEqual({f: x for f, x in before["globalTransitions"][k].items() if f != "conditionNode"},
                                 {f: x for f, x in main["globalTransitions"][k].items() if f != "conditionNode"})
                self.assertEqual(main["globalTransitions"][k]["conditionNode"], {"value": VG.node_id("run.list")})
            else:
                self.assertEqual(main["globalTransitions"][k], before["globalTransitions"][k])
        gt = main["globalTransitions"][n]
        self.assertEqual((gt["toState"]["value"], gt["conditionNode"]["value"]), (VG.node_id("wrapper"), VG.node_id("list")))
        self.assertAlmostEqual(gt["duration"], 0.1, places=6)  # the melee entry's
        self.assertEqual(rep["machine"], "Main")
        self.assertEqual(rep["styles"], [k for k, _ in VG.STYLES])

    def test_walk_run_blend_and_sprint(self):
        m, rep, out = self.merged()
        nodes = [n["value"] for n in m["nodeDefinitions"]]
        pos = {v["id"]["value"]: i for i, v in enumerate(nodes)}
        b = self.by_id(m)
        ws_at = pos[self.v.n.nid("sel.Walk")]
        rs_at = pos[self.v.n.nid("sel.Run")]
        for role, suffix, sp_name in (("walkrun.a", ".m", "sprint.unarmed"), ("walkrun.b", ".f", "sprint.female")):
            nid = VG.node_id(role)
            self.assertLess(pos[nid], ws_at)
            bs = b[nid]
            self.assertEqual(bs["type"], "BlendSpace_1D")
            self.assertEqual(bs["parameterHash"], {"value": VG.SPEED_INPUT})
            self.assertFalse(bs["useParameterInputPin"])
            self.assertEqual((bs["loop"], bs["loopMode"], bs["additiveType"], bs["animationContentAdditive"]), (True, "Auto", "None", False))
            self.assertEqual(bs["interpolationSpeed"], VG.WALK_RUN_INTERP)
            sc = bs["speedController"]
            self.assertFalse(sc["useInputId"])
            self.assertEqual(sc["rawValueController"], {"speedMultiplier": VG.RUN_SPEED_MULTIPLIER, "exposeAsPin": False, "inputHash": {"value": 0}})
            self.assertEqual(len(bs["items"]), 3)
            self.assertEqual((bs["items"][0]["mode"], bs["items"][0]["parameterValue"], bs["items"][0]["applySpeedMultiplier"],
                              bs["items"][0]["animation"], bs["items"][0]["animationDuration"], bs["items"][0]["inputId"]),
                             ("Regular", VG.WALK_SPEED, False, cg("Walk" + suffix), 1.0, {"value": 0}))
            self.assertEqual((bs["items"][1]["mode"], bs["items"][1]["parameterValue"], bs["items"][1]["applySpeedMultiplier"],
                              bs["items"][1]["animation"], bs["items"][1]["animationDuration"], bs["items"][1]["inputId"]),
                             ("Regular", VG.RUN_SPEED, True, cg("Run" + suffix), 0.75, {"value": 0}))
            self.assertEqual((bs["items"][2]["mode"], bs["items"][2]["parameterValue"], bs["items"][2]["applySpeedMultiplier"],
                              bs["items"][2]["animation"], bs["items"][2]["animationGenderAlternative"], bs["items"][2]["animationDuration"], bs["items"][2]["inputId"]),
                             ("Regular", VG.SPRINT_SPEED, False, cg(sp_name), ZERO, 0.5, {"value": 0}))
        for role, suffix, sp_name in (("run.a", ".m", "sprint.unarmed"), ("run.b", ".f", "sprint.female")):
            nid = VG.node_id(role)
            self.assertLess(pos[nid], rs_at)
            bs = b[nid]
            self.assertEqual(bs["type"], "BlendSpace_1D")
            self.assertEqual(bs["parameterHash"], {"value": VG.SPEED_INPUT})
            self.assertFalse(bs["useParameterInputPin"])
            self.assertEqual((bs["loop"], bs["loopMode"], bs["additiveType"], bs["animationContentAdditive"]), (True, "Auto", "None", False))
            self.assertEqual(bs["interpolationSpeed"], VG.WALK_RUN_INTERP)
            sc = bs["speedController"]
            self.assertFalse(sc["useInputId"])
            self.assertEqual(sc["rawValueController"], {"speedMultiplier": VG.RUN_SPEED_MULTIPLIER, "exposeAsPin": False, "inputHash": {"value": 0}})
            self.assertEqual(len(bs["items"]), 2)
            self.assertEqual((bs["items"][0]["mode"], bs["items"][0]["parameterValue"], bs["items"][0]["applySpeedMultiplier"],
                              bs["items"][0]["animation"], bs["items"][0]["animationDuration"], bs["items"][0]["inputId"]),
                             ("Regular", VG.RUN_SPEED, True, cg("Run" + suffix), 0.75, {"value": 0}))
            self.assertEqual((bs["items"][1]["mode"], bs["items"][1]["parameterValue"], bs["items"][1]["applySpeedMultiplier"],
                              bs["items"][1]["animation"], bs["items"][1]["animationGenderAlternative"], bs["items"][1]["animationDuration"], bs["items"][1]["inputId"]),
                             ("Regular", VG.SPRINT_SPEED, False, cg(sp_name), ZERO, 0.5, {"value": 0}))
        sync_pairs = {(s["node1"]["value"], s["node2"]["value"]) for s in m["syncNodes"]}
        self.assertIn((VG.node_id("walkrun.a"), VG.node_id("run.a")), sync_pairs)
        self.assertIn((VG.node_id("walkrun.b"), VG.node_id("run.b")), sync_pairs)
        rl = b[VG.node_id("run.list")]
        self.assertLess(pos[VG.node_id("run.list")], pos[self.v.main])
        self.assertEqual((rl["parameterHash"]["value"], rl["ignoreForAnimationSequences"]), (SI, False))
        self.assertEqual([x["value"] for x in rl["values"]], [sid("Run"), VG.SPRINT_INPUT])
        eids = set(VG.entry_ids(out, TYPES))
        self.assertTrue({sid("Walk"), sid("Run"), VG.SPRINT_INPUT}.issubset(eids))
        # When the villager graph already handles Sprint natively, run.list is skipped and Main/Run's GT stays untouched.
        vs = Villager(with_sprint=True)
        ms, reps, _ = self.merged(vraw=vs.raw())
        bs = self.by_id(ms)
        self.assertNotIn(VG.node_id("run.list"), bs)
        self.assertIn(VG.node_id("walkrun.a"), bs)
        self.assertIn(VG.node_id("run.a"), bs)
        self.assertEqual(reps["nodesAdded"], reps["copies"] + len(VG.ROLES) - 2)
        run_gt = next(e for e in bs[vs.main]["globalTransitions"] if e["toState"]["value"] == vs.n.nid("s.Run"))
        self.assertEqual(run_gt["conditionNode"], {"value": vs.n.nid("c.Run")})

    def test_game_sprint_on_run_entry(self):
        # The game's own Sprint compare on Run's entry (a list, not one compare): Run's entry stays as it is, Walk still blends.
        v = Villager(run_takes_sprint=True)
        m, rep, out = self.merged(vraw=v.raw())
        b = self.by_id(m)
        self.assertNotIn(VG.node_id("run.list"), b)
        self.assertIn(VG.node_id("walkrun.a"), b)
        self.assertEqual(rep["nodesAdded"], rep["copies"] + len(VG.ROLES) - 2)
        run_gt = next(e for e in b[v.main]["globalTransitions"] if e["toState"]["value"] == v.n.nid("s.Run"))
        self.assertEqual(run_gt["conditionNode"], {"value": v.n.nid("c.Run")})
        self.assertTrue({sid("Run"), VG.SPRINT_INPUT}.issubset(set(VG.entry_ids(out, TYPES))))

    def test_sprint_gender_follows_selector_polarity(self):
        # Walk and Run select on the plain female bool: inputA is the female side, so the A blends get the female Sprint clip.
        v = Villager()
        for nm in ("Walk", "Run"):
            v.value_of(v.n.nid(f"sel.{nm}"))["selectA"] = {"value": v.female}
        m, _, _ = self.merged(vraw=v.raw())
        b = self.by_id(m)
        for a_role, b_role in (("walkrun.a", "walkrun.b"), ("run.a", "run.b")):
            self.assertEqual(b[VG.node_id(a_role)]["items"][-1]["animation"], cg("sprint.female"))
            self.assertEqual(b[VG.node_id(b_role)]["items"][-1]["animation"], cg("sprint.unarmed"))

    def test_copies_keep_ids_and_fields_and_come_before_main(self):
        m, rep, _ = self.merged()
        theirs = self.by_id(self.ppristine)
        nodes = [n["value"] for n in m["nodeDefinitions"]]
        copies = [v for v in nodes if v["id"]["value"] in theirs]
        self.assertEqual(rep["copies"], len(copies))
        self.assertEqual(rep["nodesAdded"], len(copies) + len(VG.ROLES) - 1)  # the global transition node id is no node
        pos = {v["id"]["value"]: i for i, v in enumerate(nodes)}
        main_at = pos[self.v.main]
        self.assertTrue(all(pos[v["id"]["value"]] < main_at for v in copies))
        player_order = [n["value"]["id"]["value"] for n in self.ppristine["nodeDefinitions"]]
        self.assertEqual([v["id"]["value"] for v in copies], [x for x in player_order if x in {v["id"]["value"] for v in copies}])
        transplanted = {self.p.n.nid(x) for x in ("s.idle.combat", "s.melee", "s.block", "s.hit", "s.stun", "s.die", "s.dieidle", "s.tools.mine")}
        for v in copies:
            p = theirs[v["id"]["value"]]
            if v["id"]["value"] in transplanted:
                self.assertEqual(v["parentStateMachineId"], {"value": VG.node_id("machine")})
                self.assertEqual({k: x for k, x in v.items() if k != "parentStateMachineId"}, {k: x for k, x in p.items() if k != "parentStateMachineId"})
            elif v["id"]["value"] == self.p.n.nid("sm.ov"):
                self.assertEqual(v["parentStateMachineStateId"], {"value": VG.node_id("wrapper")})
            else:
                self.assertEqual(v, p)
        names = {v.get("debugName") for v in copies}
        # what is not reached stays out: the grounded state, SM_Main, the player's idle machine, the root, the tools' machine and its
        # other states
        self.assertTrue({"GroundedLocomotion_FullBody", "SM_Main", "SM_Idle_FullBody", "Idle_Base_FullBody", "Use_Tools_Items",
                         "SM_Use_Tools_Items_FullBody", "Sleep"}.isdisjoint(names))
        self.assertTrue({"Block_Locomotion_Fullbody", "Melee_AimOffset_Additive", VG.OVERLAY, VG.MELEE_MACHINE, "SM_Mine_FullBody", "Mine_Wood_Loop",
                         "Mine_Wood_End", "MineOre", "SM_Mining", "Mining", "SM_LocomotionTools_LowerBody", "LocomotionTool_LowerBody"}.issubset(names))
        self.assertNotIn(self.p.n.nid("t.melee.out"), {v["id"]["value"] for v in copies})  # SM_Main's local transitions stay

    def test_nested_machine_wrapper_and_list(self):
        m, rep, _ = self.merged()
        b = self.by_id(m)
        inner = b[VG.node_id("machine")]
        sids = [self.p.n.nid(x) for x in ("s.idle.combat", "s.melee", "s.block", "s.hit", "s.stun", "s.die", "s.dieidle", "s.tools.mine")]
        self.assertEqual([x["value"] for x in inner["states"]], [sids[0]] + sids)
        self.assertEqual(inner["entryState"], {"value": sids[0]})
        self.assertEqual(inner["parentStateMachineStateId"], {"value": VG.node_id("wrapper")})
        self.assertEqual(inner["debugName"], VG.NAME)
        self.assertEqual(inner["numGlobalTransitions"], 8)
        self.assertEqual(inner["transitions"], [])
        self.assertEqual(inner["globalTransitionNodeId"], {"value": VG.node_id("global")})
        p_idle = self.machine(self.ppristine, "SM_Idle_FullBody")
        self.assertEqual(inner["globalTransitions"][0], p_idle["globalTransitions"][1])
        p_main = self.machine(self.ppristine, "SM_Main")
        self.assertEqual(inner["globalTransitions"][1], p_main["globalTransitions"][5])  # the melee entry, as the game's
        p_tools = self.machine(self.ppristine, "SM_Use_Tools_Items_FullBody")
        self.assertEqual(inner["globalTransitions"][7], p_tools["globalTransitions"][1])  # Mine's entry in the tools' machine, as the game's
        layer = b[VG.node_id("layer")]
        self.assertEqual((layer["base"]["value"], layer["layer"]["value"]), (VG.node_id("machine"), self.p.n.nid("sm.ov")))
        self.assertEqual(layer["blendOptions"]["blendMode"], "Additive")
        self.assertEqual(b[VG.node_id("pose")]["input"], {"value": VG.node_id("layer")})
        w = b[VG.node_id("wrapper")]
        self.assertEqual((w["debugName"], w["poseResult"]["value"], w["parentStateMachineId"]["value"], w["restartOnRetrigger"]),
                         (VG.NAME, VG.node_id("pose"), self.v.main, False))
        lst = b[VG.node_id("list")]
        want = [sid("IdleCombat")]
        for i in range(5):
            want += [sid(f"st{i}.a"), sid(f"st{i}.b")]
        want += [sid("Block"), sid("Hit"), sid("StunStart"), sid("Stun"), sid("Dead"), sid("DeathLoop")]
        want += [sid("MineOre"), sid("MineWoodLoop"), sid("MineWoodEnd")]  # the harvest swing's, in its entry's order
        self.assertEqual([x["value"] for x in lst["values"]], want)
        self.assertEqual((lst["parameterHash"]["value"], lst["ignoreForAnimationSequences"]), (SI, False))
        self.assertEqual(rep["entryIds"], len(want))

    def test_inputs_used_ids_and_sync(self):
        m, rep, _ = self.merged()
        self.assertEqual([x["value"] for x in m["floatParameters"]["parameterIds"]], [LEAN, 0x28BB2FF6, AIM, VG.SPEED_INPUT])
        self.assertEqual([x["value"] for x in m["boolParameters"]["parameterIds"]], [FEMALE, 0x845B986E, MOVING])
        self.assertEqual([x["value"] for x in m["idParameters"]["parameterIds"]], [SI, FAMILY])
        self.assertEqual(rep["inputs"], {"floatParameters": 3, "uintParameters": 0, "intParameters": 0, "boolParameters": 2, "idParameters": 1})
        used = [x["value"] for x in m["usedInputIds"]["parameterIds"]]
        self.assertEqual(used, VG.used_rule([n["value"] for n in m["nodeDefinitions"]]))
        before = [x["value"] for x in self.vpristine["usedInputIds"]["parameterIds"]]
        self.assertEqual(used[:len(before)], before)
        self.assertEqual(rep["usedInputIds"], len(used) - len(before))
        self.assertEqual(m["syncNodes"], self.ppristine["syncNodes"][:1] + [
            {"node1": {"value": VG.node_id("walkrun.a")}, "node2": {"value": VG.node_id("run.a")}},
            {"node1": {"value": VG.node_id("walkrun.b")}, "node2": {"value": VG.node_id("run.b")}},
        ])
        self.assertEqual(rep["syncNodes"], {"added": 3, "dropped": 1})
        self.assertEqual(rep["genderAlternatives"], 7)  # one per select by family: idle combat, block, stun x2, death loop, hit, die
        for f in ("hierarchy", "hasGenderMapping", "rootNode", "clothColliderReference", "slotBoneIndexMapping"):
            self.assertEqual(m[f], self.vpristine[f], f)

    def test_deterministic_and_hash(self):
        _, rep, out = self.merged()
        _, rep2, out2 = self.merged()
        self.assertEqual(out, out2)
        self.assertEqual(rep["graphHash"], PG.graph_hash(out))
        self.assertEqual(rep["bytes"], {"before": len(self.vraw), "after": len(out)})

    def test_room_left_in_main(self):
        v = Villager(fill=A.MAX_GLOBAL - 5)  # Idle, Walk, Run, fills, emotes: 33 global transitions, one left
        self.merged(vraw=v.raw())
        full = Villager(fill=A.MAX_GLOBAL - 4)
        self.off(vraw=full.raw(), word="no room for a global transition")

    def test_harvest_swing_is_only_the_mine_state(self):
        # the villager's own Sleep enters on the id the player's tools machine enters its Sleep on: only Mine goes in, so no clash
        v = Villager(extra_ids=("Sleep",))
        m, rep, out = self.merged(vraw=v.raw())
        self.assertEqual(rep["states"][-1], "SM_Use_Tools_Items_FullBody/Mine")
        ids = set(VG.entry_ids(out, TYPES))
        self.assertTrue(set(self.p.mine_ids) <= ids)
        self.assertIn(sid("Sleep"), ids)
        b = self.by_id(m)
        self.assertNotIn(self.p.n.nid("s.tools.sleep"), b)
        self.assertNotIn(self.p.n.nid("sm.tools"), b)
        self.assertEqual(b[self.p.n.nid("s.tools.mine")]["parentStateMachineId"], {"value": VG.node_id("machine")})
        self.assertEqual(b[self.p.n.nid("sm.mine")]["parentStateMachineStateId"], {"value": self.p.n.nid("s.tools.mine")})
        # the villager's Sleep still enters his own state on it
        main = b[v.main]
        sleep = next(g for g in main["globalTransitions"][:main["numGlobalTransitions"]] if g["toState"]["value"] == v.n.nid("s.Sleep"))
        self.assertEqual(b[sleep["conditionNode"]["value"]]["value"], {"value": sid("Sleep")})


class Off(Base):
    def test_missing_state(self):
        p = Player()
        p.value_of(p.n.nid("s.stun"))["debugName"] = "Stun_Gone"
        self.off(praw=p.raw(), word="SM_Main/Stun_FullBody: not found")

    def test_missing_harvest_state(self):
        p = Player()
        p.value_of(p.n.nid("s.tools.mine"))["debugName"] = "Mine_Gone"
        self.off(praw=p.raw(), word="SM_Use_Tools_Items_FullBody/Mine: not found")

    def test_villager_already_enters_on_a_harvest_id(self):
        self.off(vraw=Villager(extra_ids=("MineOre",)).raw(), word="already enters a state on")

    def test_missing_style(self):
        self.off(praw=Player(skip=("Attack_Hammer_FullBody",)).raw(), word="has no state Attack_Hammer_FullBody")

    def test_missing_overlay(self):
        p = Player()
        p.value_of(p.n.nid("sm.ov"))["debugName"] = "SM_Other"
        self.off(praw=p.raw(), word=f"{VG.OVERLAY}: not found")

    def test_skeleton(self):
        self.off(vraw=Villager(skeleton=G.derive("game", "skeleton", "other")).raw(), word="is on skeleton")

    def test_villager_already_enters_on_an_id(self):
        self.off(vraw=Villager(extra_ids=("Hit",)).raw(), word="already enters a state on")

    def test_id_taken(self):
        v = Villager()
        x = next(n for n in v.n.nodes if n["value"]["id"]["value"] == v.n.nid("lean"))
        x["value"]["id"] = {"value": Player().n.nid("clip.hit.sword")}
        self.off(vraw=v.raw(), word="has an id the villager's graph or Kiln's nodes use")

    def test_entry_not_on_the_state_input(self):
        p = Player(entry_of_hit=lambda n: n.id_equals("c.hit", FAMILY, sid("Hit")))
        self.off(praw=p.raw(), word="not the state input")

    def test_used_ids_not_the_rule(self):
        v = Villager()
        v.value["usedInputIds"]["parameterIds"].append({"value": 1})
        self.off(vraw=v.raw(), word="usedInputIds do not follow")

    def test_missing_field(self):
        t = copy.deepcopy(TYPES)
        rec = t.get(GRAPH)
        rec["fields"] = [f for f in rec["fields"] if f["name"] != "idParameters"]
        self.off(types=t, word="has no field idParameters")

    def test_dangling_reference(self):
        p = Player()
        p.value_of(p.n.nid("p.hit"))["input"] = {"value": 0x12345678}
        self.off(praw=p.raw(), word="has no node 0x12345678")

    def test_not_there(self):
        out, rep = VG.merge(None, self.praw, TYPES)
        self.assertEqual((out, rep["graph"]), (None, "off"))
        out, rep = VG.merge(self.vraw, None, TYPES)
        self.assertEqual((out, rep["graph"], rep["bytes"]["before"]), (None, "off", len(self.vraw)))

    def test_missing_run_state(self):
        v = Villager()
        v.value_of(v.n.nid("s.Run"))["debugName"] = "Run_Gone"
        self.off(vraw=v.raw(), word="Main/Run: not found")

    def test_walk_run_gender_mismatch(self):
        v = Villager()
        v.value_of(v.n.nid("sel.Run"))["selectA"] = {"value": v.female}
        self.off(vraw=v.raw(), word="select gender differently")

    def test_walk_selector_shared(self):
        v = Villager()
        v.value_of(v.n.nid("p.Idle"))["input"] = {"value": v.n.nid("sel.Walk")}
        self.off(vraw=v.raw(), word="is shared")

    def test_run_selector_shared(self):
        v = Villager()
        v.value_of(v.n.nid("p.Idle"))["input"] = {"value": v.n.nid("sel.Run")}
        self.off(vraw=v.raw(), word="Main/Run pose selector")

    def test_missing_sprint_state(self):
        p = Player()
        p.value_of(p.n.nid("s.sprint"))["debugName"] = "Sprint_Gone"
        self.off(praw=p.raw(), word=f"{VG.PLAYER_SPRINT_MACHINE}/{VG.PLAYER_SPRINT_STATE}: not found")

    def test_sprint_clip_missing_female(self):
        p = Player()
        p.value_of(p.n.nid("clip.sprint.unarmed"))["animationGenderAlternative"] = ZERO
        self.off(praw=p.raw(), word="lacks male or female animation")

    def test_run_entry_not_state_input(self):
        v = Villager()
        v.value_of(v.n.nid("c.Run"))["parameterHash"] = {"value": FAMILY}
        self.off(vraw=v.raw(), word="not a compare of the state input")

    def test_not_a_graph(self):
        self.off(vraw=b"\x01\x02", word="")


def clip_facts(_guid):
    """Every clip of the states' tests: on one skeleton, no root motion (a pose takes it)."""
    return {"hierarchyHash": 0x1122334455667788, "jointCount": 102, "fps": 30, "frameCount": 45, "loop": False, "rootMotion": False, "sequences": True}


def mod_states(states, mod="m"):
    """The text a mod's player-states.json has and its parsed states."""
    text = json.dumps({"format": 1, "states": states})
    return text, PS.parse(text, mod, "both", "mod")


def villager_state(like, **kw):
    return dict({"clip": "a", "like": like, "villagers": True}, **kw)


class States(Base):
    """Mods' states with "villagers", merged on top of the combat merge (playergraph.merge with villagers=True)."""

    @classmethod
    def setUpClass(cls):
        super().setUpClass()
        cls.combat, rep = VG.merge(cls.vraw, cls.praw, TYPES)
        assert rep["graph"] == "merged", rep

    def states(self, states):
        out, rep = PG.merge(self.combat, TYPES, [mod_states(states)[1]], clip_facts, villagers=True)
        return out, rep, {s["name"]: s for s in rep["states"]}

    def node(self, value, nid):
        return next(n["value"] for n in value["nodeDefinitions"] if n["value"]["id"]["value"] == nid)

    def machine_named(self, value, name):
        return next(n["value"] for n in value["nodeDefinitions"] if n["value"]["type"] == "StateMachine" and n["value"]["debugName"] == name)

    def names(self, value, machine):
        return [self.node(value, x["value"])["debugName"] for x in self.machine_named(value, machine)["states"]]

    def test_a_state_like_an_attack_joins_its_machine_and_the_wrappers_list(self):
        out, rep, by = self.states({"swing": villager_state("Attack_st1_01")})
        self.assertEqual((rep["graph"], by["swing"]["status"]), ("merged", "live"), rep)
        value = decode(out)
        self.assertIn("m.swing", self.names(value, "SM_Attack_Sword_Shield_FullBody"))
        entered = VG.entry_ids(out, TYPES)
        self.assertIn(int(by["swing"]["id"], 16), entered)
        self.assertTrue(set(VG.entry_ids(self.combat, TYPES)) < set(entered))
        # the list on which Main enters Combat takes the id too: without it no villager would get as far as the machine
        lists = [n["value"] for n in value["nodeDefinitions"] if n["value"]["id"]["value"] == VG.node_id("list")]
        self.assertEqual(len(lists), 1)
        self.assertIn(int(by["swing"]["id"], 16), {x["value"] for x in lists[0]["values"]})

    def test_the_block_and_sm_main_are_the_combat_machine(self):
        out, rep, by = self.states({"guard": villager_state("Block_FullBody"), "guard2": villager_state("SM_Main/Block_FullBody")})
        self.assertEqual({n: s["status"] for n, s in by.items()}, {"guard": "live", "guard2": "live"}, rep)
        self.assertEqual({s["machine"] for s in by.values()}, {VG.NAME})

    def test_a_pose_like_parry_goes_beside_the_hit(self):
        out, rep, by = self.states({"draw": villager_state("Parry_FullBody", kind="pose")})
        self.assertEqual((by["draw"]["status"], by["draw"]["machine"]), ("live", VG.NAME), rep)

    def test_neighbours_are_judged_on_the_villagers_graph(self):
        out, rep, by = self.states({"a": villager_state("Run"), "b": villager_state("Stun_Start_FullBody"), "c": villager_state("Nothing_At_All"),
                                    "d": villager_state("Hit_FullBody"), "e": villager_state("Attack_st1_01")})
        self.assertEqual({n: s["status"] for n, s in by.items()}, {"a": "refused", "b": "refused", "c": "refused", "d": "refused", "e": "live"}, rep)
        for n in ("a", "b", "d"):
            self.assertIn("cannot be a neighbour in the villagers' graph", by[n]["reason"])
        self.assertIn("no state of the villagers' graph has that name", by["c"]["reason"])

    def test_room_is_given_out_in_mod_and_name_order_and_the_rest_are_named(self):
        # room for one nested machine: 40 poses, as many as it holds are in, by name
        most = A.MAX_GLOBAL
        wrapped = PG.Graph(decode(self.combat)).wrapped
        with mock.patch.object(PG, "MAX_COUNTED", PG.counted_nodes(wrapped) + 1):
            out, rep, by = self.states({f"p{i:02d}": villager_state("Parry_FullBody", kind="pose") for i in range(40)})
        self.assertEqual(sorted(n for n, s in by.items() if s["status"] == "live"), [f"p{i:02d}" for i in range(most)])
        for i in range(most, 40):
            self.assertIn("the villagers' graph is full", by[f"p{i:02d}"]["reason"])

    def test_the_load_order_of_the_mods_changes_nothing(self):
        mods = [mod_states({"swing": villager_state("Attack_st1_01"), "draw": villager_state("Parry_FullBody", kind="pose")}, mod)[1] for mod in ("b", "a", "c")]
        merged = {PG.merge(self.combat, TYPES, order, clip_facts, villagers=True)[0] for order in (mods, mods[::-1], [mods[2], mods[0], mods[1]])}
        self.assertEqual(len(merged), 1)
        self.assertNotIn(None, merged)
        # with room for one state, the same one is left out on every side: the last by mod and name
        with mock.patch.object(PG, "MAX_COUNTED", PG.counted_nodes(PG.Graph(decode(self.combat)).wrapped) + 1):
            left = [[(s["mod"], s["name"]) for s in PG.merge(self.combat, TYPES, order, clip_facts, villagers=True)[1]["states"] if s["status"] != "live"]
                    for order in (mods, mods[::-1])]
        self.assertEqual(left[0], left[1])

    def test_refused_states_leave_the_combat_graph(self):
        out, rep, by = self.states({"c": villager_state("Nothing_At_All")})
        self.assertIsNone(out)
        self.assertEqual(rep["graph"], "untouched", rep)


class Already(Base):
    """A copy of the villagers' graph that has Kiln's moves in it (rule 8): made by a cook from the game's graph, or dumped from a running game."""

    def merged_with(self, graph, states, mod="m"):
        out, rep = PG.merge(graph, TYPES, [mod_states(states, mod)[1]], clip_facts, villagers=True)
        self.assertEqual((rep["graph"], [s["status"] for s in rep["states"]]), ("merged", ["live"] * len(states)), rep)
        return out, [int(s["id"], 16) for s in rep["states"]]

    def test_the_copy_is_the_merge(self):
        for vraw in (self.vraw, Villager(with_sprint=True).raw(), Villager(run_takes_sprint=True).raw()):
            _, first, combat = self.merged(vraw=vraw)
            _, rep, out = self.merged(vraw=combat)
            self.assertEqual(out, combat)
            self.assertTrue(rep["already"])
            self.assertNotIn("already", first)
            self.assertEqual({k: rep[k] for k in ("graphHash", "machine", "states", "styles", "entryIds", "copies")},
                             {k: first[k] for k in ("graphHash", "machine", "states", "styles", "entryIds", "copies")})
            self.assertEqual((rep["nodesAdded"], rep["bytes"]), (0, {"before": len(combat), "after": len(combat)}))

    def test_states_of_the_copy_stay_and_more_go_in(self):
        combat = self.merged()[2]
        for theirs in ({"swing": villager_state("Attack_st1_01"), "draw": villager_state("Parry_FullBody", kind="pose")},
                       {f"p{i:02d}": villager_state("Parry_FullBody", kind="pose") for i in range(40)}):  # the last ones in machines of their own
            copy_, ids = self.merged_with(combat, theirs, "a")
            _, rep, out = self.merged(vraw=copy_)
            self.assertEqual(out, copy_)
            more, new = self.merged_with(out, {"swing": villager_state("Attack_st1_01"), "guard": villager_state("Block_FullBody")}, "b")
            self.assertEqual(set(VG.entry_ids(more, TYPES)), set(VG.entry_ids(combat, TYPES)) | set(ids) | set(new))

    def test_a_copy_with_other_blends_is_taken(self):
        value = decode(self.merged()[2])
        for m in (self.machine(value, VG.NAME), self.machine(value, "SM_Melee_Attack_FullBody")):
            for e in m["globalTransitions"][:m["numGlobalTransitions"]]:
                e["duration"] = 0.75
        self.assertTrue(self.merged(vraw=encode(value))[1]["already"])

    def test_moves_that_are_not_whole(self):
        def broken(change, word):
            value = decode(self.merged()[2])
            change(value, self.by_id(value))
            self.assertIn("holds Kiln's moves already, but not whole", self.off(vraw=encode(value), word=word)["reason"])

        def used(value):
            value["usedInputIds"]["parameterIds"] = [{"value": x} for x in VG.used_rule([n["value"] for n in value["nodeDefinitions"]])]

        def main_drops_combat(value, by):
            m = self.machine(value, "Main")
            n = m["numGlobalTransitions"]
            blank = Decoder(TYPES).decode(TYPES.get(PG.GT_TYPE), b"\0" * TYPES.get(PG.GT_TYPE)["size"])
            m["globalTransitions"][n - 1], m["numGlobalTransitions"] = blank, n - 1

        def list_forgets_an_id(value, by):
            by[VG.node_id("list")]["values"].pop()
            used(value)

        def combat_drops_the_stun(value, by):
            m = self.machine(value, VG.NAME)
            stun = next(k for k, v in by.items() if v.get("debugName") == "Stun_FullBody")
            m["states"] = [x for x in m["states"] if x["value"] != stun]

        def the_layer_is_gone(value, by):
            value["nodeDefinitions"].remove(next(n for n in value["nodeDefinitions"] if n["value"]["id"]["value"] == VG.node_id("layer")))

        broken(main_drops_combat, "Main does not enter kiln.villager.Combat")
        broken(list_forgets_an_id, "is not entered on")
        broken(combat_drops_the_stun, "SM_Main/Stun_FullBody")
        broken(the_layer_is_gone, "no LayerBlend kiln.villager.layer")

    def test_a_copy_of_another_players_graph(self):
        combat = self.merged()[2]
        p = Player()
        clip = p.value_of(p.n.nid("clip.hit.sword"))
        clip["id"] = {"value": 0x1234567}
        for n in p.n.nodes:  # who plays it
            for x in n["value"].get("inputPoses", ()):
                if x["value"] == p.n.nid("clip.hit.sword"):
                    x["value"] = 0x1234567
        self.off(vraw=combat, praw=p.raw(), word="of the player's graph is not in it")


@unittest.skipUnless(os.environ.get("KILN_VILLAGER_GRAPH") and os.environ.get("KILN_PLAYER_GRAPH"),
                     "KILN_VILLAGER_GRAPH and KILN_PLAYER_GRAPH (the game's two graphs) are unset")
class Game(unittest.TestCase):
    def test_real_graphs(self):
        import json
        types = TypeDb(json.loads(Path(os.environ["KILN_TYPES"]).read_text())) if os.environ.get("KILN_TYPES") else TYPES  # the exe's dump, else the bundled layouts
        out, rep = VG.merge(Path(os.environ["KILN_VILLAGER_GRAPH"]).read_bytes(), Path(os.environ["KILN_PLAYER_GRAPH"]).read_bytes(), types)
        self.assertEqual(rep["graph"], "merged", rep)
        ids = set(VG.entry_ids(out, types))
        for x in (0x4FC657A1, 0xBBE845A5, 0x97792874, 0x9F7A0B07, 0xCA3C2E97, 0x42756D9D, 0x5D8FED2B, 0x5E840C07, 0x1490BED7, 0x1A8DBBBB, 0x28689701, VG.SPRINT_INPUT,
                  0xE62F5023, 0x2003695A, 0x6390DE69):  # the harvest swing: Mine_Wood_Loop, Mine_Wood_End (the axe's chop), MineOre (the pickaxe)
            self.assertIn(x, ids, hex(x))
        self.assertEqual(rep["states"][-1], "SM_GroundedLocomotion/Ranged_FullBody")
        val = Decoder(types, max_array=1 << 26).decode(types.get(GRAPH), out)
        by = {n["value"]["id"]["value"]: n["value"] for n in val["nodeDefinitions"]}
        from anicook import posestack
        self.assertLessEqual(posestack.most(val), posestack.room(102))
        self.assertIn("SM_GroundedLocomotion/Ranged_FullBody", rep["states"])
        upper = by[by[val["rootNode"]["value"]]["input"]["value"]]
        ranged = by[upper["base"]["value"]]
        self.assertEqual((upper["blendOptions"]["blendMode"], upper["blendOptions"]["boneMask"]),
                         ("Override", "7e153eab-d5b4-4246-a7f4-810e8205b5ca"))
        self.assertEqual(ranged["blendOptions"]["blendMode"], "Additive")
        for layer, name in [(ranged, "SM_Ranged_Attack_Additive"), (upper, "SM_UpperBodyOverride")]:
            self.assertEqual(by[layer["layer"]["value"]]["debugName"], name)
        player = PG.Graph(Decoder(types, max_array=1 << 26).decode(types.get(GRAPH), Path(os.environ["KILN_PLAYER_GRAPH"]).read_bytes()))
        for name in ("SM_Ground_Bow_Overlay", "SM_Staff_Overlay", "SM_Wand_Overlay"):
            machine = next(m for m in player.machines if m["debugName"] == name)
            checks = [player.by_id[x] for x in VG._closure(player, [machine["id"]["value"]])
                      if player.by_id[x]["type"] in ("IsOverlayActive", "IsOverlayActiveList")]
            self.assertTrue(checks, name)
            for condition in checks:
                self.assertEqual(condition, by[condition["id"]["value"]])
        again, second = VG.merge(out, Path(os.environ["KILN_PLAYER_GRAPH"]).read_bytes(), types)
        self.assertEqual(again, out, second)
        # The 33.x graph, including a pose supplied by a mod, keeps every state at its old index.
        with mock.patch.object(VG, "_ranged"):
            legacy, _ = VG.merge(Path(os.environ["KILN_VILLAGER_GRAPH"]).read_bytes(), Path(os.environ["KILN_PLAYER_GRAPH"]).read_bytes(), types)
        pose = mod_states({"salute": villager_state("Parry_FullBody", kind="pose")})[1]
        def with_pose(graph):
            raw, status = PG.merge(graph, types, [pose], clip_facts, villagers=True)
            self.assertEqual(status["states"][0]["status"], "live", status)
            return PG.Graph(Decoder(types, max_array=1 << 26).decode(types.get(GRAPH), raw))
        old, new = with_pose(legacy), with_pose(out)
        for m in old.machines:
            nxt = new.by_id[m["id"]["value"]]
            self.assertEqual(nxt["states"][:len(m["states"])], m["states"], m["debugName"])
            for s in m["states"]:
                self.assertEqual(old.by_id[s["value"]]["debugName"], new.by_id[s["value"]]["debugName"])
        self.assertIn(VG.SPEED_INPUT, [x["value"] for x in val["floatParameters"]["parameterIds"]])
        wa, wb = by[VG.node_id("walkrun.a")], by[VG.node_id("walkrun.b")]
        ra, rb = by[VG.node_id("run.a")], by[VG.node_id("run.b")]
        for bs in (wa, wb, ra, rb):
            self.assertEqual(bs["parameterHash"]["value"], VG.SPEED_INPUT)
            self.assertFalse(bs["speedController"]["useInputId"])
            self.assertEqual(bs["speedController"]["rawValueController"]["speedMultiplier"], VG.RUN_SPEED_MULTIPLIER)
        for bs in (wa, wb):
            self.assertEqual([it["parameterValue"] for it in bs["items"]], [VG.WALK_SPEED, VG.RUN_SPEED, VG.SPRINT_SPEED])
            self.assertEqual([it["applySpeedMultiplier"] for it in bs["items"]], [False, True, False])
        for bs in (ra, rb):
            self.assertEqual([it["parameterValue"] for it in bs["items"]], [VG.RUN_SPEED, VG.SPRINT_SPEED])
            self.assertEqual([it["applySpeedMultiplier"] for it in bs["items"]], [True, False])
        sync_pairs = {(s["node1"]["value"], s["node2"]["value"]) for s in val["syncNodes"]}
        self.assertIn((VG.node_id("walkrun.a"), VG.node_id("run.a")), sync_pairs)
        self.assertIn((VG.node_id("walkrun.b"), VG.node_id("run.b")), sync_pairs)
        self.assertEqual([x["value"] for x in by[VG.node_id("run.list")]["values"]], [0x28689701, VG.SPRINT_INPUT])


if __name__ == "__main__":
    unittest.main()
