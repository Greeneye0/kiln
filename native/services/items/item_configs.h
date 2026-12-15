// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_items.h"

namespace kitems {
void item_configs_resolve(const KilnApi* api, KilnOwner owner);
void item_configs_world_reset();
void item_configs_pre();
KilnResult KILN_CALL item_configs_read(KilnEntity entity, uint32_t stamp, KilnItemsConfigState* out);
KilnResult KILN_CALL item_configs_write(KilnOwner owner, const KilnItemsConfigState* request);
}  // namespace kitems
