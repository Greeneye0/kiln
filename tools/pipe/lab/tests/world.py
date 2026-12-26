# SPDX-License-Identifier: MIT
"""What the tests of the server labs run in: a small repository, a store with parts, and scenarios written from a text."""
import contextlib
import io
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

PIPE = Path(__file__).resolve().parents[2]
REPO = PIPE.parents[1]
if str(PIPE) not in sys.path:
    sys.path.insert(0, str(PIPE))

import formats  # noqa: E402
import keys  # noqa: E402
from lab import cli, game as games, parts, play, run as runner, scenario as scenarios, server  # noqa: E402

STAMP = "Kiln 0.2.0-fake+20260101.abcdef1"
FROM_REPO = ("labs/EVENTS.md", "tools/labbot/labbot.py", "tools/nettest/nettest.py", "managed/services/Kiln.Items/Data/items.tsv")

HITS = '''
schema  = 1
id      = "combat.hits"
about   = "Each blow of a sword hits once"
level   = "server"
touches = ["native/services/combat/**"]
limit_s = 20
[server]
new  = true
mods = ["lab-agent"]
rows = ["kiln.labbot"]
[[player]]
name = "A"
kind = "bot"
[[step]]
do = "spawn"
template = "Animal_Test_Dummy"
at = { near = "A", by = [2, 0, 0] }
as = "dummy"
[[step]]
who = "A"
do  = "swing"
at  = "dummy"
times = 3
until = { event = "swing.done", count = 3, within_s = 5 }
[[fact]]
id = "three blows hit three times"
expect = "hits(dummy) == 3"
[[control]]
id = "three blows were made"
expect = "swings(A) == 3"
'''

SHORT = HITS.replace("within_s = 5", "within_s = 0.6")  # for a fact that does not come: the wait is over soon


def plain(id="plain.start", **server_fields):
    """A scenario without a player: the server starts and stops."""
    fields = {"new": True, "mods": [], **server_fields}
    text = "\n".join(f"{k} = {toml(v)}" for k, v in fields.items())
    return f'''
schema  = 1
id      = "{id}"
about   = "It starts"
level   = "server"
touches = ["native/**"]
limit_s = 20
[server]
{text}
[[step]]
do = "mark"
name = "here"
[[fact]]
id = "the world ran"
expect = 'count("world.running") == 1'
'''


def toml(v):
    if isinstance(v, dict):
        return "{ " + ", ".join(f'{json.dumps(k)} = {toml(x)}' for k, x in v.items()) + " }"
    return json.dumps(v)


def put(path, text, mode=0o644):
    path = Path(path)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(text, encoding="utf-8")
    path.chmod(mode)
    return path


def git(repo, *args):
    env = {**os.environ, "GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_SYSTEM": os.devnull, "GIT_AUTHOR_NAME": "t", "GIT_AUTHOR_EMAIL": "t@t", "GIT_COMMITTER_NAME": "t",
           "GIT_COMMITTER_EMAIL": "t@t"}
    subprocess.run(["git", "-C", str(repo), *args], check=True, stdout=subprocess.DEVNULL, env=env)


class World(unittest.TestCase):
    """self.repo, self.store, self.runs and self.games are folders of this test alone."""

    def setUp(self):
        self.tmp = Path(tempfile.mkdtemp(prefix="lab-test-"))
        self.addCleanup(self.gone)
        self.repo, self.store, self.runs, self.games = (self.tmp / x for x in ("repo", "store", "runs", "games"))
        for f in FROM_REPO:
            (self.repo / f).parent.mkdir(parents=True, exist_ok=True)
            shutil.copy(REPO / f, self.repo / f)
        put(self.repo / "native/services/combat/hits.cpp", "// Animal_Test_Dummy\n")
        put(self.repo / "sigdb/capabilities/labbot.json", '{"kiln.labbot": {}, "combat.hits": {}}\n')
        for m in ("lab-agent", "labbot-test"):
            put(self.repo / f"mods/tests/{m}/kiln.mod.json", json.dumps(dict(id=m, version="1.0.0")))
        git(self.repo, "init", "-q")
        git(self.repo, "add", "-A")
        git(self.repo, "commit", "-qm", "begin")
        env = mock.patch.dict(os.environ, {"PIPE_STORE": str(self.store), "PIPE_RUNS": str(self.runs), "KILN_LAB_GAMES": str(self.games),
                                            "STEAMCMD": str(put(self.tmp / "no-steam", "#!/bin/sh\necho a test asks the real Steam for nothing\nexit 1\n", 0o755))})
        env.start()
        self.addCleanup(env.stop)
        for name in ("PIPE_REPORT", "PIPE_CORES", "PIPE_RAM_GB", "KILN_LAB_GAME"):
            os.environ.pop(name, None)
        for target, name, value in ((play, "INTRO_S", 0.3), (play, "ANSWER_S", 2.0), (server, "AGENT_S", 1.0), (server, "START_S", 4.0), (server, "ROWS_S", 1.0), (server, "IDLE_S", 0.3),
                                    (games, "GAME_GB", 0.0), (games, "FREE_GB", 0.0)):
            p = mock.patch.object(target, name, value)
            p.start()
            self.addCleanup(p.stop)
        was = os.getcwd()
        os.chdir(self.repo)
        self.addCleanup(os.chdir, was)
        self.make_parts()

    def gone(self):
        parts._remove(self.tmp)

    def make_parts(self):
        have = parts.Parts(self.store)
        exe = (Path(__file__).with_name("fake_server.py")).read_text(encoding="utf-8").replace("@REPO@", str(self.repo)).replace("@TESTS@", str(Path(__file__).parent))
        game = self.tmp / "made/game"
        put(game / "enshrouded_server.exe", f"#!{sys.executable} -I\n{exe}", 0o755)
        put(game / "enshrouded_server.kfc", "the game's data\n" * 100)
        put(game / "steam_api64.dll", "a library\n")
        have.add("game", "1000", game, dict(exe_sha256="0" * 64))
        wine = self.tmp / "made/wine"
        put(wine / "bin/wine", '#!/bin/sh\nexec "$@"\n', 0o755)
        put(wine / "bin/wineserver", '#!/bin/sh\nexec sleep "${FAKE_CLEARS_S:-0}"\n', 0o755)  # how long Wine takes to end what a server left
        have.add("wine", "fake-1", wine)
        have.add("prefix", "p1", put(self.tmp / "made/prefix/system.reg", "REGEDIT4\n").parent, dict(wine="fake-1"))
        kiln = self.tmp / "made/runtime"
        put(kiln / "dinput8.dll", "kiln\n")
        put(kiln / "kiln/kiln.json", '{"server": {"policy": "refuse"}}')
        put(kiln / "kiln/services/kiln-labbot.dll", "lab only\n")
        put(kiln / "kiln/stamp.json", json.dumps(dict(stamp=STAMP)))
        have.add("runtime", "r1", kiln, dict(stamp=STAMP))

    def kiln(self, name, stamp=STAMP, **faults):
        """A folder with a Kiln as it is installed, for --runtime and --last, that has these faults (fake_server.py)."""
        folder = self.tmp / "kilns" / name
        parts._remove(folder)
        shutil.copytree(self.tmp / "made/runtime", folder)
        put(folder / "kiln/stamp.json", json.dumps(dict(stamp=stamp)))
        put(folder / "kiln/services/kiln-world.dll", f"MZ\0{stamp.removeprefix('Kiln ')}\0")
        put(folder / "kiln/services/kiln-labbot.dll", f"MZ\0{stamp.removeprefix('Kiln ')}\0")
        if faults:
            put(folder / "kiln/fake-build.json", json.dumps(faults))
        return folder

    # ---- scenarios ----
    def scenario(self, text, script=None, mods=None, **fake):
        """Writes a scenario into the repository's labs/. fake: how the fake server misbehaves (kiln/config/fake.json)."""
        id = text.split('id      = "', 1)[1].split('"', 1)[0]
        if fake:
            text = text.replace("[server]\n", f'[server]\nconfig = {{ "kiln/config/fake.json" = {toml(json.dumps(fake))} }}\n', 1)
        folder = self.repo / "labs" / id
        put(folder / "scenario.toml", text)
        if script:
            put(folder / "steps.py", script)
        for name, says in (mods or {}).items():
            put(folder / "mods" / name / "kiln.mod.json", json.dumps(dict(id=name, version="1.0.0")))
            put(folder / "mods" / name / "says.txt", says)
        return folder

    def pipe(self, *args):
        """(exit code, what it printed) of `pipe lab ...`."""
        out = io.StringIO()
        with contextlib.redirect_stdout(out), contextlib.redirect_stderr(out):
            code = cli.main([str(a) for a in args])
        return code, out.getvalue()

    def run_lab(self, *args):
        """Runs the scenarios; (the result of the first, or of the only one, what was printed)."""
        code, said = self.pipe("run", *args)
        found = [json.loads(p.read_text()) for p in sorted(self.runs.glob("lab-*/*/result.json"))]
        self.assertTrue(found, said)
        if len(found) == 1:
            self.assertEqual(found[0]["exit"], code, said)
        self.found = found
        return found[0], said

    def left_behind(self):
        """Processes that belong to this test and still run."""
        out = []
        for d in Path("/proc").iterdir():
            if d.name.isdigit() and int(d.name) != os.getpid():
                try:
                    if str(self.tmp).encode() in (d / "cmdline").read_bytes() + os.readlink(d / "cwd").encode():
                        out.append(f"{d.name} {(d / 'comm').read_text().strip()}")
                except OSError:
                    pass
        return out


class Running(World):
    """A World whose scenarios are run on the fake server. After each test nothing of it may be left running or lying about."""

    def tearDown(self):
        self.assertEqual(self.left_behind(), [])
        self.assertEqual([str(p) for p in self.runs.glob("lab-*/*/try-*/lab*")], [])  # the servers' folders are gone, the evidence stays
        formats_ok = [formats.check_result({k: v for k, v in r.items() if k != "message"}) for r in getattr(self, "found", [])]
        self.assertEqual(len(formats_ok), len(getattr(self, "found", [])))

    def lab(self, text, *args, script=None, mods=None, **fake):
        self.scenario(text, script, mods, **fake)
        return self.run_lab(*args)

    # ---- helpers ----
    def setup_of(self, folder, **kw):
        known = scenarios.Known(self.repo, [self.repo / "labs"])
        s, problems = scenarios.load(folder, self.repo, known)
        self.assertEqual([str(p) for p in problems if p.level == "wrong"], [])
        scratch = self.tmp / "scratch"
        scratch.mkdir(exist_ok=True)
        setup = runner.Setup(self.repo, keys.Tree.of(str(self.repo), str(scratch)), self.store, self.runs, lambda text: None, **kw)
        for kind in ("game", "wine", "prefix", "runtime"):
            setup.choose(kind)
        return setup, known, [s]

    def process(self, *args):
        """`pipe lab ...` as a process of its own."""
        log = self.tmp / "said.txt"
        with open(log, "w") as f:
            p = subprocess.Popen([sys.executable, "-I", str(PIPE / "lab"), *args], cwd=self.repo, stdin=subprocess.DEVNULL, stdout=f, stderr=f)
        self.addCleanup(lambda: p.poll() is None and p.kill())
        return p, log

    def record_of_events(self):
        return "".join(p.read_text() for p in self.runs.glob("lab-*/*/try-*/lab/server/kiln/data/lab-agent/events.jsonl"))

    def result(self):
        return json.loads(next(self.runs.glob("lab-*/*/result.json")).read_text())

    def until(self, what, name, seconds=15):
        end = time.monotonic() + seconds
        while not what():
            self.assertLess(time.monotonic(), end, f"waited in vain for {name}")
            time.sleep(0.05)
