// SPDX-License-Identifier: MIT
// kiln.content registry stage: the regmap (registry P1 slice S2; plan: registry-p05 P1-PLAN.md section 9.2).
//
// How each Kiln field of a registry maps onto the game: regmap/common/<registry>.json holds one row per field (the game's
// member paths from the entry's root, the conversion between the Kiln value and the game's, when the game reads it, which
// back-end writes it, whether a client needs the same value) and where the entries come from; regmap/<side>/<exe sha256>.json
// is the record of one game build: whether it is verified, each row's state on it, the root types' layout hashes and the
// alias deltas of D3 (renames, removals and clash suffixes, keyed by GUID: identifiers only, never names or content of
// the game's data). These files are Kiln's part: mods never read them and name only the schema's Kiln fields and ids.
//
// The routing rule (the schema's "applies" is the contract): a row's read time must not be later than its field's applies
// (now < worldLoad < restart); a boot back-end serves only restart fields and a live back-end only now and worldLoad ones;
// a row whose read time is not traced is unproven. A field without a verified record for the running build, or whose row
// is missing, changed or unproven, is refused per entry with the reason mapping() gives (BRIEF 6.2).
// Plain data in, plain data out (and load_dir reads files): no game memory, no service table.
#pragma once
#include <cstdint>
#include <map>
#include <string>
#include <vector>

#include "nlohmann/json.hpp"

namespace kc::registry::map {

using json = nlohmann::json;

enum class Read : uint8_t { Now, WorldLoad, Restart, Unknown, Never };
// Hook: a value of a "hooks" registry (EntryKind::Hooks): Kiln's own hook of the game's code answers with it (limits.h);
// restart fields only, like Boot.
enum class Backend : uint8_t { Live, Boot, None, Hook };
enum class RowState : uint8_t { Mapped, Unproven, Unmapped };
// Hooks: no resource: one entry ("unnamed" gives its name) whose fields are values the game's code holds as fixed numbers and
// Kiln answers through hooks of its own (limits.h); each row's path names one of those values. Arrays: several game sources
// (EntrySource::sources), every element of each one's array member an entry. LoreNotes: the game's lore notes, listed by
// model::lore_notes from two resource types (sources names both, so the cache follows a change of either); no fields.
// Resources: whole resources of several types (sources), each one an entry (fishing: catch and spot templates, spawn tables).
enum class EntryKind : uint8_t { Resource, Array, Single, Hooks, Arrays, LoreNotes, Resources };
// Unproven (kilnctl regproof): nothing is wrong that the proof can see, but the lab gave no evidence for the row on this build
// (the record's "reasons" says what is missing); kept off like Changed, with that reason instead of "a Kiln update is needed".
enum class BuildRow : uint8_t { Ok, Changed, Unmapped, Unproven };
enum class Mapping : uint8_t { Mapped = 0, Unmapped = 1, Unproven = 2, Removed = 3 };  // KILN_REGISTRY_MAPPED ... REMOVED

// The conversions between a Kiln value and the game's (regmap/README.md).
inline constexpr const char* kConvs[] = {"int",     "float",   "bool",    "time",         "enum",          "flags",
                                         "ref",     "refList", "formula", "impactConfig", "list",          "stackCount",
                                         "inventoryWalk", "unlock", "optionalEnum", "component", "eventTime", "position", "flag",
                                         "configMap", "hasComponent", "nodeLinks", "toolWear", "knowledgeKind", "knowledgeRewards",
                                         "tooltipRow", "actionSpeed", "visibilityRange", "fishingCatchCount"};
// A Kiln-valued row (dev.32 round 3, G11b): no game member holds the value, a Kiln service does (items.toolWear: kiln.items'
// per-use debit through kiln.internal.toolwear); such a row has no paths. The conv names its one registry and back-end.
// attr-gear: items.attackSpeed (conv actionSpeed) is one too: kiln.combat's per-item action speed (kiln.internal.actionspeed).
// dev.33.37: creatures.visibilityRange (conv visibilityRange) is held by kiln.world.relevance.
inline bool is_kiln_valued(const std::string& conv) {
    return conv == "toolWear" || conv == "actionSpeed" || conv == "visibilityRange" || conv == "fishingCatchCount";
}
// attr-gear: a tooltip row's number format, as the game names it (keen::ImpactValueNumberFormat): Normal 0, Percentage 1, Duration 2,
// DurationMilliseconds 3, Float 4. false: not one of them.
inline bool row_format_of(const std::string& name, uint8_t* out) {
    static constexpr const char* kFormats[] = {"Normal", "Percentage", "Duration", "DurationMilliseconds", "Float"};
    for (uint8_t i = 0; i < 5; ++i)
        if (name == kFormats[i]) return *out = i, true;
    return false;
}
// A boot row with a live overlay (0.2.0-dev.32.3, cstock-live step 2; "live": "baseStock", storage.craftingStock): the boot
// back-end writes the value at the start as before (the template gains or loses its component, the game reads it there at the
// start: the row's own read; the join compares it), and a value set after the start reaches the game through a Kiln service
// instead (kiln-items' live crafting-stock overlay, kiln.internal.basestock), so the row may serve a now field and needs no
// joinedClient restart (check_routing's one exception).
inline constexpr const char* kLiveOverlays[] = {"baseStock"};
// The rows that have their overlay without naming it: regmap/common is bound to its lab proof (regmapDigest, a record of
// another common enables no row), so storage.craftingStock's row gains its "live" key with the next proof of regmap/common;
// until then load_common gives it here. regmap_check.py's LIVE_OVERLAY_ROWS is the same table.
struct LiveOverlayRow {
    const char* registry;
    const char* field;
    const char* overlay;
};
inline constexpr LiveOverlayRow kLiveOverlayRows[] = {{"storage", "craftingStock", "baseStock"}};

struct Row {
    std::string field;               // the Kiln field ("maxStack", "inputs[].count")
    std::vector<std::string> paths;  // the game's member paths from the entry's root (or the list element's)
    std::string conv;
    std::map<std::string, std::string> values;  // enum / flags: Kiln name -> the game's
    std::string formula, config, reason, evidence;
    // impactConfig with config "program" (dev.32, buffs.tick.interval): the config id the value is in, by the entry's Impact
    // program (the reference paths[1] names): the program's GUID (guid_text, lower case) -> "0x<8 hex>". An entry whose
    // program is not listed, or whose configurations lack that id, has no value of the field.
    std::map<std::string, std::string> programs;
    Read read = Read::Unknown;
    Backend backend = Backend::None;
    bool client_needs = false;
    // a raw map's row (dev.32 R2d, conv configMap): its mechanics are a mapping like any row's; what a key means is not proven
    // ("meaning": "unproven", always, with meaningReason in Kiln words). Only a configMap row has one.
    std::string meaning, meaning_reason;
    // a list row the boot back-end may give another length ("resize": true): it places the new list behind the copy's bytes,
    // as a resource patch's clear, append and replace do (boot_bridge.cpp); without it a list is written in place only
    bool resize = false;
    // a hasComponent row (dev.32 R3c, storage.craftingStock): the components a template must hold to be given its component
    // ("needs": an inventory for the crafting stock); the boot back-end refuses the entry otherwise. A Kiln-valued row of a
    // kind resources registry: the components a template must hold to have the value at all (fishing.catchCountFactor)
    std::vector<std::string> needs;
    // kind Resources: the one source type whose resources have this value ("resourceType"; empty: any); an entry of
    // another type reads it as null
    std::string resource_type;
    // a list row the back-end keeps sorted by this member of its elements ("sortBy": "item"): the game walks the list in
    // step with another one in that order (a spawn table's fish with a bait's boosts)
    std::string sort_by;
    // a boot row's live overlay ("live": "baseStock"; see kLiveOverlays): empty for every other row
    std::string live;
    // a ref row whose one path is a whole number, not a reference (EMBER Q1a, items.placedMaterial / placedTerrain:
    // "numRange": [lo, hi]): a number in it names the entry whose 32-bit id is the number minus lo, 0 (the game's empty cell)
    // and any other none; read-only
    bool num_range = false;
    uint32_t num_lo = 0, num_hi = 0;
    // attr-gear: the tooltip row an item field's value shows ("row": "0x<the row's locaId>", "format": the row's number format,
    // "signed": its isSigned, true when not given; "rowBase": the row shows the share above this base in percent,
    // round((v / base - 1) x 100), else the value as its format shows it): the live back-end writes the row where the item has it
    // and adds it where the item has none (an item config field, a tooltipRow field). 0: no row.
    uint32_t row_loca = 0;
    uint8_t row_format = 0;
    bool row_signed = true;
    double row_base = 0;
    // attr-gear: the field of the same registry this one is one value with ("sameAs": "drawTime" on chargeTime): the two map one
    // place; an edit of this field composes in that field's chain (the later edit wins, Conflicts names both), and a read of it
    // reads that field. Only a row whose target has no sameAs of its own.
    std::string same_as;
    RowState state = RowState::Mapped;
};

inline bool is_live_overlay(const Row& r) { return r.live == "baseStock"; }
inline bool live_overlay_row(const std::string& registry, const std::string& field, const std::string& overlay) {
    for (const LiveOverlayRow& o : kLiveOverlayRows)
        if (registry == o.registry && field == o.field && overlay == o.overlay) return true;
    return false;
}

struct EntrySource {
    std::string side = "both";  // process availability, separate from a field's personal/shared ownership
    EntryKind kind = EntryKind::Resource;
    std::string resource_type;  // the game's root type of the resource (kind Hooks: none)
    std::string array;          // kind Array: the member holding the entries
    std::string resource_guid;  // kind Single: the one resource
    std::string name, guid, id; // members: the debug name, the entry's GUID (empty: the resource's), the 32-bit id
    std::string unnamed;        // the stable name of an entry without one: printf over the id ("item_%08x") or the GUID text ("drops_%.8s")
    std::string name_from;      // drop tables: "<component type>.<member>" whose templates name the entry
    std::string key;            // loot: "items": the entry has the id of the items entry with the same 32-bit id; creatures:
                                // "templates": the id of the template with the same GUID
    std::string key_member;     // stations: with key "items", the member whose 32-bit item id names the entry (keyMember;
                                // empty: the entry's own id, as loot's)
    // creatures: the entries are the resources holding a component of one of these types (template roots), in order
    std::vector<std::string> with_component;
    // storage (dev.32 R3c): a template entry's Kiln traits by the components it holds ("traits": {"container":
    // ["InventorySetup"]}: the trait holds when the template holds one of them), so a selector's "has" names Kiln words only
    std::map<std::string, std::vector<std::string>> trait_components;
    // kind Arrays: the game sources of one registry's entries, in order, each the array member `array` of every resource of
    // its resourceType (in the archive's order). An entry is named by its source's "unnamed" pattern over a 32-bit key:
    // the element's own id member ("labels_%08x"), or, for an element without one, the smallest `used_by_id` among the
    // elements of the resource's `used_by_array` whose `used_by_index` points at it ("world_%.8s_%08x": the scene node of
    // the first chest that uses the table, which a game update does not move the way an index moves). The 32-bit number
    // of such an entry is element_num(); an element nothing uses has no stable name and is not an entry.
    // randomLoot: the creature/container label tables and the world's scene tables.
    // kind Resources: the sources are whole resources, each with its own resource_type, name, unnamed and with_component.
    // named_by: a resource of the source is named name_prefix + the name of an earlier source's entry whose member at that
    // path refers to it (a spawn table by its fishing spot), the smallest such name when several do.
    std::vector<EntrySource> sources;
    std::string used_by_array, used_by_index, used_by_id;  // a source without an id member: what names its elements
    std::string named_by, name_prefix;
};
// The registry's entries include resources of this root type (its one type; kind Resources: one of its sources').
inline bool holds_type(const EntrySource& e, const std::string& type) {
    if (e.kind != EntryKind::Resources) return e.resource_type == type;
    for (const EntrySource& s : e.sources)
        if (s.resource_type == type) return true;
    return false;
}
// The 32-bit number of an element without an id member (kind Arrays): FNV-1a over its resource's 16 GUID bytes (the game's
// byte order), mixed with its key (the used_by_id that names it). kiln.content's live registry and the stage's id table
// must agree on it.
uint32_t element_num(const uint8_t guid[16], uint32_t key);
// A kind Arrays entry's stable name from its source's pattern (see EntrySource::sources): "%08x" takes the key (the
// element's id, or the used_by_id that names it), "%.8s" the first 8 characters of the resource's GUID text (lower case).
std::string element_name(const EntrySource& source, uint32_t key, const std::string& guid_text);

struct RegistryMap {
    std::string registry;
    EntrySource entries;
    std::map<std::string, Row> rows;
};

struct Aliases {
    std::map<std::string, std::string> pinned;   // "<registry>|<guid>" -> Kiln id (renames and clash suffixes)
    std::map<std::string, std::string> removed;  // "<registry>|<Kiln id>" -> the game build that removed it
    bool is_removed(const std::string& registry, const std::string& id, std::string* build) const;
};

struct BuildRecord {
    std::string side, exe_sha256, game_build, steam_build, proof;
    // the regmap/common the record was proven on (kilnctl regproof: sha256 over "<file name>\n<sha256 of its bytes>\n" per
    // common file in name order); a record whose digest is not the deployed common's enables no row (review2 S1)
    std::string regmap_digest;
    bool verified = false;
    // written by kilnctl regproof --mark into this server's own Kiln folder ("markedLocally"), not shipped by Kiln: when
    // regmap/common changes under it, the fix is a new proof on this server, not a Kiln update (review3 S4)
    bool marked_locally = false;
    // "lab" (kilnctl regproof on lab evidence), "mirror" (a client record from a lab-proven server record), "carry"
    // (exact layouts, reads only; pr-b5), empty in a record from before provenBy
    std::string proven_by;
    std::map<std::string, BuildRow> rows;      // "<registry>.<field>"
    std::map<std::string, std::string> reasons; // "<registry>.<field>" -> why an unproven row is not proven (Kiln words)
    std::map<std::string, std::string> meaning; // dev.32 R2d: "<registry>.<field>" -> a raw map's "unproven: <why>" (its meaning)
    std::map<std::string, uint32_t> layouts;   // root type -> the reflection's layout hash on this build
    Aliases aliases;
    uint64_t template_advisory_at = 0;  // optional client warning, never a limit on template creation
};

// 0.2.0-dev.33.3 J1: Kiln's explicit evidence that a game build never reads a field (regmap/notread.json, beside common/ and
// outside its digest, so it never changes which rows a record enables). One row per exact "<registry>.<field>" (never a
// pattern: hits and tooltips read different perks.damage shares), naming the exes (SHA-256, either side) whose own
// static evidence found no reader. It only explains a refusal: the field stays unproven and every edit of it is refused.
struct NotRead {
    std::vector<std::string> exes;  // lower-case SHA-256 of each exe the evidence holds for
    std::string evidence;           // where the evidence is (docs/re section, scan), in Kiln words
};
// regmap/notread.json: {"notRead": 1, "rows": {"<registry>.<field>": {"exes": [...], "evidence": "..."}}}. A malformed row
// is left out and named in *errs; a malformed file gives no rows.
bool load_not_read(const json& doc, std::map<std::string, NotRead>* out, std::vector<std::string>* errs);

struct RegMap {
    std::map<std::string, RegistryMap> registries;
    std::map<std::string, NotRead> not_read;  // regmap/notread.json (load_dir); empty without one
    BuildRecord build;
    bool has_build = false;
    std::string side, exe_sha256;  // the running game's (load_dir), named when there is no record for it
    std::string common_digest;     // the deployed regmap/common's digest (load_dir), as the record's regmapDigest is made
    // files in regmap/common that are not a registry's own <registry>.json (a copy left beside one, a file that does not
    // read as a regmap): they change the digest, so the record enables nothing; the fix is removing them or a repair
    std::vector<std::string> stray_common;
    // the record of the running exe is verified AND was proven on the deployed regmap/common: only then can a row apply
    bool verified() const { return has_build && build.verified && build.regmap_digest == common_digest; }
    // The state of a field on this build and, unless Mapped, the reason an edit of it is refused (BRIEF 6.2: it names the field
// and the game build and ends "; this edit was not applied"). Without a verified record for the running exe every field is
// Unproven: Kiln never writes a field it has not proven on that exact build.
    Mapping mapping(const std::string& registry, const std::string& field, std::string* reason) const;
    // J1: true only when the running exe has Kiln's explicit no-reader evidence for the field (not_read names this exe)
    // AND its record is verified on the deployed common AND both the common row and the record's row are unproven: a
    // mapped, unmapped or changed row, an unverified or other-common record, and a field the evidence does not name for
    // this exe keep their own reason. *evidence gets the row's evidence text.
    bool not_read_here(const std::string& registry, const std::string& field, std::string* evidence) const;
    // Why this build's verified record keeps a field off, in the words mapping() puts in an edit's refusal (Kiln words, for mod
    // authors): the record's own reason for an unproven, unmapped or changed row, else the common row's while the record has the
    // row ok. Empty for a field that applies, a row no reason is recorded for, and a build without a verified record.
    std::string row_reason(const std::string& registry, const std::string& field) const;
    // True when the row is mapped and marked read "never": Kiln takes the edit and logs once per field in kiln.log.
    bool field_never_read(const std::string& registry, const std::string& field) const;
};

// One regmap/common/<registry>.json. Rows that are malformed are left out and named in *errs.
bool load_common(const json& doc, RegistryMap* out, std::vector<std::string>* errs);
// One regmap/<side>/<exe sha256>.json.
bool load_record(const json& doc, BuildRecord* out, std::vector<std::string>* errs);
// <dir>/common/*.json and <dir>/<side>/<exe sha256>.json (has_build false when there is no record for that exe). A row that
// breaks the routing rule (check_routing) is loaded as unproven, its reason the rule it breaks, and named in *errs.
bool load_dir(const std::string& dir, const std::string& side, const std::string& exe_sha256, RegMap* out, std::vector<std::string>* errs);

// Build packs (docs/kiln/build-packs.md, since 0.2.0-dev.32.15): how far a record of the running exe is proven, for which
// record stands in for which. Lab-proven over carry over nothing:
//   3  marked on this server from its own lab proof (markedLocally, not carry): never replaced by a pack's or an install's;
//   2  lab or client mirror (a verified record without provenBy too: every record before carry was one);
//   1  carry (pr-b5's exact-layout record: reads only);
//   0  nothing: no record, unverified, or proven on another regmap/common (it would enable no row); from a pack, also a
//      provenBy this Kiln does not know.
int record_rank(const BuildRecord& r, const std::string& common_digest, bool from_pack);
// load_dir with the active build pack's regmap folder (<pack>/regmap; empty: none, the same as load_dir): the pack's
// record of the exe stands in for <dir>'s when it ranks the same or better and above 0 (record_rank; a pack's never ranks
// 3), and a worse one, or one that does not read, is kept aside: not applied. Either way one line in *errs says which.
bool load_dir(const std::string& dir, const std::string& side, const std::string& exe_sha256, const std::string& pack_dir, RegMap* out,
              std::vector<std::string>* errs);

// The routing rule against the generated schema (schema.g.h): one line per row that breaks it, or names a field the schema
// does not have.
std::vector<std::string> check_routing(const RegistryMap& m);

// ---- ids (D3) ----
struct GameEntry {
    std::string guid;                     // its GUID as text (lower case)
    std::string name;                     // its debug name ("" when it has none)
    uint32_t id = 0;                      // its 32-bit id
    std::vector<std::string> named_by;    // drop tables: the stable names of the templates that use it
    uint32_t key = 0;                     // the 32-bit item id a "key": "items" source names it by (keyMember; else id)
};
// The Kiln ids of a registry's game entries, given in the archive's order: a pinned id first; else game:<stable name>,
// where the stable name is the debug name in lower case (an unnamed entry: the source's "unnamed" pattern; a drop table:
// the first of its templates' names in ordinal order). The entry that holds a name first keeps it; a later one with the
// same name (also in another case) gets "~<first 8 hex digits of its GUID>", more digits while that is taken.
// by_item_id: the items registry's ids by 32-bit item id (loot: the entry's own id; stations: its keyMember, the item that
// builds it; an entry whose item no items entry has, or none, falls back to the name rules); by_key_guid: the keyed registry's
// ids by GUID (lower case; creatures take their template's id). A registry whose source names a "key" takes the keyed id by
// GUID first, else by 32-bit id.
// A name outside the id grammar (spaces, apostrophes, non-ASCII bytes) has each such character as '_' and is named in
// *notes (the record pins it); so is a second loot entry for one item. Removed ids (aliases.removed) are never given again.
std::vector<std::string> assign_ids(const std::string& registry, const EntrySource& src, const Aliases& aliases,
                                    const std::vector<GameEntry>& entries, const std::map<uint32_t, std::string>* by_item_id,
                                    std::vector<std::string>* notes = nullptr, const std::map<std::string, std::string>* by_key_guid = nullptr);

// The one id grammar (tools/registrygen KILN_ID, C# RegistryId, the data section's schema): <namespace>:<name>, namespace
// [a-z0-9][a-z0-9_.-]*, name [a-z0-9_.-]+, then optionally a clash suffix "~" and 8 to 32 lower-case hex digits.
bool is_kiln_id(const std::string& id);

}  // namespace kc::registry::map
