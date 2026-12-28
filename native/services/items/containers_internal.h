/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.containers v1 (since 1.0): containers that take only some items, published by kiln-items (containers.cpp) for
 * Kiln.Blocks (ContainerBlock.Accepts, Containers.SetAccepts). A filter is the list of the items a container takes; Kiln.Items
 * works it out from an ItemSelector, because the check runs inside the game's inventory transaction, where no mod code runs.
 *
 * A filter counts for what a PLAYER does in the server's world: the slot transfer (a drag, half a stack, one item, a chosen
 * amount, a swap in either direction), the quick stack, the move all and the area deposit. A mod's own calls are not refused:
 * it asks accepts() first. A filter never takes anything out of a container and never keeps anything in it.
 * Nothing in the game is hooked before the first filter.
 *
 * The same table takes the crafting stock and the area deposit of one placed container (Containers.SetCraftingStock,
 * Containers.SetAreaDeposit); basestock.cpp applies them. And what a kind of container can be upgraded to in the game's storage
 * window (ContainerBlock.Upgrade, ContainerBlock.StockUpgrade); container_upgrade.cpp answers the window and the request.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_CONTAINERS_INTERNAL_SERVICE "kiln.internal.containers"
#define KILN_CONTAINERS_INTERNAL_VERSION 1u

/* status()'s answer */
#define KILN_CONTAINERS_READY 0u       /* filters apply (nothing is hooked before the first one) */
#define KILN_CONTAINERS_ACTIVE 1u      /* a filter is set and the hooks are in */
#define KILN_CONTAINERS_UNAVAILABLE 2u /* not on this build, or a hook could not go in: no filter applies */

extern "C" {

/* One refused try of a player (rows of the same try are put together). */
typedef struct KilnContainerRefusal {
    uint32_t container; /* the container that did not take it (its entity) */
    uint32_t player;    /* the player who tried (entity), 0 when the game names none */
    uint32_t item;      /* the first refused item */
    uint32_t kinds;     /* how many different items were refused */
    uint64_t step;      /* the server step */
} KilnContainerRefusal;

/* One upgrade of a container: what is paid and what it becomes. recipe_id 0: not offered. */
typedef struct KilnContainerOffer {
    uint8_t recipe[16]; /* the recipe's GUID (the game's order) */
    uint8_t target[16]; /* the template it becomes; for the crafting stock upgrade its own */
    uint32_t recipe_id; /* the recipe's id, as the player's request names it */
} KilnContainerOffer;

/* KilnContainerUpgrade.what */
#define KILN_UPGRADE_BIGGER 0u  /* paid: the game puts the target template at `at` now and moves everything over */
#define KILN_UPGRADE_STOCK 1u   /* paid: this container is crafting stock now (its deposit setting stays) */
#define KILN_UPGRADE_REFUSED 2u /* not paid, nothing changed: `why` says why */
/* KilnContainerUpgrade.why */
#define KILN_UPGRADE_NOT_OFFERED 1u   /* the request names an upgrade this container does not have */
#define KILN_UPGRADE_NO_BASE 2u       /* crafting stock needs a base */
#define KILN_UPGRADE_ALREADY_STOCK 3u /* it is crafting stock already */
#define KILN_UPGRADE_STOCK_OFF 4u     /* no container can be made crafting stock here (stock_status) */
#define KILN_UPGRADE_OWN_PAGE 5u      /* unsafe self-link beyond the first page, or unreadable page links */
#define KILN_UPGRADE_BUSY 6u          /* another request reserved this container for the step */

typedef struct KilnContainerUpgrade {
    uint32_t container; /* the container that was upgraded (its entity; a bigger one gets a new entity) */
    uint32_t player;    /* who pressed the button (entity), 0 when the game names none */
    uint32_t what;      /* KILN_UPGRADE_* */
    uint32_t why;       /* KILN_UPGRADE_*, 0 unless refused */
    double at[3];       /* where it stands */
    uint8_t target[16]; /* resulting template, unchanged for stock */
    uint32_t step;      /* low word of the server step */
    uint32_t incarnation; /* the original id at the time of the payment, 0 if unavailable */
} KilnContainerUpgrade;

typedef struct KilnContainersInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnContainersInternalApi), KILN_CONTAINERS_INTERNAL_VERSION } */
    /* Any thread: every container of this template (its 16 GUID bytes, the game's order) takes only these items (count 0:
     * none). Replaces the template's filter. KILN_ERR_UNAVAILABLE: status() says why, nothing kept. */
    KilnResult(KILN_CALL* set_kind)(const uint8_t* guid, const uint32_t* items, uint32_t count);
    /* Any thread: that filter goes. KILN_ERR_NOT_FOUND: there was none. */
    KilnResult(KILN_CALL* drop_kind)(const uint8_t* guid);
    /* Any thread: one placed container (its entity in the server's world) takes only these items, whatever its template's
     * filter says. Entities start again with the next world: these filters go when the server's world closes. */
    KilnResult(KILN_CALL* set_placed)(uint32_t entity, const uint32_t* items, uint32_t count);
    KilnResult(KILN_CALL* drop_placed)(uint32_t entity);
    /* Tick thread: whether a player may put the item in: *yes 1 or 0 (1 too where nothing filters). KILN_ERR_NOT_FOUND: no
     * such entity in the server's world. */
    KilnResult(KILN_CALL* accepts)(uint32_t entity, uint32_t item, uint32_t* yes);
    /* Tick thread: takes up to `capacity` waiting refusals, oldest first; returns how many. */
    uint32_t(KILN_CALL* take_refusals)(KilnContainerRefusal* out, uint32_t capacity);
    /* Any thread: every filter and every waiting refusal goes. */
    void(KILN_CALL* clear)(void);
    /* Any thread: KILN_CONTAINERS_*, and why in `why` (NUL-terminated, cut to capacity; may be NULL with capacity 0). */
    uint32_t(KILN_CALL* status)(char* why, uint32_t capacity);
    /* Any thread: one placed container's own crafting stock and area deposit, before its template's (basestock.h):
     * -1 as its template, 0 no, 1 yes. KILN_ERR_UNAVAILABLE: not here (stock_status says why); KILN_ERR_BUFFER_TOO_SMALL:
     * 4096 containers have one. They go when the server's world closes. */
    KilnResult(KILN_CALL* set_stock)(uint32_t entity, int32_t stock, int32_t deposit);
    /* Any thread: the server's placed containers made crafting stock and taken out, as its bases count them now
     * (KILN_ERR_BUFFER_TOO_SMALL: *add_n and *remove_n say how many). */
    KilnResult(KILN_CALL* stock_lists)(uint32_t* add, uint32_t add_cap, uint32_t* add_n, uint32_t* remove, uint32_t remove_cap,
                                       uint32_t* remove_n);
    /* Any thread, a joined player's game: the server's two lists (0 and 0: none). */
    KilnResult(KILN_CALL* set_remote_stock)(const uint32_t* add, uint32_t add_n, const uint32_t* remove, uint32_t remove_n);
    /* Any thread: KILN_BASESTOCK_* (basestock_internal.h) and why; *deposits 1 where area deposits can be set too. */
    uint32_t(KILN_CALL* stock_status)(char* why, uint32_t capacity, uint32_t* deposits);
    /* Any thread: what containers of this template can be upgraded to; a null offer: that button is not there. Both null: it
     * has no upgrade at all, also when its template says one. Set on both sides: the server checks each request against it, a
     * player's game shows it. KILN_ERR_UNAVAILABLE: upgrade_status says why, nothing kept. */
    KilnResult(KILN_CALL* set_upgrade)(const uint8_t* guid, const KilnContainerOffer* bigger, const KilnContainerOffer* stock);
    /* Any thread: the template's upgrades are the game's own again. KILN_ERR_NOT_FOUND: there was nothing. */
    KilnResult(KILN_CALL* drop_upgrade)(const uint8_t* guid);
    /* Tick thread: takes up to `capacity` waiting rows, oldest first; returns how many. */
    uint32_t(KILN_CALL* take_upgrades)(KilnContainerUpgrade* out, uint32_t capacity);
    /* Any thread: 1 when upgrades work here, else 0 and why. */
    uint32_t(KILN_CALL* upgrade_status)(char* why, uint32_t capacity);
} KilnContainersInternalApi;

} /* extern "C" */
