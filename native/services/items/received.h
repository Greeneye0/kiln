// SPDX-License-Identifier: MIT
// kiln.items.received v1 (kiln_items_received.h, 0.2.0-dev.32.11): every item that enters a player's inventories, read
// at the game's inventory commit. The rule is received_logic.h's; this file reads the game (received.cpp). v2
// (0.2.0-dev.32.11): the item a declared replacement took the place of (ReplacedDecl), in 96-byte rows (listen_v2).
#pragma once
#include <cstdint>

#include "kiln_api.h"
#include "services/kiln_items_received.h"

namespace kitems {

// The table items.cpp registers.
extern const KilnItemsReceivedApi kReceivedTable;

struct Access;
// Whose inventory page this is, read through a game transaction's own accessors: the first entity up its OwnerRelationship
// with an InventorySetup that is no item entity (a chest, a station, a player), as every received row names its holder.
// False when none is found. Reads game memory: the caller has the guard (containers.cpp).
bool inventory_holder(const Access& a, uint32_t inventory, uint32_t* holder, bool* player);

// Tick thread, Pre: the step this sim step's commits belong to, then the rows queued in the last one to the listeners.
// After the results of kiln.items' own requests (deliver()), so a mod sees its Move's result before the rows it made.
void received_set_step(uint64_t step);
void received_deliver();
// An owner went away: its listeners end.
void received_cancel_owner(KilnOwner owner, bool drain = true);
// The server world closed: rows still queued are dropped.
void received_world_closed();

// kiln.items' own work: while a scope lives on a thread, the commits it makes there are kiln.items' (BY_KILN), with the
// request's owner and ticket when known. kiln.items' programs open one per request (owner 0 for their own work).
class ReceivedTag {
public:
    ReceivedTag(KilnOwner owner, uint64_t ticket);
    ~ReceivedTag();
    ReceivedTag(const ReceivedTag&) = delete;
    ReceivedTag& operator=(const ReceivedTag&) = delete;

private:
    bool active_;
    KilnOwner owner_;
    uint64_t ticket_;
};

// A replacement kiln.items declared (KILN_ITEMS_REPLACE_LINKED, 0.2.0-dev.32.11): run_give sets it on its thread right
// around the commit of that request's transaction, after it checked the old item against the slot and Kiln's own stamp,
// and clears it in a __finally (a fault inside the commit unwinds through it; a C++ destructor would not run there). The
// hook links the new item's rows to the old item only when that commit's op list itself shows its exact removal from the
// same player (received_logic.h). Nothing else sets it.
struct ReplacedDecl {
    KilnEntity holder = 0;  // the request's entity
    uint32_t pide = 0;      // the old item entity
    uint32_t stamp = 0;     // its stamp, Kiln's own (checked equal to the request's)
    uint32_t item = 0;      // the old item
    uint64_t slot = 0;      // its slot
    uint32_t new_item = 0;  // the item created in its place
};
void replaced_begin(const ReplacedDecl& d);
void replaced_end();
// True while a declaration is set on this thread (tests: never left set).
bool replaced_tag_open();
// The same as a scope, for code with no structured-exception frame between it and the commit (tests).
class ReplacedTag {
public:
    ReplacedTag(KilnEntity holder, uint32_t pide, uint32_t stamp, uint32_t item, uint64_t slot, uint32_t new_item) {
        replaced_begin(ReplacedDecl{holder, pide, stamp, item, slot, new_item});
    }
    ~ReplacedTag() { replaced_end(); }
    ReplacedTag(const ReplacedTag&) = delete;
    ReplacedTag& operator=(const ReplacedTag&) = delete;
};

// The hook's body around one commit: reads `tx`, calls `original(tx)` exactly once, queues the rows. Tests call it with a
// fake commit; the installed hook calls it with the rest of kiln.hooks' chain.
using CommitFn = void (*)(void* tx);
void received_on_commit(void* tx, CommitFn original);

}  // namespace kitems
