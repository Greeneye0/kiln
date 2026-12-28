// SPDX-License-Identifier: MIT
// Host tests of kiln.markers.map v2's rules on the game's own map rows (game_rows.cpp; lane gel-native-map): the checks
// of an owner's rules, the newest rule per type, HIDE / SHOW / RETYPE on a fake list with the measured entry layout and
// kiln.markers' own rows behind the game's, and the snapshot's copy.
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "game_rows.h"
#define KILN_MARKERS_SURFACES_CACHE_ONLY
#include "surfaces.cpp"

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
    const KilnMarkerGameRule a[] = {rule(KILN_MARKER_GAME_HIDE, 5), rule(KILN_MARKER_GAME_RETYPE, 6, 100)};
    const KilnMarkerGameRule b[] = {rule(KILN_MARKER_GAME_SHOW, 5, KILN_MARKER_GAME_VISIBLE)};
    r.set(1, a, 2);
    r.set(2, b, 1);
    auto s = r.get();
    CHECK(s->rules.size() == 2 && s->find(5)->action == KILN_MARKER_GAME_SHOW && s->find(6)->value == 100 && s->show &&
              s->retype && !s->find(7),
          "owners: the newest rule per type (owner 2's SHOW over owner 1's HIDE)");
    r.set(1, a, 2);
    CHECK(r.get()->find(5)->action == KILN_MARKER_GAME_HIDE, "owners: setting again makes it the newest");
    r.drop(1);
    s = r.get();
    CHECK(s->rules.size() == 1 && s->find(5)->action == KILN_MARKER_GAME_SHOW && !s->retype, "owners: a dropped owner's go");
    r.set(2, nullptr, 0);
    CHECK(r.get()->rules.empty() && !r.get()->show, "owners: none left");
    // A setter may have passed the glue's owner check before retirement dropped the rules.
    CHECK(r.set(1, a, 2) == KILN_ERR_REVOKED && r.get()->rules.empty(),
          "owners: a late set cannot reinstall a retired owner's rules");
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

struct FakeContent {
    uint64_t content_gen = 1;
    uint64_t lang_gen = 1;
    uint32_t effective_lang = 1;
    uint32_t lang_state = KILN_CAP_AVAILABLE;
    bool unavailable = false;
    uint32_t text_calls = 0;
    std::map<uint32_t, std::string> texts;
};
static FakeContent* g_fake_content = nullptr;

static KilnResult KILN_CALL fake_content_status(KilnContentStatus* out) {
    out->generation = g_fake_content->content_gen;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_content_lang(KilnContentTextLanguage* out) {
    out->state = g_fake_content->lang_state;
    out->effective = g_fake_content->effective_lang;
    out->selected = g_fake_content->effective_lang;
    out->generation = g_fake_content->lang_gen;
    return KILN_OK;
}
static KilnResult KILN_CALL fake_content_text(uint32_t loca_id, char* buf, size_t cap, size_t* out_len) {
    ++g_fake_content->text_calls;
    if (g_fake_content->unavailable) return KILN_ERR_UNAVAILABLE;
    const auto it = g_fake_content->texts.find(loca_id);
    if (it == g_fake_content->texts.end()) return KILN_ERR_NOT_FOUND;
    const std::string& s = it->second;
    if (out_len) *out_len = s.size();
    if (buf && cap) {
        const size_t n = std::min(cap - 1, s.size());
        std::memcpy(buf, s.data(), n);
        buf[n] = 0;
    }
    return s.size() >= cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

static void test_loca_cache_and_snapshot_republish() {
    FakeContent fc;
    fc.texts[100] = "Ancient Spire";
    g_fake_content = &fc;

    KilnContentApi content{};
    content.header = {sizeof content, KILN_CONTENT_VERSION};
    content.status = &fake_content_status;
    content.text_language = &fake_content_lang;
    content.text = &fake_content_text;

    std::vector<GameRowInfo> raw(3);
    raw[0].type = 10; raw[0].shown_type = 10; raw[0].entity = 1; raw[0].name_loca = 100; raw[0].x = 10.0; raw[0].identity_known = true;
    raw[1].type = 10; raw[1].shown_type = 10; raw[1].entity = 2; raw[1].name_loca = 100; raw[1].x = 20.0; raw[1].identity_known = true;
    raw[2].type = 11; raw[2].shown_type = 11; raw[2].entity = 3; raw[2].name_loca = 200; raw[2].x = 30.0; raw[2].identity_known = true;

    std::string alias11 = "well_plant";
    auto alias_of = [&](uint32_t type) -> std::string_view { return type == 11 ? std::string_view(alias11) : std::string_view{}; };

    detail::GameSnapshotUpdater updater;
    GameRowsSnapshot snap;
    uint64_t step = 0;

    // 1. First publish resolves each unique loca_id once (100 hit + 200 NOT_FOUND cached as "").
    CHECK(updater.update(raw, &content, 1, alias_of, &snap, &step) && step == 1 && fc.text_calls == 2,
          "cache: initial publish resolves unique loca ids once (calls=%u)", fc.text_calls);
    KilnMarkerGameRowDetail details[4]{};
    details[0].size = sizeof details[0];
    uint32_t count = 0;
    uint64_t got_step = 0;
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && count == 3 && got_step == 1 &&
              std::string(details[0].display_name) == "Ancient Spire" &&
              std::string(details[1].display_name) == "Ancient Spire" &&
              std::string(details[2].display_name) == "Well Plant",
          "cache: initial snapshot names resolved correctly");

    // 2. Unchanged SimStep: no republish, zero content->text calls.
    fc.text_calls = 0;
    CHECK(!updater.update(raw, &content, 1, alias_of, &snap, &step) && step == 1 && fc.text_calls == 0,
          "cache: unchanged step skips republish and text lookups");

    // 3. Position change republishes snapshot with zero content->text calls (100% cache hit).
    raw[0].x = 15.0;
    CHECK(updater.update(raw, &content, 1, alias_of, &snap, &step) && step == 2 && fc.text_calls == 0,
          "cache: position update republishes from cache without calling content->text (calls=%u)", fc.text_calls);
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && got_step == 2 && details[0].marker.position.x == 15.0,
          "cache: updated position visible in snapshot");

    // 4. Language change invalidates cache, re-queries unique loca ids, and republishes.
    fc.lang_gen = 2;
    fc.effective_lang = 3;
    fc.texts[100] = "Uralter Turm";
    CHECK(updater.update(raw, &content, 1, alias_of, &snap, &step) && step == 3 && fc.text_calls == 2,
          "cache: language generation change invalidates cache (calls=%u)", fc.text_calls);
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && std::string(details[0].display_name) == "Uralter Turm",
          "cache: translated name published after language change");

    // 5. Content generation change invalidates cache too.
    fc.text_calls = 0;
    fc.content_gen = 2;
    fc.texts[100] = "Custom Spire";
    CHECK(updater.update(raw, &content, 1, alias_of, &snap, &step) && step == 4 && fc.text_calls == 2,
          "cache: content generation change invalidates cache (calls=%u)", fc.text_calls);
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && std::string(details[0].display_name) == "Custom Spire",
          "cache: updated pack text published");

    // 6. Catalog change republishes with updated alias and zero content->text calls.
    fc.text_calls = 0;
    alias11 = "flame_shrine";
    CHECK(updater.update(raw, &content, 2, alias_of, &snap, &step) && step == 5 && fc.text_calls == 0,
          "cache: catalog change republishes without re-querying content->text");
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && std::string(details[2].display_name) == "Flame Shrine",
          "cache: new catalog alias applied");

    // 7. Transient UNAVAILABLE stops after first failing call on the step and retries on the next step without caching.
    updater.clear();
    fc.text_calls = 0;
    fc.unavailable = true;
    CHECK(updater.update(raw, &content, 2, alias_of, &snap, &step) && step == 6 && fc.text_calls == 1,
          "cache: UNAVAILABLE short-circuits remaining rows on the same step (calls=%u)", fc.text_calls);
    fc.unavailable = false;
    fc.text_calls = 0;
    CHECK(updater.update(raw, &content, 2, alias_of, &snap, &step) && step == 7 && fc.text_calls == 2,
          "cache: transient UNAVAILABLE was not cached and recovers next step (calls=%u)", fc.text_calls);
    CHECK(snap.copy_detail(details, 4, &count, &got_step) == KILN_OK && std::string(details[0].display_name) == "Custom Spire",
          "cache: recovered text published after UNAVAILABLE");

    // 8. Steady state again after recovery.
    fc.text_calls = 0;
    CHECK(!updater.update(raw, &content, 2, alias_of, &snap, &step) && step == 7 && fc.text_calls == 0,
          "cache: steady state resumes after recovery");

    g_fake_content = nullptr;
}

// v5: the rules for single markers on the rows the type rules keep (marker_rules_test.cpp has the matching itself).
static void test_marker_rules() {
    MapLayout l = layout();
    l.label = 0x50;
    l.label_hash = 0x60;
    l.color = 0x80;
    MarkerRules rules;
    MarkerTitles titles;
    MarkerRulePass marks;
    const auto on = [](uint32_t entity, uint32_t look) {
        KilnMarkerRule r{};
        r.size = sizeof r;
        r.match = KILN_MARKER_MATCH_ENTITY;
        r.look = look;
        r.entity = entity;
        r.opacity = r.scale = 1;
        return r;
    };
    const auto set = [&](std::vector<KilnMarkerRule> list) {
        uint32_t untitled = 0;
        rules.set(1, 0, list.data(), static_cast<uint32_t>(list.size()), &titles, &untitled);
        marks.use(rules.get());
    };
    std::vector<uint8_t> d(16 * 0xa0), fresh(16 * 0xa0);
    for (uint32_t i = 0; i < 4; ++i) put(fresh, i, 10 + i, KILN_MARKER_GAME_VISIBLE, 0, i);  // entities 110 to 113
    put(fresh, 4, 500, 2, 0, 9);                                                            // one of kiln.markers' own
    d = fresh;
    RuleSet types;
    GameRowPass pass;
    uint64_t kept = 0;
    bool changed = false;
    const auto step = [&] { return pass.apply(d.data(), 4, 5, l, kTag, types, kVisibility, &kept, &changed, &marks); };
    CHECK(step() == 5 && kept == 4 && std::memcmp(d.data(), fresh.data(), d.size()) == 0, "marker rules: none, nothing changes");

    KilnMarkerRule named = on(112, KILN_MARKER_LOOK_TITLE | KILN_MARKER_LOOK_COLOR);
    std::snprintf(named.title, sizeof named.title, "Cleared");
    named.rgba = 0xff0000ffu;
    set({on(110, KILN_MARKER_LOOK_HIDE), named});
    CHECK(step() == 4 && kept == 3 && changed, "marker rules: one marker is hidden, the others stay");
    CHECK(type_at(d, 0) == 11 && type_at(d, 1) == 12 && type_at(d, 2) == 13 && type_at(d, 3) == 500, "marker rules: the rows move up");
    const uint8_t* e = d.data() + 0xa0;
    const char* text = nullptr;
    uint64_t len = 0, hash = 0;
    std::memcpy(&text, e + 0x50, 8);
    std::memcpy(&len, e + 0x58, 8);
    std::memcpy(&hash, e + 0x60, 8);
    CHECK(len == 7 && text && std::string(text, len) == "Cleared" && hash == label_hash("Cleared", 7), "marker rules: the title is in the entry");
    CHECK(e[0x80] == nearest_pin_color(0xff0000ffu) && e[0x80] != 0 && d[0x80] == 0, "marker rules: the pin's colour is, too");
    CHECK(marks.slots().size() >= 3 && !marks.slots()[0] && marks.slots()[1] && !marks.slots()[2], "marker rules: the draw finds the look by the slot");
    CHECK(pass.info().size() == 4 && pass.info()[0].flags == KILN_MARKER_GAME_ROW_REMOVED && pass.info()[2].type == 12, "marker rules: the read has every row");
    std::vector<KilnMarkerRuleHit> hits;
    marks.collect(&hits);
    CHECK(hits.size() == 2 && hits[0].entity == 110 && hits[1].entity == 112 && hits[1].row == 2, "marker rules: whose rule shows");

    // the game refilled its list: the same result, and the map need not look again
    d = fresh;
    CHECK(step() == 4 && !changed, "marker rules: the same rows and rules change nothing new");
    std::snprintf(named.title, sizeof named.title, "Open");
    set({named});
    d = fresh;
    CHECK(step() == 5 && changed, "marker rules: another title makes the map look again");
    set({});
    d = fresh;
    CHECK(step() == 5 && changed && std::memcmp(d.data(), fresh.data(), 5 * 0xa0) == 0, "marker rules: gone, the game's own rows are back");

    // a type rule first: what it hides has no look, what it draws as another type keeps the game's type for the match
    KilnMarkerRule by_type = on(0, KILN_MARKER_LOOK_FADE);
    by_type.match = KILN_MARKER_MATCH_TYPE;
    by_type.type = 11;
    set({by_type, on(110, KILN_MARKER_LOOK_FADE)});
    types.rules = {GameRule{10, KILN_MARKER_GAME_HIDE, 0}, GameRule{11, KILN_MARKER_GAME_RETYPE, 100}};
    d = fresh;
    CHECK(step() == 4 && type_at(d, 0) == 100 && marks.slots()[0] && !marks.slots()[1], "marker rules: after the type rules, by the game's type");
    marks.collect(&hits);
    CHECK(hits.size() == 1 && hits[0].type == 11, "marker rules: a hidden row has no hit");

    // Keep the very same rule set. The entry's slot can be reused by a row a type rule hides.
    d = fresh;
    put(d, 1, 10, KILN_MARKER_GAME_VISIBLE, 0, 1);
    CHECK(step() == 3, "marker rules: both hidden by type");
    marks.collect(&hits);
    CHECK(hits.empty(), "marker rules: no hits left over from a skipped slot");
    d = fresh;
    CHECK(step() == 4, "marker rules: the original row returns");
    marks.collect(&hits);
    CHECK(hits.size() == 1 && hits[0].type == 11, "marker rules: its hit returns");
}

int main() {
    test_checks();
    test_owners();
    test_apply();
    test_marker_rules();
    test_translation_and_refresh();
    test_loca_cache_and_snapshot_republish();
    std::printf("game_rows_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
