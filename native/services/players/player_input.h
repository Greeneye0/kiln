// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_playerstate.h"

namespace kiln::playerstate::input {

void ready(const KilnApi* api, KilnOwner owner);
uint32_t KILN_CALL fields();
KilnResult KILN_CALL session(KilnEntity entity, KilnPlayerInputSession* out);
KilnResult KILN_CALL read(const KilnPlayerInputSession* session, KilnPlayerInputSample* out);

}  // namespace kiln::playerstate::input
