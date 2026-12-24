// SPDX-License-Identifier: MIT
// kiln.content registry stage: mod-declared registries (the Gate, DESIGN 6.2, owner decision D15; lane G13).
//
// Kiln and mods declare registries of their own with the same tools as the game's: Kiln names and ids, fields with types,
// ranges, ops and applies, layers with owners, Conflicts, data packs, C# OnRegistry. A declaration is a registry schema
// document (registrySchema 1, the format of schema/registry/<registry>.json) with three additions:
//   "registry": "<mod>:<name>"   the name, under its declaring mod ("kiln:<name>" for Kiln's own);
//   "declaredBy": "<mod>"        who declares it (a mod's file names the mod whose folder holds it);
//   "backend": "kiln" | "binder" kiln (the default): Kiln holds the values (no game memory); binder: the declaring code gives
//                                the entries' values (its base) and takes the resolved values back (kiln.registry.declared);
// and, optionally, "entries" (the registry's own entries and their values, {"<id>": {"<field>": <value>}}), "applies" (the
// default of every leaf without its own) and a field's "default" (the value of an entry that gives none: an entry another mod
// adds, a binder's entry without it).
// Sources: a mod folder's registries/<name>.json (the stage service reads them), Registry.Declare from code before the stage
// (kiln.registry.declared declare), Kiln's own schemas (schema/registry/kiln/*.json, compiled in: declared_kiln.g.h).
//
// A declared registry is an ordinary registry of the stage: the stage adds its spec to the Schema (merge_into) and its entries
// to the base (base_into), so the IR, composition (compose.cpp), Conflicts and the report work unchanged. It has no regmap rows:
// its fields are mapped by definition (a kiln back-end holds the values; a binder maps them), never written to game memory by
// the boot or live back-ends. The Host keeps each declared registry's resolved values (take: the stage's result), recomposes a
// registry alone when its binder gives new entries or a live change arrives (recompose), and hands the resolved values to the
// registry's subscribers (its binder, any reader).
// Plain data and one mutex: no game memory, no service table. Callbacks run outside the lock.
#pragma once
#include <atomic>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <optional>
#include <set>
#include <string>
#include <tuple>
#include <vector>

#include "compose.h"
#include "ir.h"

namespace kc::registry::declared {

using json = nlohmann::json;

enum class Backend : uint8_t { Kiln = 0, Binder = 1 };
const char* backend_name(Backend b);

// Hard Class 3 bounds (refused past them) vs. tested soft bounds (warned above, containers grow).
constexpr size_t kMaxSchemaBytes = 1u << 20;     // hard: one declaration's text
constexpr size_t kMaxFields = 512;               // soft: rows of one declared registry (warns above; bounded by 1 MiB schema)
constexpr size_t kMaxEntries = 65536;            // hard: entries of one declared registry (declared + a binder's)
// review-gate-g13 R2: the values Kiln holds of one declared registry: every entry's fields with their defaults, a list's
// elements and a list element's leaves one each (a 1 MiB declaration of empty entries and big list defaults asked for billions)
constexpr size_t kMaxValues = 1u << 20;          // hard
constexpr size_t kMaxEntriesBytes = 16u << 20;   // hard: one entries document
constexpr size_t kMaxDeclared = 256;             // soft: declared registries in one process (warns once per mod; state/registry.json caps declared rows at GateCaps::rows = 2000)
constexpr size_t kMaxDocBytes = 4096;            // soft: one doc text (warns above; bounded by 1 MiB schema)
// review-gate-g13 R6: live changes held (as kiln.registry.live bounds its changes: 64 MiB of IR); every recompose composes them
constexpr size_t kMaxLiveChanges = 256;          // soft: per owner (warns once per owner; bounded by 64 MiB total live IR)
constexpr size_t kMaxLiveBytes = 64u << 20;      // hard: their IR, every owner's
constexpr size_t kMaxDepth = 32;                 // hard: nesting levels of a declaration or an entries document (the IR's bound; Kiln's own use 8)

// One declared registry: its spec (as the IR and composition read it) and what the declaration says beside it.
struct Declaration {
    std::string name;        // "<mod>:<name>"
    std::string mod;         // the declaring mod ("kiln" for Kiln's own)
    std::string source;      // "registries/<name>.json", "code:<mod>", "kiln:schema/registry/kiln/<name>.json"
    Backend backend = Backend::Kiln;
    RegistrySpec spec;       // spec.name == name; fields by path as schema.g.h's rows (link_elements done)
    std::string version, stability, doc, type_name;
    std::map<std::string, Value> defaults;  // field path -> the value an entry that gives none has
    std::map<std::string, std::string> traits;  // trait -> its doc
    std::vector<BaseModel::Entry> entries;  // the declaration's own entries (with defaults filled in)
    std::string digest;      // SHA-256 of the declaration's canonical text (the plan cache's key part)
    json schema;             // the document as given (views, schema_json, kilnctl, the C# catalog)
    std::vector<std::string> warnings;  // non-fatal soft-limit warnings emitted while admitting this declaration
};

// One declaration from its JSON. mod: who declares it (the folder's mod, the code's owner's mod, "kiln"); kiln_own: Kiln's own
// schemas (the only ones that may use "kiln:"). known: the registries a ref may name besides other declarations (the built-in
// schema; refs to declarations are checked by the Host when they are all in). false: *errors says why (every problem found).
// Nothing is thrown, whatever the document holds: a member of the wrong type is a problem found, and a document nested deeper
// than kMaxDepth is refused before anything walks or copies it.
bool parse(const json& doc, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known,
           Declaration* out, std::vector<std::string>* errors);
bool parse_text(const std::string& text, const std::string& mod, const std::string& source, bool kiln_own, const Schema& known,
                Declaration* out, std::vector<std::string>* errors);

// A declared registry's entries document {"<kiln id>": {"<field>": <value>, "<struct>": {"<leaf>": <value>}, ...,
// "_traits": ["<trait>"]}} (struct leaves nested or dotted: "weights.common"), checked against d's fields and filled with
// d's defaults, at most kMaxValues values (values_of) in all. false + *errors (nothing taken).
bool parse_entries(const json& doc, const Declaration& d, std::vector<BaseModel::Entry>* out, std::vector<std::string>* errors);

// The values one value counts for kMaxValues: 1, and a list's elements and an element's leaves one each.
size_t values_of(const Value& v);

// A name a declaration may have: "<mod>:<name>", mod a Kiln mod id (or "kiln"), name lower camel case.
bool name_ok(const std::string& name, std::string* mod, std::string* local, std::string* why);
inline bool is_declared_name(const std::string& registry) { return registry.find(':') != std::string::npos; }

// The resolved values of one declared registry: entries in order with their fields (defaults for what no writer gave).
struct Resolved {
    uint64_t generation = 0;
    std::vector<std::pair<std::string, std::map<std::string, Value>>> entries;
    std::map<std::string, size_t> index;  // id -> its place in entries
};
json resolved_json(const std::string& registry, const Resolved& r);

// A closed subset for applied library inputs. The host retains weak interest in the field.
// No callback, editor request or matching value can advance its proof independently.
struct NumberSnapshot {
    uint64_t revision = 0;
    uint64_t contributor = 0;  // exact live owner of the accepted edit, not just the package name
    int64_t value = 0, minimum = 0, maximum = 0, fallback = 0;
    bool accepted = false, effective = false;
    std::string version;
    FieldOps ops = FieldOps::None;
    Applies applies = Applies::Restart;
    bool operator==(const NumberSnapshot&) const = default;
};

class NumberView {
   public:
    NumberSnapshot read() const {
        std::lock_guard guard(mu_);
        return value_;
    }
    bool current(uint64_t revision) const {
        return revision && revision_.load(std::memory_order_acquire) == revision;
    }

   private:
    friend class Host;
    mutable std::mutex mu_;
    std::atomic<uint64_t> revision_{0};
    NumberSnapshot value_;
    FieldRef target_;
    std::string mod_, key_;
    void publish(NumberSnapshot next, uint64_t& revision);
    void close();
};

class Host {
   public:
    // A private witness on an admitted scalar field. Only opt-in bindings use it. A named
    // required edit is a single set by the selected owner, at this exact entry and field.
    std::shared_ptr<NumberView> watch_number(const FieldRef& target, const std::string& mod = {}, const std::string& key = {},
                                             const std::string& source_digest = {});
    ~Host();
    using Fn = std::function<void(const std::string& registry, const std::string& resolved_json, uint64_t generation)>;
    using WarnFn = std::function<void(const std::string& warning)>;
    // Optional sink for soft-limit warnings (called outside mu_).
    void set_warn(WarnFn fn);

    // ---- declarations ----
    // One declaration (a mod folder's file, code before the stage, Kiln's own). owner: the declaring owner (0: a file, Kiln's
    // own). A name already declared by another source is refused (the first stays); the same source again replaces it before
    // the stage (a reloaded file). After the stage a new declaration waits for the next start (*errors says so) unless no
    // registry by that name was there at the stage (then it is taken, with its entries, for reads and live changes).
    // known: the built-in schema (names a declaration may not take, registries a ref may name).
    bool declare(const json& doc, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own,
                 const Schema& known, std::vector<std::string>* errors);
    bool declare_text(const std::string& text, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own,
                      const Schema& known, std::vector<std::string>* errors, bool pin_numbers = false);
    // Every declaration of a source, gone (a mod folder's file removed before the stage; a revoked owner's code declarations).
    void forget_source(const std::string& source);

    // ---- a binder's entries ----
    // Replaces the entries a binder gives registry (its base, below every edit): binder back-end only, from the declaring mod's
    // owner (or Kiln's own for kiln:). Before the stage they are the stage's base; after it the registry recomposes alone and
    // its subscribers get the new values. false + *why.
    bool provide(const std::string& registry, const std::string& mod, bool kiln_own, const json& entries, std::string* why);

    // ---- the stage ----
    // Adds every declaration's spec to schema (a declaration whose ref names a registry neither schema nor another declaration
    // has is left out, its errors kept for the report). Idempotent.
    void merge_into(Schema* schema) const;
    // Adds every declared registry's entries (the declaration's, then a binder's) to base.
    void base_into(BaseModel* base) const;
    bool declared(const std::string& registry) const;
    std::optional<Declaration> find(const std::string& registry) const;
    std::vector<std::string> names() const;
    // The key part of the plan cache: every declaration's digest and every binder's entries' digest.
    std::string digest() const;
    // The stage's (or a live recompose's) result: each declared registry's resolved values; inputs: this start's mod inputs
    // (batches, the callbacks' recorded turns as batches) of which the declared registries' edits are kept for recompose, and
    // each loaded mod's rank and generation, including mods without stage edits (DESIGN 3.2).
    // Subscribers of the registries whose values changed are called (outside the lock).
    void take(const Result& r, const std::vector<ModInput>& inputs);
    // A declared-only composition (no game data): the kept inputs and the live changes over the entries. Run after provide()
    // and live changes once the stage ran; before the stage it does nothing. false + *why (nothing changed).
    bool recompose(std::string* why);
    bool staged() const;

    // ---- live changes (kiln.registry.declared change): a mod's edits of declared registries after the stage ----
    // One IR batch of mod (stage alter; field and list edits only). Kept as that owner's layer until it is reverted or the owner
    // goes; the registry recomposes. *report: {"accepted", "refused": [...], "handle"}. KILN_ERR_UNAVAILABLE before the stage.
    int change(uint64_t owner, const std::string& mod, const std::string& ir, uint64_t* handle, std::string* report);
    // Only the owner that made it (review-gate-g13 R3): another owner's handle is KILN_ERR_NOT_FOUND, and the change stays.
    int revert(uint64_t owner, uint64_t handle);
    void owner_gone(uint64_t owner);

    // ---- reads (any thread) ----
    // view 0: the declared base (declaration + binder entries); 2: resolved (the base before the stage ran). Results as
    // kiln.registry's read: KILN_OK, KILN_ERR_NOT_FOUND (no entry), KILN_ERR_INVALID_ARGUMENT (no registry or field),
    // KILN_ERR_UNAVAILABLE (the entry has no value of the field). Codex R4-02: limit, the bytes the value's text may take; longer:
    // KILN_ERR_BUFFER_TOO_SMALL, measured before any of it is written.
    int read(uint32_t view, const std::string& registry, const std::string& id, const std::string& field, std::string* out,
             size_t limit = SIZE_MAX) const;
    // Codex R4-03: the declared registries' committed generation, one more at every change of what a read gives (a declaration, a
    // binder's entries, the stage's or a recompose's resolved values that differ), moved under the Host's lock with the values: a
    // registry view's kept answer serves no retry once it moved (its subscribers are called after the change, before the stage
    // publishes its report).
    uint64_t revision() const;
    int select(uint32_t view, const std::string& registry, const std::string& glob, std::string* out) const;
    // {"registry", "generation", "backend", "entries": {"<id>": {"<field>": value}}}; nullopt: no such registry.
    std::optional<std::string> resolved_text(const std::string& registry) const;
    // registry.json "declared": [{"registry", "declaredBy", "source", "backend", "version", "entries", "refused": [...]}].
    json report_json() const;
    // kiln.registry.declared list_json: every declaration's schema document with its name, owner, source and back-end.
    json list_json() const;
    // kiln.log's lines at the stage's end: per declared registry its back-end, entries and the values edits changed (the first
    // few: "<id>.<field> = <value>"), and every refused declaration.
    std::vector<std::string> summary_lines(const Result& r) const;

    // ---- registry.json after the stage (review-gate-g13 R8: an edit applied by a recompose stayed refused there) ----
    // r with the declared registries' rows as the Host composed them last (the stage's at take, then each recompose's: a
    // binder's entries, a live change): their field rows and conflict lines are the Host's; of r's refusals of declared
    // registries, those the composition made of an edit the Host composes again are the Host's now (an edit refused at the
    // stage because its binder entry was not there yet goes once a recompose applies it); refusals made before composing (the
    // reader's, the mapping check's) stay. Before the stage: r as it is.
    Result overlay(Result r) const;
    // fn (stage.cpp's report writer) after each recompose after the stage, outside the Host's lock; empty: none.
    void on_recomposed(std::function<void()> fn);

    // ---- subscribers ----
    // fn gets the registry's resolved values at the stage's end and after each change (any thread; never under the Host's lock).
    // registry "*": every declared registry. Called once at once when the registry already resolved.
    uint64_t subscribe(uint64_t owner, const std::string& registry, Fn fn);
    bool unsubscribe(uint64_t handle);

    // tests
    void reset();

   private:
    bool declare_impl(const json& doc, const std::string& mod, const std::string& source, uint64_t owner, bool kiln_own,
                      const Schema& known, std::vector<std::string>* errors, std::string source_digest);
    struct Decl {
        Declaration d;
        std::string number_source_digest;  // SHA-256 of the actual admitted bytes, distinct from d.digest
        uint64_t owner = 0;
        bool kiln_own = false;
        std::vector<BaseModel::Entry> provided;  // a binder's entries
        bool has_provided = false;
        std::string provided_digest;
    };
    struct Live {
        uint64_t owner = 0;
        std::string mod;
        Batch batch;
        size_t bytes = 0;  // its IR's
        std::string key;  // optional, unique within the owning mod
    };
    struct Sub {
        uint64_t owner = 0;
        std::string registry;
        std::shared_ptr<Fn> fn;
    };
    std::vector<std::pair<std::string, std::string>> resolve_locked(const Result& r, std::map<std::string, Resolved>* out);
    Resolved base_resolved_locked(const Decl& x) const;
    std::vector<BaseModel::Entry> entries_locked(const Decl& x) const;
    Schema schema_locked() const;
    // review-gate-g13 R4: why x is left out of the stage: each ref to a registry neither Kiln nor a declaration has
    std::vector<std::string> unresolved_locked(const Decl& x) const;
    bool recompose_locked(std::string* why, std::vector<std::pair<std::string, std::string>>* pushes);
    void push(const std::vector<std::pair<std::string, std::string>>& pushes);
    void shown_locked(const Result& r);  // the report's part of r (R8): the declared registries' fields, lines, composition refusals
    void told();                         // after a public member's recompose: on_recomposed's fn, outside the lock
    const Decl* decl_locked(const std::string& registry) const;
    std::optional<NumberSnapshot> number_locked(const NumberView& input) const;
    void refresh_numbers_locked();
    void close_numbers_locked();
    std::set<std::string> staged_names_;
    std::vector<std::weak_ptr<NumberView>> numbers_;
    uint64_t number_revision_ = 0;

    mutable std::mutex mu_;
    std::map<std::string, Decl> decls_;               // by name
    // (mod, source) -> why its declaration was refused (report); review-gate-g13 R5: by mod too, as two mods' files have one path
    std::map<std::pair<std::string, std::string>, std::vector<std::string>> refused_;
    std::map<std::string, Resolved> resolved_;        // after the stage
    std::vector<ModInput> kept_;                      // the stage's inputs, declared edits only, no code
    std::map<std::string, std::set<std::string>> stub_ids_;  // built-in registries a declared ref names: their ids at the stage
    std::map<uint64_t, Live> live_;                   // live changes by handle
    std::vector<Refusal> last_refused_;               // the last recompose's refusals (a live change's own are taken out of it)
    Result shown_;                                    // R8: the declared registries' rows as last composed (overlay)
    std::set<std::tuple<std::string, std::string, uint32_t>> composed_;  // R8: (mod, source, n) of every stage edit the Host composes
    std::function<void()> recomposed_;                // R8: on_recomposed's
    bool tell_ = false;                               // R8: a recompose since recomposed_ was last called
    std::map<std::string, size_t> left_out_;          // registry -> entries added at the stage left out of its resolved values (kMaxValues)
    std::map<uint64_t, Sub> subs_;
    WarnFn warn_;
    std::set<std::string> declared_warned_;           // mods already warned past kMaxDeclared
    std::set<uint64_t> live_warned_;                  // owners already warned past kMaxLiveChanges
    uint64_t next_handle_ = 1;
    uint64_t generation_ = 0;
    bool staged_ = false;
    Schema known_;                                    // the built-in schema the declarations were checked against
};

// kiln-content.dll's Host (one per process); the stage (stage.cpp) and kiln.registry.declared (stage_service.cpp) share it.
Host& host();

}  // namespace kc::registry::declared
