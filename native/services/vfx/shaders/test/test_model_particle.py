# SPDX-License-Identifier: MIT
"""Kiln's model particle module (kiln_model.spv, api-appearance D), run on the CPU through spvsim: no GPU, no game.

    python3 native/services/vfx/shaders/test/test_model_particle.py -v

The model-instance protocol here is the one the vanilla model modules follow (docs/re/vfx.md 3.3.1; the disassembly is
in the lane's evidence): a slot from g_modelInstanceCounter refused past VfxUpdateBuffer.maxModelInstanceCount, one
keen::RenderInstanceData of 128 B, the previous transform through the GPU hash map. What this cannot show: whether the game
draws the record (a real client shows that), or how a model looks.
"""
import math
import struct
import sys
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[4]
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(ROOT / "tools/kfc"))

from harness import P, STATE, UPDATE, Entry, World, emitter_block, sprite_block  # noqa: E402
from spvsim import Buffer, Sim  # noqa: E402
from kfc.spirv import Module  # noqa: E402
from kfc.vfx import check_module  # noqa: E402

BUILD = HERE.parent / "build"
EMITTER = (BUILD / "kiln_emitter.spv").read_bytes()
SPRITE = (BUILD / "kiln_sprite.spv").read_bytes()
MODEL = (BUILD / "kiln_model.spv").read_bytes()

INSTANCES, PREV, COUNTER, PREV_SRC, HASH_SRC, HASH_DST, PREV_DST = (1, 24), (1, 25), (1, 26), (1, 37), (1, 43), (1, 44), (1, 45)
MAX_MODEL_INSTANCES = 0x4B4   # VfxUpdateBuffer.maxModelInstanceCount
NO_MODEL = 0xFFFFFFFF          # KMP_NO_MODEL (the harness reads decimal #defines only)
HASH_SLOTS = P["KR_HASH_MASK"] + 1
FIX = 131072.0                 # RenderInstanceData.position: world metres in 1/131072 steps (int3)

SHARED = {}


def sim(code):
    return SHARED.setdefault(code, Sim(code))


def model_block(handle=42, spin=(0.0, 0.0), roll=(0.0, 0.0), spin_axis=(0.0, 1.0, 0.0), orbit=None, life=(10.0, 10.0),
                speed=(0.0, 0.0), size=None, alpha=None, color=None):
    """The block cook/build.cpp model_block writes: the sprite's simulation fields, then KMP_*."""
    b = bytearray(sprite_block(life=life, speed=speed, flags=0, image=0, sampler=0, mesh=0, spin=spin, roll=roll, size=size,
                               alpha=alpha, color=color))
    b.extend(bytes(P["KMP_BLOCK_SIZE"] - len(b)))
    pu = lambda k, v: struct.pack_into("<I", b, P[k], v)
    pf3 = lambda k, v: struct.pack_into("<3f", b, P[k], *v)
    pf = lambda k, v: struct.pack_into("<f", b, P[k], v)
    pu("KMP_MODEL", handle)
    pf3("KMP_SPIN_AXIS", spin_axis)
    if orbit:
        axis, radius, rate, phase = orbit
        pu("KMP_FLAGS", P["KMP_FLAG_ORBIT"])
        pf3("KMP_ORBIT_AXIS", axis)
        pf("KMP_ORBIT_RADIUS", radius)
        pf("KMP_ORBIT_RATE_MIN", rate)
        pf("KMP_ORBIT_RATE_MAX", rate)
        pf("KMP_ORBIT_PHASE", phase)
    struct.pack_into("<4f", b, P["KMP_DISSOLVE"], -0.3, 0.7, 0.0, 1.0)
    pf("KMP_EDGE", 1.0)
    return bytes(b)


class Models:
    """One VFX instance with one model ParticleBlock, and the game's model buffers around it."""

    def __init__(self, block, burst=1, max_count=8, cap=64, position=(10.0, 20.0, 30.0), orientation=(0.0, 0.0, 0.0, 1.0), seed=3, module=MODEL):
        entries = [Entry(sim(EMITTER), depth=0, child=1, state_size=P["KE_STATE_SIZE"],
                         params=emitter_block(burst=burst, child_state=P["KMP_STATE_SIZE"])),
                   Entry(sim(module), depth=1, parent=0, max_count=max_count, state_size=P["KMP_STATE_SIZE"], params=block)]
        self.w = World(entries, seed=seed, position=position)
        self.w.set_instance(orientation=orientation)
        b = self.w.buf
        b[INSTANCES] = Buffer("modelInstances", 128 * cap)
        b[PREV] = Buffer("prevModelInstances", 128 * cap)
        b[COUNTER] = Buffer("modelInstanceCounter", 4)
        b[PREV_SRC] = Buffer("previousModelTransformSource", 32 * cap)
        b[PREV_DST] = Buffer("previousModelTransformTarget", 32 * cap)
        b[HASH_SRC] = Buffer("gpuHashMapSource", 8 * HASH_SLOTS)
        b[HASH_DST] = Buffer("gpuHashMapTarget", 8 * HASH_SLOTS)
        b[HASH_SRC].data[:] = b"\xff" * (8 * HASH_SLOTS)
        b[HASH_DST].data[:] = b"\xff" * (8 * HASH_SLOTS)
        b[UPDATE].put_u32(MAX_MODEL_INSTANCES, cap)

    def frame(self, phase=0):
        """One game frame: the model list starts empty, the modules run, and the hash map and transforms flip for the next."""
        b = self.w.buf
        b[COUNTER].put_u32(0, 0)
        self.w.tick(phase=phase)
        self.w.check()
        out = [self.record(i) for i in range(b[COUNTER].u32(0))]
        b[HASH_SRC].data[:] = b[HASH_DST].data
        b[HASH_DST].data[:] = b"\xff" * (8 * HASH_SLOTS)
        b[PREV_SRC].data[:] = b[PREV_DST].data
        return out

    def record(self, i):
        m, p = self.w.buf[INSTANCES], self.w.buf[PREV]
        o = 128 * i

        def transform(buf):
            pos = struct.unpack_from("<3i", buf.data, o)
            return tuple(c / FIX for c in pos), buf.f32(o + 12), struct.unpack_from("<4f", buf.data, o + 16)

        pos, scale, q = transform(m)
        prev = transform(p)
        return dict(position=pos, scale=scale, orientation=q, tint=m.u32(o + 32), gradient=m.u32(o + 36), highlight=m.u32(o + 40),
                    flags=m.u32(o + 44), dissolve=struct.unpack_from("<4f", m.data, o + 48), edge=m.f32(o + 64),
                    alpha=m.u32(o + 68), middle=bytes(m.data[o + 72:o + 120]), model=m.u32(o + 120), group=m.u32(o + 124), prev=prev)


def rotate(q, v):
    x, y, z, w = q
    u = (x, y, z)
    cross = lambda a, b: (a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0])
    t = tuple(2 * c for c in cross(u, v))
    c2 = cross(u, t)
    return tuple(v[i] + w * t[i] + c2[i] for i in range(3))


def srgb8(c):
    s = c * 12.92 if c <= 0.0031308 else 1.055 * c ** (1 / 2.4) - 0.055
    return int(max(0.0, min(1.0, s)) * 255.0 + 0.5)


class Interface(unittest.TestCase):
    def test_shape_as_the_game_expects(self):
        m = Module(MODEL)
        self.assertEqual(m.entry_points, [(5, "cs_main")])
        self.assertEqual(m.local_size, (32, 1, 1))
        self.assertEqual(check_module(MODEL), [])

    def test_binds_the_model_slots_of_the_update_layout(self):
        sets = set(sim(MODEL).m.bindings())
        for b in (INSTANCES, PREV, COUNTER, PREV_SRC, HASH_SRC, HASH_DST, PREV_DST):
            self.assertIn(b, sets)


class Records(unittest.TestCase):
    def test_one_record_per_particle_as_a_vanilla_model_particle_writes_it(self):
        w = Models(model_block(size=[0.75] * P["KS_CURVE_SAMPLES"]), burst=3)
        recs = w.frame()
        self.assertEqual(len(recs), 3)
        for r in recs:
            self.assertEqual(r["model"], 42)
            self.assertEqual(r["group"], 0xFFFFFFFF)
            self.assertEqual(r["flags"], 0xFFFFFF00)
            self.assertEqual((r["gradient"], r["highlight"]), (0, 0))
            self.assertEqual(r["middle"], bytes(48))
            self.assertAlmostEqual(r["scale"], 0.75, 5)
            for a, b in zip(r["position"], (10.0, 20.0, 30.0)):
                self.assertAlmostEqual(a, b, 4)
            self.assertEqual(r["orientation"], (0.0, 0.0, 0.0, 1.0))
            d = r["dissolve"]
            self.assertAlmostEqual(d[0], -0.3, 6)
            self.assertAlmostEqual(d[1], 0.7, 6)
            self.assertAlmostEqual(d[3], 1.0, 6)   # 1 / w
            self.assertEqual(r["edge"], 1.0)
            self.assertEqual(r["alpha"], 255)
            self.assertEqual(r["tint"], srgb8(1.0) | srgb8(0.5) << 8 | srgb8(0.25) << 16 | 255 << 24)
            self.assertEqual(r["prev"], (r["position"], r["scale"], r["orientation"]))   # first frame: no motion

    def test_no_model_draws_nothing_but_simulates(self):
        w = Models(model_block(handle=NO_MODEL), burst=2)
        self.assertEqual(w.frame(), [])
        self.assertEqual(w.w.counter(w.w.active_counter(w.w.chunks[1])), 2)

    def test_hidden_instance_draws_nothing(self):
        w = Models(model_block(), burst=2)
        w.w.set_instance(flags=1 | 2)   # KI_FLAG_ACTIVE | KI_FLAG_HIDDEN (kiln_vfx.hlsl)
        self.assertEqual(w.frame(), [])

    def test_capacity_refuses_and_gives_the_slot_back(self):
        w = Models(model_block(), burst=5, cap=2)
        self.assertEqual(len(w.frame()), 2)
        self.assertEqual(w.w.buf[COUNTER].u32(0), 2)

    def test_previous_transform_comes_from_the_hash_map(self):
        w = Models(model_block(speed=(6.0, 6.0)), burst=1)
        first = w.frame()[0]
        second = w.frame()[0]
        self.assertNotEqual(first["position"], second["position"])
        self.assertEqual(second["prev"][0], first["position"])
        self.assertEqual(second["prev"][2], first["orientation"])

    def test_play_tint_alpha_and_size(self):
        w = Models(model_block(color=[(1.0, 1.0, 1.0)] * P["KS_CURVE_SAMPLES"], size=[1.0] * P["KS_CURVE_SAMPLES"]), burst=1)
        w.w.set_play(color=(255, 0, 0, 128), size=2.0)
        r = w.frame()[0]
        self.assertEqual(r["tint"] & 0xFFFFFF, 255)
        self.assertEqual(r["alpha"], round(128 / 255 * 255))
        self.assertAlmostEqual(r["scale"], 2.0, 5)


class Motion(unittest.TestCase):
    N = 60   # ticks of 1/60 s: one second

    def orientation_after(self, spin, axis=(0.0, 1.0, 0.0), instance=(0.0, 0.0, 0.0, 1.0)):
        w = Models(model_block(spin=(spin, spin), spin_axis=axis), burst=1, orientation=instance)
        for _ in range(self.N - 1):
            w.frame()
        return w.frame()[0]["orientation"]

    def assertVec(self, a, b, places=4):
        for x, y in zip(a, b):
            self.assertAlmostEqual(x, y, places)

    def test_quarter_turn_about_y_turns_x_to_minus_z(self):
        q = self.orientation_after(math.pi / 2)
        self.assertVec(rotate(q, (1.0, 0.0, 0.0)), (0.0, 0.0, -1.0))

    def test_negative_spin_turns_the_other_way(self):
        q = self.orientation_after(-math.pi / 2)
        self.assertVec(rotate(q, (1.0, 0.0, 0.0)), (0.0, 0.0, 1.0))

    def test_spin_axis_is_in_the_instance_space(self):
        s = math.sqrt(0.5)
        q = self.orientation_after(math.pi / 2, axis=(1.0, 0.0, 0.0), instance=(0.0, 0.0, s, s))   # instance turned 90 about z
        # the spin turns the model about its own x first; the instance's turn applies after it
        expect = rotate((0.0, 0.0, s, s), rotate((s, 0.0, 0.0, s), (0.0, 1.0, 0.0)))
        self.assertVec(rotate(q, (0.0, 1.0, 0.0)), expect)

    def test_orbit_circles_the_position_and_never_turns_the_model(self):
        w = Models(model_block(orbit=((0.0, 1.0, 0.0), 2.0, math.pi / 2, 0.0)), burst=1, position=(0.0, 0.0, 0.0))
        recs = [w.frame()[0] for _ in range(self.N)]
        self.assertVec(recs[-1]["position"], (0.0, 0.0, -2.0), 3)   # +x arm, a quarter turn about +y
        for r in recs:
            self.assertEqual(r["orientation"], (0.0, 0.0, 0.0, 1.0))
            self.assertAlmostEqual(math.hypot(r["position"][0], r["position"][2]), 2.0, 3)

    def test_orbit_phase_and_start_direction(self):
        w = Models(model_block(orbit=((1.0, 0.0, 0.0), 1.0, 0.0, math.pi / 2)), burst=1, position=(0.0, 0.0, 0.0))
        # axis x: the start direction is +z; a quarter turn about +x turns +z to -y
        self.assertVec(w.frame()[0]["position"], (0.0, -1.0, 0.0), 4)

    def test_spin_and_orbit_together(self):
        w = Models(model_block(spin=(math.pi, math.pi), orbit=((0.0, 1.0, 0.0), 1.0, math.pi, 0.0)), burst=1, position=(0.0, 0.0, 0.0))
        for _ in range(29):
            w.frame()
        r = w.frame()[0]   # half a second: a quarter turn of spin, a quarter of orbit
        self.assertVec(r["position"], (0.0, 0.0, -1.0), 3)
        self.assertVec(rotate(r["orientation"], (1.0, 0.0, 0.0)), (0.0, 0.0, -1.0), 3)


class LocalSpace(unittest.TestCase):
    """Move the same instance between ticks, as a slot does. Draw-only steps have a nonzero dt on purpose."""

    turn = (0.0, 0.0, math.sqrt(0.5), math.sqrt(0.5))  # y becomes -x

    def models(self, **kwargs):
        return Models(model_block(**kwargs), module=(BUILD / "kiln_model_local.spv").read_bytes())

    def sprites(self, **kwargs):
        return World([Entry(sim(EMITTER), depth=0, child=1, state_size=P["KE_STATE_SIZE"], params=emitter_block(burst=1)),
                      Entry(sim((BUILD / "kiln_sprite_local.spv").read_bytes()), depth=1, parent=0, max_count=1,
                            state_size=P["KS_STATE_SIZE"], params=sprite_block(**kwargs))])

    def assertVec(self, a, b):
        for x, y in zip(a, b):
            self.assertAlmostEqual(x, y, places=4)

    def state(self, w):
        chunk = w.chunks[1]
        return bytes(w.buf[STATE].data[chunk.states:chunk.states + chunk.count * w.entries[1].state_size])

    def test_model_path_orbit_spin_scale_and_pause(self):
        m = self.models(speed=(30, 30), spin=(math.pi * 30,) * 2, orbit=((0, 1, 0), 2, math.pi * 30, 0))
        m.w.set_instance(scale=(3,) * 3)
        m.w.set_play(speed=2, size=4)
        first = m.frame()[0]
        self.assertVec(first["position"], (10, 23, 24))
        before = self.state(m.w)
        m.w.set_instance(position=(100, 50, -200), orientation=self.turn, scale=(2,) * 3)
        paused = m.frame(phase=2)[0]
        self.assertEqual(self.state(m.w), before)
        self.assertVec(paused["position"], (98, 50, -204))
        self.assertVec(paused["prev"][0], first["position"])
        self.assertAlmostEqual(paused["scale"], 4)
        self.assertVec(rotate(paused["orientation"], (1, 0, 0)), (0, 0, -1))
        self.assertVec(m.frame()[0]["position"], (96, 46, -200))

    def test_model_hidden_then_teleported_and_stopped(self):
        m = self.models(speed=(60, 60), life=(0.06, 0.06))
        m.w.set_instance(flags=3)
        self.assertEqual(m.frame(), [])
        m.w.set_instance(flags=1, position=(300, 0, 0))
        self.assertEqual(m.frame(phase=1), [])
        m.w.set_instance(flags=0, position=(-300, 0, 0), orientation=self.turn)
        self.assertVec(m.frame()[0]["position"], (-303, 0, 0))
        self.assertEqual(m.frame(), [])
        self.assertEqual(m.w.counter(m.w.active_counter(m.w.chunks[1])), 0)

    def test_model_shape_and_acceleration_use_local_axes(self):
        block = bytearray(model_block())
        struct.pack_into("<I", block, P["KS_SHAPE"], P["KS_SHAPE_DISC"])
        struct.pack_into("<2f", block, P["KS_SHAPE_A"], 2.0, 2.0)  # ring
        struct.pack_into("<3f", block, P["KS_ACCEL_X"], 0, -360, 0)
        m = Models(block, module=(BUILD / "kiln_model_local.spv").read_bytes(), orientation=self.turn)
        first = m.frame()[0]["position"]
        self.assertAlmostEqual(first[0], 10.1, places=4)
        self.assertAlmostEqual(math.hypot(first[1] - 20, first[2] - 30), 2, places=4)
        m.w.set_instance(position=(0, 0, 0), scale=(2,) * 3)
        self.assertVec(m.frame()[0]["position"], (2 * (first[1] - 20), -0.6, 2 * (first[2] - 30)))

    def test_world_limit_does_not_reject_a_large_local_distance_at_small_scale(self):
        m = self.models(speed=(60 * 18000,) * 2)
        m.w.set_instance(position=(0, 0, 0), scale=(0.5,) * 3)
        self.assertAlmostEqual(m.frame()[0]["position"][1], 9000, delta=0.002)

    def test_world_limit_checks_the_draw_including_the_arm_and_allows_return(self):
        m = self.models(orbit=((0, 1, 0), 2, 0, 0))
        m.w.set_instance(position=(15999, 0, 0))
        self.assertEqual(m.frame(), [])
        m.w.set_instance(position=(1, 0, 0))
        self.assertVec(m.frame()[0]["position"], (3, 0, 0))
        w = self.sprites(speed=(60, 60))
        w.set_instance(position=(0, -15999, 0), orientation=(1, 0, 0, 0))
        w.tick()
        self.assertEqual(w.draws(), [])
        w.set_instance(position=(0, 2, 0))
        w.tick()
        self.assertVec(w.draws()[0]["position"], (0, 4, 0))

    def test_sprite_velocity_gravity_alignment_and_pause(self):
        w = self.sprites(speed=(60, 60), accel=(0, -600, 0), stretch=0.1,
                         flags=P["KS_FLAG_FACE_CAMERA"] | P["KS_FLAG_ALIGN_VELOCITY"])
        w.set_instance(position=(10, 20, 30), scale=(3,) * 3)
        w.tick()
        self.assertVec(w.draws()[0]["position"], (10, 22.5, 30))
        before = self.state(w)
        w.set_instance(position=(50, 0, 0), orientation=self.turn, scale=(2,) * 3)
        w.tick(phase=2)
        self.assertEqual(self.state(w), before)
        d = w.draws()[0]
        self.assertVec(d["position"], (50 - 5 / 3, 0, 0))
        self.assertVec(rotate(d["rotation"], (0, 1, 0)), (-1, 0, 0))
        self.assertAlmostEqual(d["scale"][1], 11, places=4)
        w.tick()
        self.assertVec(w.draws()[0]["position"], (47, 0, 0))

    def test_world_particles_still_leave_a_trail(self):
        m = Models(model_block())
        first = m.frame()[0]
        m.w.set_instance(position=(100, 0, 0), orientation=self.turn)
        self.assertVec(m.frame()[0]["position"], first["position"])


class FallbackSprite(unittest.TestCase):
    """Unseen/refused client model particle cooked as a camera-facing sprite on kiln_emitter + kiln_sprite."""

    def test_fallback_sprite_emits_transparent_quad_draws_and_spins_in_plane(self):
        # cook/build.cpp builds an unseen model particle with KS_STATE_SIZE, KS_FLAG_FACE_CAMERA, default model size 1.0 m,
        # and the quad mesh + soft-glow or fallbackTexture image patch points.
        entries = [
            Entry(sim(EMITTER), depth=0, child=1, state_size=P["KE_STATE_SIZE"],
                  params=emitter_block(burst=3, child_state=P["KS_STATE_SIZE"])),
            Entry(sim(SPRITE), depth=1, parent=0, max_count=8, state_size=P["KS_STATE_SIZE"],
                  params=sprite_block(life=(2.0, 2.0), speed=(0.0, 0.0), flags=P["KS_FLAG_FACE_CAMERA"],
                                      image=7, sampler=2, mesh=1, size=[1.0] * P["KS_CURVE_SAMPLES"],
                                      color=[(1.0, 0.25, 0.5)] * P["KS_CURVE_SAMPLES"],
                                      alpha=[0.75] * P["KS_CURVE_SAMPLES"], spin=(math.pi, math.pi))),
        ]
        w = World(entries, seed=5, position=(1.0, 2.0, 3.0))
        w.tick()
        w.check()
        first = w.draws()
        self.assertEqual(len(first), 3)
        for d in first:
            self.assertEqual(d["meshIndex"], 1)
            self.assertEqual(d["indexCount"], 6)
            self.assertEqual(d["image"], 7)
            self.assertEqual(d["imageSampler"], 2)
            self.assertAlmostEqual(d["scale"][0], 1.0, 5)
            self.assertAlmostEqual(d["color"][0], 1.0, 5)
            self.assertAlmostEqual(d["color"][1], 0.25, 5)
            self.assertAlmostEqual(d["alpha"], 0.75, 5)
        for _ in range(14):
            w.tick()
            w.check()
        later = w.draws()
        self.assertEqual(len(later), 3)
        self.assertNotEqual(first[0]["rotation"], later[0]["rotation"])

    def test_fallback_sprite_honours_play_tint_alpha_and_size(self):
        entries = [
            Entry(sim(EMITTER), depth=0, child=1, state_size=P["KE_STATE_SIZE"],
                  params=emitter_block(burst=1, child_state=P["KS_STATE_SIZE"])),
            Entry(sim(SPRITE), depth=1, parent=0, max_count=4, state_size=P["KS_STATE_SIZE"],
                  params=sprite_block(life=(2.0, 2.0), speed=(0.0, 0.0), flags=P["KS_FLAG_FACE_CAMERA"],
                                      image=9, sampler=2, mesh=1, size=[1.0] * P["KS_CURVE_SAMPLES"],
                                      color=[(1.0, 1.0, 1.0)] * P["KS_CURVE_SAMPLES"],
                                      alpha=[1.0] * P["KS_CURVE_SAMPLES"])),
        ]
        w = World(entries, seed=7)
        w.set_play(color=(255, 0, 0, 128), size=2.0)
        w.tick()
        w.check()
        d = w.draws()[0]
        self.assertEqual(d["image"], 9)
        self.assertAlmostEqual(d["scale"][0], 2.0, 5)
        self.assertAlmostEqual(d["color"][0], 1.0, 5)
        self.assertAlmostEqual(d["color"][1], 0.0, 5)
        self.assertAlmostEqual(d["alpha"], 128 / 255.0, 2)


if __name__ == "__main__":
    unittest.main()
