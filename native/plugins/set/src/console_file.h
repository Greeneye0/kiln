// SPDX-License-Identifier: MIT
#pragma once
#include <windows.h>

#include <atomic>
#include <filesystem>
#include <string>

namespace kset {
// An open writer, a failed read or a refused delete leaves the command for another look. Delete by the same
// exclusive handle: removing by name after closing could delete a replacement, or run the original twice.
inline bool take_command(const std::filesystem::path& path, std::string& text, const std::atomic<bool>& running) {
    const HANDLE file = CreateFileW(path.c_str(), GENERIC_READ | DELETE, 0, nullptr, OPEN_EXISTING,
                                    FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    struct Close {
        HANDLE h;
        ~Close() { CloseHandle(h); }
    } close{file};
    std::string bytes;
    char buf[4096];
    for (;;) {
        DWORD n = 0;
        if (!ReadFile(file, buf, sizeof buf, &n, nullptr)) return false;
        if (!n) break;
        bytes.append(buf, n);
    }
    if (!running) return false;  // a delayed read finished after shutdown or a conflict
    FILE_DISPOSITION_INFO remove{1};
    if (!SetFileInformationByHandle(file, FileDispositionInfo, &remove, sizeof remove)) return false;
    text.swap(bytes);
    return true;
}
}  // namespace kset
