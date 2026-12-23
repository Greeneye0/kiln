// SPDX-License-Identifier: MIT
// The effect data store's sizes, words and watch (data_store.h), against made-up mod lists and store numbers. No game.
//   run_data_store.sh                              checks the lines Kiln Doctor reads against effect_data_warnings.txt
//   test_data_store --write-warnings <file>        writes them (crates/kiln-manage's test reads the same file)
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <iterator>
#include <map>
#include <string>
#include <vector>

#include "../data_store.h"

namespace ds = kvx::datastore;

namespace {

int g_failed = 0;
void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    g_failed += !ok;
}
void same(const std::string& got, const std::string& want, const char* what) {
    check(got == want, what);
    if (got != want) std::printf("     got:  %s\n     want: %s\n", got.c_str(), want.c_str());
}

constexpr uint32_t KiB = ds::kKiB;

// `n` effects of `mod` that take `bytes` together.
std::vector<ds::Effect> of(const char* mod, uint32_t bytes, uint32_t n = 1) {
    std::vector<ds::Effect> out;
    for (uint32_t i = 0; i < n; ++i)
        out.push_back({mod, std::string(mod) + "-" + std::to_string(i), bytes / n + (i == 0 ? bytes % n : 0)});
    return out;
}
ds::Need need_of(uint32_t bytes, const char* mod = "More Spells") { return ds::sum(of(mod, bytes)); }
// The owner's set, in bytes that round to the lines' figures: 377 + 36 + 1 KiB make 414.
ds::Need owners() {
    auto v = of("More Spells", 385800, 231);
    for (auto& e : of("War Horse", 37200, 38)) v.push_back(e);
    for (auto& e : of("Flamebound Ledger", 1050, 1)) v.push_back(e);
    return ds::sum(v);
}

void sizes() {
    const auto size = [](uint32_t bytes) { return ds::plan(need_of(bytes), true).size; };
    check(size(386264) == 960 * KiB, "386,264 B of mods: a store of 960 KiB");
    check(size(424288) == 1024 * KiB, "424,288 B: 1024 KiB");
    check(size(695072) == 1280 * KiB, "695,072 B: 1280 KiB");
    check(size(733096) == 1344 * KiB, "733,096 B: 1344 KiB");
    check(size(10 * 1000 * 1000) == ds::kMaxSize, "10 MB: the cap of 4096 KiB");
    {
        const ds::Plan p = ds::plan(ds::sum({}), true);
        check(p.state == ds::State::none && p.size == ds::kGameSize && ds::hold_limit(p) == 128 * KiB,
              "no effects of mods: the game's own store, and at most 128 KiB held of the game's");
    }
    {
        const ds::Plan p = ds::plan(need_of(386264), false);
        check(p.state == ds::State::textures && p.size == ds::kGameSize && ds::hold_limit(p) == 0, "textures that do not fit: 512 KiB, nothing held");
    }
    {
        const ds::Plan p = ds::plan(need_of(386264), true);
        check(p.state == ds::State::grown && ds::hold_limit(p) == 448 * KiB, "grown: what was added may be held");
    }
    for (const ds::State s : {ds::State::refused, ds::State::off, ds::State::unseen}) {
        ds::Plan p = ds::plan(need_of(386264), true);
        p.state = s, p.size = ds::kGameSize;
        check(ds::hold_limit(p) == 128 * KiB, "the game's own store: at most 128 KiB held");
    }
}

void sums() {
    std::vector<ds::Effect> v = {{"War Horse", "a", 1000}, {"More Spells", "b", 3000}, {"More Spells", "c", 1000}, {"Ants", "d", 1000},
                                 {"War Horse", "b", 9999}};  // the GUID More Spells named: it counts once
    const ds::Need n = ds::sum(v);
    check(n.effects == 4 && n.bytes == 6000, "one GUID counts once");
    check(n.mods.size() == 3 && n.mods[0].mod == "More Spells" && n.mods[0].bytes == 4000 && n.mods[0].effects == 2 && n.mods[1].mod == "Ants" &&
              n.mods[2].mod == "War Horse",
          "by mod, the largest first, then by name");
    check(ds::sum({}).effects == 0 && ds::sum({}).bytes == 0, "no effects: nothing");

    uint8_t resource[0x40] = {};
    resource[0x30] = 0x44, resource[0x31] = 0x14;
    check(ds::data_bytes(resource, sizeof resource) == 0x1444 && ds::data_bytes(resource, 0x34) == 0x1444, "the count at 0x30 of a resource");
    check(ds::data_bytes(resource, 0x33) == 0 && ds::data_bytes(nullptr, 0x40) == 0, "a resource that is shorter has none");
}

ds::Use use_of(uint32_t size, uint32_t used, uint32_t effects, uint32_t most, uint32_t idle) {
    ds::Use u;
    u.size = size, u.used = used, u.free = size - used, u.effects = effects, u.most = most, u.idle = idle;
    return u;
}

void words() {
    same(ds::boot_line(ds::plan(owners(), true)),
         "effect data: the game's 512 KiB and 414 KiB of mods (More Spells 377, War Horse 36, Flamebound Ledger 1) in a store of 1024 KiB",
         "the boot line");
    same(ds::held_line(270, 424288, 0), "effect data: 270 effects stay loaded for the session (414 KiB)", "what stays loaded");
    same(ds::held_line(84, 130100, 147), "effect data: 84 effects stay loaded for the session (127 KiB), 147 load when they first play",
         "and what does not");
    same(ds::ready_line(270, 3180), "effect data: all 270 are ready after 3.2 s", "ready");
    same(ds::use_line(use_of(1024 * KiB, 431 * KiB, 283, 290, 0)), "effect data: in use 431 of 1024 KiB by 283 effects (most so far 290)",
         "how full");
    const ds::Need two = [] {
        auto v = of("More Spells", 386048);
        for (auto& e : of("War Horse", 36864)) v.push_back(e);
        return ds::sum(v);
    }();
    {
        ds::Use u = use_of(512 * KiB, 510 * KiB, 148, 160, 0);
        u.mods = two.mods;
        same(ds::no_room_line("more-spells:fire_burst", 5 * KiB, u),
             "effect data: no room for 'more-spells:fire_burst' (5 KiB): the store's 512 KiB are taken by 148 effects that are all in use. "
             "Effects that need room are invisible. Most used by More Spells 377 KiB, War Horse 36 KiB",
             "no room, with who takes it");
        same(ds::waiting_line("more-spells:fire_burst", u),
             "effect data: 'more-spells:fire_burst' is not ready after 1.5 s: it waits for its shaders or textures (in use 510 of 512 KiB)",
             "waiting while nothing can be thrown out: no word about room");
    }
    same(ds::waiting_line("more-spells:fire_burst", use_of(1024 * KiB, 431 * KiB, 283, 290, 3)),
         "effect data: 'more-spells:fire_burst' is not ready after 1.5 s: it waits for its shaders or textures, not for room (in use 431 of 1024 KiB)",
         "waiting for shaders or textures");
    same(ds::held_line(1, 1024, 1), "effect data: 1 effect stays loaded for the session (1 KiB), 1 loads when it first plays", "one effect");
    same(ds::ready_line(1, 0), "effect data: the 1 effect is ready after 0.0 s", "one is ready");
    same(ds::use_line(use_of(512 * KiB, 3 * KiB, 1, 1, 0)), "effect data: in use 3 of 512 KiB by 1 effect (most so far 1)", "one in the store");
    {
        ds::Plan p = ds::plan(owners(), false);
        same(ds::boot_line(p),
             "effect data: the mods' effect textures do not all fit their pool, so the store stays at the game's 512 KiB and none of the mods' 414 "
             "KiB (More Spells 377, War Horse 36, Flamebound Ledger 1) stay loaded: an effect loads when it first plays",
             "textures do not fit");
        p = ds::plan(owners(), true);
        p.state = ds::State::refused, p.refused = p.size, p.size = ds::kGameSize;
        same(ds::boot_line(p),
             "effect data: the game could not make a store of 1024 KiB: it has its own 512 KiB, and at most 128 KiB of the mods' 414 KiB (More "
             "Spells 377, War Horse 36, Flamebound Ledger 1) stay loaded. Some effects may show late or not at all",
             "the device refused");
        p.state = ds::State::off;
        same(ds::boot_line(p),
             "effect data: Kiln can't enlarge the game's store in this start, so at most 128 KiB of the mods' 414 KiB (More Spells 377, War Horse "
             "36, Flamebound Ledger 1) stay loaded. Some effects may show late or not at all",
             "Kiln cannot change it");
        p.state = ds::State::unseen;
        same(ds::boot_line(p),
             "effect data: the game made its store without Kiln, so at most 128 KiB of the mods' 414 KiB (More Spells 377, War Horse 36, "
             "Flamebound Ledger 1) stay loaded. Some effects may show late or not at all",
             "the game made it without Kiln");
    }
    same(ds::boot_line(ds::plan(need_of(10 * 1000 * 1000, "Big"), true)),
         "effect data: the game's 512 KiB and 9766 KiB of mods (Big 9766) in a store of 4096 KiB. One store holds 4096 KiB at most: 6182 KiB "
         "load when they first play",
         "the cap");
    same(ds::boot_line(ds::plan(need_of(3550 * KiB), true)),
         "effect data: the game's 512 KiB and 3550 KiB of mods (More Spells 3550) in a store of 4096 KiB",
         "at the cap with everything held: nothing to add");
    {
        auto v = of("More Spells", 40 * KiB);
        for (const char* mod : {"War Horse", "Ants", "Bears", "Cows", "Dogs"})
            for (auto& e : of(mod, mod == std::string("War Horse") ? 30 * KiB : 1)) v.push_back(e);
        const ds::Need six = ds::sum(v);
        same(ds::boot_line(ds::plan(six, true)),
             "effect data: the game's 512 KiB and 70 KiB of mods (More Spells 40, War Horse 30, Ants 1, Bears 1 and 2 more) in a store of 704 KiB",
             "four mods at most are named; something small is 1 KiB");
    }
}

// ---- the watch ----

struct Bits {
    uint64_t w[ds::kIndices / 64] = {};
    void set(uint32_t i) { w[i / 64] |= uint64_t{1} << (i % 64); }
    void clear(uint32_t i) { w[i / 64] &= ~(uint64_t{1} << (i % 64)); }
};

ds::Watch::Said tick(ds::Watch& watch, uint64_t ms, const ds::Use& use, const Bits& pending, const std::vector<uint32_t>& held,
                          uint32_t missing = 0) {
    return watch.tick(ms, use, pending.w, held, [missing](uint32_t) { return missing; });
}
// The indices said, all of them as without room or all as waiting.
bool late_are(const ds::Watch::Said& said, const std::vector<uint32_t>& want, bool room = false) {
    if (said.late.size() != want.size()) return false;
    for (size_t i = 0; i < want.size(); ++i)
        if (said.late[i].index != want[i] || said.late[i].room != room) return false;
    return true;
}

void ready() {
    ds::Watch watch;
    const ds::Use use = use_of(1024 * KiB, 400 * KiB, 100, 100, 0);
    const std::vector<uint32_t> held = {7, 9};
    Bits pending;
    pending.set(7), pending.set(9);
    watch.hold(1000);
    check(!tick(watch, 1000, use, pending, held).ready, "held effects that are pending: not ready");
    pending.clear(7);
    check(!tick(watch, 2000, use, pending, held).ready, "one of them still is");
    pending.clear(9);
    const auto said = tick(watch, 4180, use, pending, held);
    check(said.ready && said.ready_effects == 2 && said.ready_ms == 3180, "ready once none is, with the time since the first hold");
    watch.hold(5000);
    check(!tick(watch, 5000, use, pending, held).ready, "once");
    ds::Watch none;
    check(!tick(none, 1000, use, Bits{}, {}).ready, "with nothing held there is nothing to be ready");
}

void late() {
    const ds::Use use = use_of(1024 * KiB, 400 * KiB, 100, 100, 0);
    {
        ds::Watch watch;
        Bits pending;
        pending.set(3);
        watch.hold(100);
        tick(watch, 100, use, Bits{}, {1});  // ready at once: the gate is open
        check(tick(watch, 1000, use, pending, {1}).late.empty(), "a new pending effect is not late");
        check(tick(watch, 2499, use, pending, {1}).late.empty(), "not at 1,499 ms");
        const auto said = tick(watch, 2500, use, pending, {1});
        check(late_are(said, {3}), "late at 1,500 ms");
        check(tick(watch, 9000, use, pending, {1}).late.empty(), "once per effect");
    }
    {
        ds::Watch watch;
        Bits pending;
        watch.hold(100);
        tick(watch, 100, use, Bits{}, {1});  // the gate is open
        pending.set(3);
        tick(watch, 1000, use, pending, {1});
        pending.clear(3);
        tick(watch, 1250, use, pending, {1});
        pending.set(3);
        tick(watch, 1500, use, pending, {1});
        check(tick(watch, 2999, use, pending, {1}).late.empty(), "pending at every tick: a gap starts it again");
        check(late_are(tick(watch, 3000, use, pending, {1}), {3}), "(late 1,500 ms after the gap)");
    }
    {
        ds::Watch watch;
        Bits pending;
        pending.set(3), pending.set(1);  // the preloads queue up: 1 is held and pending, 3 is not held
        watch.hold(0);
        tick(watch, 0, use, pending, {1});
        check(tick(watch, 30000, use, pending, {1}).late.empty(), "not during the preloads");
        check(tick(watch, 59999, use, pending, {1}).late.empty(), "nor just before 60 s");
        const auto said = tick(watch, 60000, use, pending, {1});
        check(late_are(said, {1, 3}), "after 60 s they are said even without ready");
    }
    {
        ds::Watch watch;
        Bits pending;
        for (uint32_t i = 0; i < 20; ++i) pending.set(100 + i);
        tick(watch, 0, use, pending, {});
        check(tick(watch, 60000, use, pending, {}).late.size() == 8, "at most 8 a session");
        check(tick(watch, 70000, use, pending, {}).late.empty(), "and no more after");
    }
    {
        ds::Watch watch;
        Bits pending;
        watch.hold(0);
        tick(watch, 0, use, Bits{}, {1});  // ready at once: the gate is open
        pending.set(3);
        tick(watch, 10, use, pending, {1});
        watch.forget_pending();  // a new FxController
        tick(watch, 100, use, pending, {1});
        check(tick(watch, 1599, use, pending, {1}).late.empty(), "a new world starts the pending times again");
        check(late_are(tick(watch, 1600, use, pending, {1}), {3}), "(it is late there too)");
        watch.forget_pending();
        tick(watch, 1700, use, pending, {1});
        check(tick(watch, 9000, use, pending, {1}).late.empty(), "and what was said stays said");
    }
    // "no room": nothing left to throw out, no block, and too little free
    const ds::Use idle = use_of(512 * KiB, 511 * KiB, 140, 140, 1), full = use_of(512 * KiB, 511 * KiB, 140, 140, 0);
    const auto after = [&](const ds::Use& u, uint32_t missing) {
        ds::Watch watch;
        Bits pending;
        pending.set(3);
        tick(watch, 0, u, pending, {}, missing);
        return tick(watch, 60000, u, pending, {}, missing);
    };
    check(late_are(after(idle, 5 * KiB), {3}), "an effect the game may still throw out: it is not the room");
    check(late_are(after(full, 0), {3}), "it has its block (or takes none): it is not the room");
    check(late_are(after(full, KiB), {3}), "as much as it needs is free: it is not said to be the room");
    const auto room = after(full, 5 * KiB);
    check(late_are(room, {3}, true) && room.late[0].bytes == 5 * KiB, "nothing to throw out, no block and too little free: no room");
    {
        // effects that only wait must not use up the warnings, nor hide that one of them finds no room later
        ds::Watch watch;
        Bits pending;
        for (uint32_t i = 0; i < 20; ++i) pending.set(100 + i);
        tick(watch, 0, use, pending, {});
        check(tick(watch, 60000, use, pending, {}).late.size() == 8, "eight wait");
        auto said = tick(watch, 60250, full, pending, {}, 5 * KiB);
        check(late_are(said, {100, 101, 102, 103, 104, 105, 106, 107}, true), "eight more are said when the store is full");
        said = tick(watch, 60500, full, pending, {}, 5 * KiB);
        check(said.late.empty(), "and then no more");
    }
}

void use_lines() {
    ds::Watch watch;
    const uint32_t size = 1024 * KiB;
    const auto at = [&](uint64_t ms, uint32_t used_kib) { return tick(watch, ms, use_of(size, used_kib * KiB, 5, 5, 0), Bits{}, {}).use; };
    check(!at(0, 300) && !at(59999, 400), "nothing before 60 s");
    check(at(60000, 400), "once at 60 s");
    check(!at(61000, 500), "3/8 of the store, said at 60 s: the next eighth is at 512 KiB");
    check(at(62000, 513), "past the next eighth");
    check(!at(63000, 511) && !at(64000, 520), "nothing for going down or within an eighth");
    int lines = 2;
    for (uint32_t used = 640, i = 0; i < 40; ++i, used = std::min(used + 64, 1024u)) lines += at(65000 + i * 100, used) ? 1 : 0;
    check(lines <= 8 && lines >= 4, "at most 8 a session");
    ds::Watch full;
    const auto go = [&](uint64_t ms, uint32_t used_kib) { return tick(full, ms, use_of(size, used_kib * KiB, 5, 5, 0), Bits{}, {}).use; };
    int said = go(0, 0) ? 1 : 0;
    said += go(60000, 0) ? 1 : 0;
    for (uint32_t step = 1; step <= 8; ++step) said += go(60000 + step * 1000, step * 128) ? 1 : 0;
    check(said == 8, "an eighth at a time fills the 8 lines and no more");
}

// The VFX table Kiln makes for 4,096 (expand_runtime.h): 33.28's store and watch were written for 2,048 places.
void larger_table() {
    check(ds::plan(owners(), true).blocks == 0x800 && ds::plan(owners(), true, 2048).blocks == 0x800, "2,048 places: the game's blocks");
    check(ds::plan(owners(), true, 4096).blocks == 0x1000, "4,096 places: a block for each");
    check(ds::plan(owners(), false, 4096).blocks == 0x800 && ds::plan(ds::sum({}), true, 4096).blocks == 0x800,
          "a store that is not grown keeps them");
    {
        // 2,485 effects of More Spells' average size: more than one store holds
        const ds::Plan p = ds::plan(ds::sum(of("Big", 2485 * 1672, 2485)), true, 4096);
        check(p.need.effects == 2485 && p.size == ds::kMaxSize && ds::hold_limit(p) == 3584 * KiB, "2,485 effects: the store at its cap");
        same(ds::boot_line(p),
             "effect data: the game's 512 KiB and 4058 KiB of mods (Big 4058) in a store of 4096 KiB with room for 4096 effects at once. One "
             "store holds 4096 KiB at most: 474 KiB load when they first play",
             "what does not stay loaded is said once");
    }
    uint64_t pending[4096 / 64] = {};
    const auto set = [&](uint32_t i, bool on) {
        pending[i / 64] = on ? pending[i / 64] | uint64_t{1} << (i % 64) : pending[i / 64] & ~(uint64_t{1} << (i % 64));
    };
    const ds::Use use = use_of(1024 * KiB, 400 * KiB, 100, 100, 0);
    const auto nothing = [](uint32_t) { return 0u; };
    ds::Watch watch;
    watch.hold(0);
    set(3000, true);
    check(!watch.tick(0, use, pending, {3000}, nothing).ready, "a held effect past 2,048 that is pending: not ready");
    set(3000, false);
    check(watch.tick(1000, use, pending, {3000}, nothing).ready, "ready once it is not");
    set(4095, true);
    watch.tick(2000, use, pending, {3000}, nothing);
    const auto said = watch.tick(3500, use, pending, {3000}, nothing);
    check(said.late.size() == 1 && said.late[0].index == 4095, "and a late one there is said");
}

// ---- what the watch reads ----
// The game's memory: VFX systems and their sets of pending bits, each a block of its own. A read that leaves its block fails, as one of
// memory that is not there does (game.cpp seh_read), and is remembered.
struct Memory {
    std::map<uintptr_t, std::vector<uint8_t>> blocks;
    std::vector<uintptr_t> order;  // the addresses read, in order
    size_t most_pending = 0;       // the most bytes read from a set of pending bits
    uintptr_t unreadable = 0;
    bool left = false;

    bool read(uintptr_t a, void* out, size_t n) {
        order.push_back(a);
        if (a == unreadable) return false;
        for (const auto& [from, bytes] : blocks) {
            if (a < from || a >= from + bytes.size()) continue;
            if (n > bytes.size() - (a - from)) return left = true, false;
            if (from >= kSets) most_pending = std::max(most_pending, n);
            std::memcpy(out, bytes.data() + (a - from), n);
            return true;
        }
        return false;
    }
    template <class T>
    void put(uintptr_t a, T v) {
        for (auto& [from, bytes] : blocks)
            if (a >= from && a + sizeof v <= from + bytes.size()) std::memcpy(bytes.data() + (a - from), &v, sizeof v);
    }
    static constexpr uintptr_t kSets = 0x700000000;
};
constexpr uintptr_t kSystem = 0x600000000, kSet = Memory::kSets;
// Offsets of client 27410447, by hand: the test must not take them from the code under test.
constexpr ds::UseLayout kAt{0x1c60, 0x2130, 0x20f8, 0x2100, 0x800};

// A VFX system with its store and a table of `places`, as the game leaves it.
void make_system(Memory* m, uintptr_t sys, uintptr_t set, uint64_t places) {
    m->blocks[sys].assign(0x2200, 0);
    m->blocks[set].assign(places / 8, 0);
    const uint32_t numbers[] = {1024 * KiB, 0x1000, 600 * KiB, 424 * KiB, 120, 130};
    for (size_t i = 0; i < std::size(numbers); ++i) m->put(sys + 0x1c68 + 4 * i, numbers[i]);
    m->put(sys + 0x2130, uint32_t{7});
    m->put(sys + 0x20f8, uint64_t{set});
    m->put(sys + 0x2100, places);
}
void set_pending(Memory* m, uintptr_t set, uint32_t index) { m->put(set + index / 64 * 8, uint64_t{1} << (index % 64)); }
bool pending(const ds::Use& use, uint32_t index) { return (use.pending[index / 64] >> (index % 64)) & 1; }

void reading() {
    const auto read = [](Memory& m, ds::Use* out, uintptr_t sys = kSystem, const ds::UseLayout& at = kAt) {
        m.order.clear(), m.most_pending = 0, m.left = false;
        return ds::read_use([&m](uintptr_t a, void* to, size_t n) { return m.read(a, to, n); }, sys, at, out);
    };
    {
        Memory m;
        make_system(&m, kSystem, kSet, 2048);
        set_pending(&m, kSet, 2047);
        ds::Use use;
        check(read(m, &use) && use.size == 1024 * KiB && use.free == 600 * KiB && use.used == 424 * KiB && use.effects == 120 && use.most == 130 &&
                  use.idle == 7,
              "the store's numbers are read from their places");
        check(pending(use, 2047) && m.most_pending == 256 && !m.left, "the game's table: its 2,048 pending bits and no byte more");
        // The game writes a new set's pointer first and its count after it: read the other way round, a count is never larger than the set.
        const auto count = std::find(m.order.begin(), m.order.end(), kSystem + 0x2100), pointer = std::find(m.order.begin(), m.order.end(), kSystem + 0x20f8);
        check(count != m.order.end() && pointer != m.order.end() && count < pointer, "the count is read before the pointer");
    }
    {
        Memory m;
        make_system(&m, kSystem, kSet, 4096);
        set_pending(&m, kSet, 2048), set_pending(&m, kSet, 4095);
        ds::Use use;
        check(read(m, &use) && pending(use, 2048) && pending(use, 4095) && !pending(use, 2047) && m.most_pending == 512, "the larger table: all 4,096");
        m.put(kSystem + 0x2100, uint64_t{0});  // the pointer is there, its count not yet
        ds::Use early;
        check(read(m, &early) && !pending(early, 2048) && m.most_pending == 256, "a set that is being made: the game's number of bits");
        m.put(kSystem + 0x2100, uint64_t{0x123456789});
        check(read(m, &early) && m.most_pending == 256, "a count that is none: the same");
        m.put(kSystem + 0x2100, uint64_t{4096});
        m.unreadable = kSystem + 0x2100;
        check(read(m, &early) && m.most_pending == 256, "a count that cannot be read: the same");
        m.unreadable = 0;
        ds::UseLayout old = kAt;
        old.pending_count = -1;
        check(read(m, &early, kSystem, old) && m.most_pending == 256, "a build that does not say where the count is: the same");
    }
    {
        Memory m;  // another loader's table
        make_system(&m, kSystem, kSet, 8192);
        set_pending(&m, kSet, 4095), set_pending(&m, kSet, 4096);
        ds::Use use;
        check(read(m, &use) && pending(use, 4095) && m.most_pending == 512, "a table of 8,192: as many as the watch covers");
    }
    {
        // the renderer made again: its new system answers, and the old one no more once the game has emptied it
        Memory m;
        make_system(&m, kSystem, kSet, 4096), make_system(&m, kSystem + 0x10000, kSet + 0x10000, 4096);
        set_pending(&m, kSet, 5), set_pending(&m, kSet + 0x10000, 3000);
        ds::Use use;
        check(read(m, &use, kSystem + 0x10000) && pending(use, 3000) && !pending(use, 5), "a second system: its own bits");
        m.put(kSystem + 0x20f8, uint64_t{0}), m.put(kSystem + 0x2100, uint64_t{0});
        ds::Use was;
        was.idle = 99;
        check(!read(m, &was) && was.idle == 99, "a system the game has taken apart: no answer, and nothing is changed");
        check(std::find(m.order.begin(), m.order.end(), uintptr_t{0}) == m.order.end(), "and its set, which is gone, is not looked for");
        check(!read(m, &was, 0) && m.order.empty(), "no system at all: nothing is read");
        check(!read(m, &was, 0x500000000) && was.idle == 99, "a system that is gone: no answer");
    }
    {
        Memory m;
        make_system(&m, kSystem, kSet, 4096);
        m.blocks.erase(kSet);
        ds::Use was;
        check(!read(m, &was), "pending bits that are gone: no answer");
        make_system(&m, kSystem, kSet, 4096);
        for (size_t i = 0; i < 6; ++i) m.put(kSystem + 0x1c68 + 4 * i, uint32_t{0});  // the game makes the store after the table
        check(!read(m, &was), "a store that is not made yet: no answer");
        make_system(&m, kSystem, kSet, 4096);
        m.put(kSystem + 0x1c68, uint32_t{8192 * KiB});
        check(!read(m, &was), "a size no store has: no answer");
        m.put(kSystem + 0x1c68, uint32_t{1024 * KiB}), m.put(kSystem + 0x1c68 + 12, uint32_t{1025 * KiB});
        check(!read(m, &was), "more in use than there is: no answer");
        m.put(kSystem + 0x1c68 + 12, uint32_t{424 * KiB});
        m.unreadable = kSystem + 0x2130;
        check(!read(m, &was), "one number that cannot be read: no answer");
    }
}

std::vector<std::string> warnings() {
    const ds::Need two = [] {
        auto v = of("More Spells", 386048);
        for (auto& e : of("War Horse", 36864)) v.push_back(e);
        return ds::sum(v);
    }();
    const ds::Need six = [] {
        auto v = of("More Spells", 386048);
        for (auto& e : of("Effect Room Test", 250920)) v.push_back(e);
        for (auto& e : of("War Horse", 36864)) v.push_back(e);
        for (auto& e : of("Ants", 2048)) v.push_back(e);
        for (auto& e : of("Bears", 1)) v.push_back(e);
        return ds::sum(v);
    }();
    ds::Use a = use_of(512 * KiB, 511 * KiB, 148, 148, 0);
    a.mods = two.mods;
    ds::Use b = use_of(1216 * KiB, 1213 * KiB, 283, 283, 0);
    b.mods = six.mods;
    return {
        ds::no_room_line("more-spells:fire_burst", 5 * KiB, a),
        ds::no_room_line("more-spells:lightning_bolt", 8 * KiB, b),
        ds::no_room_line("a game effect 5f5f5f5f-0000-4000-8000-000000000001", 24 * KiB, a),
    };
}

void doctor(const char* file) {
    std::string made;
    for (const auto& l : warnings()) made += l + "\n";
    std::ifstream in(file, std::ios::binary);
    const std::string have((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    same(have, made, "the warnings Kiln Doctor reads are effect_data_warnings.txt's");
}

}  // namespace

int main(int argc, char** argv) {
    if (argc == 3 && !std::strcmp(argv[1], "--write-warnings")) {
        std::ofstream out(argv[2], std::ios::binary);
        for (const auto& l : warnings()) out << l << "\n";
        return out ? 0 : 1;
    }
    sizes();
    sums();
    words();
    ready();
    late();
    use_lines();
    larger_table();
    reading();
    doctor(argc > 1 ? argv[1] : "");
    std::printf("data-store-test: %s\n", g_failed ? "FAILED" : "all passed");
    return g_failed ? 1 : 0;
}
