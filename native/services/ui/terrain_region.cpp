// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, mesher records and refresh order)
// gate: binder localRender (client mesher, owned snapshots only)
// gate: raw-function GF continuations and the verified internal render-thread TerrainMarkDirty call.
#include <windows.h>
#include <atomic>
#include <cmath>
#include <cstring>
#include <map>
#include <memory>
#include <mutex>
#include "terrain_region.h"
#include "game_functions/build.g.h"
#include "game_functions/render.g.h"
#include "ui.h"

namespace kui::region {
namespace {
namespace gf = kiln::gate::functions;
using Word = uintptr_t;
struct Region {
    const uint16_t* samples;
    uint64_t count;
    uint32_t extent[3], level;
    int32_t first[3];
    uint32_t padding;
};
struct Batch { const Region* data; uint64_t count; };
struct alignas(16) Box { float lo[4], hi[4]; uint8_t valid, pad[15]; };
// kiln-game-value: sigdb @region/Worker and @region/Span agree on the input record. @region/Box and @region/Children copy the box.
static_assert(sizeof(Region) == 48 && sizeof(Box) == 48 && offsetof(Box, valid) == 32);
using Mark = void (*)(void*, void*, const Box*);
using Process = void (*)(void*);
using Worker = uint8_t (*)(Batch*, void*);
struct Layout {
    Word source{}, other{}, origin{}, pool{}, nodes{}, count{}, stride{};
    Mark mark{};
    const char* passive{};
};

bool resolve(Layout& l) {
    auto field = [](const char* key, Word& result) {
        int64_t value{};
        if (g_api->constant({key, std::strlen(key)}, &value) != KILN_OK || value <= 0 ||
            value >= (1 << 24) || value % 8) return false;
        result = Word(value);
        return true;
    };
    auto same = [](const char* name, Word expected) {
        Word found{};
        return expected && g_api->symbol && g_api->symbol({name, std::strlen(name)}, &found) == KILN_OK && found == expected;
    };
    Word origin{};
    if (!g_api->feature || !g_api->constant || !g_api->feature({"render.terrain_region", 21}) ||
        !g_api->feature({"world.lifecycle", 15}) || !field("region/source", l.source) ||
        !field("region/other", l.other) || l.other == l.source || !field("region/origin", l.origin) ||
        !field("build/world.origin", origin) || origin != l.origin) return false;

    // Observe-only to mods. The service alone can use the game's exact boxed operation,
    // under its own mesher lock, after the one process call. No public GF mode change.
    const auto mark = gf::render::terrainMarkDirty::address();
    if (!g_api->feature({"render.terrain_refresh", 22}))
        l.passive = "This build lacks render.terrain_refresh. Reading passively.";
    else if (!same("region/Process", gf::render::veinProcess::address()))
        l.passive = "The locked process call does not match. Reading passively.";
    else if (!same("region/BoxMark", mark) || !same("region/AllMark", mark) || !same("region/ChildMark", mark))
        l.passive = "The terrain mark calls disagree. Reading passively.";
    else if (!field("region/nodes", l.nodes) || !field("region/count", l.count) || l.count != l.nodes + sizeof(Word) ||
             !field("region/pool", l.pool))
        l.passive = "The mesh pool or root layout could not be verified. Reading passively.";
    // kiln-game-value: sigdb two root loops and the child imul, pinned independently in terrain-region.json.
    else if (!field("region/stride", l.stride) || (l.stride != 0x68 && l.stride != 0x78))
        l.passive = "The terrain node stride is unknown. Reading passively.";
    else l.mark = reinterpret_cast<Mark>(mark);
    return true;
}

// No page query on the hot path. Only copy during the borrowed call. Never hand
// a game address to a reader or follow an identity after the call has returned.
bool copy_from(void* dst, Word base, Word offset, size_t size) {
    if (!base || base > UINTPTR_MAX - offset || size > UINTPTR_MAX - (base + offset)) return false;
    __try { std::memcpy(dst, reinterpret_cast<const void*>(base + offset), size); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
template<class T> bool get(Word base, Word offset, T& value) {
    return copy_from(&value, base, offset, sizeof value);
}
bool valid(const KilnTerrainRequest& r) {
    if (!r.capacity || r.capacity > PTRDIFF_MAX || r.refresh > 1) return false;
    for (int i = 0; i < 3; ++i)
        if (!std::isfinite(r.minimum[i]) || !std::isfinite(r.maximum[i]) || r.minimum[i] >= r.maximum[i]) return false;
    return true;
}
size_t record_bytes(uint64_t cells) {
    return (sizeof(KilnTerrainChunk) + cells * 2 + 7) & ~size_t(7);
}
size_t record_bytes(const KilnTerrainChunk& c) {
    return record_bytes(uint64_t(c.extent[0]) * c.extent[1] * c.extent[2]);
}
bool checked(const Region& r) {
    uint64_t cells = 1;
    for (int i = 0; i < 3; ++i) {
        if (!r.extent[i] || cells > (SIZE_MAX - sizeof(KilnTerrainChunk) - 7) / 2 / r.extent[i] ||
            int64_t(r.first[i]) + r.extent[i] - 1 > INT32_MAX) return false;
        cells *= r.extent[i];
    }
    return r.samples && cells == r.count && Word(r.samples) <= UINTPTR_MAX - cells * 2;
}
bool intersects(const Region& r, const KilnTerrainRequest& box) {
    for (int i = 0; i < 3; ++i)
        if (r.first[i] * 0.5 > box.maximum[i] ||
            (int64_t(r.first[i]) + r.extent[i] - 1) * 0.5 < box.minimum[i]) return false;
    return true;
}
template<size_t N> void reason(char (&dst)[N], const char* msg) {
    const size_t n = (std::min)(N - 1, std::strlen(msg));
    std::memcpy(dst, msg, n);
    dst[n] = 0;
}

std::atomic<uint64_t> sequence{};
std::atomic<bool> faulted{};
struct Watch {
    KilnOwner owner{};
    std::atomic<bool> live{true};
    uint64_t born{};
    Layout layout{};
    std::mutex mu;
    Word identity{}; // equality token only
    uint64_t since{};
    bool claimed{};
    KilnTerrainSnapshot state{};
    std::unique_ptr<uint8_t[]> store;

    void omit(const char* why) {
        ++state.omitted;
        reason(state.omission, why);
    }
    // Only complete, intersecting regions. Reuse the slot at the same grid origin
    // even when the store is full. A changed extent replaces the old record.
    void capture(const Region& r) {
        if (r.level != 6) return; // coarser siblings are part of a normal batch
        if (!checked(r)) return omit("Invalid terrain sample count, bounds or address.");
        if (!intersects(r, state.request)) return;
        const auto bytes = record_bytes(r.count);
        size_t at = 0;
        while (at < state.bytes) {
            KilnTerrainChunk old;
            std::memcpy(&old, store.get() + at, sizeof old);
            const auto len = record_bytes(old);
            if (!std::memcmp(old.first, r.first, sizeof r.first)) {
                if (bytes != len) {
                    state.bytes -= len;
                    --state.chunks;
                    std::memmove(store.get() + at, store.get() + at + len, state.bytes - at);
                    at = state.bytes;
                }
                break;
            }
            at += len;
        }
        if (bytes > state.request.capacity - at) return omit("The terrain buffer is full. Increase capacityBytes.");
        auto* dst = store.get() + at;
        if (!copy_from(dst + sizeof(KilnTerrainChunk), Word(r.samples), 0, r.count * 2)) {
            // A fault can have copied a prefix. Never publish it.
            if (at < state.bytes) {
                state.bytes -= bytes;
                --state.chunks;
                std::memmove(dst, dst + bytes, state.bytes - at);
            }
            return omit("The terrain samples could not be copied.");
        }
        KilnTerrainChunk header{};
        std::memcpy(header.first, r.first, sizeof r.first);
        std::memcpy(header.extent, r.extent, sizeof r.extent);
        header.age_ms = now_ms(); // converted to age in the reader's private copy
        std::memcpy(dst, &header, sizeof header);
        const auto used = sizeof header + r.count * 2;
        std::memset(dst + used, 0, bytes - used);
        if (at == state.bytes) { state.bytes += bytes; ++state.chunks; }
    }
    void observe(uint64_t ticket, Word source, uint8_t success, Batch* input) {
        std::lock_guard lock(mu);
        if (!live || ticket < since || !source || source != identity) return;
        if (!success) return omit("The game's terrain read failed.");
        Batch batch{};
        Region regions[4]{};
        if (!get(Word(input), 0, batch) || !batch.count || batch.count > 4 ||
            !copy_from(regions, Word(batch.data), 0, sizeof(Region) * batch.count))
            return omit("Expected one to four terrain regions.");
        for (size_t i = 0; i < batch.count && live; ++i) capture(regions[i]);
    }
    KilnResult snapshot(KilnTerrainSnapshot* out, uint8_t* data, size_t capacity) {
        {
            std::lock_guard lock(mu);
            if (!live) return KILN_ERR_NOT_FOUND;
            *out = state;
            if (!data) return KILN_OK;
            if (capacity < state.bytes) return KILN_ERR_BUFFER_TOO_SMALL;
            std::memcpy(data, store.get(), state.bytes);
        }
        const auto now = now_ms();
        for (size_t at = 0; at < out->bytes;) {
            KilnTerrainChunk chunk;
            std::memcpy(&chunk, data + at, sizeof chunk);
            chunk.age_ms = now >= chunk.age_ms ? now - chunk.age_ms : 0;
            std::memcpy(data + at, &chunk, sizeof chunk);
            at += record_bytes(chunk);
        }
        return KILN_OK;
    }
    void process(uint64_t ticket, void* mesher);
};

bool refresh_one(Mark mark, void* mesher, Word node, const Box& box) {
    __try { mark(mesher, reinterpret_cast<void*>(node), &box); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

void Watch::process(uint64_t ticket, void* mesher) {
    if (!live) return;
    const auto& l = layout;
    Word source{}, other{}, nodes{}, pool{};
    uint64_t count{};
    float origin[3]{};
    const Word base = Word(mesher);
    const bool known = get(base, l.source, source) && source && get(base, l.other, other) &&
        source != other && get(source, l.origin, origin) && !origin[0] && !origin[1] && !origin[2];
    Box box{};
    uint64_t stamp{};
    {
        std::lock_guard lock(mu);
        if (!live || ticket < since) return;
        const auto token = known ? source : 0;
        if (token != identity) {
            since = ++sequence; // discard every job already inside next, including A -> B -> A
            if (identity) {
                state.revision = since;
                state.bytes = state.chunks = state.omitted = 0;
                state.omission[0] = 0;
                state.refreshed = 0;
                claimed = false;
            }
            identity = token;
        }
        if (!known) return reason(state.detail, "The primary terrain source is missing, shared or away from world zero.");
        if (!state.request.refresh) return reason(state.detail, "");
        if (claimed) return;
        if (faulted) return reason(state.detail, "A terrain refresh failed. Only passive reads are available until restart.");
        if (!l.mark) return reason(state.detail, l.passive);
        if (!get(base, l.count, count) || !count || !get(base, l.nodes, nodes) || !nodes ||
            nodes % alignof(Word) || count > (UINTPTR_MAX - nodes) / l.stride ||
            !get(base, l.pool, pool) || !pool)
            return reason(state.detail, "Waiting for a valid mesh pool and root nodes.");
        std::memcpy(box.lo, state.request.minimum, sizeof state.request.minimum);
        std::memcpy(box.hi, state.request.maximum, sizeof state.request.maximum);
        box.valid = 1;
        claimed = true;
        stamp = since;
        reason(state.detail, "Requesting a terrain refresh.");
    }
    // The game owns this tree under the caller's lock. MarkDirty itself handles
    // intersection, children and pending jobs. Never span it with a Kiln lock.
    bool complete = true;
    for (uint64_t i = 0; i < count; ++i) {
        if (!live) return;
        if (faulted || !refresh_one(l.mark, mesher, nodes + i * l.stride, box)) {
            faulted = true;
            complete = false;
            break;
        }
    }
    std::lock_guard lock(mu);
    if (live && since == stamp) {
        state.refreshed = complete;
        reason(state.detail, complete ? "" : "The terrain refresh failed. Reading passively until restart.");
    }
}

// Take one strong reference at a time. The catalog lock never spans a game
// call, a copy, registration or detach. Retirement never waits for a job.
std::mutex catalog;
std::map<KilnHandle, std::shared_ptr<Watch>> watches;
bool accepting{}, changing{};
std::atomic<uint64_t> demand{};
uint32_t session_id{}, stopped_session{};
bool session_alive();
struct Link { KilnHandle handle{}; void* next{}; };
Link worker_link, process_link;
KilnHandle lifecycle{};
template<class Visit> void each(uint64_t ticket, Visit visit) {
    KilnHandle after{};
    while (ticket) {
        std::shared_ptr<Watch> watch;
        {
            std::lock_guard lock(catalog);
            auto it = watches.upper_bound(after);
            if (it == watches.end() || it->first > ticket) return;
            after = it->first;
            watch = it->second;
        }
        if (ticket >= watch->born && watch->live) visit(*watch);
    }
}
uint8_t worker(Batch* regions, void* source) {
    const uint64_t ticket = demand.load() ? sequence.load() : 0;
    const auto result = reinterpret_cast<Worker>(worker_link.next)(regions, source);
    each(ticket, [&](Watch& w) { w.observe(ticket, Word(source), result, regions); });
    return result;
}
void process(void* mesher) {
    const uint64_t ticket = demand.load() ? sequence.load() : 0;
    reinterpret_cast<Process>(process_link.next)(mesher);
    if (!ticket || !session_alive()) return;
    each(ticket, [&](Watch& w) { w.process(ticket, mesher); });
}

void disconnect() {
    for (Link* link : {&worker_link, &process_link}) {
        if (link->handle) gf::bound()->unsubscribe(link->handle);
        link->handle = 0;
    }
    if (lifecycle) g_api->unsubscribe(lifecycle);
    lifecycle = 0;
    std::lock_guard lock(catalog);
    changing = false;
}
KilnResult remove(KilnOwner owner, KilnHandle id, uint32_t session = 0) {
    bool detach = false;
    decltype(watches) retired;
    {
        std::lock_guard lock(catalog);
        if (session && session != session_id) return KILN_ERR_NOT_FOUND;
        if (session) stopped_session = session;
        bool found = false;
        for (auto it = watches.begin(); it != watches.end();) {
            if ((!id || it->first == id) && (!owner || it->second->owner == owner)) {
                it->second->live = false;
                retired.insert(watches.extract(it++));
                found = true;
            } else ++it;
        }
        if (!found) return KILN_ERR_NOT_FOUND;
        if (watches.empty()) {
            demand = 0;
            session_id = 0;
            if (!changing) detach = changing = true;
        }
    }
    if (detach) disconnect();
    return KILN_OK;
}
void KILN_CALL world(const KilnWorldEvent* event, void*) {
    if (!event || event->kind != KILN_WORLD_CLIENT) return;
    if (event->event == KILN_WORLD_STOPPING) remove(0, 0, event->session);
    if (event->event == KILN_WORLD_STARTED) session_alive();
}
uint32_t current_session() {
    KilnSessionInfo info{};
    info.size = sizeof info;
    if (!g_api || !g_api->session || g_api->session(&info) != KILN_OK || info.side != KILN_SIDE_CLIENT ||
        !info.lifecycle || !info.worlds[KILN_WORLD_CLIENT]) return 0;
    return info.sessions[KILN_WORLD_CLIENT];
}
// session() still publishes the world during STOPPING. An initial registration
// inside another stop callback can miss that dispatch. Never reuse it after exit.
bool session_alive() {
    uint32_t expected;
    {
        std::lock_guard lock(catalog);
        expected = session_id;
    }
    if (!expected) return false;
    if (current_session() == expected) return true;
    remove(0, 0, expected);
    return false;
}
bool connect() {
    auto* api = gf::bound();
    if (!api || api->header.size < offsetof(KilnGateFunctionsApi, wrap_call) + sizeof api->wrap_call ||
        !api->wrap || !api->unsubscribe || !g_api->subscribe_world || !g_api->unsubscribe) return false;
    KilnHookOrder order{};
    order.size = sizeof order;
    order.priority = INT32_MIN; // inside ordinary subscribers, skipped if they cancel the primary
    return g_api->subscribe_world(g_owner, &world, nullptr, &lifecycle) == KILN_OK &&
        api->wrap(g_owner, gf::render::veinProcess::kStableId, &order, reinterpret_cast<void*>(&process),
                  &process_link.next, &process_link.handle) == KILN_OK &&
        gf::build::voxelMeshJob::call_regionRead::wrap(g_owner, &order, reinterpret_cast<void*>(&worker),
            &worker_link.next, &worker_link.handle, api) == KILN_OK;
}
} // namespace

void ready(bool cleanup) {
    std::lock_guard lock(catalog);
    accepting = cleanup;
}
void shutdown() { ready(false); remove(0, 0); }
void retire(KilnOwner owner) { if (owner) remove(owner, 0); }

KilnResult KILN_CALL request(KilnOwner owner, KilnHandle id, const KilnTerrainRequest* r, KilnHandle* out) try {
    if (out) *out = 0;
    if (!owner || !out || !r || r->size < sizeof *r || !valid(*r)) return KILN_ERR_INVALID_ARGUMENT;
    const auto session = current_session();
    if (!session) return KILN_ERR_UNAVAILABLE;
    auto watch = std::make_shared<Watch>();
    if (!resolve(watch->layout)) return KILN_ERR_UNAVAILABLE;
    watch->owner = owner;
    watch->state.size = sizeof watch->state;
    watch->state.request = *r;
    reason(watch->state.detail, "Waiting for the terrain mesher.");
    watch->store.reset(new uint8_t[r->capacity]);
    bool first{};
    decltype(watches) pending;
    if (!id) pending.emplace(0, watch); // allocate the map node outside the catalog lock
    std::shared_ptr<Watch> previous;
    {
        std::lock_guard lock(catalog);
        if (!accepting || owner_gone(owner)) return KILN_ERR_REVOKED;
        if (changing || session == stopped_session || (session_id && session_id != session)) return KILN_ERR_UNAVAILABLE;
        watch->born = watch->state.revision = ++sequence;
        if (id) {
            const auto it = watches.find(id);
            if (it == watches.end() || it->second->owner != owner) return KILN_ERR_NOT_FOUND;
            it->second->live = false;
            previous = std::move(it->second);
            it->second = watch;
        } else {
            id = watch->born;
            first = watches.empty();
            auto entry = pending.extract(pending.begin());
            entry.key() = id;
            watches.insert(std::move(entry));
            session_id = session;
            if (first) changing = true;
        }
    }
    if (first) {
        bool ok = connect() && current_session() == session;
        {
            std::lock_guard lock(catalog);
            ok = ok && accepting && watch->live;
            if (ok) { demand = id; changing = false; }
            else { watch->live = false; watches.erase(id); session_id = 0; }
        }
        if (!ok) { disconnect(); return KILN_ERR_UNAVAILABLE; }
    }
    *out = id;
    for (int i = 0; i < 3; ++i)
        if (double(r->maximum[i]) - r->minimum[i] > 24) {
            logf(KILN_LOG_WARN, "render: terrain box wider than the tested 24 metres. A refresh may take longer.");
            break;
        }
    return KILN_OK;
} catch (...) { return KILN_ERR_INTERNAL; }

KilnResult KILN_CALL read(KilnOwner owner, KilnHandle id, KilnTerrainSnapshot* out, uint8_t* data, size_t capacity) {
    if (!owner || !id || (out && out->size < sizeof *out)) return KILN_ERR_INVALID_ARGUMENT;
    if (!out) return remove(owner, id);
    std::shared_ptr<Watch> watch;
    {
        std::lock_guard lock(catalog);
        const auto it = watches.find(id);
        if (it == watches.end() || it->second->owner != owner) return KILN_ERR_NOT_FOUND;
        watch = it->second;
    }
    return session_alive() ? watch->snapshot(out, data, capacity) : KILN_ERR_NOT_FOUND;
}
} // namespace kui::region
