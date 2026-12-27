// SPDX-License-Identifier: MIT
// Host tests of one marker's look at the game's map icon draw (marker_looks.cpp; kiln.markers.map v5, GitHub issue 453):
// the table by the entry's address, what a draw gets and that all of it is put back (also when the draw throws or draws
// again inside itself), the opacity pushed and popped around it, when the hook goes in, what is said when it cannot, and
// what a lookup costs.
#include <chrono>
#include <cstdio>
#include <cstring>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#include "check.h"
#include "gate_fake.h"
#include "marker_looks.h"

#include "game_functions/markers.g.h"
#include "game_functions/ui.g.h"

using namespace kmk;
using gate_fake::G;
namespace gf = kiln::gate::functions;

constexpr uint32_t kEntry = 0xa0;
alignas(8) static uint8_t g_list[4 * kEntry];

static bool picture(uint32_t type, std::array<uint8_t, 16>* image, void*) {
    if (type == 0xdead) return false;
    image->fill(static_cast<uint8_t>(type));
    return true;
}

// A draw item as the measured build has it, with the chain to the UI context.
struct Item {
    alignas(8) uint8_t bytes[0x60]{};
    alignas(8) uint8_t record[0x50]{};
    alignas(8) uint8_t scope[0x10]{}, node[0x60]{}, owner[0x20]{};
    int ctx = 0;
    Item() {
        const auto at = [](uint8_t* p, const void* v) { std::memcpy(p, &v, 8); };
        at(bytes, record);
        at(bytes + 8, scope);
        at(scope + 8, node);
        at(node + 0x50, owner);
        at(owner + 0x18, &ctx);
        std::memset(bytes + 0x30, 0xaa, 16);
        const float size = 20;
        std::memcpy(bytes + 0x40, &size, 4);
        record[0x48] = 1;
    }
};

struct Seen {
    uint8_t icon = 0, custom = 0;
    float size = 0, opacity = 1;
    uint32_t dot = 0;
};
static std::vector<float> g_opacity;  // the context's, innermost last
static std::vector<const void*> g_ctx;
static std::vector<Seen> g_seen;
static std::function<void()> g_inside;

static void draw(KilnCallFrame* f) {
    const auto* item = reinterpret_cast<const uint8_t*>(f->gpr[2]);
    Seen s;
    s.icon = item[0x30];
    std::memcpy(&s.size, item + 0x40, 4);
    const uint8_t* record = nullptr;
    std::memcpy(&record, item, 8);
    s.custom = record[0x19];
    std::memcpy(&s.dot, record + 0x48, 4);
    s.opacity = g_opacity.empty() ? 1 : g_opacity.back();
    g_seen.push_back(s);
    if (g_inside) {
        const auto inside = std::move(g_inside);
        g_inside = nullptr;
        inside();
    }
}
static Seen drawn(const void* entry, Item& item) {
    g_seen.clear();
    (void)gf::markers::mapIconDraw::invoke_for_test(nullptr, entry, item.bytes);
    return g_seen.empty() ? Seen{} : g_seen.front();
}

static void a_build() {
    G.features = {"qualified/markers.marker_looks"};
    G.constants = {{"markers/item.record", 0}, {"markers/item.scope", 8},   {"markers/item.icon", 0x30}, {"markers/item.size", 0x40},
                   {"markers/type.custom", 0x19}, {"markers/type.dot", 0x48}, {"markers/type.size", 0x50},  {"ui/scope.node", 8},
                   {"ui/node.owner", 0x50},    {"ui/owner.ctx", 0x18}};
    G.functions[gf::markers::mapIconDraw::kStableId] = &draw;
    G.functions[gf::ui::opacityPush::kStableId] = [](KilnCallFrame* f) {
        float v = 0;
        std::memcpy(&v, f->xmm[1], 4);
        g_ctx.push_back(reinterpret_cast<const void*>(f->gpr[0]));
        g_opacity.push_back(v);
    };
    G.functions[gf::ui::opacityPop::kStableId] = [](KilnCallFrame* f) {
        CHECK(!g_ctx.empty() && g_ctx.back() == reinterpret_cast<const void*>(f->gpr[0]));
        if (!g_ctx.empty()) g_ctx.pop_back(), g_opacity.pop_back();
    };
}

static MarkerRule g_icon, g_image, g_keep, g_color;
static MarkerLook g_a, g_b, g_c;
static void publish() {
    g_icon.look = KILN_MARKER_LOOK_ICON, g_icon.icon = 0x11;
    g_image.look = KILN_MARKER_LOOK_IMAGE, g_image.image.fill(0x22);
    g_keep.look = KILN_MARKER_LOOK_KEEP_ICON;
    g_color.rgba = 0x10203080u;
    g_a = {}, g_b = {}, g_c = {};
    g_a.look = KILN_MARKER_LOOK_ICON | KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_SIZE;
    g_a.picture = &g_icon, g_a.opacity = 0.5f, g_a.scale = 2;
    g_b.look = KILN_MARKER_LOOK_IMAGE | KILN_MARKER_LOOK_COLOR;
    g_b.picture = &g_image, g_b.color = &g_color;
    g_c.look = KILN_MARKER_LOOK_KEEP_ICON;
    g_c.picture = &g_keep;
    draw_looks().publish(g_list, kEntry, {&g_a, nullptr, &g_b, &g_c}, {1, 2, 3, 0x33}, &picture, nullptr);
}

static void test_table() {
    kmk_test::begin();
    DrawLooks t;
    CHECK(!t.any() && !t.find(g_list));
    MarkerLook title;
    title.look = KILN_MARKER_LOOK_TITLE;  // the list's: nothing for the draw
    MarkerLook same;
    same.look = KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_SIZE;  // the game's own look
    MarkerRule lost;
    lost.look = KILN_MARKER_LOOK_ICON, lost.icon = 0xdead;
    MarkerLook none;
    none.look = KILN_MARKER_LOOK_ICON, none.picture = &lost;
    t.publish(g_list, kEntry, {&title, &same, &none, nullptr}, {1, 1, 1, 1}, &picture, nullptr);
    CHECK(!t.any());
    MarkerLook big;
    big.look = KILN_MARKER_LOOK_SIZE, big.scale = 3;
    t.publish(g_list, kEntry, {nullptr, &big, nullptr, nullptr}, {1, 1, 1, 1}, &picture, nullptr);
    CHECK(t.any() && t.count() == 1);
    CHECK(!t.find(g_list) && t.find(g_list + kEntry) && t.find(g_list + kEntry)->scale == 3);
    CHECK(!t.find(g_list + kEntry + 8));  // not an entry's start
    CHECK(!t.find(g_list + 4 * kEntry) && !t.find(nullptr) && !t.find(g_list - kEntry));
    t.clear();
    CHECK(!t.find(g_list + kEntry));
    kmk_test::end("the table finds an entry by its address");
}

static void test_draw() {
    kmk_test::begin();
    a_build();
    marker_looks_setup();
    CHECK(marker_looks_on() && g_reports["markers.marker_looks"].state == KILN_CAP_AVAILABLE);
    marker_looks_step();
    CHECK(G.subs.empty());  // no rule changes a look: the game is not hooked
    publish();
    marker_looks_step();
    marker_looks_step();
    CHECK_EQ(G.subs.size(), 2u);

    Item item;
    uint8_t before[sizeof item.bytes];
    std::memcpy(before, item.bytes, sizeof before);
    const auto back = [&] { return std::memcmp(item.bytes, before, sizeof before) == 0 && g_opacity.empty(); };
    Seen s = drawn(g_list, item);
    CHECK(s.icon == 0x11 && s.size == 40 && s.opacity == 0.5f && s.custom == 0 && back());
    s = drawn(g_list + kEntry, item);
    CHECK(s.icon == 0xaa && s.size == 20 && s.opacity == 1 && back());
    s = drawn(g_list + 2 * kEntry, item);
    CHECK(s.icon == 0x22 && s.custom == 1 && s.dot == 0xff302010u && s.size == 20 && back());
    CHECK(item.record[0x19] == 0 && item.record[0x48] == 1);  // the game's record is untouched
    std::thread other([&] {
        Item unrelated;
        CHECK(drawn(g_list, unrelated).icon == 0xaa);  // no other thread may consult the step's mutable slots
    });
    other.join();
    s = drawn(g_list + 3 * kEntry, item);
    CHECK(s.icon == 0x33 && back());

    // a draw inside a draw, one of them without a look
    Item inner;
    uint8_t inner_before[sizeof inner.bytes];
    std::memcpy(inner_before, inner.bytes, sizeof inner_before);
    g_inside = [&] {
        (void)gf::markers::mapIconDraw::invoke_for_test(nullptr, g_list + kEntry, inner.bytes);
        g_inside = [&] { throw std::runtime_error("the draw threw"); };
        try {
            KilnCallFrame f{};
            f.gpr[1] = reinterpret_cast<uint64_t>(g_list + 2 * kEntry);
            f.gpr[2] = reinterpret_cast<uint64_t>(inner.bytes);
            gate_fake::dispatch(gf::markers::mapIconDraw::kStableId, &f, 0);
            CHECK(false);
        } catch (const std::runtime_error&) {
        }
        CHECK(item.bytes[0x30] == 0x11);  // the outer draw still has its picture
    };
    s = drawn(g_list, item);
    CHECK_EQ(g_seen.size(), 3u);
    CHECK(back() && std::memcmp(inner.bytes, inner_before, sizeof inner_before) == 0);

    draw_looks().clear();
    CHECK(drawn(g_list, item).icon == 0xaa && back());
    kmk_test::end("a draw gets the look, and everything is put back");
}

static void test_fault() {
    kmk_test::begin();
    publish();
    gate_fake::fault(gf::markers::mapIconDraw::kStableId);
    CHECK(!marker_looks_on() && g_reports["markers.marker_looks"].reason == KILN_CAP_REASON_FAULTED);
    Item item;
    CHECK(drawn(g_list, item).icon == 0xaa && g_opacity.empty());
    gate_fake::stop();
    for (const char* missing : {"markers/item.icon", "ui/owner.ctx", "markers/type.dot"}) {
        a_build();
        G.constants.erase(missing);
        marker_looks_setup();
        CHECK(!marker_looks_on() && g_reports["markers.marker_looks"].reason == KILN_CAP_REASON_SYMBOL_MISSING);
    }
    a_build();
    G.features.clear();
    marker_looks_setup();
    CHECK(!marker_looks_on());
    a_build();
    G.constants["markers/type.size"] = 0x400;
    marker_looks_setup();
    CHECK(!marker_looks_on() && g_reports["markers.marker_looks"].reason == KILN_CAP_REASON_FAULTED);
    kmk_test::end("off with a reason: a fault, a build it was not measured on");
}

static void measure() {
    std::vector<uint8_t> list(1024 * kEntry);
    std::vector<const MarkerLook*> slots(1024);
    std::vector<uint32_t> types(1024, 9);
    MarkerLook big;
    big.look = KILN_MARKER_LOOK_SIZE, big.scale = 3;
    for (size_t i = 0; i < slots.size(); i += 2) slots[i] = &big;
    DrawLooks t;
    using clock = std::chrono::steady_clock;
    const auto a = clock::now();
    for (int i = 0; i < 100; ++i) t.publish(list.data(), kEntry, slots, types, &picture, nullptr);
    const auto b = clock::now();
    size_t found = 0;
    constexpr int kLookups = 3700 * 1000;
    for (int i = 0; i < kLookups; ++i) found += t.find(list.data() + static_cast<size_t>(i * 7 % 1024) * kEntry) != nullptr;
    const auto c = clock::now();
    CHECK(found > 0);
    std::printf("markers-test: MEASURE %.1f us to fill the table of 1024 rows, %.2f ns a lookup\n",
                std::chrono::duration<double, std::micro>(b - a).count() / 100, std::chrono::duration<double, std::nano>(c - b).count() / kLookups);
}

int main() {
    gate_fake::start();
    test_table();
    test_draw();
    test_fault();
    measure();
    gate_fake::stop();
    return kmk_test::finish("marker_looks_test");
}
