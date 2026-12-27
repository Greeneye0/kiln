// SPDX-License-Identifier: MIT
// gate: binder playerState (what knowledge.cpp and catalog.cpp share)
// kiln.knowledge (kiln-quests.dll): what knowledge.cpp and catalog.cpp share.
#pragma once
#include <windows.h>

#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

#include "kiln_api.h"
#include "kiln_knowledge.h"

namespace kiln::knowledge {

extern const KilnApi* g_api;
extern KilnOwner g_owner;

void logf(int level, const char* fmt, ...);
#define KI(...) ::kiln::knowledge::logf(KILN_LOG_INFO, "knowledge: " __VA_ARGS__)
#define KW(...) ::kiln::knowledge::logf(KILN_LOG_WARN, "knowledge: " __VA_ARGS__)
#define KE(...) ::kiln::knowledge::logf(KILN_LOG_ERROR, "knowledge: " __VA_ARGS__)

inline KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

// SEH-guarded copy from game memory (no C++ objects in the guarded frame).
bool copy_guarded(void* dst, const void* src, size_t n);
template <class T>
bool rd(uintptr_t a, T* out) {
    return a && copy_guarded(out, reinterpret_cast<const void*>(a), sizeof(T));
}
// A BlobArray / BlobString field {i32 self-relative offset, u32 count at sigdb quests/blob.count} at `field`: the
// element base (0 when empty).
bool blob(uintptr_t field, uintptr_t* base, uint32_t* count);
// The game's quest layouts (questbuild.h qb::layout()), read once all services are loaded (native_pack.cpp).
void ensure_layout();
// A keen::KnowledgeQueryData in game memory as the API's query: its fields and the game's numbers by name (questbuild.h
// decode_query); all zero when the layout does not read, the memory faults or a number has no name (catalog.cpp).
KilnKnowledgeQuery game_query(uintptr_t at);

// ---- catalog (catalog.cpp): names, NPC roster, journal, query db; built on the tick thread at the world's first step.
struct CatNpc {
    KilnKnowledgeNpc npc{};
    uint32_t workshop_label = 0;  // NpcResource.workshopLabel (LocaTagId), 0 none
    std::string name;  // debugName
};
struct CatQuest {
    KilnJournalQuest quest{};
    std::vector<KilnJournalStep> steps;
};
struct CatQuery {
    uint32_t id = 0, index = 0, knowledge = 0;
    uint8_t type = 0, player = 0;
    std::string name;
};

// Builds the catalog from the world's registries (npcreg: the NpcRegistry singleton, journal: the JournalRegistry
// singleton) and kiln.assets (the query db). Logs what it found. Tick thread.
void catalog_build(uintptr_t npcreg, uintptr_t journal);
void catalog_clear();
bool catalog_ready();
uint32_t catalog_count(uint32_t cat);
const CatNpc* catalog_npc(uint32_t index);
bool catalog_has_summon_tool(uint32_t npc, uint32_t item);  // safe in server jobs
const CatQuest* catalog_quest(uint32_t index);
const CatQuery* catalog_query_by_id(uint32_t id);
const CatQuery* catalog_query_at(uint32_t index);
// name -> what it means; false when unknown. Raw ids are handled by the caller.
bool catalog_resolve(const std::string& lower_name, KilnKnowledgeName* out);
// id -> catalog name ("" none)
std::string catalog_name_of(uint32_t id, uint32_t kind);
std::string catalog_entry_name(uint32_t cat, uint32_t index);
// "line:<template>/<kind><k>" through kiln.gamedata (on demand, cached); false when it cannot be resolved.
bool catalog_resolve_line(const std::string& name, uint32_t* out_id);

// Where the registry's GameKnowledgeResource lives (log text).
std::string knowledge_resource_origin(uintptr_t res);

// The joined client's journal (local_journal.cpp, 0.2.0-dev.33.17, kiln#329): the table's local_watch / local_read /
// local_unwatch, the owner-retiring cleanup and the client world's step and lifecycle subscriptions (kiln_plugin_main).
// A fault reports the capability row quests.local_journal off itself.
KilnResult KILN_CALL local_watch(KilnOwner owner, const KilnKnowledgeQuery* queries, uint32_t count, uint32_t mode,
                                 uint64_t* out_id, KilnResult (*check_owner)(KilnOwner));
KilnResult KILN_CALL local_read(uint64_t id, uint8_t* states, uint32_t cap, KilnKnowledgeLocalInfo* out);
KilnResult KILN_CALL local_unwatch(uint64_t id);
void local_journal_owner_gone(KilnOwner owner);
void local_journal_main();

// Client read-only per-NPC dialogue snapshot (local_npc_dialogue.cpp, 1.0, kiln#435): reads ui_dialog's record map in
// G38UiPlayData on client Post and indexes journal + NpcDialog assets for quest association.
KilnResult KILN_CALL local_npc_dialogue_summary(KilnNpcDialogueSummary* out, KilnEntity* out_npcs, uint32_t cap,
                                                uint32_t* out_count);
KilnResult KILN_CALL local_npc_dialogue_read(KilnEntity npc, KilnNpcDialogueOption* options, uint32_t option_cap,
                                             uint32_t* quest_ids, uint32_t quest_cap, KilnNpcDialogueInfo* out);
void local_npc_dialogue_main();

// Mods' native quests and NPCs (native_pack.cpp): boot-time resource rebuilds.
void native_pack_install();   // kiln_plugin_main: the hook on the game's resource service init
void native_pack_ready();     // on_ready: the resource service may be up already (a client)
bool native_pack_boot();      // on_ready, first: a boot profile (chapter 08) registers the prepare with kiln.boot
std::string native_pack_manifest();
bool native_pack_resolve(const std::string& lower_name, uint32_t* id);  // "<mod>:<name>" (lower case)

// The Mother Flame's level (flame.cpp): the service functions and the program's registration (on_ready).
KilnResult KILN_CALL flame_status(KilnFlameStatus* out);
KilnResult KILN_CALL flame_set(KilnOwner owner, uint32_t level, uint64_t* out_request);
KilnResult KILN_CALL flame_result(uint64_t request, KilnFlameResult* out);
void flame_ready();

// NpcRegistry unlock state of the server world's catalog (quests.npc): pages[0] bit i = entry i unlocked, pages[1]
// bit i = entry 64 + i (only when *npages is 2: the registry's second page matches its cache); false when unreadable
// or not computed yet. *count: the registry's entries.
bool npc_unlock_pages_server(uint64_t pages[2], uint32_t* npages, uint16_t* version, uint32_t* count);

// A reason for KilnKnowledgeStatus.reason (the first one stays), from outside knowledge.cpp. Logs nothing.
void knowledge_reason(const std::string& text);

// The roster (roster.cpp; roster_core.h; docs/re/npc-roster.md).
void roster_main();   // kiln_plugin_main: what this side has for the second page; the two worlds' Post callbacks
void roster_ready();  // on_ready: the capability rows npcs.*
// The boot build's question (questpack.h GameData::roster_max): 64, or 128 with the second page installed now.
uint32_t roster_max(uint32_t needed, std::string* why);
// The boot build's roster: the collection's ids before it and the ids it added (both sorted).
void roster_built(std::vector<uint32_t> boot_ids, std::vector<uint32_t> kiln_ids);
uint32_t roster_limit();  // 64 or 128
// The summoning menu's lists (summon_room.cpp; summon_room_core.h; docs/re/npc-roster.md "The summoning menu"): the game's lists
// of villagers hold 16 and have no allocator; with a mod's roster NPCs a client hooks the one function that grows them.
void summon_room_main();    // kiln_plugin_main: whether this client's build has the function and the layout
void summon_room_wanted();  // the boot build added roster NPCs: the hook goes in now (a client only)
// The journal's lists (directory_room.cpp; docs/re/npc-roster.md "The journal's lists"): the NPC Directory's list of one tab
// and the document browser's hold 64 and have no allocator; the same way, for them.
void directory_room_main();    // kiln_plugin_main: whether this client's build has the function and the layout
void directory_room_wanted();  // the boot build added roster NPCs: the hook goes in now (a client only)
void roster_world_event(const KilnWorldEvent* e);
// The start stops here, before any world loads (start_stop.cpp; the texts in start_stop.h), for `kind`:
//  - StartStop::Roster: the boot build could not hold the mods' roster (more than 128 entries, or more than 64 where
//    the second page cannot be installed); KILN_KNOW_ROSTER_EXIT_CODE, kiln/state/roster-refused.json.
//  - StartStop::Content: the whole build of the mods' native quests and NPCs failed and nothing of it is served
//    (native_pack.cpp); KILN_KNOW_CONTENT_EXIT_CODE, kiln/state/content-refused.json.
// The state file, the error line, kiln.boot's stop_start (an issue per mod, its stop line, progress.json "failed",
// boot.json "boot"."stop"), on a client a message box; then the process ends with the kind's code. `mods`: the mods
// whose content is involved. Call with no lock held. Does not return, except when a world is present or has run in
// this process already (a start-time call only: ending the process then could lose play): then it logs that the start
// could not be stopped.
enum class StartStop : uint8_t;
void refuse_start(StartStop kind, const std::string& why, const std::vector<std::string>& mods);
// kiln_plugin_main: the state file of a start an earlier stop ended moves aside (<file>.last.json).
void start_stop_main();
// One registry's pages (as npc_unlock_pages_server, for any registry).
bool npc_unlock_pages(uintptr_t registry, uint64_t pages[2], uint32_t* npages, uint16_t* version, uint32_t* count);
KilnResult KILN_CALL roster_world(uint32_t kind, uint32_t* out_generation, uint32_t* out_readiness);
KilnResult KILN_CALL roster_budget(uint32_t kind, uint32_t generation, KilnCapacityInfo* out);
KilnResult KILN_CALL npc_unlock_at(uint32_t kind, uint32_t generation, uint32_t npc_id, KilnNpcUnlockReply* out);
// knowledge.cpp: a roster change into the event ring (KILN_KNOW_EVENT_ROSTER). Any thread.
void emit_roster_change(uint32_t kind, uint32_t generation, uint32_t npc_id, uint8_t before, uint8_t after, uint16_t version,
                        uint64_t revision, uint64_t step);

}  // namespace kiln::knowledge
