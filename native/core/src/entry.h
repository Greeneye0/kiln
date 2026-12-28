// SPDX-License-Identifier: MIT
// The calls Kiln's own services asked for right before the game's entry point (entry_internal.h). The list is pure (host test
// tests/entry_test.cpp); entry.cpp gives it the core's guard, log and owners.
#pragma once
#include <mutex>
#include <vector>

#include "entry_internal.h"

namespace kiln::entry {

class Calls {
public:
    KilnResult before(KilnOwner owner, KilnTaskFn fn, void* user) {
        if (!owner || !fn) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lock(mu_);
        if (over_) return KILN_ERR_UNAVAILABLE;
        try {
            calls_.push_back({owner, fn, user});
        } catch (...) {
            return KILN_ERR_INTERNAL;
        }
        return KILN_OK;
    }
    // Once per process. `alive(owner)`, `call(fn, user)` -> false when it faulted, `faulted(owner)`. The lock is not held over a
    // call: one that asks for another is told that the moment is over.
    template <class Alive, class Call, class Faulted> void run(Alive alive, Call call, Faulted faulted) {
        std::vector<Entry> calls;
        {
            std::lock_guard lock(mu_);
            if (over_) return;
            over_ = true;
            calls.swap(calls_);
        }
        for (const Entry& e : calls)
            if (alive(e.owner) && !call(e.fn, e.user)) faulted(e.owner);
    }
    // A start whose mods do not run: nothing is called, and a later before() is told so.
    void skip() {
        std::lock_guard lock(mu_);
        over_ = true;
        calls_.clear();
    }

private:
    struct Entry {
        KilnOwner owner;
        KilnTaskFn fn;
        void* user;
    };
    std::mutex mu_;
    std::vector<Entry> calls_;
    bool over_ = false;
};

const KilnEntryInternalApi* internal_table();
// boot.cpp, last before the game's entry point. `mods`: this start runs hooks and mods.
void run(bool mods);

}  // namespace kiln::entry
