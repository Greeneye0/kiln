# SPDX-License-Identifier: MIT
"""Read-only exact-build checks for single markers' looks and a mod's own marker kinds (GitHub issue 453; sigdb features
markers.marker_looks and markers.kinds in sigdb/symbols/client.d/marker-looks.json; docs/re/map.md "One marker's look" and
"The map filter's list"). These tests never execute a game binary.

The checks pin what native/services/markers/marker_looks.cpp and marker_kinds.cpp rest on, in every client build the
features are qualified on: where the draw item and a marker type's record have what a rule changes, the filter list's
place, size and entry, and that only the interface's command switch calls the three filter functions Kiln follows.

    KILN_MARKERS_CLIENT_EXE=<read-only copy of a qualified client's enshrouded.exe> \\
        python3 -I -m unittest discover -s tools/sigport/tests -p test_markers_map_rules.py
"""
import hashlib
import json
import os
from pathlib import Path
import re
import struct
import sys
import unittest

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
from peimg import Image
from sides import merged
from sigdb_check import Resolver

ROOT = Path(__file__).resolve().parents[3]
ENV = "KILN_MARKERS_CLIENT_EXE"
FRAGMENT = ROOT / "sigdb/symbols/client.d/marker-looks.json"
FEATURES = ("markers.marker_looks", "markers.kinds")
BUILDS = (26430625, 27054636, 27063612, 27093864, 27234833, 27410447)


def feature(name):
    return json.loads(FRAGMENT.read_text())["features"][name]


class Definitions(unittest.TestCase):
    """What needs no exe: the composition, the qualification and Kiln's own copy of the record's layout."""

    def test_every_measured_client_is_qualified_with_the_features_constants(self):
        for name in FEATURES:
            f = feature(name)
            builds = f["qualification"]["builds"]
            self.assertEqual(sorted(BUILDS), sorted(b["steam_build"] for b in builds))
            for b in builds:
                self.assertEqual(sorted(f["constants"]), sorted(b["constants"]), (name, b["steam_build"]))

    def test_the_filters_count_follows_its_entries(self):
        for b in feature("markers.kinds")["qualification"]["builds"]:
            c = b["constants"]
            self.assertEqual(c["markers/filter.list"] + c["markers/filter.capacity"] * 8, c["markers/filter.count"])
            self.assertEqual(c["markers/filter.capacity"] * 8, c["markers/filter.count_from_list"])

    def test_the_catalogs_record_layout_is_the_measured_one(self):
        source = (ROOT / "native/services/markers/catalog.h").read_text()
        fields = dict(re.findall(r"(\w+) = (0x[0-9a-f]+)", source[source.index("struct TypeField"):source.index("struct IconRow")]))
        constants = feature("markers.kinds")["qualification"]["builds"][0]["constants"]
        for name in ("id", "category", "filterable", "custom", "icon", "muted_icon", "dot"):
            self.assertEqual(constants[f"markers/type.{name}"], int(fields[name], 16), name)

    def test_only_the_client_has_the_features(self):
        client = merged(ROOT / "sigdb/symbols/client.json")["features"]
        server = merged(ROOT / "sigdb/symbols/server.json").get("features", {})
        for name in FEATURES:
            self.assertIn(name, client)
            self.assertNotIn(name, server)


class Signatures(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        exe = os.environ.get(ENV)
        if not exe:
            raise unittest.SkipTest(f"set {ENV} to a read-only copy of a qualified client's enshrouded.exe")
        cls.sha = hashlib.sha256(Path(exe).read_bytes()).hexdigest()
        cls.image = Image(Path(exe))
        cls.syms, cls.consts, cls.features = Resolver(cls.image, merged(ROOT / "sigdb/symbols/client.json")).run()

    def test_the_features_resolve_to_the_builds_values(self):
        for name in FEATURES:
            build = [b for b in feature(name)["qualification"]["builds"] if b["exe_sha256"] == self.sha]
            self.assertEqual(1, len(build), name)
            self.assertTrue(self.features.get(name), name)
            for constant, value in build[0]["constants"].items():
                self.assertEqual(value, self.consts[constant]["value"], constant)

    def test_only_one_place_calls_each_filter_switch(self):
        va, size = self.image.sections[".text"][:2]
        text = self.image.img[va:va + size]
        want = {self.syms[f"markers/TypeFilter{n}"]["rva"]: n for n in ("Set", "Solo", "Reset")}
        found = {n: [] for n in want.values()}
        for m in re.finditer(rb"\xe8", text):
            if m.start() + 5 > len(text):
                break
            target = va + m.start() + 5 + struct.unpack_from("<i", text, m.start() + 1)[0]
            if target in want:
                found[want[target]].append(va + m.start())
        self.assertEqual({"Set": 1, "Solo": 1, "Reset": 1}, {n: len(at) for n, at in found.items()})
        self.assertLess(max(sum(found.values(), [])) - min(sum(found.values(), [])), 0x100)  # one switch


if __name__ == "__main__":
    unittest.main()
