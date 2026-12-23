"""The examples of docs/kiln/modding/make-a-creature.md, creature-turns.md and the layer with states of animations.md cook, with
stand-in figures for the reader's files.
No game: skeletons, clips and graphs; a model needs the game and is left out (--no-dispatch)."""
import json
import re
import struct
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[2]
sys.path.insert(0, str(HERE.parent / "samples"))
import make_golem  # noqa: E402

DOCS = ROOT / "docs" / "kiln" / "modding"


def examples(page):
    return [json.loads(m) for m in re.findall(r"^```json\n(.*?)^```", (DOCS / page).read_text(encoding="utf-8"), re.M | re.S)]


def example(page, heading):
    """The first ```json block below a heading (other blocks of the page are fragments)."""
    text = (DOCS / page).read_text(encoding="utf-8").split(f"\n{heading}\n", 1)[1]
    return json.loads(re.search(r"^```json\n(.*?)^```", text, re.M | re.S).group(1))


def names(v, out):
    """Every clip a block's animation names: its strings, and the "clip" of its dicts and blends."""
    if isinstance(v, str):
        out.add(v)
    elif isinstance(v, dict):
        if "clip" in v:
            out.add(v["clip"])
        if "blend" in v:
            for item in v["blend"]["clips"].values():
                names(item, out)


def glb(path, clips=None):
    """make_golem's figure; with `clips`, these animations in place of its own, each a second of one arm."""
    doc, blob = make_golem.build()
    if clips:
        w = make_golem.Writer()
        w.blob, w.views, w.accessors = bytearray(blob), doc["bufferViews"], doc["accessors"]
        arm = next(i for i, n in enumerate(doc["nodes"]) if n.get("name") == "arm_r")
        anims = []
        for k, name in enumerate(sorted(clips)):
            at = w.add(w.floats([0.0, 0.5, 1.0]), 5126, "SCALAR", 3, None, [0.0], [1.0])
            turn = w.add(w.floats([c for a in (0.0, 5.0 + k, 0.0) for c in make_golem.arm_rot("arm_r", a)]), 5126, "VEC4", 3)
            anims.append({"name": name, "samplers": [{"input": at, "output": turn, "interpolation": "LINEAR"}],
                          "channels": [{"sampler": 0, "target": {"node": arm, "path": "rotation"}}]})
        doc["animations"], doc["buffers"], blob = anims, [{"byteLength": len(w.blob)}], bytes(w.blob)
    js = json.dumps(doc).encode()
    js += b" " * (-len(js) % 4)
    blob += b"\0" * (-len(blob) % 4)
    path.write_bytes(struct.pack("<III", 0x46546C67, 2, 28 + len(js) + len(blob)) + struct.pack("<II", len(js), 0x4E4F534A) + js
                     + struct.pack("<II", len(blob), 0x004E4942) + blob)


class DocsExamples(unittest.TestCase):
    def cook(self, blocks, recipe=None):
        root = Path(tempfile.mkdtemp())
        self.addCleanup(__import__("shutil").rmtree, root, True)
        for d in ("assets", "blocks", "models"):
            (root / d).mkdir()
        (root / "kiln.mod.json").write_text('{ "id": "elk-mod", "version": "1.0.0" }')
        (root / "blocks" / "elk.json").write_text(json.dumps(blocks))
        (root / "assets" / "cook.json").write_text(json.dumps(recipe or {"format": 1, "tool": "animcook", "out": "cooked", "steps": []}))
        for body in blocks.get("bodies", {}).values():
            glb(root / body["model"])
        for a in blocks["animations"].values():
            clips = set()
            for field, v in a.items():
                if field == "states":
                    for state in v.values():
                        names(state, clips)
                elif field == "layers":
                    for ly in v:
                        names({k: ly[k] for k in ("clip", "blend") if k in ly}, clips)
                        for entry in [ly.get("reference"), *ly.get("states", {}).values()]:
                            names(entry, clips)
                elif field != "clips":
                    names(v, clips)
            glb(root / a["clips"], clips)
        r = subprocess.run([sys.executable, str(HERE.parent / "animcook.py"), "--no-game", "recipe", str(root / "assets" / "cook.json"),
                            "--update-manifest", "--no-dispatch"], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        return root, r.stdout

    def test_the_creature_of_make_a_creature_cooks(self):
        blocks, recipe = examples("make-a-creature.md")
        root, _ = self.cook(blocks)
        self.assertEqual(sorted(p.name for p in (root / "assets" / "cooked").glob("graph_*.bin")), ["graph_elk-moves.bin"])

    def test_its_clips_step_with_footfalls_cooks(self):
        blocks, recipe = examples("make-a-creature.md")
        root, said = self.cook(blocks, recipe)
        self.assertTrue((root / "assets" / "cooked" / "clip_elk.walk.events.bin").exists(), said)

    def test_the_layer_with_states_of_its_own_cooks(self):
        blocks = example("animations.md", "#### A layer with states of its own")
        root, said = self.cook(blocks)
        side = json.loads((root / "assets" / "cooked" / "drake-moves.graph.json").read_text())
        self.assertTrue((root / "assets" / "cooked" / "graph_drake-moves.bin").exists(), said)
        self.assertEqual(len(side["floatInputs"]), 1, "the layer's bank; the states here read no number")

    def test_the_creature_that_turns_cooks(self):
        (blocks,) = examples("creature-turns.md")
        root, said = self.cook(blocks)
        self.assertTrue((root / "assets" / "cooked" / "graph_elk-moves.bin").exists(), said)


if __name__ == "__main__":
    unittest.main()
