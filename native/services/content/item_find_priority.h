// SPDX-License-Identifier: MIT
// gate: header-only
#pragma once
#include <cstdint>

namespace kc {
// The After that supplies a copy for a missing item. Both content's own probes and visuals' optional
// overrides ask strictly below this subscription, including when the hook is installed early.
inline constexpr int32_t kItemFindPriority = 0;
}  // namespace kc
