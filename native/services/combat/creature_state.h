// SPDX-License-Identifier: MIT
// gate: binder creatureState (the Gate's instance kind of one entity's live values; DESIGN 2.3, lane G7)
//
// The creatureState binder's portable half: the kind's descriptor and callbacks (kiln.internal.gate, ../../core/src/
// gate_internal.h) over an Ops table of the game side. kiln.combat (gate_binder.cpp) gives it the real Ops (its own
// health, attribute and god-mode code, kiln.creatures' per-entity values, kiln.npcai's rows); the host test (tests/creature_state_test.cpp) gives it fakes and runs it under the real Gate core.
//
// Rules (docs/kiln/services/gate.md "Binders"):
//  - writes and authoritative reads run on the server world's thread. Replica reads run on a joined client's world thread;
//    resolve_key may consult the world and player snapshots. format_key only prints (also under the turn lock);
//  - one KilnGateKey per entity: KILN_GATE_KEY_ENTITY, a = entity id, b = 0 ("the entity with this id now", what
//    Kiln.Gate's GateKey.Of(EntityId) sends; a live player resolves to the session stamp below), b = its
//    kiln.world generation (e:<id>.<generation>: gate:stale_key once the id names another entity), or b = a Kiln identity
//    stamp (what Kiln.Gate's GateKey.Of(EntityRef) sends: the ref's serial, e:<id>.<serial>; ../../core/src/entity_stamp.h):
//    the entity's only while it carries that stamp now (a player: the session in its slot; another entity: kiln.spawn's
//    SpawnTime or tracker serial), gate:stale_key once it does not (fix-entityref-key);
//  - ONCE, HOLD and REVERT write the absolute value the Gate composed; ARM and DISARM switch the inline hold of
//    invulnerable (kiln.combat's own hit path enforces it);
//  - kiln.creatures' owner layers (the old API, CreatureRef) are the old stack: the Gate writes one Kiln layer above
//    them, and drops it when the value the Gate writes is the one beneath it (a revert, a released hold);
//  - invulnerable: the Gate's state of an entity is forced on, forced off or none (the old holders of
//    Combat.SetInvulnerable decide); a write of the value the old holders give clears it.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "../../core/src/entity_stamp.h"
#include "../../core/src/gate_actions.h"
#include "../../core/src/gate_internal.h"
#include "../../core/src/gate_schema.g.h"
#include "services/kiln_combat.h"
#include "services/kiln_creatures.h"
#include "services/kiln_npcai.h"
#include "shroud_time.h"

namespace kc::cstate {

// What a field of the kind is (its schema name decides, never its index: the schema may add fields).
enum class F : uint8_t { Unknown, Health, HealthMax, Dead, Attr, Invulnerable, Creature, Relation };
struct FieldMap {
    F f = F::Unknown;
    uint32_t a = 0, b = 0;  // Attr: KILN_ATTR_*; Creature: KILN_CF_* and its index; Relation: the faction
    bool whole = true;      // an int / enum / bool field (else a float)
};

// The factions' names in the schema's order (keen::FactionType's values 0..15) and the relation names (KILN_REL_*).
inline constexpr const char* kFactions[] = {"environment", "hitAll", "fogger", "vukah", "scavenger", "wildlife", "wildBeast",
                                            "player", "automatedPlayer", "hitOthers", "skeleton", "playerAlly", "farmAnimal",
                                            "cyclops", "drak", "ancients"};
// resist.<name> -> kiln.creatures' DamageSusceptibility slot (Kiln.Creatures DamageKind)
struct Resist {
    const char* name;
    uint32_t slot;
};
inline constexpr Resist kResist[] = {{"physical", 1}, {"cut", 2},        {"pierce", 3},     {"blunt", 4},  {"wood", 5},
                                     {"stone", 6},    {"metal", 7},      {"poison", 8},     {"explosion", 9},
                                     {"skillShot", 10}, {"fire", 15},    {"shroud", 16},    {"ice", 17},   {"lightning", 18}};

inline FieldMap map_field(std::string_view n) {
    FieldMap m;
    if (n == "health") m.f = F::Health;
    else if (n == "healthMax") m.f = F::HealthMax;
    else if (n == "dead") m.f = F::Dead;
    else if (n == "attributes.stamina") m.f = F::Attr, m.a = KILN_ATTR_STAMINA;
    else if (n == "attributes.mana") m.f = F::Attr, m.a = KILN_ATTR_MANA;
    else if (n == "attributes.bodyHeat") m.f = F::Attr, m.a = KILN_ATTR_BODY_HEAT;
    else if (n == "attributes.oxygen") m.f = F::Attr, m.a = KILN_ATTR_OXYGEN;
    else if (n == "attributes.shroudTime") m.f = F::Attr, m.a = shroud::kind;
    else if (n == "invulnerable") m.f = F::Invulnerable;
    else if (n == "level") m.f = F::Creature, m.a = KILN_CF_LEVEL;
    else if (n == "faction") m.f = F::Creature, m.a = KILN_CF_FACTION;
    else if (n == "scale") m.f = F::Creature, m.a = KILN_CF_SCALE, m.whole = false;
    else if (n == "xpFactor") m.f = F::Creature, m.a = KILN_CF_XP, m.whole = false;
    else if (n == "speedFactor") m.f = F::Creature, m.a = KILN_CF_SPEED, m.whole = false;
    else if (n == "damageFactor") m.f = F::Creature, m.a = KILN_CF_DAMAGE, m.whole = false;
    else if (n == "loot.disabled") m.f = F::Creature, m.a = KILN_CF_LOOT_DISABLED;
    else if (n.substr(0, 7) == "resist.") {
        for (const Resist& r : kResist)
            if (n.substr(7) == r.name) m.f = F::Creature, m.a = KILN_CF_RESIST, m.b = r.slot, m.whole = false;
    } else if (n.substr(0, 10) == "relations.") {
        for (uint32_t i = 0; i < sizeof kFactions / sizeof kFactions[0]; ++i)
            if (n.substr(10) == kFactions[i]) m.f = F::Relation, m.a = i;
    }
    return m;
}

// Kiln's view of the client world's keen::ecs::NetworkHealth (health, healthMax). Since 0.2.0-dev.32.16 checked against
// the build's reflection at on_ready (combat.cpp, reflected_view.h check_view): a build where it differs reads no
// replicated health (gate_binder.cpp set_network_health).
struct NetworkHealth {
    uint32_t current, max;
};

// The game side (production: gate_binder.cpp; tests: fakes). Tick thread unless said otherwise.
struct Ops {
    void* user = nullptr;
    // the live generation of an entity; false: no such entity now. Any thread
    bool (*generation)(void* u, uint32_t e, uint32_t* gen) = nullptr;
    // the Kiln identity stamp the entity carries now in `place` (../../core/src/entity_stamp.h: kPlayers, kSpawn; what
    // Kiln.Api's EntityRef.Serial holds); false: none. Optional (none: a key with a stamp names nothing). Tick thread
    bool (*stamp)(void* u, uint32_t e, uint32_t place, uint64_t* out) = nullptr;
    // joined_entity: existence on a joined client for a bare text key (any thread).
    // replicated_health: the joined client's NetworkHealth after checking the key on the same client-world ref.
    bool (*joined_entity)(void* u, uint32_t e) = nullptr;
    KilnResult (*replicated_health)(void* u, const KilnGateKey& key, NetworkHealth* out) = nullptr;
    KilnResult (*health)(void* u, uint32_t e, KilnHealth* out) = nullptr;
    KilnResult (*set_health)(void* u, uint32_t e, int32_t value) = nullptr;
    // an attribute pair's current value by KILN_ATTR_* (NOT_FOUND: the entity has no such component)
    KilnResult (*attr_get)(void* u, uint32_t e, uint32_t kind, int32_t* out) = nullptr;
    KilnResult (*attr_set)(void* u, uint32_t e, uint32_t kind, int32_t value) = nullptr;
    // god mode: now (any holder or the Gate's state), by the old holders alone, and the Gate's state (-1 none, 0 off, 1 on)
    bool (*god_has)(void* u, uint32_t e) = nullptr;
    bool (*god_holders)(void* u, uint32_t e) = nullptr;
    void (*god_gate)(void* u, uint32_t e, int state) = nullptr;
    // whether owner's Gate pin of the entity is the one its Combat.SetInvulnerable took (gate_binder.cpp god_hold): the old
    // holder decides then; optional (none: every pin is the Gate's own)
    bool (*old_pin)(void* u, KilnOwner owner, uint32_t e) = nullptr;
    // kiln.creatures: the value now, the value beneath the Gate's layer, the Gate's layer set / dropped
    KilnResult (*cr_get)(void* u, uint32_t e, uint32_t field, uint32_t index, double* out) = nullptr;
    KilnResult (*cr_below)(void* u, uint32_t e, uint32_t field, uint32_t index, double* out) = nullptr;
    KilnResult (*cr_gate_set)(void* u, uint32_t e, uint32_t field, uint32_t index, double v) = nullptr;
    KilnResult (*cr_gate_clear)(void* u, uint32_t e, uint32_t field, uint32_t index) = nullptr;
    // kiln.npcai: the entity's relation toward a faction as its rows answer (KILN_REL_*), and the Gate's own row
    KilnResult (*rel_get)(void* u, uint32_t e, uint32_t faction, uint32_t* out) = nullptr;
    KilnResult (*rel_set)(void* u, uint32_t e, uint32_t faction, uint32_t rel) = nullptr;
    // kiln.combat's hits and heals (the damage / kill / heal actions): a queued hit's id, its state, a silent heal
    KilnResult (*damage)(void* u, KilnOwner owner, const KilnDamageRequest* req, uint64_t* id) = nullptr;
    KilnResult (*hit_status)(void* u, uint64_t id, KilnHitStatus* out) = nullptr;
    KilnResult (*heal)(void* u, uint32_t e, int32_t amount, int32_t* healed) = nullptr;
};

inline KilnContentValue v_int(int64_t i) {
    KilnContentValue v{};
    v.type = KILN_CV_INT, v.i = i, v.f = static_cast<double>(i);
    return v;
}
inline KilnContentValue v_float(double f) {
    KilnContentValue v{};
    v.type = KILN_CV_FLOAT, v.f = f, v.i = static_cast<int64_t>(f);
    return v;
}
inline KilnContentValue v_bool(bool b) {
    KilnContentValue v{};
    v.type = KILN_CV_BOOL, v.i = b ? 1 : 0, v.f = b ? 1.0 : 0.0;
    return v;
}
inline double as_double(const KilnContentValue& v) {
    return v.type == KILN_CV_FLOAT || v.type == KILN_CV_TIME ? v.f : static_cast<double>(v.i);
}
inline int64_t as_int(const KilnContentValue& v) {
    return v.type == KILN_CV_FLOAT || v.type == KILN_CV_TIME ? static_cast<int64_t>(std::llround(v.f)) : v.i;
}

// whole numbers exactly; a float as the game keeps it (f32: a relative 1e-6)
inline bool same(const KilnContentValue& a, const KilnContentValue& b, bool whole) {
    if (whole) return as_int(a) == as_int(b);
    const double x = as_double(a), y = as_double(b);
    return std::fabs(x - y) <= 1e-6 * std::max(1.0, std::max(std::fabs(x), std::fabs(y)));
}

inline void refuse(KilnGateResult* out, const std::string& why) {
    out->outcome = KILN_GATE_REFUSED;
    std::snprintf(out->reason, sizeof out->reason, "%s", why.c_str());
}

// The creatureState kind: its descriptor, its field map and its callbacks.
class Binder {
public:
    explicit Binder(const Ops& ops) : ops_(ops) {
        using namespace kiln::gate::schema;
        fields_.assign(kCreatureStateFields, kCreatureStateFields + kCreatureStateFieldCount);
        for (KilnGateFieldDesc& d : fields_) {
            const FieldMap m = map_field(std::string_view(d.name.ptr, d.name.len));
            if (ops_.replicated_health && (m.f == F::Health || m.f == F::HealthMax)) d.flags |= KILN_GATE_FIELD_READ_REPLICA;
            maps_.push_back(m);
        }
        desc_.size = sizeof desc_;
        desc_.space = KILN_GATE_SPACE_INST;
        desc_.registry = KilnStr{kCreatureStateRegistry, sizeof kCreatureStateRegistry - 1};
        desc_.fields = fields_.data();
        desc_.field_count = static_cast<uint32_t>(fields_.size());
        desc_.key_kind = kCreatureStateKey;
        desc_.world_kind = KILN_WORLD_SERVER;
        desc_.side = kCreatureStateSide;
        desc_.hold_point = KILN_GATE_POINT_PRE;
        desc_.flags = 0;
        desc_.user = this;
        desc_.resolve_key = &s_resolve_key;
        desc_.format_key = &s_format_key;
        desc_.key_alive = &s_key_alive;
        desc_.read = &s_read;
        desc_.read_replica = &s_read_replica;
        desc_.write = &s_write;
        desc_.action = &s_action;
        table_.on(kCreatureStateActDamage, &s_damage, this);
        table_.on(kCreatureStateActKill, &s_damage, this);
        table_.on(kCreatureStateActHeal, &s_heal, this);
    }
    kiln::gate::actions::Table& actions() { return table_; }

    // A pending hit (damage / kill) answered: called from kiln.combat's Pre on the tick thread with the Gate's internal
    // table. Returns how many were answered.
    size_t pump(const KilnGateInternalApi* gate, uint64_t step) {
        size_t n = 0;
        for (auto it = hits_.begin(); it != hits_.end();) {
            KilnHitStatus st{};
            st.size = sizeof st;
            const KilnResult rc = ops_.hit_status(ops_.user, it->id, &st);
            if (rc == KILN_OK && (st.state == KILN_HIT_QUEUED || st.state == KILN_HIT_HELD)) {
                ++it;
                continue;
            }
            const bool ok = rc == KILN_OK && st.state == KILN_HIT_APPLIED;
            char receipt[160];
            std::snprintf(receipt, sizeof receipt, "{\"healthBefore\":%d,\"healthAfter\":%d,\"killingBlow\":%s}", st.health_before,
                          st.health_after, st.killing_blow ? "true" : "false");
            table_.complete(gate, it->ticket, it->index, it->owner, it->key, step, ok ? KILN_GATE_APPLIED : KILN_GATE_DROPPED,
                            ok ? std::string_view(receipt) : std::string_view(""),
                            ok ? std::string_view("") : std::string_view("gate:dropped: the game did not apply the hit (canceled by a handler, "
                                                                        "the target invulnerable or gone, or skipped by the engine)"));
            it = hits_.erase(it);
            ++n;
        }
        // the old API's hits (Combat.Damage / Kill of a mod): counted per (action, mod) when they concluded, never journaled
        for (auto it = old_hits_.begin(); it != old_hits_.end();) {
            KilnHitStatus st{};
            st.size = sizeof st;
            const KilnResult rc = ops_.hit_status(ops_.user, it->id, &st);
            if (rc == KILN_OK && (st.state == KILN_HIT_QUEUED || st.state == KILN_HIT_HELD)) {
                ++it;
                continue;
            }
            const bool ok = rc == KILN_OK && st.state == KILN_HIT_APPLIED;
            char receipt[160];
            std::snprintf(receipt, sizeof receipt, "{\"healthBefore\":%d,\"healthAfter\":%d,\"killingBlow\":%s}", st.health_before,
                          st.health_after, st.killing_blow ? "true" : "false");
            table_.noted(it->owner, it->index, it->key, step, it->args, ok ? std::string_view(receipt) : std::string_view(""),
                         it->source, ok ? KILN_GATE_APPLIED : KILN_GATE_DROPPED, ok ? std::string_view("") : std::string_view("gate:dropped"));
            it = old_hits_.erase(it);
            ++n;
        }
        return n;
    }
    // An old API's hit (Combat.Damage / Kill: kiln.combat's damage() with the caller's owner): noted when it concludes.
    void note_hit(KilnOwner owner, uint64_t id, uint32_t target, bool kill, int32_t amount, const char* source) {
        KilnGateKey k{};
        if (!owner || !key_of(target, &k) || old_hits_.size() >= 4096) return;  // bounded: a flood of hits is counted up to 4,096 open
        OldHit h{id, kill ? kiln::gate::schema::kCreatureStateActKill : kiln::gate::schema::kCreatureStateActDamage, owner, k,
                 kill ? std::string("{}") : "{\"amount\":" + std::to_string(amount) + "}", source};
        old_hits_.push_back(std::move(h));
    }
    // An old API's heal (Combat.Heal), noted at once.
    void note_heal(KilnOwner owner, uint32_t e, int32_t amount, int32_t healed, int32_t health, uint64_t step, const char* source) {
        KilnGateKey k{};
        if (!owner || !key_of(e, &k)) return;
        table_.noted(owner, kiln::gate::schema::kCreatureStateActHeal, k, step, "{\"amount\":" + std::to_string(amount) + "}",
                     "{\"healed\":" + std::to_string(healed) + ",\"health\":" + std::to_string(health) + "}", source);
    }
    size_t pending_hits() const { return hits_.size(); }
    // a new server world: nothing of the last one is pending or layered any more
    void reset() {
        hits_.clear();
        old_hits_.clear();
        layers_.clear();
        stamps_.clear();
    }
    const KilnGateKindDesc& desc() const { return desc_; }
    // the kind-local index of a field by its schema name (UINT32_MAX: none)
    uint32_t index_of(std::string_view name) const {
        for (uint32_t i = 0; i < fields_.size(); ++i)
            if (std::string_view(fields_[i].name.ptr, fields_[i].name.len) == name) return i;
        return UINT32_MAX;
    }
    // a field the binder does not know yet (a schema newer than this code) refuses, never guesses
    const FieldMap& map(uint32_t i) const {
        static const FieldMap none;
        return i < maps_.size() ? maps_[i] : none;
    }
    // A player slot may be reused without an entity generation change. Resolve it to the current login.
    bool key_of(uint32_t e, KilnGateKey* out) const {
        uint32_t gen = 0;
        if (!e || !ops_.generation(ops_.user, e, &gen)) return false;
        *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, e, session_of(e)};
        return true;
    }
    // reads a field as the Gate sees it (also for front-ends' notes: before and after)
    KilnResult read(const KilnGateKey& key, uint32_t field, KilnContentValue* out) const {
        const FieldMap& m = map(field);
        const uint32_t e = static_cast<uint32_t>(key.a);
        switch (m.f) {
            case F::Health:
            case F::HealthMax:
            case F::Dead: {
                KilnHealth h{};
                h.size = sizeof h;
                if (KilnResult rc = ops_.health(ops_.user, e, &h); rc != KILN_OK) return rc;
                *out = m.f == F::Health ? v_int(h.current) : m.f == F::HealthMax ? v_int(h.max) : v_bool(h.dead != 0);
                return KILN_OK;
            }
            case F::Attr: {
                int32_t v = 0;
                if (KilnResult rc = ops_.attr_get(ops_.user, e, m.a, &v); rc != KILN_OK) return rc;
                *out = v_int(v);
                return KILN_OK;
            }
            case F::Invulnerable: *out = v_bool(ops_.god_has(ops_.user, e)); return KILN_OK;
            case F::Creature: {
                double v = 0;
                if (KilnResult rc = ops_.cr_get(ops_.user, e, m.a, m.b, &v); rc != KILN_OK) return rc;
                *out = m.a == KILN_CF_LOOT_DISABLED ? v_bool(v != 0) : m.whole ? v_int(static_cast<int64_t>(std::llround(v))) : v_float(v);
                return KILN_OK;
            }
            case F::Relation: {
                uint32_t r = 0;
                if (KilnResult rc = ops_.rel_get(ops_.user, e, m.a, &r); rc != KILN_OK) return rc;
                *out = v_int(r);
                return KILN_OK;
            }
            case F::Unknown: break;
        }
        return KILN_ERR_UNAVAILABLE;
    }

private:
    static Binder* self(void* u) { return static_cast<Binder*>(u); }
    uint64_t session_of(uint32_t e) const {
        uint64_t session = 0;
        if (e <= kiln::entitystamp::kMaxPlayerId && ops_.stamp &&
            ops_.stamp(ops_.user, e, kiln::entitystamp::kPlayers, &session)) return session;
        return 0;
    }

    // "e:4711.3" (the entity and its generation), "e:4711.<serial>" (the entity while it carries that Kiln identity stamp:
    // GateKey.Of(EntityRef)'s text) or "e:4711" (the entity with this id now)
    static bool key_b(uint64_t b) {
        const uint32_t p = kiln::entitystamp::place_of(b);
        return b <= UINT32_MAX || p == kiln::entitystamp::kPlayers || p == kiln::entitystamp::kSpawn;
    }
    // decimal digits only, within 64 bits (false: empty, another character, or past 2^64 - 1)
    static bool dec(std::string_view t, uint64_t* out) {
        uint64_t v = 0;
        if (t.empty()) return false;
        for (const char c : t) {
            if (c < '0' || c > '9') return false;
            const uint64_t d = static_cast<uint64_t>(c - '0');
            if (v > (UINT64_MAX - d) / 10) return false;
            v = v * 10 + d;
        }
        *out = v;
        return true;
    }
    static KilnResult KILN_CALL s_resolve_key(void* u, KilnStr text, KilnGateKey* out) {
        if (!out || !text.ptr || text.len < 3 || text.len > 40 || text.ptr[0] != 'e' || text.ptr[1] != ':') return KILN_ERR_NOT_FOUND;
        const std::string_view s(text.ptr + 2, text.len - 2);
        const size_t dot = s.find('.');
        uint64_t id = 0, b = 0;
        if (!dec(s.substr(0, dot), &id) || !id || id > UINT32_MAX) return KILN_ERR_NOT_FOUND;
        if (dot != std::string_view::npos) {
            if (!dec(s.substr(dot + 1), &b) || !key_b(b)) return KILN_ERR_NOT_FOUND;
            if (!b) b = self(u)->session_of(static_cast<uint32_t>(id));
            *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, id, b};
            return KILN_OK;
        }
        Binder& binder = *self(u);
        const auto e = static_cast<uint32_t>(id);
        if (binder.key_of(e, out)) return KILN_OK;
        if (!binder.ops_.joined_entity || !binder.ops_.joined_entity(binder.ops_.user, e)) return KILN_ERR_NOT_FOUND;
        *out = KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, e, 0};
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_format_key(void*, const KilnGateKey* key, char* buf, size_t cap, size_t* len) {
        char t[48];
        const int n = key && key->b ? std::snprintf(t, sizeof t, "e:%llu.%llu", static_cast<unsigned long long>(key->a),
                                                    static_cast<unsigned long long>(key->b))
                                    : std::snprintf(t, sizeof t, "e:%llu", static_cast<unsigned long long>(key ? key->a : 0));
        if (len) *len = static_cast<size_t>(n);
        if (!buf || cap <= static_cast<size_t>(n)) return KILN_ERR_BUFFER_TOO_SMALL;
        std::memcpy(buf, t, static_cast<size_t>(n) + 1);
        return KILN_OK;
    }
    static int32_t KILN_CALL s_key_alive(void* u, const KilnGateKey* key) {
        if (!key || !key->a || key->a > UINT32_MAX) return 0;
        return self(u)->alive(static_cast<uint32_t>(key->a), key->b) ? 1 : 0;
    }
    // b 0: the entity exists; a generation: it is the one alive; a stamp: the entity carries it now (asked of the game side;
    // a Spawn stamp once per generation while it matches, entity_stamp.h Checker)
    bool alive(uint32_t e, uint64_t b) {
        uint32_t gen = 0;
        if (!ops_.generation(ops_.user, e, &gen)) return false;
        if (b == 0) return true;
        if (b <= UINT32_MAX) return gen == b;
        if (!ops_.stamp) return false;
        return stamps_.matches(e, gen, b, [this](uint32_t x, uint32_t place, uint64_t* out) { return ops_.stamp(ops_.user, x, place, out); });
    }
    static KilnResult KILN_CALL s_read(void* u, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
        if (!key || !out) return KILN_ERR_INVALID_ARGUMENT;
        return self(u)->read(*key, field, out);
    }
    static KilnResult KILN_CALL s_read_replica(void* u, const KilnGateKey* key, uint32_t field, KilnContentValue* out) {
        Binder& b = *self(u);
        NetworkHealth hp{};
        if (const KilnResult rc = b.ops_.replicated_health(b.ops_.user, *key, &hp); rc != KILN_OK) return rc;
        *out = v_int(b.map(field).f == F::Health ? hp.current : hp.max);
        return KILN_OK;
    }
    static KilnResult KILN_CALL s_write(void* u, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        if (!key || !w || !out) return KILN_ERR_INVALID_ARGUMENT;
        self(u)->write(*key, *w, out);
        return KILN_OK;
    }

    static KilnResult KILN_CALL s_action(void* u, const KilnGateKey* key, const KilnGateBindWrite* w, KilnGateResult* out) {
        return self(u)->table_.dispatch(key, w, out);
    }
    static uint32_t reaction_of(const std::string& name) {
        static constexpr const char* kNames[] = {"none", "veryLight", "light", "medium", "heavy", "boss", "longStun", "trapStun"};
        for (uint32_t i = 0; i < sizeof kNames / sizeof kNames[0]; ++i)
            if (name == kNames[i]) return i;
        return name == "throwIntoAir" ? 9u : 0u;
    }
    // damage and kill: a real hit of the game's, queued for its next hit conclusion (pending; pump answers it)
    static void s_damage(void* u, kiln::gate::actions::Call& c) {
        Binder& b = *self(u);
        const bool kill = c.index == kiln::gate::schema::kCreatureStateActKill;
        KilnDamageRequest q{};
        q.size = sizeof q;
        q.target = static_cast<KilnEntity>(c.key.a);
        const std::string attacker = c.args.text("attacker");
        if (!attacker.empty()) {
            KilnGateKey ak{};
            if (s_resolve_key(u, KilnStr{attacker.data(), attacker.size()}, &ak) != KILN_OK)
                return c.refuse("gate:no_key: the attacker " + attacker + " names no entity now");
            q.attacker = static_cast<KilnEntity>(ak.a);
        }
        q.amount = kill ? 0 : static_cast<int32_t>(c.args.integer("amount"));
        q.reaction = static_cast<uint16_t>(reaction_of(c.args.text("reaction", "none")));
        q.push_back = static_cast<uint8_t>(c.args.integer("pushBack", 0));
        q.aggro = static_cast<float>(c.args.number("aggro", 1.0));
        // the flags as uint32_t: an enumerator beside 0u in ?: is -Wextra's "enumerated and non-enumerated type" (g++ 16)
        const auto flag = [](bool on, uint32_t f) { return on ? f : 0u; };
        q.flags = flag(kill, KILN_DAMAGE_KILL) | flag(c.args.flag("silent"), KILN_DAMAGE_SILENT) |
                  flag(c.args.flag("noCredit"), KILN_DAMAGE_NO_CREDIT) | flag(c.args.flag("forceInterrupt"), KILN_DAMAGE_FORCE_INTERRUPT);
        uint64_t id = 0;
        const KilnResult rc = b.ops_.damage(b.ops_.user, c.w.owner, &q, &id);
        if (rc == KILN_ERR_NOT_FOUND) return c.drop("gate:stale_key: the target is gone");
        if (rc == KILN_ERR_UNAVAILABLE) return c.refuse("gate:unmapped: hits are off on this build");
        if (rc != KILN_OK) return c.refuse("gate:refused: kiln.combat answered " + std::to_string(rc));
        b.hits_.push_back(Hit{id, c.w.ticket, c.index, c.w.owner, c.key});
        c.pending();
    }
    static void s_heal(void* u, kiln::gate::actions::Call& c) {
        Binder& b = *self(u);
        const uint32_t e = static_cast<uint32_t>(c.key.a);
        int32_t healed = 0;
        KilnHealth h{};
        h.size = sizeof h;
        const KilnResult rc = b.ops_.heal(b.ops_.user, e, static_cast<int32_t>(c.args.integer("amount")), &healed);
        if (rc == KILN_ERR_NOT_FOUND) return c.refuse("gate:no_key: the entity has no health");
        if (rc != KILN_OK) return c.refuse("gate:refused: kiln.combat answered " + std::to_string(rc));
        b.ops_.health(b.ops_.user, e, &h);
        c.before = v_int(h.current - healed), c.after = v_int(h.current);
        c.applied("{\"healed\":" + std::to_string(healed) + ",\"health\":" + std::to_string(h.current) + "}");
    }

    static std::string name_of(const KilnGateFieldDesc& d) { return std::string(d.name.ptr, d.name.len); }

    void write(const KilnGateKey& key, const KilnGateBindWrite& w, KilnGateResult* out) {
        const uint32_t e = static_cast<uint32_t>(key.a);
        const FieldMap& m = map(w.field);
        if (m.f == F::Unknown || w.field >= fields_.size()) return refuse(out, "gate:unmapped: kiln.combat does not know this field");
        const std::string ref = "e:" + std::to_string(key.a) + "." + name_of(fields_[w.field]);
        KilnResult rc = KILN_OK;
        // Q3: a hold is re-applied after the tick and never undoes a death (only invulnerability prevents one): a held
        // health is not raised on an entity the game's death check found at 0 (a mod's ONCE write may still revive it)
        if (w.bind == KILN_GATE_BIND_HOLD && m.f == F::Health) {
            KilnHealth h{};
            h.size = sizeof h;
            if (ops_.health(ops_.user, e, &h) == KILN_OK && (h.dead || h.current < 1) && as_int(w.value) > h.current)
                return refuse(out, "gate:dead: " + ref + " is dead: a min hold restores health after a step, it never undoes a death");
        }
        switch (w.bind) {
            case KILN_GATE_BIND_ONCE:
            case KILN_GATE_BIND_HOLD:
            case KILN_GATE_BIND_REVERT: rc = put(e, m, w.value, w.bind == KILN_GATE_BIND_REVERT); break;
            case KILN_GATE_BIND_ARM: {
                if (m.f != F::Invulnerable) return refuse(out, "gate:read_only: only invulnerable is held inline");
                // the deciding pin (the last in load order) is an old holder's own (Combat.SetInvulnerable): the old holders
                // give the value as before the Gate, so its SetInvulnerable(false) or release ends god mode at once, not at
                // the Gate's next turn; any other pin is the Gate's state
                const bool old = w.hold_kind == KILN_GATE_PIN && ops_.old_pin && ops_.old_pin(ops_.user, w.owner, e);
                ops_.god_gate(ops_.user, e, old ? -1 : w.value.i ? 1 : 0);
                break;
            }
            case KILN_GATE_BIND_DISARM:
                if (m.f != F::Invulnerable) return refuse(out, "gate:read_only: only invulnerable is held inline");
                ops_.god_gate(ops_.user, e, -1);
                break;
            default: return refuse(out, "gate:read_only: creatureState takes values and holds (actions: G10's framework)");
        }
        if (rc == KILN_ERR_NOT_FOUND) return refuse(out, "gate:no_key: " + ref + ": the entity has no such value now");
        if (rc == KILN_ERR_UNAVAILABLE) return refuse(out, "gate:unmapped: " + ref + ": its service is off on this build");
        if (rc == KILN_ERR_INVALID_ARGUMENT) return refuse(out, "gate:range: " + ref + ": the service refused the value");
        if (rc != KILN_OK) return refuse(out, "gate:refused: " + ref + ": the service answered " + std::to_string(rc));
        out->outcome = KILN_GATE_APPLIED;
        KilnContentValue now{};
        if (read(key, w.field, &now) == KILN_OK) out->after = now;
        // a clamp of the game's own (health to its maximum, an attribute pair's bounds) is the game's answer, not a refusal
        if (w.bind != KILN_GATE_BIND_ARM && w.bind != KILN_GATE_BIND_DISARM && now.type != KILN_CV_NONE && m.f != F::Invulnerable &&
            !same(now, w.value, m.whole)) {
            out->outcome = KILN_GATE_CLAMPED;
            std::snprintf(out->reason, sizeof out->reason, "gate:range: the game keeps %s within its bounds (%g)", ref.c_str(), as_double(now));
        }
    }

    KilnResult put(uint32_t e, const FieldMap& m, const KilnContentValue& v, bool revert) {
        switch (m.f) {
            case F::Health: {
                const int64_t x = as_int(v);
                return ops_.set_health(ops_.user, e, static_cast<int32_t>(x < 0 ? 0 : x > INT32_MAX ? INT32_MAX : x));
            }
            case F::Attr: {
                if (m.a == shroud::kind) return KILN_ERR_INVALID_ARGUMENT;
                const int64_t x = as_int(v);
                return ops_.attr_set(ops_.user, e, m.a, static_cast<int32_t>(x < INT32_MIN ? INT32_MIN : x > INT32_MAX ? INT32_MAX : x));
            }
            case F::Invulnerable: {
                const bool on = v.i != 0;
                // the old holders' answer needs no state of the Gate's: a write of it clears the Gate's
                ops_.god_gate(ops_.user, e, on == ops_.god_holders(ops_.user, e) ? -1 : on ? 1 : 0);
                return KILN_OK;
            }
            case F::Creature: {
                const double x = m.a == KILN_CF_LOOT_DISABLED ? (v.i ? 1.0 : 0.0) : m.whole ? static_cast<double>(as_int(v)) : as_double(v);
                const uint64_t lk = layer_key(e, m);
                auto it = layers_.find(lk);
                double below = 0;
                const bool has_below = ops_.cr_below(ops_.user, e, m.a, m.b, &below) == KILN_OK;
                // no layer is needed for the value beneath the Gate's (the old owners' layers, else the original), nor, for a
                // revert (a removal, a released hold), for the value the Gate found beneath it when it made its layer: the old
                // stack shows again, as it is now. A mod's ONCE of that value is the mod's value: a layer
                if ((has_below && same(v_float(below), v_float(x), m.whole)) ||
                    (revert && it != layers_.end() && same(v_float(it->second), v_float(x), m.whole))) {
                    if (it != layers_.end()) layers_.erase(it);
                    return ops_.cr_gate_clear(ops_.user, e, m.a, m.b);
                }
                const KilnResult rc = ops_.cr_gate_set(ops_.user, e, m.a, m.b, x);
                if (rc == KILN_OK && it == layers_.end() && has_below && layers_.size() < kMaxLayers) layers_.emplace(lk, below);
                return rc;
            }
            case F::Relation: {
                const int64_t r = as_int(v);
                if (r < KILN_REL_GAME || r > KILN_REL_NEUTRAL) return KILN_ERR_INVALID_ARGUMENT;
                return ops_.rel_set(ops_.user, e, m.a, static_cast<uint32_t>(r));
            }
            case F::HealthMax:
            case F::Dead:
            case F::Unknown: break;
        }
        return KILN_ERR_INVALID_ARGUMENT;
    }

    struct Hit {
        uint64_t id, ticket;
        uint32_t index;
        KilnOwner owner;
        KilnGateKey key;
    };
    Ops ops_;
    kiln::gate::actions::Table table_{kiln::gate::schema::kCreatureStateActions, kiln::gate::schema::kCreatureStateActionCount};
    struct OldHit {
        uint64_t id;
        uint32_t index;
        KilnOwner owner;
        KilnGateKey key;
        std::string args, source;
    };
    // the Gate's kiln.creatures layers this binder made: (entity, field, index) -> the value beneath when it made it
    static uint64_t layer_key(uint32_t e, const FieldMap& m) { return static_cast<uint64_t>(e) << 32 | m.a << 8 | m.b; }
    static constexpr size_t kMaxLayers = 65536;
    std::unordered_map<uint64_t, double> layers_;
    kiln::entitystamp::Checker stamps_;  // stamped keys' matches (any thread: its own leaf mutex)
    std::vector<Hit> hits_;         // pending damage / kill actions (tick thread)
    std::vector<OldHit> old_hits_;  // the old API's hits waiting for their conclusion (tick thread)
    std::vector<KilnGateFieldDesc> fields_;
    std::vector<FieldMap> maps_;
    KilnGateKindDesc desc_{};
};

// The old APIs' own writes (Combat.SetHealth, Attributes.Set/Add, Heal, the hits of Combat.Damage/Kill), journaled under
// the calling mod's owner: the front-end wrote at once as before (same value, same point in the step), and tells the Gate
// what it did (kiln.internal.gate note: a ONCE row, revertible on the mod's removal; an ACTION row for heals and hits).
// Any thread (note queues it for the turn). A write without an owner (the owner-less ABI members) is not journaled.
struct Journal {
    // the Gate's note(): production kiln.internal.gate's table, tests the core itself
    KilnResult (*note_fn)(void* user, KilnOwner owner, uint32_t field, const KilnGateKey* key, const KilnContentValue* before,
                          const KilnContentValue* after, uint32_t kind, KilnStr source) = nullptr;
    void* user = nullptr;
    const Binder* binder = nullptr;
    uint32_t first = 0;  // the handle of the kind's field 0 (register_kind); 0: no Gate (nothing is journaled)

    // the value of a field now, for the note's before/after (false: no value: nothing to journal)
    bool value(uint32_t e, uint32_t field, KilnGateKey* key, KilnContentValue* out) const {
        if (!first || !binder || field == UINT32_MAX || !binder->key_of(e, key)) return false;
        return binder->read(*key, field, out) == KILN_OK;
    }
    KilnResult note(KilnOwner owner, uint32_t field, const KilnGateKey& key, const KilnContentValue& before,
                    const KilnContentValue& after, uint32_t kind, const char* source) const {
        if (!first || !note_fn || !owner || field == UINT32_MAX) return KILN_ERR_UNAVAILABLE;
        return note_fn(user, owner, first + field, &key, &before, &after, kind, KilnStr{source, std::strlen(source)});
    }
    // A pickup or Shroud-time edit is a spent action. Unloading its mod must never put the player's old timer back.
    void shroud_change(KilnOwner owner, uint32_t entity, int32_t before, int32_t after, const char* source) const {
        KilnGateKey key{};
        if (owner && binder && before != after && source && binder->key_of(entity, &key))
            note(owner, binder->index_of("attributes.shroudTime"), key, v_int(before), v_int(after),
                 KILN_GATE_ACTION, source);
    }
    void shroud_gain(KilnOwner owner, uint32_t entity, const KilnShroudTimeGain& gain) const {
        if (gain.outcome == KILN_SHROUD_APPLIED && gain.applied_seconds > 0)
            shroud_change(owner, entity, gain.before, gain.after, "Attributes.RestoreShroudTime");
    }
};

}  // namespace kc::cstate
