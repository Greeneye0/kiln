// SPDX-License-Identifier: MIT
#pragma once
// The bridge's `state` and `mods` answers as JSON. The plugin fills a StateSnapshot from what Kiln's services answer on
// any thread; this file only writes it (and reads the mod list out of Kiln's state files). A value Kiln cannot give stays
// empty and is left out: nothing is guessed. character is {"storage":"unknown"} unless a source for the selected character
// (MenuStart::character, which needs the game part of load_world) is given.
#include <array>
#include <cstdint>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "menu_start.h"

namespace kiln::devbridge {

struct StateSnapshot {
    std::string side = "client";             // client (enshrouded.exe) | server (enshrouded_server.exe)
    std::string world_status = "none";       // none (menu, loading, booting) | running; Kiln cannot tell "loading" apart
    std::optional<std::string> world_kind;   // server (a world this game hosts) | client (someone else's) | dedicated
    std::optional<uint32_t> generation;      // changes whenever a world starts or stops (KilnSessionInfo.generation)
    std::optional<uint64_t> server_steps;    // the server world's sim steps since boot
    std::optional<uint64_t> client_steps;    // the client world's sim steps since boot
    std::optional<double> time_of_day_h;     // 0-24, from kiln.time
    std::optional<uint32_t> player_id;       // the local player's entity (none: "player": null)
    std::optional<std::array<double, 3>> position;  // metres, from kiln.players' last scan
    std::optional<CharacterSelection> character;    // the selected character; none: Kiln has no call for it
};

std::string state_json(const StateSnapshot& s);

struct ModRecord {
    std::string id, name, version, status, reason, source, engine, side;
    bool enabled = true;
};

constexpr size_t kModsFileMax = 4u << 20;  // a state file bigger than this is not read

// Reads one state file's text: `engine` is "kiln" for mods.json (its "state" is the status) or "emf" for emf.json (its
// "status"). Appends to *out; returns "ok" or why not ("not JSON", "no mods list"). A mod entry without an id is skipped.
std::string parse_mods(std::string_view text, const std::string& engine, std::vector<ModRecord>* out);

std::string mods_json(const std::vector<ModRecord>& mods);

}  // namespace kiln::devbridge
