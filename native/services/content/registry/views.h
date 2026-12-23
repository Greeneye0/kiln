// SPDX-License-Identifier: MIT
// kiln.content registry views (dev.32 J1, BRIEF R4 / P5): one typed view over every registry and every other resource type
// the game has, under Kiln names.
//
// A view is a set of entries (Kiln ids) with Kiln fields. Two kinds:
//  - stable:   a registry (schema/registry/<registry>.json, generated into schema.g.h): its schema fields, written and proven
//              as the registry is (kiln.registry, kiln.registry.live). The view only reads through it.
//  - advanced: any other resource type of the game, derived from the game's reflection on this build: the view's name from
//              the type's name ("keen::NpcDialogResource" -> "npcDialog"), each field's name from its member's ("rewardItems"
//              -> "rewardItems"), lower camel case. The names start as the game's on the first build Kiln maps and are Kiln's
//              from then on: regmap/views.json (the alias table, Kiln's part like the rest of regmap/) keeps a view's or a
//              field's Kiln name when a game update renames the type or the member, and marks a member a build removed. Read
//              only in this release; "verified per game build" (D5 Advanced): a field is there when its member resolves on the
//              running build's reflection, and a field that does not (no such member, a kind the view cannot read) is refused
//              per entry with a reason in Kiln words.
// The game's type and member names never leave this layer: the public surface (kiln.registry.view, Kiln.Registry's views)
// names views, ids and fields only. A field a registry row maps one to one names that row (coveredBy), so a mod can move to
// the stable tier.
// Plain data in and out: the reflection comes in as TypeDesc (rbytes::describe over the game's types, or a test's), values as
// the JSON rbytes::member gives. No game memory, no service table, no lock.
#pragma once
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string>
#include <vector>

#include "ir.h"
#include "json_text.h"
#include "nlohmann/json.hpp"
#include "regmap.h"

namespace kc::registry::views {

using json = nlohmann::json;

// ---- the game's reflection, as plain data ----

enum class TypeKind : uint8_t { Bool, Int, Float, Enum, Flags, Time, Guid, Ref, Text, Struct, List, Variant, Optional, Configs, Other };

// One type, depth-limited (a struct that reaches itself through a list stops at the limit as Other). Leaves are what gd::leaf_of
// calls leaves: a struct of one scalar (keen::HashKey32, ids) is that scalar.
struct TypeDesc {
    std::string name;  // qualified ("keen::QuestResource"): Kiln's part
    TypeKind kind = TypeKind::Other;
    uint32_t hash = 0;
    std::vector<std::pair<std::string, std::shared_ptr<const TypeDesc>>> fields;  // Struct: members, base chain first
    std::shared_ptr<const TypeDesc> element;                                      // List: the element
    uint32_t fixed = 0;                     // List: a static array's length (0: a blob array)
    std::vector<std::string> values;        // Enum, Flags: the game's value names, in order
    std::string target;                     // Ref: the referenced type when the reflection names it ("keen::ItemInfo")
    // Variant (dev.32 J1d): the kinds of value it can hold, every struct type of the build whose base chain reaches the variant's
    // base (qualified name, hash): Kiln's part. Their members are described when a kind's fields are first needed (describe()).
    std::vector<std::pair<std::string, uint32_t>> kinds;
    // A leaf that is a struct of one scalar (gd::leaf_of: SphereColliderShape {radius} is its radius): that member's name, so a
    // registry row that names the member ("shape.radius") covers the leaf ("shape"; dev.32 J1d). Kiln's part.
    std::string leaf_member;
};

// ---- the alias table: regmap/views.json ----

// {"views": 1,
//  "types":   {"<kiln view>": "<qualified type>"},                    a view whose type the game renamed keeps its name
//  "fields":  {"<kiln view>": {"<kiln field>": "<member path>"}},     a field whose member the game renamed or moved
//  "removed": {"<kiln view>": {"<kiln field>": "<game build>"}},      a member a game build removed: refused, never reused
//  "values":  {"<kiln view>": {"<kiln field>": {"<kiln value>": "<game value>"}}},  an enum's or flags' value the game renamed
//             keeps its Kiln name (dev.32 J1b); a pinned name whose value this build lacks is never given to another value
//  "kinds":   {"<kiln view>": {"<variant field>": {"<kiln kind>": "<qualified type>"}}},  a kind of value whose type the game
//             renamed keeps its Kiln name (dev.32 J1d); a pinned kind whose type this build lacks is refused, never given to another
//  "ids":     {"pinned": {"<view>|<guid>": "<kiln id>"}, "removed": {"<view>|<kiln id>": "<game build>"}}}
// A field's Kiln path in "fields", "removed", "values" and "kinds" may name a kind of a variant field ("components[lifeTime].life",
// its member path "components[keen::ecs::LifeTime].lifeTime"): the rows of that kind's fields.
// Deltas only (identifiers, never a list of the game's names or values; ruling 2026-11-20): an empty table is a valid one, and
// every name without a row is the one derive() gives.
struct Aliases {
    std::map<std::string, std::string> types;
    std::map<std::string, std::map<std::string, std::string>> fields, removed;
    std::map<std::string, std::map<std::string, std::map<std::string, std::string>>> values;  // view -> field -> Kiln value -> game value
    std::map<std::string, std::map<std::string, std::map<std::string, std::string>>> kinds;   // view -> variant field -> kind -> type
    map::Aliases ids;
};
bool load_aliases(const json& doc, Aliases* out, std::vector<std::string>* errs);

// ---- names ----

// A Kiln name segment from a game name: lower camel case over [A-Za-z0-9] (other characters break words), a leading "m_" left
// out, a leading digit after "n" ("2d" -> "n2d"); "" for a name with no letter or digit. Matches registrygen's NAME rule.
std::string kiln_name(const std::string& game);
// A type's view name: its last namespace part without a "Resource" suffix, as kiln_name ("keen::NpcDialogResource" ->
// "npcDialog", "keen::ecs::TemplateResource" -> "template"). The namespaced form ("ecsTemplate") is what a clash falls back to.
std::string view_name(const std::string& qualified, bool namespaced = false);

// ---- views ----

// Variant (dev.32 J1d): a member that holds one of several kinds of value (a template's components, a sequence's events, a
// collider's shapes). Its kinds are Kiln names ("lifeTime"), each with fields of its own (a KindView); a path names one kind
// with a selector: "components[lifeTime].lifeTime" (a list: the first element of that kind; "[lifeTime#1]" the second),
// "shape[sphere].radius" (one member). A list of them has element Variant.
enum class FieldKind : uint8_t { Int, Float, Bool, Enum, Flags, Time, Id, Text, List, Struct, Unread, Variant };
const char* kind_name(FieldKind k);

// One kind of value of a variant field: its Kiln name, its type (Kiln's part).
struct Kind {
    std::string name;
    std::string type;
    uint32_t hash = 0;
};

// A registry row that maps one element of a field's generic row (dev.32 J1d): an index ("components[level].dataStorage[0]" is
// creatures.level) or a kind's k-th element; the row's path with those indices and kinds is "at".
struct Cover {
    std::string at;      // the Kiln path with indices ("components[level].dataStorage[0]")
    std::string by;      // "creatures.level"
    bool exact = false;  // the same number or true/false (as ViewField::exact)
    bool entry = false;  // the registry's entries are this view's entries (a resource registry of the view's type): an edit
                         // through the view edits that entry
    bool writable = false;  // exact, entry, and the registry field takes edits (mark_writable)
};

struct ViewField {
    std::string path;      // Kiln path ("rewardItems[].count"); a list's elements are "<list>[]" rows of their own
    std::string game;      // the member path ("rewardItems[].count"): Kiln's part, never shown
    FieldKind kind = FieldKind::Unread;
    FieldKind element = FieldKind::Unread;  // List: its elements' kind (Struct: their fields are rows "<list>[].<leaf>")
    std::vector<std::string> values;        // Enum, Flags: Kiln names, in the game's order
    std::vector<std::string> game_values;   // ... and the game's names they stand for (Kiln's part)
    std::string ref;       // Id: the view its ids name (catalog(); "" when no view has the target type)
    std::string ref_type;  // Id: the referenced type, when the reflection says (Kiln's part)
    bool read_only = true; // advanced fields: always (this release); stable fields: the schema's
    bool map = false;      // stable: FieldType::Map (raw map: "<field>.0x<8 hex digits>" reads one key)
    bool removed = false;  // the alias table says a game build removed its member: refused per entry
    std::string reason;    // why it is not readable (Unread, removed), in Kiln words
    std::string covered_by;  // "items.maxStack": a registry field over the same member (stable tier); of several, the one-to-one
                             // one, else the one whose own member it is (never a formula that only reads it)
    bool exact = false;      // ... the same number or true/false (false: a formula, an enum's own names, another conversion)
    bool entry = false;      // ... and that registry's entries are this view's (Cover::entry): an edit through the view edits it
    std::string leaf_member; // TypeDesc::leaf_member of a leaf (Kiln's part)
    // dev.32 J1d
    std::vector<Kind> kinds;  // Variant, or a List of Variant: its kinds, in the type graph's order (named by name_kinds)
    std::map<std::string, std::string> kinds_refused;  // a kind name two of its types derive, a pinned kind whose type is gone: why
    std::vector<Cover> covers;  // rows that map one element of this row (an index, a kind's k-th): never the whole row
    const Kind* kind_named(const std::string& name) const;  // by Kiln name; nullptr: none (kinds_refused may say why)
    const Kind* kind_typed(const std::string& type) const;  // by qualified type
    bool variant() const { return kind == FieldKind::Variant || (kind == FieldKind::List && element == FieldKind::Variant); }
};

struct View {
    std::string name;
    bool stable = false;   // a registry
    std::string type;      // advanced: the root type (Kiln's part)
    uint32_t type_hash = 0;
    std::string name_member;  // advanced: the member that names entries ("debugName", "name"); "" = unnamed (GUID form)
    std::vector<ViewField> fields;
    bool truncated = false;   // more fields than kMaxFields: the rest are left out (named in the catalog)
    std::string entry_view;   // stable: the advanced view whose entries are this registry's entries (a resource registry of that
                              // view's type: impacts, creatures and storage are templates), "" when none (dev.32 J1d)
    uint32_t parts = 0;       // advanced: the highest part number + 1 of its resources, for the build's catalog file (review of J1d)
    std::string id_registry;  // advanced: the registry whose ids are this view's ("templates": Kiln's table of every template, which
                              // impacts, creatures and storage are keyed by); its record pins name the view's ids (review of J1d)
    const ViewField* field(const std::string& kiln_path) const;  // "a[3].b" reads as "a[].b"
};

// The fields of one kind of a variant field (dev.32 J1d), from the view's root: "components[lifeTime].lifeTime" (Kiln path),
// "components[keen::ecs::LifeTime].lifeTime" (member path, Kiln's part; a single variant member's kind "shape[=keen::Sphere]").
// Derived when first needed (a template's components have 687 kinds on the current server build; a read names one).
struct KindView {
    std::string view;    // the view's name
    std::string field;   // the variant field's generic Kiln path ("components")
    Kind kind;
    std::string prefix;       // "components[lifeTime]"
    std::string game_prefix;  // "components[keen::ecs::LifeTime]"
    std::vector<ViewField> fields;
    bool truncated = false;
    const ViewField* field_at(const std::string& kiln_generic) const;
};

constexpr size_t kMaxFields = 4096;  // fields of one advanced view (a template-sized type has a few hundred)
constexpr int kMaxDepth = 8;          // nested structs and lists below the root

// The fields of one advanced view of a resource type: every member below the root, named, with the alias table's renames and
// removals, the registries' rows that cover them (rm may be null), in member order.
View derive(const TypeDesc& root, const std::string& name, const Aliases& aliases, const map::RegMap* rm);
// dev.32 J1d: the fields of kind k of the variant field `variant` of view v, from the kind's type t (describe()): every member
// below it, named, with the alias table's rows under the kind's prefix, the rows that cover them (rm may be null).
KindView derive_kind(const View& v, const ViewField& variant, const Kind& k, const TypeDesc& t, const Aliases& aliases, const map::RegMap* rm);
// The generic form of a Kiln path: an index "[2]" is "[]", a kind's "[lifeTime#1]" is "[lifeTime]".
std::string kind_generic(const std::string& kiln_path);
// An advanced field an edit can take through the view (dev.32 J1d): one the registry field covering it maps one to one (exact),
// over the registry's own entries (entry), and the schema lets edit (not readOnly): read_only false, and each such cover writable.
void mark_writable(std::vector<ViewField>* fields, const Schema& schema);
// The last kind selector of a generic Kiln path: "a[x].b[y].c" -> variant "a[x].b", kind "y", rest "c" (rest "" when the path
// ends at the selector). false: no kind selector.
bool last_kind(const std::string& generic, std::string* variant, std::string* kind, std::string* rest);
// A kind selector's name and which of that kind: "lifeTime#1" -> ("lifeTime", 1), "lifeTime" -> ("lifeTime", 0); false: a malformed "#".
bool kind_selector_of(const std::string& selector, std::string* name, uint32_t* nth);

// The catalog: every registry of the schema (stable) and every resource type given (advanced), named. The alias table's "types"
// rows name their types first (a pinned name whose type the build lacks stays held, refused; a row naming a registry is not
// used, noted). A derived name one type alone derives is its; a name a registry holds or two or more types derive is none of
// theirs (dev.32 J1b: a later build's type of the same short name never takes a name silently): each gets its namespaced form
// where only it derives that and nothing holds it, else the derived name and "_<type hash, 8 hex>" (the one place a view name
// has a "_"), and a name two or more types derive is refused naming the views they got (refused, collisions). An id field's
// ref becomes the view of its target type.
struct Catalog {
    std::vector<View> views;  // stable first (schema order), then advanced by name
    std::map<std::string, size_t> by_name;
    std::map<std::string, std::string> by_type;  // qualified type -> view name (advanced views and the registries' entry types)
    // dev.32 J1b, name collisions: a name that names no view on this build and why, in Kiln words (a name two or more types
    // derive, which none of them takes unless the alias table pins it; a pinned name whose type this build lacks)
    std::map<std::string, std::string> refused;
    // every name a type derived but did not get, and who holds it ("registry", "alias table", "" for none): views_json's
    // "collisions", the maintainer's check (tools/registrygen/views_check.py)
    struct Collision {
        std::string name, holder;
        std::vector<std::string> views;  // the views the types that derived it got instead
    };
    std::vector<Collision> collisions;
    std::vector<std::string> notes;  // alias table rows the catalog could not use, in Kiln words (kiln.log)
    const View* find(const std::string& name) const;
    std::string why_not(const std::string& name) const;  // "" when the name is a view or names nothing at all
};
Catalog catalog(const Schema& schema, const std::vector<TypeDesc>& types, const Aliases& aliases, const map::RegMap* rm);

// A field's value as the view gives it, from the member's JSON (rbytes::member: numbers, true/false, the game's enum names,
// GUID text or "none", seconds for a time, lists, objects by member name): enums and flags by Kiln name, a list of structs as
// objects with flat dotted Kiln keys ("count", "item.min"). refs: an id field's target id from its GUID (may be empty: the
// GUID text stays). nullopt + *why (a value the field cannot hold).
using RefFn = std::function<std::optional<std::string>(const std::string& view, const std::string& guid)>;
// dev.32 J1d: the fields of a kind of a variant field (the kind's catalog); nullptr + *why when it cannot be derived.
using KindFn = std::function<const KindView*(const ViewField& variant, const Kind& kind, std::string* why)>;
// fix-views-perf: what the conversions of one read, or of one batch of reads, find once and use for every value: each struct
// element's rows (a chunk's 1,300 entities converted with one look at the view's rows, not one per entity), a variant field's
// kinds by type and their catalogs. It holds pointers into catalogs that outlive it (the service's, kept for the process) and into
// the rows it is given (a field plan's copy of its row): every row given to it must outlive it (Codex R2-02: a plan made for one
// field died before the next, which could take its memory). One thread at a time. The conversions below without one make their
// own for the call.
class Conv {
   public:
    Conv();
    ~Conv();
    Conv(const Conv&) = delete;
    Conv& operator=(const Conv&) = delete;
    struct Impl;
    Impl* impl() const { return impl_.get(); }

   private:
    std::unique_ptr<Impl> impl_;
};
// The kind of a variant field's value of a qualified type (the first of its kinds with that type, as ViewField::kind_typed), found
// through conv's table of the field's kinds; nullptr: the type has no Kiln name on this build (fix-views-perf: "list[].$kind").
const Kind* kind_typed(Conv* conv, const ViewField& f, const std::string& type);
// A variant's value in the member JSON is an object with "$type", its qualified type (rbytes::member_typed): the view gives an
// object of the kind's fields with "$kind", its Kiln name. kinds may be empty (no variant is read).
// Codex R4-02: budget, what the value's text may take (a batch's answer: what it has left); each value the conversion makes is
// charged as it is made, exactly the text json::dump writes of it (text::value_text; a list's brackets and commas, an object's keys,
// "$kind"), so a value that fits is made whole and one that would not stops where it goes over: nullopt and budget->over (*why is
// not set then). nullptr: unbounded.
using Budget = text::Budget;
std::optional<json> kiln_value(const View& v, const ViewField& f, const json& game, const RefFn& refs, std::string* why,
                               const KindFn& kinds = {}, Conv* conv = nullptr, Budget* budget = nullptr);
// One field of a kind's catalog (a leaf, a list, or a variant inside it) as kiln_value gives it; `kv` names the catalog.
std::optional<json> kind_value(const View& v, const KindView& kv, const ViewField& f, const json& game, const RefFn& refs,
                               std::string* why, const KindFn& kinds, Conv* conv = nullptr, Budget* budget = nullptr);
// A kind of a variant read whole (the element "components[lifeTime]" names): an object of its fields with "$kind".
std::optional<json> kind_object(const View& v, const KindView& kv, const json& game, const RefFn& refs, std::string* why, const KindFn& kinds,
                                Conv* conv = nullptr, Budget* budget = nullptr);
// Codex R4-02: one element of a list field f (of the view, or of the kind catalog kv) as kiln_value or kind_value gives it inside the
// list: a list read one element at a time (each converted and charged as it is read, the list's brackets and commas the caller's).
std::optional<json> kiln_element(const View& v, const ViewField& f, const json& game, const RefFn& refs, std::string* why, const KindFn& kinds,
                                 Conv* conv, Budget* budget);
std::optional<json> kind_element(const View& v, const KindView& kv, const ViewField& f, const json& game, const RefFn& refs, std::string* why,
                                 const KindFn& kinds, Conv* conv, Budget* budget);
// The member path of a Kiln path with indices ("rewardItems[2].count" -> its member path with [2]); nullopt + *why.
std::optional<std::string> game_path(const View& v, const std::string& kiln_path, const ViewField** field, std::string* why);
// dev.32 J1d: the member path of a concrete Kiln path over a field of a kind's catalog (or of the view: kv nullptr), its kind
// selectors as the walker's "[<type>#<k>]"; a single variant member's kind is no part of the member path but a check: *checks
// gets (the member path of the variant member, the type it must hold), outermost first. nullopt + *why.
struct TypeCheck {
    std::string path, type;
};
std::optional<std::string> concrete_game_path(const std::string& view, const ViewField& f, const std::string& kiln_path,
                                              std::vector<TypeCheck>* checks, std::string* why);

// The entries' Kiln ids, as a registry's (regmap.h assign_ids: game:<debug name in lower case>, clash suffixes, pins), the
// unnamed form "<view in lower case>_<first 8 hex of the GUID>".
// rm (review of J1d, one table): a view whose ids are a registry's (View::id_registry) takes that registry's pins and removals from
// the build record instead of the alias table's ids rows (named in *notes), so its entries and the registry's have one id each.
std::vector<std::string> ids(const View& v, const Aliases& aliases, const std::vector<map::GameEntry>& entries,
                             std::vector<std::string>* notes, const map::RegMap* rm = nullptr);
// review of J1d (G3b): the ids of a listing whose resources may come in several parts, one KilnAssetKey per part (a world scene's
// chunks: one GUID, part = z * 40 + x, the last part the global chunk); entries[i] and parts[i] are the listing's i-th key (its
// GUID, and its name where it names the resource: part 0, or a resource's first part listed without part 0). Each resource gets
// the id ids() gives it over the resources' part 0 in the listing's order (a listing without parts keeps every id it had; a
// resource listed without its part 0 comes after those, named by its first part), and so its part 0; part k is "<its id>.p<k>",
// a clash suffix staying last ("game:scene~1a2b3c4d" -> "game:scene.p3~1a2b3c4d"); a part id another entry holds gets its GUID's
// hex as the suffix, longer while that is taken. A pin or removal names a resource by its GUID: its parts follow its id.
std::vector<std::string> part_ids(const View& v, const Aliases& aliases, const std::vector<map::GameEntry>& entries,
                                  const std::vector<uint32_t>& parts, std::vector<std::string>* notes, const map::RegMap* rm = nullptr);
// A selector of one entry: its id exactly, a case-insensitive glob over ids ("game:quest_*", "*"), or its debug name (the old
// selector form, case-insensitive).
bool selects(const std::string& selector, const std::string& id, const std::string& name);

// The catalog as kiln.registry.view's views_json gives it, and one view's fields (fields_json). Kiln names only.
// with_kinds (the catalog file, dev.32 J1d): each view's top-level variant fields' kinds by name with their type hashes, for
// views_check.py.
json views_json(const Catalog& c, const std::map<std::string, size_t>& entry_counts, bool with_kinds = false);
json fields_json(const View& v);
json kind_fields_json(const KindView& kv);  // {"view", "field", "kind", "tier": "advanced", "fields": [...]} (dev.32 J1d)
json field_json(const ViewField& f);        // one row of fields_json

}  // namespace kc::registry::views
