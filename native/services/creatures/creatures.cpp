// SPDX-License-Identifier: MIT
// kiln.creatures: per-creature runtime (values with owner layers, private template copies), the creature catalog,
// AI state/target events, commands, the lab readiness switch. Contract: native/core/abi/services/kiln_creatures.h;
// evidence: docs/re/creatures.md; usage: docs/kiln/services/creatures.md.
// gate: binder creatureState (kiln.creatures' per-entity values: the old owner layers and the Gate's layer above them;
// the old API's writes are journaled under their mod through ../combat/gate_note.h)
// gate: raw-function reads non-function .data global creatures/TransitionTable via api->symbol
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <unordered_set>

#include "../combat/gate_note.h"
#include "game_functions/content.g.h"
#include "game_functions/creatures.g.h"
#include "game_functions/gameplay.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "hit_shapes.h"
#include "internal.h"
#include "kiln_creatures_internal.h"
#include "xp_factor.h"
#include "../owner_retire.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

namespace kcr {

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
kc::gatenote::Notes g_gate_notes;  // the old API's writes, journaled in the Gate's creatureState
uint64_t g_step = 0;
Layout L;
Fns fn;
Features F;

void logf(int level, const char* fmt, ...) {
    char buf[1024];
    std::va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n >= static_cast<int>(sizeof buf)) n = sizeof buf - 1;
    if (g_api) g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

int64_t m_to_fixed(double m) { return static_cast<int64_t>(std::llround(m * 4294967296.0)); }

bool on_tick() { return g_api && g_api->on_tick_thread && g_api->on_tick_thread(); }
uintptr_t world() { return g_api && g_api->server_world ? g_api->server_world() : 0; }

void* component(KilnEntity e, uint32_t hash, uint32_t* size) {
    if (size) *size = 0;
    void* p = nullptr;
    uint32_t n = 0;
    if (!seh_component(world(), hash, e, &p, &n)) return nullptr;
    if (size) *size = n;
    return p;
}

const void* template_value(KilnEntity e, uint32_t hash) {
    const auto* w = g_api && g_api->service ? static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1)) : nullptr;
    if (!w || w->header.size < offsetof(KilnWorldApi, template_component) + sizeof(void*) || !w->template_component) return nullptr;
    uint32_t size = 0;
    return w->template_component(e, hash, &size);
}

bool entity_exists(KilnEntity e) {
    uintptr_t ti = 0;
    return e && seh_record_template(world(), e, &ti) && ti;
}

namespace {

const KilnSpawnApi* g_spawn = nullptr;
uint32_t g_arsenal_count = 0;
bool g_arsenals_checked = false;
bool g_ready = false;

bool sym(const char* name, uintptr_t* out) {
    return g_api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out;
}
bool cst(const char* name, int64_t* out) {
    return g_api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}
bool feat(const char* name) { return g_api->feature(KilnStr{name, std::strlen(name)}); }

void resolve() {
    namespace gf = kiln::gate::functions;
    uintptr_t a = 0;
    if (cst("world.storage", &L.world_storage) && gf::world::getComponent::is_resolved()) {
        F.components = true;
    }
    if (feat("creatures.slots") && gf::world::getTemplateComponent::is_resolved()) {
        F.slots = F.components && gf::items::componentMapFind::is_resolved() &&
                  gf::creatures::entityMapFind::is_resolved() &&
                  cst("creatures/registry.tpl_map", &L.tpl_map) && cst("creatures/storage.entity_map", &L.entity_map) &&
                  cst("creatures/map.cap", &L.map_cap) && cst("creatures/map.values", &L.map_values) &&
                  cst("creatures/record.archetype", &L.rec_archetype) && cst("creatures/record.index", &L.rec_index) &&
                  cst("creatures/record.chunk", &L.rec_chunk) && cst("creatures/archetype.tpl_columns", &L.tpl_columns);
        int64_t rt = 0;
        if (cst("spawn/record.template", &rt)) L.rec_template = rt;
    }
    if (feat("creatures.ai")) {
        F.ai = gf::creatures::setState::tap_entry::is_resolved() &&
               gf::creatures::handleCondition::tap_entry::is_resolved() &&
               gf::creatures::behaviorUpdate::tap_entry::is_resolved() &&
               gf::world::currentEntityId::is_resolved() &&
               cst("creatures/ctx.dyn", &L.ctx_dyn) && cst("creatures/ctx.tpl", &L.ctx_tpl) &&
               cst("creatures/ctx.program", &L.ctx_program) && cst("creatures/fsm.conditions", &L.conditions) &&
               cst("creatures/dyn.enabled_features", &L.dyn_enabled) &&
               cst("creatures/dyn.disabled_features", &L.dyn_disabled) &&
               cst("creatures/tpl.enabled_features", &L.tpl_enabled);
    } else {
        cst("creatures/dyn.enabled_features", &L.dyn_enabled);
        cst("creatures/dyn.disabled_features", &L.dyn_disabled);
    }
    if (feat("creatures.table") && sym("creatures/TransitionTable", &a)) {
        fn.transition_table = a;
        F.table = true;
    }
    F.ready = feat("creatures.ready") && cst("creatures/actor.state", &L.actor_state) &&
              cst("creatures/actor.ready_bit", &L.ready_bit) && L.ready_bit >= 0 && L.ready_bit < 64;
    if (feat("creatures.arsenals") && gf::creatures::arsenalFind::is_resolved()) {
        cst("creatures/arsenals.data", &L.arsenals_data);
        F.arsenals = true;
    }
    if (feat("creatures.reflection") && gf::content::typeByHash::is_resolved()) {
        F.reflection = cst("creatures/type.hash", &L.type_hash) && cst("creatures/type.qname", &L.type_qname) &&
                       cst("creatures/type.inner", &L.type_inner) && cst("creatures/type.size", &L.type_size) &&
                       cst("creatures/type.count", &L.type_count) && cst("creatures/type.kind", &L.type_kind) &&
                       cst("creatures/type.fields", &L.type_fields) && cst("creatures/type.enum_values", &L.type_enums) &&
                       cst("creatures/field.stride", &L.field_stride) && cst("creatures/field.type", &L.field_type) &&
                       cst("creatures/field.offset", &L.field_offset) && cst("creatures/enum.stride", &L.enum_stride) &&
                       cst("creatures/enum.value", &L.enum_value);
    }
    if (feat("creatures.commands")) {
        F.commands = gf::gameplay::emitEvent::is_resolved() && gf::gameplay::jobProgramId::is_resolved() &&
                     gf::gameplay::jobEventBuffer::is_resolved();
    }
}

void check_arsenals() {
    if (g_arsenals_checked || !F.arsenals) return;
    const uintptr_t w = world();
    if (!w) return;
    g_arsenals_checked = true;
    const uintptr_t reg = g_api->singleton(w, kstr("g38_enemy::EnemyArsenalRegistry"));
    uint8_t* data = nullptr;
    uint32_t blob[2] = {};
    if (!reg || !seh_read(reinterpret_cast<void*>(reg + L.arsenals_data), &data, 8) || !data ||
        !seh_read(data, blob, 8) || blob[0] != 8 || blob[1] == 0 || blob[1] > 100000) {
        KC_W("arsenal registry: unexpected layout (singleton 0x%llx); arsenal lookups off",
             static_cast<unsigned long long>(reg));
        F.arsenals = false;
        return;
    }
    g_arsenal_count = blob[1];
}

void KILN_CALL on_pre(const KilnTickInfo* t, void*) {
    g_step = t ? t->step : g_step + 1;
    if (!world()) {
        hit_shapes_pre();  // clear tracked hit-shape bindings and pose map when a hosted world stops
        circling_pre();    // and the circle orders
        return;
    }
    if (!g_ready) {
        g_ready = true;
        check_arsenals();
        // The arsenal record layout and the rule offsets (AI switch, target hold, phases, buffs) come from the
        // reflection; read them now, not only when an arsenal is first written.
        if (F.reflection && !arsenal_layout_ready()) KC_W("arsenals: record layout unavailable: %s", arsenal_layout_error());
        KC_I("ready: slots %s, ai hooks %s, table %s, ready bit %s, arsenals %s (%u), reflection %s, commands %s, "
             "marks %s, lab readiness switch %s",
             F.slots ? "on" : "off", ai_hooks_on() ? "on" : "off", F.table ? "on" : "off", F.ready ? "on" : "off",
             F.arsenals ? "on" : "off", g_arsenal_count, F.reflection ? "on" : "off",
             program_commands_active() ? "on" : "off", program_marks_active() ? "on" : "off",
             lab_ready_switch() ? "ON (lab only)" : "off");
    }
    if (g_spawn && g_spawn->world_state && g_spawn->world_state() == KILN_SPAWN_WORLD_RUNNING) catalog_check_engine();
    motion_pre();
    layers_pre();
    top_speed_pre();
    arsenal_pre();
    rules_pre_work();
    ai_pre();
    brains_pre();
    anim_state_pre();
    hit_shapes_pre();
    circling_pre();
    rules_publish();
    rules_unhook_if_idle();
}

void KILN_CALL on_ready(void*) {
    if (!kiln::gate::functions::bound()) kiln::gate::functions::bind_from(g_api);
    g_spawn = static_cast<const KilnSpawnApi*>(g_api->service(kstr(KILN_SPAWN_SERVICE), 1));
    stats_init();  // creatures.stats: the formula values of the game's code (stats.cpp)
    catalog_init(g_spawn);
    const void* world_svc = g_api->service(kstr(KILN_WORLD_SERVICE), 1);
    program_register(world_svc);
    hit_shapes_init(world_svc);
    top_speed_init(static_cast<const KilnWorldApi*>(world_svc));
    brains_init(g_api);
    anim_state_init(g_api);
    anim_screen_init(g_api);
    motion_ready();
}

// ---------------------------------------------------------------------------------------------- the table ----

#define TICK_ONLY()                                \
    do {                                           \
        if (!on_tick()) return KILN_ERR_WRONG_THREAD; \
        if (!world()) return KILN_ERR_UNAVAILABLE; \
    } while (0)

KilnResult KILN_CALL t_status(KilnCreaturesStatus* out) {
    if (!out || out->size < 8) return KILN_ERR_INVALID_ARGUMENT;
    KilnCreaturesStatus s{};
    s.size = sizeof s;
    s.slots = F.slots;
    s.ai = ai_hooks_on();
    s.ready = F.ready;
    s.arsenals = F.arsenals;
    s.reflection = F.reflection;
    s.commands = program_commands_active();
    s.marks = program_marks_active();
    s.lab_ready = lab_ready_switch();
    s.catalog = catalog_count();
    catalog_stats(&s.catalog_loaded, &s.engine_creatures);
    s.arsenal_count = g_arsenal_count;
    layers_stats(&s.entities, &s.layers, &s.private_copies, &s.pending_free);
    s.state_changes = AS.state_changes.load();
    s.events_delivered = AS.delivered.load();
    s.events_dropped = AS.dropped.load();
    s.commands_sent = program_commands_sent();
    s.marks_written = program_marks_written();
    s.copy_reads = AS.copy_reads.load();
    stats_read(&s.health_growth_per_level, &s.attribute_points_per_level);
    const uint32_t keep = out->size;
    std::memcpy(out, &s, std::min<size_t>(keep, sizeof s));
    out->size = keep;
    return KILN_OK;
}

uint32_t KILN_CALL t_template_count() { return catalog_count(); }
KilnResult KILN_CALL t_template_at(uint32_t i, KilnCreatureTemplate* out) {
    if (!out || out->size < sizeof(KilnCreatureTemplate)) return KILN_ERR_INVALID_ARGUMENT;
    return catalog_at(i, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL t_template_get(const KilnGuid* g, KilnCreatureTemplate* out) {
    if (!g || !out || out->size < sizeof(KilnCreatureTemplate)) return KILN_ERR_INVALID_ARGUMENT;
    return catalog_get(g->b, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
KilnResult KILN_CALL t_template_find(KilnStr name, KilnCreatureTemplate* out) {
    if (!out || out->size < sizeof(KilnCreatureTemplate) || !name.len) return KILN_ERR_INVALID_ARGUMENT;
    return catalog_find(sv(name), out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_inspect(KilnEntity e, KilnCreatureInfo* out) {
    if (!out || out->size < sizeof(KilnCreatureInfo)) return KILN_ERR_INVALID_ARGUMENT;
    TICK_ONLY();
    if (!entity_exists(e)) return KILN_ERR_NOT_FOUND;
    KilnCreatureInfo i{};
    i.size = sizeof i;
    i.faction = 255;
    template_guid(e, i.template_guid.b);
    KilnCreatureTemplate t{};
    t.size = sizeof t;
    if (catalog_get(i.template_guid.b, &t)) i.kind = t.kind;
    uint32_t n = 0;
    if (auto* d = static_cast<uint8_t*>(component(e, H::Dyn, &n))) {
        i.flags |= KILN_CREATURE_I_AI;
        seh_read(d, &i.state, 1);
        if (L.dyn_enabled >= 0) seh_read(d + L.dyn_enabled, &i.features_enabled, 4);
        if (L.dyn_disabled >= 0) seh_read(d + L.dyn_disabled, &i.features_disabled, 4);
    }
    void* tpl = nullptr;
    if (L.tpl_enabled >= 0 && seh_template_component(world(), H::Tpl, e, &tpl) && tpl)
        seh_read(static_cast<uint8_t*>(tpl) + L.tpl_enabled, &i.features_template, 4);
    if (auto* ne = static_cast<uint8_t*>(component(e, H::NetEnemy, &n)); ne && n >= 8) {
        seh_read(ne + 1, &i.awareness_state, 1);
        seh_read(ne + 4, &i.awareness, 4);
    }
    KilnCreatureValue v{};
    if (layer_get(e, KILN_CF_FACTION, 0, &v) == KILN_OK) i.faction = static_cast<uint8_t>(v.number);
    if (auto* lv = static_cast<uint8_t*>(component(e, H::Level, &n)); lv && n >= 16) {
        seh_read(lv + 8, &i.level, 4);
        seh_read(lv + 12, &i.level_max, 4);
    }
    if (layer_get(e, KILN_CF_SCALE, 0, &v) == KILN_OK) i.scale = static_cast<float>(v.number);
    if (layer_get(e, KILN_CF_XP, 0, &v) == KILN_OK) i.xp_mod = static_cast<float>(v.number);
    if (layer_get(e, KILN_CF_DAMAGE, 0, &v) == KILN_OK) i.damage_multiplier = static_cast<float>(v.number);
    if (layer_get(e, KILN_CF_LOOT_LABELS, 0, &v) == KILN_OK) i.loot_labels = v.guid;
    if (layer_get(e, KILN_CF_LOOT_SLOTS, 0, &v) == KILN_OK) {
        i.loot_slots_min = static_cast<uint8_t>(v.vec.x);
        i.loot_slots_max = static_cast<uint8_t>(v.vec.y);
    }
    if (layer_get(e, KILN_CF_LOOT_DISABLED, 0, &v) == KILN_OK) i.loot_disabled = v.number != 0;
    i.speed_factor = 1;
    if (auto* h = static_cast<uint8_t*>(component(e, H::Health, &n)); h && n >= 40) {
        // Health attribute: slot 0 = current, slot 7 = Health_Max (attribute structure order, docs/re/creatures.md)
        uint16_t off = 0;
        seh_read(h + 4, &off, 2);
        if (off == 0 || off + 32u > n) off = 8;
        seh_read(h + off, &i.health, 4);
        seh_read(h + off + 7 * 4, &i.health_max, 4);
    }
    if (auto* a = static_cast<uint8_t*>(component(e, H::Actor, &n)); a && L.actor_state >= 0 &&
                                                                       static_cast<uint32_t>(L.actor_state) + 8 <= n) {
        uint64_t st = 0;
        if (seh_read(a + L.actor_state, &st, 8)) {
            if ((st >> L.dead_bit) & 1) i.flags |= KILN_CREATURE_I_DEAD;
            if (L.ready_bit >= 0 && ((st >> L.ready_bit) & 1)) i.flags |= KILN_CREATURE_I_READY;
        }
    }
    if (ai_forced(e)) i.flags |= KILN_CREATURE_I_FORCED;
    if (auto* st = static_cast<uint8_t*>(component(e, H::Targets, &n)); st) {
        // targets[0]: the root entity when the target is a part of one, else the entity itself (the game's own target
        // reads use targetEntityId; targetRootEntityId stays 0 for a creature fighting a creature)
        static int64_t off_root = -2, off_entity = -1;
        if (off_root == -2) {
            off_root = -1;
            TypeInfo ti;
            std::string err;
            FieldRef f;
            if (type_info("keen::ecs::SelectedTargets", &ti, &err)) {
                if (resolve_path(ti, "targets[0].targetRootEntityId", &f, &err)) off_root = f.offset;
                if (resolve_path(ti, "targets[0].targetEntityId", &f, &err)) off_entity = f.offset;
            }
        }
        if (off_root >= 0 && static_cast<uint32_t>(off_root) + 4 <= n) seh_read(st + off_root, &i.target, 4);
        if (!i.target && off_entity >= 0 && static_cast<uint32_t>(off_entity) + 4 <= n) seh_read(st + off_entity, &i.target, 4);
    }
    layers_info(e, &i);
    const uint32_t keep = out->size;
    std::memcpy(out, &i, std::min<size_t>(keep, sizeof i));
    out->size = keep;
    return KILN_OK;
}

// creatureState's name of a per-entity value (the Gate's journal of the old API's layers), "" for none
std::string gate_field_name(uint32_t field, uint32_t index) {
    switch (field) {
        case KILN_CF_LEVEL: return "level";
        case KILN_CF_FACTION: return "faction";
        case KILN_CF_SCALE: return "scale";
        case KILN_CF_XP: return "xpFactor";
        case KILN_CF_SPEED: return "speedFactor";
        case KILN_CF_DAMAGE: return "damageFactor";
        case KILN_CF_LOOT_DISABLED: return "loot.disabled";
        case KILN_CF_RESIST: {
            static constexpr std::pair<uint32_t, const char*> kResist[] = {
                {1, "physical"}, {2, "cut"}, {3, "pierce"}, {4, "blunt"}, {5, "wood"}, {6, "stone"}, {7, "metal"}, {8, "poison"},
                {9, "explosion"}, {10, "skillShot"}, {15, "fire"}, {16, "shroud"}, {17, "ice"}, {18, "lightning"}};
            for (const auto& [slot, name] : kResist)
                if (slot == index) return std::string("resist.") + name;
            return {};
        }
        default: return {};
    }
}
KilnContentValue gate_value(uint32_t field, const KilnCreatureValue& v) {
    KilnContentValue c{};
    if (field == KILN_CF_LOOT_DISABLED) c.type = KILN_CV_BOOL, c.i = v.number != 0, c.f = c.i;
    else if (field == KILN_CF_LEVEL || field == KILN_CF_FACTION) c.type = KILN_CV_INT, c.i = static_cast<int64_t>(std::llround(v.number)), c.f = static_cast<double>(c.i);
    else c.type = KILN_CV_FLOAT, c.f = v.number, c.i = static_cast<int64_t>(v.number);
    return c;
}

// An XP factor xp_factor.h held: one warning per mod, under the mod's own name. Tick thread.
void warn_xp_held(KilnOwner owner, double asked, double held) {
    static std::unordered_set<KilnOwner> warned;
    if (!warned.insert(owner).second) return;
    char line[256];
    const int n = std::snprintf(line, sizeof line,
                                "a creature's XP factor of %g is held at %g: the experience of a kill would not fit the "
                                "game's number (said once per mod)",
                                asked, held);
    if (n > 0) g_api->log(owner ? owner : g_owner, KILN_LOG_WARN, KilnStr{line, std::min(static_cast<size_t>(n), sizeof line - 1)});
}

KilnResult KILN_CALL t_set(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v) {
    TICK_ONLY();
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    KilnCreatureValue fits{};
    bool xp_held = false;
    const double asked = v ? v->number : 0;
    if (v && field == KILN_CF_XP) {
        fits = *v;
        fits.number = hold_xp_factor(asked);
        xp_held = fits.number != asked;  // NaN too
        v = &fits;
    }
    // the Gate (creatureState): the old API's layer stays kiln.creatures' own (the old stack, reverted by its own release);
    // the Gate journals it under the calling mod, as kept (kiln.creatures puts the value back itself)
    const std::string name = owner ? gate_field_name(field, index) : std::string();
    KilnCreatureValue before{};
    const bool noted = !name.empty() && layer_get(e, field, index, &before) == KILN_OK;
    const KilnResult rc = layer_set(owner, e, field, index, v);
    if (xp_held && rc == KILN_OK) warn_xp_held(owner, asked, fits.number);
    KilnCreatureValue after{};
    if (rc == KILN_OK && noted && layer_get(e, field, index, &after) == KILN_OK)
        g_gate_notes.once(owner, name, e, gate_value(field, before), gate_value(field, after), "CreatureRef", true);
    return rc;
}
KilnResult KILN_CALL t_gate_set(KilnOwner service, KilnEntity e, uint32_t field, uint32_t index, const KilnCreatureValue* v) {
    TICK_ONLY();
    if (!service) return KILN_ERR_INVALID_ARGUMENT;
    return layer_gate_set(e, field, index, v);
}
KilnResult KILN_CALL t_gate_below(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out) {
    TICK_ONLY();
    return layer_gate_below(e, field, index, out);
}
KilnResult KILN_CALL t_get(KilnEntity e, uint32_t field, uint32_t index, KilnCreatureValue* out) {
    TICK_ONLY();
    return layer_get(e, field, index, out);
}
KilnResult KILN_CALL t_reset(KilnOwner owner, KilnEntity e, uint32_t field, uint32_t index, uint32_t* n) {
    TICK_ONLY();
    return layer_reset(owner, e, field, index, n);
}

KilnResult KILN_CALL t_ai_set(KilnOwner owner, KilnEntity e, KilnStr comp, KilnStr path, KilnStr value) {
    TICK_ONLY();
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    return copy_set(owner, e, sv(comp), sv(path), sv(value));
}
KilnResult KILN_CALL t_ai_get(KilnEntity e, KilnStr comp, KilnStr path, char* buf, size_t cap, size_t* len,
                              uint32_t* is_private) {
    TICK_ONLY();
    std::string s;
    KilnResult r = copy_get(e, sv(comp), sv(path), &s, is_private);
    if (r != KILN_OK) return r;
    if (len) *len = s.size();
    if (!buf || cap < s.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, s.data(), s.size());
    buf[s.size()] = 0;
    return KILN_OK;
}
KilnResult KILN_CALL t_ai_reset(KilnOwner owner, KilnEntity e, KilnStr comp, KilnStr path, uint32_t* n) {
    TICK_ONLY();
    return copy_reset(owner, e, sv(comp), sv(path), n);
}
KilnResult KILN_CALL t_ai_refresh(KilnEntity e, uint32_t* n) {
    TICK_ONLY();
    return copy_refresh(e, n);
}
KilnResult KILN_CALL t_ai_fields(KilnStr comp, char* buf, size_t cap, size_t* len) {
    TypeInfo t;
    std::string err;
    if (!type_info(component_qname(sv(comp)), &t, &err)) return F.reflection ? KILN_ERR_NOT_FOUND : KILN_ERR_UNAVAILABLE;
    const std::string j = fields_json(t);
    if (len) *len = j.size();
    if (!buf || cap < j.size() + 1) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf, j.data(), j.size());
    buf[j.size()] = 0;
    return KILN_OK;
}

uint32_t KILN_CALL t_release_owner(KilnOwner owner) {
    anim_screen_release_owner(owner);
    if (!on_tick()) {
        request_release(owner);
        return 0;
    }
    return release_owner_now(owner);
}

// bugs-1206 (services/owner_retire.h, owner-retire-p2): the core revoked `owner` (a mod unloading, a plugin whose start
// failed, a stopped Greeneye generation). Admission closes here, on the revoking thread, never waiting: its rule job
// handlers start no more and their ids are free for its next generation (rules_close_owner), and its later set, ai_set,
// set_ready, arsenal_define, rules_job_handler, attack_override, attack_pick_arsenal, ai_switch (off), target_prefer,
// target_forget and villager_brain (on) answer KILN_ERR_REVOKED. The rest is release_owner's own path (layers, private
// copies, overrides, picks, claims, switches, brains, arsenals): tick-thread state whose revert writes game memory, so never in the observer,
// even on the tick thread: a task posted there runs it before the next Pre (no task could be posted: the next Pre's own
// queue, request_release). Nothing is left to drain: job threads only run inside the sim step, so a handler call that
// started before the close is over by then.
void owner_retired(KilnOwner owner) { t_release_owner(owner); }
void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    kiln::retire::mark(owner);
    rules_close_owner(owner);
    anim_screen_release_owner(owner);  // any thread; a client joined elsewhere has no server tick to wait for
    if (!kiln::retire::defer<&owner_retired>(g_api, g_owner, owner)) request_release(owner);
}

KilnResult KILN_CALL t_set_listener(KilnCreatureListenerFn f, void* user) { return ai_set_listener(f, user); }
KilnResult KILN_CALL t_command(const KilnCreatureCommand* c) {
    TICK_ONLY();
    if (c && c->size >= sizeof(KilnCreatureCommand) && c->kind == KILN_CREATURE_CMD_STOP_GUARD && c->entity) {
        program_drop_pending_guard(c->entity, c->target);
        if (layer_clear_guard_if_ai_off(c->entity, c->target)) return KILN_OK;
    }
    return program_command(c);
}
KilnResult KILN_CALL t_set_ready(KilnOwner owner, KilnEntity e, uint32_t mode) {
    TICK_ONLY();
    if (mode == KILN_CREATURE_READY_FORCE && kiln::retire::gone(owner)) return KILN_ERR_REVOKED;  // bugs-1206 (owner_retiring)
    return ai_set_ready(owner, e, mode);
}
KilnResult KILN_CALL t_arsenal_of(KilnEntity e, KilnGuid* out, uint32_t* known) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    TICK_ONLY();
    return arsenal_of(e, out->b, known);
}

KilnResult KILN_CALL t_own_run_speed(KilnEntity e, float* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    TICK_ONLY();
    return layers_own_run(e, out) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
const KilnCreaturesInternalApi kInternalTable = {{sizeof(KilnCreaturesInternalApi), KILN_CREATURES_INTERNAL_VERSION},
                                                 &t_own_run_speed};

const KilnCreaturesApi kTable = {
    {sizeof(KilnCreaturesApi), KILN_CREATURES_VERSION},
    &t_status,
    &t_template_count, &t_template_at, &t_template_get, &t_template_find,
    &t_inspect, &t_set, &t_get, &t_reset,
    &t_ai_set, &t_ai_get, &t_ai_reset, &t_ai_refresh, &t_ai_fields,
    &t_release_owner,
    &t_set_listener, &t_command, &t_set_ready, &t_arsenal_of, &program_npc_command,
    &arsenal_define_api, &arsenal_remove_api, &arsenal_info_api, &arsenal_refresh_api, &arsenal_selftest_api,
    &rules_drain_api, &rules_condition_set_api, &rules_condition_clear_api, &rules_condition_stats_api, &rules_pump_api,
    &rules_phase_set_api, &rules_phase_get_api, &rules_status_api, &rules_job_handler_api,
    &attack_override_api, &attack_pick_arsenal_api, &ai_switch_api, &ai_switch_get_api, &target_prefer_api,
    &villager_brain_api, &villager_brains_status_api,
    &t_gate_set, &t_gate_below,
    &npc_motion_api, &npc_go_to_api, &npc_go_to_drop_api, &calm_api, &calm_ready_api,
    &anim_state_set_api, &anim_state_get_api, &anim_state_status_api,
    &villager_return_to_post_api, &target_forget_api,
    &program_control_target,
    &rules_job_handler_get_api, &rules_job_handlers_api,
    &graph_input_hold_api, &graph_input_set_api, &graph_input_release_api, &graph_input_hold_state_api,
    &graph_input_get_api, &graph_state_get_api, &graph_of_api,
    &graph_input_show_api, &graph_input_hide_api, &graph_screen_get_api,
    &hit_shapes_bind_api, &hit_shapes_unbind_api, &hit_shapes_set_enabled_api, &hit_shapes_get_api, &hit_shapes_status_api,
    &program_make_noise, &program_last_noise,
    &circle_set_api, &circle_stop_api, &circle_get_api,
    &graph_time_get_api, &graph_screen_time_get_api,
    &rouse_api, &rouse_ready_api,
    &aggro_hold_api, &aggro_hold_ready_api,
};

}  // namespace

bool template_guid(KilnEntity e, uint8_t out[16]) {
    std::memset(out, 0, 16);
    uintptr_t ti = 0;
    return seh_record_template(world(), e, &ti) && ti && seh_read(reinterpret_cast<void*>(ti), out, 16);
}

uint32_t arsenal_count() { return g_arsenal_count; }

KilnResult arsenal_of(KilnEntity e, uint8_t out[16], uint32_t* known) {
    if (known) *known = 0;
    std::memset(out, 0, 16);
    void* p = nullptr;
    if (!seh_template_component(world(), H::Arsenal, e, &p) || !p)
        return entity_exists(e) ? KILN_ERR_UNAVAILABLE : KILN_ERR_NOT_FOUND;
    if (!seh_read(p, out, 16)) return KILN_ERR_INTERNAL;
    if (known && F.arsenals) {
        const uintptr_t reg = g_api->singleton(world(), kstr("g38_enemy::EnemyArsenalRegistry"));
        void* a = nullptr;
        if (reg && seh_arsenal_find(reinterpret_cast<void*>(reg), out, &a) && a) *known = 1;
    }
    return KILN_OK;
}

KilnResult arsenal_record_of(KilnEntity e, const uint8_t** out) {
    *out = nullptr;
    uint8_t guid[16];
    if (const KilnResult rc = arsenal_of(e, guid, nullptr); rc != KILN_OK) return rc;
    if (!F.arsenals) return KILN_ERR_NOT_FOUND;
    const uintptr_t reg = g_api->singleton(world(), kstr("g38_enemy::EnemyArsenalRegistry"));
    void* a = nullptr;
    if (!reg || !seh_arsenal_find(reinterpret_cast<void*>(reg), guid, &a) || !a) return KILN_ERR_NOT_FOUND;
    *out = static_cast<const uint8_t*>(a);
    return KILN_OK;
}

}  // namespace kcr

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    using namespace kcr;
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, side)) return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    kiln::gate::functions::bind_from(api);
    g_gate_notes.init(api, owner);
    info->id = kstr(KILN_CREATURES_SERVICE);
    info->version = kstr("1");
    info->on_ready = &on_ready;
    info->on_unload = [](void* user) {
        kiln::retire::shut_down();  // bugs-1206: no owner-retiring task runs after the exit
        hit_shapes_unload();
        rules_lifetime_unload(user);
    };
    resolve();
    if (!F.components) {
        KC_W("GetComponent / world.storage unresolved: kiln.creatures is unavailable on this build");
        return KILN_ERR_UNAVAILABLE;
    }
    ai_install();
    rules_resolve();
    hit_shapes_resolve();
    // Before every service's on_ready: npcai prepares its own observer there and must chain through this one.
    rules_lifetime_init();
    arsenal_init();
    hit_shapes_publish_internal(api, owner);
    KilnHandle h = 0;
    if (KilnResult rc = api->subscribe_tick(owner, KILN_TICK_PRE, &on_pre, nullptr, &h); rc != KILN_OK) return rc;
    if (!kiln::retire::attach(api, owner, &owner_retiring))
        KC_I("kiln.hooks has no owner cleanup: a revoked owner's rule job handlers and layers stay until release_owner");
    KC_I("resolved: slots %s, ai %s (hooks %s), ready %s, arsenals %s, reflection %s, commands %s",
         F.slots ? "on" : "off", F.ai ? "on" : "off", ai_hooks_on() ? "installed" : "off", F.ready ? "on" : "off",
         F.arsenals ? "on" : "off", F.reflection ? "on" : "off", F.commands ? "on" : "off");
    if (api->register_service(owner, kstr(KILN_CREATURES_INTERNAL_SERVICE), &kInternalTable) != KILN_OK)
        KC_W("%s is not published: a creature that takes off without a flight profile gets limits from the speed it has then",
             KILN_CREATURES_INTERNAL_SERVICE);
    return api->register_service(owner, kstr(KILN_CREATURES_SERVICE), &kTable);
}
