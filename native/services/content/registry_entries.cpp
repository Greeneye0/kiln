// SPDX-License-Identifier: MIT
// Stable entry authoring lowers into kiln.content's existing definition/placeholder/sync path, and the older front-ends' own
// definitions become registry entries (registry_entries.h: one definition path, dev.32 round 3 lane G6).
#include "registry_entries.h"
#include "registry/declared.h"
#include "../skills/kiln_skills.h"
#include "services/kiln_gamedata.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <deque>
#include <map>
#include <mutex>
#include <string_view>
#include <unordered_map>
#include <unordered_set>
#include <vector>

namespace kc {
// kiln.gamedata's clone definitions (gamedata_clones.cpp; gamedata.h declares them for its own files, in kc::gd)
namespace gd {
KilnResult clones_define(KilnOwner owner, uint32_t section, const std::string& json, bool pack, const std::string& source,
                         std::string* report);
uint32_t clones_forget_unbound(KilnOwner owner);
}  // namespace gd
bool nc_registered_guid(uint32_t kind, const std::string& guid, std::string* why);  // newcontent.cpp

EntryBackend registry_entry_backend(const std::string& registry, uint32_t* kind) {
    struct Row {
        const char* registry;
        EntryBackend backend;
        uint32_t kind;
    };
    static constexpr Row kRows[] = {
        {"items", EntryBackend::Content, KILN_CONTENT_ITEMS},     {"recipes", EntryBackend::Content, KILN_CONTENT_RECIPES},
        {"creatures", EntryBackend::GameData, KILN_GD_TEMPLATES}, {"impacts", EntryBackend::GameData, KILN_GD_TEMPLATES},
        {"buffs", EntryBackend::GameData, KILN_GD_BUFFS},         {"perks", EntryBackend::GameData, KILN_GD_PERKS},
        {"abilities", EntryBackend::GameData, KILN_GD_SEQUENCES}, {"skills", EntryBackend::Skills, 0},
        {"loot", EntryBackend::Loot, KILN_CONTENT_LOOT},          {"stations", EntryBackend::Station, 0},
        {"drops", EntryBackend::DropTable, KILN_CONTENT_DROPS},
    };
    for (const Row& r : kRows)
        if (registry == r.registry) {
            if (kind) *kind = r.kind;
            return r.backend;
        }
    if (kind) *kind = 0;
    return EntryBackend::None;
}

namespace {
using registry::json;
using registry::Value;

std::string lower_text(std::string s) {
    for (char& c : s) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
    return s;
}
std::string hex_id(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", v);
    return b;
}
// The name a kiln.gamedata clone or a kiln.skills node of an added entry carries: "<mod>.<name>" (letters, digits . _ -).
std::string native_name(const std::string& id) {
    std::string n = id;
    std::replace(n.begin(), n.end(), ':', '.');
    return n;
}
// The identity kiln.gamedata finds a game entry by: its GUID, else its 32-bit id ("0x...", a buff, a skill node).
std::string game_identity(const RegistryLive& in, const std::string& registry, const std::string& id) {
    if (const auto it = in.ids.find(registry + "|" + id); it != in.ids.end() && !it->second.empty()) return lower_text(it->second);
    if (const auto it = in.nums.find(registry + "|" + id); it != in.nums.end() && it->second) return hex_id(it->second);
    return {};
}
// The stable GUID of the added entry and its 32-bit id, refused when the id is zero or another entry of the registry has it.
bool added_identity(const registry::EntryRef& ref, const RegistryLive& in, std::string* guid, uint32_t* num, std::string* why) {
    *guid = in.added_guid(ref.registry, ref.id);
    uint8_t bytes[16]{};
    if (!guid_parse(*guid, bytes)) return *why = "the stable entry GUID is invalid", false;
    *num = fnv1a(bytes, 16);
    if (!*num) return *why = "the stable entry GUID hashes to reserved id zero", false;
    for (const auto& [key, value] : in.nums) {
        if (!key.starts_with(ref.registry + "|") || value != *num) continue;
        const auto old = in.ids.find(key);
        if (key != ref.registry + "|" + ref.id || old == in.ids.end() || lower_text(old->second) != lower_text(*guid))
            return *why = "stable entry id collision with " + key.substr(ref.registry.size() + 1) + "; choose a new Kiln id", false;
    }
    return true;
}
const Value* constructor(const registry::EntryDefinition& d, const char* field) {
    const auto it = d.constructor_values.find(field);
    return it == d.constructor_values.end() || it->second.kind == Value::None ? nullptr : &it->second;
}
// Whether kiln.content defines the entry for the registry (an add of this start's), so a definition naming it waits for it
// (registryDependencies): a game entry or an adopted one (its front-end defined it) is none.
bool content_dependency(const RegistryLive& in, const std::string& registry, const std::string& id) {
    if (id.starts_with("game:")) return false;
    const auto d = in.result.definitions.find({registry, id});
    return d == in.result.definitions.end() || !front_end_definition(d->second);
}
// The item a loot or station entry names, as kiln.content finds it: its GUID (a game item's, or the one an added item gets).
std::string item_guid(const RegistryLive& in, const std::string& id, std::set<std::string>* deps) {
    const auto found = in.ids.find("items|" + id);
    if (found == in.ids.end() || found->second.empty()) return {};
    if (content_dependency(in, "items", id)) deps->insert("items|" + id);
    return found->second;
}
// stations: the GUID of an added station's placed form (a template of its own: registry_entry_define_native defines it)
std::string placed_guid(const RegistryLive& in, const std::string& station) { return lower_text(in.added_guid("stations.placed", station)); }
// The added station an item places: the first added station (by Kiln id) whose item it is; nullptr: it places what its like places.
const std::string* station_placed_by(const RegistryLive& in, const std::string& item) {
    for (auto at = in.result.definitions.lower_bound(registry::EntryRef{"stations", ""}); at != in.result.definitions.end() && at->first.registry == "stations"; ++at) {
        const auto& [ref, d] = *at;
        if (front_end_definition(d)) continue;
        const auto it = d.constructor_values.find("item");
        if (it != d.constructor_values.end() && it->second.kind == Value::Text && it->second.t == item) return &ref.id;
    }
    return nullptr;
}
// A game entry of the base model (the end of a like chain), or nullptr (a data-only start's base may hold only what its edits change).
const registry::BaseModel::Entry* base_entry(const RegistryLive& in, const std::string& registry, const std::string& id) {
    const auto r = in.base.registries.find(registry);
    if (r == in.base.registries.end()) return nullptr;
    for (const auto& e : r->second)
        if (e.id == id) return &e;
    return nullptr;
}

// 32.37 lane G: an added entry's shown texts in the body its back-end takes, in the shape kiln.content's item definitions and
// kiln.gamedata's perk and buff clones read (newcontent.cpp, gamedata_clones.cpp): "displayName" / "description" for every language
// ("*"), "texts" {"<language>": {"name", "description"}} per language. A slot no mod gave is left out: the definition keeps its like
// entry's loca tag, so a Kiln client shows the like's own text in the player's language (the default name).
void put_texts(const registry::EntryDefinition& d, json* body) {
    json per = json::object();
    for (const auto& [slot, langs] : d.texts)
        for (const auto& [lang, text] : langs) {
            if (lang == "*") (*body)[slot == "name" ? "displayName" : slot] = text;
            else per[lang][slot] = text;
        }
    if (!per.empty()) (*body)["texts"] = std::move(per);
}

// loot: the added item's own random-loot entry, carried by the item's definition ("loot": like another item that drops).
json loot_part(const std::string& id, const RegistryLive& in, std::string* why) {
    const auto def = in.result.definitions.find({"loot", id});
    if (def == in.result.definitions.end() || front_end_definition(def->second)) return nullptr;
    const auto like = in.ids.find("items|" + def->second.base);
    if (like == in.ids.end() || like->second.empty()) return *why = "loot like " + def->second.base + " has no item on this build", nullptr;
    json loot = {{"like", like->second}};
    if (const Value* stack = constructor(def->second, "stack.min"); stack && stack->numeric()) loot["stackSizeMin"] = stack->as_double();
    if (const Value* stack = constructor(def->second, "stack.max"); stack && stack->numeric()) loot["stackSizeMax"] = stack->as_double();
    return loot;
}

json content_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    const auto base = in.ids.find(ref.registry + "|" + d.base);
    if (base == in.ids.end() || base->second.empty()) return fail("like " + d.base + " has no base GUID on this build");
    std::string guid;
    uint32_t num = 0;
    if (!added_identity(ref, in, &guid, &num, why)) return nullptr;
    std::string name = "Kiln_Registry_" + ref.registry + "_" + guid;
    std::erase(name, '-');
    json body = {{"guid", guid}, {"name", name}, {"base", base->second}, {"registryId", ref.id},
                 {"registryKind", ref.registry}, {"registryFields", json::object()}};
    if (ref.registry == "items") put_texts(d, &body);  // 32.37 lane G (recipes take none: a recipe shows its output's name)
    std::set<std::string> dependencies;
    if (content_dependency(in, ref.registry, d.like)) dependencies.insert(ref.registry + "|" + d.like);
    const auto* spec = in.schema->registry(ref.registry);
    if (!spec) return fail("unknown registry " + ref.registry);
    for (const auto& [field, value] : d.constructor_values) {
        const auto* f = spec->field(field);
        if (!f || f->read_only || field.find('[') != std::string::npos || value.kind == registry::Value::None) continue;
        std::string reason;
        // An inherited unproven field stays as the base's bytes. Explicit unproven writes were already refused by the stage.
        if (in.regmap->mapping(ref.registry, field, &reason) != registry::map::Mapping::Mapped) continue;
        // review-gate-g11b: a Kiln-valued field (items.toolWear: kiln.items holds it) is no part of the clone's bytes; every base has
        // the game's 1 for it, and binding it while the clone is private would refuse the whole entry. The entry's own rows of it
        // bind live once the item is published
        if (const auto rm = in.regmap->registries.find(ref.registry); rm != in.regmap->registries.end())
            if (const auto row = rm->second.rows.find(field); row != rm->second.rows.end() && registry::map::is_kiln_valued(row->second.conv)) continue;
        // A game value outside Kiln's range can only be inherited (the stage refuses a given one): the base's bytes stay, as for
        // an unproven field (lab: an item like the workbench, whose levels.max 0 is no item level 1..105, never registered)
        if (value.numeric() && ((f->min && value.as_double() < *f->min) || (f->max && value.as_double() > *f->max))) continue;
        // a raw map (items.configs: every config by id) is the clone's own bytes, never a first value: newcontent refused the whole
        // clone ("configs: a list holds plain values"), so every registry items add failed to register once attr-gear's configs
        // map came in (lane spells-registry-builder's lab, its fix 4e59f8db; the edit chain writes a key an add gives, after publish)
        if (f->type == registry::FieldType::Map) continue;
        // spells-registry-builder (32.37): a reference the like item already has (items.placedTemplate, ability) is the clone's own
        // bytes too, never a first value; only a reference the add gives a value of its own (another template, another cast) is one
        if (f->type == registry::FieldType::Id) {
            const auto base_list = in.base.registries.find(ref.registry);
            const registry::Value* inherited = nullptr;
            if (base_list != in.base.registries.end())
                for (const auto& e : base_list->second)
                    if (e.id == d.like)
                        if (const auto v = e.fields.find(field); v != e.fields.end()) inherited = &v->second;
            if (!inherited || *inherited == value) continue;
        }
        body["registryFields"][field] = value.to_json();
    }
    if (ref.registry == "items") {
        body["rolledLoot"] = true; // the stable effective values, not newcontent's gear defaults
        std::string loot_why;
        json loot = loot_part(ref.id, in, &loot_why);
        if (!loot.is_null()) body["loot"] = std::move(loot);
        // the item of an added station places that station's own template (its workshop the mod's), not what its like places
        if (const std::string* station = station_placed_by(in, ref.id))
            body["refs"] = {{"equipment.placedEntity", placed_guid(in, *station)}};
    } else {
        for (const char* list : {"inputs", "outputs"}) {
            const auto value = d.constructor_values.find(list);
            if (value == d.constructor_values.end() || value->second.kind != registry::Value::List || value->second.list.empty())
                return fail(std::string("recipes.") + list + " needs at least one stack for an added recipe");
            json stacks = json::array();
            for (const auto& stack : value->second.list) {
                json out = json::object();
                const auto* item = stack.leaf("item");
                const auto* category = stack.leaf("category");
                const auto* count = stack.leaf("count");
                if (!count || count->kind != registry::Value::Int || count->i < 1 || count->i > 65535)
                    return fail(std::string("recipes.") + list + " has an invalid stack count");
                out["count"] = count->i;
                if (item && item->kind == registry::Value::Text) {
                    auto found = in.ids.find("items|" + item->t);
                    if (found == in.ids.end() || found->second.empty()) return fail("item " + item->t + " has no definition GUID");
                    out["item"] = found->second;
                    if (content_dependency(in, "items", item->t)) dependencies.insert("items|" + item->t);
                } else if (list[0] == 'i' && category && category->kind == registry::Value::Text) {
                    const auto found = in.nums.find("inputCategories|" + category->t);
                    if (found == in.nums.end() || !found->second) return fail("input category " + category->t + " is unknown");
                    char hex[16]; std::snprintf(hex, sizeof hex, "0x%08x", found->second); out["category"] = hex;
                } else return fail(std::string("recipes.") + list + " needs an item or input category");
                stacks.push_back(std::move(out));
            }
            body[list] = std::move(stacks);
        }
        if (auto it = d.constructor_values.find("duration"); it != d.constructor_values.end()) body["duration"] = it->second.to_json();
        const auto unlock = d.constructor_values.find("unlock");
        body["unlock"] = unlock != d.constructor_values.end() && unlock->second.t == "always" ? "always" : "base";
        // The station an added recipe is given: a station a mod adds (its own workshop, built by the recipes naming it), or
        // another game station (its workshop id); the like recipe's own station otherwise.
        // A game like recipe's own station (what its copy is at unless given another): nothing to say then. A copy of an added
        // recipe is made from the game recipe at the chain's end, so the station it inherits is said.
        std::string like_station;
        if (d.like.starts_with("game:"))
            if (const auto r = in.base.registries.find(ref.registry); r != in.base.registries.end())
                for (const auto& e : r->second)
                    if (e.id == d.like)
                        if (const auto f = e.fields.find("station"); f != e.fields.end() && f->second.kind == Value::Text) like_station = f->second.t;
        if (const Value* station = constructor(d, "station");
            station && station->kind == Value::Text && !station->t.empty() && station->t != "none" && station->t != like_station) {
            if (const auto added = in.result.definitions.find({"stations", station->t});
                added != in.result.definitions.end() && !front_end_definition(added->second)) {
                const std::string sguid = in.added_guid("stations", station->t);
                const Value* item = constructor(added->second, "item");
                const std::string iguid = item && item->kind == Value::Text ? item_guid(in, item->t, &dependencies) : std::string();
                if (iguid.empty()) return fail("station " + station->t + " has no item that builds it");
                body["station"] = "workshop:" + sguid;
                body["stationItem"] = iguid;  // (the station is no kiln.content definition: its item is the recipe's dependency)
                // listed in its like station's menu: a player's game gives the workshop a menu of its own laid out as that one, with
                // only its recipes (newcontent's own workshops, as Kiln.Blocks' stations)
                if (const auto menu = in.nums.find("stations|" + added->second.base); menu != in.nums.end() && menu->second)
                    body["menu"] = hex_id(menu->second);
            } else if (const auto num = in.nums.find("stations|" + station->t); num != in.nums.end() && num->second) {
                body["station"] = hex_id(num->second);
            } else if (!(d.like.starts_with("game:") && like_station.empty())) {
                // (a base that holds no recipes, a data-only start's: the station may be the like's own, which the copy keeps)
                return fail("station " + station->t + " is no station on this build");
            }
        }
        // Recipe construction already owns these lists/values, including during early registration before RL is populated.
        for (const char* field : {"inputs", "outputs", "duration", "unlock", "station"}) body["registryFields"].erase(field);
    }
    if (!dependencies.empty()) body["registryDependencies"] = dependencies;
    return body;
}

// creatures, impacts, buffs, perks, abilities: a kiln.gamedata clone of the like entry under the added entry's GUID. The add's
// field values are the registry's rows on the clone (the live back-end binds them by its GUID as on a game entry), so a
// relative edit of another mod composes over them and removing it restores them.
json gamedata_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    if (!d.like.starts_with("game:"))
        return fail("like " + d.like + ": an added " + ref.registry + " entry is a copy of a game entry (a copy of another added entry is not supported yet)");
    const std::string base = game_identity(in, ref.registry, d.base);
    if (base.empty()) return fail("like " + d.base + " has no game identity on this build");
    std::string guid;
    uint32_t num = 0;
    if (!added_identity(ref, in, &guid, &num, why)) return nullptr;
    const std::string name = native_name(ref.id);
    if (name.size() > 128) return fail("the id " + ref.id + " is longer than a kiln.gamedata name (128)");
    json body{{"guid", guid}, {"name", name}, {"base", base}, {"fields", json::object()}, {"registryId", ref.id},
              {"registryKind", ref.registry}};
    put_texts(d, &body);  // 32.37 lane G: perks and buffs (the registries whose schema lists entry.texts)
    return body;
}

// skills: a kiln.skills node like the game node, linked with the nodes its links name; the tree the next world reads is built
// with it at boot (kiln.skills serves the expanded resource before the world's loader runs).
json skills_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    if (!d.like.starts_with("game:")) return fail("like " + d.like + ": an added skill node is like a game node (a copy of another added node is not supported yet)");
    const auto like = in.nums.find("skills|" + d.base);
    if (like == in.nums.end() || !like->second) return fail("like " + d.base + " has no node id on this build");
    if (const Value* kind = constructor(d, "kind"); kind && kind->kind == Value::Text && kind->t == "root")
        return fail("like " + d.base + " is a root of the tree: a mod's node is never a new root");
    std::string guid;
    uint32_t num = 0;
    if (!added_identity(ref, in, &guid, &num, why)) return nullptr;
    const std::string name = native_name(ref.id);
    if (name.size() > 96) return fail("the id " + ref.id + " is longer than a skill node's debug name (96)");
    json from = json::array();
    std::set<std::string> deps;
    if (const Value* links = constructor(d, "links"); links && links->kind == Value::List)
        for (const Value& l : links->list) {
            if (l.kind != Value::Text || l.t.empty()) continue;
            if (l.t == ref.id) return fail("skills.links: a node is not linked with itself");
            if (l.t.starts_with("game:")) {
                const auto n = in.nums.find("skills|" + l.t);
                if (n == in.nums.end() || !n->second) return fail("skills.links: " + l.t + " is no node on this build");
                from.push_back(hex_id(n->second));
            } else {
                const auto g = in.ids.find("skills|" + l.t);
                if (g == in.ids.end() || g->second.empty()) return fail("skills.links: " + l.t + " is no node");
                from.push_back(lower_text(g->second));
                deps.insert("skills|" + l.t);
            }
        }
    if (from.empty()) return fail("skills.links: an added node needs at least one link (a node it is unlocked from)");
    // mod: kiln.skills keeps a node as its mod's (its native slots go by mod: mods with few nodes first, then by mod id)
    json body = {{"guid", guid}, {"name", name}, {"like", hex_id(like->second)}, {"from", from}, {"mod", d.mod}, {"registryId", ref.id},
                 {"registryKind", ref.registry}};
    if (const Value* cost = constructor(d, "cost"); cost && cost->numeric()) {
        if (cost->as_double() < 0 || cost->as_double() > 1000 || cost->as_double() != static_cast<double>(static_cast<int64_t>(cost->as_double())))
            return fail("skills.cost of an added node is a whole number 0..1000 (kiln.skills' range)");
        body["cost"] = static_cast<int64_t>(cost->as_double());
    }
    if (!deps.empty()) body["registryDependencies"] = deps;
    return body;
}

// loot: the item's definition carries it (loot_part); this body only says which item and like.
json loot_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    const auto item = in.result.definitions.find({"items", ref.id});
    if (item == in.result.definitions.end() || front_end_definition(item->second))
        return fail("a loot entry is added for an item the same mod adds (items add " + ref.id + "): the entry is the item's random loot");
    std::string loot_why;
    json loot = loot_part(ref.id, in, &loot_why);
    if (loot.is_null()) return fail(loot_why.empty() ? "loot like " + d.base + " has no item on this build" : loot_why);
    return json{{"registryId", ref.id}, {"registryKind", ref.registry}, {"item", in.added_guid("items", ref.id)}, {"loot", loot},
                {"registryDependencies", json::array({"items|" + ref.id})}};
}

// stations: a workshop of the mod's own under the added entry's GUID (its id FNV-1a of it), run by the recipes that name it
// (newcontent's own workshops), and what a player places: a template of its own, a copy of what the like station's item places
// whose Crafting and CraftingInteraction are the mod's workshop (the server's craft check compares Crafting.workshopId with the
// recipe's; a player's game opens the menu of CraftingInteraction's), placed by the station's item (an item the registry adds:
// its definition's equipment.placedEntity names the template). Kiln.Blocks' stations are made the same way (PropCompiler).
json station_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    std::string guid;
    uint32_t num = 0;
    if (!added_identity(ref, in, &guid, &num, why)) return nullptr;
    const Value* item = constructor(d, "item");
    std::set<std::string> deps;
    const std::string iguid = item && item->kind == Value::Text ? item_guid(in, item->t, &deps) : std::string();
    if (!item || item->kind != Value::Text || item->t.starts_with("game:") || item->t == "none")
        return fail("stations.item: an added station is placed by an item a mod adds (a game item places its own station)");
    if (iguid.empty()) return fail("stations.item: " + item->t + " is no item on this build");
    if (const auto def = in.result.definitions.find({"items", item->t}); def == in.result.definitions.end() || front_end_definition(def->second))
        return fail("stations.item: " + item->t + " is no item the registry adds (its definition names the station it places; an older front-end's item keeps what it places)");
    if (const std::string* first = station_placed_by(in, item->t); first && *first != ref.id)
        return fail("stations.item: " + item->t + " places " + *first + " already (an item places one station)");
    const std::string base = game_identity(in, ref.registry, d.base);
    if (base.empty()) return fail("like " + d.base + " has no game identity on this build");
    // what the like station's item places is what the copy starts from (a station's id is its item's, unless its item field says)
    std::string like_item = d.base;
    if (const registry::BaseModel::Entry* like = base_entry(in, ref.registry, d.base)) {
        if (const auto npc = like->fields.find("npc"); npc != like->fields.end() && npc->second.kind == Value::Bool && npc->second.b)
            return fail("like " + d.base + " is a villager's station: an added station is one a player places, like the workbench or the forge");
        if (const auto it = like->fields.find("item"); it != like->fields.end() && it->second.kind == Value::Text && !it->second.t.empty()) like_item = it->second.t;
    }
    const auto placer = in.ids.find("items|" + like_item);
    if (placer == in.ids.end() || placer->second.empty())
        return fail("like " + d.base + ": its item " + like_item + " is no item on this build (an added station is a copy of what it places)");
    const std::string name = native_name(ref.id) + ".station";
    if (name.size() > 128) return fail("the id " + ref.id + " is longer than a kiln.gamedata name (128, with \".station\")");
    json body = {{"guid", guid}, {"base", base}, {"stationItem", iguid}, {"registryId", ref.id}, {"registryKind", ref.registry}};
    body["placed"] = {{"guid", placed_guid(in, ref.id)}, {"name", name}, {"base", "item:" + lower_text(placer->second)},
                      {"fields", {{"Crafting.workshopId", num}, {"CraftingInteraction.workshopId", num}}}};
    if (!deps.empty()) body["registryDependencies"] = deps;
    return body;
}
// drops (kiln#198): a drop table of the mod's own, a copy of a game table (its stacks; the registry's rows on the entry are its
// own values). The game finds a table by GUID only, so the like's GUID is the copy's source.
json drop_table_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d, const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    if (!d.like.starts_with("game:"))
        return fail("like " + d.like + ": an added drop table is a copy of a game table (a copy of another added table is not supported yet)");
    const auto like = in.ids.find("drops|" + d.base);
    uint8_t g[16]{};
    if (like == in.ids.end() || !guid_parse(like->second, g)) return fail("like " + d.base + " has no table GUID on this build");
    std::string guid;
    uint32_t num = 0;
    if (!added_identity(ref, in, &guid, &num, why)) return nullptr;
    bool clear_stacks = false;
    if (const auto fo = in.result.fields.find(registry::FieldRef{ref.registry, ref.id, "entries"}); fo != in.result.fields.end()) {
        auto keeps_prefix = [](const Value& res, const Value& base) {
            if (base.kind != Value::List) return true;
            if (res.kind != Value::List || res.list.size() < base.list.size()) return false;
            for (size_t i = 0; i < base.list.size(); ++i) {
                const Value *a = res.list[i].leaf("item"), *b = base.list[i].leaf("item");
                if (!a || !b || !(*a == *b)) return false;
            }
            return true;
        };
        for (const registry::ChainRow& r : fo->second.chain) {
            if (r.kind != registry::WriterKind::Registry || r.stand_in || r.element.on) continue;
            if (r.list == registry::ListOp::Clear || r.list == registry::ListOp::Replace) {
                clear_stacks = true;
                break;
            }
            if (r.op.set && (fo->second.base.kind != Value::List || !keeps_prefix(fo->second.result, fo->second.base))) {
                clear_stacks = true;
                break;
            }
        }
    }
    json body{{"guid", guid}, {"base", lower_text(like->second)}, {"registryId", ref.id}, {"registryKind", ref.registry}};
    if (clear_stacks) body["clearStacks"] = true;
    return body;
}
}  // namespace

registry::json registry_entry_definition(const registry::EntryRef& ref, const registry::EntryDefinition& d,
                                         const RegistryLive& in, std::string* why) {
    auto fail = [&](const std::string& reason) -> json { *why = reason; return nullptr; };
    const EntryBackend backend = registry_entry_backend(ref.registry);
    if (backend == EntryBackend::None) return fail(ref.registry + " does not support entry add");
    if (!in.schema || !in.regmap || !in.added_guid) return fail("the entry definition backend is unavailable");
    if (ref.id.rfind(d.mod + ":", 0) != 0) return fail("an added entry belongs to its bound mod " + d.mod);
    if (d.like.empty() || d.base.rfind("game:", 0) != 0) return fail("an entry add needs like: a present Kiln entry whose clone chain ends at a game entry");
    if (!in.schema->registry(ref.registry)) return fail("unknown registry " + ref.registry);
    switch (backend) {
    case EntryBackend::Content: return content_definition(ref, d, in, why);
    case EntryBackend::GameData: return gamedata_definition(ref, d, in, why);
    case EntryBackend::Skills: return skills_definition(ref, d, in, why);
    case EntryBackend::Loot: return loot_definition(ref, d, in, why);
    case EntryBackend::Station: return station_definition(ref, d, in, why);
    case EntryBackend::DropTable: return drop_table_definition(ref, d, in, why);
    case EntryBackend::None: break;
    }
    return fail(ref.registry + " does not support entry add");
}

namespace {
void refuse_definition(RegistryLive& in, const registry::EntryRef& ref, const std::string& why) {
    const auto d = in.result.definitions.at(ref);
    registry::Refusal r{d.mod, d.source, registry::Stage::Add, d.n, ref.registry + " " + ref.id + " refused: " + why,
                        ref.registry + "|" + ref.id, ref.registry, ref.id, ""};
    for (auto& mod : in.mods) {
        if (mod.id != d.mod) continue;
        mod.refused.push_back(r);
        for (auto& batch : mod.batches) std::erase_if(batch.edits, [&](const auto& e) {
            return e.entry == registry::EntryOp::Add && e.registry == ref.registry && e.add_id == ref.id;
        });
    }
    in.pre_refused.push_back(r);
}
// What the install-wide compatibility record pins for an entry (entry_compat.h): its identity and its structural base. A loot
// entry is its item's random loot: its identity is the item's, and what it is like (where and how it drops) is no structure a
// save holds, so a mod may change it; the item's own entry pins the item's base.
json pin_body(const registry::EntryRef& ref, const json& body) {
    switch (registry_entry_backend(ref.registry)) {
    case EntryBackend::Skills: return {{"guid", body.value("guid", "")}, {"base", body.value("like", "")}};
    case EntryBackend::Loot: return {{"guid", body.value("item", "")}, {"base", body.value("item", "")}};
    default: return {{"guid", body.value("guid", "")}, {"base", body.value("base", "")}};
    }
}
std::map<registry::EntryRef, KilnOwner> entry_owners; // process-owned definitions; resources-ready thread, then store_mutex
// Every added and adopted entry's GUID (the live back-end asks whether it registered, from a world's thread).
std::mutex g_guids_mu;
struct Known {
    std::string guid;
    bool adopted = false;
};
std::map<registry::EntryRef, Known> g_known;
void remember(const registry::EntryRef& ref, const std::string& guid, bool adopted) {
    std::lock_guard lock(g_guids_mu);
    g_known[ref] = {lower_text(guid), adopted};
}
}  // namespace

void registry_entries_prepare(RegistryLive* target) {
    auto& in = *target;
    const auto base_ids = in.ids;
    const auto base_nums = in.nums;
    std::map<registry::EntryRef, registry::json> defined;
    // G13 (review-gate-g13 R9): a declared registry's entries are Kiln's (registry/declared.h): an entry another mod adds to one
    // is no game entry, defined nowhere in the game here ("<mod>:<name> does not support entry add" refused it)
    auto game_entry = [](const registry::EntryRef& ref) { return !registry::declared::is_declared_name(ref.registry); };
    for (;;) {
        in.ids = base_ids; in.nums = base_nums;
        for (const auto& [ref, definition] : in.result.definitions) {
            // an adopted entry has its front-end's identity; a declared registry's entries are Kiln's (G13)
            if (!in.added_guid || !game_entry(ref) || front_end_definition(definition)) continue;
            // a loot entry is its item's random loot: it has the item's identity (loot registry ids are item ids)
            const std::string guid = in.added_guid(ref.registry == "loot" ? "items" : ref.registry, ref.id);
            uint8_t bytes[16]{};
            if (!guid_parse(guid, bytes)) continue;
            in.ids[ref.registry + "|" + ref.id] = guid;
            in.nums[ref.registry + "|" + ref.id] = fnv1a(bytes, 16);
        }
        std::map<registry::EntryRef, std::string> failures;
        std::map<registry::EntryRef, registry::json> bodies;
        for (const auto& [ref, definition] : in.result.definitions) {
            if (!game_entry(ref)) continue;
            if (front_end_definition(definition)) continue;  // defined by its front-end, never again here
            std::string why;
            auto body = registry_entry_definition(ref, definition, in, &why);
            if (body.is_null()) failures[ref] = why;
            else if (!in.pin_definition || !in.pin_definition(ref, pin_body(ref, body), &why))
                failures[ref] = why.empty() ? "entry compatibility storage is unavailable" : why;
            else bodies[ref] = std::move(body);
        }
        if (failures.empty()) {
            for (const auto& ref : in.result.added) {
                if (!game_entry(ref)) continue;
                const auto body = bodies.find(ref);  // stage order, so a clone's like entry is queued before its dependents
                if (body == bodies.end()) continue;  // an adopted entry
                if (const auto queued = defined.find(ref); queued != defined.end() && queued->second == body->second) continue;
                std::string why;
                if (!in.define_entry || !in.define_entry(ref, body->second, &why))
                    failures[ref] = why.empty() ? "the content definition backend is unavailable" : why;
                else defined[ref] = body->second; // a refusal can remove a later field edit from an otherwise valid queued definition
            }
        }
        if (failures.empty()) {
            if (in.define_links) in.define_links(registry_skill_links(in));  // G6b: links added between game nodes, for the start's tree
            in.entry_bodies.clear();
            // Only kiln.content's own definitions keep copied effective values (placeholders, the content sync); the others'
            // values are the registry's rows on their entries.
            for (auto& [ref, body] : bodies)
                if (registry_entry_backend(ref.registry) == EntryBackend::Content) in.entry_bodies[ref] = std::move(body);
            for (const auto& ref : in.result.added)
                if (const auto it = in.ids.find(ref.registry + "|" + ref.id); it != in.ids.end() && in.result.definitions.count(ref))
                    remember(ref, it->second, front_end_definition(in.result.definitions.at(ref)));
            // Recipe construction owns these fields outside registryFields. Keep a separate stable-field baseline for
            // report()/save/sync overlays without feeding their eventual Alter/Final values back into construction.
            for (auto& [ref, body] : in.entry_bodies) if (ref.registry == "recipes") {
                const auto& values = in.result.definitions.at(ref).constructor_values;
                for (const char* field : {"inputs", "outputs", "duration", "unlock"}) {
                    const auto value = values.find(field);
                    std::string why;
                    if (value != values.end() && value->second.kind != registry::Value::None &&
                        in.regmap->mapping(ref.registry, field, &why) == registry::map::Mapping::Mapped)
                        body["registryFields"][field] = value->second.to_json();
                }
            }
            break;
        }
        for (const auto& [ref, why] : failures) refuse_definition(in, ref, why);
        in.result = registry::compose(*in.schema, in.base, in.old, in.mods);
        for (const auto& [ref, field] : in.boot_fields) in.result.fields[ref] = field;
        in.result.refused.insert(in.result.refused.begin(), in.pre_refused.begin(), in.pre_refused.end());
        for (auto it = defined.begin(); it != defined.end();) {
            if (in.result.definitions.count(it->first)) { ++it; continue; }
            if (in.forget_entry) in.forget_entry(it->first);
            it = defined.erase(it);
        }
    }
}

void registry_entries_start(RegistryLive* in) {
    if (!in->result.definitions.empty()) return registry_entries_prepare(in);
    if (in->define_links) in->define_links(registry_skill_links(*in));  // G6b's links need no added entry
}

// ---- the native back-ends ------------------------------------------------------------------------------------------
namespace {
const KilnSkillsApi* skills_api() {
    if (!g_api) return nullptr;
    const auto* s = static_cast<const KilnSkillsApi*>(g_api->service(KilnStr{KILN_SKILLS_SERVICE, sizeof(KILN_SKILLS_SERVICE) - 1}, KILN_SKILLS_VERSION));
    return s && s->header.size >= offsetof(KilnSkillsApi, definitions) + sizeof(s->definitions) ? s : nullptr;
}
std::string report_error(const std::string& report, const char* fallback) {
    const auto parsed = registry::json::parse(report, nullptr, false);
    if (parsed.is_object() && parsed.contains("error") && parsed["error"].is_string()) return parsed["error"].get<std::string>();
    if (parsed.is_object() && parsed.contains("nodes") && parsed["nodes"].is_array())
        for (const auto& n : parsed["nodes"])
            if (n.is_object() && n.value("state", "") == "error") return "kiln.skills: " + n.value("error", std::string(fallback));
    return fallback;
}
}  // namespace

registry::json registry_skills_document(const registry::json& body) {
    json node = body;
    for (const char* k : {"registryId", "registryKind", "registryDependencies", "mod"}) node.erase(k);
    return {{"mod", body.value("mod", "")}, {"cache", false}, {"nodes", json::array({std::move(node)})}};
}

bool registry_entry_define_native(const registry::EntryRef& ref, const registry::json& body, std::string* why) {
    uint32_t kind = 0;
    const EntryBackend backend = registry_entry_backend(ref.registry, &kind);
    if (backend == EntryBackend::Loot) return true;  // the item's definition carries it
    if (backend == EntryBackend::None) return *why = ref.registry + " has no entry back-end", false;
    KilnOwner owner = 0;
    {
        std::lock_guard lock(store_mutex());
        auto& o = entry_owners[ref];
        if (!o) {
            const std::string label = "registry:" + ref.registry + ":" + ref.id;
            o = g_api->owner_create(KilnStr{label.data(), label.size()});
            if (!o) return *why = "the entry definition owner could not be created", false;
            set_owner_label(o, "mod " + ref.id.substr(0, ref.id.find(':')));
        }
        owner = o;
    }
    std::string report;
    KilnResult rc = KILN_ERR_UNAVAILABLE;
    if (backend == EntryBackend::Content) {
        std::lock_guard lock(store_mutex());
        rc = nc_define(owner, kind, body.dump(), false, "registry:" + ref.id, &report);
    } else if (backend == EntryBackend::GameData) {
        rc = gd::clones_define(owner, kind, body.dump(), false, "registry:" + ref.id, &report);
        uint8_t g[16]{};
        if (rc == KILN_OK && guid_parse(body.value("guid", ""), g)) clones_registry_mark(g);
    } else if (backend == EntryBackend::DropTable) {
        return drop_table_put(assets_api(), owner, body, why);
    } else if (backend == EntryBackend::Station) {
        // what a player places: the station's own template (its workshop is the recipes' that name the station; their definitions and
        // the item's carry the rest). Not a registry entry itself: the stations registry names the station, not its placed form.
        if (!body.contains("placed") || !body["placed"].is_object()) return *why = "an added station has no placed form", false;
        rc = gd::clones_define(owner, KILN_GD_TEMPLATES, body["placed"].dump(), false, "registry:" + ref.id, &report);
    } else {
        const KilnSkillsApi* s = skills_api();
        if (!s || !s->define) return *why = "kiln.skills is not available: an added skill node has no tree to go in", false;
        const std::string text = registry_skills_document(body).dump();
        char buf[2048]{};
        size_t len = 0;
        rc = s->define(owner, KilnStr{text.data(), text.size()}, buf, sizeof buf, &len);
        report.assign(buf, std::min(len, sizeof buf));
        if (rc == KILN_OK && report_error(report, "").size()) rc = KILN_ERR_INVALID_ARGUMENT;
    }
    if (rc != KILN_OK) return *why = report_error(report, backend == EntryBackend::Content ? "content definition refused" : "the definition was refused"), false;
    return true;
}
std::map<std::string, registry::json> registry_skill_links(const RegistryLive& in) {
    std::map<std::string, json> out;
    for (const auto& [ref, fo] : in.result.fields) {
        if (ref.registry != "skills" || ref.field != "links" || !ref.id.starts_with("game:") || fo.result.kind != Value::List) continue;
        std::vector<registry::ChainRow> rows;  // the mods' registry rows, in chain order
        for (const registry::ChainRow& r : fo.chain)
            if (r.kind == registry::WriterKind::Registry && !r.stand_in && !r.mod.empty()) rows.push_back(r);
        const auto me = in.nums.find("skills|" + ref.id);
        if (rows.empty() || me == in.nums.end() || !me->second) continue;
        auto names = [](const Value& v) {
            std::set<std::string> s;
            if (v.kind == Value::List)
                for (const Value& x : v.list)
                    if (x.kind == Value::Text) s.insert(x.t);
            return s;
        };
        const std::set<std::string> base = names(fo.base);
        // review-gate-g6b: each added link is the mod of the row that put it in the value (the last one to, if one took it out
        // again), not the field's last row's: kiln.skills holds it under that mod's owner
        std::map<std::string, std::string> by;
        const registry::RegistrySpec* rs = in.schema ? in.schema->registry("skills") : nullptr;
        if (const registry::FieldSpec* spec = rs ? rs->field("links") : nullptr) {
            std::set<std::string> before = base;
            for (size_t k = 0; k < rows.size(); ++k) {
                const std::set<std::string> now = names(registry::evaluate(std::vector<registry::ChainRow>(rows.begin(), rows.begin() + static_cast<std::ptrdiff_t>(k + 1)), fo.base, *spec));
                for (const std::string& n : now)
                    if (!before.count(n)) by[n] = rows[k].mod;
                before = now;
            }
        }
        for (const Value& v : fo.result.list) {
            if (v.kind != Value::Text || base.count(v.t) || !v.t.starts_with("game:") || v.t == ref.id) continue;
            const auto other = in.nums.find("skills|" + v.t);
            if (other == in.nums.end() || !other->second) continue;
            const auto who = by.find(v.t);
            json& list = out[who != by.end() ? who->second : rows.back().mod];
            if (list.is_null()) list = json::array();
            list.push_back({{"from", hex_id(other->second)}, {"to", hex_id(me->second)}});
        }
    }
    return out;
}

void registry_skill_links_native(const std::map<std::string, registry::json>& by_mod) {
    static std::set<std::string> had;  // mods whose links kiln.skills has from this process (resources-ready thread)
    const KilnSkillsApi* s = skills_api();
    if (!s || !s->define) {
        if (!by_mod.empty()) LOGW("registry: kiln.skills is not available: %zu mod(s)' links between game skill nodes are not in the tree", by_mod.size());
        return;
    }
    auto define = [&](const std::string& mod, const json& links) {
        const registry::EntryRef ref{"skills", "links:" + mod};
        KilnOwner owner = 0;
        {
            std::lock_guard lock(store_mutex());
            auto& o = entry_owners[ref];
            if (!o) {
                const std::string label = "registry:skills:links:" + mod;
                o = g_api->owner_create(KilnStr{label.data(), label.size()});
                if (o) set_owner_label(o, "mod " + mod);
            }
            owner = o;
        }
        if (!owner) {
            LOGW("registry: %s: the owner of its skill-tree links could not be created", mod.c_str());
            return;
        }
        const std::string text = json{{"mod", mod}, {"cache", false}, {"links", links}}.dump();
        char buf[4096]{};
        size_t len = 0;
        const KilnResult rc = s->define(owner, KilnStr{text.data(), text.size()}, buf, sizeof buf, &len);
        if (rc != KILN_OK) LOGW("registry: %s: kiln.skills refused its links between game nodes: %s", mod.c_str(), std::string(buf, std::min(len, sizeof buf)).c_str());
        else if (!links.empty()) LOGI("registry: %s: %zu link(s) between game skill nodes go into the tree kiln.skills builds", mod.c_str(), links.size());
    };
    for (const std::string& mod : had)
        if (!by_mod.count(mod)) define(mod, json::array());
    had.clear();
    for (const auto& [mod, links] : by_mod) define(mod, links), had.insert(mod);
}

// ---- drops (kiln#198): a mod's own drop table, served by kiln.assets ---------------------------------------------------------
namespace {
bool drop_assets_ok(const KilnAssetsApi* a) {
    return a && a->header.size >= offsetof(KilnAssetsApi, resource_is_new) + sizeof(void*) && a->resource_put && a->resource_read &&
           a->resource_remove && a->resource_is_new;
}
std::mutex g_drop_mu;
std::map<std::string, std::vector<uint8_t>> g_drop_put;  // GUID -> the bytes put for it in this process (g_drop_mu)
std::map<KilnOwner, std::string> g_drop_owner;           // the entry owner -> the GUID it put (g_drop_mu)
}  // namespace

bool drop_table_put(const KilnAssetsApi* a, KilnOwner owner, const registry::json& body, std::string* why) {
    if (!drop_assets_ok(a)) return *why = "kiln.assets cannot serve a new resource on this build: an added drop table has nowhere to live", false;
    const std::string guid = lower_text(body.value("guid", "")), base = lower_text(body.value("base", ""));
    KilnAssetKey from{}, to{};
    if (!guid_parse(base, from.guid) || !guid_parse(guid, to.guid)) return *why = "an added drop table names its own and its like table's GUIDs", false;
    from.type = to.type = kDropTableResourceType;
    size_t len = 0;
    KilnResult rc = a->resource_read(&from, nullptr, 0, &len);
    if ((rc != KILN_OK && rc != KILN_ERR_BUFFER_TOO_SMALL) || len < 36 || len > (1u << 20))
        return *why = "like " + base + " is no drop table the game has (" + (rc == KILN_ERR_NOT_FOUND ? std::string("not found") : "not readable") + ")", false;
    std::vector<uint8_t> bytes(len);
    size_t got = 0;
    if (a->resource_read(&from, bytes.data(), bytes.size(), &got) != KILN_OK || got != len)
        return *why = "like " + base + ": its table could not be read", false;
    if (body.value("clearStacks", false)) {
        // An added table whose GameStart edits clear or replace entries starts with no copied vanilla stacks in memory;
        // preserving isSelector keeps the table's walk mode without carrying phantom entries into immediate_loot_action.
        const uint32_t res_size = g_registry_type_size("keen::ecs::DefaultInventoryResource");
        const int64_t root_off = g_registry_field_offset("keen::ecs::DefaultInventoryResource", "rootGroup");
        const int64_t sel_off = g_registry_field_offset("keen::ecs::DefaultInventoryGroupResource", "isSelector");
        if (!res_size || root_off < 0 || sel_off < 0 ||
            static_cast<uint64_t>(root_off) + static_cast<uint64_t>(sel_off) >= res_size ||
            static_cast<uint64_t>(root_off) + static_cast<uint64_t>(sel_off) >= bytes.size()) {
            return *why = "like " + base + ": DefaultInventoryResource reflection is missing on this build", false;
        }
        const uint8_t is_sel = bytes[static_cast<size_t>(root_off + sel_off)];
        bytes.assign(res_size, 0);
        bytes[static_cast<size_t>(root_off + sel_off)] = is_sel;
    }
    {
        std::lock_guard lock(g_drop_mu);
        if (const auto it = g_drop_put.find(guid); it != g_drop_put.end() && it->second == bytes) {
            g_drop_owner[owner] = guid;
            return true;  // served as it is (a later start of the process): the game may hold the copy, so it is not put again
        }
    }
    rc = a->resource_put(owner, &to, bytes.data(), bytes.size(), KILN_ASSET_PUT_NEW);
    if (rc != KILN_OK) return *why = "kiln.assets refused the table (" + std::to_string(static_cast<int>(rc)) + ")", false;
    std::lock_guard lock(g_drop_mu);
    g_drop_put[guid] = std::move(bytes);
    g_drop_owner[owner] = guid;
    return true;
}

bool drop_table_served(const KilnAssetsApi* a, const std::string& guid, std::string* why) {
    KilnAssetKey key{};
    if (!guid_parse(guid, key.guid)) return *why = "the entry has no definition GUID", false;
    key.type = kDropTableResourceType;
    if (!drop_assets_ok(a)) return *why = "kiln.assets is not available", false;
    if (a->resource_is_new(&key) != 1) return *why = "kiln.assets does not serve the table (a GUID the game has, or not put)", false;
    return true;
}

bool drop_table_listed(const KilnAssetsApi* a, const KilnAssetKey& key) {
    return key.type != kDropTableResourceType || !drop_assets_ok(a) || a->resource_is_new(&key) != 1;
}

// The entry is not added in this start: what its owner put comes off (kiln.assets keeps a key it served known as new). A table
// the game loaded keeps its copy until the world ends, as a removed override does.
void drop_table_take_back(const KilnAssetsApi* a, KilnOwner owner) {
    std::string guid;
    {
        std::lock_guard lock(g_drop_mu);
        const auto it = g_drop_owner.find(owner);
        if (it == g_drop_owner.end()) return;
        guid = it->second;
        g_drop_owner.erase(it);
        g_drop_put.erase(guid);
    }
    KilnAssetKey key{};
    if (!drop_assets_ok(a) || !guid_parse(guid, key.guid)) return;
    key.type = kDropTableResourceType;
    a->resource_remove(owner, &key);
}

void registry_entry_forget_native(const registry::EntryRef& ref) {
    uint32_t kind = 0;
    const EntryBackend backend = registry_entry_backend(ref.registry, &kind);
    KilnOwner owner = 0;
    {
        std::lock_guard lock(store_mutex());
        const auto it = entry_owners.find(ref);
        if (it == entry_owners.end()) return;
        owner = it->second;
        if (backend == EntryBackend::Content) nc_forget_unbound(owner);
    }
    if (backend == EntryBackend::GameData || backend == EntryBackend::Station) gd::clones_forget_unbound(owner);
    else if (backend == EntryBackend::DropTable) drop_table_take_back(assets_api(), owner);
    else if (backend == EntryBackend::Skills)
        if (const KilnSkillsApi* s = skills_api(); s && s->undefine_owner) s->undefine_owner(owner);
}

bool registry_entry_registered_native(const registry::EntryRef& ref, std::string* why) {
    uint32_t kind = 0;
    const EntryBackend backend = registry_entry_backend(ref.registry, &kind);
    Known known;
    {
        std::lock_guard lock(g_guids_mu);
        if (const auto it = g_known.find(ref); it != g_known.end()) known = it->second;
    }
    switch (backend) {
    case EntryBackend::Content:
        if (known.adopted) return nc_registered_guid(kind, known.guid, why);
        return nc_registry_registered(kind, ref.id, why);
    case EntryBackend::GameData: {
        uint8_t g[16]{};
        if (!guid_parse(known.guid, g)) return *why = "the entry has no definition GUID", false;
        std::string problem;
        const std::string state = clones_state(g, &problem);
        if (state == "registered" || state == "restored") return true;
        return *why = state.empty() ? "kiln.gamedata has no definition of it" : "kiln.gamedata: " + state + (problem.empty() ? "" : ": " + problem), false;
    }
    case EntryBackend::Skills: {
        const KilnSkillsApi* s = skills_api();
        if (!s || !s->definitions) return *why = "kiln.skills is not available", false;
        std::vector<char> buf(1 << 20);
        size_t len = 0;
        if (s->definitions(buf.data(), buf.size(), &len) != KILN_OK) return true;  // no answer: the tree's own log says
        const auto list = registry::json::parse(std::string(buf.data(), std::min(len, buf.size())), nullptr, false);
        if (list.is_array())
            for (const auto& d : list)
                if (d.is_object() && lower_text(d.value("guid", "")) == known.guid) {
                    const std::string state = d.value("state", "");
                    if (state == "error" || state == "orphaned") return *why = "kiln.skills: " + d.value("error", state), false;
                    return true;
                }
        return *why = "kiln.skills has no definition of it", false;
    }
    case EntryBackend::DropTable: return drop_table_served(assets_api(), known.guid, why);
    default:
        if (known.adopted && ref.registry == "storage") {
            uint8_t g[16]{};
            if (!guid_parse(known.guid, g)) return *why = "the entry has no definition GUID", false;
            std::string problem;
            const std::string state = clones_state(g, &problem);
            if (state == "registered" || state == "restored") return true;
            return *why = state.empty() ? "kiln.gamedata has no definition of it" : "kiln.gamedata: " + state + (problem.empty() ? "" : ": " + problem), false;
        }
        return true;  // loot, stations: their item's and recipes' registration is theirs
    }
}
void registry_entry_record_native(const registry::EntryRef& ref, const registry::json& fields) {
    uint32_t kind = 0;
    if (registry_entry_backend(ref.registry, &kind) == EntryBackend::Content) nc_registry_record(kind, ref.id, fields.dump());
}

// ---- older front-ends' definitions as registry entries ---------------------------------------------------------------
std::string front_end_id(const std::string& mod, const std::string& name) {
    std::string n = lower_text(name);
    const std::string m = lower_text(mod);
    if (n.starts_with(m + ".") || n.starts_with(m + ":")) n = n.substr(m.size() + 1);
    for (char& c : n)
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-')) c = '_';
    if (m.empty() || n.empty() || m.size() + 1 + n.size() > 200) return {};
    return m + ":" + n;
}

size_t registry_entries_adopt(RegistryLive* target, const std::vector<FrontEndEntry>& defs, std::vector<std::string>* notes) {
    return registry_entries_adopt(target, defs, notes, nullptr);
}

size_t registry_entries_adopt(RegistryLive* target, const std::vector<FrontEndEntry>& defs, std::vector<std::string>* notes, AdoptStats* stats) {
    if (stats) *stats = {};
    auto& in = *target;
    if (!in.schema || defs.empty()) return 0;

    struct Group {
        std::string mod, what;
        std::vector<registry::Edit> edits;
    };
    std::map<std::pair<std::string, std::string>, Group> groups;
    std::vector<registry::EntryRef> new_entries;
    size_t count = 0;
    in.adopt_unresolved = 0;
    {
        struct SvHash {
            using is_transparent = void;
            size_t operator()(std::string_view s) const noexcept { return std::hash<std::string_view>{}(s); }
        };
        struct SvEq {
            using is_transparent = void;
            bool operator()(std::string_view a, std::string_view b) const noexcept { return a == b; }
        };
        struct Names {
            std::unordered_map<std::string_view, std::string_view, SvHash, SvEq> by_guid;
            std::unordered_map<uint32_t, std::string_view> by_num;
            std::unordered_set<std::string_view, SvHash, SvEq> ids;
            std::unordered_set<std::string_view, SvHash, SvEq> base_ids;
            bool need_num = false;
        };
        std::deque<std::string> owned_strings;
        auto own = [&](std::string s) -> std::string_view {
            owned_strings.push_back(std::move(s));
            return owned_strings.back();
        };

        auto regs_for = [](const FrontEndEntry& def, const char* out[3]) -> size_t {
            if (!def.gamedata) {
                out[0] = def.section == KILN_CONTENT_ITEMS ? "items" : "recipes";
                return 1;
            }
            if (def.section == KILN_GD_TEMPLATES) {
                out[0] = "creatures", out[1] = "impacts", out[2] = "storage";
                return 3;
            }
            if (def.section == KILN_GD_BUFFS) { out[0] = "buffs"; return 1; }
            if (def.section == KILN_GD_PERKS) { out[0] = "perks"; return 1; }
            if (def.section == KILN_GD_SEQUENCES) { out[0] = "abilities"; return 1; }
            return 0;
        };

        // Only index the registries that `defs` can actually touch (at most 8, skipping loot/drops/randomLoot/skills/lore/...).
        // All views point into immutable base/definitions, node-based std::map in.ids/in.nums, or owned_strings, and die before compose_adopt.
        std::unordered_map<std::string, Names, SvHash, SvEq> names;
        {
            const char* regs[3];
            for (const FrontEndEntry& def : defs) {
                const bool hex_base = def.base.size() > 2 && def.base[0] == '0' && (def.base[1] == 'x' || def.base[1] == 'X');
                const size_t nr = regs_for(def, regs);
                for (size_t i = 0; i < nr; ++i)
                    if (in.schema->registry(regs[i])) {
                        auto& n = names[regs[i]];
                        if (hex_base) n.need_num = true;
                    }
            }
        }
        for (auto& [reg, n] : names) {
            const std::string prefix = reg + "|";
            const size_t plen = prefix.size();
            if (const auto br = in.base.registries.find(reg); br != in.base.registries.end()) {
                const size_t reserve = br->second.size() * 2 + 16;
                n.ids.reserve(reserve);
                n.by_guid.reserve(reserve);
                n.base_ids.reserve(reserve);
                if (n.need_num) n.by_num.reserve(reserve);
                for (const auto& e : br->second) {
                    n.ids.insert(e.id);
                    n.base_ids.insert(e.id);
                }
            }
            for (auto it = in.ids.lower_bound(prefix); it != in.ids.end() && it->first.compare(0, plen, prefix) == 0; ++it) {
                const std::string_view id(it->first.data() + plen, it->first.size() - plen);
                n.ids.insert(id);
                if (!it->second.empty()) {
                    const bool has_upper = std::any_of(it->second.begin(), it->second.end(), [](char c) { return c >= 'A' && c <= 'Z'; });
                    const std::string_view gv = has_upper ? own(lower_text(it->second)) : std::string_view(it->second);
                    n.by_guid.emplace(gv, id);
                }
            }
            for (auto it = in.nums.lower_bound(prefix); it != in.nums.end() && it->first.compare(0, plen, prefix) == 0; ++it) {
                const std::string_view id(it->first.data() + plen, it->first.size() - plen);
                n.ids.insert(id);
                if (n.need_num && it->second) n.by_num.emplace(it->second, id);
            }
            for (auto it = in.result.definitions.lower_bound(registry::EntryRef{reg, ""});
                 it != in.result.definitions.end() && it->first.registry == reg; ++it) {
                n.ids.insert(it->first.id);
            }
        }
        auto in_base = [&](const Names& n, std::string_view id) { return n.base_ids.contains(id); };
        auto like_of = [&](const Names& n, const std::string& base) -> std::string_view {
            if (base.empty()) return {};
            if (base.size() == 36) {
                const bool has_upper = std::any_of(base.begin(), base.end(), [](char c) { return c >= 'A' && c <= 'Z'; });
                if (has_upper) {
                    const std::string lc = lower_text(base);
                    const auto it = n.by_guid.find(lc);
                    return it == n.by_guid.end() ? std::string_view() : it->second;
                }
                const auto it = n.by_guid.find(base);
                return it == n.by_guid.end() ? std::string_view() : it->second;
            }
            if (base.size() > 2 && base[0] == '0' && (base[1] == 'x' || base[1] == 'X')) {
                const auto it = n.by_num.find(static_cast<uint32_t>(std::strtoul(base.c_str() + 2, nullptr, 16)));
                return it == n.by_num.end() ? std::string_view() : it->second;
            }
            const std::string id = "game:" + lower_text(base);
            const auto it = n.ids.find(id);
            return it == n.ids.end() ? std::string_view() : *it;
        };
        // join-steps-3336: a world adopts once, after its data packs, where it did before them and again after them. The ids and the bases
        // found stay those of the two: the definitions of code first (of two that want one id the code's gets it), then all of them once more
        // (one whose base is defined after it finds it now).
        std::vector<const FrontEndEntry*> order;
        order.reserve(defs.size() * 2);
        for (const FrontEndEntry& def : defs)
            if (def.what.rfind(kPackFrontEnd, 0) != 0) order.push_back(&def);
        if (order.size() < defs.size())
            for (const FrontEndEntry& def : defs) order.push_back(&def);
        for (const FrontEndEntry* one : order) {
            const FrontEndEntry& def = *one;
            const char* regs[3];
            const size_t nr = regs_for(def, regs);
            std::string invalid;
            if (def.mod.empty() || !registry::mod_id_ok(def.mod, &invalid)) continue;
            uint8_t g[16]{};
            if (!guid_parse(def.guid, g)) continue;
            // a partial base (a data-only start) may name none of a registry's entries: its base is unknown here, not missing
            bool named_by_one = false, unknown_here = false;
            for (size_t ri = 0; ri < nr; ++ri) {
                const auto nit = names.find(regs[ri]);
                if (nit == names.end()) continue;
                named_by_one = named_by_one || !like_of(nit->second, def.base).empty();
                unknown_here = unknown_here || nit->second.ids.empty() || !in.base.registries.count(regs[ri]);
            }
            if (in.partial_base && !named_by_one && unknown_here) {
                ++in.adopt_unresolved;
                continue;
            }
            const std::string guid_lc = lower_text(def.guid);
            const uint32_t guid_num = fnv1a(g, 16);
            for (size_t ri = 0; ri < nr; ++ri) {
                const auto nit = names.find(regs[ri]);
                if (nit == names.end()) continue;
                const std::string reg = regs[ri];
                Names& n = nit->second;
                const std::string_view like = like_of(n, def.base);
                // a template is an entry of the registries its base is one of (a creature's clone is a creature, a projectile's an impact)
                if (like.empty()) {
                    if (nr == 1 && notes)
                        notes->push_back(reg + ": " + def.what + " " + def.name + " of " + def.mod + " is no registry entry: its base " + def.base +
                                         " is no " + reg + " entry on this build");
                    continue;
                }
                if (n.by_guid.contains(guid_lc)) continue;  // already an entry (one the registry added)
                std::string id = front_end_id(def.mod, def.name);
                if (!id.empty() && n.ids.contains(id)) id += "-" + guid_lc.substr(0, 8);
                if (id.empty() || n.ids.contains(id)) {
                    if (notes) notes->push_back(reg + ": " + def.what + " " + def.name + " of " + def.mod + " has no free Kiln id; it is no registry entry");
                    continue;
                }
                registry::Edit e;
                e.registry = reg;
                e.entry = registry::EntryOp::Add;
                e.add_id = id;
                // the like entry where the base model holds it (a data-only start's base may hold only what its edits change)
                if (in_base(n, like)) e.like = std::string(like);
                auto& group = groups[{def.mod, def.what}];
                group.mod = def.mod, group.what = def.what;
                e.n = static_cast<uint32_t>(group.edits.size());
                group.edits.push_back(std::move(e));
                const auto [id_it, _ins] = in.ids.insert_or_assign(reg + "|" + id, guid_lc);
                const std::string_view id_v(id_it->first.data() + reg.size() + 1, id.size());
                const std::string_view guid_v(id_it->second);
                n.ids.insert(id_v);
                n.by_guid.emplace(guid_v, id_v);
                in.nums[reg + "|" + id] = guid_num;
                if (n.need_num) n.by_num.emplace(guid_num, id_v);
                new_entries.push_back({reg, id});
                ++count;
            }
        }
    }
    if (!count) return 0;
    for (auto& [key, group] : groups) {
        registry::Batch b;
        b.mod = group.mod;
        b.source = std::string(kFrontEndSource) + group.what;
        b.stage = registry::Stage::Add;
        b.edits = std::move(group.edits);
        auto mod = std::find_if(in.mods.begin(), in.mods.end(), [&](const registry::ModInput& m) { return m.id == group.mod; });
        if (mod == in.mods.end()) {
            registry::ModInput m;
            m.id = group.mod;
            in.mods.push_back(std::move(m));
            mod = std::prev(in.mods.end());
        }
        mod->batches.insert(mod->batches.begin(), std::move(b));  // adds run first in load order whatever the batch
    }

    auto refusal_eq = [](const registry::Refusal& a, const registry::Refusal& b) {
        return a.mod == b.mod && a.source == b.source && a.stage == b.stage && a.n == b.n && a.reason == b.reason &&
               a.entry == b.entry && a.registry == b.registry && a.id == b.id && a.field == b.field && a.raw == b.raw;
    };
    auto is_adopted_restart_refusal = [](const registry::Refusal& r) {
        return r.stage == registry::Stage::Alter && r.reason.starts_with("RestartRequired: ") &&
               r.reason.ends_with(" defines after the start wrote its restart fields; this edit was not applied");
    };

    std::string fallback_reason;
    bool can_incremental = true;
    bool pre_already_present = false;
    if (in.adopt_recompose) {
        can_incremental = false;
        fallback_reason = "stage changed by reload or world exclusions";
    } else if (!in.pre_refused.empty()) {
        if (in.result.refused.size() >= in.pre_refused.size() &&
            std::equal(in.pre_refused.begin(), in.pre_refused.end(), in.result.refused.begin(), refusal_eq)) {
            pre_already_present = true;
            // A failed boot or text write can have erased a composed field. Its refusal may be
            // the only row, indistinguishable from a stage prefix by position alone.
            for (const auto& pr : in.pre_refused)
                if (std::any_of(in.mods.begin(), in.mods.end(), [&](const auto& m) { return m.id == pr.mod; })) {
                    can_incremental = false;
                    fallback_reason = "outside refusal for a composing mod";
                    break;
                }
        } else {
            for (const auto& pr : in.pre_refused)
                if (std::any_of(in.result.refused.begin(), in.result.refused.end(), [&](const auto& r) { return refusal_eq(r, pr); })) {
                    can_incremental = false;
                    fallback_reason = "pre_refused split in result";
                    break;
                }
        }
    }
    if (can_incremental) {
        for (const auto& [ref, _] : in.boot_fields) {
            const auto def = in.result.definitions.find({ref.registry, ref.id});
            if (def != in.result.definitions.end() && front_end_definition(def->second)) {
                can_incremental = false;
                fallback_reason = "boot_fields targets adopted entry";
                break;
            }
        }
    }

    const size_t compose_ref_begin = pre_already_present ? in.pre_refused.size() : 0;
    size_t compose_ref_end = in.result.refused.size();
    while (compose_ref_end > compose_ref_begin && is_adopted_restart_refusal(in.result.refused[compose_ref_end - 1])) --compose_ref_end;
    const size_t prior_restart_tail = in.result.refused.size() - compose_ref_end;

    std::vector<registry::FieldRef> newly_touched_fields;
    if (can_incremental &&
        registry::compose_adopt(*in.schema, in.base, in.old, in.mods, new_entries, &in.result, compose_ref_begin, compose_ref_end,
                                &newly_touched_fields, &fallback_reason)) {
        if (stats) stats->incremental = true;
        if (!in.pre_refused.empty() && !pre_already_present)
            in.result.refused.insert(in.result.refused.begin(), in.pre_refused.begin(), in.pre_refused.end());
        for (const auto& [ref, field] : in.boot_fields) in.result.fields[ref] = field;

        // Check restart fields on the newly composed fields (plus any boot_fields targeting a newly adopted entry).
        std::vector<registry::FieldRef> check_fields = std::move(newly_touched_fields);
        for (const auto& [ref, _] : in.boot_fields) {
            const auto def = in.result.definitions.find({ref.registry, ref.id});
            if (def != in.result.definitions.end() && front_end_definition(def->second)) check_fields.push_back(ref);
        }
        std::sort(check_fields.begin(), check_fields.end());
        check_fields.erase(std::unique(check_fields.begin(), check_fields.end()), check_fields.end());

        std::vector<registry::Refusal> new_restart;
        for (const registry::FieldRef& fr : check_fields) {
            const auto it = in.result.fields.find(fr);
            if (it == in.result.fields.end()) continue;
            const auto def = in.result.definitions.find({fr.registry, fr.id});
            const auto* rs = in.schema->registry(fr.registry);
            const auto* f = rs ? rs->field(fr.field) : nullptr;
            if (def == in.result.definitions.end() || !front_end_definition(def->second) || !f || f->applies != registry::Applies::Restart) continue;
            for (const auto& row : it->second.chain) {
                if (row.mod.empty()) continue;
                registry::Refusal r;
                r.mod = row.mod, r.source = row.source, r.stage = registry::Stage::Alter, r.registry = fr.registry, r.id = fr.id;
                r.field = fr.field;
                r.reason = "RestartRequired: " + fr.text() + " is a restart field of an entry " +
                           def->second.source.substr(sizeof(kFrontEndSource) - 1) +
                           " defines after the start wrote its restart fields; this edit was not applied";
                new_restart.push_back(std::move(r));
            }
            in.result.fields.erase(it);
        }
        if (!new_restart.empty()) {
            if (prior_restart_tail == 0) {
                in.result.refused.insert(in.result.refused.end(), std::make_move_iterator(new_restart.begin()),
                                         std::make_move_iterator(new_restart.end()));
            } else {
                const size_t tail_start = in.result.refused.size() - prior_restart_tail;
                std::vector<registry::Refusal> tail(std::make_move_iterator(in.result.refused.begin() + static_cast<std::ptrdiff_t>(tail_start)),
                                                    std::make_move_iterator(in.result.refused.end()));
                in.result.refused.resize(tail_start);
                tail.insert(tail.end(), std::make_move_iterator(new_restart.begin()), std::make_move_iterator(new_restart.end()));
                std::stable_sort(tail.begin(), tail.end(), [](const registry::Refusal& a, const registry::Refusal& b) {
                    return registry::FieldRef{a.registry, a.id, a.field} < registry::FieldRef{b.registry, b.id, b.field};
                });
                in.result.refused.insert(in.result.refused.end(), std::make_move_iterator(tail.begin()), std::make_move_iterator(tail.end()));
            }
        }
        return count;
    }

    if (stats) {
        stats->full_fallback = true;
        stats->fallback_reason = fallback_reason;
    }
    in.result = registry::compose(*in.schema, in.base, in.old, in.mods);
    if (!in.partial_base) in.adopt_recompose = false;
    for (const auto& [ref, field] : in.boot_fields) in.result.fields[ref] = field;
    in.result.refused.insert(in.result.refused.begin(), in.pre_refused.begin(), in.pre_refused.end());
    // An adopted entry is defined after this start's restart fields were written (its front-end defines it then): an edit of one
    // of its restart fields is refused for the start, not reported as applied.
    for (auto it = in.result.fields.begin(); it != in.result.fields.end();) {
        const auto def = in.result.definitions.find({it->first.registry, it->first.id});
        const auto* rs = in.schema->registry(it->first.registry);
        const auto* f = rs ? rs->field(it->first.field) : nullptr;
        if (def == in.result.definitions.end() || !front_end_definition(def->second) || !f || f->applies != registry::Applies::Restart) {
            ++it;
            continue;
        }
        for (const auto& row : it->second.chain) {
            if (row.mod.empty()) continue;
            registry::Refusal r;
            r.mod = row.mod, r.source = row.source, r.stage = registry::Stage::Alter, r.registry = it->first.registry, r.id = it->first.id;
            r.field = it->first.field;
            r.reason = "RestartRequired: " + it->first.text() + " is a restart field of an entry " + def->second.source.substr(sizeof(kFrontEndSource) - 1) +
                       " defines after the start wrote its restart fields; this edit was not applied";
            in.result.refused.push_back(std::move(r));
        }
        it = in.result.fields.erase(it);
    }
    return count;
}

namespace {
std::atomic<size_t> g_adopt_fallbacks{0};
}  // namespace

// A world's begin (RegistryLive::adopt): every older front-end's definition of this process adopted, its clone found by
// the live back-end, the count and what was left out in kiln.log.
size_t registry_entries_adopt_native(RegistryLive* in) {
    const auto t0 = std::chrono::steady_clock::now();
    std::vector<FrontEndEntry> defs = clones_front_end_entries();
    std::vector<FrontEndEntry> content = nc_front_end_entries();
    defs.insert(defs.end(), std::make_move_iterator(content.begin()), std::make_move_iterator(content.end()));
    std::vector<std::string> notes;
    AdoptStats stats;
    const size_t n = registry_entries_adopt(in, defs, &notes, &stats);
    std::vector<std::array<uint8_t, 16>> to_mark;
    {
        std::lock_guard lock(g_guids_mu);
        for (const auto& [ref, d] : in->result.definitions) {
            if (!front_end_definition(d)) continue;
            const auto guid = in->ids.find(ref.registry + "|" + ref.id);
            if (guid == in->ids.end()) continue;
            g_known[ref] = {lower_text(guid->second), true};
            if (registry_entry_backend(ref.registry) == EntryBackend::GameData || ref.registry == "storage") {
                std::array<uint8_t, 16> g{};
                if (guid_parse(guid->second, g.data())) to_mark.push_back(g);
            }
        }
    }
    for (const auto& g : to_mark) clones_registry_mark(g.data());
    for (const std::string& note : notes) LOGI("registry: %s", note.c_str());
    const double ms = std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    if (n) {
        const size_t fallbacks = stats.full_fallback ? g_adopt_fallbacks.fetch_add(1) + 1 : g_adopt_fallbacks.load();
        if (stats.full_fallback)
            LOGI("registry: %zu entr%s made by older front-ends (NewContent.Register, kiln.gamedata define, packs' add lists, blocks) are registry entries of their mods (%zu definitions looked at, %.1f ms full compose: %s, %zu full-compose fallback(s))",
                 n, n == 1 ? "y" : "ies", defs.size(), ms, stats.fallback_reason.c_str(), fallbacks);
        else
            LOGI("registry: %zu entr%s made by older front-ends (NewContent.Register, kiln.gamedata define, packs' add lists, blocks) are registry entries of their mods (%zu definitions looked at, %.1f ms incremental, %zu full-compose fallback(s))",
                 n, n == 1 ? "y" : "ies", defs.size(), ms, fallbacks);
    }
    return n;
}
}  // namespace kc
