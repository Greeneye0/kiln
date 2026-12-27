// SPDX-License-Identifier: MIT
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <filesystem>
namespace fs = std::filesystem;
struct WIN32_FILE_ATTRIBUTE_DATA {
    uint32_t nFileSizeHigh, nFileSizeLow;
    struct { uint32_t dwHighDateTime, dwLowDateTime; } ftLastWriteTime;
};
constexpr int GetFileExInfoStandard = 0;
uint32_t file_time = 1, folder_time = 2;
bool GetFileAttributesExW(const fs::path& p, int, WIN32_FILE_ATTRIBUTE_DATA* data) {
    data->ftLastWriteTime.dwLowDateTime = p == "mods/example" ? folder_time : file_time;
    return true;
}
#include "stamp.inc"
int main() {
    const fs::path dll = "mods/example/mod.dll";
    const auto failed = file_stamp(dll);
    assert(failed == file_stamp(dll));
    ++folder_time;  // a missing dependency arrives, leaving mod.dll untouched
    assert(failed != file_stamp(dll));
    const auto again = file_stamp(dll);
    ++file_time;
    assert(again != file_stamp(dll));
    std::puts("shroudtopia retry: unchanged, dependency added, mod replaced passed");
}
