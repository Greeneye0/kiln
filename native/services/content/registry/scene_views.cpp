// SPDX-License-Identifier: MIT
// kiln.content registry stage: limits.sceneViews, settled before the game's own code runs (scene_views.h).
#include "scene_views.h"

#include <algorithm>
#include <mutex>

namespace kc::registry::scene_views {
namespace {
std::mutex g_mu;
Numbers g_now;
uint32_t count_of(int64_t v) { return static_cast<uint32_t>(std::clamp<int64_t>(v, 0, INT32_MAX)); }
}  // namespace

Numbers settle(const Compose& compose) {
    {
        std::lock_guard lk(g_mu);
        if (g_now.settled) return g_now;
    }
    int64_t value = 0;
    std::vector<std::string> mods;
    if (!compose || !compose(&value, &mods)) value = 0, mods.clear();
    std::lock_guard lk(g_mu);
    if (g_now.settled) return g_now;
    g_now.settled = true;
    g_now.start = g_now.now = count_of(value);
    for (const std::string& m : mods) g_now.mods += (g_now.mods.empty() ? "" : ", ") + m;
    return g_now;
}

Numbers read() {
    std::lock_guard lk(g_mu);
    return g_now;
}

bool taken(int64_t value, std::string* why) {
    std::lock_guard lk(g_mu);
    g_now.now = count_of(value);
    if (g_now.settled && g_now.now == g_now.start) return true;
    if (!g_now.settled)
        *why = "room for a second view is made before the game's own code runs, and nothing asked for it then in this start";
    else
        *why = "room for a second view is made before the game's own code runs, and this start took " + std::to_string(g_now.start) +
               " from the mods' content files. Put limits.sceneViews in a content file (code in OnRegistry runs too late) and start the game again";
    return false;
}

void reset() {
    std::lock_guard lk(g_mu);
    g_now = {};
}

}  // namespace kc::registry::scene_views
