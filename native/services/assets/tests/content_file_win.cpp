// SPDX-License-Identifier: MIT
// kiln.assets' content file on real Windows, without the game: the real store.cpp and container_disk_win.cpp, the game
// faked where test_store.cpp fakes it, and the game's side of the file played by a real I/O ring. A program for hand use
// (target assets-content-file-test): no window, no network, one folder of its own under %TEMP% that it removes, and it
// ends by itself within 60 seconds. One PASS, FAIL or SKIP a point.
//   Exit codes: 0 all passed, 1 a point failed, 2 it crashed, 3 it ran out of time, 4 nothing failed but this Windows has
//   no I/O ring the game would use (Wine, Windows 10), so the main point was not tried. --no-ring-ok makes 4 a 0.
//
// The ring is used the way the game uses it (client 27410447): each file opened with GENERIC_READ, OPEN_EXISTING and
// FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING | FILE_ATTRIBUTE_NORMAL (0xf64e2b; it shares reading only, hooks.cpp adds
// FILE_SHARE_WRITE for Kiln's file), BypassIO asked for (0xf64ec8), a version 2 ring with submission and completion queues
// of twice and four times the commands (0xf6502c), registered files and buffers, and an event for completions (0xf65316).
// The number and the size of the reads are this program's own.
#include <algorithm>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <functional>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "assets.h"
#include "container_disk.h"
#include "services/kiln_hooks.h"
#include "../../vfx/cook/contenthash.h"

#include <ioringapi.h>
#include <psapi.h>
#include <winioctl.h>

// ---- the game side, as in test_store.cpp: no resources, no index, nothing of its own ---------------------------------
namespace ka {
std::atomic<uintptr_t> g_S{0};
void report_resource_omission(const ResourceOmission&) {}
bool resources_on() { return true; }
bool content_hooks_on() { return true; }
bool content_reads_visible() { return false; }  // the ring reads the file itself
GameIndex game_index_keys(std::vector<HashK>* out, size_t, uint64_t* total, std::string* why) {
    out->clear();
    *total = 0;
    *why = "no game";
    return GameIndex::not_ready;
}
bool content_on() {
    auto* file = disk::active().load();
    return file && file->queue() == disk::Queue::Live;
}
bool ui_on() { return false; }
int ioring_decided() { return 0; }
void ioring_note_files(KilnOwner, const std::string&, bool) {}
uint32_t game_handle(uintptr_t, const Key&) { return 0; }
bool game_data(uintptr_t, uint32_t, DataSpan*) { return false; }
bool game_type_list(uintptr_t, uint32_t, const uint8_t** keys, uint64_t* count) {
    *keys = nullptr;
    *count = 0;
    return true;
}
bool game_vfx_keys(uintptr_t, std::vector<Key>* out) {
    out->clear();
    return true;
}
bool game_copy(void* out, const void* game, size_t n) {
    std::memcpy(out, game, n);
    return true;
}
bool game_blob_find(const HashK&, GameBlob*, bool) { return false; }
std::string game_container_path(uint16_t) { return {}; }
void flush_pending_textures() {}
Rgba resize(const Rgba& s, uint32_t, uint32_t) { return s; }
}  // namespace ka

namespace {
using namespace ka;
using Clock = std::chrono::steady_clock;

constexpr uint64_t KiB = 1024, MiB = 1024 * 1024;
constexpr size_t kSector = 4096;          // the ring's reads start and end on it
constexpr UINT32 kDepth = 64;             // reads in flight per ring
constexpr size_t kReadMax = 256 * KiB;    // the largest single one
constexpr size_t kBiggest = 40 * MiB;     // the largest blob
constexpr size_t kReaders = 4, kRings = 2;
constexpr int kDeadlineS = 55;

const Clock::time_point g_start = Clock::now();
double since(Clock::time_point t) { return std::chrono::duration<double>(Clock::now() - t).count(); }

std::mutex g_out_mu;
int g_pass = 0, g_fail = 0, g_skip = 0;
void say(const char* word, const std::string& what) {
    std::lock_guard lock(g_out_mu);
    std::printf("%s %s\n", word, what.c_str());
    std::fflush(stdout);
}
void check(bool ok, const std::string& what) {
    ++(ok ? g_pass : g_fail);
    say(ok ? "PASS" : "FAIL", what);
}
void skip(const std::string& what) {
    ++g_skip;
    say("SKIP", what);
}
std::string fmt(const char* f, auto... a) {
    char b[512];
    std::snprintf(b, sizeof b, f, a...);
    return b;
}
double mib(double n) { return n / static_cast<double>(MiB); }

uint64_t private_bytes() {
    PROCESS_MEMORY_COUNTERS_EX c{};
    c.cb = sizeof c;
    return GetProcessMemoryInfo(GetCurrentProcess(), reinterpret_cast<PROCESS_MEMORY_COUNTERS*>(&c), sizeof c) ? c.PrivateUsage : 0;
}

// ---- blobs whose every byte can be told from a number: nothing has to be kept to compare with -------------------------
uint64_t word_of(uint64_t seed, uint64_t i) {
    uint64_t z = seed + (i + 1) * 0x9E3779B97F4A7C15ull;
    z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9ull;
    z = (z ^ (z >> 27)) * 0x94D049BB133111EBull;
    return z ^ (z >> 31);
}
std::vector<uint8_t> bytes_of(uint64_t seed, uint64_t size) {
    std::vector<uint8_t> v(size);
    for (uint64_t at = 0; at < size; at += 8) {
        const uint64_t w = word_of(seed, at / 8);
        std::memcpy(v.data() + at, &w, static_cast<size_t>(std::min<uint64_t>(8, size - at)));
    }
    return v;
}
// Compares p[0..n) with a blob's bytes from `at` (a multiple of 8) on, zeros past its end as the file is padded. The
// first byte that differs, or SIZE_MAX.
size_t first_wrong(uint64_t seed, uint64_t size, uint64_t at, const uint8_t* p, size_t n) {
    for (size_t i = 0; i < n; i += 8) {
        const uint64_t pos = at + i;
        uint64_t want = 0, got = 0;
        if (pos < size) {
            want = word_of(seed, pos / 8);
            if (size - pos < 8) want &= (uint64_t{1} << (8 * (size - pos))) - 1;
        }
        const size_t k = std::min<size_t>(8, n - i);
        std::memcpy(&got, p + i, k);
        if (k < 8) want &= (uint64_t{1} << (8 * k)) - 1;
        if (got != want) return i;
    }
    return SIZE_MAX;
}

struct Rng {
    uint64_t s;
    uint64_t operator()(uint64_t n) { return word_of(s, ++i_) % n; }
    uint64_t i_ = 0;
};

struct Blob {
    uint64_t seed = 0, size = 0, offset = 0;
    KilnContentHash hash{};
};
// Filled by one thread, read by all: an entry is complete before `n` counts it. `offset` is set before the ring starts.
struct Table {
    std::vector<Blob> b = std::vector<Blob>(8192);
    std::atomic<size_t> n{0};
    void add(const Blob& x) {
        const size_t i = n.load();
        if (i == b.size()) return;
        b[i] = x;
        n.store(i + 1, std::memory_order_release);
    }
    // One of the newest now and then, else one of all, the larger ones more often.
    const Blob& pick(Rng& r) const {
        const size_t c = n.load(std::memory_order_acquire);
        if (r(3) == 0) return b[c - 1 - r(std::min<size_t>(c, 6))];
        const Blob &x = b[r(c)], &y = b[r(c)];
        return x.size > y.size ? x : y;
    }
};

uint64_t offset_of(const KilnContentHash& c) {  // where the content map lists it
    HashK h;
    std::memcpy(&h, &c, sizeof h);
    ReadGuard g;
    const ContentSnap* cs = g_content.load(kEbrLoad);
    if (!cs) return UINT64_MAX;
    const auto it = cs->entries.find(h);
    return it == cs->entries.end() ? UINT64_MAX : it->second;
}

// What a group of threads counted; the first thing that went wrong in words.
struct Tally {
    std::atomic<uint64_t> n{0}, bytes{0}, bad{0};
    std::mutex mu;
    std::string first;
    void wrong(const std::string& what) {
        ++bad;
        std::lock_guard lock(mu);
        if (first.empty()) first = what;
    }
    std::string text() {
        std::lock_guard lock(mu);
        return fmt("%llu reads, %.0f MiB, %llu wrong", static_cast<unsigned long long>(n.load()), mib(static_cast<double>(bytes.load())),
                   static_cast<unsigned long long>(bad.load())) + (first.empty() ? "" : ": " + first);
    }
};

// ---- Kiln's log: the moments inside the admission --------------------------------------------------------------------
std::atomic<uint64_t> g_admitted_bytes{0}, g_released_bytes{0};
std::string g_release_line;
void KILN_CALL log_line(KilnOwner, int32_t level, KilnStr s) {
    const std::string t(s.ptr, s.len);
    if (t.find("no longer in memory") != std::string::npos) {  // after the last copy is freed
        g_released_bytes = private_bytes();
        g_release_line = t;
    } else if (t.find("in Kiln's content file under the game's hash") != std::string::npos && !g_admitted_bytes) {
        g_admitted_bytes = private_bytes();  // the file is in use, the copies are still there
    }
    if (level <= KILN_LOG_WARN || t.find("earlier game starts") != std::string::npos) say("  log:", t);
}
std::string g_root;  // this run's folder, UTF-8
KilnResult KILN_CALL path_of(int32_t, char* buffer, size_t cap, size_t* len) {
    *len = g_root.size();
    if (cap < g_root.size()) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, g_root.data(), g_root.size());
    return KILN_OK;
}
KilnResult KILN_CALL observe_owner(KilnOwner, KilnOwnerRetiringFn, void*, KilnHandle* handle) {
    *handle = 1;
    return KILN_OK;
}
const void* KILN_CALL fake_service(KilnStr name, uint32_t) {
    static const KilnHooksApi hooks = [] {
        KilnHooksApi t{};
        t.header = {sizeof t, KILN_HOOKS_VERSION};
        t.subscribe_owner_retiring = &observe_owner;
        return t;
    }();
    return std::string_view(name.ptr, name.len) == KILN_HOOKS_SERVICE ? &hooks : nullptr;
}

// ---- the game's I/O ring ---------------------------------------------------------------------------------------------
struct RingApi {
    decltype(&::QueryIoRingCapabilities) query = nullptr;
    decltype(&::CreateIoRing) create = nullptr;
    decltype(&::SubmitIoRing) submit = nullptr;
    decltype(&::CloseIoRing) close = nullptr;
    decltype(&::PopIoRingCompletion) pop = nullptr;
    decltype(&::SetIoRingCompletionEvent) set_event = nullptr;
    decltype(&::BuildIoRingReadFile) read = nullptr;
    decltype(&::BuildIoRingRegisterFileHandles) files = nullptr;
    decltype(&::BuildIoRingRegisterBuffers) buffers = nullptr;
    std::string text;
    // As the game decides it (0xf65360): every function there, version 2, completion events, not emulated.
    bool load(std::string* why) {
        const HMODULE m = GetModuleHandleW(L"kernelbase.dll");
        const char* missing = nullptr;
        const auto get = [&](auto& fn, const char* name) {
            fn = m ? reinterpret_cast<std::remove_reference_t<decltype(fn)>>(reinterpret_cast<void*>(GetProcAddress(m, name))) : nullptr;
            if (!fn && !missing) missing = name;
        };
        get(query, "QueryIoRingCapabilities");
        get(create, "CreateIoRing");
        get(submit, "SubmitIoRing");
        get(close, "CloseIoRing");
        get(pop, "PopIoRingCompletion");
        get(set_event, "SetIoRingCompletionEvent");
        get(read, "BuildIoRingReadFile");
        get(files, "BuildIoRingRegisterFileHandles");
        get(buffers, "BuildIoRingRegisterBuffers");
        if (missing) return *why = std::string("this Windows has no ") + missing, false;
        IORING_CAPABILITIES c{};
        const HRESULT hr = query(&c);
        if (FAILED(hr)) return *why = fmt("QueryIoRingCapabilities failed (0x%08x)", static_cast<unsigned>(hr)), false;
        text = fmt("I/O ring version up to %d, queues up to %u and %u, features 0x%x", static_cast<int>(c.MaxVersion),
                   c.MaxSubmissionQueueSize, c.MaxCompletionQueueSize, static_cast<unsigned>(c.FeatureFlags));
        if (c.MaxVersion < IORING_VERSION_2) return *why = text + ": too old for the game", false;
        if (!(c.FeatureFlags & IORING_FEATURE_SET_COMPLETION_EVENT)) return *why = text + ": no completion event", false;
        if (c.FeatureFlags & IORING_FEATURE_UM_EMULATION) return *why = text + ": emulated, the game does not use it", false;
        return true;
    }
};
RingApi g_ring;

std::string ask_bypass(HANDLE h) {  // the game's own request, and what Windows said to it
    FS_BPIO_INPUT in{};
    in.Operation = FS_BPIO_OP_ENABLE;
    alignas(8) uint8_t raw[sizeof(FS_BPIO_OUTPUT)] = {};
    auto* out = reinterpret_cast<FS_BPIO_OUTPUT*>(raw);
    out->Operation = FS_BPIO_OP_ENABLE;
    DWORD got = 0;
    if (!DeviceIoControl(h, FSCTL_MANAGE_BYPASS_IO, &in, sizeof in, out, sizeof raw, &got, nullptr))
        return fmt("BypassIO not enabled (error %lu)", GetLastError());
    if (!out->Enable.OpStatus) return "BypassIO enabled";
    std::wstring who(out->Enable.FailingDriverName, std::min<size_t>(out->Enable.FailingDriverNameLen, 32));
    return fmt("BypassIO refused by %s (0x%08lx)", narrow(who).c_str(), out->Enable.OpStatus);
}

HANDLE open_as_game(const std::wstring& path, DWORD share) {
    return CreateFileW(path.c_str(), GENERIC_READ, share, nullptr, OPEN_EXISTING,
                       FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING | FILE_ATTRIBUTE_NORMAL, nullptr);
}

struct RingRun {
    Tally tally;
    std::atomic<uint64_t> deepest{0}, fresh{0};  // the most reads in flight at once; reads of blobs added since the start
    std::string bypass;
};

void ring_reader(const std::wstring& path, const Table& t, size_t early, const std::atomic<bool>& stop, uint8_t* mem, uint64_t seed, RingRun* run) {
    Tally& tally = run->tally;
    HANDLE file = open_as_game(path, FILE_SHARE_READ | FILE_SHARE_WRITE);
    if (file == INVALID_HANDLE_VALUE) return tally.wrong(fmt("the file does not open (error %lu)", GetLastError()));
    LARGE_INTEGER size{};
    if (!GetFileSizeEx(file, &size)) tally.wrong(fmt("no file size (error %lu)", GetLastError()));
    const std::string bypass = ask_bypass(file);
    {
        std::lock_guard lock(tally.mu);
        run->bypass = bypass;
    }
    HANDLE event = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    HIORING ring = nullptr;
    HRESULT hr = g_ring.create(IORING_VERSION_2, IORING_CREATE_FLAGS{}, kDepth * 2, kDepth * 4, &ring);
    IORING_BUFFER_INFO info[kDepth];
    for (UINT32 i = 0; i < kDepth; ++i) info[i] = {mem + i * kReadMax, static_cast<UINT32>(kReadMax)};
    if (SUCCEEDED(hr)) hr = g_ring.files(ring, 1, &file, 0);
    if (SUCCEEDED(hr)) hr = g_ring.buffers(ring, kDepth, info, 0);
    UINT32 sent = 0;
    if (SUCCEEDED(hr)) hr = g_ring.submit(ring, 2, 10'000, &sent);
    IORING_CQE cqe{};
    for (int i = 0; SUCCEEDED(hr) && i < 2; ++i) {
        hr = g_ring.pop(ring, &cqe);
        if (hr == S_FALSE) hr = E_PENDING;
        if (SUCCEEDED(hr)) hr = cqe.ResultCode;
    }
    if (SUCCEEDED(hr)) hr = g_ring.set_event(ring, event);
    if (FAILED(hr)) tally.wrong(fmt("the ring could not be set up (0x%08x)", static_cast<unsigned>(hr)));

    struct Slot {
        const Blob* blob;
        uint64_t at;
        UINT32 n;
        bool busy;
    } slot[kDepth] = {};
    Rng rng{seed};
    UINT32 busy = 0;
    bool broken = FAILED(hr);
    auto last = Clock::now();  // when a read last came back
    while (!broken && (busy || !stop.load())) {
        for (UINT32 i = 0; i < kDepth && !stop.load() && !broken; ++i) {
            if (slot[i].busy) continue;
            const Blob& b = t.pick(rng);
            const uint64_t sectors = disk::extent_span(b.size) / kSector, from = rng(sectors);
            const uint64_t n = std::min<uint64_t>(sectors - from, 1 + rng(kReadMax / kSector));
            slot[i] = {&b, from * kSector, static_cast<UINT32>(n * kSector), true};
            hr = g_ring.read(ring, IoRingHandleRefFromIndex(0), IoRingBufferRefFromIndexAndOffset(i, 0), slot[i].n, b.offset + slot[i].at, i,
                             IOSQE_FLAGS_NONE);
            if (FAILED(hr)) {
                tally.wrong(fmt("a read could not be queued (0x%08x)", static_cast<unsigned>(hr)));
                slot[i].busy = false;
                broken = true;
                break;
            }
            ++busy;
            if (static_cast<size_t>(&b - t.b.data()) >= early) ++run->fresh;
        }
        hr = g_ring.submit(ring, 0, 0, &sent);
        if (FAILED(hr)) {
            tally.wrong(fmt("SubmitIoRing failed (0x%08x)", static_cast<unsigned>(hr)));
            broken = true;
        }
        uint64_t deep = run->deepest.load();
        while (busy > deep && !run->deepest.compare_exchange_weak(deep, busy)) {}
        size_t popped = 0;
        while (busy && (hr = g_ring.pop(ring, &cqe)) == S_OK) {
            ++popped;
            Slot& s = slot[cqe.UserData % kDepth];
            const uint8_t* p = mem + (cqe.UserData % kDepth) * kReadMax;
            ++tally.n;
            tally.bytes += s.n;
            if (FAILED(cqe.ResultCode) || cqe.Information != s.n)
                tally.wrong(fmt("a read of %u bytes at %llu: result 0x%08x, %llu bytes", s.n, static_cast<unsigned long long>(s.blob->offset + s.at),
                                static_cast<unsigned>(cqe.ResultCode), static_cast<unsigned long long>(cqe.Information)));
            else if (const size_t w = first_wrong(s.blob->seed, s.blob->size, s.at, p, s.n); w != SIZE_MAX)
                tally.wrong(fmt("a wrong byte at %llu of a blob of %llu bytes", static_cast<unsigned long long>(s.at + w),
                                static_cast<unsigned long long>(s.blob->size)));
            s.busy = false;
            --busy;
        }
        if (popped || !busy) {
            last = Clock::now();
        } else if (!broken) {
            WaitForSingleObject(event, 100);  // then look again, whatever it says
            if (since(last) > 8) {
                tally.wrong(fmt("%u reads did not come back within 8 s", busy));
                broken = true;
            }
        }
    }
    if (ring) g_ring.close(ring);
    CloseHandle(event);
    CloseHandle(file);
}

// ---- Kiln's own readers: blob_read, before, during and after the admission -------------------------------------------
std::atomic<int> g_phase{0};  // 0 the copies are in memory, 1 the admission runs, 2 the bytes are in the file only
struct ReadRun {
    Tally tally;
    std::atomic<uint64_t> in_phase[3] = {};
    std::atomic<uint64_t> slowest_us{0};  // of a blob of the largest size, from the file, beside everything else
};
void blob_reader(const Table& t, const std::atomic<bool>& stop, uint8_t* buffer, size_t cap, uint64_t seed, ReadRun* run) {
    Rng rng{seed};
    while (!stop.load()) {
        const Blob& b = t.pick(rng);
        const int phase = g_phase.load();
        size_t n = 0;
        const auto t0 = Clock::now();
        const KilnResult r = op_blob_read(&b.hash, buffer, cap, &n);
        const auto us = static_cast<uint64_t>(since(t0) * 1e6);
        ++run->tally.n;
        ++run->in_phase[phase];
        run->tally.bytes += n;
        if (r != KILN_OK || n != b.size) run->tally.wrong(fmt("blob_read of %llu bytes: result %d, %zu bytes", static_cast<unsigned long long>(b.size), r, n));
        else if (const size_t w = first_wrong(b.seed, b.size, 0, buffer, n); w != SIZE_MAX) run->tally.wrong(fmt("blob_read: a wrong byte at %zu", w));
        uint64_t slow = run->slowest_us.load();
        while (phase == 2 && b.size == kBiggest && us > slow && !run->slowest_us.compare_exchange_weak(slow, us)) {}
    }
}

// ---- other programs at the file: how a virus scanner opens one -------------------------------------------------------
HANDLE open_as_scanner(const std::wstring& path) {
    return CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                       FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
}
void scan_by_reading(const std::wstring& path, const Table& t, const std::atomic<bool>& stop, Tally* tally) {
    std::vector<uint8_t> buffer(MiB);
    while (!stop.load()) {
        HANDLE h = open_as_scanner(path);
        if (h == INVALID_HANDLE_VALUE) return tally->wrong(fmt("the file does not open (error %lu)", GetLastError()));
        const size_t count = t.n.load(std::memory_order_acquire);
        for (size_t i = 0; i < count && !stop.load(); ++i) {
            const Blob& b = t.b[i];
            const uint64_t span = disk::extent_span(b.size);
            for (uint64_t at = 0; at < span && !stop.load(); at += buffer.size()) {
                LARGE_INTEGER to;
                to.QuadPart = static_cast<LONGLONG>(b.offset + at);
                const DWORD want = static_cast<DWORD>(std::min<uint64_t>(buffer.size(), span - at));
                DWORD got = 0;
                ++tally->n;
                if (!SetFilePointerEx(h, to, nullptr, FILE_BEGIN) || !ReadFile(h, buffer.data(), want, &got, nullptr) || got != want)
                    tally->wrong(fmt("a read at %lld: error %lu, %lu of %lu bytes", to.QuadPart, GetLastError(), got, want));
                else if (first_wrong(b.seed, b.size, at, buffer.data(), got) != SIZE_MAX) tally->wrong(fmt("wrong bytes at %lld", to.QuadPart));
                tally->bytes += got;
            }
        }
        CloseHandle(h);
    }
}
void scan_by_mapping(const std::wstring& path, const Table& t, const std::atomic<bool>& stop, Tally* tally) {
    while (!stop.load()) {
        HANDLE h = open_as_scanner(path);
        if (h == INVALID_HANDLE_VALUE) return tally->wrong(fmt("the file does not open (error %lu)", GetLastError()));
        const size_t count = t.n.load(std::memory_order_acquire);
        HANDLE map = CreateFileMappingW(h, nullptr, PAGE_READONLY, 0, 0, nullptr);
        const auto* view = map ? static_cast<const uint8_t*>(MapViewOfFile(map, FILE_MAP_READ, 0, 0, 0)) : nullptr;
        if (!view) tally->wrong(fmt("the file does not map (error %lu)", GetLastError()));
        for (size_t i = 0; view && i < count && !stop.load(); ++i) {
            const Blob& b = t.b[count - 1 - i];
            ++tally->n;
            const uint64_t span = std::min<uint64_t>(disk::extent_span(b.size), 2 * MiB);
            if (first_wrong(b.seed, b.size, 0, view + b.offset, static_cast<size_t>(span)) != SIZE_MAX) tally->wrong(fmt("wrong bytes at %llu", static_cast<unsigned long long>(b.offset)));
            tally->bytes += span;
        }
        if (view) UnmapViewOfFile(view);
        if (map) CloseHandle(map);
        CloseHandle(h);
        if (!view) return;
    }
}

// ---- one start -------------------------------------------------------------------------------------------------------
struct Memory {  // taken once, so that it does not move the numbers
    uint8_t* read[kReaders];
    uint8_t* ring[kRings];
};
struct Plan {
    std::string name;
    std::vector<uint64_t> sizes;
    double seconds;       // the ring and everything beside it
    uint64_t late_bytes;  // blobs added meanwhile
    bool full;            // the shared sound, the numbers, the scanners
};
constexpr KilnOwner kMod = 11, kOther = 12, kLate = 13;

KilnResult add(KilnOwner owner, uint64_t seed, uint64_t size, Blob* out) {
    const std::vector<uint8_t> v = bytes_of(seed, size);
    *out = {seed, size, 0, {}};
    return op_blob_add(owner, v.data(), v.size(), &out->hash);
}
double time_read(const Blob& b, uint8_t* buffer, bool* ok) {  // the middle one of five, in ms
    std::vector<double> ms;
    for (int i = 0; i < 5; ++i) {
        size_t n = 0;
        std::memset(buffer, 0, static_cast<size_t>(b.size));
        const auto t0 = Clock::now();
        const KilnResult r = op_blob_read(&b.hash, buffer, kBiggest, &n);
        ms.push_back(since(t0) * 1e3);
        if (r != KILN_OK || n != b.size || first_wrong(b.seed, b.size, 0, buffer, n) != SIZE_MAX) *ok = false;
    }
    std::sort(ms.begin(), ms.end());
    return ms[2];
}

bool one_start(const Plan& plan, uint64_t seed, const Memory& mem, bool ring_there) {
    const auto name = [&](const std::string& what) { return plan.name + ": " + what; };
    auto table = std::make_unique<Table>();
    Table& t = *table;
    g_phase = 0;
    g_admitted_bytes = 0;
    g_released_bytes = 0;
    g_release_line.clear();
    const uint64_t empty = private_bytes();
    uint64_t copies = 0;  // what Kiln keeps in memory
    bool added = true;
    for (size_t i = 0; i < plan.sizes.size(); ++i) {
        Blob b;
        added = add(kMod, seed + i * 977, plan.sizes[i], &b) == KILN_OK && added;
        t.add(b);
        copies += b.size;
    }
    Blob twice, own, shared;
    if (plan.full) {
        // One registered twice by its mod (kept once), and by another mod too (its own copy).
        added = add(kMod, t.b[1].seed, t.b[1].size, &twice) == KILN_OK && add(kOther, t.b[1].seed, t.b[1].size, &twice) == KILN_OK && added;
        copies += twice.size;
        // A sound: served under its own key and under the game's hash of its bytes, one copy.
        added = add(kMod, seed + 5'000'011, 3 * MiB + 77, &own) == KILN_OK && added;
        copies += own.size;
        std::string res(64, '\x5a');
        std::memcpy(&res[24], &own.hash, 16);
        KilnAssetKey k{};
        for (int i = 0; i < 16; ++i) k.guid[i] = static_cast<uint8_t>(0xa1 + i);
        k.type = kSoundType;
        added = op_resource_put(kMod, &k, res.data(), res.size(), KILN_ASSET_PUT_NEW) == KILN_OK && added;
        const std::vector<uint8_t> v = bytes_of(own.seed, own.size);
        const kvb::ContentHash real = kvb::content_hash(v.data(), v.size());
        shared = own;
        const HashK h{real.size, real.h0, real.h1, real.h2};
        std::memcpy(&shared.hash, &h, 16);
        t.add(own);
        t.add(shared);
        const uint64_t a = offset_of(own.hash), b = offset_of(shared.hash);
        check(added && a != UINT64_MAX && b != UINT64_MAX, name(fmt("%zu blobs registered, %.1f MiB with one registered twice and a shared sound",
                                                                     plan.sizes.size() + 1, mib(static_cast<double>(copies)))));
    }
    const uint64_t registered = private_bytes();
    bool timed = true;
    const double ram_ms = plan.full ? time_read(t.b[0], mem.read[0], &timed) : 0;

    ReadRun reads;
    std::atomic<bool> stop_reads{false}, stop{false};
    std::vector<std::thread> readers;
    for (size_t i = 0; i < kReaders; ++i)
        readers.emplace_back(blob_reader, std::cref(t), std::cref(stop_reads), mem.read[i], kBiggest, seed + 31 * i + 1, &reads);
    std::this_thread::sleep_for(std::chrono::milliseconds(plan.full ? 300 : 30));

    std::string why;
    disk::Container* const box = disk_container_open(&why);
    const auto t0 = Clock::now();
    g_phase = 1;
    const bool in = box && store_disk_admit(box, &why);
    const double admit_s = since(t0);
    g_phase = 2;
    const size_t early = t.n.load();
    bool listed = in;
    for (size_t i = 0; i < early; ++i)
        if ((t.b[i].offset = offset_of(t.b[i].hash)) == UINT64_MAX) listed = false;
    if (!in || !listed) {
        check(false, name("the content file takes every blob: " + (in ? std::string("one is not listed") : why)));
        stop_reads = true;
        for (auto& th : readers) th.join();
        return false;
    }
    const std::wstring path = widen(box->path());
    if (plan.full) {
        check(true, name(fmt("the content file took %.1f MiB in %.2f s, every piece read back and compared", mib(static_cast<double>(box->bytes())), admit_s)));
        check(t.b[early - 1].offset == t.b[early - 2].offset, name("the shared sound is in the file once, under both its hashes"));
        // The numbers: did memory really go down by what was freed?
        const double sum = static_cast<double>(copies), up = static_cast<double>(registered) - static_cast<double>(empty);
        const double at_admission = static_cast<double>(g_admitted_bytes.load()), after = static_cast<double>(g_released_bytes.load());
        say("  log:", g_release_line);
        say("NOTE", name(fmt("private bytes: %.1f MiB empty, %.1f registered, %.1f in the file, %.1f released", mib(static_cast<double>(empty)),
                             mib(static_cast<double>(registered)), mib(at_admission), mib(after))));
        check(!g_release_line.empty(), name("the copies are released"));
        if (!empty) {  // Wine
            skip(name("memory: this Windows does not say how much the process uses"));
        } else {
            check(up > 0.95 * sum && up < 1.10 * sum, name(fmt("registering %.1f MiB takes %.1f MiB of memory", mib(sum), mib(up))));
            check(at_admission > 0 && after > 0 && at_admission - after > 0.95 * sum && at_admission - after < 1.05 * sum,
                  name(fmt("the release gives %.1f MiB back to Windows, %.1f%% of the copies", mib(at_admission - after), 100 * (at_admission - after) / sum)));
            check(after - static_cast<double>(empty) < 0.05 * sum, name(fmt("%.1f MiB more than before the first blob remain", mib(after - static_cast<double>(empty)))));
        }
        // Without FILE_SHARE_WRITE, as the game asks: hooks.cpp has to add it.
        HANDLE bare = open_as_game(path, FILE_SHARE_READ);
        say("NOTE", name(bare == INVALID_HANDLE_VALUE ? fmt("the game's own request without Kiln's FILE_SHARE_WRITE is refused (error %lu), as expected", GetLastError())
                                                      : std::string("the game's own request would be let in even without Kiln's FILE_SHARE_WRITE")));
        if (bare != INVALID_HANDLE_VALUE) CloseHandle(bare);
        const bool deleted = DeleteFileW(path.c_str());
        check(!deleted, name(fmt("another start's sweep cannot delete the file in use (error %lu)", GetLastError())));
    }

    box->transition(disk::Queue::Opening);
    box->transition(disk::Queue::Live);
    RingRun ring;
    Tally scan, map;
    std::vector<std::thread> others;
    if (ring_there)
        for (size_t i = 0; i < kRings; ++i)
            others.emplace_back(ring_reader, path, std::cref(t), early, std::cref(stop), mem.ring[i], seed + 7001 * (i + 1), &ring);
    uint64_t late = 0, late_n = 0, refused = 0;
    double slowest_add = 0;
    const auto run0 = Clock::now();
    const size_t late_sizes[] = {4 * KiB + 1, 700 * KiB, 90 * KiB + 13, 8 * MiB, 17 * KiB, 2 * MiB + 5, 300 * KiB + 7, 5 * MiB};
    bool scanning = false;
    while (since(run0) < plan.seconds && since(g_start) < kDeadlineS - 8) {
        if (plan.full && !scanning && since(run0) > plan.seconds / 3) {  // the first third without them
            scanning = true;
            others.emplace_back(scan_by_reading, path, std::cref(t), std::cref(stop), &scan);
            others.emplace_back(scan_by_mapping, path, std::cref(t), std::cref(stop), &map);
        }
        if (static_cast<double>(late) < static_cast<double>(plan.late_bytes) * since(run0) / plan.seconds) {
            Blob b;
            const uint64_t size = late_sizes[late_n % std::size(late_sizes)];
            const std::vector<uint8_t> v = bytes_of(seed + 9'000'000 + late_n, size);
            b = {seed + 9'000'000 + late_n, size, 0, {}};
            const auto a0 = Clock::now();
            const KilnResult r = op_blob_add(kLate, v.data(), v.size(), &b.hash);
            slowest_add = std::max(slowest_add, since(a0));
            ++late_n;
            late += size;
            b.offset = offset_of(b.hash);
            if (r == KILN_OK && b.offset != UINT64_MAX) t.add(b);
            else ++refused;
        } else {
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
        }
    }
    const uint64_t end_private = private_bytes();
    stop = true;
    stop_reads = true;
    for (auto& th : others) th.join();
    for (auto& th : readers) th.join();

    if (ring_there) {
        const bool deep = ring.deepest.load() >= kDepth / 2;
        check(ring.tally.bad == 0 && ring.tally.n > 100 && deep && ring.fresh > 0,
              name(fmt("the I/O ring on %zu threads, up to %llu reads in flight each, %llu of blobs added meanwhile: ", kRings,
                       static_cast<unsigned long long>(ring.deepest.load()), static_cast<unsigned long long>(ring.fresh.load())) + ring.tally.text()));
        if (plan.full) say("NOTE", name(ring.bypass));
    }
    check(reads.tally.bad == 0 && reads.in_phase[0] > 0 && reads.in_phase[1] > 0 && reads.in_phase[2] > 0,
          name(fmt("blob_read on %zu threads, %llu before, %llu during and %llu after the admission: ", kReaders,
                   static_cast<unsigned long long>(reads.in_phase[0].load()), static_cast<unsigned long long>(reads.in_phase[1].load()),
                   static_cast<unsigned long long>(reads.in_phase[2].load())) + reads.tally.text()));
    check(refused == 0 && late_n > 0 && box->failures() == 0,
          name(fmt("%llu more blobs, %.1f MiB, added beside the reads, %llu refused; the slowest took %.0f ms", static_cast<unsigned long long>(late_n),
                   mib(static_cast<double>(late)), static_cast<unsigned long long>(refused), slowest_add * 1e3)));
    if (plan.full) {
        check(scan.bad == 0 && scan.n > 0, name("a second program reads the file as a virus scanner opens it: " + scan.text()));
        check(map.bad == 0 && map.n > 0, name("a second program maps the file: " + map.text()));
        const double more = static_cast<double>(end_private) - static_cast<double>(g_released_bytes.load());
        if (end_private)
            check(more < 0.25 * static_cast<double>(late) + 12 * static_cast<double>(MiB),
                  name(fmt("the later blobs leave no copies: %.1f MiB more in use for %.1f MiB added", mib(more), mib(static_cast<double>(late)))));
        const double file_ms = time_read(t.b[0], mem.read[0], &timed);
        check(timed && t.b[0].size == kBiggest,
              name(fmt("blob_read of 40 MiB: %.0f ms from memory before, %.0f ms from the file, %.0f ms at worst beside everything else", ram_ms, file_ms,
                       static_cast<double>(reads.slowest_us.load()) / 1e3)));
    }
    // The end of this start: every registration goes, then the file.
    for (size_t i = 0; i < t.n.load(); ++i)
        for (KilnOwner o : {kMod, kOther, kLate}) op_blob_remove(o, &t.b[i].hash);
    disk::active().store(nullptr);
    delete box;
    if (!DeleteFileW(path.c_str())) say("NOTE", name(fmt("the content file could not be deleted at once (error %lu)", GetLastError())));
    return true;
}

LONG WINAPI crashed(EXCEPTION_POINTERS* e) {
    const auto at = static_cast<const char*>(e->ExceptionRecord->ExceptionAddress) - reinterpret_cast<const char*>(GetModuleHandleW(nullptr));
    std::printf("FAIL the program crashed: exception 0x%08lx at exe+0x%llx\n", e->ExceptionRecord->ExceptionCode, static_cast<unsigned long long>(at));
    std::fflush(stdout);
    TerminateProcess(GetCurrentProcess(), 2);
    return EXCEPTION_EXECUTE_HANDLER;
}

void system_line() {
    const HMODULE nt = GetModuleHandleW(L"ntdll.dll");
    OSVERSIONINFOW v{};
    v.dwOSVersionInfoSize = sizeof v;
    using RtlGetVersionFn = LONG(WINAPI*)(OSVERSIONINFOW*);
    if (const auto fn = reinterpret_cast<RtlGetVersionFn>(reinterpret_cast<void*>(GetProcAddress(nt, "RtlGetVersion")))) fn(&v);
    wchar_t root[MAX_PATH] = {}, fs[MAX_PATH] = {};
    GetVolumePathNameW(widen(g_root).c_str(), root, MAX_PATH);
    GetVolumeInformationW(root, nullptr, 0, nullptr, nullptr, nullptr, fs, MAX_PATH);
    say("NOTE", fmt("Windows %lu.%lu.%lu%s, %u threads, the folder is on %s", v.dwMajorVersion, v.dwMinorVersion, v.dwBuildNumber,
                    GetProcAddress(nt, "wine_get_version") ? " (Wine)" : "", std::thread::hardware_concurrency(), narrow(fs).c_str()));
}
}  // namespace

int main(int argc, char** argv) {
    const bool no_ring_ok = argc > 1 && std::string_view(argv[1]) == "--no-ring-ok";
    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOGPFAULTERRORBOX | SEM_NOOPENFILEERRORBOX);
    SetUnhandledExceptionFilter(crashed);
    std::thread([] {
        std::this_thread::sleep_for(std::chrono::seconds(kDeadlineS));
        std::printf("FAIL the program did not end within %d s\n", kDeadlineS);
        std::fflush(stdout);
        TerminateProcess(GetCurrentProcess(), 3);
    }).detach();

    wchar_t temp[MAX_PATH + 1] = {};
    if (!GetTempPathW(MAX_PATH, temp)) return check(false, "no %TEMP%"), 1;
    const std::wstring root = std::wstring(temp) + L"kiln-content-test-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64());
    ULARGE_INTEGER room{};
    if (!CreateDirectoryW(root.c_str(), nullptr) || !CreateDirectoryW((root + L"\\assets").c_str(), nullptr) ||
        !GetDiskFreeSpaceExW(root.c_str(), &room, nullptr, nullptr) || room.QuadPart < 2048 * MiB) {
        check(false, fmt("a folder of its own under %%TEMP%% with 2 GiB free (error %lu)", GetLastError()));
        RemoveDirectoryW((root + L"\\assets").c_str());
        RemoveDirectoryW(root.c_str());
        return 1;
    }
    g_root = narrow(root);
    system_line();

    KilnApi api{};
    api.log = log_line;
    api.service = fake_service;
    api.path = path_of;
    g_api = &api;
    g_self = 1;
    g_client = true;
    g_S = 1;
    on_resource_system_ready(1);

    {  // the comparison itself can fail
        std::vector<uint8_t> v = bytes_of(42, 10'001);
        v.resize(16 * KiB);
        const bool same = first_wrong(42, 10'001, 0, v.data(), v.size()) == SIZE_MAX;
        v[10'000] ^= 1;
        const bool last = first_wrong(42, 10'001, 0, v.data(), v.size()) == 10'000;
        v[10'000] ^= 1;
        v[10'001] = 1;
        check(same && last && first_wrong(42, 10'001, 0, v.data(), v.size()) == 10'000, "control: one changed byte is found, in a blob and in its padding");
    }

    // Two content files of earlier starts: one still open as Kiln opens its own, one left behind.
    const std::wstring held = root + L"\\assets\\" + widen(disk::file_name(4242, 0x1234)), left = root + L"\\assets\\" + widen(disk::file_name(4243, 0x5678));
    const auto make = [](const std::wstring& p) {
        return CreateFileW(p.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH, nullptr);
    };
    HANDLE old = make(held);
    HANDLE gone = make(left);
    const bool made = old != INVALID_HANDLE_VALUE && gone != INVALID_HANDLE_VALUE;
    if (gone != INVALID_HANDLE_VALUE) CloseHandle(gone);
    disk_report_capability();
    check(made && GetFileAttributesW(held.c_str()) != INVALID_FILE_ATTRIBUTES && GetFileAttributesW(left.c_str()) == INVALID_FILE_ATTRIBUTES,
          "an earlier start's content file that is still open stays, one that is not is deleted");

    std::string why;
    const bool ring_there = g_ring.load(&why);
    if (ring_there) say("NOTE", g_ring.text);
    else skip("the I/O ring: " + why + ". The game would not use one here either, so its reads were not tried");

    Memory mem{};
    bool memory = true;
    for (auto& p : mem.read) memory = (p = static_cast<uint8_t*>(VirtualAlloc(nullptr, kBiggest, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))) != nullptr && memory;
    for (auto& p : mem.ring) memory = (p = static_cast<uint8_t*>(VirtualAlloc(nullptr, kDepth * kReadMax, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE))) != nullptr && memory;
    if (!memory) check(false, "memory for the readers");

    // About 400 MiB, a few KB to 40 MiB, odd lengths; the largest first, for the timing.
    Plan big{"start", {kBiggest, 5 * MiB + 3, kBiggest, kBiggest - 1}, 12, 100 * MiB, true};
    const auto more = [&](size_t n, uint64_t size) {
        for (size_t i = 0; i < n; ++i) big.sizes.push_back(size + i * 1237 + i % 7);
    };
    more(5, 18 * MiB);
    more(10, 8 * MiB);
    more(40, 1300 * KiB);
    more(120, 150 * KiB);
    more(200, 3 * KiB);
    big.sizes.push_back(16 * KiB);
    big.sizes.push_back(1);
    if (memory && one_start(big, 0x1000, mem, ring_there)) {
        // Then the admission and the release again and again, short and small: that is where a copy goes while it is read.
        for (int i = 0; i < 6 && since(g_start) < 38; ++i) {
            Plan small{"short start " + std::to_string(i + 1), {}, 0.7, 6 * MiB, false};
            for (int j = 0; j < 40; ++j) small.sizes.push_back((j % 5 == 0 ? 3 * MiB : j % 5 == 1 ? 700 * KiB : 20 * KiB) + static_cast<uint64_t>(j) * 311 + static_cast<uint64_t>(i));
            if (!one_start(small, 0x100000 + static_cast<uint64_t>(i) * 0x10000, mem, ring_there)) break;
        }
    }

    if (old != INVALID_HANDLE_VALUE) CloseHandle(old);
    DeleteFileW(held.c_str());
    bool clean = false;
    for (int i = 0; i < 30 && !clean; ++i) {  // a scanner may hold a deleted file for a moment
        if (i) std::this_thread::sleep_for(std::chrono::milliseconds(100));
        RemoveDirectoryW((root + L"\\assets").c_str());
        RemoveDirectoryW(root.c_str());
        clean = GetFileAttributesW(root.c_str()) == INVALID_FILE_ATTRIBUTES;
    }
    check(clean, "nothing is left behind");
    const int rc = g_fail ? 1 : g_skip && !no_ring_ok ? 4 : 0;
    std::printf("%d passed, %d failed, %d skipped in %.0f s\n", g_pass, g_fail, g_skip, since(g_start));
    std::fflush(stdout);
    TerminateProcess(GetCurrentProcess(), static_cast<UINT>(rc));  // the watchdog and the store's threads end here
}
