# SPDX-License-Identifier: MIT
"""Looks that wear one model file in different ways, cooked by Python alone and with the compiled helper: the same files, byte for byte.

    KILN_TEST_MODELS=<kiln> python3 -m unittest discover -s tools/modelcook/tests -p test_compiled_looks.py
"""
import json
import random
import sys
import unittest
from pathlib import Path
from unittest import mock, skipUnless

sys.path.insert(0, str(Path(__file__).resolve().parent))

import test_compiled_models as CM  # noqa: E402
import test_two_looks as TL  # noqa: E402
from cook import native, pool  # noqa: E402


class Memory(unittest.TestCase):
    def test_a_shared_mesh_still_costs_one_model_per_look(self):
        job = ((["hat"], None), {}, "hat")
        more = ((["hat", "far"], None), {}, "hat-with-level")

        def batch(jobs):
            return native.Batches("", None, None, jobs, 2, {"hat": 1, "far": 20 << 20})

        many = batch([job] * 60)
        self.assertEqual(len(many.todo), 1)
        self.assertGreater(many.each, batch([job]).each)
        self.assertGreaterEqual(batch([job, more]).each, (100 << 20) + pool.PER_BYTE * (1 + (20 << 20)))


@skipUnless(CM.EXE, "KILN_TEST_MODELS names no built kiln")
class CompiledLooks(TL.Base):
    def test_the_same_files(self):
        levels = {"lods": ["models/hat1.gltf"], "pixelSizes": [0, 0.01]}
        looks = TL.cosmetics(a=TL.look("red"), b=TL.look("blue"), c=TL.look("red", **levels), d=TL.look("blue", **levels), e=TL.look(), f={"model": TL.HAT, **levels})
        made = []
        for name, only in (("python", CM.python_only), ("compiled", CM.compiled_only)):
            root = self.mod(name, looks)
            with only():
                report = self.cook(root)
            made.append(TL.files(root))
            self.assertEqual(len(self.own_list(root)), 4, json.dumps(report.get("warnings")))
        self.assertEqual(sorted(made[0]), sorted(made[1]))
        for f, data in made[0].items():
            self.assertEqual(data, made[1][f], f)

    def test_sixty_colours_share_one_compiled_mesh_and_cache_every_model(self):
        rnd = random.Random(627)
        colours = {f"c{i}": {"kind": "metal"} for i in range(60)}
        looks = TL.cosmetics(**{c: TL.look(c) for c in colours})
        with mock.patch.dict(TL.MATERIALS, colours):
            root = self.mod("colours", looks)
        TL.TW.write_gltf(root / TL.HAT, {"Female": [(0, rnd.random() / 10, 0) for _ in TL.TW.QUAD]})
        with CM.python_only():
            self.cook(root)
        reference = TL.files(root)
        self.assertEqual(len(self.own_list(root)), 59)
        self.assertEqual(sum(f.endswith(".blob") for f in reference), 1)
        cache = TL.recipe.CA.resolve(root.parent / "model-cache")
        with CM.compiled_only(), mock.patch.object(native, "_exchange", wraps=native._exchange) as exchange:
            self.cook(root, jobs=3, cache=cache)
            self.assertEqual((cache.last_hits, cache.last_total), (0, 60))
            self.assertEqual([len(call.args[1]) for call in exchange.call_args_list], [1])
            self.assertEqual(TL.files(root), reference)
            exchange.reset_mock()
            self.cook(root, cache=cache)
            self.assertEqual((cache.last_hits, cache.last_total), (60, 60))
            exchange.assert_not_called()
            self.assertEqual(TL.files(root), reference)
        for colour in colours:
            side = self.cooked(root, TL.look(colour))
            self.assertEqual(side["materials"], [self.block(colour)])
            self.assertEqual(side["morphs"], ["Female"])


if __name__ == "__main__":
    unittest.main()
