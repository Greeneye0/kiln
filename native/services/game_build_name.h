// SPDX-License-Identifier: MIT
// gate: exempt kiln record (Kiln's own build record files under kiln/sigdb/builds, found through the core's paths; no game memory)
// The running game build in words, for the messages about a name the running build's game data lacks (b-332), shared by
// the services that say them (kiln.content: content/game_build.h; kiln.worldtables). A player on a game build older than
// the 2026-12-01 update had a content pack name two perks that only newer builds have, and Kiln said '"<name>" is neither
// a GUID nor the name of a template, sequence or perk': read as a bad name in the mod, it led to a wrong promise to fix the
// mod. These messages say whose data lacks the name, which build runs, and that another build may have it:
//   this game build's data has no perk named "Perk_Resistance_Poison_T2" (game build 26430625; a newer or older game build may have it)
// One line, plain words; grep for "game build's data has no". Managed code says the same (Kiln.Api RunningGame.NoNamed).
//
// The build is read from Kiln's record of the running exe, the file the core reads (config.cpp build_record_file and
// build_verified): the active build pack's record when one stands in (KILN_PATH_PACK), else Kiln's own
// (kiln/sigdb/builds/<side>/<sha256>.json); a record counts when its "sha256" names this exe and its "side", if given,
// this side. "game build <steam_build>"; "game exe <first 12 hex digits>" for a record without a Steam build id; else
// "an unverified game build" (Kiln has no record of this exe). Never a path or a player name.
// Header-only: the host tests that include the services' sources link nothing more.
#pragma once

#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <mutex>
#include <string>

#include "kiln_api.h"
#include "nlohmann/json.hpp"

namespace kgb {

inline constexpr const char* kUnverifiedGameBuild = "an unverified game build";

// The build's name from the text of a record file: "game build 26430625", "game exe 5d9ef2f140b8" (a record without a
// Steam build id), or "" when the text is no record of this exe on this side (not JSON, another exe, the other side).
inline std::string build_name_of_record(const std::string& text, const std::string& sha256, uint32_t side) {
    const nlohmann::json doc = nlohmann::json::parse(text, nullptr, false, true);  // comments allowed, as the core reads it
    if (!doc.is_object()) return {};
    const auto sha = doc.find("sha256");
    if (sha == doc.end() || !sha->is_string() || sha->get<std::string>() != sha256 || sha256.size() < 12) return {};
    if (const auto s = doc.find("side");
        s != doc.end() && (!s->is_string() || s->get<std::string>() != (side == KILN_SIDE_CLIENT ? "client" : "server")))
        return {};
    const auto it = doc.find("steam_build");
    if (it != doc.end() && it->is_number_integer() && it->get<int64_t>() > 0) return "game build " + std::to_string(it->get<int64_t>());
    return "game exe " + sha256.substr(0, 12);
}

// A core path (KILN_PATH_*), or empty when the core has none (no build pack: KILN_ERR_NOT_FOUND; an older core).
inline std::filesystem::path core_path(const KilnApi* api, int32_t kind) {
    std::string b(512, '\0');
    size_t n = 0;
    KilnResult rc = api->path(kind, b.data(), b.size(), &n);
    if (rc == KILN_ERR_BUFFER_TOO_SMALL && n > b.size() && n <= 32768) {
        b.resize(n);
        rc = api->path(kind, b.data(), b.size(), &n);
    }
    if (rc != KILN_OK || !n || n > b.size()) return {};
    b.resize(n);
    return std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(b.data()), b.size()));
}

// The running game build's name, read now through `api` (none: an unverified game build).
inline std::string game_build_name(const KilnApi* api) {
    if (!api || !api->build_info || !api->path) return kUnverifiedGameBuild;
    KilnBuildInfo bi{};
    bi.size = sizeof bi;
    if (api->build_info(&bi) != KILN_OK) return kUnverifiedGameBuild;
    const std::string sha(bi.exe_sha256, strnlen(bi.exe_sha256, sizeof bi.exe_sha256));
    if (sha.size() != 64) return kUnverifiedGameBuild;
    std::filesystem::path root = core_path(api, KILN_PATH_PACK);  // a build pack's record stands in for the release's
    if (root.empty()) root = core_path(api, KILN_PATH_KILN);
    if (root.empty()) return kUnverifiedGameBuild;
    try {
        std::ifstream in(root / "sigdb" / "builds" / (bi.side == KILN_SIDE_CLIENT ? "client" : "server") / (sha + ".json"), std::ios::binary);
        if (!in) return kUnverifiedGameBuild;
        const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        const std::string name = build_name_of_record(text, sha, bi.side);
        return name.empty() ? kUnverifiedGameBuild : name;
    } catch (...) {
        return kUnverifiedGameBuild;
    }
}

// The running game build's name, read once per core table (the exe and the build pack do not change while it runs; host
// tests swap tables).
inline std::string running_game_build(const KilnApi* api) {
    static std::mutex mu;
    static const KilnApi* read_for = nullptr;
    static std::string known;
    std::lock_guard lock(mu);
    if (api && api == read_for) return known;
    std::string name = game_build_name(api);
    if (api) read_for = api, known = name;
    return name;
}

// The one line for a name the running build's game data lacks, `build` as running_game_build says it.
// what: "perk", "item", "template, sequence or perk", ...
inline std::string no_named_in(const std::string& build, const std::string& what, std::string name) {
    for (char& c : name)
        if (c == '\n' || c == '\r') c = ' ';  // one line, whatever the pack wrote
    return "this game build's data has no " + what + " named \"" + name + "\" (" + build + "; a newer or older game build may have it)";
}

inline std::string no_named(const KilnApi* api, const std::string& what, std::string name) {
    return no_named_in(running_game_build(api), what, std::move(name));
}

}  // namespace kgb
