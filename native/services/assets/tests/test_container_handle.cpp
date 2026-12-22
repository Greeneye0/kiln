// SPDX-License-Identifier: MIT
// mel-1211b (2026-12-11): which handle kiln.assets answers as its container. The production IAT hooks from hooks.cpp
// (container_handle.inc, cut out by run.sh: hk_CreateFileW, hk_CreateIoCompletionPort, hk_CloseHandle, hk_ReadFile and
// what they use) run over a fake KERNEL32 that hands out handle values the way the player's log shows (client 27234833):
// the game opens Kiln's container once (flags 0x2000080) and closes it, the queue's completion port gets that value back,
// then the game opens it again (0x60000080) and joins it to the port. Only the handle that joined is answered, and a
// handle the game closes is forgotten, so a later file that gets the same value reads its own bytes.
// 0.2.0-dev.33.13: Ultimate ASI Loader writing Windows' own CreateFileW back over Kiln's hook (the game then opens Kiln's
// container past Kiln), and Kiln's hook put back by the slot check (iat_reassert.h, as reassert_content_imports does).
#include "../container_disk.h"
#include "../iat_reassert.h"
#include <algorithm>
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <cwctype>
#include <deque>
#include <iostream>
#include <mutex>
#include <map>
#include <string>
#include <thread>
#include <vector>

using HANDLE = void*;
using LPCWSTR = const wchar_t*;
using DWORD = uint32_t;
using BOOL = int;
using LPVOID = void*;
using LPDWORD = DWORD*;
using ULONG_PTR = uintptr_t;
using LPSECURITY_ATTRIBUTES = void*;
struct OVERLAPPED {
    ULONG_PTR Internal;
    ULONG_PTR InternalHigh;
    DWORD Offset;
    DWORD OffsetHigh;
    HANDLE hEvent;
};
using LPOVERLAPPED = OVERLAPPED*;
#define WINAPI
#define TRUE 1
#define FALSE 0
#define __declspec(x)
#undef __try
#define __try if (true)
#define __except(x) else
#define EXCEPTION_EXECUTE_HANDLER 1
static HANDLE const INVALID_HANDLE_VALUE = reinterpret_cast<HANDLE>(~uintptr_t{0});
constexpr DWORD ERROR_INVALID_USER_BUFFER = 1784;
constexpr DWORD GENERIC_READ = 0x80000000, FILE_FLAG_OVERLAPPED = 0x40000000, OPEN_EXISTING = 3;
constexpr DWORD FILE_SHARE_WRITE = 0x2, FILE_FLAG_NO_BUFFERING = 0x20000000;

namespace {
HANDLE H(uintptr_t v) { return reinterpret_cast<HANDLE>(v); }
DWORD last_error = 0;
std::vector<std::string> logged;
std::deque<HANDLE> next_handles;            // the values the fake CreateFileW / CreateIoCompletionPort hand out, in order
std::vector<HANDLE> real_reads, real_closes;  // what reached the fake imports
std::vector<DWORD> real_shares;               // the share mode each open reached the fake import with
struct Packet {
    HANDLE port;
    DWORD n;
    ULONG_PTR key;
    OVERLAPPED* ov;
};
std::vector<Packet> posted;
HANDLE next() {
    HANDLE h = next_handles.front();
    next_handles.pop_front();
    return h;
}
}  // namespace

void SetLastError(DWORD e) { last_error = e; }
BOOL PostQueuedCompletionStatus(HANDLE port, DWORD n, ULONG_PTR key, OVERLAPPED* ov) {
    posted.push_back({port, n, key, ov});
    return TRUE;
}
BOOL SetEvent(HANDLE) { return TRUE; }

namespace ka {
void log_line(const char* fmt, ...) {
    char b[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    logged.emplace_back(b);
}
#define LOGI(...) ::ka::log_line(__VA_ARGS__)

struct ReadGuard {
    static inline unsigned readers = 0, visits = 0;
    ReadGuard() { ++readers; ++visits; }
    ~ReadGuard() { --readers; }
};
struct SoundNote {  // assets.h's, as far as the read path goes
    std::vector<uint64_t> answered;
};
void sound_note_read(SoundNote& note, uint64_t bytes) { note.answered.push_back(bytes); }
struct Extent {
    uint64_t offset;
    uint64_t size;
    const uint8_t* data;
    SoundNote* note = nullptr;
};
struct ContentSnap {
    std::vector<Extent> extents;
};
std::atomic<const ContentSnap*> g_content{nullptr};
std::atomic<uint16_t> g_container_index{0xFFFF};
std::mutex g_queue_mu;
thread_local bool g_disk_admitting = false;
void disk_report_queue() {}
std::wstring g_container_path = L"C:\\Game\\kiln\\data\\assets\\kiln-content.dat";

HANDLE WINAPI fake_CreateFileW(LPCWSTR, DWORD, DWORD share, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE) {
    real_shares.push_back(share);
    return next();
}
HANDLE WINAPI fake_CreateIoCompletionPort(HANDLE file, HANDLE port, ULONG_PTR, DWORD) {
    return file == INVALID_HANDLE_VALUE ? next() : port;
}
BOOL WINAPI fake_ReadFile(HANDLE h, LPVOID buf, DWORD n, LPDWORD, LPOVERLAPPED) {
    real_reads.push_back(h);
    std::memset(buf, 0xAB, n);  // the file's own bytes
    return TRUE;
}
BOOL WINAPI fake_CloseHandle(HANDLE h) {
    real_closes.push_back(h);
    return TRUE;
}
HANDLE(WINAPI* g_CreateFileW)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE) = &fake_CreateFileW;
HANDLE(WINAPI* g_CreateIoCompletionPort)(HANDLE, HANDLE, ULONG_PTR, DWORD) = &fake_CreateIoCompletionPort;
BOOL(WINAPI* g_ReadFile)(HANDLE, LPVOID, DWORD, LPDWORD, LPOVERLAPPED) = &fake_ReadFile;
BOOL(WINAPI* g_CloseHandle)(HANDLE) = &fake_CloseHandle;
std::atomic<HANDLE> g_file{nullptr};
std::atomic<HANDLE> g_port{nullptr};
std::atomic<ULONG_PTR> g_port_key{0};
std::atomic<uint64_t> g_reads{0}, g_read_bytes{0}, g_read_misses{0};

#include "container_handle.inc"
}  // namespace ka

// Ultimate ASI Loader's own CreateFileW hook (it calls on to Windows' own function): in the game's slot before Kiln's at
// boot, so Kiln's hook called on through it. And a DLL that hooked after Kiln: it calls on to Kiln's hook.
static int ual_calls = 0, late_calls = 0;
static HANDLE WINAPI ual_CreateFileW(LPCWSTR n, DWORD a, DWORD s, LPSECURITY_ATTRIBUTES sa, DWORD d, DWORD f, HANDLE t) {
    ++ual_calls;
    return ka::fake_CreateFileW(n, a, s, sa, d, f, t);
}
static HANDLE WINAPI late_CreateFileW(LPCWSTR n, DWORD a, DWORD s, LPSECURITY_ATTRIBUTES sa, DWORD d, DWORD f, HANDLE t) {
    ++late_calls;
    return ka::hk_CreateFileW(n, a, s, sa, d, f, t);
}

static int failures = 0;
static void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    if (!ok) ++failures;
}

static const wchar_t* kKiln = L"C:/Game/kiln/data/assets/KILN-content.dat";  // the game's spelling: other case, forward slashes
static const wchar_t* kGame = L"C:\\Game\\enshrouded_000.dat";
static const wchar_t* kSave = L"C:\\Users\\p\\Saved Games\\Enshrouded\\3ad85aea_1";

// A read the way the game's IOCP worker issues it (no bytes-read pointer, the command's OVERLAPPED).
static bool read(HANDLE h, uint64_t off, uint8_t* buf, DWORD n, OVERLAPPED* ov) {
    std::memset(ov, 0, sizeof *ov);
    ov->Offset = static_cast<DWORD>(off);
    ov->OffsetHigh = static_cast<DWORD>(off >> 32);
    return ka::hk_ReadFile(h, buf, n, nullptr, ov) == TRUE;
}

int main() {
    static const uint8_t blob[8] = {1, 2, 3, 4, 5, 6, 7, 8};
    static const ka::ContentSnap snap{{{4096, sizeof blob, blob}}};
    ka::g_content.store(&snap);
    uint8_t buf[16];
    OVERLAPPED ov{};

    // 1. The game's first open of Kiln's container (client 27234833: handle 0x1584, flags 0x2000080) is never answered.
    next_handles = {H(0x1584)};
    HANDLE first = ka::hk_CreateFileW(kKiln, 0x80000000u, 1, nullptr, 3, 0x2000080, nullptr);
    check(first == H(0x1584) && ka::g_file.load() == nullptr && logged.size() == 1 &&
              logged[0].find("opened Kiln's container") != std::string::npos,
          "container.open: an open of the path is said in kiln.log, and is not Kiln's container yet");
    check(read(first, 0, buf, sizeof buf, &ov) && real_reads.size() == 1 && real_reads[0] == first && posted.empty() && buf[0] == 0xAB,
          "container.open: a read of a handle that never joined the port is the file's own (before: Kiln answered it)");
    ka::hk_CloseHandle(first);
    check(real_closes.size() == 1 && real_closes[0] == first, "container.close: the close reaches the import");

    // 2. The queue's completion port gets the value back (the log: "joined the IO completion port 0000000000001584").
    next_handles = {H(0x1584)};
    HANDLE port = ka::hk_CreateIoCompletionPort(INVALID_HANDLE_VALUE, nullptr, 0, 0);
    check(port == H(0x1584) && ka::g_file.load() == nullptr && ka::g_port.load() == nullptr,
          "container.port: the new port with the closed handle's value is not Kiln's container");

    // 3. A game container joins with its index: passed through.
    next_handles = {H(0x2000)};
    HANDLE game = ka::hk_CreateFileW(kGame, 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    ka::hk_CreateIoCompletionPort(game, port, 0, 0);
    check(ka::g_file.load() == nullptr && ka::g_port.load() == nullptr, "container.join: a game container that joins is not Kiln's");

    // 4. Kiln's container (#56 after 56 game containers) opens overlapped and joins: from now on it is answered.
    next_handles = {H(0x164C)};
    HANDLE kiln = ka::hk_CreateFileW(kKiln, 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    check(ka::hk_CreateIoCompletionPort(kiln, port, 56, 0) == port && ka::g_file.load() == kiln && ka::g_port.load() == port &&
              ka::g_port_key.load() == 56 && logged.back().find("joined the IO completion port") != std::string::npos,
          "container.join: Kiln's container that joins the port is answered (port and key kept)");
    real_reads.clear();
    std::memset(buf, 0xEE, sizeof buf);
    check(read(kiln, 4096 - 4, buf, sizeof buf, &ov) && real_reads.empty(), "container.read: a read of the joined handle is Kiln's");
    check(ka::ReadGuard::visits && !ka::ReadGuard::readers, "container.read: the IOCP read released its snapshot");
    const uint8_t want[16] = {0, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0};
    check(std::memcmp(buf, want, sizeof want) == 0 && ov.Internal == 0 && ov.InternalHigh == sizeof buf,
          "container.read: the bytes at the offset the OVERLAPPED names, zeros around them");
    check(posted.size() == 1 && posted[0].port == port && posted[0].key == 56 && posted[0].ov == &ov && posted[0].n == sizeof buf,
          "container.read: one completion on the queue's port with the container's key and the game's OVERLAPPED");
    check(read(game, 0, buf, sizeof buf, &ov) && real_reads.size() == 1 && real_reads[0] == game && posted.size() == 1,
          "container.read: a game container's read reaches the import");

    // A streamed sound's blob (2026-12-22): the read that covers it is told to its note, with the bytes answered of it.
    static ka::SoundNote note;
    static const ka::ContentSnap with_sound{{{4096, sizeof blob, blob}, {32768, sizeof blob, blob, &note}}};
    ka::g_content.store(&with_sound);
    OVERLAPPED sound_ov{};
    const auto posted_was = posted;
    const auto reads_was = real_reads;
    check(read(kiln, 4096, buf, sizeof buf, &sound_ov) && note.answered.empty() && read(game, 32768, buf, sizeof buf, &sound_ov) &&
              note.answered.empty(),
          "container.sound: another blob's read and a game container's say nothing of the sound");
    check(read(kiln, 32768, buf, sizeof buf, &sound_ov) && note.answered == std::vector<uint64_t>{sizeof blob} && buf[0] == 1,
          "container.sound: a read of the sound's blob tells its note the bytes answered");
    ka::g_content.store(&snap);
    posted = posted_was;
    real_reads = reads_was;

    // 5. The game closes Kiln's container; a later file that gets the same value reads its own bytes.
    ka::hk_CloseHandle(kiln);
    check(ka::g_file.load() == nullptr && logged.back().find("closed Kiln's container") != std::string::npos &&
              real_closes.back() == kiln,
          "container.close: a closed container handle is forgotten before the import closes it");
    next_handles = {H(0x164C)};
    HANDLE save = ka::hk_CreateFileW(kSave, 0x80000000u, 1, nullptr, 3, 0x80, nullptr);
    real_reads.clear();
    check(save == kiln && read(save, 0, buf, sizeof buf, &ov) && real_reads.size() == 1 && buf[0] == 0xAB && posted.size() == 1,
          "container.reuse: a later file with the closed container's value reads its own bytes (before: Kiln's zeros + a packet)");

    // 6. A closed candidate's value that another file gets and joins to a port is not adopted.
    next_handles = {H(0x3000)};
    HANDLE cand = ka::hk_CreateFileW(kKiln, 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    ka::hk_CloseHandle(cand);
    next_handles = {H(0x3000)};
    HANDLE other = ka::hk_CreateFileW(kGame, 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    ka::hk_CreateIoCompletionPort(other, port, 7, 0);
    check(other == cand && ka::g_file.load() == nullptr, "container.reuse: a closed open's value joined by another file is not Kiln's");

    // 7. The port closing forgets it; a null or invalid handle closes as before.
    ka::g_port.store(port);
    ka::hk_CloseHandle(port);
    check(ka::g_port.load() == nullptr, "container.close: a closed port is forgotten");
    const size_t closes = real_closes.size();
    ka::hk_CloseHandle(nullptr);
    ka::hk_CloseHandle(INVALID_HANDLE_VALUE);
    check(real_closes.size() == closes + 2, "container.close: null and INVALID_HANDLE_VALUE reach the import");

    // 8. dev.33 assets.disk_container: the game's ring open of Kiln's disk file (GENERIC_READ, FILE_SHARE_READ,
    //    NO_BUFFERING | OVERLAPPED: client 27234833 0xf64d5b) also shares writing, so Kiln's own write handle and the game's
    //    coexist; only that path; its reads are the file's own (never answered by Kiln); its close is forgotten.
    real_shares.clear();
    next_handles = {H(0x4000)};
    HANDLE before = ka::hk_CreateFileW(L"C:\\Game\\kiln\\data\\assets\\kiln-content-7-a.dat", 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    check(before == H(0x4000) && real_shares.back() == 1 && ka::g_disk_open.load() == nullptr,
          "disk.share: before the decision took the disk file its path opens as the game asked");
    ka::hk_CloseHandle(before);
    ka::g_disk_path = L"C:\\Game\\kiln\\data\\assets\\kiln-content-7-a.dat";
    ka::g_disk_on.store(true);
    next_handles = {H(0x4080)};
    HANDLE early = ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING, nullptr);
    check(!ka::g_disk_open.load(), "disk.open: an unrelated overlapped read before queue creation is ignored");
    ka::hk_CloseHandle(early);
    ka::disk::Container file(nullptr, "test");
    ka::disk::active().store(&file);
    ka::g_disk_admitting = true;
    next_handles = {H(0x4070)};
    HANDLE stale = ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING, nullptr);
    check(!ka::g_disk_open.load(), "disk.open: an open outside the opening state is ignored");
    ka::hk_CloseHandle(stale);
    file.transition(ka::disk::Queue::Opening);
    next_handles = {H(0x4081)};
    std::thread unrelated([] {
        ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, OPEN_EXISTING, 0x60000080, nullptr);
    });
    unrelated.join();
    check(!ka::g_disk_open.load(), "disk.open: another thread cannot supply the queue's handle");
    ka::hk_CloseHandle(H(0x4081));
    next_handles = {H(0x4090)};
    HANDLE probe = ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, 3, 0x2000080, nullptr);
    check(!ka::g_disk_open.load(), "disk.open: an initial probe is not the queue's read handle");
    ka::hk_CloseHandle(probe);
    next_handles = {H(0x4091)};
    HANDLE buffered = ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, 3, FILE_FLAG_OVERLAPPED, nullptr);
    check(!ka::g_disk_open.load(), "disk.open: a buffered read cannot qualify the unbuffered queue");
    ka::hk_CloseHandle(buffered);
    next_handles = {H(0x4100)};
    HANDLE disk = ka::hk_CreateFileW(L"c:/game/kiln/data/assets/KILN-CONTENT-7-a.dat", 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    check(disk == H(0x4100) && real_shares.back() == (1u | FILE_SHARE_WRITE) && ka::g_disk_open.load() == disk,
          "disk.share: the game's open of Kiln's disk file shares writing too (Kiln's handle writes it)");
    ka::g_disk_admitting = false;
    next_handles = {H(0x4110)};
    HANDLE late = ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, OPEN_EXISTING, FILE_FLAG_OVERLAPPED | FILE_FLAG_NO_BUFFERING, nullptr);
    ka::hk_CloseHandle(late);
    check(ka::g_disk_open.load() == disk, "disk.open: an unrelated later open and close cannot replace the queue handle");
    next_handles = {H(0x4200)};
    HANDLE g2 = ka::hk_CreateFileW(kGame, 0x80000000u, 1, nullptr, 3, 0x60000080, nullptr);
    check(g2 == H(0x4200) && real_shares.back() == 1u, "disk.share: a game container still opens sharing reading only");
    real_reads.clear();
    const auto visits = ka::ReadGuard::visits;
    check(read(disk, 0, buf, sizeof buf, &ov) && real_reads.size() == 1 && real_reads[0] == disk && buf[0] == 0xAB,
          "disk.read: a read of the disk file is the file's own (Kiln never answers it)");
    check(ka::ReadGuard::visits == visits, "disk.read: the file read bypassed the in-memory snapshot");
    file.transition(ka::disk::Queue::Live);
    ka::g_container_index = 2;
    ka::hk_CloseHandle(disk);
    check(file.queue() == ka::disk::Queue::Closed && ka::g_container_index == 0xFFFF, "disk.close: retire the map index and capability");
    check(ka::g_disk_open.load() == nullptr, "disk.close: the game's close of the disk file is forgotten");
    ka::disk::Container duplicate(nullptr, "test");
    ka::disk::active().store(&duplicate);
    duplicate.transition(ka::disk::Queue::Opening);
    ka::g_disk_admitting = true;
    next_handles = {H(0x4300), H(0x4301)};
    for (int i = 0; i < 2; ++i)
        ka::hk_CreateFileW(ka::g_disk_path.c_str(), GENERIC_READ, 1, nullptr, OPEN_EXISTING, 0x60000080, nullptr);
    check(duplicate.queue() == ka::disk::Queue::Ambiguous && !ka::g_disk_open.load(),
          "disk.open: two qualifying readers cannot identify a single queue handle");
    ka::disk::active().store(nullptr);
    ka::g_disk_admitting = false;

    // 9. 0.2.0-dev.33.13, Ultimate ASI Loader loaded before Kiln: at boot its CreateFileW hook was in the game's import slot,
    //    so Kiln's hook calls on through it (install_content_hooks keeps what the slot held). Later UAL writes back what it
    //    saved there, Windows' own function, over Kiln's hook: the game opens Kiln's container past Kiln, the open never
    //    becomes Kiln's, and its reads are the empty file's (mods' models invisible). The slot check before the queue puts
    //    Kiln's hook back, calling on through Windows' own function: the next open, its port join and its reads are Kiln's.
    {
        using CreateFileWFn = HANDLE(WINAPI*)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);
        ka::g_disk_on.store(false);
        ka::g_file.store(nullptr);
        ka::g_port.store(nullptr);
        // the game exe's import slots, as the game calls them (CreateIoCompletionPort and ReadFile stay Kiln's)
        CreateFileWFn iat_CreateFileW = &ka::hk_CreateFileW;
        auto* const iat_port = &ka::hk_CreateIoCompletionPort;
        ka::g_CreateFileW = &ual_CreateFileW;  // Kiln's `next` from boot: what the slot held before Kiln's hook
        next_handles = {H(0x5100)};
        HANDLE port2 = iat_port(INVALID_HANDLE_VALUE, nullptr, 0, 0);
        iat_CreateFileW = &ka::fake_CreateFileW;  // UAL puts Windows' own function back
        const uint32_t opens = ka::g_container_opens.load();
        next_handles = {H(0x5000)};
        HANDLE missed = iat_CreateFileW(kKiln, GENERIC_READ, 1, nullptr, OPEN_EXISTING, 0x60000080, nullptr);
        iat_port(missed, port2, 57, 0);
        real_reads.clear();
        posted.clear();
        check(missed == H(0x5000) && ka::g_container_opens.load() == opens && ka::g_file.load() == nullptr && ka::g_port.load() == nullptr,
              "ual.put_back: the game opens Kiln's container past Kiln's hook: Kiln never sees it, its port join is not Kiln's");
        check(read(missed, 4096, buf, 8, &ov) && real_reads.size() == 1 && buf[0] == 0xAB && posted.empty(),
              "ual.put_back: its reads are the empty file's (before this fix: mods' models invisible)");
        ka::hk_CloseHandle(missed);

        // the slot check before the queue (reassert_content_imports): Windows' own function in the slot is put back
        const ka::SlotResult r = ka::reassert_slot(reinterpret_cast<const void*>(iat_CreateFileW), &ka::hk_CreateFileW,
                                                   &ka::fake_CreateFileW, &ka::g_CreateFileW, [&](void* v) {
                                                       iat_CreateFileW = reinterpret_cast<CreateFileWFn>(v);
                                                       return true;
                                                   });
        check(r.state == ka::SlotState::PutBack && r.written && iat_CreateFileW == &ka::hk_CreateFileW &&
                  ka::g_CreateFileW == &ka::fake_CreateFileW,
              "ual.rehook: Kiln's hook back in the slot, calling on through Windows' own function (not UAL's stale hook)");
        check(ka::check_slot(reinterpret_cast<const void*>(iat_port), reinterpret_cast<const void*>(&ka::hk_CreateIoCompletionPort),
                             reinterpret_cast<const void*>(&ka::fake_CreateIoCompletionPort)) == ka::SlotState::Ours,
              "ual.rehook: a slot that is still Kiln's is left as it is");

        const int ual_before = ual_calls;
        next_handles = {H(0x5200)};
        HANDLE kiln2 = iat_CreateFileW(kKiln, GENERIC_READ, 1, nullptr, OPEN_EXISTING, 0x60000080, nullptr);
        check(kiln2 == H(0x5200) && ka::g_container_opens.load() == opens + 1 && ual_calls == ual_before,
              "ual.rehook: the next open is Kiln's again (counted), through Windows' own function");
        check(iat_port(kiln2, port2, 57, 0) == port2 && ka::g_file.load() == kiln2 && ka::g_port.load() == port2 &&
                  ka::g_port_key.load() == 57,
              "ual.rehook: it joins the completion port: Kiln's container");
        real_reads.clear();
        posted.clear();
        std::memset(buf, 0xEE, sizeof buf);
        check(read(kiln2, 4096 - 4, buf, sizeof buf, &ov) && real_reads.empty() && std::memcmp(buf, want, sizeof want) == 0 &&
                  posted.size() == 1 && posted[0].port == port2 && posted[0].key == 57,
              "ual.rehook: ReadFile serves Kiln's blob, with a completion on the queue's port");

        // a DLL that hooked after Kiln (it calls on to Kiln's hook) is foreign: left in the slot, and Kiln still sees opens
        CreateFileWFn chained = &late_CreateFileW;
        int writes = 0;
        const ka::SlotResult f = ka::reassert_slot(reinterpret_cast<const void*>(chained), &ka::hk_CreateFileW, &ka::fake_CreateFileW,
                                                   &ka::g_CreateFileW, [&](void*) {
                                                       ++writes;
                                                       return true;
                                                   });
        next_handles = {H(0x5300)};
        HANDLE via = chained(kKiln, GENERIC_READ, 1, nullptr, OPEN_EXISTING, 0x60000080, nullptr);
        check(f.state == ka::SlotState::Foreign && !f.written && writes == 0 && ka::g_CreateFileW == &ka::fake_CreateFileW &&
                  via == H(0x5300) && late_calls == 1 && ka::g_container_opens.load() == opens + 2,
              "ual.foreign: a DLL that chains to Kiln's hook is never overwritten, and Kiln still sees the open through it");
        ka::hk_CloseHandle(via);
        ka::hk_CloseHandle(kiln2);
    }
    return failures ? 1 : 0;
}
