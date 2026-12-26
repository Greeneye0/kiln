// SPDX-License-Identifier: MIT
// gate: binder playerState (rules.glideSteer: glider steering)
// gate: raw-function validates call-target anchor rules/GlideSteerEntityId against world.currentEntityId
// kiln.rules' glider steering (feature rules.glide_steer; docs/re/rules.md 7; docs/kiln/services/rules.md "Gliding"):
// the glider's own pitch, steered per entity without touching the shared ItemInfo.
//
// The game integrates the glider's pitch in actor_rotation (server 0x80720, client 0x26e620: the same code, no
// host-only flag, so a client's prediction runs it too). One mid hook at the roll-rate load right after the pitch step
// (rules/GlideSteer) replaces xmm6, this step's bounded pitch change, with glide_steer_math.h's steer_step for an
// entity whose rules have KILN_RULES_GLIDE_STEER. xmm14 is the measured pitch, xmm2 the game's max step; the frame
// holds the ProgramContext (rbp + rot.ctx), ActorInput (rbp + (int8)rot.actor_input) and PlayerInput (rbp +
// (int8)rot.player_input, null for anything but a player).
//
// The rules are keyed on the entity exactly as the glide step's (rules.cpp glide_rules): the per-entity rules where a
// server world runs (a dedicated server, a hosting game: there the host's prediction sees the same values), else the
// local player's rules for the local player (a joined client's prediction). The world kind is not available in these
// programs (docs/re/rules.md 7, "Each-programs have another context"). The body runs under a structured-exception
// guard: a fault counts, and the game's step stands; only a finite step is written.
#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <string>

#include "creative.h"
#include "game_functions/rules.g.h"
#include "game_functions/world.g.h"
#include "glide_steer_math.h"
#include "services/kiln_client.h"

namespace kiln_rules_steer {
namespace {

namespace gf = kiln::gate::functions;
using SteerTap = gf::rules::actorRotation::tap_glideSteer;

const KilnApi* g_api = nullptr;
const KilnClientApi* g_client = nullptr;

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

gf::Subscription& g_sub = *new gf::Subscription();
std::atomic<bool> g_active{false};
// Placed late (dev.30.1): ShroudForge 1.8.1's runtime.patch.glider_pitch reads actor_rotation's live code and refuses
// a procedure holding another module's jump, so the mid hook goes in only once a rule set asks for GlideSteer, on the
// tick thread after the first world (as the creative hooks), never at boot (docs/kiln/shroudforge-compat.md 11).
KilnOwner g_owner_steer = 0;
uintptr_t g_site = 0;
std::atomic<bool> g_ready{false};  // install() found everything: tick() may place the hook
std::atomic<bool> g_world{false};  // the first world started
std::atomic<bool> g_tried{false};  // placed or refused once: never again

struct Layout {
    int64_t ctx = 0;           // rbp + this: the ProgramContext's home slot
    int64_t actor_input = 0;   // rbp + (int8)this: ActorInput*
    int64_t player_input = 0;  // rbp + (int8)this: PlayerInput* (null: not a player)
    int64_t move_z = 0;        // ActorInput.desiredLocalMoveInput.z (the stick's forward axis: W +1, S -1)
    int64_t stick_mode = 0;    // PlayerInput.fromClient.movementStickInputMode (u8; 0 = YawSpeedPitchSpeed)
} L;

struct Stats {
    std::atomic<uint64_t> steered{0}, faults{0};
} S;

uint32_t local_player() {
    if (!g_client || !g_client->state) return 0;
    KilnClientState st{};
    st.size = sizeof st;
    return g_client->state(&st) == KILN_OK ? st.local_player : 0;
}

// The same lookup as rules.cpp's glide_rules (the glide step, its gravity and stamina).
bool rules_for(void* ctx, KilnRulesPlayer* out) {
    uint32_t entity = 0;
    const auto res = gf::world::currentEntityId::call(g_owner_steer, ctx, &entity);
    if (!res.ok()) {
        if (res.status == KILN_GF_ERR_FAULTED) S.faults.fetch_add(1, std::memory_order_relaxed);
        return false;
    }
    if (entity == 0) return false;
    if (kiln_rules_bridge::rules_of(entity, out)) return true;
    if (!kiln_rules_bridge::local_rules(out)) return false;
    return entity == local_player();
}

std::atomic<bool> g_told{false};

// At the roll-rate load: xmm6 = the game's pitch step, xmm14 = the pitch, xmm2 = the game's max step.
void steer_body(SteerTap::ModifyEvent& ev) {
    if (!(kiln_rules_bridge::flags_seen() & KILN_RULES_GLIDE_STEER)) return;  // no rule set ever asked for it
    const auto rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    const auto* input = *reinterpret_cast<const uint8_t* const*>(rbp + static_cast<int8_t>(L.player_input));
    if (!input) return;  // players only
    void* ctx = *reinterpret_cast<void* const*>(rbp + L.ctx);
    if (!ctx) return;
    KilnRulesPlayer r;
    if (!rules_for(ctx, &r) || !(r.flags & KILN_RULES_GLIDE_STEER)) return;
    const auto* ai = *reinterpret_cast<const uint8_t* const*>(rbp + static_cast<int8_t>(L.actor_input));
    if (!ai) return;
    float z = 0.0f;
    std::memcpy(&z, ai + L.move_z, sizeof z);
    const uint8_t mode = input[L.stick_mode];
    const float game = ev.pitchStep, pitch = ev.pitch;
    const float pull_up = (r.glide_options & KILN_RULES_GLIDE_PULL_UP_SET) ? r.glide_pull_up : 1.0f;
    const float step = kiln_glide::steer_step(game, pitch, ev.maxStep, z, mode, r.glide_steer_limit, pull_up);
    if (!std::isfinite(step) || step == game) return;
    ev.pitchStep = step;
    S.steered.fetch_add(1, std::memory_order_relaxed);
    if (!g_told.exchange(true))
        logf(KILN_LOG_INFO, "glider steering: first steered step (pitch %.2f degrees nose down, stick %.2f: the game's step %.4g, "
             "Kiln's %.4g degrees; limit %.0f)", pitch / kiln_glide::kRad, z, game / kiln_glide::kRad, step / kiln_glide::kRad,
             r.glide_steer_limit);
}

void hk_steer(SteerTap::ModifyEvent& ev) {
    __try {
        steer_body(ev);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        S.faults.fetch_add(1, std::memory_order_relaxed);
    }
}

}  // namespace

bool active() { return g_active.load(std::memory_order_relaxed); }
// The glide wrap's steering form: the rule, this hook, and the input mode steer_body steers (read from the player's
// PlayerInput as steer_body reads it; the wrap's slot holds the same component).
bool steers(const KilnRulesPlayer& r, const uint8_t* player_input) {
    return (r.flags & KILN_RULES_GLIDE_STEER) && active() && player_input && kiln_glide::steers_mode(player_input[L.stick_mode]);
}
uint64_t steered() { return S.steered.load(std::memory_order_relaxed); }
uint64_t faults() { return S.faults.load(std::memory_order_relaxed); }

uint32_t install(const KilnApi* api, KilnOwner owner, std::string& off) {
    g_api = api;
    if (!gf::bound() && api) gf::bind_from(api);
    g_active.store(false);
    g_ready.store(false);
    g_tried.store(false);
    g_sub.reset();
    g_client = static_cast<const KilnClientApi*>(
        api->service(KilnStr{KILN_CLIENT_SERVICE, sizeof(KILN_CLIENT_SERVICE) - 1}, KILN_CLIENT_VERSION));
    auto note = [&off](const char* why) { off += (off.empty() ? "glider steering (" : ", glider steering (") + std::string(why) + ")"; };
    const uintptr_t site = SteerTap::address();
    const uintptr_t current = gf::world::currentEntityId::address();
    uintptr_t called = 0;
    if (!(feat("rules.glide_steer") && site && sym("rules/GlideSteerEntityId", &called) && current &&
          cst("rules/rot.ctx", &L.ctx) && cst("rules/rot.actor_input", &L.actor_input) &&
          cst("rules/rot.player_input", &L.player_input) && cst("rules/rot.move_z", &L.move_z) &&
          cst("rules/input.stick_mode", &L.stick_mode))) {
        note("rules.glide_steer");
        return 0;
    }
    // the slot is the ProgramContext only if actor_rotation passes it to CurrentEntityId (the resolver cannot compare)
    if (called != current) {
        logf(KILN_LOG_ERROR, "glider steering: actor_rotation's context slot goes to rva 0x%llx, not CurrentEntityId; it stays off",
             static_cast<unsigned long long>(called - reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))));
        note("context check failed");
        return 0;
    }
    g_owner_steer = owner;
    g_site = site;
    g_ready.store(true);
    logf(KILN_LOG_INFO, "glider steering: actor_rotation's pitch step at rva 0x%llx, hooked when a rule set first asks for "
         "GlideSteer (S raises the nose, centred holds, W dives; until then actor_rotation stays unhooked for other loaders)",
         static_cast<unsigned long long>(site - reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr))));
    return KILN_RULES_HOOK_GLIDE_STEER;
}

void world_started() { g_world.store(true, std::memory_order_relaxed); }

int tick() {
    if (!g_ready.load(std::memory_order_relaxed) || !g_world.load(std::memory_order_relaxed) ||
        !(kiln_rules_bridge::flags_seen() & KILN_RULES_GLIDE_STEER) || g_tried.load(std::memory_order_relaxed) ||
        g_tried.exchange(true))  // one of the two world ticks (rules.cpp place_late_hooks), which are different threads
        return 0;
    const auto rva = static_cast<unsigned long long>(g_site - reinterpret_cast<uintptr_t>(GetModuleHandleW(nullptr)));
    g_sub = SteerTap::modify(g_owner_steer, &hk_steer, 0, 0, "rules/GlideSteer");
    if (!g_sub) {
        logf(KILN_LOG_ERROR, "glider steering: hooking actor_rotation's pitch step at rva 0x%llx failed; it stays off", rva);
        return -1;
    }
    g_active.store(true);
    logf(KILN_LOG_INFO, "glider steering: actor_rotation's pitch step at rva 0x%llx hooked (a rule set asked for GlideSteer)", rva);
    return 1;
}

}  // namespace kiln_rules_steer
