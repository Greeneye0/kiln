// SPDX-License-Identifier: MIT
// What the game is asked for, the fields of a drawing and the terrain's boxes after Town Portals 2.0.14,
// Copyright (c) 2026 GreeneyeDS.
//
// kiln.ui: between a second view's settings and the game's own records (since 1.0). Pure: bytes come and go through Mem; host
// test tests/second_view_scene_test.cpp. second_view.cpp is the glue.
//
// The second view never inherits the player's settings: the whole quality block is filled here, field by field. Nothing of the
// player's own is written, but for the few bytes of a drawing's input below, which are the game's caller's own record on its
// stack: they say another camera for the length of one call and are put back before anything else runs.
#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstring>

#include "../camera/photo_link.h"
#include "second_view_lens.h"

namespace kui::wview {

struct Mem {
    virtual bool read(void* out, uintptr_t at, size_t bytes) = 0;  // guarded; false: not readable
    virtual bool write(uintptr_t at, const void* from, size_t bytes) = 0;
    template <class T> bool get(uintptr_t at, T* out) { return at && read(out, at, sizeof *out); }
    template <class T> bool put(uintptr_t at, const T& v) { return at && write(at, &v, sizeof v); }
    virtual ~Mem() = default;
};

// Where the numbers lie on this build (sigdb second-view.json, render-view.json, frame-stages.json, terrain-region.json).
struct Places {
    uint32_t asked_parts = 0, asked_quality = 0;                     // the description a view is made from
    uint32_t view_quality = 0, view_scene = 0, view_state = 0;       // view
    uint32_t state_full = 0, state_sizes = 0, state_parity = 0, state_scale = 0, state_scale_step = 0, state_mesher = 0;
    uint32_t scene_root = 0, scene_state = 0, scene_tree = 0, scene_light = 0;
    uint32_t mesher_ready = 0, mesher_source = 0, mesher_other = 0;
    uint32_t tree_total = 0, tree_free = 0, tree_factor = 0;
    uint32_t input_camera = 0, input_focus = 0, focus_own = 0, input_weather = 0, input_glass = 0;
    uint32_t source_ready = 0, source_origin = 0, source_grid = 0;
};

// ---- what the game's renderer does for a view ----
// kiln-game-value: kept: read in client 27410447 (0xf7450 maps them, 0x11b5b0 has their rules and names)
namespace bits {
enum : uint32_t {
    kOcclusionCulling = 1u << 0, kShadows = 1u << 1, kFog = 1u << 3, kBloom = 1u << 4, kDistance = 1u << 5, kDetail = 1u << 6,
    kBounced = 1u << 7, kGrassMovement = 1u << 8, kOcclusion = 1u << 9, kHeightMap = 1u << 10, kContactShadows = 1u << 13,
    kReflections = 1u << 16, kRayTree = 1u << 21, kSnow = 1u << 22, kWater = 1u << 23, kBricks = 1u << 25, kWorldDistance = 1u << 27,
    kDynamicSize = 1u << 29,
};
}  // namespace bits
// Never for a second view: effects (2, a later version), every way of smoothing and upscaling (14, 15, 18, 19, 20, 28), the depth of
// field (24) and the menus' blur (26). Always: the terrain (25), what is hidden left out (0), and a size of its own (29).
inline uint32_t game_features(uint32_t asked) {
    using namespace bits;
    uint32_t f = kOcclusionCulling | kDistance | kBricks | kDynamicSize;
    constexpr uint32_t pairs[][2] = {
        {KILN_RENDER_VIEW_SHADOWS, kShadows},
        {KILN_RENDER_VIEW_FOG, kFog},
        {KILN_RENDER_VIEW_OCCLUSION, kOcclusion},
        {KILN_RENDER_VIEW_GRASS, kDetail},
        {KILN_RENDER_VIEW_GRASS_MOVEMENT, kGrassMovement},
        {KILN_RENDER_VIEW_CONTACT_SHADOWS, kContactShadows},
        {KILN_RENDER_VIEW_BLOOM, kBloom},
        {KILN_RENDER_VIEW_WATER, kWater},
        {KILN_RENDER_VIEW_REFLECTIONS, kReflections},
        {KILN_RENDER_VIEW_SNOW, kSnow},
        // Bounced light needs the world's distance field, and with it come the ray tree and the moving height map.
        {KILN_RENDER_VIEW_BOUNCED_LIGHT, kBounced | kWorldDistance | kRayTree | kHeightMap},
        {KILN_RENDER_VIEW_WORLD_DISTANCE, kWorldDistance},
    };
    for (const auto& p : pairs)
        if (asked & p[0]) f |= p[1];
    return f;
}
// The parts a view's scene is made with: these cannot change while it lives.
// kiln-game-value: kept: read in client 27410447 (0xf60b0), the bits of the description's u32 at 4
enum : uint32_t { kPartGrass = 1u << 1, kPartWeather = 1u << 2, kPartFog = 1u << 5, kPartBricks = 1u << 6, kPartWater = 1u << 7, kPartOwnSize = 1u << 8 };
inline uint32_t game_parts(uint32_t players, uint32_t asked) {
    // Everything the player's has, as nobody has tried less; the water alone costs two task queues, so it is asked for.
    const uint32_t p = players & ~kPartWater;
    return p | kPartOwnSize | (asked & KILN_RENDER_VIEW_WATER ? uint32_t(kPartWater) : 0u);
}

// The quality block: features, size and one row for every effect.
// kiln-game-value: kept: sigdb @second/BlockMade, @second/BlockKept and @second/BlockMemory check these places in two functions
struct ViewQuality {
    uint32_t features;                                        // 0x00
    uint8_t fog_tile, fog_slices;                             // 0x04
    uint16_t pad06;
    uint32_t fog_third;                                       // 0x08
    uint32_t width, height;                                   // 0x0c
    float scale;                                              // 0x14
    uint8_t smoothing;                                        // 0x18: of the player's upscalers, not used without one
    uint8_t pad19[3];
    float smoothing_numbers[3];                               // 0x1c
    uint32_t smoothing_modes[2];                              // 0x28
    uint32_t reflections;                                     // 0x30
    uint8_t reflections_half, reflections_blur;               // 0x34
    uint16_t pad36;
    uint32_t water;                                           // 0x38
    uint8_t water_a, water_b;                                 // 0x3c
    uint16_t pad3e;
    float water_waves;                                        // 0x40
    uint8_t flag44, flag45, flag46, pad47;                    // 0x44
    uint32_t occlusion;                                       // 0x48
    float occlusion_scale;                                    // 0x4c
    uint32_t shadow_quality, shadow_maps, shadow_size;        // 0x50
    uint32_t bounced, ray_tree, world_distance;               // 0x5c
    uint32_t light_shadows;                                   // 0x68
    float detail[3];                                          // 0x6c
    uint32_t water_c;                                         // 0x78
    uint8_t water_d, pad7d[3];                                // 0x7c
    uint32_t water_e;                                         // 0x80
    uint8_t water_f, pad85[3];                                // 0x84
    uint32_t snow;                                            // 0x88
    uint32_t frames_a_second;                                 // 0x8c: of dynamic resolution; Kiln sets the scale itself
};
// kiln-game-value: kept: the block's size, 0x90, as render/ViewCreate and render/ViewUpdate copy it
static_assert(sizeof(ViewQuality) == 0x90 && offsetof(ViewQuality, width) == 0x0c && offsetof(ViewQuality, reflections) == 0x30 &&
              offsetof(ViewQuality, water_waves) == 0x40 && offsetof(ViewQuality, occlusion) == 0x48 && offsetof(ViewQuality, bounced) == 0x5c &&
              offsetof(ViewQuality, detail) == 0x6c && offsetof(ViewQuality, water_c) == 0x78 && offsetof(ViewQuality, frames_a_second) == 0x8c);

// `players`: the block of the player's own view, for the rows a second view has no setting for (they belong to features it never has).
inline ViewQuality game_quality(const KilnRenderView& v, uint32_t width, uint32_t height, const ViewQuality& players) {
    ViewQuality q = players;
    q.features = game_features(v.features);
    // kiln-game-value: kept: the rows of the game's own Low .. Ultra (client 27410447, 0xfae00)
    constexpr struct { uint8_t tile, slices; uint32_t third; } fog[4] = {{12, 64, 64}, {8, 64, 48}, {8, 96, 32}, {8, 128, 32}};
    constexpr struct { uint32_t kind; uint8_t half, blur; } mirror[4] = {{1, 0, 1}, {1, 0, 0}, {1, 1, 0}, {2, 1, 0}};
    constexpr struct { uint32_t kind; uint8_t a; float waves; uint32_t c; uint8_t d; uint32_t e; uint8_t f; } water[4] = {
        {1, 0, 0.25f, 0, 0, 2, 1}, {1, 1, 0.1f, 1, 0, 2, 1}, {1, 1, 0.075f, 1, 1, 3, 2}, {2, 1, 0.075f, 1, 1, 3, 2}};
    const auto& f = fog[v.fog];
    const auto& m = mirror[v.reflections];
    const auto& w = water[v.water];
    q.fog_tile = f.tile, q.fog_slices = f.slices, q.fog_third = f.third;
    q.width = width, q.height = height;
    q.scale = 1;
    q.reflections = m.kind, q.reflections_half = m.half, q.reflections_blur = m.blur;
    q.water = w.kind, q.water_a = w.a, q.water_b = 0, q.water_waves = w.waves;
    q.water_c = w.c, q.water_d = w.d, q.water_e = w.e, q.water_f = w.f;
    q.bounced = q.ray_tree = q.world_distance = (v.features & (KILN_RENDER_VIEW_BOUNCED_LIGHT | KILN_RENDER_VIEW_WORLD_DISTANCE)) ? 1 : 0;
    q.occlusion = v.occlusion;
    q.occlusion_scale = v.occlusion_scale;
    q.shadow_quality = v.shadow_quality;
    q.shadow_maps = v.shadow_maps;
    q.shadow_size = v.shadow_size;
    q.light_shadows = v.light_shadows;
    std::copy(std::begin(v.detail), std::end(v.detail), q.detail);
    return q;
}

// The description of render/ViewCreate: the one the game made the player's own view from, with this view's parts and quality.
template <size_t N> bool describe(std::array<uint8_t, N>& d, const Places& at, const KilnRenderView& v, uint32_t width, uint32_t height) {
    if (at.asked_parts + sizeof(uint32_t) > N || at.asked_quality + sizeof(ViewQuality) > N) return false;
    uint32_t parts;
    ViewQuality players;
    std::memcpy(&parts, d.data() + at.asked_parts, sizeof parts);
    std::memcpy(&players, d.data() + at.asked_quality, sizeof players);
    parts = game_parts(parts, v.features);
    const ViewQuality q = game_quality(v, width, height, players);
    std::memcpy(d.data() + at.asked_parts, &parts, sizeof parts);
    std::memcpy(d.data() + at.asked_quality, &q, sizeof q);
    return true;
}
// Whether the scene made for `was` can be changed to `now` while it lives. The parts it was made with cannot.
inline bool changeable(const KilnRenderView& was, const KilnRenderView& now) {
    return (was.features & KILN_RENDER_VIEW_WATER) == (now.features & KILN_RENDER_VIEW_WATER);
}

// ---- a drawing's camera ----
inline int64_t fixed(double metres) { return int64_t(std::llround(metres * 4294967296.0)); }  // the game's 32.32 places

// The bytes of the player's own drawing that say what is drawn from where. Written before the second view's call, put back after
// it, on every way out. The call gets the game's own input: parts of it point at itself.
class InputPatch {
public:
    InputPatch(Mem& mem, const Places& at) : mem_(mem), at_(at) {}
    ~InputPatch() { restore(); }
    InputPatch(const InputPatch&) = delete;
    InputPatch& operator=(const InputPatch&) = delete;

    // `used`: the camera the game is given. False: nothing is changed.
    bool apply(uintptr_t input, const Shot& s, bool cut, kphoto::View* used) {
        if (input_ || !input) return false;
        if (!mem_.get(input, &cut_) || !mem_.read(&camera_, input + at_.input_camera, kCamera) ||
            !mem_.get(input + at_.input_focus + at_.focus_own, &focus_) || !mem_.get(input + at_.input_weather, &weather_) ||
            !mem_.get(input + at_.input_glass, &glass_)) return false;
        if (camera_.kind != 0) return false;  // the player's own is no perspective: a picture of the map, for example
        kphoto::View v = camera_;
        for (int i = 0; i != 3; ++i) v.position[i] = fixed(s.position[i]);
        std::memcpy(v.rotation, s.rotation, sizeof v.rotation);
        if (s.near_plane > 0) v.near_plane = s.near_plane;
        if (s.far_plane > 0) v.far_plane = s.far_plane;
        v.fov = s.fov;
        // The opening's lens is told from the player's by its numbers (tilts below), so they are never the same.
        if (v.fov == camera_.fov) v.fov = std::nextafter(v.fov, 0.f);
        if (!(v.near_plane > 0 && v.near_plane < v.far_plane)) return false;
        input_ = input;
        const uint8_t off = 0, first = cut;
        if (mem_.put(input, first) && mem_.write(input + at_.input_camera, &v, kCamera) &&
            mem_.put(input + at_.input_focus + at_.focus_own, off) &&  // the terrain is finest where this camera is
            mem_.put(input + at_.input_weather, off) &&                // rain and snow need effects
            mem_.put(input + at_.input_glass, off)) {
            *used = v;
            return true;
        }
        restore();
        return false;
    }
    void restore() {
        const uintptr_t input = input_;
        input_ = 0;
        if (!input) return;
        mem_.put(input, cut_);
        mem_.write(input + at_.input_camera, &camera_, kCamera);
        mem_.put(input + at_.input_focus + at_.focus_own, focus_);
        mem_.put(input + at_.input_weather, weather_);
        mem_.put(input + at_.input_glass, glass_);
    }

private:
    static constexpr size_t kCamera = offsetof(kphoto::View, kind) + 1;
    Mem& mem_;
    const Places& at_;
    uintptr_t input_ = 0;
    kphoto::View camera_{};
    uint8_t cut_ = 0, focus_ = 0, weather_ = 0, glass_ = 0;
};

// The description the game makes a matrix from (render.projectionMatrix), as far as it is needed here.
struct LensAsked {
    uint32_t kind;
    float aspect, near_plane, far_plane, fov;
};
// Whether this matrix is the one of the drawing's own lens: the game makes others in the same call.
inline bool tilts(const Shot& s, const LensAsked& d, const kphoto::View& used) {
    return s.tilted && d.kind == 0 && d.fov == used.fov && d.near_plane == used.near_plane && d.far_plane == used.far_plane &&
           std::fabs(d.aspect - s.aspect) <= 0.02f * s.aspect;
}

// ---- the terrain ----
// A store of the game's lets go of what nobody asked for during two of its updates. The blocks around the view's eye are asked for
// so that they are still there at the next drawing.
inline constexpr uint32_t kLevels = 7;           // kiln-game-value: kept: levels of a terrain source (client 27410447, 0x10ebca0)
inline constexpr uint32_t kMostBlocks = 256;     // for each view and time; more is left out, the coarsest first
struct Box {
    float lo[4], hi[4];
};
inline float reach(const KilnRenderView& v) { return std::clamp(v.detail[2], 64.f, 160.f); }
inline Box around(const double p[3], float metres) {
    Box b{};
    for (int i = 0; i != 3; ++i) b.lo[i] = float(p[i] - metres), b.hi[i] = float(p[i] + metres);
    return b;
}
struct Grid {
    uint32_t cell[2], blocks[2];  // the size of a block in cells, the number of blocks; x and z
};
// kiln-game-value: kept: sigdb @second/Grid, @second/GridCount: four u32, and 0x28 bytes from one level to the next
static_assert(sizeof(Grid) == 16);
inline constexpr uint32_t kGridStep = 0x28;  // kiln-game-value: kept: the same place
// How many blocks of a level the box touches. 0: none, or a level the game must not be asked about (it divides by its cells).
inline uint32_t blocks_in(const Box& b, const float origin[3], const Grid& g, uint32_t level) {
    if (level >= kLevels) return 0;
    const double size = 32.0 / double(1u << level);  // kiln-game-value: kept: a cell of level 0, metres (client 27410447, 0x10ebda8)
    uint64_t n = 1;
    for (int i = 0; i != 2; ++i) {
        const int axis = i * 2;
        if (!g.cell[i] || !g.blocks[i] || g.cell[i] > 65536 || g.blocks[i] > 65536 || !std::isfinite(origin[axis])) return 0;
        const double first = std::floor((double(b.lo[axis]) - origin[axis]) / size), last = std::ceil((double(b.hi[axis]) - origin[axis]) / size);
        if (!(first > -4e9 && last < 4e9) || last <= 0) return 0;
        const uint64_t from = uint64_t(std::max(0.0, first)) / g.cell[i];
        const uint64_t to = std::min<uint64_t>(g.blocks[i], (uint64_t(last) + g.cell[i] - 1) / g.cell[i]);
        if (to <= from) return 0;
        n *= to - from;
    }
    return n > kMostBlocks ? kMostBlocks + 1 : uint32_t(n);
}
// The levels to ask a source for, as bits; `left`: blocks still allowed. The finest levels first: these are the ones nobody else holds.
inline uint32_t levels_of(Mem& mem, const Places& at, uintptr_t source, const Box& b, uint32_t* left) {
    uint32_t has = 0, levels = 0;
    float origin[3]{};
    if (!mem.get(source + at.source_ready, &has) || !has || !mem.get(source + at.source_origin, &origin)) return 0;
    for (uint32_t level = kLevels; level-- > 0;) {
        Grid g{};
        if (!mem.get(source + at.source_grid + level * kGridStep, &g)) return levels;
        const uint32_t n = blocks_in(b, origin, g, level);
        if (!n || n > *left) continue;
        *left -= n;
        levels |= 1u << level;
    }
    return levels;
}

// ---- whose is what ----
struct Parts {
    uintptr_t view = 0, scene = 0, state = 0, mesher = 0, tree = 0, root = 0;
};
inline bool parts_of(Mem& mem, const Places& at, uintptr_t view, Parts* out) {
    Parts p;
    p.view = view;
    // The worker check goes from scene to state and drawing the other way. Both must lead back to this view.
    uintptr_t back = 0, state = 0;
    std::array<uintptr_t, 2> links{};  // @second/Backlinks: view, scene
    if (!view || !mem.get(view + at.view_scene, &p.scene) || !mem.get(view + at.view_state, &p.state) || !p.scene || !p.state ||
        !mem.get(p.scene, &back) || back != view || !mem.get(p.scene + at.scene_state, &state) || state != p.state ||
        !mem.get(p.state, &links) || links[0] != view || links[1] != p.scene ||
        !mem.get(p.state + at.state_mesher, &p.mesher) || !mem.get(p.scene + at.scene_tree, &p.tree) ||
        !mem.get(p.scene + at.scene_root, &p.root)) return false;
    *out = p;
    return true;
}
// Null: the view shares nothing with the player's own, so nothing that is done to it is done to theirs.
inline const char* shared(const Parts& own, const Parts& players) {
    if (!own.view || !own.scene || !own.state) return "the game made it without a scene of its own";
    if (own.view == players.view || own.scene == players.scene || own.state == players.state) return "it is the player's own view";
    if (own.mesher && own.mesher == players.mesher) return "it makes its terrain with the player's";
    if (own.tree && own.tree == players.tree) return "it reads the player's far terrain";
    if (own.root != players.root) return "it belongs to another renderer";
    return nullptr;
}

}  // namespace kui::wview
