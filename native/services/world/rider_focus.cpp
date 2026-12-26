// SPDX-License-Identifier: MIT
// gate: binder worldState (before the game lists its observers, a seated player's PlayerFocus.position is set to their CurrentTransform position; nothing else is written)
// rider_focus_core.h against the game. A file of its own in kiln.world, which knows who sits (rider_pairs.h); not part of
// area.cpp, whose hook on the same function is there only while a mod keeps an area loaded.
//
// world/ObserverList runs on the server after the step's programs and before the relevance that reads PlayerFocus, so
// nothing overwrites the value before it counts. It is hooked at the first rider of the process, or at the server's start
// when a mod boards riders (rider_hooks_wanted); a step without one is one atomic read (pairs::any). The component fields
// come from the running build's reflection (kiln.types, by name).
#include <atomic>
#include <cstdint>

#include "game_functions/world.g.h"
#include "kiln_game_enum.hpp"
#include "rider_focus.h"
#include "rider_focus_core.h"
#include "rider_pairs.h"
#include "world_internal.h"

namespace kw {
bool rider_hooks_wanted();  // rider_recovery.cpp: a mod boards riders and one could be admitted
namespace {

namespace gf = kiln::gate::functions;
using rider_focus::Part;
using rider_focus::View;

// Written on the tick thread before the hook that reads them exists.
rider_focus::Layout g_layout;
uint32_t g_hashes[rider_focus::kParts];
bool g_hooked = false;  // tick thread: tried once
std::atomic<bool> g_off{false};
// The game thread that lists observers: whether the last step moved a focus, and the lines said about it.
bool g_moving = false;
uint32_t g_said = 0;
constexpr uint32_t kLines = 10;

struct Call {
    uintptr_t world;
    uint32_t moved;
};

void body(void* context) {
    auto& call = *static_cast<Call*>(context);
    call.moved = rider_focus::follow(g_layout, [&](uint32_t player, Part part) {
        Slice s{};
        if (!gf::world::getComponent::call(g_owner, &s, reinterpret_cast<void*>(call.world),
                                           g_hashes[static_cast<uint32_t>(part)], player).ok() || !s.ptr)
            return View{};
        return View{const_cast<uint8_t*>(static_cast<const uint8_t*>(s.ptr)), s.size};
    });
}

void on_observers(gf::world::observerList::BeforeEvent& event) {
    if (!pairs::any() || g_off.load(std::memory_order_relaxed)) return;
    const uintptr_t world = g_world.load(std::memory_order_acquire);
    // only the server world's list: a player's entity id means something else in any other world
    if (!world || reinterpret_cast<uintptr_t>(event.storage) != storage_of(world)) return;
    Call call{world, 0};
    unsigned long code = 0;
    if (!seh_call(&body, &call, &code)) {
        if (!g_off.exchange(true))
            KW_E("rider focus: faulted (exception 0x%08lx); a teleported rider can fall out of their own game's "
                 "prediction until the server restarts", code);
        return;
    }
    // One line each time it starts, not one a step (a teleport of a rider or their mount), and only the first few of a
    // run: a mount near the line's speed would cross it again and again.
    if (call.moved && !g_moving && g_said < kLines) {
        ++g_said;
        KW_I("rider focus: a seated player's focus was far from their body and was put back on it%s",
             g_said == kLines ? " (the last line about it until the game restarts)" : "");
    }
    g_moving = call.moved != 0;
}

void KILN_CALL pre(const KilnTickInfo*, void*) {
    if (g_hooked || !(pairs::any() || rider_hooks_wanted())) return;
    g_hooked = true;
    gf::Subscription hook = gf::world::observerList::before(g_owner, &on_observers, 0, 0, "kiln.world rider focus");
    if (hook)
        hook.detach();  // for the life of the process
    else
        KW_W("rider focus: world/ObserverList could not be hooked (%d); a teleported rider can fall out of their own "
             "game's prediction", static_cast<int>(hook.status()));
}

// Every field by name from the running build's reflection, with the size Kiln reads or writes.
bool read_layout(const KilnTypesApi* types) {
    using kiln::game_enum::field;
    uint64_t focus = 0, transform = 0, position = 0, spark = 0, client = 0, mask = 0;
    uint32_t focus_size = 0, transform_size = 0, position_size = 0, spark_size = 0, client_size = 0, mask_size = 0;
    // kiln-game-value: kiln.types keen::ecs::PlayerFocus.position, keen::ecs::CurrentTransform.transform, keen::WorldTransform.position, keen::ecs::PlayerState.buildingSparkEntityId, keen::ecs::PlayerInput.fromClient, keen::ecs::ClientPlayerInputData.mask: the reflected sizes must be what Kiln reads (positions of three int64, a u32 id, a 16-bit mask)
    if (!field(types, "keen::ecs::PlayerFocus", "position", &focus, &focus_size) || focus_size != rider_focus::kPosition ||
        !field(types, "keen::ecs::CurrentTransform", "transform", &transform, &transform_size) ||
        !field(types, "keen::WorldTransform", "position", &position, &position_size) ||
        position_size != rider_focus::kPosition ||
        !field(types, "keen::ecs::PlayerState", "buildingSparkEntityId", &spark, &spark_size) ||
        spark_size != sizeof(uint32_t) ||
        !field(types, "keen::ecs::PlayerInput", "fromClient", &client, &client_size) ||
        !field(types, "keen::ecs::ClientPlayerInputData", "mask", &mask, &mask_size) || mask_size != sizeof(uint16_t))
        return false;
    g_layout.focus = static_cast<int64_t>(focus);
    g_layout.body = static_cast<int64_t>(transform + position);
    g_layout.spark = static_cast<int64_t>(spark);
    g_layout.mask = static_cast<int64_t>(client + mask);
    g_layout.free_cam = static_cast<uint16_t>(
        kiln::game_enum::bit(types, "keen::ecs::ClientPlayerFlags", "IsInFreeCam", 16));
    return rider_focus::complete(g_layout);
}

}  // namespace

void rider_focus_ready() {
    g_hashes[static_cast<uint32_t>(Part::Attachment)] = component_hash("EntityAttachment");
    g_hashes[static_cast<uint32_t>(Part::SlotAttachment)] = component_hash("ServerSlotAttachment");
    g_hashes[static_cast<uint32_t>(Part::Focus)] = component_hash("PlayerFocus");
    g_hashes[static_cast<uint32_t>(Part::Body)] = component_hash("CurrentTransform");
    g_hashes[static_cast<uint32_t>(Part::State)] = component_hash("PlayerState");
    g_hashes[static_cast<uint32_t>(Part::Input)] = component_hash("PlayerInput");
    const char* why = nullptr;
    const KilnTypesApi* types = kiln::game_enum::types(g_api);
    if (!gf::world::observerList::is_resolved() || !gf::world::getComponent::is_resolved() || L.world_storage < 0)
        why = "world/ObserverList, the component read or the world's storage did not resolve";
    else if (!types)
        why = "kiln.types (the game's reflection) is not loaded";
    else if (!read_layout(types))
        why = "the focus, transform, building spark or client flag fields are not what kiln.types reflects";
    KilnHandle subscription = 0;
    if (!why && g_api->subscribe_tick(g_owner, KILN_TICK_PRE, &pre, nullptr, &subscription) != KILN_OK)
        why = "no tick subscription";
    if (why)
        KW_W("rider focus: off on this game build (%s); a teleported rider can fall out of their own game's prediction",
             why);
}

}  // namespace kw
