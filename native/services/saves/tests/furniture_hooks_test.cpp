// SPDX-License-Identifier: MIT
// What the hooks of furniture.cpp do, against a small game: its save (a map from a piece's id to one record in the part of its family), its list of
// templates per world, its chest writer and its chest reader. The game's pieces are laid out by the numbers below; the real ones come from sigdb.
#include "../furniture_hooks.h"
#include <cstdio>
#include <deque>
#include <map>
#include <string>
#include <thread>

using namespace ksaves::furniture;

namespace {
int g_ok = 0, g_bad = 0;
void check(bool ok, const std::string& what) {
    ok ? ++g_ok : ++g_bad;
    if (!ok) std::fprintf(stderr, "FAIL %s\n", what.c_str());
}

constexpr uint8_t kChest = 3, kProp = 9;
constexpr uint32_t kSetup = 0xC24DF82Au, kSetupSize = 84, kSlotsAt = 81, kCabinetItem = 0xCAB1E7u, kChestItem = 0xC4E57u;
constexpr uint32_t kRecordSize = 0x88, kStackSize = 0x38, kTemplateSize = 0x118;

Guid guid(uint8_t n) { Guid g; g.fill(n); return g; }
const Guid kCabinet = guid(0xCA), kShelf = guid(0x5E), kLamp = guid(0x1A), kGameChest = guid(0xC4);
const std::vector<Box> kBoxes{{guid(56), 0, 56}, {guid(16), 0, 16}, {guid(24), 0, 24}, {guid(72), 0, 72}, {guid(32), 0, 32}, {guid(40), 0, 40}};

Rule rule(const Guid& g, uint32_t item, uint8_t slots) {
    Rule r;
    r.piece = {item, g, slots};
    r.parts = {{0x37C4CFE7u, {1, 0}}, {kSetup, std::vector<uint8_t>(kSetupSize, 0x11)}, {0x78EE0F23u, std::vector<uint8_t>(56, 0x22)}};
    r.setup = 1;
    r.slots_at = kSlotsAt;
    r.state = 0;
    r.empty_at = 1;
    return r;
}

// a world's templates, in its own order
struct World {
    std::vector<uint8_t> rows, self = std::vector<uint8_t>(0x400);
    std::vector<Guid> order;
    explicit World(std::vector<Guid> guids) : order(std::move(guids)) {
        rows.resize(order.size() * kTemplateSize);
        for (size_t i = 0; i < order.size(); ++i) {
            std::memcpy(rows.data() + i * kTemplateSize, order[i].data(), 16);
            store<uint16_t>(rows.data() + i * kTemplateSize, 0x98, static_cast<uint16_t>(i));
        }
        store<const uint8_t*>(self.data(), 0x368, rows.data());
        store<uint64_t>(self.data(), 0x370, order.size());
    }
    const uint8_t* info(const Guid& g) const {
        for (size_t i = 0; i < order.size(); ++i)
            if (order[i] == g) return rows.data() + i * kTemplateSize;
        return nullptr;
    }
    uint16_t place(const Guid& g) const { return static_cast<uint16_t>((info(g) - rows.data()) / kTemplateSize + 1); }
};
World g_world({kLamp, guid(16), kCabinet, guid(24), guid(32), kShelf, guid(40), guid(56), kGameChest, guid(72)});
World g_other({guid(72), kCabinet, guid(56), guid(24), guid(40), kLamp, guid(32), guid(16)});  // no shelf in this one

struct Entity {  // the piece as the game has it: its template, and what it holds
    std::vector<uint8_t> head = std::vector<uint8_t>(0x40);
    uint32_t id, item;
    std::vector<uint8_t> stacks;  // the slots with something in them
    uint32_t pages = 0;
    uint64_t name = 0;
    bool room = true;
    Entity(const World& w, const Guid& g, uint32_t id_, uint32_t item_) : id(id_), item(item_) { store<const uint8_t*>(head.data(), 0x28, w.info(g)); }
};
std::map<const void*, Entity*> g_entities;

// the save
struct Block {
    std::vector<uint8_t> bytes = std::vector<uint8_t>(0x30 + 8 * kRecordSize, 0xEE);
    uint16_t used = 0;
};
struct Save {
    std::vector<uint8_t> self = std::vector<uint8_t>(0x1d8);
    std::vector<uint8_t> handles = std::vector<uint8_t>(16 * 64);
    std::map<uint32_t, uint64_t> where;
    std::map<uint8_t, std::deque<Block>> parts;
    std::map<uint32_t, std::deque<std::vector<uint8_t>>> pages;
    bool in_base = true;
    int taken = 0, chest_writes = 0, own_writes = 0;
    bool broken = false;
    bool prop_error = false;
    bool fail_lookup = false, fault_after_write = false, malformed = false;
    Save() {
        store<uint64_t>(self.data(), 0x178 + 0x10, 64);
        store<uint8_t*>(self.data(), 0x178 + 0x40, handles.data());
    }
    uint8_t* handle(uint32_t id) { return where.count(id) ? handles.data() + where[id] * 16 : nullptr; }
    uint8_t* record(uint32_t id) {
        auto* h = handle(id);
        return load<uint8_t*>(h, 8) + 0x30 + load<uint16_t>(h, 2) * kRecordSize;
    }
} *g_save = nullptr;

uint64_t find_record(const void* map, const uint32_t* id) {
    if (g_save->fail_lookup) {  // first read back after the game has changed the record
#ifdef _WIN32
        RaiseException(EXCEPTION_ACCESS_VIOLATION, 0, 0, nullptr);
#else
        throw 42;
#endif
    }
    check(map == g_save->self.data() + 0x178, "the map of the save");
    const auto it = g_save->where.find(*id);
    return it == g_save->where.end() ? UINT64_MAX : it->second;
}
void take_out(void* save, void* handle, uint32_t id) {
    check(save == g_save->self.data() && handle == g_save->handle(id), "taken out by its own handle");
    g_save->where.erase(id);
    ++g_save->taken;
}
void* part_of(void* out, const void* entity, uint16_t place) {
    check(place == 0x515, "the inventory's place in the list of parts");
    auto* e = g_entities.at(entity);
    static uint8_t some[8];
    const void* found[2] = {e->room ? some : nullptr, nullptr};
    std::memcpy(out, found, sizeof found);
    return out;
}

void set_up(Furniture& f) {
    f.record = {.chest_family = kChest, .size = kRecordSize, .used_item = 0x48, .used_item_set = 0x4c, .name = 0x38, .name_set = 0x40, .template_ref = 0x56, .w_chain = 0x58,
                .w_page_next = 8, .w_page_stacks = 0x1d0, .r_pages = 0x58, .stack_size = kStackSize, .stack_slot = 4};
    f.at = {.piece_world = 8, .piece_parts = 0x28, .piece_id = 0x30, .piece_turn = 0x34, .piece_changed = 0x38, .pieces = 0x178, .pieces_room = 0x10, .pieces_records = 0x40,
            .record_place = 2, .record_turn = 4, .record_block = 8, .block_first = 0x30, .entity_template = 0x28, .template_place = 0x98, .parts_inventory = 0x2e,
            .load_stacks = 0x60, .world_templates = 0x368, .templates_count = 8, .template_size = kTemplateSize};
    f.find_record = &find_record;
    f.take_out = &take_out;
    f.part_of = &part_of;
    f.available_at = kSlotsAt + 1;
    f.at.block_family = 0x10;
    f.at.last_family = 14;
}

// one piece's turn in one save
struct Turn {
    Furniture& f;
    Save& save;
    const World& world;
    uint32_t turn = 0;
    uint8_t result = 0;
    uint32_t published = 0;
    void run(Entity& e, uint8_t own, bool changed = true) {
        g_save = &save;
        g_entities[e.head.data()] = &e;
        ++turn;
        std::vector<uint8_t> kinds(0x40), piece(0x40);
        store<uint16_t>(kinds.data(), 0x2e, 0x515);
        store<uint8_t*>(piece.data(), 0, save.self.data());
        store<const uint8_t*>(piece.data(), 8, world.self.data());
        store<const uint8_t*>(piece.data(), 0x28, kinds.data());
        store<uint32_t>(piece.data(), 0x30, e.id);
        store<uint32_t>(piece.data(), 0x34, turn);
        store<uint32_t>(piece.data(), 0x38, changed);
        const auto writer = [&](uint8_t family) { return game_writes(e, family, changed); };
        result = 0;
        // As in the game, the batch ignores individual errors. Only the serializer result gates publication.
        f.guard.attempt([&](volatile bool&) { return (f.ours(e.head.data()) ? f.write(piece.data(), e.head.data(), own, writer) : writer(own)) == 0; });
        f.guard.finish(&result, 0x27);
        if (!result) published = turn;
    }
    int game_writes(Entity& e, uint8_t family, bool changed) {
        auto* h = save.handle(e.id);
        if (h && load<uint8_t>(h, 0) != family) return save.broken = true, 1;
        if (h && !changed) return 0;
        ++(family == kChest ? save.chest_writes : save.own_writes);
        if (family != kChest && save.prop_error) return 0x15;
        if (!save.in_base) return save.where.erase(e.id), 0;
        if (!h) {
            auto& blocks = save.parts[family];
            if (blocks.empty() || blocks.back().used == 8) blocks.emplace_back();
            const uint64_t at = save.where.size() + 1 + e.id % 7 * 8;
            h = save.handles.data() + at * 16;
            store<uint8_t>(h, 0, family);
            store<uint16_t>(h, 2, blocks.back().used++);
            store<uint8_t*>(h, 8, blocks.back().bytes.data());
            blocks.back().bytes[0x10] = family;
            save.where[e.id] = at;
        }
        store<uint32_t>(h, 4, turn);
        auto* r = save.record(e.id);
        const auto place = static_cast<uint16_t>(load<uint16_t>(load<const uint8_t*>(e.head.data(), 0x28), 0x98) + 1);
        if (family != kChest) return store<uint16_t>(r, 0x20, place), 0;
        store<uint8_t>(r, 0x40, e.name != 0);
        store<uint64_t>(r, 0x38, e.name ? e.name : 0xEEEEEEEEu);
        store<uint32_t>(r, 0x48, e.item);
        store<uint8_t>(r, 0x4c, e.item != 0);
        store<uint16_t>(r, 0x56, place);
        auto& pages = save.pages[e.id];
        pages.clear();
        for (uint32_t p = 0; p < e.pages; ++p) {
            pages.emplace_back(0x1d8, uint8_t{0xEE});
            uint8_t n = 0;
            for (const uint8_t s : e.stacks) n += s / 8 == p;
            store<uint8_t>(pages.back().data(), 0x1d0, n);
        }
        for (uint32_t p = 0; p + 1 < e.pages; ++p) store<const uint8_t*>(pages[p].data(), 8, pages[p + 1].data());
        store<const uint8_t*>(r, 0x58, e.pages ? pages.front().data() : nullptr);
        store<const uint8_t*>(r, 0x60, e.pages ? pages.back().data() : nullptr);
        store<uint64_t>(r, 0x68, save.malformed ? 17 : e.pages);
        save.fail_lookup = save.fault_after_write;
        return 0;
    }
};

void saving() {
    Furniture f;
    set_up(f);
    Save save;
    Turn t{f, save, g_world};
    Entity cabinet(g_world, kCabinet, 11, kCabinetItem), lamp(g_world, kLamp, 12, 0x1A), chest(g_world, kGameChest, 13, kChestItem);
    chest.pages = 2;
    chest.stacks = {0, 9};
    check(!f.ours(cabinet.head.data()), "no rule yet: nothing is ours");
    check(!f.protect(false, kCabinetItem, false), "no protection without a rule");
    t.run(cabinet, kProp);
    check(save.own_writes == 1 && save.chest_writes == 0, "and the game writes the piece as ever");

    check(f.set({rule(kCabinet, kCabinetItem, 48), rule(kShelf, 0x5E1F, 8)}, kBoxes), "rules taken");
    check(!f.set({rule(kCabinet, kCabinetItem, 48), rule(kShelf, 0x5E1F, 8)}, kBoxes), "the same rules again change nothing");
    check(f.ours(cabinet.head.data()) && !f.ours(lamp.head.data()) && !f.ours(chest.head.data()) && !f.ours(nullptr), "ours by its template only");
    check(f.protect(false, kCabinetItem, false), "a filled cabinet is protected before the first scan");
    check(!f.protect(false, kCabinetItem, std::nullopt), "an ordinary cabinet has no inventory");
    check(!f.protect(false, kChestItem, false) && !f.protect(true, kCabinetItem, true), "leave other chests and empty pieces to the game");
    check(f.protect(true, 0, std::nullopt), "a tracked piece is protected while the world is unreadable");

    cabinet.pages = 6;
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kProp && f.counts.boxed == 0, "empty: in the part of its own kind");
    cabinet.stacks = {0, 7, 47};
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kChest, "filled: with the chests");
    check(load<uint16_t>(save.record(11), 0x56) == g_world.place(guid(56)), "as the 56 slot box of this world");
    check(load<uint32_t>(save.record(11), 0x48) == kCabinetItem && load<uint64_t>(save.record(11), 0x68) == 6, "with the cabinet's item and all its pages");
    check(f.counts.boxed == 1 && f.counts.refused == 0 && save.where.size() == 1, "one record");
    t.run(cabinet, kProp, false);
    check(f.counts.boxed == 1 && load<uint16_t>(save.record(11), 0x56) == g_world.place(guid(56)), "nothing changed: nothing written");
    cabinet.stacks = {3};
    t.run(cabinet, kProp);
    check(f.counts.boxed == 2 && load<uint16_t>(save.record(11), 0x56) == g_world.place(guid(56)), "changed: written again, still the box");
    cabinet.stacks = {};
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kProp && save.where.size() == 1, "emptied: with its own kind again, and nowhere else");

    // names: the one its mod gives it, and a player's
    auto titled = rule(kCabinet, kCabinetItem, 48);
    titled.piece.title = 0x7A9;
    check(f.set({titled, rule(kShelf, 0x5E1F, 8)}, kBoxes), "a title is another rule");
    cabinet.name = 0x7A9;
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kProp, "empty with its mod's title: with its own kind");
    cabinet.name = 0xBEC;
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kChest, "empty with a player's name: a box, or the name were gone");
    check(f.set({rule(kCabinet, kCabinetItem, 48), rule(kShelf, 0x5E1F, 8)}, kBoxes), "a mod without titles now");
    cabinet.name = 0x7A9;
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kProp, "a title it had before is still its mod's");
    cabinet.name = 0;

    t.run(lamp, kProp);
    t.run(chest, kChest);
    check(load<uint8_t>(save.handle(12), 0) == kProp && load<uint8_t>(save.handle(13), 0) == kChest &&
              load<uint16_t>(save.record(13), 0x56) == g_world.place(kGameChest), "a lamp and a real chest: as the game writes them");

    // the mod goes while the game runs: what is in the piece is still saved
    cabinet.stacks = {0, 1};
    check(f.set({}, {}), "no rule any more");
    check(f.protect(false, kCabinetItem, false), "a late deposit after the mod goes is protected too");
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kChest && load<uint16_t>(save.record(11), 0x56) == g_world.place(guid(56)), "a mod that goes while the game runs loses nobody's items");
    cabinet.room = false;
    cabinet.stacks = {};
    const int chests = save.chest_writes;
    t.run(cabinet, kProp);
    check(load<uint8_t>(save.handle(11), 0) == kProp && save.chest_writes == chests, "without an inventory: the chests' writer is not asked");
    cabinet.room = true;
    cabinet.stacks = {5};
    save.in_base = false;
    t.run(cabinet, kProp);
    check(!save.handle(11), "outside a base: not saved, as the game's own chests");
    save.in_base = true;

    // another world of the same game, with its templates in another order
    f.set({rule(kCabinet, kCabinetItem, 48)}, {});
    Save second;
    Turn u{f, second, g_other};
    Entity there(g_other, kCabinet, 21, kCabinetItem);
    there.pages = 2;
    there.stacks = {15};
    u.run(there, kProp);
    check(load<uint16_t>(second.record(21), 0x56) == g_other.place(guid(16)), "the box's place is looked up in the world that is saved");
    t.run(cabinet, kProp);
    check(load<uint16_t>(save.record(11), 0x56) == g_world.place(guid(56)), "and in the first one again");

    // A failed conversion must reach the file writer even when the caller ignores the individual result.
    {
        Save untouched;
        Turn edge{f, untouched, g_world};
        Entity ordinary(g_world, kCabinet, 33, kCabinetItem);
        ordinary.room = false;
        untouched.prop_error = true;
        edge.run(ordinary, kProp);
        check(!f.guard.blocked() && untouched.own_writes == 1, "the game's error on an unconverted prop never poisons other pieces");
        f.guard.new_world();
    }
    {
        Save reused;
        Turn edge{f, reused, g_world};
        Entity old(g_world, kLamp, 11, 1);
        edge.run(old, 7);
        edge.run(cabinet, kProp, false);
        check(!edge.result && edge.published == 2 && reused.taken == 1 && !reused.broken &&
              load<uint8_t>(reused.handle(11), 0) == kChest, "a genuine previous family is retired by its own handle on id reuse");
        f.guard.new_world();
    }
    {
        Furniture retained;
        set_up(retained);
        retained.set({rule(kCabinet, kCabinetItem, 128)}, kBoxes);
        const auto* before = retained.rules();
        check(!retained.set({}, std::vector<Box>(65, kBoxes.front())) && before == retained.rules(),
              "an oversized box list is refused before admission and cannot displace working rules");
        retained.set({rule(kCabinet, kCabinetItem, 8)}, {{guid(99), 0, 8}});
        Save live;
        Turn edge{retained, live, g_world};
        Entity big(g_world, kCabinet, 40, kCabinetItem);
        big.pages = 16;
        big.stacks = {127};
        edge.run(big, kProp);
        check(!edge.result && live.handle(40) && load<uint16_t>(live.record(40), 0x56) == g_world.place(guid(72)),
              "a changing catalog and smaller rule retain the box for a live 128 slot piece");
    }
    {
        Save fault;
        Turn edge{f, fault, g_world};
        cabinet.stacks.clear();
        edge.run(cabinet, kProp);
        cabinet.stacks = {3};
        fault.fault_after_write = true;
        edge.run(cabinet, kProp);
        check(fault.handle(11) && load<uint16_t>(fault.record(11), 0x56) == g_world.place(kCabinet),
              "the failure really did leave the cabinet template in the chest list");
        check(f.guard.blocked() && edge.result == 0x27 && edge.published == 1, "the earlier snapshot stays on disk");
        fault.fail_lookup = fault.fault_after_write = false;
        const auto writes = fault.chest_writes;
        cabinet.stacks.push_back(4);
        edge.run(cabinet, kProp);
        check(edge.published == 1 && fault.chest_writes == writes, "later deposits and retries cannot publish a damaged map");
        uint8_t own_error = 7;
        f.guard.finish(&own_error, 0x27);
        check(own_error == 7, "the game's own error is preserved");
        f.guard.new_world();
    }
    {
        Save reused;
        Turn edge{f, reused, g_world};
        edge.run(cabinet, kProp);
        store<uint8_t>(reused.handle(11), 0, 7);
        edge.run(cabinet, kProp, false);
        check(edge.result && edge.published == 1, "a reused id never dispatches a foreign writer for the new entity");
        f.guard.new_world();
    }
    {
        Save bad;
        Turn edge{f, bad, g_world};
        bad.malformed = true;
        edge.run(cabinet, kProp);
        check(bad.own_writes == 0 && edge.result && !edge.published, "failure to read a page chain is not proof that it was empty");
        f.guard.new_world();
    }
    // no box in the world: never publish an empty piece instead
    World bare({kCabinet});
    Save third;
    Turn v{f, third, bare};
    Entity lone(bare, kCabinet, 31, kCabinetItem);
    lone.pages = 1;
    lone.stacks = {0};
    const auto refused = f.counts.refused.load();
    v.run(lone, kProp);
    check(f.counts.refused == refused + 1, "none of the boxes is in the world: counted");
    check(v.result && !v.published, "no guessed substitute for a failed save");
    check(!save.broken && !second.broken && !third.broken, "no writer ever met a record of another part");
}

// what the chest reader has in its hands when it is about to make the entity
struct Reading {
    std::vector<uint8_t> record = std::vector<uint8_t>(kRecordSize, 0xEE), stacks, state = std::vector<uint8_t>(0x80);
    Guid stored;
    static constexpr uint32_t kGameParts = 9;
    Part parts[kGameParts];
    const Part* list = parts;
    uint64_t count = kGameParts;
    uint8_t bytes[4] = {1, 2, 3, 4};
    Reading(const World& w, const Guid& box, uint32_t item, uint8_t pages, const std::vector<uint8_t>& slots) : stored(box) {
        for (const uint8_t s : slots) {
            stacks.resize(stacks.size() + kStackSize);
            stacks[stacks.size() - kStackSize + 4] = s;
        }
        store<uint8_t>(record.data(), 0x4c, item != 0);
        store<uint32_t>(record.data(), 0x48, item);
        store<uint8_t>(record.data(), 0x58, pages);
        store<uint32_t>(record.data(), 0x5c, 0);
        store<uint32_t>(record.data(), 0x60, static_cast<uint32_t>(slots.size()));
        store<const uint8_t*>(state.data(), 0, w.self.data());
        store<const uint8_t*>(state.data(), 0x60, stacks.data());
        store<uint64_t>(state.data(), 0x68, slots.size());
        for (uint32_t i = 0; i < kGameParts; ++i) parts[i] = {0x1000 + i, 0, bytes, 4};
    }
    bool back(Furniture& f, NewParts& room) {
        return f.bring_back(record.data(), state.data(), stored.data(), list, count, room);
    }
};

void loading() {
    Furniture f;
    set_up(f);
    NewParts room;
    {
        Reading r(g_world, guid(56), kCabinetItem, 7, {0, 47});
        check(!r.back(f, room) && r.list == r.parts, "no rule: the box stays what the file says");
    }
    f.set({rule(kCabinet, kCabinetItem, 48), rule(kShelf, 0x5E1F, 8)}, kBoxes);
    {
        World bare({kCabinet});
        Furniture admission;
        set_up(admission);
        admission.set({rule(kCabinet, kCabinetItem, 48)}, kBoxes);
        check(!admission.can_store(bare.self.data()) && !admission.can_store(nullptr) && admission.can_store(g_world.self.data()),
              "before granting a live inventory check this world's box, even across sessions");
        Reading r(bare, guid(56), kCabinetItem, 6, {12});
        check(!r.back(admission, room) && r.stored == guid(56) && admission.counts.stayed == 1,
              "never add storage at load when this world cannot save any box");
    }
    {
        Reading r(g_world, guid(56), kCabinetItem, 7, {0, 47});
        check(r.back(f, room), "a box placed by the cabinet's item");
        check(r.stored == kCabinet && r.count == Reading::kGameParts + 3 && r.list == room.list, "is the cabinet again, with three more parts");
        check(load<uint8_t>(r.record.data(), 0x58) == 6, "and the 56 box's seventh page, which is empty, is gone");
        bool game = true;
        for (uint32_t i = 0; i < Reading::kGameParts; ++i) game &= r.list[i].kind == 0x1000 + i && r.list[i].bytes == r.bytes && r.list[i].size == 4;
        check(game, "the parts the game made are the first, untouched");
        const auto& setup = r.list[Reading::kGameParts + 1];
        check(setup.kind == kSetup && setup.size == kSetupSize && static_cast<const uint8_t*>(setup.bytes)[kSlotsAt] == 48 &&
                  static_cast<const uint8_t*>(setup.bytes)[kSlotsAt - 1] == 0x11, "its inventory has 48 slots");
        const auto* state = static_cast<const uint8_t*>(r.list[Reading::kGameParts].bytes);
        check(r.list[Reading::kGameParts].kind == 0x37C4CFE7u && r.list[Reading::kGameParts].size == 2 && state[0] == 1 && state[1] == 0, "and it says that it holds something");
        check(f.rules()->rules[0].parts[1].bytes[kSlotsAt] == 0x11 && f.rules()->rules[0].parts[0].bytes[1] == 0, "the rule itself is not written to");
    }
    {
        Reading r(g_world, guid(56), kCabinetItem, 7, {});
        check(r.back(f, room) && static_cast<const uint8_t*>(r.list[Reading::kGameParts].bytes)[1] == 1, "a box that was emptied without the mod: the cabinet, and it says it is empty");
    }
    {
        Reading r(g_world, guid(72), kCabinetItem, 9, {70});
        check(r.back(f, room) && static_cast<const uint8_t*>(r.list[Reading::kGameParts + 1].bytes)[kSlotsAt] == 72, "an item past the 48th slot: the cabinet has the room for it");
    }
    {
        Reading r(g_world, guid(56), kCabinetItem, 7, {0});
        r.parts[4].kind = kSetup;  // a later game that hands it over itself
        check(!r.back(f, room) && r.count == Reading::kGameParts && r.stored == guid(56), "a conflicting setup leaves the game box untouched");
    }
    {
        Reading r(g_world, guid(72), kCabinetItem, 16, {127});
        check(r.back(f, room) && room.setup[kSlotsAt] == 128 && room.setup[f.available_at] == 128,
              "after shrinking a rule the last occupied slot is still available");
    }
    {
        Reading a(g_world, guid(56), kChestItem, 7, {0}), b(g_world, kGameChest, kCabinetItem, 7, {0}), c(g_world, guid(56), 0, 7, {0});
        const auto before = a.record;
        check(!a.back(f, room) && a.record == before && a.stored == guid(56), "a real box of the game, untouched");
        check(!b.back(f, room), "a chest that is none of the six boxes");
        check(!c.back(f, room), "a box without an item");
        check(f.counts.stayed == 0, "none of them counts as a piece that stayed a box");
    }
    {
        Reading r(g_other, guid(16), 0x5E1F, 2, {0});
        const auto before = r.record;
        check(!r.back(f, room) && r.record == before && r.stored == guid(16) && r.list == r.parts && f.counts.stayed == 1, "the shelf is not in this world: it stays a box, with its items");
        Reading ok(g_other, guid(56), kCabinetItem, 7, {0});
        check(ok.back(f, room), "the cabinet is");
    }
    {
        Reading r(g_world, guid(56), kCabinetItem, 7, {0});
        r.count = 0;
        check(!r.back(f, room), "no list of parts");
        r.count = UINT64_MAX;
        check(!r.back(f, room), "the list size cannot wrap");
        std::vector<Part> many(NewParts::kRoom - 2, Part{1, 0, r.bytes, 4});
        r.list = many.data();
        r.count = many.size();
        check(!r.back(f, room) && r.list == many.data(), "a list that leaves no room: the box stays a box");
    }
    f.set({}, {});
    Reading r(g_world, guid(56), kCabinetItem, 7, {0});
    check(!r.back(f, room), "the mod is gone: a box is a box");
}

// rules change while saves and loads run on other threads
void at_once() {
    Furniture f;
    set_up(f);
    f.set({rule(kCabinet, kCabinetItem, 48)}, kBoxes);
    std::atomic<bool> stop{false};
    std::atomic<int> bad{0}, reads{0};
    std::vector<std::thread> loads;
    for (int n = 0; n < 3; ++n)
        loads.emplace_back([&, n] {
            NewParts room;
            const World& w = n == 1 ? g_other : g_world;
            Entity e(w, kCabinet, 1, kCabinetItem);
            while (!stop.load()) {
                Reading r(w, guid(24), kCabinetItem, 3, {0, 23});
                if (r.back(f, room) && (r.stored != kCabinet || static_cast<const uint8_t*>(r.list[Reading::kGameParts + 1].bytes)[kSlotsAt] < 24)) ++bad;
                if (!f.ours(e.head.data())) ++bad;
                ++reads;
            }
        });
    for (int i = 0; i < 200 || reads < 200; ++i) {
        f.set({rule(kCabinet, kCabinetItem, static_cast<uint8_t>(i % 2 ? 48 : 32))}, {});
        std::this_thread::yield();
        if (i > 20000) break;
    }
    stop = true;
    for (auto& t : loads) t.join();
    check(!bad && reads > 0, "rules that change while saves and loads run");
}
}  // namespace

int main() {
    saving();
    loading();
    at_once();
    std::printf("furniture hooks: %d checks, %d failed\n", g_ok + g_bad, g_bad);
    return g_bad ? 1 : 0;
}
