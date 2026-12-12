// SPDX-License-Identifier: MIT
#pragma once
// The pure half of wiring load_world to the real game (game_menu.cpp is the rest): what sigdb says, turned into MenuStart's
// MenuLayout, and the safety checks on the four command posters. Nothing here touches the game or Kiln: the constants come in
// through a lookup and the game's bytes through a read function, so the host tests run it all.
//
// Every number comes from sigdb (sigdb/symbols/client.d/menu-start.json): the layout offsets, the four command ids the posters
// write and the one id that must never be posted. No offset, size or command id is written in C++ here.
#include <cstddef>
#include <cstdint>
#include <functional>
#include <optional>
#include <string>

#include "menu_start.h"

namespace kiln::devbridge {

// What qualifies a game build for load_world: the sigdb feature devbridge.load_world (client.d/menu-start.json), asked as
// KilnApi::feature. One whole literal, so tools/sigport/build_record.py finds it in the sources.
inline constexpr char kQualifiedFeature[] = "qualified/devbridge.load_world";

// A sigdb constant by name (KilnApi::constant), or nothing when the build does not define it.
using ConstantFn = std::function<std::optional<int64_t>(const std::string& name)>;
// The game's memory, fault-guarded (MenuStart::Deps::read).
using ReadFn = std::function<bool(uintptr_t address, void* out, size_t n)>;

// The offsets MenuLayout needs, by sigdb name: the field of MenuLayout each one fills.
struct LayoutConstant {
    const char* name;
    uint32_t MenuLayout::*field;
};
extern const LayoutConstant kLayoutConstants[];
extern const size_t kLayoutConstantCount;

// The pregame command ids, as the posters write them.
struct PosterIds {
    uint8_t select_character = 0;
    uint8_t select_world = 0;
    uint8_t session_area = 0;
    uint8_t start = 0;
    uint8_t delete_world = 0;  // the command that marks a world slot for deletion: never posted, no poster may carry it
};

// Fills `out` from the constants. "" on success; else one plain sentence naming the first constant that is missing, zero or
// out of range (a MenuLayout field of 0 means "not known", so zero is refused too).
std::string fill_menu_layout(const ConstantFn& constants, MenuLayout* out);
std::string fill_poster_ids(const ConstantFn& constants, PosterIds* out);

// "" when the five ids are usable: none is zero, the four posters' ids differ from each other, and none of them is the delete
// command.
std::string poster_ids_problem(const PosterIds& ids);

// One command poster as sigdb resolved it: the function, and the address of the id byte inside its code (menu/<Poster>.id).
struct PosterSite {
    const char* name = "";
    uintptr_t entry = 0;
    uintptr_t id_site = 0;
    uint8_t id = 0;  // the id sigdb says it writes
};

// The id byte must lie inside the poster's own code: this far after its entry at most.
inline constexpr uintptr_t kPosterBodyMax = 0x200;

// Reads the byte the poster writes as its command id out of the live code and compares it: "" when the entry and the id site
// are set, the site lies after the entry and within kPosterBodyMax of it, the byte can be read and equals site.id, and site.id
// is not `forbidden`. Else one sentence. Called when the feature starts and again before every call of the poster.
std::string poster_problem(const PosterSite& site, uint8_t forbidden, const ReadFn& read);

}  // namespace kiln::devbridge
