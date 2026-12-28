// SPDX-License-Identifier: MIT
// The thread that writes the Lua mods' saved data (emf.save_world_data, emf.save_player_data). On a busy disk one file
// create or rename can take seconds; done inside the server world's step, the game stood still for as long.
//
// put(file, text) hands the newest text of a file over and returns. What waits is one text per file, however often a
// mod saves: a newer text takes the place of the one that waits. The thread writes at once, one file after the other,
// the one that waits longest first; nothing is collected.
//  - waiting(file, text): the newest text while it is not on the disk (also while it is being written). Whoever reads
//    the file asks here first, or it would get the old one.
//  - A write that failed stays and is tried again (after 1 s, then longer, at most every 10 s) until it works or a
//    newer text took its place; failing(file) says so meanwhile. The first failure of a row is told to `failed`.
//  - flush(ms) waits until everything is on the disk. A file the disk refuses (three failed tries meanwhile) does not
//    hold it up; it stays, and is tried again as long as the thread runs.
//  - stop(ms) is the last flush. A thread still busy after it goes on until nothing waits or the process ends.
// Without a running thread put answers false: the caller writes the file itself, at once.
//
// ask(job) is for the host's other look at the disk (whether a script's files changed): one job, done when no write is
// due.
//
// Portable (std::thread): native/plugins/emf/tests/lua_save_writer_test.cpp runs it on Linux.
#pragma once
#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>

namespace emf::lua {

struct SaveHooks {
    std::function<bool(const std::wstring& file, const std::string& text)> write;  // the whole file, or false
    std::function<void(const std::string& mod, const std::wstring& file)> failed;  // optional
    // optional: a write took longer than slow_ms; `waited`: a flush waited for it
    std::function<void(const std::string& mod, const std::wstring& file, double ms, bool waited)> slow;
    std::function<std::thread(std::function<void()>)> spawn;  // tests: a thread that cannot start
    double slow_ms = 1000.0;
    uint32_t retry_ms = 1000, retry_max_ms = 10000;
    uint32_t flush_retry_ms = 250;  // between two tries while a flush waits
};

class SaveWriter {
public:
    SaveWriter() = default;
    // The game never destroys one (the Lua host lives as long as the process); the tests do. Waits for a running write.
    ~SaveWriter() {
        stop(2000);
        {
            std::lock_guard<std::mutex> l(m_);
            abandoned_ = true;
        }
        work_.notify_all();
        if (thread_.joinable()) thread_.join();
    }
    SaveWriter(const SaveWriter&) = delete;
    SaveWriter& operator=(const SaveWriter&) = delete;

    // Starts the thread (once). False when it cannot start.
    bool start(SaveHooks hooks) {
        std::lock_guard<std::mutex> l(m_);
        if (stopping_) return false;  // the game is ending
        if (alive_) return true;
        hooks_ = std::move(hooks);
        try {
            const auto body = [this] { run(); };  // waits for m_ until alive_ is set
            thread_ = hooks_.spawn ? hooks_.spawn(body) : std::thread(body);
        } catch (...) {
            return false;
        }
        alive_ = true;
        return true;
    }

    // False without a thread: write here. False with *failed: the world closed before handoff, refuse the write.
    bool put(const std::string& mod, const std::wstring& file, const std::string& text, bool* failed = nullptr) {
        auto newest = std::make_shared<const std::string>(text);
        {
            std::lock_guard<std::mutex> l(m_);
            if (closed_) {
                if (failed) *failed = true;
                return false;
            }
            if (!alive_ || (stopping_ && files_.empty())) return false;
            const auto [it, first] = files_.try_emplace(file, File{mod, newest});
            if (first) it->second.turn = ++turns_;
            if (failed) *failed = it->second.failures != 0;
            it->second.text = std::move(newest);  // a file whose write failed keeps the time of its next try
        }
        work_.notify_all();
        return true;
    }
    bool waiting(const std::wstring& file, std::string& text) const {
        std::lock_guard<std::mutex> l(m_);
        const auto it = files_.find(file);
        if (it == files_.end()) return false;
        text = *it->second.text;
        return true;
    }
    bool failing(const std::wstring& file) const {
        std::lock_guard<std::mutex> l(m_);
        const auto it = files_.find(file);
        return it != files_.end() && it->second.failures != 0;
    }

    bool running() const {
        std::lock_guard<std::mutex> l(m_);
        return alive_ && !stopping_;
    }
    // Runs `job` once on the thread, after the writes that are due. False: the thread does not run or has one already.
    bool ask(std::function<void()> job) {
        {
            std::lock_guard<std::mutex> l(m_);
            if (!alive_ || stopping_ || job_) return false;
            job_ = std::move(job);
        }
        work_.notify_all();
        return true;
    }

    // The core keeps the previous session number between worlds. Close admission under the lock put takes,
    // so a callback on another thread cannot slip a write in just after the last flush.
    bool closed() const { return closed_.load(); }
    void server_step() {
        if (closed_) closed_ = false;
    }
    // Both: at most `ms`; how many files are not on the disk after it.
    size_t flush(uint32_t ms, bool closing = false) {
        std::unique_lock<std::mutex> l(m_);
        if (closing) closed_ = true;
        return flush_until(l, Clock::now() + std::chrono::milliseconds(ms));
    }
    size_t stop(uint32_t ms) {
        const auto until = Clock::now() + std::chrono::milliseconds(ms);
        std::unique_lock<std::mutex> l(m_);
        stopping_ = true;
        // Both DLLs and the host live until process exit. Spend the budget only on saves, never on a folder
        // scan, logging or thread teardown. A test that destroys the host joins in the destructor.
        work_.notify_all();
        return flush_until(l, until);
    }

private:
    using Clock = std::chrono::steady_clock;
    struct File {
        std::string mod;
        std::shared_ptr<const std::string> text;  // the newest
        uint64_t turn = 0;                        // the files' order
        uint32_t failures = 0;                    // in a row
        uint32_t flush_failures = 0;              // since the last flush began
        Clock::time_point next{};                 // not tried before this
    };
    static constexpr uint32_t kFlushTries = 3;

    size_t flush_until(std::unique_lock<std::mutex>& l, Clock::time_point until) {
        if (!alive_ || files_.empty()) return files_.size();
        ++flushing_;
        for (auto& [file, f] : files_) {
            f.flush_failures = 0;
            f.next = Clock::time_point{};
        }
        work_.notify_all();
        done_.wait_until(l, until, [this] {
            return !alive_ || std::all_of(files_.begin(), files_.end(),
                                          [](const auto& f) { return f.second.flush_failures >= kFlushTries; });
        });
        --flushing_;
        if (!flushing_ && job_) work_.notify_all();
        return files_.size();
    }

    void run() {
        std::unique_lock<std::mutex> l(m_);
        while (!abandoned_ && !(stopping_ && files_.empty())) {
            const auto now = Clock::now();
            auto due = files_.end();
            auto wake = Clock::time_point::max();
            for (auto it = files_.begin(); it != files_.end(); ++it) {
                if (it->second.next > now) wake = (std::min)(wake, it->second.next);
                else if (due == files_.end() || it->second.turn < due->second.turn) due = it;
            }
            if (due == files_.end() && job_ && !stopping_ && !flushing_) {
                const auto job = std::exchange(job_, nullptr);
                l.unlock();
                try {
                    job();
                } catch (...) {
                }
                l.lock();
                continue;
            }
            if (due == files_.end()) {
                if (wake == Clock::time_point::max()) work_.wait(l);
                else work_.wait_until(l, wake);
                continue;
            }
            try {
                write_one(l, due->first);
            } catch (...) {  // out of memory before the write began: a little later
                if (!l.owns_lock()) l.lock();
                work_.wait_for(l, std::chrono::milliseconds(100));
            }
        }
        alive_ = false;
        done_.notify_all();
    }

    // Writes the newest text of `file` with the lock released. Only this thread takes files out of files_.
    void write_one(std::unique_lock<std::mutex>& l, const std::wstring file) {
        const std::string mod = files_.at(file).mod;
        const std::shared_ptr<const std::string> text = files_.at(file).text;
        bool waited = flushing_ != 0;
        l.unlock();
        const auto start = Clock::now();
        bool ok = false;
        try {
            ok = hooks_.write && hooks_.write(file, *text);
        } catch (...) {  // out of memory: not written
        }
        const double ms = std::chrono::duration<double, std::milli>(Clock::now() - start).count();
        l.lock();
        waited = waited || flushing_ != 0;
        bool first_failure = false;
        const auto it = files_.find(file);
        File& f = it->second;
        if (ok && f.text == text) {
            files_.erase(it);
        } else if (ok) {  // a newer text came meanwhile: behind the files that wait already
            f.turn = ++turns_;
            f.failures = f.flush_failures = 0;
            f.next = Clock::time_point{};
        } else {
            first_failure = f.failures++ == 0;
            ++f.flush_failures;
            const uint32_t wait = (std::min)(hooks_.retry_ms << (std::min)(f.failures - 1, 5u), hooks_.retry_max_ms);
            f.next = Clock::now() + std::chrono::milliseconds(flushing_ ? hooks_.flush_retry_ms : wait);
        }
        done_.notify_all();  // a finished write counts even when the logger is slow
        if (first_failure || ms > hooks_.slow_ms) {
            l.unlock();
            try {
                if (first_failure && hooks_.failed) hooks_.failed(mod, file);
                if (ms > hooks_.slow_ms && hooks_.slow) hooks_.slow(mod, file, ms, waited);
            } catch (...) {
            }
            l.lock();
        }
    }

    SaveHooks hooks_;
    mutable std::mutex m_;
    std::condition_variable work_, done_;
    // The game's folder is fixed. The rest (mod id, slot and suffix) is ASCII. Keep the original path for the
    // write, but a second spelling of it must replace the same entry, including a write that will be retried.
    struct ByPath {
        static wchar_t fold(wchar_t c) {
            if (c == L'/') return L'\\';
            return c >= L'A' && c <= L'Z' ? static_cast<wchar_t>(c + L'a' - L'A') : c;
        }
        bool operator()(const std::wstring& a, const std::wstring& b) const {
            return std::lexicographical_compare(a.begin(), a.end(), b.begin(), b.end(),
                                                [](wchar_t x, wchar_t y) { return fold(x) < fold(y); });
        }
    };
    std::map<std::wstring, File, ByPath> files_;  // what is not on the disk
    std::function<void()> job_;
    uint64_t turns_ = 0;
    uint32_t flushing_ = 0;
    std::atomic<bool> closed_{false};
    bool alive_ = false, stopping_ = false, abandoned_ = false;
    std::thread thread_;
};

}  // namespace emf::lua
