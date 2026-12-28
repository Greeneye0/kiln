// SPDX-License-Identifier: MIT
// gate: binder creatureState (typed movement facts; calm's synchronous bytes are owned Gate raw NOW writes, never untracked)
#include <algorithm>
#include <array>
#include <cmath>
#include <map>
#include <optional>
#include <set>
#include "internal.h"
#include "../movement_fields.h"
#include "../world/kiln_world_lifetime_internal.h"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_gate.h"

namespace kcr {
namespace {
const KilnWorldApi* movement_world() {
    const auto* w=g_api && g_api->service ? static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1)) : nullptr;
    return w && w->header.size >= offsetof(KilnWorldApi,template_component)+sizeof(void*) ? w : nullptr;
}
// Tick-thread only. Caps subscribers run synchronously and may call back into an order model
// whose lock is held by the current snapshot/calm caller. Publish from Pre, never from that call.
// All report names are string literals.
using Reports = std::map<std::string_view,std::pair<bool,std::string>>;
Reports pending_reports;
void report(const char* name, bool ok, const std::string& why) {
    pending_reports[name] = {ok,why};
}
void publish_reports() {
    if (pending_reports.empty()) return;
    Reports work; work.swap(pending_reports); // a reentrant call records the next tick's update
    const auto* c = static_cast<const KilnCapsApi*>(g_api->service(kstr(KILN_CAPS_SERVICE), 1));
    if (!c || c->header.size < offsetof(KilnCapsApi,report)+sizeof(void*) || !c->report) return;
    for (const auto& [name,value] : work) {
        const auto& [ok,why] = value;
        c->report(g_owner, kstr(name), ok ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
            ok ? KILN_CAP_REASON_NONE : KILN_CAP_REASON_SYMBOL_MISSING, kstr(why));
    }
}
KilnStr stable(const std::string& s) {
    static std::mutex mu; static std::set<std::string> pool;
    std::lock_guard lock(mu); const auto& text = *pool.insert(s).first; return kstr(text);
}
struct Vec { float x, y, z; };
KilnVec3 vec(Vec v) { return {v.x,v.y,v.z}; }
uint32_t translate(kiln::movement::Fields& f, const char* type, uint8_t value, const std::vector<std::pair<const char*, uint32_t>>& names) {
    for (const auto& [name, id] : names) if (f.number(type,name) == value) return id;
    return 0;
}
const std::vector<std::pair<const char*,uint32_t>> states = {{"Start",1},{"FindBed",2},{"Idle",3},{"DecideTask",4},
    {"FindTarget",5},{"GoToTarget",6},{"Roam",7},{"Sleep",8},{"Sitting",9},{"Interacting",10},{"NpcSocializing",11},
    {"Eating",12},{"WaitingCloseToPlayer",13},{"AvoidBuildingCursor",14},{"AvoidWater",15},{"InsideWater",16},{"FinishTask",17}};
struct Pending { KilnOwner owner; KilnEntity entity; uint32_t npc; KilnVec3 position; uint64_t sequence; KilnObjectRef ref{}; };
std::mutex queue_mu;
std::map<std::pair<KilnOwner,KilnEntity>,Pending> queue;
uint64_t sequence = 0;
bool cleanup_ready = false, closing = false;
// At most one claim per physical slot. Keep it visible to retirement and stop even during a Gate call.
// The tick thread alone touches game memory. queue_mu protects both lists, never across a Gate write.
// The three threat pools in AggroTarget carry the game's last gain times, even when total aggro decays.
constexpr float kHeldAggro = 100.0f;  // EMF's kOrderAggro
using Gains=std::array<int64_t,3>;
struct Held {
    KilnOwner owner;
    KilnEntity entity, target;
    uint32_t slot, creature_birth, target_birth;
    Gains gains{};
    float ceiling=kHeldAggro;
    bool orphan=false, releasing=false;
};
using SlotKey=std::pair<KilnEntity,uint32_t>;
std::map<SlotKey,Held> held;
const KilnWorldLifetimeInternalApi* lifetime=nullptr;
void KILN_CALL owner_retiring(KilnOwner owner, void*) {
    std::lock_guard lock(queue_mu);
    std::erase_if(queue, [owner](const auto& item) { return item.second.owner == owner; });
    for (auto& [key,h] : held) if (h.owner == owner) h.orphan=true;
}
void KILN_CALL noop(void*) {}
void KILN_CALL world_event(const KilnWorldEvent* event, void*) {
    if (event && event->kind == KILN_WORLD_SERVER) {
        std::lock_guard lock(queue_mu);
        if (event->event == KILN_WORLD_STOPPING) { closing=true; queue.clear(); held.clear(); }
        else if (event->event == KILN_WORLD_STARTED) closing=false;
    }
}
const KilnGateApi* gate() {
    const auto* g = g_api && g_api->service ? static_cast<const KilnGateApi*>(g_api->service(kstr(KILN_GATE_SERVICE), 1)) : nullptr;
    return g && g->header.size >= offsetof(KilnGateApi, result) + sizeof(void*) && g->write && g->result ? g : nullptr;
}
struct Edit { uintptr_t address; uint32_t bytes; uint64_t value; uint32_t mark; uint32_t cleared_slot=KILN_CREATURE_AGGRO_NO_SLOT; };
// All addresses are derived from the running reflection and remain private to the service.
bool location(kiln::movement::Fields& f, KilnEntity entity, const char* component_name, const std::string& path,
              uint32_t expected_size, uintptr_t& out) {
    uint64_t offset = 0; uint32_t bytes = 0, n = 0;
    if (!f.layout(component_name,path,offset,bytes)) return false;
    if (bytes != expected_size) { f.why=std::string(component_name)+"."+path+": field size differs"; return false; }
    const void* p = f.world->component(entity,f.world->component_hash(kstr(component_name)),&n);
    if (!p || offset > n || bytes > n-offset) { f.why=std::string(component_name)+"."+path+": component unavailable"; return false; }
    out = reinterpret_cast<uintptr_t>(p) + offset; return true;
}
// One attributed synchronous Gate RAW write (NOW + SESSION, removal KEEP). applied: Gate wrote it; maybe: the bytes may
// have changed (applied, or accepted with its receipt lost). There is no raw memcpy fallback.
struct Written { bool applied = false, maybe = false; };
Written gate_raw(KilnOwner owner, const Edit& e, const char* source) {
    char ref[80]; std::snprintf(ref,sizeof ref,"raw[addr:0x%llx:%u]",static_cast<unsigned long long>(e.address),e.bytes);
    KilnGateWrite write{}; write.size=sizeof write; write.kind=KILN_GATE_RAW_WRITE; write.ref=kstr(ref);
    write.value.type=KILN_CV_INT; write.value.i=static_cast<int64_t>(e.value); write.flags=KILN_GATE_NOW | KILN_GATE_SESSION;
    write.removal=KILN_GATE_REMOVAL_KEEP; write.source=kstr(source);
    KilnGateResult r{}; r.size=sizeof r;
    uint64_t ticket=0;
    const auto rc=gate()->write(owner,&write,&ticket);
    const auto receipt=rc == KILN_OK ? gate()->result(ticket,&r) : rc;
    Written w;
    w.applied=rc == KILN_OK && receipt == KILN_OK && (r.outcome == KILN_GATE_APPLIED || r.outcome == KILN_GATE_CLAMPED);
    w.maybe=w.applied || (rc == KILN_OK && receipt != KILN_OK);
    return w;
}
// rouse's rest states (#500), read by name as calm reads Combat and Idle. A creature in one of them does not start a fight
// from a threat alone (EMF's list, from the game: src/core/enemy_orders.cpp). Attacks, hits, falls, death are not on it.
constexpr const char* kRestStates[] = {"Idle","Investigate","ReturnHome","FleeHome","WaitAtHome","ReactToNoise","Patrol",
    "TurnAfterPatrol","WaitAfterPatrol","Roaming","Flee","WaitAfterFlee","Guard","Sleep","MoveToMarker"};
struct RouseLayout { int64_t combat = -1, idle = -1; std::vector<int64_t> rest; std::string missing, why; };
// why: what keeps rouse from writing on this build; missing: the rest states it has no name for (left out).
RouseLayout rouse_layout(kiln::movement::Fields& f) {
    RouseLayout r; uint64_t offset=0; uint32_t size=0;
    struct Field { const char* component; const char* path; uint32_t bytes; };
    const Field fields[] = {{"DynamicEnemy01BehaviorState","state",1},{"SelectedTargets","targets[0].targetEntityId.id",4}};
    for (const auto& [component,path,bytes] : fields) {
        if (!f.layout(component,path,offset,size)) { r.why=f.why.empty()?"Rouse field layout unavailable":f.why; return r; }
        if (size != bytes) { r.why=std::string(component)+"."+path+": field size differs"; return r; }
    }
    r.combat=f.number("keen::enemy01::State","Combat"); r.idle=f.number("keen::enemy01::State","Idle");
    if (r.combat < 0 || r.idle < 0) { r.why="keen::enemy01::State: Combat or Idle is not on this build"; return r; }
    for (const char* name : kRestStates) {
        const int64_t v=f.number("keen::enemy01::State",name);
        if (v >= 0) r.rest.push_back(v); else r.missing+=(r.missing.empty() ? "" : ", ")+std::string(name);
    }
    return r;
}
// The last good layout. kiln-emf asks at every step for every creature that is out of its fight, and the names are the
// build's: they are looked up once, and again by rouse_ready. A failed look is not kept. Tick thread only.
std::optional<RouseLayout> rouse_known;
// Keep offsets only. The component address and size must be checked on every call.
struct AggroLayout {
    uint32_t start=0, stride=0, count=0, id=0, state=0, aggro=0;
    uint8_t unknown=0, alarmed=0;
    std::array<uint32_t,3> gain_offsets{};
    size_t pools=0;
};
std::optional<AggroLayout> aggro_known;
bool aggro_layout(kiln::movement::Fields& f) {
    if (aggro_known) return true;
    AggroLayout a;
    uint64_t at=0, offset=0; uint32_t bytes=0, size=0;
    if (!f.layout("DynamicAggro","targets",at,bytes) || !f.layout("DynamicAggro","targets[0]",offset,a.stride) ||
        !a.stride || !bytes || bytes % a.stride || offset != at ||
        a.stride != kiln::game_enum::type_size(f.types,"keen::ecs::AggroTarget")) {
        if (f.why.empty()) f.why="Aggro target array layout unavailable";
        return false;
    }
    a.start=static_cast<uint32_t>(at);
    a.count=bytes/a.stride;
    auto field=[&](const char* path,uint32_t n,uint32_t& dest) {
        if (!f.layout("DynamicAggro",path,offset,size) || size != n || offset < at || offset-at+n > a.stride) {
            if (f.why.empty()) f.why=std::string("DynamicAggro.")+path+": field layout differs";
            return false;
        }
        dest=static_cast<uint32_t>(offset-at); return true;
    };
    if (!field("targets[0].entityId.id",4,a.id) || !field("targets[0].state",1,a.state) ||
        !field("targets[0].aggro",4,a.aggro)) return false;
    const auto unknown=f.number("keen::ecs::AggroTargetState","Unknown"), alarmed=f.number("keen::ecs::AggroTargetState","Alarmed");
    if (unknown < 0 || unknown > 255 || alarmed < 0 || alarmed > 255 || unknown == alarmed) {
        f.why="keen::ecs::AggroTargetState: Unknown or Alarmed missing or invalid"; return false;
    }
    a.unknown=static_cast<uint8_t>(unknown); a.alarmed=static_cast<uint8_t>(alarmed);
    // Some layouts have fewer pools or no lastGain. Never infer the stride or read beyond the reflected array.
    for (; a.pools<a.gain_offsets.size(); ++a.pools) {
        const std::string path="targets[0].aggroPools["+std::to_string(a.pools)+"].lastGain";
        if (!field(path.c_str(),8,a.gain_offsets[a.pools])) { f.why.clear(); break; }
    }
    aggro_known=a; return true;
}
uint64_t float_bits(float v) { uint32_t u=0; std::memcpy(&u,&v,4); return u; }
struct AggroSlot { uint32_t id = 0; uint8_t state = 0; float aggro = 0; Gains gains{}; };
struct AggroMemory {
    const AggroLayout& layout;
    const uint8_t* first = nullptr;
    AggroMemory(const KilnWorldApi* w,KilnEntity entity) : layout(*aggro_known) {
        uint32_t bytes=0;
        const auto* p=static_cast<const uint8_t*>(w->component(entity,w->component_hash(kstr("DynamicAggro")),&bytes));
        if (p && layout.start <= bytes && layout.stride*layout.count <= bytes-layout.start) first=p+layout.start;
    }
    const uint8_t* slot(uint32_t i) const { return first+i*layout.stride; }
    bool read(uint32_t i,AggroSlot& out) const {
        if (!first || i >= layout.count) return false;
        for (size_t pool=0; pool<layout.pools; ++pool)
            if (!seh_read(slot(i)+layout.gain_offsets[pool],&out.gains[pool],8)) return false;
        return seh_read(slot(i)+layout.id,&out.id,4) &&
            seh_read(slot(i)+layout.state,&out.state,1) && seh_read(slot(i)+layout.aggro,&out.aggro,4);
    }
};
bool claim_active(const Held& h,bool for_write=true) {
    std::lock_guard lock(queue_mu);
    const auto it=held.find({h.entity,h.slot});
    return it!=held.end() && it->second.owner==h.owner && it->second.target==h.target &&
        (!for_write || it->second.orphan==h.orphan) &&
        it->second.creature_birth==h.creature_birth && it->second.target_birth==h.target_birth;
}
bool clear_slot(const AggroMemory& mem,const Held& h,bool& changed,std::string& why) {
    const auto i=h.slot;
    changed=false; AggroSlot now;
    if (!mem.read(i,now)) { why="DynamicAggro slot unavailable"; return false; }
    if (now.id != h.target) { why="Its slot no longer names the target (emptied or taken): left as it is"; return true; }
    if (!(now.aggro <= h.ceiling) || now.gains != h.gains) { why="The game gained threat: left as it is"; return true; }
    const auto& a=mem.layout;
    const auto at=reinterpret_cast<uintptr_t>(mem.slot(i));
    const Edit edits[]={{at+a.state,1,a.unknown,MK_AGGRO},{at+a.aggro,4,0,MK_AGGRO},{at+a.id,4,0,MK_AGGRO}};
    bool maybe=false;
    for (const auto& e : edits) {
        const auto w=claim_active(h) ? gate_raw(h.orphan ? g_owner : h.owner,e,"Creature.AggroHold") : Written{};
        maybe=maybe || w.maybe;
        if (!w.applied) { if (maybe) mark_request(h.entity,MK_AGGRO); why="Synchronous aggro release refused by Gate"; return false; }
    }
    mark_request(h.entity,MK_AGGRO); changed=true; why.clear(); return true;
}
}

KilnResult KILN_CALL npc_motion_api(KilnEntity entity, KilnNpcMotionSnapshot* out) {
    if (!out || out->size < sizeof *out || !entity) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto* w = movement_world();
    if (w && w->in_program && w->in_program()) return KILN_ERR_WRONG_THREAD;
    if (!w || !world()) return KILN_ERR_UNAVAILABLE;
    const uint32_t size = out->size; *out = {}; out->size = size; out->entity = entity;
    std::snprintf(out->display_name,sizeof out->display_name,"Villager %u",entity);
    kiln::movement::Fields f(g_api,w,&seh_read);
    auto no = [&](const std::string& why, KilnResult rc = KILN_ERR_UNAVAILABLE) {
        std::snprintf(out->reason,sizeof out->reason,"%s",why.c_str()); report("creatures.npc_motion",false,why); return rc;
    };
    if (!f.has(entity,"DynamicActiveNpcState")) return no("No villager state",KILN_ERR_NOT_FOUND);
    if (!f.types) return no("Villager reflection unavailable");
    for (const auto& [name,id] : states) {
        (void)id;
        if (f.number("keen::active_npc::State",name) < 0) return no(std::string("Villager state enum unavailable: ")+name);
    }
    for (const char* name : {"None","WantsToRoam","WantsToSitDown","WantsToInteract","WantsToSocialize","WantsToSleep","WantsToEat","WantsToIdle"})
        if (f.number("keen::active_npc::Decision",name) < 0) return no(std::string("Villager decision enum unavailable: ")+name);
    uint8_t state=0, previous=0, decision=0; bool override_range=false;
    Vec home{}, target{}, wt{}, original{};
    if (!f.read(entity,"DynamicActiveNpcState","state",state) || !f.read(entity,"DynamicActiveNpcState","previousState",previous) ||
        !f.read(entity,"DynamicActiveNpcState","decision",decision) ||
        !f.read(entity,"ActiveNpcState","npcId.value",out->npc_id,true) ||
        !f.read(entity,"ActiveNpcState","roamingSetup.maxRadiusFromSpawn",out->roaming_radius,true) ||
        !f.read(entity,"ActiveNpcState","searchTargetSetup.targetRadius",out->target_radius,true) ||
        !f.read(entity,"ActiveNpcState","searchTargetSetup.bedRadius",out->bed_radius,true) ||
        !f.read(entity,"ActiveNpcStateSaved","spawnPosition",home) ||
        !f.read(entity,"ActiveNpcStateSaved","overrideRoamingRange",override_range) ||
        !f.read(entity,"ActiveNpcStateSaved","roamingRange",out->roaming_range)) return no(f.why);
    if (!out->npc_id || w->position(entity,&out->position) != KILN_OK) return no("No villager identity/position",KILN_ERR_NOT_FOUND);
    out->state = translate(f,"keen::active_npc::State",state,states);
    out->previous_state = translate(f,"keen::active_npc::State",previous,states);
    out->decision = translate(f,"keen::active_npc::Decision",decision,{{"WantsToRoam",1},{"WantsToSitDown",2},{"WantsToInteract",3},{"WantsToSocialize",4},{"WantsToSleep",5},{"WantsToEat",6},{"WantsToIdle",7}});
    out->override_roaming_range = override_range; out->home = vec(home);
    if (f.has(entity,"NpcCommon")) {
        uint8_t interaction=0;
        if (!f.read(entity,"NpcCommon","interactionStates",interaction) || !f.read(entity,"NpcCommon","closestPlayerDistance",out->closest_player_distance) ||
            !f.read(entity,"NpcCommon","currentTargetPosition",target)) return no(f.why);
        // These unnamed engine bits are private: callers get one stable semantic flag.
        out->flags |= 1; out->interaction_flags = (interaction & 0x0b) ? KILN_NPC_INTERACTION_TALKING : 0; out->current_target = vec(target);
    }
    if (f.has(entity,"DynamicPathWalker")) {
        for (const char* name : {"TargetReached","TargetNotReachable"})
            if (f.number("keen::ecs::PathWalkerState",name) < 0) return no("Path walker state enum unavailable");
        uint8_t ws=0, result=0;
        if (!f.read(entity,"DynamicPathWalker","state",ws) || !f.read(entity,"DynamicPathWalker","lastPathfindingResult",result) ||
            !f.read(entity,"DynamicPathWalker","lastResultTick",out->last_result_tick) ||
            !f.read(entity,"DynamicPathWalker","targetPosition",wt) || !f.read(entity,"DynamicPathWalker","originalTargetPosition",original)) return no(f.why);
        out->walker_state = translate(f,"keen::ecs::PathWalkerState",ws,{{"TargetReached",8},{"TargetNotReachable",9}});
        const char* names[] = {"None","PathFound","NoPathFound","NoFreePath","NoOccupiedPath","NoStartNodeFound","NoTargetNodeFound","MaxIterationsReached","OpenListOutOfMemory","NodesOutOfMemory"};
        out->path_result = UINT32_MAX;
        for (uint32_t n=0; n<10; ++n) {
            const auto value=f.number("keen::ecs::PathfindingResult",names[n]);
            if (value < 0) return no("Path result enum unavailable");
            if (value == result) out->path_result=n;
        }
        out->walker_target=vec(wt); out->original_walker_target=vec(original); out->flags |= 2;
    }
    f.name(entity,out->display_name,sizeof out->display_name,"Villager");
    report("creatures.npc_motion",true,""); return KILN_OK;
}
KilnResult KILN_CALL npc_go_to_api(KilnOwner owner, KilnEntity entity, KilnVec3 position) {
    if (!owner || !entity || !std::isfinite(position.x) || !std::isfinite(position.y) || !std::isfinite(position.z) ||
        std::abs(position.x) >= 2147483648.0 || std::abs(position.y) >= 2147483648.0 || std::abs(position.z) >= 2147483648.0) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    if (!program_commands_active()) return KILN_ERR_UNAVAILABLE;
    KilnNpcMotionSnapshot s{}; s.size=sizeof s;
    auto rc=npc_motion_api(entity,&s); if (rc != KILN_OK) return rc;
    std::lock_guard lock(queue_mu);
    if (!cleanup_ready || closing) return KILN_ERR_UNAVAILABLE;
    if (const auto alive = g_api->post(owner,&noop,nullptr); alive != KILN_OK) return alive;
    auto key=std::make_pair(owner,entity); auto found=queue.find(key);
    const auto order=found == queue.end() ? ++sequence : found->second.sequence;
    KilnObjectRef ref{}; ref.size=sizeof ref;
    const auto* w=movement_world();
    if (!w->entity_open || !w->entity_validate || w->entity_open(g_owner,0,KILN_WORLD_SERVER,0,entity,&ref) != KILN_OK) return KILN_ERR_UNAVAILABLE;
    queue[key]={owner,entity,s.npc_id,position,order,ref}; return KILN_OK;
}
KilnResult KILN_CALL npc_go_to_drop_api(KilnOwner owner, KilnEntity entity) {
    if (!owner || !entity) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    std::lock_guard lock(queue_mu); return queue.erase({owner,entity}) ? KILN_OK : KILN_ERR_NOT_FOUND;
}
void motion_pre() {
    publish_reports(); // no queue or caller lock held
    // Snapshot only live claims. An owner can retire on another thread while a write is in progress.
    static std::vector<Held> work;
    work.clear();
    {
        std::lock_guard lock(queue_mu);
        for (const auto& [key,h] : held) work.push_back(h);
    }
    for (const auto& h : work) {
        if (!h.orphan && !h.releasing) {
            uint32_t birth=0;
            const auto rc=lifetime->current(h.entity,&birth);
            if (rc == KILN_ERR_NOT_FOUND || (rc == KILN_OK && birth != h.creature_birth)) {
                std::lock_guard lock(queue_mu);
                held.erase({h.entity,h.slot});
                continue;
            }
            const auto target=lifetime->current(h.target,&birth);
            if (target != KILN_ERR_NOT_FOUND && !(target == KILN_OK && birth != h.target_birth)) continue;
        }
        KilnCreatureAggroResult r{}; r.size=sizeof r;
        aggro_hold_api(h.owner,h.entity,h.target,KILN_CREATURE_AGGRO_RELEASE,&r);
    }
    std::lock_guard lock(queue_mu);
    std::erase_if(queue,[](const auto& item) { return !entity_exists(item.second.entity); });
}
void motion_emit(const std::function<bool(const KilnNpcCommand&)>& emit) {
    std::lock_guard lock(queue_mu);
    std::vector<Pending> work; for (const auto& [key,p] : queue) work.push_back(p);
    std::sort(work.begin(),work.end(),[](auto& a,auto& b) { return a.sequence < b.sequence; });
    std::set<uint32_t> sent;
    for (const auto& p : work) {
        if (!sent.insert(p.npc).second) continue;
        KilnObjectInfo info{}; info.size=sizeof info;
        const auto rc=movement_world()->entity_validate(g_owner,&p.ref,&info);
        if (rc != KILN_OK || info.status != KILN_ECS_OK || !(info.flags & KILN_OBJECT_ALIVE)) {
            if (info.status == KILN_ECS_ABSENT || info.status == KILN_ECS_STALE) queue.erase({p.owner,p.entity});
            continue;
        }
        KilnNpcCommand c{}; c.size=sizeof c; c.type=KILN_NPC_CMD_GOTO; c.npc_id=p.npc; c.position=p.position; c.rotation[3]=1;
        if (emit(c)) queue.erase({p.owner,p.entity}); // a full game buffer retries, without losing a newer replacement
    }
}
void motion_ready() {
    KilnHandle h=0;
    const auto* hooks=static_cast<const KilnHooksApi*>(g_api->service(kstr(KILN_HOOKS_SERVICE),1));
    const auto* life=static_cast<const KilnWorldLifetimeInternalApi*>(
        g_api->service(kstr(KILN_WORLD_LIFETIME_INTERNAL_SERVICE),KILN_WORLD_LIFETIME_INTERNAL_VERSION));
    lifetime=life && life->header.size >= sizeof *life && life->header.version == KILN_WORLD_LIFETIME_INTERNAL_VERSION &&
        life->current && life->ready ? life : nullptr;
    cleanup_ready = hooks && hooks->header.size >= offsetof(KilnHooksApi,subscribe_owner_retiring)+sizeof(void*) &&
        hooks->subscribe_owner_retiring && hooks->subscribe_owner_retiring(g_owner,&owner_retiring,nullptr,&h)==KILN_OK &&
        g_api->subscribe_world && g_api->subscribe_world(g_owner,&world_event,nullptr,&h)==KILN_OK;
}

KilnResult KILN_CALL calm_ready_api(KilnStr* reason) {
    if (!reason) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) { *reason=stable("Call on the server tick thread"); return KILN_ERR_WRONG_THREAD; }
    std::string why = !gate() ? "Synchronous Gate data writes unavailable" : !movement_world() ? "kiln.world unavailable" : "";
    if (why.empty()) {
        kiln::movement::Fields f(g_api,movement_world(),&seh_read);
        uint64_t offset=0; uint32_t size=0;
        struct Field { const char* component; const char* path; uint32_t bytes; };
        const Field fields[] = {
            {"DynamicAggro","targets[0].state",1},{"DynamicAggro","targets[0].aggro",4},{"DynamicAggro","targets[0].entityId.id",4},
            {"SelectedTargets","targets[0].targetEntityId.id",4},{"SelectedTargets","targets[0].targetRootEntityId.id",4},
            {"DynamicEnemy01BehaviorState","state",1}};
        for (const auto& [component,path,bytes] : fields) {
            if (!f.layout(component,path,offset,size)) { why=f.why.empty()?"Calm field layout unavailable":f.why; break; }
            if (size != bytes) { why=std::string(component)+"."+path+": field size differs"; break; }
        }
        if (why.empty() && (f.number("keen::ecs::AggroTargetState","Unknown") < 0 ||
            f.number("keen::enemy01::State","Combat") < 0 || f.number("keen::enemy01::State","Idle") < 0)) why="Aggro/enemy state enum unavailable";
    }
    *reason=stable(why); report("creatures.calm",why.empty(),why); return why.empty() ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL calm_api(KilnOwner owner, KilnEntity entity, uint32_t scope, KilnCreatureCalmResult* out) {
    if (!owner || !entity || scope > KILN_CREATURE_CALM_ALL || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto* w=movement_world();
    if (w && w->in_program && w->in_program()) return KILN_ERR_WRONG_THREAD;
    if (!w || !world()) return KILN_ERR_UNAVAILABLE;
    const uint32_t size=out->size; *out={}; out->size=size;
    kiln::movement::Fields f(g_api,w,&seh_read); f.name(entity,out->display_name,sizeof out->display_name,"Creature");
    auto no=[&](const std::string& why) { out->slots=0; out->dropped=0; out->reason=stable(why); report("creatures.calm",false,why); return KILN_ERR_UNAVAILABLE; };
    if (!gate()) return no("Synchronous Gate data writes unavailable");
    if (!entity_exists(entity)) return KILN_ERR_NOT_FOUND;
    uint64_t at=0; uint32_t bytes=0;
    if (!f.layout("DynamicAggro","targets",at,bytes)) return no(f.why);
    const auto stride=kiln::game_enum::type_size(f.types,"keen::ecs::AggroTarget");
    if (!stride || bytes % stride) return no("Aggro target array layout unavailable");
    const int64_t unknown=f.number("keen::ecs::AggroTargetState","Unknown"), combat=f.number("keen::enemy01::State","Combat"), idle=f.number("keen::enemy01::State","Idle");
    if (unknown < 0 || combat < 0 || idle < 0) return no("Aggro/enemy state enum unavailable");
    std::vector<Edit> edits;
    auto add=[&](uint32_t mark,const char* comp,const std::string& path,uint32_t n,uint64_t value) {
        uintptr_t address=0; if (!location(f,entity,comp,path,n,address)) return false;
        edits.push_back({address,n,value,mark}); return true;
    };
    auto eligible=[&](uint32_t id) { return id && (scope == KILN_CREATURE_CALM_ALL || f.has(id,"PlayerState")); };
    for (uint32_t i=0; i<bytes/stride; ++i) {
        const std::string p="targets["+std::to_string(i)+"]"; uint32_t id=0;
        if (!f.read(entity,"DynamicAggro",(p+".entityId.id").c_str(),id)) return no(f.why);
        if (!eligible(id)) continue;
        if (!add(MK_AGGRO,"DynamicAggro",p+".state",1,static_cast<uint8_t>(unknown)) || !add(MK_AGGRO,"DynamicAggro",p+".aggro",4,0) ||
            !add(MK_AGGRO,"DynamicAggro",p+".entityId.id",4,0)) return no(f.why);
        edits.back().cleared_slot=i; // the id write ends this slot's ownership, even if a later write fails
        ++out->slots;
    }
    uint32_t selected=0;
    if (!f.read(entity,"SelectedTargets","targets[0].targetEntityId.id",selected)) return no(f.why);
    if (eligible(selected)) {
        if (!add(MK_TARGETS,"SelectedTargets","targets[0].targetEntityId.id",4,0) || !add(MK_TARGETS,"SelectedTargets","targets[0].targetRootEntityId.id",4,0)) return no(f.why);
        out->dropped=selected; selected=0;
    }
    uint8_t state=0;
    if (!f.read(entity,"DynamicEnemy01BehaviorState","state",state)) return no(f.why);
    if (!selected && state == combat && !add(MK_AI,"DynamicEnemy01BehaviorState","state",1,static_cast<uint8_t>(idle))) return no(f.why);
    // Preflight every layout before the first write. NOW receipts make synchronous refusal explicit; never fallback to raw memcpy.
    uint32_t marks=0;
    for (const auto& e : edits) {
        const auto written=gate_raw(owner,e,"Creature.Calm");
        if (written.maybe) marks |= e.mark;  // a lost receipt: the bytes may already have changed
        if (written.maybe && e.cleared_slot != KILN_CREATURE_AGGRO_NO_SLOT) {
            std::lock_guard lock(queue_mu);
            held.erase({entity,e.cleared_slot});
        }
        if (!written.applied) {
            if (marks) mark_request(entity,marks);
            return no(marks ? "Synchronous calm refused; some writes may have applied" : "Synchronous calm refused by Gate");
        }
    }
    if (marks) mark_request(entity,marks);
    out->reason=stable(""); report("creatures.calm",true,""); return KILN_OK;
}

KilnResult KILN_CALL rouse_ready_api(KilnStr* reason) {
    if (!reason) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) { *reason=stable("Call on the server tick thread"); return KILN_ERR_WRONG_THREAD; }
    std::string why = !gate() ? "Synchronous Gate data writes unavailable" : !movement_world() ? "kiln.world unavailable" : "", missing;
    if (why.empty()) {
        kiln::movement::Fields f(g_api,movement_world(),&seh_read);
        const auto layout=rouse_layout(f); why=layout.why; missing=layout.missing;
        if (why.empty()) rouse_known=layout; else rouse_known.reset();
    }
    report("creatures.rouse",why.empty(),why);
    if (!why.empty()) { *reason=stable(why); return KILN_ERR_UNAVAILABLE; }
    *reason=stable(missing.empty() ? "" : "Rest states not on this build, left out: "+missing); return KILN_OK;
}
KilnResult KILN_CALL rouse_api(KilnOwner owner, KilnEntity entity, uint32_t mode, KilnCreatureRouseResult* out) {
    if (!owner || !entity || mode > KILN_CREATURE_ROUSE_SETTLE || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto* w=movement_world();
    if (w && w->in_program && w->in_program()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size=out->size; *out={}; out->size=size;
    auto no=[&](const std::string& why) { out->reason=stable(why); report("creatures.rouse",false,why); return KILN_ERR_UNAVAILABLE; };
    auto left=[&](const std::string& why) { out->reason=stable(why); report("creatures.rouse",true,""); return KILN_OK; };
    if (!w || !world()) { out->reason=stable("No server world"); return KILN_ERR_UNAVAILABLE; }  // between worlds: not the build's lack
    if (!gate()) return no("Synchronous Gate data writes unavailable");
    if (!entity_exists(entity)) return KILN_ERR_NOT_FOUND;
    kiln::movement::Fields f(g_api,w,&seh_read);
    if (!rouse_known) {
        auto found=rouse_layout(f);
        if (!found.why.empty()) return no(found.why);
        rouse_known=std::move(found);
    }
    const auto& layout=*rouse_known;
    // one creature's lack, not the build's: no capability report
    if (!f.has(entity,"DynamicEnemy01BehaviorState")) { out->reason=stable("No enemy AI (DynamicEnemy01BehaviorState)"); return KILN_ERR_UNAVAILABLE; }
    uint8_t state=0; uint32_t pick=0;
    if (!f.read(entity,"DynamicEnemy01BehaviorState","state",state)) return no(f.why);
    if (f.has(entity,"SelectedTargets") && !f.read(entity,"SelectedTargets","targets[0].targetEntityId.id",pick)) return no(f.why);
    out->before=out->after=state;
    const bool target=pick && entity_exists(pick);
    int64_t to=-1;
    if (mode == KILN_CREATURE_ROUSE_FIGHT) {
        if (std::find(layout.rest.begin(),layout.rest.end(),int64_t{state}) == layout.rest.end())
            return left("Not at rest (state "+std::to_string(state)+"): left as it is");
        if (!target) return left("No target to fight: left as it is");
        to=layout.combat;
    } else {
        if (state != layout.combat) return left("Not in Combat (state "+std::to_string(state)+"): left as it is");
        if (target) return left("It still has a target: the game ends that fight");
        to=layout.idle;
    }
    uintptr_t address=0;
    if (!location(f,entity,"DynamicEnemy01BehaviorState","state",1,address)) return no(f.why);
    const auto written=gate_raw(owner,{address,1,static_cast<uint64_t>(to),MK_AI},"Creature.Rouse");
    if (written.maybe) mark_request(entity,MK_AI);
    if (!written.applied) return no("Synchronous rouse refused by Gate");
    out->changed=1; out->after=static_cast<uint32_t>(to);
    report("creatures.rouse",true,""); return KILN_OK;
}

KilnResult KILN_CALL aggro_hold_ready_api(KilnStr* reason) {
    if (!reason) return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) { *reason=stable("Call on the server tick thread"); return KILN_ERR_WRONG_THREAD; }
    std::string why = !gate() ? "Synchronous Gate data writes unavailable" : !movement_world() ? "kiln.world unavailable" : "";
    if (why.empty() && !cleanup_ready) why="Owner cleanup unavailable";
    if (why.empty() && (!lifetime || lifetime->ready(nullptr,0) != KILN_OK)) why="Entity lifetime tracking unavailable";
    aggro_known.reset();
    if (why.empty()) { kiln::movement::Fields f(g_api,movement_world(),&seh_read); if (!aggro_layout(f)) why=f.why; }
    *reason=stable(why); report("creatures.aggro_hold",why.empty(),why); return why.empty() ? KILN_OK : KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL aggro_hold_api(KilnOwner owner, KilnEntity entity, KilnEntity target, uint32_t mode, KilnCreatureAggroResult* out) {
    if (!owner || !entity || !target || target == entity || mode > KILN_CREATURE_AGGRO_RELEASE || !out || out->size < sizeof *out)
        return KILN_ERR_INVALID_ARGUMENT;
    if (!on_tick()) return KILN_ERR_WRONG_THREAD;
    const auto* w=movement_world();
    if (w && w->in_program && w->in_program()) return KILN_ERR_WRONG_THREAD;
    const uint32_t size=out->size; *out={}; out->size=size; out->slot=KILN_CREATURE_AGGRO_NO_SLOT;
    auto no=[&](const std::string& why) { out->reason=stable(why); report("creatures.aggro_hold",false,why); return KILN_ERR_UNAVAILABLE; };
    auto left=[&](const std::string& why) { out->reason=stable(why); report("creatures.aggro_hold",true,""); return KILN_OK; };
    std::optional<Held> mine;
    {
        std::lock_guard lock(queue_mu);
        if (closing || !cleanup_ready) return no("Server world stopping or owner cleanup unavailable");
        for (auto it=held.lower_bound({entity,0}); it!=held.end() && it->first.first==entity; ++it) {
            auto& h=it->second;
            if (h.owner != owner || h.target != target) continue;
            if (mode == KILN_CREATURE_AGGRO_RELEASE) h.releasing=true; // retry at Pre until cleared or superseded
            else if (h.orphan) return KILN_ERR_REVOKED;
            mine=h;
            out->held=1; out->slot=h.slot;
            break;
        }
    }
    auto forget=[&] {
        if (!mine) return;
        std::lock_guard lock(queue_mu);
        held.erase({entity,mine->slot});
        mine.reset();
        out->held=0;
    };
    if (!w || !world()) { out->reason=kstr("No server world"); return KILN_ERR_UNAVAILABLE; }
    if (!lifetime) return no("Entity lifetime tracking unavailable");
    // A placed object can have no template. The ledger sees the record itself.
    uint32_t creature_birth=0, target_birth=0;
    const auto creature_rc=lifetime->current(entity,&creature_birth);
    if (creature_rc == KILN_ERR_NOT_FOUND && !entity_exists(entity)) { forget(); return KILN_ERR_NOT_FOUND; }
    if (mode == KILN_CREATURE_AGGRO_RELEASE && !mine) return left("No entry of this caller names the target");
    const auto target_rc=lifetime->current(target,&target_birth);
    const bool gone=target_rc == KILN_ERR_NOT_FOUND && !entity_exists(target);
    if (creature_rc != KILN_OK || !creature_birth || (!gone && (target_rc != KILN_OK || !target_birth))) {
        out->reason=kstr("Entity lifetime unavailable"); return KILN_ERR_UNAVAILABLE;
    }
    if (mine && (mine->creature_birth != creature_birth || (!gone && mine->target_birth != target_birth))) {
        forget(); return left("The creature or target id was reused");
    }
    if (gone && !mine) return left("The target is gone");
    if (!gate()) return no("Synchronous Gate data writes unavailable");
    kiln::movement::Fields f(g_api,w,&seh_read);
    if (!aggro_layout(f)) return no(f.why);
    const AggroMemory mem(w,entity);
    if (!mem.first) { out->reason=kstr("No threat memory (DynamicAggro)"); return KILN_ERR_UNAVAILABLE; }
    const auto& layout=mem.layout;
    // A lost receipt can mean that the id was written or cleared. If the aggro zero went through
    // but the id clear failed, even a small subsequent gain belongs to the game.
    auto read_back=[&] {
        AggroSlot after;
        // Retirement changes the writer, but the orphan retry still needs the result of this write.
        if (!claim_active(*mine,false) || !mem.read(mine->slot,after)) return;
        if (after.id != target || after.gains != mine->gains) { forget(); return; }
        std::lock_guard lock(queue_mu);
        const auto it=held.find({entity,mine->slot});
        if (it!=held.end()) it->second.ceiling=std::min(kHeldAggro,after.aggro);
    };
    if (mode == KILN_CREATURE_AGGRO_RELEASE || gone) {
        bool changed=false; std::string why;
        if (!clear_slot(mem,*mine,changed,why)) {
            read_back();
            return no(why);
        }
        forget();
        out->changed=changed?1:0;
        if (!changed) return left(why);
        out->reason=kstr(""); report("creatures.aggro_hold",true,""); return KILN_OK;
    }
    uint32_t slot=KILN_CREATURE_AGGRO_NO_SLOT;
    AggroSlot now;
    bool refresh=false;
    for (uint32_t i=0; i<layout.count; ++i) {
        uint32_t id=0;
        if (!seh_read(mem.slot(i)+layout.id,&id,4)) {
            return no("DynamicAggro slot unavailable");
        }
        if (id == target) {
            out->slot=i;
            if (!mine || mine->slot != i) { forget(); return left("The target has an entry of its own: left as it is"); }
            if (!mem.read(i,now)) return no("DynamicAggro slot unavailable");
            // A later HOLD must never adopt a raise as its own, even if aggro decays before RELEASE.
            if (!(now.aggro <= mine->ceiling) || now.gains != mine->gains) {
                forget(); return left("The game gained threat: left as it is");
            }
            slot=i; refresh=true; break;
        }
        if (!id && slot == KILN_CREATURE_AGGRO_NO_SLOT) slot=i;
    }
    if (!refresh) {
        forget();
        if (slot == KILN_CREATURE_AGGRO_NO_SLOT) return left("No empty threat slot: existing threats left as they are");
        if (!mem.read(slot,now) || now.id) return no("DynamicAggro slot unavailable");
        std::lock_guard lock(queue_mu);
        if (closing) return no("Server world stopping");
        // As for npc_go_to, check liveness under the retirement lock, once per new claim.
        if (const auto alive=g_api->post(owner,&noop,nullptr); alive != KILN_OK) return alive;
        mine=Held{owner,entity,target,slot,creature_birth,target_birth,now.gains};
        held[{entity,slot}]=*mine;
        out->slot=slot; out->held=1;
    } else if (mine->releasing || mine->ceiling != kHeldAggro) {
        std::lock_guard lock(queue_mu);
        auto it=held.find({entity,slot});
        if (it == held.end() || it->second.orphan) return no("The order ended");
        it->second.releasing=false;
        it->second.ceiling=kHeldAggro;
    }
    const auto at=reinterpret_cast<uintptr_t>(mem.slot(slot));
    Edit edits[3]; size_t count=0;
    if (!refresh) edits[count++]={at+layout.id,4,target,MK_AGGRO};
    if (!refresh || now.state != layout.alarmed) edits[count++]={at+layout.state,1,layout.alarmed,MK_AGGRO};
    if (!refresh || now.aggro < kHeldAggro) edits[count++]={at+layout.aggro,4,float_bits(kHeldAggro),MK_AGGRO};
    bool maybe=false;
    for (size_t i=0; i<count; ++i) {
        const auto r=claim_active(*mine) ? gate_raw(owner,edits[i],"Creature.AggroHold") : Written{};
        maybe=maybe || r.maybe;
        if (!r.applied) {
            if (maybe) mark_request(entity,MK_AGGRO);
            if (!maybe && !refresh) forget();
            else read_back();
            return no("Synchronous aggro hold refused by Gate");
        }
    }
    if (count) mark_request(entity,MK_AGGRO);
    out->changed=count?1:0;
    out->reason=kstr(count ? "" : "Already held"); report("creatures.aggro_hold",true,""); return KILN_OK;
}
} // namespace kcr
