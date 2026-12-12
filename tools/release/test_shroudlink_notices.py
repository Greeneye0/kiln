#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Shroudlink release notices use the DLL's locked Windows dependencies."""

import importlib.util
import json
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

HERE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("notices", HERE / "lib" / "notices.py")
notices = importlib.util.module_from_spec(spec)
spec.loader.exec_module(notices)


class ShroudlinkNoticesTests(unittest.TestCase):
    def test_export_without_shroudlink_skips_cargo(self):
        with tempfile.TemporaryDirectory() as src, patch.object(notices.subprocess, "check_output") as cargo:
            self.assertEqual(notices.shroudlink_crates(src), [])
            cargo.assert_not_called()

    def test_native_udis86_notice_is_separate_from_the_rust_wrapper(self):
        members = ["shroudlink-server"]
        packages = [dict(id=name, name=name, version="0.2.1", license="MIT", repository="source",
                         manifest_path=str(HERE / name / "Cargo.toml"), authors=["Alice <alice@example.com>"])
                    for name in members + ["libudis86-sys"]]
        nodes = [dict(id=members[0], deps=[dict(name="libudis86_sys", pkg="libudis86-sys", dep_kinds=[dict(kind=None)])]),
                 dict(id="libudis86-sys", deps=[])]
        meta = dict(workspace_members=members, packages=packages, resolve=dict(nodes=nodes))
        with patch.object(notices.subprocess, "check_output", return_value=json.dumps(meta)):
            _, wrapper, native = notices.shroudlink_crates(HERE.parent.parent)
        self.assertEqual(wrapper[2], "MIT")
        self.assertIn("Copyright (c) Alice", wrapper[-1][0][1])
        self.assertEqual(native[2], "BSD-2-Clause")
        self.assertIn("Vivek Thampi", native[-1][0][1])
        self.assertIn("Redistributions in binary form", native[-1][0][1])

    def test_only_normal_dependencies_of_the_windows_server(self):
        with tempfile.TemporaryDirectory() as src:
            root = Path(src) / "native" / "plugins" / "shroudlink"
            (root / "upstream").mkdir(parents=True)
            (root / "Cargo.toml").touch()
            (root / "upstream" / "LICENSE").write_text("server notice")
            (root / "dep").mkdir()
            (root / "dep" / "terms").write_text("dependency notice")
            members = ["shroudlink-server", "common", "client-bridge"]
            packages = [dict(id=name, name=name, version="1.2.3", license="MIT",
                             manifest_path=str(root / name / "Cargo.toml"))
                        for name in members + ["cc", "tests", "client", "dep"]]
            packages[-1]["license_file"] = "terms"

            def edge(name, kind=None):
                return dict(name=name, pkg=name, dep_kinds=[dict(kind=kind)])

            nodes = [dict(id=members[0], deps=[edge("common"), edge("cc", "build"), edge("tests", "dev")]),
                     dict(id="common", deps=[edge("dep")]), dict(id="client-bridge", deps=[edge("client")]),
                     dict(id="dep", deps=[])]
            meta = dict(workspace_members=members, packages=packages, resolve=dict(nodes=nodes))
            with patch.object(notices.subprocess, "check_output", return_value=json.dumps(meta)) as cargo:
                entries = notices.shroudlink_crates(src)
                cargo.assert_called_once_with(
                    ["cargo", "metadata", "--format-version", "1", "--locked", "--offline", "--filter-platform",
                     "x86_64-pc-windows-msvc", "--features", "shroudlink-server/kiln"], cwd=str(root))
            self.assertEqual([e[:3] for e in entries], [("kiln-shroudlink.dll", "1.2.3", "MIT"), ("dep", "1.2.3", "MIT")])
            self.assertEqual(entries[0][-1], [("LICENSE", "server notice")])
            self.assertEqual(entries[1][-1], [("terms", "dependency notice")])
            meta["workspace_members"] = members[1:]
            with patch.object(notices.subprocess, "check_output", return_value=json.dumps(meta)):
                with self.assertRaisesRegex(RuntimeError, "shroudlink-server"):
                    notices.shroudlink_crates(src)


if __name__ == "__main__":
    unittest.main()
