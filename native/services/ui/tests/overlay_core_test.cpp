// SPDX-License-Identifier: MIT
// overlay_core.h: the bytes the upload tap writes, decoded here the way the linked shader decodes them; the reference
// table (with a reader thread, under TSan); the layers' book; the instances' tracker.
#include <array>
#include <atomic>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <random>
#include <thread>

#include "overlay_core.h"

using namespace kui;

namespace {

int g_checks = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++g_checks;                                                              \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            std::exit(1);                                                        \
        }                                                                        \
    } while (0)

constexpr uint32_t kM3 = 40, kM4 = 44, kTint = 96;
using Record = std::array<uint8_t, 128>;

uint32_t word(const Record& r, uint32_t at) {
    uint32_t v = 0;
    std::memcpy(&v, r.data() + at, 4);
    return v;
}
void put(Record& r, uint32_t at, uint32_t v) { std::memcpy(r.data() + at, &v, 4); }

// What the linked block computes (overlay_patch.cpp) and what the glow's block reads.
struct Seen {
    bool overlay;
    uint32_t slot, row, rgb565, intensity;
};
Seen shader(const Record& r) {
    const uint32_t m3 = word(r, kM3), m4 = word(r, kM4), t0 = word(r, kTint), t1 = word(r, kTint + 4), t2 = word(r, kTint + 8);
    const uint32_t tag = (m3 & mesh_glow::kMember3GlowMask) | (m4 & mesh_glow::kMember4GlowMask);
    return {tag != 0 && (t1 & overlay_patch::kRefHasOverlay) != 0, (t0 >> 24) | ((t1 >> 16) & 0x7F00u), t2 >> 24,
            (m3 & mesh_glow::kMember3GlowMask) >> mesh_glow::kMember3GlowShift,
            (m4 & mesh_glow::kMember4GlowMask) >> mesh_glow::kMember4GlowShift};
}

// A record as the game packs it: the glow's bits zero, anything elsewhere, with values of its own in the tints' top bytes.
Record game_record(std::mt19937& rng) {
    Record r{};
    for (uint8_t& b : r) b = static_cast<uint8_t>(rng());
    put(r, kM3, word(r, kM3) & ~mesh_glow::kMember3GlowMask);
    put(r, kM4, word(r, kM4) & ~mesh_glow::kMember4GlowMask);
    return r;
}

void instance_bytes() {
    std::mt19937 rng(7);
    const mglow::PackedGlow glow{0xF81F, 90}, none{};
    for (int i = 0; i < 4000; ++i) {
        const Record game = game_record(rng);
        const uint32_t slot = i < 2 ? (i ? 32767u : 0u) : rng() % 32768, row = i < 2 ? (i ? 255u : 0u) : rng() % 256;
        const uint32_t ref = ovl::make_ref(slot, row);
        CHECK(ref != 0 && ovl::ref_slot(ref) == slot && ovl::ref_row(ref) == row);
        const auto run = [&](mglow::PackedGlow g, uint32_t with, bool linked) {
            Record r = game;
            ovl::write_instance(r.data(), kM3, kM4, kTint, g, with, linked);
            // nothing but the glow's bits and, linked, the tints' top bytes changes
            Record a = r, b = game;
            for (Record* x : {&a, &b}) {
                put(*x, kM3, word(*x, kM3) & ~mesh_glow::kMember3GlowMask);
                put(*x, kM4, word(*x, kM4) & ~mesh_glow::kMember4GlowMask);
                if (linked)
                    for (uint32_t k = 0; k < 3; ++k) put(*x, kTint + 4 * k, word(*x, kTint + 4 * k) & 0x00FFFFFFu);
            }
            CHECK(a == b);
            return r;
        };
        // nothing to draw: the record is the game's, byte for byte
        CHECK(run(none, 0, true) == game);
        CHECK(run(none, 0, false) == game);
        CHECK(run(none, ref, false) == game);
        // layers alone: the tag, with a glow the shipped block reads as off
        const Seen only = shader(run(none, ref, true));
        CHECK(only.overlay && only.slot == slot && only.row == row && only.intensity == 0 && only.rgb565 == 1);
        // layers and glow
        const Seen both = shader(run(glow, ref, true));
        CHECK(both.overlay && both.slot == slot && both.row == row && both.intensity == glow.intensity7 && both.rgb565 == glow.rgb565);
        // glow alone, linked: whatever the game had in those bytes is not a reference
        const Record lit = run(glow, 0, true);
        CHECK(!shader(lit).overlay && shader(lit).intensity == glow.intensity7);
        CHECK((word(lit, kTint) >> 24) == 0 && (word(lit, kTint + 4) >> 24) == 0 && (word(lit, kTint + 8) >> 24) == 0);
        // glow alone, not linked: the shipped tap's bytes
        Record shipped = game;
        uint32_t m3 = word(shipped, kM3), m4 = word(shipped, kM4);
        glow.apply_to_words(m3, m4);
        put(shipped, kM3, m3);
        put(shipped, kM4, m4);
        CHECK(run(glow, 0, false) == shipped);
        CHECK(run(glow, ref, false) == shipped);
        // an unmarked record is never read as an overlay, whatever the game's bytes say
        CHECK(!shader(game).overlay);
    }
}

void ref_table() {
    auto t = std::make_unique<ovl::RefTable>();
    CHECK(t->empty() && t->get(0) == 0 && t->get(0x00FFFFFF) == 0);
    t->set(5, 0);  // clearing what was never set makes no page and counts nothing
    CHECK(t->empty());
    const uint32_t at[] = {0, 1, 1023, 1024, 70000, 0x00FFFFFF};
    for (uint32_t i : at) t->set(i, ovl::make_ref(i % 32768, i % 256));
    for (uint32_t i : at) CHECK(t->get(i) == ovl::make_ref(i % 32768, i % 256));
    CHECK(!t->empty() && t->get(2) == 0 && t->get(2048) == 0);
    t->set(0x01000000, ovl::make_ref(1, 1));  // past a handle's index: ignored
    CHECK(t->get(0x01000000) == 0);
    t->set(1, ovl::make_ref(9, 9));
    CHECK(t->get(1) == ovl::make_ref(9, 9));
    for (uint32_t i : at) t->set(i, 0);
    CHECK(t->empty());
    t->set(3000, ovl::make_ref(2, 3));
    t->clear();
    CHECK(t->empty() && t->get(3000) == 0);

    std::atomic<bool> stop{false};
    std::atomic<uint32_t> bad{0};
    std::thread reader([&] {
        while (!stop.load(std::memory_order_relaxed))
            for (uint32_t i = 0; i < 4096; i += 7) {
                const uint32_t r = t->get(i);
                if (r && ovl::ref_row(r) != i % 256) bad.fetch_add(1);
            }
    });
    for (int n = 0; n < 200; ++n)
        for (uint32_t i = 0; i < 4096; i += 3) t->set(i, (n + i) % 5 ? ovl::make_ref(n, i % 256) : 0);
    stop = true;
    reader.join();
    CHECK(bad.load() == 0);
}

ovstore::Layer layer(uint64_t image) {
    ovstore::Layer l;
    l.image = image;
    return l;
}
std::vector<uint64_t> images(const std::vector<ovstore::Layer>& ls) {
    std::vector<uint64_t> out;
    for (const auto& l : ls) out.push_back(l.image);
    return out;
}

void book() {
    ovl::Book b;
    std::vector<KilnEntity> changed;
    CHECK(b.set(20, 1, 100, {layer(3), layer(1)}));
    CHECK(b.set(10, 1, 100, {layer(2)}));
    CHECK(images(b.merged(1)) == (std::vector<uint64_t>{2, 3, 1}));  // owners by id, each in its own order
    CHECK(b.merged(2).empty() && b.size() == 1);
    CHECK(b.set(20, 1, 100, {layer(4)}));  // replaced, not added to
    CHECK(images(b.merged(1)) == (std::vector<uint64_t>{2, 4}));
    CHECK(b.set(20, 1, 100, {}) && !b.set(20, 1, 100, {}) && !b.set(99, 7, 100, {}));
    CHECK(images(b.merged(1)) == (std::vector<uint64_t>{2}));
    CHECK(b.set(20, 2, 200, {layer(5)}) && b.set(20, 3, 100, {layer(6)}));
    b.keep_session(100, changed);
    CHECK(changed == (std::vector<KilnEntity>{2}) && b.merged(2).empty() && !b.merged(3).empty());
    changed.clear();
    b.clear_owner(20, changed);
    CHECK(changed == (std::vector<KilnEntity>{3}) && b.entities() == (std::vector<KilnEntity>{1}));
    changed.clear();
    b.clear_owner(10, changed);
    CHECK(changed == (std::vector<KilnEntity>{1}) && b.size() == 0);
}

constexpr uintptr_t kRenderer = 0x1000;
constexpr uint32_t handle(uint32_t index, uint32_t generation = 1) { return (generation << 24) | index; }
std::vector<uint32_t> marked(std::vector<mglow::DirtyMark>& marks) {
    std::vector<uint32_t> out;
    for (const auto& m : marks) out.push_back(m.handle);
    marks.clear();
    return out;
}

void tracker() {
    auto table = std::make_unique<ovl::RefTable>();
    ovl::Tracker t(*table);
    std::vector<mglow::DirtyMark> marks;
    const uint32_t ref = ovl::make_ref(10, 1), ref2 = ovl::make_ref(10, 2);
    const KilnEntity player = 7, item = 8, other = 9;
    uint32_t player_ref = 0;
    const auto targets = [&](KilnEntity c) { return c == player || c == other; };
    const auto ref_of = [&](KilnEntity c) { return c == player ? player_ref : ovl::make_ref(11, 0); };

    // drawn before the image is bound: remembered, not marked
    t.observe(player, 0, player, kRenderer, handle(100), 0, 1, marks);
    t.observe(player, 1, player, kRenderer, handle(101), 0, 1, marks);
    t.observe(player, 2, player, kRenderer, 0, 0, 1, marks);  // nothing in that slot
    CHECK(marked(marks).empty() && t.count() == 2 && t.has_character(player) && table->empty());
    // bound: refresh marks them all, once
    player_ref = ref;
    t.refresh(2, targets, ref_of, marks);
    CHECK(marked(marks).size() == 2 && table->get(100) == ref && table->get(101) == ref);
    t.refresh(3, targets, ref_of, marks);
    t.observe(player, 0, player, kRenderer, handle(100), ref, 3, marks);
    CHECK(marked(marks).empty());
    // the row moves
    player_ref = ref2;
    t.refresh(4, targets, ref_of, marks);
    CHECK(marked(marks).size() == 2 && table->get(100) == ref2);
    // armour swapped: the old instance is unmarked, the new one marked
    t.observe(player, 0, player, kRenderer, handle(102), ref2, 5, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(100), handle(102)}) && table->get(100) == 0 && table->get(102) == ref2);
    // taken off
    t.observe(player, 1, player, kRenderer, 0, ref2, 5, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(101)}) && table->get(101) == 0 && t.count() == 1);
    // an attached item carries its wearer's reference, and drops it when it is no longer seen attached
    t.observe(item, ovl::kOwnModel, player, kRenderer, handle(200), ref2, 6, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(200)}) && table->get(200) == ref2);
    t.refresh(7, targets, ref_of, marks);
    CHECK(marked(marks).empty() && t.count() == 2);
    t.refresh(8, targets, ref_of, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(200)}) && table->get(200) == 0 && table->get(102) == ref2);
    // a recycled index: its old owner loses it, and unmarking that owner later leaves the new one alone
    t.observe(other, 0, other, kRenderer, handle(102, 2), ovl::make_ref(11, 0), 9, marks);
    CHECK(table->get(102) == ovl::make_ref(11, 0) && !t.has_character(player) && t.has_character(other));
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(102, 2)}) && t.count() == 1);
    // the item changes hands
    t.observe(item, ovl::kOwnModel, other, kRenderer, handle(201), ovl::make_ref(11, 0), 10, marks);
    t.observe(item, ovl::kOwnModel, player, kRenderer, handle(201), ref2, 11, marks);
    CHECK(table->get(201) == ref2 && t.has_character(player) && marked(marks).size() == 2);
    // the character loses its layers: everything it had is unmarked and forgotten
    t.refresh(11, [&](KilnEntity c) { return c == other; }, ref_of, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(201)}) && !t.has_character(player) && t.count() == 1);
    // a dead model: forgotten without a mark
    t.prune_dead([](uintptr_t, uint32_t h) { return h != handle(102, 2); });
    CHECK(marked(marks).empty() && t.count() == 0 && table->empty());
    t.observe(player, 0, player, kRenderer, handle(300), ref, 12, marks);
    t.clear();
    CHECK(t.count() == 0 && table->empty() && !t.has_character(player));
}

// One instance under two names, and reads that give way to what a stage saw (a character no stage draws).
void fallback_reads() {
    auto table = std::make_unique<ovl::RefTable>();
    ovl::Tracker t(*table);
    std::vector<mglow::DirtyMark> marks;
    const uint32_t ref = ovl::make_ref(10, 1);
    const KilnEntity npc = 7, player = 8;
    const auto targets = [&](KilnEntity c) { return c == npc || c == player; };
    const auto ref_of = [&](KilnEntity) { return ref; };
    const auto drawn = [&] {
        std::unordered_set<KilnEntity> out;
        t.drawn_by_stages(out);
        return out;
    };

    // read outside a stage: marked, but not counted as drawn, so it is read again
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(50), ref, 1, marks, true);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(50)}) && table->get(50) == ref && drawn().empty());
    t.refresh(2, targets, ref_of, marks);
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(50), ref, 2, marks, true);
    CHECK(marked(marks).empty() && t.count() == 1);
    // then a stage draws it: an older read no longer moves it
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(51), ref, 3, marks);
    CHECK(marked(marks).size() == 2 && drawn().count(npc) == 1);
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(50), ref, 4, marks, true);
    CHECK(marked(marks).empty() && table->get(51) == ref && table->get(50) == 0);
    // not seen by the stage for a whole step: dropped, and the read takes over again
    t.refresh(5, targets, ref_of, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(51)}) && t.count() == 0);
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(50), ref, 5, marks, true);
    CHECK(marked(marks).size() == 1 && drawn().empty());

    // the same instance as a slot and as the own model: one entry, no mark back and forth
    t.observe(player, 0, player, kRenderer, handle(60), ref, 6, marks);
    CHECK(marked(marks) == (std::vector<uint32_t>{handle(60)}));
    for (uint64_t step = 7; step < 20; ++step) {
        t.observe(player, ovl::kOwnModel, player, kRenderer, handle(60), ref, step, marks);
        t.observe(player, 0, player, kRenderer, handle(60), ref, step, marks);
        t.observe(player, ovl::kOwnModel, player, kRenderer, handle(60), ref, step, marks, true);
        // the undrawn character is read again each step, so it stays, without a mark
        t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(50), ref, step, marks, true);
        t.refresh(step, targets, ref_of, marks);
    }
    CHECK(marked(marks).empty() && table->get(60) == ref && t.has_character(player) && drawn().count(player) == 1);
    // a read never takes another entry's index
    t.observe(npc, ovl::kOwnModel, npc, kRenderer, handle(60, 2), ref, 20, marks, true);
    CHECK(table->get(60) == ref && t.has_character(player));
}

// Random equips, items, targets and rows: the table holds exactly what the live entries say, and every change to an
// index's value came with a mark for that index (or its model died).
void random_run() {
    auto table = std::make_unique<ovl::RefTable>();
    ovl::Tracker t(*table);
    std::vector<mglow::DirtyMark> marks;
    std::mt19937 rng(11);
    constexpr uint32_t kIndexes = 64;
    std::array<uint32_t, 4> refs{};
    std::array<bool, 4> on{};
    std::array<uint32_t, kIndexes> generation{}, before{};
    for (uint64_t step = 1; step < 20000; ++step) {
        const uint32_t who = rng() % 4, slot = rng() % 4, index = rng() % kIndexes;
        if (rng() % 8 == 0) on[who] = !on[who];
        if (rng() % 8 == 0) refs[who] = rng() % 3 ? ovl::make_ref(rng() % 100, rng() % 256) : 0;
        uint32_t died = kIndexes;
        if (rng() % 16 == 0) ++generation[died = rng() % kIndexes];
        const auto is_target = [&](KilnEntity c) { return on[c - 1]; };
        const auto ref_of = [&](KilnEntity c) { return refs[c - 1]; };
        t.prune_dead([&](uintptr_t, uint32_t h) { return (h >> 24) == (generation[h & 0xFFFFFFu] & 0xFF); });
        if (on[who]) {
            const uint32_t h = rng() % 6 ? handle(index, generation[index] & 0xFF) : 0;
            const uint32_t key_slot = slot == 3 ? ovl::kOwnModel : slot;
            t.observe(100 + who * 4 + slot, key_slot, who + 1, kRenderer, h, refs[who], step, marks,
                      key_slot == ovl::kOwnModel && rng() % 3 == 0);
        }
        t.refresh(step, is_target, ref_of, marks);
        for (uint32_t i = 0; i < kIndexes; ++i) {
            const uint32_t now = table->get(i);
            if (now != before[i] && i != died) {
                bool told = false;
                for (const auto& m : marks) told |= (m.handle & 0xFFFFFFu) == i;
                // a recycled index is uploaded anew by the game, so losing a dead model's reference needs no mark
                CHECK(told || now == 0);
            }
            before[i] = now;
        }
        marks.clear();
        CHECK(t.count() <= kIndexes);
    }
}

}  // namespace

int main() {
    instance_bytes();
    ref_table();
    book();
    tracker();
    fallback_reads();
    random_run();
    std::printf("overlay_core_test: %d checks passed\n", g_checks);
}
