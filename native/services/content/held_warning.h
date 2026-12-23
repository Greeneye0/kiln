// SPDX-License-Identifier: MIT
// A kitbash "perks" reference that is not there yet (0.2.0-dev.32.37): a mod's PerkBlock can be defined after a data pack's
// item that names it (blocks compile after a pack's items), so newcontent.cpp holds the reference's warning back for kHeldMs
// from the clone's build (it logs Info meanwhile; a kitbash retry runs every 50 steps and may resolve it), then warns once if
// it is still missing. Pure, with the clock passed in: tests/refs_test.cpp (held_warning).
#pragma once
#include <cstdint>
#include <string>

namespace kc {

// A kitbash problem a later retry may resolve: a reference that is not loaded yet (kiln.assets may serve it later; a perk
// clone a mod's blocks may still define).
inline bool late_problem(const std::string& w) { return w.find("the game has loaded") != std::string::npos; }

// A "perks" reference not there yet: its warning waits.
inline bool held_problem(const std::string& w) { return w.rfind("perks[", 0) == 0 && late_problem(w); }

constexpr uint64_t kHeldMs = 20000;

// One clone's held warning: started when the clone was built with a held problem, due once kHeldMs later.
struct HeldWarning {
    uint64_t since = 0;  // the clock (ms) at the build; 0: nothing held
    bool warned = false;

    void start(uint64_t now_ms) {
        since = now_ms ? now_ms : 1;
        warned = false;
    }
    // Its time is up and it has not warned (asking changes nothing: a retry that waits for a change comes by for it).
    bool waiting(uint64_t now_ms) const { return since && !warned && now_ms - since >= kHeldMs; }
    // True once, the first time it is asked at or after kHeldMs: then the still unresolved held problems warn.
    bool due(uint64_t now_ms) {
        if (!waiting(now_ms)) return false;
        warned = true;
        return true;
    }
};

}  // namespace kc
