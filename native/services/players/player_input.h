// SPDX-License-Identifier: MIT
#pragma once

#include "services/kiln_playerstate.h"
#include "services/kiln_types.h"

namespace kiln::playerstate::input {

void ready(const KilnApi* api, KilnOwner owner);
// The action consumer reads the same raw buttons as the input sampler.
bool digital_input_offset(const KilnTypesApi* types, size_t& offset);
uint32_t KILN_CALL fields();
uint32_t KILN_CALL movement_clock(uint32_t entity, uint32_t connection, uint64_t step, uint32_t clock);
KilnResult KILN_CALL session(KilnEntity entity, KilnPlayerInputSession* out);
KilnResult KILN_CALL read(const KilnPlayerInputSession* session, KilnPlayerInputSample* out);

}  // namespace kiln::playerstate::input
