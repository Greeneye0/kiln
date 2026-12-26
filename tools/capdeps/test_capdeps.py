#!/usr/bin/env python3
"""Tests of tools/capdeps/capdeps.py: python3 -I -m unittest discover -s tools/capdeps -p 'test_*.py'"""
import contextlib
import io
import json
import os
import re
import subprocess
import sys
import tempfile
import unittest

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
import capdeps  # noqa: E402
import scopes  # noqa: E402

REPO = os.path.dirname(os.path.dirname(HERE))


def write(root, rel, text):
    p = os.path.join(root, rel)
    os.makedirs(os.path.dirname(p), exist_ok=True)
    with open(p, "w", encoding="utf-8", newline="\n") as fh:  # as the repository has them
        fh.write(text if isinstance(text, str) else json.dumps(text, indent=2))


def entry(**kw):
    e = {"kind": "sigdb-feature", "sides": ["server"], "producer": "kiln.items", "class": 1, "confidence": "checked",
         "evidence": ["native/services/items/items.cpp#g"]}
    e.update(kw)
    return e


ITEMS_CPP = "native/services/items/items.cpp"
ITEMS = ITEMS_CPP + "#g"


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
        self.anchors = {"native/services/items/items.cpp#g": ["void g()"]}  # None: no anchors file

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
            write(self.root, f"{capdeps.ANCHOR_DIR}/items.json", {"format": 2, "area": "items", "anchors": self.anchors})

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
        self.assertIn("capdeps: OK: 7 entries (class 1: 4, 2: 1, 3: 0, 4: 2), 1 citations (1 snippets), 0 errors, "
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
    def test_a_sigdb_file_the_core_would_not_load_is_an_error(self):
        write(self.root, "sigdb/symbols/client.d/bases.json", {"side": "client"})
        self.assertError('needs "format": 1')
        write(self.root, "sigdb/symbols/client.d/bases.json", {"format": 1, "side": "client"})
        self.assertEqual(self.run_check(), 0, self.out)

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

    def test_literals_cite_a_function(self):
        w = self.manifest["items.write"]["writes"][0]
        w["literals"] = [f"{ITEMS} kSize = 0xb20"]
        self.assertEqual(self.run_check(), 0, self.out)
        w["literals"] = ["0xb20"]
        self.assertError('literal "0xb20"')
        w["literals"] = ["native/services/items/nope.cpp#g kSize"]
        self.assertError("evidence native/services/items/nope.cpp#g: no such file")

    def test_a_read_may_name_its_literals_too(self):
        self.manifest["items.read"]["inputs"] = {"literals": [f"{ITEMS} out[0x24]"]}
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["inputs"] = {"literals": ["out[0x24]"]}
        self.assertError('literal "out[0x24]"')


class Format(Fixture):
    def test_evidence_names_a_function_of_a_real_file(self):
        self.manifest["items.read"]["evidence"] = [ITEMS_CPP]  # a whole file
        self.assertEqual(self.run_check(), 0, self.out)
        self.manifest["items.read"]["evidence"] = [f"{ITEMS_CPP}:2"]
        self.assertError(f"{ITEMS_CPP}:2 names a line, and lines move: cite the function, type, key or heading")
        self.manifest["items.read"]["evidence"] = ["native/services/items/nope.cpp#g"]
        self.assertError("no such file")
        self.manifest["items.read"]["evidence"] = ["see items.cpp"]
        self.assertError('"<repo path>#<function, type, key or heading>"')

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


TEXT = ('// items\nvoid g() { caps->report(owner, ks("items.equip_sets"), 1, 0, ks("")); }\n'
        'const char* k = "items.not_a_row";\n')


class Snippets(Fixture):
    """A citation names a function; its snippets are the code it was written for, and must still be inside."""

    def read(self, rel):
        with open(os.path.join(self.root, rel), encoding="utf-8") as fh:
            return fh.read()

    def code(self, text):
        write(self.root, ITEMS_CPP, text)

    def fix(self):
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            got = capdeps.fix(self.root, capdeps.source_cache(self.root))
        self.out = buf.getvalue()
        return got

    def anchors_now(self):
        return json.loads(self.read(f"{capdeps.ANCHOR_DIR}/items.json"))["anchors"]

    def test_code_may_move_and_be_indented_anew(self):
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])
        self.assertIn("1 citations (1 snippets)", self.out)
        self.code("// pad\n" * 19 + TEXT.replace("void g() {", "    void   g()   {"))
        self.assertEqual(self.run_check(), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_code_that_changed_is_an_error_until_someone_accepts_it(self):
        self.anchors = {ITEMS: ["void g()", 'ks("items.equip_sets"), 1']}
        self.code(TEXT.replace('"items.equip_sets"), 1', '"items.equip_sets"), 2'))
        self.assertError(f'evidence {ITEMS}: the cited code changed, "ks(\\"items.equip_sets\\"), 1" is no longer in it. Look whether the entry')
        self.assertTrue(any("items.base (and 6 more)" in e for e in self.errors()), self.out)  # once per citation
        self.assertEqual(self.fix()[0], 0)  # --fix never decides that
        self.assertEqual(self.run_check(write_files=False), 1, self.out)
        self.assertEqual(capdeps.accept(self.root, capdeps.source_cache(self.root), [ITEMS, "a.cpp#b"]), ["a.cpp#b"])
        self.assertEqual(self.anchors_now(), {ITEMS: ["void g()"]})
        self.assertEqual(self.run_check(write_files=False), 0, self.out)

    def test_a_renamed_function_is_an_error_that_fix_follows(self):
        self.anchors = {ITEMS: ['caps->report(owner, ks("items.equip_sets")']}
        self.code(TEXT.replace("void g()", "void report_sets()"))
        self.assertError(f"evidence {ITEMS}: {ITEMS_CPP} names nothing g; that code is in {ITEMS_CPP}#report_sets now (pipe fix capdeps")
        before = self.read("sigdb/capabilities/items.json")
        self.assertEqual(self.fix(), (1, 0, []))
        self.assertEqual(self.read("sigdb/capabilities/items.json"), before.replace(f'"{ITEMS}"', f'"{ITEMS_CPP}#report_sets"'))
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])

    def test_code_that_went_to_another_function_of_the_file(self):
        self.anchors = {ITEMS: ["the_cited_call(1, 2)"]}
        self.code("void other() {\n    the_cited_call(1, 2);\n}\n" + TEXT)
        self.assertError(f'the cited code changed, "the_cited_call(1, 2)" is no longer in it; that code is in {ITEMS_CPP}#other now')
        self.fix()
        self.assertEqual(set(self.anchors_now()), {f"{ITEMS_CPP}#other"})

    def test_code_in_two_places_is_not_guessed(self):
        self.anchors = {ITEMS: ["the_cited_call(1, 2)"]}
        self.code("void a() {\n    the_cited_call(1, 2);\n}\nvoid b() {\n    the_cited_call(1, 2);\n}\n")
        self.assertError(f"{ITEMS_CPP} names nothing g")
        self.assertFalse(any("is in" in e for e in self.errors()), self.out)
        self.assertEqual(self.fix()[0], 0)

    def test_a_citation_without_a_snippet_and_snippets_without_a_citation(self):
        self.anchors = {f"{ITEMS_CPP}#k": ["const char* k"]}
        self.assertError(f"evidence {ITEMS} has no snippet of the code it means")
        self.assertTrue(any(f"{ITEMS_CPP}#k: snippets of a citation the manifest does not have" in w for w in self.warns()), self.out)
        self.assertEqual(self.fix(), (0, 1, []))
        self.assertEqual(self.anchors_now(), {ITEMS: ["void g() { caps->report"]})

    def test_the_anchors_file_format(self):
        for bad in (5, "void g()", [], [""], ["void  g()"], [3]):
            self.anchors = {ITEMS: bad}
            self.assertError(f'{ITEMS}: "<file>#<name>": a list of snippets')
        self.anchors = {ITEMS: ["void g()"]}
        write(self.root, f"{capdeps.ANCHOR_DIR}/ghost.json", {"format": 2, "area": "ghost", "anchors": {}, "x": 1})
        self.assertError("no manifest sigdb/capabilities/ghost.json")
        self.assertError("unknown top-level keys ['x']")
        write(self.root, f"{capdeps.ANCHOR_DIR}/ghost.json", {"format": 2, "area": "other", "anchors": {}})
        self.assertError('"area" must be the file stem "ghost"')


class FromLines(Snippets):
    """--fix turns the citations of lines into names, the same on every branch."""
    CODE = ("// SPDX-License-Identifier: MIT\n// what this is\n\n// Says hello.\nvoid hello(int a) {\n    first_call(a);\n    if (a) {\n"
            "        second_call(a, 0x40);\n    }\n}\n\nstruct Row {\n    int size;\n    int count;\n};\nconstexpr int kLimit = 40;\n")

    def setUp(self):
        super().setUp()
        write(self.root, "native/a.cpp", self.CODE)

    def old(self, anchors):
        write(self.root, "sigdb/capabilities/items.json", {"format": 1, "area": "items", "capabilities": self.manifest})
        write(self.root, "sigdb/capabilities/not-rows.json", {"format": 1, "notRows": self.not_rows})
        write(self.root, f"{capdeps.ANCHOR_DIR}/items.json", {"format": 1, "area": "items", "anchors": {f"{ITEMS_CPP}:2": "void g()", **anchors}})

    def cited(self, name):
        return json.loads(self.read("sigdb/capabilities/items.json"))["capabilities"][name]

    def lines(self, *cites):
        for e in self.manifest.values():
            e["evidence"] = [f"{ITEMS_CPP}:2"]
        self.manifest["items.read"]["evidence"] = list(cites)

    def test_lines_become_names_and_two_of_one_function_become_one(self):
        self.lines("native/a.cpp:6", "native/a.cpp:7-8", "native/a.cpp:13", "native/a.cpp:12-15", "native/a.cpp:16", "native/a.cpp:1", "native/a.cpp:2")
        self.old({"native/a.cpp:6": "first_call(a);", "native/a.cpp:7-8": {"text": "second_call(a, 0x40)", "offset": 1}})
        self.assertEqual(self.run_check(write_files=False), 1)
        self.assertIn("it is from the time of line citations", self.out)
        self.assertEqual(self.fix(), (8, 0, []))
        self.assertEqual(self.cited("items.read")["evidence"], ["native/a.cpp#hello", "native/a.cpp#Row::size", "native/a.cpp#Row",
                                                                 "native/a.cpp#kLimit", "native/a.cpp"])
        now = self.anchors_now()
        self.assertEqual(now["native/a.cpp#hello"], ["first_call(a);", "second_call(a, 0x40)"])
        self.assertEqual(now["native/a.cpp"], ["// what this is"])  # the first line says nothing
        self.assertEqual(self.run_check(write_files=False), 0, self.out)
        self.assertEqual(self.warns(), [])
        text = self.read("sigdb/capabilities/items.json"), self.read(f"{capdeps.ANCHOR_DIR}/items.json")
        self.assertEqual(self.fix(), (0, 0, []))  # a second time changes nothing
        self.assertEqual((self.read("sigdb/capabilities/items.json"), self.read(f"{capdeps.ANCHOR_DIR}/items.json")), text)

    def test_a_line_whose_code_moved_is_found_by_its_old_snippet(self):
        self.lines("native/a.cpp:2")
        self.old({"native/a.cpp:2": "second_call(a, 0x40)"})
        self.fix()
        self.assertEqual(self.cited("items.read")["evidence"], ["native/a.cpp#hello"])

    def test_a_line_whose_code_is_gone_is_left_and_nothing_of_the_file_is_lost(self):
        self.lines("native/a.cpp:6", "native/a.cpp:5")
        self.old({"native/a.cpp:6": "a_call_that_is_gone()"})
        before = self.read(f"{capdeps.ANCHOR_DIR}/items.json"), self.read("sigdb/capabilities/items.json")
        rewritten, _, left = self.fix()
        self.assertEqual((rewritten, len(left)), (0, 1))
        self.assertIn('native/a.cpp:6: its code "a_call_that_is_gone()" is nowhere in the file', left[0])
        self.assertEqual((self.read(f"{capdeps.ANCHOR_DIR}/items.json"), self.read("sigdb/capabilities/items.json")), before)
        self.lines("native/a.cpp:60")
        self.old({})
        self.assertIn("native/a.cpp:60: the file has 16 lines", self.fix()[2][0])

    def test_an_old_snippet_that_reached_past_its_function_gets_one_inside(self):
        self.lines("native/a.cpp:10-12")
        self.old({"native/a.cpp:10-12": "}\n\nstruct Row {"})
        self.fix()
        self.assertEqual(self.anchors_now()["native/a.cpp#hello"], ["second_call(a, 0x40);"])
        self.assertEqual(self.run_check(write_files=False), 0, self.out)

    def test_a_range_over_several_things_is_named_after_what_holds_most_of_it(self):
        def body(name, n):
            return f"void {name}() {{\n" + "".join(f"    {name}_{i}();\n" for i in range(n)) + "}\n"
        many = "constexpr int kFirst = 1;\n" + body("small", 1) + body("large", 12) + "".join(body(f"f{i}", 3) for i in range(12))  # 78 lines
        write(self.root, "native/a.cpp", many)
        methods = "".join(f"    void M{i}() {{\n        call_{i}();\n    }}\n" for i in range(20))
        write(self.root, "managed/T.cs", "class Before { }\nclass Big {\n" + methods + "}\n" + "// after\n" * 100)
        write(self.root, "regmap/x.json", json.dumps({"first": 1, "more": {str(i): i for i in range(30)}}, indent=2))
        for cite, name in (("native/a.cpp:1-18", "native/a.cpp#large"),       # not kFirst, whose line is the first
                           ("native/a.cpp:19-48", "native/a.cpp"),            # six functions of five lines: none of them
                           ("native/a.cpp:10-65", "native/a.cpp"), ("regmap/x.json:1-34", "regmap/x.json"),  # the file
                           ("managed/T.cs:3-20", "managed/T.cs#Big"), ("managed/T.cs:7", "managed/T.cs#Big.M1")):
            with self.subTest(cite):
                src = capdeps.source_cache(self.root)(cite.split(":")[0])
                got, text = capdeps.from_line(src, capdeps.LINE_CITE.match(cite), None)
                self.assertEqual(capdeps.cite(src.path, got), name)
                self.assertTrue(src.inside(text, src.ranges(got)), text)

    def git(self, *words, code=0):
        r = subprocess.run(["git", "-C", self.root, "-c", "user.name=a", "-c", "user.email=a@example.org", "-c", "core.hooksPath=/dev/null",
                            "-c", "commit.gpgsign=false", *words], capture_output=True, text=True)
        self.assertEqual(r.returncode, code, r.stdout + r.stderr)

    def merged(self):
        """A branch with line citations, and a main line that has names and moved the code: the merge stops in both files."""
        self.lines("native/a.cpp:5")
        self.old({"native/a.cpp:5": "void hello(int a)"})
        self.git("init", "-q", "-b", "main")
        self.git("add", "-A")
        self.git("commit", "-qm", "lines")
        self.git("checkout", "-qb", "work")
        self.lines("native/a.cpp:5", "native/a.cpp:13")
        self.old({"native/a.cpp:5": "void hello(int a)", "native/a.cpp:13": "int size;"})
        self.git("commit", "-qam", "one more")
        self.git("checkout", "-q", "main")
        self.assertEqual(self.fix()[2], [])
        write(self.root, "native/a.cpp", self.CODE.replace("// Says hello.\n", "int first() {\n    return 1;\n}\n\n" * 3))
        self.git("commit", "-qam", "names, and the code moved")
        self.git("checkout", "-q", "work")
        self.git("merge", "-q", "main", code=1)
        return self.read("sigdb/capabilities/items.json")

    def resolve(self):
        self.lines("native/a.cpp#hello", "native/a.cpp:13")   # the branch's own line stays as it wrote it
        for e in self.manifest.values():
            e["evidence"] = [ITEMS if x == f"{ITEMS_CPP}:2" else x for x in e["evidence"]]
        write(self.root, "sigdb/capabilities/items.json", {"format": 1, "area": "items", "capabilities": self.manifest})

    def test_a_branch_may_convert_its_lines_after_the_merge_too(self):
        self.assertIn("<<<<<<<", self.merged())
        rewritten, _, left = self.fix()
        self.assertEqual((rewritten, len(left)), (0, 1))
        self.assertIn("items.json: not JSON", left[0])
        self.assertIn("<<<<<<<", self.read(f"{capdeps.ANCHOR_DIR}/items.json"))   # and nothing is lost
        self.resolve()
        self.assertEqual(self.fix()[::2], (1, []))
        self.assertEqual(self.cited("items.read")["evidence"], ["native/a.cpp#hello", "native/a.cpp#Row::size"])   # line 13 is another function now
        self.assertEqual(self.anchors_now()["native/a.cpp#hello"], ["void hello(int a)"])
        self.assertEqual(self.anchors_now()["native/a.cpp#Row::size"], ["int size;"])
        self.assertEqual(self.run_check(write_files=False), 0, self.out)

    def test_a_merge_where_one_side_changed_the_code_and_its_snippet(self):
        def side(text, snippet):
            write(self.root, ITEMS_CPP, text)
            self.anchors = {ITEMS: [snippet]}
            self.write_manifest()
            self.git("commit", "-qam", snippet)
        self.anchors = {ITEMS: ["void g()"]}
        self.write_manifest()
        self.git("init", "-q", "-b", "main")
        self.git("add", "-A")
        self.git("commit", "-qm", "base")
        self.git("checkout", "-qb", "work")
        side(TEXT.replace('"items.equip_sets"), 1', '"items.equip_sets"), 2'), 'ks("items.equip_sets"), 2')
        self.git("checkout", "-q", "main")
        side(TEXT, 'ks("items.equip_sets"), 1')
        self.git("checkout", "-q", "work")
        self.git("merge", "-q", "main", code=1)
        self.assertEqual(self.fix(), (0, 0, []))
        self.assertEqual(self.anchors_now(), {ITEMS: ['ks("items.equip_sets"), 2']})
        self.assertIn("only one side's snippets are still in it", self.out)
        self.anchors = {ITEMS: ["void g()", "a_call_that_is_gone()"]}   # without a merge --fix never decides that
        self.write_manifest()
        self.git("commit", "-qam", "merged")
        self.fix()
        self.assertEqual(self.anchors_now(), {ITEMS: ["void g()", "a_call_that_is_gone()"]})

    def test_a_merge_that_took_the_main_lines_snippets(self):
        self.merged()
        self.resolve()
        self.git("checkout", "--theirs", f"{capdeps.ANCHOR_DIR}/items.json")
        self.git("add", "-A")
        self.git("commit", "-qm", "merged")
        self.assertEqual(self.fix()[::2], (1, []))
        self.assertEqual(self.cited("items.read")["evidence"][1], "native/a.cpp#Row::size")

    def test_an_anchors_file_nobody_can_read_is_never_written_over(self):
        self.old({})
        self.fix()
        write(self.root, f"{capdeps.ANCHOR_DIR}/items.json", "<<<<<<< ours\n{}\n")
        self.assertIn("anchors/items.json: not JSON", self.fix()[2][0])
        with self.assertRaisesRegex(SystemExit, "put back the last good one"):
            capdeps.accept(self.root, capdeps.source_cache(self.root), [ITEMS])
        capdeps.accept(self.root, capdeps.source_cache(self.root), ["a.cpp#b"])   # no citation of this area
        self.assertEqual(self.read(f"{capdeps.ANCHOR_DIR}/items.json"), "<<<<<<< ours\n{}\n")

    def test_hooks_writes_and_literals_are_converted_too(self):
        self.manifest["items.write"]["writes"][0].update(at="native/a.cpp:8", literals=["native/a.cpp:8 0x40 (a.cpp:8)"])
        self.manifest["ui.frame"]["hooks"][0]["at"] = "native/a.cpp:5-10"
        self.old({})
        self.fix()
        w = self.cited("items.write")["writes"][0]
        self.assertEqual((w["at"], w["literals"]), ("native/a.cpp#hello", ["native/a.cpp#hello 0x40 (a.cpp:8)"]))
        self.assertEqual(self.cited("ui.frame")["hooks"][0]["at"], "native/a.cpp#hello")


class SourceText(unittest.TestCase):
    def test_the_first_line_with_a_unique_beginning_is_the_snippet(self):
        src = capdeps.Source("a.cpp", "}\n\nreturn true;\nreturn true;\n    bool unique_function_name(int x) {\nreturn true;\n")
        self.assertEqual(src.anchor(1, 6), ("bool unique_function_name", 5))

    def test_lines_no_snippet_of_their_own_can_name_take_the_lines_after_them(self):
        src = capdeps.Source("a.cpp", "}\nreturn true;\n}\nreturn true;\nint unique;\n")
        self.assertEqual(src.anchor(3, 3), ("}\nreturn true;\nint unique;", 3))
        self.assertEqual(src.lines_with("}\nreturn true;"), [1, 3])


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
        self.assertEqual(s["properties"]["format"]["const"], 2)
        self.assertEqual(s["properties"]["anchors"]["propertyNames"]["pattern"], deps["$defs"]["citation"]["pattern"])
        for good in ("a/b.cpp", "a/b.cpp#A::b", "a/b.json#ui/x.y"):
            self.assertTrue(re.search(deps["$defs"]["citation"]["pattern"], good) and capdeps.parse_cite(good), good)
        for bad in ("a/b.cpp:3", "a/b.cpp:3-4", "a/b.cpp#a b", "a b", "a/b.cpp#"):
            self.assertFalse(re.search(deps["$defs"]["citation"]["pattern"], bad) or capdeps.parse_cite(bad), bad)


class Repository(unittest.TestCase):
    def test_the_committed_manifest_has_no_errors(self):
        buf = io.StringIO()
        with contextlib.redirect_stdout(buf):
            rc = capdeps.run(REPO, quiet=True)
        self.assertEqual(rc, 0, buf.getvalue()[-4000:])


if __name__ == "__main__":
    unittest.main()
