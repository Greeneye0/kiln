// SPDX-License-Identifier: MIT
// kiln.items: the storage upgrade of containers whose block says what they become (container_upgrade.cpp). The entry points for
// Kiln.Blocks are kiln.internal.containers' (containers_internal.h).
#pragma once
#include "containers_internal.h"

namespace kitems::upgrades {

void resolve();  // after stations_resolve and basestock_resolve
void set_step(uint64_t step);
void world_closed();  // waiting rows go

KilnResult set(const uint8_t* guid, const KilnContainerOffer* bigger, const KilnContainerOffer* stock);
KilnResult drop(const uint8_t* guid);
uint32_t take(KilnContainerUpgrade* out, uint32_t capacity);
uint32_t status(char* why, uint32_t capacity);

}  // namespace kitems::upgrades
