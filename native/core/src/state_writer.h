// SPDX-License-Identifier: MIT
// Full snapshots only. Keep the newest pending text for each file and never hold the queue lock over disk I/O.
// The writer belongs to the process, not to a mod or world. Only an exit callback or a test may wait for it.
#pragma once
#include <condition_variable>
#include <filesystem>
#include <map>
#include <mutex>
#include <string>
#include <thread>
#include <utility>

namespace kiln {

class StateWriter {
public:
    using Sink = void (*)(const std::filesystem::path&, const std::string&);
    explicit StateWriter(Sink sink) : sink_(sink) {}
    ~StateWriter() { stop(); }

    bool submit(const std::filesystem::path& file, std::string text) {
        try {
            std::lock_guard lock(mu_);
            if (closing_) return false;
            if (!worker_.joinable()) worker_ = std::thread([this] { run(); });
            pending_.insert_or_assign(file, std::move(text));
            ready_.notify_one();
            return true;
        } catch (...) {
            return false;
        }
    }

    void stop() {
        {
            std::lock_guard lock(mu_);
            if (closing_) return;
            closing_ = true;
            ready_.notify_one();
        }
        if (worker_.joinable()) worker_.join();
    }

private:
    void run() {
        for (;;) {
            decltype(pending_) batch;
            {
                std::unique_lock lock(mu_);
                ready_.wait(lock, [&] { return closing_ || !pending_.empty(); });
                if (pending_.empty()) return;
                pending_.swap(batch);
            }
            for (const auto& [file, text] : batch) {
                try {
                    sink_(file, text);
                } catch (...) {
                    // An exception writing one report must not stop later writes or escape the worker.
                }
            }
        }
    }

    Sink sink_;
    std::mutex mu_;
    std::condition_variable ready_;
    std::map<std::filesystem::path, std::string> pending_;
    bool closing_ = false;
    std::thread worker_;
};

}  // namespace kiln
