// SPDX-License-Identifier: MIT
// kiln.combat's reflected layouts (since 0.2.0-dev.32.16): what kiln.combat writes or tests that the build's reflection
// (kiln.types) describes, read once at on_ready (before the game runs): Kiln's WorldTransform view, the two transforms a
// damage request writes into its HitCandidate, and the HitEventFlags bits it sets or reports. A name the build lacks
// turns off only what needs it (transform reads, damage requests, one flag bit), never the hit hooks; nothing falls back
// to a compiled value. Header-only so the host test (tests/reflected_test.cpp) runs it over a fake kiln.types.
#pragma once
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>

#include "combat_internal.h"
#include "factions.h"
#include "kiln_game_enum.hpp"
#include "reflected_view.h"
#include "services/kiln_types.h"

namespace kc {

// Kiln's WorldTransform (combat_internal.h) against keen::WorldTransform and keen::Quaternion: size, every field Kiln
// reads or writes, and their sizes. False with the reason when one differs or is missing.
inline bool check_transform_layout(const KilnTypesApi* T, std::string* why) {
    if (!T) return *why = "kiln.types is not available", false;
    if (kiln::game_enum::type_size(T, "keen::WorldTransform") != sizeof(WorldTransform))
        return *why = "keen::WorldTransform is not the size of Kiln's view of it", false;
    struct Want {
        const char* type;
        const char* field;
        size_t offset, size;
    };
    const Want want[] = {
        {"keen::WorldTransform", "position", offsetof(WorldTransform, pos), sizeof(WorldTransform::pos)},
        {"keen::WorldTransform", "orientation", offsetof(WorldTransform, rot), sizeof(Quat)},
        {"keen::WorldTransform", "scale", offsetof(WorldTransform, scale), sizeof(WorldTransform::scale)},
        {"keen::Quaternion", "x", offsetof(Quat, x), sizeof(float)},
        {"keen::Quaternion", "y", offsetof(Quat, y), sizeof(float)},
        {"keen::Quaternion", "z", offsetof(Quat, z), sizeof(float)},
        {"keen::Quaternion", "w", offsetof(Quat, w), sizeof(float)},
    };
    for (const Want& w : want) {
        int64_t off = -1;
        uint32_t size = 0;
        if (!reflected_field(T, w.type, w.field, &off, &size) || off != static_cast<int64_t>(w.offset) || size != w.size)
            return *why = std::string(w.type) + "." + w.field + " is not where Kiln reads it", false;
    }
    return true;
}

// What a damage request (damage(), Combat.Damage / Kill) writes into its record besides HitFields: the HitCandidate's two
// transforms. ok false: damage() refuses alone.
struct DamageLayout {
    int64_t target_transform = -1, source_transform = -1;
    bool ok = false;
};

// The HitCandidate's targetTransform and sourceTransform: WorldTransforms (Kiln's view matching, transform_ok) inside the
// captured record size.
inline DamageLayout check_damage_layout(const KilnTypesApi* T, bool transform_ok, int64_t record_size, std::string* why) {
    DamageLayout out;
    if (!transform_ok) return *why = "Kiln's view of keen::WorldTransform does not match this build", out;
    int64_t target = -1, source = -1;
    uint32_t ts = 0, ss = 0;
    if (!reflected_field(T, "keen::ecs::HitCandidate", "targetTransform", &target, &ts) ||
        !reflected_field(T, "keen::ecs::HitCandidate", "sourceTransform", &source, &ss))
        return *why = "keen::ecs::HitCandidate has no targetTransform / sourceTransform on this build", out;
    const auto fits = [record_size](int64_t off, uint32_t n) {
        return off >= 0 && n == sizeof(WorldTransform) && record_size >= n && off <= record_size - static_cast<int64_t>(n);
    };
    if (!fits(target, ts) || !fits(source, ss))
        return *why = "the HitCandidate's transforms are not WorldTransforms inside the hit record", out;
    out.target_transform = target, out.source_transform = source, out.ok = true;
    return out;
}

// The two materials the game picks a hit's sound and sparks by (BaseHitEvent.materialA: what hit, materialB: what was
// hit), keen::MaterialFeedbackId words in the hit record, which applyHitToEntity copies into the HitEvent clients get.
// Since 0.2.0-dev.33.28. ok false: neither is read nor written (the events carry 0).
struct MaterialLayout {
    int64_t a = -1, b = -1;
    bool ok = false;
};
inline MaterialLayout check_material_layout(const KilnTypesApi* T, int64_t record_size, std::string* why) {
    MaterialLayout out;
    if (!T) return *why = "kiln.types is not available", out;
    int64_t at[2] = {-1, -1};
    const char* name[2] = {"materialA", "materialB"};
    for (int i = 0; i < 2; ++i) {
        uint32_t size = 0;
        if (!reflected_field(T, "keen::ecs::HitCandidate", name[i], &at[i], &size) || size != sizeof(uint32_t) || at[i] < 0 ||
            at[i] > record_size - static_cast<int64_t>(sizeof(uint32_t)))
            return *why = std::string("keen::ecs::HitCandidate.") + name[i] + " is not a 4-byte word of the hit record on this build", out;
    }
    out.a = at[0], out.b = at[1], out.ok = true;
    return out;
}
inline void read_materials(const uint8_t* rec, const MaterialLayout& m, uint32_t* a, uint32_t* b) {
    *a = *b = 0;
    if (!m.ok) return;
    std::memcpy(a, rec + m.a, sizeof *a);
    std::memcpy(b, rec + m.b, sizeof *b);
}
// Writes what a listener changed, each side for itself: `was_a` and `was_b` are what its event said. The hits of one impact
// share one event (the leader's), and each may have struck another part: a side nobody changed keeps the hit's own material.
// True when the record changed.
inline bool write_materials(uint8_t* rec, const MaterialLayout& m, uint32_t was_a, uint32_t was_b, uint32_t a, uint32_t b) {
    if (!m.ok) return false;
    uint32_t now_a = 0, now_b = 0;
    read_materials(rec, m, &now_a, &now_b);
    const bool write_a = a != was_a && a != now_a, write_b = b != was_b && b != now_b;
    if (write_a) std::memcpy(rec + m.a, &a, sizeof a);
    if (write_b) std::memcpy(rec + m.b, &b, sizeof b);
    return write_a || write_b;
}

// The keen::ecs::HitEventFlags bits Kiln sets or tests, by name; 0 = the name is not on this build.
inline HitBits hit_bits(const KilnTypesApi* T) {
    HitBits b;
    b.killing_blow = static_cast<uint32_t>(kiln::game_enum::bit(T, "keen::ecs::HitEventFlags", "WasKillingBlow"));
    b.healing = static_cast<uint32_t>(kiln::game_enum::bit(T, "keen::ecs::HitEventFlags", "WasHealing"));
    b.force_interrupt = static_cast<uint32_t>(kiln::game_enum::bit(T, "keen::ecs::HitEventFlags", "ForceInterrupt"));
    return b;
}

// Whether a damage request can be written on this build: the record's transforms, and the flag bits this request sets
// (a heal needs WasHealing, a forced interrupt ForceInterrupt). Other requests do not need the bits they do not set.
inline bool damage_writable(const DamageLayout& dl, const HitBits& b, bool heal, bool force_interrupt) {
    return dl.ok && (!heal || b.healing) && (!force_interrupt || b.force_interrupt);
}

// keen::ecs::EntityDiedEvent, as the deaths program reads it from its events-in queue (engine.cpp walk_died_queue): the
// record size and deadEntityId (an EntityId, 4 bytes, inside the record). max_rec: the bytes of records one queue block
// holds ((1 << evq.block_shift) - 8; the walk never reads a record past its block's end). False with the reason when one
// is missing or the record does not fit a block.
inline bool died_layout(const KilnTypesApi* T, int64_t max_rec, int64_t* rec, int64_t* entity, std::string* why) {
    if (!T) return *why = "kiln.types is not available", false;
    const int64_t size = kiln::game_enum::type_size(T, "keen::ecs::EntityDiedEvent");
    int64_t at = -1;
    uint32_t n = 0;
    if (size <= 0 || !reflected_field(T, "keen::ecs::EntityDiedEvent", "deadEntityId", &at, &n))
        return *why = "keen::ecs::EntityDiedEvent or its deadEntityId is not in kiln.types on this build", false;
    if (n != sizeof(uint32_t) || at < 0 || at > size - static_cast<int64_t>(n))
        return *why = "keen::ecs::EntityDiedEvent.deadEntityId is not an entity id inside the event", false;
    if (size > max_rec)
        return *why = "keen::ecs::EntityDiedEvent is larger than a queue block of the deaths program holds", false;
    *rec = size, *entity = at;
    return true;
}

// keen::ecs::RevivedPlayerEvent, as the revives program reads it from its events-in queue (engine.cpp walk_revived_queue,
// since 0.2.0-dev.33.23): the record size, targetEntityId (the revived player) and sourceEntityId (the reviver), both
// entity ids inside the record. max_rec as died_layout's. False with the reason when one is missing or does not fit.
inline bool revived_layout(const KilnTypesApi* T, int64_t max_rec, int64_t* rec, int64_t* target, int64_t* source,
                           std::string* why) {
    if (!T) return *why = "kiln.types is not available", false;
    const char* type = "keen::ecs::RevivedPlayerEvent";
    const int64_t size = kiln::game_enum::type_size(T, type);
    int64_t t = -1, s = -1;
    uint32_t tn = 0, sn = 0;
    if (size <= 0 || !reflected_field(T, type, "targetEntityId", &t, &tn) || !reflected_field(T, type, "sourceEntityId", &s, &sn))
        return *why = "keen::ecs::RevivedPlayerEvent or its targetEntityId/sourceEntityId is not in kiln.types on this build", false;
    if (tn != sizeof(uint32_t) || sn != sizeof(uint32_t) || t < 0 || s < 0 || t > size - 4 || s > size - 4)
        return *why = "keen::ecs::RevivedPlayerEvent's entity ids are not entity ids inside the event", false;
    if (size > max_rec)
        return *why = "keen::ecs::RevivedPlayerEvent is larger than a queue block of the revives program holds", false;
    *rec = size, *target = t, *source = s;
    return true;
}

// One name of keen::FactionType: its number when it fits the Faction component's byte, else -1.
inline int32_t faction_value(const KilnTypesApi* T, const char* name) {
    const int64_t v = kiln::game_enum::value(T, "keen::FactionType", name);
    return v >= 0 && v <= 255 ? static_cast<int32_t>(v) : -1;
}

// keen::FactionType's numbers by name (factions.h).
inline Factions read_factions(const KilnTypesApi* T) {
    Factions f;
    f.player = faction_value(T, "Player");
    f.automated_player = faction_value(T, "AutomatedPlayer");
    f.player_ally = faction_value(T, "PlayerAlly");
    f.environment = faction_value(T, "Environment");
    f.hit_all = faction_value(T, "HitAll");
    f.hit_others = faction_value(T, "HitOthers");
    return f;
}

}  // namespace kc
