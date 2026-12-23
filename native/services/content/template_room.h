// SPDX-License-Identifier: MIT
// kiln.content: how many creature templates are left (0.2.0-dev.33.28). Each world has its own table of template infos
// (docs/re/gamedata.md "Templates"): the game's own fill most of it and everything a mod adds takes a place of what is
// left. This file reads one world's table, says who added what and words the result; pure (no Windows, no game
// pointers of its own: the reader and the offsets come from the caller). gamedata_template_room.cpp is its use.
//
// Every number is measured. The capacity and the count are the table's own. Who added a template is what is known of it:
// a Kiln definition, a resource a mod serves as new, or a loader's change journal. The game's own are the ones nobody
// added, which holds only while every loader's additions are recorded; else an earlier clean start's count of this build
// stands in, and without one the game's own stay unsaid.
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

#include "nlohmann/json.hpp"

namespace kc::gd::room {

using Guid = std::array<uint8_t, 16>;
// Copies n bytes at `at` (guarded); false when they are not readable.
using Reader = std::function<bool(uintptr_t at, void* out, size_t n)>;

// Offsets of the running build, all from the sigdb; -1: not verified.
struct Layout {
    int64_t storage = -1;     // world.storage: world -> the holder whose first qword is the ECS registry
    int64_t tmpl_array = -1;  // gamedata/tmpl.array: registry -> the TemplateInfo array header
    int64_t count = -1;       // gamedata/tarr.count
    int64_t cap = -1;         // gamedata/tarr.cap
    int64_t map = -1;         // spawn/registry.template_map: registry -> HashMap GUID -> TemplateInfo*
    int64_t map_cap = -1;     // content/hmap.capacity
    int64_t map_bits = -1;    // content/hmap.bits
    int64_t map_keys = -1;    // content/hmap.keys
    bool valid() const {
        for (const int64_t v : {storage, tmpl_array, count, cap, map, map_cap, map_bits, map_keys})
            if (v < 0 || v > (int64_t{1} << 28)) return false;
        return true;
    }
};

struct Table {
    uint64_t cap = 0;
    std::vector<Guid> guids;  // every template of the table, once
};

// The most places a table is taken to have: a guard for the sizes computed from it, not the game's size.
inline constexpr uint64_t kMaxPlaces = uint64_t{1} << 22;

// One world's table. false: not readable, or what was read does not hold together (the map's GUIDs are not the table's
// count): the caller says nothing then.
inline bool read_table(const Reader& read, uintptr_t world, const Layout& l, Table* out) {
    if (!world || !l.valid()) return false;
    const auto at = [&](uintptr_t a, auto* v) { return read(a, v, sizeof *v); };
    uintptr_t registry = 0;
    uint64_t count = 0, cap = 0, map_cap = 0;
    if (!at(world + static_cast<uintptr_t>(l.storage), &registry) || !registry) return false;
    const uintptr_t array = registry + static_cast<uintptr_t>(l.tmpl_array);
    if (!at(array + static_cast<uintptr_t>(l.count), &count) || !at(array + static_cast<uintptr_t>(l.cap), &cap)) return false;
    if (!cap || cap > kMaxPlaces || count > cap) return false;
    const uintptr_t map = registry + static_cast<uintptr_t>(l.map);
    uintptr_t bits_at = 0, keys_at = 0;
    if (!at(map + static_cast<uintptr_t>(l.map_cap), &map_cap) || !at(map + static_cast<uintptr_t>(l.map_bits), &bits_at) ||
        !at(map + static_cast<uintptr_t>(l.map_keys), &keys_at))
        return false;
    if (!map_cap || (map_cap & (map_cap - 1)) != 0 || map_cap > kMaxPlaces * 4 || count > map_cap || !bits_at || !keys_at) return false;
    std::vector<uint64_t> bits(static_cast<size_t>((map_cap + 63) / 64));
    std::vector<Guid> keys(static_cast<size_t>(map_cap));
    if (!read(bits_at, bits.data(), bits.size() * sizeof(uint64_t)) || !read(keys_at, keys.data(), keys.size() * sizeof(Guid))) return false;
    Table t;
    t.cap = cap;
    t.guids.reserve(static_cast<size_t>(count));
    for (uint64_t i = 0; i < map_cap; ++i)
        if ((bits[static_cast<size_t>(i >> 6)] >> (i & 63)) & 1) t.guids.push_back(keys[static_cast<size_t>(i)]);
    if (t.guids.size() != count) return false;
    *out = std::move(t);
    return true;
}

// Who added a template: a mod's name, or a loader's entry.
struct Added {
    std::string who;
    bool loader = false;  // another loader's (EML, ShroudForge) rather than a mod Kiln runs
};
// nullopt: nobody is known to have added it.
using Classify = std::function<std::optional<Added>(const Guid&)>;

// The one entry for what a loader added without a name.
inline constexpr const char* kOtherLoaders = "other loaders";

struct Who {
    std::string name;
    uint64_t n = 0;
    bool loader = false;
};

struct Room {
    uint64_t cap = 0, used = 0;
    std::optional<uint64_t> game;  // the game's own; nullopt: not known
    std::vector<Who> by;           // most first, then by name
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

// Each template of the table counts once, for what `classify` says of it. `recorded`: every loader's additions are among
// those answers, so the rest are the game's own. Without that, `clean` (the game's own as an earlier clean start of this
// build measured it) splits the rest; without it too the game's own stay unknown.
inline Room tally(const Table& t, const Classify& classify, bool recorded, std::optional<uint64_t> clean) {
    Room r;
    r.cap = t.cap, r.used = t.guids.size();
    std::map<std::string, Who> by;
    uint64_t rest = 0;
    for (const Guid& g : t.guids) {
        const std::optional<Added> a = classify ? classify(g) : std::nullopt;
        if (!a) {
            ++rest;
            continue;
        }
        Who& w = by[a->who];
        w.name = a->who, w.loader = a->loader, ++w.n;
    }
    if (recorded)
        r.game = rest;
    else if (clean && rest >= *clean) {
        r.game = *clean;
        if (rest > *clean) {
            Who& w = by[kOtherLoaders];
            w.name = kOtherLoaders, w.loader = true, w.n += rest - *clean;
        }
    }
    for (auto& [name, w] : by) r.by.push_back(std::move(w));
    std::stable_sort(r.by.begin(), r.by.end(), [](const Who& a, const Who& b) { return a.n > b.n; });
    return r;
}

// "War Horse 190, More Spells 80, 4 others 42": up to `named` + 1 are all named, more end in the others.
inline std::string names(const std::vector<Who>& by, size_t named) {
    std::string s;
    const size_t shown = by.size() > named + 1 ? named : by.size();
    for (size_t i = 0; i < shown; ++i) s += (i ? ", " : "") + by[i].name + " " + std::to_string(by[i].n);
    if (shown < by.size()) {
        uint64_t n = 0;
        for (size_t i = shown; i < by.size(); ++i) n += by[i].n;
        s += ", " + std::to_string(by.size() - shown) + " others " + std::to_string(n);
    }
    return s;
}
inline constexpr size_t kNamedInLine = 2;     // the status line and the warning
inline constexpr size_t kNamedInRefusal = 12;  // a refusal says how many each mod uses

inline std::string line(const Room& r) {
    if (r.game) {
        const std::string who = names(r.by, kNamedInLine);
        return "templates: mods use " + std::to_string(r.added()) + " of the " + std::to_string(r.cap - *r.game) + " the game leaves free" +
               (who.empty() ? "" : " (" + who + ")") + "; " + std::to_string(r.left()) + " left";
    }
    const std::string mine = r.by.empty() ? "no mod through Kiln adds any"
                                          : "mods through Kiln use " + std::to_string(r.added()) + " (" + names(r.by, kNamedInLine) + ")";
    return "templates: " + std::to_string(r.used) + " of " + std::to_string(r.cap) + " places used, " + std::to_string(r.left()) + " left; " +
           mine + ". Another loader changed the game's data and kept no record, so what it added cannot be told apart from the game's own";
}

// The free room the game leaves. Unknown game's own: at least what is left plus what mods are known to use.
inline uint64_t free_room(const Room& r) { return r.game ? r.cap - *r.game : r.left() + r.added(); }
// Less than a tenth of the free room is left.
inline bool low(const Room& r) { return r.left() * 10 < free_room(r) || r.left() == 0; }

// The first words of the warning: the launcher's Doctor and the support report look for them (kiln-manage
// doctor/template_room.rs).
inline constexpr const char* kWarningStart = "templates: almost full: ";

inline std::string warning(const Room& r) {
    const std::string of = r.game ? " left of the " + std::to_string(free_room(r)) + " the game leaves free" : " left of " + std::to_string(r.cap) + " places";
    const std::string who = names(r.by, kNamedInLine);
    return kWarningStart + std::to_string(r.left()) + of + (who.empty() ? "" : "; most used by " + who) +
           ". A template that does not fit is refused";
}

// What a refusal adds: how many each mod uses.
inline std::string users(const Room& r) {
    const std::string who = names(r.by, kNamedInRefusal);
    return who.empty() ? std::string() : "; used by " + who;
}

// What kiln.log is told: the line when it differs from the last one said in this process, and the warning likewise.
struct Said {
    std::optional<std::string> line, warning;
};
struct Voice {
    std::string last_line, last_warning;
    Said say(const Room& r) {
        Said s;
        std::string l = line(r);
        if (l != last_line) last_line = l, s.line = std::move(l);
        if (!low(r)) {
            last_warning.clear();  // room again: the next time it runs short is said
            return s;
        }
        std::string w = warning(r);
        if (w != last_warning) last_warning = w, s.warning = std::move(w);
        return s;
    }
};

// A world's templates go in over several steps (waiting clones, blocks): its table is told once its count holds between
// two looks, and again after it changes.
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

// The game's own as measured at a clean start, per build (<kiln>/data/gamedata/template-room.json):
// {"format": 1, "game": {"<exe sha256>": n}}.
inline std::optional<uint64_t> remembered(const std::string& text, const std::string& build) {
    const nlohmann::json j = nlohmann::json::parse(text, nullptr, false);
    if (!j.is_object() || !j.contains("game") || !j["game"].is_object()) return std::nullopt;
    const auto it = j["game"].find(build);
    if (it == j["game"].end() || !it->is_number_unsigned() || it->get<uint64_t>() > kMaxPlaces) return std::nullopt;
    return it->get<uint64_t>();
}
// The file's new text; empty: nothing to write. A smaller count replaces a larger one: data with something unrecorded in
// it only ever counts more.
inline std::string remember(const std::string& text, const std::string& build, uint64_t game) {
    if (build.empty()) return {};
    if (const auto had = remembered(text, build); had && *had <= game) return {};
    nlohmann::json j = nlohmann::json::parse(text, nullptr, false);
    if (!j.is_object() || !j.contains("game") || !j["game"].is_object()) j = {{"format", 1}, {"game", nlohmann::json::object()}};
    j["game"][build] = game;
    return j.dump();
}

// The budget's numbers (kiln_capacity.h): known only with the game's own.
struct Counts {
    bool known = false;
    uint64_t capacity = 0, game = 0, mods = 0, loaders = 0;
};
inline Counts counts(const Room& r) {
    if (!r.game) return {};
    return {true, r.cap, *r.game, r.added() - r.loaders(), r.loaders()};
}

}  // namespace kc::gd::room
