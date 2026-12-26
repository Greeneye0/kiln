// SPDX-License-Identifier: MIT
// gate: binder playerState (nodes: the expanded skill tree the unlocks name)
// kiln.skills: node definitions and the expanded keen::SkillTreeResource.
//
// Layout (the game's reflection; docs/re/abilities.md section 4):
//   SkillTreeResource {nodes BlobArray<SkillTreeNode 140 B> +0, links BlobArray<SkillTreeNodeLink 16 B> +8}
//   BlobArray = {i32 offset relative to the field itself, u32 count}; a node has five: uiValues +0x5c,
//   configValues.simple +0x64, configValues.scaled +0x6c, incomingLinks +0x74, outgoingLinks +0x7c. Config lists are
//   BlobArray<BlobVariant<ImpactConfig>>: 12-byte headers {u32 type hash, i32 offset relative to header+4, u32 size}
//   with plain payloads (no relative fields in any ImpactConfig). Links are plain.
//   Every link sits in its source's outgoingLinks and its target's incomingLinks (all 312 game links); the game's
//   Reachable() walks both lists, so links work in both directions for unlocking.
// The expanded resource is the game's bytes unchanged, then (appended) a copy of the node array with the new nodes
// behind the game's, new sub-arrays, and a copy of the link array with the new links; the two headers point at the
// copies. The game's nodes keep their sub-arrays where they were (offsets rebased); a game node that gets a new link
// points its list at an appended copy.
#include "tree.h"

#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <unordered_map>

#include "look_logic.h"  // kiln#283: a node's "color"
#include "services/kiln_assets.h"
#include "tooltip_values.h"

namespace kiln::skills {

uint32_t fnv1a(const void* p, size_t n, uint32_t h) {
    const auto* b = static_cast<const uint8_t*>(p);
    for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 0x1000193u;
    return h;
}

std::string hex32(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "0x%08x", v);
    return b;
}

namespace {
int hexv(char c) {
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    if (c >= 'A' && c <= 'F') return c - 'A' + 10;
    return -1;
}
}  // namespace

bool guid_parse(const std::string& s, uint8_t out[16]) {
    // xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx -> .NET ToByteArray: Data1 LE, Data2 LE, Data3 LE, Data4 as is
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    uint8_t raw[16];
    int k = 0;
    for (size_t i = 0; i < s.size(); ++i) {
        if (s[i] == '-') continue;
        const int hi = hexv(s[i]), lo = i + 1 < s.size() ? hexv(s[i + 1]) : -1;
        if (hi < 0 || lo < 0 || k >= 16) return false;
        raw[k++] = static_cast<uint8_t>(hi * 16 + lo);
        ++i;
    }
    if (k != 16) return false;
    const int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    for (int i = 0; i < 16; ++i) out[i] = raw[order[i]];
    return true;
}

std::string guid_str(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1],
                  g[0], g[5], g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

uint32_t text_tag(const uint8_t guid[16], int slot) {
    uint8_t g[16];
    std::memcpy(g, guid, 16);
    g[8] ^= 0x6b;  // 'k'
    g[15] ^= static_cast<uint8_t>(0x51 + slot);
    uint32_t id = fnv1a(g, 16);
    return id ? id : 1;
}

void NodeIcon::check_cache(int32_t state) {
    // A game texture has no Kiln registration. Once the cache has identified a mod's key,
    // it needs to serve that key even on a later build where the mod withdrew its picture.
    if (state != KILN_ICON_NONE) registered = true;
    if (registered) ready = state == KILN_ICON_SERVED;
}

void icon_guid(const uint8_t guid[16], uint8_t out[16], bool inactive) {
    std::memcpy(out, guid, 16);
    out[8] ^= 0x69;  // 'i'
    if (inactive) out[8] ^= 0x80;  // separate variant, not the next node's sequential GUID
    out[15] ^= 0x2a;
}

// kiln-game-value: kept: a content GUID: asset identity (the game's attribute program resource 937e39f4-4863-490c-96a4-b7b9b385d0ed, in the game's (.NET) byte order), not an exe layout (rel3237 integrator, kiln#236)
const uint8_t kAttributeProgram[16] = {0xf4, 0x39, 0x7e, 0x93, 0x63, 0x48, 0x0c, 0x49, 0x96, 0xa4, 0xb7, 0xb9, 0xb3, 0x85, 0xd0, 0xed};

void edit_guid(uint32_t node, uint8_t out[16]) {
    // "kiln-edit" + the node id: a GUID no editor makes (its variant is the old NCS one, not RFC 4122), the same in every
    // process
    static const uint8_t base[16] = {'k', 'i', 'l', 'n', '-', 'e', 'd', 'i', 't', 0, 0, 0, 0, 0, 0, 0};
    std::memcpy(out, base, 16);
    std::memcpy(out + 12, &node, 4);
}

namespace {

uint32_t link_id(const uint8_t guid[16], int k, int salt) {
    uint8_t g[16];
    std::memcpy(g, guid, 16);
    g[8] ^= 0x6c;  // 'l'
    g[14] ^= static_cast<uint8_t>(salt);
    g[15] ^= static_cast<uint8_t>(k + 1);
    return fnv1a(g, 16);
}

uint32_t rd32(const uint8_t* p) {
    uint32_t v;
    std::memcpy(&v, p, 4);
    return v;
}
int32_t rds32(const uint8_t* p) {
    int32_t v;
    std::memcpy(&v, p, 4);
    return v;
}
void wr32(uint8_t* p, uint32_t v) { std::memcpy(p, &v, 4); }
void wrs32(uint8_t* p, int32_t v) { std::memcpy(p, &v, 4); }

bool parse_ref_hex(const std::string& s, uint32_t* out) {
    if (s.size() < 3 || s[0] != '0' || (s[1] != 'x' && s[1] != 'X')) return false;
    uint32_t v = 0;
    for (size_t i = 2; i < s.size(); ++i) {
        const int h = hexv(s[i]);
        if (h < 0 || i > 9) return false;
        v = v * 16 + static_cast<uint32_t>(h);
    }
    *out = v;
    return true;
}

int type_of(const std::string& s) {
    if (s == "Root") return kRoot;  // kiln#355: a mod's root (parse_node); an edit never makes one (parse_edit)
    if (s == "Attribute") return kAttribute;
    if (s == "ActiveSkill" || s == "Active") return kActive;
    if (s == "PassiveSkill" || s == "Passive") return kPassive;
    return -2;
}
int class_of(const std::string& s) {
    if (s == "Warrior") return 0;
    if (s == "Mage") return 1;
    if (s == "Ranger") return 2;
    if (s == "Neutral" || s == "None") return 3;
    return -2;
}

bool str_list(const json& j, const char* key, std::vector<std::string>* out, std::string* why) {
    if (!j.contains(key)) return true;
    const json& v = j[key];
    if (v.is_string()) {
        out->push_back(v.get<std::string>());
        return true;
    }
    if (!v.is_array()) return *why = std::string("\"") + key + "\" must be a node or a list of nodes", false;
    for (const json& e : v) {
        if (!e.is_string()) return *why = std::string("\"") + key + "\": every entry must be a node (\"0x<id>\", a GUID or a name)", false;
        out->push_back(e.get<std::string>());
    }
    return true;
}

bool id_map(const json& j, const char* key, std::vector<std::pair<uint32_t, double>>* out, std::string* why) {
    if (!j.contains(key)) return true;
    if (!j[key].is_object()) return *why = std::string("\"") + key + "\" must be {\"0x<configId>\": number}", false;
    for (auto& [k, v] : j[key].items()) {
        uint32_t id = 0;
        if (!parse_ref_hex(k, &id)) {
            uint8_t g[16];
            if (!guid_parse(k, g)) return *why = std::string(key) + ": \"" + k + "\" is not a 0x config id", false;
            id = fnv1a(g, 16);
        }
        if (!v.is_number() && !v.is_boolean()) return *why = std::string(key) + "." + k + " must be a number", false;
        out->emplace_back(id, v.is_boolean() ? (v.get<bool>() ? 1.0 : 0.0) : v.get<double>());
    }
    return true;
}

// {"0x<configId>": "<guid>"}: GUID configs (AttributeReference, BuffType / Template references)
bool ref_map(const json& j, const char* key, std::vector<std::pair<uint32_t, std::vector<uint8_t>>>* out, std::string* why) {
    if (!j.contains(key)) return true;
    if (!j[key].is_object()) return *why = std::string("\"") + key + "\" must be {\"0x<configId>\": \"<GUID>\"}", false;
    for (auto& [k, v] : j[key].items()) {
        uint32_t id = 0;
        if (!parse_ref_hex(k, &id)) return *why = std::string(key) + ": \"" + k + "\" is not a 0x config id", false;
        uint8_t g[16];
        if (!v.is_string() || !guid_parse(v.get<std::string>(), g)) return *why = std::string(key) + "." + k + " must be a GUID", false;
        out->emplace_back(id, std::vector<uint8_t>(g, g + 16));
    }
    return true;
}

// "attribute" (an attribute's GUID, the AttributeReference value) and "amount" (the 0x0a0c87e7 value): shorthands of refs and
// configs; an attribute without "like" / "program" takes the game's attribute-node program as its effect
bool attribute_shorthand(const json& j, bool has_like_or_program, std::vector<std::pair<uint32_t, std::vector<uint8_t>>>* refs,
                         std::vector<std::pair<uint32_t, double>>* configs, bool* effect, std::string* why) {
    if (j.contains("attribute")) {
        // the thin name map (Kiln.Skills' TalentAttributes, the six primaries a talent tree names): every other attribute by GUID
        static const std::pair<const char*, const char*> kNames[] = {
            {"strength", "64810163-59a0-4b55-82b9-5bb6290b22d7"}, {"constitution", "0b1ceec5-402d-43ff-9a12-43392d53cf26"},
            {"intelligence", "2609852d-a281-4176-804e-b2dc4b8eb8e8"}, {"spirit", "0e31beac-22c5-4572-a98a-e39dca2bd1f7"},
            {"dexterity", "4be83310-d59c-4f6d-89dd-1e61e033db86"}, {"endurance", "6bd1a147-1ea7-441e-8c6e-6f8b68dbcbfe"}};
        uint8_t g[16];
        std::string a = j["attribute"].is_string() ? j["attribute"].get<std::string>() : std::string();
        std::string lower = a;
        for (char& c : lower) c = static_cast<char>(c >= 'A' && c <= 'Z' ? c - 'A' + 'a' : c);
        for (const auto& [name, guid] : kNames)
            if (lower == name) a = guid;
        if (!guid_parse(a, g))
            return *why = "\"attribute\" must be Strength, Constitution, Intelligence, Spirit, Dexterity, Endurance or an attribute's GUID (its "
                          "AttributeReference)", false;
        std::erase_if(*refs, [](const auto& r) { return r.first == kConfigAttribute; });
        refs->emplace_back(kConfigAttribute, std::vector<uint8_t>(g, g + 16));
        *effect = !has_like_or_program;
    }
    if (j.contains("amount")) {
        if (!j["amount"].is_number()) return *why = "\"amount\" must be a number (the 0x0a0c87e7 value: +n of the attribute)", false;
        std::erase_if(*configs, [](const auto& c) { return c.first == kConfigAmount; });
        configs->emplace_back(kConfigAmount, j["amount"].get<double>());
    }
    return true;
}

bool parse_icon(const json& j, const char* key, const char* file_key, NodeIcon& icon, std::string* why) {
    if (auto it = j.find(key); it != j.end()) {
        if (!it->is_string() || !guid_parse(it->get<std::string>(), icon.guid)) {
            *why = std::string("\"") + key + "\" must be a UiTexture GUID (\"" + file_key + "\" takes a PNG)";
            return false;
        }
        icon.ready = true;
    }
    if (auto it = j.find(file_key); it != j.end() && it->is_string()) icon.file = it->get<std::string>();
    icon.given = icon.ready || !icon.file.empty();
    return true;
}

void write_icons(uint8_t* node, const uint8_t* donor, const NodeIcon* active, const NodeIcon* inactive) {
    // A single picture supplies both slots. An explicitly requested but unavailable second picture
    // falls back to the donor, never to a coloured icon that would make the node look learned.
    if (!inactive || !inactive->given) inactive = active;
    auto write = [&](size_t field, const NodeIcon* picture) {
        if (picture && picture->ready) std::memcpy(node + field, picture->guid, 16);
        else if (donor) std::memcpy(node + field, donor + field, 16);
    };
    write(F::icon_act, active);
    write(F::icon_in, inactive);
}

bool link_color(const json& j, json* out, std::string* why) {
    if (!j.contains("linkColor")) return true;
    look::Paint tint;
    if (!look::parse_paint(j["linkColor"], &tint)) return *why = "\"linkColor\" must be \"#rrggbb\" or \"#rrggbbaa\"", false;
    *out = j["linkColor"];
    return true;
}

bool pair_of(const json& v, float* a, float* b) {
    if (v.is_array() && v.size() == 2 && v[0].is_number() && v[1].is_number()) {
        *a = v[0].get<float>();
        *b = v[1].get<float>();
        return true;
    }
    if (v.is_object() && v.contains("x") && v.contains("y") && v["x"].is_number() && v["y"].is_number()) {
        *a = v["x"].get<float>();
        *b = v["y"].get<float>();
        return true;
    }
    return false;
}

}  // namespace

bool parse_node(const json& j, NodeDef* d, std::string* why) {
    if (!j.is_object()) return *why = "a node definition is a JSON object", false;
    auto str = [&](const char* k) { return j.contains(k) && j[k].is_string() ? j[k].get<std::string>() : std::string(); };
    if (!guid_parse(str("guid"), d->guid)) return *why = "\"guid\" must be a fixed GUID (xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx)", false;
    d->id = fnv1a(d->guid, 16);
    if (d->id == 0) return *why = "this GUID hashes to node id 0", false;
    d->name = str("name");
    if (d->name.empty() || d->name.size() > 96) return *why = "\"name\" (a debug name, 1..96 characters) is required", false;
    if (j.contains("type")) {
        d->type = type_of(str("type"));
        if (d->type < 0) return *why = "\"type\" must be PassiveSkill, Attribute, ActiveSkill or Root (a mod section's own start)", false;
    }
    if (j.contains("class")) {
        d->cls = class_of(str("class"));
        if (d->cls < 0) return *why = "\"class\" must be Warrior, Mage, Ranger or Neutral", false;
    }
    if (j.contains("cost")) {
        if (!j["cost"].is_number_integer() || j["cost"].get<int64_t>() < 0 || j["cost"].get<int64_t>() > 1000)
            return *why = "\"cost\" must be a whole number 0..1000 (skill points; per level for nodes with levels)", false;
        d->cost = j["cost"].get<int>();
    }
    if (j.contains("maxLevel")) {
        if (!j["maxLevel"].is_number_integer() || j["maxLevel"].get<int64_t>() < 0 || j["maxLevel"].get<int64_t>() > 7)
            return *why = "\"maxLevel\" must be 0 (one unlock) or 1..7 (the game keeps a level in 3 bits)", false;
        d->max_level = j["maxLevel"].get<int>();
    }
    if (j.contains("position")) {
        if (!pair_of(j["position"], &d->x, &d->y)) return *why = "\"position\" must be [x, y] (the game's tree units)", false;
        d->has_pos = true;
    }
    d->near_ref = str("near");
    if (j.contains("offset")) {
        if (!pair_of(j["offset"], &d->dx, &d->dy)) return *why = "\"offset\" must be [dx, dy]", false;
        d->has_offset = true;
    }
    if (!str_list(j, "from", &d->from, why) || !str_list(j, "to", &d->to, why)) return false;
    if (j.contains("bidirectional")) d->bidirectional = j["bidirectional"].is_boolean() && j["bidirectional"].get<bool>();
    d->like = str("like");
    if (j.contains("program")) {
        if (!guid_parse(str("program"), d->program)) return *why = "\"program\" must be an ImpactProgram GUID", false;
        d->has_program = true;
    }
    if (!id_map(j, "configs", &d->configs, why) || !id_map(j, "scales", &d->scales, why)) return false;
    if (!parse_icon(j, "icon", "iconFile", d->icon, why) ||
        !parse_icon(j, "iconInactive", "iconInactiveFile", d->icon_inactive, why)) return false;
    if (j.contains("texts")) {
        if (!j["texts"].is_object()) return *why = "\"texts\" must be {\"en\": {\"name\", \"description\", \"perLevel\"}, ...}", false;
        d->texts = j["texts"];
    } else if (j.contains("displayName") || j.contains("description")) {
        json t = json::object();
        if (j.contains("displayName")) t["name"] = j["displayName"];
        if (j.contains("description")) t["description"] = j["description"];
        if (j.contains("perLevel")) t["perLevel"] = j["perLevel"];
        d->texts = json{{"*", t}};
    }
    if (j.contains("tooltipValues") && !tooltip::parse(j["tooltipValues"], *d, *why)) return false;
    if (j.contains("unlocksAbility")) {
        if (!guid_parse(str("unlocksAbility"), d->ability))
            return *why = "\"unlocksAbility\" must be the ability item's GUID (its ItemId is FNV-1a of it)", false;
        d->has_ability = true;
    }
    if (!ref_map(j, "refs", &d->refs, why)) return false;
    if (!attribute_shorthand(j, !d->like.empty() || d->has_program, &d->refs, &d->configs, &d->attribute_effect, why)) return false;
    if (j.contains("entry")) {
        if (!j["entry"].is_boolean()) return *why = "\"entry\" must be true or false", false;
        d->entry = j["entry"].get<bool>();
    }
    if (j.contains("color")) {  // kiln#283
        look::NodeColor c;
        if (!look::parse_node_color(j["color"], &c, why)) return false;
        d->color = j["color"];
    }
    if (!link_color(j, &d->link_color, why)) return false;
    if (j.contains("pool")) {  // kiln#393
        if (j["pool"].is_null()) {
            d->pool.clear();
        } else if (j["pool"].is_string()) {
            d->pool = j["pool"].get<std::string>();
            if (d->pool.size() >= 64) return *why = "\"pool\" must be shorter than 64 bytes", false;
        } else {
            return *why = "\"pool\" must be a pool id string (or null)", false;
        }
    }
    if (d->type == kRoot) {
        // kiln#355: a mod's root is a start like the game's twelve: the game never takes a root (it is never in a character's list,
        // and its neighbours count it as unlocked from the start), so nothing about taking one applies to it
        if (d->entry) return *why = "a root starts its section itself: \"entry\" is for a section's first node next to a game root", false;
        if (j.contains("cost") && d->cost != 0) return *why = "a root is never taken, so it costs nothing: leave \"cost\" out (the game's roots cost 0)", false;
        if (d->max_level > 0) return *why = "a root is never taken, so it has no levels: leave \"maxLevel\" out", false;
        if (d->has_ability) return *why = "a root is never taken, so it unlocks nothing: leave \"unlocksAbility\" out", false;
        static const char* const kEffect[] = {"program", "configs", "scales", "refs", "attribute", "amount", "tooltipValues"};
        for (const char* k : kEffect)
            if (j.contains(k))
                return *why = std::string("a root is never taken, so its effect never runs: leave \"") + k +
                              "\" out (\"like\" still gives it another node's icon and texts)", false;
        d->cost = 0;
        d->max_level = 0;
        if (!d->has_pos && d->near_ref.empty() && d->from.empty() && d->to.empty())
            return *why = "a root with no link needs a \"position\" (or \"near\" + \"offset\")", false;
        return true;
    }
    if (d->from.empty() && d->to.empty() && !d->entry)
        return *why = "a node needs a link: \"from\" (the nodes that lead to it) or \"to\", or \"entry\": true (a section's start)", false;
    if (d->entry && !d->has_pos && d->near_ref.empty() && d->from.empty() && d->to.empty())
        return *why = "an entry node with no link needs a \"position\" (or \"near\" + \"offset\")", false;
    return true;
}

bool parse_edit(const json& j, EditDef* d, std::string* why) {
    if (!j.is_object()) return *why = "an edit is a JSON object", false;
    auto str = [&](const char* k) { return j.contains(k) && j[k].is_string() ? j[k].get<std::string>() : std::string(); };
    if (!parse_ref_hex(str("node"), &d->node) || d->node == 0)
        return *why = "\"node\" must be the game node's \"0x<id>\" (a Kiln node changes through its own definition)", false;
    static const char* const kKnown[] = {"node", "position", "move", "cost", "maxLevel", "type", "class", "like", "program", "configs",
                                         "scales", "refs", "attribute", "amount", "texts", "displayName", "description", "perLevel",
                                         "icon", "iconFile", "iconInactive", "iconInactiveFile", "unlocksAbility", "links", "addLinks",
                                         "removeLinks", "hidden", "color", "linkColor", "pool", "comment"};
    for (auto& [k, _] : j.items()) {
        bool known = false;
        for (const char* n : kKnown) known |= k == n;
        if (!known) return *why = "\"" + k + "\" is not a field of an edit", false;
    }
    if (j.contains("position")) {
        if (!pair_of(j["position"], &d->x, &d->y)) return *why = "\"position\" must be [x, y] (the game's tree units)", false;
        d->has_pos = true;
    }
    if (j.contains("move")) {
        if (!pair_of(j["move"], &d->dx, &d->dy)) return *why = "\"move\" must be [dx, dy] (the game's tree units)", false;
        d->has_move = true;
    }
    if (j.contains("cost")) {
        if (!j["cost"].is_number_integer() || j["cost"].get<int64_t>() < 0 || j["cost"].get<int64_t>() > 65535)
            return *why = "\"cost\" must be a whole number 0..65535 (skill points; per level for nodes with levels)", false;
        d->cost = j["cost"].get<int>();
    }
    if (j.contains("maxLevel")) {
        if (!j["maxLevel"].is_number_integer() || j["maxLevel"].get<int64_t>() < 0 || j["maxLevel"].get<int64_t>() > 7)
            return *why = "\"maxLevel\" must be 0 (one unlock) or 1..7 (the game keeps a level in 3 bits)", false;
        d->max_level = j["maxLevel"].get<int>();
    }
    if (j.contains("type")) {
        d->type = type_of(str("type"));
        if (d->type < 0 || d->type == kRoot)
            return *why = "\"type\" must be PassiveSkill, Attribute or ActiveSkill (the game never stores a root in a character's list, so a node "
                          "edited into a root would fail its join check once taken)", false;
    }
    if (j.contains("class")) {
        d->cls = class_of(str("class"));
        if (d->cls < 0) return *why = "\"class\" must be Warrior, Mage, Ranger or Neutral", false;
    }
    d->like = str("like");
    if (j.contains("program")) {
        if (!guid_parse(str("program"), d->program)) return *why = "\"program\" must be an ImpactProgram GUID", false;
        d->has_program = true;
    }
    if (!id_map(j, "configs", &d->configs, why) || !id_map(j, "scales", &d->scales, why) || !ref_map(j, "refs", &d->refs, why)) return false;
    if (!attribute_shorthand(j, !d->like.empty() || d->has_program, &d->refs, &d->configs, &d->attribute_effect, why)) return false;
    if (j.contains("texts")) {
        if (!j["texts"].is_object()) return *why = "\"texts\" must be {\"en\": {\"name\", \"description\", \"perLevel\"}, ...}", false;
        d->texts = j["texts"];
    } else if (j.contains("displayName") || j.contains("description")) {
        json t = json::object();
        if (j.contains("displayName")) t["name"] = j["displayName"];
        if (j.contains("description")) t["description"] = j["description"];
        if (j.contains("perLevel")) t["perLevel"] = j["perLevel"];
        d->texts = json{{"*", t}};
    }
    if (!parse_icon(j, "icon", "iconFile", d->icon, why) ||
        !parse_icon(j, "iconInactive", "iconInactiveFile", d->icon_inactive, why)) return false;
    if (j.contains("unlocksAbility")) {
        if (j["unlocksAbility"].is_null() || (j["unlocksAbility"].is_string() && j["unlocksAbility"].get<std::string>().empty())) {
            d->ability = 0;
        } else {
            if (!guid_parse(str("unlocksAbility"), d->ability_guid))
                return *why = "\"unlocksAbility\" must be the ability item's GUID, or null (unlocks none)", false;
            d->ability = 1;
        }
    }
    if (j.contains("links")) {
        if (!str_list(j, "links", &d->links, why)) return false;
        d->has_links = true;
    }
    if (!str_list(j, "addLinks", &d->add_links, why) || !str_list(j, "removeLinks", &d->remove_links, why)) return false;
    if (j.contains("hidden")) {
        if (!j["hidden"].is_boolean()) return *why = "\"hidden\" must be true or false", false;
        d->hidden = j["hidden"].get<bool>() ? 1 : 0;
    }
    if (j.contains("color")) {  // kiln#283
        look::NodeColor c;
        if (!look::parse_node_color(j["color"], &c, why)) return false;
        d->color = j["color"];
    }
    if (j.contains("pool")) {  // kiln#393
        if (j["pool"].is_null()) {
            d->has_pool = true;
            d->pool.clear();
        } else if (j["pool"].is_string()) {
            d->has_pool = true;
            d->pool = j["pool"].get<std::string>();
            if (d->pool.size() >= 64) return *why = "\"pool\" must be shorter than 64 bytes", false;
        } else {
            return *why = "\"pool\" must be a pool id string (or null)", false;
        }
    }
    return link_color(j, &d->link_color, why);
}

namespace {

struct VNode {
    uint32_t id;
    size_t off;  // node's offset in the game's resource
};

struct Parsed {
    bool ok = false;
    size_t nodes_off = 0, links_off = 0;
    uint32_t nc = 0, lc = 0;
    std::string why;
};

Parsed parse_header(const uint8_t* p, size_t len) {
    Parsed r;
    if (len < 16) return r.why = "shorter than its header", r;
    const int64_t no = 0 + static_cast<int64_t>(rds32(p + 0)), lo = 8 + static_cast<int64_t>(rds32(p + 8));
    r.nc = rd32(p + 4);
    r.lc = rd32(p + 12);
    if (r.nc == 0 || r.nc > 4096 || r.lc > 16384) return r.why = "node / link counts out of range", r;
    if (no < 16 || lo < 16 || static_cast<uint64_t>(no) + r.nc * kNode > len || static_cast<uint64_t>(lo) + r.lc * kLink > len)
        return r.why = "arrays outside the resource", r;
    r.nodes_off = static_cast<size_t>(no);
    r.links_off = static_cast<size_t>(lo);
    r.ok = true;
    return r;
}

// Absolute target of a BlobArray at field offset `f` (0 when null).
int64_t target(const uint8_t* p, size_t f) {
    const int32_t rel = rds32(p + f);
    return rel ? static_cast<int64_t>(f) + rel : 0;
}

struct Out {
    std::vector<uint8_t> b;
    size_t append(size_t n, size_t align = 4) {
        size_t at = (b.size() + align - 1) & ~(align - 1);
        b.resize(at + n, 0);
        return at;
    }
    void set_array(size_t field, size_t at, uint32_t count) {
        wrs32(b.data() + field, static_cast<int32_t>(static_cast<int64_t>(at) - static_cast<int64_t>(field)));
        wr32(b.data() + field + 4, count);
    }
};

int ui_scale(uint8_t fmt) {
    switch (fmt) {
    case 1: return 100;   // Percentage
    case 2: return 1000;  // Duration (s -> ms)
    case 4: return 100;   // Float
    default: return 1;    // Normal, DurationMilliseconds, Numberless
    }
}

}  // namespace

Built build(const uint8_t* v, size_t len, std::vector<Def*>& defs, bool force_copy, bool texts_ok, bool shadow_ok,
            const std::vector<LinkDef*>* link_defs, const std::vector<EditDef*>* edit_defs) {
    Built R;
    const Parsed P = parse_header(v, len);
    if (!P.ok) {
        R.problems.push_back("the game's SkillTreeResource did not parse: " + P.why);
        for (Def* d : defs)
            if (d->state != kOrphaned) d->state = kError, d->error = "the game's skill tree did not parse";
        if (edit_defs)
            for (EditDef* e : *edit_defs)
                if (e->state != kOrphaned) e->state = kError, e->error = "the game's skill tree did not parse";
        return R;
    }
    R.ok = true;
    R.vanilla_nodes = P.nc;
    R.vanilla_links = P.lc;
    std::unordered_map<uint32_t, uint32_t> vindex;  // id -> index
    std::set<uint32_t> link_ids;
    uint32_t level_max = 0;
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* n = v + P.nodes_off + i * kNode;
        vindex[rd32(n + F::id)] = i;
        if (n[F::max_level]) level_max = std::max<uint32_t>(level_max, n[F::level_index]);
    }
    for (uint32_t i = 0; i < P.lc; ++i) link_ids.insert(rd32(v + P.links_off + i * kLink));
    R.level_max = level_max;
    auto vnode = [&](uint32_t id) -> const uint8_t* {
        auto it = vindex.find(id);
        return it == vindex.end() ? nullptr : v + P.nodes_off + it->second * kNode;
    };

    // ---- pick the definitions that go in: valid, refs resolvable, in id order, within the caps ----
    std::vector<Def*> live;
    for (Def* d : defs) {
        if (d->state == kOrphaned) continue;
        d->state = kDefined;
        d->error.clear();
        d->index = d->level_index = -1;
        d->shadow = false;
        live.push_back(d);
    }
    std::sort(live.begin(), live.end(), [](const Def* a, const Def* b) { return a->node.id < b->node.id; });
    // duplicate GUIDs: the first owner keeps it (same order everywhere: by id, then by owner id string)
    std::map<uint32_t, Def*> by_id;
    std::map<std::string, Def*> by_name;
    for (Def* d : live) {
        if (vindex.count(d->node.id)) {
            d->state = kError, d->error = "the GUID's id " + hex32(d->node.id) + " is a game node";
            continue;
        }
        auto [it, fresh] = by_id.emplace(d->node.id, d);
        if (!fresh) {
            d->state = kError, d->error = "GUID " + guid_str(d->node.guid) + " is defined twice (first: " + it->second->owner_id + ")";
            continue;
        }
        by_name.emplace(d->node.name, d);
    }
    auto resolve = [&](const std::string& ref, uint32_t* id) -> bool {
        uint32_t h = 0;
        uint8_t g[16];
        if (parse_ref_hex(ref, &h)) {
            *id = h;
        } else if (guid_parse(ref, g)) {
            *id = fnv1a(g, 16);
        } else if (auto it = by_name.find(ref); it != by_name.end() && it->second->state != kError) {
            *id = it->second->node.id;
        } else {
            return false;
        }
        return vindex.count(*id) || (by_id.count(*id) && by_id[*id]->state != kError);
    };
    // resolve until nothing changes (a node may refer to another Kiln node that turns out to be an error)
    for (bool changed = true; changed;) {
        changed = false;
        for (Def* d : live) {
            if (d->state == kError) continue;
            uint32_t id;
            std::string bad;
            for (const auto& r : d->node.from)
                if (!resolve(r, &id)) bad = r;
            for (const auto& r : d->node.to)
                if (!resolve(r, &id)) bad = r;
            if (!d->node.like.empty() && !resolve(d->node.like, &id)) bad = d->node.like;
            if (!d->node.near_ref.empty() && !resolve(d->node.near_ref, &id)) bad = d->node.near_ref;
            if (!bad.empty()) {
                d->state = kError, d->error = "unknown node \"" + bad + "\" (a game node's 0x id, a node GUID or a Kiln node's name)";
                changed = true;
            }
        }
    }
    // ---- like nodes: copy their effect ----
    // a Kiln node's "like" may name another Kiln node: resolve to its own like chain (to a game node)
    std::function<const uint8_t*(Def*, int)> like_of = [&](Def* d, int depth) -> const uint8_t* {
        if (d->node.like.empty() || depth > 8) return nullptr;
        uint32_t id = 0;
        if (!resolve(d->node.like, &id)) return nullptr;
        if (const uint8_t* n = vnode(id)) return n;
        auto it = by_id.find(id);
        return it == by_id.end() ? nullptr : like_of(it->second, depth + 1);
    };
    // the game node whose effect a reference names (a Kiln node: its like chain)
    auto effect_node = [&](const std::string& ref) -> const uint8_t* {
        uint32_t id = 0;
        if (ref.empty() || !resolve(ref, &id)) return nullptr;
        if (const uint8_t* n = vnode(id)) return n;
        auto it = by_id.find(id);
        return it == by_id.end() ? nullptr : like_of(it->second, 0);
    };
    // kiln#236 "attribute" without like / program: a game node of the attribute program with both of its configs
    const uint8_t* attr_template = nullptr;
    for (uint32_t i = 0; i < P.nc && !attr_template; ++i) {
        const uint8_t* n = v + P.nodes_off + i * kNode;
        if (std::memcmp(n + F::impact, kAttributeProgram, 16) != 0) continue;
        const uint32_t cnt = rd32(n + F::cfg_simple + 4);
        const int64_t t = target(n, F::cfg_simple);
        if (!cnt || !t) continue;
        const size_t habs = static_cast<size_t>((n - v) + t);
        bool attr = false, amount = false;
        for (uint32_t k = 0; k < cnt; ++k) {
            const uint8_t* h = v + habs + k * 12;
            const size_t pay = static_cast<size_t>(static_cast<int64_t>(habs + k * 12 + 4) + rds32(h + 4));
            const uint32_t cid = rd32(v + pay + 0x24), type = rd32(h);
            attr |= cid == kConfigAttribute && type == kCfgAttributeRef;
            amount |= cid == kConfigAmount;
        }
        if (attr && amount) attr_template = n;
    }
    auto def_effect = [&](Def* d) -> const uint8_t* {
        if (const uint8_t* l = like_of(d, 0)) return l;
        return d->node.attribute_effect ? attr_template : nullptr;
    };

    // ---- kiln#236: edits of game nodes, in mod-id order, then definition order; a later edit's field wins ----
    std::vector<EditDef*> eds;
    if (edit_defs)
        for (EditDef* e : *edit_defs) {
            if (e->state == kOrphaned) continue;
            e->state = kDefined, e->error.clear(), e->notes.clear();
            std::memset(e->tag, 0, sizeof e->tag);
            if (!vindex.count(e->node)) {
                e->state = kError;
                e->error = by_id.count(e->node) ? "node " + hex32(e->node) + " is a Kiln node: it changes through its own definition"
                                                : "node " + hex32(e->node) + " is not a node of the game's skill tree";
                continue;
            }
            eds.push_back(e);
        }
    std::stable_sort(eds.begin(), eds.end(), [](const EditDef* a, const EditDef* b) {
        if (a->owner_id != b->owner_id) return a->owner_id < b->owner_id;
        return a->seq < b->seq;
    });
    struct Merged {
        bool has_pos = false, has_move = false;
        float x = 0, y = 0, dx = 0, dy = 0;
        int cost = -1, max_level = -1, type = -1, cls = -1, ability = -1, hidden = -1;
        uint8_t ability_guid[16] = {};
        bool effect = false;  // like / program / attribute: a new effect source
        std::string like;
        bool has_program = false, attribute_effect = false;
        uint8_t program[16] = {};
        std::map<uint32_t, double> configs, scales;
        std::map<uint32_t, std::vector<uint8_t>> refs;
        json texts;
        const NodeIcon *icon = nullptr, *icon_inactive = nullptr;
        std::map<std::string, EditDef*> by;  // field -> the edit that set it last
        int level_index = -1;                // a node edited into levels: its new slot
    };
    std::map<uint32_t, Merged> M;
    for (EditDef* e : eds) {
        Merged& m = M[e->node];
        auto set_by = [&](const char* field) {
            auto it = m.by.find(field);
            if (it != m.by.end() && it->second->owner_id != e->owner_id) {
                it->second->notes.push_back(std::string(field) + ": replaced by " + e->owner_id + "'s edit");
                R.problems.push_back("node " + hex32(e->node) + ": " + field + " of " + it->second->owner_id + "'s edit is replaced by " +
                                     e->owner_id + "'s (mods apply in id order)");
            }
            m.by[field] = e;
        };
        if (e->has_pos) m.has_pos = true, m.x = e->x, m.y = e->y, m.has_move = false, m.dx = m.dy = 0, set_by("position");
        if (e->has_move) m.has_move = true, m.dx += e->dx, m.dy += e->dy;
        if (e->cost >= 0) m.cost = e->cost, set_by("cost");
        if (e->max_level >= 0) m.max_level = e->max_level, set_by("maxLevel");
        if (e->type >= 0) m.type = e->type, set_by("type");
        if (e->cls >= 0) m.cls = e->cls, set_by("class");
        if (e->ability >= 0) m.ability = e->ability, std::memcpy(m.ability_guid, e->ability_guid, 16), set_by("unlocksAbility");
        if (e->hidden >= 0) m.hidden = e->hidden, set_by("hidden");
        if (!e->like.empty() || e->has_program || e->attribute_effect) {
            set_by("effect");
            m.effect = true;
            m.like = e->like;
            m.has_program = e->has_program;
            std::memcpy(m.program, e->program, 16);
            m.attribute_effect = e->attribute_effect;
            m.configs.clear(), m.scales.clear(), m.refs.clear();  // the values of the new effect are this edit's
        }
        for (auto& [id, val] : e->configs) m.configs[id] = val;
        for (auto& [id, val] : e->scales) m.scales[id] = val;
        for (auto& [id, g] : e->refs) m.refs[id] = g;
        if (e->texts.is_object() && !e->texts.empty()) m.texts = e->texts, set_by("texts");
        if (e->icon.ready) m.icon = &e->icon, set_by("icon");
        if (e->icon_inactive.ready) m.icon_inactive = &e->icon_inactive, set_by("iconInactive");
        else if (e->icon_inactive.given && !m.icon_inactive) m.icon_inactive = &e->icon_inactive;
        e->state = kInTree;
    }
    std::set<uint32_t> hidden;
    for (auto& [id, m] : M)
        if (m.hidden == 1) hidden.insert(id);
    auto kept = [&](uint32_t id) { return vindex.count(id) && !hidden.count(id); };
    const uint32_t base = P.nc - static_cast<uint32_t>(hidden.size());
    auto eff_type = [&](uint32_t id) -> int {
        if (auto it = M.find(id); it != M.end() && it->second.type >= 0) return it->second.type;
        const uint8_t* n = vnode(id);
        return n ? n[F::type] : -1;
    };
    // kiln#355: a mod's root in the tree being built (a shadow node; only meaningful once the slots are given out)
    auto mod_root = [&](uint32_t id) {
        auto it = by_id.find(id);
        return it != by_id.end() && it->second->state == kInTree && it->second->node.type == kRoot;
    };
    auto is_root = [&](uint32_t id) { return (kept(id) && eff_type(id) == kRoot) || mod_root(id); };
    // level slots (PlayerSkillsUi keeps 100 level bytes by levelIndex): the game's unused ones above its highest first, then the
    // ones edits freed (a hidden node with levels, a node edited to maxLevel 0), so a tree without such edits keeps every slot
    std::vector<int> pool;
    size_t pool_at = 0;
    {
        std::set<int> used, had;
        for (uint32_t i = 0; i < P.nc; ++i) {
            const uint8_t* n = v + P.nodes_off + i * kNode;
            if (!n[F::max_level]) continue;
            had.insert(n[F::level_index]);
            const uint32_t id = rd32(n + F::id);
            auto it = M.find(id);
            const int eff_max = it != M.end() && it->second.max_level >= 0 ? it->second.max_level : n[F::max_level];
            if (kept(id) && eff_max > 0) used.insert(n[F::level_index]);
        }
        for (int k = static_cast<int>(level_max) + 1; k < 100; ++k) pool.push_back(k);
        for (int k : had)
            if (!used.count(k)) pool.push_back(k);  // a slot of the game's that no kept node with levels uses now
    }
    // game nodes edited into levels take a slot first (node id order)
    for (auto& [id, m] : M) {
        const uint8_t* n = vnode(id);
        if (hidden.count(id) || m.max_level <= 0 || n[F::max_level] > 0) continue;
        if (pool_at < pool.size()) {
            m.level_index = pool[pool_at++];
        } else {
            m.by["maxLevel"]->notes.push_back("maxLevel: no level slot left (the game keeps 100 level bytes): the node stays without levels");
            R.problems.push_back("node " + hex32(id) + ": maxLevel " + std::to_string(m.max_level) + " refused: no level slot left");
            m.max_level = -1;
        }
    }

    // ---- the game's links after the edits (kiln#236) ----
    struct GLink {
        uint32_t id, src, dst;
        bool bidir, vanilla;
    };
    std::vector<GLink> glinks;
    std::set<uint32_t> removed_vanilla;  // link ids of game links taken away
    for (uint32_t i = 0; i < P.lc; ++i) {
        const uint8_t* l = v + P.links_off + i * kLink;
        const uint32_t id = rd32(l), a = rd32(l + 4), b = rd32(l + 8);
        if (!kept(a) || !kept(b)) {
            removed_vanilla.insert(id);
            continue;
        }
        glinks.push_back({id, a, b, l[12] != 0, true});
    }
    auto gl_between = [&](uint32_t a, uint32_t b) {
        for (const GLink& l : glinks)
            if ((l.src == a && l.dst == b) || (l.src == b && l.dst == a)) return true;
        return false;
    };
    auto gl_remove = [&](auto&& pred) {
        for (auto it = glinks.begin(); it != glinks.end();) {
            if (pred(*it)) {
                if (it->vanilla) removed_vanilla.insert(it->id);
                it = glinks.erase(it);
            } else {
                ++it;
            }
        }
    };
    auto gl_add = [&](uint32_t src, uint32_t dst) {
        if (gl_between(src, dst)) return;
        uint32_t id = 0;
        for (int salt = 0; salt < 64; ++salt) {
            const std::string key = "kiln-edit-link:" + hex32(src) + ":" + hex32(dst) + ":" + std::to_string(salt);
            id = fnv1a(key.data(), key.size());
            if (id && !link_ids.count(id)) break;
        }
        link_ids.insert(id);
        glinks.push_back({id, src, dst, false, false});
    };
    // Link operations go one mod after another (mod-id order). Within a mod they do not depend on the order it made its edits in
    // (a client runs a mod's code in its own order, a dedicated server reads the same edits back from its cache by node): first
    // every "links" cuts its node's links, then every "removeLinks" goes, then the links of every "links" and "addLinks" go in, by
    // node id. So every process builds the same links, and a mod's own new link is never cut by another edit of the same mod.
    std::vector<EditDef*> link_order(eds.begin(), eds.end());
    std::stable_sort(link_order.begin(), link_order.end(), [](const EditDef* a, const EditDef* b) {
        if (a->owner_id != b->owner_id) return a->owner_id < b->owner_id;
        return a->node < b->node;  // stable: one node's edits stay in definition order
    });
    auto end_of = [&](EditDef* e, const std::string& ref, uint32_t* id) {
        if (!resolve(ref, id)) {
            e->notes.push_back("link " + ref + ": unknown node (left out)");
            return false;
        }
        if (*id == e->node) {
            e->notes.push_back("link " + ref + ": a node is not linked with itself");
            return false;
        }
        if (vindex.count(*id) && hidden.count(*id)) {
            e->notes.push_back("link " + ref + ": that node is hidden (left out)");
            return false;
        }
        return true;
    };
    bool links_cut = false;
    for (size_t b = 0; b < link_order.size();) {
        size_t end = b;
        while (end < link_order.size() && link_order[end]->owner_id == link_order[b]->owner_id) ++end;
        for (size_t k = b; k < end; ++k) {  // 1: "links" cuts the node's links (as they are after the earlier mods')
            EditDef* e = link_order[k];
            if (hidden.count(e->node) || !e->has_links) continue;
            const uint32_t T = e->node;
            const size_t before = glinks.size();
            gl_remove([&](const GLink& l) { return l.src == T || l.dst == T; });
            links_cut |= glinks.size() != before;
        }
        for (size_t k = b; k < end; ++k) {  // 2: "removeLinks"
            EditDef* e = link_order[k];
            if (hidden.count(e->node)) continue;
            const uint32_t T = e->node;
            for (const auto& r : e->remove_links) {
                uint32_t id;
                if (!end_of(e, r, &id)) continue;
                const size_t before = glinks.size();
                gl_remove([&](const GLink& l) { return (l.src == T && l.dst == id) || (l.src == id && l.dst == T); });
                if (glinks.size() == before) e->notes.push_back("removeLinks " + r + ": not linked with this node in the game's tree");
                links_cut |= glinks.size() != before;
            }
        }
        for (size_t k = b; k < end; ++k) {  // 3: the links of "links" and "addLinks" (a pair linked already, either way, stays)
            EditDef* e = link_order[k];
            if (hidden.count(e->node)) continue;
            for (const auto* list : {&e->links, &e->add_links})
                for (const auto& r : *list) {
                    uint32_t id;
                    if (end_of(e, r, &id)) gl_add(id, e->node);
                }
        }
        b = end;
    }

    // Native slots (13 nodes, 9 with levels on svn 1287369): the same answer in every process with the same definitions, and as stable
    // as a pure function of them can be, because a node that moves costs its players a migration (GameShadow.cs). Mods with few nodes go
    // first, then by mod id, then by node id: adding a mod displaces only nodes of mods with more nodes than it has, and a small mod
    // stays whole. Nothing is kept between runs: client and server have to agree without talking. A node gets a slot only once it hangs
    // on a game node or a native node: the game's own Reachable and connectivity check follow only native nodes' lists, so a node linked
    // only to shadow nodes could never be unlocked (and would fail the check at login). Going in link order leaves no slot unused.
    // The rest are shadow nodes when the shadow hooks are on, else they are refused. kiln#236: an entry node (a mod
    // section's start) is always a shadow node, and so is what hangs only on it; a hidden game node anchors nothing.
    // kiln#286: with the hooks on, a mod section is shadow nodes ALL THROUGH, links to game nodes ("bridges") or not. The entry is
    // a shadow node, and a native node next to a learned shadow one can't be learned (the game's Reachable follows native lists
    // only, and a link that touches a shadow node is only in the shadow node's own lists), nor kept by a character that did learn
    // it (the login repair and the game's join check walk native lists too). A shadow node answers for its links to game nodes itself.
    std::map<std::string, size_t> mod_size;
    std::vector<Def*> order;
    for (Def* d : live)
        if (d->state != kError) {
            ++mod_size[d->owner_id];
            order.push_back(d);
        }
    std::stable_sort(order.begin(), order.end(), [&](const Def* a, const Def* b) {
        const size_t na = mod_size[a->owner_id], nb = mod_size[b->owner_id];
        if (na != nb) return na < nb;
        if (a->owner_id != b->owner_id) return a->owner_id < b->owner_id;
        return a->node.id < b->node.id;
    });
    std::map<uint32_t, std::vector<uint32_t>> adj;
    for (Def* d : order) {
        uint32_t id;
        for (const auto* refs : {&d->node.from, &d->node.to})
            for (const auto& r : *refs)
                if (resolve(r, &id) && !hidden.count(id)) adj[d->node.id].push_back(id), adj[id].push_back(d->node.id);
    }
    for (const GLink& l : glinks)  // an edit's link between a game node and a Kiln node anchors the Kiln node too
        if (!l.vanilla) adj[l.src].push_back(l.dst), adj[l.dst].push_back(l.src);
    // a mod section: the entry (or a mod's root, kiln#355) and every Kiln node linked to it through Kiln nodes (a game node ends
    // the walk); all shadow nodes
    std::set<uint32_t> entry_part;
    for (Def* d : order)
        if (d->node.entry || d->node.type == kRoot) {
            std::vector<uint32_t> work{d->node.id};
            entry_part.insert(d->node.id);
            while (!work.empty()) {
                const uint32_t cur = work.back();
                work.pop_back();
                for (uint32_t nb : adj[cur])
                    if (by_id.count(nb) && entry_part.insert(nb).second) work.push_back(nb);
            }
        }
    std::vector<Def*> native, shadow;
    std::set<uint32_t> native_ids;
    const auto max_level_of = [&](Def* d) {
        const uint8_t* like = like_of(d, 0);
        return d->node.max_level >= 0 ? d->node.max_level : (like ? like[F::max_level] : 0);
    };
    const auto fits = [&](Def* d) { return base + native.size() < 256 && (max_level_of(d) == 0 || pool_at < pool.size()); };
    const auto take = [&](Def* d) {
        if (max_level_of(d) > 0) d->level_index = pool[pool_at++];
        native.push_back(d);
        native_ids.insert(d->node.id);
    };
    // a section's node (the entry, and every Kiln node linked to it through Kiln nodes) takes no native slot: see above
    const auto in_section = [&](const Def* d) { return shadow_ok && entry_part.count(d->node.id) > 0; };
    for (bool changed = true; changed;) {
        changed = false;
        for (Def* d : order) {  // from the start after each take: what hangs on it comes before the next mod's nodes
            if (d->node.entry || d->node.type == kRoot || in_section(d) || native_ids.count(d->node.id) || !fits(d)) continue;
            bool anchored = false;
            for (uint32_t p : adj[d->node.id]) anchored |= kept(p) || native_ids.count(p);
            if (!anchored) continue;
            take(d);
            changed = true;
            break;
        }
    }
    std::vector<Def*> rest;
    for (Def* d : order)
        if (!native_ids.count(d->node.id)) rest.push_back(d);
    // nothing is short of a slot: what hangs on no game node at all stays native, as a mod defined it (a mod section aside)
    bool all_fit = !rest.empty();
    {
        size_t levels = 0, count = 0;
        for (Def* d : rest)
            if (!entry_part.count(d->node.id)) levels += max_level_of(d) > 0 ? 1 : 0, ++count;
        all_fit = all_fit && base + native.size() + count <= 256 && pool_at + levels <= pool.size();
    }
    if (all_fit || !shadow_ok) {
        std::vector<Def*> still;
        for (Def* d : rest)
            if (!entry_part.count(d->node.id) && fits(d)) take(d);
            else still.push_back(d);
        rest = std::move(still);
    }
    for (Def* d : rest) {
        if (shadow_ok && base + native.size() + shadow.size() < kMaxNodes) {
            d->shadow = true;
            shadow.push_back(d);
        } else {
            d->state = kError;
            d->error = shadow_ok  // the table is on and full: every message below is about a build without it
                ? "the skill tree is full: " + std::to_string(kMaxNodes) + " nodes in all (the game's, mods' native nodes and shadow nodes). Use a Kiln tree (Kiln.Skills)"
                : entry_part.count(d->node.id)
                ? (d->node.type == kRoot ? std::string("a mod's root (a section's start) is a shadow node, and the shadow table is off on this build")
                   : d->node.entry       ? std::string("an entry node (a mod section's start) is a shadow node, and the shadow table is off on this build")
                                         : std::string("it hangs only on an entry node or a mod's root (a mod section), whose nodes are shadow nodes, and the "
                                                       "shadow table is off on this build"))
                : base + native.size() >= 256
                ? "the game's skill tree is full: 256 nodes (PlayerSkillsUi has one mask bit per tree index; the game uses " +
                      std::to_string(base) + ") and the shadow table is off on this build. Use a Kiln tree (Kiln.Skills)"
                : "no level slot left: PlayerSkillsUi keeps 100 level bytes (one per levelIndex; the game uses 0.." +
                      std::to_string(level_max) + ") and the shadow table is off on this build. Use maxLevel 0 or a Kiln tree";
        }
    }
    std::sort(shadow.begin(), shadow.end(), [](const Def* a, const Def* b) { return a->node.id < b->node.id; });
    std::vector<Def*> in = native;
    in.insert(in.end(), shadow.begin(), shadow.end());
    R.free_levels = static_cast<uint32_t>(pool.size() - pool_at);
    R.shadow_nodes = static_cast<uint32_t>(shadow.size());
    const uint32_t total = base + static_cast<uint32_t>(in.size());
    for (size_t i = 0; i < in.size(); ++i) in[i]->index = static_cast<int>(base + i), in[i]->state = kInTree;
    std::set<uint32_t> shadow_ids;
    for (Def* d : shadow) shadow_ids.insert(d->node.id);
    // an edit's link with a Kiln node that is not in the tree goes
    for (const GLink& l : glinks)
        if (!l.vanilla && ((by_id.count(l.src) && by_id[l.src]->state != kInTree) || (by_id.count(l.dst) && by_id[l.dst]->state != kInTree)))
            for (EditDef* e : eds)
                if (e->node == l.src || e->node == l.dst) e->notes.push_back("a link with " + hex32(e->node == l.src ? l.dst : l.src) + ": that Kiln node is not in the tree");
    std::erase_if(glinks, [&](const GLink& l) {
        return !l.vanilla && ((by_id.count(l.src) && by_id[l.src]->state != kInTree) || (by_id.count(l.dst) && by_id[l.dst]->state != kInTree));
    });

    // positions: absolute, or near a node (default: the first "from" node) plus an offset; Kiln nodes may sit near
    // each other, so resolve them in a pass of their own. An edited game node's new place counts for the nodes near it.
    std::unordered_map<uint32_t, std::pair<float, float>> pos;
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* nn = v + P.nodes_off + i * kNode;
        float px, py;
        std::memcpy(&px, nn + F::pos, 4);
        std::memcpy(&py, nn + F::pos + 4, 4);
        pos[rd32(nn)] = {px, py};
    }
    for (auto& [id, m] : M) {
        auto& p = pos[id];
        if (m.has_pos) p = {m.x, m.y};
        if (m.has_move) p = {p.first + m.dx, p.second + m.dy};
    }
    std::function<std::pair<float, float>(Def*, int)> pos_of = [&](Def* d, int depth) -> std::pair<float, float> {
        if (auto it = pos.find(d->node.id); it != pos.end()) return it->second;
        const NodeDef& nd = d->node;
        std::pair<float, float> r{nd.x, nd.y};
        if (!nd.has_pos) {
            uint32_t near_id = 0;
            const std::string& ref = !nd.near_ref.empty() ? nd.near_ref : (!nd.from.empty() ? nd.from[0] : nd.to[0]);
            std::pair<float, float> b{0, 0};
            if (resolve(ref, &near_id)) {
                if (auto it = pos.find(near_id); it != pos.end()) b = it->second;
                else if (auto k = by_id.find(near_id); k != by_id.end() && depth < 16) b = pos_of(k->second, depth + 1);
            }
            r = {b.first + nd.dx, b.second + nd.dy};
        }
        pos[d->node.id] = r;
        return r;
    };
    for (Def* d : in) pos_of(d, 0);

    // ---- links ----
    // A link that touches a shadow node goes into the global link list (used by the page) and into
    // the shadow node's own lists, never into a native node's lists: the game's own walkers (Reachable, the
    // connectivity check, UiRebuild) only follow native nodes' lists, so they never meet an index past 255.
    struct NewLink {
        uint32_t id, src, dst;
        bool bidir;
    };
    std::vector<NewLink> links;
    std::map<uint32_t, std::vector<uint32_t>> add_in, add_out;  // node id -> new link ids
    std::map<uint32_t, ShadowNode> sn;
    for (Def* d : shadow) {
        ShadowNode& x = sn[d->node.id];
        x.id = d->node.id;
        x.cost = static_cast<uint16_t>(d->node.cost);
        const uint8_t* like = like_of(d, 0);
        x.max_level = static_cast<uint8_t>(d->node.max_level >= 0 ? d->node.max_level : (like ? like[F::max_level] : 0));
        x.index = static_cast<uint32_t>(d->index);
        x.root = d->node.type == kRoot;  // parse_node gave it cost 0 and maxLevel 0
    }
    // kiln#355: a mod's root keeps its own lists empty. The game's root walk (server 27094742 0x93f880, the join check and an
    // unlearn) starts at every type-Root node and steps through that node's outgoing and incoming lists into the other end's mask
    // bit with no bound on its index; a link with a shadow node there could read and set bits past the 256-bit masks. The link
    // stays in the global list (the SKILLS page draws it), in the other end's own list when that end is a shadow node, and in
    // Kiln's shadow table (the root's neighbours count it as a root: reachable from the start).
    auto place = [&](uint32_t id, uint32_t src, uint32_t dst) {
        const bool touches_shadow = shadow_ids.count(src) || shadow_ids.count(dst);
        if ((!touches_shadow || shadow_ids.count(src)) && !mod_root(src)) add_out[src].push_back(id);
        if ((!touches_shadow || shadow_ids.count(dst)) && !mod_root(dst)) add_in[dst].push_back(id);
        if (shadow_ids.count(dst)) sn[dst].from.emplace_back(src, is_root(src));
        if (shadow_ids.count(src)) sn[src].to.push_back(dst);
    };
    for (Def* d : in) {
        int k = 0;
        auto mk = [&](uint32_t src, uint32_t dst) {
            uint32_t id = 0;
            for (int salt = 0; salt < 64; ++salt) {
                id = link_id(d->node.guid, k, salt);
                if (id && !link_ids.count(id)) break;
            }
            link_ids.insert(id);
            links.push_back({id, src, dst, d->node.bidirectional});
            place(id, src, dst);
            ++k;
        };
        uint32_t id;
        for (const auto& r : d->node.from)
            if (resolve(r, &id)) {
                if (hidden.count(id)) R.problems.push_back(d->node.name + ": its link with " + r + " is left out: that game node is hidden");
                else mk(id, d->node.id);
            }
        for (const auto& r : d->node.to)
            if (resolve(r, &id)) {
                if (hidden.count(id)) R.problems.push_back(d->node.name + ": its link with " + r + " is left out: that game node is hidden");
                else mk(d->node.id, id);
            }
    }
    // kiln#236: the links edits added (between game nodes, or a game node and a Kiln node)
    for (const GLink& l : glinks)
        if (!l.vanilla) {
            links.push_back({l.id, l.src, l.dst, false});
            place(l.id, l.src, l.dst);
        }
    // G6b: links between nodes the tree has (LinkDef): one more link each, unless the two are linked already (either way)
    if (link_defs) {
        std::set<std::pair<uint32_t, uint32_t>> linked;
        for (const GLink& l : glinks) linked.insert(std::minmax(l.src, l.dst));
        for (const NewLink& l : links) linked.insert(std::minmax(l.src, l.dst));
        for (LinkDef* d : *link_defs) {
            if (d->state == kOrphaned) continue;
            d->state = kDefined, d->error.clear();
            uint32_t a = 0, b = 0;
            if (!resolve(d->from, &a) || !resolve(d->to, &b)) {
                d->state = kError, d->error = "unknown node \"" + (resolve(d->from, &a) ? d->to : d->from) + "\" (a game node's 0x id, a node GUID or a Kiln node's name)";
                continue;
            }
            if (a == b) {
                d->state = kError, d->error = "a node is not linked with itself";
                continue;
            }
            if (hidden.count(a) || hidden.count(b)) {
                d->state = kError, d->error = "node " + hex32(hidden.count(a) ? a : b) + " is hidden by an edit";
                continue;
            }
            if ((by_id.count(a) && by_id[a]->state != kInTree) || (by_id.count(b) && by_id[b]->state != kInTree)) {
                d->state = kError, d->error = "node " + hex32(by_id.count(a) && by_id[a]->state != kInTree ? a : b) + " is not in the tree";
                continue;
            }
            d->state = kInTree;
            if (!linked.insert(std::minmax(a, b)).second) continue;  // linked already: nothing to add
            uint32_t id = 0;
            for (int salt = 0; salt < 64; ++salt) {
                const std::string key = "kiln-link:" + d->owner_id + ":" + hex32(a) + ":" + hex32(b) + ":" + std::to_string(salt);
                id = fnv1a(key.data(), key.size());
                if (id && !link_ids.count(id)) break;
            }
            link_ids.insert(id);
            links.push_back({id, a, b, false});
            place(id, a, b);
        }
    }
    // kiln#274: a virtual root in the shadow table answers Reachable, but the SKILLS page only gets
    // the resource. Give an entry an incoming root there too. Do this after slot allocation and
    // authored links so it cannot change native membership, link ids or the root's own walk.
    std::vector<uint32_t> roots;
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint32_t id = rd32(v + P.nodes_off + i * kNode + F::id);
        if (is_root(id)) roots.push_back(id);
    }
    for (Def* d : shadow) {
        if (!d->node.entry) continue;
        const uint32_t dst = d->node.id;
        auto& from = sn.at(dst).from;
        if (std::any_of(from.begin(), from.end(), [](const auto& edge) { return edge.second; })) continue;
        // kiln#355: linked with a mod's root either way: that root is the entry's start, and the page draws that line
        const auto& to = sn.at(dst).to;
        if (std::any_of(to.begin(), to.end(), [&](uint32_t t) { return mod_root(t); })) continue;
        // Prefer the shortest visible line after position edits. Ties keep resource order.
        const auto [x, y] = pos.at(dst);
        double best = -1;
        uint32_t src = 0;
        for (uint32_t root : roots) {
            const auto [rx, ry] = pos.at(root);
            const double dx = static_cast<double>(x) - rx, dy = static_cast<double>(y) - ry;
            const double dist = dx * dx + dy * dy;
            if (std::isfinite(dist) && (best < 0 || dist < best)) best = dist, src = root;
        }
        if (best < 0) {
            from.emplace_back(0u, true);  // preserve the server rule even if every root was removed
            R.problems.push_back(d->node.name + ": no game root remains to link this entry on the SKILLS page. It may show Out of Reach.");
            continue;
        }
        const std::string key = "kiln-entry:" + hex32(dst);
        uint32_t id = fnv1a(key.data(), key.size());
        while (!id || !link_ids.insert(id).second) ++id;
        links.push_back({id, src, dst, false});
        place(id, src, dst);
    }
    for (auto& [id, x] : sn) R.shadow.push_back(std::move(x));
    R.added_nodes = static_cast<uint32_t>(in.size());
    R.added_links = static_cast<uint32_t>(links.size());
    R.removed_links = static_cast<uint32_t>(removed_vanilla.size());
    R.hidden_nodes = static_cast<uint32_t>(hidden.size());
    R.nodes = total;
    R.links = P.lc - R.removed_links + R.added_links;
    // what an edit changes (a node whose edits set nothing is not edited)
    for (auto& [id, m] : M)
        if (m.has_pos || m.has_move || m.cost >= 0 || m.max_level >= 0 || m.type >= 0 || m.cls >= 0 || m.ability >= 0 || m.hidden == 1 ||
            m.effect || !m.configs.empty() || !m.scales.empty() || !m.refs.empty() || (texts_ok && m.texts.is_object()) ||
            m.icon || (m.icon_inactive && m.icon_inactive->ready))
            R.edited.insert(id);
    for (const GLink& l : glinks)
        if (!l.vanilla) {
            if (vindex.count(l.src)) R.edited.insert(l.src);
            if (vindex.count(l.dst)) R.edited.insert(l.dst);
        }
    for (uint32_t id : removed_vanilla) {
        for (uint32_t i = 0; i < P.lc; ++i) {
            const uint8_t* l = v + P.links_off + i * kLink;
            if (rd32(l) != id) continue;
            R.edited.insert(rd32(l + 4)), R.edited.insert(rd32(l + 8));
        }
    }
    R.edited_nodes = static_cast<uint32_t>(R.edited.size());
    bool levels_changed = false;
    for (auto& [id, m] : M) levels_changed |= m.max_level >= 0 || (m.type >= 0 && vnode(id)[F::type] == kRoot);
    R.repair = !hidden.empty() || links_cut || !removed_vanilla.empty() || levels_changed;
    if (in.empty() && links.empty() && R.edited.empty() && !force_copy) {
        R.bytes.assign(v, v + len);
        R.graph = native_graph(v, len);  // the game's own tree: the login guard repairs against it too (a save made under edits)
        return R;
    }

    // ---- write ----
    Out o;
    o.b.assign(v, v + len);
    const size_t A = o.append(total * kNode);
    // the game's nodes (those an edit hides left out), sub-arrays rebased to their old data
    std::unordered_map<uint32_t, uint32_t> index_of;  // id -> index in the built tree
    {
        uint32_t at = 0;
        for (uint32_t i = 0; i < P.nc; ++i) {
            const size_t so = P.nodes_off + i * kNode;
            const uint32_t id = rd32(v + so);
            if (hidden.count(id)) continue;
            const size_t no = A + at * kNode;
            std::memcpy(o.b.data() + no, v + so, kNode);
            for (size_t f : F::kBlobArrays) {
                const int32_t rel = rds32(v + so + f);
                if (rel) wrs32(o.b.data() + no + f, static_cast<int32_t>(static_cast<int64_t>(so + f) + rel - static_cast<int64_t>(no + f)));
            }
            index_of[id] = at++;
        }
    }
    auto node_at = [&](uint32_t idx) { return A + idx * kNode; };
    for (Def* d : in) index_of[d->node.id] = static_cast<uint32_t>(d->index);
    // a list = old ids (less the links taken away) + new ids (re-pointed only when it changes)
    auto extend = [&](size_t node_off, size_t field, const uint8_t* src_node, const std::vector<uint32_t>& extra) {
        uint32_t old_n = 0;
        std::vector<uint32_t> ids;
        bool dropped = false;
        if (src_node) {
            old_n = rd32(src_node + field + 4);
            const int64_t t = target(src_node, field);
            if (t && old_n) {
                const size_t abs = static_cast<size_t>((src_node - v) + t);
                for (uint32_t k = 0; k < old_n; ++k) {
                    const uint32_t lid = rd32(v + abs + k * 4);
                    if (removed_vanilla.count(lid)) dropped = true;
                    else ids.push_back(lid);
                }
            }
        }
        if (src_node && !dropped && extra.empty()) return;  // unchanged: keeps its rebased list
        ids.insert(ids.end(), extra.begin(), extra.end());
        if (ids.empty()) {
            wr32(o.b.data() + node_off + field, 0);
            wr32(o.b.data() + node_off + field + 4, 0);
            return;
        }
        const size_t at = o.append(ids.size() * 4);
        for (size_t k = 0; k < ids.size(); ++k) wr32(o.b.data() + at + k * 4, ids[k]);
        o.set_array(node_off + field, at, static_cast<uint32_t>(ids.size()));
    };
    static const std::vector<uint32_t> kNone;
    for (auto& [id, extra] : add_in)
        if (kept(id)) extend(node_at(index_of[id]), F::in, vnode(id), extra);
    for (auto& [id, extra] : add_out)
        if (kept(id)) extend(node_at(index_of[id]), F::out, vnode(id), extra);
    if (!removed_vanilla.empty())  // a game node that only lost links (kiln#236)
        for (uint32_t i = 0; i < P.nc; ++i) {
            const uint8_t* src = v + P.nodes_off + i * kNode;
            const uint32_t id = rd32(src);
            if (hidden.count(id)) continue;
            if (!add_in.count(id)) extend(node_at(index_of[id]), F::in, src, kNone);
            if (!add_out.count(id)) extend(node_at(index_of[id]), F::out, src, kNone);
        }

    // copies of a like node's config list with overrides; returns false when an override has no config
    auto copy_configs = [&](size_t node_off, size_t field, const uint8_t* like, const std::vector<std::pair<uint32_t, double>>& vals,
                            const std::vector<std::pair<uint32_t, double>>& scales,
                            const std::vector<std::pair<uint32_t, std::vector<uint8_t>>>& refs, std::set<uint32_t>* used,
                            std::vector<std::pair<uint32_t, int64_t>>* ui_changes) {
        const uint32_t cnt = like ? rd32(like + field + 4) : 0;
        const int64_t t = like ? target(like, field) : 0;
        if (!cnt || !t) {
            wr32(o.b.data() + node_off + field, 0);
            wr32(o.b.data() + node_off + field + 4, 0);
            return;
        }
        const size_t habs = static_cast<size_t>((like - v) + t);
        bool touched = false;
        for (uint32_t k = 0; k < cnt; ++k) {
            const uint8_t* h = v + habs + k * 12;
            const size_t pay = static_cast<size_t>(static_cast<int64_t>(habs + k * 12 + 4) + rds32(h + 4));
            const uint32_t cid = rd32(v + pay + 0x24);
            for (auto& [id, _] : vals) touched |= id == cid;
            for (auto& [id, _] : scales) touched |= id == cid;
            for (auto& [id, _] : refs) touched |= id == cid;
        }
        if (!touched) {  // share the like node's list
            o.set_array(node_off + field, habs, cnt);
            return;
        }
        const size_t nh = o.append(cnt * 12);
        for (uint32_t k = 0; k < cnt; ++k) {
            const uint8_t* h = v + habs + k * 12;
            const uint32_t type = rd32(h), size = rd32(h + 8);
            const size_t pay = static_cast<size_t>(static_cast<int64_t>(habs + k * 12 + 4) + rds32(h + 4));
            const size_t np = o.append(size);
            std::memcpy(o.b.data() + np, v + pay, size);
            const size_t hk = nh + k * 12;
            wr32(o.b.data() + hk, type);
            wrs32(o.b.data() + hk + 4, static_cast<int32_t>(static_cast<int64_t>(np) - static_cast<int64_t>(hk + 4)));
            wr32(o.b.data() + hk + 8, size);
            uint8_t* p = o.b.data() + np;
            const uint32_t cid = rd32(p + 0x24);
            for (auto& [id, val] : vals) {
                if (id != cid || size < 0x50) continue;
                switch (type) {
                case 0x1836a3c6u: { float f = static_cast<float>(val); std::memcpy(p + 0x4c, &f, 4); break; }      // Float
                case 0x7319886bu: wrs32(p + 0x4c, static_cast<int32_t>(std::lround(val))); break;                // Sint32
                case 0xdfd03b39u: wr32(p + 0x4c, static_cast<uint32_t>(std::max(0L, std::lround(val)))); break;  // Uint32
                case 0xee96ae04u: p[0x4c] = val != 0; break;                                                     // Bool
                default: continue;
                }
                used->insert(id);
                // the tooltip value paired with this config (uiValues.locaId == FNV-1a(locaTag))
                static const uint8_t zero[16] = {};
                if (std::memcmp(p, zero, 16) != 0)
                    ui_changes->emplace_back(fnv1a(p, 16), static_cast<int64_t>(std::llround(val * ui_scale(p[0x11]))));
            }
            for (auto& [id, val] : scales) {
                if (id != cid || size < 0x50) continue;
                if (type == 0xcb35b8e4u || type == 0xfe3d9e05u) {  // ScaledFloat / ScaledSint32: scaleFactor +0x4c
                    float f = static_cast<float>(val);
                    std::memcpy(p + 0x4c, &f, 4);
                    used->insert(id);
                }
            }
            for (auto& [id, g] : refs) {  // kiln#236: AttributeReference, BuffType / Template reference: the GUID at +0x4c
                if (id != cid || size < 0x5c || g.size() != 16 || (type != kCfgAttributeRef && type != kCfgTemplateRef)) continue;
                std::memcpy(p + 0x4c, g.data(), 16);
                used->insert(id);
            }
        }
        o.set_array(node_off + field, nh, cnt);
    };
    // the tooltip values of `src` with the changed configs' values (none: no list)
    auto copy_ui = [&](size_t no, const uint8_t* src, const std::vector<std::pair<uint32_t, int64_t>>& ui_changes) {
        if (src && rd32(src + F::ui + 4)) {
            const uint32_t cnt = rd32(src + F::ui + 4);
            const size_t from = static_cast<size_t>((src - v) + target(src, F::ui));
            if (ui_changes.empty()) {
                o.set_array(no + F::ui, from, cnt);
            } else {
                const size_t at = o.append(cnt * 40);
                std::memcpy(o.b.data() + at, v + from, cnt * 40);
                for (uint32_t k = 0; k < cnt; ++k)
                    for (auto& [loca, val] : ui_changes)
                        if (rd32(o.b.data() + at + k * 40) == loca) wrs32(o.b.data() + at + k * 40 + 8, static_cast<int32_t>(val));
                o.set_array(no + F::ui, at, cnt);
            }
        } else {
            wr32(o.b.data() + no + F::ui, 0);
            wr32(o.b.data() + no + F::ui + 4, 0);
        }
    };

    // the new nodes
    for (Def* d : in) {
        const NodeDef& nd = d->node;
        const size_t no = node_at(static_cast<uint32_t>(d->index));
        uint8_t* n = o.b.data() + no;
        const uint8_t* like = like_of(d, 0);
        const uint8_t* eff = def_effect(d);
        if (nd.attribute_effect && !eff) R.problems.push_back(nd.name + ": \"attribute\": the game's tree has no attribute node to copy the effect of");
        wr32(n + F::id, nd.id);
        const auto [x, y] = pos[nd.id];
        std::memcpy(n + F::pos, &x, 4);
        std::memcpy(n + F::pos + 4, &y, 4);
        // texts: our own tags when texts are given (the service hands them to the game's loca), else the like node's
        const bool own_texts = texts_ok && nd.texts.is_object() && !nd.texts.empty();
        for (int s = 0; s < 3; ++s) {
            const size_t f = s == 0 ? F::name : s == 1 ? F::desc : F::perlvl;
            const uint32_t tag = own_texts ? tooltip::tag_for(nd, s) : (eff ? rd32(eff + f) : 0);
            wr32(n + f, tag);
            d->tag[s] = tag;
        }
        if (nd.has_ability) {
            std::memcpy(n + F::ability_ref, nd.ability, 16);
            wr32(n + F::ability_id, fnv1a(nd.ability, 16));
        }
        write_icons(n, eff, &nd.icon, &nd.icon_inactive);
        if (nd.has_program) std::memcpy(n + F::impact, nd.program, 16);
        else if (eff) std::memcpy(n + F::impact, eff + F::impact, 16);
        std::set<uint32_t> used;
        std::vector<std::pair<uint32_t, int64_t>> ui_changes;
        copy_configs(no, F::cfg_simple, eff, nd.configs, nd.scales, nd.refs, &used, &ui_changes);
        n = o.b.data() + no;  // the buffer may have moved
        copy_configs(no, F::cfg_scaled, eff, nd.configs, nd.scales, nd.refs, &used, &ui_changes);
        n = o.b.data() + no;
        for (auto& [id, _] : nd.configs)
            if (!used.count(id)) R.problems.push_back(nd.name + ": config " + hex32(id) + " is not a number config of its like node (not set)");
        for (auto& [id, _] : nd.scales)
            if (!used.count(id)) R.problems.push_back(nd.name + ": scaled config " + hex32(id) + " is not in its like node (not set)");
        for (auto& [id, _] : nd.refs)
            if (!used.count(id)) R.problems.push_back(nd.name + ": config " + hex32(id) + " is not a GUID config of its like node (not set)");
        // tooltip values: the like node's, with the changed configs' values
        copy_ui(no, eff, ui_changes);
        auto ai = add_in.find(nd.id), ao = add_out.find(nd.id);
        extend(no, F::in, nullptr, ai == add_in.end() ? kNone : ai->second);
        extend(no, F::out, nullptr, ao == add_out.end() ? kNone : ao->second);
        n = o.b.data() + no;
        const uint16_t cost = static_cast<uint16_t>(nd.cost);
        std::memcpy(n + F::cost, &cost, 2);
        const int default_type = like && like[F::type] ? like[F::type] : nd.attribute_effect ? int{kAttribute} : int{kPassive};
        n[F::type] = static_cast<uint8_t>(nd.type >= 0 ? nd.type : default_type);
        n[F::cls] = static_cast<uint8_t>(nd.cls >= 0 ? nd.cls : (like ? like[F::cls] : 3));
        // shadow nodes keep their max level (the screen shows it) with levelIndex 0: the game never reads their level. A mod's root
        // has none (kiln#355; parse_node set it to 0, whatever its like node has)
        n[F::max_level] = static_cast<uint8_t>(d->level_index >= 0 || d->shadow ? (nd.max_level >= 0 ? nd.max_level : (like ? like[F::max_level] : 0)) : 0);
        d->built_max_level = n[F::max_level];
        n[F::level_index] = static_cast<uint8_t>(d->level_index >= 0 ? d->level_index : 0);
    }

    // kiln#236: the edits, written into the copies of the game's nodes
    for (auto& [id, m] : M) {
        if (hidden.count(id)) continue;
        const uint8_t* src = vnode(id);
        const size_t no = node_at(index_of[id]);
        uint8_t* n = o.b.data() + no;
        std::memcpy(n + F::pos, &pos[id].first, 4);
        std::memcpy(n + F::pos + 4, &pos[id].second, 4);
        if (m.cost >= 0) {
            const uint16_t c = static_cast<uint16_t>(m.cost);
            std::memcpy(n + F::cost, &c, 2);
        }
        if (m.type >= 0) n[F::type] = static_cast<uint8_t>(m.type);
        if (m.cls >= 0) n[F::cls] = static_cast<uint8_t>(m.cls);
        if (m.max_level >= 0) {
            n[F::max_level] = static_cast<uint8_t>(m.max_level);
            if (m.max_level == 0) n[F::level_index] = 0;
            else if (m.level_index >= 0) n[F::level_index] = static_cast<uint8_t>(m.level_index);
        }
        if (m.ability == 0) std::memset(n + F::ability_ref, 0, 16), wr32(n + F::ability_id, 0);
        if (m.ability == 1) std::memcpy(n + F::ability_ref, m.ability_guid, 16), wr32(n + F::ability_id, fnv1a(m.ability_guid, 16));
        // the effect: another node's (like), the attribute program's, or the node's own with changed values
        const uint8_t* eff = src;
        if (m.effect && !m.like.empty()) {
            eff = effect_node(m.like);
            if (!eff) {
                m.by["effect"]->notes.push_back("like " + m.like + ": unknown node (the node keeps its own effect)");
                eff = src;
            }
        } else if (m.effect && m.attribute_effect) {
            eff = attr_template ? attr_template : src;
            if (!attr_template) m.by["effect"]->notes.push_back("attribute: the game's tree has no attribute node to copy the effect of");
        }
        if (m.has_program) std::memcpy(n + F::impact, m.program, 16);
        else if (eff != src) std::memcpy(n + F::impact, eff + F::impact, 16);
        if (eff != src || !m.configs.empty() || !m.scales.empty() || !m.refs.empty()) {
            const std::vector<std::pair<uint32_t, double>> cv(m.configs.begin(), m.configs.end()), sv(m.scales.begin(), m.scales.end());
            const std::vector<std::pair<uint32_t, std::vector<uint8_t>>> rv(m.refs.begin(), m.refs.end());
            std::set<uint32_t> used;
            std::vector<std::pair<uint32_t, int64_t>> ui_changes;
            copy_configs(no, F::cfg_simple, eff, cv, sv, rv, &used, &ui_changes);
            copy_configs(no, F::cfg_scaled, eff, cv, sv, rv, &used, &ui_changes);
            for (auto& [cid, _] : cv)
                if (!used.count(cid)) R.problems.push_back("node " + hex32(id) + ": config " + hex32(cid) + " is not a number config of its effect (not set)");
            for (auto& [cid, _] : sv)
                if (!used.count(cid)) R.problems.push_back("node " + hex32(id) + ": scaled config " + hex32(cid) + " is not in its effect (not set)");
            for (auto& [cid, _] : rv)
                if (!used.count(cid)) R.problems.push_back("node " + hex32(id) + ": config " + hex32(cid) + " is not a GUID config of its effect (not set)");
            if (eff != src || !ui_changes.empty()) copy_ui(no, eff, ui_changes);
        }
        n = o.b.data() + no;
        write_icons(n, eff, m.icon, m.icon_inactive);
        uint8_t g[16];
        edit_guid(id, g);
        const bool own_texts = texts_ok && m.texts.is_object() && !m.texts.empty();
        if (own_texts) R.edit_texts.emplace_back(id, m.texts);
        // An edit of the description alone keeps the node's name (kiln#395 review): a tag of Kiln's own with no text under it shows
        // nothing. The per-level line belongs to the description, so it goes with it.
        const bool own_name = own_texts && std::any_of(m.texts.begin(), m.texts.end(), [](const json& t) {
            return t.is_object() && t.contains("name") && t["name"].is_string() && !t["name"].get_ref<const std::string&>().empty();
        });
        for (int s = 0; s < 3; ++s) {
            const size_t f = s == 0 ? F::name : s == 1 ? F::desc : F::perlvl;
            if (s == 0 ? own_name : own_texts) wr32(n + f, text_tag(g, s));
            else if (eff != src) wr32(n + f, rd32(eff + f));
        }
        if (own_texts)
            if (auto it = m.by.find("texts"); it != m.by.end())
                for (int s = 0; s < 3; ++s) it->second->tag[s] = rd32(n + (s == 0 ? F::name : s == 1 ? F::desc : F::perlvl));
    }

    // new links: the game's copied (less those taken away), then ours
    const uint32_t kept_links = P.lc - static_cast<uint32_t>(removed_vanilla.size());
    const size_t L = o.append((kept_links + links.size()) * kLink);
    {
        size_t k = 0;
        for (uint32_t i = 0; i < P.lc; ++i) {
            const uint8_t* l = v + P.links_off + i * kLink;
            if (removed_vanilla.count(rd32(l))) continue;
            std::memcpy(o.b.data() + L + (k++) * kLink, l, kLink);
        }
    }
    for (size_t k = 0; k < links.size(); ++k) {
        uint8_t* l = o.b.data() + L + (kept_links + k) * kLink;
        wr32(l + 0, links[k].id);
        wr32(l + 4, links[k].src);
        wr32(l + 8, links[k].dst);
        l[12] = links[k].bidir ? 1 : 0;
    }
    o.set_array(0, A, total);
    o.set_array(8, L, static_cast<uint32_t>(kept_links + links.size()));

    // kiln#236: the native nodes as the game's join check walks them (the login guard's repair)
    R.graph = native_graph(o.b.data(), o.b.size(), &shadow_ids);
    R.bytes = std::move(o.b);
    return R;
}

std::vector<RepairNode> native_graph(const uint8_t* p, size_t len, const std::set<uint32_t>* shadow) {
    std::vector<RepairNode> out;
    const Parsed P = parse_header(p, len);
    if (!P.ok) return out;
    std::unordered_map<uint32_t, std::pair<uint32_t, uint32_t>> ends;  // link id -> (src, dst)
    for (uint32_t k = 0; k < P.lc; ++k) {
        const uint8_t* l = p + P.links_off + k * kLink;
        ends[rd32(l)] = {rd32(l + 4), rd32(l + 8)};
    }
    out.reserve(P.nc);
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* n = p + P.nodes_off + i * kNode;
        const uint32_t id = rd32(n);
        if (shadow && shadow->count(id)) continue;
        RepairNode r;
        r.id = id;
        r.type = n[F::type];
        r.max_level = n[F::max_level];
        r.index = i;
        for (size_t f : {F::out, F::in}) {  // the game's walk: outgoing, then incoming
            const uint32_t cnt = rd32(n + f + 4);
            const int64_t t = target(n, f);
            if (!t || !cnt) continue;
            const int64_t abs = static_cast<int64_t>(n - p) + t;
            if (abs < 0 || static_cast<uint64_t>(abs) + static_cast<uint64_t>(cnt) * 4 > len) continue;  // out of the resource
            for (uint32_t k = 0; k < cnt; ++k) {
                auto it = ends.find(rd32(p + abs + k * 4));
                if (it == ends.end()) continue;
                r.links.push_back(it->second.first == id ? it->second.second : it->second.first);
            }
        }
        out.push_back(std::move(r));
    }
    return out;
}

std::string layout_digest(const uint8_t* p, size_t len, const std::set<uint32_t>* shadow) {
    const Parsed P = parse_header(p, len);
    if (!P.ok) return {};
    uint64_t h = 0xcbf29ce484222325ull;
    auto mix = [&](const void* d, size_t n) {
        const auto* b = static_cast<const uint8_t*>(d);
        for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 0x100000001b3ull;
    };
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* n = p + P.nodes_off + i * kNode;
        const uint32_t id = rd32(n);
        const uint8_t s = shadow && shadow->count(id) ? 1 : 0;
        const uint8_t lv[2] = {s ? uint8_t{0} : n[F::max_level], s || !n[F::max_level] ? uint8_t{0} : n[F::level_index]};
        mix(&id, 4), mix(&s, 1), mix(lv, 2);
    }
    char b[20];
    std::snprintf(b, sizeof b, "%016llx", static_cast<unsigned long long>(h));
    return b;
}

std::string vanilla_mismatch(const uint8_t* v, size_t vlen, const uint8_t* n, size_t nlen, const std::set<uint32_t>* shadow) {
    const Parsed A = parse_header(v, vlen), B = parse_header(n, nlen);
    if (!A.ok || !B.ok) return "a resource does not parse";
    std::unordered_map<int, uint32_t> game_slot;  // levelIndex -> the game node with levels that uses it
    for (uint32_t i = 0; i < A.nc; ++i) {
        const uint8_t* a = v + A.nodes_off + i * kNode;
        if (a[F::max_level]) game_slot[a[F::level_index]] = rd32(a);
    }
    for (uint32_t i = 0; i < B.nc; ++i) {
        const uint8_t* b = n + B.nodes_off + i * kNode;
        const uint32_t id = rd32(b);
        if (shadow && shadow->count(id)) continue;
        if (i >= A.nc) return "node " + hex32(id) + " is at index " + std::to_string(i) + ", past the game's " + std::to_string(A.nc) + " nodes";
        const uint32_t game = rd32(v + A.nodes_off + i * kNode);
        if (game != id) return "index " + std::to_string(i) + " is node " + hex32(id) + ", the game's " + hex32(game) + " (a game node before it is hidden)";
        if (!b[F::max_level]) continue;
        auto s = game_slot.find(b[F::level_index]);
        if (s != game_slot.end() && s->second != id)
            return "node " + hex32(id) + " keeps its levels in level slot " + std::to_string(b[F::level_index]) + ", the game's slot of " + hex32(s->second);
    }
    return {};
}

// ------------------------------------------------------------------------------------------------ checks -------
json summary(const uint8_t* p, size_t len) {
    json j = json::object();
    const Parsed P = parse_header(p, len);
    if (!P.ok) {
        j["error"] = P.why;
        return j;
    }
    j["nodes"] = P.nc;
    j["links"] = P.lc;
    uint32_t lm = 0;
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* n = p + P.nodes_off + i * kNode;
        if (n[F::max_level]) lm = std::max<uint32_t>(lm, n[F::level_index]);
    }
    j["levelMax"] = lm;
    return j;
}

json base_tree_snapshot(const uint8_t* p, size_t len) {
    json out = json::object();
    const Parsed P = parse_header(p, len);
    if (!P.ok) {
        out["error"] = P.why;
        return out;
    }
    auto type_name = [](uint8_t t) -> const char* {
        switch (t) {
        case kRoot: return "Root";
        case kAttribute: return "Attribute";
        case kActive: return "ActiveSkill";
        case kPassive: return "PassiveSkill";
        default: return "Unknown";
        }
    };
    auto class_name = [](uint8_t c) -> const char* {
        switch (c) {
        case 0: return "Warrior";
        case 1: return "Mage";
        case 2: return "Ranger";
        default: return "Neutral";
        }
    };
    json links_arr = json::array();
    std::unordered_map<uint32_t, std::pair<uint32_t, uint32_t>> link_ends;
    for (uint32_t k = 0; k < P.lc; ++k) {
        const uint8_t* l = p + P.links_off + k * kLink;
        const uint32_t lid = rd32(l);
        // kiln-game-value: kiln.types SkillTreeNodeLink.source
        const uint32_t src = rd32(l + 4);
        // kiln-game-value: kiln.types SkillTreeNodeLink.target
        const uint32_t dst = rd32(l + 8);
        const bool bidir = l[12] != 0;
        link_ends[lid] = {src, dst};
        links_arr.push_back({{"id", hex32(lid)}, {"from", hex32(src)}, {"to", hex32(dst)}, {"bidirectional", bidir}});
    }
    json nodes_arr = json::array();
    json roots_arr = json::array();
    for (uint32_t i = 0; i < P.nc; ++i) {
        const uint8_t* n = p + P.nodes_off + i * kNode;
        const uint32_t id = rd32(n + F::id);
        float x = 0.0f, y = 0.0f;
        std::memcpy(&x, n + F::pos, 4);
        std::memcpy(&y, n + F::pos + 4, 4);
        const uint32_t name_tag = rd32(n + F::name);
        const uint32_t desc_tag = rd32(n + F::desc);
        uint16_t cost = 0;
        std::memcpy(&cost, n + F::cost, 2);
        const uint8_t type = n[F::type];
        const uint8_t cls = n[F::cls];
        const uint8_t max_lvl = n[F::max_level];
        const uint8_t lvl_idx = n[F::level_index];

        auto read_ends = [&](size_t field) {
            json arr = json::array();
            const uint32_t cnt = rd32(n + field + 4);
            const int64_t t = target(n, field);
            if (!t || !cnt) return arr;
            const int64_t abs = static_cast<int64_t>(n - p) + t;
            if (abs < 0 || static_cast<uint64_t>(abs) + static_cast<uint64_t>(cnt) * 4 > len) return arr;
            for (uint32_t k = 0; k < cnt; ++k) {
                const uint32_t lid = rd32(p + abs + k * 4);
                auto it = link_ends.find(lid);
                if (it == link_ends.end()) continue;
                const uint32_t other = (it->second.first == id) ? it->second.second : it->second.first;
                arr.push_back(hex32(other));
            }
            return arr;
        };

        if (type == kRoot) roots_arr.push_back(hex32(id));
        nodes_arr.push_back({
            {"index", i},
            {"id", hex32(id)},
            {"type", type_name(type)},
            {"class", class_name(cls)},
            {"cost", cost},
            {"maxLevel", max_lvl},
            {"levelIndex", max_lvl ? static_cast<int>(lvl_idx) : -1},
            {"x", x},
            {"y", y},
            {"nameTag", hex32(name_tag)},
            {"descTag", hex32(desc_tag)},
            {"icon", guid_str(n + F::icon_act)},
            {"iconInactive", guid_str(n + F::icon_in)},
            {"isRoot", type == kRoot},
            {"in", read_ends(F::in)},
            {"out", read_ends(F::out)},
        });
    }
    out["nodes"] = std::move(nodes_arr);
    out["links"] = std::move(links_arr);
    out["roots"] = std::move(roots_arr);
    return out;
}

json verify(const uint8_t* v, size_t vlen, const uint8_t* n, size_t nlen, const std::set<uint32_t>* edited) {
    json out = json::object();
    json problems = json::array();
    auto bad = [&](const std::string& s) {
        if (problems.size() < 40) problems.push_back(s);
    };
    const Parsed A = parse_header(v, vlen), B = parse_header(n, nlen);
    if (!A.ok || !B.ok) {
        out["ok"] = false;
        out["problems"] = json::array({std::string("header: ") + (A.ok ? B.why : A.why)});
        return out;
    }
    auto is_edited = [&](uint32_t id) { return edited && edited->count(id); };
    if (nlen < vlen) bad("the expanded resource is shorter than the game's");
    // the game's bytes must be unchanged (except the two headers)
    if (nlen >= vlen && std::memcmp(v + 16, n + 16, vlen - 16) != 0) bad("the game's bytes changed");
    std::unordered_map<uint32_t, uint32_t> bindex;  // id -> index in n
    for (uint32_t i = 0; i < B.nc; ++i) {
        const uint32_t id = rd32(n + B.nodes_off + i * kNode);
        if (!bindex.emplace(id, i).second) bad("node id " + hex32(id) + " twice");
    }
    std::map<uint32_t, const uint8_t*> blinks;  // id -> record
    for (uint32_t i = 0; i < B.lc; ++i) blinks[rd32(n + B.links_off + i * kLink)] = n + B.links_off + i * kLink;
    // every game link is there as it was, unless an edit took it away (one of its ends is an edited or hidden node)
    std::set<uint32_t> gone;
    for (uint32_t i = 0; i < A.lc; ++i) {
        const uint8_t* l = v + A.links_off + i * kLink;
        auto it = blinks.find(rd32(l));
        if (it == blinks.end()) {
            gone.insert(rd32(l));
            if (!is_edited(rd32(l + 4)) && !is_edited(rd32(l + 8))) bad("game link " + hex32(rd32(l)) + " is missing");
        } else if (std::memcmp(l, it->second, kLink) != 0) {
            bad("game link " + hex32(rd32(l)) + " differs");
        }
    }
    auto deref = [](const uint8_t* base, size_t blen, size_t node_off, size_t f, size_t elem, std::vector<uint8_t>* outv) -> bool {
        const int32_t rel = rds32(base + node_off + f);
        const uint32_t cnt = rd32(base + node_off + f + 4);
        outv->clear();
        if (!rel || !cnt) return true;
        const int64_t t = static_cast<int64_t>(node_off + f) + rel;
        if (t < 0 || static_cast<uint64_t>(t) + cnt * elem > blen) return false;
        outv->assign(base + t, base + t + cnt * elem);
        return true;
    };
    // variant lists: compare headers' type/size and payload bytes
    auto variants = [&](const uint8_t* base, size_t blen, size_t node_off, size_t f, std::vector<uint8_t>* flat) -> bool {
        std::vector<uint8_t> hdr;
        if (!deref(base, blen, node_off, f, 12, &hdr)) return false;
        flat->clear();
        const int64_t t = static_cast<int64_t>(node_off + f) + rds32(base + node_off + f);
        for (size_t k = 0; k * 12 < hdr.size(); ++k) {
            const uint32_t type = rd32(hdr.data() + k * 12), size = rd32(hdr.data() + k * 12 + 8);
            const int64_t pay = t + static_cast<int64_t>(k * 12 + 4) + rds32(hdr.data() + k * 12 + 4);
            if (pay < 0 || static_cast<uint64_t>(pay) + size > blen) return false;
            flat->insert(flat->end(), reinterpret_cast<const uint8_t*>(&type), reinterpret_cast<const uint8_t*>(&type) + 4);
            flat->insert(flat->end(), base + pay, base + pay + size);
        }
        return true;
    };
    auto ids_of = [](const std::vector<uint8_t>& raw) {
        std::vector<uint32_t> r(raw.size() / 4);
        if (!r.empty()) std::memcpy(r.data(), raw.data(), r.size() * 4);
        return r;
    };
    uint32_t game_kept = 0;
    for (uint32_t i = 0; i < A.nc; ++i) {
        const size_t ao = A.nodes_off + i * kNode;
        const uint32_t id = rd32(v + ao);
        auto bi = bindex.find(id);
        if (bi == bindex.end()) {
            if (!is_edited(id)) bad("game node " + hex32(id) + " is missing");
            continue;
        }
        if (bi->second != game_kept++) bad("game node " + hex32(id) + " is not in the game's order");
        const size_t bo = B.nodes_off + bi->second * kNode;
        std::vector<uint8_t> x, y;
        if (!is_edited(id)) {
            // fixed fields (everything but the five BlobArray headers)
            uint8_t fa[kNode], fb[kNode];
            std::memcpy(fa, v + ao, kNode);
            std::memcpy(fb, n + bo, kNode);
            for (size_t f : F::kBlobArrays) std::memset(fa + f, 0, 8), std::memset(fb + f, 0, 8);
            if (std::memcmp(fa, fb, kNode) != 0) bad("node " + std::to_string(i) + " (" + hex32(id) + "): fields differ");
            if (!deref(v, vlen, ao, F::ui, 40, &x) || !deref(n, nlen, bo, F::ui, 40, &y) || x != y)
                bad("node " + hex32(id) + ": uiValues differ");
            for (size_t f : {F::cfg_simple, F::cfg_scaled})
                if (!variants(v, vlen, ao, f, &x) || !variants(n, nlen, bo, f, &y) || x != y)
                    bad("node " + hex32(id) + ": configValues differ");
        } else {
            if (!deref(n, nlen, bo, F::ui, 40, &y)) bad("edited node " + hex32(id) + ": uiValues out of range");
            if (!variants(n, nlen, bo, F::cfg_simple, &y) || !variants(n, nlen, bo, F::cfg_scaled, &y))
                bad("edited node " + hex32(id) + ": configValues out of range");
        }
        for (size_t f : {F::in, F::out}) {
            if (!deref(v, vlen, ao, f, 4, &x) || !deref(n, nlen, bo, f, 4, &y)) {
                bad("node " + hex32(id) + ": a link list out of range");
                continue;
            }
            // its game links stay, in order, unless taken away; every id in it is a link of the tree
            std::vector<uint32_t> want;
            for (uint32_t l : ids_of(x))
                if (!gone.count(l)) want.push_back(l);
            const std::vector<uint32_t> have = ids_of(y);
            if (have.size() < want.size() || !std::equal(want.begin(), want.end(), have.begin()))
                bad("node " + hex32(id) + ": a link list lost game links");
            for (uint32_t l : have)
                if (!blinks.count(l)) bad("node " + hex32(id) + ": a link id is not in the links");
        }
    }
    if (B.nc < game_kept) bad("fewer nodes than the game's");
    for (uint32_t i = game_kept; i < B.nc; ++i) {
        const size_t bo = B.nodes_off + i * kNode;
        const uint32_t id = rd32(n + bo);
        std::vector<uint8_t> y;
        if (!deref(n, nlen, bo, F::ui, 40, &y)) bad("added node " + hex32(id) + ": uiValues out of range");
        if (!variants(n, nlen, bo, F::cfg_simple, &y) || !variants(n, nlen, bo, F::cfg_scaled, &y))
            bad("added node " + hex32(id) + ": configValues out of range");
        for (size_t f : {F::in, F::out}) {
            if (!deref(n, nlen, bo, f, 4, &y)) bad("added node " + hex32(id) + ": link list out of range");
            for (size_t k = 0; k * 4 < y.size(); ++k)
                if (!blinks.count(rd32(y.data() + k * 4))) bad("added node " + hex32(id) + ": link id not in the links");
        }
        // kiln#355: a mod's root is allowed, with its own lists empty: the game's root walk (server 27094742 0x93f880) follows a
        // root's lists into the other end's mask bit with no index bound (the root's own index is never read)
        if (n[bo + F::type] == kRoot && (rd32(n + bo + F::in + 4) || rd32(n + bo + F::out + 4)))
            bad("added root " + hex32(id) + " has links in its own lists (the game's root walk has no index bound)");
    }
    // every link: both ends exist
    for (auto& [lid, l] : blinks)
        if (!bindex.count(rd32(l + 4)) || !bindex.count(rd32(l + 8))) bad("link " + hex32(lid) + ": an end is not a node");
    out["ok"] = problems.empty();
    out["nodes"] = B.nc;
    out["links"] = B.lc;
    out["added"] = B.nc - game_kept;
    out["addedLinks"] = B.lc + gone.size() - A.lc;
    out["hidden"] = A.nc - game_kept;
    out["removedLinks"] = gone.size();
    out["problems"] = problems;
    return out;
}

}  // namespace kiln::skills
