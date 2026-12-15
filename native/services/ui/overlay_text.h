// SPDX-License-Identifier: MIT
// kiln.ui: the words kiln.log, the Mods entry and Ui.Status.Error use when Kiln's overlay does not draw (overlay_guard.cpp,
// ui.cpp, vk.cpp). Plain text logic, no windows.h or Vulkan headers: host test tests/overlay_guard_test.cpp.
//
// What the player is told has to be what happens (b334-optiscaler, Nexus 301, DreamStare, 2026-12-14):
//  - With the overlay's drawing off the Mods entry does not open a Mods menu: it shows the reason as its caption in the
//    game's own menu (game.cpp set_mods_status), and mods' own rows in the game's menus and the key bindings go on. The
//    line used to say "key bindings and the Mods menu still work".
//  - With OptiScaler's frame generation on, "Draw Kiln's overlay anyway" (kiln.json ui.overlay "on") cannot draw: the
//    game's frames are presented from a queue OptiScaler added while the device was made, and Kiln does not draw there
//    (vk_present.h; docs/kiln/ui.md#frame-generation). The reason said "draws it anyway" and the next start "tries the
//    overlay again", both untrue while frame generation is on.
#pragma once
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>

namespace kui::overlay_guard {

// What is still there while Kiln's overlay drawing is off, whatever turned it off (a switch, the crash guard, another layer
// on the game's presents, or a failure during the session). One wording for every kiln.log line that says it.
inline constexpr std::string_view drawing_off_effect =
    "key bindings and mods' own rows in the game's menus still work; Kiln's menu, windows and HUDs do not show, and the Mods "
    "entry shows why instead of opening a menu";

// The tool whose frame generation presents the game's frames from a queue of its own, as far as Kiln knows it from the
// game folder at its start (overlay_guard_tools).
enum class FrameGenTool : uint8_t { unknown, optiscaler, streamline };

inline FrameGenTool frame_gen_tool(bool optiscaler, bool streamline) {
    return optiscaler ? FrameGenTool::optiscaler : streamline ? FrameGenTool::streamline : FrameGenTool::unknown;
}

// "the overlay's drawing is off: " goes in front of a reason (ui.cpp; g_overlay_reason). Ui.Status.Error holds 127 bytes of
// the whole text, so each reason below is at most this long (tests/overlay_guard_test.cpp).
inline constexpr std::string_view drawing_off_prefix = "the overlay's drawing is off: ";
inline constexpr size_t kMaxReason = 127 - drawing_off_prefix.size();

// The reason the overlay does not draw next to this tool's frame generation: said at the start (OptiScaler.ini sets frame
// generation) and again when the game's first present came from its queue. Short, it is the Mods entry's caption. It does
// not offer "draw it anyway": that cannot work here.
inline constexpr std::string_view kReasonOptiScaler = "OptiScaler's frame generation is on (turn it off in OptiScaler.ini for Kiln's overlay)";
inline constexpr std::string_view kReasonStreamline = "Streamline's frame generation presents from its own queue (turn it off for Kiln's overlay)";
inline constexpr std::string_view kReasonUnknown = "frame generation presents the game's frames from its own queue (turn it off for Kiln's overlay)";
inline constexpr std::string_view frame_generation_reason(FrameGenTool tool) {
    return tool == FrameGenTool::optiscaler ? kReasonOptiScaler : tool == FrameGenTool::streamline ? kReasonStreamline : kReasonUnknown;
}
// `reason` (vk.cpp's failure, as announce_failure has it) is one of those: the next start repeats it (frame_generation_next)
inline bool is_frame_generation_reason(std::string_view reason) {
    return reason == kReasonOptiScaler || reason == kReasonStreamline || reason == kReasonUnknown;
}

// kiln.log's detail for the same: the queue Kiln saw the game's frames presented from, and what the player can do.
// `no_graphics`: the queue's family cannot draw (the report's "queue family 2, which cannot draw").
inline std::string frame_generation_detail(FrameGenTool tool, uint32_t family, bool no_graphics) {
    std::string out = "the game's frames are presented from a queue a tool under Kiln added to the game's device while it was being made "
                      "(queue family " + std::to_string(family) + (no_graphics ? ", which cannot draw" : "") + "): ";
    switch (tool) {
        case FrameGenTool::optiscaler:
            out += "OptiScaler is installed next to the game, and its frame generation presents the game's frames and its own from its "
                   "own thread and queue, where Kiln's overlay does not draw, whatever kiln.json ui.overlay says; for Kiln's overlay, "
                   "set FGInput and FGOutput under [FrameGen] in OptiScaler.ini to auto (frame generation off, its upscaling stays)";
            break;
        case FrameGenTool::streamline:
            out += "NVIDIA Streamline is installed next to the game, and its frame generation presents the game's frames and its own "
                   "from its own thread and queue, where Kiln's overlay does not draw, whatever kiln.json ui.overlay says; for "
                   "Kiln's overlay, turn the frame generation mod off";
            break;
        case FrameGenTool::unknown:
            out += "frame generation (a tool's) presents the game's frames and its own from its own thread and queue, where Kiln's "
                   "overlay does not draw, whatever kiln.json ui.overlay says";
            break;
    }
    return out;
}

// What the next start does after the drawing went off for that queue: the same, while frame generation is on.
inline constexpr std::string_view frame_generation_next =
    "The next start does the same while frame generation is on, and draws the overlay when it is off";

// What kiln.log adds at the start when the player's switch ("on") draws next to OptiScaler with frame generation set in its
// ini: Kiln tries, and the drawing goes off at the first present (frame_generation_reason).
inline constexpr std::string_view frame_generation_switch_note =
    "with frame generation set, the game's frames are presented from OptiScaler's own queue, where Kiln cannot draw: the "
    "overlay's drawing turns off at the first frame whatever this switch says; for Kiln's overlay, set FGInput and FGOutput "
    "under [FrameGen] in OptiScaler.ini to auto (frame generation off, its upscaling stays)";

}  // namespace kui::overlay_guard
