/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): the same build's core and Kiln.Ui only, never an ABI promise.
 *
 * kiln.internal.ui.values.host v1 (v1-gate-local): Kiln.Ui hands kiln.ui.values (services/ui_values.cpp) its disposer once,
 * so a Gate request localUi.provider removes the calling mod's own live UI provider through that registration's own
 * Dispose (UiValueRegistration: Kiln.Ui's record of it, ProviderChanged once, the native removal), never around it. Like
 * kiln.internal.mod-values.backend (mod_values_host.h):
 *  - resolved only through the KilnApi view api_for_managed_host() (api.cpp api_service_managed_host); it is no in-core
 *    service (svc::find never has it), so the plugins', the services' and the public views never resolve it, and nobody
 *    may publish the name (api.cpp register_published, managed_host_name). NULL on a server (kiln.ui.values is client
 *    only) and in safe idle;
 *  - exact: Kiln.Ui takes the table only with header.version == KILN_UI_VALUES_HOST_VERSION and header.size ==
 *    sizeof(KilnUiValuesHostApi). A layout change is a new version, not an appended member;
 *  - not a sandbox: native code in the process can reach anything.
 *
 * bind_gate_disposer(fn, user): the first bind wins for the life of the process (fn and user live as long: Kiln.Ui's
 * static UiGateRemoval.Dispose); the same bind again is OK, another one INVALID_ARGUMENT (logged), a NULL fn
 * INVALID_ARGUMENT, a server UNAVAILABLE. Any thread.
 *
 * The core calls fn(requester, handle, user) at the client's Gate turn (the game's main thread), with none of
 * kiln.ui.values' locks held, only after it found `handle` live and registered under `requester`. fn looks the handle up in
 * Kiln.Ui's own records (the bridges' registrations, never a second store), checks the registration's mod is `requester`,
 * disposes it as the mod's own Dispose does and returns 1. It returns 0 when Kiln.Ui keeps no registration of that handle
 * it can dispose (nothing done), 2 when its record names another mod (nothing done), and a negative number when the
 * disposal threw (logged by Kiln.Ui). It never lets an exception out. The core checks afterwards that the provider is gone.
 *
 * The managed mirror is managed/services/Kiln.Ui/UiGateRemoval.cs.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_UI_VALUES_HOST_SERVICE "kiln.internal.ui.values.host"
#define KILN_UI_VALUES_HOST_VERSION 1u

extern "C" {

typedef int32_t(KILN_CALL* KilnUiGateDisposeFn)(KilnOwner requester, KilnHandle handle, void* user);

typedef struct KilnUiValuesHostApi {
    KilnServiceHeader header; /* { sizeof(KilnUiValuesHostApi), KILN_UI_VALUES_HOST_VERSION }: exact */
    KilnResult(KILN_CALL* bind_gate_disposer)(KilnUiGateDisposeFn fn, void* user);
} KilnUiValuesHostApi; /* 16 bytes */
}

static_assert(sizeof(KilnUiValuesHostApi) == 16 && offsetof(KilnUiValuesHostApi, bind_gate_disposer) == 8,
              "kiln.internal.ui.values.host v1 (Kiln-internal; exact version and size, not an ABI promise)");

namespace kiln::uivalues {
const KilnUiValuesHostApi* host_table();  // services/ui_values.cpp; NULL on a server
}
