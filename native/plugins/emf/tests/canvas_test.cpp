// SPDX-License-Identifier: MIT
// Host tests of kiln-emf's EmfApi v35 canvases without the game (src/canvas_model.*): the store (ids per mod, checked numbers,
// caps), the drawing lists, the layout from a corner, the fog cells, the kiln.map canvas of a MAP command and the list as flat
// items for Kiln.Ui. Ported from EMF 0.6.24's tests/test_canvas.cpp (the cases of the store, the layout, the fog and the draw
// order), with the cases of what is new on Kiln added.
#include <algorithm>
#include <cmath>
#include <cstdio>
#include <string>
#include <vector>

#include "canvas_model.h"

using namespace kemf::canvas;

static int g_fail = 0, g_pass = 0;
#define CHECK(c)                                                              \
    do {                                                                      \
        if (c) ++g_pass;                                                      \
        else {                                                                \
            ++g_fail;                                                         \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);          \
        }                                                                     \
    } while (0)
static bool near(double a, double b, double eps = 1e-3) { return std::fabs(a - b) <= eps; }

static EmfCanvas spec(float x, float y, float w, float h, uint8_t corner = EMF_CANVAS_TOP_RIGHT, uint8_t shape = EMF_CANVAS_CIRCLE) {
    EmfCanvas c{};
    c.size = sizeof c;
    c.corner = corner;
    c.shape = shape;
    c.x = x;
    c.y = y;
    c.w = w;
    c.h = h;
    return c;
}

static EmfCanvasCmd circle(float cx, float cy, float r) {
    EmfCanvasCmd c{};
    c.kind = EMF_CANVAS_CIRCLE_CMD;
    c.rgba = 0xffffffffu;
    c.a[0] = cx;
    c.a[1] = cy;
    c.a[2] = r;
    return c;
}

static EmfCanvasCmd world_cmd(uint8_t kind, float x, float z, float mpu, uint32_t rgba = 0xffffffffu) {
    EmfCanvasCmd c{};
    c.kind = kind;
    c.rgba = rgba;
    c.a[0] = x;
    c.a[1] = z;
    c.a[2] = mpu;
    return c;
}

static void test_store() {
    using R = CanvasStore::SetResult;
    CanvasStore s;
    CHECK(s.generation() == 0);
    EmfCanvas c = spec(16, 16, 220, 220);
    CHECK(s.set("minimap", "map", &c) == R::Ok);
    CHECK(s.generation() == 1);
    c.w = c.h = 300;
    CHECK(s.set("minimap", "map", &c) == R::Replaced);
    CHECK(s.generation() == 2);
    CHECK(s.set("minimap", "map", &c) == R::Replaced && s.generation() == 2);  // the same spec again changes nothing
    CHECK(s.set("minimap", "has space", &c) == R::BadId);
    CHECK(s.set("minimap", "", &c) == R::BadId);
    CHECK(s.set("minimap", std::string(49, 'a').c_str(), &c) == R::BadId);
    CHECK(s.set("minimap", std::string(48, 'a').c_str(), &c) == R::Ok);
    CHECK(s.set("minimap", "a.b-c_d:e9", &c) == R::Ok);
    CHECK(s.set("minimap", nullptr, &c) == R::BadId);
    EmfCanvas bad = c;
    bad.w = std::nanf("");
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.w = 2000;  // more than a screen
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.w = 7;
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.corner = 7;
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.shape = 2;
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.size = 8;  // an older or broken struct
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    bad = c;
    bad.x = 1e9f;
    CHECK(s.set("minimap", "b", &bad) == R::BadNumbers);
    const uint32_t before = s.generation();
    CHECK(s.set("other", "map", &c) == R::Taken);  // the id is minimap's
    CHECK(s.set("other", "map", nullptr) == R::NotFound);
    CHECK(s.generation() == before);
    CHECK(s.view()->size() == 3u && s.view()->at(0).spec.w == 300);
    CHECK(s.set("minimap", "map", nullptr) == R::Removed);
    CHECK(s.set("minimap", "map", nullptr) == R::NotFound);
    CHECK(s.view()->size() == 2u);
}

static void test_limits() {
    using R = CanvasStore::SetResult;
    CanvasStore s;
    EmfCanvas c = spec(0, 0, 100, 100);
    for (int i = 0; i < 32; ++i) CHECK(s.set(i < 20 ? "a" : "b", ("c" + std::to_string(i)).c_str(), &c) == R::Ok);
    CHECK(s.set("a", "one_more", &c) == R::Full);
    CHECK(s.set("a", "c0", &c) == R::Replaced);  // a canvas that exists is not one more
    CHECK(s.remove_owner("a") == 20u);
    CHECK(s.view()->size() == 12u);
    CHECK(s.clear() == 12u && s.view()->empty());
}

static void test_draw() {
    using R = CanvasStore::SetResult;
    CanvasStore s;
    EmfCanvas c = spec(0, 0, 200, 200);
    CHECK(!s.draw("m", "map", nullptr, 0, nullptr));  // no such canvas
    CHECK(s.set("m", "map", &c) == R::Ok);
    std::vector<EmfCanvasCmd> cmds{circle(100, 100, 90)};
    EmfCanvasCmd nan = circle(std::nanf(""), 1, 1);
    EmfCanvasCmd unknown = circle(1, 1, 1);
    unknown.kind = 42;
    EmfCanvasCmd text{};
    text.kind = EMF_CANVAS_TEXT;
    text.a[2] = 18;  // no s: left out
    std::string label = "N";
    EmfCanvasCmd ntext = text;
    ntext.s = label.c_str();
    EmfCanvasCmd fog = world_cmd(EMF_CANVAS_FOG, 1500, 4740, 0);  // metres per unit must be > 0
    cmds.push_back(nan);
    cmds.push_back(unknown);
    cmds.push_back(text);
    cmds.push_back(ntext);
    cmds.push_back(fog);
    uint32_t kept = 0;
    CHECK(s.draw("m", "map", cmds.data(), static_cast<uint32_t>(cmds.size()), &kept));
    CHECK(kept == 2u);
    label = "changed";  // the store has its own copy
    auto v = s.view();
    CHECK(v->at(0).cmds.size() == 2u && v->at(0).cmds[1].s == "N");
    const uint32_t gen = s.generation();
    EmfCanvasCmd same[] = {circle(100, 100, 90), ntext};
    label = "N";
    CHECK(s.draw("m", "map", same, 2, &kept) && kept == 2u && s.generation() == gen);  // the same list again: nothing changed
    same[0].a[2] = 91;
    CHECK(s.draw("m", "map", same, 2, &kept) && s.generation() == gen + 1);
    std::vector<EmfCanvasCmd> many(3000, circle(1, 1, 1));
    CHECK(s.draw("m", "map", many.data(), 3000, &kept) && kept == 2048u && s.view()->at(0).cmds.size() == 2048u);
    CHECK(!s.draw("other", "map", many.data(), 1, &kept) && kept == 0u);  // not other's canvas
    CHECK(s.draw("m", "map", nullptr, 0, &kept) && s.view()->at(0).cmds.empty());  // an empty list clears the drawing
    std::string long_text(500, 'x');
    EmfCanvasCmd lt = text;
    lt.s = long_text.c_str();
    CHECK(s.draw("m", "map", &lt, 1, &kept) && s.view()->at(0).cmds[0].s.size() == 256u);
    // the cut keeps whole characters: 255 bytes, then a two-byte one that ends past the 256th
    std::string split = std::string(255, 'x') + "\xc3\xa5";
    lt.s = split.c_str();
    CHECK(s.draw("m", "map", &lt, 1, &kept) && s.view()->at(0).cmds[0].s == std::string(255, 'x'));
    split = std::string(253, 'x') + "\xe2\x82\xac" + "y";  // a three-byte one that ends at the 256th: it stays
    lt.s = split.c_str();
    CHECK(s.draw("m", "map", &lt, 1, &kept) && s.view()->at(0).cmds[0].s == split.substr(0, 256));
    // numbers a command has no use for (a C mod may leave them as they were in memory) are no change of the list
    EmfCanvasCmd dirty = circle(1, 2, 3);
    CHECK(s.draw("m", "map", &dirty, 1, &kept));
    const uint32_t clean = s.generation();
    dirty.a[7] = 42, dirty.a[9] = std::nanf("");
    CHECK(s.draw("m", "map", &dirty, 1, &kept) && s.generation() == clean);
    // a picture without a handle is left out; one with carries it
    EmfCanvasCmd img{};
    img.kind = EMF_CANVAS_IMAGE;
    img.rgba = 0xffffffffu;
    img.a[2] = img.a[3] = 32;
    img.a[6] = img.a[7] = 1;
    EmfCanvasCmd with = img;
    with.image = 3;
    const EmfCanvasCmd pics[] = {img, with};
    CHECK(s.draw("m", "map", pics, 2, &kept) && kept == 1u && s.view()->at(0).cmds[0].image == 3u);
}

static void test_heavy_commands_once() {
    CanvasStore s;
    EmfCanvas c = spec(0, 0, 200, 200);
    CHECK(s.set("m", "map", &c) == CanvasStore::SetResult::Ok);
    std::vector<EmfCanvasCmd> cmds;
    for (int i = 0; i < 5; ++i) {
        cmds.push_back(world_cmd(EMF_CANVAS_MAP, 100.0f + i, 0, 2));
        cmds.push_back(world_cmd(EMF_CANVAS_FOG, 100.0f + i, 0, 2));
        cmds.push_back(world_cmd(EMF_CANVAS_MARKERS, 100.0f + i, 0, 2));
        cmds.push_back(circle(1, 1, 1));
    }
    uint32_t kept = 0;
    CHECK(s.draw("m", "map", cmds.data(), static_cast<uint32_t>(cmds.size()), &kept) && kept == 8u);  // 5 circles + one of each
    int maps = 0;
    for (const auto& k : s.view()->at(0).cmds)
        if (k.kind == EMF_CANVAS_MAP) {
            ++maps;
            CHECK(near(k.a[0], 104));  // the last one
        }
    CHECK(maps == 1);
    CHECK(last_map(s.view()->at(0).cmds) && near(last_map(s.view()->at(0).cmds)->a[0], 104));
    // metres per unit under 0.01 is left out
    EmfCanvasCmd map = world_cmd(EMF_CANVAS_MAP, 0, 0, 0.001f);
    CHECK(!canvas_cmd_ok(map));
    map.a[2] = 0.01f;
    CHECK(canvas_cmd_ok(map));
    map.a[2] = 1001;
    CHECK(!canvas_cmd_ok(map));
    map.a[2] = 1;
    map.a[0] = 2e6f;
    CHECK(!canvas_cmd_ok(map));
    // per-kind numbers
    EmfCanvasCmd r{};
    r.kind = EMF_CANVAS_RECT_CMD;
    r.a[2] = -1;
    CHECK(!canvas_cmd_ok(r));
    r.a[2] = 5;
    CHECK(canvas_cmd_ok(r));
    r.a[0] = 5000;  // past 4096 units
    CHECK(!canvas_cmd_ok(r));
}

static void test_layout() {
    EmfCanvas c = spec(16, 32, 200, 100, EMF_CANVAS_TOP_LEFT);
    float r[4];
    canvas_layout(c, 1920, 1080, r);
    CHECK(near(r[0], 16) && near(r[1], 32) && near(r[2], 200) && near(r[3], 100));
    c.corner = EMF_CANVAS_TOP_RIGHT;
    canvas_layout(c, 1920, 1080, r);
    CHECK(near(r[0], 1920 - 16 - 200));
    c.corner = EMF_CANVAS_BOTTOM_RIGHT;
    canvas_layout(c, 3840, 2160, r);  // twice the size
    CHECK(near(r[0], 3840 - 32 - 400) && near(r[1], 2160 - 64 - 200) && near(r[2], 400));
    c.corner = EMF_CANVAS_BOTTOM_LEFT;
    canvas_layout(c, 1920, 1080, r);
    CHECK(near(r[0], 16) && near(r[1], 1080 - 32 - 100));
    // the scale is the screen's height: a wide screen has the same size and more room at the side
    c.corner = EMF_CANVAS_TOP_RIGHT;
    canvas_layout(c, 2560, 1080, r);
    CHECK(near(r[0], 2560 - 16 - 200) && near(r[2], 200));
}

static void test_world_and_fog() {
    const float rect[4] = {100, 50, 440, 440};  // a 220-unit canvas at twice the size: 2 px per unit
    float px = 0, py = 0;
    canvas_world_to(rect, 220, 1500, 4740, 2.0, 1500, 4740, &px, &py);
    CHECK(near(px, 320) && near(py, 270));
    canvas_world_to(rect, 220, 1500, 4740, 2.0, 1520, 4760, &px, &py);  // 20 m east, 20 m north
    CHECK(near(px, 340));                                              // 20 m / 2 m per unit = 10 units = 20 px
    CHECK(near(py, 250));                                              // north is up

    const float unit[4] = {0, 0, 220, 220};
    // explored east of x = 1500, unexplored west
    auto cells = fog_cells(unit, 220, 1500, 4740, 1.0, [](double x, double) { return x >= 1500 ? 1.0f : 0.0f; });
    CHECK(!cells.empty() && cells.size() <= 72u * 72u);
    bool west = false, east = false;
    for (const auto& c : cells) {
        CHECK(c.alpha >= 0.0f && c.alpha <= 1.0f);
        CHECK(c.x >= 0 && c.y >= 0 && c.x + c.w <= 220.001f && c.y + c.h <= 220.001f);  // inside the canvas
        if (c.x + c.w <= 100 && near(c.alpha, 1.0f)) west = true;
        if (c.x >= 120) east = east || c.alpha > 0;
    }
    CHECK(west && !east);  // explored cells are not drawn
    auto wide = fog_cells(unit, 220, 5000, 5000, 50.0, [](double, double) { return 0.0f; });  // 11 km across
    CHECK(!wide.empty() && wide.size() <= 73u * 73u);
    CHECK(fog_cells(unit, 220, 0, 0, 1.0, nullptr).empty());
    CHECK(fog_cells(unit, 0, 0, 0, 1.0, [](double, double) { return 0.0f; }).empty());
}

static void test_draw_order() {
    std::vector<CanvasCmd> cmds(5);
    cmds[0].kind = EMF_CANVAS_CIRCLE_CMD;  // a background
    cmds[1].kind = EMF_CANVAS_MAP;
    cmds[2].kind = EMF_CANVAS_MARKERS;
    cmds[3].kind = EMF_CANVAS_TRI;
    cmds[4].kind = EMF_CANVAS_TEXT;
    CHECK(canvas_first_drawn(cmds, true) == 2u);   // the game draws the map: the background is not drawn over it
    CHECK(canvas_first_drawn(cmds, false) == 0u);  // no map: the background shows
    std::vector<CanvasCmd> plain(2);
    plain[0].kind = EMF_CANVAS_RECT_CMD;
    CHECK(canvas_first_drawn(plain, true) == 0u && last_map(plain) == nullptr);
}

static CanvasCmd map_cmd(float x, float z, float mpu) {
    CanvasCmd m;
    m.kind = EMF_CANVAS_MAP;
    m.a[0] = x;
    m.a[1] = z;
    m.a[2] = mpu;
    return m;
}

static void test_map_plan() {
    // a 220-unit canvas 16 units from the top left, 2 m per unit, on a 1920 x 1080 UI
    EmfCanvas c = spec(16, 16, 220, 220, EMF_CANVAS_TOP_LEFT);
    MapCanvasPlan p = map_canvas_plan(c, map_cmd(1500, 4740, 2.0f), 1920, 1080);
    CHECK(p.ok);
    CHECK(near(p.clip_x, 16) && near(p.clip_y, 16) && near(p.clip_w, 220) && near(p.clip_h, 220));
    CHECK(near(p.min_x, 1500 - 220) && near(p.max_x, 1500 + 220));  // the centre at the canvas's centre, 440 m across
    CHECK(near(p.min_z, 4740 - 220) && near(p.max_z, 4740 + 220));
    // the scale is clip_w / (max_x - min_x) = 0.5 UI units per metre = 1 canvas unit per 2 m, on both axes
    CHECK(near(p.clip_w / (p.max_x - p.min_x), 0.5) && near(p.clip_h / (p.max_z - p.min_z), 0.5));
    // a bigger UI canvas (3840 x 2160 units): twice the rectangle, the same world
    MapCanvasPlan q = map_canvas_plan(c, map_cmd(1500, 4740, 2.0f), 3840, 2160);
    CHECK(near(q.clip_w, 440) && near(q.clip_x, 32) && near(q.min_x, p.min_x) && near(q.max_z, p.max_z));
    // a wide canvas: the bounds have its aspect, so kiln.map's fit of the shorter side fills it
    EmfCanvas wide = spec(0, 0, 400, 100, EMF_CANVAS_BOTTOM_RIGHT, EMF_CANVAS_RECT);
    MapCanvasPlan w = map_canvas_plan(wide, map_cmd(100, 200, 1.0f), 1920, 1080);
    CHECK(w.ok && near((w.max_x - w.min_x) / (w.max_z - w.min_z), 4.0));
    CHECK(near(w.clip_x, 1920 - 400) && near(w.clip_y, 1080 - 100));
    CHECK(near(w.clip_w / (w.max_x - w.min_x), w.clip_h / (w.max_z - w.min_z)));
    // a wide UI canvas: from the right corner the x is the width's
    EmfCanvas right = spec(10, 20, 100, 100, EMF_CANVAS_TOP_RIGHT);
    MapCanvasPlan r = map_canvas_plan(right, map_cmd(0, 0, 1.0f), 2560, 1080);
    CHECK(r.ok && near(r.clip_x, 2560 - 10 - 100) && near(r.clip_y, 20));
    // not ok: no UI canvas, a command that is not a MAP, metres per unit too small, numbers that are no numbers
    CHECK(!map_canvas_plan(c, map_cmd(0, 0, 1), 0, 1080).ok);
    CHECK(!map_canvas_plan(c, map_cmd(0, 0, 1), 1920, 0).ok);
    CHECK(!map_canvas_plan(c, map_cmd(0, 0, 1), std::nanf(""), 1080).ok);
    CHECK(!map_canvas_plan(c, map_cmd(0, 0, 1e-30f), 1920, 1080).ok);
    CHECK(!map_canvas_plan(c, map_cmd(std::nanf(""), 0, 1), 1920, 1080).ok);
    CanvasCmd not_map = map_cmd(0, 0, 1);
    not_map.kind = EMF_CANVAS_FOG;
    CHECK(!map_canvas_plan(c, not_map, 1920, 1080).ok);
    CHECK(plan_same(p, p) && !plan_same(p, q) && !plan_same(p, MapCanvasPlan{}));
}


static Canvas make(const EmfCanvas& s, const std::vector<EmfCanvasCmd>& list) {
    CanvasStore st;
    CHECK(st.set("m", "c", &s) == CanvasStore::SetResult::Ok);
    uint32_t kept = 0;
    CHECK(st.draw("m", "c", list.data(), static_cast<uint32_t>(list.size()), &kept));
    return st.view()->at(0);
}

static void test_resolve_shapes() {
    EmfCanvas s = spec(0, 0, 200, 100, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT);
    EmfCanvasCmd rect{};
    rect.kind = EMF_CANVAS_RECT_CMD;
    rect.rgba = 0x11223344u;
    rect.a[0] = 1, rect.a[1] = 2, rect.a[2] = 30, rect.a[3] = 40;
    EmfCanvasCmd rect_line = rect;
    rect_line.a[4] = 3;
    EmfCanvasCmd circ = circle(50, 60, 7);
    EmfCanvasCmd circ_line = circ;
    circ_line.a[3] = 2;
    EmfCanvasCmd line{};
    line.kind = EMF_CANVAS_LINE;
    line.rgba = 0xff0000ffu;
    line.a[0] = 1, line.a[1] = 2, line.a[2] = 3, line.a[3] = 4, line.a[4] = 0.25f;
    EmfCanvasCmd tri{};
    tri.kind = EMF_CANVAS_TRI;
    tri.a[0] = 1, tri.a[1] = 2, tri.a[2] = 3, tri.a[3] = 4, tri.a[4] = 5, tri.a[5] = 6;
    EmfCanvasCmd text{};
    text.kind = EMF_CANVAS_TEXT;
    text.rgba = 0xffffffffu;
    text.a[0] = 100, text.a[1] = 11, text.a[2] = 15;
    const char* label = "N \xc3\xa5";
    text.s = label;
    const Canvas c = make(s, {rect, rect_line, circ, circ_line, line, tri, text});
    const Resolved r = resolve_canvas(c, Sources{});
    CHECK(r.items.size() == 7u && r.after_map == 0 && !r.refresh);
    CHECK(r.items[0].kind == ItemKind::RectFill && r.items[0].rgba == 0x11223344u && r.items[0].a[2] == 30);
    CHECK(r.items[1].kind == ItemKind::RectLine && r.items[1].a[4] == 3);
    CHECK(r.items[2].kind == ItemKind::CircleFill && r.items[2].a[2] == 7);
    CHECK(r.items[3].kind == ItemKind::CircleLine && r.items[3].a[3] == 2);
    CHECK(r.items[4].kind == ItemKind::Line && r.items[4].a[4] == 0.25f && r.items[4].rgba == 0xff0000ffu);
    CHECK(r.items[5].kind == ItemKind::Tri && r.items[5].a[5] == 6);
    CHECK(r.items[6].kind == ItemKind::Text && r.items[6].text == label && r.items[6].a[2] == 15 && r.items[6].a[0] == 100);
}

static void test_resolve_map_and_images() {
    EmfCanvas s = spec(0, 0, 200, 200, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT);
    EmfCanvasCmd bg = circle(100, 100, 100);
    EmfCanvasCmd arrow{};
    arrow.kind = EMF_CANVAS_TRI;
    EmfCanvasCmd img{};
    img.kind = EMF_CANVAS_IMAGE;
    img.rgba = 0xffffff80u;
    img.image = 5;
    img.a[0] = 1, img.a[1] = 2, img.a[2] = 3, img.a[3] = 4, img.a[8] = 90;
    EmfCanvasCmd part = img;
    part.image = 6;
    part.a[4] = 0.25f, part.a[5] = 0.5f, part.a[6] = 0.75f, part.a[7] = 1;
    EmfCanvasCmd late = img;
    late.image = 7;
    const Canvas c = make(s, {bg, world_cmd(EMF_CANVAS_MAP, 1500, 4740, 2), arrow, img, part, late});
    Sources src;
    src.image = [](uint32_t i) {
        ImageRef r;
        if (i == 5) r.handle = 0x500;
        if (i == 6) r.handle = 0x600;
        if (i == 7) r.pending = true;  // still on its way
        return r;
    };
    const Resolved r = resolve_canvas(c, src);
    CHECK(r.items.size() == 4u);                  // the background, the arrow and two pictures (the late one waits)
    CHECK(r.after_map == 1u);                     // the background is under the map
    CHECK(r.refresh);                             // the late picture
    CHECK(r.items[2].kind == ItemKind::Image && r.items[2].image == 0x500 && r.items[2].a[8] == 90);
    CHECK(r.items[2].a[4] == 0 && r.items[2].a[5] == 0 && r.items[2].a[6] == 1 && r.items[2].a[7] == 1);  // the whole picture
    CHECK(r.items[3].image == 0x600 && r.items[3].a[4] == 0.25f && r.items[3].a[5] == 0.5f && r.items[3].a[6] == 0.75f && r.items[3].a[7] == 1);
    // no pictures at all: they are left out, nothing waits
    Sources none;
    const Resolved n = resolve_canvas(c, none);
    CHECK(n.items.size() == 2u && !n.refresh);
    // a list without a MAP has after_map 0 whatever the map does
    const Canvas plain = make(s, {bg, arrow});
    CHECK(resolve_canvas(plain, none).after_map == 0u);
}

static void test_resolve_fog() {
    EmfCanvas s = spec(0, 0, 220, 220, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT);
    const Canvas c = make(s, {world_cmd(EMF_CANVAS_FOG, 1500, 4740, 1.0f, 0x10203080u)});
    Sources src;
    src.fog = [](double x, double) { return x >= 1500 ? 1.0f : 0.25f; };  // explored east, a quarter west
    const Resolved r = resolve_canvas(c, src);
    CHECK(r.refresh && !r.items.empty());
    bool west = false, east = false;
    for (const Item& i : r.items) {
        CHECK(i.kind == ItemKind::RectFill);
        CHECK((i.rgba & 0xffffff00u) == 0x10203000u);  // the command's colour, only the alpha follows the fog
        const uint32_t alpha = i.rgba & 0xff;
        CHECK(alpha <= 0x80);
        if (i.a[0] <= 0.01f) {  // a row's run from the left edge: the west, a quarter explored
            west = true;
            CHECK(alpha == static_cast<uint32_t>(0x80 * 0.75f) && i.a[2] > 100 && i.a[2] < 130);
        }
        east = east || i.a[0] >= 120;  // explored: left out
        CHECK(i.a[0] >= 0 && i.a[0] + i.a[2] <= 220.01f && i.a[1] >= 0 && i.a[1] + i.a[3] <= 220.01f);
    }
    CHECK(west && !east);
    // cells of a row with the same alpha are one rectangle: a row each (at most 74 rows of 8 m cells over 220 m)
    CHECK(r.items.size() <= 74u);
    // without a fog copy: nothing is drawn, and it is asked again
    Sources none;
    const Resolved n = resolve_canvas(c, none);
    CHECK(n.items.empty() && n.refresh);
    // a circle: the cells at the corners are left out
    EmfCanvas round = s;
    round.shape = EMF_CANVAS_CIRCLE;
    const Canvas cc = make(round, {world_cmd(EMF_CANVAS_FOG, 1500, 4740, 1.0f, 0x000000ffu)});
    Sources all;
    all.fog = [](double, double) { return 0.0f; };  // all unexplored
    auto area = [](const Resolved& x) {
        double sum = 0;
        for (const Item& i : x.items) sum += double(i.a[2]) * i.a[3];
        return sum;
    };
    const Resolved square = resolve_canvas(c, all), disc = resolve_canvas(cc, all);
    CHECK(!disc.items.empty() && area(disc) < area(square) && area(disc) > 0.6 * area(square));
    CHECK(near(area(square), 220.0 * 220.0, 1.0));  // the whole canvas, in runs
    for (const Item& i : disc.items) {
        const float dy = i.a[1] + i.a[3] * 0.5f - 110;
        CHECK(std::fabs(dy) <= 110 + i.a[3]);  // a run keeps to the circle's rows
    }
    // no corner of the fog is outside the circle, at any zoom, and nothing is drawn twice (the fog is see-through)
    for (float mpu : {0.1f, 0.5f, 1.0f, 2.0f, 4.0f, 20.0f}) {
        const Canvas z = make(round, {world_cmd(EMF_CANVAS_FOG, 1503, 4741, mpu, 0x000000ffu)});
        const Resolved zr = resolve_canvas(z, all);
        double worst = 0;
        for (const Item& i : zr.items)
            for (float x : {i.a[0], i.a[0] + i.a[2]})
                for (float y : {i.a[1], i.a[1] + i.a[3]}) worst = std::max(worst, std::hypot(double(x) - 110, double(y) - 110));
        CHECK(worst <= 110.01);
        const double whole = 3.14159265 * 110 * 110;
        CHECK(area(zr) > 0.97 * whole && area(zr) <= whole + 0.5);
        CHECK(zr.items.size() < 2000u);
    }
}

static void test_resolve_markers() {
    EmfCanvas s = spec(0, 0, 220, 220, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT);
    const Canvas c = make(s, {world_cmd(EMF_CANVAS_MARKERS, 1000, 2000, 2.0f)});
    std::vector<MiniMarker> list;
    // 2 m per unit: 40 m east and 20 m north of the centre = 20 units right, 10 units up of the middle (110, 110)
    list.push_back(MiniMarker{1040, 2020, 0xff0000ffu, EMF_MARKER_DIAMOND});
    list.push_back(MiniMarker{1000, 2000, 0, EMF_MARKER_SQUARE});          // the centre, the accent colour
    list.push_back(MiniMarker{1000 - 40, 2000, 0x00ff00ffu, EMF_MARKER_CIRCLE});
    list.push_back(MiniMarker{1000 + 1000, 2000, 0x00ff00ffu, EMF_MARKER_CIRCLE});  // off the canvas
    list.push_back(MiniMarker{1000, 2000 - 1000, 0, EMF_MARKER_NONE});     // off the canvas
    int calls = 0;
    Sources src;
    src.markers = [&]() -> const std::vector<MiniMarker>& {
        ++calls;
        return list;
    };
    const Resolved r = resolve_canvas(c, src);
    CHECK(calls == 1 && r.refresh);
    // a diamond: two triangles and four edges; a square: a fill and an outline; a circle: a fill and an outline
    CHECK(r.items.size() == 6u + 2u + 2u);
    const float s7 = 7.0f * 220 / 220;  // a dot's size follows the canvas's height
    CHECK(r.items[0].kind == ItemKind::Tri && r.items[0].rgba == 0xff0000ffu);
    CHECK(near(r.items[0].a[0], 130) && near(r.items[0].a[1], 100 - s7 * 1.3f));  // the top of the diamond
    CHECK(near(r.items[0].a[2], 130 + s7) && near(r.items[0].a[3], 100));          // its right corner
    for (int i = 2; i < 6; ++i) CHECK(r.items[i].kind == ItemKind::Line && r.items[i].rgba == 0x000000b4u && r.items[i].a[4] == 1.5f);
    CHECK(r.items[6].kind == ItemKind::RectFill && r.items[6].rgba == kAccentRgba);
    CHECK(near(r.items[6].a[0], 110 - s7) && near(r.items[6].a[2], 2 * s7));
    CHECK(r.items[7].kind == ItemKind::RectLine && r.items[7].a[4] == 1.5f);
    CHECK(r.items[8].kind == ItemKind::CircleFill && r.items[8].rgba == 0x00ff00ffu && near(r.items[8].a[0], 90) && near(r.items[8].a[1], 110));
    CHECK(near(r.items[8].a[2], s7) && r.items[9].kind == ItemKind::CircleLine);
    // a circle canvas drops a dot outside the circle that a square canvas keeps
    EmfCanvas round = s;
    round.shape = EMF_CANVAS_CIRCLE;
    const Canvas cc = make(round, {world_cmd(EMF_CANVAS_MARKERS, 1000, 2000, 2.0f)});
    std::vector<MiniMarker> corner{MiniMarker{1000 + 100, 2000 + 100, 0, EMF_MARKER_CIRCLE}};  // 50 units each way: in the corner
    Sources one;
    one.markers = [&]() -> const std::vector<MiniMarker>& { return corner; };
    CHECK(resolve_canvas(c, one).items.size() == 2u);
    CHECK(resolve_canvas(cc, one).items.size() == 2u);  // 50, 50 from the centre: 70.7 is inside 110
    corner[0].x = 1000 + 200;
    corner[0].z = 2000 + 200;                            // 100, 100: 141 is outside 110, inside the square
    CHECK(resolve_canvas(c, one).items.size() == 2u);
    CHECK(resolve_canvas(cc, one).items.empty());
    // a dot that reaches over the circle is marked for the cut at it; one well inside, and any on a square canvas, is not
    for (uint8_t shape : {EMF_MARKER_NONE, EMF_MARKER_DIAMOND, EMF_MARKER_CIRCLE, EMF_MARKER_SQUARE}) {
        std::vector<MiniMarker> edge{MiniMarker{1000 + 2 * 105, 2000, 0, shape}};  // 105 units right of the middle, the circle at 110
        Sources es;
        es.markers = [&]() -> const std::vector<MiniMarker>& { return edge; };
        for (const Item& i : resolve_canvas(cc, es).items) CHECK(i.round);
        for (const Item& i : resolve_canvas(c, es).items) CHECK(!i.round);
        CHECK(resolve_canvas(cc, es).items.size() >= 2u);
        edge[0].x = 1000;
        for (const Item& i : resolve_canvas(cc, es).items) CHECK(!i.round);
    }
    // the dot's size follows the canvas's height
    EmfCanvas tall = spec(0, 0, 100, 440, EMF_CANVAS_TOP_LEFT, EMF_CANVAS_RECT);
    const Canvas ct = make(tall, {world_cmd(EMF_CANVAS_MARKERS, 0, 0, 1.0f)});
    std::vector<MiniMarker> centre{MiniMarker{0, 0, 0, EMF_MARKER_CIRCLE}};
    Sources cs;
    cs.markers = [&]() -> const std::vector<MiniMarker>& { return centre; };
    CHECK(near(resolve_canvas(ct, cs).items[0].a[2], 14));
    // no markers source: nothing, still asked again
    const Resolved none = resolve_canvas(c, Sources{});
    CHECK(none.items.empty() && none.refresh);
}

// A list is shared by the store and its views: a change of one canvas copies no other's, and a view keeps what it had.
static void test_lists_are_shared() {
    CanvasStore s;
    EmfCanvas c = spec(0, 0, 200, 200);
    CHECK(s.set("a", "big", &c) == CanvasStore::SetResult::Ok && s.set("b", "map", &c) == CanvasStore::SetResult::Ok);
    std::vector<EmfCanvasCmd> many(2048, circle(1, 1, 1));
    CHECK(s.draw("a", "big", many.data(), 2048, nullptr));
    const auto before = s.view();
    EmfCanvasCmd one = circle(5, 5, 5);
    CHECK(s.draw("b", "map", &one, 1, nullptr));
    const auto after = s.view();
    CHECK(&before->at(0).cmds[0] == &after->at(0).cmds[0]);
    CHECK(before->at(1).cmds.empty() && after->at(1).cmds.size() == 1u);
    CHECK(s.set("a", "big", nullptr) == CanvasStore::SetResult::Removed && before->at(0).cmds.size() == 2048u);
    // a canvas keeps its number through a new spec and a new list, and one set again after it went has another
    const uint32_t number = after->at(1).serial;
    c.w = 100;
    CHECK(number && s.set("b", "map", &c) == CanvasStore::SetResult::Replaced && s.view()->at(0).serial == number);
    CHECK(s.set("b", "map", nullptr) == CanvasStore::SetResult::Removed && s.set("b", "map", &c) == CanvasStore::SetResult::Ok);
    CHECK(s.view()->at(0).serial && s.view()->at(0).serial != number);
}

static void test_hidden() {
    EmfCanvas h = spec(0, 0, 220, 220);
    h.hidden = 1;
    const Canvas c = make(h, {circle(1, 1, 1), world_cmd(EMF_CANVAS_FOG, 0, 0, 1), world_cmd(EMF_CANVAS_MARKERS, 0, 0, 1)});
    int asked = 0;
    Sources src;
    src.fog = [&](double, double) { ++asked; return 0.0f; };
    static const std::vector<MiniMarker> none;
    src.markers = [&]() -> const std::vector<MiniMarker>& { ++asked; return none; };
    const Resolved r = resolve_canvas(c, src);
    CHECK(r.items.empty() && !r.refresh && asked == 0);
}

int main() {
    test_store();
    test_limits();
    test_draw();
    test_heavy_commands_once();
    test_layout();
    test_world_and_fog();
    test_draw_order();
    test_map_plan();
    test_resolve_shapes();
    test_resolve_map_and_images();
    test_resolve_fog();
    test_resolve_markers();
    test_lists_are_shared();
    test_hidden();
    std::printf("canvas_test: %d checks passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
