// SPDX-License-Identifier: MIT
// kiln.content registry stage: early background base-cache reader (B3).
//
// Starts reading and parsing the last written KBC1 base cache file on a background thread at service start
// (beside the game's Vulkan / asset init), then hands the parsed CacheData to the stage when resources-ready
// arrives. Plain data + filesystem only: no game memory, no service table, no UI.
//
// Safety invariants:
//   - Stage arrives first: bounded wait_for(max_wait); on timeout cancels worker (aborting chunked I/O and
//     deserialization cooperatively, and calling CancelSynchronousIo on Windows) and returns TimedOut.
//   - Game closes / DLL unloads while running: sets cancelled flag, waits up to max_wait; on Windows the worker
//     holds a module reference count (GetModuleHandleExW) and exits via FreeLibraryAndExitThread after destroying
//     its State shared_ptr, so the DLL cannot unmap underneath a detached thread.
//   - Cache file replaced before, during, or after background read: FileStamp (size, mtime, inode/file-id) checked
//     before read, after read, and again inside take() before returning Hit -> returns Replaced, never serves stale bytes.
//   - Wrong family or wrong decoder fingerprint (e.g. 33.x <-> 1.0): returns NoMatch (setting fingerprint_mismatch
//     when the decoder fingerprint differed) and discards prefetched data.
//   - Single-use handoff: take() and discard() clear stored CacheData in every outcome so memory does not linger.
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
    Empty,     // never started or already consumed / discarded
    Hit,       // parsed CacheData ready; family, fingerprint, and on-disk FileStamp all verified
    NoMatch,   // prefetched file belonged to another family or another decoder fingerprint
    Replaced,  // cache file vanished or was replaced during or after the background read
    TimedOut,  // background read did not finish within max_wait; worker cancelled cleanly
    Failed,    // cache file missing, unreadable, truncated, or corrupt KBC1
};

struct TakeOutput {
    TakeResult result = TakeResult::Empty;
    bool fingerprint_mismatch = false;  // true on NoMatch when the cached decoder fingerprint differed
    std::optional<base_parts::CacheData> data;
    size_t file_bytes = 0;
    double read_parse_ms = 0.0;
    double wait_ms = 0.0;
};

// Optional I/O overrides for deterministic race testing (default: base_parts::file_stamp & base_parts::read_file_shared).
// Callbacks MUST own any state they access (e.g. via std::shared_ptr), never raw references to short-lived locals.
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

    // Launch background read+parse from data_root (uses hint_family if given, else per-side cache-last-<side>.txt
    // or cache-last.txt, else newest regular *.kbc in <data_root>/cache/). Safe to call repeatedly or concurrently.
    void start(const std::filesystem::path& data_root, std::string hint_family = {}, Ops ops = {}, std::string side = {});

    // Persist the most recently written base cache family to <data_root>/cache-last[-<side>].txt so the next start
    // prefetches the exact cache file immediately. No-op if start() was never called with a non-empty data_root.
    void note_written(const std::string& family);

    // Wait up to max_wait for the background read/parse and take ownership of CacheData if it matches expected_family,
    // expected_fingerprint, and current on-disk FileStamp. Single-use: frees stored data in every outcome.
    TakeOutput take(const std::string& expected_family, const std::string& expected_fingerprint,
                    std::chrono::milliseconds max_wait = std::chrono::milliseconds(500));

    // Discard any prefetched or in-flight cache data (e.g. when the stage skips the base cache for need.raw / ids_missing).
    void discard();

    // Cancel any running background read and wait up to max_wait for the thread to exit.
    void cancel_and_wait(std::chrono::milliseconds max_wait = std::chrono::milliseconds(500));

    // True while a background read/parse is still in flight.
    bool active() const;

   private:
    struct State;
    struct WorkerHandle;
#if defined(_WIN32)
    struct WinWorkerArgs;
#endif
    static void run_worker(std::shared_ptr<State> st);
    static void finish_worker(std::shared_ptr<State> st, WorkerHandle handle, std::chrono::milliseconds max_wait);
#if defined(_WIN32)
    static unsigned long __stdcall win_worker_proc(void* raw);
#endif

    mutable std::mutex mu_;
    std::filesystem::path data_root_;
    std::string side_;
    std::shared_ptr<State> state_;
#if defined(_WIN32)
    void* win_thread_ = nullptr;
#else
    std::thread worker_;
#endif
};

// Process-wide early reader (heap-allocated so DLL detach at process exit never joins a thread under the loader lock).
EarlyReader& global_early_reader();

}  // namespace kc::registry::base_early
