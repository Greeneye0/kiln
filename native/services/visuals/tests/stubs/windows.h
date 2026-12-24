// SPDX-License-Identifier: MIT
// Host builds of the whole kiln.visuals service (ready_test.cpp): its sources take nothing else from <windows.h> than
// this. The SEH keywords are mapped on the command line (ready_test.sh).
#pragma once
#include <cstdint>
#define EXCEPTION_EXECUTE_HANDLER 1
