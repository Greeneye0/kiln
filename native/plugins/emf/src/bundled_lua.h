// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

namespace kemf::bundled_lua {

inline constexpr std::string_view id = "lua";
inline constexpr wchar_t folder[] = L"emf-lua";  // under kiln/plugins (component emf)
inline constexpr std::string_view kiln_libraries_export = "kiln_emf_libraries_v1";
inline constexpr std::string_view emf_load_export = "emf_mod_load";
inline constexpr size_t kMaxDllBytes = 64u * 1024u * 1024u;

constexpr bool is_lua_main(std::string_view main) {
    if (main.size() <= 4) return false;
    const auto e = main.substr(main.size() - 4);
    return e[0] == '.' && (e[1] == 'l' || e[1] == 'L') && (e[2] == 'u' || e[2] == 'U') && (e[3] == 'a' || e[3] == 'A');
}

constexpr uint32_t fnv1a_32(std::string_view s) {
    uint32_t h = 0x811c9dc5u;
    for (unsigned char c : s) h = (h ^ c) * 0x01000193u;
    return h;
}

inline std::string fnv1a_64_hex(std::string_view s) {
    uint64_t h = 0xcbf29ce484222325ull;
    for (unsigned char c : s) h = (h ^ c) * 0x100000001b3ull;
    static constexpr char hex[] = "0123456789abcdef";
    std::string out(16, '0');
    for (int i = 0; i < 16; ++i) out[static_cast<size_t>(i)] = hex[(h >> ((15 - i) * 4)) & 0xF];
    return out;
}

// Observe the mods that won discovery. A switched-off separate lua host does not block Kiln's bundled host unless
// policy == Separate.
struct Demand {
    bool explicit_host = false;
    bool script = false;

    constexpr void consider(std::string_view mod_id, std::string_view profile_id, std::string_view main,
                            bool enabled_pending, uint32_t api_min, uint32_t api_version,
                            bool dedicated, std::string_view side, bool count_explicit = true) {
        if (count_explicit) explicit_host |= mod_id == id || profile_id == id;
        script |= enabled_pending && api_min <= api_version && (!dedicated || side != "client") && is_lua_main(main);
    }
    constexpr bool needed() const { return script && !explicit_host; }
};

namespace detail {
inline bool in_range(std::string_view b, size_t off, size_t n) { return off <= b.size() && n <= b.size() - off; }
inline uint16_t u16_le(std::string_view b, size_t o) {
    return in_range(b, o, 2) ? static_cast<uint16_t>(uint8_t(b[o]) | (uint16_t(uint8_t(b[o + 1])) << 8)) : 0;
}
inline uint32_t u32_le(std::string_view b, size_t o) {
    return in_range(b, o, 4) ? (uint32_t(u16_le(b, o)) | (uint32_t(u16_le(b, o + 2)) << 16)) : 0;
}
inline uint64_t u64_le(std::string_view b, size_t o) {
    return in_range(b, o, 8) ? (uint64_t(u32_le(b, o)) | (uint64_t(u32_le(b, o + 4)) << 32)) : 0;
}
inline int cmp_ver(const std::array<int64_t, 3>& a, const std::array<int64_t, 3>& b) {
    for (size_t i = 0; i < 3; ++i)
        if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
    return 0;
}
inline bool ascii_type_name(std::string_view s) {
    return !s.empty() && s.size() <= 256 &&
           std::all_of(s.begin(), s.end(), [](unsigned char c) { return c >= 0x21 && c <= 0x7E; });
}
inline std::string_view short_tail(std::string_view s) {
    const size_t p = s.rfind("::");
    return p == std::string_view::npos ? s : s.substr(p + 2);
}
inline bool is_priority_type(std::string_view s) {
    return s == "PlayerState" || s == "PlayerInput" || s == "DynamicAggro" || s == "Enemy01BehaviorState" ||
           s == "PickupItem" || s == "HitEvent";
}
}  // namespace detail

struct ReflectedType {
    std::string short_name;
    uint32_t hash = 0, size = 0;
};

struct DllFacts {
    bool valid_pe = false, has_emf_mod_load = false, has_kiln_libraries = false;
    size_t file_size = 0;
    std::string fnv64;
    std::vector<ReflectedType> types;  // component/event entries from embedded emf::gen::reflect::kTypes[]
};

// Reads factual metadata from a Windows x64 lua.dll byte buffer without loading or executing any code:
// PE64 exports (emf_mod_load, kiln_emf_libraries_v1), FNV-64 fingerprint, and embedded emf::gen::reflect::kTypes[]
// component/event sizes in initialized non-executable sections. COFF build timestamps are never used.
inline DllFacts inspect_dll_bytes(std::string_view bytes) {
    DllFacts out;
    if (bytes.empty() || bytes.size() > kMaxDllBytes) return out;
    out.file_size = bytes.size();
    out.fnv64 = fnv1a_64_hex(bytes);
    if (bytes.size() < 64 || bytes[0] != 'M' || bytes[1] != 'Z') return out;
    const size_t pe = detail::u32_le(bytes, 0x3C);
    if (!detail::in_range(bytes, pe, 24) || detail::u32_le(bytes, pe) != 0x00004550u) return out;
    const uint16_t machine = detail::u16_le(bytes, pe + 4), chars = detail::u16_le(bytes, pe + 22);
    const size_t nsect = detail::u16_le(bytes, pe + 6), opt_size = detail::u16_le(bytes, pe + 20), opt = pe + 24;
    if (machine != 0x8664u || (chars & 0x2000u) == 0 || opt_size < 120 || !detail::in_range(bytes, opt, opt_size) ||
        detail::u16_le(bytes, opt) != 0x20Bu)
        return out;
    const uint64_t image_base = detail::u64_le(bytes, opt + 24);
    const size_t ndirs = std::min<size_t>(detail::u32_le(bytes, opt + 108), (opt_size - 112) / 8);
    const size_t sec0 = opt + opt_size;
    if (nsect == 0 || nsect > 96 || !detail::in_range(bytes, sec0, nsect * 40)) return out;

    struct Section { uint32_t va, raw, rsz, chars; };
    std::vector<Section> secs;
    secs.reserve(nsect);
    for (size_t i = 0; i < nsect; ++i) {
        const size_t s = sec0 + i * 40;
        const uint32_t va = detail::u32_le(bytes, s + 12), rsz = detail::u32_le(bytes, s + 16),
                       raw = detail::u32_le(bytes, s + 20), sch = detail::u32_le(bytes, s + 36);
        if (!detail::in_range(bytes, raw, rsz)) return out;
        secs.push_back({va, raw, rsz, sch});
    }
    out.valid_pe = true;

    struct Span { size_t off = SIZE_MAX, end = 0; };
    auto rva_to_span = [&](uint32_t rva, size_t n) -> Span {
        for (const auto& s : secs) {
            if (rva < s.va) continue;
            const size_t d = static_cast<size_t>(rva - s.va);
            if (d <= s.rsz && n <= s.rsz - d) return {static_cast<size_t>(s.raw) + d, static_cast<size_t>(s.raw) + s.rsz};
        }
        return {};
    };
    auto read_va_cstr = [&](uint64_t va, std::string* s_out) -> bool {
        if (va < image_base || va - image_base > 0xFFFFFFFFull) return false;
        const Span sp = rva_to_span(static_cast<uint32_t>(va - image_base), 1);
        if (sp.off == SIZE_MAX) return false;
        const size_t lim = std::min<size_t>(256, sp.end - sp.off);
        for (size_t i = 0; i < lim; ++i)
            if (bytes[sp.off + i] == '\0') { s_out->assign(bytes.data() + sp.off, i); return i > 0; }
        return false;
    };

    // Export directory (#0)
    if (ndirs > 0) {
        const uint32_t erva = detail::u32_le(bytes, opt + 112), esz = detail::u32_le(bytes, opt + 116);
        const Span ed = (erva && esz >= 40) ? rva_to_span(erva, 40) : Span{};
        const size_t cnt = ed.off != SIZE_MAX ? detail::u32_le(bytes, ed.off + 24) : 0;
        const Span tbl = (cnt > 0 && cnt <= 65536) ? rva_to_span(detail::u32_le(bytes, ed.off + 32), cnt * 4) : Span{};
        if (tbl.off != SIZE_MAX) {
            for (size_t i = 0; i < cnt; ++i) {
                const Span ns = rva_to_span(detail::u32_le(bytes, tbl.off + i * 4), 1);
                if (ns.off == SIZE_MAX) continue;
                const size_t lim = std::min<size_t>(256, ns.end - ns.off);
                size_t len = 0;
                while (len < lim && bytes[ns.off + len] != '\0') ++len;
                if (len == 0 || len >= lim) continue;
                const std::string_view name(bytes.data() + ns.off, len);
                if (name == emf_load_export) out.has_emf_mod_load = true;
                else if (name == kiln_libraries_export) out.has_kiln_libraries = true;
            }
        }
    }

    // Embedded emf::gen::reflect::kTypes[] (40-byte entries in initialized non-executable sections).
    constexpr size_t kEntrySize = 40;
    constexpr std::array<std::pair<std::string_view, uint32_t>, 4> kAnchors = {{
        {"keen::ecs::PlayerState", fnv1a_32("keen::ecs::PlayerState")},
        {"keen::ecs::CurrentTransform", fnv1a_32("keen::ecs::CurrentTransform")},
        {"keen::ecs::PlayerInput", fnv1a_32("keen::ecs::PlayerInput")},
        {"keen::ecs::HitEvent", fnv1a_32("keen::ecs::HitEvent")},
    }};
    struct Parsed { std::string name, short_name; uint32_t hash = 0, size = 0, flags = 0; };
    auto parse_type = [&](size_t off, Parsed* t) -> bool {
        if (!detail::in_range(bytes, off, kEntrySize)) return false;
        const uint64_t nva = detail::u64_le(bytes, off), sva = detail::u64_le(bytes, off + 8);
        const uint32_t hash = detail::u32_le(bytes, off + 16), size = detail::u32_le(bytes, off + 20),
                       flags = detail::u32_le(bytes, off + 32), pad = detail::u32_le(bytes, off + 36);
        if (pad != 0 || flags > 0xFFu || size == 0 || size >= (1u << 20)) return false;
        std::string name, sname;
        if (!read_va_cstr(nva, &name) || !detail::ascii_type_name(name) || fnv1a_32(name) != hash) return false;
        if (!read_va_cstr(sva, &sname) || sname != detail::short_tail(name)) return false;
        *t = {std::move(name), std::move(sname), hash, size, flags};
        return true;
    };

    // Cap total scanned bytes across sections so overlapping crafted sections cannot multiply CPU work.
    size_t scan_budget = bytes.size();
    for (const auto& s : secs) {
        if ((s.chars & 0x20000000u) != 0 || (s.chars & 0x00000040u) == 0 || s.rsz < kEntrySize || scan_budget < kEntrySize)
            continue;
        const size_t sec_begin = s.raw, lim = std::min<size_t>(s.rsz, scan_budget), sec_end = sec_begin + lim;
        scan_budget -= lim;
        size_t anchor_off = SIZE_MAX;
        for (size_t off = sec_begin; off + kEntrySize <= sec_end; off += 8) {
            const uint32_t h = detail::u32_le(bytes, off + 16);
            std::string_view expected;
            for (const auto& a : kAnchors) if (a.second == h) { expected = a.first; break; }
            if (expected.empty()) continue;
            Parsed probe;
            if (parse_type(off, &probe) && probe.name == expected && (probe.flags & 3u) != 0) { anchor_off = off; break; }
        }
        if (anchor_off == SIZE_MAX) continue;
        size_t start = anchor_off;
        Parsed tmp;
        while (start >= sec_begin + kEntrySize && (anchor_off - start) / kEntrySize < 16384 && parse_type(start - kEntrySize, &tmp))
            start -= kEntrySize;
        const size_t full_end = static_cast<size_t>(s.raw) + s.rsz;
        for (size_t off = start; off + kEntrySize <= full_end && out.types.size() < 16384; off += kEntrySize) {
            Parsed e;
            if (!parse_type(off, &e)) break;
            if ((e.flags & 3u) != 0) out.types.push_back({std::move(e.short_name), e.hash, e.size});
        }
        if (!out.types.empty()) break;
    }
    return out;
}

enum class ReflectionFit { Unknown, BundledFitsSepBroken, SepFitsBundledBroken, BothFit, BothBrokenBundledCloser, BothBrokenSepCloser, BothBrokenTied };

struct ReflectionSummary {
    ReflectionFit fit = ReflectionFit::Unknown;
    uint32_t sep_checked = 0, sep_mismatches = 0, bun_checked = 0, bun_mismatches = 0;
    std::string sep_first_mismatch, bun_first_mismatch;
};

// Compares both DLLs' embedded kTypes[] against the running game's kiln.types.
// When either lacks kTypes[] or kiln.types is unavailable, fit is Unknown (never guessed).
// When both mismatch after a game update, only common types are compared so extra types in one never penalize it.
template <class TypeSizeFn>
inline ReflectionSummary compare_reflection(const std::vector<ReflectedType>& sep_types,
                                            const std::vector<ReflectedType>& bun_types, TypeSizeFn&& game_type_size) {
    ReflectionSummary out;
    auto check_one = [&](const std::vector<ReflectedType>& types, uint32_t* checked, uint32_t* mismatches, std::string* first) {
        bool prio_set = false;
        for (const auto& t : types) {
            const uint32_t live = game_type_size(t.hash);
            if (!live) continue;
            ++(*checked);
            if (live != t.size) {
                ++(*mismatches);
                const bool p = detail::is_priority_type(t.short_name);
                if (first->empty() || (!prio_set && p)) {
                    *first = t.short_name + " (" + std::to_string(t.size) + " vs game " + std::to_string(live) + ")";
                    prio_set = p;
                }
            }
        }
    };
    check_one(sep_types, &out.sep_checked, &out.sep_mismatches, &out.sep_first_mismatch);
    check_one(bun_types, &out.bun_checked, &out.bun_mismatches, &out.bun_first_mismatch);
    if (!out.sep_checked || !out.bun_checked) return out;
    if (!out.sep_mismatches && !out.bun_mismatches) { out.fit = ReflectionFit::BothFit; return out; }
    if (out.sep_mismatches && !out.bun_mismatches) { out.fit = ReflectionFit::BundledFitsSepBroken; return out; }
    if (out.bun_mismatches && !out.sep_mismatches) { out.fit = ReflectionFit::SepFitsBundledBroken; return out; }

    std::vector<std::pair<uint32_t, uint32_t>> bun_sorted;
    bun_sorted.reserve(bun_types.size());
    for (const auto& t : bun_types) bun_sorted.emplace_back(t.hash, t.size);
    std::sort(bun_sorted.begin(), bun_sorted.end(), [](const auto& a, const auto& b) { return a.first < b.first; });
    uint32_t bun_only_ok = 0, sep_only_ok = 0;
    for (const auto& st : sep_types) {
        const uint32_t live = game_type_size(st.hash);
        if (!live) continue;
        const auto it = std::lower_bound(bun_sorted.begin(), bun_sorted.end(), st.hash, [](const auto& p, uint32_t h) { return p.first < h; });
        if (it == bun_sorted.end() || it->first != st.hash) continue;
        if (it->second == live && st.size != live) ++bun_only_ok;
        else if (st.size == live && it->second != live) ++sep_only_ok;
    }
    out.fit = (bun_only_ok > 0 && !sep_only_ok) ? ReflectionFit::BothBrokenBundledCloser
            : (sep_only_ok > 0 && !bun_only_ok) ? ReflectionFit::BothBrokenSepCloser
                                                : ReflectionFit::BothBrokenTied;
    return out;
}

enum class Policy { Auto, Bundled, Separate };
inline std::optional<Policy> parse_policy(std::string_view text) {
    std::string low;
    for (char c : text) low.push_back(c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c);
    if (low == "auto") return Policy::Auto;
    if (low == "bundled") return Policy::Bundled;
    if (low == "separate") return Policy::Separate;
    return std::nullopt;
}
inline constexpr const char* policy_name(Policy p) {
    return p == Policy::Bundled ? "bundled" : p == Policy::Separate ? "separate" : "auto";
}

enum class DecisionKind { BundledSkippedSeparate, BundledForced, SeparateUsed, SeparateKept, SeparateForced };

struct Decision {
    DecisionKind kind = DecisionKind::SeparateKept;
    bool separate_has_issue = false, bundled_fits_game = true;
    std::string why;
    constexpr bool use_bundled() const { return kind == DecisionKind::BundledSkippedSeparate || kind == DecisionKind::BundledForced; }
    constexpr const char* code() const {
        switch (kind) {
            case DecisionKind::BundledSkippedSeparate: return "bundled-skipped-separate";
            case DecisionKind::BundledForced: return "bundled-forced";
            case DecisionKind::SeparateUsed: return "separate-used";
            case DecisionKind::SeparateKept: return "separate-kept";
            case DecisionKind::SeparateForced: return "separate-forced";
        }
        return "separate-kept";
    }
};

struct HostInput {
    Policy policy = Policy::Auto;
    bool sep_usable = true, sep_kiln_libs = false, bun_kiln_libs = false, same_bytes = false;
    std::string sep_problem, sep_version_text, bun_version_text;
    std::optional<std::array<int64_t, 3>> sep_version, bun_version;  // nullopt for loose DLL / missing version
    ReflectionSummary reflection;
};

// Unified decision rule shared with crates/kiln-manage/src/lua_host.rs (native/plugins/emf/tests/lua_host_cases.txt).
inline Decision choose_host(const HostInput& in) {
    const auto& r = in.reflection;
    const bool both_broken = r.fit == ReflectionFit::BothBrokenBundledCloser ||
                             r.fit == ReflectionFit::BothBrokenSepCloser || r.fit == ReflectionFit::BothBrokenTied;
    // the bundled copy's own mismatches count also where the separate one cannot be compared (fit Unknown)
    const bool bun_fits = !both_broken && r.fit != ReflectionFit::SepFitsBundledBroken && !r.bun_mismatches;
    const char* fit_note = r.fit == ReflectionFit::BothBrokenTied ? "; both copies also mismatch this game update"
                           : bun_fits                             ? ""
                                                                  : "; Kiln's bundled copy mismatches this game update";
    auto mm = [](uint32_t n, const std::string& f) { return std::to_string(n) + " mismatch(es)" + (f.empty() ? "" : ", including " + f); };

    auto decide = [&]() -> Decision {
        if (!in.sep_usable)
            return {DecisionKind::BundledSkippedSeparate, true, bun_fits, "cannot load (" + (in.sep_problem.empty() ? "missing or invalid DLL" : in.sep_problem) + ")" + fit_note};
        if (r.fit == ReflectionFit::BundledFitsSepBroken)
            return {DecisionKind::BundledSkippedSeparate, true, true, "built for different game types (" + mm(r.sep_mismatches, r.sep_first_mismatch) + "); Kiln's bundled copy fits the running game"};
        if (r.fit == ReflectionFit::SepFitsBundledBroken)
            return {DecisionKind::SeparateUsed, false, false, "fits the running game's types while Kiln's bundled copy has " + mm(r.bun_mismatches, r.bun_first_mismatch)};
        if (r.fit == ReflectionFit::BothBrokenBundledCloser)
            return {DecisionKind::BundledSkippedSeparate, true, false, "built for older game types (" + mm(r.sep_mismatches, r.sep_first_mismatch) + "); Kiln's bundled copy is closer, though this game update also changed types it uses"};
        if (r.fit == ReflectionFit::BothBrokenSepCloser)
            return {DecisionKind::SeparateUsed, true, false, "closer to the running game's types than Kiln's bundled copy, though this game update also changed types it uses"};

        const bool same_ver = in.sep_version && in.bun_version && detail::cmp_ver(*in.sep_version, *in.bun_version) == 0;
        if (in.sep_version && in.bun_version) {
            const int c = detail::cmp_ver(*in.sep_version, *in.bun_version);
            if (c > 0) return {DecisionKind::SeparateUsed, r.fit == ReflectionFit::BothBrokenTied, bun_fits, "newer version (" + in.sep_version_text + " vs Kiln's bundled " + in.bun_version_text + ")" + fit_note};
            if (c < 0) return {DecisionKind::BundledSkippedSeparate, true, bun_fits, "older version (" + in.sep_version_text + " vs Kiln's bundled " + in.bun_version_text + ")" + fit_note};
        }
        if (in.same_bytes) return {DecisionKind::BundledSkippedSeparate, false, bun_fits, std::string("identical to Kiln's bundled Lua host") + fit_note};
        if (same_ver && r.fit == ReflectionFit::BothFit && in.bun_kiln_libs && !in.sep_kiln_libs)
            return {DecisionKind::BundledSkippedSeparate, true, true, "same version " + in.sep_version_text + " without Kiln's Lua library bridge"};
        if (r.fit == ReflectionFit::BothBrokenTied)
            return {DecisionKind::SeparateKept, true, false, "both copies mismatch this game update (" + mm(r.sep_mismatches, r.sep_first_mismatch) + ")"};
        if (same_ver && in.bun_kiln_libs && !in.sep_kiln_libs)
            return {DecisionKind::SeparateKept, true, bun_fits, "same version " + in.sep_version_text + " without Kiln's Lua library bridge; could not check its game types"};
        if (!in.sep_version) return {DecisionKind::SeparateKept, false, bun_fits, "no manifest version or embedded game type table to compare"};
        return {DecisionKind::SeparateKept, false, bun_fits, "custom build at version " + in.sep_version_text + "; cannot be compared automatically"};
    };

    Decision d = decide();
    if (in.policy == Policy::Separate) { d.kind = DecisionKind::SeparateForced; d.why = "kept by kiln.json emf.luaHost=\"separate\" (" + d.why + ")"; }
    else if (in.policy == Policy::Bundled) { d.kind = DecisionKind::BundledForced; d.why = "skipped by kiln.json emf.luaHost=\"bundled\" (" + d.why + ")"; }
    return d;
}

}  // namespace kemf::bundled_lua
