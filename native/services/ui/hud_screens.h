// SPDX-License-Identifier: MIT
// kiln.ui: which HUD screens the game shows with its chest-style transfer screen, the one that finds the other inventory
// by play.target (PlayStateUi's switch sends StorageChest, CommerceProductChest and FactoryCrafting there; docs/re/game-ui.md
// section 5), and since 1.0 the Gem Forge's (ShroudForge: its menu reads the forge from play.target,
// docs/re/gems-forge.md). Since 0.2.0-dev.32.16 their numbers are keen::HudScreenType's names read from the build's reflection
// (kiln.types, game.cpp's game_ready), not numbers compiled into Kiln (0.2.0-dev.32.13: 22, 41, 28). A name the build
// lacks (or no kiln.types) is no screen: Kiln.Ui reports that screen without its target entity. Plain logic, host-tested
// by tests/hud_screens_test.cpp.
#pragma once
#include <cstdint>
#include <string_view>

namespace hud_screens {

inline constexpr std::string_view kType = "keen::HudScreenType";
inline constexpr std::string_view kTargetScreens[] = {"StorageChest", "CommerceProductChest", "FactoryCrafting", "ShroudForge"};
inline constexpr int kCount = sizeof kTargetScreens / sizeof *kTargetScreens;

struct TargetScreens {
    int64_t value[kCount] = {-1, -1, -1, -1};  // -1: not on this build (or not read yet)
};

// `value(type, name)`: the enum value, -1 when missing (kiln::game_enum::value). A value the HUD's screen byte cannot
// hold counts as missing.
template <class Value>
TargetScreens target_screens(Value value) {
    TargetScreens t;
    for (int i = 0; i < kCount; ++i) {
        const int64_t v = value(kType, kTargetScreens[i]);
        t.value[i] = v >= 0 && v <= 0xff ? v : -1;
    }
    return t;
}

inline bool is_target(const TargetScreens& t, uint8_t hud) {
    for (const int64_t v : t.value)
        if (v >= 0 && v == hud) return true;
    return false;
}

inline int missing(const TargetScreens& t) {
    int n = 0;
    for (const int64_t v : t.value) n += v < 0;
    return n;
}

// The first name the build lacks, for kiln.log ("" when none).
inline const char* first_missing(const TargetScreens& t) {
    for (int i = 0; i < kCount; ++i)
        if (t.value[i] < 0) return kTargetScreens[i].data();
    return "";
}

}  // namespace hud_screens
