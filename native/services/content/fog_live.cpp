// SPDX-License-Identifier: MIT
// gate: binder definitions (kiln.content's live fog: game:fog's WorldLoad and live registry edits, written into the renderer's fog copy by the render back-end, registry/fog_render.h)
// gate: raw-function a checked kiln.hooks mid link at fog/client.FogUpdated (the fog update's own object in r14 after its last store of the height pair, which a gameFunctions tap's bindings cannot name) and its one sigdb symbol lookup; the site and offsets from sigdb features render.fog_live and render.fog_height
// kiln.content: live fog on the client (fog_live.h). The tick side's half of the render route: this build's layout (the
// sigdb captures of fog-live.json paired with the game's reflection), the render link (a checked mid link at
// fog/client.FogUpdated, placed on first need) and the snapshots handed to the render side (registry/fog_render.h).
//
// Everything here runs on the tick thread under the store's lock (the live back-end's hooks), except on_fog_updated, which runs
// inside the game's fog update and only calls Renderer::update (no lock, no allocation, no log, no managed call). The layout is
// decided once, before the link is placed, and never changes after it: the render side reads it without synchronisation
// because the link's placement publishes it.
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
constexpr const char* kSite = "fog/client.FogUpdated";
// fog-live.json's captures (sigdb constants), as fog_render.cpp derive() reads them
constexpr const char* kConstants[] = {
    "fog/live.generation", "fog/live.dirty", "fog/res.materials", "fog/live.materials", "fog/res.materials_last",
    "fog/live.materials_last", "fog/res.rain", "fog/live.rain", "fog/res.snow", "fog/live.snow", "fog/res.blizzard",
    "fog/live.blizzard", "fog/res.barrier_dangerous", "fog/live.barrier_dangerous", "fog/res.barrier_deadly",
    "fog/live.barrier_deadly", "fog/res.height", "fog/live.height", "fog/res.height_density", "fog/live.height_density",
    "fog/live.store1.from", "fog/live.store1.to", "fog/live.store2.from", "fog/live.store2.to",
};

// ---- the render side ----
fr::Layout g_layout;  // written once before the link is placed (decide), read by on_fog_updated only after
fr::Channel g_channel;
fr::Renderer g_renderer(&g_channel);

void KILN_CALL on_fog_updated(KilnRegisters* r, void*) {
    // r14: the renderer's fog object, the update's own pointer (fog-live.json's site contract: written once by mov r14, rcx)
    g_renderer.update(reinterpret_cast<uint8_t*>(r->r14), g_layout, 0);
}

// ---- the tick side (the store's lock held by every caller) ----
struct Tick {
    bool decided = false;
    std::string why_live, why_height;  // a part that is off, why (empty: on)
    bool linked = false;
    std::string link_failed;  // a permanent failure (empty: none)
    std::shared_ptr<const fr::Snapshot> last;
} T;

#ifdef KILN_FOG_LIVE_REFLECTION
// A member path ("materials[0].densityScale", "heightFogMaterial.extinction") below `t` as an offset: false unless it names a
// 32-bit float through exact field names and in-range static array indices.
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
    if (!g_api || g_api->side() != KILN_SIDE_CLIENT) {
        T.why_live = T.why_height = "the fog is drawn by the client; this process is not one";
        T.decided = true;
        return true;
    }
    fr::Constants c;
    for (const char* name : kConstants) {
        int64_t v = 0;
        if (g_api->constant(ks(name), &v) == KILN_OK) c[name] = v;
    }
    const bool live = g_api->feature(ks("qualified/render.fog_live"));
    const bool height = g_api->feature(ks("qualified/render.fog_height"));
    fr::Places places;
    if (live || height) {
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
                    if (row != reg->second.rows.end() && row->second.paths.size() == 1)
                        places.ok[f] = place_of(t, row->second.paths.front(), &places.at[f]);
                }
#endif
    }
    g_layout = fr::derive(c, live, height, places, &T.why_live, &T.why_height);
    T.decided = true;
    LOGI("live fog: on this game build the 15 resource fields are %s%s%s; the height pair is %s%s%s", g_layout.materials ? "live" : "off",
         T.why_live.empty() ? "" : ": ", T.why_live.c_str(), g_layout.height ? "live" : "off", T.why_height.empty() ? "" : ": ",
         T.why_height.c_str());
    return true;
}

// The render link, once (empty: placed). A refusal for unchecked threads is asked again at the next change.
std::string link() {
    if (T.linked) return {};
    if (!T.link_failed.empty()) return T.link_failed;
    uintptr_t site = 0;
    if (g_api->symbol(ks(kSite), &site) != KILN_OK || !site)
        return T.link_failed = std::string("the game's fog update (sigdb ") + kSite + ") did not resolve on this build";
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    if (!h || h->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) || !h->mid2_checked)
        return T.link_failed = "kiln.hooks has no checked mid installation";
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = ks("content/FogUpdated");
    KilnHandle handle = 0;
    uint32_t unchecked = 0;
    const KilnResult rc = h->mid2_checked(g_owner, site, &order, &on_fog_updated, nullptr, &handle, &unchecked);
    if (rc == KILN_OK) {
        T.linked = true;
        const uintptr_t base = h->image_base ? h->image_base() : 0;
        LOGI("live fog: the render link is placed in the game's fog update (+0x%llx)",
             static_cast<unsigned long long>(base && site >= base ? site - base : site));
        return {};
    }
    if (rc == KILN_HOOKS_ERR_UNCHECKED) {
        LOGW("live fog: placing the render link was refused: %u thread(s) could not be checked; the next fog change tries again", unchecked);
        return "the render link could not be placed now (" + std::to_string(unchecked) +
               " game thread(s) could not be checked); the next fog change tries again";
    }
    LOGW("live fog: placing the render link failed (%d); live fog stays off until the game restarts", rc);
    return T.link_failed = "placing the render link failed (" + std::to_string(rc) + "); live fog stays off until the game restarts";
}

bool same_steps(const fr::Step& a, const fr::Step& b) {
    return a.set == b.set && a.value == b.value && a.mul == b.mul && a.add == b.add && a.min == b.min && a.max == b.max &&
           a.has_min == b.has_min && a.has_max == b.has_max && a.raise_only == b.raise_only && a.lower_only == b.lower_only &&
           a.band_end == b.band_end;
}
bool owns_any(const fr::Snapshot& s) {
    for (const auto& slot : s.fields)
        if (slot.owned) return true;
    return false;
}
// Whether publishing `n` after `o` changes nothing the render side does.
bool same(const fr::Snapshot* o, const fr::Snapshot& n) {
    const bool on = o && owns_any(*o), nn = owns_any(n);
    if (!on || !nn) return on == nn;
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
    const int f = fr::field_index(field);
    if (f < 0) return "game:fog has no field " + field;
    std::string not_yet;
    if (!decide(rm, &not_yet)) return not_yet;
    if (!T.link_failed.empty()) return T.link_failed;
    if (fr::available(g_layout, static_cast<size_t>(f))) return {};
    const std::string& why = fr::is_height(static_cast<size_t>(f)) ? T.why_height : T.why_live;
    return why.empty() ? "this game build's layout does not prove the field's place" : why;
}

void t_check(const FogFields& fields, std::map<std::string, std::string>* refused) { planned(fields, refused); }

uint64_t t_publish(const FogFields& fields, uint64_t world, std::map<std::string, std::string>* refused) {
    fr::Plan p = planned(fields, refused);
    std::shared_ptr<fr::Snapshot> s = p.snap.build(world);
    if (same(T.last.get(), *s)) return T.last ? T.last->seq : 0;
    std::string owned;
    for (size_t f = 0; f < fr::kFields; ++f)
        if (s->fields[f].owned) owned += std::string(owned.empty() ? "" : ", ") + fr::field_name(f);
    const uint64_t seq = g_channel.publish(s);
    T.last = std::move(s);
    LOGI("live fog: snapshot %llu for world %llu: %s", static_cast<unsigned long long>(seq), static_cast<unsigned long long>(world),
         owned.empty() ? "Kiln owns no fog field (the game's values come back)" : ("Kiln owns " + owned).c_str());
    return seq;
}

void t_progress(uint64_t* published, uint64_t* read) {
    if (published) *published = g_channel.seq();
    if (read) *read = g_renderer.board().read().seq;
}

const FogLiveHooks kHooks = {&t_refusal, &t_check, &t_publish, &t_progress};
[[maybe_unused]] const bool g_installed = (g_fog_live = &kHooks, true);

}  // namespace
}  // namespace kc
