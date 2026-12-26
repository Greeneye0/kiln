// SPDX-License-Identifier: MIT
// The production reader on a main thread with two worlds and no game.
#include <windows.h>
#define __try try
#define __except(x) catch (...)
#include "../ranged.cpp"
#include <cassert>
#include <cstdio>

namespace {
using namespace ranged;
int delivered = 0, ended = 0, removed = 0;
KilnGameFuncFn before = nullptr;
KilnTickFn tick_pre = nullptr;
KilnWorldEventFn lifecycle = nullptr;
void KILN_CALL frame(uint32_t stopping) { ++(stopping ? ended : delivered); }
void check_delivery() {
    KilnApi core{};
    KilnGateFunctionsApi gate{};
    core.world = [](uint32_t) -> uintptr_t { return 0x2000; };
    core.on_world_thread = [](uint32_t kind) { return kind == KILN_WORLD_CLIENT; };
    core.subscribe_world_tick = [](KilnOwner, uint32_t kind, int32_t phase, KilnTickFn fn, void*, KilnHandle* h) -> KilnResult {
        assert(kind == KILN_WORLD_CLIENT && phase == KILN_TICK_PRE);
        tick_pre = fn;
        *h = 1;
        return KILN_OK;
    };
    core.subscribe_world = [](KilnOwner, KilnWorldEventFn fn, void*, KilnHandle* h) -> KilnResult {
        lifecycle = fn;
        *h = 2;
        return KILN_OK;
    };
    gate.header = {sizeof gate, KILN_GATE_FUNCTIONS_VERSION};
    gate.subscribe = [](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void*, KilnHandle* h) -> KilnResult {
        assert(desc->func_id == gf::core::simStep::kStableId && desc->phase == KILN_GF_PHASE_BEFORE);
        before = fn;
        *h = 4;
        return KILN_OK;
    };
    gate.unsubscribe = core.unsubscribe = [](KilnHandle h) -> KilnResult { removed |= int(h); return KILN_OK; };
    api = &core;
    gf::bind(&gate);
    assert(watch(&frame) == KILN_ERR_UNAVAILABLE && !tick_pre && !before);
    available = true;
    assert(watch(&frame) == KILN_OK && tick_pre && before && lifecycle);
    KilnCallFrame args{};
    KilnGameFuncCall call{};
    call.frame = &args;
    args.gpr[0] = 0x1000;  // a different world
    before(&call, nullptr);
    args.gpr[0] = 0x2000;
    args.gpr[1] = 1;
    before(&call, nullptr);
    assert(delivered == 0);
    tick_pre(nullptr, nullptr);
    args.gpr[1] = 0;
    before(&call, nullptr);
    assert(delivered == 2);
    KilnWorldEvent e{};
    e.kind = KILN_WORLD_CLIENT;
    e.event = KILN_WORLD_STOPPING;
    lifecycle(&e, nullptr);
    assert(ended == 1);
    assert(watch(nullptr) == KILN_OK && removed == 7);
    tick_pre(nullptr, nullptr); // a callback already in flight
    assert(!watching() && delivered == 2);
    gf::bind(nullptr);
    api = nullptr;
}
struct Source {
    struct World {
        unsigned char weapon[112]{}, sets[2]{}, slots[216]{}, inventory[96]{}, travel[16]{};
    } client{}, prediction{};
    bool loaded = true, predicted = true, page = true;
    unsigned reads = 0;
    Slice component(uintptr_t world, uint32_t hash, uint32_t entity) {
        ++reads;
        auto& w = world == 1 ? client : prediction;
        if ((world == 1 && !loaded) || (world == 2 && !predicted)) return {};
        if (entity == 9 && hash == 4 && page) return {w.inventory, sizeof w.inventory};
        if (entity != 3) return {};
        switch (hash) {
            case 1: return {w.weapon, sizeof w.weapon};
            case 2: return {w.sets, sizeof w.sets};
            case 3: return {w.slots, sizeof w.slots};
            case 5: return {w.travel, sizeof w.travel};
            default: return {};
        }
    }
};
}
int main() {
    Layout l{};
    l.ranged = 1; l.sets = 2; l.selection = 3; l.inventory = 4; l.teleport = 5;
    l.weapon_size = 112; l.type = 8; l.item = 56;
    l.action = 176; l.bars = 160; l.index = 192; l.stride = 12; l.count = 4;
    l.bow = 5; l.staff = 6; l.wand = 7;
    Source s;
    auto read = [&](bool own) {
        KilnRangedRow row{};
        row.entity = 3;
        observe(s, l, 1, own ? 2 : 0, row);
        return row;
    };
    auto& p = s.prediction;
    auto& c = s.client;
    assert(read(true).step == 1 && !read(false).kind);  // holstered
    p.weapon[0] = 1; p.weapon[56] = 123;  // quick aim from a non-ranged bar slot
    assert(read(true).step == 2 && read(true).kind == 1 && read(true).item == 123);
    assert(read(false).step == 1);  // never use a friend's prediction copy
    c.weapon[0] = 2; c.weapon[8] = 1; c.weapon[56] = 99;
    assert(read(false).step == 3 && read(false).kind == 2 && read(false).item == 99);
    s.predicted = false;
    assert(read(true).item == 99);  // lost prediction
    s.predicted = true;
    for (unsigned step = 1; step <= 4; ++step) {
        p.weapon[0] = step;
        p.weapon[8] = 2;
        assert(read(true).kind == 3 && read(true).step == step + 1);
    }
    p.weapon[0] = 5;
    assert(!read(true).step);
    p.weapon[0] = 1; p.weapon[8] = 3;
    assert(!read(true).step);
    p.weapon[8] = 0; p.weapon[56] = 0;
    assert(!read(true).step);
    p.weapon[0] = 0; p.weapon[56] = 99;  // Holster can retain a stale trigger
    p.sets[0] = 7; p.slots[192] = 11; p.slots[164] = 9;
    p.inventory[36] = 5; p.inventory[40] = 1;
    assert(read(true).step == 1 && read(true).item == 5 && read(true).kind == 3);
    p.sets[0] = 6; p.slots[176] = 41;
    assert(read(true).item == 41 && read(true).kind == 2);
    p.sets[0] = 5;
    assert(read(true).kind == 1);
    s.page = false; p.slots[176] = 0;
    assert(!read(true).step);  // missing page isn't a holster
    p.sets[0] = 1;
    assert(read(true).step == 1 && !read(true).kind && !read(true).item);
    c.travel[0] = 17;
    assert(read(true).travel == 17);
    s.loaded = false;
    assert(!read(true).step && !read(false).step);
    assert(!watching());  // no subscriber, even after direct reads
    check_delivery();
    std::puts("PASS ranged reader: prediction, remote, all five phases, action and bar, travel, unknown, both frame paths, detach");
}
