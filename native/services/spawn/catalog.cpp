// SPDX-License-Identifier: MIT
#include "catalog.h"

#include <algorithm>
#include <cctype>
#include <map>
#include <mutex>
#include <numeric>
#include <set>
#include <unordered_map>

#include "services/kiln_spawn.h"

namespace kspawn::catalog {
namespace {

struct Shipped {
    const char* guid;
    const char* name;
    const char* display;
    uint32_t kind;
};
const Shipped kShipped[] = {
#include "catalog_data.inc"
};

std::mutex g_mu;
std::vector<Entry> g_sorted;                 // by lower-case name, then guid
std::map<Guid, size_t> g_by_guid;            // -> index in g_sorted
std::set<Guid> g_engine;
bool g_engine_loaded = false;
uint64_t g_merged_print = 0;                 // fingerprint of the rows merged last (0: none, or init() since)
size_t g_merges = 0;                         // merges that rebuilt the catalog (tests)
// find()'s indexes (review of G9): the first entry in g_sorted's order per exact name, per lower-case name and per
// lower-case in-game name. find() made three passes over the 12,000+ entries with a lower-case copy of each name, inside
// the Gate turn when a spawn named its template.
std::unordered_map<std::string, size_t> g_by_name, g_by_lname, g_by_ldisplay;

std::string lower(std::string_view s) {
    std::string r(s);
    for (char& c : r) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
    return r;
}

bool starts(const std::string& s, const char* p) { return s.rfind(p, 0) == 0; }

void rebuild(std::vector<Entry>&& list) {
    // by lower-case name, then guid: the lower-case names made once (the comparison made two copies per call: most of a
    // refresh of the engine's 12,269 templates)
    std::vector<std::string> low(list.size());
    for (size_t i = 0; i < list.size(); ++i) low[i] = lower(list[i].name);
    std::vector<size_t> order(list.size());
    std::iota(order.begin(), order.end(), size_t{0});
    std::sort(order.begin(), order.end(), [&](size_t a, size_t b) {
        return low[a] != low[b] ? low[a] < low[b] : list[a].guid < list[b].guid;
    });
    std::vector<Entry> sorted;
    sorted.reserve(list.size());
    g_by_name.clear(), g_by_lname.clear(), g_by_ldisplay.clear();
    g_by_name.reserve(list.size()), g_by_lname.reserve(list.size());
    for (size_t i : order) {
        const size_t at = sorted.size();
        g_by_name.emplace(list[i].name, at);  // emplace keeps the first in the order
        g_by_lname.emplace(std::move(low[i]), at);
        if (!list[i].display.empty()) g_by_ldisplay.emplace(lower(list[i].display), at);
        sorted.push_back(std::move(list[i]));
    }
    g_sorted = std::move(sorted);
    g_by_guid.clear();
    for (size_t i = 0; i < g_sorted.size(); ++i) g_by_guid[g_sorted[i].guid] = i;
}

// Everything merge_engine takes from the rows, in their order (FNV-1a; never 0). The game's map walks in the same order
// while nothing is added; after a growth the order may change, which only costs one merge.
uint64_t print_of(const std::vector<TemplateRow>& rows) {
    uint64_t h = 14695981039346656037ull;
    const auto add = [&h](const void* p, size_t n) {
        for (size_t i = 0; i < n; ++i) h = (h ^ static_cast<const uint8_t*>(p)[i]) * 1099511628211ull;
    };
    for (const TemplateRow& r : rows) {
        const uint8_t bits = static_cast<uint8_t>(r.family_known | r.flags_known << 1 | r.do_not_save << 2 | r.lifetime << 3 |
                                                  r.transform << 4 | r.random_loot << 5);
        const uint32_t len = static_cast<uint32_t>(r.name.size());
        add(r.guid.b, sizeof r.guid.b), add(&r.family, 1), add(&bits, 1), add(&len, sizeof len), add(r.name.data(), len);
    }
    return h ? h : 1;
}

}  // namespace

uint32_t kind_of(std::string_view template_name) {  // same rules as gen_catalog.py
    const std::string n = lower(template_name);
    if (n.find("lootpickup") != std::string::npos || starts(n, "pickup")) return KILN_TEMPLATE_PICKUP;
    if (n.find("townsfolk") != std::string::npos || starts(n, "npc_") || n.find("villager") != std::string::npos)
        return KILN_TEMPLATE_NPC;
    for (const char* p : {"enemy_", "base_enemy", "animal_", "base_animal", "fakeplayer_", "player_companion", "boss_",
                          "midboss_", "enemy"})
        if (starts(n, p)) return KILN_TEMPLATE_CREATURE;
    for (const char* p : {"prop_", "base_prop", "deco_"})
        if (starts(n, p)) return KILN_TEMPLATE_PROP;
    return n.empty() ? KILN_TEMPLATE_UNKNOWN : KILN_TEMPLATE_OTHER;
}

void init() {
    std::vector<Entry> list;
    for (const Shipped& s : kShipped) {
        Entry e;
        if (!Guid::parse(s.guid, &e.guid)) continue;
        e.name = s.name;
        e.display = s.display;
        e.kind = s.kind;
        e.source = 1;
        list.push_back(std::move(e));
    }
    std::lock_guard lock(g_mu);
    g_merged_print = 0;
    rebuild(std::move(list));
}

size_t merge_engine(const std::vector<TemplateRow>& rows) {
    // A name that stays unknown has the engine's list read every 5 s (spawn.cpp refresh_templates). The same rows again
    // change nothing here, and merging 12,269 of them is most of that read's cost.
    const uint64_t print = print_of(rows);
    std::lock_guard lock(g_mu);
    if (print == g_merged_print) return g_engine.size();
    std::vector<Entry> list = g_sorted;
    std::map<Guid, size_t> idx;
    for (size_t i = 0; i < list.size(); ++i) idx[list[i].guid] = i;
    for (const TemplateRow& r : rows) {
        g_engine.insert(r.guid);
        const uint32_t flags = (r.flags_known ? KILN_TEMPLATE_FLAG_KNOWN | (r.do_not_save ? KILN_TEMPLATE_FLAG_DO_NOT_SAVE : 0) |
                                                    (r.lifetime ? KILN_TEMPLATE_FLAG_LIFETIME : 0) |
                                                    (r.transform ? KILN_TEMPLATE_FLAG_TRANSFORM : 0)
                                              : 0) |
                               (r.family_known ? KILN_TEMPLATE_FLAG_FAMILY : 0);  // since 0.2.0-dev.32.18
        const uint32_t family = r.family_known ? r.family : 0;
        auto it = idx.find(r.guid);
        if (it != idx.end()) {
            Entry& e = list[it->second];
            e.source |= 2;
            e.flags = flags;
            e.family = family;
            e.random_loot = r.flags_known && r.random_loot;
            if (!r.name.empty()) e.name = r.name;  // the engine's own name wins
            continue;
        }
        Entry e;
        e.guid = r.guid;
        e.name = r.name;
        e.kind = kind_of(r.name);
        e.source = 2;
        e.flags = flags;
        e.family = family;
        e.random_loot = r.flags_known && r.random_loot;
        idx[e.guid] = list.size();
        list.push_back(std::move(e));
    }
    g_engine_loaded = g_engine_loaded || !rows.empty();
    rebuild(std::move(list));
    g_merged_print = print;
    ++g_merges;
    return g_engine.size();
}

size_t merges() {
    std::lock_guard lock(g_mu);
    return g_merges;
}

std::vector<Guid> match_names(std::string_view lower_substring) {
    std::vector<Guid> out;
    std::lock_guard lock(g_mu);
    for (const Entry& e : g_sorted)
        if (lower(e.name).find(lower_substring) != std::string::npos) out.push_back(e.guid);
    return out;
}

bool engine_loaded() {
    std::lock_guard lock(g_mu);
    return g_engine_loaded;
}

bool engine_has(const Guid& g) {
    std::lock_guard lock(g_mu);
    return g_engine.count(g) != 0;
}

bool find(std::string_view name, Entry* out) {
    if (name.empty()) return false;
    std::lock_guard lock(g_mu);
    // exact, then any case, then the in-game name: each the first in the catalog's order (rebuild's indexes)
    const auto take = [&](const std::unordered_map<std::string, size_t>& m, const std::string& k) {
        const auto it = m.find(k);
        if (it == m.end()) return false;
        *out = g_sorted[it->second];
        return true;
    };
    if (take(g_by_name, std::string(name))) return true;
    const std::string ln = lower(name);
    if (take(g_by_lname, ln) || take(g_by_ldisplay, ln)) return true;
    Guid g;
    if (Guid::parse(name, &g)) {
        auto it = g_by_guid.find(g);
        if (it != g_by_guid.end()) return *out = g_sorted[it->second], true;
    }
    return false;
}

bool get(const Guid& g, Entry* out) {
    std::lock_guard lock(g_mu);
    auto it = g_by_guid.find(g);
    if (it == g_by_guid.end()) return false;
    *out = g_sorted[it->second];
    return true;
}

size_t count() {
    std::lock_guard lock(g_mu);
    return g_sorted.size();
}

bool at(size_t index, Entry* out) {
    std::lock_guard lock(g_mu);
    if (index >= g_sorted.size()) return false;
    *out = g_sorted[index];
    return true;
}

}  // namespace kspawn::catalog
