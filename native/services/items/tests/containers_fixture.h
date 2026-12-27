// SPDX-License-Identifier: MIT
// Containers that take only some items, on every way a player's items go into one: the hooks of containers.cpp and xfer.cpp over
// the move test's fake inventory world. B is the player P's pet chest: its kind takes only IRON. A is a plain chest.
// Every case counts the items of the whole world before and after: none may be gone, none may be there twice.
namespace containers_fixture {
namespace c = kitems::containers;
namespace fns = kiln::gate::functions::items;

struct Rec { uint64_t head; uint32_t id, pad; const uint8_t* info; };
struct Storage { const uint64_t* bits; const uint32_t* keys; uint32_t count, pad; uint64_t cap; const Rec* const* recs; };
uint64_t bits[1];
uint32_t keys[8];
const Rec* recs[8];
Rec records[3];
Storage entity_map{bits, keys, 3, 0, 8, recs};
uint8_t chest_guid[32]{1, 2, 3}, plain_guid[32]{4, 5, 6}, player_guid[32]{7, 8, 9};

int64_t from_storage(const void* p) { return static_cast<const uint8_t*>(p) - g_storage_bytes; }

void entities() {
    std::memset(bits, 0, sizeof bits);
    const std::pair<uint32_t, const uint8_t*> all[] = {{A, plain_guid}, {B, chest_guid}, {P, player_guid}};
    for (int i = 0; i < 3; ++i) {
        records[i] = {0, all[i].first, 0, all[i].second};
        uint64_t at = entity_id_hash(all[i].first) & 7;
        while (bits[0] >> at & 1) at = (at + 1) & 7;
        bits[0] |= 1ull << at, keys[at] = all[i].first, recs[at] = &records[i];
    }
    c::g_layout = {from_storage(&entity_map), from_storage(&entity_map.cap), from_storage(&entity_map.recs), offsetof(Rec, id),
                   offsetof(Rec, info), 0, 8, 16};
    c::g_ready = true;
}

// The game's slot transfer with its swap (docs/re/items.md section 33): mode 0 onto another item changes the two over, 1 half,
// 2 one; 1 and 2 onto another item fail.
int g_slot_calls = 0;
Result12* __fastcall slot(Result12* out, void* tx, uint64_t dst, uint64_t src, int32_t mode) {
    ++g_slot_calls;
    std::memset(out, 0, 12);
    uint8_t* d = stack(KILN_SLOT_INVENTORY(dst), KILN_SLOT_INDEX(dst));
    uint8_t* s = stack(KILN_SLOT_INVENTORY(src), KILN_SLOT_INDEX(src));
    uint32_t dw[3], sw[3];
    std::memcpy(dw, d, 12), std::memcpy(sw, s, 12);
    if (!sw[1]) return out;
    if (mode == 0 && dw[1] && (dw[0] != sw[0] || dw[2] != sw[2])) {
        std::memcpy(d, sw, 12), std::memcpy(s, dw, 12);
        out->value = sw[1];
        return out;
    }
    if (mode == 1) return fake_amount(out, tx, dst, src, static_cast<uint16_t>((sw[1] + 1) / 2));
    return fake_transfer(out, tx, dst, src, mode);
}
// A whole transfer that asks for stacks the hook did not hide.
uint64_t g_inside_src = 0, g_inside_dst = 0;
uint8_t g_inside_error = 0xff;
uint32_t g_inside_value = 0xff;
Result12* __fastcall whole_with_slot(Result12* out, void* tx, uint32_t, uint32_t, uint32_t, uint8_t) {
    Result12 r[3]{};
    fns::slotTransfer::invoke_for_test(&r[0], tx, g_inside_dst, g_inside_src, 0);
    g_inside_error = r[0].error, g_inside_value = r[0].value;
    std::memset(out, 0, 12);
    return out;
}

Result12* __fastcall quick_with_slot(Result12* out, void* tx, uint32_t, uint32_t, void*) {
    whole_with_slot(out, tx, 0, 0, 0, 0);
    out->error = g_inside_error;
    return out;
}

struct World {
    uint64_t wood, iron, sword, stacks;
    bool operator==(const World&) const = default;
};
World count_world() {
    World w{};
    for (uint32_t inv : {A, A2, B, B2, P, PBAR})
        for (uint32_t k = 0; k < 8; ++k) {
            const uint32_t n = count_at(inv, k), item = item_at(inv, k);
            (item == WOOD ? w.wood : item == IRON ? w.iron : w.sword) += n;
        }
    return w;
}

struct Game {
    FakeTx tx;
    Game(uint32_t player = P) { tx.words[0x1C] = reinterpret_cast<void*>(static_cast<uintptr_t>(player)); }
    Result12 out[3]{};
    // each of them as the game runs it: an error rolls the whole transaction back
    bool drag(uint64_t src, uint64_t dst, int mode = 0) {
        const auto before = g_comps;
        out[0] = {};
        const auto r = fns::slotTransfer::invoke_for_test(&out[0], &tx, dst, src, mode);
        if (!r.ok() || r.value != &out[0]) return false;
        if (out[0].error) g_comps = before;
        return !out[0].error;
    }
    bool amount(uint64_t src, uint64_t dst, uint16_t n) {
        const auto before = g_comps;
        out[0] = {};
        const auto r = fns::slotTransferAmount::invoke_for_test(&out[0], &tx, dst, src, n);
        if (!r.ok() || r.value != &out[0]) return false;
        if (out[0].error) g_comps = before;
        return !out[0].error;
    }
    bool quick_stack(uint32_t from, uint32_t to) {
        out[0] = {};
        return fns::quickStack::invoke_for_test(&out[0], &tx, to, from, nullptr).ok() && !out[0].error;
    }
    bool move_all(uint32_t from, uint32_t to) {
        out[0] = {};
        return fns::moveAll::invoke_for_test(&out[0], &tx, from, to, 0, 0).ok() && !out[0].error;
    }
};

std::vector<KilnContainerRefusal> told() {
    KilnContainerRefusal rows[32];
    const uint32_t n = c::t_take(rows, 32);
    return {rows, rows + n};
}
bool told_once(uint32_t container, uint32_t item, uint32_t kinds = 1, uint32_t player = P) {
    const auto rows = told();
    return rows.size() == 1 && rows[0].container == container && rows[0].item == item && rows[0].kinds == kinds && rows[0].player == player;
}
uint64_t s(uint32_t inv, uint32_t k) { return KILN_SLOT_ID(inv, k); }

void fresh() {
    received_world();
    make_setup(P, {P, PBAR});
    comp(T_SETUP, P, kSetupSize)[kSetupFlags] = 1;
    g_pairs.clear();
    told();
    static uint64_t step = 100;
    c::set_step(++step);
}

void slot_routes() {
    Game g;
    fresh();
    put(P, 0, WOOD, 20), put(P, 1, IRON, 30), put(P, 2, SWORD, 1, 9001);
    World all = count_world();
    check(!g.drag(s(P, 0), s(B, 0)) && g.out[0].error == 0x11 && count_at(P, 0) == 20 && !count_at(B, 0) && told_once(B, WOOD),
          "containers: a drag of wood into the iron chest is refused and told once");
    check(!g.drag(s(P, 0), s(B2, 5)) && told_once(B, WOOD), "containers: on its second page too, told for the chest");
    check(!g.drag(s(P, 0), s(B, 0), 1) && told_once(B, WOOD), "containers: half of it");
    check(!g.drag(s(P, 0), s(B, 0), 2) && told_once(B, WOOD), "containers: one of it");
    check(!g.amount(s(P, 0), s(B, 0), 7) && g.out[0].error == 0x11 && told_once(B, WOOD), "containers: a chosen amount of it, a stack split into the chest");
    check(!g.drag(s(P, 2), s(B, 0)) && pide_at(P, 2) == 9001 && told_once(B, SWORD), "containers: a sword keeps its slot and its item entity");
    check(count_world() == all && total(WOOD, {B, B2}) == 0, "containers: nothing went in, nothing is gone");
    check(g.drag(s(P, 1), s(B, 0), 1) && g.amount(s(P, 1), s(B, 0), 5) && g.drag(s(P, 1), s(B, 0), 2) && g.drag(s(P, 1), s(B, 0)) &&
              total(IRON, {B, B2}) == 30 && told().empty() && count_world() == all,
          "containers: iron goes in by half, amount, one and whole");
    check(g.drag(s(P, 0), s(A, 0)) && count_at(A, 0) == 20 && told().empty(), "containers: the plain chest beside it takes wood");
    check(!g.drag(s(A, 0), s(B, 1)) && told_once(B, WOOD), "containers: from another chest it is refused too");

    // swaps, both ways round
    fresh();
    put(P, 0, WOOD, 20), put(B, 0, IRON, 30), all = count_world();
    check(!g.drag(s(P, 0), s(B, 0)) && item_at(B, 0) == IRON && told_once(B, WOOD), "containers: wood dropped onto the iron: no swap");
    check(!g.drag(s(B, 0), s(P, 0)) && item_at(P, 0) == WOOD && item_at(B, 0) == IRON && told_once(B, WOOD),
          "containers: iron dragged out onto wood: the wood would go in, no swap");
    check(g.drag(s(B, 0), s(P, 3)) && count_at(P, 3) == 30 && told().empty(), "containers: iron out onto a free slot");
    check(count_world() == all, "containers: swaps lose nothing");
    put(B, 3, SWORD, 1, 501), put(P, 5, SWORD, 1, 502);
    check(!g.drag(s(B, 3), s(P, 5)) && pide_at(B, 3) == 501 && pide_at(P, 5) == 502 && told_once(B, SWORD),
          "containers: swapping different swords of one kind also puts a sword in");
    put(B, 1, WOOD, 5), put(P, 4, IRON, 8), all = count_world();
    check(g.drag(s(B, 1), s(P, 4)) && item_at(P, 4) == WOOD && item_at(B, 1) == IRON && told().empty() && count_world() == all,
          "containers: wood that was already inside comes out against iron");

    // what is inside stays movable
    fresh();
    put(B, 0, WOOD, 40), put(B, 1, IRON, 3), all = count_world();
    check(g.drag(s(B, 0), s(B2, 0)) && g.drag(s(B2, 0), s(B, 1)) && item_at(B, 1) == WOOD && g.drag(s(B, 1), s(B, 5), 1) && told().empty(),
          "containers: inside the chest everything moves, swaps and splits");
    check(g.move_all(B, P) && total(WOOD, {P, PBAR}) == 40 && told().empty() && count_world() == all, "containers: take all gives the wood back");

    // a full chest is the game's own answer
    fresh();
    for (uint32_t page : {B, B2}) for (uint32_t k = 0; k < 8; ++k) put(page, k, IRON, 100);
    put(P, 0, IRON, 10), put(P, 1, WOOD, 10), all = count_world();
    check(g.drag(s(P, 0), s(B, 0)) && count_at(P, 0) == 10 && told().empty(), "containers: full of iron: the game moves nothing, nothing to tell");
    check(!g.drag(s(P, 1), s(B, 0)) && told_once(B, WOOD) && count_world() == all, "containers: full and the wrong item: refused");
}

void whole_routes() {
    Game g;
    fresh();
    put(P, 0, WOOD, 20), put(P, 1, IRON, 30), put(P, 2, SWORD, 1, 9001), put(P, 3, WOOD, 4), put(PBAR, 0, IRON, 2);
    World all = count_world();
    check(g.move_all(P, B) && total(IRON, {B, B2}) == 32 && total(WOOD, {B, B2}) == 0 && count_at(P, 0) == 20 && count_at(P, 3) == 4 &&
              pide_at(P, 2) == 9001 && count_world() == all,
          "containers: move all puts in the iron and leaves wood and sword");
    check(told_once(B, WOOD, 2), "containers: told once for the try: wood first, two kinds");
    fresh();
    put(P, 0, WOOD, 20), put(P, 1, IRON, 30), put(B, 0, IRON, 1), all = count_world();
    check(g.quick_stack(P, B) && total(IRON, {B, B2}) == 31 && count_at(P, 0) == 20 && told().empty() && count_world() == all,
          "containers: quick stack adds the iron; wood it does not hold is not told");
    fresh();
    put(P, 0, WOOD, 20), put(B, 0, WOOD, 3), all = count_world();
    check(g.quick_stack(P, B) && count_at(B, 0) == 3 && count_at(P, 0) == 20 && told_once(B, WOOD) && count_world() == all,
          "containers: quick stack onto wood that was inside before: refused and told");
    fresh();
    for (uint32_t page : {B, B2}) for (uint32_t k = 0; k < 8; ++k) put(page, k, IRON, 100);
    put(B, 0, IRON, 95), put(P, 0, WOOD, 20), put(P, 1, IRON, 30), all = count_world();
    check(g.move_all(P, B) && count_at(B, 0) == 100 && total(IRON, {P}) == 25 && count_at(P, 0) == 20 && told_once(B, WOOD) &&
              count_world() == all,
          "containers: into a nearly full chest what fits of the iron goes in");
    fresh();
    put(P, 0, WOOD, 20);
    check(g.move_all(P, A) && count_at(A, 0) == 20 && told().empty(), "containers: move all into the plain chest is the game's own");

    // a rule of a mod beside the filter: both keep their stacks
    fresh();
    put(P, 0, WOOD, 20), put(P, 1, IRON, 30), put(P, 2, IRON, 40), all = count_world();
    uint64_t handle = 0;
    KilnItemsTransferRule keep{sizeof keep, KILN_TRANSFER_KEEP_AMOUNT, 0, P, IRON, 50, 0};
    check(xfer_add_rule(7, &keep, &handle) == KILN_OK && g.move_all(P, B) && total(IRON, {B, B2}) == 20 && count_at(P, 0) == 20 &&
              told_once(B, WOOD) && count_world() == all,
          "containers: a keep amount rule and the filter together");
    xfer_end(handle);

    // a stack the hook could not hide
    fresh();
    put(P, 0, WOOD, 20);
    g_inside_src = s(P, 0), g_inside_dst = s(B, 0);
    set_move_all(&whole_with_slot);
    check(g.move_all(A, B) && !g_inside_error && !g_inside_value && count_at(P, 0) == 20 && !count_at(B, 0) && !c::t_whole,
          "containers: inside a whole transfer a refused stack is no error: it moves nothing");
    set_move_all(&fake_move_all);
    set_quick_stack(&quick_with_slot);
    check(!g.quick_stack(A, B) && g_inside_error == 0x11 && !g_inside_value && count_at(P, 0) == 20 && !count_at(B, 0) &&
              told_once(B, WOOD) && !c::t_whole,
          "containers: quick stack must stop before it could choose the same refused pair again");
    set_quick_stack(&fake_quick_stack);
}

void not_a_players() {
    Game g;
    fresh();
    put(P, 0, WOOD, 20), put(P, 1, WOOD, 5);
    const World all = count_world();
    xfer_mod_begin(false);
    check(g.move_all(P, B) && total(WOOD, {B, B2}) == 25, "containers: a mod's own move all is not refused");
    xfer_mod_end();
    fresh();
    put(P, 0, WOOD, 20);
    MoveOutcome mo;
    Access a;
    check(access_from_tx(&g.tx, &a) && move_stack_in(a, &g.tx, P, s(P, 0), B, 20, 0, false, false, &mo) == 20 && total(WOOD, {B}) == 20 && !c::t_own,
          "containers: a mod's Items.Move is not refused");
    fresh();
    put(P, 0, WOOD, 20);
    g_storage_bytes[8] = 1;
    check(g.drag(s(P, 0), s(B, 0)) && count_at(B, 0) == 20 && told().empty(), "containers: a game's own prediction is left alone, the server decides");
    check(g.move_all(B, P) && g.move_all(P, B) && told().empty(), "containers: and its move all");
    g_storage_bytes[8] = 0;
    fresh();
    put(P, 0, WOOD, 20);
    const auto owner = g.tx.words[0x12];
    g.tx.words[0x12] = nullptr;
    check(g.drag(s(P, 0), s(B, 0)) && count_at(B, 0) == 20 && total(WOOD, {P}) == 0, "containers: a transaction it cannot read runs as the game's own");
    g.tx.words[0x12] = owner;
    (void)all;
}

void table() {
    Game g;
    const uint32_t wood[] = {WOOD}, iron[] = {IRON};
    uint32_t yes = 9;
    fresh();
    check(c::t_accepts(B, WOOD, &yes) == KILN_OK && !yes && c::t_accepts(B, IRON, &yes) == KILN_OK && yes &&
              c::t_accepts(A, WOOD, &yes) == KILN_OK && yes && c::t_accepts(4242, WOOD, &yes) == KILN_ERR_NOT_FOUND,
          "containers: accepts answers as the hooks do");
    put(P, 0, WOOD, 20), put(P, 1, IRON, 20);
    check(c::t_set_placed(B, wood, 1) == KILN_OK && g.drag(s(P, 0), s(B, 0)) && !g.drag(s(P, 1), s(B, 1)) && told_once(B, IRON),
          "containers: a placed one's own filter counts instead of its kind's");
    check(c::t_set_placed(A, iron, 1) == KILN_OK && !g.drag(s(B, 0), s(A, 0)) && told_once(A, WOOD), "containers: a plain one placed, with a filter");
    check(c::t_set_placed(A, nullptr, 0) == KILN_OK && !g.drag(s(P, 1), s(A, 0)) && told_once(A, IRON), "containers: a filter of nothing takes nothing");
    check(c::t_drop_placed(A) == KILN_OK && c::t_drop_placed(A) == KILN_ERR_NOT_FOUND && g.drag(s(P, 1), s(A, 0)), "containers: cleared, it takes everything again");
    ++kitems::filter_chest_incarnation;
    check(c::t_accepts(B, WOOD, &yes) == KILN_OK && !yes && c::t_accepts(B, IRON, &yes) == KILN_OK && yes,
          "containers: under a reused id only the kind's filter applies");
    c::world_closed();
    check(c::t_accepts(B, WOOD, &yes) == KILN_OK && !yes, "containers: with the world the placed filters go, the kinds' stay");
    check(c::t_drop_kind(chest_guid) == KILN_OK && !c::active() && c::t_status(nullptr, 0) == KILN_CONTAINERS_READY, "containers: no filter left: idle");
    c::t_area = true;  // a missed after callback must not silence the next step's drag
    c::set_step(8123);
    c::note(B, P, WOOD, 1);
    check(told_once(B, WOOD), "containers: an unwound deposit cannot suppress later refusal notices");
    fresh();
    put(P, 0, WOOD, 20);
    const int calls = g_slot_calls;
    check(g.drag(s(P, 0), s(B, 0)) && g_slot_calls == calls + 1 && told().empty(), "containers: without a filter the hook is the game's own call");
    const uint8_t zero[16]{};
    check(c::t_set_kind(zero, iron, 1) == KILN_ERR_INVALID_ARGUMENT && c::t_set_kind(chest_guid, nullptr, 1) == KILN_ERR_INVALID_ARGUMENT &&
              c::t_set_placed(0, iron, 1) == KILN_ERR_INVALID_ARGUMENT,
          "containers: bad arguments");
}

void test() {
    setup_engine();
    E.tx_operator = 0xE0;
    entities();
    set_slot_transfer(&slot);
    set_slot_transfer_amount(&fake_amount);
    check(gf_test_shim::state().entry_sub_attempts == 0, "containers: no filter, no hook");
    const uint32_t iron[] = {IRON};
    check(c::t_set_kind(chest_guid, iron, 1) == KILN_OK && c::active() && c::t_status(nullptr, 0) == KILN_CONTAINERS_ACTIVE, "containers: the first filter hooks");
    slot_routes();
    whole_routes();
    not_a_players();
    table();
}
}  // namespace containers_fixture
