// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
// Generic TerraformImpact binding via kiln.gate.functions (priority 150: inside kiln.rules.tuning at 200, outside kiln.rules at 100 and kiln.gameplay at 0).
// Only native immutable values cross simulation workers. No mod delegate, tick-only service or input hook is called.
#ifdef _WIN32
#include <windows.h>
#endif
#include "../../core/src/gate_events.h"
#include "game_functions/gameplay.g.h"
#include "impact_binding.h"
#include "impact_args.h"
#include "services/kiln_rules.h"
#include "action_trace.h"
#include "impact_entry.h"
#include "internal.h"
#include "qualified_entry.h"
#include <array>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <mutex>
#include <optional>
#include <unordered_map>

namespace {
namespace gf = kiln::gate::functions;
using kiln::tools::ActionExit;
using kiln::tools::ActionDetail;
struct Binding {
    mutable std::atomic<bool> live{true};
    KilnOwner owner{};
    uint32_t tool{}, action{}, program{};
    KilnToolPolicyView policy{};
    std::vector<KilnToolPoolEntry> pool;
    std::vector<KilnToolBrush> brushes;
};
using Bindings=std::unordered_map<uint32_t,std::shared_ptr<const Binding>>;
std::atomic<std::shared_ptr<const Bindings>> bindings;
std::mutex binding_gate;
const KilnHooksApi* hooks=nullptr;
KilnToolAreaCheck area_check=nullptr;
// The service table is stable after package installation. Read the effective rule for this
// server entity at impact time, never the client's cursor settings or a prior stroke's grant.
const KilnRulesApi* actor_rules=nullptr;
bool builds_outside_bases(KilnEntity actor) noexcept {
    if (!actor_rules) return false;
    KilnRulesPlayer player{};
    player.size = sizeof player;
    return actor_rules->get(actor, &player) == KILN_OK && player.size >= KILN_RULES_PLAYER_V1_SIZE &&
           (player.flags & KILN_RULES_BUILD_OUTSIDE_BASES) != 0;
}
int64_t area_offset=-1;
// The impact iterator's qword 0 is the engine's ProgramContext, not the world. Its job (+0) names the ECS storage of the
// world that runs the program at job + world/job.storage (world/JobStorage), and the server world's storage lies at
// world + world.storage (world: the address KilnApi.server_world returns): the identity kiln.items' tool wear and power
// scaling check too. docs/re/build.md section 7, corrected in 0.2.0-dev.30.8 (kiln#133).
int64_t job_storage=-1,world_storage=-1;
kiln::tools::ActionTrace action_trace;
std::atomic<uint32_t> bound_programs{};
std::atomic<uintptr_t> server_world{};
std::atomic<bool> installed{}, accepting{}, continuation_faulted{};
std::atomic<uint32_t> inflight{};
std::mutex drain_gate;
std::condition_variable drained;
// Process-resident subscription handle with a trivial destructor: explicit reset() unsubscribes on shutdown/reinstall,
// while DLL_PROCESS_DETACH never calls back into kiln-core under the loader lock.
struct ManualSub {
    const KilnGateFunctionsApi* api = nullptr;
    KilnHandle handle = 0;
    void assign(const KilnGateFunctionsApi* a, gf::Subscription&& s) noexcept {
        reset();
        if (s.ok()) { api = a; handle = s.detach(); }
    }
    void reset() noexcept {
        if (api && handle && api->unsubscribe) api->unsubscribe(handle);
        api = nullptr;
        handle = 0;
    }
    explicit operator bool() const noexcept { return handle != 0; }
};
constexpr int32_t kImpactPriority = 150;
ManualSub impact_before_sub, impact_override_sub, impact_after_sub;
KilnHandle owner_watch=0;
void KILN_CALL owner_retired(KilnOwner owner,void*) {kiln_tools_unbind_programs(owner,0);}
std::atomic<uint64_t> dispatched{}, refused{};
// The Gate's per-use counts of tool actions (lane G10, D4): each stroke a family's binding ran is a use of that family's
// owner, bumped lock-free on the game's thread and flushed at the turn as event:ToolAction[event].stroke writes.
kiln::gate::UseCounter stroke_uses;
kiln::gate::events::Kind gate_tool_action("event:ToolAction", {{"stroke", KILN_REGISTRY_TYPE_INT}});
constexpr ActionExit admitted=ActionExit::Count; // prepare(): every check passed
struct Admission {
    bool admitted=false;
    Admission() {
        std::lock_guard lock(drain_gate);
        if(!accepting.load(std::memory_order_acquire))return;
        inflight.fetch_add(1,std::memory_order_acq_rel);
        admitted=true;
    }
    ~Admission(){if(admitted){inflight.fetch_sub(1,std::memory_order_acq_rel);drained.notify_all();}}
    Admission(const Admission&) = delete;
    Admission& operator=(const Admission&) = delete;
};

void write_refuse_out(void* result_out,ActionExit exit,const ActionDetail& detail={}) {
    refused.fetch_add(1,std::memory_order_relaxed);
    action_trace.record(exit,detail);
    auto* out=static_cast<uint8_t*>(result_out);
    if (out) { out[0]=0x18; std::memset(out+4,0,4); out[8]=0; }
}
bool read_context(const void* source,kab::NativeCtx* out) {
#ifdef _WIN32
    __try {
#endif
        if (!source) return false;
        std::memcpy(out,source,sizeof(*out)); return true;
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
ActionExit copy_exit(kt::CopyExit exit) {
    switch(exit) {
    case kt::CopyExit::Ok: return admitted;
    case kt::CopyExit::Marker: return ActionExit::Marker;
    case kt::CopyExit::NoActor: return ActionExit::NoActor;
    case kt::CopyExit::NoUsedItem: return ActionExit::NoUsedItem;
    case kt::CopyExit::Radius: return ActionExit::RadiusRange;
    case kt::CopyExit::Position: return ActionExit::Position;
    case kt::CopyExit::Aliased: return ActionExit::Aliased;
    default: return ActionExit::Layout;
    }
}
// The world check comes first: an impact another world runs is "not the server world", whatever its arguments say.
ActionExit prepare_reads(const kab::NativeCtx* ctx,const kab::ArgSlice* args,uint32_t mode,kt::ImpactCopy* copy,
                         uintptr_t* zones,uintptr_t authority) {
    if (!ctx || !args || !ctx->iter_ctx || area_offset<0 || job_storage<0 || world_storage<0) return ActionExit::NoAccess;
    const uintptr_t program_context=*reinterpret_cast<const uintptr_t*>(ctx->iter_ctx);
    *zones=*reinterpret_cast<const uintptr_t*>(ctx->iter_ctx+static_cast<uintptr_t>(area_offset));
    if (!program_context || !*zones) return ActionExit::NoAccess;
    const uintptr_t job=*reinterpret_cast<const uintptr_t*>(program_context);
    if (!job) return ActionExit::NoAccess;
    const uintptr_t storage=*reinterpret_cast<const uintptr_t*>(job+static_cast<uintptr_t>(job_storage));
    if (!authority || !storage || storage!=authority+static_cast<uintptr_t>(world_storage)) return ActionExit::NotServerWorld;
    return copy_exit(kt::copy_tool_impact_checked(*ctx,*args,mode,*copy));
}
ActionExit prepare(const kab::NativeCtx* ctx,const kab::ArgSlice* args,uint32_t mode,kt::ImpactCopy* copy,
                   uintptr_t* zones,uintptr_t authority) {
#ifdef _WIN32
    __try {
#endif
        return prepare_reads(ctx,args,mode,copy,zones,authority);
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) { return ActionExit::ReadFault; }
#endif
}
// The game's own result of the impact it ran: its code (+0: 0, 6 cancelled, 0x11 internal, 0x18 missing argument) and,
// with code 0, its value (+8: 1 the building operation finished, 0 it stopped, as on a cursor refusal). The result is
// the NativeResult the caller passed (args[0]); 0xff when it cannot be read.
void read_result(const void* result,uint8_t* code,uint8_t* done) {
    *code=*done=0xff;
#ifdef _WIN32
    __try {
#endif
        if (result) {
            const auto* p=static_cast<const uint8_t*>(result);
            *code=*p;
            *done=*(p+offsetof(kab::NativeResult,value));
        }
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) { *code=*done=0xff; }
#endif
}

// Fixed-capacity per-thread stack so nested impacts never reallocate and pointers into ImpactCopy remain stable.
struct ImpactFrame {
    std::optional<kt::ToolPolicyScope> clear_scope;
    std::optional<Admission> admission;
    std::optional<kt::ToolPolicyScope> policy_scope;
    std::optional<kiln::tools::StrokeScope> stroke_scope;
    std::shared_ptr<const Binding> binding;
    kt::ImpactCopy copy{};
    kiln::tools::StrokeTally tally{};
    ActionDetail detail{};
    void* orig_out = nullptr;
    void* expected_args = nullptr;
    void* expected_ctx = nullptr;
    bool active_tool = false;
    bool faulted = false;
    void reset() noexcept {
        stroke_scope.reset();
        policy_scope.reset();
        admission.reset();
        clear_scope.reset();
        binding.reset();
        orig_out = nullptr;
        expected_args = nullptr;
        expected_ctx = nullptr;
        active_tool = false;
        faulted = false;
    }
};
struct ImpactStack {
    std::array<ImpactFrame, 8> frames{};
    size_t depth = 0;
    ImpactFrame* push() noexcept { return depth < frames.size() ? &frames[depth++] : nullptr; }
    ImpactFrame* top() noexcept { return depth ? &frames[depth - 1] : nullptr; }
    void pop() noexcept {
        if (!depth) return;
        frames[--depth].reset();
    }
};
thread_local ImpactStack t_impacts;

bool call_original_guarded(gf::gameplay::terraformImpact::OverrideEvent& ev) {
#ifdef _WIN32
    __try {
#else
    try {
#endif
        return ev.call_original() == KILN_OK;
#ifdef _WIN32
    } __except(EXCEPTION_EXECUTE_HANDLER) { return false; }
#else
    } catch (...) { return false; }
#endif
}

void on_impact_before(gf::gameplay::terraformImpact::BeforeEvent& ev) {
    ImpactFrame* frame = t_impacts.push();
    if (!frame) {
        write_refuse_out(ev.resultOut, ActionExit::NoMemory);
        ev.cancel(ev.resultOut);
        return;
    }
    frame->orig_out = ev.resultOut;
    frame->expected_args = ev.args;
    frame->expected_ctx = ev.ctx;
    // A nested unrelated impact must not inherit this tool's policy. Restore the enclosing policy in after@150.
    frame->clear_scope.emplace(static_cast<const KilnToolPolicyView*>(nullptr));

    kab::NativeCtx context{};
    auto map = bindings.load(std::memory_order_acquire);
    // No tool family bound (no tool mod, or every one removed): every impact is the game's own. It passes through
    // untouched, without its context even being read or counted, so a player without a tool mod keeps vanilla terraforming.
    if (!map || map->empty()) return;
    if (!read_context(ev.ctx, &context)) {
        write_refuse_out(ev.resultOut, ActionExit::Unreadable);
        ev.cancel(ev.resultOut);
        return;
    }
    auto found = map->find(context.program_id);
    if (found == map->end()) {
        action_trace.other();
        return;
    }
    auto binding = found->second;
    frame->detail = ActionDetail{};
    frame->detail.program = binding->program;
    auto refuse_before = [&](ActionExit exit) {
        write_refuse_out(ev.resultOut, exit, frame->detail);
        ev.cancel(ev.resultOut);
    };
    try {
        // A fault latch also closes admission: name the latch, the more specific reason, first.
        if (kiln_tools_actions_faulted()) { refuse_before(ActionExit::Faulted); return; }
        frame->admission.emplace();
        if (!frame->admission->admitted) { refuse_before(ActionExit::Closed); return; }
        if (!binding->live.load(std::memory_order_acquire)) { refuse_before(ActionExit::Retired); return; }
        if (!kiln_tools_actions_ready(binding->policy.mode)) { refuse_before(ActionExit::NotReady); return; }
        uintptr_t zones = 0;
        const auto prepared = prepare(&context, static_cast<const kab::ArgSlice*>(ev.args), binding->policy.mode,
                                      &frame->copy, &zones, server_world.load(std::memory_order_acquire));
        if (prepared != admitted) { refuse_before(prepared); return; }
        frame->detail.item = frame->copy.used_item;
        frame->detail.radius = static_cast<float>(frame->copy.radius);
        bool family_item = false, brush_ok = false;
        for (const auto& brush : binding->brushes) {
            if (brush.item == frame->copy.used_item || binding->tool == frame->copy.used_item) {
                family_item = true;
                if (static_cast<double>(static_cast<float>(brush.radius)) == frame->copy.radius) brush_ok = true;
            }
        }
        if (!family_item) { refuse_before(ActionExit::NotFamilyItem); return; }
        if (!brush_ok) { refuse_before(ActionExit::RadiusMismatch); return; }
        if (!area_check(zones, frame->copy.actor, frame->copy.hit, frame->copy.radius,
                        builds_outside_bases(frame->copy.actor))) {
            refuse_before(ActionExit::OutsideBase);
            return;
        }
        if (!binding->live.load(std::memory_order_acquire)) { refuse_before(ActionExit::Retired); return; }
        if (kiln_tools_actions_faulted()) { refuse_before(ActionExit::Faulted); return; }
        frame->policy_scope.emplace(binding->policy);
        if (!kiln_tools_active_policy()) { refuse_before(ActionExit::NoMemory); return; }
        frame->binding = std::move(binding);
        frame->tally = kiln::tools::StrokeTally{};
        frame->stroke_scope.emplace(&frame->tally);
        frame->active_tool = true;
        ev.args = &frame->copy.arguments;
        ev.ctx = &frame->copy.context;
        frame->expected_args = ev.args;
        frame->expected_ctx = ev.ctx;
    } catch (...) {
        refuse_before(ActionExit::NoMemory);
    }
}

void on_impact_override(gf::gameplay::terraformImpact::OverrideEvent& ev) {
    ImpactFrame* frame = t_impacts.top();
    if (!frame || !frame->active_tool || frame->orig_out != ev.resultOut ||
        frame->expected_args != ev.args || frame->expected_ctx != ev.ctx) {
        (void)ev.call_original();
        return;
    }
    const bool ran = call_original_guarded(ev);
    frame->stroke_scope.reset();
    if (!ran) {
        // The engine may have committed part of this stroke. Keep undo/history resident, but never admit another
        // tool action in this process, including held repeats or a later family/impact reinstallation.
        continuation_faulted.store(true, std::memory_order_release);
        accepting.store(false, std::memory_order_release);
        frame->faulted = true;
        write_refuse_out(ev.resultOut, ActionExit::ContinuationFault, frame->detail);
        ev.set_result(ev.resultOut);
    }
}

void on_impact_after(gf::gameplay::terraformImpact::AfterEvent& ev) {
    ImpactFrame* frame = t_impacts.top();
    if (!frame || frame->orig_out != ev.resultOut ||
        frame->expected_args != ev.args || frame->expected_ctx != ev.ctx) return;
    if (frame->active_tool && !frame->faulted) {
        frame->stroke_scope.reset();
        dispatched.fetch_add(1, std::memory_order_relaxed);
        stroke_uses.bump(frame->binding->owner);  // the Gate: one stroke of the family's owner (lane G10)
        read_result(ev.result(), &frame->detail.game, &frame->detail.done);
        action_trace.record(
            kiln::tools::stroke_outcome(frame->binding->policy.mode, frame->tally, frame->detail.game, frame->detail.done),
            frame->detail);
    }
    t_impacts.pop();
}

}  // namespace

bool kiln_tools_bind_programs(KilnOwner owner,const KilnToolFamilyDef& family) noexcept {
    if (!owner || !family.tool || !family.brushes || !family.brush_count || family.brush_count>64 ||
        family.material_count>64 || (family.material_count && !family.materials)) return false;
    try {
        std::lock_guard lock(binding_gate);
        auto current=bindings.load(std::memory_order_acquire);
        auto next=current?std::make_shared<Bindings>(*current):std::make_shared<Bindings>();
        const KilnToolFamilyAction* actions[]={&family.primary,&family.secondary};
        for (uint32_t action=0;action<2;++action) {
            const auto& source=*actions[action];
            if (source.mode==KILN_TOOL_MODE_NONE) continue;
            if (!source.program || next->contains(source.program) || source.mode>KILN_TOOL_MODE_ADD ||
                source.flags!=KILN_TOOL_TERRAIN_ONLY) return false;
            auto b=std::make_shared<Binding>();
            b->owner=owner;b->tool=family.tool;b->action=action;b->program=source.program;
            b->policy.size=sizeof(b->policy);b->policy.mode=source.mode;b->policy.policy_id=source.program;
            b->policy.flags=source.flags;
            std::memcpy(b->policy.remove_cells,source.remove_cells,32);
            for (uint32_t i=0;i<family.material_count;++i) {
                const auto& m=family.materials[i];
                if (!m.item || !m.terrain_material || m.terrain_material>=128 || !m.voxels_per_item) return false;
                b->pool.push_back({m.item,static_cast<uint8_t>(m.terrain_material),{},m.voxels_per_item});
            }
            b->policy.pool_count=static_cast<uint32_t>(b->pool.size());b->policy.pool=b->pool.data();
            b->brushes.assign(family.brushes,family.brushes+family.brush_count);
            for (const auto& brush:b->brushes)
                if (!brush.item || brush.shape!=KILN_TOOL_SHAPE_SPHERE || !std::isfinite(brush.radius) ||
                    brush.radius<0.25 || brush.radius>8) return false;
            next->emplace(source.program,std::move(b));
        }
        bound_programs.store(static_cast<uint32_t>(next->size()),std::memory_order_relaxed);
        bindings.store(std::move(next),std::memory_order_release);
        return true;
    } catch (...) {return false;}
}
void kiln_tools_unbind_programs(KilnOwner owner,uint32_t tool) noexcept {
    try {
        std::lock_guard lock(binding_gate);
        auto current=bindings.load(std::memory_order_acquire);if(!current)return;
        auto next=std::make_shared<Bindings>(*current);
        for(auto i=next->begin();i!=next->end();) {
            if(i->second->owner==owner && (!tool || i->second->tool==tool)) {
                i->second->live.store(false,std::memory_order_release);
                i=next->erase(i);
            } else ++i;
        }
        bound_programs.store(static_cast<uint32_t>(next->size()),std::memory_order_relaxed);
        bindings.store(std::move(next),std::memory_order_release);
    } catch (...) {
        // Fail closed if retirement cannot allocate its replacement map. Existing native snapshots are safe to pin,
        // but no new tool action may run until the next process start.
        installed.store(false,std::memory_order_release);
    }
}
bool kiln_tools_actions_faulted() noexcept {return continuation_faulted.load(std::memory_order_acquire);}
bool kiln_tools_actions_ready(uint32_t mode) noexcept {
    if(kiln_tools_actions_faulted() || !installed.load(std::memory_order_acquire) || !area_check || !kiln_tools_hook_installed(KILN_TOOL_HOOK_EDGE_CHECK) ||
       !kiln_tools_hook_installed(KILN_TOOL_HOOK_HISTORY_COST))return false;
    if(mode==KILN_TOOL_POLICY_REMOVE)return kiln_tools_hook_installed(KILN_TOOL_HOOK_KERNEL_FILTER) &&
        kiln_tools_hook_installed(KILN_TOOL_HOOK_BUILDING_SUPPRESS);
    if(mode==KILN_TOOL_POLICY_ADD)return kiln_tools_hook_installed(KILN_TOOL_HOOK_COST) &&
        kiln_tools_hook_installed(KILN_TOOL_HOOK_MATERIAL_LOOKUP);
    return false;
}
void kiln_tools_impact_world(uintptr_t world) noexcept {server_world.store(world,std::memory_order_release);}
bool kiln_tools_impact_close() noexcept {
    std::unique_lock lock(drain_gate);
    accepting.store(false,std::memory_order_release);
    installed.store(false,std::memory_order_release);
    return drained.wait_for(lock,std::chrono::milliseconds(250),[]{return inflight.load(std::memory_order_acquire)==0;});
}
void kiln_tools_impact_uninstall() noexcept {
    if(!kiln_tools_impact_close())return; // process-resident: retain all pointers if an admitted call outlasted the bound
    impact_before_sub.reset();
    impact_override_sub.reset();
    impact_after_sub.reset();
    if(hooks && owner_watch && hooks->unsubscribe_owner_retiring)hooks->unsubscribe_owner_retiring(owner_watch);
    owner_watch=0;
    bindings.store({},std::memory_order_release);
    bound_programs.store(0,std::memory_order_relaxed);
    server_world.store(0,std::memory_order_release);
}
uint64_t kiln_tools_actions_dispatched() noexcept {return dispatched.load(std::memory_order_relaxed);}
// The tick thread (kiln.tools' Pre): the strokes since the last flush, as the Gate's event writes under each family owner.
size_t kiln_tools_gate_flush(const KilnApi* api,KilnOwner service) noexcept {
    static bool tried=false;
    if(!tried && api) {
        tried=true;
        const auto* gi=static_cast<const KilnGateInternalApi*>(
            api->service({KILN_GATE_INTERNAL_SERVICE,sizeof KILN_GATE_INTERNAL_SERVICE-1},KILN_GATE_INTERNAL_VERSION));
        const auto* gate=static_cast<const KilnGateApi*>(api->service({KILN_GATE_SERVICE,sizeof KILN_GATE_SERVICE-1},KILN_GATE_VERSION));
        if(gi && gate)gate_tool_action.attach(gi,gate,service);
    }
    try {return gate_tool_action.attached() ? gate_tool_action.flush(stroke_uses,0) : 0;} catch(...) {return 0;}
}
uint64_t kiln_tools_actions_refused() noexcept {return refused.load(std::memory_order_relaxed);}
kiln::tools::ActionTrace& kiln_tools_action_trace() noexcept {return action_trace;}
uint32_t kiln_tools_bound_programs() noexcept {return bound_programs.load(std::memory_order_relaxed);}

bool kiln_tools_impact_install(const KilnApi* api,KilnOwner owner,KilnToolAreaCheck check) noexcept {
    if(!api || !owner || !check || kiln_tools_actions_faulted())return false;
    auto* h=static_cast<const KilnHooksApi*>(api->service({KILN_HOOKS_SERVICE,sizeof(KILN_HOOKS_SERVICE)-1},2));
    auto* gf_api=static_cast<const KilnGateFunctionsApi*>(
        api->service({KILN_GATE_FUNCTIONS_SERVICE,sizeof(KILN_GATE_FUNCTIONS_SERVICE)-1},KILN_GATE_FUNCTIONS_VERSION));
    int64_t offset=-1;
    const uintptr_t address = gf_api ? gf::gameplay::terraformImpact::address(gf_api) : 0;
    if(!h || !gf_api || h->header.size<offsetof(KilnHooksApi,unsubscribe_owner_retiring)+sizeof(h->unsubscribe_owner_retiring) ||
       !h->subscribe_owner_retiring || !h->unsubscribe_owner_retiring ||
       !address ||
       api->constant({"tools/area.access_zones",23},&offset)!=KILN_OK || offset<0 || offset>0x1000)return false;
    // Without the world layout an impact's world cannot be told from the authoritative one: refuse installation.
    int64_t jobs=-1,worlds=-1;
    if(api->constant({"world/job.storage",17},&jobs)!=KILN_OK || jobs<8 || jobs>0x1000 || (jobs&7) ||
       api->constant({"world.storage",13},&worlds)!=KILN_OK || worlds<=0 || worlds>0x10000000 || (worlds&7))return false;
    // The qualified entry's shape on every build, whichever callee-saved registers it pushes (impact_entry.h); the exe
    // file's bytes, never the registry-patched live ones.
    if(!kt::qualified_entry_shape<kt::impact_entry_size>(h,address,kt::impact_entry_shape))return false;
    impact_before_sub.reset();
    impact_override_sub.reset();
    impact_after_sub.reset();
    if(owner_watch && hooks && hooks->unsubscribe_owner_retiring) {hooks->unsubscribe_owner_retiring(owner_watch);owner_watch=0;}
    const auto* rules=static_cast<const KilnRulesApi*>(
        api->service({KILN_RULES_SERVICE,sizeof(KILN_RULES_SERVICE)-1},KILN_RULES_VERSION));
    actor_rules=rules && rules->header.size >= offsetof(KilnRulesApi,get)+sizeof(rules->get) && rules->get ? rules : nullptr;
    hooks=h;area_check=check;area_offset=offset;job_storage=jobs;world_storage=worlds;
    if(h->subscribe_owner_retiring(owner,&owner_retired,nullptr,&owner_watch)!=KILN_OK)return false;
    // Run inside tuning (200) and outside rules (100) and gameplay (0): rules/gameplay see the copied generic arguments.
    // Subscribe after first and before last so a concurrent worker never pushes a frame without its matching after.
    impact_after_sub.assign(gf_api, gf::gameplay::terraformImpact::after(gf_api, owner, &on_impact_after, kImpactPriority, 0, "tools/TerrainAction"));
    if(impact_after_sub) impact_override_sub.assign(gf_api, gf::gameplay::terraformImpact::override_fn(gf_api, owner, &on_impact_override, kImpactPriority, 0, "tools/TerrainAction"));
    if(impact_override_sub) impact_before_sub.assign(gf_api, gf::gameplay::terraformImpact::before(gf_api, owner, &on_impact_before, kImpactPriority, 0, "tools/TerrainAction"));
    const bool on = impact_before_sub && impact_override_sub && impact_after_sub;
    if(!on) {
        impact_before_sub.reset();
        impact_override_sub.reset();
        impact_after_sub.reset();
        h->unsubscribe_owner_retiring(owner_watch);
        owner_watch=0;
    }
    accepting.store(on,std::memory_order_release);
    installed.store(on,std::memory_order_release);
    return on;
}
