# SPDX-License-Identifier: MIT
"""Byte comparison with the Python model maker. Set KILN_TEST_MODELS to a built kiln to exercise its pipe."""
import base64
import json
import os
import random
import struct
import sys
import time
from contextlib import contextmanager
from pathlib import Path
from unittest import mock, skipUnless

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

import test_cloth_model as C  # noqa: E402
import test_mesh_once as M  # noqa: E402
import test_skin as F  # noqa: E402
import test_worn as W  # noqa: E402
from cook import recipe, steps  # noqa: E402

EXE = os.environ.get("KILN_TEST_MODELS")


def python_only():
    return mock.patch.dict(os.environ, KILN_COOK_MODELS="")


@contextmanager
def compiled_only():
    """Every mesh from the compiled maker, or the test fails."""
    with mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE), mock.patch.object(steps, "_bound", side_effect=AssertionError("Python made the mesh")):
        yield


class Both:
    """Model steps made both ways, for a test case with a game (k, t)."""

    def make(self, jobs, want=1, **kw):
        plan = [{"model": j, "blocks": None} for j in jobs]
        read = set()
        cooked = [answer for _, answer in recipe._make_models(self.k, self.t, plan, want, None, read, **kw)]
        # Preserve signed zero, float text and insertion order as the report writer does.
        return [(files, entries, json.dumps(report)) for files, entries, report in cooked], read

    def compare(self, jobs):
        with python_only():
            reference = self.make(jobs)
        with compiled_only():
            made = self.make(jobs, 4)
        for i, (a, b) in enumerate(zip(reference[0], made[0])):
            self.assertEqual(a, b, f"model {i}")
        self.assertEqual(made, reference)
        return reference[0]

    def refused(self, job, said):
        """The step fails with the same words both ways."""
        for path in ("", EXE):
            with self.subTest(path or "Python"), mock.patch.dict(os.environ, KILN_COOK_MODELS=path):
                with self.assertRaisesRegex(Exception, said) as e:
                    self.make([job])
                if path:
                    self.assertEqual((type(e.exception), str(e.exception)), first)
                first = type(e.exception), str(e.exception)

    def doubted(self, job, reference, changes):
        """Each change to the maker's answer (bytearray -> bytes) is noticed, and Python makes the model."""
        from cook import native
        real, seen = native._exchange, []
        for i, change in enumerate(changes):
            def broken(*a):
                seen.append(i)
                return [bytes(change(bytearray(answer))) for answer in real(*a)]
            with self.subTest(change=i), mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE), mock.patch.object(native, "_exchange", broken), \
                    mock.patch.object(steps, "_bound", wraps=steps._bound) as python:
                self.assertEqual(self.make([job]), reference)
                self.assertTrue(python.called)
        self.assertEqual(seen, [*range(len(changes))])


class Compiled(Both, M.Base):
    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_whole_recipe_and_reports_including_multiple_looks(self):
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = self.cook(jobs=1)
        for jobs in (1, 3, 0):
            with mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE), \
                    mock.patch.object(steps, "_bound", side_effect=AssertionError("Python made the mesh")):
                self.assertEqual(self.cook(jobs=jobs), reference)

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_cache_is_shared_between_paths(self):
        from cook import native
        root = self.root / "models"
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = self.cook(jobs=1)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE), \
                mock.patch.object(steps, "_bound", side_effect=AssertionError("Python made the mesh")):
            self.assertEqual(self.cook(jobs=1, cache=root), reference)
            with mock.patch.object(native, "_exchange", side_effect=AssertionError("unnecessary helper")):
                self.assertEqual(self.cook(jobs=3, cache=root), reference)
                with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
                    self.assertEqual(self.cook(jobs=1, cache=root), reference)

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_random_meshes(self):
        rnd = random.Random(4301)
        jobs = []
        for i in range(36):
            p, idx, uv = C.grid(3 + i, 8, size=.003)
            p = [(x, y, rnd.uniform(-1, 1)) for x, y, z in p]
            q = dict(positions=p, indices=idx, uvs=uv)
            node = dict(mesh=0, translation=[.1, .2, -.001], scale=[-1 if i % 2 else 1, 2, .25])
            kw = dict(guid=C.NEW, material=C.fakegame.MATERIAL, mode="new")
            if i % 3:
                kw.update(target=W.target_with(), attach="j2")
            path = C.write_gltf(self.root / f"part-{i}.gltf", [[q, q]], [node])
            if i % 3 == 2:
                node = dict(mesh=0, skin=0)
                del kw["attach"]
                names = [dict(name=f"j{j}") for j in range(3)]
                q.update(joints=[(2, 0, 1, 0)] * len(p),
                         weights=[tuple(rnd.random() for _ in range(4)) if j % 4 else (.25,) * 4 for j in range(len(p))])
                C.write_gltf(path, [[q, q]], [node, *names], [dict(joints=[1, 2, 3], ibm=[C.translate(1, -.4, .7)] * 3)])
            if i % 2:
                kw["bounds"] = {"min": (-1, -3, -2), "max": (1, 3, 2)}
            files = [str(path)] * (1 + i % 2)
            jobs.append(((files, None), kw, steps.mesh_id(files)))
        self.compare(jobs)

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_external_buffers_integer_weights_and_halfway_uvs(self):
        jobs = []
        for width in (1, 2):
            path = self.root / f"outside{width}.gltf"
            points = [(0., -0., 0.), (0., .5, 1.), (.25, 1., .75)]
            part = dict(positions=points, indices=[0, 1, 2], joints=[(2, 0, 1, 2)] * 3, weights=[(.25,) * 4] * 3,
                        uvs=[(-0., 2**-25), (3 * 2**-25, 1 + 2**-11), (0., 1.)])
            nodes = [dict(mesh=0, skin=0)] + [dict(name=f"j{i}") for i in range(3)]
            C.write_gltf(path, [[part]], nodes, [dict(joints=[1, 2, 3], ibm=[C.translate(0, 0, 0)] * 3)])
            doc = json.loads(path.read_text())
            buf = doc["buffers"][0]
            data = bytearray(base64.b64decode(buf["uri"].split(",")[1]))
            prim = doc["meshes"][0]["primitives"][0]
            if width == 1:
                del prim["indices"]
            w = doc["accessors"][prim["attributes"]["WEIGHTS_0"]]
            w.update(componentType=5121 if width == 1 else 5123, normalized=True)
            offset = doc["bufferViews"][w["bufferView"]]["byteOffset"]
            struct.pack_into("<12" + ("B" if width == 1 else "H"), data, offset, *([100, 100, 100, 0] + [1, 1, 1, 255] + [1] * 4))
            path.with_suffix(".bin").write_bytes(data)
            buf["uri"] = path.with_suffix(".bin").name
            path.write_text(json.dumps(doc))
            args = ([str(path)], None)
            kw = dict(guid=C.NEW, material=C.fakegame.MATERIAL, target=W.target_with())
            jobs.append((args, kw, width))
        self.compare(jobs)

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_body_and_server(self):
        path = self.root / "body.glb"
        C.rigged_figure.write(path)
        target = F.S.Target.from_skeleton(F.K.from_gltf(F.Doc(path)), F.SKELETON)
        kw = dict(guid=C.NEW, mode="new", material=C.fakegame.MATERIAL, target=target)
        files, _, _ = self.compare([(([str(path)], None), kw, "one")])[0]
        client = json.loads(files["cooked/body.model.json"])
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE), mock.patch("subprocess.Popen", side_effect=AssertionError):
            server = json.loads(steps.server_side(self.k, self.t, [path], C.NEW, "body", target))
        self.assertTrue(server.pop("skipped"))
        self.assertEqual(json.dumps(server), json.dumps({k: client[k] for k in server}))

    def test_blocked_launch_and_invalid_payload(self):
        from cook import native
        with python_only():
            expected = self.cook(jobs=1)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable):
            for failure in (mock.patch("subprocess.Popen", side_effect=PermissionError("blocked")),
                            mock.patch.object(native, "_exchange", side_effect=lambda exe, jobs, play: [b"nonsense"] * len(jobs))):
                with failure, mock.patch.object(native.pool, "_say") as say:
                    self.assertEqual(self.cook(jobs=1), expected)
                    say.assert_called_once()
                    self.assertIn("falling back to Python", say.call_args.args[0])

    def test_unavailable_helper(self):
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            expected = self.cook(jobs=1)
        from cook import pool
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=str(self.root / "absent")), mock.patch.object(pool, "_say") as say:
            self.assertEqual(self.cook(jobs=1), expected)
        say.assert_called_once_with("modelcook: compiled model maker is not available: falling back to Python")

    def test_size_pass_identifies_python_only_sources(self):
        from cook import native
        path = self.root / "source.gltf"
        W.write_gltf(path, {"Hat": W.QUAD})
        jobs = [(([str(path)], None), {}, "one")]
        doc = json.loads(path.read_text())
        prim = doc["meshes"][0]["primitives"][0]

        def check(expected):
            path.write_text(json.dumps(doc))
            files = set()
            self.assertGreater(recipe._mesh_bytes(jobs, files)[str(path)], 0)
            self.assertEqual(files, {str(path)} if expected else set())

        check(False)
        doc["accessors"][prim["targets"][0]["POSITION"]]["sparse"] = {}  # as Blender writes shapes
        check(False)
        doc["accessors"][prim["attributes"]["POSITION"]]["sparse"] = {}
        check(True)
        del doc["accessors"][prim["attributes"]["POSITION"]]["sparse"]
        with mock.patch.object(native, "MAX_VERTICES", 3):
            check(True)
        prim["attributes"]["JOINTS_1"] = 0
        check(True)

    def test_mixed_cook_reserves_one_worker_and_keeps_cloth_parallel(self):
        from cook import native, places, pool
        files = []
        for i in range(5):
            path = self.root / f"banner{i}.gltf"
            path.write_bytes((C.BANNER / "banner.gltf").read_bytes())
            kw = dict(guid=C.NEW, mode="new", material=C.fakegame.MATERIAL, stem=path.stem)
            if i != 1:
                kw["physics"] = C.physics(path.name, [dict(mesh=0, primitive=0, pin=[1, 1, 0, 0], massKg=.3)])
            files.append(dict(model=(([str(path)], None), kw, i), blocks=None))

        def make(jobs):
            return [(blobs, json.dumps(entries), json.dumps(report))
                    for _, (blobs, entries, report) in recipe._make_models(self.k, self.t, files, jobs, None, set())]

        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = make(1)
        for wanted in (0, 3):
            farm_sizes, native_jobs = [], []

            start = pool.Farm

            def farm(*args, **kwargs):
                worker = start(*args, **kwargs)
                farm_sizes.append((len(worker.jobs), len(worker.threads)))
                return worker

            def decline(exe, batch, play):
                native_jobs.extend(job.mesh for job in batch)
                return [None] * len(batch)

            with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable, KILN_COOK_PLACES=str(self.root / "mixed")), \
                    mock.patch.object(places, "is_play", return_value=False), mock.patch.object(pool, "WORTH", 0), \
                    mock.patch.object(pool, "threads", return_value=6), mock.patch.object(pool, "free_memory", return_value=8 << 30), \
                    mock.patch.object(native, "_exchange", side_effect=decline), mock.patch.object(pool, "Farm", side_effect=farm):
                self.assertEqual(make(wanted), reference)
            self.assertEqual(farm_sizes, [(4, 2)])
            self.assertEqual(native_jobs, [1])

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_colours_uvs_tangents_negative_scale_and_back_faces(self):
        doc, blob = C.rigged_figure.build()
        blob = bytearray(blob)
        p = doc["meshes"][1]["primitives"][0]
        attrs = p["attributes"]
        n = doc["accessors"][attrs["POSITION"]]["count"]
        doc["bufferViews"].append(dict(buffer=0, byteOffset=len(blob), byteStride=24, byteLength=24 * n))
        for name, component, size, offset, norm in (("COLOR_0", 5121, 4, 0, True), ("TANGENT", 5126, 4, 4, False),
                                                    ("TEXCOORD_0", 5123, 2, 20, True)):
            attrs[name] = len(doc["accessors"])
            doc["accessors"].append(dict(bufferView=len(doc["bufferViews"]) - 1, componentType=component,
                                         type=f"VEC{size}", byteOffset=offset, count=n, normalized=norm))
        blob += struct.pack("<4B4f2H", 255, 127, 63, 0, 1., 0., 0., -1., 1, 32000) * n
        doc["buffers"][0]["byteLength"] = len(blob)
        club = next(node for node in doc["nodes"] if node.get("mesh") == 1)
        club.update(scale=[-.5, 1., 2.])
        doc["scenes"][0]["nodes"] = [doc["nodes"].index(club)]
        ix = doc["accessors"][p["indices"]]
        start = doc["bufferViews"][ix["bufferView"]]["byteOffset"]
        for i in range(start, start + ix["count"] * 2, 6):
            blob[i:i + 4] = blob[i + 2:i + 4] + blob[i:i + 2]
        path = self.root / "colours.glb"
        F.write_glb(path, doc, blob)
        from cook import validate as V
        with mock.patch.object(V, "_lod0", wraps=V._lod0) as lod0:
            self.compare([(([str(path)], None), dict(guid=C.NEW, material=C.fakegame.MATERIAL), "colour")])
            # Python reference calls _lod0 once; compiled path computes faces_away in Rust and never falls back to _lod0.
            self.assertEqual(lod0.call_count, 1)

        # Double-sided model (back faces paired with front twins): Rust faces_away must match Python (0% away, no warning).
        twin_doc, twin_blob = C.rigged_figure.build()
        twin_blob = bytearray(twin_blob)
        tp = twin_doc["meshes"][1]["primitives"][0]
        tix = twin_doc["accessors"][tp["indices"]]
        tbv = twin_doc["bufferViews"][tix["bufferView"]]
        front_idx = bytes(twin_blob[tbv["byteOffset"]:tbv["byteOffset"] + tix["count"] * 2])
        back_idx = bytearray()
        for i in range(0, len(front_idx), 6):
            back_idx += front_idx[i:i + 2] + front_idx[i + 4:i + 6] + front_idx[i + 2:i + 4]
        both = front_idx + bytes(back_idx)
        twin_doc["bufferViews"].append(dict(buffer=0, byteOffset=len(twin_blob), byteLength=len(both)))
        twin_blob += both
        twin_doc["buffers"][0]["byteLength"] = len(twin_blob)
        tix.update(bufferView=len(twin_doc["bufferViews"]) - 1, byteOffset=0, count=tix["count"] * 2)
        tclub = next(node for node in twin_doc["nodes"] if node.get("mesh") == 1)
        twin_doc["scenes"][0]["nodes"] = [twin_doc["nodes"].index(tclub)]
        twin_path = self.root / "twins.glb"
        F.write_glb(twin_path, twin_doc, twin_blob)
        with mock.patch.object(V, "_lod0", wraps=V._lod0) as lod0:
            self.compare([(([str(twin_path)], None), dict(guid=C.NEW, material=C.fakegame.MATERIAL), "twins")])
            self.assertEqual(lod0.call_count, 1)

    @skipUnless(EXE, "set KILN_TEST_MODELS to kiln")
    def test_malformed_and_unsupported(self):
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=EXE):
            path = self.root / "bad.gltf"
            W.write_gltf(path, {"Hat": W.QUAD, "hat": W.QUAD})  # one shape twice: Python says which counts
            args = ([str(path)], None)
            opts = dict(guid=C.NEW, material=C.fakegame.MATERIAL, attach="j2", target=W.target_with())
            plan = [{"model": (args, opts, "one"), "blocks": None}]
            def run():
                return next(recipe._make_models(self.k, self.t, plan, 1, None, set()))[1]
            with mock.patch.object(steps, "_bound", wraps=steps._bound) as fallback:
                self.assertTrue(run()[2]["ok"])
                self.assertTrue(fallback.called)
            doc = json.loads(path.read_text())
            doc["meshes"][0]["primitives"][0].pop("targets")
            doc["accessors"][0]["count"] = 1
            path.write_text(json.dumps(doc))
            with mock.patch.dict(os.environ, KILN_COOK_MODELS=""), self.assertRaises(Exception) as slow:
                run()
            with self.assertRaises(type(slow.exception)) as fast:
                run()
            self.assertEqual(str(slow.exception), str(fast.exception))

    @skipUnless(os.name == "posix", "uses executable script fixtures")
    def test_broken_pipe_and_timeout_replay_in_order(self):
        from cook import native
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = self.cook(jobs=1)
        for i, (body, why) in enumerate((("exit 1", "exit code 1"), ("printf 'KMR3\\377\\377\\377\\177'", "no whole answer"), ("printf 'KMR2\\0\\0\\0\\0'", "no whole answer"),
                                         ("printf 'KMR3\\001'; exec sleep 60", "no answer in 0.3 seconds"),
                                         ("exec sleep 60", "no answer in 0.3 seconds"), ("exec cat /dev/zero", "no whole answer"))):
            exe = self.root / f"broken{i}"
            exe.write_text("#!/bin/sh\n" + body + "\n")
            exe.chmod(0o700)
            start = time.monotonic()
            with mock.patch.dict(os.environ, KILN_COOK_MODELS=str(exe)), mock.patch.object(native, "TIMEOUT", .3), \
                    mock.patch.object(native.pool, "_say") as say:
                self.assertEqual(self.cook(jobs=1), reference)
            (line,), _ = say.call_args
            self.assertEqual(say.call_count, 1, "one line, whatever the number of models")
            self.assertRegex(line, f"^modelcook: compiled model maker failed .*{why}.*: falling back to Python$")
            self.assertLess(time.monotonic() - start, 8)

    def test_no_spare_place_means_no_extra_worker(self):
        from cook import native, places
        # The cook already has a place. Another cook owns all the rest.
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = self.cook(jobs=1)
        sizes = []
        def decline(exe, batch, play):
            sizes.append(len(batch))
            return [None] * len(batch)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable), \
                mock.patch.object(places.Places, "take_more", return_value=[]), \
                mock.patch.object(native, "_exchange", side_effect=decline):
            self.assertEqual(self.cook(jobs=0), reference)
        self.assertEqual(sizes, [1] * M.MESHES)

    def test_malformed_body_logs_once_and_stops_the_helper(self):
        from cook import native
        with python_only():
            reference = self.cook(jobs=1)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable), \
                mock.patch.object(native, "_exchange", return_value=[b"short"]) as exchange, \
                mock.patch.object(native.pool, "_say") as say:
            self.assertEqual(self.cook(jobs=1), reference)
        self.assertEqual((exchange.call_count, say.call_count), (1, 1))
        self.assertIn("falling back to Python", say.call_args.args[0])

    def test_play_is_checked_each_batch_while_python_is_busy(self):
        from cook import native
        jobs = [(([str(W.write_gltf(self.root / f"m{i}.gltf", {}))], None), {}, i) for i in range(2)]
        batches = native.Batches(sys.executable, self.k, self.t, jobs, 2, {})
        batches.farm = mock.Mock(alive=1)
        batches.farm.places.is_play.side_effect = lambda force=False: force
        with mock.patch.object(native, "_exchange", return_value=[None]) as exchange:
            batches.take(0)
            batches.take(1)
        self.assertEqual([call.args[2] for call in exchange.call_args_list], [True, True])

    def test_failure_between_batches(self):
        from cook import native
        with python_only():
            reference = self.cook(jobs=1)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable), \
                mock.patch.object(native, "_exchange", side_effect=[[None], OSError("helper gone")]) as exchange, \
                mock.patch.object(native.pool, "_say") as say:
            self.assertEqual(self.cook(jobs=1), reference)
        self.assertEqual((exchange.call_count, say.call_count), (2, 1))

    def test_busy_meter_survives_batches_and_counts_the_waiting_cook(self):
        from cook import native, places
        sizes = []

        def decline(exe, batch, play):
            sizes.append(len(batch))
            return [None] * len(batch)

        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable, KILN_COOK_PLACES=str(self.root / "budget")), \
                mock.patch.object(places, "BusyMeter") as meter, mock.patch.object(places, "is_play", return_value=False), \
                mock.patch.object(native, "_exchange", side_effect=decline), \
                mock.patch.object(native.pool, "threads", return_value=16), \
                mock.patch.object(native.pool, "free_memory", return_value=8 << 30):
            meter.return_value.busy.return_value = True
            self.cook(jobs=0)
            self.assertEqual(sizes, [2, 1])
            meter.assert_called_once()

    def test_failed_batch_returns_its_places(self):
        from cook import native, places
        folder = self.root / "locks"
        def fail(exe, batch, play):
            with mock.patch.object(places, "default_folder", return_value=folder):
                other = places.Places(folder=folder, threads_fn=lambda: 6, free_memory_fn=lambda: 8 << 30)
                try:
                    self.assertLess(len(other.take_more(3)), 3)
                finally:
                    other.close()
            raise OSError("test")
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=sys.executable, KILN_COOK_PLACES=str(folder)), \
                mock.patch.object(native, "_exchange", side_effect=fail) as run, \
                mock.patch.object(native.pool, "threads", return_value=6), \
                mock.patch.object(native.pool, "free_memory", return_value=8 << 30):
            self.cook(jobs=0)
            self.assertEqual(run.call_count, 1)
            other = places.Places(folder=folder)
            try:
                self.assertEqual(len(other.take_more(3)), 3)
            finally:
                other.close()

    @skipUnless(os.name == "posix", "uses executable script fixtures")
    def test_killed_mid_batch_discards_even_the_first_reply(self):
        from cook import native
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=""):
            reference = self.cook(jobs=1)
        exe = self.root / "cutoff"
        exe.write_text(f"#!{sys.executable}\n" + """
import hashlib, os, signal, struct, sys
data = sys.stdin.buffer.read()
count, = struct.unpack_from('<I', data, 4)
out = sys.stdout.buffer
out.write(b'KMR3' + struct.pack('<I', 1) + hashlib.sha256(b'x').digest() + b'x')
out.flush()
if count > 1:
    out.write(struct.pack('<I', 1024) + b'partial')
    out.flush()
os.kill(os.getpid(), signal.SIGKILL)
""")
        exe.chmod(0o700)
        with mock.patch.dict(os.environ, KILN_COOK_MODELS=str(exe)), \
                mock.patch.object(native.places.Places, "cap", return_value=3), \
                mock.patch.object(native.places.Places, "take_more", return_value=[-1, -2]), \
                mock.patch.object(native.Request, "unpack") as unpack:
            self.assertEqual(self.cook(jobs=3), reference)
            unpack.assert_not_called()
