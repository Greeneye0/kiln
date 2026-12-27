// SPDX-License-Identifier: MIT
// Execute the production glider-steering hook (steer.cpp) on a fake actor_rotation frame, with the real rule snapshots.
#define KILN_RULES_HOST_TEST
#include "rules.cpp"
#include "steer.cpp"
#include "fake_gf.h"

#include <cstdlib>
#include <string>
#include <thread>

// the other late hooks the world ticks call (their own tests run them)
namespace kiln_rules_falls { uint32_t tick() { return 0; } }
namespace kiln_rules_flight { void refresh() {} }
namespace kiln_rules_noclip { void tick() {} }
namespace kiln_rules_air { int tick() { return 0; } }
namespace kiln_rules_updraft { int tick() { return 0; } }
namespace kiln_rules_roll { int tick() { return 0; } }
namespace kiln_rules_glide_input { int tick() { return 0; } uint32_t lost() { return 0; } }

namespace {
// rules.cpp's world ticks (its Windows-only part; test-rules.sh cuts them out), with what they read
std::atomic<uint32_t> g_hooks{0}, g_hooks2{0};
std::mutex g_detail_mu;
std::string g_detail = "every hook installed";
uint32_t g_client_guards = 0;
void resolve_build_programs() {}
void refresh_player_from_server() {}
#include "rules_ticks.inc"
void drop_lost_hooks() {}  // writes capability rows for hooks that went away: not this test's part
uint32_t session_state = KILN_SESSION_REMOTE;
KilnResult KILN_CALL session(KilnSessionInfo* out) { out->state = session_state; return KILN_OK; }
void KILN_CALL log_line(KilnOwner, int32_t, KilnStr) {}  // rules.cpp's log once g_api is set

int failures = 0, lookups = 0;
bool throw_lookup = false;
void check(bool ok, const char* why) { std::printf("%s %s\n", ok ? "PASS" : "FAIL", why); failures += !ok; }
kiln_rules_test::GfHost g_gf;
kiln::gate::functions::ScopedFake g_fake_entity;
kiln::gate::functions::CallResult<void*> entity(void* ctx, void* out_raw) {
    ++lookups;
    if (throw_lookup) return {KILN_GF_ERR_FAULTED, nullptr};  // a fault in the game's function (SEH on Windows)
    auto* out = static_cast<uint32_t*>(out_raw);
    *out = *static_cast<uint32_t*>(ctx);
    return {KILN_OK, out};
}
uint32_t local = 0;
KilnResult KILN_CALL client_state(KilnClientState* s) { s->local_player = local; s->session = KILN_SESSION_REMOTE; return KILN_OK; }
KilnClientApi client{};

bool feature_on = true;
uintptr_t entity_capture = 0;
bool KILN_CALL feature(KilnStr n) { return feature_on && std::string(n.ptr, n.len) == "rules.glide_steer"; }
KilnResult KILN_CALL symbol(KilnStr n, uintptr_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/GlideSteer") *out = 0x1000;
    else if (s == "rules/CurrentEntityId" || s == "world/CurrentEntityId") *out = reinterpret_cast<uintptr_t>(&entity);
    else if (s == "rules/GlideSteerEntityId") *out = entity_capture;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
KilnResult KILN_CALL constant(KilnStr n, int64_t* out) {
    const std::string s(n.ptr, n.len);
    if (s == "rules/rot.ctx") *out = 0x40;
    else if (s == "rules/rot.actor_input") *out = 0xd8;  // rbp - 0x28 as the game's disp8
    else if (s == "rules/rot.player_input") *out = 0x10;
    else if (s == "rules/rot.move_z") *out = 0x194;
    else if (s == "rules/input.stick_mode") *out = 0x2c8;
    else return KILN_ERR_NOT_FOUND;
    return KILN_OK;
}
const void* KILN_CALL service(KilnStr n, uint32_t) {
    const std::string_view s(n.ptr, n.len);
    if (s == KILN_CLIENT_SERVICE) return &client;
    if (s == KILN_GATE_FUNCTIONS_SERVICE) return g_gf.table();
    return nullptr;
}

void set_rule(uint32_t e, const KilnRulesPlayer* rule) { store(g_players[e], rule); }
}  // namespace

int main() {
    namespace st = kiln_rules_steer;
    client.state = &client_state;
    KilnApi api{};
    api.size = sizeof api;
    api.service = &service;
    api.feature = &feature;
    api.symbol = &symbol;
    api.constant = &constant;
    g_gf.custom_resolve = [](std::string_view name, uintptr_t* out) {
        return symbol(KilnStr{name.data(), name.size()}, out) == KILN_OK;
    };
    g_gf.custom_feature = [](std::string_view name) {
        return feature(KilnStr{name.data(), name.size()});
    };
    auto rebuild_gf = [&] {
        g_fake_entity.reset();
        st::g_sub.reset();
        g_gf.rebuild();
        g_fake_entity = kiln::gate::functions::world::currentEntityId::set_fake(&entity);
    };
    rebuild_gf();

    // ---- install ----
    std::string off;
    feature_on = false;
    check(st::install(&api, 0, off) == 0 && !st::active() && off.find("rules.glide_steer") != std::string::npos,
          "without rules.glide_steer nothing is hooked and status says why");
    feature_on = true;
    off.clear();
    entity_capture = 0x5000;
    check(st::install(&api, 0, off) == 0 && !st::active() && off.find("glider steering") != std::string::npos,
          "a context slot passed to another function than CurrentEntityId: no hook");
    entity_capture = reinterpret_cast<uintptr_t>(&entity);
    {
        alignas(16) uint8_t no_hook_input[0x300]{};
        auto r = kDefault;
        r.flags = KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_BOOST;
        check(!st::steers(r, no_hook_input), "without the hook the glide wrap has no steering form (GlideBoost flies as before)");
    }
    off.clear();
    const int attempts_at_boot = g_gf.attempts.load();
    check(st::install(&api, 0, off) == KILN_RULES_HOOK_GLIDE_STEER && !st::active() && off.empty() &&
              g_gf.attempts.load() == attempts_at_boot,
          "with the feature and the agreeing context check steering is available, and nothing is hooked at boot");
    check(st::tick() == 0 && !st::active() && g_gf.attempts.load() == attempts_at_boot,
          "before the first world a tick hooks nothing");
    st::world_started();
    check(st::tick() == 0 && !st::active() && g_gf.attempts.load() == attempts_at_boot,
          "no rule set asks for GlideSteer: actor_rotation stays unhooked (ShroudForge's runtime.patch.glider_pitch resolves)");
    {
        auto boost_only = kDefault;
        boost_only.flags = KILN_RULES_GLIDE_BOOST;
        set_rule(6, &boost_only);
        check(st::tick() == 0 && !st::active(), "a rule set without GlideSteer hooks nothing either");
        set_rule(6, nullptr);
    }

    // ---- a fake actor_rotation frame ----
    alignas(16) uint8_t frame[0x400]{};
    alignas(16) uint8_t actor_input[0x200]{}, player_input[0x300]{};
    uint8_t* rbp = frame + 0x100;
    uint32_t e = 3;
    void* ctx = &e;
    std::memcpy(rbp + 0x40, &ctx, sizeof ctx);
    void* ai = actor_input;
    void* pi = player_input;
    std::memcpy(rbp - 0x28, &ai, sizeof ai);
    std::memcpy(rbp + 0x10, &pi, sizeof pi);
    auto z = [&](float v) { std::memcpy(actor_input + 0x194, &v, sizeof v); };
    const float kD = 3.14159265f / 180.0f, max = 85 * kD / 60;
    KilnRegisters c{};
    c.rbp = reinterpret_cast<uintptr_t>(rbp);
    auto set_f = [](KilnXmm& x, float v) { std::memcpy(x.bytes, &v, sizeof v); };
    auto get_f = [](const KilnXmm& x) {
        float v = 0.0f;
        std::memcpy(&v, x.bytes, sizeof v);
        return v;
    };
    auto step = [&](float game, float pitch) {
        set_f(c.xmm6, game);
        set_f(c.xmm14, pitch);
        set_f(c.xmm2, max);
        if (st::active()) {
            st::SteerTap::trigger_for_test(c);
        } else {
            auto ev = st::SteerTap::ModifyEvent::from_regs_(&c, 0);
            st::hk_steer(ev);
            ev.flush_(&c);
        }
        return get_f(c.xmm6);
    };
    z(-1);
    check(step(0, 5 * kD) == 0 && lookups == 0, "no rule set has steering: no entity lookup, no lock, the game's step");

    auto rule = kDefault;
    rule.flags = KILN_RULES_GLIDE_STEER;
    rule.glide_steer_limit = 85;
    set_rule(3, &rule);
    check(!st::active() && st::tick() == 1 && st::active() && g_gf.attempts.load() == attempts_at_boot + 1,
          "the first rule set with GlideSteer: the next tick after the first world places the hook");
    check(st::tick() == 0 && st::active() && g_gf.attempts.load() == attempts_at_boot + 1, "placed once");
    check(std::fabs(step(0, 5 * kD) + max) < 1e-7f && st::steered() == 1,
          "the rule's player: S raises the nose at the game's max step (xmm6 written, counted)");
    rule.glide_options = KILN_RULES_GLIDE_PULL_UP_SET;
    set_rule(3, &rule);
    check(step(-max, 5 * kD) == 0, "a set pull-up factor of 0: S does not raise the nose");
    rule.glide_pull_up = -1;
    set_rule(3, &rule);
    check(std::fabs(step(-max, 5 * kD) - max) < 1e-7f, "a pull-up factor of -1: S lowers it");
    rule.glide_pull_up = 0, rule.glide_options = 0;
    set_rule(3, &rule);
    check(std::fabs(step(0, 5 * kD) + max) < 1e-7f, "a pull-up of 0 nobody marked as set: the game's rate");
    z(0);
    check(step(max, -30 * kD) == 0, "the rule's player, centred above 5 degrees: the levelling step is dropped");
    z(1);
    check(step(max, -30 * kD) == max, "the rule's player, W: the game's step");
    z(-1);
    e = 4;
    check(step(0, 5 * kD) == 0, "another entity (no rules): the game's step");
    auto boost = kDefault;
    boost.flags = KILN_RULES_GLIDE_BOOST;
    set_rule(5, &boost);
    e = 5;
    check(step(0, 5 * kD) == 0, "an entity whose rules have no GLIDE_STEER: the game's step");
    e = 3;
    void* none = nullptr;
    std::memcpy(rbp + 0x10, &none, sizeof none);
    const int before = lookups;
    check(step(0, 5 * kD) == 0 && lookups == before, "a null PlayerInput (not a player): the game's step, no lookup");
    std::memcpy(rbp + 0x10, &pi, sizeof pi);
    std::memcpy(rbp - 0x28, &none, sizeof none);
    check(step(0, 5 * kD) == 0, "a null ActorInput: the game's step");
    std::memcpy(rbp - 0x28, &ai, sizeof ai);
    player_input[0x2c8] = 1;
    check(step(0.01f, 20 * kD) == 0.01f, "input mode 1: the game's step");
    player_input[0x2c8] = 0;
    check(std::isnan(step(NAN, 5 * kD)), "a non-finite game step is left as it is");
    set_f(c.xmm2, -max);
    set_f(c.xmm6, 0.02f);
    set_f(c.xmm14, 5 * kD);
    st::SteerTap::trigger_for_test(c);
    check(get_f(c.xmm6) == 0.02f, "a negative max step (another mod owns the rate): the game's step");

    // the glide wrap's steering form (rules.cpp glide_pre asks steers): only where the pitch is steered, read from the
    // same replicated PlayerInput byte as the hook's
    {
        auto r = kDefault;
        r.flags = KILN_RULES_GLIDE_STEER | KILN_RULES_GLIDE_BOOST;
        player_input[0x2c8] = 0;
        check(st::steers(r, player_input), "input mode 0: the glide wrap takes its steering form");
        player_input[0x2c8] = 1;
        check(!st::steers(r, player_input),
              "input mode 1 (the pitch stays the game's): the glide wrap keeps the plane path and the altitude hold");
        player_input[0x2c8] = 2;
        check(!st::steers(r, player_input), "an unknown input mode: no steering form either");
        player_input[0x2c8] = 0;
        r.flags = KILN_RULES_GLIDE_BOOST;
        check(!st::steers(r, player_input), "no GLIDE_STEER: the glide wrap flies as before");
        r.flags |= KILN_RULES_GLIDE_STEER;
        check(!st::steers(r, nullptr), "no PlayerInput: no steering form");
        for (int m = 0; m < 256; ++m) {
            player_input[0x2c8] = static_cast<uint8_t>(m);
            set_rule(3, &rule);
            e = 3;
            z(-1);
            const bool hook_steers = step(0, 5 * kD) != 0;
            if (hook_steers != st::steers(r, player_input)) {
                check(false, "the glide wrap's steering form and the hook disagree on an input mode");
                break;
            }
            if (m == 255) check(true, "the glide wrap's steering form and the pitch hook agree for all 256 input modes");
        }
        player_input[0x2c8] = 0;
        set_rule(3, nullptr);
    }

    // a joined client: no per-entity rules, the local player's
    set_rule(3, nullptr);
    store(g_local, &rule);
    local = 7;
    e = 7;
    check(std::fabs(step(0, 5 * kD) + max) < 1e-7f, "a joined client's local player steers from the local rules");
    e = 8;
    check(step(0, 5 * kD) == 0, "a joined client: another player's glider keeps the game's step");
    local = 0;
    e = 7;
    check(step(0, 5 * kD) == 0, "no local player known: the game's step");
    store(g_local, nullptr);

    // a fault in a game function counts and the game's step stands
    set_rule(3, &rule);
    e = 3;
    throw_lookup = true;
    const uint64_t faults = st::faults();
    check(step(0, 5 * kD) == 0 && st::faults() == faults + 1, "a fault counts and the game's step stands");
    throw_lookup = false;
    rule.glide_steer_limit = 30;
    set_rule(3, &rule);
    check(std::fabs(-29.5f * kD + step(-max, -29.5f * kD) + 30 * kD) < 1e-6f, "the rule's limit is the player's (30 degrees)");
    set_rule(3, nullptr);

    // the world ticks: a joined game has no server world stepping, so its own world's tick places the hook
    g_api = &api;
    api.log = &log_line;
    api.session = &session;
    set_rule(3, &rule);
    auto boot = [&] {
        off.clear();
        rebuild_gf();
        g_hooks = KILN_RULES_HOOK_GLIDE_STEER;
        g_detail = "every hook installed";
        check(st::install(&api, 0, off) == KILN_RULES_HOOK_GLIDE_STEER && !st::active(), "boot: nothing placed yet");
        st::world_started();
    };
    boot();
    session_state = KILN_SESSION_HOST;
    on_client_pre(nullptr, nullptr);
    check(!st::active(), "a hosting game's client tick places nothing (its server world's tick does)");
    on_pre(nullptr, nullptr);
    check(st::active(), "the server world's tick places the steering hook");
    boot();
    session_state = KILN_SESSION_REMOTE;
    on_client_pre(nullptr, nullptr);
    check(st::active() && (g_hooks & KILN_RULES_HOOK_GLIDE_STEER), "a joined game's world tick places the steering hook");
    boot();
    g_gf.fail_all = true;
    on_client_pre(nullptr, nullptr);
    check(!st::active() && !(g_hooks & KILN_RULES_HOOK_GLIDE_STEER) &&
              g_detail == "off on this build: glider steering (hook failed)",
          "a joined game's hook that fails is said, and the game no longer reports it to the server");
    g_gf.fail_all = false;
    set_rule(3, nullptr);

    // The client world steps on the main thread, a hosted server world on its own, and the session reads as joined while only the
    // client world has stepped. The game starts a hosted server world first; should both ticks ask at once, one places the hook.
    {
        std::atomic<int> round{0}, done{0};
        std::atomic<int> placed{0};
        constexpr int kRounds = 20000;
        const auto tick_thread = [&] {
            for (int r = 1; r <= kRounds; ++r) {
                while (round.load(std::memory_order_acquire) < r) std::this_thread::yield();
                if (st::tick() == 1) placed.fetch_add(1);
                done.fetch_add(1, std::memory_order_release);
            }
        };
        std::thread client_tick(tick_thread), server_tick(tick_thread);
        int wrong = 0;
        for (int r = 1; r <= kRounds; ++r) {
            st::g_tried = false;
            placed = done = 0;
            round.store(r, std::memory_order_release);
            while (done.load(std::memory_order_acquire) < 2) std::this_thread::yield();
            wrong += placed != 1;
        }
        client_tick.join();
        server_tick.join();
        check(!wrong, "two world ticks at the same moment place the hook once");
    }

    // a hook that fails when it is placed leaves steering off, tried once
    off.clear();
    rebuild_gf();
    g_gf.fail_all = true;
    check(st::install(&api, 0, off) == KILN_RULES_HOOK_GLIDE_STEER && !st::active(),
          "a second install starts unplaced again (the rule sets seen stay seen)");
    st::world_started();
    check(st::tick() == -1 && !st::active() && st::tick() == 0 && !st::active(),
          "a hook that fails when the first GlideSteer rule set asks leaves steering off, tried once");
    g_gf.fail_all = false;
    std::printf("steer hook: %d failure(s)\n", failures);
    return failures ? EXIT_FAILURE : EXIT_SUCCESS;
}
