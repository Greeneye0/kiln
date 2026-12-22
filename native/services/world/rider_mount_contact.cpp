// SPDX-License-Identifier: MIT
// gate: taps (rules.resolveActorCollider before/after; world.riderContact secondEntity and sweepHits)
#include "rider_mount_contact.h"

#include <algorithm>
#include <cstring>
#include <span>

#include "../decisions/world_gate.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "rider_pairs.h"

namespace kw::mount_contact {
namespace {

namespace gf = kiln::gate::functions;
using SecondTap = gf::world::riderContact::tap_secondEntity;
using HitsTap = gf::world::riderContact::tap_sweepHits;

constexpr uint64_t kFlying = uint64_t{1} << 39;  // actor state flag 39
// Kiln's own bound on a hit count before it walks the list; a sweep near one body meets a handful of things.
constexpr uint64_t kMostHits = 4096;

// Written by arm() on the server tick, before the hooks that read it exist.
Config g_config;
KilnOwner g_owner = 0;
kiln::decisions::WorldGate g_gate;
bool g_armed = false;
gf::Subscription g_before, g_after, g_second, g_hits;

// The movement step this thread is inside, when it is a ridden creature's that leaves somebody out.
struct Step {
    const void* slots = nullptr;
    std::span<const pairs::Pair> riders;
    bool flying = false;
};
thread_local Step t_step;

// Whose collision this step leaves out: in flight every rider, on the ground and in a jump those on a low seat.
bool left_out(const pairs::Pair& pair) { return t_step.flying || pair.low; }

bool flying(const void* slots) {
    const uint8_t* actor = nullptr;  // the step's first slot: the body's Actor
    std::memcpy(&actor, slots, sizeof actor);
    if (!actor) return false;
    uint64_t flags = 0;
    std::memcpy(&flags, actor + g_config.actor_state, sizeof flags);
    return (flags & kFlying) != 0;
}

// Runs for every creature's step once armed: without a rider it is the one read in any().
void before(gf::rules::resolveActorCollider::BeforeEvent& event) {
    if (!pairs::any() || !event.writeSlots ||
        !g_gate.owns(event.ctx, g_config.server_world->load(std::memory_order_acquire))) return;
    uint32_t own = 0;
    if (!gf::world::currentEntityId::call(g_owner, event.ctx, &own).ok()) return;
    const auto riders = pairs::riders_of(own);
    if (riders.empty()) return;
    const bool in_flight = flying(event.writeSlots);
    if (!in_flight && std::none_of(riders.begin(), riders.end(), [](const pairs::Pair& pair) { return pair.low; })) return;
    t_step = {event.writeSlots, riders, in_flight};
}

void after(const gf::rules::resolveActorCollider::AfterEvent& event) {
    if (t_step.slots == event.writeSlots) t_step = {};
}

// The second id of the step's queries: empty for a mount, so a rider it leaves out goes in.
void second_entity(SecondTap::ModifyEvent& event) {
    if (!t_step.slots || event.secondEntity) return;
    const auto rider = std::find_if(t_step.riders.begin(), t_step.riders.end(), left_out);
    if (rider != t_step.riders.end()) event.secondEntity = rider->rider;
}

bool rides_here(uint32_t entity) {
    return std::any_of(t_step.riders.begin(), t_step.riders.end(),
                       [entity](const pairs::Pair& pair) { return pair.rider == entity && left_out(pair); });
}

// The sweep's hit list, before the game walks it: the riders' hits out, the others in their order.
void sweep_hits(const HitsTap::Event& event) {
    if (!t_step.slots || !event.frameBase) return;
    auto* count_at = static_cast<uint8_t*>(event.frameBase) + g_config.hit_count;
    uint8_t* data = nullptr;
    uint64_t count = 0, kept = 0;
    std::memcpy(&data, count_at - sizeof data, sizeof data);
    std::memcpy(&count, count_at, sizeof count);
    if (!data || count > kMostHits) return;
    const auto stride = static_cast<size_t>(g_config.hit_stride);
    for (uint64_t i = 0; i < count; ++i) {
        const uint8_t* hit = data + i * stride;
        uint32_t entity = 0;
        std::memcpy(&entity, hit + g_config.hit_entity, sizeof entity);
        if (rides_here(entity)) continue;
        if (kept != i) std::memcpy(data + kept * stride, hit, stride);
        ++kept;
    }
    if (kept != count) std::memcpy(count_at, &kept, sizeof kept);
}

}  // namespace

void arm(KilnOwner owner, const Config& config, void (*warn)(const char*)) {
    if (g_armed) return;
    g_armed = true;
    g_owner = owner;
    g_config = config;
    g_gate.set_layout(config.world_storage, config.storage_kind);
    if (config.server_world && g_gate.layout_known() && config.actor_state >= 0) {
        g_before = gf::rules::resolveActorCollider::before(owner, &before);
        g_after = gf::rules::resolveActorCollider::after(owner, &after);
    }
    if (!g_before || !g_after) {
        g_before.reset();
        g_after.reset();
        warn("a flying mount still collides with its rider: the movement step cannot be hooked on this game build");
        return;
    }
    g_second = SecondTap::modify(owner, &second_entity);
    if (!g_second)
        warn("flying mounts and their riders: the second id half is unavailable on this game build (world.rider_mount_ids)");
    if (config.hit_count >= static_cast<int64_t>(sizeof(void*)) && config.hit_entity >= 0 &&
        config.hit_stride >= config.hit_entity + static_cast<int64_t>(sizeof(uint32_t)))
        g_hits = HitsTap::observe(owner, &sweep_hits);
    if (!g_hits)
        warn("flying mounts and their riders: the sweep half is unavailable on this game build (world.rider_mount_sweep)");
    if (!g_second && !g_hits) {
        g_before.reset();
        g_after.reset();
    }
}

void disarm() {
    g_second.reset();
    g_hits.reset();
    g_before.reset();
    g_after.reset();
    g_armed = false;
}

}  // namespace kw::mount_contact
