// SPDX-License-Identifier: MIT
// Host tests of the rules for single markers (marker_rules.cpp; kiln.markers.map v5, GitHub issue 453): the checks, which
// markers a rule fits, the order between mods, what each rule gives, titles, the per-row memory of the step, the read,
// owners that go, and what a step of a full map costs.
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <string>
#include <vector>

#include "check.h"
#include "map_list.h"
#include "marker_rules.h"

using namespace kmk;

static KilnMarkerRule rule(uint32_t match, uint32_t look, int32_t priority = 0) {
    KilnMarkerRule r{};
    r.size = sizeof r;
    r.match = match;
    r.look = look;
    r.priority = priority;
    r.opacity = 1;
    r.scale = 1;
    return r;
}
static KilnMarkerRule on_entity(uint32_t e, uint32_t look, int32_t priority = 0) {
    KilnMarkerRule r = rule(KILN_MARKER_MATCH_ENTITY, look, priority);
    r.entity = e;
    return r;
}
static KilnMarkerRule on_type(uint32_t t, uint32_t look) {
    KilnMarkerRule r = rule(KILN_MARKER_MATCH_TYPE, look);
    r.type = t;
    return r;
}
static void title(KilnMarkerRule* r, const char* t) {
    r->look |= KILN_MARKER_LOOK_TITLE;
    std::snprintf(r->title, sizeof r->title, "%s", t);
}
static MarkerFacts facts(uint32_t entity, uint32_t type, double x = 0, double z = 0, uint32_t visibility = KILN_MARKER_GAME_VISIBLE,
                         uint32_t loca = 0) {
    return MarkerFacts{entity, type, loca, visibility, x, 50, z};
}
static bool only_100(uint32_t t, void*) { return t == 100; }

static void test_checks() {
    kmk_test::begin();
    const auto rc = [](const KilnMarkerRule& r) { return check_marker_rules(&r, 1, &only_100, nullptr); };
    CHECK_EQ(check_marker_rules(nullptr, 0, nullptr, nullptr), KILN_OK);
    CHECK_EQ(check_marker_rules(nullptr, 1, nullptr, nullptr), KILN_ERR_INVALID_ARGUMENT);
    const KilnMarkerRule hide = on_entity(7, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(rc(hide), KILN_OK);
    CHECK_EQ(check_marker_rules(&hide, KILN_MARKERS_MAP_MARKER_RULES_MAX + 1, nullptr, nullptr), KILN_ERR_INVALID_ARGUMENT);
    std::vector<KilnMarkerRule> bad;
    const auto add = [&](auto change) {
        KilnMarkerRule r = on_entity(7, KILN_MARKER_LOOK_HIDE);
        change(r);
        bad.push_back(r);
    };
    add([](auto& r) { r.size = 8; });
    add([](auto& r) { r.match = 0; });
    add([](auto& r) { r.match = 32; });
    add([](auto& r) { r.look = 0; });
    add([](auto& r) { r.look = 256; });
    add([](auto& r) { r.entity = 0; });
    add([](auto& r) { r.look |= KILN_MARKER_LOOK_FADE; });  // HIDE stands alone
    add([](auto& r) { r.look = KILN_MARKER_LOOK_ICON | KILN_MARKER_LOOK_KEEP_ICON, r.icon = 100; });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_ICON; });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_IMAGE; });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_TITLE; });
    add([](auto& r) { r.look = 0, title(&r, "two\nlines"); });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_TITLE, std::memset(r.title, 'x', sizeof r.title); });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_FADE, r.opacity = 1.5f; });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_FADE, r.opacity = std::numeric_limits<float>::quiet_NaN(); });
    add([](auto& r) { r.look = KILN_MARKER_LOOK_SIZE, r.scale = 0; });
    add([](auto& r) { r.match = KILN_MARKER_MATCH_POSITION; });  // no radius
    add([](auto& r) { r.match = KILN_MARKER_MATCH_POSITION, r.radius = 1, r.position.x = std::nan(""); });
    add([](auto& r) { r.match = KILN_MARKER_MATCH_VISIBILITY, r.visibility = 16; });
    add([](auto& r) { r.match = KILN_MARKER_MATCH_VISIBILITY; });
    add([](auto& r) { r.match = KILN_MARKER_MATCH_TYPE; });
    add([](auto& r) { r.match = KILN_MARKER_MATCH_LOCA; });
    for (size_t i = 0; i < bad.size(); ++i) {
        const bool refused = rc(bad[i]) == KILN_ERR_INVALID_ARGUMENT;
        if (!refused) std::printf("  bad rule %zu\n", i);
        CHECK(refused);
    }
    KilnMarkerRule icon = on_entity(7, KILN_MARKER_LOOK_ICON);
    icon.icon = 100;
    CHECK_EQ(rc(icon), KILN_OK);
    icon.icon = 101;
    CHECK_EQ(rc(icon), KILN_ERR_NOT_FOUND);
    CHECK_EQ(check_marker_rules(&icon, 1, nullptr, nullptr), KILN_OK);
    KilnMarkerRule longest = on_entity(7, 0);
    title(&longest, std::string(128, 'x').c_str());
    CHECK_EQ(rc(longest), KILN_OK);
    kmk_test::end("the rules' checks");
}

struct World {
    MarkerRules rules;
    MarkerTitles titles;
    std::vector<uint32_t> scratch;
    KilnResult set(KilnOwner o, const std::vector<KilnMarkerRule>& r, uint32_t group = 0) {
        uint32_t untitled = 0;
        return rules.set(o, group, r.data(), static_cast<uint32_t>(r.size()), &titles, &untitled);
    }
    MarkerLook look(const MarkerFacts& f) {
        MarkerLook l;
        rules.get()->decide(f, &scratch, &l);
        return l;
    }
};

static void test_matches() {
    kmk_test::begin();
    World w;
    KilnMarkerRule near = rule(KILN_MARKER_MATCH_POSITION, KILN_MARKER_LOOK_HIDE);
    near.position = {130, 0, -70};
    near.radius = 5;
    w.set(1, {near});
    CHECK_EQ(w.look(facts(1, 9, 130, -70)).look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(w.look(facts(1, 9, 125.1, -70)).look, KILN_MARKER_LOOK_HIDE);  // across a cell's edge (128)
    CHECK_EQ(w.look(facts(1, 9, 130, -60)).look, 0u);
    MarkerFacts high = facts(1, 9, 130, -70);
    high.y = 4000;
    CHECK_EQ(w.look(high).look, KILN_MARKER_LOOK_HIDE);  // a place on the map: the height does not count
    near.radius = 900;  // wider than the cells hold
    w.set(1, {near});
    CHECK_EQ(w.look(facts(1, 9, 900, -70)).look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(w.look(facts(1, 9, 1100, -70)).look, 0u);
    CHECK_EQ(w.look(facts(1, 9, std::nan(""), 0)).look, 0u);

    KilnMarkerRule all = rule(KILN_MARKER_MATCH_TYPE | KILN_MARKER_MATCH_VISIBILITY | KILN_MARKER_MATCH_LOCA, KILN_MARKER_LOOK_HIDE);
    all.type = 9;
    all.loca_id = 77;
    all.visibility = 1u << KILN_MARKER_GAME_HINT | 1u << KILN_MARKER_GAME_COMPLETED;
    w.set(1, {all});
    CHECK_EQ(w.look(facts(1, 9, 0, 0, KILN_MARKER_GAME_HINT, 77)).look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(w.look(facts(1, 9, 0, 0, KILN_MARKER_GAME_COMPLETED, 77)).look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(w.look(facts(1, 9, 0, 0, KILN_MARKER_GAME_VISIBLE, 77)).look, 0u);
    CHECK_EQ(w.look(facts(1, 9, 0, 0, KILN_MARKER_GAME_HINT, 78)).look, 0u);
    CHECK_EQ(w.look(facts(1, 8, 0, 0, KILN_MARKER_GAME_HINT, 77)).look, 0u);

    KilnMarkerRule seen = rule(KILN_MARKER_MATCH_VISIBILITY, KILN_MARKER_LOOK_FADE);
    seen.visibility = 1u << KILN_MARKER_GAME_COMPLETED;
    seen.opacity = 0.25f;
    w.set(1, {seen});
    CHECK_EQ(w.look(facts(0, 3, 0, 0, KILN_MARKER_GAME_COMPLETED)).opacity, 0.25f);
    CHECK_EQ(w.look(facts(0, 3)).look, 0u);
    kmk_test::end("a rule fits when every condition does");
}

static void test_order() {
    kmk_test::begin();
    World w;
    KilnMarkerRule fade = on_entity(7, KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_SIZE);
    fade.opacity = 0.5f;
    fade.scale = 2;
    KilnMarkerRule red = on_entity(7, KILN_MARKER_LOOK_COLOR | KILN_MARKER_LOOK_FADE);
    red.rgba = 0xff0000ffu;
    red.opacity = 0.75f;
    title(&red, "Cleared");
    w.set(1, {fade});
    w.set(2, {red});
    MarkerLook l = w.look(facts(7, 9));
    CHECK_EQ(l.look, KILN_MARKER_LOOK_COLOR | KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_TITLE | KILN_MARKER_LOOK_SIZE);
    CHECK_EQ(l.opacity, 0.75f);  // the newest set's, and the older one still gives the size
    CHECK_EQ(l.scale, 2.0f);
    CHECK_EQ(l.hit_count, 2u);
    CHECK_EQ(l.hits[1].gives, KILN_MARKER_LOOK_SIZE);
    CHECK(l.title && std::string(l.title->title, l.title->title_len) == "Cleared");
    CHECK(l.title && l.title->title_hash == label_hash("Cleared", 7));
    CHECK(l.color && l.color->scheme == nearest_pin_color(0xff0000ffu));
    w.set(1, {fade});  // setting again makes it the newest
    CHECK_EQ(w.look(facts(7, 9)).opacity, 0.5f);
    fade.priority = -1;  // a lower priority goes behind, however new
    w.set(1, {fade});
    CHECK_EQ(w.look(facts(7, 9)).opacity, 0.75f);

    // HIDE counts only from the very first rule that fits
    w.set(3, {on_entity(7, KILN_MARKER_LOOK_HIDE, -5)});
    CHECK_EQ(w.look(facts(7, 9)).look & KILN_MARKER_LOOK_HIDE, 0u);
    w.set(3, {on_entity(7, KILN_MARKER_LOOK_HIDE, 5)});
    l = w.look(facts(7, 9));
    CHECK_EQ(l.look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(l.hit_count, 1u);

    // the later rule of a set first, also between a rule by entity and one by type
    KilnMarkerRule type = rule(KILN_MARKER_MATCH_TYPE, KILN_MARKER_LOOK_SIZE);
    type.type = 9;
    type.scale = 3;
    KilnMarkerRule one = on_entity(7, KILN_MARKER_LOOK_SIZE);
    one.scale = 4;
    w.set(3, {type, one});
    CHECK_EQ(w.look(facts(7, 9)).scale, 4.0f);
    w.set(3, {one, type});
    CHECK_EQ(w.look(facts(7, 9)).scale, 3.0f);

    // one picture: KEEP_ICON over another mod's icon
    KilnMarkerRule icon = on_entity(8, KILN_MARKER_LOOK_ICON), keep = on_entity(8, KILN_MARKER_LOOK_KEEP_ICON);
    icon.icon = 100;
    w.set(4, {icon});
    w.set(5, {keep});
    l = w.look(facts(8, 10));  // not the type the rule above is for
    CHECK_EQ(l.look, KILN_MARKER_LOOK_KEEP_ICON);
    CHECK_EQ(l.hit_count, 1u);
    kmk_test::end("priority, then the newest set, then the later rule");
}

static void test_owners() {
    kmk_test::begin();
    World w;
    const uint64_t g0 = w.rules.generation();
    CHECK(!w.rules.any());
    w.set(1, {});
    CHECK_EQ(w.rules.generation(), g0);  // nothing was there, nothing changes
    w.set(1, {on_entity(7, KILN_MARKER_LOOK_HIDE)}, 1);
    w.set(1, {on_entity(8, KILN_MARKER_LOOK_HIDE)}, 2);
    CHECK(w.rules.any());
    CHECK_EQ(w.look(facts(7, 9)).look, KILN_MARKER_LOOK_HIDE);
    w.set(1, {}, 1);
    CHECK_EQ(w.look(facts(7, 9)).look, 0u);
    CHECK_EQ(w.look(facts(8, 9)).look, KILN_MARKER_LOOK_HIDE);
    w.rules.drop(1);
    CHECK(!w.rules.any());
    CHECK_EQ(w.set(1, {on_entity(7, KILN_MARKER_LOOK_HIDE)}), KILN_ERR_REVOKED);
    CHECK(w.rules.get()->rules.empty());

    HiddenWatch h;
    CHECK_EQ(h.set(1, true), KILN_OK);
    CHECK_EQ(h.set(2, true), KILN_OK);
    CHECK_EQ(h.set(1, false), KILN_OK);
    CHECK(h.any());
    h.drop(2);
    CHECK(!h.any());
    CHECK_EQ(h.set(2, true), KILN_ERR_REVOKED);
    CHECK(!h.any());
    kmk_test::end("groups, and an owner that goes takes its rules");
}

// The released rules for whole types stay when the player changes world, and so do these, but for an entity's.
static void test_world_end() {
    kmk_test::begin();
    World w;
    CHECK_EQ(w.rules.order(1, 1), 0u);
    w.set(1, {on_type(9, KILN_MARKER_LOOK_HIDE)}, 1);
    w.set(1, {on_type(10, KILN_MARKER_LOOK_HIDE), on_entity(7, KILN_MARKER_LOOK_HIDE)}, 2);
    const uint64_t kept = w.rules.order(1, 1), gone = w.rules.order(1, 2);
    CHECK(kept && gone && kept != gone);
    w.rules.clear_world();
    CHECK_EQ(w.rules.order(1, 1), kept);
    CHECK_EQ(w.rules.order(1, 2), 0u);
    CHECK_EQ(w.look(facts(7, 9)).look, KILN_MARKER_LOOK_HIDE);
    CHECK_EQ(w.look(facts(7, 10)).look, 0u);  // a set goes whole: its other rules went with the entity's
    const uint64_t g = w.rules.generation();
    w.rules.clear_world();
    CHECK_EQ(w.rules.generation(), g);  // nothing to take away, nothing changes
    w.set(1, {on_type(9, KILN_MARKER_LOOK_HIDE)}, 1);
    CHECK(w.rules.order(1, 1) > kept);
    w.rules.drop(1);
    CHECK_EQ(w.rules.order(1, 1), 0u);
    kmk_test::end("the world's end takes the sets that name an entity");
}

static void test_titles() {
    kmk_test::begin();
    MarkerTitles t;
    const char *a = nullptr, *b = nullptr;
    uint64_t ha = 0, hb = 0;
    CHECK(t.intern("Old Well", &a, &ha) && t.intern(std::string("Old ") + "Well", &b, &hb));
    CHECK(a == b && ha == hb);
    MarkerRules rules;
    KilnMarkerRule r = on_entity(7, 0);
    uint32_t untitled = 0, sets = 0;
    for (; !untitled && sets < 100000; ++sets) {
        title(&r, ("title " + std::to_string(sets) + std::string(100, '.')).c_str());
        CHECK_EQ(rules.set(1, 0, &r, 1, &t, &untitled), KILN_OK);
    }
    CHECK(untitled == 1 && sets > 10000);
    CHECK(rules.get()->rules.empty());  // the title was all it changed
    r.look |= KILN_MARKER_LOOK_FADE;
    r.opacity = 0;
    CHECK_EQ(rules.set(1, 0, &r, 1, &t, &untitled), KILN_OK);
    CHECK(rules.get()->rules.size() == 1 && rules.get()->rules[0].look == KILN_MARKER_LOOK_FADE);
    CHECK(t.intern("Old Well", &b, &hb) && a == b);  // what it has, it keeps
    kmk_test::end("titles stay where they are and have a budget");
}

static void test_pass() {
    kmk_test::begin();
    World w;
    w.set(5, {on_entity(7, KILN_MARKER_LOOK_HIDE), on_entity(9, KILN_MARKER_LOOK_KEEP_ICON)}, 3);
    MarkerRulePass p;
    CHECK(!p.active());
    p.use(w.rules.get());
    CHECK(p.active());
    const auto walk = [&](double x) {
        p.begin(3);
        CHECK(p.decide(0, facts(7, 1, x)) && p.decide(0, facts(7, 1, x))->look == KILN_MARKER_LOOK_HIDE);
        CHECK(p.decide(1, facts(8, 1)) == nullptr);
        CHECK(p.decide(2, facts(9, 1)) != nullptr);
        p.place(1, 2);
    };
    walk(0);
    CHECK_EQ(p.decided(), 3u);
    walk(0);
    CHECK_EQ(p.decided(), 3u);  // the same rows and rules: nothing is matched again
    walk(4);
    CHECK_EQ(p.decided(), 4u);  // one marker moved
    CHECK(p.slots().size() == 3 && !p.slots()[0] && p.slots()[1] && !p.slots()[2]);
    std::vector<KilnMarkerRuleHit> hits;
    p.collect(&hits);
    CHECK_EQ(hits.size(), 2u);
    CHECK(hits.size() == 2 && hits[0].entity == 7 && hits[0].owner == 5 && hits[0].group == 3 && hits[0].rule == 0 && hits[0].row == 0 &&
          hits[0].gives == KILN_MARKER_LOOK_HIDE && hits[0].position.x == 4 && hits[1].rule == 1 && hits[1].row == 2);
    MarkerHitsSnapshot s;
    uint32_t n = 9;
    uint64_t step = 9;
    CHECK_EQ(s.copy(nullptr, 0, &n, &step), KILN_OK);
    CHECK(n == 0 && step == 0);
    s.publish(hits, 4);
    KilnMarkerRuleHit out[2]{};
    CHECK_EQ(s.copy(out, 2, &n, &step), KILN_ERR_INVALID_ARGUMENT);
    out[0].size = sizeof out[0];
    CHECK_EQ(s.copy(out, 2, &n, &step), KILN_OK);
    CHECK(n == 2 && step == 4 && out[1].entity == 9 && out[1].size == sizeof out[0]);
    p.begin(3);
    p.collect(&hits);
    CHECK(hits.empty());  // no row from the preceding frame
    w.set(5, {}, 3);
    p.use(w.rules.get());
    CHECK(!p.active());
    p.collect(&hits);
    CHECK(hits.empty());
    kmk_test::end("a row is matched once until it or the rules change");
}

// 4,096 rules by entity and place, a full list of 1,024 rows: the first pass, and a step in which nothing changed.
static void measure() {
    World w;
    std::vector<KilnMarkerRule> rules;
    for (uint32_t i = 0; i < KILN_MARKERS_MAP_MARKER_RULES_MAX; ++i) {
        KilnMarkerRule r = i % 2 ? rule(KILN_MARKER_MATCH_POSITION, KILN_MARKER_LOOK_FADE) : on_entity(i + 1, KILN_MARKER_LOOK_SIZE);
        r.position = {static_cast<double>(i % 64) * 100, 0, static_cast<double>(i / 64) * 100};
        r.radius = 5;
        r.opacity = 0.5f;
        r.scale = 2;
        rules.push_back(r);
    }
    w.set(1, rules);
    MarkerRulePass p;
    p.use(w.rules.get());
    const auto pass = [&] {
        p.begin(1024);
        for (uint32_t i = 0; i < 1024; ++i)
            if (p.decide(i, facts(i * 4 + 1, 9, (i % 64) * 100, (i / 64) * 100))) p.place(i, i);
    };
    using clock = std::chrono::steady_clock;
    const auto us = [](clock::duration d) { return std::chrono::duration<double, std::micro>(d).count(); };
    const auto a = clock::now();
    pass();
    const auto b = clock::now();
    for (int i = 0; i < 100; ++i) pass();
    const auto c = clock::now();
    for (int i = 0; i < 10; ++i) {
        w.set(1, rules);
        p.use(w.rules.get());
        pass();
    }
    const auto d = clock::now();
    std::printf("markers-test: MEASURE setting 4096 rules and matching 1024 rows each frame: %.1f us/frame\n", us(d - c) / 10);
    std::printf("markers-test: MEASURE 4096 rules, 1024 rows: %.0f us for the first pass, %.1f us for one without a change\n", us(b - a),
                us(c - b) / 100);

    kmk_test::begin();
    for (auto& r : rules) {
        r.match = KILN_MARKER_MATCH_TYPE;
        r.type = 9;
    }
    const auto start = clock::now();
    w.set(1, rules);
    p.use(w.rules.get());
    pass();
    std::printf("markers-test: MEASURE 4096 overlapping rules over 1024 rows: %.1f us/frame\n", us(clock::now() - start));
    const MarkerLook look = w.look(facts(1, 9));
    CHECK(look.hit_count == 2 && look.opacity == 0.5f && look.scale == 2);
    CHECK(w.scratch.size() <= kMarkerHitsMax);  // no per-marker sort over thousands of superseded matches
    kmk_test::end("one type with a full set of overlapping rules");
}

int main() {
    test_checks();
    test_matches();
    test_order();
    test_owners();
    test_world_end();
    test_titles();
    test_pass();
    measure();
    return kmk_test::finish("marker_rules_test");
}
