# SPDX-License-Identifier: MIT
"""Per-model cook cache (cook/cache.py): unchanged models are not cooked again when another model or clip changes,
with byte-identical files, assets.json and cook-report.json compared to a full uncached cook. Made-up game
(tests/fakegame.py).

    python3 -m unittest discover -s tools/modelcook/tests -p test_model_cache.py -v
"""
import copy
import inspect
import json
import os
import shutil
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path
from unittest import mock

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parent))

import fakegame as F  # noqa: E402
from cook import cache, pool, recipe as R  # noqa: E402
from kfc.archive import Kfc, ResourceKey  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.blobwrite import Encoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402
from test_mesh_once import CUBES, GOLEM, GUIDS, MODELS, STEPS, SWORD, Base, golem, look, snapshot  # noqa: E402


def _write_external_gltf(path, offset=0.0):
    """A minimal .gltf whose vertex/index buffers live in a separate .bin file beside it."""
    path = Path(path)
    bin_name = path.stem + ".bin"
    pos = struct.pack("<9f", offset, 0.0, 0.0, offset + 1.0, 0.0, 0.0, offset, 1.0, 0.0)
    nrm = struct.pack("<9f", 0.0, 0.0, 1.0, 0.0, 0.0, 1.0, 0.0, 0.0, 1.0)
    uv = struct.pack("<6f", 0.0, 0.0, 1.0, 0.0, 0.0, 1.0)
    idx = struct.pack("<3H", 0, 1, 2) + b"\0\0"
    raw = pos + nrm + uv + idx
    (path.parent / bin_name).write_bytes(raw)
    doc = {
        "asset": {"version": "2.0"},
        "scene": 0,
        "scenes": [{"nodes": [0]}],
        "nodes": [{"mesh": 0}],
        "materials": [{"name": "blade"}],
        "meshes": [{"primitives": [{"attributes": {"POSITION": 0, "NORMAL": 1, "TEXCOORD_0": 2}, "indices": 3, "material": 0}]}],
        "buffers": [{"uri": bin_name, "byteLength": len(raw)}],
        "bufferViews": [
            {"buffer": 0, "byteOffset": 0, "byteLength": 36},
            {"buffer": 0, "byteOffset": 36, "byteLength": 36},
            {"buffer": 0, "byteOffset": 72, "byteLength": 24},
            {"buffer": 0, "byteOffset": 96, "byteLength": 6},
        ],
        "accessors": [
            {"bufferView": 0, "componentType": 5126, "count": 3, "type": "VEC3", "min": [offset, 0, 0], "max": [offset + 1, 1, 0]},
            {"bufferView": 1, "componentType": 5126, "count": 3, "type": "VEC3"},
            {"bufferView": 2, "componentType": 5126, "count": 3, "type": "VEC2"},
            {"bufferView": 3, "componentType": 5123, "count": 3, "type": "SCALAR"},
        ],
    }
    path.write_text(json.dumps(doc))
    return path.parent / bin_name


def _write_shifted_golem(path, shift_y=0.05):
    """A golem.glb whose skeleton root sits higher, changing every skinned binding on it."""
    import make_golem
    make_golem.write(path)
    raw = Path(path).read_bytes()
    jlen = struct.unpack_from("<I", raw, 12)[0]
    blen = struct.unpack_from("<I", raw, 20 + jlen)[0]
    doc = json.loads(raw[20:20 + jlen].decode())
    bin_chunk = raw[28 + jlen:28 + jlen + blen]
    for node in doc["nodes"]:
        if node.get("name") == "root":
            t = list(node.get("translation", [0.0, 0.0, 0.0]))
            t[1] += shift_y
            node["translation"] = t
            break
    js = json.dumps(doc).encode()
    js += b" " * ((4 - len(js) % 4) % 4)
    out = struct.pack("<III", 0x46546C67, 2, 12 + 8 + len(js) + 8 + len(bin_chunk))
    out += struct.pack("<II", len(js), 0x4E4F534A) + js + struct.pack("<II", len(bin_chunk), 0x004E4942) + bin_chunk
    Path(path).write_bytes(out)


class ModelCacheTests(Base):
    def setUp(self):
        self.cache_tmp = tempfile.TemporaryDirectory()
        self.cache_dir = Path(self.cache_tmp.name) / "model-cache"

    def tearDown(self):
        self.cache_tmp.cleanup()

    def cook_at(self, r, mod, *, game=None, types=None, cache_dir=False, jobs=1, exe_sha256=None, say=None):
        rep = R.run(r, game or self.k, types or self.t, exe_sha256=exe_sha256, update_manifest=True, jobs=jobs, say=say, cache=cache_dir)
        self.assertTrue(rep["ok"], json.dumps(rep, indent=1)[:3000])
        return rep, snapshot(mod)

    def count_models(self):
        cooked = []
        real = R.S.model

        def spy(*a, **kw):
            cooked.append(kw.get("stem") or kw.get("name"))
            return real(*a, **kw)

        return mock.patch.object(R.S, "model", side_effect=spy), cooked

    def test_windows_source_check_compares_the_same_timestamps(self):
        path = Path(self.cache_tmp.name) / "source.gltf"
        buffer = _write_external_gltf(path)
        memo = cache.RU.Shared()
        self.assertIsNotNone(cache._gltf_fingerprint(path, memo))
        # On Windows a path stat can give the creation time where fstat gave the change time.
        stat = type(path).stat

        def created(p):
            st = stat(p)
            return mock.Mock(wraps=st, st_dev=st.st_dev, st_ino=st.st_ino, st_size=st.st_size,
                             st_mtime_ns=st.st_mtime_ns, st_ctime_ns=st.st_ctime_ns - 100)

        with mock.patch.object(os, "name", "nt"), mock.patch.object(type(path), "stat", created):
            self.assertTrue(cache.sources_unchanged([path], memo))
            buffer.write_bytes(b"changed")
            self.assertFalse(cache.sources_unchanged([path], memo))
            buffer.unlink()
            self.assertFalse(cache.sources_unchanged([path], memo))

    def test_unchanged_models_skip_cooking_when_one_model_or_clip_changes(self):
        # Baseline full cook without cache
        r, mod = self.mod(STEPS)
        rep_full, snap_full = self.cook_at(r, mod, cache_dir=False)

        # Cold cook populates the cache and produces identical bytes
        r, mod = self.mod(STEPS)
        patch, cooked = self.count_models()
        with patch:
            rep_cold, snap_cold = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), MODELS)
        self.assertEqual(rep_cold, rep_full)
        self.assertEqual(snap_cold, snap_full)

        # Emptying assets/cooked (as launcher clean cook does) and changing ONE model cooks ONLY that model
        shutil.rmtree(mod / "assets/cooked")
        F.cube_sword.write(r.parent / CUBES, "tower")
        patch, cooked = self.count_models()
        with patch:
            rep_inc, snap_inc = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["d"])

        # Compare byte-for-byte with a clean full cook of the same modified mod
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        rep_ref, snap_ref = self.cook_at(r, mod, cache_dir=False)
        self.assertEqual(rep_inc, rep_ref)
        self.assertEqual(snap_inc, snap_ref)

        # Changing a clip step in cook.json changes recipe_sha256 while cooking ZERO models
        shutil.rmtree(mod / "assets/cooked")
        doc = json.loads(r.read_text())
        doc["steps"].append({"tool": "animcook", "op": "clips", "skeleton": "golem", "gltf": GOLEM,
                             "clips": {"idle": {"animation": "Idle", "loop": True}}})
        r.write_text(json.dumps(doc, indent=1))
        patch, cooked = self.count_models()
        with patch:
            rep_clip, snap_clip = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, [])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        rep_clip_ref, snap_clip_ref = self.cook_at(r, mod, cache_dir=False)
        self.assertEqual(rep_clip, rep_clip_ref)
        self.assertEqual(snap_clip, snap_clip_ref)

    def test_cache_works_with_parallel_helpers_and_skips_pool_when_all_hit(self):
        r, mod = self.mod(STEPS)
        said_cold = []
        rep_cold, snap_cold = self.cook_at(r, mod, cache_dir=self.cache_dir, jobs=3, say=said_cold.append)
        self.assertEqual(said_cold, [f"modelcook: model {n} of {MODELS}" for n in range(1, MODELS + 1)])

        # All hits: pool.start_models is never called, progress and output bytes stay identical
        shutil.rmtree(mod / "assets/cooked")
        said_hit = []
        with mock.patch.object(pool, "start_models", side_effect=AssertionError("pool must not start on all hits")):
            rep_hit, snap_hit = self.cook_at(r, mod, cache_dir=self.cache_dir, jobs=3, say=said_hit.append)
        self.assertEqual((rep_hit, snap_hit, said_hit), (rep_cold, snap_cold, said_cold))

        # 1 miss + 5 hits with jobs=3: miss runs in helper, result matches uncached jobs=1 byte-for-byte
        shutil.rmtree(mod / "assets/cooked")
        F.cube_sword.write(r.parent / CUBES, "tower")
        with mock.patch.object(R.S, "model", side_effect=AssertionError("miss should run in helper")):
            rep_mix, snap_mix = self.cook_at(r, mod, cache_dir=self.cache_dir, jobs=3)
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        rep_ref, snap_ref = self.cook_at(r, mod, cache_dir=False, jobs=1)
        self.assertEqual((rep_mix, snap_mix), (rep_ref, snap_ref))

    def test_every_dependency_invalidates_only_affected_models(self):
        # 1. Source glTF bytes: editing SWORD invalidates only a, b, c (d, g1, g2 stay cached)
        r, mod = self.mod(STEPS)
        self.cook_at(r, mod, cache_dir=self.cache_dir)
        shutil.rmtree(mod / "assets/cooked")
        F.cube_sword.write(r.parent / SWORD, "cubes")
        patch, cooked = self.count_models()
        with patch:
            rep_sw, snap_sw = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["a", "b", "c"])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep_sw, snap_sw), self.cook_at(r, mod, cache_dir=False))

        # 2. MaterialBlock edit: editing 'steel' invalidates only b and g2; adding an unrelated block invalidates 0
        shutil.rmtree(mod / "assets/cooked")
        blocks = json.loads((mod / "blocks/m.json").read_text())
        blocks["materials"]["copper"] = {}
        (mod / "blocks/m.json").write_text(json.dumps(blocks))
        patch, cooked = self.count_models()
        with patch:
            self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, [])

        shutil.rmtree(mod / "assets/cooked")
        blocks["materials"]["steel"] = {"kind": "cloth"}
        (mod / "blocks/m.json").write_text(json.dumps(blocks))
        patch, cooked = self.count_models()
        with patch:
            rep_mat, snap_mat = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["b", "g2"])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep_mat, snap_mat), self.cook_at(r, mod, cache_dir=False))

        # 3. Step option change (globalScale, bounds, pixelSizes, name) invalidates only that step
        shutil.rmtree(mod / "assets/cooked")
        doc = json.loads(r.read_text())
        doc["steps"][5]["bounds"] = {"min": [-2, -2, -2], "max": [2, 2, 2]}
        r.write_text(json.dumps(doc, indent=1))
        patch, cooked = self.count_models()
        with patch:
            rep_opt, snap_opt = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["d"])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep_opt, snap_opt), self.cook_at(r, mod, cache_dir=False))

        # 4. Shared skeleton change alone (g1/g2 mesh glTF unchanged) invalidates only skinned steps on that skeleton (g1, g2)
        skel_file = r.parent / "src/skel.glb"
        shutil.copy2(r.parent / GOLEM, skel_file)
        doc = json.loads(r.read_text())
        for st in doc["steps"]:
            if st.get("op") == "skeleton":
                st["gltf"] = "src/skel.glb"
        r.write_text(json.dumps(doc, indent=1))
        shutil.rmtree(mod / "assets/cooked")
        self.cook_at(r, mod, cache_dir=self.cache_dir)

        shutil.rmtree(mod / "assets/cooked")
        _write_shifted_golem(skel_file, shift_y=0.05)
        patch, cooked = self.count_models()
        with patch:
            rep_sk, snap_sk = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["g1", "g2"])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep_sk, snap_sk), self.cook_at(r, mod, cache_dir=False))

        # 5. Tool version change invalidates all models
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch, mock.patch.object(cache, "tool_fingerprint", return_value="other-tool-version"):
            self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), MODELS)

    def test_external_bin_buffer_tracked_in_key_and_report_sources(self):
        steps = [look("ext", gltf="src/ext.gltf")]
        r, mod = self.mod(steps)
        ext_bin = _write_external_gltf(r.parent / "src/ext.gltf", offset=0.0)
        rep1, snap1 = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertIn("src/ext.bin", rep1["sources"])

        # Cache hit preserves src/ext.bin in cook-report.json["sources"]
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep2, snap2 = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, [])
        self.assertEqual((rep2, snap2), (rep1, snap1))

        # Changing only external .bin invalidates the cached model
        shutil.rmtree(mod / "assets/cooked")
        _write_external_gltf(r.parent / "src/ext.gltf", offset=0.5)
        self.assertTrue(ext_bin.is_file())
        patch, cooked = self.count_models()
        with patch:
            rep3, snap3 = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(cooked, ["ext"])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep3, snap3), self.cook_at(r, mod, cache_dir=False))

    def test_game_build_changes_invalidate_models_before_reuse(self):
        r, mod = self.mod(STEPS)
        self.cook_at(r, mod, cache_dir=self.cache_dir, exe_sha256="exe-build-1")

        # A different executable is a different build even if the layouts match.
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep_same, snap_same = self.cook_at(r, mod, cache_dir=self.cache_dir, exe_sha256="exe-build-2")
        self.assertEqual(len(cooked), MODELS)
        self.assertEqual(rep_same["game"]["exe_sha256"], "exe-build-2")
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep_same, snap_same), self.cook_at(r, mod, cache_dir=False, exe_sha256="exe-build-2"))

        # The archive can also change independently of the executable.
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch, mock.patch.object(self.k, "version", "new archive"):
            self.cook_at(r, mod, cache_dir=self.cache_dir, exe_sha256="exe-build-2")
        self.assertEqual(len(cooked), MODELS)

        # TypeDb layout change inside RenderModel closure invalidates all models
        shutil.rmtree(mod / "assets/cooked")
        self.cook_at(r, mod, cache_dir=self.cache_dir)
        shutil.rmtree(mod / "assets/cooked")
        mut_dump = copy.deepcopy(self.t.dump)
        for rec in mut_dump["types"]:
            if rec["name"] == "keen::RenderModel":
                rec["layout"] = rec["layout"] ^ 1
                break
        mut_t = TypeDb(mut_dump)
        # Keep kfc bundle layout aligned so recipe input check passes
        mut_k = F.build(Path(self.cache_tmp.name) / "client-mut-t", "client", mut_t, kiln_out=Path(self.cache_tmp.name) / "out-t")
        try:
            patch, cooked = self.count_models()
            with patch:
                self.cook_at(r, mod, game=mut_k, types=mut_t, cache_dir=self.cache_dir)
            self.assertEqual(len(cooked), MODELS)
        finally:
            mut_k.close()

        # Game base model change invalidates only models using that base (a, b, c, d), NOT g1, g2 (base=None)
        r, mod = self.mod(STEPS)
        self.cook_at(r, mod, cache_dir=self.cache_dir)
        k2 = F.build(Path(self.cache_tmp.name) / "client-base2", "client", self.t, kiln_out=Path(self.cache_tmp.name) / "out-b2")
        try:
            th_rm = self.t.get("keen::RenderModel")["hash"]
            base_key = ResourceKey(F.BASE_MODEL, th_rm, 0)
            dec = Decoder(self.t)
            base_desc = dec.decode(th_rm, k2.read(base_key))
            base_desc["debugName"] = "Updated_Base_Sword"
            patched_base = Encoder(self.t).encode(th_rm, base_desc)
            orig_read = k2.read

            def read_patched(key):
                return patched_base if key == base_key else orig_read(key)

            shutil.rmtree(mod / "assets/cooked")
            patch, cooked = self.count_models()
            with patch, mock.patch.object(k2, "read", side_effect=read_patched):
                rep_b2, snap_b2 = self.cook_at(r, mod, game=k2, cache_dir=self.cache_dir)
            self.assertEqual(cooked, ["a", "b", "c", "d"])
            shutil.rmtree(mod / "assets/cooked")
            (mod / "assets/assets.json").unlink(missing_ok=True)
            with mock.patch.object(k2, "read", side_effect=read_patched):
                self.assertEqual((rep_b2, snap_b2), self.cook_at(r, mod, game=k2, cache_dir=False))
        finally:
            k2.close()

    def test_corrupt_or_half_written_cache_entry_is_never_used(self):
        r, mod = self.mod(STEPS)
        rep_ref, snap_ref = self.cook_at(r, mod, cache_dir=self.cache_dir)
        model_files = sorted((self.cache_dir / "models").rglob("*.json"))
        blob_files = sorted((self.cache_dir / "blobs").rglob("*"))
        blob_files = [f for f in blob_files if f.is_file()]
        self.assertEqual(len(model_files), MODELS)
        self.assertTrue(blob_files)

        # (a) Half-written / truncated model JSON
        target_json = model_files[0]
        raw_json = target_json.read_bytes()
        target_json.write_bytes(raw_json[: len(raw_json) // 2])
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep, snap = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), 1)
        self.assertEqual((rep, snap), (rep_ref, snap_ref))

        # (b) Bad format / mismatched key in model JSON
        doc = json.loads(target_json.read_text())
        doc["format"] = 999
        target_json.write_text(json.dumps(doc))
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep, snap = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), 1)
        self.assertEqual((rep, snap), (rep_ref, snap_ref))

        # A damaged file mapping still parses, and every individual blob would pass its check.
        doc = json.loads(target_json.read_text())
        doc["files"][0]["rel"] = "cooked/wrong.bin"
        target_json.write_text(json.dumps(doc))
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            self.assertEqual(self.cook_at(r, mod, cache_dir=self.cache_dir), (rep_ref, snap_ref))
        self.assertEqual(len(cooked), 1)

        # (c) Missing blob file
        entry_doc = json.loads(target_json.read_text())
        blob_sha = entry_doc["files"][0]["sha256"]
        blob_path = self.cache_dir / "blobs" / blob_sha[:2] / blob_sha
        blob_path.unlink()
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep, snap = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertGreaterEqual(len(cooked), 1)
        self.assertEqual((rep, snap), (rep_ref, snap_ref))

        # (d) Single-bit flip in blob (same size, wrong SHA-256) -> rejected and self-healed
        orig_blob = blob_path.read_bytes()
        flipped = bytearray(orig_blob)
        flipped[0] ^= 0x01
        blob_path.write_bytes(bytes(flipped))
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            rep, snap = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertGreaterEqual(len(cooked), 1)
        self.assertEqual((rep, snap), (rep_ref, snap_ref))
        self.assertEqual(blob_path.read_bytes(), orig_blob, "corrupt blob replaced with valid bytes")

        # (e) Symlink in place of a cached entry is never followed
        if os.name != "nt":
            outside = Path(self.cache_tmp.name) / "outside.json"
            outside.write_bytes(raw_json)
            target_json.unlink()
            target_json.symlink_to(outside)
            shutil.rmtree(mod / "assets/cooked")
            patch, cooked = self.count_models()
            with patch:
                rep, snap = self.cook_at(r, mod, cache_dir=self.cache_dir)
            self.assertEqual(len(cooked), 1)
            self.assertEqual((rep, snap), (rep_ref, snap_ref))

    def test_failed_step_is_never_cached(self):
        bad_mat = "99999999-0000-4000-8000-000000000099"
        r, mod = self.mod([look("bad", material=bad_mat)])
        for _ in range(2):
            with self.assertRaises(R.S.StepError):
                R.run(r, self.k, self.t, update_manifest=True, cache=self.cache_dir)
        self.assertFalse(list(self.cache_dir.rglob("*.json")) if self.cache_dir.exists() else [])

        # Validation failure (ok=False) is never cached either
        r, mod = self.mod([look("a")])
        real_validate = R.S.validate

        def broken(*a, **kw):
            out = real_validate(*a, **kw)
            out["ok"] = False
            return out

        with mock.patch.object(R.S, "validate", side_effect=broken):
            rep = R.run(r, self.k, self.t, update_manifest=True, cache=self.cache_dir)
        self.assertFalse(rep["ok"])
        self.assertFalse(list((self.cache_dir / "models").rglob("*.json")) if (self.cache_dir / "models").exists() else [])

    def test_cache_prunes_oldest_entries_above_cap(self):
        mc = cache.ModelCache(self.cache_dir, max_bytes=1)
        r, mod = self.mod(STEPS)
        self.cook_at(r, mod, cache_dir=mc)
        models = sorted((self.cache_dir / "models").rglob("*.json"))
        self.assertEqual(len(models), MODELS)
        # Fresh entries (<60s) stay untouched under concurrent-safe pruning
        mc.prune()
        self.assertEqual(len(list((self.cache_dir / "models").rglob("*.json"))), MODELS)
        # Backdate entries > 120s so prune evicts them and their unreferenced blobs
        old = 1_600_000_000
        for p in self.cache_dir.rglob("*"):
            if p.is_file():
                os.utime(p, (old, old))
        mc.prune()
        self.assertEqual(list((self.cache_dir / "models").rglob("*.json")), [])
        self.assertEqual([f for f in (self.cache_dir / "blobs").rglob("*") if f.is_file()], [])

    def test_prune_touches_only_files_the_cache_named_itself(self):
        # KILN_MODEL_CACHE may name a folder with somebody's own "models" and "blobs" in it
        own = [self.cache_dir / rel for rel in ("models/sword/sword.json", "models/sword/notes.tmp", "models/ab/sword.json",
                                                "models/ab/notes.tmp", "blobs/ab/notes.tmp", "blobs/sword/" + "a" * 64)]
        stale = [self.cache_dir / rel for rel in ("models/ab/.0123456789ab.tmp", "blobs/ab/.0123456789ab.tmp",
                                                  "models/ab/" + "b" * 64 + ".json", "blobs/ab/" + "a" * 64)]
        old = 1_600_000_000
        for p in own + stale:
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text("{}")
            os.utime(p, (old, old))
        cache.ModelCache(self.cache_dir, max_bytes=1).prune()
        self.assertEqual([str(p) for p in own if not p.is_file()], [])
        self.assertEqual([str(p) for p in stale if p.exists()], [])

    def test_steps_model_parameters_are_all_accounted_for(self):
        given = set(inspect.signature(R.S.model).parameters)
        self.assertEqual(given, cache.MODEL_PARAMS,
                         "a new input of steps.model: add it to cook/cache.py key() and MODEL_PARAMS")

    def test_cli_uses_cache_and_can_disable_it(self):
        r, mod = self.mod(STEPS)
        exe = self.root / "client" / "enshrouded.exe"
        base_args = [sys.executable, "-I", str(HERE.parent / "modelcook.py"), "--game", str(self.root / "client"),
                     "--exe", str(exe), "recipe", str(r), "--no-dispatch", "--update-manifest"]
        env = dict(os.environ, KILN_OUT=str(self.root / "out"), KILN_MODEL_CACHE=str(self.cache_dir))

        p1 = subprocess.run(base_args, capture_output=True, text=True, env=env, timeout=300)
        self.assertEqual(p1.returncode, 0, p1.stdout + p1.stderr)
        snap1 = snapshot(mod)
        self.assertEqual(len(list((self.cache_dir / "models").rglob("*.json"))), MODELS)

        # Second run with empty assets/cooked hits cache and matches --no-cache byte-for-byte
        shutil.rmtree(mod / "assets/cooked")
        p2 = subprocess.run(base_args, capture_output=True, text=True, env=env, timeout=300)
        self.assertEqual(p2.returncode, 0, p2.stdout + p2.stderr)
        self.assertEqual(snapshot(mod), snap1)

        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        disabled_cache = Path(self.cache_tmp.name) / "disabled-cache"
        p3 = subprocess.run(base_args + ["--no-cache"], capture_output=True, text=True,
                            env=dict(env, KILN_MODEL_CACHE=str(disabled_cache)), timeout=300)
        self.assertEqual(p3.returncode, 0, p3.stdout + p3.stderr)
        self.assertEqual(snapshot(mod), snap1)
        self.assertFalse(disabled_cache.exists())
        # Mod authors see when cached models were reused, and never on cold or --no-cache runs.
        self.assertNotIn("from cache", p1.stdout)
        self.assertIn(f"modelcook: {MODELS} of {MODELS} model(s) from cache", p2.stdout)
        self.assertNotIn("from cache", p3.stdout)

    def test_rva_shift_still_hits_cache(self):
        """Relocating types in the same build leaves the layouts unchanged."""
        r, mod = self.mod(STEPS)
        self.cook_at(r, mod, cache_dir=self.cache_dir)
        mut_dump = copy.deepcopy(self.t.dump)
        for rec in mut_dump["types"]:
            if "rva" in rec:
                rec["rva"] = rec["rva"] + 0x1000
        mut_t = TypeDb(mut_dump)
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch:
            self.cook_at(r, mod, types=mut_t, cache_dir=self.cache_dir)
        self.assertEqual(cooked, [], "shifting only type RVAs must not invalidate cached models")

    def test_kiln_version_and_platform_invalidate_cache(self):
        r, mod = self.mod(STEPS)
        with mock.patch.dict(os.environ, KILN_COOK_VERSION="0.2.0-dev.32"):
            self.cook_at(r, mod, cache_dir=self.cache_dir)
        shutil.rmtree(mod / "assets/cooked")
        patch, cooked = self.count_models()
        with patch, mock.patch.dict(os.environ, KILN_COOK_VERSION="0.2.0-dev.33"):
            self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), MODELS, "different KILN_COOK_VERSION must invalidate cache")

        shutil.rmtree(mod / "assets/cooked")
        other_plat = "win32" if sys.platform != "win32" else "linux"
        patch, cooked = self.count_models()
        with patch, mock.patch.dict(os.environ, KILN_COOK_VERSION="0.2.0-dev.33"), mock.patch.object(cache.sys, "platform", other_plat):
            self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual(len(cooked), MODELS, "different platform must invalidate cache")

    def test_default_dir_handles_windows_and_linux_edge_cases(self):
        clean_env = {k: v for k, v in os.environ.items() if k not in ("KILN_MODEL_CACHE", "KILN_DATA_DIR", "KILN_OUT", "XDG_CACHE_HOME", "LOCALAPPDATA")}
        # Linux: relative XDG_CACHE_HOME must be ignored per XDG spec; absolute XDG_CACHE_HOME is honored.
        with mock.patch.dict(os.environ, {**clean_env, "XDG_CACHE_HOME": "relative/cache"}, clear=True), \
             mock.patch.object(cache.sys, "platform", "linux"):
            self.assertEqual(cache.default_dir(), Path.home() / ".cache" / "kiln" / "model-cache")
        abs_xdg = str(Path(self.cache_tmp.name) / "xdg-cache")
        with mock.patch.dict(os.environ, {**clean_env, "XDG_CACHE_HOME": abs_xdg}, clear=True), \
             mock.patch.object(cache.sys, "platform", "linux"):
            self.assertEqual(cache.default_dir(), Path(abs_xdg) / "kiln" / "model-cache")
        # Windows: whitespace-only LOCALAPPDATA must fall back to ~/AppData/Local; non-empty LOCALAPPDATA is honored.
        with mock.patch.dict(os.environ, {**clean_env, "LOCALAPPDATA": "   "}, clear=True), \
             mock.patch.object(cache.sys, "platform", "win32"):
            self.assertEqual(cache.default_dir(), Path.home() / "AppData" / "Local" / "Kiln" / "model-cache")
        win_local = str(Path(self.cache_tmp.name) / "win-local")
        with mock.patch.dict(os.environ, {**clean_env, "LOCALAPPDATA": f"  {win_local}  "}, clear=True), \
             mock.patch.object(cache.sys, "platform", "win32"):
            self.assertEqual(cache.default_dir(), Path(win_local) / "Kiln" / "model-cache")
        # Explicit disable via KILN_MODEL_CACHE=0.
        with mock.patch.dict(os.environ, {**clean_env, "KILN_MODEL_CACHE": "0"}, clear=True):
            self.assertIsNone(cache.default_dir())

    def test_put_refreshes_reused_blob_mtime_against_concurrent_prune(self):
        mc = cache.ModelCache(self.cache_dir, max_bytes=1024 << 20)
        blob = b"shared-blob-bytes"
        k1 = "1" * 64
        k2 = "2" * 64
        self.assertTrue(mc.put(k1, {"cooked/a.bin": blob}, [], {"ok": True}, []))
        sha = cache.hashlib.sha256(blob).hexdigest()
        bpath = self.cache_dir / "blobs" / sha[:2] / sha
        old = 1_600_000_000
        os.utime(bpath, (old, old))
        # Remove k1's model JSON so blob is unreferenced and old; then put k2 reusing the same blob.
        (self.cache_dir / "models" / k1[:2] / f"{k1}.json").unlink()
        self.assertTrue(mc.put(k2, {"cooked/a.bin": blob}, [], {"ok": True}, []))
        self.assertGreater(bpath.stat().st_mtime, old, "reused blob mtime must be refreshed")
        # Even if k2's JSON were momentarily absent, blob is fresh so prune must not delete it.
        (self.cache_dir / "models" / k2[:2] / f"{k2}.json").unlink()
        mc.prune()
        self.assertTrue(bpath.is_file(), "fresh reused blob must survive concurrent prune")

    def test_full_disk_falls_back_cleanly_and_still_prunes(self):
        import errno
        r, mod = self.mod(STEPS)
        mc = cache.ModelCache(self.cache_dir, max_bytes=1024 << 20)
        prune_calls = []
        real_prune = mc.prune

        def spy_prune(*a, **kw):
            prune_calls.append(1)
            return real_prune(*a, **kw)

        with mock.patch.object(cache, "_write_atomic", side_effect=OSError(errno.ENOSPC, "No space left on device")), \
             mock.patch.object(mc, "prune", side_effect=spy_prune):
            rep, snap = self.cook_at(r, mod, cache_dir=mc)
        self.assertTrue(rep["ok"])
        self.assertTrue(prune_calls, "prune must still run when put fails on a full disk")
        self.assertFalse(list(self.cache_dir.rglob("*.tmp")) if self.cache_dir.exists() else [])
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        self.assertEqual((rep, snap), self.cook_at(r, mod, cache_dir=False))

    def test_two_concurrent_cooks_share_cache_safely(self):
        r, mod = self.mod(STEPS)
        # two mods: one folder would only show two cooks replacing the same files, which Windows refuses
        mod1, mod2 = (Path(shutil.copytree(mod, self.root / name / "mod")) for name in ("first", "second"))
        r1, r2 = (m / r.relative_to(mod) for m in (mod1, mod2))
        exe = self.root / "client" / "enshrouded.exe"
        env = dict(os.environ, KILN_OUT=str(self.root / "out"), KILN_MODEL_CACHE=str(self.cache_dir))
        cmd = lambda rec: [sys.executable, "-I", str(HERE.parent / "modelcook.py"), "--game", str(self.root / "client"),
                           "--exe", str(exe), "recipe", str(rec), "--no-dispatch", "--update-manifest"]
        p1 = subprocess.Popen(cmd(r1), stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)
        p2 = subprocess.Popen(cmd(r2), stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, env=env)
        o1, e1 = p1.communicate(timeout=300)
        o2, e2 = p2.communicate(timeout=300)
        self.assertEqual(p1.returncode, 0, o1 + e1)
        self.assertEqual(p2.returncode, 0, o2 + e2)
        self.assertEqual(snapshot(mod1), snapshot(mod2))
        self.assertFalse(list(self.cache_dir.rglob("*.tmp")))

    def test_shared_blob_read_and_written_once_across_looks(self):
        r, mod = self.mod(STEPS)
        rep_ref, snap_ref = self.cook_at(r, mod, cache_dir=False)

        # Cold cook: shared mesh blobs are written and verified once across looks that share them.
        shutil.rmtree(mod / "assets/cooked")
        (mod / "assets/assets.json").unlink(missing_ok=True)
        blob_reads_cold = []
        real_read = cache._read_file_strict

        def spy_read(path):
            if Path(path).parent.parent.name == "blobs":
                blob_reads_cold.append(Path(path).name)
            return real_read(path)

        with mock.patch.object(cache, "_read_file_strict", side_effect=spy_read):
            rep_cold, snap_cold = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual((rep_cold, snap_cold), (rep_ref, snap_ref))
        # Every unique blob was checked at most once on cold put (never re-read for subsequent looks of the same mesh).
        self.assertEqual(len(blob_reads_cold), len(set(blob_reads_cold)))

        # Warm cook (all hits): each unique cached blob is read from disk once and shared across looks.
        shutil.rmtree(mod / "assets/cooked")
        blob_reads_warm = []

        def spy_read_warm(path):
            if Path(path).parent.parent.name == "blobs":
                blob_reads_warm.append(Path(path).name)
            return real_read(path)

        with mock.patch.object(cache, "_read_file_strict", side_effect=spy_read_warm):
            rep_warm, snap_warm = self.cook_at(r, mod, cache_dir=self.cache_dir)
        self.assertEqual((rep_warm, snap_warm), (rep_ref, snap_ref))
        self.assertTrue(blob_reads_warm)
        self.assertEqual(len(blob_reads_warm), len(set(blob_reads_warm)))


if __name__ == "__main__":
    unittest.main()
