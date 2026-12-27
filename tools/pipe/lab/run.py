# SPDX-License-Identifier: MIT
"""Runs scenarios: each on a server of its own, several side by side, and writes one result for each.

    <runs>/<run>/<scenario>/try-N/evidence/   kept: record.json, scenario/, boot-N/{kiln.log, game.log, events.jsonl, ...}, result.json
    <runs>/<run>/<scenario>/try-N/evidence/last/, bare/   the same of the reference start: what the last release did, and the game without Kiln
    <runs>/<run>/<scenario>/try-N/lab*/       the server's folder; removed after the run (--keep-lab)
"""
import collections
import copy
from concurrent.futures import ThreadPoolExecutor
import contextlib
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sys
import threading
import time
import traceback
import types

import formats

from . import judge, scenario as scenarios, seen, server as servers, system
from .expect import Wrong
from .last import LastSource, line_here, version_line
from .mods import BuildFailed, Mods
from .parts import Parts, canonical, digest_of
from .play import Broken, CHANNEL_MODS, Lab, Machine, NotDone, ServerGone, Stopped
from .ready import known_builds, Maker, PIN, pinned

LAB_TOOLS = "kiln/services/kiln-labbot.dll"  # no release has it; without it no bot can join
BUILD = re.compile(rb"\d+\.\d+\.\d+[\w.-]*\+(?:\d{8}|nogit)\.\w+")  # the build that each of Kiln's own libraries says it is of
EVIDENCE_DAYS = 30


def build_of(part, *files):
    """The first build that one of these files of a part says it is of, or ""."""
    return next((m[0].decode() for f in files if (m := BUILD.search((part / f).read_bytes()))), "")


def class_of():
    return os.environ.get("PIPE_CLASS") or f"{system.cores()}c{round(servers.memory()[0])}g"


class Setup:
    """What a run is made with: the parts on this machine, the repository, where to write."""

    def __init__(self, repo, tree, store, runs, say, room=None, grace_s=60.0, keep_lab=False):
        """tree: the repository's keys.Tree."""
        self.repo, self.tree, self.runs, self.say = Path(repo), tree, Path(runs).expanduser(), say
        self.grace_s, self.keep_lab = grace_s, keep_lab
        self.parts = Parts(store, say)
        self.room = room or servers.Room(self.runs / ".room")
        self.chosen, self.also = {}, {}  # also: name -> the part that --also gave
        self.last_source, self.folders = None, {}  # folders: lab mod -> where its sources lie
        self._choosing = threading.Lock()
        self.at = ""  # "@<build>" where a run has several builds of the game: which one this is
        self.ask = None  # what `pipe lab drive` was asked for (driver.Ask)
        self.stop = threading.Event()
        self.maker = Maker(self.repo, self.parts, say, self.stop.is_set)
        self.games = self.maker.games

    def close(self):
        """The builds of the game that it held may go."""
        self.games.let_go()

    def choose(self, kind, key=None, how="", option=""):
        """The part of this kind that the run uses: the one named, or the only one there is. option: "last/" for the last release's."""
        have, of = [p for p in self.parts.all() if p.kind == kind], ""
        if kind == "prefix":  # another Wine would first rebuild it, in the middle of the server's start
            wine = self.chosen["wine"].key
            have, of = [p for p in have if p.facts.get("wine") == wine], f" made with wine/{wine}"
            how = f"Make one with that Wine and add it with --fact wine={wine}."
        if key:
            got = [p for p in have if p.key == key] or [p for p in have if len(key) >= 8 and p.digest.startswith(key)]
            if len(got) != 1:
                raise Machine(f"this machine has no part {kind}/{key}{of}; it has {', '.join(p.key for p in have) or 'none of that kind'}. {how}")
        else:
            got = have
            if not got:
                raise Machine(f"this machine has no part of the kind {kind}{of}. {how}")
            if len(got) > 1:
                raise Broken(f"this machine has several parts of the kind {kind}: name one with --{kind}: {', '.join(p.key for p in got)}")
        if kind == "game" and not self.games.hold(got[0]):
            raise Machine(f"part {got[0].name} was dropped just now: start again")
        self.chosen[option + kind] = got[0]
        return got[0]

    def choose_wine(self, key=None):
        """The Wine named, else the one KILN_LAB_WINE names (9: Ubuntu's Wine 9.0), else the server image's, for labs should run as players' servers do.
        Only that last one can be fetched."""
        key, tag = key or os.environ.get("KILN_LAB_WINE"), pinned(self.repo).get("TAG")
        if (key or tag) == tag:
            self.maker.wine()
        return self.choose("wine", key or tag, f"The server image's Wine is meant ({PIN}); KILN_LAB_WINE or --wine names another.")

    def on(self, game):
        """The same with another build of the game: it shares the machine's room, the parts and the stop with this one."""
        other = copy.copy(self)
        other.chosen = {k: p for k, p in self.chosen.items() if k != "last/game"}
        other.at = f"@{other.choose_game(game).key}"
        other.choose_last_game()
        return other

    def choose_last_source(self, source, home, starts=True):
        """source: the sources of the last release (last.py). home: an empty folder. starts: whether a scenario starts it."""
        self.last_source = LastSource(source, home, self.repo, self.parts, self.say, self.stop.is_set)
        if starts:
            self.choose_last_game()

    def choose_last_game(self):
        """The build of the game for the last release, when it does not know the one that this commit is for. Asked again by a reference start, which nobody
        foresaw."""
        with self._choosing:
            game, known = self.chosen["game"], known_builds(self.repo)
            its = game.facts.get("exe_sha256")
            if "last/game" in self.chosen or not self.last_source or its not in known or its in self.last_source.builds:
                return
            if build := self.last_source.common(known):
                self.say(f"the last release does not know the game build {game.key}; the newest that both know is {build}")
                self.choose("game", self.maker.game(build=str(build)).key, option="last/")

    def choose_game(self, game=None, source=None):
        """game: a build, or old, new, current (game.py). source: a folder with the dedicated server to take it from."""
        if source:
            got = self.maker.game(source)
            if game and got.key != game:
                raise Broken(f"{source} holds the game build {got.key}, and --game names {game}")
            game = got.key
        elif not game:
            game = self.maker.game().key
        elif game in ("old", "new", "current"):
            game = self.games.named(game).key
        elif game.isdigit():
            game = self.maker.game(build=game).key
        return self.choose("game", game)

    def choose_machine(self, game=None, wine=None, prefix=None, source=None):
        """The game, Wine and a prefix of it: those named, or the right ones of this machine, which are made when they are not there. On Windows the game alone."""
        self.choose_game(game, source)
        if system.WINDOWS:
            if wine or prefix:
                raise Broken("--wine and --prefix: on Windows the server runs without Wine")
            return
        got = self.choose_wine(wine)
        if not prefix and not any(p.kind == "prefix" and p.facts.get("wine") == got.key for p in self.parts.all()):
            prefix = self.maker.prefix(got).key
        self.choose("prefix", prefix)

    def snapshot(self, game=None):
        """The game's boot data for this game build and this commit's tool, when it was made before (prepare.py). Without it a start takes minutes longer, and
        nothing else changes."""
        from .prepare import tool_hash
        game = game or self.chosen["game"]
        meant = dict(exe_sha256=game.facts.get("exe_sha256", ""), game=game.key, tool=tool_hash(self.repo))
        return next((p for p in self.parts.all() if p.kind == "snapshot" and p.facts.get("exe_sha256") and all(p.facts.get(k) in (v, None) or not v for k, v in meant.items())), None)

    @property
    def last(self):
        """The last released Kiln, or None when nobody named it."""
        return self.kiln("last/") if "last/runtime" in self.chosen else None

    def kiln(self, which=""):
        c = self.chosen
        return servers.Kiln(c[which + "runtime"], [c[which + "tools"]] if which + "tools" in c else [])

    def has_bots(self, kiln, option):
        """Raises when no bot could join a server with this Kiln."""
        if not any(LAB_TOOLS in p.manifest["files"] for p in kiln.parts):
            raise Machine(f"the scenario has bots, and neither part {kiln.runtime.name} nor a tools part has {LAB_TOOLS}. No release has it: "
                          f"bring it as a part (pipe lab part add tools NAME FOLDER) and name it with {option}")
        for t in [t for t in kiln.tools if LAB_TOOLS in t.manifest["files"]]:  # Kiln hooks nothing for a service of another build, and no bot could join
            its, kilns = build_of(t, LAB_TOOLS), build_of(kiln.runtime, *(f for f in kiln.runtime.manifest["files"] if f.startswith("kiln/services/") and f.endswith(".dll")))
            if its and kilns and its != kilns:
                raise Machine(f"{LAB_TOOLS} in part {t.name} is of the build {its}, and this Kiln is {kilns}: Kiln takes only a library of its own build. "
                              "Bring the one that was built together with this Kiln")

    def parted(self, s, mods, reference=False):
        """What a scenario is put together from. reference: every start has the last released Kiln."""
        if reference:
            self.choose_last_game()
        c, both = self.chosen, "last" in s.kilns and s.hands_over
        game = c["last/game"] if "last/game" in c and (reference or both) else c["game"]
        if self.at and both and game is not c["game"]:
            raise Machine(f"the scenario hands a world from the last release to this Kiln, and the last release does not know the game build {c['game'].key}: "
                          "nothing can be said here about that build")
        world = self.parts.need("world", f"{s.world}@{game.key}", f"pipe lab world make {s.world} --from SAVE makes it, and pipe lab game new {game.key} takes "
                                "over all worlds of an older build.") if s.world else None
        kilns = {} if self.ask and self.ask.deploy else {k: self.last if reference or k == "last" else self.kiln() for k in s.kilns}
        for k, kiln in kilns.items():
            if kiln is None:
                raise Machine("the scenario starts the last release too, and nobody named it: --last FOLDER, an installed Kiln, and --last-tools")
            if set(s.mods) & set(CHANNEL_MODS):
                self.has_bots(kiln, "--last-tools" if reference or k == "last" else "--tools")
            if reference or k == "last":
                kiln.mods = self.mods_for_last(kiln, s)
                if "last/game" in c and game is not c["last/game"]:
                    kiln.game = c["last/game"]
                    kiln.snapshot = self.snapshot(kiln.game)
        more = [self.files_of(s.files)] if s.files else []
        for name in s.also:
            if name not in self.also:
                raise Broken(f"the scenario needs files that are not in the repository: --also {name}=FOLDER, laid out as in the server's folder")
            more.append(self.also[name])
        return servers.Parted(game, c.get("wine"), c.get("prefix"), kilns, {m: mods[m] for m in s.mods}, None if self.ask and self.ask.deploy else self.snapshot(game), world, s.kiln, more)

    def mods_for_last(self, kiln, s):
        """The scenario's mods for the last release, or {} when it loads the same as this Kiln."""
        here, its = line_here(self.repo), self.last_source.line if self.last_source else version_line(kiln_name(kiln))
        if not s.mods or not here or not its or here == its:
            return {}
        if not self.last_source:
            raise Broken(f"the lab mods of this commit are for Kiln {here}, and the last release is a Kiln {its}, which does not load them: name its source archive "
                         "with --last-source")
        return self.last_source.mods({m: self.folders[m] for m in s.mods})

    def files_of(self, folder, name=""):
        """The part of a folder whose files go into the server's folder."""
        key = digest_of(self.parts.table(folder))[:24]
        return self.parts.add("files", f"{name}@{key}" if name else key, folder)


def script_of(s):
    """The functions of steps.py: (verbs, functions of expect)."""
    if not s.script:
        return {}, dict(judge.FUNCTIONS)
    name = "lab_steps_" + hashlib.sha256(str(s.script).encode()).hexdigest()[:12]
    module = types.ModuleType(name)
    module.__file__ = str(s.script)
    try:
        exec(compile(s.script.read_bytes(), str(s.script), "exec"), vars(module))  # not imported: that would leave its compiled form in the repository
    except Exception as exc:
        raise Broken(f"steps.py cannot be loaded: {type(exc).__name__}: {exc}") from None
    own = {n: f for n, f in vars(module).items() if callable(f) and not n.startswith("_") and getattr(f, "__module__", "") == name}
    first = {n: next(iter(f.__code__.co_varnames[:f.__code__.co_argcount]), "") for n, f in own.items() if hasattr(f, "__code__")}
    return {n: own[n] for n in own if first.get(n) == "lab"}, {**judge.FUNCTIONS, **{n: own[n] for n in own if first.get(n) == "record"}}


def bot_client(repo):
    """The commit's own client of the control channel (tools/labbot)."""
    folder = str(Path(repo) / "tools/labbot")
    if folder not in sys.path:
        sys.path.append(folder)
    import labbot
    return labbot


def play(s, setup, parted, folder, evidence):
    """One run on one server. Returns (how it ended, why, the record, whether the last stop was clean, what it used)."""
    evidence.mkdir(parents=True)
    shutil.copytree(s.folder, evidence / "scenario", ignore=shutil.ignore_patterns("mods", "__pycache__"))
    record = judge.Record(evidence, agent=judge.AGENT in s.mods)
    use = dict(cpu_s=0.0, peak_mb=0)
    end, why, unclean = "done", "", ""

    def one(f):
        """Runs a part of the course; says how it ended."""
        try:
            f()
            return "done", ""
        except Stopped as exc:
            return "stopped", str(exc)
        except Broken as exc:
            return "broken", str(exc)
        except Machine as exc:
            return "machine", str(exc)
        except ServerGone as exc:
            return "gone", str(exc)
        except NotDone as exc:
            return "early", f"{lab.doing}: {exc}"
        except OSError as exc:
            return "machine", f"{type(exc).__name__}: {exc}"
        except Exception as exc:  # what steps.py did not expect, with its place; or the runner itself
            (evidence / "error.txt").write_text(traceback.format_exc(), encoding="utf-8")
            at = [x for x in traceback.extract_tb(exc.__traceback__) if s.script and x.filename == str(s.script)]
            if at:
                return "broken", f"{lab.doing}: {type(exc).__name__}: {exc} ({at[-1].filename.rsplit('/', 1)[-1]}:{at[-1].lineno})"
            return "machine", f"{lab.doing}: the lab runner itself failed: {type(exc).__name__}: {exc} (error.txt beside the evidence has the place)"

    with setup.room.slot(setup.say, setup.stop.is_set), setup.room.ports() as ports:
        lab = Lab(s, record, None, None)
        lab.stop_asked = setup.stop.is_set
        bench = lab.bench = servers.Bench(s, record, parted, setup.parts, setup.room, folder, evidence, ports, lambda text: setup.say(f"{s.id}: {text}"), setup.grace_s, setup.ask)
        lab.repo = setup.repo

        def course():
            verbs, _ = script_of(s)
            lab.lib = bot_client(setup.repo)
            lab.heed()
            bench.lay_out(lab.heed)
            lab.heed()
            if not s.driver:  # that step starts it
                bench.start(lab)
                lab.everybody(first=True)
            lab.run(verbs)
        try:
            end, why = one(course)
            if bench.keeper:
                after, words = one(lambda: bench.stop(lab, "stop" if end in ("done", "early") else "kill"))
                if after != "done" and end in ("done", "early"):
                    end, why = after, words
            unclean = bench.unclean if end in ("done", "early") else ""  # a driver may have stopped it itself
        finally:
            after, words = one(lambda: bench.close(lab))
            if after == "machine" and end not in ("stopped", "machine"):
                end, why = after, words
        # what a server wrote through a link would be in every later lab
        after, words = one(lambda: bench.look("after the stop"))
        if after == "machine" and end not in ("stopped", "machine"):
            end, why = after, words
        use.update(cpu_s=bench.cpu_s, peak_mb=bench.peak_mb)
    return end, why, record, unclean, use


def steps_a_second(record):
    """The slowest start's rate: counted by the agent, else from Kiln's own minute lines. None when one start has neither."""
    rates = []
    for x in record.health.get("starts", []):
        try:
            rates.append(x["steps_per_s"] if "steps_per_s" in x else
                         float(json.loads(record.file(x["start"], "tick-stats.jsonl").read_text("utf-8").splitlines()[-1])["rate"]))
        except (OSError, ValueError, KeyError, IndexError, TypeError):
            return None
    return min(rates, default=None)


def late(record):
    """The first step whose `until` waited in vain, in words, or ""."""
    return next((f"step {x['n']} ({x['do']}) went on in vain: {x['why']}" for x in record.steps if x.get("outcome") == "late"), "")


def judged(s, record, end, why, unclean="", last=None):
    """(verdict, message, facts, controls) of what a run left behind. last: what the last release did with it (`ask_last`), or None."""
    facts, controls = [], []
    try:
        _, functions = script_of(s)
        facts, controls = judge.answers(s, record, functions)
    except Exception as exc:  # only a run that was played can show a mistake in a fact; any other has its reason already
        if end in ("done", "early"):
            at = next((f" ({Path(x.filename).name}:{x.lineno})" for x in reversed(traceback.extract_tb(exc.__traceback__))), "")
            return "BROKEN", str(exc) if isinstance(exc, (Wrong, Broken)) else f"a function for expect ended with {type(exc).__name__}: {exc}{at}", [], []
    verdict, message = judge.decide(end, why, facts, controls, unclean, steps_a_second(record), s.steady, late(record), last)
    return verdict, message, facts, controls


def kiln_name(kiln):
    """The version of a Kiln, from its own files where they say it."""
    said = build_of(kiln.runtime, *sorted(f for f in kiln.runtime.manifest["files"] if f.startswith("kiln/services/") and f.endswith(".dll")))
    return said or kiln.runtime.facts.get("stamp", "").removeprefix("Kiln ") or kiln.runtime.name


def ask_last(s, setup, mods, home, record):
    """The reference start: the same scenario on the last released Kiln, here and now. What came of it, for judge.blame_…"""
    setup.say(f"{s.id}: red; the last release plays it on this machine")
    got = one_play(s, setup, lambda: setup.parted(s, mods, reference=True), home / "lab-last", home / "evidence/last")
    if got.end == "stopped":
        raise Stopped(got.why)
    _, _, facts, controls = judged(s, got.record, got.end, got.why, got.unclean)
    c, name = setup.chosen, kiln_name(setup.last)
    if older := c.get("last/game"):
        name += f" on the game build {older.key}, the newest that it knows"
    out = dict(name=name, end=got.end, why=got.why, facts=facts, controls=controls, bare=None, bare_why="")
    if got.end == "gone" or older and record.end["end"] == "gone":  # two builds of the game: is it the new one alone that does not start here?
        empty = scenarios.Scenario(s.folder, id=s.id)
        bare = one_play(empty, setup, lambda: servers.Parted(c["game"], c.get("wine"), c.get("prefix"), {}, {}), home / "lab-bare", home / "evidence/bare")
        if bare.end == "stopped":
            raise Stopped(bare.why)
        out.update(bare=bare.end == "done" if bare.end in ("done", "gone") else None, bare_why=bare.why)
    record.end["last"] = out
    return out


Played = collections.namedtuple("Played", "end why record unclean use parted")


def one_play(s, setup, parted, folder, evidence):
    """Puts a server together, plays the scenario on it and takes it away again. parted: gives its parts. Nothing it runs into is raised."""
    folder.mkdir(parents=True)
    parts, record, unclean, use = None, judge.Record(evidence), "", dict(cpu_s=0.0, peak_mb=0)
    try:
        parts = parted()
        end, why, record, unclean, use = play(s, setup, parts, folder, evidence)
    except Stopped as exc:
        end, why = "stopped", str(exc)
    except Broken as exc:
        end, why = "broken", str(exc)
    except (Machine, OSError) as exc:
        end, why = "machine", str(exc)
    finally:
        if not setup.keep_lab:
            _remove(folder)
    evidence.mkdir(parents=True, exist_ok=True)
    record.health["steps_per_s"] = steps_a_second(record)
    record.end = dict(end=end, why=why, unclean=unclean)
    record.save(evidence / "record.json")
    return Played(end, why, record, unclean, use, parts)


def one_run(s, setup, mods, home, n):
    """One try of one scenario, as a result in the pipeline's format with a `message` beside it."""
    began, clock = formats.now(), time.monotonic()
    home, evidence = home / f"try-{n}", home / f"try-{n}/evidence"
    end, why, record, unclean, use, parted = one_play(s, setup, lambda: setup.parted(s, mods), home / "lab", evidence)
    verdict, message, facts, controls = judged(s, record, end, why, unclean)
    if judge.asks_last(verdict, end) and setup.last:
        try:
            last = ask_last(s, setup, mods, home, record)
            verdict, message, facts, controls = judged(s, record, end, why, unclean, last)
        except Stopped as exc:
            verdict, message = "STOPPED", str(exc)
        record.save(evidence / "record.json")
    parts = parted.told() if parted else {}
    if "last" in record.end:
        parts.update({f"last/{p.kind}": f"{p.key} {p.digest[:16]}" for p in (*setup.last.parts, setup.chosen.get("last/game")) if p})
    result = result_of(s, setup, verdict, message, facts, controls, parts, record, began=began, wall_s=round(time.monotonic() - clock, 1), cpu_s=use["cpu_s"],
                       peak_mb=use["peak_mb"], evidence=str(evidence))
    (evidence / "result.json").write_text(json.dumps(result, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")
    return result


def result_of(s, setup, verdict, message, facts, controls, parts, record, **more):
    tree = setup.tree
    wrong = [f for f in facts if f["ok"] is not True] + [c for c in controls if c["ok"] is not True]
    lines = {x["id"]: x["line"] for x in s.facts + s.controls}
    file = scenarios._short(s.folder / "scenario.toml", setup.repo)
    findings = [dict(test=x["id"], file=file, line=lines.get(x["id"], 1), message=f"{x['expect']}: {'not seen: ' if x['ok'] is None else ''}{x['found']}") for x in wrong]
    if verdict != "PASS" and not findings:
        findings = [dict(test=s.id, file=file, line=1, message=message)]
    key = hashlib.sha256(canonical([s.id, scenario_hash(s), parts])).hexdigest()
    out = formats.new_result(step=f"lab/{s.id}{setup.at}", key=key, verdict=verdict, exit=formats.EXIT[verdict], commit=tree.commit, tree=tree.tree, dirty=tree.dirty,
                             machine=os.environ.get("PIPE_MACHINE") or system.machine(), image=os.environ.get("PIPE_IMAGE", "unsealed"),
                             tests=dict(run=len([f for f in facts + controls if f["ok"] is not None]), skipped=len([f for f in facts + controls if f["ok"] is None]), why={}),
                             findings=findings, again=f"pipe lab run {s.id}" + (f" --game {setup.at[1:]}" if setup.at else ""), facts=facts, controls=controls, parts=parts, health=record.health,
                             **{"class": class_of()}, **more)
    return dict(out, message=message)


def scenario_hash(s):
    return hashlib.sha256(canonical([[p.relative_to(s.folder).as_posix(), hashlib.sha256(p.read_bytes()).hexdigest()] for p in sorted(s.folder.rglob("*"))
                                     if p.is_file() and "__pycache__" not in p.parts])).hexdigest()


def tries(s, setup, mods, home, once, alone):
    """The run, and the second one that a red gets: alone on this machine. What is INFRA goes to another machine, which is not ours to give."""
    with alone.shared():
        got = [one_run(s, setup, mods, home, 1)]
    setup.say(line_of(got[0]))
    if judge.again(got[0]["verdict"]) == "alone" and not once and not setup.stop.is_set():
        with alone.whole():
            setup.say(f"{s.id}: red, once more, alone")
            got.append(one_run(s, setup, mods, home, 2))
        setup.say(line_of(got[1]))
    out = judge.combine(got)
    out["exit"] = formats.EXIT[out["verdict"]]
    write_result(home / "result.json", out)
    return out


def write_result(path, result):
    formats.check_result({k: v for k, v in result.items() if k != "message"}, str(path))
    formats.write_atomic(str(path), (json.dumps(result, ensure_ascii=False, indent=1) + "\n").encode())


class Alone:
    """Runs share the machine; a second try has it for itself (as far as this runner's own labs go)."""

    def __init__(self):
        self.c, self.running, self.wants = threading.Condition(), 0, 0

    @contextlib.contextmanager
    def shared(self):
        with self.c:
            self.c.wait_for(lambda: self.running >= 0 and not self.wants)
            self.running += 1
        try:
            yield
        finally:
            with self.c:
                self.running -= 1
                self.c.notify_all()

    @contextlib.contextmanager
    def whole(self):
        with self.c:
            self.wants += 1
            self.c.wait_for(lambda: self.running == 0)
            self.wants -= 1
            self.running = -1
        try:
            yield
        finally:
            with self.c:
                self.running = 0
                self.c.notify_all()


def line_of(r):
    took = f"{r['wall_s']:.0f} s"
    return f"{r['verdict']:7} {r['step'].removeprefix('lab/')} ({took}): {r['message']}"


def boots_of(result):
    """What the starts of a run left that had the Kiln which is judged, not the last release: their folders in the evidence."""
    return [Path(result["evidence"]) / f"boot-{x['start']}" for x in (result.get("health") or {}).get("starts", []) if x["kiln"] != "last" and result.get("evidence")]


def rows_of(result):
    """{capability row: "available" or why not} as the first of those starts left them, or {}."""
    got = [c for f in boots_of(result)[:1] for c in servers.seen_json(f / "capabilities.json").get("capabilities") or []]
    return {c["name"]: c["state"] if c["state"] == "available" else f"{c['state']}: {c.get('reasonText', '')}" for c in got}


def errors_of(result):
    """{an error line of a run's starts without its time and numbers: the line}. The numbers are other ones in every start."""
    logs = [f / "kiln.log" for f in boots_of(result)]
    lines = [x for f in logs if f.is_file() for x in seen.errors(f.read_text(encoding="utf-8", errors="replace"))]
    return {re.sub(r"0x[0-9a-fA-F]+|\d+", "N", x): x for x in lines}


ANSWERS = ("PASS", "FAIL")  # what says something about Kiln


def games_table(found, builds, results):
    """What each scenario says on each build of the game, and what works on the first build and not on the others: when the game got an update, that is what
    porting Kiln to it has to do. results: as run_all gives them."""
    n, wide = len(builds), max(len(s.id) for s in found) + 2
    out, worse = [f"{'':{wide}}" + "".join(f"{b:12}" for b in builds)], []
    rows, errors = ({b: {} for b in builds} for _ in range(2))
    for i, s in enumerate(found):
        got = results[i * n:(i + 1) * n]
        out.append(f"{s.id:{wide}}" + "".join(f"{r['verdict']:12}" for r in got).rstrip())
        for b, r in zip(builds, got):
            rows[b].update(rows_of(r))
            errors[b].update(errors_of(r))
        held = {f["id"] for f in got[0]["facts"] or () if f["ok"] is True}
        if got[0]["verdict"] not in ANSWERS:
            worse += [f"{s.id} on {builds[0]} gives no answer, so there is nothing to compare: {got[0]['message']}"]
        for b, r in zip(builds[1:], got[1:]):
            lost = [f"{f['id']}: {f['found']}" for f in r["facts"] or () if f["id"] in held and f["ok"] is not True]
            if lost or r["verdict"] != got[0]["verdict"] or r["verdict"] not in ANSWERS:
                worse += [f"{s.id} on {b}: {r['message']}", *(f"    {x}" for x in lost)]
    for b in builds[1:]:
        off = {k: rows[b].get(k, "absent") for k, state in rows[builds[0]].items() if state == "available" and rows[b].get(k) != "available"}
        if rows[builds[0]] and not rows[b]:
            worse += [f"Kiln tells no capability rows at all with {b}"]
        elif off:
            worse += [f"capability rows that are on with {builds[0]} and not with {b}: {len(off)}", *(f"    {k} is {why}" for k, why in sorted(off.items()))]
        if new := [x for k, x in errors[b].items() if k not in errors[builds[0]]]:
            worse += [f"error lines of Kiln that only {b} has: {len(new)}", *(f"    {x[:300]}" for x in new[:40])]
    return "\n".join([*out, "", *(worse or [f"every lab says on {', '.join(builds[1:])} what it says on {builds[0]}"])])


MEANS = {"PASS": "Kiln does here what it should.", "FAIL": "Kiln is broken here, or the scenario asks for what Kiln never promised.",
         "UNSURE": "This says nothing about Kiln, neither good nor bad.", "INFRA": "The machine or a part of the lab failed. Nothing is known about Kiln.",
         "BROKEN": "The lab itself is wrong: its scenario, its script or its mod. Nothing is known about Kiln.", "STOPPED": "Somebody stopped it."}


def told(s, r):
    """A result for a person who wants to know whether Kiln is broken, and where."""
    out = [line_of(r)]
    if r["verdict"] != "PASS":
        at = r["findings"][0] if r["findings"] else {}
        out += [f"        {MEANS[r['verdict']]}"]
        out += [f"        what is asked: {at['file']}:{at.get('line', 1)}"] if at.get("file") else []
        out += [f"        the code it is about: {', '.join(s.touches)}"] if r["verdict"] in ("FAIL", "UNSURE") else []
    return "\n".join(out)


def run_all(found, setup, known, once=False, on=()):
    """Every scenario; returns their results in the order given. A lab mod that does not compile makes all that need it BROKEN.
    on: several Setups that differ in their build of the game. Then each scenario runs on each of them, side by side, and has as many results, one
    after another."""
    home = setup.runs / f"lab-{time.strftime('%Y%m%d-%H%M%S', time.gmtime())}-{os.urandom(3).hex()}"
    home.mkdir(parents=True)
    sweep(setup.runs, home)
    setup.parts.tidy([*setup.chosen.values(), *setup.also.values()])
    setup.games.tidy()
    setup.say(f"run {home}")
    wanted = {}
    for s in found:
        for m in s.mods:
            folder = known.mod(m, s)
            if wanted.setdefault(m, folder) != folder:
                raise Broken(f"two scenarios of this run have different mods called {m}: {wanted[m]} and {folder}; run them one after the other")
    setup.folders.update(wanted)
    mods, broken = {}, None
    try:
        mods = Mods(setup.repo, setup.parts, setup.tree.files, setup.say, setup.stop.is_set).get(wanted)
    except BuildFailed as exc:
        broken = exc
        (home / "mods-build.txt").write_text(exc.output, encoding="utf-8")
    alone = Alone()

    def one(s, setup, name):
        if broken:
            r = result_of(s, setup, "BROKEN", str(broken), [], [], {}, judge.Record())
            r["findings"] = [dict(test=s.id, file=f, line=n, message=m) for f, n, m in broken.found] or r["findings"]
            (home / name).mkdir()
            write_result(home / name / "result.json", r)
            setup.say(line_of(r))
            return r
        try:
            return tries(s, setup, mods, home / name, once, alone)
        except Exception as exc:  # a full disk, or a fault of the runner: the other scenarios keep their results
            traceback.print_exc()
            r = result_of(s, setup, "INFRA", f"the lab runner itself failed: {type(exc).__name__}: {exc}", [], [], {}, judge.Record())
            setup.say(line_of(r))
            return r
    todo = [(s, x, s.id + x.at) for s in found for x in on or [setup]]
    with ThreadPoolExecutor(max(1, setup.room.slots)) as pool:
        return home, list(pool.map(lambda x: one(*x), todo))


_held = []


def sweep(runs, home):
    """Holds this run's folder, and removes the server folders of runs whose runner was killed. Evidence stays for EVIDENCE_DAYS."""
    while True:
        home.mkdir(parents=True, exist_ok=True)
        f = open(home / ".held", "w")
        system.lock(f, wait=True)
        with contextlib.suppress(OSError):
            if os.path.samestat(os.fstat(f.fileno()), os.stat(home / ".held")):
                break
        f.close()  # between these two lines another sweep took the folder for one whose runner is gone
    _held.append(f)  # as long as this process lives
    for old in Path(runs).glob("lab-*"):
        with contextlib.suppress(OSError, Machine):
            left, aged = list(old.glob("*/try-*/lab*")), time.time() - old.stat().st_mtime > EVIDENCE_DAYS * 86400
            if old == home or not left and not aged:
                continue
            with open(old / ".held", "a") as g:
                if not system.lock(g):
                    continue
                for x in left:
                    servers.end_all(x)
                    _remove(x)
                if aged:
                    _remove(old)
    for old in Path(runs).glob("try-*"):  # a kept server (host.py) that was killed: nothing of it is evidence
        with contextlib.suppress(OSError, Machine):
            if old == home or not any(old.iterdir()):  # empty: it begins just now
                continue
            with open(old / ".held", "a") as g:
                if not system.lock(g):
                    continue
                servers.end_all(old)
                _remove(old)


def again_from(folder, repo, use=None):
    """Judges kept evidence again, with the scenario that lies in it or another version of it. (verdict, message, facts, controls)"""
    folder = Path(folder)
    record = judge.Record.load(folder)
    s, problems = scenarios.questions(use or folder / "scenario", repo)
    if problems:
        raise Broken("; ".join(map(str, problems[:3])) + (f"; {len(problems) - 3} more" if len(problems) > 3 else ""))
    last = record.end.get("last")
    if last and (folder / "last/record.json").is_file():  # its facts with this version of the scenario too
        then = judge.Record.load(folder / "last")
        last = dict(last, **dict(zip(("facts", "controls"), judged(s, then, last["end"], last["why"])[2:])))
    return judged(s, record, record.end["end"], record.end["why"], record.end["unclean"], last)


def _remove(folder):
    from .parts import _remove as remove
    if Path(folder).exists():
        remove(folder)
