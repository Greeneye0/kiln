// SPDX-License-Identifier: MIT
// gate: binder creatureState (attributes.shroudTime). One positive action, never a hold or a generic writable pair.
#pragma once
#include "attr_table.h"
#include "services/kiln_combat.h"
#include "services/kiln_window_clock.h"
#include <array>

namespace kc::shroud {
constexpr uint32_t kind = 6;  // private lookup by the Gate reader only, outside attr::kKinds

// Qualify the whole computation. An unknown group, changed command or different registry disables only this operation.
template<class Lookup, class Component>
bool qualify(const std::vector<attr::Group>& groups, const attr::Layout& layout, attr::Pair* out, Lookup maps, Component component) {
    attr::Pair p;
    std::string why;
    if (!attr::resolve_pair(groups, {kind, "FogResistance"}, layout, &p, &why) || !p.game_clamp) return false;
    constexpr const char* names[] = {"FogResistance", "FogResistance_Max", "FogResistance_Min", "FogResistance_MaxAdder",
                                     "FogResistance_MaxFlameBase", "FogResistance_MaxSubstract"};
    const attr::Group* fog = nullptr;
    for (const auto& g : groups) {
        if (g.attrs.empty() || g.root_name() != p.root) continue;
        if (fog) return false;
        fog = &g;
    }
    if (!fog || !fog->exact_structure || fog->type != attr::kTypeSint32 || p.attrs.size() != std::size(names) ||
        fog->formulas.size() != std::size(names) ||
        fog->first_formula != std::vector<uint32_t>{0x20000, 0x20002, 0x20001, 0xcffff} ||
        p.max_formula != std::vector<uint32_t>{0x5ffff, 60, 0x20004, 0x20003, 0x20005, 0x7ffff, 0x6ffff, 0xfffff}) return false;
    for (size_t i = 0; i < p.attrs.size(); ++i) {
        const auto& a = p.attrs[i];
        if (a.name != names[i] || !a.id || (i >= 2 && !fog->formulas[i].empty()) || !maps(a.id, p.root_id, i)) return false;
        for (size_t j = 0; j < i; ++j) if (p.attrs[j].id == a.id) return false;
    }
    if (!component(p)) return false;
    *out = std::move(p);
    return true;
}

inline bool post(const KilnWindowStateV1& state, uint32_t thread) {
    return state.size >= sizeof state && state.phase == KILN_WINDOW_POST && kiln_window_world_safe(&state, thread);
}

inline bool same(const KilnPlayerInputSession& expected, const KilnPlayerInputSession& actual) {
    return expected.entity && expected.connection && expected.world_session && expected.entity == actual.entity &&
           expected.world_session == actual.world_session && expected.joined_step == actual.joined_step &&
           expected.connection == actual.connection && expected.peer == actual.peer;
}

struct State {
    std::array<int32_t, 6> slots{};  // current, maximum, minimum, adder, flame base, fatigue
    bool alive = false, underwater = false, safe = false, in_fog = false;
    uint8_t fog = 0xff;
};

inline uint32_t eligible(const State& s, uint32_t areas) {
    if (!s.alive) return KILN_SHROUD_DEAD;
    if (s.fog == 3) return KILN_SHROUD_DEATH_FOG;
    if (s.fog > 3 || s.underwater || s.in_fog != (s.fog == 2) || (s.safe && s.fog == 2)) return KILN_SHROUD_UNKNOWN_FOG;
    if (!(areas & (s.fog == 2 ? KILN_SHROUD_DANGEROUS : KILN_SHROUD_OUTSIDE))) return KILN_SHROUD_AREA_DENIED;
    const auto [current, maximum, minimum, adder, base, fatigue] = s.slots;
    if (current <= 0) return KILN_SHROUD_EXPIRED;
    const int64_t bonus = int64_t(adder) - fatigue;
    const int64_t total = base + bonus;
    if (minimum < 0 || minimum > maximum || current < minimum || bonus < INT32_MIN || bonus > INT32_MAX ||
        total < INT32_MIN || total > INT32_MAX || maximum != std::max<int64_t>(60, total)) return KILN_SHROUD_INVALID_RANGE;
    return current >= maximum ? KILN_SHROUD_FULL : KILN_SHROUD_APPLIED;
}

// read() checks the same session and the live component each time. Never retry once add() has been called.
// A confirmed gain requires that the entire second observation agrees, including the unchanged cap and modifiers.
template<class Read, class Add>
KilnShroudTimeGain restore(int32_t seconds, uint32_t areas, Read read, Add add) {
    KilnShroudTimeGain out{};
    out.size = sizeof out;
    auto finish = [&](uint32_t reason) { out.outcome = reason; return out; };
    if (seconds <= 0) return finish(KILN_SHROUD_INVALID_AMOUNT);
    if (!areas || (areas & ~(KILN_SHROUD_DANGEROUS | KILN_SHROUD_OUTSIDE))) return finish(KILN_SHROUD_AREA_DENIED);
    State now;
    if (const uint32_t reason = read(now); reason != KILN_SHROUD_APPLIED) return finish(reason);
    out.before = out.after = now.slots[0];
    out.maximum = now.slots[1];
    if (const auto reason = eligible(now, areas); reason != KILN_SHROUD_APPLIED) return finish(reason);
    const auto grant = static_cast<int32_t>(std::min<int64_t>(seconds, int64_t(out.maximum) - out.before));
    out.after = 0;
    State after;
    if (!add(grant) || read(after) != KILN_SHROUD_APPLIED) return finish(KILN_SHROUD_INDETERMINATE);
    out.after = after.slots[0];
    const int64_t gained = int64_t(out.after) - out.before;
    if (gained <= 0 || gained > grant || !std::equal(now.slots.begin() + 1, now.slots.end(), after.slots.begin() + 1) ||
        !after.alive || after.underwater || after.safe != now.safe || after.in_fog != now.in_fog || after.fog != now.fog)
        return finish(KILN_SHROUD_INDETERMINATE);
    out.applied_seconds = static_cast<int32_t>(gained);
    return finish(KILN_SHROUD_APPLIED);
}
}  // namespace kc::shroud
