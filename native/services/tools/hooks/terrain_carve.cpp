// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
// Scoped edits inside vanilla terraforming via kiln.gate.functions, never Build.Dig/the cell writer. Mining yield,
// replication and building history remain the game's own operation. Engine evidence: docs/re/terrain-tool-carve.md.
#ifdef _WIN32
#include <windows.h>
#endif
#include "terrain_carve.h"
#include "../code_conflict.h"
#include "../include/kiln_tools_policy.h"
#include "../action_trace.h"
#include "../unload_step.h"
#include "game_functions/tools.g.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include <atomic>

namespace {
namespace gf = kiln::gate::functions;
using namespace kiln::tools::carve;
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
ManualSub kernel_sub, dispatch_sub, buildings_sub;
const KilnApi* carve_api = nullptr;
const KilnHooksApi* carve_hooks = nullptr;
const KilnCapsApi* carve_caps = nullptr;
KilnOwner carve_owner = 0, carve_parent = 0;
// The removal report's layout for the action trace, from sigdb at install (-1: unresolved, strokes stay unmeasured).
std::atomic<int64_t> report_at{-1}, report_total_at{-1};
constexpr KilnStr carve_capability{"build.filtered_terrain", sizeof("build.filtered_terrain") - 1};

void report_capability(const KilnCapsApi* caps, KilnOwner owner, uint32_t state, uint32_t reason, const char* text) {
    if (caps) caps->report(owner, carve_capability, state, reason, {text, std::strlen(text)});
}

bool copy_memory(void* dst, const void* src, size_t n) {
#ifdef _WIN32
    __try { std::memcpy(dst, src, n); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#else
    std::memcpy(dst, src, n);
    return true;
#endif
}

void on_kernel_override(gf::tools::terrainCarveKernel::OverrideEvent& ev) {
    const auto* policy = kiln_tools_active_policy();
    if (!policy || policy->mode != 1) {
        (void)ev.call_original();
        return;
    }
    // Never repair a bad active policy by running an unrestricted kernel.
    if (policy->size < offsetof(KilnToolPolicyView, remove_cells) + sizeof policy->remove_cells) {
        ev.set_result(false);
        return;
    }
    BrushCopy owned;
    std::array<float, 256> coefficients;
    bool removable = false;
    if (!filter_brush(ev.brush, policy->remove_cells, owned, coefficients, &copy_memory, &removable)) {
        kiln::tools::note_brush_fault();
        ev.set_result(false);
        return;
    }
    // The stroke's trace (action_trace.h): whether an allowed cell is minable, and whether the kernel's own removal
    // report grew. Two guarded 4-byte reads; the report and the cells stay the game's.
    const ReportLayout layout{report_at.load(std::memory_order_relaxed), report_total_at.load(std::memory_order_relaxed)};
    float before = 0, after = 0;
    const bool measured = report_total(owned, layout, &copy_memory, before);
    ev.brush = owned.bytes.data();
    const bool ok = ev.call_original() == KILN_OK;
    const bool result = ok ? ev.result() : false;
    kiln::tools::note_kernel(removable, measured && report_total(owned, layout, &copy_memory, after) ? (after > before ? 1 : 0) : -1);
    ev.set_result(result);
}

void on_dispatch_override(gf::tools::terrainCarveDispatch::OverrideEvent& ev) {
    const auto* policy = kiln_tools_active_policy();
    if (!policy || policy->mode != KILN_TOOL_POLICY_REMOVE) {
        (void)ev.call_original();
        return;
    }
    uint8_t owned_flags[3];
    if (!ev.flags || !copy_memory(owned_flags, ev.flags, sizeof owned_flags)) {
        ev.set_result(false);
        return;
    }
    // These post-kernel passes remove isolated terrain / material-bearing air without consulting coefficients.
    // Keep snapshot/history flag 0, but disable both unfiltered cleanup passes for this invocation only.
    owned_flags[1] = owned_flags[2] = 0;
    ev.flags = owned_flags;
    (void)ev.call_original();
}

void on_buildings_before(gf::tools::removeBuildingVoxels::BeforeEvent& ev) {
    const auto* policy = kiln_tools_active_policy();
    // Returning success is essential: the outer game operation must finish its terrain edit/yield/history.
    // Calling the original, even with zero terrain coefficients, would still enter building removal.
    if (policy && policy->mode == 1) ev.cancel(1);
}

constexpr uint8_t kernel_prologue[] = {
    0x48,0x8b,0xc4,0x48,0x89,0x58,0x18,0x4c,0x89,0x48,0x20,0x55,0x56,0x57,0x41,0x54,
    0x41,0x55,0x41,0x56,0x41,0x57,0x48,0x81,0xec,0x00,0x09,0x00,0x00};
constexpr uint8_t dispatch_prologue[] = {
    0x4c,0x89,0x4c,0x24,0x20,0x48,0x89,0x4c,0x24,0x08,0x55,0x53,0x56,0x57,0x41,0x54,
    0x41,0x55,0x41,0x56,0x48,0x8d,0xac,0x24,0xe0,0xfd,0xff,0xff,0x48,0x81,0xec,0x20,0x03,0x00,0x00};
constexpr uint8_t building_prologue[] = {
    0x48,0x8b,0xc4,0x48,0x89,0x58,0x08,0x48,0x89,0x70,0x10,0x48,0x89,0x78,0x18,0x4c,
    0x89,0x60,0x20,0x55,0x41,0x56,0x41,0x57,0x48,0x8d,0xa8,0x18,0xf8,0xff,0xff};

template<size_t N> bool prologue(const KilnHooksApi* hooks, uintptr_t address, const uint8_t (&expected)[N],
                                const char* symbol, kt::CodeConflict& conflict) {
    uint8_t actual[N];
    // Revoking a link leaves the registry's physical detour in place. Check the shipped code, not the patched
    // entry, and accept live changes only when the registry can account for every changed byte.
    return address && hooks->read_original(address, actual, N) == KILN_OK &&
           std::memcmp(actual, expected, N) == 0 &&
           conflict.known(hooks, symbol, address, N);
}
// Layout qualification is per build, not merely a coincidentally matching function prologue: the running exe's build
// record qualifies build.filtered_terrain (docs/kiln/sigport.md "Qualified on this build"; no hash list compiled in).
enum class BuildQualification { Qualified, Offline, PolicyDisabled, Unqualified };
BuildQualification check_build_qualification(const KilnApi* api) {
    KilnBuildInfo build{};
    build.size = sizeof build;
    if (!api || !api->build_info || api->build_info(&build) != KILN_OK)
        return BuildQualification::Offline;
    if (!build.verified || !build.hooks_enabled)
        return BuildQualification::PolicyDisabled;
    static constexpr char qualification[] = "qualified/build.filtered_terrain";
    return api->feature && api->feature({qualification, sizeof qualification - 1})
        ? BuildQualification::Qualified
        : BuildQualification::Unqualified;
}
} // namespace

void kiln_tools_carve_uninstall() {
    // The service closes admission and drains active invocations before changing these links.
    kiln::tools::set_unload_step("carve:caps");
    kiln_tools_report_hook(KILN_TOOL_HOOK_KERNEL_FILTER, 0);
    kiln_tools_report_hook(KILN_TOOL_HOOK_BUILDING_SUPPRESS, 0);
    report_capability(carve_caps, carve_parent, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                      "terrain removal hooks are not installed");
    kiln::tools::set_unload_step("carve:unsub");
    buildings_sub.reset();
    dispatch_sub.reset();
    kernel_sub.reset();
    if (carve_owner) {
        kiln::tools::set_unload_step("carve:hooks_revoke");
        if (carve_hooks && carve_hooks->revoke_owner) carve_hooks->revoke_owner(carve_owner);
        kiln::tools::set_unload_step("carve:owner_revoke");
        if (carve_api && carve_api->owner_revoke) carve_api->owner_revoke(carve_owner);
    }
    kiln::tools::set_unload_step("carve:done");
    carve_owner = carve_parent = 0;
    report_at.store(-1, std::memory_order_relaxed);
    report_total_at.store(-1, std::memory_order_relaxed);
    carve_api = nullptr;
    carve_hooks = nullptr;
    carve_caps = nullptr;
}

void kiln_tools_carve_install(const KilnApi* api, KilnOwner owner) {
    kiln_tools_carve_uninstall();
    if (!api || api->size < sizeof(KilnApi) || !api->service) return;
    carve_parent = owner;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service({KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1},
                                                                 KILN_CAPS_VERSION));
    if (caps && caps->header.version >= KILN_CAPS_VERSION &&
        caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) && caps->report) carve_caps = caps;
    const auto qual = check_build_qualification(api);
    if (qual == BuildQualification::Offline) {
        report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_OFFLINE,
                          "no game build information is available for terrain removal");
        return;
    }
    if (qual == BuildQualification::PolicyDisabled) {
        report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                          "terrain removal requires a verified executable with game hooks enabled");
        return;
    }
    if (qual == BuildQualification::Unqualified) {
        report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                          "this game build is not qualified for build.filtered_terrain");
        return;
    }
    const auto* hooks = kiln::hooks_v2(api);
    const auto* gf_api = static_cast<const KilnGateFunctionsApi*>(
        api->service({KILN_GATE_FUNCTIONS_SERVICE, sizeof(KILN_GATE_FUNCTIONS_SERVICE) - 1}, KILN_GATE_FUNCTIONS_VERSION));
    if (!hooks || !gf_api || hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) ||
        !hooks->read_original || !hooks->code_state || !hooks->revoke_owner ||
        !api->owner_create || !api->owner_revoke) {
        report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, hooks ? KILN_CAP_REASON_SERVICE_OLDER :
                          KILN_CAP_REASON_SERVICE_MISSING, "hook provenance and child-owner lifecycle APIs are required");
        return;
    }
    report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                      "terrain removal symbols or original entry bytes are not qualified");
    const uintptr_t kernel = gf::tools::terrainCarveKernel::address(gf_api);
    const uintptr_t dispatch = gf::tools::terrainCarveDispatch::address(gf_api);
    const uintptr_t buildings = gf::tools::removeBuildingVoxels::address(gf_api);
    kt::CodeConflict conflict;
    if (!kernel || !dispatch || !buildings ||
        kernel == buildings || kernel == dispatch || dispatch == buildings ||
        !prologue(hooks, kernel, kernel_prologue, gf::tools::terrainCarveKernel::kSymbol, conflict) ||
        !prologue(hooks, dispatch, dispatch_prologue, gf::tools::terrainCarveDispatch::kSymbol, conflict) ||
        !prologue(hooks, buildings, building_prologue, gf::tools::removeBuildingVoxels::kSymbol, conflict)) {
        if (conflict.symbol) report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_CONFLICT,
                                               conflict.describe(api).c_str());
        return;
    }
    // Optional: the trace's removal report layout. Unresolved or unqualified, strokes are traced as unmeasured.
    ReportLayout layout;
    if (!api->constant || api->constant({"tools/carve.report", sizeof("tools/carve.report") - 1}, &layout.report) != KILN_OK ||
        api->constant({"tools/carve.report_total", sizeof("tools/carve.report_total") - 1}, &layout.total) != KILN_OK ||
        !report_layout_ok(layout)) layout = {};
    report_at.store(layout.report, std::memory_order_relaxed);
    report_total_at.store(layout.total, std::memory_order_relaxed);
    carve_owner = api->owner_create({"kiln.tools.carve", sizeof("kiln.tools.carve") - 1});
    if (!carve_owner || carve_owner == owner) {
        carve_owner = 0; // Never revoke the parent, even if an invalid owner factory returns it.
        report_capability(carve_caps, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                          "could not create the terrain removal hook owner");
        return;
    }
    carve_api = api;
    carve_hooks = hooks;
    kernel_sub.assign(gf_api, gf::tools::terrainCarveKernel::override_fn(gf_api, carve_owner, &on_kernel_override, 0, 0, "tools/TerrainCarveKernel"));
    if (kernel_sub)
        dispatch_sub.assign(gf_api, gf::tools::terrainCarveDispatch::override_fn(gf_api, carve_owner, &on_dispatch_override, 0, 0, "tools/TerrainCarveDispatch"));
    if (dispatch_sub)
        buildings_sub.assign(gf_api, gf::tools::removeBuildingVoxels::before(gf_api, carve_owner, &on_buildings_before, 0, 0, "tools/RemoveBuildingVoxels"));
    if (!kernel_sub || !dispatch_sub || !buildings_sub) {
        const auto* reporter = carve_caps;
        kiln_tools_carve_uninstall();
        report_capability(reporter, owner, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
                          "could not install all terrain removal hooks");
        return;
    }
    kiln_tools_report_hook(KILN_TOOL_HOOK_KERNEL_FILTER, 1);
    kiln_tools_report_hook(KILN_TOOL_HOOK_BUILDING_SUPPRESS, 1);
    report_capability(carve_caps, owner, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
}
