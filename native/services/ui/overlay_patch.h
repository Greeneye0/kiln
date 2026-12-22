// SPDX-License-Identifier: MIT
// kiln.ui: links the whole-character overlay block (shaders/model_overlay.frag) into one of the game's four model
// G-buffer fragment shaders, the ones the held-weapon glow patches (mesh_glow_patch.h).
//
// The linked shader reads a 23-bit reference from the unused top bytes of RenderInstanceData.albedoTintDefaultColors:
//   - [0] bits 24..31: the table image's bindless slot, bits 0..7
//   - [1] bits 24..30: the slot's bits 8..14; bit 31: "has an overlay"
//   - [2] bits 24..31: the character's row in that table
// The game may hold its own values there, so they count only behind a tag: any of the glow's 23 bits set
// (mesh_glow_patch.h), which the game leaves 0. An unmarked instance skips the whole block: its outputs are the game's.
//
// Everything is matched by shape: no id or byte offset of any build is assumed. An unknown shape is refused and `out` is
// left alone, so the caller keeps the shader it has.
//
// Plain C++20: no windows.h, no Vulkan, no game memory. Host tests: tests/overlay_patch_test.cpp.
#pragma once
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kui::overlay_patch {

// Bumped when the block or the linker changes what the driver is handed (mesh_glow_shader.cpp records it).
constexpr uint32_t kLinkVersion = 1;

// The reference's layout in the three tint words. Kiln's own, shared with the CPU side that writes it.
// kiln-game-value: not a game value: Kiln's own bit layout shared by the upload tap and the linked fragment shader
// where RenderInstanceData keeps its three tint words (the linker checks it against the shader)
constexpr uint32_t kTintOffset = 96;
constexpr uint32_t kRefShift = 24;                 // every part lives in bits 24..31 of one word
constexpr uint32_t kRefSlotBits = 15;              // bindless slots 0..32767
constexpr uint32_t kRefHasOverlay = 0x80000000u;   // word 1, bit 31

enum class Verdict : uint8_t { linked, refused, malformed };

struct Info {
    Verdict verdict = Verdict::refused;
    char why[128] = "";
};

// `game`: a shader mesh_glow::patch accepted, either as the game made it or its glow copy. That verdict is what says the
// glow bits (the tag) are unread; link() doesn't check it again. `block`: the block's SPIR-V (model_overlay_spv.h).
// Writes `out` only for Verdict::linked. `info` may be null.
Verdict link(const uint32_t* game, size_t game_words, const uint32_t* block, size_t block_words,
             std::vector<uint32_t>* out, Info* info = nullptr);

}  // namespace kui::overlay_patch
