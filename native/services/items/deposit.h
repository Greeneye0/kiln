// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_items.h"

namespace kitems::deposit {
KilnResult KILN_CALL targets(KilnEntity, int32_t, KilnEntity, KilnEntity*, uint32_t, uint32_t*);
KilnResult KILN_CALL area(KilnOwner, KilnEntity, int32_t, KilnEntity, uint32_t, uint64_t*);
KilnResult KILN_CALL take(uint64_t, uint32_t*, KilnDepositRow*, uint32_t, uint32_t*);
void end_owner(KilnOwner);
bool cancel_ticket(uint64_t);
void world_reset();
KilnResult KILN_CALL station_listen(KilnStationUseFn);
uint8_t KILN_CALL station_listening();
}
