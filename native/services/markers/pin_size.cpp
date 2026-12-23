// SPDX-License-Identifier: MIT
// gate: binder localMarkers (the client world's markers and the game's map kiln.markers reads on this client: here the
// icon size in the draw's own item, for one draw; nothing the game keeps)
// The size of the player's own map pins (pin_size.h). The hook is a before and an after on the game's pin draw
// (markers.mapIconDraw), the innermost, so what other hooks set comes first and is scaled; the after also runs when the
// draw threw. With no scale in force the before reads one atomic and nothing else.
#include "pin_size.h"

#include <cmath>
#include <cstddef>
#include <cstring>
#include <limits>

#include "game_functions/markers.g.h"
#include "services/kiln_hooks.h"

#include "glue.h"

namespace kmk {

namespace {

namespace gf = kiln::gate::functions;

constexpr char kPinSize[] = "markers.map_pin_size";
// kiln-game-value: not a game value: Kiln's link order (the innermost before and after, next to the game's code)
constexpr int32_t kPinPriority = -1000;
// kiln-game-value: not a game value: Kiln's own bound on a sane offset inside the game's draw item
constexpr int64_t kItemOffsetMax = 0x400;

PinSizeLayout g_layout;              // written once by pin_size_setup, before g_on
std::atomic<bool> g_on{false};       // markers.map_pin_size is available
int g_hook = 0;                      // the client world's thread: 0 not asked, 1 in, -1 refused
thread_local PinSizeStack t_pin;     // active draws on this thread (LIFO for reentrant calls)

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
bool constant(const char* name, int64_t* out) { return g.api->constant && g.api->constant(str(name), out) == KILN_OK; }

void off(uint32_t reason, const char* why) {
    g_on = false;
    logf(KILN_LOG_WARN, "markers: %s", why);
    report(kPinSize, KILN_CAP_UNAVAILABLE, reason, why);
}

void on_draw_before(gf::markers::mapIconDraw::BeforeEvent& ev) {
    if (!g_on.load(std::memory_order_relaxed)) return;
    t_pin.push(g_layout, static_cast<const uint8_t*>(ev.entry), static_cast<uint8_t*>(ev.item), pin_scales().current());
}

void on_draw_after(gf::markers::mapIconDraw::AfterEvent&) { t_pin.pop(g_layout); }

void on_draw_disabled(KilnHandle) {
    if (g_on.exchange(false, std::memory_order_acq_rel)) {
        logf(KILN_LOG_WARN,
             "markers: the map pin draw hook faulted and was switched off: the player's own pins keep the game's size");
        report(kPinSize, KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED,
               "the map pin draw hook faulted and was switched off: the player's own pins keep the game's size");
    }
}

void KILN_CALL pin_owner_retiring(KilnOwner owner, void*) { pin_scales().drop(owner); }

}  // namespace

PinScales& pin_scales() {
    static PinScales* s = new PinScales;  // never destroyed: the hook may run while the process ends
    return *s;
}

KilnResult PinScales::set(KilnOwner owner, double scale) {
    std::lock_guard lk(mu_);
    if (retired_.count(owner)) return KILN_ERR_REVOKED;
    for (auto it = owned_.begin(); it != owned_.end(); ++it)
        if (it->first == owner) {
            owned_.erase(it);
            break;
        }
    if (scale != 0) owned_.emplace_back(owner, scale);
    publish_locked();
    return KILN_OK;
}

void PinScales::drop(KilnOwner owner) {
    std::lock_guard lk(mu_);
    retired_.insert(owner);
    for (auto it = owned_.begin(); it != owned_.end(); ++it)
        if (it->first == owner) {
            owned_.erase(it);
            break;
        }
    publish_locked();
}

void PinScales::publish_locked() {
    current_.store(owned_.empty() ? 1.0 : owned_.back().second, std::memory_order_relaxed);
    any_.store(!owned_.empty(), std::memory_order_relaxed);
}

bool pin_size_begin(const PinSizeLayout& layout, const uint8_t* entry, uint8_t* item, double scale, PinSizeSaved* saved) {
    *saved = {};
    if (scale == 1.0 || !entry || !item || entry[layout.own_pin] != 1) return false;
    float was = 0;
    std::memcpy(&was, item + layout.item_size, sizeof was);
    if (!std::isfinite(was) || !(was > 0.0f)) return false;
    const double prod = static_cast<double>(was) * scale;
    if (!std::isfinite(prod) || !(prod > 0.0) || prod > static_cast<double>(std::numeric_limits<float>::max()))
        return false;
    const float now = static_cast<float>(prod);
    if (!(now > 0.0f)) return false;
    std::memcpy(item + layout.item_size, &now, sizeof now);
    *saved = {item, was};
    return true;
}

void pin_size_end(const PinSizeLayout& layout, PinSizeSaved* saved) {
    if (!saved->item) return;
    std::memcpy(saved->item + layout.item_size, &saved->value, sizeof saved->value);
    saved->item = nullptr;
}

bool PinSizeStack::push(const PinSizeLayout& layout, const uint8_t* entry, uint8_t* item, double scale) {
    if (depth == 0 && overflow == 0 && scale == 1.0) return false;
    if (depth >= kMaxDepth) {
        ++overflow;
        return false;
    }
    PinSizeSaved saved{};
    const bool changed = pin_size_begin(layout, entry, item, scale, &saved);
    if (depth == 0 && !changed) return false;
    frames[depth++] = saved;
    return changed;
}

void PinSizeStack::pop(const PinSizeLayout& layout) {
    if (overflow > 0) {
        --overflow;
        return;
    }
    if (depth == 0) return;
    PinSizeSaved& top = frames[--depth];
    pin_size_end(layout, &top);
}

void pin_size_setup() {
    int64_t size = 0, own = 0, entry = 0;
    if (!g.client_post)
        return off(KILN_CAP_REASON_SERVICE_MISSING, "the client world's step could not be subscribed: the player's own map "
                                                    "pins keep the game's size (markers.map_pin_size)");
    if (!g.api->feature || !g.api->feature(str("qualified/markers.map_pin_size")) ||
        !gf::markers::mapIconDraw::is_resolved() || !constant("markers/item.size", &size) ||
        !constant("markers/entry.own_pin", &own) || !constant("markers/entry.size", &entry))
        return off(KILN_CAP_REASON_SYMBOL_MISSING,
                   "the size of the player's own map pins cannot be changed on this game build (markers.map_pin_size)");
    if (size <= 0 || size >= kItemOffsetMax || size % 4 || own <= 0 || own >= entry)
        return off(KILN_CAP_REASON_FAULTED, "the map's draw item or entry differs from the measured one: the player's own "
                                            "pins keep the game's size (markers.map_pin_size)");
    const auto* hooks = static_cast<const KilnHooksApi*>(g.api->service(str(KILN_HOOKS_SERVICE), KILN_HOOKS_VERSION));
    KilnHandle h = 0;
    if (!hooks || hooks->header.size < offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof hooks->subscribe_owner_retiring ||
        !hooks->subscribe_owner_retiring || hooks->subscribe_owner_retiring(g.owner, &pin_owner_retiring, nullptr, &h) != KILN_OK || !h)
        return off(KILN_CAP_REASON_SERVICE_MISSING, "kiln.hooks could not subscribe owner retirement: a mod's pin size is "
                                                    "refused instead of outliving the mod");
    g_layout = {static_cast<uint32_t>(size), static_cast<uint32_t>(own)};
    g_on = true;
    report(kPinSize, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
}

void pin_size_client_post() {
    if (g_hook != 0 || !g_on.load(std::memory_order_acquire) || !pin_scales().any()) return;
    // the after first, so no draw can run the before without it
    auto after = gf::markers::mapIconDraw::after(g.owner, &on_draw_after, kPinPriority, KILN_GF_SUB_NO_CALLER,
                                                 "markers/MapIconDraw", &on_draw_disabled);
    gf::Subscription before;
    if (after.ok())
        before = gf::markers::mapIconDraw::before(g.owner, &on_draw_before, kPinPriority, KILN_GF_SUB_NO_CALLER,
                                                  "markers/MapIconDraw", &on_draw_disabled);
    if (!after.ok() || !before.ok()) {
        g_hook = -1;
        return off(KILN_CAP_REASON_FAULTED,
                   "the game's map pin draw could not be hooked: the player's own pins keep the game's size");
    }
    (void)after.detach();
    (void)before.detach();
    g_hook = 1;
    logf(KILN_LOG_INFO, "markers: the player's own map pins are drawn in a mod's size (markers.map_pin_size)");
}

KilnResult pin_scale_set(KilnOwner owner, double scale) {
    if (!owner || !std::isfinite(scale) || scale < 0) return KILN_ERR_INVALID_ARGUMENT;
    if (scale > 0) {
        if (scale > static_cast<double>(std::numeric_limits<float>::max())) return KILN_ERR_INVALID_ARGUMENT;
        const float f = static_cast<float>(scale);
        if (!(f > 0.0f)) return KILN_ERR_INVALID_ARGUMENT;
    }
    if (g.side != KILN_SIDE_CLIENT || (scale > 0 && !g_on.load(std::memory_order_acquire))) return KILN_ERR_UNAVAILABLE;
    return pin_scales().set(owner, scale);
}

KilnResult pin_scale_get(double* scale) {
    if (!scale) return KILN_ERR_INVALID_ARGUMENT;
    const bool on = g.side == KILN_SIDE_CLIENT && g_on.load(std::memory_order_acquire);
    *scale = on ? pin_scales().current() : 1.0;
    return on ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

}  // namespace kmk
