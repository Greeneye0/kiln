// SPDX-License-Identifier: MIT
// kiln.combat.speed (speed_core.h) on the host, over fakes: the rate table (defaults, players, clamping, refusals), Kiln's
// routes, the clock / graph / bow arithmetic, the four hook bodies over a register block (which runs scale, which are left
// alone), the graph bindings between a binding and a later evaluation, and a bow draw in progress keeping its durations.
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iterator>
#include <limits>
#include <string>
#include <thread>
#include <vector>

#include <atomic>
#include <chrono>

#include "../sampler_bind.h"
#include "../sampler_core.h"
#include "../speed_core.h"
#include "../weapon_class.h"
#include "../combo_core.h"
#include "../actionspeed_internal.h"  // kiln.internal.actionspeed v1: its layout asserts compile here too

using namespace kc::speed;

// keen::actor::ActionSequenceTrigger and keen::ranged_weapon::WeaponType as all 7 builds reflect them (26430625 ..
// 27093864, 26430253 .. 27094742). Since 0.2.0-dev.32.16 the DLL reads them by name at on_ready (action_speed.cpp); the
// host test pins the reflected numbers here.
enum : uint16_t {
    kPrimary = 1, kPrimaryTap = 2, kPrimaryHold = 3, kHeavy = 4, kSecondary = 5, kToolTrigger = 6, kSpecialAbility = 15,
    kExternalOverride = 24
};
constexpr uint8_t kWeaponBow = 0, kWeaponStaff = 1, kWeaponWand = 2;
constexpr int kRangedUnknown = -1;  // RangedTypes: never seen

static Routes reflected_routes() {
    Routes r;
    r.primary = kPrimary, r.primary_tap = kPrimaryTap, r.primary_hold = kPrimaryHold, r.heavy = kHeavy;
    r.tool = kToolTrigger, r.special_ability = kSpecialAbility, r.external_override = kExternalOverride, r.bow = kWeaponBow;
    r.staff = kWeaponStaff, r.wand = kWeaponWand;
    return r;
}
static const Routes kRoutes = reflected_routes();

// The names the DLL reads from the same enum, for kiln.log (trigger_names()).
static void reflected_trigger_names() {
    trigger_names() = {"Invalid", "Primary", "Primary_Tap", "Primary_Hold", "Heavy", "Secondary", "Tool", "Evade", "Block",
                       "Parry", "Jump", "Glider", "Interact", "InteractHold", "Dismantle", "SpecialAbility", "DropItem",
                       "Sneak", "Sit", "Climb", "HitReaction", "Respawn", "ExternalTrigger", "Parried",
                       "ExternalAbortAndOverride", "Death", "ParriedOverride"};
}

static int g_fail = 0;
#define CHECK(cond)                                                          \
    do {                                                                     \
        if (!(cond)) {                                                       \
            ++g_fail;                                                        \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond);      \
        }                                                                    \
    } while (0)

static const float kOnes[3] = {1, 1, 1};

static void rate_table() {
    RateTable t;
    bool any = true;
    CHECK(t.set(kOnes, nullptr, 0, &any) && !any && !t.scaling());
    CHECK(t.rate(5, KILN_ACTION_MELEE) == 1.0f);
    // defaults for every player, one player with its own set
    const float d[3] = {2.0f, 1.0f, 3.0f};
    KilnActionRate p[1] = {{7, {4.0f, 1.5f, 1.0f}}};
    CHECK(t.set(d, p, 1, &any) && any && t.scaling());
    CHECK(t.rate(5, KILN_ACTION_MELEE) == 2.0f && t.rate(5, KILN_ACTION_TOOL) == 3.0f && t.rate(5, KILN_ACTION_BOW) == 1.0f);
    CHECK(t.rate(7, KILN_ACTION_MELEE) == 4.0f && t.rate(7, KILN_ACTION_BOW) == 1.5f && t.rate(7, KILN_ACTION_TOOL) == 1.0f);
    // players only: 1..1023
    CHECK(t.rate(0, KILN_ACTION_MELEE) == 1.0f && t.rate(1024, KILN_ACTION_MELEE) == 1.0f && t.rate(5000, KILN_ACTION_MELEE) == 1.0f);
    CHECK(t.rate(5, -1) == 1.0f && t.rate(5, 3) == 1.0f);
    // clamped to [0.5, 10]
    const float wild[3] = {100.0f, 0.01f, 10.0f};
    CHECK(t.set(wild, nullptr, 0, &any) && t.rate(9, KILN_ACTION_MELEE) == 10.0f && t.rate(9, KILN_ACTION_BOW) == 0.5f);
    CHECK(t.rate(7, KILN_ACTION_MELEE) == 10.0f);  // player 7 left the table: the defaults again
    // refusals change nothing
    const float nan[3] = {std::numeric_limits<float>::quiet_NaN(), 1, 1};
    const float inf[3] = {1, std::numeric_limits<float>::infinity(), 1};
    CHECK(!t.set(nan, nullptr, 0, &any) && !t.set(inf, nullptr, 0, &any));
    KilnActionRate npc[1] = {{1024, {2, 2, 2}}};
    CHECK(!t.set(kOnes, npc, 1, &any));
    KilnActionRate twice[2] = {{3, {2, 2, 2}}, {3, {3, 3, 3}}};
    CHECK(!t.set(kOnes, twice, 2, &any));
    std::vector<KilnActionRate> many(RateTable::kSlots + 1);
    for (uint32_t i = 0; i < many.size(); ++i) many[i] = {i + 1, {2, 2, 2}};
    CHECK(!t.set(kOnes, many.data(), static_cast<uint32_t>(many.size()), &any));
    CHECK(t.rate(9, KILN_ACTION_MELEE) == 10.0f);  // still the last good table
    // a full table of 64 players, then back to nothing at all
    CHECK(t.set(kOnes, many.data(), RateTable::kSlots, &any) && any && t.players() == RateTable::kSlots);
    CHECK(t.rate(64, KILN_ACTION_TOOL) == 2.0f && t.rate(65, KILN_ACTION_TOOL) == 1.0f);
    CHECK(t.set(kOnes, nullptr, 0, &any) && !any && !t.scaling() && t.rate(64, KILN_ACTION_TOOL) == 1.0f);
}

// set_rates_n (since 0.2.0-dev.32.37): staffs and wands as kinds 3 and 4 of the same table, per player and as defaults;
// set_rates (3 kinds) leaves them at 1; refusals change nothing
static void rate_table_cast() {
    static_assert(KILN_ACTION_STAFF == 3 && KILN_ACTION_WAND == 4 && KILN_ACTION_KINDS_ALL == 5 && KILN_ACTION_KINDS == 3,
                  "kinds are append-only; KILN_ACTION_KINDS sizes shipped structs");
    static_assert(sizeof(KilnActionRate) == 16, "KilnActionRate shipped with three rates");
    RateTable t;
    bool any = true;
    const float d5[5] = {1.0f, 1.0f, 1.0f, 2.0f, 1.0f};
    CHECK(t.set_n(5, d5, nullptr, nullptr, 0, &any) && any && t.scaling());  // a staff default alone installs the links
    CHECK(t.rate(5, KILN_ACTION_STAFF) == 2.0f && t.rate(5, KILN_ACTION_WAND) == 1.0f && t.rate(5, KILN_ACTION_BOW) == 1.0f);
    // a player with values of its own, rows of 5
    const KilnEntity who[2] = {7, 9};
    const float rows[10] = {1, 1, 1, 3.0f, 4.0f, /* 9 */ 2.0f, 1, 1, 1, 0.25f};
    CHECK(t.set_n(5, d5, who, rows, 2, &any) && any);
    CHECK(t.rate(7, KILN_ACTION_STAFF) == 3.0f && t.rate(7, KILN_ACTION_WAND) == 4.0f && t.rate(7, KILN_ACTION_MELEE) == 1.0f);
    CHECK(t.rate(9, KILN_ACTION_MELEE) == 2.0f && t.rate(9, KILN_ACTION_WAND) == 0.5f);  // clamped to [0.5, 10]
    CHECK(t.rate(8, KILN_ACTION_STAFF) == 2.0f);  // the default
    // with the class layer, as every kind
    const KilnActionClassRate cls[] = {{7, 5, {}, 2.0f}};
    CHECK(t.set_classes(cls, 1, &any) && t.rate(7, KILN_ACTION_STAFF, 5) == 6.0f && t.rate(7, KILN_ACTION_WAND, 5) == 8.0f);
    CHECK(t.set_classes(nullptr, 0, &any));
    // 4 kinds: the wand past them is 1
    const float d4[4] = {1, 1, 1, 1.5f};
    CHECK(t.set_n(4, d4, nullptr, nullptr, 0, &any) && t.rate(7, KILN_ACTION_STAFF) == 1.5f && t.rate(7, KILN_ACTION_WAND) == 1.0f);
    // set_rates: the first three kinds only, staffs and wands back at 1, nothing scaling
    CHECK(t.set(kOnes, nullptr, 0, &any) && !any && !t.scaling() && t.rate(7, KILN_ACTION_STAFF) == 1.0f);
    // refusals: too few or too many kinds, NaN in a staff rate, a non-player, the same entity twice; the table stays
    CHECK(t.set_n(5, d5, nullptr, nullptr, 0, &any) && t.rate(1, KILN_ACTION_STAFF) == 2.0f);
    const float d6[6] = {1, 1, 1, 1, 1, 1};
    CHECK(!t.set_n(2, d5, nullptr, nullptr, 0, &any) && !t.set_n(6, d6, nullptr, nullptr, 0, &any));
    const float nan5[5] = {1, 1, 1, std::numeric_limits<float>::quiet_NaN(), 1};
    CHECK(!t.set_n(5, nan5, nullptr, nullptr, 0, &any));
    const KilnEntity npc[1] = {1024};
    CHECK(!t.set_n(5, d5, npc, rows, 1, &any));
    const KilnEntity twice[2] = {3, 3};
    CHECK(!t.set_n(5, d5, twice, rows, 2, &any));
    CHECK(!t.set_n(5, d5, who, nullptr, 2, &any));
    CHECK(t.rate(1, KILN_ACTION_STAFF) == 2.0f);  // still the last good table
    // the status rows only ever carry the first three (KilnActionSpeedStatus.defaults is 3 wide)
    CHECK(t.default_rate(KILN_ACTION_STAFF) == 2.0f);
}

static void routes() {
    // the game's ItemFlag bits (KilnItemInfo.item_flags; keen::ItemFlag on 26430625): HasPIDE 1, IsBlueprint 3,
    // IsTerraformer 7, UsesFuel 13, IsSalvageable 17
    constexpr uint32_t kPide = 1u << 1, kBlueprint = 1u << 3, kTerraformer = 1u << 7, kFuel = 1u << 13, kSalvage = 1u << 17;
    for (uint32_t flags : {0u, kPide, kPide | kTerraformer}) {
        CHECK(item_kind_of(kSlotMelee, flags) == KILN_ACTION_MELEE);
        CHECK(item_kind_of(kSlotTool, flags) == KILN_ACTION_TOOL);
        CHECK(item_kind_of(kSlotRange, flags) == KILN_ACTION_BOW && item_kind_of(kSlotMidRange, flags) == KILN_ACTION_BOW);
        CHECK(item_kind_of(0, flags) == kNone && item_kind_of(7 /* Spell */, flags) == kNone && item_kind_of(18 /* Shield */, flags) == kNone);
    }
    // pickaxes: slot BuildTool (Tool_T1_Pickaxe_Scrap_Grassland, category BuildTools, flags HasPIDE, IsTerraformer,
    // IsSalvageable): gear that digs
    CHECK(item_kind_of(3 /* BuildTool */, kPide | kTerraformer | kSalvage) == KILN_ACTION_TOOL);
    // the rest of that slot is no swing tool: the Construction Hammer and the blueprint shapes (no item entity), a
    // terraformer without an item entity (a rake, a brush), and the water containers (the Watering Can, the Portable Water
    // Pump: category BuildTools, an item entity for their fuel, UsesFuel; used through the fuel path, S 0xB8630)
    CHECK(item_kind_of(3, 0) == kNone && item_kind_of(3, kBlueprint) == kNone && item_kind_of(3, kTerraformer) == kNone);
    CHECK(item_kind_of(3, kPide | kFuel) == kNone && item_kind_of(3, kPide | kFuel | kSalvage) == kNone);
    CHECK(item_kind_of(3, kPide) == kNone);  // gear alone is not enough
    // melee: light (Primary, tap, hold) and heavy; not block, parry, evade, secondary
    for (uint16_t t : {kPrimary, kPrimaryTap, kPrimaryHold, kHeavy}) CHECK(classify(t, KILN_ACTION_MELEE, kRangedUnknown, kRoutes) == KILN_ACTION_MELEE);
    for (uint16_t t : {0, 5, 7, 8, 9, 10, 12, 20}) CHECK(classify(t, KILN_ACTION_MELEE, kRangedUnknown, kRoutes) == kNone);
    // tools: the attack triggers and the Tool trigger
    for (uint16_t t : {kPrimary, kHeavy, kToolTrigger}) CHECK(classify(t, KILN_ACTION_TOOL, kRangedUnknown, kRoutes) == KILN_ACTION_TOOL);
    CHECK(classify(8, KILN_ACTION_TOOL, kRangedUnknown, kRoutes) == kNone);
    // a tool's skill swing (SpecialAbility, 15: the axe's 0x1751FA18, the pickaxe's 0xFF31A3F7, both routed as tools by
    // Combat And Attack Tweaks); a weapon's special stays the game's, as there
    CHECK(classify(15, KILN_ACTION_TOOL, kRangedUnknown, kRoutes) == KILN_ACTION_TOOL);
    CHECK(classify(15, KILN_ACTION_MELEE, kRangedUnknown, kRoutes) == kNone && classify(15, KILN_ACTION_BOW, kWeaponBow, kRoutes) == kNone);
    // ranged: the kind of the actor's ranged weapon type: a bow (0) is Bow, and since 0.2.0-dev.32.37 a staff (1) is Staff
    // and a wand (2) Wand; unknown never
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponBow, kRoutes) == KILN_ACTION_BOW);
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponStaff, kRoutes) == KILN_ACTION_STAFF);
    CHECK(classify(kPrimaryHold, KILN_ACTION_BOW, kWeaponWand, kRoutes) == KILN_ACTION_WAND);
    CHECK(classify(kPrimary, KILN_ACTION_BOW, 3, kRoutes) == kNone);  // a WeaponType the build does not name
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kRangedUnknown, kRoutes) == kNone);
    CHECK(classify(kHeavy, KILN_ACTION_BOW, kWeaponStaff, kRoutes) == kNone && classify(8, KILN_ACTION_BOW, kWeaponWand, kRoutes) == kNone);
    // a melee weapon or a tool is never Staff or Wand, whatever ranged weapon the actor had last
    CHECK(classify(kPrimary, KILN_ACTION_MELEE, kWeaponStaff, kRoutes) == KILN_ACTION_MELEE && classify(kPrimary, KILN_ACTION_TOOL, kWeaponWand, kRoutes) == KILN_ACTION_TOOL);
    CHECK(ranged_kind(kWeaponBow, kRoutes) == KILN_ACTION_BOW && ranged_kind(kWeaponStaff, kRoutes) == KILN_ACTION_STAFF &&
          ranged_kind(kWeaponWand, kRoutes) == KILN_ACTION_WAND && ranged_kind(-1, kRoutes) == kNone && ranged_kind(7, kRoutes) == kNone);
    CHECK(classify(kHeavy, KILN_ACTION_BOW, kWeaponBow, kRoutes) == kNone && classify(kSecondary, KILN_ACTION_BOW, kWeaponBow, kRoutes) == kNone);
    // the shot: server_player_ranged_weapon starts it with ExternalAbortAndOverride (24) and the bow as the used item
    // (S 0xD9414 / C 0x2ED474, docs/re/actionspeed-audit.md); a staff's and a wand's the same way at their own kinds (since
    // 0.2.0-dev.32.37), an unknown type never, melee and tools never by it
    CHECK(classify(24, KILN_ACTION_BOW, kWeaponBow, kRoutes) == KILN_ACTION_BOW);
    CHECK(classify(24, KILN_ACTION_BOW, kWeaponStaff, kRoutes) == KILN_ACTION_STAFF && classify(24, KILN_ACTION_BOW, kWeaponWand, kRoutes) == KILN_ACTION_WAND);
    CHECK(classify(24, KILN_ACTION_BOW, kRangedUnknown, kRoutes) == kNone);
    CHECK(classify(24, KILN_ACTION_MELEE, kRangedUnknown, kRoutes) == kNone && classify(24, KILN_ACTION_TOOL, kRangedUnknown, kRoutes) == kNone);
    // no item kind: the game's timing (eating, interacting, unarmed)
    CHECK(classify(kPrimary, kNone, kWeaponBow, kRoutes) == kNone);
    // since 0.2.0-dev.32.16 the numbers are the build's, by name (Routes): nothing read, or a build without the names,
    // routes nothing, and every action keeps the game's timing
    const Routes none;
    CHECK(!none.complete() && kRoutes.complete());
    for (int kind : {int(KILN_ACTION_MELEE), int(KILN_ACTION_TOOL), int(KILN_ACTION_BOW)})
        for (uint16_t t = 0; t < 64; ++t) CHECK(classify(t, kind, kWeaponBow, none) == kNone);
    // one name lost holds only its own route: without Bow, bows keep the game's timing while swings and tools still scale
    Routes no_bow = kRoutes;
    no_bow.bow = -1;
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponBow, no_bow) == kNone && classify(24, KILN_ACTION_BOW, kWeaponBow, no_bow) == kNone);
    CHECK(classify(kPrimary, KILN_ACTION_MELEE, kRangedUnknown, no_bow) == KILN_ACTION_MELEE);
    CHECK(classify(kToolTrigger, KILN_ACTION_TOOL, kRangedUnknown, no_bow) == KILN_ACTION_TOOL);
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponStaff, no_bow) == KILN_ACTION_STAFF);
    // ... without Staff or Wand (a build whose reflection lacks the name): that weapon keeps the game's timing, the others scale
    Routes no_cast = kRoutes;
    no_cast.staff = no_cast.wand = -1;
    CHECK(!no_cast.complete());
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponStaff, no_cast) == kNone && classify(24, KILN_ACTION_BOW, kWeaponWand, no_cast) == kNone);
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponBow, no_cast) == KILN_ACTION_BOW);
    // ... without Heavy, heavy swings keep the game's timing; light swings and the bow still scale
    Routes no_heavy = kRoutes;
    no_heavy.heavy = -1;
    CHECK(classify(kHeavy, KILN_ACTION_MELEE, kRangedUnknown, no_heavy) == kNone && classify(kHeavy, KILN_ACTION_TOOL, kRangedUnknown, no_heavy) == kNone);
    CHECK(classify(kPrimary, KILN_ACTION_MELEE, kRangedUnknown, no_heavy) == KILN_ACTION_MELEE);
    CHECK(classify(kPrimary, KILN_ACTION_BOW, kWeaponBow, no_heavy) == KILN_ACTION_BOW);
    // a build that renumbers the enums: the routes follow the names, not the old numbers
    Routes moved = kRoutes;
    moved.primary = 30, moved.bow = 2, moved.wand = 0;
    CHECK(classify(30, KILN_ACTION_MELEE, kRangedUnknown, moved) == KILN_ACTION_MELEE && classify(kPrimary, KILN_ACTION_MELEE, kRangedUnknown, moved) == kNone);
    CHECK(classify(30, KILN_ACTION_BOW, 2, moved) == KILN_ACTION_BOW && classify(30, KILN_ACTION_BOW, kWeaponBow, moved) == KILN_ACTION_WAND);
    // the ranged type is unknown until the bow site sees it (-1: no WeaponType, which is a byte)
    RangedTypes seen;
    CHECK(seen.get(3) == kRangedUnknown && seen.get(1u << 30) == kRangedUnknown);
    seen.put(3, 0xFF);
    CHECK(seen.get(3) == 0xFF && classify(kPrimary, KILN_ACTION_BOW, seen.get(3), kRoutes) == kNone);
    // the item list: sorted, deduplicated, bad kinds refused
    ItemKinds items;
    CHECK(!items.ready() && items.kind(42) == kNone);
    const KilnActionItemKind list[] = {{300, KILN_ACTION_TOOL, 0, {}}, {42, KILN_ACTION_MELEE, 0, {}}, {300, KILN_ACTION_TOOL, 0, {}}, {77, KILN_ACTION_BOW, 0, {}}};
    CHECK(items.set(list, 4) && items.ready() && items.size() == 3);
    CHECK(items.kind(42) == KILN_ACTION_MELEE && items.kind(77) == KILN_ACTION_BOW && items.kind(300) == KILN_ACTION_TOOL && items.kind(5) == kNone);
    const KilnActionItemKind bad[] = {{1, 3, 0, {}}};
    CHECK(!items.set(bad, 1) && items.size() == 3);
    KilnActionItemKind out[2];
    CHECK(items.copy(out, 2) == 3 && out[0].item == 42 && out[1].item == 77);
}

static void arithmetic() {
    const int64_t step = 33'333'333;  // one 30 Hz step
    CHECK(scale_elapsed(step, 1.0f) == step);
    CHECK(scale_elapsed(step, 2.0f) == 66'666'666);
    CHECK(scale_elapsed(step, 0.5f) == 16'666'667);  // rounded
    CHECK(scale_elapsed(step, 10.0f) == 333'333'330);
    CHECK(scale_elapsed(0, 4.0f) == 0 && scale_elapsed(-5, 4.0f) == -5);
    CHECK(scale_elapsed(INT64_MAX, 4.0f) == INT64_MAX && scale_elapsed(INT64_MIN, 4.0f) == INT64_MIN);  // sentinels
    CHECK(scale_elapsed(1, 0.5f) == 1);  // never 0 for a running clock
    // a step longer than 250 ms (a hitch, a save) keeps the game's time, as Combat And Attack Tweaks' ScaleStep (it scales
    // 0 < ns <= 250,000,000 only): at 10x a 600 ms stall would otherwise put 6 s of a swing into one step
    CHECK(scale_elapsed(250'000'000, 2.0f) == 500'000'000 && scale_elapsed(250'000'000, 10.0f) == 2'500'000'000);
    CHECK(scale_elapsed(250'000'001, 2.0f) == 250'000'001 && scale_elapsed(600'000'000, 10.0f) == 600'000'000);
    // bow: divided, at least 1 ns
    const int64_t charge = 1'200'000'000;
    CHECK(divide_duration(charge, 2.0f) == 600'000'000 && divide_duration(charge, 0.5f) == 2'400'000'000);
    CHECK(divide_duration(charge, 1.0f) == charge && divide_duration(0, 3.0f) == 0 && divide_duration(-1, 3.0f) == -1);
    CHECK(divide_duration(1, 10.0f) == 1 && divide_duration(INT64_MAX, 2.0f) == INT64_MAX);
    // graph delta
    CHECK(scale_delta(1.0f / 60, 3.0f) == (1.0f / 60) * 3.0f && scale_delta(0.0f, 3.0f) == 0.0f && scale_delta(0.02f, 1.0f) == 0.02f);
    CHECK(std::isnan(scale_delta(std::numeric_limits<float>::quiet_NaN(), 2.0f)));
    // the same gate on the graph's prepared delta (CATT's ScalePoseDelta: 0 < s <= 0.25): a normal step at 10x is scaled
    // in full (a 41 ms server step to 0.41 s), a longer one keeps the game's delta
    CHECK(scale_delta(0.041f, 10.0f) == 0.041f * 10.0f && scale_delta(0.25f, 2.0f) == 0.5f);
    CHECK(scale_delta(0.26f, 2.0f) == 0.26f && scale_delta(0.6f, 10.0f) == 0.6f);
}

// ---- the hooks over a register block ----
struct World {
    RateTable rates;
    ActionRecords records;
    RangedTypes ranged;
    Bindings bindings;
    ItemKinds items;
    Counters counters;
    Layout L;
    World() {
        L.seq_reg = 7;          // client: rdi
        L.seq_trigger = 0x18;
        L.seq_item = 0x38;
        L.server_actor = -0x7C;
        L.client_actor = 0x14;
        L.bow_params = 0x1B0;
        L.routes = kRoutes;
        const KilnActionItemKind list[] = {{0xAA, KILN_ACTION_MELEE, 0, {}}, {0xBB, KILN_ACTION_BOW, 0, {}}, {0xCC, KILN_ACTION_TOOL, 0, {}}};
        items.set(list, 3);
    }
    Env env(uint8_t scope, uint8_t program, uint32_t step = 100, uint32_t local = 0) {
        Env e;
        e.rates = &rates, e.records = &records, e.ranged = &ranged, e.bindings = &bindings, e.items = &items;
        e.entity_of = [](uintptr_t accessor) -> uint32_t { return accessor ? *reinterpret_cast<uint32_t*>(accessor) : 0; };
        e.local_player = local;
        e.mark = Mark{scope, program, step};
        e.now_ms = 1000;
        return e;
    }
};

struct SeqFrame {
    uint8_t seq[0xBF8] = {};
    int64_t elapsed = 33'333'333;
    uint32_t entity;
    KilnRegisters r{};
    SeqFrame(uint32_t e, uint16_t trigger, uint32_t item) : entity(e) {
        std::memcpy(seq + 0x18, &trigger, 2);
        std::memcpy(seq + 0x38, &item, 4);
        r.rax = reinterpret_cast<uintptr_t>(&elapsed);
        r.rbx = reinterpret_cast<uintptr_t>(&entity);
        r.rdi = reinterpret_cast<uintptr_t>(seq);
    }
};

static void sequence_hook() {
    World w;
    bool any = false;
    // nothing set: never touched, not even counted
    {
        SeqFrame f(3, kPrimary, 0xAA);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 33'333'333 && w.counters.unmarked == 0);
    }
    const float d[3] = {2.0f, 1.0f, 4.0f};
    CHECK(w.rates.set(d, nullptr, 0, &any) && any);
    // authority: every player's classified action
    {
        SeqFrame f(3, kPrimary, 0xAA);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 66'666'666 && w.counters.seq == 1);
        CHECK(w.records.recent(kAuthority, 3, 100) == 2.0f && w.records.recent(kAuthority, 3, 101) == 2.0f);
        CHECK(w.records.recent(kAuthority, 3, 102) == 1.0f);  // two steps later: gone
        CHECK(w.records.recent(kPrediction, 3, 100) == 1.0f);  // runs are kept apart
    }
    // a stall (a step longer than 250 ms): the game's time, not counted as scaled
    {
        SeqFrame f(3, kPrimary, 0xAA);
        f.elapsed = 400'000'000;
        const uint64_t seq = w.counters.seq.load(), melee = w.counters.scaled[KILN_ACTION_MELEE].load();
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 400'000'000 && w.counters.seq == seq && w.counters.scaled[KILN_ACTION_MELEE] == melee);
    }
    {
        SeqFrame f(9, kToolTrigger, 0xCC);  // a tool swing
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 133'333'332);
    }
    // unknown routes keep their timing, and record 1 (the graph then stays too)
    for (auto [trigger, item] : {std::pair<uint16_t, uint32_t>{8, 0xAA}, {kPrimary, 0x1234}, {kPrimary, 0}}) {
        SeqFrame f(3, trigger, item);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim, 200), w.counters);
        CHECK(f.elapsed == 33'333'333 && w.records.recent(kAuthority, 3, 200) == 1.0f);
    }
    // NPCs and creatures: never
    {
        SeqFrame f(5000, kPrimary, 0xAA);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 33'333'333);
    }
    // a run without a wrap's mark (or another program's mark): left alone and counted
    {
        SeqFrame f(3, kPrimary, 0xAA);
        seq_clock(f.r, w.L, w.env(kScopeNone, kProgNone), w.counters);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgGraph), w.counters);
        CHECK(f.elapsed == 33'333'333 && w.counters.unmarked == 2);
    }
    // prediction and presentation: the local player only
    {
        SeqFrame mine(3, kPrimary, 0xAA), other(4, kPrimary, 0xAA), none(3, kPrimary, 0xAA);
        seq_clock(mine.r, w.L, w.env(kPrediction, kProgSim, 100, 3), w.counters);
        seq_clock(other.r, w.L, w.env(kPresentation, kProgSim, 100, 3), w.counters);
        seq_clock(none.r, w.L, w.env(kPrediction, kProgSim, 100, 0), w.counters);  // no local player known
        CHECK(mine.elapsed == 66'666'666 && other.elapsed == 33'333'333 && none.elapsed == 33'333'333);
    }
    // the server exe's contract: the ActionSequence in rsi
    {
        World s;
        s.L.seq_reg = 6;
        CHECK(s.rates.set(d, nullptr, 0, &any));
        SeqFrame f(3, kPrimary, 0xAA);
        f.r.rsi = f.r.rdi;
        f.r.rdi = 0x1234;  // the delta's register on the server exe: never read
        seq_clock(f.r, s.L, s.env(kAuthority, kProgSim), s.counters);
        CHECK(f.elapsed == 66'666'666);
    }
    // what the clock reports to the melee sampler: the step's sequence interval after the rate and the action's ids
    {
        const float m[3] = {3.0f, 1.0f, 1.0f};
        CHECK(w.rates.set(m, nullptr, 0, &any) && w.rates.melee_fast());
        SeqFrame f(3, kPrimary, 0xAA);
        const int64_t now = 500'000'000;
        const uint32_t id = 0xABCD;
        const uint8_t sub = 2;
        std::memcpy(f.seq + 0x180, &now, 8);
        std::memcpy(f.seq + 0x0, &id, 4);
        std::memcpy(f.seq + 0x170, &sub, 1);
        SeqSeen seen;
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters, &seen);
        CHECK(seen.entity == 3 && seen.kind == KILN_ACTION_MELEE && seen.rate == 3.0f && seen.seq == 0xABCD && seen.sub == 2);
        CHECK(seen.before == now && seen.after == now + 99'999'999 && f.elapsed == 99'999'999);
        SeqSeen tool;
        SeqFrame g(9, kToolTrigger, 0xCC);  // a tool swing at 1x: nothing for the sampler
        seq_clock(g.r, w.L, w.env(kAuthority, kProgSim), w.counters, &tool);
        CHECK(tool.kind == kNone);
        const float slow[3] = {2.0f, 5.0f, 5.0f};
        CHECK(w.rates.set(slow, nullptr, 0, &any) && !w.rates.melee_fast());  // 2.0 is not above MeleeSamplingAbove
    }
    // a bow shot needs the actor's ranged weapon type to be a bow
    {
        const float b[3] = {1.0f, 3.0f, 1.0f};
        CHECK(w.rates.set(b, nullptr, 0, &any));
        SeqFrame f(3, kPrimary, 0xBB);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 33'333'333);  // type unknown
        w.ranged.put(3, 1);              // a staff
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 33'333'333);
        w.ranged.put(3, kWeaponBow);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(f.elapsed == 99'999'999);
        // the shot and its recovery, as server_player_ranged_weapon starts them (trigger 24, the bow as the used item),
        // in every run: the authority, a guest's prediction and its presentation (the client copy replicates
        // NetworkActor.triggerType and usedItemId)
        for (uint8_t scope : {kAuthority, kPrediction, kPresentation}) {
            SeqFrame shot(3, 24, 0xBB);
            seq_clock(shot.r, w.L, w.env(scope, kProgSim, 100, 3), w.counters);
            CHECK(shot.elapsed == 99'999'999);
        }
        // the same trigger without an item (a fall, a death: the writer clears the context) keeps the game's timing
        SeqFrame fall(3, 24, 0);
        seq_clock(fall.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(fall.elapsed == 33'333'333);
        // and so does a staff's shot at the bow's rate: a staff has its own (1 here)
        w.ranged.put(3, 1);
        SeqFrame staff(3, 24, 0xBB);
        seq_clock(staff.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(staff.elapsed == 33'333'333);
    }
    // staffs and wands (since 0.2.0-dev.32.37): the cast and the shot at their own kinds, in every run, never at the
    // bow's; the graph follows through the record
    {
        const KilnEntity who[1] = {3};
        const float d5[5] = {1.0f, 3.0f, 1.0f, 2.0f, 1.0f};
        const float own[5] = {1.0f, 3.0f, 1.0f, 2.0f, 4.0f};  // player 3: wands at 4
        CHECK(w.rates.set_n(5, d5, who, own, 1, &any) && any);
        const uint64_t staff_before = w.counters.scaled[KILN_ACTION_STAFF].load();
        w.ranged.put(3, kWeaponStaff);
        for (uint8_t scope : {kAuthority, kPrediction, kPresentation})
            for (uint16_t t : {kPrimary, kExternalOverride}) {
                SeqFrame f(3, t, 0xBB);
                seq_clock(f.r, w.L, w.env(scope, kProgSim, 100, 3), w.counters);
                CHECK(f.elapsed == 66'666'666);
                CHECK(w.records.recent(scope, 3, 100) == 2.0f);
            }
        CHECK(w.counters.scaled[KILN_ACTION_STAFF].load() == staff_before + 6);
        // another player: the staff default (2); not the local player of a client run: the game's
        {
            SeqFrame other(4, kPrimary, 0xBB);
            w.ranged.put(4, kWeaponStaff);
            seq_clock(other.r, w.L, w.env(kAuthority, kProgSim), w.counters);
            CHECK(other.elapsed == 66'666'666);
            SeqFrame remote(4, kPrimary, 0xBB);
            seq_clock(remote.r, w.L, w.env(kPrediction, kProgSim, 100, 3), w.counters);
            CHECK(remote.elapsed == 33'333'333);
        }
        w.ranged.put(3, kWeaponWand);
        SeqFrame wand(3, kPrimaryHold, 0xBB);
        seq_clock(wand.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(wand.elapsed == 133'333'332);
        SeqFrame shot(3, 24, 0xBB);
        seq_clock(shot.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(shot.elapsed == 133'333'332 && w.counters.scaled[KILN_ACTION_WAND].load() == 2);
        // a melee swing of the same player is Melee (1), not the wand's
        SeqFrame swing(3, kPrimary, 0xAA);
        seq_clock(swing.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(swing.elapsed == 33'333'333);
        // set_rates again (three kinds): staffs and wands back to the game's timing
        const float b[3] = {1.0f, 3.0f, 1.0f};
        CHECK(w.rates.set(b, nullptr, 0, &any));
        SeqFrame after(3, kPrimary, 0xBB);
        seq_clock(after.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(after.elapsed == 33'333'333);
    }
}

// What kiln.log reports about the clock (a player's report starts there): the steps scaled per kind, and per trigger and
// used-item class the player steps the routes left at the game's timing while a rate was set.
static void census() {
    reflected_trigger_names();
    World w;
    bool any = false;
    CHECK(w.counters.summary().empty());  // nothing happened yet: no line
    const float d[3] = {2.0f, 1.5f, 3.0f};
    CHECK(w.rates.set(d, nullptr, 0, &any));
    w.ranged.put(3, kWeaponBow);
    // scaled: two sword swings, a bow shot, a tool swing
    for (auto [trigger, item] : {std::pair<uint16_t, uint32_t>{kPrimary, 0xAA}, {kHeavy, 0xAA}, {24, 0xBB}, {kToolTrigger, 0xCC}}) {
        SeqFrame f(3, trigger, item);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
    }
    // left alone: three blocks with the sword, two swings with an item the routes do not know, a fall (no item)
    for (auto [trigger, item] : {std::pair<uint16_t, uint32_t>{8, 0xAA}, {8, 0xAA}, {8, 0xAA}, {kPrimary, 0x1234}, {kPrimary, 0x5678}, {24, 0}}) {
        SeqFrame f(3, trigger, item);
        seq_clock(f.r, w.L, w.env(kAuthority, kProgSim), w.counters);
    }
    // an NPC and an unmarked run are not a player's action: never counted
    SeqFrame npc(5000, 8, 0xAA), unmarked(3, 8, 0xAA);
    seq_clock(npc.r, w.L, w.env(kAuthority, kProgSim), w.counters);
    seq_clock(unmarked.r, w.L, w.env(kScopeNone, kProgNone), w.counters);
    CHECK(w.counters.scaled[KILN_ACTION_MELEE] == 2 && w.counters.scaled[KILN_ACTION_BOW] == 1 && w.counters.scaled[KILN_ACTION_TOOL] == 1);
    CHECK(w.counters.kept(8, Counters::kMeleeItem) == 3 && w.counters.kept(kPrimary, Counters::kOtherItem) == 2);
    CHECK(w.counters.kept(24, Counters::kNoItem) == 1 && w.counters.last_item(kPrimary) == 0x5678);
    CHECK(w.counters.kept(1000, Counters::kOtherItem) == 0 && w.counters.kept(8, 9) == 0);  // out of range: 0
    const std::string s = w.counters.summary();
    std::printf("speed: census line: %s\n", s.c_str());
    CHECK(s.find("sequence steps scaled: 2 melee, 1 bow, 1 tool") != std::string::npos);
    CHECK(s.find("Block with a melee weapon x3") != std::string::npos);
    CHECK(s.find("Primary with an item Kiln does not classify (last 0x00005678) x2") != std::string::npos);
    CHECK(s.find("Block") < s.find("Primary with an item"));  // the most steps first
    CHECK(s.find("ExternalAbortAndOverride") == std::string::npos);  // a step without an item is not listed
    // a trigger beyond the game's enum is counted as "another trigger"
    SeqFrame odd(3, 400, 0x9999);
    seq_clock(odd.r, w.L, w.env(kAuthority, kProgSim), w.counters);
    CHECK(w.counters.summary().find("another trigger with an item Kiln does not classify (last 0x00009999) x1") != std::string::npos);
    // a number the build's reflection does not name is "trigger N" (since 0.2.0-dev.32.16 the names are the build's)
    trigger_names().resize(8);
    CHECK(w.counters.summary().find("trigger 8 with a melee weapon x3") != std::string::npos);
    trigger_names().clear();
    CHECK(w.counters.summary().find("trigger 1 with an item Kiln does not classify") != std::string::npos);
    reflected_trigger_names();
    // the total moves with every counted step (kiln.log writes a line only when it moved)
    const uint64_t before = w.counters.total();
    SeqFrame again(3, kPrimary, 0xAA);
    seq_clock(again.r, w.L, w.env(kAuthority, kProgSim), w.counters);
    CHECK(w.counters.total() == before + 1);
    // the line's clock: at most one a minute (a client world steps once a frame, a host has two worlds calling), and only
    // when a counter moved since the last line
    CensusClock every;
    CHECK(!every.due(1'000, 0));        // nothing counted yet
    CHECK(!every.due(30'000, 5));       // moved, but within the minute
    CHECK(every.due(61'000, 5));        // a minute on, and it moved
    CHECK(!every.due(61'500, 9));       // the other world, the same minute
    CensusClock idle;
    CHECK(idle.due(5'000, 3) && !idle.due(70'000, 3) && idle.due(140'000, 4));  // a minute with no change: no line
}

static void graph_hooks() {
    World w;
    bool any = false;
    const float d[3] = {2.5f, 1.0f, 1.0f};
    CHECK(w.rates.set(d, nullptr, 0, &any));
    uint8_t frame[0x200] = {};
    uint8_t instance[0x600] = {}, other[0x600] = {};
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame) + 0x100;
    auto bind = [&](uint8_t scope, uint32_t actor, uint8_t* inst, uint32_t step, uint32_t local, uint32_t now) {
        std::memcpy(reinterpret_cast<uint8_t*>(rbp) + (scope == kPresentation ? 0x14 : -0x7C), &actor, 4);
        KilnRegisters r{};
        r.rax = reinterpret_cast<uintptr_t>(inst);
        r.rbp = rbp;
        Env e = w.env(scope, kProgGraph, step, local);
        e.now_ms = now;
        graph_bind(r, w.L, e);
    };
    auto eval = [&](uint8_t* inst, uint8_t pass, float dt, uint32_t now) {
        KilnRegisters r{};
        r.rcx = reinterpret_cast<uintptr_t>(inst);
        r.r8 = 0xABCD00 | pass;  // only the low byte is the pass
        std::memcpy(r.xmm3.bytes, &dt, 4);
        const float hi = 7.0f;   // the rest of xmm3 is left as it was
        std::memcpy(r.xmm3.bytes + 4, &hi, 4);
        Env e = w.env(kScopeNone, kProgNone);
        e.now_ms = now;
        graph_eval(r, e, w.counters);
        float out, rest;
        std::memcpy(&out, r.xmm3.bytes, 4);
        std::memcpy(&rest, r.xmm3.bytes + 4, 4);
        CHECK(rest == 7.0f);
        return out;
    };
    // the sequence hook saw player 3's melee swing this step: its graph binds at 2.5x, the evaluation (a job, later) scales
    w.records.put(kAuthority, 3, 2.5f, 50);
    bind(kAuthority, 3, instance, 50, 0, 1000);
    CHECK(eval(instance, 0, 0.02f, 1010) == 0.02f * 2.5f && w.counters.graph == 1);
    CHECK(eval(instance, 0, 0.3f, 1012) == 0.3f && w.counters.graph == 1);  // a stall's delta stays the game's, uncounted
    CHECK(eval(instance, 1, 0.02f, 1010) == 0.02f);  // a later pass reuses the game's cached (already scaled) delta
    CHECK(eval(other, 0, 0.02f, 1010) == 0.02f);     // another graph: untouched
    // the previous step's record still counts (the graph update may run first), not an older one
    bind(kAuthority, 3, instance, 51, 0, 1030);
    CHECK(eval(instance, 0, 0.02f, 1040) == 0.02f * 2.5f);
    bind(kAuthority, 3, instance, 52, 0, 1060);
    CHECK(eval(instance, 0, 0.02f, 1070) == 0.02f);
    // the action ended (the sequence hook recorded 1): the next binding clears the instance
    w.records.put(kAuthority, 3, 2.5f, 60);
    bind(kAuthority, 3, instance, 60, 0, 2000);
    w.records.put(kAuthority, 3, 1.0f, 61);
    bind(kAuthority, 3, instance, 61, 0, 2030);
    CHECK(eval(instance, 0, 0.02f, 2040) == 0.02f);
    // an instance whose binding is old is not scaled (a stale entry of a graph that went away)
    w.records.put(kAuthority, 3, 2.5f, 70);
    bind(kAuthority, 3, instance, 70, 0, 3000);
    CHECK(eval(instance, 0, 0.02f, 3000 + Bindings::kMaxAgeMs + 1) == 0.02f);
    // a creature's graph reusing that instance clears it at its own binding
    w.records.put(kAuthority, 3, 2.5f, 80);
    bind(kAuthority, 3, instance, 80, 0, 4000);
    bind(kAuthority, 6000, instance, 80, 0, 4001);
    CHECK(eval(instance, 0, 0.02f, 4002) == 0.02f);
    // presentation: the client program's frame slot, the local player only
    w.records.put(kPresentation, 3, 2.5f, 90);
    bind(kPresentation, 3, other, 90, 3, 5000);
    CHECK(eval(other, 0, 0.02f, 5001) == 0.02f * 2.5f);
    w.records.put(kPresentation, 4, 2.5f, 90);
    bind(kPresentation, 4, instance, 90, 3, 5000);
    CHECK(eval(instance, 0, 0.02f, 5001) == 0.02f);
    // nothing set any more: no work at all
    CHECK(w.rates.set(kOnes, nullptr, 0, &any) && !any);
    CHECK(eval(other, 0, 0.02f, 5002) == 0.02f);
}

static void bindings_capacity_and_threads() {
    Bindings b;
    std::vector<uint64_t> objs(Bindings::kSlots + 8);
    uint32_t stored = 0;
    for (auto& o : objs) stored += b.put(reinterpret_cast<uintptr_t>(&o), 2.0f, 100);
    CHECK(stored == Bindings::kSlots);  // full: the rest are not scaled, nothing breaks
    CHECK(b.get(reinterpret_cast<uintptr_t>(&objs[0]), 100) == 2.0f);
    // after kReuseAgeMs, stale slots are taken over by new graphs
    uint64_t late = 0;
    CHECK(b.put(reinterpret_cast<uintptr_t>(&late), 3.0f, 100 + Bindings::kReuseAgeMs + 1));
    CHECK(b.get(reinterpret_cast<uintptr_t>(&late), 100 + Bindings::kReuseAgeMs + 2) == 3.0f);
    // bindings and evaluations on several threads (workers bind, jobs evaluate)
    Bindings c;
    std::vector<uint64_t> inst(64);
    std::vector<std::thread> ts;
    for (int t = 0; t < 4; ++t)
        ts.emplace_back([&, t] {
            for (int round = 0; round < 2000; ++round)
                for (size_t i = t; i < inst.size(); i += 4) {
                    c.put(reinterpret_cast<uintptr_t>(&inst[i]), (round & 1) ? 1.0f : 2.0f, 10);
                    const float r = c.get(reinterpret_cast<uintptr_t>(&inst[i]), 10);
                    if (r != 1.0f && r != 2.0f) ++g_fail;
                }
        });
    for (auto& t : ts) t.join();
}

// The game's ranged state machine (client 0x478490, docs/re/action-speed.md): it copies the parameters into its own
// state only on a state change from Holster, or to a lower state. Kiln divides the fresh block every step; a draw keeps
// what it latched at its start.
struct RangedState {
    uint8_t state = 0;  // 0 Holster, 1 Aim, 2 AimAndCharge, 3 Fire, 4 FireEaseOut
    int64_t charge = 0, fire = 0;
    void step(uint8_t next, int64_t fresh_charge, int64_t fresh_fire) {
        if (next != state && (state == 0 || next < state)) charge = fresh_charge, fire = fresh_fire;
        state = next;
    }
};

static void bow_hook() {
    World w;
    bool any = false;
    uint8_t frame[0x400] = {};
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame);
    uint8_t* params = frame + 0x1B0;
    uint32_t entity = 3;
    auto fresh = [&](uint8_t type, int64_t charge, int64_t fire) {
        params[0] = type;
        std::memcpy(params + 8, &charge, 8);
        std::memcpy(params + 0x10, &fire, 8);
    };
    auto run = [&](uint8_t scope, uint32_t local = 0, uintptr_t rax_off = 0x1B0) {
        KilnRegisters r{};
        r.rbp = rbp;
        r.rax = rbp + rax_off;
        r.r12 = reinterpret_cast<uintptr_t>(&entity);
        bow_timing(r, w.L, w.env(scope, kProgRanged, 100, local), w.counters);
        int64_t c, f;
        std::memcpy(&c, params + 8, 8);
        std::memcpy(&f, params + 0x10, 8);
        return std::pair<int64_t, int64_t>{c, f};
    };
    const int64_t C = 1'000'000'000, F = 400'000'000;
    fresh(kWeaponBow, C, F);
    CHECK(run(kAuthority) == std::make_pair(C, F));  // nothing set
    const float d[3] = {1.0f, 2.0f, 1.0f};
    CHECK(w.rates.set(d, nullptr, 0, &any));
    fresh(kWeaponBow, C, F);
    CHECK(run(kAuthority) == std::make_pair(C / 2, F / 2) && w.counters.bow == 1);
    CHECK(w.ranged.get(3) == kWeaponBow);
    // staffs and wands at the bow's rate: left to the game (and remembered, so their shots are never Bow)
    fresh(kWeaponStaff, C, F);
    CHECK(run(kAuthority) == std::make_pair(C, F) && w.ranged.get(3) == kWeaponStaff);
    fresh(kWeaponWand, C, F);
    CHECK(run(kAuthority) == std::make_pair(C, F) && w.ranged.get(3) == kWeaponWand && w.counters.cast == 0);
    // prediction: the local player only; presentation never runs this program
    fresh(kWeaponBow, C, F);
    CHECK(run(kPrediction, 3) == std::make_pair(C / 2, F / 2));
    fresh(kWeaponBow, C, F);
    CHECK(run(kPrediction, 4) == std::make_pair(C, F));
    fresh(kWeaponBow, C, F);
    CHECK(run(kPresentation, 3) == std::make_pair(C, F));
    // rax is not the frame's parameter block: another layout, left alone
    fresh(kWeaponBow, C, F);
    CHECK(run(kAuthority, 0, 0x1B8) == std::make_pair(C, F));
    // a build without WeaponType Bow (kiln.types): the bow keeps the game's durations, its type is still remembered
    {
        const Routes keep = w.L.routes;
        w.L.routes.bow = -1;
        fresh(kWeaponBow, C, F);
        CHECK(run(kAuthority) == std::make_pair(C, F) && w.ranged.get(3) == kWeaponBow);
        w.L.routes = keep;
        fresh(kWeaponBow, C, F);
        CHECK(run(kAuthority) == std::make_pair(C / 2, F / 2));  // back: halved again
    }
    // a draw in progress keeps its durations: rate 1 at the draw's start, 2 halfway through
    {
        World g;
        RangedState sm;
        auto step = [&](uint8_t state, float bow) {
            const float r[3] = {1.0f, bow, 1.0f};
            g.rates.set(r, nullptr, 0, &any);
            fresh(kWeaponBow, C, F);
            KilnRegisters regs{};
            regs.rbp = rbp, regs.rax = rbp + 0x1B0, regs.r12 = reinterpret_cast<uintptr_t>(&entity);
            bow_timing(regs, g.L, g.env(kAuthority, kProgRanged), g.counters);
            int64_t c, f;
            std::memcpy(&c, params + 8, 8);
            std::memcpy(&f, params + 0x10, 8);
            sm.step(state, c, f);
        };
        step(1, 1.0f);  // aim: latched at rate 1
        step(2, 1.0f);  // charging
        CHECK(sm.charge == C);
        step(2, 2.0f);  // the rate changes mid-draw: the running draw keeps C
        CHECK(sm.charge == C);
        step(3, 2.0f);  // fire (a higher state: not latched)
        step(0, 2.0f);  // holster
        step(1, 2.0f);  // the next draw starts at the new rate
        CHECK(sm.charge == C / 2 && sm.fire == F / 2);
    }
}

// Staffs and wands at the bow site (since 0.2.0-dev.32.37): the parameter block the builder made for them divided at their
// own rates (the class layer included), counted apart from bows; what the game's builder put in is what is divided: a
// staff's max(staff, spell) x RangedCombat_Spell_* (Fireball I: 2.5 s and 1.0 s), a wand's own 0.25 s and 0.416 s (no
// attribute), the wand's hold attack (charge 0, fire 1.5 s). Prediction for the local player only, as bows.
static void cast_hook() {
    World w;
    bool any = false;
    uint8_t frame[0x400] = {};
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame);
    uint8_t* params = frame + 0x1B0;
    uint32_t entity = 3;
    BowClasses classes;
    auto run = [&](uint8_t type, int64_t charge, int64_t fire, uint8_t scope = kAuthority, uint32_t local = 0) {
        params[0] = type;
        std::memcpy(params + 8, &charge, 8);
        std::memcpy(params + 0x10, &fire, 8);
        KilnRegisters r{};
        r.rbp = rbp, r.rax = rbp + 0x1B0, r.r12 = reinterpret_cast<uintptr_t>(&entity);
        Env e = w.env(scope, kProgRanged, 100, local);
        e.bow_classes = &classes;
        bow_timing(r, w.L, e, w.counters);
        int64_t c, f;
        std::memcpy(&c, params + 8, 8);
        std::memcpy(&f, params + 0x10, 8);
        return std::pair<int64_t, int64_t>{c, f};
    };
    const int64_t staff_c = 2'500'000'000, staff_f = 1'000'000'000;  // Fireball I through a staff
    const int64_t wand_c = 250'000'000, wand_f = 416'000'000, hold_f = 1'500'000'000;
    // only the bow set: staffs and wands keep the game's durations
    const float bow_only[3] = {1.0f, 2.0f, 1.0f};
    CHECK(w.rates.set(bow_only, nullptr, 0, &any));
    CHECK(run(kWeaponStaff, staff_c, staff_f) == std::make_pair(staff_c, staff_f));
    CHECK(run(kWeaponWand, wand_c, wand_f) == std::make_pair(wand_c, wand_f) && w.counters.cast == 0);
    // staff 1.25 (a mod's "haste" of 0.25), wand 2
    const float d5[5] = {1.0f, 1.0f, 1.0f, 1.25f, 2.0f};
    CHECK(w.rates.set_n(5, d5, nullptr, nullptr, 0, &any) && any);
    CHECK(run(kWeaponStaff, staff_c, staff_f) == std::make_pair(INT64_C(2'000'000'000), INT64_C(800'000'000)));
    CHECK(run(kWeaponWand, wand_c, wand_f) == std::make_pair(INT64_C(125'000'000), INT64_C(208'000'000)));
    CHECK(run(kWeaponWand, 0, hold_f) == std::make_pair(INT64_C(0), INT64_C(750'000'000)));  // the hold: charge stays 0
    CHECK(run(kWeaponBow, 1'000'000'000, 500'000'000) == std::make_pair(INT64_C(1'000'000'000), INT64_C(500'000'000)));
    CHECK(w.counters.cast == 3 && w.counters.bow == 0);
    CHECK(w.ranged.get(3) == kWeaponBow);
    // slower: 0.5 doubles them
    const float slow[5] = {1.0f, 1.0f, 1.0f, 0.5f, 1.0f};
    CHECK(w.rates.set_n(5, slow, nullptr, nullptr, 0, &any));
    CHECK(run(kWeaponStaff, staff_c, staff_f) == std::make_pair(INT64_C(5'000'000'000), INT64_C(2'000'000'000)));
    // the class layer: the staff's class, as the clock recorded it for this entity
    CHECK(w.rates.set_n(5, d5, nullptr, nullptr, 0, &any));
    const KilnActionClassRate cls[] = {{0, 9, {}, 2.0f}};
    CHECK(w.rates.set_classes(cls, 1, &any));
    classes.put(3, 9);
    CHECK(run(kWeaponStaff, staff_c, staff_f) == std::make_pair(INT64_C(1'000'000'000), INT64_C(400'000'000)));  // 1.25 x 2
    classes.put(3, 0);
    CHECK(w.rates.set_classes(nullptr, 0, &any));
    // prediction: the local player only; presentation never runs this program
    CHECK(run(kWeaponWand, wand_c, wand_f, kPrediction, 3) == std::make_pair(INT64_C(125'000'000), INT64_C(208'000'000)));
    CHECK(run(kWeaponWand, wand_c, wand_f, kPrediction, 4) == std::make_pair(wand_c, wand_f));
    CHECK(run(kWeaponWand, wand_c, wand_f, kPresentation, 3) == std::make_pair(wand_c, wand_f));
    // a build whose reflection lacks Staff (and Wand): those keep the game's durations, bows are untouched by it
    {
        const Routes keep = w.L.routes;
        w.L.routes.staff = w.L.routes.wand = -1;
        CHECK(run(kWeaponStaff, staff_c, staff_f) == std::make_pair(staff_c, staff_f) && w.ranged.get(3) == kWeaponStaff);
        CHECK(run(kWeaponWand, wand_c, wand_f) == std::make_pair(wand_c, wand_f));
        w.L.routes = keep;
    }
    // the census line names them
    const std::string s = w.counters.summary();
    CHECK(s.find("staff and wand parameter blocks divided: 6") != std::string::npos);
}


// set_rates_n from the tick thread while job threads read staff and wand rates (the bow site's reads): a reader sees one
// table's value or the other's, never a torn or another player's (run under TSan by run.sh's speed-test-tsan)
static void cast_rates_threads() {
    RateTable t;
    bool any = false;
    const KilnEntity who[2] = {5, 6};
    const float a_d[5] = {1, 1, 1, 2.0f, 3.0f}, a_r[10] = {1, 1, 1, 4.0f, 5.0f, 1, 1, 1, 6.0f, 7.0f};
    const float b_d[5] = {1, 1, 1, 8.0f, 9.0f}, b_r[10] = {1, 1, 1, 1.5f, 2.5f, 1, 1, 1, 3.5f, 4.5f};
    CHECK(t.set_n(5, a_d, who, a_r, 2, &any));
    std::atomic<bool> stop{false};
    std::atomic<int> bad{0};
    std::vector<std::thread> readers;
    for (int i = 0; i < 3; ++i)
        readers.emplace_back([&] {
            while (!stop.load(std::memory_order_relaxed)) {
                const float s5 = t.rate(5, KILN_ACTION_STAFF), w6 = t.rate(6, KILN_ACTION_WAND), s7 = t.rate(7, KILN_ACTION_STAFF);
                if (s5 != 4.0f && s5 != 1.5f && s5 != 2.0f && s5 != 8.0f) bad.fetch_add(1);
                if (w6 != 7.0f && w6 != 4.5f && w6 != 3.0f && w6 != 9.0f) bad.fetch_add(1);
                if (s7 != 2.0f && s7 != 8.0f) bad.fetch_add(1);
            }
        });
    for (int i = 0; i < 2000; ++i) CHECK(t.set_n(5, (i & 1) ? a_d : b_d, who, (i & 1) ? a_r : b_r, 2, &any));
    stop = true;
    for (auto& th : readers) th.join();
    CHECK(bad.load() == 0);
}

// ---- CATT's lab numbers for bows: 1.5x on a 1.0 s charge and 0.5 s fire gave 0.667 s and 0.333 s ----
static void bow_one_and_a_half() {
    CHECK(divide_duration(1'000'000'000, 1.5f) == 666'666'667);
    CHECK(divide_duration(500'000'000, 1.5f) == 333'333'333);
}

// ---- the sampler's logic (not bound to the game in this release) ----
namespace ks = kc::sampler;

// A box swept from angle 0 to 90 degrees around the actor during the swing, measured only at the two step boundaries.
// Poses between them are estimates (position lerped, rotation slerped), so they follow the chord between the measured
// frames: the target sits on that chord's middle, 0.71 m from either end. Only a sample near the middle touches it.
static ks::Pose arc_pose(double frac) {
    ks::Pose p;
    const double a = frac * 1.5707963267948966;
    p.pos[0] = std::cos(a), p.pos[2] = std::sin(a);
    const double h = a / 2;
    p.rot[1] = static_cast<float>(std::sin(h)), p.rot[3] = static_cast<float>(std::cos(h));
    return p;
}
static bool touches(const ks::Pose& p) {
    const double tx = 0.5, tz = 0.5;
    const double dx = p.pos[0] - tx, dz = p.pos[2] - tz;
    return dx * dx + dz * dz < 0.15 * 0.15;  // the box's reach around the target
}

static void sampler() {
    const int64_t ms = 1'000'000;
    // a 41 ms server tick at 10x: 410 ms of sequence per step
    const ks::Interval s1{0, 410 * ms}, s2{410 * ms, 820 * ms}, s3{820 * ms, 1230 * ms};
    // a swing whose hit window (68 ms) starts and ends inside one tick: sampled whole, in that step
    ks::Interval w = ks::window_part(s1, 120 * ms, 68 * ms, true);
    CHECK(w.lo == 120 * ms && w.hi == 188 * ms);
    CHECK(ks::window_part(s2, 120 * ms, 68 * ms, false).empty());
    // a window shorter than two ticks across a step boundary: in two parts
    CHECK(ks::window_part(s1, 380 * ms, 68 * ms, true).lo == 380 * ms && ks::window_part(s1, 380 * ms, 68 * ms, true).hi == 410 * ms);
    w = ks::window_part(s2, 380 * ms, 68 * ms, false);
    CHECK(w.lo == 410 * ms && w.hi == 448 * ms);
    // a collider that appears one step late samples its window from the start on its first sweep
    w = ks::window_part(s2, 380 * ms, 68 * ms, true);
    CHECK(w.lo == 380 * ms && w.hi == 448 * ms);
    // ... and one that appears after its window closed (two steps late) still samples it once, from the pose history;
    // its later sweeps sample nothing
    w = ks::window_part(s3, 380 * ms, 68 * ms, true);
    CHECK(w.lo == 380 * ms && w.hi == 448 * ms);
    CHECK(ks::window_part(s3, 380 * ms, 68 * ms, false).empty());
    // 1x for comparison: a 41 ms tick, the same window spans two steps of the slow swing
    CHECK(ks::window_part(ks::Interval{0, 41 * ms}, 20 * ms, 68 * ms, true).hi == 41 * ms);
    CHECK(ks::window_part(ks::Interval{0, 41 * ms}, 50 * ms, 68 * ms, true).empty());
    CHECK(ks::window_part(s1, 120 * ms, 0, true).empty() && ks::window_part(ks::Interval{5, 5}, 0, 10, true).empty());

    // sample times: evenly inside the part, capped, at least one
    int64_t t[ks::kMaxSamples];
    CHECK(ks::sample_times(ks::Interval{120 * ms, 188 * ms}, 10 * ms, 10, t) == 7);
    CHECK(t[0] > 120 * ms && t[6] < 188 * ms);
    CHECK(ks::sample_times(ks::Interval{0, 1000 * ms}, 1 * ms, 50, t) == ks::kMaxSamples);  // capped at 10
    CHECK(ks::sample_times(ks::Interval{0, 2 * ms}, 10 * ms, 10, t) == 1 && t[0] == 1 * ms);
    CHECK(ks::sample_times(ks::Interval{}, 10 * ms, 10, t) == 0);

    // poses between measured frames: at 10x the hand is measured at the step boundaries only (0 and 410 ms of sequence:
    // the start and the end of the arc). Both endpoints miss the target; the samples inside the window hit it.
    ks::PoseHistory h;
    h.push(0, arc_pose(0.0));
    h.push(410 * ms, arc_pose(1.0));
    ks::Pose p;
    CHECK(h.at(0, &p) && !touches(p));
    CHECK(h.at(410 * ms, &p) && !touches(p));
    // the window [180, 230] ms covers the middle of the arc (205 ms)
    const uint32_t n = ks::sample_times(ks::window_part(s1, 180 * ms, 50 * ms, true), 5 * ms, 10, t);
    uint32_t hits = 0;
    for (uint32_t i = 0; i < n; ++i) hits += h.at(t[i], &p) && touches(p);
    CHECK(n == 10 && hits >= 1);
    // slerp keeps unit quaternions and takes the short way round
    ks::Pose a, b;
    b.rot[3] = -1.0f;  // the same rotation as a, the other sign
    ks::Pose mid = ks::interpolate(a, b, 0.5f);
    CHECK(std::fabs(std::fabs(mid.rot[3]) - 1.0f) < 1e-5f);
    // the history keeps the last kHistory steps and answers between them
    ks::PoseHistory g;
    for (int i = 0; i < 9; ++i) g.push(i * 100, arc_pose(i / 8.0));
    CHECK(g.size() == ks::kHistory && g.at(250, &p) && g.at(-5, &p));
    g.push(50, arc_pose(0));  // a rewind (a new sequence): the history starts over
    CHECK(g.size() == 1);

    // merge: distinct targets only (the stream's and the reversed pair), within the stream's capacity
    ks::Contact stream[4] = {};
    uint32_t count = 1;
    stream[0].impact = 900, stream[0].target = 17;
    ks::Contact pend[5] = {};
    pend[0].impact = 900, pend[0].target = 17;   // already in the stream
    pend[1].impact = 17, pend[1].target = 900;   // the same pair, reversed
    pend[2].impact = 900, pend[2].target = 18;   // new
    pend[3].impact = 900, pend[3].target = 18;   // twice in the pending list
    pend[4].impact = 900, pend[4].target = 19;   // new
    CHECK(ks::merge(stream, &count, 4, pend, 5) == 2 && count == 3 && stream[1].target == 18 && stream[2].target == 19);
    pend[0].target = 20, pend[1].impact = 900, pend[1].target = 21;
    CHECK(ks::merge(stream, &count, 4, pend, 2) == 1 && count == 4);  // full: the rest is dropped, nothing reallocated
    // pending contacts per impact: bounded, taken once
    static ks::Pending pending;
    pending.clear();
    ks::Contact c;
    c.impact = 900;
    for (uint32_t i = 0; i < ks::Pending::kPerImpact + 3; ++i) c.target = 100 + i, pending.add(c);
    uint32_t got = 0;
    pending.take(900, [&](const ks::Contact*, uint32_t k) { got = k; });
    CHECK(got == ks::Pending::kPerImpact && pending.impacts() == 0);
    for (uint32_t i = 0; i < ks::Pending::kImpacts + 2; ++i) c.impact = 1000 + i, c.target = 1, pending.add(c);
    CHECK(pending.impacts() == ks::Pending::kImpacts);
}

// ---- cost: one server step at 10x with 4 players attacking (the four hook bodies, as kiln-combat runs them) ----
static void cost() {
    World w;
    bool any = false;
    const float d[3] = {10.0f, 10.0f, 10.0f};
    w.rates.set(d, nullptr, 0, &any);
    SeqFrame f[4] = {{1, kPrimary, 0xAA}, {2, kHeavy, 0xAA}, {3, kToolTrigger, 0xCC}, {4, kPrimary, 0xBB}};
    uint8_t frame[0x400] = {};
    uint8_t instance[4][16] = {};
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame) + 0x100;
    for (uint32_t e = 1; e <= 4; ++e) w.ranged.put(e, kWeaponBow);
    constexpr int kSteps = 200'000;
    const auto t0 = std::chrono::steady_clock::now();
    for (int step = 0; step < kSteps; ++step) {
        for (int i = 0; i < 4; ++i) {
            f[i].elapsed = 41'000'000;
            seq_clock(f[i].r, w.L, w.env(kAuthority, kProgSim, step), w.counters);
            uint32_t actor = i + 1;
            std::memcpy(reinterpret_cast<uint8_t*>(rbp) - 0x7C, &actor, 4);
            KilnRegisters b{};
            b.rax = reinterpret_cast<uintptr_t>(instance[i]), b.rbp = rbp;
            Env ge = w.env(kAuthority, kProgGraph, step);
            ge.now_ms = 1000 + static_cast<uint32_t>(step / 24);
            graph_bind(b, w.L, ge);
            KilnRegisters e{};
            e.rcx = b.rax;
            const float dt = 0.041f;
            std::memcpy(e.xmm3.bytes, &dt, 4);
            graph_eval(e, ge, w.counters);
        }
    }
    const double ns = std::chrono::duration<double, std::nano>(std::chrono::steady_clock::now() - t0).count() / kSteps;
    std::printf("speed: cost of one 10x step with 4 attacking players (sequence + graph bind + evaluation each): %.0f ns\n", ns);
    CHECK(ns < 20'000);  // a generous bound for a sanitizer build; the release build is far below
    CHECK(w.counters.seq == static_cast<uint64_t>(kSteps) * 4);
}

// ---- kiln#172: the combo timing cykel-far measured, step by step (docs/re/action-speed.md, "Skill speed nodes") ----
// The game hands a combo link to the next one on the first step whose sequence time reaches the SetActionOportunity's
// followUpTime (the next link starts at 0); Kiln only scales each step's elapsed time. Heavy Hitter and Swift Blades are
// not rates: the weapons' own data gives them earlier followUpTimes (the greatsword's 816 / 900 / 1316 ms become 716 /
// 900 / 1116 ms with Heavy Hitter: its second-link event is listed after the default one, and the game takes the first).
// These pin Kiln's arithmetic to the measured step counts at 60 steps a second: 182 (no node), 164 (Heavy Hitter), 167
// (ActionSpeed 1.10: 2.783 s, 43 of 43 combos), 100 (one-handed sword, both ways).
static uint32_t combo_steps(const std::vector<int64_t>& follow_up_ms, float rate) {
    World w;
    bool any = false;
    const float d[3] = {rate, 1.0f, 1.0f};
    w.rates.set(d, nullptr, 0, &any);
    uint32_t steps = 0;
    for (int64_t f : follow_up_ms) {
        int64_t t = 0;
        while (t < f * 1'000'000) {
            SeqFrame fr(3, kPrimary, 0xAA);
            fr.elapsed = 16'666'667;  // one step at 60 per second (a 16,666,666 ns step would make 900 ms 55 steps, not 54)
            seq_clock(fr.r, w.L, w.env(kAuthority, kProgSim, 100 + steps), w.counters);
            t += fr.elapsed;
            ++steps;
        }
    }
    return steps;
}

static void combo_timing() {
    const std::vector<int64_t> gs = {816, 900, 1316}, gs_heavy_hitter = {716, 900, 1116};
    const std::vector<int64_t> sword = {550, 550, 800}, sword_swift_blades = {450, 450, 760};
    CHECK(combo_steps(gs, 1.0f) == 182);              // 3.033 s a combo, 1.011 s an attack
    CHECK(combo_steps(gs_heavy_hitter, 1.0f) == 164); // the game's node: 2.733 s
    CHECK(combo_steps(gs, 1.10f) == 167);             // ActionSpeed 1.10: 2.783 s, 0.9278 s an attack
    CHECK(combo_steps(gs, 1.12f) == 164);             // the uniform multiplier that matches Heavy Hitter on this chain
    CHECK(combo_steps(sword, 1.0f) == 114);           // 0.633 s an attack
    CHECK(combo_steps(sword_swift_blades, 1.0f) == 100);
    CHECK(combo_steps(sword, 1.15f) == 100);          // the same total as Swift Blades (29+29+42 vs 27+27+46)
}

// ---- weapon classes (since 0.2.0-dev.32.9, kiln#172): a layer per game weapon class on top of the kinds ----
static void weapon_classes() {
    constexpr uint8_t kOneHandSword = 3, kGreatSword = 11, kBowClass = 5;  // 1 + keen::WeaponCategoryType (test values)
    RateTable t;
    bool any = true;
    // no class row: every class is 1, and nothing scales
    CHECK(t.set_classes(nullptr, 0, &any) && !any && !t.scaling());
    CHECK(t.class_rate(4, kOneHandSword) == 1.0f && t.rate(4, KILN_ACTION_MELEE, kOneHandSword) == 1.0f);
    // a one-handed-only layer for everyone: scaling, one-handed items at 1.15, a greatsword unchanged
    const KilnActionClassRate one[] = {{0, kOneHandSword, {}, 1.15f}};
    CHECK(t.set_classes(one, 1, &any) && any && t.scaling());
    CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword) == 1.15f);
    CHECK(t.rate(4, KILN_ACTION_MELEE, kGreatSword) == 1.0f && t.rate(4, KILN_ACTION_MELEE, 0) == 1.0f);
    CHECK(t.rate(4, KILN_ACTION_MELEE) == 1.0f);  // the kind alone is untouched
    // with a kind rate: the product, clamped to [0.5, 10]
    const float d[3] = {2.0f, 1.0f, 1.0f};
    CHECK(t.set(d, nullptr, 0, &any) && any);
    CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword) == 2.0f * 1.15f && t.rate(4, KILN_ACTION_MELEE, kGreatSword) == 2.0f);
    const KilnActionClassRate big[] = {{0, kOneHandSword, {}, 8.0f}};
    CHECK(t.set_classes(big, 1, &any) && t.rate(4, KILN_ACTION_MELEE, kOneHandSword) == 10.0f);
    // a player's own row wins over the class's default; other classes keep the default
    const KilnActionClassRate mixed[] = {{0, kOneHandSword, {}, 1.15f}, {7, kOneHandSword, {}, 1.5f}, {7, kGreatSword, {}, 1.1f}};
    CHECK(t.set_classes(mixed, 3, &any));
    CHECK(t.class_rate(7, kOneHandSword) == 1.5f && t.class_rate(7, kGreatSword) == 1.1f && t.class_rate(8, kOneHandSword) == 1.15f);
    CHECK(t.class_rate(8, kGreatSword) == 1.0f && t.class_rate(7, kBowClass) == 1.0f && t.class_rows() == 3);
    // the kind layer is untouched by a class table, and the other way round
    CHECK(t.rate(7, KILN_ACTION_MELEE) == 2.0f);
    CHECK(t.set(kOnes, nullptr, 0, &any) && any && t.scaling());  // the class layer still scales
    CHECK(t.class_rate(7, kOneHandSword) == 1.5f);
    // refusals change nothing
    const KilnActionClassRate bad_class[] = {{0, 0, {}, 2.0f}}, past[] = {{0, 33, {}, 2.0f}}, npc[] = {{1024, 3, {}, 2.0f}};
    const KilnActionClassRate nan[] = {{0, 3, {}, std::numeric_limits<float>::quiet_NaN()}}, twice[] = {{5, 3, {}, 2.0f}, {5, 3, {}, 3.0f}};
    CHECK(!t.set_classes(bad_class, 1, &any) && !t.set_classes(past, 1, &any) && !t.set_classes(npc, 1, &any));
    CHECK(!t.set_classes(nan, 1, &any) && !t.set_classes(twice, 2, &any) && !t.set_classes(nullptr, 2, &any));
    CHECK(t.class_rate(7, kOneHandSword) == 1.5f && t.class_rate(9, kOneHandSword) == 1.15f);
    std::vector<KilnActionClassRate> crowd;
    for (uint32_t e = 1; e <= RateTable::kSlots + 1; ++e) crowd.push_back({e, kGreatSword, {}, 1.2f});
    CHECK(!t.set_classes(crowd.data(), static_cast<uint32_t>(crowd.size()), &any));
    crowd.pop_back();
    CHECK(t.set_classes(crowd.data(), static_cast<uint32_t>(crowd.size()), &any) && t.class_rate(64, kGreatSword) == 1.2f);
    CHECK(t.class_rate(65, kGreatSword) == 1.0f && t.class_rate(7, kOneHandSword) == 1.0f);  // 7's own rows went
    // the melee sampler's gate follows the highest class: above 2.0 only through a class layer
    CHECK(!t.melee_fast());
    const KilnActionClassRate fast[] = {{12, kGreatSword, {}, 2.5f}};
    CHECK(t.set_classes(fast, 1, &any) && t.melee_fast() && t.melee_max(12) == 2.5f && t.melee_max(13) == 1.0f);
    CHECK(kc::sampler::sampled(t, 12) && !kc::sampler::sampled(t, 13));
    CHECK(t.set_classes(nullptr, 0, &any) && !any && !t.scaling() && !t.melee_fast());

    // A worker must never see a different player's rate when a departing player's class slot is reused.
    {
        RateTable concurrent;
        const KilnActionClassRate first[] = {{1, kGreatSword, {}, 2.0f}};
        const KilnActionClassRate second[] = {{2, kGreatSword, {}, 4.0f}};
        std::atomic<bool> stop{false}, wrong{false};
        std::thread reader([&] {
            while (!stop.load(std::memory_order_relaxed)) {
                const float r = concurrent.class_rate(1, kGreatSword);
                if (r != 1.0f && r != 2.0f) wrong.store(true, std::memory_order_relaxed);
            }
        });
        for (int i = 0; i < 100'000 && !wrong.load(std::memory_order_relaxed); ++i) {
            concurrent.set_classes(first, 1, &any);
            concurrent.set_classes(second, 1, &any);
        }
        stop.store(true, std::memory_order_relaxed);
        reader.join();
        CHECK(!wrong.load());
    }

    // the item list carries each item's class; a bad class is refused
    ItemKinds items;
    const KilnActionItemKind list[] = {{0x51, KILN_ACTION_MELEE, kOneHandSword, {}}, {0x52, KILN_ACTION_MELEE, kGreatSword, {}},
                                       {0x53, KILN_ACTION_BOW, kBowClass, {}}, {0x54, KILN_ACTION_TOOL, 0, {}}};
    CHECK(items.set(list, 4) && items.klass(0x51) == kOneHandSword && items.klass(0x52) == kGreatSword && items.klass(0x54) == 0);
    CHECK(items.klass(0x99) == 0 && items.kind(0x52) == KILN_ACTION_MELEE);
    KilnActionItemKind back[4];
    CHECK(items.copy(back, 4) == 4 && back[1].item == 0x52 && back[1].weapon_class == kGreatSword);
    const KilnActionItemKind bad[] = {{0x60, KILN_ACTION_MELEE, 33, {}}};
    CHECK(!items.set(bad, 1) && items.size() == 4);
    uint32_t per[KILN_ACTION_CLASSES + 1];
    items.per_class(per);
    CHECK(per[kOneHandSword] == 1 && per[kGreatSword] == 1 && per[0] == 1);

    // the class list: ids 1..32 once each, named
    WeaponClasses classes;
    CHECK(!classes.ready());
    KilnActionWeaponClass cl[2] = {};
    cl[0].id = kGreatSword, cl[0].category = 0x1573ffb0u, std::snprintf(cl[0].name, sizeof cl[0].name, "GreatSword");
    cl[1].id = kOneHandSword, cl[1].category = 0x53b27f39u, std::snprintf(cl[1].name, sizeof cl[1].name, "OneHandSword");
    CHECK(classes.set(cl, 2) && classes.ready());
    KilnActionWeaponClass got[2] = {};
    CHECK(classes.copy(got, 2, &items) == 2 && got[0].id == kOneHandSword && got[1].id == kGreatSword && got[1].items == 1);
    CHECK(std::strcmp(got[0].name, "OneHandSword") == 0);
    KilnActionWeaponClass dup[2] = {cl[0], cl[0]}, unnamed[1] = {};
    unnamed[0].id = 4;
    CHECK(!classes.set(dup, 2) && !classes.set(unnamed, 1));

    // the clock: a one-handed-only layer scales the one-handed sword's step and leaves the greatsword's alone
    World w;
    w.items.set(list, 4);
    const KilnActionClassRate layer[] = {{0, kOneHandSword, {}, 1.15f}};
    CHECK(w.rates.set_classes(layer, 1, &any) && any);
    {
        SeqFrame sword(3, kPrimary, 0x51), great(3, kPrimary, 0x52);
        sword.elapsed = great.elapsed = 16'666'667;
        seq_clock(sword.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        seq_clock(great.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(sword.elapsed == scale_elapsed(16'666'667, 1.15f) && great.elapsed == 16'666'667);
        // the graph binds at the rate the clock used for that actor
        CHECK(w.records.recent(kAuthority, 3, 100) == 1.0f);  // the greatsword ran last
    }
    // a bow class layer reaches the bow site through the clock's record of the draw
    {
        BowClasses bc;
        const KilnActionClassRate bows[] = {{0, kBowClass, {}, 2.0f}};
        CHECK(w.rates.set_classes(bows, 1, &any));
        w.ranged.put(3, kWeaponBow);
        SeqFrame draw(3, kPrimary, 0x53);
        Env e = w.env(kAuthority, kProgSim);
        e.bow_classes = &bc;
        seq_clock(draw.r, w.L, e, w.counters);
        CHECK(bc.get(3) == kBowClass && draw.elapsed == 66'666'666);
    }
}


// ---- item factors (since 0.2.0-dev.32.37): a third layer per item, the mods' times the items registry's ----
static void item_factors() {
    constexpr uint8_t kOneHandSword = 3, kBowClass = 5;
    constexpr uint32_t kSword = 0x51, kOther = 0x55, kBowItem = 0x53, kPick = 0x54;
    // the bounded table: rows sorted, a rate of 1 removes, owners kept, generation moves with each change, full refused
    {
        static ItemRates t;  // static: 256 KiB of fixed storage
        CHECK(t.empty() && t.get(kSword) == 1.0f && t.owner(kSword) == 0 && t.get(0) == 1.0f);
        const uint32_t g0 = t.generation();
        CHECK(t.put(kSword, 1.2f, 77) && t.get(kSword) == 1.2f && t.owner(kSword) == 77 && t.generation() != g0);
        CHECK(t.put(kOther, 2.0f, 78) && t.put(0x10, 3.0f, 79) && t.size() == 3);
        KilnActionItemRate rows[3];
        CHECK(t.copy(rows, 3) == 3 && rows[0].item == 0x10 && rows[1].item == kSword && rows[2].item == kOther);
        CHECK(t.put(kSword, 1.5f, 80) && t.get(kSword) == 1.5f && t.owner(kSword) == 80 && t.size() == 3);  // replaced
        CHECK(t.put(kSword, 1.0f, 0) && t.get(kSword) == 1.0f && t.size() == 2);                             // removed
        CHECK(t.put(0x9999, 1.0f, 0) && t.size() == 2);  // removing what is not there: nothing
        CHECK(t.get(kOther) == 2.0f && t.get(0x10) == 3.0f);
        std::vector<KilnActionItemRate> full;
        for (uint32_t i = 1; i <= ItemRates::kMax; ++i) full.push_back({i * 2, 1.25f});
        t.replace(full.data(), static_cast<uint32_t>(full.size()));
        CHECK(t.size() == ItemRates::kMax && t.get(2) == 1.25f && t.get(ItemRates::kMax * 2) == 1.25f && t.get(3) == 1.0f);
        CHECK(!t.put(3, 2.0f, 1) && t.get(3) == 1.0f);       // full: refused, nothing changes
        CHECK(t.put(4, 2.0f, 1) && t.get(4) == 2.0f);        // an existing row can still change
        const KilnActionItemRate ones[] = {{5, 1.0f}, {6, 20.0f}, {7, 0.1f}};
        t.replace(ones, 3);  // clamped; rows at 1 dropped
        CHECK(t.size() == 2 && t.get(5) == 1.0f && t.get(6) == 10.0f && t.get(7) == 0.5f);
    }
    // the rate table: kind x class x item, clamped; the mods' factors times the registry's
    {
        static RateTable t;
        bool any = true;
        CHECK(t.set_items(nullptr, 0, &any) && !any && !t.scaling() && t.item_rate(kSword) == 1.0f);
        const KilnActionItemRate sword[] = {{kSword, 1.2f}};
        CHECK(t.set_items(sword, 1, &any) && any && t.scaling());  // an item factor alone scales (installs the links)
        CHECK(t.item_rate(kSword) == 1.2f && t.item_rate(kOther) == 1.0f && t.item_rate(0) == 1.0f);
        CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword, kSword) == 1.2f);
        CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword, kOther) == 1.0f);
        const float d[3] = {2.0f, 1.0f, 1.0f};
        const KilnActionClassRate one[] = {{0, kOneHandSword, {}, 1.5f}};
        CHECK(t.set(d, nullptr, 0, &any) && t.set_classes(one, 1, &any));
        CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword, kSword) == clamp_rate(2.0f * 1.5f * 1.2f));
        CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword, kOther) == 2.0f * 1.5f);
        CHECK(t.rate(4, KILN_ACTION_MELEE, kOneHandSword) == 2.0f * 1.5f);  // the class-only read keeps its meaning
        const KilnActionItemRate huge[] = {{kSword, 9.0f}};
        CHECK(t.set_items(huge, 1, &any) && t.rate(4, KILN_ACTION_MELEE, kOneHandSword, kSword) == 10.0f);  // clamped
        // the registry's factor multiplies the mods'
        CHECK(set_registry_rate(t, kSword, 1.5, 42, &any) == KILN_OK && any);
        CHECK(t.set_items(sword, 1, &any));
        CHECK(t.item_rate(kSword) == 1.2f * 1.5f);
        KilnOwner who = 0;
        CHECK(t.registry_item(kSword, &who) == 1.5f && who == 42);
        CHECK(set_registry_rate(t, kOther, 0.8, 43, &any) == KILN_OK && t.item_rate(kOther) == 0.8f);  // registry alone
        uint32_t gen = 0;
        KilnActionItemRate back[4];
        CHECK(t.registry_items(back, 4, &gen) == 2 && back[0].item == kSword && back[1].item == kOther && back[1].rate == 0.8f);
        const uint32_t gen_before = gen;
        // a guest: its own registry's factors are not applied (the server's effective ones arrive as the mods' layer)
        CHECK(t.set_remote(true) && !t.set_remote(true));
        CHECK(t.item_rate(kSword) == 1.2f && t.item_rate(kOther) == 1.0f);
        CHECK(t.set_remote(false) && t.item_rate(kOther) == 0.8f);
        // the internal setter's refusals change nothing; 1 or <= 0 removes
        CHECK(set_registry_rate(t, 0, 1.5, 1, &any) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(set_registry_rate(t, kSword, std::numeric_limits<double>::quiet_NaN(), 1, &any) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(set_registry_rate(t, kSword, std::numeric_limits<double>::infinity(), 1, &any) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(set_registry_rate(t, kSword, 0.4, 1, &any) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(set_registry_rate(t, kSword, 10.5, 1, &any) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(t.registry_item(kSword, &who) == 1.5f && who == 42);
        CHECK(t.registry_items(nullptr, 0, &gen) == 2 && gen == gen_before);
        CHECK(set_registry_rate(t, kOther, 1.0, 43, &any) == KILN_OK && t.item_rate(kOther) == 1.0f);
        CHECK(set_registry_rate(t, kSword, 0.0, 42, &any) == KILN_OK && t.registry_item(kSword, &who) == 1.0f && who == 0);
        CHECK(set_registry_rate(t, kSword, -1.0, 42, &any) == KILN_OK);
        CHECK(t.registry_items(nullptr, 0, &gen) == 0 && gen != gen_before);
        // the mods' layer: refusals (item 0, NaN, an item twice, over the limit) change nothing
        const KilnActionItemRate zero[] = {{0, 2.0f}}, nan[] = {{kSword, std::numeric_limits<float>::quiet_NaN()}},
                                 twice[] = {{kSword, 2.0f}, {kSword, 3.0f}};
        CHECK(!t.set_items(zero, 1, &any) && !t.set_items(nan, 1, &any) && !t.set_items(twice, 2, &any));
        CHECK(!t.set_items(nullptr, 2, &any) && !t.set_items(sword, ItemRates::kMax + 1, &any));
        CHECK(t.item_rate(kSword) == 1.2f && t.mod_items() == 1);
        // the melee sampler's gate follows the highest item factor too
        const float ones[3] = {1.0f, 1.0f, 1.0f};
        CHECK(t.set(ones, nullptr, 0, &any) && t.set_classes(nullptr, 0, &any) && !t.melee_fast());
        const KilnActionItemRate fast[] = {{kSword, 2.5f}};
        CHECK(t.set_items(fast, 1, &any) && t.melee_fast() && t.melee_max(9) == 2.5f && kc::sampler::sampled(t, 9));
        CHECK(set_registry_rate(t, kSword, 0.5, 1, &any) == KILN_OK && !t.melee_fast());  // 2.5 x 0.5
        CHECK(t.set_remote(true) && t.melee_fast());                                       // a guest: 2.5 alone
        CHECK(t.set_remote(false) && t.set_items(nullptr, 0, &any) && any && t.scaling());  // the registry's 0.5 still scales
        CHECK(set_registry_rate(t, kSword, 1.0, 1, &any) == KILN_OK && !any && !t.scaling());
        // a guest with only its registry's factors: nothing scales there
        CHECK(set_registry_rate(t, kSword, 2.0, 1, &any) == KILN_OK && any && t.set_remote(true) && !t.scaling());
        CHECK(t.set_remote(false) && t.scaling());
        CHECK(set_registry_rate(t, kSword, 1.0, 1, &any) == KILN_OK && !t.scaling());
    }
    // a worker reads an item's factor while the tick thread replaces the table: always the old or the new value
    {
        static RateTable concurrent;
        bool any = false;
        std::vector<KilnActionItemRate> a, b;
        for (uint32_t i = 1; i <= 2000; ++i) a.push_back({i * 3, 1.5f});
        a.push_back({kSword, 2.0f});
        for (uint32_t i = 1; i <= 3000; ++i) b.push_back({i * 5 + 1, 0.75f});
        b.push_back({kSword, 4.0f});
        std::atomic<bool> stop{false}, wrong{false};
        std::thread reader([&] {
            while (!stop.load(std::memory_order_relaxed)) {
                const float r = concurrent.item_rate(kSword);
                if (r != 1.0f && r != 2.0f && r != 4.0f) wrong.store(true, std::memory_order_relaxed);
                if (r == 1.0f && concurrent.mod_items() > 0) {
                    // a published table always has the sword: 1 only before the first write
                    const float again = concurrent.item_rate(kSword);
                    if (again != 2.0f && again != 4.0f) wrong.store(true, std::memory_order_relaxed);
                }
            }
        });
        for (int i = 0; i < 2000 && !wrong.load(std::memory_order_relaxed); ++i) {
            concurrent.set_items(a.data(), static_cast<uint32_t>(a.size()), &any);
            concurrent.set_items(b.data(), static_cast<uint32_t>(b.size()), &any);
        }
        stop.store(true, std::memory_order_relaxed);
        reader.join();
        CHECK(!wrong.load());
    }
    // the clock: the sword's swing at kind x class x item, the other one-handed sword at kind x class; a tool at its own
    {
        static World w;
        bool any = false;
        const KilnActionItemKind list[] = {{kSword, KILN_ACTION_MELEE, kOneHandSword, {}}, {kOther, KILN_ACTION_MELEE, kOneHandSword, {}},
                                           {kBowItem, KILN_ACTION_BOW, kBowClass, {}}, {kPick, KILN_ACTION_TOOL, 0, {}}};
        w.items.set(list, 4);
        const KilnActionItemRate items[] = {{kSword, 1.2f}, {kPick, 1.5f}, {kBowItem, 2.0f}};
        CHECK(w.rates.set_items(items, 3, &any) && any);
        SeqFrame sword(3, kPrimary, kSword), other(3, kPrimary, kOther), pick(3, kToolTrigger, kPick), block(3, 8, kSword);
        sword.elapsed = other.elapsed = pick.elapsed = block.elapsed = 16'666'667;
        seq_clock(sword.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(sword.elapsed == scale_elapsed(16'666'667, 1.2f) && w.records.recent(kAuthority, 3, 100) == 1.2f);
        seq_clock(other.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(other.elapsed == 16'666'667);
        seq_clock(pick.r, w.L, w.env(kAuthority, kProgSim), w.counters);
        CHECK(pick.elapsed == scale_elapsed(16'666'667, 1.5f));
        seq_clock(block.r, w.L, w.env(kAuthority, kProgSim), w.counters);  // a block with the sword: never classified
        CHECK(block.elapsed == 16'666'667);
        // a guest's prediction runs the same item factor for its local player
        SeqFrame predicted(3, kPrimary, kSword);
        predicted.elapsed = 16'666'667;
        seq_clock(predicted.r, w.L, w.env(kPrediction, kProgSim, 100, 3), w.counters);
        CHECK(predicted.elapsed == scale_elapsed(16'666'667, 1.2f));
        // the bow site takes the item factor of the bow the clock last classified for that player
        BowClasses bc;
        w.ranged.put(3, kWeaponBow);
        SeqFrame draw(3, kPrimary, kBowItem);
        Env e = w.env(kAuthority, kProgSim);
        e.bow_classes = &bc;
        seq_clock(draw.r, w.L, e, w.counters);
        CHECK(bc.get(3) == kBowClass && bc.item(3) == kBowItem && draw.elapsed == 66'666'666);
        uint8_t frame[0x400] = {};
        uint8_t* params = frame + 0x1B0;
        uint32_t entity = 3;
        const int64_t C = 1'000'000'000, F = 400'000'000;
        params[0] = kWeaponBow;
        std::memcpy(params + 8, &C, 8);
        std::memcpy(params + 0x10, &F, 8);
        KilnRegisters r{};
        r.rbp = reinterpret_cast<uintptr_t>(frame);
        r.rax = r.rbp + 0x1B0;
        r.r12 = reinterpret_cast<uintptr_t>(&entity);
        Env be = w.env(kAuthority, kProgRanged);
        be.bow_classes = &bc;
        bow_timing(r, w.L, be, w.counters);
        int64_t c = 0, f = 0;
        std::memcpy(&c, params + 8, 8);
        std::memcpy(&f, params + 0x10, 8);
        CHECK(c == C / 2 && f == F / 2);
    }
}

// ---- the game's weapon categories from the item registry resource (weapon_class.h) ----
static void put_guid(uint8_t* at, uint32_t seed) {
    for (int i = 0; i < 16; ++i) at[i] = static_cast<uint8_t>(seed * 31 + i * 7 + 1);
}

static std::vector<kc::wclass::Category>& cats_unused() {
    static std::vector<kc::wclass::Category> v;
    return v;
}
static std::string& why_unused() {
    static std::string s;
    return s;
}

static void class_parser() {
    using namespace kc::wclass;
    // synthetic: root {u64 pad; BlobArray categories at +0x10}, then 3 entries of 88 bytes
    // the layout of server 27054986's reflection (WeaponCategoryResource 88 bytes, guid +0, categoryType +0x54): test data
    RegistryLayout L;
    L.categories = 0x10, L.elem_size = 88, L.guid = 0, L.type = 0x54;
    CHECK(!parse_categories(std::vector<uint8_t>(64).data(), 64, RegistryLayout{}, &cats_unused(), &why_unused()));  // zeros: refused
    std::vector<uint8_t> b(0x18 + 3 * 88, 0);
    const int32_t rel = 0x18 - 0x10;
    const uint32_t n = 3;
    std::memcpy(b.data() + 0x10, &rel, 4);
    std::memcpy(b.data() + 0x14, &n, 4);
    const uint8_t types[3] = {10, 2, 13};
    for (uint32_t i = 0; i < 3; ++i) {
        put_guid(b.data() + 0x18 + i * 88, i + 1);
        b[0x18 + i * 88 + 0x54] = types[i];
    }
    std::vector<Category> cats;
    std::string why;
    CHECK(parse_categories(b.data(), b.size(), L, &cats, &why) && cats.size() == 3);
    CHECK(cats[0].type == 10 && cats[0].klass == 11 && cats[0].id == fnv1a(b.data() + 0x18, 16));
    // an item's reference: its category's class; no reference, or an unknown one: 0
    std::vector<uint8_t> info(0x100, 0);
    std::memcpy(info.data() + 0xD0, b.data() + 0x18 + 88, 16);
    CHECK(class_of_item(info.data(), info.size(), 0xD0, cats) == 3);
    CHECK(class_of_item(info.data(), info.size(), 0x40, cats) == 0);
    CHECK(class_of_item(info.data(), 0xD8, 0xD0, cats) == 0);  // the reference is outside the bytes
    put_guid(info.data() + 0xD0, 99);
    CHECK(class_of_item(info.data(), info.size(), 0xD0, cats) == 0);
    // shapes it refuses: outside the buffer, a type past 32 classes, two entries of one type, no GUID
    auto bad = b;
    const uint32_t many = 4;
    std::memcpy(bad.data() + 0x14, &many, 4);
    CHECK(!parse_categories(bad.data(), bad.size(), L, &cats, &why));
    bad = b, bad[0x18 + 0x54] = 32;
    CHECK(!parse_categories(bad.data(), bad.size(), L, &cats, &why));
    bad = b, bad[0x18 + 88 + 0x54] = 10;
    CHECK(!parse_categories(bad.data(), bad.size(), L, &cats, &why));
    CHECK(cats.empty());  // read_classes must not mistake a partially parsed, refused registry for a usable one
    bad = b, std::memset(bad.data() + 0x18, 0, 16);
    CHECK(!parse_categories(bad.data(), bad.size(), L, &cats, &why));
    CHECK(!parse_categories(b.data(), 0x14, L, &cats, &why));
    // the real resource (keen::ItemRegistryResource of server 27054986, extracted with tools/kfc): KILN_ITEMREG_RESOURCE
    // names its bytes. Layout = that build's reflection (weaponCategories +0x10; WeaponCategoryResource 88 bytes, guid +0,
    // weaponCategory.categoryType +0x54).
    if (const char* path = std::getenv("KILN_ITEMREG_RESOURCE")) {
        std::ifstream f(path, std::ios::binary);
        const std::vector<uint8_t> real((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
        RegistryLayout R;
        R.categories = 0x10, R.elem_size = 88, R.guid = 0, R.type = 0x54;
        CHECK(parse_categories(real.data(), real.size(), R, &cats, &why));
        CHECK(cats.size() == 16);
        bool great = false, one = false;
        for (const auto& c : cats) {
            great |= c.type == 10 && c.id == 0x1573ffb0u;  // GreatSword: 3d6f5e19-3778-4c11-9565-a85a006fe916
            one |= c.type == 2 && c.id == 0x53b27f39u;     // OneHandSword: d52db28f-dcba-4319-b4dc-24630fe53cd0
        }
        CHECK(great && one);
        std::printf("speed: the item registry resource has %zu weapon categories\n", cats.size());
    }
}

// ---- the game's own combo speed (combo_core.h, since 0.2.0-dev.32.9, kiln#172) ----
static std::vector<uint8_t> read_file(const std::string& path) {
    std::ifstream f(path, std::ios::binary);
    return std::vector<uint8_t>((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
}

static kc::combo::Guid guid_of(const char* text) {
    // "9121c278-846e-41da-abab-fada409f1bb4" to the game's byte order (.NET Guid.ToByteArray: the first three groups
    // little-endian)
    unsigned v[16];
    std::sscanf(text, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", &v[0], &v[1], &v[2], &v[3], &v[4],
                &v[5], &v[6], &v[7], &v[8], &v[9], &v[10], &v[11], &v[12], &v[13], &v[14], &v[15]);
    const int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    kc::combo::Guid g;
    for (int i = 0; i < 16; ++i) g.b[i] = static_cast<uint8_t>(v[order[i]]);
    return g;
}

static void combo_read() {
    using namespace kc::combo;
    constexpr uint16_t kPrimaryTrig = 1, kHeavyTrig = 4;
    constexpr uint32_t kNode = 0xC9513401u, kOther = 0x11111111u;
    // three synthetic links: A -> B -> C -> A, a skill gives earlier hand-overs; B lists the default first (it wins)
    Guid A, B, C;
    A.b[0] = 1, B.b[0] = 2, C.b[0] = 3;
    auto op = [](int64_t t, uint16_t trig, uint32_t req, int64_t follow, Guid to, bool ov = false) {
        Opportunity o;
        o.time = t * 1'000'000, o.trigger = trig, o.required = req, o.follow_time = follow * 1'000'000, o.follow_up = to, o.override_ = ov;
        return o;
    };
    std::vector<Opportunity> a = {op(233, 7, 0, 766, Guid{}), op(250, kPrimaryTrig, kNode, 716, B), op(250, kPrimaryTrig, 0, 816, B),
                                  op(816, kPrimaryTrig, 0, 850, C, true)};
    std::vector<Opportunity> b = {op(400, kHeavyTrig, 0, 900, A), op(400, kPrimaryTrig, 0, 900, C), op(400, kPrimaryTrig, kNode, 816, C)};
    std::vector<Opportunity> c = {op(683, kPrimaryTrig, kOther, 1116, B, true), op(683, kPrimaryTrig, kNode, 1116, A), op(683, kPrimaryTrig, 0, 1316, A)};
    auto events_of = [&](const Guid& g, std::vector<Opportunity>* out) {
        if (g == A) return *out = a, true;
        if (g == B) return *out = b, true;
        if (g == C) return *out = c, true;
        return false;
    };
    const Unlocked none = [](uint32_t) { return false; };
    const Unlocked node = [](uint32_t n) { return n == kNode; };
    const Chain def = follow(A, kPrimaryTrig, none, events_of), with = follow(A, kPrimaryTrig, node, events_of);
    CHECK(def.links == 3 && def.total_ns == (816 + 900 + 1316) * 1'000'000LL && def.skills.empty());
    CHECK(with.links == 3 && with.total_ns == (716 + 900 + 1116) * 1'000'000LL);  // B's skill opportunity is shadowed
    CHECK(with.skills.size() == 2 && with.skills[0] == kNode);
    CHECK(std::abs(factor(def, with) - 3032.0 / 2732.0) < 1e-12 && factor(def, def) == 1.0);
    // the evade window (no follow-up) and the late override never decide; an unknown sequence ends the chain
    CHECK(choose(a, 7, none) == nullptr);
    const Chain cut = follow(A, kPrimaryTrig, none, [&](const Guid& g, std::vector<Opportunity>* out) { return g == A ? (*out = a, true) : false; });
    CHECK(cut.links == 1 && factor(def, Chain{}) == 0.0);
    // a forbidden node skips its opportunity
    std::vector<Opportunity> f = {op(100, kPrimaryTrig, 0, 500, B)};
    f[0].forbidden = kNode;
    CHECK(choose(f, kPrimaryTrig, node) == nullptr && choose(f, kPrimaryTrig, none) != nullptr);
    // zero layouts are refused
    std::vector<uint8_t> junk(256, 0);
    std::vector<Opportunity> got;
    Guid g;
    CHECK(!opportunities(junk.data(), junk.size(), SeqLayout{}, &got) && !opener(junk.data(), junk.size(), ItemLayout{}, 1, &g));

    // the real data (server 27054986, extracted with tools/kfc into KILN_COMBO_DIR: <guid>.item / <guid>.seq). The layouts
    // are that build's reflection (test data): ItemInfo.sequences +0x548, ItemSequence 236 bytes (sequence +4, triggeredBy
    // +0x14, requirements +0x16, requiredSkill +0x18, forbiddenSkill +0x28); ActorSequenceResource.subSequences +0x10 of
    // 72-byte ActorSubSequenceResources (events +0); SetActionOportunity 0xF6C3E0B8, 216 bytes (time +0, triggeredBy +0x60,
    // requiredSkill +0x64, forbiddenSkill +0x74, followUpTime +0x88, override +0xA0, followUp +0xA8)
    const char* dir = std::getenv("KILN_COMBO_DIR");
    if (!dir) return;
    ItemLayout IL;
    IL.sequences = 0x548, IL.elem = 236, IL.sequence = 4, IL.trigger = 0x14, IL.requirements = 0x16, IL.required = 0x18, IL.forbidden = 0x28;
    SeqLayout SL;
    SL.subs = 0x10, SL.sub_elem = 72, SL.events = 0, SL.event_type = 0xF6C3E0B8u, SL.event_size = 216;
    SL.time = 0, SL.trigger = 0x60, SL.required = 0x64, SL.forbidden = 0x74, SL.follow_time = 0x88, SL.override_ = 0xA0, SL.follow_up = 0xA8;
    auto seq_name = [](const Guid& g) {
        char buf[48];
        std::snprintf(buf, sizeof buf, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g.b[3], g.b[2], g.b[1], g.b[0],
                      g.b[5], g.b[4], g.b[7], g.b[6], g.b[8], g.b[9], g.b[10], g.b[11], g.b[12], g.b[13], g.b[14], g.b[15]);
        return std::string(buf);
    };
    auto real_events = [&](const Guid& g, std::vector<Opportunity>* out) {
        const auto bytes = read_file(std::string(dir) + "/" + seq_name(g) + ".seq");
        return !bytes.empty() && opportunities(bytes.data(), bytes.size(), SL, out);
    };
    struct Case { const char* item; uint32_t node; double want; const char* opener; };
    const Case cases[] = {
        {"06c1c72d-e5e8-4e4f-a43f-5712aed7535b", 0xC9513401u, 3032.0 / 2732.0, "9121c278-846e-41da-abab-fada409f1bb4"},  // greatsword, Heavy Hitter
        {"60678d98-c0a0-4c4c-8ece-606024c6cf62", 0x958028F4u, 1900.0 / 1660.0, "23542042-4376-4ded-afc9-5d99cfd95aff"},  // 1H sword, Swift Blades
    };
    for (const Case& k : cases) {
        const auto item = read_file(std::string(dir) + "/" + k.item + ".item");
        Guid start;
        CHECK(opener(item.data(), item.size(), IL, kPrimaryTrig, &start) && start == guid_of(k.opener));
        const uint32_t n = k.node;
        const Chain d = follow(start, kPrimaryTrig, none, real_events);
        const Chain p = follow(start, kPrimaryTrig, [n](uint32_t x) { return x == n; }, real_events);
        CHECK(d.links == 3 && p.links == 3 && !p.skills.empty() && p.skills[0] == n);
        CHECK(std::abs(factor(d, p) - k.want) < 1e-9);
        std::printf("speed: combo of %s: %u links, %.3f s a combo, %.3f s with node 0x%08x: factor %.4f\n", k.item, d.links,
                    static_cast<double>(d.total_ns) / 1e9, static_cast<double>(p.total_ns) / 1e9, n, factor(d, p));
    }
}

static void combo_handover() {
    // arithmetic: no artificial floor or cap; 0.0 -> 0 immediately; sentinels & non-positive untouched
    CHECK(scale_follow_up_time(500'000'000, 1.0f) == 500'000'000);
    CHECK(scale_follow_up_time(500'000'000, 0.5f) == 250'000'000);
    CHECK(scale_follow_up_time(500'000'000, 0.0f) == 0);
    CHECK(scale_follow_up_time(500'000'000, 0.01f) == 5'000'000);
    CHECK(scale_follow_up_time(500'000'000, 2.5f) == 1'250'000'000);
    CHECK(scale_follow_up_time(500'000'000, 1e12f) == kTimeLimit - 1);
    CHECK(scale_follow_up_time(0, 0.5f) == 0);
    CHECK(scale_follow_up_time(-10, 0.5f) == -10);
    CHECK(scale_follow_up_time(INT64_MAX, 0.5f) == INT64_MAX);

    // trigger bucketing
    CHECK(combo_trigger_bit(kPrimary, kRoutes) == 0);
    CHECK(combo_trigger_bit(kPrimaryTap, kRoutes) == 0);
    CHECK(combo_trigger_bit(kPrimaryHold, kRoutes) == 0);
    CHECK(combo_trigger_bit(kHeavy, kRoutes) == 1);
    CHECK(combo_trigger_bit(kSpecialAbility, kRoutes) == 2);
    CHECK(combo_trigger_bit(8 /* Block */, kRoutes) == 3);

    // table: validation, multiplication across layers, per-player 1.0 overriding non-1.0 default
    ComboHandoverTable t;
    bool any = true;
    CHECK(t.replace(nullptr, 0, &any) && !any && !t.scaling() && t.size() == 0);

    const KilnComboHandoverRule rules[] = {
        {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY | KILN_COMBO_TRIGGER_HEAVY, 0, 0.5f},
        {7, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 1.0f},  // overrides default 0.5 back to 1.0!
        {0, 0, KILN_COMBO_RULE_CLASS, 3, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.8f},
        {9, 0, KILN_COMBO_RULE_CLASS, 3, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.0f},  // 0.0 immediate hand-over
        {0, 0x1234u, KILN_COMBO_RULE_ITEM, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.5f},
    };
    CHECK(t.replace(rules, 5, &any) && any && t.scaling());
    // player 5: default 0.5 for Primary & Heavy, 1.0 for Special/Other
    CHECK(std::abs(t.factor(5, 0, 0, 0) - 0.5f) < 1e-6f);
    CHECK(std::abs(t.factor(5, 0, 0, 1) - 0.5f) < 1e-6f);
    CHECK(t.factor(5, 0, 0, 2) == 1.0f && t.factor(5, 0, 0, 3) == 1.0f);
    // player 5 with class 3 + item 0x1234 on Primary: 0.5 * 0.8 * 0.5 = 0.2
    CHECK(std::abs(t.factor(5, 3, 0x1234u, 0) - 0.2f) < 1e-6f);
    // player 7: own Primary = 1.0 overrides default 0.5; Heavy still gets default 0.5; class 3 multiplies
    CHECK(t.factor(7, 0, 0, 0) == 1.0f);
    CHECK(std::abs(t.factor(7, 0, 0, 1) - 0.5f) < 1e-6f);
    CHECK(std::abs(t.factor(7, 3, 0, 0) - 0.8f) < 1e-6f);
    // player 9 with class 3: 0.5 * 0.0 = 0.0
    CHECK(t.factor(9, 3, 0x1234u, 0) == 0.0f);
    // non-player always 1.0
    CHECK(t.factor(0, 3, 0x1234u, 0) == 1.0f && t.factor(1024, 3, 0x1234u, 0) == 1.0f);

    // refusals leave table untouched
    const KilnComboHandoverRule bad_neg = {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, -0.1f};
    const KilnComboHandoverRule bad_nan = {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, std::numeric_limits<float>::quiet_NaN()};
    const KilnComboHandoverRule bad_inf = {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, std::numeric_limits<float>::infinity()};
    const KilnComboHandoverRule bad_ent = {1024, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.5f};
    const KilnComboHandoverRule bad_cls = {0, 0, KILN_COMBO_RULE_CLASS, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.5f};
    const KilnComboHandoverRule bad_itm = {0, 0, KILN_COMBO_RULE_ITEM, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 0.5f};
    const KilnComboHandoverRule bad_trg = {0, 0, KILN_COMBO_RULE_PLAYER, 0, 0x10, 0, 0.5f};
    const KilnComboHandoverRule dup[2] = {
        {5, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY | KILN_COMBO_TRIGGER_HEAVY, 0, 0.5f},
        {5, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_HEAVY, 0, 0.7f},
    };
    CHECK(!t.replace(&bad_neg, 1, &any) && !t.replace(&bad_nan, 1, &any) && !t.replace(&bad_inf, 1, &any));
    CHECK(!t.replace(&bad_ent, 1, &any) && !t.replace(&bad_cls, 1, &any) && !t.replace(&bad_itm, 1, &any) && !t.replace(&bad_trg, 1, &any));
    CHECK(!t.replace(dup, 2, &any));
    CHECK(std::abs(t.factor(5, 0, 0, 0) - 0.5f) < 1e-6f);

    // hook body over fake actor_basics frame + FollowUp + Actor
    ItemKinds items;
    const KilnActionItemKind ik[] = {{0x1234u, KILN_ACTION_MELEE, 3, {}}};
    CHECK(items.set(ik, 1));
    Layout L{};
    L.seq_trigger = 0x18;
    L.seq_item = 0x38;
    L.fu_actor = -0x58;
    L.fu_ctx = 0x340;
    L.fu_ready = true;
    L.routes = kRoutes;

    alignas(16) uint8_t frame[0x400] = {};
    alignas(16) uint8_t fu[0x200] = {};
    alignas(16) uint8_t actor[0x200] = {};
    uintptr_t fake_ctx = 5;  // entity_of returns ctx directly
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(frame + 0x80);
    const uintptr_t actor_ptr = reinterpret_cast<uintptr_t>(actor);
    std::memcpy(frame + 0x80 - 0x58, &actor_ptr, sizeof actor_ptr);
    std::memcpy(frame + 0x80 + 0x340, &fake_ctx, sizeof fake_ctx);
    const uint16_t prim = kPrimary;
    const uint32_t sword = 0x1234u;
    std::memcpy(fu + 0x18, &prim, 2);
    std::memcpy(fu + 0x38, &sword, 4);

    ComboCounters c;
    ComboEnv env{};
    env.table = &t;
    env.items = &items;
    env.entity_of = [](uintptr_t acc) -> uint32_t { return static_cast<uint32_t>(acc); };
    env.local_player = 5;
    env.mark = Mark{kAuthority, kProgBasics, 1};

    KilnRegisters r{};
    r.rbp = rbp;
    r.rbx = reinterpret_cast<uintptr_t>(fu);
    r.rax = 500'000'000;
    follow_up_time(r, L, env, c);
    // 0.5f * 0.8f * 0.5f = 0.2f (within 1-2 ns float rounding on 500 ms)
    CHECK(std::abs(static_cast<int64_t>(r.rax) - 100'000'000) <= 2 && c.scaled.load() == 1 && c.unmarked.load() == 0);

    // fallback to Actor's usedItem when FollowUp's usedItem is 0
    const uint32_t zero = 0;
    std::memcpy(fu + 0x38, &zero, 4);
    std::memcpy(actor + 0x38, &sword, 4);
    r.rax = 500'000'000;
    follow_up_time(r, L, env, c);
    CHECK(std::abs(static_cast<int64_t>(r.rax) - 100'000'000) <= 2 && c.scaled.load() == 2);

    // prediction scales local player only
    env.mark = Mark{kPrediction, kProgBasics, 1};
    r.rax = 500'000'000;
    follow_up_time(r, L, env, c);
    CHECK(std::abs(static_cast<int64_t>(r.rax) - 100'000'000) <= 2 && c.scaled.load() == 3);
    env.local_player = 7;  // entity 5 is not local player in prediction
    r.rax = 500'000'000;
    follow_up_time(r, L, env, c);
    CHECK(static_cast<int64_t>(r.rax) == 500'000'000 && c.scaled.load() == 3);

    // unmarked run left alone and counted
    env.mark = Mark{};
    r.rax = 500'000'000;
    follow_up_time(r, L, env, c);
    CHECK(static_cast<int64_t>(r.rax) == 500'000'000 && c.unmarked.load() == 1);

    // all 1.0 clears scaling
    const KilnComboHandoverRule ones = {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 1.0f};
    CHECK(t.replace(&ones, 1, &any) && !any && !t.scaling() && t.size() == 0);
}

// The hook sits in the follow-up store of every player. Without a rule (none ever, or only factors of 1) it returns before it
// reads the mark, the frame or the follow-up (all bad addresses here): no register changes and nothing is counted.
static void combo_handover_without_a_rule() {
    ComboHandoverTable t;
    ItemKinds items;
    ComboCounters c;
    ComboEnv env{};
    env.table = &t;
    env.items = &items;
    env.entity_of = [](uintptr_t) -> uint32_t { CHECK(!"asked for the entity"); return 5; };
    env.local_player = 5;
    Layout L{};
    L.seq_trigger = 0x18;
    L.seq_item = 0x38;
    L.fu_actor = -0x58;
    L.fu_ctx = 0x340;
    L.fu_ready = true;
    L.routes = kRoutes;
    const auto untouched = [&] {
        for (const Mark mark : {Mark{}, Mark{kAuthority, kProgBasics, 1}, Mark{kPrediction, kProgBasics, 1}}) {
            env.mark = mark;
            KilnRegisters r;
            std::memset(&r, 0, sizeof r);
            r.rax = 500'000'000;
            r.rbx = r.rbp = 1;
            const KilnRegisters before = r;
            follow_up_time(r, L, env, c);
            CHECK(std::memcmp(&r, &before, sizeof r) == 0);
        }
        CHECK(c.scaled.load() == 0 && c.unmarked.load() == 0);
    };
    CHECK(!t.scaling());
    untouched();
    const KilnComboHandoverRule ones[] = {
        {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_ALL, 0, 1.0f},
        {5, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_ALL, 0, 1.0f},
    };
    bool any = true;
    CHECK(t.replace(ones, 2, &any) && !any && !t.scaling() && t.size() == 0);
    untouched();
    const KilnComboHandoverRule half = {0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_ALL, 0, 0.5f};
    CHECK(t.replace(&half, 1, &any) && any && t.scaling());
    CHECK(t.replace(nullptr, 0, &any) && !any && !t.scaling());  // the last rule went
    untouched();
}

int main() {
    rate_table();
    rate_table_cast();
    routes();
    arithmetic();
    sequence_hook();
    census();
    graph_hooks();
    bindings_capacity_and_threads();
    bow_hook();
    cast_hook();
    cast_rates_threads();
    bow_one_and_a_half();
    sampler();
    cost();
    combo_timing();
    weapon_classes();
    item_factors();
    class_parser();
    combo_read();
    combo_handover();
    combo_handover_without_a_rule();
    if (g_fail) {
        std::printf("speed: %d check(s) failed\n", g_fail);
        return 1;
    }
    std::printf("speed: all checks passed\n");
    return 0;
}
