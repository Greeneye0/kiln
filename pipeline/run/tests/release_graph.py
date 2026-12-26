# SPDX-License-Identifier: MIT
"""[target.release] as pipeline/steps.toml has it, for each kind of release: no file is forgotten on the way into the folder, and none gets in that
should have been signed."""
import glob
import importlib.util
import os
import re
import sys
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
sys.path.insert(0, f"{KILN}/tools/pipe")
import graph  # noqa: E402

KINDS = {"stable": "1.0.0", "dev": "0.2.0-dev.34", "beta": "1.0.0-beta.2"}


def declared(version):
    texts = {}
    for path in (f"{KILN}/pipeline/steps.toml", *glob.glob(f"{KILN}/pipeline/checks/*.toml")):
        name = os.path.relpath(path, KILN)
        if name not in graph.NOT_ENTRIES:
            with open(path, encoding="utf-8") as f:
                texts[name] = f.read()
    return graph.only_for(graph.parse(texts), version)


def signer():
    spec, here = importlib.util.spec_from_file_location("sign", f"{RUN}/sign.py"), os.getcwd()
    os.chdir(KILN)   # it takes its modules from where a step starts
    try:
        module = importlib.util.module_from_spec(spec)
        spec.loader.exec_module(module)
    finally:
        os.chdir(here)
    return module


class Release(unittest.TestCase):
    def each(self):
        for kind, version in KINDS.items():
            d = declared(version)
            entries = {n: e for n, (_, e) in d.entries.items()}
            yield kind, d, entries, self.reached(entries, d.targets["release"][1])

    def reached(self, entries, names):
        """These steps and everything that they stand on."""
        out, todo = set(), list(names)
        while todo:
            n = todo.pop()
            if n not in out and not n.startswith("stage:"):
                out.add(n)
                todo += [x if x.startswith("stage:") else x.partition(":")[0] for x in entries[n].get("deps", [])]
        return out

    def test_every_file_of_the_folder_is_in_its_lists(self):
        for kind, d, entries, there in self.each():
            makers = {n for n in there if any(p.startswith("release/") for p in entries[n].get("out", []))}
            self.assertGreater(len(makers), 20)
            self.assertEqual(makers, {x for m in d.makers.values() for x in m["steps"] if x != "release-stage"}, "a stage of steps.toml does not name them")
            for last in ("folder-texts", "deliver"):
                deps = {}
                for x in entries[last]["deps"]:
                    deps.setdefault(x.partition(":")[0], []).append(x.partition(":")[2] or "**")
                self.assertEqual(makers - {last}, {n for n, p in deps.items() if p != ["signed.jsonl"] and p != ["symbols/**"]} - {"server-image"}, last)
                self.assertFalse([n for n in makers - {last} if not {"release/**", "**"} & set(deps[n])])

    def test_only_the_direct_launcher_waits_for_the_signed_pack(self):
        for _, _, entries, there in self.each():
            self.assertIn("runtime-pack", there)
            self.assertEqual({"runtime-zip", "runtime-pack-tool"}, set(entries["runtime-pack"]["deps"]))
            self.assertFalse(entries["runtime-pack-tool"].get("stamp"))
            self.assertNotIn("runtime-pack", self.reached(entries, ["runtime-zip"]))
            for system, direct in (("linux", "rust-direct-linux-pinned"), ("windows-signed", "rust-direct-windows-signed")):
                self.assertIn(direct, there)
                self.assertIn("runtime-pack:kiln-runtime-pin.json", entries[direct]["deps"])
                self.assertNotIn("runtime-pack", self.reached(entries, [f"rust-stamped-{system}"]))
                self.assertFalse(any(x.startswith("direct/") for x in entries[f"rust-stamped-{system}"]["out"]))
            for n in ("launcher-deb", "launcher-rpm", "launcher-appimage", "setup-direct"):
                if n in there:
                    self.assertNotIn("runtime-zip", entries[n]["deps"])
            for n in ("launcher-nexus-appimage", "launcher-nexus-deb", "setup-nexus"):
                if n in there:
                    self.assertIn("runtime-zip", entries[n]["deps"])

    def test_what_is_signed(self):
        files = signer().FILES
        for kind, _, entries, there in self.each():
            steps = {n for n in there if n.startswith("sign-")}
            self.assertEqual({f"sign-{x}" for x in files} | {"sign-updater"}, steps | ({"sign-setup-nexus"} if kind == "beta" else set()))
            for n in steps:
                e = entries[n]
                word = n.removeprefix("sign-")
                self.assertEqual((f"pipeline/run/sign.py {word}", f"pipeline/run/sign.py {word} --verify", "effect", ["pc"]), (e["run"], e["verify"], e["kind"], e["needs"]))
                deps = {x.partition(":")[0] for x in e["deps"]}
                self.assertLessEqual({here.split("/")[0] for here, _, _ in files.get(word, ())}, deps)
                listed = [x for x in entries["deliver"]["deps"] if x.partition(":")[0] == n]
                self.assertTrue(listed and listed[0].partition(":")[2] in ("", "signed.jsonl"), f"deliver does not take what {n} signed")
            # keys are on one machine, and nothing that builds asks for it
            self.assertEqual({"site-pages", "game-catalog", "gate-api-record", "deliver"} | steps, {n for n in there if "KILN_RELEASE_PRIVATE" in entries[n].get("private", [])})

    def test_no_unsigned_windows_program_gets_in(self):
        """What a player's Windows gets is what sign-* gave back. The unsigned twins are for labs and tests."""
        for _, _, entries, there in self.each():
            self.assertFalse({"rust-windows", "rust-stamped-windows", "check-programs-windows"} & there)
            helper = {n for n in there if any(x.partition(":")[0] == "cook-helper" for x in entries[n].get("deps", []))}
            self.assertEqual({"rust-linux", "sign-cook-helper"}, helper)
            self.assertNotIn("sign-cook-helper", {x.partition(":")[0] for x in entries["rust-stamped-windows-signed"]["deps"]})
            unsigned = {"cook-helper", "release-stage", "library-check", "setup-parts", "setup-programs", "setup-uninstallers", "setup-direct", "setup-nexus"}
            for n in there:
                if entries[n]["kind"] != "effect":
                    for x in entries[n].get("deps", []):
                        step, _, part = x.partition(":")
                        self.assertFalse(step in unsigned and n not in ("rust-linux", "runtime-zip") and part not in
                                         ("rest/**", "symbols/**", "THIRD-PARTY-NOTICES.txt"), f"{n} takes {x}, which is not signed")

    def test_the_release_values_that_a_script_wants(self):
        """`: "${KILN_RELEASE_NAME:?…}"` in a step's script, and the value in its env."""
        for _, _, entries, there in self.each():
            for n in sorted(there):
                script = entries[n]["run"].split()[0]
                if os.path.dirname(script) == "pipeline/run" and n not in ("source-archive", "shroudforge-source"):
                    with open(f"{KILN}/{script}", encoding="utf-8") as f:
                        wanted = set(re.findall(r'"\$\{(KILN_[A-Z_]+):\?', f.read()))
                    self.assertLessEqual(wanted, {*entries[n].get("env", []), *entries[n].get("private", [])}, n)

    def test_the_release_guard_and_beta_values_are_part_of_the_build(self):
        for kind, _, entries, there in self.each():
            self.assertIn("gate-api-record", there)
            self.assertEqual(["api-baseline"], entries["gate-api-record"]["deps"])
            self.assertEqual("fetch", entries["api-baseline"]["kind"])
            # freeze.stable_api reads the product and API stamps even when a lock has reverted to the old format.
            self.assertLessEqual({"VERSION", "managed/Kiln.Api/Mods.cs", "schema/**", "tools/registrygen/**"},
                                 set(entries["gate-api-record"]["src"]))
            if kind != "beta":
                continue
            for n in ("managed-runtime", "runtime-stage", "runtime-zip", "sdk-packages", "samples", "library-check", "docs-site"):
                self.assertIn("KILN_BUILD_BETA", entries[n]["env"], n)
            for n in ("sdk-packages", "library-examples", "docs-site", "folder-texts", "rust-stamped-linux", "rust-stamped-windows"):
                self.assertIn("KILN_SDK_VERSION", entries[n]["env"], n)
            self.assertIn("check-beta-folder", there)

    def test_what_is_stamped_knows_the_version(self):
        """Without it a build calls itself what tools/release/version.sh makes up, "….local", and is green."""
        for _, _, entries, there in self.each():
            stamped = {n for n in there if entries[n].get("stamp") and entries[n]["kind"] in ("build", "pack")}
            self.assertGreater(len(stamped), 10)
            self.assertEqual(set(), {n for n in stamped if "KILN_RELEASE_VERSION" not in entries[n].get("env", [])})


if __name__ == "__main__":
    unittest.main()
