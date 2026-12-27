// SPDX-License-Identifier: MIT
// Callback maps are modified under the same queue mutex that detaches results for delivery.
#pragma once
#include <cstdint>
#include <utility>

#include "kiln_api.h"
#include "../owner_retire.h"

namespace kitems::callbacks {

// Plain callbacks disappear on cancellation. A Gate completion also owns the accounting for the
// queued operation. Its flag lives with the completion until delivery and controls only the caller.
template<class Callback>
bool deliver(const Callback& cb) {
    return cb.caller_pending || !kiln::retire::gone(cb.owner);
}

template<class Map>
bool cancel(Map& callbacks, uint64_t ticket) {
    auto it = callbacks.find(ticket);
    if (it == callbacks.end()) return false;
    if (bool* pending = it->second.caller_pending) return std::exchange(*pending, false);
    callbacks.erase(it);
    return true;
}

template<class Map>
void cancel_owner(Map& callbacks, KilnOwner owner) {
    for (auto it = callbacks.begin(); it != callbacks.end();) {
        auto& cb = it->second;
        if (cb.owner == owner) {
            if (!cb.caller_pending) {
                it = callbacks.erase(it);
                continue;
            }
            *cb.caller_pending = false;
        }
        ++it;
    }
}

}  // namespace kitems::callbacks
