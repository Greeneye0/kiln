// SPDX-License-Identifier: MIT
// kiln.items v6: the game's side of the set executor (setexec.h). Every call into the game runs under its own
// structured-exception guard, in a function with nothing to unwind; a fault returns false and the state machine stops
// there (no engine call repairs anything after it). Reads go only through the program's declared accessors (Inventory,
// InventorySetup, ItemState, OwnerRelationship, SlotSelection) and kiln.items' stamp table, which is thread-safe: this
// runs inside kiln_items_equip, on a worker once a player is in the world.
#include <windows.h>

#include <algorithm>
#include <cstring>
#include <vector>

#include "containers.h"
#include "engine.h"
#include "equip.h"
#include "game_functions/content.g.h"
#include "game_functions/items.g.h"
#include "game_functions/world.g.h"
#include "instances.h"
#include "layout.h"
#include "setexec.h"
#include "setsvc.h"
#include "storage_guard.h"
#include "xfer.h"

namespace kitems {
namespace {

using namespace sets;
namespace gf = kiln::gate::functions;
thread_local bool t_set_read_faulted = false;

// ---- the program's reader ----
class ProgramReader final : public SnapReader {
public:
    ProgramReader(const Access& a, const SetLayout& l) : a_(a), l_(l) {}
    const uint8_t* get(Part part, uint32_t e) override {
        Acc which = A_SETUP;
        uint32_t size = 0;
        switch (part) {
            case Part::Setup: which = A_SETUP, size = l_.setup_size; break;
            case Part::Inventory: which = A_INVENTORY, size = l_.inv_size; break;
            case Part::Selection: which = A_SLOTSEL, size = l_.sel_size; break;
            case Part::ItemState: which = A_ITEMSTATE, size = l_.state_size; break;
            case Part::Owner: which = A_OWNER, size = l_.owner_size; break;
        }
        PtrSize ps{};
        const auto r = gf::world::readOther::call(items_owner(), &ps, a_.storage, a_.acc[which], e);
        if (r.status == KILN_GF_ERR_FAULTED) {
            t_set_read_faulted = true;
            return nullptr;
        }
        return r.ok() && ps.ptr && ps.size >= size ? static_cast<const uint8_t*>(ps.ptr) : nullptr;
    }
    uint32_t stamp(uint32_t pide, uint32_t item) override { return stamp_for(pide, item); }

private:
    const Access& a_;
    const SetLayout& l_;
};

// ---- guarded calls (no object with a destructor in these frames) ----
bool g_read(SnapReader* r, const SetLayout* l, uint32_t player, SetModel* m, SnapStatus* st) {
    const bool prev = t_set_read_faulted;
    t_set_read_faulted = false;
    bool seh_ok = false;
    __try {
        *st = read_model(*r, *l, player, m);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_set_read_faulted;
    t_set_read_faulted = prev;
    return seh_ok && !gf_fault;
}

bool g_read_roots(SnapReader* r, const SetLayout* l, uint32_t player, const std::vector<uint32_t>& roots, SetModel* m, SnapStatus* st) {
    const bool prev = t_set_read_faulted;
    t_set_read_faulted = false;
    bool seh_ok = false;
    __try {
        *st = read_model_roots(*r, *l, player, roots, m);
        seh_ok = true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
    }
    const bool gf_fault = t_set_read_faulted;
    t_set_read_faulted = prev;
    return seh_ok && !gf_fault;
}

bool g_open(uint8_t* tx, const uint8_t* setup, KilnResult* call_err) {
    *call_err = KILN_OK;
    const auto r1 = gf::items::inventoryTxCtor::call(items_owner(), tx);
    if (r1.status == KILN_GF_ERR_FAULTED) return false;
    if (!r1.ok()) {
        *call_err = r1.status;
        return true;
    }
    const auto r2 = gf::items::inventoryTxInit::call(items_owner(), tx, setup);
    if (r2.status == KILN_GF_ERR_FAULTED) return false;
    if (!r2.ok()) {
        *call_err = r2.status;
        return true;
    }
    return true;
}

// EquipResult8 ({u8 error; pad; u32 zero}); kiln.items backs it with the oversized buffer its single equip uses.
// Both equip and unequip route through kiln.gate.functions (SEH-guarded inside kiln-core).
bool g_equip(uint8_t* tx, uint64_t source, uint8_t slot, bool unequip, uint8_t* error, KilnResult* call_err) {
    *call_err = KILN_OK;
    alignas(8) Result12 out[3] = {};
    const auto res = unequip ? gf::items::unequipItem::call(items_owner(), &out[0], tx, source, slot)
                             : gf::items::equipItem::call(items_owner(), &out[0], tx, source, slot);
    if (res.status == KILN_GF_ERR_FAULTED) return false;
    if (!res.ok()) {
        *call_err = res.status;
        *error = 0;
        return true;
    }
    *error = out[0].error;
    return true;
}

bool g_pages(const Access* a, KilnEntity player, PageSet* ps) {
    __try {
        return read_pages(*a, player, ps, nullptr);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool g_guards(const uint8_t* tx, bool* would) {
    __try {
        uint64_t empty_state = 0, touched = 0;
        std::memcpy(&empty_state, tx + E.tx_empty_state, 8);
        std::memcpy(&touched, tx + E.tx_touched_count, 8);
        *would = (tx[E.tx_guard_flags] & 0x40) != 0 || (empty_state == 0 && touched != 0);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool g_set_bit(uint8_t* tx) {
    __try {
        tx[E.tx_guard_flags] |= 0x40;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool g_tx(uint8_t* tx, int which, KilnResult* call_err = nullptr) {
    if (call_err) *call_err = KILN_OK;
    const auto r = which == 0 ? gf::items::inventoryCommit::call(items_owner(), tx)
                   : which == 1 ? gf::items::inventoryRollback::call(items_owner(), tx)
                                : gf::items::inventoryFreeArrays::call(items_owner(), tx);
    if (which == 0 && call_err) {
        if (r.status == KILN_GF_ERR_FAULTED) return false;
        if (!r.ok()) {
            *call_err = r.status;
            return true;
        }
        return true;
    }
    return r.ok();
}

// SetEngine::full: every byte of the program's seven components of the entities in `ents`, as records (setexec.h). Two
// passes, both guarded: the sizes, then the copy into a buffer the caller sized from the first (no allocation in here).
static_assert(A_COUNT == 7 && A_FUEL == 0 && A_INVENTORY == 1 && A_EMPTY == 2 && A_SETUP == 3 && A_ITEMSTATE == 4 && A_OWNER == 5 && A_SLOTSEL == 6,
              "kFullParts (setexec.h) names the parts in Acc order");
// A part whose accessor the program does not declare on this build has no record (the program cannot write it); an
// entity without the component is size 0; a component over 64 KiB is kFullUnreadable with no bytes (never "equal").
bool g_full(const Access* a, const uint32_t* ents, uint32_t n, uint8_t* buf, uint64_t cap, uint64_t* used) {
    __try {
        uint64_t at = 0;
        for (uint32_t i = 0; i < n; ++i)
            for (int k = 0; k < A_COUNT; ++k) {
                if (!a->acc[k]) continue;
                PtrSize ps{};
                const auto r = gf::world::readOther::call(items_owner(), &ps, a->storage, a->acc[k], ents[i]);
                if (r.status == KILN_GF_ERR_FAULTED) return false;
                const uint32_t size = !r.ok() ? sets::kFullUnreadable
                                    : !ps.ptr ? 0
                                    : ps.size <= 0x10000 ? static_cast<uint32_t>(ps.size)
                                                         : sets::kFullUnreadable;
                const uint32_t bytes = size == sets::kFullUnreadable ? 0 : size;
                if (buf) {
                    if (at + 9 + bytes > cap) return *used = UINT64_MAX, true;  // changed between the passes: not the same
                    std::memcpy(buf + at, &ents[i], 4);
                    buf[at + 4] = static_cast<uint8_t>(k);
                    std::memcpy(buf + at + 5, &size, 4);
                    if (bytes) std::memcpy(buf + at + 9, ps.ptr, bytes);
                }
                at += 9 + bytes;
            }
        *used = at;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// ---- a layout's own calls (layout.h), each under its guard ----

// One cell's stack in the staged transaction (the program's Inventory accessor); all zero when empty or unreadable.
bool g_peek(const Access* a, uint64_t cell, Stack* out, KilnResult* call_err) {
    *call_err = KILN_OK;
    __try {
        *out = Stack{};
        out->slot = cell;
        PtrSize ps{};
        const auto r = gf::world::readOther::call(items_owner(), &ps, a->storage, a->acc[A_INVENTORY], KILN_SLOT_INVENTORY(cell));
        if (r.status == KILN_GF_ERR_FAULTED) return false;
        if (!r.ok()) {
            *call_err = r.status;
            return true;
        }
        if (!ps.ptr || ps.size < kInventorySize || KILN_SLOT_INDEX(cell) >= kSlotsPerPage) return true;
        const auto* p = static_cast<const uint8_t*>(ps.ptr) + 12 * KILN_SLOT_INDEX(cell);
        std::memcpy(&out->item, p, 4);
        std::memcpy(&out->count, p + 4, 4);
        std::memcpy(&out->pide, p + 8, 4);
        if (out->item == 0 || out->count == 0) out->item = out->count = out->pide = 0;
        if (out->pide == 0xFFFFFFFFu) out->pide = 0;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Only the selection removal: queued on this transaction, with no stack transfer.
bool g_deselect(uint8_t* tx, const Access* a, KilnEntity player, uint8_t slot, uint32_t pide, uint32_t item, uint8_t* error,
                KilnResult* call_err) {
    *call_err = KILN_OK;
    PtrSize sel{};
    const auto rr = gf::world::readOther::call(items_owner(), &sel, a->storage, a->acc[A_SLOTSEL], player);
    if (rr.status == KILN_GF_ERR_FAULTED) return false;
    if (!rr.ok()) {
        *call_err = rr.status;
        *error = 0;
        return true;
    }
    const auto fr = gf::content::itemRegistryFind::call(items_owner(), item, a->items);
    if (fr.status == KILN_GF_ERR_FAULTED) return false;
    if (!fr.ok()) {
        *call_err = fr.status;
        *error = 0;
        return true;
    }
    if (!sel.ptr || !fr.value) return *error = 0x1f, true;
    alignas(8) Result12 out[3] = {};
    const auto sr = gf::items::selectEquipment::call(items_owner(), &out[0], tx, 1, player, sel.ptr, slot, 0, fr.value, pide);
    if (sr.status == KILN_GF_ERR_FAULTED) return false;
    if (!sr.ok()) {
        *call_err = sr.status;
        *error = 0;
        return true;
    }
    *error = out[0].error;
    return true;
}

// The game's unequip with a declared cell (docs/re/items.md section 24): UnequipItem queues its selection removal
// (SelectEquipment: remove 1, the cell "none" = 0, the item's ItemInfo and its entity) and then moves the stack with
// the slot transfer (mode 0, the whole stack) out of the equipment cell; here the destination is `to` instead of the
// first free Generic cell the game searches for (a search that queues nothing).
bool g_remove(uint8_t* tx, const Access* a, KilnEntity player, uint8_t slot, uint64_t equipped, uint64_t to, uint32_t pide, uint32_t item,
              uint8_t* error, KilnResult* call_err) {
    if (!g_deselect(tx, a, player, slot, pide, item, error, call_err)) return false;
    if (*call_err != KILN_OK || *error) return true;
    alignas(8) Result12 moved[3] = {};
    const auto tr = containers::own_transfer([&] { return gf::items::slotTransfer::call(items_owner(), &moved[0], tx, to, equipped, 0); });
    if (tr.status == KILN_GF_ERR_FAULTED) return false;
    if (!tr.ok()) {
        *call_err = tr.status;
        *error = 0;
        return true;
    }
    *error = moved[0].error ? moved[0].error : moved[0].value != 1 ? 0x11 : 0;
    return true;
}

// The game's slot transfer of a whole stack (a worn item passing on out of the cell it passed through).
bool g_transfer(uint8_t* tx, uint64_t from, uint64_t to, uint8_t* error, KilnResult* call_err) {
    *call_err = KILN_OK;
    alignas(8) Result12 moved[3] = {};
    const auto tr = containers::own_transfer([&] { return gf::items::slotTransfer::call(items_owner(), &moved[0], tx, to, from, 0); });
    if (tr.status == KILN_GF_ERR_FAULTED) return false;
    if (!tr.ok()) {
        *call_err = tr.status;
        *error = 0;
        return true;
    }
    *error = moved[0].error ? moved[0].error : moved[0].value != 1 ? 0x11 : 0;
    return true;
}

// SetEngine for a set, and (with the layout's calls and its roots) for a layout: one class, so both stage, compare and
// guard exactly alike.
class GameEngine final : public LayoutEngine {
public:
    GameEngine(const Access& a, KilnEntity player, uint8_t* tx, const SetLayout& l, PageSet* pages, const std::vector<uint32_t>* roots = nullptr)
        : a_(a), player_(player), tx_(tx), l_(l), pages_(pages), reader_(a, l), roots_(roots) {}
    bool read(SetModel* m, SnapStatus* st) override {
        return roots_ ? g_read_roots(&reader_, &l_, player_, *roots_, m, st) : g_read(&reader_, &l_, player_, m, st);
    }
    bool peek(uint64_t cell, Stack* out) override { return g_peek(&a_, cell, out, &last_call_err_); }
    bool deselect(uint8_t slot, uint32_t pide, uint32_t item, uint8_t* error) override {
        return g_deselect(tx_, &a_, player_, slot, pide, item, error, &last_call_err_);
    }
    bool remove_to(uint8_t slot, uint64_t equipped, uint64_t to, uint32_t pide, uint32_t item, uint8_t* error) override {
        return g_remove(tx_, &a_, player_, slot, equipped, to, pide, item, error, &last_call_err_);
    }
    bool move(uint64_t from, uint64_t to, uint8_t* error) override { return g_transfer(tx_, from, to, error, &last_call_err_); }
    bool tx_open(bool dry) override {
        alignas(16) uint8_t setup[kSetupBlock];
        equip_setup_block(a_, player_, dry, setup);  // as the game's equipment_actions sets it up (equip.cpp)
        return g_open(tx_, setup, &last_call_err_);
    }
    bool equip(uint64_t source, uint8_t slot, uint8_t* error) override { return g_equip(tx_, source, slot, false, error, &last_call_err_); }
    bool unequip(uint64_t equipped, uint8_t slot, uint8_t* error) override { return g_equip(tx_, equipped, slot, true, error, &last_call_err_); }
    KilnResult last_call_error() const override { return last_call_err_; }
    bool locate(uint32_t pide, uint64_t* slot) override {
        *slot = 0;
        if (!g_pages(&a_, player_, pages_)) return false;
        for (uint32_t i = 0; i < pages_->n; ++i)
            for (const Stack& s : pages_->p[i].s)
                if (!is_empty(s) && pide_of(s) == pide) return *slot = s.slot, true;
        return true;
    }
    bool guards(bool* would) override { return g_guards(tx_, would); }
    bool force_guard_bit() override { return g_set_bit(tx_); }
    bool commit() override { return g_tx(tx_, 0, &last_call_err_); }
    bool rollback() override { return g_tx(tx_, 1); }
    bool free_arrays() override { return g_tx(tx_, 2); }
    bool full(const SetModel& m, std::vector<uint8_t>* out) override {
        std::vector<uint32_t> ents;
        ents.reserve(1 + m.nodes.size() + m.leaves.size() + m.items.size());
        ents.push_back(m.player);
        for (const NodeRec& r : m.nodes) ents.push_back(r.entity);
        for (const LeafRec& r : m.leaves) ents.push_back(r.entity);
        for (const ItemRec& r : m.items) ents.push_back(r.pide);
        std::sort(ents.begin(), ents.end());
        ents.erase(std::unique(ents.begin(), ents.end()), ents.end());
        uint32_t parts = 0;  // the parts this build's program declares (the comparison reads exactly these)
        for (int k = 0; k < A_COUNT; ++k)
            if (a_.acc[k]) parts |= 1u << k;
        sets_full_parts(parts);
        uint64_t need = 0, used = 0;
        if (!g_full(&a_, ents.data(), static_cast<uint32_t>(ents.size()), nullptr, 0, &need)) return false;
        out->assign(need, 0);
        if (!g_full(&a_, ents.data(), static_cast<uint32_t>(ents.size()), out->data(), need, &used)) return false;
        if (used != need) out->push_back(0xFF);  // a size changed between the passes: never equal to a clean read
        return true;
    }

private:
    const Access& a_;
    KilnEntity player_;
    uint8_t* tx_;
    const SetLayout& l_;
    PageSet* pages_;
    ProgramReader reader_;
    const std::vector<uint32_t>* roots_;
    KilnResult last_call_err_ = KILN_OK;
};

uint8_t slot_type_of_item(uint32_t item, void* registry) {
    // ItemInfo +0x104 EquipmentSlotType, through the program's item registry (equip.cpp reads it the same way)
    const auto fr = gf::content::itemRegistryFind::call(items_owner(), item, registry);
    const auto* info = fr.ok() ? static_cast<const uint8_t*>(fr.value) : nullptr;
    return info ? info[0x104] : 0;
}

bool g_slot_type(uint32_t item, void* registry, uint8_t* type) {
    __try {
        *type = slot_type_of_item(item, registry);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

uint8_t guarded_slot_type(uint32_t item, void* registry) {
    uint8_t t = 0;
    return g_slot_type(item, registry, &t) ? t : 0;  // unknown: the game's equip decides (and refuses a misfit)
}

}  // namespace

// A storage cell's filter for what a layout puts there (kiln.items.storage's own check of every add into storage).
static bool layout_accepts(void*, uint64_t cell, uint32_t item, bool pide) { return storage_accepts(KILN_SLOT_INVENTORY(cell), item, pide, cell); }
// Whether a named storage cell's storage can be changed now: asked again in the program, as a single equip from storage does.
static bool layout_writable(void*, uint64_t cell) { return storage_mutable(KILN_SLOT_INVENTORY(cell)); }

void set_run(const Access& a, KilnEntity player, uint8_t* tx, const SetJob& job, SetOutcome* out) {
    char why[160] = "";
    const SetLayout* l = sets_layout(why, sizeof why);
    if (!l) {
        *out = SetOutcome{};
        out->status = SetStatus::Unavailable;
        std::snprintf(out->reason, sizeof out->reason, "%s", why);
        return;
    }
    std::vector<PageSet> pages(1);
    if (job.is_layout()) {
        // a layout (kiln.items.layout): its model holds the storages its cells name, its rules the storages' filters
        GameEngine g(a, player, tx, *l, &pages[0], &job.roots);
        LayoutRules rules;
        rules.ctx = a.items;
        rules.slot_type = &guarded_slot_type;
        rules.accepts = &layout_accepts;
        rules.writable = &layout_writable;
        *out = execute_layout(g, job, rules, ranged_intent(job.ranged));
        return;
    }
    GameEngine g(a, player, tx, *l, &pages[0]);
    *out = execute(g, job, sets_plan_options(), &guarded_slot_type, a.items);
}

}  // namespace kitems
