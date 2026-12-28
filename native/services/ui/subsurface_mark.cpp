// SPDX-License-Identifier: MIT
#include "subsurface_mark.h"

namespace kui::subsurface {

bool mark_candidate(const uint32_t*, size_t) { return false; }

Verdict patch_mark(const uint32_t*, size_t, std::vector<uint32_t>*, Info* info) {
    if (info) *info = {};
    return Verdict::not_candidate;
}

}  // namespace kui::subsurface
