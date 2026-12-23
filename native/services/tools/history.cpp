// SPDX-License-Identifier: MIT
// gate: binder tools (kiln.tools: tool strokes counted per family owner as the Gate's event:ToolAction, lock-free; families reach it through one path, G13's kiln:toolFamilies feeds it)
#include <windows.h>
#include <cstring>
#include "game_functions/tools.g.h"
#include "history.h"
#include "history_create.h"
#include "qualified_entry.h"
#include "kiln_hook.hpp"
#include "include/kiln_tools_policy.h"
#include "action_trace.h"
#include "unload_step.h"

namespace {
namespace gf = kiln::gate::functions;
using ExactFn = bool(KILN_CALL*)(const void* materials);
using RegisterExactFn = void(KILN_CALL*)(ExactFn);
kiln::tools::HistoryTags<> g_tags;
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
ManualSub g_begin_sub;
RegisterExactFn g_register_exact = nullptr;
const KilnApi* g_api = nullptr;
const KilnHooksApi* g_hooks = nullptr;
const KilnGateFunctionsApi* g_gf = nullptr;
KilnOwner g_child = 0;
KilnHandle g_world = 0;
bool g_installed = false;

void on_history_begin(gf::tools::historyBegin::OverrideEvent& ev) {
    // Read the sole policy TLS, owned by the tools impact binding. The original history creation is also observed for
    // vanilla actions: a ring slot reused by vanilla must never inherit a previous tool action's exact-refund tag.
    const bool policy = kiln_tools_active_policy() != nullptr;
    const uintptr_t entry = kiln::tools::create_history(
        g_tags,
        [&](uintptr_t a, uintptr_t s) -> uintptr_t {
            ev.allocator = a;
            ev.storage = s;
            return ev.call_original() == KILN_OK ? static_cast<uintptr_t>(ev.result()) : 0;
        },
        [](uintptr_t s) { (void)gf::tools::historyDiscard::call(g_gf, g_child, static_cast<uint64_t>(s)); },
        static_cast<uintptr_t>(ev.allocator), static_cast<uintptr_t>(ev.storage), policy);
    // A stroke inside a base without an undo record is cancelled by the game: the stroke's trace says so.
    if (policy && !entry) kiln::tools::note_no_undo_record();
    ev.set_result(static_cast<uint64_t>(entry));
}

void KILN_CALL world_changed(const KilnWorldEvent* event, void*) {
    if (event && event->kind == KILN_WORLD_SERVER &&
        (event->event == KILN_WORLD_STOPPING || event->event == KILN_WORLD_STARTED)) g_tags.reset();
}

KilnStr str(const char* text) { return {text, std::strlen(text)}; }
}

void kiln_tools_history_uninstall() {
    // The caller has closed/drained policy admission AND quiesced native undo/world jobs. Do not use this for a
    // mod unregister: its already-recorded native history must keep exact refunds until the world has ended.
    kiln::tools::set_unload_step("history:unsub");
    kiln_tools_report_hook(KILN_TOOL_HOOK_HISTORY_COST, 0);
    if (g_register_exact) g_register_exact(nullptr);
    g_register_exact = nullptr;
    g_begin_sub.reset();
    kiln::tools::set_unload_step("history:hooks_revoke");
    if (g_child && g_hooks) g_hooks->revoke_owner(g_child);
    kiln::tools::set_unload_step("history:owner_revoke");
    if (g_child && g_api) g_api->owner_revoke(g_child);
    kiln::tools::set_unload_step("history:done");
    g_child = 0;
    g_world = 0;
    g_tags.reset();
    g_gf = nullptr;
    g_hooks = nullptr;
    g_api = nullptr;
    g_installed = false;
}

extern "C" KILN_EXPORT bool KILN_CALL kiln_tools_history_exact(const void* materials) {
    return g_tags.exact(reinterpret_cast<uintptr_t>(materials));
}

bool kiln_tools_history_install(const KilnApi* api, KilnOwner owner) {
    if (g_installed) return true;
    if (!api || !owner || !api->feature || !api->constant || !api->session ||
        !api->subscribe_world || !api->owner_create || !api->owner_revoke || !api->feature(str("tools.history"))) return false;
    const auto* hooks = kiln::hooks_v2(api);
    if (!hooks || !hooks->revoke_owner) return false;
    const auto* gf_api = static_cast<const KilnGateFunctionsApi*>(
        api->service(str(KILN_GATE_FUNCTIONS_SERVICE), KILN_GATE_FUNCTIONS_VERSION));
    if (!gf_api) return false;
    KilnSessionInfo session{};
    session.size = sizeof session;
    if (api->session(&session) != KILN_OK || !session.lifecycle) return false;
    const uintptr_t begin = gf::tools::historyBegin::address(gf_api);
    const uintptr_t discard = gf::tools::historyDiscard::address(gf_api);
    int64_t materials = 0;
    if (!begin || !discard ||
        api->constant(str("tools/history.materials"), &materials) != KILN_OK || materials != 0x110) return false;
    // Both the hooked allocator and the direct discard call must retain qualified executable entries.
    constexpr uint8_t begin_entry[]={0x48,0x89,0x5c,0x24,0x08,0x48,0x89,0x6c,0x24,0x10,0x48,0x89,0x74,0x24,0x18};
    constexpr uint8_t discard_entry[]={0x48,0x89,0x5c,0x24,0x10,0x48,0x89,0x6c,0x24,0x18,0x57,0x41,0x56,0x41,0x57};
    if(!kt::qualified_entry(hooks,begin,begin_entry) || !kt::qualified_entry(hooks,discard,discard_entry))return false;
    // Rules can be absent; then there are no building multipliers to suppress. If it is present, require the exact
    // bridge on this build instead of silently allowing a doubled refund or waived yield takeback.
    const HMODULE rules = GetModuleHandleW(L"kiln-rules.dll");
    RegisterExactFn register_exact = nullptr;
    if (rules) {
        register_exact = reinterpret_cast<RegisterExactFn>(GetProcAddress(rules, "kiln_rules_exact_history"));
        if (!register_exact) return false;
    }
    const KilnOwner child = api->owner_create(str("kiln.tools.history"));
    if (!child || child == owner) return false;
    g_api = api;
    g_hooks = hooks;
    g_gf = gf_api;
    g_child = child;
    if (api->subscribe_world(child, &world_changed, nullptr, &g_world) != KILN_OK) {
        kiln_tools_history_uninstall();
        return false;
    }
    g_tags.reset();
    g_begin_sub.assign(gf_api, gf::tools::historyBegin::override_fn(gf_api, child, &on_history_begin, 0, 0, "tools/HistoryBegin"));
    if (!g_begin_sub) {
        kiln_tools_history_uninstall();
        return false;
    }
    g_register_exact = register_exact;
    if (register_exact) register_exact(&kiln_tools_history_exact);
    g_installed = true;
    return true;
}
