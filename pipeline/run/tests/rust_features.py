# SPDX-License-Identifier: MIT
"""The Rust tests of the full check (pipeline/checks/rust.toml) run with every feature. Cargo says nothing about a test that it leaves out because a
feature is off: not a module behind #[cfg(feature = "…")], and not a file of tests/ with required-features. A feature that stays off stands here, with
the reason why no test is lost."""
import glob
import os
import re
import tomllib
import unittest

KILN = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
DEBUG = "what it switches on is on in every debug build, and tests are one"
OFF = {("kiln-launcher", "dev-eval"): DEBUG, ("kiln-launcher", "crucible-dev"): DEBUG, ("kiln-launcher", "update-test-feeds"): DEBUG,
       ("kiln-launcher-lib", "dev-eval"): DEBUG, ("kiln-launcher-lib", "crucible-dev"): DEBUG, ("kiln-launcher-update", "update-test-feeds"): DEBUG}


def read(path):
    with open(path, "rb") as f:
        return tomllib.load(f)


def crates_of(root):
    """{name: (its folder, its Cargo.toml)}"""
    found = {}
    for top in ("crates", "gpl", "launcher/src-tauri", "runner"):
        for f in glob.glob(f"{root}/{top}/**/Cargo.toml", recursive=True):
            doc = read(f)
            if "package" in doc:
                found[doc["package"]["name"]] = (os.path.dirname(f), doc)
    return found


def asked(doc):
    """(crate, feature) for all features that this Cargo.toml asks of other crates, or of itself for its tests"""
    tables = [doc, doc.get("workspace", {}), *doc.get("target", {}).values()]
    for t in tables:
        for kind in ("dependencies", "dev-dependencies"):
            for name, d in t.get(kind, {}).items():
                for f in d.get("features", []) if isinstance(d, dict) else []:
                    yield d.get("package", name), f


def off(run, crates, root):
    """{(crate, feature)} that is off in each call of this run of cargo-each.sh test. '-p a --features b' is a call, --workspace one for all members."""
    ran, on = set(), set()
    for words in re.findall(r"'([^']*)'", run):
        place = re.search(r"--manifest-path (\S+)", words)
        docs = [read(f"{root}/{place[1]}")] if place else []
        names = [n for n, (d, _) in crates.items() if d.startswith(f"{root}/{os.path.dirname(place[1])}/")] if place else re.findall(r"-p (\S+)", words)
        named = [x for a in re.findall(r"--features (\S+)", words) for x in a.split(",")]
        want = {(n, f) for n in names for f in [*named, *([] if "--no-default-features" in words else ["default"])]}
        want |= {a for doc in [*docs, *(crates[n][1] for n in names)] for a in asked(doc)}
        for n in names:
            has = crates[n][1].get("features", {})
            ran.add(n)
            seen, todo = set(), list(has) if "--all-features" in words else [f for c, f in want if c == n]
            while todo:
                f = todo.pop()
                if f in has and f not in seen:
                    seen.add(f)
                    todo += has[f]
            on |= {(n, f) for f in seen}
    return {(n, f) for n in ran for f in crates[n][1].get("features", {}) if f != "default"} - on


class Features(unittest.TestCase):
    def setUp(self):
        entries = read(f"{KILN}/pipeline/checks/rust.toml")["check"].values()
        self.runs = [e["run"] for e in entries if re.search(r"(cargo-each|rust-tests)\.sh test", e["run"])]
        self.crates = crates_of(KILN)

    def test_every_feature_is_on_or_stands_here(self):
        self.assertGreaterEqual(len(self.runs), 4)
        left = set().union(*(off(r, self.crates, KILN) for r in self.runs))
        self.assertEqual(set(), left - set(OFF), "tests behind these features do not run, and nothing says so: switch them on in rust.toml")
        self.assertEqual(set(), set(OFF) - left, "these are on, or gone: take them out of OFF")

    def test_it_sees_a_feature_that_is_off(self):
        self.assertIn(("kiln-manage", "control-server"), off("x test -- '-p kiln-manage --features full'", self.crates, KILN))
        self.assertNotIn(("kiln-manage", "zip"), off("x test -- '-p kiln-manage --features full'", self.crates, KILN))
        self.assertIn(("kiln-manage", "zip"), off("x test -- '-p kiln-manage'", self.crates, KILN))
        self.assertEqual(set(), off("x test -- '-p kiln-manage --all-features' '-p kiln-manage --lib -- some_test'", self.crates, KILN))
        self.assertIn(("kiln-launcher-lib", "sfi"), off("x test -- '-p kiln-launcher-lib'", self.crates, KILN))
        # one call of cargo for a whole workspace joins what its members ask of each other
        self.assertEqual(set(), off("x test -- '--manifest-path crates/sfi/Cargo.toml --workspace'", self.crates, KILN))
        self.assertIn(("sfi-policy", "os-binding"), off("x test -- '-p sfi-policy'", self.crates, KILN))


if __name__ == "__main__":
    unittest.main()
