#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""tools.material_snapshot (ToolMaterials.TrySnapshot) on a dedicated lab server, against ground truth, with two lab bots.

  python3 -I tools/labbot/verify_tool_materials.py [PORT] [--out DIR]   (defaults: $KILN_LAB_PORT, $KILN_LAB_OUT)

Needs a running disposable lab (policy "any", a labPort) with the mods labbot-test and tool-materials-test, and a world.
Bot A joins in the "admin" group (CanAccessInventories), bot B in the "least" group (the script checks that this group
lacks it). A runs every `tm` command (the mod answers only a live lab bot); B's snapshot is read as `tm snap <B>`.

Checks, each printed as one JSON line {"check": ..., ...}; the first failure exits non-zero with the evidence:
  capability   tools.material_snapshot is available on the dedicated server once a family exists
  setup        a base (its own or a transient Flame Altar), two Magic chests and an ordinary chest with known counts
  A inside     rows = the pool (rubble, cell 8, 16 voxels), backpack = its kit + what A was given (= Items.Read = the bot's
               own inventory), Magic chests = the base's list A sum; the ordinary chest's 999 and the stone never count
  B no access  B stands in the same base: backpack = its own, Magic chests a known 0, because its live BasicPlayerInfos
               bit is clear (the base's stock is not empty: the zero is the access rule)
  changes      a Magic chest +5 and -3 change only A's chest count and its revision; the ordinary chest +100 changes
               nothing; a backpack +2 changes only the backpack count
  outside      A outside every base: Magic chests a known 0, backpack unchanged; back inside: the base's sum again
  not a tool   the family's brush or the pool item as the tool: false
  left         B leaves: its snapshot is refused at once; B logs in again (same name): available, a new revision, the old
               entity refused
Recorded, not judged (a bot has no client): the selection fields (a bot sends no terrain-material choice).
Cleanup: `tm cleanup` removes the placed props (and a spawned altar), the bots leave; the lab itself is disposable.
"""
import argparse
import json
import os
from pathlib import Path
import sys
import time

sys.path.insert(0, str(Path(__file__).resolve().parent))  # -I leaves the script's directory off sys.path
from labbot import Lab, LabBotError  # noqa: E402
from verify_ride_inputs import fixture_bot, report, wait_for  # noqa: E402

RUBBLE = "Build_TerrainMaterial_T1_Rubble"
STONE = "Build_TerrainMaterial_T1_Stone"
SETTLE = 1.0  # seconds: dozens of server steps, several 4-step refreshes; checks then poll up to 12 s


def tm(bot, line):
    """Runs `tm line` as the bot; returns the reply's JSON."""
    rep = bot.command("tm " + line)
    if not rep.get("done") or not rep.get("found") or rep.get("denied"):
        raise AssertionError(f"tm {line}: {rep}")
    parts = []
    for text in rep.get("output", []):
        if "tm refused" in text:
            raise AssertionError(f"tm {line}: {text}")
        if text.startswith("tm "):
            assert text.endswith("|"), f"tm {line}: truncated output: {text}"
            parts.append(text[3:-1])
    assert parts, f"tm {line}: no reply line: {rep}"
    answer = json.loads("".join(parts))
    assert "error" not in answer, f"tm {line}: {answer}"
    return answer


def step_result(a, name, seconds=120):
    """Polls `tm state` until the async step `name` ended; returns its result (raises on its error)."""
    state = wait_for(lambda: tm(a, "state"), lambda s: isinstance(s.get(name), dict), f"tm {name} did not end",
                     seconds=seconds)
    result = state[name]
    if "error" in result:
        raise AssertionError(f"tm {name}: {result['error']}")
    return result


def row(snap):
    rows = snap.get("rows") or []
    assert len(rows) == 1, f"one pool entry expected: {snap}"
    return rows[0]


def verify_counts(sample, actor, setup, backpack, chests, *, inside=True, access=True):
    r, truth = row(sample), sample["truth"]
    assert sample["actor"] == actor.entity and sample["tool"] == setup["tool"], sample
    assert sample["session"] and sample["revision"] and sample["cap"]["state"] == "Available", sample
    assert (r["item"], r["cell"], r["rate"]) == (setup["rubble"], 8, 16), sample
    assert truth["access"]["in_game"] and truth["access"]["live_bit"] is access, truth
    assert truth["base_id"] == (setup["base_id"] if inside else None), truth
    assert r["backpack"] == truth["backpack_rubble"] == actor.count(RUBBLE) == backpack, sample
    assert truth["storage_rubble"] == chests, truth
    assert r["chests"] == (chests if access else 0), sample


def change_chest(a, which, delta, expected):
    tm(a, f"chest {which} {delta}")
    result = step_result(a, "chest")
    assert result["status"] == "Done" and result["done"] == abs(delta) and result["now"] == expected, result


def snap(a, entity=None):
    return tm(a, "snap" if entity is None else f"snap {entity}")


def until(a, entity, predicate, description):
    """The snapshot of `entity` once `predicate` holds (the producer refreshes every 4 server steps)."""
    time.sleep(SETTLE)
    return wait_for(lambda: snap(a, entity), predicate, description)


def main():
    args = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    env_port = os.environ.get("KILN_LAB_PORT")
    args.add_argument("port", type=int, nargs="?" if env_port else None, default=int(env_port) if env_port else None)
    args.add_argument("--out", default=os.environ.get("KILN_LAB_OUT"),
                      help="also write every check to DIR/tool-materials.jsonl (default: $KILN_LAB_OUT)")
    opts = args.parse_args()
    if opts.out:
        os.makedirs(opts.out, exist_ok=True)
        with open(os.path.join(opts.out, "tool-materials.jsonl"), "w") as out:
            run(opts.port, out)
    else:
        run(opts.port, None)


def run(port, out):

    def check(name, **fields):
        report(name, **fields)
        if out:
            out.write(json.dumps(dict(check=name, **fields), sort_keys=True) + "\n")
            out.flush()

    tag = str(int(time.time()) % 100000)
    with Lab(port, name="tool-materials-driver") as lab:
        check("lab", status=lab.status())
        a = b = None
        setup_ran = False
        try:
            a = fixture_bot(lab, f"TM Alder {tag}", group="admin")
            b = fixture_bot(lab, f"TM Birch {tag}", group="least")
            eb = b.entity
            assert eb and a.entity and eb != a.entity, "two different live players required"
            first = wait_for(lambda: snap(a), lambda s: s["cap"]["state"] == "Available" and s["ok"],
                             "tools.material_snapshot is not available with a family defined", seconds=60)
            check("capability", cap=first["cap"], snapshot=first)

            setup_ran = True
            tm(a, "setup")
            s = step_result(a, "setup")
            check("setup", setup=s)
            assert s["outside"] is not None, f"no spot outside every base near {s['inside']}"
            before = s["base_rubble_before"]
            assert s["base_rubble_after"] == before + 23, f"the base's list A gained {s['base_rubble_after'] - before}, not 23"
            inside, outside = s["inside"], s["outside"]
            b.move_to(inside[0] + 1, inside[1], inside[2] + 1)
            # What each bot carries already (a new character's kit): the checks add to it.
            a0, a0s, b0 = a.count(RUBBLE), a.count(STONE), b.count(RUBBLE)
            check("baseline", a_rubble=a0, a_stone=a0s, b_rubble=b0, base_rubble=before)
            a.give(RUBBLE, 15)
            a.give(STONE, 4)
            b.give(RUBBLE, 3)

            # A: both sources, apart; the ordinary chest and the stone never count.
            sa = until(a, None, lambda x: x["ok"] and row(x)["backpack"] == a0 + 15 and row(x)["chests"] == before + 23,
                       "A's snapshot does not show 15 more in the backpack and the base's 23 more in the Magic chests")
            t = sa["truth"]
            verify_counts(sa, a, s, a0 + 15, before + 23)
            assert (t["magic1_rubble"], t["magic2_rubble"]) == (20, 3), t
            assert t["access"]["group_bit"] and t["access"]["live_bit"], t["access"]
            assert t["plain_rubble"] == 999 and t["backpack_stone"] == a0s + 4 and t["storage_stone"] >= 5, t
            assert all(x["item"] != s["stone"] for x in sa["rows"]), sa["rows"]
            check("A inside, with access", snapshot=sa)

            # B: in the same base, without CanAccessInventories: its backpack, and a known 0 for the chests.
            sb = until(a, eb, lambda x: x["ok"] and row(x)["backpack"] == b0 + 3, "B's snapshot does not show its 3 rubble")
            tb = sb["truth"]
            if tb["access"]["live_bit"] or tb["access"]["group_bit"]:
                raise AssertionError("precondition: the lab's least-rights user group grants canAccessInventories; give "
                                     f"one group no inventory access (enshrouded_server.json userGroups): {tb['access']}")
            assert tb["base_id"] == t["base_id"] and tb["storage_rubble"] > 0, f"B is not in A's stocked base: {tb}"
            assert row(sb)["chests"] == 0, f"B has no inventory access, yet counts Magic chests: {sb}"
            verify_counts(sb, b, s, b0 + 3, before + 23, access=False)
            check("B in the base, no access", snapshot=sb)

            # Changes: each source moves alone; the ordinary chest moves nothing.
            rev = sa["revision"]
            change_chest(a, 1, 5, 25)
            sa = until(a, None, lambda x: x["ok"] and row(x)["chests"] == before + 28, "Magic chest 1 +5 not seen")
            assert row(sa)["backpack"] == a0 + 15 and sa["revision"] > rev, sa
            rev = sa["revision"]
            verify_counts(sa, a, s, a0 + 15, before + 28)
            check("Magic chest +5", snapshot=sa)
            change_chest(a, 2, -3, 0)
            sa = until(a, None, lambda x: x["ok"] and row(x)["chests"] == before + 25, "Magic chest 2 -3 not seen")
            assert sa["revision"] > rev, sa
            rev = sa["revision"]
            verify_counts(sa, a, s, a0 + 15, before + 25)
            check("Magic chest -3", snapshot=sa)
            change_chest(a, 0, 100, 1099)
            time.sleep(SETTLE)
            sa = snap(a)
            assert sa["ok"] and row(sa)["chests"] == before + 25 and sa["revision"] == rev, sa
            assert sa["truth"]["plain_rubble"] == 1099, sa["truth"]
            verify_counts(sa, a, s, a0 + 15, before + 25)
            check("ordinary chest +100 counts nowhere", snapshot=sa)
            a.give(RUBBLE, 2)
            sa = until(a, None, lambda x: x["ok"] and row(x)["backpack"] == a0 + 17, "backpack +2 not seen")
            assert row(sa)["chests"] == before + 25 and sa["revision"] > rev, sa
            verify_counts(sa, a, s, a0 + 17, before + 25)
            check("backpack +2", snapshot=sa)

            # Outside every base: a known 0 for the chests; back inside: the base's sum.
            a.move_to(*outside)
            sa = until(a, None, lambda x: x["ok"] and x["truth"]["base_id"] is None and row(x)["chests"] == 0,
                       "outside the base, A's chests are not a known 0")
            assert row(sa)["backpack"] == a0 + 17, sa
            verify_counts(sa, a, s, a0 + 17, 0, inside=False)
            check("A outside every base", snapshot=sa)
            a.move_to(*inside)
            sa = until(a, None, lambda x: x["ok"] and row(x)["chests"] == before + 25, "back inside, the chests are not counted")
            verify_counts(sa, a, s, a0 + 17, before + 25)
            check("A back inside", snapshot=sa)

            for which in ("brush", "item"):
                n = tm(a, f"tool {which}")
                assert n["ok"] is False and n["rows"] is None, n
                check(f"the {which} is not a tool", result=n)

            # Leaving and a new login.
            old = sb
            b.leave()
            gone = snap(a, eb)
            assert gone.get("left") and gone["ok"] is False and gone["rows"] is None, gone
            check("B left: refused at once", snapshot=gone)
            b = fixture_bot(lab, f"TM Birch {tag}", group="least")  # the same name: the same account, a new login
            eb2 = b.entity
            b.move_to(inside[0] + 1, inside[1], inside[2] + 1)
            sb = until(a, eb2, lambda x: x["ok"], "B's new login has no snapshot")
            assert row(sb)["chests"] == 0 and sb["revision"] > old["revision"], (old, sb)
            assert sb["truth"]["access"]["joined"] > old["truth"]["access"]["joined"], (old, sb)
            verify_counts(sb, b, s, b.count(RUBBLE), before + 25, access=False)
            if eb2 != eb:
                gone = snap(a, eb)
                assert gone.get("left") and gone["ok"] is False and gone["rows"] is None, gone
            check("B rejoined: a new observation", snapshot=sb, entity=eb2, old_entity=eb)

            check("selection (recorded: a bot sends no terrain-material choice)",
                  a=dict(item=sa["selected_item"], material=sa["selected_material"]))
        finally:
            try:
                if setup_ran:
                    cleaned = tm(a, "cleanup")
                    check("cleanup", result=cleaned)
            finally:
                for bot in (b, a):
                    if bot is None:
                        continue
                    try:
                        bot.leave()
                    except LabBotError:
                        pass
    check("done", passed=True)


if __name__ == "__main__":
    try:
        main()
    except (AssertionError, LabBotError) as exc:
        raise SystemExit(f"FAIL: {exc}") from exc
