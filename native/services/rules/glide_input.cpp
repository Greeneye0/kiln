// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.glideTurn: the glider's turning and its dive)
// gate: raw-function rules/GlideTurnStep and rules/GlideDiveArm are places inside two of the game's programs: two mid hooks
// kiln.rules' GlideTurnRule.Factor, .FactorWhileBack and .DiveOnHeldForward (features rules.glide_turn, rules.glide_dive;
// docs/re/rules.md 7.7; docs/kiln/services/rules.md "Gliding"). Greeneye0's Air Time does both in its own way (MIT,
// Copyright (c) 2026 Greeneye0); the places here are Kiln's.
//
// Turning: actor_rotation works out the glider's yaw step from the stick and the item's yawAngleSpeed and holds it to
// that rate times dt. At rules/GlideTurnStep the held step is complete, in xmm7 (radians); for a player with the rule it
// is multiplied (by FactorWhileBack while Back is held on PlayerInput's replicated movement stick in stick mode 0, else
// by Factor). Works with or without KILN_RULES_GLIDE_STEER. The glider item, which every player shares, is not read or
// written.
//
// Diving: player_control_locomotion ignores a forward stick that was held when the glider opened: until the stick has
// been let go once (a byte of DynamicLocomotion is still 0) it caps the forward axis at 0. At rules/GlideDiveArm, right
// after the program asks whether the actor is gliding (al), the byte is set for a player with the rule, as if the stick
// had been let go. Works with or without KILN_RULES_GLIDE_STEER. The program clears it again when the glide ends, as
// always.
//
// Both places are inside programs that call one of their functions by name there (a mod's wrap_call): the hooks stand
// after the call, so they see what the wrappers answered, and a wrapper needs none of the caller's registers for them.
//
// Rules are keyed on the entity as the glider's are (rules.cpp glide_rules): the server world's per-entity rules, else
// the local player's for the local player. Each hook is in only while some rule set asks for it (tick()); without one the
// game's code is untouched. Every body runs under a structured-exception guard: a fault counts, and the game's own
// behaviour stands.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>

#include "creative.h"
#include "game_functions/world.g.h"
#include "glide_steer_math.h"
#include "kiln_hook.hpp"

namespace kiln_rules_glide_input {
namespace {

namespace gf = kiln::gate::functions;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

void logf(int level, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    if (n > 0) kiln_rules_bridge::log(level, b);
}

bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) { return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK; }
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

enum Site { kTurn, kDive, kSites };
const char* const kSiteName[kSites] = {"rules/GlideTurnStep", "rules/GlideDiveArm"};
const char* const kFeature[kSites] = {"rules.glide_turn", "rules.glide_dive"};
const char* const kRuleName[kSites] = {"Factor", "DiveOnHeldForward"};
constexpr uint32_t kBit[kSites] = {KILN_RULES_HOOK2_GLIDE_TURN, KILN_RULES_HOOK2_GLIDE_DIVE};

uintptr_t g_site[kSites]{};
kiln::MidHook2 g_hook[kSites];
std::atomic<bool> g_ready[kSites]{}, g_placed[kSites]{}, g_failed[kSites]{};
std::atomic<bool> g_world{false};

struct Offsets {
    int64_t ctx = 0;           // actor_rotation: rbp + this holds the ProgramContext
    int64_t player_input = 0;  // actor_rotation: rbp + (int8)this holds PlayerInput* (null: not a player)
    int64_t stick = 0;         // PlayerInput: fromClient.movementStick (float2, x at +0, y forward at +4: W +1, S -1)
    int64_t stick_mode = 0;    // PlayerInput: fromClient.movementStickInputMode (u8; 0 = YawSpeedPitchSpeed)
    int64_t motion = 0;        // player_control_locomotion: rbp + (int8)this holds DynamicLocomotion*
    int64_t ready = 0;         // DynamicLocomotion: 1 once forward may dive in this glide
} O;

struct Stats {
    std::atomic<uint64_t> turns{0}, dives{0}, faults{0};
} S;
std::atomic<bool> g_told[kSites]{};

bool rules_for(void* ctx, KilnRulesPlayer* rules) {
    return ctx && kiln_rules_bridge::program_rules(ctx, rules);
}

// actor_rotation, the held yaw step in xmm7: rbp = the frame
void turn_body(KilnRegisters& r) {
    if (!kiln_rules_bridge::any_glide_turn()) return;
    const auto* pi = *reinterpret_cast<const uint8_t* const*>(r.rbp + static_cast<int8_t>(O.player_input));
    if (!pi) return;  // players only
    KilnRulesPlayer rules;
    if (!rules_for(*reinterpret_cast<void* const*>(r.rbp + O.ctx), &rules)) return;
    const bool plain = (rules.glide_options & KILN_RULES_GLIDE_TURN_SET) != 0;
    const bool back_changes_turn = (rules.glide_options & KILN_RULES_GLIDE_TURN_BACK_SET) != 0 &&
                                   rules.glide_turn_back != (plain ? rules.glide_turn : 1.0f);
    float stick_y = 0.0f;
    uint8_t mode = 0;
    if (back_changes_turn) {
        mode = pi[O.stick_mode];
        std::memcpy(&stick_y, pi + O.stick + sizeof(float), sizeof stick_y);
    }
    float factor = 1.0f;
    if (!kiln_glide::glide_turn_factor(plain, rules.glide_turn, back_changes_turn, rules.glide_turn_back, stick_y, mode, &factor))
        return;
    float step = 0.0f;
    std::memcpy(&step, r.xmm7.bytes, sizeof step);
    const float turned = step * factor;
    if (!std::isfinite(turned) || turned == step) return;
    std::memcpy(r.xmm7.bytes, &turned, sizeof turned);
    S.turns.fetch_add(1, std::memory_order_relaxed);
    if (!g_told[kTurn].exchange(true))
        logf(KILN_LOG_INFO, "glider turning: first step changed by a rule (x%.3g)", factor);
}

// player_control_locomotion, after "is this actor gliding": al = the answer, r13 = the ProgramContext, rbp = the frame
void dive_body(KilnRegisters& r) {
    if (!kiln_rules_bridge::any_glide_dive() || !(r.rax & 0xFF)) return;
    KilnRulesPlayer rules;
    if (!rules_for(reinterpret_cast<void*>(r.r13), &rules) || !(rules.glide_options & KILN_RULES_GLIDE_DIVE_ON_HELD)) return;
    auto* motion = *reinterpret_cast<uint8_t* const*>(r.rbp + static_cast<int8_t>(O.motion));
    if (!motion || motion[O.ready]) return;
    motion[O.ready] = 1;
    S.dives.fetch_add(1, std::memory_order_relaxed);
    if (!g_told[kDive].exchange(true))
        logf(KILN_LOG_INFO, "glider diving: first glide in which a rule lets a held forward stick dive");
}

template <void (*Body)(KilnRegisters&)>
void guarded(KilnRegisters& r) {
    __try {
        Body(r);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}
void (*const kBody[kSites])(KilnRegisters&) = {&guarded<turn_body>, &guarded<dive_body>};

bool wanted(int site) {
    return g_world.load(std::memory_order_relaxed) &&
           (site == kTurn ? kiln_rules_bridge::any_glide_turn() : kiln_rules_bridge::any_glide_dive());
}

// The frame slot taken for the ProgramContext is one only if the program passes it to CurrentEntityId
bool is_context(const char* call_target) {
    uintptr_t called = 0;
    const uintptr_t current = gf::world::currentEntityId::address();
    return current && sym(call_target, &called) && called == current;
}

}  // namespace

uint64_t turns() { return S.turns.load(std::memory_order_relaxed); }
uint64_t dives() { return S.dives.load(std::memory_order_relaxed); }
uint64_t faults() { return S.faults.load(std::memory_order_relaxed); }
bool turn_placed() { return g_placed[kTurn].load(std::memory_order_relaxed); }
bool dive_placed() { return g_placed[kDive].load(std::memory_order_relaxed); }

uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off) {
    g_api = api;
    g_owner = owner;
    if (!gf::bound() && api) gf::bind_from(api);
    for (int i = 0; i < kSites; ++i) {
        g_hook[i].revoke();
        g_ready[i].store(false);
        g_placed[i].store(false);
        g_failed[i].store(false);
    }
    bool ok[kSites];
    ok[kTurn] = feat(kFeature[kTurn]) && sym(kSiteName[kTurn], &g_site[kTurn]) && is_context("rules/GlideSteerEntityId") &&
                cst("rules/rot.ctx", &O.ctx) && cst("rules/rot.player_input", &O.player_input) &&
                cst("rules/input.stick", &O.stick) && cst("rules/input.stick_mode", &O.stick_mode) &&
                O.stick >= 0 && O.stick < 0x1000 && O.stick_mode >= 0 && O.stick_mode < 0x1000;
    ok[kDive] = feat(kFeature[kDive]) && sym(kSiteName[kDive], &g_site[kDive]) && is_context("rules/GlideDiveEntityId") &&
                cst("rules/glide_dive.motion", &O.motion) && cst("rules/motion.glide_dive_ready", &O.ready) && O.ready >= 0 &&
                O.ready < 0x1000;
    uint32_t bits = 0;
    for (int i = 0; i < kSites; ++i) {
        if (ok[i]) {
            g_ready[i].store(true);
            bits |= kBit[i];
        } else {
            off += std::string(off.empty() ? "" : ", ") + "GlideTurn's " + kRuleName[i] + " (" + kFeature[i] + ")";
        }
    }
    if (bits)
        logf(KILN_LOG_INFO, "glider turning and diving: places found; each is hooked while a rule set asks for it (until then "
             "the game's code is untouched)");
    return bits;
}

void world_started() { g_world.store(true, std::memory_order_relaxed); }

uint32_t lost() {
    uint32_t bits = 0;
    for (int i = 0; i < kSites; ++i)
        if (g_failed[i].load(std::memory_order_relaxed)) bits |= kBit[i];
    return bits;
}

int tick() {
    int changed = 0;
    for (int i = 0; i < kSites; ++i) {
        if (!g_ready[i].load(std::memory_order_relaxed)) continue;
        const bool want = wanted(i);
        if (want == g_placed[i].load(std::memory_order_relaxed)) continue;
        if (!want) {
            g_hook[i].revoke();
            g_placed[i].store(false);
            logf(KILN_LOG_INFO, "GlideTurn's %s: no rule set asks for it now, its hook is out", kRuleName[i]);
            if (changed == 0) changed = 1;
            continue;
        }
        if (g_failed[i].load(std::memory_order_relaxed)) continue;
        if (!g_hook[i].install(g_api, g_owner, g_site[i], kBody[i], kSiteName[i])) {
            logf(KILN_LOG_ERROR, "GlideTurn's %s: hooking %s failed (%s); it stays off", kRuleName[i], kSiteName[i],
                 g_hook[i].error());
            g_failed[i].store(true);
            changed = -1;
            continue;
        }
        g_placed[i].store(true);
        logf(KILN_LOG_INFO, "GlideTurn's %s: %s hooked (a rule set asks for it)", kRuleName[i], kSiteName[i]);
        if (changed == 0) changed = 1;
    }
    return changed;
}

}  // namespace kiln_rules_glide_input
