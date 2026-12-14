// SPDX-License-Identifier: MIT
// gate: binder gameplay (kiln.gameplay.grapple: the Grounding Hook's pull-target predicate input, changed in a register at its call; reads the call's arguments, two ids and the program context)
// gate: raw-function a checked kiln.hooks mid link at gameplay/GrapplePullSite (the selector's call of the predicate: it reads the fifth argument on the stack and the program context at the sigdb offset gameplay/grapple.ctx, which a gameFunctions tap's register bindings cannot name) and one call of the predicate gameplay/GrapplePullCheck for the game's own answer; sites from sigdb feature gameplay.grapple_pull_check
// kiln.gameplay.grapple v1 (abi/services/kiln_grapple.h, since 0.2.0-dev.33.3): the table and the link. The rules are grapple_core.h's
// (host-tested); this file gives them the game:
//  - the sites: sigdb feature gameplay.grapple_pull_check (sigdb/symbols/server.d/grapple.json, both exes;
//    tests/grapple_sigdb_test.py checks the registers below and the predicate's table on the pinned pair);
//  - the link: a kiln.hooks mid link on gameplay/GrapplePullSite, the selector's call of gameplay/GrapplePullCheck,
//    installed (checked) at the first decider of the process. At the call: rcx, rdx = the skill tree and the player's
//    skills, r8b = the anchor's hookShotType, r9b = the root's first fact, [rsp + 0x20] = the root is a flying enemy,
//    edi = the anchor's id, r13d = the root's id, [rbp + gameplay/grapple.ctx] = the program context. For a PullTarget
//    anchor only, with a decider set, it calls the predicate itself for the game's answer (pure: the selector calls it
//    next with the same arguments), asks the deciders, and leaves r8b, or sets the type the predicate always accepts
//    (1) or always refuses (0). Nothing else is written;
//  - the player: world.currentEntityId of the program context (kiln.gate.functions, a job-worker call).
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "game_functions/world.g.h"
#include "grapple_core.h"
#include "internal.h"
#include "kiln_hook.hpp"
#include "services/kiln_grapple.h"
#include "services/kiln_hooks.h"

namespace kg {
namespace {
namespace gf = kiln::gate::functions;

constexpr const char* kFeature = "gameplay.grapple_pull_check";

// The predicate's own signature (Win64: rcx, rdx, r8b, r9b, then the fifth argument on the stack).
using Predicate = bool (*)(void* skill_tree, void* skills, uint8_t type, uint8_t first, uint8_t flying_enemy);

grapple::Registry g_registry;
uintptr_t g_site = 0;
Predicate g_predicate = nullptr;
int64_t g_ctx = -1;
std::atomic<uint32_t> g_state{KILN_GRAPPLE_STATE_UNBOUND};
std::mutex g_install_mu;  // the install and the reason
char g_reason[256] = "the sigdb feature gameplay.grapple_pull_check is not resolved on this game build";
std::atomic<uint64_t> g_asked{0}, g_accepted{0}, g_rejected{0}, g_faults{0};

void set_reason(const char* text) {
    std::snprintf(g_reason, sizeof g_reason, "%s", text ? text : "");
}

bool seh_decider(KilnGrappleDecideFn fn, const KilnGrappleCandidate* c, void* user, uint32_t* out, unsigned long* code) {
    __try {
        *out = fn(c, user);
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool call_decider(const grapple::Decider& d, const KilnGrappleCandidate& c, uint32_t* out) {
    unsigned long code = 0;
    if (seh_decider(d.fn, &c, d.user, out, &code)) return true;
    KG_W("kiln.gameplay.grapple: a decider of owner %llu faulted (0x%08lx) and was removed; the candidate kept the game answer",
         static_cast<unsigned long long>(d.owner), code);
    return false;
}

// world.currentEntityId of the selector's program context: the player it picks a target for (0 when unknown).
KilnEntity player_of(uintptr_t rbp) {
    void* ctx = nullptr;
    std::memcpy(&ctx, reinterpret_cast<const void*>(rbp + static_cast<uintptr_t>(g_ctx)), sizeof ctx);
    if (!ctx) return 0;
    uint32_t e = 0;
    const auto res = gf::world::currentEntityId::call(g_owner, ctx, &e);
    if (!res.ok()) return 0;
    if (res.value && res.value != &e) std::memcpy(&e, res.value, sizeof e);
    return e;
}

// The mid link on the predicate's call, on the game's worker thread (under kiln.hooks' fault guard).
void KILN_CALL on_pull_check(KilnRegisters* r, void*) {
    const uint8_t type = static_cast<uint8_t>(r->r8);
    if (type != grapple::kPullTarget || !g_registry.any()) return;
    const uint8_t first = static_cast<uint8_t>(r->r9);
    uint8_t flying_enemy = 0;
    // kiln-game-value: sigdb gameplay/GrapplePullSite (its pattern holds the `mov [rsp + 0x20], al` that stores the fifth argument before the call)
    std::memcpy(&flying_enemy, reinterpret_cast<const void*>(r->rsp + 0x20), 1);
    if (first > 1 || flying_enemy > first) return;  // the second flag is the conjunction of both facts
    const bool original =
        g_predicate(reinterpret_cast<void*>(r->rcx), reinterpret_cast<void*>(r->rdx), type, first, flying_enemy);
    KilnGrappleCandidate c{};
    c.size = sizeof c;
    c.player = player_of(r->rbp);
    c.target = static_cast<KilnEntity>(r->r13);
    c.anchor = static_cast<KilnEntity>(r->rdi);
    if (!c.player || c.player > 1023 || !c.target || !c.anchor) return;
    c.original = original ? 1 : 0;
    c.flying_enemy = flying_enemy;
    uint32_t faults = 0;
    const uint32_t decision = g_registry.decide(c, call_decider, &faults);
    g_asked.fetch_add(1, std::memory_order_relaxed);
    if (faults) g_faults.fetch_add(faults, std::memory_order_relaxed);
    if (decision == KILN_GRAPPLE_ACCEPT && !original) g_accepted.fetch_add(1, std::memory_order_relaxed);
    if (decision == KILN_GRAPPLE_REJECT && original) g_rejected.fetch_add(1, std::memory_order_relaxed);
    const uint8_t input = grapple::input_for(type, decision);
    if (input != type) r->r8 = (r->r8 & ~static_cast<uintptr_t>(0xFF)) | input;
}

// Under g_install_mu. KILN_OK when the link is in.
KilnResult install_link() {
    const uint32_t state = g_state.load(std::memory_order_acquire);
    if (state == KILN_GRAPPLE_STATE_INSTALLED) return KILN_OK;
    if (state != KILN_GRAPPLE_STATE_READY) return KILN_ERR_UNAVAILABLE;
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    if (!h || h->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) || !h->mid2_checked) {
        set_reason("kiln.hooks has no checked mid installation");
        g_state.store(KILN_GRAPPLE_STATE_FAILED, std::memory_order_release);
        return KILN_ERR_UNAVAILABLE;
    }
    KilnHookOrder order{};
    order.size = sizeof order;
    order.label = kstr("gameplay/GrapplePullSite");
    KilnHandle link = 0;
    uint32_t unchecked = 0;
    const KilnResult rc = h->mid2_checked(g_owner, g_site, &order, &on_pull_check, nullptr, &link, &unchecked);
    if (rc == KILN_OK) {
        const uintptr_t base = h->image_base ? h->image_base() : 0;
        KG_I("kiln.gameplay.grapple: linked at the first decider (+0x%llx)",
             static_cast<unsigned long long>(base && g_site >= base ? g_site - base : g_site));
        set_reason("the Grounding Hook's pull-target check is linked");
        g_state.store(KILN_GRAPPLE_STATE_INSTALLED, std::memory_order_release);
        return KILN_OK;
    }
    if (rc == KILN_HOOKS_ERR_UNCHECKED) {
        KG_W("kiln.gameplay.grapple: linking was refused: %u thread(s) could not be checked; a later decider tries again", unchecked);
        set_reason("linking was refused: threads that could not be checked (a later decider tries again; kiln-gameplay's log says which)");
        return KILN_ERR_UNAVAILABLE;
    }
    KG_E("kiln.gameplay.grapple: linking failed (%d); grapple decisions stay off until the game restarts", rc);
    set_reason("linking the Grounding Hook's pull-target check failed (kiln-gameplay's log says why)");
    g_state.store(KILN_GRAPPLE_STATE_FAILED, std::memory_order_release);
    return KILN_ERR_UNAVAILABLE;
}

KilnResult KILN_CALL t_set_decider(KilnOwner owner, KilnGrappleDecideFn fn, void* user, KilnHandle* out) {
    if (out) *out = 0;
    if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    std::lock_guard<std::mutex> lock(g_install_mu);
    if (const KilnResult rc = install_link(); rc != KILN_OK) return rc;
    return g_registry.add(owner, fn, user, out);
}

KilnResult KILN_CALL t_clear(KilnHandle handle) {
    return handle ? g_registry.remove(handle) : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_status(KilnGameplayGrappleStatus* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->deciders = static_cast<uint32_t>(g_registry.size());
    out->asked = g_asked.load(std::memory_order_relaxed);
    out->accepted = g_accepted.load(std::memory_order_relaxed);
    out->rejected = g_rejected.load(std::memory_order_relaxed);
    out->faults = g_faults.load(std::memory_order_relaxed);
    std::lock_guard<std::mutex> lock(g_install_mu);
    out->state = g_state.load(std::memory_order_acquire);
    std::snprintf(out->reason, sizeof out->reason, "%s", g_reason);
    return KILN_OK;
}

void KILN_CALL on_owner_retiring(KilnOwner owner, void*) {
    if (const size_t gone = g_registry.remove_owner(owner))
        KG_I("kiln.gameplay.grapple: %zu decider(s) of a revoked owner removed", gone);
}

const KilnGameplayGrappleApi kTable = {
    {sizeof(KilnGameplayGrappleApi), KILN_GAMEPLAY_GRAPPLE_VERSION}, &t_set_decider, &t_clear, &t_status,
};

}  // namespace

// From kiln_plugin_main, after kiln.gameplay's own table: resolves the sites and publishes the table. The link goes in
// at the first decider. KILN_OK unless the table could not be registered.
KilnResult grapple_register(KilnOwner owner) {
    uintptr_t select = 0, check = 0, site = 0;
    int64_t ctx = -1;
    const bool resolved = g_api->feature(kstr(kFeature)) &&
                          g_api->symbol(kstr("gameplay/GrappleSelect"), &select) == KILN_OK &&
                          g_api->symbol(kstr("gameplay/GrapplePullCheck"), &check) == KILN_OK &&
                          g_api->symbol(kstr("gameplay/GrapplePullSite"), &site) == KILN_OK &&
                          g_api->constant(kstr("gameplay/grapple.ctx"), &ctx) == KILN_OK;
    const KilnHooksApi* h = kiln::hooks_v2(g_api);
    KilnHandle sub = 0;
    if (!resolved || !select || !check || !site) {
        KG_I("kiln.gameplay.grapple: unavailable: sigdb %s is not resolved on this game build", kFeature);
    } else if (site <= select || site - select > 0x1400 || ctx <= 0 || ctx > 0x4000) {
        set_reason("sigdb gameplay.grapple_pull_check resolved out of range");
        KG_W("kiln.gameplay.grapple: not bound: site +0x%llx, context slot 0x%llx",
             static_cast<unsigned long long>(site - select), static_cast<unsigned long long>(ctx));
    } else if (!gf::bound() || !gf::world::currentEntityId::is_resolved()) {
        set_reason("kiln.gate.functions has no world.currentEntityId on this build");
        KG_W("kiln.gameplay.grapple: not bound: world.currentEntityId is unavailable");
    } else if (!h || h->header.size < offsetof(KilnHooksApi, mid2_checked) + sizeof(void*) || !h->mid2_checked ||
               !h->subscribe_owner_retiring || h->subscribe_owner_retiring(owner, &on_owner_retiring, nullptr, &sub) != KILN_OK) {
        set_reason("kiln.hooks has no checked mid installation or owner retirement notifications");
        KG_W("kiln.gameplay.grapple: not bound: kiln.hooks lacks checked installation or retirement notifications");
    } else {
        g_site = site;
        g_predicate = reinterpret_cast<Predicate>(check);
        g_ctx = ctx;
        set_reason("the Grounding Hook's pull-target check resolves on this build; it is linked at the first decider");
        g_state.store(KILN_GRAPPLE_STATE_READY, std::memory_order_release);
        const uintptr_t base = h->image_base ? h->image_base() : 0;
        KG_I("kiln.gameplay.grapple: ready on this build (+0x%llx); linked at the first decider",
             static_cast<unsigned long long>(base && site >= base ? site - base : site));
    }
    return g_api->register_service(owner, kstr(KILN_GAMEPLAY_GRAPPLE_SERVICE), &kTable);
}

}  // namespace kg
