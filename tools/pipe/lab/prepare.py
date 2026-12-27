# SPDX-License-Identifier: MIT
"""What a build of the game needs once before labs run on it, in this order (`pipe lab game new BUILD`):

    1. the build itself, beside those that are here                      game.py, ready.py
    2. the reference: the game alone, without Kiln, starts and stops     <games>/reference/<build>.json
    3. the game's boot data for OnBoot mods, as deploy-server.sh makes   snapshot/<key>@<build>
    4. every named world, opened and saved once by the new game          world/<name>@<build>

When the game alone does not start, nothing after it can say anything about Kiln, so it ends there. What is there already is not made again. `current` stays where
it was: the new build becomes it when Kiln is out for it (pipe lab game current BUILD)."""
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import tempfile
import time

from . import run as runner, scenario as scenarios, server as servers
from .parts import MADE_HERE, NAME, _write
from .play import Broken, Machine, Stopped

BOOTSNAP, SNAPSHOT_FROM = "tools/bootsnap/bootsnap.py", ("tools/bootsnap", "tools/kfc")
SNAPSHOT_S = 900   # 90 s measured; the engine's machines may be busy


def tool_hash(repo):
    """The hash of what makes a snapshot, or "" where the repository's folder has it not (a step that does not name it)."""
    if not (Path(repo) / BOOTSNAP).is_file():
        return ""
    files = sorted(p for d in SNAPSHOT_FROM for p in (Path(repo) / d).rglob("*") if p.is_file() and not {"tests", "__pycache__"} & set(p.relative_to(repo).parts))
    h = hashlib.sha256()
    for p in files:
        h.update(p.relative_to(repo).as_posix().encode() + b"\0" + hashlib.sha256(p.read_bytes()).digest())
    return h.hexdigest()[:24]


def alone(setup, home, name, world=None, then=lambda server: None):
    """The game without Kiln, once: it starts, its world runs, it stops. world: the save it opens. then(folder of the server) reads what it left. Returns
    { up_s, steps }; raises Machine with the game's last words when it does not come to that."""
    c, folder, evidence = setup.chosen, home / f"lab-{name}", home / f"seen-{name}"
    folder.mkdir()
    (home / "empty").mkdir(exist_ok=True)
    s = scenarios.Scenario(home / "empty", id=name)
    try:
        end, why, record, unclean, _ = runner.play(s, setup, servers.Parted(c["game"], c.get("wine"), c.get("prefix"), {}, {}, world=world), folder, evidence)
        if end == "stopped":
            raise Stopped(why)
        if end != "done" or unclean:
            kept = setup.games.root / "reference" / f"{c['game'].key}-{name}"
            runner._remove(kept)
            shutil.copytree(evidence, kept)
            raise Machine(f"the game {c['game'].key} without Kiln does not start and stop here{' with that world' if world else ''}: {why or unclean}. Its logs lie in {kept}")
        then(folder / "server")
        return dict(up_s=record.health["starts"][-1].get("up_s"))
    finally:
        runner._remove(folder)


@contextlib.contextmanager
def room(setup):
    """A folder that goes with this call, and with the next run when this one is killed (run.sweep)."""
    home = setup.runs / f"try-{time.strftime('%Y%m%d-%H%M%S', time.gmtime())}-{os.urandom(3).hex()}"
    home.mkdir(parents=True)
    runner.sweep(setup.runs, home)
    try:
        yield home
    finally:
        runner._remove(home)


def reference(setup, home):
    """How the game alone started in this build: { build, up_s, at, machine }. Made once per machine."""
    build = setup.chosen["game"]
    file = setup.games.root / "reference" / f"{build.key}.json"
    with contextlib.suppress(OSError, ValueError, KeyError):
        got = json.loads(file.read_text(encoding="utf-8"))
        if got["digest"] == build.digest:
            return got
    got = dict(build=build.key, digest=build.digest, **alone(setup, home, "reference"), at=time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime()), machine=runner.class_of())
    file.parent.mkdir(parents=True, exist_ok=True)
    _write(file, got)
    return got


def snapshot(setup):
    """The game's boot data for this build, or None where this repository's folder has no tool for it."""
    tool, build = tool_hash(setup.repo), setup.chosen["game"]
    if not tool:
        return None
    if have := setup.snapshot():
        return have
    with setup.parts.lock("snapshot", f"make@{build.key}", heed=setup.maker._heed):
        if have := setup.snapshot():
            return have
        with tempfile.TemporaryDirectory(prefix="lab-snapshot-", dir=_runs(setup)) as tmp:
            game = Path(tmp) / "game"
            setup.parts.lay(build, game)
            said = setup.maker._run([sys.executable, "-I", setup.repo / BOOTSNAP, "make", "--game", game, "--json"], SNAPSHOT_S, "bootsnap.py",
                                    {k: v for k, v in os.environ.items() if not k.startswith("KILN_")})
            made = [p for p in (game / "kiln/data/boot-gamedata").glob("*") if re.fullmatch(r"[0-9a-f]{32}", p.name)]
            if len(made) != 1:
                raise Machine(f"bootsnap.py left {len(made)} snapshots: {said[-300:]}")
            facts = {"exe_sha256": build.facts.get("exe_sha256", ""), "game": build.key, "tool": tool, MADE_HERE: "yes"}
            return setup.parts.add("snapshot", f"{made[0].name}@{build.key}-{tool[:8]}", made[0], facts)


def _runs(setup):
    setup.runs.mkdir(parents=True, exist_ok=True)
    return setup.runs


# ---- worlds -------------------------------------------------------------------------------------------------------------------

def worlds(parts):
    """{name: {build: its part}}"""
    out = {}
    for p in parts.all():
        if p.kind == "world" and "@" in p.key:
            name, _, build = p.key.rpartition("@")
            out.setdefault(name, {})[build] = p
    return out


def make_world(setup, home, name, source=None):
    """The world `name` for the build that is chosen: from a save folder, from the part of another build, or new. The game itself opens and saves it once, so every
    lab begins with what this very build writes."""
    build = setup.chosen["game"]
    key = f"{name}@{build.key}"
    if not NAME.fullmatch(name) or "@" in name:
        raise Broken(f"{name!r} is no name of a world: letters, digits and . _ + - only")
    if setup.parts.get("world", key):
        raise Broken(f"there is a world/{key} already: drop it first (pipe lab part drop world/{key})")
    made, facts = [], dict(exe_sha256=build.facts.get("exe_sha256", ""), of=f"world/{source.key}" if source else "new")

    def keep(server):
        if not any(p.is_file() for p in (server / "savegame").rglob("*")):
            raise Machine(f"the game {build.key} left no save of {name}")
        made.append(setup.parts.add("world", key, server / "savegame", facts))
    alone(setup, home, f"world-{name}", source, keep)
    return made[0]


def world(setup, home, name, folder=None, empty=False):
    """`pipe lab world make`: from a save folder, new, or taken over from the build before."""
    if folder:
        if not Path(folder).is_dir() or not any(p.is_file() for p in Path(folder).rglob("*")):
            raise Broken(f"{folder} holds no save")
        given = setup.parts.add("world", f"{name}@given-{os.urandom(4).hex()}", folder)
        try:
            return make_world(setup, home, name, given)
        finally:
            setup.parts.drop(given)
    source = None if empty else before(worlds(setup.parts).get(name, {}), setup.chosen["game"].key)
    if not source and not empty:
        raise Broken(f"there is no world {name!r} of an older build than {setup.chosen['game'].key}: --from FOLDER takes a save, --empty makes a new one")
    return make_world(setup, home, name, source)


def before(have, build):
    """Of the worlds { build: part } the one of the last build before this one, or None."""
    older = [b for b in have if b.isdigit() and build.isdigit() and int(b) < int(build)]
    return have[max(older, key=int)] if older else None


def new_build(setup, say):
    """Everything in its order. Returns [(what, seconds)]."""
    took = []

    def timed(what, f, *args):
        began = time.monotonic()
        got = f(*args)
        took.append((what, time.monotonic() - began))
        say(f"{what}: {took[-1][1]:.0f} s")
        return got
    build = setup.chosen["game"].key
    with room(setup) as home:
        timed(f"the game {build} without Kiln starts and stops", reference, setup, home)
        if timed("the game's boot data", snapshot, setup) is None:
            say(f"no boot data: {BOOTSNAP} is not here")
        for name, have in sorted(worlds(setup.parts).items()):
            if build not in have and (older := before(have, build)):
                timed(f"the world {name}", make_world, setup, home, name, older)
    return took
