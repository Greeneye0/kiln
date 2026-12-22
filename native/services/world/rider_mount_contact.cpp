// SPDX-License-Identifier: MIT
// gate: taps (rules.resolveActorCollider before/after; world.riderContact secondEntity, sweepHits and pushLookup)
#include "rider_mount_contact.h"

#include <algorithm>
#include <cmath>
#include <cstring>
#include <limits>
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
using PushTap = gf::world::riderContact::tap_pushLookup;

constexpr const char* kIds = "world.rider_mount_ids";
constexpr const char* kSweep = "world.rider_mount_sweep";
constexpr const char* kPush = "world.rider_mount_push";
constexpr uint64_t kFlying = uint64_t{1} << 39;  // actor state flag 39
// Behind every hook that hands the step other arguments: kiln.visuals gives a body a mod resized its own config there.
constexpr int32_t kLast = -1000;
// Kiln's own bound on a hit count before it walks the list; a sweep near one body meets a handful of things.
constexpr uint64_t kMostHits = 4096;

// Written by arm() on the server tick, before the hooks that read it exist.
Config g_config;
KilnOwner g_owner = 0;
kiln::decisions::WorldGate g_gate;
bool g_armed = false;
gf::Subscription g_before, g_after, g_second, g_hits, g_push;

// The movement step this thread is inside, when it is a ridden creature's that leaves somebody out.
struct Step {
    const void* slots = nullptr;
    std::span<const pairs::Pair> riders;
    float below = 0;  // not flying: the height under which a seat is low
    bool flying = false;
};
thread_local Step t_step;

// Whose collision this step leaves out: in flight every rider, on the ground and in a jump those on a low seat.
bool left_out(const pairs::Pair& pair) { return t_step.flying || pair.seat < t_step.below; }

bool flying(const void* slots) {
    const uint8_t* actor = nullptr;  // the step's first slot: the body's Actor
    std::memcpy(&actor, slots, sizeof actor);
    if (!actor) return false;
    uint64_t flags = 0;
    std::memcpy(&flags, actor + g_config.actor_state, sizeof flags);
    return (flags & kFlying) != 0;
}

// On the ground and in a jump: seats lower than this count as low. 0.1 m above the top of the collision shape, the
// flattened ball the step moves: with a rider in it, the mount is pushed into the ground. Read from the config this
// step got, {Locomotion*, MovementColliderConfig*}. No seat is low when it cannot be read.
float low_line(const void* arg5) {
    constexpr float none = -std::numeric_limits<float>::infinity();
    if (!arg5 || g_config.shape_height < 0 || g_config.shape_step < 0) return none;
    const auto* config = static_cast<const uint8_t*>(static_cast<const void* const*>(arg5)[1]);
    if (!config) return none;
    float height = 0, step = 0;
    std::memcpy(&height, config + g_config.shape_height, sizeof height);
    std::memcpy(&step, config + g_config.shape_step, sizeof step);
    if (!std::isfinite(height) || !std::isfinite(step) || height <= 0 || step < 0) return none;
    // kiln-game-value: kept: 0.25 is fixed in the movement shape's code (read for 1.0 flight, lane B, on 27410843:
    // docs/re/rider-mount-contact.md), no member or build value holds it; 0.1 m is Kiln's own margin
    return std::max(height, step + 0.25f) + 0.1f;
}

// Runs for every creature's step once armed: without a rider it is the one read in any().
void before(gf::rules::resolveActorCollider::BeforeEvent& event) {
    t_step.slots = nullptr;  // a step whose return Kiln never saw leaves nothing for this one
    if (!pairs::any() || !event.writeSlots ||
        !g_gate.owns(event.ctx, g_config.server_world->load(std::memory_order_acquire))) return;
    uint32_t own = 0;
    if (!gf::world::currentEntityId::call(g_owner, event.ctx, &own).ok()) return;
    const auto riders = pairs::riders_of(own);
    if (riders.empty()) return;
    // In flight every rider is left out, also one whose seat's height is not known.
    t_step = {event.writeSlots, riders, 0, flying(event.writeSlots)};
    if (t_step.flying) return;
    t_step.below = low_line(event.arg5);
    if (std::none_of(riders.begin(), riders.end(), left_out)) t_step = {};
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

// The push away from a falling player, which a seated rider counts as, has looked up one creature near the player. The
// mount this player sits on answers as one that is gone; the game then skips it.
void push_lookup(PushTap::ModifyEvent& event) {
    if (!pairs::any() || !event.creature || !event.frameBase ||
        !g_gate.owns(event.programContext, g_config.server_world->load(std::memory_order_acquire))) return;
    const uint8_t* finds = nullptr;  // the creatures the rule found, the entity id first in each
    std::memcpy(&finds, static_cast<const uint8_t*>(event.frameBase) + g_config.push_found, sizeof finds);
    if (!finds) return;
    uint32_t creature = 0, player = 0;
    std::memcpy(&creature, finds + event.found, sizeof creature);
    const auto riders = pairs::riders_of(creature);
    if (riders.empty() || !gf::world::currentEntityId::call(g_owner, event.programContext, &player).ok()) return;
    if (std::any_of(riders.begin(), riders.end(), [player](const pairs::Pair& pair) { return pair.rider == player; }))
        event.creature = nullptr;
}

bool server_known() { return g_config.server_world && g_gate.layout_known(); }

// The two places of the mount's movement step. They work only inside a step whose entry and return Kiln saw.
void arm_collision(KilnOwner owner, Missing missing) {
    if (server_known() && g_config.actor_state >= 0) {
        g_before = gf::rules::resolveActorCollider::before(owner, &before, kLast);
        g_after = gf::rules::resolveActorCollider::after(owner, &after);
    }
    if (!g_before || !g_after) {
        g_before.reset();
        g_after.reset();
        constexpr const char* rows[]{kIds, kSweep};
        missing({rows, 2}, "a flying mount still collides with its rider: the movement step cannot be hooked on this game build");
        return;
    }
    g_second = SecondTap::modify(owner, &second_entity);
    if (!g_second)
        missing({&kIds, 1}, "flying mounts and their riders: the second id half is unavailable on this game build "
                            "(world.rider_mount_ids)");
    if (g_config.hit_count >= static_cast<int64_t>(sizeof(void*)) && g_config.hit_entity >= 0 &&
        g_config.hit_stride >= g_config.hit_entity + static_cast<int64_t>(sizeof(uint32_t)))
        g_hits = HitsTap::observe(owner, &sweep_hits);
    if (!g_hits)
        missing({&kSweep, 1}, "flying mounts and their riders: the sweep half is unavailable on this game build "
                              "(world.rider_mount_sweep)");
    if (!g_second && !g_hits) {
        g_before.reset();
        g_after.reset();
    }
}

}  // namespace

void arm(KilnOwner owner, const Config& config, Missing missing) {
    if (g_armed) return;
    g_armed = true;
    g_owner = owner;
    g_config = config;
    g_gate.set_layout(config.world_storage, config.storage_kind);
    if (server_known() && config.push_found >= 0) g_push = PushTap::modify(owner, &push_lookup);
    if (!g_push)
        missing({&kPush, 1}, "a ridden creature is still pushed away from its own rider on this game build "
                             "(world.rider_mount_push)");
    arm_collision(owner, missing);
}

void disarm() {
    g_second.reset();
    g_hits.reset();
    g_before.reset();
    g_after.reset();
    g_push.reset();
    g_armed = false;
}

}  // namespace kw::mount_contact
