// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
// Scope the game's terrain cost builder via kiln.gate.functions, not InventoryPay. The game applies this exact
// material list once, copies it into its building history, then mutates voxels. Missing hooks refuse at tool
// dispatch; failures here return zero from the cost wrapper BEFORE ApplyMaterials/history/voxel mutation.
// See docs/kiln/services/tool-payment.md.
#include "terrain_payment.h"
#include "terrain_cost_math.h"
#include "../code_conflict.h"
#include "../unload_step.h"
#include "kiln_tools_policy.h"
#include "game_functions/tools.g.h"
#include "kiln_hook.hpp"
#include "services/kiln_caps.h"
#include <cstring>
#ifdef _MSC_VER
#include <windows.h>
#endif

namespace kiln_tools_payment {
namespace {
namespace gf = kiln::gate::functions;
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
ManualSub cost_sub, wrapper_sub;
constexpr size_t cell_offset = 0x28;
// Lifecycle calls run only with dispatch stopped and drained.
const KilnApi* lifecycle_api = nullptr;
const KilnHooksApi* lifecycle_hooks = nullptr;
const KilnGateFunctionsApi* lifecycle_gf = nullptr;
KilnOwner hook_owner = 0, capability_owner = 0;

// This is NOT a second tool-policy TLS: it is the stack of cost-wrapper calls on this thread. The only policy is the
// immutable snapshot provided by kiln.tools. Matching the list/op/description prevents unrelated nested costs from
// inheriting an outer wrapper's payment, and the stack is restored even on a nested call's refusal.
struct Invocation {
    void* list;
    void* operation;
    void* description;
    uint32_t item, rate;
    uint8_t cell;
    bool failed = false;
    uint32_t builds = 0;
    Invocation* previous;
};
thread_local Invocation* current = nullptr;
struct Scope {
    Invocation& invocation;
    explicit Scope(Invocation& i) : invocation(i) { current = &i; }
    ~Scope() { current = invocation.previous; }
};

bool is_add(const KilnToolPolicyView* policy) { return policy && policy->mode == 2; }

// Each SEH frame contains no destructor-bearing local. Never fall back to vanilla costs for a refused custom add.
bool selection(const KilnToolPolicyView* policy, void* description, uint8_t* cell, uint32_t* item, uint32_t* rate) {
#ifdef _MSC_VER
    __try {
#endif
        if (!policy || policy->size < sizeof(*policy) || !description || !policy->pool ||
            !policy->pool_count || policy->pool_count > 256) return false;
        *cell = *(static_cast<const uint8_t*>(description) + cell_offset);
        if (!*cell || *cell >= 128) return false;
        bool found = false;
        for (uint32_t i = 0; i < policy->pool_count; ++i) {
            const auto& entry = policy->pool[i];
            if (entry.cell != *cell) continue;
            if (found || !entry.item || !entry.voxels_per_item) return false;
            *item = entry.item; *rate = entry.voxels_per_item; found = true;
        }
        return found;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
bool empty_list(void* raw) {
#ifdef _MSC_VER
    __try {
#endif
        if (!raw) return false;
        const auto* list = static_cast<const MaterialList*>(raw);
        return list->count == 0 && list->capacity <= 4096 && (!list->capacity || list->data);
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
void discard_list(void* raw) {
#ifdef _MSC_VER
    __try {
#endif
        if (raw) static_cast<MaterialList*>(raw)->count = 0;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { }
#endif
}
bool check_appended_material(void* raw, Material* added, const Material* expected) {
#ifdef _MSC_VER
    __try {
#endif
        const auto* list = static_cast<const MaterialList*>(raw);
        return added && list->count == 1 && list->data && added == list->data &&
               std::memcmp(list->data, expected, sizeof *expected) == 0;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
bool check_description_cell(void* description, uint8_t expected) {
#ifdef _MSC_VER
    __try {
#endif
        return *(static_cast<const uint8_t*>(description) + cell_offset) == expected;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
bool put_cost(Invocation* invocation, float volume) {
    if (!empty_list(invocation->list) || !check_description_cell(invocation->description, invocation->cell)) return false;
    uint32_t count = 0;
    if (!price(volume, invocation->rate, count)) return false;
    if (!count) return true;
    Material material{};
    material.item = invocation->item; material.count = count;
    // Append with the GAME'S allocator/callback via kiln.gate.functions, never an STL allocation in game-owned storage.
    const auto added_r = gf::tools::materialListAppend::call(lifecycle_gf, hook_owner, invocation->list, &material);
    if (!added_r.ok()) return false;
    return check_appended_material(invocation->list, static_cast<Material*>(added_r.value), &material);
}
void on_cost_before(gf::tools::terrainCostBuild::BeforeEvent& ev) {
    Invocation* invocation = current;
    if (!invocation || invocation->list != ev.list || invocation->operation != ev.operation ||
        invocation->description != ev.description) {
        return;
    }
    ++invocation->builds;
    if (invocation->failed || !put_cost(invocation, ev.volume)) invocation->failed = true;
    ev.cancel();
}
bool final_cost(void* raw, uint32_t item, uint32_t count) {
#ifdef _MSC_VER
    __try {
#endif
        const auto* list = static_cast<const MaterialList*>(raw);
        if (!count) return list->count == 0;
        Material expected{}; expected.item = item; expected.count = count;
        return list->count == 1 && list->data && std::memcmp(list->data, &expected, sizeof expected) == 0;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
bool call_wrapper_guarded(gf::tools::terrainCostScale::OverrideEvent& ev, float* fraction) {
#ifdef _MSC_VER
    __try {
#endif
        if (ev.call_original() != KILN_OK) return false;
        *fraction = ev.result();
        return true;
#ifdef _MSC_VER
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
#endif
}
void on_wrapper_override(gf::tools::terrainCostScale::OverrideEvent& ev) {
    const KilnToolPolicyView* policy = kiln_tools_active_policy();
    if (!is_add(policy)) {
        (void)ev.call_original();
        return;
    }
    uint8_t cell = 0;
    uint32_t item = 0, rate = 0, ignored = 0;
    if (!selection(policy, ev.description, &cell, &item, &rate) || !price(ev.volume, rate, ignored) ||
        !empty_list(ev.list) || ev.volume == 0) {
        ev.set_result(0.0f);
        return;
    }
    Invocation invocation{ev.list, ev.operation, ev.description, item, rate, cell, false, 0, current};
    Scope scope(invocation);
    float fraction = 0;
    // The continuation only builds costs and asks for stock. The actual debit is in AddTerrain's later ApplyMaterials.
    // Its fraction<1 branch clears the list and calls our builder AGAIN on fraction*volume; do not cache the first cost.
    if (!call_wrapper_guarded(ev, &fraction) ||
        invocation.failed || !invocation.builds || !std::isfinite(fraction) || fraction < 0 || fraction > 1 ||
        !price(fraction < 1 ? fraction * ev.volume : ev.volume, rate, ignored) ||
        (fraction > 0 && !ignored) || !final_cost(ev.list, item, ignored)) {
        discard_list(ev.list);
        ev.set_result(0.0f);
        return;
    }
    ev.set_result(fraction);
}

KilnStr text(const char* s) { return {s, std::strlen(s)}; }
void report(const KilnApi* api, KilnOwner owner, bool installed, const char* reason, uint32_t code = KILN_CAP_REASON_SYMBOL_MISSING) {
    kiln_tools_report_hook(KILN_TOOL_HOOK_COST, installed ? 1 : 0);
    if (!api || api->size < offsetof(KilnApi, service) + sizeof(api->service) || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(api->service(text(KILN_CAPS_SERVICE), KILN_CAPS_VERSION));
    if (caps && caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(caps->report) && caps->report)
        caps->report(owner, text("build.paid_terrain"), installed ? KILN_CAP_AVAILABLE : KILN_CAP_UNAVAILABLE,
                     installed ? static_cast<uint32_t>(KILN_CAP_REASON_NONE) : code, text(reason));
}
bool prologue(const KilnHooksApi* hooks, uintptr_t address, const uint8_t (&expected)[16], size_t extent,
              const char* symbol, kt::CodeConflict& conflict) {
    uint8_t original[16]{};
    // Physical Kiln detours remain after their last link is revoked. Compare the FILE's prologue, not live bytes,
    // and accept managed detours on retry while refusing foreign or unreadable code anywhere in the qualified seam.
    return hooks->read_original(address, original, sizeof original) == KILN_OK &&
           std::memcmp(original, expected, sizeof original) == 0 && conflict.known(hooks, symbol, address, extent);
}
}
}

extern "C" bool kiln_tools_payment_install(const KilnApi* api, KilnOwner owner) {
    using namespace kiln_tools_payment;
    kiln_tools_payment_uninstall();
    const auto* gf_api = api && api->service
        ? static_cast<const KilnGateFunctionsApi*>(api->service(text(KILN_GATE_FUNCTIONS_SERVICE), KILN_GATE_FUNCTIONS_VERSION))
        : nullptr;
    const uintptr_t cost = gf_api ? gf::tools::terrainCostBuild::address(gf_api) : 0;
    const uintptr_t wrapper = gf_api ? gf::tools::terrainCostScale::address(gf_api) : 0;
    const uintptr_t append = gf_api ? gf::tools::materialListAppend::address(gf_api) : 0;
    int64_t offset = -1;
    bool mapped = api && api->size >= offsetof(KilnApi, constant) + sizeof(api->constant) &&
                  api->owner_create && api->owner_revoke && api->feature && api->feature(text("tools.paid_terrain")) &&
                  cost && wrapper && append && api->constant &&
                  api->constant(text("tools/cost.cell"), &offset) == KILN_OK && offset == 0x28;
    if (!mapped) {
        report(api, owner, false, "terrain cost builder, affordability wrapper, material-list append or cell layout missing");
        return false;
    }
    const auto* hooks = kiln::hooks_v2(api);
    const uint8_t cost_entry[] = {0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c,0x24,0x10,0x48,0x89,0x74,0x24,0x18,0x57};
    const uint8_t wrapper_entry[] = {0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x74,0x24,0x10,0x48,0x89,0x7c,0x24,0x18,0x41};
    kt::CodeConflict conflict;
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, code_state) + sizeof(hooks->code_state) ||
        !hooks->read_original || !hooks->code_state || !hooks->revoke_owner ||
        !prologue(hooks, cost, cost_entry, 164, gf::tools::terrainCostBuild::kSymbol, conflict) ||
        !prologue(hooks, wrapper, wrapper_entry, 176, gf::tools::terrainCostScale::kSymbol, conflict) ||
        !conflict.known(hooks, gf::tools::materialListAppend::kSymbol, append, 176)) {
        if (conflict.symbol) report(api, owner, false, conflict.describe(api).c_str(), KILN_CAP_REASON_CONFLICT);
        else report(api, owner, false, "terrain payment code cannot be qualified");
        return false;
    }
    hook_owner = api->owner_create(text("kiln.tools.payment"));
    if (!hook_owner || hook_owner == owner) {
        hook_owner = 0; // A bad owner factory must never let this package hook or retire the parent.
        report(api, owner, false, "terrain payment hook owner could not be created", KILN_CAP_REASON_FAULTED);
        return false;
    }
    lifecycle_api = api; lifecycle_hooks = hooks; lifecycle_gf = gf_api; capability_owner = owner;
    cost_sub.assign(gf_api, gf::tools::terrainCostBuild::before(gf_api, hook_owner, &on_cost_before, 0, 0, "tools/TerrainCostBuild"));
    if (cost_sub)
        wrapper_sub.assign(gf_api, gf::tools::terrainCostScale::override_fn(gf_api, hook_owner, &on_wrapper_override, 0, 0, "tools/TerrainCostScale"));
    if (!cost_sub || !wrapper_sub) {
        kiln_tools_payment_uninstall();
        report(api, owner, false, "terrain cost hooks could not both be installed; paid tool actions refuse", KILN_CAP_REASON_FAULTED);
        return false;
    }
    report(api, owner, true, "tool pool item/rate shapes the game's paid and history-recorded material list; bag then connected magic stock");
    return true;
}

extern "C" void kiln_tools_payment_uninstall() {
    using namespace kiln_tools_payment;
    kiln::tools::set_unload_step("payment:caps");
    report(lifecycle_api, capability_owner, false, "terrain payment hooks stopped; paid tool actions refuse", KILN_CAP_REASON_POLICY);
    kiln::tools::set_unload_step("payment:unsub");
    wrapper_sub.reset();
    cost_sub.reset();
    if (hook_owner) {
        kiln::tools::set_unload_step("payment:hooks_revoke");
        if (lifecycle_hooks && lifecycle_hooks->revoke_owner) lifecycle_hooks->revoke_owner(hook_owner);
        kiln::tools::set_unload_step("payment:owner_revoke");
        if (lifecycle_api && lifecycle_api->owner_revoke) lifecycle_api->owner_revoke(hook_owner);
    }
    kiln::tools::set_unload_step("payment:done");
    hook_owner = 0; capability_owner = 0; lifecycle_api = nullptr; lifecycle_hooks = nullptr; lifecycle_gf = nullptr;
}
