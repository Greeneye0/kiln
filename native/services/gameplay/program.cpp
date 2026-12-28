// SPDX-License-Identifier: MIT
// gate: binder gameplay (kiln_gameplay's own program: the injects and offer components worldState's inject and offer count)
// kiln_gameplay: Kiln's own system program (registered through kiln.world). It sends the game's request events that
// inject() queued, with the game's own emitter, so they reach the game's handlers (and kiln.gameplay's Pre) exactly as a
// client's or a villager's would: CraftRecipeEvent (handle_crafting_events), AcceptOfferedInteractionEvent
// (interaction_attempt), LootInteractionEvent (loot_pickup_item, immediate_loot_action).
#include "game_functions/gameplay.g.h"
#include "internal.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

#include <algorithm>
#include <cstddef>
#include <iterator>
#include <unordered_map>

namespace kg {
namespace {
namespace gf = kiln::gate::functions;

const KilnWorldApi* g_world_api = nullptr;
KilnHandle g_program = 0;
int32_t g_slot_accept = -1, g_slot_craft = -1, g_slot_loot = -1;
bool g_has_time = false;

std::mutex g_mu;
std::vector<KilnGameplayInject> g_queue;
bool g_active = false;
std::atomic<uint16_t> g_pid{0};

// component_change (Kiln.Gameplay Offers): applied through kiln.world's queue_add / queue_remove in the next update.
struct Change {
    KilnEntity entity;
    uint32_t hash;
    uint32_t op;
    KilnOwner owner;
    std::vector<uint8_t> data;
};
std::vector<Change> g_changes;  // under g_mu
// Who added which offer component on which entity ((entity << 32) | hash -> owner), so a remove only takes off what
// that owner added through component_change (never the game's own offer, never another mod's). Under g_mu.
struct Owned { KilnOwner owner; bool pending; };
std::unordered_map<uint64_t, Owned> g_owned;
// One record per component on an entity. A block over the game's own furniture (Kiln.Blocks' GameFurnitureBlock) puts a
// prompt on every such piece of every base, three or four components each.
constexpr size_t kFirstPrune = 65536;
size_t g_prune_at = kFirstPrune;
// component_change is limited to the three run-time components of an interaction offer (Kiln.Gameplay Offers), and for
// Kiln.Blocks' GameFurnitureBlock the place a guest sits and the three of an inventory.
constexpr uint32_t kOfferComponents[] = {0x78EE0F23u /* InteractionOfferRuntime */, 0x8598AD86u /* ClientInteractionOffer */,
                                         0x50311280u /* CheckPlayerInRange */, 0xB5E29B48u /* InteractionAttachment */,
                                         0xC24DF82Au /* InventorySetup */, 0xB4AD5EC0u /* InventorySetupInit */,
                                         0x37C4CFE7u /* InventoryEmptyState */};
// An inventory's pages are entities of their own, which would stay behind with everything in them: never taken off again.
constexpr uint32_t kStays[] = {0xC24DF82Au, 0xB4AD5EC0u, 0x37C4CFE7u};
bool permanent(uint32_t hash) {
    return std::find(std::begin(kStays), std::end(kStays), hash) != std::end(kStays);
}
uint32_t g_player_input = 0;  // hash of PlayerInput: players are refused

// The component's size as kiln.types reflects it from the game's type table; 0 = unknown (no kiln.types, an older
// table, or a type it does not list), and then only the 1..256 bound applies. Not a hot path: mods call it rarely.
std::atomic<const KilnTypesApi*> g_types{nullptr};
uint32_t reflected_size(uint32_t hash) {
    const KilnTypesApi* t = g_types.load(std::memory_order_acquire);
    if (!t && g_api) {
        t = static_cast<const KilnTypesApi*>(g_api->service(kstr(KILN_TYPES_SERVICE), 1));
        if (t && t->header.size < offsetof(KilnTypesApi, type_info) + sizeof t->type_info) t = nullptr;
        if (t) g_types.store(t, std::memory_order_release);
    }
    if (!t || !t->type_by_hash || !t->type_info) return 0;
    const KilnType* type = t->type_by_hash(hash);
    if (!type) return 0;
    KilnTypeInfo info{};
    info.size = sizeof info;
    return t->type_info(type, &info) == KILN_OK ? info.type_size : 0;
}

void emit_one(KilnProgramCtx* ctx, const uint64_t* iter, const KilnGameplayInject& r) {
    int32_t slot = -1;
    uint32_t hash = 0;
    switch (r.kind) {
    case KILN_GAMEPLAY_INJECT_CRAFT: slot = g_slot_craft, hash = H.craft_request; break;
    case KILN_GAMEPLAY_INJECT_INTERACT: slot = g_slot_accept, hash = H.accept_offer; break;
    case KILN_GAMEPLAY_INJECT_LOOT: slot = g_slot_loot, hash = H.loot; break;
    default: return;
    }
    if (slot < 0) return;
    const auto* layout = events::injection(events::current, r.kind);
    if (!layout || !layout->emit_ok()) return;
    void* job = reinterpret_cast<void*>(iter[slot]);
    if (!job) return;
    const auto buf_r = gf::gameplay::jobEventBuffer::call(g_owner, job);
    const auto pid_r = gf::gameplay::jobProgramId::call(g_owner, job);
    if (!buf_r.ok() || !pid_r.ok()) return;
    void* buf = buf_r.value;
    const uint16_t pid = pid_r.value;
    g_pid.store(pid, std::memory_order_relaxed);
    const auto emit_r = gf::gameplay::emitEvent::call(g_owner, buf, hash, layout->size, pid);
    auto* e = emit_r.ok() ? static_cast<uint8_t*>(emit_r.value) : nullptr;
    if (!e) {
        KG_W("inject: the event buffer is full; request kind %u dropped", r.kind);
        return;
    }
    int64_t now = 0;
    if (g_has_time) (void)gf::gameplay::programTime::call(g_owner, ctx, &now);
    std::memcpy(e + layout->time, &now, sizeof now);
    std::memcpy(e + layout->actor, &r.actor, sizeof r.actor);
    std::memcpy(e + layout->target, &r.target, sizeof r.target);
    std::memcpy(e + layout->id, &r.id, sizeof r.id);
    if (r.kind == KILN_GAMEPLAY_INJECT_CRAFT) {
        const uint16_t amount = static_cast<uint16_t>(r.amount ? r.amount : 1);
        std::memcpy(e + layout->amount, &amount, sizeof amount);  // category selections stay zero: the game picks
    } else if (r.kind == KILN_GAMEPLAY_INJECT_LOOT) {
        e[layout->all] = (r.flags & 1) ? 1 : 0;
        e[layout->bypass] = (r.flags & 2) ? 1 : 0;
    }
}

void KILN_CALL each(KilnProgramCtx* ctx, uint64_t* iter, KilnEntity, void*) {
    std::vector<KilnGameplayInject> q;
    std::vector<Change> c;
    {
        std::lock_guard lock(g_mu);
        if (g_queue.empty() && g_changes.empty()) return;
        q.swap(g_queue);
        c.swap(g_changes);
    }
    for (auto& r : q) emit_one(ctx, iter, r);
    // State and init must both land before setup. On a failed command suppress subsequent inventory
    // commands for that entity, including interleaved ones. Leave successful permanent parts in place.
    std::vector<KilnEntity> failed;
    for (auto& ch : c) {
        const bool skip = permanent(ch.hash) && std::find(failed.begin(), failed.end(), ch.entity) != failed.end();
        const KilnResult rc = skip ? KILN_ERR_UNAVAILABLE : ch.op == KILN_GAMEPLAY_COMPONENT_ADD
                                  ? g_world_api->queue_add(ctx, ch.entity, ch.hash, ch.data.data(),
                                                           static_cast<uint32_t>(ch.data.size()))
                                  : g_world_api->queue_remove(ctx, ch.entity, ch.hash);
        if (!skip && rc != KILN_OK && permanent(ch.hash)) failed.push_back(ch.entity);
        {
            std::lock_guard lock(g_mu);
            const uint64_t key = (static_cast<uint64_t>(ch.entity) << 32) | ch.hash;
            const auto it = g_owned.find(key);
            if (it != g_owned.end() && it->second.owner == ch.owner) {
                // An add only owns what reached the engine queue; a failed remove must remain retryable.
                if (permanent(ch.hash) || (ch.op == KILN_GAMEPLAY_COMPONENT_ADD && rc != KILN_OK) ||
                    (ch.op == KILN_GAMEPLAY_COMPONENT_REMOVE && rc == KILN_OK)) g_owned.erase(it);
                else it->second.pending = false;
            }
        }
        if (rc != KILN_OK)
            KG_W("component_change: entity %u component 0x%08x op %u not queued (%d)", ch.entity, ch.hash, ch.op, rc);
    }
}

}  // namespace

void program_register(const void* api) {
    g_world_api = static_cast<const KilnWorldApi*>(api);
    if (!F.emit) return;
    if (!g_world_api || g_world_api->header.size < sizeof(KilnWorldApi)) {
        KG_W("kiln.world is unavailable: inject() is off");
        return;
    }
    g_player_input = g_world_api->component_hash(kstr("PlayerInput"));
    g_has_time = gf::gameplay::programTime::is_resolved();
    static const KilnStr kOut[] = {kstr("AcceptOfferedInteractionEvent"), kstr("CraftRecipeEvent"),
                                   kstr("LootInteractionEvent")};
    KilnProgramDesc d{};
    d.size = sizeof d;
    d.flags = KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY;
    d.name = kstr("kiln_gameplay");
    d.each = &each;
    d.events_out = KilnNames{kOut, 3, 0};
    if (g_world_api->register_program(g_owner, &d, &g_program) != KILN_OK) {
        KG_W("program kiln_gameplay was refused by kiln.world: inject() is off");
        return;
    }
    g_slot_accept = g_world_api->program_slot(g_program, KILN_SLOT_EVENT_OUT, kOut[0]);
    g_slot_craft = g_world_api->program_slot(g_program, KILN_SLOT_EVENT_OUT, kOut[1]);
    g_slot_loot = g_world_api->program_slot(g_program, KILN_SLOT_EVENT_OUT, kOut[2]);
    g_active = g_slot_accept >= 0 && g_slot_craft >= 0 && g_slot_loot >= 0;
    KG_I("program kiln_gameplay accepted (event-out slots %d %d %d, program time %s)", g_slot_accept, g_slot_craft,
         g_slot_loot, g_has_time ? "yes" : "no");
}

uint16_t program_pid() { return g_pid.load(std::memory_order_relaxed); }

bool program_active() {
    if (!g_active || !g_world_api) return false;
    KilnProgramInfo info{};
    info.size = sizeof info;
    return g_world_api->program_info(g_program, &info) == KILN_OK && info.state == KILN_PROGRAM_ACTIVE;
}

KilnResult inject(const KilnGameplayInject* r) {
    if (!r || r->size < sizeof(KilnGameplayInject)) return KILN_ERR_INVALID_ARGUMENT;
    if (r->kind < KILN_GAMEPLAY_INJECT_CRAFT || r->kind > KILN_GAMEPLAY_INJECT_LOOT) return KILN_ERR_INVALID_ARGUMENT;
    if (!r->target) return KILN_ERR_INVALID_ARGUMENT;
    if (!program_active()) return KILN_ERR_UNAVAILABLE;
    const auto* layout = events::injection(events::current, r->kind);
    if (!layout || !layout->emit_ok()) {
        KG_W("inject kind %u refused: %s", r->kind, layout && !layout->ok() ? layout->why : "the event timestamp is not reflected");
        return KILN_ERR_UNAVAILABLE;
    }
    std::lock_guard lock(g_mu);
    if (g_queue.size() >= 256) return KILN_ERR_BUFFER_TOO_SMALL;
    g_queue.push_back(*r);
    return KILN_OK;
}

KilnResult component_change(KilnOwner owner, KilnEntity e, uint32_t hash, const void* data, uint32_t size, uint32_t op) {
    if (!e || !hash) return KILN_ERR_INVALID_ARGUMENT;
    if (op != KILN_GAMEPLAY_COMPONENT_ADD && op != KILN_GAMEPLAY_COMPONENT_REMOVE) return KILN_ERR_INVALID_ARGUMENT;
    if (op == KILN_GAMEPLAY_COMPONENT_ADD && (!data || size == 0 || size > 256)) return KILN_ERR_INVALID_ARGUMENT;
    if (std::find(std::begin(kOfferComponents), std::end(kOfferComponents), hash) == std::end(kOfferComponents))
        return KILN_ERR_INVALID_ARGUMENT;
    // These four parts belong to Kiln.Blocks. A mod's offer may never create storage that the save does not know about.
    const bool furniture = permanent(hash) || hash == 0xB5E29B48u;
    if ((furniture && owner != 0) || (op == KILN_GAMEPLAY_COMPONENT_REMOVE && permanent(hash))) return KILN_ERR_INVALID_ARGUMENT;
    if (op == KILN_GAMEPLAY_COMPONENT_ADD) {
        // the engine copies the component's full size from `data`: a shorter or longer payload is a caller bug
        const uint32_t want = reflected_size(hash);
        if (furniture && !want) return KILN_ERR_UNAVAILABLE;
        if (want && size != want) {
            static std::atomic<bool> warned{false};
            if (!warned.exchange(true))
                KG_W("component_change: component 0x%08x is %u bytes on this build, the payload has %u; refused", hash, want, size);
            return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    if (!program_active()) return KILN_ERR_UNAVAILABLE;
    if (!g_world_api->exists(e)) return KILN_ERR_NOT_FOUND;
    uint32_t sz = 0;
    if (g_player_input && g_world_api->component(e, g_player_input, &sz)) return KILN_ERR_INVALID_ARGUMENT;
    const bool has = g_world_api->component(e, hash, &sz) != nullptr;
    const uint64_t key = (static_cast<uint64_t>(e) << 32) | hash;
    Change ch{e, hash, op, owner, {}};
    if (op == KILN_GAMEPLAY_COMPONENT_ADD) ch.data.assign(static_cast<const uint8_t*>(data), static_cast<const uint8_t*>(data) + size);
    std::lock_guard lock(g_mu);
    if (g_changes.size() >= 256) return KILN_ERR_BUFFER_TOO_SMALL;
    const auto owned = g_owned.find(key);
    if (owned != g_owned.end() && owned->second.pending) {
        if (op == KILN_GAMEPLAY_COMPONENT_ADD) return KILN_ERR_INVALID_ARGUMENT;
        return owned->second.owner == owner ? KILN_ERR_BUFFER_TOO_SMALL : KILN_ERR_NOT_FOUND;
    }
    if (op == KILN_GAMEPLAY_COMPONENT_ADD) {
        // Already there (the game's, or another owner's): the engine would keep the old data, and the caller must not
        // gain the right to remove it. Absent: any record left for it is stale (the entity id was reused).
        if (has) return KILN_ERR_INVALID_ARGUMENT;
        if (g_owned.size() >= g_prune_at && !g_owned.count(key)) {
            for (auto it = g_owned.begin(); it != g_owned.end();) {  // prune records whose component is gone
                uint32_t s2 = 0;
                const auto ent = static_cast<KilnEntity>(it->first >> 32);
                it = it->second.pending || g_world_api->component(ent, static_cast<uint32_t>(it->first), &s2)
                         ? std::next(it) : g_owned.erase(it);
            }
            // A world full of live prompts must not scan every one again on every add and every retry.
            g_prune_at = std::max(kFirstPrune, g_owned.size() + g_owned.size() / 2);
        }
        g_owned[key] = {owner, true};
    } else {
        const auto it = g_owned.find(key);
        if (it == g_owned.end() || it->second.owner != owner) return KILN_ERR_NOT_FOUND;  // not added by this owner
        it->second.pending = true;
    }
    g_changes.push_back(std::move(ch));
    return KILN_OK;
}

void program_world_reset() {
    std::lock_guard lock(g_mu);
    g_queue.clear();
    g_changes.clear();
    g_owned.clear();
    g_prune_at = kFirstPrune;
}

}  // namespace kg
