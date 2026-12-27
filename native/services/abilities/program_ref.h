// SPDX-License-Identifier: MIT
// kiln.abilities: a mod's Impact program as an asset registry reference (kiln_assets.h ref_declare; INT3, G12's seam): the
// program a mod registers from code is an entry of its own, <mod>:impactProgram/code/<guid> (a bare GUID would name a
// resource), so registry.json's assets member names who added it. No game data here; tests/programs_test.cpp runs it.
#pragma once
#include <cstdint>
#include <cstdio>
#include <string>

namespace kab {

// .NET's text of the program GUID (the first three groups little-endian, as kiln.assets prints GUIDs)
inline std::string program_guid_text(const uint8_t g[16]) {
    char b[40];
    std::snprintf(b, sizeof b, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4],
                  g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    return b;
}

inline std::string json_text(const std::string& s) {
    std::string o = "\"";
    for (const char c : s) {
        if (c == '"' || c == '\\') o += '\\', o += c;
        else if (static_cast<unsigned char>(c) < 0x20) o += ' ';
        else o += c;
    }
    return o + "\"";
}

// program_register's source text (a program of another source, Kiln's own or a mod's assets, has no code reference)
inline constexpr const char* kProgramRegisterSource = "a mod (program_register)";

// Why a registered program waits: for the game's ImpactRegistry (no world has loaded it yet) or for natives
inline const char* program_wait_reason(bool registry_ready) {
    return registry_ready ? "waiting for natives that are not registered or declared yet" : "waiting for the game to load its ImpactRegistry";
}

// ... or, since 0.2.0-dev.33.40, for the longer list the world's next step makes (program_grow.h)
inline constexpr const char* kProgramWaitRoom = "waiting for the world's next step, which makes the game's list of effect programs longer";

// The reference's state after a registration try (program_register, or the retry once the world's ImpactRegistry or a native
// is there: review of INT3a, the first try's "pending" stayed for the whole session): registered, pending: <why>, refused: <why>
inline std::string program_ref_state(bool ok, bool waiting, bool registry_ready, const std::string& refused) {
    if (!ok) return "refused: " + (refused.empty() ? std::string("the program was refused") : refused);
    if (waiting) return std::string("pending: ") + program_wait_reason(registry_ready);
    return "registered";
}

// The reference document of `mod`'s program `guid` (state "registered", or "pending: <why>" while it waits for the game's
// ImpactRegistry or for natives); "" when the mod id cannot be a namespace (lower case letters, digits, _ . -)
inline std::string program_ref_json(const std::string& mod, const uint8_t guid[16], const std::string& state) {
    if (mod.empty()) return {};
    for (const char c : mod)
        if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_' || c == '.' || c == '-')) return {};
    const std::string g = program_guid_text(guid);
    return "{\"id\":" + json_text(mod + ":impactProgram/code/" + g) + ",\"kind\":\"impactProgram\",\"mod\":" + json_text(mod) +
           ",\"label\":" + json_text(mod + ": Impact program " + g) + ",\"source\":\"code\",\"state\":" + json_text(state) + "}";
}

}  // namespace kab
