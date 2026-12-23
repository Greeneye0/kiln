// SPDX-License-Identifier: MIT
// kiln.json's riding switches, read by kiln.world when it starts (rider_recovery_provider.cpp). Header only; host test:
// tests/rider_recovery_provider_test.cpp. No windows.h.
//
//   "riding": {
//     "playerCarry": true      on by default (0.2.0-dev.33.21): real players may be admitted as mortal riders (carried
//                              on a mount with fall protection and bounded recovery). false: this server admits no
//                              player rider (mods get GuardUnavailable / RideReason.ProtectionUnavailable), and Kiln
//                              leaves the stock teleport program unwrapped. A marked lab's bot riders are not affected.
//     "playerFlight": true     on by default (0.2.0-dev.33.28): a player in the saddle may fly on a creature. false: no player
//                              flies (kiln.creature_control refuses ridden flight). With playerCarry off nobody flies.
//   }
//
// A "server" or "client" section's "riding" replaces the top-level one on that side (key by key), as other kiln.json
// sections do: the server world runs on the dedicated server, or in the host's game client for a hosted or local world.
#pragma once
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"

namespace kw::rider_settings {

struct Carry {
    bool players = true;
    bool flight = true;      // playerFlight
    bool from_file = false;  // kiln.json set playerCarry (top level or the side section)
    std::string note;        // what was wrong and what is used instead ("" when nothing)
};

// kiln.json's text -> the switches; the defaults for a file, section or key that is missing or not readable, and for a
// value of the wrong type (named in note). Comments allowed, as the core reads kiln.json.
inline Carry carry(std::string_view kiln_json, bool server_side) {
    Carry c;
    auto say = [&](const std::string& what) { c.note += (c.note.empty() ? "" : "; ") + what; };
    try {
        if (kiln_json.empty()) return c;
        const auto doc = nlohmann::json::parse(kiln_json.begin(), kiln_json.end(), nullptr, false, true);
        if (doc.is_discarded()) {
            say("kiln.json is not valid JSON: riding.playerCarry and riding.playerFlight are true");
            return c;
        }
        if (!doc.is_object()) return c;
        auto read = [&](const nlohmann::json& scope, const std::string& where) {
            const auto sec = scope.find("riding");
            if (sec == scope.end()) return;
            if (!sec->is_object()) return say(where + "riding is not an object: it is ignored");
            const auto flag = [&](const char* key, bool& value) {
                const auto v = sec->find(key);
                if (v == sec->end()) return false;
                if (!v->is_boolean()) {
                    say(where + "riding." + key + " is not true or false: " + (value ? "true" : "false") + " is used");
                    return false;
                }
                value = v->get<bool>();
                return true;
            };
            if (flag("playerCarry", c.players)) c.from_file = true;
            flag("playerFlight", c.flight);
        };
        read(doc, "");
        const char* side = server_side ? "server" : "client";
        const auto section = doc.find(side);
        if (section != doc.end() && section->is_object()) read(*section, std::string(side) + ".");
    } catch (...) {
        say("kiln.json could not be read: the defaults are used");
    }
    return c;
}

}  // namespace kw::rider_settings
