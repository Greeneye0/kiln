# SPDX-License-Identifier: MIT
"""pipe lab ...: the command. An option it does not know ends it (exit 4), so that nobody believes it was heard."""
import argparse
import contextlib
import json
import os
from pathlib import Path
import shlex
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import traceback

import formats
import graph
import keys

from . import carry, driver as drivers, expect, game as games, host, judge, parts as part_store, prepare as preparing, run as runner, scenario as scenarios, system, verbs
from .last import LastSource, line_here
from .mods import BuildFailed, Files, Mods
from .play import Broken, Machine, Stopped

HOW = """
check, run and list take scenario ids; without one, all of labs/. --labs DIR looks in other folders too (scenarios that are not public).
Folders: PIPE_STORE (~/kiln-store) holds the parts, KILN_LAB_GAMES (~/kiln-games) the builds of the game, PIPE_RUNS (~/kiln-runs) the runs.
"""


class Parser(argparse.ArgumentParser):
    def error(self, message):
        raise Broken(f"{message}\n{self.format_usage().strip()}")


def parser():
    p = Parser(prog="pipe lab", description="Server labs: a scenario on a real server, judged by facts.", epilog=HOW, allow_abbrev=False,
               formatter_class=argparse.RawDescriptionHelpFormatter)
    subs = p.add_subparsers(dest="what", required=True, parser_class=Parser)

    def sub(name, text):
        q = subs.add_parser(name, help=text, description=text, allow_abbrev=False)
        q.add_argument("--labs", action="append", default=[], metavar="DIR", help="another folder of scenarios")
        return q
    def machine(q):
        for kind in ("game", "wine", "prefix"):
            q.add_argument(f"--{kind}", metavar="KEY", help=f"which {kind} part" + (": a build, or old, new, current; for run also several, old,new, and a table says what differs" if kind == "game" else ""))
        q.add_argument("--game-from", metavar="DIR", help="a folder with the dedicated server, to take the game from when this machine has no part of it (or KILN_LAB_GAME)")
    q = sub("check", "what is wrong with scenarios, before any machine is used")
    q.add_argument("id", nargs="*")
    q.add_argument("--compile", action="store_true", help="build their lab mods too")
    q.add_argument("--last-source", metavar="FILE|DIR", help="with --compile: for the last release too, when that is a Kiln of another line (as run --last-source)")
    q.add_argument("--json", action="store_true")
    q = sub("list", "the scenarios")
    q.add_argument("--set", choices=["smoke", "gate"], help="only these")
    q.add_argument("--gate", action="store_true", help="only the release gate set")
    def kiln(q):
        q.add_argument("--runtime", metavar="KEY|DIR", help="Kiln as it is installed: a part, or a folder that becomes one")
        q.add_argument("--tools", metavar="KEY|DIR", help="what no release has (kiln/services/kiln-labbot.dll): a part, or a folder that becomes one")
        q.add_argument("--last", metavar="KEY|DIR", help="the last released Kiln as it is installed: a red is played again on it, and says whose fault it is")
        q.add_argument("--last-tools", metavar="KEY|DIR", help="as --tools, of the last release's build")
        q.add_argument("--last-source", metavar="FILE|DIR", help="the last release's source archive. It says which builds of the game that release knows, and a "
                       "release of another line (0.2 and 1.0) gets the lab mods compiled against it")
        q.add_argument("--also", action="append", default=[], metavar="NAME=DIR", help="files for the server's folder that a scenario asks for ([server] also)")
        machine(q)
    q = sub("run", "runs scenarios, each on a server of its own")
    q.add_argument("id", nargs="*")
    q.add_argument("--set", choices=["smoke", "gate", "touched"], help="smoke: the few that say what still works, on a new build of the game for one (smoke = true). "
                   "gate: those that guard a release. touched: those whose `touches` name a file that this branch changes")
    q.add_argument("--gate", action="store_true", help="the same as --set gate")
    q.add_argument("--once", action="store_true", help="no second try after a red (whoever calls this does it)")
    q.add_argument("--side", type=int, metavar="N", help="at most N servers at a time")
    q.add_argument("--keep-lab", action="store_true", help="the server's folder stays")
    kiln(q)
    q = sub("try", "for writing a scenario: keeps one server, and after each save plays the steps from the first changed one on. What it says is no result, and it ends "
            "with 5 at best")
    q.add_argument("id")
    q.add_argument("--minutes", type=float, default=host.MINUTES, help=f"it ends by itself after so many (default {host.MINUTES}, at most {host.MOST_MINUTES}), and when its caller is gone")
    q.add_argument("--through", metavar="COMMAND", help="keeps the server on another machine: COMMAND starts `pipe lab try ID --fed` there, in a copy of this repository, "
                   "and passes input and output on, as ssh does. Each save here goes there")
    q.add_argument("--fed", action="store_true", help="the other end of --through: files and questions come in on stdin")
    kiln(q)
    q = sub("ask", "one more step, or a question, on the server that `try` keeps: ask ID swing who=A at=dummy, ask ID 'hits(dummy)'. No result either; "
            + ", ".join(f"{k}: {v}" for k, v in host.WORDS.items()))
    q.add_argument("id")
    q.add_argument("step", nargs="+", help="a verb and its fields, or an expression")
    q = sub("drive", "for old labs: a server made as the options say, and an old driver on it (driver.py). It prints what the old labs printed, and says at its end what the "
            "driver's PASS and FAIL lines come to. A driver that names none is UNSURE")
    q.add_argument("name", help="what the driver calls its lab")
    q.add_argument("--deploy", metavar="COMMAND", help="lays Kiln out in the server's folder, {lab}, instead of a part (--runtime)")
    q.add_argument("--save", metavar="DIR", help="a save folder for the server; without it the world is new")
    q.add_argument("--no-start", action="store_true", help="the first start is the driver's own: labctl start")
    q.add_argument("--wait-log", metavar="REGEX", default="", help="kiln.log must say this before the driver begins")
    q.add_argument("--fail-log", metavar="REGEX", default="", help="and until then not this")
    q.add_argument("--timeout", type=float, default=180, metavar="S", help="for --wait-log (default 180)")
    q.add_argument("--boot-timeout", type=float, metavar="S", help="how long a start may take")
    q.add_argument("--minutes", type=float, default=60, help="the whole of it (default 60)")
    q.add_argument("--out", metavar="DIR", help="gets the server's logs, the driver's files and drive.json: what came of it")
    q.add_argument("--link", metavar="PATH", help="leads to the server's folder while it is there, and PATH.pfx to its Wine prefix")
    q.add_argument("--cwd", metavar="DIR", default=".", help="where the driver and --deploy run (default: here)")
    q.add_argument("--driver", nargs=argparse.REMAINDER, default=[], metavar="COMMAND", help="the driver and its words, last of all")
    kiln(q)
    q = sub("ready", "brings what every lab needs on this machine, the game, Wine and a prefix, when it is not there")
    q.add_argument("--last-source", metavar="FILE|DIR", help="the last release's source archive: the newest build of the game that it knows is wanted too")
    machine(q)
    q = sub("judge", "judges the evidence of a run again, without a server")
    q.add_argument("dir")
    q.add_argument("--with", dest="use", metavar="DIR", help="another version of the scenario's folder")
    q = sub("part", "the parts on this machine")
    q.add_argument("op", choices=["list", "add", "check", "drop", "give", "take"], help="give, take: writes a part to stdout, reads one from stdin, on another machine for one")
    q.add_argument("args", nargs="*", metavar="KIND/KEY [FOLDER]")
    q.add_argument("--fact", action="append", default=[], metavar="NAME=VALUE", help="for add: what is known about it (stamp=…, exe_sha256=…, for a prefix wine=…)")
    q = sub("game", "the builds of the game on this machine: one place for all its stores")
    q.add_argument("op", choices=["list", "get", "new", "current", "drop"],
                   help="get: this build, or the right one for this commit, from --from, KILN_LAB_GAME or Steam. new: gets it and makes it ready for labs, in this "
                        "order: the game alone starts, its boot data, every named world. current: marks a build, or says which it is. drop: not while a lab uses it")
    q.add_argument("build", nargs="?", metavar="BUILD", help="Steam's build number, or old, new, current")
    q.add_argument("--from", dest="source", metavar="DIR", help="for get and new: a folder with the dedicated server")
    q = sub("world", "the named worlds ([server] world = NAME), one part for each build of the game")
    q.add_argument("op", choices=["list", "make"], help="make: the game opens the save once, without Kiln, and what it writes is the world")
    q.add_argument("name", nargs="?", metavar="NAME")
    q.add_argument("--from", dest="source", metavar="DIR", help="for make: a save folder. Without it the world of the build before is taken over")
    q.add_argument("--empty", action="store_true", help="for make: a new world of the game")
    machine(q)
    sub("words", "every verb, function and event a scenario can use")
    return p


def tree_of(repo, scratch):
    return keys.Tree.of(str(repo), scratch) if (repo / ".git").exists() else Files(repo)


def repo_of(start="."):
    """The checkout around this folder, or the folder of the engine's step that runs here."""
    step = os.environ.get("PIPE_SRC")
    if step and Path(start).resolve().is_relative_to(Path(step).resolve()):
        return Path(step).resolve()
    r = subprocess.run(["git", "-C", start, "rev-parse", "--show-toplevel"], capture_output=True, encoding="utf-8")
    if r.returncode:
        raise Broken(f"{Path(start).resolve()} is in no git checkout: start this inside the repository")
    return Path(r.stdout.strip())


def store():
    """The store whose part/ holds the parts. In a lab step of the engine PIPE_PARTS names that folder."""
    if parts := os.environ.get("PIPE_PARTS"):
        if Path(parts).name != "part":
            raise Broken(f"PIPE_PARTS={parts}: it is the folder `part` of a store")
        return str(Path(parts).parent)
    return os.environ.get("PIPE_STORE") or "~/kiln-store"


def runs():
    """In a step of the engine its own TMPDIR, which goes with the step; the evidence is copied to its outputs (`hand_over`)."""
    if os.environ.get("PIPE_PARTS"):
        return os.environ["TMPDIR"] + "/labs"
    return os.environ.get("PIPE_RUNS") or "~/kiln-runs"


def hand_over(home):
    """The evidence of a run as outputs of the engine's step (out = ["lab/**"]). Returns where it lies for whoever reads the result."""
    if not os.environ.get("PIPE_PARTS"):
        return str(home)
    shutil.copytree(home, Path(os.environ["PIPE_OUT"]) / "lab", ignore=shutil.ignore_patterns(".held"), dirs_exist_ok=True)
    return "the step's outputs: lab/"


def say(text):
    print(text, file=sys.stderr, flush=True)


def find(repo, a):
    """The scenarios asked for: (their folders, Known)."""
    homes = [repo / "labs", *(Path(x).resolve() for x in a.labs)]
    for h in homes[1:]:
        if not h.is_dir():
            raise Broken(f"--labs {h}: there is no such folder")
    have = {}
    for f in scenarios.folders(homes):
        if f.name in have:
            raise Broken(f"two scenarios are called {f.name!r}: {have[f.name]} and {f}")
        have[f.name] = f
    wanted = getattr(a, "id", None) or list(have)
    for x in wanted:
        if x not in have:
            raise Broken(f"there is no scenario {x!r}" + expect.like(x, have))
    if not wanted:
        raise Broken(f"there is no scenario in {', '.join(map(str, homes))}")
    return [have[x] for x in dict.fromkeys(wanted)], scenarios.Known(repo, homes)


def checked(folders, repo, known):
    """[(scenario or None, problems)]"""
    return [scenarios.load(f, repo, known) for f in folders]


def bad(problems):
    return [p for p in problems if p.level == "wrong"]


def check(repo, a):
    folders, known = find(repo, a)
    found = checked(folders, repo, known)
    problems = [p for _, ps in found for p in ps]
    if a.compile and not bad(problems):
        with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch:
            wanted = {}
            for s, _ in found:
                for m in s.mods:
                    if wanted.setdefault(m, known.mod(m, s)) != known.mod(m, s):
                        raise Broken(f"two scenarios have different mods called {m!r}: check them one after the other")
            try:
                have = part_store.Parts(store(), say)
                Mods(repo, have, tree_of(repo, scratch).files, say).get(wanted)
                if a.last_source:
                    for_last(LastSource(a.last_source, Path(scratch) / "last", repo, have, say), [s for s, _ in found], wanted)
            except BuildFailed as exc:
                problems += [scenarios.Problem(f, n, m) for f, n, m in exc.found] or [scenarios.Problem("labs", 1, str(exc))]
    if a.json:
        print(json.dumps(dict(schema=1, scenarios=[f.name for f in folders], problems=[vars(p) for p in problems]), ensure_ascii=False, indent=1))
    else:
        for p in problems:
            print(p)
        n = len(bad(problems))
        print(f"{'BROKEN' if n else 'PASS'}: {len(folders)} scenarios, {n} mistakes, {len(problems) - n} notes")
    return formats.EXIT["BROKEN" if bad(problems) else "PASS"]


def for_last(last, found, wanted):
    """The lab mods for a last release of another line. Those of its own starts have to compile; the others are for the day when a lab is red, and may ask for
    what only this Kiln has."""
    if last.line == line_here(last.repo):
        return
    must = {m for s in found if "last" in s.kilns for m in s.mods}
    last.mods({m: wanted[m] for m in must})
    try:
        last.mods(wanted)
    except BuildFailed as exc:
        say(f"note: {exc}")


def fresh(folder):
    """Raises when a folder is no Kiln as it is installed, or not only that: what a server wrote there would be in every lab."""
    folder = Path(folder)
    if not (folder / "kiln").is_dir() or not (folder / "dinput8.dll").is_file():
        raise Broken(f"{folder}: an installed Kiln has the folder kiln and the file dinput8.dll")
    if used := next((x for x in ("kiln/logs", "kiln/state", "kiln/data", "kiln/crash-reports", "savegame", "logs", "enshrouded_server.exe") if (folder / x).exists()), None):
        raise Broken(f"{folder} holds {used}: a server ran there, or it is the game's own folder. Unpack Kiln into an empty folder and name that")


def folder_part(setup, kind, text, how, option=""):
    """--runtime, --tools, --last and --last-tools: the key of a part, or a folder, which becomes a part under the hash of its files."""
    if text and (os.sep in text or Path(text).is_dir()):
        if kind == "runtime":
            fresh(text)
        elif not Path(text).is_dir():
            raise Broken(f"--{option.replace('/', '-')}{kind} {text}: there is no such folder")
        text = setup.parts.add(kind, part_store.digest_of(setup.parts.table(Path(text)))[:24], text).key
    return setup.choose(kind, text, how, option)


def prepare(setup, a, game, scratch, found):
    """Everything that a run's options name, chosen or made into parts. scratch: a folder for the time of the run. found: its scenarios."""
    heed_signals(setup)
    setup.choose_machine(game, a.wine, a.prefix, a.game_from)
    if a.tools:
        folder_part(setup, "tools", a.tools, "It comes from the build of Kiln, beside the release.")
    folder_part(setup, "runtime", a.runtime, "Make it with the build, or name an installed Kiln with --runtime FOLDER.")
    if a.last:
        folder_part(setup, "runtime", a.last, "It is the last release's server pack, unpacked.", "last/")
        if a.last_tools:
            folder_part(setup, "tools", a.last_tools, "It is built from the last release's commit.", "last/")
        if a.last_source:
            setup.choose_last_source(a.last_source, Path(scratch) / "last", any("last" in s.kilns for s in found))
    elif a.last_tools or a.last_source:
        raise Broken("--last-tools and --last-source go with --last")
    for x in a.also:
        name, _, folder = x.partition("=")
        if not Path(folder or "/nonexistent").is_dir():
            raise Broken(f"--also {x}: NAME=FOLDER, and the folder is there")
        setup.also[name] = setup.files_of(Path(folder), name)


def run(repo, a):
    folders, known = find(repo, a)
    found = checked(folders, repo, known)
    wrong = [p for _, ps in found for p in bad(ps)]
    if wrong:  # nothing is started for a scenario that cannot work
        for p in wrong:
            print(p)
        print(f"BROKEN: {len(wrong)} mistakes; no server was started")
        return report("BROKEN", f"{wrong[0]}" + (f"; {len(wrong) - 1} more" if len(wrong) > 1 else ""),
                      findings=[dict(file=p.file, line=p.line, message=p.text) for p in wrong])
    which = "gate" if a.gate else a.set
    changed = changed_files(repo) if which == "touched" else ()
    chosen = [s for s, _ in found if which is None or (touches(s, changed, repo) if which == "touched" else getattr(s, which))]
    if not chosen:
        raise Broken("no scenario touches what this branch changes" if which == "touched" else f"no scenario has {which} = true")
    builds = (a.game or "").split(",")
    engine = bool(os.environ.get("PIPE_REPORT"))
    with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch, \
            contextlib.closing(runner.Setup(repo, tree_of(repo, scratch), store(), runs(), say, keep_lab=a.keep_lab)) as setup:
        if a.side:
            setup.room.slots = min(max(1, a.side), setup.room.slots)
        prepare(setup, a, builds[0], scratch, chosen)
        on = [setup.on(b) for b in builds] if builds[1:] else []
        if len({x.at for x in on}) < len(on):
            raise Broken(f"--game {a.game} names one build twice: {', '.join(x.at[1:] for x in on)}")
        home, results = runner.run_all(chosen, setup, known, once=a.once or engine, on=on)
        if on:
            table = runner.games_table(chosen, [x.at[1:] for x in on], results)
            (home / "games.txt").write_text(table + "\n", encoding="utf-8")
        where = hand_over(home)
    worst = formats.worst(r["verdict"] for r in results)
    print(table if on else "\n".join(runner.told(s, r) for s, r in zip(chosen, results)))
    print(f"{worst}: {len(results)} scenario{'s' * (len(results) != 1)}, evidence in {where}")
    first = next(r for r in results if r["verdict"] == worst)
    one = first if len(results) == 1 else {}
    return report(worst, first["message"], findings=[f for r in results for f in r["findings"]], evidence=where,
                  tests=dict(run=len(results), skipped=0, why={}), **{k: one[k] for k in ("facts", "controls", "parts", "health") if k in one})


def no_step(word):
    if os.environ.get("PIPE_REPORT") or os.environ.get("PIPE_PARTS"):
        raise Broken(f"pipe lab {word} is for a person who writes a scenario, and gives no result: a step of the engine takes pipe lab run")
    if system.WINDOWS:
        raise Broken(f"pipe lab {word} is for Linux; on Windows there is pipe lab run")


def try_(repo, a):
    no_step("try")
    if not 0 < a.minutes <= host.MOST_MINUTES:
        raise Broken(f"--minutes {a.minutes:g}: more than 0 and at most {host.MOST_MINUTES}")
    a.id = [a.id]
    (folder,), known = find(repo, a)
    s, problems = scenarios.load(folder, repo, known)
    if wrong := bad(problems):
        raise Broken("\n".join(map(str, wrong)))
    if s.driver:
        raise Broken(f"{s.id} is played by an old driver, which has no steps to go on from: pipe lab run {s.id}")
    homes = [repo / "labs", repo / "mods/tests", *(Path(x).resolve() for x in a.labs)]
    if a.through:
        why, code = host.through(a.through, s, known, homes, Path(runs()).expanduser(), a.minutes, lambda text: print(text, flush=True))
        print(f"STOPPED: {why}. {host.NO_RESULT}")
        return code or formats.EXIT["STOPPED"]

    def tell(told):
        print(json.dumps(told, ensure_ascii=False), flush=True)
    out = (lambda text: tell(dict(say=text))) if a.fed else lambda text: print(text, flush=True)
    with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch, contextlib.closing(runner.Setup(repo, None, store(), runs(), say)) as setup:
        prepare(setup, a, a.game, scratch, [s])
        why = host.keep(s, setup, known, lambda: tree_of(repo, scratch), a.minutes, out, homes, tell if a.fed else None)
    out(f"STOPPED: {why}. {host.NO_RESULT}")
    return formats.EXIT["STOPPED"]


def drive(repo, a):
    """The old labs' callers come here. The exit code is the verdict's; drive.json has the driver's own."""
    no_step("drive")
    if a.fail_log and not a.wait_log:
        raise Broken("--fail-log goes with --wait-log")
    if a.deploy and a.runtime:
        raise Broken("--deploy and --runtime: Kiln comes from one of them")
    if a.link and Path(a.link).exists() and not Path(a.link).is_symlink():
        raise Broken(f"--link {a.link}: something else is there")
    if a.save and not Path(a.save).is_dir():
        raise Broken(f"--save {a.save}: there is no such folder")
    limit, out = a.minutes * 60, a.out and Path(a.out).resolve()
    with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch, contextlib.closing(runner.Setup(repo, tree_of(repo, scratch), store(), runs(), say)) as setup:
        id, text = drivers.scenario_text(a.name, a.driver, not a.no_start, min(limit, scenarios.MOST_S))
        folder = Path(scratch) / "drive" / id
        folder.mkdir(parents=True)
        (folder / "scenario.toml").write_text(text, encoding="utf-8")
        s, _ = scenarios.questions(folder, repo)
        s.limit_s = s.steps[0]["fields"]["within_s"] = limit
        setup.ask = drivers.Ask(a.name, shlex.split(a.deploy or ""), a.save, out, a.wait_log, a.fail_log, a.timeout, Path(a.cwd).resolve(), a.link and Path(a.link).absolute())
        if a.boot_timeout:
            setup.room.start_s = a.boot_timeout
        if a.deploy:
            heed_signals(setup)
            setup.choose_machine(a.game, a.wine, a.prefix, a.game_from)
        else:
            prepare(setup, a, a.game, scratch, [s])
        with host.called(setup):
            home, (r,) = runner.run_all([s], setup, scenarios.Known(repo, []), once=True)
    if out:
        out.mkdir(parents=True, exist_ok=True)
        (out / "drive.json").write_text(json.dumps(drivers.told(r), ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    print(f"{r['verdict']}: {r['message']}", file=sys.stderr if out else sys.stdout)  # with --out a program reads drive.json, and stdout is the driver's
    return r["exit"]


def ask(repo, a):
    no_step("ask")
    lines, code = host.ask(Path(runs()).expanduser(), a.id, a.step)
    print("\n".join(lines))
    return code or formats.EXIT["STOPPED"]


def changed_files(repo):
    """What this branch changed since it left origin/main, and what lies here uncommitted."""
    def git(*args):
        r = subprocess.run(["git", "-C", str(repo), *args], capture_output=True, encoding="utf-8")
        if r.returncode:
            raise Broken(f"--set touched: git {' '.join(args)}: {r.stderr.strip()[-200:]}")
        return r.stdout
    return {*git("diff", "--name-only", git("merge-base", "HEAD", "origin/main").strip()).splitlines(), *git("ls-files", "--others", "--exclude-standard").splitlines()}


def touches(s, changed, repo):
    own = scenarios._short(s.folder, repo) + "/"
    return any(f.startswith(own) or any(graph.pattern(x).fullmatch(f) for x in s.touches) for f in changed)


def heed_signals(setup):
    for s in ("SIGINT", "SIGTERM", "SIGBREAK" if system.WINDOWS else "SIGHUP"):
        signal.signal(getattr(signal, s), lambda *_: setup.stop.set())


def ready(repo, a):
    began = time.monotonic()
    with tempfile.TemporaryDirectory(prefix="lab-tree-") as scratch, contextlib.closing(runner.Setup(repo, None, store(), runs(), say)) as setup:
        heed_signals(setup)
        setup.choose_machine(a.game, a.wine, a.prefix, a.game_from)
        if a.last_source:
            setup.choose_last_source(a.last_source, Path(scratch) / "last")
    print(f"ready after {time.monotonic() - began:.1f} s: {', '.join(p.name for p in setup.chosen.values())}")
    return 0


def report(verdict, message, **fields):
    """Tells the engine that started this as one of its steps; gives back the exit code."""
    path = os.environ.get("PIPE_REPORT")
    if path and verdict != "STOPPED":  # the engine knows by itself that it stopped the step
        Path(path).write_text(json.dumps(dict(verdict=verdict, message=message, **fields), ensure_ascii=False), encoding="utf-8")
    return formats.EXIT[verdict]


def list_(repo, a):
    folders, known = find(repo, a)
    for f in folders:
        s = scenarios.Reader(f, repo).read()
        which = "gate" if a.gate else a.set
        if s and (which is None or getattr(s, which)):
            print(f"{s.id:32} {'gate ' if s.gate else '     '} {'smoke ' if s.smoke else '      '} {s.about}")
    return 0


def judge_(repo, a):
    if not (Path(a.dir) / "record.json").is_file():
        raise Broken(f"{a.dir} holds no evidence of a run (record.json)")
    verdict, message, facts, controls = runner.again_from(a.dir, repo, a.use)
    for x in [*controls, *facts]:
        print(f"  {'yes' if x['ok'] else 'NO ' if x['ok'] is False else '?  '} {x['id']}: {x['found']}")
    print(f"{verdict}: {message}")
    return formats.EXIT[verdict]


def part(repo, a):
    have = part_store.Parts(store(), say)

    def named(n):
        if len(a.args) != n or a.args[0].count("/") != 1:
            raise Broken(f"pipe lab part {a.op} KIND/KEY" + (" FOLDER" if n == 2 else ""))
        return a.args[0].split("/")
    if a.op == "list":
        for p in have.all():
            print(f"{p.name:48} {p.manifest['size'] / 1e6:8.0f} MB  {len(p.manifest['files']):6} files  {p.digest[:16]}  "
                  + " ".join(f"{k}={str(v)[:24]}" for k, v in p.facts.items()))
        return 0
    if a.op == "add":
        kind, key = named(2)
        facts = dict(x.split("=", 1) for x in a.fact if "=" in x)
        if len(facts) != len(a.fact):
            raise Broken("--fact is NAME=VALUE")
        if kind == "runtime":
            fresh(a.args[1])
        exe = Path(a.args[1]) / "enshrouded_server.exe"
        if kind == "game" and "exe_sha256" not in facts and exe.is_file():
            facts["exe_sha256"] = part_store.file_hash(exe)
        print(have.add(kind, key, a.args[1], facts).name)
        return 0
    if a.op == "take":
        if a.args:
            raise Broken("pipe lab part take reads the part from stdin: pipe lab part give KIND/KEY writes it")
        builds = games.Games(have, say)
        got = carry.take(have, sys.stdin.buffer, builds)
        print(got.name)
        return 0
    if a.op == "check" and not a.args:
        chosen = list(have.all())
    else:
        kind, key = named(1)
        chosen = [have.need(kind, key, "")]
    if a.op == "give":
        builds = games.Games(have)
        if chosen[0].kind == "game" and not builds.hold(chosen[0]):
            raise Machine(f"{chosen[0].name} was dropped just now")
        carry.give(have, chosen[0], sys.stdout.buffer)
        return 0
    for p in chosen:
        if a.op == "drop":
            drop(have, p)
        else:
            got = have.check(p, whole=True)
            print(f"whole   {p.name} ({got['files']} files)")
    return 0


def drop(have, p):
    if p.kind != "game":
        have.drop(p)
    elif not games.Games(have).drop(p):
        raise Machine(f"{p.name} stays: a lab on this machine uses it")
    print(f"dropped {p.name}")


def game(repo, a):
    if a.source and a.op not in ("get", "new"):
        raise Broken("--from goes with get and new")
    if a.build and a.op == "list" or not a.build and a.op in ("drop", "new"):
        raise Broken(f"pipe lab game {a.op}" + (" BUILD" if not a.build else " takes no build"))
    with contextlib.closing(runner.Setup(repo, None, store(), runs(), say)) as setup:
        heed_signals(setup)
        have = setup.games
        if a.op == "list":
            current = have.current
            for p in have.all():
                marks = [*(["current"] if current and p.key == current.key else []), *(["in use"] if have.used_now(p) else [])]
                print(f"{p.key:24} {p.manifest['size'] / 1e9:6.1f} GB  {p.digest[:16]}  {', '.join(marks)}".rstrip())
        elif a.op == "get":
            got = setup.maker.game(a.source, a.build)
            if a.build and got.key != a.build:
                raise Broken(f"{a.source} holds the game build {got.key}, not {a.build}")
            print(got.name)
        elif a.op == "new":
            began = time.monotonic()
            setup.choose_machine(a.build, source=a.source)
            preparing.new_build(setup, lambda text: print(text, flush=True))
            build = setup.chosen["game"].key
            print(f"ready after {time.monotonic() - began:.0f} s: game/{build}")
            if len(have.all()) > 1 and have.named("old").key != build:
                print(f"what Kiln has to be ported for: pipe lab run --set smoke --game {have.named('old').key},{build}")
        elif a.op == "current":
            if a.build:
                have.point(have.named(a.build))
            print(have.named("current").name)
        else:
            drop(setup.parts, have.named(a.build))
    return 0


def world(repo, a):
    if a.op == "list":
        if a.name or a.source or a.empty:
            raise Broken("pipe lab world list takes nothing more")
        for name, builds in sorted(preparing.worlds(part_store.Parts(store(), say)).items()):
            print(f"{name:32} {', '.join(sorted(builds, reverse=True))}")
        return 0
    if not a.name or a.source and a.empty:
        raise Broken("pipe lab world make NAME, and either --from FOLDER, or --empty, or neither")
    with contextlib.closing(runner.Setup(repo, None, store(), runs(), say)) as setup:
        heed_signals(setup)
        setup.choose_machine(a.game, a.wine, a.prefix, a.game_from)
        with preparing.room(setup) as home:
            print(preparing.world(setup, home, a.name, a.source, a.empty).name)
    return 0


def words(repo, a):
    print("Verbs (do = ...):")
    for v in verbs.VERBS.values():
        fields = ", ".join([*(["who"] if v.who else []), *v.must, *(f"[{k}]" for k in v.may)])
        print(f"  {v.name}: {fields or 'no fields'}{'  (needs lab-agent)' if v.agent else ''}\n      {v.about}")
    print("Functions (expect = ...):")
    for name, f in judge.FUNCTIONS.items():
        print(f"  {name}: {' '.join(f.__doc__.split())}")
    print("Events (labs/EVENTS.md):\n  " + ", ".join(scenarios.Known(repo, []).events))
    return 0


def main(argv):
    try:
        a = parser().parse_args(argv)
        repo = repo_of()
        return dict(check=check, run=run, list=list_, ready=ready, judge=judge_, part=part, game=game, world=world, words=words, ask=ask, drive=drive, **{"try": try_})[a.what](repo, a)
    except (Broken, expect.Wrong) as exc:
        verdict, text = "BROKEN", str(exc)
    except (Stopped, KeyboardInterrupt) as exc:
        verdict, text = "STOPPED", str(exc) or "stopped"
    except Machine as exc:
        verdict, text = "INFRA", str(exc)
    except formats.PipeError as exc:
        verdict, text = exc.verdict, str(exc)
    except Exception as exc:  # a file that cannot be read, or a fault of this program. Python would end with 1 here, and that means "Kiln is broken"
        traceback.print_exc()
        verdict, text = "INFRA", f"the lab runner itself failed: {type(exc).__name__}: {exc}"
    print(f"{verdict}: {text}", file=sys.stderr)
    return report(verdict, text)
