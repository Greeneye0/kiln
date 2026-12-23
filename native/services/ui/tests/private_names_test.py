#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""No file's private variable hides behind a shared one of the same name, over the native sources.

    namespace { const KilnApi* g_api; int f() { return g_api->size; } }     // this file's own
    namespace kui::part { void ready(const KilnApi* a) { g_api = a; } }     // sets kui::g_api of ui.h, not the one above

It compiles without a word, and the private one stays empty: kiln-ui's start ended in it (character overlays, 1.0), and
render textures did not know the world they were made in. So: a name in a file's unnamed namespace must not also be a
variable of an included header's namespace when the file has code in that namespace, where the header's name is found
first. Use the shared one (`using kui::g_api;`) or another name.
"""
import pathlib
import re
import sys

NATIVE = pathlib.Path(__file__).resolve().parents[3]
NOISE = re.compile(r'R"(\w*)\((?:.|\n)*?\)\1"|//[^\n]*|/\*(?:.|\n)*?\*/|"(?:\\.|[^"\\\n])*"|\'(?:\\.|[^\'\\\n])\'')
NAMESPACE = re.compile(r"\bnamespace\s*([\w:]*)\s*$")
TYPE = r"(?:(?:static|inline|constexpr|constinit|thread_local|const|volatile)\s+)*[\w:]+(?:<[^;{}]*>)?(?:\s*[*&]+\s*|\s+)(?:const\s+)?"
PRIVATE = re.compile(r"\s*(?!(?:extern|using|typedef|return|friend|namespace|static_assert)\b)" + TYPE + r"(\w+)\s*(?:\[[^\]]*\]\s*)*[={;]")
SHARED = re.compile(r"\s*(?:extern|inline)\s+" + TYPE + r"(\w+)\s*(?:\[[^\]]*\]\s*)*[={;]")
UNNAMED = "<unnamed>"


def lines_at_namespace_scope(text):
    """(line number, line, namespace path) of every line outside functions and types."""
    text = NOISE.sub(lambda m: "\n" * m[0].count("\n") if m[0][0] == "/" else '""' + "\n" * m[0].count("\n"), text)
    stack, head = [], ""  # (a namespace, its name)
    for number, line in enumerate(text.split("\n"), 1):
        if all(is_ns for is_ns, _ in stack):
            yield number, line, tuple(part for _, name in stack for part in name.split("::") if part)
        at = 0
        for m in re.finditer(r"[{};]", line):
            head += line[at:m.start()]
            at = m.end()
            if m[0] == "{":
                ns = NAMESPACE.search(head)
                stack.append((True, ns[1] or UNNAMED) if ns else (bool(re.search(r'extern\s*""\s*$', head)), ""))
            elif m[0] == "}" and stack:
                stack.pop()
            head = ""
        head += line[at:] + "\n"


def shared_names(header, cache):
    if header not in cache:
        cache[header] = {m[1]: ns for _, line, ns in lines_at_namespace_scope(header.read_text(errors="replace"))
                         if ns and UNNAMED not in ns and (m := SHARED.match(line))}
    return cache[header]


def hidden(source, cache):
    text = source.read_text(errors="replace")
    shared = {}
    for include in re.findall(r'^#include "([^"]+)"', text, re.M):
        header = (source.parent / include).resolve()
        if header.is_file():
            shared.update({name: (ns, header.name) for name, ns in shared_names(header, cache).items()})
    if not shared:
        return []
    lines = list(lines_at_namespace_scope(text))
    opened = {ns for _, _, ns in lines}
    out = []
    for number, line, ns in lines:
        m = PRIVATE.match(line)
        if not m or m[1] not in shared or UNNAMED not in ns:
            continue
        outer, (theirs, header) = ns[:ns.index(UNNAMED)], shared[m[1]]
        if len(outer) < len(theirs) and theirs[:len(outer)] == outer and any(o[:len(theirs)] == theirs for o in opened):
            out.append(f"{number}: its own {m[1]} stays unseen in namespace {'::'.join(theirs)}, where {m[1]} is {header}'s")
    return out


def self_test(tmp):
    (tmp / "shared.h").write_text("namespace kui {\nextern const Api* g_api;\nextern int g_free;\nnamespace deep {\ninline int g_deep = 1;\n}\n}\n")
    head = '#include "shared.h"\n'
    cases = {  # source -> how many it must find
        head + "namespace {\nconst Api* g_api = nullptr;\n}\nnamespace kui::part { void ready() {} \n int x;\n}\n": 1,
        head + "namespace {\nusing kui::g_api;\n}\nnamespace kui::part {\nint x;\n}\n": 0,
        head + "namespace {\nconst Api* g_api = nullptr;\n}\nint main() {}\n": 0,              # no code in kui
        head + "namespace kui {\nconst Api* g_api = nullptr;\n}\n": 0,                          # the definition itself
        head + "namespace kui {\nnamespace {\nint g_free = 0;\n}\nint x;\n}\n": 0,              # ambiguous: the compiler says so
        head + "namespace kui {\nnamespace {\nint g_deep = 0;\n}\nnamespace deep {\nint x;\n}\n}\n": 1,
        head + "namespace {\nvoid f() {\n    const Api* g_api = nullptr;\n}\n}\nnamespace kui {\nint x;\n}\n": 0,  # a local
        head + "// namespace {\nnamespace kui {\nconst char* s = \"namespace {\";\nint x;\n}\n": 0,
    }
    for i, (text, want) in enumerate(cases.items()):
        source = tmp / f"case{i}.cpp"
        source.write_text(text)
        got = hidden(source, {})
        assert len(got) == want, f"self test {i}: {got}"


def main():
    import tempfile

    with tempfile.TemporaryDirectory() as tmp:
        self_test(pathlib.Path(tmp))
    sources = sorted(p for p in NATIVE.rglob("*.cpp") if not {"third_party", "build"} & set(p.relative_to(NATIVE).parts))
    assert len(sources) > 300, f"only {len(sources)} sources under {NATIVE}"
    cache, bad = {}, 0
    for source in sources:
        for line in hidden(source, cache):
            bad += 1
            print(f"{source.relative_to(NATIVE.parent)}:{line}")
    print(f"private names: {len(sources)} files, {bad} hidden")
    return 1 if bad else 0


if __name__ == "__main__":
    sys.exit(main())
