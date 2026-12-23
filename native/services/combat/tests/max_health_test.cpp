// SPDX-License-Identifier: MIT
// kiln.combat max health (since 0.2.0-dev.32.11), host test (no game, no Wine): where the game keeps the modifier of a
// maximum (the attribute resource's <root>_Max_Base + <root>_Max_Adder, the max formula that adds them), the per-entity
// book of raises (owners, the highest "at least", Kiln's own share of the Adder slot) and the plan each Pre carries out:
// raise to at least, never lower, follow the natural maximum, give back the share on release, put the current value back
// at its share after the game's enemy scaling re-based it, and forget an entity that is not the one raised.
// With KILN_ATTR_RESOURCE (the raw keen::AttributeContainerResource, run.sh / max_health_test.sh extract it with tools/kfc)
// the slots are also resolved from the real resource. Evidence: docs/re/combat.md "Maximum health".
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

#include "../attr_table.h"
#include "../max_health_core.h"
#include "../../world/ecs_epochs.h"
#include "services/kiln_combat.h"

static int g_fail = 0, g_pass = 0;
#define CHECK(cond, ...)                                                \
    do {                                                                \
        if (!(cond)) {                                                  \
            ++g_fail;                                                   \
            std::printf("FAIL %s:%d: %s: ", __FILE__, __LINE__, #cond); \
            std::printf(__VA_ARGS__);                                   \
            std::printf("\n");                                          \
        } else {                                                        \
            ++g_pass;                                                   \
        }                                                               \
    } while (0)

// ---------------------------------------------------------------- ABI (append-only) ----------------------------------
static_assert(offsetof(KilnCombatApi, attribute_add_by) == 152);  // the last member before this lane
static_assert(offsetof(KilnCombatApi, max_health_raise) == 160 && offsetof(KilnCombatApi, max_health_release) == 168 &&
              offsetof(KilnCombatApi, max_health_get) == 176 && sizeof(KilnCombatApi) == 248);
static_assert(offsetof(KilnMaxHealth, size) == 0 && offsetof(KilnMaxHealth, refusal) == 4 && offsetof(KilnMaxHealth, current) == 8 &&
              offsetof(KilnMaxHealth, max) == 12 && offsetof(KilnMaxHealth, natural) == 16 && offsetof(KilnMaxHealth, bonus) == 20 &&
              offsetof(KilnMaxHealth, target) == 24 && offsetof(KilnMaxHealth, own_target) == 28 && sizeof(KilnMaxHealth) == 32);
static_assert(KILN_MAX_HEALTH_REFUSAL_NONE == 0 && KILN_MAX_HEALTH_REFUSAL_NO_HEALTH == 1 && KILN_MAX_HEALTH_REFUSAL_PLAYER == 2 &&
              KILN_MAX_HEALTH_REFUSAL_VALUE == 3 && KILN_MAX_HEALTH_REFUSAL_UNAVAILABLE == 4 && KILN_MAX_HEALTH_REFUSAL_FULL == 5 &&
              KILN_MAX_HEALTH_REFUSAL_NO_WORLD == 6 && KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY == 7);
static_assert(KILN_MAX_HEALTH_TARGET_MAX == 1000000000 && kc::maxhp::kMaxTarget == KILN_MAX_HEALTH_TARGET_MAX);

namespace {
using kc::attr::Layout;
uint32_t cmd(uint32_t op, uint32_t arg) { return op << 16 | (arg & 0xFFFF); }

// The Health group as server 27054986's resource has it (docs/re/combat.md "Maximum health").
kc::attr::Pair health_pair(std::vector<uint32_t> max_formula, bool with_adder = true, bool with_base = true) {
    kc::attr::Pair p;
    p.kind = 1;
    p.root = "Health";
    p.attrs = {{"Health", 0x8EB84995},
               {"Health_Min", 0x80ABBEB8},
               {with_base ? "Health_Max_Base" : "Health_Base", 0x59185EF5},
               {with_adder ? "Health_Max_Adder" : "Health_Adder", 0x8BC688F7},
               {"Health_RechargeTimeout", 0x95DA4F21},
               {"Health_RechargeRampup", 0x4C1DAA74},
               {"Health_Recharge", 0xDEE8D7AC},
               {"Health_Max", 0xDC8358BE}};
    p.root_id = p.cur_id = 0x8EB84995;
    p.min_slot = 1, p.min_id = 0x80ABBEB8;
    p.max_slot = 7, p.max_id = 0xDC8358BE;
    p.max_formula = std::move(max_formula);
    return p;
}
const Layout L;
// [LoadRef 0, Load 1, Load 7, Load 2, Load 3, Add, ScaleToNewMax]
const std::vector<uint32_t> kGameMax = {cmd(3, 0), cmd(2, 1), cmd(2, 7), cmd(2, 2), cmd(2, 3), cmd(6, 0xFFFF), cmd(13, 0xFFFF)};

void slots() {
    std::string why;
    kc::attr::MaxBonus mb;
    CHECK(kc::attr::resolve_max_bonus(health_pair(kGameMax), L, &mb, &why), "the game's Health max: %s", why.c_str());
    CHECK(mb.base_slot == 2 && mb.adder_slot == 3 && mb.base_id == 0x59185EF5 && mb.adder_id == 0x8BC688F7 && mb.keeps_share,
          "base %d adder %d keeps share %d", mb.base_slot, mb.adder_slot, mb.keeps_share);
    // the plain sum (no rescale of the current value) and the other order
    CHECK(kc::attr::resolve_max_bonus(health_pair({cmd(2, 2), cmd(2, 3), cmd(6, 0xFFFF)}), L, &mb, &why) && !mb.keeps_share, "%s", why.c_str());
    CHECK(kc::attr::resolve_max_bonus(health_pair({cmd(2, 3), cmd(2, 2), cmd(6, 0xFFFF)}), L, &mb, &why) && mb.adder_slot == 3, "%s", why.c_str());
    // anything else turns max health off, with a reason
    struct Bad {
        const char* what;
        kc::attr::Pair p;
    };
    const Bad bad[] = {
        {"no _Max_Adder", health_pair(kGameMax, false)},
        {"no _Max_Base", health_pair(kGameMax, true, false)},
        {"no formula", health_pair({})},
        {"a multiplied adder", health_pair({cmd(2, 2), cmd(2, 3), cmd(8, 0xFFFF)})},
        {"the adder scaled after the add", health_pair({cmd(2, 2), cmd(2, 3), cmd(6, 0xFFFF), cmd(2, 4), cmd(8, 0xFFFF)})},
        {"another slot added", health_pair({cmd(2, 2), cmd(2, 4), cmd(6, 0xFFFF)})},
        {"the adder clamped", health_pair({cmd(2, 2), cmd(2, 3), cmd(6, 0xFFFF), cmd(2, 1), cmd(2, 4), cmd(12, 0xFFFF)})},
        {"a rescale of another value", health_pair({cmd(3, 4), cmd(2, 1), cmd(2, 7), cmd(2, 2), cmd(2, 3), cmd(6, 0xFFFF), cmd(13, 0xFFFF)})},
    };
    for (const Bad& b : bad) {
        why.clear();
        CHECK(!kc::attr::resolve_max_bonus(b.p, L, &mb, &why) && !why.empty(), "%s must be refused", b.what);
    }
    Layout unknown_ops;
    unknown_ops.max_ops_known = false;
    CHECK(!kc::attr::resolve_max_bonus(health_pair(kGameMax), unknown_ops, &mb, &why), "AttributeOps without Add/LoadRef/ScaleToNewMax");
}

// The real resource: the same slots, and resolve_pair keeps the max formula.
void real(const std::vector<uint8_t>& bytes) {
    std::vector<kc::attr::Group> groups;
    std::string why;
    CHECK(kc::attr::parse_container(bytes.data(), bytes.size(), L, &groups, &why), "%s", why.c_str());
    kc::attr::Pair p;
    CHECK(kc::attr::resolve_pair(groups, kc::attr::kKinds[0], L, &p, &why), "%s", why.c_str());
    CHECK(p.max_formula == kGameMax, "the real Health_Max formula (%zu commands)", p.max_formula.size());
    kc::attr::MaxBonus mb;
    CHECK(kc::attr::resolve_max_bonus(p, L, &mb, &why), "real: %s", why.c_str());
    CHECK(mb.adder_id == 0x8BC688F7 && mb.base_id == 0x59185EF5 && mb.keeps_share, "real ids 0x%08X 0x%08X", mb.adder_id, mb.base_id);
    std::printf("  real resource: Health_Max_Base 0x%08X (slot %d), Health_Max_Adder 0x%08X (slot %d), keeps share %d\n", mb.base_id,
                mb.base_slot, mb.adder_id, mb.adder_slot, mb.keeps_share);
    // every group's formulas are kept, one per slot
    for (const auto& g : groups) CHECK(g.formulas.size() == g.attrs.size() || g.formulas.empty(), "formulas per slot");
}

// ---------------------------------------------------------------- the book and the plan ------------------------------
using kc::maxhp::Book;
using kc::maxhp::Entry;
using kc::maxhp::Identity;
using kc::maxhp::IdentityNow;
using kc::maxhp::Match;
using kc::maxhp::Plan;
using kc::maxhp::Reading;
constexpr uint64_t A = 0xA, B = 0xB;                                 // two owners
constexpr uint64_t kSpawnStamp = 3ull << 60 | 14500000292ull;        // a SpawnTime stamp (place 3, bit 59 clear)
constexpr uint64_t kOtherSpawn = 3ull << 60 | 14600000000ull;
constexpr uint64_t kTrackerStamp = 3ull << 60 | 1ull << 59 | 42;     // a tracker serial (bit 59 set)

Identity Id(uint64_t stamp, bool has_gen = false, uint32_t gen = 0) {
    Identity i;
    i.stamp = stamp, i.has_gen = has_gen, i.gen = gen;
    return i;
}
Reading rd(int32_t cur, int32_t base, int32_t adder, Match m = Match::Same, bool scaled = true) {
    Reading r;
    r.current = cur, r.base = base, r.adder = adder, r.max = base + adder, r.match = m, r.rescaled_by_game = scaled;
    return r;
}
// what the service does after a plan: the slot write (the game's formula: max = base + adder, the current value keeps its
// share), then the book's commit
Reading write(const Reading& r, const Plan& p) {
    Reading n = r;
    n.adder += p.adder_delta;
    n.max = n.base + n.adder;
    if (r.max > 0) {
        n.current = static_cast<int32_t>(static_cast<int64_t>(r.current) * n.max / r.max);
        // server 27054986's ScaleToNewMax (0x3ec83..0x3ec95): a nonzero current whose share truncates to 0 stays at 1.
        if (n.current == 0 && r.current != 0) n.current = 1;
    }
    if (p.set_current) n.current = p.current;
    return n;
}

void plan() {
    Book book;
    uint32_t why = 0;
    // raise a Vukah (119) to at least 400: Kiln adds 281, full health stays full
    Entry* e = book.raise(10, A, 400, Id(kSpawnStamp), &why);
    CHECK(e && why == KILN_MAX_HEALTH_REFUSAL_NONE && e->target() == 400 && e->applied == 0, "a new raise");
    Reading r = rd(119, 119, 0);
    Plan p = kc::maxhp::plan(*e, r);
    CHECK(!p.gone && p.natural == 119 && p.bonus == 281 && p.adder_delta == 281 && !p.set_current, "119 -> 400: %d %d", p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(10, p, r);
    CHECK(r.max == 400 && r.current == 400 && e->applied == 281 && e->base_known && e->last_base == 119, "max %d current %d", r.max, r.current);
    // the next Pre with nothing changed: nothing to do
    p = kc::maxhp::plan(*e, r);
    CHECK(p.adder_delta == 0 && !p.set_current && p.bonus == 281, "steady");
    // a stronger creature (511 at level 12) is never lowered: bonus 0, no write
    Entry* s = book.raise(11, A, 400, Id(kOtherSpawn), &why);
    Reading rs = rd(511, 511, 0);
    p = kc::maxhp::plan(*s, rs);
    CHECK(p.bonus == 0 && p.adder_delta == 0 && p.natural == 511, "a stronger creature stays 511");
    book.commit(11, p, rs);
    CHECK(book.find(11) != nullptr, "the raise is held (its natural max may fall later)");
    // ... and when its natural max falls below the target (a player left: base 511 -> 345), Kiln raises it to 400
    rs = rd(345, 345, 0);
    p = kc::maxhp::plan(*s, rs);
    CHECK(p.bonus == 55 && p.adder_delta == 55, "natural fell to 345: +55 (%d)", p.bonus);
    // a second owner: the highest "at least" wins; the first one's release keeps the second's
    book.raise(10, B, 600, Id(kSpawnStamp), &why);
    p = kc::maxhp::plan(*e, r);
    CHECK(e->target() == 600 && p.bonus == 481 && p.adder_delta == 200, "two owners: 600 wins (%d, %d)", p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(10, p, r);
    CHECK(book.release(10, B) && !book.release(10, B), "a release ends the owner's raise once");
    p = kc::maxhp::plan(*e, r);
    CHECK(p.bonus == 281 && p.adder_delta == -200, "back to the other owner's 400");
    r = write(r, p);
    book.commit(10, p, r);
    // the game's own modifier on the same slot (a buff +60) adds on top of the natural max: Kiln's share shrinks
    r.adder += 60, r.max += 60;
    p = kc::maxhp::plan(*e, r);
    CHECK(p.natural == 179 && p.bonus == 221 && p.adder_delta == -60, "a buff's +60 counts as natural (%d, %d)", p.natural, p.bonus);
    r = write(r, p);
    book.commit(10, p, r);
    CHECK(r.max == 400, "still 400 with the buff");
    r.adder -= 60, r.max -= 60;  // the buff ends (its revert takes its own 60)
    p = kc::maxhp::plan(*e, r);
    CHECK(p.bonus == 281 && p.adder_delta == 60, "the buff's end: Kiln's share back to 281");
    r = write(r, p);
    book.commit(10, p, r);

    // the game's enemy scaling re-bases health (a second player: base 119 -> 176; current = trunc(176 * 400/400) = 176,
    // clamped to the new max 457): Kiln follows the natural max and puts the current value back at its share
    Reading g = r;
    g.base = 176, g.max = 176 + g.adder, g.current = 176;
    p = kc::maxhp::plan(*e, g);
    CHECK(p.natural == 176 && p.bonus == 224 && p.adder_delta == -57 && p.set_current && p.current == 400,
          "re-based: natural %d bonus %d current %d", p.natural, p.bonus, p.current);
    r = write(g, p);
    book.commit(10, p, r);
    CHECK(r.max == 400 && r.current == 400 && e->last_base == 176, "full again: %d/%d", r.current, r.max);
    // half health before the re-base: the game left 88 of base 176, Kiln puts it at half of 400
    g = r;
    g.base = 119, g.max = 119 + g.adder, g.current = 60;  // the player left: base 176 -> 119, current trunc(119*200/400) = 59.5 -> 59
    g.current = 59;
    p = kc::maxhp::plan(*e, g);
    CHECK(p.set_current && p.current == 198 && p.bonus == 281, "half health re-based: %d (share 59/119 of 400)", p.current);
    // a re-base without Kiln's share (applied 0), or on a creature the game does not scale, or a dead one: left alone
    Entry plain;
    plain.targets[A] = 100;
    plain.id = Id(kSpawnStamp);
    plain.base_known = true, plain.last_base = 119;
    p = kc::maxhp::plan(plain, rd(176, 176, 0));
    CHECK(!p.set_current && p.bonus == 0, "no share: the game's own re-base stands");
    Entry unscaled = *e;
    p = kc::maxhp::plan(unscaled, rd(100, 150, e->applied, Match::Same, false));
    CHECK(!p.set_current, "no DynamicEnemyScaling: no correction");
    p = kc::maxhp::plan(*e, rd(0, 176, e->applied));
    CHECK(!p.set_current, "dead: never revived");

    // identity (the rebuild case): another entity under the id, on positive evidence, is gone and never written; an
    // identity that cannot be checked now writes nothing and keeps everything (Sol review P1-1/P1-2)
    p = kc::maxhp::plan(*e, rd(119, 119, 0, Match::Other));
    CHECK(p.gone && p.adder_delta == 0 && !p.set_current, "another entity under the id: forgotten, no write");
    p = kc::maxhp::plan(*e, rd(119, 119, 0, Match::Unknown));
    CHECK(p.wait && !p.gone && p.adder_delta == 0 && !p.set_current, "identity not checkable: no write");
    // a slot that reads less than Kiln's share on the same entity is another (signed) modifier, never a rebuild: Kiln's
    // contribution stays counted (natural = max - applied), so the max stays at the target
    p = kc::maxhp::plan(*e, rd(119, 119, 0));
    CHECK(!p.gone && p.natural == 119 - e->applied && p.bonus == 400 - p.natural && p.adder_delta == p.bonus - e->applied,
          "Adder below Kiln's share: a signed modifier (natural %d, bonus %d)", p.natural, p.bonus);

    // release_owner ends every raise of an owner; the next plan gives the share back; an empty, zero entry is dropped
    CHECK(book.release_owner(A) == 2, "owner A held 2 raises");
    p = kc::maxhp::plan(*e, r);
    CHECK(p.bonus == 0 && p.adder_delta == -224, "released: Kiln's 224 go back (%d)", p.adder_delta);
    r = write(r, p);
    book.commit(10, p, r);
    CHECK(book.find(10) == nullptr && r.max == 176 && r.current == 176, "dropped after its share went back: %d/%d", r.current, r.max);

    // bounds: a target near the top of the s32 range never overflows the slot
    Entry big;
    big.targets[A] = kc::maxhp::kMaxTarget;
    big.id = Id(kSpawnStamp);
    p = kc::maxhp::plan(big, rd(100, 100, 2147483000 - 100));
    CHECK(p.bonus >= 0 && static_cast<int64_t>(2147483000 - 100) - big.applied + p.bonus <= INT32_MAX, "no overflow (%d)", p.bonus);
    // the book is bounded
    Book many;
    uint32_t f = 0;
    for (uint32_t i = 0; i < kc::maxhp::kMaxEntities; ++i) many.raise(2000 + i, A, 10, Id(0, true, i + 1), &f);
    CHECK(f == KILN_MAX_HEALTH_REFUSAL_NONE && many.size() == kc::maxhp::kMaxEntities, "4096 entities");
    CHECK(many.raise(99999, A, 10, Id(0, true, 1), &f) == nullptr && f == KILN_MAX_HEALTH_REFUSAL_FULL, "the 4097th is refused (full)");
    CHECK(many.raise(2000, B, 20, Id(0, true, 1), &f) != nullptr && f == KILN_MAX_HEALTH_REFUSAL_NONE, "a known entity takes another owner when full");
    many.clear();
    CHECK(many.size() == 0, "clear");
}

void health_floor() {
    Book book;
    uint32_t why = 0;
    Entry* e = book.raise(5000, A, 400, Id(kSpawnStamp), &why);
    Reading r = rd(119, 119, 0);
    Plan p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(5000, p, r);
    book.release(5000, A);
    // The game's ScaleToNewMax keeps a living creature at 1 when its share would truncate to 0; a dead one stays dead.
    r.current = 1;
    p = kc::maxhp::plan(*e, r);
    CHECK(write(r, p).current == 1, "release at 1/400 must keep the game's living-health floor");
    r.current = 0;
    CHECK(write(r, p).current == 0, "release must not revive a dead creature");
}

// Sol review P1-1: a negative modifier on the Adder slot is the game's (or another mod's), never a rebuild: Kiln's own
// contribution stays counted, and release removes exactly it (nothing stranded, nothing else removed).
void signed_modifier() {
    Book book;
    uint32_t why = 0;
    Entry* e = book.raise(6000, A, 400, Id(kSpawnStamp), &why);
    Reading r = rd(119, 119, 0);
    Plan p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(6000, p, r);
    CHECK(r.max == 400 && e->applied == 281, "raised 119 -> 400");
    r.adder -= 10, r.max -= 10;  // a -10 modifier (a debuff on Health_Max_Adder)
    p = kc::maxhp::plan(*e, r);
    CHECK(p.natural == 109 && p.bonus == 291 && p.adder_delta == 10, "-10: natural 109, Kiln 291 (%d, %d, %d)", p.natural, p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(6000, p, r);
    CHECK(r.max == 400 && e->applied == 291, "still 400 with the -10 (%d, Kiln %d)", r.max, e->applied);
    // the reviewer's repro: release now -> 109 (natural 119 - 10), nothing of Kiln's stranded
    Book b2 = book;
    Entry* e2 = b2.find(6000);
    Reading r2 = r;
    b2.release(6000, A);
    p = kc::maxhp::plan(*e2, r2);
    r2 = write(r2, p);
    CHECK(p.adder_delta == -291 && r2.max == 109 && r2.adder == -10, "release with the -10 on: max %d (109 expected), adder %d", r2.max, r2.adder);
    // -10 then +10: the modifier ends, Kiln's share goes back to 281; release -> 119
    r.adder += 10, r.max += 10;
    p = kc::maxhp::plan(*e, r);
    CHECK(p.natural == 119 && p.bonus == 281 && p.adder_delta == -10, "+10: back to Kiln 281 (%d, %d)", p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(6000, p, r);
    book.release(6000, A);
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    CHECK(p.adder_delta == -281 && r.max == 119 && r.adder == 0, "release after -10/+10: max %d adder %d", r.max, r.adder);
}

// A signed modifier may put the natural max below zero while Kiln keeps the raised max positive. Ending the last
// raise must still remove the whole contribution: target() == 0 means no owner, not a request to keep the max at zero.
void negative_natural_release() {
    for (bool owner_release : {false, true}) {
        Book book;
        uint32_t why = 0;
        Entry* e = book.raise(6001, A, 400, Id(kSpawnStamp), &why);
        Reading r = rd(119, 119, 0);
        Plan p = kc::maxhp::plan(*e, r);
        r = write(r, p);
        book.commit(6001, p, r);
        r.adder -= 200, r.max -= 200;  // another mod's -200; natural = 119 - 200 = -81
        p = kc::maxhp::plan(*e, r);
        CHECK(p.natural == -81 && p.bonus == 481 && p.adder_delta == 200, "negative natural is still raised to 400");
        r = write(r, p);
        book.commit(6001, p, r);
        if (owner_release) book.release_owner(A);
        else book.release(6001, A);
        p = kc::maxhp::plan(*e, r);
        CHECK(p.bonus == 0 && p.adder_delta == -481,
              "%s must remove all of Kiln's share: bonus %d delta %d", owner_release ? "release_owner" : "release", p.bonus, p.adder_delta);
        r.current = 0;  // a dead creature remains dead when the game's maximum returns below zero
        r = write(r, p);
        book.commit(6001, p, r);
        CHECK(r.max == -81 && r.adder == -200 && book.find(6001) == nullptr,
              "%s leaves the other modifier intact and forgets the raise: max %d adder %d entries %zu",
              owner_release ? "release_owner" : "release", r.max, r.adder, book.size());
    }
}

// Combat.SetMaxHealth (since 0.2.0-dev.33.28): "exactly", higher or lower than the natural max, for a creature of its own.
void exact_max() {
    // what the game's enemy_scaling does at a re-base: the new base, then trunc(new base x current / old max), and the
    // formula keeps the current value inside the max
    auto rebase = [](const Reading& r, int32_t base) {
        Reading g = r;
        g.base = base, g.max = base + r.adder;
        g.current = static_cast<int32_t>(std::min<int64_t>(static_cast<int64_t>(base) * r.current / r.max, g.max));
        return g;
    };
    Book book;
    uint32_t why = 0;
    Entry* e = book.raise(8000, A, 200, Id(kSpawnStamp), &why, true);  // a 400 creature at exactly 200
    Reading r = rd(400, 400, 0);
    Plan p = kc::maxhp::plan(*e, r);
    CHECK(p.natural == 400 && p.bonus == -200 && p.adder_delta == -200, "400 -> exactly 200: %d %d", p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(8000, p, r);
    CHECK(r.max == 200 && r.current == 200 && e->applied == -200 && e->target() == 200, "max %d current %d held %d", r.max, r.current, e->target());
    p = kc::maxhp::plan(*e, r);
    CHECK(p.adder_delta == 0 && !p.set_current, "steady");
    // the game re-bases it (a second player): full stays full at 200, though the game's own clamp hides the share
    Reading g = rebase(r, 600);
    p = kc::maxhp::plan(*e, g);
    CHECK(p.set_current && p.current == 200 && p.bonus == -400, "re-based while lowered: current %d bonus %d", p.current, p.bonus);
    r = write(g, p);
    book.commit(8000, p, r);
    CHECK(r.max == 200 && r.current == 200, "still 200 of 200: %d/%d", r.current, r.max);
    // half health stays half
    r.current = 100;
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(8000, p, r);
    g = rebase(r, 900);
    p = kc::maxhp::plan(*e, g);
    r = write(g, p);
    book.commit(8000, p, r);
    CHECK(r.max == 200 && r.current == 100, "half stays half: %d/%d", r.current, r.max);
    // another owner's "at least" above it wins, one below it changes nothing
    book.raise(8000, B, 150, Id(kSpawnStamp), &why);
    CHECK(e->target() == 200, "at least 150 under exactly 200: %d", e->target());
    book.raise(8000, B, 350, Id(kSpawnStamp), &why);
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(8000, p, r);
    CHECK(e->target() == 350 && r.max == 350 && r.current == 175, "at least 350 wins: %d/%d", r.current, r.max);
    CHECK(book.release(8000, B), "the other raise ends");
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(8000, p, r);
    CHECK(r.max == 200 && r.current == 100, "back to exactly 200: %d/%d", r.current, r.max);
    // the owner's later call replaces its earlier one, both ways
    book.raise(8000, A, 100, Id(kSpawnStamp), &why);
    CHECK(e->target() == 100 && e->exact.empty() && e->targets.size() == 1, "at least replaces exactly");
    book.raise(8000, A, 900, Id(kSpawnStamp), &why, true);
    p = kc::maxhp::plan(*e, r);
    CHECK(e->targets.empty() && p.bonus == 0 && p.adder_delta == 700, "exactly replaces at least, at the natural 900: %d %d", p.bonus, p.adder_delta);
    r = write(r, p);
    book.commit(8000, p, r);
    // higher than the natural max, and 1
    book.raise(8000, A, 2000, Id(kSpawnStamp), &why, true);
    p = kc::maxhp::plan(*e, r);
    CHECK(p.bonus == 1100, "exactly 2000 over 900: %d", p.bonus);
    r = write(r, p);
    book.commit(8000, p, r);
    book.raise(8000, A, 1, Id(kSpawnStamp), &why, true);
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(8000, p, r);
    CHECK(r.max == 1 && r.current == 1, "exactly 1 leaves it alive: %d/%d", r.current, r.max);
    // the owner going away gives the natural max back, then the entry is forgotten
    CHECK(book.release_owner(A) == 1, "one entity held");
    p = kc::maxhp::plan(*e, r);
    r = write(r, p);
    book.commit(8000, p, r);
    CHECK(r.max == 900 && r.adder == 0 && book.find(8000) == nullptr, "released: max %d adder %d", r.max, r.adder);
}

void identity() {
    using kc::maxhp::match;
    auto now = [](bool absent, bool gen_read, uint32_t gen, uint64_t stamp) {
        IdentityNow n;
        n.absent = absent, n.gen_read = gen_read, n.gen = gen, n.stamp = stamp;
        return n;
    };
    // kiln.world's generation: the same id with another generation is another entity (a reused id); no answer: Unknown
    const Identity g7 = Id(0, true, 7);
    CHECK(match(g7, now(false, true, 7, 0)) == Match::Same, "same generation");
    CHECK(match(g7, now(false, true, 8, 0)) == Match::Other, "a reused id: another generation");
    CHECK(match(g7, now(true, false, 0, 0)) == Match::Other, "absent");
    CHECK(match(g7, now(false, false, 0, kSpawnStamp)) == Match::Unknown, "kiln.world did not answer, no stamp raised: unknown");
    // generation and stamp raised: kiln.world not answering now falls back to the stamp (exact), never to "same" by default
    const Identity both = Id(kSpawnStamp, true, 7);
    CHECK(match(both, now(false, false, 0, kSpawnStamp)) == Match::Same, "no generation now: the same SpawnTime");
    CHECK(match(both, now(false, false, 0, kOtherSpawn)) == Match::Other, "no generation now: another SpawnTime");
    CHECK(match(both, now(false, false, 0, 0)) == Match::Other, "no generation now, no stamp now");
    CHECK(match(both, now(false, true, 8, kSpawnStamp)) == Match::Other, "the generation decides when read");
    // kiln.spawn's stamp only (no generation on this build): a stamp names one spawn; none now is not that spawn
    const Identity st = Id(kSpawnStamp);
    CHECK(match(st, now(false, false, 0, kSpawnStamp)) == Match::Same, "same SpawnTime");
    CHECK(match(st, now(false, false, 0, kOtherSpawn)) == Match::Other, "another SpawnTime");
    CHECK(match(st, now(false, false, 0, 0)) == Match::Other, "no stamp now: not the spawn raised (fail closed)");
    CHECK(match(Id(kTrackerStamp), now(false, false, 0, kTrackerStamp + 1)) == Match::Other, "two tracker records");
    // the reviewer's reused-id case: an entity without an identity is never raised, so a later one under its id never is
    Book b;
    uint32_t why = 0;
    CHECK(b.raise(7000, A, 400, Identity{}, &why) == nullptr && why == KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY && b.size() == 0,
          "no generation and no stamp: refused NO_IDENTITY, nothing kept");
    CHECK(match(Identity{}, now(false, false, 0, 0)) == Match::Other, "an unknown identity never matches");
}

void identity_open() {
    // creatureState's binder opens refs under kiln.combat's own owner at epoch 1 (gate_binder.cpp). The world's real
    // epoch book refuses epoch 0 thereafter: a stamp-less save-loaded creature must not be refused for that reason.
    kw::ecs::OwnerEpochs epochs;
    epochs.open(A, 1);
    int attempts = 0;
    IdentityNow n;
    auto rc = kc::maxhp::open_identity(A, 7000, &n,
        [&](KilnOwner owner, uint64_t epoch, uint32_t world, uint64_t session, KilnEntity entity, KilnObjectRef* ref) -> KilnResult {
            ++attempts;
            if (epochs.open(owner, epoch) != epoch) return KILN_ECS_ERR_STALE;
            if (world != KILN_WORLD_SERVER || session != 0 || entity != 7000 || ref->size != sizeof *ref) return KILN_ERR_INVALID_ARGUMENT;
            ref->generation = 7;
            return KILN_OK;
        });
    CHECK(rc == KILN_OK && n.gen_read && n.gen == 7 && attempts == 1,
          "a prior creatureState read must not strand generation reads at epoch 0: rc %d attempts %d", rc, attempts);
    Book book;
    uint32_t why = 0;
    CHECK(book.raise(7000, A, 400, Id(n.stamp, n.gen_read, n.gen), &why) && why == KILN_MAX_HEALTH_REFUSAL_NONE,
          "a generation-only creature is identifiable after the binder opened its epoch (refusal %u)", why);

    // A transient STALE followed by OK uses only the final generation, even if failed reads left ref data behind.
    attempts = 0;
    n = {};
    rc = kc::maxhp::open_identity(A, 7000, &n,
        [&](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef* ref) -> KilnResult {
            ref->generation = ++attempts < 3 ? 7 : 8;
            return attempts < 3 ? KILN_ECS_ERR_STALE : KILN_OK;
        });
    const auto m = kc::maxhp::match(Id(0, true, 7), n);
    const Plan p = kc::maxhp::plan(Entry{}, rd(119, 119, 0, m));
    CHECK(rc == KILN_OK && attempts == 3 && n.gen_read && n.gen == 8 && m == Match::Other && p.gone && p.adder_delta == 0,
          "retry sees a reused id's final generation and never writes the old raise");

    attempts = 0;
    n = {};
    rc = kc::maxhp::open_identity(A, 7000, &n,
        [&](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef* ref) -> KilnResult {
            ++attempts;
            ref->generation = 7;  // failed output must never become an identity
            return KILN_ECS_ERR_STALE;
        });
    CHECK(rc == KILN_ECS_ERR_STALE && attempts == 3 && !n.gen_read && !n.absent,
          "persistent STALE is bounded and supplies no generation");
    CHECK(kc::maxhp::plan(Entry{}, rd(119, 119, 0, kc::maxhp::match(Id(0, true, 7), n))).wait,
          "a raised generation-only creature waits without a write on persistent STALE");
    CHECK(book.raise(7001, A, 400, Id(n.stamp, n.gen_read, n.gen), &why) == nullptr && why == KILN_MAX_HEALTH_REFUSAL_NO_IDENTITY,
          "persistent STALE without a spawn stamp refuses a new raise");

    attempts = 0;
    n = {};
    rc = kc::maxhp::open_identity(A, 7000, &n,
        [&](KilnOwner, uint64_t, uint32_t, uint64_t, KilnEntity, KilnObjectRef*) -> KilnResult {
            ++attempts;
            return KILN_ERR_NOT_FOUND;
        });
    CHECK(rc == KILN_ERR_NOT_FOUND && attempts == 1 && n.absent && !n.gen_read, "NOT_FOUND ends the read without retry");
}

// Sol review P1-3: the entry checks, in order; a call from inside a game program's step is WRONG_THREAD before anything.
void enter_checks() {
    using kc::maxhp::EnterState;
    using kc::maxhp::enter;
    EnterState ok;
    ok.write = true, ok.owner = A, ok.entity = 5000;
    CHECK(enter(ok).rc == KILN_OK, "a raise on the tick thread");
    EnterState s = ok;
    s.in_program = true;
    CHECK(enter(s).rc == KILN_ERR_WRONG_THREAD && enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_NONE, "inside a program: WRONG_THREAD");
    s.mh_on = false, s.entity = 0;  // even with everything else wrong, in_program answers first
    CHECK(enter(s).rc == KILN_ERR_WRONG_THREAD, "in_program comes before availability and arguments");
    s = ok, s.on_tick = false;
    CHECK(enter(s).rc == KILN_ERR_WRONG_THREAD, "another thread");
    s = ok, s.identity_source = false;
    CHECK(enter(s).rc == KILN_ERR_UNAVAILABLE && enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_UNAVAILABLE, "no identity source: Unavailable");
    s = ok, s.mh_on = false;
    CHECK(enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_UNAVAILABLE, "no modifier slot: Unavailable");
    s = ok, s.attr_state = 0;
    CHECK(enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_NO_WORLD, "attributes not resolved yet: NoWorld");
    s = ok, s.player = true;
    CHECK(enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_PLAYER, "a player: refused for raise");
    s.write = false;
    CHECK(enter(s).rc == KILN_OK, "get reads a player");
    s = ok, s.owner = 0;
    CHECK(enter(s).refusal == KILN_MAX_HEALTH_REFUSAL_VALUE, "owner 0");
    // the capability probe get(0, 0): INVALID_ARGUMENT while on, UNAVAILABLE while off
    s = ok, s.write = false, s.owner = 0, s.entity = 0;
    CHECK(enter(s).rc == KILN_ERR_INVALID_ARGUMENT, "probe: on");
    s.mh_on = false;
    CHECK(enter(s).rc == KILN_ERR_UNAVAILABLE, "probe: off");
    s = ok, s.out_ok = false;
    CHECK(enter(s).rc == KILN_ERR_INVALID_ARGUMENT, "a bad out");
}
}  // namespace

int main() {
    slots();
    plan();
    identity();
    identity_open();
    health_floor();
    signed_modifier();
    negative_natural_release();
    exact_max();
    enter_checks();
    if (const char* path = std::getenv("KILN_ATTR_RESOURCE"); path && *path) {
        std::ifstream f(path, std::ios::binary);
        std::vector<uint8_t> bytes((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        if (bytes.empty()) {
            std::printf("FAIL: %s is empty or unreadable\n", path);
            ++g_fail;
        } else {
            real(bytes);
        }
    } else {
        std::printf("KILN_ATTR_RESOURCE not set: the real-resource checks are skipped\n");
    }
    std::printf("max_health_test: %d PASS, %d FAIL\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
