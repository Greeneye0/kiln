// SPDX-License-Identifier: MIT
// Native service boundary fixtures. These simulate capability readiness, not game execution.
#include "../hooks/presentation.cpp"
// The game's selector as these fixtures stand it in: its body (selector_game) between Kiln's two halves of it, with this
// call's own frame as the function's rsp (a nested call's is lower, as in the game).
static void (*selector_game)(SelectorGroup*,void*,uint8_t){};
static void selector(SelectorGroup* groups,void* access,uint8_t current_only) {
    volatile uint8_t frame_mark=0;const auto frame=reinterpret_cast<uintptr_t>(&frame_mark);
    selector_enter(groups,access,current_only,frame);
    if(selector_game)selector_game(groups,access,current_only);
    selector_leave(frame,groups);
}
#include <cstdlib>
#include <iostream>
#include "catalog_fixture.h"
static unsigned checks;
#define CHECK(x) do {++checks;if(!(x)){std::cerr<<__LINE__<<": " #x "\n";std::exit(1);}}while(false)
static bool bind_ok=true;
bool kiln_tools_bind_programs(KilnOwner,const KilnToolFamilyDef&) noexcept {return bind_ok;}
void kiln_tools_unbind_programs(KilnOwner,uint32_t) noexcept {}
static bool identity_has_policy;
static RootIdentity* vanilla_identity(RootIdentity* out,const uint32_t*) {identity_has_policy=kiln_tools_active_policy()!=nullptr;*out={123,456,789,1,{}};return out;}
static unsigned lookup_calls;
static const uint8_t* KILN_CALL vanilla_lookup(void*,uint8_t) {static uint8_t config; ++lookup_calls;return &config;}
static RootIdentity* identity(RootIdentity* out,const uint32_t* item) {
    KilnCallFrame frame{};
    gf::detail::write_arg<0>(&frame,static_cast<void*>(out));
    gf::detail::write_arg<1>(&frame,static_cast<void*>(const_cast<uint32_t*>(item)));
    KilnGameFuncCall call{};
    call.size=sizeof call;call.func_id=gf::tools::rootIdentity::kStableId;call.frame=&frame;
    gf::tools::rootIdentity::BeforeEvent bev(&call);
    on_identity_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED)) gf::detail::write_ret<void*>(&frame,vanilla_identity(out,item));
    gf::tools::rootIdentity::AfterEvent aev(&call);
    on_identity_after(aev);
    return static_cast<RootIdentity*>(gf::detail::read_ret<void*>(&frame));
}
static const uint8_t* lookup(void* cfg,uint8_t cell) {
    KilnCallFrame frame{};
    gf::detail::write_arg<0>(&frame,cfg);
    gf::detail::write_arg<1>(&frame,cell);
    KilnGameFuncCall call{};
    call.size=sizeof call;call.func_id=gf::tools::terrainConfigLookup::kStableId;call.frame=&frame;
    gf::tools::terrainConfigLookup::BeforeEvent bev(&call);
    on_lookup_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED)) gf::detail::write_ret<void*>(&frame,const_cast<uint8_t*>(vanilla_lookup(cfg,cell)));
    return static_cast<const uint8_t*>(gf::detail::read_ret<void*>(&frame));
}
static PreviewOwner* (*preview_game)(PreviewOwner*,const uint32_t*,SelectorGroup*){};
static PreviewOwner* preview(PreviewOwner* out,const uint32_t* item,SelectorGroup* groups) {
    KilnCallFrame frame{};
    gf::detail::write_arg<0>(&frame,static_cast<void*>(out));
    gf::detail::write_arg<1>(&frame,static_cast<void*>(const_cast<uint32_t*>(item)));
    gf::detail::write_arg<2>(&frame,static_cast<void*>(groups));
    KilnGameFuncCall call{};
    call.size=sizeof call;call.func_id=gf::tools::materialPreview::kStableId;call.frame=&frame;
    gf::tools::materialPreview::BeforeEvent bev(&call);
    on_preview_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED) && preview_game) gf::detail::write_ret<void*>(&frame,preview_game(out,item,groups));
    gf::tools::materialPreview::AfterEvent aev(&call);
    on_preview_after(aev);
    return static_cast<PreviewOwner*>(gf::detail::read_ret<void*>(&frame));
}
static void (*ammo_finalizer_game)(SelectorGroup*,void*,void*,void*,void*,void*){};
static void ammo_finalizer_call(SelectorGroup* groups,void* a1,void* a2,void* a3,void* a4,void* a5) {
    uint64_t stack_slots[2]{};
    KilnCallFrame frame{};frame.stack=stack_slots;
    gf::detail::write_arg<0>(&frame,static_cast<void*>(groups));
    gf::detail::write_arg<1>(&frame,a1);gf::detail::write_arg<2>(&frame,a2);gf::detail::write_arg<3>(&frame,a3);
    gf::detail::write_arg<4>(&frame,a4);gf::detail::write_arg<5>(&frame,a5);
    KilnGameFuncCall call{};call.size=sizeof call;call.func_id=gf::ui::ammoFinalizer::kStableId;call.frame=&frame;
    gf::ui::ammoFinalizer::BeforeEvent bev(&call);
    ammo::finalizer_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED) && ammo_finalizer_game) ammo_finalizer_game(groups,a1,a2,a3,a4,a5);
    gf::ui::ammoFinalizer::AfterEvent aev(&call);
    ammo::finalizer_after(aev);
}
static void (*ammo_pick_game)(SelectorGroup*,void*,uint8_t,uint32_t,uint32_t){};
static uintptr_t ammo_pick_caller_addr{};
static void ammo_pick_call(SelectorGroup* groups,void* input,uint8_t category,uint32_t item,uint32_t extra) {
    uint64_t stack_slots[1]{};
    KilnCallFrame frame{};frame.stack=stack_slots;
    gf::detail::write_arg<0>(&frame,static_cast<void*>(groups));
    gf::detail::write_arg<1>(&frame,input);
    gf::detail::write_arg<2>(&frame,category);
    gf::detail::write_arg<3>(&frame,item);
    gf::detail::write_arg<4>(&frame,extra);
    KilnGameFuncCall call{};call.size=sizeof call;call.func_id=gf::ui::ammoPick::kStableId;call.frame=&frame;
    call.caller=ammo_pick_caller_addr;
    gf::ui::ammoPick::BeforeEvent bev(&call);
    ammo::pick_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED) && ammo_pick_game) ammo_pick_game(groups,input,category,item,extra);
    gf::ui::ammoPick::AfterEvent aev(&call);
    ammo::pick_after(aev);
}
static void* (*ammo_action_game)(void*,SelectorGroup*,uint8_t,void*,void*,void*,void*,void*){};
static void* ammo_action_call(void* out,SelectorGroup* group,uint8_t category,void* a3,void* a4,void* a5,void* a6,void* a7) {
    uint64_t stack_slots[4]{};
    KilnCallFrame frame{};frame.stack=stack_slots;
    gf::detail::write_arg<0>(&frame,out);
    gf::detail::write_arg<1>(&frame,static_cast<void*>(group));
    gf::detail::write_arg<2>(&frame,category);
    gf::detail::write_arg<3>(&frame,a3);gf::detail::write_arg<4>(&frame,a4);
    gf::detail::write_arg<5>(&frame,a5);gf::detail::write_arg<6>(&frame,a6);gf::detail::write_arg<7>(&frame,a7);
    KilnGameFuncCall call{};call.size=sizeof call;call.func_id=gf::ui::ammoSelectAction::kStableId;call.frame=&frame;
    gf::ui::ammoSelectAction::BeforeEvent bev(&call);
    ammo::select_action_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED) && ammo_action_game)
        gf::detail::write_ret<void*>(&frame,ammo_action_game(out,group,category,a3,a4,a5,a6,a7));
    gf::ui::ammoSelectAction::AfterEvent aev(&call);
    ammo::select_action_after(aev);
    return gf::detail::read_ret<void*>(&frame);
}
static void (*ammo_draw_game)(SelectorGroup*){};
static void ammo_draw_call(SelectorGroup* group) {
    KilnCallFrame frame{};
    gf::detail::write_arg<0>(&frame,static_cast<void*>(group));
    KilnGameFuncCall call{};call.size=sizeof call;call.func_id=gf::ui::ammoListDraw::kStableId;call.frame=&frame;
    gf::ui::ammoListDraw::BeforeEvent bev(&call);
    ammo::draw_before(bev);bev.flush_();
    if(!(call.flags & KILN_GF_CALL_CANCELLED) && ammo_draw_game) ammo_draw_game(group);
}
static KilnHooksApi fake_hooks{};
static KilnHooksInternalApi diagnostics{};
static std::string difference;
static uintptr_t diagnostic_address;
static size_t diagnostic_size;
static KilnResult KILN_CALL describe_difference(uintptr_t at,size_t size,char* note,size_t capacity) {
    diagnostic_address=at;diagnostic_size=size;
    if(difference.empty())return KILN_ERR_NOT_FOUND;
    std::snprintf(note,capacity,"%s",difference.c_str());
    return KILN_OK;
}
static KilnGateFunctionsApi fake_gf_api{};
static KilnOwner revoked_owner{};
static bool statuses_closed{};
static bool layout_preserved_during_revoke{};
static KilnCapsApi fake_caps{};
struct Capability {uint32_t state,reason;std::string text;};
static std::map<std::string,Capability> capabilities;
static KilnResult KILN_CALL report_cap(KilnOwner,KilnStr name,uint32_t state,uint32_t reason,KilnStr text) {
    capabilities[std::string(name.ptr,name.len)]={state,reason,std::string(text.ptr,text.len)};return KILN_OK;
}
static const void* KILN_CALL service(KilnStr name,uint32_t) {
    const std::string id(name.ptr,name.len);
    if(id==KILN_HOOKS_SERVICE)return &fake_hooks;
    if(id==KILN_HOOKS_INTERNAL_SERVICE)return &diagnostics;
    if(id==KILN_GATE_FUNCTIONS_SERVICE)return &fake_gf_api;
    if(id==KILN_CAPS_SERVICE)return &fake_caps;
    return nullptr;
}
static unsigned retiring_attempts;
static KilnOwner KILN_CALL parent_returned(KilnStr) {return 66;}
static KilnResult KILN_CALL retire_refused(KilnOwner,KilnOwnerRetiringFn,void*,KilnHandle*) {++retiring_attempts;return KILN_ERR_UNAVAILABLE;}
static uint32_t reported_side=KILN_SIDE_CLIENT;
static bool reported_online=true,reported_hooks=true;
static KilnResult KILN_CALL client_build(KilnBuildInfo* out) {
    if(!reported_online)return KILN_ERR_UNAVAILABLE;
    *out={};out->size=sizeof(*out);out->side=reported_side;out->verified=1;out->hooks_enabled=reported_hooks;
    std::strcpy(out->exe_sha256,"5d9ef2f140b8ed49e30dbee655841b89d08baec20f799a1817e171a18a850c77");return KILN_OK;
}
static KilnResult KILN_CALL raw(KilnOwner,uintptr_t target,const KilnHookOrder*,void*,void** original,KilnHandle* handle) {*original=target==2?reinterpret_cast<void*>(&vanilla_lookup):reinterpret_cast<void*>(&vanilla_identity);*handle=target;return KILN_OK;}
static KilnResult KILN_CALL revoke(KilnHandle) {return KILN_OK;}
static KilnResult KILN_CALL revoke_owner(KilnOwner owner) {
    revoked_owner=owner;statuses_closed=!kiln_tools_hook_installed(KILN_TOOL_HOOK_IDENTITY)&&
        (!fake_caps.report||capabilities["tools.identity"].state==KILN_CAP_UNAVAILABLE);
    layout_preserved_during_revoke=!ammo::legacy_layout()&&ammo::selected_offset()==0xa00&&ammo::valid_offset()==0xa08;
    return KILN_OK;
}
static void KILN_CALL owner_revoke(KilnOwner owner) {revoked_owner=owner;}
// the core's answer: the build record of the reported client qualifies tools.presentation (no other name here)
static bool KILN_CALL record_feature(KilnStr name) {return std::string(name.ptr,name.len)=="qualified/tools.presentation";}
static unsigned parent_returns;
static KilnOwner KILN_CALL counted_parent(KilnStr id) {++parent_returns;return parent_returned(id);}
static bool teardown_on_lease,retire_on_lease,lease_owner_gone;
static KilnResult KILN_CALL tick(KilnOwner owner,int32_t,KilnTickFn,void*,KilnHandle* out) {
    if(lease_owner_gone)return KILN_ERR_REVOKED;
    if(teardown_on_lease) {teardown_on_lease=false;kiln_tools_presentation_uninstall();}
    if(retire_on_lease) {retire_on_lease=false;owner_retiring(owner,nullptr);lease_owner_gone=true;}
    *out=9;return KILN_OK;
}
static KilnResult KILN_CALL unsubscribe(KilnHandle) {return KILN_OK;}
static uint32_t qualification_state=KILN_CODE_ORIGINAL;
static KilnResult KILN_CALL original_bytes(uintptr_t,void* out,size_t size) {
    static const uint8_t bytes[]={0x55,0x48,0x89,0xe5};if(size>sizeof bytes)return KILN_ERR_INVALID_ARGUMENT;
    std::memcpy(out,bytes,size);return KILN_OK;
}
static KilnResult KILN_CALL code_state(uintptr_t,size_t,uint32_t* state,uint64_t* generation) {*state=qualification_state;*generation=1;return KILN_OK;}
static KilnResult KILN_CALL code_state_fails(uintptr_t,size_t,uint32_t*,uint64_t*) {return KILN_ERR_UNAVAILABLE;}
// The full map may also contain changes unrelated to the first refused byte.
static std::string fake_map;
static uintptr_t KILN_CALL fake_image_base() {return 0x140000000u;}
static KilnResult KILN_CALL fake_map_json(char* buf,size_t cap,size_t* len) {
    if(len)*len=fake_map.size();
    if(!buf||cap<fake_map.size()+1)return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buf,fake_map.c_str(),fake_map.size()+1);return KILN_OK;
}
static uint32_t hash_guid(const uint8_t* guid) {return fnv(guid,16);}
static KilnToolFamilyDef definition(uint8_t last=1) {
    static KilnToolPoolMaterial materials[]={{1257792166u,8,16,0}};
    static KilnToolBrush brushes[]={{3155237504u,0,0.5}};
    KilnToolFamilyDef value{};value.size=sizeof value;value.pool=123;
    const uint8_t guid[]={0x9f,0xeb,0x2c,0xc5,0xb0,0xb1,0x4b,0x4b,0xa8,0x01,0x52,0xbf,0x83,0x40,0xc0,last};
    std::memcpy(value.identity,guid,16);value.tool=hash_guid(guid);
    value.primary.mode=value.secondary.mode=KILN_TOOL_MODE_REMOVE;value.primary.program=100+last;value.secondary.program=200+last;
    value.primary.flags=value.secondary.flags=KILN_TOOL_TERRAIN_ONLY;value.primary.remove_cells[1]=value.secondary.remove_cells[1]=1;
    value.name={"Own terrain tool",16};value.description={"Own description",15};value.materials=materials;value.material_count=1;
    value.brushes=brushes;value.brush_count=1;return value;
}
int main() {
    fake_hooks.header={sizeof(fake_hooks),KILN_HOOKS_VERSION};fake_hooks.raw_detour=&raw;fake_hooks.revoke=&revoke;fake_hooks.revoke_owner=&revoke_owner;
    fake_gf_api.header={sizeof(fake_gf_api),KILN_GATE_FUNCTIONS_VERSION};
    KilnApi fake{};fake.size=sizeof fake;fake.abi_version=KILN_ABI_VERSION;fake.service=&service;fake.subscribe_tick=&tick;fake.unsubscribe=&unsubscribe;fake.owner_revoke=&owner_revoke;
    fake.constant=&catalog_fixture_constant;fake.feature=&catalog_fixture_feature;api=&fake;hooks=&fake_hooks;child=88;retiring=99;
    // kiln.tools' hotbar_slot (since 0.2.0-dev.33.23): no held observer before the client presentation installs
    uint32_t hotbar=7;CHECK(kiln_tools_hotbar_slot(&hotbar)==KILN_ERR_UNAVAILABLE&&hotbar==UINT32_MAX);
    CHECK(kiln_tools_hotbar_slot(nullptr)==KILN_ERR_INVALID_ARGUMENT);
    for(uint32_t i=0;i<KILN_TOOL_HOOK_COUNT;++i)kiln_tools_report_hook(i,1);
    auto first=definition();CHECK(first.tool==3205570361u);
    KilnHandle one=0;CHECK(kiln_tools_define_family(7,&first,&one)==KILN_OK&&one!=0);
    RootIdentity own{};uint32_t item=first.tool;CHECK(identity(&own,&item)==&own&&own.item==first.tool&&own.present);
    CHECK(own.name!=456&&own.description!=789);
    item=first.brushes[0].item;CHECK(identity(&own,&item)->item==first.tool);
    uint32_t vanilla=0xbe8b0750;CHECK(identity(&own,&vanilla)->item==123&&own.name==456&&own.description==789);
    const auto* policy=kt::policy_for_tool(first.tool,0);CHECK(policy&&policy->pool_count==1&&policy->pool[0].cell==8);
    const auto* brush_policy=kt::policy_for_tool(first.brushes[0].item,0);CHECK(brush_policy&&brush_policy->policy_id==first.primary.program);
    auto second=definition(12);KilnToolBrush second_brush{777,0,1};second.brushes=&second_brush;
    KilnHandle two=0;CHECK(kiln_tools_define_family(7,&second,&two)==KILN_OK);
    CHECK(kiln_tools_remove_family(8,one)==KILN_ERR_INVALID_ARGUMENT);
    CHECK(kiln_tools_remove_family(7,one)==KILN_OK);
    CHECK(!kt::policy_for_tool(first.tool,0)&&families.root(first.tool)==0);
    CHECK(families.root(second.tool)==second.tool); // Removing one family must not erase the owner's other tool.
    owner_retiring(7,nullptr);CHECK(!kt::policy_for_tool(second.tool,0)&&families.root(second.tool)==0);
    first.identity[0]^=1;CHECK(kiln_tools_define_family(7,&first,&one)==KILN_ERR_INVALID_ARGUMENT&&one==0);first.identity[0]^=1;
    bind_ok=false;CHECK(kiln_tools_define_family(7,&first,&one)==KILN_ERR_UNAVAILABLE&&one==0);
    CHECK(!kt::policy_for_tool(first.tool,0)&&families.root(first.tool)==0);bind_ok=true;
    first.primary.mode=KILN_TOOL_MODE_ADD;std::memset(first.primary.remove_cells,0,32);
    kiln_tools_report_hook(KILN_TOOL_HOOK_SELECTOR_BUILDER,0);
    CHECK(kiln_tools_define_family(7,&first,&one)==KILN_OK&&one!=0); // Client presentation never gates server Add.
    lookup_calls=0;CHECK(lookup(nullptr,69)!=nullptr&&lookup_calls==1); // Vanilla is unchanged with a policy registered.
    {
        kt::ToolPolicyScope scope(kt::policy_for_tool(first.tool,0));const auto* p=kiln_tools_active_policy();
        CHECK(p&&p->pool_count==1&&p->pool[0].item==1257792166u&&p->pool[0].cell==8&&p->pool[0].voxels_per_item==16);
        CHECK(lookup(nullptr,8)!=nullptr&&lookup_calls==2);
        CHECK(lookup(nullptr,69)==nullptr&&lookup_calls==2); // Lookup, like cost, uses the private immutable pool.
    }
    CHECK(lookup(nullptr,69)!=nullptr&&lookup_calls==3);
    CHECK(kiln_tools_remove_family(7,one)==KILN_OK);
    kiln_tools_report_hook(KILN_TOOL_HOOK_COST,0);
    CHECK(kiln_tools_define_family(7,&first,&one)==KILN_ERR_UNAVAILABLE&&one==0);
    CHECK(!kt::policy_for_tool(first.tool,0));
    KilnToolMaterialSnapshot snapshot;std::memset(&snapshot,0xcc,sizeof snapshot);snapshot.size=sizeof snapshot;
    CHECK(kiln_tools_material_snapshot(1,first.tool,&snapshot)==KILN_ERR_UNAVAILABLE);
    CHECK(snapshot.size==sizeof snapshot&&snapshot.count==0&&snapshot.selected_item==0&&snapshot.session==0);
    CHECK(std::all_of(reinterpret_cast<const uint8_t*>(snapshot.rows),reinterpret_cast<const uint8_t*>(snapshot.rows)+sizeof snapshot.rows,[](uint8_t b){return b==0;}));
    std::memset(&snapshot,0xcc,sizeof snapshot);snapshot.size=sizeof snapshot;
    CHECK(kiln_tools_material_snapshot(0,first.tool,&snapshot)==KILN_ERR_INVALID_ARGUMENT&&snapshot.count==0&&snapshot.session==0);
    fake.build_info=&client_build;parent_owner=66;fake_caps.report=&report_cap;report_caps();
    CHECK(capabilities["tools.identity"].state==KILN_CAP_AVAILABLE);
    // A client build is not the wrong side by itself (it may host); this fixture build is unqualified (material_runtime.cpp
    // covers the observing paths).
    CHECK(capabilities["tools.material_snapshot"].state==KILN_CAP_UNAVAILABLE&&capabilities["tools.material_snapshot"].reason==KILN_CAP_REASON_POLICY);
    kiln_tools_presentation_uninstall();CHECK(revoked_owner==88&&statuses_closed);
    CHECK(capabilities["tools.identity"].state==KILN_CAP_UNAVAILABLE);
    fake.owner_create=&counted_parent;fake.build_info=&client_build;fake_hooks.subscribe_owner_retiring=&retire_refused;
    // no build record qualification: nothing is created or hooked
    revoked_owner=0;retiring_attempts=0;parent_returns=0;kiln_tools_presentation_install(&fake,66,true);
    CHECK(child==0&&parent_returns==0&&revoked_owner==0&&retiring_attempts==0);
    fake.feature=&record_feature;
    revoked_owner=0;retiring_attempts=0;parent_returns=0;kiln_tools_presentation_install(&fake,66,true);
    CHECK(child==0&&parent_returns==1&&revoked_owner==0&&retiring_attempts==0); // Never revoke the parent when child creation aliases it.
    fake.feature=nullptr;
    KilnToolPresentationStatus status{};status.size=sizeof status;
    reported_online=false;CHECK(kiln_tools_presentation_status(&status)==KILN_OK&&status.reason==KILN_CAP_REASON_OFFLINE);
    reported_online=true;reported_side=KILN_SIDE_SERVER;
    CHECK(kiln_tools_presentation_status(&status)==KILN_OK&&status.reason==KILN_CAP_REASON_WRONG_SIDE);
    kiln_tools_report_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,1);report_caps();
    CHECK(capabilities.contains("tools.material_lookup")&&capabilities["tools.material_lookup"].state==KILN_CAP_AVAILABLE);
    kiln_tools_report_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,0);report_caps();
    CHECK(capabilities["tools.material_lookup"].state==KILN_CAP_UNAVAILABLE);
    reported_side=KILN_SIDE_CLIENT;reported_hooks=false;
    CHECK(kiln_tools_presentation_status(&status)==KILN_OK&&status.reason==KILN_CAP_REASON_POLICY);
    reported_hooks=true;report_caps();fake_caps.report=nullptr;
    fake.constant=&catalog_fixture_constant;fake.feature=&catalog_fixture_feature;api=&fake;hooks=&fake_hooks;child=88;retiring=99;
    for(uint32_t i=0;i<KILN_TOOL_HOOK_COUNT;++i)kiln_tools_report_hook(i,1);
    auto racing=definition();teardown_on_lease=true;
    CHECK(kiln_tools_define_family(7,&racing,&one)==KILN_ERR_UNAVAILABLE&&one==0);
    CHECK(!families.family(racing.tool)&&!kt::policy_for_tool(racing.tool,0));
    child=88;retiring=99;
    for(uint32_t i=0;i<KILN_TOOL_HOOK_COUNT;++i)kiln_tools_report_hook(i,1);
    retire_on_lease=true;
    CHECK(kiln_tools_define_family(7,&racing,&one)==KILN_ERR_REVOKED&&one==0);
    CHECK(!families.family(racing.tool)&&!kt::policy_for_tool(racing.tool,0));
    lease_owner_gone=false;kiln_tools_presentation_uninstall();
    fake_hooks.read_original=&original_bytes;fake_hooks.code_state=&code_state;
    qualification_state=KILN_CODE_ORIGINAL;CHECK(qualify(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_MANAGED;CHECK(qualify(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_FOREIGN;CHECK(!qualify(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_UNKNOWN;CHECK(!qualify(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_ORIGINAL;CHECK(!qualify(1,"55 48 88 E5"));
    // qualify_layout (kiln#265), for a function Kiln only reads as the proof of a layout: the same original-bytes match, and
    // another module's change over the live code (KILN_CODE_FOREIGN) no longer refuses it. Everything else is as strict.
    qualification_state=KILN_CODE_ORIGINAL;CHECK(qualify_layout(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_MANAGED;CHECK(qualify_layout(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_FOREIGN;CHECK(qualify_layout(1,"55 48 ?? E5"));
    CHECK(qualify_layout(1,"55 48 89 E5")&&qualify_layout(1,"?? ?? ?? ??"));                  // exact and all-wildcard patterns
    CHECK(!qualify_layout(1,"55 48 88 E5")&&!qualify_layout(1,"54 48 ?? E5"));                // a foreign state never excuses other bytes
    CHECK(!qualify(1,"55 48 ?? E5")&&!qualify(1,"55 48 89 E5"));                              // the strict proof still refuses it
    qualification_state=KILN_CODE_UNKNOWN;CHECK(!qualify_layout(1,"55 48 ?? E5"));
    qualification_state=KILN_CODE_ORIGINAL;CHECK(!qualify_layout(1,"55 48 88 E5")&&!qualify_layout(1,"")&&!qualify_layout(1,"5")&&!qualify_layout(1,"55 4G"));
    qualification_state=KILN_CODE_FOREIGN;fake_hooks.code_state=&code_state_fails;CHECK(!qualify_layout(1,"55 48 ?? E5"));
    fake_hooks.code_state=nullptr;CHECK(!qualify_layout(1,"55 48 ?? E5"));fake_hooks.code_state=&code_state;
    fake_hooks.read_original=nullptr;CHECK(!qualify_layout(1,"55 48 ?? E5"));fake_hooks.read_original=&original_bytes;
    qualification_state=KILN_CODE_ORIGINAL;
    fake_hooks.read_original=nullptr;CHECK(!qualify(1,"55 48 ?? E5"));fake_hooks.read_original=&original_bytes;
    // kiln#265: when another module's change over the live code is all that refuses a hook's proof, the row says "conflict" and
    // names the module from the same diagnostic as sigdb.
    using kt::module_of;
    CHECK(module_of("jmp to find.dll+0x26230 [greeneye/find/find.dll]")=="find.dll [greeneye/find/find.dll]");
    CHECK(module_of("jmp to a relay at 0x1234 for other.dll+0x10 [mods/other.dll]")=="other.dll [mods/other.dll]");
    CHECK(module_of("call redirected to a relay at 0xbeef for Find (Items).dll+0x20")=="Find (Items).dll");
    CHECK(module_of("call redirected to enshwick.dll+0x10")=="enshwick.dll"&&module_of("jmp to 0x5590240")=="code outside any module");
    CHECK(module_of("bytes changed in place").empty()&&module_of("").empty()&&module_of("jmp to ").empty());
    const uintptr_t image=0x140000000u;
    diagnostics.header={sizeof diagnostics,KILN_HOOKS_INTERNAL_VERSION};
    diagnostics.describe_code_conflict=&describe_difference;
    clear_conflicts();
    qualification_state=KILN_CODE_FOREIGN;
    // The first change was in place. A different redirect inside the same range and an older symbol observation
    // in the hook map are both poor evidence for identifying this one.
    fake_hooks.map_json=&fake_map_json;fake_hooks.image_base=&fake_image_base;
    fake_map=R"({"codePatches":{"rows":[{"rva":"0xeb52ef","size":5,"by":"jmp to unrelated.dll+0x10"}]},
        "foreign":[{"symbol":"x/Y","rva":"0xeb52ec","module":"old.dll","path":"mods/old.dll"}]})";
    difference=" (first unrecognised difference at RVA 0xeb52ec: file [55 ] live [90 ], bytes changed in place)";
    CHECK(!qualify_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,"tools/TerrainConfigLookup",image+0xeb52ec,"55  48 ?? E5 "));
    CHECK(diagnostic_address==image+0xeb52ec&&diagnostic_size==4);
    CHECK(conflict_of(KILN_TOOL_HOOK_MATERIAL_LOOKUP).find("changed by another module ")!=std::string::npos);
    difference.clear(); // no longer stable
    CHECK(!qualify_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,"tools/TerrainConfigLookup",image+0xeb52ec,"55 48 ?? E5"));
    CHECK(conflict_of(KILN_TOOL_HOOK_MATERIAL_LOOKUP).find("changed by another module ")!=std::string::npos);
    difference=" (first unrecognised difference at RVA 0xeb52f0: file [55 ] live [e9 ], jmp to find.dll+0x26230 [greeneye/find/find.dll])";
    CHECK(!qualify_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,"tools/TerrainConfigLookup",image+0xeb52f0,"55 48 ?? E5"));
    CHECK(conflict_of(KILN_TOOL_HOOK_MATERIAL_LOOKUP)=="symbol tools/TerrainConfigLookup: changed by find.dll [greeneye/find/find.dll] (hooked or patched by someone else); Kiln does not put its own hook over it");
    CHECK(module_of(R"(jmp to find.dll+0x12 [C:\Users\player\mods\find.dll])")=="find.dll");
    CHECK(module_of("jmp to find.dll+0x12 [/home/player/mods/find.dll]")=="find.dll");
    CHECK(module_of(R"(jmp to find.dll+0x12 [\\server\share\find.dll])")=="find.dll");
    CHECK(module_of("jmp to mod+0x1.dll+0x12 [mods/mod+0x1.dll]")=="mod+0x1.dll [mods/mod+0x1.dll]");
    // not a conflict: the file's bytes do not fit, the live code could not be read, or the code is the file's or Kiln's own
    CHECK(!qualify_hook(KILN_TOOL_HOOK_PREVIEW,"tools/MaterialPreview",image+0xeb52f0,"55 48 88 E5")&&conflict_of(KILN_TOOL_HOOK_PREVIEW).empty());
    qualification_state=KILN_CODE_UNKNOWN;
    CHECK(!qualify_hook(KILN_TOOL_HOOK_PREVIEW,"tools/MaterialPreview",image+0xeb52f0,"55 48 ?? E5")&&conflict_of(KILN_TOOL_HOOK_PREVIEW).empty());
    qualification_state=KILN_CODE_MANAGED;
    CHECK(qualify_hook(KILN_TOOL_HOOK_PREVIEW,"tools/MaterialPreview",image+0xeb52f0,"55 48 ?? E5")&&conflict_of(KILN_TOOL_HOOK_PREVIEW).empty());
    // the rows of the refused hook, and only those, say conflict with that text; the others keep their own reason
    fake.build_info=&client_build;fake.feature=&record_feature;parent_owner=66;fake_caps.report=&report_cap;reported_online=true;reported_side=KILN_SIDE_CLIENT;reported_hooks=true;
    for(uint32_t i=0;i<KILN_TOOL_HOOK_COUNT;++i)kiln_tools_report_hook(i,1);
    kiln_tools_report_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,0);report_caps();
    CHECK(capabilities["tools.material_lookup"].state==KILN_CAP_UNAVAILABLE&&capabilities["tools.material_lookup"].reason==KILN_CAP_REASON_CONFLICT);
    CHECK(capabilities["tools.material_lookup"].text==conflict_of(KILN_TOOL_HOOK_MATERIAL_LOOKUP)&&capabilities["tools.preview"].state==KILN_CAP_AVAILABLE);
    kiln_tools_report_hook(KILN_TOOL_HOOK_PREVIEW,0);report_caps();
    CHECK(capabilities["tools.preview"].reason==KILN_CAP_REASON_SYMBOL_MISSING&&capabilities["tools.preview"].text.find("did not qualify")!=std::string::npos);
    // Hook refused/faulted after qualification is FAULTED, distinct from missing symbols.
    mark_refused(KILN_TOOL_HOOK_PREVIEW);report_caps();
    CHECK(capabilities["tools.preview"].reason==KILN_CAP_REASON_FAULTED&&capabilities["tools.preview"].text.find("hook was refused")!=std::string::npos);
    KilnToolPresentationStatus refused_status{};refused_status.size=sizeof refused_status;
    CHECK(kiln_tools_presentation_status(&refused_status)==KILN_OK&&refused_status.reason==KILN_CAP_REASON_FAULTED&&!refused_status.preview);
    // Unqualified build reports POLICY naming tools.presentation, distinct from SYMBOL_MISSING and FAULTED.
    fake.feature=&catalog_fixture_feature;report_caps();
    for(const char* name:{"tools.material_lookup","tools.preview"}) {
        CHECK(capabilities[name].reason==KILN_CAP_REASON_POLICY&&capabilities[name].text.find("not qualified for tools.presentation")!=std::string::npos);
    }
    KilnToolPresentationStatus unqual_status{};unqual_status.size=sizeof unqual_status;
    CHECK(kiln_tools_presentation_status(&unqual_status)==KILN_OK&&unqual_status.reason==KILN_CAP_REASON_POLICY);
    fake.feature=&record_feature;
    // a service that is off for another reason says that reason first: no hooks, no game, wrong side
    reported_hooks=false;report_caps();CHECK(capabilities["tools.material_lookup"].reason==KILN_CAP_REASON_POLICY);reported_hooks=true;
    reported_side=KILN_SIDE_SERVER;report_caps();CHECK(capabilities["tools.preview"].reason==KILN_CAP_REASON_WRONG_SIDE);reported_side=KILN_SIDE_CLIENT;
    // the status table says the same
    kiln_tools_report_hook(KILN_TOOL_HOOK_IDENTITY,0);
    clear_conflicts();qualification_state=KILN_CODE_FOREIGN;
    CHECK(!qualify_hook(KILN_TOOL_HOOK_IDENTITY,"tools/RootIdentity",image+0xeb52f0,"55 48 ?? E5"));
    KilnToolPresentationStatus conflict_status{};conflict_status.size=sizeof conflict_status;
    CHECK(kiln_tools_presentation_status(&conflict_status)==KILN_OK&&conflict_status.reason==KILN_CAP_REASON_CONFLICT&&!conflict_status.identity);
    report_caps();CHECK(capabilities["tools.identity"].reason==KILN_CAP_REASON_CONFLICT&&capabilities["tools.identity"].text.find("tools/RootIdentity")!=std::string::npos);
    clear_conflicts();CHECK(conflict_of(KILN_TOOL_HOOK_IDENTITY).empty()&&conflict_of(KILN_TOOL_HOOK_COUNT).empty());
    report_caps();CHECK(capabilities["tools.identity"].reason==KILN_CAP_REASON_SYMBOL_MISSING);
    // Review regression: setup_layout() captures ui/ammo.held_info before selector taps install, rejects selected inside
    // the 40-byte header, and uninstall keeps the expanded layout intact until after hooks are revoked.
    {
        static int64_t reg_selected=0xa00,reg_held_info=0x80;
        auto reg_feature=[](KilnStr name)->bool {
            const std::string s(name.ptr,name.len);
            return s=="qualified/ui.ammo.list"||s=="qualified/ui.ammo.pick"||s=="ui.ammo.context";
        };
        auto reg_constant=[](KilnStr name,int64_t* out)->KilnResult {
            const std::string s(name.ptr,name.len);
            if(s=="ui/ammo.group_stride"){*out=0xa20;return KILN_OK;}
            if(s=="ui/ammo.group_selected"){*out=reg_selected;return KILN_OK;}
            if(s=="ui/ammo.group_valid"){*out=0xa08;return KILN_OK;}
            if(s=="ui/ammo.group_active"){*out=0x46e0;return KILN_OK;}
            if(s=="ui/ammo.held_info"){*out=reg_held_info;return KILN_OK;}
            return KILN_ERR_NOT_FOUND;
        };
        fake.feature=+reg_feature;fake.constant=+reg_constant;
        reg_selected=0x10;
        CHECK(!ammo::setup_layout());
        reg_selected=0xa00;
        CHECK(ammo::setup_layout());
        CHECK(!ammo::legacy_layout()&&ammo::selected_offset()==0xa00&&ammo::valid_offset()==0xa08&&ammo::held_info_offset()==0x80);
        child=88;retiring=99;layout_preserved_during_revoke=false;
        kiln_tools_presentation_uninstall();
        CHECK(layout_preserved_during_revoke);
        CHECK(ammo::legacy_layout()&&ammo::held_info_offset()==0x78);
    }
    fake.feature=&catalog_fixture_feature;fake.constant=&catalog_fixture_constant;fake_caps.report=nullptr;qualification_state=KILN_CODE_ORIGINAL;
    std::cout<<"presentation API: "<<checks<<" checks passed\n";
    return 0;
}
