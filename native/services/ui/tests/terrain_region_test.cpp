// SPDX-License-Identifier: MIT
// Real service and named wrappers over a synthetic mesher. No game or graphics device.
#include <algorithm>
#include <cassert>
#include <atomic>
#include <cstdlib>
#include <new>
#include <thread>
#include <string_view>
#include <barrier>
#include <array>
static std::atomic<unsigned> allocations{};
[[gnu::noinline]] void* operator new(std::size_t n) {
    if (void* p = std::malloc(n ? n : 1)) { ++allocations; return p; }
    throw std::bad_alloc{};
}
[[gnu::noinline]] void operator delete(void* p) noexcept { std::free(p); }
[[gnu::noinline]] void operator delete(void* p, std::size_t) noexcept { std::free(p); }
#include "../terrain_region.cpp"

namespace {
using namespace kui::region;
unsigned links{}, lookups{}, marks{};
std::atomic<unsigned> copies{};
uint64_t tick = 100;
void no_consumer() {
    const auto before = allocations.load();
    KilnTerrainSnapshot state{};
    state.size = sizeof state;
    KilnHandle handle{};
    KilnTerrainRequest bad{};
    bad.size = sizeof bad;
    assert(read(11, 1, &state, nullptr, 0) == KILN_ERR_NOT_FOUND);
    assert(request(11, 0, &bad, &handle) == KILN_ERR_INVALID_ARGUMENT);
    assert(!handle && !links && !lookups && !marks && !copies && before == allocations.load());
}
}
namespace {
namespace gf = kiln::gate::functions;
using namespace kui::region;
struct Grid { uint64_t unused; float origin[3]; };
struct Mesher { Word pad; Grid* primary; Grid* secondary; void* nodes; uint64_t count; void* pool; };
Grid source{}, other{};
alignas(16) uint8_t nodes[240]{};
Mesher mesher{0, &source, &other, nodes, 2, &mesher};
Word stride = 120;
bool deny{}, refresh = true, drift{}, server{}, self_retire{};
uint32_t session = 1;
unsigned processes{}, warnings{};
std::atomic<unsigned> reads{};
std::barrier pause_job(2);
thread_local bool blocked{};
thread_local uint8_t result = 17;
Process invoke{};
Worker sample{};
KilnWorldEventFn stopping{};
KilnHandle a{}, b{};
void primary(void* p) { assert(p == &mesher); ++processes; }
uint8_t original(Batch*, void*) {
    ++reads;
    if (blocked) { pause_job.arrive_and_wait(); pause_job.arrive_and_wait(); }
    return result;
}
void mark(void* m, void* n, const Box* area) {
    assert(m == &mesher && processes && (n == nodes || n == nodes + stride));
    assert(area->valid && area->lo[0] == -12 && area->hi[2] == 12 && !(Word(area) % 16));
    ++marks;
    if (self_retire) retire(11);
}
KilnResult field(KilnStr key, int64_t* out) {
    ++lookups;
    std::string_view n(key.ptr, key.len);
    if (n == "region/source") *out = offsetof(Mesher, primary);
    else if (n == "region/other") *out = offsetof(Mesher, secondary);
    else if (n == "region/origin" || n == "build/world.origin") *out = offsetof(Grid, origin);
    else if (n == "region/nodes") *out = offsetof(Mesher, nodes);
    else if (n == "region/count") *out = offsetof(Mesher, count);
    else if (n == "region/pool") *out = offsetof(Mesher, pool);
    else if (n == "region/stride") *out = stride;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
void install(KilnApi& api, KilnGateFunctionsApi& functions) {
    functions.header.size = sizeof functions;
    functions.address = [](uint32_t id) -> Word {
        if (id == gf::render::terrainMarkDirty::kStableId) return Word(&mark);
        assert(id == gf::render::veinProcess::kStableId);
        return Word(&primary);
    };
    functions.wrap = [](KilnOwner owner, uint32_t id, const KilnHookOrder* order, void* fn, void** next, KilnHandle* handle) -> KilnResult {
        assert(owner == 77 && id == gf::render::veinProcess::kStableId && order->priority == INT32_MIN);
        *next = reinterpret_cast<void*>(&primary);
        invoke = reinterpret_cast<Process>(fn);
        *handle = 42;
        ++links;
        return KILN_OK;
    };
    functions.wrap_call = [](KilnOwner owner, KilnStr name, const KilnHookOrder* order, void* fn, void** next, KilnHandle* handle) -> KilnResult {
        assert(owner == 77 && std::string_view(name.ptr, name.len) == "build.voxelMeshJob#regionRead" && order->priority == INT32_MIN);
        if (deny) return KILN_ERR_UNAVAILABLE;
        *next = reinterpret_cast<void*>(&original);
        sample = reinterpret_cast<Worker>(fn);
        *handle = 43;
        ++links;
        return KILN_OK;
    };
    functions.unsubscribe = [](KilnHandle h) -> KilnResult {
        assert((h == 42 || h == 43) && links); --links; return KILN_OK;
    };
    gf::bind(&functions);
    kui::g_api = &api;
    api.constant = field;
    api.symbol = [](KilnStr key, Word* out) -> KilnResult {
        std::string_view n(key.ptr, key.len);
        *out = n == "region/Process" ? Word(&primary) : Word(&mark);
        if (drift && n == "region/ChildMark") ++*out;
        return KILN_OK;
    };
    api.feature = [](KilnStr key) {
        std::string_view n(key.ptr, key.len);
        return n == "render.terrain_region" || n == "world.lifecycle" || (refresh && n == "render.terrain_refresh");
    };
    api.session = [](KilnSessionInfo* info) -> KilnResult {
        ++lookups;
        info->side = server ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT;
        info->lifecycle = 1;
        info->sessions[KILN_WORLD_CLIENT] = session;
        info->worlds[KILN_WORLD_CLIENT] = 1;
        return KILN_OK;
    };
    api.subscribe_world = [](KilnOwner, KilnWorldEventFn callback, void*, KilnHandle* h) -> KilnResult {
        stopping = callback; ++links; *h = 44; return KILN_OK;
    };
    api.unsubscribe = [](KilnHandle h) -> KilnResult { assert(h == 44 && links); --links; return KILN_OK; };
    ready(true);
}
struct Reply {
    KilnTerrainSnapshot state{};
    std::array<uint8_t, 512> data{};
    KilnTerrainChunk chunk() const { KilnTerrainChunk c; std::memcpy(&c, data.data(), sizeof c); return c; }
    uint16_t value() const { uint16_t v; std::memcpy(&v, data.data() + sizeof(KilnTerrainChunk), 2); return v; }
};
Reply poll(KilnOwner owner, KilnHandle h) {
    Reply reply;
    reply.state.size = sizeof reply.state;
    assert(read(owner, h, &reply.state, reply.data.data(), reply.data.size()) == KILN_OK);
    return reply;
}
void run() {
    KilnApi api{};
    KilnGateFunctionsApi functions{};
    install(api, functions);
    no_consumer();
    KilnTerrainRequest box{sizeof box, 1, {-12,-12,-12}, {12,12,12}, 48};
    KilnHandle tmp{};
    server = true;
    assert(request(11, 0, &box, &tmp) == KILN_ERR_UNAVAILABLE && !links);
    server = false;
    deny = true;
    assert(request(11, 0, &box, &tmp) == KILN_ERR_UNAVAILABLE && !links && !tmp);
    deny = false;
    for (auto size : {104u, 120u}) {
        stride = size;
        const auto prior = marks;
        assert(request(11, 0, &box, &a) == KILN_OK && a && links == 3);
        assert(request(22, 0, &box, &b) == KILN_OK && b != a && links == 3);
        assert(read(11, b, nullptr, nullptr, 0) == KILN_ERR_NOT_FOUND);
        assert(request(22, a, &box, &tmp) == KILN_ERR_NOT_FOUND);
        auto bad = box;
        bad.minimum[1] = 12;
        assert(request(11, a, &bad, &tmp) == KILN_ERR_INVALID_ARGUMENT);
        bad.minimum[1] = NAN;
        assert(request(11, a, &bad, &tmp) == KILN_ERR_INVALID_ARGUMENT);
        mesher.secondary = &source;
        invoke(&mesher);
        assert(marks == prior && *poll(11, a).state.detail);
        mesher.secondary = &other;
        source.origin[0] = 1;
        invoke(&mesher);
        source.origin[0] = 0;
        mesher.count = UINT64_MAX;
        invoke(&mesher);
        assert(marks == prior && *poll(11, a).state.detail);
        mesher.count = 2;
        invoke(&mesher);
        invoke(&mesher);
        auto initial = poll(11, a);
        assert(marks == prior + 4 && initial.state.refreshed && !*initial.state.detail);
        uint16_t samples[8]{0x8221};
        Region r{samples, 8, {2,2,2}, 6, {-2,1,1}, 0};
        Batch batch{&r, 1};
        const auto idle = allocations.load();
        result = 0;
        assert(!sample(&batch, &source));
        result = 17;
        batch.count = 5; assert(sample(&batch, &source) == 17);
        batch.count = 0; sample(&batch, &source);
        batch.count = 1; r.level = 5; sample(&batch, &source);
        r.level = 6; r.count = 9; sample(&batch, &source);
        r.count = 8; r.extent[0] = UINT32_MAX; sample(&batch, &source);
        r.extent[0] = 2; sample(&batch, &other);
        r.first[0] = 90; sample(&batch, &source);
        assert(poll(11, a).state.omitted == 5 && !poll(11, a).state.bytes);
        r.first[0] = -2;
        Region mip[4]{r, r, r, r};
        for (int i = 0; i < 3; ++i) mip[i].level = i + 3;
        Batch all{mip, 4};
        assert(sample(&all, &source) == 17);
        samples[0] = 0xdead;
        tick += 55;
        auto saved = poll(11, a);
        assert(saved.state.chunks == 1 && saved.state.bytes == 48 && saved.value() == 0x8221);
        assert(saved.chunk().age_ms == 55);
        assert(saved.chunk().first[0] == -2 && saved.chunk().extent[2] == 2 && allocations.load() == idle);
        auto dest = saved;
        assert(read(11, a, &dest.state, dest.data.data(), 47) == KILN_ERR_BUFFER_TOO_SMALL && dest.data == saved.data);
        r.first[0] = 3; sample(&batch, &source);
        assert(poll(11, a).state.omitted == 6 && std::strstr(poll(11, a).state.omission, "full"));
        r.first[0] = -2; sample(&batch, &source);
        assert(poll(11, a).value() == 0xdead && saved.value() == 0x8221);
        std::thread old([&] { blocked = true; assert(sample(&batch, &source) == 17); });
        pause_job.arrive_and_wait();
        assert(request(11, a, &box, &tmp) == KILN_OK && tmp == a);
        invoke(&mesher);
        pause_job.arrive_and_wait();
        old.join();
        assert(marks == prior + 6 && !poll(11, a).state.chunks && poll(22, b).value() == 0xdead);
        assert(initial.state.revision != poll(11, a).state.revision);
        std::thread stale([&] { blocked = true; assert(sample(&batch, &source) == 17); });
        pause_job.arrive_and_wait();
        mesher.primary = &other; mesher.secondary = &source;
        invoke(&mesher);
        assert(!poll(22, b).state.chunks && marks == prior + 10);
        sample(&batch, &source);
        assert(!poll(22, b).state.chunks);
        mesher.primary = &source; mesher.secondary = &other;
        invoke(&mesher);
        pause_job.arrive_and_wait();
        stale.join();
        assert(!poll(11, a).state.chunks && !poll(22, b).state.chunks);
        // Two workers continually replace the same record while the mod copies it.
        std::barrier frame(3);
        auto produce = [&](uint16_t colour) {
            uint16_t pixels[8];
            Region grid = r;
            grid.samples = pixels;
            Batch one{&grid, 1};
            for (int i = 0; i < 100; ++i) {
                std::fill_n(pixels, 8, colour);
                frame.arrive_and_wait();
                assert(sample(&one, &source) == 17);
                std::memset(pixels, 0, sizeof pixels);
            }
        };
        std::thread left(produce, 0x1234), right(produce, 0x5678);
        for (int i = 0; i < 100; ++i) {
            frame.arrive_and_wait();
            auto p = poll(11, a);
            if (!i && !p.state.bytes) continue;
            assert(p.state.chunks == 1 && (p.value() == 0x1234 || p.value() == 0x5678));
            for (size_t j = 1; j < 8; ++j)
                assert(!std::memcmp(p.data.data() + sizeof(KilnTerrainChunk),
                                    p.data.data() + sizeof(KilnTerrainChunk) + j * 2, 2));
        }
        left.join();
        right.join();
        retire(22);
        assert(links == 3 && read(22, b, &dest.state, nullptr, 0) == KILN_ERR_NOT_FOUND);
        std::thread ending([&] { blocked = true; assert(sample(&batch, &source) == 17); });
        pause_job.arrive_and_wait();
        retire(11);
        assert(!links);
        pause_job.arrive_and_wait();
        ending.join();
        assert(read(11, a, &dest.state, nullptr, 0) == KILN_ERR_NOT_FOUND);
        const auto end = allocations.load(), checked = lookups, did = marks, copied = copies.load();
        invoke(&mesher);
        assert(sample(reinterpret_cast<Batch*>(1), &source) == 17 && !links && marks == did &&
               checked == lookups && end == allocations.load() && copies.load() == copied);
    }
    auto prior = marks;
    for (int mode = 0; mode != 3; ++mode) {
        drift = mode == 1; refresh = mode != 2; stride = mode ? 120 : 112;
        assert(request(11, 0, &box, &a) == KILN_OK);
        invoke(&mesher);
        assert(!poll(11, a).state.refreshed && *poll(11, a).state.detail && marks == prior);
        assert(std::strstr(poll(11, a).state.detail, mode == 0 ? "stride" : mode == 1 ? "disagree" : "render.terrain_refresh"));
        uint16_t cell = 0xff12;
        Region one{&cell, 1, {1,1,1}, 6, {0,0,0}, 0};
        Batch passive{&one, 1};
        assert(sample(&passive, &source) == 17 && poll(11, a).value() == cell);
        retire(11);
    }
    refresh = true;
    assert(request(11, 0, &box, &a) == KILN_OK);
    self_retire = true;
    invoke(&mesher);
    assert(marks == prior + 1 && !links);
    self_retire = false;
    box.refresh = 0; box.maximum[0] = 110;
    assert(request(11, 0, &box, &a) == KILN_OK && warnings);
    invoke(&mesher);
    KilnWorldEvent event{sizeof event, KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, session, 1};
    stopping(&event, nullptr);
    assert(!links && read(11, a, nullptr, nullptr, 0) == KILN_ERR_NOT_FOUND);
    // session() still reports the old world during the remaining stop callbacks.
    assert(request(11, 0, &box, &tmp) == KILN_ERR_UNAVAILABLE && !links);
    ++session;
    assert(request(11, 0, &box, &b) == KILN_OK && b != a);
    stopping(&event, nullptr);
    assert(links && !poll(11, b).state.chunks);
    // Even a first watch registered too late for the stop dispatch cannot cross worlds.
    ++session;
    KilnTerrainSnapshot expired{};
    expired.size = sizeof expired;
    assert(read(11, b, &expired, nullptr, 0) == KILN_ERR_NOT_FOUND && !links);
    assert(request(11, 0, &box, &b) == KILN_OK && links == 3);
    assert(processes == 23 && reads == 435 && marks == 29);
    shutdown();
    assert(!links && request(11, 0, &box, &tmp) == KILN_ERR_REVOKED);
    gf::bind(nullptr);
    std::printf("terrain: %u original process calls, %u reads, %u marks, two strides, pressure, poison, retirement and idle passed\n",
                processes, reads.load(), marks);
}
}
namespace kui {
const KilnApi* g_api{};
KilnOwner g_owner = 77;
// Each stored grid and every private copy gets exactly one clock sample.
uint64_t now_ms() { ++copies; return tick; }
void logf(int, const char*, ...) { ++warnings; }
}
int main() { run(); }
