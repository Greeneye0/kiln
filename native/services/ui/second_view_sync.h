// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, order of work on an owned scene)
// gate: binder localRender (right before the step of an owned scene)
// gate: raw-function typed, checked targets inside this renderer sync point only
#pragma once
#include "second_view_plants.h"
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
    return c;
}

struct Sync {
    Calls calls;
    std::unique_ptr<Objects> objects;
    std::unique_ptr<Plants> plants;
    KilnRenderViewContents cost{};
    Address scene = 0;
    void prepare(const KilnApi& api) {
        calls = resolve(api);
        try {
            if (calls.objects()) objects = std::make_unique<Objects>();
        } catch (const std::bad_alloc&) {}
        if (calls.plants()) plants.reset(new (std::nothrow) Plants);
    }
    // If the source disappeared, the destination table can still be used to remove our own handles.
    bool update(Mem& m, Clock clock, uint64_t now, Address player, Address owned, const Shot& shot, const Options& opt) {
        if (player == owned || (scene && scene != owned)) return false;
        scene = owned;
        cost = {};
        auto& a = cost.objects;
        auto& p = cost.plants;
        Limit all{clock, clock.now()};
        Step s{m, calls, {}, {}, shot, opt};
        s.from.scene = player;
        s.to.scene = owned;
        if (objects) {
            const bool source = s.from.load(m, player);
            const bool dest = s.to.load(m, owned);
            if ((!source || !dest || !s.from.away(s.to))) {
                a.reasons = KILN_RENDER_VIEW_INVALID;
                objects->queue.reset();
                if (!objects->shown.empty()) {
                    if (!dest || source) return false;
                    while (!objects->shown.empty()) s.erase(*objects, uint32_t(objects->shown.size() - 1), a);
                }
            } else {
                Limit part = all;
                if (plants && now >= plants->next) part.stop *= 0.75;
                s.objects(*objects, part, a);
            }
        } else a.reasons = calls.objects() ? KILN_RENDER_VIEW_ALLOCATION : KILN_RENDER_VIEW_MISSING;
        a.ms = all.elapsed();
        if (plants) plants->update(s, now, all, p);
        else p.reasons = calls.plants() ? KILN_RENDER_VIEW_ALLOCATION : KILN_RENDER_VIEW_MISSING;
        p.ms = all.elapsed() - a.ms;
        return true;
    }
    bool finish(Mem& m, Address owned) {
        if (!scene || !objects || objects->shown.empty()) return true;
        if (owned != scene) return false;
        Table t;
        if (!t.load(m, owned)) return false;
        for (auto& e : objects->shown) {
            const Span one{&e.twin.own, 1};
            if (t.live(m, e.twin.own)) calls.remove(reinterpret_cast<void*>(owned), &one);
        }
        objects->shown.clear();
        return true;
    }
};

// A fault in an opaque game call can leave a lock taken. Use the view's existing stop-and-retain path.
template<class Work>
bool guarded(const Work& work, const char*& fault) {
    __try { return work(); }
    __except (EXCEPTION_EXECUTE_HANDLER) { fault = "render second view content"; return false; }
}
}  // namespace kui::wview::content
