// SPDX-License-Identifier: MIT
// kiln.gate.actions v1 (abi/services/kiln_gate_actions.h) and the Kiln-internal kiln.internal.gate.actions v1
// (../gate_actions.h): the in-core service around the actions store (gate_actions_store.cpp). Owner labels come from
// kiln.internal.gate owner_info, a catalog row's liveness from the Gate's field names (gate_host.h).
// gate: binder core (no game memory here: the actions' binders touch it)
#include <chrono>
#include <string>

#include "../log.h"
#include "gate_actions_store.h"
#include "gate_host.h"
#include "service.h"

namespace kiln::gate {
namespace {

ActionStore* g_store = nullptr;

std::string a_owner_label(void*, KilnOwner o) {
    const KilnGateInternalApi* t = table_internal();
    if (!t || !o) return {};
    KilnGateOwnerInfo info{};
    info.size = sizeof info;
    const KilnResult rc = t->owner_info(o, &info);
    if (rc != KILN_OK && rc != KILN_ERR_REVOKED) return {};
    return info.label;
}
uint32_t a_field_by_name(void*, std::string_view registry, std::string_view field) { return field_by_name(registry, field); }
uint64_t a_now_us(void*) {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::microseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}
void a_log(void*, int level, const char* text) { log::writef(level, "kiln", "%s", text); }

bool init() {
    if (g_store) return true;
    ActionsEnv env;
    env.owner_label = &a_owner_label;
    env.field_by_name = &a_field_by_name;
    env.now_us = &a_now_us;
    env.log = &a_log;
    env.watch_action = [](void*, uint64_t ticket) { return watch_action(ticket); };
    g_store = new ActionStore(env);  // process lifetime: binders keep the internal table until exit
    return true;
}

#define S(expr) (g_store || init() ? (expr) : KILN_ERR_UNAVAILABLE)
KilnResult KILN_CALL t_catalog_json(char* b, size_t c, size_t* l) { return S(g_store->catalog_json(b, c, l)); }
KilnResult KILN_CALL t_find(KilnStr n, uint32_t f, KilnGateActionInfo* out) { return S(g_store->find(n, f, out)); }
KilnResult KILN_CALL t_receipt_json(uint64_t t, char* b, size_t c, size_t* l) { return S(g_store->receipt_json(t, b, c, l)); }
KilnResult KILN_CALL t_records_json(char* b, size_t c, size_t* l) { return S(g_store->records_json(b, c, l)); }
KilnResult KILN_CALL i_register_actions(KilnOwner s, const KilnGateKindDesc* k, uint32_t first, const KilnGateActionDesc* a,
                                        uint32_t n) {
    return S(g_store->register_actions(s, k, first, a, n));
}
KilnResult KILN_CALL i_record(const KilnGateActionRecord* r) { return S(g_store->record(r)); }
#undef S

const KilnGateActionsApi kActions = {
    {sizeof(KilnGateActionsApi), KILN_GATE_ACTIONS_VERSION},
    &t_catalog_json, &t_find, &t_receipt_json, &t_records_json,
};
const KilnGateActionsInternalApi kActionsInternal = {
    {sizeof(KilnGateActionsInternalApi), KILN_GATE_ACTIONS_INTERNAL_VERSION},
    sizeof(KilnGateActionDesc),
    sizeof(KilnGateActionRecord),
    &i_register_actions, &i_record,
};

}  // namespace

const KilnGateActionsApi* actions_table() { return &kActions; }
const KilnGateActionsInternalApi* actions_table_internal() { return &kActionsInternal; }

// kiln.gate.actions for every view; kiln.internal.gate.actions only through the services' view (api.cpp's kiln.internal.
// name rule)
KILN_SERVICE(gate_actions, KILN_GATE_ACTIONS_SERVICE, KILN_GATE_ACTIONS_VERSION, &kActions, &init);
KILN_SERVICE(gate_actions_internal, KILN_GATE_ACTIONS_INTERNAL_SERVICE, KILN_GATE_ACTIONS_INTERNAL_VERSION, &kActionsInternal,
             &init);

}  // namespace kiln::gate
