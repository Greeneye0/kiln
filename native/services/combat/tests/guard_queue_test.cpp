// SPDX-License-Identifier: MIT
// kiln.combat blocks and parries (since Kiln 1.0): the HitEvent and ParryEvent queue walks of the shared guard
// program (engine.cpp walk_blocked_queue, walk_parry_queue; cut out by run.sh into
// revive_queue_under_test.h) over a fake events-in queue, and the events made of what they copy (guard_events.h).
#include <atomic>
#include <cstddef>
#include <mutex>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <new>
#include <vector>

#include "../combat_internal.h"
#include "../guard_events.h"
#include "services/kiln_world.h"
#include "../../world/kiln_world_slots_internal.h"

namespace kc {
Engine E;
}
#include "revive_queue_under_test.h"

static int g_fail = 0;
static size_t g_allocs = 0;  // every operator new of this test
void* operator new(size_t n) {
    ++g_allocs;
    if (void* p = std::malloc(n ? n : 1)) return p;
    throw std::bad_alloc();
}
void operator delete(void* p) noexcept { std::free(p); }
void operator delete(void* p, size_t) noexcept { std::free(p); }
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
            ++g_fail;                                               \
        }                                                           \
    } while (0)

namespace {

// Exercise the worker callbacks, the Pre drain and the server-world reset over the real walks.
using namespace kc;
std::atomic<uint32_t> g_interest{0};
KilnWorldApi api{};
const KilnWorldApi* g_world_api = &api;
KilnOwner g_owner = 9;
uintptr_t server = 0;
uintptr_t world() { return server; }
void KILN_CALL guard_each(KilnProgramCtx*, uint64_t*, KilnEntity, void*);
std::mutex g_mu;
std::vector<BlockedHit> g_blocked;
std::vector<Parry> g_parried;
unsigned warnings = 0;
template<class... T> void count_warning(T...) { ++warnings; }
#define LOGW count_warning
#define LOGI(...) ((void)0)
#include "guard_registration.h"
#include "guard_callbacks.h"
#undef LOGI
#undef LOGW

constexpr uint32_t kBlocked = 0x1, kBroken = 0x4;

struct FakeQueue {
    uint32_t count = 0;
    uint16_t first = 0;
    uint16_t pad = 0;
    uint8_t* blocks = nullptr;
};

// every supported build's HitEvent (sigdb/types: 248 bytes, so one record fills a 256-byte block)
kc::BlockedLayout game_layout() {
    kc::BlockedLayout l;
    l.rec = 248, l.flags = 152, l.root_target = 160, l.target = 148, l.root_source = 144, l.source = 164, l.stamina = 192;
    l.impact = 212, l.material_a = 100, l.material_b = 104, l.weapon = 216, l.attack = 223, l.position = 108;
    l.blocked = kBlocked, l.broken = kBroken;
    return l;
}

void set_engine(int shift) {
    using kc::E;
    E.evq_count = offsetof(FakeQueue, count);
    E.evq_first = offsetof(FakeQueue, first);
    E.evq_blocks = offsetof(FakeQueue, blocks);
    E.evq_next = 0;
    E.evq_shift = shift;
    E.blocked = game_layout();
    E.parry = {24, 8, 12, 16};
}

struct Hit {
    uint32_t flags, root_target, target, attacker, source, impact;
    int32_t stamina;
};
template <class T>
void put(std::vector<uint8_t>& r, int64_t at, T v) {
    std::memcpy(r.data() + at, &v, sizeof v);
}
std::vector<uint8_t> record(const Hit& h) {
    const kc::BlockedLayout l = game_layout();
    std::vector<uint8_t> r(l.rec, 0);
    put(r, l.flags, h.flags), put(r, l.root_target, h.root_target), put(r, l.target, h.target);
    put(r, l.root_source, h.attacker), put(r, l.source, h.source), put(r, l.impact, h.impact);
    put(r, l.stamina, h.stamina);
    put(r, l.material_a, 0xA1A1A1A1u), put(r, l.material_b, 0xB2B2B2B2u), put(r, l.weapon, 0x12345678u);
    r[l.attack] = 1;
    const float at[3] = {10.5f, 20.25f, -30.75f};
    std::memcpy(r.data() + l.position, at, sizeof at);
    return r;
}

// Lays the records into blocks of 1 << shift bytes, chained in order.
std::vector<uint8_t> fill(FakeQueue* q, int shift, const std::vector<std::vector<uint8_t>>& records) {
    const size_t block = size_t{1} << shift;
    std::vector<uint8_t> mem(block * (records.size() + 1), 0xCD);
    q->blocks = mem.data();
    q->count = static_cast<uint32_t>(records.size());
    q->first = records.empty() ? 0 : 1;
    size_t k = 0, off = 0;
    for (const auto& r : records) {
        if (off + r.size() > block - 8) {
            const uint16_t next = static_cast<uint16_t>(k + 2);
            std::memcpy(mem.data() + k * block, &next, 2);
            ++k, off = 0;
        }
        std::memcpy(mem.data() + k * block + 8 + off, r.data(), r.size());
        off += r.size();
    }
    const uint16_t none = 0;
    std::memcpy(mem.data() + k * block, &none, 2);
    return mem;
}

const uint8_t* raw(const FakeQueue& q) { return reinterpret_cast<const uint8_t*>(&q); }

}  // namespace

int main() {
    kc::BlockedHit out[64];
    uint32_t n = 0;

    // only the blocked records come out, however many others the step had: one block of a hundred hits, room for four
    for (int shift : {8, 10}) {
        set_engine(shift);
        std::vector<std::vector<uint8_t>> r;
        for (uint32_t i = 0; i < 99; ++i) r.push_back(record({0x8, 5000 + i, 5000 + i, 7, 9, 1000 + i, 0}));
        r.push_back(record({kBlocked, 3, 3, 6000, 6001, 77, -25}));
        FakeQueue q;
        auto mem = fill(&q, shift, r);
        CHECK(kc::walk_blocked_queue(raw(q), out, 4, &n) && n == 1);
        CHECK(out[0].target == 3 && out[0].part == 3 && out[0].attacker == 6000 && out[0].source == 6001 && out[0].impact == 77);
        CHECK(out[0].stamina == 25 && !out[0].broken && out[0].flags == kBlocked && out[0].attack == 1);
        CHECK(out[0].material_a == 0xA1A1A1A1u && out[0].material_b == 0xB2B2B2B2u && out[0].weapon == 0x12345678u);
        CHECK(out[0].position[0] == 10.5f && out[0].position[1] == 20.25f && out[0].position[2] == -30.75f);
    }

    // a broken guard is the same hit; the levels of one hit are one, whichever of them carries the bit; another target of
    // the same impact and another impact on the same target are hits of their own; impact 0 never folds two hits into one
    {
        set_engine(8);
        FakeQueue q;
        auto mem = fill(&q, 8, {record({kBlocked, 200, 201, 5, 5, 40, -10}), record({kBlocked | kBroken, 200, 200, 5, 5, 40, -10}),
                                record({kBlocked, 300, 300, 5, 5, 40, -11}), record({kBlocked, 200, 200, 5, 5, 41, -12}),
                                record({kBlocked, 400, 400, 5, 5, 0, -13}), record({kBlocked, 400, 400, 5, 5, 0, -14})});
        CHECK(kc::walk_blocked_queue(raw(q), out, 64, &n) && n == 5);
        CHECK(out[0].target == 200 && out[0].part == 201 && out[0].broken && (out[0].flags & kBroken) && out[0].stamina == 10);
        CHECK(out[1].target == 300 && !out[1].broken && out[2].impact == 41 && !out[2].broken && out[3].stamina == 13 && out[4].stamina == 14);
        CHECK(kc::walk_blocked_queue(raw(q), out, 2, &n) && n == 2);  // no more room: the walk still succeeds
    }
    // The output fills on a weak spot. Its parent's broken bit still belongs to that last hit,
    // even if a different hit between the two levels did not fit.
    {
        set_engine(8);
        FakeQueue q;
        auto mem = fill(&q, 8, {record({kBlocked, 3, 4, 5, 5, 40, -10}), record({kBlocked, 6, 6, 5, 5, 40, -11}),
                                record({kBlocked | kBroken, 3, 3, 5, 5, 40, -10})});
        CHECK(kc::walk_blocked_queue(raw(q), out, 1, &n) && n == 1);
        CHECK(out[0].part == 4 && out[0].broken && (out[0].flags & kBroken));
    }
    // no root target: the entity the hit landed on; nobody behind the hit stays nobody
    {
        set_engine(8);
        FakeQueue q;
        auto mem = fill(&q, 8, {record({kBlocked, 0, 8, 0, 0, 50, 0})});
        CHECK(kc::walk_blocked_queue(raw(q), out, 64, &n) && n == 1 && out[0].target == 8 && out[0].attacker == 0 && out[0].stamina == 0);
    }
    // no layout, no WasBlocked bit, a null queue, an empty one, a chain that ends early
    {
        FakeQueue q;
        auto mem = fill(&q, 8, {record({kBlocked, 3, 3, 1, 1, 1, 0}), record({kBlocked, 3, 3, 1, 1, 2, 0})});
        set_engine(8);
        kc::E.blocked.rec = -1;
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n) && n == 0);
        set_engine(8);
        kc::E.blocked.blocked = 0;
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n) && n == 0);
        set_engine(8);
        CHECK(!kc::walk_blocked_queue(nullptr, out, 64, &n));
        std::memset(mem.data(), 0, 2);
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n));
        FakeQueue none;
        CHECK(kc::walk_blocked_queue(raw(none), out, 64, &n) && n == 0);
    }

    // The last page may point back to the first in a pool. Only follow as many links as count needs.
    // A repeated page *inside* that range would deliver a hit twice (even a cycle after a valid prefix).
    {
        set_engine(8);
        FakeQueue q;
        auto mem = fill(&q, 8, {record({kBlocked, 1, 1, 3, 3, 0, -1}), record({kBlocked, 2, 2, 3, 3, 0, -2}),
                                record({kBlocked, 3, 3, 4, 4, 0, -3})});
        put(mem, 512, uint16_t{2});
        CHECK(kc::walk_blocked_queue(raw(q), out, 64, &n) && n == 3);
        q.count = 4;
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n));
        q.count = 2;
        put(mem, 0, uint16_t{1});
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n));
        q.count = 100001;
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n));
        q.count = 1;
        q.blocks = nullptr;
        CHECK(!kc::walk_blocked_queue(raw(q), out, 64, &n));
    }

    // parries: every record, ids and the drain as the game wrote them
    {
        set_engine(8);
        std::vector<std::vector<uint8_t>> r;
        for (uint32_t i = 0; i < 12; ++i) {
            std::vector<uint8_t> p(24, 0xEE);
            put(p, 8, 7000 + i), put(p, 12, 1 + i), put(p, 16, static_cast<int32_t>(30 + i));
            r.push_back(p);
        }
        FakeQueue q;
        auto mem = fill(&q, 8, r);
        kc::Parry parries[16];
        CHECK(kc::walk_parry_queue(raw(q), parries, 16, &n) && n == 12);
        CHECK(parries[0].attacker == 7000 && parries[0].blocker == 1 && parries[0].stamina == 30);
        CHECK(parries[11].attacker == 7011 && parries[11].blocker == 12 && parries[11].stamina == 41);
        kc::E.parry.rec = -1;
        CHECK(!kc::walk_parry_queue(raw(q), parries, 16, &n) && n == 0);
    }

    // the most crowded step: more blocks and parries than one step takes (256 and 128, combat.cpp). No more than that come
    // out, and neither the walks nor the events made of them allocate, however many hits there are
    {
        set_engine(8);
        std::vector<std::vector<uint8_t>> hits, drains;
        for (uint32_t i = 0; i < 400; ++i) hits.push_back(record({i % 2 ? kBlocked : 0x8u, 5000 + i, 5000 + i, 7, 9, 1000 + i, -1}));
        for (uint32_t i = 0; i < 300; ++i) hits.push_back(record({kBlocked, 6000 + i, 6000 + i, 7, 9, 2000 + i, -1}));
        for (uint32_t i = 0; i < 300; ++i) drains.emplace_back(24, uint8_t{1});
        FakeQueue hq, pq;
        auto hmem = fill(&hq, 8, hits), pmem = fill(&pq, 8, drains);
        static kc::BlockedHit blocks[256 + 1];
        static kc::Parry parries[128 + 1];
        blocks[256].target = parries[128].blocker = 0xEEEEEEEEu;
        uint32_t made = 0, blocked = 0, parried = 0;
        const size_t before = g_allocs;
        const bool ok = kc::walk_blocked_queue(raw(hq), blocks, 256, &blocked) && kc::walk_parry_queue(raw(pq), parries, 128, &parried);
        for (uint32_t i = 0; i < blocked; ++i) made += kc::guard::blocked(KilnCombatEvent{}, blocks[i], 0xCB000000u).attacker == 7;
        const size_t after = g_allocs;
        CHECK(ok && blocked == 256 && made == 256 && parried == 128);
        CHECK(blocks[256].target == 0xEEEEEEEEu && parries[128].blocker == 0xEEEEEEEEu);
        CHECK(before > 0 && after == before);
    }

    // Real registration, status and worker over a fake world table. A missing type or layout
    // leaves the other reader, while a refusal or fault disables both. No raw name-order slots.
    static int hit_slot = -1, parry_slot = -1;
    static unsigned calls = 0, asks = 0, state = KILN_PROGRAM_ACTIVE;
    static bool full = false;
    api.register_program = [](KilnOwner owner, const KilnProgramDesc* d, KilnHandle* out) -> KilnResult {
        ++calls;
        CHECK(owner == g_owner && d->each == &guard_each);
        CHECK(d->flags == (KILN_PROGRAM_SYSTEM | KILN_PROGRAM_HOST_ONLY | KILN_INTERNAL_PROGRAM_WORLD_SLOTS_33X));
        if (full) return KILN_ERR_UNAVAILABLE;
        hit_slot = parry_slot = -1;
        for (uint32_t i = 0; i < d->events_in.count; ++i) {
            const auto name = d->events_in.items[i];
            if (name.len == 8 && !std::memcmp(name.ptr, "HitEvent", 8)) hit_slot = int(d->events_in.count - i);
            else if (name.len == 10 && !std::memcmp(name.ptr, "ParryEvent", 10)) parry_slot = int(d->events_in.count - i);
            else CHECK(false);
        }
        *out = 7;
        return KILN_OK;
    };
    api.program_slot = [](KilnHandle h, int32_t kind, KilnStr name) {
        ++asks;
        CHECK(h == 7 && kind == KILN_SLOT_EVENT_IN);
        return name.len == 8 ? hit_slot : parry_slot;
    };
    api.program_info = [](KilnHandle h, KilnWorldProgramInfo* info) -> KilnResult {
        CHECK(h == 7 && info->size == sizeof *info);
        info->state = state;
        return KILN_OK;
    };
    auto status = [](bool blocks, bool parries) {
        KilnCombatStatus s{};
        guard_reader_status(&s);
        CHECK(s.blocks == blocks && s.parries == parries);
    };
    g_blocks_ok = g_parries_ok = true;
    status(true, true);
    server = 1;
    status(false, false);
    register_blocks_and_parries(false, false);
    CHECK(!calls);
    status(false, false);
    register_blocks_and_parries(false, true);
    status(false, true);
    g_parries_ok = false;
    register_blocks_and_parries(true, true);
    status(true, false);
    g_parries_ok = true;
    full = true;
    register_blocks_and_parries(true, true);
    status(false, false);
    full = false;
    calls = 0;
    register_blocks_and_parries(true, true);
    CHECK(calls == 1 && hit_slot == 2 && parry_slot == 1);
    for (auto off : {KILN_PROGRAM_REFUSED, KILN_PROGRAM_SKIPPED, KILN_PROGRAM_FAULTED}) {
        state = off;
        status(false, false);
    }
    state = KILN_PROGRAM_ACTIVE;
    status(true, true);
    warnings = asks = 0;

    // No interest: no iterator read. Exactly full (plus a second level of one hit): no warning.
    // Drop a distinct event: say so once per kind. A second Pre and a new world see no repeats.
    {
        set_engine(8);
        const size_t before = g_allocs;
        guard_each(nullptr, nullptr, 0, nullptr);
        CHECK(!asks && g_allocs == before);
        std::vector<std::vector<uint8_t>> hits, drains(129, std::vector<uint8_t>(24, 1));
        for (uint32_t i = 1; i <= 256; ++i) hits.push_back(record({kBlocked, i, i, 7, 9, i, -1}));
        hits.push_back(record({kBlocked | kBroken, 256, 256, 7, 9, 256, -1}));
        hits.push_back(record({0x8, 257, 257, 7, 9, 257, -1}));
        hits.push_back(record({kBlocked, 258, 258, 7, 9, 258, -1}));
        FakeQueue hq, pq;
        auto hmem = fill(&hq, 8, hits), pmem = fill(&pq, 8, drains);
        uint64_t iter[] = {0, reinterpret_cast<uintptr_t>(&pq), reinterpret_cast<uintptr_t>(&hq)};
        --hq.count, --pq.count;
        g_interest = KILN_COMBAT_MASK(KILN_COMBAT_BLOCKED);
        guard_each(nullptr, iter, 0, nullptr);
        CHECK(asks == 1 && g_blocked.size() == 256 && g_parried.empty());
        g_interest = KILN_COMBAT_MASK(KILN_COMBAT_PARRIED);
        guard_each(nullptr, iter, 0, nullptr);
        CHECK(asks == 2);
        CHECK(warnings == 0 && g_blocked.size() == 256 && g_parried.size() == 128);
        CHECK(g_blocked.back().broken);
        auto drain = [] {
            std::vector<BlockedHit> blocked;
            std::vector<Parry> parried;
#include "guard_swap.h"
            return blocked.size() + parried.size();
        };
        CHECK(drain() == 384 && drain() == 0);
        ++hq.count, ++pq.count;
        g_interest = KILN_COMBAT_MASK(KILN_COMBAT_BLOCKED) | KILN_COMBAT_MASK(KILN_COMBAT_PARRIED);
        for (int i = 0; i < 2; ++i) {
            std::swap(hit_slot, parry_slot);
            std::swap(iter[1], iter[2]);
            guard_each(nullptr, iter, 0, nullptr);
            CHECK(warnings == 2 && g_blocked.size() == 256 && g_parried.size() == 128);
#include "guard_reset.h"
            CHECK(drain() == 0);
        }
        g_blocked.resize(4095);
        g_parried.resize(4095);
        guard_each(nullptr, iter, 0, nullptr);
        CHECK(g_blocked.size() == 4096 && g_parried.size() == 4096 && warnings == 2);
    }

    // the events
    {
        KilnCombatEvent blank{};
        blank.size = sizeof blank;
        blank.kind = KILN_COMBAT_BLOCKED;
        kc::BlockedHit h{};
        h.target = 3, h.part = 3, h.attacker = 6000, h.source = 6001, h.flags = kBlocked | kBroken, h.impact = 0x01000005u;
        h.material_a = 11, h.material_b = 12, h.weapon = 0x12345678u, h.stamina = 25, h.attack = 1, h.broken = true;
        h.position[0] = 1.5f, h.position[1] = 2.5f, h.position[2] = 3.5f;
        KilnCombatEvent e = kc::guard::blocked(blank, h, 0xCB000000u);
        CHECK(e.kind == KILN_COMBAT_BLOCKED && e.target == 3 && e.is_player == 1 && e.attacker == 6000 && e.source == 6001);
        CHECK(e.cause == 1 && e.stamina == 25 && e.amount == 0 && e.origin == KILN_ORIGIN_GAME);
        CHECK(e.weapon_category_id == 0x12345678u && e.weapon_category == 0x78 && e.material_a == 11 && e.material_b == 12);
        CHECK(e.position.x == 1.5 && e.position.z == 3.5);
        h.impact = 0xCB000001u, h.target = 5000, h.broken = false;
        e = kc::guard::blocked(blank, h, 0xCB000000u);
        CHECK(e.origin == KILN_ORIGIN_KILN && e.is_player == 0 && e.cause == 0);
        blank.kind = KILN_COMBAT_PARRIED;
        e = kc::guard::parried(blank, {6000, 3, 40});
        CHECK(e.kind == KILN_COMBAT_PARRIED && e.target == 3 && e.attacker == 6000 && e.stamina == 40 && e.is_player == 1);
    }

    if (g_fail) return std::fprintf(stderr, "guard-queue-test: %d failure(s)\n", g_fail), 1;
    std::puts("guard-queue-test: ok");
    return 0;
}
