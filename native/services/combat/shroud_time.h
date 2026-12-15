// SPDX-License-Identifier: MIT
// gate: binder creatureState (attributes.shroudTime). Optional 6th Attributes pair (KILN_ATTR_SHROUD_TIME) and checked
// server-Post restore. Actions only in Gate (never reverted on mod unload, never a generic Gate hold).
#pragma once
#include "attr_table.h"
#include "services/kiln_combat.h"
#include "services/kiln_window_clock.h"
#include <array>

namespace kc::shroud {
constexpr uint32_t kind = KILN_ATTR_SHROUD_TIME;  // optional 6th pair, outside required attr::kKinds

// Normalized fog classification (mapped from reflected keen::FogType in combat.cpp; never relies on raw game enum numbers).
enum Fog : uint8_t { FogNone = 0, FogTemp = 1, FogDangerous = 2, FogDeath = 3, FogUnknown = 0xff };

template<class T, size_t N>
bool distinct(std::array<T, N> values) {
    std::sort(values.begin(), values.end());
    return std::adjacent_find(values.begin(), values.end()) == values.end();
}

// Qualify the whole FogResistance computation against the reflected AttributeOps layout. An unknown group, changed
// formula or different registry disables only Shroud time, leaving the five core pairs and kiln.attributes untouched.
template<class Lookup, class Component>
bool qualify(const std::vector<attr::Group>& groups, const attr::Layout& layout, attr::Pair* out, Lookup maps, Component component) {
    if (!layout.shroud_ops_known || layout.op_load > 0xFFFFu || layout.op_clamp > 0xFFFFu || layout.op_push > 0xFFFFu ||
        layout.op_sub > 0xFFFFu || layout.op_add > 0xFFFFu || layout.op_max > 0xFFFFu ||
        !distinct(std::array{layout.op_load, layout.op_clamp, layout.op_push, layout.op_sub, layout.op_add, layout.op_max}))
        return false;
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
    auto cmd = [](uint32_t op, uint32_t arg) { return (op << 16) | (arg & 0xFFFFu); };
    const std::vector<uint32_t> want_cur = {
        cmd(layout.op_load, 0), cmd(layout.op_load, 2), cmd(layout.op_load, 1), cmd(layout.op_clamp, 0xFFFFu)
    };
    const std::vector<uint32_t> want_max = {
        cmd(layout.op_push, 0xFFFFu), 60u, cmd(layout.op_load, 4), cmd(layout.op_load, 3), cmd(layout.op_load, 5),
        cmd(layout.op_sub, 0xFFFFu), cmd(layout.op_add, 0xFFFFu), cmd(layout.op_max, 0xFFFFu)
    };
    if (!fog || !fog->exact_structure || fog->type != attr::kTypeSint32 || p.attrs.size() != std::size(names) ||
        fog->formulas.size() != std::size(names) || fog->first_formula != want_cur || p.max_formula != want_max)
        return false;
    for (size_t i = 0; i < p.attrs.size(); ++i) {
        const auto& a = p.attrs[i];
        if (a.name != names[i] || !a.id || (i >= 2 && !fog->formulas[i].empty()) || !maps(a.id, p.root_id, i)) return false;
        for (size_t j = 0; j < i; ++j) if (p.attrs[j].id == a.id) return false;
    }
    if (!component(p)) return false;
    *out = std::move(p);
    return true;
}

// Verify the live six slots agree with the qualified effective-maximum formula max(60, FlameBase + (MaxAdder - MaxSubstract))
// without 32-bit signed overflow, and have non-negative ordered bounds.
inline bool slots_valid(const std::array<int32_t, 6>& slots) {
    const auto [current, maximum, minimum, adder, base, fatigue] = slots;
    const int64_t bonus = int64_t(adder) - fatigue;
    const int64_t total = int64_t(base) + bonus;
    return minimum >= 0 && minimum <= maximum && current >= minimum && bonus >= INT32_MIN && bonus <= INT32_MAX &&
           total >= INT32_MIN && total <= INT32_MAX && maximum == std::max<int64_t>(60, total);
}

struct WritePlan {
    bool valid = false;
    bool write = false;
    int32_t want = 0;
};

// Plan a regular Attributes Set or Add on FogResistance (whole seconds).
// Refuses invalid live bounds without writing. A positive or zero relative Add on a full or over-cap timer
// (current >= maximum, e.g. after removing gear or taking Shroud Fatigue) performs no write so the timer never decreases.
inline WritePlan plan_write(const std::array<int32_t, 6>& slots, int32_t value, bool relative) {
    if (!slots_valid(slots)) return {};
    const int32_t current = slots[0], maximum = slots[1], minimum = slots[2];
    if (relative && (value == 0 || (value > 0 && current >= maximum))) return {true, false, current};
    const int64_t raw = relative ? int64_t(current) + value : value;
    const auto want = static_cast<int32_t>(std::clamp<int64_t>(raw, minimum, maximum));
    return {true, want != current, want};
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
    uint8_t fog = FogUnknown;
};

inline uint32_t eligible(const State& s, uint32_t areas) {
    if (!s.alive) return KILN_SHROUD_DEAD;
    if (s.fog == FogDeath) return KILN_SHROUD_DEATH_FOG;
    if (s.fog > FogDeath || s.underwater || s.in_fog != (s.fog == FogDangerous) || (s.safe && s.fog == FogDangerous))
        return KILN_SHROUD_UNKNOWN_FOG;
    if (!(areas & (s.fog == FogDangerous ? KILN_SHROUD_DANGEROUS : KILN_SHROUD_OUTSIDE))) return KILN_SHROUD_AREA_DENIED;
    const int32_t current = s.slots[0], maximum = s.slots[1];
    if (current <= 0) return KILN_SHROUD_EXPIRED;
    if (!slots_valid(s.slots)) return KILN_SHROUD_INVALID_RANGE;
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
