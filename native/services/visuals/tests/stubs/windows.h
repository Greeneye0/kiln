// SPDX-License-Identifier: MIT
// Host builds of the whole kiln.visuals service (ready_test.cpp): its sources take nothing else from <windows.h> than
// this. The SEH keywords are mapped on the command line (ready_test.sh).
#pragma once
#include <chrono>
#include <cstdint>
#define EXCEPTION_EXECUTE_HANDLER 1
struct EXCEPTION_RECORD {
    uint32_t ExceptionCode;
    void* ExceptionAddress;
};
struct EXCEPTION_POINTERS {
    EXCEPTION_RECORD* ExceptionRecord;
};
#define __declspec(x)
#ifndef KILN_TEST_TICK_OFFSET
#define KILN_TEST_TICK_OFFSET 0
#endif
inline uint64_t GetTickCount64() {
    return KILN_TEST_TICK_OFFSET +
           static_cast<uint64_t>(
               std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}
