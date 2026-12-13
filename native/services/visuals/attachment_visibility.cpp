// SPDX-License-Identifier: MIT
// gate: binder visuals (creature attachments: read-only listing of a creature's rigid visual children; Hide declared for kiln.visuals' tracked writes)
// kiln.visuals creature attachments (since 0.2.0-dev.33, api-geometry; native/core/abi/services/kiln_visuals.h):
//  - creature_attachments: the server world's direct children of a creature (the engine record's parent, kiln.spawn
//    entity_info) that carry ServerSlotAttachment or SlotAttachment, no CombatFlags or DamageSusceptibility, and a
//    template whose ModelResource names a RenderModel without a skeleton (kiln.internal.model_ref TEMPLATE). The slot is
//    SlotAttachmentBase.attachmentSlot named through kiln.types' keen::AttachmentSlot (the typed slot catalog); each row
//    carries the child's and the creature's incarnations (kiln.internal.world.lifetime) and the server world session.
//  - attachment_check: is that row still the same child, incarnation, parent, slot and session; its Hide now.
//  - Hide is declared for tracked writes under "kiln.visuals" (kiln.world write_declare, as kiln.players does for an
//    invisible player's weapons): Kiln.Visuals' CreatureAttachment.Hide leases write Hide.isHidden through kiln.world's
//    tracked writes; nothing here writes the game.
// Nothing here hooks the game or calls a game function. Every member runs on the tick thread, where kiln.world's
// component reads and kiln.spawn's entity list are made.
#include <windows.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>
#include <vector>

#include "attachment_visibility.h"
#include "attachment_visibility_core.h"
#include "kiln_api.h"
#include "kiln_game_enum.hpp"
#include "seh.h"
#include "services/kiln_caps.h"
#include "services/kiln_model_ref.h"
#include "services/kiln_spawn.h"
#include "services/kiln_types.h"
#include "services/kiln_visuals.h"
#include "services/kiln_world.h"
#include "../world/kiln_world_lifetime_internal.h"

namespace kav {
namespace {

constexpr char kWho[] = "kiln.visuals";
constexpr char kIncarnationFeature[] = "qualified/world.entity_incarnation";
constexpr uint32_t kMaxPlayerEntity = 1023;  // player characters (kiln.build and kiln.players use the same range)

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;

struct Layout {
    uint32_t server_slot_hash = ecs_hash("ServerSlotAttachment");
    uint32_t slot_hash = ecs_hash("SlotAttachment");
    uint32_t hide_hash = ecs_hash("Hide");
    uint32_t combat_hash = ecs_hash("CombatFlags");
    uint32_t damage_hash = ecs_hash("DamageSusceptibility");
    uint64_t slot_off = 0;  // SlotAttachmentBase.attachmentSlot (a u8), at the same offset in both slot components
    uint64_t hide_off = 0;  // Hide.isHidden (a bool)
    bool hide_ok = false;
    SlotCatalog slots;
};

std::mutex g_mu;  // g_layout, g_layout_state, g_layout_why
Layout g_layout;
int g_layout_state = 0;  // 0 not tried, 1 ok, 2 missing
std::string g_layout_why;
bool g_hide_declared = false;

KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

template <class T>
const T* svc(const char* name, uint32_t version) {
    return g_api ? static_cast<const T*>(g_api->service(ks(name), version)) : nullptr;
}

const KilnSpawnApi* spawn_api() {
    const auto* s = svc<KilnSpawnApi>(KILN_SPAWN_SERVICE, KILN_SPAWN_VERSION);
    return s && s->header.size >= offsetof(KilnSpawnApi, template_get) + sizeof(void*) && s->find && s->entity_info &&
                   s->template_get
               ? s
               : nullptr;
}

const KilnWorldApi* world_api() {
    const auto* w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, 4);
    return w && w->header.size >= offsetof(KilnWorldApi, game_world_session) + sizeof(void*) && w->component &&
                   w->game_world_session
               ? w
               : nullptr;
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
    return m && m->header.size >= sizeof(KilnModelRefApi) && m->resolve ? m : nullptr;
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
    if (!missing && (!derives(t, "keen::ecs::ServerSlotAttachment", "keen::ecs::SlotAttachmentBase") ||
                     !derives(t, "keen::ecs::SlotAttachment", "keen::ecs::SlotAttachmentBase")))
        missing = "ServerSlotAttachment and SlotAttachment on keen::ecs::SlotAttachmentBase";
    if (!missing && kiln::game_enum::field(t, "keen::ecs::Hide", "isHidden", &off, &sz) && sz == 1) {
        l.hide_off = off;
        l.hide_ok = true;
    }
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

bool read_u8(const KilnWorldApi* w, KilnEntity e, uint32_t hash, uint64_t off, uint8_t* out) {
    uint32_t size = 0;
    const void* c = w->component(e, hash, &size);
    if (!c || off >= size) return false;
    return kvis::seh::copy_in(reinterpret_cast<uintptr_t>(c) + off, out, 1);
}

bool has(const KilnWorldApi* w, KilnEntity e, uint32_t hash) {
    uint32_t size = 0;
    return w->component(e, hash, &size) != nullptr;
}

// The child's slot: 1 ServerSlotAttachment, 2 SlotAttachment, 0 neither (or unreadable).
int slot_of(const KilnWorldApi* w, const Layout& l, KilnEntity e, uint8_t* slot) {
    if (read_u8(w, e, l.server_slot_hash, l.slot_off, slot)) return 1;
    if (read_u8(w, e, l.slot_hash, l.slot_off, slot)) return 2;
    return 0;
}

// HAS_HIDE and HIDDEN now; 0 without a readable Hide.
uint32_t hide_flags(const KilnWorldApi* w, const Layout& l, KilnEntity e) {
    if (!l.hide_ok) return 0;
    uint8_t v = 0;
    if (!read_u8(w, e, l.hide_hash, l.hide_off, &v)) return 0;
    return KILN_VISUALS_ATTACH_HAS_HIDE | (v ? static_cast<uint32_t>(KILN_VISUALS_ATTACH_HIDDEN) : 0u);
}

bool tick_thread() { return g_api && g_api->on_tick_thread && g_api->on_tick_thread(); }

// The list's "no answer": ok 0 with the reason; the call itself succeeded.
KilnResult refuse(KilnVisualsAttachmentList* r, uint32_t reason) {
    r->ok = 0;
    r->reason = reason;
    r->total = 0;
    return KILN_OK;
}

KilnResult stale(KilnVisualsAttachmentState* out, uint32_t reason) {
    out->same = 0;
    out->reason = reason;
    return KILN_OK;
}

// Every loaded entity of the server world (kiln.spawn find with no filter and no radius), ascending and unique.
KilnResult loaded(const KilnSpawnApi* s, std::vector<KilnEntity>* ids) {
    ids->assign(8192, 0);
    size_t n = 0;
    const KilnVec3 zero{0, 0, 0};
    KilnResult rc = s->find(nullptr, KilnStr{"", 0}, zero, 0, ids->data(), ids->size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL || (rc == KILN_OK && n > ids->size())) {
        ids->assign(n, 0);
        rc = s->find(nullptr, KilnStr{"", 0}, zero, 0, ids->data(), ids->size(), &n);
    }
    if (rc != KILN_OK) return rc;
    ids->resize(std::min(n, ids->size()));
    std::sort(ids->begin(), ids->end());
    ids->erase(std::unique(ids->begin(), ids->end()), ids->end());
    return KILN_OK;
}

}  // namespace

void attachments_init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
}

KilnResult KILN_CALL creature_attachments(KilnEntity creature, KilnVisualsAttachment* out, uint32_t capacity,
                                          KilnVisualsAttachmentList* result) {
    if (!result || result->size < sizeof(KilnVisualsAttachmentList) || (!out && capacity > 0) || creature == 0)
        return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < capacity; ++i)
        if (out[i].size < sizeof(KilnVisualsAttachment)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size = result->size;
    std::memset(result, 0, sizeof *result);
    result->size = size;

    const KilnSpawnApi* s = spawn_api();
    const KilnWorldApi* w = world_api();
    const KilnWorldLifetimeInternalApi* life = lifetime_api();
    const KilnModelRefApi* mr = model_ref_api();
    if (!s || !w || !mr) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    const uint64_t session = w->game_world_session(KILN_WORLD_SERVER);
    if (!session) return refuse(result, KILN_VISUALS_ATTACH_NO_WORLD);
    char why[160];
    if (!life || life->ready(why, sizeof why) != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
    if (!ensure_layout()) return refuse(result, KILN_VISUALS_ATTACH_LAYOUT);
    Layout l;
    {
        std::lock_guard lock(g_mu);
        l = g_layout;
    }

    if (creature <= kMaxPlayerEntity) return refuse(result, KILN_VISUALS_ATTACH_NOT_A_CREATURE);
    KilnEntitySnapshot me{};
    me.size = sizeof me;
    if (s->entity_info(creature, &me) != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_NOT_FOUND);
    KilnTemplateInfo ti{};
    ti.size = sizeof ti;
    if (!me.has_template || s->template_get(&me.template_guid, &ti) != KILN_OK ||
        (ti.kind != KILN_TEMPLATE_CREATURE && ti.kind != KILN_TEMPLATE_NPC))
        return refuse(result, KILN_VISUALS_ATTACH_NOT_A_CREATURE);
    uint32_t parent_inc = 0;
    if (life->current(creature, &parent_inc) != KILN_OK || !parent_inc)
        return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);

    std::vector<KilnEntity> ids;
    if (loaded(s, &ids) != KILN_OK) return refuse(result, KILN_VISUALS_ATTACH_SERVICES);
    uint32_t total = 0, skipped = 0;
    for (KilnEntity e : ids) {
        if (e == creature) continue;
        KilnEntitySnapshot snap{};
        snap.size = sizeof snap;
        if (s->entity_info(e, &snap) != KILN_OK || snap.parent != creature) continue;
        ChildFacts f;
        f.has_template = snap.has_template != 0;
        f.combat_helper = has(w, e, l.combat_hash) || has(w, e, l.damage_hash);
        uint8_t slot = 0;
        f.slot_component = slot_of(w, l, e, &slot);
        KilnModelDescriptor d{};
        d.size = sizeof d;
        if (f.has_template && f.slot_component && !f.combat_helper) {
            KilnModelRef ref{};
            ref.size = sizeof ref;
            ref.kind = KILN_MODEL_REF_TEMPLATE;
            std::memcpy(ref.template_guid, snap.template_guid.b, 16);
            const KilnResult rc = mr->resolve(&ref, &d);
            f.resolved = rc == KILN_OK;
            f.template_unknown = rc == KILN_ERR_NOT_FOUND;
            f.model_flags = d.flags;
            f.model_reason = d.reason;
        }
        const Classified c = classify(f);
        if (c.verdict == Verdict::Fail) return refuse(result, c.reason);
        if (c.verdict == Verdict::Skip) {
            ++skipped;
            continue;
        }
        char point[32] = {};
        if (!l.slots.point(slot, point, sizeof point)) return refuse(result, KILN_VISUALS_ATTACH_LAYOUT);
        uint32_t inc = 0;
        if (life->current(e, &inc) != KILN_OK || !inc) return refuse(result, KILN_VISUALS_ATTACH_INCARNATION);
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
            a.flags = c.flags | hide_flags(w, l, e);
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
    if (life->same(creature, parent_inc) != 1 || w->game_world_session(KILN_WORLD_SERVER) != session)
        return refuse(result, KILN_VISUALS_ATTACH_NOT_FOUND);
    result->ok = 1;
    result->total = total;
    result->skipped = skipped;
    return KILN_OK;
}

KilnResult KILN_CALL attachment_check(const KilnVisualsAttachment* a, KilnVisualsAttachmentState* out) {
    if (!a || !out || a->size < sizeof(KilnVisualsAttachment) || out->size < sizeof(KilnVisualsAttachmentState) ||
        !a->child || !a->parent || !a->incarnation || !a->parent_incarnation)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    const KilnSpawnApi* s = spawn_api();
    const KilnWorldApi* w = world_api();
    const KilnWorldLifetimeInternalApi* life = lifetime_api();
    if (!s || !w) return stale(out, KILN_VISUALS_ATTACH_SERVICES);
    if (!life) return stale(out, KILN_VISUALS_ATTACH_INCARNATION);
    if (!ensure_layout()) return stale(out, KILN_VISUALS_ATTACH_LAYOUT);
    Layout l;
    {
        std::lock_guard lock(g_mu);
        l = g_layout;
    }
    if (w->game_world_session(KILN_WORLD_SERVER) != a->session || life->same(a->child, a->incarnation) != 1 ||
        life->same(a->parent, a->parent_incarnation) != 1)
        return stale(out, KILN_VISUALS_ATTACH_STALE);
    KilnEntitySnapshot snap{};
    snap.size = sizeof snap;
    uint8_t slot = 0;
    if (s->entity_info(a->child, &snap) != KILN_OK || snap.parent != a->parent || !slot_of(w, l, a->child, &slot) ||
        slot != a->slot)
        return stale(out, KILN_VISUALS_ATTACH_STALE);
    out->same = 1;
    out->flags = hide_flags(w, l, a->child);
    return KILN_OK;
}

void attachments_ready(const KilnCapsApi* caps) {
    // Hide for kiln.visuals' tracked writes: from on_ready, before the first server world registers its programs. A
    // joined client has no tracked writes (the server decides): the row says so.
    KilnResult declared = KILN_ERR_UNAVAILABLE;
    if (const auto* w = svc<KilnWorldApi>(KILN_WORLD_SERVICE, 1);
        w && w->header.size >= offsetof(KilnWorldApi, write_declare) + sizeof(void*) && w->write_declare) {
        const KilnStr names[] = {{"Hide", 4}};
        declared = w->write_declare(g_owner, KilnStr{kWho, sizeof kWho - 1}, names, 1);
    }
    g_hide_declared = declared == KILN_OK;
    if (!caps || !caps->report) return;
    const char* list_name = "visuals.creature_attachments";
    const char* vis_name = "visuals.attachment_visibility";
    auto report = [&](const char* name, uint32_t state, uint32_t reason, const std::string& text) {
        caps->report(g_owner, ks(name), state, reason, KilnStr{text.data(), text.size()});
    };
    std::string why;
    uint32_t reason = KILN_CAP_REASON_NONE;
    if (!spawn_api() || !world_api() || !model_ref_api() || !lifetime_api()) {
        reason = KILN_CAP_REASON_SERVICE_MISSING;
        why = !spawn_api()     ? "kiln.spawn is not loaded (or older): no entity list"
              : !world_api()   ? "kiln.world is not loaded (or older): no component reads"
              : !model_ref_api() ? "kiln.internal.model_ref is not registered: no model to tell a held object by"
                                 : "kiln.internal.world.lifetime is not loaded: no entity incarnation";
    } else if (!g_api->feature || !g_api->feature(ks(kIncarnationFeature))) {
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        why = "this build has no exact qualification of the entity lifetime points (qualified/world.entity_incarnation)";
    } else if (!ensure_layout()) {
        std::lock_guard lock(g_mu);
        reason = g_layout_state == 2 ? KILN_CAP_REASON_SYMBOL_MISSING : KILN_CAP_REASON_SERVICE_MISSING;
        why = g_layout_state == 2 ? g_layout_why : "kiln.types is not loaded: no slot catalog";
    }
    if (reason != KILN_CAP_REASON_NONE) {
        report(list_name, KILN_CAP_UNAVAILABLE, reason, why);
        report(vis_name, KILN_CAP_UNAVAILABLE, reason, "needs visuals.creature_attachments: " + why);
        return;
    }
    report(list_name, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
           "a server world's creature children with a slot and a rigid model, by incarnation (dedicated or hosted)");
    bool hide_ok;
    {
        std::lock_guard lock(g_mu);
        hide_ok = g_layout.hide_ok;
    }
    if (!hide_ok)
        report(vis_name, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "kiln.types has no keen::ecs::Hide.isHidden (1 byte) on this build");
    else if (!g_hide_declared)
        report(vis_name, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
               "kiln.world took no tracked writes of Hide for kiln.visuals (" + std::to_string(declared) +
                   "): tracked writes do not work on this build");
    else
        report(vis_name, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE,
               "server tracked writes of Hide.isHidden (replicated type, static evidence); remote presentation not "
               "observed live yet");
}

void attachments_unload() {
    std::lock_guard lock(g_mu);
    g_layout_state = 0;
    g_layout = Layout{};
    g_layout_why.clear();
}

}  // namespace kav
