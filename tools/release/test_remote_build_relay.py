#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""remote-build.sh's relay.json (step 3): the values reach the file as they are, whatever characters a path holds. The block is
cut out of remote-build.sh and run alone with stand-in values; nothing is built or signed.
Run: python3 -I tools/release/test_remote_build_relay.py"""
import json, os, re, subprocess, tempfile, unittest
from pathlib import Path
HERE = Path(__file__).resolve().parent
NO_CONV = {"MSYS2_ARG_CONV_EXCL": "*", "MSYS_NO_PATHCONV": "1"}  # (Git for Windows: /t/x stays /t/x for a Windows python)


def relay_block():
    text = (HERE / "remote-build.sh").read_text()
    m = re.search(r'^(?:R_HOST=.*?)?python3 -I - "\$r/relay\.json".*?^PY$', text, re.S | re.M)  # (with the values it is given)
    assert m, "the relay.json block is not in remote-build.sh"
    return m.group(0)


class RelayJson(unittest.TestCase):
    def test_a_path_with_a_quote_or_a_backslash_reaches_relay_json_as_it_is(self):
        with tempfile.TemporaryDirectory(prefix="relay-json-") as d:
            d = Path(os.path.realpath(d))
            odd = 'runs/a "quoted" name\\new'
            v = {"host": "build.example", "runner": "hq", "tools": f"/srv/{odd}/tools", "base": "/vm/base", "name": "kiln-1",
                 "vm_work": "/vm/work", "got": f"/out/{odd}", "version": "0.2.0", "rel": "0.2.0-dev.1", "build_id": "b7",
                 "r": str(d).replace("\\", "/"), "job": "4242", "last_runtime": "/last/runtime.zip", "once": "/t/authenticode.sh",
                 "pyzip": "/py/python.zip", "nsis": "/opt/nsis", "key": f"/keys/{odd}.key", "tauri": "/t/tauri", "early": "1"}
            script = "".join(f"{k}={json.dumps(x)}\n" for k, x in v.items())
            script += 'ssh=(ssh -p 22 "build.example")\nsigner=(/t/authenticode.sh sign)\n' + relay_block() + "\n"
            r = subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=60,
                               env={**os.environ, **NO_CONV, "KILN_REMOTE_SIGN_NEW": "a.dll b.dll"})
            self.assertEqual(0, r.returncode, r.stderr)
            got = json.loads((d / "relay.json").read_text())
            self.assertEqual(got["ssh"], ["ssh", "-p", "22", "build.example"])
            self.assertEqual(got["signer"], ["/t/authenticode.sh", "sign"])
            self.assertEqual(got["tools"], v["tools"])
            self.assertEqual(got["out"], v["got"])
            self.assertEqual(got["key"], v["key"])
            self.assertEqual(got["relay"], "/vm/base/kiln-1/relay")
            self.assertEqual(got["vm_out"], "/vm/base/kiln-1/out")
            self.assertEqual(got["tmp"], v["r"] + "/tmp")
            self.assertEqual(got["pid"], 4242)
            self.assertEqual(got["allow_new"], ["a.dll", "b.dll"])
            self.assertEqual(got["signer_once"], ["/t/authenticode.sh", "sign-once"])
            self.assertEqual(got["foreign_dirs"], ["/opt/nsis/share/nsis/Plugins/x86-unicode", v["r"] + "/last"])
            self.assertEqual(got["foreign_zips"], ["/py/python.zip"])
            self.assertEqual(got["tauri"], ["/t/tauri"])
            self.assertIs(got["early"], True)
            self.assertEqual((got["host"], got["runner"], got["version"], got["name"], got["build_id"], got["last_runtime"]),
                             ("build.example", "hq", "0.2.0", "0.2.0-dev.1", "b7", "/last/runtime.zip"))

    def test_no_sign_once_tool_gives_none(self):
        with tempfile.TemporaryDirectory(prefix="relay-json-") as d:
            d = Path(os.path.realpath(d))
            script = "".join(f"{k}={json.dumps(x)}\n" for k, x in {"r": str(d).replace("\\", "/"), "job": "1", "once": ""}.items())
            script += 'ssh=(ssh)\nsigner=(s)\n' + relay_block() + "\n"
            r = subprocess.run(["bash", "-c", script], capture_output=True, text=True, timeout=60, env={**os.environ, **NO_CONV})
            self.assertEqual(0, r.returncode, r.stderr)
            got = json.loads((d / "relay.json").read_text())
            self.assertIsNone(got["signer_once"])
            self.assertIs(got["early"], False)  # (no early: the files come after the build)
            self.assertEqual(got["allow_new"], [])


if __name__ == "__main__":
    unittest.main()
