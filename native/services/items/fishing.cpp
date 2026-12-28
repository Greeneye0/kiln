// SPDX-License-Identifier: MIT
// gate: raw-function (non-function call-site anchors inside the catch handout: fishing/WaitForLootFishAddItemCall, fishing/WaitForLootFishCommit, fishing/WaitForLootFishCleanup; a mid-function hook, no game function to call)
// gate: binder itemState (kiln.fishing: server-authoritative catch count factors, layered rules and cancelable
// FishCaughtEvent; lazy mid-hook on WaitForLootFishAddItemCall)
// kiln.fishing v1 (native/core/abi/services/kiln_fishing.h, since 1.0): published by kiln-items.dll next to kiln.items.
// Portable logic: fishing_core.h (host-tested under ASan/UBSan and TSan).
// Sigdb: sigdb/symbols/server.d/fishing.json (inherited by client); docs/re/fishing.md section 4.
#include "fishing.h"

#include <windows.h>

#include <atomic>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <string>

#include "fishing_core.h"
#include "fishing_fields.h"
#include "game_functions/content.g.h"
#include "gather_mark.h"
#include "kiln_api.h"
#include "services/kiln_caps.h"
#include "services/kiln_fishing.h"
#include "services/kiln_gather.h"
#include "services/kiln_hooks.h"
#include "services/kiln_types.h"

namespace kitems {
void items_log(int level, const char* fmt, ...);
const KilnApi* items_api();
KilnOwner items_owner();
uintptr_t items_server_world();
uint64_t current_step();

namespace {

namespace gf = kiln::gate::functions;
using fishing_core::Guid;
using fishing_core::HookAction;
using fishing_core::HookDecision;

constexpr const char* kCapRow = "fishing.catch_count";

struct FishingLayout {
    uintptr_t fn_addr = 0;
    uintptr_t add_item_call_addr = 0;
    uintptr_t commit_addr = 0;
    uintptr_t cleanup_addr = 0;
    int64_t iter_server = -1;
    int64_t iter_network = -1;
    int64_t iter_items = -1;
    int64_t network_item = -1;
    int64_t ctx_transition = -1;
    int64_t additem_count_sp = -1;
    int64_t additem_item_sp = -1;
    int64_t additem_err_sp = -1;
    int64_t additem_rem_sp = -1;
    fishing_fields::Fields item;  // what was caught: from kiln.types, read in fishing_ready
};

FishingLayout g_lay;
fishing_core::Engine g_engine;

bool g_site = false;  // the handout and its layout constants resolved (fishing_resolve)
bool g_have = false;  // and a fish can be told from a boot (fishing_ready)
std::string g_unavail_why = "not resolved";
std::atomic<bool> g_hooked{false};
std::atomic<bool> g_faulted{false};
std::atomic<const char*> g_fault_why{nullptr};
std::atomic<bool> g_row_dirty{false};
std::atomic<uint64_t> g_faults{0};

std::mutex g_hook_mu;
KilnHandle g_mid_hook = 0;

bool feat(const char* name) {
    const KilnApi* api = items_api();
    return api && api->feature(KilnStr{name, std::strlen(name)});
}
bool sym(const char* name, uintptr_t* out) {
    *out = 0;
    const KilnApi* api = items_api();
    return api && api->symbol(KilnStr{name, std::strlen(name)}, out) == KILN_OK && *out != 0;
}
bool cst(const char* name, int64_t* out) {
    *out = -1;
    const KilnApi* api = items_api();
    return api && api->constant(KilnStr{name, std::strlen(name)}, out) == KILN_OK;
}

void report_row() {
    const KilnApi* api = items_api();
    if (!api || !api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(
        api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;

    uint32_t state = KILN_CAP_AVAILABLE;
    uint32_t reason = KILN_CAP_REASON_NONE;
    std::string text;
    if (g_faulted.load(std::memory_order_acquire)) {
        state = KILN_CAP_UNAVAILABLE;
        reason = KILN_CAP_REASON_FAULTED;
        const char* why = g_fault_why.load(std::memory_order_acquire);
        text = std::string("fishing catch count is off: ") + (why ? why : "hook faulted");
    } else if (!g_have) {
        state = KILN_CAP_UNAVAILABLE;
        reason = KILN_CAP_REASON_SYMBOL_MISSING;
        text = g_unavail_why.empty() ? "fishing.catch_count did not resolve on this game build" : g_unavail_why;
    } else {
        text = g_hooked.load(std::memory_order_acquire)
                   ? "fishing catch count factors, rules and FishCaughtEvent on the server (hook active)"
                   : "fishing catch count factors, rules and FishCaughtEvent on the server (lazy; no hook until used)";
    }
    caps->report(items_owner(), KilnStr{kCapRow, std::strlen(kCapRow)}, state, reason, KilnStr{text.data(), text.size()});
}

void trip_fault(const char* why, unsigned long code) {
    g_faults.fetch_add(1, std::memory_order_relaxed);
    g_fault_why.store(why, std::memory_order_release);
    const bool first = !g_faulted.exchange(true, std::memory_order_acq_rel);
    g_row_dirty.store(true, std::memory_order_release);
    if (first) {
        items_log(KILN_LOG_ERROR, "kiln.fishing: %s (SEH 0x%08lx); fishing.catch_count is now off for this session",
                  why ? why : "fault", code);
    }
}

struct CapturedCatch {
    KilnEntity player = 0;
    uint32_t item_id = 0;
    uint32_t base_count = 1;
    bool has_fishable_setup = false;
    Guid catch_template_guid{};
    Guid spawn_table_guid{};
    char item_name[128] = {};
};

// Pure SEH frame: no C++ objects with destructors inside __try.
bool read_catch_frame(const KilnRegisters* regs, CapturedCatch* out, unsigned long* seh_code) {
    *seh_code = 0;
    __try {
        out->player = static_cast<KilnEntity>(regs->r8 & 0xffffffffu);
        out->item_id = static_cast<uint32_t>(regs->rdi & 0xffffffffu);
        out->base_count = *reinterpret_cast<const uint32_t*>(regs->rsp + static_cast<uintptr_t>(g_lay.additem_count_sp));
        if (out->base_count == 0) out->base_count = 1;

        const uintptr_t state_ctx = regs->rsi;
        if (state_ctx != 0) {
            // kiln-game-value: sigdb fishing/WaitForLootFish (its pattern holds the `mov rbx,[rcx+8]` that loads the iterator)
            const uintptr_t iter = *reinterpret_cast<const uintptr_t*>(state_ctx + 0x08);
            if (iter != 0) {
                if (g_lay.item.spawn_table >= 0) {
                    const uintptr_t srv_fish = *reinterpret_cast<const uintptr_t*>(iter + static_cast<uintptr_t>(g_lay.iter_server));
                    if (srv_fish != 0) {
                        std::memcpy(out->spawn_table_guid.data(),
                                    reinterpret_cast<const void*>(srv_fish + static_cast<uintptr_t>(g_lay.item.spawn_table)), 16);
                    }
                }
                void* item_reg = *reinterpret_cast<void* const*>(iter + static_cast<uintptr_t>(g_lay.iter_items));
                if (item_reg != nullptr) {
                    const auto found = gf::content::itemRegistryFind::call(items_owner(), out->item_id, item_reg);
                    const uintptr_t info = found.ok() ? reinterpret_cast<uintptr_t>(found.value) : 0;
                    if (info != 0) {
                        out->has_fishable_setup = *reinterpret_cast<const uint8_t*>(info + static_cast<uintptr_t>(g_lay.item.fishable_set)) != 0;
                        if (out->has_fishable_setup) {
                            std::memcpy(out->catch_template_guid.data(),
                                        reinterpret_cast<const void*>(info + static_cast<uintptr_t>(g_lay.item.fishable_entity)), 16);
                        }
                        const uintptr_t bs = info + static_cast<uintptr_t>(g_lay.item.debug_name);
                        const int32_t rel = *reinterpret_cast<const int32_t*>(bs);
                        const uint32_t len = *reinterpret_cast<const uint32_t*>(bs + 4);  // kiln-game-value: not a game value: the engine's BlobString {i32 offset, u32 length}
                        if (rel != 0 && len > 0 && len < 1024) {
                            const char* s = reinterpret_cast<const char*>(bs + static_cast<intptr_t>(rel));
                            const size_t n = len < sizeof(out->item_name) - 1 ? len : sizeof(out->item_name) - 1;
                            std::memcpy(out->item_name, s, n);
                            out->item_name[n] = '\0';
                        }
                    }
                }
            }
        }
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *seh_code = GetExceptionCode();
        return false;
    }
}

bool apply_count_write(KilnRegisters* regs, uint32_t count, unsigned long* seh_code) {
    *seh_code = 0;
    __try {
        *reinterpret_cast<uint32_t*>(regs->rsp + static_cast<uintptr_t>(g_lay.additem_count_sp)) = count;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        *seh_code = GetExceptionCode();
        return false;
    }
}

void KILN_CALL on_wait_for_loot_fish_add_item(KilnRegisters* regs, void*) {
    if (!regs || g_faulted.load(std::memory_order_acquire)) return;

    CapturedCatch cap{};
    unsigned long code = 0;
    if (!read_catch_frame(regs, &cap, &code)) {
        trip_fault("exception reading WaitForLootFish handout frame", code);
        return;
    }

    uint32_t catch_kind = KILN_FISHING_KIND_OTHER;
    if (!g_engine.lookup_catch_template_kind(cap.catch_template_guid.data(), &catch_kind))
        catch_kind = fishing_core::classify_catch(cap.has_fishable_setup, cap.catch_template_guid, cap.item_name);

    const HookDecision dec = g_engine.evaluate_catch(cap.player, cap.item_id, catch_kind,
                                                     cap.catch_template_guid, cap.spawn_table_guid, cap.base_count);
    if (dec.action == HookAction::Hold) {
        regs->rip = g_lay.cleanup_addr;
        return;
    }
    if (dec.action == HookAction::Cancel || dec.count == 0) {
        regs->rip = g_lay.commit_addr;
        return;
    }
    if (dec.count != cap.base_count) {
        if (!apply_count_write(regs, dec.count, &code)) {
            trip_fault("exception writing WaitForLootFish catch count", code);
        }
    }
    // kiln.items.received v5: these items are a fresh reward (rdx: the transaction of the AddItem call that follows)
    if (gather::g_marking.load(std::memory_order_acquire))
        gather::note_tx(reinterpret_cast<const void*>(regs->rdx), gather::kAnySource, current_step(), gather::next_reward(),
                        KILN_GATHER_FISHING);
}

bool ensure_hook_installed() {
    if (g_hooked.load(std::memory_order_acquire)) return true;
    if (!g_have || g_faulted.load(std::memory_order_acquire)) return false;
    std::lock_guard lk(g_hook_mu);
    if (g_hooked.load(std::memory_order_acquire)) return true;

    const KilnApi* api = items_api();
    const auto* hooks = api ? static_cast<const KilnHooksApi*>(
                                  api->service(KilnStr{KILN_HOOKS_SERVICE, sizeof(KILN_HOOKS_SERVICE) - 1}, KILN_HOOKS_VERSION))
                            : nullptr;
    if (!hooks || !hooks->mid) {
        trip_fault("kiln.hooks v2 mid-hook unavailable", 0);
        return false;
    }
    KilnHandle h = 0;
    const KilnResult rc = hooks->mid(items_owner(), g_lay.add_item_call_addr, 0, &on_wait_for_loot_fish_add_item, nullptr, &h);
    if (rc != KILN_OK || h == 0) {
        trip_fault("failed to install WaitForLootFishAddItemCall mid-hook", static_cast<unsigned long>(rc));
        return false;
    }
    g_mid_hook = h;
    g_hooked.store(true, std::memory_order_release);
    g_row_dirty.store(true, std::memory_order_release);
    items_log(KILN_LOG_INFO, "kiln.fishing: installed WaitForLootFishAddItemCall mid-hook at 0x%llx",
              static_cast<unsigned long long>(g_lay.add_item_call_addr));
    return true;
}

bool tick_thread() {
    const KilnApi* api = items_api();
    return !api || !api->on_tick_thread || api->on_tick_thread();
}

// ---- KilnFishingApi v1 implementation ----

uint32_t KILN_CALL api_available() {
    return g_have && !g_faulted.load(std::memory_order_acquire) ? 1u : 0u;
}

KilnResult KILN_CALL api_set_rule(KilnOwner owner, const KilnFishingRule* rule, uint64_t* out_handle) {
    if (!rule) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!api_available()) return KILN_ERR_UNAVAILABLE;
    bool warn_high = false;
    const KilnResult rc = g_engine.set_rule(owner, *rule, out_handle, &warn_high);
    if (rc != KILN_OK) return rc;
    if (warn_high) {
        items_log(KILN_LOG_WARN,
                  "kiln.fishing: owner %llu set a fishing catch count/factor above 100 (untested above 100; large counts "
                  "may fill player inventories and trigger inventory-full rollbacks; running as asked)",
                  static_cast<unsigned long long>(owner));
    }
    if (!ensure_hook_installed()) {
        if (out_handle && *out_handle) g_engine.remove_rule(*out_handle);
        return KILN_ERR_UNAVAILABLE;
    }
    return KILN_OK;
}

KilnResult KILN_CALL api_remove_rule(uint64_t handle) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    return g_engine.remove_rule(handle);
}

KilnResult KILN_CALL api_clear_owner(KilnOwner owner) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    g_engine.clear_owner(owner);
    return KILN_OK;
}

KilnResult KILN_CALL api_get_rule(uint64_t handle, KilnFishingRule* out) {
    return g_engine.get_rule(handle, out);
}

KilnResult KILN_CALL api_list_rules(KilnFishingRuleEntry* buf, uint32_t capacity, uint32_t* out_count) {
    return g_engine.list_rules(buf, capacity, out_count);
}

KilnResult KILN_CALL api_set_registry_factor(const uint8_t template_guid[16], float factor, KilnOwner owner) {
    if (!template_guid || !std::isfinite(factor)) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (factor >= 0.0f && std::fabs(factor - 1.0f) > 1e-6f && !api_available()) return KILN_ERR_UNAVAILABLE;
    bool warn_high = false;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!g_engine.set_registry_factor(template_guid, factor, owner, &warn_high)) return KILN_ERR_INVALID_ARGUMENT;
    if (warn_high) {
        items_log(KILN_LOG_WARN,
                  "kiln.fishing: fishing.catchCountFactor %.2f exceeds 100 (untested above 100; large counts may fill "
                  "player inventories and trigger inventory-full rollbacks; running as asked)",
                  static_cast<double>(factor));
    }
    if (g_engine.needs_hook() && !ensure_hook_installed()) {
        g_engine.set_registry_factor(template_guid, -1.0f, 0);
        return KILN_ERR_UNAVAILABLE;
    }
    return KILN_OK;
}

KilnResult KILN_CALL api_get_registry_factor(const uint8_t template_guid[16], float* out_factor, uint32_t* out_has_registry) {
    if (!g_engine.get_registry_factor(template_guid, out_factor, out_has_registry)) return KILN_ERR_INVALID_ARGUMENT;
    return KILN_OK;
}

KilnResult KILN_CALL api_register_catch_template(const uint8_t template_guid[16], uint32_t catch_kind) {
    if (!template_guid || catch_kind > KILN_FISHING_KIND_TREASURE) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    g_engine.register_catch_template(template_guid, catch_kind);
    return KILN_OK;
}

KilnResult KILN_CALL api_subscribe_catch(KilnOwner owner, KilnFishingCatchFn fn, void* user, uint64_t* out_handle) {
    if (!fn || !out_handle) return KILN_ERR_INVALID_ARGUMENT;
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!api_available()) return KILN_ERR_UNAVAILABLE;
    const KilnResult rc = g_engine.subscribe_catch(owner, fn, user, out_handle);
    if (rc != KILN_OK) return rc;
    if (!ensure_hook_installed()) {
        g_engine.unsubscribe_catch(*out_handle);
        *out_handle = 0;
        return KILN_ERR_UNAVAILABLE;
    }
    return KILN_OK;
}

KilnResult KILN_CALL api_unsubscribe_catch(uint64_t handle) {
    if (!tick_thread()) return KILN_ERR_WRONG_THREAD;
    return g_engine.unsubscribe_catch(handle);
}

KilnResult KILN_CALL api_status(KilnFishingStatus* out) {
    if (!out || out->size < sizeof(KilnFishingStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    out->available = api_available();
    out->hooked = g_hooked.load(std::memory_order_acquire) ? 1u : 0u;
    out->faulted = g_faulted.load(std::memory_order_acquire) ? 1u : 0u;
    const auto m = g_engine.metrics();
    out->active_registry_factors = m.active_registry_factors;
    out->active_rules = m.active_rules;
    out->subscribers = m.subscribers;
    out->catches_seen = m.catches_seen;
    out->catches_modified = m.catches_modified;
    out->catches_canceled = m.catches_canceled;
    out->held_timeouts = m.held_timeouts;
    out->faults = g_faults.load(std::memory_order_relaxed);
    const char* msg = "";
    if (out->faulted) {
        const char* why = g_fault_why.load(std::memory_order_acquire);
        msg = why ? why : "hook faulted";
    } else if (!g_have) {
        msg = g_unavail_why.c_str();
    }
    out->detail = KilnStr{msg, std::strlen(msg)};
    return KILN_OK;
}

const KilnFishingApi kFishingTable = {
    {sizeof(KilnFishingApi), KILN_FISHING_VERSION},
    &api_available,
    &api_set_rule,
    &api_remove_rule,
    &api_clear_owner,
    &api_get_rule,
    &api_list_rules,
    &api_set_registry_factor,
    &api_get_registry_factor,
    &api_register_catch_template,
    &api_subscribe_catch,
    &api_unsubscribe_catch,
    &api_status,
};

}  // namespace

// Plugin main: the handout itself. The rest waits for fishing_ready: kiln.types starts after kiln.items.
void fishing_resolve() {
    g_lay = FishingLayout{};
    g_site = g_have = false;
    g_unavail_why.clear();

    const bool ok = feat("fishing.catch_count") &&
                    sym("fishing/WaitForLootFish", &g_lay.fn_addr) &&
                    sym("fishing/WaitForLootFishAddItemCall", &g_lay.add_item_call_addr) &&
                    sym("fishing/WaitForLootFishCommit", &g_lay.commit_addr) &&
                    sym("fishing/WaitForLootFishCleanup", &g_lay.cleanup_addr) &&
                    cst("fishing/iter.server", &g_lay.iter_server) &&
                    cst("fishing/iter.network", &g_lay.iter_network) &&
                    cst("fishing/iter.items", &g_lay.iter_items) &&
                    cst("fishing/network.item", &g_lay.network_item) &&
                    cst("fishing/ctx.transition", &g_lay.ctx_transition) &&
                    cst("fishing/additem.count_sp", &g_lay.additem_count_sp) &&
                    cst("fishing/additem.item_sp", &g_lay.additem_item_sp) &&
                    cst("fishing/additem.err_sp", &g_lay.additem_err_sp) &&
                    cst("fishing/additem.rem_sp", &g_lay.additem_rem_sp);

    const bool bounds_ok = ok &&
                           g_lay.fn_addr < g_lay.add_item_call_addr &&
                           g_lay.add_item_call_addr + 14 <= g_lay.commit_addr &&
                           g_lay.commit_addr < g_lay.cleanup_addr &&
                           g_lay.cleanup_addr < g_lay.fn_addr + 600 &&
                           g_lay.additem_count_sp == g_lay.additem_item_sp + 8 &&
                           g_lay.additem_rem_sp == g_lay.additem_err_sp + 8 &&
                           g_lay.iter_server > 0 && g_lay.iter_network > 0 && g_lay.iter_items > 0;

    if (!bounds_ok) {
        g_unavail_why = "fishing.catch_count did not resolve on this game build";
        report_row();
        return;
    }

    g_unavail_why = "Kiln is still starting";
    g_site = true;
}

// Every service is up: read what tells a fish from a boot. Without it fishing.catch_count is off, with the reason: a rule
// for fish would either do nothing or count for boots too.
void fishing_ready() {
    if (!g_site) return;
    std::string why;
    if (!gf::content::itemRegistryFind::is_resolved()) {
        why = std::string(fishing_fields::kUnsure) + "the item lookup did not resolve";
    } else {
        fishing_fields::read(kiln::game_enum::types(items_api()), &g_lay.item, &why);
    }
    g_have = why.empty();
    g_unavail_why = why;
    report_row();
    if (!g_have) {
        items_log(KILN_LOG_WARN, "kiln.fishing: fishing.catch_count is off: %s", why.c_str());
        return;
    }
    items_log(KILN_LOG_INFO, "kiln.fishing: ready (lazy; WaitForLootFishAddItemCall=0x%llx, spawnTableOff=%lld, fishableOff=%lld)",
              static_cast<unsigned long long>(g_lay.add_item_call_addr), static_cast<long long>(g_lay.item.spawn_table),
              static_cast<long long>(g_lay.item.fishable_set));
}

void fishing_publish() {
    const KilnApi* api = items_api();
    if (!api) return;
    api->register_service(items_owner(), KilnStr{KILN_FISHING_SERVICE, sizeof(KILN_FISHING_SERVICE) - 1}, &kFishingTable);
}

void fishing_mark() { ensure_hook_installed(); }

void fishing_pre() {
    if (g_row_dirty.exchange(false, std::memory_order_acq_rel)) report_row();
    g_engine.pump_tick_events();
}

void fishing_world_stop() {
    g_engine.world_stop();
}

void fishing_cancel_owner(KilnOwner owner) {
    g_engine.clear_owner(owner);
}

}  // namespace kitems
