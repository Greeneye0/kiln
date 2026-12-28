// SPDX-License-Identifier: MIT
// Host tests of a mod's own marker kinds (marker_kinds.cpp; kiln.markers.map v5, GitHub issue 453): what add takes, the
// type id of a key, the record made from the base type, the rows in the map filter's list next to the game's, the
// player's clicks there (which never reach the game's list of hidden types), callbacks, owners that go, and what is said
// when the build was not measured.
#include <algorithm>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

#include "check.h"
#include "gate_fake.h"
#include "marker_kinds.h"

#include "game_functions/markers.g.h"

using namespace kmk;
using gate_fake::G;
namespace gf = kiln::gate::functions;

static Catalog g_catalog;

static void catalog_row(uint32_t id, uint32_t surfaces, uint8_t category) {
    IconRow r;
    r.id = id;
    r.surfaces = surfaces;
    std::memset(r.image, static_cast<int>(id), 16);
    r.record.fill(0);
    std::memcpy(r.record.data() + TypeField::id, &id, 4);
    std::memset(r.record.data() + TypeField::icon, static_cast<int>(id), 16);
    r.record[TypeField::category] = category;
    r.record[TypeField::filterable] = 1;
    const float size = 32;
    std::memcpy(r.record.data() + TypeField::display_size, &size, 4);
    g_catalog.rows.push_back(r);
}

static KilnMarkerKind kind(const char* key, uint32_t flags = KILN_MARKER_KIND_IN_FILTER) {
    KilnMarkerKind k{};
    k.size = sizeof k;
    k.base = 10;
    k.flags = flags;
    k.scale = 1;
    k.on = 1;
    std::snprintf(k.key, sizeof k.key, "%s", key);
    std::snprintf(k.name, sizeof k.name, "Kind %s", key);
    return k;
}

static void test_add() {
    kmk_test::begin();
    // The game has types without pictures. A kind cannot borrow one of those ids either.
    const uint32_t taken = kind_type_id("mod:other", {});
    const auto read = [](const uint8_t*, uint32_t type, size_t, std::vector<uint8_t>* b, void* ctx) {
        auto word = [&](size_t at, uint32_t value) { std::memcpy(b->data() + at, &value, 4); };
        if (type == kRegistryType) {
            b->assign(32 + 2 * kTypeRecordSize, 0);
            word(8, 16); word(12, 2); word(16, 16); word(20, 2);
            word(24, 10); word(28, *static_cast<const uint32_t*>(ctx));
            word(32 + TypeField::id, 10); word(32 + TypeField::icon, 1);
            word(32 + kTypeRecordSize + TypeField::id, *static_cast<const uint32_t*>(ctx));
        } else {
            b->assign(57, 0);
            word(32, 24); word(36, 1);
            b->back() = 'x';
        }
        return true;
    };
    std::string why;
    uint32_t reserved = taken, other = 0;
    const auto catalog = read_catalog(read, &reserved, &why);
    Kinds collision;
    CHECK(catalog && collision.add(1, kind("mod:other"), *catalog, &other) == KILN_OK && other && other != taken);
    Kinds kinds;
    uint32_t type = 9;
    const auto rc = [&](auto change) {
        KilnMarkerKind k = kind("mod:nest");
        change(k);
        return kinds.add(1, k, g_catalog, &type);
    };
    CHECK_EQ(kinds.add(0, kind("a"), g_catalog, &type), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.size = 8; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.key[0] = 0; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { std::memset(k.name, 'x', sizeof k.name); }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.name[1] = '\n'; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.scale = 0; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.scale = std::nanf(""); }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.category = 5; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.base = 11; }), KILN_ERR_INVALID_ARGUMENT);  // a type the catalog does not have
    CHECK_EQ(rc([](auto& k) { k.base = 30; }), KILN_ERR_INVALID_ARGUMENT);  // one that is not for the map
    CHECK_EQ(rc([](auto& k) { k.flags = KILN_MARKER_KIND_IMAGE; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK_EQ(rc([](auto& k) { k.flags = KILN_MARKER_KIND_LISTED; }), KILN_ERR_INVALID_ARGUMENT);
    CHECK(type == 0 && !kinds.any());
    CHECK_EQ(rc([](auto&) {}), KILN_OK);
    const uint32_t nest = type;
    CHECK(nest && nest == kind_type_id("mod:nest", {}) && kinds.has(nest) && kinds.base_of(nest) == 10);
    CHECK(kind_type_id("mod:nest", {nest}) != nest && kind_type_id("mod:nest", {nest}) != 0);

    // again: the same type, the player's choice stays
    CHECK_EQ(kinds.set_on(nest, false, true), KILN_OK);
    CHECK_EQ(rc([](auto& k) { k.scale = 2; }), KILN_OK);
    CHECK(type == nest);
    KilnMarkerKind out[2]{};
    uint32_t n = 0;
    CHECK_EQ(kinds.copy(out, 2, &n), KILN_ERR_INVALID_ARGUMENT);
    out[0].size = sizeof out[0];
    CHECK_EQ(kinds.copy(out, 2, &n), KILN_OK);
    CHECK(n == 1 && out[0].type == nest && out[0].on == 0 && out[0].scale == 2 && out[0].owner == 1 && std::string(out[0].key) == "mod:nest" &&
          std::string(out[0].name) == "Kind mod:nest");
    CHECK_EQ(kinds.add(2, kind("mod:nest"), g_catalog, &type), KILN_ERR_INVALID_ARGUMENT);  // another owner's
    CHECK_EQ(kinds.remove(2, nest), KILN_ERR_NOT_FOUND);

    for (uint32_t i = 1; i < KILN_MARKERS_MAP_KINDS_MAX; ++i) CHECK_EQ(kinds.add(2, kind(("k" + std::to_string(i)).c_str()), g_catalog, &type), KILN_OK);
    CHECK_EQ(kinds.add(2, kind("one more"), g_catalog, &type), KILN_ERR_INVALID_ARGUMENT);
    // Measure the fallback itself. A successful game lookup never enters it. No timing threshold.
    const auto start = std::chrono::steady_clock::now();
    size_t hits = 0;
    for (unsigned frame = 0; frame < 100; ++frame)
        for (unsigned i = 0; i < 3700; ++i) hits += kinds.lookup(nest) != nullptr;
    const auto elapsed = std::chrono::steady_clock::now() - start;
    CHECK_EQ(hits, 370000u);
    std::printf("markers-test: MEASURE 3700 kind record lookups without dispatch: %.1f us/frame\n",
                std::chrono::duration<double, std::micro>(elapsed).count() / 100);
    kinds.drop(2);
    CHECK_EQ(kinds.get()->kinds.size(), 1u);
    CHECK_EQ(kinds.add(2, kind("k1"), g_catalog, &type), KILN_ERR_REVOKED);
    CHECK_EQ(kinds.remove(1, nest), KILN_OK);
    CHECK(!kinds.any() && !kinds.has(nest) && kinds.base_of(nest) == 10);
    CHECK(kinds.get()->record(nest) && !kinds.get()->find(nest));  // the map may still hold its record
    kmk_test::end("what a kind may be, its type and its owner");
}

static void test_record() {
    kmk_test::begin();
    Kind k;
    k.type = 0x01020304u;
    k.flags = KILN_MARKER_KIND_IMAGE | KILN_MARKER_KIND_DOT | KILN_MARKER_KIND_ABOVE_FOG;
    k.image.fill(7);
    k.rgba = 0x10203040u;
    k.scale = 0.5f;
    k.category = 3;
    const TypeRecord base = g_catalog.rows[0].record;
    const TypeRecord r = kind_record(k, base);
    uint32_t id = 0, dot = 0;
    float size = 0;
    std::memcpy(&id, r.data() + TypeField::id, 4);
    std::memcpy(&dot, r.data() + TypeField::dot, 4);
    std::memcpy(&size, r.data() + TypeField::display_size, 4);
    CHECK(id == k.type && dot == 0xff302010u && size == 16);
    CHECK(r[TypeField::icon] == 7 && r[TypeField::muted_icon + 15] == 7 && r[TypeField::category] == 3 && r[TypeField::above_fog] == 1 &&
          r[TypeField::filterable] == 0);
    k.flags = KILN_MARKER_KIND_IN_FILTER;
    k.category = 0;
    k.scale = 1;
    TypeRecord same = kind_record(k, base);
    std::memcpy(same.data() + TypeField::id, base.data() + TypeField::id, 4);
    CHECK(same == base);
    kmk_test::end("a kind's record is its base type's with what the kind says");
}

struct Ui {
    static constexpr size_t kList = 64;
    uint8_t bytes[kList + 40 * 8 + 64]{};
    FilterLayout layout{kList, kList + 40 * 8, 40, 4, 5};
    void add(uint32_t type, uint8_t category, uint8_t on = 1) {
        uint8_t* e = bytes + kList + size_t{count()} * 8;
        std::memcpy(e, &type, 4);
        e[4] = category;
        e[5] = on;
        ++bytes[layout.count];
    }
    uint8_t count() const { return bytes[layout.count]; }
    std::vector<uint32_t> types() const {
        std::vector<uint32_t> t(count());
        for (size_t i = 0; i < t.size(); ++i) std::memcpy(&t[i], bytes + kList + i * 8, 4);
        return t;
    }
    uint8_t on(uint32_t type) const {
        for (size_t i = 0; i < count(); ++i)
            if (types()[i] == type) return bytes[kList + i * 8 + 5];
        return 9;
    }
};

static void test_filter() {
    kmk_test::begin();
    Kinds kinds;
    uint32_t a = 0, b = 0, c = 0;
    KilnMarkerKind second = kind("b");
    second.category = 1;
    second.on = 0;
    kinds.add(1, kind("a"), g_catalog, &a);  // the base type's category, 2
    kinds.add(1, second, g_catalog, &b);
    kinds.add(1, kind("c", 0), g_catalog, &c);  // not in the filter
    Ui ui;
    ui.add(100, 1);
    ui.add(101, 2, 0);
    ui.add(102, 3);
    std::vector<uint32_t> put;
    uint32_t left = 9;
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Changed);
    CHECK(left == 0 && ui.types() == std::vector<uint32_t>({100, b, 101, a, 102}));
    CHECK(ui.on(a) == 1 && ui.on(b) == 0 && ui.on(101) == 0 && ui.on(102) == 1);
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Same);
    kinds.set_on(b, true, false);
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Changed && ui.on(b) == 1);
    ui.bytes[ui.layout.count] = 0;  // the game built its list anew
    ui.add(100, 1);
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Changed);
    CHECK(ui.types() == std::vector<uint32_t>({100, b, a}));
    kinds.remove(1, a);
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Changed && ui.types() == std::vector<uint32_t>({100, b}));
    kinds.drop(1);
    CHECK(sync_filter(ui.bytes, ui.layout, *kinds.get(), &put, &left) == FilterState::Changed && ui.types() == std::vector<uint32_t>({100}));
    CHECK(put.empty());

    Kinds full;
    for (int i = 0; i < 3; ++i) full.add(i + 1, kind(("f" + std::to_string(i)).c_str()), g_catalog, &a);
    Ui tight;
    for (uint32_t i = 0; i < 38; ++i) tight.add(200 + i, 1);
    CHECK(sync_filter(tight.bytes, tight.layout, *full.get(), &put, &left) == FilterState::Changed && left == 1 && tight.count() == 40);
    CHECK(tight.bytes[tight.layout.count + 1] == 0);
    full.set_listed(put);
    const auto before_solo = full.get();
    full.solo(200);
    for (const auto& k : before_solo->kinds) {
        const bool listed = std::find(put.begin(), put.end(), k.type) != put.end();
        CHECK(full.get()->find(k.type)->on == !listed);
    }
    tight.bytes[tight.layout.count] = 41;
    const std::vector<uint8_t> was(std::begin(tight.bytes), std::end(tight.bytes));
    CHECK(sync_filter(tight.bytes, tight.layout, *full.get(), &put, &left) == FilterState::Refused);
    CHECK(std::equal(was.begin(), was.end(), tight.bytes));
    kmk_test::end("the kinds stand in the filter's list next to the game's");
}

struct Call {
    uint32_t type, on, by_player;
    bool operator==(const Call&) const = default;
};
static std::vector<Call> g_calls;
static void KILN_CALL on_change(uint32_t type, uint32_t on, uint32_t by_player, void*) { g_calls.push_back({type, on, by_player}); }

static std::vector<std::string> g_game;  // what the game's own filter functions were called for
static uint8_t g_known[80];

static void a_build() {
    G.features = {"qualified/markers.types"};
    G.constants = {{"markers/filter.list", Ui::kList}, {"markers/filter.count", Ui::kList + 320}, {"markers/filter.capacity", 40},
                   {"markers/filter.category", 4}, {"markers/filter.on", 5}, {"markers/type.size", 80}, {"markers/type.id", 0x10},
                   {"markers/type.category", 0x14}, {"markers/type.filterable", 0x17}, {"markers/type.custom", 0x19},
                   {"markers/type.icon", 0x1c}, {"markers/type.muted_icon", 0x2c}, {"markers/type.dot", 0x48}};
    G.functions[gf::markers::typeRecord::kStableId] = [](KilnCallFrame* f) {
        f->rax = static_cast<uint32_t>(f->gpr[0]) == 10 ? reinterpret_cast<uint64_t>(g_known) : 0;
    };
    G.functions[gf::markers::typeFilterSet::kStableId] = [](KilnCallFrame* f) {
        g_game.push_back("set " + std::to_string(static_cast<uint32_t>(f->gpr[1])));
    };
    G.functions[gf::markers::typeFilterSolo::kStableId] = [](KilnCallFrame*) { g_game.push_back("solo"); };
    G.functions[gf::markers::typeFilterReset::kStableId] = [](KilnCallFrame*) { g_game.push_back("reset"); };
}

static void test_glue() {
    kmk_test::begin();
    a_build();
    marker_kinds_setup();
    CHECK(marker_kinds_on() && !marker_kinds_wanted());
    Ui ui;
    ui.add(10, 1);
    CHECK(!marker_kinds_step(ui.bytes) && G.subs.empty());  // no kind: the game is not hooked

    uint32_t a = 0, b = 0;
    KilnMarkerKind blue = kind("glue:a");
    CHECK_EQ(marker_kinds().add(5, blue, g_catalog, &a), KILN_OK);
    CHECK_EQ(marker_kinds().add(5, kind("glue:b"), g_catalog, &b), KILN_OK);
    CHECK_EQ(marker_kinds().subscribe(5, &on_change, nullptr), KILN_OK);
    CHECK(marker_kinds_wanted() && marker_kinds_step(ui.bytes));
    CHECK_EQ(G.subs.size(), 4u);
    CHECK(ui.count() == 3 && !marker_kinds_step(ui.bytes));
    KilnMarkerKind out[2]{};
    out[0].size = sizeof out[0];
    uint32_t n = 0;
    CHECK(marker_kinds().copy(out, 2, &n) == KILN_OK && n == 2 && (out[0].flags & KILN_MARKER_KIND_LISTED));

    const auto record = [](uint32_t type) { return static_cast<uint8_t*>(gf::markers::typeRecord::invoke_for_test(type, nullptr).value); };
    uint32_t id = 0;
    if (const uint8_t* r = record(a)) std::memcpy(&id, r + TypeField::id, 4);
    CHECK(id == a && record(10) == g_known && !record(11) && !record(0));
    // A draw can retain the answer while the next step replaces the kind.
    const uint8_t* old = record(a);
    blue.scale = 2;
    CHECK_EQ(marker_kinds().add(5, blue, g_catalog, &a), KILN_OK);
    CHECK(marker_kinds_step(ui.bytes) && record(a) != old);
    float size = 0;
    if (old) std::memcpy(&size, old + TypeField::display_size, 4);
    CHECK(size == 32);

    // the player's clicks: a kind's never reaches the game's list of hidden types
    (void)gf::markers::typeFilterSet::invoke_for_test(nullptr, a, uint8_t{1});
    (void)gf::markers::typeFilterSet::invoke_for_test(nullptr, 10u, uint8_t{1});
    CHECK(g_game == std::vector<std::string>{"set 10"});
    CHECK(marker_kinds_step(ui.bytes) && ui.on(a) == 0 && ui.on(b) == 1);
    CHECK(g_calls.empty());
    marker_kinds().deliver();
    CHECK(g_calls == std::vector<Call>({{a, 0, 1}}));
    (void)gf::markers::typeFilterSolo::invoke_for_test(nullptr, a);
    marker_kinds_step(ui.bytes);
    CHECK(ui.on(a) == 1 && ui.on(b) == 0);
    (void)gf::markers::typeFilterReset::invoke_for_test(nullptr);
    marker_kinds_step(ui.bytes);
    CHECK(ui.on(a) == 1 && ui.on(b) == 1);
    (void)gf::markers::typeFilterSolo::invoke_for_test(nullptr, 10u);  // only a type of the game's
    marker_kinds().deliver();
    CHECK(g_game == std::vector<std::string>({"set 10", "solo", "reset", "solo"}));
    CHECK(g_calls.size() == 1 + 2 + 1 + 2 && g_calls.back().on == 0);

    // the mod goes: its rows leave the list, its callback is not called, a late click changes nothing
    marker_kinds().set_on(b, true, false);
    marker_kinds().drop(5);
    g_calls.clear();
    marker_kinds().deliver();
    CHECK(g_calls.empty());
    CHECK(marker_kinds_wanted() && marker_kinds_step(ui.bytes) && ui.count() == 1 && !marker_kinds_wanted());
    CHECK(record(a) != nullptr);  // an icon the map still draws in this frame
    (void)gf::markers::typeFilterSet::invoke_for_test(nullptr, a, uint8_t{1});
    CHECK_EQ(g_game.size(), 4u);
    (void)gf::markers::typeFilterSolo::invoke_for_test(nullptr, a);
    CHECK_EQ(g_game.size(), 4u);  // a late solo must not hide every game type

    // a list that does not look as measured
    CHECK_EQ(marker_kinds().add(6, kind("glue:c"), g_catalog, &a), KILN_OK);
    ui.bytes[ui.layout.count] = 77;
    CHECK(marker_kinds_step(ui.bytes) && !marker_kinds_on() && ui.count() == 77);
    CHECK(g_reports["markers.types"].reason == KILN_CAP_REASON_FAULTED && !marker_kinds_wanted());
    gate_fake::stop();
    kmk_test::end("the game knows the kinds while they are there");
}

static void test_builds() {
    kmk_test::begin();
    for (const char* missing : {"markers/filter.list", "markers/type.dot"}) {
        a_build();
        G.constants.erase(missing);
        marker_kinds_setup();
        CHECK(!marker_kinds_on() && g_reports["markers.types"].reason == KILN_CAP_REASON_SYMBOL_MISSING);
    }
    for (const char* other : {"markers/filter.count", "markers/type.icon", "markers/filter.category"}) {
        a_build();
        G.constants[other] += 1;
        marker_kinds_setup();
        CHECK(!marker_kinds_on() && g_reports["markers.types"].reason == KILN_CAP_REASON_FAULTED);
    }
    a_build();
    G.functions.erase(gf::markers::typeFilterSolo::kStableId);
    marker_kinds_setup();
    CHECK(!marker_kinds_on());
    kmk_test::end("off with a reason on a build it was not measured on");
}

int main() {
    catalog_row(10, KILN_MARKER_MAP, 2);
    catalog_row(30, 0, 2);
    gate_fake::start();
    test_add();
    test_record();
    test_filter();
    test_glue();
    test_builds();
    gate_fake::stop();
    return kmk_test::finish("marker_kinds_test");
}
