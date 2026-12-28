// SPDX-License-Identifier: MIT
// scene_picture.cpp over a fake game: its one link is in while something needs it and out again afterwards, however the
// last lease ended. No game, no graphics card.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <set>
#include <string_view>

#include <windows.h>

#include "work_time_stub.h"

#include "../scene_picture.cpp"

namespace {
int checks = 0;
void need(bool ok, const char* text, int line) {
    ++checks;
    if (ok) return;
    std::fprintf(stderr, "FAIL line %d: %s\n", line, text);
    std::exit(1);
}
#define CHECK(x) need(static_cast<bool>(x), #x, __LINE__)
constexpr uintptr_t kApp = 0x5000, kGraph = 0x6000;
int links = 0, clocks = 0, made = 0, wrong = 0, warnings = 0;
bool deny_link = false, pictures = true, images = true, views = true, fault = false;
uint64_t next = 100;
std::set<uint64_t> live;
KilnGameFuncFn before_close{};
void* cookie{};
kpicture::Call make(uint64_t graph, uint64_t* owner, uint64_t* id) {
    *owner = graph, *id = ++made;
    live.insert(*id);
    return kpicture::Call::ok;
}
}  // namespace

namespace kui {
KilnOwner g_owner = 1;
const KilnApi* g_api = nullptr;
void logf(int, const char*, ...) { ++warnings; }
namespace faces_depth {
bool pictures_ok() { return pictures; }
}  // namespace faces_depth
namespace native_images {
bool scene_images_ok() { return images; }
bool view_targets_ok() { return views; }
uintptr_t graph_of(uintptr_t app) { return app == kApp ? kGraph : 0; }
kpicture::Call scene_image(uint64_t graph, uint32_t, uint32_t, bool, uint64_t* owner, uint64_t* id) { return make(graph, owner, id); }
kpicture::Call view_target_image(uint64_t graph, uint32_t, uint32_t, bool, uint64_t* owner, uint64_t* id) { return make(graph, owner, id); }
kpicture::Call scene_image_release(uint64_t graph, uint64_t owner, uint64_t id) {
    if (fault) return kpicture::Call::faulted;
    wrong += graph != owner || !live.erase(id);
    return kpicture::Call::ok;
}
bool read_word(uintptr_t at, uintptr_t* out) { return *out = *reinterpret_cast<const uintptr_t*>(at), true; }
}  // namespace native_images
namespace gpu_frames {
KilnResult KILN_CALL query(KilnRenderGpuFrames* out) {
    ++clocks;
    out->available = 1;
    out->next = next;
    out->completed = next - 2;
    return KILN_OK;
}
}  // namespace gpu_frames
}  // namespace kui

namespace sp = kui::scene_pictures;
namespace gf = kiln::gate::functions;
namespace {
void frames(int n) {
    for (int i = 0; i < n; ++i) {
        ++next;
        if (sp::busy()) sp::frame(kApp);  // as character_preview.cpp's links ask first
    }
}
void close_graph() {
    uintptr_t slot = kGraph;
    KilnGameFuncCall call{};
    KilnCallFrame f{};
    gf::detail::write_arg<0>(&f, reinterpret_cast<void*>(&slot));
    call.frame = &f;
    before_close(&call, cookie);
}
bool idle() { return !links && !sp::busy() && live.empty() && !wrong; }
}  // namespace

int main() {
    KilnGateFunctionsApi functions{};
    functions.header.size = sizeof functions;
    functions.address = [](uint32_t id) -> uintptr_t { return id; };
    functions.state = [](uint32_t) { return static_cast<uint32_t>(KILN_GF_STATE_RESOLVED); };
    functions.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* d, KilnGameFuncFn cb, void* data, KilnHandle* out) -> KilnResult {
        CHECK(d->func_id == gf::render::graphClose::kStableId && !links);
        if (deny_link) return KILN_ERR_UNAVAILABLE;
        before_close = cb, cookie = data, *out = 5, ++links;
        return KILN_OK;
    };
    functions.unsubscribe = [](KilnHandle h) -> KilnResult { CHECK(h == 5 && links == 1); before_close = nullptr; --links; return KILN_OK; };
    gf::bind(&functions);
    const char* why = nullptr;

    // Nobody asked: no link, no clock, no image.
    frames(50);
    CHECK(idle() && !clocks && !made);

    // A build without the pictures, or a link the game refuses: the reason, and nothing stays.
    pictures = false;
    CHECK(!sp::keep(7, 70, 64, 64, false, &why) && why && idle());
    pictures = true, images = false, why = nullptr;
    CHECK(!sp::keep(7, 70, 64, 64, false, &why) && why && idle());
    images = true, views = false, why = nullptr;
    CHECK(!sp::keep_target(7, 64, 64, &why) && why && idle());
    views = true, deny_link = true, why = nullptr;
    CHECK(!sp::keep(7, 70, 64, 64, false, &why) && std::string_view(why).find("link") != std::string_view::npos);
    CHECK(!sp::keep_target(7, 64, 64, &why) && idle() && !clocks);
    deny_link = false;

    // Refused after the link went in: it goes again.
    CHECK(!sp::keep_target(7, 0, 64, &why) && !sp::keep(7, 70, 0, 64, false, &why));
    frames(1);
    CHECK(idle() && !made);

    // Given back before the game made an image.
    { const auto picture = sp::keep(7, 70, 64, 64, true, &why); CHECK(picture && links == 1 && sp::busy()); }
    frames(1);
    CHECK(idle() && !made);
    { const auto view = sp::keep_target(7, 64, 64, &why); CHECK(view && links == 1); }
    frames(1);
    CHECK(idle() && !made);

    // The whole way: two pictures and a view share the one link; it goes with the last image.
    {
        auto picture = sp::keep(7, 70, 64, 64, true, &why), again = sp::keep(7, 70, 64, 64, false, &why);
        auto view = sp::keep_target(7, 32, 32, &why);
        CHECK(picture && again && view && links == 1);
        frames(4);
        CHECK(live.size() == 4);  // colour and depth, twice
        ktarget::Target t;
        CHECK(sp::target(view, kGraph, next, &t, &why) && t.color && t.depth);
        picture.reset(), again.reset();
        frames(3);
        CHECK(links == 1 && live.size() == 2);
        CHECK(sp::target(view, kGraph, next, &t, &why));
        view.reset();
        frames(1);
        CHECK(links == 1 && live.size() == 2);  // the graphics card may still draw into them
        frames(4);
        CHECK(idle());
        const int asked = clocks;
        frames(50);
        CHECK(clocks == asked);
    }

    // The game closes its graph while a mod still holds both: the images go back in time, the leases stay.
    {
        const auto picture = sp::keep(7, 70, 64, 64, false, &why);
        const auto view = sp::keep_target(7, 32, 32, &why);
        frames(3);
        CHECK(live.size() == 3);
        close_graph();
        CHECK(live.empty() && !wrong && links == 1);
        frames(3);
        CHECK(live.size() == 3);
        sp::retire(7);
        frames(4);
        CHECK(idle());
        CHECK(!sp::keep(7, 70, 64, 64, false, &why) && why);  // that mod has gone
        frames(1);
        CHECK(idle());
    }

    // A call of the game failed: off with one line, and the link does not stay behind.
    CHECK(!warnings);
    {
        const auto view = sp::keep_target(8, 32, 32, &why);
        frames(2);
        CHECK(live.size() == 2);
        fault = true;
        sp::invalidate();
        frames(4);
        CHECK(!links && !sp::busy() && warnings == 1);
        CHECK(!sp::keep_target(8, 32, 32, &why) && std::string_view(why).find("off") != std::string_view::npos);
        frames(1);
        CHECK(!links && !sp::busy());
        fault = false;
    }

    // The game ends with a picture still held.
    const auto last = sp::keep(9, 90, 16, 16, false, &why);
    CHECK(last && links == 1);
    sp::shutdown();
    CHECK(!links && !sp::busy() && !sp::keep(9, 91, 16, 16, false, &why) && !links);
    gf::bind(nullptr);
    std::printf("the link of the kept pictures: %d checks passed\n", checks);
}
