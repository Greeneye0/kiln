// SPDX-License-Identifier: MIT
// kiln.assets' asset registry (DESIGN 6.1, decision 14; schema/registry/assets.json): references to the game's and the mods'
// assets, never their bytes. Every registration kiln.assets holds (a resource, a content blob, an icon, a retexture, a pin, a
// reference another Kiln service declared) is a layer of one asset entry with its owner; the store's own order decides which
// layer is served (the last one of a key, as before the Gate: old mods keep their bytes), and the report names every layer,
// the served one and the conflict. Pure (no Windows, no game): the store copies its registrations into Registration records
// under its lock and this file builds the entries and their JSON (registry.json's "assets" member, kiln_assets.h
// registry_json; the Gate kind's reads and journal, gate_binder.cpp).
#pragma once
#include <cstdint>
#include <cstring>
#include <map>
#include <optional>
#include <string>
#include <vector>

namespace ka::reg {

// The asset registry's kinds (schema/registry/assets.json "kind"), by the resource's type hash (FNV-1a-32 of its type name)
// and how it was registered. An item's icon is a UI image keyed by the item; a type no kind names is "resource".
struct KindOf {
    const char* kind;
    uint32_t type;  // the one type of the kind (0: none fixed: resource, blob, refs)
};
const char* kind_of(uint32_t type, bool via_icon);
// The type a kind's id names (0: the kind has no one type: "resource.<type hex>" ids carry theirs; blobs; refs).
uint32_t type_of_kind(const std::string& kind);
bool known_kind(const std::string& kind);

// The parts of an asset id (the binder's grammar, lower case):
//   <ns>:<kind>/<guid>[/<part>]                 a resource of a kind with one type (texture, model, ...)
//   <ns>:resource.<type hex8>/<guid>[/<part>]   any other resource
//   <ns>:blob/<size>-<h0>-<h1>-<h2>             a content blob
//   <ns>:<kind>/<name>                          a reference a Kiln service declared (a VFX block, a player state)
//   <ns>:file/<path>                            (override values only) a file of the writing mod's assets folder
//   <asset id>@<offset>:<width>                 one scalar of a loaded resource (the loaded field)
// ns: "game" for what the game has, else the mod that added it.
struct Id {
    enum Form { Resource, Blob, Ref, File, Place } form = Ref;
    std::string ns, kind, name;  // name: a ref's or a file's text
    uint8_t guid[16] = {};
    uint32_t type = 0, part = 0;
    uint32_t size = 0, h0 = 0, h1 = 0, h2 = 0;  // a blob's hash
    uint64_t offset = 0;
    uint32_t width = 0;
    std::string base;  // a place's asset id (before '@')
};
std::optional<Id> parse_id(const std::string& text, std::string* why);
std::string guid_text(const uint8_t g[16]);  // lower-case .NET text form (the game's byte order is .NET's)
bool guid_parse(const std::string& s, uint8_t out[16]);
std::string resource_id(const std::string& ns, uint32_t type, const uint8_t guid[16], uint32_t part, bool via_icon);
std::string blob_id(const std::string& ns, uint32_t size, uint32_t h0, uint32_t h1, uint32_t h2);
std::string place_id(const std::string& asset, uint64_t offset, uint32_t width);

// One registration as the store copies it (under its lock).
struct Registration {
    enum What { Resource, Blob, Icon, Ref } what = Resource;
    uint64_t owner = 0;
    uint64_t sequence = 0;   // the store's order of this kind of registration (the last of a key or hash is served)
    uint32_t generation = 0; // its layer generation (two stacks: a generation-1 layer is served over every generation-0 one)
    // resource / icon
    uint8_t guid[16] = {};
    uint32_t type = 0, part = 0;
    uint32_t flags = 0;      // KILN_ASSET_PUT_*
    bool bound = false, is_new = false, skipped = false, refused = false, pinned = false;
    bool game = false;       // the game has this key (resources) or hash (blobs: an override of the game's)
    bool replaces = false;   // an override of a resource another mod made: above it, whatever the load order
    std::string skip_why;    // a bound registration the game does not take ("a new key the game has", "no such game key")
    // blob
    uint32_t size = 0, h0 = 0, h1 = 0, h2 = 0;
    bool is_override = false;
    // where it came from (RegScope at the registration)
    std::string via;         // resource, blob, icon, texture, pin, gate, ref
    std::string origin;      // manifest, managed (Kiln.Assets blob calls), api (other calls of the table), gate, kiln
    std::string source;      // file:<rel> | code | kiln | <asset id> (a Gate override's)
    std::string mod;         // the mod the caller named (kiln.vfx's, the manifest's), "" when not known
    std::string label;       // what it is in the caller's words ("<mod>:<block>")
    std::string for_asset;   // a blob or resource registered for another asset (an icon's pixels, a retexture): its id
    // a declared reference
    std::string ref_id, ref_kind, ref_asset, ref_state;
};

struct OwnerName {
    std::string mod, label;  // the mod id and the report's label ("bigstacks", "kiln.vfx", "emf:big_stacks")
    uint32_t generation = 0;
    bool known = false;
};

struct Layer {
    uint64_t owner = 0;
    std::string mod, who, via, origin, source, label, state;
    uint32_t generation = 0;
    uint64_t sequence = 0;
    bool served = false;
    bool replaces = false;
};
struct Entry {
    std::string id, kind, source = "game";  // source: game, file, code, kiln (the served layer's)
    bool game = false;                       // the game has it
    std::vector<Layer> layers;               // in the store's order; the served one is the last that serves of the highest
                                             // generation (two stacks: new-SDK layers above old-SDK ones, owner Q1)
    std::vector<std::string> used_by;
    std::string internal;                    // the blobs an icon or a retexture made: "<asset id>"
};

struct Snapshot {
    std::map<std::string, Entry> entries;  // by canonical key (canonical(): one per resource key, blob hash or reference)
    uint64_t generation = 0;
};
// The entry key of an id whatever its namespace names ("game:" or a mod's: the same resource key is one entry):
// r:<type hex8>:<guid>:<part>, b:<size>-<h0>-<h1>-<h2>, f:<reference id>; "" for a file or a place.
std::string canonical(const Id& id);

// Builds the entries from the store's registrations; name(owner) asks who an owner is (the Gate's owner table, cached by the
// caller). game_has(type, guid, part): the game has the key (resources not bound yet: the put's flags decide).
using NameFn = OwnerName (*)(void* user, uint64_t owner);
Snapshot build(const std::vector<Registration>& regs, NameFn name, void* user);

// registry.json's "assets" member: {"format": 1, "counts": {...}, "entries": [...], "conflicts": [...]}: every entry with a
// layer, at most `cap` entries (the rest counted in "truncated"), each layer's owner, mod, generation, via, origin, source and
// whether it is served; a conflict line per entry two owners layer ("overridden": the served layer wins, the others are
// named with it).
std::string report_json(const Snapshot& s, size_t cap = 20000);
// One entry's JSON (the Gate kind's journal and read_json of "layers"/"usedBy"); "" when there is no such entry.
std::string entry_json(const Snapshot& s, const std::string& id);
const Entry* find(const Snapshot& s, const std::string& id);

}  // namespace ka::reg
