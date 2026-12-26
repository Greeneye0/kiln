// SPDX-License-Identifier: MIT
// gate: binder visuals (creature attachments: read-only listing of a creature's rigid visual children)
// kiln.visuals creature attachments (since 33.x, api-geometry; native/core/abi/services/kiln_visuals.h):
//  - creature_attachments: the server world's direct children of a creature (the engine record's parent, kiln.spawn
//    entity_info) that carry ServerSlotAttachment or SlotAttachment, no CombatFlags or DamageSusceptibility, and a
//    template whose ModelResource names a RenderModel without a skeleton (kiln.internal.model_ref TEMPLATE). The slot is
//    SlotAttachmentBase.attachmentSlot named through kiln.types' keen::AttachmentSlot (the typed slot catalog); each row
//    carries the child's and the creature's incarnations (kiln.internal.world.lifetime) and the server world session.
// Enumeration and revalidation run between server steps. The draw decision uses
// only the any-thread, self-validating client reads.

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "creature_attachments.h"
#include "attachment_visibility.h"
#include "creature_attachments_core.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "model_ref_core.h"
#include "seh.h"
#include "services/kiln_caps.h"
#include "services/kiln_client.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"
#include "../world/kiln_world_lifetime_internal.h"

namespace kav {
namespace {

constexpr char kIncarnationFeature[] = "qualified/world.entity_incarnation";
constexpr uint32_t kMaxPlayerEntity = 1023;  // player characters (kiln.build and kiln.players use the same range)

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

// Set once before the renderer subscription, immutable for its entire lifetime.
const KilnClientApi* g_client = nullptr;
const KilnWorldApi* g_draw_world = nullptr;
const KilnWorldLifetimeInternalApi* g_life = nullptr;
uint64_t g_slot_off = 0, g_target_off = 0;

struct SlotFields {
    uint32_t server_slot_hash = ecs_hash("ServerSlotAttachment");
    uint32_t slot_hash = ecs_hash("SlotAttachment");
    uint32_t combat_hash = ecs_hash("CombatFlags");
    uint32_t damage_hash = ecs_hash("DamageSusceptibility");
    uint64_t slot_off = 0;  // SlotAttachmentBase.attachmentSlot (a u8), at the same offset in both slot components
    uint64_t target_off = 0;
};

struct Layout : SlotFields {
    SlotCatalog slots;
};

std::mutex g_mu;  // g_layout, g_layout_state, g_layout_why
Layout g_layout;
int g_layout_state = 0;  // 0 not tried, 1 ok, 2 missing
std::string g_layout_why;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

template <class T>
const T* svc(const char* name, uint32_t version) {
    return g_api ? static_cast<const T*>(g_api->service(ks(name), version)) : nullptr;
}

const KilnSpawnApi* spawn_api() {
    const auto* s = svc<KilnSpawnApi>(KILN_SPAWN_SERVICE, KILN_SPAWN_VERSION);
    return s && s->header.size >= offsetof(KilnSpawnApi, world_state) + sizeof(void*) && s->entity_info &&
                   s->template_get && s->world_state
               ? s
               : nullptr;
}

const KilnWorldBoundedFindApi* world_api() {
    const auto* table = svc<KilnWorldBoundedFindApi>(KILN_WORLD_SERVICE, 4);
    if (!table || table->base.header.size < sizeof *table || !table->find_bounded) return nullptr;
    const auto& w = table->base;
    return w.component && w.game_world_session && w.server_world && w.entity_count && w.in_program ? table : nullptr;
}

const KilnWorldLifetimeInternalApi* lifetime_api() {
    const auto* l = svc<KilnWorldLifetimeInternalApi>(KILN_WORLD_LIFETIME_INTERNAL_SERVICE,
                                                      KILN_WORLD_LIFETIME_INTERNAL_VERSION);
    return l && l->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
                   l->header.size >= sizeof(KilnWorldLifetimeInternalApi) && l->ready && l->current && l->same
               ? l
               : nullptr;
}

const KilnModelRefApi* model_ref_api() {
    const auto* m = svc<KilnModelRefApi>(KILN_MODEL_REF_SERVICE, KILN_MODEL_REF_VERSION);
    return m && m->header.size >= sizeof(KilnModelRefApi) && m->resolve && m->status ? m : nullptr;
}

// A struct's base class is `base` (kiln.types: KilnTypeInfo.inner of a struct is its base).
bool derives(const KilnTypesApi* t, const char* type, const char* base) {
    const KilnType* ty = t->type_by_name(ks(type));
    const KilnType* want = t->type_by_name(ks(base));
    if (!ty || !want) return false;
    KilnTypeInfo ti{};
    ti.size = sizeof ti;
    return t->type_info(ty, &ti) == KILN_OK && ti.inner == want;
}

// The layout and the slot catalog, from kiln.types once. False with g_layout_why when this build lacks them.
bool ensure_layout() {
    std::lock_guard lock(g_mu);
    if (g_layout_state) return g_layout_state == 1;
    const KilnTypesApi* t = kiln::game_enum::types(g_api);
    if (!t) return false;  // kiln.types not loaded yet: tried again on the next call
    Layout l;
    uint64_t off = 0;
    uint32_t sz = 0;
    const char* missing = nullptr;
    if (!kiln::game_enum::field(t, "keen::ecs::SlotAttachmentBase", "attachmentSlot", &off, &sz) || sz != 1)
        missing = "keen::ecs::SlotAttachmentBase.attachmentSlot (1 byte)";
    l.slot_off = off;
    if (!missing && (!kiln::game_enum::field(t, "keen::ecs::SlotAttachmentBase", "attachedToEntityId", &off, &sz) ||
                     sz != sizeof(KilnEntity)))
        missing = "keen::ecs::SlotAttachmentBase.attachedToEntityId";
    l.target_off = off;
    if (!missing && (!derives(t, "keen::ecs::ServerSlotAttachment", "keen::ecs::SlotAttachmentBase") ||
                     !derives(t, "keen::ecs::SlotAttachment", "keen::ecs::SlotAttachmentBase")))
        missing = "ServerSlotAttachment and SlotAttachment on keen::ecs::SlotAttachmentBase";
    if (!missing) {
        // The slot catalog: every name of keen::AttachmentSlot on this build.
        const KilnType* ty = t->type_by_name(ks("keen::AttachmentSlot"));
        KilnTypeInfo ti{};
        for (int i = 0; ty && i < 8; ++i) {
            ti = KilnTypeInfo{};
            ti.size = sizeof ti;
            if (t->type_info(ty, &ti) != KILN_OK) {
                ty = nullptr;
                break;
            }
            if (ti.kind != KILN_TYPE_TYPEDEF) break;
            ty = ti.inner;
        }
        if (ty && ti.kind >= KILN_TYPE_ENUM && ti.kind <= KILN_TYPE_BITMASK64)
            for (uint32_t i = 0; i < ti.field_count; ++i) {
                KilnStr n{};
                int64_t v = 0;
                if (t->type_enum(ty, i, &n, &v) == KILN_OK && n.ptr) l.slots.add(v, std::string_view(n.ptr, n.len));
            }
        if (l.slots.count == 0) missing = "the names of keen::AttachmentSlot";
    }
    if (missing) {
        g_layout_why = std::string("kiln.types has no usable ") + missing + " on this build";
        g_layout_state = 2;
        return false;
    }
    g_layout = std::move(l);
    g_layout_state = 1;
    return true;
}

bool has(const KilnWorldApi* w, KilnEntity e, uint32_t hash) {
    uint32_t size = 0;
    return w->component(e, hash, &size) != nullptr;
}

// Dynamic render models have a visibility decision on every draw. Host and
// dedicated worlds both carry Hide on equipment visuals or a network toggle
// on independently animated enemy attachments (ClientToggleState on the client).
bool dynamic_input(const KilnWorldApi* w, KilnEntity e) {
    return has(w, e, ecs_hash("Hide")) || has(w, e, ecs_hash("NetworkToggleState"));
}

Classified drawable_model(const ChildFacts& f, const KilnModelDescriptor& d, const uint8_t* guid, bool dedicated) {
    if (!f.slot_component || f.combat_helper) return {};
    constexpr Classified unknown{Verdict::Fail, 0, KILN_VISUALS_ATTACH_MODEL};
    if (!f.has_template || !f.resolved) return unknown;
    if (dedicated && d.reason == KILN_MODEL_REASON_NO_MODEL_DATA) {
        // Dedicated archives have model references but no RenderModel resources.
        // Accept only an exact identity. The renderer must match that GUID again.
        if (d.size < sizeof d || !d.generation || kmr::guid_zero(guid) || kmr::guid_zero(d.model_guid) ||
            std::memcmp(guid, d.template_guid, sizeof d.template_guid) ||
            d.flags != (KILN_MODEL_HAS_TEMPLATE | KILN_MODEL_HAS_MODEL) || d.source != KILN_MODEL_SOURCE_NONE ||
            d.mesh_count || d.material_count || d.lod_count) return unknown;
    } else {
        if (!kmr::template_evidence(d, guid)) return unknown;
        if (!(d.flags & KILN_MODEL_HAS_GEOMETRY)) return {};
    }
    return {Verdict::List, KILN_VISUALS_ATTACH_DYNAMIC |
            (f.slot_component == 1 ? static_cast<uint32_t>(KILN_VISUALS_ATTACH_SERVER_SLOT) : 0u), 0};
}

// A direct child may explicitly attach to someone else. Zero uses its record parent.
int slot_of(const KilnWorldApi* w, const SlotFields& l, KilnEntity e, KilnEntity parent, uint8_t* slot) {
    for (auto hash : {l.server_slot_hash, l.slot_hash}) {
        uint32_t n = 0;
        auto p = reinterpret_cast<uintptr_t>(w->component(e, hash, &n));
        if (!p) continue;
        KilnEntity target = 0;
        if (l.slot_off >= n || l.target_off >= n || n - l.target_off < sizeof target ||
            !kvis::seh::copy_in(p + l.slot_off, slot, 1) ||
            !kvis::seh::copy_in(p + l.target_off, &target, sizeof target)) return -1;
        if (target && target != parent) return 0;
        return hash == l.server_slot_hash ? 1 : 2;
    }
    return -1;  // the slot disappeared between find and inspection
}

bool model_data_available() {
    return g_api && g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side &&
           g_api->side() == KILN_SIDE_CLIENT;
}

bool dedicated_server() {
    return g_api && g_api->size >= offsetof(KilnApi, side) + sizeof g_api->side && g_api->side &&
           g_api->side() == KILN_SIDE_SERVER;
}

bool current_world(const KilnWorldApi* w, const KilnSpawnApi* s, uint64_t session) {
    const auto world = g_api->server_world ? g_api->server_world() : 0;
    return session && world && w->server_world() == world && s->world_state() == KILN_SPAWN_WORLD_RUNNING &&
           w->game_world_session(KILN_WORLD_SERVER) == session;
}

bool readers_ready() {
    return g_api && g_api->feature && g_api->feature(ks("world.entities")) && g_api->feature(ks("world.find")) &&
           g_api->feature(ks(kIncarnationFeature));
}

bool model_layout_ready(const KilnModelRefApi* mr) {
    KilnModelRefStatus status{};
    status.size = sizeof status;
    return mr->status(&status) == KILN_OK && status.layout_ok == 1;
}

bool tick_thread() { return g_api && g_api->on_tick_thread && g_api->on_tick_thread(); }

// The list's "no answer": ok 0 with the reason; the call itself succeeded.
KilnResult refuse(KilnVisualsAttachmentList* r, uint32_t reason) {
    r->ok = 0;
    r->reason = reason;
    r->total = 0;
    return KILN_OK;
}

// Both slot maps must be readable. The legacy find can skip failed reads, even on a successful empty walk.
bool slotted(const KilnWorldBoundedFindApi* table, const Layout& l, std::vector<KilnEntity>* ids) {
    constexpr uint32_t max_slots = 1u << 26;  // same entity map limit as kiln.spawn
    const uint32_t count = table->base.entity_count();
    if (!count || count > max_slots) return false;  // the parent alone requires one record
    std::vector<KilnEntity> found(count);
    for (auto hash : {l.server_slot_hash, l.slot_hash}) {
        uint32_t n = 0;
        if (table->find_bounded(hash, found.data(), count, max_slots, &n) != KILN_OK || n > count) return false;
        ids->insert(ids->end(), found.begin(), found.begin() + n);
    }
    std::sort(ids->begin(), ids->end());
    ids->erase(std::unique(ids->begin(), ids->end()), ids->end());
    return true;
}

}  // namespace

void attachments_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

static KilnResult list_attachments(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                   KilnVisualsAttachmentList* result, bool drawables) {
    if (!result || result->size < sizeof(KilnVisualsAttachmentList) || (!out && capacity > 0) || creature == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < capacity; ++i)
        if (out[i].size < sizeof(KilnVisualsAttachment)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size = result->size;
    std::memset(result, 0, sizeof *result);
    result->size = size;

    const KilnSpawnApi* s = spawn_api();
    const auto* table = world_api();
    const KilnWorldLifetimeInternalApi* life = lifetime_api();
    const KilnModelRefApi* mr = model_ref_api();
    if (!s || !table || !mr || !readers_ready()) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    const auto* w = &table->base;
    if (w->in_program()) return KILN_ERR_WRONG_THREAD;
    const bool dedicated = dedicated_server();
    if (!model_data_available() && !(drawables && dedicated)) return refuse(result, KILN_VISUALS_ATTACH_MODEL);
    const uint64_t session = w->game_world_session(KILN_WORLD_SERVER);
    if (!current_world(w, s, session)) return refuse(result, KILN_VISUALS_ATTACH_NO_WORLD);
    if (!dedicated && !model_layout_ready(mr)) return refuse(result, KILN_VISUALS_ATTACH_MODEL);
    char why[160];
    if (!life || life->ready(why, sizeof why) != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
    if (!ensure_layout()) return refuse(result, KILN_VISUALS_ATTACH_LAYOUT);
    Layout l;
    {
        std::lock_guard lock(g_mu);
        l = g_layout;
    }

    if (creature <= kMaxPlayerEntity) return refuse(result, KILN_VISUALS_ATTACH_NOT_A_CREATURE);
    // Bind both ends of the snapshot before reading their template and component data.
    uint32_t parent_inc = 0;
    const auto parent_stamp = life->current(creature, &parent_inc);
    KilnEntitySnapshot me{};
    me.size = sizeof me;
    const auto info = s->entity_info(creature, &me);
    if (info == KILN_ERR_NOT_FOUND) return refuse(result, KILN_VISUALS_ATTACH_NOT_FOUND);
    if (info != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (!me.has_template || s->template_get(&me.template_guid, &ti) != KILN_OK)
        return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    if (ti.kind != KILN_TEMPLATE_CREATURE && ti.kind != KILN_TEMPLATE_NPC)
        return refuse(result, KILN_VISUALS_ATTACH_NOT_A_CREATURE);
    if (parent_stamp != KILN_OK || !parent_inc || life->same(creature, parent_inc) != 1)
        return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);

    std::vector<KilnEntity> ids;
    if (!slotted(table, l, &ids)) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    uint32_t total = 0, skipped = 0;
    for (KilnEntity e : ids) {
        if (e <= kMaxPlayerEntity || e == creature) continue;
        uint32_t inc = 0;
        const auto stamp = life->current(e, &inc);
        KilnEntitySnapshot snap{};
        snap.size = sizeof snap;
        const auto info = s->entity_info(e, &snap);
        // kiln.spawn answers NOT_FOUND for a record without template and pose and still names its parent (0 for no
        // record): such a record elsewhere is not this creature's child. Its own unreadable child still refuses.
        if (info == KILN_ERR_NOT_FOUND && snap.parent != creature) continue;
        if (info != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
        if (snap.parent != creature) continue;
        ChildFacts f;
        f.has_template = snap.has_template != 0;
        f.combat_helper = has(w, e, l.combat_hash) || has(w, e, l.damage_hash);
        uint8_t slot = 0;
        f.slot_component = slot_of(w, l, e, creature, &slot);
        if (f.slot_component < 0) return refuse(result, KILN_VISUALS_ATTACH_LAYOUT);
        KilnModelDescriptor d{};
        d.size = sizeof d;
        const bool eligible = !drawables || dynamic_input(w, e);
        if (eligible && f.has_template && f.slot_component && !f.combat_helper) {
            KilnModelRef ref{};
            ref.size = sizeof ref;
            ref.kind = KILN_MODEL_REF_TEMPLATE;
            std::memcpy(ref.template_guid, snap.template_guid.b, 16);
            const KilnResult rc = mr->resolve(&ref, &d);
            f.resolved = rc == KILN_OK && (drawables || kmr::template_evidence(d, snap.template_guid.b));
            f.model_flags = d.flags;
            f.model_reason = d.reason;
        }
        if (stamp != KILN_OK || !inc || life->same(e, inc) != 1)
            return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
        const Classified c = !eligible ? Classified{} : drawables ? drawable_model(f, d, snap.template_guid.b, dedicated)
                                                                  : classify(f);
        if (c.verdict == Verdict::Fail) return refuse(result, c.reason);
        if (c.verdict == Verdict::Skip) {
            ++skipped;
            continue;
        }
        char point[32] = {};
        if (!l.slots.point(slot, point, sizeof point)) return refuse(result, KILN_VISUALS_ATTACH_LAYOUT);
        if (total < capacity) {
            KilnVisualsAttachment& a = out[total];
            const uint32_t asize = a.size;
            std::memset(&a, 0, sizeof a);
            a.size = asize;
            a.child = e;
            a.incarnation = inc;
            a.parent = creature;
            a.parent_incarnation = parent_inc;
            a.slot = slot;
            a.flags = c.flags;
            a.session = session;
            std::memcpy(a.template_guid, snap.template_guid.b, 16);
            std::memcpy(a.model_guid, d.model_guid, 16);
            std::memcpy(a.point, point, sizeof a.point);
            KilnTemplateInfo cti{};
            cti.size = sizeof cti;
            if (s->template_get(&snap.template_guid, &cti) == KILN_OK)
                copy_text(a.template_name, std::string_view(cti.name, strnlen(cti.name, sizeof cti.name)));
        }
        ++total;
    }
    // The creature may have ended while its children were read: answer only for the incarnation that was listed.
    if (!current_world(w, s, session)) return refuse(result, KILN_VISUALS_ATTACH_NO_WORLD);
    if (life->same(creature, parent_inc) != 1) return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
    for (uint32_t i = 0; i < total && i < capacity; ++i)
        if (life->same(out[i].child, out[i].incarnation) != 1)
            return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
    result->ok = 1;
    result->total = total;
    result->skipped = skipped;
    return KILN_OK;
}

KilnResult KILN_CALL creature_attachments(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                          KilnVisualsAttachmentList* result) {
    return list_attachments(creature, out, capacity, result, false);
}

KilnResult KILN_CALL creature_drawables(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                       KilnVisualsAttachmentList* result) {
    return list_attachments(creature, out, capacity, result, true);
}

// Recheck one issued identity between steps. This never scans the whole world
// and never writes Hide. The live model GUID is checked by the client at draw.
KilnResult KILN_CALL attachment_current(const KilnVisualsAttachment* a) {
    if (!a || !valid_attachment(*a)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const auto* s = spawn_api();
    const auto* table = world_api();
    const auto* life = lifetime_api();
    if (!s || !table || !life || !readers_ready() || !ensure_layout()) return KILN_ERR_UNAVAILABLE;
    char why[160];
    if (life->ready(why, sizeof why) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    const auto* w = &table->base;
    if (w->in_program()) return KILN_ERR_WRONG_THREAD;
    SlotFields fields{};
    {
        std::lock_guard lock(g_mu);
        if (g_layout_state != 1) return KILN_ERR_UNAVAILABLE;
        fields = g_layout;
    }
    auto live = [&] {
        return current_world(w, s, a->session) && life->same(a->parent, a->parent_incarnation) == 1 &&
               life->same(a->child, a->incarnation) == 1;
    };
    if (!live()) return KILN_ERR_NOT_FOUND;
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    if (s->entity_info(a->child, &snap) != KILN_OK || !snap.has_template || snap.parent != a->parent ||
        std::memcmp(snap.template_guid.b, a->template_guid, sizeof a->template_guid) ||
        !dynamic_input(w, a->child)) return KILN_ERR_NOT_FOUND;
    uint8_t slot = 0;
    if (has(w, a->child, fields.combat_hash) || has(w, a->child, fields.damage_hash) ||
        slot_of(w, fields, a->child, a->parent, &slot) != ((a->flags & KILN_VISUALS_ATTACH_SERVER_SLOT) ? 1 : 2) ||
        slot != a->slot) return KILN_ERR_NOT_FOUND;
    return live() ? KILN_OK : KILN_ERR_NOT_FOUND;
}

bool bind_draw_readers() {
    const auto* c = svc<KilnClientApi>(KILN_CLIENT_SERVICE, KILN_CLIENT_VERSION);
    const auto* w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, KILN_WORLD_VERSION);
    if (!model_data_available() || !c || c->header.size < offsetof(KilnClientApi, state) + sizeof c->state ||
        !c->state || !w || w->header.size < offsetof(KilnWorldApi, ecs_template_uuid) + sizeof w->ecs_template_uuid ||
        !w->capabilities || !w->game_world_session || !w->entity_open || !w->ecs_template_uuid ||
        !w->ecs_snapshot || !ensure_layout())
        return false;
    std::lock_guard lock(g_mu);
    g_slot_off = g_layout.slot_off;
    g_target_off = g_layout.target_off;
    g_client = c;
    g_draw_world = w;
    g_life = lifetime_api();
    return true;
}

static bool client_state(uint32_t client, KilnClientState& state) {
    state.size = sizeof state;
    return client && g_client && g_client->state(&state) == KILN_OK && state.side == KILN_SIDE_CLIENT &&
           state.client_session == client && (state.session == KILN_SESSION_HOST || state.session == KILN_SESSION_REMOTE);
}

bool draw_ecs_ready() {
    return g_draw_world && g_draw_world->capabilities && (g_draw_world->capabilities() & KILN_WORLD_CAP_ECS_READ) != 0;
}

uint64_t draw_world(uint32_t client) {
    KilnClientState state{};
    return client_state(client, state) && draw_ecs_ready()
               ? g_draw_world->game_world_session(KILN_WORLD_CLIENT) : 0;
}

bool draw_matches(uint32_t client, uint64_t world, const KilnVisualsAttachment& row) {
    KilnClientState state{};
    if (!world || !g_draw_world || !client_state(client, state)) return false;
    const auto* w = g_draw_world;
    KilnObjectRef ref{};
    ref.size = sizeof ref;
    // On the qualified clients the unmodified record field at entityGeneration
    // is spawn/record.parent. Only the SERVER ref substitutes a lifetime serial.
    uint8_t guid[16]{};
    if (w->entity_open(g_owner, g_owner, KILN_WORLD_CLIENT, world, row.child, &ref) != KILN_OK ||
        ref.generation != row.parent) return false;
    const bool back = row.flags == KILN_VISUALS_ATTACH_PLAYER_BACK;
    if (!back && (w->ecs_template_uuid(g_owner, &ref, guid) != KILN_OK ||
                  std::memcmp(guid, row.template_guid, sizeof guid))) return false;
    if (!(row.flags & KILN_VISUALS_ATTACH_SERVER_SLOT)) {
        // ServerSlotAttachment is authoritative only on the server. A shared
        // SlotAttachment must also still name that parent and slot here.
        uint8_t bytes[256]{};
        uint32_t n = 0, target = 0;
        if (w->ecs_snapshot(g_owner, &ref, ecs_hash("SlotAttachment"), bytes, sizeof bytes, &n) != KILN_OK ||
            n > sizeof bytes || g_slot_off >= n || g_target_off >= n || n - g_target_off < sizeof target) return false;
        if (back ? !back_slot(g_layout.slots.names[bytes[g_slot_off]]) : bytes[g_slot_off] != row.slot) return false;
        std::memcpy(&target, bytes + g_target_off, sizeof target);
        if (target && target != row.parent) return false;
    }
    if (!back && state.session == KILN_SESSION_HOST &&
        (!g_life || w->game_world_session(KILN_WORLD_SERVER) != row.session ||
         g_life->same(row.child, row.incarnation) != 1 || g_life->same(row.parent, row.parent_incarnation) != 1))
        return false;
    return draw_world(client) == world;
}

void attachments_ready(const KilnCapsApi* caps) {
    if (!caps || !caps->report) return;
    const char* list_name = "visuals.creature_attachments";
    auto report = [&](const char* name, uint32_t state, uint32_t reason, const std::string& text) {
        caps->report(g_owner, ks(name), state, reason, KilnStr{text.data(), text.size()});
    };
    std::string why;
    uint32_t reason = KILN_CAP_REASON_NONE;
    const auto* mr = model_ref_api();
    uint32_t vis_reason = KILN_CAP_REASON_NONE;
    std::string vis_why;
    if (!model_data_available() && !dedicated_server()) {
        vis_reason = KILN_CAP_REASON_WRONG_SIDE;
        vis_why = "unknown process side for attachment visibility";
    } else if (!spawn_api() || !world_api() || !mr || !lifetime_api()) {
        vis_reason = KILN_CAP_REASON_SERVICE_MISSING;
        vis_why = !spawn_api()   ? "kiln.spawn is not loaded (or older): no entity list"
                  : !world_api() ? "kiln.world lacks complete component scans"
                  : !mr          ? "kiln.internal.model_ref is not registered: no model references"
                                 : "kiln.internal.world.lifetime is not loaded: no entity incarnation";
    } else if (!readers_ready()) {
        vis_reason = KILN_CAP_REASON_SYMBOL_MISSING;
        vis_why = "world.entities, world.find and qualified/world.entity_incarnation are required";
    } else if (model_data_available() && !model_layout_ready(mr)) {
        vis_reason = KILN_CAP_REASON_SYMBOL_MISSING;
        vis_why = "the RenderModel layout is unavailable";
    } else if (!ensure_layout()) {
        std::lock_guard lock(g_mu);
        vis_reason = g_layout_state == 2 ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_SERVICE_MISSING;
        vis_why = g_layout_state == 2 ? g_layout_why : "kiln.types is not loaded: no slot catalog";
    }
    if (vis_reason != KILN_CAP_REASON_NONE)
        report("visuals.attachment_visibility", KILN_CAP_UNAVAILABLE, vis_reason, vis_why);
    else
        report("visuals.attachment_visibility", KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "independent attachment identities");
    if (!model_data_available()) {
        reason = KILN_CAP_REASON_WRONG_SIDE;
        why = "dedicated servers have no RenderModel data to verify rigid attachments";
    } else if (!spawn_api() || !world_api() || !model_ref_api() || !lifetime_api()) {
        reason = KILN_CAP_REASON_SERVICE_MISSING;
        why = !spawn_api()     ? "kiln.spawn is not loaded (or older): no entity list"
              : !world_api()   ? "kiln.world lacks complete component scans"
              : !model_ref_api() ? "kiln.internal.model_ref is not registered: no model to tell a held object by"
                                 : "kiln.internal.world.lifetime is not loaded: no entity incarnation";
    } else if (!readers_ready()) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        why = "world.entities, world.find and qualified/world.entity_incarnation are required";
    } else if (!mr || !model_layout_ready(mr)) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        why = "the RenderModel layout is unavailable";
    } else if (!ensure_layout()) {
        std::lock_guard lock(g_mu);
        reason = g_layout_state == 2 ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_SERVICE_MISSING;
        why = g_layout_state == 2 ? g_layout_why : "kiln.types is not loaded: no slot catalog";
    }
    if (reason != KILN_CAP_REASON_NONE) {
        report(list_name, KILN_CAP_UNAVAILABLE, reason, why);
        return;
    }
    report(list_name, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
           "a server world's creature children with a slot and a rigid model, by incarnation (hosted)");
}

void attachments_unload() {
    std::lock_guard lock(g_mu);
    g_layout_state = 0;
    g_layout = Layout{};
    g_layout_why.clear();
}

}  // namespace kav
