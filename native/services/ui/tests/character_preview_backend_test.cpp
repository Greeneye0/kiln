// SPDX-License-Identifier: MIT
// Linux host only (kiln#167 steps 2c and 3): kiln.preview's engine backend. Part 1 drives the pure backend
// (character_preview_backend.h) with a fake engine and a fake overlay bridge; part 2 drives the real service glue
// (character_preview.cpp) through its recording hooks over fake game memory, fake engine functions and the REAL
// external-texture registry with a fake overlay device (vk_bridge_fake.h): publication, the draw lookup, drain before
// reuse and release, resize, swapchain recreation, the overlay going off, ui.character_preview. No game, GPU or Wine.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <string>
#include <unordered_map>
#include <vector>
#include <sys/wait.h>
#include <thread>
#include <unistd.h>
#include "../character_preview.cpp"
#include "services/kiln_assets.h"
#include "services/kiln_types.h"
#include "gf_lookup_count.h"
#include "services/game_functions_core.h"
#include "vk_bridge_fake.h"

namespace kui {
static KilnHandle next_image = 100;
static std::unordered_map<KilnHandle, KilnOwner> images;
KilnHandle image_create_preview(KilnOwner owner, uint32_t, uint32_t) {
    images[++next_image] = owner;
    return next_image;
}
void image_preview_resize(KilnHandle, uint32_t, uint32_t) {}
void image_free(KilnHandle h) { images.erase(h); }
static uint64_t presents = 0;
uint64_t vk_presents() { return presents; }
}
// kiln.render's GPU frame clock (gpu_frames.cpp; its own test is gpu_frames_test.cpp): the applications RecordFrame's
// entry link handed it
namespace kui::gpu_frames {
static std::vector<uintptr_t> noted;
void note_application(uintptr_t app) { noted.push_back(app); }
}
// kiln.ui.native_image's glue (native_images.cpp; its own tests: native_images_test.cpp, native_images_sigdb_test.py):
// the applications the RecordHook link handed its pump
namespace kui::native_images {
static std::vector<uintptr_t> pumped;
bool busy() { return false; }
void frame(uintptr_t app) { pumped.push_back(app); }
}
// a second view's room (view_room.cpp; its own test is view_reserve_test.cpp): the one count of the renderer's scenes, and what
// the renderer's start told it
namespace kui::wview {
static Ledger ledger;
static uint32_t told_scenes, told_previews, starts;
Ledger& scenes() { return ledger; }
void renderer_starts(uintptr_t config, uint32_t scenes_at, uint32_t limit_at, uint32_t scenes, uint32_t previews) {
    uint32_t now = 0;
    std::memcpy(&now, reinterpret_cast<const void*>(config + scenes_at), sizeof now);
    ++starts, told_scenes = now == scenes && scenes_at == 0x64 && limit_at == 0x68 ? scenes : 0, told_previews = previews;
    ledger.opened(scenes, previews, 1);
}
}
// the character overlay's pump (overlay_store.cpp; its own tests: overlay_store_test.cpp)
namespace kui::overlay_store {
bool busy() { return false; }
void frame(uintptr_t) {}
}
// the kept pictures of the world (scene_picture.cpp; its own tests: scene_picture_test.cpp)
namespace kui::scene_pictures {
bool busy() { return false; }
void frame(uintptr_t) {}
}
#include "work_time_stub.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL line %d: %s\n", __LINE__, #x); } } while (0)

using namespace kpreview;

static Guid guid_of(std::initializer_list<int> bytes) {
    Guid g{};
    size_t n = 0;
    for (const int b : bytes) g[n++] = static_cast<uint8_t>(b);
    return g;
}
template <class T> static T at(const Options& o, size_t offset) {
    T v{};
    std::memcpy(&v, o.data() + offset, sizeof v);
    return v;
}

// ---------------- the stock callers' layouts (since 0.2.0-dev.32.16 sigdb captures, not Kiln's numbers) ----------------
// The factory call's config and result (ClientCreate, rsp slots) and the target description (StockTarget, rbp slots) as
// the game's code lays them out: the d8 bytes every client 26430625..27093864 has there (ui_layouts_sigdb_test.py).
static FactorySlots stock_factory() {
    FactorySlots s;
    s.config = 0x40, s.resources = 0x40, s.renderer = 0x48, s.shared = 0x50, s.color_helper = 0x58, s.size = 0x60;
    s.flag = 0x68, s.result = 0x20, s.status = 0x20, s.made = 0x28;
    return s;
}
static TargetSlots stock_target() {
    TargetSlots s;
    s.desc = 0xc8, s.width = 0xcc, s.height = 0xd0, s.depth = 0xd4, s.flags = 0xd8, s.kind = 0xdc, s.format = 0xdd;
    s.usage = 0xde, s.zero_q0 = 0xe0, s.zero_q1 = 0xe8, s.zero_d = 0xf0, s.zero_b0 = 0xf4, s.zero_b1 = 0xf6;
    return s;
}
static void captured_layouts() {
    // the factory: the config's fields and the result's status and instance, as 0.2.0-dev.32.13 compiled them in
    FactoryLayout f;
    CHECK(resolve_factory_layout(stock_factory(), 0x30, 0x20, &f));
    CHECK(f.resources == 0 && f.renderer == 8 && f.shared == 0x10 && f.color_helper == 0x18 && f.size == 0x20 && f.flag == 0x28);
    CHECK(f.status == 0 && f.made == 8);
    uint8_t config[0x30];
    std::memset(config, 0xee, sizeof config);
    fill_factory_config(config, sizeof config, f, 0x1111, 0x2222, 0x3333, 0x4444, 0x5555);
    uint64_t q = 0;
    std::memcpy(&q, config + 0x00, 8); CHECK(q == 0x1111);
    std::memcpy(&q, config + 0x08, 8); CHECK(q == 0x2222);
    std::memcpy(&q, config + 0x10, 8); CHECK(q == 0x3333);
    std::memcpy(&q, config + 0x18, 8); CHECK(q == 0x4444);
    std::memcpy(&q, config + 0x20, 8); CHECK(q == 0x5555);
    CHECK(config[0x28] == 0 && config[0x2f] == 0);  // the flag and the rest: zero, as Kiln's zeroed struct had them
    // another build's layout (size and colour helper swapped, the blocks lower in the frame): the fields follow it
    FactorySlots moved = stock_factory();
    moved.config = 0x30, moved.resources = 0x30, moved.renderer = 0x38, moved.shared = 0x40, moved.size = 0x48;
    moved.color_helper = 0x50, moved.flag = 0x58, moved.result = 0x10, moved.status = 0x10, moved.made = 0x18;
    CHECK(resolve_factory_layout(moved, 0x30, 0x20, &f) && f.size == 0x18 && f.color_helper == 0x20 && f.flag == 0x28);
    std::memset(config, 0xee, sizeof config);
    fill_factory_config(config, sizeof config, f, 0x1111, 0x2222, 0x3333, 0x4444, 0x5555);
    std::memcpy(&q, config + 0x18, 8); CHECK(q == 0x5555);
    std::memcpy(&q, config + 0x20, 8); CHECK(q == 0x4444);
    // refusals: all or nothing, the result untouched
    const FactoryLayout keep = f;
    auto refused = [&](FactorySlots s, size_t config_room = 0x30, size_t result_room = 0x20) {
        FactoryLayout out = keep;
        return !resolve_factory_layout(s, config_room, result_room, &out) && out.size == keep.size && out.made == keep.made;
    };
    FactorySlots bad = stock_factory();
    bad.resources = 0x3f;  // a field before the config
    CHECK(refused(bad));
    bad = stock_factory(), bad.flag = 0x70;  // the flag past Kiln's 0x30 bytes
    CHECK(refused(bad));
    bad = stock_factory(), bad.size = 0x6c;  // a qword that would end past the room
    CHECK(refused(bad));
    bad = stock_factory(), bad.status = 0x1f;  // the status before the result
    CHECK(refused(bad));
    bad = stock_factory(), bad.made = 0x3a;  // the instance past the result's room
    CHECK(refused(bad));
    bad = stock_factory(), bad.renderer = 0x44;  // two fields over each other
    CHECK(refused(bad));
    bad = stock_factory(), bad.made = 0x20;  // the instance on the status byte
    CHECK(refused(bad));
    CHECK(refused(stock_factory(), 0x28));  // a room that does not hold the flag
    CHECK(refused(stock_factory(), 0x30, 0x0f));
    // the description: rbp slots below zero (C8 = -0x38), the fields from there
    TargetLayout t;
    size_t extent = 0;
    CHECK(resolve_target_layout(stock_target(), 0x30, &t, &extent));
    CHECK(t.width == 4 && t.height == 8 && t.depth == 0xc && t.flags == 0x10 && t.kind == 0x14 && t.format == 0x15 &&
          t.usage == 0x16 && extent == 0x2f);
    uint8_t d[0x30];
    std::memset(d, 0xee, sizeof d);
    fill_target_description(d, sizeof d, t, 1920, 1080, 1, 0x1010001, 1, 0x2b, 0x4c);
    uint32_t v = 0;
    std::memcpy(&v, d + 4, 4); CHECK(v == 1920);
    std::memcpy(&v, d + 8, 4); CHECK(v == 1080);
    std::memcpy(&v, d + 0xc, 4); CHECK(v == 1);
    std::memcpy(&v, d + 0x10, 4); CHECK(v == 0x1010001);
    uint16_t u = 0;
    std::memcpy(&u, d + 0x16, 2); CHECK(u == 0x4c);
    CHECK(d[0] == 0 && d[0x14] == 1 && d[0x15] == 0x2b && d[0x18] == 0 && d[0x2e] == 0 && d[0x2f] == 0);
    TargetSlots swapped = stock_target();  // width and height the other way round: followed
    swapped.width = 0xd0, swapped.height = 0xcc;
    CHECK(resolve_target_layout(swapped, 0x30, &t, &extent) && t.width == 8 && t.height == 4 && extent == 0x2f);
    TargetSlots tb = stock_target();
    tb.zero_b1 = 0x08;  // past the frame pointer: out of the description
    CHECK(!resolve_target_layout(tb, 0x30, &t, &extent));
    tb = stock_target(), tb.width = 0xc4;  // before the description
    CHECK(!resolve_target_layout(tb, 0x30, &t, &extent));
    tb = stock_target(), tb.zero_b1 = 0xf8;  // its last byte past Kiln's room
    CHECK(!resolve_target_layout(tb, 0x30, &t, &extent));
    tb = stock_target(), tb.format = 0xdc;  // the format on the kind byte
    CHECK(!resolve_target_layout(tb, 0x30, &t, &extent));
    tb = stock_target(), tb.usage = 0xdd;  // the usage over the format
    CHECK(!resolve_target_layout(tb, 0x30, &t, &extent));
    CHECK(!resolve_target_layout(stock_target(), 0x2e, &t, &extent));
}

// ---------------- part 0: pure rules ----------------
static void pure_rules() {
    // the engine clock (0x140861990+0x3e8..+0x43f)
    constexpr int64_t inf = INT64_MAX, ninf = INT64_MIN;
    CHECK(elapsed_time(1000, 400) == 600 && elapsed_time(5, 5) == 0 && elapsed_time(-3, 4) == -7);
    CHECK(elapsed_time(inf, inf) == 0 && elapsed_time(inf, 7) == inf && elapsed_time(ninf, ninf) == 0);
    CHECK(elapsed_time(ninf, 7) == ninf && elapsed_time(7, inf) == ninf && elapsed_time(7, ninf) == inf);
    // GUIDs as 0x1402b1ab0 parses them, and 0x140223400's hash
    Guid g{};
    CHECK(parse_engine_guid("d86c7efa-d930-40d3-b1df-348406c20af4", 36, &g));
    CHECK(g == guid_of({0xfa, 0x7e, 0x6c, 0xd8, 0x30, 0xd9, 0xd3, 0x40, 0xb1, 0xdf, 0x34, 0x84, 0x06, 0xc2, 0x0a, 0xf4}));
    CHECK(parse_engine_guid("001b080f-0069-419c-b981-5ca01ffcb1d1", 36, &g) && engine_guid_hash(g) == 0x9e099cfcu);
    CHECK(parse_engine_guid("853BC4C5-C554-4416-B5B9-122AED6659C6", 36, &g));
    CHECK(g == guid_of({0xc5, 0xc4, 0x3b, 0x85, 0x54, 0xc5, 0x16, 0x44, 0xb5, 0xb9, 0x12, 0x2a, 0xed, 0x66, 0x59, 0xc6}));
    CHECK(!parse_engine_guid("d86c7efa-d930-40d3-b1df-348406c20af", 35, &g));
    CHECK(!parse_engine_guid("d86c7efa_d930-40d3-b1df-348406c20af4", 36, &g));
    CHECK(!parse_engine_guid("d86c7efa-d930-40d3-b1df-348406c20afg", 36, &g));
    CHECK(engine_guid_hash(Guid{}) == 0 && !initialized(Guid{}));
    // the camera: look-at and distance as authored, pitch/yaw/FOV times degrees-to-radians
    const float raw[7] = {1, 2, 3, 4, 90, 180, 45};
    const float d2r = static_cast<float>(3.14159265358979323846 / 180.0);
    const Camera cam = camera_from_view(raw, d2r);
    CHECK(cam.v[0] == 1 && cam.v[3] == 4 && cam.v[4] == 90 * d2r && cam.v[5] == 180 * d2r && cam.v[6] == 45 * d2r);
    // fences: two more engine frames by epoch AND presents, even from a zero present origin
    const uint64_t f = fence_of({10, 50});
    CHECK(fence_done(0, {0, 0}) && !fence_done(f, {11, 60}) && !fence_done(f, {12, 51}) && fence_done(f, {12, 52}));
    CHECK(!fence_done(fence_of({10, 0}), {12, 0}) && !fence_done(fence_of({10, 0}), {11, 900}));
    CHECK(!fence_done(fence_of({10, 0}), {12, 1}) && fence_done(fence_of({10, 0}), {12, 2}));
    CHECK(fence_done(fence_of({0xffffffffu, 0xffffffffu}), {1, 1}));  // wraps
    // the options record: every field of the stock description's tail, zero padding, the validity byte
    Inputs in;
    for (size_t n = 0; n != kPrefixBytes; ++n) in.prefix[n] = static_cast<uint8_t>(n * 7);
    in.prefix_mask = 0x11; in.selection_mask = 0x22; in.hair_color = 0x33; in.beard_color = 0x44; in.gender = 1;
    SceneRefs refs;
    refs.scene.fill(0x5c); refs.post.fill(0x9d);
    DescriptionConstants k;
    k.animation.fill(0xa1); k.gender0.fill(0xb0); k.gender1.fill(0xb1); k.hash = 0x9e099cfc;
    Options o;
    o.fill(0xee);
    build_options(o, in, cam, refs, k, 0.5f, 320, 240);
    using L = OptionsLayout;
    CHECK(std::memcmp(o.data(), in.prefix.data(), kPrefixBytes) == 0);
    CHECK(at<float>(o, L::camera) == 1 && at<float>(o, L::camera + 24) == 45 * d2r);
    CHECK(at<float>(o, L::rect) == 0 && at<float>(o, L::rect + 4) == 0 && at<float>(o, L::rect + 8) == 320 && at<float>(o, L::rect + 12) == 240);
    CHECK(o[L::scene] == 0x5c && o[L::scene + 15] == 0x5c && o[L::post] == 0x9d && o[L::post + 15] == 0x9d);
    CHECK(o[L::animation] == 0xa1 && o[L::gender] == 0xb1 && o[L::gender + 15] == 0xb1);
    CHECK(o[L::flag0] == 0 && o[L::flag1] == 1 && o[0x8ae] == 0 && o[0x8af] == 0);
    CHECK(at<uint32_t>(o, L::hair) == 0x33 && at<uint32_t>(o, L::beard) == 0x44 && at<uint32_t>(o, L::hash) == 0x9e099cfc);
    CHECK(at<float>(o, L::rotation) == 0.5f && at<float>(o, L::optional_value) == 0 && o[L::optional_on] == 0);
    CHECK(o[0x8c5] == 0 && o[0x8c6] == 0 && o[0x8c7] == 0);
    CHECK(at<uint32_t>(o, L::prefix_mask) == 0x11 && at<uint32_t>(o, L::selection_mask) == 0x22);
    CHECK(o[L::valid] == 1 && o[0x8d1] == 0 && o[0x8d2] == 0 && o[0x8d3] == 0 && o.size() == 0x8d4);
    in.gender = 0;
    build_options(o, in, cam, refs, k, 0, 1, 1);
    CHECK(o[L::gender] == 0xb0);
    in.gender = 2;
    build_options(o, in, cam, refs, k, 0, 1, 1);
    CHECK(o[L::gender] == 0 && o[L::gender + 15] == 0);  // any other value: the zero GUID, as stock
}

// ---------------- part 1: the backend over a fake engine ----------------
struct FakeEngine final : Engine {
    unsigned creates = 0, destroys = 0, allocs = 0, releases = 0, updates = 0, renders = 0;
    bool fail_create = false, fail_destroy = false, fault_render = false, pending = false, fault_alloc = false, skip_render = false;
    bool not_vulkan = false, cube = false, fault_texture = false;
    std::vector<uint64_t> attempted;  // every target a render was asked for, recorded or not
    uint64_t next_ref = 0x5000;
    std::set<uint64_t> live_refs;
    std::set<uintptr_t> live_previews;
    std::vector<uint64_t> rendered, released;
    std::vector<std::pair<uint32_t, uint32_t>> sizes;
    std::map<uint64_t, std::pair<uint32_t, uint32_t>> ref_size;
    int64_t elapsed = -1, now = -1;
    uintptr_t context = 0, destroyed_with = 0;
    float rotation = -999.0f;
    Call create(uintptr_t client, uintptr_t* preview) override {
        ++creates;
        if (fail_create) return Call::failed;
        *preview = 0x7000 + creates + (client << 8);
        live_previews.insert(*preview);
        return Call::ok;
    }
    Call destroy(uintptr_t client, uintptr_t preview) override {
        ++destroys;
        if (fail_destroy) return Call::failed;
        destroyed_with = client;
        live_previews.erase(preview);
        return Call::ok;
    }
    Call allocate(uintptr_t, uint32_t w, uint32_t h, ImageRef* out) override {
        ++allocs;
        if (fault_alloc) return Call::faulted;
        out->lo = ++next_ref; out->hi = 7;
        live_refs.insert(out->lo);
        sizes.push_back({w, h});
        ref_size[out->lo] = {w, h};
        return Call::ok;
    }
    Call release(uintptr_t, ImageRef* ref) override {
        ++releases;
        released.push_back(ref->lo);
        live_refs.erase(ref->lo);
        *ref = {};
        return Call::ok;
    }
    Call update(uintptr_t, const Options& o, int64_t n, int64_t e) override {
        ++updates; now = n; elapsed = e;
        std::memcpy(&rotation, o.data() + OptionsLayout::rotation, sizeof rotation);
        return Call::ok;
    }
    Call render(uintptr_t, const ImageRef& target, uintptr_t ctx, const Options& o) override {
        attempted.push_back(target.lo);
        if (fault_render) return Call::faulted;
        if (skip_render) return Call::failed;  // resources unresolved: Render returns without recording
        ++renders;
        rendered.push_back(target.lo);
        context = ctx;
        return o[OptionsLayout::valid] == 1 ? Call::ok : Call::failed;
    }
    Call published(const ImageRef& target, PublishedTarget* out) override {
        if (pending) return Call::failed;
        out->width = ref_size[target.lo].first; out->height = ref_size[target.lo].second; out->format = 0x25;
        return Call::ok;
    }
    static uint64_t image_of(uint64_t ref) { return 0x1000000 + ref; }
    Call texture(const ImageRef& target, TextureFacts* out, const char** why) override {
        if (fault_texture) return Call::faulted;
        if (not_vulkan) return *why = "the game's graphics device for the preview target is not its Vulkan backend", Call::failed;
        out->image = image_of(target.lo); out->device = 0xDE;
        out->width = ref_size[target.lo].first; out->height = ref_size[target.lo].second;
        out->layers = 1; out->type = cube ? 3 : 1; out->format = 0x25; out->samples = 1; out->mips = 1; out->usage = 0x4c;
        return Call::ok;
    }
};

// The overlay's external textures as the backend sees them. A texture is idle unless the test says a frame that
// sampled it is in flight; gone once released and idle (or, with `deferred`, only after the overlay's next collect()).
struct FakeBridge final : Bridge {
    struct Tex {
        TextureFacts f;
        uint32_t state = kTexPending;
        bool released = false, busy = false, collected = false;
        char why[112] = "";
    };
    std::map<uint64_t, Tex> t;
    uint64_t next = 0;
    unsigned adds = 0;
    size_t budget = 16;
    bool deferred = false;
    size_t live() const {
        size_t n = 0;
        for (const auto& [id, x] : t) n += !(x.released && (x.collected || !deferred) && !x.busy);
        return n;
    }
    uint64_t add(const TextureFacts& f) override {
        if (live() >= budget) return 0;
        ++adds;
        t[++next].f = f;
        return next;
    }
    void release(uint64_t id) override { if (t.count(id)) t[id].released = true; }
    uint32_t state(uint64_t id, char (*why)[112]) override {
        if (!t.count(id) || t[id].released) return kTexUnknown;
        if (why) std::snprintf(*why, sizeof *why, "%s", t[id].why);
        return t[id].state;
    }
    bool idle(uint64_t id) override { return !t.count(id) || !t[id].busy; }
    bool gone(uint64_t id) override {
        if (!t.count(id)) return true;
        const Tex& x = t[id];
        return x.released && !x.busy && (!deferred || x.collected);
    }
    void collect() { for (auto& [id, x] : t) if (x.released && !x.busy) x.collected = true; }
};

static FrameState frame_at(uint32_t epoch, uint32_t presents, bool inputs = true, uintptr_t client = 0xC1) {
    FrameState f;
    f.app = 0xA11; f.client = client; f.context = 0xF00 + epoch; f.ready = client != 0; f.inputs = inputs;
    f.now = epoch * 1000; f.previous = f.now - 16;
    f.clock = {epoch, presents};
    f.refs.scene.fill(1); f.refs.post.fill(2);
    return f;
}
static void run(Core& core, Backend& b, const FrameState& f) {
    b.begin_frame(f);
    core.drain();
    if (f.inputs && f.ready) core.produce_all(f.clock.epoch);
    b.end_frame();
}
static KilnPreviewInfo info(Core& core, KilnHandle h) {
    KilnPreviewInfo i{}; i.size = sizeof i;
    CHECK(core.info(h, &i) == KILN_OK);
    return i;
}

static void backend_contract() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core;
    CHECK(core.attach(&b, false));
    core.bind(3, 17, 1);
    // demand 0: a frame retires nothing, calls nothing
    run(core, b, frame_at(1, 1));
    CHECK(e.creates == 0 && e.allocs == 0 && e.updates == 0 && e.renders == 0 && !core.busy());
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK && core.busy());
    // no fresh snapshot: no instance, no render
    run(core, b, frame_at(2, 2, false));
    CHECK(e.creates == 0 && e.renders == 0 && info(core, h).state == KILN_PREVIEW_WAITING);
    // no frame context: the instance may exist, nothing is recorded
    FrameState nocontext = frame_at(3, 3);
    nocontext.context = 0;
    run(core, b, nocontext);
    CHECK(e.creates == 1 && e.allocs == 0 && e.updates == 0 && e.renders == 0 && info(core, h).state == KILN_PREVIEW_WAITING);
    // two-slot rotation: slot 0, slot 1, slot 0 again once its frame is two engine frames old
    run(core, b, frame_at(4, 4));
    CHECK(e.allocs == 1 && e.renders == 1 && e.context == 0xF04 && e.elapsed == 16 && e.now == 4000);
    CHECK(info(core, h).state == KILN_PREVIEW_READY && info(core, h).frame == 4);
    PublishedTarget p;
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 0 && p.width == 64 && p.height == 48 && p.format == 0x25 && p.frame == 4);
    const uint64_t slot0 = p.ref.lo;
    run(core, b, frame_at(5, 5));
    CHECK(e.allocs == 2 && e.renders == 2 && e.elapsed == 1000);  // the instance's own clock from the second update on
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 1 && p.ref.lo != slot0 && p.frame == 5);
    const uint64_t slot1 = p.ref.lo;
    run(core, b, frame_at(6, 6));
    CHECK(e.allocs == 2 && e.renders == 3 && e.rendered.back() == slot0);
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 0 && p.ref.lo == slot0);
    // a second recording in the same engine frame (epoch moves, presents do not): slot 1 is still in flight
    run(core, b, frame_at(7, 6));
    CHECK(e.renders == 3 && info(core, h).state == KILN_PREVIEW_READY && info(core, h).frame == 6);
    // once presents caught up as well, slot 1 (epoch 5, presents 5) is reused
    run(core, b, frame_at(7, 9));
    CHECK(e.renders == 4 && e.rendered.back() == slot1);
    // an extra presenter (frame generation: presents move faster than frames) cannot age a fence by itself either:
    // slot 0 was used at epoch 6
    run(core, b, frame_at(7, 20));
    CHECK(e.renders == 4);
    run(core, b, frame_at(8, 20));
    CHECK(e.renders == 5 && e.rendered.back() == slot0 && e.allocs == 2);
    // No presents since use: recording-hook calls alone never prove target completion.
    CHECK(!fence_done(fence_of({8, 0}), {10, 0}));
    core.revoke_owner(1);
    // rotation: queued before first instance creation, updated live without dropping READY, and rejects NaN/Inf.
    KilnHandle rot = 0;
    CHECK(core.create(9, 64, 48, &rot) == KILN_OK);
    CHECK(core.set_rotation(9999, 1.0f) == KILN_ERR_NOT_FOUND);
    CHECK(core.set_rotation(rot, std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.set_rotation(rot, std::numeric_limits<float>::infinity()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.set_rotation(rot, -std::numeric_limits<float>::infinity()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.set_rotation(rot, 1.25f) == KILN_OK);
    run(core, b, frame_at(9, 21));
    CHECK(info(core, rot).state == KILN_PREVIEW_READY && e.rotation == 1.25f);
    CHECK(core.set_rotation(rot, -0.75f) == KILN_OK);
    CHECK(info(core, rot).state == KILN_PREVIEW_READY);  // stays READY while dragging rotation
    run(core, b, frame_at(10, 22));
    CHECK(info(core, rot).state == KILN_PREVIEW_READY && e.rotation == -0.75f);
    CHECK(b.set_rotation(999999, 1.0f) == KILN_ERR_NOT_FOUND);
    CHECK(b.set_rotation(1, std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(core.set_rotation(rot, std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    run(core, b, frame_at(11, 23));
    CHECK(e.rotation == -0.75f);
    CHECK(core.release(rot) == KILN_OK);
    CHECK(core.set_rotation(rot, 0.5f) == KILN_ERR_UNAVAILABLE);
    run(core, b, frame_at(12, 24));
    run(core, b, frame_at(13, 25));
    core.revoke_owner(9);
}

// A zero present counter is a real origin, not evidence that recording alone proves completion.
static void backend_zero_presents() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, false);
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK);
    run(core, b, frame_at(1, 0));
    run(core, b, frame_at(2, 0));
    run(core, b, frame_at(3, 0));
    CHECK(e.renders == 2);  // slot 0 is still in flight even after two recording-hook calls
    CHECK(core.release(h) == KILN_OK);
    run(core, b, frame_at(4, 0));
    CHECK(e.destroys == 0 && e.releases == 0 && core.busy());
    run(core, b, frame_at(5, 1));
    CHECK(e.destroys == 0 && e.releases == 0 && core.busy());
    run(core, b, frame_at(6, 2));
    CHECK(e.destroys == 1 && e.releases == 2 && !core.busy());
}

// The rest before a resize counts from the last recorded frame, not from the last resize: a preview whose size changes
// every frame (a dragged window) still draws, a new one draws its first frame at once, and one that was resized before
// it ever drew has nothing to rest for.
static void backend_resize_rest() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, false);
    core.bind(3, 17, 1);
    KilnHandle h = 0, other = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK && core.create(1, 20, 30, &other) == KILN_OK);
    b.begin_frame(frame_at(1, 1, false));  // the instances are made, nothing is recorded (no inputs yet)
    core.produce_all(1);
    b.end_frame();
    CHECK(e.creates == 2 && e.updates == 0);
    CHECK(core.resize(h, 65, 48) == KILN_OK);
    run(core, b, frame_at(2, 2));
    CHECK(e.renders == 2 && info(core, h).state == KILN_PREVIEW_READY && info(core, other).state == KILN_PREVIEW_READY);
    const unsigned before = e.renders;
    for (uint32_t n = 0; n != 8; ++n) {
        CHECK(core.resize(h, 66 + n, 48) == KILN_OK);
        run(core, b, frame_at(3 + n, 3 + n));
        CHECK(info(core, other).state == KILN_PREVIEW_READY);  // only the resized one rests
    }
    CHECK(e.renders == before + 8 + 4);  // `other` every frame, `h` every second one
    core.revoke_owner(1);
    for (uint32_t n = 11; n != 14; ++n) run(core, b, frame_at(n, n));
    CHECK(e.live_refs.empty() && e.live_previews.empty() && !core.busy());
}

static void backend_lifetime() {
    // resize: new targets at once, the replaced ones retire through their own fences; destroy waits for the last use
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core;
    CHECK(core.attach(&b, false));
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK);
    run(core, b, frame_at(1, 1));
    run(core, b, frame_at(2, 2));
    CHECK(e.allocs == 2 && e.renders == 2 && e.live_refs.size() == 2);
    const std::set<uint64_t> old_refs = e.live_refs;
    CHECK(core.resize(h, 100, 80) == KILN_OK && core.resize(h, 128, 96) == KILN_OK);
    run(core, b, frame_at(3, 3));
    // the recorder rebuilds the 3D scene for a new size: never while the frame recorded at epoch 2 may be in flight
    CHECK(e.renders == 2 && e.updates == 2 && e.allocs == 2 && std::strcmp(b.last_stage(), "resize_wait") == 0);
    PublishedTarget p;
    CHECK(info(core, h).state == KILN_PREVIEW_WAITING && core.published(h, &p) == KILN_ERR_UNAVAILABLE);
    run(core, b, frame_at(4, 4));  // the old slot 0 (epoch 1) and slot 1 (epoch 2) are two frames old now
    CHECK(e.releases == 2 && std::set<uint64_t>(e.released.begin(), e.released.end()) == old_refs && core.retiring() == 0);
    CHECK(e.renders == 3 && e.allocs == 3 && e.sizes.back() == std::make_pair(128u, 96u) && b.targets() == 1);
    CHECK(core.published(h, &p) == KILN_OK && p.width == 128 && p.height == 96 && p.slot == 0);
    // pending targets publish nothing: the handle stays WAITING after a resize until a target is really produced
    e.pending = true;
    CHECK(core.resize(h, 32, 32) == KILN_OK);
    run(core, b, frame_at(5, 5));
    CHECK(e.renders == 3);  // rests: the frame of epoch 4 is in flight
    run(core, b, frame_at(6, 6));
    CHECK(info(core, h).state == KILN_PREVIEW_WAITING && core.published(h, &p) == KILN_ERR_UNAVAILABLE && e.renders == 4);
    e.pending = false;
    run(core, b, frame_at(7, 7));
    CHECK(info(core, h).state == KILN_PREVIEW_READY && info(core, h).frame == 7);
    // release: the instance is destroyed (and its targets released) only after its last use is two frames old
    const unsigned releases = e.releases;
    CHECK(core.release(h) == KILN_OK && core.busy());
    run(core, b, frame_at(8, 8));
    CHECK(e.destroys == 0 && core.busy());
    run(core, b, frame_at(9, 9));
    CHECK(e.destroys == 1 && e.live_previews.empty() && e.live_refs.empty() && e.releases > releases && !core.busy());
    CHECK(b.instances() == 0 && b.targets() == 0);
    // owner revocation frees the instance and the targets the same way
    KilnHandle r1 = 0, r2 = 0;
    CHECK(core.create(5, 16, 16, &r1) == KILN_OK && core.create(5, 16, 16, &r2) == KILN_OK);
    run(core, b, frame_at(9, 9));
    run(core, b, frame_at(10, 10));
    CHECK(e.live_previews.size() == 2 && e.live_refs.size() == 4);
    core.revoke_owner(5);
    CHECK(core.demand() == 0 && core.busy());
    run(core, b, frame_at(11, 11));
    CHECK(e.live_previews.size() == 2);
    run(core, b, frame_at(12, 12));
    CHECK(e.live_previews.empty() && e.live_refs.empty() && !core.busy());
    const unsigned calls = e.creates + e.allocs + e.releases + e.destroys + e.updates + e.renders;
    run(core, b, frame_at(13, 13));
    CHECK(calls == e.creates + e.allocs + e.releases + e.destroys + e.updates + e.renders);  // drained: no work at all
    // the client's teardown destroys the engine preview at once; the targets still retire through their fences
    KilnHandle t = 0;
    CHECK(core.create(6, 16, 16, &t) == KILN_OK);
    run(core, b, frame_at(14, 14));
    CHECK(e.live_previews.size() == 1 && b.live_engine_previews() == 1);
    core.end_all(KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the client session ended");
    b.teardown(0xC1);
    CHECK(e.live_previews.empty() && e.destroyed_with == 0xC1 && e.live_refs.size() == 1 && info(core, t).state == KILN_PREVIEW_ENDED);
    const unsigned destroys = e.destroys;
    run(core, b, frame_at(15, 15, true, 0));  // no client any more: targets release (application-owned), no destroy
    run(core, b, frame_at(16, 16, true, 0));
    CHECK(e.live_refs.empty() && e.destroys == destroys && !core.busy());
    core.revoke_owner(6);
    // an instance whose client went away without the teardown guard is abandoned, never destroyed through another C
    KilnHandle m = 0;
    CHECK(core.create(7, 16, 16, &m) == KILN_OK);
    run(core, b, frame_at(17, 17));
    CHECK(core.release(m) == KILN_OK);
    run(core, b, frame_at(18, 18, true, 0xC9));
    run(core, b, frame_at(19, 19, true, 0xC9));
    CHECK(e.destroys == destroys && b.instances() == 0 && !core.busy());
    core.revoke_owner(7);
    // creation refused by the engine: FAILED, nothing allocated
    e.fail_create = true;
    KilnHandle c = 0;
    CHECK(core.create(8, 16, 16, &c) == KILN_OK);
    const unsigned allocs = e.allocs;
    run(core, b, frame_at(20, 20));
    CHECK(info(core, c).state == KILN_PREVIEW_FAILED && e.allocs == allocs && core.demand() == 0);
    core.revoke_owner(8);
}

static void backend_foreign_teardown() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, false);
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK);
    run(core, b, frame_at(1, 1));  // built from client C1
    core.end_all(KILN_PREVIEW_ENDED, KILN_PREVIEW_BINDING_CHANGED, "the client session ended");
    b.teardown(0xC2);  // C1's shutdown was missed: only a different, now-live client is known
    CHECK(b.live_engine_previews() == 0 && e.destroys == 0);  // C1 must be abandoned NOW
    run(core, b, frame_at(3, 3, true, 0xC1));  // a new client can reuse C1's numeric address before the fence drains
    CHECK(e.destroys == 0 && b.instances() == 0 && e.live_refs.empty() && !core.busy());
}

static void backend_publication() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, false);
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h) == KILN_OK);
    e.skip_render = true;
    run(core, b, frame_at(1, 1));
    PublishedTarget p;
    CHECK(info(core, h).state == KILN_PREVIEW_WAITING && core.published(h, &p) == KILN_ERR_UNAVAILABLE);
    e.skip_render = false;
    run(core, b, frame_at(2, 2));
    CHECK(info(core, h).state == KILN_PREVIEW_READY && info(core, h).frame == 2);
    e.skip_render = true;
    run(core, b, frame_at(3, 3));
    CHECK(info(core, h).frame == 2 && core.published(h, &p) == KILN_OK && p.frame == 2);
    core.release(h);
    run(core, b, frame_at(5, 5));
    CHECK(e.live_refs.empty() && e.live_previews.empty());
}

static void backend_fault() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core;
    CHECK(core.attach(&b, false));
    core.bind(3, 17, 1);
    KilnHandle a = 0, z = 0;
    CHECK(core.create(1, 16, 16, &a) == KILN_OK && core.create(2, 16, 16, &z) == KILN_OK);
    run(core, b, frame_at(1, 1));
    CHECK(e.renders == 2 && e.live_previews.size() == 2);
    e.fault_render = true;
    b.begin_frame(frame_at(2, 2));
    core.drain();
    core.produce_all(2);
    b.end_frame();
    char why[128];
    CHECK(b.take_fault(why) && std::strstr(why, "recording a preview frame") && !b.take_fault(why));
    core.disable(why);
    CHECK(info(core, a).state == KILN_PREVIEW_FAILED && info(core, z).state == KILN_PREVIEW_FAILED);
    CHECK(std::strstr(info(core, a).detail, "faulted") && std::strstr(info(core, z).detail, "faulted"));
    CHECK(b.disabled() && core.demand() == 0);
    KilnHandle late = 0;
    CHECK(core.create(3, 16, 16, &late) == KILN_OK && info(core, late).state == KILN_PREVIEW_FAILED);
    e.fault_render = false;
    const unsigned updates = e.updates, renders = e.renders, creates = e.creates;
    run(core, b, frame_at(3, 3));
    run(core, b, frame_at(4, 4));
    run(core, b, frame_at(5, 5));
    CHECK(e.updates == updates && e.renders == renders && e.creates == creates);  // the backend is off for the session
    // the faulting instance and its targets are abandoned; the other one still retires normally
    CHECK(e.live_previews.size() == 1 && e.destroys == 1 && !core.busy());
    core.revoke_owner(1); core.revoke_owner(2); core.revoke_owner(3);
    // a fault while allocating is a fault too
    FakeEngine e2;
    FakeBridge br2;
    Backend b2(e2, br2, DescriptionConstants{});
    Core core2;
    CHECK(core2.attach(&b2, false));
    core2.bind(3, 17, 1);
    e2.fault_alloc = true;
    CHECK(core2.create(1, 16, 16, &a) == KILN_OK);
    run(core2, b2, frame_at(1, 1));
    CHECK(b2.take_fault(why) && std::strstr(why, "allocating") && info(core2, a).state == KILN_PREVIEW_FAILED);
    core2.disable(why);
    run(core2, b2, frame_at(2, 2));
    run(core2, b2, frame_at(3, 3));
    CHECK(e2.live_previews.empty() && e2.destroys == 1 && !core2.busy());  // cleanup continues after the fault
}

// ---------------- part 1b (step 3): the overlay's textures of the targets ----------------
static void backend_bridge() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, true);
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h, 777) == KILN_OK);
    CHECK(core.drawn().empty());  // nothing published: nothing to draw
    run(core, b, frame_at(1, 1));
    PublishedTarget p;
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 0 && p.texture && br.adds == 1);
    const uint64_t tex0 = p.texture, slot0 = p.ref.lo;
    // the texture is the target's VkImage on the backend's device, at its size and format
    const TextureFacts& f0 = br.t[tex0].f;
    CHECK(f0.image == FakeEngine::image_of(slot0) && f0.device == 0xDE && f0.width == 64 && f0.height == 48 && f0.format == 0x25);
    auto drawn = core.drawn();
    CHECK(drawn.size() == 1 && drawn[0].first == 777 && drawn[0].second == tex0);
    const uint64_t gen = core.publish_generation();
    run(core, b, frame_at(2, 2));
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 1 && p.texture != tex0 && br.adds == 2);
    const uint64_t tex1 = p.texture, slot1 = p.ref.lo;
    CHECK(core.publish_generation() != gen && core.drawn()[0].second == tex1);
    // drain before reuse: an overlay frame that sampled slot 0's texture is in flight, so slot 0 is not rendered over
    br.t[tex0].busy = true;
    run(core, b, frame_at(3, 3));
    CHECK(e.renders == 2 && core.published(h, &p) == KILN_OK && p.slot == 1);
    br.t[tex0].busy = false;
    run(core, b, frame_at(4, 4));
    CHECK(e.renders == 3 && e.rendered.back() == slot0 && core.published(h, &p) == KILN_OK && p.texture == tex0 && br.adds == 2);
    // never over the picture being drawn: slot 1's frame publishes nothing, so slot 0 stays the newest; the next frame
    // uses slot 1 again (once its own frame is two old), never slot 0
    e.skip_render = true;
    run(core, b, frame_at(5, 5));
    CHECK(e.attempted.back() == slot1 && core.published(h, &p) == KILN_OK && p.slot == 0 && p.frame == 4);
    e.skip_render = false;
    const size_t attempts = e.attempted.size();
    run(core, b, frame_at(6, 6));
    CHECK(e.attempted.size() == attempts);  // slot 0 is the newest, slot 1 is still in flight: nothing recorded
    run(core, b, frame_at(7, 7));
    CHECK(e.attempted.size() == attempts + 1 && e.attempted.back() == slot1 && core.published(h, &p) == KILN_OK && p.slot == 1);
    // the overlay dropped slot 1's texture (swapchain recreated): its next publication registers the image again and the
    // old texture is released
    br.t[tex1].state = kTexDropped;
    run(core, b, frame_at(8, 8));   // slot 0
    run(core, b, frame_at(9, 9));   // slot 1: a new texture
    CHECK(core.published(h, &p) == KILN_OK && p.slot == 1 && p.texture != tex1 && br.t[tex1].released && br.adds == 3);
    CHECK(br.t[p.texture].f.image == FakeEngine::image_of(slot1));
    // the overlay cannot draw the texture (another device): the handle FAILS with the overlay's reason
    std::snprintf(br.t[p.texture].why, sizeof br.t[p.texture].why, "the image is not on the device Kiln's overlay draws with");
    br.t[p.texture].state = kTexFailed;
    run(core, b, frame_at(10, 10));
    run(core, b, frame_at(11, 11));
    KilnPreviewInfo i = info(core, h);
    CHECK(i.state == KILN_PREVIEW_FAILED && std::strstr(i.detail, "not on the device") && core.drawn().empty());
    // its instance and targets still retire, textures first
    run(core, b, frame_at(12, 12)); run(core, b, frame_at(13, 13));
    CHECK(e.live_refs.empty() && e.live_previews.empty() && !core.busy());
    for (const auto& [id, x] : br.t) CHECK(x.released);
    core.revoke_owner(1);

    // the device's backend is not the Vulkan one / not a single 2D picture: FAILED with why, nothing registered
    e.not_vulkan = true;
    KilnHandle v = 0;
    CHECK(core.create(2, 32, 32, &v, 778) == KILN_OK);
    const unsigned adds = br.adds;
    run(core, b, frame_at(20, 20));
    CHECK(info(core, v).state == KILN_PREVIEW_FAILED && std::strstr(info(core, v).detail, "not its Vulkan backend") && br.adds == adds);
    e.not_vulkan = false;
    e.cube = true;
    KilnHandle c = 0;
    CHECK(core.create(3, 32, 32, &c, 779) == KILN_OK);
    run(core, b, frame_at(21, 21));
    CHECK(info(core, c).state == KILN_PREVIEW_FAILED && std::strstr(info(core, c).detail, "not a single 2D image") && br.adds == adds);
    e.cube = false;
    run(core, b, frame_at(22, 22)); run(core, b, frame_at(23, 23));
    CHECK(!core.busy());
    core.revoke_owner(2); core.revoke_owner(3);

    // the overlay's budget is full: WAITING with why until a texture is free, then READY
    br.budget = br.live();
    KilnHandle w = 0;
    CHECK(core.create(4, 16, 16, &w, 780) == KILN_OK);
    run(core, b, frame_at(30, 30));
    CHECK(info(core, w).state == KILN_PREVIEW_WAITING && std::strstr(info(core, w).detail, "too many character previews"));
    CHECK(core.drawn().empty());
    br.budget = 16;
    run(core, b, frame_at(31, 31));
    CHECK(info(core, w).state == KILN_PREVIEW_READY && core.drawn().size() == 1);

    // release: the engine images go only after the overlay's last frame that sampled them completed AND the overlay
    // destroyed its view and descriptor (its next present)
    br.deferred = true;
    run(core, b, frame_at(32, 32));
    CHECK(core.published(w, &p) == KILN_OK);
    const uint64_t drawn_tex = p.texture;
    br.t[drawn_tex].busy = true;
    const unsigned releases = e.releases;
    CHECK(core.release(w) == KILN_OK && core.drawn().empty());
    for (uint32_t n = 33; n != 37; ++n) run(core, b, frame_at(n, n));
    CHECK(!br.t[drawn_tex].released && e.live_refs.size() == 2);     // in flight: not even released to the overlay
    br.t[drawn_tex].busy = false;
    run(core, b, frame_at(37, 37));
    CHECK(br.t[drawn_tex].released && e.live_refs.size() >= 1 && core.busy());  // released, its view not yet gone
    // the overlay's presents collect what was released; each target's image goes once its view and set are gone
    uint32_t epoch = 38;
    const auto settle = [&](int frames) {
        for (int n = 0; n != frames; ++n, ++epoch) {
            br.collect();
            run(core, b, frame_at(epoch, epoch));
        }
    };
    settle(1);
    CHECK(e.live_refs.size() == 1 && core.busy());  // slot 0's image went; slot 1's texture was released just now
    settle(2);
    CHECK(e.live_refs.empty() && e.live_previews.empty() && !core.busy() && e.releases >= releases + 2);
    core.revoke_owner(4);

    // resize: the old targets' textures retire with them (overlay first), the new targets get their own
    KilnHandle r = 0;
    CHECK(core.create(5, 16, 16, &r, 781) == KILN_OK);
    epoch = 40;
    run(core, b, frame_at(40, 40)); run(core, b, frame_at(41, 41));
    CHECK(core.published(r, &p) == KILN_OK);
    const uint64_t before = p.texture;
    br.t[before].busy = true;
    CHECK(core.resize(r, 24, 24) == KILN_OK);
    run(core, b, frame_at(42, 42));
    CHECK(core.published(r, &p) == KILN_ERR_UNAVAILABLE && core.retiring() == 2);  // rests for the frame of epoch 41
    run(core, b, frame_at(43, 43));
    CHECK(core.published(r, &p) == KILN_OK && p.width == 24 && p.texture != before);
    run(core, b, frame_at(44, 44));
    CHECK(core.retiring() >= 1 && !br.t[before].released);  // still sampled in flight
    br.t[before].busy = false;
    epoch = 45;
    settle(3);
    CHECK(core.retiring() == 0 && br.t[before].released);
    core.revoke_owner(5);
    settle(5);
    CHECK(!core.busy() && e.live_refs.empty());

    // a fault while reading the target's Vulkan image: the backend is off, like any fault
    e.fault_texture = true;
    KilnHandle z = 0;
    CHECK(core.create(6, 16, 16, &z, 782) == KILN_OK);
    run(core, b, frame_at(epoch, epoch));
    char why[128];
    CHECK(b.take_fault(why) && std::strstr(why, "Vulkan image") && info(core, z).state == KILN_PREVIEW_FAILED);
    core.revoke_owner(6);
}

// The overlay dropped every texture (the swapchain was recreated): READY handles wait for their next frame.
static void backend_wait_all() {
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, true);
    core.bind(3, 17, 1);
    KilnHandle h = 0;
    CHECK(core.create(1, 64, 48, &h, 900) == KILN_OK);
    run(core, b, frame_at(1, 1));
    CHECK(info(core, h).state == KILN_PREVIEW_READY && core.drawn().size() == 1);
    const uint64_t gen = core.publish_generation();
    core.wait_all(kRedrawn);
    CHECK(info(core, h).state == KILN_PREVIEW_WAITING && std::strcmp(info(core, h).detail, kRedrawn) == 0);
    CHECK(core.drawn().empty() && core.publish_generation() != gen);
    run(core, b, frame_at(2, 2));
    CHECK(info(core, h).state == KILN_PREVIEW_READY && core.drawn().size() == 1 && info(core, h).detail[0] == 0);
    core.revoke_owner(1);
}

// Renderer scene pool promotion (stock maxScenes=2 -> power-of-two <= maxViews) and live-instance headroom gating.
// The renderer's scenes are one count with a second view of the world (scene_ledger.h): the last one goes to one of them, a
// preview without one waits as it does for any other scene, and what is not there is never a fault of the backend.
static void backend_shares_scenes() {
    kui::wview::Ledger scenes;
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    b.share(scenes);
    Core core(&b, true);
    core.bind(3, 17, 1);
    KilnHandle h1 = 0, h2 = 0;
    CHECK(core.create(2, 64, 64, &h1, 911) == KILN_OK && core.create(2, 64, 64, &h2, 912) == KILN_OK);
    uint32_t t = 1;
    const auto step = [&] {
        auto f = frame_at(t, t);
        ++t;
        f.max_engine_instances = 2;  // the previews' own rule allows both
        run(core, b, f);
    };
    const auto ready = [&] { return int(info(core, h1).state == KILN_PREVIEW_READY) + int(info(core, h2).state == KILN_PREVIEW_READY); };
    scenes.opened(4, 2, 1);  // the game's two and two more
    const auto view = scenes.view();
    CHECK(view && scenes.commit(view));
    for (int i = 0; i != 3; ++i) step();
    CHECK(e.creates == 1 && ready() == 1 && !b.disabled() && scenes.counts().previews == 1 && !scenes.counts().free());
    CHECK(std::strstr(info(core, info(core, h1).state == KILN_PREVIEW_READY ? h2 : h1).detail, "scene slot"));
    CHECK(scenes.retire(view));
    step();
    CHECK(e.creates == 1);  // retiring: the game may draw it still
    CHECK(scenes.give(view));
    for (int i = 0; i != 3; ++i) step();
    CHECK(e.creates == 2 && ready() == 2 && !scenes.view());
    core.release(h1);
    for (int i = 0; i != 4; ++i) step();
    CHECK(e.destroys == 1 && scenes.counts().previews == 1);
    const auto again = scenes.view();
    CHECK(again && scenes.give(again));
    // a factory that refuses gives its scene back
    e.fail_create = true;
    KilnHandle h3 = 0;
    CHECK(core.create(2, 64, 64, &h3, 913) == KILN_OK);
    step();
    CHECK(e.creates == 3 && scenes.counts().previews == 1 && !b.disabled());
    core.release(h3);
    // and so does the client's end
    b.teardown(0xC1);
    CHECK(scenes.counts().previews == 0 && b.live_engine_previews() == 0);

    // The client allocator could not be read. A failed destroy never gave the engine scene back.
    e.fail_create = false;
    auto f = frame_at(t, t);
    f.max_engine_instances = 2;
    b.begin_frame(f);
    uint64_t id = 0;
    CHECK(b.create_instance(64, 64, 0, 0, id) == KILN_OK);
    e.fail_destroy = true;
    CHECK(!b.destroy_instance(id) && scenes.counts().previews == 1);
    e.fail_destroy = false;
    CHECK(b.destroy_instance(id) && !scenes.counts().previews);
    CHECK(b.create_instance(64, 64, 0, 0, id) == KILN_OK);
    e.fail_destroy = true;
    b.teardown(f.client);
    CHECK(scenes.counts().previews == 1 && !b.live_engine_previews());
    b.end_frame();
}

static void backend_scene_pool_budget() {
    auto p = plan_scene_pool_promotion(2, 32);
    CHECK(p.changed && p.target == 32 && p.extra_slots == 30);
    p = plan_scene_pool_promotion(2, 16);
    CHECK(p.changed && p.target == 16 && p.extra_slots == 14);
    p = plan_scene_pool_promotion(2, 24);
    CHECK(p.changed && p.target == 16 && p.extra_slots == 14);
    p = plan_scene_pool_promotion(2, 2);
    CHECK(!p.changed && p.target == 2 && p.extra_slots == 0);
    p = plan_scene_pool_promotion(4, 32);
    CHECK(p.changed && p.target == 32 && p.extra_slots == 28);
    p = plan_scene_pool_promotion(32, 32);
    CHECK(!p.changed && p.target == 32 && p.extra_slots == 30);
    p = plan_scene_pool_promotion(64, 64);
    CHECK(!p.changed && p.target == 64 && p.extra_slots == 62);
    for (const auto [cur, views] : std::array<std::pair<uint32_t, uint32_t>, 4>{{{0, 32}, {1, 32}, {3, 32}, {2, 1}}}) {
        p = plan_scene_pool_promotion(cur, views);
        CHECK(!p.changed && p.target == cur && p.extra_slots == 0);
    }

    // Without raised scene-pool headroom (max_engine_instances == 0), Factory is never called and backend stays enabled.
    FakeEngine e;
    FakeBridge br;
    Backend b(e, br, DescriptionConstants{});
    Core core(&b, true);
    core.bind(3, 17, 1);
    KilnHandle h0 = 0;
    CHECK(core.create(1, 64, 64, &h0, 910) == KILN_OK);
    auto f0 = frame_at(1, 1);
    f0.max_engine_instances = 0;
    run(core, b, f0);
    CHECK(e.creates == 0 && !b.disabled() && std::strcmp(b.last_stage(), "scene_pool_unavailable") == 0);
    CHECK(info(core, h0).state == KILN_PREVIEW_FAILED);
    core.release(h0);

    // With headroom = 1, the first preview renders READY, a second waits cleanly without calling Factory,
    // and releasing + draining the first lets the second become READY.
    KilnHandle h1 = 0, h2 = 0;
    CHECK(core.create(2, 64, 64, &h1, 911) == KILN_OK);
    CHECK(core.create(2, 64, 64, &h2, 912) == KILN_OK);
    auto f1 = frame_at(2, 2);
    f1.max_engine_instances = 1;
    run(core, b, f1);
    CHECK(e.creates == 1 && !b.disabled() && b.live_engine_previews() == 1);
    const bool one_ready = (info(core, h1).state == KILN_PREVIEW_READY) != (info(core, h2).state == KILN_PREVIEW_READY);
    const KilnHandle active = info(core, h1).state == KILN_PREVIEW_READY ? h1 : h2;
    const KilnHandle waiting = active == h1 ? h2 : h1;
    CHECK(one_ready && info(core, waiting).state == KILN_PREVIEW_WAITING &&
          std::strstr(info(core, waiting).detail, "scene slot"));
    core.release(active);
    // Retiring instance holds its scene slot until fences complete (kFramesInFlight = 2 frames) and drain destroys it.
    auto f2 = frame_at(3, 3); f2.max_engine_instances = 1;
    run(core, b, f2);
    CHECK(e.creates == 1 && info(core, waiting).state == KILN_PREVIEW_WAITING);
    auto f3 = frame_at(4, 4); f3.max_engine_instances = 1;
    run(core, b, f3);
    CHECK(e.destroys == 1 && e.creates == 2 && info(core, waiting).state == KILN_PREVIEW_READY);
    core.revoke_owner(2);
    for (uint32_t t = 5; t <= 8; ++t) {
        auto ft = frame_at(t, t); ft.max_engine_instances = 1;
        run(core, b, ft);
    }
    CHECK(!core.busy() && e.live_previews.empty());
}

// ui.character_preview's truth table.
static void capability_table() {
    CapabilityInput in;
    in.sites = true; in.installed = true; in.overlay = 1;
    CapabilityRow r = capability_row(in);
    CHECK(r.state == KILN_CAP_AVAILABLE && r.reason == KILN_CAP_REASON_NONE && r.text[0] == 0);
    in.overlay = 0;
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_PENDING && r.reason == KILN_CAP_REASON_SESSION && std::strstr(r.text, "start drawing with Vulkan"));
    in.overlay = 2; in.overlay_why = "its Vulkan device was lost";
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED && std::strstr(r.text, "device was lost"));
    in.overlay = 1; in.fault = "the character preview backend faulted in recording a preview frame and is off for this session";
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED && std::strstr(r.text, "faulted in recording"));
    in.fault = nullptr; in.installed = false;
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_FAULTED && std::strstr(r.text, "hook could not be installed"));
    in.sites = false; in.sites_why = "preview/VulkanBackendVtable did not resolve";
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_SYMBOL_MISSING && std::strstr(r.text, "VulkanBackendVtable did not resolve"));
    in.build_problem = "this executable differs from the measured client";
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_POLICY && std::strstr(r.text, "executable differs"));
    in.client = false;
    r = capability_row(in);
    CHECK(r.state == KILN_CAP_UNAVAILABLE && r.reason == KILN_CAP_REASON_WRONG_SIDE);
    // every state except "all of it" is not available; the order is side, build, sites, hooks, fault, overlay
    for (int mask = 0; mask != 64; ++mask) {
        CapabilityInput x;
        x.client = mask & 1; x.sites = mask & 2; x.installed = mask & 4; x.fault = (mask & 8) ? "f" : nullptr;
        x.overlay = (mask & 16) ? 1 : 2;
        x.build_problem = (mask & 32) ? "unmeasured executable" : nullptr;
        const bool all = x.client && !x.build_problem && x.sites && x.installed && !x.fault && x.overlay == 1;
        CHECK((capability_row(x).state == KILN_CAP_AVAILABLE) == all);
    }
    // a sampleable texture: a single 2D picture of the target's size and a Vulkan format, on a known device
    TextureFacts f;
    f.image = 1; f.device = 2; f.width = 8; f.height = 4; f.layers = 1; f.type = 1; f.format = 0x25; f.samples = 1; f.mips = 1; f.usage = 0x4c;
    CHECK(unsampleable(f, 8, 4, 0x92) == nullptr);
    auto g = f; g.image = 0; CHECK(unsampleable(g, 8, 4, 0x92));
    g = f; g.device = 0; CHECK(unsampleable(g, 8, 4, 0x92));
    g = f; g.layers = 6; CHECK(unsampleable(g, 8, 4, 0x92));
    g = f; g.mips = 2; CHECK(unsampleable(g, 8, 4, 0x92));
    g = f; g.samples = 4; CHECK(unsampleable(g, 8, 4, 0x92));
    g = f; g.usage = 0x48; CHECK(std::strstr(unsampleable(g, 8, 4, 0x92), "cannot be sampled"));
    g = f; g.format = 0x93; CHECK(std::strstr(unsampleable(g, 8, 4, 0x92), "pixel format"));
    g = f; g.format = 0; CHECK(unsampleable(g, 8, 4, 0x92));
    CHECK(std::strstr(unsampleable(f, 8, 5, 0x92), "size"));
}

// ---------------- part 2: the service glue through its hooks ----------------
namespace game {
struct Calls {
    unsigned factory = 0, destroy = 0, update = 0, render = 0, allocate = 0, release = 0, pending = 0;
    bool fault_render = false, skip_render = false, never_ready = false, draws_nothing = false;
    uint64_t next = 0x9000;
    std::vector<std::vector<uint8_t>> descs;
    std::vector<std::vector<uint8_t>> frames;
    std::vector<uint64_t> rendered;
    uintptr_t context = 0, allocator = 0, destroyed_allocator = 0;
    uint64_t optional = 99;
    std::vector<uint8_t> options;
    int64_t now = 0, elapsed = 0;
    std::vector<uint8_t> config;
    std::set<uintptr_t> previews;
    std::set<uint64_t> refs;
    unsigned scene_fatal = 0, scene_sized = 0;
} calls;
std::map<uint64_t, std::pair<uint32_t, uint32_t>> sizes;
// The preview's 3D scene as the game's functions treat it (client 27410447): Factory (0x140244280) creates it at the
// size in its config with flags 8, and only a scene with a size has picture targets.
struct Scene {
    uint8_t unused0[0xc];
    uint32_t flags;        // +0xc
    uint8_t unused1[0xc];
    uint32_t width, height;  // +0x1c
    bool targets;
    alignas(8) uint8_t unused2[0x80];
    struct View* view;  // +0xa8, made with the scene and kept by a resize
};
struct View {
    uint8_t unused[0x850];
    uint32_t picture;  // +0x850, 0/1: SceneRender (0x14012dd40+0x73a) flips it when it draws
};
static_assert(offsetof(Scene, flags) == 0xc && offsetof(Scene, width) == 0x1c && offsetof(Scene, view) == 0xa8 &&
              offsetof(View, picture) == 0x850);
alignas(8) Scene scenes[32];
View views[32];
static Scene& scene_of(const void* preview) {
    uintptr_t at = 0;
    std::memcpy(&at, static_cast<const uint8_t*>(preview) + 0x20, 8);
    return *reinterpret_cast<Scene*>(at);
}
void* factory(void* result, void* allocator, const void* config) {
    ++calls.factory;
    calls.allocator = reinterpret_cast<uintptr_t>(allocator);
    calls.config.assign(static_cast<const uint8_t*>(config), static_cast<const uint8_t*>(config) + 0x30);
    auto* r = static_cast<uint8_t*>(result);
    r[0] = 0;
    static uint8_t storage[32][0x510] = {};  // real memory for the instance's recording-status byte
    const uintptr_t preview = reinterpret_cast<uintptr_t>(storage[calls.factory % 32]);
    std::memset(reinterpret_cast<void*>(preview), 0, 0x510);
    Scene& scene = scenes[calls.factory % 32];
    scene = {};
    scene.flags = 8;
    std::memcpy(&scene.width, static_cast<const uint8_t*>(config) + 0x20, 8);  // the config's size (factory.size)
    scene.targets = scene.width && scene.height;
    scene.view = &views[calls.factory % 32];
    const uintptr_t scene_at = reinterpret_cast<uintptr_t>(&scene);
    std::memcpy(reinterpret_cast<uint8_t*>(preview) + 0x20, &scene_at, 8);
    std::memcpy(r + 8, &preview, 8);
    calls.previews.insert(preview);
    return result;
}
void destroy(void* allocator, void* preview) {
    ++calls.destroy;
    calls.destroyed_allocator = reinterpret_cast<uintptr_t>(allocator);
    calls.previews.erase(reinterpret_cast<uintptr_t>(preview));
}
void update(void* preview, const void* options, int64_t now, int64_t elapsed) {
    ++calls.update;
    const uint32_t resource = 0x77;  // Update's scene resource request (+0x38), resident as every resource is
    std::memcpy(static_cast<uint8_t*>(preview) + 0x38, &resource, 4);
    calls.options.assign(static_cast<const uint8_t*>(options), static_cast<const uint8_t*>(options) + 0x8d4);
    calls.frames.push_back(calls.options);
    calls.now = now; calls.elapsed = elapsed;
}
void render(void* preview, void* target, uint64_t optional, void* context, const void*) {
    if (calls.fault_render) throw 1;  // the host Windows shim turns __except into catch(...)
    if (calls.skip_render) return;  // matches Render's resource/revision early exits; leaves +0x508 untouched
    uint64_t index = 0;
    std::memcpy(&index, static_cast<const uint8_t*>(target) + 8, 8);
    // InnerRender (0x1400f7df0+0x70..+0x117): a target of another size resizes a scene with flag 0x100; without the flag
    // it is a fatal error if the scene has targets; a scene without targets draws nothing and returns status 0.
    Scene& scene = scene_of(preview);
    const auto [width, height] = sizes[index];
    if (scene.width != width || scene.height != height) {
        if (scene.flags & 0x100) {
            scene.width = width;
            scene.height = height;
            scene.targets = true;
            ++calls.scene_sized;
        } else if (scene.targets) {
            ++calls.scene_fatal;
            return;
        }
    }
    if (!scene.targets) {
        static_cast<uint8_t*>(preview)[0x508] = 0;  // Render+0x6f9: status 0 != 0x7ff
        return;
    }
    if (calls.draws_nothing) {
        static_cast<uint8_t*>(preview)[0x508] = 0;  // SceneRender left early (a shared piece is not there yet): cleared only
        return;
    }
    scene.view->picture = 1 - scene.view->picture;
    // Render+0x6f9: 1 when the inner recording returned all eleven readiness bits (0x7ff); a picture is drawn either way
    static_cast<uint8_t*>(preview)[0x508] = calls.never_ready ? 0 : 1;
    ++calls.render;
    calls.rendered.push_back(index);
    calls.optional = optional;
    calls.context = reinterpret_cast<uintptr_t>(context);
}
// The render-graph owner (allocate's references point at it): +8 its graphics device, whose backend (+0x278) is the
// Vulkan backend (vtable VulkanBackendVtable, VkDevice at +0x1690+0x798); +0x178 its texture table, each texture the
// Vulkan backend's object (+0x10 width, +0x14 height, +0x1e layers, +0x20 type, +0x21 format, +0x22 samples, +0x24
// mips, +0x25 usage, +0x30 VkImage).
alignas(16) uint8_t owner_mem[0x200], device_mem[0x300], backend_mem[0x2000];
uintptr_t vtable[64], table[64];
alignas(16) uint8_t textures[64][0x40];
uint32_t next_index = 0;
void wire() {
    const auto at = [](uint8_t* p, size_t off, uint64_t v) { std::memcpy(p + off, &v, 8); };
    at(owner_mem, 8, reinterpret_cast<uintptr_t>(device_mem));
    at(owner_mem, 0x178, reinterpret_cast<uintptr_t>(table));
    at(device_mem, 0x278, reinterpret_cast<uintptr_t>(backend_mem));
    at(backend_mem, 0, reinterpret_cast<uintptr_t>(vtable));
    at(backend_mem, 0x1690 + 0x798, 0xDE);
}
void* allocate(void* out, void*, const void* desc) {
    ++calls.allocate;
    calls.descs.emplace_back(static_cast<const uint8_t*>(desc), static_cast<const uint8_t*>(desc) + 0x30);
    const uint64_t index = ++next_index % 64 ? next_index % 64 : ++next_index % 64;
    const uint64_t ref[2] = {reinterpret_cast<uintptr_t>(owner_mem), index};
    std::memcpy(out, ref, 16);
    uint32_t w = 0, h = 0;
    std::memcpy(&w, static_cast<const uint8_t*>(desc) + 4, 4);
    std::memcpy(&h, static_cast<const uint8_t*>(desc) + 8, 4);
    sizes[index] = {w, h};
    uint8_t* t = textures[index];
    std::memset(t, 0, 0x40);
    const uint16_t layers = 1;
    const uint64_t image = 0x1A6E0000 + index;
    std::memcpy(t + 0x10, &w, 4); std::memcpy(t + 0x14, &h, 4); std::memcpy(t + 0x1e, &layers, 2);
    t[0x20] = 1; t[0x21] = static_cast<const uint8_t*>(desc)[0x15]; t[0x22] = 1; t[0x24] = 1; t[0x25] = static_cast<const uint8_t*>(desc)[0x16];
    std::memcpy(t + 0x30, &image, 8);
    table[index] = reinterpret_cast<uintptr_t>(t);
    calls.refs.insert(index);
    return out;
}
void release(void*, void* ref) {
    ++calls.release;
    uint64_t index = 0;
    std::memcpy(&index, static_cast<const uint8_t*>(ref) + 8, 8);
    calls.refs.erase(index);
    table[index % 64] = 0;
    std::memset(ref, 0, 16);
}
void* owner(void* renderer) { return static_cast<uint8_t*>(renderer) + 1; }
uint8_t format(void*) { return 0x25; }
bool pending(const void*) { ++calls.pending; return false; }
uint64_t size(const void* ref) {
    uint64_t index = 0;
    std::memcpy(&index, static_cast<const uint8_t*>(ref) + 8, 8);
    return static_cast<uint64_t>(sizes[index].second) << 32 | sizes[index].first;
}
uint8_t format_of(const void*) { return 0x25; }
}  // namespace game

static void glue() {
    // game memory: the application, the client chain, the UI context, the bundle, the resource directory, play data
    static std::vector<uint8_t> app(0x352b0), client_host(0x1c0), client(0x47d4e8), ui(0xd8), bundle(0xd188), owner(0x50),
        directory(0x920), renderer(0x10), play(0x1134);
    static uintptr_t ui_context = reinterpret_cast<uintptr_t>(ui.data()), slot = reinterpret_cast<uintptr_t>(owner.data());
    static const char animation_text[] = "d86c7efa-d930-40d3-b1df-348406c20af4";
    static const char hash_text[] = "001b080f-0069-419c-b981-5ca01ffcb1d1";
    static const uint8_t gender0[16] = {0xc5, 0xc4, 0x3b, 0x85, 0x54, 0xc5, 0x16, 0x44, 0xb5, 0xb9, 0x12, 0x2a, 0xed, 0x66, 0x59, 0xc6};
    static const uint8_t gender1[16] = {0x2b, 0x4a, 0x95, 0x67, 0x77, 0x73, 0xdd, 0x4a, 0xb3, 0x67, 0x46, 0xea, 0x8a, 0x4f, 0x17, 0xce};
    static const float d2r = static_cast<float>(3.14159265358979323846 / 180.0);
    static const uint64_t factory_size = 0;
    const auto put = [](std::vector<uint8_t>& v, size_t at, uint64_t value, size_t n = 8) { std::memcpy(v.data() + at, &value, n); };
    const auto addr = [](std::vector<uint8_t>& v) { return reinterpret_cast<uintptr_t>(v.data()); };
    put(app, 0x352a0, addr(client_host));
    put(app, 0x5a0, addr(renderer));
    put(client_host, 0x1b8, addr(client));
    put(client, 0, 0xA110C);            // allocator
    put(client, 0x58, 0x5E5);           // resources
    put(client, 0x50, 0x2E2);           // renderer system
    put(client, 0x10, 0x10);            // shared
    put(client, 0x466af8, 0xC0102);     // color helper
    put(client, 0x466b00, 0x570C);      // the stock preview lives
    put(client, 0x188, 1);
    put(client, 0x47d4e0, 1);
    put(client, 0x47d4c8, 5000);        // engine clock now
    put(client, 0x47d4d0, 4984);        // previous
    put(ui, 0xc8, addr(bundle));
    put(ui, 0xd0, reinterpret_cast<uintptr_t>(&slot));
    put(owner, 0x48, addr(directory));
    std::memset(directory.data() + 0x8d0, 0x5c, 16);
    std::memset(directory.data() + 0x910, 0x9d, 16);
    const float view[7] = {1, 2, 3, 4, 90, 180, 45};
    std::memcpy(bundle.data() + 0xd168, view, sizeof view);
    for (size_t n = 0; n != 0x840; ++n) play[0x8c0 + n] = static_cast<uint8_t>(n);
    put(play, 0x112c, 0x1234, 4); put(play, 0x1130, 0x5678, 4); put(play, 0x1114, 17, 4); put(play, 0x1118, 23, 4);
    play[0x1100] = 1;

    static std::map<std::string, uintptr_t> symbols = {
        {"preview/PredicateResult", 0x140388ef7}, {"preview/RecordFrame", 0x140861990}, {"preview/RecordHook", 0x140861f7f},
        {"preview/TeardownHook", 0x14084e7e6},
        {"preview/Factory", reinterpret_cast<uintptr_t>(&game::factory)}, {"preview/Destroy", reinterpret_cast<uintptr_t>(&game::destroy)},
        {"preview/Update", reinterpret_cast<uintptr_t>(&game::update)}, {"preview/Render", reinterpret_cast<uintptr_t>(&game::render)},
        {"preview/ImageAllocate", reinterpret_cast<uintptr_t>(&game::allocate)},
        {"preview/ImageRelease", reinterpret_cast<uintptr_t>(&game::release)},
        {"preview/RenderGraphOwner", reinterpret_cast<uintptr_t>(&game::owner)},
        {"preview/ImageFormat", reinterpret_cast<uintptr_t>(&game::format)},
        {"preview/ImagePending", reinterpret_cast<uintptr_t>(&game::pending)},
        {"preview/ImageSize", reinterpret_cast<uintptr_t>(&game::size)},
        {"preview/ImageFormatOf", reinterpret_cast<uintptr_t>(&game::format_of)},
        {"preview/FactorySize", reinterpret_cast<uintptr_t>(&factory_size)},
        {"preview/UiContext", reinterpret_cast<uintptr_t>(&ui_context)}, {"preview/UiFrame", 0x140bd0f90},
        {"preview/UiSlotHook", 0x140bd0fd7}, {"preview/RendererInit", 0x140101ea0},
        {"preview/SubjectResolveReturn", 2}, {"visuals/ResolveEquipmentVisuals", 3},
        {"preview/AppearancePrefix", 4}, {"world/CurrentEntityId", 5},
        {"world/EntityRetire", 0x1409c2020}, {"world/EntityMapEmplace", 0x1409d60a0},
        {"preview/AnimationGuidText", reinterpret_cast<uintptr_t>(animation_text)},
        {"preview/HashGuidText", reinterpret_cast<uintptr_t>(hash_text)},
        {"preview/Gender0Guid", reinterpret_cast<uintptr_t>(gender0)}, {"preview/Gender1Guid", reinterpret_cast<uintptr_t>(gender1)},
        {"preview/DegreesToRadians", reinterpret_cast<uintptr_t>(&d2r)},
        {"preview/VulkanBackendVtable", reinterpret_cast<uintptr_t>(game::vtable)},
    };
    static std::map<std::string, int64_t> constants = {
        {"preview/subject.params", 128}, {"preview/subject.setup", 160}, {"preview/subject.items", 192},
        {"preview/subject.presets", 208}, {"preview/selection.count", 24}, {"preview/prefix.stride", 0x58},
        {"preview/prefix.base", 0x50}, {"preview/prefix.flag_disp", 4},
        {"storage.kind", 8}, {"spawn/storage.entity_map", 328}, {"spawn/record.id", 16},
        {"preview/play.prefix", 0x8c0}, {"preview/play.prefix_mask", 0x112c}, {"preview/play.selection_mask", 0x1130},
        {"preview/play.hair_color", 0x1114}, {"preview/play.beard_color", 0x1118}, {"preview/play.setup", 0x1100},
        {"preview/play.readable_bytes", 0x1134}, {"preview/play.prefix_bytes", 0x840},
        {"preview/frame.context.disp8", 0xc8}, {"preview/app.options", 0x34428}, {"preview/app.client_host", 0x352a0},
        {"preview/client_host.client", 0x1b8}, {"preview/client.ready", 0x188}, {"preview/client.started", 0x47d4e0},
        {"preview/client.preview", 0x466b00}, {"preview/client.time", 0x47d4c8}, {"preview/client.time_prev", 0x47d4d0},
        {"preview/client.resources", 0x58}, {"preview/client.renderer", 0x50}, {"preview/client.shared", 0x10},
        {"preview/client.color_helper", 0x466af8}, {"preview/instance.recorded", 0x508},
        {"preview/instance.scene", 0x20}, {"preview/instance.resource", 0x38}, {"preview/scene.flags", 0xc},
        {"preview/scene.size", 0x1c}, {"preview/scene.auto_size", 0x100},
        {"preview/scene.view", 0xa8}, {"preview/view.picture", 0x850},
        {"preview/renderer_config.max_scenes", 0x64}, {"preview/renderer_config.max_views", 0x68},
        {"preview/app.target_renderer", 0x5a0}, {"preview/ui.bundle", 0xc8}, {"preview/slot.bundle", 8},
        {"preview/bundle.full", 0xd168}, {"preview/ui.resource_slot", 0xd0}, {"preview/resources.directory", 0x48},
        {"preview/resources.scene", 0x8d0}, {"preview/resources.post", 0x910}, {"preview/target.desc_flags", 0x1010001},
        {"preview/target.usage", 0x4c}, {"preview/options.valid", 0x8d0}, {"preview/options.snapshot_bytes", 0x8d4},
        {"preview/description.bytes", 0x8d0}, {"preview/description.guid_hash", 0x9e099cfc},
        {"preview/AnimationGuid.word0", 3630989050}, {"preview/AnimationGuid.word1", 1087625520},
        {"preview/AnimationGuid.word2", 2218057649}, {"preview/AnimationGuid.word3", 4094345734},
        {"preview/Gender0Guid.word0", 2235286725}, {"preview/Gender0Guid.word1", 1142342996},
        {"preview/Gender0Guid.word2", 705870261}, {"preview/Gender0Guid.word3", 3327747821},
        {"preview/Gender1Guid.word0", 1737837099}, {"preview/Gender1Guid.word1", 1256026999},
        {"preview/Gender1Guid.word2", 3930482611}, {"preview/Gender1Guid.word3", 3457634186},
        // step 3: the bridge's layout (character_preview_sigdb_test.py CONSTANTS_3)
        {"preview/owner.device", 0x8}, {"preview/owner.textures", 0x178}, {"preview/device.backend", 0x278},
        {"preview/backend.vulkan", 0x1690}, {"preview/vulkan.device", 0x798}, {"preview/texture.width", 0x10},
        {"preview/texture.height", 0x14}, {"preview/texture.layers", 0x1e}, {"preview/texture.type", 0x20},
        {"preview/texture.format", 0x21}, {"preview/texture.samples", 0x22}, {"preview/texture.mips", 0x24},
        {"preview/texture.usage", 0x25}, {"preview/texture.image", 0x30}, {"preview/vk_format.max", 0x92},
        // since 0.2.0-dev.32.16: the stock factory call's and target description's frame slots (stock_factory/stock_target)
        {"preview/factory.config", 0x40}, {"preview/factory.resources", 0x40}, {"preview/factory.renderer", 0x48},
        {"preview/factory.shared", 0x50}, {"preview/factory.color_helper", 0x58}, {"preview/factory.size", 0x60},
        {"preview/factory.flag", 0x68}, {"preview/factory.result", 0x20}, {"preview/factory.status", 0x20},
        {"preview/factory.made", 0x28}, {"preview/target.desc", 0xc8}, {"preview/target.width", 0xcc},
        {"preview/target.height", 0xd0}, {"preview/target.depth", 0xd4}, {"preview/target.flags_at", 0xd8},
        {"preview/target.kind", 0xdc}, {"preview/target.format", 0xdd}, {"preview/target.usage_at", 0xde},
        {"preview/target.zero_q0", 0xe0}, {"preview/target.zero_q1", 0xe8}, {"preview/target.zero_d", 0xf0},
        {"preview/target.zero_b0", 0xf4}, {"preview/target.zero_b1", 0xf6},
    };
    game::wire();
    static std::map<uintptr_t, std::pair<KilnMidFn, void*>> mids;
    static size_t gf_tap_installs = 0;
    static const KilnGateFunctionsApi* gf_table = nullptr;
    kiln::gate::GameFunctionsEnv gf_env{};
    gf_env.side = KILN_SIDE_CLIENT;
    gf_env.resolve_symbol = [](void*, std::string_view name, uintptr_t* out) -> bool {
        const auto it = symbols.find(std::string(name));
        if (it == symbols.end() || !it->second) return false;
        *out = it->second;
        return true;
    };
    gf_env.feature_on = [](void*, std::string_view cap) -> bool {
        return cap == "ui.character_preview_backend" || cap == "ui.screens" ||
               cap == "visuals.equipment" || cap == "visuals.colors_preview" || cap == "world.entity_incarnation";
    };
    gf_env.owner_alive = [](void*, KilnOwner) -> bool { return true; };
    gf_env.owner_name = [](void*, KilnOwner) -> std::string { return "kiln.ui"; };
    gf_env.owner_is_advanced_mod = [](void*, KilnOwner) -> bool { return false; };
    gf_env.install_entry_hook = [](void*, uint32_t, uintptr_t, uint32_t, uint32_t, bool, KilnTypedFn, void*, KilnHandle* out) -> KilnResult {
        *out = 507;
        return KILN_OK;
    };
    gf_env.install_tap_hook = [](void*, uint32_t, uint32_t, uintptr_t target, bool, KilnMidFn trampoline,
                                 void* trampoline_user, KilnHandle* out) -> KilnResult {
        mids[target] = {trampoline, trampoline_user};
        ++gf_tap_installs;
        if (out) *out = 500 + gf_tap_installs;
        return KILN_OK;
    };
    gf_env.call_with_frame = [](void*, uintptr_t target, KilnCallFrame* frame, uint32_t) -> bool {
        try {
            if (target == reinterpret_cast<uintptr_t>(&game::render)) {
                game::render(reinterpret_cast<void*>(frame->gpr[0]), reinterpret_cast<void*>(frame->gpr[1]),
                             frame->gpr[2], reinterpret_cast<void*>(frame->gpr[3]),
                             reinterpret_cast<const void*>(frame->stack[0]));
                return true;
            }
            return false;
        } catch (...) {
            return false;
        }
    };
    kiln::gate::GameFunctionsCore gf_core(gf_env);
    gf_table = gf_core.table();
    static unsigned prefix_calls = 0;
    static bool prefix_empty_init_only = false;
    std::vector<kiln::gate::functions::ScopedFake> gf_fakes;
    {
        namespace gf = kiln::gate::functions;
        gf_fakes.push_back(gf::world::currentEntityId::set_fake(gf_table, [](void* ctx, void*) { return ctx; }));
        gf_fakes.push_back(gf::world::entityRetire::set_fake(gf_table, [](void*, const void*, uint8_t) -> uint64_t { return 0; }));
        gf_fakes.push_back(gf::world::entityMapEmplace::set_fake(gf_table, [](void*, void* out, const void*) { return out; }));
        gf_fakes.push_back(gf::visuals::resolveEquipmentVisuals::set_fake(gf_table, [](void*, void*, void*, void*) {}));
        gf_fakes.push_back(gf::preview::appearancePrefix::set_fake(gf_table,
            [](void* dst, void* mask, const void* setup, const void* slots, void* items, void* presets) {
                CHECK(setup && *static_cast<uint32_t*>(items) == 77 && *static_cast<uint32_t*>(presets) == 123);
                ++prefix_calls;
                auto* bytes = static_cast<uint8_t*>(dst);
                std::memset(bytes, 0, kpreview::kPrefixBytes);
                // Real PrefixInit writes 1.0f (0x3f800000) at +0x44 of every 0x58-byte record even when no slot has a model.
                const uint32_t one = 0x3f800000u;
                for (size_t i = 0; i != 24; ++i) std::memcpy(bytes + i * 0x58 + 0x44, &one, 4);
                if (!prefix_empty_init_only) {
                    bytes[0] = *static_cast<const uint8_t*>(slots);
                    bytes[16] = static_cast<const uint8_t*>(slots)[1];
                    bytes[0x48] = static_cast<const uint8_t*>(slots)[2];
                    bytes[0x54] = static_cast<const uint8_t*>(slots)[2] != 0;
                    bytes[0x58] = static_cast<const uint8_t*>(slots)[48];
                    bytes[0x58 + 0x48] = static_cast<const uint8_t*>(slots)[49];
                    bytes[0x83f] = 0x92;
                }
                ++*static_cast<uint32_t*>(mask);
                return false; // the game also consumes a partial result
            }));
        gf_fakes.push_back(gf::preview::factory::set_fake(gf_table, game::factory));
        gf_fakes.push_back(gf::preview::destroy::set_fake(gf_table, game::destroy));
        gf_fakes.push_back(gf::preview::update::set_fake(gf_table, game::update));
        gf_fakes.push_back(gf::preview::imageAllocate::set_fake(gf_table, game::allocate));
        gf_fakes.push_back(gf::preview::imageRelease::set_fake(gf_table, game::release));
        gf_fakes.push_back(gf::preview::renderGraphOwner::set_fake(gf_table, game::owner));
        gf_fakes.push_back(gf::preview::imageFormat::set_fake(gf_table, game::format));
        gf_fakes.push_back(gf::preview::imagePending::set_fake(gf_table, game::pending));
        gf_fakes.push_back(gf::preview::imageSize::set_fake(gf_table, game::size));
        gf_fakes.push_back(gf::preview::imageFormatOf::set_fake(gf_table, game::format_of));
    }
    static KilnWorldApi world_api{};
    static uint32_t entity_status = KILN_ECS_OK, entity_cap = 99, entity_cap_reason = 99;
    static std::string entity_cap_text;
    static uint64_t entity_layout = 7;
    static uint32_t entity_gen = 5;
    static bool entity_44_equipped = true;
    static bool has_template = true;
    static bool template_busy = false;
    static bool retire_while_opening = false;
    static std::array<uint8_t, 16> entity_44_tmpl = {0x11, 0x22, 0x33, 0x44, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 1};
    world_api.header = {sizeof world_api, KILN_WORLD_VERSION};
    world_api.capabilities = []() -> uint32_t { return KILN_WORLD_CAP_ECS_READ; };
    world_api.game_world_session = [](uint32_t kind) -> uint64_t { return kind == KILN_WORLD_CLIENT ? 7 : 0; };
    world_api.component_hash = [](KilnStr name) -> uint32_t {
        const std::string_view s(name.ptr ? name.ptr : "", name.len);
        if (s == "RenderEquipment") return 1;
        if (s == "CharacterSetup") return 2;
        if (s == "SlotSelection") return 3;
        return 0;
    };
    world_api.entity_open = [](KilnOwner owner, uint64_t epoch, uint32_t kind, uint64_t session, KilnEntity id, KilnObjectRef* ref) -> KilnResult {
        CHECK(owner == 99 && epoch == owner && kind == KILN_WORLD_CLIENT && session == 7);
        if (id == 45) { *ref = {sizeof *ref, id, 1, kind, session, 99, epoch}; return KILN_OK; }  // static-model NPC
        if (id != 44 && id != 46) return KILN_ERR_NOT_FOUND;
        *ref = {sizeof *ref, id, entity_gen, kind, session, entity_layout, epoch};
        return KILN_OK;
    };
    world_api.entity_validate = [](KilnOwner owner, const KilnObjectRef* ref, KilnObjectInfo* out) -> KilnResult {
        CHECK(owner == 99 && (ref->entity == 44 || ref->entity == 46) && out->size == sizeof *out);
        out->entity = ref->entity;
        out->world_kind = ref->world_kind;
        out->session = entity_status == KILN_ECS_STALE ? 0 : ref->session;
        out->generation = entity_status == KILN_ECS_STALE ? 0 : entity_gen;
        out->layout_stamp = entity_status == KILN_ECS_STALE ? 0 : entity_layout;
        if (entity_status == KILN_ECS_OK && (ref->layout_stamp != entity_layout || ref->generation != entity_gen)) {
            out->status = KILN_ECS_STALE;
            out->session = ref->session;
            out->generation = entity_gen;
            out->layout_stamp = entity_layout;
            out->flags = KILN_OBJECT_HAS_TEMPLATE;
            return KILN_ECS_ERR_STALE;
        }
        out->status = entity_status;
        out->flags = (entity_status == KILN_ECS_OK ? static_cast<uint32_t>(KILN_OBJECT_ALIVE) : 0u) |
                     (has_template ? static_cast<uint32_t>(KILN_OBJECT_HAS_TEMPLATE) : 0u);
        return entity_status == KILN_ECS_OK ? KILN_OK : KILN_ERR_UNAVAILABLE;
    };
    world_api.ecs_snapshot_many = [](KilnOwner owner, const KilnObjectRef* ref, const KilnEcsSnapshotSpec* specs,
                                     uint32_t count, void*, uint32_t, uint32_t* required, uint32_t* presence) -> KilnResult {
        CHECK(owner == 99 && ref && specs && count == 3);
        CHECK(specs[0].component == 1 && specs[1].component == 2 && specs[2].component == 3);
        const bool equipped = ref->entity == 44 ? entity_44_equipped : ref->entity == 46;
        uint32_t total = 0;
        for (uint32_t i = 0; i != count; ++i) {
            const bool has = equipped || (ref->entity == 45 && specs[i].component == 2);  // static NPC has CharacterSetup only
            if (presence) presence[i] = has ? KILN_ECS_OK : KILN_ECS_ABSENT;
            if (has) total += 44;
        }
        if (required) *required = total;
        return total ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    };
    world_api.ecs_template_uuid = [](KilnOwner owner, const KilnObjectRef* ref, uint8_t guid[16]) -> KilnResult {
        CHECK(owner == 99 && ref && guid && has_template);
        if (template_busy) return KILN_ECS_ERR_BUSY;
        if (retire_while_opening) g_subjects.invalidate(ref->entity);
        if (ref->entity == 46) { guid[0] = 0x46; return KILN_OK; }
        if (ref->entity == 44) { std::memcpy(guid, entity_44_tmpl.data(), 16); return KILN_OK; }
        return KILN_ERR_NOT_FOUND;
    };
    // Give the graph and model distinct reflected hierarchy offsets. Resource 0xee has another
    // skeleton, 0xdd is rigid, and 0xcc is temporarily missing.
    static KilnTypesApi types{};
    types.header = {sizeof types, KILN_TYPES_VERSION};
    types.type_by_name = [](KilnStr name) -> const KilnType* {
        const std::string_view s(name.ptr, name.len);
        if (s == "keen::RenderModel") return reinterpret_cast<const KilnType*>(1);
        if (s == "keen::anim_graph::runtime_graph::AnimationGraphResource2_0") return reinterpret_cast<const KilnType*>(2);
        return nullptr;
    };
    types.type_info = [](const KilnType* type, KilnTypeInfo* info) -> KilnResult {
        info->kind = KILN_TYPE_STRUCT;
        info->hash = static_cast<uint32_t>(reinterpret_cast<uintptr_t>(type));
        info->field_count = 1;
        info->type_size = info->hash == 3 ? 16 : 32;
        return KILN_OK;
    };
    types.type_field = [](const KilnType* type, uint32_t, KilnTypeField* field) -> KilnResult {
        *field = {{"hierarchy", 9}, reinterpret_cast<const KilnType*>(3), reinterpret_cast<uintptr_t>(type) * 8};
        return KILN_OK;
    };
    types.type_enum = [](const KilnType*, uint32_t, KilnStr*, int64_t*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    static KilnAssetsApi assets{};
    assets.header = {sizeof assets, KILN_ASSETS_VERSION};
    assets.resource_data = [](const KilnAssetKey* key, const void** ptr, size_t* len) -> KilnResult {
        static std::array<uint8_t, 32> data{};
        data.fill(0);
        if (key->type == 2 && key->guid[0] == 0xfa) data[16] = 1;
        else if (key->type == 1 && key->guid[0] != 0xcc)
            data[8] = key->guid[0] == 0xee ? 2 : key->guid[0] == 0xdd ? 0 : 1;
        else return KILN_ERR_NOT_FOUND;
        *ptr = data.data();
        *len = data.size();
        return KILN_OK;
    };
    static KilnClientState state{};
    static KilnClientApi client_api{};
    static KilnHooksApi hooks{};
    static KilnOwnerRetiringFn revoked = nullptr;
    static uint8_t* current_play = play.data();
    client_api.header = {sizeof client_api, 1};
    client_api.state = [](KilnClientState* out) -> KilnResult { *out = state; return KILN_OK; };
    hooks.header = {sizeof hooks, 2};
    hooks.subscribe_owner_retiring = [](KilnOwner, KilnOwnerRetiringFn fn, void*, KilnHandle* out) -> KilnResult {
        revoked = fn; *out = 91; return KILN_OK;
    };
    hooks.mid2 = [](KilnOwner, uintptr_t site, const KilnHookOrder*, KilnMidFn fn, void* user, KilnHandle* out) -> KilnResult {
        mids[site] = {fn, user}; *out = 100 + mids.size(); return KILN_OK;
    };
    hooks.revoke = [](KilnHandle) -> KilnResult { return KILN_OK; };
    KilnApi host{}; host.size = sizeof host;
    static std::vector<std::pair<int32_t, std::string>> host_logs;
    host_logs.clear();
    host.log = [](KilnOwner owner, int32_t level, KilnStr text) {
        if (owner == 99) host_logs.emplace_back(level, std::string(text.ptr ? text.ptr : "", text.len));
    };
    static const char* build_hash = "5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77";
    host.build_info = [](KilnBuildInfo* out) -> KilnResult {
        out->side = KILN_SIDE_CLIENT;
        std::snprintf(out->exe_sha256, sizeof out->exe_sha256, "%s", build_hash);
        return KILN_OK;
    };
    // the core's answer for the feature and for "qualified/<feature>" (sigdb's measured-build qualification names this exe)
    static bool qualified = true;
    host.feature = [](KilnStr name) -> bool {
        const std::string n(name.ptr, name.len);
        return n == "ui.character_preview_subject_inputs" || n == "ui.character_preview_backend" ||
               (qualified && (n == "qualified/ui.character_preview_backend" || n == "qualified/ui.character_preview_subject_inputs"));
    };
    host.symbol = [](KilnStr name, uintptr_t* out) -> KilnResult {
        const auto it = symbols.find(std::string(name.ptr, name.len));
        *out = it == symbols.end() ? 0 : it->second;
        return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
    };
    host.constant = [](KilnStr name, int64_t* out) -> KilnResult {
        const auto it = constants.find(std::string(name.ptr, name.len));
        if (it == constants.end()) return KILN_ERR_NOT_FOUND;
        *out = it->second;
        return KILN_OK;
    };
    host.on_world_thread = [](uint32_t kind) -> bool { return kind == KILN_WORLD_CLIENT; };
    host.world = [](uint32_t kind) -> uintptr_t { return kind == KILN_WORLD_CLIENT ? 1 : 0; };
    host.singleton = [](uintptr_t, KilnStr name) -> uintptr_t {
        return std::strcmp(name.ptr, "G38UiPlayData") == 0 ? reinterpret_cast<uintptr_t>(current_play) : 0;
    };
    // kiln.caps: the last report of ui.character_preview
    static KilnCapsApi caps{};
    static uint32_t cap_state = 99, cap_reason = 99;
    static std::string cap_text;
    caps.header = {sizeof caps, 1};
    caps.report = [](KilnOwner owner, KilnStr name, uint32_t state, uint32_t reason, KilnStr text) -> KilnResult {
        if (std::string_view(name.ptr, name.len) == "ui.character_preview.entity") {
            entity_cap = state; entity_cap_reason = reason;
            entity_cap_text.assign(text.ptr ? text.ptr : "", text.len);
        }
        if (owner == 99 && std::string(name.ptr, name.len) == "ui.character_preview") {
            cap_state = state; cap_reason = reason; cap_text.assign(text.ptr ? text.ptr : "", text.len);
        }
        return KILN_OK;
    };
    caps.find = [](KilnStr, KilnCapRow*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    static KilnBoneLayerApi bones{};
    static uint32_t copies = 0, stopped_watches = 0;
    bones.header = {sizeof bones, KILN_BONE_LAYER_VERSION};
    bones.silhouette = [](uint32_t who, double*, float*, float*, float* pose, uint32_t capacity) -> uint32_t {
        CHECK(who == 21);
        if (!pose) { ++stopped_watches; return 0; }
        CHECK(capacity >= 1);
        ++copies;
        pose[0] = 7;
        return 1;
    };
    host.service = [](KilnStr name, uint32_t) -> const void* {
        if (std::strcmp(name.ptr, KILN_BONE_LAYER_SERVICE) == 0) return &bones;
        if (std::strcmp(name.ptr, KILN_TYPES_SERVICE) == 0) return &types;
        if (std::strcmp(name.ptr, KILN_ASSETS_SERVICE) == 0) return &assets;
        if (std::strcmp(name.ptr, KILN_WORLD_SERVICE) == 0) return &world_api;
        if (std::strcmp(name.ptr, KILN_CLIENT_SERVICE) == 0) return &client_api;
        if (std::strcmp(name.ptr, KILN_HOOKS_SERVICE) == 0) return &hooks;
        if (std::strcmp(name.ptr, KILN_CAPS_SERVICE) == 0) return &caps;
        if (std::strcmp(name.ptr, KILN_GATE_FUNCTIONS_SERVICE) == 0) {
            kiln_test::note_gf_lookup();
            return gf_table;
        }
        return nullptr;
    };
    // Policy "any" can resolve every signature on a different executable. That is not a measured build: no hooks,
    // and no available capability, even if the overlay already draws. Isolate these boot checks from the real install.
    // The measured builds are sigdb data (the feature's qualification): the core answers "qualified/<feature>" false for
    // any other exe (case 1); no executable identity at all (case 0). Case 2: another exe the core does qualify (client
    // 27054636) installs like the first: kiln-ui compiles in no build.
    for (int unknown = 0; unknown != 3; ++unknown) {
        const pid_t child = fork();
        CHECK(child >= 0);
        if (child == 0) {
            const int before = failures;
            fakevk::overlay = 1;
            if (unknown == 2) build_hash = "9dc2f50dbc4e1734e75bdfc1f76cba141e5013529fa2b6b3f1af04398470253c";
            else if (unknown) build_hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", qualified = false;
            else host.build_info = nullptr;
            kui::preview_ready(&host, 99);
            if (unknown == 2) {
                CHECK(cap_state == KILN_CAP_AVAILABLE && cap_reason == KILN_CAP_REASON_NONE && cap_text.empty());
                CHECK(g_backend && mids.size() == 6);
            } else {
                CHECK(cap_state == KILN_CAP_UNAVAILABLE && cap_reason == KILN_CAP_REASON_POLICY &&
                      cap_text.find("executable") != std::string::npos);
                if (unknown) CHECK(cap_text.find("aaaaaaaa") != std::string::npos);  // names the exe it refused
                CHECK(!g_backend && mids.empty());
            }
            std::fflush(stdout);
            _exit(failures == before ? 0 : 1);
        }
        int result = 0;
        CHECK(waitpid(child, &result, 0) == child && WIFEXITED(result) && WEXITSTATUS(result) == 0);
    }
    // The optional source can be unavailable without turning off the local preview. Exercise the
    // measured build guard, older service tables, missing reflection and a disabled lifetime observer.
    for (int fault = 0; fault != 5; ++fault) {
        std::fflush(stdout);
        const pid_t child = fork();
        CHECK(child >= 0);
        if (child == 0) {
            const int before = failures;
            fakevk::overlay = 1;
            if (fault == 0)
                host.feature = [](KilnStr name) -> bool {
                    const std::string n(name.ptr, name.len);
                    return n == "ui.character_preview_backend" || n == "qualified/ui.character_preview_backend" ||
                           n == "ui.character_preview_subject_inputs";
                };
            if (fault == 1) world_api.header.size = offsetof(KilnWorldApi, ecs_template_uuid);
            if (fault == 2) assets.header.size = offsetof(KilnAssetsApi, resource_data);
            if (fault == 3) types.type_field = nullptr;
            kui::preview_ready(&host, 99);
            if (fault == 4) {
                CHECK(entity_cap == KILN_CAP_AVAILABLE);
                subject::observer_disabled(77);
                report_capability_if_dirty();
            }
            CHECK(cap_state == KILN_CAP_AVAILABLE && cap_reason == KILN_CAP_REASON_NONE);
            constexpr uint32_t reasons[] = {KILN_CAP_REASON_POLICY, KILN_CAP_REASON_SERVICE_OLDER,
                                            KILN_CAP_REASON_SERVICE_MISSING, KILN_CAP_REASON_SYMBOL_MISSING,
                                            KILN_CAP_REASON_FAULTED};
            CHECK(entity_cap == KILN_CAP_UNAVAILABLE && entity_cap_reason == reasons[fault] && !entity_cap_text.empty());
            std::fflush(stdout);
            _exit(failures == before ? 0 : 1);
        }
        int result = 0;
        CHECK(waitpid(child, &result, 0) == child && WIFEXITED(result) && WEXITSTATUS(result) == 0);
    }
    // step 3: a build without one of the bridge's names: no backend, the capability says which name
    symbols.erase("preview/VulkanBackendVtable");
    kui::preview_ready(&host, 99);
    CHECK(cap_state == KILN_CAP_UNAVAILABLE && cap_reason == KILN_CAP_REASON_SYMBOL_MISSING &&
          cap_text.find("preview/VulkanBackendVtable did not resolve") != std::string::npos);
    CHECK(mids.size() == 1);  // only 2b's result site: the backend's hooks need every name first
    {
        char why[160];  // the GPU frame clock has no way to the graphics device then, and says why
        CHECK(!kui::preview_frame_link(why) && std::strstr(why, "preview/VulkanBackendVtable did not resolve"));
    }
    symbols["preview/VulkanBackendVtable"] = reinterpret_cast<uintptr_t>(game::vtable);
    kui::preview_ready(&host, 99);
    // preview_ready binds kiln.gate.functions once per start (bind_from); from here on, every preview_gf_api() call
    // (factory, update, destroy, the image calls) must take gf::bound() and never look the service up again
    const uint32_t gf_lookups_at_ready = kiln_test::gf_lookups_while_bound();
    // every name: the backend is in and advertised; ui.character_preview waits for the overlay to draw with Vulkan
    CHECK(cap_state == KILN_CAP_PENDING && cap_reason == KILN_CAP_REASON_SESSION && cap_text.find("start drawing with Vulkan") != std::string::npos);
    fakevk::overlay = 1;
    CHECK(fakevk::listener != nullptr);
    fakevk::listener();
    CHECK(cap_state == KILN_CAP_AVAILABLE && cap_reason == KILN_CAP_REASON_NONE && cap_text.empty());
    // all 6 taps (PredicateResult, TeardownHook, RecordFrame, RecordHook, UiSlotHook, RendererInit) install via kiln.gate.functions;
    // never the shared predicate
    CHECK(gf_tap_installs == 6);
    CHECK(mids.size() == 6 && mids.count(0x140388ef7) && mids.count(0x14084e7e6) && mids.count(0x140861990) &&
          mids.count(0x140861f7f) && mids.count(0x140bd0fd7) && mids.count(0x140101ea0));
    const auto* api = kui::preview_table();
    CHECK(api->header.version == KILN_PREVIEW_VERSION && api->header.size == sizeof(KilnPreviewApi) && api->set_rotation != nullptr);
    KilnPreviewStatus status{}; status.size = sizeof status;
    CHECK(api->status(&status) == KILN_OK && status.installed == 1 && status.detail[0] == 0);  // advertised since step 3
    {
        char why[160];
        CHECK(kui::preview_frame_link(why) && why[0] == 0);  // the GPU frame clock's way to the device is in
    }

    static uint8_t stack[0x200];
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(stack) + 0x100;
    const uintptr_t context = 0xC0DE;
    std::memcpy(stack + 0x100 - 0x38, &context, 8);
    const auto mid = [](uintptr_t site, KilnRegisters& r) { mids[site].first(&r, mids[site].second); };
    const auto frame = [&](uintptr_t application, uintptr_t r14, uintptr_t frame_rbp) {
        KilnRegisters entry{};
        entry.rcx = application;
        mid(0x140861990, entry);
        KilnRegisters exit{};
        exit.r14 = r14; exit.rbp = frame_rbp;
        mid(0x140861f7f, exit);
        ++kui::presents;  // the engine presents after recording
    };
    const auto refresh = [&] { KilnRegisters r{}; mid(0x140388ef7, r); };  // the game's producer ran (forced)
    const uintptr_t a = addr(app), r14 = a + 0x34428;
    const auto total = [] { return game::calls.factory + game::calls.update + game::calls.render + game::calls.allocate +
                                   game::calls.release + game::calls.destroy; };

    // no handle: the hooks do nothing at all, but the entry link hands the application to the GPU frame clock
    kui::gpu_frames::noted.clear();
    frame(a, r14, rbp);
    CHECK(total() == 0);
    CHECK(kui::gpu_frames::noted.size() == 1 && kui::gpu_frames::noted[0] == a);
    state.size = sizeof state; state.session = KILN_SESSION_REMOTE; state.client_session = 4; state.local_player = 21; state.generation = 2;
    KilnPreviewSilhouette snap{};
    snap.size = sizeof snap;
    CHECK(!copies && !g_producer_demand && !g_preview_work);
    for (uint32_t id : {0u, 22u}) {
        kui::invisible::hidden_local = id;
        CHECK(api->local_silhouette(&snap) == KILN_ERR_NOT_FOUND && !snap.player && !copies && !g_producer_demand);
    }
    kui::invisible::hidden_local = 21;
    CHECK(api->local_silhouette(&snap) == KILN_ERR_NOT_FOUND && snap.player == 21 && g_producer_demand && !g_preview_work);
    refresh();
    CHECK(api->local_silhouette(&snap) == KILN_OK && snap.joint_count == 1 && snap.matrices[0] == 7 && snap.model_count);
    CHECK(api->local_silhouette(nullptr) == KILN_OK && stopped_watches == 1 && !g_producer_demand && !g_preview_work && !total());
    kui::invisible::hidden_local = 0;
    KilnHandle h = 0;
    CHECK(api->create(1, 320, 240, &h) == KILN_OK);
    // demand, but no producer refresh since the demand began: no fresh snapshot, so no instance and no render
    frame(a, r14, rbp);
    CHECK(total() == 0);
    refresh();
    // a hook call without its own entry capture, the wrong application, a null frame context: nothing
    kui::native_images::pumped.clear();
    { KilnRegisters exit{}; exit.r14 = r14; exit.rbp = rbp; mid(0x140861f7f, exit); }
    frame(a, r14 + 8, rbp);
    static uint8_t empty[0x200] = {};
    frame(a, r14, reinterpret_cast<uintptr_t>(empty) + 0x100);
    CHECK(total() == 0);
    // native images' pump (kiln.ui.native_image) runs for this call's application only, ahead of the context check
    CHECK(kui::native_images::pumped.size() == 1 && kui::native_images::pumped[0] == a);
    // before RendererInit promotes the game's renderScenePool (maxScenes=2 -> 32), Kiln refuses Factory cleanly
    // rather than faulting on pool exhaustion, leaving the backend alive for the session
    frame(a, r14, rbp);
    CHECK(total() == 0 && !g_backend->disabled() && !g_previews.disabled());
    {
        KilnPreviewInfo pre{}; pre.size = sizeof pre;
        CHECK(api->info(h, &pre) == KILN_OK && pre.state == KILN_PREVIEW_FAILED);
    }
    CHECK(api->release(h) == KILN_OK);
    // simulate client startup calling RendererInit with stock config (maxScenes=2 at +0x64, maxViews=32 at +0x68):
    // the entry tap promotes maxScenes to 32 in place and grants 30 preview scene slots
    std::vector<uint8_t> renderer_cfg(0x80, 0);
    put(renderer_cfg, 0x64, 2, 4);
    put(renderer_cfg, 0x68, 32, 4);
    {
        KilnRegisters r{};
        r.r8 = addr(renderer_cfg);
        mid(0x140101ea0, r);
    }
    {
        uint32_t promoted = 0, views = 0;
        std::memcpy(&promoted, renderer_cfg.data() + 0x64, 4);
        std::memcpy(&views, renderer_cfg.data() + 0x68, 4);
        CHECK(promoted == 32 && views == 32 && g_scene_pool_slots.load() == 30);
        CHECK(kui::wview::starts == 1 && kui::wview::told_scenes == 32 && kui::wview::told_previews == 30);
    }
    CHECK(api->create(1, 320, 240, &h) == KILN_OK);
    refresh();
    // the first real frame: instance, slot 0 target, update + render with the borrowed context, publication
    frame(a, r14, rbp);
    CHECK(game::calls.factory == 1 && game::calls.allocate == 1 && game::calls.update == 1 && game::calls.render == 1);
    // kiln#430: the factory's scene has no size, so it draws nothing unless the recorder sizes it to Kiln's target
    CHECK(game::calls.scene_sized == 1 && game::calls.previews.size() == 1);
    CHECK(game::scene_of(reinterpret_cast<void*>(*game::calls.previews.begin())).width == 320 &&
          game::scene_of(reinterpret_cast<void*>(*game::calls.previews.begin())).height == 240);
    CHECK(game::calls.allocator == 0xA110C && game::calls.context == context && game::calls.optional == 0);
    uint64_t cfg[6] = {};
    std::memcpy(cfg, game::calls.config.data(), 0x30);
    CHECK(cfg[0] == 0x5E5 && cfg[1] == 0x2E2 && cfg[2] == 0x10 && cfg[3] == 0xC0102 && cfg[4] == 0 && (cfg[5] & 0xff) == 0);
    const auto& d = game::calls.descs.back();
    uint32_t w = 0, hh = 0, depth = 0, flags = 0;
    uint16_t usage = 0;
    std::memcpy(&w, d.data() + 4, 4); std::memcpy(&hh, d.data() + 8, 4); std::memcpy(&depth, d.data() + 0xc, 4);
    std::memcpy(&flags, d.data() + 0x10, 4); std::memcpy(&usage, d.data() + 0x16, 2);
    CHECK(d[0] == 0 && w == 320 && hh == 240 && depth == 1 && flags == 0x1010001 && d[0x14] == 1 && d[0x15] == 0x25 && usage == 0x4c);
    CHECK(std::all_of(d.begin() + 0x18, d.end(), [](uint8_t b) { return b == 0; }));
    Options o{};
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(o[0] == 0 && o[0x83f] == 0x3f && at<uint32_t>(o, 0x8c8) == 0x1234 && at<uint32_t>(o, 0x8cc) == 0x5678);
    CHECK(at<uint32_t>(o, 0x8b0) == 17 && at<uint32_t>(o, 0x8b4) == 23 && at<uint32_t>(o, 0x8b8) == 0x9e099cfc);
    CHECK(o[0x86c] == 0x5c && o[0x87c] == 0x9d && o[0x88c] == 0xfa && o[0x89c] == 0x2b && o[0x8d0] == 1);  // gender 1
    CHECK(at<float>(o, 0x840) == 1 && at<float>(o, 0x84c) == 4 && at<float>(o, 0x850) == 90 * d2r && at<float>(o, 0x85c + 8) == 320);
    CHECK(game::calls.now == 5000 && game::calls.elapsed == 16);
    KilnPreviewInfo i{}; i.size = sizeof i;
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame != 0);
    PublishedTarget p;
    CHECK(kui::preview_published(h, &p) && p.slot == 0 && p.width == 320 && p.height == 240 && p.format == 0x25);
    CHECK(api->status(&status) == KILN_OK && status.installed == 1);
    CHECK(p.texture != 0 && kui::vk::external_state(p.texture) == kui::vkext::State::pending);
    // two-slot rotation over the next frames, two targets in all
    put(client, 0x47d4c8, 5016);
    frame(a, r14, rbp);
    CHECK(game::calls.allocate == 2 && game::calls.render == 2 && game::calls.elapsed == 16);
    CHECK(kui::preview_published(h, &p) && p.slot == 1);
    frame(a, r14, rbp);
    CHECK(game::calls.allocate == 2 && game::calls.render == 3 && game::calls.rendered[2] == game::calls.rendered[0]);
    // resize: the recorder rebuilds the scene, so the preview rests until its last frame has left the GPU
    CHECK(api->resize(h, 160, 120) == KILN_OK);
    frame(a, r14, rbp);
    CHECK(game::calls.render == 3 && game::calls.scene_sized == 1 && !kui::preview_published(h, &p));
    frame(a, r14, rbp);
    CHECK(game::calls.allocate == 3 && kui::preview_published(h, &p) && p.width == 160);
    // the scene follows the new size; without the flag a scene of another size is a fatal error in the game
    CHECK(game::calls.scene_sized == 2 && game::calls.scene_fatal == 0);
    CHECK(game::scene_of(reinterpret_cast<void*>(*game::calls.previews.begin())).width == 160 &&
          game::scene_of(reinterpret_cast<void*>(*game::calls.previews.begin())).height == 120);
    frame(a, r14, rbp);
    frame(a, r14, rbp);
    CHECK(game::calls.release == 2 && game::calls.refs.size() == 2);
    // rotation: updates OptionsLayout::rotation (0x8bc) cleanly on live handle and before first frame; rejects NaN/Inf
    CHECK(api->set_rotation(999999, 1.0f) == KILN_ERR_NOT_FOUND);
    CHECK(api->set_rotation(h, std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(api->set_rotation(h, std::numeric_limits<float>::infinity()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(api->set_rotation(h, -std::numeric_limits<float>::infinity()) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(api->set_rotation(h, -1.5f) == KILN_OK);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
    frame(a, r14, rbp);
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(at<float>(o, OptionsLayout::rotation) == -1.5f);
    CHECK(api->set_rotation(h, std::numeric_limits<float>::quiet_NaN()) == KILN_ERR_INVALID_ARGUMENT);
    frame(a, r14, rbp);
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(at<float>(o, OptionsLayout::rotation) == -1.5f);
    CHECK(api->set_rotation(h, -0.0f) == KILN_OK);
    frame(a, r14, rbp);
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(at<float>(o, OptionsLayout::rotation) == 0.0f && std::signbit(at<float>(o, OptionsLayout::rotation)));
    CHECK(api->set_rotation(h, 1e6f) == KILN_OK);
    frame(a, r14, rbp);
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(at<float>(o, OptionsLayout::rotation) == 1e6f);
    // release: the hooks keep draining until the instance and its targets are gone, then do nothing again
    CHECK(api->release(h) == KILN_OK);
    CHECK(api->set_rotation(h, 0.5f) == KILN_ERR_UNAVAILABLE);
    frame(a, r14, rbp);
    CHECK(game::calls.destroy == 0);
    frame(a, r14, rbp);
    frame(a, r14, rbp);
    CHECK(game::calls.destroy == 1 && game::calls.destroyed_allocator == 0xA110C && game::calls.previews.empty() && game::calls.refs.empty());
    const unsigned quiet = total();
    frame(a, r14, rbp);
    CHECK(total() == quiet);
    // owner revocation frees the instance and its targets
    CHECK(api->create(2, 64, 64, &h) == KILN_OK);
    CHECK(api->set_rotation(h, 2.5f) == KILN_OK);  // set before first frame creates the instance
    refresh();
    frame(a, r14, rbp);
    std::memcpy(o.data(), game::calls.options.data(), o.size());
    CHECK(at<float>(o, OptionsLayout::rotation) == 2.5f);
    frame(a, r14, rbp);
    CHECK(game::calls.previews.size() == 1 && game::calls.refs.size() == 2);
    revoked(2, nullptr);
    frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
    CHECK(game::calls.previews.empty() && game::calls.refs.empty());
    // the client's shutdown: Kiln's instance of that client is destroyed at the guard, before the stock one
    CHECK(api->create(3, 64, 64, &h) == KILN_OK);
    refresh();
    frame(a, r14, rbp);
    CHECK(game::calls.previews.size() == 1);
    const unsigned destroys = game::calls.destroy;
    { KilnRegisters r{}; r.r14 = addr(client); mid(0x14084e7e6, r); }
    CHECK(game::calls.destroy == destroys + 1 && game::calls.previews.empty());
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && i.reason == KILN_PREVIEW_BINDING_CHANGED);
    put(client, 0x466b00, 0);  // the stock preview is gone too
    frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
    CHECK(game::calls.refs.empty() && game::calls.destroy == destroys + 1);  // targets released, nothing destroyed twice
    CHECK(api->release(h) == KILN_OK);
    put(client, 0x466b00, 0x570C);
    // ImagePending can be false while the scene/model is still unresolved: a skipped Render is NOT a new frame.
    CHECK(api->create(8, 64, 64, &h) == KILN_OK);
    refresh();
    game::calls.skip_render = true;
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && i.frame == 0);
    CHECK(!kui::preview_published(h, &p));
    game::calls.skip_render = false;
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
    const uint64_t recorded = i.frame;
    game::calls.skip_render = true;
    frame(a, r14, rbp);  // +0x508 still contains the previous success unless the wrapper resets it
    CHECK(api->info(h, &i) == KILN_OK && i.frame == recorded);
    CHECK(kui::preview_published(h, &p) && p.frame == recorded);
    game::calls.skip_render = false;
    CHECK(api->release(h) == KILN_OK);
    frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
    CHECK(game::calls.previews.empty() && game::calls.refs.empty());
    // The real equipment subscription drives only the requested handle. Wrong caller/id, missing slots,
    // stale bindings and an in-flight old request must never forward a local character.
    {
        namespace gf = kiln::gate::functions;
        KilnHandle actor = 1, local = 0;
        CHECK(g_subjects_installed && entity_cap == KILN_CAP_AVAILABLE);
        CHECK(api->create_entity(8, 0, 64, 32, &actor) == KILN_ERR_INVALID_ARGUMENT && !actor);
        state.local_player = 0;
        CHECK(api->create_entity(8, 44, 64, 32, &actor) == KILN_ERR_UNAVAILABLE && !actor);
        state.local_player = 21;
        CHECK(api->create_entity(8, 404, 64, 32, &actor) == KILN_ERR_NOT_FOUND && !actor);
        CHECK(api->create_entity(8, 44, 64, 32, &actor) == KILN_OK && actor);
        CHECK(api->create(8, 64, 32, &local) == KILN_OK);
        refresh();
        uint32_t id = 44, hide = 76, blend = 123, colors[] = {0, 0, 0, 0, 0, 42, 55};
        uint32_t items = 77, presets = 123;
        uint8_t selections[24 * 48]{0x91};
        struct { void* data; size_t count; } span{selections, 24};
        void* params[11]{};
        params[0] = &id; params[4] = colors; params[8] = &items; params[10] = &presets;
        const auto resolve = [&](uintptr_t site) {
            CHECK(gf::visuals::resolveEquipmentVisuals::invoke_for_test(gf_table, &span, &hide, &blend, params, site).ok());
        };
        resolve(1);
        id = 21; resolve(2);
        id = 44; span.count = 23; resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && !i.frame);
        CHECK(api->info(local, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        CHECK(prefix_calls == 0);
        span.count = 24;
        resolve(2);
        CHECK(prefix_calls == 1 && blend == 123 && hide == 76);
        game::calls.frames.clear();
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.player == 21);
        CHECK(game::calls.frames.size() == 2);
        bool saw_actor = false, saw_local = false;
        for (const auto& bytes : game::calls.frames) {
            std::memcpy(o.data(), bytes.data(), o.size());
            if (o[0] == 0x91) {
                saw_actor = true;
                CHECK(o[0x83f] == 0x92 && at<uint32_t>(o, 0x8c8) == 124 && at<uint32_t>(o, 0x8cc) == 76);
                CHECK(at<uint32_t>(o, 0x8b0) == 42 && at<uint32_t>(o, 0x8b4) == 55);
            } else saw_local = o[0] == 0 && o[0x83f] == 0x3f;
        }
        CHECK(saw_actor && saw_local);
        CHECK(api->release(local) == KILN_OK);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING);
        CHECK(!kui::preview_published(actor, &p));
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty());
        selections[0] = 0x93;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && game::calls.options[0] == 0x93);
        entity_status = KILN_ECS_BUSY;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING);
        entity_status = KILN_ECS_STALE;
        const auto previous = g_subjects.through();
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && i.reason == KILN_PREVIEW_BINDING_CHANGED);
        CHECK(!g_subjects.through() && api->release(actor) == KILN_OK);
        entity_status = KILN_ECS_OK;
        CHECK(api->create_entity(8, 44, 64, 32, &actor) == KILN_OK);
        Inputs late{};
        late.prefix[0] = 7;
        g_subjects.publish(previous, 44, &late);
        refresh();
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING);
        revoked(8, nullptr);
        CHECK(!g_subjects.through());
        // Revoked owner calling create_entity returns KILN_ERR_REVOKED (never NOT_FOUND / UNAVAILABLE).
        CHECK(api->create_entity(8, 404, 64, 32, &actor) == KILN_ERR_REVOKED && !actor);
        CHECK(api->create_entity(8, 44, 64, 32, &actor) == KILN_ERR_REVOKED && !actor);
        const auto before = prefix_calls;
        resolve(2);
        CHECK(prefix_calls == before);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty());

        // Static-model / non-equipped NPC (entity 45: has CharacterSetup only, no RenderEquipment/SlotSelection) is
        // refused cleanly with KILN_ERR_UNAVAILABLE, leaking no image or mailbox entry.
        const size_t images_before = kui::images.size();
        CHECK(api->create_entity(9, 45, 64, 32, &actor) == KILN_ERR_UNAVAILABLE && !actor);
        CHECK(kui::images.size() == images_before && !g_subjects.through());

        // Entity preview works independently of LocalProducer / G38UiPlayData: with no local preview and no refresh(),
        // on_preview_predicate does not force the local producer, yet the entity preview still becomes Ready.
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        {
            KilnRegisters pred{};
            pred.rax = 0;
            mid(0x140388ef7, pred);
            CHECK((pred.rax & 0xff) == 0);  // entity-only preview must not force LocalProducer
        }
        // PrefixInit-only output (1.0f at +0x44 of every record, all 24 model GUIDs zero) must NOT publish.
        prefix_empty_init_only = true;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && !i.frame);
        prefix_empty_init_only = false;
        colors[0] = 2;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && !i.frame);
        colors[0] = 0;
        selections[0] = 0x95;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && game::calls.options[0] == 0x95);

        // Living character archetype changes preserve the preview with the same identity and components.
        entity_layout = 88;
        selections[0] = 0x96;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && game::calls.options[0] == 0x96);

        // Existing instances receive replacement colours. A cleared flag never resets shader parameters,
        // and the engine ignores a secondary-only change while the primary GUID stays the same.
        const auto made = game::calls.factory;
        selections[2] = 0x53;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(game::calls.factory == made && game::calls.options[0x48] == 0x53 && game::calls.options[0x54]);
        selections[2] = 0;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(game::calls.factory == made + 1 && !game::calls.options[0x54]);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        selections[1] = 0x33;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(game::calls.factory == made + 2 && game::calls.options[16] == 0x33);
        selections[1] = 0;

        // Entity ID reuse with a different template UUID (even under the same archetype layout) ends the preview
        // and drains its engine instance and GPU targets cleanly.
        entity_44_tmpl[15] = 2;
        selections[0] = 0x97;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && i.reason == KILN_PREVIEW_BINDING_CHANGED);
        CHECK(!g_subjects.through() && api->release(actor) == KILN_OK);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty());

        // Entity ID reuse by a non-equipped entity (layout changed and RenderEquipment gone) ends the preview too.
        entity_44_tmpl[15] = 1;
        entity_44_equipped = true;
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        selections[0] = 0x98;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        entity_layout = 99;
        entity_44_equipped = false;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && i.reason == KILN_PREVIEW_BINDING_CHANGED);
        CHECK(api->release(actor) == KILN_OK);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty());
        entity_44_equipped = true;
        entity_layout = 7;

        // A transient failure to capture template identity must not leave a permanently unchecked handle.
        template_busy = true;
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_ERR_UNAVAILABLE && !actor);
        if (actor) api->release(actor);
        template_busy = false;

        retire_while_opening = true;
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        retire_while_opening = false;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && !i.frame);
        CHECK(api->release(actor) == KILN_OK);

        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        Inputs no_local{};
        CHECK(!kui::preview_snapshot(&no_local));
        selections[1] = 0xcc;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && !i.frame);
        selections[1] = 0xdd;
        selections[48] = 0xee;
        hide = 2;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        selections[1] = 0xee;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_FAILED && std::strstr(i.detail, "skeleton"));
        CHECK(!kui::preview_published(actor, &p));
        CHECK(api->release(actor) == KILN_OK);
        selections[1] = selections[48] = 0;
        hide = 76;

        // Two different subjects. A priority-zero equipment override runs before the preview copies the
        // original selection span, including a dye byte and a hidden slot. Later writes cannot change the copy.
        KilnHandle second = 0;
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        CHECK(api->create_entity(9, 46, 32, 64, &second) == KILN_OK && second);
        auto override_gear = gf::visuals::resolveEquipmentVisuals::after(gf_table, 99,
            [&](gf::visuals::resolveEquipmentVisuals::AfterEvent&) {
                if (id == 46) { selections[48] = 0xa4; selections[49] = 0xd5; hide = 4; }
            });
        CHECK(override_gear);
        selections[0] = 0x81;
        resolve(2);
        id = 46; colors[0] = 1; colors[5] = 12; selections[0] = 0x82;
        resolve(2);
        override_gear.reset();
        id = 44; colors[0] = 0; colors[5] = 42; hide = 76;
        selections[0] = 0x83; selections[48] = 0; selections[49] = 0;
        game::calls.frames.clear();
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        CHECK(api->info(second, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        CHECK(game::calls.frames.size() == 2);
        for (const auto& bytes : game::calls.frames) {
            std::memcpy(o.data(), bytes.data(), o.size());
            if (o[0] == 0x81) {
                CHECK(o[0x58] == 0 && at<uint32_t>(o, 0x8b0) == 42 && at<uint32_t>(o, 0x8cc) == 76);
                CHECK(!std::memcmp(o.data() + OptionsLayout::gender, gender0, 16));
            } else {
                CHECK(o[0] == 0x82 && o[0x58] == 0xa4 && o[0x58 + 0x48] == 0xd5);
                CHECK(at<uint32_t>(o, 0x8b0) == 12 && at<uint32_t>(o, 0x8cc) == 4);
                CHECK(!std::memcmp(o.data() + OptionsLayout::gender, gender1, 16));
            }
        }
        // An actual empty resolve invalidates a picture immediately, unlike a skipped equipment tick.
        prefix_empty_init_only = true;
        resolve(2);
        prefix_empty_init_only = false;
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && !kui::preview_published(actor, &p));
        // An unrelated server with the same id does not end the client preview.
        std::array<uint8_t, 384> storage{};
        std::array<uint32_t, 5> record{0, 0, 0, 0, 44};
        storage[8] = KILN_WORLD_SERVER;
        CHECK(gf::world::entityRetire::invoke_for_test(gf_table, storage.data(), record.data(), 1).ok());
        CHECK(api->resize(actor, 40, 60) == KILN_OK && api->set_rotation(actor, 0.75f) == KILN_OK);
        resolve(2);
        frame(a, r14, rbp);
        frame(a, r14, rbp);
        CHECK(kui::preview_published(actor, &p) && p.width == 40 && p.height == 60);
        // Same client id, same template, same layout and parent, no intervening recording frame.
        storage[8] = KILN_WORLD_CLIENT;
        CHECK(gf::world::entityRetire::invoke_for_test(gf_table, storage.data(), record.data(), 1).ok());
        resolve(2);
        id = 46; resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && !kui::preview_published(actor, &p));
        CHECK(api->info(second, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        CHECK(api->release(actor) == KILN_OK);
        // A replacement insertion also invalidates when there was no explicit retirement.
        uint64_t result[2] = {1, 1};
        CHECK(gf::world::entityMapEmplace::invoke_for_test(gf_table, storage.data() + 328, result, &id).ok());
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(second, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED && !kui::preview_published(second, &p));
        CHECK(api->release(second) == KILN_OK);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty() && kui::images.size() == images_before);
        // An entity loaded without a template can still be previewed and ends when it disappears.
        has_template = false;
        CHECK(api->create_entity(9, 44, 64, 32, &actor) == KILN_OK && actor);
        id = 44;
        resolve(2);
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_READY);
        entity_status = KILN_ECS_ABSENT;
        frame(a, r14, rbp);
        CHECK(api->info(actor, &i) == KILN_OK && i.state == KILN_PREVIEW_ENDED);
        entity_status = KILN_ECS_OK;
        has_template = true;
        CHECK(api->release(actor) == KILN_OK);
        frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
        CHECK(game::calls.previews.empty() && game::calls.refs.empty());
        revoked(9, nullptr);
    }
    // ---- step 3: kiln.ui's image draws sample the newest published target, on the recording thread only ----
    CHECK(api->create(10, 64, 32, &h) == KILN_OK);
    KilnHandle image = 0;
    CHECK(api->image(h, &image) == KILN_OK && image);
    refresh();
    uint64_t drawn_id = 0;
    const auto draw = [&] { drawn_id = 0; return kui::preview_texture(image, &drawn_id); };
    fakevk::present([&] { CHECK(!draw()); });  // nothing published yet: nothing to draw
    frame(a, r14, rbp);
    CHECK(kui::preview_published(h, &p) && p.texture && p.slot == 0);
    const uint64_t first = p.texture;
    CHECK(kui::vk::external_state(first) == kui::vkext::State::pending);
    // the overlay's next present makes a view of the target's VkImage (2D, its engine format = VkFormat, one level and
    // layer) and draws it
    const uint64_t f1 = fakevk::present([&] { CHECK(draw() && drawn_id != 0); });
    CHECK(f1 != 0 && kui::vk::external_state(first) == kui::vkext::State::ready);
    const VkImageViewCreateInfo& vi = fakevk::ops.made.back();
    CHECK(vi.image == reinterpret_cast<VkImage>(uintptr_t{0x1A6E0000} + p.ref.hi) && vi.format == VK_FORMAT_R8G8B8A8_UNORM);
    CHECK(vi.viewType == VK_IMAGE_VIEW_TYPE_2D && vi.subresourceRange.aspectMask == VK_IMAGE_ASPECT_COLOR_BIT &&
          vi.subresourceRange.levelCount == 1 && vi.subresourceRange.layerCount == 1);
    // another thread than the one that recorded it: never drawn (its frame may not be submitted yet)
    bool elsewhere = true;
    fakevk::registry.begin_frame(fakevk::ops.dev);
    std::thread([&] { uint64_t x = 0; elsewhere = kui::preview_texture(image, &x); }).join();
    fakevk::registry.end_frame(false);
    CHECK(!elsewhere);
    // drain before reuse: the slot an overlay frame still in flight sampled is not rendered over
    frame(a, r14, rbp);
    CHECK(kui::preview_published(h, &p) && p.slot == 1);
    const uint64_t slot1_tex = p.texture;
    const uint64_t f2 = fakevk::present([&] { CHECK(draw()); }, false);
    CHECK(f2 && !kui::vk::external_idle(slot1_tex));
    frame(a, r14, rbp);
    CHECK(kui::preview_published(h, &p) && p.slot == 0 && p.texture == first);
    const unsigned rendered = game::calls.render;
    frame(a, r14, rbp);
    CHECK(game::calls.render == rendered);  // slot 1 is still read by the overlay
    fakevk::signalled.insert(f2);
    frame(a, r14, rbp);
    CHECK(game::calls.render == rendered + 1 && kui::preview_published(h, &p) && p.slot == 1 && p.texture == slot1_tex);
    // the swapchain was recreated: the overlay drops its textures and says so (vk.cpp calls the listener); the handle
    // waits with why and draws nothing, then draws again from its next frame
    fakevk::registry.drop_all("the game's swapchain was recreated");
    fakevk::listener();
    KilnPreviewInfo w3{}; w3.size = sizeof w3;
    CHECK(api->info(h, &w3) == KILN_OK && w3.state == KILN_PREVIEW_WAITING && std::strstr(w3.detail, "swapchain was recreated"));
    fakevk::present([&] { CHECK(!draw()); });
    frame(a, r14, rbp);
    CHECK(api->info(h, &w3) == KILN_OK && w3.state == KILN_PREVIEW_READY && kui::preview_published(h, &p) && p.texture != first &&
          p.texture != slot1_tex);
    fakevk::present([&] { CHECK(draw()); });
    // release: drawn no more at once; the images go only after the overlay's frames that sampled them completed and
    // their views and descriptor sets went
    const uint64_t f3 = fakevk::present([&] { CHECK(draw()); }, false);
    const unsigned releases = game::calls.release;
    CHECK(api->release(h) == KILN_OK);
    fakevk::present([&] { CHECK(!draw()); });
    for (int n = 0; n != 4; ++n) { frame(a, r14, rbp); fakevk::present(); }
    CHECK(game::calls.release == releases && game::calls.refs.size() >= 2);
    fakevk::signalled.insert(f3);
    for (int n = 0; n != 6; ++n) { fakevk::present(); frame(a, r14, rbp); }
    CHECK(game::calls.release == releases + 2 && game::calls.previews.empty() && game::calls.refs.empty());
    fakevk::present();
    CHECK(fakevk::ops.views.empty() && fakevk::ops.sets.empty() && fakevk::registry.size() == 0);

    // kiln#167: GameUiFrame clears preview/UiContext before MainLoop runs RecordFrame; preview/UiSlotHook
    // captures the persistent GameUiData* slot directly and transitions Waiting -> Ready without UiContext,
    // with non-spammy gate diagnostics after >= 60 waiting frames, on gate change, and on transition to Ready.
    const auto note_ui_slot = [&](uintptr_t p) {
        KilnRegisters r{};
        r.rcx = p;
        mid(0x140bd0fd7, r);
    };
    host_logs.clear();
    ui_context = 0;
    note_ui_slot(0);
    CHECK(api->create(10, 64, 64, &h) == KILN_OK);
    refresh();
    for (int f = 0; f != 65; ++f) frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && i.frame == 0);
    CHECK(host_logs.size() == 1 && host_logs[0].first == KILN_LOG_WARN);
    for (const char* field : {"gate=camera_failed", "record_entry_hits=", "record_hook_hits=", "r14_ok=1", "ctx_ok=1",
                              "client_ptr=", "client_ready=1", "stock_preview=", "predicate_hits=", "fresh=1",
                              "on_world_thread=1", "snapshot_ok=1", "camera_ok=0", "scene_refs_ok=0",
                              "overlay_state=1", "backend_stage=skipped_no_inputs"})
        CHECK(host_logs[0].second.find(field) != std::string::npos);

    // Changing the blocking gate while stalled emits one gate-change diagnostic without spamming subsequent frames.
    uintptr_t partial_slot[2] = {0, addr(bundle)};
    note_ui_slot(reinterpret_cast<uintptr_t>(partial_slot));
    for (int f = 0; f != 10; ++f) frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING && i.frame == 0);
    CHECK(host_logs.size() == 2 && host_logs[1].first == KILN_LOG_WARN);
    CHECK(host_logs[1].second.find("waiting_gate_changed") != std::string::npos);
    CHECK(host_logs[1].second.find("gate=scene_refs_failed") != std::string::npos);
    CHECK(host_logs[1].second.find("camera_ok=1") != std::string::npos);
    CHECK(host_logs[1].second.find("scene_refs_ok=0") != std::string::npos);

    // Supplying real GameUiData* slot ({owner, bundle}) while preview/UiContext stays 0 produces Ready and logs once
    // with the real waited frame count (frames=75, not 0).
    uintptr_t persistent_slot[2] = {addr(owner), addr(bundle)};
    note_ui_slot(reinterpret_cast<uintptr_t>(persistent_slot));
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame > 0);
    CHECK(host_logs.size() == 3 && host_logs[2].first == KILN_LOG_INFO);
    CHECK(host_logs[2].second.find("frames=75") != std::string::npos);
    CHECK(host_logs[2].second.find("gate=none") != std::string::npos);
    CHECK(host_logs[2].second.find("backend_stage=ready") != std::string::npos);
    CHECK(host_logs[2].second.find("scene=64x64 scene_resource=0x77 recorder=ready format=37") != std::string::npos);
    CHECK(host_logs[2].second.find("camera_ok=1") != std::string::npos);
    CHECK(host_logs[2].second.find("scene_refs_ok=1") != std::string::npos);
    for (int f = 0; f != 10; ++f) { frame(a, r14, rbp); fakevk::present(); }
    CHECK(host_logs.size() == 3);  // steady Ready frames never spam diagnostics

    // Creating a second handle while the first is Ready does not emit a premature "ready" log while h2 is Waiting.
    KilnHandle h2 = 0;
    CHECK(api->create(10, 64, 64, &h2) == KILN_OK);
    CHECK(api->info(h2, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING);
    CHECK(host_logs.size() == 3);
    frame(a, r14, rbp);
    CHECK(api->info(h2, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame > 0);
    CHECK(host_logs.size() == 4 && host_logs[3].first == KILN_LOG_INFO);
    CHECK(host_logs[3].second.find("waiting=0 ready=2") != std::string::npos);

    CHECK(api->release(h) == KILN_OK && api->release(h2) == KILN_OK);
    for (int f = 0; f != 4; ++f) { frame(a, r14, rbp); fakevk::present(); }

    // Releasing all handles resets diagnostics cleanly so a new episode starts its 60-frame wait budget from 0.
    note_ui_slot(0);
    CHECK(api->create(10, 64, 64, &h) == KILN_OK);
    refresh();
    for (int f = 0; f != 59; ++f) frame(a, r14, rbp);
    CHECK(host_logs.size() == 4);
    frame(a, r14, rbp);
    CHECK(host_logs.size() == 5 && host_logs[4].first == KILN_LOG_WARN);
    CHECK(host_logs[4].second.find("frames=60") != std::string::npos);
    CHECK(api->release(h) == KILN_OK);
    for (int f = 0; f != 4; ++f) { frame(a, r14, rbp); fakevk::present(); }
    ui_context = addr(ui);

    // kiln#430: the line of a preview that does not draw tells a Render that left early (nothing sized the scene, the
    // recorder was not reached) from a recorder that ran and drew nothing.
    note_ui_slot(reinterpret_cast<uintptr_t>(persistent_slot));
    for (const bool early : {true, false}) {
        host_logs.clear();
        game::calls.skip_render = early;
        game::calls.draws_nothing = !early;
        CHECK(api->create(10, 64, 64, &h) == KILN_OK);
        refresh();
        for (int f = 0; f != 65; ++f) frame(a, r14, rbp);
        CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_WAITING);
        CHECK(host_logs.size() == 1 && host_logs[0].second.find("gate=render_skipped") != std::string::npos);
        CHECK(!host_logs.empty() &&
              host_logs[0].second.find(early ? "scene=0x0 scene_resource=0x77 recorder=not_reached format=0"
                                             : "scene=64x64 scene_resource=0x77 recorder=nothing_drawn format=0") != std::string::npos);
        game::calls.skip_render = game::calls.draws_nothing = false;
        CHECK(api->release(h) == KILN_OK);
        for (int f = 0; f != 4; ++f) { frame(a, r14, rbp); fakevk::present(); }
    }

    // ... and a picture that is drawn is shown, whatever the game still has to load: ten of the recorder's eleven
    // readiness bits are about work left anywhere in the renderer, can stay clear for ever, and the game checks none of
    // them for its own preview. The line keeps the difference (recorder=drawn, not ready).
    host_logs.clear();
    game::calls.never_ready = true;
    CHECK(api->create(10, 64, 64, &h) == KILN_OK);
    refresh();
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame > 0);
    CHECK(kui::preview_published(h, &p) && p.width == 64);
    CHECK(host_logs.size() == 1 && host_logs[0].first == KILN_LOG_INFO &&
          host_logs[0].second.find("scene=64x64 scene_resource=0x77 recorder=drawn format=37") != std::string::npos);
    // a second preview of another size has a scene of its own: neither resizes the other's
    const unsigned sized = game::calls.scene_sized;
    KilnHandle wide = 0;
    CHECK(api->create(10, 96, 32, &wide) == KILN_OK);
    for (int f = 0; f != 4; ++f) { frame(a, r14, rbp); fakevk::present(); }
    CHECK(kui::preview_published(wide, &p) && p.width == 96 && kui::preview_published(h, &p) && p.width == 64);
    CHECK(game::calls.scene_sized == sized + 1 && game::calls.scene_fatal == 0);
    CHECK(api->release(wide) == KILN_OK && api->info(h, &i) == KILN_OK);
    const uint64_t shown = i.frame;
    frame(a, r14, rbp);  // the next picture flips the index back
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame > shown);
    // a later frame that draws nothing keeps the last picture
    const uint64_t kept = i.frame;
    game::calls.draws_nothing = true;
    fakevk::present();
    fakevk::present();
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_READY && i.frame == kept);
    game::calls.never_ready = game::calls.draws_nothing = false;
    CHECK(api->release(h) == KILN_OK);
    for (int f = 0; f != 4; ++f) { frame(a, r14, rbp); fakevk::present(); }

    // the overlay's drawing goes off for the session (its device was lost): every handle FAILS with why, later ones too,
    // and the capability says so. A child process: it ends the session's backend.
    std::fflush(stdout);
    const pid_t child = fork();
    if (child == 0) {
        const int before = failures;
        KilnHandle x = 0, y = 0;
        CHECK(api->create(11, 32, 32, &x) == KILN_OK);
        refresh();
        frame(a, r14, rbp);
        CHECK(kui::preview_published(x, &p));
        fakevk::overlay = 2;
        std::snprintf(fakevk::overlay_why, sizeof fakevk::overlay_why, "a Vulkan call returned VK_ERROR_DEVICE_LOST");
        fakevk::registry.drop_all("Kiln's overlay stopped drawing");
        fakevk::listener();
        KilnPreviewInfo xi{}; xi.size = sizeof xi;
        CHECK(api->info(x, &xi) == KILN_OK && xi.state == KILN_PREVIEW_FAILED && std::strstr(xi.detail, "DEVICE_LOST"));
        CHECK(cap_state == KILN_CAP_UNAVAILABLE && cap_reason == KILN_CAP_REASON_FAULTED && cap_text.find("DEVICE_LOST") != std::string::npos);
        CHECK(api->create(12, 32, 32, &y) == KILN_OK && api->info(y, &xi) == KILN_OK && xi.state == KILN_PREVIEW_FAILED);
        frame(a, r14, rbp);
        std::fflush(stdout);
        _exit(failures != before ? 1 : 0);
    }
    int child_status = 0;
    CHECK(child > 0 && waitpid(child, &child_status, 0) == child && WIFEXITED(child_status) && WEXITSTATUS(child_status) == 0);

    // a fault: that preview FAILS, the backend is off for the session, the game's frame goes on
    state.client_session = 5;
    CHECK(api->create(4, 64, 64, &h) == KILN_OK);
    KilnHandle other = 0;
    CHECK(api->create(5, 64, 64, &other) == KILN_OK);
    refresh();
    game::calls.fault_render = true;
    frame(a, r14, rbp);
    CHECK(api->info(h, &i) == KILN_OK && i.state == KILN_PREVIEW_FAILED && std::strstr(i.detail, "faulted"));
    CHECK(api->info(other, &i) == KILN_OK && i.state == KILN_PREVIEW_FAILED);
    CHECK(api->status(&status) == KILN_OK && status.installed == 1 && std::strstr(status.detail, "faulted"));
    CHECK(cap_state == KILN_CAP_UNAVAILABLE && cap_reason == KILN_CAP_REASON_FAULTED && cap_text.find("faulted") != std::string::npos);
    CHECK(entity_cap == KILN_CAP_UNAVAILABLE && entity_cap_reason == KILN_CAP_REASON_FAULTED &&
          entity_cap_text.find("faulted") != std::string::npos);
    game::calls.fault_render = false;
    KilnHandle after = 0;
    CHECK(api->create(6, 64, 64, &after) == KILN_OK && api->info(after, &i) == KILN_OK && i.state == KILN_PREVIEW_FAILED);
    const unsigned renders = game::calls.render, updates = game::calls.update, factories = game::calls.factory;
    refresh();
    frame(a, r14, rbp); frame(a, r14, rbp); frame(a, r14, rbp);
    CHECK(game::calls.render == renders && game::calls.update == updates && game::calls.factory == factories);
    CHECK(api->release(h) == KILN_OK && api->release(other) == KILN_OK && api->release(after) == KILN_OK);
    CHECK(kui::images.empty());
    // Unload cleans up all five kiln.gate.functions tap subscriptions cleanly (and is idempotent on double call).
    kui::preview_unload();
    kui::preview_unload();
    namespace gf = kiln::gate::functions;
    KilnGameFuncTapInfo ti{};
    ti.size = sizeof ti;
    CHECK(gf_table->tap_info(gf::ui::recordFrame::kStableId, gf::ui::recordFrame::tap_entry::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    CHECK(gf_table->tap_info(gf::ui::recordFrame::kStableId, gf::ui::recordFrame::tap_recordHook::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    CHECK(gf_table->tap_info(gf::ui::gameUiFrame::kStableId, gf::ui::gameUiFrame::tap_slotLoaded::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    CHECK(gf_table->tap_info(gf::preview::clientTeardown::kStableId, gf::preview::clientTeardown::tap_teardownHook::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    CHECK(gf_table->tap_info(gf::preview::localProducer::kStableId, gf::preview::localProducer::tap_predicateResult::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    CHECK(gf_table->tap_info(gf::preview::rendererInit::kStableId, gf::preview::rendererInit::tap_entry::kTapIndex, &ti) == KILN_OK &&
          ti.subscriber_count == 0);
    KilnGameFuncInfo fi{};
    fi.size = sizeof fi;
    CHECK(gf_table->info(gf::visuals::resolveEquipmentVisuals::kStableId, &fi) == KILN_OK && fi.subscriber_count == 0);
    CHECK(gf_table->info(gf::world::entityRetire::kStableId, &fi) == KILN_OK && fi.subscriber_count == 0);
    CHECK(gf_table->info(gf::world::entityMapEmplace::kStableId, &fi) == KILN_OK && fi.subscriber_count == 0);
    // 1B review test 6: no preview_gf_api() call looked kiln.gate.functions up again after the start's bind
    CHECK(kiln_test::gf_lookups_while_bound() == gf_lookups_at_ready);
    gf_fakes.clear();
    gf::bind(nullptr);
    gf_table = nullptr;
}

int main() {
    pure_rules();
    captured_layouts();
    backend_contract();
    backend_zero_presents();
    backend_resize_rest();
    backend_lifetime();
    backend_foreign_teardown();
    backend_publication();
    backend_fault();
    backend_bridge();
    backend_wait_all();
    backend_scene_pool_budget();
    backend_shares_scenes();
    capability_table();
    glue();
    std::printf("character_preview_backend_test: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
