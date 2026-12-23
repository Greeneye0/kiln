// SPDX-License-Identifier: MIT
// The Gate's instance records saved with the world (G1b; out/gate-design/DESIGN.md 2.5, docs/kiln/services/saves.md
// "The Gate's records"): bundle format 1 (one bundle per instance registry, kiln.saves scope gate/<registry>), migration by
// ids.lock field id, the load rules (key matching, parking, removal at load) and the staging of the core's live records.
//
// Pure C++ (std + nlohmann): no game access, no Kiln log, no threads. The engine runs where its caller runs (the server's
// tick thread: Kiln.Saves' staging, load and pump, through kiln.saves' gate_* members). Two seams:
//  - Core: the Gate core's journal and holds (G1a). Lists the saveable records of a registry with their live keys, re-arms a
//    saved hold or restores a once record under its mod's owner, and reverts or keeps a removed mod's value with
//    compare-before-write.
//  - Host: Kiln.Saves. Turns a live key into a persistent one and back (EntityData's positional identity, CharacterKey,
//    the world), and says whether a managed mod is loaded, installed but not loaded, or not installed.
// The engine never invents an identity: a key the host cannot match stays parked, never applied to a guess (R4).
#pragma once
#include <cstdint>
#include <map>
#include <unordered_map>
#include <memory>
#include <string>
#include <utility>
#include <vector>

namespace kiln::gate_save {

// ---- constants (each a single switch: a different owner answer is a one-line change) ----
inline constexpr int kFormat = 1;                 // the bundle format this build writes and reads
inline constexpr uint32_t kDropAfterLoads = 3;     // a record whose key matched nothing in this many loads is dropped
inline constexpr bool kParkFailedOwners = true;    // owner answer Q2 (11-27): an installed mod that failed to load has its
                                                   // saved live values parked for the session, never reverted
inline constexpr uint64_t kMatchWindowMs = 10ull * 60 * 1000;  // EntityData's window: a key not matched within 10 minutes
                                                               // of a load counts as missed for that load
inline constexpr size_t kMaxBundleBytes = 64ull << 20;          // a bundle larger than this is refused (kept, not read)

// KILN_CV_* (kiln_content.h)
enum : uint32_t { kCvNone = 0, kCvBool = 1, kCvInt = 2, kCvFloat = 3, kCvTime = 4, kCvGuid = 5 };
// KILN_GATE_PIN .. RANGE (kiln_gate.h)
enum : uint32_t { kHoldNone = 0, kHoldPin = 1, kHoldMin = 2, kHoldMax = 3, kHoldRange = 4 };
// KILN_GATE_CADENCE_*
enum : uint32_t { kCadenceDefault = 0, kCadenceStep = 1, kCadenceChange = 2, kCadenceInline = 3 };
// KILN_GATE_REMOVAL_*: a saved record always names revert or keep (default is revert, D11)
enum : uint32_t { kRemovalRevert = 1, kRemovalKeep = 2 };

// A value as kiln.gate passes it (KilnContentValue), or a list field's value as JSON text.
struct Value {
    uint32_t type = kCvNone;
    int64_t i = 0;     // BOOL (0/1), INT, TIME (ns)
    double f = 0;      // FLOAT, TIME (s)
    uint8_t guid[16]{};
    std::string list;  // a LIST field's value (JSON array text); type stays NONE
    bool empty() const { return type == kCvNone && list.empty(); }
    friend bool operator==(const Value& a, const Value& b);
};

// A live key (KilnGateKey's kind, a, b). The engine never reads it: only the host and the core do.
struct Key {
    uint32_t kind = 0;
    uint64_t a = 0, b = 0;
    friend bool operator==(const Key&, const Key&) = default;
};

enum class Kind : uint8_t { Once = 1, Hold = 2 };

struct GameChanges {    // the game's own changes between the Gate's checks, coalesced (D10)
    uint64_t count = 0;
    Value last;
    uint64_t step = 0;
};

// One saved record: a hold, or a once write whose revert is still possible (D10: nothing else is saved).
struct Record {
    std::string key;           // persistent key ("t:<guid>@x,y,z", "c:<account hex>.<character>", "world", "pet:<id>")
    uint32_t field = 0;        // the field's ids.lock id
    std::string name;          // its name when it was saved
    std::string owner;         // the mod (lower case manifest/native.json/plugin id, "emf:<mod>", "kiln.<service>")
    uint32_t generation = 0;   // 0 = an old-SDK mod, 1 = built for the Gate
    Kind kind = Kind::Once;
    uint32_t hold = kHoldNone;  // holds only
    Value lo, hi;               // pin: lo; min: lo; max: hi; range: both
    uint32_t cadence = kCadenceDefault;
    uint32_t removal = kRemovalRevert;
    Value base, last;           // the value before the first touch; the value Kiln last wrote
    uint64_t since = 0;         // the save revision that first carried the record
    GameChanges game;
    // the record's state at its last load ("" and 0 for a record that was live)
    uint32_t missed = 0;        // loads in a row in which its key matched nothing
    std::string parked;         // why it was not applied (a reason token: "unmatched", "owner_failed", "retired_field", ...)
    std::string extra;          // members a newer Kiln of this format wrote that this one does not know (JSON object text,
                                // written back unchanged)
    bool released = false;      // "released": a once a hold left when it ended while its key was away: removed at a load
                                // (once its key names its thing), never adopted by its mod
};

struct Bundle {
    int format = kFormat;
    std::string registry;
    std::string schema;  // the registry schema's version when saved
    std::string kiln;    // the Kiln version that saved it
    std::vector<Record> records;
};

// One registry's fields as this build knows them (ids.lock: names change, ids never do; a retired id is never reused).
struct FieldInfo {
    uint32_t id = 0;
    std::string name;
    uint32_t type = 0;     // KILN_REGISTRY_TYPE_* (0 = any)
    bool restore = false;  // KILN_GATE_F_RESTORE: binder keeps the value itself (no game save behind it)
};
struct FieldTable {
    std::string registry, schema;
    std::vector<FieldInfo> fields;
    std::vector<FieldInfo> retired;
};

// ---- the codec (format 1) ----
struct DecodeResult {
    enum class Status { Ok, Newer, Malformed } status = Status::Ok;
    Bundle bundle;
    std::string error;    // Newer / Malformed: why; Ok: "" (records skipped as malformed are counted)
    uint32_t skipped = 0; // records that could not be read (logged, not applied, not written again)
};
std::string encode(const Bundle& b);
DecodeResult decode(std::string_view text);

// Migration by id (DESIGN 2.5 "Versioning"): a renamed field maps by its id; a retired or unknown id is parked, never
// applied; a value whose type no longer fits is parked. Returns "" when the record applies (its name updated to the
// current one), else the parking reason.
enum class Migration { Same, Renamed, Retired, Unknown, TypeChanged };
Migration migrate(const FieldTable& t, Record& r);
const char* migration_token(Migration m);  // "", "", "retired_field", "unknown_field", "type_changed"

// ---- the seams ----
enum class OwnerState {
    Unknown = 0,    // this side cannot tell (a native owner to the managed host, a managed mod to the core)
    Loaded = 1,     // in the order and running
    Installed = 2,  // in the order (or switched off by policy) but not running: failed, pending, faulted, unloaded
    Absent = 3,     // not in the order: uninstalled, or switched off with a .disabled file
};

enum class Match {
    Matched = 1,    // `live` names the thing now
    Waiting = 2,    // not found yet (entities stream in; EntityData looks for 10 minutes)
    Away = 3,       // the identity is known and not here now (a character not in game): not a miss, retried
    Ambiguous = 4,  // several candidates: never a guess; a miss when the window ends
    Unmatched = 5,  // nothing of it here: a miss when the window ends
    NoMatcher = 6,  // this build cannot match this kind of key (kept, never applied, never a miss)
};

struct LiveRecord {     // one saveable record of the core
    uint32_t field = 0;
    std::string name;
    Key key;            // live key
    std::string owner;
    uint32_t generation = 0;
    Kind kind = Kind::Once;
    uint32_t hold = kHoldNone;
    Value lo, hi;
    uint32_t cadence = kCadenceDefault;
    uint32_t removal = kRemovalRevert;
    Value base, last;
    GameChanges game;
    std::shared_ptr<const Record> saved_input{};  // an already serialized identity waiting for its turn
    bool released = false;  // Record::released
};

enum class Applied {
    Adopted = 1,   // re-armed (hold) or restored as a journal record (once), under the mod's live owner
    Refused = 2,   // the core refused it (reason: a gate: token); kept parked
    Reverted = 3,  // removal: the field held the value Kiln last wrote and got `base` back (or is queued to)
    Kept = 4,      // removal: the mod asked to keep its value: it stays as plain game data
    Drifted = 5,   // removal: the field no longer held the mod's value: left alone (`who` changed it, if known)
    Queued = 6,    // removal: handed to the core, which reverts (compare-before-write) or keeps at the next turn and
                   // reports which (G1a's remove_absent)
};

struct Core {
    virtual ~Core() = default;
    virtual std::vector<std::string> registries() = 0;                       // instance registries with a saved field
    virtual bool fields(const std::string& registry, FieldTable& out) = 0;   // false: no such registry on this build
    virtual void records(const std::string& registry, std::vector<LiveRecord>& out) = 0;  // holds (not session ones) and
                                                                                          // once records still revertible
    virtual OwnerState owner_state(const std::string& mod) = 0;  // native owners (native.json mods, plugins, sub-owners)
    virtual Applied adopt(const std::string& registry, const Record& r, const Key& live, std::string& reason) = 0;
    virtual Applied remove(const std::string& registry, const Record& r, const Key& live, std::string& who,
                           std::string& reason) = 0;
    // The field a saved record's ids.lock id names on this build (`known`: the registry exists here). Default: fields()
    // and migrate(); the Gate core (gate_save_core.h) asks it by id instead, since it lists no fields.
    virtual Migration migrate_record(const std::string& registry, Record& r, bool& known) {
        FieldTable t;
        known = fields(registry, t);
        return known ? migrate(t, r) : Migration::Unknown;
    }
    // The registry schema's version for a bundle's "schema" member.
    virtual std::string schema(const std::string& registry) {
        FieldTable t;
        return fields(registry, t) ? t.schema : std::string();
    }
    // The binder's own persistent identity of a key (G1a's persist_key/match_key), for keys Kiln.Saves cannot persist or
    // match (Host answers false / NoMatcher). Default: none.
    virtual bool persist_key(const std::string&, uint32_t /*lock_id*/, const Key&, std::string&) { return false; }
    virtual Match match_key(const std::string&, uint32_t /*lock_id*/, const std::string&, Key&) { return Match::NoMatcher; }
    // Whether a matched live key names its thing now for the field's binder (a character not in game: false). A removal
    // waits for it (the core could not compare-before-write and would drop the record). Default: yes.
    virtual bool alive(const std::string& /*registry*/, uint32_t /*lock_id*/, const Key&) { return true; }
    // Whether the field's value lives only in Kiln (KILN_GATE_F_RESTORE: no game save behind it). A keep-on-removal
    // record of such a field stays set aside while its mod is missing instead of being dropped.
    virtual bool restore_field(const std::string& registry, uint32_t lock_id) {
        FieldTable t;
        if (!fields(registry, t)) return false;
        for (const FieldInfo& f : t.fields)
            if (f.id == lock_id) return f.restore;
        return false;
    }
    // A record was set aside at this load (its key matched nothing, its mod failed to load, ...): for the core's report.
    virtual void note_parked(const std::string& /*registry*/, const std::string& /*key*/, const std::string& /*mod*/,
                             const std::string& /*why*/) {}
};

struct Host {
    virtual ~Host() = default;
    // the persistent form of a live key; false: it has none (a session-only entity): the record is not saved
    virtual bool persist(const std::string& registry, const Key& live, std::string& text) = 0;
    virtual Match match(const std::string& registry, const std::string& text, Key& live, std::string& reason) = 0;
    virtual OwnerState owner_state(const std::string& mod) = 0;  // managed mods (Mods.All), kiln-core's native mods: this
                                                                  // answer wins over the core's (its order rows are
                                                                  // Kiln.Host's order from before any mod loaded)
};

// What happened to the saved records of a load, for reports (gate.removed[], gate.parked[]) and kiln.log.
struct ReportRow {
    std::string registry, key, name, owner, what, detail;  // what: adopted|parked|reverted|kept|drifted|dropped
    uint32_t field = 0, missed = 0;
};

// ---- the engine ----
class Engine {
public:
    Engine(Core& core, Host& host) : core_(core), host_(host) {}

    // A world's generation was loaded: its gate/<registry> bundles (registry, bundle text). `now_ms` is a steady clock.
    void load(const std::vector<std::pair<std::string, std::string>>& bundles, uint32_t revision, uint64_t now_ms);
    // About once a second: waiting keys are asked again, parked owners looked at again, the match window counted.
    void pump(uint64_t now_ms);
    // A staging: the bundles of this generation (registry, bundle text), live records and carried ones. Registries
    // without a record get no bundle.
    std::vector<std::pair<std::string, std::string>> stage(uint32_t revision, uint64_t now_ms);
    // The world closed (a hosted world): what was loaded goes with it.
    void close();

    std::string report_json() const;
    void set_kiln(std::string version) { kiln_ = std::move(version); }  // the "kiln" member of the bundles it writes
    const std::vector<ReportRow>& rows() const { return rows_; }
    size_t carried() const { return pending_.size(); }
    size_t waiting() const;
    // Sorted unique mod ids whose saved values wait because those mods are not installed (parked "owner_missing").
    std::vector<std::string> missing_owners() const;
    uint32_t session_only() const { return session_only_; }

private:
    enum class State { Waiting, ParkedKey, ParkedOwner, ParkedField, ParkedApply, NoMatcher };
    struct Pending {
        std::string registry;
        Record rec;
        State state = State::Waiting;
        Key live;
        bool counted = false;  // the missed count of this load was taken
        bool away = false;     // the host says its thing is known and not here (not a miss)
    };
    struct Opaque {            // a bundle this build cannot read (newer format, malformed): written back unchanged
        std::string scope, text, why;
    };

    bool decide(Pending& p);       // asks the host for the key; false: the record left the engine
    bool after_match(Pending& p);  // the key matched: adopt, park or remove; false: the record left the engine
    void row(const Pending& p, const char* what, std::string detail);
    std::string since_key(const std::string& registry, uint32_t field, const std::string& key, const std::string& owner,
                          Kind kind) const;
    OwnerState owner_state(const std::string& mod);

    Core& core_;
    Host& host_;
    std::vector<Pending> pending_;   // loaded records not adopted, removed or dropped (carried into the next saves)
    std::vector<Opaque> opaque_;
    std::map<std::string, std::string> schemas_;   // registry -> the schema version its loaded bundle named
    std::unordered_map<std::string, uint64_t> since_live_;  // (registry, field, live key, owner, kind) -> the revision
                                                            // that first saved it (an adopted record keeps its since)
    std::vector<ReportRow> rows_;
    std::string kiln_;
    uint64_t loaded_at_ = 0;
    uint32_t revision_ = 0;
    bool loaded_ = false, window_over_ = false;
    uint32_t session_only_ = 0, malformed_ = 0;
};

}  // namespace kiln::gate_save
