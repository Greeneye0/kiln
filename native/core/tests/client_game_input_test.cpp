// SPDX-License-Identifier: MIT
// Host tests of kiln.client.game_input (src/services/client_game_input.cpp): the action bits of client 26430625 (decode,
// press, release), keen::Time as the game computes it, the gates' rule (menus, Kiln's UI, focus), the held item's kind
// and the bow's draw, repeat timing, the samples (held, pressed edges, freshness, sessions), the subscribers (order,
// gates, faults, unsubscribe from inside a callback, revoked owners), the stale press guard of the input message, the
// lazy install and the refusals, the holds (v2: actions released after every subscriber, the action bar's selection input
// zeroed; the action-bar capture's check and its row's reason), v3's plays (the game mapper's hold, tap and release bits,
// the weapon special, the movement stick, the action bar's selection, the results and every way a step ends, the
// unfocused opt-in, the guard over plays), the secondary attack's aim (the bit by device and item in hand, the player's
// toggle setting, every way an aim ends) and torn-free reads from other threads. Run by test-client-game-input.sh (asan,
// tsan).
#include "services/client_game_input.h"

#include "../../services/rules/tests/stubs/fake_game_types.h"

#include <atomic>
#include <cstdio>
#include <cstring>
#include <limits>
#include <string>
#include <thread>
#include <vector>

namespace gi = kiln::game_input;
namespace {
int passed = 0, failed = 0;
void check(bool ok, const char* text, const std::string& detail = "") {
    std::printf("%s %s%s%s\n", ok ? "PASS" : "FAIL", text, detail.empty() ? "" : ": ", detail.c_str());
    ok ? ++passed : ++failed;
}
std::string hex(uint64_t v) {
    char b[32];
    std::snprintf(b, sizeof b, "0x%llx", static_cast<unsigned long long>(v));
    return b;
}

std::atomic<int64_t> g_now{1'000'000'000};
int64_t fake_clock() { return g_now.load(std::memory_order_relaxed); }
void advance_ms(int64_t ms) { g_now.fetch_add(ms * 1'000'000, std::memory_order_relaxed); }

// client 26430625's keen::ecs::PlayerInputType numbers (sigdb client.game_input)
constexpr gi::Bits kBits{0, 1, 2, 3, 5, 6, 7, 30, 31, 32, 50, 51, 52, 55, 53};
constexpr uint64_t B(int n) { return uint64_t{1} << n; }
constexpr uint32_t A(int a) { return 1u << a; }
enum { P = KILN_GAME_ACTION_PRIMARY_ATTACK, S = KILN_GAME_ACTION_SECONDARY_ATTACK, BL = KILN_GAME_ACTION_BLOCK,
       DO = KILN_GAME_ACTION_DODGE, JU = KILN_GAME_ACTION_JUMP, IN = KILN_GAME_ACTION_INTERACT,
       SN = KILN_GAME_ACTION_SNEAK, SPR = KILN_GAME_ACTION_SPRINT, SP = KILN_GAME_ACTION_SPECIAL,
       SB = KILN_GAME_ACTION_SECONDARY_BUTTON };

gi::Layout layout() {
    gi::Layout l{};
    l.digital = 936;   // client/cpi.digital
    l.play = 0x3da8;   // client/input.play
    l.held = 0x14f68;  // client/play.held_item
    l.step = 0xe17e9c;
    l.period = 0xe17e80;
    l.actionbar = 0x5a4;  // client/cpi.actionbar_selection (keen::ecs::SelectionInput: isAbsolute, selection)
    gi::make_layout(kBits, &l);
    return l;
}

// ---- the game: a record, an input object with its play state, a world with its period; fakes for the rest ----
struct FakeGame {
    std::vector<uint8_t> record = std::vector<uint8_t>(1536);
    std::vector<uint8_t> input = std::vector<uint8_t>(0x3db0);
    std::vector<uint8_t> play = std::vector<uint8_t>(0x14f70);
    std::vector<uint8_t> world = std::vector<uint8_t>(0x10);  // only the period is read, at world + period
    uintptr_t rec() const { return reinterpret_cast<uintptr_t>(record.data()); }
    uintptr_t in() const { return reinterpret_cast<uintptr_t>(input.data()); }
    uintptr_t w() const { return reinterpret_cast<uintptr_t>(world.data()) - 0xe17e80; }
    uint64_t digital() const { uint64_t v; std::memcpy(&v, record.data() + 936, 8); return v; }
    void set_digital(uint64_t v) { std::memcpy(record.data() + 936, &v, 8); }
    void hold(uint32_t item) { std::memcpy(play.data() + 0x14f68, &item, 4); }
    // the action bar's selection input as the game's input sample left it: {isAbsolute, selection}
    void select(uint8_t absolute, int8_t selection) { record[0x5a4] = absolute; record[0x5a5] = static_cast<uint8_t>(selection); }
    bool selection_zero() const { return record[0x5a4] == 0 && record[0x5a5] == 0; }
    FakeGame() {
        const uintptr_t p = reinterpret_cast<uintptr_t>(play.data());
        std::memcpy(input.data() + 0x3da8, &p, sizeof p);
        const int64_t period = 16'666'666;  // keen::Time ns per client step
        std::memcpy(world.data(), &period, 8);
    }
};
FakeGame* g_game = nullptr;
std::atomic<bool> g_read_fault{false}, g_write_fault{false};
int g_writes = 0;
uintptr_t g_watch_read = 0;  // reads of this address are counted
int g_watched_reads = 0;
bool fake_read(void* dst, uintptr_t src, size_t n) {
    if (g_read_fault || !src) return false;
    if (src == g_watch_read) ++g_watched_reads;
    std::memcpy(dst, reinterpret_cast<const void*>(src), n);
    return true;
}
uintptr_t g_write_fault_at = 0;  // only a write to this address fails
bool fake_write(uintptr_t dst, const void* src, size_t n) {
    if (g_write_fault || !dst || dst == g_write_fault_at) return false;
    std::memcpy(reinterpret_cast<void*>(dst), src, n);
    ++g_writes;
    return true;
}
gi::Ranged g_ranged{};
bool fake_ranged(uintptr_t, KilnEntity, gi::Ranged* out) {
    if (!g_ranged.present) return false;
    *out = g_ranged;
    return true;
}
int g_item_asks = 0;
bool g_items_loading = false;  // nothing knows an item yet
bool fake_item(uint32_t id, gi::ItemFacts* out) {
    ++g_item_asks;
    if (g_items_loading) return false;
    switch (id) {
        case 100: *out = {true, gi::kSlotMelee, false, 0}; return true;   // Weapon_T1_1H_Sword
        case 200: *out = {true, gi::kSlotTool, false, 0}; return true;    // Tool_T1_Axe
        case 300: *out = {true, gi::kSlotRanged, true, 0}; return true;   // Weapon_T1_2H_Bow
        case 400: *out = {true, gi::kSlotRanged, false, 0}; return true;  // Weapon_T1_2H_Staff
        case 500: *out = {true, 4, false, 0}; return true;                // a wand: MidRangeWeapon
        case 600: *out = {true, 7, false, 0}; return true;                // a spell
        default: return false;
    }
}
bool fault_call = false;
bool fake_call(KilnGameInputFn fn, KilnGameInputSample* s, void* user) {
    if (fault_call) return false;
    fn(s, user);
    return true;
}
bool fake_cond(KilnGameInputCondFn fn, const KilnGameInputSample* s, void* user, bool* out) {
    if (fault_call) return false;
    *out = fn(s, user);
    return true;
}
bool fake_decided(KilnGameInputTapHoldFn fn, uint32_t decision, const KilnGameInputSample* s, void* user) {
    if (fault_call) return false;
    fn(decision, s, user);
    return true;
}
const gi::Game kGame{&fake_read, &fake_write, &fake_ranged, &fake_item, &fake_call, &fake_cond, &fake_decided};

constexpr KilnEntity kPlayer = 4242;
constexpr KilnOwner kOwner = 77, kOther = 78;
uint32_t g_version = 100;
void visit(uint32_t session = 3) { gi::observe({g_game->rec(), g_game->in(), g_game->w(), kPlayer, session, ++g_version}, kGame); }

// ---- env and installer ----
std::atomic<uint32_t> g_live{3};
bool g_revoked = false;
bool alive(KilnOwner o) { return !(g_revoked && o == kOwner); }
gi::Env client() { return {true, true, g_live.load(), &alive}; }
int g_installs = 0;
gi::Install g_install_result = gi::Install::Bound;
gi::Install installer(gi::Layout* l, const char** why) {
    ++g_installs;
    if (g_install_result != gi::Install::Bound) {
        *why = "refused in a test";
        return g_install_result;
    }
    *l = layout();
    return gi::Install::Bound;
}
const gi::GateFacts kOpen{true, true, gi::kHudInGame, false, true};

void fresh() {
    gi::reset_for_tests();
    gi::set_clock_for_tests(&fake_clock);
    g_installs = 0;
    g_install_result = gi::Install::Bound;
    g_live = 3;
    g_revoked = false;
    g_read_fault = g_write_fault = false;
    g_write_fault_at = 0;
    fault_call = false;
    g_ranged = {};
    g_writes = 0;
    g_item_asks = 0;
    g_items_loading = false;
    static FakeGame game;
    game = FakeGame{};
    g_game = &game;
}
void bound() {
    fresh();
    gi::set_installer(&installer);
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);  // installs
    gi::publish_gate(kOpen);
}

// ---- subscribers ----
struct Seen {
    std::vector<KilnGameInputSample> samples;
    uint32_t press = 0, release = 0;
    KilnHandle self = 0;
    bool unsubscribe_self = false;
    std::vector<int>* order = nullptr;
    int tag = 0;
};
void KILN_CALL on_sample(KilnGameInputSample* s, void* user) {
    auto* seen = static_cast<Seen*>(user);
    seen->samples.push_back(*s);
    if (seen->order) seen->order->push_back(seen->tag);
    // as Kiln.GameInputSample's Press and Release do: the later call wins
    s->press |= seen->press;
    s->release &= ~seen->press;
    s->release |= seen->release;
    s->press &= ~seen->release;
    if (seen->unsubscribe_self) gi::unsubscribe(seen->self);
}
std::atomic<bool> g_cond{true};
bool KILN_CALL cond(const KilnGameInputSample*, void*) { return g_cond.load(); }

void test_bits() {
    const gi::Layout l = layout();
    check(gi::decode(l, 0) == 0, "decode: nothing held");
    check(gi::decode(l, B(0)) == A(P) && gi::decode(l, B(51)) == A(P) && gi::decode(l, B(52)) == A(P),
          "decode: MainhandAction, RangedCombatShoot or its tap is the primary attack");
    check(gi::decode(l, B(1) | B(2) | B(3)) == 0, "decode: tap, hold and release alone are not the primary held");
    check(gi::decode(l, B(50)) == A(S), "decode: RangedCombatArm is the secondary attack (aim)");
    check(gi::decode(l, B(30)) == A(BL) && gi::decode(l, B(31)) == A(DO) && gi::decode(l, B(32)) == A(JU),
          "decode: Block, Evade (dodge), Jump");
    check(gi::decode(l, B(5)) == A(IN) && gi::decode(l, B(6) | B(7)) == 0, "decode: ContextualAction is interact");
    check(gi::decode(l, B(4) | B(40) | B(54)) == 0, "decode: building, undo and walk bits are no action");
    const uint64_t all = ~uint64_t{0} >> 8;
    check(gi::decode(l, all) == (A(P) | A(S) | A(BL) | A(DO) | A(JU) | A(IN) | A(SN) | A(SPR)), "decode: every action");

    // a held physical primary past the hold threshold: down + hold; Press keeps it down without the hold
    check(gi::apply(l, B(0) | B(2) | B(54), A(P), 0) == (B(0) | B(51) | B(52) | B(54)),
          "press: the primary's family cleared, its down bits set, other bits kept", hex(gi::apply(l, B(0) | B(2), A(P), 0)));
    check(gi::apply(l, B(0) | B(1) | B(2) | B(3) | B(51) | B(52) | B(54), 0, A(P)) == B(54),
          "release: the primary's whole family cleared, other bits kept");
    check(gi::apply(l, B(5) | B(7), 0, A(IN)) == 0 && gi::apply(l, B(7), A(IN), 0) == B(5), "interact: family 5-7, down 5");
    check(gi::apply(l, 0, A(BL) | A(JU), A(DO)) == (B(30) | B(32)), "press and release of several actions");
    check(gi::apply(l, B(31), 0, 0) == B(31), "no answer: the word as it was");
    // since 0.2.0-dev.32.37: SNEAK is the game's Sneak bit alone (character flight's flight key sinks with it)
    check(gi::decode(l, B(55)) == A(SN) && gi::apply(l, 0, A(SN), 0) == B(55) && gi::apply(l, B(55) | B(32), 0, A(SN)) == B(32),
          "sneak: down and family are Sneak (55), nothing else");
    check(KILN_GAME_ACTION_SNEAK == 6, "sneak is appended (6)");
    // since 0.2.0-dev.33.4: SPRINT is the game's Sprint bit alone (character flight's fast key, with a build tool out)
    check(gi::decode(l, B(53)) == A(SPR) && gi::apply(l, 0, A(SPR), 0) == B(53) &&
              gi::apply(l, B(53) | B(55), 0, A(SPR)) == B(55) && gi::apply(l, B(53), A(SN), 0) == (B(53) | B(55)),
          "sprint: down and family are Sprint (53), nothing else; sneak and sprint press and release apart");
    check(KILN_GAME_ACTION_SPRINT == 7 && KILN_GAME_ACTION_SPECIAL == 8 && KILN_GAME_ACTION_GLIDE == 9 &&
              KILN_GAME_ACTION_SECONDARY_BUTTON == 10 && KILN_GAME_ACTION_COUNT == 11,
          "sprint (7), special (8), glide (9) and the second button (10) are appended, the count follows");
    gi::Bits bad = kBits;
    bad.jump = 64;
    gi::Layout x{};
    check(!gi::make_layout(bad, &x), "make_layout refuses a bit above 63");
}

void test_time() {
    constexpr int64_t inf = std::numeric_limits<int64_t>::max(), ninf = std::numeric_limits<int64_t>::min();
    check(gi::world_time(0, 16'666'666) == 0, "world time: step 0 is 0");
    check(gi::world_time(60, 16'666'666) == 999'999'960, "world time: step x period");
    check(gi::world_time(5, inf) == inf && gi::world_time(5, ninf) == ninf, "world time: an infinite period itself");
    check(gi::elapsed(1000, 400) == 600, "elapsed: now - start");
    check(gi::elapsed(inf, inf) == 0 && gi::elapsed(inf, 5) == inf, "elapsed: now +inf");
    check(gi::elapsed(ninf, ninf) == 0 && gi::elapsed(ninf, 5) == ninf, "elapsed: now -inf");
    check(gi::elapsed(5, inf) == ninf && gi::elapsed(5, ninf) == inf, "elapsed: start infinite");
}

void test_gates() {
    check(gi::gate_reason(kOpen) == KILN_GAME_INPUT_GATE_OPEN, "gate: in game, HUD, no Kiln UI, focused: open");
    check(gi::gate_reason({false, true, 1, false, true}) == KILN_GAME_INPUT_GATE_UNKNOWN, "gate: no kiln.ui screen state");
    check(gi::gate_reason({true, false, 1, false, true}) == KILN_GAME_INPUT_GATE_NOT_PLAYING, "gate: not playing");
    check(gi::gate_reason({true, true, 1, true, true}) == KILN_GAME_INPUT_GATE_KILN_UI, "gate: Kiln's menu or window");
    const uint8_t menus[] = {2, 3, 4, 5, 9, 22, 26, 43, 51, 0};  // system menu, settings, tabs, map, backpack, chest,
                                                                 // dialog, text chat, no UI, none
    bool all = true;
    for (uint8_t h : menus) all = all && gi::gate_reason({true, true, h, false, true}) == KILN_GAME_INPUT_GATE_GAME_MENU;
    check(all, "gate: every game screen but the in-game HUD (menus, map, inventory, chat) closes it");
    check(gi::gate_reason({true, true, 1, false, false}) == KILN_GAME_INPUT_GATE_UNFOCUSED, "gate: unfocused");
    check(gi::gate_reason({true, true, 4, true, false}) == KILN_GAME_INPUT_GATE_KILN_UI, "gate: Kiln's UI is named first");
}

void test_kind() {
    const gi::ItemFacts sword{true, gi::kSlotMelee, false, 0}, axe{true, gi::kSlotTool, false, 0},
        bow{true, gi::kSlotRanged, true, 0}, staff{true, gi::kSlotRanged, false, 0}, wand{true, 4, false, 0};
    const gi::Ranged none{};
    check(gi::held_kind(100, sword, none) == KILN_GAME_HELD_MELEE, "kind: a MeleeWeapon is melee");
    check(gi::held_kind(200, axe, none) == KILN_GAME_HELD_TOOL, "kind: a Tool (an axe) is tool");
    // Pickaxes sit in BuildTool (Tool_T1_Pickaxe_Scrap_Grassland: HasPIDE, IsTerraformer, IsSalvageable;
    // docs/re/actionspeed-audit.md finding 2), next to the Construction Hammer and blueprints (no item entity) and the
    // water containers (an item entity, no terraformer)
    const uint32_t salvageable = 1u << 9;  // any other flag: only HasPIDE and IsTerraformer decide
    const gi::ItemFacts pickaxe{true, gi::kSlotBuildTool, false, gi::kFlagHasPide | gi::kFlagTerraformer | salvageable},
        hammer{true, gi::kSlotBuildTool, false, 0}, water{true, gi::kSlotBuildTool, false, gi::kFlagHasPide},
        shape{true, gi::kSlotBuildTool, false, gi::kFlagTerraformer};
    check(gi::held_kind(700, pickaxe, none) == KILN_GAME_HELD_TOOL, "kind: a pickaxe (BuildTool gear that digs) is tool");
    check(gi::held_kind(701, hammer, none) == KILN_GAME_HELD_NONE, "kind: the Construction Hammer (BuildTool) is none");
    check(gi::held_kind(702, water, none) == KILN_GAME_HELD_NONE, "kind: a water container (BuildTool, no digging) is none");
    check(gi::held_kind(703, shape, none) == KILN_GAME_HELD_NONE, "kind: a BuildTool without an item entity is none");
    check(gi::held_kind(500, wand, none) == KILN_GAME_HELD_NONE, "kind: a wand (MidRangeWeapon) is none");
    check(gi::held_kind(0, sword, none) == KILN_GAME_HELD_NONE && gi::held_kind(9, gi::ItemFacts{}, none) == KILN_GAME_HELD_NONE,
          "kind: no item, or one the catalog does not know");
    check(gi::held_kind(300, bow, none) == KILN_GAME_HELD_BOW, "kind: a RangeWeapon named Bow, before the game's state has it");
    check(gi::held_kind(400, staff, none) == KILN_GAME_HELD_NONE, "kind: a staff before the game's state has it");
    const gi::Ranged as_bow{true, 1, gi::kWeaponBow, 1'000'000'000, 0, 400}, as_staff{true, 1, 1, 0, 0, 300};
    check(gi::held_kind(400, staff, as_bow) == KILN_GAME_HELD_BOW, "kind: the game's ranged state says bow for this item");
    check(gi::held_kind(300, bow, as_staff) == KILN_GAME_HELD_NONE,
          "kind: the game's ranged state says staff for this item (its word beats the name)");
    check(gi::held_kind(300, bow, as_bow) == KILN_GAME_HELD_BOW, "kind: the state of another item: the name decides");

    gi::Ranged draw{true, gi::kRangedAimAndCharge, gi::kWeaponBow, 800'000'000, 1'000'000'000, 300};
    check(!gi::bow_drawn(KILN_GAME_HELD_BOW, 300, draw, 1'799'999'999), "bow: not drawn before the charge duration");
    check(gi::bow_drawn(KILN_GAME_HELD_BOW, 300, draw, 1'800'000'000), "bow: drawn at the charge duration (the game's >=)");
    gi::Ranged aim = draw;
    aim.state = 1;  // Aim, no charge
    check(!gi::bow_drawn(KILN_GAME_HELD_BOW, 300, aim, 9'000'000'000), "bow: aiming without a draw is not drawn");
    check(!gi::bow_drawn(KILN_GAME_HELD_BOW, 301, draw, 9'000'000'000), "bow: the state of another item is not drawn");
    check(!gi::bow_drawn(KILN_GAME_HELD_MELEE, 300, draw, 9'000'000'000), "bow: only with a bow held");
    draw.charge = std::numeric_limits<int64_t>::max();
    check(!gi::bow_drawn(KILN_GAME_HELD_BOW, 300, draw, 9'000'000'000), "bow: an infinite charge never draws");
}

void test_repeat_timing() {
    gi::RepeatState r;
    using St = gi::Step;
    check(gi::repeat_step(r, true, 1000, 100) == St::Press, "repeat: the first active sample presses");
    check(gi::repeat_step(r, true, 1016, 100) == St::Release, "repeat: the next sample releases");
    check(gi::repeat_step(r, true, 1033, 100) == St::Release && gi::repeat_step(r, true, 1099, 100) == St::Release,
          "repeat: released until the interval since the press");
    check(gi::repeat_step(r, true, 1100, 100) == St::Press, "repeat: pressed again at the interval");
    check(gi::repeat_step(r, true, 1116, 100) == St::Release, "repeat: and released after one sample");
    check(gi::repeat_step(r, false, 1133, 100) == St::None && r.phase == gi::Phase::Idle,
          "repeat: inactive writes nothing and starts over");
    check(gi::repeat_step(r, true, 1150, 100) == St::Press, "repeat: active again presses at once");
    // 60 Hz samples for one second at 100 ms: a press every 100 ms (the sample at or after it), never two in a row
    gi::RepeatState q;
    int presses = 0;
    bool two = false;
    St prev = St::None;
    for (int i = 0; i < 60; ++i) {
        const St s = gi::repeat_step(q, true, static_cast<uint64_t>(i * 1000 / 60), 100);
        presses += s == St::Press;
        two = two || (s == St::Press && prev == St::Press);
        prev = s;
    }
    check(presses == 10 && !two, "repeat: 10 presses a second at 100 ms, each followed by a release",
          std::to_string(presses));
}

void test_refusals() {
    fresh();
    KilnGameInputSample s{};
    s.size = sizeof s;
    KilnHandle h = 9;
    Seen seen;
    check(gi::last({false, true, 3, nullptr}, &s, nullptr) == KILN_ERR_UNAVAILABLE &&
              gi::subscribe({false, true, 3, nullptr}, kOwner, &on_sample, &seen, &h) == KILN_ERR_UNAVAILABLE && h == 0,
          "a dedicated server: unavailable");
    check(gi::last({true, false, 3, nullptr}, &s, nullptr) == KILN_ERR_UNAVAILABLE, "safe idle: unavailable");
    check(gi::last(client(), &s, nullptr) == KILN_ERR_UNAVAILABLE, "no installer (an unresolved build): unavailable");
    const char* why = nullptr;
    check(!gi::usable(&why, nullptr) && why && std::string(why).find("client.game_input") != std::string::npos,
          "usable says the build has no sites", why ? why : "");
    gi::set_installer(&installer);
    KilnGameInputSample shortish{};
    shortish.size = sizeof shortish - 8;
    check(gi::last(client(), &shortish, nullptr) == KILN_ERR_INVALID_ARGUMENT && gi::last(client(), nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "last: a short or null sample");
    check(gi::subscribe(client(), 0, &on_sample, &seen, &h) == KILN_ERR_INVALID_ARGUMENT, "subscribe: owner 0");
    check(gi::subscribe(client(), kOwner, nullptr, &seen, &h) == KILN_ERR_INVALID_ARGUMENT, "subscribe: no fn");
    check(gi::repeat(client(), kOwner, KILN_GAME_ACTION_COUNT, 100, nullptr, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT,
          "repeat: an unknown action");
    g_revoked = true;
    check(gi::subscribe(client(), kOwner, &on_sample, &seen, &h) == KILN_ERR_REVOKED, "subscribe: a revoked owner");
    g_revoked = false;
    check(g_installs == 0, "no refusal installs the hooks");
}

void test_install() {
    fresh();
    gi::set_installer(&installer);
    bool installed = true;
    check(gi::usable(nullptr, &installed) && !installed, "ready: usable, not installed");
    g_install_result = gi::Install::Again;
    KilnGameInputSample s{};
    s.size = sizeof s;
    uint32_t reason = 9;
    check(gi::last(client(), &s, &reason) == KILN_OK && reason == KILN_GAME_INPUT_REASON_NO_SAMPLE && g_installs == 1,
          "a refused install (threads not checked): last answers NO_SAMPLE");
    KilnHandle h = 0;
    Seen seen;
    check(gi::subscribe(client(), kOwner, &on_sample, &seen, &h) == KILN_ERR_UNAVAILABLE && g_installs == 1,
          "a second use within a second waits (unavailable, no attempt)");
    advance_ms(1001);
    g_install_result = gi::Install::Bound;
    check(gi::subscribe(client(), kOwner, &on_sample, &seen, &h) == KILN_OK && h && g_installs == 2,
          "a later use installs and subscribes");
    check(gi::usable(nullptr, &installed) && installed, "installed");
    check(gi::last(client(), &s, &reason) == KILN_OK && g_installs == 2, "installed once");

    fresh();
    gi::set_installer(&installer);
    g_install_result = gi::Install::Failed;
    check(gi::last(client(), &s, &reason) == KILN_ERR_UNAVAILABLE && gi::install_failed(), "a failed install is final");
    const char* why = nullptr;
    check(!gi::usable(&why, nullptr) && why && std::string(why) == "refused in a test", "its reason stands", why ? why : "");
    advance_ms(5000);
    check(gi::last(client(), &s, &reason) == KILN_ERR_UNAVAILABLE && g_installs == 1, "and is not tried again");
}

void test_samples() {
    bound();
    KilnGameInputSample s{};
    s.size = sizeof s;
    uint32_t reason = 9;
    check(gi::last(client(), &s, &reason) == KILN_OK && reason == KILN_GAME_INPUT_REASON_NO_SAMPLE && s.sequence == 0,
          "no sample before the first visit");
    g_game->set_digital(B(0) | B(56));
    g_game->hold(100);
    visit();
    check(gi::last(client(), &s, &reason) == KILN_OK && reason == KILN_GAME_INPUT_REASON_NONE, "a fresh sample");
    check(s.player == kPlayer && s.client_session == 3 && s.step == g_version && s.sequence == 1, "its player, session, step");
    check(s.held == A(P) && s.pressed == A(P) && s.digital == (B(0) | B(56)), "held and pressed at the first sample");
    check(s.held_kind == KILN_GAME_HELD_MELEE && s.held_item == 100 && s.flags == 0, "the held sword is melee");
    check(s.gate == KILN_GAME_INPUT_GATE_OPEN, "the gate of the sample");
    visit();
    gi::last(client(), &s, &reason);
    check(s.held == A(P) && s.pressed == 0, "still held: not pressed again");
    g_game->set_digital(B(0) | B(30));
    visit();
    gi::last(client(), &s, &reason);
    check(s.held == (A(P) | A(BL)) && s.pressed == A(BL), "block went down");
    check(g_item_asks == 1, "the catalog is asked once per held item", std::to_string(g_item_asks));
    g_game->hold(300);
    g_ranged = {true, gi::kRangedAimAndCharge, gi::kWeaponBow, 500'000'000, 0, 300};
    g_version = 99;  // the client world's step: 100 at the visit -> 100 x 16.67 ms = 1.67 s since a draw at 0
    visit();
    gi::last(client(), &s, &reason);
    check(s.held_kind == KILN_GAME_HELD_BOW && (s.flags & KILN_GAME_INPUT_BOW_DRAWN), "a bow drawn past its charge");
    g_ranged.start = 1'200'000'000;
    visit();
    gi::last(client(), &s, &reason);
    check(s.held_kind == KILN_GAME_HELD_BOW && !(s.flags & KILN_GAME_INPUT_BOW_DRAWN), "a bow still charging");
    advance_ms(251);
    gi::last(client(), &s, &reason);
    check(reason == KILN_GAME_INPUT_REASON_STALE && s.age_ns == 251'000'000, "older than 250 ms: STALE");
    g_live = 4;
    gi::last(client(), &s, &reason);
    check(reason == KILN_GAME_INPUT_REASON_NO_SAMPLE, "another live session: no sample");
    g_live = 3;
    gi::session_ended(3);
    gi::last(client(), &s, &reason);
    check(reason == KILN_GAME_INPUT_REASON_NO_SAMPLE, "after the session's STOPPING: no sample");
    g_live = 5;
    g_game->set_digital(B(0));
    visit(5);
    gi::last(client(), &s, &reason);
    check(reason == KILN_GAME_INPUT_REASON_NONE && s.pressed == A(P), "a new session: the first sample presses again");
    g_read_fault = true;
    const uint64_t faults = gi::stats().faults;
    visit(5);
    g_read_fault = false;
    check(gi::stats().faults == faults + 1, "a faulted read skips the sample");
}

void test_subscribers() {
    bound();
    Seen a, b;
    std::vector<int> order;
    a.order = b.order = &order;
    a.tag = 1;
    b.tag = 2;
    KilnHandle ha = 0, hb = 0;
    gi::subscribe(client(), kOwner, &on_sample, &a, &ha);
    gi::subscribe(client(), kOther, &on_sample, &b, &hb);
    g_game->set_digital(B(56));
    visit();
    check(order == std::vector<int>{1, 2}, "subscribers are asked in order");
    check(a.samples.size() == 1 && a.samples[0].held == 0 && a.samples[0].press == 0, "they see the game's sample");
    check(g_game->digital() == B(56) && g_writes == 0, "no answer writes nothing");

    a.press = A(P);
    visit();
    check(g_game->digital() == (B(0) | B(51) | B(52) | B(56)), "a press is written", hex(g_game->digital()));
    check(b.samples.back().press == A(P), "a later subscriber sees the earlier answer");
    b.release = A(P);
    visit();
    check(g_game->digital() == B(56), "the later answer wins (release after press)");
    a.press = b.release = 0;

    g_game->set_digital(B(0) | B(2));
    b.release = A(P);
    visit();
    check(g_game->digital() == 0, "a held primary (with its hold) released for the sample");
    check(b.samples.back().held == A(P), "IsHeld is the game's sample, before any answer");
    b.release = 0;

    // closed gates: nobody asked, nothing written
    const uint8_t closing[] = {4, 5, 43};
    for (uint8_t hud : closing) {
        gi::publish_gate({true, true, hud, false, true});
        const size_t n = a.samples.size();
        a.press = A(JU);
        g_game->set_digital(0);
        visit();
        check(a.samples.size() == n && g_game->digital() == 0, ("a game screen closes the gate: hud " + std::to_string(hud)).c_str());
    }
    gi::publish_gate({true, true, 1, true, true});
    size_t n = a.samples.size();
    visit();
    check(a.samples.size() == n && g_game->digital() == 0, "Kiln's UI closes the gate");
    gi::publish_gate({true, true, 1, false, false});
    visit();
    check(a.samples.size() == n && g_game->digital() == 0, "an unfocused window closes the gate");
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    check(s.gate == KILN_GAME_INPUT_GATE_UNFOCUSED, "the sample still reads, with its gate");
    gi::publish_gate(kOpen);
    visit();
    check(a.samples.size() == n + 1 && g_game->digital() == B(32), "open again: asked and written");
    a.press = 0;

    // unsubscribe from inside the callback, a fault, a revoked owner
    b.self = hb;
    b.unsubscribe_self = true;
    visit();
    n = b.samples.size();
    visit();
    check(b.samples.size() == n && gi::subscriptions_for_tests() == 1, "unsubscribe from inside its call ends it");
    check(gi::unsubscribe(hb) == KILN_ERR_NOT_FOUND, "a second unsubscribe: not found");
    fault_call = true;
    visit();
    fault_call = false;
    check(gi::subscriptions_for_tests() == 0 && gi::stats().sub_faults == 1, "a faulting subscriber is removed");
    KilnHandle hc = 0;
    gi::subscribe(client(), kOwner, &on_sample, &a, &hc);
    gi::owner_gone(kOwner);
    check(gi::subscriptions_for_tests() == 0, "a revoked owner's subscriptions end");
    KilnHandle many[gi::kMaxSubscriptions] = {};
    KilnResult rc = KILN_OK;
    for (auto& m : many) rc = rc == KILN_OK ? gi::subscribe(client(), kOwner, &on_sample, &a, &m) : rc;
    KilnHandle extra = 0;
    check(rc == KILN_OK && gi::subscribe(client(), kOwner, &on_sample, &a, &extra) == KILN_ERR_BUFFER_TOO_SMALL,
          "64 subscriptions at most");
    for (auto m : many) gi::unsubscribe(m);
}

void test_repeat_through_samples() {
    bound();
    KilnHandle h = 0;
    check(gi::repeat(client(), kOwner, P, 10, nullptr, nullptr, &h) == KILN_OK && h, "repeat subscribes");
    // the player holds the primary (its hold bit already set by the game): press, then releases, then a press at 50 ms
    std::string got;
    for (int i = 0; i < 8; ++i) {
        g_game->set_digital(B(0) | B(2));
        visit();
        const uint64_t d = g_game->digital();
        got += d == (B(0) | B(51) | B(52)) ? 'P' : d == 0 ? 'r' : '?';
        advance_ms(17);
    }
    check(got == "PrrPrrPr", "held: press, release until 50 ms (the least interval), press again", got);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "let go: the repeat writes nothing");
    gi::unsubscribe(h);

    g_cond = true;
    gi::repeat(client(), kOwner, BL, 100, &cond, nullptr, &h);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(30), "a condition repeats an action that is not held");
    g_cond = false;
    g_game->set_digital(0);  // the game's writer rewrites the word at every sample
    visit();
    check(g_game->digital() == 0, "a false condition writes nothing");
    g_cond = true;
    gi::publish_gate({true, true, 5, false, true});
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "a closed gate writes nothing");
    gi::publish_gate(kOpen);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(30), "open again: starts over with a press");
    gi::unsubscribe(h);
}

void test_guard() {
    bound();
    Seen a;
    a.press = A(P);
    KilnHandle h = 0;
    gi::subscribe(client(), kOwner, &on_sample, &a, &h);
    g_game->set_digital(B(56));
    visit();
    const uint32_t v = g_version;
    const uint64_t pressed = B(0) | B(51) | B(52) | B(56);
    check(g_game->digital() == pressed, "a synthetic press");
    gi::message(g_game->rec(), kPlayer, v, 3, kGame);
    check(g_game->digital() == pressed, "the message of the sample itself sends the press");
    gi::message(g_game->rec(), kPlayer, v + 1, 3, kGame);
    check(g_game->digital() == B(56) && gi::stats().cleared == 1,
          "a skipped writer: the next message's step clears Kiln's bits only", hex(g_game->digital()));
    g_game->set_digital(pressed);
    gi::message(g_game->rec(), kPlayer, v + 2, 3, kGame);
    check(g_game->digital() == pressed && gi::stats().cleared == 1, "once: the record is the game's after that");

    // the game's own press of the same bits is never cleared: the sample already had them
    g_game->set_digital(B(0) | B(51) | B(52));
    visit();
    gi::message(g_game->rec(), kPlayer, g_version + 1, 3, kGame);
    check(g_game->digital() == (B(0) | B(51) | B(52)), "bits the game sampled itself are not Kiln's");

    struct Case { const char* text; uintptr_t record; KilnEntity entity; uint32_t session; uint64_t change; };
    std::vector<uint8_t> other(1536);
    const Case cases[] = {
        {"another record: untouched", reinterpret_cast<uintptr_t>(other.data()), kPlayer, 3, 0},
        {"another entity: untouched", 0, kPlayer + 1, 3, 0},
        {"another session: untouched", 0, kPlayer, 4, 0},
        {"the word changed since: untouched", 0, kPlayer, 3, B(31)},
    };
    for (const Case& c : cases) {
        g_game->set_digital(B(56));
        visit();
        const uint64_t w = g_game->digital() | c.change;
        g_game->set_digital(w);
        gi::message(c.record ? c.record : g_game->rec(), c.entity, g_version + 1, c.session, kGame);
        check(g_game->digital() == w, c.text, hex(g_game->digital()));
    }
    // a new visit replaces the guard: its own sample is the game's
    g_game->set_digital(B(56));
    visit();
    a.press = 0;
    g_game->set_digital(B(0));
    visit();
    gi::message(g_game->rec(), kPlayer, g_version + 1, 3, kGame);
    check(g_game->digital() == B(0), "a visit without a press leaves nothing to clear");
    gi::unsubscribe(h);
}

// v2 holds: what a hold keeps from the game at every open sample (kiln_client_game_input.h "Holds")
KilnGameInputHold hold_of(uint32_t flags, uint32_t release) { return {sizeof(KilnGameInputHold), flags, release, 0}; }

void test_actionbar_layout() {
    const char* why = nullptr;
    // client 26430625: the fill's call and the writer's read both 0x5a4, its value byte 0x5a5; the reflection agrees
    check(gi::actionbar_layout(0x5a4, 0x5a5, 0x5a4, 2, 1536, &why) == 0x5a4, "action bar: the capture equals the reflection");
    check(gi::actionbar_layout(0x5ac, 0x5ad, 0x5ac, 2, 1544, &why) == 0x5ac, "action bar: 27054636 and later (0x5ac)");
    struct Case { const char* text; int64_t sel, val; uint64_t refl; uint32_t size, record; const char* has; };
    const Case cases[] = {
        {"no capture", 0, 1, 0x5a4, 2, 1536, "client.actionbar_input"},
        {"a capture outside any record", 0x10000, 0x10001, 0x10000, 2, 1536, "client.actionbar_input"},
        {"the value byte is not the next one", 0x5a4, 0x5a6, 0x5a4, 2, 1536, "value"},
        {"no reflected field", 0x5a4, 0x5a5, 0, 2, 1536, "actionbarSelection"},
        {"the reflection elsewhere", 0x5a4, 0x5a5, 0x5ac, 2, 1536, "actionbarSelection"},
        {"a SelectionInput that is not 2 bytes", 0x5a4, 0x5a5, 0x5a4, 4, 1536, "SelectionInput"},
        {"past the reflected record", 0x5a4, 0x5a5, 0x5a4, 2, 0x5a5, "ClientPlayerInput"},
        {"no reflected record", 0x5a4, 0x5a5, 0x5a4, 2, 0, "ClientPlayerInput"},
    };
    for (const Case& c : cases) {
        why = nullptr;
        const uint32_t got = gi::actionbar_layout(c.sel, c.val, c.refl, c.size, c.record, &why);
        check(got == 0 && why && std::string(why).find(c.has) != std::string::npos,
              (std::string("action bar refused: ") + c.text).c_str(), why ? why : "(no reason)");
    }
}

void test_hold_refusals() {
    fresh();
    KilnHandle h = 9;
    KilnGameInputHold ok = hold_of(0, A(P));
    check(gi::hold({false, true, 3, nullptr}, kOwner, &ok, &h) == KILN_ERR_UNAVAILABLE && h == 0, "hold: a dedicated server");
    check(gi::hold(client(), kOwner, &ok, &h) == KILN_ERR_UNAVAILABLE, "hold: no installer (an unresolved build)");
    gi::set_installer(&installer);
    KilnGameInputHold shortish = ok;
    shortish.size = sizeof shortish - 4;
    KilnGameInputHold flag = hold_of(2, 0), action = hold_of(0, 1u << KILN_GAME_ACTION_COUNT), reserved = ok, none = hold_of(0, 0);
    reserved.reserved = 1;
    check(gi::hold(client(), kOwner, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT &&
              gi::hold(client(), kOwner, &ok, nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "hold: a null hold or out");
    check(gi::hold(client(), kOwner, &shortish, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: a short struct");
    check(gi::hold(client(), kOwner, &flag, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: an unknown flag");
    check(gi::hold(client(), kOwner, &action, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: an unknown action");
    check(gi::hold(client(), kOwner, &reserved, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: reserved not 0");
    check(gi::hold(client(), kOwner, &none, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: nothing to hold");
    check(gi::hold(client(), 0, &ok, &h) == KILN_ERR_INVALID_ARGUMENT, "hold: owner 0");
    g_revoked = true;
    check(gi::hold(client(), kOwner, &ok, &h) == KILN_ERR_REVOKED, "hold: a revoked owner");
    g_revoked = false;
    check(g_installs == 0, "no hold refusal installs the hooks");

    // the action bar: its own reason until the service readies its sigdb part (S5: only this hold is refused)
    const char* why = nullptr;
    check(!gi::actionbar_usable(&why) && why && std::string(why).find("client.actionbar_input") != std::string::npos,
          "action bar: not ready by default (no sigdb client.actionbar_input)", why ? why : "");
    KilnGameInputHold bar = hold_of(KILN_GAME_HOLD_ACTIONBAR, 0);
    check(gi::hold(client(), kOwner, &bar, &h) == KILN_ERR_UNAVAILABLE && h == 0 && g_installs == 0,
          "hold: the action bar on a build without it is unavailable (nothing installed)");
    check(gi::hold(client(), kOwner, &ok, &h) == KILN_OK && h && g_installs == 1,
          "hold: releasing actions needs only game input (installs at the first use)");
    gi::unsubscribe(h);

    fresh();
    gi::actionbar_unbound("held in a test");
    gi::set_installer(&installer);
    check(!gi::actionbar_usable(&why) && why && std::string(why) == "held in a test", "action bar: the service's reason");
    uint64_t gen = gi::generation();
    gi::actionbar_unbound(nullptr);
    check(gi::actionbar_usable(&why) && gi::generation() != gen, "action bar: ready before the first use (rows rebuilt)");
    gen = gi::generation();
    gi::actionbar_refused("refused in a test");
    check(!gi::actionbar_usable(&why) && why && std::string(why) == "refused in a test" && gi::generation() != gen,
          "action bar: a refusal reaches the row");
    gi::reset_for_tests();
    check(!gi::actionbar_usable(&why) && why && std::string(why).find("client.input_observation") != std::string::npos,
          "action bar: game input's own reason first", why ? why : "");
}

std::atomic<uint32_t> g_install_actionbar{0x5a4};
gi::Install installer_actionbar(gi::Layout* l, const char** why) {
    const gi::Install r = installer(l, why);
    l->actionbar = g_install_actionbar.load();
    if (!l->actionbar) gi::actionbar_refused("the capture is not this build's reflection (a test)");
    return r;
}

void test_actionbar_install_check() {
    fresh();
    gi::actionbar_unbound(nullptr);
    gi::set_installer(&installer_actionbar);
    g_install_actionbar = 0;
    KilnHandle h = 0;
    KilnGameInputHold bar = hold_of(KILN_GAME_HOLD_ACTIONBAR, 0);
    check(gi::hold(client(), kOwner, &bar, &h) == KILN_ERR_UNAVAILABLE && h == 0 && g_installs == 1,
          "the first use's reflection check refuses the action-bar hold");
    const char* why = nullptr;
    bool installed = false;
    check(gi::usable(nullptr, &installed) && installed, "game input itself stays on (S5: only the hold is off)");
    check(!gi::actionbar_usable(&why) && why && std::string(why).find("reflection") != std::string::npos,
          "the row says why", why ? why : "");
    KilnGameInputHold rel = hold_of(0, A(S));
    check(gi::hold(client(), kOwner, &rel, &h) == KILN_OK && h, "a release hold still goes in");
    g_install_actionbar = 0x5a4;
}

void test_holds() {
    bound();
    gi::actionbar_unbound(nullptr);
    KilnHandle bar = 0, rel = 0, sub = 0;
    KilnGameInputHold hb = hold_of(KILN_GAME_HOLD_ACTIONBAR, 0);
    check(gi::hold(client(), kOwner, &hb, &bar) == KILN_OK && bar, "hold: the action bar");
    // the wheel's relative step, a slot key's absolute slot: zeroed at the sample whatever the binding
    g_game->select(0, 1);
    g_game->set_digital(B(56));
    g_writes = 0;
    visit();
    check(g_game->selection_zero() && gi::stats().actionbar == 1, "a relative step (the wheel) is zeroed");
    check(g_game->digital() == B(56) && g_writes == 1, "the action word is untouched (one write: the selection)");
    g_game->select(1, 3);
    visit();
    check(g_game->selection_zero() && gi::stats().actionbar == 2, "an absolute slot (a slot key) is zeroed");
    g_writes = 0;
    visit();
    check(g_game->selection_zero() && g_writes == 0 && gi::stats().actionbar == 2, "no selection input: nothing written");
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    check(s.held == 0 && s.digital == B(56), "the sample is the game's (a hold changes no reading)");

    gi::publish_gate({true, true, 22, false, true});  // a chest: the game's own screen
    g_game->select(0, -1);
    visit();
    check(!g_game->selection_zero(), "a closed gate holds nothing (the game's menus keep their wheel)");
    gi::publish_gate(kOpen);
    g_write_fault = true;
    const uint64_t faults = gi::stats().faults;
    visit();
    g_write_fault = false;
    check(gi::stats().faults == faults + 1 && gi::stats().actionbar == 2, "a faulted write counts a fault");

    // releases: after every subscriber and repeat, so a hold wins over a press (the bow is not drawn, no swing)
    Seen a;
    a.press = A(P) | A(JU);
    gi::subscribe(client(), kOther, &on_sample, &a, &sub);
    KilnGameInputHold hr = hold_of(0, A(P) | A(S));
    check(gi::hold(client(), kOwner, &hr, &rel) == KILN_OK && rel, "hold: the primary and secondary attacks");
    g_game->select(0, 0);
    g_game->set_digital(B(0) | B(2) | B(50) | B(56));  // a held primary, the bow armed, and a bit that is no action
    visit();
    check(g_game->digital() == (B(32) | B(56)), "the attacks released after a subscriber pressed one; jump and the other bit pass",
          hex(g_game->digital()));
    check(!a.samples.empty() && a.samples.back().held == (A(P) | A(S)), "subscribers still see what the player holds");
    KilnHandle rep = 0;
    gi::repeat(client(), kOther, S, 50, nullptr, nullptr, &rep);
    g_game->set_digital(B(50));
    visit();
    check((g_game->digital() & B(50)) == 0, "a repeat's press loses to the hold too", hex(g_game->digital()));
    gi::unsubscribe(rep);
    gi::unsubscribe(sub);

    // ends: unsubscribe, the owner revoked; holds count toward the 64
    check(gi::unsubscribe(bar) == KILN_OK && gi::unsubscribe(bar) == KILN_ERR_NOT_FOUND, "unsubscribe ends a hold once");
    g_game->select(0, 1);
    visit();
    check(!g_game->selection_zero(), "an ended hold holds nothing");
    g_game->set_digital(B(0));
    visit();
    check(g_game->digital() == 0, "the release hold still holds");
    gi::owner_gone(kOwner);
    g_game->set_digital(B(0));
    visit();
    check(g_game->digital() == B(0) && gi::subscriptions_for_tests() == 0, "a revoked owner's holds end");
    KilnHandle hs[gi::kMaxSubscriptions] = {};
    uint32_t n = 0;
    for (uint32_t i = 0; i < gi::kMaxSubscriptions; ++i) n += gi::hold(client(), kOwner, &hr, &hs[i]) == KILN_OK;
    KilnHandle extra = 0;
    check(n == gi::kMaxSubscriptions && gi::hold(client(), kOwner, &hr, &extra) == KILN_ERR_BUFFER_TOO_SMALL,
          "holds count toward the 64 subscriptions");
    gi::owner_gone(kOwner);
}

void test_threads() {
    bound();
    std::atomic<bool> stop{false};
    std::atomic<int> torn{0}, reads{0};
    std::thread reader([&] {
        KilnGameInputSample s{};
        s.size = sizeof s;
        while (!stop) {
            uint32_t reason = 0;
            gi::last(client(), &s, &reason);
            if (reason == KILN_GAME_INPUT_REASON_NONE) {
                reads.fetch_add(1);
                // every visit below holds the primary exactly at odd steps: held, digital and step agree in one sample
                const bool odd = (s.step & 1) != 0;
                if (s.held != (odd ? A(P) : 0u) || s.digital != (odd ? B(0) : 0) || s.player != kPlayer)
                    torn.fetch_add(1);
            }
        }
    });
    std::thread subscriber([&] {
        Seen seen;
        while (!stop) {
            KilnHandle h = 0;
            if (gi::subscribe(client(), kOther, &on_sample, &seen, &h) == KILN_OK) gi::unsubscribe(h);
        }
    });
    for (int i = 0; i < 20000; ++i) {
        g_game->set_digital((g_version + 1) & 1 ? B(0) : 0);
        visit();
    }
    stop = true;
    reader.join();
    subscriber.join();
    check(torn == 0 && reads > 0, "readers on another thread never see a torn sample", std::to_string(reads.load()));
    check(gi::stats().samples >= 20000, "every visit published");
}

}  // namespace

// The build's PlayerInputType numbers by name (0.2.0-dev.32.5): game update 27054636 inserted
// BuildingModeFlyHorizonLock at 40, so RangedCombatArm / Shoot / Shoot_Tap moved 50-52 -> 51-53 (50 is now
// CombatTargetSelect2dDown, 53 was Sprint). resolve_bits reads every one from kiln.types.
void names_per_build() {
    std::string missing;
    fake_types::present = true;
    fake_types::use(fake_types::kOld);  // client 26430625
    gi::Bits old{};
    const bool old_ok = gi::resolve_bits(fake_types::types(), &old, &missing);
    check(old_ok && missing.empty() && old.mainhand == 0 && old.mainhand_tap == 1 && old.mainhand_hold == 2 &&
              old.mainhand_release == 3 && old.contextual == 5 && old.contextual_tap == 6 && old.contextual_hold == 7 &&
              old.block == 30 && old.evade == 31 && old.jump == 32 && old.ranged_arm == 50 && old.ranged_shoot == 51 &&
              old.ranged_shoot_tap == 52 && old.sneak == 55 && old.sprint == 53,
          "names: client 26430625's numbers (the ones sigdb fixed before)", missing);
    fake_types::use(fake_types::kNew);  // client 27054636 (= server 27054986's reflection)
    gi::Bits cur{};
    const bool cur_ok = gi::resolve_bits(fake_types::types(), &cur, &missing);
    check(cur_ok && cur.block == 30 && cur.evade == 31 && cur.jump == 32 && cur.ranged_arm == 51 &&
              cur.ranged_shoot == 52 && cur.ranged_shoot_tap == 53 && cur.sneak == 56 && cur.sprint == 54,
          "names: client 27054636: RangedCombatArm 51, Shoot 52, Shoot_Tap 53, Sprint 54, Sneak 56");
    gi::Layout l{};
    gi::make_layout(cur, &l);
    check(gi::decode(l, B(51)) == A(KILN_GAME_ACTION_SECONDARY_ATTACK) && gi::decode(l, B(50)) == 0 &&
              gi::decode(l, B(53)) == A(KILN_GAME_ACTION_PRIMARY_ATTACK) && gi::decode(l, B(54)) == A(KILN_GAME_ACTION_SPRINT),
          "names: on 27054636 aim is 51, 50 (target select) is no action, 53 is a shot, 54 is sprint");
    // No kiln.types, or a build without a name: nothing (no number is guessed), the name is said.
    gi::Bits none{};
    check(!gi::resolve_bits(nullptr, &none, &missing), "names: without kiln.types game input stays off");
    static const std::vector<fake_types::Enum> kNoShootTap = {
        {"keen::ecs::PlayerInputType", {{"MainhandAction", 0}, {"MainhandAction_Tap", 1}, {"MainhandAction_Hold", 2},
                                        {"MainhandAction_Release", 3}, {"ContextualAction", 5}, {"ContextualAction_Tap", 6},
                                        {"ContextualAction_Hold", 7}, {"Block", 30}, {"Evade", 31}, {"Jump", 32},
                                        {"RangedCombatArm", 51}, {"RangedCombatShoot", 52}, {"Sprint", 54}, {"Sneak", 56}}},
    };
    fake_types::use(kNoShootTap);
    missing.clear();
    gi::Bits gone{};
    check(!gi::resolve_bits(fake_types::types(), &gone, &missing) &&
              missing.find("PlayerInputType.RangedCombatShoot_Tap") != std::string::npos,
          "names: a build without RangedCombatShoot_Tap leaves game input off and names it", missing);
    fake_types::use(fake_types::kOld);
}

// The input message's step register, per build from client/msg.step_modrm (the ModRM of its `cmp r?d, [slot + 0xc]`):
// r14d on 26430625 (45 3B 74 24 0C), r12d on 27054636 (45 3B 67 0C). A fixed r14d read a pointer's low half on 27054636,
// so the guard cleared every Kiln press before the message sent it.
void test_step_register() {
    uint32_t reg = 0;
    check(gi::step_register(0x74, &reg) && reg == 14, "step: 26430625's cmp r14d, [r12 + 0xc] names r14", hex(reg));
    reg = 0;
    check(gi::step_register(0x67, &reg) && reg == 12, "step: 27054636's cmp r12d, [r15 + 0xc] names r12", hex(reg));
    reg = 99;
    check(!gi::step_register(0xE4, &reg) && reg == 99, "step: a register operand (mod 3) is refused");
    check(!gi::step_register(0x24, &reg) && !gi::step_register(0xA4, &reg), "step: a no-disp or disp32 form is refused");
    check(!gi::step_register(-1, &reg) && !gi::step_register(0x174, &reg), "step: a value outside a byte is refused");
    KilnRegisters r{};
    r.r8 = 0x1111111100000008ull, r.r9 = 9, r.r10 = 10, r.r11 = 11, r.r12 = 0xdeadbeef0000000cull, r.r13 = 13;
    r.r14 = 0x00007ff600001234ull, r.r15 = 15;
    check(gi::step_of(r, 12) == 0xc && gi::step_of(r, 14) == 0x1234 && gi::step_of(r, 8) == 8 && gi::step_of(r, 15) == 15,
          "step: the low dword of the build's register");
    check(gi::step_of(r, 7) == 0 && gi::step_of(r, 16) == 0, "step: a register outside r8..r15 reads 0");
}


// ---- v3 plays ----
constexpr uint32_t kStick = 0x2b8;  // client/cpi.move_stick (27054636 on; any free place in the fake record)
gi::Bits play_bits() {
    gi::Bits b = kBits;
    b.special = 9;  // SpecialAbility, _Tap, _Hold (every supported client)
    b.special_tap = 10;
    b.special_hold = 11;
    return b;
}
gi::Layout play_layout() {
    gi::Layout l = layout();
    gi::make_layout(play_bits(), &l);
    l.stick = kStick;
    return l;
}
gi::Install play_installer(gi::Layout* l, const char**) {
    ++g_installs;
    *l = play_layout();
    return gi::Install::Bound;
}
void bound_play() {
    fresh();
    gi::actionbar_unbound(nullptr);
    gi::stick_unbound(nullptr);
    gi::set_installer(&play_installer);
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);  // installs
    gi::publish_gate(kOpen);
}
void stick_of(float* xy) { std::memcpy(xy, g_game->record.data() + kStick, 8); }
void set_stick(float x, float y) {
    const float xy[2] = {x, y};
    std::memcpy(g_game->record.data() + kStick, xy, 8);
}
// the input message of the sample just visited (the step it stamped), and of a later step (the writer skipped)
void message_now() { gi::message(g_game->rec(), kPlayer, g_version, 3, kGame); }
void message_later() { gi::message(g_game->rec(), kPlayer, g_version + 1, 3, kGame); }

struct Done {
    std::vector<KilnGameInputResult> results;
    std::vector<intptr_t> tags;
    std::vector<KilnGameInputStep> requeue;  // play_step from inside: queued on `play`
    KilnHandle play = 0, unsubscribe = 0;
};
Done g_done;
void KILN_CALL on_done(const KilnGameInputResult* r, void* user) {
    g_done.results.push_back(*r);
    g_done.tags.push_back(reinterpret_cast<intptr_t>(user));
    if (g_done.unsubscribe) {
        const KilnHandle h = g_done.unsubscribe;
        g_done.unsubscribe = 0;
        gi::unsubscribe(h);
    }
    if (!g_done.requeue.empty()) {
        const KilnGameInputStep st = g_done.requeue.back();
        g_done.requeue.pop_back();
        KilnGameInputResult now{};
        now.size = sizeof now;
        gi::play_step(client(), g_done.play, &st, reinterpret_cast<void*>(intptr_t{99}), &now);
    }
}
KilnGameInputStep step_of(uint32_t kind, uint32_t action, uint32_t samples = 0) {
    KilnGameInputStep st{};
    st.size = sizeof st;
    st.kind = kind;
    st.action = action;
    st.samples = samples;
    return st;
}
KilnGameInputStep with_stick(KilnGameInputStep st, float x, float y) {
    st.flags |= KILN_GAME_STEP_STICK;
    st.stick_x = x;
    st.stick_y = y;
    return st;
}
KilnGameInputStep select_of(int32_t slot, bool relative) {
    KilnGameInputStep st = step_of(KILN_GAME_STEP_SELECT, 0);
    st.slot = slot;
    if (relative) st.flags |= KILN_GAME_STEP_RELATIVE;
    return st;
}
KilnResult queue(KilnHandle h, const KilnGameInputStep& st, intptr_t tag = 0, KilnGameInputResult* out = nullptr) {
    KilnGameInputResult now{};
    now.size = sizeof now;
    const KilnResult rc = gi::play_step(client(), h, &st, reinterpret_cast<void*>(tag), &now);
    if (out) *out = now;
    return rc;
}
KilnHandle new_play(uint32_t flags = 0, KilnOwner owner = kOwner) {
    KilnHandle h = 0;
    gi::play(client(), owner, flags, &on_done, &h);
    return h;
}
std::string result_text(const KilnGameInputResult& r) {
    return "status " + std::to_string(r.status) + " reason " + std::to_string(r.reason) + " gate " + std::to_string(r.gate) +
           " flags " + std::to_string(r.flags) + " samples " + std::to_string(r.samples);
}

constexpr uint64_t kPrimaryDown = B(0) | B(51) | B(52);  // MainhandAction, RangedCombatShoot, RangedCombatShoot_Tap

// ---- the action bar's page swap (swap_query): the game asks whether the swap's action fired, a hold answers ----
// client 27410447: the update's context holds the input mapper at +0x18; its records start at +8, 0x118 each, the keyboard
// and mouse's block first and the controller's at +0x88; a block's byte +8 says a binding is down; ActionbarSwapPage 0x52
constexpr gi::SwapLayout kSwap{0x18, 8, 0x118, 0x88, 8, 0x52};
struct FakeSwap {
    std::vector<uint8_t> context = std::vector<uint8_t>(0x40);
    std::vector<uint8_t> mapper = std::vector<uint8_t>(8 + 0x8e * 0x118);
    FakeSwap() {
        const uintptr_t m = reinterpret_cast<uintptr_t>(mapper.data());
        std::memcpy(context.data() + 0x18, &m, sizeof m);
    }
    uintptr_t ctx() const { return reinterpret_cast<uintptr_t>(context.data()); }
    void keys(bool down) { mapper[8 + 0x52 * 0x118 + 8] = down; }
    void pad(bool down) { mapper[8 + 0x52 * 0x118 + 0x88 + 8] = down; }
    bool ask(bool fired) const { return gi::swap_query(ctx(), fired, kGame); }
};
int g_swap_installs = 0;
gi::Install g_swap_result = gi::Install::Bound;
gi::Install swap_installer(const char** why) {
    ++g_swap_installs;
    if (g_swap_result == gi::Install::Failed) *why = "the swap hook was refused (a test)";
    return g_swap_result;
}
void swap_bound(FakeSwap& s) {
    bound();
    gi::actionbar_unbound(nullptr);
    gi::set_swap_layout(kSwap);
    gi::swap_unbound(nullptr);
    g_swap_installs = 0;
    g_swap_result = gi::Install::Bound;
    gi::set_swap_installer(&swap_installer);
    (void)s;
    visit();
}
KilnHandle take_bar() {
    KilnHandle h = 0;
    const KilnGameInputHold bar = hold_of(KILN_GAME_HOLD_ACTIONBAR, 0);
    check(gi::hold(client(), kOwner, &bar, &h) == KILN_OK && h, "swap: the action-bar hold");
    visit();  // the sample that applies it
    return h;
}
void drop(KilnHandle h) {
    gi::unsubscribe(h);
    visit();
}

void test_swap_nothing_held() {
    FakeSwap s;
    swap_bound(s);
    g_watch_read = s.ctx() + 0x18;
    g_watched_reads = 0;
    g_writes = 0;
    s.keys(true);
    check(s.ask(true) && !s.ask(false), "swap: nothing held: the game's own answer");
    KilnHandle rel = 0;
    const KilnGameInputHold release = hold_of(0, A(S));
    check(gi::hold(client(), kOwner, &release, &rel) == KILN_OK, "swap: a hold that does not ask for the action bar");
    visit();
    check(s.ask(true), "swap: it leaves the swap alone");
    check(g_swap_installs == 0 && g_watched_reads == 0, "swap: no action-bar hold: no hook, nothing of the game's read");
    gi::unsubscribe(rel);
    g_watch_read = 0;
}

void test_swap_held() {
    FakeSwap s;
    swap_bound(s);
    const KilnHandle h = take_bar();
    check(g_swap_installs == 1, "swap: the first action-bar hold hooks it");
    g_writes = 0;
    s.keys(true);
    check(!s.ask(true) && !s.ask(true), "swap: a held action bar keeps its page (a binding that fires at the press)");
    s.keys(false);
    check(!s.ask(false) && !s.ask(true), "swap: and one that fires at the release");
    check(g_writes == 0, "swap: the game's memory is not written");
    // a second hold hooks nothing again
    KilnHandle other = 0;
    const KilnGameInputHold bar = hold_of(KILN_GAME_HOLD_ACTIONBAR, 0);
    check(gi::hold(client(), kOther, &bar, &other) == KILN_OK && g_swap_installs == 1, "swap: hooked once");
    gi::unsubscribe(h);
    visit();
    check(!s.ask(true), "swap: another hold still keeps the page");
    gi::unsubscribe(other);
    visit();
    s.ask(false);  // up and quiet: the press from the hold is over
    check(s.ask(true), "swap: every hold gone: the swap works again");
}

void test_swap_release_after_hold() {
    FakeSwap s;
    swap_bound(s);
    KilnHandle h = take_bar();
    s.keys(true);  // the swap's key goes down during the hold; its action fires at the release
    check(!s.ask(false), "swap: down during the hold");
    drop(h);
    check(!s.ask(false), "swap: the hold has ended, the key is still down");
    s.keys(false);
    check(!s.ask(true) && !s.ask(true), "swap: the release after the hold's end does not swap (it fires for 250 ms)");
    check(!s.ask(false), "swap: the action stops firing");
    s.keys(true);
    check(!s.ask(false), "swap: the next press is the player's own");
    s.keys(false);
    check(s.ask(true), "swap: and its release swaps");
    // released just before the hold ended, the action still firing
    h = take_bar();
    s.keys(true);
    s.ask(false);
    s.keys(false);
    check(!s.ask(true), "swap: released inside the hold");
    drop(h);
    check(!s.ask(true), "swap: still firing after the hold's end: no swap");
    check(!s.ask(false) && s.ask(true), "swap: then the game's own again");
}

void test_swap_press_across_hold() {
    FakeSwap s;
    swap_bound(s);
    s.keys(true);  // down before the hold begins
    check(!s.ask(false), "swap: no hold yet: the game's own");
    KilnHandle h = take_bar();
    check(!s.ask(false), "swap: held");
    drop(h);
    s.keys(false);
    check(!s.ask(true), "swap: the press that was down during the hold does not swap");
    s.ask(false);
    // a binding that fires at the press: held down past the hold's end, it must not fire then
    h = take_bar();
    s.keys(true);
    check(!s.ask(true), "swap: pressed during the hold");
    drop(h);
    check(!s.ask(true) && !s.ask(true), "swap: still down and not consumed after the hold: no swap");
    s.keys(false);
    check(!s.ask(false), "swap: up");
    s.keys(true);
    check(s.ask(true), "swap: a new press swaps");
    s.keys(false);
    s.ask(false);
    // a new press right after that release (the game's own release trigger has stopped by then): it counts at once
    h = take_bar();
    s.keys(true);
    s.ask(false);
    drop(h);
    s.keys(false);
    check(!s.ask(true), "swap: the hold's press released");
    s.keys(true);
    check(s.ask(true), "swap: a press that starts after the hold is the player's own");
}

void test_swap_pad_and_quiet() {
    FakeSwap s;
    swap_bound(s);
    KilnHandle h = take_bar();
    s.pad(true);
    check(!s.ask(false), "swap: a controller's binding");
    drop(h);
    s.pad(false);
    check(!s.ask(true), "swap: its release after the hold does not swap");
    s.ask(false);
    // a hold with no press leaves nothing behind
    h = take_bar();
    check(!s.ask(false), "swap: held, nothing pressed");
    drop(h);
    s.keys(true);
    check(s.ask(true), "swap: the first press after it swaps at once");
    s.keys(false);
    // a menu: the game's gate closes, holds apply nothing, the page is the game's own (as the slot keys are)
    h = take_bar();
    gi::GateFacts menu = kOpen;
    menu.playing = false;
    gi::publish_gate(menu);
    visit();
    s.ask(false);
    check(s.ask(true), "swap: a closed gate holds nothing");
    gi::publish_gate(kOpen);
    visit();
    s.keys(true);
    check(!s.ask(true), "swap: held again when the gate opens");
    // the world ends: nothing is kept for the next one
    gi::session_ended(3);
    check(s.ask(true), "swap: a session's end forgets the hold and its press");
    gi::unsubscribe(h);
}

void test_swap_unreadable_and_layout() {
    FakeSwap s;
    swap_bound(s);
    const KilnHandle h = take_bar();
    g_read_fault = true;
    const uint64_t faults = gi::stats().faults;
    check(!s.ask(true) && gi::stats().faults > faults, "swap: an unreadable mapper: held all the same, counted");
    g_read_fault = false;
    drop(h);

    gi::SwapLayout l{};
    const char* why = nullptr;
    check(gi::swap_layout(0x18, 8, 0x118, 0x88, 8, 0x52, 0x8e, &l, &why) && l.mapper == 0x18 && l.first == 8 &&
              l.stride == 0x118 && l.pad == 0x88 && l.down == 8 && l.action == 0x52,
          "swap layout: client 27410447's captures");
    struct Case { const char* text; int64_t mapper, first, stride, pad, down, action, count; };
    const Case cases[] = {
        {"a mapper outside its context", -1, 8, 0x118, 0x88, 8, 0x52, 0x8e},
        {"no stride", 0x18, 8, 0, 0x88, 8, 0x52, 0x8e},
        {"a controller block past the record", 0x18, 8, 0x118, 0x118, 8, 0x52, 0x8e},
        {"a down byte past its block", 0x18, 8, 0x118, 0x88, 0x88, 0x52, 0x8e},
        {"a controller's down byte past the record", 0x18, 8, 0x118, 0x110, 8, 0x52, 0x8e},
        {"an action the mapper does not walk", 0x18, 8, 0x118, 0x88, 8, 0x8e, 0x8e},
    };
    for (const Case& c : cases) {
        why = nullptr;
        check(!gi::swap_layout(c.mapper, c.first, c.stride, c.pad, c.down, c.action, c.count, &l, &why) && why,
              (std::string("swap layout refused: ") + c.text).c_str());
    }
}

void test_swap_install() {
    FakeSwap s;
    bound();
    gi::actionbar_unbound(nullptr);
    const char* why = nullptr;
    bool hooked = true;
    check(!gi::swap_usable(&why, &hooked) && !hooked && why && std::string(why).find("client.actionbar_page") != std::string::npos,
          "swap: a build without it says so", why ? why : "");
    gi::set_swap_installer(&swap_installer);
    g_swap_installs = 0;
    KilnHandle h = take_bar();
    check(g_swap_installs == 0, "swap: a build without it: the hold goes in, nothing is hooked");
    drop(h);
    gi::swap_unbound(nullptr);
    check(gi::swap_usable(&why, &hooked) && !hooked, "swap: ready, not hooked before a hold");
    g_swap_result = gi::Install::Again;
    uint64_t gen = gi::generation();
    h = take_bar();
    check(g_swap_installs == 1 && gi::swap_usable(&why, &hooked) && !hooked, "swap: threads not checked: the hold goes in");
    drop(h);
    h = take_bar();
    check(g_swap_installs == 1, "swap: not tried again within a second");
    drop(h);
    advance_ms(1001);
    g_swap_result = gi::Install::Bound;
    h = take_bar();
    check(g_swap_installs == 2 && gi::swap_usable(&why, &hooked) && hooked && gi::generation() != gen,
          "swap: a later hold hooks it (rows rebuilt)");
    drop(h);
    s.ask(false);

    bound();
    gi::actionbar_unbound(nullptr);
    gi::swap_unbound(nullptr);
    gi::set_swap_installer(&swap_installer);
    g_swap_installs = 0;
    g_swap_result = gi::Install::Failed;
    h = take_bar();
    check(!gi::swap_usable(&why, &hooked) && why && std::string(why) == "the swap hook was refused (a test)",
          "swap: a failed install is final, with its reason", why ? why : "");
    drop(h);
    advance_ms(5000);
    h = take_bar();
    check(g_swap_installs == 1, "swap: not tried again");
    drop(h);
}

void test_play_layout() {
    gi::Layout l{};
    check(gi::make_layout(play_bits(), &l) && l.down[SP] == B(9) && l.family[SP] == (B(9) | B(10) | B(11)) &&
              gi::decode(l, B(9)) == A(SP) && gi::decode(l, B(10)) == 0,
          "special: SpecialAbility is held, its _Tap and _Hold are its family");
    check(l.hold_bits[P] == B(2) && l.tap_bits[P] == B(1) && l.up_bits[P] == B(3) && l.hold_ns[P] == 250'000'000 &&
              l.tap_ns[P] == 250'000'000,
          "mapper: primary's Hold/Tap/Release are MainhandAction_Hold/_Tap/_Release, 0.25 s");
    check(l.hold_bits[IN] == B(7) && l.tap_bits[IN] == B(6) && l.up_bits[IN] == 0 && l.hold_ns[IN] == 600'000'000 &&
              l.hold_bits[SP] == B(11) && l.tap_bits[SP] == B(10) && l.tap_ns[SP] == 600'000'000,
          "mapper: interact's and special's Hold/Tap, 0.6 s (the mapper's default)");
    check(l.hold_bits[BL] == 0 && l.tap_bits[DO] == 0 && l.up_bits[JU] == 0, "mapper: the other actions are pressed only");
    gi::Layout none{};
    check(gi::make_layout(kBits, &none) && none.down[SP] == 0 && none.family[SP] == 0 && none.hold_bits[SP] == 0 &&
              gi::decode(none, B(9)) == 0 && none.down[P] == kPrimaryDown,
          "special: a build without its names has no bits for it, the rest as before");
    gi::Bits half = play_bits();
    half.special_hold = gi::kNoBit;
    check(gi::make_layout(half, &none) && none.down[SP] == 0, "special: all three names or none");
    // names: present on both reflections; a build without them still resolves (special stays kNoBit)
    fake_types::present = true;
    fake_types::use(fake_types::kNew);
    gi::Bits cur{};
    std::string missing;
    check(gi::resolve_bits(fake_types::types(), &cur, &missing) && cur.special == 9 && cur.special_tap == 10 &&
              cur.special_hold == 11,
          "names: SpecialAbility 9, _Tap 10, _Hold 11");
    static const std::vector<fake_types::Enum> kNoSpecial = {
        {"keen::ecs::PlayerInputType", {{"MainhandAction", 0}, {"MainhandAction_Tap", 1}, {"MainhandAction_Hold", 2},
                                        {"MainhandAction_Release", 3}, {"ContextualAction", 5}, {"ContextualAction_Tap", 6},
                                        {"ContextualAction_Hold", 7}, {"Block", 30}, {"Evade", 31}, {"Jump", 32},
                                        {"RangedCombatArm", 51}, {"RangedCombatShoot", 52}, {"RangedCombatShoot_Tap", 53},
                                        {"Sprint", 54}, {"Sneak", 56}}},
    };
    fake_types::use(kNoSpecial);
    gi::Bits old{};
    missing.clear();
    check(gi::resolve_bits(fake_types::types(), &old, &missing) && missing.empty() && old.special == gi::kNoBit &&
              old.sneak == 56,
          "names: a build without SpecialAbility keeps game input on (special has no bits)", missing);
    fake_types::use(fake_types::kOld);
}

void test_stick_layout() {
    const char* why = nullptr;
    // Each call runs before the check reads `why`: the arguments of one call are evaluated in no fixed order, and g++
    // (the hz1 runner's compiler) built the detail from `why` before the call beside it had set it (a std::string from
    // null: an abort). `why` is cleared before each call, so a check never reads the reason of the call before it.
    check(gi::stick_layout(0x2b8, 0x2bc, 0x2b8, 8, 1544, &why) == 0x2b8, "stick: the capture is the reflection");
    struct Case { const char* text; int64_t x, y; uint64_t refl; uint32_t size, record; const char* has; };
    const Case cases[] = {
        {"stick: no capture", 0, 4, 0x2b8, 8, 1544, "missing"},
        {"stick: y is not the float after x", 0x2b8, 0x2c0, 0x2b8, 8, 1544, "disagree"},
        {"stick: no reflected field", 0x2b8, 0x2bc, 0, 8, 1544, "no keen::ecs"},
        {"stick: the capture is not the reflection", 0x2b8, 0x2bc, 0x2c0, 8, 1544, "not this build"},
        {"stick: not a float2", 0x2b8, 0x2bc, 0x2b8, 12, 1544, "8 bytes"},
        {"stick: outside the record", 0x2b8, 0x2bc, 0x2b8, 8, 0x2bc, "outside"},
    };
    for (const Case& c : cases) {
        why = nullptr;
        const uint32_t got = gi::stick_layout(c.x, c.y, c.refl, c.size, c.record, &why);
        check(got == 0 && why && std::string(why).find(c.has) != std::string::npos, c.text, why ? why : "(no reason)");
    }
    // the row's reason, as the action bar's: the sigdb part, then the first use's check
    fresh();
    gi::set_installer(&installer);
    why = nullptr;
    bool usable = gi::stick_usable(&why);
    check(!usable && why && std::string(why).find("client.movement_input") != std::string::npos,
          "stick: unusable without sigdb client.movement_input", why ? why : "(no reason)");
    gi::stick_unbound(nullptr);
    check(gi::stick_usable(&why), "stick: usable once sigdb has it (before the first use)");
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);  // bound with layout(): no stick offset
    why = nullptr;
    usable = gi::stick_usable(&why);
    check(!usable && why && std::string(why).find("not checked") != std::string::npos,
          "stick: bound without the offset: unusable", why ? why : "(no reason)");
    gi::stick_refused("the capture is not the reflection (a test)");
    why = nullptr;
    usable = gi::stick_usable(&why);
    check(!usable && why && std::string(why) == "the capture is not the reflection (a test)",
          "stick: the first use's reason", why ? why : "(no reason)");
}

void test_play_refusals() {
    bound_play();
    g_done = Done{};
    KilnHandle h = 0;
    check(gi::play(client(), kOwner, 0, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT, "play: needs done");
    check(gi::play(client(), kOwner, 2, &on_done, &h) == KILN_ERR_INVALID_ARGUMENT, "play: an unknown flag");
    check(gi::play(client(), 0, 0, &on_done, &h) == KILN_ERR_INVALID_ARGUMENT, "play: owner 0");
    check(gi::subscribe2(client(), kOwner, 4, &on_sample, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT,
          "subscribe2: an unknown flag");
    g_revoked = true;
    check(gi::play(client(), kOwner, 0, &on_done, &h) == KILN_ERR_REVOKED, "play: a revoked owner");
    g_revoked = false;
    const gi::Env server{false, true, 3, &alive};
    check(gi::play(server, kOwner, 0, &on_done, &h) == KILN_ERR_UNAVAILABLE, "play: a server has none");
    const KilnHandle play = new_play();
    check(play != 0, "play: a handle");
    KilnGameInputResult now{};
    // arguments
    auto bad = [&](KilnGameInputStep st, const char* what) {
        check(queue(play, st) == KILN_ERR_INVALID_ARGUMENT, what);
    };
    KilnGameInputStep st = step_of(KILN_GAME_STEP_PRESS, P);
    st.size = 16;
    bad(st, "step: short");
    bad(step_of(0, P), "step: kind 0");
    bad(step_of(KILN_GAME_STEP_SELECT_AMMO + 1, P), "step: an unknown kind");
    bad(step_of(KILN_GAME_STEP_PRESS, KILN_GAME_ACTION_COUNT), "step: an unknown action");
    bad(step_of(KILN_GAME_STEP_PRESS, P, KILN_GAME_PLAY_MAX_SAMPLES + 1), "step: too many samples");
    bad(step_of(KILN_GAME_STEP_HOLD, P, 3), "step: a hold has no samples");
    bad(step_of(KILN_GAME_STEP_RELEASE, P, 1), "step: a release has no samples");
    bad(with_stick(step_of(KILN_GAME_STEP_RELEASE, DO), 1, 0), "step: a release has no stick");
    bad(with_stick(step_of(KILN_GAME_STEP_PRESS, DO), 1.5f, 0), "step: a stick past 1");
    bad(with_stick(step_of(KILN_GAME_STEP_PRESS, DO), std::numeric_limits<float>::quiet_NaN(), 0), "step: a NaN stick");
    st = step_of(KILN_GAME_STEP_PRESS, DO);
    st.stick_x = 1;
    bad(st, "step: a stick without the flag");
    st = step_of(KILN_GAME_STEP_PRESS, P);
    st.flags = 8;
    bad(st, "step: an unknown flag");
    st = step_of(KILN_GAME_STEP_PRESS, P);
    st.slot = 1;
    bad(st, "step: a slot on a press");
    bad(select_of(128, false), "select: an absolute slot past 127");
    bad(select_of(-1, false), "select: a negative absolute slot");
    bad(select_of(0, true), "select: a relative step of 0");
    bad(select_of(-129, true), "select: a relative step past -128");
    st = select_of(1, false);
    st.action = 1;
    bad(st, "select: no action");
    KilnGameInputStep ok = step_of(KILN_GAME_STEP_PRESS, P);
    check(gi::play_step(client(), play, &ok, nullptr, nullptr) == KILN_ERR_INVALID_ARGUMENT, "step: out_now NULL");
    now = {};
    now.size = 8;
    check(gi::play_step(client(), play, &ok, nullptr, &now) == KILN_ERR_INVALID_ARGUMENT, "step: out_now short");
    check(queue(12345, ok) == KILN_ERR_NOT_FOUND, "step: not a play");
    KilnHandle sub = 0;
    Seen seen;
    gi::subscribe(client(), kOwner, &on_sample, &seen, &sub);
    check(queue(sub, ok) == KILN_ERR_NOT_FOUND, "step: a subscription is not a play");
    now.size = sizeof now;
    check(gi::play_step(server, play, &ok, nullptr, &now) == KILN_ERR_UNAVAILABLE, "step: a server has none");
    // refused at once (no done for these): no live client world to play in
    g_live = 0;
    check(queue(play, ok, 1, &now) == KILN_OK && now.status == KILN_GAME_RESULT_REFUSED &&
              now.reason == KILN_GAME_REFUSED_NO_PLAYER && now.gate == KILN_GAME_INPUT_GATE_OPEN,
          "step: no live client session: NO_PLAYER at once", result_text(now));
    g_live = 3;
    visit();
    check(queue(play, ok, 1, &now) == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED, "step: queued",
          result_text(now));
    for (uint32_t i = 1; i < KILN_GAME_PLAY_MAX_STEPS; ++i) queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2);
    check(queue(play, ok, 3, &now) == KILN_ERR_BUFFER_TOO_SMALL, "step: KILN_GAME_PLAY_MAX_STEPS unfinished steps");
    check(g_done.results.empty(), "step: nothing decided yet");
    gi::unsubscribe(play);
    check(g_done.results.size() == KILN_GAME_PLAY_MAX_STEPS && g_done.results[0].reason == KILN_GAME_REFUSED_ENDED &&
              g_done.results[0].status == KILN_GAME_RESULT_REFUSED && g_done.tags[0] == 1 && g_done.tags[1] == 2,
          "unsubscribe: every unfinished step is ENDED, in order, before it returns");
    check(queue(play, ok) == KILN_ERR_NOT_FOUND, "step: an ended play");
    // not on this build
    bound();  // layout(): no special, no stick
    gi::stick_unbound(nullptr);
    visit();
    const KilnHandle p2 = new_play();
    check(queue(p2, step_of(KILN_GAME_STEP_PRESS, SP), 0, &now) == KILN_OK && now.reason == KILN_GAME_REFUSED_UNSUPPORTED,
          "special: a build without its names: UNSUPPORTED at once", result_text(now));
    check(queue(p2, with_stick(step_of(KILN_GAME_STEP_PRESS, DO), 1, 0), 0, &now) == KILN_OK &&
              now.reason == KILN_GAME_REFUSED_UNSUPPORTED,
          "stick: bound without its offset: UNSUPPORTED at once", result_text(now));
    gi::actionbar_refused("no action bar here (a test)");
    check(queue(p2, select_of(1, false), 0, &now) == KILN_OK && now.reason == KILN_GAME_REFUSED_UNSUPPORTED,
          "select: without the action bar: UNSUPPORTED at once", result_text(now));
    check(gi::stats().refused == 3, "stats: refusals counted");
    // the session ended, though the caller's facts still say it lives: nothing will play the step
    gi::session_ended(3);
    check(queue(p2, ok, 0, &now) == KILN_OK && now.reason == KILN_GAME_REFUSED_NO_PLAYER,
          "step: the session has ended: NO_PLAYER at once", result_text(now));
}

// ---- a play's first steps, queued before the session's first sample (the hooks go in at the first play) ----
void client_steps(int n) {
    for (int i = 0; i < n; ++i) gi::client_step();
}
void visit_free() {  // a sample of the game's own with nothing held
    g_game->set_digital(0);
    visit();
}
std::string results_text() {
    std::string s;
    for (size_t i = 0; i < g_done.results.size(); ++i)
        s += "[" + std::to_string(g_done.tags[i]) + ": " + result_text(g_done.results[i]) + "] ";
    return s;
}
bool refused_with(size_t i, intptr_t tag, uint32_t reason) {
    return i < g_done.results.size() && g_done.tags[i] == tag && g_done.results[i].status == KILN_GAME_RESULT_REFUSED &&
           g_done.results[i].reason == reason;
}
bool accepted(size_t i, intptr_t tag) {
    return i < g_done.results.size() && g_done.tags[i] == tag && g_done.results[i].status == KILN_GAME_RESULT_ACCEPTED;
}

void test_first_step_runs() {
    bound_play();
    g_done = Done{};
    const KilnHandle play = new_play();
    KilnGameInputResult now{};
    check(queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 1, &now) == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED,
          "first step: no sample of the session yet: queued", result_text(now));
    client_steps(1);
    check(g_done.results.empty(), "first step: undecided while it waits", results_text());
    visit_free();
    check(g_game->digital() == B(32) && g_done.results.empty(), "first step: runs at the session's first sample", results_text());
    visit_free();
    message_now();
    check(g_done.results.size() == 1 && accepted(0, 1) && g_done.results[0].samples == 2, "first step: and is played", results_text());
    // the next session: its first sample too, though the last one's player was sampled
    gi::session_ended(3);
    g_done = Done{};
    g_live = 4;
    gi::publish_gate(kOpen);  // that world's Pre
    check(queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2, &now) == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED,
          "first step: the next session: queued", result_text(now));
    g_game->set_digital(0);
    visit(4);
    check(g_game->digital() == B(32) && g_done.results.empty(), "first step: runs at that session's first sample", results_text());
}

void test_first_steps_keep_their_timing() {
    // HOLD, and its RELEASE 500 ms later, both before the first sample (at 800 ms): the action is down for 500 ms
    bound_play();
    g_done = Done{};
    const KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1);
    advance_ms(500);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 2);
    advance_ms(100);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 3);
    advance_ms(200);
    client_steps(5);
    visit_free();
    check(g_game->digital() == kPrimaryDown, "timing: the hold starts at the first sample");
    queue(play, step_of(KILN_GAME_STEP_PRESS, SN), 4);  // queued last, on another action: it does not overtake them
    advance_ms(499);
    visit_free();
    check((g_game->digital() & kPrimaryDown) == kPrimaryDown && !(g_game->digital() & (B(32) | B(55))),
          "timing: still down 499 ms later, nothing after it has begun");
    check(g_done.results.empty(), "timing: nothing decided", results_text());
    advance_ms(1);
    visit_free();
    message_now();
    check((g_game->digital() & B(0)) == 0 && accepted(0, 1) && accepted(1, 2) && g_done.results.size() == 2,
          "timing: up 500 ms after it went down", results_text());
    advance_ms(99);
    visit_free();
    check(g_game->digital() == 0, "timing: the press waits for its own 600 ms");
    advance_ms(1);
    visit_free();
    check(g_game->digital() == (B(32) | B(55)), "timing: then it runs, and the step queued after it");
    gi::unsubscribe(play);
    // two plays are timed on their own: neither waits for the other's
    bound_play();
    g_done = Done{};
    const KilnHandle a = new_play(), b = new_play();
    queue(a, step_of(KILN_GAME_STEP_HOLD, JU), 1);
    advance_ms(400);
    queue(b, step_of(KILN_GAME_STEP_HOLD, SN), 2);
    visit_free();
    check(g_game->digital() == (B(32) | B(55)), "timing: another play's first step starts at the first sample too");
}

void test_first_steps_end() {
    // the play ends while its steps wait
    bound_play();
    g_done = Done{};
    KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 2);
    gi::unsubscribe(play);
    check(g_done.results.size() == 2 && refused_with(0, 1, KILN_GAME_REFUSED_ENDED) && refused_with(1, 2, KILN_GAME_REFUSED_ENDED),
          "waiting: unsubscribe: ENDED, in order, before it returns", results_text());
    visit_free();
    check(g_game->digital() == 0, "waiting: and nothing is played");
    // its owner is revoked: no calls
    bound_play();
    g_done = Done{};
    queue(new_play(), step_of(KILN_GAME_STEP_HOLD, P), 3);
    gi::owner_gone(kOwner);
    visit_free();
    advance_ms(5000);
    client_steps(5);
    check(g_done.results.empty() && g_game->digital() == 0, "waiting: a revoked owner: no call, nothing played", results_text());
    // the client world ends
    bound_play();
    g_done = Done{};
    queue(new_play(), step_of(KILN_GAME_STEP_HOLD, P), 4);
    gi::session_ended(3);
    check(g_done.results.size() == 1 && refused_with(0, 4, KILN_GAME_REFUSED_WORLD_ENDED), "waiting: the session ends: WORLD_ENDED",
          results_text());
    // the first sample comes with a gate closed: as any step at a closed gate
    bound_play();
    g_done = Done{};
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 5);
    gi::GateFacts menu = kOpen;
    menu.kiln_ui = true;
    gi::publish_gate(menu);
    visit_free();
    check(g_done.results.size() == 1 && refused_with(0, 5, KILN_GAME_REFUSED_GATE) && g_game->digital() == 0,
          "waiting: the first sample at a closed gate: GATE", results_text());
    // the player changes while a later step waits for its time: NO_PLAYER, as any step of the player before
    bound_play();
    g_done = Done{};
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 6);
    advance_ms(300);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 7);
    visit_free();
    gi::observe({g_game->rec(), g_game->in(), g_game->w(), kPlayer + 1, 3, ++g_version}, kGame);
    check(g_done.results.size() == 2 && refused_with(0, 6, KILN_GAME_REFUSED_NO_PLAYER) && refused_with(1, 7, KILN_GAME_REFUSED_NO_PLAYER),
          "waiting: a new player after the first sample: NO_PLAYER", results_text());
    // a gate closes while a later step waits for its time: GATE, as any step of this player
    bound_play();
    g_done = Done{};
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 8);
    advance_ms(300);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 9);
    visit_free();
    gi::publish_gate(menu);
    visit_free();
    check(g_done.results.size() == 2 && refused_with(0, 8, KILN_GAME_REFUSED_GATE) && refused_with(1, 9, KILN_GAME_REFUSED_GATE),
          "waiting: a gate closes after the first sample: GATE", results_text());
    // the samples are still another session's: the step waits for its own session's
    bound_play();
    g_done = Done{};
    visit_free();
    g_live = 4;
    queue(new_play(), step_of(KILN_GAME_STEP_HOLD, JU), 10);
    visit_free();
    check(g_done.results.empty() && g_game->digital() == 0, "waiting: another session's sample does not play it", results_text());
    g_game->set_digital(0);
    visit(4);
    check(g_done.results.empty() && g_game->digital() == B(32), "waiting: its own session's does", results_text());
}

void test_first_steps_wait_a_second() {
    bound_play();
    g_done = Done{};
    const KilnHandle play = new_play();
    KilnGameInputResult now{};
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1, &now);
    client_steps(10);
    advance_ms(400);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 2);
    advance_ms(599);
    client_steps(10);
    check(now.status == KILN_GAME_RESULT_QUEUED && g_done.results.empty(), "cap: 999 ms without a sample: still waiting", results_text());
    advance_ms(1);
    client_steps(1);
    check(g_done.results.size() == 1 && refused_with(0, 1, KILN_GAME_REFUSED_NO_PLAYER) &&
              g_done.results[0].gate == KILN_GAME_INPUT_GATE_OPEN && !g_done.results[0].samples,
          "cap: a second without one: NO_PLAYER, through done", results_text());
    advance_ms(400);
    client_steps(1);
    check(g_done.results.size() == 2 && refused_with(1, 2, KILN_GAME_REFUSED_NO_PLAYER), "cap: each step has its own second", results_text());
    // a done that ends the play: the rest ENDED
    bound_play();
    g_done = Done{};
    const KilnHandle p2 = new_play();
    queue(p2, step_of(KILN_GAME_STEP_HOLD, P), 3);
    queue(p2, step_of(KILN_GAME_STEP_RELEASE, P), 4);
    g_done.unsubscribe = p2;
    client_steps(10);
    advance_ms(1000);
    client_steps(1);
    check(g_done.results.size() == 2 && refused_with(0, 3, KILN_GAME_REFUSED_NO_PLAYER) && refused_with(1, 4, KILN_GAME_REFUSED_ENDED) &&
              gi::subscriptions_for_tests() == 0,
          "cap: unsubscribe from inside done: the rest ENDED, the play gone", results_text());
    // one long client step (a loading hitch) is no second without samples: the sample it brings plays the step
    bound_play();
    g_done = Done{};
    queue(new_play(), step_of(KILN_GAME_STEP_HOLD, JU), 5);
    advance_ms(5000);
    client_steps(1);
    check(g_done.results.empty(), "cap: a second in one long client step does not count", results_text());
    visit_free();
    check(g_game->digital() == B(32), "cap: and its sample plays the step");
    advance_ms(5000);
    client_steps(10);
    check(g_done.results.empty(), "cap: a step that runs has none", results_text());
}

KilnHandle g_sample_play = 0;  // queue_at_sample's play: one PRESS of SNEAK (tag 20) at the next sample
void KILN_CALL queue_at_sample(KilnGameInputSample*, void*) {
    const KilnHandle h = g_sample_play;
    g_sample_play = 0;
    if (h) queue(h, step_of(KILN_GAME_STEP_PRESS, SN), 20);
}

void test_first_steps_reentry_and_limit() {
    // the limit counts the steps that wait
    bound_play();
    g_done = Done{};
    KilnHandle play = new_play();
    KilnGameInputResult now{};
    uint32_t queued = 0;
    for (uint32_t i = 0; i < KILN_GAME_PLAY_MAX_STEPS; ++i)
        if (queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 1, &now) == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED) ++queued;
    const KilnResult full = queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2);
    check(queued == KILN_GAME_PLAY_MAX_STEPS && full == KILN_ERR_BUFFER_TOO_SMALL,
          "limit: KILN_GAME_PLAY_MAX_STEPS waiting steps fill the play", std::to_string(queued) + ", then " + std::to_string(full));
    advance_ms(1000);
    client_steps(3);
    const KilnResult again = queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 3, &now);
    check(g_done.results.size() == KILN_GAME_PLAY_MAX_STEPS && again == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED,
          "limit: they end NO_PLAYER and make room", results_text());
    gi::unsubscribe(play);
    // a done queues a step while it waits: it waits too, with a second of its own, not ended in the same pass
    bound_play();
    g_done = Done{};
    play = new_play();
    g_done.play = play;
    g_done.requeue.push_back(step_of(KILN_GAME_STEP_PRESS, JU));
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 4);
    advance_ms(1000);
    client_steps(3);
    const bool ended = g_done.results.size() == 1 && refused_with(0, 4, KILN_GAME_REFUSED_NO_PLAYER);
    client_steps(3);
    check(ended && g_done.results.size() == 1, "reentry: a step queued from done while steps wait waits too", results_text());
    visit_free();
    check(g_game->digital() == B(32), "reentry: and the first sample plays it");
    gi::unsubscribe(play);
    // a subscriber queues a step at the first sample: behind the waiting steps whose time has not come
    bound_play();
    g_done = Done{};
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 5);
    advance_ms(300);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 6);
    KilnHandle sub = 0;
    g_sample_play = play;
    check(gi::subscribe(client(), kOwner, &queue_at_sample, nullptr, &sub) == KILN_OK, "reentry: a subscriber");
    visit_free();
    check(g_game->digital() == kPrimaryDown && !g_sample_play,
          "reentry: a subscriber's step at the first sample does not overtake the waiting ones");
    advance_ms(300);
    visit_free();
    message_now();
    check((g_game->digital() & B(55)) && !(g_game->digital() & B(0)) && accepted(0, 5) && accepted(1, 6),
          "reentry: it runs with the last of them", results_text());
    gi::unsubscribe(sub);
    gi::unsubscribe(play);
}

void test_play_press() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    KilnGameInputResult now{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, P), 7, &now);
    const uint32_t first = g_version + 1;
    visit();
    check(g_game->digital() == kPrimaryDown, "press: down, as a real key: MainhandAction + RangedCombatShoot (+ _Tap)",
          hex(g_game->digital()));
    message_now();
    check(g_done.results.empty(), "press: still down: no result");
    advance_ms(16);
    g_game->set_digital(0);  // the game's own sample of the next step
    visit();
    check(g_game->digital() == (B(1) | B(3)), "press: up after 16 ms: MainhandAction_Tap and _Release, the down bits gone",
          hex(g_game->digital()));
    check(g_done.results.empty(), "press: decided at the input message");
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED && !g_done.results[0].flags &&
              g_done.results[0].samples == 2 && g_done.results[0].first_step == first &&
              g_done.results[0].last_step == g_version && g_done.tags[0] == 7 && g_done.results[0].first_sequence &&
              g_done.results[0].last_sequence == g_done.results[0].first_sequence + 1,
          "press: ACCEPTED, checked at the message, two samples", g_done.results.empty() ? "" : result_text(g_done.results[0]));
    g_game->set_digital(B(30));
    visit();
    check(g_game->digital() == B(30), "press: over: the game's sample stands");
    // a longer press: no tap past 0.25 s, the Hold bit after it
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, P, 20));
    for (int i = 0; i < 20; ++i) {
        g_game->set_digital(0);
        visit();
        advance_ms(16);
    }
    check(g_game->digital() == (kPrimaryDown | B(2)), "press: down past 0.25 s: MainhandAction_Hold too",
          hex(g_game->digital()));
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(3), "press: up after 0.32 s: _Release, no _Tap", hex(g_game->digital()));
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].samples == 21, "press: 20 down samples and the up one");
    // presses of one action run one after the other, each with its up sample
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 1);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2);
    std::vector<uint64_t> words;
    for (int i = 0; i < 4; ++i) {
        g_game->set_digital(0);
        visit();
        words.push_back(g_game->digital());
        message_now();
    }
    check(words == std::vector<uint64_t>{B(32), 0, B(32), 0} && g_done.results.size() == 2 && g_done.tags[0] == 1 &&
              g_done.tags[1] == 2,
          "press: two presses of jump: down, up, down, up, in order");
    // different actions run side by side
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, BL, 2), 1);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == (B(30) | B(32)), "press: block and jump at the same sample", hex(g_game->digital()));
    message_now();
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(30), "press: jump up, block still down", hex(g_game->digital()));
    message_now();
    check(g_done.results.size() == 1 && g_done.tags[0] == 2, "press: jump decided first");
    gi::unsubscribe(play);
}

void test_play_hold() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == kPrimaryDown, "hold: down", hex(g_game->digital()));
    message_now();
    check(g_done.results.empty(), "hold: no result while held");
    for (int i = 0; i < 5; ++i) {
        advance_ms(60);
        g_game->set_digital(0);
        visit();
        message_now();
    }
    check(g_game->digital() == (kPrimaryDown | B(2)), "hold: past 0.25 s the game's MainhandAction_Hold",
          hex(g_game->digital()));
    KilnGameInputResult now{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, P), 3, &now);
    g_game->set_digital(0);
    visit();
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_DOWN && g_done.tags[0] == 3 &&
              g_game->digital() == (kPrimaryDown | B(2)),
          "hold: a press of the held action: DOWN, the hold goes on");
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 2);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(3), "release: up: _Release, no _Tap after 0.3 s", hex(g_game->digital()));
    message_now();
    check(g_done.results.size() == 2 && g_done.tags[0] == 1 && g_done.tags[1] == 2 &&
              g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[0].samples == 8 &&
              g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[1].samples == 1,
          "release: the hold (7 down samples and the up one) and the release are ACCEPTED");
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 4);
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_NOT_DOWN && g_game->digital() == 0,
          "release: nothing held: NOT_DOWN, nothing written");
    // a short hold of interact: _Tap at the up sample; a long one: _Hold while down
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_HOLD, IN));
    queue(play, step_of(KILN_GAME_STEP_RELEASE, IN));
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(5), "interact: down: ContextualAction");
    advance_ms(100);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(6), "interact: up after 0.1 s: ContextualAction_Tap", hex(g_game->digital()));
    queue(play, step_of(KILN_GAME_STEP_HOLD, IN));
    g_game->set_digital(0);
    visit();
    advance_ms(700);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == (B(5) | B(7)), "interact: down past 0.6 s: ContextualAction_Hold", hex(g_game->digital()));
    gi::unsubscribe(play);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "hold: unsubscribe lets it go: nothing written after");
    // the special: SpecialAbility down, _Tap at a short press, _Hold past 0.6 s
    const KilnHandle sp = new_play();
    queue(sp, step_of(KILN_GAME_STEP_PRESS, SP));
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(9), "special: down: SpecialAbility", hex(g_game->digital()));
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(10), "special: up: SpecialAbility_Tap", hex(g_game->digital()));
    queue(sp, step_of(KILN_GAME_STEP_HOLD, SP));
    g_game->set_digital(0);
    visit();
    advance_ms(650);
    g_game->set_digital(B(9));  // the player holds it too: still the play's
    visit();
    check(g_game->digital() == (B(9) | B(11)), "special: held past 0.6 s: SpecialAbility_Hold", hex(g_game->digital()));
    gi::unsubscribe(sp);
}

// v4 play_held (since 0.2.0-dev.33.23, GameInputPlayer.IsHeld): what this play keeps down at its last sample, a do's get.
void test_play_held() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    uint32_t down = 0xffffffffu;
    const auto held = [&](KilnHandle h) {
        down = 0xffffffffu;
        return gi::play_held(client(), h, &down);
    };
    check(gi::play_held(client(), play, nullptr) == KILN_ERR_INVALID_ARGUMENT, "held: out NULL");
    check(held(play) == KILN_OK && down == 0, "held: a new play keeps nothing down", hex(down));
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1);
    check(held(play) == KILN_OK && down == 0, "held: a queued hold is not down before its first sample", hex(down));
    g_game->set_digital(0);
    visit();
    message_now();
    check(held(play) == KILN_OK && down == A(P), "held: a hold is down from its first sample", hex(down));
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU, 2), 2);
    g_game->set_digital(0);
    visit();
    message_now();
    check(held(play) == KILN_OK && down == (A(P) | A(JU)), "held: a press is down for its samples", hex(down));
    g_game->set_digital(0);
    visit();
    message_now();
    g_game->set_digital(0);
    visit();  // the press's up sample
    message_now();
    check(held(play) == KILN_OK && down == A(P) && g_done.results.size() == 1 && g_done.tags[0] == 2,
          "held: a press is up after its up sample; the hold goes on", hex(down));
    g_game->set_digital(B(30));  // the player's own block is not this play's
    visit();
    message_now();
    check(held(play) == KILN_OK && down == A(P), "held: the keys' own actions are not the play's", hex(down));
    const KilnHandle other = new_play();
    queue(other, step_of(KILN_GAME_STEP_HOLD, SN), 3);
    g_game->set_digital(0);
    visit();
    message_now();
    check(held(play) == KILN_OK && down == A(P), "held: another play's hold is not this one's", hex(down));
    check(held(other) == KILN_OK && down == A(SN), "held: each play its own", hex(down));
    queue(play, step_of(KILN_GAME_STEP_RELEASE, P), 4);
    g_game->set_digital(0);
    visit();
    message_now();
    check(held(play) == KILN_OK && down == 0, "held: a release lets it go", hex(down));
    gi::publish_gate({true, true, 5, false, true});  // the map
    g_game->set_digital(0);
    visit();
    check(held(other) == KILN_OK && down == 0, "held: a closed gate lets go of everything", hex(down));
    gi::publish_gate(kOpen);
    gi::unsubscribe(other);
    check(held(other) == KILN_ERR_NOT_FOUND && down == 0, "held: an ended play: NOT_FOUND, nothing down");
    check(held(12345) == KILN_ERR_NOT_FOUND && down == 0, "held: not a play: NOT_FOUND");
    KilnHandle sub = 0;
    Seen seen;
    gi::subscribe(client(), kOwner, &on_sample, &seen, &sub);
    check(held(sub) == KILN_ERR_NOT_FOUND, "held: a subscription is not a play");
    gi::unsubscribe(sub);
    const gi::Env server{false, true, 3, &alive};
    down = 7;
    check(gi::play_held(server, play, &down) == KILN_ERR_UNAVAILABLE && down == 0, "held: a server has none");
    gi::unsubscribe(play);
}

// v5 held_in_game (since 1.0, GameInput.IsHeldInGame): what the game goes on with: the keys, every mod's presses and
// holds, less what is released
void test_held_in_game() {
    bound_play();
    g_done = Done{};
    uint32_t held = 0xffffffffu;
    const auto read = [&] {
        held = 0xffffffffu;
        return gi::held_in_game(client(), &held);
    };
    check(gi::held_in_game(client(), nullptr) == KILN_ERR_INVALID_ARGUMENT, "in game: out NULL");
    check(read() == KILN_OK && held == 0, "in game: nothing before a sample", hex(held));
    g_game->set_digital(B(30));  // the player's own block
    visit();
    check(read() == KILN_OK && held == A(BL), "in game: the keys alone with nobody subscribed", hex(held));
    const KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P), 1);
    g_game->set_digital(B(30));
    visit();
    check(read() == KILN_OK && held == (A(BL) | A(P)), "in game: a play's hold with the keys", hex(held));
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    check(s.held == A(BL), "in game: the sample stays the keys' alone", hex(s.held));
    Seen seen;
    seen.release = A(BL);
    KilnHandle sub = 0;
    gi::subscribe(client(), kOwner, &on_sample, &seen, &sub);
    g_game->set_digital(B(30));
    visit();
    check(read() == KILN_OK && held == A(P), "in game: a released key is not held for the game", hex(held));
    seen.release = 0;
    seen.press = A(JU);
    g_game->set_digital(0);
    visit();
    check(read() == KILN_OK && held == (A(P) | A(JU)), "in game: a handler's press", hex(held));
    gi::publish_gate({true, true, 5, false, true});  // the map: nothing of Kiln's is written
    g_game->set_digital(0);
    visit();
    check(read() == KILN_OK && held == 0, "in game: a closed gate leaves the keys alone", hex(held));
    gi::publish_gate(kOpen);
    gi::unsubscribe(sub);
    g_game->set_digital(B(30));
    visit();
    advance_ms(300);
    check(read() == KILN_OK && held == 0, "in game: stale after 250 ms", hex(held));
    g_game->set_digital(B(30));
    visit();
    gi::session_ended(3);
    check(read() == KILN_OK && held == 0, "in game: gone with the client world", hex(held));
    // a write that fails: what is left in the action word is what the game gets
    g_live = 4;  // the next client world
    gi::publish_gate(kOpen);  // that world's Pre
    const KilnHandle dodge = new_play();
    const KilnGameInputStep left = with_stick(step_of(KILN_GAME_STEP_HOLD, DO), -1.0f, 0.0f);
    queue(dodge, left);
    const auto again = [&](uintptr_t fault_at) {
        g_game->set_digital(B(30));
        g_write_fault_at = fault_at;
        visit(4);
        return read() == KILN_OK;
    };
    check(again(0) && held == (A(BL) | A(DO)), "in game: the dodge in the next world", hex(held));
    check(again(g_game->rec() + kStick) && g_game->digital() != B(30) && held == (A(BL) | A(DO)),
          "in game: the stick's write failed, the dodge is down", hex(held));
    queue(dodge, left);  // the fault ended the first one
    const uint64_t faults = gi::stats().faults;
    check(again(g_game->rec() + 936) && gi::stats().faults == faults + 1 && g_game->digital() == B(30) && held == A(BL),
          "in game: the presses' write failed, the keys alone", hex(held));
    gi::unsubscribe(dodge);
    const gi::Env server{false, true, 3, &alive};
    held = 7;
    check(gi::held_in_game(server, &held) == KILN_ERR_UNAVAILABLE && held == 0, "in game: a server has none");
    gi::unsubscribe(play);
}

void test_play_stick() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    queue(play, with_stick(step_of(KILN_GAME_STEP_PRESS, DO, 2), -1.0f, 0.0f), 1);
    float xy[2] = {};
    set_stick(0.0f, 1.0f);  // the player walks forward (the game's fill)
    visit();
    stick_of(xy);
    check(g_game->digital() == B(31) && xy[0] == -1.0f && xy[1] == 0.0f, "stick: dodge with the stick left");
    message_now();
    set_stick(0.0f, 1.0f);
    g_game->set_digital(0);
    visit();
    stick_of(xy);
    check(g_game->digital() == B(31) && xy[0] == -1.0f && xy[1] == 0.0f, "stick: written at every down sample");
    message_now();
    set_stick(0.0f, 1.0f);
    g_game->set_digital(0);
    visit();
    stick_of(xy);
    check(g_game->digital() == 0 && xy[0] == 0.0f && xy[1] == 1.0f, "stick: the up sample keeps the game's stick");
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED, "stick: accepted");
    // a later step's stick wins
    queue(play, with_stick(step_of(KILN_GAME_STEP_HOLD, SPR), 0.0f, 1.0f));
    queue(play, with_stick(step_of(KILN_GAME_STEP_PRESS, DO), 1.0f, 0.0f));
    set_stick(0, 0);
    g_game->set_digital(0);
    visit();
    stick_of(xy);
    check(g_game->digital() == (B(53) | B(31)) && xy[0] == 1.0f && xy[1] == 0.0f, "stick: the later step's stick");
    // the guard: the game skips its writer for a step: Kiln's down bits and stick come back out of that message
    message_now();
    message_later();
    stick_of(xy);
    check(g_game->digital() == 0 && xy[0] == 0.0f && xy[1] == 0.0f,
          "guard: a skipped writer: the play's bits and stick taken back", hex(g_game->digital()));
    g_done = Done{};
    set_stick(0, 0);
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 2 && g_done.results[0].reason == KILN_GAME_REFUSED_SKIPPED &&
              g_done.results[1].reason == KILN_GAME_REFUSED_SKIPPED && g_game->digital() == 0,
          "guard: the steps that were down end SKIPPED (the game saw them go up)",
          g_done.results.empty() ? "" : result_text(g_done.results[0]));
    gi::unsubscribe(play);
}

void test_play_select() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    queue(play, select_of(3, false), 1);
    visit();
    check(g_game->record[0x5a4] == 1 && g_game->record[0x5a5] == 3, "select: an absolute slot, as a slot key");
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[0].samples == 1,
          "select: accepted at the message");
    g_game->select(0, 0);
    visit();
    check(g_game->selection_zero(), "select: one sample only");
    queue(play, select_of(-1, true), 2);
    visit();
    check(g_game->record[0x5a4] == 0 && g_game->record[0x5a5] == 0xff, "select: a relative step, as a wheel notch");
    message_later();  // the writer skipped: the selection comes out (no second step)
    check(g_game->selection_zero(), "guard: a skipped writer: the selection is zeroed");
    visit();  // the next sample decides it, unchecked
    check(g_done.results.size() == 2 && (g_done.results[1].flags & KILN_GAME_RESULT_UNCHECKED), "select: decided unchecked");
    // a Kiln hold of the action bar wins
    KilnGameInputHold bar{sizeof(KilnGameInputHold), KILN_GAME_HOLD_ACTIONBAR, 0, 0};
    KilnHandle h = 0;
    gi::hold(client(), kOther, &bar, &h);
    g_done = Done{};
    queue(play, select_of(2, false), 3);
    g_game->select(1, 5);
    visit();
    check(g_game->selection_zero() && g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_BLOCKED,
          "select: the action bar held by a hold: BLOCKED");
    gi::unsubscribe(h);
    gi::unsubscribe(play);
}

// SELECT_AMMO: the same input of the ammunition's own field, a spell of the staff in hand
constexpr uint32_t kAmmo = 0x5a6;  // beside the action bar's (27410447: 0x5ac and 0x5ae)
gi::Install ammo_installer(gi::Layout* l, const char**) {
    *l = play_layout();
    l->ammo = kAmmo;
    return gi::Install::Bound;
}
void test_play_ammo() {
    fresh();
    gi::actionbar_unbound(nullptr);
    gi::stick_unbound(nullptr);
    gi::set_installer(&ammo_installer);
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    gi::publish_gate(kOpen);
    g_done = Done{};
    const auto ammo_of = [](int32_t slot, bool relative) {
        KilnGameInputStep st = select_of(slot, relative);
        st.kind = KILN_GAME_STEP_SELECT_AMMO;
        return st;
    };
    const auto ammo = [](int absolute, int selection) {
        return g_game->record[kAmmo] == absolute && g_game->record[kAmmo + 1] == static_cast<uint8_t>(selection);
    };
    const auto game_sample = [] {  // the game's fill zeroes both selections, then Kiln's observation
        g_game->set_digital(0);
        g_game->select(0, 0);
        g_game->record[kAmmo] = g_game->record[kAmmo + 1] = 0;
        visit();
    };
    visit();
    const KilnHandle play = new_play();
    queue(play, ammo_of(3, false), 1);
    game_sample();
    check(ammo(1, 3) && g_game->selection_zero() && g_game->digital() == 0, "ammo: an absolute place, in its own field only");
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[0].samples == 1 &&
              !g_done.results[0].flags,
          "ammo: accepted at the message");
    game_sample();
    check(ammo(0, 0), "ammo: one sample only");
    queue(play, ammo_of(0, false), 2);
    game_sample();
    check(ammo(1, 0), "ammo: the first place is a selection too");
    message_now();
    queue(play, ammo_of(-1, true), 3);
    game_sample();
    check(ammo(0, -1), "ammo: a relative step");
    message_later();  // the game skipped its writer: no second step
    check(ammo(0, 0), "ammo: a skipped writer: the selection is zeroed");
    game_sample();
    check(g_done.results.size() == 3 && (g_done.results[2].flags & KILN_GAME_RESULT_UNCHECKED), "ammo: decided unchecked");
    // a spell chosen while the aim and the attack are held, and a slot at the same sample: side by side
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_HOLD, S), 4);
    queue(play, ammo_of(2, false), 5);
    queue(play, select_of(6, false), 6);
    queue(play, ammo_of(1, false), 7);
    game_sample();
    check(g_game->digital() == B(50) && ammo(1, 2) && g_game->record[0x5a4] == 1 && g_game->record[0x5a5] == 6,
          "ammo: beside a hold and a slot at one sample", hex(g_game->digital()));
    message_now();
    check(g_done.results.size() == 2 && g_done.tags[0] == 5 && g_done.tags[1] == 6, "ammo: both answered, the hold goes on");
    game_sample();
    check(ammo(1, 1) && g_game->selection_zero(), "ammo: the next one at the next sample, in order");
    message_now();
    // the record changed before the message: CHANGED
    g_done = Done{};
    queue(play, ammo_of(4, false), 8);
    game_sample();
    g_game->record[kAmmo + 1] = 9;
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED, "ammo: changed under it: CHANGED");
    // two plays at one sample: the later one's; a hold of the action bar does not keep it
    g_done = Done{};
    KilnGameInputHold bar{sizeof(KilnGameInputHold), KILN_GAME_HOLD_ACTIONBAR, 0, 0};
    KilnHandle h = 0;
    gi::hold(client(), kOther, &bar, &h);
    const KilnHandle second = new_play();
    queue(play, ammo_of(1, false), 9);
    queue(second, ammo_of(5, false), 10);
    game_sample();
    check(ammo(1, 5) && g_done.results.size() == 1 && g_done.tags[0] == 9 && g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED,
          "ammo: two plays: the later play's, the other CHANGED");
    message_now();
    check(g_done.results.size() == 2 && g_done.tags[1] == 10 && g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED,
          "ammo: two plays: the written one ACCEPTED, the action bar's hold aside");
    gi::unsubscribe(h);
    gi::unsubscribe(second);
    // a closed gate refuses it and writes nothing
    g_done = Done{};
    queue(play, ammo_of(1, false), 11);
    gi::publish_gate({true, true, 9, false, true});
    game_sample();
    check(ammo(0, 0) && g_done.results.size() == 2 && g_done.results[1].reason == KILN_GAME_REFUSED_GATE,
          "ammo: a menu: the hold and it are refused GATE");
    gi::publish_gate(kOpen);
    // what a step may hold
    for (const int32_t slot : {-1, 128}) check(queue(play, ammo_of(slot, false)) == KILN_ERR_INVALID_ARGUMENT, "ammo: a place outside 0..127");
    for (const int32_t step : {0, -129, 128}) check(queue(play, ammo_of(step, true)) == KILN_ERR_INVALID_ARGUMENT, "ammo: a step of 0 or outside -128..127");
    KilnGameInputStep bad = ammo_of(1, false);
    bad.action = 1;
    check(queue(play, bad) == KILN_ERR_INVALID_ARGUMENT, "ammo: it takes no action");
    bad = with_stick(ammo_of(1, false), 1, 0);
    check(queue(play, bad) == KILN_ERR_INVALID_ARGUMENT, "ammo: it takes no stick");
    bad = ammo_of(1, false);
    bad.kind = KILN_GAME_STEP_SELECT_AMMO + 1;
    check(queue(play, bad) == KILN_ERR_INVALID_ARGUMENT, "step: the next kind is unknown");
    gi::unsubscribe(play);
    // a build without the field: refused at once, and the action bar's still works
    bound_play();
    visit();
    const KilnHandle old = new_play();
    KilnGameInputResult now{};
    check(queue(old, ammo_of(1, false), 0, &now) == KILN_OK && now.status == KILN_GAME_RESULT_REFUSED &&
              now.reason == KILN_GAME_REFUSED_UNSUPPORTED,
          "ammo: a build without its field: UNSUPPORTED at once", result_text(now));
    check(queue(old, select_of(1, false), 0, &now) == KILN_OK && now.status == KILN_GAME_RESULT_QUEUED, "ammo: the action bar is not its field");
    gi::unsubscribe(old);
}

// Two plays of one action are two keys bound to it: down wins over the other's up sample, which is refused CHANGED.
void test_play_two() {
    bound_play();
    g_done = Done{};
    visit();
    for (int order = 0; order < 2; ++order) {  // the holding play's slot first, then the pressing play's first
        g_done = Done{};
        KilnHandle first = new_play(), second = new_play();
        const KilnHandle holder = order ? second : first, presser = order ? first : second;
        const std::string tag = order ? " (presser first)" : " (holder first)";
        queue(holder, step_of(KILN_GAME_STEP_HOLD, P), 1);
        queue(presser, step_of(KILN_GAME_STEP_PRESS, P), 2);
        g_game->set_digital(0);
        visit();
        check(g_game->digital() == kPrimaryDown, ("two: both down" + tag).c_str(), hex(g_game->digital()));
        message_now();
        advance_ms(16);
        g_game->set_digital(0);
        visit();
        check(g_game->digital() == kPrimaryDown, ("two: the press's up sample writes nothing: the hold keeps it down" + tag).c_str(),
              hex(g_game->digital()));
        check(g_done.results.size() == 1 && g_done.tags[0] == 2 && g_done.results[0].status == KILN_GAME_RESULT_REFUSED &&
                  g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED,
              ("two: the press is refused CHANGED at once" + tag).c_str(),
              g_done.results.empty() ? "" : result_text(g_done.results[0]));
        message_now();
        check(g_done.results.size() == 1, ("two: the hold goes on" + tag).c_str());
        queue(holder, step_of(KILN_GAME_STEP_RELEASE, P), 3);
        g_game->set_digital(0);
        visit();
        check(g_game->digital() == (B(1) | B(3)), ("two: the hold's release: up, as one key" + tag).c_str(), hex(g_game->digital()));
        message_now();
        check(g_done.results.size() == 3 && g_done.tags[1] == 1 && g_done.tags[2] == 3 &&
                  g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[2].status == KILN_GAME_RESULT_ACCEPTED,
              ("two: the hold and its release ACCEPTED" + tag).c_str());
        gi::unsubscribe(first);
        gi::unsubscribe(second);
    }
    // two holds: down while either is; each adds its own hold bits; the first let go is CHANGED, the last ACCEPTED
    g_done = Done{};
    const KilnHandle a = new_play(), b = new_play();
    queue(a, step_of(KILN_GAME_STEP_HOLD, P), 1);
    g_game->set_digital(0);
    visit();
    message_now();
    advance_ms(300);
    queue(b, step_of(KILN_GAME_STEP_HOLD, P), 2);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == (kPrimaryDown | B(2)), "two holds: the older one's MainhandAction_Hold stays",
          hex(g_game->digital()));
    message_now();
    queue(a, step_of(KILN_GAME_STEP_RELEASE, P), 3);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == kPrimaryDown, "two holds: one let go, the other keeps it down (its own bits only)",
          hex(g_game->digital()));
    check(g_done.results.size() == 2 && g_done.tags[0] == 1 && g_done.tags[1] == 3 &&
              g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED && g_done.results[1].reason == KILN_GAME_REFUSED_CHANGED,
          "two holds: the hold let go and its release: CHANGED (the game saw no release)");
    queue(b, step_of(KILN_GAME_STEP_RELEASE, P), 4);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == (B(1) | B(3)), "two holds: the last let go: up", hex(g_game->digital()));
    message_now();
    check(g_done.results.size() == 4 && g_done.results[2].status == KILN_GAME_RESULT_ACCEPTED &&
              g_done.results[3].status == KILN_GAME_RESULT_ACCEPTED,
          "two holds: the last hold and its release ACCEPTED");
    // two selections at one sample: the later play's is written, the other's CHANGED
    g_done = Done{};
    queue(a, select_of(1, false), 5);
    queue(b, select_of(4, false), 6);
    g_game->select(0, 0);
    visit();
    check(g_game->record[0x5a4] == 1 && g_game->record[0x5a5] == 4, "two selects: the later play's slot");
    check(g_done.results.size() == 1 && g_done.tags[0] == 5 && g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED,
          "two selects: the replaced one CHANGED at once");
    message_now();
    check(g_done.results.size() == 2 && g_done.tags[1] == 6 && g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED,
          "two selects: the written one ACCEPTED");
    // the guard: a play's down action the game's own sample already had is still the play's: a skipped writer ends it
    g_done = Done{};
    queue(a, step_of(KILN_GAME_STEP_HOLD, P), 7);
    g_game->set_digital(kPrimaryDown);  // the player holds it too
    visit();
    check(g_game->digital() == kPrimaryDown, "guard: the play's bits are the game's own here");
    message_now();
    message_later();
    check(g_game->digital() == kPrimaryDown, "guard: nothing of Kiln's to take back");
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_done.tags[0] == 7 && g_done.results[0].reason == KILN_GAME_REFUSED_SKIPPED,
          "guard: the hold still ends SKIPPED", g_done.results.empty() ? "" : result_text(g_done.results[0]));
    gi::unsubscribe(a);
    gi::unsubscribe(b);
}

void test_play_gates() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, BL), 1);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU, 5), 2);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 3);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == (B(30) | B(32)), "gates: open: written");
    message_now();
    gi::publish_gate({true, true, 5, false, true});  // the map
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0 && g_done.results.size() == 3 && g_done.results[0].reason == KILN_GAME_REFUSED_GATE &&
              g_done.results[0].gate == KILN_GAME_INPUT_GATE_GAME_MENU && g_done.results[2].reason == KILN_GAME_REFUSED_GATE &&
              g_done.tags[0] == 1 && g_done.tags[2] == 3,
          "gates: a game menu: every step GATE (and which), nothing written, nothing stuck");
    gi::publish_gate(kOpen);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "gates: open again: nothing comes back");
    // unfocused: only what asked for it
    g_done = Done{};
    const KilnHandle bg = new_play(KILN_GAME_INPUT_WHILE_UNFOCUSED);
    Seen plain, flagged;
    KilnHandle s1 = 0, s2 = 0, r1 = 0, hh = 0;
    gi::subscribe(client(), kOwner, &on_sample, &plain, &s1);
    gi::subscribe2(client(), kOwner, KILN_GAME_INPUT_WHILE_UNFOCUSED, &on_sample, &flagged, &s2);
    gi::repeat(client(), kOwner, S, 100, &cond, nullptr, &r1);
    KilnGameInputHold rel{sizeof(KilnGameInputHold), 0, A(BL), 0};
    gi::hold(client(), kOwner, &rel, &hh);
    queue(play, step_of(KILN_GAME_STEP_HOLD, SN), 4);
    queue(bg, step_of(KILN_GAME_STEP_HOLD, SPR), 5);
    gi::publish_gate({true, true, gi::kHudInGame, false, false});
    g_game->set_digital(B(30));  // the player blocks
    visit();
    check(g_game->digital() == (B(30) | B(53)), "unfocused: the flagged play's sprint; no repeat, no hold, no plain play",
          hex(g_game->digital()));
    check(plain.samples.empty() && flagged.samples.size() == 1 && flagged.samples[0].gate == KILN_GAME_INPUT_GATE_UNFOCUSED,
          "unfocused: only the flagged subscriber is asked, and told the gate");
    check(g_done.results.size() == 1 && g_done.tags[0] == 4 && g_done.results[0].reason == KILN_GAME_REFUSED_GATE &&
              g_done.results[0].gate == KILN_GAME_INPUT_GATE_UNFOCUSED,
          "unfocused: the plain play's step: GATE UNFOCUSED");
    message_now();
    gi::publish_gate({true, false, gi::kHudInGame, false, false});  // not playing (and unfocused)
    g_done = Done{};
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0 && g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_GATE &&
              g_done.results[0].gate == KILN_GAME_INPUT_GATE_NOT_PLAYING && flagged.samples.size() == 1,
          "unfocused: every other gate still closes the flagged ones");
    gi::publish_gate({true, true, gi::kHudInGame, false, false});
    gi::unsubscribe(s2);
    gi::unsubscribe(bg);
    flagged.samples.clear();
    g_game->set_digital(0);
    visit();
    check(plain.samples.empty() && g_game->digital() == 0, "unfocused: nobody flagged: as before (nobody asked)");
    gi::publish_gate(kOpen);
    g_game->set_digital(0);
    visit();
    check(plain.samples.size() == 1 && g_game->digital() == B(50), "focused again: the plain subscriber and the repeat",
          hex(g_game->digital()));
    // a hold's release wins over a play: BLOCKED
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, BL), 6);
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_BLOCKED, "hold: a released action: BLOCKED");
    gi::unsubscribe(s1);
    gi::unsubscribe(r1);
    gi::unsubscribe(hh);
    gi::unsubscribe(play);
    // a hold that starts releasing an action at the sample a play lets go of it: the hold wins there too, no release bits
    g_done = Done{};
    const KilnHandle rp = new_play();
    queue(rp, step_of(KILN_GAME_STEP_HOLD, P), 7);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == kPrimaryDown, "hold: the play's primary down", hex(g_game->digital()));
    message_now();
    advance_ms(16);
    queue(rp, step_of(KILN_GAME_STEP_RELEASE, P), 8);
    KilnGameInputHold relp{sizeof(KilnGameInputHold), 0, A(P), 0};
    KilnHandle hp = 0;
    gi::hold(client(), kOther, &relp, &hp);
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0 && g_done.results.size() == 2 && g_done.tags[0] == 7 && g_done.tags[1] == 8 &&
              g_done.results[0].reason == KILN_GAME_REFUSED_BLOCKED && g_done.results[1].reason == KILN_GAME_REFUSED_BLOCKED,
          "hold: a play's release of an action a hold releases: nothing written, the hold and the release BLOCKED",
          hex(g_game->digital()));
    gi::unsubscribe(hp);
    gi::unsubscribe(rp);
}

int g_guard_calls = 0;
bool fault_guard(KilnGameInputDoneFn, const KilnGameInputResult*, void*) {
    ++g_guard_calls;
    return false;
}

void test_play_results() {
    bound_play();
    g_done = Done{};
    visit();
    KilnHandle play = new_play();
    // CHANGED: the record is not what Kiln wrote when the message copies it
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 1);
    g_game->set_digital(0);
    visit();
    message_now();
    g_game->set_digital(0);
    visit();
    g_game->set_digital(B(32));  // something wrote jump down again before the message
    message_now();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_REFUSED &&
              g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED,
          "results: the message copied another word: CHANGED");
    // UNCHECKED: no message of that sample, the next sample decides
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 2);
    g_game->set_digital(0);
    visit();
    g_game->set_digital(0);
    visit();
    message_later();  // a message of another step: not this sample's
    check(g_done.results.empty(), "results: another step's message checks nothing");
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED &&
              (g_done.results[0].flags & KILN_GAME_RESULT_UNCHECKED),
          "results: no message of its sample: ACCEPTED, UNCHECKED");
    // a new local player: NO_PLAYER; the session ends: WORLD_ENDED
    g_done = Done{};
    queue(play, step_of(KILN_GAME_STEP_HOLD, BL), 3);
    g_game->set_digital(0);
    visit();
    gi::observe({g_game->rec(), g_game->in(), g_game->w(), kPlayer + 1, 3, ++g_version}, kGame);
    check(g_done.results.size() == 1 && g_done.results[0].reason == KILN_GAME_REFUSED_NO_PLAYER, "results: a new player: NO_PLAYER");
    g_done = Done{};
    visit();
    queue(play, step_of(KILN_GAME_STEP_HOLD, BL), 4);
    g_game->set_digital(0);
    visit();
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 5);
    gi::session_ended(3);
    check(g_done.results.size() == 2 && g_done.results[0].reason == KILN_GAME_REFUSED_WORLD_ENDED &&
              g_done.results[1].reason == KILN_GAME_REFUSED_WORLD_ENDED &&
              g_done.results[0].gate == KILN_GAME_INPUT_GATE_NOT_PLAYING,
          "results: the session ends: every step WORLD_ENDED");
    // a revoked owner: no calls
    bound_play();
    g_done = Done{};
    visit();
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, BL), 6);
    visit();
    gi::owner_gone(kOwner);
    check(g_done.results.empty() && gi::subscriptions_for_tests() == 0, "results: a revoked owner's play ends without calls");
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "results: and its hold is let go");
    // a faulting done: the play ends without further calls
    play = new_play();
    gi::set_done_guard(&fault_guard);
    g_guard_calls = 0;
    queue(play, step_of(KILN_GAME_STEP_RELEASE, BL), 7);
    queue(play, step_of(KILN_GAME_STEP_RELEASE, JU), 8);
    queue(play, step_of(KILN_GAME_STEP_PRESS, JU), 9);
    visit();
    check(g_guard_calls == 1 && gi::subscriptions_for_tests() == 0 && gi::stats().sub_faults == 1,
          "results: a faulting done ends its play, once");
    gi::set_done_guard(nullptr);
    // a faulted write: this sample's steps FAULT, the ones down end at the next sample
    g_done = Done{};
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, BL), 10);
    queue(play, select_of(1, false), 11);
    g_write_fault = true;
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_done.tags[0] == 11 && g_done.results[0].reason == KILN_GAME_REFUSED_FAULT,
          "results: a faulted write: the select FAULT at once");
    g_write_fault = false;
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 2 && g_done.tags[1] == 10 && g_done.results[1].reason == KILN_GAME_REFUSED_FAULT,
          "results: and the hold at the next sample");
    gi::unsubscribe(play);
}

void test_play_reentry() {
    bound_play();
    g_done = Done{};
    visit();
    const KilnHandle play = new_play();
    g_done.play = play;
    // a done queues the next step: it runs from the next sample
    g_done.requeue.push_back(step_of(KILN_GAME_STEP_PRESS, JU));
    queue(play, step_of(KILN_GAME_STEP_RELEASE, BL), 1);  // NOT_DOWN at the next sample
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 1 && g_game->digital() == 0, "reentry: the step queued from done waits a sample");
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == B(32), "reentry: and then runs");
    message_now();
    g_game->set_digital(0);
    visit();
    message_now();
    check(g_done.results.size() == 2 && g_done.tags[1] == 99 && g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED,
          "reentry: its own result");
    // a done that ends its play: the other steps ENDED right after
    g_done.results.clear();
    g_done.tags.clear();
    g_done.unsubscribe = play;
    queue(play, step_of(KILN_GAME_STEP_RELEASE, BL), 2);
    queue(play, step_of(KILN_GAME_STEP_HOLD, SN), 3);
    queue(play, step_of(KILN_GAME_STEP_PRESS, SN), 4);
    g_game->set_digital(0);
    visit();
    check(g_done.results.size() == 3 && g_done.results[0].reason == KILN_GAME_REFUSED_NOT_DOWN &&
              g_done.results[1].reason == KILN_GAME_REFUSED_ENDED && g_done.results[2].reason == KILN_GAME_REFUSED_ENDED &&
              gi::subscriptions_for_tests() == 0,
          "reentry: unsubscribe from inside done: the rest ENDED, the play gone",
          g_done.results.size() > 1 ? result_text(g_done.results[1]) : "");
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == 0, "reentry: nothing written after");
}

void test_play_threads() {
    // plays and steps from another thread while the main thread samples (tsan): every step decided once
    bound_play();
    g_done = Done{};
    visit();
    std::atomic<bool> stop{false};
    std::atomic<int> queued{0};
    std::thread t([&] {
        for (int i = 0; i < 300; ++i) {
            KilnHandle h = 0;
            if (gi::play(client(), kOther, 0, &on_done, &h) != KILN_OK) continue;
            for (int j = 0; j < 3; ++j) {
                KilnGameInputResult now{};
                if (queue(h, step_of(KILN_GAME_STEP_PRESS, static_cast<uint32_t>(j % 3 == 0 ? JU : BL)), 0, &now) == KILN_OK &&
                    now.status == KILN_GAME_RESULT_QUEUED)
                    queued.fetch_add(1);
            }
            gi::unsubscribe(h);
        }
        stop = true;
    });
    while (!stop) {
        g_game->set_digital(0);
        visit();
        message_now();
    }
    t.join();
    check(static_cast<int>(g_done.results.size()) == queued.load(), "threads: every queued step decided once",
          std::to_string(g_done.results.size()) + " of " + std::to_string(queued.load()));
}

void test_first_step_threads() {
    // steps from another thread around each session's first sample (tsan): decided once, and the first sample's thread
    // never takes a step queued beside it for another player's
    bound_play();
    g_done = Done{};
    std::atomic<int> queued{0}, bad{0};
    uint32_t session = 3;
    for (int round = 0; round < 200; ++round, ++session) {
        g_live = session;
        gi::publish_gate(kOpen);
        const KilnHandle h = new_play(0, kOther);
        std::atomic<bool> started{false};
        std::thread t([&] {
            for (int j = 0; j < 8; ++j) {
                if (j == 1) started = true;  // the others beside the first samples
                KilnGameInputResult now{};
                if (queue(h, step_of(KILN_GAME_STEP_PRESS, JU), 0, &now) != KILN_OK || now.status != KILN_GAME_RESULT_QUEUED) ++bad;
                else ++queued;
            }
        });
        while (!started) std::this_thread::yield();
        for (int i = 0; i < 4; ++i) {
            gi::client_step();
            g_game->set_digital(0);
            visit(session);
        }
        t.join();
        gi::session_ended(session);
        gi::unsubscribe(h);
    }
    int no_player = 0;
    for (const auto& r : g_done.results) no_player += r.reason == KILN_GAME_REFUSED_NO_PLAYER;
    check(!bad && static_cast<int>(g_done.results.size()) == queued.load(), "first step, threads: every step queued and decided once",
          std::to_string(g_done.results.size()) + " of " + std::to_string(queued.load()) + ", refused at once " + std::to_string(bad.load()));
    check(no_player == 0, "first step, threads: none NO_PLAYER", std::to_string(no_player));
}

// ---- SECONDARY_ATTACK's aim: the bit by device and item, and the player's toggle setting (docs/re/game-input.md "Aiming") ----
constexpr uint32_t kToggles = 0x598, kMode = 0x5a1;  // client 26430625's toggleConfig and inputMode (as layout()'s others)
constexpr uint64_t kArm = B(50), kBlock = B(30), kCancel = B(13);
gi::Install aim_installer(gi::Layout* l, const char**) {
    gi::Bits b = play_bits();
    b.toggles = kToggles;
    b.input_mode = kMode;
    b.keyboard_mouse = 0;
    *l = play_layout();
    gi::make_layout(b, l);
    return gi::Install::Bound;
}
// The game around it: it writes the player's toggle setting and the device with every sample, and the simulation turns
// each message's word into the inputs it uses (0xea5b90): a toggle flips at each press, anything else is as held.
struct Aim {
    uint64_t setting = 0;  // the player's toggle setting
    uint8_t mode = 0;      // keen::InputMode: 0 KeyboardMouse, 1 Gamepad
    uint64_t prev = 0, on = 0;
    uint64_t toggles() const { uint64_t v; std::memcpy(&v, g_game->record.data() + kToggles, 8); return v; }
    void taken() {  // the message copies the record
        const uint64_t word = g_game->digital(), toggle = toggles();
        on = (word & ~toggle) | (toggle & (on ^ (word & ~prev)));
        prev = word;
    }
    void sample(uint64_t digital = 0) {
        g_game->set_digital(digital);
        std::memcpy(g_game->record.data() + kToggles, &setting, 8);
        g_game->record[kMode] = mode;
        visit();
        message_now();
        taken();
    }
    void skipped() {  // the game skips its writer for this step: the message sends the record as it is
        ++g_version;
        gi::message(g_game->rec(), kPlayer, g_version, 3, kGame);
        taken();
    }
    bool aiming() const { return (on & (kArm | kBlock)) != 0; }
};
void bound_aim() {
    fresh();
    gi::actionbar_unbound(nullptr);
    gi::stick_unbound(nullptr);
    gi::set_installer(&aim_installer);
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    gi::publish_gate(kOpen);
    g_done = Done{};
}
KilnGameInputSample newest() {
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);
    return s;
}

void test_aim_bits() {
    struct Case {
        uint32_t item;
        uint8_t mode;
        uint64_t want;
        const char* text;
    };
    const Case cases[] = {
        {400, 0, kBlock, "aim: a staff with keyboard and mouse: Block, the right mouse button's bit"},
        {300, 0, kBlock, "aim: a bow with keyboard and mouse: Block"},
        {500, 0, kBlock, "aim: a wand with keyboard and mouse: Block"},
        {400, 1, kArm, "aim: a staff with a controller: RangedCombatArm"},
        {500, 1, kArm, "aim: a wand with a controller: RangedCombatArm"},
        {100, 0, kArm, "aim: a sword in hand: RangedCombatArm (never a block)"},
        {200, 0, kArm, "aim: a tool in hand: RangedCombatArm"},
        {0, 0, kArm, "aim: an empty hand: RangedCombatArm"},
        {999, 0, kArm, "aim: an item the catalog does not know: RangedCombatArm"},
    };
    for (const Case& c : cases) {
        bound_aim();
        Aim aim;
        aim.mode = c.mode;
        g_game->hold(c.item);
        aim.sample();
        const KilnHandle play = new_play();
        queue(play, step_of(KILN_GAME_STEP_HOLD, S));
        bool all = true;
        for (int i = 0; i < 3; ++i) {
            aim.sample();
            all = all && g_game->digital() == c.want;
        }
        check(all && g_done.results.empty(), c.text, hex(g_game->digital()));
        queue(play, step_of(KILN_GAME_STEP_RELEASE, S));
        aim.sample();
        check(g_game->digital() == 0 && !aim.aiming() && g_done.results.size() == 2 &&
                  g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED && g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED,
              "aim: the release ends it, both steps ACCEPTED");
        gi::unsubscribe(play);
    }
    // the item and the device can change while it is held
    bound_aim();
    Aim aim;
    g_game->hold(400);
    const KilnHandle play = new_play();
    aim.sample();
    queue(play, step_of(KILN_GAME_STEP_HOLD, S));
    queue(play, step_of(KILN_GAME_STEP_HOLD, P));
    aim.sample();
    check(g_game->digital() == (kBlock | kPrimaryDown), "aim: the attack is held beside it", hex(g_game->digital()));
    g_game->hold(100);
    aim.sample();
    check(g_game->digital() == (kArm | kPrimaryDown), "aim: the sword is in hand now: no Block", hex(g_game->digital()));
    g_game->hold(300);
    aim.sample();
    check(g_game->digital() == (kBlock | kPrimaryDown), "aim: the bow is in hand now: Block");
    aim.mode = 1;
    aim.sample();
    check(g_game->digital() == (kArm | kPrimaryDown), "aim: the player took the controller: RangedCombatArm");
    check(g_done.results.empty(), "aim: the hold goes on through all of it");
    gi::unsubscribe(play);
    // a subscriber's press and a repeat press the same bit
    bound_aim();
    g_game->hold(400);
    Seen seen;
    seen.press = A(S);
    KilnHandle h = 0;
    gi::subscribe(client(), kOwner, &on_sample, &seen, &h);
    aim = Aim{};
    aim.sample();
    check(g_game->digital() == kBlock, "aim: a subscriber's press of it with a staff: Block");
    gi::unsubscribe(h);
    g_cond = true;
    gi::repeat(client(), kOwner, S, 100, &cond, nullptr, &h);
    aim.sample();
    check(g_game->digital() == kBlock, "aim: a repeat of it with a staff: Block");
    gi::unsubscribe(h);
    // a build without the fields: as it was
    bound_play();
    g_game->hold(400);
    visit();
    const KilnHandle old = new_play();
    queue(old, step_of(KILN_GAME_STEP_HOLD, S));
    g_game->set_digital(0);
    visit();
    check(g_game->digital() == kArm, "aim: a build without the input mode's field: RangedCombatArm");
    gi::unsubscribe(old);
}

// the item in hand when the world starts, before anything here knows items: asked again, not once for as long as it is held
void test_item_retry() {
    bound_aim();
    Aim aim;
    aim.sample();
    g_items_loading = true;
    g_game->hold(400);
    const KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, S));
    for (int i = 0; i < 30; ++i) aim.sample();
    check(g_item_asks == 1 && g_game->digital() == kArm, "item retry: asked once in its first 30 samples, RangedCombatArm until then",
          std::to_string(g_item_asks));
    aim.sample();
    check(g_item_asks == 2 && g_game->digital() == kArm, "item retry: asked again, not known yet", std::to_string(g_item_asks));
    g_items_loading = false;
    for (int i = 0; i < 30; ++i) aim.sample();
    check(g_item_asks == 3 && g_game->digital() == kBlock && g_done.results.empty(),
          "item retry: known now: the hold goes on as Block", std::to_string(g_item_asks));
    for (int i = 0; i < 100; ++i) aim.sample();
    check(g_item_asks == 3, "item retry: a known item is not asked again");
    g_game->hold(0);
    for (int i = 0; i < 100; ++i) aim.sample();
    check(g_item_asks == 3 && g_game->digital() == kArm, "item retry: an empty hand asks nothing");
    g_game->hold(999);
    aim.sample();
    g_game->hold(100);
    aim.sample();
    check(g_item_asks == 5 && newest().held_kind == KILN_GAME_HELD_MELEE, "item retry: another item is asked at once");
    gi::unsubscribe(play);
}

// the facts of an ItemInfo of the client world's registry (a client that joined a server has no kiln.items catalog)
void test_item_facts() {
    struct Field {
        const char* name;
        uint64_t offset;
        uint32_t size;
    };
    struct Type {
        const char* name;
        uint32_t size;
        std::vector<Field> fields;
    };
    static std::vector<Type> build;
    static Type sized[8];
    static KilnTypesApi api{};
    api.header.size = sizeof api;
    api.type_by_name = [](KilnStr n) -> const KilnType* {
        for (const Type& t : build)
            if (std::string_view(n.ptr, n.len) == t.name) return reinterpret_cast<const KilnType*>(&t);
        return nullptr;
    };
    api.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        const auto* type = reinterpret_cast<const Type*>(t);
        out->kind = type->fields.empty() ? KILN_TYPE_U8 : KILN_TYPE_STRUCT;
        out->type_size = type->size;
        out->field_count = static_cast<uint32_t>(type->fields.size());
        return KILN_OK;
    };
    api.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* out) -> KilnResult {
        const std::vector<Field>& of = reinterpret_cast<const Type*>(t)->fields;
        if (i >= of.size()) return KILN_ERR_NOT_FOUND;
        sized[i] = Type{"a field's type", of[i].size, {}};
        out->name = KilnStr{of[i].name, std::strlen(of[i].name)};
        out->offset = of[i].offset;
        out->type = reinterpret_cast<const KilnType*>(&sized[i]);
        return KILN_OK;
    };
    auto resolve = [&](std::vector<Field> info, std::vector<Field> setup) {
        build = {{"keen::ItemInfo", 0x100, std::move(info)}, {"keen::EquipmentSetup", 0x20, std::move(setup)}};
        return gi::item_layout(&api);
    };
    const Field equipment{"equipment", 0x40, 0x20}, flags{"flags", 0x10, 4}, name{"debugName", 0x80, 8}, slot{"slot", 4, 1};
    const gi::ItemLayout l = resolve({equipment, flags, name}, {slot});
    check(l.slot == 0x44 && l.flags == 0x10 && l.name == 0x80, "item facts: equipment.slot, flags and debugName by name");
    check(!gi::item_layout(nullptr).slot, "item facts: none without kiln.types");
    check(!resolve({flags, name}, {slot}).slot && !resolve({equipment, name}, {slot}).slot &&
              !resolve({equipment, flags}, {slot}).slot && !resolve({equipment, flags, name}, {equipment}).slot,
          "item facts: none when a field is missing");
    check(!resolve({equipment, flags, name}, {{"slot", 4, 4}}).slot && !resolve({equipment, {"flags", 0x10, 8}, name}, {slot}).slot &&
              !resolve({equipment, flags, {"debugName", 0x80, 16}}, {slot}).slot,
          "item facts: none when a field has another size");
    check(!resolve({equipment, flags, name}, {{"slot", 0x20, 1}}).slot &&
              !resolve({{"equipment", 0xf0, 0x20}, flags, name}, {slot}).slot &&
              !resolve({equipment, {"flags", 0xfe, 4}, name}, {slot}).slot &&
              !resolve({equipment, flags, {"debugName", 0xfc, 8}}, {slot}).slot,
          "item facts: none when a field is outside its struct");

    alignas(8) uint8_t info[0x200]{};
    const uintptr_t at = reinterpret_cast<uintptr_t>(info);
    auto item = [&](uint8_t equip_slot, uint32_t item_flags, int32_t text_at, const char* text, uint32_t len) {
        std::memset(info, 0, sizeof info);
        info[0x44] = equip_slot;
        std::memcpy(info + 0x10, &item_flags, 4);
        std::memcpy(info + 0x80, &text_at, 4);
        std::memcpy(info + 0x84, &len, 4);
        if (text) std::memcpy(info + 0x80 + text_at, text, std::strlen(text));
    };
    gi::ItemFacts f{};
    item(gi::kSlotRanged, 0x82, 0x80, "Weapon_T1_2H_Bow", 16);
    check(gi::item_facts(l, at, &fake_read, &f) && f.found && f.equip_slot == gi::kSlotRanged && f.item_flags == 0x82 && f.bow_name,
          "item facts: a bow's slot, flags and name");
    item(gi::kSlotRanged, 0, 0x80, "Weapon_T1_2H_Staff", 18);
    check(gi::item_facts(l, at, &fake_read, &f) && f.found && f.equip_slot == gi::kSlotRanged && !f.item_flags && !f.bow_name,
          "item facts: a staff has no bow's name, and nothing is left of the item before");
    item(gi::kSlotRanged, 0, 0x80, "Weapon_T1_2H_Bow", 15);
    check(gi::item_facts(l, at, &fake_read, &f) && !f.bow_name, "item facts: the name is as long as it says");
    item(gi::kSlotMelee, 0, 0, nullptr, 0);
    check(gi::item_facts(l, at, &fake_read, &f) && f.equip_slot == gi::kSlotMelee && !f.bow_name, "item facts: an item without a name");
    f = gi::ItemFacts{};
    check(!gi::item_facts(gi::ItemLayout{}, at, &fake_read, &f) && !gi::item_facts(l, 0, &fake_read, &f) && !f.found,
          "item facts: none without the layout or the item");
    g_read_fault = true;
    check(!gi::item_facts(l, at, &fake_read, &f) && !f.found, "item facts: none when it does not read");
    g_read_fault = false;
}

void test_aim_read() {
    bound_aim();
    Aim aim;
    g_game->hold(400);
    aim.sample();
    aim.sample(kBlock | kCancel);  // the right mouse button by default
    KilnGameInputSample s = newest();
    check(s.held == (A(S) | A(BL) | A(SB)) && s.pressed == (A(S) | A(BL) | A(SB)) && s.digital == (kBlock | kCancel),
          "aim: the right mouse button with a staff is the secondary attack (and Block's input, and the button)", hex(s.held));
    aim.sample(kArm);
    s = newest();
    check(s.held == A(S) && s.pressed == 0, "aim: the game's other aim key is too, and going over to it is no new press");
    g_game->hold(100);
    aim.sample(kBlock | kCancel);
    check(newest().held == (A(BL) | A(SB)), "aim: with a sword the right mouse button blocks");
    g_game->hold(400);
    aim.mode = 1;
    aim.sample(kBlock);
    check(newest().held == A(BL), "aim: a controller's Block does not aim a staff");
    // released: every aim key of the item in hand, and only those
    aim.mode = 0;
    KilnGameInputHold hold{sizeof(KilnGameInputHold), 0, A(S), 0};
    KilnHandle h = 0;
    gi::hold(client(), kOwner, &hold, &h);
    aim.sample(kBlock | kArm | kCancel);
    check(g_game->digital() == kCancel && !aim.aiming(), "aim: a hold that releases it keeps a staff from aiming",
          hex(g_game->digital()));
    g_game->hold(100);
    aim.sample(kBlock | kArm);
    check(g_game->digital() == kBlock, "aim: with a sword it leaves Block alone");
    gi::unsubscribe(h);
}

// However an aim ends, the character stops aiming, with the aim keys set to toggle too.
void test_aim_ends() {
    const uint64_t other = B(55);  // Sneak, a toggle by default: not Kiln's to change
    struct Setting {
        uint64_t toggles;
        const char* text;
    };
    const Setting settings[] = {{other, "held"}, {kArm | kBlock | other, "toggled"}};
    enum End { Release, Unsubscribe, OwnerGone, Menu, MenuSkipped, Unfocused, Press, Subscriber, kEnds };
    const char* const names[kEnds] = {"RELEASE", "the play's end", "the mod's unload", "a menu", "a menu the game skips its writer for",
                                      "the focus lost", "a PRESS", "a subscriber that stops"};
    for (const Setting& set : settings)
        for (const uint32_t item : {400u, 100u})  // by Block and by RangedCombatArm
            for (int end = 0; end < kEnds; ++end) {
                bound_aim();
                Aim aim;
                aim.setting = set.toggles;
                g_game->hold(item);
                aim.sample();
                KilnHandle h = 0;
                Seen seen;
                seen.press = A(S);
                if (end == Subscriber) {
                    gi::subscribe(client(), kOwner, &on_sample, &seen, &h);
                } else {
                    h = new_play();
                    queue(h, step_of(end == Press ? KILN_GAME_STEP_PRESS : KILN_GAME_STEP_HOLD, S, end == Press ? 5 : 0));
                }
                bool on = true;
                for (int i = 0; i < 5; ++i) {
                    aim.sample();
                    on = on && aim.aiming() && (aim.toggles() & other);
                }
                switch (end) {
                    case Release: queue(h, step_of(KILN_GAME_STEP_RELEASE, S)); break;
                    case Unsubscribe: case Subscriber: gi::unsubscribe(h); break;
                    case OwnerGone: gi::owner_gone(kOwner); break;
                    case Menu: case MenuSkipped: gi::publish_gate({true, true, 9, false, true}); break;
                    case Unfocused: gi::publish_gate({true, true, gi::kHudInGame, false, false}); break;
                    default: break;
                }
                if (end == MenuSkipped) aim.skipped();
                else aim.sample();
                bool off = !aim.aiming();
                for (int i = 0; i < 20; ++i) {
                    aim.sample();
                    off = off && !aim.aiming();
                }
                const std::string what = std::string("aim, ") + set.text + (item == 400 ? ", a staff: " : ", a sword: ");
                check(on, (what + "on at every sample of it").c_str());
                check(off, (what + names[end] + " ends it at once and for good").c_str());
                check(aim.toggles() == set.toggles, (what + "the player's setting is back").c_str(), hex(aim.toggles()));
            }
}

void test_aim_toggle_player() {
    // the player had toggled the aim on themselves: the play's hold keeps it, its release ends it
    bound_aim();
    Aim aim;
    aim.setting = kArm | kBlock;
    g_game->hold(400);
    aim.sample(kBlock);
    aim.sample();
    check(aim.aiming(), "toggle: the player's own press turned the aim on");
    KilnHandle play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, S));
    aim.sample();
    aim.sample();
    check(aim.aiming(), "toggle: the hold does not turn it off");
    queue(play, step_of(KILN_GAME_STEP_RELEASE, S));
    aim.sample();
    aim.sample();
    check(!aim.aiming(), "toggle: the release ends it");
    for (int i = 0; i < 20; ++i) aim.sample();
    aim.sample(kBlock);
    aim.sample();
    check(aim.aiming(), "toggle: afterwards the player's button toggles as before");
    aim.sample(kBlock);
    aim.sample();
    check(!aim.aiming(), "toggle: on and off");
    // the player's own button is down when the play ends: theirs until it goes up, then off
    queue(play, step_of(KILN_GAME_STEP_HOLD, S));
    aim.sample();
    gi::unsubscribe(play);
    bool on = true;
    for (int i = 0; i < 30; ++i) {
        aim.sample(kBlock);
        on = on && aim.aiming();
    }
    aim.sample();
    const bool off = !aim.aiming();
    for (int i = 0; i < 20; ++i) aim.sample();
    check(on && off && !aim.aiming(), "toggle: the player's button held over the end aims until it goes up");
    // without a press of the aim nothing touches the setting
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, P));
    g_writes = 0;
    aim.sample(kBlock);
    check(aim.toggles() == (kArm | kBlock), "toggle: a play of something else leaves the setting alone");
    gi::unsubscribe(play);
    // another character (a respawn, another world): nothing is let go there
    play = new_play();
    queue(play, step_of(KILN_GAME_STEP_HOLD, S));
    aim.sample();
    gi::session_ended(3);
    g_live = 4;
    gi::publish_gate(kOpen);
    g_game->set_digital(0);
    std::memcpy(g_game->record.data() + kToggles, &aim.setting, 8);
    visit(4);
    check(aim.toggles() == aim.setting && g_game->digital() == 0, "toggle: the next world starts with the player's setting");
}

void test_aim_two() {
    // Block and the aim by Block share a bit: one play's Block going up does not drop another play's aim
    bound_aim();
    Aim aim;
    g_game->hold(400);
    aim.sample();
    const KilnHandle hold = new_play(), press = new_play();
    queue(hold, step_of(KILN_GAME_STEP_HOLD, S), 1);
    aim.sample();
    queue(press, step_of(KILN_GAME_STEP_PRESS, BL), 2);
    bool on = true;
    for (int i = 0; i < 4; ++i) {
        aim.sample();
        on = on && g_game->digital() == kBlock && aim.aiming();
    }
    check(on, "two plays: a Block pressed and let go over an aim by Block: the aim stays", hex(g_game->digital()));
    check(g_done.results.size() == 1 && g_done.tags[0] == 2 && g_done.results[0].reason == KILN_GAME_REFUSED_CHANGED,
          "two plays: the Block press says so: CHANGED");
    gi::unsubscribe(press);
    gi::unsubscribe(hold);
    aim.sample();
    check(!aim.aiming(), "two plays: ended: no aim");
}

// the names and offsets, from a reflection with the record's fields (27054636's numbers)
void test_aim_names() {
    struct Field {
        const char* name;
        uint64_t offset;
        uint32_t size;
    };
    static std::vector<Field> fields, only;  // ClientPlayerInput's, ClientOnlyPlayerInput's
    static const fake_types::Enum kModes{"keen::InputMode", {{"KeyboardMouse", 0}, {"Gamepad", 1}}};
    static std::vector<fake_types::Enum> build = fake_types::kNew;
    static fake_types::Enum kSized[4];
    build.push_back(kModes);
    build.push_back({"keen::ecs::ClientOnlyPlayerInput", {}, 60, KILN_TYPE_STRUCT});
    static KilnTypesApi api = *fake_types::types();
    api.type_info = [](const KilnType* t, KilnTypeInfo* out) -> KilnResult {
        const KilnResult rc = fake_types::info(t, out);
        if (out->kind == KILN_TYPE_STRUCT && out->field_count == 0)
            out->field_count = static_cast<uint32_t>((out->type_size == 60 ? only : fields).size());
        return rc;
    };
    api.type_field = [](const KilnType* t, uint32_t i, KilnTypeField* out) -> KilnResult {
        const std::vector<Field>& of = reinterpret_cast<const fake_types::Enum*>(t)->size == 60 ? only : fields;
        if (i >= of.size()) return KILN_ERR_NOT_FOUND;
        kSized[i] = fake_types::Enum{"a field's type", {}, of[i].size, KILN_TYPE_U8};
        out->name = KilnStr{of[i].name, std::strlen(of[i].name)};
        out->offset = of[i].offset;
        out->type = reinterpret_cast<const KilnType*>(&kSized[i]);
        return KILN_OK;
    };
    fake_types::present = true;
    fake_types::use(build);
    auto resolve = [&](std::vector<Field> f) {
        fields = std::move(f);
        gi::Bits b{};
        std::string missing;
        check(gi::resolve_bits(&api, &b, &missing) && missing.empty(), "aim names: game input resolves", missing);
        gi::Layout l{};
        gi::make_layout(b, &l);
        return l;
    };
    gi::Layout l = resolve({{"toggleConfig", 1440, 8}, {"inputMode", 1449, 1}});
    check(l.toggles == 1440 && l.input_mode == 1449 && l.keyboard_mouse == 0, "aim names: toggleConfig and inputMode by name");
    const gi::Layout block = gi::aim_layout(l, true), arm = gi::aim_layout(l, false);
    check(block.down[S] == B(30) && block.family[S] == (B(30) | B(51)) && arm.down[S] == B(51) && arm.family[S] == B(51) &&
              block.down[BL] == B(30) && block.down[P] == l.down[P],
          "aim names: Block or RangedCombatArm, by this build's numbers");
    l = resolve({{"toggleConfig", 1440, 4}, {"inputMode", 1449, 4}});
    check(l.toggles == 0 && l.input_mode == 0, "aim names: a field of another size is not read");
    l = resolve({{"toggleConfig", 1540, 8}, {"inputMode", 1544, 1}});
    check(l.toggles == 0 && l.input_mode == 0, "aim names: nor one outside the record");
    l = resolve({});
    check(l.toggles == 0 && l.input_mode == 0 && l.down[S] == B(51), "aim names: a build without them keeps RangedCombatArm");
    check(l.ammo == 0, "ammo names: nor the ammunition's selection");
    const Field part{"clientOnlyPlayerInput", 1452, 60};
    only = {{"actionbarSelection", 0, 2}, {"inventoryStockSelection", 2, 2}};
    check(resolve({part}).ammo == 1454, "ammo names: the ammunition's selection by name, inside the client-only part");
    check(resolve({{"clientOnlyPlayerInput", 1500, 60}}).ammo == 0, "ammo names: a part outside the record is not used");
    only = {{"inventoryStockSelection", 2, 4}};
    check(resolve({part}).ammo == 0, "ammo names: a field of another size is not used");
    only = {{"inventoryStockSelection", 60, 2}};
    check(resolve({part}).ammo == 0, "ammo names: nor one outside its part");
    only = {{"actionbarSelection", 0, 2}};
    check(resolve({part}).ammo == 0, "ammo names: a build without it has none");
    fake_types::use(fake_types::kOld);
}

// ---- since 0.2.0-dev.33.37: the right mouse button and the pad's aim trigger as themselves ----
void test_second_button_read() {
    struct Case {
        uint32_t item;
        const char* text;
    };
    const Case items[] = {{100, "a sword"}, {200, "a tool"}, {300, "a bow"}, {400, "a staff"}, {500, "a wand"}, {0, "nothing"}};
    for (const Case& c : items) {
        bound_aim();
        Aim aim;
        g_game->hold(c.item);
        aim.sample();
        aim.sample(kBlock | kCancel);  // the right mouse button by default
        const KilnGameInputSample right = newest();
        aim.sample(kArm);  // Q with keyboard and mouse: another key of the game's aim, not this button
        const KilnGameInputSample key = newest();
        aim.mode = 1;
        aim.sample(kArm);  // the pad's trigger
        const KilnGameInputSample trigger = newest();
        aim.sample(kBlock);  // the pad's block button is not it
        const KilnGameInputSample guard = newest();
        check((right.held & A(SB)) && (right.pressed & A(SB)) && !(key.held & A(SB)) && (trigger.held & A(SB)) &&
                  (trigger.pressed & A(SB)) && !(guard.held & A(SB)),
              (std::string("second button read, ") + c.text + " in hand: the right mouse button, or the pad's trigger").c_str(),
              hex(right.held) + " " + hex(key.held) + " " + hex(trigger.held) + " " + hex(guard.held));
    }
    bound_aim();
    Aim aim;
    aim.sample();
    aim.sample(kBlock);
    uint32_t in_game = 0;
    check(gi::held_in_game(client(), &in_game) == KILN_OK && (in_game & A(SB)), "second button read: down in the game too",
          hex(in_game));
    check(gi::decode(layout(), kBlock | kArm) == (A(S) | A(BL)), "second button: no bits without the record's inputMode");
}

void test_second_button_write() {
    for (const uint8_t mode : {uint8_t{0}, uint8_t{1}})
        for (const uint32_t item : {100u, 400u}) {
            const std::string what = std::string("second button, ") + (mode ? "a pad" : "keyboard") +
                                     (item == 100 ? ", a sword: " : ", a staff: ");
            const uint64_t want = mode ? kArm : kBlock;
            bound_aim();
            Aim aim;
            aim.mode = mode;
            aim.setting = kArm | kBlock;  // the aim keys set to toggle: the play's press is as held as it is played
            g_game->hold(item);
            aim.sample();
            const KilnHandle play = new_play();
            queue(play, step_of(KILN_GAME_STEP_HOLD, SB));
            aim.sample();
            aim.sample();
            check(g_game->digital() == want && !(aim.toggles() & want), (what + "a hold presses its input, held").c_str(),
                  hex(g_game->digital()));
            queue(play, step_of(KILN_GAME_STEP_RELEASE, SB));
            for (int i = 0; i < 20; ++i) aim.sample();
            check(g_game->digital() == 0 && !aim.aiming() && aim.toggles() == aim.setting && g_done.results.size() == 2 &&
                      g_done.results[0].status == KILN_GAME_RESULT_ACCEPTED &&
                      g_done.results[1].status == KILN_GAME_RESULT_ACCEPTED,
                  (what + "the release ends it").c_str());
            gi::unsubscribe(play);
            // a mod holds it back: only this device's input
            KilnGameInputHold hold{sizeof(KilnGameInputHold), 0, A(SB), 0};
            KilnHandle h = 0;
            aim.setting = 0;
            gi::hold(client(), kOwner, &hold, &h);
            aim.sample(kBlock | kArm);
            check(g_game->digital() == (mode ? kBlock : kArm), (what + "a hold that releases it takes its input only").c_str(),
                  hex(g_game->digital()));
            gi::unsubscribe(h);
            Seen seen;
            seen.press = A(SB);
            gi::subscribe(client(), kOwner, &on_sample, &seen, &h);
            aim.sample();
            check(g_game->digital() == want, (what + "a subscriber's press").c_str(), hex(g_game->digital()));
            gi::unsubscribe(h);
        }
    // a build without the input mode's field has no such action
    bound_play();
    visit();
    const KilnHandle old = new_play();
    KilnGameInputResult now{};
    check(queue(old, step_of(KILN_GAME_STEP_PRESS, SB), 0, &now) == KILN_OK && now.reason == KILN_GAME_REFUSED_UNSUPPORTED,
          "second button: a build without the input mode's field: UNSUPPORTED at once", result_text(now));
    gi::unsubscribe(old);
}

// ---- since 1.0: tap or hold, the movement input, Glide ----
gi::Bits glide_bits() {
    gi::Bits b = kBits;
    b.glider = 37;  // Glider
    return b;
}
gi::Install glide_installer(gi::Layout* l, const char**) {
    ++g_installs;
    *l = layout();
    gi::make_layout(glide_bits(), l);
    return gi::Install::Bound;
}
void bound_glide() {
    fresh();
    gi::actionbar_unbound(nullptr);
    gi::set_installer(&glide_installer);
    KilnGameInputSample s{};
    s.size = sizeof s;
    gi::last(client(), &s, nullptr);  // installs
    gi::publish_gate(kOpen);
}
constexpr int GL = KILN_GAME_ACTION_GLIDE;
constexpr uint64_t kShared = B(32) | B(37);  // one key bound to Jump and Glide: both bits
struct Decisions {
    std::vector<uint32_t> got;
    KilnHandle self = 0;
    bool unsubscribe_self = false;
};
void KILN_CALL on_decided(uint32_t decision, const KilnGameInputSample* s, void* user) {
    auto* d = static_cast<Decisions*>(user);
    d->got.push_back(decision);
    check(s && s->size >= sizeof(KilnGameInputSample), "tap: decided gets the sample");
    if (d->unsubscribe_self) gi::unsubscribe(d->self);
}
KilnGameInputTapHold tap_of(uint32_t source, uint32_t tap, uint32_t hold, uint32_t hold_ms = 0, uint32_t gap = 0) {
    return {sizeof(KilnGameInputTapHold), source, tap, hold, hold_ms, gap};
}
// One client step with the player's own action word as given: the word the game goes on with.
uint64_t step_with(uint64_t own, int64_t ms = 16) {
    advance_ms(ms);
    g_game->set_digital(own);
    visit();
    return g_game->digital();
}

void test_glide_bits() {
    gi::Layout l = layout();
    gi::make_layout(glide_bits(), &l);
    check(gi::decode(l, B(37)) == A(GL) && gi::decode(l, kShared) == (A(JU) | A(GL)) && gi::apply(l, B(32), A(GL), 0) == kShared &&
              gi::apply(l, kShared, 0, A(GL)) == B(32),
          "glide: down and family are Glider, nothing else");
    check(gi::decode(layout(), B(37)) == 0, "glide: no bits without the name");
    bound();  // a build without Glider
    KilnHandle h = 0;
    const KilnGameInputTapHold c = tap_of(A(JU), A(JU), A(GL));
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, nullptr, nullptr, &h) == KILN_ERR_UNAVAILABLE && !h,
          "tap: an action without bits on this build is refused (it would swallow the input)");
}

void test_tap_or_hold() {
    bound_glide();
    KilnHandle h = 0;
    Decisions d;
    KilnGameInputTapHold bad = tap_of(0, A(JU), 0);
    const auto rc = [&](const KilnGameInputTapHold& c, KilnGameInputTapHoldFn fn) {
        KilnHandle x = 0;
        return gi::tap_or_hold(client(), kOwner, &c, nullptr, fn, &d, &x);
    };
    check(rc(bad, nullptr) == KILN_ERR_INVALID_ARGUMENT, "tap: no source");
    check(rc(tap_of(A(JU), 1u << KILN_GAME_ACTION_COUNT, 0), nullptr) == KILN_ERR_INVALID_ARGUMENT, "tap: an unknown action");
    check(rc(tap_of(A(JU), A(JU), 0, 10001), nullptr) == KILN_ERR_INVALID_ARGUMENT &&
              rc(tap_of(A(JU), A(JU), 0, 0, 10001), nullptr) == KILN_ERR_INVALID_ARGUMENT,
          "tap: times past 10 s");
    check(rc(tap_of(A(JU), 0, 0), nullptr) == KILN_ERR_INVALID_ARGUMENT, "tap: nothing to do with a decision");
    bad = tap_of(A(JU), A(JU), 0);
    bad.size = sizeof bad - 4;
    check(rc(bad, nullptr) == KILN_ERR_INVALID_ARGUMENT, "tap: a short struct");

    const KilnGameInputTapHold c = tap_of(A(JU) | A(GL), A(JU), A(GL), 250, 200);
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, &on_decided, &d, &h) == KILN_OK && h, "tap: subscribed");
    check(step_with(B(32)) == B(32) && step_with(0) == 0, "tap: one of the source actions alone is the player's");
    advance_ms(300);  // past the gap after that jump

    check(step_with(kShared) == 0, "tap: both pressed together: kept back");
    check(step_with(kShared, 100) == 0 && d.got.empty(), "tap: still undecided at 116 ms");
    check(step_with(0) == B(32) && d.got == std::vector<uint32_t>{KILN_GAME_TAP}, "tap: let go early: a jump");
    check(step_with(0) == 0, "tap: for one step");

    advance_ms(300);
    d.got.clear();
    check(step_with(kShared) == 0, "hold: kept back");
    check(step_with(kShared, 249) == 0 && d.got.empty(), "hold: not yet at 249 ms");
    check(step_with(kShared, 1) == B(37) && d.got == std::vector<uint32_t>{KILN_GAME_HOLD}, "hold: at 250 ms: glide, no jump");
    check(step_with(kShared) == 0 && step_with(kShared, 1000) == 0 && d.got.size() == 1,
          "hold: the source stays back until it is let go");
    check(step_with(0) == 0, "hold: let go");

    // the gap: the tap waits until the tap actions were up for 200 ms
    d.got.clear();
    check(step_with(B(32)) == B(32), "gap: the player's own jump");
    step_with(0);
    check(step_with(kShared) == 0 && step_with(0) == 0 && d.got.empty(), "gap: a quick tap waits");
    check(step_with(0, 100) == 0 && d.got.empty(), "gap: still waiting");
    check(step_with(0, 100) == B(32) && d.got == std::vector<uint32_t>{KILN_GAME_TAP}, "gap: then it is sent");

    // a closed gate starts it over: nothing is decided later, and what is still down is not a new press
    advance_ms(300);
    d.got.clear();
    check(step_with(kShared) == 0, "gate: pending");
    gi::publish_gate({true, true, 22, false, true});  // a game screen
    check(step_with(kShared) == kShared, "gate: closed: the player's input as it is");
    gi::publish_gate(kOpen);
    check(step_with(kShared, 500) == kShared && d.got.empty(), "gate: nothing left to decide");
    step_with(0);

    // an unsubscribe while the input is kept back gives it back
    advance_ms(300);
    check(step_with(kShared) == 0, "end: pending");
    check(gi::unsubscribe(h) == KILN_OK && step_with(kShared) == kShared, "end: unsubscribed: the input passes");
    step_with(0);

    // cond: false is the player's input
    g_cond = false;
    check(gi::tap_or_hold(client(), kOwner, &c, &cond, &on_decided, &d, &h) == KILN_OK, "cond: subscribed");
    advance_ms(300);
    d.got.clear();
    check(step_with(kShared) == kShared && step_with(0) == 0 && d.got.empty(), "cond: false: nothing is taken");
    g_cond = true;
    check(step_with(kShared) == 0, "cond: true: taken");
    g_cond = false;
    check(step_with(kShared) == kShared, "cond: false while pending gives it back");
    g_cond = true;
    check(step_with(kShared, 500) == kShared && d.got.empty(), "cond: true again: a still-held input is not a new press");
    step_with(0);
    advance_ms(300);
    check(step_with(kShared) == 0 && step_with(kShared, 250) == B(37), "cond: a hold is decided");
    g_cond = false;  // what the hold did (the glider opened) ends its own condition
    check(step_with(kShared) == 0 && step_with(kShared, 500) == 0, "cond: false after the hold: no second press for the game");
    check(step_with(0) == 0 && step_with(kShared) == kShared, "cond: let go: the next press is the player's");
    step_with(0);
    gi::unsubscribe(h);

    // two on the same input: the newest decides; its cond false: the older one
    Decisions older, newer;
    KilnHandle h1 = 0, h2 = 0;
    const KilnGameInputTapHold second = tap_of(A(JU), A(P), 0);
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, &on_decided, &older, &h1) == KILN_OK &&
              gi::tap_or_hold(client(), kOther, &second, &cond, &on_decided, &newer, &h2) == KILN_OK,
          "two: subscribed");
    advance_ms(300);
    g_cond = true;
    check(step_with(kShared) == B(37), "two: the newest keeps back its own source; the older one waits for none of it");
    check(gi::decode(layout(), step_with(0)) == A(P), "two: the newest's tap");
    check(newer.got == std::vector<uint32_t>{KILN_GAME_TAP} && older.got.empty(), "two: only the newest decided");
    step_with(0);
    g_cond = false;
    advance_ms(300);
    newer.got.clear();
    check(step_with(kShared) == 0 && step_with(0) == B(32), "two: the newest's cond false: the older decides");
    check(older.got == std::vector<uint32_t>{KILN_GAME_TAP} && newer.got.empty(), "two: only the older");
    step_with(0);
    advance_ms(300);
    newer.got.clear();
    older.got.clear();
    check(step_with(kShared) == 0 && step_with(kShared, 250) == B(37), "two: the older decides a hold");
    g_cond = true;  // the newest wants it from here on
    check(step_with(kShared) == 0 && step_with(kShared, 300) == 0 && newer.got.empty() &&
              older.got == std::vector<uint32_t>{KILN_GAME_HOLD},
          "two: the held input stays back, and is no press for the newest");
    step_with(0);
    gi::owner_gone(kOther);
    gi::owner_gone(kOwner);
    check(gi::subscriptions_for_tests() == 0, "two: a revoked owner's end");

    // a hold on an action wins over the tap's press of it
    KilnHandle rel = 0;
    const KilnGameInputHold hr = hold_of(0, A(JU));
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, &on_decided, &d, &h) == KILN_OK &&
              gi::hold(client(), kOther, &hr, &rel) == KILN_OK,
          "release wins: subscribed");
    advance_ms(300);
    d.got.clear();
    check(step_with(kShared) == 0 && step_with(0) == 0 && d.got.size() == 1, "release wins: the tap is decided, no jump");
    gi::unsubscribe(rel);
    gi::unsubscribe(h);

    // unsubscribe from inside decided; a faulting decided ends it
    d = Decisions{};
    d.unsubscribe_self = true;
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, &on_decided, &d, &d.self) == KILN_OK, "self: subscribed");
    advance_ms(300);
    step_with(kShared);
    check(step_with(0) == B(32) && d.got.size() == 1, "self: the decision is sent");
    advance_ms(300);
    check(step_with(kShared) == kShared && gi::subscriptions_for_tests() == 0, "self: then it is gone");
    step_with(0);
    d = Decisions{};
    check(gi::tap_or_hold(client(), kOwner, &c, nullptr, &on_decided, &d, &h) == KILN_OK, "fault: subscribed");
    advance_ms(300);
    step_with(kShared);
    const uint64_t faults = gi::stats().sub_faults;
    fault_call = true;
    check(step_with(0) == B(32), "fault: the decision's press is sent");
    fault_call = false;
    advance_ms(300);
    check(gi::stats().sub_faults == faults + 1 && step_with(kShared) == kShared && d.got.empty(),
          "fault: a faulted decided ends it: the input is the player's again");
    check(gi::unsubscribe(h) == KILN_ERR_NOT_FOUND, "fault: the handle is gone");
    step_with(0);

    // decided only: the input is just kept back
    d = Decisions{};
    const KilnGameInputTapHold only = tap_of(A(IN), 0, 0, 300);
    check(gi::tap_or_hold(client(), kOwner, &only, nullptr, &on_decided, &d, &h) == KILN_OK, "only: subscribed");
    check(step_with(B(5)) == 0 && step_with(B(5), 300) == 0 && d.got == std::vector<uint32_t>{KILN_GAME_HOLD} && step_with(0) == 0,
          "only: the mod acts on the decision, the game gets neither");
    gi::unsubscribe(h);
}

// Game input in use by a mod that never asks for movement: the movement stick is not read
void test_movement_unasked() {
    bound_play();
    set_stick(0.25f, 1.0f);
    g_watch_read = g_game->rec() + kStick;
    g_watched_reads = 0;
    visit();
    message_now();
    visit();
    check(g_watched_reads == 0, "movement unasked: the stick is not read", std::to_string(g_watched_reads) + " reads");
    KilnGameInputMovement m{};
    m.size = sizeof m;
    check(gi::movement(client(), &m) == KILN_OK, "movement unasked: asked");
    g_watched_reads = 0;
    visit();
    check(g_watched_reads == 1 && gi::movement(client(), &m) == KILN_OK && m.player_x == 0.25f && m.player_y == 1.0f,
          "movement unasked: read at each step once asked", std::to_string(g_watched_reads) + " reads");
    g_watch_read = 0;
}

void test_movement() {
    bound_play();
    KilnGameInputMovement m{};
    m.size = sizeof m;
    check(gi::movement(client(), nullptr) == KILN_ERR_INVALID_ARGUMENT, "movement: no struct");
    KilnGameInputMovement small{};
    check(gi::movement(client(), &small) == KILN_ERR_INVALID_ARGUMENT, "movement: a short struct");
    gi::Env server = client();
    server.client_side = false;
    check(gi::movement(server, &m) == KILN_ERR_UNAVAILABLE, "movement: a server has none");

    float xy[2] = {};
    set_stick(0.25f, 1.0f);
    check(gi::movement(client(), &m) == KILN_OK && m.player_x == 0.0f && m.player_y == 0.0f,
          "movement: nothing until the step after the first ask");
    visit();
    stick_of(xy);
    check(gi::movement(client(), &m) == KILN_OK && m.player_x == 0.25f && m.player_y == 1.0f && m.game_x == 0.25f &&
              m.game_y == 1.0f && m.flags == 0 && xy[0] == 0.25f,
          "movement: the player's own, unchanged");

    gi::publish_movement_share(true, -0.5f, 0.0f);  // nobody is subscribed: the share alone is written
    set_stick(0.0f, 1.0f);
    visit();
    stick_of(xy);
    check(xy[0] == -0.5f && xy[1] == 0.0f, "movement: the share is the game's stick");
    check(gi::movement(client(), &m) == KILN_OK && m.player_x == 0.0f && m.player_y == 1.0f && m.game_x == -0.5f &&
              m.game_y == 0.0f && m.flags == KILN_GAME_MOVEMENT_SHARED,
          "movement: the player's and the game's are both read");
    message_now();
    set_stick(0.0f, 1.0f);
    visit();
    message_now();
    message_later();
    stick_of(xy);
    check(xy[0] == 0.0f && xy[1] == 1.0f, "movement: a skipped writer: the game's own stick is back");

    gi::publish_gate({true, true, 22, false, true});
    set_stick(0.0f, 1.0f);
    visit();
    stick_of(xy);
    check(xy[0] == 0.0f && xy[1] == 1.0f && gi::movement(client(), &m) == KILN_OK && m.flags == 0 && m.game_y == 1.0f,
          "movement: a closed gate writes nothing");
    gi::publish_gate(kOpen);

    // over a play's stick: the share wins while it is there
    g_done = Done{};
    const KilnHandle play = new_play();
    queue(play, with_stick(step_of(KILN_GAME_STEP_PRESS, DO, 2), -1.0f, 0.0f), 1);
    set_stick(0.0f, 1.0f);
    g_game->set_digital(0);
    visit();
    stick_of(xy);
    check(g_game->digital() == B(31) && xy[0] == -0.5f && xy[1] == 0.0f, "movement: over a play's stick");
    message_now();
    gi::unsubscribe(play);

    gi::publish_movement_share(false, 0, 0);
    set_stick(0.0f, 1.0f);
    visit();
    stick_of(xy);
    check(xy[0] == 0.0f && xy[1] == 1.0f && gi::movement(client(), &m) == KILN_OK && m.flags == 0,
          "movement: the share ended: the player's stick");

    gi::session_ended(3);
    check(gi::movement(client(), &m) == KILN_OK && m.player_y == 0.0f && m.game_y == 0.0f && m.flags == 0,
          "movement: nothing read after the session ended");

    bound();  // a build without the stick
    gi::stick_unbound("no stick in a test");
    check(gi::movement(client(), &m) == KILN_ERR_UNAVAILABLE, "movement: unavailable without the stick");
    gi::stick_unbound(nullptr);
}

int main() {
    test_bits();
    names_per_build();
    test_time();
    test_gates();
    test_kind();
    test_repeat_timing();
    test_refusals();
    test_install();
    test_samples();
    test_subscribers();
    test_repeat_through_samples();
    test_guard();
    test_actionbar_layout();
    test_hold_refusals();
    test_actionbar_install_check();
    test_holds();
    test_swap_nothing_held();
    test_swap_held();
    test_swap_release_after_hold();
    test_swap_press_across_hold();
    test_swap_pad_and_quiet();
    test_swap_unreadable_and_layout();
    test_swap_install();
    test_play_layout();
    test_stick_layout();
    test_play_refusals();
    test_play_press();
    test_play_hold();
    test_play_held();
    test_held_in_game();
    test_play_stick();
    test_play_select();
    test_play_ammo();
    test_play_two();
    test_play_gates();
    test_play_results();
    test_play_reentry();
    test_play_threads();
    test_first_step_runs();
    test_first_steps_keep_their_timing();
    test_first_steps_end();
    test_first_steps_wait_a_second();
    test_first_steps_reentry_and_limit();
    test_first_step_threads();
    test_aim_bits();
    test_item_retry();
    test_item_facts();
    test_aim_read();
    test_aim_ends();
    test_aim_toggle_player();
    test_aim_two();
    test_aim_names();
    test_step_register();
    test_glide_bits();
    test_second_button_read();
    test_second_button_write();
    test_tap_or_hold();
    test_movement_unasked();
    test_movement();
    test_threads();
    std::printf("%d passed, %d failed\n", passed, failed);
    return failed ? 1 : 0;
}
