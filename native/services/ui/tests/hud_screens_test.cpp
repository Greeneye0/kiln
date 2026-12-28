// SPDX-License-Identifier: MIT
// hud_screens.h: which HUD screens show the game's chest-style transfer screen (and so have a target entity), by the
// names of keen::HudScreenType from the build's reflection (kiln.types), not numbers compiled into Kiln.
#include <cstdio>
#include <map>
#include <string>
#include <string_view>

#include "../hud_screens.h"

static int g_checks = 0, g_fail = 0;
#define CHECK(c)                                                         \
    do {                                                                 \
        ++g_checks;                                                      \
        if (!(c)) {                                                      \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #c);     \
            ++g_fail;                                                    \
        }                                                                \
    } while (0)

int main() {
    using namespace hud_screens;
    // clients 26430625..27093864 (sigdb/types/client/*.json): StorageChest 22, CommerceProductChest 41, FactoryCrafting 28;
    // ShroudForge (the Gem Forge's screen) 45
    std::map<std::string, int64_t> build{{"StorageChest", 22}, {"CommerceProductChest", 41}, {"FactoryCrafting", 28}, {"ShroudForge", 45},
                                         {"Inventory", 7}};
    std::string asked_type;
    auto value = [&](std::string_view type, std::string_view name) -> int64_t {
        asked_type = std::string(type);
        auto it = build.find(std::string(name));
        return it == build.end() ? -1 : it->second;
    };
    TargetScreens t = target_screens(value);
    CHECK(asked_type == "keen::HudScreenType");
    CHECK(missing(t) == 0);
    CHECK(is_target(t, 22) && is_target(t, 41) && is_target(t, 28));  // the numbers 0.2.0-dev.32.13 compiled in
    CHECK(is_target(t, 45));  // since 1.0: the Gem Forge's screen names its forge
    CHECK(!is_target(t, 7) && !is_target(t, 0) && !is_target(t, 255));
    // a build that renumbered: the names decide
    build["FactoryCrafting"] = 30;
    t = target_screens(value);
    CHECK(is_target(t, 30) && !is_target(t, 28));
    // a build without one of the names (or without kiln.types: every value -1): that screen has no target, the others do
    build.erase("CommerceProductChest");
    t = target_screens(value);
    CHECK(missing(t) == 1 && !is_target(t, 41) && is_target(t, 22));
    CHECK(std::string(first_missing(t)) == "CommerceProductChest");
    // a value the HUD's byte cannot hold is no screen
    build["StorageChest"] = 300;
    t = target_screens(value);
    CHECK(missing(t) == 2 && !is_target(t, 300 & 0xff));
    const TargetScreens none{};
    CHECK(missing(none) == 4 && !is_target(none, 0) && !is_target(none, 22));
    std::printf("hud_screens_test: %d checks, %d failures\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
