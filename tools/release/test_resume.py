#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""release.sh --resume and --preflight-only (tools/release/lib/resume.py; docs/kiln/launcher/releasing.md, "Resuming a
build"): the stage stamps, the plan (which stages are reused, which are built again and why, the changed paths of a
new commit mapped to the stages), half-written or damaged outputs, the export brought from one commit to another, the
preflight's place before any compile, and release.sh's stage glue run on its own. Nothing is built: the release.sh runs
here stop at their argument and notes checks, and the git repositories are scratch ones.
    python3 -I tools/release/test_resume.py"""
import importlib.util
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile
import time
import tomllib
import unittest

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
spec = importlib.util.spec_from_file_location("kiln_resume", HERE / "lib" / "resume.py")
resume = importlib.util.module_from_spec(spec)
spec.loader.exec_module(resume)

KEY = {"version": "9.9.9", "rust": "rustc 1.0.0"}
OLD = 1_000_000_000  # 2001


def git(repo, *args):
    return subprocess.run(["git", "-C", str(repo), *args], check=True, capture_output=True, text=True).stdout.strip()


class Scratch(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="release-resume-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.work = self.root / "work"
        self.work.mkdir()

    def output(self, name, text="built\n"):
        p = self.root / "outputs" / name
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text)
        return p

    def stamp_all(self, commit, order=resume.NAMES, key=KEY):
        outs = {}
        for st in order:
            outs[st] = self.output(st + ".bin", st)
            resume.write_stamp(self.work, st, commit, key, [outs[st]])
        return outs

    def plan(self, commit, order=resume.NAMES, key=KEY, resume_=True, all_reason=None, changed_fn=None, repo=None):
        kw = {"changed_fn": changed_fn} if changed_fn else {}
        return resume.plan(self.work, repo or self.root, commit, list(order), {s: key for s in order}, resume_,
                           all_reason, **kw)


# ---------------------------------------------------------------- stamps and outputs


class Stamps(Scratch):
    def test_a_stamp_holds_the_commit_the_key_and_each_outputs_digest(self):
        f, d = self.output("a.bin"), self.root / "outputs" / "dir"
        (d / "sub").mkdir(parents=True)
        (d / "sub" / "x.txt").write_text("x")
        s = resume.write_stamp(self.work, "cli", "c1", KEY, [f, d], {"skipped": "A B"})
        self.assertEqual(resume.read_stamp(self.work, "cli"), s)
        self.assertEqual((s["commit"], s["key"], s["data"]), ("c1", KEY, {"skipped": "A B"}))
        self.assertEqual(s["outputs"][str(f)], resume.digest(f))
        self.assertTrue(s["outputs"][str(d)].startswith("dir:2:"))
        # written through a temporary name: nothing else is left in the stamps folder
        self.assertEqual(sorted(p.name for p in (self.work / "stamps").iterdir()), ["cli.json"])

    def test_finishing_ends_started_and_failed(self):
        resume.begin(self.work, "runtime")
        self.assertEqual(resume.interrupted(self.work), ["runtime"])
        resume.fail(self.work, "runtime")
        self.assertEqual(resume.interrupted(self.work), [])
        self.assertTrue((self.work / "stamps" / "runtime.failed").exists())
        resume.begin(self.work, "runtime")
        self.assertFalse((self.work / "stamps" / "runtime.failed").exists())
        resume.write_stamp(self.work, "runtime", "c1", KEY, [self.output("dist")])
        self.assertEqual(sorted(p.name for p in (self.work / "stamps").iterdir()), ["runtime.json"])

    def test_begin_removes_the_stamp_before_the_stage_writes_anything(self):
        resume.write_stamp(self.work, "cli", "c1", KEY, [self.output("a.bin")])
        resume.begin(self.work, "cli")
        self.assertIsNone(resume.read_stamp(self.work, "cli"))

    def test_a_stamp_for_a_missing_output_is_refused(self):
        with self.assertRaises(SystemExit):
            resume.write_stamp(self.work, "cli", "c1", KEY, [self.root / "nothing"])
        self.assertIsNone(resume.read_stamp(self.work, "cli"))

    def test_a_half_written_or_foreign_stamp_counts_as_none(self):
        d = self.work / "stamps"
        d.mkdir()
        resume.write_stamp(self.work, "cli", "c1", KEY, [self.output("a.bin")])
        text = (d / "cli.json").read_text()
        for bad in (text[: len(text) // 2], "", "[]", json.dumps({"stage": "runtime", "outputs": {}}),
                    json.dumps({"stage": "cli"})):
            with self.subTest(bad=bad[:30]):
                (d / "cli.json").write_text(bad)
                self.assertIsNone(resume.read_stamp(self.work, "cli"))
                self.assertEqual(resume.why_stale(self.work, self.root, "cli", "c1", KEY), "not built yet")

    def test_another_stamp_format_is_not_trusted(self):
        resume.write_stamp(self.work, "cli", "c1", KEY, [self.output("a.bin")])
        p = self.work / "stamps" / "cli.json"
        s = json.loads(p.read_text())
        s["format"] = resume.FORMAT + 1
        p.write_text(json.dumps(s))
        self.assertEqual(resume.why_stale(self.work, self.root, "cli", "c1", KEY), "stamped by another version of release.sh")


class Outputs(Scratch):
    def test_a_missing_truncated_or_changed_output_builds_the_stage_again(self):
        for damage, want in (("remove", "output missing: "), ("truncate", "output changed since it was stamped: "),
                             ("same-size", "output changed since it was stamped: ")):
            with self.subTest(damage=damage):
                outs = self.stamp_all("c1")
                f = outs["runtime"]
                if damage == "remove":
                    f.unlink()
                elif damage == "truncate":  # a copy cut off half way
                    f.write_bytes(f.read_bytes()[:3])
                else:
                    f.write_text("RUNTIME"[: len(f.read_text())])
                rows = self.plan("c1")
                action = {st: a for a, st, _, _ in rows}
                self.assertEqual([action[s] for s in resume.NAMES[:3]], ["reuse"] * 3)
                self.assertTrue(all(action[s] == "run" for s in resume.NAMES[3:]))
                self.assertEqual(rows[3][3], want + str(f))

    def test_a_folder_output_notices_an_added_removed_or_changed_file_and_its_mode(self):
        d = self.root / "outputs" / "dist"
        (d / "a").mkdir(parents=True)
        (d / "a" / "x").write_text("x")
        base = resume.digest(d)
        for change in ("add", "remove", "edit", "chmod", "link"):
            with self.subTest(change=change):
                if change == "add":
                    (d / "a" / "y").write_text("y")
                elif change == "remove":
                    (d / "a" / "x").unlink()
                elif change == "edit":
                    (d / "a" / "x").write_text("z")
                elif change == "chmod":
                    (d / "a" / "x").chmod(0o755)
                else:
                    (d / "a" / "x").unlink()
                    (d / "a" / "x").symlink_to(self.root / "elsewhere")
                self.assertNotEqual(resume.digest(d), base)
                for p in sorted(d.rglob("*"), reverse=True):
                    p.unlink() if p.is_file() or p.is_symlink() else p.rmdir()
                (d / "a").mkdir(parents=True, exist_ok=True)
                (d / "a" / "x").write_text("x")
                self.assertEqual(resume.digest(d), base)

    def test_a_symlink_is_its_target_never_followed(self):
        target = self.output("t.txt", "one")
        link = self.root / "outputs" / "link"
        link.symlink_to(target)
        before = resume.digest(link)
        target.write_text("two")
        self.assertEqual(resume.digest(link), before)
        self.assertEqual(before, "link:" + str(target))


# ---------------------------------------------------------------- the plan


class Plan(Scratch):
    def actions(self, rows):
        return [a for a, *_ in rows]

    def test_without_resume_every_stage_runs(self):
        self.stamp_all("c1")
        rows = self.plan("c1", resume_=False)
        self.assertEqual(self.actions(rows), ["run"] * len(resume.NAMES))
        self.assertEqual(rows[0][3], "a run without --resume builds everything")

    def test_a_new_work_folder_builds_everything(self):
        rows = self.plan("c1")
        self.assertEqual(self.actions(rows), ["run"] * len(resume.NAMES))
        self.assertEqual(rows[0][3], "not built yet")
        self.assertEqual(rows[1][3], "after " + resume.NAMES[0])

    def test_every_stage_stamped_for_this_commit_and_key_is_reused(self):
        self.stamp_all("c1")
        rows = self.plan("c1", changed_fn=lambda *a: self.fail("same commit: git is not asked"))
        self.assertEqual(rows, [("reuse", s, "c1", "unchanged") for s in resume.NAMES])

    def test_the_first_stage_without_a_stamp_and_every_one_after_it_run(self):
        self.stamp_all("c1")
        (self.work / "stamps" / "launcher-linux.json").unlink()
        rows = self.plan("c1")
        i = resume.NAMES.index("launcher-linux")
        self.assertEqual(self.actions(rows), ["reuse"] * i + ["run"] * (len(resume.NAMES) - i))
        self.assertEqual(rows[i][3], "not built yet")
        # stamps after the first stale stage do not count: they were built on what is built again now
        self.assertEqual(rows[-1][3], "after launcher-linux")

    def test_an_interrupted_or_failed_stage_says_so(self):
        self.stamp_all("c1")
        resume.begin(self.work, "sdk")
        self.assertEqual(self.plan("c1")[resume.NAMES.index("sdk")][3], "interrupted (it started and never finished)")
        resume.fail(self.work, "sdk")
        self.assertEqual(self.plan("c1")[resume.NAMES.index("sdk")][3], "failed in the run before")

    def test_other_options_or_environment_build_everything_from_the_first_stage(self):
        self.stamp_all("c1")
        rows = self.plan("c1", key=dict(KEY, rust="rustc 2.0.0", signing="1"))
        self.assertEqual(self.actions(rows), ["run"] * len(resume.NAMES))
        self.assertEqual(rows[0][3], "other options or environment: rust, signing")

    def test_a_stage_key_reaches_only_its_stage(self):
        key = self.root / "key"
        key.write_text("version=9.9.9\nrust=rustc 1.0.0\n")
        self.assertEqual(resume.read_key(key, ["folder:notes=abc"], "folder"), dict(KEY, notes="abc"))
        self.assertEqual(resume.read_key(key, ["folder:notes=abc"], "runtime"), KEY)

    def test_all_runs_everything_for_the_reason_given(self):
        self.stamp_all("c1")
        rows = self.plan("c1", all_reason="the export was made anew")
        self.assertEqual(self.actions(rows), ["run"] * len(resume.NAMES))
        self.assertEqual(rows[0][3], "the export was made anew")

    def test_a_shorter_order_skips_absent_stages(self):
        order = [s for s in resume.NAMES if s not in ("eml-inspect", "launcher-windows", "checks")]
        self.stamp_all("c1", order)
        self.assertEqual(self.actions(self.plan("c1", order)), ["reuse"] * len(order))

    def test_unknown_or_misordered_stages_are_refused(self):
        for order in (["cli", "nope"], ["runtime", "cli"]):
            with self.subTest(order=order), self.assertRaises(SystemExit):
                self.plan("c1", order)

    def test_the_command_removes_the_stamps_of_the_stages_it_runs(self):
        self.stamp_all("c1")
        (self.work / "stamps" / "sdk.json").unlink()
        key = self.root / "key"
        key.write_text("".join(f"{k}={v}\n" for k, v in KEY.items()))
        r = subprocess.run(["python3", "-I", str(HERE / "lib" / "resume.py"), "plan", "--work", str(self.work), "--repo",
                            str(self.root), "--commit", "c1", "--key", str(key), "--order", ",".join(resume.NAMES),
                            "--resume"], capture_output=True, text=True)
        self.assertEqual(r.returncode, 0, r.stderr)
        rows = [line.split("\t") for line in r.stdout.splitlines()]
        self.assertEqual([row[1] for row in rows], list(resume.NAMES))
        i = resume.NAMES.index("sdk")
        self.assertEqual([row[0] for row in rows], ["reuse"] * i + ["run"] * (len(resume.NAMES) - i))
        left = sorted(p.stem for p in (self.work / "stamps").glob("*.json"))
        self.assertEqual(left, sorted(resume.NAMES[:i]))


class NewCommit(Scratch):
    """--resume with another --commit: the changed paths, mapped to the stages (a scratch git repository)."""
    FILES = ["Cargo.toml", "crates/kiln-cli/src/main.rs", "launcher/src/App.tsx", "launcher/src/i18n/en.json",
             "managed/Kiln.Api/Mods.cs", "tools/vscode/package.json", "docs/kiln/guide.md", "tools/release/checks.sh",
             "tools/soundcook/soundcook.py", "gpl/kiln-eml/Cargo.toml", "tools/release/lib/sample-outdirs.proj",
             "tools/ui-preview/index.html", "VERSION"]

    def setUp(self):
        super().setUp()
        self.repo = self.root / "repo"
        self.repo.mkdir()
        git(self.repo, "init", "-q", "-b", "main")
        git(self.repo, "config", "user.email", "t@example.invalid")
        git(self.repo, "config", "user.name", "t")
        for f in self.FILES:
            p = self.repo / f
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(f + "\n")
        git(self.repo, "add", "-A")
        git(self.repo, "commit", "-q", "-m", "one")
        self.c1 = git(self.repo, "rev-parse", "HEAD")
        self.stamp_all(self.c1)

    def commit(self, *paths, delete=()):
        for f in paths:
            p = self.repo / f
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(f + " changed\n")
        for f in delete:
            (self.repo / f).unlink()
        git(self.repo, "add", "-A")
        git(self.repo, "commit", "-q", "-m", "fix")
        return git(self.repo, "rev-parse", "HEAD")

    def first_run(self, rows):
        return next(st for a, st, *_ in rows if a == "run")

    def test_each_path_rebuilds_from_its_earliest_stage(self):
        for path, first in (("docs/kiln/guide.md", "folder"), ("tools/release/checks.sh", "folder"),
                            ("pipeline/run/check-scan.sh", "folder"), ("tools/pipe/report.py", "folder"),
                            ("labs/gate-start/scenario.toml", "folder"), ("pipeline/run/gate-lab.sh", "folder"),
                            ("tools/release/lib/pipe_checks.py", "folder"), ("tools/release/linux-build/start-test.sh", "folder"),
                            ("tools/vscode/package.json", "sdk"), ("launcher/src/App.tsx", "launcher-linux"),
                            ("launcher/src/i18n/en.json", "cli"), ("managed/Kiln.Api/Mods.cs", "runtime"),
                            ("crates/kiln-cli/src/main.rs", "cli"), ("tools/soundcook/soundcook.py", "cook-tools"),
                            ("gpl/kiln-eml/Cargo.toml", "eml-inspect"),
                            ("tools/release/lib/sample-outdirs.proj", "samples"), ("VERSION", "cli"),
                            ("tools/release/lib/signed-once.sh", "launcher-windows")):
            with self.subTest(path=path):
                c = self.commit(path)
                rows = self.plan(c, repo=self.repo)
                i = resume.NAMES.index(first)
                self.assertEqual([a for a, *_ in rows], ["reuse"] * i + ["run"] * (len(resume.NAMES) - i))
                self.assertTrue(all(built == self.c1 for a, _, built, _ in rows if a == "reuse"))
                why = rows[i][3]
                if first == "folder":
                    self.assertEqual(why, "built from %s; it names the commit" % self.c1[:7])
                else:
                    self.assertEqual(why, "inputs changed since %s: %s" % (self.c1[:7], path))
                git(self.repo, "reset", "-q", "--hard", self.c1)

    def test_a_commit_that_changes_nothing_a_stage_reads_still_rebuilds_the_folder_and_its_checks(self):
        c = self.commit("README.md")
        rows = self.plan(c, repo=self.repo)
        self.assertEqual(self.first_run(rows), "folder")
        self.assertEqual(rows[-1], ("run", "checks", "-", "after folder"))

    def test_a_path_no_stage_lists_rebuilds_everything(self):
        for path in ("tools/ui-preview/index.html", "a-new-top-level-file", "tools/release/release.sh", "tools/release/lib/resume.py",
                     "pipeline/run/build-something.sh", "pipeline/image/Dockerfile", "tools/release/linux-build/Dockerfile"):
            with self.subTest(path=path):
                c = self.commit(path)
                rows = self.plan(c, repo=self.repo)
                self.assertEqual([a for a, *_ in rows], ["run"] * len(resume.NAMES))
                self.assertIn("in no stage's input list: everything is rebuilt", rows[0][3])
                git(self.repo, "reset", "-q", "--hard", self.c1)

    def test_every_script_of_the_checks_side_by_side_is_the_folders(self):
        """A script that pipeline/checks/release.toml or the target's steps read and that no stage lists would rebuild the whole release."""
        names = set()
        for f in ("pipeline/steps.toml", "pipeline/checks/release.toml"):
            d = tomllib.loads((REPO / f).read_text())
            for e in (*d.get("step", {}).values(), *d.get("check", {}).values()):
                if e.get("tier") == "release":
                    names |= {x for x in (e["run"].split()[0], *e["src"]) if x.startswith("pipeline/")}
        names.discard("pipeline/image/lock.toml")  # the build image's own: a change there is another compiler
        self.assertLess(20, len(names))
        self.assertEqual([], [n for n in sorted(names) if resume.first_stage(n) != resume.NAMES.index("folder")])

    def test_soundcook_vendored_sources_and_toolchain_rebuild_the_helper_first(self):
        for path in ("native/third_party/dr_libs/dr_flac.h", "native/third_party/stb_vorbis/stb_vorbis.c",
                     "native/third_party/speexdsp/resample.c", "native/cmake/clang-cl-xwin.cmake"):
            with self.subTest(path=path):
                c = self.commit(path)
                self.assertEqual(self.first_run(self.plan(c, repo=self.repo)), "cook-tools")
                git(self.repo, "reset", "-q", "--hard", self.c1)

    def test_a_submodule_pin_change_rebuilds_the_runtime(self):
        path = "third_party/shroudforge"
        git(self.repo, "update-index", "--add", "--cacheinfo", f"160000,{self.c1},{path}")
        git(self.repo, "commit", "-q", "-m", "initial pin")
        pinned = git(self.repo, "rev-parse", "HEAD")
        self.stamp_all(pinned)
        git(self.repo, "update-index", "--cacheinfo", f"160000,{pinned},{path}")
        git(self.repo, "commit", "-q", "-m", "new pin")
        c = git(self.repo, "rev-parse", "HEAD")
        self.assertEqual(resume.changed(self.repo, pinned, c), [path])
        self.assertEqual(self.first_run(self.plan(c, repo=self.repo)), "runtime")

    def test_a_deleted_or_renamed_path_counts_on_both_sides(self):
        c = self.commit("launcher/src/Main.tsx", delete=["tools/ui-preview/index.html"])
        self.assertEqual(self.first_run(self.plan(c, repo=self.repo)), "cook-tools")
        git(self.repo, "reset", "-q", "--hard", self.c1)
        git(self.repo, "mv", "launcher/src/App.tsx", "docs/App.tsx")
        git(self.repo, "commit", "-q", "-m", "move")
        c = git(self.repo, "rev-parse", "HEAD")
        self.assertEqual(self.first_run(self.plan(c, repo=self.repo)), "launcher-linux")

    def test_a_commit_git_cannot_compare_rebuilds_everything(self):
        rows = self.plan("f" * 40, repo=self.repo)
        self.assertEqual([a for a, *_ in rows], ["run"] * len(resume.NAMES))
        self.assertIn("which cannot be compared with", rows[0][3])

    def test_changed_lists_both_sides_of_a_rename(self):
        git(self.repo, "mv", "docs/kiln/guide.md", "managed/guide.md")
        git(self.repo, "commit", "-q", "-m", "move")
        self.assertEqual(resume.changed(self.repo, self.c1, "HEAD"), ["docs/kiln/guide.md", "managed/guide.md"])
        self.assertIsNone(resume.changed(self.repo, self.c1, "0" * 40))


class InputMap(unittest.TestCase):
    def test_globs(self):
        self.assertTrue(resume.matches("crates/a/b.rs", "crates/**"))
        self.assertFalse(resume.matches("crates-old/a.rs", "crates/**"))
        self.assertTrue(resume.matches("tools/release/test_x.py", "tools/release/test_*.py"))
        self.assertFalse(resume.matches("LICENSES/x", "LICENSE"))
        self.assertEqual(resume.first_stage("LICENSE"), resume.NAMES.index("runtime"))
        self.assertEqual(resume.first_stage("launcher/src/data/x.json"), resume.NAMES.index("cli"))
        self.assertEqual(resume.first_stage("docs/x.md"), resume.NAMES.index("folder"))
        self.assertEqual(resume.first_stage("nowhere/x"), resume.UNKNOWN)

    def test_every_stage_has_a_place_and_the_folder_stages_name_the_commit(self):
        self.assertEqual(len(set(resume.NAMES)), len(resume.NAMES))
        self.assertEqual(resume.NAMES[-2:], ("folder", "checks"))
        self.assertEqual(set(resume.COMMIT_STAGES), {"folder", "checks"})

    def test_every_file_a_rust_crate_embeds_is_an_input_of_its_stage_or_an_earlier_one(self):
        """include_str!/include_bytes! (and build.rs's cargo:rerun-if-changed) name repository files a crate's binary
        carries: such a file listed for a later stage (or none) would leave a reused kilnctl, kiln or launcher stale."""
        lit = re.compile(r'include_(?:str|bytes)!\s*\(\s*(concat!\s*\(\s*env!\s*\(\s*"([A-Z_]+)"\s*\)\s*,\s*)?"([^"]+)"', re.S)
        rerun = re.compile(r'cargo:rerun-if-changed=([^"{}]+)"')
        # a test module inside a source file is in no program either. It ends at the first brace in column 0: a text in it that has one ends it too early, and what follows is looked at
        tests = re.compile(r'^#\[cfg\(test\)\]\n(?:#\[[^\n]*\]\n)*mod \w+ \{\n.*?^\}', re.S | re.M)
        checked, bad = 0, []
        for top in ("crates", "runner", "launcher/src-tauri", "gpl"):
            for f in sorted((REPO / top).rglob("*.rs")):
                if any(part in ("target", "node_modules") for part in f.parts):
                    continue
                rel_src = f.relative_to(REPO).as_posix()
                stage = resume.first_stage(rel_src)
                self.assertNotEqual(stage, resume.UNKNOWN, rel_src)
                manifest = next((p for p in f.parents if (p / "Cargo.toml").is_file()), REPO)
                # a crate's integration tests, benches and examples are never in its binary (cargo builds them on their own)
                if f.relative_to(manifest).parts[0] in ("tests", "benches", "examples"):
                    continue
                text = tests.sub("", f.read_text(encoding="utf-8", errors="replace"))
                targets = []
                for m in lit.finditer(text):
                    if m.group(1) and m.group(2) != "CARGO_MANIFEST_DIR":
                        continue  # OUT_DIR: generated by the build
                    base = manifest if m.group(1) else f.parent
                    targets.append(base / m.group(3).lstrip("/"))
                if f.name == "build.rs":
                    targets += [manifest / p for p in rerun.findall(text)]
                for t in targets:
                    rel = os.path.relpath(os.path.normpath(t), REPO)
                    if rel.startswith("..") or rel == "build.rs" or rel.endswith("/build.rs") or "/.git/" in "/" + rel:
                        continue
                    checked += 1
                    got = resume.first_stage(rel)
                    if got == resume.UNKNOWN or got > stage:
                        bad.append("%s embeds %s (%s), built in %s" % (
                            rel_src, rel, "no stage" if got == resume.UNKNOWN else resume.NAMES[got], resume.NAMES[stage]))
        self.assertGreater(checked, 50)
        self.assertEqual(bad, [])


# ---------------------------------------------------------------- the export


class Export(Scratch):
    def setUp(self):
        super().setUp()
        self.src, self.pristine = self.root / "src", self.root / "pristine"
        for d, files in ((self.src, {"a.txt": "a1", "keep.txt": "k", "gone.txt": "g", "d/x.txt": "x1"}),
                         (self.pristine, {"a.txt": "a2", "keep.txt": "k", "d/x.txt": "x1", "new/n.txt": "n"})):
            for name, text in files.items():
                p = d / name
                p.parent.mkdir(parents=True, exist_ok=True)
                p.write_text(text)
        (self.pristine / "third_party" / "sub").mkdir(parents=True)  # a submodule: an empty folder in git archive
        for p in self.src.rglob("*"):
            os.utime(p, (OLD, OLD))
        self.key = {"version": "9.9.9", "src": str(self.src), "overlay": ""}

    def changed(self, paths):
        return lambda repo, old, new: list(paths)

    def test_sync_copies_the_changed_paths_with_the_time_of_now_and_leaves_the_rest(self):
        resume.write_stamp(self.work, "export", "c1", self.key, [self.output("src-files")])
        before = time.time() - 1
        paths = resume.sync(self.work, self.root, self.src, self.pristine, "c1", "c2", self.key,
                            changed_fn=self.changed(["a.txt", "gone.txt", "new/n.txt", "third_party/sub"]))
        self.assertEqual(paths, ["a.txt", "gone.txt", "new/n.txt", "third_party/sub"])
        self.assertEqual((self.src / "a.txt").read_text(), "a2")
        self.assertGreater((self.src / "a.txt").stat().st_mtime, before)
        self.assertEqual((self.src / "new" / "n.txt").read_text(), "n")
        self.assertFalse((self.src / "gone.txt").exists())
        self.assertEqual(int((self.src / "keep.txt").stat().st_mtime), OLD)
        self.assertEqual(int((self.src / "d" / "x.txt").stat().st_mtime), OLD)
        self.assertFalse((self.src / "third_party" / "sub").exists())  # release.sh exports a submodule from its pin
        # until the export is stamped again: no stamp, and the sync's paths pending
        self.assertIsNone(resume.read_stamp(self.work, "export"))
        pending = json.loads((self.work / "stamps" / "export.pending").read_text())
        self.assertEqual((pending["base"], pending["commit"], pending["paths"]), ("c1", "c2", paths))

    def test_a_sync_cut_off_is_redone_with_its_paths_from_the_same_base(self):
        resume.sync(self.work, self.root, self.src, self.pristine, "c1", "c2", self.key, changed_fn=self.changed(["a.txt"]))
        self.assertEqual(resume.export_base(self.work, self.key), "c1")
        self.assertIsNone(resume.export_base(self.work, dict(self.key, version="9.9.10")))
        (self.src / "a.txt").write_text("half")
        paths = resume.sync(self.work, self.root, self.src, self.pristine, "c1", "c3", self.key,
                            changed_fn=self.changed(["new/n.txt"]))
        self.assertEqual(paths, ["a.txt", "new/n.txt"])
        self.assertEqual((self.src / "a.txt").read_text(), "a2")
        resume.write_stamp(self.work, "export", "c3", self.key, [self.output("src-files")])
        self.assertFalse((self.work / "stamps" / "export.pending").exists())
        self.assertEqual(resume.export_base(self.work, self.key), "c3")

    def test_an_export_is_reused_only_with_its_key_and_its_files_intact(self):
        self.assertIsNone(resume.export_base(self.work, self.key))
        tarball = self.output("kiln-src.tar.gz", "tar")
        resume.write_stamp(self.work, "export", "c1", self.key, [tarball])
        self.assertEqual(resume.export_base(self.work, self.key), "c1")
        self.assertIsNone(resume.export_base(self.work, dict(self.key, overlay="dir:1:abc")))
        tarball.write_text("ta")
        self.assertIsNone(resume.export_base(self.work, self.key))


# ---------------------------------------------------------------- release.sh


class ReleaseShText(unittest.TestCase):
    text = (HERE / "release.sh").read_text(encoding="utf-8")

    def at(self, needle):
        i = self.text.find(needle)
        self.assertGreaterEqual(i, 0, needle)
        return i

    def test_the_preflight_runs_before_the_export_and_any_compile(self):
        first_build = min(self.at(n) for n in (
            "quiet linux cargo build", 'quiet low "$src/tools/package/stage.sh" "$stage"', "linux tools/launcher/build-linux.sh",
            'quiet low "$src/managed/Kiln.Sdk/pack.sh"', 'export_tree "$src"',
            "# ---------------------------------------------------------------- 1. export"))
        for gate in ('"$here/roadmap.py" check', "the release notes --notes $notes are missing or empty", '"$lib/sf-source.sh" --check',
                     '"VERSION in the export is', '"$here/api-gate.sh" removed', '"$here/api-gate.sh" version-rule',
                     'api_index.py" --xml', 'docs-site/build.sh" "${site_args[@]}"', 'run_gates bg & gates_pid=$!', 'note "preflight: passed'):
            with self.subTest(gate=gate):
                self.assertLess(self.at(gate), first_build)

    def test_the_notes_are_checked_before_the_lock_and_anything_written(self):
        self.assertLess(self.at("the release notes --notes $notes are missing or empty"), self.at('release_lock "$work"'))

    def test_preflight_only_stops_before_the_export(self):
        m = re.search(r'if \(\(preflight_only\)\); then\n  note "--preflight-only: nothing built[^\n]*\n  exit 0\nfi', self.text)
        self.assertIsNotNone(m)
        self.assertLess(m.start(), self.at("# ---------------------------------------------------------------- 1. export"))

    def test_every_stage_runs_through_stage_run_and_is_stamped(self):
        for st in resume.NAMES:
            with self.subTest(stage=st):
                self.assertRegex(self.text, r"stage_run %s(;|\b)" % re.escape(st))
                self.assertRegex(self.text, r"stage_done %s " % re.escape(st))
        order = re.findall(r"order(?:=\(|\+=\()([a-z -]+)\)", self.text)
        listed = [s for chunk in order for s in chunk.split()]
        self.assertEqual(listed, list(resume.NAMES))

    def test_a_resume_that_reuses_nothing_starts_from_an_empty_build_folder(self):
        wipe = self.at('if ((resume)) && ((${#reused[@]} == 0)); then\n  rm -rf -- "$KILN_OUT" && mkdir -p "$KILN_OUT"')
        self.assertLess(self.at('resume_py plan --work'), wipe)
        self.assertLess(wipe, self.at("if stage_run cook-tools; then"))

    def test_the_older_commit_is_never_named_the_way_the_publish_scripts_read_the_release_commit(self):
        line = next(l for l in self.text.splitlines() if "as built at" in l)
        self.assertNotIn("from commit", line)
        self.assertIn('built_from="commit $KILN_GIT"', self.text)

    def test_windows_clis_are_taken_from_this_runs_signed_copies(self):
        self.assertNotIn("$CARGO_TARGET_DIR/$win/release/kiln", self.text)
        self.assertIn('install -m 644 "$CARGO_TARGET_DIR/$win/release/$f.exe" "$win_bin/$f.exe"', self.text)
        self.assertIn('sign_pe "$win_bin/kilnctl.exe" "$win_bin/kiln.exe"', self.text)
        self.assertIn('quiet "$lib/debug-inspect.sh" "$win_bin/kiln.exe"', self.text)


def extract(name):
    m = re.search(r"^%s\(\) \{\n.*?^\}" % re.escape(name), (HERE / "release.sh").read_text(), re.M | re.S)
    assert m, name
    return m.group(0)


class StageGlue(Scratch):
    """release.sh's die, stage_run and stage_done, run on their own in bash with a plan."""
    def bash(self, body):
        script = "\n".join([
            "set -euo pipefail",
            'lib=%s work=%s full=c1 stamps=%s/stamps log=%s/log t0=$(date +%%s) cur_stage=""' % (
                HERE / "lib", self.work, self.work, self.root),
            'mkdir -p "$stamps"; printf "version=9\\n" >"$stamps/key"',
            "stage_keys=()",
            "declare -A plan=([cli]=run [runtime]=reuse) plan_from=([cli]=- [runtime]=c0ffee1)",
            "resume_py() { python3 -I \"$lib/resume.py\" \"$@\"; }",
            'early_stage() { echo "$1" >>"$work/early"; }',
            extract("die"), extract("stage_run"), extract("stage_done"), body])
        return subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=60)

    def test_a_stage_that_finishes_is_stamped_and_one_that_dies_is_marked_failed(self):
        out = self.output("kilnctl")
        r = self.bash(f'if stage_run cli; then [[ $cur_stage == cli ]]; stage_done cli -- {out}; fi; echo "cur=[$cur_stage]"')
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertIn("cur=[]", r.stdout)
        s = resume.read_stamp(self.work, "cli")
        self.assertEqual((s["commit"], s["key"], list(s["outputs"])), ("c1", {"version": "9"}, [str(out)]))
        self.assertEqual("cli\n", (self.work / "early").read_text(), "given out once it is stamped")
        r = self.bash('if stage_run cli; then die "broken"; fi')
        self.assertEqual(r.returncode, 1)
        self.assertIn("release: broken", r.stderr)
        self.assertIsNone(resume.read_stamp(self.work, "cli"))
        self.assertTrue((self.work / "stamps" / "cli.failed").exists())
        self.assertEqual("cli\n", (self.work / "early").read_text(), "a stage that died gives nothing out")

    def test_a_reused_stage_is_skipped_and_said_so(self):
        r = self.bash('if stage_run runtime; then echo BUILT; fi; echo "cur=[$cur_stage]"')
        self.assertEqual(r.returncode, 0, r.stderr)
        self.assertNotIn("BUILT", r.stdout)
        self.assertIn("== runtime: reused, built from c0ffee1", r.stdout)
        self.assertEqual("runtime\n", (self.work / "early").read_text(), "a resumed release gives out what it keeps")
        self.assertFalse((self.work / "stamps" / "runtime.started").exists())

    def test_a_stage_cut_off_stays_started(self):
        r = self.bash("if stage_run cli; then kill -KILL $$; fi")
        self.assertNotEqual(r.returncode, 0)
        self.assertEqual(resume.interrupted(self.work), ["cli"])


class ReleaseKeys(Scratch):
    """Run the real key-writing shell fragment, without compiling or accessing release credentials."""
    def keys(self, *, out=None, baseline="", site="", signing_file="", to_publish=0, env_overrides=None):
        text = (HERE / "release.sh").read_text()
        start = text.index("{\n  printf 'version=%s\\nname=%s")
        end = text.index("\norder=(cook-tools cli)", start)
        src = self.root / "src"
        src.mkdir(exist_ok=True)
        stamps = self.work / "stamps"
        stamps.mkdir(exist_ok=True)
        env = {"PATH": os.environ["PATH"], "HOME": str(self.root / "home"),
               "work": str(self.work), "src": str(src), "stamps": str(stamps),
               "out": str(out or self.root / "release"), "lib": str(HERE / "lib"),
               "KILN_API_BASELINE": str(baseline), "KILN_SITE_DIR": str(site),
               "KILN_AUTHENTICODE_ENV": str(signing_file)}
        env.update(env_overrides or {})
        script = "\n".join([
            "set -euo pipefail",
            "version=9.9.9 name=9.9.9 build_id=9.9.9 channel=stable",
            "launcher_only=0 skip_windows=0 host_build=1 nexus_build=1 tooling=commit overlay_sum='' notes=''",
            f"to_publish={to_publish}",
            "docs_once=${docs_once:-1}",
            "signing=0; [[ -z $KILN_AUTHENTICODE_ENV ]] || signing=1",
            'resume_py() { python3 -I "$lib/resume.py" "$@"; }',
            "rustc() { echo 'rustc test'; }; dotnet() { echo 'dotnet test'; }",
            text[start:end], 'printf "%s\\n" "${stage_keys[@]}"'])
        r = subprocess.run(["bash", "-c", script], env=env, capture_output=True, text=True, timeout=60)
        self.assertEqual(r.returncode, 0, r.stderr)
        args = r.stdout.splitlines()
        stage_keys = [args[i + 1] for i, arg in enumerate(args) if arg == "--stage-key"]
        return {s: resume.read_key(stamps / "key", stage_keys, s) for s in resume.NAMES}

    def test_changing_out_rebuilds_the_folder_and_checks(self):
        before = self.keys()
        self.stamp_all("c1", key=before["cook-tools"])
        for st in resume.NAMES:
            resume.write_stamp(self.work, st, "c1", before[st], [self.output(st + ".bin")])
        after = self.keys(out=self.root / "another-release")
        rows = resume.plan(self.work, self.root, "c1", resume.NAMES, after, True)
        self.assertEqual([a for a, *_ in rows], ["reuse"] * (len(resume.NAMES) - 2) + ["run", "run"])

    def test_a_trial_that_becomes_the_release_builds_its_launchers_again(self):
        before, after = self.keys(), self.keys(to_publish=1)
        for st in resume.NAMES:
            resume.write_stamp(self.work, st, "c1", before[st], [self.output(st + ".bin")])
        actions = {st: a for st, (a, *_) in zip(resume.NAMES, resume.plan(self.work, self.root, "c1", resume.NAMES, after, True))}
        self.assertEqual((actions["runtime"], actions["launcher-linux"], actions["folder"]), ("reuse", "run", "run"))
        self.assertTrue(all(actions[st] == "run" for st in resume.NAMES if st.startswith("launcher")), actions)

    def test_compiler_and_windows_sdk_overrides_change_the_build_key(self):
        before = self.keys()
        for name in ("CC", "XWIN_ROOT", "XWIN_CACHE_DIR"):
            with self.subTest(name=name):
                after = self.keys(env_overrides={name: "/another/toolchain"})
                self.assertNotEqual(before["cook-tools"], after["cook-tools"])

    def test_each_switch_that_decides_how_files_are_made_builds_its_own_stage_again(self):
        before = self.keys()
        for name, stage in (
                ("KILN_LAUNCHER_COMPILE_ONCE", "launcher-linux-final"),
                ("KILN_SETUP_STORE_RUNTIME", "launcher-windows"),
                ("KILN_SIGN_ONCE", "launcher-windows"),
                ("docs_once", "folder"),
        ):
            with self.subTest(name=name):
                after = self.keys(env_overrides={name: "0"})
                self.assertEqual([stage], [s for s in resume.NAMES if before[s] != after[s]])
                self.assertEqual(before, self.keys(env_overrides={name: "1"}))   # on is what it is without a word

    def test_checks_that_passed_without_the_labs_run_again_when_the_labs_are_asked_for(self):
        """Also in a release that an older release.sh began. Nothing else is built again, and without the word nothing is asked."""
        before = self.keys()
        self.assertEqual(before, self.keys(env_overrides={"KILN_PIPE_STAGES": "checks files"}))
        for st in resume.NAMES:
            resume.write_stamp(self.work, st, "c1", before[st], [self.output(st + ".bin")])
        after = self.keys(env_overrides={"KILN_PIPE_STAGES": "checks files gate"})
        rows = resume.plan(self.work, self.root, "c1", resume.NAMES, after, True)
        self.assertEqual((["reuse"] * (len(resume.NAMES) - 1) + ["run"], "other options or environment: gate"), ([a for a, *_ in rows], rows[-1][3]))

    def test_an_unset_nexus_capability_is_not_an_explicit_empty_value(self):
        before = self.keys()
        after = self.keys(env_overrides={"KILN_NEXUS_ENABLED": ""})
        self.assertNotEqual(before["cli"], after["cli"])

    def test_replacing_the_baseline_at_the_same_path_changes_the_sdk_key(self):
        baseline = self.output("Kiln.Api.nupkg", "old API")
        before = self.keys(baseline=baseline)
        baseline.write_text("different API")
        after = self.keys(baseline=baseline)
        self.assertNotEqual(before["sdk"], after["sdk"])

    def test_changed_site_data_changes_the_folder_key(self):
        site = self.root / "site"
        wiki = site / "src/content/kiln-wiki/guide.md"
        wiki.parent.mkdir(parents=True)
        wiki.write_text("old guide")
        before = self.keys(site=site)
        wiki.write_text("updated guide")
        after = self.keys(site=site)
        self.assertNotEqual(before["folder"], after["folder"])

    def test_changed_or_removed_known_problems_change_the_folder_key(self):
        site = self.root / "site"
        (site / "src/content/kiln-wiki").mkdir(parents=True)
        issues = site / "public/kiln/known-issues.json"
        issues.parent.mkdir(parents=True)
        issues.write_text('{"issues": []}')
        before = self.keys(site=site)
        issues.write_text('{"issues": [{"id": "new"}]}')
        changed = self.keys(site=site)
        self.assertNotEqual(before["folder"], changed["folder"])
        issues.unlink()
        self.assertNotEqual(changed["folder"], self.keys(site=site)["folder"])

    def test_changed_signing_settings_change_the_build_key(self):
        signing_file = self.output("signing.env", "AZURE_SIGNING_PROFILE=first")
        before = self.keys(signing_file=signing_file)
        signing_file.write_text("AZURE_SIGNING_PROFILE=second")
        after = self.keys(signing_file=signing_file)
        self.assertNotEqual(before["cook-tools"], after["cook-tools"])

    def test_signing_settings_symlink_is_fingerprinted_by_its_contents(self):
        target = self.output("signing-target.env", "AZURE_SIGNING_PROFILE=first")
        link = target.with_name("signing.env")
        link.symlink_to(target)
        before = self.keys(signing_file=link)
        target.write_text("AZURE_SIGNING_PROFILE=second")
        after = self.keys(signing_file=link)
        self.assertNotEqual(before["cook-tools"], after["cook-tools"])

    def test_a_symlinked_overlay_is_fingerprinted_by_its_contents(self):
        target = self.root / "overlay-target"
        target.mkdir()
        script = target / "build.sh"
        script.write_text("old build script")
        link = self.root / "overlay"
        link.symlink_to(target, target_is_directory=True)
        text = (HERE / "release.sh").read_text()
        fragment = text[text.index('overlay_sum=""'):text.index('export_key=$stamps/export.key')]
        def key():
            r = subprocess.run(["bash", "-euc", 'resume_py() { python3 -I "$lib/resume.py" "$@"; };\n' + fragment
                                + '\nprintf "%s\\n" "$overlay_sum"'],
                               env={"PATH": os.environ["PATH"], "lib": str(HERE / "lib"),
                                    "KILN_RELEASE_OVERLAY": str(link)}, capture_output=True, text=True, timeout=60)
            self.assertEqual(r.returncode, 0, r.stderr)
            return r.stdout
        before = key()
        script.write_text("new build script")
        self.assertNotEqual(before, key())


class ReleaseShRuns(unittest.TestCase):
    """release.sh's new options up to their first checks: nothing built, locked or written."""
    def setUp(self):
        tmp = tempfile.TemporaryDirectory(prefix="release-resume-run-")
        self.addCleanup(tmp.cleanup)
        self.root = Path(tmp.name)
        self.home = self.root / "home"
        keys = self.home / ".config" / "kiln-release"
        keys.mkdir(parents=True)
        (keys / "updater.key").write_text("")  # stand-ins: checked for existence only, before the notes
        (keys / "updater.key.password").write_text("")
        self.version = subprocess.run(["bash", str(HERE / "version.sh"), "dev", "9999"], check=True, capture_output=True,
                                      text=True).stdout.strip()
        self.work, self.out = self.root / "work", self.root / "out"

    def release(self, *args):
        env = {"PATH": os.environ["PATH"], "HOME": str(self.home), "KILN_GLIBC_DIR": str(self.root / "glibc")}
        # --beta 1: a test build, so a missing roadmap entry for the made-up version only warns
        return subprocess.run(["bash", str(HERE / "release.sh"), self.version, "--beta", "1", "--work", str(self.work),
                               "--out", str(self.out), "--no-nexus", *map(str, args)],
                              env=env, cwd=self.root, capture_output=True, text=True, timeout=120)

    def test_resume_of_a_working_tree_is_refused(self):
        r = self.release("--worktree", "--resume")
        self.assertEqual(r.returncode, 2, r.stderr)
        self.assertIn("--resume needs a commit", r.stderr)
        self.assertFalse(self.work.exists())

    def test_missing_or_empty_notes_stop_the_run_before_anything_is_written(self):
        empty = self.root / "empty.md"
        empty.write_text("")
        for extra in (("--preflight-only",), ()):
            for notes in (self.root / "missing.md", empty):
                with self.subTest(extra=extra, notes=notes.name):
                    r = self.release("--notes", notes, *extra)
                    self.assertEqual(r.returncode, 1, r.stderr)
                    self.assertIn(f"release: the release notes --notes {notes} are missing or empty", r.stderr)
                    self.assertFalse(self.work.exists())
                    self.assertFalse(self.out.exists())

    def test_preflight_only_needs_no_updater_key(self):
        for p in (self.home / ".config" / "kiln-release").iterdir():
            p.unlink()
        r = self.release("--notes", self.root / "missing.md", "--preflight-only")
        self.assertNotIn("no updater key", r.stderr)
        self.assertIn("are missing or empty", r.stderr)


if __name__ == "__main__":
    unittest.main()
