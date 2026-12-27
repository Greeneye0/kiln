// SPDX-License-Identifier: MIT
// kiln.content, the Gate (lane G4): a generation-1 data pack as its mod's registry edits (pack_lowering.h).
#include "pack_lowering.h"

#include <algorithm>
#include <cstdint>
#include <cctype>
#include <cstdio>
#include <cstdlib>

#include "gear.h"

namespace kc::packlow {

namespace {

using json = nlohmann::json;

std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

const char* const kOpKeys[] = {"set", "mul", "add", "min", "max", "raiseOnly", "lowerOnly", "base"};
bool op_key(const std::string& k) {
    return std::any_of(std::begin(kOpKeys), std::end(kOpKeys), [&](const char* o) { return k == o; });
}

bool hex_text(const std::string& s) {
    return s.size() > 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X') &&
           std::all_of(s.begin() + 2, s.end(), [](char c) { return std::isxdigit(static_cast<unsigned char>(c)) != 0; });
}
bool guid_text(const std::string& s) {
    if (s.size() != 36) return false;
    for (size_t i = 0; i < s.size(); ++i) {
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (s[i] != '-') return false;
        } else if (!std::isxdigit(static_cast<unsigned char>(s[i]))) {
            return false;
        }
    }
    return true;
}

// A member path the Advanced tier takes: names [A-Za-z_][A-Za-z0-9_]*, indices [n], joined by '.' (ir.h raw_key; no "*").
bool raw_path(const std::string& p) {
    if (p.empty() || p.size() > 512) return false;
    size_t i = 0;
    for (;;) {
        if (i >= p.size() || !(std::isalpha(static_cast<unsigned char>(p[i])) || p[i] == '_')) return false;
        while (i < p.size() && (std::isalnum(static_cast<unsigned char>(p[i])) || p[i] == '_')) ++i;
        while (i < p.size() && p[i] == '[') {
            const size_t close = p.find(']', i);
            if (close == std::string::npos || close == i + 1 || close - i - 1 > 9) return false;
            for (size_t k = i + 1; k < close; ++k)
                if (!std::isdigit(static_cast<unsigned char>(p[k]))) return false;
            i = close + 1;
        }
        if (i == p.size()) return true;
        if (p[i] != '.') return false;
        ++i;
    }
}

// A pack selector a registry edit's select.id names the same way: a debug name or a glob of them (the stage reads a name without
// ':' as "game:<lower case>", D3), a Kiln id. Not the game's number, not characters a Kiln id cannot have.
bool selector_ok(const std::string& sel, std::string* why) {
    if (sel.empty()) return *why = "an empty selector", false;
    if (hex_text(sel) || std::all_of(sel.begin(), sel.end(), [](char c) { return c >= '0' && c <= '9'; }))
        return *why = "it names the entry by the game's number; a registry edit names it by its Kiln id or debug name", false;
    for (char c : sel)
        if (!(std::isalnum(static_cast<unsigned char>(c)) || c == '_' || c == '.' || c == '-' || c == '*' || c == '?' || c == ':' || c == '~'))
            return *why = "the selector has a character a Kiln id does not have", false;
    return true;
}

// A plain value or an op of a pack as a raw op (ir.cpp raw_op_shape). false + *why: it has no such form.
bool scalar_value(const ojson& v, json* out, std::string* why) {
    if (v.is_boolean()) return *out = v.get<bool>(), true;
    if (v.is_number_integer()) return *out = v.is_number_unsigned() ? json(v.get<uint64_t>()) : json(v.get<int64_t>()), true;
    if (v.is_number()) return *out = v.get<double>(), true;
    if (v.is_string()) {
        const std::string s = v.get<std::string>();
        if (s.rfind("item:", 0) == 0 || guid_text(s) || lower(s) == "none")
            return *why = "a reference (\"item:<name>\", a GUID, \"none\"): references are not registry raw paths", false;
        if (hex_text(s)) return *out = static_cast<int64_t>(std::strtoull(s.c_str() + 2, nullptr, 16)), true;
        return *out = s, true;
    }
    if (v.is_array()) return *why = "a list (flag names, values): a registry raw path takes one value", false;
    return *why = "not a value", false;
}
bool pack_op(const ojson& v, json* out, std::string* why) {
    if (!v.is_object()) return scalar_value(v, out, why);
    if (v.contains("reset")) return *why = "\"reset\" takes the old path's layer off; a registry edit is removed with its mod", false;
    for (const auto& [k, x] : v.items())
        if (!op_key(k)) return *why = "an object that is not an op ({\"set\" | \"mul\" | \"add\" | \"min\" | \"max\" | \"raiseOnly\" | \"lowerOnly\"})", false;
    if (v.contains("set")) {  // the pack reads "set" alone and ignores the rest (packs.cpp parse_value)
        json s;
        if (!scalar_value(v["set"], &s, why)) return false;
        return *out = json{{"set", s}}, true;
    }
    json o = json::object();
    for (const char* k : {"mul", "add", "min", "max"})
        if (v.contains(k)) {
            if (!v[k].is_number()) return *why = std::string("\"") + k + "\" must be a number", false;
            o[k] = v[k].get<double>();
        }
    for (const char* k : {"raiseOnly", "lowerOnly"})
        if (v.contains(k)) {
            if (!v[k].is_boolean()) return *why = std::string("\"") + k + "\" must be true or false", false;
            if (v[k].get<bool>()) o[k] = true;
        }
    if (v.contains("base")) o["base"] = json::parse(v["base"].dump());  // the IR checks it ("base": "game", a Kiln field's op only)
    return *out = std::move(o), true;
}

// The keys of an items rule that are references (refs.cpp is_kitbash_key's names; a reference field's value is caught by
// its string, scalar_value).
bool reference_key(const std::string& k) {
    static const char* const keys[] = {"icon", "perks", "refs", "visualModels", "model", "visual", "placed", "template"};
    return std::any_of(std::begin(keys), std::end(keys), [&](const char* x) { return k == x; });
}

struct Section {
    const char* name;      // the pack's
    const char* registry;  // the registry its rules are edits of
    bool raw = true;       // its member paths are raw paths (gear: typed keys)
};
constexpr Section kSections[] = {
    {"items", "items"}, {"gear", "items", false}, {"recipes", "recipes"}, {"loot", "loot"},
    {"itemdata", "items"}, {"perks", "perks"}, {"arsenals", "arsenals"},
};
// sections kept whole, and why (they pass to the old path)
struct Kept {
    const char* name;
    const char* why;
};
constexpr Kept kKeptSections[] = {
    {"drops", "the drops registry names its tables by Kiln ids made from the templates that use them, not by a table's GUID or "
              "name: edit drops in the pack's \"registry\" section (entries[*].count.min, entries[*].chance, ...)"},
    {"templates", "no registry holds templates: a new template is the registry's add with \"like\" (Registry add), an existing "
                  "template's member the Advanced tier's raw entry"},
    {"sequences", "no registry holds sequences: a new one is the registry's add with \"like\" (Registry add), an existing one's "
                  "member the Advanced tier's raw entry"},
};
// review of G4: sections whose registry takes no raw path; a member a Kiln field maps one to one (FieldOf) is that field's edit,
// an entry named by its 0x id is game:<prefix><8 hex digits> (the regmap's "unnamed": buffs and skill nodes have no names)
struct FieldSection {
    const char* name;
    const char* registry;
    const char* prefix;
};
constexpr FieldSection kFieldSections[] = {{"buffs", "buffs", "buff_"}, {"skills", "skills", "skill_"}};

// A buff's or skill node's selector as a registry edit's select.id: "0x<hex>" or a decimal id is game:<prefix><8 hex digits>; a
// name or a glob of them ("buff_cdbe9c80", "*") as written (the stage reads it as game:<lower case>). false + *why: it stays
// ("item:<ability>", the node that unlocks an ability item: a registry edit selects the node by its Kiln id).
bool field_selector(const FieldSection& sec, const std::string& sel, std::string* id, std::string* why) {
    uint64_t n = 0;
    bool number = false;
    if (hex_text(sel) && sel.size() <= 10) n = std::strtoull(sel.c_str() + 2, nullptr, 16), number = true;
    else if (!sel.empty() && sel.size() <= 10 && std::all_of(sel.begin(), sel.end(), [](char c) { return c >= '0' && c <= '9'; }))
        n = std::strtoull(sel.c_str(), nullptr, 10), number = n <= 0xffffffffull;
    if (number) {
        char buf[16];
        std::snprintf(buf, sizeof buf, "%08llx", static_cast<unsigned long long>(n));
        return *id = std::string("game:") + sec.prefix + buf, true;
    }
    if (sel.find(':') != std::string::npos)
        return *why = "it names the entry by another entry (\"" + sel + "\"); a registry edit names it by its Kiln id (game:" + sec.prefix + "<id>)", false;
    if (!selector_ok(sel, why)) return false;
    return *id = sel, true;
}

// gear's kinds as the items registry names them (gear.cpp kDamage, kArmor: "fog" is "shroud")
const char* gear_kind(const std::string& k, bool armor) {
    static const char* const damage[] = {"cut", "pierce", "blunt", "fire", "ice", "shroud", "lightning", "poison", "healing", "wood", "stone", "metal", "explosion"};
    static const char* const armour[] = {"physical", "magical", "cut", "pierce", "blunt", "fire", "ice", "shroud", "lightning"};
    if (k == "fog") return "shroud";
    if (armor) {
        for (const char* a : armour)
            if (k == a) return a;
    } else {
        for (const char* d : damage)
            if (k == d) return d;
    }
    return nullptr;
}

struct Out {
    json edits = json::array();
    std::vector<std::string> kept;
};
const char kStays[] = ": stays a data pack rule of the old path (below every registry edit, its op on the game's value): ";

// "*" any run, "?" one character (lower case both). Linear in the name: only the last "*" is tried again (as packs.cpp
// glob_ci), so a selector with many stars cannot hold up the start.
bool glob_match(const char* g, const char* s) {
    const char *star = nullptr, *back = nullptr;
    while (*s) {
        if (*g == '*') {
            star = g++;
            back = s;
        } else if (*g && (*g == '?' || *g == *s)) {
            ++g;
            ++s;
        } else if (star) {
            g = star + 1;
            s = ++back;
        } else {
            return false;
        }
    }
    while (*g == '*') ++g;
    return !*g;
}

// pack-own-items: whether sel names the mod's own added entries of registry: exactly or by glob, in either case inside its
// "<mod>." namespace (before any wildcard, any case). Unprefixed names (even in an add list), game globs ("*", "Prop_*") and
// Kiln ids are lowered as before. A loot entry is its item's: the loot registry's names are the items the mod adds too.
bool own_entry(const Added& own, const std::string& registry, const std::string& mod, const std::string& sel) {
    const std::string name = lower(sel);
    const std::string prefix = lower(mod) + ".";
    if (name.compare(0, prefix.size(), prefix) != 0 || name.find(':') != std::string::npos) return false;
    const size_t wild = name.find_first_of("*?");
    auto has = [&](const char* reg) {
        const auto it = own.find(reg);
        if (it == own.end()) return false;
        if (wild == std::string::npos) return it->second.count(name) != 0;
        return std::any_of(it->second.begin(), it->second.end(), [&](const std::string& n) { return glob_match(name.c_str(), n.c_str()); });
    };
    return has(registry.c_str()) || (registry == "loot" && has("items"));
}
const char* own_word(const std::string& registry) {
    if (registry == "items" || registry == "loot") return "item";
    if (registry == "recipes") return "recipe";
    return "entry";
}
std::string own_why(const std::string& mod, const std::string& what, const std::string& name) {
    return "it names " + mod + "'s own added " + what + " (\"" + name + "\"), a registry entry only from each world's begin (" + mod +
           ":<name>, after the stage): the old path applies it to that " + what + ", as before the Gate";
}

void field_edit(Out* o, const char* registry, const std::string& sel, const std::string& field, const json& op) {
    o->edits.push_back({{"registry", registry}, {"select", {{"id", sel}}}, {"field", field}, {"op", op}});
}
void raw_edit(Out* o, const char* registry, const std::string& sel, const std::string& path, const json& op) {
    o->edits.push_back({{"registry", registry}, {"select", {{"id", sel}}}, {"raw", {{path, op}}}});
}

// One gear key as the items registry's typed fields. false + *why: it stays (the old path's gear expansion).
bool gear_key(Out* o, const std::string& sel, const std::string& k, const ojson& v, std::string* why) {
    json op;
    if (k == "power" || k == "speed" || k == "block" || k == "staminaCost" || k == "maxStack") {
        if (!v.is_number() && !v.is_object()) return *why = "a number or an op", false;
        if (!pack_op(v, &op, why)) return false;
        return field_edit(o, "items", sel, k, op), true;
    }
    if (k == "rarity") {
        if (!v.is_string()) return *why = "a rarity's name", false;
        return field_edit(o, "items", sel, "rarity", lower(v.get<std::string>())), true;
    }
    if (k == "rolled" || k == "socket") {
        if (!v.is_boolean()) return *why = "true or false", false;
        return field_edit(o, "items", sel, k, v.get<bool>()), true;
    }
    if (k == "levels") {
        int64_t lo = 0, hi = 0;
        if (v.is_number_integer()) lo = hi = v.get<int64_t>();
        else if (v.is_array() && (v.size() == 1 || v.size() == 2) && std::all_of(v.begin(), v.end(), [](const ojson& x) { return x.is_number_integer(); }))
            lo = v[0].get<int64_t>(), hi = v[v.size() - 1].get<int64_t>();
        else return *why = "a level (5) or [lowest, highest]", false;
        field_edit(o, "items", sel, "levels.min", lo);
        field_edit(o, "items", sel, "levels.max", hi);
        return true;
    }
    if (k == "damage" || k == "armor") {
        if (!v.is_object()) return *why = "an object of kinds", false;
        json ops = json::object();
        for (const auto& [kind, x] : v.items()) {
            const char* f = gear_kind(kind, k == "armor");
            if (!f) return *why = "\"" + kind + "\" is not a kind the items registry has", false;
            json one;
            if (!pack_op(x, &one, why)) return *why = kind + ": " + *why, false;
            ops[std::string(k) + "." + f] = std::move(one);
        }
        for (auto& [f, one] : ops.items()) field_edit(o, "items", sel, f, one);
        return true;
    }
    if (k == "perks") return *why = "perks are references: a registry list edit of items.perks in the \"registry\" section", false;
    if (k == "recipe") return *why = "a gear rule's recipe names every recipe that makes the item, which a registry edit selects by recipe", false;
    return *why = "not a gear key", false;
}

// A recipe's inputs or outputs as the recipes registry's list (or its counts' op). false + *why: it stays.
bool recipe_list(Out* o, const std::string& sel, const std::string& k, const ojson& v, const Added& own, const std::string& mod, std::string* why) {
    if (v.is_object()) {  // the pack scales the original amounts, each clamped to 1..65535
        json op = json::object();
        for (const auto& [x, n] : v.items())
            if (x != "mul" && x != "add" && x != "min" && x != "max") return *why = "\"" + x + "\": the list's op is {mul, add, min, max}", false;
        double lo = 1, hi = 65535;
        if (v.contains("mul")) op["mul"] = v["mul"].is_number() ? v["mul"].get<double>() : 1.0;
        if (v.contains("add")) op["add"] = v["add"].is_number() ? v["add"].get<double>() : 0.0;
        if (v.contains("min") && v["min"].is_number()) lo = std::max(1.0, v["min"].get<double>());
        if (v.contains("max") && v["max"].is_number()) hi = std::min(65535.0, v["max"].get<double>());
        op["min"] = lo, op["max"] = hi;
        return field_edit(o, "recipes", sel, k + "[*].count", op), true;
    }
    if (!v.is_array()) return *why = "a list [{\"item\": ..., \"count\": n}] or {\"mul\": x}", false;
    json list = json::array();
    for (const ojson& x : v) {
        if (!x.is_object()) return *why = "list entries are objects", false;
        if (x.contains("category")) return *why = "an input by the game's category number: the registry names categories by Kiln id", false;
        if (!x.contains("item") || !x["item"].is_string()) return *why = "an entry needs \"item\"", false;
        const ojson cnt = x.contains("count") ? x["count"] : ojson(1);
        if (!cnt.is_number_integer()) return *why = "count must be a whole number", false;
        if (own_entry(own, "items", mod, x["item"].get<std::string>())) return *why = own_why(mod, "item", x["item"].get<std::string>()), false;
        list.push_back({{"item", kiln_id_of(x["item"].get<std::string>())}, {"count", cnt.get<int64_t>()}});
    }
    o->edits.push_back({{"registry", "recipes"}, {"select", {{"id", sel}}}, {"field", k}, {"list", {{"replace", list}}}});
    return true;
}

}  // namespace

std::string kiln_id_of(const std::string& name) {
    return name.find(':') == std::string::npos ? "game:" + lower(name) : lower(name);
}

Added added_names(const ojson& doc) {
    Added out;
    if (!doc.is_object()) return out;
    auto take = [&](const char* section, const char* registry) {
        if (!doc.contains(section) || !doc[section].is_object() || !doc[section].contains("add") || !doc[section]["add"].is_array()) return;
        for (const ojson& d : doc[section]["add"])
            if (d.is_object() && d.contains("name") && d["name"].is_string() && !d["name"].get<std::string>().empty())
                out[registry].insert(lower(d["name"].get<std::string>()));
    };
    for (const Section& sec : kSections) take(sec.name, sec.registry);
    for (const FieldSection& sec : kFieldSections) take(sec.name, sec.registry);
    return out;
}

void merge_added(Added* into, const Added& from) {
    for (const auto& [reg, names] : from) (*into)[reg].insert(names.begin(), names.end());
}

bool reads_section(const std::string& s) {
    return std::any_of(std::begin(kSections), std::end(kSections), [&](const Section& x) { return s == x.name; }) ||
           std::any_of(std::begin(kFieldSections), std::end(kFieldSections), [&](const FieldSection& x) { return s == x.name; });
}

Lowered lower(const ojson& doc, const std::string& mod, const std::string& version, const std::string& source, const FieldOf& field_of,
              const Added* added) {
    Lowered L;
    L.rest = doc;
    if (!doc.is_object()) return L;
    Out o;
    // pack-own-items: the entries this mod adds (this document's add lists and its other documents'), whose rules keep their path
    Added own = added_names(doc);
    if (added) merge_added(&own, *added);
    for (const Kept& k : kKeptSections)
        if (doc.contains(k.name) && doc[k.name].is_object() && !doc[k.name].empty()) o.kept.push_back(std::string(k.name) + kStays + k.why);
    // review of G4: buffs and skills, field by field (their registries take no raw path)
    for (const FieldSection& sec : kFieldSections) {
        if (!doc.contains(sec.name) || !doc[sec.name].is_object() || doc[sec.name].empty()) continue;
        if (!field_of) {
            o.kept.push_back(std::string(sec.name) + kStays + "the registry is not ready this start (no regmap to name its fields)");
            continue;
        }
        ojson left = ojson::object();
        for (const auto& [sel, body] : doc[sec.name].items()) {
            const std::string label = std::string(sec.name) + " " + sel;
            std::string id, why;
            if (sel == "add" || !body.is_object() || (!sel.empty() && sel[0] == '@')) {
                if (sel == "add" && body.is_array()) o.kept.push_back(label + kStays + "a new entry is a definition (the registry's add, \"like\")");
                left[sel] = body;
                continue;
            }
            if (own_entry(own, sec.registry, mod, sel)) {
                o.kept.push_back(label + kStays + own_why(mod, own_word(sec.registry), sel));
                left[sel] = body;
                continue;
            }
            if (!field_selector(sec, sel, &id, &why)) {
                o.kept.push_back(label + kStays + why);
                left[sel] = body;
                continue;
            }
            if (body.contains("@where")) {
                o.kept.push_back(label + kStays + "@where names the game's members; a registry edit's select.where takes Kiln fields");
                left[sel] = body;
                continue;
            }
            ojson rule_left = ojson::object();
            bool any_left = false;
            for (const auto& [k, v] : body.items()) {
                if (k.empty() || k[0] == '@') {
                    rule_left[k] = v;
                    continue;
                }
                std::string kwhy, field;
                json op, kiln;
                if (pack_op(v, &op, &kwhy) && field_of(sec.registry, k, op, &field, &kiln, &kwhy)) {
                    field_edit(&o, sec.registry, id, field, kiln);
                    continue;
                }
                o.kept.push_back(label + "." + k + kStays + kwhy);
                rule_left[k] = v;
                any_left = true;
            }
            if (any_left) left[sel] = std::move(rule_left);
        }
        if (left.empty()) L.rest.erase(sec.name);
        else L.rest[sec.name] = std::move(left);
    }
    for (const Section& sec : kSections) {
        if (!doc.contains(sec.name) || !doc[sec.name].is_object()) continue;  // not an object: the old path says why
        ojson left = ojson::object();
        for (const auto& [sel, body] : doc[sec.name].items()) {
            const std::string label = std::string(sec.name) + " " + sel;
            if (sel == "add" || !body.is_object() || (!sel.empty() && sel[0] == '@')) {  // new entries (G6), shapes the old path reports
                if (sel == "add" && body.is_array()) o.kept.push_back(label + kStays + "a new entry is a definition (the registry's add, \"like\")");
                left[sel] = body;
                continue;
            }
            std::string why;
            if (own_entry(own, sec.registry, mod, sel)) {
                o.kept.push_back(label + kStays + own_why(mod, own_word(sec.registry), sel));
                left[sel] = body;
                continue;
            }
            if (!selector_ok(sel, &why)) {
                o.kept.push_back(label + kStays + why);
                left[sel] = body;
                continue;
            }
            if (body.contains("@where")) {
                o.kept.push_back(label + kStays + "@where names the game's members; a registry edit's select.where takes Kiln fields");
                left[sel] = body;
                continue;
            }
            ojson rule_left = ojson::object();
            bool any_left = false;
            for (const auto& [k, v] : body.items()) {
                if (k.empty() || k[0] == '@') {  // the rule's own options (@refs): they go with the keys that stay
                    rule_left[k] = v;
                    continue;
                }
                std::string kwhy;
                bool done = false;
                if (!sec.raw && gear::is_gear_key(k)) {
                    done = gear_key(&o, sel, k, v, &kwhy);
                } else if (std::string(sec.name) == "recipes" && (k == "inputs" || k == "outputs")) {
                    done = recipe_list(&o, sel, k, v, own, mod, &kwhy);
                } else if (std::string(sec.registry) == "items" && reference_key(k)) {
                    kwhy = "a reference (kitbash): references are not registry raw paths";
                } else if (!raw_path(k)) {
                    kwhy = "\"" + k + "\" is not a member path a registry raw edit names (names and [n] indices, no \"*\")";
                } else {
                    json op;
                    if (pack_op(v, &op, &kwhy)) {
                        // review of G4: a member a Kiln field is one to one on this build is that field's edit, as the raw cover makes
                        // it at compose, so the stage reads only that field (a raw path makes it read the whole base); else its raw path
                        std::string field, fwhy;
                        json kiln;
                        if (field_of && field_of(sec.registry, k, op, &field, &kiln, &fwhy)) field_edit(&o, sec.registry, sel, field, kiln);
                        else raw_edit(&o, sec.registry, sel, k, op);
                        done = true;
                    }
                }
                if (done) continue;
                o.kept.push_back(label + "." + k + kStays + kwhy);
                rule_left[k] = v;
                any_left = true;
            }
            if (any_left) left[sel] = std::move(rule_left);
        }
        if (left.empty()) L.rest.erase(sec.name);
        else L.rest[sec.name] = std::move(left);
    }
    L.kept = std::move(o.kept);
    L.edits = o.edits.size();
    if (!o.edits.empty())
        L.ir = json{{"ir", 1}, {"mod", mod}, {"modVersion", version}, {"stage", "alter"}, {"source", source}, {"edits", std::move(o.edits)}};
    return L;
}

}  // namespace kc::packlow
