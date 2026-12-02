/* SPDX-License-Identifier: MIT
 * Kiln-internal bridge from Kiln.Network to the game action gates.
 */
#pragma once
#include "kiln_api.h"

#define KILN_PLAYER_HOLDS_LINK "kiln.internal.player_action_holds_link_v2"

using KilnPlayerHoldsPeer = uint32_t(KILN_CALL*)(KilnEntity entity, uint32_t machine);
struct KilnPlayerHoldsLink {
    KilnServiceHeader header;
    uint32_t(KILN_CALL* installed)();
    KilnResult(KILN_CALL* attach)(KilnOwner owner, KilnPlayerHoldsPeer peer);
    uint32_t(KILN_CALL* server_active)(KilnOwner owner);
    uint32_t(KILN_CALL* server_state)(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                     uint64_t* world, uint64_t* newest);
    KilnResult(KILN_CALL* server_confirm)(KilnOwner owner, KilnEntity entity, uint64_t stamp, uint32_t machine,
                                         uint64_t world, uint64_t newest, uint32_t actions);
    void(KILN_CALL* server_peer_ended)(KilnOwner owner, KilnEntity entity, uint64_t stamp);
    KilnResult(KILN_CALL* client_replace)(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity,
                                          uint32_t actions, uint64_t* session);
    uint32_t(KILN_CALL* client_installed)(KilnOwner owner, uint64_t link, uint64_t revision, KilnEntity entity,
                                          uint32_t actions, uint64_t session);
    void(KILN_CALL* client_clear)(KilnOwner owner, uint64_t link);
};
static_assert(sizeof(KilnPlayerHoldsLink) == 80);
