// SPDX-License-Identifier: MIT
// The game's effect texture pool: how big it has to be for the mods' effect textures, and what Kiln says about it. The game
// keeps the textures of every effect in one block of device memory (256 MiB from 4,596 MiB of graphics memory, else 80 MiB with
// the top mip level left out) and a fixed number of texture slots (512); its own effects fill almost all of the block, so a
// mod's textures push the game's out and both turn invisible (docs/re/vfx.md 10). Kiln changes the size of the block only.
//
// Arithmetic and wording only, no game access: texture_pool_hook.cpp puts the plan into the game. Host test:
// tests/test_texture_pool.cpp.
#pragma once

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <string>
#include <string_view>
#include <vector>

namespace kvx::texpool {

constexpr uint64_t kMiB = uint64_t{1} << 20;
// A texture's levels are counted in whole pages of this size.
constexpr uint64_t kPage = 64 * 1024;
// What a driver may ask for one texture beyond that: the pool charges what the device wants for the image (AMD tiles of
// 256 KiB) and up to one alignment step in front of it.
constexpr uint64_t kDriverRoom = 128 * 1024;
// On top of the mods' textures, at full size (a quarter of it for each level the card leaves out): the game's own effects name
// a little more (256.4 MiB) than its pool holds (256), and a long session wants nearly all of them.
constexpr uint64_t kReserve = 16 * kMiB;
// The least room for mods once one of them brings textures, at full size like the reserve: textures Kiln does not count
// (assets a mod registers itself).
constexpr uint64_t kModRoom = 32 * kMiB;
// The pool is one device memory allocation, and 1 GiB is the size every Vulkan driver has to allow for one.
constexpr uint64_t kPoolMax = 1024 * kMiB;
// The textures the game's own effects name (docs/re/vfx.md 10): each needs one of the game's slots, like a mod's.
constexpr uint32_t kOwnTextures = 147;

// One texture Kiln serves for a mod's effects.
struct Texture {
    std::string mod;  // what the player knows the mod as
    std::string id;   // one texture counts once, whoever names it
    uint32_t width = 0, height = 0;
    uint32_t levels = 0, ranges = 0;  // mip levels, and the resource's mipChainContentRanges
    uint32_t block_bytes = 16;        // bytes of a 4x4 block
};

struct ModUse {
    std::string mod;
    uint64_t bytes = 0;
    uint32_t textures = 0;
};

// What the mods' textures take.
struct Need {
    uint64_t bytes = 0;
    uint32_t textures = 0;
    std::vector<ModUse> mods;  // the largest first, then by name
};

// What one texture takes in a pool that leaves out `skip` top levels (the game leaves out at most ranges - 1).
// Inline: the cook (cook/pack.cpp) puts it into its report.
inline uint64_t texture_bytes(const Texture& t, uint32_t skip) {
    const uint32_t left_out = std::min(skip, std::max(t.ranges, 1u) - 1);
    uint64_t total = 0;
    for (uint32_t level = left_out; level < t.levels; ++level) {
        const uint32_t w = level < 32 ? std::max(1u, t.width >> level) : 1;
        const uint32_t h = level < 32 ? std::max(1u, t.height >> level) : 1;
        total += uint64_t{(w + 3) / 4} * ((h + 3) / 4) * t.block_bytes;
    }
    return (std::max<uint64_t>(total, 1) + kPage - 1) / kPage * kPage;
}
Need sum(const std::vector<Texture>& textures, uint32_t skip);

// What the game was about to make its loader with, and the card's graphics memory (0: not known).
struct Game {
    uint64_t pool = 0;
    uint32_t skip = 0, slots = 0;
    uint64_t memory = 0;
};

// The most Kiln adds to the game's pool on this card: a sixteenth of the graphics memory, half that share on a card small
// enough for the game to leave mip levels out.
uint64_t most_added(uint64_t memory, uint32_t skip);

struct Plan {
    Game game;
    Need need;
    uint64_t pool = 0;         // what the loader is made with
    uint64_t short_bytes = 0;  // of the mods' textures and the reserve, what the pool has no room for
    uint64_t refused = 0;      // the larger pool the game could not make (this plan is then the game's own)
    bool changes() const { return pool != game.pool; }
    bool slots_short() const { return need.textures && uint64_t{kOwnTextures} + need.textures > game.slots; }
    // Everything of the mods fits, so Kiln may hold it for the whole session.
    bool fits() const { return !need.textures || (!short_bytes && !slots_short()); }
};

// Without textures of mods the game's own pool stays as it is.
Plan plan(const Game& game, Need need);
// The plan after the game could not make p's pool: its own.
Plan refused(const Plan& p);

// The boot line; `made`: whether the game got its loader. And the line for a game build where Kiln cannot change the pool.
std::string boot_line(const Plan& p, bool made = true);
std::string off_line(const Need& need);

// A line of the game's log that says a texture found no room.
struct Miss {
    bool slot = false;  // no free texture slot (else no room in the pool's memory)
    std::string name;   // the texture's name; empty for a slot
};
bool parse_game_line(std::string_view line, Miss* out);
// True for the first such line only: `said` is then set, and no later line is answered. Other lines leave it alone.
bool first_miss(std::string_view line, std::atomic<bool>& said, Miss* out);
// Kiln's one warning for it: the texture, and the mods that use the most. Kiln Doctor reads these words
// (crates/kiln-manage/src/doctor/effect_textures.rs, tests/effect_texture_warnings.txt).
std::string warning(const Miss& miss, const Need& need, uint32_t slots);

}  // namespace kvx::texpool
