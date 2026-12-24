// SPDX-License-Identifier: MIT
// Exercise the real service entry/ready/shutdown and presentation installer together. The other native
// packages and host are recording fakes: no game is launched and no executable memory is patched.
#include "../tools.cpp"
#include "component_types_fixture.h"
#include "game_functions/tools.g.h"
#include "game_functions/ui.g.h"
#include "game_functions/world.g.h"
#include "services/kiln_client.h"
#include "services/kiln_world.h"
#include "../../../core/src/gate_functions_schema.g.h"
#include <algorithm>
#include <cstdlib>
#include <iostream>
#include <map>
#include <string>
#include <vector>

static unsigned checks;
#define CHECK(x) do {++checks;if(!(x)){std::cerr<<__LINE__<<": " #x "\n";std::exit(1);}}while(false)
namespace fixture {
constexpr KilnOwner parent=66,child=88;
std::vector<std::string> events;
std::map<std::string,uintptr_t> addresses;
std::map<uintptr_t,std::vector<uint8_t>> originals;
KilnHooksApi hooks{};
KilnCapsApi cap_api{};
struct Row {uint32_t state,reason; std::string text;};
std::map<std::string,Row> rows;
KilnResult KILN_CALL capture(KilnOwner,KilnStr name,uint32_t state,uint32_t reason,KilnStr text) {
    rows[std::string(name.ptr,name.len)]={state,reason,std::string(text.ptr,text.len)};
    return KILN_OK;
}
KilnResult KILN_CALL find_cap(KilnStr name,KilnCapRow* out) {
    if(!out||out->size<sizeof *out)return KILN_ERR_INVALID_ARGUMENT;
    const auto i=rows.find(std::string(name.ptr,name.len));
    if(i==rows.end())return KILN_ERR_NOT_FOUND;
    out->state=i->second.state;out->reason=i->second.reason;out->flags=0;
    out->name={i->first.data(),i->first.size()};
    out->text={i->second.text.data(),i->second.text.size()};
    out->source={"fixture",7};
    return KILN_OK;
}
KilnGateFunctionsApi gf_api{};
KilnClientApi client{};
KilnWorldApi world_service{};
struct GfTrackedSub { KilnHandle h; void* user; KilnGameFuncDestroyFn destroy_user; };
std::vector<GfTrackedSub> gf_subs;
std::vector<std::pair<std::string,uint32_t>> gf_sub_phases;
KilnHandle gf_next_h = 1;
uint64_t KILN_CALL world_session(uint32_t){return 0;}
KilnResult KILN_CALL entity_open(KilnOwner,uint64_t,uint32_t,uint64_t,KilnEntity,KilnObjectRef*){return KILN_ERR_UNAVAILABLE;}
KilnResult KILN_CALL snapshot(KilnOwner,const KilnObjectRef*,uint32_t,void*,uint32_t,uint32_t*){return KILN_ERR_UNAVAILABLE;}
bool drained=false,observer_tick=false,observer_world=false;
constexpr char sha_26430625[]="5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77";
constexpr char sha_27410447[]="189a2b130a91ebcd87a5735c48e54ec6f6e29f8c91db6d49c3fece672add8478";
const char* reported_sha=sha_26430625;
bool expanded=false,pres_qualified=true,refuse_tool_hooks=false,offline_build=false,hooks_off=false,carve_stopped=false,ready_add_only=false;
unsigned hook_retirements=0,owner_retirements=0;
std::string text(KilnStr s) {return {s.ptr,s.len};}
void record(const char* s) {events.emplace_back(s);}
void bytes(const char* name,uintptr_t address,const char* pattern) {
    addresses[name]=address;auto& out=originals[address];
    for(const char* p=pattern;*p;) {
        if(*p==' '){++p;continue;}
        out.push_back(*p=='?'?0:uint8_t(std::strtoul(std::string(p,2).c_str(),nullptr,16)));p+=2;
    }
}
KilnResult KILN_CALL build(KilnBuildInfo* out) {
    if(offline_build)return KILN_ERR_UNAVAILABLE;
    *out={};out->size=sizeof *out;out->side=KILN_SIDE_CLIENT;out->verified=1;out->hooks_enabled=hooks_off?0:1;
    std::strcpy(out->exe_sha256,reported_sha);return KILN_OK;
}
const void* KILN_CALL service(KilnStr name,uint32_t) {
    const auto s=text(name);
    if(s==KILN_HOOKS_SERVICE)return &hooks;
    if(s==KILN_CAPS_SERVICE)return &cap_api;
    if(s==KILN_GATE_FUNCTIONS_SERVICE)return &gf_api;
    if(s==KILN_CLIENT_SERVICE)return &client;
    if(s==KILN_WORLD_SERVICE)return &world_service;
    return component_fixture::service(name);
}
KilnResult KILN_CALL symbol(KilnStr name,uintptr_t* out) {
    const auto i=addresses.find(text(name));if(i==addresses.end())return KILN_ERR_NOT_FOUND;*out=i->second;return KILN_OK;
}
bool fail_call_read=false;
unsigned proof_reads=0;
KilnResult KILN_CALL read_original(uintptr_t address,void* out,uint64_t size) {
    if(address==0x80000+21&&size==5) {
        ++proof_reads;
        if(fail_call_read)return KILN_ERR_UNAVAILABLE;
    }
    for(const auto& [base,data]:originals)if(address>=base&&address-base<=data.size()&&size<=data.size()-(address-base)) {
        std::memcpy(out,data.data()+address-base,size);return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}
// The live code state the core reports at an address; ORIGINAL where a scenario names none (kiln#265: another module's detour).
std::map<uintptr_t,uint32_t> live_state;
KilnResult KILN_CALL code_state(uintptr_t address,uint64_t,uint32_t* state,uint64_t* generation) {
    const auto i=live_state.find(address);*state=i==live_state.end()?KILN_CODE_ORIGINAL:i->second;*generation=1;return KILN_OK;
}
KilnOwner KILN_CALL owner_create(KilnStr name) {CHECK(text(name)=="kiln.tools.presentation");record("presentation child");return child;}
KilnResult KILN_CALL retiring(KilnOwner owner,KilnOwnerRetiringFn,void*,KilnHandle* out) {CHECK(owner==child);*out=99;record("retiring subscription");return KILN_OK;}
std::vector<uintptr_t> hooked; // every address a Kiln hook patches (a raw link's or a mid link's jump)
const char* func_symbol(uint32_t id) {
    namespace gf = kiln::gate::functions;
    if(id==gf::tools::terrainConfigLookup::kStableId)return "tools/TerrainConfigLookup";
    if(id==gf::tools::materialPreview::kStableId)return "tools/MaterialPreview";
    if(id==gf::tools::rootIdentity::kStableId)return "tools/RootIdentity";
    if(id==gf::tools::materialSelector::kStableId)return "tools/MaterialSelector";
    if(id==gf::tools::brushQueryFrame::kStableId)return "tools/BrushQueryFrame";
    if(id==gf::ui::ammoFinalizer::kStableId)return "ui/AmmoFinalizer";
    if(id==gf::ui::ammoPick::kStableId)return "ui/AmmoPick";
    if(id==gf::world::getComponent::kStableId)return "GetComponent";
    return nullptr;
}
const char* tap_symbol(uint32_t id,uint32_t tap) {
    namespace gf = kiln::gate::functions;
    if(id==gf::tools::materialSelector::kStableId) {
        if(tap==gf::tools::materialSelector::tap_body::kTapIndex)return "tools/MaterialSelectorBody";
        if(tap==gf::tools::materialSelector::tap_done::kTapIndex)return "tools/MaterialSelectorDone";
    }
    if(id==gf::tools::brushQueryFrame::kStableId && tap==gf::tools::brushQueryFrame::tap_queryFrame::kTapIndex)
        return "tools/BrushQueryFrame";
    return nullptr;
}
// Another service's capability is held for the whole run (A2 C1): the core reports every entry the catalog gates by a
// held capability UNAVAILABLE (game_functions_core.cpp compute_func_state). Tools' hooks are gated by tools' own
// features, as on the base (tools/RootIdentity under qualified/tools.presentation), so content's hold changes nothing here.
const std::vector<std::string> held={"content.shown_self"};
bool held_entry(uint32_t id) {
    for(const auto& f:kiln::gate::functions_schema::kFunctions)
        if(f.stable_id==id)return f.capability&&*f.capability&&std::find(held.begin(),held.end(),f.capability)!=held.end();
    return false;
}
KilnResult KILN_CALL gf_info(uint32_t id,KilnGameFuncInfo* out) {
    if(!out)return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out,0,sizeof *out);out->size=sizeof *out;out->stable_id=id;
    if(held_entry(id)){out->state=KILN_GF_STATE_UNAVAILABLE;return KILN_OK;}
    const char* sym=func_symbol(id);
    if(sym) {
        const auto i=addresses.find(sym);
        if(i!=addresses.end()){out->state=KILN_GF_STATE_RESOLVED;out->address=i->second;return KILN_OK;}
    }
    out->state=KILN_GF_STATE_UNRESOLVED;return KILN_OK;
}
KilnResult KILN_CALL gf_tap_info(uint32_t id,uint32_t tap,KilnGameFuncTapInfo* out) {
    if(!out)return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out,0,sizeof *out);out->size=sizeof *out;out->func_id=id;out->tap_index=tap;
    const char* sym=tap_symbol(id,tap);
    if(sym) {
        const auto i=addresses.find(sym);
        if(i!=addresses.end()){out->state=KILN_GF_STATE_RESOLVED;out->address=i->second;return KILN_OK;}
    }
    out->state=KILN_GF_STATE_UNRESOLVED;return KILN_OK;
}
KilnResult KILN_CALL gf_subscribe(KilnOwner owner,const KilnGameFuncSubDesc* desc,KilnGameFuncFn,void* user,KilnHandle* out) {
    CHECK(owner==child&&desc);
    const char* sym=func_symbol(desc->func_id);CHECK(sym!=nullptr);
    if(refuse_tool_hooks&&(std::strcmp(sym,"tools/TerrainConfigLookup")==0||std::strcmp(sym,"tools/MaterialPreview")==0||
                           std::strcmp(sym,"tools/RootIdentity")==0))return KILN_ERR_UNAVAILABLE;
    const auto i=addresses.find(sym);CHECK(i!=addresses.end());
    if(std::find(hooked.begin(),hooked.end(),i->second)==hooked.end()) {
        hooked.push_back(i->second);
        events.push_back(sym);
    }
    const KilnHandle h=gf_next_h++;
    gf_subs.push_back({h,user,desc->destroy_user});
    gf_sub_phases.emplace_back(sym,desc->phase);
    *out=h;return KILN_OK;
}
KilnResult KILN_CALL gf_subscribe_tap(KilnOwner owner,const KilnGameFuncTapDesc* desc,KilnGameTapFn,void* user,KilnHandle* out) {
    CHECK(owner==child&&desc);
    CHECK(desc->flags&KILN_GF_SUB_CHECKED);
    CHECK(!pres_qualified||(observer_tick&&observer_world));
    const char* sym=tap_symbol(desc->func_id,desc->tap_index);CHECK(sym!=nullptr);
    if(refuse_tool_hooks&&std::strcmp(sym,"tools/BrushQueryFrame")==0)return KILN_ERR_UNAVAILABLE;
    const auto i=addresses.find(sym);CHECK(i!=addresses.end());
    if(std::find(hooked.begin(),hooked.end(),i->second)==hooked.end()) {
        hooked.push_back(i->second);
        events.push_back(sym);
    }
    const KilnHandle h=gf_next_h++;
    gf_subs.push_back({h,user,desc->destroy_user});
    *out=h;return KILN_OK;
}
KilnResult KILN_CALL gf_unsubscribe(KilnHandle h) {
    for(auto it=gf_subs.begin();it!=gf_subs.end();++it) {
        if(it->h==h) {
            if(it->destroy_user)it->destroy_user(it->user);
            gf_subs.erase(it);
            return KILN_OK;
        }
    }
    return KILN_OK;
}
KilnResult KILN_CALL revoke(KilnHandle) {return KILN_OK;}
KilnResult KILN_CALL revoke_hooks(KilnOwner owner) {
    CHECK(drained&&owner==child&&!observer_tick&&!observer_world);
    for(auto id:{KILN_TOOL_HOOK_MATERIAL_LOOKUP,KILN_TOOL_HOOK_SELECTOR_BUILDER,KILN_TOOL_HOOK_PREVIEW,KILN_TOOL_HOOK_BRUSH_PICKER,KILN_TOOL_HOOK_IDENTITY})CHECK(!kiln_tools_hook_installed(id));
    ++hook_retirements;record("presentation hooks retired");return KILN_OK;
}
void KILN_CALL revoke_owner(KilnOwner owner) {CHECK(owner==child&&hook_retirements==1);++owner_retirements;record("presentation owner retired");}
// the core's answers; qualified/tools.presentation and qualified/build.filtered_terrain: client 26430625 and
// client 27410447 qualify them in sigdb/builds/client; intermediate expanded clients do not.
bool KILN_CALL feature(KilnStr name) {
    const auto n=text(name);
    const bool qualified_client=std::strcmp(reported_sha,sha_26430625)==0||std::strcmp(reported_sha,sha_27410447)==0;
    return n=="world.lifecycle"||n=="qualified/ui.ammo.list"||n=="qualified/ui.ammo.pick"||
        ((n=="qualified/tools.presentation"||n=="qualified/build.filtered_terrain")&&qualified_client);
}
KilnResult KILN_CALL constant(KilnStr name,int64_t* out) {
    const std::map<std::string,int64_t> values{{"ui/ammo.group_stride",expanded?0xa20:0x648},{"ui/ammo.group_selected",expanded?0xa00:0x628},
        {"ui/ammo.group_valid",expanded?0xa08:0x630},{"ui/ammo.group_active",expanded?0x46e0:0x2bf8}};
    const auto i=values.find(text(name));if(i==values.end())return KILN_ERR_NOT_FOUND;*out=i->second;return KILN_OK;
}
KilnResult KILN_CALL world(KilnOwner owner,KilnWorldEventFn,void*,KilnHandle* out) {
    CHECK(owner==parent||owner==child);*out=owner==parent?1:3;
    if(owner==child){observer_world=true;record("held world");}return KILN_OK;
}
KilnResult KILN_CALL tick(KilnOwner owner,int32_t phase,KilnTickFn,void*,KilnHandle* out) {CHECK((owner==parent||owner==child)&&phase==KILN_TICK_PRE);*out=2;return KILN_OK;}
KilnResult KILN_CALL unsubscribe(KilnHandle handle) {
    if(handle==3){CHECK(drained);observer_world=false;record("held world stopped");}return KILN_OK;
}
KilnResult KILN_CALL client_tick(KilnOwner owner,int32_t phase,KilnTickFn,void*,KilnHandle* out) {
    CHECK(owner==child&&phase==KILN_TICK_POST&&observer_world);observer_tick=true;*out=4;record("held Post");return KILN_OK;
}
KilnResult KILN_CALL client_unsubscribe(KilnHandle handle) {CHECK(drained&&handle==4);observer_tick=false;record("held Post stopped");return KILN_OK;}
KilnResult KILN_CALL state(KilnClientState* out) {*out={};out->size=sizeof *out;out->side=KILN_SIDE_CLIENT;out->flags=KILN_CLIENT_LIFECYCLE;return KILN_OK;}
bool KILN_CALL client_thread() {return true;}
uintptr_t KILN_CALL client_world() {return 0;}
KilnResult KILN_CALL register_service(KilnOwner owner,KilnStr name,const void*) {CHECK(owner==parent&&(text(name)==KILN_TOOLS_SERVICE||text(name)==KILN_UI_AMMO_SERVICE));return KILN_OK;}
// Building Tools 0.34.0 (src/main.cpp SIG_STOCKS, its "full material list" and "partial area actions") finds
// tools/MaterialSelector by one exact match of its first 35 bytes, then checks bytes at + 0x194, + 0x78f and + 0x867 and
// follows the calls at + 0x705, + 0x721, + 0x876, + 0x89d and + 0xa76 (it redirects the last, the finalizer's). Once,
// 4 s after its DLL loads. True when it would still find all of it with a 5-byte jump at every address Kiln hooked.
bool bt_finds_stocks() {
    constexpr uintptr_t fn=0x40000;constexpr size_t size=0xb3c,signature=35;
    std::vector<uint8_t> image(size,0xcc);
    std::memcpy(image.data(),originals[fn].data(),originals[fn].size());
    const auto& done=originals[0x40a8a];std::memcpy(image.data()+0xa8a,done.data(),done.size());
    struct Check {size_t at;std::vector<uint8_t> bytes;};
    const Check checks[]={{0x194,{0x44,0x8b,0x05}},{0x705,{0xe8}},{0x721,{0xe8}},{0x78f,{0x48,0x8d,0xbe,0xf8,0x2b,0x00,0x00}},
                          {0x867,{0x48,0x69,0xc8,0x48,0x06,0x00,0x00}},{0x876,{0xe8}},{0x89d,{0xe8}},{0xa76,{0xe8}}};
    for(const auto& c:checks)std::memcpy(image.data()+c.at,c.bytes.data(),c.bytes.size());
    const std::vector<uint8_t> before=image;
    for(const uintptr_t t:hooked)if(t>=fn&&t<fn+size)for(size_t i=0;i<5&&t-fn+i<size;++i)image[t-fn+i]=i?0x11:0xe9;
    if(std::memcmp(image.data(),before.data(),signature))return false;
    for(const auto& c:checks)if(std::memcmp(image.data()+c.at,before.data()+c.at,c.bytes.size()==1?5:c.bytes.size()))return false; // a call: E8 + rel32
    return true;
}
size_t position(const char* event) {const auto i=std::find(events.begin(),events.end(),event);CHECK(i!=events.end());return size_t(i-events.begin());}
}
bool kiln_tools_impact_install(const KilnApi*,KilnOwner owner,KilnToolAreaCheck) noexcept {CHECK(owner==fixture::parent);fixture::record("impact");return true;}
void kiln_tools_impact_world(uintptr_t) noexcept {}
bool kiln_tools_impact_close() noexcept {fixture::record("close and drain");return fixture::drained;}
void kiln_tools_impact_uninstall() noexcept {CHECK(fixture::drained);fixture::record("stop impact");}
bool kiln_tools_actions_ready(uint32_t mode) noexcept {return fixture::ready_add_only&&mode==KILN_TOOL_POLICY_ADD;}
bool kiln_tools_actions_faulted() noexcept {return false;}
uint64_t kiln_tools_actions_dispatched() noexcept {return 0;}
uint64_t kiln_tools_actions_refused() noexcept {return 0;}
size_t kiln_tools_gate_flush(const KilnApi*,KilnOwner owner) noexcept {CHECK(owner==fixture::parent);return 0;}
kiln::tools::ActionTrace& kiln_tools_action_trace() noexcept {static kiln::tools::ActionTrace trace;return trace;}
uint32_t kiln_tools_bound_programs() noexcept {return 0;}
bool kiln_tools_bind_programs(KilnOwner,const KilnToolFamilyDef&) noexcept {return true;}
void kiln_tools_unbind_programs(KilnOwner,uint32_t) noexcept {}
bool kiln_tools_build_area_init(const KilnApi*) {fixture::record("area");return true;}
bool kiln_tools_check_build_area(uintptr_t,uint32_t,const double[3],double,bool) {return false;}
void kiln_tools_carve_install(const KilnApi*,KilnOwner owner) {
    fixture::record("carve");
    if(fixture::carve_stopped)fixture::capture(owner,{"build.filtered_terrain",22},KILN_CAP_UNAVAILABLE,KILN_CAP_REASON_POLICY,{"terrain removal hooks are not installed",39});
}
void kiln_tools_carve_uninstall() {CHECK(fixture::drained);fixture::record("stop carve");}
extern "C" bool kiln_tools_payment_install(const KilnApi*,KilnOwner) {fixture::record("payment");return true;}
extern "C" void kiln_tools_payment_uninstall() {CHECK(fixture::drained);fixture::record("stop payment");}
bool kiln_tools_history_install(const KilnApi*,KilnOwner) {fixture::record("history");return true;}
void kiln_tools_history_uninstall() {CHECK(fixture::drained);fixture::record("stop history");}
int main(int argc,char** argv) {
    using namespace fixture;
    // The first argument is an exe sha256 of an expanded-layout client (27410447 is qualified for tools.presentation;
    // intermediate builds are ammo-only), or "-" for client 26430625. The second names a live-code or hook scenario.
    if(argc>1&&std::string(argv[1])!="-") {
        reported_sha=argv[1];
        expanded=std::strcmp(reported_sha,sha_26430625)!=0;
        pres_qualified=std::strcmp(reported_sha,sha_26430625)==0||std::strcmp(reported_sha,sha_27410447)==0;
    }
    const std::string scenario=argc>2?argv[2]:"";
    fail_call_read=scenario=="foreign-call-unreadable";
    refuse_tool_hooks=scenario=="refuse-hooks";
    offline_build=scenario=="offline";
    hooks_off=scenario=="safe-idle";
    carve_stopped=scenario=="carve-stopped";
    const bool ammo_refused=scenario=="foreign-mismatch"||scenario=="unknown"||scenario=="foreign-wrong-target"||fail_call_read;
    if(!scenario.empty())CHECK(!pres_qualified?(scenario=="foreign"||scenario=="foreign-late"||ammo_refused):
        (scenario=="brush-query-foreign"||scenario=="brush-site-foreign"||scenario=="entry-foreign"||scenario=="selector-foreign"||
         scenario=="refuse-hooks"||scenario=="missing-bytes"||scenario=="safe-idle"||scenario=="offline"||scenario=="carve-stopped"));
    bytes("tools/TerrainConfigLookup",0x10000,"4C 8B 51 38 4D 85 D2 74 ?? 45 8B 5A 04 33 C9 4D 85 DB 74 ?? 4D 63 0A 45 33 C0 66 0F 1F 44 00 00 45 85 C9 75 ?? 33 C0 EB ?? 4B 8D 04 0A 49 03 C0 38 10 74 ?? 48 FF C1 49 81 C0 B8 00 00 00");
    bytes("tools/MaterialPreview",0x20000,expanded
        ?"48 89 5C 24 20 4C 89 44 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 D0 F5 FF FF 48 81 EC 30 0B 00 00"
        :"48 89 5C 24 20 4C 89 44 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 B0 F9 FF FF 48 81 EC 50 07 00 00");
    bytes("tools/RootIdentity",0x30000,expanded
        ?"48 89 5C 24 20 56 48 83 EC 20 48 8B F1 48 85 D2 0F 84 ?? ?? ?? ?? 8B 82 DC 05 00 00"
        :"48 89 5C 24 20 56 48 83 EC 20 48 8B F1 48 85 D2 0F 84 ?? ?? ?? ?? 8B 82 D8 05 00 00");
    bytes("tools/MaterialSelector",0x40000,expanded
        ?"48 89 5C 24 08 44 88 44 24 18 48 89 54 24 10 55 56 57 41 54 41 55 41 56 41 57 48 81 EC 90 01 00 00 33 ED 4C 8D B9 10 0A 00 00 48 8B DA 44 8B F5"
        :"48 89 5C 24 08 44 88 44 24 18 48 89 54 24 10 55 56 57 41 54 41 55 41 56 41 57 48 81 EC 90 01 00 00 33 ED 4C 8D B9 38 06 00 00 48 8B DA 44 8B F5");
    addresses["tools/MaterialSelectorBody"]=0x40023; // lea r15,[rcx+0x638] (legacy) or [rcx+0xa10] (expanded)
    bytes("tools/MaterialSelectorDone",0x40a8a,"48 8B 9C 24 D0 01 00 00 48 81 C4 90 01 00 00 41 5F 41 5E 41 5D 41 5C 5F 5E 5D C3");
    bytes("frame prefix",0x50000,expanded
        ?"0F 29 85 10 01 00 00 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 8B 88 C8 00 00 00 48 81 C1 30 AC 00 00 E8 ?? ?? ?? ?? 89 85 84 00 00 00"
        :"0F 29 85 00 01 00 00 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 8B 88 C8 00 00 00 48 81 C1 E0 A7 00 00 E8 ?? ?? ?? ?? 89 45 74");
    addresses["tools/BrushQueryFrame"]=0x50007;
    bytes("tools/BrushQuery",0x60000,"4C 89 44 24 18 48 89 54 24 10 55 53 56 41 54 41 55 41 57 48 8D 6C 24 D1 48 81 EC C8 00 00 00");
    const int32_t relative=0x60000-(0x50007+5);std::memcpy(originals[0x50000].data()+8,&relative,4);
    bytes("ui/AmmoItemLookup",0x80000,"89 4C 24 08 48 83 EC 28 85 C9 74 1B 48 8D 4A 38 48 8D 54 24 30 E8 ?? ?? ?? ?? 48 85 C0 74 08 48 8B 00");
    bytes("ui/AmmoItemMap",0x90000,"48 89 5C 24 08 48 89 7C 24 10 83 79 54 00 4C 8B C9 48 8B 59 10 74 53 44 8B 1A 48 8D 43 FF 48 8B 79 08 49 23 C3");
    const int32_t map_relative=0x90000-(0x80000+26);std::memcpy(originals[0x80000].data()+22,&map_relative,4);
    if(!pres_qualified&&!scenario.empty()&&scenario!="foreign-late") {
        const uint32_t live=scenario=="unknown"?KILN_CODE_UNKNOWN:KILN_CODE_FOREIGN;
        live_state[0x80000]=live_state[0x90000]=live;
        if(scenario=="foreign-mismatch")originals[0x90000][0]^=0xff; // not the map the layout proof reads
        if(scenario=="foreign-wrong-target")originals[0x80000][22]^=1; // both patterns still match, rel32 now misses the map
    }
    if(scenario=="brush-query-foreign")live_state[0x60000]=KILN_CODE_FOREIGN;
    if(scenario=="brush-site-foreign")live_state[0x50000]=KILN_CODE_FOREIGN;
    if(scenario=="entry-foreign")live_state[0x10000]=live_state[0x20000]=live_state[0x30000]=KILN_CODE_FOREIGN;
    if(scenario=="selector-foreign")live_state[0x40a8a]=KILN_CODE_FOREIGN;
    if(scenario=="missing-bytes"){originals[0x20000][0]^=1;originals[0x30000][0]^=1;originals[0x50000][0]^=1;}
    bytes("ui/AmmoFinalizer",0xa0000,"48 89 5C 24 08 48 89 74 24 10 48 89 7C 24 18 55 41 54 41 55 41 56 41 57 48 8B EC 48 83 EC 50 4C 8B 6D 50 49 8B F1 4C 8B 65 58");
    bytes("ui/AmmoPick",0xb0000,"4C 8B D9 41 80 F8 07 0F 83 91 00 00 00 48 8D 0D ?? ?? ?? ?? 41 0F B6 C0 8B 84 81 F0 C1 40 00 48 03 C1 FF E0");
    world_service.header={sizeof world_service,KILN_WORLD_VERSION};world_service.game_world_session=&world_session;world_service.entity_open=&entity_open;world_service.ecs_snapshot=&snapshot;
    addresses["GetComponent"]=0x70000; // Observer resolves this, but callbacks are not executed in this wiring test.
    cap_api.header={sizeof cap_api,KILN_CAPS_VERSION};cap_api.report=&capture;cap_api.find=&find_cap;
    fixture::hooks.header={sizeof fixture::hooks,KILN_HOOKS_VERSION};
    fixture::hooks.read_original=&read_original;fixture::hooks.code_state=&code_state;fixture::hooks.subscribe_owner_retiring=&retiring;
    fixture::hooks.revoke=&revoke;fixture::hooks.revoke_owner=&revoke_hooks;
    fixture::gf_api.header={sizeof fixture::gf_api,KILN_GATE_FUNCTIONS_VERSION};
    fixture::gf_api.info=&gf_info;fixture::gf_api.tap_info=&gf_tap_info;
    fixture::gf_api.subscribe=&gf_subscribe;fixture::gf_api.subscribe_tap=&gf_subscribe_tap;
    fixture::gf_api.unsubscribe=&gf_unsubscribe;
    client.header={sizeof client,KILN_CLIENT_VERSION};client.state=&state;client.subscribe_tick=&client_tick;client.unsubscribe=&client_unsubscribe;
    client.on_client_thread=&client_thread;client.client_world=&client_world;
    KilnApi host{};host.size=sizeof host;host.abi_version=KILN_ABI_VERSION;host.register_service=&register_service;
    host.service=&service;host.build_info=&build;host.symbol=&symbol;host.owner_create=&owner_create;host.owner_revoke=&revoke_owner;
    host.constant=&constant;host.feature=&feature;host.subscribe_world=&fixture::world;host.subscribe_tick=&tick;host.unsubscribe=&unsubscribe;
    KilnPluginInfo info{};CHECK(kiln_plugin_main(&host,fixture::parent,&info)==KILN_OK);CHECK(events.empty());CHECK(info.on_ready&&info.on_unload);
    info.on_ready(nullptr);
    if(scenario=="safe-idle"||scenario=="offline") {
        const uint32_t expected_reason=scenario=="offline"?KILN_CAP_REASON_OFFLINE:KILN_CAP_REASON_POLICY;
        for(const char* name:{"tools.actions.remove","tools.actions.add","tools.actions","tools.build_area","tools.material_lookup",
                              "tools.material_picker","tools.material_snapshot","tools.preview","tools.brush_families","tools.identity"}) {
            CHECK(rows.at(name).state==KILN_CAP_UNAVAILABLE&&rows.at(name).reason==expected_reason);
            CHECK(rows.at(name).text.find("not qualified")==std::string::npos);
        }
        drained=true;info.on_unload(nullptr);
        std::cout<<"service presentation lifecycle ("<<scenario<<"): "<<checks<<" checks passed\n";
        return 0;
    }
    // 0.2.0-dev.33.22: callback tool actions are not built, so tools.callbacks is "not in this version", never a hold.
    CHECK(rows.at("tools.callbacks").state==KILN_CAP_UNAVAILABLE&&rows.at("tools.callbacks").reason==KILN_CAP_REASON_RESERVED);
    if(scenario=="carve-stopped") {
        CHECK(rows.at("tools.actions.remove").reason==KILN_CAP_REASON_POLICY);
        CHECK(rows.at("tools.actions.remove").text.find("not qualified")==std::string::npos);
        // status().reason must agree with tools.actions when Add is pending while Remove is unavailable.
        ready_add_only=true;
        KilnToolsStatus st{};st.size=sizeof st;
        CHECK(table.status(&st)==KILN_OK&&st.actions&&st.reason==KILN_CAP_REASON_SESSION);
        ready_add_only=false;
        drained=true;info.on_unload(nullptr);
        std::cout<<"service presentation lifecycle (carve-stopped): "<<checks<<" checks passed\n";
        return 0;
    }
    CHECK(proof_reads==(scenario=="foreign-mismatch"||scenario=="unknown"||scenario=="selector-foreign"?0u:1u));
    // kiln-greeneye starts Find after ammo installed. Exercise the context call below with the new live state.
    if(scenario=="foreign-late") {
        live_state[addresses["ui/AmmoItemLookup"]]=KILN_CODE_FOREIGN;
        fail_call_read=true; // the installed adapter must never need to repeat the proof
    }
    for(const char* name:{"ui.ammo.list","ui.ammo.pick"}) {
        CHECK(rows.at(name).state==(ammo_refused||scenario=="selector-foreign"?KILN_CAP_UNAVAILABLE:KILN_CAP_AVAILABLE));
        CHECK(rows.at(name).reason==(ammo_refused||scenario=="selector-foreign"?KILN_CAP_REASON_SYMBOL_MISSING:KILN_CAP_REASON_NONE));
    }
    const bool entries_on=scenario!="entry-foreign"&&scenario!="refuse-hooks";
    const bool lookup_on=entries_on;
    const bool preview_identity_on=entries_on&&scenario!="missing-bytes";
    const bool brush_on=scenario!="brush-site-foreign"&&scenario!="brush-query-foreign"&&scenario!="refuse-hooks"&&scenario!="missing-bytes";
    const bool selector_on=scenario!="selector-foreign";
    CHECK(rows.at("tools.material_lookup").reason==(!pres_qualified?KILN_CAP_REASON_POLICY:lookup_on?KILN_CAP_REASON_NONE:scenario=="entry-foreign"?KILN_CAP_REASON_CONFLICT:KILN_CAP_REASON_FAULTED));
    for(const char* name:{"tools.preview","tools.identity"})
        CHECK(rows.at(name).reason==(!pres_qualified?KILN_CAP_REASON_POLICY:preview_identity_on?KILN_CAP_REASON_NONE:
            scenario=="entry-foreign"?KILN_CAP_REASON_CONFLICT:scenario=="refuse-hooks"?KILN_CAP_REASON_FAULTED:KILN_CAP_REASON_SYMBOL_MISSING));
    CHECK(rows.at("tools.brush_families").reason==(!pres_qualified?KILN_CAP_REASON_POLICY:brush_on?KILN_CAP_REASON_NONE:
        scenario=="refuse-hooks"?KILN_CAP_REASON_FAULTED:scenario=="missing-bytes"?KILN_CAP_REASON_SYMBOL_MISSING:KILN_CAP_REASON_CONFLICT));
    CHECK(rows.at("tools.material_picker").reason==(!pres_qualified?KILN_CAP_REASON_POLICY:selector_on?KILN_CAP_REASON_NONE:KILN_CAP_REASON_CONFLICT));
    // A client may host, so it is never the wrong side by its build; this fixture serves no kiln.players (material_runtime.inl).
    CHECK(rows.at("tools.material_snapshot").state==KILN_CAP_UNAVAILABLE&&
          rows.at("tools.material_snapshot").reason==(!pres_qualified?KILN_CAP_REASON_POLICY:KILN_CAP_REASON_SERVICE_MISSING));
    if(pres_qualified&&scenario=="selector-foreign") {
        CHECK(rows.at("tools.material_picker").text.starts_with("symbol tools/MaterialSelectorDone: changed by "));
    }
    if(!pres_qualified) {
        for(const char* name:{"tools.material_lookup","tools.preview","tools.identity","tools.brush_families","tools.material_picker"})
            CHECK(rows.at(name).text.find("not qualified for tools.presentation")!=std::string::npos);
        CHECK(rows.at("tools.actions.remove").reason==KILN_CAP_REASON_POLICY&&rows.at("tools.actions.remove").text.find("not qualified for build.filtered_terrain")!=std::string::npos);
        CHECK(rows.at("tools.actions.add").reason==KILN_CAP_REASON_POLICY&&rows.at("tools.actions.add").text.find("not qualified for tools.presentation")!=std::string::npos);
    }
    if(pres_qualified&&scenario=="refuse-hooks") {
        CHECK(rows.at("tools.actions.add").reason==KILN_CAP_REASON_FAULTED);
    }
    if(pres_qualified&&(scenario=="brush-site-foreign"||scenario=="brush-query-foreign")) {
        const auto& brush=rows.at("tools.brush_families");
        CHECK(brush.state==KILN_CAP_UNAVAILABLE);
        CHECK(brush.text.starts_with(scenario=="brush-site-foreign"?"symbol tools/BrushQueryFrame: changed by ":"symbol tools/BrushQuery: changed by "));
    }
    CHECK(kiln_tools_hook_installed(KILN_TOOL_HOOK_SELECTOR_BUILDER)==(pres_qualified&&selector_on));
    CHECK(kiln_tools_hook_installed(KILN_TOOL_HOOK_MATERIAL_LOOKUP)==(pres_qualified&&lookup_on));
    CHECK(kiln_tools_hook_installed(KILN_TOOL_HOOK_PREVIEW)==(pres_qualified&&preview_identity_on));
    CHECK(kiln_tools_hook_installed(KILN_TOOL_HOOK_IDENTITY)==(pres_qualified&&preview_identity_on));
    CHECK(kiln_tools_hook_installed(KILN_TOOL_HOOK_BRUSH_PICKER)==(pres_qualified&&brush_on));
    // XHL, 2026-11-25: kiln-tools hooked the selector's entry when it loaded, 4 s before Building Tools scans for it, so its
    // full material list and partial area actions stayed off. The selector's two halves are inside the function now.
    CHECK(bt_finds_stocks());
    CHECK(std::find(hooked.begin(),hooked.end(),addresses["tools/MaterialSelector"])==hooked.end());
    CHECK(position("impact")<position("area")&&position("area")<position("carve"));
    CHECK(position("carve")<position("payment")&&position("payment")<position("history"));
    CHECK(position("history")<position("presentation child"));
    if(pres_qualified&&!scenario.empty()) {
        const auto subscribed=[&](const char* name){for(const auto& sub:gf_sub_phases)if(sub.first==name)return true;return false;};
        CHECK(subscribed("tools/TerrainConfigLookup")==lookup_on&&subscribed("tools/MaterialPreview")==preview_identity_on&&subscribed("tools/RootIdentity")==preview_identity_on);
        CHECK((std::find(hooked.begin(),hooked.end(),addresses["tools/BrushQueryFrame"])!=hooked.end())==brush_on);
        CHECK(std::find(hooked.begin(),hooked.end(),addresses["tools/BrushQuery"])==hooked.end()); // read, never hooked
        CHECK(subscribed("ui/AmmoFinalizer")==selector_on&&subscribed("ui/AmmoPick")==selector_on); // ammo follows selector in selector-foreign
    } else if(pres_qualified) {
        CHECK(position("retiring subscription")<position("tools/TerrainConfigLookup"));
        CHECK(position("tools/TerrainConfigLookup")<position("tools/MaterialPreview"));
        // the second half first: a call already inside the body when they go in finds no first half and stays the game's
        CHECK(position("held Post")<position("tools/MaterialSelectorDone")&&position("tools/MaterialSelectorDone")<position("tools/MaterialSelectorBody"));
        CHECK(position("tools/MaterialSelectorBody")<position("tools/BrushQueryFrame"));
        CHECK(position("tools/MaterialSelectorBody")<position("ui/AmmoFinalizer")&&position("ui/AmmoFinalizer")<position("ui/AmmoPick"));
        for(const char* pair:{"tools/MaterialPreview","tools/RootIdentity","ui/AmmoFinalizer","ui/AmmoPick"}) {
            size_t a=gf_sub_phases.size(),b=gf_sub_phases.size();
            for(size_t i=0;i<gf_sub_phases.size();++i)if(gf_sub_phases[i].first==pair) {
                if(gf_sub_phases[i].second==KILN_GF_PHASE_AFTER)a=i;
                if(gf_sub_phases[i].second==KILN_GF_PHASE_BEFORE)b=i;
            }
            CHECK(a<b&&b<gf_sub_phases.size());
        }
    } else {
        KilnUiAmmoContext context{};context.size=sizeof context;
        const auto lookup_at=std::find(hooked.begin(),hooked.end(),addresses["ui/AmmoItemLookup"]),map_at=std::find(hooked.begin(),hooked.end(),addresses["ui/AmmoItemMap"]);
        CHECK(lookup_at==hooked.end()&&map_at==hooked.end()); // the layout proofs are read, never hooked, in every scenario
        if(ammo_refused) {
            // The proof failed before any ammo hook went in: no finalizer, no pick, and the ammo service is unavailable.
            CHECK(kiln_tools_ammo_api()->context(child,KUA_KIND_SPELL,&context)==KILN_ERR_UNAVAILABLE);
            CHECK(std::find(hooked.begin(),hooked.end(),addresses["ui/AmmoFinalizer"])==hooked.end());
            CHECK(std::find(hooked.begin(),hooked.end(),addresses["ui/AmmoPick"])==hooked.end());
        } else {
            CHECK(kiln_tools_ammo_api()->context(child,KUA_KIND_SPELL,&context)==KILN_ERR_NOT_FOUND&&context.reason==KUA_REASON_NO_SESSION);
            CHECK(hooked.size()==4); // only the selector mids, finalizer and pick, never unrelated legacy tool hooks
            CHECK(position("tools/MaterialSelectorDone")<position("tools/MaterialSelectorBody"));
            CHECK(position("tools/MaterialSelectorBody")<position("ui/AmmoFinalizer"));
            for(const char* pair:{"ui/AmmoFinalizer","ui/AmmoPick"}) {
                size_t a=gf_sub_phases.size(),b=gf_sub_phases.size();
                for(size_t i=0;i<gf_sub_phases.size();++i)if(gf_sub_phases[i].first==pair) {
                    if(gf_sub_phases[i].second==KILN_GF_PHASE_AFTER)a=i;
                    if(gf_sub_phases[i].second==KILN_GF_PHASE_BEFORE)b=i;
                }
                CHECK(a<b&&b<gf_sub_phases.size());
            }
        }
    }
    if(scenario=="foreign-late")CHECK(proof_reads==1);
    // kiln.tools' hotbar_slot through the service's own table. The held observer runs where the client presentation
    // installs (a build qualified for tools.presentation, verified, hooks on) and has read nothing yet: NOT_FOUND. An
    // ammo-only client (an intermediate build), an offline build or safe idle has no observer: UNAVAILABLE.
    const bool held_running=pres_qualified&&!offline_build&&!hooks_off;
    uint32_t hotbar=7;CHECK(::table.header.size>=offsetof(KilnToolsApi,hotbar_slot)+sizeof(void*)&&::table.hotbar_slot);
    CHECK(::table.hotbar_slot(&hotbar)==(held_running?KILN_ERR_NOT_FOUND:KILN_ERR_UNAVAILABLE)&&hotbar==UINT32_MAX);
    CHECK(std::string(kiln_unload_step()).empty());
    const auto installed=events.size();info.on_unload(nullptr);
    CHECK(events.size()==installed+1&&events.back()=="close and drain");CHECK(!hook_retirements&&!owner_retirements&&observer_tick&&observer_world);
    CHECK(std::string(kiln_unload_step())=="impact_close:timeout");
    drained=true;info.on_unload(nullptr);
    CHECK(std::string(kiln_unload_step())=="done");
    CHECK(hook_retirements==1&&owner_retirements==1&&!observer_tick&&!observer_world);
    CHECK(position("held Post stopped")<position("presentation hooks retired"));
    hotbar=7;CHECK(::table.hotbar_slot(&hotbar)==KILN_ERR_UNAVAILABLE&&hotbar==UINT32_MAX); // the observer stopped
    CHECK(position("presentation owner retired")<position("stop history"));
    CHECK(position("stop history")<position("stop payment")&&position("stop payment")<position("stop carve")&&position("stop carve")<position("stop impact"));
    std::cout<<"service presentation lifecycle: "<<checks<<" checks passed\n";
}
