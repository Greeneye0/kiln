// SPDX-License-Identifier: MIT
// kiln.ui: the player's setting for second views of the world (kiln.json; since 1.0) and the one graphics card a second view
// is known to have hung. view_room.cpp reads both; host test tests/view_reserve_test.cpp. No windows.h.
//
//   "graphics": { "secondView": "auto" }  the default: on, but not on the card and upscaler that hung
//   "graphics": { "secondView": "on" }    on, that card and upscaler included
//   "graphics": { "secondView": "off" }   never: the game starts as it always does, whatever a mod asks
//
// KILN_UI_SECOND_VIEW (auto, on or off), where it is set to one of them, wins. Read once at start.
#pragma once
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

namespace kui::wview {

enum class Setting { automatic, on, off };

// The values are exact, as kiln.json's others are ("On", true and 1 are not "on").
inline bool setting_of(std::string_view value, Setting& out) {
    if (value == "auto") out = Setting::automatic;
    else if (value == "on") out = Setting::on;
    else if (value == "off") out = Setting::off;
    else return false;
    return true;
}

// kiln.json's text (comments allowed, as the core reads it) and the variable's value (nullptr: not set). What is missing, not
// readable or not one of the values is "auto".
inline Setting second_view_setting(std::string_view kiln_json, const char* env = nullptr) {
    Setting s = Setting::automatic;
    if (env && setting_of(env, s)) return s;
    try {
        const auto doc = nlohmann::json::parse(kiln_json.begin(), kiln_json.end(), nullptr, false, true);
        if (!doc.is_object()) return s;
        const auto graphics = doc.find("graphics");
        if (graphics == doc.end() || !graphics->is_object()) return s;
        const auto value = graphics->find("secondView");
        if (value != graphics->end() && value->is_string()) setting_of(value->get_ref<const std::string&>(), s);
    } catch (...) {
        return Setting::automatic;
    }
    return s;
}

// Town Portals' author, on 2026-11-10: the first frame of a second view hung an AMD Radeon RX 7900 XTX that upscaled with
// FSR 3. Nothing is known of its neighbours or of the same card with another upscaler, so nothing else is held back.
inline bool card_hung(std::string_view name) { return name.find("RX 7900 XTX") != std::string_view::npos; }
inline constexpr const char* kCardHung =
    "with FSR 3 a second view of the world hung this graphics card (RX 7900 XTX). Choose another upscaler in the game, or set "
    "graphics.secondView to \"on\" in kiln.json to try it";

}  // namespace kui::wview
