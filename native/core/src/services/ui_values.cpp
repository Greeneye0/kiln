// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's own UI memory kiln.ui.values and its siblings read and draw into on this client:
// the client-owned kind localUi, schema/registry/localUi.json (mods' providers recorded with their owner, nothing of
// it reaches another player); DESIGN 8.1 G15)
// kiln.ui.values v1 (abi/services/kiln_ui_values.h): the table, the owner registry and the value chain. Plain C++ over
// Env (ui_values_internal.h); ui_values_service.cpp wires it to the core.
//
// Registry. Every registration belongs to an owner and is counted against the owner's stable mod id (its registry
// name, which a reload of the same mod keeps): 128 at a time, value, line, slot and change subscriptions together.
// Each list keeps registration order. A dispatch takes the list's immutable snapshot once and calls from it; adding or
// removing changes the master list under the lock and publishes a new snapshot for the next dispatch, so nothing is
// ever added or removed under a running callback. A removed provider is flagged dead first: it is not called again,
// also not by a dispatch that still holds the old snapshot. Retired owners are dropped by the core's retirement
// notification; pruning when reg::version moves also covers hosts without that notification.
//
// Faults. A structured exception in a provider, an invalid edit or KILN_ERR_INTERNAL returned count as one fault; five
// in a row remove the registration (logged). An accepted edit or a pass-through resets the count; refusals do not
// count and are logged once per change of reason.
#include <algorithm>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <exception>
#include <mutex>
#include <unordered_map>

#include "ui_values_gate.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {

constexpr KilnHandle kHandleTag = 0x5576ull << 48;  // kiln.ui.values handles ("Uv"): another service's are not found
constexpr KilnHandle kHandleMask = (1ull << 48) - 1;

// The capability row of each list (change subscriptions follow the value rows: none of their own).
const char* const kRows[kLists] = {"ui.values.detail",        "ui.values.slot",   "ui.values.held",
                                   "ui.values.hud",           "ui.values.hud",    "ui.values.hud",
                                   "ui.values.tooltip_lines", "ui.slots.inspect", nullptr, "ui.gemforge.inspect",
                                   "ui.tooltip.values", "ui.slots.click", "ui.slots.tint", "ui.chest.buttons", "map.view",
                                   "ui.tooltip.perks", "ui.tooltip.stats"};
const char* const kListNames[kLists] = {"detail", "slot",  "held",  "health", "stamina", "mana",  "lines", "slots",
                                        "changes", "gemforge", "values", "clicks", "tints", "chest", "map", "perks", "stats"};

// Edit masks per value kind (chapter 05a §5.1).
constexpr uint32_t kMask[kValueKinds] = {
    KUI_FRACTION | KUI_CURRENT | KUI_MAXIMUM | KUI_LABEL | KUI_GAME_LABEL,  // detail
    KUI_FRACTION | KUI_CURRENT | KUI_MAXIMUM,                               // slot
    KUI_CURRENT | KUI_MAXIMUM,                                              // held
    KUI_CURRENT | KUI_MAXIMUM,                                              // health
    KUI_CURRENT | KUI_MAXIMUM,                                              // stamina
    KUI_CURRENT | KUI_MAXIMUM,                                              // mana
};

struct Registry {
    std::mutex mu;
    ProviderList all[kLists];
    std::shared_ptr<const ProviderList> snap[kLists];
    std::unordered_map<std::string, uint32_t> per_mod;
    uint64_t next_seq = 1;
};
Registry* g_reg = new Registry;  // never destroyed: a game thread may dispatch while the process ends
std::atomic<uint32_t> g_count[kLists];
std::atomic<bool> g_disabled[kLists];
std::atomic<uint64_t> g_revision[kLists];
std::atomic<uint64_t> g_reg_seen{0};
std::atomic<uint64_t> g_reset_epoch{1};

static_assert(kLists <= 32, "t_cached_mask assumes <= 32 provider lists");
struct ThreadSnapSlot {
    uint64_t epoch = 0;
    uint64_t rev = ~uint64_t{0};
    uint32_t pin = 0;
    std::shared_ptr<const ProviderList> snap;
};
thread_local uint32_t t_cached_mask = 0;  // POD bitmask: avoids touching ThreadSnapSlot TLS init on steady empty lists
ThreadSnapSlot& thread_snap_slot(uint32_t list) {
    thread_local ThreadSnapSlot slots[kLists];
    return slots[list];
}
void release_thread_snap(uint32_t list) {
    ThreadSnapSlot& slot = thread_snap_slot(list);
    if (slot.pin == 0) {
        slot.snap.reset();
        slot.rev = ~uint64_t{0};
        t_cached_mask &= ~(uint32_t{1} << list);
    }
}

bool owner_alive_cached(const Provider& p) {
    if (auto rv = env().registry_version) {
        const uint64_t v = rv();
        if (p.alive_at.load(std::memory_order_acquire) == v) return true;
        if (!env().owner_alive(p.owner)) return false;
        p.alive_at.store(v, std::memory_order_release);
        return true;
    }
    return env().owner_alive(p.owner);
}

struct Installs {
    std::mutex mu;
    Installer fn[kLists] = {};
    int state[kLists] = {};  // 0 not tried, 1 installed, -1 failed
};
Installs& installs() {
    static Installs* i = new Installs;  // function-local: the installers register at static init of other files
    return *i;
}

const std::shared_ptr<const ProviderList>& empty_list() {
    static const auto* e = new std::shared_ptr<const ProviderList>(std::make_shared<const ProviderList>());
    return *e;
}

void publish_locked(uint32_t list) {
    g_reg->snap[list] = std::make_shared<const ProviderList>(g_reg->all[list]);
    g_count[list].store(static_cast<uint32_t>(g_reg->all[list].size()), std::memory_order_release);
    g_revision[list].fetch_add(1, std::memory_order_acq_rel);
}

// Takes `p` out of its list (lock held). False when it was not there.
bool drop_locked(const std::shared_ptr<Provider>& p) {
    auto& v = g_reg->all[p->list];
    const auto it = std::find(v.begin(), v.end(), p);
    if (it == v.end()) return false;
    p->live.store(false, std::memory_order_release);
    v.erase(it);
    auto m = g_reg->per_mod.find(p->mod);
    if (m != g_reg->per_mod.end() && m->second > 0 && --m->second == 0) g_reg->per_mod.erase(m);
    publish_locked(p->list);
    return true;
}

// Drops the registrations of owners the core no longer knows, when its owner registry moved since the last look.
void prune_if_moved() {
    if (!env().registry_version || !env().owner_alive) return;
    if (env().registry_version() == g_reg_seen.load(std::memory_order_acquire)) return;
    size_t removed = 0;
    bool tints_emptied = false;
    {
        std::lock_guard lk(g_reg->mu);
        const uint64_t v = env().registry_version();
        if (v == g_reg_seen.load(std::memory_order_relaxed)) return;
        for (uint32_t idx = 0; idx < kLists; ++idx) {
            auto& list = g_reg->all[idx];
            std::vector<std::shared_ptr<Provider>> dead;
            for (const auto& p : list)
                if (!env().owner_alive(p->owner)) dead.push_back(p);
            for (const auto& p : dead) removed += drop_locked(p) ? 1 : 0;
            if (idx == kListTints && !dead.empty() && list.empty()) tints_emptied = true;
        }
        g_reg_seen.store(v, std::memory_order_release);
    }
    if (tints_emptied) tints_check_unsubscribe();
    if (removed) logf(KILN_LOG_DEBUG, "ui.values: %zu registration(s) of retired owners removed", removed);
}

uint32_t reason_of(uint32_t r) { return r >= KUI_REJECTED && r <= KUI_NO_TOOLTIP ? r : KUI_REJECTED; }

void clear_registration(KilnUiRegistration* out) {
    out->ok = 0;
    out->reason = KUI_REASON_NONE;
    out->reserved = 0;
    out->handle = 0;
}

template <class F>
KilnResult guarded(const char* what, F&& f) noexcept {
    try {
        return f();
    } catch (const std::exception& e) {
        logf(KILN_LOG_ERROR, "ui.values: %s failed: %s", what, e.what());
    } catch (...) {
        logf(KILN_LOG_ERROR, "ui.values: %s failed", what);
    }
    return KILN_ERR_INTERNAL;
}

// Registration shared by every list: the caller checked the list-specific arguments.
KilnResult register_in(KilnOwner owner, uint32_t list, uint32_t item, void* fn, void* user, KilnUiRegistration* out,
                       uint32_t flags = 0) {
    if (!env().client_side || !env().client_side()) return KILN_ERR_UNAVAILABLE;
    if (!env().owner_alive(owner)) return KILN_ERR_REVOKED;
    if (list == kListLines && (!env().row_available || !env().row_available("kiln.ui")))
        return KILN_ERR_UNAVAILABLE;  // a missing window backend can appear later; do not latch an install failure
    if (!ensure_installed(list)) return KILN_ERR_UNAVAILABLE;
    // kiln#249: a detail view's server entity is looked up in the slot capture's last frame, which works in every UI frame
    // from then on, so only a detail-view provider that asked for the entity brings the capture in (the others work as before
    // and pay nothing). Best effort: without it (the slot row off or its hooks not installable) the provider works and the
    // entity stays clear.
    if (wants_server_entity(list, flags)) ensure_installed(kListSlots);
    return add(owner, list, item, fn, user, out, flags);
}

// ---- the table ----
KilnResult KILN_CALL t_subscribe(KilnOwner owner, uint32_t kind, uint32_t item_filter, KilnUiValueFn fn, void* user,
                                 KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn || kind >= kValueKinds) return KILN_ERR_INVALID_ARGUMENT;
    if (kind >= KUI_HEALTH && item_filter != 0) return KILN_ERR_INVALID_ARGUMENT;  // HUD kinds: no item
    return guarded("subscribe",
                   [&] { return register_in(owner, kind, item_filter, reinterpret_cast<void*>(fn), user, out); });
}

KilnResult KILN_CALL t_subscribe_flags(KilnOwner owner, uint32_t kind, uint32_t item_filter, uint32_t flags, KilnUiValueFn fn,
                                       void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn || kind >= kValueKinds) return KILN_ERR_INVALID_ARGUMENT;
    if (kind >= KUI_HEALTH && item_filter != 0) return KILN_ERR_INVALID_ARGUMENT;  // HUD kinds: no item
    // kiln#249: only the detail view's bar can ask for the item's server entity (slot, held and HUD values never have it)
    if ((flags & ~static_cast<uint32_t>(KUI_BAR_SERVER_ENTITY)) || (flags && kind != KUI_DETAIL)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("subscribe_flags",
                   [&] { return register_in(owner, kind, item_filter, reinterpret_cast<void*>(fn), user, out, flags); });
}

KilnResult KILN_CALL t_tooltip_lines(KilnOwner owner, uint32_t item_filter, KilnUiLinesFn fn, void* user,
                                     KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_lines",
                   [&] { return register_in(owner, kListLines, item_filter, reinterpret_cast<void*>(fn), user, out); });
}

KilnResult KILN_CALL t_unsubscribe(KilnHandle h) {
    return guarded("unsubscribe", [&] { return remove(h); });
}

KilnResult KILN_CALL t_copy_slots(KilnOwner owner, uint64_t expected_session, uint64_t expected_frame,
                                  KilnUiSlotsFrame* frame, KilnUiVisibleSlot* slots, uint32_t capacity,
                                  uint32_t* required) {
    if (owner == 0 || !frame || frame->size < sizeof(KilnUiSlotsFrame) || !required || (capacity && !slots))
        return KILN_ERR_INVALID_ARGUMENT;
    return guarded("copy_slots", [&] {
        return slots_copy(owner, expected_session, expected_frame, frame, reinterpret_cast<KilnUiVisibleSlotV2*>(slots), capacity, required);
    });
}

KilnResult KILN_CALL t_subscribe_slots(KilnOwner owner, KilnUiSlotsFn fn, void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("subscribe_slots",
                   [&] { return register_in(owner, kListSlots, 0, reinterpret_cast<void*>(fn), user, out); });
}

KilnResult KILN_CALL t_subscribe_changes(KilnOwner owner, KilnUiValueChangedFn fn, void* user,
                                         KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("subscribe_changes", [&] { return changes_subscribe(owner, fn, user, out); });
}

KilnResult KILN_CALL t_open_tooltip_details(KilnOwner owner, KilnUiTooltipOpen* out) {
    if (owner == 0 || !out || out->size < sizeof(KilnUiTooltipOpen)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("open_tooltip_details", [&] { return tooltip_open(owner, out); });
}

KilnResult KILN_CALL t_close_tooltip_details(KilnOwner owner) {
    if (owner == 0) return KILN_ERR_INVALID_ARGUMENT;
    const KilnResult rc = guarded("close_tooltip_details", [&] { return tooltip_close(owner); });
    if (rc == KILN_OK && env().gate_noted) env().gate_noted(owner, 2, "kiln.ui.values close_tooltip_details");
    return rc;
}

KilnResult KILN_CALL t_tooltip_details(KilnOwner owner, uint32_t which, KilnUiTooltipDetails* out) {
    if (owner == 0 || !out || out->size < sizeof(KilnUiTooltipDetails)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_details", [&] { return tooltip_details(owner, which, out); });
}

KilnResult KILN_CALL t_refresh_tooltip_details(KilnOwner owner, KilnUiTooltipOpen* out) {
    if (owner == 0 || !out || out->size < sizeof(KilnUiTooltipOpen)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("refresh_tooltip_details", [&] { return tooltip_refresh(owner, out); });
}

KilnResult KILN_CALL t_copy_gemforge(KilnOwner owner, uint64_t session, uint64_t frame, KilnUiGemForgeFrame* out,
    KilnUiGemForgeCandidate* rows, uint32_t capacity, uint32_t* required) {
    if (!owner || !out || out->size < sizeof(*out) || !required || (capacity && !rows) || capacity > 4096 ||
        (capacity && rows[0].size < sizeof(*rows))) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("copy_gemforge_candidates", [&] { return gemforge_copy(owner, session, frame, out, rows, capacity, required); });
}

KilnResult KILN_CALL t_subscribe_gemforge(KilnOwner owner, KilnUiGemForgeFn fn, void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof(*out)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("subscribe_gemforge_candidates", [&] {
        return register_in(owner, kListGemForge, 0, reinterpret_cast<void*>(fn), user, out);
    });
}

KilnResult KILN_CALL t_gemforge_sockets(KilnOwner owner, uint32_t category_mask) {
    const KilnResult rc = guarded("gemforge_sockets", [&] { return sockets_set(owner, category_mask); });
    if (rc == KILN_OK && env().gate_noted) env().gate_noted(owner, 1, "kiln.ui.values gemforge_sockets");
    return rc;
}

KilnResult KILN_CALL t_gemforge_sources(KilnOwner owner, const KilnUiGemForgeSource* rows, uint32_t count,
                                        const KilnUiGemForgePayer* payers, uint32_t payer_count) {
    const KilnResult rc = guarded("gemforge_sources", [&] { return sources_set(owner, rows, count, payers, payer_count); });
    if (rc == KILN_OK && env().gate_noted) env().gate_noted(owner, 1, "kiln.ui.values gemforge_sources");
    return rc;
}

KilnResult KILN_CALL t_gemforge_sources_state(KilnUiGemForgeSourcesState* out) {
    return guarded("gemforge_sources_state", [&] { return sources_state(out); });
}

KilnResult KILN_CALL t_tooltip_lines_native(KilnOwner owner, uint32_t item_filter, uint32_t flags, KilnUiLinesFn fn,
                                            void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn || (flags & ~static_cast<uint32_t>(KUI_LINES_IN_GAME_TOOLTIP | KUI_LINES_SERVER_ENTITY)))
        return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_lines_native", [&] {
        const KilnResult rc = register_in(owner, kListLines, item_filter, reinterpret_cast<void*>(fn), user, out, flags);
        // the game's tooltip is a bonus: without ui.tooltip.lines the lines stay in the details window
        if (rc == KILN_OK && out->ok && (flags & KUI_LINES_IN_GAME_TOOLTIP)) tooltip_lines_request();
        return rc;
    });
}

KilnResult KILN_CALL t_tooltip_values(KilnOwner owner, uint32_t item_filter, KilnUiScaleFn fn, void* user,
                                      KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_values",
                   [&] { return register_in(owner, kListValues, item_filter, reinterpret_cast<void*>(fn), user, out); });
}

KilnResult KILN_CALL t_tooltip_values_flags(KilnOwner owner, uint32_t item_filter, uint32_t flags, KilnUiScaleFn fn, void* user,
                                            KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn || (flags & ~static_cast<uint32_t>(KUI_VALUES_SERVER_ENTITY))) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_values_flags", [&] {
        return register_in(owner, kListValues, item_filter, reinterpret_cast<void*>(fn), user, out, flags);
    });
}

// Kiln-internal (Kiln.Blocks' Items.SetPerk): the game's perk rows of a detail occurrence read the provider's slots.
KilnResult KILN_CALL t_tooltip_perks(KilnOwner owner, uint32_t item_filter, uint32_t flags, KilnUiPerksFn fn, void* user,
                                     KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (owner == 0 || !fn || (flags & ~static_cast<uint32_t>(KUI_PERKS_SERVER_ENTITY))) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_perks", [&] {
        return register_in(owner, kListPerks, item_filter, reinterpret_cast<void*>(fn), user, out, flags);
    });
}

KilnResult KILN_CALL t_tooltip_stats(KilnOwner owner, KilnUiStatsFn fn, void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof(KilnUiRegistration)) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_stats", [&] {
        return register_in(owner, kListStats, 0, reinterpret_cast<void*>(fn), user, out, KUI_VALUES_SERVER_ENTITY);
    });
}

KilnResult KILN_CALL t_tooltip_stat_shown(uint32_t label, int32_t value) {
    const auto* c = current_detail();
    if (!c || !c->ok || !label) return KILN_ERR_UNAVAILABLE;
    for (uint32_t i = 0; i < c->shown_count; ++i)
        if (c->shown_stats[i].label == label && c->shown_stats[i].value == value) return KILN_OK;
    return KILN_ERR_NOT_FOUND;
}

KilnResult KILN_CALL t_tooltip_perks_shown(uint32_t* mask) {
    if (!mask) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_perks_shown", [&] { return tooltip_perks_shown(mask); });
}

KilnResult KILN_CALL t_tooltip_native_state(KilnUiTooltipNativeState* out) {
    if (!out || out->size < sizeof(KilnUiTooltipNativeState)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("tooltip_native_state", [&] { return tooltip_native_state(out); });
}

KilnResult KILN_CALL t_gemforge_linked_stock(uint32_t on, const KilnUiGemForgeStock* rows, uint32_t count) {
    return guarded("gemforge_linked_stock", [&] { return sources_linked_stock(on, rows, count); });
}

const KilnUiValuesApi kTable = {
    {sizeof(KilnUiValuesApi), KILN_UI_VALUES_VERSION},
    &t_subscribe,
    &t_tooltip_lines,
    &t_unsubscribe,
    &t_copy_slots,
    &t_subscribe_slots,
    &t_subscribe_changes,
    &t_open_tooltip_details,
    &t_close_tooltip_details,
    &t_tooltip_details,
    &t_refresh_tooltip_details,
    &t_copy_gemforge,
    &t_subscribe_gemforge,
    &t_gemforge_sockets,
    &t_gemforge_sources,
    &t_gemforge_sources_state,
    &t_tooltip_lines_native,
    &t_tooltip_values,
    &t_tooltip_native_state,
    &t_gemforge_linked_stock,
    &t_tooltip_values_flags,
    &t_subscribe_flags,
    &t_tooltip_perks,
    &t_tooltip_perks_shown,
    &t_tooltip_stats,
    &t_tooltip_stat_shown,
};

// ---- text ops for providers ----
thread_local CallState* t_call = nullptr;

CallState* call_of(const KilnUiProviderContext* c) {
    if (!c || c->size < sizeof(KilnUiProviderContext)) return nullptr;
    CallState* cs = t_call;
    if (!cs || c->reserved != cs || cs->magic != kCallMagic || !cs->provider) return nullptr;
    return cs;
}

KilnResult KILN_CALL op_intern(const KilnUiProviderContext* c, KilnStr s, KilnUiTextId* out) {
    CallState* cs = call_of(c);
    if (!cs || !out || (s.len && !s.ptr)) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (s.len > kCallbackTextBytes - std::min(cs->bytes, kCallbackTextBytes)) {
        cs->latched = KUI_TEXT_BUDGET;
        return KILN_ERR_BUFFER_TOO_SMALL;
    }
    const KilnResult rc = guarded(
        "intern", [&] { return text::intern(cs->provider->mod, std::string_view(s.ptr ? s.ptr : "", s.len), out); });
    if (rc == KILN_OK)
        cs->bytes += s.len;
    else if (rc == KILN_ERR_BUFFER_TOO_SMALL)
        cs->latched = KUI_TEXT_BUDGET;
    return rc;
}

KilnResult KILN_CALL op_resolve(const KilnUiProviderContext* c, KilnUiTextId id, KilnStr* out) {
    CallState* cs = call_of(c);
    if (!cs || !out) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("resolve", [&] {
        if (id != 0 && id != cs->input_label && !text::held_by(id, cs->provider->mod)) return KILN_ERR_NOT_FOUND;
        std::string_view v;
        if (!text::bytes(id, &v)) return KILN_ERR_NOT_FOUND;
        *out = KilnStr{v.data(), v.size()};
        return KILN_OK;
    });
}

const KilnUiTextOps kTextOps = {sizeof(KilnUiTextOps), 1, &op_intern, &op_resolve};

thread_local int t_chain_depth = 0;

}  // namespace

// ---- environment and log ----
Env& env() {
    static Env* e = new Env;
    return *e;
}

void logf(int level, const char* fmt, ...) {
    if (!env().log) return;
    char text[768];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(text, sizeof text, fmt, a);
    va_end(a);
    env().log(level, text);
}

KilnResult register_list(KilnOwner owner, uint32_t list, uint32_t item, void* fn, void* user, KilnUiRegistration* out) {
    return register_in(owner, list, item, fn, user, out);
}

const char* row_of(uint32_t list) { return list < kLists ? kRows[list] : nullptr; }

// ---- registry ----
KilnResult add(KilnOwner owner, uint32_t list, uint32_t item, void* fn, void* user, KilnUiRegistration* out,
               uint32_t flags, std::string_view caption) {
    prune_if_moved();
    if (list >= kLists || !fn || !out) return KILN_ERR_INVALID_ARGUMENT;
    if (!env().owner_alive(owner)) return KILN_ERR_REVOKED;
    std::string mod = env().owner_name(owner);
    std::lock_guard lk(g_reg->mu);
    const uint64_t ver = env().registry_version ? env().registry_version() : 0;
    if (!env().owner_alive(owner)) return KILN_ERR_REVOKED;  // retirement may have won before the lock
    uint32_t& held = g_reg->per_mod[mod];
    if (held >= kRegistrationsPerMod) {
        out->ok = 0;
        out->reason = KUI_REGISTRATION_BUDGET;
        out->handle = 0;
        return KILN_OK;
    }
    // Native chest text is permanent: reject registration/row/duplicate constraints before charging it.
    // Registry -> text store is the lock order; the text store never calls the provider registry while locked.
    KilnUiTextId label = 0;
    if (list == kListChest) {
        if (g_reg->all[list].size() >= 4) { out->reason = KUI_REGISTRATION_BUDGET; return KILN_OK; }
        for (const auto& existing : g_reg->all[list]) {
            std::string_view prior;
            if (text::bytes(existing->label, &prior) && prior == caption) { out->reason = KUI_REJECTED; return KILN_OK; }
        }
    }
    auto p = std::make_shared<Provider>();
    if (list == kListChest && text::intern(mod, caption, &label) != KILN_OK) {
        out->reason = KUI_TEXT_BUDGET; return KILN_OK;
    }
    p->seq = g_reg->next_seq++;
    p->handle = kHandleTag | (p->seq & kHandleMask);
    p->owner = owner;
    p->mod = std::move(mod);
    p->list = list;
    p->item = item;
    p->flags = flags;
    p->label = label;
    p->fn = fn;
    p->user = user;
    if (env().registry_version) p->alive_at.store(ver, std::memory_order_release);
    g_reg->all[list].push_back(p);
    ++held;
    publish_locked(list);
    out->ok = 1;
    out->reason = KUI_REASON_NONE;
    out->handle = p->handle;
    // the Gate (G15): a mod's provider of the game's UI, recorded under its owner (no lock of the Gate's calls back here)
    if (env().gate_noted) env().gate_noted(owner, 0, row_of(list) ? row_of(list) : "kiln.ui.values provider");
    return KILN_OK;
}

uint32_t live_providers() {
    if (!g_reg) return 0;
    std::lock_guard lk(g_reg->mu);
    size_t n = 0;
    for (const auto& list : g_reg->all) n += list.size();
    return static_cast<uint32_t>(n);
}

KilnResult remove(KilnHandle h) {
    if ((h & ~kHandleMask) != kHandleTag) return KILN_ERR_NOT_FOUND;
    prune_if_moved();
    bool removed = false;
    bool tints_emptied = false;
    {
        std::lock_guard lk(g_reg->mu);
        for (uint32_t idx = 0; idx < kLists && !removed; ++idx) {
            auto& list = g_reg->all[idx];
            for (const auto& p : list)
                if (p->handle == h) {
                    const auto keep = p;  // drop_locked erases the list's reference
                    removed = drop_locked(keep);
                    if (removed && idx == kListTints && list.empty()) tints_emptied = true;
                    break;
                }
        }
    }
    if (tints_emptied) tints_check_unsubscribe();
    return removed ? KILN_OK : KILN_ERR_NOT_FOUND;
}

// ---- localUi.provider: a mod's own provider out through Kiln.Ui's Dispose (v1-gate-local, ui_values_gate.h) ----
namespace {
struct Disposer {
    std::mutex mu;
    KilnUiGateDisposeFn fn = nullptr;  // Kiln.Ui's (kiln.internal.ui.values.host bind_gate_disposer): process lifetime
    void* user = nullptr;
};
Disposer& disposer() {
    static auto* d = new Disposer;  // never destroyed, as the registry
    return *d;
}
// 0: no live provider has h; 1: the requester's; 2: another owner's
int provider_of(KilnHandle h, KilnOwner requester) {
    std::lock_guard lk(g_reg->mu);
    for (const auto& list : g_reg->all)
        for (const auto& p : list)
            if (p->handle == h) return p->owner == requester ? 1 : 2;
    return 0;
}
}  // namespace

KilnResult gate_disposer_bind(KilnUiGateDisposeFn fn, void* user) {
    if (!env().client_side || !env().client_side()) return KILN_ERR_UNAVAILABLE;
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    Disposer& d = disposer();
    std::lock_guard lk(d.mu);
    if (d.fn == fn && d.user == user) return KILN_OK;  // the same bind again
    if (d.fn) {
        logf(KILN_LOG_WARN, "ui.values: a second Gate disposer refused (the first bind stays for the process)");
        return KILN_ERR_INVALID_ARGUMENT;
    }
    d.fn = fn, d.user = user;
    return KILN_OK;
}

void gate_disposer_reset_for_tests() {
    Disposer& d = disposer();
    std::lock_guard lk(d.mu);
    d.fn = nullptr, d.user = nullptr;
}

GateRemove remove_for_gate(KilnOwner requester, KilnHandle h) {
    if (!h || (h & ~kHandleMask) != kHandleTag) return GateRemove::NotFound;
    prune_if_moved();
    switch (provider_of(h, requester)) {
        case 0: return GateRemove::NotFound;
        case 2: return GateRemove::NotOwn;
        default: break;
    }
    KilnUiGateDisposeFn fn = nullptr;
    void* user = nullptr;
    {
        Disposer& d = disposer();
        std::lock_guard lk(d.mu);
        if (!d.fn) return GateRemove::NoDisposer;
        fn = d.fn, user = d.user;
    }
    // outside every lock: Dispose takes the registry's lock itself (unsubscribe), runs Kiln.Ui's own removal and its
    // ProviderChanged (mod code, which may register or remove providers itself)
    int32_t rc = -1;
    try {
        rc = fn(requester, h, user);
    } catch (...) {
        rc = -1;
    }
    if (rc == 2) return GateRemove::NotOwn;  // Kiln.Ui's own record names another mod: nothing done
    const bool live = provider_of(h, requester) != 0;
    if (rc < 0) {
        logf(KILN_LOG_WARN, "ui.values: Kiln.Ui's disposal of provider 0x%llx for the Gate faulted (%s)",
             static_cast<unsigned long long>(h), live ? "still live" : "gone");
        return GateRemove::Faulted;
    }
    if (rc > 0) return live ? GateRemove::Kept : GateRemove::Removed;
    return live ? GateRemove::Unbridged : GateRemove::Raced;
}

std::shared_ptr<const ProviderList> providers(uint32_t list) {
    if (list >= kLists) return empty_list();
    if (g_count[list].load(std::memory_order_acquire) == 0) {
        if (t_cached_mask & (uint32_t{1} << list)) release_thread_snap(list);
        return empty_list();
    }
    prune_if_moved();
    if (g_count[list].load(std::memory_order_acquire) == 0) {
        if (t_cached_mask & (uint32_t{1} << list)) release_thread_snap(list);
        return empty_list();
    }
    const uint64_t epoch = g_reset_epoch.load(std::memory_order_acquire);
    const uint64_t rev = g_revision[list].load(std::memory_order_acquire);
    ThreadSnapSlot& slot = thread_snap_slot(list);
    if (slot.epoch == epoch && slot.rev == rev && slot.snap && !slot.snap->empty()) return slot.snap;
    std::shared_ptr<const ProviderList> snap;
    uint64_t live_epoch = 0;
    uint64_t live_rev = 0;
    {
        std::lock_guard lk(g_reg->mu);
        snap = g_reg->snap[list] ? g_reg->snap[list] : empty_list();
        live_epoch = g_reset_epoch.load(std::memory_order_relaxed);
        live_rev = g_revision[list].load(std::memory_order_relaxed);
    }
    if (snap->empty()) {
        if (slot.pin == 0) {
            slot.snap.reset();
            slot.epoch = live_epoch;
            slot.rev = ~uint64_t{0};
            t_cached_mask &= ~(uint32_t{1} << list);
        }
        return empty_list();
    }
    if (slot.pin == 0) {
        slot.snap = snap;
        slot.epoch = live_epoch;
        slot.rev = live_rev;
        t_cached_mask |= (uint32_t{1} << list);
    }
    return snap;
}

ProviderSnapshot providers_fast(uint32_t list) {
    if (list >= kLists) return ProviderSnapshot(empty_list().get(), nullptr);
    if (g_count[list].load(std::memory_order_acquire) == 0) {
        if (t_cached_mask & (uint32_t{1} << list)) release_thread_snap(list);
        return ProviderSnapshot(empty_list().get(), nullptr);
    }
    prune_if_moved();
    if (g_count[list].load(std::memory_order_acquire) == 0) {
        if (t_cached_mask & (uint32_t{1} << list)) release_thread_snap(list);
        return ProviderSnapshot(empty_list().get(), nullptr);
    }
    const uint64_t epoch = g_reset_epoch.load(std::memory_order_acquire);
    const uint64_t rev = g_revision[list].load(std::memory_order_acquire);
    ThreadSnapSlot& slot = thread_snap_slot(list);
    if (slot.epoch == epoch && slot.rev == rev && slot.snap && !slot.snap->empty()) {
        ++slot.pin;
        return ProviderSnapshot(slot.snap.get(), &slot.pin);
    }
    std::shared_ptr<const ProviderList> snap;
    uint64_t live_epoch = 0;
    uint64_t live_rev = 0;
    {
        std::lock_guard lk(g_reg->mu);
        snap = g_reg->snap[list] ? g_reg->snap[list] : empty_list();
        live_epoch = g_reset_epoch.load(std::memory_order_relaxed);
        live_rev = g_revision[list].load(std::memory_order_relaxed);
    }
    if (snap->empty()) {
        if (slot.pin == 0) {
            slot.snap.reset();
            slot.epoch = live_epoch;
            slot.rev = ~uint64_t{0};
            t_cached_mask &= ~(uint32_t{1} << list);
        }
        return ProviderSnapshot(empty_list().get(), nullptr);
    }
    if (slot.pin == 0) {
        slot.snap = std::move(snap);
        slot.epoch = live_epoch;
        slot.rev = live_rev;
        t_cached_mask |= (uint32_t{1} << list);
        ++slot.pin;
        return ProviderSnapshot(slot.snap.get(), &slot.pin);
    }
    return ProviderSnapshot(std::move(snap));
}

bool any(uint32_t list) {
    return list < kLists && !g_disabled[list].load(std::memory_order_acquire) &&
           g_count[list].load(std::memory_order_acquire) != 0;
}
uint64_t providers_revision(uint32_t list) { return g_revision[list].load(std::memory_order_acquire); }

bool provider_live(const Provider& p) {
    return !g_disabled[p.list].load(std::memory_order_acquire) && p.live.load(std::memory_order_acquire) &&
           owner_alive_cached(p);
}

bool wants_server_entity(uint32_t list, uint32_t flags) {
    return (list == kListLines && (flags & KUI_LINES_SERVER_ENTITY)) || (list == kListValues && (flags & KUI_VALUES_SERVER_ENTITY)) ||
           (list == KUI_DETAIL && (flags & KUI_BAR_SERVER_ENTITY)) || (list == kListPerks && (flags & KUI_PERKS_SERVER_ENTITY)) ||
           list == kListStats;
}

bool provider_wants_server_entity(const Provider& p) { return wants_server_entity(p.list, p.flags); }

bool any_wants_server_entity(const ProviderList& list) {
    for (const auto& p : list)
        if (provider_wants_server_entity(*p)) return true;
    return false;
}

void withhold_server_entity(KilnUiItemView* v) {
    v->server_entity = 0;
    v->flags &= ~static_cast<uint32_t>(KUI_SERVER_ENTITY);
}

void owner_retired(KilnOwner owner) {
    bool tints_emptied = false;
    {
        std::lock_guard lk(g_reg->mu);
        for (uint32_t idx = 0; idx < kLists; ++idx) {
            auto& list = g_reg->all[idx];
            const auto snapshot = list;
            bool dropped = false;
            for (const auto& p : snapshot)
                if (p->owner == owner) dropped |= drop_locked(p);
            if (idx == kListTints && dropped && list.empty()) tints_emptied = true;
        }
    }
    if (tints_emptied) tints_check_unsubscribe();
    stage_owner_retired(owner);
    sockets_owner_retired(owner);
    sources_owner_retired(owner);
    confirm_owner_retired(owner);  // kiln.ui.confirm: its questions go without a call
    entity_screens_owner_retired(owner);  // kiln.ui.entityscreens: its requests go without a call
    entity_nav_owner_retired(owner);      // kiln.ui.entityscreens v3: its navigation session ends without a call
    map_owner_retired(owner);             // kiln.map v2: its requests go without a call
    screenrows_owner_retired(owner);      // kiln.ui.screenrows: its rows and presses go
    damagenumbers_owner_retired(owner);   // kiln.ui.damagenumbers: its handlers and hide clear
    enemybars_owner_retired(owner);       // kiln.ui.enemybars: its global/per-entity bar hides clear
    playerbars_owner_retired(owner);      // kiln.ui.playerbars: its tick spacings clear
}

size_t active(std::string_view mod) {
    std::lock_guard lk(g_reg->mu);
    const auto it = g_reg->per_mod.find(std::string(mod));
    return it == g_reg->per_mod.end() ? 0 : it->second;
}

void fault(Provider& p, const char* what) {
    const uint32_t n = p.faults.fetch_add(1, std::memory_order_acq_rel) + 1;
    if (n == 1)
        logf(KILN_LOG_WARN, "ui.values: %s provider of %s %s (fault 1 of %u in a row)", kListNames[p.list],
             p.mod.c_str(), what, kFaultLimit);
    if (n < kFaultLimit) return;
    bool removed = false;
    bool tints_emptied = false;
    {
        std::lock_guard lk(g_reg->mu);
        for (const auto& sp : g_reg->all[p.list])
            if (sp.get() == &p) {
                const auto keep = sp;
                removed = drop_locked(keep);
                if (removed && p.list == kListTints && g_reg->all[kListTints].empty()) tints_emptied = true;
                break;
            }
    }
    if (tints_emptied) tints_check_unsubscribe();
    if (removed)
        logf(KILN_LOG_WARN,
             "ui.values: %s provider of %s removed after %u faults in a row (last: %s); the game's "
             "own value is drawn again",
             kListNames[p.list], p.mod.c_str(), kFaultLimit, what);
}

void succeeded(Provider& p) {
    p.faults.store(0, std::memory_order_release);
    p.refusal.store(KUI_REASON_NONE, std::memory_order_release);
}

void refused(Provider& p, uint32_t reason) {
    if (p.refusal.exchange(reason, std::memory_order_acq_rel) != reason)
        logf(KILN_LOG_DEBUG, "ui.values: %s provider of %s refused its edit (reason %u)", kListNames[p.list],
             p.mod.c_str(), reason);
}

void set_installer(uint32_t list, Installer fn) {
    if (list >= kLists) return;
    std::lock_guard lk(installs().mu);
    installs().fn[list] = fn;
}

bool ensure_installed(uint32_t list) {
    const char* row = row_of(list);
    if (list >= kLists || g_disabled[list].load(std::memory_order_acquire)) return false;
    if (!row || !env().row_available || !env().row_available(row)) return false;
    if (!env().layout_supported || !env().layout_supported()) {
        disable_kind(list, "private UI layout is not measured for this client image");
        return false;
    }
    Installs& in = installs();
    std::lock_guard lk(in.mu);
    if (in.state[list] != 0) return in.state[list] > 0;
    if (!in.fn[list]) return false;  // not built in this version
    const bool ok = in.fn[list](list);
    in.state[list] = ok ? 1 : -1;
    if (ok) {
        logf(KILN_LOG_INFO, "ui.values: %s hooks installed (%s)", kListNames[list], row);
    } else {
        logf(KILN_LOG_ERROR, "ui.values: %s hooks could not be installed; %s is off for this process", kListNames[list],
             row);
        if (env().row_off) env().row_off(row, "kiln.ui.values could not install its game hooks; kiln.log says why");
        changes_reset(KUI_RESET_CAPABILITY);
    }
    return ok;
}

void disable_kind(uint32_t list, const char* why) {
    if (list >= kLists) return;
    // HUD shares one capability row: a fault in any pair stops all three.
    const uint32_t first = list >= KUI_HEALTH && list <= KUI_MANA ? uint32_t(KUI_HEALTH) : list;
    const uint32_t last = first == KUI_HEALTH ? uint32_t(KUI_MANA) : first;
    if (g_disabled[first].exchange(true, std::memory_order_acq_rel)) return;
    for (uint32_t k = first; k <= last; ++k) g_disabled[k].store(true, std::memory_order_release);
    if (list == kListTints) tints_check_unsubscribe();
    logf(KILN_LOG_ERROR, "ui.values: %s disabled for this session: %s", row_of(first), why);
    if (env().row_off) env().row_off(row_of(first), why);
    changes_reset(KUI_RESET_CAPABILITY);
}

// ---- the value chain ----
bool apply_edit(uint32_t kind, const KilnUiBarEdit& e, const std::string& mod, KilnUiBarValue* acc) {
    if (kind >= kValueKinds) return false;
    const uint32_t f = e.flags;
    if (f & ~kMask[kind]) return false;
    if ((f & KUI_LABEL) && (f & KUI_GAME_LABEL)) return false;
    if ((f & KUI_FRACTION) && !(std::isfinite(e.fraction) && e.fraction >= 0.0f && e.fraction <= 1.0f)) return false;
    if (kind == KUI_DETAIL &&
        (((f & KUI_CURRENT) && e.current > 0x7FFFFFFFu) || ((f & KUI_MAXIMUM) && e.maximum > 0x7FFFFFFFu)))
        return false;
    if (kind >= KUI_HELD && (f & KUI_MAXIMUM) && e.maximum == 0) return false;
    if ((f & KUI_LABEL) && e.label_id != 0) {
        const KilnUiTextId input = acc->label_is_override ? acc->label_id : 0;
        if (e.label_id != input && !text::held_by(e.label_id, mod)) return false;
        std::string_view probe;
        if (!text::bytes(e.label_id, &probe)) return false;
    }
    if (f & KUI_FRACTION) acc->fraction = e.fraction;
    if (f & KUI_CURRENT) acc->current = e.current;
    if (f & KUI_MAXIMUM) acc->maximum = e.maximum;
    if (f & KUI_LABEL) {
        acc->label_is_override = 1;
        acc->label_id = e.label_id;
    } else if (f & KUI_GAME_LABEL) {
        acc->label_is_override = 0;
        acc->label_id = 0;
    }
    if (kind >= KUI_HELD) {  // held and HUD: the fraction is the pair's, read-only
        const double r = acc->maximum ? static_cast<double>(acc->current) / acc->maximum : 0.0;
        acc->fraction = static_cast<float>(std::min(1.0, std::max(0.0, r)));
    }
    return true;
}

KilnUiBarValue run_chain(uint32_t kind, const KilnUiItemView& view, const KilnUiBarValue& game, const ChainStamp& st) {
    KilnUiBarValue acc = game;
    if (kind >= kValueKinds || t_chain_depth > 0) return acc;
    const auto list = providers_fast(kind);
    if (list.empty()) return acc;
    struct Depth {
        Depth() { ++t_chain_depth; }
        ~Depth() { --t_chain_depth; }
    } depth;
    for (const auto& sp : *list) {
        Provider& p = *sp;
        if (!provider_live(p)) continue;
        if (p.item != 0 ? view.item != p.item : (kind <= KUI_HELD && view.item == 0)) continue;
        CallState cs;
        cs.magic = kCallMagic;
        cs.provider = &p;
        cs.input_label = acc.label_is_override ? acc.label_id : 0;
        KilnUiProviderContext ctx{};
        ctx.size = sizeof ctx;
        ctx.kind = kind;
        ctx.session = st.session;
        ctx.frame = st.frame;
        ctx.client_step = st.step;
        ctx.owner = p.owner;
        ctx.text = &kTextOps;
        ctx.reserved = &cs;
        KilnUiItemView v = view;  // the provider's own copies: a write through a cast-away const reaches nothing
        if ((v.flags & KUI_SERVER_ENTITY) && !provider_wants_server_entity(p)) withhold_server_entity(&v);  // kiln#249
        KilnUiBarValue in = acc;
        KilnUiBarEdit e{};
        e.size = sizeof e;
        KilnResult rc = KILN_ERR_INTERNAL;
        bool called;
        {
            CallScope scope(&cs);
            called = env().call_value(reinterpret_cast<KilnUiValueFn>(p.fn), &ctx, &v, &in, &e, p.user, &rc);
        }
        if (!owner_alive_cached(p)) continue;  // retirement also discards its pending edit
        if (!called) {
            fault(p, "faulted");
            continue;
        }
        if (rc == KILN_ERR_INTERNAL) {
            fault(p, "returned an internal error");
            continue;
        }
        if (rc != KILN_OK) {
            refused(p, reason_of(e.reason));
            continue;
        }
        if (cs.latched) {
            refused(p, cs.latched);
            continue;
        }
        if (e.flags == 0) {
            succeeded(p);
            continue;
        }
        KilnUiBarValue next = acc;
        if (!apply_edit(kind, e, p.mod, &next)) {
            fault(p, "made an invalid edit");
            continue;
        }
        acc = next;
        succeeded(p);
    }
    return acc;
}

// ---- call scope, tables ----
CallScope::CallScope(CallState* cs) : prev(t_call) { t_call = cs; }
CallScope::~CallScope() { t_call = prev; }

const KilnUiTextOps* text_ops() { return &kTextOps; }
const KilnUiValuesApi* table() { return &kTable; }

// kiln.internal.ui.values.host (ui_values_host.h): the managed host's view only (api.cpp api_service_managed_host)
namespace {
KilnResult KILN_CALL h_bind_gate_disposer(KilnUiGateDisposeFn fn, void* user) {
    return guarded("bind_gate_disposer", [&] { return gate_disposer_bind(fn, user); });
}
const KilnUiValuesHostApi kHostTable = {{sizeof(KilnUiValuesHostApi), KILN_UI_VALUES_HOST_VERSION}, &h_bind_gate_disposer};
}  // namespace
const KilnUiValuesHostApi* host_table() { return env().client_side && env().client_side() ? &kHostTable : nullptr; }

KilnResult KILN_CALL subscribe_slots_v2(KilnOwner owner, uint32_t record_size, KilnUiSlotsFnV2 fn, void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    clear_registration(out);
    if (!owner || !fn || record_size != sizeof(KilnUiVisibleSlotV2)) return KILN_ERR_INVALID_ARGUMENT;
    return guarded("subscribe_slots_v2", [&] {
        return register_in(owner, kListSlots, 0, reinterpret_cast<void*>(fn), user, out, record_size);
    });
}
const KilnUiSlotsApi* slots_table() {
    static const KilnUiSlotsApi t{{sizeof(KilnUiSlotsApi), KILN_UI_SLOTS_VERSION}, &subscribe_slots_v2};
    return &t;
}


void reset_for_tests() {  // host tests only: nothing dispatches while it runs
    delete g_reg;
    g_reg = new Registry;
    for (auto& c : g_count) c.store(0);
    for (auto& d : g_disabled) d.store(false);
    for (auto& v : g_revision) v.store(0);
    g_reg_seen.store(0);
    g_reset_epoch.fetch_add(1, std::memory_order_acq_rel);
    {
        std::lock_guard lk(installs().mu);
        for (auto& s : installs().state) s = 0;
    }
    text::reset_for_tests();
    bars_reset_for_tests();
    update_reset_for_tests();
    tints_reset_for_tests();
    chest_reset_for_tests();
    changes_reset_for_tests();
    slots_reset_for_tests();
    gemforge_reset_for_tests();
    sockets_reset_for_tests();
    sources_reset_for_tests();
    lines_reset_for_tests();
    tooltip_reset_for_tests();
    gate_disposer_reset_for_tests();
}

}  // namespace kiln::uivalues
