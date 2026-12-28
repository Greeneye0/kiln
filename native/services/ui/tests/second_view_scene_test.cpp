// SPDX-License-Identifier: MIT
// Between a second view's settings and the game's records (second_view_scene.h): the quality block, the few bytes of a drawing's
// input and that they come back on every way out, the terrain's boxes, and that a view which shares anything is refused.
#include <cstdio>
#include <map>
#include <string>
#include <vector>

#include "../second_view_scene.h"

static unsigned checks = 0, failed = 0;
#define CHECK(c) do { ++checks; if (!(c) && ++failed <= 40) std::printf("FAIL %d: %s\n", __LINE__, #c); } while (0)

namespace {
using namespace kui::wview;
using namespace kui::wview::bits;

// Memory in named pieces; a read or write outside them fails, and so does the write it is told to fail at.
struct Memory final : Mem {
    std::map<uintptr_t, std::vector<uint8_t>> pieces;
    unsigned writes = 0, fail_at = 0;
    uintptr_t piece(uintptr_t at, size_t bytes) { pieces[at].assign(bytes, 0); return at; }
    uint8_t* find(uintptr_t at, size_t n) {
        for (auto& [base, b] : pieces)
            if (at >= base && at + n <= base + b.size()) return b.data() + (at - base);
        return nullptr;
    }
    bool read(void* out, uintptr_t at, size_t n) override {
        auto* p = find(at, n);
        if (p) std::memcpy(out, p, n);
        return p;
    }
    bool write(uintptr_t at, const void* from, size_t n) override {
        if (++writes == fail_at) return false;
        auto* p = find(at, n);
        if (p) std::memcpy(p, from, n);
        return p;
    }
    template <class T> void set(uintptr_t at, const T& v) { auto* p = find(at, sizeof v); CHECK(p); if (p) std::memcpy(p, &v, sizeof v); }
    template <class T> T at(uintptr_t a) { T v{}; auto* p = find(a, sizeof v); CHECK(p); if (p) std::memcpy(&v, p, sizeof v); return v; }
};

// A stand-in's own layout, the shape sigdb records for client 27410447.  kiln-game-value: not a game value: a test's own numbers
Places places() {
    Places p;
    p.asked_parts = 4, p.asked_quality = 0x40;
    p.view_quality = 0x10, p.view_scene = 0xa0, p.view_state = 0xa8;
    p.state_full = 0xb8, p.state_sizes = 0xa8, p.state_parity = 0x850, p.state_scale = 0xc4, p.state_scale_step = 0xc8, p.state_mesher = 0x978;
    p.scene_root = 0x18, p.scene_state = 0x40, p.scene_tree = 0xa80, p.scene_light = 0x54;
    p.mesher_ready = 0xc42c, p.mesher_source = 0x3c8, p.mesher_other = 0x3d0;
    p.tree_total = 0x110, p.tree_free = 0x10398, p.tree_factor = 0x10494;
    p.input_camera = 0x38, p.input_focus = 0x298, p.focus_own = 0x18, p.input_weather = 0x326, p.input_glass = 0x285;
    p.source_ready = 0x14, p.source_origin = 0x30, p.source_grid = 0x40;
    return p;
}
KilnRenderView own() {
    KilnRenderView v{};
    v.size = sizeof v;
    v.features = KILN_RENDER_VIEW_SHADOWS | KILN_RENDER_VIEW_FOG | KILN_RENDER_VIEW_OCCLUSION | KILN_RENDER_VIEW_GRASS;
    v.shadow_maps = 3, v.shadow_size = 512, v.occlusion_scale = 0.5f;
    v.detail[0] = 16, v.detail[1] = 64, v.detail[2] = 96;
    return v;
}
const ViewQuality& ultra() {  // a player with everything on
    static const ViewQuality q = [] {
        ViewQuality u{};
        u.features = 0xffffffffu;
        u.width = 3840, u.height = 2160;
        u.scale = 0.67f;
        u.shadow_quality = 3, u.shadow_maps = 6, u.shadow_size = 1536;
        u.fog_tile = 8, u.fog_slices = 128, u.fog_third = 32;
        u.bounced = u.ray_tree = u.world_distance = 3;
        u.light_shadows = 4;
        u.flag44 = 1;
        return u;
    }();
    return q;
}

void quality() {
    const auto v = own();
    const ViewQuality q = game_quality(v, 1024, 768, ultra());
    // 29 dynamic size, 25 terrain, 9 occlusion, 6 grass, 5, 3 fog, 1 shadows, 0 hidden parts left out: and nothing of the player's
    CHECK(q.features == ((1u << 29) | (1u << 25) | (1u << 9) | (1u << 6) | (1u << 5) | (1u << 3) | (1u << 1) | 1u));
    CHECK(q.width == 1024 && q.height == 768 && q.scale == 1);
    CHECK(q.shadow_quality == 0 && q.shadow_maps == 3 && q.shadow_size == 512 && q.light_shadows == 0);
    CHECK(q.fog_tile == 12 && q.fog_slices == 64 && q.fog_third == 64);
    CHECK(q.occlusion == 0 && q.occlusion_scale == 0.5f && q.detail[0] == 16 && q.detail[1] == 64 && q.detail[2] == 96);
    CHECK(!q.bounced && !q.ray_tree && !q.world_distance);
    CHECK(q.water == 1 && q.water_waves == 0.25f && q.reflections == 1);
    // whatever a mod turns on: no effects, no smoothing or upscaling, no depth of field, no menu blur
    for (uint32_t all : {uint32_t(KILN_RENDER_VIEW_ALL), 0u}) {
        const uint32_t f = game_features(all);
        for (unsigned bit : {2u, 11u, 12u, 14u, 15u, 17u, 18u, 19u, 20u, 24u, 26u, 28u, 30u, 31u}) CHECK(!(f & (1u << bit)));
        for (unsigned bit : {0u, 25u, 29u}) CHECK(f & (1u << bit));
    }
    // the two that hung a card come only when they are asked for by name
    for (uint32_t one = 1; one < KILN_RENDER_VIEW_ALL; one <<= 1) {
        const bool named = one == KILN_RENDER_VIEW_BOUNCED_LIGHT || one == KILN_RENDER_VIEW_WORLD_DISTANCE;
        CHECK(((game_features(one) & (1u << 27)) != 0) == named);
        CHECK(((game_features(one) & (1u << 7)) != 0) == (one == KILN_RENDER_VIEW_BOUNCED_LIGHT));
        CHECK(game_features(one) != game_features(0));  // every switch does something
    }
    auto w = own();
    w.water = 3, w.reflections = 3, w.fog = 3;
    const ViewQuality u = game_quality(w, 256, 256, ultra());
    CHECK(u.water == 2 && u.water_a == 1 && u.water_waves == 0.075f && u.water_c == 1 && u.water_d == 1 && u.water_e == 3 && u.water_f == 2);
    CHECK(u.reflections == 2 && u.reflections_half == 1 && u.reflections_blur == 0 && u.fog_slices == 128);
}

void descriptions() {
    const auto at = places();
    std::array<uint8_t, 0xd0> d{};
    for (size_t i = 0; i != d.size(); ++i) d[i] = uint8_t(i);
    const uint32_t every = 0xff;
    std::memcpy(d.data() + 4, &every, 4);
    std::memcpy(d.data() + 0x40, &ultra(), sizeof(ViewQuality));
    const auto players = d;
    auto v = own();
    CHECK(describe(d, at, v, 512, 512));
    uint32_t parts;
    std::memcpy(&parts, d.data() + 4, 4);
    CHECK(parts == 0x17f);  // no water, and a size of its own
    CHECK(!std::memcmp(d.data(), players.data(), 4) && !std::memcmp(d.data() + 8, players.data() + 8, 0x38));
    ViewQuality q;
    std::memcpy(&q, d.data() + 0x40, sizeof q);
    CHECK(q.width == 512 && q.shadow_maps == 3);
    v.features |= KILN_RENDER_VIEW_WATER;
    d = players;
    CHECK(describe(d, at, v, 512, 512));
    std::memcpy(&parts, d.data() + 4, 4);
    CHECK(parts == 0x1ff);
    CHECK(!changeable(own(), v) && !changeable(v, own()) && changeable(v, v));
    auto less = v;
    less.features &= ~uint32_t(KILN_RENDER_VIEW_FOG);
    less.shadow_size = 1024;
    CHECK(changeable(v, less));
    auto off = at;
    off.asked_quality = 0x48;  // would not fit
    CHECK(!describe(d, off, v, 512, 512));
}

struct Input {
    Memory mem;
    Places at = places();
    uintptr_t input = 0x10000;
    std::vector<uint8_t> before;
    kphoto::View camera{};
    Input() {
        mem.piece(input, 0x420);
        auto& b = mem.pieces[input];
        for (size_t i = 0; i != b.size(); ++i) b[i] = uint8_t(i * 7 + 1);
        camera.position[0] = fixed(100.5), camera.position[1] = fixed(-3), camera.position[2] = fixed(7000.25);
        camera.rotation[3] = 1;
        camera.near_plane = 0.1f, camera.far_plane = 5000, camera.fov = 1.f;
        std::memcpy(b.data() + 0x38, &camera, offsetof(kphoto::View, kind) + 1);
        before = b;
    }
    bool same() { return mem.pieces[input] == before; }
};

void inputs() {
    Shot s;
    s.position[0] = -12.25, s.position[1] = 80, s.position[2] = 3;
    s.rotation[1] = 1, s.rotation[3] = 0;
    s.fov = 0.5f;
    s.aspect = 1;
    {
        Input t;
        kphoto::View used{};
        InputPatch p(t.mem, t.at);
        CHECK(p.apply(t.input, s, true, &used));
        CHECK(t.mem.at<uint8_t>(t.input) == 1);
        CHECK(t.mem.at<int64_t>(t.input + 0x38) == -int64_t(12.25 * 4294967296.0) && t.mem.at<int64_t>(t.input + 0x40) == int64_t(80) << 32);
        CHECK(t.mem.at<float>(t.input + 0x54) == 1 && t.mem.at<float>(t.input + 0x5c) == 0);
        CHECK(t.mem.at<float>(t.input + 0x70) == 0.1f && t.mem.at<float>(t.input + 0x74) == 5000 && t.mem.at<float>(t.input + 0x78) == 0.5f);
        CHECK(!t.mem.at<uint8_t>(t.input + 0x2b0) && !t.mem.at<uint8_t>(t.input + 0x326) && !t.mem.at<uint8_t>(t.input + 0x285));
        CHECK(used.near_plane == 0.1f && used.far_plane == 5000);
        // nothing else changed
        size_t other = 0;
        const auto& now = t.mem.pieces[t.input];
        for (size_t i = 0; i != now.size(); ++i)
            if (now[i] != t.before[i] && !(i == 0 || (i >= 0x38 && i < 0x7d) || i == 0x2b0 || i == 0x326 || i == 0x285)) ++other;
        CHECK(!other);
        CHECK(!p.apply(t.input, s, true, &used));  // one at a time
        p.restore();
        CHECK(t.same());
        p.restore();
        CHECK(t.same());
    }
    // The way out does not matter: the bytes come back.
    {
        Input t;
        kphoto::View used{};
        try {
            InputPatch p(t.mem, t.at);
            CHECK(p.apply(t.input, s, false, &used));
            CHECK(!t.same());
            throw 1;
        } catch (int) {}
        CHECK(t.same());
    }
    // A write that fails half way leaves nothing behind.
    for (unsigned n = 1; n <= 5; ++n) {
        Input t;
        kphoto::View used{};
        t.mem.fail_at = n;
        InputPatch p(t.mem, t.at);
        CHECK(!p.apply(t.input, s, true, &used));
        CHECK(t.same());
    }
    // Its own planes, a lens that is the player's by chance, a camera that is no perspective, planes the wrong way round.
    {
        Input t;
        kphoto::View used{};
        auto o = s;
        o.near_plane = 2, o.far_plane = 300, o.fov = t.camera.fov;
        InputPatch p(t.mem, t.at);
        CHECK(p.apply(t.input, o, false, &used) && used.near_plane == 2 && used.far_plane == 300);
        CHECK(used.fov != t.camera.fov && std::fabs(used.fov - 1.f) < 1e-6f);
        p.restore();
        o.near_plane = 6000, o.far_plane = 0;
        CHECK(!p.apply(t.input, o, false, &used) && t.same());
        t.mem.set(t.input + 0x7c, uint8_t(1));
        CHECK(!p.apply(t.input, s, false, &used));
        CHECK(!p.apply(0, s, false, &used) && !p.apply(0x99999999, s, false, &used));
    }
    // Which of the game's matrices is this drawing's
    kphoto::View used{};
    used.near_plane = 0.1f, used.far_plane = 5000, used.fov = 0.5f;
    LensAsked d{0, 1.f, 0.1f, 5000, 0.5f};
    CHECK(!tilts(s, d, used));  // a straight one stays
    s.tilted = true;
    CHECK(tilts(s, d, used));
    for (auto change : {+[](LensAsked& l) { l.kind = 4; }, +[](LensAsked& l) { l.fov = 0.6f; }, +[](LensAsked& l) { l.near_plane = 1; },
                        +[](LensAsked& l) { l.far_plane = 200; }, +[](LensAsked& l) { l.aspect = 1.1f; }}) {
        auto o = d;
        change(o);
        CHECK(!tilts(s, o, used));
    }
}

void terrain() {
    Memory mem;
    const auto at = places();
    const uintptr_t source = 0x50000;
    mem.piece(source, 0x40 + 7 * 0x28);
    const float origin[4] = {-1000, 0, -1000, 0};
    mem.set(source + 0x30, origin);
    // a block is 64 m wide on every level: 2 cells of 32 m, 4 of 16 m ... 128 of half a metre
    for (uint32_t l = 0; l != 7; ++l) mem.set(source + 0x40 + l * 0x28, Grid{{2u << l, 2u << l}, {40, 40}});
    const double eye[3] = {0, 50, 0};
    const Box b = around(eye, 96);
    for (uint32_t l = 0; l != 7; ++l) {
        // -96 .. 96 around the eye is 904 .. 1096 from the origin: blocks 14, 15, 16, 17
        CHECK(blocks_in(b, origin, Grid{{2u << l, 2u << l}, {40, 40}}, l) == 16);
    }
    CHECK(blocks_in(b, origin, Grid{{2, 2}, {40, 40}}, 7) == 0);
    CHECK(blocks_in(b, origin, Grid{{0, 2}, {40, 40}}, 0) == 0 && blocks_in(b, origin, Grid{{2, 2}, {40, 0}}, 0) == 0);  // the game divides by these
    CHECK(blocks_in(b, origin, Grid{{2, 2}, {15, 40}}, 0) == 4);  // the store ends here
    const double far_off[3] = {-5000, 0, 0}, beyond[3] = {50000, 0, 0}, nowhere[3] = {1e30, 0, 0};
    CHECK(blocks_in(around(far_off, 96), origin, Grid{{2, 2}, {40, 40}}, 0) == 0);
    CHECK(blocks_in(around(beyond, 96), origin, Grid{{2, 2}, {40, 40}}, 0) == 0);
    CHECK(blocks_in(around(nowhere, 96), origin, Grid{{2, 2}, {40, 40}}, 0) == 0);
    const float bad[4] = {NAN, 0, 0, 0};
    CHECK(blocks_in(b, bad, Grid{{2, 2}, {40, 40}}, 0) == 0);
    CHECK(blocks_in(around(eye, 160), origin, Grid{{1, 1}, {65536, 65536}}, 6) == kMostBlocks + 1);

    uint32_t left = kMostBlocks;
    CHECK(levels_of(mem, at, source, b, &left) == 0 && left == kMostBlocks);  // no data yet: not asked
    mem.set(source + 0x14, 1u);
    CHECK(levels_of(mem, at, source, b, &left) == 0x7f && left == kMostBlocks - 7 * 16);
    left = 40;
    CHECK(levels_of(mem, at, source, b, &left) == 0x60 && left == 8);  // the finest first
    CHECK(levels_of(mem, at, 0, b, &left) == 0 && levels_of(mem, at, 0x90000, b, &left) == 0);
    auto v = own();
    CHECK(reach(v) == 96);
    v.detail[2] = 1000;
    CHECK(reach(v) == 160);
    v.detail[2] = 1;
    CHECK(reach(v) == 64);
}

void whose() {
    Memory mem;
    const auto at = places();
    auto view = [&](uintptr_t base) {
        mem.piece(base, 0x100), mem.piece(base + 0x1000, 0xb00), mem.piece(base + 0x2000, 0xa00);
        mem.set(base + 0xa0, base + 0x1000), mem.set(base + 0xa8, base + 0x2000);
        mem.set(base + 0x1000, base), mem.set(base + 0x1040, base + 0x2000);
        mem.set(base + 0x2000, base), mem.set(base + 0x2008, base + 0x1000);
        mem.set(base + 0x1000 + 0x18, uintptr_t(0x77)), mem.set(base + 0x1000 + 0xa80, base + 0x3000), mem.set(base + 0x2000 + 0x978, base + 0x4000);
        return base;
    };
    const uintptr_t players = view(0x100000), mine = view(0x200000);
    Parts p, m;
    CHECK(parts_of(mem, at, players, &p) && parts_of(mem, at, mine, &m) && !shared(m, p));
    CHECK(m.scene == mine + 0x1000 && m.state == mine + 0x2000 && m.mesher == mine + 0x4000 && m.tree == mine + 0x3000);
    CHECK(shared(p, p));
    for (int i = 0; i != 5; ++i) {
        Parts x = m;
        (i == 0 ? x.scene : i == 1 ? x.state : i == 2 ? x.mesher : i == 3 ? x.tree : x.root) =
            i == 0 ? p.scene : i == 1 ? p.state : i == 2 ? p.mesher : i == 3 ? p.tree : 0x78;
        CHECK(shared(x, p));
    }
    Parts none = m;
    none.mesher = none.tree = 0;  // it may be drawn without
    CHECK(!shared(none, p));
    CHECK(shared(Parts{}, p));
    // The worker poll follows scene -> state. SceneDraw follows state -> scene. All four back links matter.
    for (uintptr_t offset : {0x1000, 0x1040, 0x2000, 0x2008}) {
        uintptr_t original = 0, foreign = 0;
        CHECK(mem.get(mine + offset, &original) && mem.get(players + offset, &foreign));
        mem.set(mine + offset, foreign);
        CHECK(!parts_of(mem, at, mine, &m));
        mem.set(mine + offset, original);
    }
    mem.set(mine + 0xa0, uintptr_t(0));
    CHECK(!parts_of(mem, at, mine, &m) && !parts_of(mem, at, 0, &m));
}
}  // namespace

int main() {
    quality();
    descriptions();
    inputs();
    terrain();
    whose();
    std::printf("second view scene: %u checks, %u failed\n", checks, failed);
    return failed != 0;
}
