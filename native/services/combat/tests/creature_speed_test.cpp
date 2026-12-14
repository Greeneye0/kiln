// SPDX-License-Identifier: MIT
// kiln.combat.speed's creature attack speed (creature_speed.h) on the host, over fakes: the attack index (arsenal_info's
// JSON -> sequence ids), the authority's table, the classification and its cache, the body check, the three hook bodies
// with creatures next to players (player bytes identical), presentation by exact instance, graph rebind and pointer
// reuse, a replay of an attack's clock against the game's span-based event selection (boundary-crossing windows, an
// interrupted attack, a high-rate sweep), and the tables under threads (TSan).
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <memory>
#include <random>
#include <string>
#include <thread>
#include <vector>

#include <atomic>

#include "../creature_speed.h"

using namespace kc::speed;
namespace cs = kc::speed::creature;

static int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

// keen::actor::ActionSequenceTrigger as every reflected build has it (HitReaction 20, ExternalTrigger 22, Death 25);
// the DLL reads them by name.
enum : uint16_t { kPrimary = 1, kHitReaction = 20, kExternalTrigger = 22, kDeath = 25 };

// ---- the game's GUID text as kiln.creatures writes it (native/services/creatures/catalog.cpp guid_text) ----
static std::string guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5],
                  g[4], g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}
static void make_guid(uint8_t g[16], uint32_t seed) {
    for (int i = 0; i < 16; ++i) g[i] = static_cast<uint8_t>((seed * 2654435761u) >> (i % 4 * 8)) ^ static_cast<uint8_t>(i * 37);
}
static uint32_t seq_of(uint32_t seed) {
    uint8_t g[16];
    make_guid(g, seed);
    return cs::fnv1a(g, 16);
}

// ---- a fake ledger: entity -> incarnation; busy: no answer ----
static std::atomic<uint32_t> g_ledger[8] = {};  // slot i: entity ids kEntity[i]
static const uint32_t kEntities[8] = {5000, 0x80000005u, 1024, 777777, 2000, 2001, 2002, 2003};
static std::atomic<bool> g_ledger_busy{false};
static std::atomic<uint64_t> g_ledger_calls{0};
static std::atomic<uint64_t> g_entity_calls{0};
static int fake_alive(uint32_t entity, uint32_t incarnation) {
    g_ledger_calls.fetch_add(1, std::memory_order_relaxed);
    if (g_ledger_busy.load(std::memory_order_relaxed)) return -1;
    for (int i = 0; i < 8; ++i)
        if (kEntities[i] == entity) return g_ledger[i].load(std::memory_order_relaxed) == incarnation ? 1 : 0;
    return 0;
}
static void ledger_set(uint32_t entity, uint32_t incarnation) {
    for (int i = 0; i < 8; ++i)
        if (kEntities[i] == entity) g_ledger[i].store(incarnation);
}
// ---- the world fixture: the players' state as speed_test.cpp sets it up, and the creature state ----
struct World {
    RateTable rates;
    ActionRecords records;
    RangedTypes ranged;
    Bindings bindings;
    ItemKinds items;
    Counters counters;
    Layout L;
    cs::CreatureTable table;
    cs::Records authority, presentation;
    cs::CreatureBindings creature_bindings;
    cs::CCounters cc;
    cs::CLayout CL;
    World() {
        L.seq_reg = 7;
        L.seq_trigger = 0x18;
        L.seq_item = 0x38;
        L.server_actor = -0x7C;
        L.client_actor = 0x14;
        L.routes.primary = kPrimary;
        const KilnActionItemKind list[] = {{0xAA, KILN_ACTION_MELEE, 0, {}}};
        items.set(list, 1);
        CL.hit_reaction = kHitReaction, CL.death = kDeath;
        CL.attack_triggers = (uint64_t{1} << kExternalTrigger) | (uint64_t{1} << kPrimary);
        for (auto& e : g_ledger) e.store(0);
        g_ledger_busy = false;
    }
    Env env(uint8_t scope, uint8_t program, uint32_t step = 100, uint32_t local = 0, uint32_t now = 1000) {
        Env e;
        e.rates = &rates, e.records = &records, e.ranged = &ranged, e.bindings = &bindings, e.items = &items;
        e.entity_of = [](uintptr_t accessor) -> uint32_t {
            ++g_entity_calls;
            return accessor ? *reinterpret_cast<uint32_t*>(accessor) : 0;
        };
        e.local_player = local;
        e.mark = Mark{scope, program, step};
        e.now_ms = now;
        return e;
    }
    cs::CEnv cenv(bool presentation_on = true) {
        cs::CEnv e;
        e.bindings = &creature_bindings;
        e.table = &table, e.authority = &authority, e.presentation = &presentation;
        e.alive = &fake_alive;
        e.L = CL;
        e.presentation_on = presentation_on;
        return e;
    }
    // one row per call: entity, incarnation, rate, the attack sequence seeds
    void rows(std::vector<cs::RowInput> in) { table.replace(in.data(), static_cast<uint32_t>(in.size())); }
};

static cs::RowInput row(uint32_t entity, uint32_t inc, float rate, std::vector<uint32_t> seeds) {
    cs::RowInput r;
    r.entity = entity, r.incarnation = inc, r.rate = rate, r.attacks_known = true;
    for (uint32_t s : seeds) r.attacks.push_back(seq_of(s));
    std::sort(r.attacks.begin(), r.attacks.end());
    r.attacks.erase(std::unique(r.attacks.begin(), r.attacks.end()), r.attacks.end());
    return r;
}

struct SeqFrame {
    uint8_t seq[0xBF8] = {};
    int64_t elapsed = 33'333'333;
    uint32_t entity;
    KilnRegisters r{};
    SeqFrame(uint32_t e, uint32_t sequence, int64_t trigger_time, uint16_t trigger = kExternalTrigger, uint32_t item = 0) : entity(e) {
        std::memcpy(seq + 0, &sequence, 4);
        std::memcpy(seq + 8, &trigger_time, 8);
        std::memcpy(seq + 0x18, &trigger, 2);
        std::memcpy(seq + 0x38, &item, 4);
        r.rax = reinterpret_cast<uintptr_t>(&elapsed);
        r.rbx = reinterpret_cast<uintptr_t>(&entity);
        r.rdi = reinterpret_cast<uintptr_t>(seq);
    }
};

// ---- the attack index ----
static void attack_index() {
    // FNV-1a-32 reference values
    CHECK(cs::fnv1a(nullptr, 0) == 0x811c9dc5u);
    CHECK(cs::fnv1a(reinterpret_cast<const uint8_t*>("a"), 1) == 0xe40c292cu);
    CHECK(cs::fnv1a(reinterpret_cast<const uint8_t*>("foobar"), 6) == 0xbf9cf968u);
    // guid_text <-> bytes, every byte position
    for (uint32_t seed = 1; seed < 200; ++seed) {
        uint8_t g[16], back[16] = {};
        make_guid(g, seed);
        CHECK(cs::guid_from_text(guid_text(g), back) && std::memcmp(g, back, 16) == 0);
    }
    uint8_t g[16];
    CHECK(!cs::guid_from_text("", g) && !cs::guid_from_text("0123", g));
    CHECK(!cs::guid_from_text("0123456789abcdef0123456789abcdef0123", g));          // no dashes
    CHECK(!cs::guid_from_text("01234567-89ab-cdef-0123-456789abcdeg", g));          // not hex
    CHECK(cs::guid_from_text("01234567-89AB-CDEF-0123-456789ABCDEF", g));           // upper case is hex too
    // arsenal_info's text (nlohmann, sorted keys); a "sequence" word in problems and rules is never read
    uint8_t a[16], b[16], zero[16] = {};
    make_guid(a, 11), make_guid(b, 12);
    const std::string json = std::string("{\"address\":\"0x1\",\"attacks\":[") +
                             "{\"guid\":\"" + guid_text(b) + "\",\"index\":0,\"selection\":{\"sequence\":\"" + guid_text(zero) + "\"},\"sequence\":\"" + guid_text(a) + "\",\"style\":\"melee\"}," +
                             "{\"guid\":\"x\",\"index\":1,\"sequence\":\"" + guid_text(b) + "\",\"style\":\"a \\\"sequence\\\" in text\"}," +
                             "{\"guid\":\"y\",\"index\":2,\"sequence\":\"" + guid_text(a) + "\"}," +      // the same sequence twice
                             "{\"guid\":\"z\",\"index\":3,\"sequence\":\"" + guid_text(zero) + "\"}" +    // no sequence
                             "],\"guid\":\"g\",\"kiln\":true,\"problems\":[\"sequence " + guid_text(b) + "\"],\"rules\":[{\"sequence\":\"" + guid_text(b) + "\"}]}";
    std::vector<uint32_t> ids;
    CHECK(cs::attack_sequences(json, &ids));
    std::vector<uint32_t> want = {cs::fnv1a(a, 16), cs::fnv1a(b, 16)};
    std::sort(want.begin(), want.end());
    CHECK(ids == want);
    // a rule's sequence (rules array) is not an attack
    const std::string only_rules = "{\"attacks\":[],\"rules\":[{\"sequence\":\"" + guid_text(a) + "\"}]}";
    CHECK(cs::attack_sequences(only_rules, &ids) && ids.empty());
    // no attacks array, cut off, not an array
    CHECK(!cs::attack_sequences("{\"guid\":\"g\"}", &ids));
    CHECK(!cs::attack_sequences(json.substr(0, json.size() / 2), &ids));
    CHECK(!cs::attack_sequences("{\"attacks\":3}", &ids));
    // a nested "attacks" (inside problems) is not the arsenal's
    CHECK(!cs::attack_sequences("{\"problems\":{\"attacks\":[{\"sequence\":\"" + guid_text(a) + "\"}]}}", &ids));
}

// ---- the authority's table ----
static void table() {
    cs::CreatureTable t;
    cs::Hit h;
    CHECK(!t.any() && !t.find(5000, 1, &h));
    std::vector<cs::RowInput> in = {row(9000, 3, 0.5f, {1, 2}), row(5000, 7, 2.0f, {1, 2}), row(0x80000005u, 1, 4.0f, {3})};
    CHECK(t.replace(in.data(), 3) == 3 && t.any() && t.size() == 3);
    const uint32_t g1 = t.generation();
    CHECK(t.find(5000, seq_of(1), &h) && h.attack && h.rate == 2.0f && h.incarnation == 7 && h.generation == g1);
    CHECK(t.find(5000, seq_of(3), &h) && !h.attack && h.rate == 2.0f);
    CHECK(t.find(9000, seq_of(2), &h) && h.attack && h.rate == 0.5f);
    CHECK(t.find(0x80000005u, seq_of(3), &h) && h.attack && h.rate == 4.0f);  // a group id (bit 31)
    CHECK(!t.find(5001, seq_of(1), &h) && !t.find(0, seq_of(1), &h));
    // replace: rows gone, generation moves
    in = {row(5000, 8, 3.0f, {4})};
    t.replace(in.data(), 1);
    CHECK(t.generation() == g1 + 1);
    CHECK(t.find(5000, seq_of(4), &h) && h.incarnation == 8 && h.rate == 3.0f && h.attack);
    CHECK(t.find(5000, seq_of(1), &h) && !h.attack);
    CHECK(!t.find(9000, seq_of(2), &h));
    // the arithmetic domain, not the players' clamp
    in = {row(5000, 1, 1e9f, {1}), row(5001, 1, 1e-9f, {1}), row(5002, 1, 0.25f, {1}), row(5003, 1, 40.0f, {1})};
    t.replace(in.data(), 4);
    CHECK(t.find(5000, 0, &h) && h.rate == cs::kRateCeil);
    CHECK(t.find(5001, 0, &h) && h.rate == cs::kRateFloor);
    CHECK(t.find(5002, 0, &h) && h.rate == 0.25f);
    CHECK(t.find(5003, 0, &h) && h.rate == 40.0f);
    CHECK(!cs::usable_rate(0.0f) && !cs::usable_rate(-1.0f) && !cs::usable_rate(NAN) && !cs::usable_rate(INFINITY) && cs::usable_rate(1e-30f));
    // rows past the bound are dropped and counted; rows of one arsenal share their ids
    std::vector<cs::RowInput> many;
    for (uint32_t i = 0; i < cs::kMaxRows + 5; ++i) many.push_back(row(10000 + i, 1, 2.0f, {1, 2, 3}));
    CHECK(t.replace(many.data(), static_cast<uint32_t>(many.size())) == cs::kMaxRows && t.dropped() == 5);
    CHECK(t.find(10000 + cs::kMaxRows - 1, seq_of(3), &h) && h.attack);
    CHECK(!t.find(10000 + cs::kMaxRows, seq_of(3), &h));
    // a row's attacks past 256 are cut, never read past
    cs::RowInput big;
    big.entity = 5000, big.incarnation = 1, big.rate = 2.0f;
    for (uint32_t i = 1; i <= 300; ++i) big.attacks.push_back(i);
    t.replace(&big, 1);
    CHECK(t.find(5000, 256, &h) && h.attack);
    CHECK(t.find(5000, 257, &h) && !h.attack);
    // A lower id must never displace another accepted creature, even at the full arsenal size.
    std::vector<cs::RowInput> pools;
    for (uint32_t i = 0; i < cs::kMaxRows; ++i) {
        cs::RowInput r;
        r.entity = 20000 + i, r.incarnation = 1, r.rate = 2.0f;
        for (uint32_t k = 0; k < 256; ++k) r.attacks.push_back(i * 1000 + k + 1);
        pools.push_back(r);
    }
    CHECK(t.replace(pools.data(), cs::kMaxRows) == cs::kMaxRows && t.dropped() == 0);
    CHECK(t.find(20000, 1, &h) && h.attack);
    CHECK(t.find(20069, 69 * 1000 + 1, &h) && h.attack && h.rate == 2.0f);
    CHECK(t.find(21023, 1023 * 1000 + 256, &h) && h.attack);
    CHECK(t.find(21023, 1, &h) && !h.attack);
    // empty
    t.replace(nullptr, 0);
    CHECK(!t.any() && !t.find(20000, 1, &h));
}

// ---- the authority clock ----
static void authority() {
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    ledger_set(5000, 7), ledger_set(0x80000005u, 1), ledger_set(1024, 2);
    w.rows({row(5000, 7, 2.0f, {1, 2}), row(0x80000005u, 1, 0.5f, {3}), row(1024, 2, 3.0f, {1})});
    auto step = [&](uint32_t e, uint32_t sequence, int64_t trig, uint16_t type, uint32_t at, uint8_t scope = kAuthority,
                    uint8_t program = kProgSim) {
        SeqFrame f(e, sequence, trig, type);
        seq_clock_all(f.r, w.L, w.env(scope, program, at), w.counters, w.cenv(), w.cc);
        return f.elapsed;
    };
    // an attack of the arsenal: scaled; the record follows (the graph binds at it)
    CHECK(step(5000, seq_of(1), 111, kExternalTrigger, 100) == 66'666'666 && w.cc.authority == 1);
    CHECK(w.authority.recent(5000, 100) == 2.0f && w.authority.recent(5000, 101) == 1.0f && w.authority.recent(5000, 102) == 1.0f);
    // the next stage of the same attack (sub-sequence and time move, id and trigger stay): the cached class
    CHECK(step(5000, seq_of(1), 111, kExternalTrigger, 101) == 66'666'666);
    // a group id (bit 31) and the first id past the players' range
    CHECK(step(0x80000005u, seq_of(3), 5, kExternalTrigger, 100) == 16'666'667);
    CHECK(step(1024, seq_of(1), 5, kExternalTrigger, 100) == 99'999'999);
    // another sequence of the same creature (a walk start, an emote, an unknown one): the game's
    const uint64_t kept = w.cc.kept.load();
    CHECK(step(5000, seq_of(9), 112, kExternalTrigger, 102) == 33'333'333 && w.cc.kept == kept + 1);
    CHECK(w.authority.recent(5000, 102) == 1.0f);
    // hit reaction and death stay at 1 even with an attack's id
    CHECK(step(5000, seq_of(1), 113, kHitReaction, 103) == 33'333'333);
    CHECK(step(5000, seq_of(1), 114, kDeath, 104) == 33'333'333);
    // a creature without a row; a player id: never the creature path
    CHECK(step(5001, seq_of(1), 1, kExternalTrigger, 100) == 33'333'333);
    CHECK(step(3, seq_of(1), 1, kExternalTrigger, 100) == 33'333'333);
    // prediction never scales a creature; an unmarked run neither (counted)
    CHECK(step(5000, seq_of(1), 115, kExternalTrigger, 105, kPrediction) == 33'333'333);
    const uint64_t un = w.cc.unmarked.load();
    CHECK(step(5000, seq_of(1), 115, kExternalTrigger, 105, kScopeNone, kProgNone) == 33'333'333 && w.cc.unmarked == un + 1);
    CHECK(step(5000, seq_of(1), 115, kExternalTrigger, 105, kAuthority, kProgGraph) == 33'333'333);
    // a stall stays the game's
    {
        SeqFrame f(5000, seq_of(1), 116, kExternalTrigger);
        f.elapsed = 400'000'000;
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 106), w.counters, w.cenv(), w.cc);
        CHECK(f.elapsed == 400'000'000);
    }
}

// ---- the body: an id reused for another body never keeps the row's rate; a busy ledger decides nothing new ----
static void bodies() {
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    ledger_set(5000, 7);
    w.rows({row(5000, 7, 2.0f, {1})});
    auto step = [&](uint32_t sequence, int64_t trig, uint32_t at) {
        SeqFrame f(5000, sequence, trig);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, at), w.counters, w.cenv(), w.cc);
        return f.elapsed;
    };
    CHECK(step(seq_of(1), 10, 100) == 66'666'666);
    // Neither the graph nor the host viewer can inherit the record before the next sequence call.
    ledger_set(5000, 8);
    CHECK(cs::graph_rate(kAuthority, 5000, 101, w.cenv()) == 1.0f);
    SeqFrame reused(5000, seq_of(1), 10);
    seq_clock_all(reused.r, w.L, w.env(kPresentation, kProgSim, 101), w.counters, w.cenv(), w.cc);
    CHECK(reused.elapsed == 33'333'333);
    ledger_set(5000, 7);
    // A busy ledger cannot vouch for the old key after reuse.
    g_ledger_busy = true;
    CHECK(step(seq_of(1), 10, 101) == 33'333'333);
    // ... a new instance is not classified while it gives no answer
    const uint64_t busy = w.cc.busy.load();
    CHECK(step(seq_of(1), 11, 102) == 33'333'333 && w.cc.busy == busy + 1);
    g_ledger_busy = false;
    CHECK(step(seq_of(1), 11, 103) == 66'666'666);
    // the body died and the id came back for another (incarnation 8): the same attack id, nothing scaled, counted
    ledger_set(5000, 8);
    const uint64_t gone = w.cc.gone.load();
    CHECK(step(seq_of(1), 11, 104) == 33'333'333 && w.cc.gone == gone + 1);
    CHECK(step(seq_of(1), 12, 105) == 33'333'333);
    CHECK(w.authority.recent(5000, 105) == 1.0f);
    // the ledger asked every step (never cached): one call per step of a rated creature
    const uint64_t calls = g_ledger_calls.load();
    step(seq_of(1), 12, 106), step(seq_of(1), 12, 107);
    CHECK(g_ledger_calls == calls + 2);
    // no ledger at all: nothing scales
    auto nw_p = std::make_unique<World>();
    World& nw = *nw_p;
    nw.rows({row(5000, 7, 2.0f, {1})});
    ledger_set(5000, 7);
    cs::CEnv ce = nw.cenv();
    ce.alive = nullptr;
    SeqFrame f(5000, seq_of(1), 10);
    seq_clock_all(f.r, nw.L, nw.env(kAuthority, kProgSim), nw.counters, ce, nw.cc);
    CHECK(f.elapsed == 33'333'333);
}

// ---- the cache expires on any transition ----
static void transitions() {
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    ledger_set(5000, 7);
    w.rows({row(5000, 7, 2.0f, {1, 2})});
    auto step = [&](uint32_t sequence, int64_t trig, uint16_t type, uint32_t at) {
        SeqFrame f(5000, sequence, trig, type);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, at), w.counters, w.cenv(), w.cc);
        return f.elapsed;
    };
    CHECK(step(seq_of(1), 10, kExternalTrigger, 100) == 66'666'666);
    // An interruption may reuse the runtime key. The current trigger always wins on both clocks.
    CHECK(step(seq_of(1), 10, kHitReaction, 100) == 33'333'333);
    CHECK(step(seq_of(1), 10, kExternalTrigger, 100) == 66'666'666);
    CHECK(step(seq_of(1), 10, kDeath, 100) == 33'333'333);
    CHECK(step(seq_of(1), 10, kExternalTrigger, 100) == 66'666'666);
    for (uint16_t other : {0, 7, 10, 19, 21, 23, 26, 60000, 65535}) {
        CHECK(step(seq_of(1), 10, other, 100) == 33'333'333);
        CHECK(step(seq_of(1), 10, kExternalTrigger, 100) == 66'666'666);
    }
    w.CL.death = -1;
    CHECK(!w.CL.ok());
    w.CL.death = kDeath;
    auto invalid = w.CL;
    invalid.trigger_time = 3063;
    CHECK(!invalid.ok());
    invalid = w.CL;
    invalid.seq_id = 8;
    CHECK(!invalid.ok());
    // the table changed (another mod's value, a clear): the same instance takes the new rate at once
    w.rows({row(5000, 7, 4.0f, {1, 2})});
    CHECK(step(seq_of(1), 10, kExternalTrigger, 101) == 133'333'332);
    // cleared: the same instance goes back to the game's
    w.rows({});
    CHECK(step(seq_of(1), 10, kExternalTrigger, 102) == 33'333'333);
    w.rows({row(1024, 1, 2.0f, {1})});
    CHECK(cs::graph_rate(kAuthority, 5000, 102, w.cenv()) == 1.0f);
    w.rows({});
    // the server's Pre sweeps the records of creatures without a row (nothing reads them meanwhile: no table, no links)
    CHECK(w.authority.sweep(30, [&](uint32_t e) {
        cs::Hit h;
        return !w.table.find(e, 0, &h);
    }) == 1);
    CHECK(w.authority.recent(5000, 102) == 1.0f);
    // set again; an interrupted attack: the hit reaction that cuts it runs at 1, then the next attack at the rate
    w.rows({row(5000, 7, 2.0f, {1, 2})});
    CHECK(step(seq_of(2), 20, kExternalTrigger, 103) == 66'666'666);
    CHECK(step(seq_of(7), 21, kHitReaction, 104) == 33'333'333);
    CHECK(w.authority.recent(5000, 104) == 1.0f);
    CHECK(step(seq_of(1), 22, kExternalTrigger, 105) == 66'666'666);
    // the same attack again (a combo repeat): a new trigger time is a new instance, classified again
    CHECK(step(seq_of(1), 23, kExternalTrigger, 106) == 66'666'666);
    cs::Records::Cache c = w.authority.cached(5000);
    CHECK(c.valid && c.trigger == 23 && c.sequence == seq_of(1) && c.rate == 2.0f && c.incarnation == 7);
}

// ---- players next to creatures: identical bytes, records and counters ----
static void players_identical() {
    // the same player steps through seq_clock alone and through seq_clock_all with creature rows
    auto a_p = std::make_unique<World>(), b_p = std::make_unique<World>();
    World &a = *a_p, &b = *b_p;
    ledger_set(5000, 7);
    bool any = false;
    const float d[3] = {2.0f, 1.0f, 3.0f};
    KilnActionRate p[1] = {{4, {1.5f, 1.0f, 1.0f}}};
    CHECK(a.rates.set(d, p, 1, &any) && b.rates.set(d, p, 1, &any));
    b.rows({row(5000, 7, 0.5f, {1}), row(3, 1, 9.0f, {1})});  // a player id in the table is never read (managed refuses it)
    const auto calls = g_entity_calls.load();
    unsigned samples = 0;
    std::mt19937 rng(7);
    for (int i = 0; i < 2000; ++i) {
        const uint32_t player = 1 + rng() % 6;
        const uint8_t scope = static_cast<uint8_t>(1 + rng() % 3);
        const uint16_t trig = rng() % 2 ? kPrimary : kExternalTrigger;
        const uint32_t item = rng() % 2 ? 0xAA : 0;
        const uint32_t at = 100 + i / 3;
        SeqFrame fa(player, seq_of(1), 5, trig, item), fb(player, seq_of(1), 5, trig, item);
        fa.elapsed = fb.elapsed = 1 + static_cast<int64_t>(rng() % 60'000'000);
        SeqSeen sa{}, sb{};
        seq_clock(fa.r, a.L, a.env(scope, kProgSim, at, 4), a.counters, &sa);
        seq_clock_all(fb.r, b.L, b.env(scope, kProgSim, at, 4), b.counters, b.cenv(), b.cc, &sb);
        CHECK(sa.entity == sb.entity && sa.kind == sb.kind && bits(sa.rate) == bits(sb.rate) &&
              sa.before == sb.before && sa.after == sb.after && sa.seq == sb.seq && sa.sub == sb.sub);
        samples += sa.entity != 0;
        CHECK(fa.elapsed == fb.elapsed);
        CHECK(std::memcmp(fa.seq, fb.seq, sizeof fa.seq) == 0);
        CHECK(a.records.recent(scope, player, at) == b.records.recent(scope, player, at));

        // Include prediction, local and remote presentation, non-first passes, reused
        // pointers and the bytes outside xmm3's low float in the player oracle.
        uint8_t frame[0x200]{};
        KilnRegisters expected{}, actual{};
        expected.rbp = reinterpret_cast<uintptr_t>(frame + 0x100);
        std::memcpy(frame + 0x100 + (scope == kPresentation ? a.L.client_actor : a.L.server_actor), &player, 4);
        expected.rax = expected.rcx = 0x10000u + 64u * (i % 17);
        expected.r8 = i % 3;
        const float dt = 0.033f;
        std::memset(expected.xmm3.bytes, 0xa5, sizeof expected.xmm3.bytes);
        std::memcpy(expected.xmm3.bytes, &dt, 4);
        std::memcpy(&actual, &expected, sizeof actual);
        graph_bind(expected, a.L, a.env(scope, kProgGraph, at, 4, i));
        graph_bind_all(actual, b.L, b.env(scope, kProgGraph, at, 4, i), b.cenv());
        graph_eval(expected, a.env(kScopeNone, kProgNone, 0, 0, i), a.counters);
        graph_eval_all(actual, b.env(kScopeNone, kProgNone, 0, 0, i), b.counters, b.cenv(), b.cc);
        CHECK(std::memcmp(&expected, &actual, sizeof actual) == 0);
    }
    CHECK(samples > 0);
    CHECK(g_entity_calls == calls + 4000);  // one entity lookup per call for both hook paths
    CHECK(a.counters.seq == b.counters.seq && a.counters.unmarked == b.counters.unmarked);
    CHECK(a.counters.graph > 0 && a.counters.graph == b.counters.graph);
    CHECK(b.cc.authority == 0 && b.cc.presentation == 0 && b.cc.graph == 0);
    // The original binder is dormant at identity. A creature rate must not
    // blank a player binding while player rates are temporarily disabled.
    KilnRegisters player_graph{};
    uint8_t storage[0x200]{};
    player_graph.rbp = reinterpret_cast<uintptr_t>(storage + 0x100);
    player_graph.rax = player_graph.rcx = 0x10000;
    const uint32_t actor = 4;
    std::memcpy(storage + 0x100 + a.L.server_actor, &actor, 4);
    const float normal[] = {1, 1, 1};
    for (auto* world : {&a, &b}) {
        world->records.put(kAuthority, actor, 2.5f, 999);
        CHECK(world->rates.set(normal, nullptr, 0, &any) && !any);
        CHECK(world->bindings.put(player_graph.rax, 2.5f, 3000));
    }
    graph_bind(player_graph, a.L, a.env(kAuthority, kProgGraph, 999, 4, 3001));
    graph_bind_all(player_graph, b.L, b.env(kAuthority, kProgGraph, 999, 4, 3001), b.cenv());
    CHECK(a.rates.set(d, p, 1, &any) && b.rates.set(d, p, 1, &any));
    const float delta = 0.02f;
    std::memcpy(player_graph.xmm3.bytes, &delta, 4);
    auto mixed = player_graph;
    graph_eval(player_graph, a.env(kScopeNone, kProgNone, 0, 0, 3002), a.counters);
    graph_eval_all(mixed, b.env(kScopeNone, kProgNone, 0, 0, 3002), b.counters, b.cenv(), b.cc);
    CHECK(std::memcmp(&player_graph, &mixed, sizeof mixed) == 0);
    // While players are disabled, a creature borrowing the graph cannot own the
    // dormant player binding. Returning it to the player must recover the original bytes.
    for (auto* world : {&a, &b}) CHECK(world->rates.set(normal, nullptr, 0, &any) && !any);
    const uint32_t npc = 6000;
    std::memcpy(storage + 0x100 + a.L.server_actor, &npc, 4);
    graph_bind(player_graph, a.L, a.env(kAuthority, kProgGraph, 999, 4, 3003));
    graph_bind_all(player_graph, b.L, b.env(kAuthority, kProgGraph, 999, 4, 3003), b.cenv());
    CHECK(b.rates.set(d, p, 1, &any));
    std::memcpy(mixed.xmm3.bytes, &delta, 4);
    graph_eval_all(mixed, b.env(kScopeNone, kProgNone, 0, 0, 3004), b.counters, b.cenv(), b.cc);
    CHECK(std::memcmp(mixed.xmm3.bytes, &delta, 4) == 0);
    CHECK(b.rates.set(normal, nullptr, 0, &any));
    std::memcpy(storage + 0x100 + a.L.server_actor, &actor, 4);
    graph_bind(player_graph, a.L, a.env(kAuthority, kProgGraph, 999, 4, 3005));
    graph_bind_all(player_graph, b.L, b.env(kAuthority, kProgGraph, 999, 4, 3005), b.cenv());
    CHECK(a.rates.set(d, p, 1, &any) && b.rates.set(d, p, 1, &any));
    std::memcpy(player_graph.xmm3.bytes, &delta, 4);
    graph_eval(player_graph, a.env(kScopeNone, kProgNone, 0, 0, 3006), a.counters);
    graph_eval_all(mixed, b.env(kScopeNone, kProgNone, 0, 0, 3006), b.counters, b.cenv(), b.cc);
    CHECK(std::memcmp(&player_graph, &mixed, sizeof mixed) == 0);
    // with no creature rows at all, seq_clock_all is seq_clock (and creature ids keep the game's timing)
    auto c_p = std::make_unique<World>();
    World& c = *c_p;
    CHECK(c.rates.set(d, nullptr, 0, &any));
    SeqFrame f(5000, seq_of(1), 5, kPrimary, 0xAA);
    seq_clock_all(f.r, c.L, c.env(kAuthority, kProgSim), c.counters, c.cenv(), c.cc);
    CHECK(f.elapsed == 33'333'333);
    // players' rates never reach creatures, creatures' never reach players
    auto e_p = std::make_unique<World>();
    World& e = *e_p;
    ledger_set(5000, 7);
    CHECK(e.rates.set(d, nullptr, 0, &any));
    e.rows({row(5001, 1, 0.5f, {1})});
    SeqFrame cr(5000, seq_of(1), 5, kPrimary, 0xAA);  // a creature with a "melee item" and no row
    seq_clock_all(cr.r, e.L, e.env(kAuthority, kProgSim), e.counters, e.cenv(), e.cc);
    CHECK(cr.elapsed == 33'333'333);
    SeqFrame reaction(5000, seq_of(1), 5, kHitReaction, 0);
    seq_clock_all(reaction.r, e.L, e.env(kAuthority, kProgSim), e.counters, e.cenv(), e.cc);
    CHECK(e.cc.kept == 0);  // unrelated reactions do not appear in the rated-body count
}

// ---- presentation: the host reads only live authority records ----
static void presentation() {
    // A joined client has no rated server table. A repeated attack key is insufficient.
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    SeqFrame joined(5000, seq_of(1), 80);
    seq_clock_all(joined.r, w.L, w.env(kPresentation, kProgSim, 10), w.counters, w.cenv(), w.cc);
    CHECK(joined.elapsed == 33'333'333 && !w.presentation.used());

    // a host: the authority's records of this process first (scaled once in each world, never twice)
    auto h_p = std::make_unique<World>();
    World& h = *h_p;
    ledger_set(5000, 7);
    h.rows({row(5000, 7, 2.0f, {1})});
    cs::CEnv hc = h.cenv();
    SeqFrame sa(5000, seq_of(1), 80), sp(5000, seq_of(1), 80);
    seq_clock_all(sa.r, h.L, h.env(kAuthority, kProgSim, 200), h.counters, hc, h.cc);
    seq_clock_all(sp.r, h.L, h.env(kPresentation, kProgSim, 900, 4), h.counters, hc, h.cc);
    CHECK(sa.elapsed == 66'666'666 && sp.elapsed == 66'666'666 && h.cc.authority == 1 && h.cc.presentation == 1);
    for (uint16_t type : {20, 25, 23, 26, 65535, 60000}) {
        SeqFrame interrupted(5000, seq_of(1), 80, type);
        seq_clock_all(interrupted.r, h.L, h.env(kPresentation, kProgSim, 901), h.counters, hc, h.cc);
        CHECK(interrupted.elapsed == 33'333'333 && h.presentation.recent(5000, 901) == 1.0f);
    }
    for (auto scope : {kPrediction, kPresentation}) {
        SeqFrame off(5000, seq_of(1), 80);
        seq_clock_all(off.r, h.L, h.env(scope, kProgSim, 902), h.counters, h.cenv(scope == kPrediction), h.cc);
        CHECK(off.elapsed == 33'333'333);
    }
    // The host cannot replay a previous instance or resume an interrupted one.
    SeqFrame sb(5000, seq_of(1), 81);
    seq_clock_all(sb.r, h.L, h.env(kAuthority, kProgSim, 201), h.counters, hc, h.cc);
    SeqFrame late(5000, seq_of(1), 80);
    seq_clock_all(late.r, h.L, h.env(kPresentation, kProgSim, 903), h.counters, hc, h.cc);
    CHECK(late.elapsed == 33'333'333);
    SeqFrame reaction(5000, seq_of(1), 81, kHitReaction);
    seq_clock_all(reaction.r, h.L, h.env(kAuthority, kProgSim, 202), h.counters, hc, h.cc);
    cs::Instance observed;
    CHECK(!cs::live_attack(hc, 5000, seq_of(1), 81, &observed));
    ledger_set(5000, 8);
    h.rows({row(5000, 8, 2.0f, {1})});
    SeqFrame replacement(5000, seq_of(1), 82);
    seq_clock_all(replacement.r, h.L, h.env(kAuthority, kProgSim, 202), h.counters, hc, h.cc);
    CHECK(!cs::live_attack(hc, 5000, seq_of(1), 80, &observed));
    h.rows({});
    CHECK(!cs::live_attack(hc, 5000, seq_of(1), 80, &observed));
}

// ---- graphs: bound at the creature's record; instance pointers reused across creatures and players ----
static void graphs() {
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    ledger_set(5000, 7);
    uint8_t frame[0x200] = {};
    uint8_t inst[0x600] = {}, other[0x600] = {};
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame) + 0x100;
    auto bind = [&](uint8_t scope, uint32_t actor, uint8_t* i, uint32_t step, uint32_t now) {
        std::memcpy(reinterpret_cast<uint8_t*>(rbp) + (scope == kPresentation ? 0x14 : -0x7C), &actor, 4);
        KilnRegisters r{};
        r.rax = reinterpret_cast<uintptr_t>(i);
        r.rbp = rbp;
        graph_bind_all(r, w.L, w.env(scope, kProgGraph, step, 4, now), w.cenv());
    };
    auto eval = [&](uint8_t* i, float dt, uint32_t now, uint8_t pass = 0) {
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(i);
        r.r8 = pass;
        std::memcpy(r.xmm3.bytes, &dt, 4);
        graph_eval_all(r, w.env(kScopeNone, kProgNone, 0, 0, now), w.counters, w.cenv(), w.cc);
        float out;
        std::memcpy(&out, r.xmm3.bytes, 4);
        return out;
    };
    w.rows({row(5000, 7, 2.0f, {1})});
    // the clock saw the creature's attack: its graph binds and evaluates at 2x (no player rate is set at all)
    {
        SeqFrame f(5000, seq_of(1), 10);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 50), w.counters, w.cenv(), w.cc);
    }
    bind(kAuthority, 5000, inst, 50, 1000);
    CHECK(eval(inst, 0.02f, 1005) == 0.04f && w.counters.graph == 0 && w.cc.graph == 1);
    CHECK(eval(inst, 0.02f, 1005, 1) == 0.02f);  // a later pass
    CHECK(eval(inst, 0.3f, 1005) == 0.3f);       // a stall
    CHECK(eval(other, 0.02f, 1005) == 0.02f);
    // The body can be retired or the attack interrupted after bind, before the worker evaluates it.
    ledger_set(5000, 8);
    CHECK(eval(inst, 0.02f, 1006) == 0.02f);
    ledger_set(5000, 7);
    // With no active creature table the player-only binder used to leave a stale creature rate behind.
    w.rows({});
    bind(kAuthority, 3, inst, 50, 1007);
    w.rows({row(5000, 7, 2.0f, {1})});
    CHECK(eval(inst, 0.02f, 1008) == 0.02f);
    // Republishing identical values cannot breathe life back into a retired record.
    bind(kAuthority, 5000, inst, 50, 1010);
    CHECK(eval(inst, 0.02f, 1011) == 0.02f);
    SeqFrame again(5000, seq_of(1), 10);
    seq_clock_all(again.r, w.L, w.env(kAuthority, kProgSim, 50), w.counters, w.cenv(), w.cc);
    // No sequence step this frame means no evidence the actor is still attacking.
    bind(kAuthority, 5000, inst, 51, 1030);
    CHECK(eval(inst, 0.02f, 1031) == 0.02f);
    bind(kAuthority, 5000, inst, 53, 1060);
    CHECK(eval(inst, 0.02f, 1061) == 0.02f);
    // pointer reuse: the creature's instance goes to a player (no player rate): cleared at the player's binding
    bind(kAuthority, 5000, inst, 50, 2000);
    CHECK(eval(inst, 0.02f, 2001) == 0.04f);
    bind(kAuthority, 3, inst, 51, 2002);
    CHECK(eval(inst, 0.02f, 2003) == 0.02f);
    // ... and a player's scaled instance goes to a creature without a record: cleared too
    bool any = false;
    const float d[3] = {2.5f, 1.0f, 1.0f};
    CHECK(w.rates.set(d, nullptr, 0, &any));
    w.records.put(kAuthority, 3, 2.5f, 60);
    bind(kAuthority, 3, other, 60, 3000);
    CHECK(eval(other, 0.02f, 3001) == 0.02f * 2.5f && w.counters.graph == 1);
    bind(kAuthority, 6000, other, 60, 3002);
    CHECK(eval(other, 0.02f, 3003) == 0.02f);
    // Presentation reads a live host record. Dropping it also invalidates the queued job.
    w.rows({row(5000, 7, 3.0f, {1})});
    SeqFrame live(5000, seq_of(1), 10);
    seq_clock_all(live.r, w.L, w.env(kAuthority, kProgSim, 70), w.counters, w.cenv(), w.cc);
    SeqFrame visible(5000, seq_of(1), 10);
    seq_clock_all(visible.r, w.L, w.env(kPresentation, kProgSim, 70), w.counters, w.cenv(), w.cc);
    CHECK(visible.elapsed == 99'999'999);
    bind(kPresentation, 5000, inst, 70, 4000);
    CHECK(eval(inst, 0.02f, 4001) == 0.02f * 3.0f);
    w.authority.clear();
    w.rows({row(5000, 7, 2.0f, {1})});
    CHECK(eval(inst, 0.02f, 4009) == 0.02f);
    bind(kPresentation, 5000, inst, 71, 4010);
    CHECK(eval(inst, 0.02f, 4011) == 0.02f);
    // prediction: a creature's graph is never bound at a rate
    w.authority.put(5000, cs::Records::Cache{seq_of(1), 7, 0, 10, 2.0f, true}, 80);
    bind(kPrediction, 5000, inst, 80, 5000);
    CHECK(eval(inst, 0.02f, 5001) == 0.02f);
    // a creature's interrupted attack: the hit reaction records 1 and the next binding clears the graph
    {
        SeqFrame f(5000, seq_of(1), 30);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 90), w.counters, w.cenv(), w.cc);
    }
    bind(kAuthority, 5000, inst, 90, 6000);
    CHECK(eval(inst, 0.02f, 6001) == 0.04f);
    {
        SeqFrame f(5000, seq_of(5), 31, kHitReaction);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 91), w.counters, w.cenv(), w.cc);
    }
    CHECK(eval(inst, 0.02f, 6029) == 0.02f);
    bind(kAuthority, 5000, inst, 91, 6030);
    CHECK(eval(inst, 0.02f, 6031) == 0.02f);
    // Creature graphs must not spend the players' binding budget, even after a burst of short-lived instances.
    SeqFrame burst(5000, seq_of(1), 32);
    seq_clock_all(burst.r, w.L, w.env(kAuthority, kProgSim, 92), w.counters, w.cenv(), w.cc);
    for (uintptr_t p = 1; p <= Bindings::kSlots + 1; ++p) {
        auto* graph = reinterpret_cast<uint8_t*>(p << 8);
        bind(kAuthority, 5000, graph, 92, 6100);
        CHECK(eval(graph, 0.02f, 6101) == 0.04f);
    }
    auto* player = reinterpret_cast<uint8_t*>(0x400000);
    w.records.put(kAuthority, 3, 2.5f, 92);
    bind(kAuthority, 3, player, 92, 6102);
    CHECK(eval(player, 0.02f, 6103) == 0.02f * 2.5f);
    for (uintptr_t p = 1; p < Bindings::kSlots - 1; ++p)
        CHECK(w.bindings.put(0x400000 + (p << 8), 2.5f, 6103));
    // A replacement body starts the identical attack before its first client clock.
    // A *new* bind must not approve the previous body's presentation record.
    SeqFrame shown(5000, seq_of(1), 32);
    seq_clock_all(shown.r, w.L, w.env(kPresentation, kProgSim, 92), w.counters, w.cenv(), w.cc);
    CHECK(shown.elapsed == 66'666'666);
    ledger_set(5000, 8);
    w.rows({row(5000, 8, 2.0f, {1})});
    SeqFrame replacement(5000, seq_of(1), 32);
    seq_clock_all(replacement.r, w.L, w.env(kAuthority, kProgSim, 93), w.counters, w.cenv(), w.cc);
    bind(kPresentation, 5000, inst, 92, 6104);
    CHECK(eval(inst, 0.02f, 6105) == 0.02f);
    // No clock for this step means no proof of an attack, even on the same body.
    bind(kAuthority, 5000, inst, 94, 6137);
    CHECK(eval(inst, 0.02f, 6138) == 0.02f);
    // Reusing every expired player pointer on creatures while players are off
    // must not refresh the 10 s player-slot lease and starve the next player.
    const float normal[3] = {1, 1, 1};
    CHECK(w.rates.set(normal, nullptr, 0, &any) && !any);
    bind(kAuthority, 6000, other, 94, 17000);
    for (uintptr_t p = 0; p < Bindings::kSlots - 1; ++p)
        bind(kAuthority, 6000, reinterpret_cast<uint8_t*>(0x400000 + (p << 8)), 94, 17000);
    CHECK(w.rates.set(d, nullptr, 0, &any));
    auto* next = reinterpret_cast<uint8_t*>(0x800000);
    w.records.put(kAuthority, 3, 2.5f, 94);
    bind(kAuthority, 3, next, 94, 17001);
    CHECK(eval(next, 0.02f, 17002) == 0.02f * 2.5f);
    // every creature row cleared and no player rate: graph_bind_all / graph_eval_all are the players' bodies again
    w.rows({});
    const float ones[3] = {1, 1, 1};
    CHECK(w.rates.set(ones, nullptr, 0, &any) && !any);
    bind(kAuthority, 5000, inst, 94, 18000);
    CHECK(eval(inst, 0.02f, 18001) == 0.02f);
}

// ---- a replay of the clock against the game's event selection ----
// The game picks a sub-sequence event in a step when start < span end && start + duration >= span start, over the
// step's span [t, t + elapsed) of the sequence's own time. Scaled steps are contiguous, so every event inside the played
// time is picked at least once, and in the steps (not the times) the oracle names: this is the sweep for crossed hit
// windows (the event selection; contact sampling between frames is a different matter, see the doc).
static void replay() {
    std::mt19937 rng(1234);
    const float rates[] = {0.1f, 0.5f, 0.75f, 1.0f, 1.5f, 2.0f, 3.7f, 10.0f, 37.0f, 250.0f};
    for (float rate : rates) {
        auto w_p = std::make_unique<World>();
        World& w = *w_p;
        ledger_set(5000, 7);
        w.rows({row(5000, 7, rate, {1})});
        const int64_t length = 2'500'000'000;  // a 2.5 s attack
        int64_t t = 0;
        std::vector<std::pair<int64_t, int64_t>> spans;
        uint32_t at = 100;
        uint64_t steps = 0;
        int64_t oracle = 0;
        while (t < length && steps < 100000) {
            SeqFrame f(5000, seq_of(1), 42);
            const int64_t dt = 8'000'000 + static_cast<int64_t>(rng() % 30'000'000);  // 8..38 ms frames
            f.elapsed = dt;
            const uint64_t before = w.cc.authority.load();
            seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, at++), w.counters, w.cenv(), w.cc);
            // the one-step oracle: each call scales its own step exactly once
            const int64_t want = static_cast<int64_t>(std::round(static_cast<double>(dt) * rate));
            CHECK(f.elapsed == want);
            CHECK(w.cc.authority == before + (want != dt ? 1u : 0u));
            // The same attack drives a first graph pass in both worlds. The extra pass is untouched.
            SeqFrame replica(5000, seq_of(1), 42);
            replica.elapsed = dt;
            const auto pres = w.cc.presentation.load();
            seq_clock_all(replica.r, w.L, w.env(kPresentation, kProgSim, at - 1), w.counters, w.cenv(), w.cc);
            CHECK(replica.elapsed == want && w.cc.presentation == pres + (want != dt));
            for (uint8_t scope : {kAuthority, kPresentation}) {
                uint8_t frame[0x200] = {};
                const uint32_t actor = 5000;
                KilnRegisters graph{};
                graph.rbp = reinterpret_cast<uintptr_t>(frame + 0x100);
                std::memcpy(frame + 0x100 + (scope == kPresentation ? w.L.client_actor : w.L.server_actor), &actor, 4);
                graph.rax = graph.rcx = 0x8000 + scope * 0x100;
                graph_bind_all(graph, w.L, w.env(scope, kProgGraph, at - 1), w.cenv());
                const float seconds = static_cast<float>(dt * 1e-9);
                const auto count = w.cc.graph.load();
                std::memcpy(graph.xmm3.bytes, &seconds, 4);
                for (unsigned pass = 0; pass < 2; ++pass) {
                    graph.r8 = pass;
                    graph_eval_all(graph, w.env(kScopeNone, kProgNone), w.counters, w.cenv(), w.cc);
                    float got;
                    std::memcpy(&got, graph.xmm3.bytes, 4);
                    CHECK(got == seconds * rate && w.counters.graph == 0 && w.cc.graph == count + (rate != 1.0f));
                }
            }
            oracle += want;
            spans.emplace_back(t, t + f.elapsed);
            t += f.elapsed;
            ++steps;
        }
        CHECK(t == oracle);
        // contiguous spans
        for (size_t i = 1; i < spans.size(); ++i) CHECK(spans[i].first == spans[i - 1].second);
        // every window (boundary-crossing ones included, zero-length instants included) inside the played time is picked
        for (int k = 0; k < 400; ++k) {
            const int64_t start = static_cast<int64_t>(rng() % static_cast<uint64_t>(length - 1));
            const int64_t dur = k % 4 == 0 ? 0 : static_cast<int64_t>(rng() % 200'000'000);
            int picks = 0;
            for (const auto& [a, b] : spans)
                if (start < b && start + dur >= a) ++picks;
            CHECK(picks >= 1);
        }
    }
    // an interrupted attack mid-window: the hit reaction's own time runs at 1 from the next step; the attack's time
    // played so far is the scaled sum, nothing replayed or skipped
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    ledger_set(5000, 7);
    w.rows({row(5000, 7, 2.0f, {1})});
    int64_t attack = 0, hit = 0;
    for (uint32_t i = 0; i < 10; ++i) {
        SeqFrame f(5000, seq_of(1), 77);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 300 + i), w.counters, w.cenv(), w.cc);
        attack += f.elapsed;
    }
    for (uint32_t i = 0; i < 10; ++i) {
        SeqFrame f(5000, seq_of(6), 78, kHitReaction);
        seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, 310 + i), w.counters, w.cenv(), w.cc);
        hit += f.elapsed;
    }
    CHECK(attack == 10 * 66'666'666 && hit == 10 * 33'333'333);
}

// ---- records: capacity, sweep, the authority's list ----
static void records() {
    cs::Records r;
    cs::Records::Cache c;
    c.valid = true, c.rate = 2.0f, c.sequence = 9, c.trigger = 4;
    CHECK(!r.put(0, c, 1));
    // a rate of 1 for a creature without a slot claims none
    cs::Records::Cache one;
    CHECK(r.put(5000, one, 1) && r.used() == 0);
    // fill: every slot of a probe window taken by other ids, then no room (the caller counts it)
    uint32_t ok = 0, full = 0;
    for (uint32_t e = 100000; e < 100000 + cs::Records::kSlots + 64; ++e) (r.put(e, c, 1) ? ok : full)++;
    CHECK(ok <= cs::Records::kSlots && full >= 64);
    // the sweep frees the idle ones (no put through more than max_idle sweeps) and those the table no longer names
    const auto keep = [](uint32_t) { return false; };
    CHECK(r.sweep(2, keep) == 0);  // put since the last sweep: idle 0
    CHECK(r.sweep(2, keep) == 0 && r.sweep(2, keep) == 0);  // idle 1, 2
    CHECK(r.sweep(2, keep) == ok && r.used() == 0);         // idle 3: freed
    r.put(5000, c, 200), r.put(5001, c, 200), r.put(5002, c, 150);
    CHECK(r.sweep(0, [](uint32_t e) { return e == 5001; }) == 1 && r.used() == 2);
    r.put(5000, c, 201);  // 5002 had no step since
    CHECK(r.sweep(0, keep) == 1 && r.used() == 1);
    cs::Instance list[4];
    CHECK(r.instances(list, 4, [](const cs::Instance&) { return true; }) == 1 && list[0].entity == 5000 && list[0].rate == 2.0f &&
          list[0].sequence == 9 && list[0].trigger == 4);
    // a record at 1 is not an instance
    one.valid = true, one.sequence = 9;
    r.put(5000, one, 202);
    CHECK(r.instances(list, 4, [](const cs::Instance&) { return true; }) == 0);
    r.clear();
    CHECK(r.used() == 0);
}

// ---- threads: the hooks against the writers (TSan) ----
static void threads() {
    auto w_p = std::make_unique<World>();
    World& w = *w_p;
    for (uint32_t e : kEntities) ledger_set(e, 1);
    std::atomic<bool> stop{false};
    std::atomic<uint64_t> bad{0};
    // writers: the authority table replaced over and over (the tick thread)
    std::thread writer([&] {
        for (int i = 0; i < 2000; ++i) {
            const float rate = i % 2 ? 2.0f : 4.0f;
            std::vector<cs::RowInput> in;
            for (uint32_t e : kEntities) in.push_back(row(e, 1, rate, {1, 2}));
            w.table.replace(in.data(), static_cast<uint32_t>(in.size()));
        }
        stop = true;
    });
    // the hooks: each worker its own creatures (one entity per program slice), authority and presentation
    std::vector<std::thread> workers;
    for (int k = 0; k < 4; ++k)
        workers.emplace_back([&, k] {
            uint32_t at = 1;
            while (!stop.load()) {
                for (int j = 0; j < 2; ++j) {
                    const uint32_t e = kEntities[k * 2 + j];
                    SeqFrame f(e, seq_of(1), 5);
                    seq_clock_all(f.r, w.L, w.env(kAuthority, kProgSim, at), w.counters, w.cenv(), w.cc);
                    if (f.elapsed != 33'333'333 && f.elapsed != 66'666'666 && f.elapsed != 133'333'332) bad++;
                    SeqFrame p(e, seq_of(1), 5);
                    seq_clock_all(p.r, w.L, w.env(kPresentation, kProgSim, at), w.counters, w.cenv(), w.cc);
                    if (p.elapsed != 33'333'333 && p.elapsed != 66'666'666 && p.elapsed != 133'333'332) bad++;
                    const auto graph = static_cast<uintptr_t>(e) << 4;
                    w.creature_bindings.put(graph, {e, kAuthority, at, 2 * at, at}, 1000);
                    if (const float g = w.authority.recent(e, at); g != 1.0f && g != 2.0f && g != 4.0f) bad++;
                }
                ++at;
            }
        });
    // a host's client world reading the authority's records
    std::thread reader([&] {
        while (!stop.load()) {
            cs::Instance in;
            for (uint32_t e : kEntities) {
                if (w.authority.instance(e, &in) && (in.entity != e || (in.rate != 2.0f && in.rate != 4.0f))) bad++;
                const auto b = w.creature_bindings.get(static_cast<uintptr_t>(e) << 4, 1001);
                if (b.actor && (b.actor != e || b.version != b.step * 2 || b.step != b.table)) bad++;
            }
        }
    });
    writer.join();
    for (auto& t : workers) t.join();
    reader.join();
    CHECK(bad == 0);
}

int main() {
    attack_index();
    table();
    authority();
    bodies();
    transitions();
    players_identical();
    presentation();
    graphs();
    replay();
    records();
    threads();
    if (g_fail) {
        std::printf("creature speed: %d check(s) failed\n", g_fail);
        return 1;
    }
    std::printf("creature speed: all checks passed\n");
    return 0;
}
