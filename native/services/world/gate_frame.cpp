// SPDX-License-Identifier: MIT
// The Gate's per-frame binder in kiln.world (lane G10; gate_frame.h has the logic and the rules): the production
// FrameWorld over kiln.world's component lookup (entities.cpp), tracked writes (writes.cpp), teleport (teleport.cpp) and
// the declared programs' write slots (programs.cpp), registered with kiln.internal.gate at on_ready.
// gate: binder frame (the Gate's frame back-end, the frame kind and the teleport action over kiln.world)
#include <map>
#include <memory>
#include <mutex>
#include <string>

#include "gate_frame.h"
#include "ai_target_layout.h"
#include "gate_ai_target.h"
#include "kiln_world_aitarget_internal.h"
#include "lifetime_ledger.h"
#include "services/kiln_gate.h"
#include "services/kiln_types.h"
#include "transform_layout.h"
#include "world_internal.h"

namespace kw {
namespace {

gateframe::AiTargetDeclaration g_ai_target_declaration;
std::unique_ptr<gatetarget::Backend> g_ai_target;  // copied ops stay alive until after the binder is destroyed
std::unique_ptr<gateframe::Binder> g_binder;

const uint8_t* f_transform(void*, uint32_t entity, uint32_t* size) {
    return static_cast<const uint8_t*>(component(entity, kCurrentTransformHash, size));
}
// Frame keys use generation + 1, reserving 0 for absence. The legacy fallback
// of 1 applies only without both verified reads and lifetime coverage.
// Under kiln.world's lifetime ledger the raw generation is the entity's incarnation, and an entity without one (from
// before coverage, or forgotten) answers 0: no key that names a generation can name it.
uint32_t f_generation(void*, uint32_t entity) {
    if (!entity) return 0;
    if (ecs_prod_available()) {
        KilnObjectRef ref{};
        ref.size = sizeof ref;
        // Attachments can advance the service owner epoch. Frame keys belong to the world.
        if (core_entity_open(0, entity, &ref) != KILN_OK) return 0;
        if (ref.generation == lifetime::kNone && lifetime::ledger().started()) return 0;
        return gateframe::entity_generation(ref.generation);
    }
    if (!exists(entity)) return 0;
    if (!lifetime::ledger().started()) return 1;
    // Lifetime coverage is independent of the full ECS read profile. Never
    // give every incarnation the same legacy key once the ledger has started.
    uint32_t serial = lifetime::kNone;
    if (lifetime_current(entity, &serial) != KILN_OK || serial == lifetime::kNone) return 0;
    return gateframe::entity_generation(serial);
}
bool f_exists(void*, uint32_t entity) { return exists(entity); }
// the Kiln identity stamp an entity carries now (GateKey.Of(EntityRef)'s keys: kiln.players' session, kiln.spawn's SpawnTime
// or tracker serial; core/src/entity_stamp.h), and whether f_generation is the verified read (a stamp asked once per generation)
kiln::entitystamp::Source g_stamps;
bool f_stamp(void*, uint32_t entity, uint32_t place, uint64_t* out) { return g_stamps.now(entity, place, out); }
bool f_generation_known(void*) { return ecs_prod_available(); }
bool f_writable(void*, std::string* why) {
    KilnWorldWriteInfo info{};
    info.size = sizeof info;
    if (write_info(KilnStr{nullptr, 0}, kCurrentTransformHash, &info) == KILN_OK && info.state == KILN_WORLD_WRITES_READY) return true;
    if (why)
        *why = info.state == KILN_WORLD_WRITES_PENDING ? "the write program waits for a server world"
               : info.state == KILN_WORLD_WRITES_OFF   ? "tracked writes are off on this build"
                                                        : "no loaded mod lists CurrentTransform in its kiln.mod.json \"writes\" "
                                                          "(the frame fields are tracked writes of it)";
    return false;
}
KilnResult f_submit(void*, uint32_t entity, KilnWorldChangeFn change, KilnWorldWriteFn done, void* ctx) {
    KilnWorldWriteRequest r{};
    r.size = sizeof r;
    r.entity = entity;
    r.component = kCurrentTransformHash;
    r.change = change;
    r.callback = done;
    r.user = ctx;
    uint64_t ticket = 0;
    return gate_write_submit(&r, &ticket);  // the Gate's own queue: old paths keep their places (writes.cpp)
}
bool f_write_now(void*, uint32_t entity, KilnWorldChangeFn change, void* ctx, uint32_t* status) {
    return writes_now(entity, kCurrentTransformHash, change, ctx, status);
}
KilnResult f_teleport(void*, const KilnTeleportRequest* r, uint64_t* id) { return teleport(g_owner, r, id); }
// [{"program", "mod", "who", "writes", "updates", "state"}]: who is the Gate's label of the program's owner
const KilnGateInternalApi* g_gate = nullptr;
const KilnGateApi* g_gate_public = nullptr;  // set_removal: a Kiln service's own write noted KEEP
KilnResult f_keep(void*, KilnOwner owner, uint32_t field, const KilnGateKey* key) {
    return g_gate_public && g_gate_public->set_removal ? g_gate_public->set_removal(owner, field, key, KILN_GATE_REMOVAL_KEEP)
                                                       : KILN_ERR_UNAVAILABLE;
}
std::string jq(const std::string& s) {
    std::string o = "\"";
    for (char c : s) {
        if (c == '"' || c == '\\') o += '\\';
        if (static_cast<unsigned char>(c) >= 0x20) o += c;
    }
    return o + "\"";
}
std::string f_slots(void*) {
    std::string j = "[";
    bool first = true;
    for (const ProgramSlotRow& r : programs_slots()) {
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        const bool known = g_gate && g_gate->owner_info(r.owner, &info) != KILN_ERR_INVALID_ARGUMENT && info.label[0];
        if (!first) j += ',';
        first = false;
        j += "{\"program\":" + jq(r.program) + ",\"mod\":" + jq(r.mod) + ",\"who\":" + jq(known ? info.label : "") +
             ",\"writes\":" + std::to_string(r.writes) + ",\"updates\":" + std::to_string(r.updates) +
             ",\"state\":" + std::to_string(r.state) + "}";
    }
    return j + "]";
}
// the frame back-end (registered as it is: a frame read costs the lease's counter and this lookup)
KilnResult KILN_CALL f_component(void*, uint32_t world_kind, KilnEntity entity, uint32_t hash, const void** out, uint32_t* size) {
    // the server world's components (client-owned kinds are lane G15's)
    const void* p = world_kind == KILN_WORLD_SERVER ? component(entity, hash, size) : nullptr;
    *out = p;
    if (!p && size) *size = 0;
    return p ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// the old paths' tracked writes per (owner, component), counted in Pre when their results are delivered (DESIGN 4.2:
// a write of a field without a journal record is counted, not journaled)
std::mutex g_tracked_mu;
std::map<std::pair<KilnOwner, uint32_t>, uint64_t> g_tracked;
std::string f_tracked(void*) {
    std::map<std::pair<KilnOwner, uint32_t>, uint64_t> copy;
    {
        std::lock_guard l(g_tracked_mu);
        copy = g_tracked;
    }
    std::string j = "[";
    bool first = true;
    for (const auto& [k, n] : copy) {
        KilnGateOwnerInfo info{};
        info.size = sizeof info;
        const bool known = g_gate && g_gate->owner_info(k.first, &info) != KILN_ERR_INVALID_ARGUMENT && info.label[0];
        char hash[16];
        std::snprintf(hash, sizeof hash, "%08x", k.second);
        if (!first) j += ',';
        first = false;
        j += "{\"who\":" + jq(known ? info.label : "") + ",\"component\":\"" + hash + "\",\"writes\":" + std::to_string(n) + "}";
    }
    return j + "]";
}

}  // namespace

void gate_frame_count_write(KilnOwner owner, uint32_t component) {
    if (!owner || owner == g_owner) return;
    std::lock_guard l(g_tracked_mu);
    if (g_tracked.size() < 4096 || g_tracked.count({owner, component})) ++g_tracked[{owner, component}];
}

void gate_frame_declare_ai_target() {
    if (g_ai_target_declaration.run(g_owner, &write_declare) && g_ai_target_declaration.result != KILN_OK)
        KW_W("%s", g_ai_target_declaration.reason.c_str());
}

KilnResult gate_frame_ai_target_declaration(std::string* why) {
    if (why) *why = g_ai_target_declaration.reason;
    return g_ai_target_declaration.result;
}

void gate_frame_init() {
    if (g_binder) return;
    const auto* gate = static_cast<const KilnGateInternalApi*>(
        g_api->service(KilnStr{KILN_GATE_INTERNAL_SERVICE, sizeof(KILN_GATE_INTERNAL_SERVICE) - 1}, KILN_GATE_INTERNAL_VERSION));
    const auto* actions = static_cast<const KilnGateActionsInternalApi*>(g_api->service(
        KilnStr{KILN_GATE_ACTIONS_INTERNAL_SERVICE, sizeof(KILN_GATE_ACTIONS_INTERNAL_SERVICE) - 1}, KILN_GATE_ACTIONS_INTERNAL_VERSION));
    g_gate = gate;
    const auto* pub = static_cast<const KilnGateApi*>(g_api->service(KilnStr{KILN_GATE_SERVICE, sizeof(KILN_GATE_SERVICE) - 1}, KILN_GATE_VERSION));
    g_gate_public = pub && pub->header.size >= offsetof(KilnGateApi, set_removal) + sizeof(void*) ? pub : nullptr;
    if (!gate) {
        KW_I("gate: no kiln.internal.gate in this core: frame reads and writes stay kiln.world's own");
        return;
    }
    gateframe::FrameWorld w;
    g_stamps.init(g_api);
    w.transform = &f_transform;
    w.generation = &f_generation;
    w.exists = &f_exists;
    w.stamp = &f_stamp;
    w.generation_known = &f_generation_known;
    w.writable = &f_writable;
    w.submit = &f_submit;
    w.write_now = &f_write_now;
    w.teleport = &f_teleport;
    w.slots_json = &f_slots;
    w.tracked_json = &f_tracked;
    w.component = &f_component;
    w.keep = &f_keep;
    // ai.target's layout is this build's, from the game's reflection (kiln.types loads before on_ready); without it the
    // binder refuses every operation and the field is gate:unmapped with the reason (combat.shelter's aggro and
    // PreferTarget read it through kiln.internal.world.aitarget's ready)
    aitarget::Layout layout;
    std::string layout_why;
    const auto* types = static_cast<const KilnTypesApi*>(
        g_api->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
    if (aitarget::read_layout(types, &layout, &layout_why)) KW_I("gate: ai.target layout of this build: %s", aitarget::describe(layout).c_str());
    auto target = std::make_unique<gatetarget::Backend>(gatetarget::Host::production(), layout, layout_why);
    if (!target->layout_why().empty())
        KW_W("%s: frame[e:<id>].ai.target, CreatureRef.PreferTarget and the shelter's aggro clears are off",
             target->layout_why().c_str());
    std::string target_why;
    const KilnResult target_rc =
        gatetarget::mapping(g_ai_target_declaration.result, g_ai_target_declaration.reason, *target, &target_why);
    w.value_fields.push_back(target->ops());
    auto b = std::make_unique<gateframe::Binder>(w, target_rc, target_why);
    std::string why;
    if (!b->attach(gate, actions, g_owner, &why)) {
        KW_W("gate: the frame kind is not registered (%s): frame writes through the Gate are refused", why.c_str());
        return;
    }
    if (!why.empty()) KW_W("gate: frame: %s", why.c_str());
    KW_I("gate: frame kind registered (transform.position, transform.scale, programSlots, trackedWrites, teleport, ai.target); frame leases read "
         "kiln.world's components");
    g_ai_target = std::move(target);
    g_binder = std::move(b);
}

// ---- kiln.internal.world.aitarget: Kiln's own writers of a creature's target (kiln.combat's shelter, kiln.creatures'
// PreferTarget) ----
namespace {
bool ai_tick() { return g_api && g_api->on_tick_thread && g_api->on_tick_thread(); }
KilnResult KILN_CALL ai_ready(char* why, size_t cap) {
    std::string reason;
    if (!g_binder || !g_ai_target) reason = "gate:unmapped: ai.target: kiln.world's frame binder is not attached (no Gate in this core)";
    const bool ok = reason.empty() && g_ai_target->available(&reason);
    if (why && cap) std::snprintf(why, cap, "%s", ok ? "" : reason.c_str());
    return ok ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL ai_forget(KilnOwner service, KilnEntity creature, const KilnAiTargetSheltered* entities, uint32_t count,
                               KilnStr source, KilnAiTargetForgetFn done, void* user) {
    if (!service || !creature || (count && !entities) || count > 65536) return KILN_ERR_INVALID_ARGUMENT;
    if (!ai_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_binder || !g_ai_target) return KILN_ERR_UNAVAILABLE;
    std::vector<gatetarget::Backend::Sheltered> list;
    list.reserve(count);
    for (uint32_t i = 0; i < count; ++i) {
        const KilnAiTargetSheltered& s = entities[i];
        if (!s.entity || (s.claim_count && !s.claims) || s.claim_count > 65536) return KILN_ERR_INVALID_ARGUMENT;
        gatetarget::Backend::Sheltered x;
        x.entity = s.entity;
        for (uint32_t k = 0; k < s.claim_count; ++k) {
            gatetarget::Backend::ShelterClaim c;
            c.hold = s.claims[k].hold, c.owner = s.claims[k].owner;
            x.claims.push_back(std::move(c));
        }
        list.push_back(std::move(x));
    }
    void* work = nullptr;
    std::string why;
    const std::string label = source.len && source.ptr ? std::string(source.ptr, source.len) : std::string("kiln.world");
    const KilnResult rc = g_ai_target->forget(service, creature, std::move(list), label, done, user, &work, &why);
    if (rc != KILN_OK || !work) return rc;
    return g_binder->internal(gateframe::kAiTarget, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, 0}, work);
}
KilnResult KILN_CALL ai_forget_release(KilnOwner service, const uint64_t* holds, uint32_t count) {
    if (!service || (count && !holds)) return KILN_ERR_INVALID_ARGUMENT;
    if (!ai_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_ai_target) return KILN_ERR_UNAVAILABLE;
    g_ai_target->forget_release(service, holds, count);
    return KILN_OK;
}
std::string label_of(KilnStr source, const char* fallback) {
    return source.len && source.ptr ? std::string(source.ptr, source.len) : std::string(fallback);
}
KilnResult KILN_CALL ai_prefer(KilnOwner owner, KilnEntity creature, KilnEntity target, KilnStr source) {
    if (!owner || !creature || !target) return KILN_ERR_INVALID_ARGUMENT;
    if (!ai_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_binder || !g_ai_target) return KILN_ERR_UNAVAILABLE;
    void* work = nullptr;
    std::string why;
    const KilnResult rc = g_ai_target->prefer(owner, creature, target, label_of(source, "kiln.creatures"), &work, &why);
    if (rc != KILN_OK || !work) return rc;
    return g_binder->internal(gateframe::kAiTarget, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, 0}, work);
}
KilnResult KILN_CALL ai_prefer_release(KilnOwner owner, KilnEntity creature, KilnStr source) {
    if (!owner || !creature) return KILN_ERR_INVALID_ARGUMENT;
    if (!ai_tick()) return KILN_ERR_WRONG_THREAD;
    if (!g_binder || !g_ai_target) return KILN_ERR_UNAVAILABLE;
    void* work = nullptr;
    const KilnResult rc = g_ai_target->prefer_release(owner, creature, label_of(source, "kiln.creatures"), &work);
    if (rc != KILN_OK || !work) return rc;
    return g_binder->internal(gateframe::kAiTarget, KilnGateKey{sizeof(KilnGateKey), KILN_GATE_KEY_ENTITY, creature, 0}, work);
}
const KilnWorldAiTargetInternalApi kAiTargetTable = {
    {sizeof(KilnWorldAiTargetInternalApi), KILN_WORLD_AITARGET_INTERNAL_VERSION}, &ai_ready, &ai_forget, &ai_forget_release,
    &ai_prefer, &ai_prefer_release};
}  // namespace

KilnResult gate_frame_register_ai_target(const KilnApi* api, KilnOwner owner) {
    return api->register_service(owner,
                                 KilnStr{KILN_WORLD_AITARGET_INTERNAL_SERVICE, sizeof(KILN_WORLD_AITARGET_INTERNAL_SERVICE) - 1},
                                 &kAiTargetTable);
}

void gate_frame_note_ai_target(KilnOwner owner, uint32_t entity, uint32_t before, uint32_t after, const std::string& source) {
    if (!g_binder) return;
    KilnContentValue b{}, a{};
    b.type = a.type = KILN_CV_INT;
    b.i = before, a.i = after;
    g_binder->note_owned(gateframe::kAiTarget, owner, entity, b, a, source);
}

std::string gate_frame_owner_mod(KilnOwner owner) {
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    if (!g_gate || g_gate->owner_info(owner, &info) == KILN_ERR_INVALID_ARGUMENT) return std::to_string(owner);
    return info.mod[0] ? std::string(info.mod) : info.label[0] ? std::string(info.label) : std::to_string(owner);
}

void gate_frame_pre(uint64_t step) {
    if (g_binder) g_binder->pre(step);
}

void gate_frame_world_changing() {
    if (g_binder) g_binder->world_changing();
}

void gate_frame_after_programs(uint64_t step) {
    if (!g_binder) return;
    static std::atomic<bool> told{false};
    if (g_binder->after_programs(step) == KILN_ERR_WRONG_THREAD && !told.exchange(true))
        KW_W("gate: the write program runs off the world's thread here: frame holds are checked from Pre (one step behind a "
             "game that writes the field every step)");
}

void gate_frame_note_write(KilnOwner owner, uint32_t entity, uint32_t offset, const uint8_t* before, const uint8_t* after,
                           uint32_t length, const std::string& mod) {
    if (!g_binder) return;
    const std::string source = mod.empty() ? std::string("World.Write") : "World.Write (" + mod + ")";
    g_binder->note_old_write(owner, entity, offset, before, after, length, source);
}

void gate_frame_note_teleport(KilnOwner owner, const KilnTeleportRequest& r) {
    if (g_binder) g_binder->note_old_teleport(owner, r, g_internal_runs.load(std::memory_order_relaxed), "World.Teleport");
}

}  // namespace kw
