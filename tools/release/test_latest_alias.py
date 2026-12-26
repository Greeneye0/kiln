#!/usr/bin/env python3
"""publish.sh latest_api and latest_mcp: the /kiln/api/ alias and the hosted MCP data only move forward, so a release that
cannot ask the host which release they name now (ssh fails) leaves them, instead of reading that as "no alias yet" and
moving them, maybe back to an older line. The two functions are taken out of publish.sh and run with a stand-in ssh.
Run: python3 tools/release/test_latest_alias.py
"""
import os
import re
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[1]

# ssh stand-in: logs its arguments; a readlink gets $STUB_READLINK_RC (255: ssh could not connect, 1: no such link)
SSH = """#!/usr/bin/env bash
printf '%s\\n' "$*" >> "$STUB_LOG"
if [[ $2 == readlink ]]; then
  [[ ${STUB_READLINK_RC:-0} == 0 ]] && printf '%s' "${STUB_CURRENT:-}"
  exit "${STUB_READLINK_RC:-0}"
fi
exit 0
"""


def function(text, name):
    m = re.search(r"^" + name + r"\(\) \{\n.*?^\}\n", text, re.S | re.M)
    assert m, name
    return m.group(0)


class LatestAlias(unittest.TestCase):
    def setUp(self):
        self.d = Path(tempfile.mkdtemp())
        self.addCleanup(shutil.rmtree, self.d, ignore_errors=True)
        publish = (HERE / "publish.sh").read_text(encoding="utf-8")
        self.functions = self.d / "latest.sh"
        self.functions.write_text(function(publish, "latest_api") + function(publish, "latest_mcp"), encoding="utf-8",
                                  newline="\n")
        self.name = "0.2.0-dev.33.40"
        rel = self.d / "release"
        (rel / "sdk/api").mkdir(parents=True)
        (rel / "sdk/api/index.html").write_text("api")
        (rel / f"sdk/kiln-mcp-data-{self.name}.zip").write_bytes(b"zip")
        self.bin = self.d / "bin"
        self.bin.mkdir()
        for tool, text in (("ssh", SSH), ("curl", "#!/usr/bin/env bash\nexit 0\n")):
            (self.bin / tool).write_text(text, encoding="utf-8", newline="\n")
            (self.bin / tool).chmod(0o755)
        self.log = self.d / "ssh.log"

    def run_fn(self, fn, readlink_rc, current=""):
        script = ('set -euo pipefail; source "$1"; r() { "$@"; }; dir=$2; repo_dir=$3; name=$4; host=h; remote=/srv/kiln; dry=0; '
                  + fn)
        env = dict(os.environ, STUB_LOG=str(self.log), STUB_READLINK_RC=str(readlink_rc), STUB_CURRENT=current,
                   PATH=str(self.bin) + os.pathsep + os.environ["PATH"])
        r = subprocess.run(["bash", "-c", script, "test", self.functions.as_posix(), (self.d / "release").as_posix(),
                            REPO.as_posix(), self.name], capture_output=True, text=True, timeout=60, env=env)
        self.assertEqual(r.returncode, 0, r.stdout + r.stderr)
        calls = self.log.read_text().splitlines() if self.log.exists() else []
        return r.stdout + r.stderr, [c for c in calls if " readlink " not in f" {c} "]

    def test_the_api_alias_moves_when_there_is_none_yet(self):
        _, moves = self.run_fn("latest_api", 1)
        self.assertTrue(any("ln -sfn" in c for c in moves), moves)

    def test_the_api_alias_stays_when_the_host_cannot_be_asked(self):
        out, moves = self.run_fn("latest_api", 255)
        self.assertEqual(moves, [])
        self.assertIn("WARNING", out)

    def test_the_mcp_data_moves_when_there_is_none_yet(self):
        _, moves = self.run_fn("latest_mcp", 1)
        self.assertTrue(any("current.zip" in c for c in moves), moves)

    def test_the_mcp_data_stays_when_the_host_cannot_be_asked(self):
        out, moves = self.run_fn("latest_mcp", 255)
        self.assertEqual(moves, [])
        self.assertIn("WARNING", out)

    def test_a_newer_alias_stays(self):
        _, moves = self.run_fn("latest_api", 0, current="downloads/0.2.0-dev.34/sdk/api")
        self.assertEqual(moves, [])


if __name__ == "__main__":
    unittest.main()
