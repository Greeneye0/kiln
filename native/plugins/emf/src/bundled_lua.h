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

constexpr bool is_lua_main(std::string_view main) {
    if (main.size() <= 4) return false;
    const auto ext = main.substr(main.size() - 4);
    return ext[0] == '.' && (ext[1] == 'l' || ext[1] == 'L') && (ext[2] == 'u' || ext[2] == 'U') &&
           (ext[3] == 'a' || ext[3] == 'A');
}

constexpr uint32_t fnv1a_32(std::string_view s) {
    uint32_t h = 0x811c9dc5u;
    for (unsigned char c : s) {
        h ^= c;
        h *= 0x01000193u;
    }
    return h;
}

// Observe the mods that won discovery. A switched-off separate lua host does not block Kiln's bundled host unless the
// player explicitly forced the separate host (policy == Separate).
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

inline uint16_t u16_le(std::string_view b, size_t off) {
    if (off > b.size() || b.size() - off < 2) return 0;
    return static_cast<uint16_t>(static_cast<uint8_t>(b[off]) | (static_cast<uint16_t>(static_cast<uint8_t>(b[off + 1])) << 8));
}

inline uint32_t u32_le(std::string_view b, size_t off) {
    if (off > b.size() || b.size() - off < 4) return 0;
    return static_cast<uint32_t>(u16_le(b, off)) | (static_cast<uint32_t>(u16_le(b, off + 2)) << 16);
}

inline uint64_t u64_le(std::string_view b, size_t off) {
    if (off > b.size() || b.size() - off < 8) return 0;
    return static_cast<uint64_t>(u32_le(b, off)) | (static_cast<uint64_t>(u32_le(b, off + 4)) << 32);
}

inline bool in_range(std::string_view b, size_t off, size_t n) { return off <= b.size() && n <= b.size() - off; }

inline std::string sha256_hex(std::string_view bytes) {
    static constexpr uint32_t k[64] = {
        0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
        0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
        0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
        0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
        0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
        0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
        0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
        0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u,
    };
    uint32_t h[8] = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au, 0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};
    auto rotr = [](uint32_t x, unsigned n) -> uint32_t { return (x >> n) | (x << (32 - n)); };
    auto block = [&](const uint8_t p[64]) {
        uint32_t w[64]{};
        for (int i = 0; i < 16; ++i)
            w[i] = (uint32_t(p[i * 4]) << 24) | (uint32_t(p[i * 4 + 1]) << 16) | (uint32_t(p[i * 4 + 2]) << 8) | uint32_t(p[i * 4 + 3]);
        for (int i = 16; i < 64; ++i) {
            const uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = h[0], b = h[1], c = h[2], d = h[3], e = h[4], f = h[5], g = h[6], hh = h[7];
        for (int i = 0; i < 64; ++i) {
            const uint32_t S1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            const uint32_t ch = (e & f) ^ ((~e) & g);
            const uint32_t t1 = hh + S1 + ch + k[i] + w[i];
            const uint32_t S0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            const uint32_t maj = (a & b) ^ (a & c) ^ (b & c);
            const uint32_t t2 = S0 + maj;
            hh = g; g = f; f = e; e = d + t1;
            d = c; c = b; b = a; a = t1 + t2;
        }
        h[0] += a; h[1] += b; h[2] += c; h[3] += d; h[4] += e; h[5] += f; h[6] += g; h[7] += hh;
    };
    uint8_t chunk[64]{};
    size_t i = 0;
    for (; i + 64 <= bytes.size(); i += 64) {
        for (size_t j = 0; j < 64; ++j) chunk[j] = static_cast<uint8_t>(bytes[i + j]);
        block(chunk);
    }
    uint8_t tail[128]{};
    const size_t rem = bytes.size() - i;
    for (size_t j = 0; j < rem; ++j) tail[j] = static_cast<uint8_t>(bytes[i + j]);
    tail[rem] = 0x80;
    const size_t total = rem < 56 ? 64 : 128;
    const uint64_t bits = static_cast<uint64_t>(bytes.size()) * 8;
    for (int j = 0; j < 8; ++j) tail[total - 1 - j] = static_cast<uint8_t>((bits >> (j * 8)) & 0xFF);
    block(tail);
    if (total == 128) block(tail + 64);
    static constexpr char hex[] = "0123456789abcdef";
    std::string out(64, '0');
    for (int w = 0; w < 8; ++w)
        for (int n = 0; n < 8; ++n) out[static_cast<size_t>(w * 8 + n)] = hex[(h[w] >> ((7 - n) * 4)) & 0xF];
    return out;
}

inline int cmp_ver(const std::array<int64_t, 3>& a, const std::array<int64_t, 3>& b) {
    for (size_t i = 0; i < 3; ++i)
        if (a[i] != b[i]) return a[i] < b[i] ? -1 : 1;
    return 0;
}

inline bool ascii_type_name(std::string_view s) {
    if (s.empty() || s.size() > 256) return false;
    for (unsigned char c : s)
        if (c < 0x21 || c > 0x7E) return false;
    return true;
}

inline std::string_view short_tail(std::string_view name) {
    const size_t pos = name.rfind("::");
    return pos == std::string_view::npos ? name : name.substr(pos + 2);
}

inline bool is_priority_type(std::string_view short_name) {
    return short_name == "PlayerState" || short_name == "PlayerInput" || short_name == "DynamicAggro" ||
           short_name == "Enemy01BehaviorState" || short_name == "PickupItem" || short_name == "HitEvent";
}

}  // namespace detail

// Pure UTC YYYY-MM-DD from Unix seconds (Howard Hinnant's civil-from-days algorithm; portable, no locale/TZ).
inline std::string format_utc_date(uint32_t unix_seconds) {
    const int64_t z = static_cast<int64_t>(unix_seconds / 86400u) + 719468;
    const int64_t era = (z >= 0 ? z : z - 146096) / 146097;
    const uint64_t doe = static_cast<uint64_t>(z - era * 146097);
    const uint64_t yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    int64_t y = static_cast<int64_t>(yoe) + era * 400;
    const uint64_t doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    const uint64_t mp = (5 * doy + 2) / 153;
    const uint64_t d = doy - (153 * mp + 2) / 5 + 1;
    const uint64_t m = mp < 10 ? mp + 3 : mp - 9;
    y += (m <= 2 ? 1 : 0);
    auto two = [](uint64_t v) {
        std::string s(2, '0');
        s[0] = static_cast<char>('0' + (v / 10) % 10);
        s[1] = static_cast<char>('0' + v % 10);
        return s;
    };
    return std::to_string(y) + "-" + two(m) + "-" + two(d);
}

struct ReflectedType {
    std::string name;
    std::string short_name;
    uint32_t hash = 0;
    uint32_t size = 0;
    uint32_t flags = 0;  // 1 = component, 2 = event
};

struct DllFacts {
    bool valid_pe = false;
    bool has_emf_mod_load = false;
    bool has_kiln_libraries = false;
    uint32_t build_timestamp = 0;  // COFF TimeDateStamp only when non-repro and plausible (2020..2100 UTC)
    bool repro_timestamp = false;
    std::string sha256;
    std::vector<ReflectedType> types;  // component/event entries parsed from embedded emf::gen::reflect::kTypes[]
    uint32_t reflection_checked = 0;
    uint32_t reflection_mismatches = 0;
    std::string first_mismatch;  // e.g. "PlayerState (96 vs game 104)"
};

// Reads factual metadata from a Windows x64 lua.dll byte buffer without loading or executing it:
// SHA-256, PE exports (emf_mod_load, kiln_emf_libraries_v1), non-repro PE TimeDateStamp, and any compiled
// emf::gen::reflect::kTypes[] component/event sizes in read-only data sections.
inline DllFacts inspect_dll_bytes(std::string_view bytes) {
    DllFacts out;
    if (bytes.empty()) return out;
    out.sha256 = detail::sha256_hex(bytes);
    if (bytes.size() < 64 || bytes[0] != 'M' || bytes[1] != 'Z') return out;
    const size_t pe = detail::u32_le(bytes, 0x3C);
    if (!detail::in_range(bytes, pe, 24) || detail::u32_le(bytes, pe) != 0x00004550u) return out;
    const uint16_t machine = detail::u16_le(bytes, pe + 4);
    const size_t nsect = detail::u16_le(bytes, pe + 6);
    const uint32_t coff_ts = detail::u32_le(bytes, pe + 8);
    const size_t opt_size = detail::u16_le(bytes, pe + 20);
    const uint16_t chars = detail::u16_le(bytes, pe + 22);
    if (machine != 0x8664u || (chars & 0x2000u) == 0) return out;
    const size_t opt = pe + 24;
    if (opt_size < 120 || !detail::in_range(bytes, opt, opt_size) || detail::u16_le(bytes, opt) != 0x20Bu) return out;
    const uint64_t image_base = detail::u64_le(bytes, opt + 24);
    const size_t ndirs = std::min<size_t>(detail::u32_le(bytes, opt + 108), (opt_size - 112) / 8);
    const size_t sec0 = opt + opt_size;
    if (nsect == 0 || nsect > 96 || !detail::in_range(bytes, sec0, nsect * 40)) return out;

    struct Section {
        uint32_t va, raw, rsz, chars;
    };
    std::vector<Section> secs;
    secs.reserve(nsect);
    for (size_t i = 0; i < nsect; ++i) {
        const size_t s = sec0 + i * 40;
        const uint32_t va = detail::u32_le(bytes, s + 12);
        const uint32_t rsz = detail::u32_le(bytes, s + 16);
        const uint32_t raw = detail::u32_le(bytes, s + 20);
        const uint32_t sch = detail::u32_le(bytes, s + 36);
        if (!detail::in_range(bytes, raw, rsz)) return out;
        secs.push_back({va, raw, rsz, sch});
    }
    out.valid_pe = true;

    auto rva_to_off = [&](uint32_t rva, size_t n) -> size_t {
        for (const auto& s : secs) {
            if (rva < s.va) continue;
            const size_t delta = static_cast<size_t>(rva - s.va);
            if (delta <= s.rsz && n <= s.rsz - delta) return static_cast<size_t>(s.raw) + delta;
        }
        return SIZE_MAX;
    };
    auto va_to_off = [&](uint64_t va, size_t n) -> size_t {
        if (va < image_base) return SIZE_MAX;
        const uint64_t rva = va - image_base;
        if (rva > 0xFFFFFFFFull) return SIZE_MAX;
        return rva_to_off(static_cast<uint32_t>(rva), n);
    };
    auto read_va_cstr = [&](uint64_t va, std::string* s_out) -> bool {
        const size_t off = va_to_off(va, 1);
        if (off == SIZE_MAX) return false;
        // Find section containing off so we never read past section raw bounds.
        size_t end = bytes.size();
        for (const auto& s : secs) {
            if (off >= s.raw && off < static_cast<size_t>(s.raw) + s.rsz) {
                end = static_cast<size_t>(s.raw) + s.rsz;
                break;
            }
        }
        const size_t max_len = std::min<size_t>(256, end - off);
        for (size_t i = 0; i < max_len; ++i) {
            if (bytes[off + i] == '\0') {
                s_out->assign(bytes.data() + off, i);
                return i > 0;
            }
        }
        return false;
    };

    // Debug directory (#6): detect IMAGE_DEBUG_TYPE_REPRO (16) so a deterministic build hash is never mistaken for a date.
    if (ndirs > 6) {
        const uint32_t dbg_rva = detail::u32_le(bytes, opt + 112 + 6 * 8);
        const uint32_t dbg_sz = detail::u32_le(bytes, opt + 112 + 6 * 8 + 4);
        if (dbg_rva != 0 && dbg_sz >= 28) {
            const size_t nentries = std::min<size_t>(dbg_sz / 28, 32);
            const size_t dbg_off = rva_to_off(dbg_rva, nentries * 28);
            if (dbg_off != SIZE_MAX) {
                for (size_t i = 0; i < nentries; ++i) {
                    if (detail::u32_le(bytes, dbg_off + i * 28 + 12) == 16u) {
                        out.repro_timestamp = true;
                        break;
                    }
                }
            }
        }
    }
    // Plausible UTC window: 2020-01-01..2100-01-01.
    if (!out.repro_timestamp && coff_ts >= 1577836800u && coff_ts <= 4102444800u) out.build_timestamp = coff_ts;

    // Export directory (#0)
    if (ndirs > 0) {
        const uint32_t exp_rva = detail::u32_le(bytes, opt + 112);
        const uint32_t exp_sz = detail::u32_le(bytes, opt + 116);
        if (exp_rva != 0 && exp_sz >= 40) {
            const size_t ed = rva_to_off(exp_rva, 40);
            if (ed != SIZE_MAX) {
                const size_t count = detail::u32_le(bytes, ed + 24);
                const size_t tbl = count > 0 && count <= 65536 ? rva_to_off(detail::u32_le(bytes, ed + 32), count * 4) : SIZE_MAX;
                if (tbl != SIZE_MAX) {
                    for (size_t i = 0; i < count; ++i) {
                        const uint32_t nrva = detail::u32_le(bytes, tbl + i * 4);
                        const size_t noff = rva_to_off(nrva, 1);
                        if (noff == SIZE_MAX) continue;
                        size_t len = 0;
                        while (len < 256 && noff + len < bytes.size() && bytes[noff + len] != '\0') ++len;
                        if (noff + len >= bytes.size() || bytes[noff + len] != '\0') continue;
                        const std::string_view name(bytes.data() + noff, len);
                        if (name == emf_load_export) out.has_emf_mod_load = true;
                        else if (name == kiln_libraries_export) out.has_kiln_libraries = true;
                    }
                }
            }
        }
    }

    // Embedded emf::gen::reflect::kTypes[] (40-byte entries in initialized non-executable sections).
    // Anchor on a well-known component entry verified by exact qualified name, short name, FNV-1a hash and flags.
    constexpr size_t kEntrySize = 40;
    constexpr std::array<std::pair<std::string_view, uint32_t>, 4> kAnchors = {{
        {"keen::ecs::PlayerState", fnv1a_32("keen::ecs::PlayerState")},
        {"keen::ecs::CurrentTransform", fnv1a_32("keen::ecs::CurrentTransform")},
        {"keen::ecs::PlayerInput", fnv1a_32("keen::ecs::PlayerInput")},
        {"keen::ecs::HitEvent", fnv1a_32("keen::ecs::HitEvent")},
    }};
    auto parse_type = [&](size_t off, ReflectedType* t) -> bool {
        if (!detail::in_range(bytes, off, kEntrySize)) return false;
        const uint64_t name_va = detail::u64_le(bytes, off);
        const uint64_t short_va = detail::u64_le(bytes, off + 8);
        const uint32_t hash = detail::u32_le(bytes, off + 16);
        const uint32_t size = detail::u32_le(bytes, off + 20);
        const uint32_t flags = detail::u32_le(bytes, off + 32);
        const uint32_t pad = detail::u32_le(bytes, off + 36);
        if (pad != 0 || flags > 3u || size == 0 || size >= (1u << 20)) return false;
        std::string name, short_name;
        if (!read_va_cstr(name_va, &name) || !detail::ascii_type_name(name)) return false;
        if (fnv1a_32(name) != hash) return false;
        if (!read_va_cstr(short_va, &short_name) || short_name != detail::short_tail(name)) return false;
        t->name = std::move(name);
        t->short_name = std::move(short_name);
        t->hash = hash;
        t->size = size;
        t->flags = flags;
        return true;
    };

    for (const auto& s : secs) {
        // Initialized, non-executable sections only (e.g. .rdata, .data).
        if ((s.chars & 0x20000000u) != 0 || (s.chars & 0x00000040u) == 0 || s.rsz < kEntrySize) continue;
        const size_t sec_begin = s.raw;
        const size_t sec_end = static_cast<size_t>(s.raw) + s.rsz;
        size_t anchor_off = SIZE_MAX;
        for (size_t off = sec_begin; off + kEntrySize <= sec_end; off += 8) {
            const uint32_t h = detail::u32_le(bytes, off + 16);
            bool hit = false;
            std::string_view expected_name;
            for (const auto& a : kAnchors) {
                if (a.second == h) {
                    hit = true;
                    expected_name = a.first;
                    break;
                }
            }
            if (!hit) continue;
            ReflectedType probe;
            if (parse_type(off, &probe) && probe.name == expected_name && (probe.flags & 3u) != 0) {
                anchor_off = off;
                break;
            }
        }
        if (anchor_off == SIZE_MAX) continue;
        size_t start = anchor_off;
        ReflectedType tmp;
        while (start >= sec_begin + kEntrySize && (anchor_off - start) / kEntrySize < 16384 &&
               parse_type(start - kEntrySize, &tmp)) {
            start -= kEntrySize;
        }
        for (size_t off = start; off + kEntrySize <= sec_end && out.types.size() < 16384; off += kEntrySize) {
            ReflectedType entry;
            if (!parse_type(off, &entry)) break;
            if ((entry.flags & 3u) != 0) out.types.push_back(std::move(entry));
        }
        if (!out.types.empty()) break;
    }
    return out;
}

template <class TypeSizeFn>
inline void check_reflection(DllFacts& facts, TypeSizeFn&& game_type_size) {
    facts.reflection_checked = 0;
    facts.reflection_mismatches = 0;
    facts.first_mismatch.clear();
    bool have_priority = false;
    for (const auto& t : facts.types) {
        if ((t.flags & 3u) == 0) continue;
        const uint32_t live = game_type_size(t.hash);
        if (live == 0) continue;
        ++facts.reflection_checked;
        if (live != t.size) {
            ++facts.reflection_mismatches;
            const bool prio = detail::is_priority_type(t.short_name);
            if (facts.first_mismatch.empty() || (!have_priority && prio)) {
                facts.first_mismatch = t.short_name + " (" + std::to_string(t.size) + " vs game " + std::to_string(live) + ")";
                have_priority = prio;
            }
        }
    }
}

enum class Policy { Auto, Bundled, Separate };

inline std::optional<Policy> parse_policy(std::string_view text) {
    std::string low;
    low.reserve(text.size());
    for (char c : text) low.push_back(c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c);
    if (low == "auto") return Policy::Auto;
    if (low == "bundled") return Policy::Bundled;
    if (low == "separate") return Policy::Separate;
    return std::nullopt;
}

inline constexpr const char* policy_name(Policy p) {
    switch (p) {
        case Policy::Bundled: return "bundled";
        case Policy::Separate: return "separate";
        default: return "auto";
    }
}

struct Candidate {
    std::array<int64_t, 3> version{0, 0, 0};
    std::string version_text;
    bool version_ok = false;
    DllFacts dll;
};

enum class DecisionKind { BundledSkippedSeparate, BundledForced, SeparateUsed, SeparateForced };

struct Decision {
    DecisionKind kind = DecisionKind::BundledSkippedSeparate;
    bool separate_has_issue = false;
    std::string why;

    constexpr bool use_bundled() const {
        return kind == DecisionKind::BundledSkippedSeparate || kind == DecisionKind::BundledForced;
    }
    constexpr const char* code() const {
        switch (kind) {
            case DecisionKind::BundledSkippedSeparate: return "bundled-skipped-separate";
            case DecisionKind::BundledForced: return "bundled-forced";
            case DecisionKind::SeparateUsed: return "separate-used";
            case DecisionKind::SeparateForced: return "separate-forced";
        }
        return "bundled-skipped-separate";
    }
};

// Compares an enabled separate Lua host against Kiln's bundled Lua host using factual signals only (never a guess):
// 1. Live game reflection fit (compiled kTypes[] vs running game's kiln.types sizes),
// 2. Manifest version (major.minor.patch),
// 3. Identical binary SHA-256,
// 4. Kiln Lua library bridge export (kiln_emf_libraries_v1),
// 5. Genuine non-repro PE build date (COFF TimeDateStamp).
// Policy::Separate always keeps the separate copy (owner rule: Kiln warns, it doesn't refuse).
inline Decision choose_host(const Candidate& sep, const Candidate& bun, Policy policy) {
    auto short_hash = [](const std::string& h) { return h.size() >= 8 ? h.substr(0, 8) : h; };
    const bool sep_bad = sep.dll.reflection_checked > 0 && sep.dll.reflection_mismatches > 0;
    const bool bun_bad = bun.dll.reflection_checked > 0 && bun.dll.reflection_mismatches > 0;
    const bool sep_fit = sep.dll.reflection_checked > 0 && sep.dll.reflection_mismatches == 0;

    auto auto_decision = [&]() -> Decision {
        // 1. Game reflection fit (strongest factual evidence: directly checks struct layouts against the running game).
        if (sep_bad && !bun_bad) {
            std::string why = "compiled for different game types (" + std::to_string(sep.dll.reflection_mismatches) +
                              " mismatch(es)";
            if (!sep.dll.first_mismatch.empty()) why += ", including " + sep.dll.first_mismatch;
            why += "); Kiln's bundled copy fits the running game";
            if (bun.dll.has_kiln_libraries && !sep.dll.has_kiln_libraries) why += " and provides Kiln's Lua library bridge";
            return {DecisionKind::BundledSkippedSeparate, true, why};
        }
        if (bun_bad && sep_fit) {
            std::string why = "fits the running game's types while Kiln's bundled copy has " +
                              std::to_string(bun.dll.reflection_mismatches) + " mismatch(es)";
            if (!bun.dll.first_mismatch.empty()) why += " (" + bun.dll.first_mismatch + ")";
            return {DecisionKind::SeparateUsed, false, why};
        }
        if (sep_bad && bun_bad && sep.dll.reflection_mismatches != bun.dll.reflection_mismatches) {
            if (sep.dll.reflection_mismatches < bun.dll.reflection_mismatches) {
                return {DecisionKind::SeparateUsed, true,
                        "fewer game type mismatches than Kiln's bundled copy (" +
                            std::to_string(sep.dll.reflection_mismatches) + " vs " +
                            std::to_string(bun.dll.reflection_mismatches) + ")"};
            }
            return {DecisionKind::BundledSkippedSeparate, true,
                    "more game type mismatches than Kiln's bundled copy (" +
                        std::to_string(sep.dll.reflection_mismatches) + " vs " +
                        std::to_string(bun.dll.reflection_mismatches) + ")"};
        }

        // 2. Semver version (when both parse cleanly).
        if (sep.version_ok && bun.version_ok) {
            const int c = detail::cmp_ver(sep.version, bun.version);
            if (c > 0) {
                std::string why = "newer version (" + sep.version_text + " vs Kiln's bundled " + bun.version_text + ")";
                if (bun.dll.has_kiln_libraries && !sep.dll.has_kiln_libraries)
                    why += "; note: lacks Kiln's Lua library bridge (kiln_emf_libraries_v1)";
                return {DecisionKind::SeparateUsed, false, why};
            }
            if (c < 0) {
                return {DecisionKind::BundledSkippedSeparate, true,
                        "older version (" + sep.version_text + " vs Kiln's bundled " + bun.version_text + ")"};
            }
        }

        // 3. Identical binary bytes.
        if (!sep.dll.sha256.empty() && sep.dll.sha256 == bun.dll.sha256) {
            return {DecisionKind::BundledSkippedSeparate, false,
                    "identical to Kiln's bundled Lua host (sha256 " + short_hash(sep.dll.sha256) + ")"};
        }

        // 4. Same version: Kiln's Lua library bridge export (kiln_emf_libraries_v1).
        if (bun.dll.has_kiln_libraries && !sep.dll.has_kiln_libraries) {
            std::string why = "same version " + sep.version_text + " without Kiln's Lua library bridge (kiln_emf_libraries_v1)";
            if (sep.dll.build_timestamp && bun.dll.build_timestamp && sep.dll.build_timestamp < bun.dll.build_timestamp) {
                why += ", built " + format_utc_date(sep.dll.build_timestamp) + " vs bundled " +
                       format_utc_date(bun.dll.build_timestamp);
            }
            return {DecisionKind::BundledSkippedSeparate, true, why};
        }
        if (sep.dll.has_kiln_libraries && !bun.dll.has_kiln_libraries) {
            return {DecisionKind::SeparateUsed, false,
                    "same version " + sep.version_text + " with Kiln's Lua library bridge (kiln_emf_libraries_v1)"};
        }

        // 5. Same version and bridge capability: genuine non-repro PE build timestamp.
        if (sep.dll.build_timestamp && bun.dll.build_timestamp && sep.dll.build_timestamp != bun.dll.build_timestamp) {
            const std::string sd = format_utc_date(sep.dll.build_timestamp);
            const std::string bd = format_utc_date(bun.dll.build_timestamp);
            if (sep.dll.build_timestamp > bun.dll.build_timestamp) {
                return {DecisionKind::SeparateUsed, false,
                        "same version " + sep.version_text + ", newer build (" + sd + " vs bundled " + bd + ")"};
            }
            return {DecisionKind::BundledSkippedSeparate, true,
                    "same version " + sep.version_text + ", older build (" + sd + " vs bundled " + bd + ")"};
        }

        // 6. Tie with no factual proof that separate is newer or fits better: prefer Kiln's bundled copy.
        std::string why = "same version " + sep.version_text;
        if (!sep.dll.sha256.empty() && !bun.dll.sha256.empty())
            why += " (sha256 " + short_hash(sep.dll.sha256) + " vs bundled " + short_hash(bun.dll.sha256) + ")";
        why += "; Kiln's bundled copy is used by default";
        return {DecisionKind::BundledSkippedSeparate, false, why};
    };

    Decision d = auto_decision();
    if (policy == Policy::Separate) {
        d.kind = DecisionKind::SeparateForced;
        d.why = "kept by kiln.json emf.luaHost=\"separate\" (" + d.why + ")";
    } else if (policy == Policy::Bundled) {
        d.kind = DecisionKind::BundledForced;
        d.why = "skipped by kiln.json emf.luaHost=\"bundled\" (" + d.why + ")";
    }
    return d;
}

}  // namespace kemf::bundled_lua
