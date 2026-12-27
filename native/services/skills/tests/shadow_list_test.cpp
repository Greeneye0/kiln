// SPDX-License-Identifier: MIT
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <vector>
#include "kiln_skills.h"
#include "fake_types.h"
#include "game_request.h"
#include "nlohmann/json.hpp"
namespace {
namespace request = kiln::skills::request;
request::Unlocked g_reset_layout;
constexpr int64_t L_unlocked = 0x80;
std::mutex g_mu;
uint64_t g_seq = 0;
std::vector<KilnSkillsShadowChange> g_ring;
#include "shadow_list_under_test.h"
void load(const std::filesystem::path& path, fake_types::Catalog& c) {
    std::ifstream f(path);
    const auto d = nlohmann::json::parse(f);
    for (const auto& t : d["types"]) {
        uint8_t kind = t.value("kind", 0);
        const uint32_t size = t.value("size", 0u);
        if (kind == KILN_TYPE_TYPEDEF) kind = size == 1 ? KILN_TYPE_U8 : size == 2 ? KILN_TYPE_U16 : size == 4 ? KILN_TYPE_U32 : KILN_TYPE_U64;
        std::vector<fake_types::Field> fields;
        if (kind == KILN_TYPE_STRUCT && t.contains("fields"))
            for (const auto& field : t["fields"]) fields.push_back({field.value("name", ""), field.value("type", ""), field.value("offset", 0ull)});
        c.add(t.value("qualifiedName", ""), size, kind, 0, std::move(fields));
    }
}
}
int main(int argc, char** argv) {
    assert(argc == 2);
    for (uint32_t i = 1; i <= 769; ++i) {
        record_locked(42, i, 0, 1, KILN_SKILLS_SHADOW_GAME);
        if (i < 256) continue;
        KilnSkillsShadowChange changes[256]{};
        uint32_t n = 0;
        assert(t_changes(i - 256, changes, 256, &n) == KILN_OK && n == 256);
        for (uint32_t j = 0; j < n; ++j)
            assert(changes[j].seq == i - 255 + j && changes[j].node == changes[j].seq);
    }
    std::puts("PASS shadow ring keeps the newest 256 changes in order through three wraps");
    std::vector<uint8_t> unlocked(2316), iter(0x100), snapshot(0x500, 0xcc);
    const uint32_t id = 42;
    std::memcpy(unlocked.data() + 4, &id, sizeof id); unlocked[0x804] = 0x60;
    auto* ptr = unlocked.data(); std::memcpy(iter.data() + L_unlocked, &ptr, sizeof ptr);
    // No reflected list: do not read the old compiled layout or modify a destination buffer.
    uint8_t* got = nullptr;
    assert(list_level(id, unlocked.data()) == -1);
    assert(!copy_list(iter.data(), snapshot.data(), &got));
    assert(snapshot == std::vector<uint8_t>(0x500, 0xcc));
    int builds = 0;
    for (const char* side : {"client", "server"})
        for (const auto& path : std::filesystem::directory_iterator(std::filesystem::path(argv[1]) / "sigdb/types" / side)) {
            // The additional historical server table is outside this lane's seven-build scope.
            if (path.path().stem() == "c5c9fe50c6398d2adedd98923c2d04bf9d9b4af64c1447ac167cdf8f874ff84f") continue;
            fake_types::Catalog catalog; load(path.path(), catalog); fake_types::current = &catalog;
            const auto api = fake_types::api(&catalog);
            assert(request::detail::unlocked(&api, &g_reset_layout).empty());
            assert(g_reset_layout.ids == 4 && g_reset_layout.levels == 0x804 && g_reset_layout.slots == 256);
            assert(g_reset_layout.slots * (sizeof(uint32_t) + sizeof(uint8_t)) == 0x500);
            assert(list_level(id, unlocked.data()) == 3);
            assert(copy_list(iter.data(), snapshot.data(), &got) && got == unlocked.data());
            uint32_t copied = 0; std::memcpy(&copied, snapshot.data(), sizeof copied);
            assert(copied == id && snapshot[0x400] == 0x60);
            std::printf("PASS %s: ids +4, levels +0x804, snapshot 0x500; production readers agree\n", path.path().stem().c_str());
            ++builds;
        }
    assert(builds == 11);  // every type dump except c5c9fe50, including client 27410447 and server 27410843
    std::puts("shadow list: checks passed across eleven reflected builds");
}
