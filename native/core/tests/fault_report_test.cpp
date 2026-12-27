// SPDX-License-Identifier: MIT
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <set>
#include <string>
using DWORD = unsigned long;
constexpr DWORD EXCEPTION_STACK_OVERFLOW = 0xc00000fd, ERROR_ALREADY_EXISTS = 183, ERROR_FILE_EXISTS = 80;
constexpr int MOVEFILE_WRITE_THROUGH = 8, EXCEPTION_EXECUTE_HANDLER = 1;
struct EXCEPTION_RECORD {
    DWORD ExceptionCode, NumberParameters;
    void* ExceptionAddress;
    uintptr_t ExceptionInformation[2];
};
struct Context { uintptr_t Rsp; };
struct EXCEPTION_POINTERS { EXCEPTION_RECORD* ExceptionRecord; Context* ContextRecord; };
struct Capture { DWORD code; uint32_t nparams; uintptr_t address, info[2], rsp; unsigned frames; };
int walks;
void walk(Context*, Capture*) { ++walks; }
DWORD error;
DWORD GetLastError() { return error; }
void SetLastError(DWORD e) { error = e; }
std::set<std::filesystem::path> files;
bool MoveFileExW(const std::filesystem::path&, const std::filesystem::path& name, int) {
    if (files.insert(name).second) return true;
    error = ERROR_FILE_EXISTS;
    return false;
}
void DeleteFileW(const std::filesystem::path&) { error = 0; }
#include "crash.inc"
int main() {
    EXCEPTION_RECORD rec{};
    Context ctx{};
    EXCEPTION_POINTERS ep{&rec, &ctx};
    Capture cap{};
    unsigned long code = 0;
    rec.ExceptionCode = EXCEPTION_STACK_OVERFLOW;
    filter(&ep, &cap, &code);
    bool ok = !walks && code == EXCEPTION_STACK_OVERFLOW;
    std::printf("%s no stack walk on the exhausted stack\n", ok ? "PASS" : "FAIL");
    rec.ExceptionCode = 1;
    filter(&ep, &cap, &code);
    ok &= walks == 1;
    for (int i = 0; i < kMaxReports; ++i) {
        auto path = std::filesystem::path("fault.txt");
        ok &= place_report("temp", &path);
    }
    std::printf("%zu of %d same-time reports retained\n", files.size(), kMaxReports);
    return ok ? 0 : 1;
}
