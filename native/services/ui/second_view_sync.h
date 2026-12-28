// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, order of work on an owned scene)
// gate: binder localRender (right before the step of an owned scene)
// gate: raw-function typed, checked targets inside this renderer sync point only
#pragma once
#include "second_view_actors.h"
#include "services/kiln_client.h"
#include "services/kiln_world.h"
#include "kiln_game_enum.hpp"
#include "game_functions/render.g.h"

namespace kui::wview::content {
inline Calls resolve(const KilnApi& api) {
    namespace r = kiln::gate::functions::render;
    Calls c{};
    auto feature = [&](const char* name) { return api.feature && api.feature({name, std::strlen(name)}); };
    auto offset = [&](const char* name, int64_t expected) {
        int64_t n;
        return api.constant && api.constant({name, std::strlen(name)}, &n) == KILN_OK && n == expected;
    };
    if (feature("render.view_objects") && offset("visuals/inst.transform", offsetof(Instance, transform)) &&
        offset("visuals/inst.model", offsetof(Instance, model)) && offset("visuals/inst.unanimated", offsetof(Instance, flag)) &&
        offset("body/instance.blend_entries", offsetof(Instance, shapes)) && offset("body/instance.blend_count", offsetof(Instance, shape_count))) {
        c.create = reinterpret_cast<decltype(c.create)>(r::createInstance::address());
        c.remove = reinterpret_cast<decltype(c.remove)>(r::removeInstances::address());
        c.move = reinterpret_cast<decltype(c.move)>(r::instanceTransform::address());
        c.flag = reinterpret_cast<decltype(c.flag)>(r::instanceFlag::address());
        c.dirty = reinterpret_cast<decltype(c.dirty)>(r::outlineMarkDirty::address());
    }
    Address setter = 0;
    if (feature("render.view_plants") && api.symbol && api.symbol({"items/SetPlant", 14}, &setter) == KILN_OK) {
        c.zones = reinterpret_cast<decltype(c.zones)>(r::plantZones::address());
        c.plant = reinterpret_cast<decltype(c.plant)>(setter);
    }
    if (c.objects() && feature("render.view_actors") && offset("outline/inst.binding", offsetof(Instance, group)) &&
        offset("anim/pose.count", offsetof(Pose, count)) && offset("anim/pose.start", offsetof(Pose, start)) &&
        offset("anim/scene.entry_pose", 8)) {
        c.make_group = reinterpret_cast<decltype(c.make_group)>(r::groupCreate::address());
        c.destroy = reinterpret_cast<decltype(c.destroy)>(r::groupDestroy::address());
        c.bind = reinterpret_cast<decltype(c.bind)>(r::instanceBind::address());
        c.pose = reinterpret_cast<decltype(c.pose)>(r::groupPose::address());
    }
    return c;
}

// For the optional exclusion only. Resolve the one local entity on its first appearance or replacement.
// The stable ECS snapshot can allocate, so cache its group for the lifetime of that generation in this scene.
struct Local {
    Id group = 0;
    KilnEntity player = 0;
    uint32_t generation = 0;
    uint64_t retry = 0;
    Id find(const KilnApi& api, KilnOwner owner, Mem& m, const Groups& from, uint64_t now) {
        if (!api.service || now < retry) return 0;
        auto get = [&](const char* key, uint32_t v) { return api.service({key, std::strlen(key)}, v); };
        auto* client = static_cast<const KilnClientApi*>(get(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION));
        KilnClientState state{};
        state.size = sizeof state;
        if (!client || client->header.size < offsetof(KilnClientApi, state) + sizeof(void*) ||
            !client->state || client->state(&state) != KILN_OK || !state.local_player) return 0;
        if (player == state.local_player && generation == state.generation && group && from.entry(m, group)) return group;
        group = 0;
        retry = now + 500;
        auto* world = static_cast<const KilnWorldApi*>(get(KILN_WORLD_SERVICE, 4));
        uint64_t at;
        uint32_t size;
        if (!world || world->header.size < offsetof(KilnWorldApi, ecs_snapshot) + sizeof(void*) || !world->entity_open ||
            !world->component_hash || !world->ecs_snapshot ||
            !kiln::game_enum::field(kiln::game_enum::types(&api), "keen::ecs::AnimationGraphComponent2",
                                    "renderPoseHandle", &at, &size) || size != sizeof(Id)) return 0;
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        uint8_t data[4096];
        const auto hash = world->component_hash({"AnimationGraphComponent2", 24});
        if (!hash || world->entity_open(owner, owner, KILN_WORLD_CLIENT, 0, state.local_player, &ref) != KILN_OK ||
            world->ecs_snapshot(owner, &ref, hash, data, sizeof data, &size) != KILN_OK || size > sizeof data ||
            at > size || size - at < sizeof(Id)) return 0;
        Id id;
        std::memcpy(&id, data + at, sizeof id);
        KilnClientState after{};
        after.size = sizeof after;
        if (!from.entry(m, id) || client->state(&after) != KILN_OK || after.generation != state.generation ||
            after.local_player != state.local_player) return 0;
        player = state.local_player;
        generation = state.generation;
        retry = 0;
        return group = id;
    }
};

struct Sync {
    Calls calls;
    std::unique_ptr<Objects> objects;
    std::unique_ptr<Plants> plants;
    std::unique_ptr<Actors> actors;
    KilnRenderViewContents cost{};
    Address scene = 0;
    // Identity only. Never read through these addresses across steps or use a saved id on replacement storage.
    Table storage{};
    bool same_store(const Table& t) const { return !storage.rows || storage == t; }
    const KilnApi* services = nullptr;
    KilnOwner owner = 0;
    Local local;
    bool interrupted = false;
    unsigned cancelled = 0;
    uint64_t retry_actors = 0;
    void prepare(const KilnApi& api, KilnOwner who) {
        services = &api;
        owner = who;
        calls = resolve(api);
        try {
            if (calls.objects()) objects = std::make_unique<Objects>();
        } catch (const std::bad_alloc&) {}
        try {
            if (calls.actors()) actors = std::make_unique<Actors>();
        } catch (const std::bad_alloc&) {}
        if (calls.plants()) plants.reset(new (std::nothrow) Plants);
    }
    bool animated(Step& s, Clock clock, uint64_t now, bool tables) {
        auto& c = cost.actors;
        if (!actors) {
            c.reasons = calls.actors() ? KILN_RENDER_VIEW_ALLOCATION : KILN_RENDER_VIEW_MISSING;
            return true;
        }
        Limit limit{clock, clock.now()};
        Groups from, to;
        const bool disabled = s.opt.omit & KILN_RENDER_VIEW_NO_ACTORS;
        if (disabled && actors->live.empty()) {
            actors->q.reset();
            actors->page = 0;
            c.reasons = KILN_RENDER_VIEW_DISABLED;
            return true;
        }
        if (!to.load(s.m, s.to.scene)) {
            c.reasons = KILN_RENDER_VIEW_INVALID;
            return actors->live.empty();
        }
        if (!disabled && tables && (cancelled >= 3 || now < retry_actors)) {
            // Draw the landscape on this step. Retry from an empty actor set after half a second.
            if (cancelled >= 3) {
                retry_actors = now + 500;
                cancelled = 0;
                c.failed = 1;
                actors->clear(s, to, c);
            }
            c.reasons = KILN_RENDER_VIEW_POSE;
            c.waiting = 1;
        } else if (disabled || !tables || !from.load(s.m, s.from.scene)) {
            actors->clear(s, to, c);
            c.reasons = disabled ? KILN_RENDER_VIEW_DISABLED : KILN_RENDER_VIEW_INVALID;
        } else if (!from.away(to)) {
            c.reasons = KILN_RENDER_VIEW_INVALID;
            return actors->live.empty();
        } else {
            const bool exclude = s.opt.omit & KILN_RENDER_VIEW_NO_SELF;
            const Id skip = exclude && services ? local.find(*services, owner, s.m, from, now) : 0;
            if (exclude && !skip) {
                actors->clear(s, to, c);
                c.reasons = KILN_RENDER_VIEW_LOCAL | KILN_RENDER_VIEW_MISSING;
            } else actors->update(s, from, to, limit, c, skip, now);
        }
        c.ms = limit.elapsed();
        return s.safe;
    }
    // No lock is held here. Both families share the table snapshot and revalidate it after calls.
    bool update(Mem& m, Clock clock, uint64_t now, Address player, Address owned, const Shot& shot, const Options& opt) {
        if (interrupted || player == owned || (scene && scene != owned)) return false;
        scene = owned;
        cost = {};
        auto& a = cost.objects;
        auto& p = cost.plants;
        constexpr auto off = KILN_RENDER_VIEW_NO_OBJECTS | KILN_RENDER_VIEW_NO_ACTORS;
        if ((opt.omit & off) == off && (!objects || objects->shown.empty()) && (!actors || actors->live.empty())) {
            a.reasons = p.reasons = cost.actors.reasons = KILN_RENDER_VIEW_DISABLED;
            if (objects) objects->queue.reset();
            if (actors) { actors->q.reset(); actors->page = 0; }
            if (plants) plants->reset();
            return true;
        }
        Limit all{clock, clock.now()};
        Step s{m, calls, {}, {}, shot, opt};
        s.from.scene = player;
        s.to.scene = owned;
        const bool source = (objects || actors) && s.from.load(m, player);
        const bool dest = (objects || actors) && s.to.load(m, owned);
        if (dest && !same_store(s.to)) return false;
        const bool tables = source && dest && s.from.away(s.to);
        if (tables) {
            storage = s.to;
        }
        if (!tables && (!dest || source || s.from.rows == s.to.rows || s.from.generations == s.to.generations ||
                        s.from.active == s.to.active) &&
            ((objects && !objects->shown.empty()) || (actors && !actors->live.empty()))) return false;
        if (!source) s.from.size = 0;  // no further reads through an incomplete source
        if (objects) {
            if (!tables) {
                a.reasons = KILN_RENDER_VIEW_INVALID;
                objects->queue.reset();
                while (!objects->shown.empty()) s.erase(*objects, uint32_t(objects->shown.size() - 1), a);
            } else {
                Limit part = all;
                if (plants && now >= plants->next) part.stop *= 0.75;
                s.objects(*objects, part, a);
            }
        } else a.reasons = calls.objects() ? KILN_RENDER_VIEW_ALLOCATION : KILN_RENDER_VIEW_MISSING;
        if (!s.safe) return false;
        a.ms = all.elapsed();
        if (plants) plants->update(s, now, all, p);
        else p.reasons = calls.plants() ? KILN_RENDER_VIEW_ALLOCATION : KILN_RENDER_VIEW_MISSING;
        if (tables && plants && !s.recheck()) return false;
        p.ms = all.elapsed() - a.ms;
        const bool ok = animated(s, clock, now, tables);
        // No replay after losing the store in the middle of a removal or dense compaction.
        interrupted = !s.safe;
        return ok;
    }

    // The renderer has already staged its draw lists. A despawn now cancels this one drawing.
    // Remove it at the next sync point, before the scene is stepped again.
    bool current(Mem& m, Clock clock, Address player, Address owned) {
        if (!actors || actors->live.empty()) return true;
        Limit limit{clock, clock.now()};
        const bool ok = verified(m, player, owned);
        cost.actors.ms += limit.elapsed();
        cancelled = ok ? 0 : cancelled + 1;
        return ok;
    }
    bool verified(Mem& m, Address player, Address owned) const {
        Groups from, to;
        Step s{m, calls, {}, {}, {}, {}};
        if (scene != owned || !s.from.load(m, player) || !s.to.load(m, owned) || !same_store(s.to) || !s.from.away(s.to) ||
            !from.load(m, player) || !to.load(m, owned)) return false;
        for (const auto& a : actors->live) {
            Pose p;
            if (!actors->valid(s, from, to, a, p) || !(p == a.pose)) return false;
            auto at = p.first;
            for (uint32_t i = 0; i < a.count; ++i) {
                const auto& t = actors->parts[a.start + i];
                Instance x, y;
                Guid guid;
                if (at != s.from.at(t.source) || !s.from.read(m, t.source, x) || x.group != a.group.source ||
                    !s.model(x, guid) || guid != t.guid || !s.same(t, x, y) || y.group != a.group.own ||
                    !y.meshes || cloth_state(m, y) != Cloth::ready) return false;
                at = x.next;
            }
            if (at) return false;
        }
        return true;
    }
    bool finish(Mem& m, Address owned) {
        if (interrupted) return false;
        if (!scene || ((!objects || objects->shown.empty()) && (!actors || actors->live.empty()))) return true;
        Step s{m, calls, {}, {}, {}, {}};
        if (owned != scene || !s.to.load(m, owned) || !same_store(s.to)) return false;
        if (actors && !actors->live.empty()) {
            Groups to;
            if (!to.load(m, owned)) return false;
            actors->clear(s, to, cost.actors);
            if (!s.safe) return false;
        }
        if (objects) {
            for (auto& e : objects->shown) s.drop(e.twin.own);
            objects->shown.clear();
        }
        return s.safe;
    }
};

// A fault in an opaque game call can leave a lock taken. Use the view's existing stop-and-retain path.
template<class Work>
bool guarded(const Work& work, const char*& fault) {
    __try { return work(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { fault = "render second view content"; return false; }
}
}  // namespace kui::wview::content
