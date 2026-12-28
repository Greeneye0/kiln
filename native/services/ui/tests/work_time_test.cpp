// SPDX-License-Identifier: MIT
// What a frame costs (work_time_core.h, work_time.cpp): the sums, and the game side over a fake graphics device with two
// frame slots whose stamps are cleared the way BeginFrame does it. No game, no graphics card.
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <string_view>
#include <thread>
#include <vector>

#include <windows.h>

// The clock of the test: every look at it takes a microsecond, unless nobody may look.
namespace host {
int64_t now = 0;
int looks = 0;
uint64_t ms = 1000;
}  // namespace host
union LARGE_INTEGER { int64_t QuadPart; };
inline int QueryPerformanceCounter(LARGE_INTEGER* t) { ++host::looks; t->QuadPart = host::now += 10; return 1; }
inline int QueryPerformanceFrequency(LARGE_INTEGER* t) { t->QuadPart = 10'000'000; return 1; }
#define GetTickCount64() (host::ms)

#include "../work_time.cpp"

namespace {
std::atomic<int> checks{0};  // also counted by the thread that asks
void need(bool ok, const char* text, int line) {
    ++checks;
    if (ok) return;
    std::fprintf(stderr, "FAIL line %d: %s\n", line, text);
    std::exit(1);
}
#define CHECK(x) need(static_cast<bool>(x), #x, __LINE__)
using kwork::Part;
constexpr size_t P(Part p) { return static_cast<size_t>(p); }

// ---- the sums ----
std::vector<kwork::Stamps> pairs(std::initializer_list<uint64_t> lengths) {
    std::vector<kwork::Stamps> out;
    uint64_t at = 1000;
    for (uint64_t n : lengths) out.push_back({at, at + n, true}), at += n + 5;
    return out;
}
void sums() {
    kwork::Core core;
    // Nobody asked: nothing is kept.
    CHECK(!core.wanted() && !core.frame(5, 0, true));
    core.own(Part::meshes, 5, 100);
    core.drew(9, 5, 0, 1);
    auto s = pairs({10, 20, 30});
    core.finished(5, s.data(), 3, 256);
    CHECK(!core.read(1000).frame && core.wanted());
    // A frame counts from its start only: work in frame 6 came before the first one opened.
    core.own(Part::meshes, 6, 100);
    CHECK(core.frame(7, 1000, true));
    core.own(Part::meshes, 0, 40);
    core.own(Part::meshes, 7, 2);
    core.own(Part::copies, 7, 3);
    core.own(Part::copies, 6, 1000);
    core.drew(9, 7, 1, 3);
    core.drew(0, 7, 0, 1);
    CHECK(!core.read(1001).frame);
    core.finished(7, s.data(), 3, 256);
    auto r = core.read(1002, 9);
    CHECK(r.frame == 7 && r.gpu && r.gpu_ns == 60 && r.own[P(Part::meshes)] == 42 && r.own[P(Part::copies)] == 3 &&
          !r.own[P(Part::pictures)] && r.view_frame == 7 && r.view_gpu && r.view_ns == 50 && r.pairs == 3 && r.view_pairs == 2);
    CHECK(!core.read(1002, 8).view_frame && !core.read(1002).view_frame);
    // The view rests: its last drawing stays readable while whole frames go on.
    core.frame(8, 1003, true);
    core.finished(8, s.data(), 2, 256);
    r = core.read(1003, 9);
    CHECK(r.frame == 8 && r.gpu_ns == 30 && r.view_frame == 7 && r.view_ns == 50);
    // Two views, one of them drawn twice around the other.
    core.frame(9, 1004, true);
    core.drew(1, 9, 0, 1);
    core.drew(2, 9, 1, 2);
    core.drew(1, 9, 2, 3);
    core.finished(9, s.data(), 3, 256);
    CHECK(core.read(1004, 1).view_ns == 40 && core.read(1004, 2).view_ns == 20);
    CHECK(core.read(1004, 1).view_pairs == 2 && core.read(1004, 2).view_pairs == 1 && !core.read(1004, 3).view_pairs);
    // What is not known is not a smaller number: a missing stamp, stamps out of order, no list, pairs run out, no stamps.
    const auto unknown = [&](uint64_t n, const std::function<void(std::vector<kwork::Stamps>&)>& change, uint32_t first,
                             uint32_t last, uint32_t limit, bool frame_known) {
        auto t = pairs({10, 20, 30});
        change(t);
        core.frame(n, 1005, true);
        core.drew(1, n, first, last);
        core.finished(n, t.empty() ? nullptr : t.data(), 3, limit);
        const auto got = core.read(1005, 1);
        return got.frame == n && got.gpu == frame_known && got.gpu_ns == (frame_known ? 60u : 0u) && got.view_frame == n &&
               !got.view_gpu && !got.view_ns;
    };
    CHECK(unknown(10, [](auto& t) { t[1].there = false; }, 1, 2, 256, false));
    CHECK(unknown(11, [](auto& t) { t[1].end = t[1].begin - 1; }, 0, 3, 256, false));
    CHECK(unknown(12, [](auto&) {}, 1, 1, 256, true));
    CHECK(unknown(13, [](auto&) {}, 1, 4, 256, true));
    CHECK(unknown(14, [](auto&) {}, 1, 3, 3, false));
    CHECK(unknown(15, [](auto& t) { t.clear(); }, 1, 3, 256, false));
    CHECK(unknown(150, [](auto& t) { t[0].end = UINT64_MAX; }, 0, 3, 256, false));
    // A missing stamp elsewhere does not take the view's own number away.
    core.frame(16, 1005, true);
    core.drew(1, 16, 0, 1);
    auto hole = pairs({10, 20, 30});
    hole[2].there = false;
    core.finished(16, hole.data(), 3, 256);
    r = core.read(1005, 1);
    CHECK(!r.gpu && r.view_gpu && r.view_ns == 10);
    // Without the game's stamps the processor's share still comes, one frame later.
    core.frame(17, 1006, false);
    core.own(Part::views, 0, 7);
    CHECK(core.read(1006).frame == 16);
    core.frame(18, 1007, false);
    r = core.read(1007);
    CHECK(r.frame == 17 && !r.gpu && r.own[P(Part::views)] == 7);
    // Stamps of a frame nobody opened, of one long gone, and a frame opened twice.
    core.finished(17, s.data(), 3, 256);
    core.finished(18 + kwork::kFrames, s.data(), 3, 256);
    CHECK(core.read(1008).frame == 17);
    core.frame(19, 1008, true);
    core.own(Part::meshes, 0, 5);
    core.frame(19, 1008, true);
    core.finished(19, s.data(), 3, 256);
    CHECK(core.read(1008).own[P(Part::meshes)] == 5);
    // Every view that ever drew is not kept for ever.
    core.frame(20, 1009, true);
    for (uint64_t v = 100; v < 100 + kwork::kViewsKept + 5; ++v) core.drew(v, 20, 0, 1);
    core.finished(20, s.data(), 3, 256);
    CHECK(!core.read(1009, 100).view_frame && core.read(1009, 100 + kwork::kViewsKept + 4).view_ns == 10);
    // Two seconds without a question end it; the next one starts from nothing.
    CHECK(core.frame(21, 1009 + kwork::kReadMs - 1, true) && core.wanted());
    CHECK(!core.frame(22, 1009 + kwork::kReadMs, true) && !core.wanted());
    CHECK(!core.read(9000, 1).frame && !core.read(9000, 1).view_frame);
    core.frame(22, 9000, true);
    core.finished(22, s.data(), 3, 256);
    CHECK(!core.read(12000).frame);  // no pump while minimised, the old sampling interval still ended
}

// ---- the game side ----
struct Mem {
    alignas(16) uint8_t data[0x1000]{};
    template <class T> void put(size_t at, T v) { std::memcpy(data + at, &v, sizeof v); }
    uintptr_t at() const { return reinterpret_cast<uintptr_t>(data); }
    void* ptr() { return data; }
};
Mem device, backend, vtable, pool, frames[2], container, scope, graph;
constexpr uint64_t kVkDevice = 0xD00D, kVkPool = 0xF00;
struct Query {
    uint64_t value = 0;
    bool there = false;
} queries[1024];
int links = 0, reads_done = 0, lookups = 0, constants = 0;
std::atomic<int> clocks{0};
bool deny_link = false, no_function = false, no_clock = false, no_feature = false;
VkResult answer = VK_SUCCESS;
std::atomic<uint64_t> next{40};
KilnGameFuncFn before_reset{};
void* cookie{};

VkResult VKAPI_CALL results(VkDevice d, VkQueryPool p, uint32_t first, uint32_t count, size_t size, void* out, VkDeviceSize stride,
                            VkQueryResultFlags flags) {
    ++reads_done;
    CHECK(reinterpret_cast<uint64_t>(d) == kVkDevice && reinterpret_cast<uint64_t>(p) == kVkPool);
    CHECK(flags == (VK_QUERY_RESULT_64_BIT | VK_QUERY_RESULT_WITH_AVAILABILITY_BIT) && stride == 16 && size >= count * stride);
    bool all = true;
    for (uint32_t i = 0; i < count; ++i) {
        const Query& q = queries[first + i];
        uint64_t two[2] = {q.there ? q.value : 0xBADBADBADull, q.there};
        std::memcpy(static_cast<uint8_t*>(out) + i * stride, two, sizeof two);
        all &= q.there;
    }
    return answer != VK_SUCCESS ? answer : all ? VK_SUCCESS : VK_NOT_READY;
}
}  // namespace

namespace kui {
KilnOwner g_owner = 1;
const KilnApi* g_api = nullptr;
int log_lines = 0;
void logf(int, const char*, ...) { ++log_lines; }
void* vk_device_function(void* d, const char* name) {
    ++lookups;
    CHECK(reinterpret_cast<uint64_t>(d) == kVkDevice && !std::strcmp(name, "vkGetQueryPoolResults"));
    return no_function ? nullptr : reinterpret_cast<void*>(&results);
}
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames* out) {
    ++clocks;
    out->available = !no_clock;
    out->next = next;
    std::snprintf(out->detail, sizeof out->detail, "%s", no_clock ? "no device" : "");
    return KILN_OK;
}
}  // namespace gpu_frames
}  // namespace kui

namespace {
namespace wt = kui::work_time;
namespace gf = kiln::gate::functions;
KilnResult constant(KilnStr key, int64_t* out) {
    ++constants;
    static constexpr std::pair<std::string_view, int64_t> table[] = {
        {"preview/device.backend", 0x278}, {"render/device.frame_next", 0x570}, {"render/device.frames_in_flight", 0x440},
        {"render/device.stamp_pool", 0xc38}, {"render/frame.stamp_pairs", 0x274}, {"render/frame.number", 0x18},
        {"render/stamps.pairs", 256}, {"render/stamp_pool.handle", 0x18}, {"render/backend.device", 0x798},
        {"render/backend.tick", 0xd10}};
    for (const auto& [name, value] : table)
        if (name == std::string_view(key.ptr, key.len)) return *out = value, KILN_OK;
    return KILN_ERR_NOT_FOUND;
}
// BeginFrame's end of a slot: Kiln's link, then the stamps are gone.
void clear(uint32_t slot, uint32_t count) {
    if (before_reset) {
        KilnGameFuncCall call{};
        KilnCallFrame f{};
        gf::detail::write_arg<0>(&f, device.ptr());
        gf::detail::write_arg<1>(&f, pool.ptr());
        gf::detail::write_arg<2>(&f, uint32_t{slot * 512});
        gf::detail::write_arg<3>(&f, count);
        call.frame = &f;
        before_reset(&call, cookie);
    }
    for (uint32_t i = 0; i < count; ++i) queries[slot * 512 + i] = {};
}
// A frame of the game: the slot's old stamps go, then `lists` command lists of `ns` each (two nanoseconds a tick).
void begin() {
    ++next;
    const uint32_t slot = next % 2;
    device.put<uint64_t>(0x570, next);
    uint32_t old = 0;
    std::memcpy(&old, frames[slot].data + 0x274, 4);
    if (old) clear(slot, 2 * old);
    frames[slot].put<uint32_t>(0x274, 0);
    frames[slot].put<uint64_t>(0x18, next);
    container.put(16, frames[slot].at());
    wt::frame();
}
void lists(uint32_t n, uint64_t ticks_each) {
    const uint32_t slot = next % 2;
    uint32_t have = 0;
    std::memcpy(&have, frames[slot].data + 0x274, 4);
    for (uint32_t i = 0; i < n && have < 256; ++i, ++have) {
        queries[slot * 512 + 2 * have] = {(1ull << 60) + have * 1000, true};
        queries[slot * 512 + 2 * have + 1] = {(1ull << 60) + have * 1000 + ticks_each, true};
    }
    frames[slot].put<uint32_t>(0x274, have);
}
KilnRenderWork ask(uint64_t view = 0, KilnResult want = KILN_OK) {
    KilnRenderWork w{};
    w.size = sizeof w;
    CHECK(wt::read(view, &w) == want && w.size == sizeof w);
    return w;
}
void game_side() {
    KilnApi api{};
    KilnGateFunctionsApi functions{};
    functions.header.size = sizeof functions;
    functions.address = [](uint32_t id) -> uintptr_t { return id; };
    functions.state = [](uint32_t) { return static_cast<uint32_t>(KILN_GF_STATE_RESOLVED); };
    functions.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn cb, void* data, KilnHandle* out) -> KilnResult {
        CHECK(d->func_id == gf::render::frameStampsReset::kStableId);
        if (deny_link) return KILN_ERR_UNAVAILABLE;
        before_reset = cb, cookie = data, *out = 5, ++links;
        return KILN_OK;
    };
    functions.unsubscribe = [](KilnHandle h) -> KilnResult { CHECK(h == 5 && links == 1); before_reset = nullptr; --links; return KILN_OK; };
    gf::bind(&functions);
    api.constant = constant;
    api.feature = [](KilnStr) { return !no_feature; };
    api.symbol = [](KilnStr, uintptr_t* out) -> KilnResult { *out = vtable.at(); return KILN_OK; };
    kui::g_api = &api;
    device.put(0x278, backend.at());
    device.put(0xc38, pool.at());
    device.put<uint32_t>(0x440, 2);
    backend.put(0, vtable.at());
    backend.put(0x798, kVkDevice);
    backend.put(0xd10, 2.0f);
    pool.put(0x18, kVkPool);
    for (auto& f : frames) f.put(0, device.at());
    scope.put(0, container.at());
    container.put(0, graph.at());
    kui::stages::Frame f{};
    f.graph = graph.at(), f.device = device.at();
    wt::ready();
    // No consumer: a hundred frames with second views and work in them. No link, no clock, no read of the game.
    const int before = constants;
    for (int i = 0; i < 100; ++i) {
        begin();
        const wt::Own own(Part::meshes);
        f.number = next;
        const wt::Drawing d(9, f, scope.ptr());
        lists(3, 100);
    }
    CHECK(!links && !host::looks && !reads_done && !lookups && !clocks && constants == before && !kui::log_lines);
    // The first question: the link is in, the number comes once a whole frame is through.
    KilnRenderWork small{};
    small.size = sizeof small - 1;
    CHECK(wt::read(0, &small) == KILN_ERR_INVALID_ARGUMENT && wt::read(0, nullptr) == KILN_ERR_INVALID_ARGUMENT && !links);
    auto w = ask();
    CHECK(links == 1 && w.state == KILN_WORK_WAITING && !w.frame && w.gpu_ns == -1 && w.view_gpu_ns == -1 && *w.detail);
    begin();
    const uint64_t first = f.number = next;
    lists(2, 100);
    { const wt::Own own(Part::meshes); const wt::Own later(Part::copies, first); }
    {
        const wt::Drawing d(9, f, scope.ptr());
        lists(3, 50);
    }
    lists(1, 1000);
    begin();
    lists(1, 7);
    CHECK(ask().state == KILN_WORK_WAITING);
    begin();
    w = ask(9);
    CHECK(w.state == KILN_WORK_READY && w.frame == first && w.gpu_ns == 2 * (200 + 150 + 1000) && w.view_frame == first &&
          w.view_gpu_ns == 2 * 150 && w.meshes_ns > 0 && w.copies_ns > 0 && !w.pictures_ns && !w.views_ns && !*w.detail);
    CHECK(lookups == 1);
    begin();
    CHECK(ask().frame == first + 1 && ask().gpu_ns == 14 && lookups == 1);
    // More than the 128 pairs the game itself adds up: Kiln's own sum is whole. At 256 nobody can tell.
    lists(200, 10);
    begin(), begin();
    CHECK(ask().gpu_ns == 200 * 20);
    f.number = next;
    {
        const wt::Drawing d(9, f, scope.ptr());
        lists(256, 10);
    }
    begin(), begin();
    w = ask(9);
    CHECK(w.gpu_ns == -1 && w.view_gpu_ns == -1 && w.view_frame == w.frame && *w.detail && w.state == KILN_WORK_READY);
    // One list was never handed in: its stamps stay empty, the call does not wait.
    lists(3, 10);
    queries[(next % 2) * 512 + 3].there = false;
    begin(), begin();
    CHECK(ask().gpu_ns == -1);
    // The driver answers with an error: unknown, and the next frame is read again.
    lists(3, 10);
    begin();
    answer = VK_ERROR_DEVICE_LOST;
    begin();
    answer = VK_SUCCESS;
    CHECK(ask().gpu_ns == -1);
    lists(3, 10);
    begin(), begin();
    CHECK(ask().gpu_ns == 60);
    // Nobody asks: the link goes, and with it every read. A new question brings it back.
    host::ms += kwork::kReadMs;
    begin();
    const int looks = host::looks, done = reads_done, asked = clocks;
    CHECK(!links && !wt::wanted());
    for (int i = 0; i < 10; ++i) {
        begin();
        lists(2, 5);
        const wt::Own own(Part::pictures);
    }
    CHECK(host::looks == looks && reads_done == done && clocks == asked);
    CHECK(ask().state == KILN_WORK_WAITING && links == 1);
    begin(), lists(2, 5), begin(), begin();
    CHECK(ask().gpu_ns == 20);
    // The world or the device goes: numbers start again.
    wt::invalidate();
    CHECK(ask().state == KILN_WORK_WAITING);
    begin(), lists(2, 5), begin(), begin();
    CHECK(ask().gpu_ns == 20 && lookups == 2);  // the new device can have the old handle
    // The game's clock is gone: a question says why, and nothing stays linked.
    no_clock = true;
    begin();
    CHECK(!links && !std::strcmp(ask(0, KILN_ERR_UNAVAILABLE).detail, "no device") && !links);
    no_clock = false;
    // No such function on this device: the processor's share still comes.
    no_function = true;
    backend.put(0x798, kVkDevice);
    ask();
    begin();
    lists(1, 5);
    begin(), begin();
    CHECK(ask().state == KILN_WORK_READY);
    no_function = false;
    // Stamps that are not as measured: off for the session with one line, the processor's share goes on.
    CHECK(!kui::log_lines);
    lists(1, 5);
    pool.put(0x18, uint64_t{0});
    begin(), begin();
    CHECK(kui::log_lines == 1);
    { const wt::Own own(Part::views); }
    const uint64_t counted = next;
    begin();
    w = ask();
    CHECK(w.state == KILN_WORK_READY && w.frame == counted && w.gpu_ns == -1 && w.views_ns > 0 && *w.detail);
    pool.put(0x18, kVkPool);
    const int silent = reads_done;
    lists(1, 5);
    begin(), begin();
    CHECK(reads_done == silent && kui::log_lines == 1);
    // A build without the names, and a link that is refused.
    host::ms += kwork::kReadMs;
    begin();
    CHECK(!links);
    no_feature = true;
    wt::ready();
    CHECK(ask().state == KILN_WORK_WAITING && !links);
    begin(), begin();
    CHECK(ask().frame == next - 1 && ask().gpu_ns == -1 && *ask().detail && !links);
    no_feature = false;
    host::ms += kwork::kReadMs;
    begin();
    wt::ready();
    deny_link = true;
    CHECK(ask().state == KILN_WORK_WAITING && !links && kui::log_lines == 2);
    deny_link = false;
    wt::ready();
    ask();
    CHECK(links == 1);
    // A view drawn in a frame that is not the one being recorded counts nothing and turns the graphics part off.
    begin();
    f.number = next - 1;
    { const wt::Drawing d(9, f, scope.ptr()); }
    CHECK(kui::log_lines == 3);
    wt::ready();
    // Questions from other threads while frames go by.
    std::atomic<bool> stop{false};
    std::thread reader([&] { while (!stop) ask(9); });
    for (int i = 0; i < 2000; ++i) {
        begin();
        f.number = next;
        const wt::Drawing d(9, f, scope.ptr());
        lists(2, 5);
    }
    stop = true;
    reader.join();
    wt::shutdown();
    CHECK(!links && ask(0, KILN_ERR_UNAVAILABLE).frame == 0 && !links);
    begin();
    gf::bind(nullptr);
}
}  // namespace

int main() {
    sums();
    game_side();
    std::printf("what a frame costs: %d checks passed\n", checks.load());
}
