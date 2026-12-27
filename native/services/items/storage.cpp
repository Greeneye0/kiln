// SPDX-License-Identifier: MIT
// gate: binder inventoryState (player storage: a holder's slots parked and restored by kiln.items)
// gate: raw-function (non-function template GUID data pointer: items/PageTemplateGuid)
// Player storage: native-only capture hooks; persistence pumps at captures-done and quiescent Post housekeeping.
#include "../owner_retire.h"
#include "storage.h"
#include "carried_map.h"
#include "instances.h"
#include "../characters/kiln_characters.h"
#include "../spawn/midstep.h"
#include "game_functions/characters.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/saves.g.h"
#include "game_functions/spawn.g.h"
#include "game_functions/world.g.h"
#include "services/kiln_caps.h"
#include "services/kiln_gamedata.h"
#include "services/kiln_hooks.h"
#include "services/kiln_players.h"
#include "services/kiln_playerstate.h"
#include "services/kiln_saves.h"
#include "services/kiln_types.h"
#include "storage_client_guard.h"
#include "storage_engine.h"
#include "storage_guard.h"
#include "xfer.h"
#include <atomic>
#include <mutex>
#include <windows.h>
namespace kitems {
KilnResult items_item_info(uint32_t, KilnItemInfo*);
namespace {
namespace gf = kiln::gate::functions;
using namespace storage;
std::recursive_mutex storage_mu;
std::recursive_mutex callback_mu;
Model model;
const KilnApi* api = nullptr;
const KilnWorldApi* world_api = nullptr;
const KilnTypesApi* types_api = nullptr;
const KilnPlayersApi* players_api = nullptr;
const KilnSavesApi* saves_api = nullptr;
KilnOwner stage_owner = 0;
KilnStorageStageFn stage_fn = nullptr;
void* stage_user = nullptr;
std::atomic<bool> enabled{false};
bool stage_point = false, post_point = false;
uint32_t reason = KILN_CAP_REASON_SYMBOL_MISSING;
std::string detail = "player storage is starting";
uint64_t step = 0, restore_count = 0, capture_count = 0;
// What Kiln saw of each slot's connections, by the player record's handle (slot | generation << 6: every login has its
// own, also across the worlds of one process). 0: none.
struct Connections {
    uint32_t login = 0;   // the login watched from its start (watch_logins)
    uint32_t applied = 0; // the one characters/JoinApply ran for, whatever came of it: its character has a save
    uint32_t entry = 0;   // the one the slot's model entry was joined for
    uint32_t refused = 0; // an unsaved character whose world save could not be read (join_unsaved)
};
constexpr uint32_t kAnyConnection = UINT32_MAX; // Connections::applied: the record's handle could not be read
std::array<Connections, 16> connections{};
std::atomic<bool> join_hook_lost{false}; // kiln.gate.functions dropped the JoinApply hook after a fault
// The "why is this storage not ready" line (report_not_ready), per slot and connection.
struct Waiting {
    uint32_t connection = 0, lines = 0;
    uint64_t in_game = 0, held = 0; // ms the player has been in game, and the cause has been the same
    uint64_t cause = 0, said = 0;
};
std::array<Waiting, 16> waiting{};
uint64_t last_not_ready_check = 0;
thread_local int read_slot = -1;
// Carried pairs (carried_map.h): the scopes the converters are observed in. Server thread only, set and cleared by the
// Capture and JoinApply hooks around the game's own conversions; a pointer here never outlives the hook pair.
struct CarriedScope {
    bool active = false, overflow = false, has_character = false;
    uint32_t slot = 0;
    uintptr_t character = 0;
    std::vector<carried::Seen> seen;
    uint64_t epoch = 0;
    std::vector<std::pair<uint32_t, uint32_t>> stamps;
    Inventory read; // join: the character as the game read it
};
thread_local CarriedScope capture_scope, join_scope;
carried::Store carried_maps;
std::atomic<bool> carried_on{false};
std::string carried_detail = "items.storage.carried is starting";
constexpr size_t kJoinDepth = 4;
struct JoinSlotFrame {
    void* result_out = nullptr;
    int prev_slot = -1;
};
thread_local JoinSlotFrame join_slot_stack[kJoinDepth]{};
thread_local size_t join_slot_depth = 0;
thread_local size_t join_slot_overflow = 0;
thread_local bool in_post = false;
Access structural_access{};
std::vector<Holder> garbage;
struct HolderRetry {
    uint64_t join;
    uintptr_t world;
    void* storage;
    uint32_t registration;
};
// At most one deferred pre-create attempt per live join/key/registration. No native failure enters this map.
std::map<std::pair<uint32_t, std::string>, HolderRetry> holder_retries;
struct Ref {
    uint32_t slot;
    uint64_t join;
    std::string key;
    uint32_t equip, index;
    bool only_empty = false;
};
struct Park {
    uint32_t slot;
    uint64_t join;
    std::string key;
    uint32_t reason;
    bool unpark;
    bool retired = false; // the owner went away: tearing its holder down is housekeeping (handle 0)
};
std::deque<Ref> refs;
std::deque<Park> parks;
struct Death {
    uint32_t slot, grave, mode;
    uint64_t join, submitted;
    std::vector<uint32_t> holders;
};
std::deque<Death> deaths;
struct Return {
    KilnOwner owner = 0;
    uint64_t ticket = 0, join = 0, submitted = 0;
    uint32_t slot = 0, target = 0, phase = 0, original_slots = 0, reason = 0;
    std::string key, internal_key;
    KilnStorageReturnFn done = nullptr;
    void* user = nullptr;
    Holder holder;
    std::array<uint16_t, 64> original_indices{};
    KilnStorageReturnResult result{};
    bool all_moved = false, equipment_return = false;
    // An automatic equipment return that rebuilt nothing, and the item registry's size when it found that out.
    bool unbuildable = false;
    uint32_t registry = 0;
};
std::deque<Return> returns;
struct ReturnDone {
    KilnOwner owner;
    KilnStorageReturnFn fn;
    void* user;
    KilnStorageReturnResult result;
};
std::deque<ReturnDone> returned;
uint64_t next_return = 1;
struct GraveBefore {
    uint32_t player = 0, mode = 0;
};
std::map<uint32_t, GraveBefore> grave_before;
std::set<uint32_t> graves_done;
KilnHandle death_before_wrap = 0, death_after_wrap = 0;
int32_t loot_list = -1, loot_slot = -1, settings_list = -1, settings_slot = -1;
uint32_t loot_state_offset = 0, tombstone_mode_offset = 0;
struct DeathSlice {
    KilnGameSlice* slice;
    bool before;
};
int64_t player_stride = 0, account_offset = 0, id_offset = 0, state_offset = -1;
std::array<int64_t, 7> binding_offsets{};
std::array<uint8_t, 128> bindings{};
SaveWatch save_watch;
bool dropped_capture_batch = false;
uint32_t refused_capture_slots = 0;
std::vector<ClientActionLayout> client_actions;
uint32_t input_size = 0, consumed_size = 0;
std::atomic<uint32_t> main_baseline{5}; // read by the join's read hook outside the model mutex
std::atomic<bool> baseline_authored{false};
KilnHandle retiring_subscription = 0;
KilnStr str(const char* s) { return {s, std::strlen(s)}; }
bool same(KilnStr s, const char* text) {
    return s.ptr && s.len == std::strlen(text) && !std::memcmp(s.ptr, text, s.len);
}
bool storage_copy(void* out, const void* in, size_t n) {
    __try {
        if (!in)
            return false;
        std::memcpy(out, in, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T> bool load(const void* p, size_t off, T* out) {
    return p && storage_copy(out, static_cast<const uint8_t*>(p) + off, sizeof(T));
}
uint32_t hash_name(const char* name) {
    uint32_t h = 2166136261u;
    for (const char* p = "keen::ecs::"; *p; ++p)
        h = (h ^ static_cast<uint8_t>(*p)) * 16777619u;
    for (; *name; ++name)
        h = (h ^ static_cast<uint8_t>(*name)) * 16777619u;
    return h;
}
void report(const char* name, uint32_t state, uint32_t why, const char* text) {
    auto caps = static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), 1));
    if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report))
        caps->report(items_owner(), str(name), state, why, str(text));
}
void off(uint32_t why, const std::string& text) {
    enabled = false;
    reason = why;
    detail = text;
    items_log(KILN_LOG_ERROR, "player-storage: %s", text.c_str());
    report("items.storage", KILN_CAP_UNAVAILABLE, why, text.c_str());
}
const char* holder_stage(HolderStage stage) {
    switch (stage) {
    case HolderStage::Preconditions: return "preconditions";
    case HolderStage::World: return "world";
    case HolderStage::Gate: return "gate";
    case HolderStage::RootCreate: return "root-create";
    case HolderStage::PageCreate: return "page-create";
    case HolderStage::SetupLookup: return "setup-lookup";
    case HolderStage::SetupCopy: return "setup-copy";
    default: return "none";
    }
}
std::string holder_failure(const HolderBuild& b) {
    char text[640]{};
    const auto& c = b.cleanup;
    std::snprintf(text, sizeof text,
                  "items.storage: holder/page creation failed stage=%s page=%d root=%u pages=%u "
                  "native=%s raw=%u native_error=0x%08x setup_size=%llu stage_error=0x%08x "
                  "cleanup=%s cleanup_calls=%u/%u cleanup_last_raw=%u cleanup_last_error=0x%08x "
                  "cleanup_failed_entity=%u cleanup_failed_raw=%u cleanup_failed_error=0x%08x",
                  holder_stage(b.stage), b.page == UINT32_MAX ? -1 : static_cast<int>(b.page), b.root, b.pages,
                  !b.native.called ? "not-called" : b.native.error ? "fault" : "returned", b.native.value,
                  b.native.error, static_cast<unsigned long long>(b.setup_size), b.error,
                  !c.attempted ? (b.native.called ? "not-attempted-unverified" : "not-needed")
                               : c.reported_ok ? "reported-ok-unverified" : "failed-unverified",
                  c.succeeded, c.calls, c.last.value, c.last.error, c.failed_entity, c.first_failed.value,
                  c.first_failed.error);
    return text;
}
void resolve_main_baseline() {
    const uint32_t old_baseline = main_baseline.load();
    const bool old_authored = baseline_authored.load();
    static bool reported = false;
    uint32_t pages = 5;
    bool authored = false;
    auto gd = static_cast<const KilnGamedataApi*>(api->service(str(KILN_GAMEDATA_SERVICE), 1));
    if (gd && gd->header.size >= offsetof(KilnGamedataApi, get) + sizeof(gd->get) && gd->find && gd->get) {
        KilnGdEntry entry{};
        entry.size = sizeof entry;
        KilnContentValue current{}, original{};
        if (gd->find(KILN_GD_TEMPLATES, str("c3db66d6-89a5-4a6c-a8e3-d9a1f6009812"), &entry) == KILN_OK &&
            gd->get(KILN_GD_TEMPLATES, entry.id, str("InventorySetup.genericSlotCount"), &current, &original) ==
                KILN_OK &&
            original.type == KILN_CV_INT && original.i > 0 && original.i <= 128) {
            pages = static_cast<uint32_t>((original.i + 7) / 8);
            authored = true;
        }
    }
    // one store each: the join's read hook never sees a half-updated baseline
    main_baseline = pages;
    baseline_authored = authored;
    if (reported && old_baseline == pages && old_authored == authored)
        return;
    reported = true;
    items_log(KILN_LOG_INFO, "player-storage: main-page baseline %u (%s)", pages,
              authored ? "1_Player original InventorySetup" : "baseline from the authored default");
    report("items.storage.main_page_baseline", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
           authored ? "1_Player original InventorySetup.genericSlotCount"
                    : "5 pages: baseline from the authored default");
}
bool structural_gate() {
    return in_post && api && api->on_tick_thread() && api->server_world() &&
           kspawn::structural_gate(true, world_api, types_api) == kspawn::Gate::Ok;
}
uintptr_t live_server_world() { return api ? api->server_world() : 0; }
bool symbol(const char* name, uintptr_t* out) {
    if (api->symbol(str(name), out) == KILN_OK && *out)
        return true;
    detail = std::string("symbol missing: ") + name;
    return false;
}
bool constant(const char* name, int64_t* out) {
    if (api->constant(str(name), out) == KILN_OK)
        return true;
    detail = std::string("constant missing: ") + name;
    return false;
}
bool gf_resolved(const char* name, bool ok) {
    if (ok)
        return true;
    detail = std::string("symbol missing: ") + name;
    return false;
}
bool gf_address(const char* name, uintptr_t at, uintptr_t* out) {
    if (at) {
        *out = at;
        return true;
    }
    detail = std::string("symbol missing: ") + name;
    return false;
}
const KilnHooksApi* hooks_v2_api() {
    return api ? static_cast<const KilnHooksApi*>(api->service(str(KILN_HOOKS_SERVICE), 2)) : nullptr;
}
// The module that holds an address (its file name, never the path, and the offset), or an empty name (a hook's relay or
// stub memory, or nothing mapped).
ModulePlace module_place(uintptr_t at) {
    HMODULE m = nullptr;
    wchar_t path[MAX_PATH]{};
    if (!at ||
        !GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(at), &m) ||
        !GetModuleFileNameW(m, path, MAX_PATH))
        return {};
    const wchar_t* name = path;
    for (const wchar_t* c = path; *c; ++c)
        if (*c == L'\\' || *c == L'/')
            name = c + 1;
    char text[MAX_PATH * 3]{};
    if (!WideCharToMultiByte(CP_UTF8, 0, name, -1, text, sizeof text, nullptr, nullptr) || !text[0])
        return {};
    return {text, static_cast<uint64_t>(at - reinterpret_cast<uintptr_t>(m))};
}
// Live code Kiln may chain a hook on: the exe file's, or changed only by Kiln's own hook registry (another Kiln owner's
// detour, which the new link joins). Otherwise detail says why, where another module's jump leads (through its relay)
// and what to do, with the bytes kiln.hooks saw.
bool qualified(uintptr_t at, const char* name) {
    const auto* hooks = hooks_v2_api();
    const auto v = code_verdict(hooks, at);
    if (v.ok)
        return true;
    uintptr_t to = 0;
    ModulePlace where;
    if (v.jump) {
        auto read = [hooks](uintptr_t a, void* out, size_t n) { return hooks->read && hooks->read(a, out, n) == KILN_OK; };
        to = follow_jumps(v.jump, read, &module_place);
        where = module_place(to);
    }
    detail = code_refusal(name, v, to, where);
    return false;
}
bool field(const char* type, const char* name, uint32_t* out, uint32_t wanted) {
    if (!types_api)
        return false;
    auto t = types_api->type_by_name(str(type));
    KilnTypeInfo info{};
    info.size = sizeof info;
    if (!t || types_api->type_info(t, &info) != KILN_OK)
        return false;
    for (uint32_t i = 0; i < info.field_count; ++i) {
        KilnTypeField f{};
        if (types_api->type_field(t, i, &f) != KILN_OK || !same(f.name, name))
            continue;
        KilnTypeInfo v{};
        v.size = sizeof v;
        if (types_api->type_info(f.type, &v) != KILN_OK || v.type_size != wanted || f.offset > info.type_size ||
            wanted > info.type_size - f.offset)
            return false;
        *out = static_cast<uint32_t>(f.offset);
        return true;
    }
    return false;
}
const uint8_t* player_record(uint32_t slot) {
    if (!players_api || !players_api->status || slot >= 16)
        return nullptr;
    KilnPlayersStatus st{};
    st.size = sizeof st;
    if (players_api->status(&st) != KILN_OK || !st.records || !st.server_players)
        return nullptr;
    return reinterpret_cast<const uint8_t*>(st.server_players) + slot * player_stride;
}
// The record's handle (+0), 0 when it cannot be read.
uint32_t connection(uint32_t slot) {
    uint32_t handle = 0;
    auto p = player_record(slot);
    return p && load(p, 0, &handle) ? handle : 0;
}
bool identity(uint32_t slot, uint64_t* account, std::array<uint8_t, 16>* id) {
    auto p = player_record(slot);
    return p && load(p, account_offset, account) && storage_copy(id->data(), p + id_offset, 16);
}
Player* player_entity(uint32_t entity) {
    for (auto& [s, p] : model.players)
        if (p.witness.player == entity && !(p.witness.flags & KIS_WITNESS_LEFT))
            return &p;
    return nullptr;
}
// A slot's player as long as it is the same join (and, when `live`, has not left). A hint releases the model mutex,
// so Post re-finds its player, holder and registration after every hint instead of keeping iterators across it.
Player* joined(uint32_t slot, uint64_t join, bool live = true) {
    auto i = model.players.find(slot);
    if (i == model.players.end() || i->second.witness.join != join ||
        (live && (i->second.witness.flags & KIS_WITNESS_LEFT)))
        return nullptr;
    return &i->second;
}
// Another connection already holds this slot (same entity id, different handle): never inspect its components for the
// old entry.
bool slot_reassigned(const Player& p) {
    const uint32_t slot = p.witness.slot;
    if (slot >= 16)
        return false;
    const uint32_t entry = connections[slot].entry;
    if (!entry)
        return false;
    const uint32_t now = connection(slot);
    return now != 0 && now != entry;
}
// True when the player's connection is leaving, gone, or replaced (live record when readable, else players_api's
// snapshot). Without players_api (unit tests), returns true so the component check decides alone.
bool player_leaving_or_gone(const Player& p) {
    if ((p.witness.flags & KIS_WITNESS_LEFT) || slot_reassigned(p))
        return true;
    if (!players_api)
        return true;
    const uint32_t slot = p.witness.slot;
    const uint32_t entry = slot < 16 ? connections[slot].entry : 0;
    if (const uint8_t* rec = player_record(slot)) {
        uint32_t handle = 0;
        if (load(rec, 0, &handle)) {
            if (!handle || (entry && handle != entry))
                return true;
            if (state_offset >= 0) {
                uint8_t st = 0;
                if (load(rec, static_cast<size_t>(state_offset), &st))
                    return st == 0 || st >= 4;
            }
        }
    }
    if (p.leaving)
        return true;
    if (!players_api->get || !p.witness.player)
        return false;
    KilnPlayer player{};
    player.size = sizeof player;
    if (players_api->get(p.witness.player, &player) != KILN_OK || player.state == KILN_PLAYER_LEAVING)
        return true;
    return entry && player.handle && player.handle != entry;
}
// The game took this player's character out of the world: either another connection already holds the slot, or the
// player is leaving/gone and its entity no longer has InventorySetup. An applied player still in game (or not yet
// applied) is never treated as gone, even if InventorySetup is momentarily absent.
bool character_gone(const Player& p) {
    if (slot_reassigned(p))
        return true;
    if (!p.applied || !p.witness.player || !api || !api->server_world())
        return false;
    if (!player_leaving_or_gone(p))
        return false;
    uint8_t setup[84]{};
    return !component_copy(api->server_world(), kHashInventorySetup, p.witness.player, setup, sizeof setup);
}
Entry entry_for(const std::string& key, uint32_t kind, uint32_t slots, uint32_t why = 0) {
    Entry e;
    e.row.size = sizeof e.row;
    e.row.kind = kind;
    e.row.slots = slots;
    e.row.reason = why;
    std::snprintf(e.row.key, sizeof e.row.key, "%s", key.c_str());
    std::fill(std::begin(e.row.refs), std::end(e.row.refs), KIS_REF_NONE);
    return e;
}
bool garbage_contains(uint32_t entity) {
    for (const auto& h : garbage)
        if (h.entity == entity || std::find(h.pages.begin(), h.pages.end(), entity) != h.pages.end())
            return true;
    return false;
}
bool contains(uint32_t entity) {
    std::lock_guard lock(storage_mu);
    return model.entity_owner(entity) != 0 || garbage_contains(entity);
}
bool holder_kind(uint32_t entity) {
    std::lock_guard lock(storage_mu);
    if (model.is_holder(entity))
        return true;
    for (const auto& h : garbage)
        if (h.entity == entity)
            return true;
    return false;
}
bool mutable_storage(uint32_t entity) {
    std::lock_guard lock(storage_mu);
    return !contains(entity) || (!garbage_contains(entity) && enabled && model.bound());
}
bool actor(uint32_t entity, uint32_t player) {
    std::lock_guard lock(storage_mu);
    return model.actor_allowed(entity, player);
}
bool accepts(uint32_t entity, uint32_t item, bool pide, uint64_t slot) {
    std::lock_guard lock(storage_mu);
    for (const auto& [s, p] : model.players)
        for (const auto& [key, h] : p.holders) {
            bool root = h.entity == entity;
            auto page = std::find(h.pages.begin(), h.pages.end(), entity);
            if (!root && page == h.pages.end())
                continue;
            auto r = model.registrations.find(key);
            if (r == model.registrations.end())
                return false;
            ItemTraits info{};
            if (!item_traits(structural_access.items, item, &info))
                return false;
            if (slot) {
                auto it = std::find(h.pages.begin(), h.pages.end(), KILN_SLOT_INVENTORY(slot));
                if (it == h.pages.end() || size_t(it - h.pages.begin()) * 8 + KILN_SLOT_INDEX(slot) >= r->second.slots)
                    return false;
            }
            return r->second.filter.allows(item, info.category, info.equip, pide || info.pide);
        }
    return true;
}
uint32_t root_of(uint32_t entity) {
    std::lock_guard lock(storage_mu);
    for (const auto& [s, p] : model.players)
        for (const auto& [key, h] : p.holders)
            if (h.entity == entity || std::find(h.pages.begin(), h.pages.end(), entity) != h.pages.end())
                return h.entity;
    return 0;
}
const StorageGuards guards{&contains, &holder_kind, &accepts, &actor, &root_of, &mutable_storage};
bool build_bindings(const Access& a) {
    void* registry = nullptr;
    if (!load(a.storage, 0, &registry) || !registry)
        return false;
    const char* names[]{"ColorPaletteItem", "Durability",       "Fuel",         "Level",
                        "PerkContainer",    "PerkContainerNew", "WeaponGemSlot"};
    for (size_t i = 0; i < 7; ++i) {
        uint32_t hash = hash_name(names[i]);
        uint16_t index = 0;
        const auto cr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &hash);
        if (!cr.ok() || !cr.value || !storage_copy(&index, cr.value, sizeof index))
            return false;
        if (binding_offsets[i] < 0 || binding_offsets[i] + 2 > bindings.size())
            return false;
        std::memcpy(bindings.data() + binding_offsets[i], &index, 2);
    }
    return true;
}
std::vector<Full> group_entries(std::vector<Entry>*);
Return* return_for(const std::string& key) {
    for (auto& q : returns)
        if (q.internal_key == key)
            return &q;
    return nullptr;
}
bool freeze_return(Return& q, void* attrs, void* bind, EntityRef* entity, Entry* out) {
    // the records keep the reason they were parked with (a held bag stays held while it is being returned)
    *out = entry_for(q.key, KIS_ENTRY_PARKED, std::max(q.original_slots, 64u), q.reason);
    if (!freeze_holder(q.holder, attrs, bind, entity, out))
        return false;
    for (auto& r : out->records) {
        if (r.slot >= q.original_indices.size())
            return false;
        r.slot = q.original_indices[r.slot];
        r.data[0] = static_cast<uint8_t>(r.slot);
    }
    return true;
}
bool freeze(Player& p, void* attrs, void* bind, EntityRef* entity, std::vector<Entry>* out) {
    *out = p.entries;
    for (auto& [key, h] : p.holders) {
        auto r = model.registrations.find(key);
        Entry e;
        if (r == model.registrations.end()) {
            auto* q = return_for(key);
            if (q) {
                if (!freeze_return(*q, attrs, bind, entity, &e))
                    return false;
            } else {
                e = entry_for(key, KIS_ENTRY_PARKED, h.slots, KIS_PARK_UNREGISTERED);
                if (!freeze_holder(h, attrs, bind, entity, &e))
                    return false;
            }
        } else {
            e = entry_for(key, KIS_ENTRY_LIVE, r->second.slots);
            if (!freeze_holder(h, attrs, bind, entity, &e))
                return false;
        }
        h.stacks = static_cast<uint32_t>(e.records.size());
        std::copy(std::begin(e.row.refs), std::end(e.row.refs), h.refs.begin());
        out->push_back(std::move(e));
    }
    group_entries(out);
    return true;
}
void begin_save() {
    if (model.active_tag())
        return;
    if (model.drop_complete())
        dropped_capture_batch = true;
    const SaveIdentity& save = save_watch.collect([](uint64_t after, KilnSaveEvent* ev) {
        return saves_api && saves_api->next_event(after, ev) == KILN_OK;
    });
    auto tag = model.begin_batch(save.seq, save.revision, step);
    FILETIME time{};
    GetSystemTimeAsFileTime(&time);
    ULARGE_INTEGER ticks{};
    ticks.LowPart = time.dwLowDateTime;
    ticks.HighPart = time.dwHighDateTime;
    model.metadata(tag, static_cast<int64_t>(ticks.QuadPart / 10000ull - 11644473600000ull), save.guid);
}
// Carried pairs. The character's record list as it is now: {ptr, length}, read through the layout, never kept.
bool carried_list(uintptr_t character, uintptr_t* ptr, uint64_t* len) {
    uint64_t head[2]{};
    if (!character || S.layout.list <= 0 ||
        !storage_copy(head, reinterpret_cast<const void*>(character + static_cast<uintptr_t>(S.layout.list)), sizeof head))
        return false;
    *ptr = static_cast<uintptr_t>(head[0]);
    *len = head[1];
    return true;
}
void carried_seen(CarriedScope& scope, carried::Seen seen) {
    if (scope.seen.size() >= KIS_CARRIED_MAX_PAIRS) {
        scope.overflow = true;
        return;
    }
    if (seen.ok && seen.entity) {
        uint32_t stamp = 0;
        uint64_t epoch = 0;
        seen.ok = instances_capture(seen.entity, seen.record.item, step, &stamp, &epoch) &&
                  (!scope.epoch || scope.epoch == epoch);
        if (seen.ok) {
            scope.epoch = epoch;
            scope.stamps.emplace_back(seen.entity, stamp);
        }
    }
    scope.seen.push_back(std::move(seen));
}
// characters/Capture opens the scope its record conversions are observed in (the player's slot, its character struct).
void on_capture_before(gf::characters::capture::BeforeEvent& ev) {
    if (!carried_on)
        return;
    if (capture_scope.active) { // a nested capture: neither proves anything
        capture_scope.overflow = true;
        return;
    }
    EntityRef entity{};
    capture_scope = {};
    if (!storage_copy(&entity, ev.entityRef, sizeof entity) || entity.id < 1 || entity.id > 16)
        return;
    capture_scope.active = true;
    capture_scope.slot = entity.id - 1;
    capture_scope.character = reinterpret_cast<uintptr_t>(ev.character);
}
// items/RecordFromStack inside a capture: the record's address says where it goes (an optional, or an element of the
// character's list just grown for it); the stack it read says which item entity it came from.
void on_record_from_stack(const gf::items::recordFromStack::Event& ev) {
    auto& scope = capture_scope;
    if (!scope.active)
        return;
    carried::Seen seen;
    Result8 result{};
    uintptr_t list = 0;
    uint64_t len = 0;
    uint32_t stack[3]{};
    const auto record = reinterpret_cast<uintptr_t>(ev.record);
    if (!carried_list(scope.character, &list, &len)) {
        scope.overflow = true;
        return;
    }
    seen.spot = carried::capture_spot(S.layout, scope.character, list, len, record);
    seen.ok = storage_copy(&result, ev.resultOut, sizeof result) && !result.error && record &&
              storage_copy(stack, ev.stack, sizeof stack) &&
              record_from_memory(reinterpret_cast<const uint8_t*>(record), &seen.record);
    seen.ok = seen.ok && stack[0] == seen.record.item;
    seen.entity = stack[2];
    carried_seen(scope, std::move(seen));
}
// items/PideFromRecord inside a join apply, after the game read the character: the item entity it built from a record of
// the read list (by address) or of the worn records' temporary list (by content, in reconcile_join).
void on_pide_from_record(const gf::items::pideFromRecord::Event& ev) {
    auto& scope = join_scope;
    if (!scope.active)
        return;
    carried::Seen seen;
    const auto record = reinterpret_cast<uintptr_t>(ev.record);
    uintptr_t list = 0;
    uint64_t len = 0;
    if (!scope.has_character || !carried_list(scope.character, &list, &len)) {
        scope.overflow = true;
        return;
    }
    seen.spot = carried::join_spot(S.layout, list, len, record);
    seen.ok = record && record_from_memory(reinterpret_cast<const uint8_t*>(record), &seen.record);
    seen.entity = ev.result();
    carried_seen(scope, std::move(seen));
}
// The head of a carried map of `p` in `slot`: the character, its join and the join's witness.
KilnCarriedMap carried_head(const Player& p, uint32_t slot) {
    KilnCarriedMap head{};
    head.size = sizeof head;
    head.join = p.witness.join;
    head.witness = p.witness.witness;
    head.account = p.witness.account;
    std::memcpy(head.character, p.witness.character, 16);
    head.player = p.witness.player;
    head.slot = slot;
    return head;
}
// The capture's pairs, kept with its batch. Caller holds storage_mu.
void carried_capture(const CarriedScope& scope, const void* character, const Player& p, uint32_t slot, uint64_t w) {
    carried::Stored stored;
    Inventory captured;
    auto map = inventory_from_character(character, &captured) ? carried::reconcile_capture(captured, scope.seen, scope.overflow)
                                                           : carried::refused(KIS_MAP_REASON_UNREADABLE);
    stored.head = carried_head(p, slot);
    stored.head.flags = map.flags;
    stored.head.reason = map.reason;
    stored.head.witness = w; // the captured record's, not the join's
    stored.pairs = std::move(map.pairs);
    stored.epoch = scope.epoch;
    stored.stamps = scope.stamps;
    carried_maps.put_capture(p.witness.capture_seq, model.active_tag(), std::move(stored));
}
// A character that has never been saved is not read when it joins: its client uploads only the creator's choices and the
// server spawns it without characters/JoinApply, so there is no characters/Read (docs/re/player-storage.md). True only
// when that is certain: Kiln watched this login from its start and JoinApply never ran for it. Any other character
// without a join (a failed read, a login Kiln did not see) is not known to be new, and its stored copy stays as it is.
bool unsaved(uint32_t slot, uint32_t handle) {
    const auto& c = connections[slot];
    return handle && c.login == handle && c.applied != handle && c.applied != kAnyConnection && !join_hook_lost;
}
void watch_logins() {
    KilnPlayer player{};
    for (uint32_t slot = 0; slot < 16; ++slot) {
        player.size = sizeof player;
        if (players_api->get(slot + 1, &player) != KILN_OK || player.state != KILN_PLAYER_JOINING || !player.handle ||
            connections[slot].login == player.handle)
            continue;
        connections[slot].login = player.handle;
        if (connections[slot].applied == kAnyConnection)
            connections[slot].applied = 0; // it stood for the slot's previous connection
    }
}
// The slot's entry belongs to a player who is gone: no new occupant may use its holders or be paired with it,
// and the carried pairs of its join are nobody's now.
void drop_entry(uint32_t slot, Player& p) {
    for (const auto& [k, h] : p.holders)
        garbage.push_back(h);
    p.holders.clear();
    carried_maps.forget_join(slot);
    if (!(p.witness.flags & KIS_WITNESS_LEFT))
        model.leave(slot);
}
// The first world save captures an unsaved character: join it from that capture, under its player record's identity.
// Only while it is in game. True when this capture joined it; it stages nothing, the stored copy is restored first.
// Such a character brought no items from anywhere, so its join for the carried map is empty and complete.
// Under storage_mu, in the world save: for every other player this is two compares.
bool join_unsaved(uint32_t slot, const void* character) {
    auto& c = connections[slot];
    if (!unsaved(slot, c.login) || c.entry == c.login || connection(slot) != c.login)
        return false;
    KilnPlayer player{};
    player.size = sizeof player;
    if (players_api->get(slot + 1, &player) != KILN_OK || player.handle != c.login || player.state != KILN_PLAYER_IN_GAME)
        return false;
    uint64_t w = 0, account = 0;
    uint32_t witness_flags = 0;
    std::array<uint8_t, 16> id{};
    if (!character_witness(character, &w, main_baseline, &witness_flags) || !identity(slot, &account, &id) ||
        id == std::array<uint8_t, 16>{}) {
        c.refused = c.login;
        return false; // the next world save tries again
    }
    if (auto old = model.players.find(slot); old != model.players.end())
        drop_entry(slot, old->second);
    model.join(slot, account, id, w, step, witness_flags);
    model.applied(slot, slot + 1);
    c.entry = c.login;
    if (carried_on) {
        carried::Stored empty;
        empty.head = carried_head(model.players.at(slot), slot);
        empty.head.flags = KIS_MAP_COMPLETE;
        carried_maps.put_join(slot, std::move(empty));
    }
    items_log(KILN_LOG_INFO,
              "player-storage: slot %u: a new character (the game had no save of it to read at the join); its storage "
              "joins from this world save",
              slot);
    return true;
}
void on_capture_after(gf::characters::capture::AfterEvent& ev) {
    CarriedScope scope = std::move(capture_scope); // the scope ends here, whatever the result: Kiln's own freeze below
    capture_scope = {};                            // converts too, and must never count as the game's
    if (ev.cancelled())
        return;
    Result8 result{};
    EntityRef entity{};
    if (!storage_copy(&result, ev.resultOut, sizeof result) || result.error || !storage_copy(&entity, ev.entityRef, sizeof entity) ||
        entity.id < 1 || entity.id > 16)
        return;
    std::lock_guard lock(storage_mu);
    if (!enabled)
        return;
    const uint32_t slot = entity.id - 1;
    // With carried pairs on, the capture that joins a new character goes on like every later one: its pairs are what the
    // character picked up before this save (the storage is not restored yet, so it stages nothing for it).
    if (join_unsaved(slot, ev.character) && !carried_on)
        return;
    auto p = model.players.find(slot);
    if (p == model.players.end() || (p->second.witness.flags & KIS_WITNESS_LEFT) || slot_reassigned(p->second))
        return; // left (or never read by this Kiln): no new pair for this slot
    uint64_t w = 0;
    std::vector<Entry> entries;
    const uint64_t seq_before = p->second.witness.capture_seq;
    const bool witnessed = character_witness(ev.character, &w);
    bool ok = witnessed &&
              (!p->second.restored || p->second.locked || freeze(p->second, ev.attrs, ev.bindings, &entity, &entries));
    p->second.witness.step = step;
    begin_save();
    model.capture(slot, w, entries, !ok, KILN_CAP_REASON_FAULTED);
    ++capture_count;
    if (!ok)
        refused_capture_slots |= 1u << slot;
    // only a capture this call added to the batch: an earlier capture's seq must never name these pairs
    if (carried_on && scope.active && scope.slot == slot && p->second.witness.capture_seq != seq_before)
        carried_capture(scope, ev.character, p->second, slot, witnessed ? w : 0);
}
// After the game read a character inside JoinApply. The slot's previous character never survives the read: its
// holders go and it is marked left, so a new occupant can neither use its storage nor pair a capture with it.
void after_read(int slot, const void* character) {
    uint64_t w = 0, account = 0;
    uint32_t witness_flags = 0;
    std::array<uint8_t, 16> id{};
    const bool parsed = character_witness(character, &w, main_baseline, &witness_flags);
    const bool known = parsed && identity(static_cast<uint32_t>(slot), &account, &id);
    const uint32_t handle = connection(static_cast<uint32_t>(slot));
    std::lock_guard lock(storage_mu);
    connections[static_cast<uint32_t>(slot)].entry = handle;
    auto old = model.players.find(static_cast<uint32_t>(slot));
    if (old != model.players.end()) {
        for (const auto& [k, h] : old->second.holders)
            garbage.push_back(h);
        if ((!parsed || !known) && !(old->second.witness.flags & KIS_WITNESS_LEFT))
            model.leave(static_cast<uint32_t>(slot));
    }
    if (!parsed) {
        off(KILN_CAP_REASON_SYMBOL_MISSING,
            "items.storage: a character read at a join does not match characters/struct.* (inventory layout)");
        return;
    }
    if (!known) {
        items_log(KILN_LOG_ERROR, "player-storage: no account or character id for slot %d; storage stays inactive "
                                  "for this character", slot);
        report("items.storage.persistence_health", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "a joining character has no account or character id");
        return;
    }
    model.join(static_cast<uint32_t>(slot), account, id, w, step, witness_flags);
}
void on_read_after(gf::characters::read::AfterEvent& ev) {
    if (ev.cancelled())
        return;
    Result8 r{};
    if (read_slot >= 0 && storage_copy(&r, ev.resultOut, sizeof r) && !r.error) {
        after_read(read_slot, ev.character);
        auto& scope = join_scope;
        if (scope.active && scope.slot == static_cast<uint32_t>(read_slot)) {
            if (scope.has_character || !inventory_from_character(ev.character, &scope.read))
                scope.overflow = true; // a second read, or one Kiln cannot decode: the join's pairs prove nothing
            else {
                scope.has_character = true;
                scope.character = reinterpret_cast<uintptr_t>(ev.character);
            }
        }
    }
}
void on_join_apply_before(gf::characters::joinApply::BeforeEvent& ev) {
    if (ev.cancelled())
        return;
    if (join_slot_overflow > 0 || join_slot_depth >= kJoinDepth) {
        ++join_slot_overflow;
    } else {
        join_slot_stack[join_slot_depth++] = JoinSlotFrame{ev.resultOut, read_slot};
    }
    read_slot = ev.slot < 16 ? static_cast<int>(ev.slot) : -1;
    if (carried_on) {
        if (join_scope.active)
            join_scope.overflow = true; // nested join applies: the outer one's pairs prove nothing
        else if (ev.slot < 16) {
            join_scope = {};
            join_scope.active = true;
            join_scope.slot = ev.slot;
        }
    }
    if (ev.slot < 16) {
        std::lock_guard lock(storage_mu);
        const uint32_t handle = connection(ev.slot);
        connections[ev.slot].applied = handle ? handle : kAnyConnection;
    }
}
void on_join_apply_after(gf::characters::joinApply::AfterEvent& ev) {
    if (join_slot_overflow > 0) {
        --join_slot_overflow;
        read_slot = -1;
    } else if (join_slot_depth > 0 && join_slot_stack[join_slot_depth - 1].result_out == ev.resultOut) {
        --join_slot_depth;
        read_slot = join_slot_stack[join_slot_depth].prev_slot;
    }
    CarriedScope scope;
    if (join_scope.active && (join_scope.slot == ev.slot || join_scope.overflow)) {
        scope = std::move(join_scope);
        join_scope = {};
    }
    Result8 r{};
    const bool applied = !ev.cancelled() && ev.slot < 16 && storage_copy(&r, ev.resultOut, sizeof r) && !r.error;
    if (applied) {
        std::lock_guard lock(storage_mu);
        model.applied(ev.slot, ev.slot + 1);
    }
    if (carried_on && scope.active && scope.slot == ev.slot && ev.slot < 16) {
        std::lock_guard lock(storage_mu);
        auto p = model.players.find(ev.slot);
        if (p == model.players.end() || (p->second.witness.flags & KIS_WITNESS_LEFT)) {
            carried_maps.forget_join(ev.slot);
            return;
        }
        auto map = scope.has_character ? carried::reconcile_join(scope.read, scope.seen, scope.overflow, applied)
                                       : carried::refused(applied ? KIS_MAP_REASON_UNREADABLE : KIS_MAP_REASON_NOT_APPLIED);
        carried::Stored stored;
        stored.head = carried_head(p->second, ev.slot);
        stored.head.flags = map.flags;
        stored.head.reason = map.reason;
        stored.pairs = std::move(map.pairs);
        stored.epoch = scope.epoch;
        stored.stamps = std::move(scope.stamps);
        carried_maps.put_join(ev.slot, std::move(stored));
    }
}
void capture_diagnostics() {
    bool dropped = false;
    uint32_t refused = 0;
    {
        std::lock_guard lock(storage_mu);
        dropped = dropped_capture_batch;
        refused = refused_capture_slots;
        dropped_capture_batch = false;
        refused_capture_slots = 0;
    }
    if (dropped) {
        items_log(KILN_LOG_WARN, "player-storage: dropping an untaken completed batch before the next capture");
        report("items.storage.persistence_health", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "previous capture batch was not taken");
    }
    if (refused) {
        items_log(KILN_LOG_ERROR, "player-storage: refused freeze for slot mask 0x%x; no new pair staged", refused);
        report("items.storage.persistence_health", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "one or more storage captures were refused");
    }
}
bool call_stage(KilnStorageStageFn fn, void* user, uint32_t kind = KIS_EVENT_BATCH) {
    __try {
        fn(kind, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// Caller owns callback_mu before storage_mu. Never enter managed code holding the model mutex.
bool housekeeping(uint32_t kind, std::unique_lock<std::recursive_mutex>& lock) {
    if (!model.bound() || !stage_fn)
        return true;
    auto fn = stage_fn;
    auto user = stage_user;
    const auto owner = stage_owner;
    lock.unlock();
    // Retirement is a closed stage, not a persistence fault. Keep the holder for a later stage.
    if (kiln::retire::gone(owner)) {
        lock.lock();
        return false;
    }
    bool ok = call_stage(fn, user, kind);
    lock.lock();
    if (!ok) {
        stage_fn = nullptr;
        stage_user = nullptr;
        off(KILN_CAP_REASON_FAULTED, "items.storage: persistence housekeeping faulted; holder retained");
    }
    return ok;
}
void on_captures_done_after(gf::saves::capturesDone::AfterEvent& ev) {
    if (ev.cancelled())
        return;
    std::lock_guard callback_lock(callback_mu);
    KilnOwner owner = 0;
    KilnStorageStageFn fn = nullptr;
    void* user = nullptr;
    std::vector<std::pair<uint32_t, uint64_t>> left;
    {
        std::lock_guard lock(storage_mu);
        if (!enabled)
            return;
        if (!model.active_tag())
            begin_save();
        auto tag = model.active_tag();
        for (auto& [slot, p] : model.players)
            if (p.leaving && model.flag_leaving(tag, slot, p.witness.join))
                left.emplace_back(slot, p.witness.join);
        model.complete();
        if (model.bound()) {
            owner = stage_owner;
            fn = stage_fn;
            user = stage_user;
        }
    }
    capture_diagnostics();
    if (kiln::retire::gone(owner)) fn = nullptr;
    bool stage_ok = fn && call_stage(fn, user);
    if (fn && !stage_ok) {
        std::lock_guard lock(storage_mu);
        stage_fn = nullptr;
        stage_user = nullptr;
        items_log(KILN_LOG_ERROR, "player-storage: the persistence stage faulted; batch remains available");
        report("items.storage.persistence_health", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "captures-done callback faulted");
    }
    if (stage_ok)
        report("items.storage.persistence_health", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
               "capture stage delivered; durability is reported by kiln.saves");
    {
        std::lock_guard lock(storage_mu);
        for (auto [slot, join] : left) {
            auto i = model.players.find(slot);
            if (i == model.players.end() || i->second.witness.join != join)
                continue;
            for (const auto& [key, h] : i->second.holders)
                garbage.push_back(h);
            model.leave(slot);
        }
    }
}
bool get_component_pair(uintptr_t world, uint32_t player, PtrSize* pi, PtrSize* used) {
    return gf::world::getComponent::call(items_owner(), pi, reinterpret_cast<void*>(world), hash_name("PlayerInput"), player).ok() &&
           gf::world::getComponent::call(items_owner(), used, reinterpret_cast<void*>(world), hash_name("ServerConsumedPlayerInput"), player).ok() &&
           pi->ptr && used->ptr;
}
std::set<uint32_t> unreadable_pages;
// The guard never stops guarding: a fault turns storage off once (no more moves or captures) and the scan goes on.
void guard_fault(const char* text) {
    if (enabled)
        off(KILN_CAP_REASON_FAULTED, text);
}
void guard_client_inputs(uintptr_t storage) {
    std::lock_guard lock(storage_mu);
    if (!api->on_tick_thread() || storage != api->server_world() + E.world_storage)
        return;
    std::set<uint32_t> entities;
    for (const auto& h : garbage) {
        entities.insert(h.entity);
        for (auto page : h.pages)
            entities.insert(page);
    }
    for (const auto& [slot, p] : model.players)
        for (const auto& [key, h] : p.holders) {
            entities.insert(h.entity);
            for (auto page : h.pages) {
                entities.insert(page);
                uint32_t inv[24]{};
                // A page the game already removed (a leaving player's owned entities) has no items to add; its id and
                // the holder's stay refused, and every other player stays guarded.
                if (!component_copy(api->server_world(), kHashInventory, page, inv, 96)) {
                    if (!character_gone(p) && unreadable_pages.insert(page).second)
                        items_log(KILN_LOG_WARN, "player-storage: client guard cannot read storage page %u", page);
                    continue;
                }
                for (unsigned i = 0; i < 8; ++i)
                    if (inv[i * 3 + 2] && inv[i * 3 + 2] != UINT32_MAX)
                        entities.insert(inv[i * 3 + 2]);
            }
        }
    if (entities.empty())
        return;
    std::vector<uint8_t> input(input_size), used(consumed_size);
    for (uint32_t player = 1; player <= 16; ++player) {
        PtrSize pi{}, scpi{};
        if (!get_component_pair(api->server_world(), player, &pi, &scpi))
            continue;
        if (pi.size < input_size || scpi.size < consumed_size || !storage_copy(input.data(), pi.ptr, input.size()) ||
            !storage_copy(used.data(), scpi.ptr, used.size())) {
            guard_fault("items.storage: client input guard read failed");
            continue;
        }
        for (const auto& a : client_actions) {
            uint32_t version = 0, consumed = 0;
            std::memcpy(&version, input.data() + a.version, 4);
            std::memcpy(&consumed, used.data() + a.consumed, 4);
            if (version == consumed)
                continue;
            if (forbidden_action(input.data() + a.offset, a, [&](uint32_t e) { return entities.count(e) != 0; })) {
                if (!storage_copy(static_cast<uint8_t*>(scpi.ptr) + a.consumed, &version, 4)) {
                    guard_fault("items.storage: client action cancellation failed");
                    continue;
                }
                items_log(KILN_LOG_WARN, "player-storage: refused client inventory action by player %u (action +%u)",
                          player, a.offset);
            }
        }
    }
}
// A fault never leaves the subscriber: kiln.gate.functions drops a subscriber that faults, and a dropped guard would stop
// refusing client actions on storage pages while storage stayed on. The fault turns storage off (guard_fault) instead and
// the guard stays subscribed (/EHa: catch (...) also takes hardware faults).
void on_deliver_events_after(gf::gameplay::deliverEvents::AfterEvent& ev) {
    if (ev.cancelled())
        return;
    try {
        guard_client_inputs(reinterpret_cast<uintptr_t>(ev.storage));
    } catch (...) {
        guard_fault("items.storage: the client input guard faulted");
    }
}
KilnResult public_state(KilnOwner owner, uint32_t handle, uint32_t entity, KilnStorageState* out) {
    if (!out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    auto r = model.registration(owner, handle);
    if (!r)
        return KILN_ERR_NOT_FOUND;
    *out = {};
    out->size = sizeof *out;
    std::snprintf(out->key, sizeof out->key, "%s", r->key.c_str());
    out->handle = r->handle;
    out->slots = r->slots;
    out->death = r->death;
    out->status = KIS_STATE_WAITING;
    std::fill(std::begin(out->refs), std::end(out->refs), KIS_REF_NONE);
    auto p = player_entity(entity);
    if (!p)
        return KILN_OK;
    out->source = p->source;
    out->paired = p->paired;
    out->revision = p->revision;
    if (p->locked)
        out->status = KIS_STATE_LOCKED;
    auto h = p->holders.find(r->key);
    if (h != p->holders.end()) {
        out->holder = h->second.entity;
        out->pages = static_cast<uint32_t>(h->second.pages.size());
        out->stacks = h->second.stacks;
        out->status = KIS_STATE_READY;
        std::copy(h->second.refs.begin(), h->second.refs.end(), out->refs);
    }
    for (const auto& e : p->entries)
        if (r->key == e.row.key) {
            if (e.row.kind == KIS_ENTRY_QUARANTINE)
                out->quarantined += static_cast<uint32_t>(e.records.size());
            else if (e.row.kind == KIS_ENTRY_PARKED)
                out->parked += static_cast<uint32_t>(e.records.size());
        }
    if (out->parked && h == p->holders.end())
        out->status = KIS_STATE_PARKED;
    return KILN_OK;
}
bool holder_retry_pending(uint32_t slot, const std::string& key) {
    for (const auto& [at, retry] : holder_retries)
        if (at.first == slot && at.second == key)
            return true;
    return false;
}
// Post builds no holder for a new key once the character's stored and built keys reach KIS_MAX_STORAGES.
bool storages_full(const Player& p, const std::string& key) {
    size_t keys = 0;
    for (const auto& [k, h] : p.holders)
        keys += k.rfind("~return/", 0) != 0;
    for (size_t i = 0; i < p.entries.size(); ++i) {
        const char* k = p.entries[i].row.key;
        if (key == k)
            return false;
        bool counted = std::any_of(p.holders.begin(), p.holders.end(), [&](const auto& h) { return h.first == k; });
        for (size_t j = 0; j < i && !counted; ++j)
            counted = !std::strcmp(p.entries[j].row.key, k);
        keys += !counted;
    }
    return keys >= KIS_MAX_STORAGES;
}
constexpr char kFirstSave[] = "a new character has no save yet, and its storage starts with the first world save after it "
                              "joined; none has captured it so far";
// What holds a registered storage back for the player in `slot`, in the words of report_not_ready's line; nullptr
// when its holder is built. Reads only, allocates nothing.
const char* not_ready(uint32_t slot, uint32_t handle, const std::string& key) {
    if (!enabled)
        return "player storage is off";
    auto found = model.players.find(slot);
    if (found == model.players.end() || (found->second.witness.flags & KIS_WITNESS_LEFT)) {
        const auto& c = connections[slot];
        if (unsaved(slot, handle) && c.entry != handle)
            return c.refused == handle ? "a world save captured this new character, but Kiln could not read the captured "
                                         "inventory or the player record's character id"
                                       : kFirstSave;
        if (join_hook_lost)
            return "Kiln's hook on the game's join was switched off after a fault (an error line above names it); restart "
                   "the game or server";
        if (c.applied == handle || c.applied == kAnyConnection || c.entry == handle)
            return "the character read at the join is not tied to this player: the read failed, the player record had no "
                   "account or character id, or Kiln dropped it as left";
        return "Kiln did not see this player log in, so it cannot tell a new character from a saved one; the stored copy "
               "stays as it is until they join again";
    }
    const Player& p = found->second;
    if (p.holders.count(key))
        return nullptr;
    if (!p.applied)
        return "the game has not finished applying the character it read at the join";
    if (!p.restored)
        return model.bound() ? "kiln.saves has not handed over this character's stored copy (a Kiln.Saves line says why "
                               "when it waits or fails)"
                             : "kiln.saves has not attached to player storage, so nothing restores the stored copy";
    if (p.locked)
        return "this character's storage is read-only, its stored copy was written by a newer Kiln";
    uint8_t setup[84]{};
    if (!component_copy(api->server_world(), kHashInventorySetup, p.witness.player, setup, sizeof setup) || !setup[83])
        return "the player's inventory is not set up yet (InventorySetup is missing or not initialized)";
    for (auto wrap_handle : {death_before_wrap, death_after_wrap}) {
        KilnGameWrapInfo wrap{};
        wrap.size = sizeof wrap;
        if (!wrap_handle || !world_api || world_api->game_wrap_info(wrap_handle, &wrap) != KILN_OK ||
            wrap.state != KILN_WRAP_ACTIVE)
            return "the game program player_items_loot is not wrapped yet, so no storage is built";
    }
    if (!structural_access.storage)
        return "the item program that gives the build its entity storage has not run";
    if (holder_retry_pending(slot, key))
        return "its holder could not be created yet, one retry is pending";
    return storages_full(p, key) ? "this character already keeps the most storages Kiln allows, counting those of absent "
                                   "mods (/playerstorage list)"
                                 : "its holder is not built yet";
}
constexpr uint64_t kNotReadyAfterMs = 30'000;
constexpr uint64_t kFirstSaveAfterMs = 120'000; // the game saves about every 30 s: up to then a new character just waits
constexpr uint64_t kNotReadyHeldMs = 10'000;    // a step on the way to ready (restore, build) is over well before
constexpr uint64_t kNotReadyGapMs = 5'000;      // a longer gap between two checks (a hitch, a sleeping PC) is no waiting
constexpr uint32_t kNotReadyLines = 6;          // per connection: a cause that comes and goes cannot fill the log
// A registered storage that is not ready once its player has been in game 30 s gets one kiln.log line naming the
// slot, the keys and why; another only when that changes. Under storage_mu, about once a second; it allocates only
// to write the line.
void report_not_ready(uint64_t now) {
    const uint64_t passed = last_not_ready_check && now > last_not_ready_check
                                ? std::min(now - last_not_ready_check, kNotReadyGapMs) : 0;
    last_not_ready_check = now;
    if (!players_api || model.registrations.empty())
        return;
    KilnPlayer player{};
    for (uint32_t slot = 0; slot < 16; ++slot) {
        player.size = sizeof player;
        if (players_api->get(slot + 1, &player) != KILN_OK || player.state != KILN_PLAYER_IN_GAME)
            continue;
        auto& w = waiting[slot];
        if (w.connection != player.handle) {
            w = {};
            w.connection = player.handle;
        } else
            w.in_game += passed;
        uint64_t cause = 0;
        bool first_save = false;
        for (const auto& [key, r] : model.registrations)
            if (const char* why = not_ready(slot, player.handle, key)) {
                cause = (cause ^ std::hash<std::string>{}(key) ^ reinterpret_cast<uintptr_t>(why)) * 1099511628211ull;
                first_save = why == kFirstSave;
            }
        w.held = cause == w.cause ? w.held + passed : 0;
        w.cause = cause;
        if (!cause || cause == w.said || w.held < kNotReadyHeldMs || w.lines >= kNotReadyLines ||
            w.in_game < (first_save ? kFirstSaveAfterMs : kNotReadyAfterMs))
            continue;
        w.said = cause;
        ++w.lines;
        std::string text;
        const char* group = nullptr; // keys held back by one cause are listed together
        for (const auto& [key, r] : model.registrations)
            if (const char* why = not_ready(slot, player.handle, key)) {
                if (group)
                    text += group == why ? std::string(", ") : std::string(": ") + group + "; ";
                text += key;
                group = why;
            }
        text += std::string(": ") + group;
        if (!enabled)
            text += " (" + detail + ")";
        items_log(KILN_LOG_WARN, "player-storage: slot %u is in game and its storage is not ready: %s", slot,
                  text.c_str());
    }
}
KilnResult KILN_CALL register_storage(KilnOwner owner, const KilnStorageDef* d, uint32_t* out) {
    if (!d)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    return model.register_def(owner, *d, out);
}
KilnResult KILN_CALL holder(KilnOwner owner, uint32_t handle, uint32_t player, uint32_t* out) {
    if (!out)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    *out = model.holder(owner, handle, player);
    return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL state(KilnOwner owner, uint32_t handle, uint32_t player, KilnStorageState* out) {
    std::lock_guard lock(storage_mu);
    return public_state(owner, handle, player, out);
}
KilnResult KILN_CALL set_ref(KilnOwner owner, uint32_t handle, uint32_t player, uint32_t equip, uint32_t index) {
    std::lock_guard lock(storage_mu);
    auto r = model.registration(owner, handle);
    if (!r || !model.holder(owner, handle, player))
        return KILN_ERR_NOT_FOUND;
    if ((equip != 12 && equip != 14 && equip != 15 && equip != 16) || (index != KIS_REF_CLEAR && index >= r->slots))
        return KILN_ERR_INVALID_ARGUMENT;
    auto p = player_entity(player);
    if (!p || refs.size() >= 1024)
        return KILN_ERR_UNAVAILABLE;
    refs.push_back({p->witness.slot, p->witness.join, r->key, equip, index});
    return KILN_OK;
}
KilnResult KILN_CALL status(KilnItemsStorageStatus* out) {
    if (!out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    *out = {};
    out->size = sizeof *out;
    out->storage = enabled;
    out->persist = model.bound();
    out->session = api && api->server_world();
    out->stage_point = stage_point;
    out->reason = enabled ? uint32_t(KILN_CAP_REASON_NONE) : reason;
    out->registrations = static_cast<uint32_t>(model.registrations.size());
    out->batches = static_cast<uint32_t>(model.batch_count());
    out->captures = capture_count;
    out->restores = restore_count;
    for (auto& [s, p] : model.players) {
        out->holders += static_cast<uint32_t>(p.holders.size());
        for (auto& e : p.entries) {
            if (e.row.kind == KIS_ENTRY_PARKED)
                out->parked += static_cast<uint32_t>(e.records.size());
            if (e.row.kind == KIS_ENTRY_QUARANTINE)
                out->quarantined += static_cast<uint32_t>(e.records.size());
        }
    }
    std::snprintf(out->detail, sizeof out->detail, "%s", detail.c_str());
    return KILN_OK;
}
KilnResult KILN_CALL list(uint32_t player, KilnStorageState* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out) || (cap && out[0].size < sizeof *out))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    auto p = player_entity(player);
    if (!p)
        return KILN_ERR_NOT_FOUND;
    std::map<std::string, KilnStorageState> rows;
    for (const auto& [key, r] : model.registrations) {
        KilnStorageState s{};
        s.size = sizeof s;
        public_state(r.owner, r.handle, player, &s);
        rows.emplace(key, s);
    }
    for (auto& e : p->entries)
        if (!rows.count(e.row.key)) {
            KilnStorageState s{};
            s.size = sizeof s;
            s.status = p->locked ? KIS_STATE_LOCKED : KIS_STATE_PARKED;
            s.source = p->source;
            s.revision = p->revision;
            s.paired = p->paired;
            std::snprintf(s.key, sizeof s.key, "%s", e.row.key);
            std::fill(std::begin(s.refs), std::end(s.refs), KIS_REF_NONE);
            rows.emplace(e.row.key, s);
        }
    for (const auto& e : p->entries) {
        auto& s = rows.at(e.row.key);
        if (!s.handle) {
            if (e.row.kind == KIS_ENTRY_QUARANTINE)
                s.quarantined += static_cast<uint32_t>(e.records.size());
            else
                s.parked += static_cast<uint32_t>(e.records.size());
        }
    }
    std::vector<KilnStorageState> all;
    for (const auto& [key, row] : rows)
        all.push_back(row);
    for (const auto& q : returns)
        if (q.slot == p->witness.slot && q.join == p->witness.join && q.holder.entity) {
            KilnStorageState temp{};
            temp.size = sizeof temp;
            temp.status = KIS_STATE_PARKED;
            temp.holder = q.holder.entity;
            temp.slots = 64;
            temp.pages = static_cast<uint32_t>(q.holder.pages.size());
            temp.source = p->source;
            temp.paired = p->paired;
            temp.revision = p->revision;
            std::snprintf(temp.key, sizeof temp.key, "%s", q.key.c_str());
            std::fill(std::begin(temp.refs), std::end(temp.refs), KIS_REF_NONE);
            all.push_back(temp);
        }
    std::stable_sort(all.begin(), all.end(),
                     [](const auto& a, const auto& b) { return std::strcmp(a.key, b.key) < 0; });
    *count = static_cast<uint32_t>(all.size());
    if (all.size() > cap)
        return KILN_ERR_BUFFER_TOO_SMALL;
    std::copy(all.begin(), all.end(), out);
    return KILN_OK;
}
KilnResult KILN_CALL next_event(uint64_t after, KilnStorageEvent* out) {
    if (!out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    for (const auto& e : model.events)
        if (e.seq > after) {
            *out = e;
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL bind(KilnOwner owner, KilnStorageStageFn fn, void* user, uint64_t* last) {
    std::lock_guard callback_lock(callback_mu);
    std::lock_guard lock(storage_mu);
    if (!enabled || !stage_point)
        return KILN_ERR_UNAVAILABLE;
    auto rc = model.bind(owner);
    if (rc != KILN_OK)
        return rc;
    stage_owner = owner;
    stage_fn = fn;
    stage_user = user;
    if (last)
        *last = model.last_event();
    return KILN_OK;
}
KilnResult KILN_CALL take(KilnOwner owner, uint64_t tag, KilnStorageFrozenBatch* out, KilnStorageCapture* captures,
                          uint32_t cc, KilnStorageEntry* entries, uint32_t ec, KilnStorageRecord* records,
                          uint32_t rc) {
    if (!out || out->size < sizeof *out || (cc && !captures) || (ec && !entries) || (rc && !records))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (!model.owns_persist(owner))
        return KILN_ERR_UNAVAILABLE;
    Frozen f;
    auto result = model.take(tag, &f, false);
    if (result != KILN_OK)
        return result;
    *out = f.header;
    if (cc < f.captures.size() || ec < f.entries.size() || rc < f.records.size())
        return KILN_ERR_BUFFER_TOO_SMALL;
    std::copy(f.captures.begin(), f.captures.end(), captures);
    std::copy(f.entries.begin(), f.entries.end(), entries);
    std::copy(f.records.begin(), f.records.end(), records);
    model.mark_taken(tag);
    return KILN_OK;
}
KilnResult KILN_CALL release(KilnOwner owner, uint64_t tag) {
    std::lock_guard lock(storage_mu);
    return model.owns_persist(owner) ? model.release(tag) : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL witness_of(KilnOwner owner, uint32_t slot, KilnStorageWitness* out) {
    if (!out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (!model.owns_persist(owner))
        return KILN_ERR_UNAVAILABLE;
    auto i = model.players.find(slot);
    if (i == model.players.end())
        return KILN_ERR_NOT_FOUND;
    *out = i->second.witness;
    return KILN_OK;
}
KilnResult KILN_CALL restore(KilnOwner owner, uint32_t slot, uint64_t join, const KilnStorageDoc* doc) {
    if (!doc)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (!model.owns_persist(owner))
        return KILN_ERR_UNAVAILABLE;
    auto result = model.restore(slot, join, *doc);
    if (result == KILN_OK)
        ++restore_count;
    return result;
}
KilnResult queue_park(KilnOwner owner, uint32_t entity, KilnStr key, uint32_t why, bool unpark) {
    if (!key.ptr || key.len >= KIS_KEY_MAX || !key_ok(std::string(key.ptr, key.len)) ||
        (!unpark && why < KIS_PARK_HELD))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (!model.owns_persist(owner))
        return KILN_ERR_UNAVAILABLE;
    auto p = player_entity(entity);
    if (!p)
        return KILN_ERR_NOT_FOUND;
    std::string k(key.ptr, key.len);
    bool has = p->holders.count(k);
    for (auto& e : p->entries)
        has = has || k == e.row.key;
    if (!has)
        return KILN_ERR_NOT_FOUND;
    if (unpark && (!p->restored || !model.registrations.count(k)))
        return KILN_ERR_UNAVAILABLE;
    if (parks.size() >= 1024)
        return KILN_ERR_UNAVAILABLE;
    parks.push_back({p->witness.slot, p->witness.join, k, why, unpark});
    return KILN_OK;
}
KilnResult KILN_CALL park(KilnOwner owner, uint32_t player, KilnStr key, uint32_t why) {
    return queue_park(owner, player, key, why, false);
}
KilnResult KILN_CALL unpark(KilnOwner owner, uint32_t player, KilnStr key) {
    return queue_park(owner, player, key, 0, true);
}
KilnResult KILN_CALL return_parked(KilnOwner owner, uint32_t player, KilnStr key, uint32_t target,
                                   KilnStorageReturnFn done, void* user, uint64_t* ticket) {
    if (ticket)
        *ticket = 0;
    if (!ticket || !key.ptr || !key.len || key.len >= KIS_KEY_MAX || !key_ok(std::string(key.ptr, key.len)) || !target)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (model.retired.count(owner))
        return KILN_ERR_REVOKED;
    auto* p = player_entity(player);
    if (!p)
        return KILN_ERR_NOT_FOUND;
    if (!enabled || !model.bound() || !p->restored || p->locked)
        return KILN_ERR_UNAVAILABLE;
    if (contains(target) || (target <= 16 && target != player))
        return KILN_ERR_INVALID_ARGUMENT;
    for (auto& q : returns)
        if (q.slot == p->witness.slot)
            return KILN_ERR_UNAVAILABLE;
    uint32_t requested = 0;
    bool found = false;
    for (auto& e : p->entries)
        if (std::string(key.ptr, key.len) == e.row.key && e.row.kind == KIS_ENTRY_PARKED) {
            found = true;
            for (auto& r : e.records)
                requested += r.count;
        }
    if (!found)
        return KILN_ERR_NOT_FOUND;
    Return q;
    q.owner = owner;
    q.ticket = next_return++;
    q.join = p->witness.join;
    q.submitted = step;
    q.slot = p->witness.slot;
    q.target = target;
    q.key.assign(key.ptr, key.len);
    q.internal_key = "~return/" + std::to_string(q.ticket);
    q.done = done;
    q.user = user;
    q.result.size = sizeof q.result;
    q.result.ticket = q.ticket;
    q.result.player = player;
    q.result.target = target;
    q.result.requested = requested;
    *ticket = q.ticket;
    returns.push_back(std::move(q));
    return KILN_OK;
}
KilnResult KILN_CALL carried_map(KilnOwner owner, uint32_t kind, uint64_t id, KilnCarriedMap* out, KilnCarriedPair* pairs,
                                 uint32_t capacity) {
    if (!out || out->size < sizeof *out || (kind != KIS_CARRIED_CAPTURE && kind != KIS_CARRIED_JOIN) || (capacity && !pairs))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(storage_mu);
    if (!model.owns_persist(owner) || !carried_on)
        return KILN_ERR_UNAVAILABLE;
    carried_maps.keep_batches([](uint64_t tag) { return model.has_batch(tag); });
    const auto* stored = carried_maps.find(kind, id);
    if (!stored)
        return KILN_ERR_NOT_FOUND;
    // Delivery to Saves can be later than the converter. Never pair a recycled id, even of the same type.
    if ((stored->head.flags & KIS_MAP_COMPLETE) && stored->epoch) {
        for (const auto& [entity, stamp] : stored->stamps)
            if (instances_peek(entity) != stamp)
                return KILN_ERR_NOT_FOUND;
        if (instances_epoch() != stored->epoch)
            return KILN_ERR_NOT_FOUND;
    }
    return carried::copy_out(*stored, out, pairs, capacity);
}
const KilnItemsStorageApi table{{sizeof table, 1},
                                &register_storage,
                                &holder,
                                &state,
                                &set_ref,
                                &status,
                                &list,
                                &next_event,
                                &return_parked,
                                &bind,
                                &take,
                                &release,
                                &witness_of,
                                &restore,
                                &park,
                                &unpark,
                                &carried_map};
bool slot_free(const Holder& h, uint32_t index) {
    if (index >= h.pages.size() * 8)
        return false;
    uint32_t slots[24]{};
    return component_copy(api->server_world(), kHashInventory, h.pages[index / 8], slots, 96) &&
           slots[(index % 8) * 3] == 0 && slots[(index % 8) * 3 + 1] == 0 && slots[(index % 8) * 3 + 2] == 0;
}
std::vector<Full> group_entries(std::vector<Entry>* entries) {
    auto full = bound_parked(entries);
    std::vector<Entry> out;
    for (auto& e : *entries) {
        auto found = std::find_if(out.begin(), out.end(), [&](const Entry& v) {
            return v.row.kind == e.row.kind && v.row.reason == e.row.reason && std::strcmp(v.row.key, e.row.key) == 0;
        });
        if (found == out.end())
            out.push_back(std::move(e));
        else {
            found->row.slots = std::max(found->row.slots, e.row.slots);
            found->records.insert(found->records.end(), e.records.begin(), e.records.end());
        }
    }
    for (auto& e : out) {
        e.row.first = 0;
        e.row.count = static_cast<uint32_t>(e.records.size());
    }
    *entries = std::move(out);
    return full;
}
// Groups a player's entries under the per-key parked bound; records that no longer fit are quarantined (event).
void settle(Player& p) {
    for (const auto& f : group_entries(&p.entries)) {
        model.event(KIS_EVENT_QUARANTINED, &p, f.key, 0, KIS_QUARANTINE_PARKED_FULL);
        model.events.back().stacks = f.stacks;
        model.events.back().items = f.items;
        items_log(KILN_LOG_WARN, "player-storage: %s: parked storage full, %u stacks quarantined (slot %u)",
                  f.key.c_str(), f.stacks, p.witness.slot);
    }
}
uint32_t parked_reason(const Player& p, const std::string& key, uint32_t reason = 0) {
    for (const auto& e : p.entries)
        if (e.row.kind == KIS_ENTRY_PARKED && key == e.row.key)
            reason = std::max(reason, e.row.reason);
    return reason;
}
void finish_return(Return& q, Player* p, uint32_t status_code, const char* message) {
    q.result.status = status_code;
    q.result.steps = static_cast<uint32_t>(step - q.submitted);
    std::snprintf(q.result.message, sizeof q.result.message, "%s", message);
    if (p) {
        q.result.kept = 0;
        for (auto& e : p->entries)
            if (q.key == e.row.key && e.row.kind == KIS_ENTRY_PARKED)
                q.result.kept += static_cast<uint32_t>(e.records.size());
        model.event(KIS_EVENT_RETURNED, p, q.key);
        auto& e = model.events.back();
        e.target = q.target;
        e.items = q.result.done;
        e.stacks = q.result.stacks;
    }
    if (q.equipment_return && p) {
        if (q.result.done)
            items_log(KILN_LOG_INFO, "equipment: returned %u item(s) from %s to the backpack", q.result.done, q.key.c_str());
        if (!q.result.kept)
            p->equipment_retry.erase(q.key);
        else if (q.unbuildable) {
            // No temporary inventory again until the registry changes: a definition can only arrive with it.
            auto& retry = p->equipment_retry[q.key];
            if (!retry.registry)
                items_log(KILN_LOG_WARN,
                          "equipment: %s: %u record(s) stay parked: their items cannot be rebuilt in this world (a "
                          "missing item definition); trying again when the item registry changes",
                          q.key.c_str(), q.result.kept);
            retry.registry = q.registry;
        }
    } else if (!q.equipment_return)
        returned.push_back({q.owner, q.done, q.user, q.result});
    q.phase = 3;
}
bool registered_key(std::string_view key) { return model.registrations.count(key) != 0; }
// Run after registrations have had their turn to restore. Queue at most one per player,
// using the same temporary holder, capture and transaction as an explicit orphan return.
template <class Registry> void return_equipment(Player& p, Registry registry) {
    if (!stage_point || std::any_of(returns.begin(), returns.end(), [&](const Return& q) { return q.slot == p.witness.slot; }))
        return;
    schedule_equipment_return(p, step, &registered_key, registry, [&](const std::string& key, bool first) {
        uint64_t ticket = 0;
        if (return_parked(items_owner(), p.witness.player, str(key.c_str()), p.witness.player, nullptr, nullptr, &ticket) != KILN_OK)
            return false;
        returns.back().equipment_return = true;
        if (first)
            items_log(KILN_LOG_INFO, "equipment: returning %s to the backpack, preserving overflow until it fits", key.c_str());
        return true;
    });
}
void return_post(const Access& a, std::unique_lock<std::recursive_mutex>& lock) {
    auto drop_return = [&](Player* p, Return& q) {
        if (p) {
            if (auto h = p->holders.find(q.internal_key); h != p->holders.end()) {
                garbage.push_back(h->second);
                p->holders.erase(h);
            }
        }
        q.holder = {};
        finish_return(q, nullptr, KILN_ITEMS_DROPPED, "the player left");
    };
    // By index: return_parked may queue another return while a hint runs (push_back keeps element references).
    for (size_t n = 0; n < returns.size(); ++n) {
        auto& q = returns[n];
        Player* found = joined(q.slot, q.join);
        if (!found || character_gone(*found)) {
            drop_return(found, q);
            continue;
        }
        if (q.phase == 2) {
            Entry kept;
            EntityRef ref{found->witness.player, 0, 0, 0, world_of(a.storage), nullptr};
            if (!freeze_return(q, a.attributes, bindings.data(), &ref, &kept)) {
                off(KILN_CAP_REASON_FAULTED, "items.storage: parked-return freeze failed");
                return;
            }
            model.event(KIS_EVENT_PARKED, found, q.key, 0, q.reason);
            model.events.back().handle = 0;
            model.events.back().target = q.holder.entity;
            model.events.back().stacks = static_cast<uint32_t>(kept.records.size());
            if (!housekeeping(KIS_STAGE_PARKED, lock))
                return;
            found = joined(q.slot, q.join);
            if (!found || character_gone(*found)) {
                drop_return(found, q);
                continue;
            }
            auto& p = *found;
            if (!kept.records.empty())
                p.entries.push_back(std::move(kept));
            if (!destroy_holder(a, &q.holder)) {
                off(KILN_CAP_REASON_FAULTED, "items.storage: parked-return cleanup failed");
                return;
            }
            p.holders.erase(q.internal_key);
            q.holder = {};
            settle(p);
            if (q.all_moved && q.result.done < q.result.requested && step - q.submitted < 250)
                q.phase = 0;
            else {
                finish_return(q, &p,
                              q.result.done == q.result.requested ? KILN_ITEMS_DONE
                              : q.result.done                     ? KILN_ITEMS_PARTIAL
                                                                  : KILN_ITEMS_NO_ROOM,
                              "parked items returned as far as the target has room");
                continue;
            }
        }
        if (q.phase != 0)
            continue;
        auto& p = *found;
        uint8_t setup[84]{};
        if (!component_copy(api->server_world(), kHashInventorySetup, p.witness.player, setup, sizeof setup))
            continue;
        HolderBuild build;
        if (!create_holder(a, p.witness.player, 64, &q.holder, &build)) {
            const auto failure = holder_failure(build);
            finish_return(q, &p, KILN_ITEMS_UNAVAILABLE, "cannot create a temporary return inventory");
            if (build.retryable()) {
                // No automatic retry for a return request. The caller receives an unavailable result.
                items_log(KILN_LOG_WARN, "%s (temporary return; no retry)", failure.c_str());
                continue;
            }
            off(KILN_CAP_REASON_FAULTED, failure + " (temporary return; no retry)");
            return;
        }
        uint32_t inserted = 0;
        std::vector<Entry> remaining;
        for (auto& e : p.entries) {
            if (q.key != e.row.key || e.row.kind != KIS_ENTRY_PARKED) {
                remaining.push_back(std::move(e));
                continue;
            }
            Entry keep = e;
            keep.records.clear();
            q.original_slots = std::max(q.original_slots, e.row.slots);
            q.reason = std::max(q.reason, e.row.reason);
            for (auto record : e.records) {
                if (inserted >= 64) {
                    keep.records.push_back(record);
                    continue;
                }
                auto temp = record;
                temp.slot = static_cast<uint16_t>(inserted);
                temp.data[0] = static_cast<uint8_t>(inserted);
                uint32_t why = 0;
                if (insert_record(a, q.holder, temp, &why)) {
                    q.original_indices[inserted] = record.slot;
                    ++inserted;
                } else
                    keep.records.push_back(record);
            }
            if (!keep.records.empty())
                remaining.push_back(std::move(keep));
        }
        p.entries = std::move(remaining);
        if (!inserted) {
            destroy_holder(a, &q.holder);
            q.holder = {};
            if (q.equipment_return) {
                uint32_t count = 0;
                unsigned long code = 0;
                q.unbuildable = true;
                q.registry = a.items && registry_count(a.items, &count, &code) ? count : 0;
            }
            finish_return(q, &p, q.result.done ? KILN_ITEMS_PARTIAL : KILN_ITEMS_NO_ROOM,
                          "remaining parked records cannot be rebuilt");
            continue;
        }
        p.holders.emplace(q.internal_key, q.holder);
        q.phase = 1;
        model.event(KIS_EVENT_RESTORED, &p, q.key);
        model.events.back().handle = 0;
        model.events.back().target = q.holder.entity;
        model.events.back().stacks = inserted;
        model.events.back().flags |= KIS_EVENT_LIVE;
        if (!housekeeping(KIS_STAGE_RESTORED, lock))
            return;
    }
    returns.erase(std::remove_if(returns.begin(), returns.end(), [](const Return& q) { return q.phase == 3; }),
                  returns.end());
}
void return_moves(const Access& a) {
    for (auto& q : returns) {
        if (q.phase != 1)
            continue;
        auto i = model.players.find(q.slot);
        if (i == model.players.end() || i->second.witness.join != q.join ||
            (i->second.witness.flags & KIS_WITNESS_LEFT))
            continue;
        if (slot_reassigned(i->second)) {
            q.phase = 2;
            continue;
        }
        PageSet target{}, source{};
        bool initialized = false;
        if (!read_pages(a, q.target, &target, &initialized) || !initialized) {
            if (step - q.submitted < 250)
                continue;
            q.phase = 2;
            continue;
        }
        if (!read_pages(a, q.holder.entity, &source, &initialized) || !initialized) {
            q.phase = 2;
            continue;
        }
        auto* tx = static_cast<uint8_t*>(_aligned_malloc(static_cast<size_t>(E.tx_size), 16));
        if (!tx) {
            off(KILN_CAP_REASON_FAULTED, "items.storage: cannot allocate return transaction");
            return;
        }
        q.all_moved = true;
        for (uint32_t page = 0; page < source.n; ++page)
            for (const auto& stack : source.p[page].s) {
                if (is_empty(stack))
                    continue;
                MoveJob job{};
                job.r.size = sizeof job.r;
                job.r.kind = KILN_MOVE_STACK;
                job.r.from = q.holder.entity;
                job.r.to = q.target;
                job.r.slot = stack.slot;
                KilnItemsMoveResult result{};
                unsigned long code = 0;
                NoteLease note;
                uint32_t holders[]{q.holder.entity, q.target};
                note.begin(a, holders, 2);
                bool ok = run_move(a, job, tx, &result, &code);
                note.end(a);
                if (!ok) {
                    abandon_tx(tx);
                    _aligned_free(tx);
                    off(KILN_CAP_REASON_FAULTED, "items.storage: parked return move faulted");
                    return;
                }
                q.result.done += result.done;
                if (result.done)
                    ++q.result.stacks;
                if (result.done != stack.count)
                    q.all_moved = false;
            }
        _aligned_free(tx);
        q.phase = 2;
    }
}
bool call_return(KilnStorageReturnFn fn, const KilnStorageReturnResult* result, void* user) {
    __try {
        fn(result, user);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
void deliver_returns() {
    std::lock_guard callback_lock(callback_mu);
    std::deque<ReturnDone> done;
    {
        std::lock_guard lock(storage_mu);
        done.swap(returned);
    }
    for (auto& r : done) {
        bool live = false;
        {
            std::lock_guard lock(storage_mu);
            live = !model.retired.count(r.owner);
        }
        if (r.fn && live && !kiln::retire::gone(r.owner) && !call_return(r.fn, &r.result, r.user))
            items_log(KILN_LOG_ERROR, "player-storage: parked-return callback faulted");
    }
}
bool death_wrap_ready();
bool park_holder(const Access& a, uint32_t slot, uint64_t join, const std::string& key, uint32_t why, bool retired,
                 std::unique_lock<std::recursive_mutex>& lock) {
    Player* found = joined(slot, join, false);
    if (!found)
        return true;
    auto h = found->holders.find(key);
    if (h == found->holders.end())
        return true;
    const Holder holder = h->second;
    if (character_gone(*found)) {
        garbage.push_back(holder); // as follow_players does with the whole entry: the next Post removes what is left
        found->holders.erase(h);
        return true;
    }
    // a park never lowers a reason: live records that join a held bag become held with it
    why = parked_reason(*found, key, why);
    Entry e = entry_for(key, KIS_ENTRY_PARKED, holder.slots, why);
    EntityRef ref{found->witness.player, 0, 0, 0, world_of(a.storage), nullptr};
    if (!freeze_holder(holder, a.attributes, bindings.data(), &ref, &e)) {
        off(KILN_CAP_REASON_FAULTED, "items.storage: park freeze failed; holder retained");
        return false;
    }
    model.event(KIS_EVENT_PARKED, found, key, 0, why);
    // Target is the old holder; a retired owner's teardown stays internal even if the key registered again since
    if (retired)
        model.events.back().handle = 0;
    model.events.back().target = holder.entity;
    model.events.back().stacks = static_cast<uint32_t>(e.records.size());
    for (const auto& r : e.records)
        model.events.back().items += r.count;
    if (!housekeeping(KIS_STAGE_PARKED, lock))
        return false;
    found = joined(slot, join, false);
    if (!found)
        return true;
    auto& p = *found;
    h = p.holders.find(key);
    if (h == p.holders.end() || h->second.entity != holder.entity)
        return true; // gone while the hint ran (a leave took it with its own capture)
    if (!clear_holder_references(api->server_world(), p.witness.player, h->second)) {
        off(KILN_CAP_REASON_FAULTED, "items.storage: cannot clear references before parking");
        return false;
    }
    p.entries.push_back(std::move(e));
    if (!destroy_holder(a, &h->second)) {
        off(KILN_CAP_REASON_FAULTED, "items.storage: park cleanup failed");
        return false;
    }
    p.holders.erase(h);
    settle(p);
    return true;
}
// The first part of a player's build pass: unregistered live copies are parked, and the first pass announces
// every parked entry (Target 0). False: nothing to build for this player in this Post.
bool begin_build(uint32_t slot, uint64_t join) {
    Player* found = joined(slot, join);
    if (!found || !model.build_ready(slot) || !model.bound() || slot_reassigned(*found))
        return false;
    auto& p = *found;
    uint8_t setup[84]{};
    if (!component_copy(api->server_world(), kHashInventorySetup, p.witness.player, setup, 84) || !setup[83])
        return false;
    for (auto& e : p.entries)
        if (!model.registrations.count(e.row.key) && e.row.kind == KIS_ENTRY_LIVE) {
            // only before the first build: its PARKED event (Target 0) is the first restore's one below
            e.row.kind = KIS_ENTRY_PARKED;
            e.row.reason = KIS_PARK_UNREGISTERED;
        }
    if (!p.build_pass_completed)
        settle(p); // a live copy of an unregistered key joins that key's parked records
    if (!p.build_pass_completed)
        for (const auto& entry : p.entries)
            if (entry.row.kind == KIS_ENTRY_PARKED) {
                model.event(KIS_EVENT_PARKED, &p, entry.row.key, 0, entry.row.reason);
                auto& event = model.events.back();
                event.stacks = static_cast<uint32_t>(entry.records.size());
                for (const auto& record : entry.records)
                    event.items += record.count;
            }
    return true;
}
void post_body() {
    std::unique_lock lock(storage_mu);
    if (!enabled || !structural_gate() || !structural_access.storage || !death_wrap_ready())
        return;
    const Access& a = structural_access;
    for (auto i = holder_retries.begin(); i != holder_retries.end();) {
        const auto& [slot, key] = i->first;
        const auto& retry = i->second;
        auto registration = model.registrations.find(key);
        if (!joined(slot, retry.join) || registration == model.registrations.end() ||
            registration->second.handle != retry.registration) {
            i = holder_retries.erase(i);
            continue;
        }
        if (retry.world != api->server_world() || retry.storage != a.storage) {
            off(KILN_CAP_REASON_FAULTED, "items.storage: holder retry cancelled: world/access changed; no native call");
            holder_retries.clear();
            return;
        }
        ++i;
    }
    // Every structural call below runs on the program's entity storage and hands the game its World: both must be the
    // live server world's (storage_reset drops the access of a world that closed, so this never waits on anything).
    if (world_of(a.storage) != api->server_world()) {
        char text[200]{};
        std::snprintf(text, sizeof text,
                      "items.storage: the program's entity storage %p is not the server world's (world %p); no native "
                      "call",
                      a.storage, reinterpret_cast<void*>(api->server_world()));
        off(KILN_CAP_REASON_FAULTED, text);
        return;
    }
    if (!build_bindings(a)) {
        off(KILN_CAP_REASON_SYMBOL_MISSING, "items.storage: cannot rebuild converter component bindings");
        return;
    }
    for (const auto& h : garbage)
        if (!destroy_holder(a, &h)) {
            off(KILN_CAP_REASON_FAULTED, "items.storage: holder cleanup failed");
            return;
        }
    garbage.clear();
    while (!parks.empty()) {
        auto q = std::move(parks.front());
        parks.pop_front();
        Player* found = joined(q.slot, q.join, false);
        if (!found)
            continue;
        if (q.unpark) {
            if (auto h = found->holders.find(q.key); h != found->holders.end())
                h->second.missing = {};
            for (auto& e : found->entries)
                if (q.key == e.row.key && e.row.kind == KIS_ENTRY_PARKED)
                    e.row.reason = KIS_PARK_UNREGISTERED;
            continue;
        }
        bool had_holder = found->holders.count(q.key) != 0;
        if (!park_holder(a, q.slot, q.join, q.key, q.reason, q.retired, lock))
            return;
        found = joined(q.slot, q.join, false);
        if (!found)
            continue;
        auto& p = *found;
        // Never lower a reason: an unload must not turn a held bag into one that restores by itself.
        for (auto& e : p.entries)
            if (q.key == e.row.key && e.row.kind == KIS_ENTRY_PARKED)
                e.row.reason = std::max(e.row.reason, q.reason);
        settle(p);
        if (!had_holder && !q.retired)
            model.event(KIS_EVENT_PARKED, &p, q.key, 0, parked_reason(p, q.key, q.reason));
    }
    // Sample once per Post at most, only when a holder is due. An unreadable map counts as zero
    // until a readable registry appears. No pointers or counts survive the holder's lifetime.
    std::optional<uint32_t> registry_size;
    const auto item_count = [&] {
        if (!registry_size) {
            uint32_t count = 0;
            unsigned long code = 0;
            registry_size = a.items && registry_count(a.items, &count, &code) ? count : 0;
        }
        return *registry_size;
    };
    std::vector<std::pair<uint32_t, uint64_t>> building;
    for (const auto& [slot, p] : model.players)
        building.emplace_back(slot, p.witness.join);
    for (const auto [slot, join] : building) {
        if (!begin_build(slot, join))
            continue;
        bool regroup = false;
        // Keys, not map iterators: the owner of a key may retire (or a mod register) while a hint runs.
        std::vector<std::string> keys_now;
        for (const auto& [key, r] : model.registrations)
            keys_now.push_back(key);
        for (const auto& key : keys_now) {
            Player* found = joined(slot, join);
            if (!found)
                break;
            auto& p = *found;
            auto registration = model.registrations.find(key);
            if (registration == model.registrations.end())
                continue;
            const Registration& r = registration->second;
            auto h = p.holders.find(key);
            bool created_now = h == p.holders.end();
            uint32_t restored_stacks = 0, restored_items = 0;
            if (created_now) {
                std::set<std::string> keys;
                for (const auto& e : p.entries)
                    keys.insert(e.row.key);
                for (const auto& [k, v] : p.holders)
                    if (k.rfind("~return/", 0) != 0)
                        keys.insert(k);
                if (keys.size() >= KIS_MAX_STORAGES && !keys.count(key))
                    continue;
                Holder created;
                HolderBuild build;
                const auto retry_key = std::make_pair(slot, key);
                if (!create_holder(a, p.witness.player, r.slots, &created, &build)) {
                    const auto failure = holder_failure(build);
                    if (build.retryable() && !holder_retries.count(retry_key)) {
                        holder_retries.emplace(retry_key, HolderRetry{join, api->server_world(), a.storage, r.handle});
                        items_log(KILN_LOG_WARN, "%s (slot %u; one retry at next safe Post)", failure.c_str(), slot);
                        continue; // this holder stays Waiting; do not consume its rows or emit RESTORED
                    }
                    holder_retries.erase(retry_key);
                    off(KILN_CAP_REASON_FAULTED, failure + " (no retry)");
                    return;
                }
                holder_retries.erase(retry_key);
                model.mark_built(slot, key, created.entity, created.pages);
                h = p.holders.find(key);
            }
            auto& missing = h->second.missing;
            const auto eligible = [&](const Entry& e) {
                return key == e.row.key && (e.row.kind == KIS_ENTRY_LIVE ||
                                            (e.row.kind == KIS_ENTRY_PARKED && e.row.reason < KIS_PARK_HELD));
            };
            // Leave the vector and its records in place while idle, including when visiting other keys.
            std::vector<Entry> pending;
            if (!missing.waiting(step, h->second.stacks < r.slots, item_count) &&
                std::any_of(p.entries.begin(), p.entries.end(), eligible))
                pending.swap(p.entries);
            bool missed = false, overflow = false;
            uint32_t newly_missing = 0, missing_items = 0;
            for (auto& e : pending) {
                if (!eligible(e)) {
                    p.entries.push_back(std::move(e));
                    continue;
                }
                regroup = true;
                for (auto record : e.records) {
                    uint32_t why = 0;
                    uint32_t kind = KIS_ENTRY_QUARANTINE;
                    Record decoded;
                    ItemTraits info;
                    if (record.length > KIS_RECORD_MAX || !decode_record(record.data, record.length, &decoded) ||
                        decoded.slot != record.slot || decoded.item != record.item || decoded.count != record.count)
                        why = KIS_QUARANTINE_DECODE;
                    else if (record.slot >= e.row.slots)
                        why = KIS_QUARANTINE_SLOT;
                    else if (!record.count)
                        why = KIS_QUARANTINE_COUNT;
                    else if (!record.item)
                        why = KIS_QUARANTINE_DECODE;
                    else if (!item_traits(a.items, record.item, &info))
                        why = KIS_QUARANTINE_UNKNOWN_ITEM;
                    else if (record.count > info.max_stack || (info.pide && record.count != 1))
                        why = KIS_QUARANTINE_COUNT;
                    else if (!r.filter.allows(record.item, info.category, info.equip, info.pide)) {
                        why = KIS_PARK_FILTER;
                        kind = KIS_ENTRY_PARKED;
                    } else {
                        uint32_t destination = record.slot;
                        if (e.row.kind == KIS_ENTRY_PARKED &&
                            (destination >= r.slots || !slot_free(h->second, destination))) {
                            destination = 0;
                            while (destination < r.slots && !slot_free(h->second, destination))
                                ++destination;
                        }
                        if (destination >= r.slots) {
                            why = KIS_PARK_OVERFLOW;
                            kind = KIS_ENTRY_PARKED;
                        } else {
                            auto moved = record;
                            moved.slot = static_cast<uint16_t>(destination);
                            moved.data[0] = static_cast<uint8_t>(destination);
                            if (insert_record(a, h->second, moved, &why)) {
                                ++restored_stacks;
                                restored_items += moved.count;
                                continue;
                            }
                        }
                    }
                    // The key can be registered before the item's definition. Both the traits lookup and
                    // insert_record can miss it. Keep the bytes eligible for a later Post and the next world.
                    if (kind == KIS_ENTRY_QUARANTINE && why == KIS_QUARANTINE_UNKNOWN_ITEM) {
                        kind = KIS_ENTRY_PARKED;
                        why = KIS_PARK_UNREGISTERED;
                        missed = true;
                    }
                    overflow |= kind == KIS_ENTRY_PARKED && why == KIS_PARK_OVERFLOW;
                    auto part = entry_for(key, kind, e.row.slots, kind == KIS_ENTRY_PARKED ? why : 0);
                    if (kind == KIS_ENTRY_QUARANTINE)
                        record.reason = static_cast<uint8_t>(why);
                    part.records.push_back(record);
                    p.entries.push_back(std::move(part));
                    // Missing definitions can affect an entire bag. Report the transition once per key,
                    // with the actual number of stacks, and stay quiet on subsequent misses.
                    if (kind == KIS_ENTRY_PARKED && why == KIS_PARK_UNREGISTERED) {
                        if (e.row.kind == KIS_ENTRY_LIVE) {
                            ++newly_missing;
                            missing_items += record.count;
                        }
                    } else if (e.row.kind != kind || e.row.reason == KIS_PARK_UNREGISTERED) {
                        model.event(kind == KIS_ENTRY_PARKED ? KIS_EVENT_PARKED : KIS_EVENT_QUARANTINED, &p, key, 0,
                                    why);
                        model.events.back().stacks = 1;
                        model.events.back().items = record.count;
                    }
                }
                if (e.row.kind == KIS_ENTRY_LIVE)
                    for (unsigned ref = 0; ref < 4; ++ref)
                        if (e.row.refs[ref] != KIS_REF_NONE && e.row.refs[ref] < r.slots) {
                            h->second.refs[ref] = e.row.refs[ref];
                            static constexpr uint32_t equipment[]{12, 14, 15, 16};
                            if (refs.size() < 1024)
                                refs.push_back({slot, p.witness.join, key, equipment[ref], e.row.refs[ref], true});
                        }
            }
            if (newly_missing) {
                model.event(KIS_EVENT_PARKED, &p, key, 0, KIS_PARK_UNREGISTERED);
                model.events.back().stacks = newly_missing;
                model.events.back().items = missing_items;
            }
            if (missed) {
                missing.check_at = step + 25;
                missing.overflow = overflow;
            } else if (!pending.empty())
                missing = {};
            h->second.stacks = 0;
            for (auto page : h->second.pages) {
                uint32_t cells[24]{};
                if (component_copy(api->server_world(), kHashInventory, page, cells, 96))
                    for (unsigned cell = 0; cell < 8; ++cell)
                        if (cells[cell * 3] && cells[cell * 3 + 1])
                            ++h->second.stacks;
            }
            if (created_now || restored_stacks) {
                model.event(KIS_EVENT_RESTORED, &p, key);
                auto& e = model.events.back();
                e.target = h->second.entity;
                e.stacks = restored_stacks;
                e.items = restored_items;
                if (p.build_pass_completed)
                    e.flags |= KIS_EVENT_LIVE;
                items_log(KILN_LOG_INFO, "player-storage: %s restored for slot %u: %u stacks%s", key.c_str(), slot,
                          restored_stacks, p.paired ? " (paired)" : " (unpaired/new)");
                if (!housekeeping(KIS_STAGE_RESTORED, lock))
                    return;
            }
        }
        if (Player* found = joined(slot, join)) {
            found->build_pass_completed = true;
            if (regroup) // idle parked bags are already bounded, avoid copying all their records every Post
                settle(*found);
            return_equipment(*found, item_count);
        }
    }
    return_post(a, lock);
}
void KILN_CALL post(const KilnTickInfo*, void*) {
    std::lock_guard callback_lock(callback_mu);
    in_post = true;
    post_body();
    in_post = false;
}
bool program_slot(int32_t program, const char* name, int32_t* list, int32_t* slot) {
    for (int32_t l : {int32_t(KILN_GAME_LIST_WRITE), int32_t(KILN_GAME_LIST_WRITE_OPT), int32_t(KILN_GAME_LIST_READ),
                      int32_t(KILN_GAME_LIST_READ_OPT), int32_t(KILN_GAME_LIST_SYS_READ)}) {
        KilnStr names[64]{};
        int32_t n = world_api->game_program_list(KILN_WORLD_SERVER, program, l, names, 64);
        if (n > 64)
            return false;
        for (int32_t i = 0; i < n; ++i)
            if (same(names[i], name)) {
                *list = l;
                *slot = i;
                return true;
            }
    }
    return false;
}
uint32_t KILN_CALL death_each(uint64_t* iter, uint32_t row, uint32_t entity, void* user) {
    auto& context = *static_cast<DeathSlice*>(user);
    auto* slice = context.slice;
    if (slice->entity_stride != 16 || row >= slice->count || !slice->entity_ids)
        return 0;
    uint32_t source = 0;
    if (!load(reinterpret_cast<const uint8_t*>(slice->entity_ids) + row * slice->entity_stride, 4, &source))
        return 0;
    uint32_t n = 0;
    uint8_t writable = 0;
    auto state =
        static_cast<const uint8_t*>(world_api->game_slice_slot(slice, iter, loot_list, loot_slot, &n, &writable));
    uint8_t value = 0;
    if (!state || n <= loot_state_offset || !load(state, loot_state_offset, &value))
        return 0;
    std::lock_guard lock(storage_mu);
    if (context.before) {
        if (value != 1 || graves_done.count(entity))
            return 0;
        auto settings = static_cast<const uint8_t*>(
            world_api->game_slice_slot(slice, iter, settings_list, settings_slot, &n, &writable));
        uint8_t mode = 0;
        if (!settings || n <= tombstone_mode_offset || !load(settings, tombstone_mode_offset, &mode) || mode > 2)
            return 0;
        grave_before[entity] = {source, mode};
    } else {
        auto before = grave_before.find(entity);
        if (before == grave_before.end())
            return 0;
        auto candidate = before->second;
        grave_before.erase(before);
        if (value != 2 && value != 3)
            return 0;
        if (!graves_done.insert(entity).second)
            return 0;
        auto* p = player_entity(candidate.player);
        if (p && p->restored && !p->locked && deaths.size() < 1024) {
            Death death{p->witness.slot, entity, candidate.mode, p->witness.join, step, {}};
            for (const auto& [key, holder] : p->holders)
                if (model.registrations.count(key))
                    death.holders.push_back(holder.entity);
            if (!death.holders.empty())
                deaths.push_back(std::move(death));
        }
    }
    return 0;
}
void KILN_CALL death_stage(KilnGameSlice* slice, void* user) {
    if (!enabled || slice->world_kind != KILN_WORLD_SERVER)
        return;
    DeathSlice ctx{slice, user == nullptr};
    world_api->game_slice_iterate(slice, &death_each, &ctx);
}
void install_death_wrap() {
    if (death_before_wrap || !world_api || !enabled)
        return;
    int32_t index = world_api->game_program_find(KILN_WORLD_SERVER, str("player_items_loot"));
    if (index < 0)
        return;
    if (!field("CreateItemLoot", "lootCreationState", &loot_state_offset, 1) ||
        !field("GameSettings", "tombstoneMode", &tombstone_mode_offset, 1) ||
        !program_slot(index, "CreateItemLoot", &loot_list, &loot_slot) ||
        (!program_slot(index, "GameSettings", &settings_list, &settings_slot) &&
         !program_slot(index, "ecs::GameSettings", &settings_list, &settings_slot)) ||
        world_api->game_program_wrap(items_owner(), KILN_WORLD_SERVER, index, KILN_WRAP_BEFORE, 0, &death_stage,
                                     nullptr, &death_before_wrap) != KILN_OK ||
        world_api->game_program_wrap(items_owner(), KILN_WORLD_SERVER, index, KILN_WRAP_AFTER, 0, &death_stage,
                                     reinterpret_cast<void*>(1), &death_after_wrap) != KILN_OK) {
        off(KILN_CAP_REASON_SYMBOL_MISSING, "items.storage: tombstone source/state hook unavailable");
    }
}
bool death_wrap_ready() {
    if (!death_before_wrap || !death_after_wrap || !world_api)
        return false;
    for (auto handle : {death_before_wrap, death_after_wrap}) {
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (world_api->game_wrap_info(handle, &info) != KILN_OK || info.state == KILN_WRAP_REFUSED ||
            info.state == KILN_WRAP_REMOVED || info.disabled != KILN_WRAP_OK) {
            off(KILN_CAP_REASON_FAULTED, "items.storage: tombstone observation wrap refused or disabled");
            return false;
        }
        if (info.state != KILN_WRAP_ACTIVE)
            return false;
    }
    return true;
}
void death_moves(const Access& a) {
    const size_t pending = deaths.size();
    for (size_t n = 0; n < pending; ++n) {
        auto q = deaths.front();
        deaths.pop_front();
        auto i = model.players.find(q.slot);
        if (i == model.players.end() || i->second.witness.join != q.join || !i->second.restored || i->second.locked ||
            (i->second.witness.flags & KIS_WITNESS_LEFT))
            continue;
        auto& p = i->second;
        PageSet target{};
        bool initialized = false;
        if (!read_pages(a, q.grave, &target, &initialized) || !initialized) {
            if (step - q.submitted < 250)
                deaths.push_back(q);
            continue;
        }
        for (auto& [key, h] : p.holders) {
            if (std::find(q.holders.begin(), q.holders.end(), h.entity) == q.holders.end())
                continue;
            auto registration = model.registrations.find(key);
            if (registration == model.registrations.end())
                continue;
            auto rule = registration->second.death;
            uint32_t stacks = 0, items = 0;
            PageSet source{};
            if (!read_pages(a, h.entity, &source, &initialized) || !initialized)
                continue;
            auto* tx = static_cast<uint8_t*>(_aligned_malloc(static_cast<size_t>(E.tx_size), 16));
            if (!tx) {
                off(KILN_CAP_REASON_FAULTED, "items.storage: cannot allocate death transaction");
                return;
            }
            for (uint32_t page = 0; page < source.n; ++page)
                for (const auto& stack : source.p[page].s) {
                    if (is_empty(stack))
                        continue;
                    ItemTraits info;
                    if (!item_traits(a.items, stack.item, &info) ||
                        !death_takes(rule, q.mode, info.category, true, true))
                        continue;
                    MoveJob job{};
                    job.r.size = sizeof job.r;
                    job.r.kind = KILN_MOVE_STACK;
                    job.r.from = h.entity;
                    job.r.to = q.grave;
                    job.r.slot = stack.slot;
                    KilnItemsMoveResult result{};
                    unsigned long code = 0;
                    NoteLease notices;
                    KilnEntity notice_roots[]{h.entity, q.grave};
                    notices.begin(a, notice_roots, 2);
                    bool moved_ok = run_move(a, job, tx, &result, &code);
                    notices.end(a);
                    if (!moved_ok) {
                        abandon_tx(tx);
                        _aligned_free(tx);
                        off(KILN_CAP_REASON_FAULTED, "items.storage: death move faulted");
                        return;
                    }
                    if (result.done) {
                        ++stacks;
                        items += result.done;
                    }
                }
            _aligned_free(tx);
            model.event(KIS_EVENT_DEATH, &p, key, 0, rule);
            auto& e = model.events.back();
            e.target = items ? q.grave : 0;
            e.stacks = stacks;
            e.items = items;
            if (items)
                ++p.changes;
            items_log(KILN_LOG_INFO, "player-storage: death %s: %u stacks, %u items -> tombstone %u", key.c_str(),
                      stacks, items, e.target);
        }
    }
}
} // namespace
void storage_init() {
    api = items_api();
    storage_guards.store(&guards);
    S.structural_gate = &structural_gate;
    S.server_world = &live_server_world;
    uintptr_t capture_at = 0, read_at = 0, join_at = 0, stage_at = 0, transfer_at = 0, template_at = 0;
    std::array<int64_t, 8> layout{};
    detail = "sigdb items.storage or kiln.items transactions/read unavailable";
    const char* names[]{"characters/struct.equip0", "characters/struct.equip1",     "characters/struct.equip_last",
                        "characters/struct.refs",   "characters/struct.main_pages", "characters/struct.extra_pages",
                        "characters/struct.list",   "items/record.stride"};
    bool ok = api->feature(str("items.storage")) && E.tx_ok && E.read_ok;
    for (unsigned i = 0; i < 8 && ok; ++i)
        ok = constant(names[i], &layout[i]);
    if (ok)
        ok = derive_layout(layout, &S.layout, &detail);
    if (ok)
        ok = gf_resolved("items/RecordFromStack", gf::items::recordFromStack::is_resolved()) &&
             gf_resolved("items/RecordWrite", gf::items::recordWrite::is_resolved()) &&
             gf_resolved("items/RecordRead", gf::items::recordRead::is_resolved()) &&
             gf_resolved("items/WriteComponentTick", gf::items::writeComponentTick::is_resolved()) &&
             gf_resolved("items/PideFromRecord", gf::items::pideFromRecord::is_resolved()) &&
             gf_resolved("items/CreateEntity", gf::items::createEntity::is_resolved()) &&
             gf_resolved("spawn/DestroyEntity", gf::spawn::destroyEntity::is_resolved()) &&
             symbol("items/PageTemplateGuid", &template_at);
    uint8_t guid[16]{};
    if (ok && (!storage_copy(guid, reinterpret_cast<void*>(template_at), 16) ||
               std::memcmp(guid, default_inventory_guid, 16))) {
        ok = false;
        detail = "items/PageTemplateGuid: wrong DefaultInventory template";
    }
    const char* bn[]{"items/record.binding.dye",   "items/record.binding.durability",   "items/record.binding.fuel",
                     "items/record.binding.level", "items/record.binding.perks_legacy", "items/record.binding.perks",
                     "items/record.binding.gem"};
    for (unsigned i = 0; i < 7 && ok; ++i)
        ok = constant(bn[i], &binding_offsets[i]);
    if (ok) {
        ok = constant("players/rec.stride", &player_stride) && constant("players/rec.account", &account_offset) &&
             constant("characters/rec.character", &id_offset);
        int64_t st = -1;
        if (ok && api->constant(str("players/rec.state"), &st) == KILN_OK && st >= 0 && st < player_stride)
            state_offset = st;
    }
    if (ok)
        ok = gf_address("characters/Capture", gf::characters::capture::address(), &capture_at) &&
             gf_address("characters/Read", gf::characters::read::address(), &read_at) &&
             gf_address("characters/JoinApply", gf::characters::joinApply::address(), &join_at) &&
             gf_address("gameplay/DeliverEvents", gf::gameplay::deliverEvents::address(), &transfer_at);
    if (ok)
        ok = qualified(capture_at, "characters/Capture") && qualified(read_at, "characters/Read") &&
             qualified(join_at, "characters/JoinApply") && qualified(transfer_at, "gameplay/DeliverEvents");
    if (ok) {
        auto s_cap = gf::characters::capture::after(items_owner(), &on_capture_after, 0, 0, "characters/Capture");
        auto s_read = s_cap.ok() ? gf::characters::read::after(items_owner(), &on_read_after, 0, 0, "characters/Read")
                                 : gf::Subscription{};
        auto s_join_after = s_read.ok() ? gf::characters::joinApply::after(items_owner(), &on_join_apply_after, 0, 0, "characters/JoinApply-after")
                                        : gf::Subscription{};
        // A fault in either JoinApply handler drops both: from then on a join without JoinApply proves nothing.
        auto s_join_before = s_join_after.ok() ? gf::characters::joinApply::before(items_owner(), &on_join_apply_before, 0, 0, "characters/JoinApply-before",
                                                                                 [](KilnHandle) noexcept { join_hook_lost = true; })
                                               : gf::Subscription{};
        ok = s_join_before.ok();
        if (ok) {
            s_cap.detach();
            s_read.detach();
            s_join_after.detach();
            s_join_before.detach();
        } else {
            detail = "items.storage: character hook installation failed";
        }
    }
    stage_point = false;
    if (ok && gf_address("saves/CapturesDone", gf::saves::capturesDone::address(), &stage_at) &&
        qualified(stage_at, "saves/CapturesDone")) {
        auto s_stage = gf::saves::capturesDone::after(items_owner(), &on_captures_done_after, 0, 0, "saves/CapturesDone");
        if (s_stage.ok()) {
            s_stage.detach();
            stage_point = true;
        }
    }
    if (!stage_point)
        report("items.storage.persist", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "no captures-done hook on this build");
    // Carried pairs: the game's two converters observed inside a capture and a join apply (carried_map.h). Without
    // them storage works as before; only items.storage.carried is off.
    uintptr_t from_stack_at = 0, from_record_at = 0;
    carried_on = false;
    if (!ok || !stage_point)
        carried_detail = ok ? "no captures-done hook on this build" : "items.storage is off: " + detail;
    else if (!gf_address("items/RecordFromStack", gf::items::recordFromStack::address(), &from_stack_at) ||
             !gf_address("items/PideFromRecord", gf::items::pideFromRecord::address(), &from_record_at) ||
             !qualified(from_stack_at, "items/RecordFromStack") || !qualified(from_record_at, "items/PideFromRecord"))
        carried_detail = "the record converters cannot be observed on this build: " + detail;
    else {
        auto s_before = gf::characters::capture::before(items_owner(), &on_capture_before, 0, 0, "characters/Capture-carried");
        auto s_stack = s_before.ok() ? gf::items::recordFromStack::observe(items_owner(), &on_record_from_stack, 0, 0,
                                                                            "items/RecordFromStack-carried")
                                     : gf::Subscription{};
        auto s_record = s_stack.ok() ? gf::items::pideFromRecord::observe(items_owner(), &on_pide_from_record, 0, 0,
                                                                           "items/PideFromRecord-carried")
                                     : gf::Subscription{};
        if (s_record.ok()) {
            s_before.detach();
            s_stack.detach();
            s_record.detach();
            carried_on = true;
        } else
            carried_detail = "items.storage.carried: converter observer installation failed";
    }
    if (carried_on)
        report("items.storage.carried", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    else
        report("items.storage.carried", KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, carried_detail.c_str());
    enabled = ok;
    reason = ok ? uint32_t(KILN_CAP_REASON_NONE) : uint32_t(KILN_CAP_REASON_SYMBOL_MISSING);
    if (ok)
        detail = "waiting for services";
    else
        report("items.storage", KILN_CAP_UNAVAILABLE, reason, detail.c_str());
    KilnHandle h = 0;
    post_point = api->subscribe_tick(items_owner(), KILN_TICK_POST, &post, nullptr, &h) == KILN_OK;
    if (!post_point)
        off(KILN_CAP_REASON_SERVICE_MISSING, "items.storage: no server Post/no-jobs point");
    api->register_service(items_owner(), str(KILN_ITEMS_STORAGE_SERVICE), &table);
    report("items.storage.persistence_health", KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for a storage save");
}
namespace {
void KILN_CALL storage_owner_retiring(KilnOwner, void*);
// The client inventory guard: an after subscription on gameplay/DeliverEvents, through kiln.gate.functions.
// On a refusal detail says which check failed: the sigdb feature, the symbol, the live code, the reflected client input layout or the install.
bool install_client_guard() {
    uintptr_t at = 0;
    if (!api->feature(str("players.client_action_hold"))) {
        detail = "sigdb feature players.client_action_hold is off on this build";
        return false;
    }
    if (!gf_address("gameplay/DeliverEvents", gf::gameplay::deliverEvents::address(), &at) ||
        !qualified(at, "gameplay/DeliverEvents"))
        return false;
    ClientLayout layout;
    if (auto why = client_layout(types_api, &layout); !why.empty()) {
        detail = "client input layout: " + why;
        return false;
    }
    client_actions = std::move(layout.actions);
    input_size = layout.input_size;
    consumed_size = layout.consumed_size;
    auto sub = gf::gameplay::deliverEvents::after(items_owner(), &on_deliver_events_after, 0, 0, "items/StorageClientGuard");
    if (!sub.ok()) {
        detail = "gameplay/DeliverEvents: kiln.gate.functions subscription failed";
        return false;
    }
    sub.detach();
    return true;
}
}
void storage_ready() {
    world_api = static_cast<const KilnWorldApi*>(api->service(str(KILN_WORLD_SERVICE), 1));
    types_api = static_cast<const KilnTypesApi*>(api->service(str(KILN_TYPES_SERVICE), 1));
    players_api = static_cast<const KilnPlayersApi*>(api->service(str(KILN_PLAYERS_SERVICE), 1));
    saves_api = static_cast<const KilnSavesApi*>(api->service(str(KILN_SAVES_SERVICE), 1));
    if (!enabled)
        return;
    if (!world_api || world_api->header.size < offsetof(KilnWorldApi, in_program) + sizeof(world_api->in_program) ||
        !world_api->game_program_find || !world_api->game_program_list || !world_api->game_program_wrap ||
        !world_api->game_wrap_info || !types_api ||
        types_api->header.size < offsetof(KilnTypesApi, in_system_callback) + sizeof(types_api->in_system_callback) ||
        !types_api->type_by_name || !types_api->type_info || !types_api->type_field || !players_api ||
        players_api->header.size < offsetof(KilnPlayersApi, status) + sizeof(players_api->status) ||
        !players_api->get || !players_api->status || !saves_api ||
        saves_api->header.size < offsetof(KilnSavesApi, next_event) + sizeof(saves_api->next_event) ||
        !saves_api->next_event) {
        off(KILN_CAP_REASON_SERVICE_MISSING, "items.storage: world/types/players/saves service missing");
        return;
    }
    auto hooks = hooks_v2_api();
    if (!hooks ||
        hooks->header.size <
            offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(hooks->subscribe_owner_retiring) ||
        !hooks->subscribe_owner_retiring ||
        hooks->subscribe_owner_retiring(items_owner(), &storage_owner_retiring, nullptr, &retiring_subscription) !=
            KILN_OK) {
        off(KILN_CAP_REASON_SERVICE_MISSING, "items.storage: hooks.owner_cleanup unavailable");
        return;
    }
    if (!install_client_guard()) {
        off(KILN_CAP_REASON_SYMBOL_MISSING, "items.storage: client inventory guard is unavailable: " + detail);
        return;
    }
    resolve_main_baseline();
    detail = baseline_authored ? "ready; baseline from 1_Player original InventorySetup"
                               : "ready; 5 pages: baseline from the authored default";
    report("items.storage", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "player storage native service");
    if (stage_point)
        report("items.storage.persist", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "captures-done stage");
}
namespace {
// The players of this step: new logins, and the entries of players who left. Under storage_mu.
void follow_players() {
    watch_logins();
    for (auto& [slot, p] : model.players) {
        if (p.witness.flags & KIS_WITNESS_LEFT)
            continue;
        // Another connection has the slot (and the entity id) before the last one was seen to leave. The game cleared the
        // record in between, so no save captures the last character any more.
        if (slot_reassigned(p)) {
            drop_entry(slot, p);
            continue;
        }
        if (!p.applied)
            continue;
        KilnPlayer player{};
        player.size = sizeof player;
        if (players_api->get(p.witness.player, &player) != KILN_OK || player.state == KILN_PLAYER_LEAVING) {
            if (!p.leaving) {
                p.leaving = true;
                p.leave_step = step;
            }
            if (step - p.leave_step > 250) {
                // The game's leave save captures the live character (characters/Capture reads its entity). While the
                // player entity exists that capture can still come, late behind a world save that is still writing;
                // tearing the holders down first would let it publish a character whose storage was never captured
                // with it (an item moved since the last save lost, or duplicated). Only a gone entity is torn down.
                if (!character_gone(p))
                    continue;
                drop_entry(slot, p);
            }
        } else
            p.leaving = false;
    }
}
} // namespace
void storage_pre(uint64_t current) {
    capture_diagnostics();
    deliver_returns();
    std::lock_guard lock(storage_mu);
    step = current;
    if (enabled && players_api) {
        if (!baseline_authored && current % 50 == 1)
            resolve_main_baseline();
        install_death_wrap();
        follow_players();
    }
    if (current % 50 == 0)
        report_not_ready(GetTickCount64());
}
bool storage_work() {
    std::lock_guard lock(storage_mu);
    return enabled &&
           (!model.registrations.empty() || !refs.empty() || !garbage.empty() || !returns.empty() || !parks.empty() ||
            !deaths.empty() || std::any_of(model.players.begin(), model.players.end(), [](const auto& row) {
                const auto& player = row.second;
                return player.restored && player.applied && !player.locked && !(player.witness.flags & KIS_WITNESS_LEFT) &&
                       (!player.build_pass_completed || (stage_point && std::any_of(player.entries.begin(), player.entries.end(),
                           [&](const Entry& e) {
                               return equipment_return_due(player, e, step, false); // registrations is empty here
                           })));
            }));
}
void storage_program(const Access& a) {
    std::lock_guard lock(storage_mu);
    if (!enabled)
        return;
    structural_access = {};
    structural_access.storage = a.storage;
    structural_access.items = a.items;
    structural_access.attributes = a.attributes;
    death_moves(a);
    return_moves(a);
    while (!refs.empty()) {
        auto q = std::move(refs.front());
        refs.pop_front();
        auto p = model.players.find(q.slot);
        if (p == model.players.end() || p->second.witness.join != q.join || slot_reassigned(p->second))
            continue;
        auto h = p->second.holders.find(q.key);
        auto registration = model.registrations.find(q.key);
        if (h == p->second.holders.end() || registration == model.registrations.end() ||
            (q.index != KIS_REF_CLEAR && (q.index >= registration->second.slots || q.index >= h->second.slots ||
                                          q.index / 8 >= h->second.pages.size())))
            continue;
        uint64_t cell = q.index == KIS_REF_CLEAR ? 0 : KILN_SLOT_ID(h->second.pages[q.index / 8], q.index % 8);
        // clearing touches the reference only while it still points into this storage
        if (reference_write(a, p->second.witness.player, q.equip, cell, q.only_empty,
                            q.index == KIS_REF_CLEAR ? &h->second.pages : nullptr)) {
            unsigned ref = q.equip == 12 ? 0 : q.equip == 14 ? 1 : q.equip == 15 ? 2 : 3;
            h->second.refs[ref] = q.index == KIS_REF_CLEAR ? KIS_REF_NONE : static_cast<uint16_t>(q.index);
            ++p->second.changes;
        }
    }
}
namespace {
void retire_owner_locked(KilnOwner owner) {
    if (!owner || model.retired.count(owner))
        return;
    if (model.owns_persist(owner)) {
        stage_fn = nullptr;
        stage_user = nullptr;
    }
    refs.erase(std::remove_if(refs.begin(), refs.end(),
                              [&](const Ref& ref) {
                                  auto r = model.registrations.find(ref.key);
                                  return r != model.registrations.end() && r->second.owner == owner;
                              }),
               refs.end());
    for (auto& q : returns)
        if (q.owner == owner)
            q.done = nullptr;
    for (auto& r : returned)
        if (r.owner == owner)
            r.fn = nullptr;
    for (auto& [slot, p] : model.players)
        for (const auto& [key, r] : model.registrations)
            if (r.owner == owner && p.holders.count(key))
                parks.push_back({slot, p.witness.join, key, KIS_PARK_UNREGISTERED, false, true});
    for (auto i = holder_retries.begin(); i != holder_retries.end();) {
        auto r = model.registrations.find(i->first.second);
        if (r != model.registrations.end() && r->second.owner == owner)
            i = holder_retries.erase(i);
        else
            ++i;
    }
    model.revoke(owner);
}
void KILN_CALL storage_owner_retiring(KilnOwner owner, void*) {
    // A stage or return callback can be waiting on this thread. It runs outside storage_mu.
    kiln::retire::mark(owner);
    std::lock_guard lock(storage_mu);
    retire_owner_locked(owner);
}
} // namespace
void storage_cancel_owner(KilnOwner owner) {
    if (!owner)
        return;
    std::lock_guard callback_lock(callback_mu);
    std::lock_guard lock(storage_mu);
    retire_owner_locked(owner);
}
void storage_reset() {
    std::lock_guard callback_lock(callback_mu);
    std::lock_guard lock(storage_mu);
    for (auto& q : returns) {
        q.result.status = KILN_ITEMS_DROPPED;
        std::snprintf(q.result.message, sizeof q.result.message, "server world closed");
        returned.push_back({q.owner, q.done, q.user, q.result});
    }
    returns.clear();
    model.reset_session();
    carried_maps.clear();
    save_watch.forget();
    holder_retries.clear();
    connections = {};
    waiting = {};
    last_not_ready_check = 0;
    structural_access = {};
    refs.clear();
    parks.clear();
    garbage.clear();
    unreadable_pages.clear();
    deaths.clear();
    grave_before.clear();
    graves_done.clear();
}
} // namespace kitems
