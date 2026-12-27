// SPDX-License-Identifier: MIT
// What the installed mods' own files say a model key draws, readable at this start before any world (model_particle.cpp; the
// host test reads them the same way, tests/test_model_particle.cpp):
//  - content/*.json "templates.add": the template's name and its fields."ModelResource.model"  -> "prop:<name>";
//  - content/*.json "items.add": the item's GUID and its iconModel                              -> "item:0x<id>";
//  - blocks "props": the block's visual.model, a glTF of the mod's own or a model GUID         -> "prop:<mod>.<block>.prop";
//  - assets/assets.json: the cooked keen::RenderModel files the mods ship, by GUID, to look at what a named model holds.
// A definition that names no model of its own (it has its base's, a game item's), and a key that two definitions answer
// differently, say nothing: the key is then left to what a world learns.
#pragma once
#include <algorithm>
#include <cctype>
#include <cstdint>
#include <cstdio>
#include <map>
#include <optional>
#include <string>
#include <vector>

#include "cook/vfxcook.h"

namespace kvx::mp {

// A cooked model as a mod's assets.json names it: the resource's file and the content blobs it is patched with, as full
// paths. Left out of the game by kiln.assets when a blob is missing.
struct CookedModel {
    std::string file;
    std::vector<std::string> blobs;
};

class Installed {
public:
    std::map<kvb::Guid, CookedModel> models;  // the first mod in the load order that ships a GUID

    // One content pack (content/*.json) of one mod.
    void pack(const kvb::ojson& doc) {
        for (const kvb::ojson& d : added(doc, "templates")) {
            const std::string name = text(d, "name");
            if (name.empty()) continue;
            std::optional<kvb::Guid> model;
            if (const auto f = d.find("fields"); f != d.end() && f->is_object() && !replaces_model(d))
                model = guid_in(*f, "ModelResource.model");
            say("prop:" + name, model);
        }
        for (const kvb::ojson& d : added(doc, "items")) {
            const auto id = guid_in(d, "guid");
            if (!id) continue;
            char key[24];
            std::snprintf(key, sizeof key, "item:0x%08x", item_id(*id));
            std::optional<kvb::Guid> model;
            // kiln.content applies "iconModel", then a "model": "item:<name>" bundle over it, then "refs" over both.
            if (const auto r = d.find("refs"); r != d.end() && r->is_object() && r->contains("iconModel")) model = guid_in(*r, "iconModel");
            else if (text(d, "model").rfind("item:", 0) != 0) model = guid_in(d, "iconModel");
            say(key, model);
        }
    }

    // One blocks file of the mod `mod`.
    void blocks(const std::string& mod, const kvb::ojson& doc) {
        if (!doc.is_object()) return;
        const auto props = doc.find("props");
        if (props == doc.end() || !props->is_object()) return;
        for (const auto& [name, b] : props->items()) {
            std::optional<kvb::Guid> model;
            if (const auto v = b.is_object() ? b.find("visual") : b.end(); b.is_object() && v != b.end() && v->is_object()) {
                const std::string file = text(*v, "model");
                if (const size_t dot = gltf_dot(file); dot != std::string::npos) {
                    // kiln cook's GUID for a glTF: <mod>:model:<path without the extension> (BlockIds.Derive)
                    std::string path = file.substr(0, dot);
                    for (char& c : path)
                        if (c == '\\') c = '/';
                    model = kvb::block_id(mod, "model", path);
                } else {
                    model = guid_in(*v, "model");
                }
            }
            say("prop:" + mod + "." + name + ".prop", model);
        }
    }

    // One mod's assets/assets.json; `dir` is its assets folder. allowed(path): the file may be read for this mod.
    template <class Allowed>
    void manifest(const std::string& dir, const kvb::ojson& doc, Allowed&& allowed) {
        if (!doc.is_object()) return;
        const auto entries = doc.find("entries");
        if (entries == doc.end() || !entries->is_array()) return;
        const auto path = [&](const std::string& rel) -> std::string {
            if (rel.empty() || rel[0] == '/' || rel[0] == '\\' || rel.find(':') != std::string::npos) return {};
            for (size_t at = 0; at <= rel.size();) {
                const size_t end = std::min(rel.find_first_of("/\\", at), rel.size());
                if (rel.compare(at, end - at, "..") == 0) return {};
                at = end + 1;
            }
            const std::string full = dir + "/" + rel;
            return allowed(full) ? full : std::string();
        };
        for (const kvb::ojson& e : *entries) {
            if (!e.is_object() || text(e, "kind") != "resource" || !model_type(text(e, "type"))) continue;
            if (const auto part = e.find("part"); part != e.end() && !(part->is_number_integer() && part->get<int64_t>() == 0)) continue;
            const auto g = guid_in(e, "guid");
            if (!g || models.count(*g)) continue;
            CookedModel m;
            m.file = path(text(e, "file"));
            if (m.file.empty()) continue;
            bool whole = true;
            if (const auto p = e.find("patch"); p != e.end() && p->is_array())
                for (const kvb::ojson& x : *p) {
                    m.blobs.push_back(x.is_object() ? path(text(x, "blob")) : std::string());
                    whole = whole && !m.blobs.back().empty();
                }
            if (whole) models.emplace(*g, std::move(m));
        }
    }

    // The model the files name for `key`; nothing when they say nothing or disagree.
    std::optional<kvb::Guid> named(const std::string& key) const {
        const auto it = names_.find(lower(key));
        if (it == names_.end() || it->second.two || it->second.key != key) return std::nullopt;
        return it->second.model;
    }

private:
    struct Named {
        std::string key;  // as written: a template is found by its exact name
        std::optional<kvb::Guid> model;
        bool two = false;
    };
    std::map<std::string, Named> names_;  // by lower-case key: the game refuses a second template of a name in any case

    void say(const std::string& key, const std::optional<kvb::Guid>& model) {
        const auto [it, fresh] = names_.try_emplace(lower(key), Named{key, model, false});
        if (!fresh && (it->second.key != key || it->second.model != model)) it->second.two = true;
    }

    static std::string lower(std::string s) {
        for (char& c : s) c = static_cast<char>(std::tolower(static_cast<unsigned char>(c)));
        return s;
    }
    static std::string text(const kvb::ojson& o, const char* k) {
        const auto it = o.find(k);
        return it != o.end() && it->is_string() ? it->get<std::string>() : std::string();
    }
    static std::optional<kvb::Guid> guid_in(const kvb::ojson& o, const char* k) {
        kvb::Guid g;
        if (!kvb::parse_guid(text(o, k), &g) || g == kvb::Guid{}) return std::nullopt;
        return g;
    }
    // {"<section>": {"add": [definitions]}}
    static std::vector<kvb::ojson> added(const kvb::ojson& doc, const char* section) {
        std::vector<kvb::ojson> out;
        if (!doc.is_object()) return out;
        const auto s = doc.find(section);
        if (s == doc.end() || !s->is_object()) return out;
        const auto a = s->find("add");
        if (a == s->end() || !a->is_array()) return out;
        for (const kvb::ojson& d : *a)
            if (d.is_object()) out.push_back(d);
        return out;
    }
    // A clone that takes ModelResource off, or copies another template's over it, does not draw what "fields" says for sure.
    static bool replaces_model(const kvb::ojson& d) {
        if (const auto c = d.find("copyComponents"); c != d.end() && c->is_object() && c->contains("ModelResource")) return true;
        if (const auto r = d.find("removeComponents"); r != d.end() && r->is_array())
            for (const kvb::ojson& x : *r)
                if (x.is_string() && x.get<std::string>() == "ModelResource") return true;
        return false;
    }
    // The game's id of an item: FNV-1a-32 of its GUID's bytes.
    static uint32_t item_id(const kvb::Guid& g) {
        uint32_t h = 0x811c9dc5u;
        for (uint8_t b : g.b) h = (h ^ b) * 0x01000193u;
        return h;
    }
    static size_t gltf_dot(const std::string& file) {
        const size_t dot = file.find_last_of('.');
        if (dot == std::string::npos) return std::string::npos;
        const std::string ext = lower(file.substr(dot));
        return ext == ".glb" || ext == ".gltf" ? dot : std::string::npos;
    }
    // "keen::RenderModel" or its type hash, as kiln.assets reads "type"
    static bool model_type(const std::string& t) { return t == "keen::RenderModel" || lower(t) == "0x177394c7"; }
};

}  // namespace kvx::mp
