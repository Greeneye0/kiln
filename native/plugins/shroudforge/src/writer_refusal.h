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
    return "the kiln-eml.dll in this folder does not match this Kiln. Install Kiln again, then start again";
}

// stand_aside faulted or answered with an unexpected error (not KILN_ERR_UNAVAILABLE)
inline std::string stand_aside_failed(bool called, KilnResult rc) {
    return std::string("kiln-eml ") +
           (called ? "returned error " + std::to_string(rc) : std::string("stopped on a fault")) +
           " when asked for the game-data writer. Please send a support report from the Kiln launcher";
}

// phase() was missing or faulted after stand_aside refused
inline std::string unknown_phase() {
    return "kiln-eml refused the game-data writer and its phase could not be read. Please send a support report from the Kiln launcher";
}

// kiln-eml refused stand_aside (KILN_ERR_UNAVAILABLE). `phase`: its phase() then (KILN_EML_*). `state_json`: its
// state_json() (eml.json's text; "" when unreadable), whose "loaders" are files verified by kiln-eml as another EML or
// ShroudForge loader in this process, and whose "aside" explains why kiln-eml stood aside.
inline std::string refused(uint32_t phase, std::string_view state_json) {
    if (phase == KILN_EML_ASIDE) {
        std::string files;
        std::string aside;
        size_t count = 0;
        const auto state = nlohmann::json::parse(state_json, nullptr, false);
        if (state.is_object()) {
            if (const auto list = state.find("loaders"); list != state.end() && list->is_array())
                for (const auto& file : *list)
                    if (file.is_string() && !file.get_ref<const std::string&>().empty())
                        files += (count++ ? ", " : "") + file.get<std::string>();
            if (const auto note = state.find("aside"); note != state.end() && note->is_string())
                aside = note->get<std::string>();
        }
        if (count)
            return "another mod loader already changed the game files when the game started (" + files +
                   "). Close the game, move " + (count > 1 ? "them" : "it") +
                   " out of the game folder, verify the game files in Steam (on a server: SteamCMD's validate), then start again";
        if (!aside.empty())
            return "kiln-eml already stood aside for another writer (" + aside +
                   "). Close the game and check kiln.log or Doctor in the Kiln launcher, then start again";
        return "kiln-eml already stood aside for another mod loader (usually EML's own dbghelp.dll). Close the game and "
               "check the kiln-eml lines in kiln.log or run Doctor in the Kiln launcher to see which file it is before "
               "moving anything, verify the game files in Steam (on a server: SteamCMD's validate), then start again";
    }
    if (phase == KILN_EML_COLLECTING)
        return "kiln-eml did not hand over the game-data writer (usually because it could not lock the game files). "
               "Close any other copy of the game or server running in this folder, check that the folder can be written "
               "to, and check the kiln-eml lines in kiln.log, then start again";
    return "kiln-eml had already started or finished its run for this start (phase " + std::to_string(phase) +
           "). Please send a support report from the Kiln launcher";
}

}  // namespace ksf::writer_refusal
