// SPDX-License-Identifier: MIT
// gate: binder worldState (kiln.build's room for animated bodies: kiln.bodies, the hook, the reads; lab debug commands)
// body_store.h has the why and the portable half; docs/re/build.md §20 what was read in the game. This file:
//   - kiln.bodies: who asks (kiln.playeranim for a mod's player and villager states, kiln.assets for a mod's own animation
//     graphs, the limits registry for a value above the game's), and the reads.
//   - Nothing asks: nothing is hooked, nothing in the game's memory is read or written.
//   - Something asks: the creation of a world's animated bodies (build/AnimatedBodiesCreate) is hooked. Before it runs, the
//     heap it is made in becomes a grown heap of the shared registry (store_growth.h, StoreKind::Bodies) and the number of
//     places may be raised in the parameters; after it, the parameters are as they were.
//   - A store that is open when the first one asks stays the game's until that world is left.
// Lock order as the registry's: g_reg_mu -> slot.grow_mu -> [self + tlsf.spinlock]. g_mu (who asks) is taken alone.

#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <sstream>
#include <string>
#include <string_view>
#include <vector>

#include "body_store.h"
#include "game_functions/build.g.h"
#include "internal.h"
#include "nlohmann/json.hpp"
#include "services/kiln_bodies.h"
#include "store_growth.h"

namespace kb {
namespace {
namespace gf = kiln::gate::functions;
namespace bd = kb::bodies;
using bd::World;
using namespace kb::vstore_dyn;

static_assert(static_cast<int>(World::Server) == KILN_WORLD_SERVER && static_cast<int>(World::Prediction) == KILN_WORLD_PREDICTION &&
              static_cast<int>(World::Client) == KILN_WORLD_CLIENT);

constexpr uint64_t kFullLogIntervalMs = 10000ULL;
constexpr uint64_t kBudgetCacheMs = 2000ULL;

std::mutex g_install_mu;  // one install; never held while the hook runs
bool g_tried = false;     // under g_install_mu

std::mutex g_mu;  // who asks, and why it is off
std::vector<bd::Source> g_sources;
bd::Ask g_ask{};
std::string g_why;
std::atomic<int32_t> g_state{KILN_BODIES_GAME};
std::atomic<bool> g_needed{false};  // something asks now

bd::Offsets g_boff{};  // written before the hook is subscribed

const Offsets& off() noexcept { return store_growth_offsets(); }
bool is_client() noexcept { return g_api && g_api->side && g_api->side() != KILN_SIDE_SERVER; }
bool read_game(uintptr_t at, void* out, size_t n) noexcept { return seh_copy(out, reinterpret_cast<const void*>(at), n); }
unsigned long long mib(uint64_t bytes) noexcept { return static_cast<unsigned long long>(bytes >> 20); }

// Per slot, beside the engine's state. Indexed as the registry's slots; reset as the slot closes.
struct Notes {
    std::atomic<void*> system{nullptr};  // the game's store object, once it is made
    std::atomic<void*> slots{nullptr};
    std::mutex records;  // only for readers and the first structural free
    std::atomic<uint64_t> asked{0};
    std::atomic<unsigned> events{0};
    std::atomic<uint8_t> world{0};
    std::atomic<uint32_t> order{0};      // the newest of two stores of one world (a world switch)
    std::atomic<bool> near_full_said{false};
    std::atomic<uint32_t> refused{0};
};
std::array<Notes, kMaxTrackedInstances> g_notes{};
std::atomic<uint32_t> g_order{0};
constexpr unsigned kCheck = 1, kGrew = 2, kReserve = 4, kDenied = 8;
std::atomic<bool> g_pending{false};
std::array<std::atomic<bool>, bd::kWorlds> g_attach_said{};

Notes& notes_of(const InstanceSlot& st) noexcept { return g_notes[store_growth_index(st)]; }
World world_of(const InstanceSlot& st) noexcept { return static_cast<World>(notes_of(st).world.load(std::memory_order_acquire)); }

void refresh_needed_locked() noexcept {
    g_needed.store(!g_sources.empty() || g_ask.bytes || g_ask.places, std::memory_order_release);
}

bd::Contents contents_of(InstanceSlot& st, void* alloc, uint32_t sample = UINT32_MAX) {
    std::lock_guard lock(notes_of(st).records);
    const auto system = reinterpret_cast<uintptr_t>(notes_of(st).system.load(std::memory_order_acquire));
    if (!system) return {};
    return bd::contents(system, g_boff, bd::ranges_of(st, alloc, off(), &store_growth_yield), read_game, sample);
}

// "in use: 12 on graph ...; states and graphs of: ...", for the lines about a store that fills.
std::string inside_text(InstanceSlot& st, void* alloc) {
    std::vector<bd::Source> sources;
    bd::Ask ask;
    {
        std::lock_guard<std::mutex> lock(g_mu);
        sources = g_sources;
        ask = g_ask;
    }
    const bd::Contents c = contents_of(st, alloc, 256);
    std::string s = c.ok ? std::to_string(c.bodies) + " of " + std::to_string(c.places) + " places taken, sample of up to 256: " + bd::kinds_text(c.kinds, sources)
                         : std::string("its bodies could not be read");
    if (const std::string from = bd::sources_text(sources, ask); !from.empty()) s += ". More room was asked for by " + from;
    return s;
}

// Only publish bits on allocator threads. Sample the peak under the allocator lock on the next tick.
void report_pending() noexcept {
    if (!g_pending.exchange(false, std::memory_order_acq_rel)) return;
    for (size_t i = 0; i < g_notes.size(); ++i) {
        Notes& n = g_notes[i];
        if (!n.events.load(std::memory_order_acquire)) continue;
        InstanceSlot& st = store_growth_slot(i);
        void* a = st.alloc_ptr.load(std::memory_order_acquire);
        SlotPin pin;
        if (!pin.acquire(st, a) || st.kind != StoreKind::Bodies || !n.system.load()) continue;
        const unsigned events = n.events.exchange(0);
        if (!events) continue;
        try {
            const auto stats = snapshot_stats(a, off(), &store_growth_yield);
            const char* label = bd::world_label(world_of(st));
            const bool near_full = bd::nearly_full(stats.peak_used_bytes, st.primary_size) && !n.near_full_said.exchange(true);
            bool full = false;
            if (events & kDenied) {
                const uint64_t now = GetTickCount64();
                std::lock_guard lock(st.grow_mu);
                if (!st.last_exhausted_log_ms || now - st.last_exhausted_log_ms >= kFullLogIntervalMs) {
                    st.last_exhausted_log_ms = now;
                    full = true;
                }
            }
            if (events & kGrew)
                logf(events & kReserve ? KILN_LOG_WARN : KILN_LOG_INFO,
                     "animated bodies (%s): %llu MiB added in %u piece(s) so far%s", label,
                     mib(st.extra_pool_bytes.load()), st.extra_pool_count.load(),
                     events & kReserve ? ", including an emergency piece from the machine's reserve" : "");
            if (near_full || full)
                logf(full ? KILN_LOG_WARN : KILN_LOG_INFO,
                     "animated bodies (%s): peak %s MiB, game heap %llu MiB, %u requests refused%s. %s", label,
                     bd::tenths_of_mib(stats.peak_used_bytes).c_str(), mib(st.primary_size), n.refused.load(),
                     full ? ". A failed allocation can stop animation or end the game" : "", inside_text(st, a).c_str());
        } catch (...) {
        }
    }
}

// The heap's own name (its TLSF heap's InlineString<64>); empty when unreadable.
std::string name_of(const void* alloc) {
    const auto* a = static_cast<const uint8_t*>(alloc);
    const char* text = nullptr;
    uint64_t len = 0;
    char buf[64];
    if (!seh_copy(&text, a + off().tlsf_heap + off().heap_name_ptr, sizeof text) ||
        !seh_copy(&len, a + off().tlsf_heap + off().heap_name_len, sizeof len) || !text || len == 0 || len > sizeof buf ||
        !seh_copy(buf, text, static_cast<size_t>(len)))
        return {};
    return std::string(buf, static_cast<size_t>(len));
}

// ---- build/AnimatedBodiesCreate ----
// Callers own a stack parameter block. A nested creation cannot consume the outer restore.
struct Creating {
    void* alloc = nullptr;
    uint32_t order = 0;
    bd::Raised raised{};
};
thread_local Creating t_creating;
thread_local unsigned t_depth = 0;

// The constructor ignores the result of record initialization. While this heap is private, try
// the array with space for the system, generation, slot and pointer arrays. Keep only the pool.
bool room_for_places(InstanceSlot& st, void* alloc, uint64_t count) noexcept {
    if (snapshot_stats(alloc, off(), &store_growth_yield).live_alloc_count) return false;
    const size_t bytes = count * (static_cast<size_t>(g_boff.record_size) + 16) + 65536;
    StoreOps ops{};
    bd::BodyOps<StoreOps> normal{ops};
    const auto trial = dynamic_alloc_impl(st, alloc, bytes, 16, kFlagAllowNull, 0, off(), Config{}, normal);
    if (!trial.ptr) return false;
    bd::free(st, alloc, trial.ptr, 0, off(), ops);
    return true;
}

void before_create(void* params) {
    if (t_depth++ != 0) return;
    t_creating = {};
    if (!params || !g_needed.load(std::memory_order_acquire)) return;
    const auto* p = static_cast<const uint8_t*>(params);
    void* alloc = nullptr;  // kiln-game-value: kept: the parameters' first member is the allocator the store is made in (read by the function's first instructions on both newest builds)
    uint8_t type = 0xff;
    World world{};
    if (!seh_copy(&alloc, p, sizeof alloc) || !seh_copy(&type, p + g_boff.params_type, sizeof type) || !alloc ||
        !bd::world_of(type, world))
        return;
    const auto stock = static_cast<uint64_t>(g_boff.heap[static_cast<size_t>(world)]);
    uint64_t size = 0;
    (void)seh_copy(&size, static_cast<const uint8_t*>(alloc) + off().tlsf_primary_size, sizeof size);
    const std::string name = name_of(alloc);
    if (size != stock || name != bd::heap_name(world)) {
        KB_W("animated bodies (%s): the game's own memory stays (heap \"%s\" of %llu MiB, expected \"%s\" of %llu MiB)",
             bd::world_label(world), name.c_str(), mib(size), std::string(bd::heap_name(world)).c_str(), mib(stock));
        return;
    }
    const char* why = nullptr;
    switch (store_growth_attach(alloc, alloc, StoreKind::Bodies, world == World::Server ? StoreSide::Server : StoreSide::Client, stock)) {
        case StoreAttach::Attached: break;
        case StoreAttach::Tracked: why = "this memory is already watched"; break;
        case StoreAttach::BadState: why = "unexpected heap state"; break;
        case StoreAttach::BadVtable: why = "its allocator's vtable is not the expected 5 slots"; break;
        case StoreAttach::VtableMismatch: why = "another allocator vtable than the other grown stores'"; break;
        case StoreAttach::Full: why = "the registry of grown heaps is full"; break;
        case StoreAttach::WriteFailed: why = "could not set its allocator"; break;
    }
    SlotPin pin;
    InstanceSlot* st = why ? nullptr : store_growth_pin(alloc, pin);
    if (!st) {
        KB_W("animated bodies (%s): the game's own memory stays (%s)", bd::world_label(world), why ? why : "it closed");
        return;
    }
    bd::Ask ask;
    std::string from;
    {
        std::lock_guard<std::mutex> lock(g_mu);
        ask = g_ask;
        from = bd::sources_text(g_sources, g_ask);
    }
    Notes& notes = notes_of(*st);
    notes.world.store(static_cast<uint8_t>(world), std::memory_order_release);
    t_creating.order = g_order.fetch_add(1, std::memory_order_relaxed) + 1;
    notes.order.store(t_creating.order, std::memory_order_release);
    notes.asked.store(world == World::Prediction ? 0 : ask.bytes);
    {
        std::lock_guard<std::mutex> lock(st->grow_mu);
        st->next_step = bd::first_step(world == World::Prediction ? 0 : ask.bytes, stock);
    }
    t_creating.alloc = alloc;
    if (world != World::Prediction && ask.places > static_cast<uint64_t>(g_boff.count)) {
        uint64_t now = 0;
        const uint64_t spare = store_growth_os_budget(0).safe_headroom;
        if (seh_copy(&now, p + g_boff.params_count, sizeof now)) {
            const uint64_t count = bd::places_for(world, now, g_boff.count, ask.places, g_boff.record_size, spare);
            if (count > now && room_for_places(*st, alloc, count))
                t_creating.raised = bd::raise_places(params, g_boff, world, ask, spare);
        }
        if (t_creating.raised.at)
            KB_I("animated bodies (%s): %u places instead of %lld (limits.animatedBodies)", bd::world_label(world),
                 std::min(ask.places, bd::kMaxPlaces), static_cast<long long>(g_boff.count));
        else
            KB_W("animated bodies (%s): keeping the game's %lld places. Could not verify room for %u (limits.animatedBodies)",
                 bd::world_label(world), static_cast<long long>(g_boff.count), ask.places);
    }
    const bool first = !g_attach_said[static_cast<size_t>(world)].exchange(true, std::memory_order_acq_rel);
    logf(first ? KILN_LOG_INFO : KILN_LOG_DEBUG,
         "animated bodies (%s): Kiln adds memory when the game's own %llu MiB are full (asked for by %s)", bd::world_label(world),
         mib(stock), from.c_str());
}

void after_create(void* system, bool made) noexcept {
    if (!t_depth || --t_depth != 0) return;
    Creating c = t_creating;
    t_creating = {};
    bd::put_back(c.raised);
    if (!c.alloc || !made || !system) return;
    SlotPin pin;
    InstanceSlot* st = store_growth_pin(c.alloc, pin);
    if (!st || st->kind != StoreKind::Bodies) return;
    Notes& n = notes_of(*st);
    if (n.order.load() != c.order) return;
    void* slots = nullptr;
    if (!seh_copy(&slots, static_cast<uint8_t*>(system) + g_boff.records + g_boff.records_slots, sizeof slots) || !slots) return;
    n.slots.store(slots, std::memory_order_release);
    n.system.store(system, std::memory_order_release);
    if (n.events.load()) g_pending.store(true, std::memory_order_release);
}

// ---- install: when the first one asks ----
bool enabled_in_config() {
    char path[1024];
    size_t len = 0;
    if (!g_api->path || g_api->path(KILN_PATH_CONFIG, path, sizeof path, &len) != KILN_OK || len >= sizeof path) return true;
    std::ifstream file(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(path), len)) / "build.json");
    if (!file) return true;
    const auto doc = nlohmann::json::parse(file, nullptr, false);
    return !(doc.is_object() && doc.contains("bodyStoreDynamic") && doc["bodyStoreDynamic"].is_boolean() &&
             !doc["bodyStoreDynamic"].get<bool>());
}

bool resolve_offsets() noexcept {
    auto cst = [](const char* name, int64_t& dst) noexcept { return g_api->constant && g_api->constant(kstr(name), &dst) == KILN_OK; };
    bool ok = cst("build/bodies.params_type", g_boff.params_type) && cst("build/bodies.params_count", g_boff.params_count) &&
              cst("build/bodies.records", g_boff.records) && cst("build/bodies.records_data", g_boff.records_data) &&
              cst("build/bodies.records_count", g_boff.records_count) && cst("build/bodies.records_slots", g_boff.records_slots) &&
              cst("build/bodies.record_size", g_boff.record_size) && cst("build/bodies.record_graph", g_boff.record_graph) &&
              cst("build/bodies.count", g_boff.count) && cst("build/bodies.server_heap", g_boff.heap[0]);
    if (ok && is_client())
        ok = cst("build/bodies.prediction_heap", g_boff.heap[1]) && cst("build/bodies.client_heap", g_boff.heap[2]);
    return ok && g_boff.valid(is_client());
}

bool qualified_build() noexcept {
    return g_api && g_api->feature && g_api->feature(kstr("qualified/build.body_store_dynamic")) &&
           (!is_client() || g_api->feature(kstr("qualified/build.body_store_display"))) && resolve_offsets() &&
           gf::build::animatedBodiesCreate::is_resolved();
}

// Why it stays off, "" when the hook is in.
std::string install() {
    if (!g_api) return "Kiln has not started";
    if (!enabled_in_config()) return "it is off in kiln/config/build.json (bodyStoreDynamic)";
    if (!qualified_build()) return "Kiln has not measured this game build's animated bodies";
    const char* why = nullptr;
    if (!store_growth_install(&why)) return why ? why : "grown heaps are unavailable";
    auto after = gf::build::animatedBodiesCreate::after(
        g_owner,
        [](gf::build::animatedBodiesCreate::AfterEvent& ev) {
            const bool made = !ev.unwinding() && !ev.cancelled();
            after_create(made ? ev.result() : nullptr, made);
        },
        0, 0, "build/AnimatedBodiesCreate");
    if (!after) return "the game's function could not be hooked (build/AnimatedBodiesCreate)";
    auto before = gf::build::animatedBodiesCreate::before(
        g_owner,
        [](gf::build::animatedBodiesCreate::BeforeEvent& ev) {
            try {
                before_create(ev.params);
            } catch (...) {
            }
        },
        0, 0, "build/AnimatedBodiesCreate");
    if (!before) return "the game's function could not be hooked (build/AnimatedBodiesCreate)";
    (void)after.detach();
    (void)before.detach();
    KilnHandle tick = 0;
    if (!g_api->subscribe_world_tick ||
        g_api->subscribe_world_tick(g_owner, is_client() ? KILN_WORLD_CLIENT : KILN_WORLD_SERVER, KILN_TICK_POST,
                                    [](const KilnTickInfo*, void*) { report_pending(); }, nullptr, &tick) != KILN_OK)
        KB_W("animated bodies: could not subscribe to world ticks for memory reports");
    return {};
}

void ensure_on(bool check_only = false) {
    std::lock_guard<std::mutex> one(g_install_mu);
    if (g_tried || (check_only && qualified_build())) return;
    g_tried = true;
    std::string why;
    try {
        why = install();
    } catch (...) {
        why = "unexpected exception during install";
    }
    std::string from;
    {
        std::lock_guard<std::mutex> lock(g_mu);
        g_why = why;
        from = check_only ? "a limits edit" : bd::sources_text(g_sources, g_ask);
    }
    g_state.store(why.empty() ? KILN_BODIES_ON : KILN_BODIES_OFF, std::memory_order_release);
    if (why.empty())
        KB_I("animated bodies: worlds made from now on get more memory when they need it (asked for by %s)", from.c_str());
    else
        KB_W("animated bodies: the game's own fixed memory stays although %s asked for more: %s", from.c_str(), why.c_str());
}

// ---- kiln.bodies ----
// The newest open store of a world, pinned; its allocator in *alloc.
InstanceSlot* pin_world(World world, SlotPin& pin, void*& alloc) noexcept {
    size_t best = kMaxTrackedInstances;
    uint32_t order = 0;
    for (size_t i = 0; i < kMaxTrackedInstances; ++i) {
        InstanceSlot& slot = store_growth_slot(i);
        void* a = slot.alloc_ptr.load(std::memory_order_acquire);
        SlotPin probe;
        if (!probe.acquire(slot, a) || slot.kind != StoreKind::Bodies || world_of(slot) != world || !g_notes[i].system.load()) continue;
        const uint32_t o = g_notes[i].order.load(std::memory_order_acquire);
        if (best == kMaxTrackedInstances || o > order) best = i, order = o;
    }
    if (best == kMaxTrackedInstances) return nullptr;
    InstanceSlot& slot = store_growth_slot(best);
    alloc = slot.alloc_ptr.load(std::memory_order_acquire);
    return pin.acquire(slot, alloc) && slot.kind == StoreKind::Bodies && world_of(slot) == world &&
                   g_notes[best].order.load() == order && g_notes[best].system.load() ? &slot : nullptr;
}

KilnResult put_text(const std::string& s, char* out, size_t capacity, size_t* out_len) noexcept {
    if (out_len) *out_len = s.size();
    if (!out || capacity < s.size()) return s.empty() ? KILN_OK : KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(out, s.data(), s.size());
    return KILN_OK;
}

int32_t KILN_CALL api_state() {
    const int32_t state = g_state.load(std::memory_order_acquire);
    return state == KILN_BODIES_ON && !g_needed.load(std::memory_order_acquire) ? KILN_BODIES_GAME : state;
}

KilnResult KILN_CALL api_why(char* out, size_t capacity, size_t* out_len) {
    try {
        std::string s;
        {
            std::lock_guard<std::mutex> lock(g_mu);
            s = g_why;
        }
        return put_text(s, out, capacity, out_len);
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL api_store(uint32_t world, KilnBodiesStore* out) {
    if (!out || out->size < sizeof(KilnBodiesStore) || world >= bd::kWorlds) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    *out = {};
    out->size = size;
    try {
        SlotPin pin;
        void* alloc = nullptr;
        InstanceSlot* st = pin_world(static_cast<World>(world), pin, alloc);
        if (!st) return KILN_OK;
        const AllocatorStatsSnapshot s = snapshot_stats(alloc, off(), &store_growth_yield);
        const bd::Contents c = contents_of(*st, alloc, 0);
        if (!notes_of(*st).system.load()) return KILN_OK;
        out->open = 1;
        out->bodies = c.bodies;
        out->places = c.places;
        out->added_pieces = st->extra_pool_count.load(std::memory_order_acquire);
        out->refused = notes_of(*st).refused.load(std::memory_order_relaxed);
        out->game_bytes = st->primary_size;
        out->room_bytes = st->primary_size + st->extra_pool_bytes.load(std::memory_order_acquire);
        out->used_bytes = s.used_bytes;
        out->peak_bytes = s.peak_used_bytes;
        out->spare_bytes = store_growth_os_budget(kBudgetCacheMs).safe_headroom;
        out->asked_bytes = notes_of(*st).asked.load();
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL api_kinds(uint32_t world, KilnBodiesKind* out, uint32_t capacity, uint32_t* out_count) {
    if (!out_count || world >= bd::kWorlds || (capacity && (!out || out->size < sizeof(KilnBodiesKind)))) return KILN_ERR_INVALID_ARGUMENT;
    *out_count = 0;
    try {
        SlotPin pin;
        void* alloc = nullptr;
        InstanceSlot* st = pin_world(static_cast<World>(world), pin, alloc);
        if (!st) return KILN_ERR_NOT_FOUND;
        const bd::Contents c = contents_of(*st, alloc);
        if (!c.ok) return KILN_ERR_UNAVAILABLE;
        *out_count = static_cast<uint32_t>(c.kinds.size());
        for (uint32_t i = 0; i < capacity && i < c.kinds.size(); ++i) {
            const bd::Kind& k = c.kinds[i];
            KilnBodiesKind& row = out[i];
            row = {static_cast<uint32_t>(sizeof(KilnBodiesKind)), k.count, k.bytes, k.largest, {}};
            std::memcpy(row.graph, k.graph.data(), sizeof row.graph);
        }
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL api_sources(char* out, size_t capacity, size_t* out_len) {
    try {
        auto rows = nlohmann::json::array();
        {
            std::lock_guard<std::mutex> lock(g_mu);
            for (const bd::Source& s : g_sources) rows.push_back({{"mod", s.mod}, {"what", s.what}, {"graph", bd::guid_text(s.graph)}});
        }
        return put_text(rows.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace), out, capacity, out_len);
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL api_want(KilnStr mod, KilnStr what, const uint8_t graph[16]) {
    if (!mod.ptr || !mod.len || !graph) return KILN_ERR_INVALID_ARGUMENT;
    try {
        bd::Source s{std::string(mod.ptr, mod.len), what.ptr ? std::string(what.ptr, what.len) : std::string(), {}};
        std::memcpy(s.graph.data(), graph, s.graph.size());
        {
            std::lock_guard<std::mutex> lock(g_mu);
            if (!bd::set_source(g_sources, s)) return KILN_OK;
            refresh_needed_locked();
        }
        if (!s.what.empty()) ensure_on();
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

KilnResult KILN_CALL api_ask(uint64_t bytes, uint32_t places) {
    try {
        {
            std::lock_guard<std::mutex> lock(g_mu);
            g_ask = {bytes, places};
            refresh_needed_locked();
        }
        // A refused limits edit can arrive with no usable base value. Publish why without
        // installing a hook for a zero request on a supported build.
        ensure_on(!bytes && !places);
        return KILN_OK;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}

const KilnBodiesApi kBodies = {{sizeof(KilnBodiesApi), KILN_BODIES_VERSION}, &api_state, &api_why, &api_store, &api_kinds,
                               &api_sources, &api_want, &api_ask};

// ---- lab debug channel (debug.cpp; tick thread) ----
struct Ballast {
    void* alloc = nullptr;
    uint32_t order = 0;
    std::vector<void*> blocks;
};
Ballast g_ballast;

void debug_store() {
    static constexpr const char* kState[] = {"game", "on", "off"};
    KB_I("build debug: animated bodies %s", kState[std::clamp(api_state(), 0, 2)]);
    for (uint32_t w = 0; w < bd::kWorlds; ++w) {
        KilnBodiesStore s{};
        s.size = sizeof s;
        if (api_store(w, &s) != KILN_OK || !s.open) continue;
        SlotPin pin;
        void* alloc = nullptr;
        InstanceSlot* st = pin_world(static_cast<World>(w), pin, alloc);
        const std::string inside = st ? inside_text(*st, alloc) : std::string();
        KB_I("build debug: animated bodies (%s): used %llu KiB of %llu KiB (the game's %llu KiB, %u piece(s) added), peak %llu KiB, "
             "refused %u, spare %llu MiB; %s",
             bd::world_label(static_cast<World>(w)), static_cast<unsigned long long>(s.used_bytes >> 10),
             static_cast<unsigned long long>(s.room_bytes >> 10), static_cast<unsigned long long>(s.game_bytes >> 10), s.added_pieces,
             static_cast<unsigned long long>(s.peak_bytes >> 10), s.refused, mib(s.spare_bytes), inside.c_str());
    }
}

// Blocks taken from the server world's heap through its own vtable, to fill it without hundreds of bodies; 0 gives them back.
void debug_ballast(uint64_t want_mib) {
    SlotPin pin;
    void* alloc = nullptr;
    InstanceSlot* st = pin_world(World::Server, pin, alloc);
    if (!st) return KB_I("build debug: bodyballast: no store of animated bodies that Kiln watches");
    const TlsfVtable* vt = nullptr;
    if (!seh_copy(&vt, alloc, sizeof vt) || !vt) return KB_I("build debug: bodyballast: unreadable vtable");
    const uint32_t order = notes_of(*st).order.load(std::memory_order_acquire);
    if (g_ballast.alloc != alloc || g_ballast.order != order) g_ballast = {alloc, order, {}};  // a closed world's went with it
    if (want_mib == 0) {
        for (void* p : g_ballast.blocks) vt->free(alloc, p, 0);
        KB_I("build debug: bodyballast: gave back %zu MiB", g_ballast.blocks.size());
        g_ballast.blocks.clear();
        return;
    }
    size_t got = 0;
    while (got < want_mib) {
        void* p = vt->alloc(alloc, static_cast<size_t>(kMiB), 16, kFlagAllowNull | 8, 0);
        if (!p) break;
        g_ballast.blocks.push_back(p);
        ++got;
    }
    KB_I("build debug: bodyballast: took %zu MiB more, holding %zu MiB%s", got, g_ballast.blocks.size(),
         got < want_mib ? " (the store answered null)" : "");
}

}  // namespace

// ---- the shared vtable's Bodies slots (store_growth.h) ----
void* body_store_alloc(InstanceSlot& st, void* self, size_t size, size_t align, uint8_t flags, uint8_t tag) noexcept {
    StoreOps ops{};
    const bd::AllocOutcome r = bd::alloc(st, self, size, align, flags, tag, off(), ops);
    Notes& n = notes_of(st);
    unsigned events = n.near_full_said.load(std::memory_order_relaxed) ? 0 : kCheck;
    if (r.engine.expanded) events |= kGrew;
    if (r.from_reserve) events |= kReserve;
    if (!r.ptr && size && r.engine.deny != PoolDeny::FrozenOrDestroying) {
        n.refused.fetch_add(1, std::memory_order_relaxed);
        events |= kDenied;
    }
    if (events && !n.events.fetch_or(events, std::memory_order_release)) g_pending.store(true, std::memory_order_release);
    return r.ptr;
}

void body_store_free(InstanceSlot& st, void* self, void* ptr, uint8_t tag) noexcept {
    StoreOps ops{};
    Notes& n = notes_of(st);
    if (ptr && (n.slots.load() == ptr || n.system.load() == ptr)) {
        // The slot list is freed before the system, sometimes long before TLSF teardown.
        std::lock_guard lock(n.records);
        n.system.store(nullptr);
        n.slots.store(nullptr);
    }
    bd::free(st, self, ptr, tag, off(), ops);
}

BodyStoreNotes body_store_closing(size_t index) noexcept {
    if (index >= g_notes.size()) return {};
    bd::release_reserve(store_growth_slot(index));  // dynamic_destroy_impl already returned the mappings
    Notes& n = g_notes[index];
    n.slots.store(nullptr);
    n.events.store(0);
    n.system.store(nullptr, std::memory_order_release);
    n.near_full_said.store(false, std::memory_order_relaxed);
    return {n.world.load(std::memory_order_acquire), n.refused.exchange(0, std::memory_order_acq_rel)};
}

void body_store_closed(const DestroyOutcome& out, const BodyStoreNotes& notes) noexcept {
    try {
        KB_I("animated bodies (%s): closed, %s of %llu MiB in use at most, %zu piece(s) given back (%llu MiB)%s",
             bd::world_label(static_cast<World>(notes.world)), bd::tenths_of_mib(out.peak_used_bytes).c_str(),
             mib(out.primary_bytes + out.released_bytes), out.released_pools, mib(out.released_bytes),
             notes.refused ? ". Some allocation requests failed" : "");
    } catch (...) {
    }
}

bool body_store_debug(const std::string& cmd, std::istringstream& in) {
    if (cmd == "bodystore") {
        debug_store();
    } else if (cmd == "bodyballast") {
        uint64_t n = 0;
        in >> n;
        debug_ballast(n);
    } else {
        return false;
    }
    return true;
}

void body_store_install() noexcept {
    if (g_api->register_service(g_owner, kstr(KILN_BODIES_SERVICE), &kBodies) != KILN_OK)
        KB_W("animated bodies: the game's own fixed memory stays (kiln.bodies could not be registered)");
}

}  // namespace kb
