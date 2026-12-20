// SPDX-License-Identifier: MIT
// Host test of the Gate's raw tier (src/services/gate_core.cpp, DESIGN 5.1) against a fake Native-tier back-end
// (gate_test_support.h RawMem): classification (game data takes writes, game code takes patches, Kiln's image and unmapped
// memory take nothing), coverage (a raw write inside a mapped Kiln field), generation 0 kept as today (labelled, never
// refused for class or coverage: risk R3) and generation 1 refused, revert/drift on removal, NOW writes on the world thread,
// symbol refs resolved by the back-end, raw reads (classified, budgeted). G5a: raw rows named by the caller's ref, and
// note_raw / raw_closed (an old kiln.hooks write or patch the back-end applied itself: queued without waiting for a turn,
// recorded at the next turn, reverted at removal, a patch closed when the back-end restored it). module-unload: the module
// table forgets a module the loader unloads (a tombstone until a module loads there), reads in its old range asked of the
// system, module_caller's memory dropped. Run by test-gate-raw.sh (ASan/UBSan).
// raw_read_path.h ModuleTable counts an entry found under a live tombstone (broken()), as a KILN_DEBUG build does
#define KILN_RAW_READ_HOST_TEST 1
#include <algorithm>
#include <chrono>
#include <condition_variable>
#include <functional>
#include <future>
#include <map>
#include <memory>
#include <random>
#include <thread>
#include <utility>
#include <vector>

#include "gate_test_support.h"
#include "services/raw_read_path.h"

using namespace gt;
using kiln::gate::Gate;

namespace {

struct Fixture {
    Core core;
    std::unique_ptr<Gate> g;
    RawMem mem;
    KilnOwner svc = 0;
    uint64_t step = 0;
    Fixture() {
        core.world_thread[0] = std::this_thread::get_id();
        g = std::make_unique<Gate>(core.env());
        core.gate = g.get();
        svc = core.make("service:kiln-hooks");
        mem.build();
        g->register_raw(svc, &mem.backend);
        g->set_mod_order(ks(R"([{"mod":"new","gate":1},{"mod":"old","gate":0}])"));
    }
    void turn() { g->turn(KILN_WORLD_SERVER, ++step); }
    std::string addr(const uint8_t* base, size_t off, size_t n) {
        char b[64];
        std::snprintf(b, sizeof b, "addr:0x%llx:%zu", static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(base) + off), n);
        return b;
    }
    uint64_t raw(KilnOwner o, const std::string& ref, uint64_t value, uint32_t kind = KILN_GATE_RAW_WRITE, uint32_t flags = 0,
                 uint32_t removal = 0) {
        KilnGateWrite w{};
        w.size = sizeof w;
        w.kind = kind;
        w.ref = ks(ref);
        w.value = vi(static_cast<int64_t>(value));
        w.flags = flags;
        w.removal = removal;
        uint64_t t = 0;
        g->write(o, &w, &t);
        return t;
    }
    uint32_t u32(const uint8_t* base, size_t off) {
        uint32_t v;
        std::memcpy(&v, base + off, 4);
        return v;
    }
};

void test_classification() {
    Fixture f;
    const KilnOwner nw = f.core.make("mod:new"), old = f.core.make("mod:old");
    // game data takes writes, for both generations
    const uint64_t t1 = f.raw(nw, f.addr(f.mem.data, 0, 4), 0x11223344);
    f.turn();
    const KilnGateResult r1 = res(*f.g, t1);
    check(f.u32(f.mem.data, 0) == 0x11223344 && r1.outcome == KILN_GATE_APPLIED, "a raw write into game data applies at the turn");
    check(r1.before.i == 0 && r1.after.i == 0x11223344, "its result carries the bytes before and after");
    // game code: generation 1 refused (patch it instead), generation 0 kept as today and labelled
    const uint64_t t2 = f.raw(nw, f.addr(f.mem.code, 0, 2), 0x9090);
    const uint64_t t3 = f.raw(old, f.addr(f.mem.code, 8, 2), 0xcccc);
    f.turn();
    check(res(*f.g, t2).outcome == KILN_GATE_REFUSED && has(res(*f.g, t2).reason, "gate:raw_unsafe") && f.u32(f.mem.code, 0) == 0,
          "generation 1: a data write into game code is gate:raw_unsafe");
    check(res(*f.g, t3).outcome == KILN_GATE_APPLIED && has(res(*f.g, t3).reason, "labelled") && f.mem.code[8] == 0xcc,
          "generation 0: the same write is kept as today, labelled (R3)");
    // Kiln's own image and unmapped memory: refused for both
    const uint64_t t4 = f.raw(old, f.addr(f.mem.kiln, 0, 4), 1);
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_RAW_WRITE;
    w.ref = ks("addr:0x10:4");
    w.value = vi(1);
    uint64_t t5 = 0;
    f.g->write(old, &w, &t5);
    f.turn();
    check(has(res(*f.g, t4).reason, "gate:raw_unsafe") && has(res(*f.g, t5).reason, "gate:raw_unsafe"),
          "Kiln's image and unmapped memory: gate:raw_unsafe whatever the generation");
    // patches: game code takes them (now, the back-end holds them); data does not for generation 1
    const uint64_t p1 = f.raw(nw, f.addr(f.mem.code, 16, 2), 0xebfe, KILN_GATE_RAW_PATCH);
    check(res(*f.g, p1).outcome == KILN_GATE_APPLIED && f.mem.code[16] == 0xfe && f.mem.patches.size() == 1,
          "a patch of game code applies at once and the back-end holds it");
    const uint64_t p2 = f.raw(nw, f.addr(f.mem.data, 64, 2), 0x0101, KILN_GATE_RAW_PATCH);
    check(has(res(*f.g, p2).reason, "gate:raw_unsafe"), "generation 1: a patch of game data is refused (write it instead)");
    // the bytes of a longer write come as hex
    KilnGateWrite hw{};
    hw.size = sizeof hw;
    hw.kind = KILN_GATE_RAW_WRITE;
    const std::string r12 = f.addr(f.mem.data, 100, 12);
    hw.ref = ks(r12);
    hw.json = ks("0x0102030405060708090a0b0c");
    uint64_t th = 0;
    f.g->write(nw, &hw, &th);
    f.turn();
    check(res(*f.g, th).outcome == KILN_GATE_APPLIED && f.mem.data[100] == 1 && f.mem.data[111] == 12, "a 12-byte write from hex");
    hw.json = ks("0102");
    f.g->write(nw, &hw, &th);
    f.turn();
    check(has(res(*f.g, th).reason, "gate:not_exact"), "hex that does not match the ref's length: gate:not_exact");
}

void test_coverage() {
    Fixture f;
    const KilnOwner nw = f.core.make("mod:new"), old = f.core.make("mod:old");
    f.mem.covered_at = reinterpret_cast<uintptr_t>(f.mem.data) + 200;
    const uint64_t t1 = f.raw(nw, f.addr(f.mem.data, 200, 4), 7);
    const uint64_t t2 = f.raw(old, f.addr(f.mem.data, 202, 4), 7);
    f.turn();
    check(res(*f.g, t1).outcome == KILN_GATE_REFUSED && has(res(*f.g, t1).reason, "gate:raw_covered:creatureState.health"),
          "generation 1: a raw write inside a mapped field is gate:raw_covered:<field>");
    check(res(*f.g, t2).outcome == KILN_GATE_APPLIED && has(report(*f.g), R"("covered":"creatureState.health")"),
          "generation 0: kept as today, the report names the field it covers");
}

void test_removal_and_now() {
    Fixture f;
    const KilnOwner a = f.core.make("mod:new");
    f.raw(a, f.addr(f.mem.data, 300, 4), 0xaaaa);
    f.raw(a, f.addr(f.mem.data, 304, 4), 0xbbbb, KILN_GATE_RAW_WRITE, 0, KILN_GATE_REMOVAL_KEEP);
    f.raw(a, f.addr(f.mem.data, 308, 4), 0xcccc);
    f.turn();
    uint32_t game = 0x1234;
    std::memcpy(f.mem.data + 308, &game, 4);  // the game wrote it since
    f.core.revoke(a);
    f.turn();
    f.turn();
    check(f.u32(f.mem.data, 300) == 0, "removal: a raw write reverts with compare-before-write");
    check(f.u32(f.mem.data, 304) == 0xbbbb, "removal: KEEP leaves it");
    check(f.u32(f.mem.data, 308) == 0x1234 && has(report(*f.g), "drifted"), "removal: a drifted raw value stays");
    // NOW: on the world thread, at once
    const KilnOwner b = f.core.make("mod:new");
    const uint64_t t = f.raw(b, f.addr(f.mem.data, 400, 4), 0x55, KILN_GATE_RAW_WRITE, KILN_GATE_NOW);
    check(f.u32(f.mem.data, 400) == 0x55 && res(*f.g, t).outcome == KILN_GATE_APPLIED, "NOW on the world thread: applied at once");
    f.core.world_thread[0] = std::thread::id();
    const uint64_t t2 = f.raw(b, f.addr(f.mem.data, 404, 4), 0x66, KILN_GATE_RAW_WRITE, KILN_GATE_NOW);
    check(f.u32(f.mem.data, 404) == 0 && has(res(*f.g, t2).reason, "gate:wrong_thread"), "NOW off the world thread: gate:wrong_thread");
    f.core.world_thread[0] = std::this_thread::get_id();
    // a patch's owner revoked: the back-end restores it (today's kiln.hooks rule), the report says so
    const uint64_t p = f.raw(b, f.addr(f.mem.code, 32, 1), 0xc3, KILN_GATE_RAW_PATCH);
    check(res(*f.g, p).outcome == KILN_GATE_APPLIED && f.mem.code[32] == 0xc3, "patch applied");
    f.mem.revoke_patches(b);
    f.core.revoke(b);
    f.turn();
    check(f.mem.code[32] == 0 && has(report(*f.g), R"("outcome":"restored")"), "a revoked owner's patch: restored by the back-end, reported");
}

void test_refs_and_reads() {
    Fixture f;
    const KilnOwner a = f.core.make("mod:new");
    // symbol refs are resolved by the back-end
    const uint64_t t = f.raw(a, "sym:test/counter+0x10:4", 0x42);
    f.turn();
    check(res(*f.g, t).outcome == KILN_GATE_APPLIED && f.u32(f.mem.data, 0x10) == 0x42, "raw[sym:...]: the back-end resolves the symbol");
    const uint64_t t2 = f.raw(a, "sym:nope+0:4", 1);
    check(has(res(*f.g, t2).reason, "does not resolve"), "an unknown symbol: refused, it does not resolve");
    KilnGateField fl{};
    fl.size = sizeof fl;
    KilnGateKey k{};
    check(f.g->resolve(ks("raw[sym:test/counter+0x10:4]"), &fl, &k) == KILN_OK && k.a == reinterpret_cast<uintptr_t>(f.mem.data) + 0x10 && k.b == 4,
          "resolve(raw[sym:...]): address and length");
    // raw reads: classified, budgeted, never journaled
    uint32_t v = 0;
    check(f.g->raw_read(a, ks("raw[sym:test/counter+0x10:4]"), 0, &v, 4) == KILN_OK && v == 0x42, "raw_read by ref");
    check(f.g->raw_read(a, KilnStr{nullptr, 0}, reinterpret_cast<uintptr_t>(f.mem.data) + 0x10, &v, 4) == KILN_OK, "raw_read by address");
    check(f.g->raw_read(a, KilnStr{nullptr, 0}, 0x20, &v, 4) == KILN_ERR_UNAVAILABLE, "raw_read of unmapped memory: UNAVAILABLE (gate:raw_unsafe)");
    f.g->config().frame_reads = 2;
    f.g->config().frame_hard = true;
    int ok = 0;
    for (int i = 0; i < 4; ++i) ok += f.g->raw_read(a, KilnStr{nullptr, 0}, reinterpret_cast<uintptr_t>(f.mem.data), &v, 4) == KILN_OK;
    check(ok == 0, "raw reads count against the owner's frame budget (strict: refused past it)");
    // without a back-end
    Core core;
    core.world_thread[0] = std::this_thread::get_id();
    Gate g(core.env());
    core.gate = &g;
    const KilnOwner o = core.make("mod:x");
    KilnGateWrite w{};
    w.size = sizeof w;
    w.kind = KILN_GATE_RAW_WRITE;
    w.ref = ks("addr:0x1000:4");
    uint64_t tt = 0;
    g.write(o, &w, &tt);
    g.turn(0, 1);
    check(has(res(g, tt).reason, "gate:no_binder"), "no Native-tier back-end: gate:no_binder");
    // a raw ref is not a ONCE field, and a ONCE field takes no raw kind
    KilnGateWrite once{};
    once.size = sizeof once;
    once.kind = KILN_GATE_ONCE;
    once.ref = ks("raw[addr:0x1000:4]");
    g.write(o, &once, &tt);
    check(has(res(g, tt).reason, "RAW_WRITE"), "a ONCE write of a raw ref is refused (raw entries take RAW_WRITE or RAW_PATCH)");
}

// G5a: a raw row is named by the ref its caller gave (a symbol), with its address beside it
void test_ref_text() {
    Fixture f;
    const KilnOwner a = f.core.make("mod:new");
    f.raw(a, "sym:test/counter+0x10:4", 0x42);
    f.turn();
    const std::string rep = report(*f.g);
    check(has(rep, R"("ref":"sym:test/counter+0x10:4")") && has(rep, R"("at":")" + f.addr(f.mem.data, 0x10, 4) + "\""),
          "the report names a raw row by its symbol ref, its address in \"at\"");
    f.core.revoke(a);
    f.turn();
    f.turn();
    check(f.u32(f.mem.data, 0x10) == 0 && has(report(*f.g), "raw[sym:test/counter+0x10:4]"),
          "its removal row names the symbol ref too");
    const KilnOwner b = f.core.make("mod:new");
    f.raw(b, f.addr(f.mem.data, 0x20, 4), 9);
    f.turn();
    f.core.revoke(b);
    f.turn();
    f.turn();
    check(has(report(*f.g), "raw[" + f.addr(f.mem.data, 0x20, 4) + "]"), "an address ref's removal row prints the address form (hex)");
}

kiln::gate::RawNote note(uintptr_t a, const std::string& before, const std::string& after, uint32_t kind = KILN_GATE_RAW_WRITE,
                         KilnHandle patch = 0, uint32_t removal = 0) {
    kiln::gate::RawNote n;
    n.address = a, n.before = before, n.after = after, n.kind = kind, n.patch = patch, n.removal = removal;
    n.source = "kiln.hooks write";
    return n;
}
std::string le32(uint32_t v) { return std::string(reinterpret_cast<const char*>(&v), 4); }

std::function<void()> g_inside_write;  // runs inside the fake back-end's write (a turn's raw write)

// G5a: what the back-end applied itself is recorded at the next turn, owned, classified, reverted at removal
void test_note_raw() {
    Fixture f;
    const KilnOwner old = f.core.make("mod:old"), nw = f.core.make("mod:new");
    uint8_t* d = f.mem.data;
    const uintptr_t a500 = reinterpret_cast<uintptr_t>(d) + 500;
    // the back-end wrote the bytes already (an old kiln.hooks write); the Gate only records them
    std::memcpy(d + 500, le32(0x77).data(), 4);
    check(f.g->note_raw(old, note(a500, le32(0), le32(0x77))) == KILN_OK, "note_raw queues an applied raw write");
    check(!has(report(*f.g), f.addr(d, 500, 4)), "nothing is recorded before the turn");
    f.turn();
    const std::string rep = report(*f.g);
    check(f.u32(d, 500) == 0x77 && has(rep, R"("ref":")" + f.addr(d, 500, 4) + R"(","kind":"write","who":"old","generation":0,"class":"data")") &&
              has(rep, R"("source":"kiln.hooks write")"),
          "at the turn it is the owner's raw row: who, generation, class and source; the bytes stay as written");
    check(has(journal(*f.g, "raw[" + f.addr(d, 500, 4) + "]"), R"("before":"00000000","after":"77000000")"),
          "the journal keeps the bytes before and after");
    // a generation-1 owner's note into game code: labelled, never refused (the bytes are there already)
    f.mem.code[40] = 0x90;
    const uintptr_t c40 = reinterpret_cast<uintptr_t>(f.mem.code) + 40;
    check(f.g->note_raw(nw, note(c40, std::string(1, '\0'), std::string(1, '\x90'))) == KILN_OK, "a generation-1 note into code is taken");
    f.turn();
    check(f.mem.code[40] == 0x90 && has(report(*f.g), "labelled: game code (written through kiln.hooks"),
          "a noted write is labelled with its class, never refused");
    // KEEP, drifted and reverted at the owner's removal
    const uintptr_t a504 = a500 + 4, a508 = a500 + 8;
    std::memcpy(d + 504, le32(0x88).data(), 4);
    std::memcpy(d + 508, le32(0x99).data(), 4);
    f.g->note_raw(old, note(a504, le32(0), le32(0x88), KILN_GATE_RAW_WRITE, 0, KILN_GATE_REMOVAL_KEEP));
    f.g->note_raw(old, note(a508, le32(0), le32(0x99)));
    f.turn();
    std::memcpy(d + 508, le32(0x1234).data(), 4);  // the game wrote it since
    f.core.revoke(old);
    f.turn();
    f.turn();
    check(f.u32(d, 500) == 0, "removal: a noted write reverts with compare-before-write");
    check(f.u32(d, 504) == 0x88, "removal: a noted KEEP write stays");
    check(f.u32(d, 508) == 0x1234 && has(report(*f.g), "drifted"), "removal: a noted write the game changed since stays (drifted)");
    // a note whose owner went before the turn: its row starts orphaned, removed with the owner's others
    const KilnOwner gone = f.core.make("mod:old");
    std::memcpy(d + 600, le32(0x55).data(), 4);
    f.g->note_raw(gone, note(reinterpret_cast<uintptr_t>(d) + 600, le32(0), le32(0x55)));
    f.core.revoke(gone);
    f.turn();
    f.turn();
    f.turn();
    check(f.u32(d, 600) == 0, "a note of an owner revoked before its turn is reverted with the owner's rows");
    // one owner writing one place every step: one row (its first bytes before, its last after), reverted to the first
    const KilnOwner often = f.core.make("mod:old");
    const uintptr_t a700 = reinterpret_cast<uintptr_t>(d) + 700;
    for (uint32_t i = 1; i <= 50; ++i) {
        std::memcpy(d + 700, le32(i).data(), 4);
        f.g->note_raw(often, note(a700, le32(i - 1), le32(i)));
        if (i % 10 == 0) f.turn();
    }
    const std::string rep2 = report(*f.g);
    size_t rows = 0;
    for (size_t at = rep2.find("\"ref\":\"" + f.addr(d, 700, 4) + "\""); at != std::string::npos;
         at = rep2.find("\"ref\":\"" + f.addr(d, 700, 4) + "\"", at + 1))
        ++rows;
    check(rows == 1 && has(rep2, "\"writes\":50"), "50 noted writes of one owner to one place: one raw row, 50 writes");
    check(has(journal(*f.g, "raw[" + f.addr(d, 700, 4) + "]"), R"("before":"00000000","after":"32000000")"),
          "...its bytes before the first write and after the last");
    f.core.revoke(often);
    f.turn();
    f.turn();
    check(f.u32(d, 700) == 0, "...and its removal puts back the bytes before the first");
    // arguments
    check(f.g->note_raw(0, note(a500, le32(0), le32(1))) == KILN_ERR_INVALID_ARGUMENT, "owner 0: INVALID_ARGUMENT");
    check(f.g->note_raw(nw, note(a500, std::string(2, '\0'), le32(1))) == KILN_ERR_INVALID_ARGUMENT, "before and after of two lengths: INVALID_ARGUMENT");
    check(f.g->note_raw(nw, note(a500, std::string(4097, '\0'), std::string(4097, '\0'))) == KILN_ERR_INVALID_ARGUMENT, "more than 4096 bytes: INVALID_ARGUMENT");
    check(f.g->note_raw(gone, note(a500, le32(0), le32(1))) == KILN_ERR_REVOKED, "a revoked owner: REVOKED");
}

// G5a: an old kiln.hooks patch stays open at its owner's revoke until the back-end says it restored it
void test_noted_patch() {
    Fixture f;
    const KilnOwner old = f.core.make("mod:old");
    const uintptr_t c = reinterpret_cast<uintptr_t>(f.mem.code) + 64;
    f.mem.code[64] = 0xc3;  // the back-end patched it (kiln.hooks patch), handle 77
    f.g->note_raw(old, note(c, std::string(1, '\0'), std::string(1, '\xc3'), KILN_GATE_RAW_PATCH, 77));
    f.turn();
    check(has(report(*f.g), R"("kind":"patch","who":"old","generation":0,"class":"code")"), "a noted patch is the owner's raw row");
    f.core.revoke(old);
    f.turn();
    f.turn();
    check(!has(report(*f.g), R"("outcome":"restored")"), "revoked: a noted patch stays open (kiln.hooks restores it on revoke_owner)");
    check(f.g->raw_closed(77, "restored") == KILN_OK, "raw_closed queues the back-end's restore");
    f.turn();
    check(has(report(*f.g), R"("outcome":"restored")") && has(report(*f.g), "raw[" + f.addr(f.mem.code, 64, 1) + "]"),
          "the next turn closes it: restored, with its removal row");
    check(f.g->raw_closed(0, "restored") == KILN_ERR_INVALID_ARGUMENT, "raw_closed(0): INVALID_ARGUMENT");
}

// G5a: note_raw never waits for a running turn (an old kiln.hooks write from a job thread)
void test_note_raw_never_waits() {
    Fixture f;
    const KilnOwner a = f.core.make("mod:old"), b = f.core.make("mod:old");
    auto orig_write = f.mem.backend.write;
    f.mem.backend.write = [](void* u, uintptr_t addr, const void* bytes, size_t n) -> KilnResult {
        if (g_inside_write) {
            auto once = std::move(g_inside_write);  // runs once; not destroyed while it runs
            g_inside_write = nullptr;
            once();
        }
        auto* m = static_cast<RawMem*>(u);
        if (!m->in(m->data, addr, n)) return KILN_ERR_UNAVAILABLE;
        std::memcpy(reinterpret_cast<void*>(addr), bytes, n);
        return KILN_OK;
    };
    f.g->register_raw(f.svc, &f.mem.backend);
    bool returned = false;
    const uintptr_t a700 = reinterpret_cast<uintptr_t>(f.mem.data) + 700;
    g_inside_write = [&] {
        auto fut = std::async(std::launch::async, [&] { return f.g->note_raw(b, note(a700, le32(0), le32(5))); });
        returned = fut.wait_for(std::chrono::seconds(2)) == std::future_status::ready && fut.get() == KILN_OK;
    };
    f.raw(a, f.addr(f.mem.data, 704, 4), 3);  // this turn's raw write runs the back-end inside the turn
    f.turn();
    check(returned, "note_raw from another thread returns while a turn runs (it only queues)");
    f.turn();
    check(has(report(*f.g), f.addr(f.mem.data, 700, 4)), "the note is recorded at the next turn");
    (void)orig_write;
}

// review of G5a: a hot reload keeps an old mod's raw write (Memory.Write: write_owned's noted row), and the reloaded mod's
// later real removal still puts it back (D11). Kiln.Host introduces each mod's new owner to the Gate when it makes it
// (kiln.internal.gate owner_info), so the new instance counts as the same mod come back before it calls the Gate itself.
void test_reload_keeps_raw() {
    uint8_t* d = nullptr;
    auto at = [&](size_t off) { return reinterpret_cast<uintptr_t>(d) + off; };
    auto introduce = [](Gate& g, KilnOwner o) {
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        return g.owner_info(o, &info);
    };
    {
        // mod_reload BEGIN..END (Kiln.Host's hot reload); the new instance writes the place again, another value
        Fixture f;
        d = f.mem.data;
        const KilnOwner o1 = f.core.make("mod:mw");
        std::memcpy(d + 800, le32(0x77).data(), 4);
        f.g->note_raw(o1, note(at(800), le32(0), le32(0x77)));
        f.turn();
        f.g->mod_reload(ks("mw"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(o1);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 800) == 0x77, "reload: the old instance's raw write stays while the reload runs");
        const KilnOwner o2 = f.core.make("mod:mw");
        check(introduce(*f.g, o2) == KILN_OK, "reload: the new instance is introduced to the Gate");
        std::memcpy(d + 800, le32(0x88).data(), 4);
        f.g->note_raw(o2, note(at(800), le32(0x77), le32(0x88)));
        f.g->mod_reload(ks("mw"), KILN_GATE_RELOAD_END);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 800) == 0x88 && !has(report(*f.g), "reverted"), "reload: nothing is reverted (the same mod came back)");
        check(f.g->stats(KILN_WORLD_SERVER).orphans == 0, "reload: no raw row stays orphaned after the reload's end");
        f.core.revoke(o2);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 800) == 0, "the reloaded mod's real removal puts back the bytes before its first write (newest row first)");
    }
    {
        // the new instance has not called the Gate yet (a mod that wrote at world start): introduced only
        Fixture f;
        d = f.mem.data;
        const KilnOwner o1 = f.core.make("mod:quiet");
        std::memcpy(d + 900, le32(0x55).data(), 4);
        f.g->note_raw(o1, note(at(900), le32(0), le32(0x55)));
        f.turn();
        f.g->mod_reload(ks("quiet"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(o1);
        f.turn();
        const KilnOwner o2 = f.core.make("mod:quiet");
        introduce(*f.g, o2);
        f.g->mod_reload(ks("quiet"), KILN_GATE_RELOAD_END);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 900) == 0x55, "reload, new instance quiet: the old instance's raw write stays");
        check(f.g->stats(KILN_WORLD_SERVER).orphans == 0, "reload, new instance quiet: its row is the new instance's (not orphaned)");
        f.core.revoke(o2);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 900) == 0, "reload, new instance quiet: its real removal reverts the write");
    }
    {
        // a reload Kiln.Host did not announce (no mod_reload): the new owner within the grace
        Fixture f;
        d = f.mem.data;
        const KilnOwner o1 = f.core.make("mod:fast");
        std::memcpy(d + 1000, le32(0x66).data(), 4);
        f.g->note_raw(o1, note(at(1000), le32(0), le32(0x66)));
        f.turn();
        f.core.revoke(o1);
        const KilnOwner o2 = f.core.make("mod:fast");
        introduce(*f.g, o2);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 1000) == 0x66, "a quick reload keeps the raw write");
        f.core.revoke(o2);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 1000) == 0, "...and the reloaded mod's removal reverts it");
    }
    {
        // reloaded again before the first reload's grace turn passed (finding 21 of the player Gate review): the old
        // instance's raw write is still an orphan then; it stays through the second reload and is the third instance's
        Fixture f;
        d = f.mem.data;
        const KilnOwner o1 = f.core.make("mod:twice");
        std::memcpy(d + 1200, le32(0x33).data(), 4);
        f.g->note_raw(o1, note(at(1200), le32(0), le32(0x33)));
        f.turn();
        f.g->mod_reload(ks("twice"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(o1);
        f.turn();
        const KilnOwner o2 = f.core.make("mod:twice");
        introduce(*f.g, o2);
        f.g->mod_reload(ks("twice"), KILN_GATE_RELOAD_END);
        f.turn();
        f.g->mod_reload(ks("twice"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(o2);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 1200) == 0x33, "reloaded twice in quick succession: the raw write stays through the second reload");
        const KilnOwner o3 = f.core.make("mod:twice");
        introduce(*f.g, o3);
        f.g->mod_reload(ks("twice"), KILN_GATE_RELOAD_END);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 1200) == 0x33 && f.g->stats(KILN_WORLD_SERVER).orphans == 0, "...and is the third instance's after it");
        f.core.revoke(o3);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 1200) == 0, "...whose real removal reverts it");
    }
    {
        // a reload whose mod did not come back (its load failed): the write goes, as an unload's (holds and ONCE alike)
        Fixture f;
        d = f.mem.data;
        const KilnOwner o1 = f.core.make("mod:gone");
        std::memcpy(d + 1100, le32(0x44).data(), 4);
        f.g->note_raw(o1, note(at(1100), le32(0), le32(0x44)));
        f.turn();
        f.g->mod_reload(ks("gone"), KILN_GATE_RELOAD_BEGIN);
        f.core.revoke(o1);
        for (int i = 0; i < 3; ++i) f.turn();
        f.g->mod_reload(ks("gone"), KILN_GATE_RELOAD_END);
        for (int i = 0; i < 4; ++i) f.turn();
        check(f.u32(d, 1100) == 0 && f.g->stats(KILN_WORLD_SERVER).orphans == 0,
              "a reload that did not bring the mod back reverts its write after the reload's end");
    }
}

// review of G5a: coalescing one owner's noted writes of one place never hides a value someone else wrote in between
void test_coalescing_keeps_others() {
    {
        // another mod wrote the place between two of A's writes: A's second write is its own row, so A's removal puts
        // back the other mod's value, and both removed in one turn unwind to the bytes before A's first write
        Fixture f;
        uint8_t* d = f.mem.data;
        const uintptr_t a = reinterpret_cast<uintptr_t>(d) + 1300;
        const KilnOwner ma = f.core.make("mod:a"), mb = f.core.make("mod:b");
        std::memcpy(d + 1300, le32(1).data(), 4);
        f.g->note_raw(ma, note(a, le32(0), le32(1)));
        std::memcpy(d + 1300, le32(7).data(), 4);
        f.g->note_raw(mb, note(a, le32(1), le32(7)));
        std::memcpy(d + 1300, le32(2).data(), 4);
        f.g->note_raw(ma, note(a, le32(7), le32(2)));
        f.turn();
        f.core.revoke(ma);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 1300) == 7, "A's removal puts back B's value written between A's writes (7), not the bytes before A's first (0)");
        Fixture g;
        d = g.mem.data;
        const uintptr_t b = reinterpret_cast<uintptr_t>(d) + 1300;
        const KilnOwner ga = g.core.make("mod:a"), gb = g.core.make("mod:b");
        std::memcpy(d + 1300, le32(2).data(), 4);
        g.g->note_raw(ga, note(b, le32(0), le32(1)));
        g.g->note_raw(gb, note(b, le32(1), le32(7)));
        g.g->note_raw(ga, note(b, le32(7), le32(2)));
        g.turn();
        g.core.revoke(ga);
        g.core.revoke(gb);
        for (int i = 0; i < 3; ++i) g.turn();
        check(g.u32(d, 1300) == 0 && !has(report(*g.g), "drifted"), "both removed in one turn: the place unwinds to 0, nothing drifted");
    }
    {
        // the game changed the place between two of A's writes: A's removal puts back the game's value beneath A's last
        // write (50), not a stale one from before its first (0)
        Fixture f;
        uint8_t* d = f.mem.data;
        const uintptr_t a = reinterpret_cast<uintptr_t>(d) + 1400;
        const KilnOwner ma = f.core.make("mod:a");
        std::memcpy(d + 1400, le32(2).data(), 4);
        f.g->note_raw(ma, note(a, le32(0), le32(1)));
        f.g->note_raw(ma, note(a, le32(50), le32(2)));
        f.g->note_raw(ma, note(a, le32(2), le32(2)));  // the same value again, nothing changed it in between
        f.turn();
        const std::string rep = report(*f.g);
        check(has(rep, "\"writes\":3"), "one owner's writes of one place stay one row");
        f.core.revoke(ma);
        for (int i = 0; i < 3; ++i) f.turn();
        check(f.u32(d, 1400) == 50, "A's removal puts back the game's value beneath its last write (50), not a stale one (0)");
    }
}

// review of G5a: the 4,096-row bound drops rows with nothing to revert first (closed ones, then kept ones: an old native
// mod's ownerless writes), never a mod's write that its removal must still put back while such rows are there
void test_row_bound_keeps_revertible() {
    Fixture f;
    uint8_t* d = f.mem.data;
    const KilnOwner mod = f.core.make("mod:a"), dll = f.core.make("hooks:old-native.dll");
    std::memcpy(d + 0, le32(5).data(), 4);
    f.g->note_raw(mod, note(reinterpret_cast<uintptr_t>(d), le32(0), le32(5)));
    f.turn();
    // the old native mod's ownerless writes (kept when it goes), one byte each at 4,096 places
    for (size_t i = 0; i < 4096; ++i) {
        uint8_t* p = i < 2048 ? d + 2048 + i : f.mem.code + (i - 2048);
        *p = 1;
        f.g->note_raw(dll, note(reinterpret_cast<uintptr_t>(p), std::string(1, '\0'), std::string(1, '\1'), KILN_GATE_RAW_WRITE, 0,
                                KILN_GATE_REMOVAL_KEEP));
        if (i % 512 == 511) f.turn();
    }
    for (int i = 0; i < 4; ++i) f.turn();
    f.core.revoke(mod);
    for (int i = 0; i < 3; ++i) f.turn();
    check(f.u32(d, 0) == 0, "past 4,096 raw rows a kept row goes first: the mod's write is still reverted at its removal");
}

// review of G5a: a server stop (session_end) is not a removal: a noted raw write stays through the mods' unload
void test_session_end_keeps_raw() {
    Fixture f;
    uint8_t* d = f.mem.data;
    const KilnOwner o = f.core.make("mod:stop");
    std::memcpy(d + 1200, le32(0x33).data(), 4);
    f.g->note_raw(o, note(reinterpret_cast<uintptr_t>(d) + 1200, le32(0), le32(0x33)));
    f.turn();
    f.g->session_ending(KILN_WORLD_SERVER);
    f.core.revoke(o);  // the mods unload before the final save
    // a mod whose write is noted and which unloads before the turn records it
    const KilnOwner late = f.core.make("mod:late");
    std::memcpy(d + 1204, le32(0x34).data(), 4);
    f.g->note_raw(late, note(reinterpret_cast<uintptr_t>(d) + 1204, le32(0), le32(0x34)));
    f.core.revoke(late);
    const uint64_t scans0 = f.g->stats(KILN_WORLD_SERVER).orphan_scans;
    for (int i = 0; i < 40; ++i) f.turn();
    check(f.u32(d, 1200) == 0x33 && f.u32(d, 1204) == 0x34 && !has(report(*f.g), "reverted"),
          "session end: noted raw writes are not reverted when the mods unload at a server stop");
    check(f.g->stats(KILN_WORLD_SERVER).orphan_scans - scans0 <= 2,
          "session end: rows waiting for the final save are looked at every 32 turns, not every turn");
}

// INT3 (review-g5b): ~500 noted writes a step, each to its own place, find their place's row through an index of the open
// rows: a few rows looked at per write, not every open row (it was O(n^2) per step); coalescing and order stay as they were
void test_int3_raw_index() {
    Fixture f;
    const KilnOwner old = f.core.make("mod:old"), other = f.core.make("mod:old2");
    uint8_t* d = f.mem.data;
    auto at = [&](size_t off) { return reinterpret_cast<uintptr_t>(d) + off; };
    constexpr size_t kPlaces = 500;
    for (uint32_t step = 1; step <= 4; ++step) {
        for (size_t i = 0; i < kPlaces; ++i) {
            std::memcpy(d + i * 8, le32(step).data(), 4);
            f.g->note_raw(old, note(at(i * 8), le32(step - 1), le32(step)));
        }
        f.turn();
    }
    const auto st = f.g->stats(KILN_WORLD_SERVER);
    const std::string rep = report(*f.g);
    size_t rows = 0;
    for (size_t p = rep.find("\"writes\":4"); p != std::string::npos; p = rep.find("\"writes\":4", p + 1)) ++rows;
    check(rows == kPlaces, "500 places written 4 times: 500 rows of 4 writes (" + std::to_string(rows) + ")");
    check(st.raw_looks <= 4 * kPlaces * 4, "rows looked at per noted write: a few, not every open row (" +
                                                std::to_string(st.raw_looks) + " for " + std::to_string(4 * kPlaces) + " writes)");
    // another writer in between still makes a row of its own, and overlapping places still split rows
    std::memcpy(d + 8, le32(0x99).data(), 4);
    f.g->note_raw(other, note(at(8), le32(4), le32(0x99)));
    std::memcpy(d + 8, le32(0x9a).data(), 4);
    f.g->note_raw(old, note(at(8), le32(0x99), le32(0x9a)));
    std::memcpy(d + 18, le32(0x77).data(), 4);  // overlaps the places at 16 and 24
    f.g->note_raw(old, note(at(18), le32(0), le32(0x77)));
    std::memcpy(d + 16, le32(5).data(), 4);
    f.g->note_raw(old, note(at(16), le32(4), le32(5)));
    f.turn();
    const std::string r2 = report(*f.g);
    size_t n8 = 0, n16 = 0;
    for (size_t p = r2.find(f.addr(d, 8, 4) + "\""); p != std::string::npos; p = r2.find(f.addr(d, 8, 4) + "\"", p + 1)) ++n8;
    for (size_t p = r2.find(f.addr(d, 16, 4) + "\""); p != std::string::npos; p = r2.find(f.addr(d, 16, 4) + "\"", p + 1)) ++n16;
    check(n8 >= 3, "another writer's row between two of one owner's: the later write is a row of its own (" + std::to_string(n8) + ")");
    check(n16 >= 2, "a place an overlapping row covers since: a row of its own (" + std::to_string(n16) + ")");
    f.core.revoke(other);
    f.core.revoke(old);
    for (int i = 0; i < 4; ++i) f.turn();
    check(f.u32(d, 0) == 0 && f.u32(d, 8 * 100) == 0, "removal: the coalesced rows revert to the bytes before the first write");
}

}  // namespace


// fix-step-perf (Codex perf finding 5): note_raw's room in the world queue is checked and taken at once, so notes from many
// threads together never queue past per_world_queue (the check before the push let them pass it together)
void test_note_raw_bound() {
    Fixture f;
    const KilnOwner o = f.core.make("mod:old");
    f.g->config().per_world_queue = 64;
    const uintptr_t at = reinterpret_cast<uintptr_t>(f.mem.data) + 800;
    std::atomic<int> taken{0}, full{0};
    std::atomic<bool> go{false};
    std::vector<std::thread> ts;
    for (int t = 0; t < 8; ++t)
        ts.emplace_back([&] {
            while (!go.load()) std::this_thread::yield();
            for (int i = 0; i < 200; ++i) {
                const KilnResult rc = f.g->note_raw(o, note(at, le32(0), le32(1)));
                (rc == KILN_OK ? taken : full) += 1;
            }
        });
    go = true;
    for (auto& t : ts) t.join();
    check(taken == 64 && full == 8 * 200 - 64, "eight threads' notes at once: exactly per_world_queue taken, the rest BUFFER_TOO_SMALL");
    f.turn();
    check(f.g->note_raw(o, note(at, le32(0), le32(1))) == KILN_OK, "after the turn took them, there is room again");
}

// fix-step-perf: with the soft budget a thread counts an owner's raw reads itself and settles them under the owner lock every
// 32 reads, at another owner, world or step, and after a revoke: the counts and the reads past the budget are the per-read
// ones once settled, a revoked owner's next read is REVOKED, and many threads reading at once lose nothing (Codex R4-05:
// the report settles what each thread's slot holds; it lost up to 32 reads a thread, those not settled when it ended)
uint64_t frame_over(Gate& g, const std::string& who) {
    const std::string rep = report(g);
    const std::string key = "{\"who\":\"" + who + "\"";
    const size_t at = rep.find(key);
    if (at == std::string::npos) return 0;
    const size_t end = rep.find('}', at), over = rep.find("\"frameOver\":", at);
    return over == std::string::npos || over > end ? 0 : std::stoull(rep.substr(over + 12));
}

void test_read_batches() {
    Fixture f;
    const KilnOwner a = f.core.make("mod:new"), b = f.core.make("mod:old");
    const uintptr_t at = reinterpret_cast<uintptr_t>(f.mem.data) + 0x10;
    f.g->config().frame_reads = 10;
    f.turn();
    uint32_t v = 0;
    int ok = 0;
    for (int i = 0; i < 25; ++i) ok += f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4) == KILN_OK;
    check(ok == 25, "soft budget: 25 reads past a budget of 10 all answer");
    f.turn();
    check(f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4) == KILN_OK && frame_over(*f.g, "new") == 15,
          "settled at the next step: 15 reads past the budget, as when every read took the lock");
    // another owner on the same thread settles the first one's batch
    for (int i = 0; i < 12; ++i) f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4);
    f.g->raw_read(b, KilnStr{nullptr, 0}, at, &v, 4);
    check(frame_over(*f.g, "new") == 15 + 3, "another owner's read settles the batch: 13 reads in this step, 3 past the budget");
    // a revoke ends every batch: the revoked owner's next read is REVOKED, the other's goes on
    for (int i = 0; i < 5; ++i) f.g->raw_read(b, KilnStr{nullptr, 0}, at, &v, 4);
    f.core.revoke(b);
    check(f.g->raw_read(b, KilnStr{nullptr, 0}, at, &v, 4) == KILN_ERR_REVOKED, "a revoked owner's read after its batch began: REVOKED");
    check(f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4) == KILN_OK, "another owner's read goes on");
    // the strict budget takes the lock per read and refuses past the budget at once
    f.turn();
    f.g->config().frame_hard = true;
    ok = 0;
    for (int i = 0; i < 12; ++i) ok += f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4) == KILN_OK;
    check(ok == 10, "strict budget: the 11th read of the step is refused");
    f.g->config().frame_hard = false;
    // eight threads at once (none a world thread: counted for the server world), every read past a budget of 0
    f.turn();
    f.g->config().frame_reads = 0;
    const uint64_t before = frame_over(*f.g, "new");
    constexpr int kThreads = 8, kReads = 20000;
    std::atomic<int> answered{0};
    const auto t0 = std::chrono::steady_clock::now();
    std::vector<std::thread> ts;
    for (int t = 0; t < kThreads; ++t)
        ts.emplace_back([&] {
            uint32_t x = 0;
            int n = 0;
            for (int i = 0; i < kReads; ++i) n += f.g->raw_read(a, KilnStr{nullptr, 0}, at, &x, 4) == KILN_OK;
            answered += n;
        });
    for (auto& t : ts) t.join();
    const double ns = std::chrono::duration<double, std::nano>(std::chrono::steady_clock::now() - t0).count() / (kThreads * kReads);
    f.g->raw_read(a, KilnStr{nullptr, 0}, at, &v, 4);  // one more read on this thread (it read nothing since the turn)
    const uint64_t counted = frame_over(*f.g, "new") - before;
    std::printf("bench: raw_read from %d threads at once: %.0f ns per read (wall over all reads)\n", kThreads, ns);
    check(answered == kThreads * kReads, "eight threads at once: every read answers");
    check(counted == static_cast<uint64_t>(kThreads * kReads) + 1, "eight threads at once, then one: every read is counted (" +
                                                                         std::to_string(counted) + ")");
}

// a thread that keeps its raw_read batch between the tasks it is given (run returns when the task has run)
struct Worker {
    std::mutex m;
    std::condition_variable cv;
    std::function<void()> task;
    bool stop = false;
    std::thread t{[this] {
        std::unique_lock l(m);
        for (;;) {
            cv.wait(l, [&] { return stop || task; });
            if (!task) return;
            task();
            task = nullptr;
            cv.notify_all();
        }
    }};
    void run(std::function<void()> f) {
        std::unique_lock l(m);
        task = std::move(f);
        cv.notify_all();
        cv.wait(l, [&] { return !task; });
    }
    ~Worker() {
        {
            std::lock_guard l(m);
            stop = true;
        }
        cv.notify_all();
        t.join();
    }
};

// Codex R2-07: two workers' batches across a step boundary. Both read 8 in a step; in the next one, worker A's first read
// moves the owner's count to the new step, then worker B reads: that step's reads past the budget are all counted (16
// against 10: 6), and the new step counts its own reads (2). Codex R4-05: the turn that began the new step settled both
// batches already, in their own step (it was A's read, then B's)
void test_batches_across_steps() {
    Fixture f;
    const KilnOwner o = f.core.make("mod:old"), other = f.core.make("mod:new");
    const uintptr_t at = reinterpret_cast<uintptr_t>(f.mem.data) + 0x20;
    f.g->config().frame_reads = 10;
    Worker wa, wb;
    auto reads = [&](Worker& w, KilnOwner who, int n) {
        w.run([&, who, n] {
            uint32_t v = 0;
            for (int i = 0; i < n; ++i) f.g->raw_read(who, KilnStr{nullptr, 0}, at, &v, 4);
        });
    };
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old");
    reads(wa, o, 8);
    reads(wb, o, 8);
    f.turn();
    reads(wa, o, 1);  // begins A's batch of this step (and settles its 8, if the turn had not)
    reads(wb, o, 1);  // ...and B's (its 8 in the step before)
    check(frame_over(*f.g, "old") - over0 == 6, "worker B's batch of the step before, settled after A began the next: 16 reads, 6 past the budget");
    reads(wa, other, 1);  // each worker's read of another owner settles its batch of this step
    reads(wb, other, 1);
    KilnGateFrame fr{};
    fr.size = sizeof fr;
    check(f.g->frame_open(o, KILN_WORLD_SERVER, &fr) == KILN_OK && fr.reads_left == 10 - 2, "...and this step counts its own 2 reads (8 of 10 left)");
    f.g->frame_close(&fr);
    check(frame_over(*f.g, "old") - over0 == 6, "...none of them past the budget");
}

// ---- Codex R2-01: read_owned over pages that change ---------------------------------------------------------------------
// A model of Windows' pages behind the Native tier's back-end, read through the functions hooks_gate.cpp's classify and
// read run (raw_read_path.h: classify_span, classify_now, copy_whole): four pages, each committed or decommitted, readable
// or no-access, and guarded. query is VirtualQuery (the run of pages like the asked one: game data when committed, readable
// and not guarded, else unmapped); copy is the SEH-guarded __movsb (byte by byte up to the first page it cannot read;
// touching a guard page clears its PAGE_GUARD and faults, as Windows does); put is the SEH-guarded copy from the bounce
// buffer into the caller's destination (refused when that cannot be written), scratch the bounce buffer over 512 bytes
// (null when it cannot be allocated: Codex R3-01). Windows' own faults and VirtualQuery are hooks_gate_test.exe's
// (Windows only).
struct Pages {
    static constexpr size_t kPage = 4096, kCount = 4;
    struct Page {
        bool committed = true, readable = true, guard = false;
    };
    alignas(16) uint8_t mem[kPage * kCount] = {};
    Page page[kCount];
    int queries = 0, copies = 0;
    bool dst_readonly = false;  // the caller's destination cannot be written
    bool no_scratch = false;    // the bounce buffer over 512 bytes cannot be allocated
    std::function<void()> between;  // once, between the class and the copy: another thread changes a page meanwhile
    KilnGateRawBackend backend{};
    uintptr_t at(size_t p, size_t off = 0) const { return reinterpret_cast<uintptr_t>(mem) + p * kPage + off; }
    bool inside(uintptr_t a) const { return a >= at(0) && a < at(kCount); }
    static bool same(const Page& x, const Page& y) { return x.committed == y.committed && x.readable == y.readable && x.guard == y.guard; }
    uint32_t query(uintptr_t a, uintptr_t* lo, uintptr_t* hi) {
        ++queries;
        if (!inside(a)) return *lo = a, *hi = a + kPage, KILN_GATE_RAW_UNMAPPED;
        const size_t p = (a - at(0)) / kPage;
        size_t q = p + 1;
        while (q < kCount && same(page[q], page[p])) ++q;
        *lo = at(p), *hi = at(q);
        return page[p].committed && page[p].readable && !page[p].guard ? KILN_GATE_RAW_GAME_DATA : KILN_GATE_RAW_UNMAPPED;
    }
    bool copy(void* dst, uintptr_t src, size_t n) {
        ++copies;
        if (between) std::exchange(between, nullptr)();
        auto* d = static_cast<uint8_t*>(dst);
        for (size_t i = 0; i < n; ++i) {
            if (!inside(src + i)) return false;
            Page& g = page[(src + i - at(0)) / kPage];
            if (g.guard) return g.guard = false, false;     // STATUS_GUARD_PAGE_VIOLATION: the guard is gone
            if (!g.committed || !g.readable) return false;  // STATUS_ACCESS_VIOLATION
            d[i] = mem[src + i - at(0)];
        }
        return true;
    }
    bool put(void* dst, const unsigned char* tmp, size_t n) {
        if (dst_readonly) return false;  // STATUS_ACCESS_VIOLATION writing the destination, caught by the guarded copy
        std::memcpy(dst, tmp, n);
        return true;
    }
    std::unique_ptr<unsigned char[]> scratch(size_t n) {
        return no_scratch ? nullptr : std::unique_ptr<unsigned char[]>(new unsigned char[n]);
    }
    void build() {
        for (size_t i = 0; i < sizeof mem; ++i) mem[i] = static_cast<uint8_t>(i * 7 + 1);
        backend.size = sizeof backend;
        backend.user = this;
        backend.classify = [](void* u, uintptr_t a, size_t n) -> uint32_t {
            auto* m = static_cast<Pages*>(u);
            return kiln::hooks::classify_span(a, n, [m](uintptr_t cur, uintptr_t* end) {
                return kiln::hooks::classify_now(cur, end, [m](uintptr_t x, uintptr_t* lo, uintptr_t* hi) { return m->query(x, lo, hi); });
            });
        };
        backend.read = [](void* u, uintptr_t a, void* out, size_t n) -> KilnResult {
            auto* m = static_cast<Pages*>(u);
            auto copy = [m](void* d, uintptr_t s, size_t k) { return m->copy(d, s, k); };
            auto put = [m](void* d, const unsigned char* t, size_t k) { return m->put(d, t, k); };
            auto scratch = [m](size_t k) { return m->scratch(k); };
            return out && n && kiln::hooks::copy_whole(out, a, n, copy, put, scratch) ? KILN_OK : KILN_ERR_UNAVAILABLE;
        };
        backend.write = [](void*, uintptr_t, const void*, size_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    }
};

void test_read_page_changes() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    uint8_t b[16];
    auto read = [&](uintptr_t a, size_t n) {
        std::memset(b, 0xee, sizeof b);
        return f.g->raw_read(o, KilnStr{nullptr, 0}, a, b, n);
    };
    auto untouched = [&] { return std::all_of(std::begin(b), std::end(b), [](uint8_t x) { return x == 0xee; }); };
    auto holds = [&](uintptr_t a, size_t n) { return std::memcmp(b, reinterpret_cast<const void*>(a), n) == 0; };
    auto left = [&] {
        KilnGateFrame fr{};
        fr.size = sizeof fr;
        f.g->frame_open(o, KILN_WORLD_SERVER, &fr);
        const uint32_t n = fr.reads_left;
        f.g->frame_close(&fr);
        return n;
    };
    f.g->config().frame_hard = true;  // strict: a refused read must not spend the budget
    f.g->config().frame_reads = 100;
    f.turn();
    // every read asks the system about the pages it reads at the time of the read: nothing is remembered between reads
    p.queries = 0;
    int ok = 0;
    for (int i = 0; i < 10; ++i) ok += read(p.at(0, 8 * i), 8) == KILN_OK && holds(p.at(0, 8 * i), 8);
    check(ok == 10 && p.queries == 10, "ten reads of one page: each answers its bytes and asks once (one VirtualQuery a read)");
    // a page that turns into a guard page after reads saw it readable: refused each time, its guard kept, nothing copied
    p.page[0].guard = true;
    const KilnResult g1 = read(p.at(0, 8), 8);
    const bool u1 = untouched();
    check(g1 == KILN_ERR_UNAVAILABLE && u1 && read(p.at(0, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[0].guard,
          "guard page set since: refused twice, the destination untouched, PAGE_GUARD kept");
    // no-access and decommitted since
    check(read(p.at(1, 16), 8) == KILN_OK, "a second page reads");
    p.page[1].readable = false;
    check(read(p.at(1, 16), 8) == KILN_ERR_UNAVAILABLE && untouched(), "made no-access since: refused, the destination untouched");
    p.page[1].readable = true, p.page[1].committed = false;
    check(read(p.at(1, 16), 8) == KILN_ERR_UNAVAILABLE && untouched(), "decommitted since: refused, the destination untouched");
    // a read across a page boundary whose second page changes
    const uintptr_t cross = p.at(3) - 4;
    check(read(cross, 8) == KILN_OK && holds(cross, 8), "a read across pages 2 and 3 reads");
    p.page[3].committed = false;
    check(read(cross, 8) == KILN_ERR_UNAVAILABLE && untouched(), "page 3 decommitted since: refused, none of page 2's bytes copied");
    p.page[3].committed = true;
    check(read(cross, 8) == KILN_OK && holds(cross, 8), "committed again: reads");
    p.page[3].guard = true;
    check(read(cross, 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[3].guard, "guarded since: refused, nothing copied, PAGE_GUARD kept");
    p.page[3].guard = false;
    // a page that changes between the class and the copy (another thread): refused, nothing copied
    p.between = [&] { p.page[3].readable = false; };
    check(read(cross, 8) == KILN_ERR_UNAVAILABLE && untouched(), "page 3 made no-access between the class and the copy: refused, nothing copied");
    p.page[3].readable = true;
    // the strict budget: 13 reads answered in this step, the refused ones spent none of it
    check(left() == 100 - 13, "strict budget: only the 13 reads that answered are counted (87 left)");
    // the soft budget (the default) counts what answered too
    f.g->config().frame_hard = false;
    f.g->config().frame_reads = 0;
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old");
    read(p.at(2, 8), 8);
    for (int i = 0; i < 3; ++i) {
        p.between = [&] { p.page[2].readable = false; };
        read(p.at(2, 8), 8);
        p.page[2].readable = true;
    }
    uint8_t x[8];
    f.g->raw_read(f.core.make("mod:new"), KilnStr{nullptr, 0}, p.at(2, 8), x, 8);  // another owner's read settles this thread's batch
    check(frame_over(*f.g, "old") - over0 == 1, "soft budget: of four reads one answered, one counted past a budget of 0");
}

// Codex R3-01: the bounce buffer's other two ways to fail. Its allocation (a read over 512 bytes) fails: refused before
// anything is copied, the destination untouched (it was copied straight into, so a source that faulted part-way left part
// of its bytes there). The caller's destination cannot be written: refused like an unreadable source, through the guarded
// copy into it (a plain memcpy's fault left kiln.gate raw_read, which has no handler, or became kiln.hooks'
// KILN_ERR_INTERNAL past the strict refund). Either way the strict budget's slot is given back.
void test_read_scratch_and_destination() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    std::vector<uint8_t> b(2048);
    auto read = [&](uintptr_t a, size_t n) {
        std::fill(b.begin(), b.end(), uint8_t{0xee});
        return f.g->raw_read(o, KilnStr{nullptr, 0}, a, b.data(), n);
    };
    auto untouched = [&] { return std::all_of(b.begin(), b.end(), [](uint8_t x) { return x == 0xee; }); };
    auto holds = [&](uintptr_t a, size_t n) { return std::memcmp(b.data(), reinterpret_cast<const void*>(a), n) == 0; };
    auto left = [&] {
        KilnGateFrame fr{};
        fr.size = sizeof fr;
        f.g->frame_open(o, KILN_WORLD_SERVER, &fr);
        const uint32_t n = fr.reads_left;
        f.g->frame_close(&fr);
        return n;
    };
    f.g->config().frame_hard = true;  // strict: a refused read must not spend the budget
    f.g->config().frame_reads = 100;
    f.turn();
    const uintptr_t big = p.at(1, 512);  // 1,024 bytes inside page 1: more than the 512 on the stack
    check(read(big, 1024) == KILN_OK && holds(big, 1024), "a 1,024-byte read goes through the heap bounce buffer");
    p.no_scratch = true;
    p.copies = 0;
    check(read(big, 1024) == KILN_ERR_UNAVAILABLE && untouched() && p.copies == 0,
          "its bounce buffer not allocated: refused before anything is copied, the destination untouched");
    const uintptr_t cross = p.at(3) - 512;  // 1,024 bytes over pages 2 and 3
    p.between = [&] { p.page[3].readable = false; };
    check(read(cross, 1024) == KILN_ERR_UNAVAILABLE && untouched(),
          "...and a read whose second page faults after its class was asked: none of the first page's bytes in the destination");
    p.between = nullptr;
    p.page[3].readable = true;
    check(read(p.at(1, 8), 8) == KILN_OK && holds(p.at(1, 8), 8), "...a read of 512 bytes or less still answers (the stack)");
    p.no_scratch = false;
    p.dst_readonly = true;
    check(read(p.at(1, 8), 8) == KILN_ERR_UNAVAILABLE && untouched(),
          "a destination that cannot be written: refused like an unreadable source (8 bytes, the stack)");
    check(read(big, 1024) == KILN_ERR_UNAVAILABLE && untouched(), "...1,024 bytes (the heap) too");
    p.dst_readonly = false;
    check(read(p.at(1, 8), 8) == KILN_OK && holds(p.at(1, 8), 8), "writable again: reads");
    check(left() == 100 - 3, "strict budget: only the 3 reads that answered are counted (97 left)");
}

// ---- fix-read-perf: classify_live (raw_read_path.h), the page check without VirtualQuery's walk -------------------------
// A model of Windows' pages behind the back-end's live classification: eight pages of one private allocation, each
// committed or not, readable or no-access, guarded, executable, in the working set or not (trimmed), and an image or not
// (another module mapped at addresses a freed allocation had). ws is QueryWorkingSetEx as win1 answers it (valid only in
// the working set, never for a guard, no-access or uncommitted page; prot and shared then); query is VirtualQuery (the run
// of pages like the asked one, and its allocation unless it is an image or free); copy is the guarded copy (it brings a
// trimmed page back into the working set; touching a guard page clears its PAGE_GUARD and faults). Windows' own pages
// are hooks_gate_test.exe's.
struct LivePages {
    static constexpr size_t kPage = kiln::hooks::kPageSize, kCount = 8;
    struct Page {
        bool allocated = true, committed = true, readable = true, guard = false, exec = false, resident = true, image = false;
        bool combined = false;  // review: Windows' page combining shared it (private memory, in no image)
    };
    alignas(4096) uint8_t mem[kPage * kCount] = {};
    Page page[kCount];
    int queries = 0, ws_calls = 0, guard_touches = 0, image_calls = 0;
    bool ws_fails = false;        // the QueryWorkingSetEx call fails
    bool ws_valid_guard = false;  // a hypothetical Windows that says valid (with PAGE_GUARD) for a guard page
    uint64_t gen = 1;             // the module count (a module loaded or went: it moves)
    uintptr_t query_below = 0;    // Wine's short runs
    kiln::hooks::RegionTypes<16> types;
    KilnGateRawBackend backend{};
    uintptr_t at(size_t p, size_t off = 0) const { return reinterpret_cast<uintptr_t>(mem) + p * kPage + off; }
    bool inside(uintptr_t a) const { return a >= at(0) && a < at(kCount); }
    size_t index(uintptr_t a) const { return (a - at(0)) / kPage; }
    static bool same(const Page& x, const Page& y) {
        return x.allocated == y.allocated && x.committed == y.committed && x.readable == y.readable && x.guard == y.guard &&
               x.exec == y.exec && x.image == y.image;
    }
    bool ws(uintptr_t first, size_t count, kiln::hooks::PageNow* out) {
        ++ws_calls;
        if (ws_fails) return false;
        for (size_t i = 0; i < count; ++i) {
            const uintptr_t a = first + i * kPage;
            out[i] = {};
            if (!inside(a)) continue;
            const Page& g = page[index(a)];
            if (g.guard && ws_valid_guard && g.committed) {
                out[i] = {true, 0x104, false};  // PAGE_READWRITE | PAGE_GUARD
                continue;
            }
            if (!g.allocated || !g.committed || !g.readable || g.guard || !g.resident) continue;
            out[i] = {true, g.exec ? 0x20u : 0x04u, g.image || g.combined};  // an image's untouched pages are shared
        }
        return true;
    }
    uint32_t query(uintptr_t a, uintptr_t* lo, uintptr_t* hi, kiln::hooks::Queried* q) {
        ++queries;
        if (!inside(a)) return *lo = a, *hi = a + kPage, KILN_GATE_RAW_UNMAPPED;
        const size_t p = index(a);
        size_t n = p + 1;
        while (n < kCount && same(page[n], page[p])) ++n;
        *lo = at(p), *hi = at(n);
        const Page& g = page[p];
        if (g.image) return KILN_GATE_RAW_OTHER_IMAGE;  // module_at keeps it in the module table
        if (g.allocated) q->alloc = at(0), q->kind = kiln::hooks::RegionKind::private_memory;
        if (!g.allocated || !g.committed || !g.readable || g.guard) return KILN_GATE_RAW_UNMAPPED;
        return g.exec ? KILN_GATE_RAW_OTHER_IMAGE : KILN_GATE_RAW_GAME_DATA;
    }
    bool copy(void* dst, uintptr_t src, size_t n) {
        auto* d = static_cast<uint8_t*>(dst);
        for (size_t i = 0; i < n; ++i) {
            if (!inside(src + i)) return false;
            Page& g = page[index(src + i)];
            if (g.guard) return ++guard_touches, g.guard = false, false;  // STATUS_GUARD_PAGE_VIOLATION: the guard is gone
            if (!g.allocated || !g.committed || !g.readable) return false;
            g.resident = true;  // a soft fault brings it back
            d[i] = mem[src + i - at(0)];
        }
        return true;
    }
    uint32_t classify(uintptr_t a, size_t n) {
        const uintptr_t stop = a + n;
        return kiln::hooks::classify_span(a, n, [&](uintptr_t cur, uintptr_t* end) {
            return kiln::hooks::classify_live(
                cur, stop, end, types, gen, query_below,
                [this](uintptr_t f, size_t c, kiln::hooks::PageNow* o) { return ws(f, c, o); },
                [this](uintptr_t x, uintptr_t* lo, uintptr_t* hi, kiln::hooks::Queried* q) { return query(x, lo, hi, q); },
                [this](uintptr_t x) { return ++image_calls, inside(x) ? page[index(x)].image : true; });
        });
    }
    void build() {
        for (size_t i = 0; i < sizeof mem; ++i) mem[i] = static_cast<uint8_t>(i * 7 + 1);
        backend.size = sizeof backend;
        backend.user = this;
        backend.classify = [](void* u, uintptr_t a, size_t n) -> uint32_t { return static_cast<LivePages*>(u)->classify(a, n); };
        backend.read = [](void* u, uintptr_t a, void* out, size_t n) -> KilnResult {
            auto* m = static_cast<LivePages*>(u);
            auto copy = [m](void* d, uintptr_t s, size_t k) { return m->copy(d, s, k); };
            auto put = [](void* d, const unsigned char* t, size_t k) { return std::memcpy(d, t, k), true; };
            return out && n && kiln::hooks::copy_whole(out, a, n, copy, put, kiln::hooks::heap_scratch) ? KILN_OK : KILN_ERR_UNAVAILABLE;
        };
        backend.write = [](void*, uintptr_t, const void*, size_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    }
};

void test_read_live_pages() {
    Fixture f;
    auto pages = std::make_unique<LivePages>();
    LivePages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    uint8_t b[16];
    auto read = [&](uintptr_t a, size_t n) {
        std::memset(b, 0xee, sizeof b);
        return f.g->raw_read(o, KilnStr{nullptr, 0}, a, b, n);
    };
    auto untouched = [&] { return std::all_of(std::begin(b), std::end(b), [](uint8_t x) { return x == 0xee; }); };
    auto holds = [&](uintptr_t a, size_t n) { return std::memcmp(b, reinterpret_cast<const void*>(a), n) == 0; };
    f.turn();
    // the first read asks VirtualQuery (the allocation is not an image); the next ones only the pages they touch
    int ok = 0;
    for (int i = 0; i < 10; ++i) ok += read(p.at(0, 8 * i), 8) == KILN_OK && holds(p.at(0, 8 * i), 8);
    check(ok == 10 && p.queries == 1 && p.ws_calls == 9, "ten reads of one page: one VirtualQuery, then one QueryWorkingSetEx a read");
    // every change since is seen at the next read: refused, nothing copied, no guard page ever touched
    p.page[0].guard = true;
    check(read(p.at(0, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() && read(p.at(0, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() &&
              p.page[0].guard,
          "a guard page since: refused twice, nothing copied, PAGE_GUARD kept");
    p.page[0].guard = false;
    p.page[1].readable = false;
    check(read(p.at(1, 16), 8) == KILN_ERR_UNAVAILABLE && untouched(), "no-access since: refused, nothing copied");
    p.page[1].readable = true, p.page[1].committed = false;
    check(read(p.at(1, 16), 8) == KILN_ERR_UNAVAILABLE && untouched(), "decommitted since: refused, nothing copied");
    p.page[1].committed = true;
    // a region split: the middle page of three made no-access; the pages beside it still read without VirtualQuery
    check(read(p.at(2, 8), 8) == KILN_OK && read(p.at(4, 8), 8) == KILN_OK, "pages 2 and 4 read");
    p.page[3].readable = false;
    int q0 = p.queries;
    check(read(p.at(2, 8), 8) == KILN_OK && holds(p.at(2, 8), 8) && read(p.at(4, 8), 8) == KILN_OK && holds(p.at(4, 8), 8) && p.queries == q0,
          "page 3 made no-access since: pages 2 and 4 still read, no VirtualQuery");
    check(read(p.at(3, 8), 8) == KILN_ERR_UNAVAILABLE && untouched(), "...page 3 is refused");
    check(read(p.at(3) - 4, 8) == KILN_ERR_UNAVAILABLE && untouched() && read(p.at(4) - 4, 8) == KILN_ERR_UNAVAILABLE && untouched(),
          "...a read running into it from either side is refused, nothing copied");
    p.page[3].readable = true;
    check(read(p.at(3) - 4, 8) == KILN_OK && holds(p.at(3) - 4, 8), "readable again: a read across the boundary reads");
    // a read across a page boundary whose second page turned guard: never touched
    p.page[5].guard = true;
    check(read(p.at(5) - 4, 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[5].guard, "the second page a guard page since: refused, PAGE_GUARD kept");
    p.page[5].guard = false;
    // trimmed (out of the working set): asked of VirtualQuery, read, back in the working set
    p.page[6].resident = false;
    q0 = p.queries;
    check(read(p.at(6, 8), 8) == KILN_OK && holds(p.at(6, 8), 8) && p.queries == q0 + 1 && p.page[6].resident,
          "a trimmed page: one VirtualQuery, read, back in the working set");
    check(read(p.at(6, 16), 8) == KILN_OK && p.queries == q0 + 1, "...the next read asks only the page");
    p.page[6].resident = false, p.page[6].guard = true;
    check(read(p.at(6, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[6].guard, "a trimmed page made a guard page since: refused, PAGE_GUARD kept");
    p.page[6].guard = false;
    // a QueryWorkingSetEx that says valid for a guard page (no Windows seen does): its PAGE_GUARD flag still refuses it
    p.ws_valid_guard = true, p.page[7].guard = true;
    check(read(p.at(7, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[7].guard, "a guard page reported valid with PAGE_GUARD: refused, kept");
    p.ws_valid_guard = false, p.page[7].guard = false;
    // a failed QueryWorkingSetEx: VirtualQuery, as before
    p.ws_fails = true;
    q0 = p.queries;
    check(read(p.at(7, 8), 8) == KILN_OK && p.queries == q0 + 1, "QueryWorkingSetEx failing: VirtualQuery answers");
    p.ws_fails = false;
    // freed since: refused (and the allocation forgotten), then allocated again as a guard page: never touched
    for (auto& g : p.page) g.allocated = false, g.committed = false;
    check(read(p.at(0, 8), 8) == KILN_ERR_UNAVAILABLE && untouched(), "the allocation freed since: refused");
    for (auto& g : p.page) g.allocated = true, g.committed = true, g.guard = true;
    check(read(p.at(0, 8), 8) == KILN_ERR_UNAVAILABLE && untouched() && p.page[0].guard, "...its addresses a guard page now: refused, kept");
    for (auto& g : p.page) g.guard = false;
    check(p.guard_touches == 0, "no read touched a guard page");
}

// the class's name: game data, another module's when executable now, an image asked again when the memory turned shared,
// everything asked again when a module loaded or went; Wine's short runs go to VirtualQuery; a long span in batches
void test_read_live_classes() {
    auto pages = std::make_unique<LivePages>();
    LivePages& p = *pages;
    p.build();
    check(p.classify(p.at(0, 8), 8) == KILN_GATE_RAW_GAME_DATA && p.queries == 1, "private read/write memory: game data (one VirtualQuery)");
    check(p.classify(p.at(0, 8), 8) == KILN_GATE_RAW_GAME_DATA && p.queries == 1 && p.ws_calls == 1, "...again: the page only");
    p.page[0].exec = true;
    check(p.classify(p.at(0, 8), 8) == KILN_GATE_RAW_OTHER_IMAGE && p.queries == 1, "made executable since: another module's (the page's protection now)");
    p.page[0].exec = false;
    check(p.classify(p.at(0, 4090), 12) == KILN_GATE_RAW_GAME_DATA, "a span over two pages: game data");
    p.page[1].exec = true;
    check(p.classify(p.at(0, 4090), 12) == KILN_GATE_RAW_OTHER_IMAGE, "...its second page executable: the more restrictive class");
    p.page[1].exec = false;
    // an image mapped where the private allocation was (another module's): its pages are shared, so asked again
    for (auto& g : p.page) g.image = true;
    const int q0 = p.queries;
    check(p.classify(p.at(2, 8), 8) == KILN_GATE_RAW_OTHER_IMAGE && p.queries == q0 + 1, "an image where private memory was: asked again, another module's");
    for (auto& g : p.page) g.image = false;
    check(p.classify(p.at(2, 8), 8) == KILN_GATE_RAW_GAME_DATA, "private again: game data");
    // a module loaded or went: what the thread remembered is dropped
    const int q1 = p.queries;
    p.classify(p.at(2, 8), 8);
    check(p.queries == q1, "known memory: no VirtualQuery");
    // review: Windows' page combining shares identical private pages (also ones read often): such a page in no image is
    // game data without VirtualQuery (one image check), where the shared bit alone asked VirtualQuery's walk every read
    p.page[2].combined = true;
    const int ic = p.image_calls;
    check(p.classify(p.at(2, 8), 8) == KILN_GATE_RAW_GAME_DATA && p.classify(p.at(2, 16), 8) == KILN_GATE_RAW_GAME_DATA &&
              p.queries == q1 && p.image_calls == ic + 2,
          "a combined private page (shared, in no image): game data, no VirtualQuery");
    p.page[2].combined = false;
    ++p.gen;
    p.classify(p.at(2, 8), 8);
    check(p.queries == q1 + 1, "a module loaded since: asked again once");
    // Wine: a run shorter than query_below goes to VirtualQuery
    p.query_below = uintptr_t{32} << 20;
    const int q2 = p.queries, w2 = p.ws_calls;
    p.classify(p.at(2, 8), 8);
    p.classify(p.at(2, 8), 8);
    check(p.queries == q2 + 2 && p.ws_calls == w2, "Wine, a short run: VirtualQuery each time, no QueryWorkingSetEx");
    p.query_below = 0;
    // a span over every page: one QueryWorkingSetEx call per kPageBatch pages, the most restrictive class
    const int w3 = p.ws_calls;
    check(p.classify(p.at(0), LivePages::kCount * LivePages::kPage) == KILN_GATE_RAW_GAME_DATA && p.ws_calls - w3 <= 2,
          "eight pages: game data from one call (kPageBatch 16)");
    p.page[6].readable = false;
    check(p.classify(p.at(0), LivePages::kCount * LivePages::kPage) == KILN_GATE_RAW_UNMAPPED, "...one of them no-access: unmapped");
    p.page[6].readable = true;
    // RegionTypes: one allocation's runs merge; a freed allocation is forgotten
    kiln::hooks::RegionTypes<2> t;
    t.put(0x10000, 0x12000, true);
    t.put(0x10000, 0x18000, true);
    const auto* e = t.find(0x17000, 0);
    check(e && e->lo == 0x10000 && e->hi == 0x18000 && e->priv, "RegionTypes: the same allocation keeps its longer run");
    t.drop(0x11000);
    check(!t.find(0x11000, 0), "...dropped when VirtualQuery finds it free or an image");
    t.put(0x20000, 0x21000, false), t.put(0x30000, 0x31000, false), t.put(0x40000, 0x41000, false);
    check(!t.find(0x20000, 0) && t.find(0x40000, 0), "...the oldest entry makes room");
    check(!t.find(0x40000, 7), "...and a new module count drops everything");
    // review: the least recently used entry makes room, not the oldest (a busy allocation, the game's item data, stays
    // while the thread reads others: forgotten, its next read paid VirtualQuery's walk of the whole region)
    kiln::hooks::RegionTypes<2> u;
    u.put(0x10000, 0x11000, true);
    u.put(0x20000, 0x21000, true);
    u.find(0x10800, 0);  // the first one read again
    u.put(0x30000, 0x31000, true);
    check(u.find(0x10800, 0) && !u.find(0x20800, 0) && u.find(0x30800, 0), "RegionTypes: the least recently used entry makes room");
    // an allocation whose addresses another one holds now is gone: its entry is dropped, never found before the new one
    kiln::hooks::RegionTypes<4> w;
    w.put(0x50000, 0x60000, true);
    w.put(0x58000, 0x70000, false);
    const auto* n = w.find(0x59000, 0);
    check(!w.find(0x51000, 0) && n && n->lo == 0x58000 && !n->priv, "RegionTypes: a new allocation over a gone one's addresses drops it");
    w.put(0x58000, 0x62000, false);
    n = w.find(0x69000, 0);
    check(n && n->lo == 0x58000 && n->hi == 0x70000, "...the same allocation again keeps its longer run");
    // without the module count (the loader does not tell): nothing remembered, every read asks VirtualQuery
    p.gen = 0;
    const int q4 = p.queries, w4 = p.ws_calls;
    p.classify(p.at(2, 8), 8);
    p.classify(p.at(2, 8), 8);
    check(p.queries == q4 + 2 && p.ws_calls == w4, "no module count: VirtualQuery each time, nothing remembered");
    p.gen = 1;
}

// ---- module-unload: the module table forgets a module the loader unloads (raw_read_path.h ModuleTable) ------------------
// A model of a process's images behind classify_one past the exe's sections, through the functions hooks_gate.cpp runs
// (raw_read_path.h classify_outside, module_lookup, ModuleTable, CallerCache): 64 pages, each free, an image's, private
// read/write memory or a guard page. `load` maps an image and the loader tells kDllLoaded; an unload tells kDllUnloaded
// while the image is still mapped, then unmaps it (Windows and Wine: DllMain's detach, the notification, the unmap):
// `tell_unload` and `unmap`, or `unload` for both. query is classify_queried (VirtualQuery; a guard page unmapped, an image's
// too; for an image, module_at: the table's, else `ask`, the image's header now, kept unless the table refuses it, and
// then only the run asked answers), ws QueryWorkingSetEx, image_now MemoryImageInformation, copy the guarded copy (a fault
// counted; touching a guard page clears its PAGE_GUARD). Each system call holds `mu` (one answer at a time, as the kernel
// gives it), and `epoch` moves with every change of the pages (the concurrency test: a class asked while it did not move
// must be the pages' class). Windows' loader: hooks_gate_test.exe.
struct Loader {
    struct Mod {
        uintptr_t lo = 0, hi = 0;
        bool kiln = false;
        std::string file;
    };
    enum class Kind : uint8_t { free, image, priv, guard };
    static constexpr size_t kPage = kiln::hooks::kPageSize, kCount = 64;
    struct Page {
        Kind kind = Kind::free;
        size_t image = 0;      // an image's page: its first page
        bool guarded = false;  // an image's page made a guard page while mapped (VirtualProtect PAGE_GUARD)
    };
    struct Image {
        size_t first = 0, count = 0;
        std::string file;
        bool kiln = false;
    };
    alignas(4096) uint8_t mem[kPage * kCount] = {};
    Page page[kCount];
    std::map<size_t, Image> images;  // by first page
    kiln::hooks::ModuleTable<Mod> table;
    kiln::hooks::RegionTypes<16> types;  // this thread's (a reader thread brings its own)
    std::mutex mu;
    std::atomic<uint64_t> epoch{0};
    std::atomic<int> queries{0}, asks{0}, ws_calls{0}, faults{0}, guard_touches{0};
    std::function<void()> between;  // once, between `ask`'s answer and the table's add: the loader meanwhile
    KilnGateRawBackend backend{};

    uintptr_t at(size_t p, size_t off = 0) const { return reinterpret_cast<uintptr_t>(mem) + p * kPage + off; }
    bool inside(uintptr_t a) const { return a >= at(0) && a < at(kCount); }
    size_t index(uintptr_t a) const { return (a - at(0)) / kPage; }

    // LoadLibrary: the image mapped at page p (n pages), then the loader tells
    void load(size_t p, size_t n, const std::string& file, bool kiln = false) {
        {
            std::lock_guard l(mu);
            images[p] = Image{p, n, file, kiln};
            for (size_t i = p; i < p + n; ++i) page[i] = Page{Kind::image, p};
            ++epoch;
        }
        table.note(kiln::hooks::kDllLoaded, at(p), n * kPage, [this](uintptr_t lo) { return mapped_at(lo); });
    }
    // FreeLibrary: the loader tells (the image still mapped), then unmaps it
    void tell_unload(size_t p) {
        size_t n = 0;
        {
            std::lock_guard l(mu);
            n = images.at(p).count;
        }
        table.note(kiln::hooks::kDllUnloaded, at(p), n * kPage, [this](uintptr_t lo) { return mapped_at(lo); });
    }
    void unmap(size_t p) {
        std::lock_guard l(mu);
        const size_t n = images.at(p).count;
        images.erase(p);
        for (size_t i = p; i < p + n; ++i) page[i] = Page{};
        ++epoch;
    }
    void unload(size_t p) { tell_unload(p), unmap(p); }
    // image_mapped_at: an image still at a tombstone's base
    bool mapped_at(uintptr_t lo) {
        std::lock_guard l(mu);
        return inside(lo) && page[index(lo)].kind == Kind::image;
    }
    // VirtualAlloc / VirtualFree of n pages at page p (private memory, guard pages, freed): no loader
    void set(size_t p, size_t n, Kind k) {
        std::lock_guard l(mu);
        for (size_t i = p; i < p + n; ++i) page[i] = Page{k, 0};
        ++epoch;
    }
    Kind kind(uintptr_t a) {
        std::lock_guard l(mu);
        return inside(a) ? page[index(a)].kind : Kind::free;
    }
    // VirtualProtect of an image's page p: PAGE_GUARD on or off (the image stays mapped)
    void guard_image_page(size_t p, bool on) {
        std::lock_guard l(mu);
        page[p].guarded = on;
        ++epoch;
    }
    bool image_page_guarded(size_t p) {
        std::lock_guard l(mu);
        return page[p].kind == Kind::image && page[p].guarded;
    }

    // image_module: the image holding `a` as the system tells it now (its header's size, its file name)
    bool ask(uintptr_t a, Mod* out) {
        ++asks;
        {
            std::lock_guard l(mu);
            if (!inside(a) || page[index(a)].kind != Kind::image) return false;
            const Image& im = images.at(page[index(a)].image);
            *out = Mod{at(im.first), at(im.first + im.count), im.kiln, im.file};
        }
        if (between) std::exchange(between, nullptr)();
        return true;
    }
    // classify_queried: VirtualQuery (the run of pages like the asked one); an image: module_at's answer
    uint32_t query(uintptr_t a, uintptr_t* lo, uintptr_t* hi, kiln::hooks::Queried* q) {
        ++queries;
        Kind k = Kind::free;
        bool guarded = false;
        size_t s = 0, n = 0;
        {
            std::lock_guard l(mu);
            if (!inside(a)) return *lo = a, *hi = a + kPage, KILN_GATE_RAW_UNMAPPED;
            const size_t p = index(a);
            k = page[p].kind;
            guarded = page[p].guarded;
            auto same = [&](size_t i) {
                return page[i].kind == k && page[i].guarded == guarded && (k != Kind::image || page[i].image == page[p].image);
            };
            for (s = p; s > 0 && same(s - 1);) --s;
            for (n = p + 1; n < kCount && same(n);) ++n;
        }
        *lo = at(s), *hi = at(n);
        if (k == Kind::image && !guarded) {  // the page's protection first, an image's too (review-mu)
            Mod m;
            bool kept = false;
            if (kiln::hooks::module_lookup(table, a, &m, &kept, [this](uintptr_t x, Mod* o) { return ask(x, o); })) {
                if (kept) *lo = m.lo, *hi = m.hi;  // the table's: its whole image
                else *hi = std::min(*hi, m.hi);    // refused (unloading): only this run, as asked now
                return m.kiln ? KILN_GATE_RAW_KILN_IMAGE : KILN_GATE_RAW_OTHER_IMAGE;
            }
            return KILN_GATE_RAW_OTHER_IMAGE;  // gone meanwhile: what VirtualQuery said
        }
        if (k == Kind::priv || k == Kind::guard) q->alloc = at(s), q->kind = kiln::hooks::RegionKind::private_memory;
        return k == Kind::priv ? KILN_GATE_RAW_GAME_DATA : KILN_GATE_RAW_UNMAPPED;
    }
    bool ws(uintptr_t first, size_t count, kiln::hooks::PageNow* out) {
        ++ws_calls;
        std::lock_guard l(mu);
        for (size_t i = 0; i < count; ++i) {
            const uintptr_t a = first + i * kPage;
            out[i] = {};
            if (!inside(a)) continue;
            const Kind k = page[index(a)].kind;
            if (k == Kind::priv) out[i] = {true, 0x04u, false};
            if (k == Kind::image && !page[index(a)].guarded) out[i] = {true, 0x02u, true};  // an image's pages are shared
        }
        return true;
    }
    bool image_now(uintptr_t a) {
        std::lock_guard l(mu);
        return !inside(a) || page[index(a)].kind == Kind::image;
    }
    uint32_t classify(uintptr_t a, size_t n, kiln::hooks::RegionTypes<16>& t) {
        const uintptr_t stop = a + n;
        return kiln::hooks::classify_span(a, n, [&](uintptr_t cur, uintptr_t* end) {
            return kiln::hooks::classify_outside(
                cur, stop, end, table, t, table.gen(), 0, [this](uintptr_t f, size_t c, kiln::hooks::PageNow* o) { return ws(f, c, o); },
                [this](uintptr_t x, uintptr_t* lo, uintptr_t* hi, kiln::hooks::Queried* q) { return query(x, lo, hi, q); },
                [this](uintptr_t x) { return image_now(x); });
        });
    }
    uint32_t classify(uintptr_t a, size_t n) { return classify(a, n, types); }
    bool in_table(uintptr_t a) const {
        return table.find(a, [](const Mod&) {});
    }
    bool copy(void* dst, uintptr_t src, size_t n) {
        std::lock_guard l(mu);
        auto* d = static_cast<uint8_t*>(dst);
        for (size_t i = 0; i < n; ++i) {
            if (!inside(src + i)) return ++faults, false;
            Page& g = page[index(src + i)];
            if (g.kind == Kind::guard) return ++faults, ++guard_touches, g.kind = Kind::priv, false;  // the guard is gone
            if (g.guarded) return ++faults, ++guard_touches, g.guarded = false, false;
            if (g.kind == Kind::free) return ++faults, false;
            d[i] = mem[src + i - at(0)];
        }
        return true;
    }
    void build() {
        for (size_t i = 0; i < sizeof mem; ++i) mem[i] = static_cast<uint8_t>(i * 7 + 1);
        backend.size = sizeof backend;
        backend.user = this;
        backend.classify = [](void* u, uintptr_t a, size_t n) -> uint32_t { return static_cast<Loader*>(u)->classify(a, n); };
        backend.read = [](void* u, uintptr_t a, void* out, size_t n) -> KilnResult {
            auto* m = static_cast<Loader*>(u);
            auto copy = [m](void* d, uintptr_t s, size_t k) { return m->copy(d, s, k); };
            auto put = [](void* d, const unsigned char* t, size_t k) { return std::memcpy(d, t, k), true; };
            return out && n && kiln::hooks::copy_whole(out, a, n, copy, put, kiln::hooks::heap_scratch) ? KILN_OK : KILN_ERR_UNAVAILABLE;
        };
        backend.write = [](void*, uintptr_t, const void*, size_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    }
};

// FreeLibrary: the module leaves the table, and a read in its old range is asked of the system again (unmapped, then a guard
// page there, then private memory there), never touched where nothing readable is
void test_module_unload() {
    Fixture f;
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    f.g->register_raw(f.svc, &L.backend);
    const KilnOwner o = f.core.make("mod:old");
    f.turn();
    uint8_t b[8];
    auto read = [&](uintptr_t a) {
        std::memset(b, 0xee, sizeof b);
        return f.g->raw_read(o, KilnStr{nullptr, 0}, a, b, 8);
    };
    auto untouched = [&] { return std::all_of(std::begin(b), std::end(b), [](uint8_t x) { return x == 0xee; }); };
    const uintptr_t x = L.at(9, 64);
    L.load(8, 4, "gate-unload-mod.dll");
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.asks == 1 && L.table.size() == 1,
          "a DLL's image: another module's, asked once and kept in the module table");
    int q0 = L.queries;
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && read(x) == KILN_OK && L.queries == q0,
          "...then answered from the table, no system call");
    L.unload(8);
    check(L.table.size() == 0 && !L.in_table(x) && L.table.tombstones() == 1, "FreeLibrary: the module leaves the table (a tombstone over its range)");
    q0 = L.queries;
    check(L.classify(x, 8) == KILN_GATE_RAW_UNMAPPED && L.queries == q0 + 1, "a read in its old range asks the system: unmapped");
    check(L.classify(x, 8) == KILN_GATE_RAW_UNMAPPED && L.queries == q0 + 2, "...every time (nothing remembered)");
    check(read(x) == KILN_ERR_UNAVAILABLE && untouched() && L.faults == 0, "...the read is refused without touching the memory");
    L.set(8, 4, Loader::Kind::guard);  // its addresses taken by guard pages (a new thread's stack)
    check(read(x) == KILN_ERR_UNAVAILABLE && untouched() && L.kind(x) == Loader::Kind::guard && L.guard_touches == 0 && L.faults == 0,
          "...guard pages there now: refused, PAGE_GUARD kept, never touched");
    L.set(8, 4, Loader::Kind::priv);  // private memory there now
    check(L.classify(x, 8) == KILN_GATE_RAW_GAME_DATA && read(x) == KILN_OK && std::memcmp(b, reinterpret_cast<const void*>(x), 8) == 0,
          "...private memory there now: game data, read");
    check(L.faults == 0, "no read faulted");
}

// review-mu: between the notification and the unmap the image is tombstoned and asked of the system at every read. Only the
// readable run the system tells now answers, never the image to its end: a guard page in it (VirtualProtect PAGE_GUARD) is
// refused untouched, also by a read that starts on the readable page before it. A module the table keeps: its whole image
void test_module_unload_window_guard() {
    Fixture f;
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    f.g->register_raw(f.svc, &L.backend);
    const KilnOwner o = f.core.make("mod:old");
    f.turn();
    uint8_t b[8];
    auto read = [&](uintptr_t a) {
        std::memset(b, 0xee, sizeof b);
        return f.g->raw_read(o, KilnStr{nullptr, 0}, a, b, 8);
    };
    auto untouched = [&] { return std::all_of(std::begin(b), std::end(b), [](uint8_t x) { return x == 0xee; }); };
    L.load(8, 4, "gate-unload-mod.dll");
    L.classify(L.at(9, 64), 8);
    L.tell_unload(8);  // the image still mapped
    L.guard_image_page(10, true);
    check(L.classify(L.at(9, 64), 8) == KILN_GATE_RAW_OTHER_IMAGE && read(L.at(9, 64)) == KILN_OK && L.table.size() == 0,
          "unload window: a readable page of the image: another module's, read, not kept");
    check(L.classify(L.at(10, 64), 8) == KILN_GATE_RAW_UNMAPPED && read(L.at(10, 64)) == KILN_ERR_UNAVAILABLE && untouched() &&
              L.image_page_guarded(10) && L.guard_touches == 0,
          "...a guard page of it: refused, PAGE_GUARD kept, never touched");
    check(L.classify(L.at(10) - 4, 8) == KILN_GATE_RAW_UNMAPPED && read(L.at(10) - 4) == KILN_ERR_UNAVAILABLE && untouched() &&
              L.image_page_guarded(10) && L.guard_touches == 0,
          "...a read from the readable page before it into it: refused, never touched");
    check(L.classify(L.at(11, 64), 8) == KILN_GATE_RAW_OTHER_IMAGE && read(L.at(11, 64)) == KILN_OK,
          "...the readable page after it: another module's, read");
    L.guard_image_page(10, false);
    L.unmap(8);
    check(L.classify(L.at(9, 64), 8) == KILN_GATE_RAW_UNMAPPED && L.faults == 0, "...unmapped: unmapped; no read faulted");
    // a module the table keeps is answered to its image's end (the table's fast path, as before)
    L.load(20, 2, "kept.dll");
    check(L.classify(L.at(20, 64), 8) == KILN_GATE_RAW_OTHER_IMAGE && L.in_table(L.at(21)) && L.classify(L.at(21) - 4, 8) == KILN_GATE_RAW_OTHER_IMAGE,
          "a module the table keeps: its whole image from the table");
}

// The loader tells the unload before it unmaps the image: a lookup in between finds an image there and must not add it to the
// table again; nor may an answer asked before an unload (and a load at the same base) since
void test_module_readd() {
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    const uintptr_t x = L.at(9, 64);
    L.load(8, 4, "gate-unload-mod.dll");
    L.classify(x, 8);
    L.tell_unload(8);  // the notification: the image still mapped
    const int a0 = L.asks;
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.asks == a0 + 1 && L.table.size() == 0,
          "between the notification and the unmap: the image's class from the system, not kept in the table");
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.asks == a0 + 2 && L.table.size() == 0, "...asked again at the next read");
    L.unmap(8);
    check(L.classify(x, 8) == KILN_GATE_RAW_UNMAPPED && !L.in_table(x), "unmapped since: unmapped, no entry left behind");
    // Kiln's own image keeps its class in that window (from the system now)
    L.load(40, 2, "kiln-gate-own.dll", true);
    const uintptr_t k = L.at(40, 64);
    check(L.classify(k, 8) == KILN_GATE_RAW_KILN_IMAGE, "a Kiln image: Kiln's");
    L.tell_unload(40);
    check(L.classify(k, 8) == KILN_GATE_RAW_KILN_IMAGE && !L.in_table(k), "...told unloading, still mapped: still Kiln's, not kept");
    L.unmap(40);
    check(L.classify(k, 8) == KILN_GATE_RAW_UNMAPPED, "...unmapped: unmapped");
    // an answer asked before the notification and added after it
    L.load(20, 4, "b.dll");
    const uintptr_t y = L.at(20, 64);
    L.between = [&] { L.tell_unload(20); };
    check(L.classify(y, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.table.size() == 0,
          "an image asked about before its unload was told, added after: not kept");
    L.unmap(20);
    check(L.classify(y, 8) == KILN_GATE_RAW_UNMAPPED && !L.in_table(y), "...unmapped: unmapped");
    // the same with a load at that base since (the tombstone gone): the answer is the older image's
    L.load(20, 4, "b.dll");
    L.between = [&] { L.unload(20), L.load(20, 2, "c.dll"); };
    L.classify(y, 8);
    check(L.table.size() == 0, "an image asked about before an unload and a load at its base since: not kept");
    uintptr_t hi = 0;
    std::string file;
    L.classify(y, 8);
    L.table.find(y, [&](const Loader::Mod& m) { hi = m.hi, file = m.file; });
    check(hi == L.at(22) && file == "c.dll", "...the image there now is kept at its next read (its own size and name)");
    check(L.classify(L.at(23, 64), 8) == KILN_GATE_RAW_UNMAPPED, "...past its end: unmapped (not the older image's range)");
}

// a load over the range clears its tombstone: the new module's image is answered from the table again
void test_module_load_again() {
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    const uintptr_t x = L.at(9, 64);
    L.load(8, 4, "gate-unload-mod.dll");
    L.classify(x, 8);
    L.unload(8);
    check(L.table.tombstones() == 1, "unloaded: one tombstone");
    L.load(8, 4, "gate-unload-mod.dll");
    check(L.table.tombstones() == 0, "loaded again at the same range: the tombstone is gone");
    const int a0 = L.asks;
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.asks == a0 + 1 && L.table.size() == 1, "...its first read asks and keeps it");
    const int q0 = L.queries;
    check(L.classify(x, 8) == KILN_GATE_RAW_OTHER_IMAGE && L.queries == q0, "...the next ones are the table's again (no system call)");
    // a module loaded over part of an unloaded one's range clears its tombstone too
    L.unload(8);
    L.load(10, 4, "d.dll");
    check(L.table.tombstones() == 0, "a module loaded over part of the range: the tombstone is gone");
    check(L.classify(L.at(8, 64), 8) == KILN_GATE_RAW_UNMAPPED && L.classify(L.at(11, 64), 8) == KILN_GATE_RAW_OTHER_IMAGE &&
              L.in_table(L.at(11)) && !L.in_table(L.at(8)),
          "...its pages are its image, kept; the rest of the old range unmapped");
}

// at most 64 tombstones: the oldest makes room, which drops only the guard against an add, never brings an entry back
void test_module_tombstones() {
    using Table = kiln::hooks::ModuleTable<Loader::Mod>;
    Table t;
    auto gone = [](uintptr_t) { return false; };  // every unloaded image unmapped since
    auto base = [](size_t i) { return uintptr_t{0x10000000} + i * 0x100000; };
    for (size_t i = 0; i < 70; ++i) {
        t.add(Loader::Mod{base(i), base(i) + 0x10000, false, "m.dll"}, t.gen());
        t.note(kiln::hooks::kDllUnloaded, base(i), 0x10000, gone);
    }
    check(t.tombstones() == 64, "70 unloads: 64 tombstones");
    check(!t.entombed(base(0)) && !t.entombed(base(5) + 8) && t.entombed(base(6)) && t.entombed(base(69) + 0xfff8),
          "...the 6 oldest made room");
    check(t.size() == 0 && !t.find(base(0), [](const Loader::Mod&) {}), "...no entry came back with them");
    check(t.add(Loader::Mod{base(0), base(0) + 0x10000, false, "m.dll"}, t.gen()) == Table::Added::kept,
          "an evicted tombstone no longer refuses an add over its range");
    check(t.add(Loader::Mod{base(10), base(10) + 0x10000, false, "m.dll"}, t.gen()) == Table::Added::tombstoned &&
              t.add(Loader::Mod{base(10) + 0xf000, base(10) + 0x20000, false, "m.dll"}, t.gen()) == Table::Added::tombstoned,
          "...a live one still does, also for an image that overlaps part of it");
    check(t.add(Loader::Mod{base(80), base(80) + 0x10000, false, "m.dll"}, t.gen() - 1) == Table::Added::moved,
          "an answer asked before the last load or unload is not kept");
    const uint64_t g = t.gen();
    t.note(kiln::hooks::kDllLoaded, base(10), 0x10000, gone);
    check(t.tombstones() == 63 && !t.entombed(base(10)) && t.gen() == g + 1, "a load clears the tombstones over its range and moves the generation");
    t.note(0, 0, 0, gone);
    check(t.gen() == g + 2 && t.tombstones() == 63, "a notification of anything else moves the generation only");
    Table u;
    u.note(kiln::hooks::kDllUnloaded, base(1), 0, gone);  // no size told
    check(u.entombed(base(1)) && !u.entombed(base(1) + 1), "an unload without its size: a tombstone over its base");
}

// review-mu: the loader tells a FreeLibrary's dependencies before it unmaps the module itself (win1 probe, Windows 11: mshtml.dll's
// 18 unloads, up to 4 images told and still mapped at once). With every tombstone slot in use the oldest tombstone whose
// image is gone makes room (`mapped`: the image still at the tombstone's base, VirtualQuery on Windows), oldest first; only
// when every image is still mapped does the oldest go. 65 unloads of images still mapped and 1 of an image gone since
void test_module_tombstone_eviction() {
    using Table = kiln::hooks::ModuleTable<Loader::Mod>;
    Table t;
    auto base = [](size_t i) { return uintptr_t{0x10000000} + i * 0x100000; };
    std::set<uintptr_t> mapped;
    int asked = 0;
    auto still = [&](uintptr_t lo) { return ++asked, mapped.count(lo) != 0; };
    auto unload = [&](size_t i) {
        mapped.insert(base(i));  // told while still mapped
        t.note(kiln::hooks::kDllUnloaded, base(i), 0x10000, still);
    };
    for (size_t i = 0; i < 64; ++i) unload(i);
    mapped.erase(base(10));  // #10 unmapped since; the other 63 still mapped
    check(t.tombstones() == 64 && asked == 0, "64 unloads: 64 tombstones, no image asked about while a slot was free");
    unload(64);
    check(t.tombstones() == 64 && !t.entombed(base(10)) && t.entombed(base(0)) && t.entombed(base(64)),
          "a 65th unload: the tombstone whose image is gone makes room, not the oldest (still mapped)");
    check(t.add(Loader::Mod{base(0), base(0) + 0x10000, false, "top.dll"}, t.gen()) == Table::Added::tombstoned,
          "...so an add of the oldest image, still mapped, is still refused");
    unload(65);
    check(t.tombstones() == 64 && !t.entombed(base(0)) && t.entombed(base(1)) && t.entombed(base(65)),
          "a 66th unload with every image still mapped: the oldest makes room");
}

// module_caller's memory (raw_read_path.h CallerCache): forgotten when the generation moves, never a module the table did
// not keep
void test_module_caller_cache() {
    kiln::hooks::CallerCache<int> c;
    int mod = 1, unknown = 2;
    const uint64_t g = 5;
    check(!c.find(0x1800, g), "nothing remembered at first");
    c.found(0x1800, g, true, true, 0x1000, 0x2000, &mod);
    check(c.find(0x1900, g) == &mod, "a module's caller remembered for its image");
    check(!c.find(0x1900, g + 1), "...forgotten when the generation moves (a module loaded or went)");
    c.found(0x1900, g + 1, true, false, 0x1000, 0x2000, &mod);
    check(!c.find(0x1900, g + 1), "a module the table did not keep (unloading): not remembered");
    c.found(0x9000, g + 1, false, false, 0, 0, &unknown);
    check(c.find(0x9000, g + 1) == &unknown && !c.find(0x9008, g + 1), "code outside every module: that return address remembered");
    check(!c.find(0x9000, g + 2), "...forgotten when the generation moves");
    kiln::hooks::CallerCache<int> z;
    z.find(0x1800, 0);
    z.found(0x1800, 0, true, true, 0x1000, 0x2000, &mod);
    z.found(0x9000, 0, false, false, 0, 0, &unknown);
    check(z.find(0x1900, 0) == &mod && !z.find(0x9000, 0), "the loader not telling (generation 0): the module kept, code outside it not");
    // module_caller's order through the model: the generation first, then the table; the unload told before the unmap
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    L.load(8, 4, "gate-native-mod.dll");
    kiln::hooks::CallerCache<int> t;
    auto caller = [&](uintptr_t a) {
        const uint64_t gen = L.table.gen();
        if (int* hit = t.find(a, gen)) return hit;
        Loader::Mod m;
        bool kept = false;
        const bool known = kiln::hooks::module_lookup(L.table, a, &m, &kept, [&](uintptr_t x, Loader::Mod* o) { return L.ask(x, o); });
        int* who = known ? &mod : &unknown;
        t.found(a, gen, known, kept, m.lo, m.hi, who);
        return who;
    };
    const uintptr_t ra = L.at(9, 16);
    check(caller(ra) == &mod && caller(ra + 8) == &mod, "a return address in a DLL: its module's caller");
    L.tell_unload(8);
    check(caller(ra) == &mod, "...told unloading: still its module's (the image is still there)");
    L.unmap(8);
    L.set(8, 4, Loader::Kind::priv);  // JIT code there now
    check(caller(ra) == &unknown, "...unmapped, other code there now: outside every module, not the gone module's");
}

// a reader against the loader: four threads classify addresses in and around a DLL's image while the loader loads it,
// tells its unload, unmaps it and puts private memory or guard pages there, 300 times. A class asked while the pages did not
// change must be theirs (an image's: another module's; private: game data; free or guard: unmapped), and once the image is
// unmapped the table has no entry for it, then or later (an add in flight refused)
void test_module_concurrency() {
    auto loader = std::make_unique<Loader>();
    Loader& L = *loader;
    L.build();
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> reads{0}, checked{0}, wrong{0};
    std::vector<std::thread> readers;
    for (int r = 0; r < 4; ++r)
        readers.emplace_back([&, r] {
            kiln::hooks::RegionTypes<16> types;
            std::mt19937 rng(1234u + static_cast<unsigned>(r));
            while (!stop.load()) {
                const size_t p = 6 + rng() % 12;  // pages 6-17: the image is 8-15
                const uintptr_t a = L.at(p, (rng() % 500) * 8);
                uint64_t e0 = 0;
                Loader::Kind k = Loader::Kind::free;
                {
                    std::lock_guard l(L.mu);
                    e0 = L.epoch.load();
                    k = L.page[p].kind;
                }
                const uint32_t cls = L.classify(a, 8, types);
                if (L.epoch.load() == e0) {
                    const uint32_t want = k == Loader::Kind::image  ? KILN_GATE_RAW_OTHER_IMAGE
                                          : k == Loader::Kind::priv ? KILN_GATE_RAW_GAME_DATA
                                                                    : KILN_GATE_RAW_UNMAPPED;
                    ++checked;
                    if (cls != want) ++wrong;
                }
                ++reads;
            }
        });
    auto settle = [&] {  // every reader gets a few reads in
        const uint64_t r0 = reads.load();
        const auto until = std::chrono::steady_clock::now() + std::chrono::seconds(2);
        while (reads.load() < r0 + 16 && std::chrono::steady_clock::now() < until) std::this_thread::yield();
    };
    int stale = 0;
    for (int i = 0; i < 300; ++i) {
        L.load(8, 8, "x.dll");
        settle();
        L.tell_unload(8);
        settle();  // readers between the notification and the unmap
        L.unmap(8);
        stale += L.in_table(L.at(8)) || L.in_table(L.at(15, 4000));
        settle();
        stale += L.in_table(L.at(8)) || L.in_table(L.at(15, 4000));
        L.set(8, 8, i % 2 ? Loader::Kind::priv : Loader::Kind::guard);
        settle();
        L.set(8, 8, Loader::Kind::free);
    }
    stop = true;
    for (auto& t : readers) t.join();
    check(stale == 0 && L.table.broken() == 0, "300 unloads under four readers: no entry for an unmapped image, then or later (" +
                                                   std::to_string(stale) + "), none found under a tombstone (" +
                                                   std::to_string(L.table.broken()) + ")");
    check(wrong == 0 && checked > 1000, "...every class asked while the pages held still was theirs (" + std::to_string(wrong) + " of " +
                                            std::to_string(checked.load()) + " wrong)");
}

// Codex R3-02: the strict budget checks for a free slot before a read takes one. Budget 1: worker A takes the slot and its
// copy is held, then fails; worker B, tried while A holds the slot, is refused and counted only past the budget. Once A's
// failed copy gave its slot back, a valid read answers (it was refused: B's refused try had taken a slot of its own, so
// A's refund left the count at 1 with no read answered)
void test_strict_slot_refund() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    f.g->config().frame_hard = true;
    f.g->config().frame_reads = 1;
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old");
    std::promise<void> in_copy, tried;
    std::shared_future<void> b_tried = tried.get_future().share();
    p.between = [&] {
        in_copy.set_value();
        b_tried.wait();
        p.page[0].readable = false;  // A's copy fails: the page changed after its class was asked
    };
    KilnResult ra = KILN_ERR_INTERNAL, rb = KILN_ERR_INTERNAL, rc = KILN_ERR_INTERNAL, rd = KILN_ERR_INTERNAL;
    uint64_t va = 0, vb = 0, vc = 0, vd = 0;
    std::thread wa([&] { ra = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(0, 8), &va, 8); });
    in_copy.get_future().wait();
    Worker wb;
    wb.run([&] { rb = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(1, 8), &vb, 8); });
    tried.set_value();
    wa.join();
    p.page[0].readable = true;
    check(ra == KILN_ERR_UNAVAILABLE, "strict budget 1: worker A's held copy failed: refused");
    check(rb == KILN_ERR_UNAVAILABLE, "...worker B, tried while A held the one slot: refused");
    check(frame_over(*f.g, "old") - over0 == 1, "...B's refused try counted past the budget, once");
    wb.run([&] { rc = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(1, 8), &vc, 8); });
    check(rc == KILN_OK && std::memcmp(&vc, reinterpret_cast<const void*>(p.at(1, 8)), 8) == 0,
          "...A's failed copy gave its slot back: a valid read answers (none had in this step)");
    wb.run([&] { rd = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(1, 8), &vd, 8); });
    check(rd == KILN_ERR_UNAVAILABLE && frame_over(*f.g, "old") - over0 == 2, "...then the step's one slot is spent: the next read refused");
}

// Codex R4-01: a strict charge is checked for room before it counts, on every path. Budget 1: worker A's raw read holds the
// slot and its copy is held, then fails. A ray (kiln.queries' frame_charge(owner, server, 1)) and a lease read, tried
// meanwhile, are refused and counted only past the budget: neither takes a slot (each took one and kept it, so A's refund
// left the count at 1 with no read answered, and the next valid read was refused)
void test_strict_refused_query() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    static int comp = 7;
    KilnGateFrameBackend fb{};
    fb.size = sizeof fb;
    fb.component = [](void*, uint32_t, KilnEntity, uint32_t, const void** out, uint32_t* size) -> KilnResult {
        *out = &comp;
        *size = sizeof comp;
        return KILN_OK;
    };
    f.g->register_frame(f.svc, &fb);
    const KilnOwner o = f.core.make("mod:old");
    f.g->config().frame_hard = true;
    f.g->config().frame_reads = 1;
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old");
    std::promise<void> in_copy, release;
    std::shared_future<void> released = release.get_future().share();
    p.between = [&] {
        in_copy.set_value();
        released.wait();
        p.page[0].readable = false;  // A's copy fails: the page changed after its class was asked
    };
    KilnResult ra = KILN_ERR_INTERNAL;
    uint64_t va = 0;
    std::thread wa([&] { ra = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(0, 8), &va, 8); });
    in_copy.get_future().wait();
    // this thread is the server world's: the ray's charge and the lease are its
    const KilnResult ray = f.g->frame_charge(o, KILN_WORLD_SERVER, 1);
    KilnGateFrame fr{};
    fr.size = sizeof fr;
    const void* ptr = nullptr;
    uint32_t sz = 0;
    const bool opened = f.g->frame_open(o, KILN_WORLD_SERVER, &fr) == KILN_OK && fr.reads_left == 0;
    const KilnResult lease = f.g->frame_component(&fr, 11, 99, &ptr, &sz);
    f.g->frame_close(&fr);
    release.set_value();
    wa.join();
    p.page[0].readable = true;
    check(ra == KILN_ERR_UNAVAILABLE, "strict budget 1: worker A's held copy failed: refused");
    check(ray == KILN_ERR_UNAVAILABLE, "...a ray, tried while A held the one slot: refused");
    check(opened && lease == KILN_ERR_UNAVAILABLE && !ptr, "...a lease read too (a lease with no share; its read refused)");
    check(frame_over(*f.g, "old") - over0 == 2, "...the refused ray and lease read counted past the budget, once each");
    uint64_t vc = 0, vd = 0;
    const KilnResult rc = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(1, 8), &vc, 8);
    check(rc == KILN_OK && std::memcmp(&vc, reinterpret_cast<const void*>(p.at(1, 8)), 8) == 0,
          "...A's failed copy gave its slot back: a valid read answers (none had in this step)");
    check(f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(1, 8), &vd, 8) == KILN_ERR_UNAVAILABLE && frame_over(*f.g, "old") - over0 == 3,
          "...then the step's one slot is spent: the next read refused");
    // a charge bigger than the room left is refused whole: nothing of it counts (an entity query of 3 origins, budget 4)
    f.g->config().frame_reads = 4;
    f.turn();
    check(f.g->frame_charge(o, KILN_WORLD_SERVER, 3) == KILN_OK && f.g->frame_charge(o, KILN_WORLD_SERVER, 3) == KILN_ERR_UNAVAILABLE &&
              f.g->frame_charge(o, KILN_WORLD_SERVER, 1) == KILN_OK,
          "strict budget 4: 3 origins counted, the next 3 refused whole, 1 more still fits");
}

// the server world's frame counters in the report (gate.server.frameReads / frameOver)
uint64_t world_frame(Gate& g, const std::string& key) {
    const std::string rep = report(g);
    const size_t at = rep.find("\"server\":{");
    const size_t k = at == std::string::npos ? at : rep.find("\"" + key + "\":", at);
    return k == std::string::npos ? ~0ull : std::stoull(rep.substr(k + key.size() + 3));
}

// Codex R4-06: one count rule for raw reads and query charges, soft budget: the reads past the budget are
// max(0, answered - budget) of the step, and a refund takes back only what its own read added. Budget 1: worker A's first
// raw read is held in its copy; an entity query charges 2 origins that answered; A's copy then fails. One read past the
// budget stays (the query's 2 against 1): it was 0, the refund took back the overage the query had recorded
void test_soft_refund_keeps_others() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    f.g->config().frame_reads = 1;  // soft (the default)
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old"), wreads0 = world_frame(*f.g, "frameReads"), wover0 = world_frame(*f.g, "frameOver");
    std::promise<void> in_copy, release;
    std::shared_future<void> released = release.get_future().share();
    p.between = [&] {
        in_copy.set_value();
        released.wait();
        p.page[0].readable = false;
    };
    KilnResult ra = KILN_ERR_INTERNAL;
    uint64_t va = 0;
    std::thread wa([&] { ra = f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(0, 8), &va, 8); });
    in_copy.get_future().wait();
    const KilnResult q = f.g->frame_charge(o, KILN_WORLD_SERVER, 2);
    release.set_value();
    wa.join();
    p.page[0].readable = true;
    check(ra == KILN_ERR_UNAVAILABLE && q == KILN_OK, "soft budget 1: worker A's held first read failed; the query's 2 origins counted meanwhile");
    check(frame_over(*f.g, "old") - over0 == 1, "...one read past the budget stays (2 answered against 1)");
    check(world_frame(*f.g, "frameReads") - wreads0 == 2 && world_frame(*f.g, "frameOver") - wover0 == 1,
          "...and the server world's counters say the same (2 reads, 1 past)");
    // the other way round: the failed read was the one past the budget, so its refund takes it back
    f.turn();
    const uint64_t over1 = frame_over(*f.g, "old");
    check(f.g->frame_charge(o, KILN_WORLD_SERVER, 1) == KILN_OK, "the next step: the query's one origin first");
    p.between = [&] { p.page[0].readable = false; };
    uint64_t vb = 0;
    std::thread wb([&] { f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(0, 8), &vb, 8); });
    wb.join();
    p.page[0].readable = true;
    check(frame_over(*f.g, "old") - over1 == 0, "...then a read whose copy failed: nothing past the budget");
}

// Codex R4-05: what a thread read counts in its own step however long the thread waits. The Gate settles every thread's
// batch at the world's next step (and before a report), and keeps an earlier step's count while a read of it is in flight.
// Soft budget 1, one read for the owner on the world thread in each newer step:
//  (a) a worker reads twice and stays idle across nine newer steps: its step has 2 reads, 1 past (it was 0: the second
//      read waited in the worker's batch, and its step had left the 8 kept);
//  (b) a step's one read, then a second worker's read of it stalls in its copy across nine newer steps and fails: nothing
//      past (it was 1: its count, taken before the copy, found no step to give it back to);
//  (c) the same, the copy answers: 1 past, in its own step;
//  (d) a worker that ends after 3 reads: 2 past (it was 0: only a batch's first read counted at once);
//  (e) a lease's 3 reads, the lease closed after the next step began: counted in the lease's step (it counted them in the
//      next one, whose lease then had 3 fewer).
void test_reads_survive_steps() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old"), other = f.core.make("mod:new");
    f.g->config().frame_reads = 1;  // soft (the default)
    auto read = [&](KilnOwner who, size_t page) {
        uint64_t v = 0;
        return f.g->raw_read(who, KilnStr{nullptr, 0}, p.at(page, 8), &v, 8);
    };
    auto nine_steps = [&] {
        for (int i = 0; i < 9; ++i) {
            f.turn();
            read(o, 1);
        }
    };
    // (a)
    f.turn();
    const uint64_t over_a = frame_over(*f.g, "old");
    Worker w;
    w.run([&] {
        read(o, 1);
        read(o, 1);
    });
    nine_steps();
    w.run([&] { read(other, 1); });  // the worker's next read (another owner's) settles its batch, if nothing did before
    check(frame_over(*f.g, "old") - over_a == 1, "(a) a worker's two reads, idle across nine newer steps: 1 past the budget in its step");
    // (b) and (c)
    for (const bool answers : {false, true}) {
        f.turn();
        const uint64_t over0 = frame_over(*f.g, "old");
        read(o, 1);  // the step's one read
        std::promise<void> in_copy, release;
        std::shared_future<void> released = release.get_future().share();
        p.between = [&] {
            in_copy.set_value();
            released.wait();
            if (!answers) p.page[0].readable = false;
        };
        KilnResult rs = KILN_ERR_INTERNAL;
        std::thread ws([&] { rs = read(o, 0); });
        in_copy.get_future().wait();
        nine_steps();
        release.set_value();
        ws.join();
        p.page[0].readable = true;
        if (!answers)
            check(rs == KILN_ERR_UNAVAILABLE && frame_over(*f.g, "old") - over0 == 0,
                  "(b) a read stalled in its copy across nine newer steps, then failed: nothing past the budget");
        else
            check(rs == KILN_OK && frame_over(*f.g, "old") - over0 == 1,
                  "(c) ...the same read answering: 1 past the budget (2 reads in its own step)");
    }
    // (d)
    f.turn();
    const uint64_t over_d = frame_over(*f.g, "old");
    std::thread t([&] {
        for (int i = 0; i < 3; ++i) read(o, 1);
    });
    t.join();
    check(frame_over(*f.g, "old") - over_d == 2, "(d) a worker that ended after 3 reads: 2 past the budget");
    // (e)
    static int comp = 7;
    KilnGateFrameBackend fb{};
    fb.size = sizeof fb;
    fb.component = [](void*, uint32_t, KilnEntity, uint32_t, const void** out, uint32_t* size) -> KilnResult {
        *out = &comp;
        *size = sizeof comp;
        return KILN_OK;
    };
    f.g->register_frame(f.svc, &fb);
    f.g->config().frame_reads = 5;
    f.turn();
    KilnGateFrame fr{};
    fr.size = sizeof fr;
    const void* ptr = nullptr;
    uint32_t sz = 0;
    f.g->frame_open(o, KILN_WORLD_SERVER, &fr);
    for (int i = 0; i < 3; ++i) f.g->frame_component(&fr, 11, 99, &ptr, &sz);
    f.turn();
    f.g->frame_close(&fr);
    KilnGateFrame next{};
    next.size = sizeof next;
    check(f.g->frame_open(o, KILN_WORLD_SERVER, &next) == KILN_OK && next.reads_left == 5,
          "(e) a lease closed after the next step began: its 3 reads in its own step (the next step's lease has all 5)");
    f.g->frame_close(&next);
}

void failed_lease_reads_do_not_count() {
    for (bool strict : {false, true}) {
        Fixture f;
        f.g->config().frame_reads = 1;
        f.g->config().frame_hard = strict;
        const KilnOwner owner = f.core.make("mod:leases");
        KilnGateFrameBackend backend{};
        backend.size = sizeof backend;
        backend.component = [](void*, uint32_t, KilnEntity entity, uint32_t, const void** out, uint32_t*) -> KilnResult {
            static const int value = 42;
            if (entity != 1) return KILN_ERR_NOT_FOUND;
            *out = &value;
            return KILN_OK;
        };
        f.g->register_frame(f.svc, &backend);
        f.turn();

        KilnGateFrame frame{};
        frame.size = sizeof frame;
        const void* ptr = nullptr;
        check(f.g->frame_open(owner, KILN_WORLD_SERVER, &frame) == KILN_OK, "lease opens with one read");
        check(f.g->frame_component(&frame, 2, 0, &ptr, nullptr) == KILN_ERR_NOT_FOUND && frame.reads_left == 1,
              "a missing component does not spend a lease read");
        check(f.g->frame_component(&frame, 1, 0, &ptr, nullptr) == KILN_OK && ptr, "a valid component can use the slot");
        if (!strict)
            check(f.g->frame_component(&frame, 2, 0, &ptr, nullptr) == KILN_ERR_NOT_FOUND, "soft slow path preserves NOT_FOUND");
        f.g->frame_close(&frame);
        check(world_frame(*f.g, "frameReads") == 1 && world_frame(*f.g, "frameOver") == 0,
              "only the successful lookup is counted, even on the slow path");
    }
}

// ---- the frame-read accounting model (gate_core.cpp's header), against a reference -------------------------------------
// A seeded random run: four workers (threads that keep their raw_read slots between tasks) and the world thread, two
// owners, raw reads that answer, fail in their copy, or stall in it for 0 to 14 steps and then answer or fail, entity
// query charges of 1 to 4 reads (frame_charge), and steps, soft and strict, budgets 1 to 3. The reference is the model
// itself, per (owner, step): `answered` (reads that answered, queries' reads) and `held` (strict reads in their copy);
// a strict charge is admitted when answered + held + reads <= budget, a refused one adds its reads to `refused`; the
// reads past the budget are refused + sum over steps of max(0, answered - budget). After every operation: each call's
// answer, each owner's reads past the budget (report), the room its lease gets this step (frame_open: budget minus
// answered + held, at least 0), and the server world's frameReads / frameOver (the sums).
struct Lane {  // a thread that keeps its slot; one task at a time, posted without waiting
    std::mutex m;
    std::condition_variable cv;
    std::function<void()> task;
    bool stop = false;
    std::thread t{[this] {
        std::unique_lock l(m);
        for (;;) {
            cv.wait(l, [&] { return stop || task; });
            if (!task) return;
            l.unlock();
            task();
            l.lock();
            task = nullptr;
            cv.notify_all();
        }
    }};
    void post(std::function<void()> f) {
        std::lock_guard l(m);
        task = std::move(f);
        cv.notify_all();
    }
    bool wait_idle(std::chrono::milliseconds d = std::chrono::milliseconds(5000)) {
        std::unique_lock l(m);
        return cv.wait_for(l, d, [&] { return !task; });
    }
    ~Lane() {
        wait_idle();
        {
            std::lock_guard l(m);
            stop = true;
        }
        cv.notify_all();
        t.join();
    }
};

struct ModelMem {  // the raw back-end: every address is game data; read k (address base + 8k) follows plans[k]
    struct Plan {
        bool answers = true, stall = false;
        std::promise<void> entered, release;
        std::shared_future<void> released = release.get_future().share();
    };
    std::vector<uint8_t> mem;
    std::vector<std::unique_ptr<Plan>> plans;
    KilnGateRawBackend backend{};
    explicit ModelMem(size_t n) : mem(8 * n + 8, 0x5a) {
        backend.size = sizeof backend;
        backend.user = this;
        backend.classify = [](void*, uintptr_t, size_t) -> uint32_t { return KILN_GATE_RAW_GAME_DATA; };
        backend.read = [](void* u, uintptr_t a, void* out, size_t n) -> KilnResult {
            auto* m = static_cast<ModelMem*>(u);
            Plan& p = *m->plans[(a - reinterpret_cast<uintptr_t>(m->mem.data())) / 8];
            if (p.stall) {
                p.entered.set_value();
                p.released.wait();
            }
            if (!p.answers) return KILN_ERR_UNAVAILABLE;
            std::memcpy(out, reinterpret_cast<const void*>(a), n);
            return KILN_OK;
        };
        backend.write = [](void*, uintptr_t, const void*, size_t) -> KilnResult { return KILN_ERR_UNAVAILABLE; };
    }
    uintptr_t plan(bool answers, bool stall) {
        plans.push_back(std::make_unique<Plan>());
        plans.back()->answers = answers, plans.back()->stall = stall;
        return reinterpret_cast<uintptr_t>(mem.data()) + 8 * (plans.size() - 1);
    }
};

struct ModelRef {
    uint64_t budget = 1;
    bool strict = false;
    std::map<std::pair<int, uint64_t>, std::pair<uint64_t, uint64_t>> steps;  // (owner, step) -> answered, held
    uint64_t refused[2] = {};
    uint64_t count(int o, uint64_t s) {
        const auto& e = steps[{o, s}];
        return e.first + e.second;
    }
    uint64_t over(int o) {
        uint64_t r = refused[o];
        for (const auto& [k, e] : steps)
            if (k.first == o && e.first > budget) r += e.first - budget;
        return r;
    }
    uint64_t reads() {  // the world's frameReads: everything counted (strict: with the reads in their copy)
        uint64_t r = 0;
        for (const auto& [k, e] : steps) r += e.first + e.second;
        return r;
    }
};

// what the runs covered (printed): stalled reads, those that waited 9 steps or more, query charges and refusals while a
// read was stalled, idle workers whose batch waited 9 steps or more
struct ModelCover {
    uint64_t ops = 0, stalls = 0, long_stalls = 0, charges_during = 0, refused_during = 0, long_idle = 0;
} g_cover;

// one seeded run; true when everything matched (the first mismatch is reported)
bool model_run(uint32_t seed, std::vector<std::unique_ptr<Lane>>& lanes) {
    std::mt19937 rng(seed);
    auto pick = [&](uint32_t n) { return static_cast<uint32_t>(rng() % n); };
    constexpr int kOps = 240;
    Fixture f;
    ModelMem mm(kOps + 64);
    f.g->register_raw(f.svc, &mm.backend);
    const KilnOwner owners[2] = {f.core.make("mod:old"), f.core.make("mod:new")};
    const char* const labels[2] = {"old", "new"};
    ModelRef ref;
    ref.strict = seed % 2 == 1;
    ref.budget = 1 + pick(3);
    f.g->config().frame_hard = ref.strict;
    f.g->config().frame_reads = static_cast<uint32_t>(ref.budget);
    f.turn();
    const uint64_t wreads0 = world_frame(*f.g, "frameReads"), wover0 = world_frame(*f.g, "frameOver");
    struct Stall {
        size_t lane;
        int owner;
        uint64_t step, until;
        ModelMem::Plan* plan;
        bool answers;
        KilnResult* rc;
    };
    std::vector<Stall> stalls;
    std::vector<KilnResult> results(kOps + 64, KILN_ERR_INTERNAL);  // before cleanup: a stalled read writes its answer here
    struct Cleanup {  // a run that stops at a mismatch lets its stalled reads go before the Gate and the memory do
        std::vector<Stall>& stalls;
        std::vector<std::unique_ptr<Lane>>& lanes;
        ~Cleanup() {
            for (Stall& s : stalls) s.plan->release.set_value();
            for (auto& l : lanes) l->wait_idle();
        }
    } cleanup{stalls, lanes};
    std::vector<bool> lane_busy(lanes.size(), false);
    std::vector<uint64_t> last_read(lanes.size(), ~0ull);
    std::string what;
    auto fail = [&](const std::string& why) {
        check(false, "model seed " + std::to_string(seed) + (ref.strict ? " strict" : " soft") + " budget " + std::to_string(ref.budget) +
                         ", after " + what + ": " + why);
        return false;
    };
    // a raw read of owner o; on lane `ln` (lanes.size(): the world thread); stall only when the reference admits it
    auto raw = [&](size_t ln, int o, bool answers, bool stall, uint64_t until) -> bool {
        const uint64_t at = f.step;
        const bool admitted = !ref.strict || ref.count(o, at) < ref.budget;
        stall = stall && admitted && ln < lanes.size();
        const uintptr_t a = mm.plan(answers, stall);
        ModelMem::Plan* p = mm.plans.back().get();
        KilnResult* rc = &results[mm.plans.size() - 1];
        auto run = [&f, o, a, rc, &owners] {
            uint64_t v = 0;
            *rc = f.g->raw_read(owners[o], KilnStr{nullptr, 0}, a, &v, 8);
        };
        what = std::string("raw read (") + labels[o] + (answers ? ", answers" : ", fails") + (stall ? ", stalls" : "") + ", step " +
               std::to_string(at) + (ln < lanes.size() ? ", worker " + std::to_string(ln) : ", world thread") + ")";
        if (!admitted) ++ref.refused[o];
        else if (stall && ref.strict) ++ref.steps[{o, at}].second;
        else if (!stall && answers) ++ref.steps[{o, at}].first;
        if (!stalls.empty() && !admitted) ++g_cover.refused_during;
        if (ln < lanes.size()) {
            if (last_read[ln] != ~0ull && at >= last_read[ln] + 9) ++g_cover.long_idle;
            last_read[ln] = at;
        }
        if (ln == lanes.size()) {
            run();
        } else {
            lanes[ln]->post(run);
            if (stall) {
                if (p->entered.get_future().wait_for(std::chrono::seconds(5)) != std::future_status::ready) return fail("the read never reached its copy");
                lane_busy[ln] = true;
                stalls.push_back(Stall{ln, o, at, until, p, answers, rc});
                ++g_cover.stalls;
                return true;
            }
            if (!lanes[ln]->wait_idle()) return fail("the read did not return");
        }
        const KilnResult want = !admitted || !answers ? KILN_ERR_UNAVAILABLE : KILN_OK;
        if (*rc != want) return fail("answered " + std::to_string(*rc) + ", the model says " + std::to_string(want));
        return true;
    };
    auto release = [&](size_t i) -> bool {
        Stall s = stalls[i];
        stalls.erase(stalls.begin() + static_cast<long>(i));
        what = std::string("release of a stalled read (") + labels[s.owner] + ", step " + std::to_string(s.step) + ", now " +
               std::to_string(f.step) + (s.answers ? ", answers)" : ", fails)");
        s.plan->release.set_value();
        if (!lanes[s.lane]->wait_idle()) return fail("the read did not return");
        g_cover.long_stalls += f.step >= s.step + 9;
        lane_busy[s.lane] = false;
        auto& e = ref.steps[{s.owner, s.step}];
        if (ref.strict) --e.second;
        if (s.answers) ++e.first;
        if (*s.rc != (s.answers ? KILN_OK : KILN_ERR_UNAVAILABLE)) return fail("answered " + std::to_string(*s.rc));
        return true;
    };
    auto compare = [&]() -> bool {
        for (int o = 0; o < 2; ++o) {
            const uint64_t got = frame_over(*f.g, labels[o]), want = ref.over(o);
            if (got != want) return fail(std::string(labels[o]) + ": " + std::to_string(got) + " reads past the budget, the model says " + std::to_string(want));
            KilnGateFrame fr{};
            fr.size = sizeof fr;
            if (f.g->frame_open(owners[o], KILN_WORLD_SERVER, &fr) != KILN_OK) return fail("frame_open refused");
            const uint64_t c = ref.count(o, f.step), room = c >= ref.budget ? 0 : ref.budget - c;
            const uint32_t left = fr.reads_left;
            f.g->frame_close(&fr);
            if (left != room) return fail(std::string(labels[o]) + ": a lease gets " + std::to_string(left) + ", the model says " + std::to_string(room));
        }
        const uint64_t wr = world_frame(*f.g, "frameReads") - wreads0, wo = world_frame(*f.g, "frameOver") - wover0;
        if (wr != ref.reads() || wo != ref.over(0) + ref.over(1))
            return fail("the world counts " + std::to_string(wr) + " reads, " + std::to_string(wo) + " past; the model " +
                        std::to_string(ref.reads()) + ", " + std::to_string(ref.over(0) + ref.over(1)));
        return true;
    };
    for (int op = 0; op < kOps; ++op) {
        bool ok = true;
        for (size_t i = 0; i < stalls.size() && ok;)  // stalls whose time came
            if (stalls[i].until <= f.step) ok = release(i);
            else ++i;
        const uint32_t r = pick(100);
        const int o = static_cast<int>(pick(2));
        if (!ok) return false;
        if (r < 14) {
            what = "a step";
            f.turn();
        } else if (r < 30) {
            const uint32_t n = 1 + pick(4);
            const uint64_t at = f.step;
            const bool admitted = !ref.strict || ref.count(o, at) + n <= ref.budget;
            what = std::string("a query charge of ") + std::to_string(n) + " (" + labels[o] + ", step " + std::to_string(at) + ")";
            if (admitted) ref.steps[{o, at}].first += n;
            else ref.refused[o] += n;
            g_cover.charges_during += !stalls.empty();
            g_cover.refused_during += !stalls.empty() && !admitted;
            const KilnResult rc = f.g->frame_charge(owners[o], KILN_WORLD_SERVER, n);
            if (rc != (admitted ? KILN_OK : KILN_ERR_UNAVAILABLE)) return fail("answered " + std::to_string(rc));
        } else {
            const bool answers = pick(4) != 0, stall = pick(3) == 0;
            size_t ln = lanes.size();  // the world thread, or an idle worker
            if (pick(5) != 0) {
                std::vector<size_t> idle;
                for (size_t i = 0; i < lanes.size(); ++i)
                    if (!lane_busy[i]) idle.push_back(i);
                if (!idle.empty()) ln = idle[pick(static_cast<uint32_t>(idle.size()))];
            }
            if (!raw(ln, o, answers, stall, f.step + pick(15))) return false;
        }
        if (!compare()) return false;
        ++g_cover.ops;
    }
    while (!stalls.empty()) {  // the rest, a step at a time
        f.turn();
        what = "a step";
        if (!release(0) || !compare()) return false;
    }
    return compare();
}

void test_accounting_model() {
    std::vector<std::unique_ptr<Lane>> lanes;
    for (int i = 0; i < 4; ++i) lanes.push_back(std::make_unique<Lane>());
    int ok = 0;
    constexpr uint32_t kRuns = 24;
    for (uint32_t seed = 1; seed <= kRuns; ++seed) ok += model_run(seed, lanes);
    std::printf("model: %llu operations; %llu stalled reads, %llu of them 9 steps or more; %llu query charges and %llu refusals "
                "while a read was stalled; %llu worker reads 9 steps or more after its last\n",
                static_cast<unsigned long long>(g_cover.ops), static_cast<unsigned long long>(g_cover.stalls),
                static_cast<unsigned long long>(g_cover.long_stalls), static_cast<unsigned long long>(g_cover.charges_during),
                static_cast<unsigned long long>(g_cover.refused_during), static_cast<unsigned long long>(g_cover.long_idle));
    check(ok == static_cast<int>(kRuns), "the accounting model: " + std::to_string(ok) + " of " + std::to_string(kRuns) +
                                             " seeded runs (soft and strict) match the reference after every operation");
}

// Codex R3-05: a worker that ends after one read loses nothing: two one-read workers in a step with a budget of 1 leave one
// read past it (it was 0: each read waited in its thread's batch and went with the thread). Since Codex R4-05 the read
// waits in the thread's slot, which outlives the thread, and the report settles it. A read whose copy fails counts nothing
// (Codex R2-01: only a read that answers counts)
void test_short_workers() {
    Fixture f;
    auto pages = std::make_unique<Pages>();
    Pages& p = *pages;
    p.build();
    f.g->register_raw(f.svc, &p.backend);
    const KilnOwner o = f.core.make("mod:old");
    f.g->config().frame_reads = 1;  // soft (the default)
    f.turn();
    const uint64_t over0 = frame_over(*f.g, "old");
    auto one_read = [&] {
        std::thread t([&] {
            uint64_t v = 0;
            f.g->raw_read(o, KilnStr{nullptr, 0}, p.at(0, 8), &v, 8);
        });
        t.join();
    };
    one_read();
    one_read();
    check(frame_over(*f.g, "old") - over0 == 1, "soft budget 1: two one-read workers that ended leave one read past it");
    p.between = [&] { p.page[0].readable = false; };
    one_read();
    p.page[0].readable = true;
    check(frame_over(*f.g, "old") - over0 == 1, "...a third whose copy failed counts nothing (its first read given back)");
}

int main() {
    test_int3_raw_index();
    test_classification();
    test_coverage();
    test_removal_and_now();
    test_refs_and_reads();
    test_ref_text();
    test_note_raw();
    test_noted_patch();
    test_note_raw_never_waits();
    test_reload_keeps_raw();
    test_coalescing_keeps_others();
    test_row_bound_keeps_revertible();
    test_session_end_keeps_raw();
    test_read_batches();
    test_read_page_changes();
    test_read_scratch_and_destination();
    test_read_live_pages();
    test_read_live_classes();
    test_module_unload();
    test_module_unload_window_guard();
    test_module_readd();
    test_module_load_again();
    test_module_tombstones();
    test_module_tombstone_eviction();
    test_module_caller_cache();
    test_module_concurrency();
    test_strict_slot_refund();
    test_strict_refused_query();
    test_soft_refund_keeps_others();
    test_reads_survive_steps();
    failed_lease_reads_do_not_count();
    test_accounting_model();
    test_short_workers();
    test_batches_across_steps();
    test_note_raw_bound();
    return finish("gate_raw_test");
}
