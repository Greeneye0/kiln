# SPDX-License-Identifier: MIT
"""Kiln's exact-radius explosion program (managed/services/Kiln.Abilities/Explosions/programs, Explosions.Explode with
ExactRadius, since 0.2.0-dev.32.37): the .kimp assembles to the committed .bin that Kiln.Abilities embeds, passes the
linter kiln.abilities' verifier follows, has the GUID ExplosionCore.Program names, and, run on a small model of the VM
with the natives it calls, hits whom it should: a creature, a player, a prop, a part with health of its own, and never a
creature's part without health (a weak spot, a VFX link, the hookshot anchor). Those parts are child entities the range
query finds too, and the game keeps one hit per root target and impact (the first at a tie), so hitting a part first
lost the creature's hit: a fresh Vukah took 0 from a 20 fire blast (explosion-fresh, 12-11). No game files.

Guarding (ExplosionSpec.Blockable, 33.x): the default program leaves applyDamage args[19] unconnected.
An explicit choice uses explosion_guard, which connects args[19] to $CanBeBlocked::value. The model's
applyDamage follows the game's rule for args[19] (both pinned exes, server 0x180c08 / client 0x3e1c48: a guarding target
may block when args[19] is unconnected or its value is not 0; docs/kiln/services/blast-and-grapple.md "Guard input evidence").

    python3 -m unittest discover -s tools/impact/tests -p 'test_explosion_program.py' -v
"""
import hashlib
import struct
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
sys.path.insert(0, str(HERE.parent.parent / "kfc"))

from impact import asm, catalog, lint, ops, program as P  # noqa: E402

PROGRAMS = HERE.parents[2] / "managed" / "services" / "Kiln.Abilities" / "Explosions" / "programs"
CORE_CS = PROGRAMS.parent / "ExplosionCore.cs"
CAT = catalog.Catalog.default()
GUID = "6b696c6e-6578-706c-8000-000000000001"  # ExplosionCore.Program
HEALTH = "61f22138-a061-4b3f-a15e-35953e731112"
BOOL, TIME = 0xC894953D, 0xDFE4E404

# the world of the model: entity ids
PLAYER, VUKAH, HEAD, VFX, HOOK, PROP, BOSS, PLATE, FRIEND = 16, 100, 101, 102, 103, 200, 300, 301, 400


def build(guard=False):
    src = PROGRAMS / ("explosion_guard.kimp" if guard else "explosion_area.kimp")
    return asm.assemble(src.read_text(), CAT, src=src.name)


class Vm:
    """The Impact VM (docs/re/impact.md section 3) for what explosion_area uses, up to its first yield (the hits are all in
    its first step), with the natives it calls answered from a small world: who the range query finds, in that order,
    each one's hierarchy parent and Health, and who the owner's enemies are."""

    def __init__(self, p, found, parents=None, health=None, enemies=(), root=0, guarding=(), **values):
        self.p, self.found, self.parents, self.health, self.enemies = p, list(found), parents or {}, health or {}, set(enemies)
        self.root = root
        self.guarding = set(guarding)
        self.vals = {}
        self.hits, self.buffs = [], []
        self.calls, self.blocked = [], []  # each applyDamage call's 25 argument handles; the targets that blocked
        for name, v in values.items():
            self.vals[self.index(name + "::value")] = int(v)

    def index(self, name):
        i = self.p.var_index(name)
        assert i is not None, f"explosion_area has no variable {name}"
        return i

    def raw(self, i):
        v = self.p.variables[i]
        return self.p.data[v.offset:v.offset + v.size]

    def read(self, i):
        if i in self.vals:
            return self.vals[i]
        v, raw = self.p.variables[i], self.raw(i)
        if v.type == BOOL:
            return int(raw[0] != 0)
        if v.type == TIME:
            return struct.unpack_from("<q", raw)[0] // 1_000_000
        return struct.unpack_from("<I", raw.ljust(4, b"\0"))[0]

    def native(self, name, a):
        def arg(k):
            assert ops.is_handle(a[k]), f"{name}: argument {k} is not connected"
            return a[k] & 0xFFFF

        def get(k):
            return self.read(arg(k))

        def put(k, value):
            if a[k]:
                self.vals[arg(k)] = value

        if name == "getRoot":
            put(0, self.root)
        elif name == "getSelf":
            put(0, 9999)
        elif name == "getTransform":
            pass
        elif name == "forEachEntityWithFactionInRange":
            i = get(2)
            if i >= len(self.found):
                return 0
            put(0, self.found[i])
            put(2, i + 1)
        elif name == "isSameEntity":
            return int(get(0) == get(1))
        elif name == "isEnemy":
            # a creature's parts copy its faction (SubEntities copyFaction)
            t = get(1)
            return int(get(0) == self.root and (t in self.enemies or self.parents.get(t) in self.enemies))
        elif name == "getEntityParent":
            put(0, self.parents.get(get(1), 0))
        elif name == "fetchOptionalAttribute":
            assert self.raw(arg(1)) == P.guid_bytes(HEALTH), "fetchOptionalAttribute asks for Health"
            e = get(2)
            if e not in self.health:
                return 0
            put(0, self.health[e])
        elif name == "applyDamage":
            self.calls.append(list(a))
            self.hits.append(get(2))
            # the game's block eligibility: a guarding target, and args[19] unconnected or not false
            can_block = a[19] == 0 or get(19) != 0
            blocked = get(2) in self.guarding and can_block
            if blocked:
                self.blocked.append(get(2))
            put(0, int(blocked))  # wasBlocked; the result (landed) stays 1 in the model
        elif name == "applyBuff":
            self.buffs.append(get(1))
        else:
            raise AssertionError(f"the model has no native {name}")
        return 1

    def run(self, limit=10_000):
        insns = {i.pc: i for i in ops.decode(self.p.code)}
        pc, stack = 0, []
        for _ in range(limit):
            i = insns[pc]
            name, nxt = i.op.name, pc + i.size
            if name in ("RVM", "HALT"):
                return self.hits
            if name == "ECALL":
                n = CAT.native(i.args[1])
                args = [stack.pop() for _ in range(n.argc)]
                stack.append(self.native(n.name, args))
            elif name == "ICONST0":
                stack.append(0)
            elif name == "ICONST1":
                stack.append(1)
            elif name == "ICONST":
                stack.append(i.args[0])
            elif name == "GLOAD":
                stack.append(self.read(i.args[0] & 0xFFFF))
            elif name == "GSTORE":
                self.vals[i.args[0] & 0xFFFF] = stack.pop()
            elif name == "POP":
                stack.pop()
            elif name == "DUP":
                stack.append(stack[-1])
            elif name == "LTIME":
                stack.append(0)
            elif name == "IADD":
                b, a = stack.pop(), stack.pop()
                stack.append((a + b) & 0xFFFFFFFF)
            elif name == "ILEQ":
                b, a = stack.pop(), stack.pop()
                stack.append(int(a <= b))
            elif name == "BR":
                nxt = i.args[0]
            elif name in ("BRT", "BRF"):
                c = stack.pop()
                if (c != 0) == (name == "BRT"):
                    nxt = i.args[0]
            elif name == "DSELF":
                pass
            else:
                raise AssertionError(f"the model has no opcode {name}")
            pc = nxt
        raise AssertionError("no yield")


# a Kiln-spawned Vukah and its three children (docs/re/spawn.md), the query's order putting them first
VUKAH_PARTS = {HEAD: VUKAH, VFX: VUKAH, HOOK: VUKAH}


class ExplosionProgram(unittest.TestCase):
    def test_default_keeps_the_entire_base_blob(self):
        blob = (PROGRAMS / "explosion_area.bin").read_bytes()
        # Git blob id at 022447dd4. Cover header, tables, offsets and branches as well as the call.
        self.assertEqual("87eecb3c6f2c28efb8e8e8e364a7d494bfdd5606",
                         hashlib.sha1(b"blob %d\0" % len(blob) + blob).hexdigest())

    def test_the_committed_blob_is_the_assembled_source(self):
        self.assertEqual(["explosion_area", "explosion_guard"], sorted(p.stem for p in PROGRAMS.glob("*.kimp")))
        self.assertEqual(P.encode(build()), (PROGRAMS / "explosion_area.bin").read_bytes(),
                         "explosion_area.bin is stale: python3 tools/impact/impact.py asm explosion_area.kimp -o explosion_area.bin")

    def test_guarded_program_is_assembled_and_differs_only_at_the_guard_input(self):
        p = build(guard=True)
        self.assertEqual(P.encode(p), (PROGRAMS / "explosion_guard.bin").read_bytes())
        self.assertEqual("6b696c6e-6578-706c-8000-000000000002", str(p.guid).lower())
        self.assertEqual(P.program_id(p.guid), p.id)
        self.assertIn(f'GuardProgram = new("{p.guid}")', CORE_CS.read_text())
        self.assertNotEqual(build().id, p.id)
        rep = lint.lint(p, CAT)
        self.assertTrue(rep.ok, [f"{f.code} {f.msg}" for f in rep.errors])
        self.assertEqual(1, len(p.query_ids))
        # Pin the entire instruction source, including child, owner and post-hit branches.
        def code(name):
            return (PROGRAMS / name).read_text().split("\ncode:\n")[1]
        self.assertEqual(code("explosion_area.kimp"), code("explosion_guard.kimp").replace("$CanBeBlocked::value", "_"))

    def test_lint_passes_with_the_guid_and_id_kiln_expects(self):
        p = build()
        self.assertEqual(GUID, str(p.guid).lower())
        self.assertEqual(P.program_id(p.guid), p.id)
        self.assertIn(f'Program = new("{GUID}")', CORE_CS.read_text())
        rep = lint.lint(p, CAT)
        self.assertTrue(rep.ok, [f"{f.code} {f.msg}" for f in rep.errors])
        self.assertLessEqual(max(rep.max_depth.values()), 31)
        self.assertEqual(1, len(p.query_ids), "the range query's site is the one queryCallIds entry")

    def test_a_fresh_creature_takes_the_hit_and_its_parts_none(self):
        # the lab's fresh Vukah (rel3237): its parts came first in the query, one of them kept the hit, the Vukah took 0
        hits = Vm(build(), [HEAD, VFX, HOOK, VUKAH], VUKAH_PARTS, {VUKAH: 119}, {VUKAH}, PLAYER, HasOwner=1).run()
        self.assertEqual([VUKAH], hits)
        hits = Vm(build(), [VFX, VUKAH, HOOK, HEAD], VUKAH_PARTS, {VUKAH: 119}, root=0, HasOwner=0).run()
        self.assertEqual([VUKAH], hits)

    def test_a_part_with_health_of_its_own_is_hit_as_the_game_does(self):
        hits = Vm(build(), [PLATE, BOSS], {PLATE: BOSS}, {BOSS: 5000, PLATE: 300}, {BOSS, PLATE}, PLAYER, HasOwner=1).run()
        self.assertEqual([PLATE, BOSS], hits)
        # a broken part (no health left) is not
        hits = Vm(build(), [PLATE, BOSS], {PLATE: BOSS}, {BOSS: 5000, PLATE: 0}, {BOSS, PLATE}, PLAYER, HasOwner=1).run()
        self.assertEqual([BOSS], hits)

    def test_a_whole_entity_is_hit_with_or_without_health(self):
        # what has no parent is hit as before: a prop without a Health attribute too (the game gives a destructible one)
        hits = Vm(build(), [PROP, VUKAH], {}, {VUKAH: 119}, root=0, HasOwner=0).run()
        self.assertEqual([PROP, VUKAH], hits)

    def test_the_owner_and_friends(self):
        world = [PLAYER, FRIEND, VUKAH, VFX]
        parents, health = {VFX: VUKAH}, {PLAYER: 200, FRIEND: 300, VUKAH: 119}
        # NotFriends: only the owner's enemies; the owner never unless HitsOwner
        self.assertEqual([VUKAH], Vm(build(), world, parents, health, {VUKAH}, PLAYER, HasOwner=1, SkipFriends=1).run())
        self.assertEqual([FRIEND, VUKAH], Vm(build(), world, parents, health, {VUKAH}, PLAYER, HasOwner=1, SkipFriends=0).run())
        self.assertEqual([PLAYER, FRIEND, VUKAH],
                         Vm(build(), world, parents, health, {VUKAH}, PLAYER, HasOwner=1, SkipFriends=0, HitsOwner=1).run())

    def test_the_debuff_follows_a_landed_hit(self):
        vm = Vm(build(), [HEAD, VUKAH], VUKAH_PARTS, {VUKAH: 119}, {VUKAH}, PLAYER, HasOwner=1, HasDebuff=1)
        vm.run()
        self.assertEqual([VUKAH], vm.buffs)


# the original call's arguments (0.2.0-dev.32.37), args[] order; "_" unconnected
ORIGINAL_CALL = ["$blocked", "$root", "$target", "$targetPos", "$HitNormal::value", "$HitDirection::value",
                 "$AttackMod::value", "_", "$NoiseRange::value", "_", "_", "_", "$PushBackStrength::value",
                 "$hitReactionType::value", "$Damage1::value", "$AttackCategory::value"] + ["_"] * 9
CAN_BE_BLOCKED = 19  # applyDamage args[19] (natives.json canBeBlocked)


class ExplosionGuard(unittest.TestCase):
    """ExplosionSpec.Blockable on the exact path: unset leaves the original call as it was; a value is passed in
    args[19] of that call and nothing else changes."""

    def handles(self, p, names):
        return [0 if n == "_" else p.var_index(n[1:]) for n in names]

    def calls(self, guarding=(), **values):
        vm = Vm(build(guard="CanBeBlocked" in values), [VUKAH, PLAYER], {}, {VUKAH: 119, PLAYER: 200}, {VUKAH, PLAYER}, root=0, HasOwner=0,
                guarding=guarding, **values)
        vm.run()
        return vm

    def test_existing_native_sites_keep_their_identity(self):
        # Native attachments use the ECALL site as well as the program. These are the original
        # explosion_area.bin sites before Blockable, including the debuff.
        calls = [(i.args[0], i.args[1]) for i in ops.decode(build().code) if i.op.name == "ECALL"]
        self.assertEqual(len(calls), len(set(site for site, _ in calls)))
        self.assertIn((0xc2aac3ba, 0xb04d0e7a), calls)
        self.assertIn((0xc3aac54d, 0x91f30b26), calls)

    def test_unset_keeps_the_complete_base_call_encoding(self):
        # 022447dd4 explosion_area.bin, from the first argument push through the native hash.
        # Looking up variable names in the new program alone would miss renumbered slots.
        expected = [12] * 9 + [
            11, 0xffff000e, 11, 0xffff0001, 11, 0xffff000b, 11, 0xffff000a, 12, 12, 12,
            11, 0xffff000c, 12, 11, 0xffff000d, 11, 0xffff000f, 11, 0xffff0010, 11, 0xffff0017,
            11, 0xffff0016, 11, 0xffff0012, 11, 0xffff0018, 19, 0xc2aac3ba, 0xb04d0e7a,
        ]
        code = build().code
        end = code.index(0xc2aac3ba) + 2
        self.assertEqual(expected, code[end - len(expected):end])

    def test_the_defaults_leave_the_choice_unset(self):
        p = build()
        self.assertIsNone(p.var_index("CanBeBlocked::value"))
        guarded = build(guard=True)
        self.assertEqual(1, Vm(guarded, []).read(guarded.var_index("CanBeBlocked::value")))

    def test_unset_makes_the_original_call(self):
        p = build()
        vm = self.calls()
        self.assertEqual(2, len(vm.calls), "one applyDamage per target")
        original = self.handles(p, ORIGINAL_CALL)
        for call in vm.calls:
            self.assertEqual(original, [x & 0xFFFF if x else 0 for x in call])
            self.assertEqual(0, call[CAN_BE_BLOCKED], "args[19] stays unconnected")

    def test_a_value_changes_args19_only(self):
        p = build(guard=True)
        original = self.handles(p, ORIGINAL_CALL)
        for value in (0, 1):
            vm = self.calls(CanBeBlocked=value)
            self.assertEqual(2, len(vm.calls), "one applyDamage per target, never both calls")
            for call in vm.calls:
                got = [x & 0xFFFF if x else 0 for x in call]
                self.assertEqual(p.var_index("CanBeBlocked::value"), got[CAN_BE_BLOCKED])
                self.assertEqual(original[:CAN_BE_BLOCKED] + original[CAN_BE_BLOCKED + 1:],
                                 got[:CAN_BE_BLOCKED] + got[CAN_BE_BLOCKED + 1:])

    def test_guarded_and_unguarded_against_unset_true_and_false(self):
        cases = [  # CanBeBlocked -> a guarding target blocks
            ({}, True),                                   # unset: as before (lab run2: stamina lost, no health)
            ({"CanBeBlocked": 1}, True),
            ({"CanBeBlocked": 0}, False),
        ]
        for values, blocks in cases:
            with self.subTest(values=values):
                self.assertEqual([VUKAH] if blocks else [], self.calls(guarding={VUKAH}, **values).blocked)
                self.assertEqual([], self.calls(guarding=(), **values).blocked, "an unguarded target never blocks")
                self.assertEqual([VUKAH, PLAYER], self.calls(guarding={VUKAH}, **values).hits)

    def test_the_debuff_follows_a_landed_hit_on_both_calls(self):
        # what a blocked hit answers is the game's (not modelled): both programs branch identically after the call
        for values in ({}, {"CanBeBlocked": 0}):
            self.assertEqual([VUKAH, PLAYER], self.calls(HasDebuff=1, **values).buffs)


if __name__ == "__main__":
    unittest.main()
