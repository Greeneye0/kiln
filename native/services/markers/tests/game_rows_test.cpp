// SPDX-License-Identifier: MIT
// Host tests of kiln.markers.map v2's rules on the game's own map rows (game_rows.cpp; lane gel-native-map): the checks
// of an owner's rules, the newest rule per type, HIDE / SHOW / RETYPE on a fake list with the measured entry layout and
// kiln.markers' own rows behind the game's, and the snapshot's copy.
#include <cstdio>
#include <cstring>
#include <vector>

#include "game_rows.h"

using namespace kmk;

static int g_fail = 0, g_pass = 0;
#define CHECK(cond, ...)                      \
    do {                                      \
        if (cond) {                           \
            ++g_pass;                         \
        } else {                              \
            std::printf("FAIL " __VA_ARGS__); \
            std::printf("\n");                \
            ++g_fail;                         \
        }                                     \
    } while (0)

// the measured entry (markers.json): 0xa0 bytes, loca id +8, x/y +0x10, z +0x20, type +0x30, visibility +0x34
static MapLayout layout() {
    MapLayout l;
    l.header = 0x100;
    l.capacity = 16;
    l.entry_size = 0xa0;
    l.position = 0x10;
    l.z = 0x20;
    l.type = 0x30;
    l.visibility = 0x34;
    l.entity = 0;
    l.name_loca = 0x38;
    return l;
}
constexpr uint32_t kTag = 8;
const GameVisibility kVisibility{{0, 1, 2, 3}}; // fake build's bytes, not a production fallback

static void put(std::vector<uint8_t>& d, uint64_t i, uint32_t type, uint8_t vis, uint32_t loca, double x) {
    uint8_t* e = d.data() + i * 0xa0;
    std::memset(e, 0, 0xa0);
    const int64_t fx = static_cast<int64_t>(x * 4294967296.0);
    std::memcpy(e + 0x10, &fx, 8);
    std::memcpy(e + 0x30, &type, 4);
    e[0x34] = vis;
    std::memcpy(e + kTag, &loca, 4);
    const uint32_t entity = type + 100;
    std::memcpy(e, &entity, 4);
    std::memcpy(e + 0x38, &loca, 4);
}
static uint32_t type_at(const std::vector<uint8_t>& d, uint64_t i) {
    uint32_t t = 0;
    std::memcpy(&t, d.data() + i * 0xa0 + 0x30, 4);
    return t;
}
static uint32_t loca_at(const std::vector<uint8_t>& d, uint64_t i) {
    uint32_t t = 0;
    std::memcpy(&t, d.data() + i * 0xa0 + kTag, 4);
    return t;
}

static KilnMarkerGameRule rule(uint32_t action, uint32_t type, uint32_t value = 0) {
    return KilnMarkerGameRule{sizeof(KilnMarkerGameRule), action, type, value};
}

static bool only_100(uint32_t t, void*) { return t == 100; }

static void test_checks() {
    const KilnMarkerGameRule ok[] = {rule(KILN_MARKER_GAME_HIDE, 1), rule(KILN_MARKER_GAME_SHOW, 2, KILN_MARKER_GAME_HINT),
                                     rule(KILN_MARKER_GAME_RETYPE, 3, 100)};
    CHECK(check_game_rules(ok, 3, &only_100, nullptr) == KILN_OK, "checks: hide, show, retype to a catalog type");
    CHECK(check_game_rules(nullptr, 0, nullptr, nullptr) == KILN_OK, "checks: no rules");
    CHECK(check_game_rules(nullptr, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "checks: null rules");
    const KilnMarkerGameRule twice[] = {rule(KILN_MARKER_GAME_HIDE, 1), rule(KILN_MARKER_GAME_RETYPE, 1, 100)};
    CHECK(check_game_rules(twice, 2, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "checks: two rules for one type");
    const KilnMarkerGameRule bad[] = {rule(KILN_MARKER_GAME_HIDE, 0), rule(9, 1), rule(KILN_MARKER_GAME_RETYPE, 1, 0),
                                      rule(KILN_MARKER_GAME_SHOW, 1, 0), rule(KILN_MARKER_GAME_SHOW, 1, 4),
                                      rule(KILN_MARKER_GAME_HIDE, 1, 5)};
    for (const auto& b : bad) CHECK(check_game_rules(&b, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "checks: bad rule %u/%u/%u", b.action, b.type, b.value);
    KilnMarkerGameRule small = rule(KILN_MARKER_GAME_HIDE, 1);
    small.size = 8;
    CHECK(check_game_rules(&small, 1, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "checks: a rule's size too small");
    const KilnMarkerGameRule unknown = rule(KILN_MARKER_GAME_RETYPE, 1, 101);
    CHECK(check_game_rules(&unknown, 1, &only_100, nullptr) == KILN_ERR_NOT_FOUND, "checks: a retype to a type the catalog lacks");
    CHECK(check_game_rules(&unknown, 1, nullptr, nullptr) == KILN_OK, "checks: no catalog loaded: any retype target");
}

static void test_owners() {
    GameRules r;
    uint64_t g = 99;
    CHECK(r.generation() == 0 && r.get(&g)->rules.empty() && g == 0, "owners: initial generation is 0");
    const KilnMarkerGameRule a[] = {rule(KILN_MARKER_GAME_HIDE, 5), rule(KILN_MARKER_GAME_RETYPE, 6, 100)};
    const KilnMarkerGameRule b[] = {rule(KILN_MARKER_GAME_SHOW, 5, KILN_MARKER_GAME_VISIBLE)};
    r.set(1, a, 2);
    r.set(2, b, 1);
    auto s = r.get(&g);
    CHECK(g == 2 && r.generation() == 2, "owners: generation advances atomically with each set");
    CHECK(s->rules.size() == 2 && s->find(5)->action == KILN_MARKER_GAME_SHOW && s->find(6)->value == 100 && s->show &&
              s->retype && !s->find(7),
          "owners: the newest rule per type (owner 2's SHOW over owner 1's HIDE)");
    r.set(1, a, 2);
    CHECK(r.get()->find(5)->action == KILN_MARKER_GAME_HIDE && r.generation() == 3, "owners: setting again makes it the newest");
    r.drop(1);
    s = r.get(&g);
    CHECK(g == 4 && s->rules.size() == 1 && s->find(5)->action == KILN_MARKER_GAME_SHOW && !s->retype, "owners: a dropped owner's go");
    r.set(2, nullptr, 0);
    CHECK(r.get(&g)->rules.empty() && !r.get()->show && g == 5, "owners: none left");
    // A setter may have passed the glue's owner check before retirement dropped the rules.
    CHECK(r.set(1, a, 2) == KILN_ERR_REVOKED && r.get()->rules.empty() && r.generation() == 5,
          "owners: a late set cannot reinstall a retired owner's rules or bump generation");
}

static void test_apply() {
    const MapLayout l = layout();
    std::vector<uint8_t> d(16 * 0xa0);
    // the game's six rows (a hidden one among them, as the show mid lets through), then two of kiln.markers' own
    put(d, 0, 10, 2, 1000, 1.0);  // town: hidden by a rule
    put(d, 1, 11, 2, 1001, 2.0);  // chest: retyped to 50
    put(d, 2, 12, 0, 1002, 3.0);  // a hidden shrine: SHOW as a hint
    put(d, 3, 13, 0, 1003, 4.0);  // a hidden cave: no SHOW rule, taken out
    put(d, 4, 14, 3, 1004, 5.0);  // untouched
    put(d, 5, 10, 2, 1005, 6.0);  // another town
    put(d, 6, 77, 2, 0, 7.0);     // kiln.markers' rows
    put(d, 7, 78, 2, 0, 8.0);
    GameRules r;
    const KilnMarkerGameRule rules[] = {rule(KILN_MARKER_GAME_HIDE, 10), rule(KILN_MARKER_GAME_RETYPE, 11, 50),
                                        rule(KILN_MARKER_GAME_SHOW, 12, KILN_MARKER_GAME_HINT),
                                        rule(KILN_MARKER_GAME_RETYPE, 50, 99)};
    r.set(1, rules, 4);
    uint64_t kept = 0;
    std::vector<GameRowInfo> info;
    const uint64_t total = apply_game_rules(d.data(), 6, 8, l, kTag, *r.get(), kVisibility, &kept, &info);
    CHECK(kept == 3 && total == 5, "apply: three game rows kept, kiln.markers' two after them (%llu, %llu)",
          static_cast<unsigned long long>(kept), static_cast<unsigned long long>(total));
    CHECK(loca_at(d, 0) == 1001 && type_at(d, 0) == 50, "apply: the chest first, drawn as 50 (no chain to 99)");
    CHECK(loca_at(d, 1) == 1002 && type_at(d, 1) == 12 && d[1 * 0xa0 + 0x34] == KILN_MARKER_GAME_HINT,
          "apply: the hidden shrine kept as a hint");
    CHECK(loca_at(d, 2) == 1004 && type_at(d, 2) == 14 && d[2 * 0xa0 + 0x34] == 3, "apply: the untouched row as it was");
    CHECK(type_at(d, 3) == 77 && type_at(d, 4) == 78, "apply: kiln.markers' rows moved down behind the game's");
    CHECK(info.size() == 6 && info[0].flags == KILN_MARKER_GAME_ROW_REMOVED && info[0].shown_type == 0 &&
              info[1].flags == KILN_MARKER_GAME_ROW_RETYPED && info[1].shown_type == 50 && info[1].type == 11 &&
              info[2].flags == KILN_MARKER_GAME_ROW_SHOWN && info[2].visibility == 0 &&
              info[3].flags == KILN_MARKER_GAME_ROW_REMOVED && info[4].flags == 0 && info[4].loca_id == 1004 &&
              info[5].x == 6.0,
          "apply: the snapshot has every game row as the game wrote it, with what the rules did");
    // no rules: nothing moves
    std::vector<uint8_t> before = d;
    GameRules none;
    CHECK(apply_game_rules(d.data(), 3, 5, l, kTag, *none.get(), kVisibility, &kept, nullptr) == 5 && kept == 3 && d == before,
          "apply: no rules change nothing");

    put(d, 0, 11, 201, 1001, 2.0); // a game byte the build's translation does not name
    before = d;
    apply_game_rules(d.data(), 1, 1, l, kTag, *r.get(), kVisibility, &kept, nullptr);
    CHECK(d == before, "apply: an unknown game visibility is refused before any row is written");

    CHECK(info[0].identity_known && info[0].entity == info[0].type + 100 && info[0].name_loca == info[0].loca_id, "v3: guarded engine fields captured");
    for (auto& row : info) { row.entity = 400; row.identity_known = true; row.display_name = "Shrine"; }
    GameRowsSnapshot snap;
    snap.publish(info, 42);
    KilnMarkerGameRow rows[8] = {};
    rows[0].size = sizeof rows[0];
    uint32_t count = 0;
    uint64_t step = 0;
    CHECK(snap.copy(rows, 8, &count, &step) == KILN_OK && count == 6 && step == 42 && rows[1].shown_type == 50 &&
              rows[1].size == sizeof rows[0] && rows[5].position.x == 6.0,
          "snapshot: copied at the caller's stride");
    CHECK(snap.copy(nullptr, 0, &count, &step) == KILN_OK && count == 6, "snapshot: the count alone");
    CHECK(game_row_display_name(1, "Sanctuaire", "well_plant") == "Sanctuaire", "name: game text first");
    CHECK(game_row_display_name(1, "", "well_plant") == "Well Plant", "name: readable catalog alias second");
    CHECK(game_row_display_name(1, "", "") == "Map marker 00000001", "name: nonempty derived fallback");
    KilnMarkerGameRowDetail details[8]{};
    details[0].size = sizeof details[0];
    CHECK(snap.copy_detail(details, 8, &count, &step) == KILN_OK && count == 6 && details[0].entity == 400 &&
          std::string(details[0].display_name) == "Shrine" && details[0].marker.type == info[0].type,
          "v3: entity and never-null display name without changing v2 rows");
    details[0].size = 8;
    CHECK(snap.copy_detail(details, 8, &count, &step) == KILN_ERR_INVALID_ARGUMENT, "v3: short stride refused");
    details[0].size = sizeof details[0];
    CHECK(snap.copy_detail(nullptr, 0, &count, &step) == KILN_OK && count == 6, "v3: count-only read");
    info[0].identity_known = false;
    snap.publish(info, 43);
    CHECK(snap.copy_detail(details, 8, &count, &step) == KILN_ERR_UNAVAILABLE && count == 0,
          "v3: missing qualified identity never fabricates entity zero");
    snap.clear();
    CHECK(snap.copy_detail(details, 8, &count, &step) == KILN_OK && count == 0, "v3: world stop drops details");
    rows[0].size = 8;
    CHECK(snap.copy(rows, 8, &count, &step) == KILN_ERR_INVALID_ARGUMENT, "snapshot: a stride too small");
}

static void test_translation_and_refresh() {
    const MapLayout l = layout();
    const GameVisibility shifted{{7, 9, 11, 13}}; // every game byte deliberately differs from the public ordinal
    std::vector<uint8_t> d(l.capacity * l.entry_size);
    put(d, 0, 10, 7, 1000, 1.0);
    put(d, 1, 11, 11, 1001, 2.0);
    GameRules r;
    const KilnMarkerGameRule rules[] = {rule(KILN_MARKER_GAME_SHOW, 10, KILN_MARKER_GAME_HINT),
                                      rule(KILN_MARKER_GAME_RETYPE, 11, 50), rule(KILN_MARKER_GAME_RETYPE, 50, 99)};
    r.set(9, rules, 3);
    GameRowPass pass;
    uint64_t kept = 0;
    bool changed = false;
    CHECK(pass.apply(d.data(), 2, 2, l, kTag, *r.get(), shifted, &kept, &changed) == 2 && changed &&
              d[l.visibility] == 9 && pass.info()[0].visibility == KILN_MARKER_GAME_HIDDEN &&
              pass.info()[1].visibility == KILN_MARKER_GAME_VISIBLE && type_at(d, 1) == 50,
          "translation: public SHOW writes the build's byte, snapshots translate back, Retype invalidates at the same count");
    CHECK(pass.apply(d.data(), 2, 2, l, kTag, *r.get(), shifted, &kept, &changed) == 2 && !changed && type_at(d, 1) == 50,
          "refresh: the unchanged list neither chains a Retype nor requests a rebuild every step");
    r.set(9, nullptr, 0);
    CHECK(pass.apply(d.data(), 2, 2, l, kTag, *r.get(), shifted, &kept, &changed) == 1 && changed && type_at(d, 0) == 11,
          "refresh: clearing rules restores original types and removes the hidden row even without a game refill");
    put(d, 0, 12, 13, 1002, 3.0);
    CHECK(pass.apply(d.data(), 1, 1, l, kTag, *r.get(), shifted, &kept, &changed) == 1 && changed &&
              pass.info()[0].visibility == KILN_MARKER_GAME_COMPLETED,
          "refresh: a different presentation at the same count invalidates, and Completed translates from the game");
    const auto before = d;
    const GameVisibility unresolved{};
    CHECK(pass.apply(d.data(), 1, 1, l, kTag, *r.get(), unresolved, &kept, &changed) == kGameRowsRefused && d == before,
          "translation: a missing or duplicate table refuses before any game write");
    const auto retype = rule(KILN_MARKER_GAME_RETYPE, 12, 50);
    r.set(9, &retype, 1);
    pass.apply(d.data(), 1, 1, l, kTag, *r.get(), shifted, &kept, &changed);
    const auto next = rule(KILN_MARKER_GAME_RETYPE, 50, 99);
    r.set(9, &next, 1);
    pass.clear(); // another world or another UI object, whose fresh row happens to match our previous output
    CHECK(pass.apply(d.data(), 1, 1, l, kTag, *r.get(), shifted, &kept, &changed) == 1 && type_at(d, 0) == 99,
          "lifetime: a reset cannot reuse the previous world's remembered source rows");
}

int main() {
    test_checks();
    test_owners();
    test_apply();
    test_translation_and_refresh();
    std::printf("game_rows_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
