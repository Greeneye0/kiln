# SPDX-License-Identifier: MIT
"""A native suite may read only what its entry in pipeline/checks/native.toml names. The engine finds a suite that is red without the rest of the
repository, but only when the suite runs, and one that then only looks at less stays green. This test goes by the text: it follows a suite's shell,
Python and C++ files and wants each place of the repository that they name in code to be in the entry's src."""
import ast
import os
import posixpath
import re
import subprocess
import sys
import tomllib
import unittest

KILN = os.path.dirname(os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__)))))
sys.path.insert(0, f"{KILN}/tools/pipe")
from graph import pattern  # noqa: E402

TOP = "tools|mods|managed|crates|gpl|runtime|launcher|templates"
NAMED = {".sh": rf"(?:^|[\s\"'/=])((?:{TOP})/[\w./-]+)", ".cpp": rf"(?:\.\./|\"/)((?:{TOP})/[\w./-]+)"}
JOINED = rf"/ *[\"']((?:{TOP})(?:/[\w./-]+)?)[\"']((?: */ *[\"'][\w./-]+[\"'])*)"
# (suite, place): why the suite does not need it
NOT_READ = {
    ("native/core/tests/test-debug-descriptor.sh", "tools/lab/lab.sh"): "only with a lab of its own; without one it ends before",
    ("native/services/ui/tests/subsurface_mark_test.sh", "tools/kfc"): "only with the game's files (KILN_GAME); no check sets them",
}
# Some runner workspaces have the launcher's optional validator installed. Clean checkouts do not.
ajv = "launcher/node_modules/ajv/dist/2020.js"
if os.path.isfile(f"{KILN}/{ajv}"):
    NOT_READ["native/core/tests/test-debug-descriptor.sh", ajv] = "only the lab checks a live descriptor against its schema"


def code(name, text):
    """the text without comments and docstrings"""
    if name.endswith(".cpp"):
        return re.sub(r"(?m)^\s*//.*|\s//\s.*|/\*(?s:.*?)\*/", "", text)
    lines = re.sub(r"(?m)(^|\s)#(?!include).*", "", text).split("\n") if name.endswith(".sh") else text.split("\n")
    if name.endswith(".py"):
        for n in ast.walk(ast.parse(text)):
            if isinstance(n, ast.Expr) and isinstance(n.value, ast.Constant) and isinstance(n.value.value, str):
                lines[n.lineno - 1:n.end_lineno] = [""] * (n.end_lineno - n.lineno + 1)
        lines = [re.sub(r"(^|\s)#.*", "", x) for x in lines]
    return "\n".join(lines)


class Files:
    def __init__(self, texts):
        self.texts, self.known = texts, {}
        self.folders = {d for f in texts for d in self.above(f)}

    @staticmethod
    def above(f):
        while f := posixpath.dirname(f):
            yield f

    def look(self, f):
        """(the files beside f that it starts, builds or imports, the places outside native/ that it names)"""
        if f not in self.known:
            text, here, kind = code(f, self.texts[f]), posixpath.dirname(f), posixpath.splitext(f)[1]
            more = {posixpath.normpath(f"{here}/{x}") for x in re.findall(r"(?:\$\{?here\}?/|[\"'/ ]|^)((?:[\w-]+/)*[\w-]+\.(?:sh|py|cpp))\b", text)}
            more |= {f"{here}/{x}.py" for x in re.findall(r"(?m)^\s*(?:from|import) +(\w+)", text)} if kind == ".py" else set()
            places = set(re.findall(NAMED[kind], text)) if kind in NAMED else set()
            places |= {"/".join([a, *re.findall(r"[\w./-]*\w", b)]) for a, b in re.findall(JOINED, text)} if kind == ".py" else set()
            self.known[f] = {x for x in more if x in self.texts and x != f}, {x.rstrip("/") for x in places}
        return self.known[f]

    def outside(self, suite, src):
        """{(place, the file that names it)} of the suite that src leaves out"""
        seen, todo, out = set(), [suite], set()
        while todo:
            f = todo.pop()
            if f not in seen:
                seen.add(f)
                more, places = self.look(f)
                todo += more
                out |= {(p, f) for p in places if (p in self.texts or p in self.folders) and not src(p)}
        return out


def matcher(patterns):
    yes, no = ([pattern(p.lstrip("!")) for p in patterns if p.startswith("!") == out] for out in (False, True))
    return lambda f: any(x.fullmatch(f) for x in yes) and not any(x.fullmatch(f) for x in no)


class Inputs(unittest.TestCase):
    maxDiff = None

    def test_a_suite_names_no_place_that_its_entry_leaves_out(self):
        names = [os.path.relpath(f"{d}/{f}", KILN) for top in ("native", *TOP.split("|")) for d, _, fs in os.walk(f"{KILN}/{top}") for f in fs]
        texts = dict.fromkeys(names, "")
        for f in names:
            if f.startswith("native/") and not f.startswith("native/third_party/") and f.endswith((".sh", ".py", ".cpp")):
                with open(f"{KILN}/{f}", encoding="utf-8", errors="replace") as t:
                    texts[f] = t.read()
        files, bad, used, suites = Files(texts), [], set(), 0
        with open(f"{KILN}/pipeline/checks/native.toml", "rb") as f:
            entries = {k: e for k, e in tomllib.load(f)["check"].items() if "'native/" in str(e.get("discover"))}
        for name, e in entries.items():
            hit, seen = matcher(e["discover"]), matcher(e["src"])
            has = {p for f in names if seen(f) for p in (f, *files.above(f))}
            for suite in (f for f in names if f.startswith("native/") and hit(f)):
                suites += 1
                for place, by in sorted(files.outside(suite, has.__contains__)):
                    used.add((suite, place))
                    if (suite, place) not in NOT_READ:
                        bad.append(f"{name}: {suite} needs {place}" + (f" ({by})" if by != suite else ""))
        self.assertGreater(suites, 400)
        self.assertEqual("", "\n".join(bad), "name them in the entry's src, or put the suite into an entry that sees them")
        self.assertEqual(set(), set(NOT_READ) - used, "not needed any more: take them out of NOT_READ")

    def test_what_it_finds(self):
        files = Files({"native/x/tests/run.sh": 'python3 -I "$here/a_test.py"\ng++ "$here/b.cpp"\n# tools/no/a.sh\n"$repo/tools/cook/build.sh" >/dev/null\n',
                       "native/x/tests/a_test.py": '"""as tools/no/a.sh does"""\nimport c\nsys.path.insert(0, str(ROOT / "tools" / "port"))\n',
                       "native/x/tests/b.cpp": '// ../mods/no/n.cpp\n#include "../../../mods/probe/p.cpp"\nx = top + "/mods/samples/s.json"; say("as tools/no/a.sh");\n',
                       "native/x/tests/c.py": "NATIVE = [ABI.parents[2] / 'gpl']\nDATA = ROOT / 'runtime/words'  # tools/no/a.sh\n",
                       **dict.fromkeys(("tools/no/a.sh", "tools/cook/build.sh", "tools/port/p.py", "mods/no/n.cpp", "mods/probe/p.cpp", "mods/samples/s.json",
                                        "gpl/g.h", "runtime/words/de.json"), "")})
        everything = {"tools/cook/build.sh", "tools/port", "mods/probe/p.cpp", "mods/samples/s.json", "gpl", "runtime/words"}
        self.assertEqual(everything, {p for p, _ in files.outside("native/x/tests/run.sh", lambda p: False)})
        self.assertEqual({"gpl"}, {p for p, _ in files.outside("native/x/tests/run.sh", (everything - {"gpl"}).__contains__)})


if __name__ == "__main__":
    unittest.main()
