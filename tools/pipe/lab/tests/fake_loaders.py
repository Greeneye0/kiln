# SPDX-License-Identifier: MIT
"""What the stand-in server (fake_server.py) does for gate-loaders: the mods that lie in mods/ change what the lab mod loaders-probe reads, and the
loaders write their lines.

What goes wrong stands as `loaders` in fake.json or in a build's fake-build.json, one word or several in a list:
    crash      the server dies when an example of Enshwick is there (0.2.0-dev.33.31)     eml        EML's mod changes nothing
    shroudforge  it runs none of its mods         recipe     one recipe takes as long as before      quest      the quest is not there
    visit      nobody counts the visit            stuck      the changes stay when the mods are gone      fault      a fault in Enshwick's log
    mistake    ShroudForge's mod with a mistake ends ShroudForge for all      again      it is called again after its mistake
    unsaved    the server saves nothing when it stops                               shut       the game never lets ShroudForge in to write
"""
import json
import os
from pathlib import Path

ENSHWICK = ("material-stacks", "recipe-cost-and-time", "shrine", "storage-slots", "trail", "welcome")
STACKS = {"Material_T1_Wood_Logs": 250, "Material_T2_Wood_Planks": 250, "Build_TerrainMaterial_T1_Stone": 1000, "Material_T1_Resin": 250, "Material_T1_Charcoal": 250}
CRAFTS = {"Material_T3_Factory_BronzeBar_SM": (240, 20), "Material_T2_Factory_Fired_Bricks": (30, 2), "Food_T3_Flat_Bread": (150, 5)}


def runs(server):
    """The loaders' part of a start."""
    wrong = server.how.get("loaders") or []
    wrong = [wrong] if isinstance(wrong, str) else wrong
    there, was = {p.name for p in Path("mods").iterdir()} if Path("mods").is_dir() else set(), Path("kiln/data/loaders.json")
    if "stuck" in wrong and was.exists():
        there = set(json.loads(was.read_text()))
    was.write_text(json.dumps(sorted(there)))
    his = [x for x in ENSHWICK if f"you.{x}" in there]
    if his and "crash" in wrong:
        os._exit(5)

    items = {**STACKS, "Material_T1_Metal_Scraps": 250}
    if "gate-eml" in there and "eml" not in wrong:
        items["Material_T1_Metal_Scraps"] = 777
    if "material-stacks" in his:
        items.update(dict.fromkeys(STACKS, 999))
    recipes = {name: dict(seconds=s, needs=n) for name, (s, n) in CRAFTS.items()}
    if "recipe-cost-and-time" in his:
        recipes = {name: dict(seconds=r["seconds"] / 2, needs=(r["needs"] + 1) // 2) for name, r in recipes.items()}
        if "recipe" in wrong:
            recipes["Food_T3_Flat_Bread"]["seconds"] = 150
    trail, shrine = "trail" in his, "shrine" in his
    quest = trail and "quest" not in wrong
    server.say("service:kiln-skills.dll", f"skills: first world: skill tree built: {243 + trail} nodes ({243 + trail} game + 0 Kiln)")
    server.say("service:kiln-quests.dll", f"knowledge: catalog: 35 NPCs, {188 + quest} quests ({406 + 2 * quest} steps), 5307 named queries")
    for kind, value in dict(ITEMS=items, RECIPES=recipes, COUNTS=dict(items=4335 + shrine, recipes=2570 + shrine)).items():
        server.say("mod:loaders-probe", f"{kind} {json.dumps(value)}")
    server.say("mod:loaders-probe", "DONE")

    if his:
        lines = [f"info  [enshwick] container slots change on template {n}" for n in range(5) if "storage-slots" in his]
        lines += ["error [enshwick] you.trail: a script ended with a fault"] if "fault" in wrong else []
        ready = f"info  [enshwick] ready: {len(his)} of {len(his)} mods running"
        Path("logs/enshwick_1.log").write_text("".join(f"02:40:19.087Z {x}\n" for x in [*lines, ready]))
        server.say("early:kiln-enshwick.dll", f"[enshwick:log] 02:40:19.106Z {ready}")
    forged = {x for x in there if x.startswith("gate-shroudforge")} if "shroudforge" not in wrong else ()
    if "gate-shroudforge" in forged:
        what = "waits: ecs::GameSettings needs …: guarded service snapshot is unavailable or changed" if "shut" in wrong else "written and read back"
        server.say("early:kiln-shroudforge.dll", f"[sf] [gate-shroudforge] gate-shroudforge: {what}")
    if "gate-shroudforge-fault" in forged:
        for _ in range(2 if "again" in wrong else 1):
            server.say("early:kiln-shroudforge.dll", "[sf] [gate-shroudforge-fault] gate-shroudforge-fault: fails now")
            server.say("early:kiln-shroudforge.dll", "[sf] [gate-shroudforge-fault] on_update failed: runtime error: this mod's mistake", "E")
    if "mistake" in wrong and forged:
        server.say("early:kiln-shroudforge.dll", "ShroudForge's runtime update failed: its Lua runtime stops (Kiln runs on)", "E")
    elif "gate-shroudforge" in forged:
        server.say("early:kiln-shroudforge.dll", "[sf] [gate-shroudforge] gate-shroudforge: called a hundred times in the world")
    server.visits = "welcome" in his and "visit" not in wrong


def joined(bot):
    """The example mod you.welcome counts who comes."""
    home = Path("savegame/world0-mod-data/you.welcome")
    home.mkdir(parents=True, exist_ok=True)
    (home / "visits.toml").write_text(f"{bot} = 1\n")
