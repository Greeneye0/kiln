// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <cmath>
#include "imgui.h"

namespace kui::test {

// A plain button changes fill on hover and press, keeping the same text. Composite the
// window, fill and label at normal overlay opacity, then compare their relative luminance.
inline double button_contrast(const ImGuiStyle& style, ImGuiCol slot, float scene) {
    auto luminance = [](ImVec4 rgb) {
        auto linear = [](double v) { return v <= 0.04045 ? v / 12.92 : std::pow((v + 0.055) / 1.055, 2.4); };
        return 0.2126 * linear(rgb.x) + 0.7152 * linear(rgb.y) + 0.0722 * linear(rgb.z);
    };
    auto over = [](ImVec4 fg, ImVec4 bg) {
        return ImVec4(fg.x * fg.w + bg.x * (1 - fg.w), fg.y * fg.w + bg.y * (1 - fg.w), fg.z * fg.w + bg.z * (1 - fg.w), 1);
    };
    const auto window = over(style.Colors[ImGuiCol_WindowBg], {scene, scene, scene, 1});
    const auto fill = over(style.Colors[slot], window);
    const double text = luminance(over(style.Colors[ImGuiCol_Text], fill));
    const double bg = luminance(fill);
    return (std::max(text, bg) + 0.05) / (std::min(text, bg) + 0.05);
}

}  // namespace kui::test
