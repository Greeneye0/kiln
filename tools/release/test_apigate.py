#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Tests for the release's API gate (tools/release/lib/apigate.py, called through tools/release/api-gate.sh): removed
lines are refused and named, additions pass, the first release with the gate and projects not gated yet pass, the
experimental cases, a deleted Shipped.txt, promote's order, *REMOVED* and idempotence, the API version rule and
bump-api (on copies of the three real files), and the 1.0 rule (class Freeze, and the move to 1.0 in BumpApi): from mod
API 1.0.0 on a stable line stays stable, in removed, record, promote and version-rule, while 0.x keeps its rules.

  python3 -I tools/release/test_apigate.py
Every case builds a throwaway git repository under TMPDIR (tags are made only there) and never touches this one.
"""
import contextlib
import importlib.util
import io
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import unittest

HERE = Path(__file__).resolve().parent
REPO = HERE.parent.parent
spec = importlib.util.spec_from_file_location("apigate", HERE / "lib" / "apigate.py")
ag = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ag)

API = "managed/Kiln.Api"
GAME = "managed/Kiln.Game"
SVC = "managed/services/Kiln.Chat"
MODS_CS = '    public const string ApiVersion = "0.2.0";\n'
GIT_ENV = {"GIT_CONFIG_GLOBAL": os.devnull, "GIT_CONFIG_NOSYSTEM": "1", "GIT_AUTHOR_NAME": "t",
           "GIT_AUTHOR_EMAIL": "t@example.invalid", "GIT_COMMITTER_NAME": "t", "GIT_COMMITTER_EMAIL": "t@example.invalid"}


def api(*entries):
    return "#nullable enable\n" + "".join(e + "\n" for e in entries)


def mods(version):
    """managed/Kiln.Api/Mods.cs carrying this mod API version (Kiln.Mods.ApiVersion)."""
    return {f"{API}/Mods.cs": MODS_CS.replace("0.2.0", version)}


def const(version):
    """The record line that carries the API version (Kiln.Api's PublicAPI files)."""
    return f'const Kiln.Mods.ApiVersion = "{version}" -> string!'


# The final 0.x mod API (the 0.x bridge's cutoff) in its three places, as their own readers parse them (kiln-manage's
# tests/parity.rs and Kiln.Host.Tests' ApiRequirementTests): path, the declaration, its text, unset, a value's form.
FINAL = (("managed/Kiln.Host/ApiRequirement.cs", r'public const string\? FinalZeroApi = (?:null|"[^"]*");',
          "public const string? FinalZeroApi = {};", "null", '"{}"'),
         ("crates/kiln-manage/src/semver.rs", r'pub const FINAL_ZERO_API: Option<&str> = (?:None|Some\("[^"]*"\));',
          "pub const FINAL_ZERO_API: Option<&str> = {};", "None", 'Some("{}")'),
         ("schema/fixtures/semver/api-requirement.json", r'"finalZeroApi": (?:null|"[^"]*")', '"finalZeroApi": {}',
          "null", '"{}"'))
FINAL_PATHS = tuple(f[0] for f in FINAL)


def conditional(path, text):
    """Only the test/debug build uses the literal that matches the bump writer."""
    if path.endswith(".cs"):
        return re.sub(r"^ *public const string\?? (?:ApiVersion|FinalZeroApi) = .*?;", lambda m:
                      "#if DEBUG\n" + m[0] + "\n#else\n" + m[0].replace(" = ", "=") + "\n#endif", text, flags=re.M)
    return re.sub(r"^pub const (?:KILN_API|FINAL_ZERO_API): .*?;", lambda m:
                  "#[cfg(test)]\n" + m[0] + "\n#[cfg(not(test))]\n" + m[0].replace(" = ", "="), text, flags=re.M)


def with_final(path, text, value):
    """text (one of the three places) with the final 0.x API set to value (None: unset)."""
    for p, rx, line, unset, form in FINAL:
        if p == path:
            out, n = re.subn(rx, lambda m: line.format(unset if value is None else form.format(value)), text)
            assert n == 1, f"{path}: {n} declarations"
            return out
    raise KeyError(path)


def final_of(root, path):
    """The final 0.x API a place holds (None: unset), read as its reader reads it."""
    text = (root / path).read_text(encoding="utf-8")
    if path.endswith(".json"):
        return json.loads(text)["finalZeroApi"]
    m = re.search(r'public const string\? FinalZeroApi = (?:null|"([^"]*)");' if path.endswith(".cs") else
                  r'pub const FINAL_ZERO_API: Option<&str> = (?:None|Some\("([^"]*)"\));', text)
    return m.group(1)


class Repo:
    def __init__(self, root):
        self.root = root
        self.git("init", "-q", "-b", "main")

    def git(self, *args):
        return subprocess.run(["git", "-C", str(self.root), *args], check=True, capture_output=True, text=True,
                              env={**os.environ, **GIT_ENV}).stdout

    def put(self, files):
        for rel, text in files.items():
            p = self.root / rel
            if text is None:
                if p.exists():
                    p.unlink()
                continue
            p.parent.mkdir(parents=True, exist_ok=True)
            p.write_text(text, encoding="utf-8")

    def commit(self, files, tag=None):
        self.put(files)
        self.git("add", "-A")
        self.git("commit", "-q", "--allow-empty", "-m", "c")
        if tag:
            self.git("tag", tag)

    def read(self, rel):
        return (self.root / rel).read_text(encoding="utf-8")


def run(repo, *argv):
    out, err = io.StringIO(), io.StringIO()
    with contextlib.redirect_stdout(out), contextlib.redirect_stderr(err):
        code = ag.main(["--repo", str(repo.root), *argv])
    return code, out.getvalue() + err.getvalue()


class Base(unittest.TestCase):
    def setUp(self):
        self.tmp = tempfile.mkdtemp(prefix="apigate-")
        self.addCleanup(shutil.rmtree, self.tmp, True)
        self.r = Repo(Path(self.tmp))

    def project(self, proj, shipped, unshipped=()):
        return {f"{proj}/PublicAPI.Shipped.txt": api(*shipped), f"{proj}/PublicAPI.Unshipped.txt": api(*unshipped)}

    def release(self, version, shipped=None, unshipped=()):
        """A complete release record, so a missing stamp or file is always an explicit edit."""
        cut = None if version.startswith("0.") else "0.2.69"
        props = version[:-2] if version.endswith(".0") and version.count(".") == 2 else version
        return {**mods(version), **self.project(API, [const(version)] if shipped is None else shipped, unshipped),
                f"{API}/Kiln.Api.csproj": "<Project />\n",
                ag.VERSION_PROPS: f"<Project><PropertyGroup><KilnModApiVersion>{props}</KilnModApiVersion>"
                                  "</PropertyGroup></Project>\n",
                ag.PROFILE_RS: f'pub const KILN_API: &str = "{version}";\n',
                **{p: line.format(unset if cut is None else form.format(cut)) + "\n"
                   for p, _, line, unset, form in FINAL[:2]},
                FINAL_PATHS[2]: json.dumps({"finalZeroApi": cut}) + "\n"}


class Removed(Base):
    def test_a_removed_line_fails_and_is_named(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B.Go() -> void"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{API}/PublicAPI.Shipped.txt: removed: Kiln.B.Go() -> void", out)
        self.assertNotIn("removed: Kiln.A\n", out)

    def test_an_added_line_passes(self):
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.A.New() -> void"]))
        self.assertEqual(0, run(self.r, "removed", "v1")[0])
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.A.New() -> void"]))
        self.assertEqual(0, run(self.r, "removed", "v1")[0])

    def test_the_working_tree_is_the_new_side_with_worktree(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"]), tag="v1")
        self.r.put(self.project(API, ["Kiln.A"]))
        self.assertEqual(0, run(self.r, "removed", "v1")[0], "HEAD still has it")
        code, out = run(self.r, "removed", "v1", "--worktree")
        self.assertEqual(1, code)
        self.assertIn("removed: Kiln.B", out)

    def test_nullable_line_is_not_a_removal(self):
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit({f"{API}/PublicAPI.Shipped.txt": "Kiln.A\n"})
        self.assertEqual(0, run(self.r, "removed", "v1")[0])

    def test_first_release_with_no_files_at_the_old_tag_passes(self):
        self.r.commit({"README": "x"}, tag="v0")
        self.r.commit(self.project(API, ["Kiln.A"]))
        code, out = run(self.r, "removed", "v0")
        self.assertEqual(0, code, out)
        self.assertIn("first release with the gate", out)

    def test_a_newly_gated_project_is_compared_even_when_its_files_are_deleted(self):
        self.r.commit({**self.project(API, ["Kiln.A"]), f"{GAME}/Kiln.Game.csproj": "<Project/>"}, tag="v1")
        self.r.commit({**self.project(API, ["Kiln.A"]), **self.project(GAME, ["Kiln.Game.X"])})
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(0, code, out)
        self.assertIn(f"{GAME}: comparing its initial record", out)
        self.r.commit({f"{GAME}/PublicAPI.Shipped.txt": None, f"{GAME}/PublicAPI.Unshipped.txt": None})
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("removed: Kiln.Game.X", out)

    def test_a_project_new_since_the_tag_may_change_its_api_before_it_ships(self):
        # Kiln.PlayerAnim in dev.26: a new assembly renamed its types before its first release
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit({**self.project(API, ["Kiln.A"]), **self.project(SVC, ["Kiln.Old", "Kiln.Old.Go() -> void"])})
        self.r.commit({**self.project(API, ["Kiln.A"]), **self.project(SVC, ["Kiln.New"])})
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(0, code, out)
        self.assertIn(f"{SVC}: new since v1: nothing of it has shipped, not compared", out)
        self.assertNotIn("removed: Kiln.Old", out)

    def test_first_gated_release_refuses_a_line_deleted_from_its_initial_record(self):
        self.r.commit({"README": "x", f"{API}/Kiln.Api.csproj": "<Project/>"}, tag="v0")
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.A.Go() -> void"]))
        self.r.commit(self.project(API, ["Kiln.A"]))
        code, out = run(self.r, "removed", "v0")
        self.assertEqual(1, code, out)
        self.assertIn("removed: Kiln.A.Go() -> void", out)

    def test_first_gated_release_uses_each_projects_own_initial_commit(self):
        self.r.commit({"README": "x", f"{API}/Kiln.Api.csproj": "<Project/>", f"{SVC}/Kiln.Chat.csproj": "<Project/>"}, tag="v0")
        self.r.commit(self.project(API, ["Kiln.A"]))
        self.r.commit(self.project(SVC, ["Kiln.Chat", "Kiln.Chat.Send() -> void"]))
        self.r.put(self.project(SVC, ["Kiln.Chat"]))
        self.assertEqual(0, run(self.r, "removed", "v0")[0], "HEAD still has the line")
        code, out = run(self.r, "removed", "v0", "--worktree")
        self.assertEqual(1, code, out)
        self.assertIn("removed: Kiln.Chat.Send() -> void", out)

    def test_initial_record_is_selected_from_new_not_a_later_head(self):
        self.r.commit({"README": "x", f"{API}/Kiln.Api.csproj": "<Project/>"}, tag="v0")
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"]))
        code, out = run(self.r, "removed", "v0", "v1")
        self.assertEqual(0, code, out)
        self.assertIn("1 projects compared", out)

    def test_a_shipped_file_deleted_after_a_tag_that_had_it_fails_and_is_named(self):
        self.r.commit({**self.project(API, ["Kiln.A"]), **self.project(GAME, ["Kiln.Game.X", "Kiln.Game.Y"])}, tag="v1")
        self.r.commit({f"{GAME}/PublicAPI.Shipped.txt": None, f"{GAME}/PublicAPI.Unshipped.txt": None})
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{GAME}/PublicAPI.Shipped.txt: deleted at HEAD: a removal of all its 2 shipped lines", out)
        self.assertIn("removed: Kiln.Game.Y", out)

    def test_lines_still_in_unshipped_at_the_tag_count_as_shipped(self):
        # a release is tagged before promote's moved lines are committed
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.A.Added() -> void"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("removed: Kiln.A.Added() -> void", out)

    def test_a_removed_entry_in_unshipped_is_a_removal_named_there(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{API}/PublicAPI.Unshipped.txt: removed: Kiln.B", out)

    def test_an_experimental_line_may_go(self):
        self.r.commit(self.project(API, ["Kiln.A", "[KILNX001]Kiln.Lab.Poke() -> void"]), tag="v1")
        self.r.commit(self.project(API, ["Kiln.A"]))
        self.assertEqual(0, run(self.r, "removed", "v1")[0])

    def test_a_line_that_became_experimental_is_allowed_and_listed(self):
        self.r.commit(self.project(SVC, ["Kiln.Chat.Send() -> void", "Kiln.Chat.X"]), tag="v1")
        self.r.commit(self.project(SVC, ["Kiln.Chat.X", "[KILNX002]Kiln.Chat.Send() -> void"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (made experimental ([KILNX002])): Kiln.Chat.Send() -> void", out)
        # the same through Unshipped.txt, as the analyzer writes it
        self.r.commit(self.project(SVC, ["Kiln.Chat.Send() -> void", "Kiln.Chat.X"],
                                   ["*REMOVED*Kiln.Chat.Send() -> void", "[KILNX002]Kiln.Chat.Send() -> void"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (made experimental ([KILNX002]))", out)

    def test_a_different_line_with_an_experimental_prefix_does_not_excuse_a_removal(self):
        self.r.commit(self.project(API, ["Kiln.A.Go() -> void"]), tag="v1")
        self.r.commit(self.project(API, ["[KILNX001]Kiln.A.Go(int x) -> void"]))
        self.assertEqual(1, run(self.r, "removed", "v1")[0])

    def test_a_bad_revision_is_exit_2(self):
        self.r.commit(self.project(API, ["Kiln.A"]))
        self.assertEqual(2, run(self.r, "removed", "v-none")[0])


FWD = " (forwarded, contained in Kiln.Api)"


class Forwarded(Base):
    """A type moved to another assembly with a type forward (identity moved Kiln.ItemId from Kiln.Items to Kiln.Api)."""

    def moved(self, api_records=True, items_extra=(), api_extra=()):
        files = {**self.project(SVC, ["Kiln.ItemId", "Kiln.ItemId.Value.get -> uint", "Kiln.Items.X"],
                                ["*REMOVED*Kiln.ItemId", "*REMOVED*Kiln.ItemId.Value.get -> uint",
                                 "Kiln.ItemId" + FWD, "Kiln.ItemId.Value.get -> uint" + FWD, *items_extra]),
                 **self.project(API, ["Kiln.A"], (["Kiln.ItemId", "Kiln.ItemId.Value.get -> uint"] if api_records else [])
                                + list(api_extra)),
                 f"{SVC}/Kiln.Chat.csproj": "<Project />\n", f"{API}/Kiln.Api.csproj": "<Project />\n"}
        return files

    def test_removed_lists_a_forwarded_pair_as_allowed(self):
        self.r.commit(self.project(SVC, ["Kiln.ItemId", "Kiln.ItemId.Value.get -> uint", "Kiln.Items.X"]), tag="v1")
        self.r.commit(self.moved())
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(0, code, out)
        self.assertIn(f"{SVC}/PublicAPI.Shipped.txt: allowed (forwarded to Kiln.Api): Kiln.ItemId.Value.get -> uint", out)

    def test_record_and_promote_allow_a_forwarded_pair(self):
        self.r.commit(self.moved())
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (forwarded to Kiln.Api): *REMOVED*Kiln.ItemId", out)
        self.assertEqual(0, run(self.r, "promote")[0])
        # the forwarded lines stand in Shipped.txt in place of the old ones: the record the analyzer wants
        self.assertEqual(api("Kiln.ItemId" + FWD, "Kiln.ItemId.Value.get -> uint" + FWD, "Kiln.Items.X"),
                         self.r.read(f"{SVC}/PublicAPI.Shipped.txt"))
        self.r.commit({})
        self.assertEqual(0, run(self.r, "record")[0])

    def test_a_forward_to_nowhere_is_refused_everywhere(self):
        # Kiln.Api has a PublicAPI record, and it does not record the moved type
        self.r.commit(self.project(SVC, ["Kiln.ItemId", "Kiln.ItemId.Value.get -> uint", "Kiln.Items.X"]), tag="v1")
        files = self.moved(api_records=False)
        self.r.commit(files)
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("forward to nowhere", out)
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn(f"{SVC}/PublicAPI.Unshipped.txt: *REMOVED*Kiln.ItemId: forwarded to Kiln.Api, whose PublicAPI "
                      "record does not have it", out)
        code, out = run(self.r, "promote")
        self.assertEqual(1, code, out)
        for p, text in files.items():
            self.assertEqual(text, self.r.read(p), p)

    def test_the_target_assembly_is_found_by_its_assembly_name(self):
        files = self.moved(api_records=False)
        files[f"managed/Other/Renamed.csproj"] = "<Project><PropertyGroup><AssemblyName>Kiln.Api</AssemblyName>" \
                                                 "</PropertyGroup></Project>\n"
        files.update(self.project("managed/Other", ["Kiln.ItemId", "Kiln.ItemId.Value.get -> uint"]))
        files[f"{API}/Kiln.Api.csproj"] = "<Project><PropertyGroup><AssemblyName>Kiln.Old</AssemblyName></PropertyGroup></Project>\n"
        self.r.commit(files)
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (forwarded to Kiln.Api): *REMOVED*Kiln.ItemId\n", out)
        # the project named Kiln.Api builds Kiln.Old: its record (which has the lines) is not the target's
        files.update(self.project("managed/Other", []))
        files.update(self.project(API, ["Kiln.A", "Kiln.ItemId", "Kiln.ItemId.Value.get -> uint"]))
        self.r.commit(files)
        self.assertEqual(1, run(self.r, "record")[0])

    def test_a_forward_to_an_assembly_without_a_record_is_allowed_and_said(self):
        files = self.moved()
        for k in list(files):
            files[k] = files[k].replace("Kiln.Api)", "System.Runtime)")
        self.r.commit(files)
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("forwarded to System.Runtime (no PublicAPI record of System.Runtime to check)", out)

    def test_a_forwarded_line_for_another_symbol_does_not_cover(self):
        self.r.commit({**self.project(SVC, ["Kiln.ItemId", "Kiln.Other"], ["*REMOVED*Kiln.Other", "Kiln.ItemId" + FWD,
                                                                          "*REMOVED*Kiln.ItemId"]),
                       **self.project(API, ["Kiln.ItemId"]), f"{API}/Kiln.Api.csproj": "<Project />\n"})
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn("*REMOVED*Kiln.Other: a shipped line may not be removed", out)
        self.assertNotIn("*REMOVED*Kiln.ItemId:", out)


class Record(Base):
    def test_a_bare_removed_line_fails_and_is_named(self):
        self.r.commit({**self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B"]), **self.project(SVC, ["Kiln.Chat"])})
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn(f"{API}/PublicAPI.Unshipped.txt: *REMOVED*Kiln.B: a shipped line may not be removed", out)

    def test_an_experimental_pair_and_a_lab_line_pass(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B", "[KILNX001]Kiln.Lab"],
                                   ["*REMOVED*Kiln.B", "[KILNX004]Kiln.B", "*REMOVED*[KILNX001]Kiln.Lab"]))
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (made experimental ([KILNX004])): *REMOVED*Kiln.B", out)
        self.assertIn("allowed (lab member removed", out)

    def test_an_oblivious_member_made_experimental_passes(self):
        # PublicApiAnalyzers writes the oblivious marker first: `~[KILNX001]override ...`, removed `*REMOVED*~override ...`
        self.r.commit(self.project(API, ["Kiln.A", "~override Kiln.S.ToString() -> string", "~[KILNX001]Kiln.Lab"],
                                   ["*REMOVED*~override Kiln.S.ToString() -> string",
                                    "~[KILNX001]override Kiln.S.ToString() -> string", "*REMOVED*~[KILNX001]Kiln.Lab"]))
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("allowed (made experimental ([KILNX001])): *REMOVED*~override Kiln.S.ToString() -> string", out)
        self.assertIn("allowed (lab member removed", out)

    def test_an_oblivious_line_is_not_excused_by_another_members_experimental_line(self):
        self.r.commit(self.project(API, ["Kiln.A", "~override Kiln.S.ToString() -> string"],
                                   ["*REMOVED*~override Kiln.S.ToString() -> string",
                                    "~[KILNX001]override Kiln.T.ToString() -> string"]))
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)

    def test_the_pair_must_be_in_the_same_file(self):
        # an experimental line for the symbol in another project's Unshipped.txt does not cover the removal
        self.r.commit({**self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B"]),
                       **self.project(SVC, ["Kiln.Chat"], ["[KILNX004]Kiln.B"])})
        self.assertEqual(1, run(self.r, "record")[0])

    def test_a_merge_conflict_marker_fails_and_is_named(self):
        for marker in ("<<<<<<< HEAD", "||||||| dfff2e51", "=======", ">>>>>>> dev25/identity"):
            self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"], ["Kiln.C", marker, "Kiln.D"]))
            code, out = run(self.r, "record")
            self.assertEqual(1, code, marker)
            self.assertIn(f"{API}/PublicAPI.Unshipped.txt: line 3: {marker}: a merge conflict marker", out)
        self.r.commit({f"{API}/PublicAPI.Shipped.txt": api("Kiln.A", "=======", "Kiln.B"),
                       f"{API}/PublicAPI.Unshipped.txt": api()})
        code, out = run(self.r, "record")
        self.assertEqual(1, code)
        self.assertIn(f"{API}/PublicAPI.Shipped.txt: line 3: =======", out)
        self.r.commit({f"{API}/PublicAPI.Shipped.txt": api("Kiln.A", "Kiln.Equals(string ======= x) -> bool")})
        self.assertEqual(0, run(self.r, "record")[0], "a marker only at the start of a line")

    def test_reads_a_revision_or_the_working_tree(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"]))
        self.r.put(self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B"]))
        self.assertEqual(0, run(self.r, "record")[0], "HEAD has no *REMOVED* line")
        code, out = run(self.r, "record", "--worktree")
        self.assertEqual(1, code)
        self.assertIn("*REMOVED*Kiln.B", out)


class Pending(Base):
    def test_lists_only_unshipped_files_with_lines(self):
        self.r.commit({**self.project(API, ["Kiln.A"], ["Kiln.A.B", "[KILNX001]Kiln.A.C", "*REMOVED*Kiln.A"]),
                       **self.project(SVC, ["Kiln.Chat"])})
        code, out = run(self.r, "pending")
        self.assertEqual(0, code)
        self.assertIn(f"{API}/PublicAPI.Unshipped.txt: 3 lines (1 added, 1 experimental, 1 *REMOVED*)", out)
        self.assertNotIn(SVC, out)
        self.r.put(self.project(API, ["Kiln.A"]))
        self.assertIn("no pending API", run(self.r, "pending", "--worktree")[1])


class VersionRule(Base):
    def files(self, version, unshipped=()):
        return {**self.project(API, ["Kiln.A"], unshipped), f"{API}/Mods.cs": MODS_CS.replace("0.2.0", version)}

    def test_new_api_with_the_same_version_is_refused(self):
        self.r.commit(self.files("0.2.0"), tag="v1")
        self.r.commit(self.files("0.2.0", ["Kiln.A.New() -> void"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("still 0.2.0", out)
        self.assertIn("bump-api", out)

    def test_already_released_unshipped_lines_need_no_raise(self):
        self.r.commit(self.files("0.2.0", ["Kiln.A.New() -> void"]), tag="v1")
        self.r.commit(self.files("0.2.0", ["Kiln.A.New() -> void"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(0, code, out)
        self.assertIn("no new API", out)

    def test_promoting_new_api_before_release_does_not_bypass_the_raise(self):
        self.r.commit(self.files("0.2.0"), tag="v1")
        self.r.put(self.files("0.2.0", ["Kiln.A.New() -> void"]))
        self.assertEqual(0, run(self.r, "promote")[0])
        self.r.commit({})
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("1 new API lines", out)
        self.assertNotIn("run tools/release/api-gate.sh promote", out)

    def test_new_api_is_compared_per_project(self):
        self.r.commit({**self.files("0.2.0"), **self.project(SVC, ["Kiln.Shared"])}, tag="v1")
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.Shared"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{API}/PublicAPI.Shipped.txt: 1 added", out)

    def test_a_project_without_an_old_record_counts_only_its_unshipped_additions(self):
        self.r.commit({f"{API}/Mods.cs": MODS_CS}, tag="v1")
        self.r.commit(self.project(API, ["Kiln.A"]))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.A.New() -> void", "[KILNX001]Kiln.Lab"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{API}/PublicAPI.Unshipped.txt: 1 added", out)

    def test_new_api_with_a_higher_version_passes_whatever_part_rose(self):
        self.r.commit(self.files("0.2.0"), tag="v1")
        for v in ("0.2.1", "0.3.0"):
            self.r.commit(self.files(v, ["Kiln.A.New() -> void"]))
            self.assertEqual(0, run(self.r, "version-rule", "v1")[0], v)
        self.r.commit(self.release("0.2.69", ["Kiln.A", const("0.2.69")]), tag="last0")
        self.r.commit(self.release("1.0.0", ["Kiln.A", const("1.0.0")], ["Kiln.A.New() -> void"]))
        self.assertEqual(0, run(self.r, "version-rule", "last0")[0])

    def test_a_lower_version_is_refused(self):
        self.r.commit(self.files("0.3.0"), tag="v1")
        self.r.commit(self.files("0.2.0", ["Kiln.A.New() -> void"]))
        self.assertEqual(1, run(self.r, "version-rule", "v1")[0])

    def test_no_new_api_or_only_experimental_api_needs_no_raise(self):
        self.r.commit(self.files("0.2.0"), tag="v1")
        self.r.commit(self.files("0.2.0"))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])
        self.r.commit(self.files("0.2.0", ["[KILNX001]Kiln.A.Lab() -> void"]))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])

    def test_an_old_tag_without_a_readable_mods_cs_warns_and_passes(self):
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit(self.files("0.2.0", ["Kiln.A.New() -> void"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(0, code, out)
        self.assertIn("WARNING: cannot read the API version", out)

    def test_api_version_reads_a_revision(self):
        self.r.commit(self.files("0.2.0"), tag="v1")
        self.r.commit(self.files("0.4.0"))
        self.assertEqual((0, "0.2.0\n"), run(self.r, "api-version", "v1"))
        self.assertEqual((0, "0.4.0\n"), run(self.r, "api-version"))


class Promote(Base):
    def test_additions_are_sorted_ordinally_with_nullable_first(self):
        self.r.commit(self.project(API, ["Kiln.B", "Kiln.a", "const Kiln.K = \"\uff21\" -> string!"],
                                   ["~Kiln.Old.F -> object", "Kiln.A", "Kiln.Z", "[KILNX001]Kiln.Lab", "Kiln.B.C",
                                    "const Kiln.K = \"\U0001f525\" -> string!"]))
        code, out = run(self.r, "promote")
        self.assertEqual(0, code, out)
        # ordinal: "K" < "[" < "a" < "c" < "~", and by UTF-16 code units a surrogate pair (D83D) before U+FF21
        self.assertEqual(api("Kiln.A", "Kiln.B", "Kiln.B.C", "Kiln.Z", "Kiln.a", "[KILNX001]Kiln.Lab",
                             "const Kiln.K = \"\U0001f525\" -> string!", "const Kiln.K = \"\uff21\" -> string!",
                             "~Kiln.Old.F -> object"),
                         self.r.read(f"{API}/PublicAPI.Shipped.txt"))
        self.assertEqual("#nullable enable\n", self.r.read(f"{API}/PublicAPI.Unshipped.txt"))

    def test_running_it_twice_changes_nothing(self):
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.C", "Kiln.B"]))
        self.assertEqual(0, run(self.r, "promote")[0])
        first = {p: self.r.read(p) for p in (f"{API}/PublicAPI.Shipped.txt", f"{API}/PublicAPI.Unshipped.txt")}
        code, out = run(self.r, "promote")
        self.assertEqual(0, code)
        self.assertIn("nothing pending", out)
        self.assertEqual(first, {p: self.r.read(p) for p in first})

    def test_an_already_shipped_addition_is_not_doubled(self):
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.A"]))
        self.assertEqual(0, run(self.r, "promote")[0])
        self.assertEqual(api("Kiln.A"), self.r.read(f"{API}/PublicAPI.Shipped.txt"))

    def test_an_experimental_line_elsewhere_does_not_let_promote_remove(self):
        # the experimental line is already in Shipped.txt, not beside the *REMOVED* entry in Unshipped.txt
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B", "[KILNX003]Kiln.B"], ["*REMOVED*Kiln.B"]))
        code, out = run(self.r, "promote")
        self.assertEqual(1, code, out)
        self.assertIn("*REMOVED*Kiln.B: a shipped line may not be removed", out)

    def test_removed_of_a_line_now_experimental_deletes_it(self):
        self.r.commit(self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B", "[KILNX003]Kiln.B"]))
        code, out = run(self.r, "promote")
        self.assertEqual(0, code, out)
        self.assertEqual(api("Kiln.A", "[KILNX003]Kiln.B"), self.r.read(f"{API}/PublicAPI.Shipped.txt"))

    def test_removed_of_an_experimental_line_deletes_it(self):
        self.r.commit(self.project(API, ["Kiln.A", "[KILNX003]Kiln.Lab"], ["*REMOVED*[KILNX003]Kiln.Lab"]))
        self.assertEqual(0, run(self.r, "promote")[0])
        self.assertEqual(api("Kiln.A"), self.r.read(f"{API}/PublicAPI.Shipped.txt"))

    def test_removed_of_a_shipped_line_is_refused_and_nothing_is_written(self):
        files = {**self.project(SVC, ["Kiln.Chat"], ["Kiln.Chat.New"]),
                 **self.project(API, ["Kiln.A", "Kiln.B"], ["*REMOVED*Kiln.B"])}
        self.r.commit(files)
        code, out = run(self.r, "promote")
        self.assertEqual(1, code, out)
        self.assertIn("*REMOVED*Kiln.B: a shipped line may not be removed", out)
        for p, text in files.items():
            self.assertEqual(text, self.r.read(p), p)

    def test_if_same_as_skips_when_the_working_tree_differs(self):
        self.r.commit(self.project(API, ["Kiln.A"], ["Kiln.B"]), tag="v2")
        self.r.put({f"{API}/PublicAPI.Unshipped.txt": api("Kiln.B", "Kiln.C")})
        code, out = run(self.r, "promote", "--if-same-as", "v2")
        self.assertEqual(3, code, out)
        self.assertIn(f"{API}/PublicAPI.Unshipped.txt", out)
        self.assertEqual(api("Kiln.A"), self.r.read(f"{API}/PublicAPI.Shipped.txt"))
        self.r.put({f"{API}/PublicAPI.Unshipped.txt": api("Kiln.B")})
        self.assertEqual(0, run(self.r, "promote", "--if-same-as", "v2")[0])
        self.assertEqual(api("Kiln.A", "Kiln.B"), self.r.read(f"{API}/PublicAPI.Shipped.txt"))


class BumpApi(Base):
    THREE = ("managed/Kiln.Api/Mods.cs", "managed/Kiln.Sdk/Sdk/Kiln.Version.props", "crates/kiln-manage/src/profile.rs")

    @staticmethod
    def real(rel):
        """The real file as it is, its API version set to 0.2.0 (the value these tests start from, whatever the tree's),
        and the final 0.x API unset in its three places (as before the move to 1.0)."""
        text = (REPO / rel).read_text(encoding="utf-8")
        if rel in FINAL_PATHS:
            return with_final(rel, text, None)
        for rx, value in ((ag.CONST_RE, "0.2.0"), (ag.PROPS_RE, "0.2"), (ag.PROFILE_RE, "0.2.0")):
            text = rx.sub(lambda m, v=value: m.group(1) + v + m.group(3), text, count=1)
        return text

    def setUp(self):
        super().setUp()
        for rel in self.THREE + FINAL_PATHS:  # copies of the real files: the edits must fit them as they are
            (self.r.root / rel).parent.mkdir(parents=True, exist_ok=True)
            (self.r.root / rel).write_bytes(self.real(rel).encode("utf-8"))
        self.r.put({**self.project(API, [const("0.2.0")]), f"{API}/Kiln.Api.csproj": "<Project />\n",
                    "docs/kiln/modding/manifest.md": "Today's API: `Kiln.Mods.ApiVersion` = 0.2.0.\nSET 0.2.0-dev\n",
                    "docs/kiln/release-notes/x.md": "mod API 0.2.0\n"})
        self.r.commit({})

    def state(self):
        mods, props, prof = (self.r.read(p) for p in self.THREE)
        return (ag.CONST_RE.search(mods).group(2), ag.PROPS_RE.search(props).group(2), ag.PROFILE_RE.search(prof).group(2))

    def test_the_real_files_are_found(self):
        self.assertEqual(("0.2.0", "0.2", "0.2.0"), self.state())

    def test_default_is_the_next_minor_and_doc_lines_are_printed(self):
        before = {p: self.r.read(p) for p in self.THREE}
        code, out = run(self.r, "bump-api")
        self.assertEqual(0, code, out)
        self.assertEqual(("0.3.0", "0.3", "0.3.0"), self.state())
        self.assertIn("docs/kiln/modding/manifest.md:1:", out)
        self.assertNotIn("release-notes", out)
        self.assertNotIn("SET 0.2.0-dev", out)
        # only the version text changed in each file
        for p in self.THREE:
            diff = [(a, b) for a, b in zip(before[p].splitlines(), self.r.read(p).splitlines()) if a != b]
            self.assertEqual(1, len(diff), p)
        # what the other readers parse still matches (tools/package/stage.sh, crates/kiln-manage/tests/profiles.rs)
        self.assertEqual("0.3.0", ag.API_RE.search(self.r.read(self.THREE[0])).group(1))

    def test_bump_keeps_both_gates_sound_for_two_releases(self):
        for carrier in (ag.SHIPPED, ag.UNSHIPPED):
            with self.subTest(carrier=carrier):
                self.r.put({p: self.real(p) for p in self.THREE})
                const = 'const Kiln.Mods.ApiVersion = "0.2.0" -> string!'
                self.r.commit(self.project(API, ["Kiln.A", const] if carrier == ag.SHIPPED else ["Kiln.A"],
                                           [const] if carrier == ag.UNSHIPPED else []))
                for release, version in enumerate(("0.3.0", "0.4.0"), 1):
                    tag = f"{carrier}-v{release}"
                    self.r.git("tag", tag)
                    entries = ag.lines(self.r.read(f"{API}/{ag.UNSHIPPED}"))
                    self.r.put({f"{API}/{ag.UNSHIPPED}": api(*entries, f"Kiln.A.New{release}() -> void")})
                    code, out = run(self.r, "bump-api")
                    self.assertEqual(0, code, out)
                    self.assertIn(f'const Kiln.Mods.ApiVersion = "{version}" -> string!',
                                  self.r.read(f"{API}/{carrier if release == 1 else ag.SHIPPED}"))
                    self.r.commit({})
                    for args in (("removed", tag), ("record",), ("version-rule", tag), ("promote",)):
                        code, out = run(self.r, *args)
                        self.assertEqual(0, code, f"{args}: {out}")
                    self.r.commit({})
                    for args in (("removed", tag), ("record",)):
                        code, out = run(self.r, *args)
                        self.assertEqual(0, code, f"after promote {args}: {out}")

    def test_const_value_replacement_is_allowed_in_all_record_commands(self):
        old = 'const Kiln.Mods.ApiVersion = "0.2.0" -> string!'
        new = 'const Kiln.Mods.ApiVersion = "0.3.0" -> string!'
        self.r.commit(self.project(API, [old]), tag="v1")
        self.r.commit(self.project(API, [old], ["*REMOVED*" + old, new]))
        for args in (("removed", "v1"), ("record",), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
        self.assertEqual(api(new), self.r.read(f"{API}/{ag.SHIPPED}"))

    def test_only_the_exact_api_version_const_value_may_change(self):
        old = 'const Kiln.Mods.ApiVersion = "0.2.0" -> string!'
        for new in ('const Kiln.Mods.ApiVersion = "0.3.0" -> string',
                    'const Kiln.Mods.ApiVersion = "0.3.0" -> object!',
                    'const Kiln.Other.ApiVersion = "0.3.0" -> string!',
                    'static Kiln.Mods.ApiVersion.get -> string!', ""):
            with self.subTest(new=new):
                self.r.commit(self.project(API, [old], ["*REMOVED*" + old, new]))
                for args in (("record",), ("promote",)):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, f"{args}: {out}")

    def test_bump_preserves_other_const_lines_and_line_endings(self):
        old = 'const Kiln.Mods.ApiVersion = "0.2.0" -> string!'
        other = 'const Kiln.Other.Version = "0.2.0" -> string!'
        p = self.r.root / API / ag.SHIPPED
        p.write_bytes(api(old, other).replace("\n", "\r\n").encode())
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.assertEqual(api(old.replace('"0.2.0"', '"0.3.0"'), other).replace("\n", "\r\n").encode(),
                         p.read_bytes())

    def test_an_explicit_version_and_a_patch_version(self):
        self.assertEqual(0, run(self.r, "bump-api", "0.2.1")[0])
        self.assertEqual(("0.2.1", "0.2.1", "0.2.1"), self.state())
        self.assertEqual(0, run(self.r, "bump-api", "0.5.0")[0])
        self.assertEqual(("0.5.0", "0.5", "0.5.0"), self.state())

    def test_refuses_a_version_that_is_not_higher(self):
        for v in ("0.2.0", "0.1.9"):
            code, out = run(self.r, "bump-api", v)
            self.assertEqual(1, code, v)
            self.assertIn("not higher", out)
        self.assertEqual(2, run(self.r, "bump-api", "0.3.0-dev.1")[0])
        self.assertEqual(("0.2.0", "0.2", "0.2.0"), self.state())

    def test_a_new_major_needs_major(self):
        code, out = run(self.r, "bump-api", "1.0.0")
        self.assertEqual(1, code)
        self.assertIn("--major", out)
        # whether a mod that names API 0.x loads on 1.x is the host's rule (the 0.x bridge), not a blanket break
        self.assertNotIn("breaks every mod", out)
        self.assertIn("Kiln.Host", out)
        self.assertEqual(("0.2.0", "0.2", "0.2.0"), self.state())
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.assertEqual(("1.0.0", "1.0", "1.0.0"), self.state())

    def test_the_move_to_1_0_and_a_1_x_release_keep_every_gate_sound(self):
        # the real flow on the real files: a 0.x release, registry lines graduated (*REMOVED*[KILNX031]x + x) with the
        # major bump, the 1.0 release and its promote, then a 1.1 release; then a stable line made experimental is refused
        reg = "Kiln.Reg.Get() -> int"
        self.r.commit({**self.project(API, ["Kiln.A", const("0.2.0"), "[KILNX031]" + reg]),
                       f"{API}/Kiln.Api.csproj": "<Project />\n"}, tag="v0.2")
        self.r.put({f"{API}/{ag.UNSHIPPED}": api("*REMOVED*[KILNX031]" + reg, reg)})
        code, out = run(self.r, "bump-api", "--major")
        self.assertEqual(0, code, out)
        self.r.commit({}, tag="v1.0")
        for args in (("removed", "v0.2"), ("record",), ("version-rule", "v0.2"), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
        self.assertEqual(api("Kiln.A", reg, const("1.0.0")), self.r.read(f"{API}/{ag.SHIPPED}"))
        self.r.commit({})
        for args in (("removed", "v0.2"), ("removed", "v1.0"), ("record",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"after promote {args}: {out}")
        self.r.put({f"{API}/{ag.UNSHIPPED}": api("Kiln.B")})
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.r.commit({}, tag="v1.1")
        for args in (("removed", "v1.0"), ("record",), ("version-rule", "v1.0"), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"1.1 {args}: {out}")
        self.r.commit({})
        self.r.commit({f"{API}/{ag.UNSHIPPED}": api("*REMOVED*" + reg, "[KILNX038]" + reg)})
        for args in (("removed", "v1.1"), ("removed", "v1.0"), ("record",), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"made experimental {args}: {out}")
            self.assertIn("made experimental ([KILNX038])", out)

    # ---- the final 0.x API (the 0.x bridge's cutoff): recorded by the move out of 0.x, kept by every later bump

    def finals(self):
        return tuple(final_of(self.r.root, p) for p in FINAL_PATHS)

    def set_finals(self, *values):
        """Write the three places with these values (one value: all three)."""
        for p, v in zip(FINAL_PATHS, values * 3 if len(values) == 1 else values):
            self.r.put({p: with_final(p, self.r.read(p), v)})

    def snapshot(self):
        paths = self.THREE + FINAL_PATHS + (f"{API}/{ag.SHIPPED}", f"{API}/{ag.UNSHIPPED}")
        return {p: (self.r.root / p).read_bytes() for p in paths if (self.r.root / p).exists()}

    def test_the_move_to_1_0_records_the_final_0x_api_in_its_three_places(self):
        self.assertEqual(0, run(self.r, "bump-api", "0.2.69")[0])
        before = {p: self.r.read(p) for p in FINAL_PATHS}
        self.assertEqual((None, None, None), self.finals(), "0.x bumps leave it unset")
        code, out = run(self.r, "bump-api", "--major")
        self.assertEqual(0, code, out)
        self.assertEqual(("1.0.0", "1.0", "1.0.0"), self.state())
        self.assertEqual(("0.2.69",) * 3, self.finals())
        self.assertIn("0.2.69", out)
        for p in FINAL_PATHS:  # only the declaration changed
            diff = [(a, b) for a, b in zip(before[p].splitlines(), self.r.read(p).splitlines()) if a != b]
            self.assertEqual(1, len(diff), p)
            self.assertEqual(len(before[p].splitlines()), len(self.r.read(p).splitlines()), p)

    def test_stable_bumps_refuse_missing_stale_or_duplicate_carriers_before_writing(self):
        s, u = f"{API}/{ag.SHIPPED}", f"{API}/{ag.UNSHIPPED}"
        for stamp, args in (("0.2.0", ("--major",)), ("1.0.0", ())):
            before = self.snapshot()
            for change in ({s: None}, {u: None}, {s: api()}, {s: api(const("0.1.0"))},
                           {s: api(const(stamp), const(stamp))}, {u: api(const(stamp))}):
                with self.subTest(stamp=stamp, change=change):
                    self.r.put(change)
                    edited = self.snapshot()
                    code, out = run(self.r, "bump-api", *args)
                    self.assertEqual(1, code, out)
                    self.assertEqual(edited, self.snapshot())
                self.r.put({p: text.decode() for p, text in before.items()})
            if args:
                self.assertEqual(0, run(self.r, "bump-api", *args)[0])
                self.r.commit({})

    def test_bump_refuses_an_invalid_runtime_version_or_commented_out_stamp(self):
        before = self.snapshot()
        for bad in ("01.0.0", "1.2147483648.0", "1.０.0"):
            self.r.put({p: text.decode() for p, text in before.items()})
            with self.subTest(bad=bad):
                code, out = run(self.r, "bump-api", bad, "--major")
                self.assertNotEqual(0, code, out)
                self.assertEqual(before, self.snapshot())
        for p, token in ((ag.MODS_CS, "public const string ApiVersion"), (ag.PROFILE_RS, "pub const KILN_API"),
                         (FINAL_PATHS[0], "public const string? FinalZeroApi"), (FINAL_PATHS[1], "pub const FINAL_ZERO_API")):
            self.r.put({k: text.decode() for k, text in before.items()})
            with self.subTest(p=p):
                self.r.put({p: self.r.read(p).replace(token, "// " + token)})
                edited = self.snapshot()
                code, out = run(self.r, "bump-api", "--major")
                self.assertNotEqual(0, code, out)
                self.assertEqual(edited, self.snapshot())

    def test_bump_cannot_edit_a_comment_or_leave_a_different_stamp_for_packaging(self):
        before = self.snapshot()
        cs = self.r.read(ag.MODS_CS)
        props = self.r.read(ag.VERSION_PROPS)
        rs = self.r.read(FINAL_PATHS[1])
        js = self.r.read(FINAL_PATHS[2])
        for p, content in (
                (ag.MODS_CS, '// ApiVersion = "0.2.0"\n' + cs),
                (ag.MODS_CS, 'const string OtherApiVersion = "0.2.68";\n' + cs),
                (ag.VERSION_PROPS, props.replace("<KilnModApiVersion>0.2</KilnModApiVersion>",
                                                 "<!-- <KilnModApiVersion>0.2</KilnModApiVersion> -->")),
                (FINAL_PATHS[1], "/*\n" + rs + "\n*/\n"),
                (FINAL_PATHS[2], js.replace('"finalZeroApi": null', '"finalZeroApi": 0, "finalZeroApi": null'))):
            self.r.put({k: text.decode() for k, text in before.items()})
            self.r.put({p: content})
            edited = self.snapshot()
            with self.subTest(p=p):
                code, out = run(self.r, "bump-api", "--major")
                self.assertNotEqual(0, code, out)
                self.assertEqual(edited, self.snapshot())

    def test_a_rollback_to_0x_cannot_reopen_the_cutover(self):
        before = self.snapshot()
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.r.commit({})
        for args in (("bump-api", "--major"), ("bump-api",), ("record", "--worktree"), ("promote",)):
            self.r.put({p: text.decode() for p, text in before.items()})
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertEqual(before, self.snapshot())

    def test_a_cutover_cannot_drop_head_history_to_lower_the_cutoff(self):
        path = ag.apihistory.LEDGER
        self.r.commit({path: "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Api\tKiln.A\t0.2.0-dev.26\t0.2.1\n"})
        self.r.put({path: None})
        before = self.snapshot()
        code, out = run(self.r, "bump-api", "--major")
        self.assertEqual(1, code, out)
        self.assertIn("0.2.1", out)
        self.assertEqual(before, self.snapshot())

    def test_bump_must_not_change_only_a_debug_or_test_stamp(self):
        original = self.snapshot()
        for path in (ag.MODS_CS, ag.PROFILE_RS, *FINAL_PATHS[:2]):
            self.r.put({p: text.decode() for p, text in original.items()})
            self.r.put({path: conditional(path, self.r.read(path))})
            before = self.snapshot()
            with self.subTest(path=path):
                code, out = run(self.r, "bump-api", "--major")
                self.assertNotEqual(0, code, out)
                self.assertEqual(before, self.snapshot())

    def test_bump_refuses_overridden_or_conditional_sdk_properties(self):
        props = self.r.read(ag.VERSION_PROPS)
        original = self.snapshot()
        for changed in (props.replace("</PropertyGroup>",
                                      "<kilnmodapiversion>0.2</kilnmodapiversion></PropertyGroup>"),
                        props.replace("<PropertyGroup>", '<PropertyGroup Condition="false">')):
            self.r.put({k: text.decode() for k, text in original.items()})
            self.r.put({ag.VERSION_PROPS: changed})
            before = self.snapshot()
            with self.subTest(props=changed):
                code, out = run(self.r, "bump-api", "--major")
                self.assertNotEqual(0, code, out)
                self.assertEqual(before, self.snapshot())

    def test_a_bump_must_change_the_active_sdk_property(self):
        # Both literals start equal. The exact spelling the writer matches is in a comment.
        path = ag.VERSION_PROPS
        tag = "<KilnModApiVersion>0.2</KilnModApiVersion>"
        self.r.put({path: self.r.read(path).replace(tag, f"<!-- {tag} -->\n    {tag.lower()}")})
        before = self.snapshot()
        code, out = run(self.r, "bump-api", "--major")
        self.assertNotEqual(0, code, out)
        self.assertEqual(before, self.snapshot())

    def test_the_move_to_1_0_refuses_a_missing_or_unsound_place_and_writes_nothing(self):
        cases = [(f"{p} missing", {p: None}) for p in FINAL_PATHS]
        cs, rs, js = (self.r.read(p) for p in FINAL_PATHS)
        cases += [
            ("two declarations", {FINAL_PATHS[0]: cs + "\n    public const string? FinalZeroApi = null;\n"}),
            ("not JSON", {FINAL_PATHS[2]: js.replace('"finalZeroApi": null,', '"finalZeroApi": null,,')}),
            ("disagree", {FINAL_PATHS[1]: with_final(FINAL_PATHS[1], rs, "0.1.0")}),
            ("another value recorded", {p: with_final(p, self.r.read(p), "0.1.9") for p in FINAL_PATHS}),
            ("not a 0.x release", {p: with_final(p, self.r.read(p), "1.0.0") for p in FINAL_PATHS}),
        ]
        for name, change in cases:
            with self.subTest(name):
                self.r.put({p: self.real(p) for p in FINAL_PATHS})
                self.r.put(change)
                before = self.snapshot()
                code, out = run(self.r, "bump-api", "--major")
                self.assertEqual(1, code, out)
                self.assertIn("final 0.x", out)
                self.assertEqual(before, self.snapshot(), "nothing written")
        # recorded already with this very stamp: the move keeps it
        self.r.put({p: self.real(p) for p in FINAL_PATHS})
        self.set_finals("0.2.0")
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.assertEqual(("0.2.0",) * 3, self.finals())

    def test_0x_bumps_and_checkouts_without_the_places_work_as_before(self):
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.assertEqual((None, None, None), self.finals())
        self.r.put({p: None for p in FINAL_PATHS})  # a checkout from before the 0.x bridge
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.assertEqual(("0.4.0", "0.4", "0.4.0"), self.state())
        self.r.put({FINAL_PATHS[1]: "pub struct SemVersion;\n"})  # semver.rs alone predates the bridge
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.assertEqual(0, run(self.r, "record", "--worktree")[0])

    def test_an_extra_zero_patch_keeps_an_explicit_cutoff_in_sync_until_cutover(self):
        self.set_finals("0.1.9")
        before = self.snapshot()
        code, out = run(self.r, "bump-api", "0.2.1")
        self.assertEqual(1, code, out)
        self.assertEqual(before, self.snapshot())
        self.set_finals("0.2.0")
        self.r.commit({}, tag="prev")
        code, out = run(self.r, "bump-api", "0.2.1")
        self.assertEqual(0, code, out)
        self.assertEqual(("0.2.1",) * 3, self.finals())
        self.r.commit({}, tag="last0")
        for args in (("record",), ("version-rule", "prev"), ("bump-api", "--major"),
                     ("removed", "last0", "--worktree")):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, out)
        self.assertEqual(("0.2.1",) * 3, self.finals())

    def test_an_extra_zero_patch_cannot_leave_a_partial_cutoff_or_stale_carrier(self):
        self.set_finals("0.2.0")
        self.r.commit({}, tag="last0")
        original = self.snapshot()
        for change in ({FINAL_PATHS[2]: None},
                       {FINAL_PATHS[1]: with_final(FINAL_PATHS[1], self.r.read(FINAL_PATHS[1]), None)},
                       {f"{API}/{ag.SHIPPED}": api(const("0.1.9"))}):
            self.r.put({p: text.decode() for p, text in original.items()})
            self.r.put(change)
            before = self.snapshot()
            for args in (("record", "--worktree"), ("removed", "last0", "--worktree"),
                         ("version-rule", "last0", "--worktree"), ("promote",), ("bump-api", "0.2.1")):
                with self.subTest(path=list(change), args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    if f"{API}/{ag.SHIPPED}" not in change:
                        self.assertIn("final 0.x API", out)
                        self.assertNotIn("the 1.0 rule applies", out)
                    self.assertEqual(before, self.snapshot())

    def test_a_later_1x_bump_keeps_the_final_0x_api(self):
        self.r.commit(self.project(API, ["Kiln.A", const("0.2.0")]), tag="v0.2")
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.r.commit({}, tag="v1.0")
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.assertEqual(("0.2.0",) * 3, self.finals())
        for name, values in (("lost", (None,)), ("one changed", ("0.2.0", "0.1.0", "0.2.0")),
                             ("one corrupt", ("0.2", "0.2.0", "0.2.0")), ("all three changed", ("0.1.0",))):
            with self.subTest(name):
                self.r.git("checkout", "-q", "--", ".")
                self.set_finals(*values)
                before = self.snapshot()
                code, out = run(self.r, "bump-api")
                self.assertEqual(1, code, out)
                self.assertIn("final 0.x", out)
                self.assertEqual(before, self.snapshot(), "nothing written")
        # all three changed and committed: bump-api's baseline is HEAD, so the release gate holds it against the last
        # release (removed, version-rule and record refuse; tools/release/release.sh runs the first two)
        self.r.git("checkout", "-q", "--", ".")
        self.set_finals("0.1.0")
        self.r.commit({})
        self.assertEqual(0, run(self.r, "bump-api")[0])
        self.r.commit({})
        for args in (("removed", "v1.0"), ("version-rule", "v1.0")):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"{args}: {out}")
            self.assertIn("final 0.x API changed from 0.2.0", out)
        # a new major later keeps it too
        self.set_finals("0.2.0")
        self.r.commit({})
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.assertEqual(("0.2.0",) * 3, self.finals())

    def test_the_gate_holds_the_final_0x_api_at_and_after_the_move(self):
        self.r.commit(self.project(API, ["Kiln.A", const("0.2.0")]), tag="v0.2")
        self.r.put({f"{API}/{ag.UNSHIPPED}": api("Kiln.B")})
        self.assertEqual(0, run(self.r, "bump-api", "--major")[0])
        self.r.commit({})
        for args in (("removed", "v0.2"), ("record",), ("version-rule", "v0.2")):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
        # 1.0 without the record (Mods.cs raised by hand, or the places reverted): refused
        self.set_finals(None)
        self.r.commit({})
        for args in (("removed", "v0.2"), ("record",), ("version-rule", "v0.2"), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"{args}: {out}")
            self.assertIn("final 0.x API is not recorded", out)
        # below the last 0.x release's API: mods built for it would no longer load
        self.set_finals("0.1.0")
        self.r.commit({})
        code, out = run(self.r, "version-rule", "v0.2")
        self.assertEqual(1, code, out)
        self.assertIn("below", out)
        # one place missing at 1.x
        self.set_finals("0.2.0")
        self.r.commit({FINAL_PATHS[2]: None})
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn(FINAL_PATHS[2], out)

    def test_refuses_when_the_three_places_disagree(self):
        p = self.r.root / self.THREE[2]
        p.write_text(p.read_text(encoding="utf-8").replace('KILN_API: &str = "0.2.0"', 'KILN_API: &str = "0.1.0"'),
                     encoding="utf-8")
        code, out = run(self.r, "bump-api")
        self.assertEqual(1, code)
        self.assertIn("disagree", out)
        self.assertEqual("0.2.0", ag.CONST_RE.search(self.r.read(self.THREE[0])).group(2))


SEND = "Kiln.Chat.Send() -> void"
MARKED = "[KILNX038]" + SEND
CHAT_CSPROJ = f"{SVC}/Kiln.Chat.csproj"


class Freeze(Base):
    """The 1.0 rule. From mod API 1.0.0 on (Kiln.Mods.ApiVersion in Mods.cs of either side, or a release of the API
    history ledger) a stable line stays stable: it is not made experimental (the first of the two steps out of the
    promise: made experimental, then removed as a lab line), a forward needs a target whose record has the plain line,
    a shipped assembly stays, and the API version neither goes down nor is unreadable. 0.x keeps its rules."""

    def chat(self, version, shipped=(SEND, "Kiln.Chat.X"), unshipped=()):
        return {**self.project(SVC, list(shipped), list(unshipped)), **self.release(version), CHAT_CSPROJ: "<Project />\n"}

    def made_experimental(self, version):
        return self.chat(version, unshipped=["*REMOVED*" + SEND, MARKED])

    def promoted(self, version):
        # the same pair after promote: the experimental line stands in Shipped.txt in place of the plain one
        return self.chat(version, shipped=[MARKED, "Kiln.Chat.X"])

    def assert_unchanged(self, files):
        for p, text in files.items():
            if text is not None:
                self.assertEqual(text, self.r.read(p), p)

    # ---- the loophole: a stable line made experimental, then removed as a lab line

    def test_made_experimental_after_1_0_is_refused_by_every_command(self):
        self.r.commit(self.chat("1.0.0"), tag="v1")
        files = self.made_experimental("1.1.0")
        self.r.commit(files)
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{SVC}/PublicAPI.Unshipped.txt: removed: {SEND} (made experimental ([KILNX038])", out)
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn(f"{SVC}/PublicAPI.Unshipped.txt: *REMOVED*{SEND}: made experimental ([KILNX038])", out)
        code, out = run(self.r, "promote")
        self.assertEqual(1, code, out)
        self.assertIn("made experimental ([KILNX038])", out)
        self.assert_unchanged(files)

    def test_the_promoted_pair_and_the_working_tree_are_refused_too(self):
        self.r.commit(self.chat("1.0.0"), tag="v1")
        self.r.commit(self.promoted("1.1.0"))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn(f"{SVC}/PublicAPI.Shipped.txt: removed: {SEND} (made experimental ([KILNX038])", out)
        # not committed: tools/check.sh's record --worktree and release.sh --worktree read the working tree
        self.r.commit(self.chat("1.1.0"))
        self.r.put(self.made_experimental("1.1.0"))
        self.assertEqual(0, run(self.r, "removed", "v1")[0], "HEAD has no change")
        self.assertEqual(0, run(self.r, "record")[0], "HEAD has no change")
        for args in (("removed", "v1", "--worktree"), ("version-rule", "v1", "--worktree"), ("record", "--worktree")):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"{args}: {out}")
            self.assertIn("made experimental ([KILNX038])", out)

    def test_the_move_to_1_0_is_held_to_the_rule(self):
        # tag to tag across the cut: the last 0.x release -> the 1.0.0 candidate
        self.r.commit(self.chat("0.2.69"), tag="v0")
        self.r.commit(self.made_experimental("1.0.0"))
        for args in (("removed", "v0"), ("version-rule", "v0"), ("record",), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"{args}: {out}")
            self.assertIn("made experimental ([KILNX038])", out)

    def test_a_whole_assembly_made_experimental_and_dropped_is_refused(self):
        self.r.commit(self.chat("1.0.0"), tag="v1")
        self.r.commit(self.chat("1.1.0", shipped=[MARKED, "[KILNX038]Kiln.Chat.X"]))
        code, out = run(self.r, "removed", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("removed: Kiln.Chat.X (made experimental ([KILNX038])", out)
        self.r.commit({f"{SVC}/PublicAPI.Shipped.txt": None, f"{SVC}/PublicAPI.Unshipped.txt": None})
        for cmd in ("removed", "version-rule"):
            code, out = run(self.r, cmd, "v1")
            self.assertEqual(1, code, out)
            self.assertIn("removed: Kiln.Chat.X", out)

    def test_a_shipped_assembly_stays(self):
        self.r.commit(self.chat("1.0.0"), tag="v1")
        renamed = "<Project><PropertyGroup><AssemblyName>Kiln.Talk</AssemblyName></PropertyGroup></Project>\n"
        commented = renamed.replace("<Project>", "<Project><!-- <AssemblyName>Kiln.Chat</AssemblyName> -->")
        for change, why in (({CHAT_CSPROJ: None}, "no .csproj"), ({CHAT_CSPROJ: renamed}, "builds Kiln.Talk"),
                            ({CHAT_CSPROJ: commented}, "builds Kiln.Talk")):
            with self.subTest(why=why):
                self.r.commit({**self.chat("1.0.0"), **change})
                code, out = run(self.r, "removed", "v1")
                self.assertEqual(1, code, out)
                self.assertIn("Kiln.Chat", out)
                self.assertIn(why, out)
        # 0.x: the record is what the gate compares, as before
        self.r.commit(self.chat("0.2.69"), tag="v0")
        self.r.commit({**self.chat("0.2.69"), CHAT_CSPROJ: None})
        code, out = run(self.r, "removed", "v0")
        self.assertEqual(0, code, out)

    def test_msbuild_properties_are_case_insensitive(self):
        self.r.commit(self.chat("0.2.69"), tag="last0")
        for prop, path in (("<assemblyname>Kiln.Talk</assemblyname>", CHAT_CSPROJ),
                           ("<KilnModApiVersion>1.0</KilnModApiVersion>"
                            "<kilnmodapiversion>0.2.69</kilnmodapiversion>", ag.VERSION_PROPS)):
            self.r.commit({**self.chat("1.0.0"), path: f"<Project><PropertyGroup>{prop}</PropertyGroup></Project>"})
            for cmd in ("removed", "version-rule"):
                with self.subTest(path=path, cmd=cmd):
                    code, out = run(self.r, cmd, "last0")
                    self.assertEqual(1, code, out)
                    self.assertIn("Kiln.Talk" if path == CHAT_CSPROJ else "stamps disagree", out)

    def test_an_incomplete_baseline_cannot_erase_a_released_line_or_assembly(self):
        for version in ("0.2.69", "1.0.0"):
            for path in (f"{SVC}/{ag.SHIPPED}", CHAT_CSPROJ):
                old = self.chat(version, [], [SEND])
                self.r.commit({**old, path: None})
                kept = [SEND] if path == CHAT_CSPROJ else []
                self.r.commit({**self.chat("1.1.0", kept), CHAT_CSPROJ: None, f"{SVC}/Other.csproj": "<Project />"})
                for cmd in ("removed", "version-rule"):
                    with self.subTest(version=version, path=path, cmd=cmd):
                        code, out = run(self.r, cmd, "HEAD^")
                        self.assertEqual(1, code, out)
                        self.assertIn(SVC, out)
                self.r.put({f"{SVC}/Other.csproj": None})

    def test_a_partial_rollback_at_the_release_baseline_does_not_disable_the_guard(self):
        self.r.commit({**self.chat("1.0.0"), **mods("0.2.69")}, tag="broken")
        self.r.commit(self.made_experimental("0.2.70"))
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "broken")
                self.assertEqual(1, code, out)
                self.assertIn("broken", out)

    def test_an_invalid_pending_removal_at_a_stable_tag_cannot_become_the_new_baseline(self):
        self.r.commit(self.made_experimental("1.0.0"), tag="bad")
        self.r.commit(self.chat("1.1.0", ["Kiln.Chat.X"]))
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "bad")
                self.assertEqual(1, code, out)
                self.assertIn("made experimental", out)
                self.assertIn("bad", out)

    # ---- what stays allowed

    def test_graduation_lab_lines_and_new_api_pass(self):
        reg, lab = "[KILNX031]Kiln.Chat.Reg() -> void", "[KILNX001]Kiln.Chat.Lab() -> void"
        self.r.commit(self.chat("1.0.0", shipped=[SEND, reg, lab]), tag="v1")
        self.r.commit(self.chat("1.1.0", shipped=[SEND, reg, lab],
                                unshipped=["*REMOVED*" + reg, "Kiln.Chat.Reg() -> void", "*REMOVED*" + lab,
                                           "Kiln.Chat.New() -> void"]))
        for args in (("removed", "v1"), ("record",), ("version-rule", "v1"), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
        self.assertEqual(api("Kiln.Chat.New() -> void", "Kiln.Chat.Reg() -> void", SEND),
                         self.r.read(f"{SVC}/PublicAPI.Shipped.txt"))
        self.r.commit({})
        for args in (("removed", "v1"), ("record",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"after promote {args}: {out}")

    def test_0x_keeps_its_rules_and_a_0x_lab_line_may_go_at_the_move(self):
        self.r.commit(self.chat("0.2.68"), tag="a")
        self.r.commit(self.made_experimental("0.2.69"), tag="b")
        for args in (("removed", "a"), ("record",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
            self.assertIn("allowed (made experimental ([KILNX038]))", out)
        self.r.commit(self.promoted("0.2.69"), tag="c")
        self.assertEqual(0, run(self.r, "removed", "b")[0])
        # experimental at the last 0.x release: outside the 1.0 promise, so it may go at the move or after it
        self.r.commit(self.chat("1.0.0", shipped=["Kiln.Chat.X"]), tag="d")
        for old in ("b", "c"):
            code, out = run(self.r, "removed", old)
            self.assertEqual(0, code, f"{old}: {out}")
        # a span from an older tag judges by that tag (release.sh compares with the previous release): plain at a
        code, out = run(self.r, "removed", "a", "d")
        self.assertEqual(1, code, out)
        self.assertIn("removed: " + SEND, out)

    def test_the_last_zero_release_may_already_record_its_own_cutoff(self):
        # Both ApiRequirementTests and kiln-manage's api_requirement accept the final
        # 0.x stamp as its own cutoff. Its tag still carries the pending 0.x edits.
        self.r.commit(self.chat("0.2.68"), tag="prev")
        last = self.made_experimental("0.2.69")
        for path in FINAL_PATHS:
            last[path] = with_final(path, last[path], "0.2.69")
        self.r.commit(last, tag="last0")
        for args in (("record", "--worktree"), ("removed", "prev"), ("version-rule", "prev"),
                     ("promote", "--if-same-as", "last0")):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(0, code, out)
        code, out = run(self.r, "bump-api", "--major")
        self.assertEqual(0, code, out)
        self.r.commit({}, tag="cut")
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "last0", "cut")
                self.assertEqual(0, code, out)
            with self.subTest(rollback=cmd):
                code, out = run(self.r, cmd, "cut", "last0")
                self.assertEqual(1, code, out)
                self.assertIn("went down", out)

    def test_a_recorded_cutoff_does_not_excuse_a_partial_rollback(self):
        files = self.chat("0.2.69")
        for path in FINAL_PATHS:
            files[path] = with_final(path, files[path], "0.2.69")
        for change in (mods("0.2.68"), {ag.VERSION_PROPS: None}, {ag.PROFILE_RS: None},
                       {f"{API}/{ag.SHIPPED}": api(const("0.2.68"))}):
            self.r.commit({**files, **change})
            with self.subTest(change=change):
                code, out = run(self.r, "record")
                self.assertEqual(1, code, out)

    # ---- forwards

    def moved(self, version, api_shipped, api_unshipped=(), asm="Kiln.Api", api_csproj=True):
        files = {**self.project(SVC, ["Kiln.ItemId", "Kiln.Items.X"],
                                ["*REMOVED*Kiln.ItemId", f"Kiln.ItemId (forwarded, contained in {asm})"]),
                 CHAT_CSPROJ: "<Project />\n", **self.release(version, [const(version), *(api_shipped or ())], api_unshipped)}
        if api_shipped is None:
            del files[f"{API}/{ag.SHIPPED}"], files[f"{API}/{ag.UNSHIPPED}"]
        if not api_csproj:
            del files[f"{API}/Kiln.Api.csproj"]
        return files

    def test_a_forward_to_a_target_that_records_the_plain_line_passes(self):
        self.r.commit({**self.project(SVC, ["Kiln.ItemId", "Kiln.Items.X"]), CHAT_CSPROJ: "<Project />\n",
                       **self.release("1.0.0")}, tag="v1")
        self.r.commit(self.moved("1.1.0", ["Kiln.A"], ["Kiln.ItemId"]))
        for args in (("removed", "v1"), ("record",), ("version-rule", "v1"), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"{args}: {out}")
            if args[0] in ("removed", "record"):
                self.assertIn("forwarded to Kiln.Api", out)
        self.r.commit({})
        for args in (("removed", "v1"), ("record",)):
            code, out = run(self.r, *args)
            self.assertEqual(0, code, f"after promote {args}: {out}")

    def test_a_member_cannot_move_separately_from_its_type(self):
        item, member = "Kiln.ItemId", "Kiln.ItemId.Value.get -> uint"
        other = " (forwarded, contained in Kiln.Game)"
        self.r.commit(self.chat("1.0.0", [item, member]), tag="v1")
        for type_to, member_to in (("", FWD), (FWD, ""), (FWD, other), (FWD, FWD)):
            pending = [line for symbol, dest in ((item, type_to), (member, member_to)) if dest
                       for line in ("*REMOVED*" + symbol, symbol + dest)]
            for promoted in (False, True):
                source = ([item + type_to, member + member_to], []) if promoted else ([item, member], pending)
                self.r.commit({**self.chat("1.1.0", *source), **self.release("1.1.0", [const("1.1.0"), item, member]),
                               **self.project(GAME, [item, member]), f"{GAME}/Kiln.Game.csproj": "<Project />"})
                for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",)):
                    with self.subTest(type_to=type_to, member_to=member_to, promoted=promoted, args=args):
                        code, out = run(self.r, *args)
                        self.assertEqual(0 if type_to == member_to else 1, code, out)
                        if code:
                            self.assertIn(member, out)

    def test_a_nested_type_cannot_move_separately_from_its_enclosing_type(self):
        outer, nested = "Kiln.Events", "Kiln.Events.Diagnostics"
        getter = "static Kiln.Events.Diagnostics.Posts.get -> long"
        self.r.commit(self.chat("1.0.0", [outer, nested, getter]), tag="v1")
        for move in ([nested, getter], [outer], [outer, nested, getter]):
            pending = [line for x in move for line in ("*REMOVED*" + x, x + FWD)]
            self.r.commit({**self.chat("1.1.0", [outer, nested, getter], pending),
                           **self.release("1.1.0", [const("1.1.0"), outer, nested, getter])})
            for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",)):
                with self.subTest(move=move, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(0 if len(move) == 3 else 1, code, out)
                    if code:
                        self.assertIn(nested, out)

    def test_a_forward_without_evidence_is_refused(self):
        self.r.commit({**self.project(SVC, ["Kiln.ItemId", "Kiln.Items.X"]), CHAT_CSPROJ: "<Project />\n",
                       **self.release("1.0.0")}, tag="v1")
        back = "Kiln.ItemId (forwarded, contained in Kiln.Chat)"
        cases = (
            ("only experimental there", self.moved("1.1.0", ["Kiln.A", "[KILNX038]Kiln.ItemId"]), "only as experimental"),
            ("no record there", self.moved("1.1.0", None), "no PublicAPI record"),
            ("missing assembly", self.moved("1.1.0", ["Kiln.A", "Kiln.ItemId"], asm="Kiln.Nowhere"), "no PublicAPI record"),
            ("removed there too", self.moved("1.1.0", ["Kiln.A", "Kiln.ItemId"], ["*REMOVED*Kiln.ItemId", back]),
             "does not have it"),
            ("not there", self.moved("1.1.0", ["Kiln.A"]), "does not have it"),
        )
        for name, files, why in cases:
            with self.subTest(name):
                self.r.commit({f"{API}/PublicAPI.Shipped.txt": None, f"{API}/PublicAPI.Unshipped.txt": None,
                               f"{API}/Kiln.Api.csproj": None})
                self.r.commit(files)
                for args in (("removed", "v1"), ("record",), ("promote",)):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, f"{args}: {out}")
                    self.assertIn(why, out, args)
                self.assert_unchanged(files)

    def test_0x_forwards_to_an_unrecorded_assembly_stay_allowed(self):
        self.r.commit(self.moved("0.2.69", None))
        code, out = run(self.r, "record")
        self.assertEqual(0, code, out)
        self.assertIn("forwarded to Kiln.Api (no PublicAPI record of Kiln.Api to check)", out)

    def test_a_forward_cannot_use_a_line_that_promotion_will_drop(self):
        # Both projects remove and re-add the plain line. Promotion takes removals last,
        # so neither one will have it and the two forwards would be circular.
        item, back = "Kiln.ItemId", "Kiln.ItemId (forwarded, contained in Kiln.Chat)"
        self.r.commit({**self.chat("1.0.0", [item]), **self.release("1.0.0", [item, const("1.0.0")])}, tag="v1")
        files = self.moved("1.1.0", [item], ["*REMOVED*" + item, item, back])
        files[f"{SVC}/{ag.UNSHIPPED}"] += item + "\n"
        self.r.commit(files)
        for args in (("removed", "v1"), ("record",), ("promote",)):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn(item, out)
                self.assert_unchanged(files)

    def test_a_promoted_forward_still_needs_a_plain_target(self):
        files = self.chat("1.0.0", ["Kiln.ItemId" + FWD])
        self.r.commit({**files, **self.release("1.0.0", [const("1.0.0"), "Kiln.ItemId"])}, tag="v1")
        for target in ([], ["[KILNX038]Kiln.ItemId"]):
            self.r.commit(self.release("1.1.0", [const("1.1.0"), *target]))
            for args in (("record",), ("promote",), ("removed", "v1")):
                with self.subTest(target=target, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    self.assertIn("Kiln.ItemId", out)

    def test_a_forward_must_have_one_unambiguous_destination(self):
        item = "Kiln.ItemId"
        self.r.commit(self.chat("1.0.0", [item]), tag="v1")
        game = {**self.project(GAME, [item]), f"{GAME}/Kiln.Game.csproj": "<Project />"}
        for conflict in (item + " (forwarded, contained in Kiln.Game)", "[KILNX038]" + item):
            for promoted in (False, True):
                files = {**game, **self.moved("1.1.0", [item])}
                if promoted:
                    files.update(self.project(SVC, [item + FWD, conflict]))
                else:
                    files[f"{SVC}/{ag.UNSHIPPED}"] += conflict + "\n"
                self.r.commit(files)
                for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",)):
                    with self.subTest(conflict=conflict, promoted=promoted, args=args):
                        code, out = run(self.r, *args)
                        self.assertEqual(1, code, out)
                        self.assertIn(item, out)
                        self.assert_unchanged(files)

    def test_a_second_move_keeps_both_old_assemblies_forwarding_to_the_same_plain_line(self):
        item = "Kiln.ItemId"
        was = item + FWD
        now = item + " (forwarded, contained in Kiln.Game)"
        self.r.commit({**self.chat("1.0.0", [was]), **self.release("1.0.0", [const("1.0.0"), item])}, tag="v1")
        move = {**self.chat("1.1.0", [was], ["*REMOVED*" + was, now]),
                **self.project(GAME, [], [item]), f"{GAME}/Kiln.Game.csproj": "<Project />"}
        # Leaving an unrelated copy in the earlier target does not prove type identity.
        self.r.commit({**move, **self.release("1.1.0", [const("1.1.0"), item])})
        for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",)):
            with self.subTest(split=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
        self.r.commit({**move, **self.release("1.1.0", [const("1.1.0"), item], ["*REMOVED*" + item, now])})
        for args in (("removed", "v1"), ("version-rule", "v1"), ("record",),
                     ("promote", "--if-same-as", "HEAD"), ("removed", "v1", "--worktree"),
                     ("version-rule", "v1", "--worktree")):
            with self.subTest(move=args):
                code, out = run(self.r, *args)
                self.assertEqual(0, code, out)
        self.assertEqual(api(now), self.r.read(f"{SVC}/{ag.SHIPPED}"))

    def test_a_return_to_the_original_assembly_needs_the_reverse_forward(self):
        item = "Kiln.ItemId"
        was = item + FWD
        self.r.commit({**self.chat("1.0.0", [was]), **self.release("1.0.0", [const("1.0.0"), item])}, tag="v1")
        for destination, expected in (("Kiln.Chat", 0), ("Kiln.Game", 1)):
            self.r.commit({**self.chat("1.1.0", [was], ["*REMOVED*" + was, item]),
                           **self.project(GAME, [item]), f"{GAME}/Kiln.Game.csproj": "<Project />",
                           **self.release("1.1.0", [const("1.1.0"), item],
                                          ["*REMOVED*" + item, f"{item} (forwarded, contained in {destination})"])})
            for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",),
                         ("removed", "v1", "--worktree")):
                with self.subTest(destination=destination, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(expected, code, out)

    def test_ambiguous_forward_targets_do_not_prove_a_move(self):
        self.r.commit(self.chat("1.0.0", ["Kiln.ItemId", "Kiln.Items.X"]), tag="v1")
        files = self.moved("1.1.0", ["Kiln.ItemId"])
        fake = f"{GAME}/Renamed.csproj"
        for change in ({**self.project(GAME, ["Kiln.ItemId"]),
                        fake: "<Project><PropertyGroup><AssemblyName>Kiln.Api</AssemblyName></PropertyGroup></Project>"},
                       {f"{API}/Kiln.Api.csproj": None,
                        f"{API}/Other.csproj": "<Project><PropertyGroup Condition=\"'$(OS)'=='Unix'\">"
                                              "<AssemblyName>Kiln.Api</AssemblyName></PropertyGroup></Project>"}):
            self.r.commit({fake: None, f"{GAME}/{ag.SHIPPED}": None, f"{GAME}/{ag.UNSHIPPED}": None, **files, **change})
            for args in (("removed", "v1"), ("record",), ("promote",)):
                with self.subTest(change=change, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    self.assertIn("Kiln.ItemId", out)

    def test_a_stable_carrier_cannot_hide_behind_missing_source_stamps(self):
        files = self.made_experimental("1.0.0")
        self.r.commit({**files, **{k: None for k in (ag.MODS_CS, ag.PROFILE_RS, ag.VERSION_PROPS, *FINAL_PATHS)}})
        for args in (("record",), ("promote",)):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn("made experimental", out)

    def test_a_mismatched_release_stamp_cannot_be_used_for_promotion(self):
        files = self.chat("1.1.0", unshipped=["Kiln.Chat.New() -> void"])
        self.r.commit({**files, **mods("1.0.0")}, tag="release")
        self.r.put(files)
        code, out = run(self.r, "promote", "--if-same-as", "release", "--release", "1.1.0")
        self.assertEqual(1, code, out)
        self.assert_unchanged(files)

    def test_guarded_promotion_cannot_change_the_released_assembly(self):
        files = self.chat("1.1.0", unshipped=["Kiln.Chat.New() -> void"])
        self.r.commit(files, tag="release")
        files[CHAT_CSPROJ] = "<Project><PropertyGroup><AssemblyName>Other</AssemblyName></PropertyGroup></Project>"
        self.r.put(files)
        code, out = run(self.r, "promote", "--if-same-as", "release", "--release", "1.1.0")
        self.assertEqual(1, code, out)
        self.assertIn("Kiln.Chat", out)
        self.assert_unchanged(files)

    def test_cutover_preflight_refuses_a_forbidden_pending_edit_even_if_old_already_had_it(self):
        self.r.commit(self.made_experimental("0.2.69"), tag="last0")
        self.r.commit(self.made_experimental("1.0.0"))
        for args in (("removed", "last0"), ("version-rule", "last0"), ("record",), ("promote",)):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn("made experimental", out)
        self.r.commit(self.promoted("1.0.0"))
        for cmd in ("removed", "version-rule"):
            code, out = run(self.r, cmd, "last0")
            self.assertEqual(0, code, out)

    def test_a_new_stable_assembly_still_needs_a_version_raise_after_promote(self):
        self.r.commit(self.chat("1.0.0"), tag="v1")
        self.r.commit({**self.project(GAME, [], ["Kiln.New"]), f"{GAME}/Kiln.Game.csproj": "<Project />\n"})
        self.assertEqual(1, run(self.r, "version-rule", "v1")[0])
        self.assertEqual(0, run(self.r, "promote")[0])
        self.r.commit({})
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("Kiln.Game", out)
        self.r.commit(self.release("1.0.1"))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])

    def test_a_different_assembly_in_an_existing_ungated_folder_is_still_new(self):
        project = f"{GAME}/Kiln.Game.csproj"
        self.r.commit({**self.release("1.0.0"), project: "<Project><PropertyGroup>"
                       "<AssemblyName>Old.Tool</AssemblyName></PropertyGroup></Project>"}, tag="v1")
        self.r.commit({**self.project(GAME, [], ["Kiln.New"]), project: "<Project />"})
        self.assertEqual(1, run(self.r, "version-rule", "v1")[0])
        self.assertEqual(0, run(self.r, "promote")[0])
        code, out = run(self.r, "version-rule", "v1", "--worktree")
        self.assertEqual(1, code, out)
        self.assertIn("Kiln.Game", out)

    def test_newly_gated_assembly_keeps_only_its_initial_shipped_exemption(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/Kiln.Game.csproj": "<Project />"}, tag="v1")
        self.r.commit(self.project(GAME, ["Kiln.Existing"]))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])
        self.r.commit(self.project(GAME, ["Kiln.Existing"], ["Kiln.New"]))
        self.assertEqual(1, run(self.r, "version-rule", "v1")[0])
        self.assertEqual(0, run(self.r, "promote")[0])
        self.r.commit({})
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("1 new API lines", out)
        self.r.commit(self.release("1.0.1"))
        self.assertEqual(0, run(self.r, "version-rule", "v1")[0])

    def test_the_first_record_is_not_a_release_of_its_pending_edits(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/Kiln.Game.csproj": "<Project />"}, tag="v1")
        self.r.commit(self.project(GAME, ["Kiln.Existing"], ["Kiln.Draft"]))
        self.r.commit(self.project(GAME, ["Kiln.Existing"]))
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "v1")
                self.assertEqual(0, code, out)

    def test_an_initial_pending_demotion_cannot_erase_the_shipped_baseline(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/Kiln.Game.csproj": "<Project />"}, tag="v1")
        self.r.commit(self.project(GAME, ["Kiln.Existing"], ["*REMOVED*Kiln.Existing", "[KILNX038]Kiln.Existing"]))
        self.r.commit({**self.release("1.1.0"), **self.project(GAME, ["[KILNX038]Kiln.Existing"])})
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "v1")
                self.assertEqual(1, code, out)
                self.assertIn("removed: Kiln.Existing", out)

    def test_recreating_the_record_cannot_reset_its_initial_baseline(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/Kiln.Game.csproj": "<Project />"}, tag="v1")
        self.r.commit(self.project(GAME, ["Kiln.Existing"]))
        self.r.commit({f"{GAME}/{name}": None for name in (ag.SHIPPED, ag.UNSHIPPED)})
        self.r.commit(self.project(GAME, ["Kiln.Existing", "Kiln.New"]))
        with self.subTest(change="addition"):
            code, out = run(self.r, "version-rule", "v1")
            self.assertEqual(1, code, out)
            self.assertIn("1 new API lines", out)
        self.r.put({**self.release("1.0.1"), **self.project(GAME, ["Kiln.New"])})
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "v1", "--worktree")
                self.assertEqual(1, code, out)
                self.assertIn("removed: Kiln.Existing", out)

    def test_a_new_assembly_may_revise_its_draft_in_an_existing_directory(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/README": "Future service\n"}, tag="v1")
        self.r.commit({**self.project(GAME, ["Kiln.Draft"]), f"{GAME}/Kiln.Game.csproj": "<Project />"})
        self.r.commit({**self.release("1.0.1"), **self.project(GAME, ["Kiln.New"])})
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "v1")
                self.assertEqual(0, code, out)

    def test_an_uncommitted_first_record_only_exempts_its_initial_shipped_lines(self):
        self.r.commit({**self.release("1.0.0"), f"{GAME}/Kiln.Game.csproj": "<Project />"}, tag="v1")
        for pending, expected in (([], 0), (["Kiln.New"], 1)):
            self.r.put(self.project(GAME, ["Kiln.Existing"], pending))
            code, out = run(self.r, "version-rule", "v1", "--worktree")
            self.assertEqual(expected, code, out)

    # ---- the API version: bound to Mods.cs, never down, never unreadable

    def test_cutover_must_match_the_last_release_in_both_directions(self):
        self.r.commit(self.chat("0.2.69"), tag="last0")
        files = self.chat("1.0.0")
        for cut in ("0.2.68", "0.2.70", "0.2.069", "0.2.2147483648", None):
            edits = {p: with_final(p, files[p], cut) if cut else None for p in FINAL_PATHS}
            self.r.commit({**files, **edits})
            for args in (("removed", "last0"), ("version-rule", "last0")):
                with self.subTest(cut=cut, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    self.assertIn("final 0.x", out)
        self.r.commit(files)
        for args in (("removed", "last0"), ("version-rule", "last0")):
            self.assertEqual(0, run(self.r, *args)[0])

    def test_cutover_cannot_lose_a_released_0x_floor(self):
        # A rolled-back stamp at the last tag cannot lower the bridge below an earlier release.
        ledger = "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Chat\tKiln.Chat.X\t0.2.0-dev.33.20\t0.2.70\n"
        for where in ("last0", "candidate"):
            self.r.commit({**self.chat("0.2.69"), ag.apihistory.LEDGER: ledger if where == "last0" else None})
            self.r.commit({**self.chat("1.0.0"), ag.apihistory.LEDGER: ledger if where == "candidate" else None})
            for cmd in ("removed", "version-rule"):
                with self.subTest(where=where, cmd=cmd):
                    code, out = run(self.r, cmd, "HEAD^")
                    self.assertEqual(1, code, out)
                    self.assertIn("0.2.70", out)

    def test_a_recovered_release_floor_still_applies_after_cutover(self):
        # An earlier cut missed the final patch. Restoring its history must expose the
        # discrepancy even if the last 1.x tag and all three current cutoffs agree.
        self.r.commit(self.chat("0.2.69", ["Kiln.Chat.X"]), tag="v0.2.0-dev.33.19")
        self.r.commit(self.chat("0.2.70", ["Kiln.Chat.X"], [SEND]), tag="v0.2.0-dev.33.20")
        self.r.commit(self.chat("1.0.0"), tag="v1.0.0")
        for action in ("--seed", "--check"):
            code, out = run(self.r, "history", action)
            self.assertEqual(0, code, out)
        self.assertIn("0.2.0-dev.33.20\t0.2.70", self.r.read(ag.apihistory.LEDGER))
        self.r.commit(self.chat("1.1.0", unshipped=["Kiln.Chat.New() -> void"]))
        for args in (("removed", "v1.0.0"), ("version-rule", "v1.0.0"), ("record", "--worktree"),
                     ("promote", "--if-same-as", "HEAD", "--release", "1.1.0"), ("bump-api",)):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn("0.2.70", out)
                self.assertEqual("", self.r.git("status", "--porcelain"))

    def test_cutover_requires_the_last_kiln_api_record_even_when_both_files_are_missing(self):
        self.r.commit({**self.release("0.2.69"), f"{API}/{ag.SHIPPED}": None,
                       f"{API}/{ag.UNSHIPPED}": None}, tag="last0")
        self.r.commit(self.release("1.0.0"))
        for cmd in ("removed", "version-rule"):
            with self.subTest(cmd=cmd):
                code, out = run(self.r, cmd, "last0")
                self.assertEqual(1, code, out)
                self.assertIn(f"{API}/{ag.SHIPPED}", out)

    def test_the_last_0x_record_cannot_contradict_its_stamp_at_cutover(self):
        for rows in ([const("0.2.70")], [const("0.2.69")] * 2):
            self.r.commit(self.release("0.2.69", rows))
            self.assertEqual(0, run(self.r, "record")[0], "0.x still uses its own rules")
            self.r.commit(self.release("1.0.0"))
            for cmd in ("removed", "version-rule"):
                with self.subTest(rows=rows, cmd=cmd):
                    code, out = run(self.r, cmd, "HEAD^")
                    self.assertEqual(1, code, out)
                    self.assertIn("API version line", out)

    def test_malformed_or_partial_cutover_with_no_prior_stable_ledger_row(self):
        self.r.commit(self.chat("0.2.69"), tag="last0")
        files = self.chat("1.0.0")
        s, u = f"{API}/{ag.SHIPPED}", f"{API}/{ag.UNSHIPPED}"
        edits = [{ag.MODS_CS: None}, {ag.MODS_CS: "// " + files[ag.MODS_CS]},
                 {ag.MODS_CS: files[ag.MODS_CS] * 2}, {ag.MODS_CS: files[ag.MODS_CS].replace('";', '" + ".1";')},
                 mods("0.2.69"), {ag.VERSION_PROPS: None}, {ag.PROFILE_RS: None},
                 {ag.VERSION_PROPS: "<KilnModApiVersion>0.2.69</KilnModApiVersion>\n"},
                 {ag.PROFILE_RS: 'pub const KILN_API: &str = "0.2.69";\n'},
                 {s: None}, {u: None}, {s: api()}, {u: api(const("1.0.0"))},
                 {s: api(const("1.0.0"), const("1.0.0"))}, {p: None for p in FINAL_PATHS},
                 {f"{SVC}/{ag.SHIPPED}": None}, {f"{SVC}/{ag.UNSHIPPED}": None}, {CHAT_CSPROJ: None}]
        edits += [self.release(v) for v in ("1.0", "1.00.0", "1.2147483648.0", "1.０.0")]
        for i, change in enumerate(edits):
            candidate = {**files, **change}
            self.r.commit(candidate)
            for args in (("removed", "last0"), ("version-rule", "last0"), ("record",), ("promote",)):
                with self.subTest(i=i, paths=list(change), args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    self.assert_unchanged(candidate)

    def test_cutover_needs_the_last_sdk_and_launcher_to_confirm_the_outgoing_stamp(self):
        last, later = self.release("0.2.69"), self.release("0.2.70")
        for path in (ag.VERSION_PROPS, ag.PROFILE_RS):
            for value in (None, later[path]):
                self.r.commit({**last, path: value})
                self.assertEqual(0, run(self.r, "record")[0], "ordinary 0.x rules still apply")
                self.r.commit(self.release("1.0.0"))
                for cmd in ("removed", "version-rule"):
                    with self.subTest(cmd=cmd, path=path, missing=value is None):
                        code, out = run(self.r, cmd, "HEAD^")
                        self.assertEqual(1, code, out)
                        self.assertIn(path, out)

    def test_the_cutover_needs_unconditional_stamps_and_cutoffs(self):
        self.r.commit(self.release("0.2.69"), tag="last0")
        files = self.release("1.0.0", unshipped=["Kiln.New"])
        for path in (ag.MODS_CS, ag.PROFILE_RS, *FINAL_PATHS[:2]):
            candidate = {**files, path: conditional(path, files[path])}
            self.r.commit(candidate)
            for args in (("removed", "last0"), ("version-rule", "last0"), ("record",), ("promote",)):
                with self.subTest(path=path, args=args):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, out)
                    self.assert_unchanged(candidate)

    def test_an_unreadable_stable_cutoff_at_old_does_not_allow_a_replacement(self):
        self.r.commit({**self.chat("1.0.0"), FINAL_PATHS[2]: None}, tag="v1")
        self.r.commit(self.chat("1.1.0"))
        for args in (("removed", "v1"), ("version-rule", "v1")):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn("final 0.x", out)

    def test_the_api_version_may_not_go_down_or_become_unreadable(self):
        self.r.commit(self.chat("1.1.0"), tag="v1")
        for bad, why in (("1.0.0", "went down"), ("0.2.70", "went down"), ("1.1", "cannot read"),
                         (None, "cannot read")):
            with self.subTest(bad=bad):
                self.r.commit({**self.chat("1.1.0"), **({f"{API}/Mods.cs": None} if bad is None else mods(bad))})
                for args in (("removed", "v1"), ("version-rule", "v1")):
                    code, out = run(self.r, *args)
                    self.assertEqual(1, code, f"{args}: {out}")
                    self.assertIn(why, out, args)
        self.r.commit(self.chat("1.1.0"))
        for args in (("removed", "v1"), ("version-rule", "v1")):
            self.assertEqual(0, run(self.r, *args)[0], args)

    def test_an_unreadable_api_version_applies_the_rule(self):
        # fail closed: Mods.cs is there but its version is not X.Y.Z, so the gate cannot tell 0.x from 1.x
        self.r.commit(self.made_experimental("1.0"))
        code, out = run(self.r, "record")
        self.assertEqual(1, code, out)
        self.assertIn("made experimental ([KILNX038])", out)
        self.assertIn("cannot read", out)

    def test_version_rule_needs_a_readable_old_version_after_1_0(self):
        self.r.commit({**self.project(SVC, [SEND]), CHAT_CSPROJ: "<Project />\n"}, tag="v1")
        self.r.commit(self.chat("1.0.0", shipped=[SEND], unshipped=["Kiln.Chat.New() -> void"]))
        code, out = run(self.r, "version-rule", "v1")
        self.assertEqual(1, code, out)
        self.assertIn("cannot read the API version", out)

    def test_record_knows_a_1_0_release_from_the_ledger(self):
        # no old tag: the API history ledger says a release with mod API 1.0.0 shipped, Mods.cs says 0.2.70
        ledger = "kind\tproject\tentry\trelease\tmod_api\nmanaged\tKiln.Chat\tKiln.Chat.X\t1.0.0\t1.0.0\n"
        files = {**self.made_experimental("0.2.70"), "managed/api-history.tsv": ledger}
        self.r.commit(files)
        for args in (("record",), ("promote",)):
            code, out = run(self.r, *args)
            self.assertEqual(1, code, f"{args}: {out}")
            self.assertIn("went down", out)
            self.assertIn("made experimental ([KILNX038])", out)
        self.assert_unchanged(files)

    def test_the_api_version_line_follows_mods_cs(self):
        old, new = const("1.0.0"), const("1.1.0")
        self.r.commit(self.release("1.0.0", ["Kiln.A", old]), tag="v1")
        # the bump as bump-api writes it (in place), or as the older *REMOVED* pair: fine
        for files in (self.release("1.1.0", ["Kiln.A", new]),
                      self.release("1.1.0", ["Kiln.A", old], ["*REMOVED*" + old, new])):
            self.r.commit(files)
            for args in (("removed", "v1"), ("record",), ("version-rule", "v1")):
                code, out = run(self.r, *args)
                self.assertEqual(0, code, f"{args}: {out}")
        # a record that names another version than Mods.cs, goes down, or carries two: refused
        for files in (self.release("1.1.0", ["Kiln.A", const("1.2.0")]),
                      self.release("1.1.0", ["Kiln.A", old], ["*REMOVED*" + old, const("0.9.0")]),
                      self.release("1.1.0", ["Kiln.A", old, new])):
            self.r.commit(files)
            for args in (("removed", "v1"), ("record",), ("promote",)):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, f"{args}: {out}")
                self.assertIn("API version line", out, args)

    def test_only_kiln_api_has_a_version_carrier_exception(self):
        old, new = const("1.0.0"), const("1.1.0")
        self.r.commit(self.chat("1.0.0", [old]), tag="v1")
        self.r.commit(self.chat("1.1.0", [old], ["*REMOVED*" + old, new]))
        for args in (("removed", "v1"), ("version-rule", "v1"), ("record",), ("promote",)):
            with self.subTest(args=args):
                code, out = run(self.r, *args)
                self.assertEqual(1, code, out)
                self.assertIn("Kiln.Mods.ApiVersion", out)


class Script(Base):
    def test_api_gate_sh_runs_the_tool(self):
        self.r.commit(self.project(API, ["Kiln.A"]), tag="v1")
        self.r.commit(self.project(API, []))
        r = subprocess.run([str(HERE / "api-gate.sh"), "removed", "v1"], capture_output=True, text=True,
                           env={**os.environ, **GIT_ENV, "KILN_API_GATE_REPO": str(self.r.root)})
        self.assertEqual(1, r.returncode, r.stdout + r.stderr)
        self.assertIn("removed: Kiln.A", r.stderr)


if __name__ == "__main__":
    unittest.main()
