# SPDX-License-Identifier: MIT
"""Static-only checks for the command list a resting villager worker wakes by (KILN_ROUTINES_HOLD_REST_WORKER, 1.0).

Set KILN_LVF_SERVER_EXE and KILN_LVF_CLIENT_EXE to the measured binaries.
No game executable is launched. A changed list must lower only routines.rest_worker.
"""
import copy
import os
from pathlib import Path
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import compose
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
LIST = "@routines/CommandList"


def _routines_doc(side):
    for name, doc, _src in compose(side, ROOT / "sigdb" / "symbols"):
        if name == "routines.json":
            return doc
    raise AssertionError(f"routines.json missing from composed {side} definitions")


class RestWorkerDefinitions(unittest.TestCase):
    def test_the_optional_feature_alone_needs_the_command_list(self):
        for side in ("server", "client"):
            with self.subTest(side=side):
                doc = _routines_doc(side)
                for name, feature in doc["features"].items():
                    (self.assertIn if name == "routines.rest_worker" else self.assertNotIn)(LIST, feature["symbols"])
                # both block lookups of the one function agree
                self.assertEqual(2, doc["constants"]["routines/commands.blocks"]["min_votes"])


class RestWorkerBinaries(unittest.TestCase):
    def test_both_measured_builds_and_a_changed_list(self):
        for side, process_commands in (("server", 0x1f6dd0), ("client", 0x45c8a0)):
            with self.subTest(side=side):
                exe = os.environ.get(f"KILN_LVF_{side.upper()}_EXE")
                if not exe:
                    self.skipTest(f"set KILN_LVF_{side.upper()}_EXE to the measured binary")
                img = Image(exe)
                doc = _routines_doc(side)
                syms, consts, features = Resolver(img, doc).run()
                self.assertTrue(all(features.values()), features)
                self.assertEqual(process_commands, syms["routines/ProcessCommands"]["rva"])
                for name, want in (("ctx.commands", 0x4d8), ("commands.first", 0x40), ("commands.blocks", 0x30), ("commands.count", 0x18)):
                    self.assertEqual(want, consts[f"routines/{name}"]["value"], name)
                changed = copy.deepcopy(doc)
                find = changed["symbols"][LIST]["find"][0]
                # events of another size: the shape kiln.routines walks by no longer fits
                self.assertEqual(1, find["pattern"].count("8D 42 48 3D"))
                find["pattern"] = find["pattern"].replace("8D 42 48 3D", "8D 42 50 3D")
                _, _, off = Resolver(img, changed).run()
                self.assertEqual(["routines.rest_worker"], [name for name, on in off.items() if not on])


if __name__ == "__main__":
    unittest.main()
