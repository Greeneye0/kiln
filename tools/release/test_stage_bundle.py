#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The stage/bundle ownership gate: tools/package/stage.sh's sigdb + regmap step, run for real on a minimal stage,
then the bundle rule kilnctl bundle create applies (crates/kiln-manage/src/bundle.rs manifest_for_stage).

  python3 -I tools/release/test_stage_bundle.py         (tools/check.sh runs it as its "bundle" stage)

Offline and without any native or managed build (well under a second). What it runs of stage.sh: the "# sigdb per
side" block through the regmap install, and the "# kiln-runtime.json without files[]" heredoc, both cut from the
script as it is, over the repo's real sigdb/ and regmap/ folders; core is a two-file fixture (dinput8.dll, kiln.json).
It asserts
  (a) every bundle path is owned by exactly one component (kilnctl bundle create refuses "<path> is in two components");
  (b) regmap/common/*.json lands in core only, and each side's regmap/<side>/*.json sits beside its sigdb, in
      sigdb-<side>, next to kiln/sigdb/<side>.json;
  (c) a per-side install is complete: the components whose kiln-runtime.json "sides" name the side hold, together,
      kiln/regmap/common/*.json, kiln/regmap/<side>/*.json and kiln/sigdb/<side>.json.
EveryComponent adds a marker file for each other component stage.sh knows (admin, emf, samples, eml, shroudforge,
enshwick, greeneye, sfi) and judges their manifest entries the same way; their real files need the builds, so their paths are
judged by the real kilnctl bundle create release.sh runs on the full stage.
KILNCTL=<path to a built kilnctl>: also runs the real kilnctl bundle create on both stages (skipped otherwise; the
same rule runs in Python either way). tools/check.sh sets it when it finds a built kilnctl; release.sh always does. KILN_STAGE_SH=<file>: gate another stage.sh (for example the one before
d76a2aba, to see the gate fail). If a regmap line of stage.sh moves out of the cut blocks, the gate fails and says so.
"""
import ast
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
STAGE_SH = Path(os.environ.get("KILN_STAGE_SH") or REPO / "tools" / "package" / "stage.sh")
KILNCTL = os.environ.get("KILNCTL")
MANIFEST = "kiln-runtime.json"
SIDES = ("server", "client")

# the cut: [start marker, end marker) of the sigdb + regmap step; the runtime-manifest heredoc up to its PY line
SIGDB_START = "# sigdb per side"
SIGDB_END = "# a mod folder the way deploy-server.sh"
RUNTIME_START = "# kiln-runtime.json without files[]"


def cut(text):
    """The two blocks of stage.sh the gate runs, and the line ranges they cover (1-based, inclusive)."""
    lines = text.split("\n")

    def index(pred, start=0, what=""):
        for i in range(start, len(lines)):
            if pred(lines[i]):
                return i
        raise AssertionError(f"stage.sh: no {what} line (the gate cuts stage.sh at it; update test_stage_bundle.py)")

    a = index(lambda l: l.strip() == SIGDB_START, what=repr(SIGDB_START))
    b = index(lambda l: l.startswith(SIGDB_END), a, repr(SIGDB_END))
    c = index(lambda l: l.strip() == RUNTIME_START, b, repr(RUNTIME_START))
    d = index(lambda l: l == "PY", c, "PY (end of the kiln-runtime.json heredoc)")
    return "\n".join(lines[a:b]), "\n".join(lines[c:d + 1]), [(a + 1, b), (c + 1, d + 1)]


def known_components(stage_sh):
    """The component names stage.sh's kiln-runtime.json writer knows (its `known` table)."""
    _, runtime, _ = cut(Path(stage_sh).read_text(encoding="utf-8"))
    writer = runtime.split("<<'PY'\n", 1)[1].rsplit("\nPY", 1)[0]
    for stmt in ast.parse(writer).body:
        if isinstance(stmt, ast.Assign) and any(isinstance(t, ast.Name) and t.id == "known" for t in stmt.targets):
            return [ast.literal_eval(key) for key in stmt.value.keys]
    raise AssertionError("stage.sh's runtime writer has no known components table")


def run_bash(script, *args):
    """Runs a script in bash with args as $1, $2, ...: on stdin, not through `bash -c`, because Windows' command-line
    quoting changes a script passed as an argument. The braces make bash read all of it before any of it runs, so no
    command in it can eat the rest. Paths go in with forward slashes and the script as bytes (text mode would write
    CR LF there). -> (exit code, stdout + stderr)."""
    p = subprocess.run([shutil.which("bash") or "bash", "-s", "--", *(Path(a).as_posix() for a in args)],
                       input=("{\n" + script + "\n}\n").encode("utf-8"), capture_output=True, timeout=120)
    return p.returncode, (p.stdout + p.stderr).decode("utf-8", "replace")


def run_stage(stage_sh, stage, scratch, extra=(), pre=()):
    """A minimal stage: core fixture + stage.sh's own sigdb/regmap step + its kiln-runtime.json writer. extra: component
    folders to add, each with one marker file of its own (their real files need the native, managed and Rust builds).
    pre: shell lines run just before the cut (e.g. a ShroudForge fork catalog the overlay lands on)."""
    sigdb, runtime, _ = cut(Path(stage_sh).read_text(encoding="utf-8"))
    dotnet = Path(scratch) / "dotnet"
    (dotnet / "shared" / "Microsoft.NETCore.App" / "10.0.0").mkdir(parents=True, exist_ok=True)
    markers = [f'mkdir -p "$stage/{c}/kiln/gate" && printf "{c}" >"$stage/{c}/kiln/gate/{c}.txt"' for c in extra]
    script = "\n".join([
        "set -euo pipefail",
        'repo=$1 stage=$2 dotnet_root=$3',
        'rm -rf "$stage" && mkdir -p "$stage/core/kiln"',
        "printf 'MZ proxy' >\"$stage/core/dinput8.dll\"",
        "printf '{\"policy\": \"verified-only\"}\\n' >\"$stage/core/kiln/kiln.json\"",
        *markers,
        *(['mkdir -p "$stage/shroudforge/kiln/plugins/shroudforge"'] if 'shroudforge' in extra else []),
        *pre,
        sigdb,
        runtime,
    ]) + "\n"
    code, output = run_bash(script, REPO, stage, dotnet)
    if code != 0:
        raise AssertionError(f"the cut of {stage_sh} failed (exit {code}):\n{output}")


def bundle_files(stage):
    """kilnctl bundle create's view of a stage (bundle.rs manifest_for_stage + validate), without hashing or zipping:
    {path: [components]}, the manifest, and the problems that make create refuse the stage."""
    stage = Path(stage)
    m = json.loads((stage / MANIFEST).read_text(encoding="utf-8"))
    comps = m.get("components", {})
    owners, problems = {}, []
    for e in sorted(stage.iterdir(), key=lambda p: p.name):
        if e.name == MANIFEST:
            continue
        if not e.is_dir() or e.is_symlink():
            problems.append(f"unexpected file {e.name} (components are folders)")
            continue
        if e.name not in comps:
            problems.append(f"folder {e.name} is not a component in {MANIFEST}")
            continue
        for f in sorted(e.rglob("*")):
            if f.is_symlink():
                problems.append(f"{f}: symlinks are not bundled")
            elif f.is_file():
                owners.setdefault(f.relative_to(e).as_posix(), []).append(e.name)
    for path, cs in sorted(owners.items()):
        if len(cs) > 1:
            problems.append(f"{path} is in two components ({', '.join(cs)})")
    for c in m.get("config", []):
        if c not in owners:
            problems.append(f"config file {c} is not in any component")
    for name, c in comps.items():
        for r in c.get("requires", []):
            if r not in comps:
                problems.append(f"component {name} requires unknown component {r}")
        if not c.get("sides"):
            problems.append(f"component {name} has no sides")
    return owners, m, problems


def repo_names(sub):
    return sorted(p.name for p in (REPO / "regmap" / sub).glob("*.json"))


class RuleSelfTest(unittest.TestCase):
    """The Python rule is not vacuous: a path in two components and a missing config file are refused."""

    def test_refuses_a_path_in_two_components(self):
        with tempfile.TemporaryDirectory(prefix="kiln-stage-gate-") as t:
            s = Path(t)
            for comp in ("core", "sigdb-server"):
                (s / comp / "kiln").mkdir(parents=True)
                (s / comp / "kiln" / "x.json").write_text("{}")
            (s / MANIFEST).write_text(json.dumps({"components": {
                "core": {"sides": ["server"]}, "sigdb-server": {"sides": ["server"], "requires": ["core"]}},
                "config": ["kiln/kiln.json"]}))
            _, _, problems = bundle_files(s)
            self.assertIn("kiln/x.json is in two components (core, sigdb-server)", problems)
            self.assertIn("config file kiln/kiln.json is not in any component", problems)

    def test_regmap_lines_are_inside_the_cut(self):
        """Every stage.sh line that installs regmap/ rows is in the blocks the gate runs (else update the cut)."""
        text = STAGE_SH.read_text(encoding="utf-8")
        _, _, ranges = cut(text)
        outside = [f"{n}: {l.strip()}" for n, l in enumerate(text.split("\n"), 1)
                   if "regmap" in l and not l.lstrip().startswith("#") and not any(a <= n <= b for a, b in ranges)]
        self.assertEqual(outside, [], f"{STAGE_SH}: regmap lines outside the gate's cut")


class StageBundle(unittest.TestCase):
    """stage.sh's sigdb/regmap step, judged the way kilnctl bundle create judges a stage."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix="kiln-stage-gate-")
        cls.stage = Path(cls.tmp.name) / "stage"
        run_stage(STAGE_SH, cls.stage, cls.tmp.name)
        cls.owners, cls.manifest, cls.problems = bundle_files(cls.stage)
        cls.common = repo_names("common")
        cls.side = {s: repo_names(s) for s in SIDES}

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_fixture_inputs(self):
        self.assertTrue(self.common, "regmap/common holds no *.json: the gate would prove nothing")
        for s in SIDES:
            self.assertIn(f"sigdb-{s}", self.manifest["components"])

    def test_a_every_path_has_one_component(self):
        self.assertEqual(self.problems, [], "kilnctl bundle create would refuse this stage")

    def test_foreign_scans_belong_to_core_on_both_sides(self):
        names = sorted(p.name for p in (REPO / "sigdb" / "foreign").glob("*.json"))
        self.assertTrue(names, "the foreign-scan registry must not be empty")
        got = {p: cs for p, cs in self.owners.items() if p.startswith("kiln/sigdb/foreign/")}
        self.assertEqual(got, {f"kiln/sigdb/foreign/{n}": ["core"] for n in names})
        for side in SIDES:
            self.assertIn(side, self.manifest["components"]["core"]["sides"])

    def test_parts_list_names_every_definition_file_per_side(self):
        # the core loads only the .d files <side>.parts.json lists: an older install's leftovers are ignored
        # (native/core/src/sigdb.cpp load_definitions); a file staged but not listed would be ignored too
        for side in SIDES:
            name = f"kiln/sigdb/{side}.parts.json"
            self.assertEqual(self.owners.get(name), [f"sigdb-{side}"], name)
            parts = json.loads((self.stage / f"sigdb-{side}" / name).read_text(encoding="utf-8"))
            staged = sorted(p.name for p in (self.stage / f"sigdb-{side}" / "kiln" / "sigdb" / f"{side}.d").glob("*.json"))
            self.assertTrue(staged, f"{side}.d is empty: the gate would prove nothing")
            self.assertEqual(parts, {"format": 1, "side": side, "files": staged}, name)

    def test_engine_profiles_are_shipped_verbatim_per_side(self):
        for side in SIDES:
            inputs = sorted((REPO / 'sigdb' / 'engine' / side).glob('*.json'))
            self.assertTrue(inputs)
            for source in inputs:
                name = f'kiln/sigdb/engine/{side}/{source.name}'
                self.assertEqual(self.owners.get(name), [f'sigdb-{side}'], name)
                staged = self.stage / f'sigdb-{side}' / name
                self.assertEqual(staged.read_bytes(), source.read_bytes(), name)

    def test_b_common_regmap_in_core_only(self):
        got = {p: cs for p, cs in self.owners.items() if p.startswith("kiln/regmap/common/")}
        self.assertEqual(sorted(got), [f"kiln/regmap/common/{n}" for n in self.common])
        wrong = {p: cs for p, cs in got.items() if cs != ["core"]}
        self.assertEqual(wrong, {}, "regmap/common belongs to core alone")

    def test_no_reader_evidence_in_core(self):
        name = "kiln/regmap/notread.json"
        self.assertEqual(self.owners.get(name), ["core"])
        self.assertEqual((self.stage / "core" / name).read_bytes(), (REPO / "regmap/notread.json").read_bytes())

    def test_direct_server_regmap_matches_core_evidence(self):
        # Exercise just the regmap install, like the stage cut above. No build, server or runtime required.
        script = (REPO / "tools/deploy-server.sh").read_text(encoding="utf-8")
        start = script.index('rm -rf "$k/regmap"')
        block = script[start:script.index("rsync ", start)]
        with tempfile.TemporaryDirectory() as target:
            code, output = run_bash("set -eu\nrepo=$1 k=$2\n" + block, REPO, target)
            self.assertEqual(code, 0, output)
            self.assertEqual((Path(target) / "regmap/notread.json").read_bytes(), (REPO / "regmap/notread.json").read_bytes())

    def test_b_side_regmap_beside_its_sigdb(self):
        for s in SIDES:
            with self.subTest(side=s):
                self.assertEqual(self.owners.get(f"kiln/sigdb/{s}.json"), [f"sigdb-{s}"])
                got = {p: cs for p, cs in self.owners.items() if p.startswith(f"kiln/regmap/{s}/")}
                self.assertEqual(sorted(got), [f"kiln/regmap/{s}/{n}" for n in self.side[s]])
                wrong = {p: cs for p, cs in got.items() if cs != [f"sigdb-{s}"]}
                self.assertEqual(wrong, {}, f"regmap/{s} belongs to sigdb-{s} alone")

    def test_mod_build_overrides_in_side_sigdb_only(self):
        for side in SIDES:
            root = REPO / "sigdb" / "mods" / side
            expected = {f"kiln/sigdb/mods/{side}/{p.name}": [f"sigdb-{side}"] for p in root.glob("*.json")}
            actual = {p: cs for p, cs in self.owners.items() if p.startswith(f"kiln/sigdb/mods/{side}/")}
            self.assertEqual(actual, expected)

    def test_c_each_side_install_is_complete(self):
        for s in SIDES:
            with self.subTest(side=s):
                comps = {n for n, c in self.manifest["components"].items() if s in c.get("sides", [])}
                have = {p for p, cs in self.owners.items() if set(cs) & comps}
                need = {f"kiln/regmap/common/{n}" for n in self.common} | \
                       {f"kiln/regmap/{s}/{n}" for n in self.side[s]} | {f"kiln/sigdb/{s}.json", "kiln/regmap/notread.json"}
                self.assertEqual(sorted(need - have), [], f"a {s} install ({', '.join(sorted(comps))}) lacks these")

    @unittest.skipUnless(KILNCTL, "KILNCTL is not set (the same rule ran in Python above)")
    def test_kilnctl_bundle_create(self):
        with tempfile.TemporaryDirectory(prefix="kiln-stage-gate-dist-") as out:
            p = subprocess.run([KILNCTL, "bundle", "create", str(self.stage), "--out", out,
                                "--git", "0123abc", "--epoch", "1794072134"],
                               capture_output=True, encoding="utf-8", errors="replace", timeout=120)
            self.assertEqual(p.returncode, 0, f"kilnctl bundle create refused the stage:\n{p.stdout}{p.stderr}")


class EveryComponent(unittest.TestCase):
    """The other components (admin, emf, samples, eml, shroudforge, enshwick, greeneye, sfi): their manifest entries, judged on a
    stage that has every one of them. Their real files come from the native, managed, Rust and GPL builds, so which paths
    they hold is not judged here: release.sh runs the real kilnctl bundle create on the full stage before the runtime
    zip, and lib/plugins.py check then requires every compatibility plugin in a default component for both sides."""

    @classmethod
    def setUpClass(cls):
        cls.tmp = tempfile.TemporaryDirectory(prefix="kiln-stage-gate-all-")
        cls.stage = Path(cls.tmp.name) / "stage"
        cls.known = known_components(STAGE_SH)
        cls.extra = [c for c in cls.known if c != "core" and not c.startswith("sigdb-")]
        run_stage(STAGE_SH, cls.stage, cls.tmp.name, cls.extra)
        cls.owners, cls.manifest, cls.problems = bundle_files(cls.stage)

    @classmethod
    def tearDownClass(cls):
        cls.tmp.cleanup()

    def test_sf_catalog_gets_the_same_engine_profiles_without_fork_edits(self):
        for side in SIDES:
            for source in sorted((REPO / 'sigdb' / 'engine' / side).glob('*.json')):
                name = f'kiln/plugins/shroudforge/profiles/enshrouded/{side}/{source.name}'
                self.assertEqual(self.owners.get(name), ['shroudforge'])
                self.assertEqual((self.stage / 'shroudforge' / name).read_bytes(), source.read_bytes())

    def test_sf_fork_catalog_takes_the_overlay(self):
        """The fork's own catalog (third_party/shroudforge) under the overlay: one file per exe, canonical bytes."""
        fork = REPO / "third_party" / "shroudforge" / "modules" / "game-runtime" / "profiles"
        if not fork.is_dir():
            self.skipTest("no third_party/shroudforge checkout")
        with tempfile.TemporaryDirectory(prefix="kiln-stage-gate-sf-") as t:
            stage = Path(t) / "stage"
            run_stage(STAGE_SH, stage, t, ["shroudforge"],
                      pre=[f'cp -r "{fork.as_posix()}" "$stage/shroudforge/kiln/plugins/shroudforge/profiles"',
                           'rm -f "$stage/shroudforge/kiln/plugins/shroudforge/profiles/README.md"'])
            for side in SIDES:
                for source in sorted((REPO / 'sigdb' / 'engine' / side).glob('*.json')):
                    staged = stage / 'shroudforge/kiln/plugins/shroudforge/profiles/enshrouded' / side / source.name
                    self.assertEqual(staged.read_bytes(), source.read_bytes())

    def test_sf_catalog_with_two_files_for_one_exe_is_refused(self):
        source = sorted((REPO / 'sigdb' / 'engine' / 'client').glob('*.json'))[0]
        with tempfile.TemporaryDirectory(prefix="kiln-stage-gate-sf-") as t:
            d = '"$stage/shroudforge/kiln/plugins/shroudforge/profiles/enshrouded/client"'
            with self.assertRaisesRegex(AssertionError, "two profiles for one exe"):
                run_stage(STAGE_SH, Path(t) / "stage", t, ["shroudforge"],
                          pre=[f'mkdir -p {d}', f'cp "{source.as_posix()}" {d}/fork-{source.name}'])

    def test_the_cut_knows_the_components(self):
        for c in ("admin", "emf", "samples", "eml", "shroudforge", "enshwick", "greeneye", "sfi"):
            self.assertIn(c, self.extra, f"stage.sh's kiln-runtime.json writer no longer knows {c}: update this gate")

    def test_admin_matches_the_pack_checker(self):
        """Stage the manifest from a minimal build and compare both inputs the checker embeds."""
        component = json.loads((REPO / "tools/package/admin.json").read_text(encoding="utf-8"))
        self.assertEqual(self.manifest["components"]["admin"], component)
        if os.name == "nt" and not shutil.which("rsync"):  # packages are staged on Linux; there a missing rsync is an error
            self.skipTest("rsync is not installed (Git for Windows has none): stage.sh copies a mod's folder with it")
        source = (REPO / "mods/Kiln.Admin/kiln.mod.json").read_bytes()
        mod_id = json.loads(source)["id"]
        script = STAGE_SH.read_text(encoding="utf-8")
        block = script[script.index(SIGDB_END):script.index("# samples\n")]
        with tempfile.TemporaryDirectory(prefix="kiln-stage-admin-") as t:
            out, stage = Path(t) / "out", Path(t) / "stage"
            built = out / "mods" / mod_id
            built.mkdir(parents=True)
            (built / "kiln.mod.json").write_bytes(source)
            code, output = run_bash("set -eu\nout=$1 stage=$2\n" + block, out, stage)
            self.assertEqual(code, 0, output)
            target = stage / "admin/kiln/mods" / mod_id / "kiln.mod.json"
            self.assertEqual(list(stage.rglob("kiln.mod.json")), [target])
            self.assertEqual(target.read_bytes(), source)

    def test_every_component_is_declared_and_well_formed(self):
        self.assertEqual(sorted(self.manifest["components"]), sorted(self.known))
        self.assertEqual(self.problems, [], "kilnctl bundle create would refuse a stage with every component")
        for name, c in self.manifest["components"].items():
            with self.subTest(component=name):
                self.assertTrue(set(c["sides"]) <= set(SIDES), c["sides"])
                if name != "core":
                    self.assertIn("core", c.get("requires", []), f"{name} needs core")
                self.assertIsInstance(c.get("default"), bool)

    def test_requires_are_on_the_same_sides(self):
        comps = self.manifest["components"]
        for name, c in comps.items():
            for r in c.get("requires", []):
                with self.subTest(component=name, requires=r):
                    self.assertTrue(set(c["sides"]) <= set(comps[r]["sides"]), f"{name} runs on a side {r} does not")

    @unittest.skipUnless(KILNCTL, "KILNCTL is not set (the same rule ran in Python above)")
    def test_kilnctl_bundle_create(self):
        with tempfile.TemporaryDirectory(prefix="kiln-stage-gate-dist-") as out:
            p = subprocess.run([KILNCTL, "bundle", "create", str(self.stage), "--out", out,
                                "--git", "0123abc", "--epoch", "1794072134"],
                               capture_output=True, encoding="utf-8", errors="replace", timeout=120)
            self.assertEqual(p.returncode, 0, f"kilnctl bundle create refused a stage with every component:\n{p.stdout}{p.stderr}")


if __name__ == "__main__":
    unittest.main(verbosity=2)
