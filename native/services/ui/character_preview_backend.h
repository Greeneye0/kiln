// SPDX-License-Identifier: MIT
// kiln.preview's engine backend logic (kiln#167 steps 2c and 3), pure and host-testable: Kiln's own preview instance per
// live handle, its two engine targets, the options record it renders with, the fences that retire targets and
// instances, and (step 3) each published target's texture in Kiln's overlay. Every game call goes through `Engine`
// (character_preview.cpp: the client's functions under SEH; the host test: a fake), every overlay call through `Bridge`
// (kui::vk's external images). Nothing here reads game memory or keeps a borrowed game pointer beyond the application
// and client identities the instance was built from, which only select WHICH engine owner a later destroy/release may use.
// Static evidence: character_preview_sigdb_test.py (OPTIONS_LAYOUT, INSTRUCTIONS_2C, INSTRUCTIONS_3) and r167b/r167c.
#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <unordered_map>
#include <vector>
#include "character_preview_core.h"
#include "character_preview_inputs.h"
#include "scene_ledger.h"
#include "services/kiln_caps.h"

namespace kpreview {

// The 0x8d4-byte options snapshot Update/Render take: the stock description's payload (0x8d0) + validity byte +
// padding. Offsets are the stock description builder's stores (0x140bacd80, D = rbp+0x2f0) and Update's reads of its
// local copy (L = rbp+0x160); the static test checks every one.
struct OptionsLayout {
    static constexpr size_t prefix = 0x000, camera = 0x840, rect = 0x85c, scene = 0x86c, post = 0x87c, animation = 0x88c,
                            gender = 0x89c, flag0 = 0x8ac, flag1 = 0x8ad, hair = 0x8b0, beard = 0x8b4, hash = 0x8b8,
                            rotation = 0x8bc, optional_value = 0x8c0, optional_on = 0x8c4, prefix_mask = 0x8c8,
                            selection_mask = 0x8cc, valid = 0x8d0, bytes = 0x8d4;
};
static_assert(OptionsLayout::camera == kPrefixBytes && OptionsLayout::rect == OptionsLayout::camera + 7 * 4);
using Options = std::array<uint8_t, OptionsLayout::bytes>;

// ---- the stock callers' layouts (since 0.2.0-dev.32.16: sigdb captures, character-preview.json; no field in Kiln) ----
// The factory call's config and result (ClientCreate+0x186.., rsp slots) and the target description (StockTarget, rbp
// slots), each a d8 displacement as the game's code has it (`preview/factory.*`, `preview/target.*`). Kiln builds its
// own copies at the same places: each field is its store's slot minus its block's. All or nothing: a field before its
// block, past Kiln's room or over another field refuses, and the backend stays off.
struct FactorySlots {
    uint32_t config = 0, resources = 0, renderer = 0, shared = 0, color_helper = 0, size = 0, flag = 0;  // the config
    uint32_t result = 0, status = 0, made = 0;  // the result: its status byte (0: made) and the instance
};
struct FactoryLayout {
    size_t resources = 0, renderer = 0, shared = 0, color_helper = 0, size = 0, flag = 0;  // in the config
    size_t status = 0, made = 0;                                                         // in the result
};
struct TargetSlots {
    uint32_t desc = 0, width = 0, height = 0, depth = 0, flags = 0, kind = 0, format = 0, usage = 0;
    uint32_t zero_q0 = 0, zero_q1 = 0, zero_d = 0, zero_b0 = 0, zero_b1 = 0;  // the stores that clear the rest
};
struct TargetLayout {
    size_t width = 0, height = 0, depth = 0, flags = 0, kind = 0, format = 0, usage = 0;
};

namespace stock {
// a d8 displacement as the instruction has it (rbp slots below the frame pointer are negative: 0xc8 = -0x38)
inline int64_t slot(uint32_t d8) { return static_cast<int8_t>(static_cast<uint8_t>(d8)); }
struct Field {
    int64_t at;
    size_t width;
    size_t* out;  // null: a store Kiln only keeps room for
};
// Each field's place in its block (at - block), or false when one is before the block, ends past `room` or (the ones
// Kiln writes) overlaps another; `extent` gets the end of the last.
inline bool place(int64_t block, const Field* f, size_t n, size_t room, size_t* extent) {
    size_t end = 0;
    for (size_t i = 0; i < n; ++i) {
        const int64_t off = f[i].at - block;
        if (off < 0 || static_cast<uint64_t>(off) + f[i].width > room) return false;
        end = std::max(end, static_cast<size_t>(off) + f[i].width);
        for (size_t j = 0; j < i; ++j)
            if (f[i].out && f[j].out && f[i].at < f[j].at + static_cast<int64_t>(f[j].width) &&
                f[j].at < f[i].at + static_cast<int64_t>(f[i].width))
                return false;
    }
    for (size_t i = 0; i < n; ++i)
        if (f[i].out) *f[i].out = static_cast<size_t>(f[i].at - block);
    if (extent) *extent = end;
    return true;
}
}  // namespace stock

// The factory's config (Kiln's room `config_room`) and result (`result_room`).
inline bool resolve_factory_layout(const FactorySlots& s, size_t config_room, size_t result_room, FactoryLayout* out) {
    using stock::slot;
    FactoryLayout l;
    const stock::Field config[] = {{slot(s.resources), sizeof(uint64_t), &l.resources}, {slot(s.renderer), sizeof(uint64_t), &l.renderer},
                                   {slot(s.shared), sizeof(uint64_t), &l.shared}, {slot(s.color_helper), sizeof(uint64_t), &l.color_helper},
                                   {slot(s.size), sizeof(uint64_t), &l.size}, {slot(s.flag), 1, &l.flag}};
    const stock::Field result[] = {{slot(s.status), 1, &l.status}, {slot(s.made), sizeof(uint64_t), &l.made}};
    // into a local layout: *out changes only when both blocks place every field
    if (!stock::place(slot(s.config), config, 6, config_room, nullptr) || !stock::place(slot(s.result), result, 2, result_room, nullptr))
        return false;
    *out = l;
    return true;
}
// Kiln's config: zero, then the pointers and size where this build's factory reads them (the flag stays 0, as the stock
// caller's ESI is 0 there).
inline void fill_factory_config(uint8_t* config, size_t room, const FactoryLayout& l, uint64_t resources, uint64_t renderer,
                                uint64_t shared, uint64_t color_helper, uint64_t size) {
    std::memset(config, 0, room);
    std::memcpy(config + l.resources, &resources, 8);
    std::memcpy(config + l.renderer, &renderer, 8);
    std::memcpy(config + l.shared, &shared, 8);
    std::memcpy(config + l.color_helper, &color_helper, 8);
    std::memcpy(config + l.size, &size, 8);
}
// The target description (Kiln's room `room`); `extent`: the end of the stock caller's last store.
inline bool resolve_target_layout(const TargetSlots& s, size_t room, TargetLayout* out, size_t* extent) {
    using stock::slot;
    TargetLayout l;
    const stock::Field f[] = {{slot(s.width), 4, &l.width}, {slot(s.height), 4, &l.height}, {slot(s.depth), 4, &l.depth},
                              {slot(s.flags), 4, &l.flags}, {slot(s.kind), 1, &l.kind}, {slot(s.format), 1, &l.format},
                              {slot(s.usage), 2, &l.usage}, {slot(s.zero_q0), 8, nullptr}, {slot(s.zero_q1), 8, nullptr},
                              {slot(s.zero_d), 4, nullptr}, {slot(s.zero_b0), 1, nullptr}, {slot(s.zero_b1), 1, nullptr}};
    size_t end = 0;
    if (!stock::place(slot(s.desc), f, sizeof f / sizeof *f, room, &end)) return false;
    *out = l;
    *extent = end;
    return true;
}
// Kiln's description: zero, then the stock caller's values at this build's places.
inline void fill_target_description(uint8_t* d, size_t room, const TargetLayout& l, uint32_t width, uint32_t height,
                                    uint32_t depth, uint32_t flags, uint8_t kind, uint8_t format, uint16_t usage) {
    std::memset(d, 0, room);
    std::memcpy(d + l.width, &width, 4);
    std::memcpy(d + l.height, &height, 4);
    std::memcpy(d + l.depth, &depth, 4);
    std::memcpy(d + l.flags, &flags, 4);
    d[l.kind] = kind;
    d[l.format] = format;
    std::memcpy(d + l.usage, &usage, 2);
}
using Guid = std::array<uint8_t, 16>;

inline constexpr uint32_t kFramesInFlight = 2;  // the Vulkan backend's two frame slots (r167c section 3)
inline constexpr uint32_t kSlots = 2;           // one Kiln target per frame slot
// Client RendererInit sizes renderScenePool (one fixed chunk; bsr requires power-of-two itemsPerChunk),
// maxRenderScenes (clamped by max_views) and VfxCreateSystem's scene pool from config+max_scenes.
// Stock client startup sets max_scenes = 2 (occupied by the world scene and stock character preview).
inline constexpr uint32_t kStockRenderScenes = 2;
inline constexpr uint32_t kTargetMaxRenderScenes = 32;

struct ScenePoolBudget {
    uint32_t target = 0;       // config.max_scenes value to write (== current_scenes when !changed)
    uint32_t extra_slots = 0;  // scene slots available to Kiln preview instances (0 = refuse Factory)
    bool changed = false;      // true iff config.max_scenes should be raised to target
};

// Promote config.max_scenes to the largest power of two <= min(max_views, desired), reserving the game's
// original scene count so Kiln previews never exhaust the single-chunk renderScenePool or shrink a higher value.
inline ScenePoolBudget plan_scene_pool_promotion(uint32_t current_scenes, uint32_t max_views,
                                                 uint32_t desired = kTargetMaxRenderScenes) {
    ScenePoolBudget out{};
    out.target = current_scenes;
    const bool pow2 = current_scenes >= kStockRenderScenes && (current_scenes & (current_scenes - 1)) == 0;
    if (!pow2 || max_views < current_scenes) return out;
    const uint32_t cap = std::min(max_views, desired);
    uint32_t target = current_scenes;
    while (target <= cap / 2) target <<= 1;
    if (target > current_scenes) {
        out.target = target;
        out.extra_slots = target - current_scenes;
        out.changed = true;
    } else if (current_scenes > kStockRenderScenes) {
        out.extra_slots = current_scenes - kStockRenderScenes;
    }
    return out;
}

// FbUiBundle.characterViews.equipmentBodyPartViews.full as the stock screen converts it (0x140b70e60+0x1f4..+0x28e):
// look-at x, y, z and distance as authored, then pitch, yaw and FOV times the engine's degrees-to-radians float.
struct Camera {
    float v[7] = {};
};
inline Camera camera_from_view(const float (&raw)[7], float degrees_to_radians) {
    Camera c;
    for (int n = 0; n != 7; ++n) c.v[n] = n < 4 ? raw[n] : raw[n] * degrees_to_radians;
    return c;
}
struct SceneRefs {
    Guid scene{}, post{};  // Game38ClientResources characterScenePlayer / characterScenePostProcessing (copied)
};
inline bool initialized(const Guid& g) {
    for (const auto b : g) if (b) return true;
    return false;
}
// Constant description inputs, read once from the build (.rdata) and checked against sigdb's statically proven values.
struct DescriptionConstants {
    Guid animation{}, gender0{}, gender1{};
    uint32_t hash = 0;
    uint32_t format_max = 0x92;  // step 3: the engine-to-Vulkan converter's last format (engine format n is VkFormat n)
};

// Step 3: an engine target's texture as Vulkan has it, read from the render-graph owner's texture table and the Vulkan
// backend's texture object (character_preview.cpp; sigdb preview/texture.* and the static test's INSTRUCTIONS_3).
struct TextureFacts {
    uint64_t image = 0;   // VkImage (texture +0x30)
    uint64_t device = 0;  // the backend's VkDevice, vkCreateImage's first argument
    uint32_t width = 0, height = 0, layers = 0;
    uint8_t type = 0, format = 0, samples = 0, mips = 0, usage = 0;  // engine values
};
inline constexpr uint8_t kEngineTexture2D = 1;         // VK_IMAGE_TYPE_2D (0x140fe4520's type table)
inline constexpr uint8_t kEngineUsageSampled = 0x04;   // VK_IMAGE_USAGE_SAMPLED_BIT (0x140fe4520+0x2ac)
// Why the overlay cannot sample this texture as a whole 2D picture of the target's size; nullptr: it can.
inline const char* unsampleable(const TextureFacts& f, uint32_t width, uint32_t height, uint32_t format_max) {
    if (!f.image) return "the preview target has no Vulkan image";
    if (!f.device) return "the preview target's Vulkan device is not known";
    if (f.type != kEngineTexture2D || f.layers != 1 || f.mips != 1 || f.samples != 1)
        return "the preview target is not a single 2D image (layers, mip levels or samples)";
    if (!(f.usage & kEngineUsageSampled)) return "the preview target cannot be sampled";
    if (!f.format || f.format > format_max) return "the preview target's pixel format has no Vulkan format";
    if (f.width != width || f.height != height) return "the preview target is not the size it was made at";
    return nullptr;
}

// The overlay's external textures (kui::vk::register_external_image and friends; the host test: a fake registry).
// State values are kui::vkext::State's.
enum TexState : uint32_t { kTexUnknown = 0, kTexPending = 1, kTexReady = 2, kTexFailed = 3, kTexDropped = 4 };
struct Bridge {
    virtual ~Bridge() = default;
    virtual uint64_t add(const TextureFacts& f) = 0;  // 0: refused (the overlay's external-texture budget)
    virtual void release(uint64_t texture) = 0;        // idempotent; never drawn again
    virtual uint32_t state(uint64_t texture, char (*why)[112]) = 0;
    virtual bool idle(uint64_t texture) = 0;           // no overlay frame that sampled it is in flight
    virtual bool gone(uint64_t texture) = 0;           // released and its view and descriptor are destroyed
};

// ui.character_preview in kiln.caps, from what kiln-ui knows (character_preview.cpp reports it).
struct CapabilityInput {
    bool client = true;           // a game client (kiln-ui answers for this process)
    const char* build_problem = nullptr;  // non-null: executable identity is absent or not a measured client build
    bool sites = false;           // ui.character_preview_backend resolved: every preview and bridge name of this build
    const char* sites_why = "";   // its row's reason when not
    bool installed = false;       // the backend and its four hooks went in
    const char* fault = nullptr;  // the backend turned itself off this session (why)
    uint32_t overlay = 0;         // kui::vk::overlay_vk_state: 0 not drawing yet, 1 drawing with Vulkan, 2 off
    const char* overlay_why = "";
};
struct CapabilityRow {
    uint32_t state = KILN_CAP_UNAVAILABLE, reason = KILN_CAP_REASON_SERVICE_MISSING;
    char text[256] = "";
};
// The checks in order: side, measured executable, sites, hooks, a fault this session, the overlay. Only all of them
// make it available.
inline CapabilityRow capability_row(const CapabilityInput& in) {
    CapabilityRow r;
    const auto set = [&](uint32_t state, uint32_t reason, const char* text, const char* why = nullptr) {
        r.state = state; r.reason = reason;
        std::snprintf(r.text, sizeof r.text, "%s%s", text, why ? why : "");
    };
    const auto or_else = [](const char* why, const char* fallback) { return why && *why ? why : fallback; };
    if (!in.client) set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "the character preview draws only in a game client");
    else if (in.build_problem) set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, in.build_problem);
    else if (!in.sites)
        set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
            "the character preview's engine sites did not resolve on this client build: ",
            or_else(in.sites_why, "a layout check did not match"));
    else if (!in.installed)
        set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "a character preview hook could not be installed (see kiln.log)");
    else if (in.fault) set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, in.fault);
    else if (in.overlay == 2)
        set(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "Kiln's overlay does not draw in this session: ",
            or_else(in.overlay_why, "its drawing went off"));
    else if (in.overlay != 1)
        set(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for Kiln's overlay to start drawing with Vulkan on the game's device");
    else set(KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
    return r;
}

// 0x1402b1ab0: "xxxxxxxx-xxxx-xxxx-xxxx-xxxxxxxxxxxx" -> Data1/Data2/Data3 little-endian, then eight bytes in order.
inline bool parse_engine_guid(const char* text, size_t length, Guid* out) {
    if (!text || !out || length < 36) return false;
    for (size_t n = 0; n != 36; ++n) {
        const char c = text[n];
        const bool dash = n == 8 || n == 13 || n == 18 || n == 23;
        if (dash ? c != '-' : !((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
    }
    const auto hex = [&](size_t at) {
        const auto v = [](char c) { return c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10; };
        return static_cast<uint8_t>(v(text[at]) << 4 | v(text[at + 1]));
    };
    static constexpr size_t order[16] = {6, 4, 2, 0, 11, 9, 16, 14, 19, 21, 24, 26, 28, 30, 32, 34};
    for (size_t n = 0; n != 16; ++n) (*out)[n] = hex(order[n]);
    return true;
}
// 0x140223400: FNV-1a over the GUID's 16 bytes; the zero GUID hashes to 0.
inline uint32_t engine_guid_hash(const Guid& g) {
    if (!initialized(g)) return 0;
    uint32_t h = 2166136261u;
    for (const auto b : g) h = (h ^ b) * 16777619u;
    return h;
}

// 0x140861990+0x3e8..+0x43f: the engine's saturating time difference (INT64_MAX / INT64_MIN are +/- infinity).
inline int64_t elapsed_time(int64_t now, int64_t previous) {
    constexpr int64_t inf = INT64_MAX, ninf = INT64_MIN;
    if (now == inf) return previous == inf ? 0 : inf;
    if (now == ninf) return previous == ninf ? 0 : ninf;
    if (previous == inf) return ninf;
    if (previous == ninf) return inf;
    return static_cast<int64_t>(static_cast<uint64_t>(now) - static_cast<uint64_t>(previous));
}

// The stock description's tail (r167c section 1) over Kiln's own inputs. Zero-initialized: padding is never stale.
inline void build_options(Options& o, const Inputs& in, const Camera& camera, const SceneRefs& refs,
                          const DescriptionConstants& k, float rotation, uint32_t width, uint32_t height) {
    using L = OptionsLayout;
    o.fill(0);
    const auto put = [&](size_t at, const void* p, size_t n) { std::memcpy(o.data() + at, p, n); };
    put(L::prefix, in.prefix.data(), kPrefixBytes);
    put(L::camera, camera.v, sizeof camera.v);
    const float rect[4] = {0.0f, 0.0f, static_cast<float>(width), static_cast<float>(height)};  // unused by Update/Render
    put(L::rect, rect, sizeof rect);
    put(L::scene, refs.scene.data(), 16);
    put(L::post, refs.post.data(), 16);
    put(L::animation, k.animation.data(), 16);
    if (in.gender == 0) put(L::gender, k.gender0.data(), 16);
    else if (in.gender == 1) put(L::gender, k.gender1.data(), 16);  // any other value: the zero GUID, as stock
    o[L::flag0] = 0;
    o[L::flag1] = 1;
    put(L::hair, &in.hair_color, 4);
    put(L::beard, &in.beard_color, 4);
    put(L::hash, &k.hash, 4);
    put(L::rotation, &rotation, 4);
    o[L::optional_on] = 0;  // +0x8c0 stays an unused optional float
    put(L::prefix_mask, &in.prefix_mask, 4);
    put(L::selection_mask, &in.selection_mask, 4);
    o[L::valid] = 1;
}

// Fences: a target used while the engine records frame E (Kiln's epoch: RecordHook calls with a live frame context)
// is complete once the engine began frame E + 2, because beginning a frame waits for its slot's previous frame
// (0x140fc8a50 -> 0x14101d280; begin precedes recording in 0x14090e0a0). Presents (Kiln's present hook) must ALSO
// show two more frames: a second recording in one engine frame cannot age a fence by epoch alone, and an extra
// presenter (frame generation) cannot age it by presents alone. Zero is a valid present origin, never a bypass.
struct FrameClock {
    uint32_t epoch = 0;     // >= 1 once the hook ran
    uint32_t presents = 0;  // vk_presents() at that time, including before the first present
};
inline uint64_t fence_of(const FrameClock& c) { return static_cast<uint64_t>(c.epoch) << 32 | c.presents; }
inline bool fence_done(uint64_t fence, const FrameClock& now) {
    if (!fence) return true;
    const auto epoch = static_cast<uint32_t>(fence >> 32), presents = static_cast<uint32_t>(fence);
    if (static_cast<int32_t>(now.epoch - epoch) < static_cast<int32_t>(kFramesInFlight)) return false;
    if (static_cast<int32_t>(now.presents - presents) < static_cast<int32_t>(kFramesInFlight)) return false;
    return true;
}

enum class Call : uint8_t { ok, failed, faulted };

// The game's operations. Each returns faulted when its SEH guard caught a fault (the backend is then off for the
// session and that resource is abandoned, never touched again); failed is the engine's own refusal.
struct Engine {
    virtual ~Engine() = default;
    virtual Call create(uintptr_t client, uintptr_t* preview) = 0;            // 0x140241cc0 with C's stock config
    virtual Call destroy(uintptr_t client, uintptr_t preview) = 0;            // 0x140242440([C], preview)
    virtual Call allocate(uintptr_t app, uint32_t width, uint32_t height, ImageRef* out) = 0;  // 0x14102cc50
    virtual Call release(uintptr_t app, ImageRef* ref) = 0;                   // 0x14102ed30 (clears ref)
    virtual Call update(uintptr_t preview, const Options& options, int64_t now, int64_t elapsed) = 0;  // 0x140243ed0
    // ok only when this call drew a picture into the target; failed while scene/model resources are unresolved.
    virtual Call render(uintptr_t preview, const ImageRef& target, uintptr_t context, const Options& options) = 0;
    // the stock publication check: failed while ImagePending(&target); ok fills the live width/height/format
    virtual Call published(const ImageRef& target, PublishedTarget* out) = 0;
    // step 3: the target's texture in Vulkan terms; failed (why set) when the device's backend is not the Vulkan one
    virtual Call texture(const ImageRef& target, TextureFacts* out, const char** why) = 0;
};

// What the hook saw this frame. client is set only while C's stock preview lives ([C+0x466b00] != 0); ready adds the
// stock local branch's [C+0x188] and [C+0x47d4e0]; inputs means a fresh snapshot, the camera and both scene references.
struct FrameState {
    uintptr_t app = 0, client = 0, context = 0;
    bool ready = false, inputs = false;
    uint32_t max_engine_instances = UINT32_MAX;  // extra renderScenePool slots granted by RendererInit (0 = refuse Factory)
    int64_t now = 0, previous = 0;
    FrameClock clock;
    Inputs in;
    Camera camera;
    SceneRefs refs;
};

inline constexpr uint32_t kNoSlot = UINT32_MAX;

class Backend final : public PreviewBackend {
    struct Target {
        ImageRef ref;
        uintptr_t app = 0;
        uint32_t width = 0, height = 0;
        uint64_t fence = 0;
        uint64_t texture = 0;            // the overlay's texture of it (0: not registered)
        std::vector<uint64_t> released;  // earlier textures of it (dropped by the overlay): gone before the image goes
    };
    struct Instance {
        uintptr_t client = 0, preview = 0;
        uint32_t width = 0, height = 0, next = 0, newest = kNoSlot;
        uint64_t slot[kSlots] = {};
        int64_t last = 0;
        bool clock = false, destroyed = false;
        bool resized = false;    // its scene still has the size of the frames before
        uint64_t used = 0;       // the fence of its last recorded frame (0: none)
        float rotation = 0.0f;  // stock S+0xf4 starts at 0
        uint64_t scene = 0;     // its place in the renderer's scenes (scene_ledger.h; 0: not counted there)
    };
    Engine& engine_;
    Bridge& bridge_;
    DescriptionConstants k_;
    kui::wview::Ledger* scenes_ = nullptr;
    FrameState frame_;
    bool in_frame_ = false, disabled_ = false;
    char fault_[128] = {};
    bool fault_new_ = false;
    const char* last_stage_ = "init";
    uint64_t next_ = 0;
    std::unordered_map<uint64_t, Instance> instances_;
    std::unordered_map<uint64_t, Target> targets_;
    Options options_{};

    void fault(const char* what) {
        if (!fault_new_ && !*fault_) {
            std::snprintf(fault_, sizeof fault_, "the character preview backend faulted in %s and is off for this session", what);
            fault_new_ = true;
        }
        disabled_ = true;
    }
    ProducedFrame& failed(ProducedFrame& r, const char* what) {
        fault(what);
        r.state = KILN_PREVIEW_FAILED;
        r.fatal = true;
        r.detail = fault_;
        return r;
    }
    uint64_t new_target(uintptr_t app, uint32_t w, uint32_t h, const ImageRef& ref) {
        const uint64_t id = ++next_;
        Target t;
        t.ref = ref; t.app = app; t.width = w; t.height = h;
        targets_[id] = t;
        return id;
    }
    // A target may be rendered into (or released) only when the engine's frames that used it AND the overlay's frames
    // that sampled it are complete.
    bool target_free(const Target& t) {
        return fence_done(t.fence, frame_.clock) && (!t.texture || bridge_.idle(t.texture));
    }
    // Abandoned with its instance (a fault): never rendered or drawn again; the image is never released either, so the
    // overlay's views of it stay valid until they go.
    void abandon(uint64_t id) {
        const auto it = targets_.find(id);
        if (it == targets_.end()) return;
        if (it->second.texture) bridge_.release(it->second.texture);
        targets_.erase(it);
    }
    // The overlay's texture of a just-published target, registered on its first publication and again after the overlay
    // dropped it. nullptr: drawable (or about to be, on the overlay's next frame); else why not, with r.state set.
    const char* bind_texture(Target& t, ProducedFrame& r) {
        if (t.texture) {
            char why[112] = "";
            const uint32_t s = bridge_.state(t.texture, &why);
            if (s == kTexPending || s == kTexReady) return nullptr;
            if (s == kTexFailed) {
                std::snprintf(texture_why_, sizeof texture_why_, "the overlay cannot draw the preview: %s", why);
                r.state = KILN_PREVIEW_FAILED;
                return texture_why_;
            }
            bridge_.release(t.texture);  // dropped: its view and set go once its last use completed
            t.released.push_back(t.texture);
            t.texture = 0;
        }
        TextureFacts f;
        const char* why = nullptr;
        const Call c = engine_.texture(t.ref, &f, &why);
        if (c == Call::faulted) return failed(r, "reading a preview target's Vulkan image"), r.detail;
        const char* bad = c == Call::ok ? unsampleable(f, t.width, t.height, k_.format_max) : why ? why : "the preview target's Vulkan image is not known";
        if (bad) {
            r.state = KILN_PREVIEW_FAILED;
            return bad;
        }
        t.texture = bridge_.add(f);
        if (!t.texture) {
            r.state = KILN_PREVIEW_WAITING;
            return "too many character previews are drawn at once; waiting for one to be released";
        }
        return nullptr;
    }
    char texture_why_[160] = {};

public:
    Backend(Engine& engine, Bridge& bridge, const DescriptionConstants& k) : engine_(engine), bridge_(bridge), k_(k) {}
    void begin_frame(const FrameState& f) {
        frame_ = f;
        in_frame_ = true;
        last_stage_ = f.inputs ? "idle" : "skipped_no_inputs";
    }
    void set_inputs(const Inputs& in) { frame_.in = in; }
    void end_frame() { frame_ = FrameState{}; in_frame_ = false; }
    bool disabled() const { return disabled_; }
    const char* last_stage() const { return last_stage_; }
    // A new fault's text, once (the glue logs it and turns the core off).
    bool take_fault(char (&out)[128]) {
        if (!fault_new_) return false;
        fault_new_ = false;
        std::snprintf(out, sizeof out, "%s", fault_);
        return true;
    }
    // The renderer's scenes are counted together with a second view's (scene_ledger.h): neither gets one the other holds.
    void share(kui::wview::Ledger& scenes) { scenes_ = &scenes; }
    size_t instances() const { return instances_.size(); }
    size_t targets() const { return targets_.size(); }
    size_t live_engine_previews() const {
        size_t n = 0;
        for (const auto& [id, i] : instances_) n += !i.destroyed;
        return n;
    }

    // The client's shutdown is about to destroy its own preview and the shared services Kiln's instances borrow:
    // destroy every engine preview built from this client NOW (the engine's own destroy point). A different client
    // means its shutdown was missed: abandon that instance now, before its numeric client address can be reused. The
    // caller ended every handle; application-owned targets still retire through their fences.
    void teardown(uintptr_t client) {
        for (auto& [id, i] : instances_) {
            if (i.destroyed) continue;
            if (i.client == client) {
                const Call result = engine_.destroy(client, i.preview);
                if (result == Call::faulted) fault("destroying a preview instance at the client's shutdown");
                // Even a clean refusal (no client allocator) leaves an engine scene outstanding until renderer reset.
                if (result == Call::ok && scenes_) scenes_->give(i.scene);
            }
            i.destroyed = true;  // destroyed, foreign or faulted and abandoned: never touched again
        }
    }

    KilnResult create_instance(uint32_t width, uint32_t height, uint64_t, uint32_t, uint64_t& out) override {
        out = 0;
        if (disabled_ || !in_frame_ || !frame_.ready || !frame_.client) {
            last_stage_ = disabled_ ? "disabled" : !in_frame_ ? "no_frame" : !frame_.ready ? "client_not_ready" : "no_client";
            return KILN_ERR_UNAVAILABLE;
        }
        if (frame_.max_engine_instances == 0) {
            last_stage_ = "scene_pool_unavailable";
            return KILN_ERR_UNAVAILABLE;
        }
        if (live_engine_previews() >= frame_.max_engine_instances) {
            last_stage_ = "scene_pool_full";
            return KILN_ERR_BUFFER_TOO_SMALL;
        }
        const uint64_t scene = scenes_ ? scenes_->preview() : 0;
        if (scenes_ && !scene) {  // the last one is a second view's
            last_stage_ = "scene_pool_full";
            return KILN_ERR_BUFFER_TOO_SMALL;
        }
        uintptr_t preview = 0;
        const Call c = engine_.create(frame_.client, &preview);
        // after a fault nobody knows whether the game holds the scene: it stays counted
        if (c == Call::faulted) { last_stage_ = "factory_fault"; return fault("creating a preview instance"), KILN_ERR_INTERNAL; }
        if (c != Call::ok || !preview) {
            if (scenes_) scenes_->give(scene);
            last_stage_ = "factory_refused";
            return KILN_ERR_UNAVAILABLE;
        }
        Instance i;
        i.client = frame_.client; i.preview = preview; i.width = width; i.height = height; i.scene = scene;
        out = ++next_;
        instances_[out] = i;
        last_stage_ = "factory_ok";
        return KILN_OK;
    }
    // At drain, after the instance's last fence: its targets go back, then its engine preview (unless the client's
    // teardown already destroyed it). Another client means the teardown guard missed it: abandoned, never destroyed
    // through a foreign owner. No client this frame: try again later.
    bool destroy_instance(uint64_t id) override {
        auto it = instances_.find(id);
        if (it == instances_.end()) return true;
        Instance& i = it->second;
        for (auto& s : i.slot) {
            if (s && !release_target(s)) return false;
            s = 0;
        }
        if (!i.destroyed) {
            if (!frame_.client) return false;
            if (frame_.client == i.client) {
                const Call result = engine_.destroy(i.client, i.preview);
                if (result == Call::failed) return false; // wait for the client allocator, keep the same ticket
                if (result == Call::faulted) fault("destroying a preview instance");
                else if (scenes_) scenes_->give(i.scene);
            }
        }
        instances_.erase(it);
        return true;
    }
    // Resize = new targets: the current ones retire through the core with their own fences.
    KilnResult set_size(uint64_t id, uint32_t width, uint32_t height, std::vector<Retiring>& retire) override {
        auto it = instances_.find(id);
        if (it == instances_.end()) return KILN_ERR_NOT_FOUND;
        Instance& i = it->second;
        for (auto& s : i.slot) {
            if (s) retire.push_back({s, targets_[s].fence});
            s = 0;
        }
        i.width = width; i.height = height; i.next = 0; i.newest = kNoSlot;
        i.resized = i.used != 0;
        return KILN_OK;
    }
    KilnResult set_rotation(uint64_t id, float radians) override {
        if (!std::isfinite(radians)) return KILN_ERR_INVALID_ARGUMENT;
        auto it = instances_.find(id);
        if (it == instances_.end()) return KILN_ERR_NOT_FOUND;
        it->second.rotation = radians;
        return KILN_OK;
    }
    // After the engine fence: the overlay's last frame that sampled it must be complete too, then its texture is released
    // and the image goes only once the overlay destroyed its view and descriptor set ("ask again" until then).
    bool release_target(uint64_t id) override {
        auto it = targets_.find(id);
        if (it == targets_.end()) return true;
        Target& t = it->second;
        if (t.texture) {
            if (!bridge_.idle(t.texture)) return false;
            bridge_.release(t.texture);
            t.released.push_back(t.texture);
            t.texture = 0;
        }
        for (const uint64_t x : t.released)
            if (!bridge_.gone(x)) return false;
        if (!frame_.app) return false;
        if (frame_.app == it->second.app && engine_.release(it->second.app, &it->second.ref) == Call::faulted)
            fault("releasing a preview target");  // another application object: abandoned, never a foreign owner
        targets_.erase(it);
        return true;
    }
    bool retire_done(uint64_t fence) override { return fence_done(fence, frame_.clock); }

    ProducedFrame produce(uint64_t id, uint64_t) override {
        ProducedFrame r;
        auto it = instances_.find(id);
        if (it == instances_.end() || disabled_) {
            last_stage_ = disabled_ ? "disabled" : "no_instance";
            r.state = KILN_PREVIEW_FAILED;
            r.detail = !disabled_ ? "the preview instance is gone" : *fault_ ? fault_ : "the character preview backend is off for this session";
            return r;
        }
        Instance& i = it->second;
        if (!in_frame_ || !frame_.inputs || !frame_.context || frame_.client != i.client || i.destroyed) {
            last_stage_ = !in_frame_ ? "no_frame" : !frame_.inputs ? "no_inputs" : !frame_.context ? "no_context"
                        : frame_.client != i.client ? "client_mismatch" : "destroyed";
            r.skipped = true;  // nothing recorded this frame
            return r;
        }
        // At the first frame of a new size the game's recorder tears the scene's size-dependent parts down and builds
        // them anew, in the middle of recording. The game does that to its own preview only once the GPU has finished
        // (0x140247770: resize flags 3), so nothing proves that every part may go while a frame before still uses it. A
        // wait is no option inside a recording: this preview rests for the frames in flight instead (it is WAITING then
        // anyway, the old picture is never shown at the new size).
        if (i.resized && !fence_done(i.used, frame_.clock)) {
            last_stage_ = "resize_wait";
            r.skipped = true;
            return r;
        }
        i.resized = false;
        // Never render over the picture the overlay draws: the newest published slot is skipped (it can be the next one
        // when the other slot's last frame published nothing).
        uint32_t use = i.next;
        if (use == i.newest && i.slot[use]) use = (use + 1) % kSlots;
        uint64_t& slot = i.slot[use];
        if (slot && !target_free(targets_[slot])) {
            last_stage_ = "slot_busy";
            r.skipped = true;  // this slot's previous frame may still be in flight (engine or overlay)
            return r;
        }
        if (!slot) {
            ImageRef ref;
            const Call c = engine_.allocate(frame_.app, i.width, i.height, &ref);
            if (c == Call::faulted) { last_stage_ = "allocate_fault"; return failed(r, "allocating a preview target"); }
            if (c != Call::ok || !ref.lo) {
                last_stage_ = "allocate_refused";
                r.state = KILN_PREVIEW_FAILED;
                r.detail = "the character preview target could not be allocated";
                return r;
            }
            slot = new_target(frame_.app, i.width, i.height, ref);
        }
        Target& t = targets_[slot];
        build_options(options_, frame_.in, frame_.camera, frame_.refs, k_, i.rotation, i.width, i.height);
        const int64_t elapsed = elapsed_time(frame_.now, i.clock ? i.last : frame_.previous);
        i.last = frame_.now;
        i.clock = true;
        // From here the target is (or may be) in this frame's commands, whatever the outcome.
        t.fence = fence_of(frame_.clock);
        r.fence = t.fence;
        i.used = t.fence;
        const Call updated = engine_.update(i.preview, options_, frame_.now, elapsed);
        const Call rendered = updated == Call::ok ? engine_.render(i.preview, t.ref, frame_.context, options_) : updated;
        if (rendered == Call::faulted) {
            // The instance and its targets are abandoned (a half-recorded engine object is never touched again).
            for (auto& s : i.slot) { abandon(s); s = 0; }
            i.destroyed = true;
            i.newest = kNoSlot;
            last_stage_ = "render_fault";
            return failed(r, "recording a preview frame");
        }
        const uint32_t used = use;
        i.next = (use + 1) % kSlots;
        if (used == i.newest) i.newest = kNoSlot;  // never: the newest slot is skipped above
        if (rendered != Call::ok) {
            last_stage_ = "render_skipped";
            r.detail = "waiting for the character preview's scene and model resources";
            return r;  // an allocated target is not evidence that this frame was recorded
        }
        PublishedTarget p;
        const Call c = engine_.published(t.ref, &p);
        if (c == Call::faulted) { last_stage_ = "published_fault"; return failed(r, "reading a preview target"); }
        if (c != Call::ok) {
            last_stage_ = "publish_pending";
            r.state = KILN_PREVIEW_WAITING;
            return r;
        }
        if (const char* why = bind_texture(t, r)) {
            last_stage_ = r.state == KILN_PREVIEW_FAILED ? "texture_failed" : "texture_wait";
            r.detail = why;
            return r;  // WAITING (the overlay's budget), or FAILED (it cannot draw this image), or a fault
        }
        p.ref = t.ref;
        p.slot = used;
        p.texture = t.texture;
        r.published = true;
        r.record = p;
        r.state = KILN_PREVIEW_READY;
        i.newest = used;
        last_stage_ = "ready";
        return r;
    }
};
} // namespace kpreview
