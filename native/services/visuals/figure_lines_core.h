// SPDX-License-Identifier: MIT
// gate: binder visuals (the figure's swinging lines, the game-free part: which code bytes change and when, and the count of
// lines without a place, host-tested in tests/figure_lines_test.cpp)
// kiln.visuals, the swinging lines of the figure in the inventory, at the barber and in character creation: which bytes
// of the game's code Kiln changes for them, and when. No game memory here: figure_lines.cpp gives it the live bytes, the
// exe file's bytes and kiln.internal.hooks patch_code; tests/figure_lines_test.cpp a fake of both and the pool rebuilt.
//
// The figure's scene keeps its lines (docs/re/models.md section 9, "The figure's 32 lines") in a pool of one block of 32.
// A line that finds no place gets 0xffff, the model keeps that plus one as the line's id, and the scene hands the id's
// low 16 bits less one to the pool: 0xffffffff. The pool's functions leave exactly 0xffff alone, so from the 33rd line on
// they write far past the block, and taking such a line out puts 0xffff on the list of free places.
//
// The change, one byte each:
//  - the guards: the jump after the compare with 0xffff, from "equal" to "0xffff or above" (je -> jae, and jne -> jb where
//    the function jumps to its work). Both 0xffff and 0xffffffff are left alone then, and every place there is stays below;
//  - the room: the blocks the figure's scene asks for, from 1 to 8 (256 lines). The world's scene asks for 16.
// The rules:
//  - all seven guards or none: they are looked at first, and if one cannot be written the ones before it go back;
//  - the room only with the guards in. A scene made before keeps its 32 places and is guarded;
//  - a byte that reads Kiln's value already is left as it is and never undone; any other byte is another module's: conflict;
//  - the bytes before each (the compare it belongs to) must read as in the exe file.
#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include "kiln_api.h"

namespace kfl {

struct Site {
    const char* name;  // the sigdb name of the byte
    uint8_t lead;      // how many bytes before it are compared with the file's: the instruction it belongs to
    uint8_t from, to;  // the game's byte and Kiln's
    uintptr_t at = 0;  // where it is in this process
};

inline constexpr size_t kLeadMax = 8;
// kiln-game-value: not a game value: how many blocks Kiln asks for, half of what the game's world asks for
inline constexpr uint8_t kBlocks = 8;

// x86's own opcodes: je / jae / jne / jb, short (0x7_) and as the second byte of the near form (0x8_).
inline constexpr std::array<Site, 7> kGuards = {{
    {"models/ChainRemoveGuard", 7, 0x84, 0x83},
    {"models/ChainCollidersGuard", 7, 0x84, 0x83},
    {"models/ChainGravityGuard", 6, 0x74, 0x73},
    {"models/ChainAirGuard", 6, 0x74, 0x73},
    {"models/ChainMoveGuard", 7, 0x84, 0x83},
    {"models/ChainPlaceGuard", 7, 0x84, 0x83},
    {"models/ChainReadGuard", 7, 0x75, 0x72},
}};
inline constexpr Site kRoom = {"models/FigureLineBlocks", 4, 1, kBlocks};

// What Kiln reads and writes the game's code through.
struct Code {
    virtual ~Code() = default;
    virtual bool live(uintptr_t at, uint8_t* out, size_t n) = 0;      // false: cannot be read
    virtual bool original(uintptr_t at, uint8_t* out, size_t n) = 0;  // the exe file's bytes; false: no view of them
    virtual bool patch(uintptr_t at, uint8_t value, KilnHandle* out) = 0;
    virtual bool unpatch(KilnHandle h) = 0;
};

enum class Result {
    Applied,    // the guards and the room are in
    Guarded,    // the guards are in, the room is not: 32 lines, and nothing is written past them
    Refused,    // the exe's own bytes are not the ones this was measured on: nothing written
    Conflict,   // another module changed one of the guards' places otherwise: nothing written
    Failed,     // a place could not be read or written: nothing stays written
};

struct Outcome {
    Result result = Result::Failed;
    std::string why;      // what stopped it, for kiln.log and the row; empty when applied
    bool others = false;  // another module's bytes stopped it
};

class Patcher {
public:
    Outcome apply(Code& code, const std::array<Site, 7>& guards, const Site& room) {
        std::lock_guard lock(mu_);
        if (!records_.empty()) return {Result::Applied, ""};
        for (const Site& s : guards)
            if (Outcome o = look(code, s); o.result != Result::Applied) return o;
        for (const Site& s : guards)
            if (!put(code, s)) {
                const bool back = take_back(code);
                return {Result::Failed, std::string(s.name) + " could not be changed" +
                                            (back ? "; the others went back" : ", and not every other one went back")};
            }
        if (Outcome o = look(code, room); o.result != Result::Applied) return {Result::Guarded, o.why, o.others};
        if (!put(code, room)) return {Result::Guarded, std::string(room.name) + " could not be changed"};
        return {Result::Applied, ""};
    }

    size_t changed() const {
        std::lock_guard lock(mu_);
        return records_.size();
    }

private:
    static Outcome look(Code& code, const Site& s) {
        uint8_t live[kLeadMax + 1] = {}, file[kLeadMax + 1] = {};
        const size_t n = size_t{s.lead} + 1;
        if (!s.at || s.lead > kLeadMax || !code.live(s.at - s.lead, live, n)) return {Result::Failed, std::string(s.name) + " could not be read"};
        if (code.original(s.at - s.lead, file, n)) {
            if (file[s.lead] != s.from) return {Result::Refused, say(s, file[s.lead], "the game's own byte")};
            for (size_t i = 0; i < s.lead; ++i)
                if (live[i] != file[i]) return {Result::Conflict, std::string(s.name) + ": another module changed the instruction before it", true};
        }
        if (live[s.lead] != s.from && live[s.lead] != s.to) return {Result::Conflict, say(s, live[s.lead], "another module's byte"), true};
        return {Result::Applied, ""};
    }

    bool put(Code& code, const Site& s) {
        uint8_t now = 0;
        if (!code.live(s.at, &now, 1)) return false;
        if (now == s.to) return true;  // someone else's same change: not Kiln's to undo
        KilnHandle h = 0;
        if (!code.patch(s.at, s.to, &h) || !h) return false;
        records_.push_back(h);
        return true;
    }

    bool take_back(Code& code) {
        bool all = true;
        for (auto it = records_.rbegin(); it != records_.rend(); ++it) all = code.unpatch(*it) && all;
        records_.clear();
        return all;
    }

    static std::string say(const Site& s, uint8_t has, const char* whose) {
        char text[160];
        std::snprintf(text, sizeof text, "%s reads 0x%02x (%s), not 0x%02x", s.name, has, whose, s.from);
        return text;
    }

    mutable std::mutex mu_;
    std::vector<KilnHandle> records_;  // under mu_, in the order they were written
};

// ---- lines that found no place ----

struct Offsets {
    uint32_t records = 0, count = 0, record_bytes = 0;  // a drawn model's records of its lines
    uint32_t queue = 0, pool = 0;                       // a scene's queue of lines, else its pool
    uint32_t free = 0, room = 0;                        // a pool's free places and all of them
};

struct LeftOut {
    uint32_t lines = 0;   // of this model, without a place
    uint64_t wanted = 0;  // by everything in the scene now
    uint64_t room = 0;
};

// kiln-game-value: not a game value: a model with more lines than a scene could ever number is a wrong address
inline constexpr uint64_t kSaneLines = 0xffff;

// After the game gave a model's lines their places: the ones that got none, in a scene that keeps its lines in a pool. The
// scene with a queue (the world) chooses its lines anew every frame and is not looked at. `read(address, out, bytes)`.
template <class Read>
std::optional<LeftOut> left_out(Read&& read, const Offsets& o, uintptr_t scene, uintptr_t model) {
    uintptr_t queue = 0, pool = 0, records = 0;
    uint64_t count = 0;
    if (!scene || !model || !read(scene + o.queue, &queue, sizeof queue) || queue) return std::nullopt;
    if (!read(model + o.count, &count, sizeof count) || !count || count > kSaneLines) return std::nullopt;
    if (!read(model + o.records, &records, sizeof records) || !records) return std::nullopt;
    LeftOut out;
    for (uint64_t i = 0; i < count; ++i) {
        uint16_t id = 0;  // the place plus one: 0 is none
        if (!read(records + i * o.record_bytes, &id, sizeof id)) return std::nullopt;
        out.lines += id == 0;
    }
    if (!out.lines) return std::nullopt;
    uint64_t free = 0;
    if (!read(scene + o.pool, &pool, sizeof pool) || !pool || !read(pool + o.room, &out.room, sizeof out.room) ||
        !read(pool + o.free, &free, sizeof free) || free > out.room)
        return std::nullopt;
    out.wanted = out.room - free + out.lines;
    return out;
}

}  // namespace kfl
