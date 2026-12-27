// SPDX-License-Identifier: MIT
// kiln.content registry stage: composition and conflicts (registry P1 slice S4; P1-PLAN.md section 5).
//
// compose() runs one start's stage over Kiln fields: the base (the archive as the game will read it, decoded through the
// regmap by S5's model), the writes of Kiln's older paths and named archive-writer packages below the registry (D1), then
// every mod's add, every mod's alter, every mod's final, mods in the runtime load order. The rules (the owner's public
// commitments, BRIEF section 12):
//   - add, alter and final each run across all mods before the next stage starts;
//   - later in load order wins and is reported ("overridden"); relative ops stack ("composed": x4 then x2 = x8);
//   - "exclusive": an edit of another writer on the same field is a conflict and the later edit is refused whole;
//   - "yield": the edit applies only where no earlier writer set the field;
//   - an edit is all or nothing over its selection (a refusal names the mod, its source and the edit's ordinal);
//   - final: every mod's final reads the same frozen post-alter view (plus its own final edits); its edits are held back
//     and composed after every final ran, in load order, with alter's rules;
//   - old paths are never refused because of a registry edit;
//   - the Advanced tier (raw member paths, D5): each path is resolved per entry on this game build through the base model;
//     one that does not resolve refuses its edit (never a blind write). A raw path that is exactly a Kiln field's member
//     on this build (BaseModel::raw_cover) is that field's place: the edit joins the field's chain, so it composes with the
//     field's other writers and every conflict between them is seen. A raw path behind a field Kiln converts (units, a
//     formula) is one place on two scales: an edit of the raw path and a writer of the field there (another mod, the same
//     mod, an old path) cannot be composed, so the later of the two is refused whole and reported (as "exclusive");
//   - a raw map (dev.32 R2d, buffs.configs): an edit names one key of one entry's map ("configs.0x765574f2"), typed by that key's
//     kind on the entry (map_key_spec); a key the entry does not carry, or of a kind the map only reads, refuses that entry. A key
//     that is a named field's place on the entry (BaseModel::Entry::covers: its magnitude, its tick interval) is that field: the
//     edit joins the named field's chain (its row says which key it named), so later-wins, the lines and the report treat the two
//     names as one target, never two silent writers.
// The result is deterministic: it depends on the inputs and their order only. Plain data in, plain data out: no game
// memory, no service table, no lock, no clock.
#pragma once
#include <functional>
#include <memory>
#include <set>

#include "ir.h"

namespace kc::registry {

// lane modattr-equip (and its review): what Kiln knows of a raw map key beyond the registry's own entries, for items.configs,
// whose keys are the game's config ids and mods' attribute ids both (a mod attribute's bonus on an item, Kiln's own value).
// Set by the live back-end; null in host tests (then only the registry's entries and named_mod_attribute() count).
struct MapKeyFacts {
    bool mod = false;  // the id is a defined mod attribute's (kiln.combat), any of its four ids
    int game = 0;      // a game program declares the id or the game's C++ reads it: 1 yes, 0 no, 2 not known yet (programs unread)
};
extern bool (*g_map_key_facts)(const std::string& registry, const std::string& map, const std::string& key, MapKeyFacts* out);
// The composition's rule for an items.configs key (map_target): a mod attribute's id (named by key in a data pack, or defined)
// that no item carries and no game program declares is Kiln's own number, from 0 below the registry, so relative edits stack; a
// key no item carries and no program declares counts the same (a mod attribute its mod defines later); a key that is the game's
// config (an item carries it or a program declares it) keeps attr-gear's rule; a key that is both a mod attribute's id and the
// game's config is refused on every entry (items.configs cannot tell the two apart: Kiln changes neither).

struct EntryRef {
    std::string registry, id;
    auto operator<=>(const EntryRef&) const = default;
};

// The registries whose entries are templates (spells-registry-builder, 32.37). A "templates" reference (items.placedTemplate,
// creatures.favoriteBait) names a game template by its templates id, or an entry of one of these: a mod's own template, an
// impacts or creatures entry it added, a block's or kiln.gamedata's clone adopted as one. A game template has the same id in
// both tables (both are its name in lower case), so the order only matters for a mod's own.
inline constexpr const char* kTemplateRegistries[] = {"impacts", "creatures", "storage"};
struct FieldRef {
    std::string registry, id, field;
    auto operator<=>(const FieldRef&) const = default;
    std::string text() const { return registry + "[" + id + "]." + field; }
};

// A raw member path of one entry as this game build has it (S5's model resolves it through the game's reflection).
struct RawMember {
    FieldSpec spec;  // its type and range (the member's own type), read_only (identities), applies (the registry's back-end)
    Value value;     // its value in the base
};

// The base as Kiln fields (S5's model fills it from the base view; tests by hand).
struct BaseModel {
    struct Entry {
        std::string id;
        std::map<std::string, Value> fields;
        std::set<std::string> traits;
        std::string removed_in;  // not empty: the alias ledger says this game build removed it
        // Internal flattened stack ranges, one per drop group. Never part of schema fields or author-facing values.
        std::vector<std::pair<size_t, size_t>> drop_groups;
        // The archive-writer packages that wrote or created this entry's resource before Kiln, in the order they ran
        // ("shroudforge:<id>", "eml:<id>"; archive_journal.h). Each touched field of the entry gets one ArchiveWriter row
        // per package at the bottom of its chain, valued at the base (the archive's bytes are the base, D1).
        std::vector<std::string> archive;
        // A package of `archive` the journal names on some fields only (format 2's member paths): who -> those Kiln
        // fields. A package in `archive` and not here is named on the whole entry.
        std::map<std::string, std::set<std::string>> archive_fields;
        // A raw map's keys that are a named field's place on this entry (dev.32 R2d): "configs.0x765574f2" -> "tick.interval".
        // The model fills it from the regmap rows that name one config of the entry (shown, program, 0x<id>).
        std::map<std::string, std::string> covers;
    };
    std::map<std::string, std::vector<Entry>> registries;  // entries in the registry's own order
    std::set<std::string> retired;                          // "<registry>|<id>" the ids ledger retired: never added again

    // The Advanced tier: the member at raw path key (raw_key) of entry id, on this game build. nullopt + *why: it does not
    // resolve there (the game's names or layout changed, or the entry has no game data): every raw edit naming it there is
    // refused. Unset: no raw path resolves. An entry a mod added resolves through its "like" entry. It owns what it reads: a
    // base outlives the model that filled it (the stage's, handed to the live back-end, which composes the raw edits again).
    std::function<std::optional<RawMember>(const std::string& registry, const std::string& id, const std::string& key, std::string* why)> raw;
    // Raw paths (keys) that are a Kiln field's member on this build, per registry (S2's regmap rows):
    // raw_cover["items"]["maxstacksize"] = {"maxStack", false}. converted: Kiln converts the value (units, a formula).
    struct Cover {
        std::string field;
        bool converted = false;
    };
    std::map<std::string, std::map<std::string, Cover>> raw_cover;
    // attr-gear: fields that are one value with another, per registry (regmap "sameAs": items.chargeTime -> drawTime, items.arrowSpeed
    // -> launch.speed): an edit of the first composes in the other's chain, its row naming the field it used (ChainRow::raw_map)
    std::map<std::string, std::map<std::string, std::string>> same_as;
};

// Check: the stage's reference check itself (a list element naming an entry the stage removed, taken out of an entry of a
// registry whose entries are not removed). Drift: the live back-end's best-effort drift probe (drift.h): the game's value
// changed outside Kiln and no writer Kiln knows explains it (never composed; a report row only). Runtime (sfi R3): the
// same change, named: a ShroudForge package of kiln mode wrote the field at run time and kiln.assets' write records prove
// it (runtime_writes.h; a report row only, never composed).
enum class WriterKind : uint8_t { ArchiveWriter, OldPatch, OldPack, Code, Registry, Check, Drift, Runtime };
const char* writer_kind_name(WriterKind k);

// A write below the registry: an old Kiln path, or an archive-writer package the journal names (D1).
struct OldWrite {
    WriterKind kind = WriterKind::OldPatch;
    std::string mod;  // the Kiln mod behind it (empty for an archive-writer package)
    std::string who;  // "<mod>/<key>", "<mod>: content/<file>", "shroudforge:<package>"
    // field.field empty: an entry mark (boot_bridge.cpp old_writes), not a write: an old boot document wrote this entry,
    // whatever its paths map to. Composition skips it; the live drift probe (drift.h) never calls a change there another
    // loader's.
    FieldRef field;
    Op op;
    ListOp list = ListOp::None;  // a list write (op unused): clear, append, remove, replace
    std::vector<Value> list_values;
    // A front-end (gear.h "gearRules"; docs/kiln/services/content.md "Gear rules on the registry"): the registry's boot back-end
    // writes this old document's value itself, through Kiln's mapping. The row stays an old path's row where it was in the
    // composition (below every registry edit, an earlier writer for exclusive and yield, as before); only who writes the bytes
    // changes, and only where both ways give the same bytes (gamedata_bootpatch.cpp apply checks them at every start).
    bool front = false;
    // On a front-end candidate's entry mark (field.field empty): why the registry does not write that document (it stays a
    // resource patch); empty: it may.
    std::string front_why;
    // The Gate (G4, DESIGN 3.2): a boot document of a mod built for the Gate is that mod's registry edits. batch: those edits
    // (boot_bridge.cpp old_writes); the stage moves it into the mod's input before compose (stage.cpp take_document_edits), so
    // such a row is never composed. edits: on the document's entry marks, which stay: the resource patch writer leaves the
    // document out (stage.h BootResource::edits), the drift probe takes the entry for Kiln's own write.
    std::shared_ptr<const Batch> batch;
    bool edits = false;
    // EMBER #11: a row of a personal resource patch document (boot_hooks.h OldDoc::personal; only a client's plan holds one). It
    // composes and applies as any row here; the stage's join part (kiln.registry.boot) counts none of what the document gives, its
    // rows or the registry edits its batch becomes (stage.cpp finish). boot_bridge.cpp old_writes sets it; the plan cache keeps it.
    bool personal = false;
};

struct ChainRow {
    WriterKind kind = WriterKind::Registry;
    std::string raw;  // the raw member path as written, when this row came from an Advanced-tier edit
    // A raw map key as the edit named it ("configs.0x765574f2", dev.32 R2d) when the key is this row's named field's place
    // (BaseModel::Entry::covers), or (attr-gear) the field an edit named that is one value with this row's field
    // (BaseModel::same_as: "chargeTime" in drawTime's chain): registry.json "rawMap" on the writer
    std::string raw_map;
    ElementRef element;                             // an element edit of this list ("inputs[2].count"): op applies to that element
    std::shared_ptr<const FieldSpec> element_spec;  // ...typed by its leaf's (or the element's) spec (shared by the edit's rows)
    std::string mod;  // the Kiln mod (empty: an archive-writer package)
    std::string who;  // what the report names: the mod, or the old writer
    bool archive_field = false;  // an ArchiveWriter row the journal names on this field (its member paths), not the entry
    bool stand_in = false;       // a Registry row of a replayed package (Edit::stand_in): not an earlier writer for exclusive/yield
    Stage stage = Stage::Alter;
    std::string source;
    uint32_t n = 0;
    Op op;
    ListOp list = ListOp::None;
    std::vector<Value> list_values;
    bool exclusive = false;
    bool front = false;  // an old path's row the registry's back-end writes (OldWrite::front): registry.json "frontEnd"
    // The Gate (DESIGN 3.2): the generation of the mod behind a Registry or Check row. 0: built before the Gate, its row composed
    // in the old stack as before; 1: built for the Gate, its row composed after every generation-0 row of every stage (the
    // live back-end evaluates it in the store's stack band, above code). Old rows (OldWrite) are always 0.
    uint8_t generation = 0;
    bool live = false;  // appended by compose_after. The source label alone can also come from GameStart IR.
    // An op with "base": "game" (Op::base_game): the game's value it computes on, as the stage saw it (the value below every data
    // pack, Content code and registry edit: the archive's, the older boot patches', the archive writers'). Every back-end that
    // evaluates the row (the live one, the boot one, a report) takes it from here, so all of them compute the same number.
    Value game_base;
    Value after;  // the field's value after this row
    uint64_t reward_order = 0;  // one startup reward edit, shared by all its targets; 0 for other/older writers
};
inline bool is_live_row(const ChainRow& r) { return r.source.starts_with("live:"); }
inline bool is_live_registry_row(const ChainRow& r) { return r.kind == WriterKind::Registry && r.live; }

struct FieldOutcome {
    Value base;
    std::vector<ChainRow> chain;
    Value result;
    std::string winner;  // the writer whose row decided the result last (empty: the base)
    // A raw member's own chain (FieldRef::field "raw:<key>"): the path as first written, and the member's spec on this build
    // (a Kiln field's spec is the schema's); a raw map key's chain ("configs.0x765574f2", dev.32 R2d): the key's spec for its
    // kind on the entry (map_key_spec). Back-ends evaluate the chain with it.
    std::string raw;
    std::shared_ptr<const FieldSpec> raw_spec;
    // compose's bookkeeping, not part of the result's meaning: the chain's last rows that are not the archive writer's (all,
    // exclusive ones), and for each the latest row of another mod before it, so "who else wrote here" is answered at once
    struct Summary {
        int last = -1, prev_other = -1, last_excl = -1, prev_excl_other = -1;
    } summary;
    std::vector<double> formula_inputs;  // effective inputs when the live back-end read a formula
};

enum class LineKind : uint8_t { Overridden, Composed, ComposedOn, Exclusive, Dropped, Yielded };
const char* line_kind_name(LineKind k);
std::string report_value_text(const Value& v);
// How sure a conflict line is (registry.json "certainty"): Kiln's own writers are seen for certain; an archive-writer package
// is named from its journal (sfi R1), a run-time writer from kiln.assets' write records (sfi R3); other loaders' DLLs and
// hooks (P4's drift probe) are best effort.
enum class Certainty : uint8_t { Certain, Named, BestEffort };
const char* certainty_name(Certainty c);
struct Line {
    LineKind kind = LineKind::Overridden;
    FieldRef field;
    std::string winner, loser, text;
    Certainty certainty = Certainty::Certain;
    // a raw map key either side of the line named (dev.32 R2d: "configs.0x765574f2", the field's place on that entry), else
    // empty: registry.json "rawMap" on the conflict
    std::string raw_map;
};

class View {
public:
    virtual ~View() = default;
    virtual bool exists(const std::string& registry, const std::string& id) const = 0;  // present and not removed
    virtual std::optional<Value> get(const FieldRef& f) const = 0;
    virtual std::vector<std::string> ids(const std::string& registry) const = 0;  // present entries, in order
    virtual bool has_trait(const std::string& registry, const std::string& id, const std::string& trait) const = 0;
};

// One mod's part of the stage. Its batches (data files by name, then edits recorded from code) run in the order given, at
// their stage; then code(stage, view, &batch), if set, adds the edits its callbacks make (C# OnRegistry through Kiln.Host).
struct ModInput {
    std::string id;
    // The Gate (DESIGN 3.2, 3.3): 0 = built before the Gate (its edits compose with today's rules and base), 1 = built for it.
    // compose() runs every generation-0 mod's add, alter and final first, exactly as before, then every generation-1 mod's add,
    // alter and final over that result, each in load order: a new mod's edit stacks on the old stack's value whatever the load
    // order (owner answer Q1). A set with no generation-1 mod composes as before the Gate, row for row.
    uint8_t generation = 0;
    std::vector<Batch> batches;
    // This mod's edits refused before the stage (the IR reader, the build's mapping check): not repeated in the result, but a
    // reference to an entry whose add is among them names that refusal as its cause.
    std::vector<Refusal> refused;
    std::function<void(Stage, const View&, Batch*)> code;
};

// Kiln-internal binding data, never a game pointer or a public ABI record. Constructor values are the Add-only
// baseline; values are the effective composed view. Later stages must not be baked into the native clone twice.
struct EntryDefinition {
    std::string like, base, mod, source;
    uint32_t n = 0;
    std::map<std::string, Value> constructor_values, values;
    std::set<std::string> traits;
    // 32.37 lane G: the entry's shown texts after every stage (its add's, then each alter and final edit of them in load order: a
    // later edit's languages replace those languages, the others stay), and the mods that wrote each slot, in that order. A slot
    // no mod gave is absent: the entry shows its like entry's (the definition keeps the like's loca tag).
    TextSlots texts;
    std::map<std::string, std::vector<std::string>> texts_by;
};
// 0.2.0-dev.33.3 F: a GAME entry's own shown texts ("gameTexts" edits by exact id), after every stage: a later edit's languages
// replace those languages of the slot, the others stay; a language no edit gives shows the game's own text of the entry's tag.
// by: slot -> language -> the mod whose text shows; mods: every mod with a text there, in load order. The back-end gives the
// record a Kiln tag of its own per slot (newcontent.cpp nc_registry_game_texts), so other entries sharing the game tag keep it.
struct GameTexts {
    TextSlots texts;
    std::map<std::string, std::map<std::string, std::string>> by;
    std::vector<std::string> mods;
    bool operator==(const GameTexts&) const = default;
};
struct EntryRemoval {
    std::string mod, source;
    Stage stage = Stage::Alter;
    uint32_t n = 0;
    std::string reason;
};

struct Result {
    std::map<FieldRef, FieldOutcome> fields;  // every touched field
    std::vector<Line> lines;                  // in the order they happened
    std::vector<Refusal> refused;
    std::vector<EntryRef> added, removed;
    std::map<EntryRef, EntryDefinition> definitions;
    std::map<EntryRef, EntryRemoval> removals;
    std::map<EntryRef, GameTexts> game_texts;  // 0.2.0-dev.33.3 F: game entries' own texts (no removed entry)
    // The live back-end's (J3c): a replayed package (its stand-in mod id) taken out of this world whole, and why (a field of it
    // its saves check refuses, or one it cannot write here) with what stays of it (its restart fields until the next start, review-j3c),
    // one sentence; registry.json "replay" says it is refused in this world, in these words.
    std::map<std::string, std::string> stand_ins_out;
    // The live back-end's (review-j3c): a replayed package that stays in this world though a drop table loaded later refused it
    // (taking its values off a running world would lower what saves hold without the stack guard), and why; registry.json "replay"
    // adds it to the package's row.
    std::map<std::string, std::string> stand_ins_partial;
    // Live reports only. Resolved views still use the resource composition in fields, including for relative height ops.
    struct FogSample { std::optional<float> value; std::string winner; };
    std::map<std::string, FogSample> fog_samples;
};

Result compose(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old, const std::vector<ModInput>& mods);
// A pack reload recomputes fields from their original baseline, but cannot invalidate an already established item removal.
// The caller retains the original GameStart entry operations in mods.
Result compose(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old,
               const std::vector<ModInput>& mods, const Result& established);
// A later entry point: keep the earlier point's values, writer chains, exclusive/yield claims and report.
// Live callers refuse entry add/remove; this continuation is for field/list edits only.
Result compose_after(const Schema& schema, const BaseModel& base, const Result& previous, const std::vector<ModInput>& mods);

// Prepared immutable base for repeated stable field/list-only turns (no entry operations, raw edits or code).
// Build once when the copied base is installed; later turns use overlays rather than re-walking/copying that base.
struct PreparedBase;
std::shared_ptr<const PreparedBase> prepare_base(const BaseModel& base, const Result* entries = nullptr);
Result compose_after(const Schema& schema, const BaseModel& base, const PreparedBase& prepared,
                     const Result& previous, const std::vector<ModInput>& mods);

// Incremental composition for newly adopted front-end entries (registry_entries_adopt): composes only what `new_entries`
// (already inserted into `mods` as Stage::Add batches with source "front-end:...") can change over `*result` (whose
// compose-stage refusals sit in `result->refused[compose_refused_begin .. compose_refused_end)`). Returns true after
// updating `*result` in place and recording every newly composed FieldRef in `newly_touched_fields`; returns false with
// `*result` unchanged and names why in `*fallback_reason` whenever equivalence with full compose() is not proven.
bool compose_adopt(const Schema& schema, const BaseModel& base, const std::vector<OldWrite>& old,
                   const std::vector<ModInput>& mods, const std::vector<EntryRef>& new_entries, Result* result,
                   size_t compose_refused_begin, size_t compose_refused_end,
                   std::vector<FieldRef>* newly_touched_fields, std::string* fallback_reason);

// The registry rows of a chain over another value below them (the live back-end: a pack's value under a relative layer).
Value evaluate(const std::vector<ChainRow>& rows, const Value& below, const FieldSpec& f);
// A back-end with a refusal path must use this overload: false + *why names the failed row (when requested).
bool evaluate(const std::vector<ChainRow>& rows, const Value& below, const FieldSpec& f, Value* out, std::string* why,
              const ChainRow** refused = nullptr);

// ---- raw maps (dev.32 R2d) ----
// A key's cell of an entry's raw map value (a Struct of keys, each {kind, value[, values]}): its kind, value and, for an enum
// config, the game's value names. false: the map has no such key.
bool map_cell(const Value& map, const std::string& key, std::string* kind, Value* value, std::vector<std::string>* values = nullptr);
// A raw map's value as composed: each key's cell with its value from result_of(place): the key's own chain ("configs.0x...") or,
// where the key is a named field's place on the entry (covers), that field's, the cell marked with it ("field": "magnitude", review
// of R2d: a reader sees which keys are a named field, one value under two names). result_of gives nullptr where nothing wrote it.
Value map_overlay(const Value& base_map, const std::string& map_field, const std::map<std::string, std::string>& covers,
                  const std::function<const Value*(const std::string& field)>& result_of);
// Marks a raw map key's cell as a named field's place ("field": <named>, its leaves kept sorted).
void map_mark_named(Value* cell, const std::string& named);

}  // namespace kc::registry
