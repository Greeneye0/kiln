# SPDX-License-Identifier: MIT
"""Looks that wear one model file in different ways, cooked by Python alone and with the compiled helper: the same files, byte for byte.

    KILN_TEST_MODELS=<kiln> python3 -m unittest discover -s tools/modelcook/tests -p test_compiled_looks.py
"""
import json
import sys
import unittest
from pathlib import Path
from unittest import skipUnless

sys.path.insert(0, str(Path(__file__).resolve().parent))

import test_compiled_models as CM  # noqa: E402
import test_two_looks as TL  # noqa: E402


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
            made.append({f: data for f, data in TL.files(root).items() if "report" not in f})
            self.assertEqual(len(self.own_list(root)), 4, json.dumps(report.get("warnings")))
        self.assertEqual(sorted(made[0]), sorted(made[1]))
        for f, data in made[0].items():
            self.assertEqual(data, made[1][f], f)


if __name__ == "__main__":
    unittest.main()
