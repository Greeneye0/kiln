// SPDX-License-Identifier: MIT
// kiln.content: the room left for creatures (0.2.0-dev.33.28). Each world has two tables a mod's creature takes places in,
// both with a fixed size in the game (since 0.2.0-dev.33.29 Kiln gives a world bigger ones when mods need them: `larger`,
// `grows_to` and `grown` below): the template infos (docs/re/gamedata.md "Templates") and the ids of the action sequences (the
// ActionSequenceRegistry's map, "Other id maps Kiln inserts into": a creature with a body of its own takes several). The
// game's own fill most of each and everything a mod adds takes a place of what is left. This file reads one world's two
// tables, says who added what and words the result; pure (no Windows, no game pointers of its own: the reader and the
// offsets come from the caller). gamedata_creature_room.cpp is its use.
//
// Every number is measured. Capacity and count are the table's own. Who added a place is what is known of it: a resource a
// mod serves as new, or a loader's change journal. The game's own are the ones nobody added, which holds only while every
// loader's additions are recorded; else the game's own stay unsaid.
#pragma once
#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <functional>
#include <map>
#include <optional>
#include <set>
#include <string>
#include <utility>
#include <vector>

namespace kc::gd::room {

using Guid = std::array<uint8_t, 16>;
// Copies n bytes at `at` (guarded); false when they are not readable.
using Reader = std::function<bool(uintptr_t at, void* out, size_t n)>;

// The most places a table is taken to have: a guard for the sizes computed from it, not the game's size.
inline constexpr uint64_t kMaxPlaces = uint64_t{1} << 22;

// Offsets of the running build, all from the sigdb; -1: not verified. The TemplateInfo array is on both sides (the map
// of GUIDs is only verified on the server).
struct Layout {
    int64_t storage = -1;     // world.storage: world -> the holder whose first qword is the ECS registry
    int64_t tmpl_array = -1;  // gamedata/tmpl.array: registry -> the TemplateInfo array header, its data pointer first
    int64_t count = -1;       // gamedata/tarr.count
    int64_t cap = -1;         // gamedata/tarr.cap
    int64_t record = -1;      // gamedata/tinfo.size: bytes from one TemplateInfo to the next, its GUID first
    bool valid() const {
        for (const int64_t v : {storage, tmpl_array, count, cap})
            if (v < 0 || v > (int64_t{1} << 28)) return false;
        return record >= static_cast<int64_t>(sizeof(Guid)) && record <= 0x10000;
    }
};
struct Table {
    uint64_t cap = 0;
    std::vector<Guid> guids;  // every template of the table, in its order
};

// The template table's count alone: what each look costs while nothing changes.
inline bool template_count(const Reader& read, uintptr_t world, const Layout& l, uintptr_t* array, uint64_t* count, uint64_t* cap) {
    if (!world || !l.valid()) return false;
    const auto at = [&](uintptr_t a, auto* v) { return read(a, v, sizeof *v); };
    uintptr_t registry = 0;
    if (!at(world + static_cast<uintptr_t>(l.storage), &registry) || !registry) return false;
    *array = registry + static_cast<uintptr_t>(l.tmpl_array);
    if (!at(*array + static_cast<uintptr_t>(l.count), count) || !at(*array + static_cast<uintptr_t>(l.cap), cap)) return false;
    return *cap && *cap <= kMaxPlaces && *count <= *cap;
}

// One world's template table. false: not readable.
inline bool read_table(const Reader& read, uintptr_t world, const Layout& l, Table* out) {
    uintptr_t array = 0, data = 0;
    uint64_t count = 0, cap = 0;
    if (!template_count(read, world, l, &array, &count, &cap)) return false;
    Table t;
    t.cap = cap;
    t.guids.reserve(static_cast<size_t>(count));
    if (count && (!read(array, &data, sizeof data) || !data)) return false;
    const size_t step = static_cast<size_t>(l.record);
    std::vector<uint8_t> block;
    for (uint64_t i = 0; i < count;) {
        const uint64_t n = std::min<uint64_t>(count - i, 512);
        // up to the last GUID, not the last record's end: nothing past the array is asked for
        block.resize(static_cast<size_t>(n - 1) * step + sizeof(Guid));
        if (!read(data + static_cast<uintptr_t>(i) * step, block.data(), block.size())) return false;
        for (uint64_t k = 0; k < n; ++k) {
            Guid g;
            std::memcpy(g.data(), block.data() + static_cast<size_t>(k) * step, g.size());
            t.guids.push_back(g);
        }
        i += n;
    }
    *out = std::move(t);
    return true;
}

// Whether what was read is the table: each GUID once, and at least 99 in 100 of them a template the game data lists.
inline bool plausible(const Table& t, const std::set<Guid>& listed) {
    if (std::set<Guid>(t.guids.begin(), t.guids.end()).size() != t.guids.size()) return false;
    size_t unknown = 0;
    for (const Guid& g : t.guids) unknown += listed.count(g) ? 0 : 1;
    return unknown * 100 <= t.guids.size();
}

// A game hash map with u32 keys (the ActionSequenceRegistry's, FNV-1a of each sequence's GUID). The game's load factor keeps
// half its slots free, so half the capacity is its room.
struct MapLayout {
    int64_t cap = -1, count = -1, bits = -1, keys = -1;  // content/hmap.* (the count is a u32)
    bool valid() const {
        for (const int64_t v : {cap, count, bits, keys})
            if (v < 0 || v > 0x1000) return false;
        return true;
    }
};
struct Ids {
    uint64_t cap = 0;  // the room: half the map's slots
    std::vector<uint32_t> keys;
};
// The count alone.
inline bool id_count(const Reader& read, uintptr_t map, const MapLayout& l, uint32_t* count) {
    return map && l.valid() && read(map + static_cast<uintptr_t>(l.count), count, sizeof *count);
}
// false: unreadable, or the occupied slots are not the map's count.
inline bool read_ids(const Reader& read, uintptr_t map, const MapLayout& l, Ids* out) {
    uint32_t count = 0;
    uint64_t cap = 0;
    uintptr_t bits_at = 0, keys_at = 0;
    if (!id_count(read, map, l, &count) || !read(map + static_cast<uintptr_t>(l.cap), &cap, sizeof cap) ||
        !read(map + static_cast<uintptr_t>(l.bits), &bits_at, sizeof bits_at) ||
        !read(map + static_cast<uintptr_t>(l.keys), &keys_at, sizeof keys_at))
        return false;
    if (!cap || (cap & (cap - 1)) != 0 || cap > kMaxPlaces * 4 || count > cap || !bits_at || !keys_at) return false;
    std::vector<uint64_t> bits(static_cast<size_t>((cap + 63) / 64));
    std::vector<uint32_t> keys(static_cast<size_t>(cap));
    if (!read(bits_at, bits.data(), bits.size() * sizeof(uint64_t)) || !read(keys_at, keys.data(), keys.size() * sizeof(uint32_t)))
        return false;
    Ids ids;
    ids.cap = cap / 2;
    ids.keys.reserve(count);
    for (uint64_t i = 0; i < cap; ++i)
        if ((bits[static_cast<size_t>(i >> 6)] >> (i & 63)) & 1) ids.keys.push_back(keys[static_cast<size_t>(i)]);
    if (ids.keys.size() != count) return false;
    *out = std::move(ids);
    return true;
}

// Who added a place: a mod's name, or a loader's entry.
struct Added {
    std::string who;
    bool loader = false;  // another loader's (EML, ShroudForge) rather than a mod Kiln runs
};
// The one entry for what a loader added without a name.
inline constexpr const char* kOtherLoaders = "other loaders";

struct Who {
    std::string name;
    uint64_t n = 0;
    bool loader = false;
};

enum class What : uint8_t { Templates, Sequences };
inline const char* things(What w, uint64_t n = 2) {
    if (w == What::Templates) return n == 1 ? "template" : "templates";
    return n == 1 ? "action sequence" : "action sequences";
}

struct Room {
    What what = What::Templates;
    uint64_t grows_to = 0;  // action sequences: Kiln makes the list bigger as mods need, up to this (0: a fixed size)
    bool grown = false;     // and has made it bigger in this world
    uint64_t cap = 0, used = 0;
    std::optional<uint64_t> game;  // the game's own; nullopt: not known
    std::vector<Who> by;           // most first, then by name
    bool larger = false;           // Kiln's template table of 16,384 places (gamedata_template_room.h), not the game's
    uint64_t added() const {
        uint64_t n = 0;
        for (const Who& w : by) n += w.n;
        return n;
    }
    uint64_t loaders() const {
        uint64_t n = 0;
        for (const Who& w : by) n += w.loader ? w.n : 0;
        return n;
    }
    uint64_t left() const { return cap > used ? cap - used : 0; }
};

// Each entry of a table counts once, for whoever `added` it. `recorded`: every loader's additions are in `added`, so the rest
// are the game's own.
template <class Key>
Room tally(What what, uint64_t cap, const std::vector<Key>& keys, const std::map<Key, Added>& added, bool recorded) {
    Room r;
    r.what = what, r.cap = cap, r.used = keys.size();
    std::map<std::string, Who> by;
    uint64_t rest = 0;
    for (const Key& k : keys) {
        const auto a = added.find(k);
        if (a == added.end()) {
            ++rest;
            continue;
        }
        Who& w = by[a->second.who];
        w.name = a->second.who, w.loader = a->second.loader, ++w.n;
    }
    if (recorded) r.game = rest;
    for (auto& [name, w] : by) r.by.push_back(std::move(w));
    std::stable_sort(r.by.begin(), r.by.end(), [](const Who& a, const Who& b) { return a.n > b.n; });
    return r;
}
inline Room tally(const Table& t, const std::map<Guid, Added>& added, bool recorded) {
    return tally(What::Templates, t.cap, t.guids, added, recorded);
}
inline Room tally(const Ids& t, const std::map<uint32_t, Added>& added, bool recorded) {
    return tally(What::Sequences, t.cap, t.keys, added, recorded);
}

// 12454 -> "12,454".
inline std::string num(uint64_t n) {
    std::string s = std::to_string(n);
    for (int i = static_cast<int>(s.size()) - 3; i > 0; i -= 3) s.insert(static_cast<size_t>(i), ",");
    return s;
}

// The table is Kiln's bigger one: the template table of 16,384 places, or an action sequence list Kiln has made bigger.
inline bool bigger(const Room& r) { return r.larger || r.grown; }
// Whose room is left to mods, as the lines say it.
inline const char* leaves(const Room& r) { return bigger(r) ? " the larger table leaves free" : " the game leaves free"; }

// The free room the game leaves. Unknown game's own: at least what is left plus what mods are known to use.
inline uint64_t free_room(const Room& r) { return r.game ? r.cap - *r.game : r.left() + r.added(); }
// Less than a tenth of the free room is left. Never for a list that grows.
inline bool low(const Room& r) { return !r.grows_to && (r.left() * 10 < free_room(r) || r.left() == 0); }

// "War Horse 190, More Spells 80, 4 others 42": up to `named` + 1 are all named, more end in the others.
inline std::string names(const std::vector<Who>& by, size_t named) {
    std::string s;
    const size_t shown = by.size() > named + 1 ? named : by.size();
    for (size_t i = 0; i < shown; ++i) s += (i ? ", " : "") + by[i].name + " " + num(by[i].n);
    if (shown < by.size()) {
        uint64_t n = 0;
        for (size_t i = shown; i < by.size(); ++i) n += by[i].n;
        s += ", " + num(by.size() - shown) + " others " + num(n);
    }
    return s;
}
// Both tables at once: "War Horse 190 / 1,020, ..." (templates / action sequences), the largest share of either first.
inline std::string names(const Room& t, const Room& s, size_t named) {
    struct Both {
        std::string name;
        uint64_t t = 0, s = 0;
    };
    std::map<std::string, Both> by;
    for (const Who& w : t.by) by[w.name].t = w.n;
    for (const Who& w : s.by) by[w.name].s = w.n;
    std::vector<Both> list;
    for (auto& [name, b] : by) b.name = name, list.push_back(b);
    const double tf = static_cast<double>(std::max<uint64_t>(free_room(t), 1)), sf = static_cast<double>(std::max<uint64_t>(free_room(s), 1));
    const auto share = [&](const Both& b) { return std::max(static_cast<double>(b.t) / tf, static_cast<double>(b.s) / sf); };
    std::stable_sort(list.begin(), list.end(), [&](const Both& a, const Both& b) { return share(a) > share(b); });
    std::string out;
    const size_t shown = list.size() > named + 1 ? named : list.size();
    for (size_t i = 0; i < shown; ++i) out += (i ? ", " : "") + list[i].name + " " + num(list[i].t) + " / " + num(list[i].s);
    if (shown < list.size()) {
        uint64_t tn = 0, sn = 0;
        for (size_t i = shown; i < list.size(); ++i) tn += list[i].t, sn += list[i].s;
        out += ", " + num(list.size() - shown) + " others " + num(tn) + " / " + num(sn);
    }
    return out;
}
inline constexpr size_t kNamedInLine = 2;     // the status line and the warning
inline constexpr size_t kNamedWhenFull = 12;  // a full table: how many each mod uses

inline constexpr const char* kLineStart = "creature room: ";
inline constexpr const char* kUnrecorded =
    ". What other loaders may have added cannot be told apart from the game's own";

// One table's part of the line.
inline std::string part(const Room& r) {
    if (r.grows_to) {  // no room left to count: what mods use, and that there is more when they need it
        const std::string who = names(r.by, kNamedInLine);
        const std::string mine = "mods use " + num(r.added()) + " " + things(r.what, r.added()) + (who.empty() ? "" : " (" + who + ")");
        return (r.game ? mine : num(r.used) + " " + things(r.what, r.used) + " in this world, of which known " + mine) +
               "; Kiln makes the list bigger when they need more";
    }
    if (r.game) {
        const std::string who = names(r.by, kNamedInLine);
        return "mods use " + num(r.added()) + " of the " + num(free_room(r)) + " " + things(r.what) + leaves(r) +
               (who.empty() ? "" : " (" + who + ")") + "; " + num(r.left()) + " left";
    }
    const std::string mine =
        r.by.empty() ? "no mod is known to add any" : "known mods use " + num(r.added()) + " (" + names(r.by, kNamedInLine) + ")";
    return num(r.used) + " of " + num(r.cap) + " places for " + things(r.what) + " used, " + num(r.left()) + " left, " + mine;
}

// The one line per world. `s` null: the action sequences could not be measured (never guessed).
inline std::string line(const Room& t, const Room* s = nullptr) {
    // a list that grows is no part of "X and Y left" and runs out first of nothing
    if (s && s->grows_to) return kLineStart + part(t) + "; " + part(*s) + (t.game && s->game ? "" : kUnrecorded);
    if (!s) return kLineStart + part(t) + (t.game ? "" : kUnrecorded);
    if (!t.game || !s->game) return kLineStart + part(t) + "; " + part(*s) + (t.game && s->game ? "" : kUnrecorded);
    if (bigger(t) || bigger(*s)) return kLineStart + part(t) + "; " + part(*s);  // each table says whose room it is
    std::string out = kLineStart + std::string("mods use ") + num(t.added()) + " of the " + num(free_room(t)) + " templates and " +
                      num(s->added()) + " of the " + num(free_room(*s)) + " action sequences the game leaves free";
    const std::string who = names(t, *s, kNamedInLine);
    if (!who.empty()) out += " (templates / action sequences: " + who + ")";
    out += "; " + num(t.left()) + " " + things(t.what, t.left()) + " and " + num(s->left()) + " " + things(s->what, s->left()) + " left";
    if (t.added() || s->added()) {
        // the one with the smaller share left goes first
        const uint64_t a = t.left() * std::max<uint64_t>(free_room(*s), 1), b = s->left() * std::max<uint64_t>(free_room(t), 1);
        if (a != b) out += std::string("; ") + things(a < b ? t.what : s->what) + " run out first";
    }
    return out;
}

// The launcher's Doctor and the support report read this line (kiln-manage doctor/creature_room.rs). Both sides are tested
// against the same file, tests/creature_room_warnings.txt: a change of its words fails one of them.
inline constexpr const char* kWarningStart = "creature room: almost full: ";

inline std::string warning(const Room& r) {
    const std::string of =
        r.game ? " left of the " + num(free_room(r)) + leaves(r) : " left of " + num(r.cap) + " places";
    const std::string who = names(r.by, r.left() ? kNamedInLine : kNamedWhenFull);
    return kWarningStart + num(r.left()) + " " + things(r.what, r.left()) + of + (who.empty() ? "" : "; most used by " + who) + ". " +
           (r.what == What::Templates ? "A template" : "An action sequence") + " that does not fit is refused";
}

// kiln.templates: the line, every mod's share of both tables, and what each table holds.
inline std::vector<std::string> report(const Room& t, const Room* s = nullptr) {
    std::vector<std::string> out{line(t, s)};
    std::map<std::string, std::pair<uint64_t, uint64_t>> by;
    for (const Who& w : t.by) by[w.name].first = w.n;
    if (s)
        for (const Who& w : s->by) by[w.name].second = w.n;
    std::vector<std::pair<std::string, std::pair<uint64_t, uint64_t>>> rows(by.begin(), by.end());
    std::stable_sort(rows.begin(), rows.end(), [](const auto& a, const auto& b) { return a.second > b.second; });
    out.push_back(s ? "by mod (templates / action sequences):" : "by mod (templates):");
    if (rows.empty()) out.push_back("  no mod adds any");
    for (const auto& [name, n] : rows) out.push_back("  " + name + ": " + num(n.first) + (s ? " / " + num(n.second) : ""));
    for (const Room* r : {&t, s}) {
        if (!r) continue;
        out.push_back(std::string(things(r->what)) + ": " + num(r->cap) + (r->grows_to ? " places now (more when needed), " : " places, ") +
                      (r->game ? num(*r->game) + " the game's own, " : "") + num(r->used) + " used, " + num(r->left()) + " left");
    }
    return out;
}

// What a refusal adds: how many each mod uses.
inline std::string users(const Room& r) {
    const std::string who = names(r.by, kNamedWhenFull);
    return who.empty() ? std::string() : "; used by " + who;
}

// What kiln.log is told: the line when it differs from the last one said in this process, and each table's warning likewise.
struct Said {
    std::optional<std::string> line;
    std::vector<std::string> warnings;
};
struct Voice {
    std::string last_line, last_warning[2];
    Said say(const Room& t, const Room* s = nullptr) {
        Said out;
        std::string l = room::line(t, s);
        if (l != last_line) last_line = l, out.line = std::move(l);
        for (const Room* r : {&t, s}) {
            if (!r) continue;
            std::string& last = last_warning[static_cast<size_t>(r->what)];
            if (!low(*r)) {
                last.clear();  // room again: the next time it runs short is said
                continue;
            }
            std::string w = warning(*r);
            if (w != last) last = w, out.warnings.push_back(std::move(w));
        }
        return out;
    }
};

// A world's templates and sequences go in over several steps (waiting clones, blocks): its tables are told once their
// counts hold between two looks, and again after they change.
struct Settle {
    uint64_t seen = UINT64_MAX, told = UINT64_MAX;
    bool look(uint64_t count) {
        if (count != seen) {
            seen = count;
            return false;
        }
        if (count == told) return false;
        told = count;
        return true;
    }
    void reset() { seen = told = UINT64_MAX; }
};

// A budget's numbers (kiln_capacity.h): known only with the game's own.
struct Counts {
    bool known = false;
    uint64_t capacity = 0, game = 0, mods = 0, loaders = 0;
};
inline Counts counts(const Room& r) {
    if (!r.game) return {};
    // a list that grows: a mod that asks what it may still add is told what it can grow to, not what it holds now
    return {true, r.grows_to ? r.grows_to : r.cap, *r.game, r.added() - r.loaders(), r.loaders()};
}

}  // namespace kc::gd::room
