// SPDX-License-Identifier: MIT
// The boot snapshot's files against their checksums (boot_gamedata.h verify), beside the start: hundreds of MiB are read
// and hashed, which held the start for 1.5 s on most machines and up to 5 s. start() when the snapshot is open, finish()
// before the first OnBoot may read it (boot_service.cpp bound()); what the start does between the two (signatures'
// services, plugins) reads nothing of the snapshot. A call of the reader in between waits for its lock, as it would have
// waited for the check itself.
// Only files are read here: no game memory, no hook, no other service.
#pragma once
#include <chrono>
#include <exception>
#include <string>
#include <thread>

#include "boot_gamedata.h"

namespace kiln::boot_gd {

class SnapshotCheck {
   public:
    struct Result {
        bool ran = false;       // start() was called since the last finish()
        bool ok = false;        // the files match, or the snapshot has no checksums
        bool threaded = false;  // the check ran on its own thread (false: fell back to finish()'s thread)
        std::string why;        // !ok: which file is damaged
        long long took_ms = 0;  // the check itself
        long long waited_ms = 0;  // how long finish() waited for it
    };

    /// Checks `reader`'s files on a thread of their own; without one (none can be started) finish() checks them.
    void start(Reader& reader) {
        finish();  // a decision made anew (host tests): the earlier check ends first
        reader_ = &reader;
        result_ = {};
        try {
            thread_ = std::thread([this] { check(); });
        } catch (...) {
        }
    }
    Result finish() {
        if (!reader_) return {};
        const auto t0 = std::chrono::steady_clock::now();
        const bool threaded = thread_.joinable();
        if (threaded) thread_.join();
        else check();
        Result r = std::move(result_);
        r.ran = true;
        r.threaded = threaded;
        r.waited_ms = since(t0);
        reader_ = nullptr;
        result_ = {};
        return r;
    }

   private:
    static long long since(std::chrono::steady_clock::time_point t0) {
        return std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now() - t0).count();
    }
    void check() {
        const auto t0 = std::chrono::steady_clock::now();
        try {
            result_.ok = reader_->verify(&result_.why);
        } catch (const std::exception& e) {  // out of memory, a path the OS refuses: not checked, so not served
            result_.ok = false;
            result_.why = std::string("the snapshot could not be checked: ") + e.what();
        } catch (...) {
            result_.ok = false;
            result_.why = "the snapshot could not be checked";
        }
        result_.took_ms = since(t0);
    }
    Reader* reader_ = nullptr;
    std::thread thread_;
    Result result_;  // the thread's until it is joined
};

}  // namespace kiln::boot_gd
