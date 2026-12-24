// SPDX-License-Identifier: MIT
#include "bundled_lua.h"

#include <cassert>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sstream>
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

// Builds a minimal valid 64-bit PE DLL with exports, arbitrary COFF timestamp, and optional embedded kTypes[].
std::string make_test_lua_dll(const std::vector<std::string>& exports, uint32_t timestamp,
                              const std::vector<FakeType>& types, size_t extra_dup_sections = 0) {
    constexpr uint64_t kImageBase = 0x180000000ull;
    constexpr uint32_t kSecRva = 0x2000u;
    constexpr size_t kSecRaw = 0x2000u;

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
    const size_t nsect = 1 + extra_dup_sections;
    std::string pe(kSecRaw, '\0');
    pe[0] = 'M';
    pe[1] = 'Z';
    const size_t nt = 0x80;
    put_u32(pe, 0x3C, static_cast<uint32_t>(nt));
    put_u32(pe, nt, 0x00004550u);
    put_u16(pe, nt + 4, 0x8664u);
    put_u16(pe, nt + 6, static_cast<uint16_t>(nsect));
    put_u32(pe, nt + 8, timestamp);
    constexpr size_t kOptSize = 240;
    put_u16(pe, nt + 20, static_cast<uint16_t>(kOptSize));
    put_u16(pe, nt + 22, 0x2022u);
    const size_t opt = nt + 24;
    put_u16(pe, opt, 0x20Bu);
    put_u64(pe, opt + 24, kImageBase);
    put_u32(pe, opt + 108, 16);
    if (exp_rva) {
        put_u32(pe, opt + 112, exp_rva);
        put_u32(pe, opt + 116, exp_sz);
    }
    for (size_t i = 0; i < nsect; ++i) {
        const size_t s = opt + kOptSize + i * 40;
        std::memcpy(pe.data() + s, ".rdata\0\0", 8);
        put_u32(pe, s + 8, static_cast<uint32_t>(sec.size()));
        put_u32(pe, s + 12, kSecRva + static_cast<uint32_t>(i * 0x10000));
        put_u32(pe, s + 16, static_cast<uint32_t>(sec.size()));
        put_u32(pe, s + 20, static_cast<uint32_t>(kSecRaw));
        put_u32(pe, s + 36, 0x40000040u);
    }
    pe.append(sec);
    return pe;
}

uint32_t live_game_size(uint32_t hash) {
    if (hash == fnv1a_32("keen::ecs::PlayerState")) return 104;
    if (hash == fnv1a_32("keen::ecs::CurrentTransform")) return 48;
    if (hash == fnv1a_32("keen::ecs::HitEvent")) return 64;
    return 0;
}

std::string trim(std::string s) {
    while (!s.empty() && (s.front() == ' ' || s.front() == '\t' || s.front() == '\r')) s.erase(s.begin());
    while (!s.empty() && (s.back() == ' ' || s.back() == '\t' || s.back() == '\r')) s.pop_back();
    return s;
}

std::optional<std::array<int64_t, 3>> parse_v3(const std::string& s) {
    if (s == "-") return std::nullopt;
    std::array<int64_t, 3> out{0, 0, 0};
    std::stringstream ss(s);
    std::string part;
    size_t i = 0;
    while (std::getline(ss, part, '.')) {
        assert(i < 3);
        out[i++] = std::stoll(part);
    }
    return out;
}

ReflectionFit parse_fit(const std::string& s) {
    if (s == "unknown") return ReflectionFit::Unknown;
    if (s == "bundled-fits-sep-broken") return ReflectionFit::BundledFitsSepBroken;
    if (s == "sep-fits-bundled-broken") return ReflectionFit::SepFitsBundledBroken;
    if (s == "both-fit") return ReflectionFit::BothFit;
    if (s == "both-broken-bundled-closer") return ReflectionFit::BothBrokenBundledCloser;
    if (s == "both-broken-sep-closer") return ReflectionFit::BothBrokenSepCloser;
    if (s == "both-broken-tied") return ReflectionFit::BothBrokenTied;
    assert(false && "unknown fit");
    return ReflectionFit::Unknown;
}

void run_shared_table() {
    const auto table = std::filesystem::path(__FILE__).parent_path() / "lua_host_cases.txt";
    std::ifstream in(table);
    assert(in && "lua_host_cases.txt must be readable");
    std::string line;
    size_t count = 0;
    while (std::getline(in, line)) {
        line = trim(line);
        if (line.empty() || line[0] == '#') continue;
        std::vector<std::string> cols;
        std::stringstream ss(line);
        std::string cell;
        while (std::getline(ss, cell, '|')) cols.push_back(trim(cell));
        assert(cols.size() == 13);

        HostInput hi;
        hi.policy = *parse_policy(cols[1]);
        hi.sep_usable = cols[2] == "1";
        if (!hi.sep_usable) hi.sep_problem = "invalid DLL";
        hi.sep_version = parse_v3(cols[3]);
        hi.sep_version_text = cols[3] == "-" ? "" : cols[3];
        hi.sep_kiln_libs = cols[4] == "1";
        hi.bun_version = parse_v3(cols[5]);
        hi.bun_version_text = cols[5] == "-" ? "" : cols[5];
        hi.bun_kiln_libs = cols[6] == "1";
        hi.same_bytes = cols[7] == "1";
        hi.reflection.fit = parse_fit(cols[8]);
        if (hi.reflection.fit == ReflectionFit::BundledFitsSepBroken ||
            hi.reflection.fit == ReflectionFit::BothBrokenBundledCloser ||
            hi.reflection.fit == ReflectionFit::BothBrokenTied) {
            hi.reflection.sep_checked = 2;
            hi.reflection.sep_mismatches = 1;
            hi.reflection.sep_first_mismatch = "PlayerState (96 vs game 104)";
        }
        if (hi.reflection.fit == ReflectionFit::SepFitsBundledBroken ||
            hi.reflection.fit == ReflectionFit::BothBrokenBundledCloser ||
            hi.reflection.fit == ReflectionFit::BothBrokenSepCloser ||
            hi.reflection.fit == ReflectionFit::BothBrokenTied) {
            hi.reflection.bun_checked = 2;
            hi.reflection.bun_mismatches = 1;
            hi.reflection.bun_first_mismatch = "PlayerState (96 vs game 104)";
        }

        const Decision d = choose_host(hi);
        if (std::string(d.code()) != cols[9] || d.use_bundled() != (cols[10] == "1") ||
            d.separate_has_issue != (cols[11] == "1") || d.bundled_fits_game != (cols[12] == "1")) {
            std::fprintf(stderr, "table case %s failed: got (%s, bun=%d, issue=%d, fits=%d) expected (%s, %s, %s, %s)\n",
                         cols[0].c_str(), d.code(), d.use_bundled(), d.separate_has_issue, d.bundled_fits_game,
                         cols[9].c_str(), cols[10].c_str(), cols[11].c_str(), cols[12].c_str());
            assert(false);
        }
        ++count;
    }
    assert(count >= 20);
}

}  // namespace

int main() {
    assert(parse_policy("auto") == Policy::Auto);
    assert(parse_policy("BUNDLED") == Policy::Bundled);
    assert(parse_policy("Separate") == Policy::Separate);
    assert(!parse_policy("legacy").has_value());
    assert(fnv1a_64_hex("abc").size() == 16);

    {  // a separate copy that cannot be compared does not hide that the bundled one does not fit
        HostInput hi;
        hi.sep_usable = false;
        hi.reflection.bun_checked = 5;
        hi.reflection.bun_mismatches = 2;
        const Decision d = choose_host(hi);
        assert(d.use_bundled() && !d.bundled_fits_game && d.why.find("bundled copy mismatches") != std::string::npos);
    }

    // 1. All shared decision table rows (same file verified by crates/kiln-manage/src/lua_host.rs)
    run_shared_table();

    // 2. End-to-end PE inspection + compare_reflection: report's old 1.43.0 vs Kiln bundled 1.43.0
    const std::string old_sep_dll = make_test_lua_dll(
        {"emf_mod_load"}, 1796083200u,
        {
            {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
            {"keen::ecs::PlayerState", "PlayerState", 96, 1},
            {"keen::ecs::HitEvent", "HitEvent", 64, 2},
        });
    const std::string bundled_dll = make_test_lua_dll(
        {"emf_mod_load", "kiln_emf_libraries_v1"}, 1797724800u,
        {
            {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
            {"keen::ecs::PlayerState", "PlayerState", 104, 1},
            {"keen::ecs::HitEvent", "HitEvent", 64, 2},
        });
    const DllFacts old_f = inspect_dll_bytes(old_sep_dll);
    const DllFacts bun_f = inspect_dll_bytes(bundled_dll);
    assert(old_f.valid_pe && old_f.has_emf_mod_load && !old_f.has_kiln_libraries && old_f.types.size() == 3);
    assert(bun_f.valid_pe && bun_f.has_emf_mod_load && bun_f.has_kiln_libraries && bun_f.types.size() == 3);
    {
        const ReflectionSummary ref = compare_reflection(old_f.types, bun_f.types, &live_game_size);
        assert(ref.fit == ReflectionFit::BundledFitsSepBroken);
        assert(ref.sep_checked == 3 && ref.sep_mismatches == 1);
        assert(ref.sep_first_mismatch == "PlayerState (96 vs game 104)");
        assert(ref.bun_checked == 3 && ref.bun_mismatches == 0);
    }

    // 3. kiln.types not ready yet (returns 0 for every hash) -> Unknown, separate stays in use with notice
    {
        const ReflectionSummary ref = compare_reflection(old_f.types, bun_f.types, [](uint32_t) { return 0u; });
        assert(ref.fit == ReflectionFit::Unknown);
        assert(ref.sep_checked == 0 && ref.bun_checked == 0);
    }

    // 4. Unknown developer DLL (no kTypes[] table) -> Unknown, stays in use with notice
    {
        const std::string dev_dll = make_test_lua_dll({"emf_mod_load"}, 0, {});
        const DllFacts dev_f = inspect_dll_bytes(dev_dll);
        assert(dev_f.valid_pe && dev_f.has_emf_mod_load && dev_f.types.empty());
        const ReflectionSummary ref = compare_reflection(dev_f.types, bun_f.types, &live_game_size);
        assert(ref.fit == ReflectionFit::Unknown);
        HostInput hi;
        hi.sep_version = std::array<int64_t, 3>{1, 43, 0};
        hi.sep_version_text = "1.43.0";
        hi.bun_version = std::array<int64_t, 3>{1, 43, 0};
        hi.bun_version_text = "1.43.0";
        hi.bun_kiln_libs = true;
        hi.reflection = ref;
        const Decision d = choose_host(hi);
        assert(d.kind == DecisionKind::SeparateKept && !d.use_bundled());
    }

    // 5. Game update makes both wrong, with disjoint extra type in sep -> common-type intersection says Tied, not bundled
    {
        const std::string sep_extra = make_test_lua_dll(
            {"emf_mod_load"}, 0,
            {
                {"keen::ecs::PlayerState", "PlayerState", 96, 1},
                {"keen::ecs::HitEvent", "HitEvent", 60, 2},
            });
        const std::string bun_smaller = make_test_lua_dll(
            {"emf_mod_load", "kiln_emf_libraries_v1"}, 0,
            {
                {"keen::ecs::PlayerState", "PlayerState", 96, 1},
            });
        const DllFacts sf = inspect_dll_bytes(sep_extra);
        const DllFacts bf = inspect_dll_bytes(bun_smaller);
        const ReflectionSummary ref = compare_reflection(sf.types, bf.types, &live_game_size);
        assert(ref.fit == ReflectionFit::BothBrokenTied);
    }

    // 6. Game update makes both wrong, bundled matches CurrentTransform while sep fails both -> BothBrokenBundledCloser
    {
        const std::string sep_very_old = make_test_lua_dll(
            {"emf_mod_load"}, 0,
            {
                {"keen::ecs::CurrentTransform", "CurrentTransform", 40, 1},
                {"keen::ecs::PlayerState", "PlayerState", 96, 1},
            });
        const std::string bun_newer_still_old = make_test_lua_dll(
            {"emf_mod_load", "kiln_emf_libraries_v1"}, 0,
            {
                {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
                {"keen::ecs::PlayerState", "PlayerState", 96, 1},
            });
        const ReflectionSummary ref =
            compare_reflection(inspect_dll_bytes(sep_very_old).types, inspect_dll_bytes(bun_newer_still_old).types, &live_game_size);
        assert(ref.fit == ReflectionFit::BothBrokenBundledCloser);
    }

    // 7. Newer version with OLDER COFF timestamp -> COFF timestamp ignored, newer version wins
    {
        const std::string newer_old_ts = make_test_lua_dll(
            {"emf_mod_load"}, 1577836800u /* 2020-01-01 */,
            {
                {"keen::ecs::CurrentTransform", "CurrentTransform", 48, 1},
                {"keen::ecs::PlayerState", "PlayerState", 104, 1},
            });
        const DllFacts nf = inspect_dll_bytes(newer_old_ts);
        HostInput hi;
        hi.sep_version = std::array<int64_t, 3>{1, 44, 0};
        hi.sep_version_text = "1.44.0";
        hi.bun_version = std::array<int64_t, 3>{1, 43, 0};
        hi.bun_version_text = "1.43.0";
        hi.bun_kiln_libs = true;
        hi.reflection = compare_reflection(nf.types, bun_f.types, &live_game_size);
        const Decision d = choose_host(hi);
        assert(d.kind == DecisionKind::SeparateUsed && !d.use_bundled() && !d.separate_has_issue);
    }

    // 8. Robustness & security: truncated at every prefix, empty, garbage, and 95 overlapping duplicate sections
    {
        assert(!inspect_dll_bytes("").valid_pe);
        assert(!inspect_dll_bytes("not a pe").valid_pe);
        for (size_t cut = 0; cut <= std::min<size_t>(old_sep_dll.size(), 600); ++cut) {
            (void)inspect_dll_bytes(std::string_view(old_sep_dll).substr(0, cut));
        }
        const std::string overlap_pe = make_test_lua_dll({"emf_mod_load"}, 0, {}, 95);
        const DllFacts of = inspect_dll_bytes(overlap_pe);
        assert(of.valid_pe && of.has_emf_mod_load && of.types.empty());
    }

    std::puts("PASS: bundled_lua_test");
    return 0;
}
