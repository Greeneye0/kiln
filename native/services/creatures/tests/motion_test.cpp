// SPDX-License-Identifier: MIT
// Production typed movement over shifted reflection, renumbered enums and attributed synchronous Gate writes.
#include "services/kiln_hooks.h"
#include "../motion.cpp"
#include "../../queries/tests/movement_fixture.h"
#include <cstdio>
#include <cstdlib>

namespace kcr {
const KilnApi* g_api=nullptr; KilnOwner g_owner=1; uint64_t g_step=0;
Layout L; Fns fn; Features F;
bool on_tick(){return motion_fixture::Fixture::current->tick;}
uintptr_t world(){return 1;}
bool seh_read(const void* p,void* out,size_t n){if(!p)return false;std::memcpy(out,p,n);return true;}
KilnEntity no_template=0;
bool entity_exists(KilnEntity e){return e!=no_template && motion_fixture::Fixture::current->generations.count(e);}
bool program_commands_active(){return motion_fixture::Fixture::current->commands;}
std::vector<std::pair<KilnEntity,uint32_t>> marked;
void mark_request(KilnEntity e,uint32_t bits){marked.emplace_back(e,bits);}
}
namespace {
int checks=0,failures=0;
#define CHECK(c) do{++checks;if(!(c)){++failures;std::printf("FAIL %d: %s\n",__LINE__,#c);}}while(0)
using namespace kcr;
using motion_fixture::Fixture;
KilnWorldEventFn stopped=nullptr;
KilnOwnerRetiringFn retired=nullptr;
KilnHooksApi hooks{};
KilnWorldLifetimeInternalApi life{};
KilnCapsApi caps{};
int notifications=0;
struct Vec3{float x,y,z;};
void npc(Fixture& f,uint32_t e) {
    f.enumeration("keen::active_npc::State",{{"Invalid",30},{"Start",31},{"FindBed",32},{"Idle",33},{"DecideTask",34},{"FindTarget",35},{"GoToTarget",36},{"Roam",37},{"Sleep",38},{"Sitting",39},{"Interacting",40},{"NpcSocializing",41},{"Eating",42},{"WaitingCloseToPlayer",43},{"AvoidBuildingCursor",44},{"AvoidWater",45},{"InsideWater",46},{"FinishTask",47}});
    f.enumeration("keen::active_npc::Decision",{{"None",70},{"WantsToRoam",71},{"WantsToSitDown",72},{"WantsToInteract",73},{"WantsToSocialize",74},{"WantsToSleep",75},{"WantsToEat",76},{"WantsToIdle",77}});
    f.enumeration("keen::ecs::PathWalkerState",{{"TargetReached",88},{"TargetNotReachable",89}});
    f.enumeration("keen::ecs::PathfindingResult",{{"None",90},{"PathFound",91},{"NoPathFound",92},{"NoFreePath",93},{"NoOccupiedPath",94},{"NoStartNodeFound",95},{"NoTargetNodeFound",96},{"MaxIterationsReached",97},{"OpenListOutOfMemory",98},{"NodesOutOfMemory",99}});
    f.set(e,"DynamicActiveNpcState","state",uint8_t{37});f.set(e,"DynamicActiveNpcState","previousState",uint8_t{38});f.set(e,"DynamicActiveNpcState","decision",uint8_t{75});
    f.set(e,"ActiveNpcState","npcId.value",e+1000,true);f.set(e,"ActiveNpcState","roamingSetup.maxRadiusFromSpawn",20.f,true);
    f.set(e,"ActiveNpcState","searchTargetSetup.targetRadius",3.f,true);f.set(e,"ActiveNpcState","searchTargetSetup.bedRadius",4.f,true);
    f.set(e,"ActiveNpcStateSaved","spawnPosition",Vec3{1,2,3});f.set(e,"ActiveNpcStateSaved","overrideRoamingRange",true);f.set(e,"ActiveNpcStateSaved","roamingRange",12.f);
    f.set(e,"NpcCommon","interactionStates",uint8_t{4});f.set(e,"NpcCommon","closestPlayerDistance",150.f);f.set(e,"NpcCommon","currentTargetPosition",Vec3{4,5,6});
    f.set(e,"DynamicPathWalker","state",uint8_t{88});f.set(e,"DynamicPathWalker","lastPathfindingResult",uint8_t{92});f.set(e,"DynamicPathWalker","lastResultTick",123u);
    f.set(e,"DynamicPathWalker","targetPosition",Vec3{7,8,9});f.set(e,"DynamicPathWalker","originalTargetPosition",Vec3{10,11,12});
}
void boot(Fixture& f,KilnApi& core) {
    caps.header={sizeof caps,1};
    caps.report=[](KilnOwner,KilnStr,uint32_t,uint32_t,KilnStr)->KilnResult{++notifications;return KILN_OK;};
    hooks.header={sizeof hooks,1};
    hooks.subscribe_owner_retiring=[](KilnOwner,KilnOwnerRetiringFn fn,void*,KilnHandle* h)->KilnResult{retired=fn;*h=2;return KILN_OK;};
    life.header={sizeof life,KILN_WORLD_LIFETIME_INTERNAL_VERSION};
    life.ready=[](char*,size_t)->KilnResult{return KILN_OK;};
    life.current=[](KilnEntity e,uint32_t* birth)->KilnResult{
        const auto& ids=Fixture::current->generations;
        if (!ids.count(e)) return KILN_ERR_NOT_FOUND;
        *birth=ids.at(e);return KILN_OK;
    };
    core.service=[](KilnStr name,uint32_t)->const void*{if(sv(name)==KILN_CAPS_SERVICE)return &caps; if(sv(name)==KILN_HOOKS_SERVICE)return &hooks; if(sv(name)==KILN_WORLD_LIFETIME_INTERNAL_SERVICE)return &life; return Fixture::current->service(name);};
    core.post=[](KilnOwner o,KilnTaskFn,void*)->KilnResult{return o==Fixture::current->revoked?KILN_ERR_REVOKED:KILN_OK;};
    core.subscribe_world=[](KilnOwner,KilnWorldEventFn fn,void*,KilnHandle* h)->KilnResult{stopped=fn;*h=1;return KILN_OK;};
    g_api=&core;motion_ready();npc(f,10);
}
void snapshot(Fixture& f) {
    KilnNpcMotionSnapshot s{};s.size=sizeof s;
    CHECK(npc_motion_api(10,&s)==KILN_OK);
    // A caps subscriber can call villager_moving. It must not start inside the movement model's locked snapshot.
    CHECK(notifications==0);motion_pre();CHECK(notifications==1);
    CHECK(s.npc_id==1010 && s.state==7 && s.previous_state==8 && s.decision==5);
    CHECK(s.walker_state==8 && s.path_result==2 && s.last_result_tick==123);CHECK(s.home.x==1 && s.home.z==3 && s.walker_target.y==8);
    CHECK(s.flags==3 && s.interaction_flags==0 && s.closest_player_distance==150 && s.roaming_range==12 && s.override_roaming_range);
    CHECK(std::string(s.display_name)=="Villager 10");
    f.set(10,"NpcCommon","interactionStates",uint8_t{2});
    CHECK(npc_motion_api(10,&s)==KILN_OK && s.interaction_flags==1);
    f.tick=false;CHECK(npc_motion_api(10,&s)==KILN_ERR_WRONG_THREAD);f.tick=true;
    CHECK(npc_motion_api(999,&s)==KILN_ERR_NOT_FOUND && s.reason[0] && s.display_name[0]);
    auto& values=f.types.at("keen::active_npc::State")->values;auto saved=values;values.erase(values.begin()+8); // Sleep absent: never silently translate into moving/awake
    CHECK(npc_motion_api(10,&s)==KILN_ERR_UNAVAILABLE && s.reason[0]);values=saved;
    auto& record=f.records.at({10,"ActiveNpcStateSaved",false});auto bytes=record;record.resize(20);
    CHECK(npc_motion_api(10,&s)==KILN_ERR_UNAVAILABLE && s.reason[0]);record=bytes;
}
void commands(Fixture& f) {
    std::vector<KilnNpcCommand> emitted;auto emit=[&](const auto& c){emitted.push_back(c);return true;};
    CHECK(npc_go_to_api(5,10,{1,2,3})==KILN_OK);CHECK(npc_go_to_api(5,10,{4,5,6})==KILN_OK);
    motion_emit(emit);CHECK(emitted.size()==1 && emitted[0].position.x==4 && emitted[0].type==KILN_NPC_CMD_GOTO && emitted[0].npc_id==1010);
    CHECK(npc_go_to_drop_api(5,10)==KILN_ERR_NOT_FOUND);
    CHECK(npc_go_to_api(5,10,{7,8,9})==KILN_OK);CHECK(npc_go_to_api(6,10,{10,11,12})==KILN_OK);
    CHECK(npc_go_to_drop_api(7,10)==KILN_ERR_NOT_FOUND);CHECK(npc_go_to_drop_api(5,10)==KILN_OK);
    motion_emit(emit);CHECK(emitted.size()==2 && emitted.back().position.x==10);
    CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_OK);motion_emit([](const auto&){return false;});motion_emit(emit);CHECK(emitted.size()==3);
    CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_OK);++f.generations[10];motion_emit(emit);CHECK(emitted.size()==3);CHECK(npc_go_to_drop_api(5,10)==KILN_ERR_NOT_FOUND);
    CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_OK);f.revoked=5;CHECK(retired);if (retired) retired(5,nullptr);motion_emit(emit);CHECK(emitted.size()==3);CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_ERR_REVOKED);f.revoked=0;
    CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_OK);KilnWorldEvent stop{sizeof stop,KILN_WORLD_STOPPING,KILN_WORLD_SERVER,1,1};stopped(&stop,nullptr);motion_emit(emit);CHECK(emitted.size()==3);
    CHECK(npc_go_to_api(5,10,{1,0,0})==KILN_ERR_UNAVAILABLE);stop.event=KILN_WORLD_STARTED;stopped(&stop,nullptr);
    for(uint32_t o=20;o<70;++o)CHECK(npc_go_to_api(o,10,{double(o),0,0})==KILN_OK);
    for(int i=0;i<50;++i)motion_emit(emit);
    CHECK(emitted.size()==53); // no request quota, one command/NPC/step
}
template<class T> T raw(Fixture& f,const char* c,size_t off){T v{};std::memcpy(&v,f.records.at({20,c,false}).data()+off,sizeof v);return v;}
void enemy(Fixture& f) {
    auto* u32=f.type("u32",4,KILN_TYPE_U32);auto* u8=f.type("u8",1,KILN_TYPE_U8);
    auto* id=f.type("EntityId",4);id->fields={{"id",0,u32}};
    auto* pool=f.type("AggroPoolData",8);pool->fields={{"lastGain",0,f.type("Time",8)}};
    auto* pools=f.type("pool array",8,KILN_TYPE_STATIC_ARRAY);pools->inner=pool;
    f.array("DynamicAggro","targets","keen::ecs::AggroTarget",32,2,{{"state",3,u8},{"aggro",8,u32},{"entityId",20,id},{"aggroPools",24,pools}});
    f.array("SelectedTargets","targets","SelectedTarget",32,1,{{"targetEntityId",4,id},{"targetRootEntityId",12,id}});
    f.enumeration("keen::ecs::AggroTargetState",{{"Unknown",17}});f.enumeration("keen::enemy01::State",{{"Idle",21},{"Combat",22}});
    f.present(20,"DynamicAggro");f.present(20,"SelectedTargets");f.present(100,"PlayerState");
    auto put=[&](const char* c,size_t off,auto v){std::memcpy(f.records.at({20,c,false}).data()+off,&v,sizeof v);};
    for(int i=0;i<2;++i){put("DynamicAggro",i*32+3,uint8_t{9});put("DynamicAggro",i*32+8,10.f);put("DynamicAggro",i*32+20,100u+i);}
    put("SelectedTargets",4,100u);put("SelectedTargets",12,100u);
    f.set(20,"DynamicEnemy01BehaviorState","state",uint8_t{22});
}
void calm(Fixture& f) {
    KilnStr reason{};f.tick=false;CHECK(calm_ready_api(&reason)==KILN_ERR_WRONG_THREAD);f.tick=true;
    enemy(f);CHECK(calm_ready_api(&reason)==KILN_OK);
    KilnCreatureCalmResult r{};r.size=sizeof r;auto saved=f.records.at({20,"DynamicAggro",false});
    f.tick=false; CHECK(calm_api(7,20,KILN_CREATURE_CALM_PLAYERS,&r)==KILN_ERR_WRONG_THREAD && f.writes.empty()); f.tick=true;
    f.world.in_program=[] {return 1u;}; CHECK(calm_api(7,20,KILN_CREATURE_CALM_PLAYERS,&r)==KILN_ERR_WRONG_THREAD && f.writes.empty()); f.world.in_program=nullptr;
    // Production Gate returns an OK ticket even for a refused write. No bytes changed: do not mark them.
    auto write=f.gate.write;auto result=f.gate.result;
    f.gate.write=[](KilnOwner,const KilnGateWrite*,uint64_t* ticket)->KilnResult{*ticket=42;return KILN_OK;};
    f.gate.result=[](uint64_t,KilnGateResult* out)->KilnResult{out->outcome=KILN_GATE_REFUSED;return KILN_OK;};
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_PLAYERS,&r)==KILN_ERR_UNAVAILABLE && r.reason.len && marked.empty());
    f.gate.write=write;f.gate.result=result;
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_PLAYERS,&r)==KILN_OK);CHECK(r.slots==1 && r.dropped==100 && r.display_name[0]);
    CHECK(raw<uint32_t>(f,"DynamicAggro",20)==0 && raw<uint8_t>(f,"DynamicAggro",3)==17 && raw<float>(f,"DynamicAggro",8)==0);
    CHECK(raw<uint32_t>(f,"DynamicAggro",52)==101 && raw<float>(f,"DynamicAggro",40)==10);
    CHECK(raw<uint32_t>(f,"SelectedTargets",4)==0 && raw<uint32_t>(f,"SelectedTargets",12)==0);
    CHECK(f.writes.size()==6 && std::get<0>(f.writes[0])==7);CHECK(!marked.empty() && (marked.back().second&MK_AGGRO) && (marked.back().second&MK_TARGETS));
    auto after=f.records.at({20,"DynamicAggro",false});for(size_t i=0;i<after.size();++i)if(i!=3 && !(i>=8 && i<12) && !(i>=20 && i<24))CHECK(after[i]==saved[i]);
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_ALL,&r)==KILN_OK && r.slots==1);CHECK(raw<uint32_t>(f,"DynamicAggro",52)==0);
    enemy(f);const auto count=f.writes.size();auto selected=f.types.at("SelectedTarget")->fields;f.types.at("SelectedTarget")->fields.pop_back();
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_ALL,&r)==KILN_ERR_UNAVAILABLE && r.reason.len);CHECK(f.writes.size()==count);f.types.at("SelectedTarget")->fields=selected;
    const auto width=f.types.at("u8")->bytes;f.types.at("u8")->bytes=2;
    CHECK(calm_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_ALL,&r)==KILN_ERR_UNAVAILABLE && r.reason.len);
    CHECK(f.writes.size()==count);f.types.at("u8")->bytes=width;
    marked.clear(); f.fail_write=f.writes.size()+1;CHECK(calm_api(7,20,KILN_CREATURE_CALM_ALL,&r)==KILN_ERR_UNAVAILABLE && r.reason.len);CHECK(r.slots==0 && r.dropped==0);CHECK(marked.size()==1 && marked[0].second==MK_AGGRO);f.fail_write=-1;
    f.types.erase("keen::ecs::AggroTargetState");CHECK(calm_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
}
// rouse (#500): an enemy at rest that holds a target goes into Combat; one in Combat with no target left back to Idle.
// Renumbered states, by name; only the state byte is written, through Gate under the caller.
void rouse(Fixture& f) {
    enemy(f);  // entity 20 picks 100 (a player); 101 is in its aggro list but gone
    const std::vector<std::pair<std::string,int64_t>> all={{"Invalid",40},{"Idle",41},{"Dead",42},{"Investigate",44},
        {"Combat",45},{"ReturnHome",46},{"FleeHome",47},{"WaitAtHome",48},{"ReactToNoise",49},{"Patrol",50},{"TurnAfterPatrol",51},
        {"WaitAfterPatrol",52},{"Roaming",53},{"Flee",54},{"WaitAfterFlee",55},{"Hit",56},{"Guard",57},{"MoveToMarker",58},
        {"Sleep",59},{"Stunned",60},{"Falling",61},{"Circling",62}};  // Circling: a circle order's creature stays on its circle
    const std::set<std::string> rest={"Idle","Investigate","ReturnHome","FleeHome","WaitAtHome","ReactToNoise","Patrol",
        "TurnAfterPatrol","WaitAfterPatrol","Roaming","Flee","WaitAfterFlee","Guard","Sleep","MoveToMarker"};
    f.enumeration("keen::enemy01::State",all);
    auto state=[&]{return f.records.at({20,"DynamicEnemy01BehaviorState",false})[f.leaf("DynamicEnemy01BehaviorState","state",1).second];};
    auto put_state=[&](uint8_t v){f.set(20,"DynamicEnemy01BehaviorState","state",v);};
    auto pick=[&](uint32_t id){std::memcpy(f.records.at({20,"SelectedTargets",false}).data()+4,&id,4);};
    auto text=[](KilnStr s){return std::string(s.ptr?s.ptr:"",s.len);};
    KilnStr reason{};
    f.tick=false;CHECK(rouse_ready_api(&reason)==KILN_ERR_WRONG_THREAD);f.tick=true;
    CHECK(rouse_ready_api(&reason)==KILN_OK && reason.len==0);
    KilnCreatureRouseResult r{};r.size=sizeof r;
    CHECK(rouse_api(0,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(rouse_api(7,0,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(rouse_api(7,20,2,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,nullptr)==KILN_ERR_INVALID_ARGUMENT);
    r.size=sizeof r-1;CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_INVALID_ARGUMENT);r.size=sizeof r;
    put_state(59);const auto none=f.writes.size();  // asleep
    f.tick=false;CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_WRONG_THREAD);f.tick=true;
    f.world.in_program=[]{return 1u;};CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_WRONG_THREAD);f.world.in_program=nullptr;
    CHECK(rouse_api(7,999,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_NOT_FOUND);
    CHECK(rouse_api(7,10,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && text(r.reason).find("enemy AI")!=std::string::npos);  // a villager
    CHECK(f.writes.size()==none && state()==59);
    // every rest state goes into Combat while it holds a target; any other state is left as it is
    for (const auto& [name,value] : all) {
        put_state(static_cast<uint8_t>(value));marked.clear();const auto before=f.writes.size();
        r=KilnCreatureRouseResult{};r.size=sizeof r;
        CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK);CHECK(r.before==uint32_t(value));
        if (rest.count(name)) {
            CHECK(r.changed==1 && r.after==45 && state()==45 && r.reason.len==0);
            CHECK(f.writes.size()==before+1 && std::get<0>(f.writes.back())==7 && std::get<2>(f.writes.back())==1);
            CHECK(marked.size()==1 && marked[0].first==20 && marked[0].second==MK_AI);
        } else {
            CHECK(r.changed==0 && r.after==uint32_t(value) && state()==value && r.reason.len && f.writes.size()==before && marked.empty());
        }
    }
    // nothing to fight: no pick, or a pick that is gone
    put_state(41);pick(0);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==0 && state()==41 && text(r.reason).find("target")!=std::string::npos);
    pick(101);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==0 && state()==41);
    pick(100);
    // a rest state this build has no name for is left out, with a reason; the others still work
    auto& values=f.types.at("keen::enemy01::State")->values;
    std::erase_if(values,[](const auto& v){return v.first=="MoveToMarker";});
    CHECK(rouse_ready_api(&reason)==KILN_OK && text(reason).find("MoveToMarker")!=std::string::npos);
    put_state(58);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==0 && state()==58 && r.reason.len);
    put_state(53);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==1 && state()==45);
    // the names are looked up once, not at every step for every creature; rouse_ready looks again
    const auto named=values;values.clear();put_state(53);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==1 && state()==45);
    CHECK(rouse_ready_api(&reason)==KILN_ERR_UNAVAILABLE);put_state(53);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && state()==53);
    values=named;CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==1 && state()==45);
    // without Combat (or Idle) on this build nothing can be written
    std::erase_if(values,[](const auto& v){return v.first=="Combat";});put_state(41);const auto kept=f.writes.size();
    CHECK(rouse_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && r.reason.len && f.writes.size()==kept && state()==41);
    values=all;
    // a state field of another width is refused before any write
    auto* width=f.types.at("keen::ecs::DynamicEnemy01BehaviorState")->fields[0].type;const auto bytes=width->bytes;width->bytes=2;
    CHECK(rouse_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && f.writes.size()==kept && state()==41);
    width->bytes=bytes;
    // SETTLE: Combat goes back to Idle only when no target is left (none, or one that is gone)
    put_state(45);pick(100);
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_SETTLE,&r)==KILN_OK && r.changed==0 && state()==45 && r.reason.len);
    pick(0);marked.clear();
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_SETTLE,&r)==KILN_OK && r.changed==1 && r.before==45 && r.after==41 && state()==41);
    CHECK(marked.size()==1 && marked[0].second==MK_AI && std::get<0>(f.writes.back())==7);
    put_state(45);pick(101);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_SETTLE,&r)==KILN_OK && r.changed==1 && state()==41);
    pick(0);put_state(56);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_SETTLE,&r)==KILN_OK && r.changed==0 && state()==56);  // a hit
    put_state(59);CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_SETTLE,&r)==KILN_OK && r.changed==0 && state()==59);       // asleep
    // Gate refuses (an OK ticket with a refused receipt, or no ticket): unavailable, nothing marked
    pick(100);put_state(59);marked.clear();
    auto write=f.gate.write;auto result=f.gate.result;
    f.gate.write=[](KilnOwner,const KilnGateWrite*,uint64_t* ticket)->KilnResult{*ticket=42;return KILN_OK;};
    f.gate.result=[](uint64_t,KilnGateResult* out)->KilnResult{out->outcome=KILN_GATE_REFUSED;return KILN_OK;};
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && r.reason.len && r.changed==0 && marked.empty() && state()==59);
    f.gate.write=write;f.gate.result=result;
    f.fail_write=static_cast<int>(f.writes.size());
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_ERR_UNAVAILABLE && r.reason.len && marked.empty() && state()==59);
    f.fail_write=-1;
    CHECK(rouse_api(7,20,KILN_CREATURE_ROUSE_FIGHT,&r)==KILN_OK && r.changed==1 && state()==45);
}
// aggro_hold (#501): a target without a faction (a door) gets an entry in the threat memory while it is held, written into
// an empty slot; RELEASE clears only the caller's own entry, and only while it is still
// as written. Renumbered states, by name; slots by the type's size.
void aggro(Fixture& f) {
    enemy(f);  // entity 20: slot 0 names 100 (a player), slot 1 names 101 (gone), both state 9, aggro 10
    f.enumeration("keen::ecs::AggroTargetState",{{"Unknown",17},{"Noticed",18},{"Alarmed",19}});
    f.present(300,"Door");f.present(102,"PlayerState");
    auto put=[&](size_t off,auto v){std::memcpy(f.records.at({20,"DynamicAggro",false}).data()+off,&v,sizeof v);};
    auto slot=[&](int i,uint32_t id,uint8_t state,float aggro){put(i*32+20,id);put(i*32+3,state);put(i*32+8,aggro);};
    auto id=[&](int i){return raw<uint32_t>(f,"DynamicAggro",i*32+20);};
    auto state=[&](int i){return raw<uint8_t>(f,"DynamicAggro",i*32+3);};
    auto aggro=[&](int i){return raw<float>(f,"DynamicAggro",i*32+8);};
    auto text=[](KilnStr s){return std::string(s.ptr?s.ptr:"",s.len);};
    auto call=[&](KilnOwner o,KilnEntity e,KilnEntity t,uint32_t m,KilnCreatureAggroResult& r){r=KilnCreatureAggroResult{};r.size=sizeof r;return aggro_hold_api(o,e,t,m,&r);};
    constexpr uint32_t HOLD=KILN_CREATURE_AGGRO_HOLD, RELEASE=KILN_CREATURE_AGGRO_RELEASE;
    KilnStr reason{};KilnCreatureAggroResult r{};r.size=sizeof r;
    f.tick=false;CHECK(aggro_hold_ready_api(&reason)==KILN_ERR_WRONG_THREAD);f.tick=true;
    CHECK(aggro_hold_ready_api(&reason)==KILN_OK && reason.len==0);
    CHECK(aggro_hold_api(0,20,300,HOLD,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(aggro_hold_api(7,0,300,HOLD,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(aggro_hold_api(7,20,0,HOLD,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(aggro_hold_api(7,20,20,HOLD,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(aggro_hold_api(7,20,300,2,&r)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(aggro_hold_api(7,20,300,HOLD,nullptr)==KILN_ERR_INVALID_ARGUMENT);
    r.size=sizeof r-1;CHECK(aggro_hold_api(7,20,300,HOLD,&r)==KILN_ERR_INVALID_ARGUMENT);r.size=sizeof r;
    const auto none=f.writes.size();
    f.tick=false;CHECK(call(7,20,300,HOLD,r)==KILN_ERR_WRONG_THREAD);f.tick=true;
    f.world.in_program=[]{return 1u;};CHECK(call(7,20,300,HOLD,r)==KILN_ERR_WRONG_THREAD);f.world.in_program=nullptr;
    CHECK(call(7,999,300,HOLD,r)==KILN_ERR_NOT_FOUND);
    CHECK(call(7,10,300,HOLD,r)==KILN_ERR_UNAVAILABLE && text(r.reason).find("DynamicAggro")!=std::string::npos);  // a villager
    CHECK(f.writes.size()==none);
    // A stale id is still occupied. Only an empty slot can take the door.
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && !r.held && id(1)==101);
    slot(1,0,17,0.f);
    marked.clear();
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1 && r.held==1 && r.slot==1 && r.reason.len==0);
    CHECK(id(1)==300 && state(1)==19 && aggro(1)==100.f);CHECK(id(0)==100 && state(0)==9 && aggro(0)==10.f);
    CHECK(f.writes.size()==none+3 && std::get<0>(f.writes.back())==7);CHECK(marked.size()==1 && marked[0].first==20 && marked[0].second==MK_AGGRO);
    // held at every step: nothing to write while it is as written; Alarmed and aggro 100 again once the game lowered it
    // A warm HOLD, including one after decay, must not look up names all over again.
    static auto lookup=f.api.type_by_name;
    static int lookups=0;
    f.api.type_by_name=[](KilnStr name){++lookups;return lookup(name);};
    const auto held_writes=f.writes.size();
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==0 && r.held==1 && r.slot==1 && f.writes.size()==held_writes);
    put(1*32+3,uint8_t{18});put(1*32+8,40.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1 && r.held==1 && state(1)==19 && aggro(1)==100.f && f.writes.size()==held_writes+2);
    CHECK(lookups==0);f.api.type_by_name=lookup;
    // another caller finds an entry it did not write: left as it is, and it has nothing to release
    CHECK(call(8,20,300,HOLD,r)==KILN_OK && r.changed==0 && r.held==0 && r.slot==1 && r.reason.len);
    CHECK(call(8,20,300,RELEASE,r)==KILN_OK && r.changed==0 && r.held==0 && id(1)==300);
    // RELEASE clears the caller's own entry, once
    marked.clear();
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==1 && r.held==0);
    CHECK(id(1)==0 && state(1)==17 && aggro(1)==0.f && std::get<0>(f.writes.back())==7 && marked.size()==1 && marked[0].second==MK_AGGRO);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && r.reason.len);
    // a free slot is taken first; a threat the game added meanwhile makes the entry the game's: RELEASE leaves it
    slot(0,101,9,1.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1 && r.slot==1 && id(1)==300 && id(0)==101);
    put(1*32+8,150.f);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && r.held==0 && id(1)==300 && aggro(1)==150.f && r.reason.len);
    // calm emptied the slot while it was held: RELEASE leaves the empty slot, a HOLD writes it again
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1 && r.slot==1);
    slot(1,0,17,0.f);const auto emptied=f.writes.size();
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && f.writes.size()==emptied && id(1)==0);
    // the target's own entry (the game's, an enemy with a faction): HOLD leaves it, RELEASE has nothing
    slot(1,300,19,50.f);const auto own=f.writes.size();
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==0 && r.held==0 && r.slot==1 && aggro(1)==50.f && f.writes.size()==own);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && id(1)==300 && f.writes.size()==own);
    // every slot names a player: nothing written
    slot(0,100,9,1.f);slot(1,102,9,1.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==0 && r.held==0 && r.slot==KILN_CREATURE_AGGRO_NO_SLOT && r.reason.len);
    CHECK(id(0)==100 && id(1)==102 && f.writes.size()==own);
    // a target that is gone is not held
    slot(1,0,17,0.f);CHECK(call(7,20,101,HOLD,r)==KILN_OK && r.changed==0 && r.held==0 && id(1)==0);
    // an owner that retires: its entries are cleared at the next step, under kiln.creatures
    CHECK(call(5,20,300,HOLD,r)==KILN_OK && r.changed==1 && id(1)==300);
    CHECK(retired);if (retired) retired(5,nullptr);
    CHECK(id(1)==300);motion_pre();CHECK(id(1)==0 && state(1)==17 && std::get<0>(f.writes.back())==g_owner);
    CHECK(call(5,20,300,RELEASE,r)==KILN_OK && r.changed==0);
    // a world that stops forgets them (its creatures are gone)
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1);
    KilnWorldEvent stop{sizeof stop,KILN_WORLD_STOPPING,KILN_WORLD_SERVER,1,1};stopped(&stop,nullptr);stop.event=KILN_WORLD_STARTED;stopped(&stop,nullptr);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && id(1)==300);
    // a creature that is gone: not found, and its entries are forgotten
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.changed==1);
    const auto gen=f.generations[20];f.generations.erase(20);CHECK(call(7,20,300,RELEASE,r)==KILN_ERR_NOT_FOUND);f.generations[20]=gen;
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0 && id(1)==300);
    // Gate refuses the first write: unavailable, nothing marked, nothing held
    slot(1,0,17,0.f);marked.clear();
    auto write=f.gate.write;auto result=f.gate.result;
    f.gate.write=[](KilnOwner,const KilnGateWrite*,uint64_t* ticket)->KilnResult{*ticket=42;return KILN_OK;};
    f.gate.result=[](uint64_t,KilnGateResult* out)->KilnResult{out->outcome=KILN_GATE_REFUSED;return KILN_OK;};
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && r.reason.len && r.held==0 && marked.empty() && id(1)==0);
    f.gate.write=write;f.gate.result=result;
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==0);
    // a refusal after the first write: what may be there is marked and still released later
    f.fail_write=static_cast<int>(f.writes.size())+1;
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && r.held==1 && marked.size()==1 && marked[0].second==MK_AGGRO && id(1)==300);
    f.fail_write=-1;
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && r.changed==1 && id(1)==0);
    // A live nonplayer and a player (even Unknown) both have entries of their own.
    f.present(301,"Boar");
    slot(0,100,17,1.f);slot(1,301,19,10.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && !r.held && id(0)==100 && id(1)==301);
    call(7,20,300,RELEASE,r);
    slot(0,100,19,1.f);slot(1,301,19,10.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && !r.held && id(1)==301);
    call(7,20,300,RELEASE,r);
    // EMF refreshes before releasing. A raise transfers ownership even if it decays later.
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    slot(1,300,19,150.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && !r.held && !r.changed);
    slot(1,300,19,80.f);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && !r.changed && id(1)==300 && aggro(1)==80.f);
    // calm can be followed by the game or by a second owner reusing that very slot.
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    KilnCreatureCalmResult calmed{};calmed.size=sizeof calmed;
    CHECK(calm_api(7,20,KILN_CREATURE_CALM_ALL,&calmed)==KILN_OK && !id(1));
    slot(1,300,19,60.f);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && !r.changed && id(1)==300);
    slot(0,100,19,10.f);slot(1,0,17,0.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    slot(1,0,17,0.f);
    CHECK(call(8,20,300,HOLD,r)==KILN_OK && r.held);
    CHECK(call(7,20,300,RELEASE,r)==KILN_OK && !r.changed && id(1)==300);
    CHECK(call(8,20,300,RELEASE,r)==KILN_OK && r.changed);
    // A single RELEASE, even if Gate refused part of it. Pre retries with the same owner.
    for(int n=0;n<3;++n) {
        slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
        f.fail_write=static_cast<int>(f.writes.size())+n;
        CHECK(call(7,20,300,RELEASE,r)==KILN_ERR_UNAVAILABLE && r.held);
        f.fail_write=-1;motion_pre();
        CHECK(!id(1) && state(1)==17 && aggro(1)==0.f && std::get<0>(f.writes.back())==7);
    }
    slot(1,0,17,0.f);CHECK(call(9,20,300,HOLD,r)==KILN_OK && r.held);
    retired(9,nullptr);f.fail_write=static_cast<int>(f.writes.size());motion_pre();
    f.fail_write=-1;motion_pre();CHECK(!id(1) && std::get<0>(f.writes.back())==g_owner);
    // Gone target on refresh and numeric id reuse between calls.
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    f.generations.erase(300);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && !r.held && !id(1));f.generations[300]=2;
    for(auto reused : {20u,300u}) {
        slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
        ++f.generations[reused];
        CHECK(call(7,20,300,RELEASE,r)==KILN_OK && !r.changed && id(1)==300);
    }
    slot(1,0,17,0.f);CHECK(call(11,20,300,HOLD,r)==KILN_OK && r.held);
    ++f.generations[20];retired(11,nullptr);motion_pre();CHECK(id(1)==300);
    stop.event=KILN_WORLD_STOPPING;stopped(&stop,nullptr);slot(1,0,17,0.f);
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && !id(1));
    stop.event=KILN_WORLD_STARTED;stopped(&stop,nullptr);
    f.revoked=12;
    CHECK(call(12,20,300,HOLD,r)==KILN_ERR_REVOKED && !id(1));f.revoked=0;
    // Retirement and world stop may run during Gate. The in-flight claim must already be visible.
    static auto receipt=result;
    f.gate.result=[](uint64_t ticket,KilnGateResult* out)->KilnResult{
        retired(13,nullptr);return receipt(ticket,out);
    };
    slot(1,0,17,0.f);call(13,20,300,HOLD,r);f.gate.result=result;
    motion_pre();CHECK(!id(1));
    f.gate.result=[](uint64_t ticket,KilnGateResult* out)->KilnResult{
        KilnWorldEvent ev{sizeof ev,KILN_WORLD_STOPPING,KILN_WORLD_SERVER,1,1};
        stopped(&ev,nullptr);return receipt(ticket,out);
    };
    slot(1,0,17,0.f);call(14,20,300,HOLD,r);f.gate.result=result;
    stopped(&stop,nullptr);slot(1,300,19,50.f);
    CHECK(call(14,20,300,RELEASE,r)==KILN_OK && !r.changed && id(1)==300);
    // A vanished creature must not cost a permanent record if a caller disappears without RELEASE.
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    f.generations.erase(20);motion_pre();CHECK(held.empty());f.generations[20]=10;
    // A failed read during a refresh does not lose responsibility for the one final RELEASE.
    slot(1,0,17,0.f);CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    auto& memory=f.records.at({20,"DynamicAggro",false});auto old=memory;memory.resize(20);
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && r.held);
    memory=old;CHECK(call(7,20,300,RELEASE,r)==KILN_OK && !id(1));
    // A lost receipt can mean that Gate applied the write. The next Pre must not clear a replacement.
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    static uint64_t lost;lost=f.writes.size()+3;
    f.gate.result=[](uint64_t ticket,KilnGateResult* out)->KilnResult{
        return ticket==lost ? KILN_ERR_NOT_FOUND : receipt(ticket,out);
    };
    CHECK(call(7,20,300,RELEASE,r)==KILN_ERR_UNAVAILABLE && !id(1));
    f.gate.result=result;slot(1,300,19,25.f);motion_pre();CHECK(id(1)==300 && held.empty());
    // A door can have a live incarnation without a template. A gain in a threat pool is the game's,
    // even when decay or a prior partial RELEASE leaves aggro below 100.
    for (auto mode : {HOLD,RELEASE}) {
        slot(1,0,17,0.f);put(32+24,uint64_t{8});
        CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
        put(32+24,uint64_t{9});put(32+8,40.f);
        CHECK(call(7,20,300,mode,r)==KILN_OK && !r.held && !r.changed && id(1)==300 && aggro(1)==40.f);
        call(7,20,300,RELEASE,r);
    }
    slot(1,0,17,0.f);no_template=300;
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held && id(1)==300);no_template=0;
    call(7,20,300,RELEASE,r);
    CHECK(call(7,20,300,HOLD,r)==KILN_OK && r.held);
    f.fail_write=static_cast<int>(f.writes.size())+2;
    CHECK(call(7,20,300,RELEASE,r)==KILN_ERR_UNAVAILABLE && r.held && aggro(1)==0.f);
    f.fail_write=-1;put(32+8,25.f);motion_pre();CHECK(id(1)==300 && aggro(1)==25.f && held.empty());
    // Retirement changes who can finish a release, even mid-receipt. Retain the observed zero
    // or a cleared id so that the orphan retry cannot erase a later game entry.
    for (auto n : {2,3}) {
        slot(1,0,17,0.f);CHECK(call(15,20,300,HOLD,r)==KILN_OK && r.held);
        lost=f.writes.size()+n;
        f.gate.result=[](uint64_t ticket,KilnGateResult* out)->KilnResult{
            if(ticket!=lost)return receipt(ticket,out);
            retired(15,nullptr);return KILN_ERR_NOT_FOUND;
        };
        CHECK(call(15,20,300,RELEASE,r)==KILN_ERR_UNAVAILABLE && aggro(1)==0.f && id(1)==(n==2?300u:0u));
        f.gate.result=result;slot(1,300,19,25.f);motion_pre();
        CHECK(id(1)==300 && aggro(1)==25.f && held.empty());
    }
    // without Alarmed, or with a field of another width, nothing can be written
    auto& values=f.types.at("keen::ecs::AggroTargetState")->values;auto saved=values;
    std::erase_if(values,[](const auto& v){return v.first=="Alarmed";});const auto kept=f.writes.size();
    CHECK(aggro_hold_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && r.reason.len && f.writes.size()==kept);
    values=saved;
    const auto width=f.types.at("u8")->bytes;f.types.at("u8")->bytes=2;
    CHECK(aggro_hold_ready_api(&reason)==KILN_ERR_UNAVAILABLE && reason.len);
    CHECK(call(7,20,300,HOLD,r)==KILN_ERR_UNAVAILABLE && f.writes.size()==kept);
    f.types.at("u8")->bytes=width;
    CHECK(aggro_hold_ready_api(&reason)==KILN_OK);
}
}
int main(){Fixture f;KilnApi core{};boot(f,core);snapshot(f);commands(f);calm(f);rouse(f);aggro(f);std::printf("kiln.creatures motion: %d checks, %d failed\n",checks,failures);return failures?1:0;}
