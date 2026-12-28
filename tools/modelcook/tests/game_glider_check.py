#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""`kiln skeleton glider` against your installed game, for every glider it has. Reads the game, writes nothing but its report and glTF files under --out (they hold the game's data).

    python3 tools/modelcook/tests/game_glider_check.py template  the file of each glider: its joints, its flight, dive and leans; its own wing cooked back with "shapedInPose" and compared
    python3 tools/modelcook/tests/game_glider_check.py blender   the file into Blender, a wing built there, out through Blender's exporter and cooked, against Blender's vertices

Options: --game DIR, --out DIR (default $KILN_OUT/glidercheck), --against FILE: matrices of the flying pose from somewhere else, {"matrices": {"j0": 4x4 rest -> flight, glTF, in the wing's
own space}}, compared with the first glider's. Prints a summary; the details go to OUT/template.json.
"""
import argparse
import json
import math
import os
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path[:0] = [str(HERE), str(HERE.parent), str(HERE.parent.parent / "kfc"), str(HERE.parent.parent / "animcook")]

import run_blender_check as B  # noqa: E402
import skindeform as D  # noqa: E402
import test_skin as T  # noqa: E402
from cook import glider as G, skin as S, steps  # noqa: E402
from kfc import mesh as M  # noqa: E402
from kfc.archive import Kfc  # noqa: E402
from kfc.blob import Decoder  # noqa: E402
from kfc.refl import TypeDb  # noqa: E402

GAME = os.environ.get("KILN_GAME")  # a game folder copy (or --game); no installed-game default
MOVES = {"reference_fly", "reference_dive", "reference_lean_left", "reference_lean_right"}


def gliders(k, t):
    """The names of all of them: what `find` says when asked for one that is not there."""
    try:
        G.find(k, t, "no glider has this name")
    except steps.StepError as e:
        return str(e).rpartition("it has ")[2].split(", ")
    raise AssertionError("a glider of that name")


def hierarchy(k, t, guid):
    return G._value(k, t, guid, "keen::ModelHierarchyResource", "skeleton")[1]


def cooked_back(path, said, h):
    """The file's own wing under another name, cooked with the setting and posed as the game poses it: (the largest distance to where the file has it, warnings)."""
    doc, blob = T.glb_parts(path)
    shaped = D.gltf_posed(path)[:len(doc["meshes"][0]["primitives"])]
    doc["nodes"][0]["name"] = "my_wing"
    copy = path.with_name(path.stem + ".wing.glb")
    T.write_glb(copy, doc, blob)
    _, _, data, made, _, warnings = T.cook([copy], target=S.Target.from_game(h, said["skeleton"]), shaped=True)
    got = D.mirrored(D.cooked_posed(Decoder(T.TYPES).decode("keen::RenderModel", data), made, h, B.joints_of(path)))
    if [len(p) for p in got] != [len(p) for p in shaped]:
        return math.inf, warnings
    return D.max_distance(got, shaped), warnings


def against(file, path, h):
    """The largest distance between where the file's joints and another source's matrices of the same pose take a point: at each joint, and half a metre around it."""
    want = json.loads(Path(file).read_text())["matrices"]
    at_joint = around = 0.0
    for j, world in enumerate(B.joints_of(path)):
        bind = S._mirror(D._matrix43(h["skinToJointMatrices"][j]))
        mine, rest = D.mul(S._mirror(world), bind), M._inv_affine(bind)
        for at in ((0, 0, 0), (0.5, 0, 0), (0, 0.5, 0), (0, 0, 0.5)):
            p = tuple(rest[r][3] + at[r] for r in range(3))
            off = math.dist(D.apply(mine, p), D.apply(want[f"j{j}"], p))
            if any(at):
                around = max(around, off)
            else:
                at_joint = max(at_joint, off)
    return {"at_a_joint_m": at_joint, "half_a_metre_away_m": around}


def cmd_template(a, k, t):
    rows = []
    for i, name in enumerate(gliders(k, t)):
        path = a.out / f"{name}.glb"
        said = G.reference(k, t, path, name)
        h = hierarchy(k, t, said["skeleton"])
        off, warnings = cooked_back(path, said, h)
        ok = off < 5e-4 and not warnings and MOVES <= set(said["animations"]) and said["body_parts"] > 0
        row = dict(said, cooked_back_off_by_m=off, warnings=warnings)
        if a.against and i == 0:
            row["against"] = against(a.against, path, h)
            ok = ok and row["against"]["at_a_joint_m"] < 0.005 and row["against"]["half_a_metre_away_m"] < 0.01
        rows.append(dict(row, ok=ok))
        print(f"{name}: {said['joints']} joints, {len(said['named'])} with a name; {', '.join(said['animations'])}; a body of {said['body_parts']} parts; the loop of {said['loop_frames']} frames "
              f"moves a joint by up to {said['loop_moves_joints_up_to_m'] * 1000:.0f} mm; its wing cooked back within {off * 1000:.3f} mm: {'ok' if ok else 'FAILED'}")
        for more in warnings + ([f"against the other numbers: {row['against']}"] if "against" in row else []):
            print("  ", more)
    (a.out / "template.json").write_text(json.dumps(rows, indent=1) + "\n")
    return 0 if rows and all(r["ok"] for r in rows) else 1


def cmd_blender(a, k, t):
    path = a.out / "blender.glb"
    said = G.reference(k, t, path)
    return B.glider(path, hierarchy(k, t, said["skeleton"]), said["skeleton"], a.out)


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("command", choices=("template", "blender"))
    ap.add_argument("--game", default=GAME, required=GAME is None, help="a copy of the game folder (or KILN_GAME)")
    ap.add_argument("--out", type=Path, default=Path(os.environ.get("KILN_OUT", ".")) / "glidercheck")
    ap.add_argument("--against")
    a = ap.parse_args()
    a.out.mkdir(parents=True, exist_ok=True)
    return {"template": cmd_template, "blender": cmd_blender}[a.command](a, Kfc(a.game), TypeDb.from_exe(Path(a.game) / "enshrouded.exe"))


if __name__ == "__main__":
    sys.exit(main())
