# SPDX-License-Identifier: MIT
"""A file with many clips: a clip decodes its own animation only, and the clips of a step are made side by side by helper processes (modelcook's
cook/pool.py, the one the models use), with the same files, report, progress and error as one after the other. KILN_COOK_JOBS says how many.

    python3 -m unittest discover -s tools/animcook/tests -p test_clip_jobs.py -v
"""
import contextlib
import io
import json
import os
import re
import shutil
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
ROOT = HERE.parent
sys.path[:0] = [str(ROOT), str(ROOT / "samples"), str(ROOT.parent / "kfc"), str(ROOT.parent / "modelcook")]

import make_golem  # noqa: E402
from anicook import clips as C, gltfdoc, recipe as R, skeleton as K  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

TYPES = TypeDb.load(ROOT / "types" / "anim-types.json")

CLIPS = {"idle": {"animation": "Idle", "loop": True},
         "walk": {"animation": "WalkF", "loop": True, "rootMotion": True},
         "left": {"animation": "WalkL", "loop": True},
         "slam": {"animation": "Slam", "events": [{"at": 0.5, "noise": 8}]},
         "quick": {"from": "walk", "speed": 2},  # waits for the clip it comes from
         "right": {"animation": "WalkR", "tolerance": {"rotation": 0.01}},
         "back": {"animation": "WalkB"},
         "idle2": {"animation": "Idle"},
         "slow": {"from": "quick", "speed": 0.5}}
RETARGETED = {"r_walk": {"animation": "WalkF"}, "r_slam": {"animation": "Slam"}, "r_idle": {"animation": "Idle", "loop": True}}
COUNT = len(CLIPS) + len(RETARGETED)


def recipe(clips=CLIPS, retargeted=RETARGETED):
    return {"format": 1, "tool": "animcook", "out": "cooked", "mod": "golem-mod",
            "steps": [{"op": "skeleton", "name": "golem", "gltf": "golem.glb"},
                      {"op": "clips", "skeleton": "golem", "gltf": "golem.glb", "clips": clips},
                      {"op": "clips", "skeleton": "golem", "gltf": "golem.glb", "retarget": True, "clips": retargeted}]}


def snapshot(mod):
    return {f.relative_to(mod).as_posix(): f.read_bytes() for f in sorted(mod.rglob("*")) if f.is_file()}


class Base(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory()
        cls.root = Path(cls.tmp.name)
        cls.glb = cls.root / "golem.glb"
        make_golem.write(cls.glb)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def mod(self, doc):
        """The same folder each time, made anew: a report says where its recipe is."""
        d = self.root / "mod"
        shutil.rmtree(d, ignore_errors=True)
        (d / "assets").mkdir(parents=True)
        (d / "kiln.mod.json").write_text(json.dumps({"id": "golem-mod", "version": "1.0.0", "side": "both", "clients": "mod"}))
        shutil.copy(self.glb, d / "assets" / "golem.glb")
        r = d / "assets" / "cook.json"
        r.write_text(json.dumps(doc, indent=1))
        return r, d


class OneAnimation(Base):
    def decodes(self):
        return mock.patch.object(gltfdoc, "Channel", wraps=gltfdoc.Channel)

    def channels(self, name):
        anim = next(a for a in gltfdoc.Doc(self.glb).doc["animations"] if a["name"] == name)
        return len(anim["channels"])

    def test_a_clip_decodes_its_own_animation_only(self):
        doc = gltfdoc.Doc(self.glb)
        sk = K.from_gltf(doc)
        for name in ("Idle", "WalkF", "Slam"):
            with self.decodes() as made:
                C.cook_clip(doc, name, sk)
            self.assertEqual(made.call_count, self.channels(name), name)

    def test_the_joints_of_a_file_without_a_skin_and_the_moved_joints_decode_nothing(self):
        doc = gltfdoc.Doc(self.glb)
        with_skin = K.from_gltf(doc).names
        doc.doc = dict(doc.doc, skins=[])
        with self.decodes() as made:
            sk = K.from_gltf(doc, root="root")
            K.from_gltf(doc)
            moved = C.animated_joints(self.glb)
            some = C.animated_joints(self.glb, ["Idle"])
        self.assertEqual(made.call_count, 0)
        self.assertEqual(sk.names, with_skin)
        self.assertIn("arm_r", moved)
        self.assertEqual(some, {"arm_r": ["Idle"]})

    def test_the_numbers_of_a_file_are_read_when_a_clip_needs_them(self):
        whole, buffers = gltfdoc._load(self.glb)
        doc = gltfdoc.Doc(self.glb)
        sk = K.from_gltf(doc)
        self.assertEqual(doc.doc, whole)
        self.assertNotIn("buffers", vars(doc))
        C.cook_clip(doc, "Idle", sk)
        read = doc.buffers
        self.assertEqual(read, buffers)
        C.cook_clip(doc, "Slam", sk)
        self.assertIs(doc.buffers, read)

    def test_a_file_replaced_before_its_numbers_were_read_is_refused(self):
        path = self.root / "replaced.glb"
        whole, numbers = gltfdoc._load(self.glb)

        def glb(numbers, **more):
            text = json.dumps(dict(whole, **more)).encode()
            text += b" " * (-len(text) % 4)
            body = struct.pack("<II", len(text), 0x4E4F534A) + text + struct.pack("<II", len(numbers), 0x004E4942) + numbers
            return struct.pack("<4sII", b"glTF", 2, 12 + len(body)) + body

        def replace(data):
            beside = self.root / "replacement.glb"
            beside.write_bytes(data)
            os.replace(beside, path)  # works on Windows only while nothing holds the file open

        def write_over(data):  # the same file, size and time
            st = path.stat()
            self.assertEqual(st.st_size, len(data))
            time.sleep(0.05)  # the system's file times may move in steps of some milliseconds
            path.write_bytes(data)
            os.utime(path, ns=(st.st_atime_ns, st.st_mtime_ns))

        changes = {"other numbers": lambda: replace(glb(bytes(len(numbers[0])), extras="another file")),
                   "numbers in a file that is not there": lambda: replace(glb(b"", buffers=[{"byteLength": 4, "uri": "nowhere.bin"}])),
                   "not a glb": lambda: replace(b"{}"),
                   "nothing": path.unlink}
        if os.name == "posix":
            changes["the same size and time"] = lambda: write_over(glb(bytes(len(numbers[0]))))
        for name, change in changes.items():
            with self.subTest(name):
                path.write_bytes(glb(numbers[0]))
                doc = gltfdoc.Doc(path)
                sk = K.from_gltf(doc)
                change()
                with self.assertRaisesRegex(gltfdoc.GltfError, "^replaced.glb changed while it was cooked"):
                    C.cook_clip(doc, "Idle", sk)

    def test_an_unusual_file_reads_as_before_or_fails_as_before(self):
        def chunk(kind, data):
            return struct.pack("<II", len(data), kind) + data

        def glb(*chunks, length=0):
            body = b"".join(chunks)
            return struct.pack("<4sII", b"glTF", 2, 12 + len(body) + length) + body

        def text(**more):
            return chunk(0x4E4F534A, json.dumps(dict({"nodes": [{"name": "a"}], "buffers": [{"byteLength": 4}]}, **more)).encode())

        numbers, plain = chunk(0x004E4942, b"1234"), text()
        (self.root / "beside.bin").write_bytes(b"5678")
        files = {"plain": glb(plain, numbers), "no numbers": glb(plain), "two texts": glb(plain, text(nodes=[]), numbers), "numbers first": glb(numbers, plain),
                 "two numbers": glb(plain, numbers, numbers), "another chunk": glb(plain, chunk(7, b"abcd"), numbers),
                 "beside it": glb(text(buffers=[{"uri": "beside.bin"}]), numbers), "in the text": glb(text(buffers=[{"uri": "data:,QUJD"}])),
                 "more after it": glb(plain, numbers) + b"tail", "cut short": glb(plain, numbers)[:-2], "cut in a header": glb(plain, numbers)[:-9],
                 "too long": glb(plain, numbers, length=4), "too short": glb(plain, numbers, length=-4), "no text": glb(numbers), "only a head": glb(),
                 "bad text": glb(chunk(0x4E4F534A, b"{"), numbers), "a list": glb(chunk(0x4E4F534A, b"[]")), "empty": b"", "not a glb": b'{"nodes": []}',
                 "nothing": glb(chunk(0x4E4F534A, b"null"), numbers)}

        def outcome(read):
            try:
                return read()
            except Exception as e:
                return type(e), str(e)

        def both(path):
            doc = gltfdoc.Doc(path)
            return doc.doc, doc.buffers

        path = self.root / "odd.glb"
        for name, data in files.items():
            with self.subTest(name):
                path.write_bytes(data)
                self.assertEqual(outcome(lambda: both(path)), outcome(lambda: gltfdoc._load(path)))
        path.unlink()
        self.assertEqual(outcome(lambda: both(path)), outcome(lambda: gltfdoc._load(path)))

    def test_every_animation_still_reads_when_asked(self):
        doc = gltfdoc.Doc(self.glb)
        anims = doc.animations()
        self.assertEqual(list(anims), [a["name"] for a in doc.doc["animations"]])
        for name, chans in anims.items():
            self.assertEqual(sum(len(paths) for paths in chans.values()), self.channels(name), name)

    def test_names_and_the_error_of_an_unknown_one(self):
        doc = gltfdoc.Doc(self.glb)
        sk = K.from_gltf(doc)
        names = ", ".join(a["name"] for a in doc.doc["animations"])
        with self.assertRaisesRegex(C.ClipError, "^" + re.escape(f"golem.glb: no animation 'Nope' (has {names})") + "$"):
            C.cook_clip(doc, "Nope", sk)
        del doc.doc["animations"][1]["name"]
        self.assertEqual(list(doc.animations())[1], "animation1")
        C.cook_clip(doc, "animation1", sk)


class KeptClips(Base):
    """A finished clip is kept as its bytes, and decoded only when a later "from" names it: a file of hundreds of clips stays small in memory."""

    def decoded(self, clips):
        """Which clips the cook decoded to rework them, one entry for each time."""
        seen = []

        class Seen(R.CO.Source):
            def __init__(self, label, *a, **kw):
                seen.append(label)
                super().__init__(label, *a, **kw)

        r, _ = self.mod(recipe(clips, {"r_idle": {"animation": "Idle"}}))
        with mock.patch.object(R.CO, "Source", Seen), contextlib.redirect_stdout(io.StringIO()):
            self.assertTrue(R.Run(r, TYPES).run(update_manifest=True)["ok"])
        return seen

    def test_a_clip_nothing_reworks_is_not_decoded_again(self):
        self.assertEqual(self.decoded({"walk": {"animation": "WalkF", "loop": True}, "idle": {"animation": "Idle"}}), [])

    def test_the_clip_a_from_names_is_decoded_once(self):
        got = self.decoded({"walk": {"animation": "WalkF", "loop": True}, "idle": {"animation": "Idle"}, "back": {"from": "walk", "reverse": True},
                            "fast": {"from": "walk", "speed": 2.0}})
        self.assertEqual(got, ["walk"])


class SideBySide(Base):
    def cook(self, jobs, doc=None):
        r, mod = self.mod(doc or recipe())
        said = io.StringIO()
        with mock.patch.dict(os.environ, KILN_COOK_JOBS=jobs), contextlib.redirect_stdout(said):
            report = R.Run(r, TYPES).run(update_manifest=True)
        self.assertTrue(report["ok"], json.dumps(report, indent=1)[:3000])
        return report, snapshot(mod), said.getvalue().splitlines()

    def helpers_only(self):
        """While this is on, the cook itself cannot sample a clip from the glTF."""
        return mock.patch.object(C, "make_clip", side_effect=AssertionError("made by the cook, not by a helper"))

    def test_the_same_files_report_and_progress_as_one_after_the_other(self):
        one = self.cook("1")
        with self.helpers_only():
            three = self.cook("3")
        self.assertEqual(one[1], three[1])
        self.assertEqual(one[0], three[0])
        self.assertEqual(one[2], [f"animcook: clip {n} of {COUNT}" for n in range(1, COUNT + 1)])
        self.assertEqual(one[2], three[2])

    def test_the_error_is_the_first_failing_clips_and_nothing_is_written(self):
        cases = [
            (dict(CLIPS, left={"animation": "Nope"}, back={"animation": "Also nope"}), "clip left: golem.glb: no animation 'Nope'"),
            (dict(CLIPS, quick={"from": "nothing", "speed": 2}, back={"animation": "Nope"}), "no clip 'nothing'"),
        ]
        for clips, words in cases:
            said = []
            for jobs in ("1", "3"):
                r, mod = self.mod(recipe(clips))
                before = snapshot(mod)
                with mock.patch.dict(os.environ, KILN_COOK_JOBS=jobs), contextlib.redirect_stdout(io.StringIO()):
                    with self.assertRaises(R.RecipeError) as e:
                        R.Run(r, TYPES).run(update_manifest=True)
                said.append(str(e.exception))
                self.assertEqual(snapshot(mod), before)
            self.assertIn(words, said[0])
            self.assertEqual(said[0], said[1])

    def test_no_helper_leaves_the_clips_to_the_cook(self):
        from cook import pool
        one = self.cook("1")
        err = io.StringIO()
        with mock.patch.object(pool.subprocess, "Popen", side_effect=OSError("no processes left")), contextlib.redirect_stderr(err):
            three = self.cook("3")
        self.assertEqual((one[1], one[2]), (three[1], three[2]))
        self.assertIn("a helper process failed (OSError: no processes left)", err.getvalue())

    def test_server_uses_only_spare_places_in_the_job_and_keeps_the_same_bytes(self):
        from cook import pool, places
        clips = dict(CLIPS, extra={"animation": "Idle"}, extra2={"animation": "WalkF"})
        doc = recipe(clips)
        one = self.cook("1", doc)
        slots = self.root / "slots"
        slots.mkdir(exist_ok=True)
        env = dict(KILN_SERVER_COOK="1", KILN_COOK_PLACES=str(slots), KILN_COOK_PLAY="1",
                   KILN_SERVER_THREADS="4", KILN_SERVER_JOB_BYTES=str(2048 << 20),
                   KILN_SERVER_WORK=str(self.root / "mod"), KILN_SERVER_GAME=str(self.root / "game"),
                   KILN_COOK_CLIPS="")
        with mock.patch.dict(os.environ, **env), mock.patch.object(pool, "WORTH", 0), \
                mock.patch.object(pool, "threads", return_value=8), mock.patch.object(pool, "free_memory", return_value=8 << 30), \
                mock.patch.object(pool.subprocess, "Popen", wraps=subprocess.Popen) as start:
            with contextlib.ExitStack() as locks:
                for i in range(3):
                    self.assertTrue(places.lock_ex(locks.enter_context((slots / f"slot{i}").open("wb")).fileno()))
                self.assertEqual(self.cook("0", doc), one)
                start.assert_not_called()
            with mock.patch.dict(os.environ, KILN_SERVER_JOB_BYTES=str(1024 << 20)):
                self.assertEqual(self.cook("0", doc), one)
                start.assert_not_called()
            err = io.StringIO()
            with contextlib.redirect_stderr(err):
                self.assertEqual(self.cook("0", doc), one)
            self.assertEqual(err.getvalue(), "")
            self.assertEqual(start.call_count, 1)
            self.assertEqual(start.call_args.args[0][-1], str(pool.HELPER))

    def test_the_command_under_isolated_python(self):
        got = []
        for jobs in ("1", "3"):
            r, mod = self.mod(recipe())
            p = subprocess.run([sys.executable, "-I", str(ROOT / "animcook.py"), "--no-game", "recipe", str(r), "--update-manifest", "--no-dispatch"],
                               capture_output=True, text=True, timeout=600, env=dict(os.environ, KILN_COOK_JOBS=jobs))
            self.assertEqual((p.returncode, p.stderr), (0, ""), p.stdout + p.stderr)
            got.append((p.stdout, snapshot(mod)))
        self.assertEqual(got[0], got[1])
        self.assertIn(f"animcook: clip {COUNT} of {COUNT}\n", got[0][0])


if __name__ == "__main__":
    unittest.main()
