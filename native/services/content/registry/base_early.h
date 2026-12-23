// SPDX-License-Identifier: MIT
// kiln.content registry stage: early background base-cache reader (B3).
//
// Starts reading and parsing the last written KBC1 base cache file on a background thread at service start
// (beside the game's Vulkan / asset init), then hands the parsed CacheData to the stage when resources-ready
// arrives. Plain data + filesystem only: no game memory, no service table, no UI.
//
// Safety invariants:
//   - Stage arrives first: bounded wait_for(max_wait); on timeout cancels worker and returns TimedOut (no unbounded block).
//   - Game closes / destructor while running: sets cancelled flag, waits up to max_wait, detaches safely if stuck on I/O;
//     worker owns std::shared_ptr<State> by value and never touches EarlyReader* (no UAF, no std::terminate).
//   - Cache file replaced before, during, or after background read: FileStamp (size, mtime, inode/file-id) checked before
//     read, after read, and again inside take() before returning Hit -> returns Replaced, never serves stale bytes.
//   - Wrong family or wrong decoder fingerprint (e.g. 33.x <-> 1.0): returns NoMatch and discards prefetched data.
//   - Single-use handoff: take() clears stored CacheData in every outcome so memory does not linger after the stage.
#pragma once
#include <chrono>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>

#include "base_parts.h"

namespace kc::registry::base_early {

enum class TakeResult : uint8_t {
    Empty,     // never started or already consumed
    Hit,       // parsed CacheData ready; family, fingerprint, and on-disk FileStamp all verified
    NoMatch,   // prefetched file belonged to another family or another decoder fingerprint
    Replaced,  // cache file vanished or was replaced during or after the background read
    TimedOut,  // background read did not finish within max_wait; worker cancelled cleanly
    Failed,    // cache file missing, unreadable, truncated, or corrupt KBC1
};

struct TakeOutput {
    TakeResult result = TakeResult::Empty;
    std::optional<base_parts::CacheData> data;
    size_t file_bytes = 0;
    double read_parse_ms = 0.0;
    double wait_ms = 0.0;
};

// Optional I/O overrides for deterministic race testing (default: base_parts::file_stamp & base_parts::read_file_shared).
struct Ops {
    std::function<base_parts::FileStamp(const std::filesystem::path&)> stamp;
    std::function<bool(const std::filesystem::path&, std::string*, std::string*)> read;
};

class EarlyReader {
   public:
    EarlyReader() = default;
    ~EarlyReader();
    EarlyReader(const EarlyReader&) = delete;
    EarlyReader& operator=(const EarlyReader&) = delete;

    // Launch background read+parse from data_root (uses hint_family if given, else <data_root>/cache-last.txt,
    // else newest regular *.kbc in <data_root>/cache/). Safe to call repeatedly (cancels prior run first).
    void start(const std::filesystem::path& data_root, std::string hint_family = {}, Ops ops = {});

    // Persist the most recently written base cache family to <data_root>/cache-last.txt so the next start
    // prefetches the exact cache file immediately. No-op if start() was never called with a non-empty data_root.
    void note_written(const std::string& family);

    // Wait up to max_wait for the background read/parse and take ownership of CacheData if it matches expected_family,
    // expected_fingerprint, and current on-disk FileStamp. Single-use: frees stored data in every outcome.
    TakeOutput take(const std::string& expected_family, const std::string& expected_fingerprint,
                    std::chrono::milliseconds max_wait = std::chrono::milliseconds(500));

    // Cancel any running background read and wait up to max_wait for the thread to exit.
    void cancel_and_wait(std::chrono::milliseconds max_wait = std::chrono::milliseconds(500));

    // True while a background read/parse is still in flight.
    bool active() const;

   private:
    struct State;
    static void run_worker(std::shared_ptr<State> st);

    mutable std::mutex mu_;
    std::filesystem::path data_root_;
    std::shared_ptr<State> state_;
    std::thread worker_;
};

// Process-wide early reader (heap-allocated so DLL detach at process exit never joins a thread under the loader lock).
EarlyReader& global_early_reader();

}  // namespace kc::registry::base_early
