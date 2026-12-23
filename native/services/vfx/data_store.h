// SPDX-License-Identifier: MIT
// The game's effect data store: how big it has to be for the mods' effects, and what Kiln says about it. Every loaded effect takes a
// block of its gpuResourceData's size in one buffer of 512 KiB. What Kiln holds (Vfx.Preload) is never given back, and an effect that
// finds no block stays invisible without a word. Kiln makes the buffer and its allocator bigger by what the mods bring, and holds at
// most that much (docs/re/vfx.md 11).
//
// Arithmetic, wording, the watch and what it reads (through its caller's reader), no game access of its own: data_store_hook.cpp puts
// the plan into the game, core.cpp holds what the plan allows and runs the watch. Host test: tests/test_data_store.cpp.
#pragma once

#include <array>
#include <bitset>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <functional>
#include <string>
#include <vector>

namespace kvx::datastore {

constexpr uint32_t kKiB = 1024;
constexpr uint32_t kGameSize = 512 * kKiB;        // 0x80000, what the game asks for
constexpr uint32_t kGameBlocks = 0x800;           // kiln-game-value: kept: the game's own call passes it on six builds (@vfx/CreateSystem.data_store); compared, and the least passed
constexpr uint32_t kReserve = 64 * kKiB;          // effects Kiln does not count (registered by a mod itself), split-up free room
constexpr uint32_t kStep = 64 * kKiB;
constexpr uint32_t kMaxSize = 4096 * kKiB;
constexpr uint32_t kHoldInGameSize = 128 * kKiB;  // held at most when the store is the game's own
constexpr uint32_t kUnknownBytes = 4 * kKiB;      // an effect whose size is not known
constexpr size_t kRecordBlock = 0x58;             // kiln-game-value: kept: the block an effect has in the store, u32 in its record of the VFX table, 0: none (@vfx/Activate.data_block compares it on six builds)
constexpr size_t kResourceHead = 0x34;            // kiln-game-value: kept: the size is VfxResource's u32 at 0x30 on six builds (@vfx/Activate.data_block reads it)
// The most places the VFX table can have (expand.h kExpandedResources), one pending bit each: the watch covers them all, and as
// many effects can wait to be held at once.
constexpr uint32_t kIndices = 4096;

struct Effect {
    std::string mod, id;  // what the player knows the mod as; the GUID's text: one GUID counts once
    uint32_t bytes = 0;
};
struct ModUse {
    std::string mod;
    uint64_t bytes = 0;
    uint32_t effects = 0;
};
// What the mods' effects take.
struct Need {
    uint64_t bytes = 0;
    uint32_t effects = 0;
    std::vector<ModUse> mods;  // the largest first, then by name
};
Need sum(const std::vector<Effect>& effects);

// none: no effects of mods. grown: the store is made bigger. textures: it is not, the mods' effect textures do not all fit their pool.
// refused: the device could not make the bigger one. off: Kiln cannot change it. unseen: the game made it without Kiln.
enum class State { none, grown, textures, refused, off, unseen };
struct Plan {
    Need need;
    State state = State::none;
    uint32_t size = kGameSize, refused = 0;  // what the store is made with; the size the device could not make
    uint32_t blocks = kGameBlocks;           // how many effects the store's allocator can have loaded at once
};
// `places`: what the VFX table holds in this start. A store that is made larger has a block for each of them: its allocator
// gives every loaded effect one, and 2,048 would be fewer than the mods' effects and the game's own together.
Plan plan(Need need, bool textures_fit, uint32_t places = kGameBlocks);
// The bytes Kiln may hold for the session.
uint32_t hold_limit(const Plan& p);

// What a VFX takes in the store, from the first bytes of its VfxResource; 0 when there are too few. Inline: the cook (cook/pack.cpp)
// puts it into its report.
inline uint32_t data_bytes(const uint8_t* resource, size_t n) {
    uint32_t bytes = 0;
    if (resource && n >= kResourceHead) std::memcpy(&bytes, resource + kResourceHead - sizeof bytes, sizeof bytes);
    return bytes;
}

// The store's own numbers, and the VFX the game wants but has not loaded yet (plain reads, docs/re/vfx.md 11).
struct Use {
    uint32_t size = 0, free = 0, used = 0, effects = 0, most = 0;
    uint32_t idle = 0;                       // loaded effects nobody uses, which the game throws out when it needs room
    uint64_t pending[kIndices / 64] = {};    // by index of the VFX table
    std::vector<ModUse> mods;                // the mods' shares, for the line that says who takes the room
};
// Where they are in the game's VFX system (sigdb constants, game.cpp). pending_count: -1 when it is not known on this build.
struct UseLayout {
    int64_t data_store = -1, idle_count = -1, pending = -1, pending_count = -1;
    int64_t pending_bits = 0;  // the pending bits of the game's own table
};
// Copies `n` bytes of the game's memory; false when they cannot be read.
using Reader = std::function<bool(uintptr_t at, void* out, size_t n)>;
// The numbers of the VFX system `sys`, all but `mods`. false: not there yet (the game is still making the system), not readable, or
// not what the layout says; `out` is then as it was. The pending bits are read as far as the table's own count goes (one per place: more
// than the game's when the table is the larger one, expand.h), and the game's number of them when that count is not to be had: the
// game makes a set of at least that many. The count comes first and the pointer after it, because the game writes them the other way
// round when it makes the set: a larger count never goes with the pointer of a smaller set.
bool read_use(const Reader& read, uintptr_t sys, const UseLayout& at, Use* out);

// The log lines. Kiln Doctor reads the "no room" one (crates/kiln-manage/src/doctor/effect_data.rs, tests/effect_data_warnings.txt).
std::string boot_line(const Plan& p);                                       // empty without effects of mods
std::string held_line(uint32_t effects, uint64_t bytes, uint32_t later);    // later: not held, loads when it first plays
std::string ready_line(uint32_t effects, uint64_t after_ms);
std::string use_line(const Use& use);
std::string no_room_line(const std::string& name, uint32_t bytes, const Use& use);
std::string waiting_line(const std::string& name, const Use& use);

constexpr uint64_t kWatchMs = 250;      // how often the store is read
constexpr uint64_t kLateMs = 1500;      // an effect that is pending this long is said
constexpr uint64_t kPreloadsMs = 60000; // the longest the preloads are given before one is called late; the first use line
constexpr int kMaxUseLines = 8, kMaxRoomLines = 8, kMaxWaitingLines = 8;

// What there is to say about the store while a world runs. Times are of one clock in ms.
class Watch {
public:
    struct Late {
        uint32_t index = 0;  // of the VFX table
        uint32_t bytes = 0;  // what it needs, where it is the room
        bool room = false;   // it has no block, too little is free, and the game has thrown out every effect it may
    };
    // What the effect at an index still needs in the store: 0 when it has its block or takes none, or that is not known. Asked for
    // an effect that is late while the game has nothing left to throw out.
    using Missing = std::function<uint32_t(uint32_t index)>;
    struct Said {
        bool ready = false;  // nothing Kiln holds is pending any more; said once
        uint32_t ready_effects = 0;
        uint64_t ready_ms = 0;  // since the first hold
        bool use = false;
        std::vector<Late> late;  // an effect once as waiting, and once as without room
    };
    // Kiln holds an effect: the first one starts the time until all are ready.
    void hold(uint64_t now_ms);
    // held: the indices of the effects Kiln holds.
    Said tick(uint64_t now_ms, const Use& use, const uint64_t* pending_bits, const std::vector<uint32_t>& held, const Missing& missing);
    // A new FxController: the pending times start again, what was said stays said.
    void forget_pending() { pending_.reset(); }

private:
    bool started_ = false, holding_ = false, ready_said_ = false;
    uint64_t first_ms_ = 0, hold_ms_ = 0;
    int use_lines_ = 0, room_lines_ = 0, waiting_lines_ = 0;  // apart: effects that only wait must not use up the warnings
    uint64_t eighth_ = 0;  // the highest eighth of the store a use line has said
    std::bitset<kIndices> pending_, room_said_, waiting_said_;
    std::array<uint64_t, kIndices> since_{};  // when a pending index was first seen
};

}  // namespace kvx::datastore
