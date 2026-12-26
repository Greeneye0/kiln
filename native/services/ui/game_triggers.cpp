// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own reading of the trigger effect that the game client requests, at the tap ui.adaptiveTriggers.picked: reads only, and nothing of it reaches another player)
// game_trigger_listen, _unlisten and _read of kiln.ui.input (kiln#401): the adaptive trigger effect that the game requests.
//
// In each step of the client world the game selects one of 16 effects for the local player and passes it to a function that
// does nothing on PC. A tap (a read-only hook) just before that call reads the effect (feature ui.pad_triggers.game). Kiln
// does not play the effect itself, because the game gives no strength or speed for it. A mod selects those (trigger_play).
//
// The tap is installed only while there is a listener. The game's main thread runs the tap and
// game_triggers_after_frame, which removes the tap after the last listener left.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <iterator>
#include <mutex>
#include <utility>
#include <vector>

#include "game_functions/ui.g.h"
#include "game_triggers.h"
#include "services/kiln_client.h"
#include "ui.h"

namespace kui {
namespace {

namespace gf = kiln::gate::functions;
using Tap = gf::ui::adaptiveTriggers::tap_picked;

struct Listener {
    KilnHandle handle;
    KilnOwner owner;
};
std::mutex g_mu;  // guards g_listeners, g_requests and tap()
std::vector<Listener> g_listeners;
trigger::GameRequests g_requests;
int64_t g_setting_offset = 0;  // of adaptiveTriggerStrength in the player's settings; set before the tap is installed
std::atomic<bool> g_tap_installed{false};

// The installed tap, or an empty subscription. Call under g_mu. It is never destroyed, because its destructor would call
// kiln-core while the process exits.
gf::Subscription& tap() {
    static auto* t = new gf::Subscription;
    return *t;
}

const KilnGateFunctionsApi* triggers_gf_api() noexcept {
    if (const auto* f = gf::bound()) return f;
    return g_api && g_api->service ? gf::bind_from(g_api) : nullptr;
}

KilnStr str(const char* s) { return {s, std::strlen(s)}; }

void on_picked(const Tap::Event& e) {
    std::lock_guard lk(g_mu);
    if (g_listeners.empty() || !e.settings) return;
    // The first step of a new world can precede its first UI frame.
    const auto now = GetTickCount64();
    KilnClientState client{};
    if (client_state(&client)) g_requests.world(client.generation, now);
    const uint8_t setting = *(static_cast<const uint8_t*>(e.settings) + g_setting_offset);
    g_requests.request(static_cast<uint8_t>(e.effect), setting, now);
}

// Call under g_mu. False: this game build does not have the place for the tap, or the installation failed.
bool install_tap() {
    if (tap().ok()) return true;
    const auto* f = triggers_gf_api();
    if (!f || !g_api->feature(str("ui.pad_triggers.game")) || !Tap::is_resolved(f) ||
        g_api->constant(str("triggers/settings.strength"), &g_setting_offset) != KILN_OK)
        return false;
    tap() = Tap::observe<&on_picked>(f, g_owner, 0, 0, "kiln.ui/adaptive triggers");
    if (!tap().ok()) {
        logf(KILN_LOG_WARN, "ui: triggers: reading the game's trigger effects failed (%d)", static_cast<int>(tap().status()));
        return false;
    }
    g_tap_installed.store(true, std::memory_order_release);
    return true;
}

}  // namespace

KilnResult game_trigger_listen(KilnOwner owner, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    std::lock_guard lk(g_mu);
    if (owner_gone(owner)) return KILN_ERR_REVOKED;
    if (!install_tap()) return KILN_ERR_UNAVAILABLE;
    *out = next_handle();
    g_listeners.push_back({*out, owner});
    return KILN_OK;
}

KilnResult game_trigger_unlisten(KilnHandle h) {
    std::lock_guard lk(g_mu);
    return std::erase_if(g_listeners, [&](const Listener& l) { return l.handle == h; }) ? KILN_OK : KILN_ERR_NOT_FOUND;
}

KilnResult game_trigger_read(uint64_t after, KilnUiGameTrigger* out, uint32_t item_size, uint32_t cap, uint32_t* written) {
    if (!written) return KILN_ERR_INVALID_ARGUMENT;
    *written = 0;
    if ((!out && cap) || item_size < sizeof(KilnUiGameTrigger)) return KILN_ERR_INVALID_ARGUMENT;
    trigger::GameRequests::Change changes[trigger::GameRequests::kKept];
    size_t n = 0;
    {
        std::lock_guard lk(g_mu);
        n = g_requests.read(after, changes, std::min<size_t>(cap, std::size(changes)));
    }
    for (size_t i = 0; i < n; ++i) {
        const auto& c = changes[i];
        const uint32_t flags = c.gap ? KILN_UI_GAME_TRIGGER_GAP : 0u;
        const KilnUiGameTrigger t{sizeof(KilnUiGameTrigger), c.effect, c.seq, c.time_ms, c.setting, flags};
        // The caller's record can be larger than ours, so the step is item_size.
        std::memcpy(reinterpret_cast<uint8_t*>(out) + i * item_size, &t, sizeof t);
    }
    *written = static_cast<uint32_t>(n);
    return KILN_OK;
}

void game_triggers_owner_retired(KilnOwner owner) {
    std::lock_guard lk(g_mu);
    std::erase_if(g_listeners, [&](const Listener& l) { return l.owner == owner; });
}

void game_triggers_after_frame() {
    if (!g_tap_installed.load(std::memory_order_acquire)) return;
    KilnClientState client{};
    // If this fails, client_steps does not change from frame to frame, and only the requests show that the game runs.
    const bool has_client = client_state(&client);
    gf::Subscription removed;  // declared before the lock: its destructor calls kiln-core, which must not happen under g_mu
    {
        std::lock_guard lk(g_mu);
        if (g_listeners.empty()) {
            removed = std::exchange(tap(), gf::Subscription{});
            g_requests.stop(GetTickCount64());
            g_tap_installed.store(false, std::memory_order_release);
        } else {
            const auto now = GetTickCount64();
            if (has_client) g_requests.world(client.generation, now);
            g_requests.frame(client.client_steps, now);
        }
    }
}

}  // namespace kui
