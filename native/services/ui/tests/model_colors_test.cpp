// SPDX-License-Identifier: MIT
// Host unit tests for kiln.render's model colours (model_colors_core.h): the two instance words, who of the owners
// shows, the easing and the beat, the table the upload tap reads and the instances that are marked.
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <limits>
#include <map>
#include <set>
#include <thread>
#include <unordered_map>
#include <vector>

#include "model_colors_core.h"

using namespace kui::mcolor;

namespace {

int g_checks = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++g_checks;                                                              \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            std::abort();                                                        \
        }                                                                        \
    } while (0)

KilnRenderModelColors colors(KilnEntity e, float gr, float gg, float gb, float tr = 1.f, float tg = 1.f, float tb = 1.f) {
    KilnRenderModelColors c{};
    c.size = sizeof c;
    c.entity = e;
    c.glow[0] = gr, c.glow[1] = gg, c.glow[2] = gb;
    c.tint[0] = tr, c.tint[1] = tg, c.tint[2] = tb;
    c.pulse_low = 1.f;
    return c;
}

constexpr uint32_t rgb(uint32_t r, uint32_t g, uint32_t b) { return r | (g << 8) | (b << 16); }

Packed now_of(Book& book, KilnEntity e, uint64_t now) {
    std::unordered_map<KilnEntity, Packed> out;
    book.show(now, out);
    const auto it = out.find(e);
    return it == out.end() ? Packed{} : it->second;
}

void words() {
    // as the game packs a creature: tint white, the emissive factor white in bits 8..31, someone else's bits below
    uint32_t tint = 0xFFFFFFFFu, glow = 0xFFFFFF00u | 0x5Au;
    apply(Packed{rgb(255, 128, 0), rgb(64, 255, 0)}, tint, glow);
    CHECK(tint == (0xFF000000u | rgb(64, 255, 0)));
    CHECK(glow == ((255u << 8) | (128u << 16) | (0u << 24) | 0x5Au));
    // white leaves both words as they were
    tint = 0x80402010u, glow = 0x11223344u;
    apply(Packed{}, tint, glow);
    CHECK(tint == 0x80402010u && glow == 0x11223344u);
    // and a value the game had already dimmed is multiplied, not replaced
    tint = 0xFF808080u, glow = 0x80808000u;
    apply(Packed{rgb(128, 128, 128), rgb(128, 128, 128)}, tint, glow);
    CHECK(tint == 0xFF404040u && glow == 0x40404000u);
}

void validation() {
    KilnRenderModelColors c = colors(7, 0.f, 0.5f, 1.f);
    CHECK(valid(&c));
    CHECK(!valid(nullptr));
    auto bad = c;
    bad.entity = 0;
    CHECK(!valid(&bad));
    bad = c;
    bad.size = 8;
    CHECK(!valid(&bad));
    bad = c;
    bad.flags = 1;
    CHECK(!valid(&bad));
    bad = c;
    bad.glow[1] = 1.01f;
    CHECK(!valid(&bad));
    bad = c;
    bad.tint[2] = std::numeric_limits<float>::quiet_NaN();
    CHECK(!valid(&bad));
    bad = c;
    bad.pulse_ms = 20;
    CHECK(!valid(&bad));
    bad.pulse_ms = 1000;
    bad.pulse_phase_ms = 1000;
    CHECK(!valid(&bad));
    bad.pulse_phase_ms = 999;
    bad.pulse_low = -0.1f;
    CHECK(!valid(&bad));
    bad.pulse_low = 0.3f;
    CHECK(valid(&bad));
}

void owners_and_easing() {
    Book book;
    auto red = colors(1, 1.f, 0.f, 0.f);
    red.fade_ms = 1000;
    book.set(10, red, 5000, 1);
    CHECK(now_of(book, 1, 5000).glow == kWhite);  // from as the game draws it
    CHECK(now_of(book, 1, 5500).glow == rgb(255, 128, 128));
    CHECK(now_of(book, 1, 6000).glow == rgb(255, 0, 0));
    // the same again does not start the way over
    book.set(10, red, 7000, 1);
    CHECK(now_of(book, 1, 7000).glow == rgb(255, 0, 0));
    // a lower priority changes nothing that shows; a higher one does, from what is shown
    auto blue = colors(1, 0.f, 0.f, 1.f);
    blue.priority = -1;
    book.set(20, blue, 8000, 1);
    CHECK(now_of(book, 1, 8000).glow == rgb(255, 0, 0));
    auto green = colors(1, 0.f, 1.f, 0.f);
    green.priority = 5;
    green.fade_ms = 100;
    book.set(30, green, 9000, 1);
    CHECK(now_of(book, 1, 9050).glow == rgb(128, 128, 0));
    CHECK(now_of(book, 1, 9100).glow == rgb(0, 255, 0));
    // it ends: the next one shows again, eased over the clearing call's time
    CHECK(book.clear(30, 1, 200, 10000));
    CHECK(now_of(book, 1, 10100).glow == rgb(128, 128, 0));
    CHECK(now_of(book, 1, 10200).glow == rgb(255, 0, 0));
    // same priority: the later call wins
    auto white = colors(1, 1.f, 1.f, 1.f, 0.f, 0.f, 0.f);
    book.set(40, white, 11000, 1);
    CHECK(now_of(book, 1, 11000).tint == rgb(0, 0, 0));
    CHECK(!book.clear(99, 1, 0, 11000));
    CHECK(book.clear_owner(40, 12000));
    CHECK(now_of(book, 1, 12000).tint == kWhite);
    CHECK(book.clear_owner(10, 13000));
    CHECK(now_of(book, 1, 13000).glow == rgb(0, 0, 255));
    // the last one goes: back over its time, then forgotten
    CHECK(book.clear(20, 1, 1000, 14000));
    CHECK(book.size() == 1);
    CHECK(now_of(book, 1, 14500).glow == rgb(128, 128, 255));
    std::unordered_map<KilnEntity, Packed> out;
    book.show(15000, out);
    CHECK(out.empty() && book.size() == 0);
}

void beat() {
    Book book;
    auto c = colors(2, 1.f, 1.f, 0.f);
    c.pulse_ms = 1000;
    c.pulse_low = 0.2f;
    c.pulse_phase_ms = 0;
    book.set(1, c, 100000, 1);
    CHECK(now_of(book, 2, 100000).glow == rgb(255, 255, 0));  // the top
    CHECK(now_of(book, 2, 100500).glow == rgb(51, 51, 0));    // the bottom: a fifth
    CHECK(now_of(book, 2, 101000).glow == rgb(255, 255, 0));  // and again
    CHECK(now_of(book, 2, 100500).tint == kWhite);            // the beat is the glow's alone
    // the same beat said again a little late does not move the clock
    c.pulse_phase_ms = 440;
    book.set(1, c, 100500, 1);
    CHECK(now_of(book, 2, 101000).glow == rgb(255, 255, 0));
    // a really different place in the beat does
    c.pulse_phase_ms = 0;
    book.set(1, c, 100500, 1);
    CHECK(now_of(book, 2, 100500).glow == rgb(255, 255, 0));
}

void worlds() {
    Book book;
    book.set(1, colors(3, 0.f, 0.f, 0.f), 0, 0);  // before the client had a world
    book.set(1, colors(4, 0.f, 0.f, 0.f), 0, 7);
    book.world(7);
    CHECK(book.size() == 2);
    book.world(8);
    CHECK(book.size() == 0);
}

void instances() {
    Table table;
    Drawn drawn(table);
    std::vector<std::pair<uintptr_t, uint32_t>> marks;
    const auto mark = [&](uintptr_t r, uint32_t h) { marks.emplace_back(r, h); };
    Packed got;
    const Packed red{rgb(255, 0, 0), kWhite}, blue{rgb(0, 0, 255), rgb(10, 20, 30)};

    CHECK(table.empty() && !table.get(5, &got));
    drawn.observe(1, 100, 0x01000005u, Packed{}, mark);  // white: nothing to do
    CHECK(table.empty() && marks.empty() && drawn.count() == 0);
    drawn.observe(1, 100, 0x01000005u, red, mark);
    CHECK(table.get(5, &got) && got == red && marks.size() == 1 && drawn.count() == 1);
    drawn.observe(1, 100, 0x01000005u, red, mark);  // unchanged: not marked again
    CHECK(marks.size() == 1);
    drawn.observe(1, 100, 0x01000005u, blue, mark);
    CHECK(table.get(5, &got) && got == blue && marks.size() == 2);
    // the model is made anew: the old instance is as drawn again, the new one is coloured
    marks.clear();
    drawn.observe(1, 100, 0x02000009u, blue, mark);
    CHECK(!table.get(5, &got) && table.get(9, &got) && got == blue);
    CHECK(marks.size() == 2 && marks[0].second == 0x01000005u && marks[1].second == 0x02000009u);
    // white again: unmarked and forgotten
    marks.clear();
    drawn.observe(1, 100, 0x02000009u, Packed{}, mark);
    CHECK(table.empty() && marks.size() == 1 && drawn.count() == 0);
    // an index that passes to another entity belongs to that one
    drawn.observe(1, 100, 0x01000005u, red, mark);
    drawn.observe(2, 100, 0x02000005u, blue, mark);
    CHECK(drawn.count() == 1 && table.get(5, &got) && got == blue);
    // no longer wanted
    marks.clear();
    drawn.keep([](KilnEntity) { return false; }, mark);
    CHECK(table.empty() && marks.size() == 1 && drawn.count() == 0);
    // the model died: forgotten, and who has its place now is packed again (it may have been with the old colours)
    drawn.observe(3, 100, 0xFE000007u, red, mark);
    marks.clear();
    drawn.prune([](uintptr_t, uint32_t) { return true; }, mark);
    CHECK(marks.empty() && drawn.count() == 1);
    drawn.prune([](uintptr_t, uint32_t) { return false; }, mark);
    CHECK(table.empty() && drawn.count() == 0 && marks.size() == Drawn::kNextUsers);
    CHECK(marks[0].second == 0xFF000007u && marks[1].second == 0x00000007u && marks[2].second == 0x01000007u);
    // indices far apart (pages), and no handle
    drawn.observe(4, 100, 0x01FFFFFFu, red, mark);
    CHECK(table.get(0x00FFFFFFu, &got) && got == red);
    drawn.observe(4, 100, 0u, red, mark);
    CHECK(table.empty());
}

void equipment() {
    KilnRenderModelDyes e{colors(7, 1, 1, 1), {0x112233, 0x223344, 0x334455}};
    e.colors.size = sizeof e;
    e.colors.flags = 1;
    CHECK(valid(&e.colors));
    Book b;
    b.set(7, e.colors, 0, 1);
    std::unordered_map<KilnEntity, Packed> shown;
    b.show(10, shown);
    Table table;
    table.set(41, shown.at(7));
    Packed got;
    CHECK(table.get(41, &got) && got.dyes.present);
    uint32_t words[] = {0xaa000000, 0xbb000000, 0xcc000000};
    apply_dyes(got.dyes, reinterpret_cast<uint8_t*>(words));
    CHECK(words[0] == 0xaa112233 && words[1] == 0xbb223344 && words[2] == 0xcc334455);
    table.remove(41);
    CHECK(table.empty() && !table.get(41, &got));
    e.colors.size = sizeof e.colors;
    CHECK(!valid(&e.colors));
}

void readers() {
    Table table;
    std::atomic<bool> stop{false};
    std::thread render([&] {
        Packed got;
        while (!stop.load(std::memory_order_relaxed))
            for (uint32_t i = 0; i < 4096; i += 7)
                if (table.get(i, &got)) CHECK(got.glow == got.tint);
    });
    for (uint32_t round = 0; round < 200; ++round) {
        for (uint32_t i = 0; i < 4096; i += 13) table.set(i, Packed{round, round});
        if (round % 17 == 0) table.clear();
    }
    stop.store(true);
    render.join();
}

}  // namespace

int main() {
    words();
    validation();
    owners_and_easing();
    beat();
    worlds();
    instances();
    equipment();
    readers();
    std::printf("model_colors_test: %d checks PASSED\n", g_checks);
    return 0;
}
