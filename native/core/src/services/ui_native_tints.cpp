// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's own UI memory kiln.ui.values and its siblings read and draw into on this client:
// the client-owned kind localUi, schema/registry/localUi.json (mods' providers recorded with their owner, nothing of
// it reaches another player); DESIGN 8.1 G15)
// The game's SlotAppearance copies the slot descriptor's {ABGR, strength} pair at +ui/slot.tint to generated options
// +0x30. Change only a private descriptor copy before calling on: no borrowed memory, persistent game writes or overlay.
// The copy holds every byte SlotAppearance reads (through its furthest field, a u32 at +ui/slot.appearanceEnd). Both
// are sigdb captures in SlotAppearance itself (@ui/SlotAppearance.fields), per build: 0x48 / 0x8c on client 26430625,
// 0x50 / 0x94 on 27054636 (its descriptor has a field more). docs/re/game-ui.md "Native slot backgrounds".
#include <array>
#include <cstring>
#include <mutex>
#include "game_functions/ui.g.h"
#include "ui_values_internal.h"

namespace kiln::uivalues {
namespace {
using TintOptionsFn = void (*)(void*, void*, void*, void*);
TintOptionsFn g_tint_next = nullptr;
ViewLayout g_tint_layout{};
constexpr size_t kTintCopyMax = 0x100;  // Kiln's copy of the descriptor: the build's extent must fit
struct TintLayout {
    size_t colour = 0;  // the {ABGR u32, strength f32} pair
    size_t bytes = 0;   // what SlotAppearance reads of the descriptor: its furthest u32 + 4
} g_tint;
thread_local bool t_tint = false;
constexpr uint32_t kTintCopySlots = 8;  // power of two: ring of private copies safe across nested SlotAppearance calls
alignas(16) thread_local std::array<uint8_t, kTintCopyMax> t_tint_copies[kTintCopySlots]{};
thread_local uint32_t t_tint_ring = 0;

struct TintsGfSubs {
    gf::Subscription slot_appearance;
    bool gf_ready = false;
};
TintsGfSubs& tints_gf_subs() {
    static auto* s = new TintsGfSubs();
    return *s;
}
std::mutex& tints_sub_mu() {
    static auto* m = new std::mutex();  // never destroyed: callbacks/uninstalls may run near process exit
    return *m;
}

uint32_t tint_swap(uint32_t n) {
    return (n >> 24) | ((n >> 8) & 0xff00) | ((n << 8) & 0xff0000) | (n << 24);
}

bool build_tinted_copy(uintptr_t descriptor, std::array<uint8_t, kTintCopyMax>& copy) {
    const TintLayout l = g_tint;
    if (t_tint || !any(kListTints) || !env().call_tint || !l.bytes || !descriptor) {
        return false;
    }
    struct Recursion { Recursion() { t_tint = true; } ~Recursion() { t_tint = false; } } recursion;
    try {
        // Lock-free thread-local snapshot BEFORE the 2 SEH env().read copies: 0 live tint providers bails with zero reads.
        const auto snapshot = providers_fast(kListTints);
        if (snapshot.empty()) return false;
        bool any_live = false;
        bool has_wildcard = false;
        for (const auto& p : *snapshot) {
            if (!provider_live(*p)) continue;
            any_live = true;
            if (p->item == 0) has_wildcard = true;
        }
        if (!any_live) return false;

        uint8_t raw[kViewBytes]{};
        uintptr_t view = 0;
        if (!env().read(copy.data(), descriptor, l.bytes)) {
            return false;
        }
        std::memcpy(&view, copy.data(), sizeof view);
        if (!view || !env().read(raw, view, sizeof raw)) {
            return false;
        }
        uint32_t item = 0;
        std::memcpy(&item, raw + g_tint_layout.item, sizeof item);
        size_t first_match = 0;
        if (!has_wildcard) {
            bool any_match = false;
            for (size_t i = 0; i < snapshot->size(); ++i) {
                const auto& p = (*snapshot)[i];
                if (provider_live(*p) && p->item == item) {
                    any_match = true;
                    first_match = i;
                    break;
                }
            }
            if (!any_match) return false;
        }

        KilnUiItemView v{};
        complete_slot_view(&v);
        fill_view(raw, g_tint_layout, 0, &v);
        uint32_t game = 0;
        std::memcpy(&game, copy.data() + l.colour, 4);
        const uint32_t orig_rgba = tint_swap(game);
        uint32_t rgba = orig_rgba;
        for (size_t i = first_match; i < snapshot->size(); ++i) {
            const auto& p = (*snapshot)[i];
            if (!provider_live(*p) || (p->item && p->item != v.item)) continue;
            uint32_t edit = rgba;
            KilnResult rc = KILN_ERR_INTERNAL;
            if (!env().call_tint(reinterpret_cast<KilnUiTintFn>(p->fn), &v, &edit, p->user, &rc) || rc == KILN_ERR_INTERNAL) {
                fault(*p, "slot tint");
                continue;
            }
            if (rc != KILN_OK) continue;
            rgba = edit;
            succeeded(*p);
        }
        if (rgba == orig_rgba) return false;
        game = tint_swap(rgba);
        std::memcpy(copy.data() + l.colour, &game, 4);
    } catch (...) {
        return false;
    }
    return true;
}

void hk_tint_options(void* out, void* descriptor, void* state, void* context) {
    if (t_tint || !any(kListTints)) {
        g_tint_next(out, descriptor, state, context);
        return;
    }
    alignas(16) std::array<uint8_t, kTintCopyMax> copy{};
    void* use = build_tinted_copy(reinterpret_cast<uintptr_t>(descriptor), copy) ? copy.data() : descriptor;
    g_tint_next(out, use, state, context);
}

void on_slot_appearance_before(gf::ui::slotAppearance::BeforeEvent& ev) {
    if (t_tint || !any(kListTints)) return;
    auto& copy = t_tint_copies[t_tint_ring & (kTintCopySlots - 1)];
    if (build_tinted_copy(reinterpret_cast<uintptr_t>(ev.descriptor), copy)) {
        ++t_tint_ring;
        ev.descriptor = copy.data();
    }
}

gf::Subscription subscribe_slot_appearance(const KilnGateFunctionsApi* api) {
    return gf::ui::slotAppearance::before<&on_slot_appearance_before>(
        api, 0, 0, KILN_GF_SUB_NO_CALLER, "ui.native/SlotAppearance");
}

// The descriptor starts with the view pointer; the colour pair (8 bytes) lies after it and inside what SlotAppearance
// reads, and all of that fits Kiln's copy. Anything else is refused before the hook goes in.
bool load_tint_layout(TintLayout* out) {
    int64_t colour = 0, last = 0;
    if (!sig_constant("ui/slot.tint", &colour) || !sig_constant("ui/slot.appearanceEnd", &last)) return false;
    const int64_t bytes = last + 4;
    if (colour < static_cast<int64_t>(sizeof(uintptr_t)) || last < 0 || colour + 8 > bytes ||
        bytes > static_cast<int64_t>(kTintCopyMax))
        return false;
    out->colour = static_cast<size_t>(colour);
    out->bytes = static_cast<size_t>(bytes);
    return true;
}

bool install_tints(uint32_t) {
    uintptr_t site = 0;
    TintLayout l;
    if (!load_view_layout(&g_tint_layout) || !load_tint_layout(&l) || !sig_symbol("ui/SlotAppearance", &site)) {
        logf(KILN_LOG_ERROR, "ui.slots.tint: the slot descriptor's colour or extent did not resolve on this build");
        return false;
    }
    g_tint = l;
    load_charge_layout();
    if (const KilnGateFunctionsApi* api = gf_api()) {
        auto sub = subscribe_slot_appearance(api);
        if (!sub) return false;
        std::lock_guard lk(tints_sub_mu());
        tints_gf_subs().slot_appearance = std::move(sub);
        tints_gf_subs().gf_ready = true;
        return true;
    }
    return env().hook_raw &&
           env().hook_raw(site, "ui.native/SlotAppearance", 0, reinterpret_cast<void*>(&hk_tint_options),
                          reinterpret_cast<void**>(&g_tint_next)) == KILN_OK &&
           g_tint_next;
}
struct TintInstaller { TintInstaller() { set_installer(kListTints, &install_tints); } } g_tint_installer;

KilnResult KILN_CALL tint_subscribe(KilnOwner owner, uint32_t item, KilnUiTintFn fn, void* user, KilnUiRegistration* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    out->ok = out->reason = out->reserved = 0; out->handle = 0;
    if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
    try {
        const KilnResult rc = register_list(owner, kListTints, item, reinterpret_cast<void*>(fn), user, out);
        if (rc == KILN_OK && out->ok) {
            bool resub_failed = false;
            {
                std::lock_guard lk(tints_sub_mu());
                auto& subs = tints_gf_subs();
                // Re-check any(kListTints) under tints_sub_mu(): a concurrent owner_retired() / remove() /
                // prune_if_moved() may have already drained kListTints and run tints_check_unsubscribe()
                // between add() and this lock; never re-subscribe ui.slotAppearance with zero providers.
                if (subs.gf_ready && !subs.slot_appearance.ok() && any(kListTints)) {
                    const KilnGateFunctionsApi* api = gf_api();
                    auto sub = api ? subscribe_slot_appearance(api) : gf::Subscription{};
                    if (!sub) resub_failed = true;
                    else subs.slot_appearance = std::move(sub);
                }
            }
            if (resub_failed) {
                const KilnHandle h = out->handle;
                out->ok = 0;
                out->handle = 0;
                remove(h);
                return KILN_ERR_UNAVAILABLE;
            }
        } else {
            // A first-time install_tints() inside register_list() may have subscribed ui.slotAppearance before add()
            // failed (revoked owner or registration budget); drop the hook if no tint providers exist.
            tints_check_unsubscribe();
        }
        return rc;
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}
KilnResult KILN_CALL tint_unsubscribe(KilnHandle h) {
    try {
        // remove(h) calls tints_check_unsubscribe() outside g_reg->mu whenever kListTints empties.
        return remove(h);
    } catch (...) {
        return KILN_ERR_INTERNAL;
    }
}
const KilnUiTintsApi g_tints_api = {{sizeof(KilnUiTintsApi), KILN_UI_TINTS_VERSION}, &tint_subscribe, &tint_unsubscribe};
} // namespace
const KilnUiTintsApi* tints_table() { return &g_tints_api; }

void tints_check_unsubscribe() {
    // The old link goes inside the lock: a tint_subscribe that sees it gone must not add its new link while this
    // one still runs (both would tint one SlotAppearance call, so every rule ran twice). gf's unsubscribe never
    // blocks (EBR), and tints_sub_mu -> gf's own lock is already tint_subscribe's order.
    std::lock_guard lk(tints_sub_mu());
    auto& subs = tints_gf_subs();
    if (subs.gf_ready && !any(kListTints)) subs.slot_appearance.reset();
}

void tints_reset_for_tests() {
    {
        std::lock_guard lk(tints_sub_mu());
        auto& subs = tints_gf_subs();
        subs.slot_appearance.reset();  // inside the lock, as tint_unsubscribe
        subs.gf_ready = false;
    }
    g_tint = {};
    g_tint_next = nullptr;
    t_tint = false;
    t_tint_ring = 0;
}
} // namespace kiln::uivalues
