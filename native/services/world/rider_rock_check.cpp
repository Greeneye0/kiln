// SPDX-License-Identifier: MIT
// gate: functions (world.insideVoxelCollision before, cancels; world.currentEntityId call)
#include "rider_rock_check.h"

#include "../decisions/world_gate.h"
#include "game_functions/world.g.h"

namespace kw::rock_check {
namespace {

namespace gf = kiln::gate::functions;

// Written by arm() on the server tick, before the hook that reads it exists.
Config g_config;
KilnOwner g_owner = 0;
kiln::decisions::WorldGate g_gate;
bool g_armed = false;
gf::Subscription g_before;

// Once armed this runs for every player who counts as falling, in every step.
void before(gf::world::insideVoxelCollision::BeforeEvent& event) {
    if (!g_gate.owns(event.programContext, g_config.server_world->load(std::memory_order_acquire))) return;
    uint32_t player = 0;
    if (gf::world::currentEntityId::call(g_owner, event.programContext, &player).ok() && g_config.in_care(player))
        event.cancel(false);
}

}  // namespace

void arm(KilnOwner owner, const Config& config, Missing missing) {
    if (g_armed) return;
    g_armed = true;
    g_owner = owner;
    g_config = config;
    g_gate.set_layout(config.world_storage, config.storage_kind);
    if (config.server_world && config.in_care && g_gate.layout_known() && gf::world::currentEntityId::is_resolved())
        g_before = gf::world::insideVoxelCollision::before(owner, &before);
    if (!g_before)
        missing("the game's emergency teleport can still take a rider whose head is in rock: its check cannot be hooked on "
                "this game build (world.rider_rock_check)");
}

bool holds() { return static_cast<bool>(g_before); }

void disarm() {
    g_before.reset();
    g_armed = false;
}

}  // namespace kw::rock_check
