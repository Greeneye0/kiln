// SPDX-License-Identifier: MIT
// The models of looks that wear another look's model file in their own way (assets.cpp append_own_looks, cut out by tests/run.sh into
// own_looks.inc): the cook's list beside assets.json is read as more entries of it, only new cooked resources are taken, and a list that
// is not there, not this machine's or not readable adds nothing.
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"

namespace fs = std::filesystem;
using json = nlohmann::json;

#include "own_looks.inc"

static int g_fail = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fail;
}

struct List {
    const char* text = nullptr;  // null: there is no list
    bool readable = true, made = true;
    json entries = json::array({{{"kind", "blob"}, {"file", "cooked/hat.blob"}}});
    std::string said;

    explicit List(const char* t) : text(t) {}
    size_t added() {
        const size_t before = entries.size();
        const fs::path file = fs::path("mod/assets") / "cooked" / "looks.v1.json";
        said = append_own_looks(
            "mod/assets", &entries, [&](const fs::path& f) { return text && f == file; },
            [&](const fs::path& f, std::vector<uint8_t>* out, std::string* why) {
                if (!readable || f != file) return *why = "cannot be read", false;
                for (const char* c = text; *c; ++c) out->push_back(static_cast<uint8_t>(*c));
                return true;
            },
            [&](const fs::path&, const std::vector<uint8_t>&) { return made; });
        return entries.size() - before;
    }
};

int main() {
    const char* good =
        R"({"format": 1, "entries": [{"kind": "resource", "guid": "g", "type": "keen::RenderModel", "part": 0, "file": "cooked/hat-look-90f17e2b.bin",
            "mode": "new", "patch": [{"offset": 8, "blob": "cooked/hat.blob"}]}]})";
    List a(good);
    check(a.added() == 1 && a.said.empty(), "the list's model is one more entry");
    check(a.entries[1]["file"] == "cooked/hat-look-90f17e2b.bin" && a.entries[1]["patch"][0]["blob"] == "cooked/hat.blob", "as the cook wrote it, after the manifest's");
    List none(nullptr);
    check(none.added() == 0 && none.said.empty(), "a mod without such looks: nothing, and nothing said");
    List unread(good);
    unread.readable = false;
    check(unread.added() == 0 && unread.said.find("cannot be read") != std::string::npos, "a list that can't be read is said");
    List theirs(good);
    theirs.made = false;
    check(theirs.added() == 0 && theirs.said.empty(), "a list this game's cook did not make is not used (made_here says so)");
    for (const char* bad : {"", "[]", "{", "{}", R"({"entries": {}})", R"({"entries": null})"}) {
        List l(bad);
        check(l.added() == 0 && !l.said.empty(), "not a list of entries");
    }
    List odd(R"({"entries": [1, null, "x", {"kind": 5}, {"kind": "icon", "mode": "new", "file": "cooked/a.png"}, {"kind": "resource", "mode": "override", "file": "cooked/a.bin"},
                             {"kind": "resource", "mode": "new", "file": "../a.bin"}, {"kind": "resource", "mode": "new", "file": "cooked/a.bin"}]})");
    check(odd.added() == 1 && odd.said.find("7 entries") != std::string::npos, "only new cooked resources are taken, the rest is said");
    std::printf("%s\n", g_fail ? "FAILED" : "all passed");
    return g_fail != 0;
}
