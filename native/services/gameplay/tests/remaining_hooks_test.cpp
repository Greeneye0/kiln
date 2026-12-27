// SPDX-License-Identifier: MIT
// Exercise actual native subscriber/tick API consumers, hooks and zones with fake host tables.
#include "../gameplay.cpp"
#include "../demand_hooks.h"
#include "game_functions/spawn.g.h"
#include <cstdio>
#include <thread>
#include <map>
#include <set>
#include <filesystem>
#include <fstream>
#include <cstdlib>
#include <algorithm>
#include "services/kiln_caps.h"
#include "services/game_functions_link.h"
namespace kg {
unsigned program_resets=0, watch_resets=0;
void program_world_reset() { ++program_resets; }
void teleport_world_reset() { ++watch_resets; }
KilnResult component_change(KilnOwner,KilnEntity,uint32_t,const void*,uint32_t,uint32_t) { return KILN_ERR_UNAVAILABLE; }
KilnResult workshop_recipes(uint32_t,uint32_t*,uint32_t,uint32_t*) { return KILN_ERR_UNAVAILABLE; }
KilnResult recipe(uint32_t,KilnGameplayRecipe*) { return KILN_ERR_UNAVAILABLE; }
KilnResult watch(KilnEntity,bool) { return KILN_ERR_UNAVAILABLE; }
KilnResult inject(const KilnGameplayInject*) { return KILN_ERR_UNAVAILABLE; }
bool program_active() { return false; }
void discard_status(uint64_t* a,uint64_t* b) { *a=*b=0; }
bool discard_on() { return false; }
bool discard_wanted() { return false; }
ByteRange discard_reads(bool) { return ByteRange{0,0}; }
bool discard_held(KilnEntity,bool,const uint8_t*) { return false; }

bool seh_live=false;  // terraform-owner: the hook reads the made-up call's arguments
bool seh_call(WalkFn f,void* c,unsigned long*) { if(!seh_live) return false; f(c); return true; }
bool seh_build_target(uintptr_t) { return true; }
bool seh_subscriber(KilnGameplayFn f,KilnGameplayEvent* e,void* u,uint32_t* v,unsigned long*) { *v=f(e,u); return true; }
bool seh_get_transform(uintptr_t,KilnEntity,const int64_t**) { return false; }
bool seh_get_component(uintptr_t,uint32_t,KilnEntity,void**,uint32_t*) { return false; }
}
namespace gf = kiln::gate::functions;
static unsigned ready=2, installs=0, originals=0, checks=0, failed=0, retry=0;
static std::string control_path;
static bool retry_each=false; static std::map<std::string,unsigned> target_tries;
static uint32_t interest=0; static bool partial=false;
static std::map<std::string,uint32_t> rows; static KilnCapsApi caps{};
static KilnHooksApi ht{}; static KilnGateFunctionsApi gfa{}; static KilnApi api{};
using DestroyFn = decltype(KilnGameFuncSubDesc::destroy_user);
struct SubRec { uint32_t func_id; uint32_t phase; KilnGameFuncFn fn; void* user; DestroyFn destroy; };
struct TapRec { DestroyFn destroy; void* user; };
static std::vector<SubRec> subs;
static std::vector<TapRec> tap_recs;
static std::set<uint32_t> resolved_funcs;
static std::map<std::pair<uint32_t,uint32_t>, uintptr_t> resolved_taps;
static std::set<uint32_t> installed_funcs;
static std::vector<uint32_t> installed_order;
static bool tap_body_checked_refused=false;
#define CHECK(x) do { ++checks; if(!(x)) { ++failed; std::printf("FAIL %d %s\n",__LINE__,#x); } } while(0)
// kiln.gameplay's order pins: before gameFunctions it put them on its own links (demand_hooks.cpp make_order); now the
// catalog carries them and the multiplexer link of every function it subscribes to gets them (game_functions_link.h)
static unsigned pinned=0;
static void check_pins(uint32_t func_id) {
    const kiln::gate::functions_schema::FuncDesc* fd = nullptr;
    for (uint32_t i = 0; i < kiln::gate::functions_schema::kFunctionCount; ++i)
        if (kiln::gate::functions_schema::kFunctions[i].stable_id == func_id) fd = &kiln::gate::functions_schema::kFunctions[i];
    CHECK(fd != nullptr);
    if (!fd) return;
    const auto o = kiln::gate::game_functions::entry_link_order(*fd);
    CHECK(o.priority==0 && o.before=="kiln.set,kiln.shroudforge,kiln.npcai" && o.after=="kiln.creatures,kiln.build,kiln.rules");
    if (o.before.empty()) std::printf("  no kiln.gameplay pins on %s\n", fd->id);
    ++pinned;
}
static uint32_t KILN_CALL event(KilnGameplayEvent*,void*) { return interest; }
// No-world fallback: the unchecked install, refusals other than unchecked threads, everything logged.
static unsigned unchecked_installs=0; static bool sigfail=false, always_unchecked=false; static std::vector<std::string> logged;
static long seen(const char* text) { return std::count_if(logged.begin(),logged.end(),[&](const std::string& s) { return s.find(text)!=std::string::npos; }); }

static uint64_t original_rax=7;  // what the "game's" function returns (terraform-owner: its result buffer, as the game's)
static void dispatch_func(uint32_t func_id, KilnCallFrame& f) {
    KilnGameFuncCall call{};
    call.size = sizeof(call);
    call.func_id = func_id;
    call.frame = &f;
    for (auto& s : subs) {
        if (s.func_id == func_id && s.phase == KILN_GF_PHASE_BEFORE) {
            s.fn(&call, s.user);
            if (call.flags & KILN_GF_CALL_CANCELLED) break;
        }
    }
    if (!(call.flags & KILN_GF_CALL_CANCELLED)) {
        ++originals;
        f.rax = original_rax;
    }
    for (auto& s : subs) {
        if (s.func_id == func_id && s.phase == KILN_GF_PHASE_AFTER) s.fn(&call, s.user);
    }
}

static void cleanup() {
    for (auto& s : subs) if (s.destroy && s.user) s.destroy(s.user);
    for (auto& t : tap_recs) if (t.destroy && t.user) t.destroy(t.user);
    subs.clear();
    tap_recs.clear();
}

int main(int argc,char** argv) {
    const std::string mode=argc>1 ? argv[1] : "craft";
    ht.header={sizeof ht,2};
    ht.typed_install_ready=[]()->uint32_t { return ready; };
    gfa.header={sizeof gfa, KILN_GATE_FUNCTIONS_VERSION};
    gfa.info=[](uint32_t id, KilnGameFuncInfo* out)->KilnResult {
        if (!resolved_funcs.count(id)) return KILN_ERR_NOT_FOUND;
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = 100;
        return KILN_OK;
    };
    gfa.tap_info=[](uint32_t id, uint32_t idx, KilnGameFuncTapInfo* out)->KilnResult {
        auto it = resolved_taps.find({id, idx});
        if (it == resolved_taps.end() || !it->second) return KILN_ERR_NOT_FOUND;
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = it->second;
        return KILN_OK;
    };
    gfa.subscribe=[](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user, KilnHandle* out)->KilnResult {
        check_pins(desc->func_id);
        const bool first = !installed_funcs.count(desc->func_id);
        if (first) {
            const bool checked = (desc->flags & KILN_GF_SUB_CHECKED) != 0;
            if (!checked) {
                ++unchecked_installs;
                installed_funcs.insert(desc->func_id);
                installed_order.push_back(desc->func_id);
            } else {
                ++installs;
                if (sigfail) return KILN_HOOKS_ERR_SIG_MISMATCH;
                if (always_unchecked) return KILN_HOOKS_ERR_UNCHECKED;
                if (retry_each && ++target_tries[std::string(kg::sv(desc->label))] < 3) return KILN_HOOKS_ERR_UNCHECKED;
                if (retry && (!partial || installs > 1)) { --retry; return KILN_HOOKS_ERR_UNCHECKED; }
                installed_funcs.insert(desc->func_id);
                installed_order.push_back(desc->func_id);
            }
        }
        subs.push_back({desc->func_id, desc->phase, fn, user, desc->destroy_user});
        *out = subs.size();
        return KILN_OK;
    };
    gfa.subscribe_tap=[](KilnOwner, const KilnGameFuncTapDesc* desc, KilnGameTapFn, void* user, KilnHandle* out)->KilnResult {
        if (kg::sv(desc->label) == "gameplay/PlacePropBody") {
            // Mirror no-world unchecked fallback for PlacePropBody (the schema tap sets KILN_GF_SUB_CHECKED).
            if (tap_body_checked_refused && ready == 2) {
                tap_body_checked_refused = false;
                ++unchecked_installs;
                tap_recs.push_back({desc->destroy_user, user});
                *out = 1000 + tap_recs.size();
                return KILN_OK;
            }
            ++installs;
            if (sigfail) return KILN_HOOKS_ERR_SIG_MISMATCH;
            if (always_unchecked) { tap_body_checked_refused = (ready == 2); return KILN_HOOKS_ERR_UNCHECKED; }
            if (retry_each && ++target_tries[std::string(kg::sv(desc->label))] < 3) {
                tap_body_checked_refused = (ready == 2);
                return KILN_HOOKS_ERR_UNCHECKED;
            }
            if (retry && (!partial || installs > 1)) { --retry; return KILN_HOOKS_ERR_UNCHECKED; }
        }
        tap_recs.push_back({desc->destroy_user, user});
        *out = 1000 + tap_recs.size();
        return KILN_OK;
    };
    caps.report=[](KilnOwner,KilnStr name,uint32_t state,uint32_t,KilnStr)->KilnResult { rows[std::string(kg::sv(name))]=state; return KILN_OK; };
    api.size=sizeof api;
    api.service=[](KilnStr name,uint32_t)->const void* {
        if (kg::sv(name)=="kiln.hooks") return static_cast<const void*>(&ht);
        if (kg::sv(name)==KILN_GATE_FUNCTIONS_SERVICE) return static_cast<const void*>(&gfa);
        if (kg::sv(name)=="kiln.caps") return &caps;
        return nullptr;
    };
    api.session=[](KilnSessionInfo* s)->KilnResult { s->worlds[0]=ready==2 ? 0 : 1; return KILN_OK; };
    api.server_world=[]()->uintptr_t { return 0; }; api.on_tick_thread=[]()->bool { return true; };
    api.log=[](KilnOwner,int,KilnStr t){ logged.emplace_back(t.ptr,t.len); }; api.feature=[](KilnStr)->bool { return true; };
    api.symbol=[](KilnStr,uintptr_t* p)->KilnResult { *p=100; return KILN_OK; };
    api.constant=[](KilnStr name,int64_t* p)->KilnResult {
        auto s=kg::sv(name); *p=s=="spawn/storage.entity_map_cap" ? 0x110 : s=="spawn/storage.entity_records" ? 0x140 :
             s=="spawn/storage.entity_map" ? 0x100 : 0x10; return KILN_OK;
    };
    kg::g_api=&api; kg::g_owner=1; kg::L.world_storage=8;
    gf::bind(&gfa);
    kg::F.craft=kg::F.terraform=kg::F.spawn=true;
    resolved_funcs.insert(gf::gameplay::craftRecipe::kStableId);
    resolved_funcs.insert(gf::gameplay::terraformImpact::kStableId);
    resolved_funcs.insert(gf::gameplay::queueSpawn::kStableId);
    resolved_funcs.insert(gf::spawn::createEntity::kStableId);
    resolved_funcs.insert(gf::spawn::destroyEntity::kStableId);
    if(mode.starts_with("r4-")) {
        kg::F.build=true;
        namespace pp = gf::gameplay::placeProp;
        resolved_funcs.insert(gf::gameplay::placeBlueprint::kStableId);
        resolved_funcs.insert(pp::kStableId);
        resolved_funcs.insert(gf::gameplay::dismantleBlock::kStableId);
        resolved_funcs.insert(gf::gameplay::dismantleBlock2::kStableId);
        resolved_funcs.insert(gf::gameplay::pickUpProp::kStableId);
        resolved_taps[{pp::kStableId, pp::tap_body::kTapIndex}] = 101;
        resolved_taps[{pp::kStableId, pp::tap_done::kTapIndex}] = 103;
        resolved_taps[{pp::kStableId, pp::tap_doneFalse::kTapIndex}] = 104;
        kg::fn.place_prop_false = 102;
    }
    if(mode.find("inject")!=std::string::npos || mode=="r4-build-unmarked") {
        control_path=(std::filesystem::path(std::getenv("KILN_OUT"))/"gameplay-inject-fixture").string();
        std::filesystem::create_directories(control_path);
        std::filesystem::remove(std::filesystem::path(control_path)/"gameplay.lab");
        if(mode!="r4-build-unmarked") std::ofstream(std::filesystem::path(control_path)/"gameplay.lab").close();
        std::ofstream(std::filesystem::path(control_path)/"gameplay.unchecked") << "build " << (mode=="r4-build-inject-0" ? 0 : 2);
        api.path=[](int32_t,char* b,size_t cap,size_t* n)->KilnResult { *n=control_path.size(); if(cap<*n) return KILN_ERR_BUFFER_TOO_SMALL;
            std::memcpy(b,control_path.data(),*n); return KILN_OK; };
    }
    kg::hooks_install(); kg::entities_install(); CHECK(installs==0);
    CHECK(rows["gameplay.craft_hooks"]==KILN_CAP_PENDING); CHECK(rows["gameplay.terraform_hooks"]==KILN_CAP_PENDING);
    CHECK(rows["gameplay.spawn_hooks"]==KILN_CAP_PENDING); CHECK(rows["gameplay.entities_hooks"]==KILN_CAP_PENDING);
    CHECK(rows["gameplay.spawn_replace"]==KILN_CAP_AVAILABLE); CHECK(rows["gameplay.entity_events"]==KILN_CAP_AVAILABLE);
    if(mode=="owner-retire") {  // bugs-1206: a revoked owner's subscriber no longer runs; its later subscribe is refused
        static int runs=0; KilnHandle h=0,kept=0;
        const KilnGameplayFn counted=[](KilnGameplayEvent*,void*)->uint32_t { ++runs; return 0; };
        CHECK(kg::t_subscribe(77,1,counted,nullptr,&h)==KILN_OK); CHECK(kg::t_subscribe(78,1,counted,nullptr,&kept)==KILN_OK);
        kg::tick_subscribers(); CHECK(runs==2);
        kg::subs_owner_retiring(77,nullptr);
        kg::tick_subscribers(); CHECK(runs==3);
        CHECK(kg::t_subscribe(77,1,counted,nullptr,&h)==KILN_ERR_REVOKED); CHECK(kg::t_unsubscribe(kept)==KILN_OK);
        cleanup(); std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
    }
    if(mode=="owner-retire-off-thread") {
        static int runs=0,mine=0,tag=0; static KilnTaskFn posted=nullptr; static void* posted_user=nullptr; KilnHandle h=0,kept=0;
        const KilnGameplayFn counted=[](KilnGameplayEvent*,void* u)->uint32_t { ++runs; if(u) ++mine; return 0; };
        CHECK(kg::t_subscribe(77,1,counted,&tag,&h)==KILN_OK); CHECK(kg::t_subscribe(78,1,counted,nullptr,&kept)==KILN_OK);
        kg::tick_subscribers(); CHECK(runs==2 && mine==1);
        api.post=[](KilnOwner self,KilnTaskFn fn,void* user)->KilnResult { CHECK(self==kg::g_owner); posted=fn; posted_user=user; return KILN_OK; };
        api.on_tick_thread=[]()->bool { return false; };
        std::thread revoker([] { kg::subs_owner_retiring(77,nullptr); }); revoker.join();
        api.on_tick_thread=[]()->bool { return true; };
        CHECK(posted!=nullptr);
        kg::tick_subscribers(); CHECK(runs==3 && mine==1);
        KilnGameplayEvent ev{}; ev.size=sizeof ev; ev.kind=KILN_GAMEPLAY_TICK;
        kg::dispatch(&ev); CHECK(runs==4 && mine==1);
        std::printf("after the observer returned on another thread, before the task: owner 77 ran %d more time(s) (expected 0)\n",mine-1);
        if(posted) posted(posted_user);
        kg::tick_subscribers(); CHECK(runs==5 && mine==1);
        CHECK(kg::t_subscribe(77,1,counted,&tag,&h)==KILN_ERR_REVOKED); CHECK(kg::t_unsubscribe(kept)==KILN_OK);
        cleanup(); std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
    }
    if(mode=="terraform-owner") {
        // 0.2.0-dev.32.37: the terraforming hook checks every call, whoever it acts for, over its whole sphere.
        // A made-up call as the game passes it: args -> {handles, 9}; ctx = NativeCtx {layout, n, data, size, .., iter at
        // +0x30}; the iterator's ImpactHierarchy at +0x20 {parent, root, weapon, permissionCheckId}.
        kg::seh_live=true;
        kg::L.arg_offset=0xe; kg::L.arg_base=0x10; kg::L.arg_stride=24;
        kg::L.terra_ctx_iter=0x30; kg::L.terra_iter_hier=0x20; kg::L.terra_hier_root=4; kg::L.terra_hier_perm=0xc;
        kg::F.terraform_owner=true;
        static uint32_t impact_entity=0;
        kg::hooks_set_impact_entity_for_test([](uintptr_t a)->uint32_t { return a ? impact_entity : 0u; });
        CHECK(kg::t_request_hooks(77,4)==KILN_OK); CHECK(kg::hooks_installed(4));
        KilnGameplayZone zone{}; zone.size=sizeof zone; zone.shape=KILN_GAMEPLAY_ZONE_SPHERE; zone.radius=10;
        zone.deny=KILN_GAMEPLAY_DENY_TERRAFORM; uint64_t empty=0; zone.allowed_steam_ids=&empty; uint32_t zid=0;
        CHECK(kg::zone_add(77,&zone,&zid)==KILN_OK);
        struct Var { uint8_t pad[0xe]; uint16_t offset; uint8_t pad2[8]; };
        static_assert(sizeof(Var)==24);
        struct Iter { void* accessor; uint8_t pad[0x18]; uint32_t* hier; };
        struct Ctx { const Var* layout; uint64_t n; uint8_t* data; uint64_t size; uint64_t r20, r28; Iter* iter; };
        struct Slice { const uint32_t* data; uint64_t count; };
        struct Call {
            Var vars[9]{}; uint8_t data[128]{}; uint32_t handles[9]{}; uint32_t hier[4]{}; Iter iter{}; Ctx ctx{}; Slice slice{};
            uint8_t out[16]{};
            // root: 0 = unconnected; hier: false = the impact has no ImpactHierarchy
            // type: keen::TerraformingType (the test's names: Remove 0, Add 1, Flatten 2, FlattenHorizontal 3); r6 / r7:
            // rangeAdd / rangeFlatten, 0 = unbound
            Call(uint32_t root, bool has_hier, uint32_t hroot, uint32_t hperm, double x, float range, uint8_t type=0,
                 float r6=0, float r7=0) {
                const uint16_t off[9]={0,8,40,44,0,64,68,72,0};
                for(int i=0;i<9;++i) vars[i].offset=off[i];
                handles[0]=root ? 0x10000u : 0; handles[1]=0x10001u; handles[2]=0x10002u; handles[3]=0x10003u; handles[5]=0x10005u;
                handles[6]=r6>0 ? 0x10006u : 0; handles[7]=r7>0 ? 0x10007u : 0;
                data[40]=type; std::memcpy(&data[68],&r6,4); std::memcpy(&data[72],&r7,4);
                std::memcpy(&data[0],&root,4);
                const int64_t pos[3]={static_cast<int64_t>(x*4294967296.0),0,0}; std::memcpy(&data[8],pos,sizeof pos);
                std::memcpy(&data[64],&range,4);
                hier[1]=hroot; hier[3]=hperm;
                static int accessor_target=0;
                iter.accessor=&accessor_target; iter.hier=has_hier ? hier : nullptr;
                ctx.layout=vars; ctx.n=9; ctx.data=data; ctx.size=sizeof data; ctx.iter=&iter;
                slice.data=handles; slice.count=9;
            }
            // true: the game's function ran (not refused)
            bool run() {
                const unsigned before=originals;
                KilnCallFrame f{}; f.gpr[0]=reinterpret_cast<uint64_t>(out); f.gpr[1]=reinterpret_cast<uint64_t>(&slice);
                f.gpr[2]=reinterpret_cast<uint64_t>(&ctx);
                original_rax=reinterpret_cast<uint64_t>(out);
                dispatch_func(gf::gameplay::terraformImpact::kStableId,f);
                original_rax=7;
                return originals==before+1;
            }
        };
        // an unowned explosion (no root argument, no player in its hierarchy) inside the zone: refused, as a missing argument
        { Call c(0,true,0,0,0,2.5f); CHECK(!c.run()); CHECK(c.out[0]==0x18); }
        // its impact has no ImpactHierarchy at all (an enemy's, a barrel's): refused too
        { Call c(0,false,0,0,0,2.5f); CHECK(!c.run()); }
        // a player's explosion: the crater child keeps the thrower as permissionCheckId (root broken): refused for them
        { Call c(0,true,0,5,0,2.5f); CHECK(!c.run()); }
        // rootImpactId wins when it is a player
        { Call c(0,true,5,0,0,2.5f); CHECK(!c.run()); }
        // the whole sphere: centre 12 m out, radius 2.5 reaches 9.5 m (inside the 10 m zone): refused; 1.5 does not reach
        { Call c(0,true,0,0,12,2.5f); CHECK(!c.run()); }
        { Call c(0,true,0,0,12,1.5f); CHECK(c.run()); }
        // a player's tool (root argument): also checked over its sphere now (12 m out, radius 2.5)
        { Call c(5,false,0,0,12,2.5f); CHECK(!c.run()); }
        { Call c(5,false,0,0,12,1.5f); CHECK(c.run()); }
        // a creature's own tool program (root argument, not a player): passes, as before
        { Call c(5000,false,0,0,0,2.5f); CHECK(c.run()); }
        // far from the zone: runs
        { Call c(0,true,0,0,30,2.5f); CHECK(c.run()); }
        // terraform_exempt: a mod's own impact that asked to ignore Kiln's zones runs; another entity's call does not
        CHECK(kg::kTable.header.size>=offsetof(KilnGameplayApi,terraform_exempt)+sizeof(void*) && kg::kTable.terraform_exempt);
        CHECK(kg::kTable.terraform_exempt(77,4242,100)==KILN_OK);
        impact_entity=4242; { Call c(0,true,0,0,0,2.5f); CHECK(c.run()); }
        impact_entity=4243; { Call c(0,true,0,0,0,2.5f); CHECK(!c.run()); }
        CHECK(kg::kTable.terraform_exempt(77,4242,0)==KILN_OK);
        impact_entity=4242; { Call c(0,true,0,0,0,2.5f); CHECK(!c.run()); }
        CHECK(kg::kTable.terraform_exempt(77,0,10)==KILN_ERR_INVALID_ARGUMENT);
        CHECK(kg::kTable.terraform_exempt(77,4242,1)==KILN_OK); CHECK(kg::hooks_terraform_exempt_clear(77)==1u);
        // the world goes: its exemptions go with it (entity ids are reused in the next one)
        CHECK(kg::kTable.terraform_exempt(77,4242,100)==KILN_OK);
        kg::hooks_terraform_exempt_reset();
        impact_entity=4242; { Call c(0,true,0,0,0,2.5f); CHECK(!c.run()); }
        // the range a call's kind works with: a Remove is judged by `range` only, not by a rangeAdd / rangeFlatten its
        // program also binds (a pickaxe's dig next to a zone); Add by rangeAdd, Flatten and FlattenHorizontal by rangeFlatten
        kg::L.terra_kind_add=1; kg::L.terra_kind_flatten=2; kg::L.terra_kind_flatten_h=3;
        { Call c(5,false,0,0,12,1.5f,0,5.f,5.f); CHECK(c.run()); }        // Remove: 1.5 m from 12 m stays out of the 10 m zone
        { Call c(5,false,0,0,12,1.5f,1,5.f,0); CHECK(!c.run()); }         // Add: rangeAdd 5 reaches in
        { Call c(5,false,0,0,12,1.5f,1,0,5.f); CHECK(c.run()); }          // Add does not work with rangeFlatten
        { Call c(5,false,0,0,12,1.5f,2,0,5.f); CHECK(!c.run()); }         // Flatten: rangeFlatten 5 reaches in
        { Call c(5,false,0,0,12,1.5f,3,0,5.f); CHECK(!c.run()); }         // FlattenHorizontal too
        { Call c(5,false,0,0,12,1.5f,2,5.f,0); CHECK(c.run()); }          // Flatten does not work with rangeAdd
        { Call c(0,true,0,0,12,1.5f,0xFF,5.f,5.f); CHECK(c.run()); }      // no kind bound (the template's Remove)
        // the kinds' names unresolved: the largest bound range, the safe side
        kg::L.terra_kind_add=kg::L.terra_kind_flatten=kg::L.terra_kind_flatten_h=-1;
        { Call c(5,false,0,0,12,1.5f,0,5.f,0); CHECK(!c.run()); }
        // a player's own tool inside a zone that allows them (their base) runs over its whole sphere; another's does not
        static KilnPlayersApi players{};
        players.header={sizeof players,1};
        players.list=[](uint32_t,KilnPlayer* out,uint32_t cap,uint32_t* n)->KilnResult {
            *n=1; if(cap<1) return KILN_ERR_BUFFER_TOO_SMALL;
            out[0]=KilnPlayer{}; out[0].size=sizeof(KilnPlayer); out[0].entity=5; out[0].steam_id=111; return KILN_OK;
        };
        kg::zones_set_players_service(&players);
        KilnGameplayZone own=zone; own.center={100,0,0}; uint64_t steam=111; own.allowed_steam_ids=&steam; own.allowed_count=1;
        uint32_t own_id=0; CHECK(kg::zone_add(77,&own,&own_id)==KILN_OK); kg::zones_refresh();
        { Call c(5,false,0,0,100,2.5f); CHECK(c.run()); }                 // their pickaxe in their own base
        { Call c(5,false,0,0,108,1.5f); CHECK(c.run()); }                 // near its edge, the sphere still inside
        { Call c(0,true,0,5,100,2.5f); CHECK(c.run()); }                  // their own thrown TNT's crater in it
        { Call c(6,false,0,0,100,2.5f); CHECK(!c.run()); }                // another player's pickaxe
        { Call c(0,true,0,0,100,2.5f); CHECK(!c.run()); }                 // an unowned blast
        // BuildEvents: a refusal is reported for the player it refused (a tool's, or the thrower of a crater); a call that
        // ran only for a player's own tool, as before (no zone, no change: a bomb's crater is no BuildEvent); unowned: none
        static std::vector<std::pair<KilnEntity,uint32_t>> builds;
        const KilnGameplayFn record=[](KilnGameplayEvent* e,void*)->uint32_t {
            if(e->kind==KILN_GAMEPLAY_BUILD) builds.emplace_back(e->actor,e->zone); return 0; };
        // (a BuildEvent subscriber, put in directly: this harness installs no building hooks, which t_subscribe asks for)
        kg::hooks_post();  // the records of the calls above go first
        kg::g_subs.push_back({999,77,1u<<KILN_GAMEPLAY_BUILD,record,nullptr,true}); kg::recompute_mask();
        builds.clear();
        { Call c(0,true,0,6,0,2.5f); CHECK(!c.run()); } kg::hooks_post();
        CHECK(builds.size()==1 && builds[0]==std::make_pair(KilnEntity{6},zid));
        builds.clear();
        { Call c(0,true,0,0,0,2.5f); CHECK(!c.run()); } kg::hooks_post();
        CHECK(builds.empty());
        { Call c(0,true,0,6,30,2.5f); CHECK(c.run()); } kg::hooks_post();
        CHECK(builds.empty());
        { Call c(6,false,0,0,30,2.5f); CHECK(c.run()); } kg::hooks_post();
        CHECK(builds.size()==1 && builds[0].first==6 && builds[0].second==0);
        kg::g_subs.pop_back(); kg::recompute_mask();
        // 1.0: the box of a terraforming call holds its whole sphere (30 m out, radius 2.5: and a metre more)
        static KilnGameplayEvent last{};
        const KilnGameplayFn keep=[](KilnGameplayEvent* e,void*)->uint32_t { if(e->kind==KILN_GAMEPLAY_BUILD) last=*e; return 0; };
        kg::g_subs.push_back({999,77,1u<<KILN_GAMEPLAY_BUILD,keep,nullptr,true}); kg::recompute_mask();
        { Call c(6,false,0,0,30,2.5f); CHECK(c.run()); } kg::hooks_post();
        CHECK(last.size==sizeof(KilnGameplayEvent) && last.box_kind==KILN_GAMEPLAY_BOX_CONTAINS);
        CHECK(last.box_min.x==26.5 && last.box_max.x==33.5 && last.box_min.y==-3.5 && last.box_max.z==3.5);
        // a call whose program binds no range: no box
        last={}; { Call c(6,false,0,0,30,0.f); CHECK(c.run()); } kg::hooks_post();
        CHECK(last.box_kind==KILN_GAMEPLAY_BOX_NONE);
        kg::g_subs.pop_back(); kg::recompute_mask();
        // zone_denies / zone_denies_sphere with KILN_GAMEPLAY_UNOWNED: no zone allows it; 0 (no player) stays allowed
        uint32_t z=0;
        CHECK(kg::kTable.zone_denies(KILN_GAMEPLAY_UNOWNED,{0,0,0},KILN_GAMEPLAY_DENY_TERRAFORM,&z) && z==zid);
        CHECK(!kg::kTable.zone_denies(0,{0,0,0},KILN_GAMEPLAY_DENY_TERRAFORM,&z));
        CHECK(kg::kTable.zone_denies_sphere(KILN_GAMEPLAY_UNOWNED,{12,0,0},2.5,KILN_GAMEPLAY_DENY_TERRAFORM,&z) && z==zid);
        CHECK(!kg::kTable.zone_denies_sphere(KILN_GAMEPLAY_UNOWNED,{12,0,0},1.5,KILN_GAMEPLAY_DENY_TERRAFORM,&z));
        CHECK(!kg::kTable.zone_denies_sphere(4242,{0,0,0},2.5,KILN_GAMEPLAY_DENY_TERRAFORM,&z));
        // without gameplay.terraform_owner (an older build) an unowned call passes, as before 0.2.0-dev.32.37
        // the impact's entity cannot be told (CurrentEntityId unresolved): an exemption could never match
        kg::hooks_set_impact_entity_for_test(nullptr);
        CHECK(kg::kTable.terraform_exempt(77,4242,10)==KILN_ERR_UNAVAILABLE);
        kg::F.terraform_owner=false;
        CHECK(kg::kTable.terraform_exempt(77,4242,10)==KILN_ERR_UNAVAILABLE);
        { Call c(0,true,0,0,0,2.5f); CHECK(c.run()); }
        { Call c(5,false,0,0,0,2.5f); CHECK(!c.run()); }  // a tool's call is still checked
        kg::zones_retire(); cleanup();
        std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
    }
    if(mode.starts_with("r4-")) {
        if(mode=="r4-legacy-retry" || mode=="r4-legacy-retry-noworld") {
            retry_each=true; ready=mode=="r4-legacy-retry" ? 1 : 2;
            if(ready==1) { KilnWorldEvent e{}; e.event=KILN_WORLD_STARTED; e.kind=KILN_WORLD_SERVER; kg::on_build_world(&e,nullptr); }
            else { KilnGameplayStatus s{}; s.size=sizeof s; CHECK(kg::t_status(&s)==KILN_OK); }
            if(ready==2) {
                CHECK(installs==10); CHECK(unchecked_installs==10); CHECK(kg::build_installed());
                CHECK(seen("installed unchecked: no world running")==10); CHECK(seen("no demand-aware host: all gameplay hooks installed as before")==1);
            } else {
            CHECK(installs==5);
            kg::hooks_poll(); CHECK(installs==5);
            ready=1; for(int n=0;n<30;++n) kg::hooks_poll(); CHECK(installs==30); CHECK(kg::build_installed()); CHECK(unchecked_installs==0);
            }
        } else if(mode=="r4-legacy-status" || mode=="r4-aware-status") {
            const bool aware=mode=="r4-aware-status";
            if(aware) CHECK(kg::t_request_hooks(99,0)==KILN_OK);
            ready=2; KilnGameplayStatus s{}; s.size=sizeof s; CHECK(kg::t_status(&s)==KILN_OK);
            CHECK(installs==(aware ? 0u : 10u)); CHECK(static_cast<bool>(s.build_hooks)==!aware);
        } else if(mode.find("inject")!=std::string::npos) {
            ready=0; CHECK(kg::t_request_build(77)==KILN_OK); ready=1;
            for(int n=0;n<4;++n) kg::hooks_poll();
            const auto count=mode=="r4-build-inject-0" ? 0u : 2u;
            CHECK(installs==count); CHECK(!kg::build_installed()); CHECK(kg::build_state()==2);
            CHECK(kg::build_mask()==((1u<<count)-1)); CHECK(kg::build_reason().find("three attempts")!=std::string::npos);
            CHECK(kg::build_reason().find("next no-world moment")!=std::string::npos);
            CHECK(seen("kiln.gameplay: LAB build target")==3); CHECK(seen("build hooks wait for the next no-world moment")==1);
            if(count) { KilnCallFrame f{}; dispatch_func(installed_order[0], f); CHECK(originals==1); }
            kg::hooks_poll(); CHECK(installs==count); CHECK(unchecked_installs==0);
            ready=2; kg::hooks_poll_no_world();
            CHECK(seen("kiln.gameplay: LAB build target")==4); CHECK(unchecked_installs==1); CHECK(installs==4);
            CHECK(kg::build_installed()); CHECK(kg::build_state()==1); CHECK(kg::build_mask()==31);
            CHECK(seen("installed unchecked: no world running (the checked install refused by gameplay.unchecked)")==1);
            CHECK(seen("build hooks installed with no world running, after waiting since the refusal during play")==1);
            std::filesystem::remove_all(control_path);
        } else if(mode=="r4-build-inject-noworld") {
            ready=2; CHECK(kg::t_request_build(77)==KILN_OK);
            CHECK(seen("kiln.gameplay: LAB build target 2 unchecked attempt 1 (nothing written)")==1);
            CHECK(unchecked_installs==1); CHECK(installs==4); CHECK(kg::build_installed()); CHECK(kg::build_mask()==31);
            CHECK(seen("build hooks: gameplay/DismantleBlock installed unchecked: no world running")==1);
            std::filesystem::remove_all(control_path);
        } else if(mode=="r4-fallback-noworld") {
            always_unchecked=true; ready=2;
            CHECK(kg::t_request_build(77)==KILN_OK);
            CHECK(installs==5); CHECK(unchecked_installs==5); CHECK(kg::build_installed()); CHECK(kg::build_state()==1);
            CHECK(rows["gameplay.build_hooks"]==KILN_CAP_AVAILABLE);
            CHECK(seen("kiln.gameplay: build hooks: gameplay/PlaceBlueprint installed unchecked: no world running")==1);
            CHECK(seen("installed unchecked: no world running (the checked install found threads it could not check")==5);
        } else if(mode=="r4-fallback-play") {
            static KilnUiTickApi ui{}; static KilnUiFrameTickFn menu=nullptr; static unsigned ui_subs=0, unsubs=0; static bool in_menu=false;
            ui.header={sizeof ui,1}; ui.subscribe=[](KilnOwner,KilnUiFrameTickFn fn,void*,KilnHandle* h)->KilnResult { menu=fn; *h=++ui_subs; return KILN_OK; };
            ui.unsubscribe=[](KilnHandle)->KilnResult { ++unsubs; return KILN_OK; }; ui.in_menu=[]()->bool { return in_menu; };
            kg::g_compat_ui=&ui;
            always_unchecked=true; ready=0; CHECK(kg::t_request_build(77)==KILN_OK); ready=1;
            for(int n=0;n<3;++n) kg::hooks_poll();
            CHECK(installs==3); CHECK(unchecked_installs==0); CHECK(!kg::build_installed()); CHECK(kg::build_state()==2);
            CHECK(kg::build_reason().find("waiting for the next no-world moment (the next menu)")!=std::string::npos);
            CHECK(rows["gameplay.build_hooks"]==KILN_CAP_PENDING);
            CHECK(seen("kiln.gameplay: build hooks wait for the next no-world moment (the next menu)")==1); CHECK(ui_subs==1);
            for(int n=0;n<5;++n) kg::hooks_poll(); CHECK(installs==3);
            CHECK(kg::t_request_build(88)==KILN_OK); CHECK(installs==3);
            KilnGameplayZone zone{}; zone.size=sizeof zone; zone.shape=KILN_GAMEPLAY_ZONE_SPHERE; zone.radius=10; uint64_t none=0;
            zone.allowed_steam_ids=&none; zone.deny=KILN_GAMEPLAY_DENY_BUILD; uint32_t id=0;
            CHECK(kg::zone_add(77,&zone,&id)==KILN_ERR_UNAVAILABLE); CHECK(id==0);
            menu(1,nullptr); CHECK(installs==3);
            ready=2; in_menu=true; menu(2,nullptr);
            CHECK(installs==8); CHECK(unchecked_installs==5); CHECK(kg::build_installed()); CHECK(kg::build_state()==1);
            CHECK(unsubs==1); CHECK(rows["gameplay.build_hooks"]==KILN_CAP_AVAILABLE);
            CHECK(seen("build hooks installed with no world running, after waiting since the refusal during play")==1);
            CHECK(kg::zone_add(77,&zone,&id)==KILN_OK);
        } else if(mode=="r4-fallback-server") {
            always_unchecked=true; ready=0; CHECK(kg::t_request_hooks(77,KILN_GAMEPLAY_HOOK_CRAFT)==KILN_OK); ready=1;
            for(int n=0;n<6;++n) kg::hooks_poll();
            KilnGameplayStatus st{}; kg::hooks_status(&st);
            CHECK(st.hook_groups[0].state==2); CHECK(std::string(st.hook_groups[0].reason).find("(the next server start)")!=std::string::npos);
            CHECK(installs==3); CHECK(unchecked_installs==0);
            CHECK(kg::t_request_hooks(99,KILN_GAMEPLAY_HOOK_CRAFT)==KILN_OK);
        } else if(mode=="r4-fallback-other") {
            sigfail=true; ready=2;
            CHECK(kg::t_request_build(77)==KILN_ERR_UNAVAILABLE);
            CHECK(installs==1); CHECK(unchecked_installs==0); CHECK(kg::build_state()==3); CHECK(!kg::build_installed());
            ready=0; CHECK(kg::t_request_hooks(77,KILN_GAMEPLAY_HOOK_CRAFT)==KILN_OK); ready=1;
            for(int n=0;n<4;++n) kg::hooks_poll();
            KilnGameplayStatus st{}; kg::hooks_status(&st); CHECK(st.hook_groups[0].state==3);
            CHECK(installs==2); CHECK(unchecked_installs==0);
            ready=2; kg::hooks_poll_no_world(); CHECK(installs==2); CHECK(unchecked_installs==0);
            CHECK(seen("installed unchecked")==0);
        } else if(mode=="r4-all-retry") {
            retry_each=true; ready=0; CHECK(kg::t_request_hooks(77,31)==KILN_OK); ready=1;
            for(int n=1;n<=18;++n) { kg::hooks_poll(); CHECK(kg::build_installed()==(n==18)); }
            CHECK(installs==30); CHECK(kg::build_installed());
        } else if(mode=="r4-all-pace") {
            ready=0; CHECK(kg::t_request_hooks(77,31)==KILN_OK); CHECK(installs==0); ready=1;
            for(unsigned n=1;n<=5;++n) { kg::hooks_poll(); CHECK(installs==n*2); CHECK(kg::build_installed()==(n==5)); }
        } else if(mode=="r4-late-timing") {
            static std::vector<std::string> lines;
            api.log=[](KilnOwner,int level,KilnStr t) { if(level==KILN_LOG_INFO) lines.emplace_back(t.ptr,t.len); };
            auto seen=[&](const char* text) { return std::count_if(lines.begin(),lines.end(),[&](const std::string& s) { return s.find(text)!=std::string::npos; }); };
            ready=2; CHECK(kg::t_request_hooks(77,KILN_GAMEPLAY_HOOK_CRAFT)==KILN_OK); CHECK(installs==1);
            CHECK(seen("during play")==0);
            ready=0; CHECK(kg::t_request_hooks(77,KILN_GAMEPLAY_HOOK_BUILD)==KILN_OK); CHECK(installs==1); ready=1;
            kg::hooks_poll();
            CHECK(seen("kiln.gameplay: gameplay/PlaceBlueprint went in during play: the installer call took ")==1);
            CHECK(seen(" ms on the world's thread (write 1 in this Pre)")==1);
            for(int n=0;n<6;++n) kg::hooks_poll();
            CHECK(kg::build_installed()); CHECK(seen("went in during play")==5);
            CHECK(seen("kiln.gameplay: gameplay/PickUpProp went in during play")==1);
        } else if(mode=="r4-build-subscribe") {
            KilnWorldEvent stop{}; stop.event=KILN_WORLD_STOPPING; stop.kind=KILN_WORLD_CLIENT;
            kg::on_build_world(&stop,nullptr);
            CHECK(!kg::program_resets && !kg::watch_resets);
            stop.kind=KILN_WORLD_SERVER;
            kg::on_build_world(&stop,nullptr);
            CHECK(kg::program_resets==1 && kg::watch_resets==1);
            ready=0; KilnHandle h=0; CHECK(kg::t_subscribe(77,1u<<KILN_GAMEPLAY_BUILD,&event,nullptr,&h)==KILN_OK);
            CHECK(installs==0); ready=1; for(int n=0;n<3;++n) kg::hooks_poll(); CHECK(installs==6); CHECK(kg::build_installed());
            CHECK(kg::t_unsubscribe(h)==KILN_OK); CHECK(kg::build_installed());
        } else {
        const bool compatibility=mode=="r4-old-host" || mode=="r4-native-only" || mode=="r4-client-menu";
        if(compatibility || mode=="r4-aware-host" || mode=="r4-client-menu") {
            if(!compatibility) CHECK(kg::t_request_hooks(99,0)==KILN_OK);
            ready=mode=="r4-client-menu" ? 2 : 1;
            KilnWorldEvent ev{}; ev.event=KILN_WORLD_STARTED; ev.kind=KILN_WORLD_SERVER;
            if(mode=="r4-client-menu") {
                KilnUiTickApi ui{}; ui.unsubscribe=[](KilnHandle)->KilnResult { return KILN_OK; };
                kg::g_compat_ui=&ui; kg::g_compat_menu=123; kg::on_compat_menu(1,nullptr); CHECK(kg::g_compat_menu==0);
            } else kg::on_build_world(&ev,nullptr);
            CHECK(installs==(compatibility ? 10u : 0u));
            ready=1;
            for(int i=0;i<5;++i) kg::hooks_poll();
            CHECK(installs==(compatibility ? 10u : 0u));
            if(compatibility) CHECK(kg::build_installed());
            else { CHECK(kg::t_request_hooks(77,1)==KILN_OK); CHECK(!kg::build_installed());
                for(int i=0;i<3;++i) kg::hooks_poll(); CHECK(kg::build_installed()); CHECK(installs==5); }
        } else {
            const bool immediate=mode=="r4-build-immediate";
            ready=immediate ? 2 : 0;
            CHECK(kg::t_request_build(77)==KILN_OK);
            CHECK(installs==(immediate ? 5u : 0u));
            if(!immediate) { CHECK(kg::build_state()==2); CHECK(kg::build_reason().find("safe Pre")!=std::string::npos);
                ready=1; kg::hooks_poll(); CHECK(installs==2); CHECK(!kg::build_installed());
                kg::hooks_poll(); CHECK(installs==4); CHECK(!kg::build_installed()); kg::hooks_poll(); }
            CHECK(kg::build_installed()); CHECK(installs==5); CHECK(kg::build_mask()==31);
        }
        }
        if(mode=="r4-build-unmarked") std::filesystem::remove_all(control_path);
        kg::zones_retire();
        cleanup();
        std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
    }
    if(mode=="idle") {
        uint8_t from[16]={1},to[16]={2}; CHECK(kg::hooks_spawn_replace(77,from,to,0)==KILN_OK);
        CHECK(kg::hooks_spawn_replace_clear(77)==0); CHECK(kg::entity_filter(0)==KILN_OK); kg::hooks_poll(); CHECK(installs==0);
        cleanup(); std::printf("remaining idle: %u checks, %u failures\n",checks,failed); return failed ? 1 : 0;
    }
    unsigned group=mode.find("terraform")!=std::string::npos ? 4 : mode.find("spawn")!=std::string::npos ? 8 : mode.find("entities")!=std::string::npos ? 16 : 2;
    const bool sig=mode.find("sigrefuse")!=std::string::npos;
    const bool late=mode.find("late")!=std::string::npos, denied=!sig && mode.find("refuse")!=std::string::npos;
    if(late || denied || sig) ready=0;
    if(denied) retry=3;
    sigfail=sig;
    partial=mode.find("partial")!=std::string::npos;
    if(mode.find("threads")!=std::string::npos) {
        std::thread a([&] { kg::t_request_hooks(77,group); }), b([&] { kg::t_request_hooks(88,group); }); a.join(); b.join();
    } else if(mode.find("update")!=std::string::npos) {
        KilnGameplayZone zone{}; zone.size=sizeof zone; zone.shape=KILN_GAMEPLAY_ZONE_SPHERE; zone.radius=10;
        uint64_t empty=0; zone.allowed_steam_ids=&empty; zone.deny=KILN_GAMEPLAY_DENY_INTERACT; uint32_t id=0;
        CHECK(kg::zone_add(77,&zone,&id)==KILN_OK);
        zone.deny=group==4 ? KILN_GAMEPLAY_DENY_TERRAFORM : KILN_GAMEPLAY_DENY_SPAWN;
        CHECK(kg::zone_update(id,&zone)==(late ? KILN_ERR_UNAVAILABLE : KILN_OK));
        CHECK(kg::zones_any(zone.deny)==!late);
    } else if(mode.find("zone")!=std::string::npos) {
        KilnGameplayZone zone{}; zone.size=sizeof zone; zone.shape=KILN_GAMEPLAY_ZONE_SPHERE; zone.radius=10;
        zone.deny=group==4 ? KILN_GAMEPLAY_DENY_TERRAFORM : KILN_GAMEPLAY_DENY_SPAWN;
        uint64_t empty=0; zone.allowed_steam_ids=&empty; uint32_t id=0;
        CHECK(kg::zone_add(77,&zone,&id)==(late ? KILN_ERR_UNAVAILABLE : KILN_OK));
        CHECK(kg::zone_count()==(late ? 0 : 1));
        if(mode.find("sphere")!=std::string::npos) {
            CHECK(kg::kTable.header.size>=offsetof(KilnGameplayApi,zone_denies_sphere)+sizeof(void*) && kg::kTable.zone_denies_sphere);
            const auto reach=[](KilnEntity p,KilnVec3 c,double r,uint32_t action) {
                uint32_t z=1234; const bool d=kg::kTable.zone_denies_sphere(p,c,r,action,&z); return d ? (z ? z : ~0u) : 0u; };
            const uint32_t T=KILN_GAMEPLAY_DENY_TERRAFORM;
            CHECK(reach(5,{13,0,0},4,T)==id);
            CHECK(reach(5,{13,0,0},3,T)==id);
            CHECK(reach(5,{13,0,0},2.9,T)==0);
            CHECK(reach(5,{0,0,0},0.5,T)==id);
            CHECK(reach(5,{13,0,0},4,KILN_GAMEPLAY_DENY_BUILD)==0);
            CHECK(reach(0,{13,0,0},4,T)==0);
            CHECK(reach(5,{13,0,0},-1,T)==~0u);
            CHECK(reach(5,{13,0,0},std::nan(""),T)==~0u);
            KilnGameplayZone box=zone; box.shape=KILN_GAMEPLAY_ZONE_BOX; box.min={100,0,100}; box.max={110,10,110}; uint32_t bid=0;
            CHECK(kg::zone_add(77,&box,&bid)==KILN_OK);
            CHECK(reach(5,{95,5,105},5,T)==bid);
            CHECK(reach(5,{95,5,105},4.9,T)==0);
            CHECK(reach(5,{96,13,105},4.9,T)==0);
            CHECK(reach(5,{96,13,105},5,T)==bid);
            KilnGameplayZone cyl=zone; cyl.shape=KILN_GAMEPLAY_ZONE_CYLINDER; cyl.center={200,0,200}; cyl.radius=5; cyl.min={0,0,0}; cyl.max={0,10,0}; uint32_t cid=0;
            CHECK(kg::zone_add(77,&cyl,&cid)==KILN_OK);
            CHECK(reach(5,{200,15,200},5,T)==cid);
            CHECK(reach(5,{200,15.1,200},5,T)==0);
            CHECK(reach(5,{208,5,200},3,T)==cid);
            CHECK(reach(5,{208,5,200},2.9,T)==0);
            CHECK(reach(5,{208,13,200},2.9,T)==0);
            CHECK(reach(5,{208,13,200},4.3,T)==cid);
        }
    } else if(mode.find("replace")!=std::string::npos) {
        uint8_t guid[16]={1},to[16]={2}; CHECK(kg::hooks_spawn_replace(77,guid,to,1)==KILN_OK);
    } else if(mode.find("filter")!=std::string::npos) CHECK(kg::entity_filter(KILN_GAMEPLAY_ENTITY_ALL)==KILN_OK);
    else if(mode.find("tick")!=std::string::npos) {
        KilnHandle h=0; CHECK(kg::t_subscribe(77,1,&event,nullptr,&h)==KILN_OK);
        interest=1u<<(group==2 ? KILN_GAMEPLAY_CRAFTED : group==4 ? KILN_GAMEPLAY_BUILD : group==8 ? KILN_GAMEPLAY_SPAWN : KILN_GAMEPLAY_ENTITY_JOINED);
        kg::tick_subscribers();
    } else {
        KilnHandle h=0;
        const auto kind=group==2 ? KILN_GAMEPLAY_CRAFTED : group==8 ? KILN_GAMEPLAY_SPAWN : KILN_GAMEPLAY_ENTITY_LEFT;
        if(group==4 && mode.find("subscribe")!=std::string::npos)
            CHECK(kg::t_subscribe(77,1u<<KILN_GAMEPLAY_BUILD,&event,nullptr,&h)==KILN_ERR_UNAVAILABLE);
        else if(group==4) CHECK(kg::t_request_hooks(77,group)==KILN_OK);
        else CHECK(kg::t_subscribe(77,1u<<kind,&event,nullptr,&h)==KILN_OK);
        if(h) CHECK(kg::t_unsubscribe(h)==KILN_OK);
    }
    const int gi=group==2?0:group==4?1:group==8?2:3;
    const char* names[]={"craft","terraform","spawn","entities"};
    const std::string row=std::string("gameplay.")+names[gi]+"_hooks";
    if(late || denied || sig) {
        CHECK(installs==0); KilnGameplayStatus s{}; kg::hooks_status(&s); CHECK(s.hook_groups[gi].state==2);
        ready=1; kg::hooks_poll(); if(denied) { kg::hooks_poll(); kg::hooks_poll(); }
    }
    const auto count=group==16 ? 2u : 1u;
    if(sig) {
        CHECK(installs==1); CHECK(unchecked_installs==0); CHECK(!kg::hooks_installed(group));
        KilnGameplayStatus st{}; kg::hooks_status(&st); CHECK(st.hook_groups[gi].state==3u); CHECK(rows[row]==KILN_CAP_UNAVAILABLE);
        if(group==8) { CHECK(rows["gameplay.spawn_replace"]==KILN_CAP_UNAVAILABLE);
            uint8_t g2[16]={3},t2[16]={4}; CHECK(kg::hooks_spawn_replace(77,g2,t2,1)==KILN_ERR_UNAVAILABLE); }
        if(group==16) CHECK(rows["gameplay.entity_events"]==KILN_CAP_UNAVAILABLE);
        CHECK(!kg::hooks_request(group,99)); ready=2; kg::hooks_poll_no_world(); kg::hooks_poll();
        CHECK(installs==1); CHECK(unchecked_installs==0); CHECK(seen("installed unchecked")==0);
        if(mode.find("replace")!=std::string::npos) CHECK(kg::hooks_spawn_replace_clear(77)==1u);
        kg::zones_retire(); cleanup();
        std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
    }
    if(denied) {
        CHECK(installs==(partial ? 4u : 3u)); CHECK(unchecked_installs==0); CHECK(!kg::hooks_installed(group));
        KilnGameplayStatus st{}; kg::hooks_status(&st); CHECK(st.hook_groups[gi].state==2u);
        CHECK(std::string(st.hook_groups[gi].reason).find("waiting for the next no-world moment (the next server start)")!=std::string::npos);
        CHECK(rows[row]==KILN_CAP_PENDING);
        CHECK(seen((std::string("kiln.gameplay: ")+names[gi]+" hooks wait for the next no-world moment").c_str())==1);
        if(group==8) CHECK(rows["gameplay.spawn_replace"]==KILN_CAP_AVAILABLE);
        if(group==16) CHECK(rows["gameplay.entity_events"]==KILN_CAP_AVAILABLE);
        CHECK(kg::hooks_request(group,99)); for(int n=0;n<4;++n) kg::hooks_poll(); CHECK(installs==(partial ? 4u : 3u));
        if(partial) { CHECK(installed_order.size()==1); KilnCallFrame f{}; dispatch_func(installed_order[0], f); CHECK(originals==1); }
        ready=2; kg::hooks_poll_no_world();
        CHECK(unchecked_installs==0);
        CHECK(seen((std::string("kiln.gameplay: ")+names[gi]+" hooks installed with no world running, after waiting").c_str())==1);
    }
    const unsigned expected=denied ? (group==16 ? 5u : 4u) : count;
    CHECK(installs==expected); CHECK(kg::hooks_installed(group));
    KilnGameplayStatus status{}; kg::hooks_status(&status); const auto& s=status.hook_groups[gi];
    CHECK(s.state==1u); CHECK(s.reason[0]);
    CHECK(rows[row]==KILN_CAP_AVAILABLE);
    if(mode.find("replace")!=std::string::npos) CHECK(kg::hooks_spawn_replace_clear(77)==1u);
    if(mode.find("filter")!=std::string::npos) CHECK(kg::entity_filter(0)==KILN_OK);
    CHECK(kg::hooks_request(group,99)); kg::hooks_poll(); CHECK(installs==expected);
    {
        KilnCallFrame frame{}; frame.slot=1; uint64_t stack[2]{}; frame.stack=stack;
        const unsigned before_orig = originals;
        dispatch_func(installed_order[0], frame);
        CHECK(originals==before_orig+1); CHECK(frame.rax==7);
    }
    CHECK(pinned>=count);  // every function the group hooked was checked for kiln.gameplay's pins
    kg::zones_retire();
    cleanup();
    std::printf("remaining %s: %u checks, %u failures\n",mode.c_str(),checks,failed); return failed ? 1 : 0;
}
