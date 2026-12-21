// SPDX-License-Identifier: MIT
#pragma once
// The text of Kiln's question on a game build it has not verified (boot.cpp ask_unverified_build, a Yes/No MessageBoxW
// before any mod loads): the owner's question as written (0.2.0-dev.32.6), then what No does to a modded world
// (0.2.0-dev.32.8, idle-dataloss). With mods off the game has no template for the blocks and items mods added to a world,
// drops them as it loads and makes that final when it saves. The question comes at the game's start, from Steam's Play
// button too, so the text says that only a launcher start backs the saves up first (kiln_manage::launch::without_mods;
// the launcher's Continue answers this question for its own start); (0.2.0-dev.32.14) except at the first start of the
// build, when the core's own backup (save_backup.h) was made just before the question: then the text names it
// (`backup`: its folder under the game folder), and (0.2.0-dev.33.23) except that a No now makes Kiln copy the worlds with
// mod content in them first, unless kiln.json turns Kiln's copies off (`copies` false). Pure, no Windows: native/core/tests/test-unverified-prompt.sh checks it
// on the host.
#include <string>
#include <string_view>

namespace kiln {

// Which answer has the focus when the question opens, so Enter (or a controller's A) gives it: Yes, continue with mods
// (owner 2026-12-01, 0.2.0-dev.32.9; No was the default from 0.2.0-dev.32.6). boot.cpp maps it to MB_DEFBUTTON1.
inline constexpr bool kUnverifiedPromptDefaultYes = true;

inline std::string unverified_prompt_text(std::string_view sha256, std::string_view backup = {}, bool copies = true) {
    std::string text = "This game version is not verified by Kiln yet (build ";
    text.append(sha256.substr(0, 8));
    text += "). Saves may not be safe and things may not work right. Continue with mods anyway?\n\n"
            "Starting without mods: blocks and items that mods added to a modded world are deleted when the game saves. ";
    if (backup.empty() && copies) {
        text += "Kiln copies such a world first, if the disk has room, to kiln\\backups\\new-build in the game folder.";
    } else if (backup.empty()) {
        text += "Only a start from Kiln's launcher backs up your saves first.";
    } else {
        text += "Kiln backed up your saves before this question, in the game folder: ";
        text.append(backup);
        text += ".";
    }
    return text;
}

}  // namespace kiln
