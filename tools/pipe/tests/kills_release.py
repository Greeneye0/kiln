# SPDX-License-Identifier: MIT
"""A run that builds a release (`pipe run release`), its engine killed at 20 random moments and started again: the folder that is delivered is the
same, and nobody ever finds half a one. The steps are small, but what signs, sums and delivers are a release's own scripts; the signer is a
stand-in that never gives the same signature twice."""
import concurrent.futures
import importlib.util
import os
import random
import re
import shutil
import signal
import subprocess
import sys
import tempfile
import time
import unittest

from tests.made_up import PIPE, MadeUp
import graph
import keys
import known
import runs
import store

KILN = os.path.dirname(os.path.dirname(PIPE))
KILLS, WORKERS = 20, int(os.environ.get("KILL_WORKERS") or os.environ.get("PIPE_CORES") or 4)
V = "1.0.0-dev.2"
STEPS = '''
[input.release]
why = "the folder"
[input.symbols]
why = "the debug symbols"
[stage.cli]
why = "the programs"
steps = ["sign-programs"]
[stage.runtime]
why = "the runtime"
steps = ["release-stage", "runtime-zip"]
files = ["release/runtime/kiln-runtime-{version}.zip"]
[stage.folder]
why = "the rest"
steps = ["docs-site", "folder-texts"]

[target.release-checks]
why = "the checks"
steps = ["sums", "each"]
[target.release]
why = "a release"
steps = ["sign-programs", "release-stage", "runtime-zip", "docs-site", "folder-texts", "server-image", "sign-updater", "release-checks", "deliver"]

[step.rust-stamped-windows-signed]
run = "run/make.sh programs"
why = "two programs"
kind = "build"
src = ["src/*.exe"]
out = ["cli/*.exe"]

[step.sign-programs]
run = "pipeline/run/sign.py programs"
verify = "pipeline/run/sign.py programs --verify"
why = "they are signed"
kind = "effect"
src = ["pipeline/run/signed-names.txt", "tools/pipe/*.py", "tools/release/lib/*"]
deps = ["rust-stamped-windows-signed"]
out = ["release/runtime/kilnctl.exe", "release/sdk/kiln.exe", "signed.jsonl"]
needs = ["pc"]
env = ["KILN_RELEASE_NAME", "SIGNER"]
private = ["KILN_RELEASE_PRIVATE"]

[step.release-stage]
run = "run/make.sh stage"
why = "symbols"
kind = "pack"
src = ["src/*.txt"]
out = ["symbols/core/kiln-core.pdb", "rest/x.txt"]

[step.runtime-zip]
run = "run/make.sh runtime"
why = "the runtime"
kind = "pack"
deps = ["release-stage:rest/*", "sign-programs"]
out = ["release/runtime/*.zip"]

[step.docs-site]
run = "run/make.sh docs"
why = "many small files"
kind = "pack"
out = ["release/sdk/api/**"]

[step.folder-texts]
run = "run/make.sh texts"
why = "SHA256SUMS"
kind = "pack"
src = ["pipeline/run/folder-view.py", "tools/release/lib/release.py"]
deps = ["sign-programs:release/**", "runtime-zip", "docs-site"]
out = ["release/SHA256SUMS"]

[step.server-image]
run = "run/make.sh image"
why = "an image"
kind = "check"
src = ["release:runtime/*.zip"]
deps = ["stage:runtime"]
out = ["image.tar"]

[step.sign-updater]
run = "run/make.sh updater"
verify = "run/make.sh updater-there"
why = "a key"
kind = "effect"
out = ["updater.pub", "signed.jsonl"]
needs = ["pc"]

[step.sums]
run = "run/make.sh sums"
why = "SHA256SUMS matches"
kind = "check"
src = ["release:**", "tools/release/lib/release.py"]

[step.each]
discover = ["release:runtime/*.zip"]
name = "path"
run = "run/make.sh each {path}"
why = "each file"
kind = "check"

[step.deliver]
run = "pipeline/run/deliver.py"
verify = "pipeline/run/deliver.py --verify"
why = "it is where it is published from"
kind = "effect"
src = ["tools/pipe/*.py", "tools/release/lib/release.py"]
deps = ["folder-texts", "sign-programs", "runtime-zip", "docs-site", "release-stage:symbols/**", "server-image", "sign-updater"]
needs = ["pc"]
env = ["KILN_RELEASE_NAME"]
private = ["KILN_RELEASE_PRIVATE"]
'''
MAKE = f'''#!/bin/bash
set -euo pipefail
sleep 0.1
o=$PIPE_OUT d=$PIPE_DEP
case $1 in
  programs) mkdir "$o/cli"; cp src/kilnctl.exe src/kiln.exe "$o/cli/" ;;
  stage) mkdir -p "$o/symbols/core" "$o/rest"; cat src/a.txt >"$o/symbols/core/kiln-core.pdb"; cat src/a.txt >"$o/rest/x.txt" ;;
  runtime) mkdir -p "$o/release/runtime"; cat "$d/release-stage/rest/x.txt" "$d/sign-programs/release/runtime/kilnctl.exe" >"$o/release/runtime/kiln-runtime-{V}.zip" ;;
  docs) mkdir -p "$o/release/sdk/api"; for i in $(seq 150); do echo "page $i" >"$o/release/sdk/api/$i.html"; done ;;
  texts) python3 -I pipeline/run/folder-view.py "$TMPDIR/all" "$d"/*/release; python3 -I tools/release/lib/release.py sums "$TMPDIR/all"
         mkdir "$o/release"; cp "$TMPDIR/all/SHA256SUMS" "$o/release/" ;;
  image) sha256sum "$PIPE_IN"/release/runtime/*.zip | cut -c1-9 >/dev/null; echo "an image" >"$o/image.tar" ;;
  updater) echo "a key" >"$o/updater.pub"; echo '{{"t": "'"$(date +%s%N)"'", "path": "/o/linux/x", "updater": "0"}}' >"$o/signed.jsonl" ;;
  updater-there) [[ $(<"$o/updater.pub") == "a key" ]] ;;
  sums) python3 -I tools/release/lib/release.py sums "$PIPE_IN/release" --check ;;
  each) grep -q 'made-up signature' "$PIPE_IN/release/$2" ;;
esac
'''


def helpers():
    """What release_sign.py signs its made-up programs with."""
    spec = importlib.util.spec_from_file_location("release_sign", f"{KILN}/pipeline/run/tests/release_sign.py")
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


class Killed(MadeUp):
    def setUp(self):
        super().setUp()
        signs = helpers()
        for path in ("pipeline/run/sign.py", "pipeline/run/deliver.py", "pipeline/run/folder-view.py", "pipeline/run/signed-names.txt", *(f"tools/release/lib/{n}" for n in
                     ("release.py", "sign_relay.py", "pe_equiv.py")), *(f"tools/pipe/{n}" for n in os.listdir(PIPE) if n.endswith(".py"))):
            os.makedirs(os.path.dirname(f"{self.repo}/{path}"), exist_ok=True)
            shutil.copy(f"{KILN}/{path}", f"{self.repo}/{path}")
        os.makedirs(f"{self.repo}/src")
        for n in ("kilnctl", "kiln"):
            with open(f"{self.repo}/src/{n}.exe", "wb") as f:
                f.write(signs.pe(n.encode()))
        self.write("src/a.txt", "a line\n")
        self.write("run/make.sh", MAKE)
        self.write(f"docs/kiln/release-notes/{V}.toml", f'schema = 1\nversion = "{V}"\napi = "1.0.0"\nchannels = ["dev"]\nheadline = "One line"\nhold = ""\nsign_off = []\n'
                   '[nexus]\nbanner = ""\nfiles = []\n[build]\nnexus = "off"\n')
        self.write(f"docs/kiln/release-notes/{V}.md", f"# Kiln {V}\n")
        for path, text in ((".gitignore", "__pycache__\n"),
                           ("agent/skills/kiln-modding/references/versions.md", f"**Current:** Kiln {V}, mod API 1.0.0, MDK packs {V}.\n| dev.2 | 1.0.0 |\n"),
                           ("agent/skills/kiln-modding/references/setup.md", f'full MDK pack version: `{V}` for this release\n<Project Sdk="Kiln.Sdk/{V}">\n(`1.0.0`)\n'),
                           ("agent/skills/kiln-modding/references/api-index/INDEX.md", "- This copy is the release form for mod API 1.0.0 (x)\n"),
                           ("managed/Kiln.Api/Mods.cs", 'const string ApiVersion = "1.0.0";\n'), ("managed/Kiln.Api/PublicAPI.Shipped.txt", 'const Kiln.Mods.ApiVersion = "1.0.0" -> string\n'),
                           ("managed/Kiln.Sdk/Sdk/Kiln.Version.props", "<KilnModApiVersion>1.0.0</KilnModApiVersion>\n"), ("crates/kiln-manage/src/profile.rs", 'KILN_API: &str = "1.0.0";\n'),
                           ("tools/release/roadmap/roadmap.json", '{"upcoming": [{"version": "1.0.0-dev.2"}], "released": []}\n')):
            self.write(path, text)
        self.write("../signer.py", signs.SIGNER)
        self.steps(STEPS)
        self.commit()

    def place(self, name):
        """A machine of its own: store, runs, signed files, and where the release is delivered."""
        at = f"{self.home}/{name}"
        os.makedirs(f"{at}/signer")
        with open(f"{at}/private.toml", "w", encoding="utf-8") as f:
            f.write(f'schema = 1\nstate = "{at}/state"\n[build]\nto = "{at}/built"\n[sign]\ncommand = ["{sys.executable}", "{self.home}/signer.py", "sign"]\n'
                    f'check = ["{sys.executable}", "{self.home}/signer.py", "verify"]\n')
        os.chmod(f"{at}/private.toml", 0o600)
        return at

    def begin(self, at):
        env = self.env(PIPE_STORE=f"{at}/store", PIPE_RUNS=f"{at}/runs", KILN_RELEASE_PRIVATE=f"{at}/private.toml", SIGNER=f"{at}/signer")
        with open(f"{at}/said", "a", encoding="utf-8") as log:
            return subprocess.Popen([sys.executable, f"{PIPE}/pipe", "run", "release", "--has", "pc", "--cores", "3"], cwd=self.repo, env=env, stdout=log, stderr=log)

    def ends(self, at, p):
        code = p.wait(timeout=180)
        with open(f"{at}/said", encoding="utf-8") as f:
            said = f.read()
        return "" if code == 0 else f"it ended {code}:\n{said[-3000:]}"

    def folder(self, at):
        """{path: its bytes, without what differs between two signatures of the same file}"""
        out, top = {}, f"{at}/built/{V}"
        for d, _, names in os.walk(top):
            for n in names:
                with open(f"{d}/{n}", "rb") as f:
                    data = f.read()
                path = os.path.relpath(f"{d}/{n}", top)
                if path == "release/SHA256SUMS":
                    data = b"\n".join(sorted(x[66:] for x in data.splitlines()))
                elif path == "relay/signed.jsonl":
                    data = re.sub(rb'"(t|out)": "[^"]*"', b"", data)
                out[path] = os.stat(f"{d}/{n}").st_mode & 0o777, re.sub(rb"made-up signature [0-9a-f]{16}", b"", data)
        return out

    def whole(self, at):
        """Whether what lies there now, if anything does, is a whole release."""
        top = f"{at}/built/{V}"
        if not os.path.isdir(top):
            return ""
        r = subprocess.run([sys.executable, "-I", f"{KILN}/tools/release/lib/release.py", "sums", "--check", f"{top}/release"], capture_output=True, text=True)
        return r.stdout + r.stderr if r.returncode else ""

    def test_the_engine_killed_at_20_random_moments(self):
        at = self.place("untouched")
        start = time.monotonic()
        self.assertEqual("", self.ends(at, self.begin(at)))
        wall, want = time.monotonic() - start, self.folder(at)
        self.assertEqual(150 + 8, len(want), sorted(want)[:12])
        dice = random.Random(os.environ.get("KILL_SEED") or None)
        seen = []

        def one(i):
            moment = wall * (i + dice.random()) / KILLS
            for again in range(8):   # a run that was over before its moment came was not killed: a new one, and earlier
                here = self.place(f"kill{i}-{again}")
                p = self.begin(here)
                try:
                    p.wait(timeout=moment)
                except subprocess.TimeoutExpired:
                    p.send_signal(signal.SIGKILL)
                if p.wait() == -signal.SIGKILL:
                    break
                shutil.rmtree(here, ignore_errors=True)
                moment *= 0.93
            else:
                return f"it always ended before it was killed, at {moment:.2f} s too"
            half = self.whole(here)
            problem = half and f"half a release lay there after the kill: {half}"
            problem = problem or self.ends(here, self.begin(here))
            if not problem and self.folder(here) != want:
                got = self.folder(here)
                problem = f"another folder: {sorted(x for x in {*got, *want} if got.get(x) != want.get(x))[:5]}"
            if not problem and os.listdir(f"{here}/built") != [V]:
                problem = f"it left {os.listdir(f'{here}/built')}"
            if not problem and len(kept := os.listdir(f"{here}/state/signed-files/signed/account")) != 2:
                problem = f"the signer keeps {len(kept)} files of 2"
            seen.append(moment)
            shutil.rmtree(here, ignore_errors=True)
            return problem and f"killed after {moment:.2f} s of {wall:.2f}: {problem}"

        with concurrent.futures.ThreadPoolExecutor(WORKERS) as pool:
            bad = [x for x in pool.map(one, range(KILLS)) if x]
        self.assertEqual([], bad, "\n".join(bad))
        print(f"{KILLS} runs killed between {min(seen):.2f} and {max(seen):.2f} s of {wall:.2f}, each ended in the same folder")

    def test_prove_sees_one_stored_byte_and_one_source_line(self):
        at = self.place("one")
        self.assertEqual("", self.ends(at, self.begin(at)))
        kept, (run,) = store.Store(f"{at}/store"), runs.Runs(f"{at}/runs").all()
        with tempfile.TemporaryDirectory() as tmp:
            rows = known.rows_of(run, kept, graph.load(keys.Tree.at(self.repo, "HEAD", tmp), {k: keys.Folder(k, f"{at}/built/{V}/{k}") for k in ("release", "symbols")}).wanted("release"))
        self.assertEqual(([], 0), known.stored(kept, rows.values())[::2])
        folder = keys.Folder("release", f"{at}/built/{V}/release")
        folder.hash(sorted(folder.files))
        symbols = keys.Folder("symbols", f"{at}/built/{V}/symbols")

        def wrong(commit):
            with tempfile.TemporaryDirectory() as tmp:
                tree = keys.Tree.at(self.repo, commit, tmp)
                g = graph.load(tree, {"release": folder, "symbols": symbols})
                return known.again(g.wanted("release"), tree, {"release": folder, "symbols": symbols}, rows, "the receipt")[0]
        self.assertEqual([], wrong(self.git("rev-parse", "HEAD")))
        self.write("src/a.txt", "another line\n")
        self.commit()
        self.assertEqual(["release-stage"], [x.split(":")[0] for x in wrong(self.git("rev-parse", "HEAD"))])
        # one byte of what a step made, in the store
        page = next(o for o in run.result("docs-site")["outputs"] if o["path"].endswith("/77.html"))
        blob = f"{at}/store/blob/{page['sha256'][:2]}/{page['sha256']}"
        os.chmod(blob, 0o644)
        with open(blob, "r+b") as f:
            f.write(b"P")
        bad, _, _ = known.stored(store.Store(f"{at}/store"), rows.values())
        self.assertEqual(["docs-site: release/sdk/api/77.html is damaged in the store, or gone"], bad)


if __name__ == "__main__":
    unittest.main()
