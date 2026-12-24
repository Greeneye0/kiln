// SPDX-License-Identifier: MIT
// Kiln-internal, in-core only: the Gate's C++ seams for the core itself (tick.cpp's turn, boot) and for the in-core Gate
// files of other lanes (G1b: gate_save*.cpp, gate_net*.cpp). Not a table, not an ABI: one build, one tree.
//
// v1 (frozen with kiln_gate.h v1 and kiln.internal.gate v1, 0.2.0-dev.32 round 3). Additions are appended; a change of a
// signature here is told to the lanes that call it.
//
// Threads: turn/world_* on the named world's thread; the persistence calls (restore, park, remove_absent) on the world's
// thread at its load, before its first turn; for_each_* and the queries on any thread (they read published state under
// the Gate's journal lock, never calling a binder); persist_key / match_key call the kind's binder (the world's thread).
#pragma once
#include <cstdint>
#include <functional>
#include <memory>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "../gate_internal.h"

namespace kiln::gate_save { struct Record; }

namespace kiln::gate {

// ---- the core's own hooks ----
// The Gate turn of one world: after that world's last Pre subscriber, before its sim step (tick.cpp).
void turn(uint32_t world_kind, uint64_t step);
// A world of that kind started (its first step) / is stopping (still intact): the Gate's per-world state follows it.
void world_started(uint32_t world_kind, uint64_t session);
void world_stopping(uint32_t world_kind);
// The world's session ends (a server stop: Kiln.Saves calls it before the mods unload; the final save comes after): the
// mods' revokes from now are the session's end, not their removal (D11): nothing is reverted or released, the final
// save stages their records as live, and the next load re-arms or removes them. Cleared by world_started.
void session_ending(uint32_t world_kind);
// The tables (gate_service.cpp): kiln.gate v1 for everyone, kiln.internal.gate v1 for Kiln's own services.
const KilnGateApi* table();
const KilnGateInternalApi* table_internal();

// ---- persistence (G1b: the kiln.saves scope gate/, bundle format 1) ----
// One journal row of a mod on one (field, key): a hold, or a ONCE whose revert is still possible.
struct Record {
    uint32_t world_kind = 0;
    uint32_t field = 0;                 // the field handle (this process)
    KilnGateKey key{};                  // the live key (this session)
    std::string registry, field_name;   // "creatureState", "attributes.stamina"
    uint32_t lock_id = 0;               // the field's ids.lock id (0: none)
    std::string mod;                    // the owner's mod id
    std::string label;                  // the owner's report label
    uint32_t generation = 0;            // KILN_GATE_GEN_*
    bool hold = false;                  // a hold, else a ONCE row
    uint32_t hold_kind = 0;             // KILN_GATE_PIN .. RANGE (holds)
    KilnContentValue lo{}, hi{};        // the hold's bounds
    uint32_t cadence = 0;               // KILN_GATE_CADENCE_* as asked
    uint32_t removal = KILN_GATE_REMOVAL_REVERT;
    uint32_t flags = 0;                 // KILN_GATE_SESSION
    KilnContentValue base{};            // what removing this row puts back: a ONCE row's value beneath the mod's first
                                        // write; a hold row's value beneath the holds (= last when they changed nothing)
    KilnContentValue last{};            // the value Kiln last wrote for this mod
    std::string base_json, last_json;   // a KILN_GATE_F_LIST field's row (base, last unused): the list before the mod's
                                        // first op and after its last, as the binder's read_json gave them (a JSON array);
                                        // "" when the binder has no read_json (the row is then not saved)
    uint64_t since = 0;                 // the step of the first touch
    uint64_t game_count = 0, game_step = 0;  // the game's coalesced changes since
    KilnContentValue game_last{};
    // The original bundle row while its restoration or absent-owner removal is waiting for the turn.
    std::shared_ptr<const gate_save::Record> saved_input{};
    // A ONCE row a hold left when it ended while its key was away: its removal waits for the key, not for its mod. A load
    // removes it (reverts, compare-before-write) whatever the mod's state, never adopts it.
    bool released = false;
};
// Every record of a world. saved_only: without SESSION rows and without fields saved per session.
void for_each_record(uint32_t world_kind, bool saved_only, const std::function<void(const Record&)>& fn);
// The binder's persistent identity of a live key, and back (KILN_ERR_UNAVAILABLE: the kind has no matcher).
KilnResult persist_key(uint32_t field, const KilnGateKey& key, std::string* out);
KilnResult match_key(uint32_t field, std::string_view persisted, KilnGateKey* out);
// Whether a live key names its thing now for the field's binder (key_alive: KILN_GATE_KEY_ALIVE 1, GONE 0, AWAY 2; a kind
// without one: 1). 0 also for a field without a binder. The world's thread (it calls the binder). G1b waits with a removal at load until it does (a
// character not in game), since a removal on a dead key is dropped, never reverted.
int32_t key_alive(uint32_t field, const KilnGateKey& key);
// A field handle by registry and field name (0: none); lock_id: by the field's ids.lock id (renamed fields).
uint32_t field_by_name(std::string_view registry, std::string_view field);
uint32_t field_by_lock_id(std::string_view registry, uint32_t lock_id);
// A field's descriptor flags (KILN_GATE_F_*; 0 when no such field is registered).
uint32_t field_flags(uint32_t field);
// A mod as the order (set_mod_order) knows it.
enum class ModState { Loaded, Failed, Absent };
ModState mod_state(std::string_view mod);
// G5b: a hosted loader's package ("<loader>:<package>") as its host tells it. A host whose loader binds every installed package
// before a world loads (kiln-emf: each discovered EMF package at on_ready) says which are there: Loaded when its host bound it
// this session, Absent when the host bound other packages of that loader but not this one (it was uninstalled, or it is switched
// off: kiln-emf gives a package switched off in the profile or by enabled=0 a plain owner, as Kiln.Saves counts a .disabled
// Kiln mod absent; its saved rows revert or are kept as they asked). A package that failed to load is bound, so Loaded (its
// rows are adopted, not parked as Q2 asks: the live value is the same, the report says "adopted"). Unknown (nullopt) for every
// other loader, or when no package of the loader is bound (nobody can account for it: kept aside, never reverted).
std::optional<ModState> hosted_state(std::string_view mod);
// At world load, per saved record whose key matched (G1b decides by mod_state):
//  - restore: the mod loaded: a hold is re-armed under the mod's live owner (or kept armed until it appears), a ONCE row
//    (or a list row: last_json) is kept as a journal row (revertible later); on a KILN_GATE_F_RESTORE field (a value its
//    binder keeps, nothing the game saved) the row's last value is also written back (BIND_ONCE with
//    KILN_GATE_BIND_F_SAVED; a list: last_json) at the turn that takes the restore, before that turn's writes of the cell;
//  - park: the mod is in the order but failed to load: kept aside for the session (holds inactive), reported "parked",
//    listed by parked() for the next save;
//  - remove_absent: the mod is not in the order: revert (compare-before-write against `last`; a list: last_json, by
//    value, then BIND_REVERT of base_json with KILN_GATE_BIND_F_SAVED) or keep, at the next turn, reported in removed[].
KilnResult restore(const Record& r, std::string* why);
KilnResult park(const Record& r);
KilnResult remove_absent(const Record& r);
std::vector<Record> parked(uint32_t world_kind);
// Rows G1b could not match (the thing is gone, the match is uncertain), for the report (parked with a reason).
void report_unmatched(std::string_view registry, std::string_view persisted_key, std::string_view mod, std::string_view why);

// ---- multiplayer (G1b: the kiln:gate channel) ----
// On a client: write() / request() of a server-owned field hands the write to the sink (sent as kiln:gate message 1);
// the ticket's result is QUEUED until complete_request. Without a sink: refused gate:server_owned.
using RequestSink = KilnResult (*)(KilnOwner owner, const KilnGateWrite& w, std::string_view ref, uint64_t ticket,
                                   void* user);
void set_request_sink(RequestSink fn, void* user);
void complete_request(uint64_t ticket, const KilnGateResult& r);
// On the server: a request a server-side mod accepted, queued under the accepting mod's owner with source
// "client:<steam id> via <mod>" (the caller builds the source).
KilnResult apply_request(KilnOwner accepting, const KilnGateWrite& w, std::string_view source, uint64_t* ticket);
// The server polls an accepted ticket until its first final answer, independently of public result reads.
KilnResult accepted_result(uint64_t ticket, KilnGateResult* out);
// The holds of a world, for client views (interest sets are G1b's).
struct HoldView {
    uint32_t field = 0;
    KilnGateKey key{};
    std::string mod, label;
    uint32_t hold_kind = 0;
    KilnContentValue lo{}, hi{};
    uint32_t generation = 0;
};
void for_each_hold(uint32_t world_kind, const std::function<void(const HoldView&)>& fn);
// A counter that moves whenever a world's holds or journal owners change (delta sends compare it).
uint64_t change_serial(uint32_t world_kind);
// On a client: the Kiln-only values the server sent for one (field, key) (its holds and owners); journal_json and the
// report show them as the server's.
void set_view(uint32_t field, const KilnGateKey& key, const std::vector<HoldView>& holds);

// ---- the Native tier (G5a: services/hooks_gate.cpp, over kiln.hooks) ----
// A raw write or patch the Native tier's back-end has already applied: an old kiln.hooks member (write, patch) or a
// generation-0 Memory.Write lands when it is made, on any thread, as before the Gate. note_raw only queues it (the world's
// queue lock, a leaf: it never waits for a turn); at the raw world's next turn it becomes the owner's raw row like a
// RAW_WRITE / RAW_PATCH through write(): classified and covered by the back-end (labelled, never refused: the bytes are
// already there), journaled with its bytes before and after, reported, and at the owner's removal a write is reverted with
// compare-before-write (or kept: removal KEEP), a patch closes when the back-end says it restored it (raw_closed).
struct RawNote {
    uintptr_t address = 0;
    std::string before, after;            // the bytes before and after (the same length, 1..4096)
    uint32_t kind = KILN_GATE_RAW_WRITE;  // KILN_GATE_RAW_WRITE or KILN_GATE_RAW_PATCH
    uint32_t removal = KILN_GATE_REMOVAL_REVERT;
    KilnHandle patch = 0;                 // RAW_PATCH: the back-end's handle (raw_closed names it)
    std::string ref;                      // the caller's form ("sym:<name>+0x18:4"); "": the address form
    std::string source;                   // the report label ("kiln.hooks write")
};
// KILN_ERR_INVALID_ARGUMENT: owner 0, no bytes, before and after of different lengths, more than 4096 bytes, a bad kind or
// removal; KILN_ERR_REVOKED: an owner the Gate cannot name (not alive); KILN_ERR_BUFFER_TOO_SMALL: the world's queue is
// full (the bytes stay written, unrecorded); KILN_ERR_UNAVAILABLE: no Gate. Any thread.
KilnResult note_raw(KilnOwner owner, const RawNote& note);
// The back-end restored a patch itself (an old unpatch, revoke or revoke_owner): its row closes with `outcome`
// ("restored", "unpatched") at the raw world's next turn. Any thread, a queue push only.
KilnResult raw_closed(KilnHandle patch, std::string_view outcome);

// ---- loaders (G5b, owner decision D13: other loaders are read after the fact and labelled best effort) ----
// A loader installed beside Kiln, not hosted by it (foreign_scan.cpp: shroudlink's client addon), seen in this process:
// report_json "loaders" lists it with "how": "outside", "bestEffort": true and `detail` (one row per loader; a later
// note replaces its detail). The hosted loaders' rows come from bind_foreign's sub-owners. Any thread, also before kiln.gate
// starts (boot's foreign scan runs at the game's entry point).
void note_loader(std::string_view loader, std::string_view detail);

// ---- items a player carried away (review of G8p) ----
// An item entity goes with its player when the player leaves (the item comes back as another entity and stamp at the next
// join), so the itemState binder answers KILN_GATE_KEY_GONE for its key. Kiln.Saves keeps the item's instance record waiting
// for the character meanwhile; asked about such a key (the binder said GONE), it answers KILN_GATE_KEY_AWAY, and the key is
// AWAY as a character not in game is: its holds stay armed and are saved (under the record, i:<record id>), writes and
// reads now are refused. Anything else (an item destroyed, or of a holder the saves keep nothing of): GONE, as before.
// Only KILN_GATE_KEY_ITEM keys are asked. Called on the world's thread inside the Gate's own calls: it must not call the
// Gate. Process-wide (set before or after the Gate exists); nullptr: none.
using AwayFn = int32_t (*)(std::string_view registry, const KilnGateKey& key);
void set_away(AwayFn fn);
// Kiln.Saves found such an item again (its player is back): every cell of `from` (holds, journal rows; same field) moves to
// `to` at the world's next turn, before its holds are checked, so the mods' hold handles keep working and the holds apply to
// the item as it is now. A cell `to` already has: the holds and rows of owners it lacks join it (its own win). Any thread.
KilnResult rekey(uint32_t world_kind, const KilnGateKey& from, const KilnGateKey& to);
// An item named by its saved instance record ("i:<record id>", Kiln.Gate's GateKey.ItemRecord), which no binder reads: the
// saves' live key of the item that carries the record now (true), or why not (*why: a gate: token and text). Asked by the
// Gate's key resolution on the world's thread only (elsewhere such a ref is refused gate:wrong_thread); it must not call
// the Gate. Process-wide; nullptr: none (such refs are refused gate:no_key).
using RecordKeyFn = bool (*)(std::string_view registry, std::string_view text, KilnGateKey* out, std::string* why);
void set_record_keys(RecordKeyFn fn);

}  // namespace kiln::gate
