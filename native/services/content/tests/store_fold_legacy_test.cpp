// SPDX-License-Identifier: MIT
// kiln.content, host test (the Gate, DESIGN 3.5 and risk R2): every old mod keeps today's numbers. With no generation-1 layer
// the store must fold exactly as it did before the stack band (0e2e1cf4, "fold_legacy"). store_fold_legacy_test.sh builds
// this file twice, over the store of 0e2e1cf4 (STORE_HEADER/STORE_SRC from git) and over today's, runs 10,000 generated
// generation-0 layer sets through each (J3c's stand-ins below the packs, packs, the registry band's evaluated and plain layers,
// code, drops, another writer's writes, flushes) and diffs everything the store says about them: game memory after each flush,
// store_effective, store_below_registry, store_effective_without_registry, store_original, store_game_original, store_changed,
// the conflicts and the skipped writes. Only API both stores have is used. Byte for byte, or the test fails (the old store first
// gets today's two changes to when an entry's formulas are evaluated again: store_fold_legacy_test.sh). (Review of G2: the
// old store is c97f27ca's, with J3c's stand-in band: the old stack keeps the stand-in at its bottom, DESIGN 0.3.)
#include <windows.h>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include STORE_HEADER
#include STORE_SRC

namespace kc {
const KilnApi* g_api = nullptr;
Engine E;
namespace {
std::map<uintptr_t, uint8_t> g_mem;
Registry g_items;
}  // namespace
void logf(int, const char*, ...) {}
bool rd(uintptr_t address, void* out, size_t n) {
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

uint64_t g_rng = 0x9E3779B97F4A7C15ull;
uint64_t next() {  // splitmix64: the same sets on both builds
    uint64_t z = (g_rng += 0x9E3779B97F4A7C15ull);
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
    return z ^ (z >> 31);
}
uint32_t pick(uint32_t n) { return static_cast<uint32_t>(next() % n); }

constexpr uintptr_t kSlots[] = {0x1000, 0x1010, 0x1020, 0x1030, 0x1040};
constexpr KilnOwner kPacks[] = {11, 12, 13}, kCodes[] = {41, 42}, kRegs[] = {33, 34}, kStandIns[] = {61, 62};  // stand-ins: one owner per package
const char* const kMods[] = {"", "bigstacks", "registry-mixed-test", "auto-loot"};

uint32_t at(uintptr_t a) {
    uint32_t v = 0;
    rd(a, &v, 4);
    return v;
}
void mem(uintptr_t a, uint32_t v) {
    for (int i = 0; i < 4; ++i) g_mem[a + i] = static_cast<uint8_t>(v >> (8 * i));
}
void fresh() {
    std::string e;
    store_reset(false, &e);
    g_mem.clear();
    for (uintptr_t a : kSlots) mem(a, 10 + pick(400));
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
// an evaluated registry layer: mul / add / raise-only to a floor / a value / no value (holds the value below)
LayerEval eval_of(uint32_t kind, uint32_t k) {
    return [kind, k](const uint8_t* below, uint8_t n, uint8_t* out, std::string* why) {
        uint32_t v = 0;
        std::memcpy(&v, below, n);
        switch (kind) {
            case 0: v = v * k; break;
            case 1: v = v + k; break;
            case 2: v = v < k ? k : v; break;
            case 3: v = k; break;
            default: *why = "does not fit"; return false;
        }
        std::memcpy(out, &v, n);
        return true;
    };
}
std::string hex(const uint8_t* b, size_t n) {
    static const char* d = "0123456789abcdef";
    std::string s;
    for (size_t i = 0; i < n; ++i) s += d[b[i] >> 4], s += d[b[i] & 15];
    return s;
}
std::string g_trace;
void line(const std::string& s) { g_trace += s, g_trace += '\n'; }
void observe(uint32_t set, uint32_t step) {
    std::string s = "set " + std::to_string(set) + " step " + std::to_string(step) + ":";
    const LayerEval reader = eval_of(1, 1000);  // a reader's evaluation of the registry's rows without its own
    for (uintptr_t a : kSlots) {
        uint8_t eff[4] = {}, below[4] = {}, without[4] = {}, without_none[4] = {}, orig[4] = {};
        const bool e = store_effective(a, 4, eff), b = store_below_registry(a, 4, below);
        const bool w = store_effective_without_registry(a, 4, &reader, without);
        const bool wn = store_effective_without_registry(a, 4, nullptr, without_none);
        const bool o = store_original(a, 4, orig);
        uint8_t game[4] = {};
        const bool gm = store_game_original(a, 4, game);
        s += " [" + std::to_string(at(a)) + " e" + (e ? hex(eff, 4) : "-") + " b" + (b ? hex(below, 4) : "-") + " w" + (w ? hex(without, 4) : "-") +
             " n" + (wn ? hex(without_none, 4) : "-") + " o" + (o ? hex(orig, 4) : "-") + " g" + (gm ? hex(game, 4) : "-") + (store_has(a) ? " has" : "") + "]";
    }
    s += " changed " + std::to_string(store_changed());
    for (const Conflict& c : store_conflicts()) s += " {" + c.what + "|" + c.winner + "|" + c.loser + "|" + c.winner_value + "|" + c.loser_value + "}";
    for (const StoreSkipped& k : store_skipped()) s += " <" + std::to_string(k.addr) + " " + hex(k.was, k.n) + " " + k.mod + " " + k.source + (k.revert ? " revert" : "") + ">";
    line(s);
}

void one_set(uint32_t set) {
    fresh();
    uint32_t pack_seq = 0, ordinal = 0, standin = 0;
    const uint32_t steps = 2 + pick(14);
    for (uint32_t step = 0; step < steps; ++step) {
        const uintptr_t a = kSlots[pick(5)];
        uint8_t b[4];
        const uint32_t v = pick(2000);
        std::memcpy(b, &v, 4);
        LayerModScope scope(kMods[pick(4)]);
        switch (pick(13)) {
            case 0: case 1: {  // a data pack's layer (pack_base: 1 << 44 | mod << 32 | file)
                const uint64_t seq = (1ull << 44) | (uint64_t{pick(3)} << 32) | ++pack_seq;
                store_put(kPacks[pick(3)], seq, 1, 1, 0, -1, a, 4, b, "pack " + std::to_string(pick(3)) + ": content/a.json");
                break;
            }
            case 2: store_put(kCodes[pick(2)], next_code_seq(), 1, 1, 0, -1, a, 4, b, "mod code"); break;
            case 3: case 4:
                store_put_eval(kRegs[pick(2)], registry_seq(++ordinal), 1, 1, 0, -1, a, 4, eval_of(pick(5), 1 + pick(5)), "registry rows");
                break;
            case 5: store_put(kRegs[pick(2)], registry_seq(++ordinal), 1, 1, 0, -1, a, 4, b, "registry value"); break;
            case 6: store_drop(pick(2) ? kPacks[pick(3)] : kRegs[pick(2)], a); break;
            case 7: store_drop_owner(pick(2) ? kCodes[pick(2)] : kRegs[pick(2)]); break;
            case 8: mem(a, v); break;  // another writer (a ShroudForge run-time write, a DLL)
            case 9: store_mark_evals(); break;
            case 11: {  // J3c: a replayed package's stand-in, plain bytes in the band below every pack (registry_live.cpp put_standin)
                store_put(kStandIns[pick(2)], standin_seq(++standin), 1, 1, 0, -1, a, 4, b, "replay pkg: stand-in");
                line("standin " + std::to_string(a));
                break;
            }
            case 12: store_drop(kStandIns[pick(2)], a); break;  // a package taken out of a world
            default: break;
        }
        if (pick(3) == 0) {
            std::string e;
            std::vector<uintptr_t> unwritten;
            store_flush_checked(&e, &unwritten);
            line("flush " + std::to_string(unwritten.size()) + (e.empty() ? "" : " " + e.substr(0, e.find(" (first"))));
        }
        observe(set, step);
    }
    std::string e;
    store_flush(&e);
    observe(set, steps);
    store_reset(pick(2) == 0, &e);  // a world going away, with or without its revert
    std::string m;
    for (uintptr_t a : kSlots) m += " " + std::to_string(at(a));
    line("reset" + m);
}
}  // namespace

int main(int argc, char** argv) {
    const uint32_t sets = argc > 1 ? static_cast<uint32_t>(std::stoul(argv[1])) : 10000;
    for (uint32_t i = 0; i < sets; ++i) one_set(i);
    std::fwrite(g_trace.data(), 1, g_trace.size(), stdout);
    return 0;
}
