// SPDX-License-Identifier: MIT
// The running game build, named in the messages about a name its game data lacks (b-332). A player on a game build older
// than the 2026-12-01 update had a content pack name two perks that only newer builds have, and Kiln said '"<name>" is
// neither a GUID nor the name of a template, sequence or perk': read as a bad name in the mod, it led to a wrong promise to
// fix the mod. These messages say whose data lacks the name, which build runs, and that another build may have it:
//   this game build's data has no perk named "Perk_Resistance_Poison_T2" (game build 26430625; a newer or older game build may have it)
// One line, plain words; grep for "game build's data has no".
// The build: "game build <steam_build>" from Kiln's build record of the running exe, read where the core reads it (the
// active build pack's copy when one stands in, else kiln/sigdb/builds/<side>/<sha256>.json: core config.cpp
// build_record_file), else "an unverified game build" (Kiln has no record of this exe).
// Header-only: the host tests that include the content sources link nothing more.
#pragma once

#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <mutex>
#include <string>

#include "content.h"
#include "nlohmann/json.hpp"

namespace kc {

inline constexpr const char* kUnverifiedGameBuild = "an unverified game build";

// "game build 26430625" from a build record's text; "" when it is no record or names no steam_build.
inline std::string build_name_of_record(const std::string& text) {
    const nlohmann::json doc = nlohmann::json::parse(text, nullptr, false);
    if (!doc.is_object()) return {};
    const auto it = doc.find("steam_build");
    if (it == doc.end() || !it->is_number_integer() || it->get<int64_t>() <= 0) return {};
    return "game build " + std::to_string(it->get<int64_t>());
}

// The running game build's name, read now through `api` (none: an unverified game build).
inline std::string game_build_name(const KilnApi* api) {
    if (!api || !api->build_info || !api->path) return kUnverifiedGameBuild;
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    if (api->build_info(&bi) != KILN_OK) return kUnverifiedGameBuild;
    const std::string sha(bi.exe_sha256, strnlen(bi.exe_sha256, sizeof bi.exe_sha256));
    if (sha.size() != 64) return kUnverifiedGameBuild;
    const auto dir = [api](int32_t kind) -> std::filesystem::path {
        char b[1024];
        size_t n = 0;
        if (api->path(kind, b, sizeof b, &n) != KILN_OK || !n || n >= sizeof b) return {};
        return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(b), n));
    };
    std::filesystem::path root = dir(KILN_PATH_PACK);  // a build pack's record stands in for the release's
    if (root.empty()) root = dir(KILN_PATH_KILN);
    if (root.empty()) return kUnverifiedGameBuild;
    try {
        std::ifstream in(root / "sigdb" / "builds" / (bi.side == KILN_SIDE_CLIENT ? "client" : "server") / (sha + ".json"), std::ios::binary);
        if (!in) return kUnverifiedGameBuild;
        const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        const std::string name = build_name_of_record(text);
        return name.empty() ? "game exe " + sha.substr(0, 12) : name;  // a record without a Steam build id
    } catch (...) {
        return kUnverifiedGameBuild;
    }
}

// The running game build's name, read once per core table (the exe does not change while it runs; host tests swap tables).
inline std::string running_game_build() {
    static std::mutex mu;
    static const KilnApi* read_for = nullptr;
    static std::string known;
    std::lock_guard lock(mu);
    if (g_api && g_api == read_for) return known;
    std::string name = game_build_name(g_api);
    if (g_api) read_for = g_api, known = name;
    return name;
}

// The one line for a name the running build's game data lacks. what: "perk", "item", "template, sequence or perk", ...
//   this game build's data has no <what> named "<name>" (game build 26430625; a newer or older game build may have it)
inline std::string no_named(const std::string& what, std::string name) {
    for (char& c : name)
        if (c == '\n' || c == '\r') c = ' ';  // one line, whatever the pack wrote
    return "this game build's data has no " + what + " named \"" + name + "\" (" + running_game_build() +
           "; a newer or older game build may have it)";
}

}  // namespace kc
