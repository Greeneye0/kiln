// SPDX-License-Identifier: MIT
// kiln.client.game_input's rules (client_game_input.h says what and how).
// Tap or hold (tap_step) follows Air Time's gesture (gesture.h, rules.h), made general: MIT, Copyright (c) 2026 Greeneye0
// (licenses/AirTime-LICENSE.txt, CREDITS.md).
#include "client_game_input.h"

#include <array>
#include <atomic>
#include <chrono>
#include <climits>
#include <cstring>
#include <mutex>
#include <thread>

#include "kiln_game_enum.hpp"

namespace kiln::game_input {
namespace {

constexpr int64_t kInf = INT64_MAX, kNegInf = INT64_MIN;
constexpr uint32_t kKnownActions = (1u << KILN_GAME_ACTION_COUNT) - 1;
constexpr uint32_t kKnownHolds = KILN_GAME_HOLD_ACTIONBAR;
constexpr uint32_t kKnownSubFlags = KILN_GAME_INPUT_WHILE_UNFOCUSED;
constexpr uint32_t kKnownStepFlags = KILN_GAME_STEP_STICK | KILN_GAME_STEP_RELATIVE;
constexpr int kDispatchSpins = 4096;  // tries to take the list before a dispatch skips its subscribers
constexpr uint32_t kItemRetrySamples = 30;  // a held item nothing knew is asked again after that many samples
constexpr uint32_t kLetGoSamples = 8;  // samples an aim Kiln held is let go for (settle_aim): one lost input message must not keep it

int64_t steady_ns() {
    return std::chrono::duration_cast<std::chrono::nanoseconds>(std::chrono::steady_clock::now().time_since_epoch())
        .count();
}
std::atomic<int64_t (*)()> g_clock{&steady_ns};
int64_t now_ns() { return g_clock.load(std::memory_order_relaxed)(); }

const char* const kUnbound =
    "no verified game input sites on this game build: sigdb has no client.input_observation and client.game_input_sites (the "
    "local input writer's observation point, the input message's copy and the action bits) for it";
const char* const kInstallFailed = "hooking the game input sites failed (kiln.log says why)";
const char* const kInstallThrew = "hooking the game input sites failed at the first use: it threw";
const char* const kActionbarUnbound =
    "no verified action-bar selection on this game build: sigdb has no client.actionbar_input (the selection input the "
    "game's input sample fills and its action-bar update reads) for it";
const char* const kActionbarUnchecked = "the action-bar selection was not checked against this build's reflection";
const char* const kSwapUnbound =
    "no verified action-bar page swap on this game build: sigdb has no client.actionbar_page (the action-bar update's "
    "question about ActionbarSwapPage) for it";
const char* const kSwapFailed = "hooking the action-bar update's page swap failed at the first hold (kiln.log says why)";
const char* const kStickUnbound =
    "no verified movement stick on this game build: sigdb has no client.movement_input (the input sample's stores of "
    "keen::ecs::ClientPlayerInputData.movementStick) for it";
const char* const kStickUnchecked = "the movement stick was not checked against this build's reflection";

// ---- the sample store: a sequence lock over atomic words, so readers on any thread never see a torn sample ----
// No fences: each word is stored with release (after the odd sequence) and loaded with acquire (before the re-read of
// the sequence), which orders the same accesses, costs nothing on x86 (plain moves), and is what ThreadSanitizer
// models (g++ refuses atomic_thread_fence under -fsanitize=thread).
constexpr size_t kWords = sizeof(KilnGameInputSample) / 8;
static_assert(sizeof(KilnGameInputSample) % 8 == 0, "the sample is whole words");
std::atomic<uint64_t> g_seq{0};
std::array<std::atomic<uint64_t>, kWords> g_words{};
std::atomic<int64_t> g_published_ns{0};

void publish(const KilnGameInputSample& s) {
    uint64_t w[kWords];
    std::memcpy(w, &s, sizeof w);
    const uint64_t seq = g_seq.load(std::memory_order_relaxed);
    g_seq.store(seq + 1, std::memory_order_relaxed);
    for (size_t i = 0; i < kWords; ++i) g_words[i].store(w[i], std::memory_order_release);
    g_published_ns.store(now_ns(), std::memory_order_release);
    g_seq.store(seq + 2, std::memory_order_release);
}

bool load(KilnGameInputSample* out, int64_t* at_ns) {
    for (int tries = 0; tries < 64; ++tries) {
        const uint64_t a = g_seq.load(std::memory_order_acquire);
        if (a & 1) {
            std::this_thread::yield();
            continue;
        }
        uint64_t w[kWords];
        for (size_t i = 0; i < kWords; ++i) w[i] = g_words[i].load(std::memory_order_acquire);
        const int64_t at = g_published_ns.load(std::memory_order_acquire);
        if (g_seq.load(std::memory_order_relaxed) != a) continue;
        std::memcpy(out, w, sizeof w);
        *at_ns = at;
        return true;
    }
    return false;
}

// What the game got at the newest step (held_in_game): the action bits of the word left in its input, with the session
// they belong to in the high half.
std::atomic<uint64_t> g_game_word{0};
std::atomic<int64_t> g_game_ns{0};

void publish_game_held(uint32_t session, uint32_t bits) {
    g_game_word.store((uint64_t{session} << 32) | bits, std::memory_order_release);
    g_game_ns.store(now_ns(), std::memory_order_release);
}

// The movement input: kiln.ui.input's share for the next samples, and what the newest sample read and wrote (movement).
// Each pair is one word, so a reader never sees half of one.
uint64_t pair(const float* xy) {
    uint64_t w = 0;
    std::memcpy(&w, xy, sizeof w);
    return w;
}
std::atomic<bool> g_move_wanted{false};  // a mod asked movement(): the stick is read from then on
std::atomic<bool> g_share_move_on{false};
std::atomic<uint64_t> g_share_move{0};
std::atomic<uint64_t> g_move_player{0}, g_move_game{0};
std::atomic<bool> g_move_shared{false};

void publish_movement(const float* player, const float* game, bool shared) {
    g_move_player.store(pair(player), std::memory_order_release);
    g_move_game.store(pair(game), std::memory_order_release);
    g_move_shared.store(shared, std::memory_order_release);
}

void clear_store() {
    publish(KilnGameInputSample{});
    publish_game_held(0, 0);
    const float none[2] = {};
    publish_movement(none, none, false);
    g_share_move_on.store(false, std::memory_order_release);
}

// ---- the gate ----
std::atomic<uint32_t> g_gate{KILN_GAME_INPUT_GATE_UNKNOWN};

// ---- plays (v3): kiln_client_game_input.h "Plays" ----
constexpr uint32_t kSelectChannel = KILN_GAME_ACTION_COUNT;  // the action bar's selection: a channel of its own
constexpr uint32_t kAmmoChannel = kSelectChannel + 1;         // the ammunition's selection: another
enum class Selects : uint8_t { None, ActionBar, Ammo };       // which selection input a step writes
struct PlayStep {
    KilnGameInputStep step{};
    void* user = nullptr;
    uint32_t id = 0;        // the play's own count, from 1: steps queued during a sample wait for the next one
    bool started = false;   // PRESS, HOLD: its action went down
    uint32_t down = 0;      // PRESS: down samples written
    uint32_t samples = 0;   // samples written for it (the result's)
    uint32_t first_step = 0, last_step = 0;
    uint64_t first_seq = 0;
    // whose it is: the client session it was queued in, and that session's player (0: none was sampled yet, so it waits
    // for the session's first sample: first_sample_locked, client_step)
    uint32_t session = 0;
    KilnEntity player = 0;
    int64_t at = 0;             // waiting: when it was queued; once the first sample came: when it may start
    uint32_t client_steps = 0;  // waiting: g_client_steps when it was queued
};
// One action of one play: down from `since` while `holder` (a PRESS running or a HOLD) keeps it.
struct Channel {
    bool down = false;
    bool written = false;  // this sample's write of it is decided
    int64_t since = 0;
    uint32_t holder = 0;
};
struct Play {
    KilnGameInputDoneFn done = nullptr;
    std::array<PlayStep, KILN_GAME_PLAY_MAX_STEPS> steps{};  // unfinished, in the order they were queued
    uint32_t count = 0, next_id = 0;
    std::array<Channel, KILN_GAME_ACTION_COUNT> chans{};
};

// A step queued before the session's first sample ends NO_PLAYER when none came for this long and for this many client
// steps (a loading hitch is one long step).
constexpr int64_t kFirstSampleNs = 1'000'000'000;
constexpr uint32_t kFirstSampleSteps = 3;
std::atomic<uint32_t> g_client_steps{0};  // client_step calls

// ---- subscriptions ----
enum class Kind : uint8_t { Handler, Repeat, Hold, Play, TapHold };
// A tap or hold's state (tap_step): waiting for the input, down and not decided, let go before the hold time and waiting
// for the tap's gap, decided as a hold and still down.
enum class Tap : uint8_t { Idle, Pending, Tapped, Held };
constexpr uint32_t kDefaultHoldMs = 250, kMaxTapMs = 10000;
struct Slot {
    KilnHandle handle = 0;
    KilnOwner owner = 0;
    Kind kind = Kind::Handler;
    KilnGameInputFn fn = nullptr;
    KilnGameInputCondFn cond = nullptr;
    void* user = nullptr;
    uint32_t action = 0;
    uint32_t interval_ms = 0;
    uint32_t holds = 0;    // a hold: KILN_GAME_HOLD_* ...
    uint32_t releases = 0; // ... and the actions it releases
    RepeatState repeat;
    uint32_t flags = 0;    // subscribe2 / play: KILN_GAME_INPUT_WHILE_UNFOCUSED
    bool dead = false;     // ended from inside a callback: skipped, then dropped at the dispatch's end
    bool silent = false;   // a play that ends without calls (its owner is revoked, or its done faulted)
    bool retired = false;  // a dead play whose steps were decided (retire_locked)
    Play play;
    // a tap or hold
    KilnGameInputTapHold tap{};
    KilnGameInputTapHoldFn decided = nullptr;
    Tap phase = Tap::Idle;
    uint64_t since_ms = 0;
};
std::mutex g_list_mu;  // the slots; held by a dispatch across its calls
std::array<Slot, kMaxSubscriptions> g_slots{};
uint32_t g_count = 0;
uint64_t g_next_handle = 0;
std::atomic<uint32_t> g_live_count{0};  // g_count, lock-free for observe's "anyone there?"
thread_local bool t_dispatching = false;

void compact_locked() {
    uint32_t n = 0;
    for (uint32_t i = 0; i < g_count; ++i) {
        if (g_slots[i].dead) continue;
        if (n != i) g_slots[n] = g_slots[i];
        ++n;
    }
    if (n == g_count) return;
    for (uint32_t i = n; i < g_count; ++i) g_slots[i] = Slot{};
    g_count = n;
    g_live_count.store(n, std::memory_order_release);
}

void reset_taps_locked() {
    for (uint32_t i = 0; i < g_count; ++i) g_slots[i].phase = Tap::Idle;
}
void reset_repeats_locked() {
    for (uint32_t i = 0; i < g_count; ++i) g_slots[i].repeat = RepeatState{};
    reset_taps_locked();  // the same ends: a closed gate, another session or player
}

// ---- the observer's own state (main thread only) ----
struct Guard {
    uintptr_t record = 0;
    KilnEntity entity = 0;
    uint32_t session = 0, version = 0;
    uint64_t written = 0, synthetic = 0;  // the word Kiln wrote; the bits it set that the game's sample did not
    // v3 plays: the stick Kiln wrote over the game's own, the action-bar selection it wrote, and whether a play kept an
    // action down at that sample (a skipped writer step ends it: SKIPPED)
    bool stick = false, select = false, plays_down = false;
    float stick_game[2] = {}, stick_kiln[2] = {};
    uint16_t selection = 0;
    bool ammo = false;  // the ammunition's selection Kiln wrote, as the action bar's
    uint16_t ammo_selection = 0;
    // plays_down too: a play's action held down where the game's own sample already had its bits is still a sample the
    // play wrote, and a skipped writer step still ends it SKIPPED
    bool any() const { return synthetic || stick || select || ammo || plays_down; }
};
Guard g_guard;
uint32_t g_prev_session = 0;
KilnEntity g_prev_entity = 0;
uint32_t g_prev_held = 0;
bool g_repeats_reset = true;
uint64_t g_sequence = 0;
uint32_t g_item_id = 0;  // the last held item asked, and its facts
ItemFacts g_item{};
uint32_t g_item_retry = 0;  // not found: samples until it is asked again (the catalogs load after the world starts)
std::atomic<uint32_t> g_ended{0};
// A play's down action lost a sample (the dispatch skipped, the game skipped its writer, a write faulted): the next
// dispatch ends the steps that kept an action down with this reason (0: none). Main thread only.
uint32_t g_play_gap = 0;
// Samples left in which RangedCombatArm [0] and Block [1] are let go as held inputs, after Kiln's last press of them
// (settle_aim). Main thread only.
uint32_t g_let_go[2] = {};
uint64_t g_down_at[KILN_GAME_ACTION_COUNT] = {};  // ms each action was last down in the game's input (a tap's gap)

// ---- binding and the lazy installer ----
std::atomic<bool> g_bound{false};
Layout g_layout{};  // written before g_bound turns true, under g_install_mu
std::mutex g_install_mu;
std::atomic<Installer> g_installer{nullptr};
std::atomic<bool> g_install_failed{false};
int64_t g_last_attempt_ns = 0;
std::atomic<const char*> g_why{kUnbound};
std::atomic<const char*> g_actionbar_why{kActionbarUnbound};  // nullptr: the action-bar hold's sigdb part is ready
// the page swap (swap_query): what the newest sample's holds ask, and a press from a hold that is not over yet
SwapLayout g_swap_layout{};  // written before the hook goes in
std::atomic<bool> g_bar_asked{false}, g_swap_latched{false}, g_swap_was_down{false};
std::atomic<const char*> g_swap_why{kSwapUnbound};
std::atomic<SwapInstaller> g_swap_installer{nullptr};
std::atomic<bool> g_swap_hooked{false};
std::mutex g_swap_mu;  // the installer: once at a time
uint32_t g_swap_attempts = 0;
int64_t g_swap_last_ns = 0;
std::atomic<uint64_t> g_generation{1};

std::atomic<const char*> g_stick_why{kStickUnbound};  // nullptr: the stick's sigdb part is ready
std::atomic<uint64_t> g_samples{0}, g_writes{0}, g_cleared{0}, g_skipped{0}, g_faults{0}, g_sub_faults{0}, g_installs{0},
    g_actionbar{0}, g_plays{0}, g_refused{0};

void changed() { g_generation.fetch_add(1, std::memory_order_acq_rel); }

// The page swap's hook, at the first action-bar hold (never before: who holds nothing gets no hook). A failure leaves
// the hold itself as it was.
void install_swap() {
    if (g_swap_hooked.load(std::memory_order_acquire)) return;
    std::lock_guard install(g_swap_mu);
    const SwapInstaller fn = g_swap_installer.load(std::memory_order_acquire);
    if (!fn || g_swap_hooked.load(std::memory_order_relaxed) || g_swap_why.load(std::memory_order_acquire)) return;
    if (g_swap_attempts && now_ns() - g_swap_last_ns < kInstallRetryNs) return;
    const char* why = nullptr;
    Install result = Install::Failed;
    try {  // a mod's thread: nothing the install throws leaves the call
        result = fn(&why);
    } catch (...) {
        why = kInstallThrew;
    }
    g_swap_last_ns = now_ns();
    ++g_swap_attempts;
    if (result == Install::Bound)
        g_swap_hooked.store(true, std::memory_order_release);
    else if (result == Install::Failed || g_swap_attempts >= kInstallAttempts)
        g_swap_why.store(why ? why : kSwapFailed, std::memory_order_release);
    else
        return;  // Again: a later hold tries again
    changed();
}

enum class Ready { Bound, Pending, Off };
Ready install_once() {
    const uint64_t seen = g_installs.load(std::memory_order_acquire);
    std::lock_guard install(g_install_mu);
    if (g_bound.load(std::memory_order_acquire)) return Ready::Bound;
    const Installer fn = g_installer.load(std::memory_order_acquire);
    if (!fn) return Ready::Off;
    if (g_installs.load(std::memory_order_relaxed) != seen) return Ready::Pending;  // refused while this one waited
    const int64_t now = now_ns();
    if (seen && now - g_last_attempt_ns < kInstallRetryNs) return Ready::Pending;
    const uint64_t attempt = seen + 1;
    Layout layout{};
    const char* why = nullptr;
    Install result = Install::Failed;
    try {  // a mod's thread: nothing the install throws leaves the call
        result = fn(&layout, &why);
    } catch (...) {
        why = kInstallThrew;
    }
    g_last_attempt_ns = now_ns();
    g_installs.store(attempt, std::memory_order_release);
    if (result == Install::Bound) {
        g_layout = layout;
        g_bound.store(true, std::memory_order_release);
        changed();
        return Ready::Bound;
    }
    if (result == Install::Again && attempt < kInstallAttempts) return Ready::Pending;
    g_install_failed.store(true, std::memory_order_release);
    g_why.store(why ? why : kInstallFailed, std::memory_order_release);
    g_installer.store(nullptr, std::memory_order_release);
    changed();
    return Ready::Off;
}

uint64_t bit(uint8_t n) { return n < 64 ? uint64_t{1} << n : 0; }

// The checks subscribe, repeat and hold share (precheck), then the hooks at the first use (admit).
KilnResult precheck(const Env& env, KilnOwner owner) {
    if (owner == 0) return KILN_ERR_INVALID_ARGUMENT;
    if (env.owner_alive && !env.owner_alive(owner)) return KILN_ERR_REVOKED;
    if (!env.client_side || !env.hooks) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}
KilnResult admit(const Env& env, KilnOwner owner) {
    if (const KilnResult rc = precheck(env, owner); rc != KILN_OK) return rc;
    if (!g_bound.load(std::memory_order_acquire) && install_once() != Ready::Bound) return KILN_ERR_UNAVAILABLE;
    return KILN_OK;
}

KilnResult add_locked(const Slot& proto, KilnHandle* out) {
    if (g_count >= kMaxSubscriptions) return KILN_ERR_BUFFER_TOO_SMALL;
    Slot s = proto;
    s.handle = ++g_next_handle;
    g_slots[g_count++] = s;
    g_live_count.store(g_count, std::memory_order_release);
    *out = s.handle;
    return KILN_OK;
}
KilnResult add(const Slot& proto, KilnHandle* out) {
    if (t_dispatching) return add_locked(proto, out);  // from inside a callback: the list is this thread's already
    std::lock_guard lock(g_list_mu);
    return add_locked(proto, out);
}

// Ask every live slot, in order, for this sample: the press and release answers in base; then the holds' releases win
// over every press (whatever order they came in). Returns what the holds keep (KILN_GAME_HOLD_*).
// `unfocused`: the gate is closed by focus only, and only the slots that asked for it (KILN_GAME_INPUT_WHILE_UNFOCUSED)
// are asked; repeats start over and holds hold nothing (they keep the focus gate). *hold_releases: the holds' releases.
uint32_t dispatch_locked(KilnGameInputSample& base, uint64_t now_ms, const Game& g, bool unfocused,
                         uint32_t* hold_releases) {
    t_dispatching = true;
    uint32_t holds = 0, releases = 0;
    const uint32_t n = g_count;  // one added from inside a callback is asked from the next sample on
    for (uint32_t i = 0; i < n; ++i) {
        Slot& s = g_slots[i];
        if (s.dead || s.kind == Kind::Play || s.kind == Kind::TapHold) continue;
        if (unfocused && !(s.flags & KILN_GAME_INPUT_WHILE_UNFOCUSED)) {
            if (s.kind == Kind::Repeat) s.repeat = RepeatState{};
            continue;
        }
        if (s.kind == Kind::Hold) {
            holds |= s.holds;
            releases |= s.releases;
            continue;
        }
        if (s.kind == Kind::Handler) {
            KilnGameInputSample io = base;
            if (!g.call(s.fn, &io, s.user)) {
                s.dead = true;
                g_sub_faults.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            base.release = io.release & kKnownActions;  // a bit in both: released
            base.press = io.press & kKnownActions & ~base.release;
            continue;
        }
        const uint32_t a = 1u << s.action;
        bool active = (base.held & a) != 0;
        if (s.cond) {
            bool r = false;
            if (!g.call_cond(s.cond, &base, s.user, &r)) {
                s.dead = true;
                g_sub_faults.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            active = r;
        }
        switch (repeat_step(s.repeat, active, now_ms, s.interval_ms)) {
            case Step::Press:
                base.press |= a;
                base.release &= ~a;
                break;
            case Step::Release:
                base.release |= a;
                base.press &= ~a;
                break;
            case Step::None:
                break;
        }
    }
    base.release |= releases;
    base.press &= ~releases;
    t_dispatching = false;
    *hold_releases = releases;
    return holds;
}

// One sample of a tap or hold that is not decided as a hold and whose cond says so: returns the decision (0, KILN_GAME_TAP or KILN_GAME_HOLD); *block:
// keep the source actions from the game at this sample.
uint32_t tap_step(Slot& s, const KilnGameInputSample& sample, uint64_t now_ms, bool* block) {
    const uint32_t source = s.tap.source;
    const bool down = (sample.held & source) != 0;
    if (s.phase == Tap::Idle) {
        if ((sample.pressed & source) != source) return 0;  // the input is the player's
        s.phase = Tap::Pending;
        s.since_ms = now_ms;
    }
    *block = true;
    if (s.phase == Tap::Pending) {
        if (now_ms - s.since_ms >= s.tap.hold_ms) {
            s.phase = down ? Tap::Held : Tap::Idle;
            return KILN_GAME_HOLD;
        }
        if (down) return 0;
        s.phase = Tap::Tapped;
    }
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if ((s.tap.tap & (1u << a)) && g_down_at[a] && now_ms - g_down_at[a] < s.tap.tap_gap_ms) return 0;  // queued
    s.phase = Tap::Idle;
    return KILN_GAME_TAP;
}

// The taps and holds, newest first: of two that share a source action the newest whose cond says so decides. *press and
// *block: what the player's own input becomes, before the subscribers' answers.
void run_taps_locked(const KilnGameInputSample& sample, uint64_t now_ms, const Game& g, uint32_t* press, uint32_t* block) {
    t_dispatching = true;
    uint32_t claimed = 0;
    for (uint32_t i = g_count; i-- > 0;) {
        Slot& s = g_slots[i];
        if (s.dead || s.kind != Kind::TapHold) continue;
        // decided as a hold: the source stays back until it is let go, whatever cond says by now (the hold itself may have
        // changed it: the glider is open) and whoever came since; let through now it would be a second press for the game
        if (s.phase == Tap::Held) {
            if (sample.held & s.tap.source) {
                *block |= s.tap.source;
                claimed |= s.tap.source;
                continue;
            }
            s.phase = Tap::Idle;
        }
        bool eligible = !(s.tap.source & claimed);
        if (eligible && s.cond && !g.call_cond(s.cond, &sample, s.user, &eligible)) {
            s.dead = true;
            g_sub_faults.fetch_add(1, std::memory_order_relaxed);
            continue;
        }
        if (!eligible || s.dead) {  // dead: unsubscribed from inside its own cond
            s.phase = Tap::Idle;
            continue;
        }
        claimed |= s.tap.source;
        bool blocked = false;
        const uint32_t decision = tap_step(s, sample, now_ms, &blocked);
        if (blocked) *block |= s.tap.source;
        if (!decision) continue;
        *press |= decision == KILN_GAME_TAP ? s.tap.tap : s.tap.hold;
        if (!s.decided) continue;
        if (!g.call_decided) s.decided(decision, &sample, s.user);
        else if (!g.call_decided(s.decided, decision, &sample, s.user)) {
            s.dead = true;
            g_sub_faults.fetch_add(1, std::memory_order_relaxed);
        }
    }
    t_dispatching = false;
}

// KILN_GAME_HOLD_ACTIONBAR: the game's own "no selection input" (its fill's first store) over whatever the sample put in
// the record's actionbarSelection; written only when there is something to hold.
void hold_actionbar(uintptr_t at, const Game& g) {
    uint16_t selection = 0;
    if (!g.read(&selection, at, sizeof selection)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!selection) return;
    const uint16_t none = 0;
    if (!g.write(at, &none, sizeof none)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_actionbar.fetch_add(1, std::memory_order_relaxed);
}

// ---- plays: results (kiln_client_game_input.h "Plays") ----
std::atomic<DoneGuard> g_done_guard{nullptr};

// A play's done, with the list held by this thread, marked as this thread's for the call (a play_step or unsubscribe
// from inside it only touches the list, as from inside a subscriber). False when it faulted.
bool call_done_locked(KilnGameInputDoneFn fn, const KilnGameInputResult& r, void* user) {
    if (!fn) return true;
    const bool was = t_dispatching;
    t_dispatching = true;
    bool ok = true;
    if (const DoneGuard guard = g_done_guard.load(std::memory_order_acquire)) ok = guard(fn, &r, user);
    else fn(&r, user);
    t_dispatching = was;
    if (!ok) g_sub_faults.fetch_add(1, std::memory_order_relaxed);
    return ok;
}

KilnGameInputResult result_of(const PlayStep& st, uint32_t status, uint32_t reason, uint32_t gate_now, uint64_t seq) {
    KilnGameInputResult r{};
    r.size = sizeof r;
    r.status = status;
    r.reason = reason;
    r.gate = gate_now;
    r.samples = st.samples;
    r.first_step = st.first_step;
    r.last_step = st.last_step;
    r.first_sequence = st.first_seq;
    r.last_sequence = seq;
    return r;
}

// One result of `slot`'s play; a fault ends the play without further calls.
void deliver_locked(Slot& slot, const KilnGameInputResult& r, void* user) {
    if (slot.silent) return;
    if (!call_done_locked(slot.play.done, r, user)) slot.dead = slot.silent = true;
}

Slot* find_locked(KilnHandle h) {
    for (uint32_t i = 0; i < g_count; ++i)
        if (g_slots[i].handle == h) return &g_slots[i];
    return nullptr;
}

// Accepted steps wait here for the game's input message of their last sample (message: checked) or the next sample
// (unchecked). Under g_list_mu; g_pending_live mirrors the count for message's lock-free "anything to check?".
struct Pending {
    KilnHandle play = 0;
    void* user = nullptr;
    KilnGameInputResult r{};
    uint64_t mask = 0, expect = 0;  // the action's digitalInput bits, and what the step asked for in them
    Selects select = Selects::None;  // SELECT, SELECT_AMMO: the selection as Kiln wrote it
    uint16_t selection = 0;
};
constexpr uint32_t kMaxPending = 64;
std::array<Pending, kMaxPending> g_pending{};
uint32_t g_pending_n = 0;
std::atomic<uint32_t> g_pending_live{0};
struct PendingAt {
    uintptr_t record = 0;
    KilnEntity entity = 0;
    uint32_t session = 0, version = 0;
} g_pending_at;

// Delivers the pending results unchecked: all of them (only 0) or one play's.
void flush_pending_locked(KilnHandle only) {
    uint32_t keep = 0;
    const uint32_t total = g_pending_n;  // nothing adds to it during the calls (only a dispatch does)
    for (uint32_t i = 0; i < total; ++i) {
        Pending e = g_pending[i];
        if (only && e.play != only) {
            g_pending[keep++] = e;
            continue;
        }
        e.r.flags |= KILN_GAME_RESULT_UNCHECKED;
        if (Slot* sl = find_locked(e.play)) deliver_locked(*sl, e.r, e.user);
    }
    for (uint32_t i = keep; i < total; ++i) g_pending[i] = Pending{};
    g_pending_n = keep;
    g_pending_live.store(keep, std::memory_order_release);
}

void remove_step(Play& p, uint32_t i) {
    for (uint32_t j = i + 1; j < p.count; ++j) p.steps[j - 1] = p.steps[j];
    p.steps[--p.count] = PlayStep{};
}

Selects selects(uint32_t kind) {
    return kind == KILN_GAME_STEP_SELECT        ? Selects::ActionBar
           : kind == KILN_GAME_STEP_SELECT_AMMO ? Selects::Ammo
                                                : Selects::None;
}

// A step that kept its action down lets it go: Kiln stops writing it (the game's own sample stands).
void let_go(Play& p, const PlayStep& st) {
    if (selects(st.step.kind) != Selects::None || st.step.action >= KILN_GAME_ACTION_COUNT) return;
    Channel& c = p.chans[st.step.action];
    if (c.down && c.holder == st.id) {
        const bool written = c.written;
        c = Channel{};
        c.written = written;
    }
}

void refuse_locked(Slot& slot, uint32_t i, uint32_t reason, uint32_t gate_now, uint64_t seq) {
    Play& p = slot.play;
    const PlayStep st = p.steps[i];
    remove_step(p, i);
    let_go(p, st);
    g_refused.fetch_add(1, std::memory_order_relaxed);
    deliver_locked(slot, result_of(st, KILN_GAME_RESULT_REFUSED, reason, gate_now, seq), st.user);
}

// Its last sample is written: pending until the input message of that sample (or the next sample) decides it. `mask` the
// action's bits and `want` what this step asked for in them (or the selection it asked for): the sample's own word may
// hold another play's (observe refuses it CHANGED at once then), the message's another change.
void accept_locked(Slot& slot, uint32_t i, uint32_t gate_now, uint64_t seq, uint64_t mask, uint64_t want,
                   Selects select, uint16_t selection) {
    Play& p = slot.play;
    const PlayStep st = p.steps[i];
    remove_step(p, i);
    let_go(p, st);
    if (slot.silent) return;
    Pending e{slot.handle, st.user, result_of(st, KILN_GAME_RESULT_ACCEPTED, 0, gate_now, seq), mask, want, select, selection};
    if (g_pending_n < kMaxPending) {
        g_pending[g_pending_n++] = e;
        return;
    }
    e.r.flags |= KILN_GAME_RESULT_UNCHECKED;  // no room to check it
    deliver_locked(slot, e.r, e.user);
}

// Every step of the play queued before now ends with why(step), 0 keeps it (steps queued from inside these calls wait for
// the next sample); its actions go up (Kiln stops writing them).
template <class Why>
void end_each_step_locked(Slot& slot, Why why, uint32_t gate_now, uint64_t seq) {
    Play& p = slot.play;
    const uint32_t newest = p.next_id;
    for (uint32_t i = 0; i < p.count;) {
        const uint32_t reason = p.steps[i].id > newest ? uint32_t{KILN_GAME_REFUSED_NONE} : why(p.steps[i]);
        if (reason) refuse_locked(slot, i, reason, gate_now, seq);
        else ++i;
    }
    for (Channel& c : p.chans) c = Channel{};
}
void end_steps_locked(Slot& slot, uint32_t reason, uint32_t gate_now, uint64_t seq) {
    end_each_step_locked(slot, [reason](const PlayStep&) { return reason; }, gate_now, seq);
}

// The sample's player is the step's: the one it was queued for, or the first of the session it waits for.
bool for_player(const PlayStep& st, const KilnGameInputSample& s) {
    return st.session == s.client_session && (!st.player || st.player == s.player);
}

// The first sample the play's waiting steps get: the first of them may start now, each later one as long after it as it
// was queued after it.
void first_sample_locked(Play& p, const KilnGameInputSample& s, int64_t now) {
    bool first = true;
    int64_t late = 0;
    for (uint32_t i = 0; i < p.count; ++i) {
        PlayStep& st = p.steps[i];
        if (st.player || st.session != s.client_session) continue;
        if (first) late = now - st.at;
        first = false;
        st.player = s.player;
        st.at += late;
    }
}

// The play's steps that waited for a first sample longer than they may (client_step): NO_PLAYER.
void end_waiting_locked(Slot& slot, int64_t now, uint32_t steps) {
    Play& p = slot.play;
    const uint32_t newest = p.next_id;
    for (uint32_t i = 0; i < p.count && !slot.dead;) {
        const PlayStep& st = p.steps[i];
        if (st.player || st.id > newest || now - st.at < kFirstSampleNs || steps - st.client_steps < kFirstSampleSteps) ++i;
        else refuse_locked(slot, i, KILN_GAME_REFUSED_NO_PLAYER, gate(), 0);
    }
}

// The steps that kept an action down lost a sample (g_play_gap): they end with `reason`, their actions up.
void gap_locked(Slot& slot, uint32_t reason, uint32_t gate_now, uint64_t seq) {
    Play& p = slot.play;
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a) {
        const Channel c = p.chans[a];
        if (!c.down) continue;
        p.chans[a] = Channel{};
        for (uint32_t i = 0; i < p.count; ++i)
            if (p.steps[i].id == c.holder) {
                refuse_locked(slot, i, reason, gate_now, seq);
                break;
            }
    }
}

// Dead plays decide what is left (their pending results unchecked, their unfinished steps REFUSED ENDED; nothing for a
// silent one), then the list drops every dead slot. A call may end another play: again until none is left.
void retire_locked() {
    for (bool again = true; again;) {
        again = false;
        for (uint32_t i = 0; i < g_count; ++i) {
            if (!g_slots[i].dead || g_slots[i].kind != Kind::Play || g_slots[i].retired) continue;
            g_slots[i].retired = again = true;
            flush_pending_locked(g_slots[i].handle);
            Slot& sl = g_slots[i];  // a call may add slots (never moves one: the array is fixed until the compaction)
            while (sl.play.count) {  // play_step answers NOT_FOUND for a dead play: nothing is added meanwhile
                const PlayStep st = sl.play.steps[0];
                remove_step(sl.play, 0);
                g_refused.fetch_add(1, std::memory_order_relaxed);
                deliver_locked(sl, result_of(st, KILN_GAME_RESULT_REFUSED, KILN_GAME_REFUSED_ENDED, gate(), 0), st.user);
            }
            for (Channel& c : sl.play.chans) c = Channel{};
        }
    }
    compact_locked();
}

// ---- plays: one sample ----
struct Frame {
    const Layout* l = nullptr;
    const KilnGameInputSample* s = nullptr;
    int64_t now = 0;
    uint32_t blocked = 0;   // actions a hold releases
    bool bar_held = false;  // a hold holds the action bar
    bool bar_ok = false;    // SELECT's field is here (Layout.actionbar)
    bool stick_ok = false;  // STICK's field is here (Layout.stick)
    bool ammo_ok = false;   // SELECT_AMMO's field is here (Layout.ammo)
    // what the plays write
    uint64_t clear = 0, set = 0;
    bool stick = false;
    float stick_xy[2] = {};
    bool select = false;
    uint16_t selection = 0;
    bool ammo = false;
    uint16_t ammo_selection = 0;
    uint64_t kept = 0;   // the bits the plays' down actions ask for (an up sample of another action leaves them set)
    bool down = false;   // a play keeps an action down at this sample
    uint32_t downs = 0;  // ... and which (down wins: another play's up sample of one of them writes nothing)
};

void mark(PlayStep& st, const KilnGameInputSample& s) {
    if (!st.samples) {
        st.first_step = s.step;
        st.first_seq = s.sequence;
    }
    ++st.samples;
    st.last_step = s.step;
}

// Two plays of one action at one sample are two keys bound to it, as the game's mapper sees them: down while either is
// down (down wins over the other's up sample, which then writes nothing), each adding its own hold bits.
// Down: the action's down bits, and its Hold bits once it has been down longer than the game's hold time. The bits this
// step asked for.
uint64_t put_down(Frame& f, const Channel& c, uint32_t a) {
    uint64_t bits = f.l->down[a];
    if (f.now - c.since > f.l->hold_ns[a]) bits |= f.l->hold_bits[a];
    const uint64_t family = f.l->family[a];
    f.clear |= family;
    f.set = (f.downs & (1u << a)) ? f.set | bits : (f.set & ~family) | bits;
    f.downs |= 1u << a;
    f.kept |= bits;
    f.down = true;
    return bits;
}
// Up: its Release bits, and its Tap bits when it was down no longer than the game's tap time. The bits this step asked
// for (another play keeping the action down at this sample wins: nothing is written for it; so does a play keeping another
// action down by the same bit, Block and an aim by Block).
uint64_t put_up(Frame& f, const Channel& c, uint32_t a) {
    uint64_t bits = f.l->up_bits[a];
    if (f.now - c.since <= f.l->tap_ns[a]) bits |= f.l->tap_bits[a];
    const uint64_t family = f.l->family[a];
    f.clear |= family;
    if (!(f.downs & (1u << a))) f.set = (f.set & ~(family & ~f.kept)) | bits;
    return bits;
}
void put_stick(Frame& f, const PlayStep& st) {
    if (!(st.step.flags & KILN_GAME_STEP_STICK)) return;
    f.stick = true;
    f.stick_xy[0] = st.step.stick_x;
    f.stick_xy[1] = st.step.stick_y;
}

uint16_t selection_of(const KilnGameInputStep& st) {
    const uint16_t absolute = (st.flags & KILN_GAME_STEP_RELATIVE) ? 0 : 1;  // keen::ecs::SelectionInput.isAbsolute
    const uint8_t value = static_cast<uint8_t>(static_cast<int8_t>(st.slot));
    return static_cast<uint16_t>(absolute | (value << 8));
}

uint32_t index_of(const Play& p, uint32_t id) {
    for (uint32_t i = 0; i < p.count; ++i)
        if (p.steps[i].id == id) return i;
    return UINT32_MAX;
}

// One play at an open sample: the first unfinished step of each action (and of each selection) moves on, in the order
// they were queued; then the actions its HOLDs keep down. Refusals are delivered at once; accepted steps go pending.
void run_play_locked(Slot& slot, Frame& f) {
    Play& p = slot.play;
    const KilnGameInputSample& s = *f.s;
    const uint32_t gate_now = s.gate;
    const uint64_t seq = s.sequence;
    const uint32_t newest = p.next_id;  // steps queued during this sample wait for the next one
    bool busy[kAmmoChannel + 1] = {};
    for (Channel& c : p.chans) c.written = false;
    first_sample_locked(p, s, f.now);
    for (uint32_t i = 0; i < p.count && !slot.dead;) {
        PlayStep& st = p.steps[i];
        if (!st.player || st.at > f.now) break;  // its time has not come: neither it nor what was queued after it
        const uint32_t kind = st.step.kind;
        if (st.id > newest || (kind == KILN_GAME_STEP_HOLD && st.started)) {  // a started HOLD: its channel, below
            ++i;
            continue;
        }
        const Selects which = selects(kind);
        const uint32_t ch = which == Selects::ActionBar ? kSelectChannel : which == Selects::Ammo ? kAmmoChannel : st.step.action;
        if (busy[ch]) {
            ++i;
            continue;
        }
        if (which != Selects::None) {
            const bool bar = which == Selects::ActionBar;
            if (bar ? !f.bar_ok : !f.ammo_ok) {
                refuse_locked(slot, i, KILN_GAME_REFUSED_UNSUPPORTED, gate_now, seq);
                continue;
            }
            if (bar && f.bar_held) {
                refuse_locked(slot, i, KILN_GAME_REFUSED_BLOCKED, gate_now, seq);
                continue;
            }
            const uint16_t selection = selection_of(st.step);
            (bar ? f.select : f.ammo) = true;
            (bar ? f.selection : f.ammo_selection) = selection;
            mark(st, s);
            busy[ch] = true;
            accept_locked(slot, i, gate_now, seq, 0, 0, which, selection);
            continue;
        }
        const uint32_t a = st.step.action;
        Channel& c = p.chans[a];
        if (!f.l->down[a] || ((st.step.flags & KILN_GAME_STEP_STICK) && !f.stick_ok)) {
            refuse_locked(slot, i, KILN_GAME_REFUSED_UNSUPPORTED, gate_now, seq);
            continue;
        }
        if (kind == KILN_GAME_STEP_RELEASE) {
            if (!c.down) {
                refuse_locked(slot, i, KILN_GAME_REFUSED_NOT_DOWN, gate_now, seq);
                continue;
            }
            if (f.blocked & (1u << a)) {  // a hold releases the action now: it wins, the play writes no release for it
                if (const uint32_t j = index_of(p, c.holder); j != UINT32_MAX) {  // the HOLD it ends: queued before it
                    refuse_locked(slot, j, KILN_GAME_REFUSED_BLOCKED, gate_now, seq);
                    if (j < i) --i;
                }
                refuse_locked(slot, i, KILN_GAME_REFUSED_BLOCKED, gate_now, seq);
                continue;
            }
            const uint64_t up = put_up(f, c, a);
            mark(st, s);
            busy[a] = true;
            const uint32_t holder = c.holder;
            c = Channel{};
            c.written = true;
            if (const uint32_t j = index_of(p, holder); j != UINT32_MAX) {  // the HOLD it ends: queued before it
                mark(p.steps[j], s);
                accept_locked(slot, j, gate_now, seq, f.l->family[a], up, Selects::None, 0);
                if (j < i) --i;
            }
            accept_locked(slot, i, gate_now, seq, f.l->family[a], up, Selects::None, 0);
            continue;
        }
        // PRESS or HOLD
        if (f.blocked & (1u << a)) {
            refuse_locked(slot, i, KILN_GAME_REFUSED_BLOCKED, gate_now, seq);
            continue;
        }
        if (!st.started) {
            if (c.down) {
                refuse_locked(slot, i, KILN_GAME_REFUSED_DOWN, gate_now, seq);
                continue;
            }
            st.started = true;
            c.down = true;
            c.since = f.now;
            c.holder = st.id;
        }
        busy[a] = true;
        const uint32_t want = st.step.samples ? st.step.samples : 1;
        if (kind == KILN_GAME_STEP_HOLD || st.down < want) {
            put_down(f, c, a);
            c.written = true;
            if (kind == KILN_GAME_STEP_PRESS) ++st.down;
            mark(st, s);
            put_stick(f, st);
            ++i;
            continue;
        }
        const uint64_t up = put_up(f, c, a);  // the PRESS's up sample
        mark(st, s);
        c = Channel{};
        c.written = true;
        accept_locked(slot, i, gate_now, seq, f.l->family[a], up, Selects::None, 0);
    }
    // the actions the play's HOLDs keep down
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT && !slot.dead; ++a) {
        Channel& c = p.chans[a];
        if (!c.down || c.written) continue;
        const uint32_t j = index_of(p, c.holder);
        if (j == UINT32_MAX) {  // nobody keeps it (cannot happen: a holder that ends lets go)
            c = Channel{};
            continue;
        }
        if (f.blocked & (1u << a)) {
            refuse_locked(slot, j, KILN_GAME_REFUSED_BLOCKED, gate_now, seq);
            continue;
        }
        put_down(f, c, a);
        c.written = true;
        mark(p.steps[j], s);
        put_stick(f, p.steps[j]);
    }
}

}  // namespace

bool make_layout(const Bits& b, Layout* out) {
    const uint8_t all[] = {b.mainhand,   b.mainhand_tap, b.mainhand_hold, b.mainhand_release, b.contextual,
                           b.contextual_tap, b.contextual_hold, b.block, b.evade, b.jump, b.ranged_arm, b.ranged_shoot,
                           b.ranged_shoot_tap, b.sneak, b.sprint};
    for (const uint8_t n : all)
        if (n > 63) return false;
    const uint8_t special[] = {b.special, b.special_tap, b.special_hold};  // optional: all three, or the action has none
    bool has_special = true;
    for (const uint8_t n : special)
        if (n > 63) has_special = false;
    Layout l = *out;
    l.down[KILN_GAME_ACTION_PRIMARY_ATTACK] = bit(b.mainhand) | bit(b.ranged_shoot) | bit(b.ranged_shoot_tap);
    l.family[KILN_GAME_ACTION_PRIMARY_ATTACK] = l.down[KILN_GAME_ACTION_PRIMARY_ATTACK] | bit(b.mainhand_tap) |
                                                bit(b.mainhand_hold) | bit(b.mainhand_release);
    l.down[KILN_GAME_ACTION_SECONDARY_ATTACK] = l.family[KILN_GAME_ACTION_SECONDARY_ATTACK] = bit(b.ranged_arm);
    l.down[KILN_GAME_ACTION_BLOCK] = l.family[KILN_GAME_ACTION_BLOCK] = bit(b.block);
    l.down[KILN_GAME_ACTION_DODGE] = l.family[KILN_GAME_ACTION_DODGE] = bit(b.evade);
    l.down[KILN_GAME_ACTION_JUMP] = l.family[KILN_GAME_ACTION_JUMP] = bit(b.jump);
    l.down[KILN_GAME_ACTION_INTERACT] = bit(b.contextual);
    l.family[KILN_GAME_ACTION_INTERACT] = bit(b.contextual) | bit(b.contextual_tap) | bit(b.contextual_hold);
    l.down[KILN_GAME_ACTION_SNEAK] = l.family[KILN_GAME_ACTION_SNEAK] = bit(b.sneak);
    l.down[KILN_GAME_ACTION_SPRINT] = l.family[KILN_GAME_ACTION_SPRINT] = bit(b.sprint);
    l.down[KILN_GAME_ACTION_SPECIAL] = has_special ? bit(b.special) : 0;
    l.family[KILN_GAME_ACTION_SPECIAL] = has_special ? bit(b.special) | bit(b.special_tap) | bit(b.special_hold) : 0;
    l.down[KILN_GAME_ACTION_GLIDE] = l.family[KILN_GAME_ACTION_GLIDE] = bit(b.glider);  // 0 without it (kNoBit)
    // the pad's trigger here, the right mouse button's Block at a keyboard sample (sample_layout): without the record's
    // inputMode the two cannot be told apart, and the action has no bits
    l.down[KILN_GAME_ACTION_SECONDARY_BUTTON] = l.family[KILN_GAME_ACTION_SECONDARY_BUTTON] =
        b.input_mode && b.keyboard_mouse != kNoBit ? bit(b.ranged_arm) : 0;
    // v3 plays: the game mapper's Hold, Tap and Release triggers of the same keys (docs/re/game-input.md "Holds, taps and
    // releases"); the other actions are Pressed triggers only. Every time not named is the mapper's default (0.6 s).
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a) {
        l.hold_bits[a] = l.tap_bits[a] = l.up_bits[a] = 0;
        l.hold_ns[a] = l.tap_ns[a] = kContextualTimeNs;
    }
    l.hold_bits[KILN_GAME_ACTION_PRIMARY_ATTACK] = bit(b.mainhand_hold);
    l.tap_bits[KILN_GAME_ACTION_PRIMARY_ATTACK] = bit(b.mainhand_tap);
    l.up_bits[KILN_GAME_ACTION_PRIMARY_ATTACK] = bit(b.mainhand_release);
    l.hold_ns[KILN_GAME_ACTION_PRIMARY_ATTACK] = l.tap_ns[KILN_GAME_ACTION_PRIMARY_ATTACK] = kMainhandTimeNs;
    l.hold_bits[KILN_GAME_ACTION_INTERACT] = bit(b.contextual_hold);
    l.tap_bits[KILN_GAME_ACTION_INTERACT] = bit(b.contextual_tap);
    if (has_special) {
        l.hold_bits[KILN_GAME_ACTION_SPECIAL] = bit(b.special_hold);
        l.tap_bits[KILN_GAME_ACTION_SPECIAL] = bit(b.special_tap);
    }
    l.input_mode = b.keyboard_mouse == kNoBit ? 0 : b.input_mode;
    l.toggles = b.toggles;
    l.keyboard_mouse = b.keyboard_mouse;
    l.ammo = b.ammo;
    *out = l;
    return true;
}

Layout aim_layout(const Layout& l, bool block_aims) {
    Layout out = l;
    if (block_aims) {
        out.down[KILN_GAME_ACTION_SECONDARY_ATTACK] = l.down[KILN_GAME_ACTION_BLOCK];
        out.family[KILN_GAME_ACTION_SECONDARY_ATTACK] |= l.down[KILN_GAME_ACTION_BLOCK];
    }
    return out;
}

Layout sample_layout(const Layout& l, bool keyboard, bool item_aims) {
    Layout out = aim_layout(l, keyboard && item_aims);
    if (keyboard && l.down[KILN_GAME_ACTION_SECONDARY_BUTTON])
        out.down[KILN_GAME_ACTION_SECONDARY_BUTTON] = out.family[KILN_GAME_ACTION_SECONDARY_BUTTON] =
            l.down[KILN_GAME_ACTION_BLOCK];
    return out;
}

uint32_t held_actions(const Layout& base, const Layout& l, uint64_t word) {
    return (decode(base, word) & ~(1u << KILN_GAME_ACTION_SECONDARY_BUTTON)) | decode(l, word);
}

bool resolve_bits(const KilnTypesApi* types, Bits* out, std::string* missing) {
    if (!types) return false;
    constexpr std::string_view kInput = "keen::ecs::PlayerInputType";
    struct Want {
        std::string_view name;
        uint8_t* out;
    };
    Bits b{};
    const Want want[] = {
        {"MainhandAction", &b.mainhand},         {"MainhandAction_Tap", &b.mainhand_tap},
        {"MainhandAction_Hold", &b.mainhand_hold}, {"MainhandAction_Release", &b.mainhand_release},
        {"ContextualAction", &b.contextual},     {"ContextualAction_Tap", &b.contextual_tap},
        {"ContextualAction_Hold", &b.contextual_hold}, {"Block", &b.block},
        {"Evade", &b.evade},                     {"Jump", &b.jump},
        {"RangedCombatArm", &b.ranged_arm},      {"RangedCombatShoot", &b.ranged_shoot},
        {"RangedCombatShoot_Tap", &b.ranged_shoot_tap}, {"Sneak", &b.sneak}, {"Sprint", &b.sprint},
    };
    const Want optional[] = {  // absent: their action has no bits on this build (make_layout), nothing else changes
        {"SpecialAbility", &b.special}, {"SpecialAbility_Tap", &b.special_tap}, {"SpecialAbility_Hold", &b.special_hold},
        {"Glider", &b.glider},
    };
    for (const Want& w : optional) {
        const int64_t v = game_enum::value(types, kInput, w.name);
        *w.out = v >= 0 && v <= 63 ? static_cast<uint8_t>(v) : kNoBit;
    }
    // the aim's fields of the record (aim_layout, settle_aim), each only as the type Kiln reads
    const uint32_t record = game_enum::type_size(types, "keen::ecs::ClientPlayerInput");
    auto offset = [&](std::string_view name, uint32_t want_size) -> uint32_t {
        uint64_t at = 0;
        uint32_t size = 0;
        return game_enum::field(types, "keen::ecs::ClientPlayerInput", name, &at, &size) && size == want_size &&
                       at + size <= record
                   ? static_cast<uint32_t>(at)
                   : 0;
    };
    b.input_mode = offset("inputMode", 1);
    b.toggles = offset("toggleConfig", 8);
    {  // SELECT_AMMO's field, inside the record's client-only part
        uint64_t part = 0, at = 0;
        uint32_t part_size = 0, size = 0;
        // kiln-game-value: kiln.types keen::ecs::ClientOnlyPlayerInput.inventoryStockSelection (used only at the size Kiln writes)
        if (game_enum::field(types, "keen::ecs::ClientPlayerInput", "clientOnlyPlayerInput", &part, &part_size) &&
            game_enum::field(types, "keen::ecs::ClientOnlyPlayerInput", "inventoryStockSelection", &at, &size) && size == 2 &&
            at + size <= part_size && part + part_size <= record)
            b.ammo = static_cast<uint32_t>(part + at);
    }
    const int64_t keyboard = game_enum::value(types, "keen::InputMode", "KeyboardMouse");
    if (keyboard >= 0 && keyboard < kNoBit) b.keyboard_mouse = static_cast<uint8_t>(keyboard);
    bool all = true;
    for (const Want& w : want) {
        const int64_t v = game_enum::value(types, kInput, w.name);
        if (v < 0 || v > 63) {
            if (missing) *missing += std::string(missing->empty() ? "" : ", ") + "PlayerInputType." + std::string(w.name);
            all = false;
            continue;
        }
        *w.out = static_cast<uint8_t>(v);
    }
    if (all) *out = b;
    return all;
}

uint32_t decode(const Layout& l, uint64_t digital) {
    uint32_t held = 0;
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (digital & l.down[a]) held |= 1u << a;
    return held;
}

uint64_t apply(const Layout& l, uint64_t digital, uint32_t press, uint32_t release) {
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (release & (1u << a)) digital &= ~l.family[a];
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (press & (1u << a)) digital = (digital & ~l.family[a]) | l.down[a];
    return digital;
}

int64_t world_time(uint32_t step, int64_t period) {
    if (step == 0) return 0;
    if (period == kInf || period == kNegInf) return period;
    return static_cast<int64_t>(static_cast<uint64_t>(period) * step);  // the game's imul: wraps as it does
}

int64_t elapsed(int64_t now, int64_t start) {
    if (now == kInf) return start == kInf ? 0 : kInf;
    if (now == kNegInf) return start == kNegInf ? 0 : kNegInf;
    if (start == kInf) return kNegInf;
    if (start == kNegInf) return kInf;
    return static_cast<int64_t>(static_cast<uint64_t>(now) - static_cast<uint64_t>(start));
}

bool step_register(int64_t modrm, uint32_t* reg) {
    if (modrm < 0 || modrm > 0xff || (modrm & 0xc0) != 0x40) return false;  // mod 01: [base + disp8]
    *reg = 8 + ((static_cast<uint32_t>(modrm) >> 3) & 7);                     // REX.R (the pinned 45): r8..r15
    return true;
}

uint32_t step_of(const KilnRegisters& r, uint32_t reg) {
    uintptr_t v = 0;
    switch (reg) {
        case 8: v = r.r8; break;
        case 9: v = r.r9; break;
        case 10: v = r.r10; break;
        case 11: v = r.r11; break;
        case 12: v = r.r12; break;
        case 13: v = r.r13; break;
        case 14: v = r.r14; break;
        case 15: v = r.r15; break;
        default: return 0;
    }
    return static_cast<uint32_t>(v & 0xffffffffu);
}

uint32_t gate_reason(const GateFacts& f) {
    if (!f.known) return KILN_GAME_INPUT_GATE_UNKNOWN;
    if (!f.playing) return KILN_GAME_INPUT_GATE_NOT_PLAYING;
    if (f.kiln_ui) return KILN_GAME_INPUT_GATE_KILN_UI;
    if (f.hud != kHudInGame) return KILN_GAME_INPUT_GATE_GAME_MENU;
    if (!f.focused) return KILN_GAME_INPUT_GATE_UNFOCUSED;
    return KILN_GAME_INPUT_GATE_OPEN;
}

void publish_gate(const GateFacts& f) { g_gate.store(gate_reason(f), std::memory_order_release); }
uint32_t gate() { return g_gate.load(std::memory_order_acquire); }

ItemLayout item_layout(const KilnTypesApi* types) {
    uint64_t equipment = 0, slot = 0, flags = 0, name = 0;
    uint32_t equipment_size = 0, slot_size = 0, flags_size = 0, name_size = 0;
    const uint32_t info = game_enum::type_size(types, "keen::ItemInfo");
    // kiln-game-value: kiln.types keen::ItemInfo.equipment, flags, debugName (used only at the sizes Kiln reads)
    if (!game_enum::field(types, "keen::ItemInfo", "equipment", &equipment, &equipment_size) ||
        !game_enum::field(types, "keen::EquipmentSetup", "slot", &slot, &slot_size) ||
        !game_enum::field(types, "keen::ItemInfo", "flags", &flags, &flags_size) ||
        !game_enum::field(types, "keen::ItemInfo", "debugName", &name, &name_size) || slot_size != 1 || flags_size != 4 ||
        name_size != 8 || slot + slot_size > equipment_size || equipment + equipment_size > info || flags + flags_size > info ||
        name + name_size > info)
        return {};
    return {static_cast<uint32_t>(equipment + slot), static_cast<uint32_t>(flags), static_cast<uint32_t>(name)};
}

bool names_bow(const char* name, size_t len) {
    for (size_t i = 0; name && i + 3 <= len; ++i)
        if (std::memcmp(name + i, "Bow", 3) == 0) return true;
    return false;
}

bool item_facts(const ItemLayout& l, uintptr_t info, bool (*read)(void* dst, uintptr_t src, size_t n), ItemFacts* out) {
    ItemFacts f{};
    struct {
        int32_t at;
        uint32_t len;
    } name{};
    if (!l.slot || !info || !read(&f.equip_slot, info + l.slot, sizeof f.equip_slot) ||
        !read(&f.item_flags, info + l.flags, sizeof f.item_flags) || !read(&name, info + l.name, sizeof name))
        return false;
    char text[128];  // a longer name counts by its start; one that does not read, as none
    const size_t len = name.len < sizeof text ? name.len : sizeof text;
    if (name.at && len && read(text, info + l.name + static_cast<intptr_t>(name.at), len)) f.bow_name = names_bow(text, len);
    f.found = true;
    *out = f;
    return true;
}

int32_t held_kind(uint32_t held_item, const ItemFacts& item, const Ranged& ranged) {
    if (!held_item || !item.found) return KILN_GAME_HELD_NONE;
    if (item.equip_slot == kSlotMelee) return KILN_GAME_HELD_MELEE;
    if (item.equip_slot == kSlotTool) return KILN_GAME_HELD_TOOL;
    if (item.equip_slot == kSlotBuildTool)  // pickaxes: BuildTool gear that digs; the hammer, blueprints and water are not
        return (item.item_flags & (kFlagHasPide | kFlagTerraformer)) == (kFlagHasPide | kFlagTerraformer) ? KILN_GAME_HELD_TOOL
                                                                                                         : KILN_GAME_HELD_NONE;
    if (item.equip_slot != kSlotRanged) return KILN_GAME_HELD_NONE;
    if (ranged.present && ranged.item == held_item)  // the game's own word for this item
        return ranged.weapon_type == kWeaponBow ? KILN_GAME_HELD_BOW : KILN_GAME_HELD_NONE;
    return item.bow_name ? KILN_GAME_HELD_BOW : KILN_GAME_HELD_NONE;
}

bool bow_drawn(int32_t kind, uint32_t held_item, const Ranged& r, int64_t now) {
    if (kind != KILN_GAME_HELD_BOW || !r.present || r.item != held_item || r.weapon_type != kWeaponBow ||
        r.state != kRangedAimAndCharge)
        return false;
    return elapsed(now, r.start) >= r.charge;  // the game's own test in its ranged weapon update (0x478260)
}

Step repeat_step(RepeatState& s, bool active, uint64_t now_ms, uint32_t interval_ms) {
    if (!active) {
        s = RepeatState{};
        return Step::None;
    }
    switch (s.phase) {
        case Phase::Idle:
            s.phase = Phase::Pressed;
            s.pressed_at_ms = now_ms;
            return Step::Press;
        case Phase::Pressed:
            s.phase = Phase::Waiting;
            return Step::Release;
        case Phase::Waiting:
            if (now_ms - s.pressed_at_ms >= interval_ms) {
                s.phase = Phase::Pressed;
                s.pressed_at_ms = now_ms;
                return Step::Press;
            }
            return Step::Release;
    }
    return Step::None;
}

namespace {
// The sample's device is keyboard and mouse (the record's inputMode; false where the build has none).
bool keyboard_sample(const Layout& l, uintptr_t record, const Game& g) {
    if (!l.input_mode) return false;
    uint8_t mode = 0;
    if (!g.read(&mode, record + l.input_mode, sizeof mode)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    return mode == l.keyboard_mouse;
}

// With keyboard and mouse the game aims the bow, staff or wand in hand by Block (aim_layout).
bool item_aims() { return g_item.found && (g_item.equip_slot == kSlotMidRange || g_item.equip_slot == kSlotRanged); }

// Every sample's last word on the aim: `asked` the bits Kiln pressed at it, `word` the digitalInput it leaves. The player
// can set RangedCombatArm and Block to toggle; the game then turns each press into on or off, and no release ends it. So
// while Kiln presses one, and at the samples after it, its bit is taken out of the record's toggle setting: the input is
// as held as Kiln's press, and ends with it however that ended (the sample writes the player's setting anew each time).
// A button the player holds down themselves meanwhile is theirs until it goes up.
void settle_aim(const Layout& l, uintptr_t record, uint64_t asked, uint64_t word, const Game& g) {
    if (!l.toggles) return;
    const uint64_t bits[2] = {l.down[KILN_GAME_ACTION_SECONDARY_ATTACK], l.down[KILN_GAME_ACTION_BLOCK]};
    uint64_t as_held = 0;
    for (int i = 0; i < 2; ++i) {
        if (asked & bits[i]) g_let_go[i] = kLetGoSamples;
        if (!g_let_go[i]) continue;
        as_held |= bits[i];
        if (!(word & bits[i])) --g_let_go[i];
    }
    uint64_t toggles = 0;
    if (!as_held) return;
    if (!g.read(&toggles, record + l.toggles, sizeof toggles)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    if (!(toggles & as_held)) return;
    toggles &= ~as_held;
    if (!g.write(record + l.toggles, &toggles, sizeof toggles)) g_faults.fetch_add(1, std::memory_order_relaxed);
}
}  // namespace

void observe(const Observation& o, const Game& g) {
    if (!g_bound.load(std::memory_order_acquire) || !o.record || !o.session) return;
    const Layout& base = g_layout;
    uint64_t digital = 0;
    if (!g.read(&digital, o.record + base.digital, sizeof digital)) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    // The writer visited: the record holds the game's sample now, whatever Kiln wrote at an earlier one.
    g_guard = Guard{};
    const bool same = o.session == g_prev_session && o.entity == g_prev_entity;
    if (!same) g_let_go[0] = g_let_go[1] = 0;  // another character's input: nothing of Kiln's is held there

    // The held item: the play state's id, the writer's own lookup key (client/play.held_item).
    uint32_t item_id = 0;
    uintptr_t play = 0;
    if (o.input && g.read(&play, o.input + base.play, sizeof play) && play) {
        if (!g.read(&item_id, play + base.held, sizeof item_id)) item_id = 0;
    }
    if (item_id != g_item_id || (item_id && !g_item.found && !--g_item_retry)) {
        g_item_id = item_id;
        g_item = ItemFacts{};
        g_item_retry = kItemRetrySamples;
        if (item_id && !g.item(item_id, &g_item)) g_item = ItemFacts{};
    }
    // the actions, with the aim of the item in hand: held by any of the game's aim keys, pressed as the one that aims it
    const Layout l = sample_layout(base, keyboard_sample(base, o.record, g), item_aims());
    const uint32_t held = held_actions(base, l, digital);
    const uint32_t pressed = same ? held & ~g_prev_held : held;
    g_prev_session = o.session;
    g_prev_entity = o.entity;
    g_prev_held = held;
    Ranged ranged{};
    int64_t now = 0;
    if (item_id && g_item.found && g_item.equip_slot == kSlotRanged && o.world) {
        if (!g.ranged(o.world, o.entity, &ranged)) ranged = Ranged{};
        int64_t period = 0;
        if (g.read(&period, o.world + l.period, sizeof period)) now = world_time(o.version, period);
        else ranged.present = false;  // no clock: no draw state
    }
    const int32_t kind = held_kind(item_id, g_item, ranged);
    // the player's own movement input, read before anything of Kiln's goes over it (movement)
    float own_move[2] = {};
    const bool moving = l.stick && (g_move_wanted.load(std::memory_order_acquire) || g_share_move_on.load(std::memory_order_acquire)) &&
                        !g_stick_why.load(std::memory_order_acquire) && g.read(own_move, o.record + l.stick, sizeof own_move);
    publish_movement(own_move, own_move, false);

    KilnGameInputSample s{};
    s.size = sizeof s;
    s.player = o.entity;
    s.client_session = o.session;
    s.step = o.version;
    s.held = held;
    s.pressed = pressed;
    s.held_kind = kind;
    s.held_item = item_id;
    s.flags = bow_drawn(kind, item_id, ranged, now) ? uint32_t{KILN_GAME_INPUT_BOW_DRAWN} : 0u;  // one type: g++ -Wextra
    s.gate = gate();
    s.digital = digital;
    s.sequence = ++g_sequence;
    publish(s);
    g_samples.fetch_add(1, std::memory_order_relaxed);

    const bool shared_move = moving && s.gate == KILN_GAME_INPUT_GATE_OPEN && g_share_move_on.load(std::memory_order_acquire);
    if (!g_live_count.load(std::memory_order_acquire) && !shared_move) {
        g_bar_asked.store(false, std::memory_order_release);
        publish_game_held(o.session, held);
        settle_aim(base, o.record, 0, digital, g);
        return;
    }
    std::unique_lock lock(g_list_mu, std::try_to_lock);
    for (int spin = 0; !lock.owns_lock() && spin < kDispatchSpins; ++spin) {
        std::this_thread::yield();
        if (lock.try_lock()) break;
    }
    if (!lock.owns_lock()) {
        g_skipped.fetch_add(1, std::memory_order_relaxed);
        g_play_gap = KILN_GAME_REFUSED_SKIPPED;  // a play's down action was not written at this sample
        publish_game_held(o.session, held);
        settle_aim(base, o.record, 0, digital, g);
        return;
    }
    flush_pending_locked(0);  // what the last sample's input message did not check
    const uint32_t n = g_count;
    if (g_play_gap) {
        for (uint32_t i = 0; i < n; ++i)
            if (g_slots[i].kind == Kind::Play && !g_slots[i].dead) gap_locked(g_slots[i], g_play_gap, s.gate, s.sequence);
        g_play_gap = 0;
    }
    bool flagged = false;  // anyone asked to run while unfocused
    for (uint32_t i = 0; i < n; ++i)
        if (!g_slots[i].dead && (g_slots[i].flags & KILN_GAME_INPUT_WHILE_UNFOCUSED)) flagged = true;
    const bool unfocused = s.gate == KILN_GAME_INPUT_GATE_UNFOCUSED && flagged;
    const bool open = s.gate == KILN_GAME_INPUT_GATE_OPEN || unfocused;
    if (!open || !same) {
        // Closed (or a new session or player): nobody is asked, nothing is written, and every repeat starts over; the
        // plays' steps end (another player's: NO_PLAYER; closed: GATE), their actions up. Steps that waited for this
        // player's first sample stay when the gate is open: it plays them.
        const auto why = [&](const PlayStep& st) -> uint32_t {
            if (!for_player(st, s)) return KILN_GAME_REFUSED_NO_PLAYER;
            return open ? KILN_GAME_REFUSED_NONE : KILN_GAME_REFUSED_GATE;
        };
        if (!g_repeats_reset) reset_repeats_locked();
        g_repeats_reset = true;
        for (uint32_t i = 0; i < n; ++i)
            if (g_slots[i].kind == Kind::Play && !g_slots[i].dead)
                end_each_step_locked(g_slots[i], why, s.gate, s.sequence);
        if (!open) {
            g_bar_asked.store(false, std::memory_order_release);
            publish_game_held(o.session, held);
            settle_aim(base, o.record, 0, digital, g);
            retire_locked();
            return;
        }
    }
    g_repeats_reset = unfocused;  // unfocused: the repeats started over (dispatch_locked)
    const uint64_t now_ms = static_cast<uint64_t>(now_ns() / 1'000'000);
    uint32_t tap_press = 0, tap_block = 0;
    if (unfocused) reset_taps_locked();  // they keep the focus gate, as holds do
    else run_taps_locked(s, now_ms, g, &tap_press, &tap_block);
    uint32_t releases = 0;
    const uint32_t holds = dispatch_locked(s, now_ms, g, unfocused, &releases);
    if ((holds & KILN_GAME_HOLD_ACTIONBAR) && l.actionbar) hold_actionbar(o.record + l.actionbar, g);
    g_bar_asked.store((holds & KILN_GAME_HOLD_ACTIONBAR) != 0, std::memory_order_release);  // swap_query
    // a tap or hold changes the player's own input; the subscribers' presses and every release go over that
    uint64_t written = apply(l, apply(l, digital, tap_press & ~releases, tap_block), s.press, s.release);

    // the plays, over the families of the actions they play (after the subscribers, repeats and holds)
    Frame f;
    f.l = &l;
    f.s = &s;
    f.now = now_ns();
    f.blocked = releases;
    f.bar_held = (holds & KILN_GAME_HOLD_ACTIONBAR) != 0;
    f.bar_ok = l.actionbar != 0;
    f.stick_ok = l.stick != 0;
    f.ammo_ok = l.ammo != 0;
    const uint32_t pending_from = g_pending_n;
    for (uint32_t i = 0; i < n; ++i) {
        Slot& sl = g_slots[i];
        if (sl.kind != Kind::Play || sl.dead) continue;
        if (unfocused && !(sl.flags & KILN_GAME_INPUT_WHILE_UNFOCUSED)) {
            end_steps_locked(sl, KILN_GAME_REFUSED_GATE, s.gate, s.sequence);
            continue;
        }
        run_play_locked(sl, f);
    }
    written = (written & ~f.clear) | f.set;
    // this sample's accepted steps that another play's won over (its down over their up sample, a later selection):
    // the game gets what they asked for neither now nor in the message, so they are refused CHANGED at once
    {
        uint32_t kept = pending_from;
        const uint32_t made = g_pending_n;  // nothing adds to it during the calls (only run_play_locked does)
        for (uint32_t i = pending_from; i < made; ++i) {
            Pending e = g_pending[i];
            g_pending[i] = Pending{};
            if (e.select == Selects::ActionBar ? f.selection == e.selection
                : e.select == Selects::Ammo    ? f.ammo_selection == e.selection
                                               : (written & e.mask) == e.expect) {
                g_pending[kept++] = e;
                continue;
            }
            e.r.status = KILN_GAME_RESULT_REFUSED;
            e.r.reason = KILN_GAME_REFUSED_CHANGED;
            g_refused.fetch_add(1, std::memory_order_relaxed);
            if (Slot* sl = find_locked(e.play)) deliver_locked(*sl, e.r, e.user);
        }
        g_pending_n = kept;
    }

    Guard guard{o.record, o.entity, o.session, o.version, written, written & ~digital};
    bool fault = false;
    const bool play_wrote = f.clear || f.stick || f.select || f.ammo;
    if (shared_move) {  // kiln.ui.input's movement share: over a play's stick
        const uint64_t w = g_share_move.load(std::memory_order_acquire);
        std::memcpy(f.stick_xy, &w, sizeof f.stick_xy);
        f.stick = true;
    }
    uint64_t sent = written;  // the action word the game goes on with (held_in_game)
    if (f.stick) {
        float game_stick[2] = {};
        if (!g.read(game_stick, o.record + l.stick, sizeof game_stick) ||
            !g.write(o.record + l.stick, f.stick_xy, sizeof f.stick_xy)) {
            fault = true;
        } else {
            guard.stick = true;
            std::memcpy(guard.stick_game, game_stick, sizeof game_stick);
            std::memcpy(guard.stick_kiln, f.stick_xy, sizeof f.stick_xy);
        }
    }
    if (f.select) {
        if (!g.write(o.record + l.actionbar, &f.selection, sizeof f.selection)) {
            fault = true;
        } else {
            guard.select = true;
            guard.selection = f.selection;
        }
    }
    if (f.ammo) {
        if (!g.write(o.record + l.ammo, &f.ammo_selection, sizeof f.ammo_selection)) {
            fault = true;
        } else {
            guard.ammo = true;
            guard.ammo_selection = f.ammo_selection;
        }
    }
    if (written != digital) {
        if (!g.write(o.record + l.digital, &written, sizeof written)) {
            fault = true;
            guard.written = guard.synthetic = 0;
            sent = digital;  // the game's own sample stays
        } else {
            g_writes.fetch_add(1, std::memory_order_relaxed);
        }
    }
    uint64_t asked = f.kept;
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (s.press & (1u << a)) asked |= l.down[a];
    settle_aim(base, o.record, asked & written, written, g);
    if (play_wrote) g_plays.fetch_add(1, std::memory_order_relaxed);
    if (fault) {
        g_faults.fetch_add(1, std::memory_order_relaxed);
        // this sample's accepted steps were not written as said, and its down actions not at all
        for (uint32_t i = pending_from; i < g_pending_n; ++i) {
            Pending e = g_pending[i];
            e.r.status = KILN_GAME_RESULT_REFUSED;
            e.r.reason = KILN_GAME_REFUSED_FAULT;
            g_refused.fetch_add(1, std::memory_order_relaxed);
            if (Slot* sl = find_locked(e.play)) deliver_locked(*sl, e.r, e.user);
            g_pending[i] = Pending{};
        }
        g_pending_n = pending_from;
        if (f.down) g_play_gap = KILN_GAME_REFUSED_FAULT;
    }
    const uint32_t sent_actions = held_actions(base, l, sent);
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (sent_actions & (1u << a)) g_down_at[a] = now_ms;
    if (guard.stick) publish_movement(own_move, guard.stick_kiln, shared_move);
    publish_game_held(o.session, sent_actions);
    g_pending_at = {o.record, o.entity, o.session, o.version};
    g_pending_live.store(g_pending_n, std::memory_order_release);
    guard.plays_down = f.down;
    if (guard.any()) g_guard = guard;
    retire_locked();
}

namespace {
// At the input message of the sample whose accepted steps wait (step == its version, the same record, player and
// session): each is ACCEPTED when the record still holds what Kiln wrote, else REFUSED CHANGED. Any other message, or a
// busy list, leaves them to the next sample (unchecked).
void check_pending(uintptr_t record, KilnEntity entity, uint32_t step, uint32_t live_session, const Game& g) {
    std::unique_lock lock(g_list_mu, std::try_to_lock);
    for (int spin = 0; !lock.owns_lock() && spin < kDispatchSpins; ++spin) {
        std::this_thread::yield();
        if (lock.try_lock()) break;
    }
    if (!lock.owns_lock() || !g_pending_n) return;
    const PendingAt at = g_pending_at;
    if (step != at.version || record != at.record || entity != at.entity || !live_session || live_session != at.session)
        return;
    uint64_t word = 0;
    const bool word_ok = g.read(&word, record + g_layout.digital, sizeof word);
    uint16_t selection = 0;
    const bool selection_ok = g_layout.actionbar && g.read(&selection, record + g_layout.actionbar, sizeof selection);
    uint16_t ammo = 0;
    const bool ammo_ok = g_layout.ammo && g.read(&ammo, record + g_layout.ammo, sizeof ammo);
    if (!word_ok) g_faults.fetch_add(1, std::memory_order_relaxed);
    const uint32_t total = g_pending_n;
    for (uint32_t i = 0; i < total; ++i) {
        Pending e = g_pending[i];
        g_pending[i] = Pending{};
        const bool read = e.select == Selects::ActionBar ? selection_ok : e.select == Selects::Ammo ? ammo_ok : word_ok;
        const bool same_word = e.select == Selects::ActionBar ? selection == e.selection
                               : e.select == Selects::Ammo    ? ammo == e.selection
                                                              : (word & e.mask) == e.expect;
        if (!read || !same_word) {
            e.r.status = KILN_GAME_RESULT_REFUSED;
            e.r.reason = read ? KILN_GAME_REFUSED_CHANGED : KILN_GAME_REFUSED_FAULT;
            g_refused.fetch_add(1, std::memory_order_relaxed);
        }
        if (Slot* sl = find_locked(e.play)) deliver_locked(*sl, e.r, e.user);
    }
    g_pending_n = 0;
    g_pending_live.store(0, std::memory_order_release);
    retire_locked();
}
}  // namespace

void message(uintptr_t record, KilnEntity entity, uint32_t step, uint32_t live_session, const Game& g) {
    if (g_pending_live.load(std::memory_order_acquire)) check_pending(record, entity, step, live_session, g);
    const Guard k = g_guard;
    if (!k.any() || step == k.version) return;  // nothing pressed, or the message of the sample itself
    g_guard = Guard{};                          // the step moved on: one check, then the record is the game's
    if (k.plays_down) g_play_gap = KILN_GAME_REFUSED_SKIPPED;  // the game skipped its writer: that step had no play
    if (!g_bound.load(std::memory_order_acquire) || record != k.record || entity != k.entity || !live_session ||
        live_session != k.session)
        return;
    if (k.synthetic) {
        uint64_t now = 0;
        if (!g.read(&now, record + g_layout.digital, sizeof now)) {
            g_faults.fetch_add(1, std::memory_order_relaxed);
        } else if (now == k.written) {  // else someone changed the word since: not Kiln's to touch
            const uint64_t cleared = now & ~k.synthetic;
            if (!g.write(record + g_layout.digital, &cleared, sizeof cleared))
                g_faults.fetch_add(1, std::memory_order_relaxed);
            else
                g_cleared.fetch_add(1, std::memory_order_relaxed);
        }
    }
    if (k.stick && g_layout.stick) {  // the game's own stick back, when the record still holds Kiln's
        float now[2] = {};
        if (g.read(now, record + g_layout.stick, sizeof now) && std::memcmp(now, k.stick_kiln, sizeof now) == 0 &&
            !g.write(record + g_layout.stick, k.stick_game, sizeof k.stick_game))
            g_faults.fetch_add(1, std::memory_order_relaxed);
    }
    // the game's own "no selection", when the record still holds Kiln's
    auto unselect = [&](uint32_t at, uint16_t wrote) {
        uint16_t now = 0;
        const uint16_t none = 0;
        if (g.read(&now, record + at, sizeof now) && now == wrote && !g.write(record + at, &none, sizeof none))
            g_faults.fetch_add(1, std::memory_order_relaxed);
    };
    if (k.select && g_layout.actionbar) unselect(g_layout.actionbar, k.selection);
    if (k.ammo && g_layout.ammo) unselect(g_layout.ammo, k.ammo_selection);
}

void client_step() {
    const uint32_t steps = g_client_steps.fetch_add(1, std::memory_order_relaxed) + 1;
    if (!g_live_count.load(std::memory_order_acquire)) return;
    std::unique_lock lock(g_list_mu, std::try_to_lock);
    if (!lock.owns_lock()) return;  // the next step looks again
    const int64_t now = now_ns();
    const uint32_t n = g_count;
    for (uint32_t i = 0; i < n; ++i)
        if (g_slots[i].kind == Kind::Play && !g_slots[i].dead)
            end_waiting_locked(g_slots[i], now, steps);
    retire_locked();
}

void session_ended(uint32_t session) {
    uint32_t ended = g_ended.load(std::memory_order_acquire);
    while (session > ended && !g_ended.compare_exchange_weak(ended, session, std::memory_order_acq_rel)) {
    }
    g_guard = Guard{};
    g_play_gap = 0;
    g_let_go[0] = g_let_go[1] = 0;
    g_prev_session = 0;
    g_prev_entity = 0;
    g_prev_held = 0;
    std::memset(g_down_at, 0, sizeof g_down_at);
    g_item_id = 0;
    g_item = ItemFacts{};
    g_bar_asked.store(false, std::memory_order_release);
    g_swap_latched.store(false, std::memory_order_release);
    g_swap_was_down.store(false, std::memory_order_release);
    g_gate.store(KILN_GAME_INPUT_GATE_NOT_PLAYING, std::memory_order_release);
    {
        std::lock_guard lock(g_list_mu);
        reset_repeats_locked();
        g_repeats_reset = true;
        flush_pending_locked(0);
        for (uint32_t i = 0; i < g_count; ++i)
            if (g_slots[i].kind == Kind::Play && !g_slots[i].dead)
                end_steps_locked(g_slots[i], KILN_GAME_REFUSED_WORLD_ENDED, KILN_GAME_INPUT_GATE_NOT_PLAYING, 0);
        retire_locked();
    }
    clear_store();
}

KilnResult last(const Env& env, KilnGameInputSample* out, uint32_t* out_reason) {
    if (!out || out->size < sizeof(KilnGameInputSample)) return KILN_ERR_INVALID_ARGUMENT;
    if (!env.client_side || !env.hooks) return KILN_ERR_UNAVAILABLE;
    KilnGameInputSample s{};
    s.size = sizeof s;
    uint32_t reason = KILN_GAME_INPUT_REASON_NO_SAMPLE;
    if (!g_bound.load(std::memory_order_acquire)) {
        const Ready ready = install_once();
        if (ready == Ready::Off) return KILN_ERR_UNAVAILABLE;
        if (ready == Ready::Pending) {
            *out = s;
            if (out_reason) *out_reason = reason;
            return KILN_OK;
        }
    }
    KilnGameInputSample got{};
    int64_t at = 0;
    if (load(&got, &at) && got.sequence && env.live_session && got.client_session == env.live_session &&
        env.live_session > g_ended.load(std::memory_order_acquire)) {
        const int64_t age = now_ns() - at;
        s = got;
        s.size = sizeof s;
        s.press = s.release = 0;
        s.age_ns = age > 0 ? static_cast<uint64_t>(age) : 0;
        reason = s.age_ns > KILN_GAME_INPUT_FRESH_NS ? KILN_GAME_INPUT_REASON_STALE : KILN_GAME_INPUT_REASON_NONE;
    }
    *out = s;
    if (out_reason) *out_reason = reason;
    return KILN_OK;
}

KilnResult held_in_game(const Env& env, uint32_t* out_held) {
    if (!out_held) return KILN_ERR_INVALID_ARGUMENT;
    *out_held = 0;
    if (!env.client_side || !env.hooks) return KILN_ERR_UNAVAILABLE;
    if (!g_bound.load(std::memory_order_acquire) && install_once() == Ready::Off) return KILN_ERR_UNAVAILABLE;
    const int64_t at = g_game_ns.load(std::memory_order_acquire);
    const uint64_t word = g_game_word.load(std::memory_order_acquire);
    const uint32_t session = static_cast<uint32_t>(word >> 32);
    if (session && env.live_session && session == env.live_session && env.live_session > g_ended.load(std::memory_order_acquire) &&
        now_ns() - at <= static_cast<int64_t>(KILN_GAME_INPUT_FRESH_NS))
        *out_held = static_cast<uint32_t>(word);
    return KILN_OK;
}

void publish_movement_share(bool on, float x, float y) {
    const float xy[2] = {x, y};
    g_share_move.store(pair(xy), std::memory_order_release);
    g_share_move_on.store(on, std::memory_order_release);
}

KilnResult movement(const Env& env, KilnGameInputMovement* out) {
    if (!out || out->size < sizeof(KilnGameInputMovement)) return KILN_ERR_INVALID_ARGUMENT;
    if (!env.client_side || !env.hooks || g_stick_why.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (!g_bound.load(std::memory_order_acquire) && install_once() == Ready::Off) return KILN_ERR_UNAVAILABLE;
    if (g_bound.load(std::memory_order_acquire) && !stick_usable(nullptr)) return KILN_ERR_UNAVAILABLE;
    g_move_wanted.store(true, std::memory_order_release);
    KilnGameInputMovement m{};
    m.size = sizeof m;
    const int64_t at = g_game_ns.load(std::memory_order_acquire);
    const uint32_t session = static_cast<uint32_t>(g_game_word.load(std::memory_order_acquire) >> 32);
    if (session && session == env.live_session && env.live_session > g_ended.load(std::memory_order_acquire) &&
        now_ns() - at <= static_cast<int64_t>(KILN_GAME_INPUT_FRESH_NS)) {
        const uint64_t player = g_move_player.load(std::memory_order_acquire), game = g_move_game.load(std::memory_order_acquire);
        std::memcpy(&m.player_x, &player, sizeof player);
        std::memcpy(&m.game_x, &game, sizeof game);
        m.flags = g_move_shared.load(std::memory_order_acquire) ? uint32_t{KILN_GAME_MOVEMENT_SHARED} : 0u;
    }
    *out = m;
    return KILN_OK;
}

KilnResult tap_or_hold(const Env& env, KilnOwner owner, const KilnGameInputTapHold* cfg, KilnGameInputCondFn cond,
                       KilnGameInputTapHoldFn decided, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!cfg || !out || cfg->size < sizeof(KilnGameInputTapHold)) return KILN_ERR_INVALID_ARGUMENT;
    KilnGameInputTapHold c = *cfg;
    if (!c.source || ((c.source | c.tap | c.hold) & ~kKnownActions) || c.hold_ms > kMaxTapMs || c.tap_gap_ms > kMaxTapMs ||
        (!c.tap && !c.hold && !decided))
        return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)  // an action without bits would swallow the input
        if (((c.source | c.tap | c.hold) & (1u << a)) && !g_layout.down[a]) return KILN_ERR_UNAVAILABLE;
    if (!c.hold_ms) c.hold_ms = kDefaultHoldMs;
    Slot s;
    s.owner = owner;
    s.kind = Kind::TapHold;
    s.cond = cond;
    s.decided = decided;
    s.user = user;
    s.tap = c;
    return add(s, out);
}

KilnResult subscribe(const Env& env, KilnOwner owner, KilnGameInputFn fn, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    Slot s;
    s.owner = owner;
    s.kind = Kind::Handler;
    s.fn = fn;
    s.user = user;
    return add(s, out);
}

KilnResult subscribe2(const Env& env, KilnOwner owner, uint32_t flags, KilnGameInputFn fn, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!fn || !out || (flags & ~kKnownSubFlags)) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    Slot s;
    s.owner = owner;
    s.kind = Kind::Handler;
    s.fn = fn;
    s.user = user;
    s.flags = flags;
    return add(s, out);
}

KilnResult play(const Env& env, KilnOwner owner, uint32_t flags, KilnGameInputDoneFn done, KilnHandle* out) {
    if (out) *out = 0;
    if (!done || !out || (flags & ~kKnownSubFlags)) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    Slot s;
    s.owner = owner;
    s.kind = Kind::Play;
    s.flags = flags;
    s.play.done = done;
    return add(s, out);
}

namespace {
bool unit(float v) { return v >= -1.0f && v <= 1.0f; }  // false for NaN too

// play_step's argument rules (kiln_client_game_input.h, KilnGameInputStep).
bool step_valid(const KilnGameInputStep& st) {
    if (st.flags & ~kKnownStepFlags) return false;
    const bool stick = (st.flags & KILN_GAME_STEP_STICK) != 0;
    if (stick ? !unit(st.stick_x) || !unit(st.stick_y) : st.stick_x != 0.0f || st.stick_y != 0.0f) return false;
    switch (st.kind) {
        case KILN_GAME_STEP_PRESS:
        case KILN_GAME_STEP_HOLD:
        case KILN_GAME_STEP_RELEASE:
            if (st.action >= KILN_GAME_ACTION_COUNT || st.slot || (st.flags & KILN_GAME_STEP_RELATIVE)) return false;
            if (st.kind == KILN_GAME_STEP_PRESS) return st.samples <= KILN_GAME_PLAY_MAX_SAMPLES;
            return !st.samples && (st.kind == KILN_GAME_STEP_HOLD || !stick);
        case KILN_GAME_STEP_SELECT:
        case KILN_GAME_STEP_SELECT_AMMO:
            if (st.action || st.samples || stick) return false;
            return (st.flags & KILN_GAME_STEP_RELATIVE) ? st.slot >= -128 && st.slot <= 127 && st.slot != 0
                                                        : st.slot >= 0 && st.slot <= 127;
        default:
            return false;
    }
}

// The player of the last sample of `session`, 0 while it has none.
KilnEntity sampled_player(uint32_t session) {
    KilnGameInputSample got{};
    int64_t at = 0;
    return load(&got, &at) && got.sequence && got.client_session == session ? got.player : 0;
}

KilnResult queue_locked(KilnHandle handle, const KilnGameInputStep& st, void* user, uint32_t session, KilnGameInputResult* r) {
    Slot* sl = find_locked(handle);
    if (!sl || sl->kind != Kind::Play || sl->dead) return KILN_ERR_NOT_FOUND;
    Play& p = sl->play;
    if (p.count >= KILN_GAME_PLAY_MAX_STEPS) return KILN_ERR_BUFFER_TOO_SMALL;
    PlayStep& ps = p.steps[p.count++];
    ps = PlayStep{};
    ps.step = st;
    ps.step.size = sizeof ps.step;
    ps.user = user;
    ps.id = ++p.next_id;
    ps.session = session;
    ps.player = sampled_player(session);
    if (!ps.player) {
        ps.at = now_ns();
        ps.client_steps = g_client_steps.load(std::memory_order_relaxed);
    }
    r->status = KILN_GAME_RESULT_QUEUED;
    return KILN_OK;
}
}  // namespace

KilnResult play_step(const Env& env, KilnHandle handle, const KilnGameInputStep* step, void* user,
                     KilnGameInputResult* out_now) {
    if (!step || !out_now || step->size < sizeof(KilnGameInputStep) || out_now->size < sizeof(KilnGameInputResult))
        return KILN_ERR_INVALID_ARGUMENT;
    KilnGameInputStep st{};
    std::memcpy(&st, step, sizeof st);
    if (!step_valid(st)) return KILN_ERR_INVALID_ARGUMENT;
    if (!env.client_side || !env.hooks || !g_bound.load(std::memory_order_acquire)) {
        // no play is bound without the hooks: the handle cannot be one
        return !env.client_side || !env.hooks ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    }
    KilnGameInputResult r{};
    r.size = sizeof r;
    r.gate = gate();
    // refused at once: not on this build, or no live client world to play in (done is not called for these)
    uint32_t reason = KILN_GAME_REFUSED_NONE;
    const Selects which = selects(st.kind);
    if (which == Selects::ActionBar ? !actionbar_usable(nullptr)
        : which == Selects::Ammo    ? !g_layout.ammo
                                    : !g_layout.down[st.action])
        reason = KILN_GAME_REFUSED_UNSUPPORTED;
    else if ((st.flags & KILN_GAME_STEP_STICK) && !stick_usable(nullptr))
        reason = KILN_GAME_REFUSED_UNSUPPORTED;
    KilnResult rc = KILN_OK;
    {
        std::unique_lock<std::mutex> lock;
        if (!t_dispatching) lock = std::unique_lock(g_list_mu);  // from inside a callback the list is this thread's
        Slot* sl = find_locked(handle);
        if (!sl || sl->kind != Kind::Play || sl->dead) return KILN_ERR_NOT_FOUND;
        // no live session (0), or one that ended; asked under the list: session_ended marks the session, then ends its steps
        if (!reason && env.live_session <= g_ended.load(std::memory_order_acquire))
            reason = KILN_GAME_REFUSED_NO_PLAYER;
        if (!reason) rc = queue_locked(handle, st, user, env.live_session, &r);
    }
    if (rc != KILN_OK) return rc;
    if (reason) {
        r.status = KILN_GAME_RESULT_REFUSED;
        r.reason = reason;
        g_refused.fetch_add(1, std::memory_order_relaxed);
    }
    std::memcpy(out_now, &r, sizeof r);
    return KILN_OK;
}

KilnResult play_held(const Env& env, KilnHandle handle, uint32_t* out_down) {
    if (!out_down) return KILN_ERR_INVALID_ARGUMENT;
    *out_down = 0;
    if (!env.client_side || !env.hooks) return KILN_ERR_UNAVAILABLE;
    if (!g_bound.load(std::memory_order_acquire)) return KILN_ERR_NOT_FOUND;  // no play is bound without the hooks
    std::unique_lock<std::mutex> lock;
    if (!t_dispatching) lock = std::unique_lock(g_list_mu);  // from inside a callback the list is this thread's
    const Slot* sl = find_locked(handle);
    if (!sl || sl->kind != Kind::Play || sl->dead) return KILN_ERR_NOT_FOUND;
    uint32_t down = 0;
    for (uint32_t a = 0; a < KILN_GAME_ACTION_COUNT; ++a)
        if (sl->play.chans[a].down) down |= 1u << a;
    *out_down = down;
    return KILN_OK;
}

KilnResult repeat(const Env& env, KilnOwner owner, uint32_t action, uint32_t interval_ms, KilnGameInputCondFn cond,
                  void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!out || action >= KILN_GAME_ACTION_COUNT) return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    Slot s;
    s.owner = owner;
    s.kind = Kind::Repeat;
    s.cond = cond;
    s.user = user;
    s.action = action;
    s.interval_ms = interval_ms < KILN_GAME_INPUT_MIN_REPEAT_MS ? KILN_GAME_INPUT_MIN_REPEAT_MS : interval_ms;
    return add(s, out);
}

KilnResult hold(const Env& env, KilnOwner owner, const KilnGameInputHold* hold, KilnHandle* out) {
    if (out) *out = 0;
    if (!hold || !out || hold->size < sizeof(KilnGameInputHold)) return KILN_ERR_INVALID_ARGUMENT;
    const KilnGameInputHold h = *hold;
    if ((h.flags & ~kKnownHolds) || (h.release & ~kKnownActions) || h.reserved || (!h.flags && !h.release))
        return KILN_ERR_INVALID_ARGUMENT;
    if (const KilnResult rc = precheck(env, owner); rc != KILN_OK) return rc;
    const bool actionbar = (h.flags & KILN_GAME_HOLD_ACTIONBAR) != 0;
    // a build without the action-bar part refuses before anything is hooked; the first use's check may refuse after
    if (actionbar && g_actionbar_why.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (const KilnResult rc = admit(env, owner); rc != KILN_OK) return rc;
    if (actionbar && !actionbar_usable(nullptr)) return KILN_ERR_UNAVAILABLE;
    if (actionbar) install_swap();  // the page swap too; without it the hold still holds the selection
    Slot s;
    s.owner = owner;
    s.kind = Kind::Hold;
    s.holds = h.flags;
    s.releases = h.release;
    return add(s, out);
}

KilnResult unsubscribe(KilnHandle handle) {
    if (!handle) return KILN_ERR_NOT_FOUND;
    if (t_dispatching) {  // from inside a callback: the list is this thread's; mark it, the dispatch drops it
        for (uint32_t i = 0; i < g_count; ++i)
            if (g_slots[i].handle == handle && !g_slots[i].dead) {
                g_slots[i].dead = true;
                return KILN_OK;
            }
        return KILN_ERR_NOT_FOUND;
    }
    std::lock_guard lock(g_list_mu);  // waits for a dispatch in flight
    for (uint32_t i = 0; i < g_count; ++i)
        if (g_slots[i].handle == handle && !g_slots[i].dead) {
            g_slots[i].dead = true;
            retire_locked();  // a play's unfinished steps: REFUSED ENDED, before this returns
            return KILN_OK;
        }
    return KILN_ERR_NOT_FOUND;
}

void owner_gone(KilnOwner owner) {
    if (!owner) return;
    // a revoked owner's plays end without calls: its code may be going away
    if (t_dispatching) {
        for (uint32_t i = 0; i < g_count; ++i)
            if (g_slots[i].owner == owner) g_slots[i].dead = g_slots[i].silent = true;
        return;
    }
    std::lock_guard lock(g_list_mu);
    for (uint32_t i = 0; i < g_count; ++i)
        if (g_slots[i].owner == owner) g_slots[i].dead = g_slots[i].silent = true;
    retire_locked();
}

void set_done_guard(DoneGuard guard) { g_done_guard.store(guard, std::memory_order_release); }

void set_installer(Installer install) {
    std::lock_guard lock(g_install_mu);
    g_installer.store(install, std::memory_order_release);
    g_install_failed.store(false, std::memory_order_release);
    changed();
}

void unbound_reason(const char* why) {
    g_why.store(why ? why : kUnbound, std::memory_order_release);
    g_install_failed.store(false, std::memory_order_release);
    changed();
}

bool usable(const char** why, bool* installed) {
    const bool bound = g_bound.load(std::memory_order_acquire);
    if (installed) *installed = bound;
    if (bound || g_installer.load(std::memory_order_acquire)) return true;
    if (why) *why = g_why.load(std::memory_order_acquire);
    return false;
}

uint32_t actionbar_layout(int64_t selection, int64_t value, uint64_t reflected, uint32_t size, uint32_t record,
                          const char** why) {
    const char* bad = nullptr;
    if (selection <= 0 || selection > 0xffff)
        bad = "sigdb client.actionbar_input's action-bar selection offset is missing or outside its type";
    else if (value != selection + 1)
        bad = "sigdb client.actionbar_input's two captures disagree: the selection's value byte is not the byte after it";
    else if (!reflected)
        bad = "this build's reflection has no keen::ecs::ClientPlayerInput.clientOnlyPlayerInput.actionbarSelection";
    else if (reflected != static_cast<uint64_t>(selection))
        bad = "sigdb client.actionbar_input's capture is not this build's reflected clientOnlyPlayerInput.actionbarSelection";
    else if (size != 2)
        bad = "this build's keen::ecs::SelectionInput (actionbarSelection) is not 2 bytes";
    else if (!record || static_cast<uint64_t>(selection) + 2 > record)
        bad = "the action-bar selection lies outside this build's keen::ecs::ClientPlayerInput";
    if (bad) {
        if (why) *why = bad;
        return 0;
    }
    return static_cast<uint32_t>(selection);
}

bool actionbar_usable(const char** why) {
    bool installed = false;
    if (!usable(why, &installed)) return false;
    const char* r = g_actionbar_why.load(std::memory_order_acquire);
    if (!r && installed && !g_layout.actionbar) r = kActionbarUnchecked;  // bound without it, and nobody said why
    if (r && why) *why = r;
    return !r;
}

void actionbar_unbound(const char* why) {
    g_actionbar_why.store(why, std::memory_order_release);
    changed();
}

void actionbar_refused(const char* why) {
    g_actionbar_why.store(why ? why : kActionbarUnchecked, std::memory_order_release);
    changed();
}

bool swap_layout(int64_t mapper, int64_t first, int64_t stride, int64_t pad, int64_t down, int64_t action, int64_t count,
                 SwapLayout* out, const char** why) {
    const char* bad = nullptr;
    if (mapper < 0 || mapper > 0xffff || first < 0 || first > 0xffff)
        bad = "sigdb client.actionbar_page's input mapper offsets are outside their objects";
    else if (stride <= 0 || stride > 0x1000 || pad <= 0 || pad >= stride)
        bad = "sigdb client.actionbar_page's action record is not two blocks in one stride";
    else if (down < 0 || down >= pad || pad + down >= stride)
        bad = "sigdb client.actionbar_page's down byte lies outside its block";
    else if (count <= 0 || count > 0x100 || action < 0 || action >= count)
        bad = "sigdb client.actionbar_page's swap action is not one of the mapper's actions";
    if (bad) {
        if (why) *why = bad;
        return false;
    }
    *out = {static_cast<uint32_t>(mapper), static_cast<uint32_t>(first), static_cast<uint32_t>(stride),
            static_cast<uint32_t>(pad),    static_cast<uint32_t>(down),  static_cast<uint32_t>(action)};
    return true;
}

void set_swap_layout(const SwapLayout& l) { g_swap_layout = l; }

bool swap_query(uintptr_t context, bool fired, const Game& g) {
    const bool held = g_bar_asked.load(std::memory_order_acquire);
    if (!held && !g_swap_latched.load(std::memory_order_acquire)) return fired;  // nothing of Kiln's: not even a read
    bool down = false;
    const SwapLayout& l = g_swap_layout;
    uintptr_t mapper = 0;
    if (context && g.read(&mapper, context + l.mapper, sizeof mapper) && mapper) {
        const uintptr_t record = mapper + l.first + static_cast<uintptr_t>(l.stride) * l.action;
        uint8_t keys = 0, pad = 0;
        if (g.read(&keys, record + l.down, 1) && g.read(&pad, record + l.pad + l.down, 1)) down = keys || pad;
        else g_faults.fetch_add(1, std::memory_order_relaxed);
    } else {
        g_faults.fetch_add(1, std::memory_order_relaxed);
    }
    const bool fresh = !g_swap_was_down.exchange(down) && down;  // a new press since the last question
    if (held) {
        if (down || fired) g_swap_latched.store(true, std::memory_order_release);
        return false;
    }
    // the hold is over: a press that began after it is the player's own; the hold's own press is over once it is up and
    // its action has stopped firing (a release rule fires for 250 ms after the release)
    if (fresh || (!down && !fired)) {
        g_swap_latched.store(false, std::memory_order_release);
        return fired;
    }
    return false;
}

void set_swap_installer(SwapInstaller install) {
    std::lock_guard lock(g_swap_mu);
    g_swap_installer.store(install, std::memory_order_release);
}

void swap_unbound(const char* why) {
    g_swap_why.store(why, std::memory_order_release);
    changed();
}

bool swap_usable(const char** why, bool* hooked) {
    const bool in = g_swap_hooked.load(std::memory_order_acquire);
    if (hooked) *hooked = in;
    const char* r = g_swap_why.load(std::memory_order_acquire);
    if (!r && !actionbar_usable(&r)) {  // without the hold there is nothing to answer for
        if (why) *why = r;
        return false;
    }
    if (r && why) *why = r;
    return !r;
}

uint32_t stick_layout(int64_t x, int64_t y, uint64_t reflected, uint32_t size, uint32_t record, const char** why) {
    const char* bad = nullptr;
    if (x <= 0 || x > 0xffff)
        bad = "sigdb client.movement_input's movement stick offset is missing or outside its type";
    else if (y != x + 4)
        bad = "sigdb client.movement_input's two stores disagree: the stick's y is not the float after its x";
    else if (!reflected)
        bad = "this build's reflection has no keen::ecs::ClientPlayerInput.data.movementStick";
    else if (reflected != static_cast<uint64_t>(x))
        bad = "sigdb client.movement_input's capture is not this build's reflected data.movementStick";
    else if (size != 8)
        bad = "this build's keen::float2 (movementStick) is not 8 bytes";
    else if (!record || static_cast<uint64_t>(x) + 8 > record)
        bad = "the movement stick lies outside this build's keen::ecs::ClientPlayerInput";
    if (bad) {
        if (why) *why = bad;
        return 0;
    }
    return static_cast<uint32_t>(x);
}

bool stick_usable(const char** why) {
    bool installed = false;
    if (!usable(why, &installed)) return false;
    const char* r = g_stick_why.load(std::memory_order_acquire);
    if (!r && installed && !g_layout.stick) r = kStickUnchecked;  // bound without it, and nobody said why
    if (r && why) *why = r;
    return !r;
}

void stick_unbound(const char* why) {
    g_stick_why.store(why, std::memory_order_release);
    changed();
}

void stick_refused(const char* why) {
    g_stick_why.store(why ? why : kStickUnchecked, std::memory_order_release);
    changed();
}

bool install_failed() { return g_install_failed.load(std::memory_order_acquire); }
uint64_t generation() { return g_generation.load(std::memory_order_acquire); }

Stats stats() {
    return {g_samples.load(std::memory_order_relaxed),  g_writes.load(std::memory_order_relaxed),
            g_cleared.load(std::memory_order_relaxed),  g_skipped.load(std::memory_order_relaxed),
            g_faults.load(std::memory_order_relaxed),   g_sub_faults.load(std::memory_order_relaxed),
            g_installs.load(std::memory_order_relaxed), g_actionbar.load(std::memory_order_relaxed),
            g_plays.load(std::memory_order_relaxed),    g_refused.load(std::memory_order_relaxed)};
}

void set_clock_for_tests(int64_t (*ns)()) { g_clock.store(ns ? ns : &steady_ns, std::memory_order_relaxed); }

void reset_for_tests() {
    std::lock_guard install(g_install_mu);
    std::lock_guard lock(g_list_mu);
    for (auto& s : g_slots) s = Slot{};
    g_count = 0;
    g_next_handle = 0;
    g_live_count.store(0, std::memory_order_release);
    g_guard = Guard{};
    g_play_gap = 0;
    g_let_go[0] = g_let_go[1] = 0;
    for (auto& e : g_pending) e = Pending{};
    g_pending_n = 0;
    g_pending_live.store(0, std::memory_order_release);
    g_pending_at = PendingAt{};
    g_client_steps = 0;
    g_done_guard.store(nullptr, std::memory_order_release);
    g_prev_session = 0;
    g_prev_entity = 0;
    g_prev_held = 0;
    g_repeats_reset = true;
    std::memset(g_down_at, 0, sizeof g_down_at);
    g_sequence = 0;
    g_item_id = 0;
    g_item = ItemFacts{};
    g_ended.store(0, std::memory_order_release);
    g_gate.store(KILN_GAME_INPUT_GATE_UNKNOWN, std::memory_order_release);
    g_bound.store(false, std::memory_order_release);
    g_layout = Layout{};
    g_installer.store(nullptr, std::memory_order_release);
    g_install_failed.store(false, std::memory_order_release);
    g_last_attempt_ns = 0;
    g_why.store(kUnbound, std::memory_order_release);
    g_actionbar_why.store(kActionbarUnbound, std::memory_order_release);
    g_bar_asked.store(false, std::memory_order_release);
    g_swap_latched.store(false, std::memory_order_release);
    g_swap_was_down.store(false, std::memory_order_release);
    g_swap_why.store(kSwapUnbound, std::memory_order_release);
    g_swap_installer.store(nullptr, std::memory_order_release);
    g_swap_hooked.store(false, std::memory_order_release);
    g_swap_layout = SwapLayout{};
    g_swap_attempts = 0;
    g_swap_last_ns = 0;
    g_stick_why.store(kStickUnbound, std::memory_order_release);
    g_move_wanted.store(false, std::memory_order_release);
    g_samples = g_writes = g_cleared = g_skipped = g_faults = g_sub_faults = g_installs = g_actionbar = g_plays = g_refused = 0;
    changed();
    clear_store();
}

uint32_t subscriptions_for_tests() { return g_live_count.load(std::memory_order_acquire); }

}  // namespace kiln::game_input
