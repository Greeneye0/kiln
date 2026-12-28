// SPDX-License-Identifier: MIT
// gate: binder itemState inventoryState (kiln.items' engine: the inventory transaction the binders' actions run)
// kiln.items: calls into the game's inventory code. Plain data only (no destructors), so every entry point can wrap
// its body in __try. Layouts: docs/re/items.md (svn 1285601, cross-checked against EMF 0.3.3's notes for 1269579 /
// 1273043, MIT).
#include "engine.h"
#include "containers.h"
#include "game_functions/content.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "history.h"
#include "instances.h"
#include "pide.h"
#include "received.h"
#include "upgrade_logic.h"
#include "equip_logic.h"
#include "storage_guard.h"
#include "xfer_logic.h"
#include "slotmove_logic.h"

#include <windows.h>

#include <atomic>
#include <new>
#include <cstdio>
#include <cstring>
#include <vector>

#include "xfer.h"
#include "item_info.h"
#include "services/kiln_types.h"

namespace kitems {

Engine E;

void gate_features() {}

const char* const kAccNames[A_COUNT] = {"Fuel",     "Inventory",         "InventoryEmptyState", "InventorySetup",
                                        "ItemState", "OwnerRelationship", "SlotSelection"};
const uint32_t kAccHashes[A_COUNT] = {0x04182abbu, 0xb19528a9u, 0x37c4cfe7u, 0xc24df82au,
                                      0x3a2fac75u, 0xd7361788u, 0x34bc3e2fu};

namespace {

namespace gf = kiln::gate::functions;

// Thread-local fault / commit-error latches for guarded engine entry points (POD-safe inside /EHa __try frames).
thread_local bool t_gf_faulted = false;
thread_local KilnResult t_gf_commit_status = KILN_OK;

template <typename T>
inline bool gf_ok(const gf::CallResult<T>& r) noexcept {
    if (r.status == KILN_GF_ERR_FAULTED) t_gf_faulted = true;
    return r.ok();
}

inline bool gf_tx_open(uint8_t* tx, const uint8_t* setup) noexcept {
    const auto r1 = gf::items::inventoryTxCtor::call(items_owner(), tx);
    if (!gf_ok(r1)) return false;
    const auto r2 = gf::items::inventoryTxInit::call(items_owner(), tx, setup);
    if (!gf_ok(r2)) return false;
    return true;
}

inline bool gf_tx_commit(uint8_t* tx) noexcept {
    const auto r = gf::items::inventoryCommit::call(items_owner(), tx);
    t_gf_commit_status = r.status;
    return gf_ok(r);
}

inline void gf_tx_rollback(uint8_t* tx) noexcept {
    gf_ok(gf::items::inventoryRollback::call(items_owner(), tx));
}

inline void gf_tx_free(uint8_t* tx) noexcept {
    gf_ok(gf::items::inventoryFreeArrays::call(items_owner(), tx));
}

void KILN_CALL gf_commit_thunk(void* tx) {
    gf_tx_commit(static_cast<uint8_t*>(tx));
}

template <typename T>
T rd(const void* p, int64_t off) {
    T v;
    std::memcpy(&v, static_cast<const uint8_t*>(p) + off, sizeof v);
    return v;
}

void say(char* why, const char* text) {
    if (!why) return;
    std::snprintf(why, 160, "%s", text);
}

// ---- inventory trees ----
// The 8-slot inventories under an InventorySetup: links in order until entity 0; Virtual (5) links are expanded.
struct Tree {
    KilnEntity ids[KILN_ITEMS_MAX_INVENTORIES];
    uint8_t cats[KILN_ITEMS_MAX_INVENTORIES];
    uint8_t links[KILN_ITEMS_MAX_INVENTORIES];
    uint32_t n;
};

using SetupOf = const uint8_t* (*)(const void* ctx, KilnEntity e);

// The component reader and exact chest moves supply incomplete. Other transactions keep their best-effort walk.
void walk(const uint8_t* setup, SetupOf get, const void* ctx, Tree* t, int depth, int outer_link, bool* incomplete = nullptr) {
    for (int k = 0; k < 16; ++k) {
        const KilnEntity id = rd<uint32_t>(setup, 4 * k);
        if (id == 0) break;
        const uint8_t cat = setup[0x40 + k];
        const int link = outer_link >= 0 ? outer_link : k;
        if (cat == 5) {  // Virtual: another InventorySetup
            const auto* inner = depth < 3 ? get(ctx, id) : nullptr;
            // A player root reached through a Virtual link is another inventory owner, not a page.
            if (incomplete && (!inner || !inner[E.setup_initialized] ||
                               (id <= kMaxPlayer && (inner[kSetupFlags] & 1u)))) *incomplete = true;
            if (inner) walk(inner, get, ctx, t, depth + 1, link, incomplete);
            continue;
        }
        bool dup = false;
        for (uint32_t j = 0; j < t->n; ++j) dup = dup || t->ids[j] == id;
        if (dup) continue;
        if (t->n >= KILN_ITEMS_MAX_INVENTORIES) {
            if (incomplete) *incomplete = true;
            continue;
        }
        t->ids[t->n] = id;
        t->cats[t->n] = cat;
        t->links[t->n] = static_cast<uint8_t>(link);
        ++t->n;
    }
}

// ---- inside the program: other-entity accessors ----
void* other(const Access& a, Acc which, KilnEntity e) {
    if (!a.acc[which]) return nullptr;  // an accessor the transaction lacks (a game transfer's Fuel): never passed to the game
    PtrSize ps{};
    if (!gf_ok(gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[which], e))) return nullptr;
    return ps.ptr;
}

const uint8_t* setup_via_access(const void* ctx, KilnEntity e) {
    return static_cast<const uint8_t*>(other(*static_cast<const Access*>(ctx), A_SETUP, e));
}

// ---- on the tick thread: GetComponent ----
struct WorldCtx {
    uintptr_t world;
};

const void* component(uintptr_t world, uint32_t hash, KilnEntity e, uint64_t min_size, bool* incomplete = nullptr) {
    PtrSize ps{};
    if (!gf_ok(gf::world::getComponent::call(items_owner(), &ps, reinterpret_cast<void*>(world), hash, e)) ||
        (ps.ptr && ps.size < min_size)) {
        if (incomplete) *incomplete = true;
        return nullptr;
    }
    return ps.ptr;
}

const uint8_t* setup_via_world(const void* ctx, KilnEntity e) {
    return static_cast<const uint8_t*>(component(static_cast<const WorldCtx*>(ctx)->world, kHashInventorySetup, e,
                                                 kSetupSize));
}

// ---- program iterator checks ----
bool verify_impl(const uint64_t* it, const int* sing, const int* accs, const int* evs, void* ctx, Access* a, bool* ok,
                 char* why) {
    *ok = false;
    a->ctx = ctx;
    a->job = *static_cast<void**>(ctx);
    if (!a->job) return say(why, "program context without a job"), true;
    const auto sr = gf::items::jobStorage::call(items_owner(), a->job);
    if (!gf_ok(sr)) return say(why, "the job storage lookup is unavailable"), true;
    a->storage = sr.value;
    if (!a->storage) return say(why, "the job has no entity storage"), true;
    if (rd<uint8_t>(a->storage, 8) != 0) return say(why, "the program ran in a world that is not the server world"), true;
    a->balancing = reinterpret_cast<void*>(it[sing[0]]);
    a->items = reinterpret_cast<void*>(it[sing[1]]);
    a->attributes = reinterpret_cast<void*>(it[sing[2]]);
    a->knowledge = reinterpret_cast<void*>(it[sing[3]]);
    if (!a->balancing || !a->items || !a->attributes)
        return say(why, "a singleton slot is empty (BalancingRegistry / ItemRegistry / AttributeRegistry)"), true;
    // The item registry slot must hold an item registry: a sane HashMap at registry_items.
    const uint8_t* map = static_cast<const uint8_t*>(a->items) + E.registry_items;
    const uint64_t cap = rd<uint64_t>(map, E.hmap_capacity);
    const uint32_t cnt = rd<uint32_t>(map, E.hmap_count);
    if ((cap & (cap - 1)) != 0 || cnt > cap || cap > (1u << 24))
        return say(why, "the item-registry slot does not hold an item registry (iterator layout?)"), true;
    // Accessors: each is a pointer to the component's u16 type index; match them to names through the world's
    // component map, so the iterator order does not matter.
    void* registry = *static_cast<void**>(a->storage);
    if (!registry) return say(why, "no ECS registry"), true;
    uint16_t want[A_COUNT];
    for (int i = 0; i < A_COUNT; ++i) {
        const uint32_t h = kAccHashes[i];
        const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &h);
        if (!gf_ok(mr)) return say(why, "the component map lookup is unavailable"), true;
        const auto* p = static_cast<const uint16_t*>(mr.value);
        if (!p) {
            char b[160];
            std::snprintf(b, sizeof b, "component %s is not in this world", kAccNames[i]);
            return say(why, b), true;
        }
        want[i] = *p;
        a->acc[i] = 0;
    }
    for (int s = 0; s < A_COUNT; ++s) {
        const uint64_t accessor = it[accs[s]];
        if (!accessor) return say(why, "an accessor slot is empty"), true;
        const uint16_t idx = *reinterpret_cast<const uint16_t*>(accessor);
        int hit = -1;
        for (int i = 0; i < A_COUNT; ++i)
            if (want[i] == idx) hit = i;
        if (hit < 0 || a->acc[hit] != 0) {
            char b[160];
            std::snprintf(b, sizeof b, "accessor slot %d has type index %u, which is none of the declared components",
                          accs[s], idx);
            return say(why, b), true;
        }
        a->acc[hit] = accessor;
    }
    a->ev_pickup = reinterpret_cast<void*>(it[evs[0]]);
    a->ev_full = reinterpret_cast<void*>(it[evs[1]]);
    if (a->ev_pickup != a->job || a->ev_full != a->job)
        return say(why, "the events-out slots do not hold the job (iterator layout?)"), true;
    *ok = true;
    return true;
}

// ---- transactions ----
void fill_setup_for(const Access& a, KilnEntity entity, uint8_t flags, uint8_t* s) {
    std::memset(s, 0, kSetupBlock);
    const bool player = entity >= 1 && entity <= kMaxPlayer;
    s[0x00] = flags;
    s[0x01] = 0;  // stock mode: own inventory only
    auto put = [s](int off, const void* v) { std::memcpy(s + off, &v, 8); };
    auto put_acc = [s](int off, uint64_t v) { std::memcpy(s + off, &v, 8); };
    put(0x08, a.ctx);
    put(0x10, a.items);
    put(0x18, a.balancing);   // gem-slot chances for new gear
    put(0x20, a.attributes);  // Fuel attribute
    put_acc(0x28, a.acc[A_SETUP]);
    put_acc(0x30, a.acc[A_INVENTORY]);
    put_acc(0x38, a.acc[A_SLOTSEL]);
    put_acc(0x40, a.acc[A_ITEMSTATE]);
    put_acc(0x48, a.acc[A_OWNER]);
    put_acc(0x50, a.acc[A_SETUP]);   // write accessor: clears links when a container item dies
    put_acc(0x58, a.acc[A_EMPTY]);   // required: commit rolls back without it
    put_acc(0x70, a.acc[A_FUEL]);
    put(0xA0, a.ev_pickup);
    put(0xA8, a.ev_full);
    put(0xC0, player ? a.knowledge : nullptr);  // "item obtained" knowledge only for players
    const uint32_t op = player ? entity : 0;
    std::memcpy(s + E.setup_operator, &op, 4);  // PickupEvent receiver; the source entity (+4) stays 0
}

void fill_setup(const Access& a, const KilnItemsRequest& r, uint8_t flags, uint8_t* s) {
    fill_setup_for(a, r.entity, flags, s);
}

struct Ops {
    const uint8_t* p;
    uint64_t n;
};
Ops ops_of(const uint8_t* tx) { return {rd<const uint8_t*>(tx, E.tx_ops), rd<uint64_t>(tx, E.tx_ops + 8)}; }

void add_change(KilnItemsResult* res, uint64_t slot, uint32_t item, uint32_t amount, uint32_t pide) {
    for (uint32_t i = 0; i < res->change_count; ++i) {
        KilnItemsChange& c = res->changes[i];
        if (c.slot == slot && c.item == item && (pide == 0 || c.pide == pide)) {
            c.amount += amount;
            return;
        }
    }
    if (res->change_count >= KILN_ITEMS_MAX_CHANGES) return;
    KilnItemsChange& c = res->changes[res->change_count++];
    c.slot = slot;
    c.item = item;
    c.amount = amount;
    c.pide = pide;
}

void fail(KilnItemsResult* res, int32_t status, const char* fmt, uint32_t a = 0, uint32_t b = 0) {
    res->status = status;
    std::snprintf(res->message, sizeof res->message, fmt, a, b);
}

// Is `slot` one of the 8-slot inventories under the owner's setup?
bool slot_in_tree(const Access& a, const uint8_t* setup, uint64_t slot) {
    if ((slot >> 40) != 0 || KILN_SLOT_INDEX(slot) > 7) return false;
    Tree t{};
    walk(setup, &setup_via_access, &a, &t, 0, -1);
    for (uint32_t i = 0; i < t.n; ++i)
        if (t.ids[i] == KILN_SLOT_INVENTORY(slot)) return true;
    return false;
}

const uint8_t* stack_at(const Access& a, uint64_t slot) {
    const auto* inv = static_cast<const uint8_t*>(other(a, A_INVENTORY, KILN_SLOT_INVENTORY(slot)));
    return inv ? inv + 12 * KILN_SLOT_INDEX(slot) : nullptr;
}

// An item entity's ItemState flag bits (IsEquipped 1 << 3, HasWeaponGemSlot 1 << 8); false: no readable ItemState.
bool item_state_bits(const Access& a, uint32_t pide, uint16_t* state) {
    PtrSize ps{};
    if (!gf_ok(gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_ITEMSTATE], pide))) return false;
    if (!ps.ptr || ps.size < kItemStateSize) return false;
    *state = rd<uint16_t>(static_cast<const uint8_t*>(ps.ptr), 0x0E);
    return true;
}

// KILN_ITEMS_REPLACE (v7) and KILN_ITEMS_REPLACE_LINKED (0.2.0-dev.32.11): the slot must hold exactly this one item
// entity of `old_item` (REPLACE: the request's item); read before the transaction.
// The re-creation destroys the old item entity, so worn or held gear (a player's equipment slots and the item in hand,
// as moves protect them, or ItemState IsEquipped) is refused; the caller's earlier read may be a step old. REPLACE refuses
// gear with a gem slot here (ItemState HasWeaponGemSlot: a gem in it would be destroyed with its carrier); REPLACE_LINKED
// reads the gem slot itself in the transaction, right before the take (replace_socket_ok); *gem_flag = HasWeaponGemSlot.
// An inventory stack's words (ItemStack: item +0, count +4, item entity +8), as the replace checks read them
struct StackWords {
    uint32_t item, count, pide;
};
StackWords stack_words(const uint8_t* st) { return {rd<uint32_t>(st, 0), rd<uint32_t>(st, 4), rd<uint32_t>(st, 8)}; }

bool replace_source_ok(const Access& a, const KilnItemsRequest& r, uint32_t old_item, bool linked, bool* gem_flag,
                       KilnItemsResult* res) {
    const uint8_t* st = stack_at(a, r.slot);
    if (!st) return fail(res, KILN_ITEMS_SLOT_CHANGED, "inventory %u could not be read", KILN_SLOT_INVENTORY(r.slot)), false;
    const auto [id, cnt, pide] = stack_words(st);
    if (id != old_item || cnt != 1)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds item 0x%08x, not 0x%08x", id, old_item), false;
    if (pide != r.pide)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds item entity %u, not %u", pide, r.pide), false;
    PlayerGuard g;
    player_guard(a, r.entity, &g);
    if (g.is_player && g.protects(r.slot))
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u is worn or held by player %u: unequip it first", pide, r.entity), false;
    uint16_t state = 0;
    if (!item_state_bits(a, pide, &state))
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u has no ItemState to check", pide), false;
    if (state & (1u << 3))  // IsEquipped
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u is worn or held (IsEquipped): unequip it first", pide), false;
    *gem_flag = (state & (1u << 8)) != 0;
    if (!linked && *gem_flag)  // HasWeaponGemSlot
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u has a gem slot: re-creating it would destroy its gem", pide), false;
    return true;
}

// The old item's WeaponGemSlot {ItemStack weaponGem: u32 item, u32 count, u32 item entity} through the program's own
// accessor (Access::socket). Plain data and SEH-guarded: a fault is an unreadable gem slot, never a broken program.
// false: the read faulted. *present: the item entity has the component; w: its first 12 bytes when it has that many.
bool socket_bytes(const Access& a, uint32_t pide, bool* present, uint64_t* size, uint32_t* w) {
    __try {
        PtrSize ps{};
        const auto r = gf::world::readOther::call(items_owner(), &ps, a.storage, a.socket, pide);
        if (!r.ok()) return false;
        *present = ps.ptr != nullptr;
        *size = ps.ptr ? ps.size : 0;
        if (ps.ptr && ps.size >= 12) std::memcpy(w, ps.ptr, 12);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// An item entity's gem slot now, through the program's verified WeaponGemSlot accessor (Access::socket): shared by a
// declared replacement (gem-slot-replace) and a checked take (checked-take), each read in its own transaction right before
// the take. `flagged`: its ItemState HasWeaponGemSlot (or ItemState unreadable). Without the accessor only "no gem slot"
// can be known, and only when the caller accepts that (`strict` false and not flagged). UNREADABLE fills res (REFUSED);
// GEM sets *gem to the gem's item id.
enum class GemSlot { Unreadable, None, Empty, Gem };
GemSlot gem_slot_now(const Access& a, uint32_t pide, bool flagged, bool strict, uint32_t* gem, KilnItemsResult* res) {
    if (!a.socket) {  // no WeaponGemSlot accessor (kiln.items' own registration): only "no gem slot" can be known
        if (flagged || strict)
            return fail(res, KILN_ITEMS_REFUSED, "item entity %u's gem slot cannot be read here (kiln.items' program has no "
                                                 "WeaponGemSlot accessor)", pide), GemSlot::Unreadable;
        return GemSlot::None;
    }
    bool present = false;
    uint64_t size = 0;
    uint32_t w[3] = {};
    if (!socket_bytes(a, pide, &present, &size, w))
        return fail(res, KILN_ITEMS_REFUSED, "reading item entity %u's gem slot faulted", pide), GemSlot::Unreadable;
    if (!present && flagged)
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u has a gem slot by its ItemState but no WeaponGemSlot to read",
                    pide), GemSlot::Unreadable;
    if (!present) return GemSlot::None;
    if (size < 12)
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u's WeaponGemSlot is %u bytes, not an item stack", pide,
                    static_cast<uint32_t>(size)), GemSlot::Unreadable;
    if (w[0] != 0) {
        *gem = w[0];
        return GemSlot::Gem;
    }
    if (w[1] != 0 || (w[2] != 0 && w[2] != 0xFFFFFFFFu))
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u's gem slot holds no gem item but count %u: unreadable",
                    pide, w[1]), GemSlot::Unreadable;
    return GemSlot::Empty;
}

// gem-slot-replace (KILN_ITEMS_REPLACE_LINKED): the old item's gem slot now, read in the transaction right before the take
// (nothing between this read and the game's removeItems): it must be what the request saw (`seen`,
// KILN_ITEMS_REPLACE_SOCKET_*). No gem slot or an empty one: replaced (an empty socket goes with its item entity; nothing
// is in it). A gem in it (it would be destroyed with its carrier) or a gem slot Kiln cannot read: REFUSED. A gem slot the
// request did not name, or none where it named one: SLOT_CHANGED (it changed since the caller looked: read it again).
// `flagged`: the item's ItemState HasWeaponGemSlot, as replace_source_ok read it in this update.
bool replace_socket_ok(const Access& a, const KilnItemsRequest& r, uint32_t seen, bool flagged, KilnItemsResult* res) {
    const uint32_t pide = r.pide;
    uint32_t gem = 0;
    const GemSlot now = gem_slot_now(a, pide, flagged, seen != KILN_ITEMS_REPLACE_SOCKET_NONE, &gem, res);
    if (now == GemSlot::Unreadable) return false;
    if (now == GemSlot::Gem)
        return fail(res, KILN_ITEMS_REFUSED, "item entity %u has a gem (0x%08x) in its gem slot: replacing it would "
                                             "destroy the gem", pide, gem), false;
    if (now == GemSlot::Empty && seen != KILN_ITEMS_REPLACE_SOCKET_EMPTY)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "item entity %u has an empty gem slot the request did not name: read it "
                                                  "again", pide), false;
    if (now == GemSlot::None && seen != KILN_ITEMS_REPLACE_SOCKET_NONE)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "item entity %u has no gem slot now; the request saw an empty one", pide),
               false;
    return true;
}

// checked-take (KILN_ITEMS_TAKE_CHECKED, 0.2.0-dev.32.11): the slot's item `id` / item entity `pide` as run_take's exact
// check read them in this update (nothing of the game's runs between that read, tx_init and this), checked in the take's
// transaction right before removeItems. A plain stack (no item entity) has no gem slot: taken as any exact-slot take (a
// stamp needs an item entity: SLOT_CHANGED). Gear: its stamp, when the request names one, must still be that
// (SLOT_CHANGED); its gem slot must hold no gem (GEM_SOCKETED); a gem slot Kiln cannot read, or no verified accessor at
// all, is REFUSED: a checked take never takes gear blindly.
// take-unchanged (KILN_ITEMS_TAKE_UNMOVED, 0.2.0-dev.32.12): `mark` not 0 is the move mark the read gave the item entity;
// it must still be its mark (history.h): moved since, even back into this slot, is SLOT_CHANGED; the history off by now is
// UNAVAILABLE. Checked with the stamp, before the gem slot.
bool take_check_ok(const Access& a, uint32_t id, uint32_t pide, uint32_t stamp, uint64_t mark, KilnItemsResult* res) {
    if (!pide) {
        if (stamp || mark) return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds a plain stack of 0x%08x, not the item "
                                                                     "entity the read saw", id), false;
        return true;
    }
    if (stamp && stamp_for(pide, id) != stamp)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "item entity %u is not the one the request saw (its stamp is not %u now)",
                    pide, stamp), false;
    if (mark) {
        const int moved = history_check(pide, mark);
        if (moved == 2)
            return fail(res, KILN_ITEMS_UNAVAILABLE, "the move history is off (see kiln.log): item entity %u's moves cannot "
                                                     "be checked", pide), false;
        if (moved != 0)
            return fail(res, KILN_ITEMS_SLOT_CHANGED, "item entity %u moved since the read (it may be back in the same slot): "
                                                      "read it again", pide), false;
    }
    // HasWeaponGemSlot; an unreadable ItemState counts as flagged (fail closed: a WeaponGemSlot must then be read)
    uint16_t state = 0;
    const bool flagged = !item_state_bits(a, pide, &state) || (state & (1u << 8)) != 0;
    uint32_t gem = 0;
    const GemSlot now = gem_slot_now(a, pide, flagged, true, &gem, res);
    if (now == GemSlot::Unreadable) return false;
    if (now == GemSlot::Gem)
        return fail(res, KILN_ITEMS_GEM_SOCKETED, "item entity %u has a gem (0x%08x) in its gem slot: taking it would "
                                                  "destroy the gem; nothing taken", pide, gem), false;
    return true;
}

// The take half of a REPLACE (or REPLACE_LINKED) on the give's transaction: exactly one op 1 (take) of `r.pide` out of
// `r.slot`.
bool replace_take(const Access& a, const KilnItemsRequest& r, uint32_t old_item, uint8_t* tx, KilnItemsResult* res) {
    (void)a;
    Result12 out{};
    const auto rr = gf::items::inventoryRemoveItems::call(items_owner(), &out, tx, r.entity, old_item, r.slot, 1);
    if (!gf_ok(rr)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory removal is unavailable"), false;
    const Ops ops = ops_of(tx);
    uint32_t takes = 0;
    bool exact = true;
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] != 1) continue;
        ++takes;
        if (rd<uint64_t>(op, 0) != r.slot || !op[E.op_emptied] || rd<uint32_t>(op, E.op_pide) != r.pide) exact = false;
    }
    res->game_error = out.error;
    if (out.error) return fail(res, KILN_ITEMS_REFUSED, "the game refused taking the old item (error 0x%02x)", out.error), false;
    if (out.value != 0 || takes != 1 || !exact)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the old item could not be taken from its slot alone (%u take(s))", takes), false;
    return true;
}

// KILN_ITEMS_REPLACE_STACK (1.0, GitHub #416): the slot must hold exactly the stack named, `old_count` of `old_item`, as a
// plain stack (no item entity: 0, or the game's "no entity" 0xFFFFFFFF); read before the transaction, in this update, so
// nothing of the game's runs between this read and the take. Another item or count (a player ate from it since the caller
// read it): SLOT_CHANGED. Gear: REFUSED (KILN_ITEMS_REPLACE_LINKED replaces one piece of gear, checked against its stamp).
bool stack_source_ok(const Access& a, const KilnItemsRequest& r, uint32_t old_item, uint32_t old_count, KilnItemsResult* res) {
    const uint8_t* st = stack_at(a, r.slot);
    if (!st) return fail(res, KILN_ITEMS_SLOT_CHANGED, "inventory %u could not be read", KILN_SLOT_INVENTORY(r.slot)), false;
    const auto [id, cnt, pide] = stack_words(st);
    if (id != old_item) return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds item 0x%08x, not 0x%08x", id, old_item), false;
    if (cnt != old_count) return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds %u, not the %u named", cnt, old_count), false;
    if (pide != 0 && pide != 0xFFFFFFFFu)
        return fail(res, KILN_ITEMS_REFUSED, "the slot holds gear (item entity %u): KILN_ITEMS_REPLACE_LINKED replaces one "
                                             "piece of gear", pide), false;
    return true;
}

// The take half of a REPLACE_STACK on the give's transaction: exactly one take (op 1) of the whole stack out of `r.slot`:
// `old_count` of a plain stack. stack_source_ok read that count in this update, so taking that many there empties it.
bool stack_take(const KilnItemsRequest& r, uint32_t old_item, uint32_t old_count, uint8_t* tx, KilnItemsResult* res) {
    Result12 out{};
    const auto rr = gf::items::inventoryRemoveItems::call(items_owner(), &out, tx, r.entity, old_item, r.slot, old_count);
    if (!gf_ok(rr)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory removal is unavailable"), false;
    const Ops ops = ops_of(tx);
    uint32_t takes = 0;
    bool exact = true;
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] != 1) continue;
        ++takes;
        const uint32_t pide = rd<uint32_t>(op, E.op_pide);
        if (rd<uint64_t>(op, 0) != r.slot || rd<uint32_t>(op, E.op_item) != old_item ||
            rd<uint16_t>(op, E.op_amount) != old_count || (pide != 0 && pide != 0xFFFFFFFFu))
            exact = false;
    }
    res->game_error = out.error;
    if (out.error) return fail(res, KILN_ITEMS_REFUSED, "the game refused taking the old stack (error 0x%02x)", out.error), false;
    if (out.value != 0 || takes != 1 || !exact)
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the old stack could not be taken from its slot alone (%u take(s))", takes),
               false;
    return true;
}

// A REPLACE_LINKED give's commit (createPide inside it, as any give's) with its declaration set on this thread: cleared
// however the commit ends (a fault inside it unwinds through the __finally to run_job's handler).
void commit_replaced(uint8_t* tx, const PideOptions& o, const ReplacedDecl& d) {
    replaced_begin(d);
    __try {
        pide_commit(tx, &gf_commit_thunk, o);
    } __finally {
        replaced_end();
    }
}

// Both gives and recipes report the slot after commit. The game's no-entity word is never an item id or a stamp.
void read_committed_items(const Access& a, KilnItemsResult* res) {
    for (uint32_t i = 0; i < res->change_count; ++i) {
        auto& change = res->changes[i];
        if (const uint8_t* st = stack_at(a, change.slot)) {
            const auto pide = rd<uint32_t>(st, 8);
            change.pide = pide == UINT32_MAX ? 0 : pide;
        }
        change.reserved = stamp_for(change.pide, change.item);
    }
}

void run_give(const Access& a, const Job& job, uint8_t* tx, KilnItemsResult* res) {
    const KilnItemsRequest& r = job.r;
    // REPLACE re-creates the same item; REPLACE_LINKED (0.2.0-dev.32.11) gives a mod's new item in place of a named one,
    // checked against Kiln's own stamp of it, and the commit names it in the new item's items-received row; REPLACE_STACK
    // (1.0, GitHub #416) gives it in place of a whole plain stack, checked against the item and count named (no link)
    const bool linked = (r.flags & KILN_ITEMS_REPLACE_LINKED) != 0;
    const bool stacked = (r.flags & KILN_ITEMS_REPLACE_STACK) != 0;
    const bool recreate = (r.flags & KILN_ITEMS_REPLACE) != 0;
    const bool replace = linked || stacked || recreate;
    const uint32_t old_item = linked || stacked ? job.old_item : r.item;
    if (linked && !instances_on())
        return fail(res, KILN_ITEMS_UNAVAILABLE, "item instances are off: the replaced item's stamp cannot be checked");
    const auto* setup = static_cast<const uint8_t*>(other(a, A_SETUP, r.entity));
    if (!setup) return fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no inventory (no InventorySetup)", r.entity);
    if (!setup[E.setup_initialized])
        return fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u's inventory is not initialized yet", r.entity);
    const auto fr = gf::content::itemRegistryFind::call(items_owner(), r.item, a.items);
    if (!gf_ok(fr)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the item registry lookup is unavailable");
    const auto* info = static_cast<const uint8_t*>(fr.value);
    if (!info) return fail(res, KILN_ITEMS_UNKNOWN_ITEM, "item 0x%08x is not in the item registry", r.item);
    if (r.slot && !slot_in_tree(a, setup, r.slot))
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot (inventory %u) is not one of entity %u's slots",
                    KILN_SLOT_INVENTORY(r.slot), r.entity);
    const bool gear = (rd<uint32_t>(info, E.item_flags) & 2u) != 0;
    if (!storage_accepts(r.entity, r.item, gear, r.slot))
        return fail(res, KILN_ITEMS_FILTERED, "the player storage filter refuses item 0x%08x", r.item);
    if (recreate && !gear)
        return fail(res, KILN_ITEMS_REFUSED, "item 0x%08x is no gear (no item entity to re-create)", r.item);
    if (linked && gear && r.count != 1)
        return fail(res, KILN_ITEMS_REFUSED, "one piece of gear replaces one item: count %u, not 1", r.count);
    if (linked && (!r.slot || !r.pide))
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the replaced item needs its slot and item entity");
    if (stacked && (!r.slot || r.pide))
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the replaced stack needs its slot (and no item entity)");
    bool gem_flag = false;
    if ((linked || recreate) && !replace_source_ok(a, r, old_item, linked, &gem_flag, res)) return;
    if (stacked && !stack_source_ok(a, r, old_item, job.old_count, res)) return;
    // the item named must be the item entity Kiln stamped: a forged, stale or destroyed one's stamp is not its stamp now
    const uint32_t old_stamp = linked ? stamp_for(r.pide, old_item) : 0;
    if (linked && (job.old_stamp == 0 || old_stamp != job.old_stamp))
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "item entity %u is not the item named (stamp %u is not its stamp)", r.pide,
                    job.old_stamp);
    const bool player = r.entity >= 1 && r.entity <= kMaxPlayer;
    uint8_t flags = 0;
    if ((r.flags & KILN_ITEMS_NOTIFY) && player) flags |= 0x01;  // PickupEvent + "+N" popup
    if ((r.flags & KILN_ITEMS_NO_MERGE) || replace) flags |= 0x80;
    alignas(16) uint8_t s[kSetupBlock];
    fill_setup(a, r, flags, s);
    if (t_gf_faulted) return;
    if (!gf_tx_open(tx, s)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    // gem-slot-replace: the old item's gem slot, in this transaction, the last read before the take
    if (linked && !replace_socket_ok(a, r, job.old_socket, gem_flag, res)) {
        if (t_gf_faulted) return;
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        res->change_count = 0;
        return;
    }
    if (t_gf_faulted) return;
    // nothing of the give runs when the take is not exact: roll the take back
    if (replace && !(stacked ? stack_take(r, old_item, job.old_count, tx, res) : replace_take(a, r, old_item, tx, res))) {
        if (t_gf_faulted) return;
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        res->change_count = 0;
        return;
    }
    OptU32 level{r.level, static_cast<uint8_t>((r.flags & KILN_ITEMS_LEVEL) ? 1 : 0), {}};
    OptU8 rarity{r.rarity, static_cast<uint8_t>((r.flags & KILN_ITEMS_RARITY) ? 1 : 0)};
    OptF32 fuel{0.0f, 0, {}};
    Result12 out{};
    const auto ar = gf::items::inventoryAddItems::call(items_owner(), &out, tx, r.entity, r.slot, r.item, r.count, &level, &rarity, &fuel);
    if (!gf_ok(ar)) {
        if (t_gf_faulted) return;
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        res->change_count = 0;
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory add is unavailable");
    }
    const Ops ops = ops_of(tx);
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] == 0 && !storage_accepts(r.entity, rd<uint32_t>(op, E.op_item), gear, rd<uint64_t>(op, 0))) {
            gf_tx_rollback(tx);
            gf_tx_free(tx);
            return fail(res, KILN_ITEMS_FILTERED, "the add would exceed the player storage's filter or slots");
        }
    }
    uint32_t queued = 0;
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] != 0) continue;  // op 0 = stack put into slot
        const uint32_t amount = rd<uint16_t>(op, E.op_amount);
        queued += amount;
        add_change(res, rd<uint64_t>(op, 0), rd<uint32_t>(op, E.op_item), amount, 0);
    }
    const uint32_t remaining = out.error ? r.count : (out.value > r.count ? r.count : out.value);
    res->done = r.count - remaining;
    res->game_error = out.error;
    const bool dry = (r.flags & KILN_ITEMS_DRY_RUN) != 0;
    const bool all = (r.flags & KILN_ITEMS_ALL_OR_NOTHING) != 0 || replace;  // a replace is both halves or neither
    const bool commit = out.error == 0 && res->done > 0 && !(all && remaining > 0) && !dry;
    bool commit_ok = true;
    if (commit) {
        PideOptions o;
        o.flags = r.flags;
        o.unlock = r.unlock;
        o.item = r.item;
        o.dye = job.dye;
        o.durability = job.durability;
        t_gf_commit_status = KILN_OK;
        if (linked)  // the commit hook names the old item in the new item's rows only if this commit's op list takes exactly it
            commit_replaced(tx, o, ReplacedDecl{r.entity, r.pide, old_stamp, old_item, r.slot, r.item});
        else
            pide_commit(tx, &gf_commit_thunk, o);  // createPide runs inside the commit
        if (t_gf_faulted) return;
        commit_ok = t_gf_commit_status == KILN_OK;
        if (!commit_ok) gf_tx_rollback(tx);
    } else {
        gf_tx_rollback(tx);
    }
    gf_tx_free(tx);
    if (t_gf_faulted) return;
    if (!commit_ok) {
        res->done = 0;
        res->change_count = 0;
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
    }
    if (out.error) {
        res->done = 0;
        res->change_count = 0;
        return fail(res, KILN_ITEMS_REFUSED, "the game refused it (error 0x%02x)", out.error);
    }
    if (queued != res->done) {  // the op list and the result disagree: report it, trust the game's count
        std::snprintf(res->message, sizeof res->message, "note: %u queued vs %u reported", queued, res->done);
    }
    if (commit && (linked || recreate)) stamp_destroyed(r.pide, old_item);  // v7: the old item entity is gone (a tombstone)
    if (commit && gear) read_committed_items(a, res);
    if (res->done == 0) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_NO_ROOM, "no room for item 0x%08x in entity %u", r.item, r.entity);
    }
    if (remaining > 0 && all) {
        res->done = dry ? res->done : 0;
        if (!dry) res->change_count = 0;
        return fail(res, KILN_ITEMS_NO_ROOM, "only %u of %u fit (all or nothing: nothing given)", r.count - remaining,
                    r.count);
    }
    if (remaining > 0) return fail(res, KILN_ITEMS_PARTIAL, "only %u of %u fit", res->done, r.count);
    res->status = KILN_ITEMS_DONE;
}

// KILN_ITEMS_RECIPE: the game's own recipe result function, with the transaction flag that skips the inputs (0x10). It
// calls addItems per output with no level, rarity or fuel, as crafting does: docs/re/items.md section 10.
void run_recipe(const Access& a, const KilnItemsRequest& r, uint8_t* tx, KilnItemsResult* res) {
    if (!E.recipe_ok || !a.recipes)
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's recipe functions are not available on this build");
    const auto* setup = static_cast<const uint8_t*>(other(a, A_SETUP, r.entity));
    if (!setup) return fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no inventory (no InventorySetup)", r.entity);
    if (!setup[E.setup_initialized])
        return fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u's inventory is not initialized yet", r.entity);
    const auto rfr = gf::content::recipeFind::call(items_owner(), r.item, a.recipes);
    if (!gf_ok(rfr)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the recipe registry lookup is unavailable");
    const auto* recipe = static_cast<const uint8_t*>(rfr.value);
    if (!recipe) return fail(res, KILN_ITEMS_UNKNOWN_ITEM, "recipe 0x%08x is not in the recipe registry", r.item);
    alignas(8) uint8_t station[64] = {};
    if (!recipe_station(E.recipe_layout, recipe, station, sizeof station))
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the recipe station-argument layout is unavailable on this build");
    uint8_t flags = 0x10;  // no inputs
    if ((r.flags & KILN_ITEMS_NOTIFY) && r.entity >= 1 && r.entity <= kMaxPlayer) flags |= 0x01;
    if (r.flags & KILN_ITEMS_NO_MERGE) flags |= 0x80;
    alignas(16) uint8_t s[kSetupBlock];
    fill_setup(a, r, flags, s);
    if (!gf_tx_open(tx, s)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    const uint64_t no_inputs[2] = {};
    // The station's state, as the recipe wants it: {u32 level; bool has} x 3 (level, comfort, server progress), u16
    // happy NPCs, bool has. No station here, and these checks are not what this path is for.

    const auto rar = gf::items::recipeApply::call(items_owner(), tx, recipe, no_inputs, ~0ull, station,
                                                  reinterpret_cast<const uint32_t*>(recipe + E.recipe_layout.workshop), r.entity,
                                                  static_cast<int32_t>(r.count));
    if (!gf_ok(rar)) {
        if (t_gf_faulted) return;
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's recipe apply is unavailable");
    }
    const uint32_t rc = rar.value;
    const Ops ops = ops_of(tx);
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] == 0) add_change(res, rd<uint64_t>(op, 0), rd<uint32_t>(op, E.op_item), rd<uint16_t>(op, E.op_amount), 0);
    }
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] == 0 && !storage_accepts(r.entity, rd<uint32_t>(op, E.op_item), false, rd<uint64_t>(op, 0))) {
            gf_tx_rollback(tx);
            gf_tx_free(tx);
            res->change_count = 0;
            return fail(res, KILN_ITEMS_FILTERED, "recipe outputs fail the player storage filter");
        }
    }
    res->game_error = rc;
    const bool dry = (r.flags & KILN_ITEMS_DRY_RUN) != 0;
    bool commit_ok = true;
    if (rc == 0 && !dry) {
        commit_ok = gf_tx_commit(tx);
        if (t_gf_faulted) return;
        if (!commit_ok) gf_tx_rollback(tx);
    } else {
        gf_tx_rollback(tx);
    }
    gf_tx_free(tx);
    if (t_gf_faulted) return;
    if (!commit_ok) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
    }
    if (rc != 0) {
        res->change_count = 0;
        if (rc == 2) return fail(res, KILN_ITEMS_NO_ROOM, "no room for the outputs of recipe 0x%08x in entity %u", r.item, r.entity);
        return fail(res, KILN_ITEMS_REFUSED, "the game refused the recipe (%u)", rc);
    }
    res->done = r.count;
    if (!dry) read_committed_items(a, res);
    res->status = KILN_ITEMS_DONE;
}

// `stamp`: KILN_ITEMS_TAKE_CHECKED's KilnItemsCheckedTakeRequest.stamp (0 = none); `mark`: KILN_ITEMS_TAKE_UNMOVED's
// KilnItemsUnmovedTakeRequest.mark (0 = none, take-unchanged)
void run_take(const Access& a, const KilnItemsRequest& r, uint32_t stamp, uint64_t mark, uint8_t* tx, KilnItemsResult* res) {
    const bool checked = (r.flags & KILN_ITEMS_TAKE_CHECKED) != 0;
    if (checked && stamp && !instances_on())
        return fail(res, KILN_ITEMS_UNAVAILABLE, "item instances are off: the taken item's stamp cannot be checked");
    const auto* setup = static_cast<const uint8_t*>(other(a, A_SETUP, r.entity));
    if (!setup) return fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no inventory (no InventorySetup)", r.entity);
    const bool exact = (r.flags & KILN_ITEMS_EXACT_SLOT) != 0;
    uint32_t seen_id = 0, seen_pide = 0;  // checked-take: the exact slot's item and item entity as read here
    if (r.slot) {
        if (!slot_in_tree(a, setup, r.slot))
            return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot is not one of entity %u's inventory slots", r.entity);
        if (exact) {
            const uint8_t* st = stack_at(a, r.slot);
            if (!st) return fail(res, KILN_ITEMS_SLOT_CHANGED, "inventory %u could not be read", KILN_SLOT_INVENTORY(r.slot));
            const uint32_t id = rd<uint32_t>(st, 0), cnt = rd<uint32_t>(st, 4);
            const Stack cell{r.slot, id, cnt, rd<uint32_t>(st, 8)};
            // Both of the game's "no item entity" words are a plain stack, as Items.Read says (checked or not: a plain
            // exact-slot take of an item cost counts the whole stack too)
            const uint32_t pide = pide_of(cell);
            if (id != r.item || cnt == 0)
                return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds item 0x%08x, not 0x%08x", id, r.item);
            if (r.pide && pide != (r.pide == 0xFFFFFFFFu ? 0u : r.pide))
                return fail(res, KILN_ITEMS_SLOT_CHANGED, "the slot holds item entity %u, not %u", pide, r.pide);
            const uint32_t have = pide ? 1 : cnt;
            if (have < r.count) return fail(res, KILN_ITEMS_NOT_ENOUGH, "the slot holds %u, not %u", have, r.count);
            seen_id = id;
            seen_pide = pide;
        }
    }
    alignas(16) uint8_t s[kSetupBlock];
    fill_setup(a, r, 0, s);
    if (t_gf_faulted) return;
    if (!gf_tx_open(tx, s)) return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    // checked-take: the slot's item entity (stamp, gem slot) in this transaction, the last read before the removal
    if (checked && !(exact && r.slot && take_check_ok(a, seen_id, seen_pide, stamp, mark, res))) {
        if (t_gf_faulted) return;
        if (!exact || !r.slot) fail(res, KILN_ITEMS_REFUSED, "a checked take needs an exact slot");
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        res->change_count = 0;
        return;
    }
    if (t_gf_faulted) return;
    Result12 out{};
    const auto rr = gf::items::inventoryRemoveItems::call(items_owner(), &out, tx, r.entity, r.item, r.slot, r.count);
    if (!gf_ok(rr)) {
        if (t_gf_faulted) return;
        gf_tx_rollback(tx);
        gf_tx_free(tx);
        res->change_count = 0;
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory removal is unavailable");
    }
    const Ops ops = ops_of(tx);
    bool off_slot = false;
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (op[E.op_type] != 1) continue;  // op 1 = take (pide destroyed when the stack empties)
        const uint64_t slot = rd<uint64_t>(op, 0);
        if (exact && slot != r.slot) off_slot = true;
        const uint32_t gone = op[E.op_emptied] ? rd<uint32_t>(op, E.op_pide) : 0;
        add_change(res, slot, rd<uint32_t>(op, E.op_item), rd<uint16_t>(op, E.op_amount), gone == 0xFFFFFFFFu ? 0 : gone);
    }
    const uint32_t missing = out.error ? r.count : (out.value > r.count ? r.count : out.value);
    res->game_error = out.error;
    const bool dry = (r.flags & KILN_ITEMS_DRY_RUN) != 0;
    const bool commit = out.error == 0 && missing == 0 && !off_slot && !dry;
    bool commit_ok = true;
    if (commit) {
        commit_ok = gf_tx_commit(tx);
        if (t_gf_faulted) return;
        if (!commit_ok) gf_tx_rollback(tx);
    } else {
        gf_tx_rollback(tx);
    }
    gf_tx_free(tx);
    if (t_gf_faulted) return;
    if (!commit_ok) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
    }
    // v4: the stamps of the item entities the take destroys (tombstones from now on), or would destroy (dry run)
    for (uint32_t i = 0; i < res->change_count; ++i)
        res->changes[i].reserved = commit ? stamp_destroyed(res->changes[i].pide, res->changes[i].item)
                                          : stamp_for(res->changes[i].pide, res->changes[i].item);
    if (out.error) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_REFUSED, "the game refused it (error 0x%02x)", out.error);
    }
    if (off_slot) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_SLOT_CHANGED, "the game would have taken from other slots; nothing taken");
    }
    if (missing > 0) {
        res->change_count = 0;
        return fail(res, KILN_ITEMS_NOT_ENOUGH, "only %u of %u there; nothing taken", r.count - missing, r.count);
    }
    res->done = r.count;
    res->status = KILN_ITEMS_DONE;
}

// ---- reading ----
void read_impl(uintptr_t world, void* registry, KilnEntity e, ReadOut* out) {
    const WorldCtx wc{world};
    out->incomplete = false;
    // A successful lookup with no component is the normal missing-root case.
    const auto* setup = static_cast<const uint8_t*>(component(world, kHashInventorySetup, e, kSetupSize, &out->incomplete));
    out->found = setup != nullptr;
    if (!setup) return;
    KilnItemsInventory& inf = out->info;
    inf.entity = e;
    inf.initialized = setup[E.setup_initialized];
    inf.setup_flags = setup[kSetupFlags];
    inf.generic_slots = setup[0x51];
    inf.available_slots = setup[0x52];
    Tree t{};
    walk(setup, &setup_via_world, &wc, &t, 0, -1, &out->incomplete);
    inf.inventory_count = t.n;
    inf.slot_total = 8 * t.n;
    for (uint32_t i = 0; i < t.n; ++i) {
        inf.inventories[i] = t.ids[i];
        inf.categories[i] = t.cats[i];
        const auto* inv = static_cast<const uint8_t*>(component(world, kHashInventory, t.ids[i], kInventorySize));
        if (!inv) out->incomplete = true;
        for (uint32_t k = 0; k < 8; ++k) {
            KilnItemsSlot sl{};
            sl.slot = KILN_SLOT_ID(t.ids[i], k);
            sl.link = t.links[i];
            sl.category = t.cats[i];
            sl.rarity = 0xFF;
            if (inv) {
                const uint8_t* st = inv + 12 * k;
                sl.item = rd<uint32_t>(st, 0);
                sl.count = rd<uint32_t>(st, 4);
                sl.pide = rd<uint32_t>(st, 8);
                if (sl.pide == 0xFFFFFFFFu) sl.pide = 0;  // "no entity"
            }
            if (sl.item && sl.count) {
                ++inf.used_slots;
                if (registry) {
                    const auto fr = gf::content::itemRegistryFind::call(items_owner(), sl.item, registry);
                    if (gf_ok(fr) && fr.value) {
                        const auto* info = static_cast<const uint8_t*>(fr.value);
                        sl.rarity = info[0x17];
                        if (rd<uint32_t>(info, E.item_flags) & 2u) sl.flags |= KILN_ITEMS_SLOT_GEAR;
                    }
                    if (t_gf_faulted) return;
                }
                if (sl.pide) {
                    sl.flags |= KILN_ITEMS_SLOT_GEAR;
                    if (!out->no_stamp) sl.reserved = stamp_for(sl.pide, sl.item);  // v4: its stamp, at this read
                    if (const auto* is = static_cast<const uint8_t*>(component(world, kHashItemState, sl.pide,
                                                                                kItemStateSize))) {
                        sl.state = rd<uint16_t>(is, 0x0E);
                        sl.rarity = is[0x10];
                        sl.level = is[0x11];
                        if (sl.state & (1u << 3)) sl.flags |= KILN_ITEMS_SLOT_EQUIPPED;
                        if (sl.state & (1u << 0)) sl.flags |= KILN_ITEMS_SLOT_BROKEN;
                    }
                }
            }
            if (out->written < out->capacity) out->slots[out->written++] = sl;
        }
    }
}

bool matches(uintptr_t world, KilnEntity e, uint32_t flags) {
    const auto* setup = static_cast<const uint8_t*>(component(world, kHashInventorySetup, e, kSetupSize));
    if (!setup || !setup[E.setup_initialized]) return false;
    const uint8_t f = setup[kSetupFlags];
    const bool holder = storage_holder(e);
    if (holder && !(flags & KILN_ITEMS_FIND_PLAYER_STORAGE)) return false;
    const uint32_t kinds = flags & 7u;
    if (!holder && !kinds && (flags & KILN_ITEMS_FIND_PLAYER_STORAGE)) return false;
    if (kinds && !holder) {
        const bool player = (f & 1u) != 0, npc = (f & 2u) != 0;
        const bool ok = ((flags & KILN_ITEMS_FIND_PLAYERS) && player) || ((flags & KILN_ITEMS_FIND_NPCS) && npc) ||
                        ((flags & KILN_ITEMS_FIND_CONTAINERS) && !player && !npc);
        if (!ok) return false;
    }
    if (flags & KILN_ITEMS_FIND_NONEMPTY) {
        const WorldCtx wc{world};
        Tree t{};
        walk(setup, &setup_via_world, &wc, &t, 0, -1);
        for (uint32_t i = 0; i < t.n; ++i) {
            const auto* inv = static_cast<const uint8_t*>(component(world, kHashInventory, t.ids[i], kInventorySize));
            if (!inv) continue;
            for (uint32_t k = 0; k < 8; ++k)
                if (rd<uint32_t>(inv, 12 * k) != 0 && rd<uint32_t>(inv, 12 * k + 4) != 0) return true;
        }
        return false;
    }
    return true;
}

void scan_impl(uintptr_t world, uint32_t flags, KilnEntity* ids, uint32_t capacity, uint32_t* total) {
    const uint8_t* map = reinterpret_cast<const uint8_t*>(world) + E.world_storage + E.storage_entities;
    const uint64_t cap = rd<uint64_t>(map, E.hmap_capacity);
    const uint32_t count = rd<uint32_t>(map, E.hmap_count);
    const auto* bits = rd<const uint64_t*>(map, E.hmap_bits);
    const auto* keys = rd<const uint32_t*>(map, E.hmap_keys);
    *total = 0;
    if (!bits || !keys || (cap & (cap - 1)) != 0 || count > cap || cap > (1ull << 26)) return;
    for (uint64_t k = 0; k < cap; ++k) {
        if (!((bits[k >> 6] >> (k & 63)) & 1)) continue;
        const KilnEntity e = keys[k];
        if (e == 0 || !matches(world, e, flags)) continue;
        if (*total < capacity) ids[*total] = e;
        ++*total;
    }
}

// ---- catalog ----
bool registry_map(void* registry, const uint8_t** map, uint64_t* cap) {
    *map = static_cast<const uint8_t*>(registry) + E.registry_items;
    *cap = rd<uint64_t>(*map, E.hmap_capacity);
    const uint32_t cnt = rd<uint32_t>(*map, E.hmap_count);
    return (*cap & (*cap - 1)) == 0 && cnt <= *cap && *cap <= (1u << 24);
}

// ItemInfo.itemLevelRange on this build (item_info.h, from kiln.types): 0x674 on 26430253 / client 26430625, 0x678 on
// 27054986. Resolved at the first catalog copy (kiln.types loads after kiln.items); -1: the catalog reports no level range.
int64_t level_range_at() {
    static std::atomic<int64_t> at{-2};
    int64_t v = at.load(std::memory_order_acquire);
    if (v == -2) {
        const auto* t = static_cast<const KilnTypesApi*>(
            items_api()->service(KilnStr{KILN_TYPES_SERVICE, sizeof(KILN_TYPES_SERVICE) - 1}, KILN_TYPES_VERSION));
        if (!t) return -1;  // not loaded yet: asked again next time
        v = kitems::item_info::level_range(t);
        at.store(v, std::memory_order_release);
    }
    return v;
}

// ItemInfo.itemClassAlignment on this build (item_info.h, since Kiln 1.0), resolved like the level range. Read on the tick
// thread only (copy_registry's caller).
kitems::item_info::ClassField class_field_now() {
    static kitems::item_info::ClassField f;
    static bool known = false;
    if (known) return f;
    const auto* t = kiln::game_enum::types(items_api());
    if (!t) return {};  // not loaded yet: asked again next time
    f = kitems::item_info::class_field(t);
    known = true;
    return f;
}

void copy_impl(void* registry, RawItem* rows, uint32_t capacity, uint32_t* written) {
    const uint8_t* map;
    uint64_t cap;
    *written = 0;
    if (!registry_map(registry, &map, &cap)) return;
    const auto* bits = rd<const uint64_t*>(map, E.hmap_bits);
    const auto* keys = rd<const uint32_t*>(map, E.hmap_keys);
    const auto* vals = rd<const uint8_t* const*>(map, E.hmap_values);
    if (!bits || !keys || !vals) return;
    const int64_t levels = level_range_at();
    const kitems::item_info::ClassField classes = class_field_now();
    for (uint64_t k = 0; k < cap && *written < capacity; ++k) {
        if (!((bits[k >> 6] >> (k & 63)) & 1)) continue;
        const uint8_t* info = vals[k];
        if (!info) continue;
        RawItem& r = rows[*written];
        std::memset(&r, 0, sizeof r);
        r.id = rd<uint32_t>(info, 0);
        if (r.id != keys[k]) continue;  // map key and ItemInfo.itemId must agree
        std::memcpy(r.guid, info + 4, 16);
        r.max_stack = rd<uint16_t>(info, E.item_max_stack);
        r.rarity = info[0x17];
        r.category = info[0xCC];
        r.equip_slot = info[0x104];
        if (classes.at >= 0) r.item_class = kitems::item_info::class_of(classes, info[classes.at]);
        r.item_flags = rd<uint32_t>(info, E.item_flags);
        r.gear = (r.item_flags & 2u) ? 1 : 0;
        if (levels >= 0) {
            r.level_min = rd<uint32_t>(info, levels);
            r.level_max = rd<uint32_t>(info, levels + 4);
        }
        const auto gr = gf::items::guidToItemId::call(items_owner(), info + 4);
        if (gr.status == KILN_GF_ERR_FAULTED) {
            t_gf_faulted = true;
            return;
        }
        r.guid_id = gr.ok() ? gr.value : r.id;
        // debugName: BlobString {u32 offset from the field itself, u32 length}
        const uint32_t off = rd<uint32_t>(info, 0x820), len = rd<uint32_t>(info, 0x824);
        if (off != 0 && len > 0 && len < sizeof r.name) {
            const char* s = reinterpret_cast<const char*>(info + 0x820 + off);
            bool printable = true;
            for (uint32_t i = 0; i < len; ++i) printable = printable && s[i] > 0x20 && s[i] < 0x7F;
            if (printable) {
                std::memcpy(r.name, s, len);
                r.name_len = static_cast<uint16_t>(len);
            }
        }
        ++*written;
    }
}

// ---- own program registration ----
void register_impl(uintptr_t world, void* desc, int* outcome, char* why) {
    *outcome = 0;
    auto* w = reinterpret_cast<uint8_t*>(world);
    if (w[0] != 0) return say(why, "the world already finalized its programs");
    const uint8_t* storage = w + E.world_storage;
    if (storage[8] != 0) return say(why, "not the server world");
    const uint16_t count = rd<uint16_t>(w, E.program_count);
    if (count >= 0x380 - 1) return say(why, "the program table is full");
    void* registry = *reinterpret_cast<void* const*>(storage);
    if (!registry) return say(why, "no ECS registry");
    for (int i = 0; i < A_COUNT; ++i) {
        const uint32_t h = kAccHashes[i];
        const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &h);
        if (!gf_ok(mr)) return say(why, "component map lookup is unavailable");
        if (!mr.value) {
            char b[160];
            std::snprintf(b, sizeof b, "component %s is not in this world", kAccNames[i]);
            return say(why, b);
        }
    }
    const auto rr = gf::world::registerProgram::call(items_owner(), reinterpret_cast<void*>(world), desc, false);
    if (!gf_ok(rr)) return say(why, "RegisterProgram is unavailable");
    const uint16_t after = rd<uint16_t>(w, E.program_count);
    if (!rr.value || after != count + 1) return say(why, "RegisterProgram refused it (duplicate name?)");
    *outcome = 1;
}


void fail_fuel(KilnItemsFuelResult* res, int32_t status, const char* fmt, uint32_t a = 0) {
    res->status = status;
    std::snprintf(res->message, sizeof res->message, fmt, a);
}

// ---- water: tracked Fuel writes (docs/re/items.md section 12) ----
// A Fuel component is an attribute block: {u32 group; u16 values offset; u8 flags (bit 0: has values); u8 count;
// s32 values[count]}. The attribute registry gives each attribute's index into the values.
struct FuelSlots {
    int32_t cur = -1, max = -1;  // value indices
};

bool fuel_slots(void* attributes, const uint8_t* comp, FuelSlots* fs) {
    if (!comp || !(comp[6] & 1)) return false;
    AttrRef r{};
    if (!gf_ok(gf::items::attrFind::call(items_owner(), &r, kAttrFuel, attributes))) return false;
    if (r.error || !r.desc || rd<uint32_t>(r.desc, 0) != rd<uint32_t>(comp, 0)) return false;
    fs->cur = rd<uint16_t>(r.desc, 0xC);
    AttrRef m{};
    if (!gf_ok(gf::items::attrFind::call(items_owner(), &m, kAttrFuelMax, attributes))) return false;
    if (m.error || !m.desc || rd<uint32_t>(m.desc, 0) != rd<uint32_t>(comp, 0)) return false;
    fs->max = rd<uint16_t>(m.desc, 0xC);
    const uint8_t count = comp[7];
    return fs->cur < count && fs->max < count;
}

int32_t* fuel_values(uint8_t* comp) { return reinterpret_cast<int32_t*>(comp + rd<uint16_t>(comp, 4)); }

int32_t fuel_target(const KilnItemsFuelRequest& r, int32_t cur, int32_t max) {
    const int32_t top = r.limit > 0 && r.limit < max ? r.limit : max;
    int64_t t = cur;
    if (r.flags & KILN_ITEMS_FUEL_FILL) t = top;
    else if (r.flags & KILN_ITEMS_FUEL_ADD) t = static_cast<int64_t>(cur) + r.units;
    else t = r.units;
    const bool raise = (r.flags & KILN_ITEMS_FUEL_FILL) || ((r.flags & KILN_ITEMS_FUEL_ADD) && r.units > 0);
    if (raise && cur >= top) return cur;  // already at or above the level: left as it is
    const int32_t upper = (r.flags & KILN_ITEMS_FUEL_ADD) && r.units < 0 ? max : top;
    if (t < 0) t = 0;
    if (t > upper) t = upper;
    return static_cast<int32_t>(t);
}

// One container. Returns true when it holds water (matched).
bool fuel_one(const Access& a, const KilnItemsFuelRequest& r, KilnEntity e, KilnItemId item, uint64_t slot,
              KilnItemsFuelResult* res) {
    if (!a.acc[A_FUEL]) return false;  // the program's Access always has one (verify_access); never read through a null one
    PtrSize ps{};
    if (!gf_ok(gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[A_FUEL], e))) return false;
    auto* comp = static_cast<uint8_t*>(ps.ptr);
    FuelSlots fs;
    if (!comp || !fuel_slots(a.attributes, comp, &fs)) return false;
    ++res->matched;
    int32_t* v = fuel_values(comp);
    const int32_t before = v[fs.cur], max = v[fs.max];
    const int32_t after = fuel_target(r, before, max);
    if (after == before) return true;
    if (!(r.flags & KILN_ITEMS_FUEL_DRY_RUN)) {
        // The same component through the tracked path: WriteOther marks it written for this job (replication to
        // players, the next save), as the game's own programs do before they change another entity's Fuel.
        const auto tr = gf::items::jobTracker::call(items_owner(), a.job);
        const auto fl = gf::items::jobWriteFlag::call(items_owner(), a.ctx);
        if (!gf_ok(tr) || !gf_ok(fl)) return true;
        PtrSize w{};
        if (!gf_ok(gf::items::writeOther::call(items_owner(), &w, a.storage, tr.value, a.acc[A_FUEL], e, fl.value))) return true;
        if (w.ptr != comp) return true;  // not the block we read: leave it alone
        fuel_values(comp)[fs.cur] = after;
        if (!gf_ok(gf::items::attrChanged::call(items_owner(), comp, a.attributes))) return true;  // the attribute's own formulas: the 0..max clamp
    }
    ++res->changed;
    if (res->change_count < KILN_ITEMS_MAX_FUEL_CHANGES) {
        KilnItemsFuelChange& c = res->changes[res->change_count++];
        c.container = e;
        c.item = item;
        c.slot = slot;
        c.before = before;
        c.after = (r.flags & KILN_ITEMS_FUEL_DRY_RUN) ? after : fuel_values(comp)[fs.cur];
        c.max = max;
    }
    return true;
}

void run_fuel_impl(const Access& a, const KilnItemsFuelRequest& r, KilnItemsFuelResult* res) {
    if (!a.acc[A_FUEL]) return fail_fuel(res, KILN_ITEMS_UNAVAILABLE, "no Fuel accessor to read water through");
    if (!(r.flags & KILN_ITEMS_FUEL_INVENTORIES)) {
        if (!fuel_one(a, r, r.entity, 0, 0, res))
            return fail_fuel(res, KILN_ITEMS_SLOT_CHANGED, "entity %u holds no water (no Fuel)", r.entity);
        res->status = KILN_ITEMS_DONE;
        return;
    }
    const auto* setup = static_cast<const uint8_t*>(other(a, A_SETUP, r.entity));
    if (!setup) return fail_fuel(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no inventory (no InventorySetup)", r.entity);
    if (!setup[E.setup_initialized])
        return fail_fuel(res, KILN_ITEMS_NO_INVENTORY, "entity %u's inventory is not initialized yet", r.entity);
    Tree t{};
    walk(setup, &setup_via_access, &a, &t, 0, -1);
    for (uint32_t i = 0; i < t.n; ++i) {
        const auto* inv = static_cast<const uint8_t*>(other(a, A_INVENTORY, t.ids[i]));
        if (!inv) continue;
        for (uint32_t k = 0; k < 8; ++k) {
            const uint8_t* st = inv + 12 * k;
            const KilnItemId item = rd<uint32_t>(st, 0);
            const KilnEntity pide = rd<uint32_t>(st, 8);
            if (!item || !pide || rd<uint32_t>(st, 4) == 0) continue;
            if (r.item && item != r.item) continue;
            fuel_one(a, r, pide, item, KILN_SLOT_ID(t.ids[i], k), res);
        }
    }
    res->status = KILN_ITEMS_DONE;
}


// ---- moves (v3): docs/re/items.md section 13 ----
const void* other_sized(const Access& a, Acc which, KilnEntity e, uint64_t min_size) {
    if (!a.acc[which]) return nullptr;  // as other()
    PtrSize ps{};
    if (!gf_ok(gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[which], e))) return nullptr;
    return ps.ptr && ps.size >= min_size ? ps.ptr : nullptr;
}

constexpr uint32_t kSelectionSize = 216;  // ecs::SlotSelection

// The slot's stack as the entity's Inventory component holds it right now.
const uint8_t* live_stack(const Access& a, uint64_t slot) {
    if ((slot >> 40) != 0 || KILN_SLOT_INDEX(slot) > 7) return nullptr;
    const auto* inv = static_cast<const uint8_t*>(other_sized(a, A_INVENTORY, KILN_SLOT_INVENTORY(slot), kInventorySize));
    return inv ? inv + 12 * KILN_SLOT_INDEX(slot) : nullptr;
}

// The count in a cell live_stack returned.
uint32_t stack_count(const uint8_t* cell) { return rd<uint32_t>(cell, 4); }

bool read_pages_impl(const Access& a, KilnEntity e, PageSet* out, bool* initialized, bool strict = false) {
    out->n = 0;
    const auto* setup = static_cast<const uint8_t*>(other_sized(a, A_SETUP, e, kSetupSize));
    if (!setup) return false;
    if (initialized) *initialized = setup[E.setup_initialized] != 0;
    out->flags = setup[kSetupFlags];
    Tree t{};
    if (strict) {
        bool incomplete = false;
        walk(setup, [](const void* ctx, KilnEntity id) {
            return static_cast<const uint8_t*>(other_sized(*static_cast<const Access*>(ctx), A_SETUP, id, kSetupSize));
        }, &a, &t, 0, -1, &incomplete);
        if (incomplete || !setup[E.setup_initialized]) return false;
    } else walk(setup, &setup_via_access, &a, &t, 0, -1);
    for (uint32_t i = 0; i < t.n; ++i) {
        out->cat[out->n] = t.cats[i];
        Page& pg = out->p[out->n++];
        pg = Page{};
        pg.entity = t.ids[i];
        const auto* inv = static_cast<const uint8_t*>(other_sized(a, A_INVENTORY, t.ids[i], kInventorySize));
        if (strict && (!inv || storage_contains(t.ids[i]))) return false;
        for (uint32_t k = 0; k < kSlotsPerPage; ++k) {
            Stack& st = pg.s[k];
            st.slot = KILN_SLOT_ID(t.ids[i], k);
            if (!inv) continue;
            st.item = rd<uint32_t>(inv, 12 * k);
            st.count = rd<uint32_t>(inv, 12 * k + 4);
            st.pide = rd<uint32_t>(inv, 12 * k + 8);
        }
    }
    return true;
}

void player_guard_impl(const Access& a, KilnEntity e, PlayerGuard* g) {
    *g = PlayerGuard{};
    const auto* sel = static_cast<const uint8_t*>(other_sized(a, A_SLOTSEL, e, kSelectionSize));
    if (!sel) return;
    const uint32_t bar0 = rd<uint32_t>(sel, 0xa0), bar1 = rd<uint32_t>(sel, 0xa4);
    if (bar0 == 0) return;  // a player's selection always has its first action-bar page
    g->is_player = true;
    g->actionbar[0] = bar0;
    g->actionbar[1] = bar1;
    auto add = [g](uint32_t entity, uint8_t index) {
        if (entity != 0 && index < kSlotsPerPage && g->protect_n < 24) g->protect[g->protect_n++] = KILN_SLOT_ID(entity, index);
    };
    for (uint32_t i = 0; i < 20; ++i) add(rd<uint32_t>(sel, i * 8), sel[i * 8 + 4]);  // equipment
    add(rd<uint32_t>(sel, 0xa8), sel[0xac]);                                          // the item in hand
}

uint32_t read_slots_impl(const Access& a, KilnEntity e, KilnItemsSlot* out, uint32_t capacity) {
    std::vector<PageSet> v(1);
    if (!read_pages_impl(a, e, &v[0], nullptr)) return 0;
    uint32_t n = 0;
    for (uint32_t i = 0; i < v[0].n; ++i) {
        for (uint32_t k = 0; k < kSlotsPerPage; ++k) {
            const Stack& st = v[0].p[i].s[k];
            KilnItemsSlot sl{};
            sl.slot = st.slot;
            sl.link = static_cast<uint8_t>(i);
            sl.rarity = 0xFF;
            if (!is_empty(st)) {
                sl.item = st.item;
                sl.count = st.count;
                sl.pide = pide_of(st);
                const auto fr = gf::content::itemRegistryFind::call(items_owner(), st.item, a.items);
                if (gf_ok(fr) && fr.value) {
                    const auto* info = static_cast<const uint8_t*>(fr.value);
                    sl.rarity = info[0x17];
                    if (rd<uint32_t>(info, E.item_flags) & 2u) sl.flags |= KILN_ITEMS_SLOT_GEAR;
                }
                if (t_gf_faulted) return 0;
                if (sl.pide) {
                    sl.flags |= KILN_ITEMS_SLOT_GEAR;
                    sl.reserved = stamp_for(sl.pide, sl.item);  // v4: its stamp, at this read
                    if (const auto* is = static_cast<const uint8_t*>(other_sized(a, A_ITEMSTATE, sl.pide, kItemStateSize))) {
                        sl.state = rd<uint16_t>(is, 0x0E);
                        sl.rarity = is[0x10];
                        sl.level = is[0x11];
                        if (sl.state & (1u << 3)) sl.flags |= KILN_ITEMS_SLOT_EQUIPPED;
                        if (sl.state & (1u << 0)) sl.flags |= KILN_ITEMS_SLOT_BROKEN;
                    }
                }
            }
            if (n < capacity) out[n] = sl;
            ++n;
        }
    }
    return n < capacity ? n : capacity;
}

void move_why(MoveOutcome* mo, int32_t status, const char* fmt, uint32_t a = 0, uint32_t b = 0) {
    mo->status = status;
    std::snprintf(mo->why, sizeof mo->why, fmt, a, b);
}

const Stack* checked_cell(const PageSet& pages, KilnSlotId slot) {
    for (uint32_t i = 0; i < pages.n; ++i)
        if (pages.p[i].entity == KILN_SLOT_INVENTORY(slot) && KILN_SLOT_INDEX(slot) < kSlotsPerPage)
            return &pages.p[i].s[KILN_SLOT_INDEX(slot)];
    return nullptr;
}

bool matches_witness(const Stack* cell, const KilnItemsSlotWitness& witness) {
    if (!cell) return false;
    if (is_empty(*cell)) return witness.item == 0 && witness.count == 0 && witness.pide == 0 && witness.stamp == 0;
    return cell->item == witness.item && cell->count == witness.count && pide_of(*cell) == witness.pide &&
           (!witness.pide || (witness.stamp && stamp_for(witness.pide, witness.item) == witness.stamp));
}

// One transaction takes 128 slot transfers (a {src, dst} pair per call in an array that cannot grow, docs/re/items.md
// section 31): the call after that fails with this game error.
// kiln-game-value: kept: the transfer's result byte for a full array, 0x27 on all 11 archived builds (lane items-part-3329)
constexpr uint32_t kTxFull = 0x27;

// Whether part of a stack moves by the game's custom-amount call (kiln#415). Never for an item with an item entity: the
// game's put writes it with a count of 1 whatever the amount, so the rest would be gone (one at a time each piece gets a
// slot of its own). Nor for a max stack of 0, whose room is 0 by the amount call and one item per empty slot without it.
bool part_by_amount(bool gear, uint32_t max_stack) {
    return !gear && max_stack != 0 && gf::items::slotTransferAmount::is_resolved();
}

uint32_t move_stack_impl(const Access& a, void* tx, KilnEntity from, uint64_t slot, KilnEntity to, uint32_t count,
                         uint64_t to_slot, bool allow_equipped, bool actionbar, MoveOutcome* mo, const MoveJob* checked = nullptr,
                         uint32_t rule_kind = 0) {
    *mo = MoveOutcome{};
    if (!E.move_ok) return move_why(mo, KILN_ITEMS_UNAVAILABLE, "the game's slot transfer is not available"), 0;
    std::vector<PageSet> sets(2);
    PageSet& fp = sets[0];
    PageSet& tp = sets[1];
    bool init_f = false, init_t = false;
    if (!read_pages_impl(a, from, &fp, &init_f) || !init_f)
        return move_why(mo, KILN_ITEMS_NO_INVENTORY, "entity %u has no initialized inventory", from), 0;
    if (!read_pages_impl(a, to, &tp, &init_t) || !init_t)
        return move_why(mo, KILN_ITEMS_NO_INVENTORY, "entity %u has no initialized inventory", to), 0;
    const uint32_t inv = KILN_SLOT_INVENTORY(slot);
    const Stack* src = checked_cell(fp, slot);
    if (checked && (!matches_witness(src, checked->source) ||
                    (to_slot && !matches_witness(checked_cell(tp, to_slot), checked->destination))))
        return move_why(mo, KILN_ITEMS_SLOT_CHANGED, "the selected source or destination stack changed"), 0;
    if (!src) return move_why(mo, KILN_ITEMS_SLOT_CHANGED, "the slot (inventory %u) is not one of entity %u's slots", inv, from), 0;
    if (is_empty(*src)) return move_why(mo, KILN_ITEMS_SLOT_CHANGED, "the slot holds nothing"), 0;
    const Stack first = *src;
    PlayerGuard gf;
    player_guard_impl(a, from, &gf);
    if (gf.is_player && !allow_equipped && gf.protects(slot))
        return move_why(mo, KILN_ITEMS_REFUSED, "the slot is equipped or held by player %u", from), 0;
    if (gf.is_player && !actionbar && (inv == gf.actionbar[0] || inv == gf.actionbar[1]))
        return move_why(mo, KILN_ITEMS_REFUSED, "the slot is on player %u's action bar", from), 0;
    const auto fr = gf::content::itemRegistryFind::call(items_owner(), first.item, a.items);
    if (!gf_ok(fr)) return move_why(mo, KILN_ITEMS_UNAVAILABLE, "the item registry lookup is unavailable"), 0;
    const auto* info = static_cast<const uint8_t*>(fr.value);
    if (!info) return move_why(mo, KILN_ITEMS_REFUSED, "item 0x%08x is not in the item registry", first.item), 0;
    const uint32_t max_stack = rd<uint16_t>(info, E.item_max_stack);
    const bool gear = pide_of(first) != 0 || (rd<uint32_t>(info, E.item_flags) & 2u) != 0;
    if (checked && gear && !pide_of(first))
        return move_why(mo, KILN_ITEMS_REFUSED, "the selected gear has no item identity"), 0;
    if (!storage_accepts(to, first.item, gear, to_slot))
        return move_why(mo, KILN_ITEMS_FILTERED, "the player storage filter refuses this stack"), 0;
    uint32_t want = count ? count : first.count;
    if (want > first.count) return move_why(mo, KILN_ITEMS_NOT_ENOUGH, "the slot holds %u, not %u", first.count, want), 0;
    bool limited = false;
    if (from != to && rule_kind) {
        const uint32_t keep = xfer_kept_amount(from, first.item, rule_kind);
        if (keep) {
            uint64_t total = 0;
            bool bag = false;
            for (uint32_t i = 0; i < fp.n; ++i) {
                if (fp.cat[i] != kLinkGeneric || fp.p[i].entity == gf.actionbar[0] || fp.p[i].entity == gf.actionbar[1]) continue;
                if (fp.p[i].entity == inv) bag = true;
                for (const auto& s : fp.p[i].s)
                    if (s.item == first.item) total += s.count;
            }
            if (bag && total < uint64_t(keep) + want) {
                if (total <= keep || (checked && to_slot))
                    return move_why(mo, KILN_ITEMS_REFUSED, "a transfer rule keeps %u of this item", keep), 0;
                want = static_cast<uint32_t>(total - keep);
                limited = true;
            }
        }
    }
    // where it may land (issue #109): a person's Generic pages, the worn backpack's included, never an equipment,
    // currency or customization page nor the action bar unless named and allowed (moves.h choose_destination)
    DestRules rules;
    dest_rules_for(a, to, tp, actionbar, info, &rules);
    const bool whole = want == first.count;
    // Part of a stack (kiln#415): the game's custom-amount call moves it in one take and one put per destination slot.
    // Without it (part_by_amount, or a build that has no such call) one item per slot transfer, of which one transaction
    // takes 128.
    const bool by_amount = !whole && part_by_amount(gear, max_stack);
    uint32_t moved = 0;
    bool placed_first = false;
    for (uint32_t guard = 0; guard < 200000 && moved < want; ++guard) {
        if (!read_pages_impl(a, to, &tp, nullptr)) break;
        const uint8_t* cur = live_stack(a, slot);
        const uint32_t before = cur ? stack_count(cur) : 0;  // what the source slot holds
        if (!cur || rd<uint32_t>(cur, 0) != first.item || before == 0) break;
        uint64_t dst = 0;
        const char* refusal = "";
        const uint64_t named = checked || !placed_first ? to_slot : 0;
        const DestKind where = choose_destination(tp.p, tp.cat, tp.n, first.item, max_stack, gear, rules, named, &dst, &refusal);
        if (where == DestKind::Refused) {
            if (moved == 0) {
                mo->status = KILN_ITEMS_REFUSED;
                std::snprintf(mo->why, sizeof mo->why, "%s", refusal);
                return 0;
            }
            break;
        }
        if (where != DestKind::Found || (checked && to_slot && dst != to_slot)) break;
        if (!storage_accepts(to, first.item, gear, dst)) break;
        // What the custom-amount call is asked for: what the slot can take. Never 0 (into an empty cell it would still write
        // the item, with no count); its result value stays 0, so what moved is counted from the source slot.
        uint32_t amount = 0;
        if (by_amount) {
            const Stack* there = checked_cell(tp, dst);
            const uint32_t held = there && !is_empty(*there) ? there->count : 0;
            if (held >= max_stack) break;
            amount = std::min(want - moved, max_stack - held);
        }
        alignas(8) Result12 r[3] = {};
        const auto tr = containers::own_transfer([&] {
            return by_amount ? gf::items::slotTransferAmount::call(items_owner(), &r[0], tx, dst, slot, static_cast<uint16_t>(amount))
                             : gf::items::slotTransfer::call(items_owner(), &r[0], tx, dst, slot, whole ? 0 : 2);
        });
        if (!gf_ok(tr)) {
            if (t_gf_faulted) return 0;
            return move_why(mo, KILN_ITEMS_UNAVAILABLE, "the game's slot transfer is not available"), 0;
        }
        if (r[0].error != 0) {
            mo->error = r[0].error;
            break;
        }
        uint32_t n = r[0].value;
        if (by_amount) {
            const uint8_t* now = live_stack(a, slot);
            const uint32_t after = now ? stack_count(now) : before;
            n = after < before ? before - after : 0;
        }
        if (n == 0) break;
        if (named != 0 && dst == named) mo->named = named;
        moved += n;
        placed_first = true;
    }
    if (moved >= want && limited)
        return move_why(mo, KILN_ITEMS_PARTIAL, "a transfer rule kept the rest of this item"), moved;
    if (moved >= want) return mo->status = KILN_ITEMS_DONE, moved;
    // the transaction's limit, not a lack of room: never say that nothing more fits
    if (moved > 0 && mo->error == kTxFull) {
        const char* why = !whole && !by_amount ? "one call can move at most %u items of part of a stack, not %u"
                                                : "one call moved %u of %u: the game's transaction takes no more";
        return move_why(mo, KILN_ITEMS_PARTIAL, why, moved, want), moved;
    }
    if (moved > 0) return move_why(mo, KILN_ITEMS_PARTIAL, "only %u of %u fit", moved, want), moved;
    if (mo->error) return move_why(mo, KILN_ITEMS_REFUSED, "the game refused the transfer (error 0x%02x)", mo->error), 0;
    if (rules.person) return move_why(mo, KILN_ITEMS_NO_ROOM, "no room in entity %u's backpack for item 0x%08x", to, first.item), 0;
    return move_why(mo, KILN_ITEMS_NO_ROOM, "no room in entity %u for item 0x%08x", to, first.item), 0;
}

void move_fail(KilnItemsMoveResult* res, int32_t status, const char* fmt, uint32_t a = 0, uint32_t b = 0) {
    res->status = status;
    std::snprintf(res->message, sizeof res->message, fmt, a, b);
}

LedgerTotals fill_changes(KilnItemsMoveResult* res, const std::vector<PageSet>& v, std::vector<Change>* all = nullptr) {
    // v: from before, from after, to before, to after
    std::vector<Change> ch(512);
    LedgerTotals t{};
    const size_t n = build_ledger(v[0].p, v[1].p, v[0].n, v[2].p, v[3].p, v[2].n, ch.data(), ch.size(), &t);
    if (all) all->assign(ch.begin(), ch.begin() + static_cast<std::ptrdiff_t>(n));
    res->done = t.done;
    res->stacks = t.stacks;
    for (size_t i = 0; i < n && res->change_count < KILN_ITEMS_MAX_MOVE_CHANGES; ++i) {
        KilnItemsMoveChange& c = res->changes[res->change_count++];
        c.from_slot = ch[i].from_slot;
        c.to_slot = ch[i].to_slot;
        c.item = ch[i].item;
        c.amount = ch[i].amount;
        c.pide = ch[i].pide;
        c.reserved = stamp_for(c.pide, c.item);  // v4: the item entity moves whole, stamp and all
    }
    return t;
}

// KILN_ITEMS_MOVE_AS_PICKUP (0.2.0-dev.32.11): right before the commit of a move that commits, the transaction gets the
// pickup notice the game's own loot-all gives its transactions (docs/re/items.md section 25): the pickup bit, `to` as the
// operator (PickupEvent's receiver), `from` as the source, and for a player the knowledge queue (item-obtained knowledge).
// Only the commit's event step reads them: the move itself ran with operator 0 and no flags like every move, and a move
// that does not commit is never armed (InventoryRollback runs the event step too, with the knowledge queue as it is).
// Only a move into a player is armed (a player entity, as GiveOptions.Notify and the game's own knowledge step test it,
// whose InventorySetup has the IsPlayer flag, as items received tells a player): the game never names a chest as a
// PickupEvent's receiver, so a move into anything else stays a plain move (review-items-received).
void arm_pickup(const Access& a, uint8_t* tx, KilnEntity from, KilnEntity to) {
    uint8_t setup = 0;
    if (!E.pickup_move_ok || to < 1 || to > kMaxPlayer || !setup_flags(a, to, &setup) || !(setup & 1u)) return;
    tx[E.tx_flags] |= E.tx_pickup;
    std::memcpy(tx + E.tx_operator, &to, sizeof to);
    std::memcpy(tx + E.tx_source, &from, sizeof from);
    if (a.knowledge) std::memcpy(tx + E.tx_knowledge, &a.knowledge, sizeof a.knowledge);
}

// A ledger pairs losses with gains. It cannot by itself rule out an extra copy or a change to an unrelated
// stack. Require the exact two deltas and unchanged pages, through the transaction's own accessors.
bool chest_delta(const PageSet& before, const PageSet& after, uint64_t slot, const KilnItemsSlotWitness& item, bool take) {
    if (before.n != after.n || before.flags != after.flags) return false;
    bool found = false;
    for (uint32_t i = 0; i < before.n; ++i) {
        if (before.p[i].entity != after.p[i].entity || before.cat[i] != after.cat[i]) return false;
        for (uint32_t k = 0; k < kSlotsPerPage; ++k) {
            auto want = before.p[i].s[k];
            if (want.slot == slot) {
                found = true;
                if (take) {
                    if (!want.count || (item.pide && want.count != 1)) return false;
                    if (!--want.count) want = {};
                } else if (is_empty(want)) {
                    want = {slot, item.item, 1, item.pide};
                } else {
                    if (want.item != item.item || pide_of(want) || item.pide || want.count == UINT32_MAX) return false;
                    ++want.count;
                }
            }
            if (!within::detail::same(want, after.p[i].s[k])) return false;
        }
    }
    return found;
}

// Inside the open transaction. No payment or interaction, just the one checked slot transfer.
void chest_transfer(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res) {
    const auto& r = job.r;
    const bool deposit = r.from == job.chest.player;
    const char* why = nullptr;
    const int32_t access = check_chest_move(job.chest, deposit ? r.to : r.from, &why);
    if (access != KILN_ITEMS_DONE) return move_fail(res, access, why);
    std::vector<PageSet> v(4);
    auto read = [&](size_t i) {
        return read_pages_impl(a, r.from, &v[i], nullptr, true) && read_pages_impl(a, r.to, &v[i+2], nullptr, true);
    };
    if (!read(0)) return move_fail(res, KILN_ITEMS_UNAVAILABLE, "could not read both inventories completely");
    if ((v[deposit ? 0 : 2].flags & 3u) != 1 || (v[deposit ? 2 : 0].flags & 3u))
        return move_fail(res, KILN_ITEMS_REFUSED, "the inventories do not belong to a player and a storage container");
    for (uint32_t i = 0; i < v[0].n; ++i)
        for (uint32_t j = 0; j < v[2].n; ++j)
            if (v[0].p[i].entity == v[2].p[j].entity)
                return move_fail(res, KILN_ITEMS_REFUSED, "the player and chest share an inventory page");
    PlayerGuard player;
    player_guard_impl(a, job.chest.player, &player);
    if (!player.is_player) return move_fail(res, KILN_ITEMS_UNAVAILABLE, "could not read the player's selected slots");
    if (t_gf_faulted) return;
    MoveOutcome outcome;
    const auto moved = move_stack_impl(a, tx, r.from, r.slot, r.to, 1, r.to_slot, false, false, &outcome, &job);
    if (t_gf_faulted) return;
    res->game_error = outcome.error;
    if (outcome.status != KILN_ITEMS_DONE)
        return move_fail(res, outcome.status == KILN_ITEMS_PARTIAL ? KILN_ITEMS_REFUSED : outcome.status, outcome.why);
    if (moved != 1 || outcome.named != r.to_slot || !read(1) ||
        !chest_delta(v[0], v[1], r.slot, job.source, true) || !chest_delta(v[2], v[3], r.to_slot, job.source, false))
        return move_fail(res, KILN_ITEMS_REFUSED, "rolled back because the two slots did not change exactly as requested");
    if (commit_rolls_back(tx))
        return move_fail(res, KILN_ITEMS_REFUSED, "the game's inventory commit would roll back");
    res->status = KILN_ITEMS_DONE;
}

void run_chest_move(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res, bool* open) {
    res->requested = 1;
    if (!E.commit_guards_ok)
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "could not verify the game's inventory commit checks");
    alignas(16) uint8_t setup[kSetupBlock];
    fill_setup_for(a, 0, 0, setup);
    if (!gf_tx_open(tx, setup))
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    *open = true;
    chest_transfer(a, job, tx, res);
    if (t_gf_faulted) return;
    *open = false; // never abandon this transaction after commit or rollback has begun
    if (res->status == KILN_ITEMS_DONE && !gf_tx_commit(tx)) {
        if (t_gf_faulted) return;
        move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
    }
    if (res->status != KILN_ITEMS_DONE) gf_tx_rollback(tx);
    gf_tx_free(tx);
    if (res->status != KILN_ITEMS_DONE) return;
    res->done = res->stacks = res->change_count = 1;
    auto& c = res->changes[0];
    c.from_slot = job.r.slot;
    c.to_slot = job.r.to_slot;
    c.item = job.source.item;
    c.amount = 1;
    c.pide = job.source.pide;
    c.reserved = job.source.stamp;
}

void run_move_impl(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res) {
    const auto& r = job.r;
    const auto* checked = (r.flags & KILN_ITEMS_MOVE_CHECKED) ? &job : nullptr;
    if (!storage_mutable(r.from) || !storage_mutable(r.to))
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "player storage persistence is unavailable");
    if ((r.from >= 1 && r.from <= 16 && !storage_actor(r.to, r.from)) ||
        (r.to >= 1 && r.to <= 16 && !storage_actor(r.from, r.to)))
        return move_fail(res, KILN_ITEMS_REFUSED, "the storage belongs to another player");
    if (!E.move_ok)
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's slot transfer is not available on this build");
    std::vector<PageSet> v(4);
    bool init_f = false, init_t = false;
    if (!read_pages_impl(a, r.from, &v[0], &init_f) || !init_f)
        return move_fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no initialized inventory", r.from);
    if (!read_pages_impl(a, r.to, &v[2], &init_t) || !init_t)
        return move_fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no initialized inventory", r.to);
    if (r.kind != KILN_MOVE_STACK && storage_contains(r.to)) {
        for (uint32_t i = 0; i < v[0].n; ++i) for (const auto& stack : v[0].p[i].s)
            if (!is_empty(stack) && !storage_accepts(r.to, stack.item, pide_of(stack) != 0))
                return move_fail(res, KILN_ITEMS_FILTERED, "a stack fails the player storage filter");
    }
    const bool dry = (r.flags & KILN_ITEMS_MOVE_DRY_RUN) != 0;
    alignas(16) uint8_t s[kSetupBlock];
    fill_setup_for(a, 0, 0, s);
    if (!gf_tx_open(tx, s))
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    bool canceled = false;
    uint32_t game_error = 0;
    uint64_t named = 0;
    if (r.kind == KILN_MOVE_STACK) {
        MoveOutcome mo;
        const uint32_t moved = move_stack_impl(a, tx, r.from, r.slot, r.to, r.count, r.to_slot,
                                               (r.flags & KILN_ITEMS_MOVE_EQUIPPED) != 0,
                                               (r.flags & KILN_ITEMS_MOVE_ACTIONBAR) != 0, &mo, checked,
                                               (r.flags & KILN_ITEMS_MOVE_SILENT) ? 0u : uint32_t(KILN_TRANSFER_MOVE_ALL));
        if (t_gf_faulted) return;
        res->status = mo.status;
        res->game_error = mo.error;
        std::snprintf(res->message, sizeof res->message, "%s", mo.why);
        const Stack* st = nullptr;
        for (uint32_t i = 0; i < v[0].n && !st; ++i)
            if (v[0].p[i].entity == KILN_SLOT_INVENTORY(r.slot) && KILN_SLOT_INDEX(r.slot) < kSlotsPerPage)
                st = &v[0].p[i].s[KILN_SLOT_INDEX(r.slot)];
        res->requested = r.count ? r.count : (st ? st->count : 0);
        named = mo.named;
        (void)moved;
    } else {
        Result12 out[3] = {};
        xfer_mod_begin((r.flags & KILN_ITEMS_MOVE_SILENT) != 0, dry);
        KilnResult call_status = KILN_OK;
        if (r.kind == KILN_MOVE_QUICK_STACK) {
            const auto qr = gf::items::quickStack::call(items_owner(), &out[0], tx, r.to, r.from, nullptr);
            call_status = qr.status;
        } else {
            PlayerGuard g;
            player_guard_impl(a, r.from, &g);
            if (t_gf_faulted) {
                xfer_mod_end();
                return;
            }
            const bool bar = (r.flags & KILN_ITEMS_MOVE_ACTIONBAR) != 0;
            const auto mr = gf::items::moveAll::call(items_owner(), &out[0], tx, r.from, r.to, 1, (g.is_player && !bar) ? 0 : 1);
            call_status = mr.status;
        }
        canceled = xfer_mod_end();
        if (call_status == KILN_GF_ERR_FAULTED) {
            t_gf_faulted = true;
            return;
        }
        if (call_status != KILN_OK) {
            gf_tx_rollback(tx);
            gf_tx_free(tx);
            return move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's transfer is unavailable");
        }
        game_error = out[0].error;
        res->game_error = game_error;
        res->status = KILN_ITEMS_DONE;
    }
    // what changed, from the inventories themselves (the writes are in place before the commit)
    read_pages_impl(a, r.from, &v[1], nullptr);
    read_pages_impl(a, r.to, &v[3], nullptr);
    if (t_gf_faulted) return;
    std::vector<Change> landed;
    const LedgerTotals totals = fill_changes(res, v, &landed);
    if (r.kind == KILN_MOVE_STACK && (res->status == KILN_ITEMS_DONE || res->status == KILN_ITEMS_PARTIAL)) {
        // Never Done for a stack the target cannot reach (issue #109): every piece must have arrived on a page the
        // destination rules allow (or in the accepted to_slot), and nothing may have left the slot without arriving.
        DestRules rules;
        dest_rules_for(a, r.to, v[3], (r.flags & KILN_ITEMS_MOVE_ACTIONBAR) != 0, nullptr, &rules);
        if (t_gf_faulted) return;
        uint32_t astray = 0;
        for (const Change& c : landed)
            if (!may_land(rules, v[3].p, v[3].cat, v[3].n, c.to_slot, named)) astray += c.amount;
        if (astray || totals.lost) {
            res->status = KILN_ITEMS_REFUSED;
            if (astray)
                std::snprintf(res->message, sizeof res->message,
                              "rolled back: %u item(s) would have landed in a slot of entity %u that it cannot use", astray, r.to);
            else
                std::snprintf(res->message, sizeof res->message,
                              "rolled back: %u item(s) left the slot without arriving in entity %u", totals.lost, r.to);
        }
    }
    if (checked && (res->status == KILN_ITEMS_DONE || res->status == KILN_ITEMS_PARTIAL)) {
        // An engine transfer returning a different landing or item is never safe to report as a checked move.
        bool wrong = landed.empty();
        for (const auto& c : landed)
            wrong |= c.from_slot != r.slot || c.item != job.source.item || c.pide != job.source.pide ||
                     (r.to_slot && c.to_slot != r.to_slot);
        if (wrong) move_fail(res, KILN_ITEMS_REFUSED, "the exact move would not land as requested");
        // All of it went where it should, but the named slot had room for only part of the count: NoRoom, like a
        // named slot that has none (the move is rolled back below, so nothing moves).
        else if (r.to_slot && res->done != res->requested) {
            // Stopped by the transaction's limit, not by the slot's room: Refused, with the reason already in the message
            if (res->game_error == kTxFull) res->status = KILN_ITEMS_REFUSED;
            else move_fail(res, KILN_ITEMS_NO_ROOM, "the named slot has room for %u of the %u", res->done, res->requested);
        }
    }
    for (const Change& c : landed) {
        if (!storage_accepts(r.to, c.item, c.pide != 0, c.to_slot)) {
            res->status = KILN_ITEMS_FILTERED;
            std::snprintf(res->message, sizeof res->message, "the move fails the player storage filter or slot limit");
        }
    }
    const bool ok = res->status == KILN_ITEMS_DONE || res->status == KILN_ITEMS_PARTIAL;
    // A canceled quick stack / move all still commits what a handler moved itself first (shroudlink's `on_transfer`
    // moves are the mods' own, whatever the game's transfer then does); nothing moved: nothing to commit.
    const bool failed = game_error != 0 || (r.kind != KILN_MOVE_STACK && canceled && res->done == 0);
    bool commit_ok = true;
    if (!failed && ok && !dry) {
        if (r.flags & KILN_ITEMS_MOVE_AS_PICKUP) arm_pickup(a, tx, r.from, r.to);  // 0.2.0-dev.32.11: only a move that commits
        commit_ok = gf_tx_commit(tx);
        if (t_gf_faulted) return;
        if (!commit_ok) gf_tx_rollback(tx);
    } else {
        gf_tx_rollback(tx);
    }
    gf_tx_free(tx);
    if (t_gf_faulted) return;
    if (!commit_ok) {
        res->done = 0;
        res->change_count = 0;
        return move_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
    }
    if (r.kind == KILN_MOVE_STACK) {
        if (!ok) {
            res->done = 0;
            res->change_count = 0;
        }
        return;
    }
    if (!ok) { res->done = 0; res->change_count = 0; return; }
    res->canceled = canceled ? 1 : 0;
    if (game_error) {
        res->done = 0;
        res->change_count = 0;
        return move_fail(res, KILN_ITEMS_REFUSED, "the game refused it (error 0x%02x)", game_error);
    }
    if (canceled && res->done == 0) return move_fail(res, KILN_ITEMS_REFUSED, "a transfer rule or handler canceled it");
    if (res->done == 0) return move_fail(res, KILN_ITEMS_NO_ROOM, "nothing moved from entity %u to entity %u", r.from, r.to);
    res->status = KILN_ITEMS_DONE;
}

// ---- the game's own transaction, seen from the quick-stack / move-all hooks ----
// Check each transaction. Two transactions in the same registry can carry different accessors (KR-3B7E).
bool access_from_tx_impl(void* tx, Access* a, TxWhy* why) {
    auto no = [why](TxCheck c, int accessor = -1) {
        why->check = c;
        why->accessor = accessor;
        return false;
    };
    if (!tx || !E.tx_layout_ok || !gf::bound()) return no(TxCheck::NoSymbols);
    auto* w = static_cast<void**>(tx);
    a->ctx = w[0];
    if (!a->ctx) return no(TxCheck::NoContext);
    a->job = *static_cast<void**>(a->ctx);
    if (!a->job) return no(TxCheck::NoJob);
    const auto sr = gf::items::jobStorage::call(items_owner(), a->job);
    if (sr.status == KILN_GF_ERR_FAULTED) return no(TxCheck::Fault);
    if (!sr.ok()) return no(TxCheck::NoSymbols);
    a->storage = sr.value;
    if (!a->storage) return no(TxCheck::NoStorage);
    // the server world only: a hosting client's prediction and client worlds run the player's transfer too
    if (const TxCheck world = world_check(rd<uint8_t>(a->storage, 8)); world != TxCheck::Ok) return no(world);
    a->items = w[1];
    a->balancing = w[2];
    a->attributes = rd<void*>(tx, E.tx_attributes);
    a->acc[A_FUEL] = reinterpret_cast<uint64_t>(w[7]);
    a->acc[A_INVENTORY] = reinterpret_cast<uint64_t>(w[4]);
    a->acc[A_EMPTY] = rd<uint64_t>(tx, E.tx_empty_state);
    a->acc[A_SETUP] = reinterpret_cast<uint64_t>(w[3]);
    a->acc[A_ITEMSTATE] = reinterpret_cast<uint64_t>(w[5]);
    a->acc[A_OWNER] = rd<uint64_t>(tx, E.tx_owner);
    a->acc[A_SLOTSEL] = rd<uint64_t>(tx, E.tx_slot_selection);
    if (!a->items) return no(TxCheck::NoItems);
    void* registry = *static_cast<void**>(a->storage);
    if (!registry) return no(TxCheck::NoRegistry);
    for (int i = 0; i < A_COUNT; ++i) {
        if (!a->acc[i]) {
            if (tx_accessor_optional(i)) continue;  // Fuel: the game's own transfers set none (engine.h)
            return no(TxCheck::NullAccessor, i);
        }
        const uint32_t h = kAccHashes[i];
        const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &h);
        if (mr.status == KILN_GF_ERR_FAULTED) return no(TxCheck::Fault);
        if (!mr.ok()) return no(TxCheck::NoSymbols);
        const auto* p = static_cast<const uint16_t*>(mr.value);
        if (!p || *reinterpret_cast<const uint16_t*>(a->acc[i]) != *p) return no(TxCheck::Accessor, i);
    }
    why->check = TxCheck::Ok;
    return true;
}
}  // namespace

// kiln.items' WeaponGemSlot other-read accessor (engine.h): kept only when its type index is the world's WeaponGemSlot
uint64_t socket_accessor(const Access& a, uint64_t accessor) {
    if (!accessor || !a.storage || !gf::bound()) return 0;
    void* registry = *static_cast<void**>(a.storage);
    if (!registry) return 0;
    const uint32_t h = kHashWeaponGemSlot;
    const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &h);
    const auto* p = mr.ok() ? static_cast<const uint16_t*>(mr.value) : nullptr;
    return p && *reinterpret_cast<const uint16_t*>(accessor) == *p ? accessor : 0;
}

// KILN_ITEMS_TAKE_CHECKED's request (engine.h)
bool checked_take_request_valid(const KilnItemsRequest* r) {
    if (!r || !(r->flags & KILN_ITEMS_TAKE_CHECKED) || !(r->flags & KILN_ITEMS_EXACT_SLOT) || !r->slot) return false;
    const bool unmoved = (r->flags & KILN_ITEMS_TAKE_UNMOVED) != 0;  // take-unchanged (0.2.0-dev.32.12)
    if (r->size < sizeof(KilnItemsCheckedTakeRequest)) return !unmoved && r->size == sizeof(KilnItemsRequest);
    const auto* c = reinterpret_cast<const KilnItemsCheckedTakeRequest*>(r);
    if (c->reserved || (c->stamp && !r->pide)) return false;
    if (r->size < sizeof(KilnItemsUnmovedTakeRequest)) return !unmoved;
    const uint64_t mark = reinterpret_cast<const KilnItemsUnmovedTakeRequest*>(r)->mark;
    return unmoved ? mark != 0 && r->pide != 0 : mark == 0;  // a mark without the flag would go unchecked: refused
}

// KILN_ITEMS_REPLACE_LINKED's request (engine.h)
bool replace_linked_request_valid(const KilnItemsRequest* r) {
    if (!r || !(r->flags & KILN_ITEMS_REPLACE_LINKED) || r->size < sizeof(KilnItemsReplaceRequest)) return false;
    const auto* rr = reinterpret_cast<const KilnItemsReplaceRequest*>(r);
    return r->slot && r->pide && rr->old_item && rr->old_stamp && rr->old_socket <= KILN_ITEMS_REPLACE_SOCKET_EMPTY &&
           !rr->reserved &&
           !rr->ex.reserved[0] && !rr->ex.reserved[1] &&
           !(r->flags & (KILN_ITEMS_RECIPE | KILN_ITEMS_REPLACE | KILN_ITEMS_REPLACE_STACK));
}

// KILN_ITEMS_REPLACE_STACK's request (engine.h)
bool replace_stack_request_valid(const KilnItemsRequest* r) {
    if (!r || !(r->flags & KILN_ITEMS_REPLACE_STACK) || r->size < sizeof(KilnItemsStackReplaceRequest)) return false;
    const auto* rs = reinterpret_cast<const KilnItemsStackReplaceRequest*>(r);
    return r->slot && !r->pide && rs->old_item && rs->old_count >= 1 && rs->old_count <= 100000u && !rs->reserved[0] &&
           !rs->reserved[1] && !rs->ex.reserved[0] && !rs->ex.reserved[1] &&
           !(r->flags & (KILN_ITEMS_RECIPE | KILN_ITEMS_REPLACE | KILN_ITEMS_REPLACE_LINKED));
}

// ---- guarded entry points ----

bool verify_access(const uint64_t* it, const int* sing, const int* accs, const int* evs, void* ctx, Access* a,
                   bool* ok, char* why, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    bool ret = false;
    __try {
        ret = verify_impl(it, sing, accs, evs, ctx, a, ok, why);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        *ok = false;
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        *ok = false;
        return false;
    }
    return ret;
}

bool run_job(const Access& a, const Job& job, uint8_t* tx, KilnItemsResult* res, unsigned long* code) {
    if (!storage_mutable(job.r.entity) || !storage_mutable(KILN_SLOT_INVENTORY(job.r.slot))) {
        fail(res, KILN_ITEMS_UNAVAILABLE, "player storage persistence is unavailable"); return true;
    }
    if (!E.op_layout_ok) {  // every job reads its op list (transaction_layout.h)
        fail(res, KILN_ITEMS_UNAVAILABLE, "the inventory op record's layout did not resolve on this build"); return true;
    }
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        if (job.take) run_take(a, job.r, job.old_stamp, job.mark, tx, res);
        else if (job.r.flags & KILN_ITEMS_RECIPE) run_recipe(a, job.r, tx, res);
        else run_give(a, job, tx, res);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

bool run_fuel(const Access& a, const FuelJob& job, KilnItemsFuelResult* res, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        run_fuel_impl(a, job.r, res);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

bool read_fuel(uintptr_t world, void* attributes, KilnEntity entity, int32_t* current, int32_t* max, bool* found,
               unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        *found = false;
        PtrSize ps{};
        if (gf_ok(gf::world::getComponent::call(items_owner(), &ps, reinterpret_cast<void*>(world), kHashFuel, entity))) {
            auto* comp = static_cast<uint8_t*>(ps.ptr);
            FuelSlots fs;
            if (comp && fuel_slots(attributes, comp, &fs)) {
                const int32_t* v = fuel_values(comp);
                *current = v[fs.cur];
                *max = v[fs.max];
                *found = true;
            }
        }
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        *found = false;
        return false;
    }
    return true;
}

void abandon_tx(uint8_t* tx) {
    (void)gf::items::inventoryRollback::call(items_owner(), tx);
    (void)gf::items::inventoryFreeArrays::call(items_owner(), tx);
}

void tx_op_list(const uint8_t* tx, const uint8_t** ops, uint64_t* count) {
    const Ops o = ops_of(tx);
    *ops = o.p;
    *count = o.n;
}

bool commit_rolls_back(const uint8_t* tx) {
    return (tx[E.tx_guard_flags]&0x40)!=0 ||  // kiln-game-value: sigdb @items/CommitGuards (its pattern pins the rollback bit 0x40)
        (rd<uint64_t>(tx,E.tx_empty_state)==0 && rd<uint64_t>(tx,E.tx_touched_count)!=0);
}

bool read_inventory(uintptr_t world, void* registry, KilnEntity entity, ReadOut* out, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        read_impl(world, registry, entity, out);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

bool scan_inventories(uintptr_t world, uint32_t flags, KilnEntity* ids, uint32_t capacity, uint32_t* total,
                      unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        scan_impl(world, flags, ids, capacity, total);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

bool inventory_matches(uintptr_t world, KilnEntity e, uint32_t flags, bool* match, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        *match = matches(world, e, flags);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

static bool setup_flags_of_impl(uintptr_t world, KilnEntity e, uint8_t* flags) {
    const auto* setup = static_cast<const uint8_t*>(component(world, kHashInventorySetup, e, kSetupSize));
    if (!setup) return false;
    *flags = setup[kSetupFlags];
    return true;
}

bool inventory_setup_flags(uintptr_t world, KilnEntity e, uint8_t* flags) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    bool ok = false;
    __try {
        ok = setup_flags_of_impl(world, e, flags);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    return seh_ok && !gf_fault && ok;
}

bool registry_count(void* registry, uint32_t* count, unsigned long* code) {
    __try {
        const uint8_t* map;
        uint64_t cap;
        *count = registry_map(registry, &map, &cap) ? rd<uint32_t>(map, E.hmap_count) : 0;
        return true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool copy_registry(void* registry, RawItem* rows, uint32_t capacity, uint32_t* written, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        copy_impl(registry, rows, capacity, written);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

bool register_program(uintptr_t world, void* desc, int* outcome, char* why, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        register_impl(world, desc, outcome, why);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

// Upgrades (gear.cpp, v8 package P3): a transaction of ours on the accessors of `a`, operator `entity`, no flags.
bool tx_begin(const Access& a, KilnEntity entity, uint8_t* tx, bool* faulted) {
    alignas(16) uint8_t s[kSetupBlock];
    fill_setup_for(a, entity, 0, s);
    const auto r1 = gf::items::inventoryTxCtor::call(items_owner(), tx);
    if (!r1.ok()) {
        if (faulted && r1.status == KILN_GF_ERR_FAULTED) *faulted = true;
        return false;
    }
    const auto r2 = gf::items::inventoryTxInit::call(items_owner(), tx, s);
    if (!r2.ok()) {
        if (faulted && r2.status == KILN_GF_ERR_FAULTED) *faulted = true;
        return false;
    }
    return true;
}

bool tx_takes_plain_only(const uint8_t* tx) {
    if (!E.op_layout_ok) return false;  // an unread op list is never proved plain
    const Ops ops = ops_of(tx);
    for (uint64_t i = 0; i < ops.n && ops.p; ++i) {
        const uint8_t* op = ops.p + i * E.op_stride;
        if (!upgrade::plain_take(op[E.op_type], op[E.op_emptied], rd<uint32_t>(op, E.op_pide))) return false;
    }
    return true;
}

void dest_rules_for(const Access& a, KilnEntity to, const PageSet& tp, bool actionbar, const uint8_t* info, DestRules* r) {
    *r = DestRules{};
    PlayerGuard g;
    player_guard_impl(a, to, &g);
    r->person = g.is_player || (tp.flags & 0x03) != 0;
    r->actionbar = actionbar;
    if (g.is_player) {
        r->actionbar_pages[0] = g.actionbar[0];
        r->actionbar_pages[1] = g.actionbar[1];
    }
    if (const auto* sel = static_cast<const uint8_t*>(other_sized(a, A_SLOTSEL, to, kSelectionSize)))
        for (uint32_t i = 0; i < kSelectionEquipment; ++i) {
            const uint32_t inv = rd<uint32_t>(sel, i * 8);
            const uint8_t index = sel[i * 8 + 4];
            r->equipment[i] = inv != 0 && index < kSlotsPerPage ? KILN_SLOT_ID(inv, index) : 0;
        }
    if (info) {
        r->item_equip_type = info[0x104];  // ItemInfo EquipmentSlotType (equip.cpp, the catalog)
        r->item_category = info[0xCC];     // ItemInfo category
    }
}

bool read_pages(const Access& a, KilnEntity e, PageSet* out, bool* initialized) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    bool ok = false;
    __try {
        ok = read_pages_impl(a, e, out, initialized);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok || gf_fault) {
        out->n = 0;
        return false;
    }
    return ok;
}

static bool setup_flags_impl(const Access& a, KilnEntity e, uint8_t* flags) {
    const auto* setup = static_cast<const uint8_t*>(other_sized(a, A_SETUP, e, kSetupSize));
    if (!setup) return false;
    *flags = setup[kSetupFlags];
    return true;
}

bool setup_flags(const Access& a, KilnEntity e, uint8_t* flags) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    bool ok = false;
    __try {
        ok = setup_flags_impl(a, e, flags);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    return seh_ok && !gf_fault && ok;
}

void player_guard(const Access& a, KilnEntity e, PlayerGuard* g) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        player_guard_impl(a, e, g);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok || gf_fault) *g = PlayerGuard{};
}

uint32_t move_stack_in(const Access& a, void* tx, KilnEntity from, uint64_t slot, KilnEntity to, uint32_t count,
                       uint64_t to_slot, bool allow_equipped, bool actionbar, MoveOutcome* out, uint32_t rule_kind) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    uint32_t moved = 0;
    __try {
        moved = move_stack_impl(a, tx, from, slot, to, count, to_slot, allow_equipped, actionbar, out, nullptr, rule_kind);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok || gf_fault) {
        move_why(out, KILN_ITEMS_UNAVAILABLE, "the move faulted");
        return 0;
    }
    return moved;
}

uint32_t read_slots(const Access& a, KilnEntity e, KilnItemsSlot* out, uint32_t capacity) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    uint32_t n = 0;
    __try {
        n = read_slots_impl(a, e, out, capacity);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    return (seh_ok && !gf_fault) ? n : 0;
}

namespace {
bool access_from_tx_reads_impl(void* tx, Access* a, TxWhy* why) {
    auto no = [why](TxCheck c, int accessor = -1) {
        why->check = c;
        why->accessor = accessor;
        return false;
    };
    if (!tx || !E.tx_layout_ok || !gf::bound()) return no(TxCheck::NoSymbols);
    auto* w = static_cast<void**>(tx);
    a->ctx = w[0];
    if (!a->ctx) return no(TxCheck::NoContext);
    a->job = *static_cast<void**>(a->ctx);
    if (!a->job) return no(TxCheck::NoJob);
    const auto sr = gf::items::jobStorage::call(items_owner(), a->job);
    if (sr.status == KILN_GF_ERR_FAULTED) return no(TxCheck::Fault);
    if (!sr.ok()) return no(TxCheck::NoSymbols);
    a->storage = sr.value;
    if (!a->storage) return no(TxCheck::NoStorage);
    if (const TxCheck world = world_check(rd<uint8_t>(a->storage, 8)); world != TxCheck::Ok) return no(world);  // the server world only
    a->items = w[1];
    a->balancing = w[2];
    a->attributes = rd<void*>(tx, E.tx_attributes);
    a->acc[A_FUEL] = reinterpret_cast<uint64_t>(w[7]);
    a->acc[A_INVENTORY] = reinterpret_cast<uint64_t>(w[4]);
    a->acc[A_EMPTY] = rd<uint64_t>(tx, E.tx_empty_state);
    a->acc[A_SETUP] = reinterpret_cast<uint64_t>(w[3]);
    a->acc[A_ITEMSTATE] = reinterpret_cast<uint64_t>(w[5]);
    a->acc[A_OWNER] = rd<uint64_t>(tx, E.tx_owner);
    a->acc[A_SLOTSEL] = rd<uint64_t>(tx, E.tx_slot_selection);
    if (!a->items) return no(TxCheck::NoItems);
    void* registry = *static_cast<void**>(a->storage);
    if (!registry) return no(TxCheck::NoRegistry);
    for (const int i : {static_cast<int>(A_SETUP), static_cast<int>(A_INVENTORY)}) {
        if (!a->acc[i]) return no(TxCheck::NullAccessor, i);
        const uint32_t h = kAccHashes[i];
        const auto mr = gf::items::componentMapFind::call(items_owner(), static_cast<uint8_t*>(registry) + E.registry_components, &h);
        if (mr.status == KILN_GF_ERR_FAULTED) return no(TxCheck::Fault);
        if (!mr.ok()) return no(TxCheck::NoSymbols);
        const auto* p = static_cast<const uint16_t*>(mr.value);
        if (!p || *reinterpret_cast<const uint16_t*>(a->acc[i]) != *p) return no(TxCheck::Accessor, i);
    }
    why->check = TxCheck::Ok;
    return true;
}
}  // namespace

bool access_from_tx_reads(void* tx, Access* a, TxWhy* why) {
    __try {
        return access_from_tx_reads_impl(tx, a, why);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        why->check = TxCheck::Fault;
        return false;
    }
}

bool access_from_tx_reads(void* tx, Access* a) {
    TxWhy why;
    return access_from_tx_reads(tx, a, &why);
}

// kiln.gather (gather.cpp): the few words of a transaction and of a world it needs.
bool items_tx_in_server_world(void* tx) {
    Access a;
    return access_from_tx_reads(tx, &a);
}
uint32_t items_tx_operator(const void* tx) {  // under the caller's guard
    uint32_t e = 0;
    std::memcpy(&e, static_cast<const uint8_t*>(tx) + E.tx_operator, 4);
    return e;
}
uintptr_t items_world_of(const void* storage) {
    return storage && E.world_storage > 0 ? reinterpret_cast<uintptr_t>(storage) - static_cast<uintptr_t>(E.world_storage) : 0;
}

bool access_from_tx(void* tx, Access* a, TxWhy* why) {
    __try {
        return access_from_tx_impl(tx, a, why);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        why->check = TxCheck::Fault;
        return false;
    }
}

bool access_from_tx(void* tx, Access* a) {
    TxWhy why;
    return access_from_tx(tx, a, &why);
}

// ---- moves within one owner (KILN_ITEMS_MOVE_WITHIN, since 0.2.0-dev.32.11; docs/re/items.md section 26) ----
// slotmove_logic.h decides (the cells, move / merge / swap, the after-check, the ledger); this reads the owner's pages,
// calls the game's slot transfer, the call a player's drag inside an inventory makes, and commits or rolls back. The
// ledger and #109 checks of run_move_impl compare two owners' pages and cannot tell a good move inside one owner from a
// lost item, so a move within one owner never goes through them.
namespace {
void within_fail(KilnItemsMoveResult* res, int32_t status, const char* why) {
    res->status = status;
    std::snprintf(res->message, sizeof res->message, "%s", why);
}

// One stack's item as slotmove_logic.h needs it: the registry's max stack, gear as move_stack_impl reads it (an item
// entity, or the item's flag), and the category dest_rules_for read.
within::ItemFacts within_facts(const Stack& st, const uint8_t* info, const DestRules& rules) {
    within::ItemFacts f;
    f.max_stack = rd<uint16_t>(info, E.item_max_stack);
    f.gear = pide_of(st) != 0 || (rd<uint32_t>(info, E.item_flags) & 2u) != 0;
    f.category = rules.item_category;
    return f;
}

void run_move_within_impl(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res) {
    const KilnItemsMoveRequest& r = job.r;
    const KilnEntity owner = r.from;
    res->requested = r.count;
    if (!storage_mutable(owner)) return within_fail(res, KILN_ITEMS_UNAVAILABLE, "player storage persistence is unavailable");
    if (!E.move_ok) return within_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's slot transfer is not available on this build");
    std::vector<PageSet> v(2);  // the owner's pages before and after the transfer
    bool init = false;
    if (!read_pages_impl(a, owner, &v[0], &init) || !init)
        return move_fail(res, KILN_ITEMS_NO_INVENTORY, "entity %u has no initialized inventory", owner);
    const Stack* s = within::cell(v[0].p, v[0].n, r.slot);
    const Stack* d = within::cell(v[0].p, v[0].n, r.to_slot);
    if (!s || !d) return move_fail(res, KILN_ITEMS_SLOT_CHANGED, "a slot is not one of entity %u's (read again)", owner);
    if ((job.source.pide || job.destination.pide) && !instances_on())
        return within_fail(res, KILN_ITEMS_UNAVAILABLE, "gear is checked by its stamp, and item instances are unavailable");
    // the witnesses, in this transaction's step: nothing changes between this check and the transfer
    if (!matches_witness(s, job.source) || !matches_witness(d, job.destination))
        return within_fail(res, KILN_ITEMS_SLOT_CHANGED, "the selected source or destination stack changed (read again)");
    const auto sfr = gf::content::itemRegistryFind::call(items_owner(), s->item, a.items);
    if (!gf_ok(sfr)) return within_fail(res, KILN_ITEMS_UNAVAILABLE, "the item registry lookup is unavailable");
    const auto* si = static_cast<const uint8_t*>(sfr.value);
    const uint8_t* di = nullptr;
    if (!is_empty(*d)) {
        const auto dfr = gf::content::itemRegistryFind::call(items_owner(), d->item, a.items);
        if (!gf_ok(dfr)) return within_fail(res, KILN_ITEMS_UNAVAILABLE, "the item registry lookup is unavailable");
        di = static_cast<const uint8_t*>(dfr.value);
    }
    if (!si || (!is_empty(*d) && !di))
        return move_fail(res, KILN_ITEMS_REFUSED, "item 0x%08x is not in the item registry", si ? d->item : s->item);
    const bool bar = (r.flags & KILN_ITEMS_MOVE_ACTIONBAR) != 0;
    DestRules rs, rd;
    dest_rules_for(a, owner, v[0], bar, si, &rs);
    if (di) dest_rules_for(a, owner, v[0], bar, di, &rd);
    PlayerGuard g;
    player_guard_impl(a, owner, &g);
    // every cell a SlotSelection names: its equipment entries (an NPC's too) and, for a player, the item in hand
    uint64_t selected[kSelectionEquipment + 24];
    uint32_t selected_n = 0;
    for (const uint64_t c : rs.equipment)
        if (c) selected[selected_n++] = c;
    for (uint32_t i = 0; i < g.protect_n; ++i) selected[selected_n++] = g.protect[i];
    within::Owner o;
    o.pages = v[0].p;
    o.cats = v[0].cat;
    o.n = v[0].n;
    o.person = rs.person;
    o.actionbar = bar;
    o.bars[0] = g.actionbar[0];
    o.bars[1] = g.actionbar[1];
    o.selected = selected;
    o.selected_n = selected_n;
    const within::ItemFacts sf = within_facts(*s, si, rs);
    const within::ItemFacts df = di ? within_facts(*d, di, rd) : within::ItemFacts{};
    const within::Plan p = within::plan(o, r.slot, r.to_slot, r.count, sf, df);
    if (p.status != KILN_ITEMS_DONE) return within_fail(res, p.status, p.why);
    // a player storage: each landing passes its filter and slot limits
    if (!storage_accepts(owner, p.src.item, sf.gear, r.to_slot) ||
        (p.kind == within::Kind::Swap && !storage_accepts(owner, p.dst.item, df.gear, r.slot)))
        return within_fail(res, KILN_ITEMS_FILTERED, "the move fails the player storage filter or slot limit");
    const bool dry = (r.flags & KILN_ITEMS_MOVE_DRY_RUN) != 0;
    alignas(16) uint8_t setup[kSetupBlock];
    fill_setup_for(a, 0, 0, setup);
    if (!gf_tx_open(tx, setup))
        return within_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory transaction is unavailable");
    // Part of a stack (mode 2) is one custom-amount call where the build has it (kiln#415), for what the destination can
    // take (never 0: plan() refuses a full one). Its result value stays 0; within::verify counts from the pages.
    const uint32_t held = is_empty(p.dst) ? 0 : p.dst.count;
    uint32_t amount = 0;
    if (p.mode == 2 && sf.max_stack > held && part_by_amount(sf.gear, sf.max_stack))
        amount = std::min(r.count, sf.max_stack - held);
    const uint32_t calls = amount ? 1 : p.calls;
    uint32_t error = 0, taken = 0;  // taken: the calls before the one that failed
    for (uint32_t i = 0; i < calls; ++i) {
        alignas(8) Result12 out[3] = {};
        const auto tr = containers::own_transfer([&] {
            return amount ? gf::items::slotTransferAmount::call(items_owner(), &out[0], tx, r.to_slot, r.slot, static_cast<uint16_t>(amount))
                          : gf::items::slotTransfer::call(items_owner(), &out[0], tx, r.to_slot, r.slot, p.mode);
        });
        if (!gf_ok(tr)) {
            if (t_gf_faulted) return;
            gf_tx_rollback(tx);
            gf_tx_free(tx);
            return within_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's slot transfer is unavailable");
        }
        if (out[0].error != 0) {
            error = out[0].error;
            taken = i;
            break;
        }
        if (!amount && out[0].value == 0) break;  // the destination is full (a merge one item at a time)
    }
    // the writes are in place before the commit: the owner's pages must hold the planned result and nothing else changed
    read_pages_impl(a, owner, &v[1], nullptr);
    if (t_gf_faulted) return;
    const within::Outcome outcome = within::verify(p, v[0].p, v[0].n, v[1].p, v[1].n, r.count);
    res->game_error = error;
    if (error == kTxFull && p.mode == 2 && taken) {  // one item per call, and the transaction takes no more of them
        res->status = KILN_ITEMS_REFUSED;
        std::snprintf(res->message, sizeof res->message, "one call can move at most %u items of part of a stack, not %u", taken,
                      r.count);
    } else if (error) {
        res->status = KILN_ITEMS_REFUSED;
        std::snprintf(res->message, sizeof res->message, "the game refused the move (error 0x%02x); rolled back", error);
    } else if (!outcome.ok) {
        res->status = KILN_ITEMS_REFUSED;
        std::snprintf(res->message, sizeof res->message, "rolled back: the game's transfer did not end as planned (%s)", outcome.why);
    } else if (outcome.moved == 0) {
        within_fail(res, KILN_ITEMS_NO_ROOM, "nothing moved: the destination took none");
    } else {
        res->status = outcome.moved < r.count ? KILN_ITEMS_PARTIAL : KILN_ITEMS_DONE;
        if (res->status == KILN_ITEMS_PARTIAL)
            std::snprintf(res->message, sizeof res->message, "only %u of %u fit; the rest stays in the source slot", outcome.moved, r.count);
        res->done = outcome.moved;
        Change ch[2];
        const uint32_t n = within::changes(p, outcome.moved, ch);
        for (uint32_t i = 0; i < n && res->change_count < KILN_ITEMS_MAX_MOVE_CHANGES; ++i) {
            KilnItemsMoveChange& c = res->changes[res->change_count++];
            c.from_slot = ch[i].from_slot;
            c.to_slot = ch[i].to_slot;
            c.item = ch[i].item;
            c.amount = ch[i].amount;
            c.pide = ch[i].pide;
            c.reserved = stamp_for(c.pide, c.item);  // v4: the item entity moves whole, stamp and all
        }
        res->stacks = n;
    }
    const bool ok = res->status == KILN_ITEMS_DONE || res->status == KILN_ITEMS_PARTIAL;
    bool commit_ok = true;
    if (ok && !dry) {
        commit_ok = gf_tx_commit(tx);
        if (t_gf_faulted) return;
        if (!commit_ok) gf_tx_rollback(tx);
    } else {
        gf_tx_rollback(tx);
    }
    gf_tx_free(tx);
    if (t_gf_faulted) return;
    if (!commit_ok) {
        within_fail(res, KILN_ITEMS_UNAVAILABLE, "the game's inventory commit is unavailable");
        res->done = 0;
        res->change_count = 0;
        res->stacks = 0;
        return;
    }
    if (!ok) {
        res->done = 0;
        res->change_count = 0;
        res->stacks = 0;
    }
}
}  // namespace

bool run_move(const Access& a, const MoveJob& job, uint8_t* tx, KilnItemsMoveResult* res, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false, chest_open = false;
    __try {
        if (job.r.flags & KILN_ITEMS_MOVE_CHEST) run_chest_move(a, job, tx, res, &chest_open);
        else if (job.r.flags & KILN_ITEMS_MOVE_WITHIN) run_move_within_impl(a, job, tx, res);
        else run_move_impl(a, job, tx, res);
        seh_ok = true;
    } __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) {
        xfer_mod_end();
    }
    if (chest_open) abandon_tx(tx);
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok) return false;
    if (gf_fault) {
        xfer_mod_end();
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return false;
    }
    return true;
}

// ---- kiln.component_changes (07 S7): engine.h WatchNote, NoteLease ----
namespace {
std::atomic<const KilnComponentChangesApiV1*> g_note_table{nullptr};
std::atomic<KilnOwner> g_note_owner{0};
const Acc kNoteAcc[7] = {A_COUNT, A_COUNT, A_COUNT, A_COUNT, A_FUEL, A_INVENTORY, A_SLOTSEL};  // by component index
constexpr int kNotePool = 2;  // the program's thread and one nested job at most; more get a note of their own
std::atomic<WatchNote*> g_note_pool[kNotePool] = {};
std::atomic<bool> g_note_busy[kNotePool] = {};
std::atomic<uint64_t> g_note_extra{0};

WatchNote* note_lend(int* slot) {
    for (int i = 0; i < kNotePool; ++i) {
        bool free = false;
        if (!g_note_busy[i].compare_exchange_strong(free, true, std::memory_order_acquire)) continue;
        WatchNote* n = g_note_pool[i].load(std::memory_order_relaxed);
        if (!n) {
            n = new (std::nothrow) WatchNote;
            if (!n) {
                g_note_busy[i].store(false, std::memory_order_release);
                return nullptr;
            }
            g_note_pool[i].store(n, std::memory_order_relaxed);
        }
        *slot = i;
        n->count = 0;
        return n;
    }
    *slot = -1;
    g_note_extra.fetch_add(1, std::memory_order_relaxed);
    WatchNote* n = new (std::nothrow) WatchNote;
    if (n) n->count = 0;
    return n;
}

bool note_read(const Access& a, uint32_t index, KilnEntity e, uint8_t* out, uint32_t* size) {
    const Acc which = kNoteAcc[index];
    if (which == A_COUNT || !a.acc[which] || !e) return false;
    PtrSize ps{};
    if (!gf_ok(gf::world::readOther::call(items_owner(), &ps, a.storage, a.acc[which], e))) return false;
    if (!ps.ptr || ps.size == 0 || ps.size > 256) return false;
    std::memcpy(out, ps.ptr, ps.size);
    *size = static_cast<uint32_t>(ps.size);
    return true;
}
}  // namespace

// One entity's component: copied only when the service may watch it (its filter), into a note lent at the first one.
void note_add(const Access& a, uint32_t index, KilnEntity e, NoteLease* lease) {
    if (!e || !kiln_component_watched(g_note_table.load(std::memory_order_acquire), e, index)) return;
    if (!lease->note_ && !(lease->note_ = note_lend(&lease->slot_))) return;
    WatchNote* note = lease->note_;
    if (note->count >= WatchNote::kMax) return;
    for (uint32_t i = 0; i < note->count; ++i)
        if (note->items[i].entity == e && note->items[i].index == index) return;
    WatchNote::Item& it = note->items[note->count];
    it.entity = e;
    it.index = index;
    if (note_read(a, index, e, it.bytes, &it.size)) ++note->count;
}

namespace {
void note_begin_impl(const Access& a, const KilnEntity* holders, uint32_t n, NoteLease* lease) {
    for (uint32_t h = 0; h < n; ++h) {
        const KilnEntity holder = holders[h];
        if (!holder) continue;
        note_add(a, KILN_WATCH_SLOT_SELECTION, holder, lease);
        note_add(a, KILN_WATCH_FUEL, holder, lease);
        const uint8_t* setup = a.acc[A_SETUP] ? setup_via_access(&a, holder) : nullptr;
        if (!setup) continue;
        Tree t{};
        walk(setup, &setup_via_access, &a, &t, 0, -1);
        for (uint32_t i = 0; i < t.n; ++i) {
            note_add(a, KILN_WATCH_INVENTORY, t.ids[i], lease);
            const auto* inv = a.acc[A_INVENTORY] ? static_cast<const uint8_t*>(other(a, A_INVENTORY, t.ids[i])) : nullptr;
            if (!inv) continue;
            for (uint32_t k = 0; k < 8; ++k) {
                const KilnEntity pide = rd<uint32_t>(inv + 12 * k, 8);
                if (pide && pide != 0xFFFFFFFFu) note_add(a, KILN_WATCH_FUEL, pide, lease);
            }
        }
    }
}

bool note_begin_guarded(const Access& a, const KilnEntity* holders, uint32_t n, NoteLease* lease, WatchNote** note) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        note_begin_impl(a, holders, n, lease);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (!seh_ok || gf_fault) {
        if (*note) (*note)->count = 0;
        return false;
    }
    return true;
}

bool note_end_guarded(const Access& a, const WatchNote& note, const KilnComponentChangesApiV1* t, KilnOwner owner) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    bool seh_ok = false;
    __try {
        uint8_t now[256];
        for (uint32_t i = 0; i < note.count; ++i) {
            const WatchNote::Item& it = note.items[i];
            uint32_t size = 0;
            if (note_read(a, it.index, it.entity, now, &size) && size == it.size && std::memcmp(now, it.bytes, size) != 0)
                kiln_component_write(t, owner, it.index, it.entity, it.bytes, now, size, 0, "kiln.items");
            if (t_gf_faulted) break;
        }
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    return seh_ok && !gf_fault;
}
}  // namespace

void note_setup(const KilnComponentChangesApiV1* table, KilnOwner owner) {
    g_note_owner.store(owner, std::memory_order_relaxed);
    g_note_table.store(table, std::memory_order_release);
}

bool note_wanted() { return kiln_component_watching(g_note_table.load(std::memory_order_acquire)); }

void note_pool_stats(uint32_t* pooled, uint64_t* extra) {
    uint32_t n = 0;
    for (const auto& p : g_note_pool) n += p.load(std::memory_order_relaxed) ? 1u : 0u;
    *pooled = n;
    *extra = g_note_extra.load(std::memory_order_relaxed);
}

void NoteLease::begin(const Access& a, const KilnEntity* holders, uint32_t n) {
    if (note_) note_->count = 0;
    note_begin_guarded(a, holders, n, this, &note_);
}

void NoteLease::end(const Access& a) {
    const auto* t = g_note_table.load(std::memory_order_acquire);
    if (note_ && note_->count && t) note_end_guarded(a, *note_, t, g_note_owner.load(std::memory_order_relaxed));
}

NoteLease::~NoteLease() {
    if (!note_) return;
    if (slot_ >= 0) g_note_busy[slot_].store(false, std::memory_order_release);
    else delete note_;
}


namespace {
struct GiveEquipTxState {
    bool constructed = false;
    bool finalizing = false;
    bool freeing = false;
    bool committing = false;
    bool faulted = false;
};
}

// Create at the FINAL slot. InventoryCommit creates a pide at its op-0 slot: moving a pending creation to another
// slot first is unsafe. Evacuate the old stack before add, then Equip sees source == destination and still runs its
// type checks and selection update. Gear needs no backpack slot for an empty target or TAKE; ammo lives in Generic.
static void give_equip_run(const Access& a, const KilnItemsGiveEquipRequest& r, uint8_t* tx, KilnItemsEquipResult* res,
                           GiveEquipTxState* state) {
    auto fail = [&](int status, const char* why) {
        res->status = status;
        std::snprintf(res->message, sizeof res->message, "%s", why);
    };
    if (r.equipment_slot == 23) return fail(KILN_ITEMS_REFUSED, "backpack items can't be given straight into the bag slot yet");
    std::vector<PageSet> pages(2);
    bool initialized = false;
    if (!read_pages(a, r.player, &pages[0], &initialized) || !initialized)
        return fail(KILN_ITEMS_NO_INVENTORY, "the player has no initialized inventory");
    PtrSize selection_part{};
    const auto sel_r = gf::world::readOther::call(items_owner(), &selection_part, a.storage, a.acc[A_SLOTSEL], r.player);
    if (sel_r.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    const auto* selection = sel_r.ok() ? static_cast<const uint8_t*>(selection_part.ptr) : nullptr;
    if (!selection || selection_part.size < 216) return fail(KILN_ITEMS_NO_INVENTORY, "the player has no equipment selection");
    uint64_t selected[kEquipSlots]{};
    for (uint32_t i=0; i<kEquipSlots; ++i) selected[i] = rd<uint64_t>(selection,i*8) & 0xffffffffffull;
    const auto info_r = gf::content::itemRegistryFind::call(items_owner(), r.item, a.items);
    if (info_r.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    const auto* info = info_r.ok() ? static_cast<const uint8_t*>(info_r.value) : nullptr;
    if (!info) return fail(KILN_ITEMS_UNKNOWN_ITEM, "the item is not in the registry");
    if (info[0x104] != slot_type_of(r.equipment_slot))
        return fail(KILN_ITEMS_REFUSED, "the item does not fit that equipment slot: the game refused it");
    const uint32_t item_flags = rd<uint32_t>(info,E.item_flags);
    const bool gear = (item_flags&2) != 0;  // HasPIDE: the stack has its own item entity (gear, eternal spells)
    const bool ammo = r.equipment_slot>=14 && r.equipment_slot<=16;
    if (ammo && (info[0xCC]!=8 || (item_flags&4)))
        return fail(KILN_ITEMS_REFUSED, "ammo equipment requires an Ammunition item without its own inventory");
    // #139 (docs/re/items.md section 22): an instance-backed arrow, spell or bait (an eternal spell) is equipped by the
    // game in place, like plain ammo, with its own pide in op7. Only on a build whose in-place equip, unequip and commit
    // were matched, and only when the game's own EquipLocationKind says this item type is selected in place (Generic).
    const bool instance_ammo = ammo && gear;
    if (instance_ammo && !E.give_equip_instance_ammo_ok)
        return fail(KILN_ITEMS_REFUSED, "instance-backed ammo (eternal spells) needs feature items.give_equip.instance_ammo, "
                                        "which this game build did not resolve");
    if (instance_ammo) {
        const auto kr = gf::items::equipLocationKind::call(items_owner(), info);
        if (kr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        if (!kr.ok() || kr.value != kLinkGeneric)
            return fail(KILN_ITEMS_REFUSED, "the game does not equip this instance-backed ammo in place");
    }
    if ((gear && r.count!=1) || r.count>rd<uint16_t>(info,E.item_max_stack))
        return fail(KILN_ITEMS_REFUSED, "count must fit one equipment stack (one item for gear)");
    const int index = selection_index(r.equipment_slot);
    if (index < 0) return fail(KILN_ITEMS_REFUSED, "not a physical equipment slot");
    auto at = [](const PageSet& ps,uint64_t slot) -> const Stack* {
        for (uint32_t i=0;i<ps.n;++i)
            if (ps.p[i].entity==KILN_SLOT_INVENTORY(slot) && KILN_SLOT_INDEX(slot)<8) return &ps.p[i].s[KILN_SLOT_INDEX(slot)];
        return nullptr;
    };
    // read_pages represents an unreadable Inventory as empty. Ammo may only use a real, sized Inventory on a
    // Generic route whose setups are also sized and initialized, including the worn backpack's Virtual links.
    // Reuse walk's category/order/depth rules, but never infer a writable cell from that zero-filled snapshot.
    Tree generic{};
    if (ammo) {
        const auto* setup=static_cast<const uint8_t*>(other_sized(a,A_SETUP,r.player,kSetupSize));
        if (!setup || !setup[E.setup_initialized])
            return fail(KILN_ITEMS_NO_INVENTORY, "the player's inventory setup could not be verified");
        walk(setup, +[](const void* ctx, KilnEntity e) -> const uint8_t* {
            const auto* s=static_cast<const uint8_t*>(other_sized(*static_cast<const Access*>(ctx),A_SETUP,e,kSetupSize));
            return s && s[E.setup_initialized] ? s : nullptr;
        }, &a, &generic, 0, -1);
    }
    auto generic_cell = [&](uint64_t cell) {
        const uint32_t page=KILN_SLOT_INVENTORY(cell);
        if (page==rd<uint32_t>(selection,0xa0) || page==rd<uint32_t>(selection,0xa4) || !live_stack(a,cell)) return false;
        for (uint32_t i=0;i<generic.n;++i)
            if (generic.ids[i]==page && generic.cats[i]==kLinkGeneric) return true;
        return false;
    };
    auto reserved = [&](uint64_t cell, int except=-1) {
        for (int i=0;i<static_cast<int>(kEquipSlots);++i) if (i!=except && selected[i]==cell) return true;
        return false;
    };
    const uint8_t category = ammo ? kLinkGeneric : r.equipment_slot<5 ? kLinkCustomization : kLinkEquipment;
    uint64_t target = selected[index];
    Stack old{};
    if (target) {
        const Stack* stack=at(pages[0],target);
        bool correct_page=false;
        for(uint32_t i=0;i<pages[0].n;++i)
            if(pages[0].p[i].entity==KILN_SLOT_INVENTORY(target) &&
               pages[0].cat[i]==category)
                correct_page=true;
        // Never relocate or repair a pre-existing non-Generic ammo reference, even with Take or DryRun.
        if (!stack || !correct_page || (ammo && (!generic_cell(target) || reserved(target,index))))
            return fail(KILN_ITEMS_SLOT_CHANGED,ammo ? "the ammo selection is not a verified unshared Generic backpack cell"
                                                   : "the equipment selection does not name an equipment page");
        if (!is_empty(*stack)) old=*stack;
    } else {
        for (uint32_t i=0;!target && i<pages[0].n;++i) {
            if(pages[0].cat[i]!=category) continue;
            for(const Stack& stack:pages[0].p[i].s) {
                if (!is_empty(stack) || reserved(stack.slot) || (ammo && !generic_cell(stack.slot))) continue;
                target=stack.slot; break;
            }
        }
    }
    if (!target) return fail(KILN_ITEMS_NO_ROOM,ammo ? "no verified empty unselected Generic backpack cell is available"
                                                  : "no empty unselected equipment slot is available");
    // A Generic cell may have been reused since this ammo reference was selected. Neither Backpack nor Take may
    // evacuate unrelated contents: validate the old stack's provenance before even constructing the transaction.
    if (ammo && old.item) {
        const auto prev_r = gf::content::itemRegistryFind::call(items_owner(), old.item, a.items);
        if (prev_r.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        const auto* previous_info = prev_r.ok() ? static_cast<const uint8_t*>(prev_r.value) : nullptr;
        const uint32_t previous_flags=previous_info ? rd<uint32_t>(previous_info,E.item_flags) : 0;
        if (!previous_info || previous_info[0x104]!=slot_type_of(r.equipment_slot) || previous_info[0xCC]!=8 ||
            (previous_flags&4) || ((previous_flags&2) && !E.give_equip_instance_ammo_ok))
            return fail(KILN_ITEMS_SLOT_CHANGED,"the selected ammo cell no longer holds matching Ammunition");
        // An instance-backed stack is only itself with its item entity: without one the reference is stale.
        if ((previous_flags&2) && !pide_of(old))
            return fail(KILN_ITEMS_SLOT_CHANGED,"the selected instance-backed ammo has no item entity");
        // A pide field is only that entity when its ItemState (contained slot +0, item +8; docs/re/items.md section 13)
        // says it lies in this cell and is this item. Otherwise Backpack would unequip and move, or Take destroy, an
        // entity this cell does not own.
        if (previous_flags&2) {
            const auto* state=static_cast<const uint8_t*>(other_sized(a,A_ITEMSTATE,pide_of(old),kItemStateSize));
            if (!state || (rd<uint64_t>(state,0)&0xffffffffffull)!=target || rd<uint32_t>(state,8)!=old.item)
                return fail(KILN_ITEMS_SLOT_CHANGED,"the selected instance-backed ammo's item entity does not lie in that cell");
        }
    }
    uint64_t backpack=0;
    const bool take=(r.flags&KILN_ITEMS_GIVE_EQUIP_TAKE)!=0, dry=(r.flags&KILN_ITEMS_GIVE_EQUIP_DRY_RUN)!=0;
    if(old.item && !take) {
        for(uint32_t i=0;!backpack && i<pages[0].n;++i) {
            if(pages[0].cat[i]!=kLinkGeneric) continue;
            for(const Stack& stack:pages[0].p[i].s)
                if(is_empty(stack) && (!ammo || (generic_cell(stack.slot) && !reserved(stack.slot)))) {
                    backpack=stack.slot; break;
                }
        }
        if(!backpack) return fail(KILN_ITEMS_NO_ROOM,"no free slot in the player's backpack for the replaced item");
    }
    const uint32_t old_pide = pide_of(old);
    const void* old_info = nullptr;
    if (old_pide && !take) {
        const auto oir = gf::content::itemRegistryFind::call(items_owner(), old.item, a.items);
        if (oir.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        if (oir.ok()) old_info = oir.value;
    }
    if (old_pide && !take && !old_info) return fail(KILN_ITEMS_REFUSED, "the replaced equipment's item type cannot be read");
    alignas(16) uint8_t setup[kSetupBlock];
    fill_setup_for(a,r.player,0x80,setup); // no merge, no notification or InventoryFull before a possible rollback
    if (t_gf_faulted) { state->faulted = true; return; }
    const auto ctor_r = gf::items::inventoryTxCtor::call(items_owner(), tx);
    if (ctor_r.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    if (!ctor_r.ok()) return fail(KILN_ITEMS_UNAVAILABLE, "the inventory transaction constructor is unavailable");
    state->constructed=true;
    const auto init_r = gf::items::inventoryTxInit::call(items_owner(), tx, setup);
    if (init_r.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    Result12 out{};
    bool ok=init_r.ok();
    const char* why=ok ? "the game refused deselecting the old equipment" : "the inventory transaction initializer is unavailable";
    if (ok && old_pide && !take) {
        // Transfer's op5 changes containment/owner, not IsEquipped. Op7 is the game's only unequip-state write.
        const auto sr = gf::items::selectEquipment::call(items_owner(), &out, tx, 1, r.player, selection, r.equipment_slot, target, old_info, old_pide);
        if (sr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        ok = sr.ok() && out.error == 0;
    }
    if(ok && old.item) {
        why="the game refused evacuating the old equipment";
        if(take) {
            const auto rr = gf::items::inventoryRemoveItems::call(items_owner(), &out, tx, r.player, old.item, target, old.count);
            if (rr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
            ok = rr.ok() && out.error == 0 && out.value == 0;
        } else {
            const auto tr = containers::own_transfer([&] { return gf::items::slotTransfer::call(items_owner(), &out, tx, backpack, target, 0); });
            if (tr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
            ok = tr.ok() && out.error == 0 && out.value == old.count;
        }
        const auto* st=stack_at(a,target);
        ok=ok && st && rd<uint32_t>(st,4)==0;
        if (ok && !take) {
            const auto* moved=stack_at(a,backpack);
            ok=moved && rd<uint32_t>(moved,0)==old.item && rd<uint32_t>(moved,4)==old.count &&
                rd<uint32_t>(moved,8)==old.pide;
        }
    }
    if(ok) {
        OptU32 level{}; OptU8 rarity{}; OptF32 fuel{};
        const auto ar = gf::items::inventoryAddItems::call(items_owner(), &out, tx, r.player, target, r.item, r.count, &level, &rarity, &fuel);
        if (ar.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        ok = ar.ok() && out.error == 0 && out.value == 0;
        const auto* st=stack_at(a,target);
        ok=ok && st && rd<uint32_t>(st,0)==r.item && rd<uint32_t>(st,4)==r.count;
        // A preferred-slot give may spill: every creation must be exactly the final equipped stack.
        const Ops ops=ops_of(tx); uint32_t amount=0;
        for(uint64_t i=0;i<ops.n && ops.p;++i) {
            const auto* op=ops.p+i*E.op_stride;
            if(op[E.op_type]!=0) continue;
            ok=ok && rd<uint64_t>(op,0)==target && rd<uint32_t>(op,E.op_item)==r.item;
            amount+=rd<uint16_t>(op,E.op_amount);
        }
        ok=ok && amount==r.count;
        why="the new stack could not be created entirely in its equipment slot";
    }
    if(ok) {
        // EquipItem's in-place branch passes the cell's pide field to op7, whose commit then marks that entity
        // IsEquipped. For a pending instance, or a cell an instance just left, that field is not the new stack's: select
        // the cell directly with pide 0 (the creation hook gives the new instance its bit). Plain over plain: unchanged.
        if (selected[index] && !(ammo && (gear || old_pide))) {
            alignas(8) Result12 eq_out[3] = {};
            const auto call_res = kiln::gate::functions::items::equipItem::call(
                items_owner(), &eq_out[0], tx, target, r.equipment_slot);
            if (call_res.status == KILN_GF_ERR_FAULTED) {
                state->faulted = true;
                return;
            }
            if (!call_res.ok()) {
                out = {};
                ok = false;
                why = "the game's equip is unavailable";
            } else {
                out = eq_out[0];
            }
        } else {
            const auto sr = gf::items::selectEquipment::call(items_owner(), &out, tx, 0, r.player, selection, r.equipment_slot, target, info, 0);
            if (sr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
            if (!sr.ok()) {
                out = {};
                ok = false;
                why = "the game's select equipment is unavailable";
            }
        }
        if (ok) {
            ok=out.error==0;
            const auto* st=stack_at(a,target);
            ok=ok && st && rd<uint32_t>(st,0)==r.item && rd<uint32_t>(st,4)==r.count;
            why="the game refused equipping the new stack";
        }
    }
    if (ok && backpack) {
        const auto* moved=stack_at(a,backpack);
        ok=moved && rd<uint32_t>(moved,0)==old.item && rd<uint32_t>(moved,4)==old.count && rd<uint32_t>(moved,8)==old.pide;
        if (!ok) why="the replaced stack moved before the equipment commit";
    }
    if (t_gf_faulted) { state->faulted = true; return; }
    const bool guarded=commit_rolls_back(tx);
    if(ok && guarded) { ok=false; why="the inventory commit would roll back"; }
    res->game_error=out.error;
    state->finalizing=true;
    if(ok && !dry) {
        PideOptions options; options.item=r.item; options.equipped=true; options.equipped_slot=target;
        state->committing=true;
        const bool prev_fault = t_gf_faulted;
        t_gf_faulted = false;
        t_gf_commit_status = KILN_OK;
        pide_commit(tx, &gf_commit_thunk, options);
        const bool commit_fault = t_gf_faulted;
        const KilnResult commit_status = t_gf_commit_status;
        t_gf_faulted = prev_fault;
        if (commit_fault) { state->faulted = true; return; }
        if (commit_status != KILN_OK) {
            ok = false;
            why = "the inventory commit is unavailable";
            const auto rbr = gf::items::inventoryRollback::call(items_owner(), tx);
            if (rbr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
        }
    } else {
        const auto rbr = gf::items::inventoryRollback::call(items_owner(), tx);
        if (rbr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    }
    state->freeing=true;
    const auto fr = gf::items::inventoryFreeArrays::call(items_owner(), tx);
    if (fr.status == KILN_GF_ERR_FAULTED) { state->faulted = true; return; }
    if(!ok) return fail(KILN_ITEMS_REFUSED,why);
    res->item=r.item; res->to=target; res->from=0;
    res->replaced=old.item; res->replaced_pide=pide_of(old); res->reserved[0]=old.count;
    res->replaced_to=backpack;
    res->replaced_stamp=stamp_for(res->replaced_pide,old.item);
    if(!dry) {
        const auto* st=stack_at(a,target);
        const auto* sel=static_cast<const uint8_t*>(other(a,A_SLOTSEL,r.player));
        if(!st || rd<uint32_t>(st,0)!=r.item || rd<uint32_t>(st,4)!=r.count ||
           !sel || (rd<uint64_t>(sel,index*8)&0xffffffffffull)!=target ||
           (gear && (!rd<uint32_t>(st,8) || rd<uint32_t>(st,8)==UINT32_MAX))) {
            // Invariant failure: the caller disables equipment; never roll back after commit.
            return fail(KILN_ITEMS_UNAVAILABLE,"the committed equipment did not match the request; equipment is off until restart");
        }
        res->pide=rd<uint32_t>(st,8); if(res->pide==UINT32_MAX) res->pide=0;
        res->stamp=stamp_for(res->pide,r.item);
        if(take && res->replaced_pide) stamp_destroyed(res->replaced_pide,old.item);
    }
    res->status=KILN_ITEMS_DONE;
}

static bool give_equip_fault_cleanup(const GiveEquipTxState& state, uint8_t* tx, KilnItemsEquipResult* result,
                                     unsigned long code) {
    // A preflight fault has no transaction. A commit may have already queued instances: never roll it back.
    if (state.constructed && !state.finalizing) {
        (void)gf::items::inventoryRollback::call(items_owner(), tx);
    }
    if (state.constructed && !state.freeing) {
        (void)gf::items::inventoryFreeArrays::call(items_owner(), tx);
    }
    result->status=KILN_ITEMS_UNAVAILABLE;
    std::snprintf(result->message,sizeof result->message,
        state.committing ? "the inventory commit or its cleanup faulted (0x%08lx); items may have changed; equipment is off until restart"
                         : "the give-and-equip transaction faulted (0x%08lx); equipment is off until restart", code);
    return false;
}

bool run_give_equip(const Access& a, const KilnItemsGiveEquipRequest& r, uint8_t* tx, KilnItemsEquipResult* result, unsigned long* code) {
    const bool prev = t_gf_faulted;
    t_gf_faulted = false;
    GiveEquipTxState state{};
    bool seh_faulted = false;
    __try { give_equip_run(a, r, tx, result, &state); }
    __except (*code = GetExceptionCode(), EXCEPTION_EXECUTE_HANDLER) { seh_faulted = true; }
    const bool gf_fault = t_gf_faulted;
    t_gf_faulted = prev;
    if (seh_faulted) return give_equip_fault_cleanup(state, tx, result, *code);
    if (state.faulted || gf_fault) {
        *code = static_cast<unsigned long>(KILN_GF_ERR_FAULTED);
        return give_equip_fault_cleanup(state, tx, result, *code);
    }
    return true;
}

}  // namespace kitems
