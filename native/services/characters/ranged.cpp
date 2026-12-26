// SPDX-License-Identifier: MIT
// gate: binder playerState (read-only hand and ranged phase of the client world's roster)
// docs/re/player-state.md "Ranged weapons on a viewing client". No server world, even on a host.
#include <windows.h>
#include <atomic>
#include <cstring>
#include <mutex>
#include <string_view>

#include "client_players_core.h"
#include "game_functions/core.g.h"
#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "ranged.h"
#include "services/kiln_caps.h"

namespace ranged {
namespace {
namespace gf = kiln::gate::functions;
constexpr auto slots = client_players::kSlots;
constexpr auto capability = "characters.ranged";
KilnStr str(std::string_view s) { return {s.data(), s.size()}; }

const KilnApi* api = nullptr;
KilnOwner owner = 0;
const KilnCapsApi* caps = nullptr;
std::atomic<KilnRangedFrame> dispatch{nullptr};
std::mutex subscription;
KilnHandle tick = 0, world_stop = 0, between = 0;
bool available = false;
bool registered = false;
bool watching() { return dispatch.load(std::memory_order_acquire) != nullptr; }

struct Layout {
    uint32_t ranged{}, sets{}, selection{}, inventory{}, teleport{};
    uint64_t weapon_size{}, state{}, type{}, item{}, primary{}, action{}, bars{}, index{}, stride{}, stacks{}, id{}, count{}, counter{};
    uint64_t roster_stride{}, account{}, local{}, storage{};
    int64_t bow{}, staff{}, wand{};
} layout;

bool resolve(const KilnTypesApi* types, Layout& l) {
    namespace names = kiln::game_enum;
    const auto constant = [](const char* name, uint64_t& v) {
        int64_t n = -1;
        if (api->constant(str(name), &n) != KILN_OK || n < 0) return false;
        v = static_cast<uint64_t>(n);
        return true;
    };
    const auto component = [types](const char* type, uint32_t& hash) {
        KilnTypeInfo i{};
        i.size = sizeof i;
        const auto* t = types->type_by_name(str(type));
        if (!t || types->type_info(t, &i) != KILN_OK || i.kind != KILN_TYPE_STRUCT || !i.hash) return false;
        hash = i.hash;
        return true;
    };
    const auto field = [types](const char* type, const char* name, uint32_t size, uint64_t& at) {
        uint32_t width = 0;
        return size && names::field(types, type, name, &at, &width) && width == size &&
               at + width <= names::type_size(types, type);
    };
    if (!types || !types->type_field) return false;
    uint64_t roster_bytes = 0;
    if (!constant("players/roster.stride", l.roster_stride) || !constant("players/roster.bytes", roster_bytes) ||
        !constant("players/roster.account", l.account) || l.roster_stride * slots != roster_bytes ||
        l.account + sizeof(uint64_t) > l.roster_stride || !constant("client.local_player.entity", l.local) ||
        !constant("world.storage", l.storage)) return false;
    constexpr auto weapon = "keen::ecs::NetworkRangedWeapon";
    constexpr auto sel = "keen::ecs::SlotSelection";
    constexpr auto anim = "keen::ecs::EquipmentAnimationSets";
    constexpr auto inv = "keen::ecs::Inventory";
    constexpr auto travel = "keen::ecs::TeleportCount";
    uint64_t hash = 0;
    if (!constant("client/nrw.hash", hash) || !component(weapon, l.ranged) || l.ranged != hash ||
        !constant("client/nrw.size", l.weapon_size) || names::type_size(types, weapon) != l.weapon_size ||
        !constant("client/nrw.state", l.state) || !constant("client/nrw.type", l.type) || !constant("client/nrw.item", l.item) ||
        l.state >= l.weapon_size || l.type >= l.weapon_size || l.item + sizeof(uint32_t) > l.weapon_size) return false;
    int64_t n = 0;
    for (auto name : {"Holster", "Aim", "AimAndCharge", "Fire", "FireEaseOut"})
        if (names::value(types, "keen::ranged_weapon::State", name) != n++) return false;
    n = 0;
    for (auto name : {"Bow", "Staff", "Wand"})
        if (names::value(types, "keen::ranged_weapon::WeaponType", name) != n++) return false;

    l.bow = names::value(types, "keen::PrimaryAnimationSet", "Bow");
    l.staff = names::value(types, "keen::PrimaryAnimationSet", "Staff");
    l.wand = names::value(types, "keen::PrimaryAnimationSet", "Wand");
    uint64_t item = 0, data = 0, index = 0;
    l.stride = names::type_size(types, "keen::ItemStack");
    if (l.bow < 0 || l.staff < 0 || l.wand < 0 ||
        !component(anim, l.sets) || !field(anim, "primaryAnimationSet", 1, l.primary) ||
        !component(sel, l.selection) || !field(sel, "actionItem", names::type_size(types, "keen::ItemInstanceInfo"), l.action) ||
        !field("keen::ItemInstanceInfo", "itemId", 4, item) || !field(sel, "actionbarEntityIds", 2 * sizeof(uint32_t), l.bars) ||
        !field(sel, "actionbarSlotSelection", names::type_size(types, "keen::ActionbarSlotSelection"), l.index) ||
        !field("keen::ActionbarSlotSelection", "index", 1, index) ||
        !component(inv, l.inventory) || !field(inv, "slots", static_cast<uint32_t>(8 * l.stride), l.stacks) ||
        !field("keen::ItemStack", "id", 4, l.id) || !field("keen::ItemStack", "data", names::type_size(types, "keen::ItemData"), data) ||
        !field("keen::ItemData", "count", 4, l.count) ||
        !component(travel, l.teleport) || !field(travel, "counter", 1, l.counter)) return false;
    l.action += item;
    l.index += index;
    l.count += data;
    return true;
}

bool copy(void* to, const void* from, size_t size) {
    if (!from) return false;
    __try {
        std::memcpy(to, from, size);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
struct Slice {
    const uint8_t* p{};
    uint64_t size{};
    template<class T> bool get(uint64_t offset, T& out) const {
        return p && offset <= size && sizeof out <= size - offset && copy(&out, p + offset, sizeof out);
    }
};
struct Game {
    Slice component(uintptr_t world, uint32_t hash, uint32_t entity) {
        Slice s{};
        if (!gf::world::getComponent::call(owner, &s, reinterpret_cast<void*>(world), hash, entity).ok()) return {};
        return s;
    }
};

// Prediction has already finished replaying this frame. Require a live client copy even for the local character.
// Never combine a predicted phase with the hand from an older server update.
template<class Source>
void observe(Source& source, const Layout& l, uintptr_t client, uintptr_t prediction, KilnRangedRow& row) {
    const auto entity = row.entity;
    auto weapon = source.component(client, l.ranged, entity);
    if (!weapon.p || weapon.size != l.weapon_size) return;
    uint8_t travel = 0;
    if (!source.component(client, l.teleport, entity).get(l.counter, travel)) return;
    row.travel = travel;
    uintptr_t world = client;
    if (prediction) {
        const auto ahead = source.component(prediction, l.ranged, entity);
        if (ahead.p) {
            if (ahead.size != l.weapon_size) return;
            world = prediction;
            weapon = ahead;
        }
    }
    uint8_t step = 0;
    if (!weapon.get(l.state, step) || step > 4) return;
    if (step) {
        uint8_t type = 0;
        if (!weapon.get(l.type, type) || type > 2 || !weapon.get(l.item, row.item) || !row.item) return;
        row.kind = type + 1u;
    } else {
        // The trigger can be stale at Holster. Take the primary set of the actual visual and its MainHand item.
        uint8_t set = 0;
        if (!source.component(world, l.sets, entity).get(l.primary, set)) return;
        row.kind = set == l.bow ? 1u : set == l.staff ? 2u : set == l.wand ? 3u : 0u;
        if (row.kind) {
            const auto sel = source.component(world, l.selection, entity);
            if (!sel.get(l.action, row.item)) return;
            if (!row.item) {
                uint8_t index = 0;
                uint32_t page = 0, count = 0;
                if (!sel.get(l.index, index) || index >= 16 || !sel.get(l.bars + (index >> 3) * sizeof page, page) || !page) return;
                const auto inv = source.component(world, l.inventory, page);
                const auto at = l.stacks + (index & 7u) * l.stride;
                if (!inv.get(at + l.count, count) || !count || !inv.get(at + l.id, row.item) || !row.item) return;
            }
        }
    }
    row.step = step + 1u;
}

KilnResult KILN_CALL read(uint32_t entity, KilnRangedRow* rows, uint32_t capacity, uint32_t* count, uint32_t* session) {
    if (!rows || !count || !session || capacity < (entity ? 1u : slots)) return KILN_ERR_INVALID_ARGUMENT;
    *count = *session = 0;
    if (!available) return KILN_ERR_UNAVAILABLE;
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (api->session(&info) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    const auto client = info.worlds[KILN_WORLD_CLIENT];
    if (!client) return KILN_ERR_NOT_FOUND;
    *session = info.sessions[KILN_WORLD_CLIENT];
    if (!api->on_world_thread(KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
    const auto roster = api->singleton(client, str("BasicPlayerInfos"));
    const auto local_data = api->singleton(client, str("LocalPlayerData"));
    uint32_t local = 0;
    if (!roster || !local_data || !copy(&local, reinterpret_cast<const void*>(local_data + layout.local), sizeof local))
        return KILN_ERR_NOT_FOUND;
    Game game;
    for (uint32_t slot = 0; slot < slots; ++slot) {
        KilnRangedRow row{};
        row.slot = slot;
        const auto player = roster + slot * layout.roster_stride;
        if (!copy(&row.entity, reinterpret_cast<const void*>(player), sizeof row.entity) || !row.entity ||
            (entity && entity != row.entity) ||
            !copy(&row.account, reinterpret_cast<const void*>(player + layout.account), sizeof row.account)) continue;
        observe(game, layout, client, row.entity == local ? info.worlds[KILN_WORLD_PREDICTION] : 0, row);
        if (row.step) rows[(*count)++] = row;
        if (entity) break;
    }
    return KILN_OK;
}

void report(uint32_t reason, const char* why) {
    if (caps) caps->report(owner, str(capability), reason ? KILN_CAP_UNAVAILABLE : KILN_CAP_AVAILABLE, reason, str(why));
}
void KILN_CALL pre(const KilnTickInfo*, void*) {
    if (auto fn = dispatch.load(std::memory_order_acquire)) fn(0);
}
void KILN_CALL world_event(const KilnWorldEvent* e, void*) {
    if (e->kind == KILN_WORLD_CLIENT && e->event == KILN_WORLD_STOPPING)
        if (auto fn = dispatch.load(std::memory_order_acquire)) fn(1);
}
// The ordinary client Pre skips SimSteps between clock ticks. Only those frames need this link.
void between_ticks(gf::core::simStep::BeforeEvent& ev) {
    if ((ev.ticked & 0xff) || !watching() || !api->on_world_thread(KILN_WORLD_CLIENT)) return;
    const auto client = api->world(KILN_WORLD_CLIENT);
    if (client && reinterpret_cast<uintptr_t>(ev.storage) == client + layout.storage) pre(nullptr, nullptr);
}
void detach() {
    dispatch.store(nullptr, std::memory_order_release);
    if (between) gf::bound()->unsubscribe(between);
    if (world_stop) api->unsubscribe(world_stop);
    if (tick) api->unsubscribe(tick);
    between = world_stop = tick = 0;
}
bool attach() {
    if (api->subscribe_world_tick(owner, KILN_WORLD_CLIENT, KILN_TICK_PRE, &pre, nullptr, &tick) != KILN_OK ||
        api->subscribe_world(owner, &world_event, nullptr, &world_stop) != KILN_OK) return false;
    auto sub = gf::core::simStep::before<between_ticks>(owner, 0, 0, "characters/ranged");
    if (!sub) return false;
    between = sub.release();
    return true;
}
KilnResult KILN_CALL watch(KilnRangedFrame frame) {
    if (!available) return KILN_ERR_UNAVAILABLE;
    const std::lock_guard lock(subscription);
    if (!frame) {
        detach();
        return KILN_OK;
    }
    if (!watching() && !attach()) {
        detach();
        report(KILN_CAP_REASON_FAULTED, "The game client's frames could not be followed.");
        return KILN_ERR_UNAVAILABLE;
    }
    dispatch.store(frame, std::memory_order_release);
    return KILN_OK;
}
static_assert(sizeof(KilnRangedRow) == 32 && sizeof(KilnRangedApi) == 24);
const KilnRangedApi table = {{sizeof table, 1}, &read, &watch};
}  // namespace

void initialize(const KilnApi* core, KilnOwner module) {
    api = core;
    owner = module;
    caps = static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (caps && (caps->header.size < offsetof(KilnCapsApi, report) + sizeof(caps->report) || !caps->report)) caps = nullptr;
    if (api->side() != KILN_SIDE_CLIENT) return report(KILN_CAP_REASON_WRONG_SIDE, "Ranged weapons are read on the game client only.");
    registered = api->register_service(owner, str(KILN_RANGED_SERVICE), &table) == KILN_OK;
    if (!registered)
        return report(KILN_CAP_REASON_SERVICE_MISSING, "The client ranged weapon reader could not start.");
}
void KILN_CALL ready(void*) {
    if (!registered) return;
    if (!gf::bound()) gf::bind_from(api);
    if (!api->feature(str("characters.client_players")) || !api->feature(str("client.local_player")) || !api->feature(str("tick")) ||
        !api->feature(str("singletons")) || !api->feature(str("world.lifecycle")) ||
        !gf::world::getComponent::is_resolved() || !gf::core::simStep::is_resolved() ||
        !resolve(kiln::game_enum::types(api), layout))
        return report(KILN_CAP_REASON_SYMBOL_MISSING, "The client player list or ranged weapon fields are unavailable on this build.");
    available = true;
    report(KILN_CAP_REASON_NONE, "");
}
}  // namespace ranged
