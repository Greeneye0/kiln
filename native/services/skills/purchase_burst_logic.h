// SPDX-License-Identifier: MIT
// kiln.skills purchase burst (KR-G3ZC), the pure part: which of the game's code bytes Kiln changes, when it changes
// them, and when it puts them back. No game memory here: purchase_burst.cpp gives it the live bytes, the exe file's
// bytes (kiln.hooks read_original) and kiln.internal.hooks v2 patch_code / unpatch_code; tests/test_purchase_burst.cpp a
// fake.
//
// The game's skills/TreePageDrawNode stores a node's screen-space centre in its page entry (+0xc/+0x10 on every build
// measured) and draws the node there, but draws the 0.5 s purchase burst at the entry's canvas-local position
// (+4/+8): off the node by the canvas' screen origin and pan. The burst's two reads are movss xmm1,[rdi+disp8] and
// movss xmm0,[rdi+disp8] (sigdb skills/TreePageBurst, 13 bytes); the fix changes the two disp8 bytes
// (skills/TreePageBurstX, skills/TreePageBurstY) from the canvas-local pair to the screen-centre pair, the values
// sigdb captures from the same function (skills/page.entry_canvas_x/_y, skills/page.entry_centre_x/_y).
//
// The rules (docs/kiln/services/skills.md, "The purchase burst"):
//  - the exe file's window (when kiln.hooks has it) must read the game's pair at X and Y; the live window must equal
//    the file's everywhere else: another module's hook or patch over the burst refuses the fix (nothing written);
//  - the live pair is the game's: Kiln changes X, then Y, each from the expected byte through patch_code. If Y fails,
//    X goes back and nothing stays changed;
//  - the live pair already reads the screen centre (Flameborn Skills applies the same fix, or the game itself): done,
//    nothing written and nothing recorded, so Kiln never undoes it;
//  - any other pair (one byte fixed and not the other, another offset): refused as a conflict, nothing written;
//  - restore (kiln.skills' on_unload): each byte Kiln changed goes back to the byte it found (unpatch_code) while it
//    still reads what Kiln wrote; a byte someone else changed since stays as it is.
#pragma once

#include <cstdarg>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <mutex>
#include <string>
#include <vector>

#include "kiln_api.h"

namespace kiln::skills::purchase_burst {

// The longest window Kiln compares: the 13-byte site with room to spare. Kiln's own bound, not the game's.
inline constexpr size_t kWindowMax = 64;

// The burst's reads as this build's sigdb resolved them.
struct Site {
    uintptr_t start = 0;  // skills/TreePageBurst: the first read's first byte
    uintptr_t x = 0;      // skills/TreePageBurstX: the first read's disp8
    uintptr_t y = 0;      // skills/TreePageBurstY: the second read's disp8, the window's last byte
    int64_t from_x = -1, from_y = -1;  // skills/page.entry_canvas_x / _y: what the game's burst reads
    int64_t to_x = -1, to_y = -1;      // skills/page.entry_centre_x / _y: what the fixed burst reads

    static bool disp8(int64_t v) { return v >= 0 && v <= 0x7f; }  // a positive disp8 (the entry's own fields)
    size_t size() const { return static_cast<size_t>(y - start) + 1; }
    bool ok() const {
        return start && start < x && x < y && size() <= kWindowMax && disp8(from_x) && disp8(from_y) && disp8(to_x) &&
               disp8(to_y) && from_x != to_x && from_y != to_y;
    }
};

// What Kiln reads and writes the game's code through.
struct Code {
    virtual ~Code() = default;
    // The live bytes [at, at + n): false when they cannot be read.
    virtual bool live(uintptr_t at, uint8_t* out, size_t n) = 0;
    // The exe file's bytes there (kiln.hooks read_original): false when Kiln has no view of the file's code.
    virtual bool original(uintptr_t at, uint8_t* out, size_t n) = 0;
    // One byte at `at` to `value` (kiln.internal.hooks v2 patch_code, recorded as Kiln's own change): its handle.
    virtual bool patch(uintptr_t at, uint8_t value, KilnHandle* out) = 0;
    // The byte the patch replaced goes back (unpatch_code).
    virtual bool unpatch(KilnHandle h) = 0;
};

enum class Result {
    Applied,         // Kiln changed both bytes (or had already)
    AlreadyApplied,  // the bytes already read the screen centre: someone else's fix (Flameborn Skills), left alone
    Refused,         // the exe's own code is not what the fix was measured on: nothing written
    Conflict,        // another module changed the burst's code otherwise (a hook, another patch): nothing written
    Failed,          // the code could not be read, or kiln.hooks did not patch: nothing stays written
};

struct Outcome {
    Result result = Result::Refused;
    bool file_checked = false;  // the window was compared with the exe file's bytes
    std::string why;            // one line for kiln.log and the capability row
};

struct Restored {
    int restored = 0;  // bytes Kiln put back
    int left = 0;      // bytes someone else changed since Kiln wrote them: left as they are
};

inline const char* result_name(Result r) {
    switch (r) {
        case Result::Applied: return "applied";
        case Result::AlreadyApplied: return "already applied";
        case Result::Refused: return "refused";
        case Result::Conflict: return "conflict";
        case Result::Failed: return "failed";
    }
    return "?";
}

class Patcher {
public:
    Outcome apply(Code& code, const Site& s) {
        std::lock_guard lock(mu_);
        if (!records_.empty()) return {Result::Applied, false, "applied already (kiln.skills changed the two bytes)"};
        if (!s.ok()) return {Result::Refused, false, "the site's sigdb names do not fit together"};
        const size_t n = s.size(), ix = s.x - s.start, iy = s.y - s.start;
        uint8_t live[kWindowMax] = {}, file[kWindowMax] = {};
        if (!code.live(s.start, live, n)) return {Result::Failed, false, "the burst's code could not be read"};
        Outcome out;
        out.file_checked = code.original(s.start, file, n);
        if (out.file_checked) {
            if (file[ix] != s.from_x || file[iy] != s.from_y)
                return say(out, Result::Refused,
                            "the game's burst reads [rdi+0x%x] / [rdi+0x%x], not the canvas-local position the fix was "
                            "measured on ([rdi+0x%x] / [rdi+0x%x])",
                            file[ix], file[iy], static_cast<unsigned>(s.from_x), static_cast<unsigned>(s.from_y));
            for (size_t i = 0; i < n; ++i)
                if (i != ix && i != iy && live[i] != file[i])
                    return say(out, Result::Conflict,
                                "another module changed the burst's code (byte +%zu of the 13 reads 0x%02x, the game's "
                                "0x%02x): nothing written",
                                i, live[i], file[i]);
        }
        const uint8_t lx = live[ix], ly = live[iy];
        if (lx == s.to_x && ly == s.to_y)
            return say(out, Result::AlreadyApplied,
                        "the burst already reads the screen centre ([rdi+0x%x] / [rdi+0x%x]): another module (Flameborn "
                        "Skills applies the same fix) changed it; Kiln leaves it as it is",
                        lx, ly);
        if (lx != s.from_x || ly != s.from_y)
            return say(out, Result::Conflict,
                        "the burst reads [rdi+0x%x] / [rdi+0x%x], neither the game's [rdi+0x%x] / [rdi+0x%x] nor the "
                        "fix's [rdi+0x%x] / [rdi+0x%x]: another module changed it; nothing written",
                        lx, ly, static_cast<unsigned>(s.from_x), static_cast<unsigned>(s.from_y),
                        static_cast<unsigned>(s.to_x), static_cast<unsigned>(s.to_y));
        KilnHandle hx = 0, hy = 0;
        if (!code.patch(s.x, static_cast<uint8_t>(s.to_x), &hx) || !hx)
            return say(out, Result::Failed, "kiln.hooks did not patch the burst's x read: nothing written");
        if (!code.patch(s.y, static_cast<uint8_t>(s.to_y), &hy) || !hy) {
            const bool back = code.unpatch(hx);
            return say(out, Result::Failed, "kiln.hooks did not patch the burst's y read: the x read %s",
                        back ? "went back" : "could not go back (kiln.hooks refused the unpatch)");
        }
        records_.push_back({s.x, lx, static_cast<uint8_t>(s.to_x), hx});
        records_.push_back({s.y, ly, static_cast<uint8_t>(s.to_y), hy});
        return say(out, Result::Applied,
                    "the burst reads [rdi+0x%x] / [rdi+0x%x] (the screen centre) instead of [rdi+0x%x] / [rdi+0x%x]",
                    static_cast<unsigned>(s.to_x), static_cast<unsigned>(s.to_y), lx, ly);
    }

    // Kiln's bytes back to what it found, newest first, each only while it still reads what Kiln wrote.
    Restored restore(Code& code) {
        std::lock_guard lock(mu_);
        Restored r;
        for (auto it = records_.rbegin(); it != records_.rend(); ++it) {
            uint8_t now = 0;
            if (code.live(it->at, &now, 1) && now == it->wrote && code.unpatch(it->handle)) ++r.restored;
            else ++r.left;
        }
        records_.clear();
        return r;
    }

    bool patched() const {
        std::lock_guard lock(mu_);
        return !records_.empty();
    }

private:
    struct Record {
        uintptr_t at;
        uint8_t found, wrote;
        KilnHandle handle;
    };

#if defined(__GNUC__) || defined(__clang__)
    __attribute__((format(printf, 3, 4)))
#endif
    static Outcome say(Outcome out, Result r, const char* fmt, ...) {
        char text[400];
        va_list ap;
        va_start(ap, fmt);
        std::vsnprintf(text, sizeof text, fmt, ap);
        va_end(ap);
        out.result = r;
        out.why = text;
        return out;
    }

    mutable std::mutex mu_;
    std::vector<Record> records_;  // under mu_; X then Y
};

}  // namespace kiln::skills::purchase_burst
