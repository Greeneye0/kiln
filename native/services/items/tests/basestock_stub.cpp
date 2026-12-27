// SPDX-License-Identifier: MIT
// Test-only stand-ins for kiln.internal.basestock's two client-transport entry points (basestock.cpp), for the host
// tests that compile stations.cpp in (its kiln.stations table forwards base_stock_lists / set_base_stock_lists to them).
// The overlay itself is tested by basestock_test.cpp / basestock_runtime_test.sh.
#include "../basestock.h"

namespace kitems {

KilnResult basestock_server_lists(uint8_t*, uint32_t, uint32_t* add_n, uint8_t*, uint32_t, uint32_t* remove_n) {
    if (add_n) *add_n = 0;
    if (remove_n) *remove_n = 0;
    return KILN_ERR_UNAVAILABLE;
}

KilnResult basestock_set_remote(const uint8_t*, uint32_t, const uint8_t*, uint32_t) { return KILN_ERR_UNAVAILABLE; }
int32_t basestock_placed_deposit(uint32_t) { return -1; }

bool gems_in_routed_pay() { return false; }

}  // namespace kitems
