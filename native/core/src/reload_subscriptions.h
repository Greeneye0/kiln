// SPDX-License-Identifier: MIT
#pragma once

#include <algorithm>
#include <vector>

#include "owners_internal.h"

namespace kiln {

// Called under the service's subscription lock only during a native swap. Preserve registration
// order, handles and per-subscriber state without putting an owner lookup in the dispatch path.
template<class Sub>
void reload_subscriptions(std::vector<Sub>& active, std::vector<Sub>& paused, KilnOwner owner, uint32_t event) {
    const auto match = [owner](const Sub& s) { return s.owner == owner; };
    if (event == KILN_OWNER_DISCARD) {
        std::erase_if(active, match);
        std::erase_if(paused, match);
        return;
    }
    auto& src = event == KILN_OWNER_PAUSE ? active : paused;
    auto& dst = event == KILN_OWNER_PAUSE ? paused : active;
    const auto count = std::count_if(src.begin(), src.end(), match);
    if (!count) return;
    dst.reserve(dst.size() + count);
    for (const auto& s : src)
        if (match(s)) dst.push_back(s);
    std::erase_if(src, match);
    if (event == KILN_OWNER_RESUME)
        std::sort(dst.begin(), dst.end(), [](const Sub& a, const Sub& b) { return a.handle < b.handle; });
}

}  // namespace kiln
