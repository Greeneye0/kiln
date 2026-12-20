// SPDX-License-Identifier: MIT
// gate: binder creatureState (reflected facts for the qualified inline hit
// seam)
#pragma once
#include "combat_internal.h"
#include "kiln_game_enum.hpp"
#include "reflected_view.h"
#include "services/kiln_combat.h"
#include <algorithm>
#include <array>
#include <climits>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <utility>
namespace kc::inlinehit {
enum Field {
    Attacker,
    Source,
    Target,
    Part,
    Amount,
    Stamina,
    Flags,
    Types,
    Attacks,
    Weapon,
    Program,
    Impact,
    Reaction,
    Faction,
    Position,
    From,
    Kind,
    WeaponEntity,
    FieldCount
};
struct Layout {
    uint32_t bytes = 0;
    std::array<uint64_t, FieldCount> at{};
    uint64_t handles = 0, item = 0, destructible_health = 0;
    uint32_t blocked = 0, parried = 0, destructible_bytes = 0;
    bool ok = false;
    std::string why;
};
// Names and read widths in Field order. Of these 18, HitCandidate declares just candidateType and
// propagatedFromEntityId. HitEvent declares 11 and BaseHitEvent declares the other five.
inline constexpr const char *kNames[FieldCount] = {
    "rootSourceId",  "sourceId",       "rootTargetId",   "targetId",  "healthChange",
    "staminaChange", "flags",          "damageTypes",    "attackCategory", "weaponCategory",
    "programId",     "impactId",       "hitReaction",    "targetFaction",  "position",
    "propagatedFromEntityId",          "candidateType",  "weaponPideId"};
inline constexpr uint32_t kWidths[FieldCount] = {4, 4, 4, 4, 4, 4, 4, 2, 1, 4, 4, 4, 2, 1, 12, 4, 1, 4};

// reflected_field finds the first declaration. Before allowing writes, check the complete chain for a second
// declaration or another member occupying any of our bytes. A base's offsets start at zero in the derived record,
// but must also fit the base itself. The eight captures alone cannot detect e.g. a shadowed staminaChange.
inline bool check_members(const KilnTypesApi *types, Layout &l) {
    constexpr std::string_view record = "keen::ecs::HitCandidate";
    const auto *t = types->type_by_name({record.data(), record.size()});
    std::array<bool, FieldCount> seen{};
    uint32_t limit = l.bytes;
    for (unsigned depth = 0; t; ++depth) {
        KilnTypeInfo owner{};
        owner.size = sizeof owner;
        if (depth >= 16 || types->type_info(t, &owner) != KILN_OK || owner.kind != KILN_TYPE_STRUCT ||
            !owner.type_size || owner.type_size > limit) {
            l.why = "HitCandidate has an invalid base class layout";
            return false;
        }
        limit = owner.type_size;
        for (uint32_t i = 0; i < owner.field_count; ++i) {
            KilnTypeField f{};
            if (types->type_field(t, i, &f) != KILN_OK || !f.name.ptr || !f.name.len) {
                l.why = "HitCandidate has an unreadable field in its class hierarchy";
                return false;
            }
            const std::string_view name(f.name.ptr, f.name.len);
            KilnTypeInfo ft{};
            ft.size = sizeof ft;
            if (types->type_info(f.type, &ft) != KILN_OK || !ft.type_size || f.offset > limit ||
                ft.type_size > limit - f.offset) {
                l.why = "HitCandidate." + std::string(name) + " does not fit its declaring class";
                return false;
            }
            for (size_t j = 0; j < FieldCount; ++j) {
                if (name == kNames[j]) {
                    if (seen[j] || f.offset != l.at[j] || ft.type_size != kWidths[j]) {
                        l.why = "HitCandidate." + std::string(name) + " has ambiguous reflection";
                        return false;
                    }
                    seen[j] = true;
                } else if (f.offset < l.at[j] + kWidths[j] && l.at[j] < f.offset + ft.type_size) {
                    l.why = std::string("HitCandidate.") + kNames[j] + " overlaps " + std::string(name);
                    return false;
                }
            }
        }
        t = owner.inner;
    }
    for (size_t j = 0; j < FieldCount; ++j)
        if (!seen[j]) {
            l.why = std::string("HitCandidate.") + kNames[j] + " is missing from its class hierarchy";
            return false;
        }
    return true;
}

inline Layout resolve(const KilnTypesApi *types, uint32_t qualified_size) {
    Layout l;
    constexpr auto candidate = "keen::ecs::HitCandidate";
    l.bytes = kiln::game_enum::type_size(types, candidate);
    if (!l.bytes || l.bytes != qualified_size) {
        l.why = "HitCandidate size does not match the qualified hit hook";
        return l;
    }
    auto field = [&](const char *type, const char *name, uint32_t width, uint64_t &at, bool bases = false) {
        const auto size = kiln::game_enum::type_size(types, type);
        uint32_t found = 0;
        const std::string what = std::string(type) + "." + name;
        if (bases) {
            int64_t offset = -1;
            if (!kc::reflected_field(types, type, name, &offset, &found)) {
                l.why = what + " is missing from the record and its base classes";
                return false;
            }
            at = static_cast<uint64_t>(offset);
        } else if (!kiln::game_enum::field(types, type, name, &at, &found)) {
            l.why = what + " is missing from the component's own fields";
            return false;
        }
        if (found != width) {
            l.why = what + " is " + std::to_string(found) + " bytes on this build, but Kiln reads " + std::to_string(width);
            return false;
        }
        if (at > size || size - at < width) {
            l.why = what + " is not inside the " + std::to_string(size) + "-byte record";
            return false;
        }
        return true;
    };
    for (size_t i = 0; i < FieldCount; ++i)
        if (!field(candidate, kNames[i], kWidths[i], l.at[i], true))
            return l;
    if (!check_members(types, l) || !field("keen::ecs::CombatFlags", "handleHits", 1, l.handles) ||
        !field("keen::ecs::ItemState", "itemId", 4, l.item) ||
        !field("keen::ecs::Destructible", "maxHealth", 2, l.destructible_health))
        return l;
    l.destructible_bytes = kiln::game_enum::type_size(types, "keen::ecs::Destructible");
    l.blocked = static_cast<uint32_t>(kiln::game_enum::bit(types, "keen::ecs::HitEventFlags", "WasBlocked"));
    l.parried = static_cast<uint32_t>(kiln::game_enum::bit(types, "keen::ecs::HitEventFlags", "WasParried"));
    if (!l.blocked || !l.parried || l.blocked == l.parried) {
        l.why = "HitEventFlags must have distinct WasBlocked and WasParried bits";
        return l;
    }
    l.ok = true;
    return l;
}
// The offsets the qualified hit hooks read themselves (sigdb combat/hit.*: static captures of the game's own code, the
// same on every build Kiln has a record of: root_source 0x90, target 0x94, flags 0x98, root_target 0xA0, source 0xA4,
// health_change 0xBC, impact 0xD4, kind 0x144); -1 = not captured.
inline std::string hex(uint64_t v) {
    char text[24];
    std::snprintf(text, sizeof text, "+0x%llx", static_cast<unsigned long long>(v));
    return text;
}
// Whether the reflected layout puts those eight fields where the hooks read them: two independent sources (the game's
// reflection, the game's code) must agree before a callback sees or changes a hit. False turns the layout off, with why.
inline bool agrees(Layout &l, const HitOffsets &c) {
    if (!l.ok) return false;
    const std::pair<Field, int64_t> pairs[] = {{Attacker, c.root_source}, {Source, c.source},     {Target, c.root_target},
                                               {Part, c.target},          {Amount, c.health_change}, {Flags, c.flags},
                                               {Impact, c.impact},        {Kind, c.kind}};
    for (const auto &[f, offset] : pairs)
        if (offset < 0 || l.at[f] != static_cast<uint64_t>(offset)) {
            l.ok = false;
            l.why = std::string("reflected hit fields disagree with the qualified hook captures (HitCandidate.") +
                    kNames[f] + " " + hex(l.at[f]) + ", captured " +
                    (offset < 0 ? std::string("none") : hex(static_cast<uint64_t>(offset))) + ")";
            return false;
        }
    return true;
}
template <class T> inline T read(const uint8_t *bytes, uint64_t at) {
    T out{};
    std::memcpy(&out, bytes + at, sizeof out);
    return out;
}
inline int32_t negated(int32_t value) {
    return static_cast<int32_t>(std::clamp<int64_t>(-static_cast<int64_t>(value), -INT32_MAX, INT32_MAX));
}
inline KilnInlineHit facts(const Layout &l, const uint8_t *record) {
    KilnInlineHit h{};
    h.size = sizeof h;
    h.attacker = read<uint32_t>(record, l.at[Attacker]);
    h.source = read<uint32_t>(record, l.at[Source]);
    h.part = read<uint32_t>(record, l.at[Part]);
    h.target = read<uint32_t>(record, l.at[Target]);
    if (!h.target)
        h.target = h.part;
    h.flags = read<uint32_t>(record, l.at[Flags]);
    h.amount = (h.flags & (l.blocked | l.parried)) ? 0 : negated(read<int32_t>(record, l.at[Amount]));
    h.stamina = negated(read<int32_t>(record, l.at[Stamina]));
    h.damage_types = read<uint16_t>(record, l.at[Types]);
    h.attacks = record[l.at[Attacks]];
    h.weapon_category = read<uint32_t>(record, l.at[Weapon]);
    h.program = read<uint32_t>(record, l.at[Program]);
    h.impact = read<uint32_t>(record, l.at[Impact]);
    h.reaction = read<uint16_t>(record, l.at[Reaction]);
    h.target_faction = record[l.at[Faction]];
    h.health_before = -1;
    const auto at = l.at[Position];
    h.position = {read<float>(record, at), read<float>(record, at + 4), read<float>(record, at + 8)};
    std::memcpy(h.display_name, "Entity hit", 11);
    return h;
}
inline void changed(const Layout &l, const KilnInlineHitChange &change, uint8_t *record) {
    if (!(read<uint32_t>(record, l.at[Flags]) & (l.blocked | l.parried))) {
        const auto v = negated(change.amount);
        std::memcpy(record + l.at[Amount], &v, 4);
    }
    const auto stamina = negated(change.stamina);
    std::memcpy(record + l.at[Stamina], &stamina, 4);
    std::memcpy(record + l.at[Reaction], &change.reaction, 2);
}
} // namespace kc::inlinehit
