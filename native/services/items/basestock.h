// SPDX-License-Identifier: MIT
// kiln.stations' live crafting-stock overlay (0.2.0-dev.32.3, cstock-live step 1) in kiln-items.dll: basestock.cpp. Its
// Kiln-internal table is kiln.internal.basestock v1 (basestock_internal.h); its logic without game memory is
// basestock_logic.h (host test tests/basestock_test.cpp); evidence docs/re/stations.md section 16.1.
#pragma once
#include <cstdint>

#include "kiln_api.h"

namespace kitems {

// resolve(): the sigdb feature stations.stock_overlay and its layout (after stations_resolve).
void basestock_resolve();
// kiln_plugin_main: publishes kiln.internal.basestock (also where the overlay is off: status() says why).
KilnResult basestock_publish(const KilnApi* api, KilnOwner owner);
// on_ready: the client world's Pre and stop (a client process: a hosting player's own world follows the values too).
void basestock_register();
// The server world's Pre (tick thread): the overlay entries of that world, the hooks on demand, the entity cache.
void basestock_server_pre();
// The server world closed: its entries, cache and marks name nothing any more.
void basestock_server_closed();
// step 3 (kiln.stations' base_stock_lists / set_base_stock_lists, kiln_stations.h): the server world's overlay entries by
// template GUID (16 bytes each) for its Kiln clients, and a joined Kiln client's copy of them. Any thread.
KilnResult basestock_server_lists(uint8_t* add, uint32_t add_cap, uint32_t* add_n, uint8_t* remove, uint32_t remove_cap, uint32_t* remove_n);
KilnResult basestock_set_remote(const uint8_t* add, uint32_t add_n, const uint8_t* remove, uint32_t remove_n);

// One placed container's own values (since 1.0; kiln.internal.containers), by entity of the server's world, before its
// template's. stock: -1 as its template, 0 not crafting stock, 1 crafting stock. deposit: -1 as its template, 0 takes no area
// deposits, 1 takes them (a player's switch on the container still counts). KILN_ERR_UNAVAILABLE: not on this build or side;
// KILN_ERR_BUFFER_TOO_SMALL: 4096 containers have one. They go when the server's world closes. Any thread.
KilnResult basestock_set_placed(uint32_t entity, int32_t stock, int32_t deposit);
int32_t basestock_placed_deposit(uint32_t entity);
// Its crafting stock value alone, its deposit value stays; *before (may be null): what it was.
KilnResult basestock_set_placed_stock(uint32_t entity, int32_t stock, int32_t* before);
// Whether this container (its entity, its template's 16 GUID bytes) is crafting stock by a value of its own or its template's
// live one; false where neither has one. A joined player's game answers from the server's lists.
bool basestock_is_stock(uint32_t entity, const uint8_t* guid);
// Whether a container can be made crafting stock now. prepare() puts the hooks in first, so the answer holds.
bool basestock_can_add();
bool basestock_prepare();
// The server's placed containers made crafting stock and taken out, for its Kiln clients, and a joined client's copy.
KilnResult basestock_placed_lists(uint32_t* add, uint32_t add_cap, uint32_t* add_n, uint32_t* remove, uint32_t remove_cap, uint32_t* remove_n);
KilnResult basestock_set_remote_placed(const uint32_t* add, uint32_t add_n, const uint32_t* remove, uint32_t remove_n);
// KILN_BASESTOCK_* with its reason; *deposits: whether area deposit values can be set.
uint32_t basestock_placed_status(char* why, uint32_t capacity, uint32_t* deposits);

}  // namespace kitems
