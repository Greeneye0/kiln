// SPDX-License-Identifier: MIT
// One private, process-lifetime Kiln.Ui provider. Only the owner of a frame subscription may read its
// layout during the call. Public calls never register a function pointer or expose the provider.
#pragma once
#include <atomic>
#include "services/kiln_ui.h"
#include "services/kiln_ui_hudpanels.h"

namespace kui {
bool owner_gone(KilnOwner owner);
bool overlay_draws();
const KilnUiFrame* hud_frame_for(KilnOwner owner);

namespace panels {
struct Provider {
    KilnServiceHeader header;
    decltype(KilnUiHudPanelsApi::register_panel) add;
    decltype(KilnUiHudPanelsApi::set_visible) visible;
    KilnResult(KILN_CALL* read)(KilnOwner, KilnHandle, const KilnUiFrame*, KilnHudPanelLayout*);
    decltype(KilnUiHudPanelsApi::release) release;
    void(KILN_CALL* retire)(KilnOwner);
};
struct Host {
    KilnServiceHeader header;
    KilnResult(KILN_CALL* attach)(const Provider*);
};
static_assert(sizeof(Provider) == 48 && sizeof(Host) == 16);  // kiln-game-value: Kiln's private managed HUD provider table, ABI independent of the game build.

inline Provider bound{};
inline std::atomic<bool> ready{false};
inline KilnResult KILN_CALL attach(const Provider* p) {
    if (!p || p->header.size < sizeof(Provider) || p->header.version != 1 || !p->add ||
        !p->visible || !p->read || !p->release || !p->retire) return KILN_ERR_INVALID_ARGUMENT;
    static std::atomic_flag claimed{};
    if (claimed.test_and_set()) return KILN_ERR_UNAVAILABLE;
    bound = *p;
    ready.store(true, std::memory_order_release);
    return KILN_OK;
}

inline KilnResult check(KilnOwner owner, bool needs_overlay = true) {
    if (!owner) return KILN_ERR_INVALID_ARGUMENT;
    if (!ready.load(std::memory_order_acquire)) return KILN_ERR_UNAVAILABLE;
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    return needs_overlay && !overlay_draws() ? KILN_ERR_UNAVAILABLE : KILN_OK;
}

inline KilnResult KILN_CALL add(KilnOwner owner, KilnStr id, const KilnHudPanelOptions* options, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!options || options->size < sizeof *options || !id.ptr || !id.len) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = check(owner)) return rc;
    return bound.add(owner, id, options, out);
}

inline KilnResult KILN_CALL visible(KilnOwner owner, KilnHandle h, uint32_t shown) {
    if (!h || shown > 1) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = check(owner)) return rc;
    return bound.visible(owner, h, shown);
}

inline KilnResult KILN_CALL read(KilnOwner owner, KilnHandle h, KilnHudPanelLayout* out) {
    if (!out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    *out = {};
    out->size = sizeof *out;
    if (!h) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = check(owner)) return rc;
    const auto* frame = hud_frame_for(owner);
    return frame ? bound.read(owner, h, frame, out) : KILN_ERR_WRONG_THREAD;
}

inline KilnResult KILN_CALL release(KilnOwner owner, KilnHandle h) {
    if (!h) return KILN_ERR_INVALID_ARGUMENT;
    if (auto rc = check(owner, false)) return rc;  // handles outlive a permanent overlay failure
    return bound.release(owner, h);
}

inline void owner_retired(KilnOwner owner) {
    if (ready.load(std::memory_order_acquire)) bound.retire(owner);
}

inline constexpr Host host{{sizeof(Host), 1}, &attach};
inline constexpr KilnUiHudPanelsApi api{{sizeof(KilnUiHudPanelsApi), KILN_UI_HUDPANELS_VERSION}, &add, &visible, &read, &release};
}  // namespace panels
}  // namespace kui
