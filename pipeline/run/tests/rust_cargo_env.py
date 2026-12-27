# SPDX-License-Identifier: MIT
"""What cargo.sh sets for a check's build, and that the parallel front end's wrapper hands every name on. No release build comes through cargo.sh."""
import os
import subprocess
import tempfile
import time
import tomllib
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))


def run(script, *args, at=None, **env):
    clean = {k: v for k, v in os.environ.items() if not k.startswith(("CARGO_", "RUSTC_", "KILN_CARGO"))}
    return subprocess.run([os.path.join(RUN, script), *args], cwd=at, env={**clean, **env}, text=True, capture_output=True, check=True).stdout


class CargoEnv(unittest.TestCase):
    def test_a_check_builds_without_debug_information_or_incremental_data(self):
        with tempfile.TemporaryDirectory() as d:
            said = dict(x.split("=", 1) for x in run("cargo.sh", "env", PIPE_CACHE=d).splitlines() if x.startswith(("CARGO_", "RUSTC_")))
        self.assertEqual(("0", "0", "0"), tuple(said.get(k) for k in ("CARGO_PROFILE_DEV_DEBUG", "CARGO_PROFILE_TEST_DEBUG", "CARGO_INCREMENTAL")))
        self.assertEqual(os.path.join(RUN, "rustc-threads.sh"), said.get("RUSTC_WORKSPACE_WRAPPER"))

    def test_a_build_folder_belongs_to_one_step_at_a_time(self):
        """Two steps in one folder: the second one's libraries took the place of those that the first one's doc tests were reading."""
        eml = ("cargo-each.sh", "test", "--", "--manifest-path gpl/kiln-eml/Cargo.toml --workspace")
        with tempfile.TemporaryDirectory() as d:
            def folder(*words, **env):
                return run("cargo.sh", "sh", "-c", 'basename "$CARGO_TARGET_DIR"', *words, PIPE_CACHE=d, **env).strip()
            self.assertEqual(["target", "target-gpl-kiln-eml", "target-crates-sfi"],
                             [folder(), folder(*eml), folder("cargo", "test", "--manifest-path=crates/sfi/Cargo.toml")])
            clean = {k: v for k, v in os.environ.items() if not k.startswith(("CARGO_", "RUSTC_", "KILN_CARGO"))}
            # what it started still reads there, although the command itself has ended
            first = subprocess.Popen([os.path.join(RUN, "cargo.sh"), "sh", "-c", "exec 3<&0; (read x <&3) & echo here"], env={**clean, "PIPE_CACHE": d}, text=True,
                                     stdin=subprocess.PIPE, stdout=subprocess.PIPE)
            try:
                self.assertEqual("here\n", first.stdout.readline())
                self.assertEqual(["target-2", "target-gpl-kiln-eml", "target-2"], [folder(), folder(*eml), folder()])
                self.assertEqual("mine", folder(KILN_CARGO_HELD="1", CARGO_TARGET_DIR=f"{d}/mine"), "a script that has one calls it again")
            finally:
                first.stdin.close()
                first.stdout.read()
                first.wait()
                first.stdout.close()
            self.assertEqual("target", folder())

    def test_a_step_gets_no_crate_of_another_runs_tree(self):
        """Two runs of two commits: both trees were written before either was built, and each step has its own at the same path."""
        files = {"Cargo.toml": '[workspace]\nresolver = "2"\nmembers = ["one", "two"]\n',
                 "Cargo.lock": 'version = 4\n\n[[package]]\nname = "one-lib"\nversion = "0.1.0"\n\n'
                               '[[package]]\nname = "two"\nversion = "0.1.0"\ndependencies = [\n "one-lib",\n]\n',
                 "one/Cargo.toml": '[package]\nname = "one-lib"\nversion = "0.1.0"\nedition = "2021"\n',
                 "one/build.rs": 'fn main() { println!("cargo::rerun-if-changed=build.rs"); println!("cargo::rustc-env=BUILT=TREE"); }\n',
                 "one/src/lib.rs": 'pub fn said() -> String { format!("lib=TREE build={}", env!("BUILT")) }\n',
                 "two/Cargo.toml": '[package]\nname = "two"\nversion = "0.1.0"\nedition = "2021"\n[dependencies]\none-lib = { path = "../one" }\n',
                 "two/src/lib.rs": '#[test] fn t() { println!("SAID test=TREE {}", one_lib::said()); }\n'}
        with tempfile.TemporaryDirectory() as d:
            os.mkdir(f"{d}/.cargo")    # as on a PC whose owner keeps the crates on another drive
            with open(f"{d}/.cargo/config.toml", "w", encoding="utf-8") as f:
                f.write(f'[build]\nbuild-dir = "{d}/elsewhere/{{workspace-path-hash}}"\n')
            then = time.time() - 60
            for tree in "AB":
                for name, text in files.items():
                    path = os.path.join(d, tree, name)
                    os.makedirs(os.path.dirname(path), exist_ok=True)
                    with open(path, "w", encoding="ascii") as f:
                        f.write(text.replace("TREE", tree))
                    os.utime(path, (then, then))
            for tree in "ABA":
                os.rename(f"{d}/{tree}", f"{d}/src")
                said = run("cargo.sh", "cargo", "test", "--locked", "--offline", "--workspace", "--", "--nocapture", at=f"{d}/src", PIPE_CACHE=f"{d}/cache")
                os.rename(f"{d}/src", f"{d}/{tree}")
                self.assertIn(f"SAID test={tree} lib={tree} build={tree}\n", said)

    def test_only_the_trees_own_crates_are_forgotten(self):
        lock = '[[package]]\nname = "{}"\nversion = "1.0.0"\n'
        theirs = lock.format("serde") + 'source = "registry+https://github.com/rust-lang/crates.io-index"\n'
        hashed = "0123456789abcdef"
        for args, folder, ours, stays in (((), "target", ["kiln-a", "kiln-b"], ["serde", "kiln-c"]),
                                          (("--manifest-path=gpl/c/Cargo.toml",), "target-gpl-c", ["kiln-a", "kiln-b", "kiln-c"], ["serde"])):
            with tempfile.TemporaryDirectory() as d:
                os.makedirs(f"{d}/src/gpl/c")
                for path, text in (("Cargo.lock", "\n".join(["version = 4\n", lock.format("kiln-a"), theirs, lock.format("kiln-b")])),
                                   ("gpl/c/Cargo.lock", "\n".join(["version = 4\n", theirs, lock.format("kiln-c")]))):
                    with open(f"{d}/src/{path}", "w", encoding="ascii") as f:
                        f.write(text)
                paths = {n: [f"{at}/{x}" for at in ("debug", "release", "x86_64-pc-windows-gnu/debug") for x in (f".fingerprint/{n}-{hashed}", f"build/{n}/{hashed}")]
                         for n in ours + stays}
                for p in sum(paths.values(), []):
                    os.makedirs(f"{d}/cache/cargo/{folder}/{p}")
                run("cargo.sh", "true", *args, at=f"{d}/src", PIPE_CACHE=f"{d}/cache")
                left = {n for n, ps in paths.items() for p in ps if os.path.exists(f"{d}/cache/cargo/{folder}/{p}")}
                self.assertEqual(set(stays), left, folder)
                self.assertTrue(all(os.path.exists(f"{d}/cache/cargo/{folder}/{p}") for n in stays for p in paths[n]))
                # a script that has a folder calls it again for each of its commands: what the first of them built stays
                again = f"{d}/cache/cargo/{folder}/debug/build/kiln-a/{hashed}"
                os.makedirs(again)
                run("cargo.sh", "true", *args, at=f"{d}/src", PIPE_CACHE=f"{d}/cache", KILN_CARGO_HELD="1", CARGO_TARGET_DIR=f"{d}/cache/cargo/{folder}")
                self.assertTrue(os.path.exists(again))

    def test_parallel_rustc_in_a_check_allows_no_unstable_source_features(self):
        with tempfile.TemporaryDirectory() as d:
            for crate in ("kiln_manage", "kiln_launcher_lib"):
                said = run("cargo.sh", "bash", "-c", 'exec "$RUSTC_WORKSPACE_WRAPPER" echo --crate-name "$1" x.rs',
                           "bash", crate, PIPE_CACHE=d)
                self.assertIn("-Zthreads=4", said.split())
                self.assertIn("-Zallow-features=", said.split())

    def test_the_wrapper_hands_on_a_name_with_a_hyphen(self):
        # a test is compiled with env!("CARGO_BIN_EXE_kiln-launcher"); where sh is dash, a script of sh loses that name on the way to rustc
        with tempfile.TemporaryDirectory() as d:
            rustc = os.path.join(d, "rustc")
            with open(rustc, "w", encoding="ascii") as f:
                f.write('#!/usr/bin/env python3\nimport os\nprint(os.environ.get("CARGO_BIN_EXE_kiln-launcher", "lost"))\n')
            os.chmod(rustc, 0o755)
            for crate in ("kiln_manage", "another"):
                said = run("rustc-threads.sh", rustc, "--crate-name", crate, "x.rs", **{"CARGO_BIN_EXE_kiln-launcher": "/the/launcher"})
                self.assertEqual("/the/launcher\n", said, crate)

    def test_every_check_that_builds_with_cargo_sees_the_wrapper(self):
        with open(f"{KILN}/pipeline/checks/rust.toml", "rb") as f:
            checks = tomllib.load(f)["check"]
        for name, c in checks.items():
            if "pipeline/run/cargo.sh" in c.get("src", []) and "cargo" in c.get("cache", []):
                self.assertIn("pipeline/run/rustc-threads.sh", c["src"], name)

    def test_no_release_step_builds_through_cargo_sh(self):
        for path in ("pipeline/steps.toml", "pipeline/run/rust.sh", "pipeline/run/rust-env.sh", "pipeline/run/rust-stamped.sh", "pipeline/run/third-party.sh"):
            with open(f"{KILN}/{path}", encoding="utf-8") as f:
                self.assertNotIn("cargo.sh", f.read(), path)


if __name__ == "__main__":
    unittest.main()
