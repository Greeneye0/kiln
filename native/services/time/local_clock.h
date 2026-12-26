// SPDX-License-Identifier: MIT
// Client Daytime only. Offsets are real nanoseconds into a day/night cycle. The two phases
// need not have equal rates. The server sync's anchor is kept intact behind the offset.
#pragma once

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <mutex>
#include <vector>

#include "../owner_retire.h"
#include "services/kiln_time.h"

namespace {
class LocalClock {
    struct Hold { KilnOwner owner; KilnHandle id; double hour; };
    std::vector<Hold> stack_;
    std::mutex mu_;
    std::atomic<bool> wanted_{false};
    KilnHandle next_ = 0;
    uintptr_t daytime_ = 0;
    int64_t sync_ = 0, original_ = 0, shift_ = 0;
    double truth_ = 0;
    bool sampled_ = false;
    int settle_ = 0;

    static double phase(const KilnTimeClientState& s, double h) {
        const double day = s.night_start_hours - s.day_start_hours;
        const double from_start = std::fmod(24 + h - s.day_start_hours, 24.);
        if (from_start < day) return s.day_length_s * from_start / day;
        return s.day_length_s + s.night_length_s * (from_start - day) / (24 - day);
    }
    static double hour(const KilnTimeClientState& s, double pos) {
        const double cycle = s.day_length_s + s.night_length_s;
        pos = std::fmod(std::fmod(pos, cycle) + cycle, cycle);
        const double day = s.night_start_hours - s.day_start_hours;
        return std::fmod(pos < s.day_length_s ? s.day_start_hours + day * pos / s.day_length_s :
            s.night_start_hours + (24 - day) * (pos - s.day_length_s) / s.night_length_s, 24.);
    }
    void reset() {
        daytime_ = 0;
        shift_ = sync_ = original_ = 0;
        sampled_ = false;
        settle_ = 0;
        wanted_.store(false, std::memory_order_release);
    }
public:
    bool wanted() const { return wanted_.load(std::memory_order_acquire); }
    static bool usable(const KilnTimeClientState& s) {
        return s.day_length_s > 0 && s.night_length_s > 0 &&
               s.day_length_s + s.night_length_s < static_cast<double>(INT64_MAX) / 2e9 &&
               s.night_start_hours > s.day_start_hours && s.night_start_hours - s.day_start_hours < 24;
    }
    KilnResult take(KilnOwner owner, double h, KilnHandle* lease) {
        if (!owner || !lease || !std::isfinite(h) || h < 0 || h >= 24) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
        std::erase_if(stack_, [=](const Hold& v) { return v.owner == owner; });
        stack_.push_back({owner, ++next_, h});
        *lease = next_;
        settle_ = 0;
        wanted_.store(true, std::memory_order_release);
        return KILN_OK;
    }
    KilnResult drop(KilnOwner owner, KilnHandle lease) {
        if (!owner || !lease) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        const bool found = std::erase_if(stack_, [=](const Hold& h) { return h.owner == owner && h.id == lease; }) != 0;
        if (found) settle_ = 0;
        return found ? KILN_OK : KILN_ERR_NOT_FOUND;
    }
    void retire(KilnOwner owner) {
        std::lock_guard lock(mu_);
        if (std::erase_if(stack_, [=](const Hold& v) { return v.owner == owner; })) settle_ = 0;
    }
    KilnTimeLocalState view(const KilnTimeClientState& s) {
        std::lock_guard lock(mu_);
        KilnTimeLocalState v{};
        v.size = sizeof v;
        v.shown_hours = s.hours;
        v.true_hours = sampled_ ? truth_ : s.hours;
        if (stack_.empty()) v.catching_up = shift_ != 0;
        else {
            v.holder = stack_.back().owner;
            v.lease = stack_.back().id;
            v.wanted_hours = stack_.back().hour;
        }
        return v;
    }
    // Called at client Post only. The callback checks the anchor a final time before storing.
    template<class Write>
    void step(uintptr_t d, int64_t sync, int64_t game, const KilnTimeClientState& s, double elapsed, Write write) {
        if (!wanted()) return;
        std::lock_guard lock(mu_);
        if (!d || !usable(s)) return;
        if (d != daytime_) {
            daytime_ = d;
            original_ = game;
            shift_ = 0;
            sync_ = sync;
            settle_ = 0;
        } else if (sync != sync_ || game != original_ + shift_) {
            // The displayed hour can still be the previous frame's. Preserve the offset through
            // the sync and give the game time to update its derived fields before correcting it.
            original_ = game;
            sync_ = sync;
            settle_ = 3;
        }
        const int64_t cycle = std::llround(1e9 * (s.day_length_s + s.night_length_s));
        if (cycle <= 0 || original_ > INT64_MAX - cycle || original_ < INT64_MIN + cycle) {
            stack_.clear();
            return reset();
        }
        const double shown = phase(s, s.hours);
        truth_ = hour(s, shown - static_cast<double>(shift_) / 1e9);
        sampled_ = true;
        int64_t next = shift_;
        if (stack_.empty()) {
            // Always move forward to the next equivalent true phase. At wrap the exact anchor
            // can be returned without the player seeing the clock jump backwards.
            const int64_t ahead = (cycle - shift_ % cycle) % cycle;
            const int64_t advance = std::max<int64_t>(1, std::llround(cycle * std::clamp(elapsed, 0., 0.05) / 8.));
            next = ahead <= advance ? 0 : (shift_ + advance) % cycle;
        } else if (settle_ > 0) --settle_;
        else {
            const double delta = phase(s, stack_.back().hour) - shown;
            if (std::fabs(delta) > s.day_length_s / 960.) {
                next = (shift_ + std::llround(delta * 1e9)) % cycle;
                settle_ = 3;
            }
        }
        const int64_t target = original_ + next;
        if (target != game && !write(target)) return;
        shift_ = next;
        if (stack_.empty() && !shift_) reset();
    }

    template<class Write>
    bool close(uintptr_t d, int64_t sync, int64_t game, Write write) {
        std::lock_guard lock(mu_);
        const bool ok = !shift_ || d != daytime_ || sync != sync_ || game != original_ + shift_ || write(original_);
        stack_.clear();
        reset();
        return ok;
    }
};
}  // namespace
