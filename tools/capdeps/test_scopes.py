#!/usr/bin/env python3
"""Tests of tools/capdeps/scopes.py: python3 -I tools/capdeps/test_scopes.py"""
import os
import sys
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import scopes  # noqa: E402


class Names(unittest.TestCase):
    def names(self, path, text, whole=None):
        got = sorted(scopes.scopes(path, text), key=lambda s: (s.first, -s.last))
        return [(s.name, s.first, s.last) for s in got if whole is None or s.whole == whole]

    def at(self, path, text, line):
        got = [s for s in scopes.scopes(path, text) if s.first <= line <= s.last]
        return min(got, key=lambda s: s.last - s.first).name if got else None

    def test_c_functions_types_members_constants_and_macros(self):
        self.assertEqual(self.names("a.cpp", """#include <x>
namespace kiln { namespace {
// Reads it.
// Twice.
static int read(const Row* r, int (*f)(int) = nullptr) {
    if (r) { return f(1); }
    auto g = [&](int a) { return a; };
    return 0;
}
struct Row : Base<int> {
    int size = 0;   // bytes
    int count() const { return n_; }
    std::array<int, 4> n_{};
};
constexpr Row kRows[] = {
    {1}, {2},
};
template <class T, int N> std::vector<T> Table<T, N>::all(T a) const noexcept(true) {
}
}  // namespace
#define TWICE(x) \\
    ((x) * 2)
Table::Table(int a) : base_(a), rows_{a} {
    go();
}
bool operator==(const Row& a, const Row& b) { return true; }
}
"""), [("read", 3, 9), ("Row", 10, 14), ("Row::size", 11, 11), ("Row::count", 12, 12), ("Row::n_", 13, 13), ("kRows", 15, 17),
       ("Table::all", 18, 19), ("TWICE", 21, 22), ("Table::Table", 23, 25), ("operator==", 26, 26)])

    def test_strings_comments_and_chars_hold_no_braces(self):
        text = 'void a() { say("}{\\"{"); char c = \'{\'; int n = 1\'000\'000; /* } */ // {\n}\nvoid b() { const char* j = R"({"a": {"b": "}"})"; }\nvoid c() {}\n'
        self.assertEqual(self.names("a.cpp", text), [("a", 1, 2), ("b", 3, 3), ("c", 4, 4)])

    def test_preprocessor_branches_that_open_the_same_function(self):
        text = "#if A\nvoid f(int a) {\n#else\nvoid f() {\n#endif\n    go();\n}\nvoid g() {\n}\n"
        self.assertEqual(self.names("a.cpp", text), [("f", 2, 7), ("g", 8, 9)])

    def test_the_c_interface_in_a_header(self):
        text = '#ifdef __cplusplus\nextern "C" {\n#endif\n#define KILN_X_SERVICE "kiln.x"\ntypedef struct KilnXApi {\n    uint32_t size;\n' \
               '    KilnResult(KILN_CALL* get)(KilnEntity e,\n        int* out);\n} KilnXApi;\n#ifdef __cplusplus\n}\n#endif\n'
        self.assertEqual(self.names("x.h", text), [("KILN_X_SERVICE", 4, 4), ("KilnXApi", 5, 9), ("KilnXApi::size", 6, 6), ("KilnXApi::get", 7, 8)])

    def test_a_struct_named_after_its_braces_and_calls_through_pointers(self):
        text = "typedef struct {\n    int a;\n} Row;\nstatic struct { int a; } g_row;\nusing Hook = void(__fastcall*)(void* self);\nusing std::move;\n" \
               "static Hook g_hook;\nvoid run(void (*go)(int), int n) {\n}\nint (*g_go[2])(int);\n"
        self.assertEqual(self.names("a.cpp", text), [("Row", 1, 3), ("g_row", 4, 4), ("Hook", 5, 5), ("g_hook", 7, 7), ("run", 8, 9), ("g_go", 10, 10)])

    def test_csharp(self):
        text = '''using System;
namespace Kiln.Rules;
/// <summary>Zones.</summary>
[Service("x{")]
public sealed partial class Zones(int seed) : Base(seed), IDisposable
{
    public const string Name = "a}";
    public int Count { get; private set; } = 3;
    public string Text => $"{Name["x"]}{{";
    [Tick] internal static bool Try<T>(T a, out int b) where T : class
    {
        void Local() { }
        b = 1; return true;
    }
    static readonly Dictionary<int, string> _all = new() { [1] = "a" };
    enum Kind { A, B }
}
'''
        self.assertEqual(self.names("a.cs", text), [
            ("Zones", 3, 17), ("Zones.Name", 7, 7), ("Zones.Count", 8, 8), ("Zones.Text", 9, 9), ("Zones.Try", 10, 14), ("Zones._all", 15, 15), ("Zones.Kind", 16, 16)])

    def test_rust(self):
        text = "pub fn all<'a>(x: &'a str) -> Option<&'a str> {\n    None\n}\nimpl Reader {\n    fn next(&mut self) -> u8 { b'{' }\n}\n"
        self.assertEqual(self.names("a.rs", text), [("all", 1, 3), ("Reader", 4, 6), ("Reader::next", 5, 5)])

    def test_python(self):
        text = '"""Doc."""\nimport os\n\nROWS = [\n    1,\n]\n\n\n# why\n@wraps\ndef f(a,\n      b):\n    """def not_one():"""\n    def inner():\n        pass\n\n    return 1\n\n\nclass A:\n    x = 1\n\n    def g(self):\n        pass\n\n\nprint(f)\n'
        self.assertEqual(self.names("a.py", text), [("ROWS", 4, 6), ("f", 9, 17), ("A", 20, 24), ("A.g", 23, 24)])

    def test_json_keys_of_the_first_two_levels(self):
        text = '{\n  "format": 1,\n  "symbols": {\n    "ui/Frame": {\n      "pattern": "a: {b"\n    },\n    "a b": 1\n  },\n  "list": [\n    {"x": 1}\n  ]\n}\n'
        self.assertEqual(self.names("a.json", text), [("format", 2, 2), ("symbols", 3, 8), ("ui/Frame", 4, 6), ("list", 9, 11)])

    def test_headings_and_shell_functions(self):
        self.assertEqual(self.names("a.md", "x\n# The `one`: 2 things\ntext\n```\n# not one\n```\n## Next\n"), [("the-one-2-things", 2, 6), ("next", 7, 8)])
        self.assertEqual(self.names("a.sh", "set -e\nrun() {\n  a\n}\nshort() { b; }\nc\n"), [("run", 2, 4), ("short", 5, 5)])
        self.assertEqual(scopes.scopes("a.txt", "a() {\n}\n"), [])

    def test_an_unfinished_file_ends(self):
        for text in ("void f() {", "}}}", "/* never", '"never', "#if A", "struct {", "((((", "'"):
            for path in ("a.cpp", "a.cs", "a.py", "a.json", "a.md", "a.sh"):
                scopes.scopes(path, text)


if __name__ == "__main__":
    unittest.main()
