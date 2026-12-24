// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
#include "kiln_api.h"
#include "game_functions/common.g.h"
#include "services/kiln_caps.h"
#include "services/kiln_tools.h"
#include "bootstrap.h"
#include "capabilities.h"
#include "impact_binding.h"
#include "include/kiln_tools_policy.h"
#include "hooks/build_area.h"
#include "hooks/terrain_carve.h"
#include "hooks/terrain_payment.h"
#include "history.h"
#include "action_trace.h"
#include "ammo_trace_setting.h"
#include "unload_step.h"
#include <atomic>
#include <chrono>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <mutex>
#include <string>

// Hook packages disable only their own links, after the service has closed admission and drained policy scopes.
void kiln_tools_carve_uninstall();
extern "C" void kiln_tools_payment_uninstall();
#if __has_include("presentation_api.h")
#include "presentation_api.h"
#define KILN_TOOLS_PRESENTATION 1
#else
#define KILN_TOOLS_PRESENTATION 0
static void kiln_tools_material_client(bool) {}
static void kiln_tools_material_world(uintptr_t) {} // without presentation: no family, no material observation, no fallback
static KilnResult KILN_CALL kiln_tools_define_family(KilnOwner,const KilnToolFamilyDef*,KilnHandle* out) {
    if(out)*out=0;return KILN_ERR_UNAVAILABLE;
}
static KilnResult KILN_CALL kiln_tools_remove_family(KilnOwner,KilnHandle) {return KILN_ERR_NOT_FOUND;}
static KilnResult KILN_CALL kiln_tools_material_snapshot(KilnEntity,uint32_t,KilnToolMaterialSnapshot* out) {
    if(!out || out->size<sizeof(*out))return KILN_ERR_INVALID_ARGUMENT;
    *out={};out->size=sizeof(*out);return KILN_ERR_UNAVAILABLE;
}
static KilnResult KILN_CALL kiln_tools_presentation_status(KilnToolPresentationStatus* out) {
    if(!out || out->size<sizeof(*out))return KILN_ERR_INVALID_ARGUMENT;
    *out={};out->size=sizeof(*out);out->reason=KILN_CAP_REASON_SERVICE_MISSING;return KILN_OK;
}
static KilnResult KILN_CALL kiln_tools_hotbar_slot(uint32_t* out_slot) {
    if(!out_slot)return KILN_ERR_INVALID_ARGUMENT;
    *out_slot=UINT32_MAX;return KILN_ERR_UNAVAILABLE;
}
#endif

namespace {
const KilnApi* api=nullptr;
const KilnCapsApi* caps=nullptr;
KilnOwner service_owner=0;
KilnHandle tick_subscription=0,world_subscription=0;
std::atomic<uintptr_t> world{};
std::atomic<bool> lifecycle{},impact_ready{};

template<size_t N> constexpr KilnStr str(const char(&s)[N]) {return {s,N-1};}
KilnStr text(const char* s) {return {s,std::strlen(s)};}
void report(const char* name,uint32_t state,uint32_t reason,const char* message) {
    if(caps)caps->report(service_owner,text(name),state,reason,text(message));
}
// The action trace (action_trace.h, kiln#133): the Pre publisher's last summary, shown on the tools.actions rows.
std::mutex trace_gate;
std::string trace_text;
kiln::tools::PublishGate trace_published; // Pre only
// "<why>; tool programs bound here: N; action attempts: ...": whether this process published a family, and its strokes.
void report_actions(const char* name,const kt::ActionAvailability& a) {
    if(!caps)return;
    try {
        std::string message(a.why?a.why:"");
        if(!message.empty())message+="; ";
        message+="tool programs bound here: "+std::to_string(kiln_tools_bound_programs());
        {std::lock_guard lock(trace_gate);if(!trace_text.empty())message+="; "+trace_text;}
        caps->report(service_owner,text(name),a.state,a.reason,{message.data(),message.size()});
    } catch(...) {report(name,a.state,a.reason,a.why);}
}
// Server Pre: a change of the stroke trace's state becomes one kiln.log line and the tools.actions text, at most once a
// second. The line names the state now, the last stroke's facts and how many changes it stands for, then every counter.
void publish_action_trace() {
    auto& trace=kiln_tools_action_trace();
    if(!trace.pending()||!api)return;
    const auto now=std::chrono::steady_clock::now();
    if(!trace_published.due(now))return;
    kiln::tools::ActionExit state{};uint64_t covered=0;
    if(!trace.take(&state,&covered))return;
    trace_published.mark(now);
    try {
        const std::string line=trace.log_line(state,covered);
        const bool fault=state==kiln::tools::ActionExit::ContinuationFault||state==kiln::tools::ActionExit::ReadFault||
            state==kiln::tools::ActionExit::Faulted;
        if(api->log)api->log(service_owner,fault?KILN_LOG_WARN:KILN_LOG_INFO,{line.data(),line.size()});
        std::string text=trace.caps_text(state);
        std::lock_guard lock(trace_gate);
        trace_text.swap(text);
    } catch(...) {}
}
uint32_t session_state() {
    KilnSessionInfo s{};s.size=sizeof(s);
    return api && api->session && api->session(&s)==KILN_OK ? s.state : KILN_SESSION_NONE;
}
struct ActionUnavailable {uint32_t reason;const char* why;};
bool find_unavailable_cap(const char* name,uint32_t* reason) {
    if(!caps||caps->header.size<offsetof(KilnCapsApi,find)+sizeof(caps->find)||!caps->find)return false;
    KilnCapRow row{};row.size=sizeof row;
    if(caps->find(text(name),&row)!=KILN_OK||row.state!=KILN_CAP_UNAVAILABLE)return false;
    *reason=row.reason;return true;
}
ActionUnavailable unavailable_why(uint32_t mode) {
    KilnBuildInfo build{};build.size=sizeof build;
    if(!api||!api->build_info||api->build_info(&build)!=KILN_OK)
        return {KILN_CAP_REASON_OFFLINE,"no game build information is available for terrain actions"};
    if(!build.verified||!build.hooks_enabled)
        return {KILN_CAP_REASON_POLICY,"terrain actions require a verified executable with game hooks enabled"};
    uint32_t cap_reason=KILN_CAP_REASON_NONE;
    if(mode==KILN_TOOL_POLICY_REMOVE&&
       !(kiln_tools_hook_installed(KILN_TOOL_HOOK_KERNEL_FILTER)&&kiln_tools_hook_installed(KILN_TOOL_HOOK_BUILDING_SUPPRESS))) {
        const bool qualified=api->feature&&api->feature(str("qualified/build.filtered_terrain"));
        if(find_unavailable_cap("build.filtered_terrain",&cap_reason)) {
            if(cap_reason==KILN_CAP_REASON_OFFLINE)return {KILN_CAP_REASON_OFFLINE,"no game build information is available for terrain actions"};
            if(cap_reason==KILN_CAP_REASON_POLICY)
                return {KILN_CAP_REASON_POLICY,qualified?"build.filtered_terrain is disabled by policy":"this game build is not qualified for build.filtered_terrain"};
            if(cap_reason==KILN_CAP_REASON_CONFLICT)return {KILN_CAP_REASON_CONFLICT,"a required terrain removal hook conflicts with another module (see build.filtered_terrain)"};
            if(cap_reason==KILN_CAP_REASON_FAULTED)return {KILN_CAP_REASON_FAULTED,"a required terrain removal hook was refused or faulted (see build.filtered_terrain)"};
            if(cap_reason==KILN_CAP_REASON_SERVICE_MISSING||cap_reason==KILN_CAP_REASON_SERVICE_OLDER)
                return {cap_reason,"required hook provenance APIs are unavailable (see build.filtered_terrain)"};
        }
        if(!qualified)
            return {KILN_CAP_REASON_POLICY,"this game build is not qualified for build.filtered_terrain"};
    }
    if(mode==KILN_TOOL_POLICY_ADD) {
        if(!kiln_tools_hook_installed(KILN_TOOL_HOOK_MATERIAL_LOOKUP)) {
            const bool qualified=api->feature&&api->feature(str("qualified/tools.presentation"));
            if(find_unavailable_cap("tools.material_lookup",&cap_reason)) {
                if(cap_reason==KILN_CAP_REASON_OFFLINE)return {KILN_CAP_REASON_OFFLINE,"no game build information is available for terrain actions"};
                if(cap_reason==KILN_CAP_REASON_POLICY)
                    return {KILN_CAP_REASON_POLICY,qualified?"tools.material_lookup is disabled by policy":"this game build is not qualified for tools.presentation"};
                if(cap_reason==KILN_CAP_REASON_CONFLICT)return {KILN_CAP_REASON_CONFLICT,"tools.material_lookup conflicts with another module"};
                if(cap_reason==KILN_CAP_REASON_FAULTED)return {KILN_CAP_REASON_FAULTED,"tools.material_lookup hook was refused or faulted"};
            }
            if(!qualified)
                return {KILN_CAP_REASON_POLICY,"this game build is not qualified for tools.presentation"};
        }
        if(!kiln_tools_hook_installed(KILN_TOOL_HOOK_COST)&&find_unavailable_cap("build.paid_terrain",&cap_reason)) {
            if(cap_reason==KILN_CAP_REASON_OFFLINE)return {KILN_CAP_REASON_OFFLINE,"no game build information is available for terrain actions"};
            if(cap_reason==KILN_CAP_REASON_CONFLICT)return {KILN_CAP_REASON_CONFLICT,"build.paid_terrain conflicts with another module"};
            if(cap_reason==KILN_CAP_REASON_FAULTED)return {KILN_CAP_REASON_FAULTED,"build.paid_terrain hook was refused or faulted"};
            if(cap_reason==KILN_CAP_REASON_POLICY)return {KILN_CAP_REASON_POLICY,"build.paid_terrain is disabled by policy"};
        }
    }
    return {KILN_CAP_REASON_SYMBOL_MISSING,"one or more required authoritative terrain action hooks are not installed"};
}
kt::ActionAvailability availability(uint32_t mode) {
    const bool ready=lifecycle.load() && kiln_tools_actions_ready(mode);
    const auto why=ready ? ActionUnavailable{KILN_CAP_REASON_NONE,""} : unavailable_why(mode);
    return kt::action_availability(api!=nullptr,ready,session_state(),world.load()!=0,
        kiln_tools_actions_faulted(),why.reason,why.why);
}
void report_caps() {
    const auto remove=availability(KILN_TOOL_POLICY_REMOVE),add=availability(KILN_TOOL_POLICY_ADD);
    report_actions("tools.actions.remove",remove);
    report_actions("tools.actions.add",add);
    const auto any=remove.state==KILN_CAP_AVAILABLE ? remove : add.state==KILN_CAP_AVAILABLE ? add :
        remove.state==KILN_CAP_PENDING ? remove : add.state==KILN_CAP_PENDING ? add : remove;
    report_actions("tools.actions",any);
    report("tools.callbacks",KILN_CAP_UNAVAILABLE,KILN_CAP_REASON_RESERVED,"not in this version: tool actions are declarative only (register_action is not built)");
    // tools.build_area is also a static sigdb feature; do not mark that static name pending for a missing session.
    const bool area=impact_ready.load() && kiln_tools_hook_installed(KILN_TOOL_HOOK_EDGE_CHECK);
    uint32_t area_reason=KILN_CAP_REASON_NONE;
    const char* area_why="";
    if(!area) {
        KilnBuildInfo build{};build.size=sizeof build;
        if(!api||!api->build_info||api->build_info(&build)!=KILN_OK) {
            area_reason=KILN_CAP_REASON_OFFLINE;
            area_why="no game build information is available for building-area mapping";
        } else if(!build.verified||!build.hooks_enabled) {
            area_reason=KILN_CAP_REASON_POLICY;
            area_why="whole-brush building-area mapping requires a verified executable with game hooks enabled";
        } else {
            area_reason=KILN_CAP_REASON_SYMBOL_MISSING;
            area_why="whole-brush building-area mapping or impact binding is not installed";
        }
    }
    report("tools.build_area",area?KILN_CAP_AVAILABLE:KILN_CAP_UNAVAILABLE,area_reason,area_why);
}
bool install_impact(const KilnApi* a,KilnOwner owner) {
    const bool on=kiln_tools_impact_install(a,owner,&kiln_tools_check_build_area);
    impact_ready.store(on);return on;
}
void stop_impact() {kiln::tools::set_unload_step("impact");kiln_tools_impact_uninstall();}
bool install_area(const KilnApi* a,KilnOwner) {return kiln_tools_build_area_init(a);}
void stop_area() {kiln::tools::set_unload_step("area");kiln_tools_report_hook(KILN_TOOL_HOOK_EDGE_CHECK,0);}
bool install_carve(const KilnApi* a,KilnOwner owner) {
    kiln_tools_carve_install(a,owner);
    return kiln_tools_hook_installed(KILN_TOOL_HOOK_KERNEL_FILTER) && kiln_tools_hook_installed(KILN_TOOL_HOOK_BUILDING_SUPPRESS);
}
bool install_payment(const KilnApi* a,KilnOwner owner) {return kiln_tools_payment_install(a,owner);}
bool install_history(const KilnApi* a,KilnOwner owner) {
    const bool on=kiln_tools_history_install(a,owner);
    kiln_tools_report_hook(KILN_TOOL_HOOK_HISTORY_COST,on);return on;
}
#if KILN_TOOLS_PRESENTATION
// kiln.ui.ammo's pick trace (ammo_trace.h), read once here: KILN_AMMO_TRACE=1 or =0 wins, else kiln.json's
// "ui": {"ammoTrace": true} (ammo_trace_setting.h). Off when neither says so or kiln.json cannot be read.
bool ammo_trace_switch(const KilnApi* a) {
    int env=-1; // the process environment as the game started (Steam's launch options on Linux)
#ifdef _MSC_VER
#pragma warning(suppress:4996)
#endif
    if(const char* value=std::getenv("KILN_AMMO_TRACE");value&&(!std::strcmp(value,"0")||!std::strcmp(value,"1")))env=value[0]-'0';
    std::string text;
    char buffer[4096]{};size_t length=0;
    if(env<0&&a&&a->path&&a->path(KILN_PATH_KILN,buffer,sizeof buffer,&length)==KILN_OK&&length&&length<sizeof buffer)try {
        std::ifstream in(std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(buffer),length))/"kiln.json",std::ios::binary);
        if(in)text.assign(std::istreambuf_iterator<char>(in),std::istreambuf_iterator<char>());
    } catch(...) {text.clear();}
    return kiln::tools::ammo_trace_setting(env,text);
}
#endif
bool install_presentation(const KilnApi* a,KilnOwner owner) {
#if KILN_TOOLS_PRESENTATION
    kiln_tools_presentation_set_ammo_trace(ammo_trace_switch(a));
    kiln_tools_presentation_install(a,owner,lifecycle.load());
    return true; // individual authority/presentation hook bits, not this return value, govern each action
#else
    (void)a;(void)owner;return false;
#endif
}
void stop_presentation() {
#if KILN_TOOLS_PRESENTATION
    kiln_tools_presentation_uninstall();
#endif
}
// One explicit order. No install runs before every service DLL has loaded; history discovers the loaded rules bridge.
const kt::ToolPackage packages[]={
    {&install_impact,&stop_impact},
    {&install_area,&stop_area},
    {&install_carve,&kiln_tools_carve_uninstall},
    {&install_payment,&kiln_tools_payment_uninstall},
    {&install_history,&kiln_tools_history_uninstall},
    {&install_presentation,&stop_presentation},
};
void KILN_CALL pre(const KilnTickInfo*,void*) {
    const auto w=lifecycle.load() && api->server_world ? api->server_world() : 0;
    world.store(w);kiln_tools_impact_world(w);kiln_tools_material_world(w);publish_action_trace();report_caps();
    kiln_tools_gate_flush(api,service_owner);  // the Gate counts each family owner's strokes (lane G10)
}
void KILN_CALL changed(const KilnWorldEvent* event,void*) {
    if(event && event->kind==KILN_WORLD_SERVER) {
        // STARTED is not a license to use the world before its first safe Pre. STOPPING invalidates admission now.
        world.store(0);kiln_tools_impact_world(0);kiln_tools_material_world(0);
    } else if(event&&event->kind==KILN_WORLD_CLIENT)kiln_tools_material_client(event->event==KILN_WORLD_STOPPING);
    report_caps();
}
void KILN_CALL ready(void*) {
    if(!kiln::gate::functions::bound())kiln::gate::functions::bind_from(api);
    caps=static_cast<const KilnCapsApi*>(api->service(str(KILN_CAPS_SERVICE),KILN_CAPS_VERSION));
    const bool life=api->feature(str("world.lifecycle")) &&
        api->subscribe_world(service_owner,&changed,nullptr,&world_subscription)==KILN_OK &&
        api->subscribe_tick(service_owner,KILN_TICK_PRE,&pre,nullptr,&tick_subscription)==KILN_OK;
    lifecycle.store(life);
    kt::install_packages(api,service_owner,packages);
    report_caps();
}
void KILN_CALL shutdown(void*) {
    // The game has returned and native world/undo jobs are quiesced. The DLL/continuations stay resident forever.
    kiln::tools::begin_unload();
    kiln::tools::set_unload_step("impact_close");
    if(!kt::uninstall_packages(packages,&kiln_tools_impact_close)) {
        kiln::tools::set_unload_step("impact_close:timeout");
        return;
    }
    kiln::tools::set_unload_step("unsubscribe");
    lifecycle.store(false);impact_ready.store(false);world.store(0);kiln_tools_impact_world(0);
    if(tick_subscription)api->unsubscribe(tick_subscription);
    if(world_subscription)api->unsubscribe(world_subscription);
    tick_subscription=world_subscription=0;
    kiln::tools::set_unload_step("done");
}
KilnResult KILN_CALL status(KilnToolsStatus* out) {
    if(!out || out->size<sizeof(KilnToolsStatus))return KILN_ERR_INVALID_ARGUMENT;
    *out={};out->size=sizeof(*out);
    out->actions=lifecycle.load() && (kiln_tools_actions_ready(KILN_TOOL_POLICY_REMOVE) || kiln_tools_actions_ready(KILN_TOOL_POLICY_ADD));
    out->session=world.load()!=0;
    const auto a=availability(KILN_TOOL_POLICY_REMOVE),b=availability(KILN_TOOL_POLICY_ADD);
    const auto any=a.state==KILN_CAP_AVAILABLE ? a : b.state==KILN_CAP_AVAILABLE ? b :
        a.state==KILN_CAP_PENDING ? a : b.state==KILN_CAP_PENDING ? b : a;
    out->reason=any.state==KILN_CAP_AVAILABLE?0:any.reason;
    out->dispatched=kiln_tools_actions_dispatched();out->refused=kiln_tools_actions_refused();
    return KILN_OK;
}
KilnResult KILN_CALL register_action(KilnOwner,const KilnToolActionDef*,KilnHandle* out) {
    if(out)*out=0;return KILN_ERR_UNAVAILABLE;
}
KilnResult KILN_CALL unregister_action(KilnOwner,KilnHandle) {return KILN_ERR_NOT_FOUND;}
const KilnToolsApi table={{sizeof(KilnToolsApi),KILN_TOOLS_VERSION},&status,&register_action,&unregister_action,
    &kiln_tools_define_family,&kiln_tools_remove_family,&kiln_tools_material_snapshot,&kiln_tools_presentation_status,
    &kiln_tools_hotbar_slot};
}
extern "C" KILN_EXPORT const char* KILN_CALL kiln_unload_step(void) {
    return kiln::tools::unload_step();
}
extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* host,KilnOwner owner,KilnPluginInfo* info) {
    if(!host || host->abi_version!=KILN_ABI_VERSION || host->size<sizeof(KilnApi) || !info)return KILN_ERR_UNAVAILABLE;
    api=host;service_owner=owner;
    kiln::gate::functions::bind_from(host);
    info->id=str(KILN_TOOLS_SERVICE);info->version=str("1");info->on_ready=&ready;info->on_unload=&shutdown;
    const auto result=api->register_service(owner,str(KILN_TOOLS_SERVICE),&table);
#if KILN_TOOLS_PRESENTATION
    if(result==KILN_OK)return api->register_service(owner,str(KILN_UI_AMMO_SERVICE),kiln_tools_ammo_api());
#endif
    return result;
}
