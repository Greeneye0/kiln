// SPDX-License-Identifier: MIT
// The window of one load for what must exist before the game reads its placed things (saves_loading_internal.h). Pure and
// without game types: tests/loading_window_test.cpp.
#pragma once

#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <mutex>

namespace ksaves {

// The longest the game's load step ever waits for the tick thread, once per load.
constexpr std::chrono::milliseconds kLoadingWait{2000};

class LoadingWindow {
public:
    enum class End {
        Done,        // taken and finished before the window closed
        Unanswered,  // nobody took it
        Unfinished,  // taken and not finished yet
    };

    // The load step, before anyone can see the event `seq`: a new window, replacing an earlier load's.
    void open(uint64_t seq) {
        std::lock_guard lk(mu_);
        seq_ = seq;
        state_ = State::Open;
    }

    // Kiln.Saves: takes the event. False: the window is closed, taken already, or another load's.
    bool begin(uint64_t seq) {
        std::lock_guard lk(mu_);
        if (seq != seq_ || state_ != State::Open) return false;
        state_ = State::Taken;
        return true;
    }

    void done(uint64_t seq) {
        {
            std::lock_guard lk(mu_);
            if (seq != seq_ || state_ != State::Taken) return;
            state_ = State::Finished;
        }
        cv_.notify_all();
    }

    // The load step, before the original: waits at most `wait` for done (0: not at all, so a caller on the tick thread never
    // waits for itself), then closes the window whatever happened.
    End close(std::chrono::milliseconds wait) {
        std::unique_lock lk(mu_);
        if (wait.count() > 0) cv_.wait_for(lk, wait, [this] { return state_ == State::Finished; });
        const End end = state_ == State::Finished ? End::Done : state_ == State::Taken ? End::Unfinished : End::Unanswered;
        state_ = State::Closed;
        return end;
    }

private:
    enum class State { Closed, Open, Taken, Finished };
    std::mutex mu_;
    std::condition_variable cv_;
    uint64_t seq_ = 0;
    State state_ = State::Closed;
};

}  // namespace ksaves
