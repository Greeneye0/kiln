// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's live fog: game:fog's WorldLoad and live registry edits, written into the renderer's fog copy by the render back-end, registry/fog_render.h)
// gate: raw-function checked kiln.hooks mid links and sigdb symbol lookups for the primary renderer, fog lifetime and final height stores. A gameFunctions tap cannot name these registers.
// Layout and link decisions are serialized by the recursive store lock, including off-thread preparation.
// The checked callbacks see the immutable layout only after all three links have been installed.
#include "fog_live.h"

#include <atomic>
#include <cstddef>
#include <cstring>
#include <memory>
#include <mutex>

#include "content.h"
#include "kiln_hook.hpp"
#include "registry/fog_render.h"
#include "services/kiln_hooks.h"

#if __has_include("gamedata.h")
#include "gamedata.h"
#define KILN_FOG_LIVE_REFLECTION 1
#endif

namespace kc {
namespace {
namespace fr = registry::fog;

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

constexpr const char* kResourceType = "keen::VolumetricFog3Resource";
// fog-live.json's captures (sigdb constants), as fog_render.cpp derive() reads them
constexpr const char* kConstants[] = {
    "fog/renderer.object", "fog/live.handle",
    "fog/live.generation", "fog/live.dirty", "fog/res.materials", "fog/live.materials", "fog/res.materials_last",
    "fog/live.materials_last", "fog/res.rain", "fog/live.rain", "fog/res.snow", "fog/live.snow", "fog/res.blizzard",
    "fog/live.blizzard", "fog/res.barrier_dangerous", "fog/live.barrier_dangerous", "fog/res.barrier_deadly",
    "fog/live.barrier_deadly", "fog/res.height", "fog/live.height", "fog/res.height_density", "fog/live.height_density",
    "fog/live.store1.from", "fog/live.store1.to", "fog/live.store2.from", "fog/live.store2.to",
    "fog/res.camera_fade_scale", "fog/res.camera_fade_end", "fog/res.camera_fade_power",
    "fog/live.camera_fade_slope", "fog/live.camera_fade_offset", "fog/live.camera_fade_power",
    "fog/res.detail_noise_xy", "fog/live.detail_noise_xy", "fog/res.detail_noise_z", "fog/live.detail_noise_z",
    "fog/res.detail_noise_morph", "fog/live.detail_noise_morph", "fog/res.cloud_noise_tiling",
    "fog/live.cloud_noise_inv_tiling", "fog/res.cloud_noise_wind", "fog/live.cloud_noise_wind_scale",
    "fog/res.barrier_noise_scale", "fog/live.barrier_noise_scale", "fog/res.barrier_noise_morph",
    "fog/live.barrier_noise_morph",
};

// ---- the render side ----
fr::Layout g_layout;  // written once before the link is placed (decide), read by on_fog_updated only after
fr::Channel g_channel;
fr::Renderer g_renderer(&g_channel);

uint32_t g_object_offset = 0, g_handle_offset = 0;
std::atomic<bool> g_fog_ready{false};
std::atomic<uintptr_t> g_expected{0};
std::atomic<uint64_t> g_selected_after{0};
// The frame's two direct calls are synchronous on one thread. A skipped call
// must not leave that thread eligible for another thread's frame at the same address.
std::atomic<uint64_t> g_frame_id{0};
struct Selection { uintptr_t object; uint64_t id, seq; };
thread_local Selection g_frame{};

uintptr_t pointer_at(uintptr_t p) {
    uintptr_t v;
    std::memcpy(&v, reinterpret_cast<const void*>(p), sizeof v);
    return v;
}

void KILN_CALL on_fog_frame(KilnRegisters* r, void*) {
    if (!g_fog_ready.load(std::memory_order_acquire)) return;
    // Zero-cost when unused: once no mod owns a fog field and restoration has settled, do not even read renderer memory.
    const uint64_t seq = g_channel.seq();
    if (g_renderer.is_idle(seq)) return;
    // The regular frame's direct call, with its primary renderer in rcx. No writes via this pointer.
    g_frame = {r->rcx ? pointer_at(r->rcx + g_object_offset) : 0, ++g_frame_id, seq};
    if (g_expected.exchange(g_frame.object) != g_frame.object)
        g_selected_after.store(g_renderer.board().updates());  // reselecting the old object also needs a new sample
}

void KILN_CALL on_fog_retire(KilnRegisters* r, void*) {
    if (!g_fog_ready.load(std::memory_order_acquire) || !r->rdx) return;
    uintptr_t object = pointer_at(r->rdx);
    g_renderer.retire(reinterpret_cast<uint8_t*>(object));
    if (g_expected.compare_exchange_strong(object, 0)) ++g_frame_id;
}

void KILN_CALL on_fog_updated(KilnRegisters* r, void*) {
    if (!g_fog_ready.load(std::memory_order_acquire)) return;
    if (g_renderer.is_idle(g_channel.seq())) return;
    const uintptr_t object = r->r14;
    uint64_t id = g_frame.id;
    if (!object || object != g_frame.object || object != g_expected.load() ||
        !g_frame_id.compare_exchange_strong(id, id + 1)) return;
    auto* fog = reinterpret_cast<uint8_t*>(object);
    uint32_t handle = 0;
    if (g_layout.materials || g_layout.fade || g_layout.noise) std::memcpy(&handle, fog + g_handle_offset, sizeof handle);
    g_renderer.update(fog, g_layout, handle, g_frame.seq);
}

// ---- the tick side (the store's lock held by every caller) ----
struct Tick {
    bool decided = false;
    std::string why_live, why_height, why_fade, why_noise;  // a part that is off, why (empty: on)
    size_t installed = 0;
    std::string link_failed;  // a permanent failure (empty: none)
    std::shared_ptr<const fr::Snapshot> last;
} T;

#ifdef KILN_FOG_LIVE_REFLECTION
// A member path ("materials[0].densityScale", "heightFogMaterial.extinction", "detailNoiseScale.x") below `t` as an offset:
// false unless it names a 32-bit float through exact field names and in-range static array indices.
bool place_of(const gd::TType* t, const std::string& path, uint32_t* at) {
    uint64_t off = 0;
    const gd::TType* cur = t ? t->resolved() : nullptr;
    size_t i = 0;
    while (cur && i < path.size()) {
        const size_t j = path.find_first_of(".[", i);
        const std::string name = path.substr(i, j == std::string::npos ? std::string::npos : j - i);
        if (cur->kind != gd::K_STRUCT || name.empty()) return false;
        const gd::TField* f = cur->field(name);
        if (!f || f->name != name) return false;
        off += f->offset;
        cur = f->type() ? f->type()->resolved() : nullptr;
        i = j == std::string::npos ? path.size() : j;
        while (cur && i < path.size() && path[i] == '[') {
            const size_t k = path.find(']', i);
            if (k == std::string::npos || k == i + 1 || k - i > 4) return false;
            uint32_t idx = 0;
            for (size_t d = i + 1; d < k; ++d) {
                if (path[d] < '0' || path[d] > '9') return false;
                idx = idx * 10 + static_cast<uint32_t>(path[d] - '0');
            }
            const gd::TType* e = cur->kind == gd::K_ARRAY && cur->inner() ? cur->inner()->resolved() : nullptr;
            if (!e || !e->size || idx >= cur->count) return false;
            off += static_cast<uint64_t>(idx) * e->size;
            cur = e;
            i = k + 1;
        }
        if (i < path.size()) {
            if (path[i] != '.') return false;
            ++i;
        }
    }
    if (!cur || cur->kind != gd::K_F32 || i != path.size() || off > 0xffff) return false;
    *at = static_cast<uint32_t>(off);
    return true;
}
#endif

// This build's layout, once. false + *not_yet: not decided now (the game's reflection is not there yet); asked again later.
bool decide(const registry::map::RegMap* rm, std::string* not_yet) {
    if (T.decided) return true;
    if (!g_api || !rm) {
        *not_yet = "the fog registry is not ready";
        return false;
    }
    if (g_api->side() != KILN_SIDE_CLIENT) {
        T.why_live = T.why_height = T.why_fade = T.why_noise = "the fog is drawn by the client; this process is not one";
        T.decided = true;
        return true;
    }
    if (!fog_client_subscribed || !g_api->feature(ks("world.lifecycle"))) {
        *not_yet = "Kiln cannot track the client world's start and stop";
        return false;
    }
    fr::Constants c;
    for (const char* name : kConstants) {
        int64_t v = 0;
        if (g_api->constant(ks(name), &v) == KILN_OK) c[name] = v;
    }
    const bool live = g_api->feature(ks("qualified/render.fog_live"));
    const bool height = g_api->feature(ks("qualified/render.fog_height"));
    const bool fade = g_api->feature(ks("qualified/render.fog_fade"));
    const bool noise = g_api->feature(ks("qualified/render.fog_noise"));
    fr::Places places;
    if (live || height || fade || noise) {
#ifdef KILN_FOG_LIVE_REFLECTION
        const gd::TType* t = gd::type_named(kResourceType);
        if (!t) {
            *not_yet = std::string("the game's reflection has no ") + kResourceType + " (yet)";
            return false;
        }
        if (rm)
            if (const auto reg = rm->registries.find("fog"); reg != rm->registries.end())
                for (size_t f = 0; f < fr::kFields; ++f) {
                    const auto row = reg->second.rows.find(fr::field_name(f));
                    if (row != reg->second.rows.end() && !row->second.paths.empty())
                        places.ok[f] = place_of(t, row->second.paths.front(), &places.at[f]);
                }
#endif
    }
    g_layout = fr::derive(c, live, height, places, &T.why_live, &T.why_height, fade, noise, &T.why_fade, &T.why_noise);
    const int64_t object = c["fog/renderer.object"], handle = c["fog/live.handle"];
    if (object <= 0 || object % sizeof(uintptr_t) || object > UINT32_MAX) {
        g_layout.materials = g_layout.has_noise_blend = g_layout.height = g_layout.fade = g_layout.noise = false;
        T.why_live = T.why_height = T.why_fade = T.why_noise = "the primary renderer's fog object is not qualified";
    } else g_object_offset = static_cast<uint32_t>(object);
    if ((g_layout.materials || g_layout.fade || g_layout.noise) &&
        (handle <= 0 || handle % 4 || handle > static_cast<int64_t>(g_layout.generation) - 4)) {
        g_layout.materials = g_layout.has_noise_blend = g_layout.fade = g_layout.noise = false;
        T.why_live = T.why_fade = T.why_noise = "the fog resource handle is not qualified";
    } else if (g_layout.materials || g_layout.fade || g_layout.noise) g_handle_offset = static_cast<uint32_t>(handle);
    T.decided = true;
    LOGI("live fog: materials %s%s%s; height %s%s%s; cameraFade %s%s%s; noise %s%s%s",
         g_layout.materials ? "live" : "off", T.why_live.empty() ? "" : ": ", T.why_live.c_str(),
         g_layout.height ? "live" : "off", T.why_height.empty() ? "" : ": ", T.why_height.c_str(),
         g_layout.fade ? "live" : "off", T.why_fade.empty() ? "" : ": ", T.why_fade.c_str(),
         g_layout.noise ? "live" : "off", T.why_noise.empty() ? "" : ": ", T.why_noise.c_str());
    return true;
}

// The render link, once (empty: placed). A refusal for unchecked threads is asked again at the next change.
std::string link() {
    if (g_fog_ready.load(std::memory_order_acquire)) return {};
    if (!T.link_failed.empty()) return T.link_failed;
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    if (!h || h->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) || !h->mid2_checked)
        return T.link_failed = "kiln.hooks has no checked mid installation";
    struct Site { const char* name; const char* label; KilnMidFn fn; };
    static constexpr Site sites[] = {
        {"fog/client.FogRetire", "content/FogRetire", on_fog_retire},
        {"fog/client.FogFrame", "content/FogFrame", on_fog_frame},
        {"fog/client.FogUpdated", "content/FogUpdated", on_fog_updated},
    };
    for (; T.installed < std::size(sites); ++T.installed) {
        const Site& s = sites[T.installed];
        uintptr_t site = 0;
        if (g_api->symbol(ks(s.name), &site) != KILN_OK || !site)
            return T.link_failed = std::string(s.name) + " did not resolve on this build";
        KilnHookOrder order{};
        order.size = sizeof order;
        order.label = ks(s.label);
        KilnHandle handle = 0;
        uint32_t unchecked = 0;
        const KilnResult rc = h->mid2_checked(g_owner, site, &order, s.fn, nullptr, &handle, &unchecked);
        if (rc == KILN_HOOKS_ERR_UNCHECKED)
            return std::string(s.name) + " could not be placed now (" + std::to_string(unchecked) +
                   " game thread(s) could not be checked). The next fog change tries again";
        if (rc != KILN_OK)
            return T.link_failed = std::string(s.name) + " installation failed (" + std::to_string(rc) +
                                   "). Live fog stays off until the game restarts";
    }
    g_fog_ready.store(true, std::memory_order_release);
    LOGI("live fog: linked the primary renderer, fog lifetime and fog update");
    return {};
}

bool same_steps(const fr::Step& a, const fr::Step& b) {
    return a.set == b.set && a.value == b.value && a.mul == b.mul && a.add == b.add && a.min == b.min && a.max == b.max &&
           a.has_min == b.has_min && a.has_max == b.has_max && a.raise_only == b.raise_only && a.lower_only == b.lower_only &&
           a.band_end == b.band_end;
}
bool owns_any(const fr::Snapshot& s) {
    return s.owns_any;
}
// Whether publishing `n` after `o` changes nothing the render side does.
bool same(const fr::Snapshot* o, const fr::Snapshot& n) {
    const bool on = o && owns_any(*o), nn = owns_any(n);
    if (!on || !nn) return on == nn && (!o || o->world == n.world);
    if (o->world != n.world) return false;
    for (size_t f = 0; f < fr::kFields; ++f) {
        const auto &a = o->fields[f], &b = n.fields[f];
        if (a.owned != b.owned || a.end - a.begin != b.end - b.begin) return false;
        for (uint32_t i = 0; a.owned && i < a.end - a.begin; ++i)
            if (!same_steps(o->steps[a.begin + i], n.steps[b.begin + i])) return false;
    }
    return true;
}

// The plan of `fields`; the owned fields the link cannot serve go to *refused with the plan's own refusals.
fr::Plan planned(const FogFields& fields, std::map<std::string, std::string>* refused) {
    fr::Plan p = fr::plan(fields, T.decided ? g_layout : fr::Layout{});
    for (size_t f = 0; f < fr::kFields; ++f)
        if (!p.refused[f].empty()) (*refused)[fr::field_name(f)] = p.refused[f];
    if (!p.owned_any) return p;
    const std::string why = link();
    if (why.empty()) return p;
    for (size_t f = 0; f < fr::kFields; ++f)
        if (p.snap.owned[f]) (*refused)[fr::field_name(f)] = why, p.snap.owned[f] = false, p.snap.programs[f].clear();
    p.owned_any = false;
    return p;
}

std::string t_refusal(const std::string& field, const registry::map::RegMap* rm) {
    std::lock_guard lock(store_mutex());
    const int f = fr::field_index(field);
    if (f < 0) return "game:fog has no field " + field;
    std::string not_yet;
    if (!decide(rm, &not_yet)) return not_yet;
    if (!T.link_failed.empty()) return T.link_failed;
    const size_t fi = static_cast<size_t>(f);
    if (fr::available(g_layout, fi)) return {};
    const std::string& why = fr::is_height(fi) ? T.why_height
                           : fr::is_fade(fi)   ? T.why_fade
                           : fr::is_noise(fi)  ? T.why_noise
                                               : T.why_live;
    return why.empty() ? "this game build's layout does not prove the field's place" : why;
}

void t_check(const FogFields& fields, std::map<std::string, std::string>* refused) { planned(fields, refused); }

uint64_t t_publish(const FogFields& fields, uint64_t world, std::map<std::string, std::string>* refused) {
    fr::Plan p = world ? planned(fields, refused) : fr::Plan{};
    std::shared_ptr<fr::Snapshot> s = p.snap.build(world);
    if (same(T.last.get(), *s)) return T.last ? T.last->seq : 0;
    std::string owned;
    for (size_t f = 0; f < fr::kFields; ++f)
        if (s->fields[f].owned) owned += std::string(owned.empty() ? "" : ", ") + fr::field_name(f);
    const uint64_t seq = g_channel.publish(std::move(s));
    T.last = g_channel.current();
    LOGI("live fog: snapshot %llu for world %llu: %s", static_cast<unsigned long long>(seq), static_cast<unsigned long long>(world),
         owned.empty() ? "Kiln owns no fog field (the game's values come back)" : ("Kiln owns " + owned).c_str());
    return seq;
}

uint64_t t_updates() { return g_renderer.board().updates(); }
FogLiveHooks::Sample t_sample(const std::string& field, uint64_t world, uint64_t after, float* value) {
    using Sample = FogLiveHooks::Sample;
    const auto a = g_renderer.board().read();
    if (!world || a.world != world || a.seq != g_channel.seq() || a.updates <= after || !g_renderer.tracking(a) ||
        a.object != g_expected.load() || a.updates <= g_selected_after.load())
        return Sample::Waiting;
    const int f = fr::field_index(field);
    if (f < 0) return Sample::Failed;
    if (a.state[f] == fr::State::Waiting || a.state[f] == fr::State::Stale) return Sample::Waiting;
    if (a.state[f] != fr::State::Applied) return Sample::Failed;
    *value = a.value[f];
    return Sample::Applied;
}

const FogLiveHooks kHooks = {&t_refusal, &t_check, &t_publish, &t_updates, &t_sample};
[[maybe_unused]] const bool g_installed = (g_fog_live = &kHooks, true);

}  // namespace
}  // namespace kc
