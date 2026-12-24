// SPDX-License-Identifier: MIT
// gate: binder creatures (the creatures binder's AI observation: state and target reads inside the game's own AI code, delivered as events, D4; no game data is written here)
// kiln.creatures: enemy AI observation (state and target events). The lab readiness switch is ai_lab.cpp's (lab tier).
// The AI's values (Enemy01BehaviorState: aggro, view and hearing ranges, cooldowns) are the creatures registry's definitions
// fields (schema/registry/creatures.json "ai.*", read and written through kiln.gamedata's templates section, the Gate's
// definitions kind); a creature's own AI state is creatureState's (lane G7).
//
// State changes: enemy01's HandleCondition(ctx, condition) is the only caller of SetState(ctx, state) on svn 1285601
// (one call site, docs/re/creatures.md 2.2). Both get a mid hook at their entry (worker threads, inside the sim step):
// HandleCondition remembers (ctx, condition) per thread; SetState reads the old state from the dynamic state
// (ctx + ctx.dyn), the entity from the program context (ctx + 0 -> CurrentEntityId) and queues an event. The hooks do
// nothing unless the listener asked for state events (one atomic load).
//
// Targets: SelectedTargets.targets[0] of creatures whose AI is active (a state event in the last 2 minutes) is
// compared every other Pre; a change is a target event.
#include <cstdio>
#include <filesystem>
#include <unordered_set>

#include "game_functions/creatures.g.h"
#include "internal.h"

namespace kcr {

void ai_lab_pre();  // ai_lab.cpp

AiStats AS;

namespace {

namespace gf = kiln::gate::functions;

std::atomic<uint32_t> g_interest{0};
std::atomic<bool> g_diag{false}, g_guard{false};
bool g_installed = false;
bool g_behavior_hooked = false;

thread_local uintptr_t t_ctx = 0;
thread_local uint8_t t_cond = 255;

std::mutex g_ev_mu;
std::vector<KilnCreatureEvent> g_ev;  // filled by worker threads, drained in Pre
constexpr size_t kMaxEvents = 4096;
bool g_drop_warned = false;

KilnCreatureListenerFn g_listener = nullptr;
void* g_listener_user = nullptr;

struct Active {
    uint8_t state = 0;
    KilnEntity target = 0;
    uint64_t last = 0;
};
std::unordered_map<KilnEntity, Active> g_active;
int64_t g_off_target = -1, g_off_target_root = -1;
bool g_targets_resolved = false;

void on_condition(const gf::creatures::handleCondition::tap_entry::Event& ev) {
    if (!(g_interest.load(std::memory_order_relaxed) & KILN_CREATURE_MASK(KILN_CREATURE_EV_STATE))) return;
    t_ctx = reinterpret_cast<uintptr_t>(ev.ctx);
    t_cond = ev.condition;
}

void on_set_state(const gf::creatures::setState::tap_entry::Event& tap_ev) {
    if (!(g_interest.load(std::memory_order_relaxed) & KILN_CREATURE_MASK(KILN_CREATURE_EV_STATE))) return;
    AS.state_changes.fetch_add(1, std::memory_order_relaxed);
    const uintptr_t ctx = reinterpret_cast<uintptr_t>(tap_ev.ctx);
    KilnCreatureEvent ev{};
    ev.size = sizeof ev;
    ev.kind = KILN_CREATURE_EV_STATE;
    ev.to = tap_ev.state;
    ev.condition = t_ctx == ctx ? t_cond : 255;
    t_ctx = 0;
    uintptr_t dyn = 0, pctx = 0;
    if (!seh_read(reinterpret_cast<void*>(ctx + L.ctx_dyn), &dyn, 8) || !dyn ||
        !seh_read(reinterpret_cast<void*>(dyn), &ev.from, 1))
        return;
    if (!seh_read(reinterpret_cast<void*>(ctx + L.ctx_program), &pctx, 8) || !seh_current_entity(reinterpret_cast<void*>(pctx), &ev.entity) || !ev.entity)
        return;
    ev.step = g_step;
    std::lock_guard lock(g_ev_mu);
    if (g_ev.size() >= kMaxEvents) {
        AS.dropped.fetch_add(1, std::memory_order_relaxed);
        return;
    }
    g_ev.push_back(ev);
}

void on_behavior(const gf::creatures::behaviorUpdate::tap_entry::Event& ev) {
    if (g_guard.load(std::memory_order_relaxed)) rules_behavior_guard(static_cast<uint8_t*>(ev.ctx));
    if (!g_diag.load(std::memory_order_relaxed)) return;
    uintptr_t tpl = 0;
    if (seh_read(reinterpret_cast<void*>(reinterpret_cast<uintptr_t>(ev.ctx) + L.ctx_tpl), &tpl, 8) && tpl &&
        is_private_copy(reinterpret_cast<void*>(tpl)))
        AS.copy_reads.fetch_add(1, std::memory_order_relaxed);
}

std::string data_file(const char* name) {
    char buf[1024];
    size_t n = 0;
    if (g_api->path(KILN_PATH_DATA, buf, sizeof buf, &n) != KILN_OK) return {};
    return std::string(buf, n) + "\\kiln.creatures\\" + name;
}

bool file_exists(const std::string& p) {
    if (p.empty()) return false;
    // p is UTF-8: std::fopen would read it in the ANSI code page
    std::error_code ec;
    return std::filesystem::is_regular_file(std::filesystem::path(std::u8string(p.begin(), p.end())), ec);
}

void resolve_targets() {
    if (g_targets_resolved) return;
    g_targets_resolved = true;
    TypeInfo t;
    std::string err;
    FieldRef f;
    if (!type_info("keen::ecs::SelectedTargets", &t, &err)) return;
    if (resolve_path(t, "targets[0].targetEntityId", &f, &err)) g_off_target = f.offset;
    if (resolve_path(t, "targets[0].targetRootEntityId", &f, &err)) g_off_target_root = f.offset;
}

KilnEntity read_target(KilnEntity e) {
    resolve_targets();
    uint32_t n = 0;
    auto* c = static_cast<uint8_t*>(component(e, H::Targets, &n));
    if (!c) return 0;
    uint32_t root = 0, ent = 0;
    if (g_off_target_root >= 0 && static_cast<uint32_t>(g_off_target_root) + 4 <= n) seh_read(c + g_off_target_root, &root, 4);
    if (g_off_target >= 0 && static_cast<uint32_t>(g_off_target) + 4 <= n) seh_read(c + g_off_target, &ent, 4);
    return root ? root : ent;
}

}  // namespace

bool ai_hooks_on() { return g_installed; }

void ai_install() {
    if (!F.ai) return;
    auto cond_sub =
        gf::creatures::handleCondition::tap_entry::observe(g_owner, &on_condition, 0, 0, "creatures/HandleCondition");
    if (!cond_sub) {
        KC_W("tap observe on HandleCondition failed (%d)", static_cast<int>(cond_sub.status()));
        return;
    }
    auto set_sub = gf::creatures::setState::tap_entry::observe(g_owner, &on_set_state, 0, 0, "creatures/SetState");
    if (!set_sub) {
        KC_W("tap observe on SetState failed (%d)", static_cast<int>(set_sub.status()));
        return;
    }
    cond_sub.detach();
    set_sub.detach();
    g_installed = true;
    if (file_exists(data_file("diag"))) {
        auto beh_sub =
            gf::creatures::behaviorUpdate::tap_entry::observe(g_owner, &on_behavior, 0, 0, "creatures/BehaviorUpdate");
        if (beh_sub) {
            beh_sub.detach();
            g_behavior_hooked = true;
            g_diag = true;
            KC_I("diagnostics on (kiln/data/kiln.creatures/diag): counting behaviour updates that read a private copy");
        } else {
            KC_W("tap observe on BehaviorUpdate failed (%d)", static_cast<int>(beh_sub.status()));
        }
    }
}

void ai_behavior_guard_arm() {
    if (g_guard.load(std::memory_order_relaxed) || !gf::creatures::behaviorUpdate::tap_entry::is_resolved()) return;
    if (!g_behavior_hooked) {
        auto beh_sub =
            gf::creatures::behaviorUpdate::tap_entry::observe(g_owner, &on_behavior, 0, 0, "creatures/BehaviorUpdate");
        if (!beh_sub) {
            KC_W("tap observe on BehaviorUpdate failed (%d)", static_cast<int>(beh_sub.status()));
            return;
        }
        beh_sub.detach();
        g_behavior_hooked = true;
    }
    g_guard.store(true, std::memory_order_relaxed);
}

KilnResult ai_set_listener(KilnCreatureListenerFn f, void* user) {
    g_listener = f;
    g_listener_user = user;
    if (!f) g_interest.store(0);
    else g_interest.store(KILN_CREATURE_MASK(KILN_CREATURE_EV_STATE) | KILN_CREATURE_MASK(KILN_CREATURE_EV_TARGET));
    return KILN_OK;
}

void ai_pre() {
    ai_lab_pre();  // the lab readiness switch (ai_lab.cpp): only with the lab's switch file
    if (const uint64_t dropped = AS.dropped.load(std::memory_order_relaxed); dropped > 0 && !g_drop_warned) {
        g_drop_warned = true;
        KC_W("ai: event queue reached its %zu-event per-step cap and dropped %llu event(s)",
             kMaxEvents, static_cast<unsigned long long>(dropped));
    }
    std::vector<KilnCreatureEvent> evs;
    {
        std::lock_guard lock(g_ev_mu);
        evs.swap(g_ev);
    }
    const uint32_t interest = g_interest.load();
    for (auto& e : evs) {
        Active& a = g_active[e.entity];
        a.state = e.to;
        a.last = g_step;
    }
    // targets: active creatures, every other step
    if ((interest & KILN_CREATURE_MASK(KILN_CREATURE_EV_TARGET)) && (g_step & 1) == 0) {
        for (auto it = g_active.begin(); it != g_active.end();) {
            if (g_step - it->second.last > 3000 || !entity_exists(it->first)) {
                it = g_active.erase(it);
                continue;
            }
            const KilnEntity t = read_target(it->first);
            if (t != it->second.target) {
                KilnCreatureEvent ev{};
                ev.size = sizeof ev;
                ev.kind = KILN_CREATURE_EV_TARGET;
                ev.entity = it->first;
                ev.from = ev.to = it->second.state;
                ev.condition = 255;
                ev.target = t;
                ev.previous = it->second.target;
                ev.step = g_step;
                evs.push_back(ev);
                it->second.target = t;
                it->second.last = g_step;
            }
            ++it;
        }
    } else if (!interest) {
        g_active.clear();
    }
    // events, or every 10 steps an interest poll with no events (the listener tells which kinds it wants next); rule
    // work for the tick side goes out in the same call
    if (!g_listener || (evs.empty() && g_step % 10 != 0 && !rules_wants_listener())) return;
    uint32_t want = 0;
    unsigned long code = 0;
    if (!seh_listener(g_listener, evs.data(), static_cast<uint32_t>(evs.size()), g_listener_user, &want, &code)) {
        KC_E("the creature event listener faulted (0x%08lx) and was removed", code);
        ai_set_listener(nullptr, nullptr);
        return;
    }
    AS.delivered.fetch_add(evs.size(), std::memory_order_relaxed);
    g_interest.store(want);
}

}  // namespace kcr
