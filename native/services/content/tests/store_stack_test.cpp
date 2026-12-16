// SPDX-License-Identifier: MIT
// kiln.content, host test (the Gate, DESIGN 3.2-3.4): the store's stack band. Generation-1 mods' registry layers lie in one band
// above code (kStackSeq), one evaluated layer per slot computed over everything below it (V_old: the original, the stand-in
// band, packs, the generation-0 registry band and code, as they are today), so a new mod's relative op stacks on the value
// beneath while every old mod keeps its number. The five worked cases of DESIGN 3.4 (wood logs, game 250; BigStacks
// {"mul": 4, "max": 9999, "raiseOnly": true}; a registry pack setting 2000), then the band's mechanics: the registry's two
// layers on one slot, store_below_stack, compare-before-write, a reader's evaluation without its own rows, conflicts,
// prepared turns, the slot signature. Compiles the real store.cpp over a made-up memory, as registry_store_test.cpp does.
#include <windows.h>
#include <algorithm>
#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include "../content.h"
#include "../store.cpp"

namespace kc {
const KilnApi* g_api = nullptr;
Engine E;
namespace {
std::map<uintptr_t, uint8_t> g_mem;
Registry g_items;
size_t g_rd_count = 0;
}  // namespace
void logf(int, const char*, ...) {}
bool rd(uintptr_t address, void* out, size_t n) {
    ++g_rd_count;
    auto* o = static_cast<uint8_t*>(out);
    for (size_t i = 0; i < n; ++i) {
        auto it = g_mem.find(address + i);
        if (it == g_mem.end()) return false;
        o[i] = it->second;
    }
    return true;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes)
        for (uint8_t i = 0; i < w.n; ++i) g_mem[w.addr + i] = w.bytes[i];
    return writes.size();
}
Registry& reg(uint32_t) { return g_items; }
const Entry* Registry::get(uint32_t id) const {
    auto it = by_id.find(id);
    return it == by_id.end() ? nullptr : &entries[it->second];
}
const Field* Schema::find(const std::string&) const { return nullptr; }
KilnContentValue decode(const Field&, const uint8_t* b) {
    KilnContentValue v{};
    uint32_t x = 0;
    std::memcpy(&x, b, 4);
    v.type = KILN_CV_INT, v.i = x;
    return v;
}
std::string show(const Field&, const KilnContentValue& v) { return std::to_string(v.i); }
bool patch_code_byte(uintptr_t, uint8_t, uint8_t) { return false; }
}  // namespace kc

namespace {
using namespace kc;
int checks = 0;
void check(bool yes, const std::string& name) {
    if (!yes) throw std::runtime_error(name);
    ++checks;
}

constexpr KilnOwner PACK = 11, REG = 33, CODE = 44, STANDIN = 55;
constexpr uintptr_t LOGS = 0x1000, F2 = 0x1010;
constexpr uint64_t kPackSeq = (1ull << 44) | (1ull << 32) | 1;
constexpr uint64_t kStandIn = 1ull << 40;  // J3c's band of replayed packages, below every pack

uint32_t at(uintptr_t a) {
    uint32_t v = 0;
    rd(a, &v, 4);
    return v;
}
void mem(uintptr_t a, uint32_t v) {
    for (int i = 0; i < 4; ++i) g_mem[a + i] = static_cast<uint8_t>(v >> (8 * i));
}
uint32_t u32(const uint8_t* b) {
    uint32_t v = 0;
    std::memcpy(&v, b, 4);
    return v;
}
bool put(KilnOwner o, uint64_t seq, uintptr_t a, uint32_t v, const char* source = "test") {
    uint8_t b[4];
    std::memcpy(b, &v, 4);
    return store_put(o, seq, 1, 1, 0, -1, a, 4, b, source);
}
// An evaluated layer of rows: set (optional), then mul k with raiseOnly and a max (BigStacks), over the value below.
struct Rows {
    int64_t set = -1;
    uint32_t mul = 1, max = 0xFFFFFFFFu;
    bool raise_only = false;
};
LayerEval eval_of(Rows r) {
    return [r](const uint8_t* below, uint8_t n, uint8_t* out, std::string*) {
        uint32_t v = u32(below);
        if (r.set >= 0) v = static_cast<uint32_t>(r.set);
        uint32_t m = std::min<uint64_t>(uint64_t{v} * r.mul, r.max);
        if (r.raise_only && m < v) m = v;
        std::memcpy(out, &m, n);
        return true;
    };
}
const Rows kBigStacks{-1, 4, 9999, true};
const Rows kPack2000{2000};
bool put_registry(uintptr_t a, Rows r, uint32_t ordinal = 1, const char* mod = "registry-mixed-test") {
    LayerModScope scope(mod);
    return store_put_eval(REG, registry_seq(ordinal), 1, 1, 0, -1, a, 4, eval_of(r), std::string(mod) + ": registry");
}
bool put_stack(uintptr_t a, Rows r, uint32_t ordinal = 1, const char* mod = "bigstacks") {
    LayerModScope scope(mod);
    return store_put_eval(REG, stack_seq(ordinal), 1, 1, 0, -1, a, 4, eval_of(r), std::string(mod) + ": registry (generation 1)");
}
// BigStacks built before the Gate: Content code, its op computed on the game's value (content.cpp, packs.cpp parse_value).
bool put_bigstacks_code(uintptr_t a) {
    uint8_t orig[4];
    if (!store_original(a, 4, orig)) rd(a, orig, 4);
    const uint32_t game = u32(orig);
    uint32_t v = std::min<uint32_t>(game * 4, 9999);
    if (v < game) v = game;
    LayerModScope scope("bigstacks");
    return put(CODE, next_code_seq(), a, v, "bigstacks: code");
}
void flush() {
    std::string e;
    store_flush(&e);
}
void fresh() {
    std::string e;
    store_reset(false, &e);
    g_mem.clear();
    mem(LOGS, 250);  // wood logs' max stack in the game
    mem(F2, 10);
    g_items = Registry{};
    g_items.label = "items";
    Entry en;
    en.id = 1, en.name = "Material_T1_Wood_Logs";
    g_items.entries.push_back(en);
    g_items.by_id[1] = 0;
    g_items.schema.fields.resize(1);
    g_items.schema.fields[0].path = "maxStackSize";
    g_items.schema.fields[0].bytes = 4;
}

void band_constants() {
    check(is_stack_seq(stack_seq(1)) && !is_registry_seq(stack_seq(1)), "a stack seq is not the generation-0 registry band");
    check(is_registry_layer_seq(stack_seq(1)) && is_registry_layer_seq(registry_seq(1)), "both bands are the registry's layers");
    check(!is_registry_layer_seq(next_code_seq()) && !is_stack_seq(next_code_seq()) && !is_stack_seq(kPackSeq), "code and packs are neither");
    check(stack_seq(0) > next_code_seq() && stack_seq(0) > registry_seq(0xFFFFFFFFu), "the stack band lies above code");
    check(kStandIn < kPackSeq, "the stand-in band lies below the packs");
}

// DESIGN 3.4, row 1: BigStacks (gen 0) alone: code 250 x 4 = 1000.
void case1_bigstacks_gen0_alone() {
    fresh();
    check(put_bigstacks_code(LOGS), "put");
    flush();
    check(at(LOGS) == 1000, "1000, as today");
}
// row 2: BigStacks (gen 0) + registry-mixed-test 2000 (gen 0): registry 2000, code 1000 over it: 1000 (the compat fixture).
void case2_both_gen0() {
    fresh();
    check(put_registry(LOGS, kPack2000) && put_bigstacks_code(LOGS), "put");
    flush();
    check(at(LOGS) == 1000, "1000, as today: code over the registry, computed on the game's value");
    uint8_t b[4];
    check(store_below_stack(LOGS, 4, b) && u32(b) == 1000, "V_old is the whole fold when there is no stack layer");
}
// row 3: BigStacks (gen 1) and a pack 2000 (gen 1) earlier in load order: one stack layer, 2000 then x4 = 8000.
void case3_both_gen1() {
    fresh();
    LayerEval both = [](const uint8_t* below, uint8_t n, uint8_t* out, std::string* why) {
        uint8_t mid[4];
        return eval_of(kPack2000)(below, n, mid, why) && eval_of(kBigStacks)(mid, n, out, why);
    };
    LayerModScope scope("bigstacks");
    check(store_put_eval(REG, stack_seq(1), 1, 1, 0, -1, LOGS, 4, std::move(both), "registry (generation 1)"), "put");
    flush();
    check(at(LOGS) == 8000, "8000: the new mods stack");
}
// row 4: BigStacks (gen 0) + pack 2000 (gen 1): old stack 1000, new band 2000.
void case4_old_code_new_pack() {
    fresh();
    check(put_bigstacks_code(LOGS) && put_stack(LOGS, kPack2000, 1, "pack-mod"), "put");
    flush();
    check(at(LOGS) == 2000, "2000: a new mod's value above every old layer");
    uint8_t b[4];
    check(store_below_stack(LOGS, 4, b) && u32(b) == 1000, "below the stack band: the old stack's 1000");
    check(store_below_registry(LOGS, 4, b) && u32(b) == 250, "below the registry band: the game's 250, as today");
}
// row 5: BigStacks (gen 1) + registry-mixed-test 2000 (gen 0): old stack 2000, new band x4 = 8000.
void case5_new_bigstacks_old_registry() {
    fresh();
    check(put_registry(LOGS, kPack2000) && put_stack(LOGS, kBigStacks), "put both of the registry's layers on one slot");
    Slot s;
    check(store_slot_copy(LOGS, &s) && s.layers.size() == 2, "the registry owner holds one layer in each band");
    flush();
    check(at(LOGS) == 8000, "8000: x4 on the value beneath");
}

// a code layer put or dropped under the stack layer: the stack layer is evaluated again over the new value below
void stack_follows_the_old_stack() {
    fresh();
    check(put_stack(LOGS, kBigStacks), "put");
    flush();
    check(at(LOGS) == 1000, "x4 over the game's 250");
    check(put(PACK, kPackSeq, LOGS, 300), "a pack arrives");
    flush();
    check(at(LOGS) == 1200, "x4 over the pack's 300");
    check(put(CODE, next_code_seq(), LOGS, 500), "old code arrives");
    flush();
    check(at(LOGS) == 2000, "x4 over old code's 500: generation-1 sits above code");
    store_drop_owner(CODE);
    flush();
    check(at(LOGS) == 1200, "code gone: x4 over the pack again");
    // the registry's generation-0 layer put again: the stack layer stays (one layer per band)
    check(put_registry(LOGS, {450}), "registry band");
    flush();
    check(at(LOGS) == 1800, "x4 over the registry band's 450");
    check(put_stack(LOGS, {-1, 2, 0xFFFFFFFFu, false}, 2), "a second stack put replaces the first");
    flush();
    check(at(LOGS) == 900, "x2 over 450");
    Slot s;
    check(store_slot_copy(LOGS, &s) && s.layers.size() == 3, "pack, registry band, stack band");
    store_drop_owner(REG);
    flush();
    check(at(LOGS) == 300, "both of the registry's layers dropped with its owner");
    store_drop_owner(PACK);
    flush();
    check(at(LOGS) == 250 && !store_has(LOGS), "the game's value back, the slot gone");
}

// the stand-in band (J3c: replayed ShroudForge/EML packages, 1 << 40) stays at the bottom of the old stack
void stand_in_at_the_bottom() {
    fresh();
    check(put(STANDIN, kStandIn | 1, LOGS, 400), "stand-in");
    check(put(PACK, kPackSeq, LOGS, 600) && put_stack(LOGS, kBigStacks), "pack and stack");
    flush();
    check(at(LOGS) == 2400, "x4 over the pack over the stand-in");
    store_drop_owner(PACK);
    flush();
    check(at(LOGS) == 1600, "x4 over the stand-in");
}

// another writer after Kiln's layer: the stack layer is the registry's, left out for this world like the registry band's
void another_writer_owns_the_slot() {
    fresh();
    check(put_stack(LOGS, kBigStacks), "put");
    flush();
    check(at(LOGS) == 1000, "x4");
    mem(LOGS, 777);  // a ShroudForge run-time write
    check(put_stack(LOGS, {-1, 3, 0xFFFFFFFFu, false}, 2), "a new stack value");
    flush();
    check(at(LOGS) == 777, "compare-before-write: the other writer's value stays");
    const auto sk = store_skipped();
    check(sk.size() == 1 && u32(sk[0].was) == 1000 && sk[0].mod == "bigstacks" && !sk[0].revert, "skipped and named after the stack layer's mod");
    uint8_t b[4];
    check(store_effective(LOGS, 4, b) && u32(b) == 250, "the effective value leaves the registry's layers out (foreign)");
    check(put(CODE, next_code_seq(), LOGS, 300), "an old path's change");
    flush();
    check(at(LOGS) == 300, "an old path's change is still written, without the stack layer (today's rule)");
}

// a stack layer dropped: its revert is compared too
void stack_revert_is_compared() {
    fresh();
    check(put_stack(LOGS, kBigStacks), "put");
    flush();
    mem(LOGS, 31);
    store_drop_owner(REG);
    flush();
    check(at(LOGS) == 31, "the revert over another writer's value is not made");
    const auto sk = store_skipped();
    check(sk.size() == 1 && sk[0].revert, "a skipped revert");
}

// a registry reader's view without its own rows (P18's read_pass): both bands replaced by the reader's evaluations
void reader_without_its_rows() {
    fresh();
    check(put_registry(LOGS, kPack2000) && put_bigstacks_code(LOGS) && put_stack(LOGS, kBigStacks), "put");
    flush();
    check(at(LOGS) == 4000, "x4 over the old stack's 1000");
    uint8_t b[4];
    const LayerEval none_reg = eval_of({});  // the registry band without the reader's rows: nothing
    const LayerEval stack = eval_of({-1, 2, 0xFFFFFFFFu, false});
    check(store_effective_without_registry(LOGS, 4, &none_reg, b) && u32(b) == 1000, "no stack evaluation: the stack band left out");
    check(store_effective_without_registry(LOGS, 4, &none_reg, b, &stack) && u32(b) == 2000, "the reader's stack rows over code");
    fresh();
    check(put_registry(LOGS, kPack2000), "gen-0 only");
    flush();
    check(store_effective_without_registry(LOGS, 4, nullptr, b) && u32(b) == 250, "no stack layer, no evaluation: as before the Gate");
}

// the registry's two layers on one slot are one writer: no conflict between them; another owner's layer still conflicts
void conflicts() {
    fresh();
    check(put_registry(LOGS, kPack2000) && put_stack(LOGS, kBigStacks), "put");
    flush();
    check(store_conflicts().empty(), "the registry's own two layers are no conflict");
    check(put(CODE, next_code_seq(), LOGS, 500), "code");
    flush();
    const auto c = store_conflicts();
    check(!c.empty() && c[0].winner_value == "2000", "the stack layer wins over code, and says so");
}

// GitHub #245: a blocks:<mod> (or blocks:<mod>:kind:<plan>) clone's initial "none" definition layer overridden by
// the same mod's late VFX rule is not a self-conflict, while cross-mod writes and same-mod pack-vs-code still conflict.
void blocks_self_conflict_suppression() {
    fresh();
    constexpr KilnOwner DEFS = 70, BLOCKS = 71, KIND = 72, OTHER = 73, PACK_LL = 74, MOD_LL = 75;
    set_owner_label(DEFS, "gamedata definitions");
    set_owner_label(BLOCKS, "blocks:living-larder");
    set_owner_label(KIND, "blocks:living-larder:kind:icebox");
    set_owner_label(OTHER, "blocks:other-mod");
    set_owner_label(PACK_LL, "pack living-larder");
    set_owner_label(MOD_LL, "mod living-larder");

    // 1. Initial clone definition ("none" -> 0, mod="living-larder") + same mod's blocks:<mod> late rule -> 0 conflicts.
    uint8_t zero[4] = {}, vfx1[4] = {}, vfx2[4] = {};
    const uint32_t v1 = 0x11223344u, v2 = 0x55667788u;
    std::memcpy(vfx1, &v1, 4);
    std::memcpy(vfx2, &v2, 4);
    {
        LayerModScope scope("living-larder");
        check(store_put(DEFS, next_code_seq(), 1, 1, 0, -1, LOGS, 4, zero, "blocks/icebox.json"), "put def");
    }
    check(store_put(BLOCKS, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx1, "blocks of living-larder"), "put late rule");
    flush();
    check(at(LOGS) == v1, "late rule wins on slot");
    check(store_conflicts().empty(), "blocks:<mod> late rule over its own clone definition emits zero self-conflict");

    // 2. Kind plan owner (blocks:<mod>:kind:<plan>) over same mod's clone definition -> 0 conflicts.
    {
        LayerModScope scope("living-larder");
        check(store_put(DEFS, next_code_seq(), 1, 1, 0, -1, F2, 4, zero, "blocks/kind.json"), "put kind def");
    }
    check(store_put(KIND, next_code_seq(), 1, 1, 0, -1, F2, 4, vfx1, "blocks of living-larder"), "put kind late rule");
    flush();
    check(store_conflicts().empty(), "blocks:<mod>:kind:<plan> late rule over its own clone definition emits zero self-conflict");

    // 3. Different mod writing on the same slot STILL reports a real cross-mod conflict.
    check(store_put(OTHER, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx2, "blocks of other-mod"), "put other mod");
    flush();
    const auto cross = store_conflicts();
    check(!cross.empty(), "cross-mod write over living-larder's clone STILL reports a conflict");

    // 4. Same mod's pack vs code (neither carrying a clone definition l.mod) STILL reports a conflict.
    fresh();
    set_owner_label(PACK_LL, "pack living-larder");
    set_owner_label(MOD_LL, "mod living-larder");
    check(store_put(PACK_LL, kPackSeq, 1, 1, 0, -1, LOGS, 4, vfx1, "content/a.json"), "put pack");
    check(store_put(MOD_LL, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx2, "code"), "put code");
    flush();
    check(!store_conflicts().empty(), "same-mod pack vs code disagreement is STILL reported");

    // 5. Same mod's pack under its own blocks:<mod> rule (a data pack against a data file, no clone definition between them): reported.
    fresh();
    set_owner_label(PACK_LL, "pack living-larder");
    set_owner_label(BLOCKS, "blocks:living-larder");
    check(store_put(PACK_LL, kPackSeq, 1, 1, 0, -1, LOGS, 4, vfx1, "content/a.json"), "put pack under blocks");
    check(store_put(BLOCKS, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx2, "blocks of living-larder"), "put blocks over pack");
    flush();
    check(!store_conflicts().empty(), "same-mod pack vs blocks:<mod> disagreement is STILL reported");

    // 6. A mod's blocks:<mod> rule over ANOTHER mod's clone definition: reported, whichever wins.
    fresh();
    set_owner_label(DEFS, "gamedata definitions");
    set_owner_label(BLOCKS, "blocks:living-larder");
    set_owner_label(KIND, "blocks:other-mod:kind:icebox");
    {
        LayerModScope scope("other-mod");
        check(store_put(DEFS, next_code_seq(), 1, 1, 0, -1, LOGS, 4, zero, "blocks/crate.json"), "put other mod's def");
    }
    check(store_put(BLOCKS, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx1, "blocks of living-larder"), "put living-larder rule over it");
    flush();
    check(store_conflicts().size() == 1, "blocks:<mod> over another mod's clone definition is a conflict");
    // and the other mod's own kind plan on top of that: its definition no longer conflicts, living-larder's rule still does
    check(store_put(KIND, next_code_seq(), 1, 1, 0, -1, LOGS, 4, vfx2, "blocks of other-mod"), "put other mod's kind rule on top");
    flush();
    const auto mixed = store_conflicts();
    check(mixed.size() == 1 && mixed[0].loser.find("living-larder") != std::string::npos,
          "the winner's own definition is no conflict; the other mod's layer under it is");
}

// a prepared turn (store_put_prepared_many) puts each layer in its band, the registry's two layers of a slot side by side
void prepared_turn_both_bands() {
    fresh();
    std::vector<PreparedLayer> ls(2);
    ls[0].addr = LOGS, ls[0].kind = 1, ls[0].id = 1, ls[0].field = 0, ls[0].n = 4, ls[0].seq = registry_seq(1);
    ls[0].eval = std::make_shared<const LayerEval>(eval_of(kPack2000)), ls[0].source = "reg", ls[0].mod = "registry-mixed-test";
    ls[1].addr = LOGS, ls[1].kind = 1, ls[1].id = 1, ls[1].field = 0, ls[1].n = 4, ls[1].seq = stack_seq(2);
    ls[1].eval = std::make_shared<const LayerEval>(eval_of(kBigStacks)), ls[1].source = "stack", ls[1].mod = "bigstacks";
    check(store_put_prepared_many(REG, ls) == 2, "both put");
    flush();
    check(at(LOGS) == 8000, "x4 over 2000");
    bool foreign = true;
    uint8_t b[4];
    check(store_stack_input(LOGS, 4, b, &foreign) && !foreign && u32(b) == 2000, "the stack input: everything below the band");
    check(store_registry_input(LOGS, 4, b, &foreign) && u32(b) == 250, "the registry input as today");
    check(store_drop_many(REG, {LOGS}) == 1, "a landing drops the owner's layers there");
    flush();
    check(at(LOGS) == 250, "both gone");
}

// a landing that keeps one band of a slot drops the other: store_owner_bands says which, store_drop_band_many drops one band only
void one_band_dropped() {
    fresh();
    check(put_registry(LOGS, kPack2000) && put_stack(LOGS, kBigStacks) && put_registry(F2, {7}), "put");
    flush();
    const auto bands = store_owner_bands(REG);
    check(bands.size() == 2 && bands[0] == std::make_pair(LOGS, uint8_t{3}) && bands[1] == std::make_pair(F2, uint8_t{1}), "both bands of LOGS, one of F2");
    check(store_drop_band_many(REG, {LOGS, F2}, true) == 1, "the stack band of LOGS only (F2 has none)");
    flush();
    check(at(LOGS) == 2000 && at(F2) == 7, "the registry band stays: 2000, 7");
    check(store_drop_band_many(REG, {LOGS}, false) == 1, "then the registry band");
    flush();
    check(at(LOGS) == 250 && !store_has(LOGS), "the game's value back");
}

// the slot signature tells the bands apart (a value moved from the registry band to the stack band is a change)
void signature_has_the_band() {
    fresh();
    check(put_registry(LOGS, kPack2000), "registry band");
    flush();
    const uint64_t s0 = store_slot_signature(LOGS);
    store_drop_owner(REG);
    check(put_stack(LOGS, kPack2000, 1, "registry-mixed-test"), "the same rows in the stack band");
    flush();
    check(at(LOGS) == 2000 && store_slot_signature(LOGS) != s0, "another band, another signature");
}

// P2-4: g_owner_slots / g_evals / g_changed_count stay exact across put, put_eval, put_prepared_many,
// drop, drop_many, drop_band_many (keeping owner when the other band stays), drop_owner, mark_evals, and reset.
void owner_slots_index_consistency() {
    fresh();
    constexpr uintptr_t F3 = 0x1020;
    mem(F3, 50);
    auto verify_index = [&](const char* stage) {
        std::map<KilnOwner, std::set<uintptr_t>> expected;
        uint32_t expected_changed = 0;
        store_for_each([&](uintptr_t addr, const Slot& s) {
            for (const Layer& l : s.layers) expected[l.owner].insert(addr);
            if (std::memcmp(s.current, s.original, s.n) != 0) ++expected_changed;
        });
        std::vector<KilnOwner> expected_owners;
        for (const auto& [o, _] : expected) expected_owners.push_back(o);
        check(store_owners() == expected_owners, std::string(stage) + ": store_owners matches scan");
        check(store_changed() == expected_changed, std::string(stage) + ": store_changed matches scan");
        for (KilnOwner o : {PACK, REG, CODE, STANDIN}) {
            const auto it = expected.find(o);
            const bool want_has = it != expected.end() && !it->second.empty();
            check(owner_has_layers(o) == want_has, std::string(stage) + ": owner_has_layers");
            std::vector<uintptr_t> want_slots;
            if (want_has) want_slots.assign(it->second.begin(), it->second.end());
            check(store_owner_slots(o) == want_slots, std::string(stage) + ": store_owner_slots");
        }
    };
    verify_index("empty");
    check(put(PACK, kPackSeq, LOGS, 300) && put(CODE, next_code_seq(), F2, 99), "put pack+code");
    check(put_registry(LOGS, kPack2000) && put_stack(LOGS, kBigStacks), "put reg both bands on LOGS");
    check(put_registry(F3, {77}), "put reg band 0 on F3");
    flush();
    verify_index("after initial puts");
    check(store_owner_bands(REG) == std::vector<std::pair<uintptr_t, uint8_t>>({{LOGS, 3}, {F3, 1}}), "owner bands before drop_band_many");

    // Dropping band 1 on LOGS leaves band 0 on LOGS: REG must still own LOGS!
    check(store_drop_band_many(REG, {LOGS}, true) == 1, "drop stack band on LOGS");
    flush();
    verify_index("after dropping band 1 only on LOGS");
    check(store_owner_bands(REG) == std::vector<std::pair<uintptr_t, uint8_t>>({{LOGS, 1}, {F3, 1}}), "LOGS keeps band 0");

    // Dropping band 0 on LOGS removes REG from LOGS completely while keeping F3.
    check(store_drop_band_many(REG, {LOGS}, false) == 1, "drop registry band on LOGS");
    flush();
    verify_index("after dropping band 0 on LOGS");

    // store_put_prepared_many re-populates both bands, then store_drop_many and store_drop_owner clean up.
    std::vector<PreparedLayer> ls(2);
    ls[0].addr = LOGS, ls[0].kind = 1, ls[0].id = 1, ls[0].field = 0, ls[0].n = 4, ls[0].seq = registry_seq(1);
    ls[0].eval = std::make_shared<const LayerEval>(eval_of(kPack2000)), ls[0].source = "reg", ls[0].mod = "m";
    ls[1].addr = F2, ls[1].kind = 1, ls[1].id = 1, ls[1].field = 0, ls[1].n = 4, ls[1].seq = stack_seq(2);
    ls[1].eval = std::make_shared<const LayerEval>(eval_of(kBigStacks)), ls[1].source = "stack", ls[1].mod = "m";
    check(store_put_prepared_many(REG, ls) == 2, "put_prepared_many");
    flush();
    verify_index("after put_prepared_many");
    check(store_mark_evals() == 3, "store_mark_evals marks all 3 eval slots (LOGS, F2, F3)");
    flush();
    check(store_drop_many(REG, {LOGS, F2}) == 2, "drop_many");
    flush();
    verify_index("after drop_many");
    check(store_drop(PACK, LOGS), "drop PACK on LOGS");
    flush();
    verify_index("after single drop");
    check(store_drop_owner(REG) == 1 && store_drop_owner(CODE) == 1, "drop_owner remaining");
    flush();
    verify_index("after drop_owner all");
    check(store_changed() == 0, "all slots restored to original -> store_changed == 0");
}

// P2-5 / P0-3: store_flush_checked performs a single post-batch rd() readback even when unwritten != nullptr,
// and StoreMutex lock-free hold accounting reports and resets cleanly.
void flush_single_readback_and_lock_report() {
    fresh();
    constexpr size_t kN = 16;
    for (size_t i = 0; i < kN; ++i) {
        const uintptr_t a = 0x2000 + i * 8;
        mem(a, 100);
        check(put(PACK, kPackSeq, a, 200 + static_cast<uint32_t>(i)), "put pack slot");
    }
    std::string err;
    std::vector<uintptr_t> unwritten;
    g_rd_count = 0;
    const size_t wrote = store_flush_checked(&err, &unwritten);
    check(wrote == kN && unwritten.empty(), "all non-registry slots wrote and verified");
    // Non-registry slots need NO compare-before-write rd(), and only ONE post-batch readback rd() each (previously 2x!).
    check(g_rd_count == kN, "single post-batch rd() per dirty slot (got " + std::to_string(g_rd_count) + ", expected " + std::to_string(kN) + ")");

    // Lock-free StoreMutex hold report: acquire, inspect, and clear.
    (void)lock_report(true);
    {
        std::lock_guard lock(store_mutex());
    }
    const std::string rep = lock_report(true);
    check(rep.rfind("1 holds,", 0) == 0, "lock_report counted hold via lock-free atomics: " + rep);
    const std::string cleared = lock_report(false);
    check(cleared.rfind("0 holds,", 0) == 0, "lock_report(true) reset atomics cleanly: " + cleared);
}

// Review fix: put_layer() must check is_eval captured before std::sort(s.layers...) so inserting a lower-seq
// plain layer onto a slot that already has a higher-seq eval layer still marks sibling eval slots on the entry.
void put_plain_below_eval_marks_sibling_evals() {
    fresh();
    mem(LOGS, 10);
    mem(F2, 0);
    // LOGS has a registry eval layer (+1 over below); F2 has a formula eval layer reading LOGS's effective value * 3.
    check(store_put_eval(REG, registry_seq(1), 1, 1, 0, -1, LOGS, 4,
                         [](const uint8_t* below, uint8_t n, uint8_t* out, std::string*) {
                             const uint32_t v = u32(below) + 1;
                             std::memcpy(out, &v, n);
                             return true;
                         }, "reg logs"), "put eval on LOGS");
    check(store_put_eval(REG, registry_seq(2), 1, 1, 1, -1, F2, 4,
                         [](const uint8_t*, uint8_t n, uint8_t* out, std::string*) {
                             uint32_t lv = 0;
                             store_effective(LOGS, 4, reinterpret_cast<uint8_t*>(&lv));
                             const uint32_t v = lv * 3;
                             std::memcpy(out, &v, n);
                             return true;
                         }, "reg formula F2"), "put formula eval on F2");
    flush();
    check(at(LOGS) == 11 && at(F2) == 33, "initial evals: LOGS=11, F2=33");
    // Now put a lower-seq plain pack layer on LOGS (sorts before REG's eval layer on LOGS).
    check(put(PACK, kPackSeq, LOGS, 20, "pack logs"), "put plain pack layer below eval on LOGS");
    flush();
    check(at(LOGS) == 21, "LOGS re-evaluated to 21");
    check(at(F2) == 63, "sibling formula slot F2 was marked dirty and re-evaluated to 63 (got " + std::to_string(at(F2)) + ")");
}

// Review fix: StoreFoldCacheScope only caches top-level folds (t_fold_depth == 0) and isolates cache entries per scope.
void fold_cache_scope_isolation_and_depth_safety() {
    fresh();
    mem(LOGS, 10);
    mem(F2, 5);
    int external_factor = 2;
    // F2's eval reads external_factor (outside g_slots) so we can detect cross-scope cache reuse.
    check(store_put_eval(REG, registry_seq(1), 1, 1, 1, -1, F2, 4,
                         [&](const uint8_t* below, uint8_t n, uint8_t* out, std::string*) {
                             const uint32_t v = u32(below) * static_cast<uint32_t>(external_factor);
                             std::memcpy(out, &v, n);
                             return true;
                         }, "ext factor"), "put external-factor eval on F2");
    flush();
    check(at(F2) == 10, "initial F2 = 5 * 2 = 10");

    // Scope 1 caches F2 = 10; scope 2 must NOT reuse scope 1's cached fold even though g_eval_epoch did not move.
    {
        StoreFoldCacheScope scope1;
        uint32_t v = 0;
        check(store_effective(F2, 4, reinterpret_cast<uint8_t*>(&v)) && v == 10, "scope1 computes 10");
        external_factor = 4;
        check(store_effective(F2, 4, reinterpret_cast<uint8_t*>(&v)) && v == 10, "within scope1 reuses cached 10");
    }
    {
        StoreFoldCacheScope scope2;
        uint32_t v = 0;
        check(store_effective(F2, 4, reinterpret_cast<uint8_t*>(&v)) && v == 20, "scope2 does not reuse scope1 cache (got " + std::to_string(v) + ")");
    }

    // Cyclic recursive store_effective() at depth > 0 must NOT poison top-level fold cache with depth-truncated fallback.
    constexpr uintptr_t A1 = 0x3000, A2 = 0x3004;
    mem(A1, 1);
    mem(A2, 2);
    check(store_put_eval(REG, registry_seq(10), 1, 2, 0, -1, A1, 4,
                         [](const uint8_t*, uint8_t n, uint8_t* out, std::string*) {
                             uint32_t b = 0;
                             store_effective(A2, 4, reinterpret_cast<uint8_t*>(&b));
                             const uint32_t v = b + 10;
                             std::memcpy(out, &v, n);
                             return true;
                         }, "cyc A1"), "put cyclic A1");
    check(store_put_eval(REG, registry_seq(11), 1, 2, 1, -1, A2, 4,
                         [](const uint8_t*, uint8_t n, uint8_t* out, std::string*) {
                             uint32_t a = 0;
                             store_effective(A1, 4, reinterpret_cast<uint8_t*>(&a));
                             const uint32_t v = a + 100;
                             std::memcpy(out, &v, n);
                             return true;
                         }, "cyc A2"), "put cyclic A2");
    uint32_t uncached_a1 = 0, uncached_a2 = 0;
    check(store_effective(A1, 4, reinterpret_cast<uint8_t*>(&uncached_a1)), "uncached A1");
    check(store_effective(A2, 4, reinterpret_cast<uint8_t*>(&uncached_a2)), "uncached A2");
    {
        StoreFoldCacheScope scope;
        uint32_t cached_a1 = 0, cached_a2 = 0;
        check(store_effective(A1, 4, reinterpret_cast<uint8_t*>(&cached_a1)), "cached A1");
        check(store_effective(A2, 4, reinterpret_cast<uint8_t*>(&cached_a2)), "cached A2");
        check(cached_a1 == uncached_a1 && cached_a2 == uncached_a2,
              "StoreFoldCacheScope matches uncached cyclic folds (A1 " + std::to_string(cached_a1) + " vs " + std::to_string(uncached_a1) +
              ", A2 " + std::to_string(cached_a2) + " vs " + std::to_string(uncached_a2) + ")");
    }
}
}  // namespace

// bench: the flush's cost per slot with the registry band only (every old mod set) and with a stack-band layer over it (a
// generation-1 mod's field), 20,000 slots of 4 bytes each re-evaluated; -O2 (store_stack_test.sh builds it with ASan for the checks)
int bench() {
    constexpr int kSlots = 20000;
    auto run = [&](bool stack) {
        std::string e;
        store_reset(false, &e);
        g_mem.clear();
        for (int i = 0; i < kSlots; ++i) mem(0x100000 + uintptr_t(i) * 16, 250);
        for (int i = 0; i < kSlots; ++i) {
            const uintptr_t a = 0x100000 + uintptr_t(i) * 16;
            put(PACK, kPackSeq, a, 300);
            LayerModScope scope("m");
            store_put_eval(REG, registry_seq(1), 1, 1, 0, -1, a, 4, eval_of(kPack2000), "reg");
            if (stack) store_put_eval(REG, stack_seq(2), 1, 1, 0, -1, a, 4, eval_of(kBigStacks), "stack");
        }
        flush();
        const auto t0 = std::chrono::steady_clock::now();
        for (int k = 0; k < 10; ++k) {
            store_mark_evals();
            flush();
        }
        return std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count() / 10;
    };
    const double without = run(false), with = run(true);
    std::printf("store stack band bench: %d slots re-evaluated per flush: %.0f us with the registry band only, %.0f us with a stack-band layer too (%.1f ns per slot extra)\n",
                kSlots, without, with, (with - without) * 1000.0 / kSlots);
    return 0;
}

int main(int argc, char** argv) {
    if (argc > 1 && std::string(argv[1]) == "bench") return bench();
    const std::pair<const char*, void (*)()> tests[] = {
        {"band_constants", band_constants},
        {"case1_bigstacks_gen0_alone", case1_bigstacks_gen0_alone},
        {"case2_both_gen0", case2_both_gen0},
        {"case3_both_gen1", case3_both_gen1},
        {"case4_old_code_new_pack", case4_old_code_new_pack},
        {"case5_new_bigstacks_old_registry", case5_new_bigstacks_old_registry},
        {"stack_follows_the_old_stack", stack_follows_the_old_stack},
        {"stand_in_at_the_bottom", stand_in_at_the_bottom},
        {"another_writer_owns_the_slot", another_writer_owns_the_slot},
        {"stack_revert_is_compared", stack_revert_is_compared},
        {"reader_without_its_rows", reader_without_its_rows},
        {"conflicts", conflicts},
        {"blocks_self_conflict_suppression", blocks_self_conflict_suppression},
        {"prepared_turn_both_bands", prepared_turn_both_bands},
        {"signature_has_the_band", signature_has_the_band},
        {"one_band_dropped", one_band_dropped},
        {"owner_slots_index_consistency", owner_slots_index_consistency},
        {"flush_single_readback_and_lock_report", flush_single_readback_and_lock_report},
        {"put_plain_below_eval_marks_sibling_evals", put_plain_below_eval_marks_sibling_evals},
        {"fold_cache_scope_isolation_and_depth_safety", fold_cache_scope_isolation_and_depth_safety},
    };
    int failed = 0;
    for (auto& [name, fn] : tests) {
        try {
            fn();
            std::printf("ok   %s\n", name);
        } catch (const std::exception& e) {
            ++failed;
            std::printf("FAIL %s: %s\n", name, e.what());
        }
    }
    std::printf("store stack band: %d checks, %d failed tests\n", checks, failed);
    return failed ? 1 : 0;
}
