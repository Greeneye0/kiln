// SPDX-License-Identifier: MIT
// For the tests of services that only say what they did in a frame: nobody asks what it cost (work_time.cpp; its own
// test: work_time_test.cpp).
#pragma once
#include "../work_time.h"
namespace kui::work_time {
kwork::Core core;
Own::Own(Part part, uint64_t frame) : part_(part), frame_(frame) {}
Own::~Own() {}
void frame() {}
void invalidate() {}
void shutdown() {}
}  // namespace kui::work_time
