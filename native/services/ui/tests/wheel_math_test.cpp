// SPDX-License-Identifier: MIT
// Host test of the radial wheel's geometry, hit test, labels and open / select / cancel rules (wheel_math.h): no game, no
// GPU, no Wine. Run: run.sh
#include <cmath>
#include <cstdio>
#include <functional>
#include <string>
#include <vector>

#include "../wheel_math.h"

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        ++g_checks;                                                          \
        if (!(cond)) {                                                       \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
            ++g_fail;                                                        \
        }                                                                    \
    } while (0)
static bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

using namespace kwheel;

// the offset of the point at `deg` degrees clockwise from the top, `r` pixels out
static void at(float deg, float r, float* dx, float* dy) { polar(deg * kPi / 180.0f, r, dx, dy); }
static int sector_at(float deg, float r, int n, float dead = 40) {
    float dx, dy;
    at(deg, r, &dx, &dy);
    return hit_sector(dx, dy, dead, n);
}

static void test_pages() {
    CHECK(page_count(0) == 0 && page_count(-3) == 0 && page_count(1) == 1 && page_count(8) == 1 && page_count(9) == 2 &&
          page_count(64) == 8 && page_count(65) == 9 && page_count(INT32_MAX) == 268435456);
    CHECK(page_size(20, 0) == 8 && page_size(20, 1) == 8 && page_size(20, 2) == 4 && page_size(20, 3) == 0 && page_size(20, -1) == 0);
    CHECK(page_size(1, 0) == 1 && page_size(0, 0) == 0 && page_size(64, 7) == 8);
    CHECK(turn_page(0, 3, 1) == 1 && turn_page(2, 3, 1) == 0 && turn_page(0, 3, -1) == 2 && turn_page(1, 1, 1) == 0 &&
          turn_page(0, 0, -1) == 0 && turn_page(1, 3, -7) == 0);
}

static void test_rings() {
    Rings r = rings(1920, 1080, 1.0f);
    CHECK(near(r.outer, 280.0f) && near(r.inner, 280.0f * 0.32f));  // 30% of 1080 = 324, capped at 280
    r = rings(800, 600, 1.0f);  // 30% of 600 = 180
    CHECK(near(r.outer, 180.0f));
    r = rings(1024, 480, 1.0f);  // 144 is under the 150 floor, and 46% of 480 = 220.8 does not cap it
    CHECK(near(r.outer, 150.0f));
    r = rings(300, 300, 1.0f);   // a tiny window: the 46% cap beats the floor
    CHECK(near(r.outer, 138.0f));
    r = rings(3840, 2160, 2.0f);  // 30% of 2160 = 648, capped at 280 * 2
    CHECK(near(r.outer, 560.0f));
    r = rings(0, 0, 1.0f);  // nothing sensible: a usable ring anyway
    CHECK(r.outer > 0 && std::isfinite(r.outer) && r.inner > 0 && r.inner < r.outer);
    r = rings(1920, 1080, NAN);
    CHECK(std::isfinite(r.outer) && r.outer > 0);
}

static void test_angles() {
    CHECK(near(clock_angle(0, -1), 0) && near(clock_angle(1, 0), kPi / 2) && near(clock_angle(0, 1), kPi) &&
          near(clock_angle(-1, 0), kPi * 1.5f));
    CHECK(near(sector_span(8), kPi / 4) && near(sector_span(1), 2 * kPi) && near(sector_span(4), kPi / 2));
    CHECK(near(sector_center(0, 8), 0) && near(sector_center(2, 8), kPi / 2) && near(sector_center(3, 3), 2 * kPi));
    float dx, dy;
    polar(0, 100, &dx, &dy);
    CHECK(near(dx, 0) && near(dy, -100));
    polar(kPi / 2, 100, &dx, &dy);
    CHECK(near(dx, 100) && near(dy, 0, 1e-3f));
}

static void test_hit() {
    // eight sectors: 0 at the top, clockwise, each 45 degrees wide centred on its own angle
    for (int s = 0; s < 8; ++s) CHECK(sector_at(45.0f * s, 150, 8) == s);
    CHECK(sector_at(22.0f, 150, 8) == 0 && sector_at(23.0f, 150, 8) == 1);
    CHECK(sector_at(-22.0f, 150, 8) == 0 && sector_at(-23.0f, 150, 8) == 7);
    CHECK(sector_at(359.0f, 150, 8) == 0 && sector_at(337.0f, 150, 8) == 7 && sector_at(338.0f, 150, 8) == 0);
    // the centre hole is nothing, anywhere in it, and so is the edge of it inwards; outside it, any distance counts
    CHECK(sector_at(90, 0.0f, 8) == -1 && sector_at(90, 39.0f, 8) == -1 && sector_at(90, 41.0f, 8) == 2);
    CHECK(sector_at(90, 5000.0f, 8) == 2);
    // three sectors: 120 degrees each, the first centred on the top
    CHECK(sector_at(0, 150, 3) == 0 && sector_at(59, 150, 3) == 0 && sector_at(61, 150, 3) == 1);
    CHECK(sector_at(100, 150, 3) == 1 && sector_at(130, 150, 3) == 1 && sector_at(181, 150, 3) == 2 && sector_at(299, 150, 3) == 2 &&
          sector_at(301, 150, 3) == 0);
    // one sector is everything outside the hole; two split left and right of the vertical (first one on top)
    CHECK(sector_at(0, 150, 1) == 0 && sector_at(180, 150, 1) == 0 && sector_at(271, 150, 1) == 0);
    CHECK(sector_at(10, 150, 2) == 0 && sector_at(350, 150, 2) == 0 && sector_at(170, 150, 2) == 1 && sector_at(190, 150, 2) == 1);
    // the edge cases the game can produce
    CHECK(hit_sector(100, 0, 40, 0) == -1 && hit_sector(100, 0, 40, -2) == -1);
    CHECK(hit_sector(NAN, 0, 40, 8) == -1 && hit_sector(0, INFINITY, 40, 8) == -1);
    CHECK(hit_sector(0, -1e30f, 40, 8) == 0);
    for (int n = 1; n <= 8; ++n)  // every sector is reachable and nothing falls outside 0..n-1, at every angle
        for (int d = 0; d < 360; ++d) {
            const int s = sector_at(static_cast<float>(d), 200, n);
            CHECK(s >= 0 && s < n);
        }
    for (int n = 1; n <= 8; ++n)  // the centre of each sector hits that sector
        for (int s = 0; s < n; ++s) CHECK(sector_at(360.0f * s / n, 200, n) == s);
}

static void test_labels() {
    std::string_view name, details;
    split_label("Wolf (level 3)", &name, &details);
    CHECK(name == "Wolf" && details == "level 3");
    split_label("Wolf", &name, &details);
    CHECK(name == "Wolf" && details.empty());
    split_label("Potion (small) (x3)", &name, &details);
    CHECK(name == "Potion (small)" && details == "x3");
    split_label("Sword (+(1))", &name, &details);
    CHECK(name == "Sword" && details == "+(1)");
    split_label("Smile :)", &name, &details);  // a ')' that closes nothing
    CHECK(name == "Smile :)" && details.empty());
    split_label("(only details)", &name, &details);  // no name before it
    CHECK(name == "(only details)" && details.empty());
    split_label("Name(no space)", &name, &details);
    CHECK(name == "Name(no space)" && details.empty());
    split_label("Name ()", &name, &details);
    CHECK(name == "Name" && details.empty());
    split_label("", &name, &details);
    CHECK(name.empty() && details.empty());
    split_label("A  (two spaces)", &name, &details);
    CHECK(name == "A" && details == "two spaces");
    split_label("Bad (unclosed", &name, &details);
    CHECK(name == "Bad (unclosed" && details.empty());

    CHECK(clean_text("a\nb\tc", 64) == "a b c");
    CHECK(clean_text("abcdef", 3) == "abc");
    CHECK(clean_text("h\xC3\xA9llo", 2) == "h");          // would cut the two-byte e-acute: dropped whole
    CHECK(clean_text("h\xC3\xA9llo", 3) == "h\xC3\xA9");
    CHECK(clean_text("", 5).empty());

    // ellipsize with a fixed 10 px per byte
    auto m = [](std::string_view s) { return 10.0f * static_cast<float>(s.size()); };
    CHECK(ellipsize("short", 100, m) == "short");
    CHECK(ellipsize("abcdefghij", 100, m) == "abcdefghij");
    CHECK(ellipsize("abcdefghijk", 100, m) == "abcdefg...");
    CHECK(ellipsize("abcdefghijk", 30, m) == "...");
    CHECK(ellipsize("abcdefghijk", 20, m).empty());
    const std::string utf = ellipsize("\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9\xC3\xA9", 70, m);  // six e-acutes (12 bytes)
    CHECK(utf == "\xC3\xA9\xC3\xA9..." || utf == "\xC3\xA9\xC3\xA9\xC3\xA9..." || utf == "\xC3\xA9...");
    CHECK(utf.size() <= 7 && utf.substr(utf.size() - 3) == "...");
    CHECK(!utf8_continuation(utf[0]));
    // valid UTF-8 whatever the width
    for (int w = 0; w <= 130; w += 10) {
        const std::string e = ellipsize("\xE2\x82\xAC""uro \xE2\x82\xAC""uro \xF0\x9F\x92\xA7""x", static_cast<float>(w), m);
        for (size_t i = 0; i < e.size(); ++i)
            if (utf8_continuation(e[i])) CHECK(i > 0);
        CHECK(e.empty() || m(e) <= static_cast<float>(w));
    }
}

static void test_hold_keys() {
    CHECK(valid_hold_key(0) && valid_hold_key(0x10) && valid_hold_key(0x11) && valid_hold_key(0x12) && valid_hold_key('Q') &&
          valid_hold_key(0x20) && valid_hold_key(0xFF));
    CHECK(!valid_hold_key(1) && !valid_hold_key(2) && !valid_hold_key(4) && !valid_hold_key(5) && !valid_hold_key(6));
    CHECK(!valid_hold_key(0xA0) && !valid_hold_key(0xA5) && valid_hold_key(0xA6) && valid_hold_key(7) && !valid_hold_key(0x100));
}

static Inputs ptr(float deg, float r) {
    Inputs in;
    at(deg, r, &in.dx, &in.dy);
    return in;
}

static void test_model_click() {
    // no hold key: a left click on a highlighted entry picks, anything else leaves it open
    Model m(5, false, 1000, 40);
    Step st = m.step(ptr(0, 150));
    CHECK(st.kind == Step::None && st.highlight == 0 && st.page == 0);
    Inputs in = ptr(2 * 72.0f, 150);  // five sectors: 72 degrees each
    st = m.step(in);
    CHECK(st.kind == Step::None && st.highlight == 2);
    in.left_click = true;
    st = m.step(in);
    CHECK(st.kind == Step::Pick && st.choice == 2);
    Inputs centre = ptr(0, 10);
    centre.left_click = true;  // a click in the centre: nothing
    st = m.step(centre);
    CHECK(st.kind == Step::None && st.highlight == -1 && m.highlight() == -1);
    Inputs rel = ptr(0, 150);
    rel.hold_released = true;  // no hold key: a release means nothing
    rel.release_ms = 5000;
    st = m.step(rel);
    CHECK(st.kind == Step::None);
}

static void test_model_cancel() {
    Model m(5, false, 0, 40);
    Inputs in = ptr(0, 150);
    in.left_click = true;
    in.right_click = true;  // cancel wins over a click in the same step
    Step st = m.step(in);
    CHECK(st.kind == Step::Cancel && st.choice == -1);
    Model e(5, true, 0, 40);
    Inputs esc = ptr(0, 150);
    esc.escape = true;
    esc.hold_released = true;
    esc.release_ms = 1000;
    CHECK(e.step(esc).kind == Step::Cancel);
}

static void test_model_hold() {
    // hold key: the release picks what is highlighted ...
    {
        Model m(8, true, 1000, 40);
        Inputs in = ptr(135, 150);
        in.hold_released = true;
        in.release_ms = 1100;  // even a flick (100 ms) picks when something is highlighted
        Step st = m.step(in);
        CHECK(st.kind == Step::Pick && st.choice == 3);
    }
    // ... cancels in the centre after a hold ...
    {
        Model m(8, true, 1000, 40);
        Inputs in = ptr(0, 10);
        in.hold_released = true;
        in.release_ms = 1000 + kTapMs;  // exactly 300 ms is a hold, not a tap
        CHECK(m.step(in).kind == Step::Cancel);
    }
    // ... and a tap (released within 300 ms, nothing highlighted) leaves it open in click mode
    {
        Model m(8, true, 1000, 40);
        Inputs in = ptr(0, 10);
        in.hold_released = true;
        in.release_ms = 1000 + kTapMs - 1;
        Step st = m.step(in);
        CHECK(st.kind == Step::None && !m.hold_mode());
        Inputs again = ptr(0, 10);  // a second release event does nothing now
        again.hold_released = true;
        again.release_ms = 5000;
        CHECK(m.step(again).kind == Step::None);
        Inputs click = ptr(90, 150);
        click.left_click = true;
        st = m.step(click);
        CHECK(st.kind == Step::Pick && st.choice == 2);
    }
    // a click picks in hold mode too
    {
        Model m(8, true, 1000, 40);
        Inputs in = ptr(180, 150);
        in.left_click = true;
        Step st = m.step(in);
        CHECK(st.kind == Step::Pick && st.choice == 4);
    }
    // a release time before the wheel opened (clock skew) is not a tap
    {
        Model m(8, true, 1000, 40);
        Inputs in = ptr(0, 10);
        in.hold_released = true;
        in.release_ms = 900;
        CHECK(m.step(in).kind == Step::Cancel);
    }
}

// The hold key's down that reaches the wheel after it opened (HoldStart): Model and TreeModel alike.
template <class M>
static void hold_start_cases(const std::function<M()>& open) {
    auto down = [](uint64_t ms, bool repeat) {
        Inputs in = ptr(0, 10);
        in.hold_pressed = true;
        in.hold_repeat = repeat;
        in.press_ms = ms;
        return in;
    };
    auto up = [](float deg, float dist, uint64_t ms) {
        Inputs in = ptr(deg, dist);
        in.hold_released = true;
        in.release_ms = ms;
        return in;
    };
    // a new press just after the opening turns hold mode on: a late release in the middle then cancels
    {
        M m = open();
        CHECK(!m.hold_mode());
        CHECK(m.step(down(1000 + kTapMs - 1, false)).kind == Step::None && m.hold_mode());
        CHECK(m.step(up(0, 10, 2000)).kind == Step::Cancel);
    }
    // ... and a release over an entry picks it
    {
        M m = open();
        m.step(down(1050, false));
        const Step st = m.step(up(135, 150, 2000));
        CHECK(st.kind == Step::Pick && st.choice == 3);
    }
    // a new press 300 ms or more after the opening does not: the wheel was opened for clicking
    {
        M m = open();
        CHECK(m.step(down(1000 + kTapMs, false)).kind == Step::None && !m.hold_mode());
        CHECK(m.step(down(1000 + kTapMs + 500, true)).kind == Step::None && !m.hold_mode());  // nor do its repeats
        CHECK(m.step(up(0, 10, 3000)).kind == Step::None);  // the release means nothing
        Inputs click = ptr(90, 150);
        click.left_click = true;
        const Step st = m.step(click);
        CHECK(st.kind == Step::Pick && st.choice == 2);
    }
    // a repeat counts however late: the key was down before
    {
        M m = open();
        CHECK(m.step(down(9000, true)).kind == Step::None && m.hold_mode());
        CHECK(m.step(up(0, 10, 9500)).kind == Step::Cancel);
    }
    // after a release nothing turns it on again: a tap leaves the wheel open for a click
    {
        M m = open();
        CHECK(m.step(up(0, 10, 1050)).kind == Step::None && !m.hold_mode());
        CHECK(m.step(down(1100, false)).kind == Step::None && !m.hold_mode());
        CHECK(m.step(down(1200, true)).kind == Step::None && !m.hold_mode());
        CHECK(m.step(up(135, 150, 1300)).kind == Step::None);
    }
    // the down and the release before the same frame: the down goes first, so a quick one is a tap (open, click mode)
    // and one over an entry picks
    {
        M m = open();
        Inputs both = down(1050, false);
        both.hold_released = true;
        both.release_ms = 1100;
        CHECK(m.step(both).kind == Step::None && !m.hold_mode());
        CHECK(m.step(down(1150, false)).kind == Step::None && !m.hold_mode());  // released since: stays a click wheel
        M m2 = open();
        Inputs over = down(1050, false);
        over.dx = ptr(135, 150).dx, over.dy = ptr(135, 150).dy;
        over.hold_released = true;
        over.release_ms = 1100;
        const Step st = m2.step(over);
        CHECK(st.kind == Step::Pick && st.choice == 3);
    }
    // a wheel that opened with the key held is not changed by its repeats, and a tap still ends hold mode for good
    {
        M m = open();
        m.set_hold(true);
        CHECK(m.step(down(1100, true)).kind == Step::None && m.hold_mode());
        CHECK(m.step(up(0, 10, 1200)).kind == Step::None && !m.hold_mode());
        CHECK(m.step(down(1250, false)).kind == Step::None && !m.hold_mode());
    }
}

static void test_hold_start() {
    hold_start_cases<Model>([] { return Model(8, false, 1000, 40); });
    hold_start_cases<TreeModel>([] {
        RingSet rs;
        rs.r[0] = 40, rs.r[1] = rs.r[2] = rs.r[3] = 200;
        return TreeModel(flat_tree(8), false, 1000, rs);
    });
}

static void test_model_pages() {
    Model m(20, false, 0, 40);  // pages of 8, 8, 4
    CHECK(m.pages() == 3 && m.page_items() == 8);
    Inputs in = ptr(0, 150);
    Step st = m.step(in);
    CHECK(st.highlight == 0 && st.page == 0);
    in.turn = 1;
    st = m.step(in);
    CHECK(st.page == 1 && st.highlight == 8);
    in.turn = 5;  // only ever one page per step
    st = m.step(in);
    CHECK(st.page == 2 && m.page_items() == 4 && st.highlight == 16);
    in.turn = 1;
    st = m.step(in);
    CHECK(st.page == 0 && st.highlight == 0);  // wraps round
    in.turn = -1;
    st = m.step(in);
    CHECK(st.page == 2);
    // on the short last page the four entries are 90 degrees apart
    in.turn = 0;
    Inputs b = ptr(180, 150);
    b.left_click = true;
    st = m.step(b);
    CHECK(st.kind == Step::Pick && st.choice == 18);
    Inputs c = ptr(270, 150);
    c.left_click = true;
    st = m.step(c);
    CHECK(st.kind == Step::Pick && st.choice == 19);
    // a page turn and a click in one step picks from the new page
    Model p(20, false, 0, 40);
    Inputs both = ptr(0, 150);
    both.turn = 1;
    both.left_click = true;
    st = p.step(both);
    CHECK(st.kind == Step::Pick && st.choice == 8);
    // one entry: one page, turning does nothing, the whole ring is it
    Model one(1, false, 0, 40);
    Inputs o = ptr(200, 150);
    o.turn = 1;
    o.left_click = true;
    st = one.step(o);
    CHECK(st.kind == Step::Pick && st.choice == 0 && st.page == 0);
    // a full 64 entries: eight pages of eight
    Model full(64, false, 0, 40);
    CHECK(full.pages() == 8 && full.entry_of(7) == 7);
    Inputs f = ptr(0, 150);
    f.turn = -1;
    st = full.step(f);
    CHECK(st.page == 7 && st.highlight == 56);
}

// ---- sub-entries (TreeModel) ----
// Pets(0){Wolf(3){Call(7),Dismiss(8)},Bear(4),Fox(5)}, Tools(1){Axe(6)}, Orders(2)
static Tree sample_tree() {
    const int32_t parents[] = {-1, -1, -1, 0, 0, 0, 1, 3, 3};
    Tree t;
    CHECK(build_tree(parents, 9, &t) == TreeError::None);
    return t;
}
static Inputs tptr(float deg, float r) {
    Inputs in;
    at(deg, r, &in.dx, &in.dy);
    return in;
}

static void test_tree_build() {
    Tree t = sample_tree();
    CHECK(t.rings == 3 && t.roots.size() == 3 && t.kids[0].size() == 3 && t.kids[3].size() == 2 && t.kids[2].empty());
    CHECK(t.has_kids(0) && t.has_kids(3) && !t.has_kids(4) && !t.has_kids(-1) && !t.has_kids(99));
    CHECK(t.level[0] == 0 && t.level[3] == 1 && t.level[7] == 2);
    // shown as one ring (the player's switch off): the entries without sub-entries in the rings' order, each with the
    // nearest label above it (its slice) and all of them (the text under the wheel)
    CHECK(leaves_in_order(t) == (std::vector<int32_t>{7, 8, 4, 5, 6, 2}));
    const std::vector<std::string> labels = {"Pets", "", "Orders", "Wolf", "Bear", "Fox", "Axe", "Call", "Dismiss"};
    CHECK(flat_group(t, labels, 7).nearest == "Wolf" && flat_group(t, labels, 7).all == "Pets: Wolf");
    CHECK(flat_group(t, labels, 4).nearest == "Pets" && flat_group(t, labels, 4).all == "Pets");
    CHECK(flat_group(t, labels, 6).all.empty() && flat_group(t, labels, 2).nearest.empty());  // an empty label above, none above
    const std::vector<std::string> unnamed = {"Pets", "", "Orders", "", "Bear", "Fox", "Axe", "Call", ""};
    CHECK(flat_group(t, unnamed, 7).nearest == "Pets" && flat_group(t, unnamed, 7).all == "Pets");  // the nearest with a text
    CHECK(with_group("Wolf (out)", "Dismiss") == "Wolf (out): Dismiss" && with_group("", "Axe") == "Axe");
    CHECK(with_group("Pets", "") == "Pets" && with_group("", "").empty());
    // in a slice the group gives way first, then goes; the entry's own name is cut last (one pixel a byte here)
    auto px = [](std::string_view v) { return static_cast<float>(v.size()); };
    CHECK(fit_with_group("Wolf", "Dismiss", 13, px) == "Wolf: Dismiss" && fit_with_group("", "Dismiss", 7, px) == "Dismiss");
    CHECK(fit_with_group("Beasts of the forest", "Dismiss", 18, px) == "Beasts...: Dismiss");
    CHECK(fit_with_group("Beasts of the forest", "Dismiss", 12, px) == "Dismiss");
    CHECK(fit_with_group("Beasts of the forest", "Dismiss", 6, px) == "Dis...");
    CHECK(fit_with_group("Beasts of the forest", "", 9, px) == "Beasts..." && fit_with_group("Pets", "Dismiss", 0, px).empty());
    CHECK(fit_with_group("\xE9\xAD\x94\xE6\xB3\x95\xE4\xBD\xBF", "\xE7\x8B\xBC", 12, px) == "\xE9\xAD\x94...: \xE7\x8B\xBC");  // whole characters
    CHECK(leaves_in_order(flat_tree(3)) == (std::vector<int32_t>{0, 1, 2}) && leaves_in_order(Tree{}).empty());
    int bad = -1;
    const int32_t self[] = {-1, 1};  // an entry that is its own parent
    CHECK(build_tree(self, 2, &t, &bad) == TreeError::BadParent && bad == 1);
    const int32_t later[] = {1, -1};  // a parent after its child
    CHECK(build_tree(later, 2, &t, &bad) == TreeError::BadParent && bad == 0);
    const int32_t low[] = {-2};
    CHECK(build_tree(low, 1, &t, &bad) == TreeError::BadParent && bad == 0);
    const int32_t deep[] = {-1, 0, 1, 2};  // a fourth ring
    CHECK(build_tree(deep, 4, &t, &bad) == TreeError::TooDeep && bad == 3);
    CHECK(build_tree(deep, 0, &t) == TreeError::Empty && build_tree(nullptr, 3, &t) == TreeError::Empty);
    t = flat_tree(20);
    CHECK(t.rings == 1 && t.roots.size() == 20 && t.count() == 20);
}

static void test_ring_set() {
    RingSet one = ring_set(1920, 1080, 1.0f, 1);
    Rings r = rings(1920, 1080, 1.0f);
    CHECK(one.count == 1 && near(one.r[0], r.inner) && near(one.r[1], r.outer));
    RingSet three = ring_set(1920, 1080, 1.0f, 3);  // 42% of 1080 = 453.6 for 2.1 first rings
    CHECK(three.count == 3 && near(three.r[3], 453.6f, 0.01f) && near(three.r[1], 453.6f / 2.1f, 0.01f));
    CHECK(three.r[0] < three.r[1] && three.r[1] < three.r[2] && three.r[2] < three.r[3]);
    RingSet deck = ring_set(1280, 800, 1.0f, 3);  // a Steam Deck: everything inside the screen
    CHECK(deck.r[3] <= 800.0f * 0.42f + 0.01f && deck.r[1] > 100.0f);
    RingSet big = ring_set(3840, 2160, 2.0f, 2);  // 560 * 1.55 = 868 fits under 907
    CHECK(near(big.r[1], 560.0f) && near(big.r[2], 868.0f));
    CHECK(ring_set(1920, 1080, 1.0f, 9).count == 3 && ring_set(1920, 1080, 1.0f, 0).count == 1);
    CHECK(near(ring_span(0, 4), kPi / 2) && near(ring_span(1, 2), 2 * kPi / 10) && near(ring_span(1, 20), 2 * kPi / 20) &&
          near(ring_span(2, 3), 2 * kPi / 14));
}

// A tree of one ring answers as Model does, step for step.
static void test_tree_flat_same() {
    uint32_t seed = 12345;
    auto rnd = [&]() { return seed = seed * 1664525u + 1013904223u, (seed >> 8) & 0xFFFF; };
    for (int round = 0; round < 200; ++round) {
        const int count = 1 + static_cast<int>(rnd() % 30);
        const bool hold = rnd() % 2;
        Model m(count, hold, 1000, 40);
        RingSet rs;
        rs.r[0] = 40, rs.r[1] = rs.r[2] = rs.r[3] = 200;
        TreeModel t(flat_tree(count), hold, 1000, rs);
        for (int i = 0; i < 40; ++i) {
            Inputs in = tptr(static_cast<float>(rnd() % 360), static_cast<float>(rnd() % 400));
            const uint32_t what = rnd() % 40;
            in.left_click = what == 0;
            in.right_click = what == 1;
            in.escape = what == 2;
            in.turn = what == 3 ? 1 : what == 4 ? -1 : 0;
            in.hold_released = what == 5 || what == 6;
            in.release_ms = what == 5 ? 1100 : 5000;
            in.hold_pressed = what >= 8 && what <= 11;
            in.hold_repeat = what == 9 || what == 11;
            in.press_ms = what <= 9 ? 1100 : 5000;
            if (what == 7) in.dx = NAN;
            const Step a = m.step(in), b = t.step(in);
            CHECK(a.kind == b.kind && a.choice == b.choice && a.highlight == b.highlight && a.page == b.page);
            CHECK(m.hold_mode() == t.hold_mode());
            if (a.kind != Step::None) break;
        }
    }
}

static void test_tree_open() {
    RingSet rs = ring_set(1920, 1080, 1.0f, 3);
    const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2, r2 = (rs.r[2] + rs.r[3]) / 2;
    TreeModel m(sample_tree(), false, 0, rs);
    CHECK(m.open_rings() == 1);
    // Orders (120 degrees) has no sub-entries: nothing opens
    Step st = m.step(tptr(240, r0));
    CHECK(st.highlight == 2 && m.open_rings() == 1 && m.pointer_ring() == 0);
    // Pets (the top) opens its three, centred on the top, 36 degrees each
    st = m.step(tptr(0, r0));
    CHECK(st.highlight == 0 && m.open_rings() == 2 && m.open_node(0) == 0 && m.page_items(1) == 3);
    CHECK(near(m.sector_center(1, 1), 0) && near(m.sector_center(1, 0), -2 * kPi / 10) && near(m.span(1), 2 * kPi / 10));
    // straight out: Bear, the middle one; it has none, so the ring stays as it is
    st = m.step(tptr(0, r1));
    CHECK(st.highlight == 4 && m.open_rings() == 2 && m.pointer_ring() == 1);
    // in the second ring beside the band: nothing highlighted, the ring stays open
    st = m.step(tptr(180, r1));
    CHECK(st.highlight == -1 && m.open_rings() == 2 && m.open_node(0) == 0);
    // Wolf (36 degrees to the left) opens the third ring, centred on Wolf
    st = m.step(tptr(-36, r1));
    CHECK(st.highlight == 3 && m.open_rings() == 3 && m.open_node(1) == 3 && near(m.sector_center(2, 0), -2 * kPi / 10 - kPi / 14));
    // out to Call, then far beyond the last ring: still Call
    float call_deg = (m.sector_center(2, 0)) * 180.0f / kPi;
    st = m.step(tptr(call_deg, r2));
    CHECK(st.highlight == 7 && m.pointer_ring() == 2);
    st = m.step(tptr(call_deg, rs.r[3] + 500));
    CHECK(st.highlight == 7 && m.open_rings() == 3);
    // through the second ring over Fox on the way back: Fox has none, so Wolf's ring closes
    st = m.step(tptr(36, r1));
    CHECK(st.highlight == 5 && m.open_rings() == 2);
    // the middle: nothing highlighted, the second ring stays
    st = m.step(tptr(0, rs.r[0] * 0.5f));
    CHECK(st.highlight == -1 && m.open_rings() == 2 && m.pointer_ring() == -1);
    // back in the first ring on Tools: its ring replaces Pets'
    st = m.step(tptr(120, r0));
    CHECK(st.highlight == 1 && m.open_rings() == 2 && m.open_node(0) == 1 && m.page_items(1) == 1 && near(m.sector_center(1, 0), 2 * kPi / 3));
    // on Orders: Tools' ring closes
    st = m.step(tptr(240, r0));
    CHECK(m.open_rings() == 1 && st.kind == Step::None);
}

static void test_tree_pick() {
    RingSet rs = ring_set(1920, 1080, 1.0f, 3);
    const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2;
    // a click on an entry with sub-entries does nothing; on one without picks it
    TreeModel m(sample_tree(), false, 0, rs);
    Inputs in = tptr(0, r0);
    in.left_click = true;
    Step st = m.step(in);
    CHECK(st.kind == Step::None && st.highlight == 0 && m.open_rings() == 2);
    in = tptr(0, r1);
    in.left_click = true;
    st = m.step(in);
    CHECK(st.kind == Step::Pick && st.choice == 4);
    // the hold key let go on an entry with sub-entries: open for a click, however late
    TreeModel h(sample_tree(), true, 1000, rs);
    in = tptr(0, r0);
    in.hold_released = true;
    in.release_ms = 9000;
    st = h.step(in);
    CHECK(st.kind == Step::None && !h.hold_mode() && h.open_rings() == 2);
    // let go on one without: picked
    TreeModel h2(sample_tree(), true, 1000, rs);
    h2.step(tptr(0, r0));
    in = tptr(36, r1);
    in.hold_released = true;
    in.release_ms = 9000;
    st = h2.step(in);
    CHECK(st.kind == Step::Pick && st.choice == 5);
    // let go late beside the band, or in the middle: cancelled; early: a tap
    TreeModel h3(sample_tree(), true, 1000, rs);
    h3.step(tptr(0, r0));
    in = tptr(180, r1);
    in.hold_released = true;
    in.release_ms = 9000;
    CHECK(h3.step(in).kind == Step::Cancel);
    TreeModel h4(sample_tree(), true, 1000, rs);
    in = tptr(0, 1);
    in.hold_released = true;
    in.release_ms = 1100;
    CHECK(h4.step(in).kind == Step::None && !h4.hold_mode());
}

static void test_tree_back() {
    RingSet rs = ring_set(1920, 1080, 1.0f, 3);
    const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2;
    TreeModel m(sample_tree(), false, 0, rs);
    m.step(tptr(0, r0));
    m.step(tptr(-36, r1));
    CHECK(m.open_rings() == 3);
    // Esc on Wolf: its ring closes and stays closed while the pointer rests on Wolf
    Inputs in = tptr(-36, r1);
    in.escape = true;
    Step st = m.step(in);
    CHECK(st.kind == Step::None && m.open_rings() == 2 && st.highlight == 3);
    st = m.step(tptr(-36, r1));
    CHECK(m.open_rings() == 2);
    // away to Bear and back: it opens again
    m.step(tptr(0, r1));
    m.step(tptr(-36, r1));
    CHECK(m.open_rings() == 3);
    // a right click from the middle steps back twice, the third cancels
    in = tptr(0, 1);
    in.right_click = true;
    CHECK(m.step(in).kind == Step::None && m.open_rings() == 2);
    CHECK(m.step(in).kind == Step::None && m.open_rings() == 1);
    CHECK(m.step(in).kind == Step::Cancel);
}

// Esc over an outer ring's entry whose angle belongs to a neighbour of the parent: the step back shows the ring below, and
// what the pointer is over there opens nothing by itself and is not picked by a click or a release of the same moment.
static void test_tree_back_over_a_neighbour() {
    // eight entries in the first ring (45 degrees each), each with eight of its own (36 degrees each)
    std::vector<int32_t> parents(8, -1);
    for (int p = 0; p < 8; ++p)
        for (int i = 0; i < 8; ++i) parents.push_back(p);
    Tree t;
    CHECK(build_tree(parents.data(), static_cast<int>(parents.size()), &t) == TreeError::None);
    RingSet rs = ring_set(1920, 1080, 1.0f, 2);
    const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2;
    TreeModel m(t, false, 0, rs);
    m.step(tptr(0, r0));
    m.step(tptr(90, r1));  // an entry of the first one, straight above the third (90 degrees)
    CHECK(m.open_node(0) == 0 && m.open_rings() == 2);
    Inputs in = tptr(90, r1);
    in.escape = true;
    Step st = m.step(in);
    CHECK(st.kind == Step::None && m.open_rings() == 1 && st.highlight == 2);
    st = m.step(tptr(90, r1));  // resting there
    CHECK(m.open_rings() == 1 && st.highlight == 2);
    in = tptr(90, r1);
    in.escape = true;
    CHECK(m.step(in).kind == Step::Cancel);  // the second Esc cancels, as with any wheel of one open ring

    // away and back: it opens
    TreeModel n(t, false, 0, rs);
    n.step(tptr(0, r0));
    n.step(tptr(90, r1));
    in = tptr(90, r1);
    in.right_click = true;
    n.step(in);
    n.step(tptr(135, r0));
    CHECK(n.open_node(0) == 3);
    n.step(tptr(90, r0));
    CHECK(n.open_node(0) == 2);

    // the same with a neighbour that can be picked: Esc and a click, or the hold key let go, in one frame pick nothing
    for (int hold = 0; hold < 2; ++hold) {
        std::vector<int32_t> flat(8, -1);
        for (int i = 0; i < 8; ++i) flat.push_back(0);
        Tree u;
        CHECK(build_tree(flat.data(), static_cast<int>(flat.size()), &u) == TreeError::None);
        TreeModel k(u, hold != 0, 0, rs);
        k.step(tptr(0, r0));
        k.step(tptr(90, r1));
        in = tptr(90, r1);
        in.escape = true;
        in.left_click = hold == 0;
        in.hold_released = hold != 0;
        in.release_ms = 9000;
        st = k.step(in);
        CHECK(st.kind == Step::None && k.open_rings() == 1 && !k.hold_mode());
        in = tptr(90, r1);
        in.left_click = true;
        st = k.step(in);
        CHECK(st.kind == Step::Pick && st.choice == 2);  // the next click is meant
    }
}

// The labels of a wheel with sub-entries: lines of the longest width label_room allows do not run into each other, from
// one ring to the next or beside each other, at the interface scales up to 1 (above, a corner may touch by a few pixels).
static void test_label_room() {
    CHECK(near(label_room(0, 2 * kPi / 10, 100, 200, 158), 2 * 158 * std::sin(kPi / 10) * 0.92f, 0.01f));  // the top: the chord
    CHECK(near(label_room(kPi / 2, 2 * kPi / 10, 100, 200, 158), 92, 0.01f));                              // the side: the depth
    CHECK(label_room(0.7f, 2 * kPi, 50, 150, 108) > 0);
    struct Box { float x, y, w; };
    const struct { float w, h, scale; } screens[] = {{1280, 800, 0.8f}, {1280, 800, 1}, {1920, 1080, 0.8f}, {1920, 1080, 1}, {3840, 2160, 2}};
    for (const auto& sc : screens) {
        const RingSet rs = ring_set(sc.w, sc.h, sc.scale, 3);
        for (int p1 = 0; p1 < 8; ++p1)
            for (int p2 = 0; p2 < 8; ++p2) {
                std::vector<Box> boxes;
                float centre = 0;
                for (int level = 0; level < 3; ++level) {
                    const float r0 = level == 0 ? rs.r[0] : rs.r[level] + 2.0f * sc.scale, r1 = rs.r[level + 1];
                    const float mid = (r0 + r1) * 0.5f + (r1 - r0) * 0.08f, sp = ring_span(level, 8);
                    if (level == 1) centre = sector_center(p1, 8);
                    if (level == 2) centre += (static_cast<float>(p2) - 3.5f) * ring_span(1, 8);
                    for (int s = 0; s < 8; ++s) {
                        const float a = level == 0 ? sector_center(s, 8) : centre + (static_cast<float>(s) - 3.5f) * sp;
                        Box b;
                        polar(a, mid, &b.x, &b.y);
                        b.w = std::fmin(label_room(a, sp, r0, r1, mid), 200.0f * sc.scale);
                        boxes.push_back(b);
                    }
                }
                bool apart = true;
                for (size_t i = 0; i < boxes.size(); ++i)
                    for (size_t j = 0; j < i; ++j)
                        apart = apart && !((boxes[i].w + boxes[j].w) * 0.5f - std::fabs(boxes[i].x - boxes[j].x) > 1.0f &&
                                           16.0f * sc.scale - std::fabs(boxes[i].y - boxes[j].y) > 1.0f);
                CHECK(apart);
            }
    }
}

static void test_sentence_lines() {
    auto px = [](std::string_view v) { return static_cast<float>(v.size()); };
    CHECK((sentence_lines("One two. Three. Four", 100, px) == std::vector<std::string>{"One two. Three. Four"}));
    CHECK((sentence_lines("One two. Three. Four", 15, px) == std::vector<std::string>{"One two. Three", "Four"}));
    CHECK((sentence_lines("One two. Three. Four", 6, px) == std::vector<std::string>{"One...", "Three", "Four"}));
    CHECK(sentence_lines("", 6, px).empty());
}

static void test_tree_pages() {
    // one parent with 20 sub-entries, and 11 more entries beside it in the first ring
    std::vector<int32_t> parents(12, -1);
    for (int i = 0; i < 20; ++i) parents.push_back(0);
    Tree t;
    CHECK(build_tree(parents.data(), static_cast<int>(parents.size()), &t) == TreeError::None && t.rings == 2);
    RingSet rs = ring_set(1920, 1080, 1.0f, 2);
    const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2;
    TreeModel m(t, false, 0, rs);
    m.step(tptr(0, r0));
    CHECK(m.open_rings() == 2 && m.pages(1) == 3 && m.page_items(1) == 8 && near(m.span(1), 2 * kPi / 10));
    // the mouse wheel in the second ring turns its page; the first ring keeps its own
    Inputs in = tptr(0, r1);
    in.turn = 1;
    Step st = m.step(in);
    CHECK(m.page(1) == 1 && m.page(0) == 0 && st.page == 0 && m.open_rings() == 2 && st.highlight >= 12 + 8);
    in.turn = 1;
    m.step(in);
    CHECK(m.page(1) == 2 && m.page_items(1) == 4);
    in.turn = 1;
    m.step(in);
    CHECK(m.page(1) == 0);
    // in the first ring it turns the first ring's page and closes the second
    in = tptr(0, r0);
    in.turn = 1;
    st = m.step(in);
    CHECK(m.page(0) == 1 && st.page == 1 && m.open_rings() == 1 && st.highlight == 8);
    // in the middle it turns the outermost open ring's page
    in.turn = -1;
    m.step(in);
    CHECK(m.page(0) == 0 && m.open_rings() == 2);
    in = tptr(0, 1);
    in.turn = 1;
    m.step(in);
    CHECK(m.page(1) == 1 && m.page(0) == 0);
}

int main() {
    test_pages();
    test_rings();
    test_angles();
    test_hit();
    test_labels();
    test_hold_keys();
    test_model_click();
    test_model_cancel();
    test_model_hold();
    test_model_pages();
    test_tree_build();
    test_ring_set();
    test_tree_flat_same();
    test_hold_start();
    test_tree_open();
    test_tree_pick();
    test_tree_back();
    test_tree_back_over_a_neighbour();
    test_label_room();
    test_sentence_lines();
    test_tree_pages();
    if (g_fail == 0) std::printf("wheel_math: %d checks passed\n", g_checks);
    return g_fail == 0 ? 0 : 1;
}
