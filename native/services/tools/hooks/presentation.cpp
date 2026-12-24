// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
// gate: raw-function resolves non-function anchors (tools/BrushQuery, ui/AmmoCycleReturn, ui/AmmoSelectReturn, ui/AmmoItemLookup, ui/AmmoItemMap)
#include "../presentation_api.h"
#include "../presentation.h"
#include "../held_observer.h"
#include "../brush_frame.h"
#include "../brush_trace.h"
#include "../code_conflict.h"
#include "../internal.h"
#include "../impact_binding.h"
// identity: tools' own entry tools.rootIdentity (tools/RootIdentity, tools.identity), never content.itemShown (A2 C1)
#include "game_functions/tools.g.h"
#include "game_functions/ui.g.h"
#include "kiln_hook.hpp"
#include "kiln_mid_frames.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_world.h"
#include "../ammo_runtime.h"
#include "../unload_step.h"
#include <deque>
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <map>
#include <mutex>
#include <optional>
#include <string>

namespace {
namespace gf = kiln::gate::functions;
using namespace kiln::tools;
const KilnApi* api{};
const KilnHooksApi* hooks{};
const KilnGateFunctionsApi* gf_api{};
KilnOwner child{}, parent_owner{};
KilnHandle retiring{};
Registry families;
std::mutex gate;
struct Registration { KilnOwner owner; uint32_t tool; std::vector<uint32_t> ids; };
std::map<KilnHandle,Registration> registrations;
std::map<uint32_t,std::array<uint8_t,16>> identities;
KilnHandle next_handle=1;
// Process-resident subscription handle with a trivial destructor: explicit reset() unsubscribes on shutdown/rollback,
// while DLL_PROCESS_DETACH never calls back into kiln-core under the loader lock.
struct ManualSub {
    const KilnGateFunctionsApi* api{};
    KilnHandle handle{};
    void assign(const KilnGateFunctionsApi* a,gf::Subscription&& s) noexcept {
        reset();
        if(s.ok()){api=a;handle=s.detach();}
    }
    void reset() noexcept {
        if(api&&handle&&api->unsubscribe)api->unsubscribe(handle);
        api=nullptr;handle=0;
    }
    explicit operator bool() const noexcept {return handle!=0;}
};
ManualSub lookup_sub, preview_before_sub, preview_after_sub, identity_before_sub, identity_after_sub;
ManualSub selector_body_sub, selector_done_sub; // tools.materialSelector's two taps (NEVER entry-hooked!)
ManualSub brush_frame_sub;
std::atomic<uintptr_t> brush_query_resume{};
std::atomic<const BrushFrameLayout*> brush_frame_layout{&kBrushFrameLegacy};
BrushTrace brush_trace;
const KilnClientApi* trace_client{};
KilnHandle trace_tick_handle{};
std::chrono::steady_clock::time_point trace_published{};
HeldObserver held_observer;
std::atomic<KilnToolHeldItemProvider> held_provider{};
std::shared_ptr<const Family> held_family() {
    const auto provider=held_provider.load(std::memory_order_acquire);
    const auto item=provider?provider():held_observer.current();
    return families.family(families.root(item));
}
uint32_t fnv(const uint8_t* bytes,size_t length) {uint32_t h=0x811c9dc5u;for(size_t i=0;i<length;++i)h=(h^bytes[i])*0x01000193u;return h;}
uint32_t text_tag(const std::array<uint8_t,16>& identity,const char* purpose) {
    auto guid=identity;const auto hash=fnv(reinterpret_cast<const uint8_t*>(purpose),std::strlen(purpose));
    for(unsigned i=0;i<4;++i)guid[i]^=uint8_t(hash>>(i*8));guid[15]^=0x4b;return fnv(guid.data(),guid.size());
}
bool required_hooks(const KilnToolFamilyAction& action) {
    if(action.mode==KILN_TOOL_MODE_NONE)return true;
    if(!kiln_tools_hook_installed(KILN_TOOL_HOOK_EDGE_CHECK))return false;
    if(action.mode==KILN_TOOL_MODE_REMOVE)return kiln_tools_hook_installed(KILN_TOOL_HOOK_KERNEL_FILTER)&&kiln_tools_hook_installed(KILN_TOOL_HOOK_BUILDING_SUPPRESS);
    return action.mode==KILN_TOOL_MODE_ADD&&kiln_tools_hook_installed(KILN_TOOL_HOOK_COST)&&kiln_tools_hook_installed(KILN_TOOL_HOOK_MATERIAL_LOOKUP)&&
        kiln_tools_hook_installed(KILN_TOOL_HOOK_HISTORY_COST);
}
bool valid_action(const KilnToolFamilyAction& action) {
    if(action.mode>KILN_TOOL_MODE_ADD||action.reserved||action.flags!=KILN_TOOL_TERRAIN_ONLY||!action.program)return false;
    if(action.remove_cells[0]&1)return false;
    for(unsigned i=16;i<32;++i)if(action.remove_cells[i])return false;
    if(action.mode!=KILN_TOOL_MODE_REMOVE)for(auto cell:action.remove_cells)if(cell)return false;
    return true;
}
void remove_locked(const Registration& value) {
    kiln_tools_unbind_programs(value.owner,value.tool); // close admission before removing policy snapshots
    for(auto item:value.ids)kt::unbind_tool(item);
    families.remove(value.owner,value.tool);
    identities.erase(value.tool);
}
void KILN_CALL owner_retiring(KilnOwner owner,void*) {
    ammo::retire(owner);
    std::lock_guard lock(gate);
    for(auto i=registrations.begin();i!=registrations.end();) {
        if(i->second.owner!=owner){++i;continue;}
        remove_locked(i->second);i=registrations.erase(i);
    }
}
void KILN_CALL noop_tick(const KilnTickInfo*,void*) {}
bool copy_game_value(void* out,const void* source,size_t size) noexcept {
    if(!source)return false;
#ifdef _WIN32
    __try {
#endif
        std::memcpy(out,source,size);return true;
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {return false;}
#endif
}
uint32_t presentation_item(const uint32_t* item) noexcept {
    uint32_t value=0;return copy_game_value(&value,item,sizeof value)?value:0;
}
bool filter_selector_view(SelectorGroup* group,const std::vector<Material>& pool,size_t selected_offset,size_t valid_offset) noexcept {
#ifdef _WIN32
    __try {
#endif
        return filter_selector(*group,pool,selected_offset,valid_offset);
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {return false;}
#endif
}
bool filter_preview_view(PreviewOwner* out,const std::vector<Material>& pool) noexcept {
#ifdef _WIN32
    __try {
#endif
        return filter_preview(*out,pool);
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {return false;}
#endif
}
void clear_selector_view(SelectorGroup* group,size_t selected_offset,size_t valid_offset) noexcept {
#ifdef _WIN32
    __try {
#endif
        group->count=0;
        if(selected_offset>=offsetof(SelectorGroup,inline_rows)&&valid_offset>=selected_offset&&valid_offset-selected_offset>=sizeof(uint64_t)) {
            const uint64_t zero_selected=0;const uint8_t zero_valid=0;
            auto* bytes=reinterpret_cast<uint8_t*>(group);
            std::memcpy(bytes+selected_offset,&zero_selected,sizeof zero_selected);
            std::memcpy(bytes+valid_offset,&zero_valid,sizeof zero_valid);
        }
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {}
#endif
}
void clear_preview_view(PreviewOwner* out) noexcept {
#ifdef _WIN32
    __try {
#endif
        out->view=nullptr;out->view_count=0;out->owned.count=0;out->selected_item=0;out->selected_count=0;
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) {}
#endif
}

void on_lookup_before(gf::tools::terrainConfigLookup::BeforeEvent& ev) {
    const auto* policy=kiln_tools_active_policy();
    if(policy&&policy->mode==KILN_TOOL_POLICY_ADD) {
        bool allowed=false;
        if(policy->pool_count<=64&&policy->pool)for(uint32_t i=0;i<policy->pool_count;++i)if(policy->pool[i].cell==ev.materialId){allowed=true;break;}
        if(!allowed)ev.cancel(nullptr);
    }
}
// tools/MaterialSelector (C 0x40e5d0, void(groups, access, currentOnly)) builds the picker's seven groups. Kiln's two halves
// of it run inside the function, never at its entry: other mods find it by its first bytes (Building Tools 0.34.0 by its
// first 35, once, 4 s after it loads; it then checks bytes up to + 0xa7a and redirects the finalizer's call at + 0xa76),
// and an entry hook hid it from them ("full material list no", "partial area actions: not available"; XHL, 2026-11-25).
// selector_enter runs at tools/MaterialSelectorBody (+ 0x23, the first instruction after the prologue: rcx the groups, rdx
// the access, r8b currentOnly) and selector_leave at tools/MaterialSelectorDone (+ 0xa8a, the epilogue's first
// instruction: after the finalizer, on every path to the one ret; rsi still holds the groups). The function's rsp is the
// same at both sites and pairs them (kiln::MidFrames). presentation_sigdb_test.py checks all of this on the client.
struct SelectorCall {
    SelectorCall(SelectorGroup* g,void* a,uint8_t current_only):groups(g),access(a),ammo_frame(g,a,current_only),family(selector_family(a)) {}
    // A quiet-tick owned observation, sampled once per entry. Never borrow another preview's identity or policy TLS.
    static std::shared_ptr<const Family> selector_family(void* access) {
        auto family=held_family();
        // Access[15] is this update's resolved held ItemInfo, also used by the native category routing.
        // A previous Post sample must not filter a vanilla item selected later in the same client step.
        const uint32_t* item=nullptr;
        if(family&&(!access||!copy_game_value(&item,static_cast<const uint8_t*>(access)+ammo::held_info_offset(),sizeof item)||
            families.root(presentation_item(item))!=family->tool))family.reset();
        return family;
    }
    SelectorGroup* groups;void* access;
    kt::ToolPolicyScope no_impact_policy{nullptr}; // the game's selector body runs without a tool policy
    ammo::Frame ammo_frame;
    std::shared_ptr<const Family> family;
};
thread_local kiln::MidFrames<SelectorCall> selector_calls;
// The first half, before the game's selector body (frame: the function's rsp).
void selector_enter(SelectorGroup* groups,void* access,uint8_t current_only,uintptr_t frame) noexcept {
    selector_calls.enter(frame,groups,access,current_only);
}
// The second half, after it: groups is what the function holds there (rsi); another value is not this call's.
void selector_leave(uintptr_t frame,SelectorGroup* groups) noexcept {
    SelectorCall* call=selector_calls.leave(frame);
    if(!call)return;
    if(call->groups==groups) {
        ammo::after(call->ammo_frame,call->groups,call->access);
        // Blueprint category10 + BuildTool3 + vanilla TerrainMaterials selects group2 before Overgrowth flags.
        // The other six groups (arrows, spells, wall, roof, vanilla Overgrowth, bait) remain untouched.
        if(call->groups&&call->family) {
            auto* terrain_group=ammo::group_at(call->groups,2);
            const size_t sel_off=ammo::selected_offset(),val_off=ammo::valid_offset();
            if(!filter_selector_view(terrain_group,call->family->materials,sel_off,val_off))
                clear_selector_view(terrain_group,sel_off,val_off);
        }
        // Last: the lists as the game's selection input will read them (kiln.ui.ammo v2 list).
        ammo::observe(call->ammo_frame,call->groups,call->access);
    }
    selector_calls.pop();
}
void on_selector_body(const gf::tools::materialSelector::tap_body::Event& ev) {
    selector_enter(static_cast<SelectorGroup*>(ev.groups),ev.access,ev.currentOnly,reinterpret_cast<uintptr_t>(ev.frameRsp));
}
void on_selector_done(const gf::tools::materialSelector::tap_done::Event& ev) {
    selector_leave(reinterpret_cast<uintptr_t>(ev.frameRsp),static_cast<SelectorGroup*>(ev.selectorState));
}
void report_caps();
void mark_refused(uint32_t hook_id);
// Hot path: every frame the picker draws. Each exit is counted (relaxed atomics); nothing here allocates or logs.
void on_brush_query_frame(gf::tools::brushQueryFrame::tap_queryFrame::ModifyEvent& ev) {
    const auto resume=brush_query_resume.load(std::memory_order_acquire);
    const auto* layout=brush_frame_layout.load(std::memory_order_acquire);
    if(!resume||!layout){brush_trace.record(BrushFrameExit::Disabled);return;}
    const auto family=held_family();
    if(!family){brush_trace.record(BrushFrameExit::NoFamily);return;}
    std::array<uint8_t,16> guid{};
    {std::lock_guard lock(gate);const auto i=identities.find(family->tool);
     if(i==identities.end()){brush_trace.record(BrushFrameExit::NoIdentity);return;}guid=i->second;}
    // (std::min): brush_frame.h includes <windows.h>, whose min macro the native suites (test-ammo.ps1, no NOMINMAX) keep.
    std::array<uint32_t,brush_family_capacity> items{};const size_t count=(std::min)(items.size(),family->brushes.size());
    for(size_t i=0;i<count;++i)items[i]=family->brushes[i].item;
    const auto outcome=patch_brush_frame(
        {reinterpret_cast<uintptr_t>(ev.stackPtr),reinterpret_cast<uintptr_t>(ev.frameBase),
         reinterpret_cast<uintptr_t>(ev.arg1),reinterpret_cast<uintptr_t>(ev.arg2),
         reinterpret_cast<uintptr_t>(ev.arg3),reinterpret_cast<uintptr_t>(ev.arg4)},
        family->tool,guid,{items.data(),count},*layout);
    brush_trace.record(outcome);
    if(outcome.result==BrushFrameResult::WriteFault) {
        ev.nextIp=reinterpret_cast<void*>(resume); // Skip only this query after a partial write; its fresh output remains empty.
        brush_query_resume.store(0,std::memory_order_release);
        mark_refused(KILN_TOOL_HOOK_BRUSH_PICKER);
        kiln_tools_report_hook(KILN_TOOL_HOOK_BRUSH_PICKER,0);report_caps();
    }
}
struct PreviewFrame {
    std::optional<kt::ToolPolicyScope> no_impact_policy;
    std::shared_ptr<const Family> family;
    void* out{};
    const void* item_ptr{};
    void reset() noexcept {family.reset();out=nullptr;item_ptr=nullptr;no_impact_policy.reset();}
};
struct PreviewStack {
    std::array<PreviewFrame,8> frames{};
    size_t depth=0;
    PreviewFrame* push() noexcept {return depth<frames.size()?&frames[depth++]:nullptr;}
    PreviewFrame* top() noexcept {return depth?&frames[depth-1]:nullptr;}
    void pop() noexcept {if(depth)frames[--depth].reset();}
};
thread_local PreviewStack preview_frames;

void on_preview_before(gf::tools::materialPreview::BeforeEvent& ev) {
    PreviewFrame* pf=preview_frames.push();
    if(!pf)return;
    pf->no_impact_policy.emplace(static_cast<const KilnToolPolicyView*>(nullptr));
    pf->out=ev.out;
    pf->item_ptr=ev.itemPtr;
    // Capture this invocation's explicit item identity before the original runs. A nested item-presentation
    // constructor cannot lend its family to this call; only the owned immutable metadata stays pinned.
    pf->family=families.family(families.root(presentation_item(static_cast<const uint32_t*>(ev.itemPtr))));
}
void on_preview_after(gf::tools::materialPreview::AfterEvent& ev) {
    PreviewFrame* pf=preview_frames.top();
    if(!pf||pf->out!=ev.out||pf->item_ptr!=ev.itemPtr)return;
    auto* result=static_cast<PreviewOwner*>(ev.result());
    if(!ev.cancelled()&&result&&pf->family&&!filter_preview_view(result,pf->family->materials))clear_preview_view(result);
    preview_frames.pop();
}

struct RootIdentity {uint32_t item,name,description;uint8_t present,reserved[3];};
static_assert(sizeof(RootIdentity)==16);
struct IdentityFrame {
    std::optional<kt::ToolPolicyScope> no_impact_policy;
    void* out{};
    const void* item{};
    void reset() noexcept {out=nullptr;item=nullptr;no_impact_policy.reset();}
};
struct IdentityStack {
    std::array<IdentityFrame,8> frames{};
    size_t depth=0;
    IdentityFrame* push() noexcept {return depth<frames.size()?&frames[depth++]:nullptr;}
    IdentityFrame* top() noexcept {return depth?&frames[depth-1]:nullptr;}
    void pop() noexcept {if(depth)frames[--depth].reset();}
};
thread_local IdentityStack identity_frames;

void on_identity_before(gf::tools::rootIdentity::BeforeEvent& ev) {
    IdentityFrame* idf=identity_frames.push();
    if(idf) {
        idf->no_impact_policy.emplace(static_cast<const KilnToolPolicyView*>(nullptr));
        idf->out=ev.out;
        idf->item=ev.item;
    }
    auto* out=static_cast<RootIdentity*>(ev.out);
    const auto* item=static_cast<const uint32_t*>(ev.item);
    if(out&&item) {
        const auto root=families.root(presentation_item(item));
        if(root) {
            std::array<uint8_t,16> guid{};
            {std::lock_guard lock(gate);auto i=identities.find(root);if(i!=identities.end())guid=i->second;}
            if(fnv(guid.data(),guid.size())==root) {
                const RootIdentity value{root,text_tag(guid,"kiln.item.name"),text_tag(guid,"kiln.item.description"),1,{}};
                if(copy_game_value(out,&value,sizeof value)){ev.cancel(out);return;}
            }
        }
    }
}
void on_identity_after(gf::tools::rootIdentity::AfterEvent& ev) {
    IdentityFrame* idf=identity_frames.top();
    if(idf&&idf->out==ev.out&&idf->item==ev.item)identity_frames.pop();
}

// Compare verified original bytes, not live detour bytes. Managed chains are valid on reinstall. Both proofs below
// read the exe file's bytes and match them with the pattern; they differ only in what the live code at the address may be.
// qualify: the live code is the file's, or Kiln's own detours and patches over it (ORIGINAL or MANAGED). For a function
// Kiln hooks, patches or calls, and for bytes inside a region it relies on: another module's change there refuses it.
// qualify_layout: for a function Kiln only READS as the proof of a layout, never hooks, patches or calls (the ammo lookup
// and its map: the proof is that their original bytes read the registry the way Kiln does, and the call between them
// lands on the map). Another module's hook or patch there (KILN_CODE_FOREIGN) changes nothing the proof says, so it passes;
// KILN_CODE_UNKNOWN (live bytes unreadable or changing, Kiln's own record broken) and an error still refuse.
// foreign_size (optional): the matched range length when only another module's change over the live code
// (KILN_CODE_FOREIGN) refused the proof, so a caller can say that it is a conflict and with whom.
bool qualify_bytes(uintptr_t address,const char* pattern,bool allow_foreign,size_t* foreign_size=nullptr) {
    if(foreign_size)*foreign_size=0;
    if(!hooks||!hooks->read_original||!hooks->code_state)return false;
    std::vector<int> bytes;
    for(const char* p=pattern;*p;) {
        while(*p==' ')++p;if(!*p)break;
        if(p[0]=='?'&&p[1]=='?'){bytes.push_back(-1);p+=2;continue;}
        auto hex=[](char c)->int{return c>='0'&&c<='9'?c-'0':c>='A'&&c<='F'?c-'A'+10:-1;};
        if(!p[1]||hex(p[0])<0||hex(p[1])<0)return false;bytes.push_back(hex(p[0])*16+hex(p[1]));p+=2;
    }
    std::vector<uint8_t> original(bytes.size());uint32_t state=KILN_CODE_UNKNOWN;uint64_t generation=0;
    if(bytes.empty()||hooks->read_original(address,original.data(),original.size())!=KILN_OK||hooks->code_state(address,original.size(),&state,&generation)!=KILN_OK)return false;
    for(size_t i=0;i<bytes.size();++i)if(bytes[i]>=0&&original[i]!=bytes[i])return false;
    if(state==KILN_CODE_FOREIGN&&!allow_foreign){if(foreign_size)*foreign_size=bytes.size();return false;}
    return state==KILN_CODE_ORIGINAL||state==KILN_CODE_MANAGED||(allow_foreign&&state==KILN_CODE_FOREIGN);
}
bool qualify(uintptr_t address,const char* pattern) {return qualify_bytes(address,pattern,false);}
bool qualify_layout(uintptr_t address,const char* pattern) {return qualify_bytes(address,pattern,true);}

// ---- kiln#265: a hook another module's change kept off is a conflict, with the module named ----
std::mutex conflict_lock;
std::array<std::string,KILN_TOOL_HOOK_COUNT> hook_conflicts; // per hook: the row text of the conflict that refused it, else empty
std::array<bool,KILN_TOOL_HOOK_COUNT> hook_refused{}; // per hook: subscribe/owner creation refused after qualification, or runtime fault
void clear_conflicts() {std::lock_guard lock(conflict_lock);for(auto& c:hook_conflicts)c.clear();hook_refused.fill(false);}
std::string conflict_of(uint32_t hook_id) {
    std::lock_guard lock(conflict_lock);
    return hook_id<hook_conflicts.size()?hook_conflicts[hook_id]:std::string();
}
void mark_refused(uint32_t hook_id) {
    std::lock_guard lock(conflict_lock);
    if(hook_id<hook_refused.size())hook_refused[hook_id]=true;
}
bool refused_of(uint32_t hook_id) {
    std::lock_guard lock(conflict_lock);
    return hook_id<hook_refused.size()&&hook_refused[hook_id];
}
// qualify() across one or more exact original-byte variants for `hook_id`. When another module's change over the live code
// is all that refuses a matching variant, the hook's capability rows say "conflict" and name the module (KILN_CAP_REASON_CONFLICT).
template<size_t N>
int qualify_hook_any(uint32_t hook_id,const char* symbol,uintptr_t address,const char* const (&patterns)[N]) {
    size_t foreign_size=0;
    for(size_t i=0;i<N;++i) {
        size_t size=0;
        if(qualify_bytes(address,patterns[i],false,&size))return int(i);
        if(size)foreign_size=size;
    }
    if(foreign_size&&hook_id<KILN_TOOL_HOOK_COUNT) try {
        const std::string text=kt::CodeConflict{symbol,address,foreign_size}.describe(api);
        {std::lock_guard lock(conflict_lock);hook_conflicts[hook_id]=text;}
        if(api&&api->log){const std::string line="tools: "+text;api->log(parent_owner,KILN_LOG_WARN,{line.data(),line.size()});}
    } catch(...) {}
    return -1;
}
bool qualify_hook(uint32_t hook_id,const char* symbol,uintptr_t address,const char* pattern) {
    const char* patterns[]={pattern};
    return qualify_hook_any(hook_id,symbol,address,patterns)>=0;
}
// Client Post: a change of the picker frame's state becomes one log line and the tools.brush_families text, at most once a
// second. The line names the state now and how many changes it stands for, then every counter so far.
void publish_brush_trace() {
    if(!brush_trace.pending()||!api)return;
    const auto now=std::chrono::steady_clock::now();
    if(trace_published.time_since_epoch().count()&&now-trace_published<std::chrono::seconds(1))return;
    BrushFrameExit state{};uint64_t covered=0;
    if(!brush_trace.take(&state,&covered))return;
    trace_published=now;
    try {
        std::string line=std::string("tools: brush picker: ")+brush_exit_name(state)+" ("+brush_exit_meaning(state)+")";
        if(covered>1)line+="; "+std::to_string(covered)+" state changes since the last line";
        line+="; frames: "+brush_trace.summary();
        if(api->log)api->log(parent_owner,state==BrushFrameExit::WriteFault||state==BrushFrameExit::ReadFault?KILN_LOG_WARN:KILN_LOG_INFO,{line.data(),line.size()});
        report_caps();
    } catch(...) {}
}
void KILN_CALL trace_tick(const KilnTickInfo*,void*) {publish_brush_trace();}
void report_caps() {
    if(!api||!api->service||!parent_owner)return;
    const auto* caps=static_cast<const KilnCapsApi*>(api->service({KILN_CAPS_SERVICE,sizeof(KILN_CAPS_SERVICE)-1},KILN_CAPS_VERSION));
    if(!caps||!caps->report)return;
    KilnBuildInfo build{};build.size=sizeof build;
    const bool online=api->build_info&&api->build_info(&build)==KILN_OK;
    const bool enabled=online&&build.verified&&build.hooks_enabled;
    constexpr char pres_qual[]="qualified/tools.presentation";
    const bool pres_qualified=enabled&&api->feature&&api->feature({pres_qual,sizeof pres_qual-1});
    std::string brush_frames;
    try {if(brush_trace.any())brush_frames="; picker frames: "+brush_trace.summary();} catch(...) {}
    // conflict_hook: the hook whose refusal/conflict names this row's failure (KILN_TOOL_HOOK_COUNT: none)
    auto report=[&](const char* name,bool installed,const char* missing,const char* refused_why=nullptr,bool client_only=true,uint32_t conflict_hook=KILN_TOOL_HOOK_COUNT,bool needs_pres_qual=false) {
        const bool wrong_side=client_only&&build.side!=KILN_SIDE_CLIENT;
        const bool ready=enabled&&!wrong_side&&installed;
        const bool ammo_fault=std::strncmp(name,"ui.ammo.",8)==0&&ammo::failed();
        const bool unqualified=needs_pres_qual&&!pres_qualified;
        const std::string conflict=ready||ammo_fault||!online||wrong_side||!enabled||unqualified?std::string():conflict_of(conflict_hook);
        const bool refused=!ready&&!ammo_fault&&online&&!wrong_side&&enabled&&!unqualified&&conflict.empty()&&refused_of(conflict_hook);
        const uint32_t reason=ammo_fault?KILN_CAP_REASON_FAULTED:!online?KILN_CAP_REASON_OFFLINE:wrong_side?KILN_CAP_REASON_WRONG_SIDE:!enabled?KILN_CAP_REASON_POLICY:
            unqualified?KILN_CAP_REASON_POLICY:!conflict.empty()?KILN_CAP_REASON_CONFLICT:refused?KILN_CAP_REASON_FAULTED:KILN_CAP_REASON_SYMBOL_MISSING;
        const char* why=ammo_fault?"ammunition adapter faulted; native equip of its synthetic rows remains suppressed":ready?"qualified native presentation adapter installed":!online?"no game in this process":wrong_side?"tool presentation is client-only":!enabled?"hooks are disabled by the build policy":unqualified?"this game build is not qualified for tools.presentation":!conflict.empty()?conflict.c_str():refused&&refused_why?refused_why:missing;
        std::string text(why);
        if(!brush_frames.empty()&&std::strcmp(name,"tools.brush_families")==0)try {text+=brush_frames;} catch(...) {}
        caps->report(parent_owner,{name,std::strlen(name)},ready?KILN_CAP_AVAILABLE:KILN_CAP_UNAVAILABLE,ready?KILN_CAP_REASON_NONE:reason,{text.data(),text.size()});
    };
    report("ui.ammo.list",ammo::available(),"exact selector/finalizer/pick mapping, stable client ECS reader or client item catalog adapter is unavailable");
    report("ui.ammo.pick",ammo::available(),"native pick suppression and backpack-source validation are not qualified or installed");
    report("tools.material_lookup",kiln_tools_hook_installed(KILN_TOOL_HOOK_MATERIAL_LOOKUP),"scoped terrain material lookup symbol or original entry bytes did not qualify","scoped terrain material lookup hook was refused or its owner could not be created",false,KILN_TOOL_HOOK_MATERIAL_LOOKUP,true);
    report("tools.material_picker",online&&build.side==KILN_SIDE_CLIENT&&kiln_tools_hook_installed(KILN_TOOL_HOOK_SELECTOR_BUILDER),"material selector taps or owned held-tool observer mapping is unavailable","material selector hook was refused or its owner could not be created",true,KILN_TOOL_HOOK_SELECTOR_BUILDER,true);
    kiln_tools_material_report(caps,parent_owner,online,enabled,pres_qualified); // tools.material_snapshot (material_runtime.inl)
    report("tools.preview",online&&build.side==KILN_SIDE_CLIENT&&kiln_tools_hook_installed(KILN_TOOL_HOOK_PREVIEW),"owned preview constructor symbol or original entry bytes did not qualify","owned preview constructor hook was refused or its owner could not be created",true,KILN_TOOL_HOOK_PREVIEW,true);
    report("tools.brush_families",online&&build.side==KILN_SIDE_CLIENT&&kiln_tools_hook_installed(KILN_TOOL_HOOK_BRUSH_PICKER),"caller-scoped brush frame, query bytes or owned held-tool observer mapping is unavailable","brush-frame hook was refused or faulted at runtime",true,KILN_TOOL_HOOK_BRUSH_PICKER,true);
    report("tools.identity",online&&build.side==KILN_SIDE_CLIENT&&kiln_tools_hook_installed(KILN_TOOL_HOOK_IDENTITY),"root identity symbol or original entry bytes did not qualify","root identity hook was refused or its owner could not be created",true,KILN_TOOL_HOOK_IDENTITY,true);
}
constexpr char kLookupPattern[]="4C 8B 51 38 4D 85 D2 74 ?? 45 8B 5A 04 33 C9 4D 85 DB 74 ?? 4D 63 0A 45 33 C0 66 0F 1F 44 00 00 45 85 C9 75 ?? 33 C0 EB ?? 4B 8D 04 0A 49 03 C0 38 10 74 ?? 48 FF C1 49 81 C0 B8 00 00 00";
// Legacy client 26430625 (64 inline rows, 0x750 stack) and expanded client 27410447 (105 inline rows, 0xb30 stack).
constexpr char kPreviewPattern[]="48 89 5C 24 20 4C 89 44 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 B0 F9 FF FF 48 81 EC 50 07 00 00";
// kiln-game-value: kept: client 27410447 tools/MaterialPreview entry bytes (105 inline rows, 0xb30 stack), checked against original bytes under qualified/tools.presentation and presentation_sigdb_test.py
constexpr char kPreviewPatternExpanded[]="48 89 5C 24 20 4C 89 44 24 18 48 89 4C 24 08 55 56 57 41 54 41 55 41 56 41 57 48 8D AC 24 D0 F5 FF FF 48 81 EC 30 0B 00 00";
// Legacy client 26430625 (+0x5d8) and expanded client 27410447 (+0x5dc).
constexpr char kIdentityPattern[]="48 89 5C 24 20 56 48 83 EC 20 48 8B F1 48 85 D2 0F 84 ?? ?? ?? ?? 8B 82 D8 05 00 00";
// kiln-game-value: kept: client 27410447 tools/RootIdentity entry bytes (+0x5dc), checked against original bytes under qualified/tools.presentation and presentation_sigdb_test.py
constexpr char kIdentityPatternExpanded[]="48 89 5C 24 20 56 48 83 EC 20 48 8B F1 48 85 D2 0F 84 ?? ?? ?? ?? 8B 82 DC 05 00 00";
// Caller site-7 patterns for tools/BrushQueryFrame: legacy client 26430625 (0xc3fe11) and expanded client 27410447 (0xc4db45).
constexpr char kBrushSitePatternLegacy[]="0F 29 85 00 01 00 00 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 8B 88 C8 00 00 00 48 81 C1 E0 A7 00 00 E8 ?? ?? ?? ?? 89 45 74";
// kiln-game-value: kept: client 27410447 tools/BrushQueryFrame site-7 bytes (0xc4db45), checked against original bytes under qualified/tools.presentation and presentation_sigdb_test.py
constexpr char kBrushSitePatternExpanded[]="0F 29 85 10 01 00 00 E8 ?? ?? ?? ?? 48 8B 05 ?? ?? ?? ?? 48 8B 88 C8 00 00 00 48 81 C1 30 AC 00 00 E8 ?? ?? ?? ?? 89 85 84 00 00 00";
constexpr char kBrushQueryPattern[]="4C 89 44 24 18 48 89 54 24 10 55 53 56 41 54 41 55 41 57 48 8D 6C 24 D1 48 81 EC C8 00 00 00";
#include "../ammo_runtime.inl"
// tools/MaterialSelector's two halves (selector_enter): the function qualified by its first bytes as the game wrote them,
// each site by its own instructions, both inside it. The site after the body goes in first, so a call that is inside the
// body while the taps go in finds no first half at the second site and stays the game's. NEVER entry-hook MaterialSelector!
bool install_selector() {
    namespace ms = gf::tools::materialSelector;
    constexpr char body_symbol[]="tools/MaterialSelectorBody",done_symbol[]="tools/MaterialSelectorDone";
    if(!gf_api||!api->feature||!api->feature({"qualified/ui.ammo.list",22}))return false;
    const uintptr_t fn=ms::address(gf_api),body=ms::tap_body::address(gf_api),done=ms::tap_done::address(gf_api);
    if(!fn||!body||!done||body<=fn||done<=body)return false;
    auto check_foreign=[&](const char* symbol,uintptr_t addr,size_t len) -> bool {
        uint32_t state=KILN_CODE_UNKNOWN;uint64_t gen=0;
        if(hooks&&hooks->code_state&&hooks->code_state(addr,len,&state,&gen)==KILN_OK&&state==KILN_CODE_FOREIGN) {
            try {
                const std::string text=kt::CodeConflict{symbol,addr,len}.describe(api);
                {std::lock_guard lock(conflict_lock);hook_conflicts[KILN_TOOL_HOOK_SELECTOR_BUILDER]=text;}
                if(api&&api->log){const std::string line="tools: "+text;api->log(parent_owner,KILN_LOG_WARN,{line.data(),line.size()});}
            } catch(...) {}
            return true;
        }
        return false;
    };
    if(check_foreign(done_symbol,done,8)||check_foreign(body_symbol,body,7))return false;
    selector_done_sub.assign(gf_api,ms::tap_done::observe(gf_api,child,&on_selector_done,0,KILN_GF_SUB_CHECKED,done_symbol));
    if(!selector_done_sub){mark_refused(KILN_TOOL_HOOK_SELECTOR_BUILDER);return false;}
    selector_body_sub.assign(gf_api,ms::tap_body::observe(gf_api,child,&on_selector_body,0,KILN_GF_SUB_CHECKED,body_symbol));
    if(selector_body_sub)return true;
    selector_done_sub.reset();mark_refused(KILN_TOOL_HOOK_SELECTOR_BUILDER);return false;
}
bool install_brush_frame() {
    namespace bq = gf::tools::brushQueryFrame;
    uintptr_t query=0;
    constexpr char site_symbol[]="tools/BrushQueryFrame",query_symbol[]="tools/BrushQuery";
    constexpr const char* site_patterns[]={kBrushSitePatternLegacy,kBrushSitePatternExpanded};
    const uintptr_t site=gf_api?bq::tap_queryFrame::address(gf_api):0;
    // A successful tap lets the game call BrushQuery with our tags and up to 16 rows already in the inline array.
    // It relies on the callee appending nothing and sorting those rows (patch_brush_frame). Check both live ranges.
    if(site<7||
       api->symbol({query_symbol,sizeof query_symbol-1},&query)!=KILN_OK||!query)return false;
    const int site_variant=qualify_hook_any(KILN_TOOL_HOOK_BRUSH_PICKER,site_symbol,site-7,site_patterns);
    if(site_variant<0||!qualify_hook(KILN_TOOL_HOOK_BRUSH_PICKER,query_symbol,query,kBrushQueryPattern))return false;
    uint8_t call[5]{};int32_t relative=0;
    if(hooks->read_original(site,call,sizeof call)!=KILN_OK||call[0]!=0xe8)return false;
    std::memcpy(&relative,call+1,4);
    if(int64_t(site)+5+relative!=int64_t(query))return false;
    brush_frame_layout.store(site_variant==1?&kBrushFrameExpanded:&kBrushFrameLegacy,std::memory_order_release);
    brush_query_resume.store(site+5,std::memory_order_release);
    brush_frame_sub.assign(gf_api,bq::tap_queryFrame::modify(gf_api,child,&on_brush_query_frame,0,KILN_GF_SUB_CHECKED,site_symbol));
    if(brush_frame_sub)return true;
    brush_query_resume.store(0,std::memory_order_release);
    brush_frame_layout.store(&kBrushFrameLegacy,std::memory_order_release);
    mark_refused(KILN_TOOL_HOOK_BRUSH_PICKER);return false;
}
}

void kiln_tools_presentation_set_held_provider(KilnToolHeldItemProvider provider) {
    held_provider.store(provider,std::memory_order_release);
}
void kiln_tools_presentation_set_ammo_trace(bool on) {ammo::trace.enable(on);}
namespace {
const char* mode_name(uint32_t mode) {return mode==KILN_TOOL_MODE_REMOVE?"Remove":mode==KILN_TOOL_MODE_ADD?"Add":"none";}
// One line per published family (kiln#133): this process binds the family's programs, so its strokes reach the trace.
void log_bound(const KilnToolFamilyDef& definition) noexcept {
    if(!api||!api->log)return;
    try {
        char tail[200];
        std::snprintf(tail,sizeof tail,": actions bound: primary %s (program 0x%08x), secondary %s (program 0x%08x), %u brushes; "
            "strokes are traced on tools.actions",mode_name(definition.primary.mode),definition.primary.program,
            mode_name(definition.secondary.mode),definition.secondary.program,definition.brush_count);
        const std::string line="tools: "+std::string(definition.name.ptr,definition.name.len)+tail;
        api->log(parent_owner,KILN_LOG_INFO,{line.data(),line.size()});
    } catch(...) {}
}
}
KilnResult KILN_CALL kiln_tools_define_family(KilnOwner owner,const KilnToolFamilyDef* definition,KilnHandle* out) {
    if(out)*out=0;
    if(!definition||!out||!owner||definition->size<sizeof(KilnToolFamilyDef)||!definition->tool||definition->reserved||definition->reserved2||definition->reserved3||
        definition->material_count>64||definition->brush_count<1||definition->brush_count>64||(!definition->materials&&definition->material_count)||!definition->brushes||
        !definition->name.ptr||definition->name.len<1||definition->name.len>1024||definition->description.len>16384||(!definition->description.ptr&&definition->description.len)||
        !valid_action(definition->primary)||!valid_action(definition->secondary)||fnv(definition->identity,16)!=definition->tool)return KILN_ERR_INVALID_ARGUMENT;
    if(!api||!hooks||!required_hooks(definition->primary)||!required_hooks(definition->secondary))return KILN_ERR_UNAVAILABLE;
    {std::lock_guard lock(gate);if(!child||!retiring)return KILN_ERR_UNAVAILABLE;}
    KilnHandle lease=0;auto alive=api->subscribe_tick(owner,KILN_TICK_PRE,&noop_tick,nullptr,&lease);if(alive!=KILN_OK)return alive;api->unsubscribe(lease);
    try {
        Family family{definition->tool,std::string(definition->name.ptr,definition->name.len),std::string(definition->description.ptr?definition->description.ptr:"",definition->description.len),{}, {}};
        std::vector<KilnToolPoolEntry> pool;pool.reserve(definition->material_count);
        for(uint32_t i=0;i<definition->material_count;++i) {
            const auto& entry=definition->materials[i];if(entry.reserved)return KILN_ERR_INVALID_ARGUMENT;
            family.materials.push_back({entry.item,entry.terrain_material,entry.voxels_per_item});pool.push_back({entry.item,uint8_t(entry.terrain_material),{},entry.voxels_per_item});
        }
        for(uint32_t i=0;i<definition->brush_count;++i) {const auto& brush=definition->brushes[i];family.brushes.push_back({brush.item,brush.shape,brush.radius});}
        if(!Registry::valid(family)||((definition->primary.mode==KILN_TOOL_MODE_ADD||definition->secondary.mode==KILN_TOOL_MODE_ADD)&&(!definition->pool||pool.empty())))return KILN_ERR_INVALID_ARGUMENT;
        Registration registration{owner,definition->tool,{definition->tool}};
        for(uint32_t i=0;i<definition->brush_count;++i)registration.ids.push_back(definition->brushes[i].item);
        std::array<uint8_t,16> guid;std::memcpy(guid.data(),definition->identity,16);
        std::unique_lock lock(gate);
        // The owner lease can race teardown; validate admission again at the publication boundary.
        if(!child||!retiring||!required_hooks(definition->primary)||!required_hooks(definition->secondary))return KILN_ERR_UNAVAILABLE;
        // Retirement marks an owner dead before its callback takes this gate. A last live-owner check under
        // the same gate ensures either refusal now or cleanup of this publication by that pending callback.
        lease=0;alive=api->subscribe_tick(owner,KILN_TICK_PRE,&noop_tick,nullptr,&lease);
        if(alive!=KILN_OK)return alive;api->unsubscribe(lease);
        if(registrations.size()>=4096||!next_handle)return KILN_ERR_UNAVAILABLE;
        if(!families.add(owner,std::move(family)))return KILN_ERR_INVALID_ARGUMENT;
        const auto handle=next_handle++;
        try {
            // Allocate every publication record before opening program admission. Roll back all policies if
            // either action, metadata allocation or the final atomic program-map publication fails.
            identities.emplace(definition->tool,guid);registrations.emplace(handle,registration);
        } catch(...) {remove_locked(registration);registrations.erase(handle);throw;}
        bool ok=true;
        for(auto item:registration.ids)for(uint32_t action=0;action<2;++action) {
            const auto& source=action==0?definition->primary:definition->secondary;
            KilnToolPolicyView view{};view.size=sizeof view;view.mode=source.mode;view.policy_id=source.program;view.flags=source.flags;
            std::memcpy(view.remove_cells,source.remove_cells,32);view.pool_count=uint32_t(pool.size());view.pool=pool.data();
            if(!kt::bind_tool_policy(item,action,view))ok=false;
        }
        if(ok)ok=kiln_tools_bind_programs(owner,*definition);
        if(!ok){remove_locked(registration);registrations.erase(handle);return KILN_ERR_UNAVAILABLE;}
        *out=handle;
        lock.unlock();
        log_bound(*definition);
        return KILN_OK;
    } catch(...) {return KILN_ERR_UNAVAILABLE;}
}
KilnResult KILN_CALL kiln_tools_remove_family(KilnOwner owner,KilnHandle handle) {
    std::lock_guard lock(gate);auto i=registrations.find(handle);if(i==registrations.end())return KILN_ERR_NOT_FOUND;
    if(i->second.owner!=owner)return KILN_ERR_INVALID_ARGUMENT;
    remove_locked(i->second);registrations.erase(i);return KILN_OK;
}
KilnResult KILN_CALL kiln_tools_material_snapshot(KilnEntity actor,uint32_t tool,KilnToolMaterialSnapshot* out) {
    if(!out||out->size<sizeof(*out))return KILN_ERR_INVALID_ARGUMENT;
    *out={};out->size=sizeof(*out);
    // The server world's per-player publication (material_runtime.inl): the backpack and the player's base's Magic chests,
    // each read in full. Never the selector's aggregate rows split by guesswork, nor another player's selection.
    return kiln_tools_material_read(actor,tool,out);
}
KilnResult KILN_CALL kiln_tools_presentation_status(KilnToolPresentationStatus* out) {
    if(!out||out->size<sizeof(*out))return KILN_ERR_INVALID_ARGUMENT;
    *out={};out->size=sizeof(*out);
    KilnBuildInfo build{};build.size=sizeof build;
    const bool online=api&&api->build_info&&api->build_info(&build)==KILN_OK;
    const bool ready=online&&build.side==KILN_SIDE_CLIENT&&build.verified&&build.hooks_enabled;
    constexpr char pres_qual[]="qualified/tools.presentation";
    const bool pres_qualified=ready&&api->feature&&api->feature({pres_qual,sizeof pres_qual-1});
    out->picker=ready&&kiln_tools_hook_installed(KILN_TOOL_HOOK_SELECTOR_BUILDER);
    out->preview=ready&&kiln_tools_hook_installed(KILN_TOOL_HOOK_PREVIEW);out->brushes=ready&&kiln_tools_hook_installed(KILN_TOOL_HOOK_BRUSH_PICKER);
    out->identity=ready&&kiln_tools_hook_installed(KILN_TOOL_HOOK_IDENTITY);
    const bool any_conflict=!conflict_of(KILN_TOOL_HOOK_PREVIEW).empty()||!conflict_of(KILN_TOOL_HOOK_IDENTITY).empty()||
        !conflict_of(KILN_TOOL_HOOK_BRUSH_PICKER).empty()||!conflict_of(KILN_TOOL_HOOK_SELECTOR_BUILDER).empty();
    const bool any_refused=refused_of(KILN_TOOL_HOOK_PREVIEW)||refused_of(KILN_TOOL_HOOK_IDENTITY)||
        refused_of(KILN_TOOL_HOOK_BRUSH_PICKER)||refused_of(KILN_TOOL_HOOK_SELECTOR_BUILDER);
    out->reason=!online?KILN_CAP_REASON_OFFLINE:build.side!=KILN_SIDE_CLIENT?KILN_CAP_REASON_WRONG_SIDE:
        !build.verified||!build.hooks_enabled?KILN_CAP_REASON_POLICY:out->picker&&out->preview&&out->brushes&&out->identity?KILN_CAP_REASON_NONE:
        !pres_qualified?KILN_CAP_REASON_POLICY:any_conflict?KILN_CAP_REASON_CONFLICT:any_refused?KILN_CAP_REASON_FAULTED:KILN_CAP_REASON_SYMBOL_MISSING;
    return KILN_OK;
}
// kiln.tools' hotbar_slot (since 0.2.0-dev.33.23): the held-item observer's own read of the local player's selected bar
// slot, the index byte of the SlotSelection snapshot it already takes each client Post for the held item. Any thread.
KilnResult KILN_CALL kiln_tools_hotbar_slot(uint32_t* out_slot) {
    if(!out_slot)return KILN_ERR_INVALID_ARGUMENT;
    *out_slot=UINT32_MAX;
    if(!held_observer.running())return KILN_ERR_UNAVAILABLE;
    const uint32_t slot=held_observer.slot();
    if(slot==UINT32_MAX)return KILN_ERR_NOT_FOUND;
    *out_slot=slot;return KILN_OK;
}
void kiln_tools_presentation_install(const KilnApi* value,KilnOwner parent,bool lifecycle) {
    api=value;parent_owner=parent;struct Report {~Report(){report_caps();}} report;
    if(!api||child)return;
    clear_conflicts(); // this install's refusals only
    hooks=kiln::hooks_v2(api);if(!hooks||hooks->header.size<offsetof(KilnHooksApi,code_state)+sizeof(hooks->code_state))return;
    gf_api=static_cast<const KilnGateFunctionsApi*>(
        api->service({KILN_GATE_FUNCTIONS_SERVICE,sizeof(KILN_GATE_FUNCTIONS_SERVICE)-1},KILN_GATE_FUNCTIONS_VERSION));
    if(!gf_api)return;
    KilnBuildInfo build{};build.size=sizeof build;
    if(api->build_info(&build)!=KILN_OK||!build.verified||!build.hooks_enabled)return;
    // The adapter's hooks are qualified per build: the running exe's build record qualifies tools.presentation
    // (docs/kiln/sigport.md "Qualified on this build"; no hash list compiled in). A server installs only the lookup.
    constexpr char qualification[]="qualified/tools.presentation";
    const bool qualified=api->feature&&api->feature({qualification,sizeof qualification-1});
    const bool client=build.side==KILN_SIDE_CLIENT&&qualified;
    const bool server=build.side==KILN_SIDE_SERVER&&qualified;
    const bool ammo_client=build.side==KILN_SIDE_CLIENT&&ammo::setup_layout();
    if(!client&&!server&&!ammo_client)return;
    auto mark_all_refused=[&]() {
        if(client||server)mark_refused(KILN_TOOL_HOOK_MATERIAL_LOOKUP);
        if(client) {
            mark_refused(KILN_TOOL_HOOK_PREVIEW);mark_refused(KILN_TOOL_HOOK_IDENTITY);
            mark_refused(KILN_TOOL_HOOK_SELECTOR_BUILDER);mark_refused(KILN_TOOL_HOOK_BRUSH_PICKER);
        }
    };
    child=api->owner_create({"kiln.tools.presentation",23});
    if(!child||child==parent){child=0;mark_all_refused();return;} // Never hook or revoke under the service's parent owner.
    if(hooks->subscribe_owner_retiring(child,&owner_retiring,nullptr,&retiring)!=KILN_OK){api->owner_revoke(child);child=0;mark_all_refused();return;}
    const uintptr_t lookup_addr=gf::tools::terrainConfigLookup::address(gf_api);
    bool lookup_ok=false;
    if((client||server)&&lookup_addr&&qualify_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,"tools/TerrainConfigLookup",lookup_addr,kLookupPattern)) {
        lookup_sub.assign(gf_api,gf::tools::terrainConfigLookup::before(gf_api,child,&on_lookup_before,0,0,"tools/TerrainConfigLookup"));
        lookup_ok=static_cast<bool>(lookup_sub);
        if(!lookup_ok)mark_refused(KILN_TOOL_HOOK_MATERIAL_LOOKUP);
    }
    kiln_tools_report_hook(KILN_TOOL_HOOK_MATERIAL_LOOKUP,lookup_ok);
    if(client) {
        constexpr const char* preview_patterns[]={kPreviewPattern,kPreviewPatternExpanded};
        const uintptr_t preview_addr=gf::tools::materialPreview::address(gf_api);
        bool preview_ok=false;
        if(preview_addr&&qualify_hook_any(KILN_TOOL_HOOK_PREVIEW,"tools/MaterialPreview",preview_addr,preview_patterns)>=0) {
            preview_after_sub.assign(gf_api,gf::tools::materialPreview::after(gf_api,child,&on_preview_after,0,0,"tools/MaterialPreview"));
            if(preview_after_sub)
                preview_before_sub.assign(gf_api,gf::tools::materialPreview::before(gf_api,child,&on_preview_before,0,0,"tools/MaterialPreview"));
            preview_ok=preview_before_sub&&preview_after_sub;
            if(!preview_ok){preview_before_sub.reset();preview_after_sub.reset();mark_refused(KILN_TOOL_HOOK_PREVIEW);}
        }
        kiln_tools_report_hook(KILN_TOOL_HOOK_PREVIEW,preview_ok);

        constexpr const char* identity_patterns[]={kIdentityPattern,kIdentityPatternExpanded};
        const uintptr_t identity_addr=gf::tools::rootIdentity::address(gf_api);  // own link at content.itemShown's address
        bool identity_ok=false;
        if(identity_addr&&qualify_hook_any(KILN_TOOL_HOOK_IDENTITY,"tools/RootIdentity",identity_addr,identity_patterns)>=0) {
            identity_after_sub.assign(gf_api,gf::tools::rootIdentity::after(gf_api,child,&on_identity_after,0,0,"tools/RootIdentity"));
            if(identity_after_sub)
                identity_before_sub.assign(gf_api,gf::tools::rootIdentity::before(gf_api,child,&on_identity_before,0,0,"tools/RootIdentity"));
            identity_ok=identity_before_sub&&identity_after_sub;
            if(!identity_ok){identity_before_sub.reset();identity_after_sub.reset();mark_refused(KILN_TOOL_HOOK_IDENTITY);}
        }
        kiln_tools_report_hook(KILN_TOOL_HOOK_IDENTITY,identity_ok);

        const bool held_ready=held_observer.start(api,child);
        kiln_tools_report_hook(KILN_TOOL_HOOK_SELECTOR_BUILDER,held_ready&&ammo_client&&install_selector());
        if(kiln_tools_hook_installed(KILN_TOOL_HOOK_SELECTOR_BUILDER))ammo::start();
        brush_trace.reset();trace_published={}; // before the frame tap can count
        kiln_tools_report_hook(KILN_TOOL_HOOK_BRUSH_PICKER,held_ready&&install_brush_frame());
        if(kiln_tools_hook_installed(KILN_TOOL_HOOK_BRUSH_PICKER)) {
            const auto* client_service=static_cast<const KilnClientApi*>(api->service({KILN_CLIENT_SERVICE,sizeof(KILN_CLIENT_SERVICE)-1},KILN_CLIENT_VERSION));
            if(client_service&&client_service->subscribe_tick&&client_service->unsubscribe&&
               client_service->subscribe_tick(child,KILN_TICK_POST,&trace_tick,nullptr,&trace_tick_handle)==KILN_OK)trace_client=client_service;
            else trace_tick_handle=0;
        }
    }
    if(ammo_client&&!client&&install_selector())ammo::start();
    if(!client) {kiln_tools_report_hook(KILN_TOOL_HOOK_SELECTOR_BUILDER,0);kiln_tools_report_hook(KILN_TOOL_HOOK_BRUSH_PICKER,0);}
    kiln_tools_material_start(lifecycle); // per-player material observations; the tools.material_snapshot row says whether they run
}
void kiln_tools_presentation_uninstall() {
    KilnOwner retiring_child=0;
    kiln::tools::set_unload_step("presentation:gate");
    {std::lock_guard lock(gate);retiring_child=child;child=0;retiring=0;} // Close family admission before stopping producers.
    kiln::tools::set_unload_step("presentation:material");
    kiln_tools_material_stop(); // no material publication outlives the families it was read for
    kiln::tools::set_unload_step("presentation:ammo");
    ammo::stop();
    kiln::tools::set_unload_step("presentation:unsub");
    brush_frame_sub.reset();
    selector_body_sub.reset();selector_done_sub.reset();
    identity_before_sub.reset();identity_after_sub.reset();
    preview_before_sub.reset();preview_after_sub.reset();
    lookup_sub.reset();
    held_provider.store(nullptr,std::memory_order_release);held_observer.stop();
    if(trace_tick_handle&&trace_client)trace_client->unsubscribe(trace_tick_handle);trace_tick_handle=0;trace_client=nullptr;
    clear_conflicts();
    for(auto id:{KILN_TOOL_HOOK_MATERIAL_LOOKUP,KILN_TOOL_HOOK_SELECTOR_BUILDER,KILN_TOOL_HOOK_PREVIEW,KILN_TOOL_HOOK_BRUSH_PICKER,KILN_TOOL_HOOK_IDENTITY})kiln_tools_report_hook(id,0);
    kiln::tools::set_unload_step("presentation:caps");
    report_caps(); // Parent-owned capability reports must close before the child hooks are revoked.
    kiln::tools::set_unload_step("presentation:families");
    {std::lock_guard lock(gate);for(const auto& [_,registration]:registrations)remove_locked(registration);registrations.clear();}
    kiln::tools::set_unload_step("presentation:hooks_revoke");
    if(retiring_child&&hooks&&hooks->revoke_owner)hooks->revoke_owner(retiring_child);
    kiln::tools::set_unload_step("presentation:owner_revoke");
    if(retiring_child&&api&&api->owner_revoke)api->owner_revoke(retiring_child);
    kiln::tools::set_unload_step("presentation:done");
    ammo::reset_layout();
    gf_api=nullptr;
    brush_query_resume.store(0,std::memory_order_release);
    brush_frame_layout.store(&kBrushFrameLegacy,std::memory_order_release);
}

const KilnUiAmmoApi* kiln_tools_ammo_api() {return &ammo::table;}
// Per-player material observations (material_snapshot): this file's family registry, api, gate functions and owners.
#include "../material_runtime.inl"
