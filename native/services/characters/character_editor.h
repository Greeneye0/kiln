// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_api.h"

namespace kiln::chareditor {
void initialize(const KilnApi* api, KilnOwner owner);
void shutdown();
}
