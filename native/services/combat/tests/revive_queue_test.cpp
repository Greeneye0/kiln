// kiln.combat revives (since 0.2.0-dev.33.23): the RevivedPlayerEvent queue walk of the kiln_combat_revives program
// (engine.cpp walk_revived_queue), over a fake events-in queue of the layout the game's programs read (docs/re/combat.md
// "Death"; the same walk as EntityDiedEvent's). The walker is cut out of engine.cpp by run.sh (revive_queue_under_test.h).
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <vector>

#include "../combat_internal.h"

namespace kc {
Engine E;
}
#include "revive_queue_under_test.h"

static int g_fail = 0;
#define CHECK(c)                                                    \
    do {                                                            \
        if (!(c)) {                                                 \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #c); \
            ++g_fail;                                               \
        }                                                           \
    } while (0)

namespace {

// A queue header as the engine lays it out: u32 count, u16 first block (1-based), the blocks pointer; blocks of
// 1 << shift bytes whose first u16 is the next block's index, records packed from + 8.
struct FakeQueue {
    uint32_t count = 0;
    uint16_t first = 0;
    uint16_t pad = 0;
    uint8_t* blocks = nullptr;
};

struct Layout {
    int64_t rec, target, source;
};

void set_engine(const Layout& l) {
    using kc::E;
    E.evq_count = offsetof(FakeQueue, count);
    E.evq_first = offsetof(FakeQueue, first);
    E.evq_blocks = offsetof(FakeQueue, blocks);
    E.evq_next = 0;
    E.evq_shift = 8;
    E.revived_rec = l.rec;
    E.revived_target = l.target;
    E.revived_source = l.source;
}

// Fills `n` records (target = 100 + i, source = 900 + i) into blocks visited in the order `order` (1-based indexes).
std::vector<uint8_t> fill(FakeQueue* q, const Layout& l, uint32_t n, const std::vector<uint16_t>& order) {
    const size_t block = 256;
    std::vector<uint8_t> mem(block * 4, 0xCD);
    q->blocks = mem.data();
    q->count = n;
    q->first = order.empty() ? 0 : order[0];
    size_t k = 0, off = 0;
    for (uint32_t i = 0; i < n; ++i) {
        if (off + l.rec > block - 8) ++k, off = 0;
        uint8_t* b = mem.data() + (order[k] - 1) * block;
        const uint32_t t = 100 + i, s = 900 + i;
        std::memcpy(b + 8 + off + l.target, &t, 4);
        std::memcpy(b + 8 + off + l.source, &s, 4);
        off += l.rec;
    }
    for (size_t j = 0; j < order.size(); ++j) {
        const uint16_t next = j + 1 < order.size() ? order[j + 1] : 0;
        std::memcpy(mem.data() + (order[j] - 1) * block, &next, 2);
    }
    return mem;
}

}  // namespace

int main() {
    const Layout game{8, 0, 4};  // every supported build: targetEntityId +0, sourceEntityId +4

    // records across two blocks visited out of order (31 records of 8 bytes fill a 256-byte block)
    {
        set_engine(game);
        FakeQueue q;
        auto mem = fill(&q, game, 40, {3, 1});
        kc::RevivePair out[64];
        uint32_t n = 0;
        CHECK(kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 64, &n) && n == 40);
        bool ok = true;
        for (uint32_t i = 0; i < n; ++i) ok = ok && out[i].target == 100 + i && out[i].source == 900 + i;
        CHECK(ok);
        // more records than room: the first `cap` are written, the walk still succeeds
        CHECK(kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 5, &n) && n == 5 && out[4].target == 104);
    }
    // a moved, bigger record (fields followed by reflection)
    {
        const Layout moved{16, 8, 12};
        set_engine(moved);
        FakeQueue q;
        auto mem = fill(&q, moved, 20, {2, 4});
        kc::RevivePair out[32];
        uint32_t n = 0;
        CHECK(kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 32, &n) && n == 20);
        CHECK(out[0].target == 100 && out[0].source == 900 && out[19].target == 119 && out[19].source == 919);
    }
    // an empty queue: true, nothing
    {
        set_engine(game);
        FakeQueue q;
        auto mem = fill(&q, game, 0, {1});
        kc::RevivePair out[4];
        uint32_t n = 7;
        CHECK(kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 4, &n) && n == 0);
    }
    // the chain ends before the count does: false (the caller drops the step's revives)
    {
        set_engine(game);
        FakeQueue q;
        auto mem = fill(&q, game, 40, {1, 2});
        std::memset(mem.data(), 0, 2);  // block 1's next = none
        kc::RevivePair out[64];
        uint32_t n = 0;
        CHECK(!kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 64, &n));
    }
    // no layout (the reflection refused it), a null queue, a record past its block, a field outside the record: nothing
    {
        FakeQueue q;
        auto mem = fill(&q, game, 3, {1});
        kc::RevivePair out[4];
        uint32_t n = 0;
        set_engine({-1, -1, -1});
        CHECK(!kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 4, &n) && n == 0);
        set_engine(game);
        CHECK(!kc::walk_revived_queue(nullptr, out, 4, &n) && n == 0);
        set_engine({256, 0, 4});
        CHECK(!kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 4, &n));
        set_engine({8, 0, 6});
        CHECK(!kc::walk_revived_queue(reinterpret_cast<const uint8_t*>(&q), out, 4, &n));
    }
    // the deaths walk is unchanged by the shared walker: deadEntityId +8 of 16-byte records
    {
        set_engine(game);
        kc::E.died_rec = 16, kc::E.died_entity = 8;
        FakeQueue q;
        const Layout died{16, 8, 0};  // deadEntityId +8 (the fixture's second id at +0 is not read)
        auto mem = fill(&q, died, 33, {2, 1, 4});  // 15 records of 16 bytes per block
        uint32_t out[64], n = 0;
        CHECK(kc::walk_died_queue(reinterpret_cast<const uint8_t*>(&q), out, 64, &n) && n == 33 && out[0] == 100 && out[32] == 132);
    }

    if (g_fail) return std::fprintf(stderr, "revive-queue-test: %d failure(s)\n", g_fail), 1;
    std::puts("revive-queue-test: ok");
    return 0;
}
