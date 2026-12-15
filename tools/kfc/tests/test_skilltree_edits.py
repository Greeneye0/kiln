# SPDX-License-Identifier: MIT
"""kiln#236 on the game's own SkillTreeResource: edits of game nodes in place (native/services/skills/tree.cpp, compiled here for Linux
like test_skilltree_slots.py), read back by kfc's reflection decoder (a second reader of the bytes the game would load), and the login
guard's repair of a saved character against the edited tree (save_repair.h).

    KILN_GAME=<client folder copy> python3 -m unittest discover -s tools/kfc/tests -p test_skilltree_edits.py

Needs a client folder copy with enshrouded.exe and its .kfc files (skips without it) and a C++20 compiler.
"""
import json
import subprocess
import sys
import unittest
import uuid
from contextlib import closing
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
sys.path.insert(0, str(HERE.parents[0]))
import test_skilltree_slots as slots  # noqa: E402
from kfc.archive import Kfc, ResourceKey  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

def val(x):
    """A reflected id ({"value": n}) or a plain number."""
    return x["value"] if isinstance(x, dict) else x


# the issue's own example (kiln#236): re-lay out a node and hide another
EDIT = {"node": "0x81d8b64f", "position": [3047, 4256], "links": ["0xd9c5f716"], "maxLevel": 3, "cost": 2}
HIDE = {"node": "0xbb3cba58", "hidden": True}


@unittest.skipUnless(slots.GAME is not None and list(slots.GAME.glob("*.kfc")), "no client folder copy: set KILN_GAME")
class Edits(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.exe = slots.compile_cli()
        cls.types = TypeDb.from_exe(slots.GAME / "enshrouded.exe")
        with closing(Kfc(slots.GAME)) as kfc:
            data = kfc.read(ResourceKey(slots.TREE, cls.types.get("keen::SkillTreeResource")["hash"], 0))
        cls.res = slots.OUT / "tree.bin"
        cls.res.write_bytes(data)
        cls.vanilla = cls.decode(data)

    @classmethod
    def decode(cls, data):
        return Decoder(cls.types).decode("keen::SkillTreeResource", data)

    def build(self, defs, *flags):
        f = slots.OUT / "edit-defs.json"
        f.write_text(json.dumps(defs))
        built = slots.OUT / "edit-built.bin"
        r = subprocess.run([str(self.exe), str(self.res), str(f), *(flags or ("--shadow",)), str(built)], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        return json.loads(r.stdout), self.decode(built.read_bytes())

    @staticmethod
    def node(tree, nid):
        return next((n for n in tree["nodes"] if val(n["id"]) == nid), None)

    @staticmethod
    def linked(tree, nid):
        ends = [(val(l["sourceNode"]), val(l["targetNode"])) for l in tree["links"]]
        return sorted({s if t == nid else t for s, t in ends if nid in (s, t)})

    def test_the_issues_example(self):
        r, tree = self.build([{"mod": "spellblade", "edit": EDIT}, {"mod": "spellblade", "edit": HIDE}])
        self.assertTrue(r["verify"]["ok"], r["verify"])
        self.assertEqual(len(tree["nodes"]), len(self.vanilla["nodes"]) - 1, "one node hidden")
        self.assertIsNone(self.node(tree, 0xbb3cba58), "0xbb3cba58 is not in the tree (the page draws it no more)")
        n = self.node(tree, 0x81d8b64f)
        self.assertEqual((round(n["uiPosition"]["x"]), round(n["uiPosition"]["y"])), (3047, 4256))
        self.assertEqual((n["maxLevel"], n["costs"]), (3, 2))
        self.assertEqual(n["levelIndex"], 91, "the first level slot the game leaves free")
        self.assertEqual(self.linked(tree, 0x81d8b64f), [0xd9c5f716], "its links are exactly the one given")
        self.assertTrue(r["repair"])
        # every link list names links of the tree, in both of its nodes
        ids = {val(l["id"]): l for l in tree["links"]}
        for node in tree["nodes"]:
            for lid in node["incomingLinks"]:
                self.assertEqual(val(ids[val(lid)]["targetNode"]), val(node["id"]))
            for lid in node["outgoingLinks"]:
                self.assertEqual(val(ids[val(lid)]["sourceNode"]), val(node["id"]))
        # the rest of the game's nodes are as they were
        for v in self.vanilla["nodes"]:
            if val(v["id"]) in (0x81d8b64f, 0xbb3cba58, 0xd9c5f716, 0x52125458, 0xab7d6537, 0x447ef6da, 0xd95cba03):
                continue
            self.assertEqual({k: x for k, x in self.node(tree, val(v["id"])).items() if k not in ("incomingLinks", "outgoingLinks")},
                             {k: x for k, x in v.items() if k not in ("incomingLinks", "outgoingLinks")})

    def test_a_save_from_before_the_edit_is_repaired_not_reset(self):
        # a character that took the branch of root 0x52125458: 0x81d8b64f, then 0xab7d6537 after it (level 2 of 3); and 0xa598792e 3/3
        # elsewhere. The edit hangs 0x81d8b64f on 0xd9c5f716 only: both are cut off from every root, and only they go
        vanilla, _ = self.build([])
        saved = [["0x81d8b64f", 1], ["0xab7d6537", 2], ["0xa598792e", 3]]
        r, _ = self.build([{"mod": "spellblade", "edit": EDIT}, {"mod": "spellblade", "edit": HIDE}, {"list": saved}])
        self.assertEqual(sorted(r["plans"][0]["strip"]), ["0x81d8b64f", "0xab7d6537"])
        self.assertEqual(r["plans"][0]["levels"], [])
        # with the path to 0xd9c5f716 taken (0x994d15dc's branch), 0x81d8b64f and what hangs on it are reached again
        r, _ = self.build([{"mod": "spellblade", "edit": EDIT}, {"list": self.path_to(0x994d15dc) +
                                                                   [["0x994d15dc", 1], ["0xd9c5f716", 1], ["0x81d8b64f", 1]]}])
        self.assertEqual(r["plans"][0]["strip"], [], r["plans"][0])
        lowered, _ = self.build([{"mod": "m", "edit": {"node": "0xa598792e", "maxLevel": 1}}, {"list": [["0xa598792e", 3]]}])
        self.assertEqual(lowered["plans"][0]["levels"], [["0xa598792e", 1]], "a level above the new maxLevel is cut to it")
        self.assertFalse(vanilla["repair"])
        # the game's own tree, unedited, judged by the same walk: every saved path of the game is reached
        r, _ = self.build([{"mod": "m", "edit": {"node": "0xa598792e", "maxLevel": 3}}, {"list": self.path_to(0xd9c5f716) + [["0xd9c5f716", 1]]}])
        self.assertEqual(r["plans"][0], {"strip": [], "levels": []})

    def test_a_save_made_under_edits_is_repaired_when_the_mod_is_gone(self):
        # under the mod: 0xab7d6537 hangs on 0x07fdab40 (next to root 0xe2ba2f53) and 0xa598792e has 5 levels; a character took both
        saved = [["0x07fdab40", 1], ["0xab7d6537", 1], ["0xa598792e", 5]]
        edits = [{"mod": "m", "edit": {"node": "0xab7d6537", "links": ["0x07fdab40"]}}, {"mod": "m", "edit": {"node": "0xa598792e", "maxLevel": 5}}]
        r, _ = self.build(edits + [{"list": saved}])
        self.assertEqual(r["plans"][0], {"strip": [], "levels": []}, "valid under the mod's edits")
        # the mod is gone: the game's own tree, which the login guard repairs against as well (not the game's reset of the whole tree)
        game, _ = self.build([{"list": saved}])
        self.assertFalse(game["repair"])
        self.assertEqual(game["plans"][0], {"strip": ["0xab7d6537"], "levels": [["0xa598792e", 3]]},
                         "only what the game's tree no longer allows goes: 0xab7d6537 (cut off again) and the levels above 3")

    def test_the_layout_digest(self):
        game, _ = self.build([])
        same, _ = self.build([{"mod": "m", "edit": {"node": "0x81d8b64f", "position": [3047, 4256], "cost": 2}}])
        self.assertEqual(game["layout"], same["layout"])
        self.assertEqual(same["vanillaClients"], "", "places and costs: a client without Kiln reads the masks right")
        moved, _ = self.build([{"mod": "m", "edit": HIDE}])
        self.assertNotEqual(moved["layout"], game["layout"])
        self.assertIn("hidden", moved["vanillaClients"])

    def path_to(self, nid):
        """Unlocked nodes (level 1) on a shortest path from a root to `nid`'s neighbour, through the game's links either way."""
        roots = [val(n["id"]) for n in self.vanilla["nodes"] if n["type"] in ("Root", 0)]
        adj = {}
        for l in self.vanilla["links"]:
            a, b = val(l["sourceNode"]), val(l["targetNode"])
            adj.setdefault(a, []).append(b)
            adj.setdefault(b, []).append(a)
        prev, todo = {r: None for r in roots}, list(roots)
        while todo:
            cur = todo.pop(0)
            for nb in adj.get(cur, []):
                if nb not in prev:
                    prev[nb] = cur
                    todo.append(nb)
        out, cur = [], prev[nid]
        while cur is not None and cur not in roots:
            out.append([f"0x{cur:08x}", 1])
            cur = prev[cur]
        return out

    def test_hiding_game_nodes_frees_native_slots(self):
        both = slots.nodes_of(slots.ROOT / "mods/samples/SkillTreeSample/skills/sample.json", "skilltreesample") + \
            slots.nodes_of(slots.ROOT / "mods/tests/skills-test/skills/test.json", "skills-test")
        before, _ = self.build(both)
        hide = [{"mod": "trim", "edit": {"node": n, "hidden": True}} for n in ("0xbb3cba58", "0xd9c5f716")]
        after, tree = self.build(both + hide)
        self.assertEqual(after["shadowNodes"], before["shadowNodes"] - 2, "two hidden game nodes: two more native slots")
        self.assertTrue(after["verify"]["ok"], after["verify"])
        native = sum(1 for n in after["nodes"] if n["state"] == 1 and not n["shadow"])
        self.assertEqual(after["vanilla"] - 2 + native, 256)
        self.assertEqual(len(tree["nodes"]), after["nodeCount"])

    def test_tooltip_values_without_an_effect(self):
        r, tree = self.build([{"mod": "spellblade", "node": {
            "guid": "b659ac6b-7ab5-448a-be69-df13151e07ff", "name": "rune_edge",
            "entry": True, "position": [7000, 4300], "maxLevel": 3,
            "texts": {"*": {"name": "Rune Edge", "description": "<b>%k</b> damage.", "perLevel": "%k per level"}},
            "tooltipValues": [{"perLevel": 0.04, "format": "percent"}]}}])
        self.assertTrue(r["verify"]["ok"], r["verify"])
        self.assertTrue(r["nodes"][0]["shadow"])
        n = self.node(tree, int(r["nodes"][0]["id"], 16))
        self.assertEqual(n["maxLevel"], 3)
        self.assertEqual(n["impactReference"], str(uuid.UUID(int=0)))
        self.assertEqual(n["configValues"], {"simple": [], "scaled": []})
        self.assertEqual(n["uiValues"], [])
        self.assertEqual(len({val(n[k]) for k in ("name", "description", "perLevelEffectDescription")} - {0}), 3)

    def test_a_mod_section_is_drawn_from_its_own_entry(self):
        def g(name):
            return str(uuid.uuid5(uuid.NAMESPACE_DNS, "kiln236." + name))
        section = [{"mod": "spellblade", "node": {"guid": g("start"), "name": "sb_start", "entry": True, "position": [7000, 4300], "like": "0xcfa5985b", "cost": 1}},
                   {"mod": "spellblade", "node": {"guid": g("edge"), "name": "sb_edge", "from": ["sb_start"], "like": "0xa598792e", "cost": 2}},
                   {"mod": "spellblade", "node": {"guid": g("str"), "name": "sb_str", "from": ["sb_edge"], "cost": 1,
                                                  "attribute": "64810163-59a0-4b55-82b9-5bb6290b22d7", "amount": 2}}]
        r, tree = self.build(section)
        self.assertTrue(all(n["shadow"] and n["state"] == 1 for n in r["nodes"]), r["nodes"])
        self.assertTrue(r["verify"]["ok"], r["verify"])
        start = self.node(tree, int(r["nodes"][0]["id"], 16))
        self.assertNotIn(start["type"], ("Root", 0))
        # The page gets a real incoming root link. Native walks still stop at the root.
        incoming = [link for link in tree["links"] if val(link["targetNode"]) == val(start["id"])]
        self.assertEqual(len(incoming), 1)
        root = self.node(tree, val(incoming[0]["sourceNode"]))
        self.assertIn(root["type"], ("Root", 0))
        self.assertEqual([val(x) for x in start["incomingLinks"]], [val(incoming[0]["id"])])
        self.assertNotIn(val(incoming[0]["id"]), [val(x) for x in root["outgoingLinks"]])
        self.assertEqual(self.linked(tree, val(start["id"])), sorted([val(root["id"]), int(r["nodes"][1]["id"], 16)]))
        off, _ = self.build(section, "--no-shadow")
        self.assertTrue(all(n["state"] == 2 for n in off["nodes"]), "no shadow table: the section is refused")


if __name__ == "__main__":
    unittest.main()
