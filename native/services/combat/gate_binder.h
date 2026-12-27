// SPDX-License-Identifier: MIT
// gate: binder creatureState (kiln.combat's glue: gate_binder.cpp; the binder's portable half: creature_state.h)
#pragma once
#include <cstdint>

#include "creature_state.h"

namespace kc::gatebind {

// What only combat.cpp can do (its internals): the binder's Ops over kiln.combat's own code. Tick thread.
struct CombatSide {
    KilnResult (*health)(uint32_t e, KilnHealth* out) = nullptr;
    KilnResult (*set_health)(uint32_t e, int32_t v) = nullptr;
    KilnResult (*attr_get)(uint32_t e, uint32_t kind, int32_t* out) = nullptr;   // by KILN_ATTR_*
    KilnResult (*attr_set)(uint32_t e, uint32_t kind, int32_t v) = nullptr;
    bool (*god_has)(uint32_t e) = nullptr;          // god mode now (the Gate's state, else any holder)
    bool (*god_holders)(uint32_t e) = nullptr;      // by Combat.SetInvulnerable's holders alone
    void (*god_gate)(uint32_t e, int state) = nullptr;  // the Gate's state: -1 none, 0 forced off, 1 forced on
    KilnResult (*damage)(KilnOwner owner, const KilnDamageRequest* req, uint64_t* id) = nullptr;
    KilnResult (*hit_status)(uint64_t id, KilnHitStatus* out) = nullptr;
    KilnResult (*heal)(uint32_t e, int32_t amount, int32_t* healed) = nullptr;
};

// At load (kiln_plugin_main): registers creatureState with the Gate when the core has one (else everything below is a no-op).
void boot(const KilnApi* api, KilnOwner owner, const CombatSide& side);
void ready();
bool registered();
// At on_ready, before the game runs (since 0.2.0-dev.32.16): whether the build's keen::ecs::NetworkHealth matches Kiln's
// view (cstate::NetworkHealth). Until then, and on a build where it differs, a joined client's replicated health reads
// answer KILN_ERR_UNAVAILABLE; nothing else changes.
void set_network_health(bool matches);
// kiln.combat's Pre: pending damage / kill actions and the old API's hits answered
void pre(uint64_t step);
// a new server world: nothing pending, no Gate layer or row, no god-mode hold of the last one
void world_reset();

// The old APIs' journal (the *_by members): the field's kind-local index, its value now, and the note of a write made.
uint32_t field_index(const char* name);
bool value(uint32_t e, uint32_t field, KilnGateKey* key, KilnContentValue* out);
void note_value(KilnOwner owner, uint32_t field, const KilnGateKey& key, const KilnContentValue& before,
                const KilnContentValue& after, const char* source);
// an old API's hit (damage() with its caller's owner) and heal, counted as noted actions
void note_hit(KilnOwner owner, uint64_t id, uint32_t target, bool kill, int32_t amount, const char* source);
void note_heal(KilnOwner owner, uint32_t e, int32_t amount, int32_t healed, int32_t health, const char* source);
void note_shroud(KilnOwner owner, uint32_t e, const KilnShroudTimeGain& gain);
void note_shroud_change(KilnOwner owner, uint32_t e, int32_t before, int32_t after, const char* source);
// Combat.SetInvulnerable: the holder's Gate pin (session only), taken and released with its god-mode entry
void god_hold(KilnOwner owner, uint32_t e, bool on);
void owner_released(KilnOwner owner);

}  // namespace kc::gatebind
