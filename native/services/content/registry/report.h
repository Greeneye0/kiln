// SPDX-License-Identifier: MIT
// kiln.content registry stage: registry.json (registry P1 slice S7; P1-PLAN.md section 8).
//
// <game>/kiln/state/registry.json is the one report of a start's registry stage: for every field an edit touched, the base
// value and where it came from, every writer in the order they apply (Kiln's older paths and archive-writer packages below,
// then the registry's edits), the result and who decided it; every conflict line (overridden, composed, composedOn,
// exclusive, dropped, yielded) with its certainty; every refused edit with its reason. Format: schema/state-registry.schema.json
// (example: schema/examples/state-registry.json); contract row: docs/kiln/launcher/contracts.md.
//
// report_json() builds the document from compose()'s Result; the caller (the stage runner, S11) writes it atomically at
// phase Start and again at WorldLoad (the generation grows) and logs report_log()'s lines to kiln.log. Caps keep a large mod
// set's file bounded: rows past a cap are left out and counted under "truncated" ("counts" always has the totals).
// Deterministic: rows in the Result's order (fields by registry, id, field; lines as they happened). Plain data: no file,
// no clock, no lock.
#pragma once
#include <functional>
#include <memory>

#include "compose.h"

namespace kc::registry {

struct ReportMeta {
    uint32_t pid = 0;
    std::string written;      // RFC 3339 UTC, "2026-11-20T16:00:00Z"
    std::string kiln;         // Kiln's version
    uint64_t generation = 0;  // kiln.registry's generation (KilnRegistryStatus.generation)
    bool world_load = false;  // the phase: false "start" (restart fields final), true "worldLoad" (every field applied)
    struct Regmap {
        std::string side;        // "server" | "client"
        std::string exe_sha256;  // lower-case hex
        std::string record;      // "regmap/server/<sha256>.json", empty when this build has none
        bool verified = false;
    } regmap;
    // Where the stage's base came from (S5 / S10 fill it): "live" = kiln.assets' bytes at resources-ready; the archive
    // writer of this start ("kiln-eml", "shroudforge-hosted", "shroudforge-installed", "external", "none"; archive_base.h)
    // and its token.
    struct Base {
        std::string origin = "live", writer = "none", token;
        // The archive writer's change journal (archive_journal.h): read (its packages are named on the entries they wrote),
        // none, stale or unreadable, with a sentence for players; how many packages it lists and entries it named.
        struct Journal {
            std::string state = "none", text;
            size_t packages = 0, entries = 0;
            bool truncated = false;
            std::string writer;  // whose record was looked at: "kiln-eml" | "shroudforge" (hosted); empty: none was asked
        } journal;
        // registry.json base.archive (archive_base.h): what Kiln knows the archive writer did and what it rests on; null: none.
        json archive;
        json template_advisory;  // optional, from the current start's verified journal
    } base;
    struct Order {
        std::string mod, version, edits_hash;
    };
    std::vector<Order> order;                // the mods, in the order the stage ran them
    json boot_sync = nullptr;  // immutable start snapshot: resolved client-needed boot values + participating registry order
    std::string order_source = "kiln.host";  // "kiln.host" (Kiln.Host's runtime load order) | "folders" (no .NET: kiln.content's mod folders)
    struct Plan {
        std::string hash, file, previous;  // the plan this start runs on; previous: the last good plan before it (a rollback's target)
    } plan;
    // registry.json "rollback" (stage.cpp fills it when kiln/data/content/registry/rollback.json asks for one): {plan, from,
    // requested, state applied | refused, reason, changedBack [{field, from, to}], changedBackTotal, leftOut}; null: none asked.
    json rollback;
    // registry.json "replay" (stage.cpp, effect replay D6, replay.h): what became of each package opted in to effect replay
    // [{who, state recorded | replayed | refused | none, text, fields, recordedOn}]; null: none is opted in.
    json replay = nullptr;
    // registry.json "saves": edits that change what existing saves hold (saves.h), one row each; null: none.
    json saves;
    // registry.json "migrated": what the schemas' id migrations renamed in this start's edits ({mod, source, stage, note}).
    json migrated;
    // Conflict lines with another mod's or plugin's own hook of the game function a hooks registry's value answers through
    // (limits.h hook_lines; dev.32): kept apart from the stage's Result, which a live application rebuilds, and written after
    // its lines in every report (counted with them).
    std::vector<Line> hook_lines;
    // registry.json "frontEnds": this start's front-end documents (stage.h FrontEnd: {mod, key, state, fields, reason}); null: none.
    json front_ends;
    // A game entry's base origin per field (S5 / S10); unset: "archive" (the game's data as the archive writer published it).
    // An entry a mod added always reports "added".
    std::function<std::string(const FieldRef&)> origin;
};

struct ReportCaps {
    size_t fields = 20000, conflicts = 2000, refused = 2000, entries = 20000;  // rows in registry.json
    size_t writers = 64;  // writers kept per field row: the last ones (the result's); the earlier ones are counted ("writersLeftOut")
    size_t log = 50;                                                          // kiln.log lines per start, plus one total
    size_t list_entries = 64;                                                 // first entries kept per list value or operand
};

// A refused row that waits for a restart starts with this stable token: a reload or a runtime pass changed
// an edit the start fixed (a restart field, a field the start never decoded, a section or an entry operation added after
// it), or a live edit named such a field. registry.json counts them (counts.restartRequired); the kiln/control reload reply,
// kilnctl status and the launcher's Conflicts view list them.
inline constexpr const char* RESTART_REQUIRED_TOKEN = "RestartRequired: ";
inline bool restart_required(const Refusal& r) { return r.reason.rfind(RESTART_REQUIRED_TOKEN, 0) == 0; }

// The registry.json document (format 1).
json report_json(const Schema& schema, const Result& r, const ReportMeta& meta, const ReportCaps& caps = {});

// ---- names (dev.32, owner 11-29: the launcher shows an entry's name, its id only on a hover) ----
// An entry's name and the word of where it came from ("derived", "game", "catalog", "mod"), as kiln.registry's set_names
// callback gives it (stage_service.cpp). False: no name (no callback, an error, a fault): readers show the id.
using NameFn = std::function<bool(const std::string& registry, const std::string& id, std::string* name, std::string* source)>;
// state/registry.json's names: each row of "fields", "conflicts", "refused", "added" and "removed" that has a "registry" and an
// "id" gains "displayName" and "displayNameSource" (format 1 still: members a reader may ignore). names is asked once per entry;
// a row whose entry has none stays as it was, and a names that throws is no name. The file's writer adds them (stage.cpp, on the
// report writer thread, outside the runner's lock); report_json's document has none. An entry a mod added through the registry
// (an "added" row, not an older front-end's) is named from the document itself, as its DisplayName names it once a world has it
// (32.37): its own name text ("en", else every language's, else its first; source "mod"), else its like entry's name.
void add_names(json& doc, const NameFn& names);

// Preserve the older launcher's read limit when only the optional names push the assembled report over it.
constexpr size_t kLauncherReportBytes = 8 * 1024 * 1024;
std::string fit_report_names(std::string text, size_t limit = kLauncherReportBytes);
// The report's word for a KILN_REGISTRY_NAME_* (kiln_registry.h): "derived", "game", "catalog", "mod"; nullptr for any other.
const char* name_source_word(uint32_t source);
bool complete_name(const char* buf, size_t capacity, size_t length);

// ---- the Gate's members of registry.json (DESIGN 7.1, lane G14) ----
// The stage's document above is what kiln.registry's report_json gives (its readers: RegistryReads, reload replies). The file
// state/registry.json also carries the Gate's live side, spliced in at every write and kept current while a world runs
// (stage_service.cpp: the Gate's text is read at most once a minute on the report writer's thread, the file written again when
// it changed): what mods hold and wrote on live values, what became of a removed mod's values, the raw tier, event kinds and
// actions, the loaders Kiln hosts or only sees, and the registries mods declared. Pure: no Kiln call, no file, no lock.
struct GateInputs {
    json gate = nullptr;            // kiln.gate report_json (gate_core.cpp Gate::report_json); null: no kiln.gate
    json actions = nullptr;         // kiln.gate.actions records_json ({"actions", "recent"}); null: none
    json declared = nullptr;        // the declared registries' report (declared.h Host::report_json); null or empty: none
    json game_functions = nullptr;  // kiln.gate.functions report_json (game_functions_core.cpp); null: none
    std::string written;            // RFC 3339 UTC: when these were read
};
struct GateCaps {
    size_t rows = 2000;    // rows per list (instance, raw, events, actions, removals, owners, sameTurn, refusals, declared, gameFunctions)
    size_t writers = 64;   // writers per row (instance, events, actions)
};
// The members, in this order: "gate" (worlds, holds switch, owners, removals with their outcome, same-turn lines, refusals,
// counts, truncated), "instance", "raw", "events", "actions", "loaders", "declared", "gameFunctions". A member whose source
// is missing is left out (an older core: no "gate", the file stays the stage's).
json gate_members(const GateInputs& in, const GateCaps& caps = {});
// What a refresh compares: the members without their read time and the turn counters (gate.worlds, gate.written).
std::string gate_members_key(const json& members);
// The members spliced into registry.json's text before its last brace (never parsed: the text can be megabytes). No
// closing brace, or no members: the text as it is.
std::string splice_members(const std::string& text, const json& members);
// When registry.json is written again for the Gate's members (stage_service.cpp gate_report_tick; review-gate-g14). Every
// writer of the file says what it wrote (written(): the stage's text, before the asset registry and the Gate's members, and
// the key of the members it got); the tick looks at most every `every_ms` while no refresh waits (look(), then posted());
// the report writer's thread reads the members and, when their key differs from the file's, writes the file again from
// stale()'s text, the stage text the file got last: the stage's report is never read again, parsed or dumped for a refresh
// (it can be megabytes, and the members change every few seconds while a world plays). The caller holds its own lock.
class GateRefresh {
   public:
    // once a minute (0.2.0-dev.32.37): the file is the launcher's view, and a write of about 1 MB every 5 s took disk time
    // from the game's streaming on a slow drive (HTR, 2026-12-10)
    static constexpr uint64_t kEveryMs = 60000;
    explicit GateRefresh(uint64_t every_ms = kEveryMs) : every_(every_ms) {}
    bool look(uint64_t now_ms) {
        if (now_ms < next_ || waiting_) return false;
        next_ = now_ms + every_;
        return true;
    }
    void posted() { waiting_ = true; }
    void done() { waiting_ = false; }
    void written(std::shared_ptr<const std::string> stage, std::string key) { stage_ = std::move(stage), key_ = std::move(key); }
    std::shared_ptr<const std::string> latest_stage() const { return stage_; }
    // the stage text to write again with members of `key`; null: no file written yet, or the file has these members
    std::shared_ptr<const std::string> stale(const std::string& key) const { return stage_ && key != key_ ? stage_ : nullptr; }

   private:
    uint64_t every_ = 5000, next_ = 0;
    bool waiting_ = false;
    std::shared_ptr<const std::string> stage_;
    std::string key_;
};

// A removal's outcome as the Gate wrote it ("reverted", "released: reverted", "kept: the list before it is not known",
// "dropped: the key names nothing now") -> {word, detail}: reverted, kept, drifted, parked, dropped, released, pending,
// uncertain, restored, unpatched; anything else "other" with the whole text as its detail.
std::pair<std::string, std::string> removal_outcome(const std::string& text);

// kiln.log's lines for the stage: one per refused edit, then one per conflict line, at most caps.log in all, then one total
// line ("registry: 3 conflicts, 1 refused edit; state/registry.json has them all"). Empty when there is nothing to say.
std::vector<std::string> report_log(const Result& r, const ReportCaps& caps = {});

}  // namespace kc::registry
