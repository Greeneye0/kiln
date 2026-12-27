# SPDX-License-Identifier: MIT
"""What cargo.sh sets for a check's build, and that the parallel front end's wrapper hands every name on. No release build comes through cargo.sh."""
import os
import subprocess
import tempfile
import tomllib
import unittest

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))


def run(script, *args, **env):
    clean = {k: v for k, v in os.environ.items() if not k.startswith(("CARGO_", "RUSTC_"))}
    return subprocess.run([os.path.join(RUN, script), *args], env={**clean, **env}, text=True, capture_output=True, check=True).stdout


class CargoEnv(unittest.TestCase):
    def test_a_check_builds_without_debug_information_or_incremental_data(self):
        with tempfile.TemporaryDirectory() as d:
            said = dict(x.split("=", 1) for x in run("cargo.sh", "env", PIPE_CACHE=d).splitlines() if x.startswith(("CARGO_", "RUSTC_")))
        self.assertEqual(("0", "0", "0"), tuple(said.get(k) for k in ("CARGO_PROFILE_DEV_DEBUG", "CARGO_PROFILE_TEST_DEBUG", "CARGO_INCREMENTAL")))
        self.assertEqual(os.path.join(RUN, "rustc-threads.sh"), said.get("RUSTC_WORKSPACE_WRAPPER"))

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
