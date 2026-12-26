// SPDX-License-Identifier: MIT
// gate: binder creatureState (since mod API 0.2.80 (0.2.0-dev.33.37): where in its clip a creature is: guarded reads of its animation instance and graph; nothing is written)
// kiln.creatures: graph_time_get and graph_screen_time_get (kiln_creatures.h "where in its clip"; sigdb
// creatures.animation_time; docs/re/animation-graph-time.md). The walk is anim_time.h's; here are the two worlds, the
// threads, the creature, and this build's offsets.
//
// Nothing runs until a mod asks: no hook, no stage, no subscription, nothing kept per creature. The first call reads the
// build's offsets (sigdb's constants and the game's reflection) once; every call after it reads its way down the
// creature's graph, some 15 values a node.
//
// Threads: the server's call on the tick thread, the screen's on the client world's thread, both between world steps: the
// game evaluates graphs as jobs, and a world's step waits for them, so the numbers are whole there. Inside a program they
// may be in the middle of being written: KILN_CLIP_TIME_INSIDE_STEP. So it is in other code that stands on the thread while
// the step runs (a handler of a game function): there the walk itself sees the running evaluation. For a player who plays
// alone or hosts those are two threads, and the gate lets the game's entity map find through on the tick thread only, so
// both calls read the creature's record themselves (record_read.h). The two lookups they do call (GetComponent, a
// component's number) may be called on any thread.
#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstring>
#include <iterator>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "anim_time.h"
#include "internal.h"
#include "record_read.h"
#include "services/kiln_assets.h"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"

namespace kcr {

namespace {

constexpr char kRow[] = "creatures.animation_time";
constexpr char kGraphs[] = "keen::anim_graph::runtime_graph::";
constexpr char kGraphResource[] = "keen::anim_graph::runtime_graph::AnimationGraphResource2_0";
constexpr char kNodeTypes[] = "keen::anim_graph::runtime_graph::AnimationNodeType";
constexpr uint32_t kGraphTemplate = ecs_hash("AnimationGraphResourceComponent2");

// The two sides' names of a creature's graph and of what that graph is asked for.
struct Side {
    uint32_t graph, input;
    const char* input_type;
};
constexpr Side kServer{ecs_hash("ServerAnimationGraphComponent2"), ecs_hash("ServerAnimationGraphInput"),
                       "keen::ecs::ServerAnimationGraphInput"};
constexpr Side kScreen{ecs_hash("AnimationGraphComponent2"), ecs_hash("ClientAnimationGraphInput"),
                       "keen::ecs::ClientAnimationGraphInput"};

// This build, read once at the first call.
struct Build {
    bool ok = false;
    anim_time::Layout L;
    record_read::Layout records;
    uint32_t guid = 0;                              // AnimationGraphResourceComponent2.animationGraph
    int64_t state_server = -1, state_screen = -1;  // animationStateId of each side's input; -1: not read here
    const KilnAssetsApi* assets = nullptr;
};

std::mutex g_mu;  // the first call's reading of the build, and what has been logged
Build g_build;
std::atomic<bool> g_built{false};
std::vector<const char*> g_said;  // checks that failed and were logged, once each
std::atomic<const KilnWorldApi*> g_world_table{nullptr};

const char* read_build(Build& b, std::string* why) {
    if (!g_api->feature(kstr(kRow))) return "this game build's animation graph is not mapped";
    if (!F.slots) return "creature templates are not read on this build (creatures.slots)";
    if (!F.reflection) return "the game's reflection is not read on this build (creatures.reflection)";

    anim_time::Layout& L = b.L;
    uint32_t node_count = 0;
    const struct {
        const char* name;
        uint32_t* to;
    } constants[] = {
        {"anim/sys.generations", &L.sys_generations}, {"anim/sys.instances", &L.sys_instances},
        {"anim/instance.stride", &L.stride},          {"anim/instance.states", &L.states},
        {"anim/instance.nodes", &L.nodes},            {"anim/instance.updates", &L.updates},
        {"anim/instance.force_loop", &L.force_loop},  {"anim/node.stamp", &L.stamp},
        {"anim/map.bits", &L.map_bits},
        {"anim/map.cap", &L.map_cap},                 {"anim/map.keys", &L.map_keys},
        {"anim/map.values", &L.map_values},           {"anim/map.count", &L.map_count},
        {"anim/nodeval.def", &L.value_def},           {"anim/nodeval.state", &L.value_state},
        {"anim/clip.time", &L.clip_time},             {"anim/blend.share", &L.blend_share},
        {"anim/blend.weight", &L.blend_weight},       {"anim/blend.lower", &L.blend_lower},
        {"anim/blend.upper", &L.blend_upper},         {"anim/machine.current", &L.machine_current},
        {"anim/machine.transitions", &L.transitions}, {"anim/select.value", &L.select_value},
        {"anim/transition.count", &L.transition_count}, {"anim/transition.stride", &L.transition_stride},
        {"anim/transition.order", &L.transition_order}, {"anim/graph.root", &L.root},
        {"anim/graph.nodes", &L.node_defs},           {"anim/graph.node_count", &node_count},
        {"anim/node.type", &L.type},                  {"anim/clipdef.duration", &L.clip_duration},
        {"anim/clipdef.loop", &L.clip_loop},          {"anim/clipdef.loop_mode", &L.clip_loop_mode},
        {"anim/select.inputs", &L.select_inputs},
    };
    for (const auto& c : constants) {
        int64_t v = 0;
        if (g_api->constant(kstr(c.name), &v) != KILN_OK || v < 0 || v > 0x100000) {
            *why = std::string(c.name) + " did not resolve";
            return why->c_str();
        }
        *c.to = static_cast<uint32_t>(v);
    }
    if (node_count != L.node_defs + 4 || L.transition_count > 64) return "the offsets sigdb read do not fit each other";
    // The entity map is the same kind of map as a graph's node map, so where one keeps its bits and keys the other does too;
    // the two fields creatures.slots reads of the entity map itself have to agree with that.
    const kcr::Layout& own = kcr::L;
    if (own.map_cap != static_cast<int64_t>(L.map_cap) || own.map_values != static_cast<int64_t>(L.map_values))
        return "the entity map and the graph's node map are laid out differently";
    const auto at = [](int64_t offset) { return static_cast<uint64_t>(offset); };  // creatures.slots is on: all resolved
    b.records = {.storage = at(own.world_storage), .entities = at(own.entity_map),
                 .bits = L.map_bits, .cap = L.map_cap, .keys = L.map_keys, .values = L.map_values,
                 .archetype = at(own.rec_archetype), .chunk = at(own.rec_chunk), .index = at(own.rec_index),
                 .columns = at(own.tpl_columns)};

    uintptr_t types = 0;
    if (!seh_type_by_hash(fnv1a(kNodeTypes), &types) || !types) return "the game's reflection has no animation node types";
    const auto type_number = [types](const char* name, int64_t* n) { return enum_value(types, name, n); };
    const auto field = [](const char* definition, const char* name, uint32_t* offset) {
        TypeInfo t;
        std::string err;
        uint32_t size = 0;
        return type_info(std::string(kGraphs) + definition, &t, &err) && field_layout(t, name, offset, &size);
    };
    const auto size_of = [](const char* type, uint32_t* bytes) {
        TypeInfo t;
        std::string err;
        if (!type_info(std::string(kGraphs) + type, &t, &err)) return false;
        *bytes = t.size;
        return true;
    };
    const char* what = nullptr;
    if (!anim_time::bind(L, type_number, field, size_of, &what)) {
        *why = std::string("the game's reflection does not fit its code: ") + (what ? what : "?");
        return why->c_str();
    }

    TypeInfo t;
    std::string err;
    uint32_t size = 0;
    if (!type_info("keen::ecs::AnimationGraphResourceComponent2", &t, &err) || !field_layout(t, "animationGraph", &b.guid, &size) ||
        size != 16)
        return "the creature's graph component is not in the game's reflection";
    // What the graph is asked for is told beside the time, where it reads; the time does not rest on it.
    for (const auto& [side, at] : {std::pair{&kServer, &b.state_server}, std::pair{&kScreen, &b.state_screen}}) {
        uint32_t offset = 0;
        if (type_info(side->input_type, &t, &err) && field_layout(t, "animationStateId", &offset, &size) && size == 4) *at = offset;
    }

    b.assets = static_cast<const KilnAssetsApi*>(g_api->service(kstr(KILN_ASSETS_SERVICE), KILN_ASSETS_VERSION));
    if (!b.assets || b.assets->header.size < offsetof(KilnAssetsApi, resource_data) + sizeof(b.assets->resource_data) ||
        !b.assets->resource_data)
        return "kiln.assets is not here to read the creature's graph";
    return nullptr;
}

const Build& build() {
    if (g_built.load(std::memory_order_acquire)) return g_build;
    std::lock_guard lock(g_mu);
    if (g_built.load(std::memory_order_relaxed)) return g_build;
    std::string text;
    const char* why = read_build(g_build, &text);
    g_build.ok = !why;
    if (why) {
        KC_W("animation time: off on this build: %s", why);
        const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
        // (where sigdb's own names did not resolve, the row already says which)
        if (g_api->feature(kstr(kRow)) && caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) &&
            caps->report)
            caps->report(g_owner, kstr(kRow), KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, kstr(why));
    }
    g_built.store(true, std::memory_order_release);
    return g_build;
}

bool inside_program() {
    const KilnWorldApi* w = g_world_table.load(std::memory_order_acquire);
    if (!w) {
        w = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
        g_world_table.store(w, std::memory_order_release);
    }
    return w && w->header.size >= offsetof(KilnWorldApi, in_program) + sizeof(w->in_program) && w->in_program && w->in_program();
}

struct Guarded {
    bool operator()(uintptr_t address, void* out, size_t n) const {
        return address && seh_read(reinterpret_cast<const void*>(address), out, n);
    }
};

void say_unreadable(const char* check, KilnEntity e) {
    std::lock_guard lock(g_mu);
    for (const char* said : g_said)
        if (std::strcmp(said, check) == 0) return;
    g_said.push_back(check);
    KC_W("animation time: creature %u did not read (check '%s'); such calls answer 'unreadable'", e, check);
}

// The graph the creature's template names, by the template's own slot: reads, and one lookup of the component's number.
bool graph_key(uintptr_t w, uintptr_t record, const Build& b, KilnAssetKey* key) {
    constexpr Guarded read{};
    uintptr_t registry = 0, slot = 0, value = 0;
    uint16_t type = 0;
    if (!read(w + b.records.storage, &registry, sizeof registry) || !registry ||
        !seh_component_index(reinterpret_cast<void*>(registry + static_cast<uintptr_t>(L.tpl_map)), kGraphTemplate, &type) ||
        !record_read::template_slot(read, b.records, record, type, &slot) || !slot || !read(slot, &value, sizeof value) ||
        !value || !read(value + b.guid, key->guid, sizeof key->guid))
        return false;
    key->type = fnv1a(kGraphResource);
    key->part = 0;
    return std::any_of(std::begin(key->guid), std::end(key->guid), [](uint8_t c) { return c != 0; });
}

void read_time(uintptr_t w, KilnEntity e, const Build& b, const Side& side, int64_t state_at, KilnCreatureClipTime* out) {
    const uintptr_t record = record_read::record_of(Guarded{}, b.records, w, e);
    if (!record) {
        out->status = KILN_CLIP_TIME_NO_CREATURE;
        return;
    }
    void* p = nullptr;
    uint32_t n = 0;
    if (state_at >= 0 && seh_component(w, side.input, e, &p, &n) && static_cast<uint64_t>(state_at) + sizeof out->state <= n)
        seh_read(static_cast<const uint8_t*>(p) + state_at, &out->state, sizeof out->state);
    uint32_t handle = 0;
    KilnAssetKey key{};
    const void* data = nullptr;
    size_t size = 0;
    if (!seh_component(w, side.graph, e, &p, &n) || n < sizeof handle || !seh_read(p, &handle, sizeof handle) || !handle ||
        !graph_key(w, record, b, &key) || b.assets->resource_data(&key, &data, &size) != KILN_OK || !data) {
        out->status = KILN_CLIP_TIME_NO_GRAPH;
        return;
    }
    const uintptr_t sys = g_api->singleton(w, kstr("AnimationGraphSystem"));
    const anim_time::Answer a =
        sys ? anim_time::time_of(b.L, Guarded{}, sys, handle, reinterpret_cast<uintptr_t>(data), size)
            : anim_time::unreadable("system");
    out->status = a.status;
    out->flags = a.flags;
    if (a.status == KILN_CLIP_TIME_KNOWN) {
        out->share = a.share;
        out->node = a.node;
        if (a.flags & KILN_CLIP_TIME_F_LENGTH) out->length = a.length;
    } else {
        out->flags = 0;
        if (a.status == KILN_CLIP_TIME_UNREADABLE) say_unreadable(a.check ? a.check : "?", e);
    }
}

// False: nothing to fill.
bool clear(KilnEntity e, KilnCreatureClipTime* out) {
    if (!e || !out || out->size < sizeof *out) return false;
    out->status = KILN_CLIP_TIME_UNKNOWN;
    out->share = out->length = 0;
    out->state = out->node = out->flags = 0;
    return true;
}

}  // namespace

KilnResult KILN_CALL graph_time_get_api(KilnEntity e, KilnCreatureClipTime* out) {
    if (!clear(e, out)) return KILN_ERR_INVALID_ARGUMENT;
    if (inside_program()) {
        out->status = KILN_CLIP_TIME_INSIDE_STEP;
        return KILN_OK;
    }
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const Build& b = build();
    const uintptr_t w = world();
    if (!b.ok) out->status = KILN_CLIP_TIME_UNAVAILABLE;
    else if (!w) out->status = KILN_CLIP_TIME_NO_CREATURE;
    else read_time(w, e, b, kServer, b.state_server, out);
    return KILN_OK;
}

KilnResult KILN_CALL graph_screen_time_get_api(KilnEntity e, KilnCreatureClipTime* out) {
    if (!clear(e, out)) return KILN_ERR_INVALID_ARGUMENT;
    if (g_api->size < offsetof(KilnApi, on_world_thread) + sizeof(g_api->on_world_thread) || !g_api->side || !g_api->world ||
        !g_api->on_world_thread || g_api->side() != KILN_SIDE_CLIENT) {
        out->status = KILN_CLIP_TIME_UNAVAILABLE;  // only a game client draws creatures
        return KILN_OK;
    }
    if (inside_program()) {
        out->status = KILN_CLIP_TIME_INSIDE_STEP;
        return KILN_OK;
    }
    if (!g_api->on_world_thread(KILN_WORLD_CLIENT)) return KILN_ERR_WRONG_THREAD;
    const Build& b = build();
    const uintptr_t w = g_api->world(KILN_WORLD_CLIENT);
    if (!b.ok) out->status = KILN_CLIP_TIME_UNAVAILABLE;
    else if (!w) out->status = KILN_CLIP_TIME_NO_CREATURE;
    else read_time(w, e, b, kScreen, b.state_screen, out);
    return KILN_OK;
}

void anim_time_reset_for_test() {
    std::lock_guard lock(g_mu);
    g_build = Build{};
    g_built.store(false, std::memory_order_release);
    g_world_table.store(nullptr, std::memory_order_release);
    g_said.clear();
}

}  // namespace kcr
