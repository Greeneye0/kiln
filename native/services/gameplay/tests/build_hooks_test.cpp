// SPDX-License-Identifier: MIT
// Real building observers and zone table against kiln.gate.functions; never execute Windows/game code.
#include "../hooks.cpp"
#include "../zones.cpp"
#include "services/game_functions_link.h"
#include <cstdio>
#include <map>
#include <set>
#include <thread>
#include <vector>
namespace kg {
const KilnApi* g_api; KilnOwner g_owner=1; Layout L; Fns fn; Features F; EventIds H; Stats S; uint64_t g_step;
void logf(int,const char*,...) {}
bool hooks_watch_no_world(bool) { return false; }  // gameplay.cpp's UI-tick watch: none here (a server)
bool has_subscribers(uint32_t) { return true; }
bool entity_position(KilnEntity,KilnVec3*) { return false; }
bool seh_call(void(*f)(void*),void* ctx,unsigned long*) { f(ctx); return true; }
bool dispatch(KilnGameplayEvent*) { return false; }
// kiln.gameplay.protect's object table (protect.cpp): no protected object in these cases
uint32_t object_check(KilnEntity,KilnEntity,uint32_t,uint32_t) { return 0; }
}
namespace gf = kiln::gate::functions;
static int installs, calls, fail_at, failures, checks, mid_fail_at; static uint32_t ready=2;
using DestroyFn = decltype(KilnGameFuncSubDesc::destroy_user);
struct EntrySub { uint32_t func_id; uint32_t phase; KilnGameFuncFn fn; void* user; DestroyFn destroy; };
struct TapSub { uint32_t func_id; uint32_t tap_index; uintptr_t target; KilnGameTapFn fn; void* user; DestroyFn destroy; std::string label; };
static std::vector<EntrySub> entry_subs;
static std::vector<TapSub> mids;
static std::set<uint32_t> installed_funcs;
static std::map<uint32_t, uintptr_t> func_addrs;
static std::map<std::pair<uint32_t, uint32_t>, uintptr_t> tap_addrs;
static uint8_t original(uint8_t*,void*,uint32_t) { ++calls; return 7; }
static uint8_t original_prop(uint8_t*,void*,uint32_t) { ++calls; return 7; }
constexpr uintptr_t kBody=0x1400a1784, kFalse=0x1400a1a9d, kDone=0x1400a1a76, kDoneFalse=0x1400a1a9f;
#define CHECK(x) do { ++checks; if(!(x)) { ++failures; std::printf("FAIL %d: %s\n",__LINE__,#x); } } while(0)
static bool nested=false, retry_failure=false;
// kiln.gameplay's order pins: before gameFunctions it put them on its own links (demand_hooks.cpp make_order); now the
// catalog carries them, and the multiplexer link of every function or tap it subscribes to gets them
// (core/src/services/game_functions_link.h; the service installs that link with exactly this order).
static const kiln::gate::functions_schema::FuncDesc* desc_of(uint32_t stable_id) {
    for (uint32_t i = 0; i < kiln::gate::functions_schema::kFunctionCount; ++i)
        if (kiln::gate::functions_schema::kFunctions[i].stable_id == stable_id) return &kiln::gate::functions_schema::kFunctions[i];
    return nullptr;
}
static bool gameplay_pins(const kiln::hooks::chain::Order& o) {
    return o.priority == 0 && o.before == "kiln.set,kiln.shroudforge,kiln.npcai" && o.after == "kiln.creatures,kiln.build,kiln.rules";
}
static int pinned_entries, pinned_taps;

static void dispatch_entry(uint32_t func_id, KilnCallFrame& f) {
    KilnGameFuncCall call{};
    call.size = sizeof(call);
    call.func_id = func_id;
    call.frame = &f;
    for (auto& s : entry_subs) {
        if (s.func_id == func_id && s.phase == KILN_GF_PHASE_BEFORE) {
            s.fn(&call, s.user);
            if (call.flags & KILN_GF_CALL_CANCELLED) break;
        }
    }
    if (!(call.flags & KILN_GF_CALL_CANCELLED)) {
        CHECK(f.gpr[2]==123); CHECK(f.gpr[3]==456);
        ++calls;
        if (nested) {
            nested = false;
            KilnCallFrame inner = f;
            dispatch_entry(gf::gameplay::placeBlueprint::kStableId, inner);
        }
        f.rax = 7;
    }
    for (auto& s : entry_subs) {
        if (s.func_id == func_id && s.phase == KILN_GF_PHASE_AFTER) s.fn(&call, s.user);
    }
}

static void cleanup_subs() {
    for (auto& s : entry_subs) if (s.destroy && s.user) s.destroy(s.user);
    for (auto& m : mids) if (m.destroy && m.user) m.destroy(m.user);
    entry_subs.clear();
    mids.clear();
}

int main(int argc,char** argv) {
    const std::string mode=argc>1 ? argv[1] : "normal";
    KilnHooksApi hooks{}; hooks.header={sizeof hooks,2};
    hooks.typed_install_ready=[]()->uint32_t { return ready; };
    KilnGateFunctionsApi gfa{}; gfa.header={sizeof gfa, KILN_GATE_FUNCTIONS_VERSION};
    gfa.info=[](uint32_t id, KilnGameFuncInfo* out)->KilnResult {
        auto it = func_addrs.find(id);
        if (it == func_addrs.end() || !it->second) return KILN_ERR_NOT_FOUND;
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = it->second;
        return KILN_OK;
    };
    gfa.tap_info=[](uint32_t id, uint32_t idx, KilnGameFuncTapInfo* out)->KilnResult {
        auto it = tap_addrs.find({id, idx});
        if (it == tap_addrs.end() || !it->second) return KILN_ERR_NOT_FOUND;
        out->state = KILN_GF_STATE_RESOLVED;
        out->address = it->second;
        return KILN_OK;
    };
    gfa.subscribe=[](KilnOwner, const KilnGameFuncSubDesc* desc, KilnGameFuncFn fn, void* user, KilnHandle* out)->KilnResult {
        CHECK(desc->func_id != gf::gameplay::placeProp::kStableId);  // never entry-hook PlaceProp
        const auto* fd = desc_of(desc->func_id);
        CHECK(fd && gameplay_pins(kiln::gate::game_functions::entry_link_order(*fd)));
        CHECK(fd && kiln::gate::game_functions::entry_link_order(*fd).label == fd->id);
        ++pinned_entries;
        if (desc->phase == KILN_GF_PHASE_BEFORE) {
            ++installs;
            if (retry_failure && installs >= fail_at) return KILN_HOOKS_ERR_UNCHECKED;
            if (installs == fail_at) return KILN_ERR_UNAVAILABLE;
            installed_funcs.insert(desc->func_id);
        }
        entry_subs.push_back({desc->func_id, desc->phase, fn, user, desc->destroy_user});
        *out = entry_subs.size();
        return KILN_OK;
    };
    gfa.subscribe_tap=[](KilnOwner, const KilnGameFuncTapDesc* desc, KilnGameTapFn fn, void* user, KilnHandle* out)->KilnResult {
        const uintptr_t target = tap_addrs[{desc->func_id, desc->tap_index}];
        CHECK(target != reinterpret_cast<uintptr_t>(&original_prop) && target != kFalse);
        const auto* fd = desc_of(desc->func_id);
        CHECK(fd && gameplay_pins(kiln::gate::game_functions::tap_link_order(*fd, desc->tap_index)));
        ++pinned_taps;
        if (mid_fail_at && static_cast<int>(mids.size()) + 1 == mid_fail_at) return KILN_ERR_UNAVAILABLE;
        mids.push_back({desc->func_id, desc->tap_index, target, fn, user, desc->destroy_user, std::string(kg::sv(desc->label))});
        *out = 1000 + mids.size();
        return KILN_OK;
    };

    KilnApi api{}; api.size=sizeof api;
    static const KilnHooksApi* htable; htable=&hooks;
    static const KilnGateFunctionsApi* gtable; gtable=&gfa;
    api.service=[](KilnStr s,uint32_t)->const void* {
        if (std::string_view(s.ptr,s.len)=="kiln.hooks") return htable;
        if (std::string_view(s.ptr,s.len)==KILN_GATE_FUNCTIONS_SERVICE) return gtable;
        return nullptr;
    };
    kg::g_api=&api; kg::F.build=true; kg::L.op_player=40; kg::L.job_storage=8;
    kg::L.op_buildings=16; kg::L.op_layer=32; kg::L.dismantle_key=24;
    kg::build_storage=0x4000;
    static int lookup_calls=0;
    static bool invalid_lookup=false;
    static uint32_t cells[]={100,20,50,104,22,54};
    gfa.call=[](KilnOwner o,uint32_t fid,KilnCallFrame* f)->KilnResult {
        ++lookup_calls;
        CHECK(o==1 && fid==gf::gameplay::lookupBuildingBlock::kStableId);
        CHECK(f->gpr[1]==0x1230 && f->gpr[2]==1 && f->gpr[3]==0x1020304050607080ull);
        auto* out=reinterpret_cast<uint8_t*>(f->gpr[0]);
        std::memcpy(out,&f->gpr[3],8);
        std::memcpy(out+16,cells,sizeof cells);
        f->rax=invalid_lookup ? 0 : 1;
        return KILN_OK;
    };
    gf::bind(&gfa);
    namespace pp = gf::gameplay::placeProp;
    func_addrs[gf::gameplay::placeBlueprint::kStableId] = reinterpret_cast<uintptr_t>(&original);
    func_addrs[pp::kStableId] = reinterpret_cast<uintptr_t>(&original_prop);
    func_addrs[gf::gameplay::dismantleBlock::kStableId] = reinterpret_cast<uintptr_t>(&original);
    func_addrs[gf::gameplay::dismantleBlock2::kStableId] = reinterpret_cast<uintptr_t>(&original);
    func_addrs[gf::gameplay::pickUpProp::kStableId] = reinterpret_cast<uintptr_t>(&original);
    tap_addrs[{pp::kStableId, pp::tap_body::kTapIndex}] = kBody;
    tap_addrs[{pp::kStableId, pp::tap_done::kTapIndex}] = kDone;
    tap_addrs[{pp::kStableId, pp::tap_doneFalse::kTapIndex}] = kDoneFalse;
    kg::fn.place_prop_false = kFalse;
    if(mode=="precheck") func_addrs[gf::gameplay::pickUpProp::kStableId] = 0;
    if(mode=="missing-body") tap_addrs[{pp::kStableId, pp::tap_body::kTapIndex}] = 0;
    if(mode=="missing-false") kg::fn.place_prop_false = 0;
    if(mode=="missing-done") tap_addrs[{pp::kStableId, pp::tap_done::kTapIndex}] = 0;
    if(mode=="missing-done-false") tap_addrs[{pp::kStableId, pp::tap_doneFalse::kTapIndex}] = 0;
    kg::hooks_install(); CHECK(installs==0);
    CHECK(original_prop(nullptr,nullptr,1)==7);
    calls=0;
    if(mode=="failure" || mode=="retry") fail_at=3;
    if(mode=="midfail") mid_fail_at=3;  // PlaceProp's body site refused: the group is refused, its result sites stay inert
    retry_failure=mode=="retry";
    ready=mode=="immediate" ? 2 : 0;
    std::thread a([] { kg::build_request(11); }), b([] { kg::build_request(22); }); a.join(); b.join();
    KilnGameplayZone zone{}; zone.size=sizeof zone; zone.shape=KILN_GAMEPLAY_ZONE_SPHERE; zone.radius=10;
    uint64_t allowed=0; zone.allowed_steam_ids=&allowed; uint32_t id=0;
    if(mode=="zones") {
        zone.deny=KILN_GAMEPLAY_DENY_BUILD;
        CHECK(kg::zone_add(11,&zone,&id)==KILN_ERR_UNAVAILABLE); CHECK(id==0); CHECK(kg::zone_count()==0);
        zone.deny=KILN_GAMEPLAY_DENY_INTERACT; CHECK(kg::zone_add(11,&zone,&id)==KILN_OK);
        zone.deny=KILN_GAMEPLAY_DENY_BREAK;
        CHECK(kg::zone_update(id,&zone)==KILN_ERR_UNAVAILABLE); CHECK(!kg::zones_any(KILN_GAMEPLAY_DENY_BREAK));
    }
    if(ready==0) { CHECK(installs==0); CHECK(!kg::build_installed()); kg::hooks_poll(); CHECK(installs==0); }
    if(mode=="hosted") { kg::hooks_poll(); CHECK(installs==0); }
    ready=1;
    for(int i=0;i<(retry_failure ? 4 : 3);++i) kg::hooks_poll();
    if(mode=="precheck" || mode.rfind("missing-",0)==0) { CHECK(installs==0); CHECK(mids.empty()); CHECK(!kg::build_installed()); CHECK(kg::build_state()==3); }
    else if(mid_fail_at) {
        CHECK(installs==1); CHECK(mids.size()==2); CHECK(!kg::build_installed()); CHECK(kg::build_state()==3); CHECK(kg::build_mask()==1);
        CHECK(kg::build_reason().find("gameplay/PlaceProp")!=std::string::npos);
        KilnRegisters r{}; r.rsp=0x5000; r.rax=1; mids[0].fn(&r,0,mids[0].user); mids[1].fn(&r,0,mids[1].user); CHECK(kg::g_recs.empty());
    }
    else if(fail_at) {
        // the third entry hook is DismantleBlock2's (PlaceProp, the second target, is its 3 taps)
        CHECK(installs==(retry_failure ? 5 : 3)); CHECK(!kg::build_installed()); CHECK(kg::build_state()==(retry_failure ? 2u : 3u)); CHECK(kg::build_mask()==7);
        CHECK(mids.size()==3);
        KilnCallFrame invalid{}; invalid.gpr[2]=123; invalid.gpr[3]=456;
        dispatch_entry(gf::gameplay::placeBlueprint::kStableId, invalid);
        CHECK(calls==1); CHECK(kg::g_recs.empty());  // partial install passes through without recording
        if(retry_failure) CHECK(kg::build_reason().find("three attempts")!=std::string::npos);
    } else {
        CHECK(installs==4); CHECK(kg::build_installed()); CHECK(kg::build_state()==1); CHECK(kg::build_mask()==31);
        // Every entry hook pair must subscribe after before before so an in-flight call cannot push TLS without after.
        CHECK(entry_subs.size()==8);
        for (size_t i = 0; i < entry_subs.size(); i += 2) {
            CHECK(entry_subs[i].func_id == entry_subs[i + 1].func_id);
            CHECK(entry_subs[i].phase == KILN_GF_PHASE_AFTER && entry_subs[i + 1].phase == KILN_GF_PHASE_BEFORE);
        }
        CHECK(mids.size()==3);
        CHECK(pinned_entries==8 && pinned_taps==3);  // every subscription above was checked for kiln.gameplay's pins
        CHECK(mids[0].target==kDoneFalse && mids[1].target==kDone && mids[2].target==kBody);  // the body last
        CHECK(mids[0].label=="gameplay/PlacePropDoneFalse" && mids[1].label=="gameplay/PlacePropDone" && mids[2].label=="gameplay/PlacePropBody");
        uintptr_t job[]{0,0x4000}, context=reinterpret_cast<uintptr_t>(job);
        uintptr_t op_words[]{reinterpret_cast<uintptr_t>(&context),0,0x1230,0,1,7};
        auto* op=reinterpret_cast<uint8_t*>(op_words);
        alignas(uint64_t) uint8_t arg[64]{};
        const uint64_t key=0x1020304050607080ull;
        std::memcpy(arg+24,&key,sizeof key);
        const uint32_t ids[] = {gf::gameplay::placeBlueprint::kStableId, gf::gameplay::dismantleBlock::kStableId,
                                gf::gameplay::dismantleBlock2::kStableId, gf::gameplay::pickUpProp::kStableId};
        for(uint32_t fid : ids) {
            KilnCallFrame f{}; f.gpr[0]=reinterpret_cast<uintptr_t>(op); f.gpr[1]=reinterpret_cast<uintptr_t>(arg); f.gpr[2]=123; f.gpr[3]=456;
            dispatch_entry(fid, f); CHECK(f.rax==7);
        }
        CHECK(calls==4); CHECK(kg::g_recs.size()==4);
        CHECK(lookup_calls==1);
        CHECK(kg::g_recs[2].pos.x==51 && kg::g_recs[2].pos.y==10.5 && kg::g_recs[2].pos.z==26);
        // Once per server placement, even for two identical operations. Ignore prediction in either order.
        KilnCallFrame stroke{}; stroke.gpr[0]=reinterpret_cast<uintptr_t>(op); stroke.gpr[1]=reinterpret_cast<uintptr_t>(arg);
        stroke.gpr[2]=123; stroke.gpr[3]=456;
        for (uintptr_t storage : {0x8000,0x4000,0x4000,0x8000}) {
            job[1]=storage;
            dispatch_entry(ids[0],stroke);
            CHECK(stroke.rax==7);
        }
        CHECK(calls==8 && kg::g_recs.size()==6);
        job[1]=0x4000; kg::g_recs.resize(4); calls=4;
        // an allowed prop placement: the body opens the call, the success site (al = 1) records it with the result
        const float at[3]={1.5f,2.5f,3.5f}; std::memcpy(arg+0x10,at,sizeof at);
        auto prop=[&](uintptr_t rsp,uintptr_t result_site,uint8_t al) {
            KilnRegisters r{}; r.rcx=reinterpret_cast<uintptr_t>(op); r.rdx=reinterpret_cast<uintptr_t>(arg); r.r8=0x100000000ull|42; r.rsp=rsp;
            r.rip=kBody; mids[2].fn(&r,0,mids[2].user);
            const uintptr_t resumed=r.rip;
            KilnRegisters d{}; d.rsp=rsp; d.rax=0xAB00|al; d.rip=result_site;
            auto& site = mids[result_site==kDone ? 1 : 0];
            site.fn(&d,0,site.user);
            return resumed;
        };
        CHECK(prop(0x7000,kDone,1)==kBody); CHECK(kg::g_recs.size()==5);
        // 26430625 / 26430253: success passes both result sites, the second in the shared epilogue. Only one event.
        { KilnRegisters d{}; d.rsp=0x7000; d.rax=1; mids[0].fn(&d,0,mids[0].user); CHECK(kg::g_recs.size()==5); }
        CHECK(kg::g_recs.back().op==KILN_GAMEPLAY_BUILD_PLACE_PROP && kg::g_recs.back().result==1 && kg::g_recs.back().id==42);
        CHECK(kg::g_recs.back().pos.x==1.5 && kg::g_recs.back().pos.y==2.5 && kg::g_recs.back().pos.z==3.5);
        CHECK(prop(0x7000,kDoneFalse,0)==kBody); CHECK(kg::g_recs.size()==6); CHECK(kg::g_recs.back().result==0);
        { KilnRegisters d{}; d.rsp=0x7000; d.rax=1; mids[1].fn(&d,0,mids[1].user); CHECK(kg::g_recs.size()==6); }  // no body: nothing
        // a nested call on the same thread (a lower rsp) pairs with its own result site
        { KilnRegisters r{}; r.rcx=reinterpret_cast<uintptr_t>(op); r.rdx=reinterpret_cast<uintptr_t>(arg); r.r8=1; r.rsp=0x9000; mids[2].fn(&r,0,mids[2].user);
          CHECK(prop(0x8000,kDone,1)==kBody); CHECK(kg::g_recs.size()==7);
          KilnRegisters d{}; d.rsp=0x9000; d.rax=0; mids[0].fn(&d,0,mids[0].user); CHECK(kg::g_recs.size()==8); CHECK(kg::g_recs.back().id==1); }
        nested=true; KilnCallFrame f{}; f.gpr[0]=reinterpret_cast<uintptr_t>(op); f.gpr[1]=reinterpret_cast<uintptr_t>(arg); f.gpr[2]=123; f.gpr[3]=456;
        dispatch_entry(gf::gameplay::dismantleBlock::kStableId, f); CHECK(calls==6);
        kg::g_recs.clear(); calls=0;
        zone.deny=KILN_GAMEPLAY_DENY_BUILD|KILN_GAMEPLAY_DENY_BREAK;
        CHECK(kg::zone_add(11,&zone,&id)==KILN_OK);
        std::memcpy(arg+24,&key,sizeof key); // the prop pose reused the argument buffer
        // The middle of the map is protected. This block is far away, despite the payload's zero prefix.
        dispatch_entry(ids[2],stroke);
        CHECK(calls==1 && stroke.rax==7 && kg::g_recs.size()==1 && kg::g_recs.back().zone==0);
        // A protected corner also denies a break when the centre lies outside.
        cells[0]=18; cells[1]=0; cells[2]=0; cells[3]=26; cells[4]=2; cells[5]=2;
        dispatch_entry(ids[2],stroke);
        CHECK(calls==1 && stroke.rax==0 && kg::g_recs.size()==2 && kg::g_recs.back().zone==id && kg::g_recs.back().pos.x==11);
        invalid_lookup=true;
        dispatch_entry(ids[2],stroke);
        CHECK(calls==1 && stroke.rax==0 && kg::g_recs.size()==2);
        invalid_lookup=false;
        kg::g_recs.clear(); calls=0;
        for(uint32_t fid : ids) { KilnCallFrame df{}; df.gpr[0]=reinterpret_cast<uintptr_t>(op); df.gpr[1]=reinterpret_cast<uintptr_t>(arg); df.gpr[2]=123;
            dispatch_entry(fid, df); CHECK(df.rax==0); }
        CHECK(calls==0); CHECK(kg::g_recs.size()==4); // all four deny paths cancel original
        // Box and cylinder intersections include a shared face. Ranked exceptions must cover
        // the entire operation, even if a smaller permission zone covers its centre.
        const auto blocked = [](KilnVec3 lo,KilnVec3 hi) {
            return kg::zone_check_box(7,lo,hi,KILN_GAMEPLAY_DENY_BREAK);
        };
        KilnGameplayZone area=zone;
        area.shape=KILN_GAMEPLAY_ZONE_CYLINDER;
        area.min.y=3; area.max.y=6;
        CHECK(kg::zone_update(id,&area)==KILN_OK);
        CHECK(blocked({10,2,0},{12,3,2})==id);
        CHECK(blocked({0,1,0},{1,2,1})==0);
        area.shape=KILN_GAMEPLAY_ZONE_BOX;
        area.flags=KILN_GAMEPLAY_ZONE_SMALLEST_WINS;
        area.min={1,1,1}; area.max={20,20,20};
        CHECK(kg::zone_update(id,&area)==KILN_OK);
        CHECK(blocked({0,1,0},{1,2,1})==id);
        CHECK(blocked({0,0,0},{0.5,1,1})==0);
        auto cover=area;
        cover.min={2,2,2}; cover.max={6,6,6}; cover.deny=0;
        uint32_t coverId=0;
        CHECK(kg::zone_add(11,&cover,&coverId)==KILN_OK);
        CHECK(blocked({2,2,2},{6,6,6})==0);
        CHECK(blocked({1,2,2},{6,6,6})==id);
        CHECK(kg::zone_remove(coverId)==KILN_OK);
        CHECK(kg::zone_update(id,&zone)==KILN_OK);
        // PlaceProp denied: the body resumes at the function's own return false and records the refusal; its exit's
        // result site then finds no open call
        std::memset(arg+0x10,0,12);
        kg::t_prop.enter(0x7000,7,99,KilnVec3{});
        CHECK(prop(0x7000,kDoneFalse,0)==kFalse); CHECK(kg::g_recs.size()==5);
        CHECK(kg::t_prop.depth()==0);
        CHECK(kg::g_recs.back().op==KILN_GAMEPLAY_BUILD_PLACE_PROP && kg::g_recs.back().result==-1 && kg::g_recs.back().zone==id);
        if(mode=="zones") { CHECK(kg::zone_update(id,&zone)==KILN_OK); CHECK(kg::zones_any(KILN_GAMEPLAY_DENY_BREAK)); }
    }
    CHECK(!kg::build_reason().empty());
    const auto before=installs; kg::build_request(33); kg::hooks_poll(); CHECK(installs==before);
    kg::zones_retire();
    cleanup_subs();
    std::printf("build_hooks_test %s: %d checks, %d failures\n",mode.c_str(),checks,failures); return failures ? 1 : 0;
}
