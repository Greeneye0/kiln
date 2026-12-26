// SPDX-License-Identifier: MIT
// native-wrap-call: a native mod that wraps one call of the game by its name (docs/kiln/services/hooks.md). The gravity
// system asks players.terminalFallSpeed how fast a body may fall; this wrapper halves the answer for that one call. Every
// other caller of players.terminalFallSpeed gets the game's own answer.
#include <cstddef>
#include <cstring>
#include <string>

#include "game_functions/players.g.h"  // kiln::gate::functions::players::gravity::call_terminalSpeed
#include "kiln_native.h"

namespace {
namespace gf = kiln::gate::functions;
using Call = gf::players::gravity::call_terminalSpeed;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
float (*g_next)(void* actor) = nullptr;  // the rest of the chain, then the game's players.terminalFallSpeed

// The callee's own signature. It runs on a job thread, often: it takes no lock and waits for nothing.
float HalfTerminalSpeed(void* actor) { return g_next(actor) * 0.5f; }

void say(const std::string& text) { g_api->log(g_owner, KILN_LOG_INFO, KilnStr{text.data(), text.size()}); }
}  // namespace

extern "C" __declspec(dllexport) int KILN_CALL kiln_native_init(const KilnNativeContext* ctx) {
    if (!KILN_NATIVE_CONTEXT_HAS_V1(ctx)) return KILN_NATIVE_INIT_UNSUPPORTED;
    g_api = ctx->api;
    g_owner = ctx->owner;
    if (!ctx->hooks_enabled) return say("native-wrap-call: hooks are off: nothing to do"), KILN_NATIVE_INIT_OK;
    const KilnGateFunctionsApi* table = gf::bind_from(g_api);
    if (!table) return say("native-wrap-call: this Kiln has no kiln.gate.functions"), KILN_NATIVE_INIT_OK;
    KilnHandle handle = 0;  // unsubscribe(handle) takes the wrapper out; the mod's unload does too
    const KilnResult rc = Call::wrap(g_owner, nullptr, reinterpret_cast<void*>(&HalfTerminalSpeed),
                                     reinterpret_cast<void**>(&g_next), &handle);
    if (rc == KILN_OK) return say("native-wrap-call: the gravity system's fastest fall is halved"), KILN_NATIVE_INIT_OK;
    // Not wrapped: find_call says why (the call was not found in this build, or somebody changed it).
    KilnGameCallPointInfo info{};
    info.size = sizeof info;
    const bool has_calls = table->header.size >= offsetof(KilnGateFunctionsApi, find_call) + sizeof(table->find_call);
    if (has_calls && table->find_call(KilnStr{Call::kName, std::strlen(Call::kName)}, &info) == KILN_OK)
        say(std::string("native-wrap-call: not wrapped: ") + info.reason);
    else
        say("native-wrap-call: not wrapped: this Kiln has no named calls");
    return KILN_NATIVE_INIT_OK;
}
