// SPDX-License-Identifier: MIT
// kiln.assets' asset registry: ids, kinds, layers and the report (registry.h). Pure: no Windows, no game memory.
#include "registry.h"

#include <algorithm>
#include <cstdio>
#include <set>

#include "nlohmann/json.hpp"

namespace ka::reg {

using nlohmann::json;

namespace {

constexpr uint32_t fnv(const char* s) {
    uint32_t h = 0x811c9dc5u;
    for (; *s; ++s) h = (h ^ static_cast<uint8_t>(*s)) * 0x01000193u;
    return h;
}

// One type per kind where the game has one (the FNV-1a of the type name; util.cpp keeps the display names).
const KindOf kKinds[] = {
    {"model", fnv("keen::RenderModel")},
    {"texture", fnv("keen::RenderTextureResource")},
    {"material", fnv("keen::RenderMaterialResource")},
    {"sound", fnv("keen::SoundContainerResource")},
    {"vfx", fnv("keen::VfxResource")},
    {"animation", fnv("keen::anim_graph::runtime_graph::AnimationGraphResource2_0")},
    {"impactProgram", fnv("keen::ImpactProgram")},
    {"uiImage", fnv("keen::UiTextureResource")},
    {"icon", fnv("keen::UiTextureResource")},  // a UI image registered as an item's icon
};
static_assert(fnv("keen::UiTextureResource") == 0xf9e86997u && fnv("keen::VfxResource") == 0xe64ee036u &&
                  fnv("keen::ImpactProgram") == 0xd4922d88u && fnv("keen::RenderModel") == 0x177394c7u,
              "the kinds' type hashes are the ones kiln.assets, Kiln.Blocks and kiln.vfx use");

std::string lower(std::string s) {
    for (char& c : s)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return s;
}

bool hex32(const std::string& s, uint32_t* out) {
    if (s.empty() || s.size() > 8) return false;
    uint32_t v = 0;
    for (const char c : s) {
        const int d = c >= '0' && c <= '9' ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
        if (d < 0) return false;
        v = v << 4 | static_cast<uint32_t>(d);
    }
    *out = v;
    return true;
}

bool dec(const std::string& s, uint64_t* out, uint64_t max) {
    if (s.empty() || s.size() > 20) return false;
    uint64_t v = 0;
    for (const char c : s) {
        if (c < '0' || c > '9') return false;
        const uint64_t d = static_cast<uint64_t>(c - '0');
        if (v > (max - d) / 10) return false;
        v = v * 10 + d;
    }
    *out = v;
    return true;
}

std::string hex8(uint32_t v) {
    char b[16];
    std::snprintf(b, sizeof b, "%08x", v);
    return b;
}

bool name_char(char c) { return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-'; }

std::string source_class(const std::string& source, const std::string& origin) {
    if (source.rfind("file:", 0) == 0 || source.find(":file/") != std::string::npos || origin == "manifest") return "file";
    if (source == "kiln") return "kiln";
    if (source.rfind("game:", 0) == 0) return "game";  // a Gate override naming one of the game's assets
    return "code";
}

}  // namespace

const char* kind_of(uint32_t type, bool via_icon) {
    if (via_icon && type == fnv("keen::UiTextureResource")) return "icon";
    for (const KindOf& k : kKinds)
        if (k.type == type && std::strcmp(k.kind, "icon") != 0) return k.kind;
    return "resource";
}

uint32_t type_of_kind(const std::string& kind) {
    for (const KindOf& k : kKinds)
        if (kind == k.kind) return k.type;
    return 0;
}

bool known_kind(const std::string& kind) {
    return type_of_kind(kind) || kind == "resource" || kind == "blob";
}

std::string guid_text(const uint8_t g[16]) {
    // .NET's text of Guid(bytes): the first three groups little-endian, the last two in byte order
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5],
                  g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

bool guid_parse(const std::string& s, uint8_t out[16]) {
    if (s.size() != 36 || s[8] != '-' || s[13] != '-' || s[18] != '-' || s[23] != '-') return false;
    uint8_t t[16];
    static const int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    size_t at = 0;
    for (int i = 0; i < 16; ++i) {
        if (s[at] == '-') ++at;
        uint32_t v = 0;
        if (!hex32(lower(s.substr(at, 2)), &v)) return false;
        t[order[i]] = static_cast<uint8_t>(v);
        at += 2;
    }
    std::memcpy(out, t, 16);
    return true;
}

std::string resource_id(const std::string& ns, uint32_t type, const uint8_t guid[16], uint32_t part, bool via_icon) {
    const std::string kind = kind_of(type, via_icon);
    std::string id = ns + ":" + (kind == "resource" ? "resource." + hex8(type) : kind) + "/" + guid_text(guid);
    if (part) id += "/" + std::to_string(part);
    return id;
}

std::string blob_id(const std::string& ns, uint32_t size, uint32_t h0, uint32_t h1, uint32_t h2) {
    return ns + ":blob/" + std::to_string(size) + "-" + hex8(h0) + "-" + hex8(h1) + "-" + hex8(h2);
}

std::string place_id(const std::string& asset, uint64_t offset, uint32_t width) {
    return asset + "@" + std::to_string(offset) + ":" + std::to_string(width);
}

std::optional<Id> parse_id(const std::string& text_in, std::string* why) {
    std::string unused;
    std::string& w = why ? *why : unused;
    const std::string text = lower(text_in);
    if (text.empty() || text.size() > 1024) return w = "an asset id is <namespace>:<kind>/<name>", std::nullopt;
    Id id;
    if (const size_t at = text.rfind('@'); at != std::string::npos) {  // a place: <asset id>@<offset>:<width>
        const size_t colon = text.find(':', at);
        uint64_t off = 0, width = 0;
        if (colon == std::string::npos || !dec(text.substr(at + 1, colon - at - 1), &off, 1ull << 40) ||
            !dec(text.substr(colon + 1), &width, 8) || (width != 1 && width != 2 && width != 4 && width != 8) || off % width)
            return w = "a loaded scalar is <asset id>@<offset>:<width> (width 1, 2, 4 or 8, the offset a multiple of it)", std::nullopt;
        auto base = parse_id(text.substr(0, at), why);
        if (!base || base->form != Id::Resource) return w = w.empty() ? "a loaded scalar names a resource" : w, std::nullopt;
        id = *base;
        id.form = Id::Place;
        id.base = text.substr(0, at);
        id.offset = off;
        id.width = static_cast<uint32_t>(width);
        return id;
    }
    const size_t colon = text.find(':');
    const size_t slash = colon == std::string::npos ? std::string::npos : text.find('/', colon + 1);
    if (colon == std::string::npos || colon == 0 || slash == std::string::npos || slash + 1 >= text.size())
        return w = "an asset id is <namespace>:<kind>/<name> (game:texture/<id>, <mod>:vfx/<block>)", std::nullopt;
    id.ns = text.substr(0, colon);
    for (const char c : id.ns)
        if (!name_char(c)) return w = "an asset id's namespace is a mod id or game", std::nullopt;
    std::string kind = text.substr(colon + 1, slash - colon - 1);
    const std::string rest = text.substr(slash + 1);
    if (kind == "file") {
        if (rest.find("..") != std::string::npos || rest[0] == '/' || rest.find('\\') != std::string::npos || rest.find(':') != std::string::npos)
            return w = "a file is a path inside the mod's assets folder (no .., no absolute path)", std::nullopt;
        id.form = Id::File, id.kind = kind, id.name = rest;
        return id;
    }
    if (kind == "blob") {
        uint64_t size = 0;
        uint32_t h[3] = {};
        const size_t d1 = rest.find('-'), d2 = d1 == std::string::npos ? d1 : rest.find('-', d1 + 1),
                     d3 = d2 == std::string::npos ? d2 : rest.find('-', d2 + 1);
        if (d3 == std::string::npos || !dec(rest.substr(0, d1), &size, 0xffffffffull) || !hex32(rest.substr(d1 + 1, d2 - d1 - 1), &h[0]) ||
            !hex32(rest.substr(d2 + 1, d3 - d2 - 1), &h[1]) || !hex32(rest.substr(d3 + 1), &h[2]))
            return w = "a blob id is <namespace>:blob/<size>-<h0>-<h1>-<h2>", std::nullopt;
        id.form = Id::Blob, id.kind = kind, id.size = static_cast<uint32_t>(size), id.h0 = h[0], id.h1 = h[1], id.h2 = h[2];
        return id;
    }
    uint32_t type = 0;
    for (const KindOf& k : kKinds)  // INT3: the text is read lower case; a kind keeps its own spelling (impactProgram, uiImage)
        if (lower(k.kind) == kind) kind = k.kind;
    if (kind.rfind("resource.", 0) == 0) {
        if (!hex32(kind.substr(9), &type)) return w = "a resource id is <namespace>:resource.<type hex>/<id>", std::nullopt;
        kind = "resource";
    } else if (!(type = type_of_kind(kind))) {
        return w = "no asset kind \"" + kind + "\" (model, texture, material, sound, vfx, animation, impactProgram, icon, uiImage, "
                   "resource.<type>, blob)", std::nullopt;
    }
    id.kind = kind, id.type = type;
    const std::string g = rest.substr(0, std::min<size_t>(rest.size(), 36));
    if (rest.size() >= 36 && guid_parse(g, id.guid) && (rest.size() == 36 || rest[36] == '/')) {
        if (rest.size() > 36) {
            uint64_t part = 0;
            if (!dec(rest.substr(37), &part, 0xffffffffull)) return w = "a resource's part is a whole number", std::nullopt;
            id.part = static_cast<uint32_t>(part);
        }
        id.form = Id::Resource;
        return id;
    }
    if (kind == "resource") return w = "a resource id names its resource's id (<namespace>:resource.<type>/<id>)", std::nullopt;
    for (const char c : rest)
        if (!name_char(c) && c != '/') return w = "a reference's name is lower case letters, digits, _ . - /", std::nullopt;
    id.form = Id::Ref, id.name = rest;
    return id;
}

std::string canonical(const Id& id) {
    switch (id.form) {
        case Id::Resource: return "r:" + hex8(id.type) + ":" + guid_text(id.guid) + ":" + std::to_string(id.part);
        case Id::Blob: return "b:" + std::to_string(id.size) + "-" + hex8(id.h0) + "-" + hex8(id.h1) + "-" + hex8(id.h2);
        case Id::Ref: return "f:" + id.ns + ":" + id.kind + "/" + id.name;
        default: return {};
    }
}

Snapshot build(const std::vector<Registration>& regs, NameFn name, void* user) {
    Snapshot s;
    std::map<uint64_t, OwnerName> names;
    auto who = [&](uint64_t owner) -> const OwnerName& {
        auto it = names.find(owner);
        if (it == names.end()) it = names.emplace(owner, name ? name(user, owner) : OwnerName{}).first;
        return it->second;
    };
    auto layer_of = [&](const Registration& r) {
        Layer l;
        const OwnerName& o = who(r.owner);
        l.owner = r.owner;
        l.mod = !r.mod.empty() ? r.mod : o.mod;
        l.who = !o.label.empty() ? o.label : !r.mod.empty() ? r.mod : !o.mod.empty() ? o.mod : "owner " + std::to_string(r.owner);
        l.generation = r.generation;  // the layer's own (store.cpp layer_generation): the stack it is served in
        l.via = r.via, l.origin = r.origin, l.source = r.source, l.label = r.label, l.sequence = r.sequence, l.replaces = r.replaces;
        return l;
    };
    // resources (icons too) first: an icon's or a retexture's blob is a layer of the asset it was made for
    std::vector<const Registration*> later;
    for (const Registration& r : regs) {
        if (r.what == Registration::Blob || r.what == Registration::Ref) {
            later.push_back(&r);
            continue;
        }
        const bool icon = r.what == Registration::Icon || r.via == "icon";
        Id id;
        id.form = Id::Resource, id.type = r.type, id.part = r.part;
        std::memcpy(id.guid, r.guid, 16);
        Entry& e = s.entries[canonical(id)];
        if (e.id.empty() || (icon && e.kind != "icon")) {
            e.kind = kind_of(r.type, icon);
            e.game = e.game || r.game;
        }
        e.game = e.game || r.game;
        Layer l = layer_of(r);
        if (r.refused) l.state = "refused: " + (r.skip_why.empty() ? std::string("kiln.assets did not take it") : r.skip_why);
        else if (r.skipped) l.state = "skipped: " + r.skip_why;
        else if (!r.bound) l.state = "pending";  // the game's resources are not up yet: served from then on
        if (r.pinned) l.via = l.via.empty() || l.via == "resource" ? "pin" : l.via;
        e.layers.push_back(std::move(l));
        e.id = resource_id(e.game ? "game" : e.layers.front().mod.empty() ? "kiln" : e.layers.front().mod, r.type, r.guid, r.part, e.kind == "icon");
    }
    for (const Registration* rp : later) {
        const Registration& r = *rp;
        if (r.what == Registration::Ref) continue;
        std::string why;
        if (!r.for_asset.empty()) {
            const auto target = parse_id(r.for_asset, &why);
            if (target) {
                auto it = s.entries.find(canonical(*target));
                if (it != s.entries.end()) {
                    bool has = false;
                    for (const Layer& l : it->second.layers) has = has || l.owner == r.owner;
                    if (has) {
                        it->second.internal = it->second.internal.empty() ? "pixels" : it->second.internal;
                        continue;  // an icon's pixels, a resized retexture's new blob: that owner's layer is there already
                    }
                    Layer l = layer_of(r);
                    it->second.layers.push_back(std::move(l));
                    continue;
                }
                // a retexture of a game texture with no resource layer: the layer goes on the texture
                Entry& e = s.entries[canonical(*target)];
                e.kind = target->kind == "resource" ? kind_of(target->type, false) : target->kind;
                e.game = true;
                e.id = r.for_asset;
                e.layers.push_back(layer_of(r));
                continue;
            }
        }
        Id id;
        id.form = Id::Blob, id.size = r.size, id.h0 = r.h0, id.h1 = r.h1, id.h2 = r.h2;
        Entry& e = s.entries[canonical(id)];
        e.kind = "blob";
        e.game = e.game || r.is_override;
        e.layers.push_back(layer_of(r));
        e.id = blob_id(e.game ? "game" : e.layers.front().mod.empty() ? "kiln" : e.layers.front().mod, r.size, r.h0, r.h1, r.h2);
    }
    // references Kiln's services declared: an entry each, and a use of the asset they name
    for (const Registration* rp : later) {
        const Registration& r = *rp;
        if (r.what != Registration::Ref) continue;
        std::string why;
        const auto id = parse_id(r.ref_id, &why);
        if (!id || id->form != Id::Ref) continue;
        Entry& e = s.entries[canonical(*id)];
        e.id = r.ref_id;
        e.kind = r.ref_kind.empty() ? id->kind : r.ref_kind;
        Layer l = layer_of(r);
        l.via = "ref";
        l.state = r.ref_state;
        e.layers.push_back(std::move(l));
        if (!r.ref_asset.empty())
            if (const auto target = parse_id(r.ref_asset, &why); target && target->form != Id::File && target->form != Id::Place) {
                Entry& t = s.entries[canonical(*target)];
                if (t.id.empty()) t.id = r.ref_asset, t.kind = target->form == Id::Blob ? "blob" : target->kind == "resource" ? kind_of(target->type, false) : target->kind;
                if (std::find(t.used_by.begin(), t.used_by.end(), r.ref_id) == t.used_by.end()) t.used_by.push_back(r.ref_id);
            }
    }
    // the served layer of each entry: the last that serves (the store's order) of the highest generation (two stacks, owner Q1:
    // a generation-1 layer over every generation-0 one, whatever the order), and its source; a Gate override names its asset
    for (auto& [key, e] : s.entries) {
        Layer* served = nullptr;
        for (Layer& l : e.layers)
            if ((l.state.empty() || l.state == "pending") && (!served || l.generation >= served->generation)) served = &l;
        if (served) {
            served->served = true;
            e.source = source_class(served->source, served->origin);
        }
        for (Layer& l : e.layers)
            if (&l != served && l.state.empty()) l.state = "beneath";
    }
    // a Gate override that serves another asset's bytes is a use of that asset, as a reference's is (its entry is made when it
    // has no layer of its own: usedBy is read through the Gate; the report lists entries with layers only)
    std::vector<std::pair<std::string, std::string>> uses;  // (the used asset's id, the user's id)
    for (const auto& [key, e] : s.entries)
        for (const Layer& l : e.layers)
            if (l.via == "gate" && l.source.find(':') != std::string::npos && l.source.rfind("file:", 0) != 0) uses.emplace_back(l.source, e.id);
    for (const auto& [used, user] : uses) {
        std::string why;
        const auto target = parse_id(used, &why);
        if (!target || target->form == Id::File || target->form == Id::Place) continue;
        Entry& t = s.entries[canonical(*target)];
        if (t.id.empty())
            t.id = used, t.kind = target->form == Id::Blob ? "blob" : target->kind == "resource" ? kind_of(target->type, false) : target->kind;
        if (std::find(t.used_by.begin(), t.used_by.end(), user) == t.used_by.end()) t.used_by.push_back(user);
    }
    return s;
}

namespace {
json layer_json(const Layer& l) {
    json j = {{"who", l.who}};
    if (!l.mod.empty()) j["mod"] = l.mod;
    j["generation"] = l.generation;
    if (!l.via.empty()) j["via"] = l.via;
    if (!l.origin.empty()) j["origin"] = l.origin;
    if (!l.source.empty()) j["source"] = l.source;
    if (!l.label.empty()) j["label"] = l.label;
    j["served"] = l.served;
    if (!l.state.empty()) j["state"] = l.state;
    return j;
}
json entry_doc(const Entry& e) {
    json j = {{"id", e.id}, {"kind", e.kind}, {"game", e.game}, {"source", e.source}};
    json layers = json::array();
    for (const Layer& l : e.layers) layers.push_back(layer_json(l));
    j["layers"] = std::move(layers);
    for (const Layer& l : e.layers)
        if (l.served) j["winner"] = l.mod.empty() ? l.who : l.mod;
    if (!j.contains("winner")) j["winner"] = nullptr;
    if (!e.used_by.empty()) j["usedBy"] = e.used_by;
    return j;
}
// Two owners layer one entry: the served layer wins, the others are beneath it (the store's order: the last registration, a
// generation-1 layer over every generation-0 one).
bool conflict_of(const Entry& e, json* out) {
    std::vector<const Layer*> owners;
    std::set<std::string> seen;
    for (const Layer& l : e.layers) {
        const std::string k = (l.mod.empty() ? l.who : l.mod) + "\x1f" + l.who;
        if (seen.insert(k).second) owners.push_back(&l);
    }
    if (owners.size() < 2) return false;
    const Layer* win = nullptr;
    for (const Layer& l : e.layers)
        if (l.served) win = &l;
    json losers = json::array();
    std::string names;
    bool older = false;  // a loser of an older generation: the new-SDK layer is above it whatever the order (two stacks)
    for (const Layer* l : owners) {
        if (win && l->owner == win->owner && l->mod == win->mod) continue;
        const std::string n = l->mod.empty() ? l->who : l->mod;
        losers.push_back(n);
        names += (names.empty() ? "" : ", ") + n;
        older = older || (win && l->generation < win->generation);
    }
    const std::string w = win ? (win->mod.empty() ? win->who : win->mod) : std::string();
    *out = {{"asset", e.id}, {"kind", "overridden"}, {"winner", w.empty() ? json(nullptr) : json(w)}, {"losers", losers},
            {"certainty", "certain"},
            {"text", w.empty() ? e.id + ": " + names + " layer it; none is served yet"
                     : older ? e.id + ": " + w + "'s layer is served over " + names +
                                   "'s (a new-SDK layer sits above old-SDK layers, whatever the load order)"
                     : win->replaces && !owners.front()->replaces
                         ? e.id + ": " + w + "'s layer is served over " + names + "'s (an override is above the resource it replaces; among overrides the later wins)"
                         : e.id + ": " + w + "'s layer is served over " + names + "'s (the later registration wins)"}};
    return true;
}
}  // namespace

std::string report_json(const Snapshot& s, size_t cap) {
    json entries = json::array(), conflicts = json::array();
    size_t layers = 0, served = 0, pending = 0, cut = 0;
    std::vector<const Entry*> order;
    for (const auto& [key, e] : s.entries)
        if (!e.layers.empty()) order.push_back(&e);
    std::sort(order.begin(), order.end(), [](const Entry* a, const Entry* b) { return a->id < b->id; });
    for (const Entry* e : order) {
        layers += e->layers.size();
        for (const Layer& l : e->layers) served += l.served, pending += l.state == "pending";
        json c;
        if (conflict_of(*e, &c)) conflicts.push_back(std::move(c));
        if (entries.size() >= cap) {
            ++cut;
            continue;
        }
        entries.push_back(entry_doc(*e));
    }
    json doc = {{"format", 1},
                {"registry", "assets"},
                {"counts", {{"entries", order.size()}, {"layers", layers}, {"served", served}, {"pending", pending}, {"conflicts", conflicts.size()}}},
                {"entries", std::move(entries)},
                {"conflicts", std::move(conflicts)}};
    if (cut) doc["truncated"] = {{"entries", cut}};
    return doc.dump();
}

const Entry* find(const Snapshot& s, const std::string& text) {
    std::string why;
    const auto id = parse_id(text, &why);
    if (!id) return nullptr;
    const auto it = s.entries.find(canonical(*id));
    return it == s.entries.end() ? nullptr : &it->second;
}

std::string entry_json(const Snapshot& s, const std::string& id) {
    const Entry* e = find(s, id);
    return e ? entry_doc(*e).dump() : std::string();
}

}  // namespace ka::reg
