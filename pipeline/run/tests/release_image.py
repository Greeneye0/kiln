# SPDX-License-Identifier: MIT
"""server-image.sh: what it asks of the builder, the list of what went in, and the same once more from such a list. Docker is made up: whether
the bytes are the same is seen only with the real one (pipe run server-image --cold --same-bytes)."""
import io
import json
import os
import re
import stat
import subprocess
import sys
import tarfile
import tempfile
import unittest
import zipfile
from pathlib import Path

RUN = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
KILN = os.path.dirname(os.path.dirname(RUN))
sys.path[:0] = [f"{KILN}/docker/server/tests", f"{KILN}/docker/server/scripts"]
import test_oci_push  # noqa: E402

V = "1.2.0-dev.4.2"
WHEN = 1700000000   # 2023-11-14T22:13:20Z
BASE = "ubuntu:24.04@sha256:" + "ba" * 32
LOG = f"""#4 [internal] load build context
#5 [ 1/17] FROM docker.io/library/{BASE}
#7 3.141 {'5c' * 32}  /tmp/steamcmd.tar.gz
#8 9.265 /tmp/ge-proton.tar.gz: OK
#8 9.270 {'6e' * 32}  /tmp/ge-proton.tar.gz
"""
PACKAGES = "package zlib1g:amd64 1:1.3\npackage dpkg:amd64 1.22.6ubuntu6.5\npackage libc6:i386 2.39-0ubuntu8.9\n"
DOCKER = """#!/bin/bash
printf '%s\\n' "$*" >>"$T/asked"
case "$*" in
  *"moby/buildkit@"*)
    for x in "$@"; do [[ $x != *:/src:ro ]] || cp -a "${x%:/src:ro}" "$T/src"; done
    cat "$T/build.log" >&2; [[ ! -e $T/unavailable ]] || exit 1; cat "$T/made.tar" ;;
  load) cat >"$T/loaded.tar"; echo "Loaded image ID: sha256:abc" ;;
  *dpkg-query*) cat "$T/packages" ;;
  *"/bin/bash"*) echo "it was started" ;;
esac
"""


class ServerImage(unittest.TestCase):
    def setUp(self):
        t = tempfile.TemporaryDirectory(prefix="image-test-", ignore_cleanup_errors=True)
        self.addCleanup(t.cleanup)
        self.t = Path(os.path.realpath(t.name))
        self.put("bin/docker", DOCKER, 0o755)
        self.put("build.log", LOG)
        self.put("packages", PACKAGES)
        self.put("in/release/runtime/kilnctl", "a program", 0o555)
        with zipfile.ZipFile(self.t / f"in/release/runtime/kiln-runtime-{V}.zip", "w") as z:
            z.writestr("kiln-runtime.json", json.dumps({"created": "2023-11-14T22:13:20+00:00"}))
        test_oci_push.make_oci_layout_tar(self.t / "made.tar", layer_blobs=[b"one", b"two"], with_nested_index=False, with_attestation=False)

    def put(self, path, text, mode=0o644):
        p = self.t / path
        p.parent.mkdir(parents=True, exist_ok=True)
        p.write_text(text, encoding="utf-8")
        p.chmod(mode)

    def image(self, code=0, **more):
        with tempfile.TemporaryDirectory(dir=self.t) as tmp:
            self.out = Path(tempfile.mkdtemp(dir=self.t))
            env = {"PATH": f"{self.t}/bin:{os.environ['PATH']}", "LANG": "C.UTF-8", "T": str(self.t), "TMPDIR": tmp, "PIPE_IN": f"{self.t}/in", "PIPE_OUT": str(self.out),
                   "PIPE_REPORT": f"{self.t}/report.json", **more}
            r = subprocess.run(["bash", "pipeline/run/server-image.sh"], cwd=KILN, env=env, capture_output=True, text=True)
        self.assertEqual(code, r.returncode, r.stdout + r.stderr)
        return r.stdout + r.stderr

    def asked(self, word):
        return next(x for x in (self.t / "asked").read_text().splitlines() if word in x)

    def test_the_builder_and_the_time_are_the_commits(self):
        self.image()
        self.assertRegex(self.asked("moby/buildkit@"), r" moby/buildkit@sha256:[0-9a-f]{64} ")
        build = self.asked("--frontend dockerfile.v0")
        for x in (f"build-arg:SOURCE_DATE_EPOCH={WHEN}", f"build-arg:KILN_VERSION={V}", "build-arg:KILN_CHANNEL=dev", "rewrite-timestamp=true"):
            self.assertIn(x, build)
        self.assertNotIn("context:ubuntu", build, "a release takes the Ubuntu of the day")
        with open(f"{KILN}/docker/server/Dockerfile", encoding="utf-8") as f:
            self.assertNotRegex(f.read(), re.compile("^# *syntax *=", re.M), "that would be a second builder, which no digest names")
        for p in (self.t / "src").rglob("*"):
            self.assertEqual(WHEN, p.stat().st_mtime, p)
        # The release stages read-only files. fetch-artifacts.sh copies the zip's mode into the finished image.
        self.assertEqual(0o555, stat.S_IMODE((self.t / "src/.artifacts/kilnctl").stat().st_mode))
        self.assertEqual(0o444, stat.S_IMODE((self.t / f"src/.artifacts/kiln-runtime-{V}.zip").stat().st_mode))
        for name in ("entrypoint.sh", "kilnctl", "kiln-healthcheck"):
            self.assertEqual(0o755, stat.S_IMODE((self.t / "src/scripts" / name).stat().st_mode))

    def test_an_update_brings_only_what_is_new(self):
        """A server that updates loads a layer again when it, or one below it, is other bytes than before. Kiln itself is new in every release."""
        with open(f"{KILN}/docker/server/Dockerfile", encoding="utf-8") as f:
            steps = re.findall(r"^(?:RUN|COPY|ADD)\b(?:.*\\\n)*.*", f.read().rsplit("\nFROM ", 1)[1], re.M)
        kiln = next(i for i, x in enumerate(steps) if "fetch-artifacts.sh" in x)
        self.assertEqual(3, kiln, "GE-Proton, the packages and SteamCMD come before Kiln")
        for x in steps[:kiln]:
            self.assertRegex(x, r'; \\\n    eval "\$UNTOUCHED"$', "its files would carry the release's time")
        for x in steps[kiln:]:
            self.assertNotRegex(x, "^(COPY|ADD).*(artifacts|ge-proton)", "it would lie in the image twice")

    def test_the_builder_ends_with_the_build_even_without_the_exit_trap(self):
        self.image(PIPE_MARK="this-run-1234")
        builder = self.asked("moby/buildkit@")
        self.assertNotIn(" -d ", builder)
        self.assertIn("--rm", builder)
        self.assertIn("--label kiln.run=this-run ", builder)
        self.assertIn("buildctl-daemonless.sh", (self.t / "asked").read_text())

    def test_the_archive_itself_is_started(self):
        self.image()
        made, loaded = (self.out / "image.tar").read_bytes(), (self.t / "loaded.tar").read_bytes()
        self.assertEqual((self.t / "made.tar").read_bytes(), made)
        self.assertTrue(loaded.endswith(made))
        with tarfile.open(fileobj=io.BytesIO(loaded)) as t:
            m = json.load(t.extractfile("manifest.json"))[0]
            self.assertEqual([b"one", b"two"], [t.extractfile(x).read() for x in m["Layers"]])
            json.load(t.extractfile(m["Config"]))

    def test_what_went_in_is_written_down_and_asked_for_again(self):
        self.image()
        text = (self.out / "ingredients.txt").read_text()
        builder, rest = text.split("\n", 1)
        self.assertIn(builder.removeprefix("builder "), self.asked("moby/buildkit@"))
        self.assertEqual(f"base {BASE}\nsteamcmd {'5c' * 32}\nge-proton {'6e' * 32}\n" + "".join(sorted(PACKAGES.splitlines(True))), rest)

        self.put("list", text)
        (self.t / "asked").unlink()
        self.image(PIPE_AGAIN=f"{self.t}/list")
        self.assertIn(f"context:ubuntu:24.04=docker-image://{BASE}", self.asked("--frontend dockerfile.v0"))

        self.put("packages", PACKAGES.replace("ubuntu8.9", "ubuntu8.10"))
        said = self.image(1, PIPE_AGAIN=f"{self.t}/list")
        self.assertIn("+package libc6:i386 2.39-0ubuntu8.10", said)
        self.assertEqual("INFRA", json.loads((self.t / "report.json").read_text())["verdict"], "Ubuntu went on: nobody's fault")

    def test_a_base_that_can_no_longer_be_fetched_is_not_a_different_build(self):
        self.image()
        self.put("list", (self.out / "ingredients.txt").read_text())
        self.put("unavailable", "")
        self.put("build.log", f"ERROR: failed to resolve source metadata for {BASE}: not found\n")
        self.image(1)
        self.assertFalse((self.t / "report.json").exists(), "an ordinary build still fails as before")
        self.image(1, PIPE_AGAIN=f"{self.t}/list")
        self.assertTrue((self.t / "report.json").exists(), "a replay must report unavailable ingredients")
        self.assertEqual("INFRA", json.loads((self.t / "report.json").read_text())["verdict"])

    def test_changed_steamcmd_is_reported_before_the_start_check(self):
        self.image()
        self.put("list", (self.out / "ingredients.txt").read_text())
        (self.t / "asked").unlink()
        self.put("build.log", LOG.replace("5c" * 32, "7d" * 32))
        said = self.image(1, PIPE_AGAIN=f"{self.t}/list")
        self.assertIn("+steamcmd " + "7d" * 32, said)
        self.assertEqual("INFRA", json.loads((self.t / "report.json").read_text())["verdict"])
        self.assertNotIn("/bin/bash", (self.t / "asked").read_text())

    def test_a_build_that_does_not_say_what_went_in_is_red(self):
        for gone, line in ((BASE, "base"), ("/tmp/steamcmd.tar.gz", "steamcmd"), ("/tmp/ge-proton.tar.gz\n", "ge-proton")):
            self.put("build.log", LOG.replace(gone, "\n"))
            self.assertIn(f'does not say what went in: no line "{line}', self.image(1))


if __name__ == "__main__":
    unittest.main()
