// SPDX-License-Identifier: MIT
// A resource entry's "patch" list (assets.cpp patch_resource, cut out by tests/run.sh into patch_resource.inc): a patch that
// cannot be made (a refused path, an unreadable blob, an offset past the resource's end, a blob Kiln cannot serve, a blob this
// game's cook did not make) leaves the resource out whole, so the game is never handed a resource whose ContentHash was not
// filled in; a good list writes each blob's hash at its offset.
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <map>
#include <string>
#include <utility>
#include <vector>

#include "nlohmann/json.hpp"

namespace fs = std::filesystem;
using json = nlohmann::json;

struct HashK {
    uint32_t size, h0, h1, h2;
};
static HashK content_hash_of(const void* data, size_t len) {
    const auto* p = static_cast<const uint8_t*>(data);
    return {static_cast<uint32_t>(len), len ? p[0] + 1u : 1u, 2u, 3u};
}
// a stand-in for assets.cpp safe_path: ".." refused, everything else under base
static bool safe_path(const fs::path& base, const std::string& rel, fs::path* out, std::string* why) {
    if (rel.empty() || rel.find("..") != std::string::npos) {
        *why = "outside the mod's assets folder";
        return false;
    }
    *out = base / rel;
    return true;
}

#include "patch_resource.inc"

static int g_fail = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fail;
}

struct Mod {
    std::map<std::string, std::vector<uint8_t>> files;  // blob name -> bytes; a missing name cannot be read
    std::string not_made;                               // a blob this game's cook did not make
    bool serve = true;
    std::map<std::string, HashK> meshes;                                  // whether Kiln can take a blob
    int added = 0;
    std::vector<std::string> fails;

    bool run(const char* list, std::vector<uint8_t>* res, bool look = false) {
        const fs::path base = "mod/assets";
        auto read = [&](const fs::path& p, std::vector<uint8_t>* out, std::string* why) {
            const auto it = files.find(p.lexically_relative(base).generic_string());
            if (it == files.end()) {
                *why = "cannot be read";
                return false;
            }
            *out = it->second;
            return true;
        };
        auto made_here = [&](const fs::path& p, const std::vector<uint8_t>&) {
            return p.lexically_relative(base).generic_string() != not_made;
        };
        auto fail = [&](const std::string& m) { fails.push_back(m); };
        auto add = [&](const std::vector<uint8_t>&) { return serve ? (++added, true) : false; };
        return patch_resource(json::parse(list), base, res, read, made_here, fail, add, look ? &meshes : nullptr);
    }
};

int main() {
    const std::vector<uint8_t> blank(48, 0xEE);
    {
        Mod m;
        auto res = blank;
        check(m.run("null", &res) && !m.added && res == blank, "a null optional list has no patches");
    }
    {
        Mod m;
        m.files = {{"a.blob", {7, 7}}, {"b.blob", {9}}};
        std::vector<uint8_t> res = blank;
        const bool ok = m.run(R"([{"blob": "a.blob", "offset": 0}, {"blob": "b.blob", "offset": 32}])", &res);
        HashK a, b;
        std::memcpy(&a, res.data(), 16);
        std::memcpy(&b, res.data() + 32, 16);
        check(ok && m.fails.empty() && m.added == 2 && a.size == 2 && a.h0 == 8 && b.size == 1 && b.h0 == 10 && res[16] == 0xEE,
              "a good list writes each blob's hash at its offset and serves both blobs");
    }
    {
        Mod m;
        m.files = {{"coat.blob", {7, 7}}};
        const char* patch = R"([{"blob": "coat.blob", "offset": 0}])";
        auto res = blank;
        check(!m.run(patch, &res, true) && !m.added, "a stale list cannot patch a look onto another mesh");
        const auto expected = content_hash_of(m.files["coat.blob"].data(), 2);
        std::memcpy(res.data(), &expected, sizeof expected);
        check(m.run(patch, &res, true), "a matching mesh loads");
        m.files.clear();
        check(m.run(patch, &res, true) && m.added == 1, "another colour reuses the mesh already served");
        res = blank;
        check(!m.run(patch, &res, true), "another colour still has to match the shared mesh");
    }
    struct Case {
        const char* what;
        const char* list;
        const char* not_made;
        bool serve;
    };
    const Case bad[] = {
        {"a refused blob path", R"([{"blob": "a.blob", "offset": 0}, {"blob": "../x.blob", "offset": 16}])", "", true},
        {"an unreadable blob", R"([{"blob": "a.blob", "offset": 0}, {"blob": "gone.blob", "offset": 16}])", "", true},
        {"an offset past the resource's end", R"([{"blob": "a.blob", "offset": 0}, {"blob": "a.blob", "offset": 40}])", "", true},
        {"a negative offset", R"([{"blob": "a.blob", "offset": -1}])", "", true},
        {"an offset above 32 bits", R"([{"blob":"a.blob", "offset":4294967296}])", "", true},
        {"a fractional offset", R"([{"blob":"a.blob", "offset":0.5}])", "", true},
        {"a malformed list", "false", "", true},
        {"a blob this game's cook did not make", R"([{"blob": "a.blob", "offset": 0}])", "a.blob", true},
        {"a blob Kiln cannot serve", R"([{"blob": "a.blob", "offset": 0}])", "", false},
    };
    for (const Case& c : bad) {
        Mod m;
        m.files = {{"a.blob", {7, 7}}};
        m.not_made = c.not_made;
        m.serve = c.serve;
        std::vector<uint8_t> res = blank;
        const bool ok = m.run(c.list, &res);
        const bool said = !m.fails.empty() || *c.not_made;  // made_here says it itself for a cooked file
        const std::string what = std::string(c.what) + " leaves the resource out whole, with a reason";
        check(!ok && said && !m.added && res == blank, what.c_str());
    }
    std::printf("patch-resource: %d failures\n", g_fail);
    return g_fail ? 1 : 0;
}
