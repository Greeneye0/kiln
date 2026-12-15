// SPDX-License-Identifier: MIT
#pragma once
#include "kiln_characters.h"

namespace server_characters {
void initialize(const KilnApi* api, KilnOwner owner, bool identities, bool simulated = false);
KilnResult KILN_CALL availability(KilnStr* reason, uint32_t* enabled);
KilnResult KILN_CALL enable(KilnCharacterDispatch dispatch);
}
