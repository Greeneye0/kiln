// SPDX-License-Identifier: MIT
// What kiln-shroudforge says when kiln-eml does not hand it the game-data writer (plugin.cpp reserve_writer): the words
// kiln.log and shroudforge.json "reason" (the support report) carry. No Windows code.
//
// KR-WKHT: EML's own dbghelp.dll was left in the game folder. It had patched the game files when the game started, so
// kiln-eml had stood aside and refused the request; kiln.log said only "requires kiln-eml v2 in its early phase", which
// reads as a wrong version, and nothing said what to do.
#pragma once
#include <cstdint>
#include <string>
#include <string_view>

#include "nlohmann/json.hpp"
#include "services/kiln_eml.h"

namespace ksf::writer_refusal {

// kiln-eml.dll is there without a table this plugin can ask (no export, no v2 stand_aside)
inline std::string no_table() {
    return "the kiln-eml.dll of this install does not belong to this Kiln. Install Kiln again from the launcher, then start again";
}

// kiln-eml refused stand_aside. `phase`: its phase() then (KILN_EML_*). `state_json`: its state_json() (eml.json's text;
// "" when unreadable), whose "loaders" are the files of another loader that runs in this process.
inline std::string refused(uint32_t phase, std::string_view state_json) {
    if (phase == KILN_EML_ASIDE) {
        std::string files;
        size_t count = 0;
        const auto state = nlohmann::json::parse(state_json, nullptr, false);
        if (const auto list = state.is_object() ? state.find("loaders") : state.end(); list != state.end() && list->is_array())
            for (const auto& file : *list)
                if (file.is_string()) files += (count++ ? ", " : "") + file.get<std::string>();
        return "another mod loader already changed the game files when the game started (" +
               (count ? files : std::string("usually a dbghelp.dll left in the game folder")) + "). Close the game, move " +
               (count > 1 ? "them" : count ? "it" : "that loader") +
               " out of the game folder, verify the game files in Steam (on a server: SteamCMD's validate), then start again";
    }
    if (phase == KILN_EML_COLLECTING)
        return "kiln-eml could not lock the game files. Close any other copy of the game or server running in this folder and "
               "check that the folder can be written to, then start again (kiln.log's kiln-eml lines say more)";
    return "kiln-eml had already run over the game files in this start (its phase is " + std::to_string(phase) +
           "). Please send a support report from the Kiln launcher";
}

}  // namespace ksf::writer_refusal
