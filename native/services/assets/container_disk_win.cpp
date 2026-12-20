// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (Kiln's own content file in its data folder: CreateFileW, WriteFile, ReadFile, FindFirstFileW and DeleteFileW on files Kiln names through Kiln's own imports; no game memory or game function)
// kiln.assets: the Windows half of the disk container (container_disk.h). One file per game process in Kiln's assets data
// folder, opened once for the process's life:
//   CreateFileW(GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, CREATE_NEW,
//               FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH)
// Unbuffered and written through, as the game reads it (FILE_FLAG_NO_BUFFERING, client 27234833 0xf64d5b): no cached
// copy stands between Kiln's write and the game's read, and read_at reads what the disk holds. The game's own open of the
// file shares reading only; hooks.cpp hk_CreateFileW adds FILE_SHARE_WRITE to it for this one path, so this handle (which
// writes) and the game's (which reads) coexist and a blob registered after the game opened its files can still be added.
// Kiln calls its own kernel32 imports here, never the game's patched slots.
#include <windows.h>

#include <vector>

#include "assets.h"
#include "container_disk.h"
#include "ioring_gate.h"
#include "services/kiln_caps.h"

namespace ka {
namespace {

class WinFile final : public disk::File {
    HANDLE h_;
    size_t sector_;

public:
    explicit WinFile(size_t sector) : h_(INVALID_HANDLE_VALUE), sector_(sector) {}
    bool create(const std::wstring& path) {
        h_ = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ, nullptr, CREATE_NEW,
                         FILE_ATTRIBUTE_NORMAL | FILE_FLAG_NO_BUFFERING | FILE_FLAG_WRITE_THROUGH, nullptr);
        return h_ != INVALID_HANDLE_VALUE;
    }
    // Only an unadmitted generation is destroyed. An active file lives until the process exits.
    ~WinFile() override { if (h_ != INVALID_HANDLE_VALUE) CloseHandle(h_); }
    size_t buffer_alignment() const override { return sector_; }

    bool write_at(uint64_t off, const uint8_t* data, size_t n, uint32_t* err) override {
        OVERLAPPED ov{};
        ov.Offset = static_cast<DWORD>(off);
        ov.OffsetHigh = static_cast<DWORD>(off >> 32);
        DWORD done = 0;
        if (!WriteFile(h_, data, static_cast<DWORD>(n), &done, &ov)) {
            *err = GetLastError();
            return false;
        }
        *err = 0;
        return done == n;
    }

    bool read_at(uint64_t off, uint8_t* data, size_t n, uint32_t* err) override {
        OVERLAPPED ov{};
        ov.Offset = static_cast<DWORD>(off);
        ov.OffsetHigh = static_cast<DWORD>(off >> 32);
        DWORD done = 0;
        if (!ReadFile(h_, data, static_cast<DWORD>(n), &done, &ov)) {
            *err = GetLastError();
            return false;
        }
        *err = 0;
        return done == n;
    }
};

// The volume's sector size for the folder (unbuffered buffers and lengths): 4096 when Windows does not say; kAlign
// (16 KiB) covers every size seen.
size_t sector_size(const std::wstring& dir) {
    wchar_t root[MAX_PATH] = {};
    DWORD spc = 0, bps = 0, free = 0, total = 0;
    if (GetVolumePathNameW(dir.c_str(), root, MAX_PATH) && GetDiskFreeSpaceW(root, &spc, &bps, &free, &total) && bps &&
        (bps & (bps - 1)) == 0 && bps <= disk::kAlign)
        return bps < 4096 ? 4096 : bps;
    return 4096;
}

// The data root is provided by the core. Never follow an assets junction or a malformed UTF-8 name for a sweep.
bool assets_folder(const std::wstring& dir) {
    const DWORD attr = GetFileAttributesW(dir.c_str());
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY) && !(attr & FILE_ATTRIBUTE_REPARSE_POINT);
}

// Deletes the containers earlier game processes left (a crash, a kill, a normal exit: the file outlives its process). A
// file another running game holds is refused by Windows (it is open without FILE_SHARE_DELETE) and stays.
void sweep(const std::wstring& dir, const std::string& own) {
    std::vector<std::string> listed;
    WIN32_FIND_DATAW fd{};
    const std::wstring pattern = dir + L"\\" + widen(disk::kPrefix) + L"*" + widen(disk::kSuffix);
    HANDLE f = FindFirstFileW(pattern.c_str(), &fd);
    if (f != INVALID_HANDLE_VALUE) {
        std::unique_ptr<void, decltype(&FindClose)> search(f, &FindClose);
        do {
            if (!(fd.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))) listed.push_back(narrow(fd.cFileName));
        } while (FindNextFileW(f, &fd));
    }
    size_t gone = 0, kept = 0;
    for (const std::string& n : disk::sweep_names(listed, own)) {
        if (DeleteFileW((dir + L"\\" + widen(n)).c_str())) ++gone;
        else ++kept;
    }
    if (gone || kept)
        LOGI("assets: content files of earlier game starts: %zu deleted, %zu kept (open or deletion refused)", gone, kept);
}

void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (!g_api || !g_api->service) return;
    const auto* caps = static_cast<const KilnCapsApi*>(g_api->service(KilnStr{KILN_CAPS_SERVICE, sizeof(KILN_CAPS_SERVICE) - 1}, KILN_CAPS_VERSION));
    if (!caps || caps->header.size < offsetof(KilnCapsApi, report) + sizeof(void*) || !caps->report) return;
    static constexpr char kName[] = "assets.disk_container";
    caps->report(g_self, KilnStr{kName, sizeof(kName) - 1}, state, reason, KilnStr{text.data(), text.size()});
}

}  // namespace

// on_ready: a server never uses the disk container; a client's row waits for the I/O ring decision (the game's async IO,
// after Kiln's boot), unless the content hooks it needs are off.
void disk_report_capability() {
    if (g_client) {
        const auto root = api_path(KILN_PATH_DATA);
        if (!root.empty() && root.find('\0') == std::string::npos && narrow(widen(root)) == root) {
            const auto dir = widen(root) + L"\\assets";
            if (assets_folder(dir)) sweep(dir, {});  // also after the player switches back to auto
        }
    }
    if (ioring_decided() >= 0) return;  // never replace the queue's answer with Pending
    if (!g_client)
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE,
               "a dedicated server has no I/O ring to keep: it reads Kiln's container through the queue Kiln serves");
    else if (!content_hooks_on())
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "needs assets.content: kiln.assets' content hooks are off");
    else
        report(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "decided when the game makes its async IO, after Kiln's boot");
}

// The decision's row (assets.cpp ioring_decide_now): available only when the ring stays and reads Kiln's file.
void disk_report_decision(const IoRingDecision& d, const IoRingSetting& setting, const std::string& no_ring, const std::string& disk_why) {
    switch (d.why) {
        case IoRingWhy::Disk:
            report(KILN_CAP_PENDING, KILN_CAP_REASON_SESSION, "waiting for the game's queue to open Kiln's content file");
            return;
        case IoRingWhy::Server:
            report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_WRONG_SIDE, "a dedicated server reads Kiln's container through the queue Kiln serves");
            return;
        case IoRingWhy::NoRing:
            report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING,
                   no_ring + ": the game reads Kiln's container through the queue Kiln serves");
            return;
        case IoRingWhy::DiskFailed:
            report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, "Kiln's content file could not be used: " + disk_why);
            return;
        default:
            report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY,
                   std::string("kiln.json \"assets\": {\"ioRing\": \"") + ioring_mode_name(setting.mode) + "\"}: " +
                       (kIoRingDiskByDefault ? "the disk container is used with \"auto\" (the default) and \"disk\""
                                             : "the disk container is used with \"disk\" (not the default)"));
            return;
    }
}

// A subscriber can re-enter and even withdraw the queue while reporting. No queue lock here.
void disk_report_queue() {
    auto* c = disk::active().load(std::memory_order_acquire);
    if (!c) return;
    disk::Queue state;
    do {
        state = c->queue();
        const bool live = state == disk::Queue::Live;
        const bool pending = state == disk::Queue::Prepared || state == disk::Queue::Opening;
        report(live ? KILN_CAP_AVAILABLE : pending ? KILN_CAP_PENDING : KILN_CAP_UNAVAILABLE,
               live ? KILN_CAP_REASON_NONE : pending ? KILN_CAP_REASON_SESSION : KILN_CAP_REASON_FAULTED,
               disk::queue_reason(state));
    } while (state != c->queue());
}

// Makes this process's disk container (once; assets.cpp's I/O ring decision): the file is created empty and kept open.
// nullptr and *why when it cannot be.
disk::Container* disk_container_open(std::string* why) {
    const std::string dir = api_path(KILN_PATH_DATA);
    if (dir.empty()) {
        *why = "Kiln's data folder is not known";
        return nullptr;
    }
    const std::string folder = dir + "\\assets";
    const std::wstring wfolder = widen(folder);
    if (narrow(wfolder) != folder || wfolder.find(L'\0') != std::wstring::npos) {
        *why = "invalid assets folder";
        return nullptr;
    }
    CreateDirectoryW(wfolder.c_str(), nullptr);
    if (!assets_folder(wfolder)) {
        *why = "cannot use the assets folder for a disk container";
        return nullptr;
    }
    FILETIME ft{};
    GetSystemTimeAsFileTime(&ft);
    const uint64_t stamp = (static_cast<uint64_t>(ft.dwHighDateTime) << 32 | ft.dwLowDateTime) ^ GetTickCount64();
    const std::string name = disk::file_name(GetCurrentProcessId(), stamp);
    const std::string path = folder + "\\" + name;
    auto file = std::make_unique<WinFile>(sector_size(wfolder));
    const auto wpath = widen(path);
    if (!file->create(wpath)) {
        *why = "cannot create " + path + " (error " + std::to_string(GetLastError()) + ")";
        return nullptr;
    }
    // never freed: the game opens this path for the process's life (disk::active)
    return new disk::Container(std::move(file), path);
}

}  // namespace ka
