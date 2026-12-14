// SPDX-License-Identifier: MIT
// Drive WinPort's actual reader loop with scripted Win32 completions. No controller or Windows needed.
#include <cassert>
#include <cstdio>

#include "../dualsense.h"

namespace {
namespace ds = kui::ds;
using DWORD = uint32_t;
using HANDLE = int;
struct OVERLAPPED { HANDLE hEvent; };
constexpr DWORD WAIT_OBJECT_0 = 0, WAIT_TIMEOUT = 258, WAIT_FAILED = ~0u, INFINITE = ~0u;
constexpr DWORD ERROR_IO_PENDING = 997, ERROR_READ_FAULT = 30;
constexpr bool TRUE = true, FALSE = false;

struct Reader {
    HANDLE h_ = 1, stop_ = 2, rev_ = 3;
    uint64_t token_ = 4;
    Reader* g_mgr = this;
    DWORD first = WAIT_TIMEOUT, completion = WAIT_OBJECT_0 + 1, bytes = ds::kUsbInputLen;
    DWORD error = ERROR_IO_PENDING, failure = 0;
    bool immediate = false;
    unsigned reads = 0, reports = 0, cancelled = 0, drained = 0;
    OVERLAPPED* pending = nullptr;

    DWORD WaitForSingleObject(HANDLE e, DWORD ms) {
        assert(e == stop_ && ms == 0);
        return reads ? WAIT_OBJECT_0 : first;
    }
    void ResetEvent(HANDLE e) { assert(e == rev_); }
    bool ReadFile(HANDLE h, uint8_t*, DWORD n, void*, OVERLAPPED* ov) {
        assert(h == h_ && n == ds::kUsbInputLen && ov->hEvent == rev_ && !pending);
        pending = ov;
        ++reads;
        return immediate;
    }
    DWORD WaitForMultipleObjects(DWORD n, HANDLE* events, bool all, DWORD ms) {
        assert(n == 2 && events[0] == stop_ && events[1] == rev_ && !all && ms == INFINITE);
        error = 6;
        return completion;
    }
    void CancelIoEx(HANDLE h, OVERLAPPED* ov) {
        assert(h == h_ && ov == pending);
        ++cancelled;
        error = 995;  // a failed wait must keep its own error
    }
    bool GetOverlappedResult(HANDLE h, OVERLAPPED* ov, DWORD* n, bool wait) {
        assert(h == h_ && ov == pending && wait == (cancelled != 0));
        pending = nullptr;
        *n = bytes;
        if (wait) ++drained;
        return !wait;
    }
    DWORD GetLastError() { return error; }
    uint64_t GetTickCount64() { return 0; }
    void on_failed(uint64_t token, DWORD e, uint64_t) {
        assert(token == token_ && !pending && !failure);
        failure = e;
    }
    void on_report(uint64_t token, uint8_t*, DWORD, uint64_t) {
        assert(token == token_ && !pending);
        ++reports;
    }

#include "dualsense_reader.inc"
};
}  // namespace

int main() {
    for (bool immediate : {false, true}) {
        Reader ok;
        ok.immediate = immediate;
        ok.read_loop();
        assert(ok.reports == 1 && !ok.failure && !ok.cancelled);
        Reader stopped;
        stopped.immediate = immediate;
        stopped.completion = WAIT_OBJECT_0;
        stopped.read_loop();
        assert(!stopped.reports && !stopped.failure && stopped.cancelled == 1 && stopped.drained == 1);
    }
    Reader bad_wait;
    bad_wait.completion = WAIT_FAILED;
    bad_wait.read_loop();
    assert(!bad_wait.reports && bad_wait.cancelled == 1 && bad_wait.drained == 1 && bad_wait.failure == 6);
    Reader bad_stop;
    bad_stop.first = WAIT_FAILED;
    bad_stop.read_loop();
    assert(!bad_stop.reads && bad_stop.failure);
    for (DWORD n : {0u, 1u, 63u}) {
        Reader short_read;
        short_read.bytes = n;
        short_read.read_loop();
        assert(short_read.failure == ERROR_READ_FAULT && !short_read.reports);
    }
    std::puts("WinPort reader completion, stop, drain, wait failure and short read: ok");
}
