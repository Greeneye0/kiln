// SPDX-License-Identifier: MIT
#include "bundled_lua.h"

#include <cassert>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

using namespace kemf::bundled_lua;

constexpr bool required(bool enabled, bool dedicated, std::string_view side, uint32_t api, std::string_view main) {
    Demand d;
    d.consider("script", "script", main, enabled, api, 49, dedicated, side);
    return d.needed();
}

constexpr bool explicit_wins(std::string_view id, std::string_view profile_id, bool enabled, bool count_explicit = true) {
    Demand d;
    d.consider("script", "", "main.lua", true, 14, 49, false, "server");
    d.consider(id, profile_id, "", enabled, 20, 49, false, "", count_explicit);
    return !d.needed();
}

static_assert(!Demand{}.needed());
static_assert(required(true, false, "server", 14, "main.lua"));  // hosted game
static_assert(required(true, true, "server", 49, "main.LuA"));
static_assert(required(true, false, "client", 20, "scripts/main.lua"));
static_assert(!required(false, false, "server", 14, "main.lua"));
static_assert(!required(true, true, "client", 14, "main.lua"));
static_assert(!required(true, false, "server", 50, "main.lua"));
static_assert(!required(true, false, "server", 14, ""));
static_assert(!required(true, false, "server", 14, "main.js"));
static_assert(!required(true, false, "server", 14, "main.lua.bak"));
static_assert(explicit_wins("lua", "lua", true));
static_assert(explicit_wins("lua", "", false, true));
static_assert(!explicit_wins("lua", "lua", false, false));  // disabled separate host ignored in auto mode
static_assert(explicit_wins("other", "lua", false, true));

namespace {

void put_u16(std::string& b, size_t off, uint16_t v) {
    b[off] = static_cast<char>(v & 0xFF);
    b[off + 1] = static_cast<char>((v >> 8) & 0xFF);
}
void put_u32(std::string& b, size_t off, uint32_t v) {
    for (size_t i = 0; i < 4; ++i) b[off + i] = static_cast<char>((v >> (i * 8)) & 0xFF);
}
void put_u64(std::string& b, size_t off, uint64_t v) {
    for (size_t i = 0; i < 8; ++i) b[off + i] = static_cast<char>((v >> (i * 8)) & 0xFF);
}

struct FakeType {
    std::string name;
    std::string short_name;
    uint32_t size;
    uint32_t flags;
};

// Builds a minimal valid 64-bit PE DLL with exports, optional REPRO debug entry, COFF timestamp, and an embedded
// emf::gen::reflect::kTypes[] array in .rdata.
std::string make_test_lua_dll(const std::vector<std::string>& exports, uint32_t timestamp, bool repro,
                              const std::vector<FakeType>& types) {
    constexpr uint64_t kImageBase = 0x180000000ull;
    constexpr uint32_t kSecRva = 0x1000u;
    constexpr size_t kSecRaw = 0x200u;

    std::string sec;
    auto push_zero = [&](size_t n) { sec.append(n, '\0'); };
    auto align8 = [&]() {
        while (sec.size() % 8 != 0) sec.push_back('\0');
    };
    auto append_cstr = [&](const std::string& s) -> uint32_t {
        const uint32_t rva = kSecRva + static_cast<uint32_t>(sec.size());
        sec.append(s);
        sec.push_back('\0');
        return rva;
    };

    // Export directory
    uint32_t exp_rva = 0, exp_sz = 0;
    if (!exports.empty()) {
        std::vector<uint32_t> name_rvas;
        for (const auto& e : exports) name_rvas.push_back(append_cstr(e));
        align8();
        const uint32_t names_tbl_rva = kSecRva + static_cast<uint32_t>(sec.size());
        for (uint32_t r : name_rvas) {
            const size_t pos = sec.size();
            push_zero(4);
            put_u32(sec, pos, r);
        }
        align8();
        exp_rva = kSecRva + static_cast<uint32_t>(sec.size());
        exp_sz = 40;
        const size_t ed = sec.size();
        push_zero(40);
        put_u32(sec, ed + 24, static_cast<uint32_t>(exports.size()));
        put_u32(sec, ed + 32, names_tbl_rva);
    }

    // Debug directory (IMAGE_DEBUG_TYPE_REPRO = 16)
    uint32_t dbg_rva = 0, dbg_sz = 0;
    if (repro) {
        align8();
        dbg_rva = kSecRva + static_cast<uint32_t>(sec.size());
        dbg_sz = 28;
        const size_t dd = sec.size();
        push_zero(28);
        put_u32(sec, dd + 12, 16u);
    }

    // Strings + kTypes[]
    if (!types.empty()) {
        std::vector<std::pair<uint32_t, uint32_t>> str_rvas;
        for (const auto& t : types) {
            const uint32_t nr = append_cstr(t.name);
            const uint32_t sr = append_cstr(t.short_name);
            str_rvas.push_back({nr, sr});
        }
        align8();
        for (size_t i = 0; i < types.size(); ++i) {
            const size_t off = sec.size();
            push_zero(40);
            put_u64(sec, off + 0, kImageBase + str_rvas[i].first);
            put_u64(sec, off + 8, kImageBase + str_rvas[i].second);
            put_u32(sec, off + 16, fnv1a_32(types[i].name));
            put_u32(sec, off + 20, types[i].size);
            put_u32(sec, off + 24, static_cast<uint32_t>(i));
            put_u32(sec, off + 28, 1);
            put_u32(sec, off + 32, types[i].flags);
            put_u32(sec, off + 36, 0);
        }
    }

    while (sec.size() < 0x200 || sec.size() % 0x200 != 0) sec.push_back('\0');
    std::string pe(kSecRaw, '\0');
    pe[0] = 'M';
    pe[1] = 'Z';
    const size_t nt = 0x80;
    put_u32(pe, 0x3C, static_cast<uint32_t>(nt));
    put_u32(pe, nt, 0x00004550u);  // PE\0\0
    put_u16(pe, nt + 4, 0x8664u);  // AMD64
    put_u16(pe, nt + 6, 1);        // 1 section
    put_u32(pe, nt + 8, timestamp);
    constexpr size_t kOptSize = 240;
    put_u16(pe, nt + 20, static_cast<uint16_t>(kOptSize));
    put_u16(pe, nt + 22, 0x2022u);  // EXECUTABLE | DLL
    const size_t opt = nt + 24;
    put_u16(pe, opt, 0x20Bu);  // PE32+
    put_u64(pe, opt + 24, kImageBase);
    put_u32(pe, opt + 108, 16);  // NumberOfRvaAndSizes
    if (exp_rva) {
        put_u32(pe, opt + 112 + 0 * 8, exp_rva);
        put_u32(pe, opt + 112 + 0 * 8 + 4, exp_sz);
    }
    if (dbg_rva) {
        put_u32(pe, opt + 112 + 6 * 8, dbg_rva);
        put_u32(pe, opt + 112 + 6 * 8 + 4, dbg_sz);
    }
    const size_t s0 = opt + kOptSize;
    std::memcpy(pe.data() + s0, ".rdata\0\0", 8);
    put_u32(pe, s0 + 8, static_cast<uint32_t>(sec.size()));
    put_u32(pe, s0 + 12, kSecRva);
    put_u32(pe, s0 + 16, static_cast<uint32_t>(sec.size()));
    put_u32(pe, s0 + 20, static_cast<uint32_t>(kSecRaw));
    put_u32(pe, s0 + 36, 0x40000040u);  // INITIALIZED_DATA | MEM_READ
    pe.append(sec);
    return pe;
}

uint32_t live_game_size(uint32_t hash) {
    if (hash == fnv1a_32("keen::ecs::PlayerState")) return 104;
    if (hash == fnv1a_32("keen::ecs::CurrentTransform")) return 48;
    if (hash == fnv1a_32("keen::ecs::HitEvent")) return 64;
    return 0;
}

Candidate make_cand(std::string ver, std::array<int64_t, 3> nums, const std::string& dll_bytes, bool check_game = true) {
    Candidate c;
    c.version = nums;
    c.version_text = std::move(ver);
    c.version_ok = true;
    c.dll = inspect_dll_bytes(dll_bytes);
    if (check_game) check_reflection(c.dll, &live_game_size);
    return c;
}

}  // namespace

int main() {
    // 1. Policy parser + UTC date helper + SHA-256 test vector ("abc")
    assert(parse_policy("auto") == Policy::Auto);
    assert(parse_policy("BUNDLED") == Policy::Bundled);
    assert(parse_policy("Separate") == Policy::Separate);
    assert(!parse_policy("legacy").has_value());
    assert(format_utc_date(1796169600u) == "2026-12-02");
    assert(detail::sha256_hex("abc") == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");

    // 2. Report's exact situation: old separate 1.43.0 (PlayerState=96, no kiln_emf_libraries_v1, built Dec 1) vs
    //    Kiln's bundled 1.43.0 (PlayerState=104, has kiln_emf_libraries_v1, built Dec 20) on game with PlayerState=104.
    const std::string old_sep_dll = make_test_lua_dll(
        {"emf_mod_load"}, 1796083200u /* 2026-12-01 */, false,
        {
            {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
            {"keen::ecs::PlayerState", "PlayerState", 96, 1},
            {"keen::ecs::HitEvent", "HitEvent", 64, 2},
        });
    const std::string bundled_dll = make_test_lua_dll(
        {"emf_mod_load", "kiln_emf_libraries_v1"}, 1797724800u /* 2026-12-20 */, false,
        {
            {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
            {"keen::ecs::PlayerState", "PlayerState", 104, 1},
            {"keen::ecs::HitEvent", "HitEvent", 64, 2},
        });

    const Candidate old_sep = make_cand("1.43.0", {1, 43, 0}, old_sep_dll);
    const Candidate bun = make_cand("1.43.0", {1, 43, 0}, bundled_dll);
    assert(old_sep.dll.valid_pe && old_sep.dll.has_emf_mod_load && !old_sep.dll.has_kiln_libraries);
    assert(old_sep.dll.types.size() == 3);
    assert(old_sep.dll.reflection_checked == 3 && old_sep.dll.reflection_mismatches == 1);
    assert(old_sep.dll.first_mismatch == "PlayerState (96 vs game 104)");
    assert(bun.dll.valid_pe && bun.dll.has_emf_mod_load && bun.dll.has_kiln_libraries);
    assert(bun.dll.reflection_checked == 3 && bun.dll.reflection_mismatches == 0);

    // Auto: bundled wins because old separate copy has PlayerState mismatch
    {
        const Decision d = choose_host(old_sep, bun, Policy::Auto);
        assert(d.kind == DecisionKind::BundledSkippedSeparate);
        assert(d.use_bundled());
        assert(d.separate_has_issue);
        assert(d.why.find("PlayerState (96 vs game 104)") != std::string::npos);
    }

    // Owner rule: Policy::Separate keeps even the old copy, while still recording why it has an issue
    {
        const Decision d = choose_host(old_sep, bun, Policy::Separate);
        assert(d.kind == DecisionKind::SeparateForced);
        assert(!d.use_bundled());
        assert(d.separate_has_issue);
        assert(d.why.find("emf.luaHost=\"separate\"") != std::string::npos);
        assert(d.why.find("PlayerState (96 vs game 104)") != std::string::npos);
    }

    // Even WITHOUT live reflection (e.g. kiln.types unavailable): same version 1.43.0 without kiln_emf_libraries_v1
    // still loses to Kiln's bundled copy that exports kiln_emf_libraries_v1
    {
        const Candidate old_no_ref = make_cand("1.43.0", {1, 43, 0}, old_sep_dll, false);
        const Candidate bun_no_ref = make_cand("1.43.0", {1, 43, 0}, bundled_dll, false);
        const Decision d = choose_host(old_no_ref, bun_no_ref, Policy::Auto);
        assert(d.kind == DecisionKind::BundledSkippedSeparate);
        assert(d.separate_has_issue);
        assert(d.why.find("kiln_emf_libraries_v1") != std::string::npos);
    }

    // 3. Newer separate copy on purpose (1.44.0, fits the running game) -> separate wins cleanly!
    {
        const std::string newer_dll = make_test_lua_dll(
            {"emf_mod_load"}, 1798000000u, false,
            {
                {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
                {"keen::ecs::PlayerState", "PlayerState", 104, 1},
            });
        const Candidate newer = make_cand("1.44.0", {1, 44, 0}, newer_dll);
        const Decision d = choose_host(newer, bun, Policy::Auto);
        assert(d.kind == DecisionKind::SeparateUsed);
        assert(!d.use_bundled());
        assert(!d.separate_has_issue);
        assert(d.why.find("1.44.0") != std::string::npos);

        // Policy::Bundled can force bundled over even a newer separate copy
        const Decision forced_bun = choose_host(newer, bun, Policy::Bundled);
        assert(forced_bun.kind == DecisionKind::BundledForced);
        assert(forced_bun.use_bundled());
    }

    // 4. Separate copy claims 1.44.0, BUT does NOT fit the running game while bundled DOES -> bundled wins!
    {
        const Candidate stale_144 = make_cand("1.44.0", {1, 44, 0}, old_sep_dll);
        const Decision d = choose_host(stale_144, bun, Policy::Auto);
        assert(d.kind == DecisionKind::BundledSkippedSeparate);
        assert(d.separate_has_issue);
    }

    // 5. After a future game update: separate copy fits live game while Kiln's bundled copy is outdated -> separate wins!
    {
        const Candidate updated_sep = make_cand("1.43.0", {1, 43, 0}, bundled_dll);
        const Candidate stale_bun = make_cand("1.43.0", {1, 43, 0}, old_sep_dll);
        const Decision d = choose_host(updated_sep, stale_bun, Policy::Auto);
        assert(d.kind == DecisionKind::SeparateUsed);
        assert(!d.use_bundled());
        assert(!d.separate_has_issue);
    }

    // 6. Reproducible build (IMAGE_DEBUG_TYPE_REPRO = 16): COFF TimeDateStamp is a hash, must NOT be treated as a date!
    {
        const std::string repro_dll = make_test_lua_dll(
            {"emf_mod_load", "kiln_emf_libraries_v1"}, 1799000000u, true,
            {{"keen::ecs::PlayerState", "PlayerState", 104, 1}});
        const DllFacts f = inspect_dll_bytes(repro_dll);
        assert(f.repro_timestamp);
        assert(f.build_timestamp == 0);
        // Same version, both have bridge, one has REPRO -> tie falls back to bundled (no bogus timestamp comparison)
        const Candidate c_repro = make_cand("1.43.0", {1, 43, 0}, repro_dll);
        const Decision d = choose_host(c_repro, bun, Policy::Auto);
        assert(d.kind == DecisionKind::BundledSkippedSeparate);
        assert(!d.separate_has_issue);
    }

    // 7. Same version, both have bridge, non-repro newer build date -> separate wins
    {
        const std::string newer_custom = make_test_lua_dll(
            {"emf_mod_load", "kiln_emf_libraries_v1"}, 1798500000u /* 2026-12-29 */, false,
            {{"keen::ecs::PlayerState", "PlayerState", 104, 1}});
        const Candidate c_new = make_cand("1.43.0", {1, 43, 0}, newer_custom);
        const Decision d = choose_host(c_new, bun, Policy::Auto);
        assert(d.kind == DecisionKind::SeparateUsed);
        assert(!d.separate_has_issue);
        assert(d.why.find("newer build") != std::string::npos);
    }

    // 8. Identical binary -> bundled wins cleanly without claiming an issue
    {
        const Decision d = choose_host(bun, bun, Policy::Auto);
        assert(d.kind == DecisionKind::BundledSkippedSeparate);
        assert(!d.separate_has_issue);
        assert(d.why.find("identical") != std::string::npos);
    }

    std::puts("PASS: bundled_lua_test");
    return 0;
}
