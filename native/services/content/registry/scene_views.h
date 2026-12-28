// SPDX-License-Identifier: MIT
// kiln.content registry stage: limits.sceneViews (since 1.0). The one field that is settled before the stage: the game sizes
// its renderer before it reads a resource, so what this start is made with is composed once ahead (Runner::early_number) and
// stays. The stage composes the field again with every mod's code in it; here the two are compared. Host test
// tests/limits_test.cpp; the table kiln.ui reads is include/kiln_scene_views.h.
#pragma once
#include <cstdint>
#include <functional>
#include <string>
#include <vector>

namespace kc::registry::scene_views {

struct Numbers {
    bool settled = false;
    uint32_t start = 0, now = 0;  // include/kiln_scene_views.h
    std::string mods;             // ", " between them
};

// compose: false when nobody asked, else the number and who asked. Called at most once in a process, without a lock held.
using Compose = std::function<bool(int64_t* out, std::vector<std::string>* mods)>;
Numbers settle(const Compose& compose);
Numbers read();
// The stage's own answer for the field (limits::apply, only when a mod edits it). false + *why: it is not what this start was
// made with, and only the next one can be.
bool taken(int64_t value, std::string* why);
void reset();  // host tests

}  // namespace kc::registry::scene_views
