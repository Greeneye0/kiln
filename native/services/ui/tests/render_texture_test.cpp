// SPDX-License-Identifier: MIT
// kiln.render v6's render textures, the pure core (render_texture_core.h): limits and refusals, the capture schedule and
// its budgets, frame confirmation, the ends (release, owner, world, device), the capability row, read-back conversion;
// world captures (0.2.0-dev.33.x): refusals without a pre-HUD source, the executor's plan, publication after a later
// present, one copy per texture between presents, the no-upscaler drop, SDR/HDR independence, release in flight.
// Linux host only: no game, GPU or Wine.
#include <algorithm>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <utility>
#include <vector>
#include "../render_texture_core.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

namespace {
KilnHandle g_next = 1000, g_image = 5000;
bool g_images_full = false;
auto make_image = [](uint32_t, uint32_t) -> KilnHandle { return g_images_full ? 0 : ++g_image; };

krtex::Backend drawing() {
    krtex::Backend b;
    b.overlay = 1;
    b.swapchain = true;
    b.format = VK_FORMAT_B8G8R8A8_SRGB;
    b.colorspace = VK_COLOR_SPACE_SRGB_NONLINEAR_KHR;
    return b;
}
KilnRenderCapture once(uint32_t flags = 0) {
    KilnRenderCapture c{};
    c.size = sizeof c;
    c.flags = flags;
    return c;
}
KilnRenderTextureInfo info_of(krtex::Core& core, KilnHandle h) {
    KilnRenderTextureInfo i{};
    i.size = sizeof i;
    core.info(h, &i, [](const krtex::Texture&) { return true; });
    return i;
}
KilnHandle make(krtex::Core& core, KilnOwner owner, uint32_t w, uint32_t h, const krtex::Backend& b, uint32_t session = 1,
                uint32_t* over = nullptr) {
    const KilnHandle handle = ++g_next;
    CHECK(core.create(handle, owner, w, h, session, b, make_image, over) == KILN_OK);
    return handle;
}
// A picture of one byte value, set as the glue does it: asked, made without the lock, then the newest one.
KilnResult put(krtex::Core& core, KilnHandle t, uint8_t value, uint32_t flags, uint64_t now, const krtex::Backend& b,
               uint32_t* over = nullptr) {
    uint32_t w = 0, h = 0;
    if (const KilnResult rc = core.can_set(t, flags, b, &w, &h); rc != KILN_OK) return rc;
    return core.set_pixels(t, krtex::make_pixel_set(std::vector<uint8_t>(size_t{w} * h * 4, value), w, h, flags), now, b, over);
}
// The glue copied the waiting pictures it may into staging buffers. How many.
size_t stage(krtex::Core& core) {
    size_t n = 0;
    for (KilnHandle h : core.to_stage())
        if (core.take(h)) core.set_staged(h), ++n;
    return n;
}
// The byte value of the picture that shows, as read-back keeps it (-1: none).
int kept(krtex::Core& core, KilnHandle h) {
    const krtex::Texture* t = core.find(h);
    return t && t->shown.readback && t->shown.base ? (*t->shown.base)[0] : -1;
}
constexpr uint32_t kMips = KILN_RENDER_TEXTURE_SET_MIPMAPS, kKeep = KILN_RENDER_TEXTURE_SET_READBACK;
// stages, records the planned jobs into frame `serial` and confirms it (an upload: the glue marks it recorded; the frame
// publishes it like a capture's)
void run_frame(krtex::Core& core, uint64_t serial, uint64_t now, bool submitted = true) {
    stage(core);
    for (const krtex::Job& j : core.plan(now)) {
        if (j.upload)
            core.set_recorded(j.handle, serial, now);
        else
            core.recorded(j.handle, serial, serial, now, VK_FORMAT_B8G8R8A8_SRGB, VK_COLOR_SPACE_SRGB_NONLINEAR_KHR, false,
                           j.pixels);
    }
    core.set_publish(serial, serial, submitted, now);
    core.frame_end(serial, submitted, now);
}
}  // namespace

static void limits_and_refusals() {
    krtex::Core core;
    const krtex::Backend b = drawing();
    std::vector<KilnHandle> mine;
    for (uint32_t i = 0; i < krtex::kOwnerTextures; ++i) mine.push_back(make(core, 7, 64, 64, b));
    CHECK(info_of(core, mine[0]).state == KILN_RENDER_TEXTURE_WAITING);
    // Since 1.0 the four count and memory limits are tested numbers Kiln warns about, never refusals (issue #440):
    // the 17th texture is made, and the caller is told which numbers the mod is past
    uint32_t over = 0;
    const KilnHandle over17 = make(core, 7, 64, 64, b, 1, &over);
    CHECK(info_of(core, over17).state == KILN_RENDER_TEXTURE_WAITING && (over & krtex::kOverOwnerCount));
    // Empty handles hold no picture. Fill exactly to the warning line with SDR captures, then go past it.
    auto shot = once();
    for (uint32_t i = 0; i < krtex::kOwnerBytes / (64ull << 20); ++i) {
        const KilnHandle h = make(core, 8, 4096, 4096, b, 1, &over);
        CHECK(!over && !core.find(h)->counted_all());
        CHECK(core.capture(h, &shot, 0, b, &over) == KILN_OK && !over);
        CHECK(core.find(h)->counted_all() == (64ull << 20));
    }
    const KilnHandle overmem = make(core, 8, 16, 16, b, 1, &over);
    CHECK(!over && info_of(core, overmem).state == KILN_RENDER_TEXTURE_WAITING);
    CHECK(core.capture(overmem, &shot, 0, b, &over) == KILN_OK && (over & krtex::kOverOwnerBytes));
    // the image table still refuses for real: kiln.ui's 960 images
    g_images_full = true;
    CHECK(info_of(core, make(core, 9, 16, 16, b)).reason == KILN_RENDER_TEXTURE_IMAGE_LIMIT);
    g_images_full = false;
    // 64 in all: warned, not refused
    for (KilnOwner o = 20; o < 24; ++o)
        for (uint32_t i = 0; i < krtex::kOwnerTextures; ++i) make(core, o, 8, 8, b);
    over = 0;
    const KilnHandle over65 = make(core, 30, 8, 8, b, 1, &over);
    CHECK(info_of(core, over65).state == KILN_RENDER_TEXTURE_WAITING && (over & krtex::kOverTotalCount));
    // invalid sizes are argument errors, not records
    CHECK(core.create(++g_next, 7, 0, 8, 1, b, make_image) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.create(++g_next, 7, 4097, 8, 1, b, make_image) == KILN_ERR_INVALID_ARGUMENT);
    // a server and an overlay that is off: UNAVAILABLE records with the reason
    krtex::Backend server = b;
    server.client = false;
    krtex::Core other;
    const KilnHandle s = make(other, 7, 8, 8, server);
    CHECK(info_of(other, s).state == KILN_RENDER_TEXTURE_UNAVAILABLE && info_of(other, s).reason == KILN_RENDER_TEXTURE_NO_BACKEND);
    krtex::Backend off = b;
    off.overlay = 2;
    std::snprintf(off.overlay_why, sizeof off.overlay_why, "it faulted");
    const KilnHandle o = make(other, 7, 8, 8, off);
    CHECK(info_of(other, o).reason == KILN_RENDER_TEXTURE_OVERLAY_OFF && std::strstr(info_of(other, o).detail, "it faulted"));
    KilnRenderCapture c = once();
    CHECK(other.capture(o, &c, 0, off) == KILN_ERR_UNAVAILABLE && info_of(other, o).refusal == KILN_RENDER_TEXTURE_OVERLAY_OFF);
}

static void capture_requests() {
    krtex::Core core;
    krtex::Backend b = drawing();
    const KilnHandle t = make(core, 7, 256, 128, b);
    KilnRenderCapture c = once();
    c.size = 16;
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    c = once(0x80);
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    c = once();
    c.reserved = 1;
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    c = once();
    c.x0 = 0.5f, c.x1 = 0.4f, c.y1 = 1;
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    c = once(KILN_RENDER_CAPTURE_REPEAT);
    c.interval_ms = 5;
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.capture(999, &c, 0, b) == KILN_ERR_NOT_FOUND);
    // an unreadable swapchain refuses with its reason
    b.readable = false;
    c = once();
    CHECK(core.capture(t, &c, 0, b) == KILN_ERR_UNAVAILABLE && info_of(core, t).refusal == KILN_RENDER_TEXTURE_UNREADABLE);
    b.readable = true;
    // a capture, confirmed by a submitted frame: READY with the frame's format
    CHECK(core.capture(t, &c, 100, b) == KILN_OK && core.next_due() == 100);
    CHECK(info_of(core, t).flags & KILN_RENDER_TEXTURE_PENDING);
    run_frame(core, 1, 100, false);  // not submitted: it waits for the next frame
    CHECK(info_of(core, t).state == KILN_RENDER_TEXTURE_WAITING && core.any_due(100));
    run_frame(core, 2, 101);
    KilnRenderTextureInfo i = info_of(core, t);
    CHECK(i.state == KILN_RENDER_TEXTURE_READY && i.captures == 1 && i.format == VK_FORMAT_B8G8R8A8_SRGB && i.frame == 2);
    CHECK(!(i.flags & KILN_RENDER_TEXTURE_PENDING) && core.next_due() == UINT64_MAX);
    // repeating: due again interval_ms later; STOP ends it
    c = once(KILN_RENDER_CAPTURE_REPEAT);
    c.interval_ms = 50;
    CHECK(core.capture(t, &c, 200, b) == KILN_OK);
    run_frame(core, 3, 200);
    CHECK(core.next_due() == 250 && !core.any_due(249) && core.any_due(250));
    CHECK(info_of(core, t).flags & KILN_RENDER_TEXTURE_REPEATING);
    c = once(KILN_RENDER_CAPTURE_STOP);
    CHECK(core.capture(t, &c, 260, b) == KILN_OK && core.next_due() == UINT64_MAX);
    // the picture's format changes (HDR on): it waits for a new capture
    core.picture(VK_FORMAT_A2B10G10R10_UNORM_PACK32, VK_COLOR_SPACE_HDR10_ST2084_EXT);
    CHECK(info_of(core, t).state == KILN_RENDER_TEXTURE_WAITING && info_of(core, t).reason == KILN_RENDER_TEXTURE_PICTURE_CHANGED);
    // read-back counts against the memory budget. Since 1.0 that is a warning, not a refusal: the copy is kept and the caller
    // is told which numbers the mod is past (issue #440)
    const KilnHandle big = make(core, 8, 4096, 4096, b);
    c = once(KILN_RENDER_CAPTURE_READBACK);
    uint32_t over = 0;
    CHECK(core.capture(big, &c, 0, b, &over) == KILN_OK && !over);
    CHECK(core.find(big)->counted_all() == (128ull << 20));
    c = once(KILN_RENDER_CAPTURE_STOP);
    CHECK(core.capture(big, &c, 0, b) == KILN_OK && !core.find(big)->counted_all());
}

static void budget() {
    krtex::Core core;
    const krtex::Backend b = drawing();
    KilnRenderCapture c = once();
    std::vector<KilnHandle> small;
    for (int i = 0; i < 6; ++i) {
        small.push_back(make(core, 7, 64, 64, b));
        CHECK(core.capture(small.back(), &c, 10 + i, b) == KILN_OK);
    }
    std::vector<krtex::Job> jobs = core.plan(20);
    CHECK(jobs.size() == krtex::kFrameCaptures && jobs[0].handle == small[0] && jobs[3].handle == small[3]);  // oldest first
    for (const auto& j : jobs) core.recorded(j.handle, 1, 1, 20, b.format, b.colorspace, false, false);
    core.frame_end(1, true, 20);
    jobs = core.plan(21);
    CHECK(jobs.size() == 2 && jobs[0].handle == small[4]);
    // one 4K-sized capture fills a frame: it goes alone, the next waits
    krtex::Core big;
    const KilnHandle a = make(big, 7, 3840, 2160, b), d = make(big, 8, 64, 64, b);
    CHECK(big.capture(a, &c, 0, b) == KILN_OK && big.capture(d, &c, 1, b) == KILN_OK);
    jobs = big.plan(2);
    CHECK(jobs.size() == 1 && jobs[0].handle == a);
    KilnRenderTextureStatus st{};
    st.size = sizeof st;
    CHECK(big.status(&st, b, 0) == KILN_OK && st.deferred == 1 && st.live == 2 && st.pending == 2 && st.available == 1);
    // the second's budget (30 1080p pictures): the 31st full-HD capture within a second waits
    krtex::Core second;
    const KilnHandle hd = make(second, 7, 1920, 1080, b);
    KilnRenderCapture r = once(KILN_RENDER_CAPTURE_REPEAT);
    r.interval_ms = 16;
    CHECK(second.capture(hd, &r, 0, b) == KILN_OK);
    uint64_t now = 0;
    int taken = 0;
    for (int f = 1; f <= 62; ++f, now += 16) {
        if (now >= 1000) break;
        for (const auto& j : second.plan(now)) {
            second.recorded(j.handle, f, f, now, b.format, b.colorspace, false, false);
            ++taken;
        }
        second.frame_end(f, true, now);
    }
    CHECK(taken == 30);
    // first come, first served: one mod's 16 repeating 512x512 captures keep the second's budget full, and another mod's
    // full-HD capture asked then still goes within about a second (younger captures never take the room it waits for)
    krtex::Core fair;
    KilnRenderCapture every = once(KILN_RENDER_CAPTURE_REPEAT);
    every.interval_ms = 16;
    for (int i = 0; i < 16; ++i) CHECK(fair.capture(make(fair, 7, 512, 512, b), &every, 0, b) == KILN_OK);
    const KilnHandle late = make(fair, 8, 1920, 1080, b);
    uint64_t late_at = 0;
    now = 0;
    for (int f = 1; f <= 250 && !late_at; ++f, now += 16) {
        if (now == 1600) CHECK(fair.capture(late, &c, now, b) == KILN_OK);
        for (const auto& j : fair.plan(now)) {
            fair.recorded(j.handle, f, f, now, b.format, b.colorspace, false, false);
            if (j.handle == late) late_at = now;
        }
        fair.frame_end(f, true, now);
    }
    CHECK(late_at >= 1600 && late_at <= 2600);
}

static void ends() {
    krtex::Core core;
    const krtex::Backend b = drawing();
    int gpu_a = 0, gpu_b = 0;
    const KilnHandle menu = make(core, 7, 8, 8, b, 0);  // made at the main menu: joins the next world
    const KilnHandle w1 = make(core, 7, 8, 8, b, 1);
    const KilnHandle other = make(core, 9, 8, 8, b, 1);
    core.find(w1)->gpu = &gpu_a;
    core.find(other)->gpu = &gpu_b;
    std::vector<krtex::Retired> out;
    // world 2 starts: world 1's textures end with their GPU records and images; the menu's joins world 2
    core.world(2, true, out);
    CHECK(info_of(core, w1).state == KILN_RENDER_TEXTURE_ENDED && info_of(core, w1).reason == KILN_RENDER_TEXTURE_WORLD);
    CHECK(out.size() == 2 && core.find(menu)->session == 2 && core.find(menu)->live());
    CHECK(!core.by_image(core.find(w1)->image) && core.find(w1)->image == 0);
    out.clear();
    core.world(2, false, out);  // world 2 stops
    CHECK(info_of(core, menu).reason == KILN_RENDER_TEXTURE_WORLD && out.size() == 1);
    // the owner retires: its textures end, then are forgotten
    out.clear();
    const KilnHandle t = make(core, 11, 8, 8, b, 3);
    CHECK(core.by_image(core.find(t)->image) == core.find(t));
    core.end_owner(11, KILN_RENDER_TEXTURE_OWNER, false, out);
    CHECK(info_of(core, t).state == KILN_RENDER_TEXTURE_ENDED && info_of(core, t).reason == KILN_RENDER_TEXTURE_OWNER && out.size() == 1);
    core.end_owner(11, KILN_RENDER_TEXTURE_OWNER, true, out);
    CHECK(!core.find(t));
    // release is idempotent; an ended texture refuses captures with its end reason
    out.clear();
    const KilnHandle r = make(core, 12, 8, 8, b, 3);
    CHECK(core.release(r, out) == KILN_OK && core.release(r, out) == KILN_OK && out.size() == 1);
    KilnRenderCapture c = once();
    CHECK(core.capture(r, &c, 0, b) == KILN_ERR_UNAVAILABLE && info_of(core, r).refusal == KILN_RENDER_TEXTURE_RELEASED);
    CHECK(core.release(424242, out) == KILN_ERR_NOT_FOUND);
    // a device that goes: only the textures with a GPU record on it
    out.clear();
    const KilnHandle x = make(core, 12, 8, 8, b, 3), y = make(core, 12, 8, 8, b, 3);
    int dev = 0;
    core.find(x)->gpu = &dev;
    core.end_gpu([&](void* g) { return g == &dev; }, "device lost", out);
    CHECK(info_of(core, x).reason == KILN_RENDER_TEXTURE_DEVICE && core.find(y)->live() && out.size() == 1 && out[0].gpu == &dev);
}

static void capability() {
    krtex::Backend b;
    CHECK(krtex::capability_row(b).state == KILN_CAP_PENDING);
    b.overlay = 1;
    CHECK(krtex::capability_row(b).state == KILN_CAP_AVAILABLE);
    b.swapchain = true;
    b.blittable = false;
    CHECK(krtex::capability_row(b).state == KILN_CAP_UNAVAILABLE && krtex::capability_row(b).reason == KILN_CAP_REASON_FAULTED);
    b.client = false;
    CHECK(krtex::capability_row(b).reason == KILN_CAP_REASON_WRONG_SIDE);
}

static void conversion_and_rect() {
    int32_t r[4];
    CHECK(krtex::source_rect(0, 0, 1, 1, 1920, 1080, r) && r[0] == 0 && r[2] == 1920 && r[3] == 1080);
    CHECK(krtex::source_rect(0.25f, 0.5f, 0.75f, 1, 100, 10, r) && r[0] == 25 && r[1] == 5 && r[2] == 75 && r[3] == 10);
    CHECK(!krtex::source_rect(0.5f, 0, 0.5001f, 1, 100, 100, r));  // nothing left at this size
    uint8_t out[8];
    const uint8_t bgra[8] = {10, 20, 30, 0, 1, 2, 3, 4};
    CHECK(krtex::to_rgba8(VK_FORMAT_B8G8R8A8_SRGB, 0, bgra, 8, 2, 1, out));
    CHECK(out[0] == 30 && out[1] == 20 && out[2] == 10 && out[3] == 255 && out[4] == 3 && out[7] == 255);
    // HDR10: PQ code for 203 cd/m² (SDR white, ~0.5807) reads white, PQ 0 black, the top clips to white
    const auto pq = [](uint32_t r10, uint32_t g10, uint32_t b10) { return r10 | (g10 << 10) | (b10 << 20) | (3u << 30); };
    const uint32_t px[3] = {pq(594, 594, 594), pq(0, 0, 0), pq(1023, 1023, 1023)};
    uint8_t hdr[12];
    CHECK(krtex::to_rgba8(VK_FORMAT_A2B10G10R10_UNORM_PACK32, VK_COLOR_SPACE_HDR10_ST2084_EXT, reinterpret_cast<const uint8_t*>(px), 12, 3, 1, hdr));
    CHECK(hdr[0] >= 250 && hdr[1] >= 250 && hdr[2] >= 250 && hdr[4] == 0 && hdr[8] == 255);
    // scRGB: 1.0 is 80 cd/m², under SDR white
    const uint16_t one = 0x3c00, half_px[4] = {one, one, one, one};
    CHECK(krtex::to_rgba8(VK_FORMAT_R16G16B16A16_SFLOAT, VK_COLOR_SPACE_EXTENDED_SRGB_LINEAR_EXT, reinterpret_cast<const uint8_t*>(half_px), 8, 1, 1, out));
    CHECK(out[0] == krtex::encode_srgb(80.0f / 203.0f) && out[0] > 100 && out[0] < 200);
    CHECK(!krtex::to_rgba8(VK_FORMAT_R8G8B8_UNORM, 0, bgra, 8, 2, 1, out));
}


static krtex::Backend world_ok() {
    krtex::Backend b = drawing();
    b.world = true;
    b.world_why[0] = 0;
    return b;
}

static void world_refusals() {
    krtex::Core core;
    // no source on this build: refused with its own reason and words, the texture stays as it was
    krtex::Backend b = drawing();
    std::snprintf(b.world_why, sizeof b.world_why, "sigdb feature render.capture_world is off on this game build");
    const KilnHandle h = make(core, 7, 64, 32, b);
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD);
    CHECK(core.capture(h, &c, 0, b) == KILN_ERR_UNAVAILABLE);
    KilnRenderTextureInfo i = info_of(core, h);
    CHECK(i.refusal == KILN_RENDER_TEXTURE_NO_WORLD_SOURCE && i.state == KILN_RENDER_TEXTURE_WAITING && !(i.flags & KILN_RENDER_TEXTURE_PENDING));
    CHECK(std::strstr(i.detail, "render.capture_world") != nullptr);
    // a presented-picture capture is not touched by the world source
    c = once();
    CHECK(core.capture(h, &c, 0, b) == KILN_OK);
    // the overlay off and a server refuse world captures with their own reasons
    krtex::Backend off = world_ok();
    off.overlay = 2;
    c = once(KILN_RENDER_CAPTURE_WORLD);
    CHECK(core.capture(h, &c, 0, off) == KILN_ERR_UNAVAILABLE && info_of(core, h).refusal == KILN_RENDER_TEXTURE_OVERLAY_OFF);
    // a swapchain Kiln cannot copy from does not stop a world capture (it never reads the swapchain)
    krtex::Backend unreadable = world_ok();
    unreadable.readable = false;
    unreadable.blittable = false;
    CHECK(core.capture(h, &c, 0, unreadable) == KILN_OK);
    CHECK(info_of(core, h).refusal == KILN_RENDER_TEXTURE_OK);
    // an unknown flag is still an argument error
    c = once(64);
    CHECK(core.capture(h, &c, 0, world_ok()) == KILN_ERR_INVALID_ARGUMENT);
}

static void world_schedule_and_publication() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    const KilnHandle h = make(core, 7, 64, 32, b);
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_READBACK);
    CHECK(core.capture(h, &c, 100, b) == KILN_OK);
    CHECK(core.world_wanted());
    KilnRenderTextureInfo i = info_of(core, h);
    // WORLD_CAPTURE describes the picture the texture holds: none yet, so it is off while the world capture waits
    CHECK((i.flags & KILN_RENDER_TEXTURE_PENDING) && !(i.flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE));
    // the overlay's frames never record it, and need not be drawn for it until the game's frame copied it (or it goes
    // stale: one overlay frame then refuses it)
    CHECK(core.plan(100).empty());
    CHECK(core.next_due() == 100 + krtex::kWorldWaitMs && !core.any_due(100));
    CHECK(core.world_due() == 100);
    CHECK(core.world_stale(100 + krtex::kWorldWaitMs - 1, krtex::kWorldWaitMs, "x") == 0);
    // the scene tap's executor takes it
    std::vector<krtex::Job> jobs = core.plan_world(100);
    CHECK(jobs.size() == 1 && jobs[0].world && jobs[0].pixels && jobs[0].handle == h);
    core.world_recorded(h, /*presents=*/41, 100, true);
    CHECK(!core.world_wanted() && core.world_due() == UINT64_MAX);
    // copied and waiting for its publication: never stale
    CHECK(core.world_stale(100 + 10 * krtex::kWorldWaitMs, krtex::kWorldWaitMs, "x") == 0);
    // a second upscaler pass in the same game frame copies nothing (duplicate frame)
    CHECK(core.plan_world(101).empty());
    // copied, not published: an overlay frame is due now; it stays WAITING meanwhile
    CHECK(core.next_due() == 0 && core.any_due(101) && core.world_unpublished());
    CHECK(info_of(core, h).state == KILN_RENDER_TEXTURE_WAITING);
    // an overlay frame of the same present (41) does not publish: the copy belongs to the game frame presented next
    CHECK(core.world_publish(/*serial=*/9, /*presents=*/41, true).empty());
    // nor an overlay frame of a later present that was not submitted
    CHECK(core.world_publish(10, 42, false).empty());
    CHECK(info_of(core, h).state == KILN_RENDER_TEXTURE_WAITING);
    // the first submitted overlay frame of a later present publishes it
    const std::vector<krtex::Published> pub = core.world_publish(11, 42, true);
    CHECK(pub.size() == 1 && pub[0].handle == h);
    i = info_of(core, h);
    CHECK(i.state == KILN_RENDER_TEXTURE_READY && i.captures == 1 && i.frame == 42);
    CHECK(i.format == VK_FORMAT_R8G8B8A8_UNORM && (i.flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE) && (i.flags & KILN_RENDER_TEXTURE_PIXELS));
    CHECK(!(i.flags & KILN_RENDER_TEXTURE_PENDING) && !(i.flags & KILN_RENDER_TEXTURE_COVERED));
    CHECK(core.find(h)->pixels_serial == 11);
    CHECK(!core.world_unpublished() && core.next_due() == UINT64_MAX);
    // the swapchain going HDR does not make a world picture stale (its format is Kiln's own)
    core.picture(VK_FORMAT_A2B10G10R10_UNORM_PACK32, VK_COLOR_SPACE_HDR10_ST2084_EXT);
    CHECK(info_of(core, h).state == KILN_RENDER_TEXTURE_READY);
    // a presented-picture capture next: the flag follows the picture held (the world one until the new one completes)
    c = once();
    CHECK(core.capture(h, &c, 200, b) == KILN_OK);
    CHECK((info_of(core, h).flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE) && (info_of(core, h).flags & KILN_RENDER_TEXTURE_PENDING));
    run_frame(core, 12, 200);
    i = info_of(core, h);
    CHECK(i.captures == 2 && !(i.flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE) && i.format == VK_FORMAT_B8G8R8A8_SRGB);
    // and that one does go stale when the picture format changes
    core.picture(VK_FORMAT_A2B10G10R10_UNORM_PACK32, VK_COLOR_SPACE_HDR10_ST2084_EXT);
    CHECK(info_of(core, h).reason == KILN_RENDER_TEXTURE_PICTURE_CHANGED);
}

// A texture holding a presented picture (HUD included) asked for a world capture: until the world picture is published,
// WORLD_CAPTURE stays off, so "Ready and WorldCapture" never describes a picture with the HUD in it.
static void world_flag_follows_the_picture_held() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    const KilnHandle h = make(core, 7, 64, 32, b);
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_READBACK);
    CHECK(core.capture(h, &c, 0, b) == KILN_OK);
    run_frame(core, 1, 0);
    CHECK(info_of(core, h).state == KILN_RENDER_TEXTURE_READY && !(info_of(core, h).flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE));
    c = once(KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_READBACK);
    CHECK(core.capture(h, &c, 10, b) == KILN_OK);
    KilnRenderTextureInfo i = info_of(core, h);
    CHECK(i.state == KILN_RENDER_TEXTURE_READY && (i.flags & KILN_RENDER_TEXTURE_PENDING) && !(i.flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE));
    CHECK(core.plan_world(10).size() == 1);
    core.world_recorded(h, 2, 10, true);
    CHECK(!(info_of(core, h).flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE));  // copied, not published: still the HUD picture
    CHECK(core.world_publish(3, 3, true).size() == 1);
    i = info_of(core, h);
    CHECK((i.flags & KILN_RENDER_TEXTURE_WORLD_CAPTURE) && !(i.flags & KILN_RENDER_TEXTURE_PENDING) && i.captures == 2);
}

static void world_repeat_and_no_source() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    const KilnHandle h = make(core, 7, 64, 32, b), plain = make(core, 7, 64, 32, b);
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT);
    c.interval_ms = 50;
    CHECK(core.capture(h, &c, 1000, b) == KILN_OK);
    KilnRenderCapture p = once(KILN_RENDER_CAPTURE_REPEAT);
    p.interval_ms = 50;
    CHECK(core.capture(plain, &p, 1000, b) == KILN_OK);
    CHECK(core.plan_world(1000).size() == 1);
    core.world_recorded(h, 5, 1000, false);
    CHECK(core.world_publish(1, 6, true).size() == 1);
    // still repeating: due again after the interval, not before (the tap writes no command in between)
    CHECK(core.world_due() == 1050);
    CHECK(core.plan_world(1020).empty());
    CHECK(core.plan_world(1050).size() == 1);
    // the game's frame has no upscaler pass: the waiting world capture (repeat included) is dropped with the refusal;
    // the presented-picture capture of the other texture is untouched (never a fallback either way)
    core.world_no_source("the game's anti-aliasing does not upscale (no upscaler pass)");
    KilnRenderTextureInfo i = info_of(core, h);
    CHECK(i.refusal == KILN_RENDER_TEXTURE_NO_WORLD_SOURCE && !(i.flags & (KILN_RENDER_TEXTURE_PENDING | KILN_RENDER_TEXTURE_REPEATING)));
    CHECK(std::strstr(i.detail, "does not upscale") != nullptr);
    CHECK(i.state == KILN_RENDER_TEXTURE_READY);  // the picture already in it stays
    CHECK(info_of(core, plain).flags & KILN_RENDER_TEXTURE_REPEATING);
    CHECK(core.plan(1050).size() == 1);
    CHECK(!core.world_wanted());
}

// A world capture the game never copies (no upscaler pass recorded at all: the main menu, a loading screen) is refused
// once it waited kWorldWaitMs; one in flight is not; the presented-picture captures are untouched.
static void world_stale_refusal() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    const KilnHandle h = make(core, 7, 64, 32, b), flying = make(core, 7, 64, 32, b), plain = make(core, 7, 64, 32, b);
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_REPEAT);
    c.interval_ms = 100;
    CHECK(core.capture(h, &c, 0, b) == KILN_OK);
    KilnRenderCapture w = once(KILN_RENDER_CAPTURE_WORLD);
    CHECK(core.capture(flying, &w, 0, b) == KILN_OK);
    KilnRenderCapture p = once();
    CHECK(core.capture(plain, &p, 0, b) == KILN_OK);
    CHECK(core.plan_world(0).size() == 2);
    core.world_recorded(flying, 1, 0, false);  // copied, its publication waits
    CHECK(core.world_stale(krtex::kWorldWaitMs - 1, krtex::kWorldWaitMs, "late") == 0);
    CHECK(core.world_stale(krtex::kWorldWaitMs, krtex::kWorldWaitMs, "the game drew no upscaler pass") == 1);
    const KilnRenderTextureInfo i = info_of(core, h);
    CHECK(i.refusal == KILN_RENDER_TEXTURE_NO_WORLD_SOURCE && !(i.flags & (KILN_RENDER_TEXTURE_PENDING | KILN_RENDER_TEXTURE_REPEATING)));
    CHECK(std::strstr(i.detail, "no upscaler pass") != nullptr);
    CHECK(core.world_unpublished() && (info_of(core, plain).flags & KILN_RENDER_TEXTURE_PENDING));
    CHECK(core.world_due() == UINT64_MAX);
}

static void kept_follow_the_plan() {
    krtex::Core core;
    const auto b = world_ok();
    auto c = once(KILN_RENDER_CAPTURE_WORLD);
    for (uint64_t i = 0; i < 6; ++i) {
        const auto t = make(core, 7, 64, 32, b);
        CHECK(core.capture(t, &c, i, b) == KILN_OK);
    }
    const auto due = core.peek_world(7, 0);
    const auto plan = core.plan_world(7);
    CHECK(due.size() == plan.size() && plan.size() == 4);
    for (size_t i = 0; i < plan.size(); ++i) CHECK(due[i].handle == plan[i].handle);
    krtex::Core big;
    for (uint64_t i = 0; i < 2; ++i) {
        const auto t = make(big, 7, 2560, 1800, b);
        CHECK(big.capture(t, &c, i, b) == KILN_OK);
    }
    CHECK(big.peek_world(7, 0).size() == 1 && big.plan_world(7).size() == 1);
}

static void world_end_in_flight() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    int gpu = 0;
    const KilnHandle h = make(core, 7, 64, 32, b);
    core.find(h)->gpu = &gpu;
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD);
    CHECK(core.capture(h, &c, 0, b) == KILN_OK);
    CHECK(core.plan_world(0).size() == 1);
    core.world_recorded(h, 3, 0, false);
    // released while the game's copy is in flight: ended now, its GPU record handed back (the glue keeps it until a
    // frame after the copy completed), and nothing is published into an ended texture
    std::vector<krtex::Retired> out;
    CHECK(core.release(h, out) == KILN_OK);
    CHECK(out.size() == 1 && out[0].gpu == &gpu);
    CHECK(core.world_publish(4, 4, true).empty());
    CHECK(info_of(core, h).state == KILN_RENDER_TEXTURE_ENDED && !core.world_unpublished());
    // a world stop between the copy and its publication ends it the same way
    const KilnHandle w = make(core, 7, 64, 32, b, 1);
    CHECK(core.capture(w, &c, 0, b) == KILN_OK);
    CHECK(core.plan_world(0).size() == 1);
    core.world_recorded(w, 9, 0, false);
    out.clear();
    core.world(1, false, out);
    CHECK(info_of(core, w).state == KILN_RENDER_TEXTURE_ENDED && info_of(core, w).reason == KILN_RENDER_TEXTURE_WORLD);
    CHECK(core.world_publish(5, 10, true).empty());
}

static void world_budget_and_window() {
    krtex::Core core;
    const krtex::Backend b = world_ok();
    // at most four world copies a game frame, the oldest first; the presented captures share the second's budget
    std::vector<KilnHandle> hs;
    for (int i = 0; i < 6; ++i) hs.push_back(make(core, 7, 16, 16, b));
    KilnRenderCapture c = once(KILN_RENDER_CAPTURE_WORLD);
    for (size_t i = 0; i < hs.size(); ++i) CHECK(core.capture(hs[i], &c, i, b) == KILN_OK);
    const std::vector<krtex::Job> jobs = core.plan_world(10);
    CHECK(jobs.size() == krtex::kFrameCaptures && jobs[0].handle == hs[0]);
    // the sampling window: the asked part of the render size inside a larger colour texture (dynamic resolution)
    float uv[4];
    CHECK(krtex::world_window(0, 0, 1, 1, 960, 540, 1920, 1080, uv) && uv[2] == 0.5f && uv[3] == 0.5f);
    CHECK(krtex::world_window(0.25f, 0.5f, 0.75f, 1, 1920, 1080, 1920, 1080, uv) && uv[0] == 0.25f && uv[1] == 0.5f);
    CHECK(!krtex::world_window(0, 0, 1, 1, 2000, 1080, 1920, 1080, uv));  // a render size past the texture: refused
    CHECK(!krtex::world_window(0, 0, 1, 1, 0, 1080, 1920, 1080, uv));
    CHECK(!krtex::world_window(0.5f, 0, 0.5f, 1, 1920, 1080, 1920, 1080, uv));
    // the colour formats a copy reads: linear float only (depth, UNORM and integer are refused)
    CHECK(krtex::world_source_format(VK_FORMAT_R16G16B16A16_SFLOAT) && krtex::world_source_format(VK_FORMAT_B10G11R11_UFLOAT_PACK32));
    CHECK(!krtex::world_source_format(VK_FORMAT_D32_SFLOAT) && !krtex::world_source_format(VK_FORMAT_R32_SFLOAT) &&
          !krtex::world_source_format(VK_FORMAT_R8G8B8A8_UNORM) && !krtex::world_source_format(0));
    // a world capture's pixels read back as they are (RGBA8 sRGB)
    const uint8_t px[4] = {10, 20, 30, 40};
    uint8_t out[4] = {};
    CHECK(krtex::to_rgba8(krtex::kWorldFormat, krtex::kWorldColorspace, px, 4, 1, 1, out) && out[0] == 10 && out[2] == 30 && out[3] == 255);
}

static void mip_chain() {
    // the mip chain helpers: level counts, chain bytes, per-level bytes
    CHECK(krtex::mip_levels_of(1, 1) == 1 && krtex::mip_levels_of(4, 4) == 3 && krtex::mip_levels_of(3, 2) == 2);
    CHECK(krtex::mip_levels_of(4096, 4096) == 13 && krtex::mip_levels_of(4096, 1) == 13);
    CHECK(krtex::mip_chain_bytes(4, 4) == 64 + 16 + 4 && krtex::mip_level_size(4, 4, 1) == 16 && krtex::mip_level_size(4, 4, 2) == 4);
    CHECK(krtex::mip_chain_bytes(4, 4, 1) == 64 && krtex::mip_level_size(5, 1, 1) == 8 && krtex::mip_level_size(5, 1, 2) == 4);
    // the tables say what the formulas do
    int off = 0;
    for (int v = 0; v < 256; ++v) off += krtex::srgb().byte(krtex::decode_srgb(static_cast<uint8_t>(v))) != v;
    CHECK(off == 0);
    for (int i = -100; i <= 100100; ++i) {
        const float x = static_cast<float>(i) / 100000.0f;
        off += std::abs(krtex::srgb().byte(x) - krtex::encode_srgb(x)) > (std::abs(krtex::encode_srgb(x + 2e-6f) - krtex::encode_srgb(x - 2e-6f)));
    }
    CHECK(off == 0);
    // weighted by alpha: a transparent neighbour does not darken an opaque texel, and the coverage averages (2 of 4: 128)
    {
        const uint8_t src[16] = {255, 0, 0, 255, 255, 0, 0, 255, 0, 0, 0, 0, 0, 0, 0, 0};
        uint8_t dst[4] = {};
        krtex::mip_half(src, 2, 2, 1, 1, dst);
        CHECK(dst[0] >= 250 && dst[1] <= 5 && dst[2] <= 5);
        CHECK(dst[3] >= 120 && dst[3] <= 135);
    }
    // all transparent: the colour stays (black there would come back as a dark edge once a level is filtered)
    {
        std::vector<uint8_t> src(16);
        for (int i = 0; i < 4; ++i) src[i * 4] = 200, src[i * 4 + 1] = 100;
        uint8_t dst[4] = {};
        krtex::mip_half(src.data(), 2, 2, 1, 1, dst);
        CHECK(dst[0] == 200 && dst[1] == 100 && dst[2] == 0 && dst[3] == 0);
    }
    // an odd side loses no row or column: every one of the 3x2 picture's texels counts the same (red, green, blue, white
    // and two black: 2 of 6 full in each colour, 156 as sRGB)
    {
        const uint8_t src[24] = {255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 0, 255,  // row 0: red, green, black
                                 0, 0, 255, 255, 255, 255, 255, 255, 0, 0, 0, 255};  // row 1: blue, white, black
        uint8_t dst[4] = {};
        krtex::mip_half(src, 3, 2, 1, 1, dst);
        CHECK(dst[0] >= 154 && dst[0] <= 158 && dst[1] == dst[0] && dst[2] == dst[0] && dst[3] == 255);
    }
    // and nothing shifts: a picture that is the same from left and right stays so, at every level and odd size
    for (uint32_t w : {5u, 7u, 9u, 13u, 31u}) {
        std::vector<uint8_t> src(size_t{w} * 4);
        for (uint32_t x = 0; x < w; ++x)
            for (uint32_t c = 0; c < 4; ++c) src[x * 4 + c] = c == 3 ? 255 : static_cast<uint8_t>(20 * std::min(x, w - 1 - x));
        const krtex::PixelSet set = krtex::make_pixel_set(std::vector<uint8_t>(src), w, 1, kMips);
        const uint8_t* level = set.rest->data();
        bool same = set.levels == krtex::mip_levels_of(w, 1);
        for (uint32_t l = 1; l < set.levels; ++l) {
            const uint32_t n = std::max(1u, w >> l);
            for (uint32_t x = 0; x < n; ++x) same = same && std::abs(level[x * 4] - level[(n - 1 - x) * 4]) <= 1 && level[x * 4 + 3] == 255;
            level += size_t{n} * 4;
        }
        CHECK(same && level == set.rest->data() + set.rest->size());
    }
    // one colour stays that colour down to the last level, whatever the size
    for (const auto& [w, h] : {std::pair{4u, 4u}, {3u, 2u}, {17u, 5u}, {1u, 9u}, {64u, 63u}}) {
        std::vector<uint8_t> px(size_t{w} * h * 4);
        for (size_t i = 0; i < px.size(); ++i) px[i] = "\x64\xc8\x21\xff"[i % 4];
        const krtex::PixelSet set = krtex::make_pixel_set(std::move(px), w, h, kMips | kKeep);
        CHECK(set.bytes() == krtex::mip_chain_bytes(w, h) && set.counted == set.bytes() + size_t{w} * h * 4);
        CHECK(std::memcmp(set.rest->data() + set.rest->size() - 4, "\x64\xc8\x21\xff", 4) == 0);
    }
    const krtex::PixelSet one = krtex::make_pixel_set(std::vector<uint8_t>(4), 1, 1, kMips);
    CHECK(one.levels == 1 && !one.rest && one.bytes() == 4 && !one.readback);
    // a PNG's size, from its header alone
    uint32_t w = 0, h = 0;
    const uint8_t png[24] = {0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n', 0, 0, 0, 13, 'I', 'H', 'D', 'R', 0, 0, 0x3e, 0x80, 0, 0, 1, 2};
    CHECK(krtex::png_size(png, sizeof png, &w, &h) && w == 16000 && h == 258);
    CHECK(!krtex::png_size(png, 23, &w, &h) && !krtex::png_size(nullptr, 24, &w, &h));
    uint8_t other[24];
    std::memcpy(other, png, sizeof other);
    other[13] = 'X';
    CHECK(!krtex::png_size(other, sizeof other, &w, &h));
}

static void uploads() {
    krtex::Core core;
    krtex::Backend b = drawing();
    // validation
    const KilnHandle t = make(core, 7, 4, 4, b);
    CHECK(core.set_pixels(t, {}, 0, b) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.set_pixels(t, krtex::make_pixel_set(std::vector<uint8_t>(16), 2, 2, 0), 0, b) == KILN_ERR_INVALID_ARGUMENT);  // another size
    CHECK(put(core, t, 200, 0x8000, 0, b) == KILN_ERR_INVALID_ARGUMENT);  // an unknown flag
    CHECK(put(core, 999, 200, 0, 0, b) == KILN_ERR_NOT_FOUND);
    krtex::Backend server = b;
    server.client = false;
    CHECK(put(core, t, 200, 0, 0, server) == KILN_ERR_UNAVAILABLE);  // an upload needs the client
    krtex::Backend off = b;
    off.overlay = 2;
    CHECK(put(core, t, 200, 0, 0, off) == KILN_ERR_UNAVAILABLE && info_of(core, t).refusal == KILN_RENDER_TEXTURE_OVERLAY_OFF);
    // an unreadable swapchain does not stop an upload: it never reads the game's picture (it queues)
    b.readable = false;
    CHECK(put(core, t, 200, 0, 0, b) == KILN_OK);
    b.readable = true;
    // queued in the capture budget's order; a submitted frame publishes it
    CHECK(put(core, t, 200, kMips | kKeep, 100, b) == KILN_OK);
    CHECK(core.any_due(100) && core.next_due() == 100);
    CHECK(info_of(core, t).flags & KILN_RENDER_TEXTURE_PENDING);
    CHECK(core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_EMPTY && kept(core, t) == -1);  // nothing shown yet
    CHECK(core.plan(100).empty());  // not in a staging buffer yet
    run_frame(core, 1, 100);
    CHECK(info_of(core, t).state == KILN_RENDER_TEXTURE_READY && !(info_of(core, t).flags & KILN_RENDER_TEXTURE_PENDING));
    CHECK(core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    CHECK(info_of(core, t).flags & KILN_RENDER_TEXTURE_PIXELS);  // the read-back is ready at once (the copy is kept)
    const krtex::PixelSet& shown = core.find(t)->shown;
    CHECK(shown.levels == 3 && kept(core, t) == 200 && shown.base->size() == 64 && !shown.rest);  // the chain is on the GPU only
    CHECK(!core.any_due(1000) && core.next_due() == UINT64_MAX);
    // without the flag nothing stays in the computer's memory
    CHECK(put(core, t, 90, 0, 150, b) == KILN_OK && kept(core, t) == 200);
    run_frame(core, 2, 150);
    CHECK(core.find(t)->shown.levels == 1 && !core.find(t)->shown.base && !(info_of(core, t).flags & KILN_RENDER_TEXTURE_PIXELS));
    // a set replaces a waiting capture; a later capture replaces the pixels
    KilnRenderCapture c = once();
    CHECK(core.capture(t, &c, 200, b) == KILN_OK && core.find(t)->pending);
    CHECK(put(core, t, 200, 0, 210, b) == KILN_OK && !core.find(t)->pending);
    run_frame(core, 3, 210);
    CHECK(core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    CHECK(core.capture(t, &c, 300, b) == KILN_OK && core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    run_frame(core, 4, 300);
    CHECK(core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PICTURE && !core.find(t)->shown);
    // an SDR/HDR switch keeps a mod's own pixels (format-independent, as a world capture's picture is)
    CHECK(put(core, t, 200, 0, 400, b) == KILN_OK);
    run_frame(core, 5, 400);
    core.picture(VK_FORMAT_A2B10G10R10_UNORM_PACK32, VK_COLOR_SPACE_HDR10_ST2084_EXT);
    CHECK(info_of(core, t).state == KILN_RENDER_TEXTURE_READY && core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    // uploads share the per-frame capture budget: at most kFrameCaptures, the oldest first, and no more staged than that
    krtex::Core core2;
    std::vector<KilnHandle> many;
    for (int i = 0; i < 6; ++i) {
        many.push_back(make(core2, 7, 16, 16, b));
        CHECK(put(core2, many.back(), 7, 0, 10 + i, b) == KILN_OK);
    }
    CHECK(stage(core2) == krtex::kFrameCaptures && stage(core2) == 0);
    const std::vector<krtex::Job> jobs = core2.plan(20);
    CHECK(jobs.size() == krtex::kFrameCaptures && jobs[0].handle == many[0] && jobs[0].upload);
    // the memory of the newest picture counts against the tested numbers, and the caller is told
    krtex::Core core3;
    const KilnHandle big = make(core3, 7, 4096, 2048, b);
    uint32_t over = 0;
    CHECK(put(core3, big, 1, 0, 0, b, &over) == KILN_OK && !over);
    CHECK(put(core3, big, 1, kMips | kKeep, 0, b, &over) == KILN_OK && !over);
    CHECK(core3.find(big)->counted_all() == krtex::mip_chain_bytes(4096, 2048) + (32ull << 20));
    CHECK(put(core3, big, 1, 0, 0, b, &over) == KILN_OK && !over);  // the newest takes the others' place
    CHECK(core3.find(big)->counted_all() == (32ull << 20));
    krtex::Core photos;
    uint64_t sum = 0;
    for (int i = 0; i < 3; ++i) {
        const auto h = make(photos, 7, 2048, 2048, b, 1, &over);
        CHECK(!over && put(photos, h, 1, kMips, i, b, &over) == KILN_OK && !over);
        const uint64_t bytes = photos.find(h)->counted_all();
        run_frame(photos, i + 1, i);
        CHECK(photos.find(h)->counted_all() == bytes);
        sum += bytes;
    }
    CHECK(sum == (64ull << 20) - 4);
    run_frame(core3, 1, 1);
    CHECK(put(core3, big, 2, kKeep, 2, b) == KILN_OK);
    run_frame(core3, 2, 2);
    CHECK(core3.find(big)->counted_all() == (96ull << 20));  // two alternating images, one readable copy
    b.world = true;
    auto world = once(KILN_RENDER_CAPTURE_WORLD | KILN_RENDER_CAPTURE_READBACK);
    CHECK(core3.capture(big, &world, 3, b) == KILN_OK && core3.find(big)->counted_all() == (96ull << 20));
    core3.world_recorded(big, 3, 3, true);
    core3.world_publish(4, 4, true);
    CHECK(core3.find(big)->counted_all() == (96ull << 20));
    b.format = VK_FORMAT_R16G16B16A16_SFLOAT;
    auto hdr = once(KILN_RENDER_CAPTURE_READBACK);
    CHECK(core3.capture(big, &hdr, 5, b) == KILN_OK && core3.find(big)->counted_all() == (128ull << 20));
    CHECK(put(core3, big, 3, 0, 6, b) == KILN_OK && core3.find(big)->counted_all() == (32ull << 20));
    // a texture made while the game's picture cannot be copied says so and takes pictures all the same
    b.readable = false;
    const KilnHandle blind = make(core3, 7, 4, 4, b);
    CHECK(info_of(core3, blind).state == KILN_RENDER_TEXTURE_WAITING && info_of(core3, blind).reason == KILN_RENDER_TEXTURE_UNREADABLE &&
          info_of(core3, blind).detail[0]);
    core3.picture_works(b);
    CHECK(info_of(core3, blind).reason == KILN_RENDER_TEXTURE_UNREADABLE);
    b.readable = true;
    core3.picture_works(b);
    CHECK(info_of(core3, blind).reason == KILN_RENDER_TEXTURE_OK && !info_of(core3, blind).detail[0]);
}

static void upload_interleavings() {
    krtex::Core core;
    krtex::Backend b = drawing();
    // a set that arrives after an earlier one was recorded: the recorded one shows, then the newer one (a mod that sets a
    // picture every frame gets pictures on the screen), and what is read is always what shows
    const KilnHandle t = make(core, 7, 4, 4, b);
    CHECK(put(core, t, 10, kKeep, 100, b) == KILN_OK && stage(core) == 1 && core.plan(100).size() == 1);
    core.set_recorded(t, 1, 100);  // the overlay frame recorded it (the glue marks it)
    CHECK(core.plan(100).empty() && !core.any_due(100));
    CHECK(put(core, t, 20, kKeep, 101, b) == KILN_OK && kept(core, t) == -1);  // a newer set lands before frame_end
    CHECK(core.set_publish(1, 1, true, 101) == std::vector<KilnHandle>{t} && kept(core, t) == 10);
    CHECK(core.any_due(101) && (info_of(core, t).flags & KILN_RENDER_TEXTURE_PENDING));  // the newer one waits for the next frame
    run_frame(core, 2, 102);
    CHECK(kept(core, t) == 20 && core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PIXELS);
    // a frame that never ran: recorded again; and not when a capture was asked for since (the later request)
    CHECK(put(core, t, 30, kKeep, 110, b) == KILN_OK);
    run_frame(core, 3, 110, false);
    CHECK(kept(core, t) == 20 && core.any_due(110));
    KilnRenderCapture c = once();
    CHECK(stage(core) == 0 && core.plan(111).size() == 1);
    core.set_recorded(t, 4, 111);
    CHECK(core.capture(t, &c, 112, b) == KILN_OK);
    CHECK(core.set_publish(4, 4, false, 113).empty() && !core.find(t)->set_waits() && kept(core, t) == 20);
    run_frame(core, 5, 114);
    CHECK(core.content_of(t) == KILN_RENDER_TEXTURE_CONTENT_PICTURE);
    // a capture whose frame never ran is not asked again when a set came since
    CHECK(core.capture(t, &c, 120, b) == KILN_OK && core.plan(120).size() == 1);
    core.recorded(t, 6, 6, 120, VK_FORMAT_B8G8R8A8_SRGB, VK_COLOR_SPACE_SRGB_NONLINEAR_KHR, false, false);
    CHECK(put(core, t, 40, kKeep, 121, b) == KILN_OK);
    core.frame_end(6, false, 122);
    CHECK(!core.find(t)->pending);
    run_frame(core, 7, 123);
    CHECK(kept(core, t) == 40);
    // refused on its way to the graphics card: what shows stays, the reason is said, and the next set is taken
    CHECK(put(core, t, 50, kKeep, 130, b) == KILN_OK && core.take(t));
    core.set_failed(t, KILN_RENDER_TEXTURE_GPU_MEMORY, "no memory");
    CHECK(kept(core, t) == 40 && info_of(core, t).state == KILN_RENDER_TEXTURE_READY && info_of(core, t).refusal == KILN_RENDER_TEXTURE_GPU_MEMORY &&
          !std::strcmp(info_of(core, t).detail, "no memory") && !(info_of(core, t).flags & KILN_RENDER_TEXTURE_PENDING));
    CHECK(put(core, t, 60, kKeep, 131, b) == KILN_OK && info_of(core, t).refusal == KILN_RENDER_TEXTURE_OK && !info_of(core, t).detail[0]);
    run_frame(core, 8, 131);
    CHECK(kept(core, t) == 60);
    // a newer set takes the place of one waiting where that one stood
    const KilnHandle u = make(core, 7, 4, 4, b), v = make(core, 7, 4, 4, b);
    CHECK(put(core, u, 1, 0, 200, b) == KILN_OK && put(core, v, 1, 0, 201, b) == KILN_OK && put(core, u, 2, 0, 202, b) == KILN_OK);
    CHECK(core.to_stage() == (std::vector<KilnHandle>{u, v}));
    std::vector<krtex::Retired> ended;
    core.end_owner(7, KILN_RENDER_TEXTURE_OWNER, true, ended);
    CHECK(core.to_stage().empty() && !core.any_due(300));
    // a set on a texture whose world copy is on its way: that copy shows first, then the set
    const krtex::Backend wb = world_ok();
    const KilnHandle w = make(core, 8, 4, 4, wb);
    KilnRenderCapture wc = once(KILN_RENDER_CAPTURE_WORLD);
    CHECK(core.capture(w, &wc, 0, wb) == KILN_OK && core.plan_world(300).size() == 1);
    core.world_recorded(w, 3, 300, false);
    CHECK(core.content_of(w) == KILN_RENDER_TEXTURE_CONTENT_EMPTY);  // not published yet
    CHECK(put(core, w, 30, kKeep, 301, wb) == KILN_OK && stage(core) == 1 && core.plan(301).empty());
    CHECK(!core.world_publish(9, 4, true).empty() && core.content_of(w) == KILN_RENDER_TEXTURE_CONTENT_WORLD);
    run_frame(core, 10, 302);
    CHECK(core.content_of(w) == KILN_RENDER_TEXTURE_CONTENT_PIXELS && kept(core, w) == 30);
    // a set replaces a world capture the game's frame has not copied yet
    CHECK(core.capture(w, &wc, 310, wb) == KILN_OK && put(core, w, 31, kKeep, 311, wb) == KILN_OK);
    CHECK(core.plan_world(311).empty() && !core.world_wanted());
    run_frame(core, 11, 311);
    CHECK(kept(core, w) == 31);
}

int main() {
    kept_follow_the_plan();
    limits_and_refusals();
    capture_requests();
    mip_chain();
    uploads();
    upload_interleavings();
    budget();
    ends();
    capability();
    conversion_and_rect();
    world_refusals();
    world_schedule_and_publication();
    world_flag_follows_the_picture_held();
    world_repeat_and_no_source();
    world_stale_refusal();
    world_end_in_flight();
    world_budget_and_window();
    std::printf("render_texture_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
