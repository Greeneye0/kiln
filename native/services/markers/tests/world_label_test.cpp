// SPDX-License-Identifier: MIT
#include <cstring>
#include <vector>
#include "check.h"
#include "compass.h"
#include "world_label.h"
#include "services/kiln_markers.h"

namespace {
struct PolyCall {
    float xy[8];
    uint32_t count, rgba;
    float thickness;
    int32_t closed, filled;
};
struct CircleCall {
    float x, y, r;
    uint32_t rgba;
    int32_t filled;
};
struct RectCall {
    float x0, y0, x1, y1;
    uint32_t rgba;
    int32_t filled;
};
struct LineCall {
    float x0, y0, x1, y1;
    uint32_t rgba;
    float thickness;
};
struct TextCall {
    float x, y, size;
    uint32_t rgba, flags;
    std::string text;
};

int plain, styled, polys, circles, rects, lines, images;
float filled_width;
float x_seen, y_seen, size_seen;
uint32_t style_seen, flags_seen, rgba_seen, image_tint_seen;
std::string text_seen;
std::vector<PolyCall> poly_calls;
std::vector<CircleCall> circle_calls;
std::vector<RectCall> rect_calls;
std::vector<LineCall> line_calls;
std::vector<TextCall> text_calls;

void KILN_CALL text(float x, float y, uint32_t rgba, float size, uint32_t flags, KilnStr text) {
    ++plain; x_seen = x; y_seen = y; rgba_seen = rgba; size_seen = size; flags_seen = flags;
    text_seen.assign(text.ptr, text.len);
    text_calls.push_back(TextCall{x, y, size, rgba, flags, text_seen});
}
KilnResult KILN_CALL text_styled(uint32_t style, float x, float y, const char* text, float size, uint32_t flags) {
    ++styled; style_seen = style; x_seen = x; y_seen = y; size_seen = size; flags_seen = flags; text_seen = text;
    return KILN_OK;
}
void KILN_CALL polyline(const float* xy, uint32_t count, uint32_t rgba, float thickness, int32_t closed, int32_t filled) {
    ++polys;
    PolyCall c{};
    if (xy && count == 4) std::memcpy(c.xy, xy, sizeof c.xy);
    c.count = count; c.rgba = rgba; c.thickness = thickness; c.closed = closed; c.filled = filled;
    poly_calls.push_back(c);
}
void KILN_CALL circle(float x, float y, float r, uint32_t rgba, int32_t, float, int32_t filled) {
    ++circles;
    circle_calls.push_back(CircleCall{x, y, r, rgba, filled});
}
void KILN_CALL rect(float x0, float y0, float x1, float y1, uint32_t rgba, float, float, int32_t filled) {
    ++rects;
    if (rects == 2 && filled) filled_width = x1 - x0;
    rect_calls.push_back(RectCall{x0, y0, x1, y1, rgba, filled});
}
void KILN_CALL line(float x0, float y0, float x1, float y1, uint32_t rgba, float thickness) {
    ++lines;
    line_calls.push_back(LineCall{x0, y0, x1, y1, rgba, thickness});
}
void KILN_CALL image(KilnHandle handle, float, float, float, float, float, float, float, float, uint32_t tint) {
    ++images; CHECK(handle == 42); image_tint_seen = tint;
}
void reset() {
    plain = styled = polys = circles = rects = lines = images = 0;
    filled_width = 0;
    image_tint_seen = 0;
    poly_calls.clear();
    circle_calls.clear();
    rect_calls.clear();
    line_calls.clear();
    text_calls.clear();
}
int total_draws() { return plain + styled + polys + circles + rects + lines + images; }
}

int main() {
    KilnRenderApi api{};
    api.header = {sizeof api, KILN_RENDER_VERSION};
    api.text = &text; api.text_styled = &text_styled; api.polyline = &polyline;
    kmk_test::begin();
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 1, true);
    CHECK(styled == 1 && plain == 0 && polys == 2);
    CHECK(poly_calls[0].count == 4 && poly_calls[0].thickness == 1 && poly_calls[0].closed == 1 && poly_calls[0].filled == 1);
    CHECK(poly_calls[0].xy[0] == 100 && poly_calls[0].xy[1] == 190 && poly_calls[0].xy[2] == 110 && poly_calls[0].xy[3] == 200);
    CHECK(poly_calls[0].rgba == 0x123456ffu && poly_calls[1].filled == 0 && poly_calls[1].rgba == 0x000000c0u);
    CHECK(style_seen == 1 && x_seen == 100 && y_seen == 152 && size_seen == 0);
    CHECK(flags_seen == KILN_RENDER_TEXT_CENTER_X && text_seen == "Player");
    kmk_test::end("world_label.style_and_v4");

    kmk_test::begin(); reset();
    api.header.size = offsetof(KilnRenderApi, text_styled); // v3, no tail; pointer below must not be read
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 1, true);
    CHECK(plain == 1 && styled == 0 && polys == 2);
    CHECK(x_seen == 100 && y_seen == 152 && size_seen == 28 && rgba_seen == 0x123456ff);
    CHECK(flags_seen == (KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_OUTLINE));
    kmk_test::end("world_label.v3_falls_back");

    kmk_test::begin(); reset(); api.header.size = sizeof api;
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 1, false);
    CHECK(styled == 1 && plain == 0 && polys == 0);
    kmk_test::end("world_label.no_icon");

    kmk_test::begin(); reset();
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 0, true);
    CHECK(plain == 1 && styled == 0 && polys == 2);
    CHECK(size_seen == 28 && rgba_seen == 0x123456ff && text_seen == "Player");
    kmk_test::end("world_label.none_unchanged");

    kmk_test::begin(); reset(); api.text_styled = nullptr;
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 1, false);
    CHECK(plain == 1 && styled == 0 && polys == 0);
    reset(); kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "", 1, false);
    CHECK(plain == 0 && styled == 0 && polys == 0);
    kmk_test::end("world_label.null_tail_and_empty_text");

    kmk_test::begin(); reset(); api.text_styled = &text_styled; api.circle = &circle; api.rect = &rect; api.line = &line; api.image = &image;
    kmk::draw_world_label(api, 100, 200, 2, 0x123456ff, "Player", 0, true,
                         KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, .75f, 42, 0, 125);
    CHECK(images == 1 && image_tint_seen == 0x123456ffu && polys == 0);
    CHECK(plain == 2 && text_seen == "125m");
    CHECK(rects == 3 && filled_width == 84); // 56px * scale 2 * .75
    CHECK(rect_calls[0].rgba == 0x00000096u && rect_calls[0].filled == 1);
    CHECK(rect_calls[1].rgba == 0x123456ffu && rect_calls[1].filled == 1);
    CHECK(rect_calls[2].rgba == 0x000000c0u && rect_calls[2].filled == 0);
    kmk_test::end("world_label.picture_distance_and_graphical_bar");

    // scale_alpha rounding, endpoints, RGB preservation and monotonicity
    kmk_test::begin();
    CHECK_EQ(kmk::scale_alpha(0x000000c0u, 255), 0x000000c0u);
    CHECK_EQ(kmk::scale_alpha(0x00000096u, 255), 0x00000096u);
    CHECK_EQ(kmk::scale_alpha(0xffffff60u, 255), 0xffffff60u);
    CHECK_EQ(kmk::scale_alpha(0x000000c0u, 128), 0x00000060u);
    CHECK_EQ(kmk::scale_alpha(0x00000096u, 128), 0x0000004bu);
    CHECK_EQ(kmk::scale_alpha(0xffffff60u, 128), 0xffffff30u);
    CHECK_EQ(kmk::scale_alpha(0x123456ffu, 128), 0x12345680u);
    CHECK_EQ(kmk::scale_alpha(0x000000c0u, 64), 0x00000030u);
    CHECK_EQ(kmk::scale_alpha(0x00000096u, 64), 0x00000026u);
    CHECK_EQ(kmk::scale_alpha(0xffffff60u, 64), 0xffffff18u);
    CHECK_EQ(kmk::scale_alpha(0x000000c0u, 1), 0x00000001u);
    CHECK_EQ(kmk::scale_alpha(0x00000096u, 1), 0x00000001u);
    CHECK_EQ(kmk::scale_alpha(0xffffff60u, 1), 0xffffff00u);
    CHECK_EQ(kmk::scale_alpha(0x000000c0u, 0), 0x00000000u);
    CHECK_EQ(kmk::scale_alpha(0x00000096u, 0), 0x00000000u);
    CHECK_EQ(kmk::scale_alpha(0xffffff60u, 0), 0xffffff00u);
    for (uint32_t base : {0x000000c0u, 0x00000096u, 0xffffff60u}) {
        uint32_t prev = 0;
        for (uint32_t a = 0; a <= 255; ++a) {
            const uint32_t cur = kmk::scale_alpha(base, static_cast<uint8_t>(a));
            CHECK_EQ(cur & 0xffffff00u, base & 0xffffff00u);
            CHECK((cur & 0xffu) >= prev);
            prev = cur & 0xffu;
        }
        CHECK_EQ(prev, base & 0xffu);
    }
    kmk_test::end("alpha.scale_alpha");

    // World shapes and bar at opaque (255), half (128), quarter (64), and full fade (0)
    kmk_test::begin();
    struct AlphaCase {
        uint8_t alpha;
        uint32_t outline;
        uint32_t bar_bg;
    };
    const AlphaCase cases[] = {
        {255, 0x000000c0u, 0x00000096u},
        {128, 0x00000060u, 0x0000004bu},
        {64,  0x00000030u, 0x00000026u},
    };
    for (const AlphaCase& c : cases) {
        const uint32_t rgba = 0x12345600u | c.alpha;
        // Diamond + text + distance + bar
        reset();
        kmk::draw_world_label(api, 100, 200, 1, rgba, "Boss", 0, true,
                              KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, 0.5f, 0, 0, 42);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, rgba); CHECK_EQ(poly_calls[0].filled, 1);
        CHECK_EQ(poly_calls[1].rgba, c.outline); CHECK_EQ(poly_calls[1].filled, 0);
        CHECK_EQ(plain, 2);
        CHECK_EQ(text_calls[0].rgba, rgba);
        CHECK_EQ(text_calls[1].rgba, rgba);
        CHECK_EQ(rects, 3);
        CHECK_EQ(rect_calls[0].rgba, c.bar_bg); CHECK_EQ(rect_calls[0].filled, 1);
        CHECK_EQ(rect_calls[1].rgba, rgba);     CHECK_EQ(rect_calls[1].filled, 1);
        CHECK_EQ(rect_calls[2].rgba, c.outline); CHECK_EQ(rect_calls[2].filled, 0);

        // Circle glyph
        reset();
        kmk::draw_world_label(api, 100, 200, 1, rgba, "", 0, true, KILN_MARKER_APPEAR_SHAPE, 0, 0, 1, 0);
        CHECK_EQ(circles, 2);
        CHECK_EQ(circle_calls[0].rgba, rgba); CHECK_EQ(circle_calls[0].filled, 1);
        CHECK_EQ(circle_calls[1].rgba, c.outline); CHECK_EQ(circle_calls[1].filled, 0);

        // Rect (square) glyph
        reset();
        kmk::draw_world_label(api, 100, 200, 1, rgba, "", 0, true, KILN_MARKER_APPEAR_SHAPE, 0, 0, 2, 0);
        CHECK_EQ(rects, 2);
        CHECK_EQ(rect_calls[0].rgba, rgba); CHECK_EQ(rect_calls[0].filled, 1);
        CHECK_EQ(rect_calls[1].rgba, c.outline); CHECK_EQ(rect_calls[1].filled, 0);
    }
    kmk_test::end("world_label.alpha_scaling_shapes_and_bar");

    // Full fade (alpha == 0): zero ghost outlines, bar backgrounds, images, or plain text
    kmk_test::begin();
    const uint32_t faded = 0x12345600u;
    CHECK(!kmk::world_label_has_draw(faded, "Boss", 0, true));
    // Diamond + text + distance + bar
    reset();
    kmk::draw_world_label(api, 100, 200, 1, faded, "Boss", 0, true,
                          KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, 0.75f, 0, 0, 42);
    CHECK_EQ(total_draws(), 0);
    // Circle + zero-fill bar
    reset();
    kmk::draw_world_label(api, 100, 200, 1, faded, "Circle", 0, true,
                          KILN_MARKER_APPEAR_SHAPE | KILN_MARKER_APPEAR_BAR, 0.0f, 0, 1, 10);
    CHECK_EQ(total_draws(), 0);
    // Square + full bar
    reset();
    kmk::draw_world_label(api, 100, 200, 1, faded, "Square", 0, true,
                          KILN_MARKER_APPEAR_SHAPE | KILN_MARKER_APPEAR_BAR, 1.0f, 0, 2, 10);
    CHECK_EQ(total_draws(), 0);
    // Image + text + distance + bar
    reset();
    kmk::draw_world_label(api, 100, 200, 1, faded, "Icon", 0, true,
                          KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, 0.5f, 42, 0, 10);
    CHECK_EQ(total_draws(), 0);
    kmk_test::end("world_label.alpha_zero_skips_all_rgba_draws");

    // Styled text uses the game text style's own colour (independent of rgba), while icons/bars still respect alpha == 0
    kmk_test::begin();
    CHECK(kmk::world_label_has_draw(faded, "Player", 1, true));
    CHECK(!kmk::world_label_has_draw(faded, "", 1, true));
    CHECK(!kmk::world_label_has_draw(faded, "Player", 1, false));
    reset();
    kmk::draw_world_label(api, 100, 200, 2, faded, "Player", 1, true,
                          KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, 0.5f, 0, 0, 50);
    CHECK_EQ(styled, 1);
    CHECK_EQ(plain, 0);
    CHECK_EQ(polys, 0);
    CHECK_EQ(rects, 0);
    CHECK_EQ(circles, 0);
    CHECK_EQ(images, 0);
    // v3 fallback without text_styled falls back to rgba plain text -> skipped at alpha == 0
    reset();
    api.header.size = offsetof(KilnRenderApi, text_styled);
    kmk::draw_world_label(api, 100, 200, 2, faded, "Player", 1, true,
                          KILN_MARKER_APPEAR_DISTANCE | KILN_MARKER_APPEAR_BAR, 0.5f, 0, 0, 50);
    CHECK_EQ(total_draws(), 0);
    api.header.size = sizeof api;
    kmk_test::end("world_label.styled_text_preserved_when_rgba_alpha_zero");

    // Compass diamond, entry and strip alpha fade (kiln#330)
    kmk_test::begin();
    const kmk::Strip st = kmk::strip_of(1920, 1.0f);
    // Opaque (255): exact legacy strip (0xffffff60), diamond outline (0x000000c0), text (rgba)
    reset();
    {
        const kmk::CompassItem items[] = {{960.0f, 0xff8040ffu, "Camp", 42.0}};
        kmk::draw_compass_strip(api, st, items, 1);
        CHECK_EQ(lines, 1);
        CHECK_EQ(line_calls[0].rgba, 0xffffff60u);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, 0xff8040ffu); CHECK_EQ(poly_calls[0].filled, 1);
        CHECK_EQ(poly_calls[1].rgba, 0x000000c0u); CHECK_EQ(poly_calls[1].filled, 0);
        CHECK_EQ(plain, 1);
        CHECK_EQ(text_calls[0].rgba, 0xff8040ffu);
        CHECK_EQ(text_calls[0].flags, KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_OUTLINE);
        CHECK(text_calls[0].text == "Camp 42m");
    }
    // Half alpha (128): strip 0xffffff30, diamond outline 0x00000060
    reset();
    {
        const kmk::CompassItem items[] = {{960.0f, 0xff804080u, "Camp", 42.0}};
        kmk::draw_compass_strip(api, st, items, 1);
        CHECK_EQ(lines, 1);
        CHECK_EQ(line_calls[0].rgba, 0xffffff30u);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, 0xff804080u);
        CHECK_EQ(poly_calls[1].rgba, 0x00000060u);
        CHECK_EQ(plain, 1);
        CHECK_EQ(text_calls[0].rgba, 0xff804080u);
    }
    // Quarter alpha (64): strip 0xffffff18, diamond outline 0x00000030
    reset();
    {
        const kmk::CompassItem items[] = {{960.0f, 0xff804040u, "Camp", 42.0}};
        kmk::draw_compass_strip(api, st, items, 1);
        CHECK_EQ(lines, 1);
        CHECK_EQ(line_calls[0].rgba, 0xffffff18u);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, 0xff804040u);
        CHECK_EQ(poly_calls[1].rgba, 0x00000030u);
        CHECK_EQ(plain, 1);
        CHECK_EQ(text_calls[0].rgba, 0xff804040u);
    }
    // Full fade (alpha == 0): zero draws — no diamond outline, no text, no bare compass strip line
    reset();
    kmk::draw_compass_diamond(api, 960.0f, st.y, 8.0f, 0xff804000u);
    kmk::draw_compass_entry(api, st, 960.0f, 0xff804000u, "Camp", 42.0);
    {
        const kmk::CompassItem items[] = {
            {900.0f, 0xff804000u, "A", 10.0},
            {1020.0f, 0x11223300u, "B", 20.0},
        };
        kmk::draw_compass_strip(api, st, items, 2);
    }
    CHECK_EQ(total_draws(), 0);
    // Mixed markers: alpha 0 skipped, visible marker drives strip alpha and its own outline
    reset();
    {
        const kmk::CompassItem items[] = {
            {900.0f, 0xff804000u, "Hidden", 10.0},
            {960.0f, 0x11223380u, "Half", 20.0},
        };
        kmk::draw_compass_strip(api, st, items, 2);
        CHECK_EQ(lines, 1);
        CHECK_EQ(line_calls[0].rgba, 0xffffff30u);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, 0x11223380u);
        CHECK_EQ(poly_calls[1].rgba, 0x00000060u);
        CHECK_EQ(plain, 1);
        CHECK(text_calls[0].text == "Half 20m");
    }
    // Mixed partial + opaque: strip stays full 0xffffff60, each marker keeps its own outline alpha
    reset();
    {
        const kmk::CompassItem items[] = {
            {900.0f, 0x11223340u, "Dim", 15.0},
            {960.0f, 0x445566ffu, "Full", 30.0},
        };
        kmk::draw_compass_strip(api, st, items, 2);
        CHECK_EQ(lines, 1);
        CHECK_EQ(line_calls[0].rgba, 0xffffff60u);
        CHECK_EQ(polys, 4);
        CHECK_EQ(poly_calls[0].rgba, 0x11223340u);
        CHECK_EQ(poly_calls[1].rgba, 0x00000030u);
        CHECK_EQ(poly_calls[2].rgba, 0x445566ffu);
        CHECK_EQ(poly_calls[3].rgba, 0x000000c0u);
        CHECK_EQ(plain, 2);
    }
    // Ultra-low alpha (1): strip rounds to 0 and is skipped cleanly; diamond outline is 1; null-data empty text is safe
    reset();
    {
        const kmk::CompassItem items[] = {{960.0f, 0xff804001u, std::string_view{}, 12.0}};
        kmk::draw_compass_strip(api, st, items, 1);
        CHECK_EQ(lines, 0);
        CHECK_EQ(polys, 2);
        CHECK_EQ(poly_calls[0].rgba, 0xff804001u);
        CHECK_EQ(poly_calls[1].rgba, 0x00000001u);
        CHECK_EQ(plain, 1);
        CHECK(text_calls[0].text == " 12m");
    }
    kmk_test::end("compass.alpha_fade_and_strip");

    return kmk_test::finish("world_label_test");
}
