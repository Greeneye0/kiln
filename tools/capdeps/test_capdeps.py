#!/usr/bin/env python3
"""Tests of tools/capdeps/capdeps.py: python3 -I -m unittest discover -s tools/capdeps -p 'test_*.py'"""
import contextlib
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
import unittest
from unittest import mock

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import capdeps  # noqa: E402

REPO = os.path.dirname(os.path.dirname(HERE))


def write(root, rel, text):
    p = os.path.join(root, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as fh:  # as the repository has them
        fh.write(text if isinstance(text, str) else json.dumps(text, indent=2))


def entry(**kw):
    e = {"kind": "sigdb-feature", "sides": ["server"], "producer": "kiln.items", "class": 1, "confidence": "checked",
         "evidence": ["native/services/items/items.cpp:2"]}
    e.update(kw)
    return e


class Fixture(unittest.TestCase):
    """A tiny Kiln tree: two server features (items.read requires items.base), one client feature, a service, a core
    row, a row a service reports, a regmap registry, an engine profile and a type dump."""

    def setUp(self):
        self.tmp = tempfile.TemporaryDirectory()
        self.root = self.tmp.name
        write(self.root, "sigdb/symbols/server.json", {"format": 1, "symbols": {"Base": {}}, "constants": {"base.off": {}},
                                                        "features": {"items.base": {"symbols": ["Base"]}}})
        write(self.root, "sigdb/symbols/server.d/items.json", {
            "format": 1, "symbols": {"items/Read": {}, "items/Write": {}}, "constants": {"items/item.flags": {}},
            "features": {"items.read": {"symbols": ["items/Read"], "requires": ["items.base"]},
                         "items.write": {"symbols": ["items/Write"], "constants": ["items/item.flags"]}}})
        write(self.root, "sigdb/symbols/client.json", {"format": 1, "symbols": {"ui/Frame": {}},
                                                        "features": {"ui.frame": {"symbols": ["ui/Frame"]}}})
        # a standalone client twin replaces server.d/items.json on the client: the items features are the server's only
        write(self.root, "sigdb/symbols/client.d/items.json", {"format": 1, "side": "client"})
        write(self.root, "regmap/common/items.json", {"regmap": 1, "registry": "items", "rows": {"maxStack": {}}})
        write(self.root, "sigdb/engine/server/1.json", {"ecsWriteLayout": {}, "id": "x"})
        write(self.root, "sigdb/types/server/a.json", {"types": [
            {"qualifiedName": "keen::ItemInfo", "fields": [{"name": "maxStackSize"}]},
            {"qualifiedName": "keen::ecs::PlayerInputType", "values": [{"name": "Sprint", "value": 53}]}]})
        write(self.root, "native/core/abi/services/kiln_items.h", '#define KILN_ITEMS_SERVICE "kiln.items"\n')
        write(self.root, "native/core/src/services/caps.cpp",
              'void f() {\n    set_core_locked("tasks.pool", kService);\n}\n')
        write(self.root, "native/services/items/items.cpp",
              '// items\nvoid g() { caps->report(owner, ks("items.equip_sets"), 1, 0, ks("")); }\n'
              'const char* k = "items.not_a_row";\n')
        self.manifest = {
            "items.base": entry(), "items.read": entry(),
            "items.write": entry(**{"class": 4, "writes": [{"what": "flags", "via": ["items/Write"],
                                                              "constants": ["items/item.flags"]}]}),
            "ui.frame": entry(sides=["client"], producer="kiln.ui", **{"class": 2},
                              hooks=[{"symbol": "ui/Frame", "mode": "observe"}]),
            "kiln.items": entry(kind="service", **{"class": 4}, confidence="guess", note="the table's highest class",
                                inputs={"capabilities": ["items.write"]}),
            "tasks.pool": entry(kind="core", producer="core", game=False),
            "items.equip_sets": entry(kind="service-row", inputs={"capabilities": ["kiln.items"]}),
        }
        self.not_rows = {"items.not_a_row": "a log key"}
        self.anchors = {"native/services/items/items.cpp:2": "void g()"}  # None: no anchors file

    def tearDown(self):
        self.tmp.cleanup()

    def write_manifest(self):
        write(self.root, "sigdb/capabilities/items.json", {"format": 1, "area": "items", "capabilities": self.manifest})
        write(self.root, "sigdb/capabilities/not-rows.json", {"format": 1, "notRows": self.not_rows})
        p = os.path.join(self.root, capdeps.ANCHOR_DIR, "items.json")
        if self.anchors is None:
            if os.path.isfile(p):
                os.remove(p)
        else:
            write(self.root, f"{capdeps.ANCHOR_DIR}/items.json", {"format": 1, "area": "items", "anchors": self.anchors})

    def run_check(self, caps_json=(), write_files=True):
        if write_files:
            self.write_manifest()
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            rc = capdeps.run(self.root, caps_json)
        self.out = buf.getvalue()
        return rc

    def errors(self):
        return [ln for ln in self.out.splitlines() if " ERROR " in ln]

    def warns(self):
        return [ln for ln in self.out.splitlines() if " WARN " in ln]

    def assertError(self, needle):
        self.assertEqual(self.run_check(), 1, self.out)
        self.assertTrue(any(needle in ln for ln in self.errors()), self.out)


class Clean(Fixture):
    def test_clean_manifest_passes_without_warnings(self):
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])
        self.assertIn("capdeps: OK: 7 entries (class 1: 4, 2: 1, 3: 0, 4: 2), 1 citations (1 anchored), 0 errors, "
                      "0 warnings", self.out)


class Coverage(Fixture):
    def test_feature_without_entry_warns(self):
        del self.manifest["items.read"]
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertTrue(any("WARN items.read: capability row with no manifest entry (sigdb feature)" in w
                            for w in self.warns()), self.out)

    def test_service_core_and_reported_rows_without_entry_warn(self):
        for n in ("kiln.items", "tasks.pool", "items.equip_sets"):
            self.manifest.pop(n)
        self.manifest["items.base"]["inputs"] = {}
        self.run_check()
        warned = " ".join(self.warns())
        self.assertIn("kiln.items: capability row with no manifest entry (native/core/abi/services/kiln_items.h:1)", warned)
        self.assertIn("tasks.pool: capability row with no manifest entry (native/core/src/services/caps.cpp:2)", warned)
        self.assertIn("items.equip_sets: capability row with no manifest entry (native/services/items/items.cpp:2)", warned)

    def test_not_rows_silences_a_literal_and_unlisted_literal_warns(self):
        self.assertEqual(self.run_check(), 0)
        self.assertFalse(any("items.not_a_row" in w for w in self.warns()))
        self.not_rows = {}
        self.run_check()
        self.assertTrue(any("items.not_a_row" in w for w in self.warns()), self.out)

    def test_not_rows_and_entry_together_is_an_error(self):
        self.not_rows["items.read"] = "wrong"
        self.assertError("items.read: has a manifest entry too")

    def test_entry_for_no_row_is_an_error(self):
        self.manifest["items.ghost"] = entry(kind="service-row")
        self.assertError("items.ghost: no such capability row")

    def test_family_covers_rows_and_caps_json_rows_without_entry_warn(self):
        self.manifest["registry.items.*"] = entry(kind="family", pattern="registry.items*", inputs={"regmap": ["items"]})
        snap = os.path.join(self.root, "lab/state/capabilities.json")
        write(self.root, "lab/state/capabilities.json", {"capabilities": [
            {"name": "registry.items.maxStack", "source": "service:kiln-content.dll"},
            {"name": "sig/m/Thing", "source": "sigdb"},
            {"name": "pets.follow", "source": "capabilities"}]})
        self.assertEqual(self.run_check([snap]), 0, self.out)
        warned = " ".join(self.warns())
        self.assertIn("pets.follow: row of lab (source capabilities) has no manifest entry", warned)
        self.assertNotIn("registry.items.maxStack", warned)
        self.assertNotIn("sig/m/Thing", warned)

    def test_family_needs_a_pattern_and_a_star(self):
        self.manifest["registry.items.*"] = entry(kind="family", inputs={"regmap": ["items"]})
        self.assertError("a family needs a pattern")
        self.manifest["registry.items.*"]["pattern"] = "registry.items*"
        self.manifest["items.read"]["kind"] = "family"
        self.manifest["items.read"]["pattern"] = "x"
        self.assertError("only a family's name has a '*'")


class Names(Fixture):
    def test_unknown_sigdb_names_are_errors(self):
        self.manifest["items.read"]["inputs"] = {"symbols": ["items/Nope"]}
        self.assertError("sigdb symbol items/Nope: not declared on server")
        self.manifest["items.read"]["inputs"] = {"constants": ["items/nope"]}
        self.assertError("sigdb constant items/nope: not declared on server")
        self.manifest["items.read"]["inputs"] = {"features": ["ui.frame"]}
        self.assertError("sigdb feature ui.frame: not declared on server")

    def test_pattern_captures_declare_names(self):
        write(self.root, "sigdb/symbols/server.d/caps.json", {
            "format": 1, "comment": "{items/in_comment:d32} is no declaration",
            "symbols": {"items/Scan": {"find": [{"pattern": "48 8B 81 {items/scan.off:d32} E8 {items/Callee:rel32}"},
                                                {"scope": "items/Read", "pattern": "41 8B 4A {items/scan.small:d8}"}]}}})
        self.manifest["items.read"]["inputs"] = {"symbols": ["items/Callee"],
                                                 "constants": ["items/scan.off", "items/scan.small"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["inputs"] = {"constants": ["items/Callee"]}
        self.assertError("sigdb constant items/Callee: not declared")  # a rel32 hole names a symbol, not a constant
        self.manifest["items.read"]["inputs"] = {"constants": ["items/in_comment"]}
        self.assertError("sigdb constant items/in_comment: not declared")  # only "pattern" strings count
        self.manifest["items.read"]["inputs"] = {"symbols": ["items/scan.off"]}
        self.assertError("sigdb symbol items/scan.off: not declared")

    def test_a_features_own_lists_declare_names(self):
        write(self.root, "sigdb/symbols/server.d/listed.json", {
            "format": 1, "features": {"items.listed": {"symbols": ["items/OnlyListed"],
                                                       "constants": ["items/only.listed"]}}})
        write(self.root, "sigdb/symbols/client.d/listed.json", {"format": 1, "side": "client"})  # server only
        self.manifest["items.listed"] = entry()
        self.manifest["items.read"]["inputs"] = {"symbols": ["items/OnlyListed"], "constants": ["items/only.listed"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["sides"] = ["server", "client"]
        self.manifest["items.read"]["kind"] = "service-row"
        self.manifest["items.read"]["inputs"] = {"symbols": ["items/OnlyListed"]}
        self.assertEqual(self.run_check(), 0, self.out)  # declared on one of the entry's sides is enough

    def test_a_feature_entry_must_exist_on_each_of_its_sides(self):
        self.manifest["items.read"]["sides"] = ["server", "client"]
        self.assertError("no sigdb feature of this name on the client side")

    def test_the_client_composes_server_d_as_the_core_loads_it(self):
        # shared: a server.d file without a client.d twin is the client's too, so its feature is a row on both sides
        write(self.root, "sigdb/symbols/server.d/shared.json", {
            "format": 1, "symbols": {"shared/S": {}}, "features": {"shared.f": {"symbols": ["shared/S"]}}})
        self.manifest["shared.f"] = entry()
        self.assertError("sigdb declares this feature on the client side too: sides must name it")
        self.manifest["shared.f"]["sides"] = ["server", "client"]
        self.manifest["ui.frame"]["inputs"] = {"symbols": ["shared/S"]}  # a client-only entry sees the shared name
        self.assertEqual(self.run_check(), 0, self.out)
        # an overlay: its entries replace the base's, its "remove" lists drop base entries on the client
        write(self.root, "sigdb/symbols/server.d/over.json", {
            "format": 1, "symbols": {"over/Gone": {}, "over/Kept": {}},
            "features": {"over.gone": {"symbols": ["over/Gone"]}}})
        write(self.root, "sigdb/symbols/client.d/over.json", {
            "format": 1, "side": "client", "extends": "server.d/over.json", "symbols": {"over/ClientOnly": {}},
            "remove": {"symbols": ["over/Gone"], "features": ["over.gone"]}})
        self.manifest["over.gone"] = entry()  # server only: the client's overlay removed it
        self.manifest["ui.frame"]["inputs"] = {"symbols": ["over/Kept", "over/ClientOnly"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["ui.frame"]["inputs"] = {"symbols": ["over/Gone"]}
        self.assertError("sigdb symbol over/Gone: not declared on client")

    def test_write_and_hook_names_are_checked(self):
        self.manifest["items.write"]["writes"][0]["via"] = ["items/Gone"]
        self.assertError("sigdb symbol items/Gone")
        self.manifest["items.write"]["writes"][0]["via"] = ["items/Write"]
        self.manifest["ui.frame"]["hooks"] = [{"symbol": "ui/Gone", "mode": "observe"}]
        self.assertError("sigdb symbol ui/Gone: not declared on client")

    def test_hook_site_outside_sigdb_is_allowed_but_not_both(self):
        self.manifest["ui.frame"]["hooks"] = [{"site": "vkQueuePresentKHR", "mode": "observe"}]
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["ui.frame"]["hooks"] = [{"site": "x", "symbol": "ui/Frame", "mode": "observe"}]
        self.assertError("hooks: a list of")

    def test_regmap_engine_and_types(self):
        self.manifest["items.read"]["inputs"] = {"regmap": ["items.maxStack", "items"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["inputs"] = {"regmap": ["items.nope"]}
        self.assertError("regmap row items.nope")
        self.manifest["items.read"]["inputs"] = {"engineProfile": ["ecsReadLayout"]}
        self.assertError("engine profile section ecsReadLayout")
        self.manifest["items.read"]["inputs"] = {"layouts": ["maxStackSize"]}
        self.assertError('kiln.types layout "maxStackSize"')

    def test_type_member_missing_from_a_dump_warns_and_unknown_type_passes(self):
        self.manifest["items.read"]["inputs"] = {"layouts": ["keen::ItemInfo.maxStackSize", "keen::ItemInfo@size",
                                                             "keen::NotDumped.x"],
                                                 "enums": ["keen::ecs::PlayerInputType.Sprint"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])
        self.manifest["items.read"]["inputs"] = {"enums": ["keen::ecs::PlayerInputType.Walk"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertTrue(any("has no member Walk" in w for w in self.warns()), self.out)

    def test_a_structs_base_classes_lend_their_members(self):
        write(self.root, "sigdb/types/server/b.json", {"types": [
            {"qualifiedName": "keen::ecs::Actor", "kind": 18, "inner": "keen::ecs::BaseActor", "fields": [{"name": "deathSequence"}]},
            {"qualifiedName": "keen::ecs::BaseActor", "kind": 18, "inner": "keen::ecs::Component", "fields": [{"name": "currentState"}]},
            {"qualifiedName": "keen::ecs::Component", "kind": 18, "fields": []},
            {"qualifiedName": "keen::ecs::Partial", "kind": 18, "inner": "keen::ecs::NotDumped", "fields": [{"name": "a"}]},
            {"qualifiedName": "keen::Alias", "kind": 17, "inner": "keen::ItemInfo", "fields": []}]})
        self.manifest["items.read"]["inputs"] = {"layouts": ["keen::ecs::Actor.currentState", "keen::ecs::Actor.deathSequence",
                                                             "keen::ecs::Partial.fromTheUndumpedBase"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])
        self.manifest["items.read"]["inputs"] = {"layouts": ["keen::ecs::Actor.nowhere"]}
        self.run_check()
        self.assertTrue(any("keen::ecs::Actor has no member nowhere" in w for w in self.warns()), self.out)
        self.manifest["items.read"]["inputs"] = {"layouts": ["keen::Alias.maxStackSize"]}  # a typedef's inner is no base
        self.run_check()
        self.assertTrue(any("keen::Alias has no member maxStackSize" in w for w in self.warns()), self.out)


class Classes(Fixture):
    def test_class_must_be_1_to_4(self):
        for bad in (0, 5, "3", True):
            self.manifest["items.read"]["class"] = bad
            self.assertError("class must be 1 (read)")

    def test_class_1_has_no_hooks_or_writes(self):
        self.manifest["items.read"]["writes"] = [{"what": "x"}]
        self.assertError("class 1 (read) has no hooks and no writes")

    def test_class_2_hooks_only_observe(self):
        self.manifest["ui.frame"]["hooks"][0]["mode"] = "steer"
        self.assertError("class 2 (observe hook) has only observe hooks")
        self.manifest["ui.frame"]["hooks"] = []
        self.assertError("class 2 (observe hook) names its hooks")

    def test_checked_class_3_and_4_name_their_writes(self):
        self.manifest["items.write"]["writes"] = []
        self.assertError("a checked class 3/4 row names its writes or its steering hooks")
        self.manifest["items.write"]["class"] = 3
        self.manifest["items.write"]["hooks"] = [{"symbol": "items/Write", "mode": "steer"}]
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.write"]["class"] = 4
        self.manifest["items.write"]["writes"] = [{"what": "x", "via": ["items/Write"]}]
        self.assertError("a checked class 4 row names the layout")

    def test_a_game_false_row_names_nothing_of_the_game(self):
        self.manifest["tasks.pool"]["inputs"] = {"capabilities": ["kiln.items"]}  # Kiln rows are fine
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["tasks.pool"]["inputs"] = {"constants": ["base.off"]}
        self.assertError("game false (always on) but it names game inputs: constants")
        self.manifest["tasks.pool"]["inputs"] = {}
        self.manifest["tasks.pool"].update({"class": 3, "hooks": [{"symbol": "Base", "mode": "steer"}]})
        self.assertError("a hook on a sigdb symbol")
        self.manifest["tasks.pool"]["hooks"] = [{"site": "a loader's DLL", "mode": "steer"}]  # outside the game
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.base"]["game"] = False  # its feature lists the symbol Base
        self.assertError("its sigdb feature's symbols or constants")

    def test_guess_needs_a_note_and_checked_needs_evidence(self):
        self.manifest["items.read"]["confidence"] = "guess"
        self.assertError('confidence "guess" needs a note')
        self.manifest["items.read"].update(confidence="checked", evidence=[])
        self.assertError('confidence "checked" needs evidence')

    def test_checked_write_can_name_runtime_engine_profile_data(self):
        self.manifest['items.write']['writes'] = [{'what': 'gate', 'engineProfile': ['ecsWriteLayout']}]
        self.assertEqual(self.run_check(), 0, self.out)

    def test_write_engine_profile_sections_are_checked(self):
        self.manifest['items.write']['writes'] = [{'what': 'gate', 'engineProfile': ['notAProfileSection']}]
        self.assertError('engine profile section notAProfileSection')

    def test_literals_cite_a_line(self):
        w = self.manifest["items.write"]["writes"][0]
        w["literals"] = ["native/services/items/items.cpp:2 kSize = 0xb20"]
        self.assertEqual(self.run_check(), 0, self.out)
        w["literals"] = ["kSize = 0xb20"]
        self.assertError('literal "kSize = 0xb20"')
        w["literals"] = ["native/services/items/items.cpp:99 kSize"]
        self.assertError("evidence native/services/items/items.cpp:99: the file has")

    def test_a_read_may_name_its_literals_too(self):
        self.manifest["items.read"]["inputs"] = {"literals": ["native/services/items/items.cpp:2 out[0x24]"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["inputs"] = {"literals": ["out[0x24]"]}
        self.assertError('literal "out[0x24]"')


class Format(Fixture):
    def test_evidence_must_be_a_real_line(self):
        self.manifest["items.read"]["evidence"] = ["native/services/items/items.cpp:1-3"]
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["evidence"] = ["native/services/items/items.cpp:40"]
        self.assertError("the file has")
        self.manifest["items.read"]["evidence"] = ["native/services/items/nope.cpp:1"]
        self.assertError("no such file")
        self.manifest["items.read"]["evidence"] = ["items.cpp"]
        self.assertError('"<repo path>:<line>"')

    def test_unknown_keys_and_bad_sides(self):
        self.manifest["items.read"]["optionalFeatures"] = []
        self.assertError("unknown keys ['optionalFeatures']")
        del self.manifest["items.read"]["optionalFeatures"]
        self.manifest["items.read"]["sides"] = ["host"]
        self.assertError('sides: a non-empty list')

    def test_area_must_match_the_file_and_names_are_unique_across_files(self):
        write(self.root, "sigdb/capabilities/other.json", {"format": 1, "area": "wrong", "capabilities": {
            "items.read": entry()}})
        self.assertEqual(self.run_check(), 1)
        self.assertTrue(any('"area" must be the file stem "other"' in e for e in self.errors()), self.out)
        self.assertTrue(any("items.read: also in" in e for e in self.errors()), self.out)


class Cycles(Fixture):
    def test_capability_edge_to_nothing_is_an_error(self):
        self.manifest["items.read"]["inputs"] = {"capabilities": ["pets.follow"]}
        self.assertError("capability pets.follow: no manifest entry")

    def test_cycle_through_capability_edges(self):
        self.manifest["items.write"]["inputs"] = {"capabilities": ["kiln.items"]}
        self.assertError("capability cycle: kiln.items -> items.write -> kiln.items")

    def test_cycle_through_sigdb_requires(self):
        self.manifest["items.base"]["inputs"] = {"capabilities": ["items.read"]}  # items.read requires items.base
        self.assertError("capability cycle: items.base -> items.read -> items.base")

    def test_find_cycle_on_a_dag_is_none(self):
        self.assertIsNone(capdeps.find_cycle({"a": {"b", "c"}, "b": {"c"}, "c": set()}))
        self.assertEqual(capdeps.find_cycle({"a": {"a"}}), ["a", "a"])


ITEMS_CPP = ('// items\nvoid g() { caps->report(owner, ks("items.equip_sets"), 1, 0, ks("")); }\n'
             'const char* k = "items.not_a_row";\n')
ITEMS_CITE = "native/services/items/items.cpp"


class Anchors(Fixture):
    """A citation's anchor is a snippet of the code it cites; the check fails a citation whose code moved away."""

    def read(self, rel):
        with open(os.path.join(self.root, rel), encoding="utf-8") as fh:
            return fh.read()

    def move_items_cpp(self, lines, head="// pad\n"):
        write(self.root, ITEMS_CITE, head * lines + ITEMS_CPP)

    def test_an_anchor_at_its_place_holds(self):
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])
        self.assertIn("1 citations (1 anchored)", self.out)

    def test_code_moved_away_from_its_citation_is_an_error_naming_where_it_went(self):
        # The 12-04 bug: a merge moved the code down; the cited line still exists, so the line check alone passed.
        self.move_items_cpp(19)
        self.anchors = None
        self.assertEqual(self.run_check(), 0, self.out)  # without an anchor: only a warning, the old blind spot
        self.anchors = {f"{ITEMS_CITE}:2": "void g()"}
        self.assertError(f'evidence {ITEMS_CITE}:2 no longer holds the code it cites: its anchor "void g()" is on line '
                         f'21 now, so the citation is {ITEMS_CITE}:21 (capdeps.py --fix rewrites it)')
        self.assertTrue(any("items.base (and 6 more)" in e for e in self.errors()), self.out)  # once per citation

    def test_a_move_shorter_than_the_cited_range_is_caught(self):
        # RulesCapabilities.cs moved 19 lines under a 24-line citation: an anchor anywhere inside the range would pass.
        write(self.root, "native/services/items/range.cpp",
              "".join(f"int line_{i} = {i};\n" for i in range(1, 5)) + "bool range_function(int x) {\n" +
              "".join(f"    step_{i}(x);\n" for i in range(22)) + "}\n")
        self.manifest["items.read"]["evidence"] = ["native/services/items/range.cpp:5-28"]
        self.anchors["native/services/items/range.cpp:5-28"] = "bool range_function"
        self.assertEqual(self.run_check(), 0, self.out)
        with open(os.path.join(self.root, "native/services/items/range.cpp"), encoding="utf-8") as fh:
            text = fh.read()
        write(self.root, "native/services/items/range.cpp", "// a\n// b\n// c\n" + text)
        self.assertError('its anchor "bool range_function" is on line 8 now, so the citation is '
                         'native/services/items/range.cpp:8-31')

    def test_fix_moves_the_citation_and_its_anchor_and_nothing_else(self):
        self.write_manifest()
        before = self.read("sigdb/capabilities/items.json")
        self.move_items_cpp(19)
        with contextlib.redirect_stdout(io.StringIO()):
            n = capdeps.fix(self.root, capdeps.source_cache(self.root))
        self.assertEqual(n, 7)  # the seven entries' evidence
        self.assertEqual(self.read("sigdb/capabilities/items.json"),
                         before.replace(f'"{ITEMS_CITE}:2"', f'"{ITEMS_CITE}:21"'))
        self.assertEqual(json.loads(self.read(f"{capdeps.ANCHOR_DIR}/items.json"))["anchors"],
                         {f"{ITEMS_CITE}:21": "void g()"})
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_fix_moves_a_citation_past_the_shortened_files_end(self):
        self.move_items_cpp(19)
        for entry in self.manifest.values():
            entry["evidence"] = [f"{ITEMS_CITE}:21"]
        self.anchors = {f"{ITEMS_CITE}:21": "void g()"}
        self.write_manifest()
        write(self.root, ITEMS_CITE, ITEMS_CPP)
        with contextlib.redirect_stdout(io.StringIO()):
            self.assertEqual(capdeps.fix(self.root, capdeps.source_cache(self.root)), 7)
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_an_anchor_in_no_line_or_in_several_is_an_error(self):
        write(self.root, ITEMS_CITE, ITEMS_CPP.replace("void g()", "void h()"))
        self.assertError(f'its anchor "void g()" is in no line of {ITEMS_CITE}: the cited code changed')
        write(self.root, ITEMS_CITE, "// void g() was here\n" + "// pad\n" * 5 + ITEMS_CPP)
        self.assertError('its anchor "void g()" is not on line 2 but on lines 1, 8')

    def test_a_citation_with_no_anchor_and_an_anchor_with_no_citation_warn(self):
        self.anchors = {f"{ITEMS_CITE}:3": "const char* k"}
        self.assertEqual(self.run_check(), 0, self.out)
        warned = " ".join(self.warns())
        self.assertIn(f"evidence {ITEMS_CITE}:2 has no anchor: capdeps.py --anchor gives it one", warned)
        self.assertIn(f"{ITEMS_CITE}:3: an anchor of a citation the manifest does not have", warned)

    def test_a_manifest_without_anchors_still_passes(self):
        # additive: a manifest of before anchors (no anchors file) is valid; its citations only warn
        self.anchors = None
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertTrue(self.warns() and all("has no anchor" in w for w in self.warns()), self.out)

    def test_the_anchors_file_format(self):
        cite = f"{ITEMS_CITE}:2"
        for bad in (5, "", "void  g()", {"text": "void g()"}, {"text": "void g()", "offset": -1},
                    {"text": "void g()", "offset": True}):
            self.anchors = {cite: bad}
            self.assertError(f'{cite}: an anchor is "<snippet>" or')
        self.anchors = {cite: {"text": "void g()", "offset": 1}}
        self.assertError(f"{cite}: offset 1 is past the cited lines")
        self.anchors = {"items.cpp": "void g()"}
        self.assertError('items.cpp: an anchor is "<snippet>" or')
        self.anchors = {cite: "void g()"}
        write(self.root, f"{capdeps.ANCHOR_DIR}/ghost.json", {"format": 1, "area": "ghost", "anchors": {}, "x": 1})
        self.assertError("no manifest sigdb/capabilities/ghost.json")
        self.assertError("unknown top-level keys ['x']")
        write(self.root, f"{capdeps.ANCHOR_DIR}/ghost.json", {"format": 1, "area": "other", "anchors": {}})
        self.assertError('"area" must be the file stem "ghost"')

    def test_an_anchor_survives_reindenting(self):
        write(self.root, ITEMS_CITE, ITEMS_CPP.replace("void g() {", "    void   g()   {"))
        self.assertEqual(self.run_check(), 0, self.out)


class Snippets(unittest.TestCase):
    def test_the_first_cited_line_with_a_unique_prefix_names_the_citation(self):
        src = capdeps.Source("}\n\nreturn true;\nreturn true;\n    bool unique_function_name(int x) {\nreturn true;\n")
        self.assertEqual(src.anchor(1, 6), ("bool unique_function_name", 4))
        self.assertEqual(src.anchor(5, 5), ("bool unique_function_name", 0))

    def test_lines_no_snippet_of_their_own_can_name_take_the_lines_after_them(self):
        src = capdeps.Source("}\nreturn true;\n}\nreturn true;\nint unique;\n")
        self.assertEqual(src.anchor(3, 3), ("}\nreturn true;\nint unique;", 0))
        self.assertTrue(src.holds(3, "}\nreturn true;\nint unique;"))
        self.assertFalse(src.holds(1, "}\nreturn true;\nint unique;"))
        self.assertEqual(src.lines_with("}\nreturn true;"), [1, 3])

    def test_place(self):
        src = capdeps.Source("a\nb\nint unique_name_here = 1;\nc\n")
        self.assertEqual(capdeps.place(src, 3, 4, "int unique_name_here", 0), ("ok",))
        self.assertEqual(capdeps.place(src, 1, 2, "int unique_name_here", 0), ("moved", 3, 4, 3))
        self.assertEqual(capdeps.place(src, 1, 2, "int unique_name_here", 1), ("moved", 2, 3, 3))
        self.assertEqual(capdeps.place(src, 1, 2, "nowhere", 0), ("gone",))
        self.assertEqual(capdeps.place(src, 2, 3, "int unique_name_here", 1), ("ok",))
        twins = capdeps.Source("int twin_name_here = 1;\nb\nint twin_name_here = 1;\n")
        self.assertEqual(capdeps.place(twins, 2, 2, "int twin_name_here", 0), ("ambiguous", [1, 3]))
        self.assertEqual(capdeps.place(src, 1, 2, "c", 0), ("ambiguous", [4]))  # moved, it would run past the end


class Follow(unittest.TestCase):
    """History.follow: where cited lines as written are in today's file."""

    def follow(self, old, new, a, b):
        return capdeps.History("/nonexistent").follow(("then", "k", capdeps.Source("\n".join(old) + "\n")), "f.cpp", a, b,
                                                      capdeps.Source("\n".join(new) + "\n"))

    FN = ["bool a() {", "    try {", "        return x;", "    } catch {", "        return false;", "    }", "}"]

    def test_unchanged_lines_are_found_where_they_went(self):
        self.assertEqual(self.follow(["// x"] + self.FN, ["// x", "// y", "// z"] + self.FN, 2, 8)[:2], (4, 10))

    def test_of_cited_lines_the_file_has_twice_the_copy_nearest_their_place_is_taken(self):
        old = ["// x"] + self.FN + ["", "// y"] + self.FN
        new = ["// x", "// added"] + self.FN + ["", "// y"] + self.FN
        self.assertEqual(self.follow(old, new, 2, 8)[:2], (3, 9))
        self.assertEqual(self.follow(old, new, 11, 17)[:2], (12, 18))

    def test_a_citation_against_the_working_tree_stays(self):
        self.assertEqual(capdeps.History("/nonexistent").follow(None, "f.cpp", 3, 4, capdeps.Source("a\n")),
                         (3, 4, None, None))

    def test_cited_code_that_grew_keeps_its_new_lines(self):
        new = self.FN[:3] + ["        note(1);", "        note(2);"] + self.FN[3:]
        self.assertEqual(self.follow(self.FN, new, 1, 7)[:2], (1, 9))

    def test_cited_lines_that_went_apart_keep_their_length_with_a_note(self):
        new = ["int first_kept = 1;"] + [f"int other_{i};" for i in range(30)] + ["int second_kept = 2;"]
        r = self.follow(["int first_kept = 1;", "int second_kept = 2;"], new, 1, 2)
        self.assertEqual(r[:2], (1, 2))
        self.assertIn("went apart (to 32)", r[3])

    def test_rewritten_lines_cannot_be_followed(self):
        self.assertIsNone(self.follow(["int a = 1;", "int b = 2;", "int c = 3;"], ["int a = 1;", "x(); y(); z();"], 2, 2))


@unittest.skipUnless(shutil.which("git"), "needs git")
class AnchorFromHistory(Fixture):
    """--anchor follows each citation from the commit that wrote it, so it is safe after a merge moved the code."""

    def git(self, *args):
        subprocess.run(["git", "-c", "user.name=t", "-c", "user.email=t@t", "-c", "commit.gpgsign=false",
                        "-c", "init.defaultBranch=main", "-c", "core.hooksPath=/dev/null", *args],
                       cwd=self.root, check=True, capture_output=True)

    def commit(self, msg):
        self.git("add", "-A")
        self.git("commit", "-q", "-m", msg)

    def anchor(self):
        with contextlib.redirect_stdout(io.StringIO()) as out:
            got = capdeps.anchor(self.root, capdeps.source_cache(self.root))
        self.log = out.getvalue()
        return got

    def manifest_now(self):
        with open(os.path.join(self.root, "sigdb/capabilities/items.json"), encoding="utf-8") as fh:
            return json.load(fh)["capabilities"]

    def setUp(self):
        super().setUp()
        # the repository is the test's alone: no GIT_* of the caller, no global or system git config (hooks, blame
        # ignore lists), for these git calls and capdeps' own
        env = {k: v for k, v in os.environ.items() if not k.startswith("GIT_")}
        env.update(GIT_CONFIG_GLOBAL=os.devnull, GIT_CONFIG_NOSYSTEM="1")
        patch = mock.patch.dict(os.environ, env, clear=True)
        patch.start()
        self.addCleanup(patch.stop)
        self.anchors = None
        self.git("init", "-q")

    def test_a_citation_follows_its_code_from_the_commit_that_wrote_it(self):
        self.write_manifest()
        self.commit("a: items.cpp:2 cites g()")
        write(self.root, ITEMS_CITE, "// pad\n" * 5 + ITEMS_CPP)
        self.commit("b: a merge moves g() down 5 lines; the manifest is not touched")
        # c touches items.read's first evidence line (a comma) without changing its citation: it is still a's
        self.manifest["items.read"]["evidence"] = [f"{ITEMS_CITE}:2", "native/core/src/services/caps.cpp:2"]
        self.write_manifest()
        self.commit("c: an evidence after it")
        # not committed: items.base's line gets a comma (its citation is still a's: HEAD has it on that line) and a new
        # citation, written against today's file, which stays as it is
        self.manifest["items.base"]["evidence"] = [f"{ITEMS_CITE}:2", f"{ITEMS_CITE}:8"]
        self.write_manifest()
        anchored, rewritten, left, spread = self.anchor()
        caps = self.manifest_now()
        self.assertEqual(caps["items.read"]["evidence"], [f"{ITEMS_CITE}:7", "native/core/src/services/caps.cpp:2"])
        self.assertEqual(caps["items.base"]["evidence"], [f"{ITEMS_CITE}:7", f"{ITEMS_CITE}:8"])
        self.assertEqual(caps["items.write"]["evidence"], [f"{ITEMS_CITE}:7"])
        self.assertEqual((rewritten, left, spread), (7, [], []))
        self.assertEqual(anchored, 3)
        got = json.loads(open(os.path.join(self.root, capdeps.ANCHOR_DIR, "items.json"), encoding="utf-8").read())
        self.assertTrue(got["anchors"][f"{ITEMS_CITE}:7"].startswith("void g()"), got)
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_an_unanchored_citation_follows_code_after_the_file_shrinks(self):
        write(self.root, ITEMS_CITE, "// pad\n" * 19 + ITEMS_CPP)
        for entry in self.manifest.values():
            entry["evidence"] = [f"{ITEMS_CITE}:21"]
        self.write_manifest()
        self.commit("a: g() on line 21")
        write(self.root, ITEMS_CITE, ITEMS_CPP)
        self.commit("b: remove padding before g()")
        anchored, rewritten, left, spread = self.anchor()
        self.assertEqual((anchored, rewritten, left, spread), (1, 7, [], []))
        self.assertEqual(self.manifest_now()["items.read"]["evidence"], [f"{ITEMS_CITE}:2"])
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_a_manifest_committed_before_its_lanes_code_follows_the_lanes_code(self):
        # chat_click.cpp, 12-02: a lane committed its manifest, then the code the citations had been written against
        self.write_manifest()
        self.commit("base")
        self.git("checkout", "-q", "-b", "lane")
        self.manifest["items.read"]["evidence"] = [f"{ITEMS_CITE}:7"]  # past the end of items.cpp as committed here
        self.write_manifest()
        self.commit("lane 1: manifest")
        write(self.root, ITEMS_CITE, "// pad\n" * 5 + ITEMS_CPP)
        self.commit("lane 2: the code, g() on line 7")
        self.git("checkout", "-q", "main")
        self.git("merge", "-q", "--no-ff", "lane", "-m", "merge lane")
        write(self.root, ITEMS_CITE, "// two\n// more\n" + "// pad\n" * 5 + ITEMS_CPP)
        self.commit("after: g() on line 9")
        anchored, rewritten, left, spread = self.anchor()
        self.assertEqual(left, [])
        self.assertEqual(self.manifest_now()["items.read"]["evidence"], [f"{ITEMS_CITE}:9"])
        self.assertIn("(its lane, after", self.log)

    def test_cited_lines_rewritten_since_are_left_unanchored(self):
        self.write_manifest()
        self.commit("a")
        # (a line replaced by one line is taken for the same line edited: rewritten here means into two)
        write(self.root, ITEMS_CITE, "// items\nint rewritten(float q);\nint entirely(float q);\n" +
              ITEMS_CPP.split("\n", 2)[2])
        self.commit("b")
        anchored, rewritten, left, spread = self.anchor()
        self.assertEqual(len(left), 7, left)
        self.assertTrue(all("none of its lines as of" in x for x in left), left)
        self.assertEqual(self.manifest_now()["items.read"]["evidence"], [f"{ITEMS_CITE}:2"])
        self.assertFalse(os.path.isfile(os.path.join(self.root, capdeps.ANCHOR_DIR, "items.json")))


class SchemaInSync(unittest.TestCase):
    def test_schema_enums_match_the_checker(self):
        with open(os.path.join(REPO, "schema/capability-deps.schema.json"), encoding="utf-8") as fh:
            s = json.load(fh)
        e = s["$defs"]["entry"]["properties"]
        self.assertEqual(tuple(e["kind"]["enum"]), capdeps.KINDS)
        self.assertEqual(e["class"]["enum"], [1, 2, 3, 4])
        self.assertEqual(tuple(e["confidence"]["enum"]), capdeps.CONFIDENCE)
        self.assertEqual(tuple(e["hooks"]["items"]["properties"]["mode"]["enum"]), capdeps.HOOK_MODES)
        self.assertEqual(tuple(e["sides"]["items"]["enum"]), capdeps.SIDES)
        self.assertEqual(set(e), set(capdeps.ENTRY_KEYS))
        self.assertEqual(tuple(e["inputs"]["properties"]), capdeps.INPUT_KEYS)
        self.assertEqual(set(e["writes"]["items"]["properties"]), set(capdeps.WRITE_KEYS))

    def test_anchors_schema_matches_the_checker(self):
        with open(os.path.join(REPO, "schema/capability-anchors.schema.json"), encoding="utf-8") as fh:
            s = json.load(fh)
        with open(os.path.join(REPO, "schema/capability-deps.schema.json"), encoding="utf-8") as fh:
            deps = json.load(fh)
        self.assertEqual(tuple(s["properties"]), capdeps.ANCHOR_KEYS)
        self.assertEqual(s["properties"]["anchors"]["propertyNames"]["pattern"], deps["$defs"]["fileLine"]["pattern"])
        obj = s["properties"]["anchors"]["additionalProperties"]["oneOf"][1]
        self.assertEqual(set(obj["properties"]), {"text", "offset"})


class Repository(unittest.TestCase):
    def test_the_committed_manifest_has_no_errors(self):
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            rc = capdeps.run(REPO, quiet=True)
        self.assertEqual(rc, 0, buf.getvalue()[-4000:])


if __name__ == "__main__":
    unittest.main()
