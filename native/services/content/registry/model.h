// SPDX-License-Identifier: MIT
// kiln.content registry stage: the model (registry P1 slice S5; P1-PLAN.md sections 4.2, 6, 9.2, 9.3 and 9.4).
//
// The base of a start's registry stage as Kiln ids and Kiln fields, read once from a Source (the base view's backings):
//   live      kiln.assets' bytes at resources-ready (boot_archive_view.h LiveView: it keeps a hash of every byte string it
//             served, for the digest), decoded through the game's reflection (gd::resolve, gd::node_json);
//   tree      a view of decoded values (the boot snapshot, or the committed generation in a kiln-backend start).
// Both give each member as the same JSON (leaf_json / node_json's forms: numbers, true/false, the game's enum names, GUID
// text with "none" for none, seconds for keen::Time), so one decoder turns them into Kiln values through the regmap's rows
// (regmap/README.md: int .. inventoryWalk; formulas through formulas.h with the balance registry's gear constants).
//
// Lazy: a registry's entries (name, GUID, 32-bit id, place) are listed the first time something needs that registry (an
// edit, a reference into it, the id table), and a field is decoded the first time it is asked for. The ids are D3's
// (regmap.h assign_ids over the entries in the archive's order). What the stage needs is decoded before compose (needs_of);
// then release() lets the source go, so the stage does not hold a second copy of the game's data for the whole start.
// Plain data in and out: the game is reached only through the Source; no lock (one stage thread).
#pragma once
#include <array>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <vector>

#include "../../../core/src/services/boot_archive_view.h"
#include "compose.h"
#include "game_texts.h"
#include "regmap.h"

namespace kc::registry::model {

// Bumped whenever the model or its reading of the regmap could give other Kiln values for the same bytes: part of every
// cache key next to the base digest (P1-PLAN section 6: the digest names the data, not the decoder).
inline constexpr const char* kDecoderVersion = "kiln-model 5";  // 5: keep ordered startup reward edits in cached plans
// rel322: a member path ending with it reads the member's own bytes, a JSON array of byte values (at most liveconv::kMaxBytes), where
// the source holds bytes (the live bytes, bytes_member); a decoded tree has none. The unlock row reads its requirement so.
inline constexpr const char* kRawBytes = "#bytes";
// An impactConfig row's config naming the entry's one whole-number or fractional configuration, the value its tooltip shows
// (perks.value: its id differs per perk), not one config id (regmap/README.md).
inline constexpr const char* kShownConfig = "shown";
// An impactConfig row's config naming the config by the entry's Impact program (dev.32, buffs.tick.interval): the row's
// "programs" maps each program Kiln knows to the config id its value is in; paths are [the configurations, the program].
inline constexpr const char* kProgramConfig = "program";

// Where an entry's data is: a resource, or one element of a resource's array member.
struct Place {
    KilnAssetKey key{};
    std::string type;      // the resource's root type ("keen::ItemInfo")
    std::string array;     // the member holding the entries (kind array), else empty
    int32_t element = -1;  // the element (kind array)
};

class Source {
   public:
    virtual ~Source() = default;
    virtual const char* name() const = 0;  // "live", "snapshot", "committed", a test's
    // Every resource of a type, in the archive's order (the game's, then new ones).
    virtual bool list(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why) = 0;
    // How many elements the array member of a place's resource holds.
    virtual bool count(const Place& p, size_t* n, std::string* why) = 0;
    // The member at path below the place's root (the resource, or its element), as JSON. false + *why: no such member here.
    virtual bool member(const Place& p, const std::string& path, json* out, std::string* why) = 0;
    // Whether path below the place's root resolves to a member, without building JSON.
    virtual bool has_member(const Place& p, const std::string& path, std::string* why) {
        json j;
        return member(p, path, &j, why);
    }
    // When path below the place's root resolves to a readable array, its element count without building element JSON.
    virtual bool list_size(const Place& p, const std::string& path, size_t* n, std::string* why) {
        json j;
        if (!member(p, path, &j, why) || !j.is_array()) return false;
        *n = j.size();
        return true;
    }
    // For raw edits of enum members: the enum's reflected value names when this source has reflection.
    // Unknown: this source has no reflection metadata (decoded tree); NotEnum: reflected and not an enum; Enum: *out populated.
    enum class EnumLookup : uint8_t { Unknown, NotEnum, Enum };
    virtual EnumLookup enum_names(const Place&, const std::string&, std::vector<std::string>*) { return EnumLookup::Unknown; }
    // The base view's digest of what was read (empty: none).
    virtual std::string digest() = 0;
    // Every resource read so far (with its type), and a read of one without decoding it (the cache's check: the digest
    // then covers the same bytes the cached base was decoded from).
    virtual std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const = 0;
    virtual bool touch(const KilnAssetKey& key, const std::string& type, std::string* why) = 0;
    // SHA-256 (32 raw bytes) of one resource's current bytes/tree, loading it into the view so digest() covers it.
    virtual bool resource_hash(const KilnAssetKey& key, const std::string& type, std::array<uint8_t, 32>* out, std::string* why) {
        (void)key;
        (void)type;
        (void)out;
        if (why) *why = "per-resource hash unsupported";
        return false;
    }
    // The reads are over: what the source holds for them is let go (later reads fail).
    virtual void release() = 0;
};

// kiln.assets' bytes through a base view that serves bytes (LiveView), decoded through the game's reflection. list(type
// hash) lists a type's keys (kiln.assets resource_list).
using Lister = std::function<bool(uint32_t type_hash, std::vector<KilnAssetKey>* out)>;
// Every lore note of the game's data: the journal's lore pages (a collection with a lore category that is no tutorial), in
// the journal's order, then each template with a LoreReading whose title and body pair is no journal page, by template
// name. Ids through assign_ids (a build's pins hold). places (optional): where each one is. false + *why: not readable.
bool lore_notes(Source& src, const map::Aliases& aliases, std::vector<LoreNote>* out, std::vector<Place>* places,
                std::vector<std::string>* notes, std::string* why);
std::unique_ptr<Source> live_source(kiln::boot_view::BaseView& view, Lister list);
// A base view that serves decoded trees (kiln.boot's query "resource:<guid>/<type hash>/<part>"); list_tree lists a type.
using TreeLister = std::function<bool(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why)>;
std::unique_ptr<Source> tree_source(kiln::boot_view::BaseView& view, TreeLister list);

struct Entry {
    std::string id;    // the Kiln id
    std::string guid;  // GUID text, lower case ("" when it has none)
    std::string name;  // the debug name as the game has it
    uint32_t num = 0;  // the game's 32-bit id
    uint32_t key_member = 0;  // optional keyMember item id (stations)
    Place place;
    std::vector<std::string> named_by;  // drop tables: the stable names of the templates that use it
};

// What the stage needs decoded before compose.
struct Need {
    bool all = false;                                          // every field of every registry (a stage callback may read any)
    std::map<std::string, std::set<std::string>> fields;       // registry -> Kiln fields
    std::map<std::string, std::set<std::string>> whole;        // registry -> entries whose every field is needed ("like")
    std::map<std::string, std::set<std::string>> raw;          // registry -> raw member keys (the Advanced tier)
    std::set<std::string> traits;                              // registries whose traits a selector names
    // EMBER #10: registry -> the template components a selector's has / hasNot names ("component:<kind>", the kind's Kiln name as
    // the template view names it): a template entry gets the trait "component:<kind>" for each of them it holds
    std::map<std::string, std::set<std::string>> components;
    std::set<std::string> registries;                          // registries named at all
};
// A selector's trait that names a template component ("component:inventoryCraftingStock"): the kind's name, else "".
std::string component_trait_kind(const std::string& trait);
// What these batches name: their fields (and an element's list), where keys, like entries, raw keys, traits; and, when an
// entry is removed or added (a reference to it can go bad), every reference field of the schema (compose's reference check).
Need needs_of(const Schema& schema, const std::vector<ModInput>& mods);

class Model {
   public:
    Model(Source& src, const map::RegMap& rm, const Schema& schema);
    ~Model();
    Model(const Model&) = delete;
    Model& operator=(const Model&) = delete;

    // A registry's game entries, in the archive's order (the registries it depends on are listed first). null + *why.
    const std::vector<Entry>* entries(const std::string& registry, std::string* why);
    const Entry* find(const std::string& registry, const std::string& kiln_id);
    // One Kiln field of entry #i, decoded once. nullopt + *why.
    std::optional<Value> value(const std::string& registry, size_t i, const std::string& field, std::string* why);
    // The Advanced tier: the member at raw key of entry #i (resolved once), typed by its value.
    std::optional<RawMember> raw(const std::string& registry, size_t i, const std::string& key, std::string* why);

    // The base for compose: every registry need names (with its removed-by-ledger ids), the fields need names decoded, the
    // raw members need names resolved (BaseModel::raw answers from them after release(), and after the model is gone: it
    // shares them, with the members a later fill reads), raw_cover from the regmap rows.
    void fill(const Need& need, BaseModel* out);

    // The id table of every registry listed so far: "<registry>|<kiln id>" -> GUID text / 32-bit id (lane D's live back-end).
    void id_table(std::map<std::string, std::string>* ids, std::map<std::string, uint32_t>* nums) const;
    // Lists every registry the per-build id table holds: the schema's and the reference tables R1's references name
    // (templates, perks, input categories), whatever was decoded so far. Entries only: no field is decoded.
    void list_all();
    // The same as kiln.content writes it at start (never into the repository): {"format":1, "side", "exeSha256", "decoder",
    // "registries": {"<registry>": {"<guid or #<num>>": "<kiln id>"}}}.
    json id_table_json() const;

    const map::RegMap& regmap() const;
    const Schema& schema() const;
    std::string digest() { return src_.digest(); }
    std::vector<std::pair<KilnAssetKey, std::string>> keys_read() const { return src_.keys_read(); }
    const char* source_name() const { return src_.name(); }
    std::set<std::string> decoded() const;  // "<registry>.<field>" decoded so far
    // Notes for kiln.log, each once: names outside the id grammar, references that name no entry, rows that do not decode.
    std::vector<std::string> take_notes();
    // The entries behind fill's per-field notes ("<registry>.<field> has no value in N of M entries"), for kiln.log at debug
    // level: one reason per entry it read the field of without a value. A reason of the field itself (no regmap row), the
    // same for every entry, is the note's alone.
    std::vector<std::string> take_details();
    // The reads are over: the source lets its bytes go; decoded values stay.
    void release();
    // The balance registry's gear constants (formulas.h constants_of), from the base.
    std::map<std::string, double> balance_constants();

    // Inspection and incremental seeding helpers for the per-resource base cache (base_parts).
    std::vector<std::string> built_registries() const;
    const std::vector<Entry>* cached_entries(const std::string& registry) const;
    bool is_unavailable(const std::string& registry) const;
    bool has_balance_constants() const;
    const std::map<std::string, double>* cached_balance_constants() const;
    const std::map<std::string, std::vector<std::pair<KilnAssetKey, std::string>>>& name_from_refs() const;
    void seed_entries(const std::string& registry, std::vector<Entry> entries, bool unavailable = false);
    void seed_balance_constants(std::map<std::string, double> constants);
    void seed_decoded(const std::set<std::string>& decoded);
    void fill_selected(const std::string& registry, const Need& need, const std::vector<size_t>& indices,
                       std::vector<BaseModel::Entry>* decoded_entries,
                       uint32_t progress_base = 0, uint32_t progress_span = 0);
    void fill_registry_meta(const std::string& registry, BaseModel* out);
    void attach_raw_resolver(BaseModel* out);

   private:
    const std::map<std::string, double>& balance_constants_ref();
    // dev.32 R2d: the keys of an entry's raw map that are a named field's place there (BaseModel::Entry::covers)
    void map_covers(const map::RegistryMap& rm, const Place& place, const std::string& map_field, const Value& map,
                    std::map<std::string, std::string>* covers, bool adds_keys = false);
    struct Impl;
    std::unique_ptr<Impl> d_;
    Source& src_;
};

// Builtin reference-only entry source ("templates", "perks", "inputCategories"), or nullptr.
const map::EntrySource* builtin_entry_source(const std::string& registry);

// Per-resource identity metadata extracted from one EntryKind::Resource resource (matching Model::entries()).
struct ResourceIdentity {
    bool included = true;  // matched with_component (always true when with_component is empty)
    std::string guid;      // lower-case GUID text
    std::string name;      // debugName / name
    uint32_t num = 0;      // 32-bit id
    uint32_t key_member = 0;
    std::vector<std::pair<std::string, std::string>> name_from_refs;  // name_from -> lower-case referenced GUID
};
bool read_resource_identity(Source& src, const map::EntrySource& es, const KilnAssetKey& key,
                            const std::vector<std::string>& name_from_paths, ResourceIdentity* out, std::string* why);

// The GUID of an entry a mod adds (P1-PLAN 9.2): UUIDv5 of Kiln.Blocks' namespace 6f6d2a44-53c1-5c52-9d51-0a3c6e1f2b77 and
// "registry:<registry>:<kiln id>", as GUID text. Fixed forever (saves keep it).
std::string added_guid(const std::string& registry, const std::string& kiln_id);

// ---- the boot back-end's writes (balance: restart fields) ----
// A Kiln value of field f (its regmap row) as the game's member writes: (member path from the entry's root, JSON value for
// gd::parse_leaf), only where it differs from below (the value under the registry's rows). false + *why: it cannot be
// written there (a list whose length would change, a conversion the boot back-end does not write).
bool encode(const map::RegistryMap& reg, const map::Row& row, const FieldSpec& f, const Value& v, const Value& below,
            std::vector<std::pair<std::string, json>>* writes, std::string* why, const std::string& side = {});
// One plain Kiln value (spec: its field, or a list's element field) as the JSON gd::parse_leaf takes for the row's member:
// enum names through the row's values, numbers, bools, a time's seconds, a position's metres as the game's 32.32 fixed point.
// false + *why: not a value the boot back-end writes (another conversion, not a number).
bool encode_leaf(const FieldSpec& spec, const map::Row& row, const Value& v, json* out, std::string* why);
// The values of a "hooks" registry (regmap entries kind hooks): the game's own value of each Kiln hook by the name a row's path
// gives ("altarCap"), as the model reads a member (limits.cpp sets it in kiln-content.dll from the game's code; host tests set
// their own). Unset: such a registry's fields have no value ("Kiln's hooks are not here").
using HookValueFn = std::function<bool(const std::string& name, json* out, std::string* why)>;
void set_hook_values(HookValueFn fn);
// The place of a hooks registry's one entry: no resource (its key is all zeros), this type name.
inline constexpr const char* kHooksType = "kiln:hooks";
// A position (conv "position"): the game keeps a world position's axis as a signed 64-bit 32.32 fixed-point number of metres.
constexpr double kPositionUnit = 4294967296.0;  // 2^32: one metre
// The decoder alone, over a member getter (paths from the root the row's paths start at): what the boot back-end reads back
// from the copy after the old documents. refs: a reference's Kiln id from (registry, GUID text, 32-bit id); may be empty.
using MemberFn = std::function<bool(const std::string& path, json* out, std::string* why)>;
// A member of a resource's bytes (data, len) of the root type named type, through the game's reflection, as the live source
// gives it: the boot back-end reads a copy back with it.
bool bytes_member(const void* data, size_t len, const std::string& type, const std::string& path, json* out, std::string* why);
// Where the one member at path of such bytes lies (client-only step 3, the offline client proof): its offset from the bytes'
// start and its type's size. false + *why.
bool bytes_span(const void* data, size_t len, const std::string& type, const std::string& path, size_t* offset, size_t* size, std::string* why);
using RefFn = std::function<std::optional<std::string>(const std::string& registry, const std::string& guid, uint32_t num)>;
std::optional<Value> decode(const map::RegistryMap& reg, const map::Row& row, const FieldSpec& f, const MemberFn& get, const RefFn& refs,
                            const std::map<std::string, double>& balance, std::string* why, const std::string& side = {});

}  // namespace kc::registry::model
