// SPDX-License-Identifier: MIT
// gate: binder creatureState (the owner layers are the old stack; the Gate's layer is kept above them: gate_set)
// kiln.creatures: per-entity values with per-owner layers, and private template copies.
//
// Values: every (entity, field, index) keeps the value it had before the first change (`original`) and a stack of
// owner layers; the top layer is applied, and when the last layer goes the original comes back. Feature masks are a
// union instead (two mods switching different features off both win). Enemy AI may toggle feature bits itself
// (arsenal Enable/DisableFeatureAction), so a release only clears the bits Kiln added.
//
// Private copies: the engine reads template components through an 8-byte per-entity slot in the entity's chunk
// (docs/re/creatures.md 1.4). Pointing it at a copy changes that component for that entity only. Slots move with the
// entity (chunk moves carry the pointer), so the slot address is looked up again every time, never cached. A copy is
// freed only after its slot no longer points at it and a delay has passed (no worker can hold it).
//
// Despawn: every Pre, each entity with state is checked by its engine record (template info pointer); when it is gone
// (or the id now names another entity) its state is dropped without touching the world.
#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <limits>
#include <map>
#include <optional>
#include <unordered_set>
#include <malloc.h>
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include "hit_shapes.h"
#include "internal.h"
#include "../play_clock.h"

namespace kcr {

namespace {

constexpr uint64_t kFreeDelayMs = 10000;  // a freed copy waits this long, for whatever still reads it

struct Layer {
    KilnOwner owner;
    KilnCreatureValue v;
};
// The Gate's layer (creatureState: gate_set): always the top of a stack, above every owner's layer (the two stacks)
constexpr KilnOwner kGateLayer = ~KilnOwner{0};

struct FieldState {
    KilnCreatureValue original{};
    std::vector<Layer> stack;
    float speed_orig[18] = {};
    uint32_t mask_added = 0;  // FEATURES_*: bits Kiln added to the game's mask
};

struct FieldOv {
    std::string path;
    FieldRef ref;
    std::vector<std::pair<KilnOwner, std::vector<uint8_t>>> stack;
};

struct Copy {
    uint32_t hash = 0;
    std::string component;
    TypeInfo type;
    void* original = nullptr;  // the shared template data the slot held
    uint8_t* data = nullptr;   // the private copy
    bool nearby = false;       // in its own allocation near the original (alloc_near), not on the heap
    std::vector<uint32_t> relative;  // its BlobArray/BlobString fields, re-pointed at the original's data (refl.cpp)
    std::vector<FieldOv> fields;
    bool warned = false;
};

struct EntityState {
    KilnEntity e = 0;
    uintptr_t template_info = 0;
    std::map<uint32_t, FieldState> fields;  // key field << 8 | index
    std::vector<Copy> copies;
    bool before_first_step = false;  // a feature or home layer was set before enemy01's first step: brain_started()
};

std::unordered_map<KilnEntity, EntityState> g_ents;
std::unordered_set<uint64_t> g_field_warned;  // (owner << 8) | field: warn once per owner and soft-limited field

void warn_field_once(KilnOwner owner, uint32_t field, const char* fmt, ...) {
    const uint64_t k = (owner << 8) | (field & 0xFFu);
    if (!g_field_warned.insert(k).second) return;
    char buf[384];
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, args);
    va_end(args);
    KC_W("%s", buf);
}
struct Pending {
    uint8_t* p;
    uint64_t at;  // kiln::play_clock, ms
    bool nearby;
};
std::vector<Pending> g_free;
std::mutex g_release_mu;
std::vector<KilnOwner> g_release;
std::mutex g_mark_mu;
struct MarkReq {
    uint32_t comps = 0;
    uint64_t step = 0;
};
std::unordered_map<KilnEntity, MarkReq> g_marks;
std::atomic<bool> g_marks_pending{false};

// DynamicEnemy01BehaviorState offsets resolved by reflection (home position, guard entity, enabled switch, state).
int64_t g_off_home = -1, g_off_guard = -1, g_off_enabled = -1, g_off_state = -1;
bool g_dyn_resolved = false;
// EnemySettings by reflection: maxTargetDistanceToHomeZone (the chase leash, KILN_CF_LEASH) and its two feature masks
int64_t g_off_leash = -1, g_off_set_on = -1, g_off_set_off = -1;
bool g_settings_resolved = false;
constexpr uint8_t kStateStart = 1;  // enemy01::State: Invalid 0, Start 1

// DynamicEnemyScaling offsets resolved by reflection (enemy_scaling cache invalidation).
struct ScalingLayout {
    bool resolved = false;
    int64_t next_update = -1;
    int64_t last_targets = -1;
    int64_t last_level = -1;
};
ScalingLayout g_scaling;
// An invalidation enemy_scaling has not taken yet (lastLevel still holds Kiln's sentinel): the EnemyScaling bytes the
// entity read before it, and the lastLevel the sentinel replaced. A later change that brings the bytes back puts that
// lastLevel back, so a reset and set of the same value (VillagerCombat's Values on every order) re-runs nothing.
struct ScalingPending {
    std::vector<uint8_t> before;
    uint32_t last_level = 0;
    uint32_t sentinel = 0;
};
std::unordered_map<KilnEntity, ScalingPending> g_scaling_pending;

uint32_t key(uint32_t field, uint32_t index) { return field << 8 | (index & 0xFF); }

void resolve_dyn() {
    if (g_dyn_resolved) return;
    g_dyn_resolved = true;
    TypeInfo t;
    std::string err;
    FieldRef f;
    if (!type_info("keen::ecs::DynamicEnemy01BehaviorState", &t, &err)) return;
    if (resolve_path(t, "homeZonePosition.x", &f, &err) && f.kind == VKind::Float) g_off_home = f.offset;
    if (resolve_path(t, "guardEntityId", &f, &err)) g_off_guard = f.offset;
    if (resolve_path(t, "enabled", &f, &err) && f.bytes == 1) g_off_enabled = f.offset;
    if (resolve_path(t, "state", &f, &err) && f.bytes == 1) g_off_state = f.offset;
}

void resolve_settings() {
    if (g_settings_resolved || !F.reflection) return;
    g_settings_resolved = true;
    TypeInfo t;
    std::string err;
    FieldRef f;
    const bool have = type_info("keen::ecs::EnemySettings", &t, &err);
    if (have && resolve_path(t, "enabledFeatures", &f, &err) && f.bytes == 4) g_off_set_on = f.offset;
    if (have && resolve_path(t, "disabledFeatures", &f, &err) && f.bytes == 4) g_off_set_off = f.offset;
    if (have && resolve_path(t, "maxTargetDistanceToHomeZone", &f, &err) && f.kind == VKind::Float && f.bytes == 4)
        g_off_leash = f.offset;
    else
        KC_W("chase leash: this build has no float32 keen::ecs::EnemySettings.maxTargetDistanceToHomeZone%s%s; every leash is refused",
             err.empty() ? "" : ": ", err.c_str());
}

void resolve_scaling() {
    if (g_scaling.resolved || !F.reflection) return;
    g_scaling.resolved = true;
    TypeInfo t;
    std::string err;
    FieldRef f;
    if (!type_info("keen::ecs::DynamicEnemyScaling", &t, &err)) {
        KC_W("enemy scaling: %s; Level and EnemyScaling changes do not re-scale health until the game's next update", err.c_str());
        return;
    }
    if (resolve_path(t, "nextUpdateTime", &f, &err) && f.kind == VKind::Time && f.bytes == 8)
        g_scaling.next_update = f.offset;
    if (resolve_path(t, "lastTargets", &f, &err) && f.kind == VKind::Int && f.bytes == 4 && !f.is_signed)
        g_scaling.last_targets = f.offset;
    if (resolve_path(t, "lastLevel", &f, &err) && f.kind == VKind::Int && f.bytes == 4 && !f.is_signed)
        g_scaling.last_level = f.offset;
    if (g_scaling.next_update < 0 || g_scaling.last_level < 0)
        KC_W("enemy scaling: keen::ecs::DynamicEnemyScaling has no %s on this build; EnemyScaling changes at the same level "
             "do not re-scale health", g_scaling.next_update < 0 ? "nextUpdateTime (keen::Time)" : "lastLevel (uint32)");
}

template <class T>
bool rdc(const uint8_t* comp, uint32_t size, uint32_t off, T* out) {
    if (!comp || off + sizeof(T) > size) return false;
    return seh_read(comp + off, out, sizeof(T));
}
template <class T>
bool wrc(uint8_t* comp, uint32_t size, uint32_t off, const T& v) {
    if (!comp || off + sizeof(T) > size) return false;
    return seh_write(comp + off, &v, sizeof(T));
}

// Movement speed slots (dataStorage index): sneak, walk, run, sprint, combat, custom, patrol, flee, swim/dive speeds.
constexpr int kSpeedSlots[] = {2, 3, 4, 5, 6, 7, 8, 9, 12, 13, 14, 15};
constexpr int kSprintSlot = 5;            // the one a top speed puts at itself; every other stays at or below it
constexpr double kTriedTopSpeed = 30.0;   // metres a second: beyond it, one warning, still used

// The speed factor and the top speed are worked out together, from the same speeds the body had before the first of them.
bool is_speed(uint32_t field) { return field == KILN_CF_SPEED || field == KILN_CF_TOP_SPEED; }

// Reads the current game value of a field. false = the entity lacks the component.
bool read_field(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* v, FieldState* fs = nullptr) {
    *v = KilnCreatureValue{};
    uint32_t n = 0;
    switch (field) {
        case KILN_CF_LEVEL: {
            auto* c = static_cast<uint8_t*>(component(e, H::Level, &n));
            uint32_t lv = 0;
            if (!rdc(c, n, 8, &lv)) return false;
            v->number = lv;
            return true;
        }
        case KILN_CF_FACTION: {
            auto* c = static_cast<uint8_t*>(component(e, H::Faction, &n));
            uint8_t f = 0;
            if (!rdc(c, n, 0, &f)) return false;
            v->number = f;
            return true;
        }
        case KILN_CF_SCALE: {
            auto* c = static_cast<uint8_t*>(component(e, H::Scale, &n));
            float s = 0;
            if (rdc(c, n, 0, &s)) {
                v->number = s;
                return true;
            }
            int64_t* t = nullptr;
            float ts = 0;
            if (!seh_transform(world(), e, &t) || !seh_read(reinterpret_cast<uint8_t*>(t) + 0x28, &ts, 4)) return false;
            v->number = ts;
            return true;
        }
        case KILN_CF_XP: {
            auto* c = static_cast<uint8_t*>(component(e, H::Xp, &n));
            float x = 0;
            if (!rdc(c, n, 4, &x)) return false;
            v->number = x;
            return true;
        }
        case KILN_CF_LOOT_LABELS: {
            auto* c = static_cast<uint8_t*>(component(e, H::Loot, &n));
            return c && n >= 20 && seh_read(c + 4, v->guid.b, 16);
        }
        case KILN_CF_LOOT_SLOTS: {
            auto* c = static_cast<uint8_t*>(component(e, H::LootSlots, &n));
            uint8_t s[2];
            if (!c || n < 2 || !seh_read(c, s, 2)) return false;
            v->vec = KilnVec3{static_cast<double>(s[0]), static_cast<double>(s[1]), 0};
            return true;
        }
        case KILN_CF_LOOT_DISABLED: {
            auto* c = static_cast<uint8_t*>(component(e, H::Loot, &n));
            uint8_t b = 0;
            if (!rdc(c, n, 0, &b)) return false;
            v->number = b ? 1 : 0;
            return true;
        }
        case KILN_CF_RESIST: {
            auto* c = static_cast<uint8_t*>(component(e, H::Resist, &n));
            float x = 0;
            if (index >= 19 || !rdc(c, n, 8 + 4 * index, &x)) return false;
            v->number = x;
            return true;
        }
        case KILN_CF_SPEED: {
            auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
            float walk = 0;
            if (!rdc(c, n, 8 + 4 * 3, &walk)) return false;
            // factor against the originals when Kiln changed it, else 1
            v->number = fs && fs->speed_orig[3] > 0 ? walk / fs->speed_orig[3] : 1.0;
            return true;
        }
        case KILN_CF_TOP_SPEED: {
            auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
            float walk = 0;
            if (!rdc(c, n, 8 + 4 * 3, &walk)) return false;
            v->number = fs && !fs->stack.empty() ? fs->stack.back().v.number : -1.0;  // -1: nobody set one
            return true;
        }
        case KILN_CF_DAMAGE: {
            auto* c = static_cast<uint8_t*>(component(e, H::Damage, &n));
            float m = 0;
            if (!rdc(c, n, 8 + 4 * 2, &m)) return false;
            v->number = m;
            return true;
        }
        case KILN_CF_FEATURES_ON:
        case KILN_CF_FEATURES_OFF: {
            auto* c = static_cast<uint8_t*>(component(e, H::Dyn, &n));
            uint32_t m = 0;
            const int64_t off = field == KILN_CF_FEATURES_ON ? L.dyn_enabled : L.dyn_disabled;
            if (off < 0 || !rdc(c, n, static_cast<uint32_t>(off), &m)) return false;
            v->number = m;
            return true;
        }
        case KILN_CF_HOME: {
            resolve_dyn();
            auto* c = static_cast<uint8_t*>(component(e, H::Dyn, &n));
            float p[3];
            if (g_off_home < 0 || !c || static_cast<uint32_t>(g_off_home) + 12 > n || !seh_read(c + g_off_home, p, 12))
                return false;
            v->vec = KilnVec3{p[0], p[1], p[2]};
            return true;
        }
        case KILN_CF_LEASH: {
            resolve_settings();
            auto* c = static_cast<uint8_t*>(component(e, H::Settings, &n));
            float m = 0;
            if (g_off_leash < 0 || !rdc(c, n, static_cast<uint32_t>(g_off_leash), &m)) return false;
            v->number = m;
            return true;
        }
        default: return false;
    }
}

// The game's enemy_scaling program (docs/re/combat.md; server 27235125 0x131a10 / client 27234833 0x3743e0) skips when
// nextUpdateTime > worldTime, or when both lastTargets == targets and lastLevel == currentLevel. When it runs it writes
// Health_Max_Base and sets Health to trunc(new base x current / max): with prevLastLevel == 0 ("never scaled yet") or a
// zero max it fills Health and Stamina instead.

// Clears nextUpdateTime so the next step checks the scaling (a Level write): a changed Level is enemy_scaling's own
// trigger, and an unchanged one has nothing to re-scale (a re-run at the same base would put a creature with a max-health
// Adder, Combat.RaiseMaxHealth, at its share of the base, which kiln.combat corrects only after the base changed).
void scaling_check_soon(KilnEntity e) {
    uint32_t sn = 0;
    auto* sc = static_cast<uint8_t*>(component(e, H::Scaling, &sn));
    if (!sc) return;
    resolve_scaling();
    const int64_t off = F.reflection ? g_scaling.next_update : 0;  // no reflection: the field docs/re/creatures.md 1.5 lists
    if (off >= 0) wrc(sc, sn, static_cast<uint32_t>(off), int64_t{0});
}

void** slot_of(KilnEntity e, uint32_t hash);

// The EnemyScaling bytes enemy_scaling reads for the entity now (through its template slot: its private copy, else the
// shared data). Empty when they cannot be read.
std::vector<uint8_t> scaling_view(KilnEntity e, uint32_t size) {
    std::vector<uint8_t> v;
    void** s = size ? slot_of(e, H::EnemyScaling) : nullptr;
    void* cur = nullptr;
    if (!s || !seh_read(s, &cur, 8) || !cur) return v;
    v.resize(size);
    if (!seh_read(cur, v.data(), size)) v.clear();
    return v;
}

// The EnemyScaling the entity reads went from `before` to `after` (scaling_view): makes enemy_scaling re-scale health and
// stamina on its next step when that changes what it last scaled with. lastLevel gets a non-zero sentinel that is not the
// current level (never 0: that is the full-heal branch), and a never-scaled entity (lastLevel == 0 && lastTargets == 0)
// is left alone (targets >= 1 scales it anyway). While the sentinel is still there (enemy_scaling has not run), a change
// that brings the bytes back to the ones it scaled with restores the lastLevel the sentinel replaced.
void scaling_changed(KilnEntity e, const std::vector<uint8_t>& before, const std::vector<uint8_t>& after) {
    uint32_t sn = 0;
    auto* sc = static_cast<uint8_t*>(component(e, H::Scaling, &sn));
    if (!sc) {
        g_scaling_pending.erase(e);
        return;
    }
    resolve_scaling();
    uint32_t last_level = 0;
    const bool have_last = F.reflection && g_scaling.last_level >= 0 &&
                           rdc(sc, sn, static_cast<uint32_t>(g_scaling.last_level), &last_level);
    if (auto it = g_scaling_pending.find(e); it != g_scaling_pending.end()) {
        if (have_last && last_level == it->second.sentinel) {
            if (!after.empty() && after == it->second.before) {
                wrc(sc, sn, static_cast<uint32_t>(g_scaling.last_level), it->second.last_level);
                g_scaling_pending.erase(it);
            } else {
                scaling_check_soon(e);  // still invalidated
            }
            return;
        }
        g_scaling_pending.erase(it);  // enemy_scaling took it: this change starts from what it scaled with since
    }
    if (!before.empty() && before == after) return;
    scaling_check_soon(e);
    if (!have_last) return;
    uint32_t last_targets = 0;
    const bool have_targets =
        g_scaling.last_targets >= 0 && rdc(sc, sn, static_cast<uint32_t>(g_scaling.last_targets), &last_targets);
    if (last_level == 0 && (!have_targets || last_targets == 0)) return;
    uint32_t cur_level = 0;
    KilnCreatureValue lv{};
    if (read_field(e, KILN_CF_LEVEL, 0, &lv)) cur_level = static_cast<uint32_t>(lv.number);
    const uint32_t max_u32 = ~uint32_t{0};
    const uint32_t sentinel = cur_level == max_u32 ? max_u32 - 1 : max_u32;
    if (!wrc(sc, sn, static_cast<uint32_t>(g_scaling.last_level), sentinel)) return;
    if (!before.empty()) g_scaling_pending[e] = ScalingPending{before, last_level, sentinel};
}

// Writes a value into the game's component; requests replication marks.
bool write_field(KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue& v, FieldState* fs,
                 bool warn = false, KilnOwner warn_owner = 0) {
    uint32_t n = 0;
    switch (field) {
        case KILN_CF_LEVEL: {
            auto* c = static_cast<uint8_t*>(component(e, H::Level, &n));
            uint32_t mx = 0;
            if (!rdc(c, n, 12, &mx)) return false;
            if (!std::isfinite(v.number)) return false;
            // below 1 counts as 1 and past the field's width as its most, as the clamp to levelMax below
            uint32_t lv = static_cast<uint32_t>(std::llround(std::clamp(v.number, 1.0, double{std::numeric_limits<uint32_t>::max()})));
            if (mx && lv > mx) {
                if (warn)
                    warn_field_once(warn_owner, KILN_CF_LEVEL,
                                    "creature level %u exceeds levelMax %u and stays clamped to %u because the game pulls Level back to Level_Max; raise creatures.levelMax in the registry to go higher",
                                    lv, mx, mx);
                lv = mx;
            }
            if (!wrc(c, n, 8, lv)) return false;
            // the next enemy_scaling step re-scales health and stamina to a changed level: docs/re/creatures.md 1.5,
            // docs/re/combat.md (an unchanged level re-runs nothing: scaling_check_soon)
            scaling_check_soon(e);
            mark_request(e, MK_LEVEL);
            return true;
        }
        case KILN_CF_FACTION: {
            auto* c = static_cast<uint8_t*>(component(e, H::Faction, &n));
            const double f = v.number;
            if (!(f >= 0 && f <= 15)) return false;
            if (!wrc(c, n, 0, static_cast<uint8_t>(f))) return false;
            mark_request(e, MK_FACTION);
            return true;
        }
        case KILN_CF_SCALE: {
            const float s = static_cast<float>(v.number);
            if (!std::isfinite(v.number) || !std::isfinite(s) || !(s > 0.0f)) return false;
            if (warn && !(s > 0.01f && s < 100.f))
                warn_field_once(warn_owner, KILN_CF_SCALE,
                                "creature scale %.6g is outside the tested (0.01, 100) range; extreme scales can break colliders or rendering",
                                s);
            bool any = false;
            auto* c = static_cast<uint8_t*>(component(e, H::Scale, &n));
            if (c) any |= wrc(c, n, 0, s);
            int64_t* t = nullptr;
            if (seh_transform(world(), e, &t)) {
                const float sc[3] = {s, s, s};
                any |= seh_write(reinterpret_cast<uint8_t*>(t) + 0x28, sc, 12);
            }
            if (any) mark_request(e, MK_SCALE | MK_TRANSFORM);
            return any;
        }
        case KILN_CF_XP: {
            auto* c = static_cast<uint8_t*>(component(e, H::Xp, &n));
            if (!wrc(c, n, 4, static_cast<float>(v.number))) return false;
            mark_request(e, MK_XP);
            return true;
        }
        case KILN_CF_LOOT_LABELS: {
            auto* c = static_cast<uint8_t*>(component(e, H::Loot, &n));
            if (!c || n < 20 || !seh_write(c + 4, v.guid.b, 16)) return false;
            mark_request(e, MK_LOOT);
            return true;
        }
        case KILN_CF_LOOT_SLOTS: {
            auto* c = static_cast<uint8_t*>(component(e, H::LootSlots, &n));
            const double a = v.vec.x, b = v.vec.y;
            if (!(a >= 0 && b >= a && b <= 255)) return false;
            const uint8_t s[2] = {static_cast<uint8_t>(a), static_cast<uint8_t>(b)};
            if (!c || n < 2 || !seh_write(c, s, 2)) return false;
            mark_request(e, MK_LOOT_SLOTS);
            return true;
        }
        case KILN_CF_LOOT_DISABLED: {
            auto* c = static_cast<uint8_t*>(component(e, H::Loot, &n));
            if (!wrc(c, n, 0, static_cast<uint8_t>(v.number != 0 ? 1 : 0))) return false;
            mark_request(e, MK_LOOT);
            return true;
        }
        case KILN_CF_RESIST: {
            auto* c = static_cast<uint8_t*>(component(e, H::Resist, &n));
            const float x = static_cast<float>(v.number);
            if (index >= 19 || !std::isfinite(v.number) || !std::isfinite(x) || !wrc(c, n, 8 + 4 * index, x)) return false;
            if (warn && !(x >= 0.f && x <= 100.f))
                warn_field_once(warn_owner, KILN_CF_RESIST,
                                "creature resistance %.6g is outside the tested 0..100 range; negative values may invert damage and large values amplify hits",
                                x);
            mark_request(e, MK_RESIST);
            return true;
        }
        case KILN_CF_SPEED: {
            auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
            const double f = v.number;
            if (!c || n < 8 + 4 * 16 || !std::isfinite(f) || f < 0.0 || !fs) return false;
            for (int s : kSpeedSlots)
                if (!std::isfinite(static_cast<float>(fs->speed_orig[s] * f))) return false;
            if (warn && f > 20.0)
                warn_field_once(warn_owner, KILN_CF_SPEED,
                                "creature speed factor %.6g exceeds the tested 0..20 range; extreme speeds can break pathing or tunnel through geometry",
                                f);
            for (int s : kSpeedSlots) wrc(c, n, 8 + 4 * s, static_cast<float>(fs->speed_orig[s] * f));
            mark_request(e, MK_MOVEMENT);
            return true;
        }
        case KILN_CF_DAMAGE: {
            auto* c = static_cast<uint8_t*>(component(e, H::Damage, &n));
            float base = 0, add = 0;
            const float m = static_cast<float>(v.number);
            if (!std::isfinite(v.number) || !std::isfinite(m) || m < 0.0f || !rdc(c, n, 8 + 4, &base) || !rdc(c, n, 8 + 12, &add))
                return false;
            const float total = base * m + add;
            if (!std::isfinite(total)) return false;
            if (warn && m > 1000.f)
                warn_field_once(warn_owner, KILN_CF_DAMAGE,
                                "creature damage multiplier %.6g exceeds the tested 0..1000 range; extreme multipliers can overflow game damage math",
                                m);
            wrc(c, n, 8 + 8, m);
            wrc(c, n, 8, total);  // DamageMod = base * multiplier + adder (the attribute's own formula)
            mark_request(e, MK_DAMAGE);
            return true;
        }
        case KILN_CF_FEATURES_ON:
        case KILN_CF_FEATURES_OFF: {
            auto* c = static_cast<uint8_t*>(component(e, H::Dyn, &n));
            const int64_t off = field == KILN_CF_FEATURES_ON ? L.dyn_enabled : L.dyn_disabled;
            uint32_t cur = 0;
            if (off < 0 || !rdc(c, n, static_cast<uint32_t>(off), &cur)) return false;
            const uint32_t want = static_cast<uint32_t>(static_cast<int64_t>(v.number));
            // keep what the game set since, minus the bits only Kiln had added, plus the wanted union
            const bool on = field == KILN_CF_FEATURES_ON;
            const uint32_t base = circling_mask_own(e, on, cur) & ~(fs ? fs->mask_added : 0);
            const uint32_t added = want & ~base;
            if (!wrc(c, n, static_cast<uint32_t>(off), circling_mask_put(e, on, base | want))) return false;
            if (fs) fs->mask_added = added;
            mark_request(e, MK_AI);
            return true;
        }
        case KILN_CF_HOME: {
            resolve_dyn();
            auto* c = static_cast<uint8_t*>(component(e, H::Dyn, &n));
            const float p[3] = {static_cast<float>(v.vec.x), static_cast<float>(v.vec.y), static_cast<float>(v.vec.z)};
            if (g_off_home < 0 || !c || static_cast<uint32_t>(g_off_home) + 12 > n || !std::isfinite(p[0]) ||
                !std::isfinite(p[1]) || !std::isfinite(p[2]) || !seh_write(c + g_off_home, p, 12))
                return false;
            mark_request(e, MK_AI);
            return true;
        }
        case KILN_CF_LEASH: {
            // enemy01 reads it per entity while it fights (server 27410843 0x1353bc, client 27410447 0x377d2f). Not marked:
            // only a marked component is saved, and a layer's leash is not the creature's own
            resolve_settings();
            auto* c = static_cast<uint8_t*>(component(e, H::Settings, &n));
            const float m = static_cast<float>(v.number);
            return g_off_leash >= 0 && std::isfinite(m) && m >= 0 && wrc(c, n, static_cast<uint32_t>(g_off_leash), m);
        }
        default: return false;
    }
}

bool is_mask(uint32_t field) { return field == KILN_CF_FEATURES_ON || field == KILN_CF_FEATURES_OFF; }

const FieldState* field_of(const EntityState& st, uint32_t field) {
    const auto it = st.fields.find(key(field, 0));
    return it == st.fields.end() ? nullptr : &it->second;
}
// The value that counts among a field's layers, `none` without any.
double top_layer(const FieldState* fs, double none) { return fs && !fs->stack.empty() ? fs->stack.back().v.number : none; }

// Writes every speed of the body from its own: none above the top speed, the sprint at it, then the factor on all of them.
// `tried`: a value `owner` just set for one of the two, in place of the layer that counts for it now, warned about here.
bool write_speeds(EntityState& st, uint32_t tried = 0, double value = 0, KilnOwner owner = 0) {
    const FieldState* factors = field_of(st, KILN_CF_SPEED);
    const FieldState* tops = field_of(st, KILN_CF_TOP_SPEED);
    const FieldState* own = factors ? factors : tops;
    if (!own) return false;
    uint32_t n = 0;
    auto* c = static_cast<uint8_t*>(component(st.e, H::Movement, &n));
    const double factor = tried == KILN_CF_SPEED ? value : top_layer(factors, 1.0);
    const double top = tried == KILN_CF_TOP_SPEED ? value : top_layer(tops, -1.0);
    if (!c || n < 8 + 4 * 16 || !std::isfinite(factor) || factor < 0.0) return false;
    float speeds[std::size(kSpeedSlots)];
    for (size_t i = 0; i < std::size(kSpeedSlots); ++i) {
        const int s = kSpeedSlots[i];
        double speed = own->speed_orig[s];
        if (top >= 0.0) speed = s == kSprintSlot ? top : std::min(speed, top);
        speeds[i] = static_cast<float>(speed * factor);
        if (!std::isfinite(speeds[i])) return false;
    }
    if (tried == KILN_CF_SPEED && factor > 20.0)
        warn_field_once(owner, KILN_CF_SPEED,
                        "creature speed factor %.6g exceeds the tested 0..20 range; extreme speeds can break pathing or tunnel through geometry",
                        factor);
    if (tried == KILN_CF_TOP_SPEED && top > kTriedTopSpeed)
        warn_field_once(owner, KILN_CF_TOP_SPEED,
                        "creature top speed %.6g m/s is beyond what Kiln has tried (%.0f m/s); a very fast body can go through "
                        "walls or run ahead of the world's loading", top, kTriedTopSpeed);
    for (size_t i = 0; i < std::size(kSpeedSlots); ++i) wrc(c, n, 8 + 4 * kSpeedSlots[i], speeds[i]);
    mark_request(st.e, MK_MOVEMENT);
    return true;
}

// Applies the effective value of one field state (top layer, mask union, or the original).
void apply(EntityState& st, uint32_t field, uint32_t index, FieldState& fs) {
    const KilnEntity e = st.e;
    if (is_speed(field)) {
        write_speeds(st);
        return;
    }
    if (is_mask(field)) {
        uint32_t u = 0;
        for (auto& l : fs.stack) u |= static_cast<uint32_t>(static_cast<int64_t>(l.v.number));
        KilnCreatureValue v{};
        v.number = u;
        write_field(e, field, index, v, &fs);
        return;
    }
    write_field(e, field, index, fs.stack.empty() ? fs.original : fs.stack.back().v, &fs);
}

// enemy01 writes over two kinds of layer once, when it first runs (server 27410843): entering Start it copies EnemySettings'
// feature masks over its own when the creature has that component (0x1258d6; client 27410447 0x368256), and entering
// Spawning it makes the place it stands its home (0x13c781). A layer set before that (a variant's or a mod's right after the
// spawn, an order to a villager whose enemy brain never ran) is put back at the first Pre after it, once; what the game
// wrote becomes what the creature goes back to when the layer goes.
bool brain_not_started(KilnEntity e) {
    resolve_dyn();
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    uint8_t s = 0;
    return d && g_off_state >= 0 && rdc(d, n, static_cast<uint32_t>(g_off_state), &s) && s <= kStateStart;
}

void brain_started(EntityState& st) {
    st.before_first_step = false;
    resolve_settings();
    for (const uint32_t f : {uint32_t{KILN_CF_FEATURES_ON}, uint32_t{KILN_CF_FEATURES_OFF}, uint32_t{KILN_CF_HOME}}) {
        auto it = st.fields.find(key(f, 0));
        if (it == st.fields.end()) continue;
        FieldState& fs = it->second;
        if (is_mask(f)) {
            // the creature's own bits are the ones it was given, whether the copy came before the layer or after it; without
            // the component nothing was copied, and what Kiln added stands
            uint32_t n = 0, own = 0, want = 0;
            auto* c = static_cast<uint8_t*>(component(st.e, H::Settings, &n));
            const int64_t off = f == KILN_CF_FEATURES_ON ? g_off_set_on : g_off_set_off;
            for (auto& l : fs.stack) want |= static_cast<uint32_t>(static_cast<int64_t>(l.v.number));
            if (off >= 0 && rdc(c, n, static_cast<uint32_t>(off), &own)) fs.mask_added = want & ~own;
        } else if (KilnCreatureValue now{}; read_field(st.e, f, 0, &now)) {
            fs.original = now;
        }
        apply(st, f, 0, fs);
    }
}

// keen::actor::StateFlag Dead on the creature's Actor
bool dead(KilnEntity e) {
    uint32_t n = 0;
    auto* a = static_cast<uint8_t*>(component(e, H::Actor, &n));
    uint64_t state = 0;
    return L.actor_state >= 0 && rdc(a, n, static_cast<uint32_t>(L.actor_state), &state) && ((state >> L.dead_bit) & 1);
}

bool alive(EntityState& st, uintptr_t w) {
    uintptr_t ti = 0;
    return seh_record_template(w, st.e, &ti) && ti && ti == st.template_info;
}

EntityState* state_of(KilnEntity e, bool create) {
    auto it = g_ents.find(e);
    if (it != g_ents.end()) {
        if (alive(it->second, world())) return &it->second;
        // stale (despawned and the id reused before the Pre check): drop it
        for (auto& c : it->second.copies) g_free.push_back({c.data, kiln::play_clock.ms() + kFreeDelayMs, c.nearby});
        g_ents.erase(it);
    }
    if (!create) return nullptr;
    uintptr_t ti = 0;
    if (!seh_record_template(world(), e, &ti) || !ti) return nullptr;
    EntityState s;
    s.e = e;
    s.template_info = ti;
    return &g_ents.emplace(e, std::move(s)).first->second;
}

void drop_if_empty(KilnEntity e) {
    auto it = g_ents.find(e);
    if (it != g_ents.end() && it->second.fields.empty() && it->second.copies.empty()) g_ents.erase(it);
}

// ---- private copies ----

std::string split_component(std::string_view component, std::string_view path, std::string* comp_out) {
    if (!component.empty()) {
        *comp_out = std::string(component);
        return std::string(path);
    }
    const size_t dot = path.find('.');
    if (dot == std::string_view::npos) return {};
    *comp_out = std::string(path.substr(0, dot));
    return std::string(path.substr(dot + 1));
}

// A copy with self-relative fields must lie within an s32 of the template's arrays (rebase_relative), and the heap can
// be far more than 2 GB from the game's resources under high-entropy ASLR: such a copy gets its own allocation granule
// within 1 GB of the template data, as kiln.ui's code copies do near the image. Null when none is free there.
uint8_t* alloc_near(const void* original, size_t size) {
    SYSTEM_INFO si{};
    GetSystemInfo(&si);
    const uintptr_t gran = si.dwAllocationGranularity ? si.dwAllocationGranularity : 0x10000;
    const uintptr_t o = reinterpret_cast<uintptr_t>(original), reach = 0x40000000;
    int budget = 4096;  // VirtualQuery calls: never a long scan
    for (uintptr_t a = o & ~(gran - 1); a > gran && o - a < reach && budget-- > 0;) {  // downwards
        MEMORY_BASIC_INFORMATION m{};
        if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof m)) break;
        if (m.State == MEM_FREE) {
            if (void* p = VirtualAlloc(reinterpret_cast<void*>(a), size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE))
                return static_cast<uint8_t*>(p);
            a -= gran;
        } else {
            const uintptr_t base = reinterpret_cast<uintptr_t>(m.AllocationBase) & ~(gran - 1);
            a = base > gran && base < a ? base - gran : a - gran;
        }
    }
    for (uintptr_t a = (o + gran) & ~(gran - 1); a - o < reach && budget-- > 0;) {  // upwards
        MEMORY_BASIC_INFORMATION m{};
        if (!VirtualQuery(reinterpret_cast<void*>(a), &m, sizeof m)) break;
        if (m.State == MEM_FREE)
            if (void* p = VirtualAlloc(reinterpret_cast<void*>(a), size, MEM_RESERVE | MEM_COMMIT, PAGE_READWRITE))
                return static_cast<uint8_t*>(p);
        const uintptr_t next = (reinterpret_cast<uintptr_t>(m.BaseAddress) + m.RegionSize + gran - 1) & ~(gran - 1);
        if (next <= a) break;
        a = next;
    }
    return nullptr;
}

void free_copy(uint8_t* p, bool nearby) {
    if (!p) return;
    if (nearby) VirtualFree(p, 0, MEM_RELEASE);
    else _aligned_free(p);
}

void** slot_of(KilnEntity e, uint32_t hash) {
    void** s = nullptr;
    if (!seh_template_slot(world(), hash, e, &s)) return nullptr;
    return s;
}

void write_override(Copy& c, FieldOv& f) {
    if (f.stack.empty()) {
        // back to the shared template's current value
        seh_read(static_cast<uint8_t*>(c.original) + f.ref.offset, c.data + f.ref.offset, f.ref.bytes);
    } else {
        std::memcpy(c.data + f.ref.offset, f.stack.back().second.data(), f.ref.bytes);
    }
}

// Returns the copy's slot to the shared data (when it still points at the copy) and queues the copy for freeing.
void retire_copy(KilnEntity e, Copy& c, bool entity_alive) {
    if (entity_alive) {
        void** s = slot_of(e, c.hash);
        void* cur = nullptr;
        if (s && seh_read(s, &cur, 8) && cur == c.data) seh_write(s, &c.original, 8);
        mark_request(e, MK_AI);
    }
    g_free.push_back({c.data, kiln::play_clock.ms() + kFreeDelayMs, c.nearby});
    c.data = nullptr;
}

}  // namespace

// ---------------------------------------------------------------------------------------------- values ----

KilnResult layer_set(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v) {
    if (!v || field == 0 || field >= KILN_CF_COUNT || (field != KILN_CF_RESIST && index != 0) || index >= 19)
        return KILN_ERR_INVALID_ARGUMENT;
    KilnCreatureValue cur{};
    if (!read_field(e, field, index, &cur)) return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    if (field == KILN_CF_TOP_SPEED &&
        (!owner || !(v->number >= 0.0 && v->number <= double{std::numeric_limits<float>::max()})))
        return KILN_ERR_INVALID_ARGUMENT;  // a top speed is somebody's, and can be taken back
    if (owner == 0) {  // direct write, no layer
        FieldState tmp;
        if (field == KILN_CF_SPEED) {
            uint32_t n = 0;
            auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
            for (int s : kSpeedSlots) rdc(c, n, 8 + 4 * s, &tmp.speed_orig[s]);
        }
        return write_field(e, field, index, *v, &tmp, true, 0) ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    }
    EntityState* st = state_of(e, true);
    if (!st) return KILN_ERR_NOT_FOUND;
    const bool fresh = !st->fields.count(key(field, index));
    FieldState& fs = st->fields[key(field, index)];
    if (fresh) {
        fs.original = cur;
        if (is_speed(field)) {
            const FieldState* other = field_of(*st, field == KILN_CF_SPEED ? KILN_CF_TOP_SPEED : KILN_CF_SPEED);
            if (other) {  // the body's own speeds are the ones before either of them
                std::memcpy(fs.speed_orig, other->speed_orig, sizeof fs.speed_orig);
            } else {
                uint32_t n = 0;
                auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
                for (int s : kSpeedSlots) rdc(c, n, 8 + 4 * s, &fs.speed_orig[s]);
            }
        }
    }
    auto it = std::find_if(fs.stack.begin(), fs.stack.end(), [&](const Layer& l) { return l.owner == owner; });
    const auto had_at = it - fs.stack.begin();
    std::optional<Layer> had;  // what this owner had set before: it stays when the new value is refused
    if (it != fs.stack.end()) {
        had = *it;
        fs.stack.erase(it);
    }
    // an owner's layer goes beneath the Gate's (the Gate's layer stays on top: creatureState's two stacks)
    const bool under_gate = owner != kGateLayer && !fs.stack.empty() && fs.stack.back().owner == kGateLayer;
    const size_t at = under_gate ? fs.stack.size() - 1 : fs.stack.size();
    fs.stack.insert(fs.stack.begin() + static_cast<std::ptrdiff_t>(at), Layer{owner, *v});
    // validate by writing; on refusal drop the layer again (under the Gate's layer: validated, then the Gate's put back)
    bool ok;
    if (is_mask(field)) {
        apply(*st, field, index, fs);
        ok = true;
    } else if (is_speed(field)) {
        ok = write_speeds(*st, field, v->number, owner);
        if (ok && under_gate) apply(*st, field, index, fs);
    } else {
        ok = write_field(e, field, index, *v, &fs, true, owner);
        if (ok && under_gate) apply(*st, field, index, fs);
    }
    if (!ok) {
        fs.stack.erase(fs.stack.begin() + static_cast<std::ptrdiff_t>(at));
        if (had) fs.stack.insert(fs.stack.begin() + had_at, *had);
        apply(*st, field, index, fs);
        if (fs.stack.empty()) st->fields.erase(key(field, index));
        drop_if_empty(e);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if ((is_mask(field) || field == KILN_CF_HOME) && !st->before_first_step) st->before_first_step = brain_not_started(e);
    return KILN_OK;
}

KilnResult layer_get(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out) {
    if (!out || field == 0 || field >= KILN_CF_COUNT) return KILN_ERR_INVALID_ARGUMENT;
    EntityState* st = state_of(e, false);
    FieldState* fs = nullptr;
    if (st) {
        auto it = st->fields.find(key(field, index));
        if (it != st->fields.end()) fs = &it->second;
    }
    if (!read_field(e, field, index, out, fs)) return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    // under a top speed the walk speed no longer says what the factor is
    if (field == KILN_CF_SPEED && st && field_of(*st, KILN_CF_TOP_SPEED)) out->number = top_layer(fs, 1.0);
    return KILN_OK;
}

KilnResult layer_gate_set(KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v) {
    if (v) return layer_set(kGateLayer, e, field, index, v);
    return layer_reset(kGateLayer, e, field, index, nullptr);
}

KilnResult layer_gate_below(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out) {
    if (!out || field == 0 || field >= KILN_CF_COUNT || (field != KILN_CF_RESIST && index != 0) || index >= 19)
        return KILN_ERR_INVALID_ARGUMENT;
    if (EntityState* st = state_of(e, false)) {
        auto it = st->fields.find(key(field, index));
        if (it != st->fields.end()) {
            const auto& stk = it->second.stack;
            const size_t n = !stk.empty() && stk.back().owner == kGateLayer ? stk.size() - 1 : stk.size();
            if (is_mask(field)) {
                uint32_t u = 0;
                for (size_t i = 0; i < n; ++i) u |= static_cast<uint32_t>(static_cast<int64_t>(stk[i].v.number));
                *out = KilnCreatureValue{};
                out->number = u;
                return KILN_OK;
            }
            if (is_speed(field)) {
                *out = KilnCreatureValue{};
                out->number = n ? stk[n - 1].v.number : field == KILN_CF_SPEED ? 1.0 : -1.0;
                return KILN_OK;
            }
            *out = n ? stk[n - 1].v : it->second.original;
            return KILN_OK;
        }
    }
    return layer_get(e, field, index, out);
}

namespace {
uint32_t reset_in(EntityState& st, KilnOwner owner, uint32_t field, uint32_t index, bool entity_alive) {
    uint32_t n = 0;
    for (auto it = st.fields.begin(); it != st.fields.end();) {
        const uint32_t f = it->first >> 8, idx = it->first & 0xFF;
        if (field && (f != field || (field == KILN_CF_RESIST && idx != index))) {
            ++it;
            continue;
        }
        auto& stk = it->second.stack;
        const size_t before = stk.size();
        if (owner) stk.erase(std::remove_if(stk.begin(), stk.end(), [&](const Layer& l) { return l.owner == owner; }), stk.end());
        else stk.clear();
        n += static_cast<uint32_t>(before - stk.size());
        if (before != stk.size() && entity_alive) apply(st, f, idx, it->second);
        if (stk.empty()) it = st.fields.erase(it);
        else ++it;
    }
    return n;
}

uint32_t copy_reset_in(EntityState& st, KilnOwner owner, std::string_view comp, std::string_view path, bool entity_alive) {
    uint32_t n = 0;
    for (auto ci = st.copies.begin(); ci != st.copies.end();) {
        Copy& c = *ci;
        if (!comp.empty() && _stricmp(c.component.c_str(), std::string(comp).c_str()) != 0) {
            ++ci;
            continue;
        }
        // what enemy_scaling reads before and after (an owner's layer under another one's changes nothing)
        const bool is_scaling = c.hash == H::EnemyScaling && entity_alive;
        const uint32_t scaling_size = c.type.size;
        const std::vector<uint8_t> scaling_before = is_scaling ? scaling_view(st.e, scaling_size) : std::vector<uint8_t>{};
        bool changed = false;
        for (auto fi = c.fields.begin(); fi != c.fields.end();) {
            if (!path.empty() && _stricmp(fi->path.c_str(), std::string(path).c_str()) != 0) {
                ++fi;
                continue;
            }
            const size_t before = fi->stack.size();
            if (owner) fi->stack.erase(std::remove_if(fi->stack.begin(), fi->stack.end(), [&](auto& l) { return l.first == owner; }), fi->stack.end());
            else fi->stack.clear();
            n += static_cast<uint32_t>(before - fi->stack.size());
            if (before != fi->stack.size() && c.data) {
                write_override(c, *fi);
                changed = true;
            }
            if (fi->stack.empty()) fi = c.fields.erase(fi);
            else ++fi;
        }
        if (c.fields.empty()) {
            retire_copy(st.e, c, entity_alive);
            ci = st.copies.erase(ci);
        } else {
            ++ci;
        }
        if (changed && is_scaling) scaling_changed(st.e, scaling_before, scaling_view(st.e, scaling_size));
    }
    return n;
}
}  // namespace

KilnResult layer_reset(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, uint32_t* out_count) {
    uint32_t n = 0;
    if (e == 0) {
        for (auto& [id, st] : g_ents) n += reset_in(st, owner, field, index, alive(st, world()));
        for (auto it = g_ents.begin(); it != g_ents.end();)
            it = it->second.fields.empty() && it->second.copies.empty() ? g_ents.erase(it) : std::next(it);
    } else if (EntityState* st = state_of(e, false)) {
        n = reset_in(*st, owner, field, index, true);
        drop_if_empty(e);
    }
    if (out_count) *out_count = n;
    return KILN_OK;
}

// ---------------------------------------------------------------------------------------------- copies ----

namespace {
// The creature has no template slot of `comp`: it is gone, or it lacks the component. When it has the component itself,
// that one exists per creature only (Health, Movement, FriendSensor): a wrong name in a mod, said once for each.
KilnResult no_template_slot(KilnEntity e, const char* call, const std::string& comp) {
    static std::vector<uint32_t> said;  // tick thread
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    const uint32_t hash = ecs_hash(comp);
    if (component(e, hash) && std::find(said.begin(), said.end(), hash) == said.end()) {
        said.push_back(hash);
        KC_W("%s: %s exists per creature only, no template gives it settings (asked for on entity %u; said once for each "
             "component)", call, comp.c_str(), e);
    }
    return KILN_ERR_UNAVAILABLE;
}
}  // namespace

KilnResult copy_set(KilnOwner owner, KilnEntity e, std::string_view component_in, std::string_view path_in,
                    std::string_view value) {
    if (!F.slots || !F.reflection) return KILN_ERR_UNAVAILABLE;
    std::string comp;
    const std::string path = split_component(component_in, path_in, &comp);
    if (comp.empty() || path.empty()) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t hash = ecs_hash(comp);
    TypeInfo type;
    std::string err;
    if (!type_info(component_qname(comp), &type, &err)) {
        KC_W("ai_set %s.%s on %u: %s", comp.c_str(), path.c_str(), e, err.c_str());
        return KILN_ERR_NOT_FOUND;
    }
    FieldRef ref;
    if (!resolve_path(type, path, &ref, &err)) {
        KC_W("ai_set %s.%s on %u: %s", comp.c_str(), path.c_str(), e, err.c_str());
        return KILN_ERR_INVALID_ARGUMENT;
    }
    void** slot = slot_of(e, hash);
    void* cur = nullptr;
    if (!slot) return no_template_slot(e, "ai_set", comp);
    if (!seh_read(slot, &cur, 8) || !cur) return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    // what enemy_scaling reads before this edit
    const bool is_scaling = hash == H::EnemyScaling;
    const std::vector<uint8_t> scaling_before = is_scaling ? scaling_view(e, type.size) : std::vector<uint8_t>{};
    EntityState* st = state_of(e, owner != 0);
    if (owner == 0) {
        // no layer: write the value into the entity's private copy if it has one, else refuse (would edit the template)
        if (!st) return KILN_ERR_INVALID_ARGUMENT;
        auto ci = std::find_if(st->copies.begin(), st->copies.end(), [&](const Copy& c) { return c.hash == hash; });
        if (ci == st->copies.end()) return KILN_ERR_INVALID_ARGUMENT;
        if (!parse_value(ref, value, ci->data + ref.offset, &err)) return KILN_ERR_INVALID_ARGUMENT;
        if (is_scaling) scaling_changed(e, scaling_before, scaling_view(e, type.size));
        return KILN_OK;
    }
    if (!st) return KILN_ERR_NOT_FOUND;
    auto ci = std::find_if(st->copies.begin(), st->copies.end(), [&](const Copy& c) { return c.hash == hash; });
    // parse first, against the bytes the entity reads now (relative flag edits start from there)
    std::vector<uint8_t> bytes(ref.bytes);
    if (!seh_read(static_cast<uint8_t*>(ci != st->copies.end() ? ci->data : cur) + ref.offset, bytes.data(), ref.bytes))
        return KILN_ERR_INTERNAL;
    if (!parse_value(ref, value, bytes.data(), &err)) {
        KC_W("ai_set %s.%s = '%.*s' on %u: %s", comp.c_str(), path.c_str(), static_cast<int>(value.size()),
             value.data(), e, err.c_str());
        drop_if_empty(e);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (ci == st->copies.end()) {
        Copy c;
        c.hash = hash;
        c.component = comp;
        c.type = type;
        c.original = cur;
        // the game's bytes, with the arrays still the template's (a plain copy would read them next to the copy):
        // a type with arrays is copied near the template data
        if (!relative_fields(type, &c.relative, &err)) {
            KC_W("ai_set %s.%s on %u: no private copy: %s", comp.c_str(), path.c_str(), e, err.c_str());
            drop_if_empty(e);
            return KILN_ERR_UNAVAILABLE;
        }
        const size_t bytes = type.size ? type.size : 16;
        if (!c.relative.empty()) c.nearby = (c.data = alloc_near(cur, bytes)) != nullptr;
        if (!c.data) c.data = static_cast<uint8_t*>(_aligned_malloc(bytes, 16));
        if (!c.data) return KILN_ERR_INTERNAL;
        if (const KilnResult r = copy_component(type, cur, c.data, &c.relative, &err); r != KILN_OK) {
            if (r == KILN_ERR_UNAVAILABLE) KC_W("ai_set %s.%s on %u: no private copy: %s", comp.c_str(), path.c_str(), e, err.c_str());
            free_copy(c.data, c.nearby);
            drop_if_empty(e);
            return r;
        }
        if (!seh_write(slot, &c.data, 8)) {
            free_copy(c.data, c.nearby);
            return KILN_ERR_INTERNAL;
        }
        st->copies.push_back(std::move(c));
        ci = st->copies.end() - 1;
        KC_D("entity %u reads a private %s copy now (%u bytes)", e, comp.c_str(), type.size);
    }
    auto fi = std::find_if(ci->fields.begin(), ci->fields.end(),
                           [&](const FieldOv& f) { return _stricmp(f.path.c_str(), path.c_str()) == 0; });
    if (fi == ci->fields.end()) {
        ci->fields.push_back(FieldOv{path, ref, {}});
        fi = ci->fields.end() - 1;
    }
    auto li = std::find_if(fi->stack.begin(), fi->stack.end(), [&](auto& l) { return l.first == owner; });
    if (li != fi->stack.end()) fi->stack.erase(li);
    fi->stack.emplace_back(owner, std::move(bytes));
    write_override(*ci, *fi);
    if (is_scaling) scaling_changed(e, scaling_before, scaling_view(e, type.size));
    mark_request(e, MK_AI);
    return KILN_OK;
}

KilnResult copy_get(KilnEntity e, std::string_view component_in, std::string_view path_in, std::string* out,
                    uint32_t* is_private) {
    if (is_private) *is_private = 0;
    if (!F.reflection) return KILN_ERR_UNAVAILABLE;
    std::string comp;
    const std::string path = split_component(component_in, path_in, &comp);
    if (comp.empty() || path.empty()) return KILN_ERR_INVALID_ARGUMENT;
    TypeInfo type;
    std::string err;
    FieldRef ref;
    if (!type_info(component_qname(comp), &type, &err)) return KILN_ERR_NOT_FOUND;
    if (!resolve_path(type, path, &ref, &err)) return KILN_ERR_INVALID_ARGUMENT;
    // through the slot, as copy_set: the game's own read hands out a pointer for a component without a template part too
    void* data = nullptr;
    void** slot = F.slots ? slot_of(e, ecs_hash(comp)) : nullptr;
    if (F.slots && !slot) return no_template_slot(e, "ai_get", comp);
    if (!(F.slots ? seh_read(slot, &data, 8) : seh_template_component(world(), ecs_hash(comp), e, &data)) || !data)
        return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    uint8_t buf[16];
    if (!seh_read(static_cast<uint8_t*>(data) + ref.offset, buf, ref.bytes)) return KILN_ERR_INTERNAL;
    *out = format_value(ref, buf);
    if (is_private) {
        if (EntityState* st = state_of(e, false))
            for (auto& c : st->copies)
                if (c.hash == ecs_hash(comp) && c.data == data) *is_private = 1;
    }
    return KILN_OK;
}

KilnResult copy_reset(KilnOwner owner, KilnEntity e, std::string_view comp_in, std::string_view path_in,
                      uint32_t* out_count) {
    std::string comp;
    std::string path;
    if (!comp_in.empty() || !path_in.empty()) {
        path = split_component(comp_in, path_in, &comp);
        if (comp.empty()) comp = std::string(comp_in.empty() ? path_in : comp_in);  // component only
    }
    uint32_t n = 0;
    if (e == 0) {
        const uintptr_t w = world();
        for (auto& [id, st] : g_ents) n += copy_reset_in(st, owner, comp, path, alive(st, w));
        for (auto it = g_ents.begin(); it != g_ents.end();)
            it = it->second.fields.empty() && it->second.copies.empty() ? g_ents.erase(it) : std::next(it);
    } else if (EntityState* st = state_of(e, false)) {
        n = copy_reset_in(*st, owner, comp, path, true);
        drop_if_empty(e);
    }
    if (out_count) *out_count = n;
    return KILN_OK;
}

KilnResult copy_refresh(KilnEntity e, uint32_t* out_count) {
    uint32_t n = 0;
    const uintptr_t w = world();
    for (auto& [id, st] : g_ents) {
        if (e && id != e) continue;
        for (auto& c : st.copies) {
            if (!c.data) continue;
            // what enemy_scaling reads before and after
            const bool is_scaling = c.hash == H::EnemyScaling && alive(st, w);
            const std::vector<uint8_t> scaling_before = is_scaling ? scaling_view(st.e, c.type.size) : std::vector<uint8_t>{};
            if (!seh_read(c.original, c.data, c.type.size)) continue;
            if (!rebase_relative(c.data, c.original, c.type.size, c.relative)) {
                blank_relative(c.data, c.type.size, c.relative);  // no arrays rather than another entity's bytes
                KC_W("entity %u: its %s copy no longer reaches the template's arrays; they read empty", st.e, c.component.c_str());
            }
            for (auto& f : c.fields) write_override(c, f);
            if (is_scaling) scaling_changed(st.e, scaling_before, scaling_view(st.e, c.type.size));
            ++n;
        }
    }
    if (out_count) *out_count = n;
    return KILN_OK;
}

bool is_private_copy(const void* p) {
    for (auto& [id, st] : g_ents)
        for (auto& c : st.copies)
            if (c.data == p) return true;
    return false;
}

bool layer_clear_guard_if_ai_off(KilnEntity e, KilnEntity target) {
    resolve_dyn();
    const int64_t off_en = g_off_enabled >= 0 ? g_off_enabled : rules_ai_switch_offset();
    if (g_off_guard < 0 || off_en < 0) return false;
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    uint8_t enabled = 1;
    if (!d || !rdc(d, n, static_cast<uint32_t>(off_en), &enabled) || enabled != 0) return false;
    uint32_t cur = 0;
    if (!rdc(d, n, static_cast<uint32_t>(g_off_guard), &cur)) return false;
    if (cur != 0 && (target == 0 || cur == target)) {
        const uint32_t zero = 0;
        if (!wrc(d, n, static_cast<uint32_t>(g_off_guard), zero)) return false;
        mark_request(e, MK_AI);
    }
    return true;
}

// ---------------------------------------------------------------------------------------------- owners, Pre ----

uint32_t release_owner_now(KilnOwner owner) {
    if (!owner) return 0;
    uint32_t n = 0;
    const uintptr_t w = world();
    for (auto& [id, st] : g_ents) {
        const bool a = alive(st, w);
        n += reset_in(st, owner, 0, 0, a);
        n += copy_reset_in(st, owner, {}, {}, a);
    }
    for (auto it = g_ents.begin(); it != g_ents.end();)
        it = it->second.fields.empty() && it->second.copies.empty() ? g_ents.erase(it) : std::next(it);
    std::erase_if(g_field_warned, [owner](uint64_t k) { return (k >> 8) == owner; });
    ai_release_owner(owner);
    rules_release_owner(owner);
    brains_release_owner(owner);
    anim_state_release_owner(owner);
    hit_shapes_release_owner(owner);
    circling_release_owner(owner);
    if (n) KC_I("owner %llu released: %u change(s) reverted", static_cast<unsigned long long>(owner), n);
    return n;
}

void request_release(KilnOwner owner) {
    std::lock_guard lock(g_release_mu);
    g_release.push_back(owner);
}

void layers_pre() {
    kiln::play_clock.tick();
    {
        std::vector<KilnOwner> rel;
        {
            std::lock_guard lock(g_release_mu);
            rel.swap(g_release);
        }
        for (KilnOwner o : rel) release_owner_now(o);
    }
    const uintptr_t w = world();
    if (w) {
        for (auto it = g_ents.begin(); it != g_ents.end();) {
            EntityState& st = it->second;
            if (!alive(st, w)) {
                KC_D("entity %u is gone: %zu value(s) and %zu copy(ies) dropped", st.e, st.fields.size(), st.copies.size());
                for (auto& c : st.copies) g_free.push_back({c.data, kiln::play_clock.ms() + kFreeDelayMs, c.nearby});
                it = g_ents.erase(it);
                continue;
            }
            // a top speed ends with the creature's death, for every mod
            if (st.fields.count(key(KILN_CF_TOP_SPEED, 0)) && dead(st.e)) {
                reset_in(st, 0, KILN_CF_TOP_SPEED, 0, true);
                if (st.fields.empty() && st.copies.empty()) {
                    it = g_ents.erase(it);
                    continue;
                }
            }
            // a copy whose slot no longer points at it: re-point it (the engine re-initialized the slot) once
            for (auto& c : st.copies) {
                void** s = slot_of(st.e, c.hash);
                void* cur = nullptr;
                if (!s || !seh_read(s, &cur, 8) || cur == c.data) continue;
                if (!c.warned) {
                    KC_W("entity %u: its %s slot held 0x%llx instead of the private copy; re-pointed", st.e,
                         c.component.c_str(), static_cast<unsigned long long>(reinterpret_cast<uintptr_t>(cur)));
                    c.warned = true;
                }
                const bool is_scaling = c.hash == H::EnemyScaling;
                const std::vector<uint8_t> scaling_before = is_scaling ? scaling_view(st.e, c.type.size) : std::vector<uint8_t>{};
                if (cur) c.original = cur;
                seh_write(s, &c.data, 8);
                if (is_scaling) scaling_changed(st.e, scaling_before, scaling_view(st.e, c.type.size));
            }
            if (st.before_first_step && !brain_not_started(st.e)) brain_started(st);
            ++it;
        }
        // invalidations enemy_scaling took (lastLevel no longer Kiln's sentinel), or of entities that are gone
        for (auto it = g_scaling_pending.begin(); it != g_scaling_pending.end();) {
            uint32_t sn = 0, lv = 0;
            auto* sc = static_cast<uint8_t*>(component(it->first, H::Scaling, &sn));
            const bool waiting = sc && g_scaling.last_level >= 0 &&
                                 rdc(sc, sn, static_cast<uint32_t>(g_scaling.last_level), &lv) && lv == it->second.sentinel;
            it = waiting ? std::next(it) : g_scaling_pending.erase(it);
        }
    } else {
        g_scaling_pending.clear();
    }
    marks_expire();
    for (auto it = g_free.begin(); it != g_free.end();) {
        if (kiln::play_clock.ms() >= it->at) {
            free_copy(it->p, it->nearby);
            it = g_free.erase(it);
        } else {
            ++it;
        }
    }
}

void layers_info(KilnEntity e, KilnCreatureInfo* io) {
    resolve_dyn();
    auto it = g_ents.find(e);
    if (it != g_ents.end()) {
        uint32_t layers = 0;
        for (auto& [k, fs] : it->second.fields) layers += static_cast<uint32_t>(fs.stack.size());
        for (auto& c : it->second.copies)
            for (auto& f : c.fields) layers += static_cast<uint32_t>(f.stack.size());
        io->layers = layers;
        io->private_copies = static_cast<uint32_t>(it->second.copies.size());
        if (layers) io->flags |= KILN_CREATURE_I_LAYERS;
        if (!it->second.copies.empty()) io->flags |= KILN_CREATURE_I_PRIVATE;
        auto sp = it->second.fields.find(key(KILN_CF_SPEED, 0));
        if (field_of(it->second, KILN_CF_TOP_SPEED)) {
            io->speed_factor = static_cast<float>(top_layer(field_of(it->second, KILN_CF_SPEED), 1.0));
        } else if (sp != it->second.fields.end() && sp->second.speed_orig[3] > 0) {
            uint32_t n = 0;
            auto* c = static_cast<uint8_t*>(component(e, H::Movement, &n));
            float walk = 0;
            if (rdc(c, n, 8 + 12, &walk)) io->speed_factor = walk / sp->second.speed_orig[3];
        }
    }
    uint32_t n = 0;
    auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n));
    if (d) {
        float p[3];
        if (g_off_home >= 0 && static_cast<uint32_t>(g_off_home) + 12 <= n && seh_read(d + g_off_home, p, 12))
            io->home = KilnVec3{p[0], p[1], p[2]};
        if (g_off_guard >= 0) rdc(d, n, static_cast<uint32_t>(g_off_guard), &io->guard);
    }
}

void layers_top_speeds(std::vector<TopSpeed>* out) {
    for (const auto& [id, st] : g_ents) {
        const double top = top_layer(field_of(st, KILN_CF_TOP_SPEED), -1.0);
        if (top >= 0.0) out->push_back({id, static_cast<float>(top * top_layer(field_of(st, KILN_CF_SPEED), 1.0))});
    }
}

bool layers_own_run(KilnEntity e, float* out) {
    EntityState* st = state_of(e, false);
    if (!st) return false;
    const FieldState* fs = field_of(*st, KILN_CF_SPEED);
    if (!fs) fs = field_of(*st, KILN_CF_TOP_SPEED);  // 1.0: a top speed changes the same slots
    if (!fs) return false;
    *out = fs->speed_orig[4];  // Movement's run slot
    return true;
}

void layers_stats(uint32_t* entities, uint32_t* layers, uint32_t* copies, uint32_t* pending_free) {
    uint32_t l = 0, c = 0;
    for (auto& [id, st] : g_ents) {
        for (auto& [k, fs] : st.fields) l += static_cast<uint32_t>(fs.stack.size());
        for (auto& cp : st.copies) {
            ++c;
            for (auto& f : cp.fields) l += static_cast<uint32_t>(f.stack.size());
        }
    }
    *entities = static_cast<uint32_t>(g_ents.size());
    *layers = l;
    *copies = c;
    *pending_free = static_cast<uint32_t>(g_free.size());
}

// ---------------------------------------------------------------------------------------------- marks ----

void mark_request(KilnEntity e, uint32_t comps) {
    std::lock_guard lock(g_mark_mu);
    auto& m = g_marks[e];
    m.comps |= comps;
    m.step = g_step;
    g_marks_pending.store(true, std::memory_order_release);
}

// The marks programs run once per slice (archetype group), possibly in parallel: each slice takes a snapshot, marks
// its component on the entities it iterates and clears only its bit; unseen requests stay until expiry or world end.
// Requests come from the tick thread outside world jobs, not concurrently with these worker snapshots/completions.
void mark_snapshot(std::unordered_map<KilnEntity, uint32_t>* out) {
    std::lock_guard lock(g_mark_mu);
    out->clear();
    for (auto& [e, m] : g_marks) (*out)[e] = m.comps;
}

void mark_done(const std::vector<KilnEntity>& done, uint32_t bits) {
    std::lock_guard lock(g_mark_mu);
    for (KilnEntity e : done) {
        auto it = g_marks.find(e);
        if (it != g_marks.end() && !(it->second.comps &= ~bits)) g_marks.erase(it);
    }
    g_marks_pending.store(!g_marks.empty(), std::memory_order_release);
}

void marks_expire() {
    std::lock_guard lock(g_mark_mu);
    for (auto it = g_marks.begin(); it != g_marks.end();)
        it = g_step - it->second.step > 100 ? g_marks.erase(it) : std::next(it);
    g_marks_pending.store(!g_marks.empty(), std::memory_order_release);
}

void marks_clear() {
    std::lock_guard lock(g_mark_mu);
    g_marks.clear();
    g_marks_pending.store(false, std::memory_order_release);
}

bool marks_pending() { return g_marks_pending.load(std::memory_order_acquire); }

}  // namespace kcr
