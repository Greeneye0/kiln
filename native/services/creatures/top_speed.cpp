// SPDX-License-Identifier: MIT
// gate: binder creatureState (a creature's top speed, written by its owner's layer, held over the game's jump)
// A top speed (KILN_CF_TOP_SPEED) is kept in a jump. On the ground the game moves a body by its Movement speeds, which
// layers.cpp writes; in a jump it doesn't, and takes most of a run away. The tick remembers how fast a body with a top
// speed went over the ground and whether it is in a jump since. Kiln's stage right after locomotion_execution, the game's
// last write of Velocity before the step moves the body, stretches the speed over the ground back to that; the direction
// stays the game's, so the body still steers, and up and down are untouched.
#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <mutex>
#include <string_view>
#include <unordered_map>

#include "internal.h"

namespace kcr {
namespace {

constexpr std::string_view kMover = "locomotion_execution", kVelocity = "Velocity", kVelocityType = "keen::ecs::Velocity";
constexpr std::string_view kActorType = "keen::ecs::Actor", kState = "currentState";
// something else carries the body, or it is no longer up to a jump
constexpr std::string_view kCarriers[] = {"Dead",           "Climbing", "Attached",        "HangGliding",
                                          "AttachedToHook", "Flying",   "FloatingOnWater", "UnderWater"};
constexpr float kStill = 0.1f;  // metres a second: below it a velocity has no direction worth keeping

struct Body {
    float x = 0, z = 0;  // the velocity over the ground when it last stood or ran
    bool jumping = false;
};
struct Hold {
    float speed = 0, cap = 0;  // what it left the ground with (up to the top speed), and the top speed
    float x = 0, z = 0;        // the way it left, for a jump the world stopped
};

const KilnWorldApi* W = nullptr;
// tick thread
std::unordered_map<KilnEntity, Body> g_bodies;
std::vector<TopSpeed> g_tops;
KilnHandle g_wrap = 0;
bool g_refused = false;
int32_t g_list = 0, g_slot = -1;
int64_t g_velocity = -1;  // Velocity.velocity, in the component
uint64_t g_grounded = 0, g_jumping = 0, g_carried = 0;  // bits of Actor.currentState, by the names in the running game
// the stage reads these on worker threads
std::mutex g_mu;
std::unordered_map<KilnEntity, Hold> g_holds;
std::atomic<bool> g_has_holds{false};

KilnStr str(std::string_view s) { return KilnStr{s.data(), s.size()}; }

uint32_t KILN_CALL each(uint64_t* iter, uint32_t, KilnEntity e, void* user) {
    auto* slice = static_cast<KilnGameSlice*>(user);
    Hold hold;
    {
        std::lock_guard lock(g_mu);
        const auto it = g_holds.find(e);
        if (it == g_holds.end()) return 0;
        hold = it->second;
    }
    uint32_t size = 0;
    uint8_t writable = 0;
    auto* p = static_cast<uint8_t*>(W->game_slice_slot(slice, iter, g_list, g_slot, &size, &writable));
    if (!p || !writable || (size && size < static_cast<uint64_t>(g_velocity) + 12)) return 0;
    float v[3];
    std::memcpy(v, p + g_velocity, sizeof v);
    const float over = std::hypot(v[0], v[2]);
    const float want = std::clamp(over, hold.speed, hold.cap);  // at least what it left with, never above the top speed
    if (!std::isfinite(over) || std::abs(want - over) < 0.01f) return 0;
    if (over > kStill) {
        v[0] *= want / over, v[2] *= want / over;
    } else {
        v[0] = hold.x * want, v[2] = hold.z * want;
    }
    const auto rc = W->game_slice_mark(slice, iter, g_list, g_slot);
    if (rc == KILN_OK || rc == KILN_ERR_UNAVAILABLE) std::memcpy(p + g_velocity, v, sizeof v);  // unavailable: no tracker
    return 0;
}

void KILN_CALL stage(KilnGameSlice* slice, void*) {
    if (!g_has_holds.load(std::memory_order_acquire) || !slice || slice->world_kind != KILN_WORLD_SERVER || !slice->count ||
        !slice->entity_ids || slice->entity_stride < sizeof(KilnEntity))
        return;
    {
        std::lock_guard lock(g_mu);  // a slice without a jumping body of ours isn't walked
        const auto* ids = reinterpret_cast<const uint8_t*>(slice->entity_ids);
        uint32_t i = 0;
        for (; i < slice->count; ++i) {
            KilnEntity id;
            std::memcpy(&id, ids + static_cast<size_t>(i) * slice->entity_stride, sizeof id);
            if (g_holds.contains(id)) break;
        }
        if (i == slice->count) return;
    }
    W->game_slice_iterate(slice, &each, slice);
}

bool refuse(const char* why) {
    if (g_wrap) W->game_program_unwrap(g_wrap);
    g_wrap = 0;
    g_refused = true;
    KC_W("a creature's top speed is not kept in a jump on this game: %s (on the ground it counts)", why);
    return false;
}

bool state_flags(std::string* error) {
    TypeInfo actor;
    FieldRef state;
    if (!type_info(kActorType, &actor, error) || !resolve_path(actor, kState, &state, error) || !state.enum_type) return false;
    auto bit = [&](std::string_view name, uint64_t* out) {
        int64_t v = -1;
        if (!enum_value(state.enum_type, name, &v) || v < 0 || v > 63) return false;
        *out |= uint64_t{1} << v;
        return true;
    };
    uint64_t grounded = 0, jumping = 0, carried = 0;
    if (!bit("Grounded", &grounded) || !bit("Jumping", &jumping)) return false;
    for (const std::string_view name : kCarriers)
        if (!bit(name, &carried)) return false;
    g_grounded = grounded, g_jumping = jumping, g_carried = carried;
    return true;
}

// The stage is there and can work. False without a word while no server world has the game's step yet.
bool ready() {
    if (g_refused || !W) return false;
    if (g_wrap) {
        KilnGameWrapInfo info{};
        info.size = sizeof info;
        if (W->game_wrap_info(g_wrap, &info) != KILN_OK || info.disabled || info.gone || info.state == KILN_WRAP_REFUSED ||
            info.state == KILN_WRAP_REMOVED)
            return refuse(info.detail[0] ? info.detail : "Kiln's stage on locomotion_execution stopped");
        return true;
    }
    if (W->header.size < offsetof(KilnWorldApi, game_slice_mark) + sizeof(W->game_slice_mark) || !W->game_program_find ||
        !W->game_program_list || !W->game_program_wrap || !W->game_program_unwrap || !W->game_wrap_info ||
        !W->game_slice_iterate || !W->game_slice_slot || !W->game_slice_mark)
        return refuse("kiln.world has no program wraps here");
    if (L.actor_state < 0) return refuse("Kiln can't read a body's state flags");
    const int32_t mover = W->game_program_find(KILN_WORLD_SERVER, str(kMover));
    if (mover < 0) return false;  // not in this world yet: the next tick asks again
    TypeInfo type;
    FieldRef field;
    std::string error;
    if (!type_info(kVelocityType, &type, &error) || !resolve_path(type, "velocity.x", &field, &error))
        return refuse("Kiln can't read where a body keeps its velocity");
    if (!state_flags(&error)) return refuse("Kiln can't read a body's state flags");
    for (const int32_t list : {int32_t{KILN_GAME_LIST_WRITE}, int32_t{KILN_GAME_LIST_WRITE_OPT}}) {
        KilnStr names[64]{};
        const int32_t count = W->game_program_list(KILN_WORLD_SERVER, mover, list, names, 64);
        for (int32_t i = 0; i < count && i < 64; ++i) {
            const std::string_view name(names[i].ptr, names[i].len);
            if (name != kVelocity && name != kVelocityType) continue;
            if (W->game_program_wrap(g_owner, KILN_WORLD_SERVER, mover, KILN_WRAP_AFTER, 0, &stage, nullptr, &g_wrap) != KILN_OK ||
                !g_wrap) {
                g_wrap = 0;
                return refuse("kiln.world refused a stage after locomotion_execution");
            }
            g_list = list, g_slot = i, g_velocity = field.offset;
            return true;
        }
    }
    return refuse("locomotion_execution doesn't write Velocity");
}

}  // namespace

void top_speed_init(const KilnWorldApi* world) { W = world; }

void top_speed_pre() {
    g_tops.clear();
    layers_top_speeds(&g_tops);
    if (g_tops.empty() && g_bodies.empty() && !g_has_holds.load(std::memory_order_relaxed)) return;  // nobody uses it
    std::unordered_map<KilnEntity, Hold> holds;
    std::unordered_map<KilnEntity, Body> bodies;
    if (!g_tops.empty() && ready()) {
        for (const TopSpeed& t : g_tops) {
            uint32_t n = 0, m = 0;
            auto* actor = static_cast<uint8_t*>(component(t.entity, H::Actor, &n));
            auto* velocity = static_cast<uint8_t*>(component(t.entity, H::Velocity, &m));
            uint64_t flags = 0;
            float v[3];
            if (!actor || static_cast<uint64_t>(L.actor_state) + 8 > n || !seh_read(actor + L.actor_state, &flags, 8) ||
                !velocity || static_cast<uint64_t>(g_velocity) + 12 > m || !seh_read(velocity + g_velocity, v, sizeof v))
                continue;
            const auto before = g_bodies.find(t.entity);
            Body body = before == g_bodies.end() ? Body{} : before->second;
            if (flags & g_carried) {
                body = Body{};
            } else {
                if (flags & g_jumping) body.jumping = true;
                else if (flags & g_grounded) body.jumping = false;
                if (!body.jumping && (flags & g_grounded)) body.x = v[0], body.z = v[2];
            }
            bodies.emplace(t.entity, body);
            if (!body.jumping) continue;
            const float over = std::hypot(body.x, body.z);
            Hold hold;
            hold.cap = t.cap;
            hold.speed = std::isfinite(over) ? std::min(over, t.cap) : 0.f;
            if (hold.speed > kStill) hold.x = body.x / over, hold.z = body.z / over;
            holds.emplace(t.entity, hold);
        }
    }
    g_bodies.swap(bodies);
    const bool any = !holds.empty();
    std::lock_guard lock(g_mu);
    g_holds.swap(holds);
    g_has_holds.store(any, std::memory_order_release);
}

void top_speed_reset_for_test() {
    if (W && g_wrap) W->game_program_unwrap(g_wrap);
    W = nullptr;
    g_wrap = 0;
    g_refused = false;
    g_slot = -1;
    g_velocity = -1;
    g_grounded = g_jumping = g_carried = 0;
    g_bodies.clear();
    std::lock_guard lock(g_mu);
    g_holds.clear();
    g_has_holds.store(false);
}

}  // namespace kcr
