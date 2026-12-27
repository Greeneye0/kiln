// SPDX-License-Identifier: MIT
// kiln.assets: Kiln's content container as a real file, so the game's Windows 11 I/O ring reads mod blobs itself
// (assets.disk_container; kiln.json "assets": {"ioRing": "auto"} (the default since 0.2.0-dev.33.20) or "disk";
// docs/kiln/services/windows-content-and-controller.md).
// Portable C++20 without Windows calls: the store (store.cpp) publishes through this, the Windows file is
// container_disk_win.cpp, the host tests (tests/test_container_disk.cpp) use a fake file and a real temporary one.
//
// Why a file. The game's ring queue (client 27234833 fn 0xf64bc0) opens each container path with
// CreateFileW(GENERIC_READ, FILE_SHARE_READ, OPEN_EXISTING, FILE_FLAG_NO_BUFFERING | FILE_FLAG_OVERLAPPED) (0xf64d5b),
// checks GetFileSizeEx (0xf64d7f: success only, the size is not kept) and reads through the ring by handle, where Kiln's
// ReadFile answer (hooks.cpp) never runs. So the bytes the content map points at have to be in the file before the map
// says so. The reads are unbuffered: sector-aligned offsets and lengths. Every extent here starts on kAlign (16 KiB, the
// store's extent step, a multiple of every sector size) and is written padded with zeros to the next kAlign.
//
// Rules (each a host-test case):
//  - Publication: write the padded bytes at the extent's offset, read them back, compare. Only then does the store
//    advertise the blob (rebuild_content_locked). A failed or short write, a failed read-back or a mismatch says why and
//    the blob is not advertised; its offset is burned, never handed out again.
//  - Offsets are the store's (BlobItem::offset): assigned once from a monotonic cursor, never recycled, so a game read
//    in flight for a blob that was replaced or removed still reads the bytes that were there (the file never shrinks
//    and nothing is rewritten while the process lives).
//  - One file per game process (a generation): its name carries the process id and a start stamp, so parallel game
//    starts never share one; the file stays open for writing for the process's life and is deleted by a later start's
//    sweep (sweep_names) once no process holds it (Windows refuses to delete a file that is open without
//    FILE_SHARE_DELETE).
//  - Paths are Kiln's own (the kiln data folder, a fixed prefix, numbers): nothing a mod supplies.
#pragma once
#include <algorithm>
#include <atomic>
#include <charconv>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

namespace ka::disk {

// The store's extent alignment (store.cpp rebuild_content_locked): every extent starts on it, every write is a multiple of it.
inline constexpr uint64_t kAlign = 0x4000;  // kiln-game-value: not a game value: Kiln's own container file's extent step (16 KiB, a multiple of every sector size so the unbuffered reads line up)
// The content map's offset field is 48 bits (hooks.cpp build_merged): an offset past it cannot be advertised.
inline constexpr uint64_t kMaxOffset = (uint64_t{1} << 48) - 1;
// Bytes staged per write (a multiple of kAlign): a large blob is written and verified in pieces of this size.
inline constexpr size_t kChunk = 1u << 20;
// The file name: kiln-content-<pid>-<stamp>.dat in Kiln's assets data folder.
inline constexpr const char* kPrefix = "kiln-content-";
inline constexpr const char* kSuffix = ".dat";

inline constexpr uint64_t align_up(uint64_t n) { return (n + kAlign - 1) & ~(kAlign - 1); }
// The room an extent of `size` bytes takes from the cursor: at least one step, so no two extents share an offset.
inline constexpr uint64_t extent_span(uint64_t size) { return size ? align_up(size) : kAlign; }

// A container file (Windows: container_disk_win.cpp; tests: FakeFile, PosixFile). Both calls are positional and
// complete: a short transfer is a failure. `err` gets the OS error (0 when the call itself succeeded but was short).
// read_at may run on any thread, beside another read_at or a write_at.
struct File {
    virtual ~File() = default;
    virtual bool write_at(uint64_t off, const uint8_t* data, size_t n, uint32_t* err) = 0;
    virtual bool read_at(uint64_t off, uint8_t* data, size_t n, uint32_t* err) = 0;
    // Bytes the staging buffers must be aligned to (unbuffered I/O: the sector size; kAlign covers every one).
    virtual size_t buffer_alignment() const { return 4096; }
};

// An aligned staging buffer (unbuffered writes need sector-aligned memory).
class Staging {
    std::unique_ptr<uint8_t[]> raw_;
    uint8_t* p_ = nullptr;
    size_t n_ = 0, align_ = 0;

public:
    bool reserve(size_t n, size_t align) {
        if (align == 0 || (align & (align - 1))) align = 4096;
        if (n <= n_ && p_ && align <= align_) return true;
        raw_.reset(new (std::nothrow) uint8_t[n + align]);
        if (!raw_) return p_ = nullptr, n_ = 0, align_ = 0, false;
        const auto a = reinterpret_cast<uintptr_t>(raw_.get());
        p_ = reinterpret_cast<uint8_t*>((a + align - 1) & ~(static_cast<uintptr_t>(align) - 1));
        n_ = n;
        align_ = align;
        return true;
    }
    uint8_t* data() const { return p_; }
};

enum class Why : uint8_t { None, NotOpen, Offset, Range, NoMemory, Write, Read, Mismatch };

inline const char* why_text(Why w) {
    switch (w) {
        case Why::None: return "written and read back";
        case Why::NotOpen: return "Kiln's content file is not open";
        case Why::Offset: return "the offset is not on a 16 KiB step";
        case Why::Range: return "the offset is past what the game's content map can hold";
        case Why::NoMemory: return "no memory for the staging buffer";
        case Why::Write: return "the write failed";
        case Why::Read: return "reading the bytes back failed";
        case Why::Mismatch: return "the bytes read back differ from the bytes written";
    }
    return "unknown";
}

struct Result {
    Why why = Why::None;
    uint32_t err = 0;  // the OS error of the failed call (ERROR_DISK_FULL 112, ...), 0 when none
    bool ok() const { return why == Why::None; }
    std::string text() const {
        std::string s = why_text(why);
        if (err) {
            char b[40];
            std::snprintf(b, sizeof b, " (error %u%s)", err, err == 112 || err == 28 ? ": the disk is full" : "");
            s += b;
        }
        return s;
    }
};

// One global map cannot select different archive indices for different queues. The only
// successful path is Prepared -> Opening -> Live. Every refusal is final for this file.
enum class Queue { Prepared, Opening, Live, MissingReader, Failed, Closed, Ambiguous };
inline const char* queue_reason(Queue q) {
    switch (q) {
        case Queue::Live: return "the game's async queue opened Kiln's verified content file";
        case Queue::MissingReader: return "no unbuffered overlapped read handle observed during queue creation";
        case Queue::Failed: return "the game refused the queue with Kiln's content file";
        case Queue::Closed: return "the game closed Kiln's content reader. Disk content is off for this process";
        case Queue::Ambiguous: return "multiple game content queues or readers. Disk content requires one queue and one reader per process";
        default: return "waiting for the game's queue to open Kiln's content file";
    }
}

// The container of one game process. publish() is called under the store's lock (one at a time); the counters are
// atomics so status can read them from anywhere.
class Container {
    std::unique_ptr<File> file_;
    std::string path_;  // UTF-8, for the game's queue and the log
    Staging out_, back_;
    std::atomic<uint64_t> published_{0}, bytes_{0}, failures_{0}, end_{0};
    std::atomic<Queue> queue_{Queue::Prepared};
    std::mutex mu_;  // publish() calls (the store already serializes them; tests call it directly)

public:
    Container(std::unique_ptr<File> file, std::string path) : file_(std::move(file)), path_(std::move(path)) {}
    // Changes serialized by hooks.cpp's g_queue_mu. Writers and capability readers need no queue lock.
    Queue queue() const { return queue_.load(); }
    bool refused() const { return queue() > Queue::Live; }
    void transition(Queue next) {
        if (refused()) return;
        if (next == Queue::Opening && queue() != Queue::Prepared) next = Queue::Ambiguous;
        if (next == Queue::Live && queue() != Queue::Opening) next = Queue::Ambiguous;
        queue_.store(next);
    }
    const std::string& path() const { return path_; }
    uint64_t published() const { return published_.load(std::memory_order_relaxed); }
    uint64_t bytes() const { return bytes_.load(std::memory_order_relaxed); }
    uint64_t failures() const { return failures_.load(std::memory_order_relaxed); }
    // The end of the last extent written (the file's length as Kiln wrote it).
    uint64_t end() const { return end_.load(std::memory_order_relaxed); }

    // Writes `len` bytes at `off` (padded with zeros to the next kAlign), reads them back and compares. ok(): the bytes
    // are in the file and the store may advertise them.
    Result publish(uint64_t off, const uint8_t* data, size_t len) {
        std::lock_guard lock(mu_);
        Result r = publish_locked(off, data, len);
        if (r.ok()) {
            published_.fetch_add(1, std::memory_order_relaxed);
            bytes_.fetch_add(len, std::memory_order_relaxed);
            const uint64_t e = off + extent_span(len);
            if (e > end_.load(std::memory_order_relaxed)) end_.store(e, std::memory_order_relaxed);
        } else {
            failures_.fetch_add(1, std::memory_order_relaxed);
        }
        return r;
    }

    // Kiln's own readers after admission (blob_read, a sound's hash): the store keeps no RAM copy of a published blob. The
    // `len` bytes published at `off` are read into `dst`. Any thread, beside publish(): its own buffer, and a published
    // extent is never written again. The game's queue state does not matter, this is Kiln's own handle.
    Result read(uint64_t off, uint8_t* dst, size_t len) const {
        if (!file_) return {Why::NotOpen, 0};
        if (off % kAlign) return {Why::Offset, 0};
        if (off > kMaxOffset || len > kMaxOffset - off + 1) return {Why::Range, 0};
        if (!len) return {};
        const size_t align = std::max<size_t>(file_->buffer_alignment(), 16);
        const uint64_t span = extent_span(len);  // unbuffered: whole steps
        const size_t chunk = static_cast<size_t>(std::min<uint64_t>(kChunk, span));
        Staging in;
        if (!in.reserve(chunk, align)) return {Why::NoMemory, 0};
        for (uint64_t done = 0; done < len;) {
            const size_t n = static_cast<size_t>(std::min<uint64_t>(chunk, span - done));
            uint32_t err = 0;
            if (!file_->read_at(off + done, in.data(), n, &err)) return {Why::Read, err};
            std::memcpy(dst + done, in.data(), static_cast<size_t>(std::min<uint64_t>(n, len - done)));
            done += n;
        }
        return {};
    }

private:
    Result publish_locked(uint64_t off, const uint8_t* data, size_t len) {
        if (!file_ || refused()) return {Why::NotOpen, 0};
        if (off % kAlign) return {Why::Offset, 0};
        if (len > kMaxOffset + 1) return {Why::Range, 0};  // before rounding up
        const uint64_t span = extent_span(len);
        if (off > kMaxOffset || span > kMaxOffset - off + 1) return {Why::Range, 0};  // the extent ends at 2^48 at most
        const size_t align = std::max<size_t>(file_->buffer_alignment(), 16);
        const size_t chunk = static_cast<size_t>(std::min<uint64_t>(kChunk, span));
        if (!out_.reserve(chunk, align) || !back_.reserve(chunk, align)) return {Why::NoMemory, 0};
        for (uint64_t done = 0; done < span;) {
            const size_t n = static_cast<size_t>(std::min<uint64_t>(chunk, span - done));
            const size_t have = done < len ? static_cast<size_t>(std::min<uint64_t>(n, len - done)) : 0;
            if (have) std::memcpy(out_.data(), data + done, have);
            if (have < n) std::memset(out_.data() + have, 0, n - have);
            uint32_t err = 0;
            if (!file_->write_at(off + done, out_.data(), n, &err)) return {Why::Write, err};
            if (!file_->read_at(off + done, back_.data(), n, &err)) return {Why::Read, err};
            if (std::memcmp(out_.data(), back_.data(), n) != 0) return {Why::Mismatch, 0};
            if (refused()) return {Why::NotOpen, 0};
            done += n;
        }
        return {};
    }
};

// The process's container: set once by the I/O ring decision (assets.cpp), never freed (the game holds the file open).
inline std::atomic<Container*>& active() {
    static std::atomic<Container*> c{nullptr};
    return c;
}

// kiln-content-<pid>-<stamp>.dat
inline std::string file_name(uint32_t pid, uint64_t stamp) {
    char b[64];
    std::snprintf(b, sizeof b, "%s%u-%llx%s", kPrefix, pid, static_cast<unsigned long long>(stamp), kSuffix);
    return b;
}

// Whether a file name is one of Kiln's disk containers (any process's): only those are ever swept.
inline bool is_container_name(const std::string& name) {
    const size_t np = std::strlen(kPrefix), ns = std::strlen(kSuffix);
    if (name.size() <= np + ns || name.compare(0, np, kPrefix) != 0 || name.compare(name.size() - ns, ns, kSuffix) != 0) return false;
    const std::string mid = name.substr(np, name.size() - np - ns);
    const size_t dash = mid.find('-');
    if (dash == 0 || dash == std::string::npos || dash + 1 == mid.size()) return false;
    uint32_t pid = 0;
    uint64_t stamp = 0;
    const char* cut = mid.data() + dash;
    const char* end = mid.data() + mid.size();
    auto p = std::from_chars(mid.data(), cut, pid);
    auto t = std::from_chars(cut + 1, end, stamp, 16);
    return p.ec == std::errc{} && p.ptr == cut && pid && t.ec == std::errc{} && t.ptr == end &&
           file_name(pid, stamp) == name;
}

// The names a start's sweep tries to delete: every container name but its own (a file another running game holds is
// refused by Windows and stays). Anything else in the folder (the legacy kiln-content.dat, a player's file) is kept.
inline std::vector<std::string> sweep_names(const std::vector<std::string>& listed, const std::string& own) {
    std::vector<std::string> out;
    for (const std::string& n : listed)
        if (n != own && is_container_name(n)) out.push_back(n);
    std::sort(out.begin(), out.end());
    return out;
}

}  // namespace ka::disk
