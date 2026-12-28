// SPDX-License-Identifier: MIT
// gate: binder saves (which placed pieces hold items, and what the game's chest writer and chest reader are handed for them; furniture.cpp installs it)
#pragma once
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <vector>
#ifdef _WIN32
#include <windows.h>
#endif

#include "furniture_record.h"

// What the two places in the game's save code do for furniture that holds items (saves.furniture). Memory and function pointers in,
// no Kiln API: tests/furniture_hooks_test.cpp runs it against a small game.
namespace ksaves::furniture {

// Where things are in what the game hands over (sigdb/symbols/server.d/furniture-save.json, gamedata.json). The save is the first word of a piece's
// arguments, the world the first word of a load, a template's GUID the start of its row: the code read there has no offset.
struct Places {
    uint32_t piece_world = 0, piece_parts = 0, piece_id = 0, piece_turn = 0, piece_changed = 0;
    uint32_t pieces = 0, pieces_room = 0, pieces_records = 0;        // the save's map from a piece's id to its record
    uint32_t record_place = 0, record_turn = 0, record_block = 0;    // one handle of it: {family u8, place u16, turn u32, block*}
    uint32_t block_first = 0, block_family = 0, last_family = 0;
    uint32_t entity_template = 0, template_place = 0;
    uint32_t parts_inventory = 0;                                    // which part is InventorySetup, u16, in the list of kinds
    uint32_t load_stacks = 0;                                        // {first*, u64 count}
    uint32_t world_templates = 0, templates_count = 0, template_size = 0;
};
inline constexpr uint32_t kHandleSize = 16;  // the game shifts by 4: part of the pattern

// One part of a new entity, as the game's own list has it.
struct Part {
    uint32_t kind = 0, unused = 0;
    const void* bytes = nullptr;
    uint64_t size = 0;
};
static_assert(sizeof(Part) == 0x18);  // kiln-game-value: kept: the list the chest reader builds; the code before saves/ChestReaderCreate is checked byte by byte

struct StoredPart {
    uint32_t kind = 0;
    std::vector<uint8_t> bytes;
    bool operator==(const StoredPart&) const = default;
};

// A piece a mod gives storage: what it gets when it comes out of a save filled. The slots go into parts[setup] at slots_at, and whether it holds
// nothing into parts[state] at empty_at: the game writes that only when items move, and lets a piece that says it is empty be blown up.
struct Rule {
    Piece piece;
    std::vector<StoredPart> parts;
    uint32_t setup = 0, slots_at = 0, state = 0, empty_at = 0;

    bool sound() const { return setup < parts.size() && slots_at < parts[setup].bytes.size() && state < parts.size() && empty_at < parts[state].bytes.size() && state != setup; }
};

// One state of the rules; never changed once it is in use.
struct Rules {
    std::vector<Piece> pieces;     // what comes back as itself now
    std::vector<Rule> rules;       // the same, by the same index
    std::vector<Guid> kept;        // every template that had storage since the start: a mod that goes while the game runs loses nobody's items
    std::vector<uint32_t> items;   // their placing items for undo, even before the first scan
    std::vector<uint64_t> titles;  // every name a mod gave its pieces since the start
    std::vector<Box> boxes;        // the game's storage boxes; places are looked up per world
};

struct Counts {
    std::atomic<uint64_t> boxed{0}, returned{0}, stayed{0}, refused{0};
};

// The batch writer ignores a piece's return value. A failed conversion can already have removed
// the old record or filled a chest with the wrong template. Keep that entire snapshot off disk,
// including later retries built from the same map. Save2Thread consumes this after serialization.
class SaveGuard {
public:
    bool blocked() const { return failed_.load(std::memory_order_acquire); }
    bool fail() { return !failed_.exchange(true, std::memory_order_acq_rel); }
    void new_world() { failed_.store(false, std::memory_order_release); }

    template <class Work>
    bool attempt(Work&& work) {
        if (blocked()) return false;
        volatile bool in_game = false;  // local to this invocation, including recursive calls
#ifdef _WIN32
        __try {
            if (work(in_game)) return true;
        } __except (in_game ? EXCEPTION_CONTINUE_SEARCH : EXCEPTION_EXECUTE_HANDLER) {
            // Keep game faults on the game's path. Never resume a partially completed conversion.
        }
#else
        try {
            if (work(in_game)) return true;
        } catch (...) {
            if (in_game) throw;
        }
#endif
        fail();
        return false;
    }

    void finish(uint8_t* result, uint8_t failure) const {
        if (blocked() && result && !*result) *result = failure;  // never mask the game's own error
    }

private:
    std::atomic<bool> failed_{false};
};

// The parts of the entity the reader is about to make. One a thread; the game copies them inside its call.
struct NewParts {
    static constexpr uint32_t kRoom = 32;
    Part list[kRoom];
    std::vector<uint8_t> setup, state;
};

class Furniture {
public:
    static constexpr size_t kMaxBoxes = 64;
    using FindRecord = uint64_t (*)(const void* map, const uint32_t* id);      // its place in the map; not below the room: none
    using TakeOut = void (*)(void* save, void* handle, uint32_t id);
    using PartOf = void* (*)(void* out16, const void* entity, uint16_t place);

    Layout record;
    Places at;
    FindRecord find_record = nullptr;
    TakeOut take_out = nullptr;
    PartOf part_of = nullptr;
    Counts counts;
    SaveGuard guard;
    uint32_t available_at = 0;  // InventorySetup.availableSlotCount, reflected alongside genericSlotCount

    // The rules from now on. Called rarely (a mod's blocks were read or went); the older ones stay in memory, since a save or a load on another
    // thread may be reading them. False: nothing changed.
    bool set(std::vector<Rule> rules, std::vector<Box> boxes, bool* accepted = nullptr) {
        std::lock_guard lk(mu_);
        if (accepted) *accepted = false;
        if (boxes.size() > kMaxBoxes) return false;
        auto next = std::make_unique<Rules>();
        const Rules* now = all_.empty() ? nullptr : all_.back().get();
        // Pieces already in use keep their fallback even if the item registry changes.
        // Refuse an update that cannot fit, never make the writer discover the limit.
        if (now)
            for (const auto& b : now->boxes)
                if (std::none_of(boxes.begin(), boxes.end(), [&](const Box& x) { return x.guid == b.guid; }))
                    boxes.push_back(b);
        if (boxes.size() > kMaxBoxes || (!rules.empty() && boxes.empty())) return false;
        if (now) next->kept = now->kept, next->titles = now->titles, next->items = now->items;
        for (const auto& r : rules) {
            next->pieces.push_back(r.piece);
            next->items.push_back(r.piece.item);
            if (std::find(next->kept.begin(), next->kept.end(), r.piece.guid) == next->kept.end()) next->kept.push_back(r.piece.guid);
            if (r.piece.title && std::find(next->titles.begin(), next->titles.end(), r.piece.title) == next->titles.end()) next->titles.push_back(r.piece.title);
        }
        std::sort(next->kept.begin(), next->kept.end());
        std::sort(next->items.begin(), next->items.end());
        next->items.erase(std::unique(next->items.begin(), next->items.end()), next->items.end());
        std::sort(next->titles.begin(), next->titles.end());
        next->rules = std::move(rules);
        next->boxes = std::move(boxes);
        if (accepted) *accepted = true;
        if (now && same(*now, *next)) return false;
        all_.push_back(std::move(next));
        rules_.store(all_.back().get(), std::memory_order_release);
        return true;
    }

    const Rules* rules() const { return rules_.load(std::memory_order_acquire); }

    // Admission for both live placement and restoration. Item definitions alone cannot
    // prove that a box has a representable place in this particular world.
    bool can_store(const uint8_t* world) {
        const Rules* r = rules();
        return r && std::any_of(r->boxes.begin(), r->boxes.end(), [&](const Box& b) { return b.slots && place_of(world, b.guid); });
    }

    bool protect(bool tracked, uint32_t item, std::optional<bool> empty) const {
        if (tracked) return !empty.value_or(false);
        const auto* r = rules();
        return empty == false && r && std::binary_search(r->items.begin(), r->items.end(), item);
    }

    // ---- a save ----

    // Whether this entity is a piece that may hold items. Asked for everything a save writes.
    bool ours(const void* entity) const {
        const Rules* r = rules();
        if (!r || r->kept.empty() || !entity) return false;
        const auto* info = load<const uint8_t*>(static_cast<const uint8_t*>(entity), at.entity_template);
        return info && std::binary_search(r->kept.begin(), r->kept.end(), load<Guid>(info, 0));
    }

    // One piece's turn: write(family) runs the game's writer of that family. Returns what the last one returned.
    template <class Write>
    auto write(void* piece, const void* entity, uint8_t own, Write&& write_family) {
        Turn<Write> turn{*this, static_cast<uint8_t*>(piece), entity, write_family};
        return write_piece(turn, own, record.chest_family);
    }

    // ---- a load ----

    // Before the chest reader makes its entity: a box that was a piece of furniture gets that piece's template and the parts a chest has beyond it.
    // False: nothing changed, it is the box the file says.
    bool bring_back(uint8_t* rec, const uint8_t* load_state, uint8_t* guid, const Part*& list, uint64_t& count, NewParts& room) {
        const Rules* r = rules();
        if (!r || r->pieces.empty() || !rec || !load_state || !guid || !list || !count) return false;
        const auto* stacks = load<const uint8_t*>(load_state, at.load_stacks);
        const auto stack_count = load<uint64_t>(load_state, at.load_stacks + 8);
        if (!stacks && stack_count) return false;
        if (!record.stack_size || stack_count > UINT32_MAX) return false;
        const auto back = comes_back(rec, record, load<Guid>(guid, 0), r->boxes, r->pieces, {stacks, static_cast<size_t>(stack_count * record.stack_size)});
        if (!back) return false;
        const Rule& rule = r->rules[static_cast<size_t>(back->piece - r->pieces.data())];
        // The template has to be in this world, or the game would make nothing at all; and all its parts have to fit.
        const auto* world = load<const uint8_t*>(load_state, 0);
        if (count > NewParts::kRoom || rule.parts.size() > NewParts::kRoom - count || !rule.sound() ||
            available_at >= rule.parts[rule.setup].bytes.size() || !place_of(world, back->piece->guid) || !can_store(world)) {
            counts.stayed.fetch_add(1, std::memory_order_relaxed);
            return false;
        }
        std::memcpy(room.list, list, static_cast<size_t>(count) * sizeof(Part));
        uint64_t n = count;
        for (size_t i = 0; i < rule.parts.size(); ++i) {
            const auto& p = rule.parts[i];
            if (std::any_of(list, list + count, [&](const Part& has) { return has.kind == p.kind; })) {
                if (i == rule.setup || i == rule.state) return false;  // cannot guarantee capacity or pickup protection
                continue;
            }
            const void* bytes = p.bytes.data();
            if (i == rule.setup) {
                room.setup = p.bytes;
                room.setup[rule.slots_at] = room.setup[available_at] = back->slots;
                bytes = room.setup.data();
            } else if (i == rule.state) {
                room.state = p.bytes;
                room.state[rule.empty_at] = load<uint32_t>(rec, record.r_pages + 8) == 0;
                bytes = room.state.data();
            }
            room.list[n++] = {p.kind, 0, bytes, p.bytes.size()};
        }
        set_pages(rec, record, back->pages);
        std::memcpy(guid, back->piece->guid.data(), sizeof(Guid));
        list = room.list;
        count = n;
        counts.returned.fetch_add(1, std::memory_order_relaxed);
        return true;
    }

    // A template's place in a world + 1, as a record names it; 0: not in it.
    uint16_t place_of(const uint8_t* world, const Guid& guid) {
        if (!world) return 0;
        const auto* rows = load<const uint8_t*>(world, at.world_templates);
        const auto count = load<uint64_t>(world, at.world_templates + at.templates_count);
        if (!rows || !count || count > UINT16_MAX) return 0;
        std::lock_guard lk(places_mu_);
        const auto row = [&](uint64_t i) { return rows + i * at.template_size; };
        const auto it = std::find_if(places_.begin(), places_.end(), [&](const Known& k) { return k.guid == guid; });
        // a world's list only grows, but another world has another one: what is remembered is looked at before it is used
        if (it != places_.end() && it->place <= count && load<Guid>(row(it->place - 1), 0) == guid &&
            load<uint16_t>(row(it->place - 1), at.template_place) == it->place - 1) return it->place;
        for (uint64_t i = 0; i < count; ++i) {
            if (load<Guid>(row(i), 0) != guid || load<uint16_t>(row(i), at.template_place) != i) continue;
            const auto place = static_cast<uint16_t>(i + 1);
            if (it != places_.end()) it->place = place;
            else places_.push_back({guid, place});
            return place;
        }
        return 0;
    }

private:
    struct Known {
        Guid guid;
        uint16_t place;
    };

    // The game's functions as write_piece wants them.
    template <class Write>
    struct Turn {
        Furniture& f;
        uint8_t* piece;
        const void* entity;
        Write& write_family;
        bool boxed_now = false;

        uint8_t* save() const { return load<uint8_t*>(piece, 0); }
        uint32_t id() const { return load<uint32_t>(piece, f.at.piece_id); }
        uint8_t* handle() const {
            const auto* map = save() + f.at.pieces;
            const uint32_t who = id();
            const auto i = f.find_record(map, &who);
            return i < load<uint64_t>(map, f.at.pieces_room) ? load<uint8_t*>(map, f.at.pieces_records) + i * kHandleSize : nullptr;
        }
        std::optional<uint8_t> saved() const {
            const auto* h = handle();
            return h ? std::optional(load<uint8_t>(h, 0)) : std::nullopt;
        }
        bool due() const {
            const auto* h = handle();
            return !h || (load<uint32_t>(piece, f.at.piece_changed) && load<uint32_t>(h, f.at.record_turn) != load<uint32_t>(piece, f.at.piece_turn));
        }
        bool has_room() const {
            const void* found[2] = {};
            const auto* kinds = load<const uint8_t*>(piece, f.at.piece_parts);
            if (!kinds) return false;
            f.part_of(found, entity, load<uint16_t>(kinds, f.at.parts_inventory));
            return found[0] != nullptr;
        }
        void drop() {
            if (auto* h = handle()) f.take_out(save(), h, id());
        }
        bool can_remove(uint8_t family) const {
            const auto* h = handle();
            if (!h || !family || family > f.at.last_family || load<uint8_t>(h, 0) != family) return false;
            const auto* block = load<const uint8_t*>(h, f.at.record_block);
            return block && load<uint8_t>(block, f.at.block_family) == family;
        }
        int write(uint8_t family) {
            const bool written = due();
            boxed_now = false;
            const int r = write_family(family);
            if (!r && written && family == f.record.chest_family && !name_box()) {
                f.counts.refused.fetch_add(1, std::memory_order_relaxed);
                return -1;
            }
            return r;
        }
        template <class R>
        bool boxed(const R&) const { return boxed_now; }

        bool name_box() {
            const auto* h = handle();
            if (!h) return true;  // outside a base: the game omits it
            if (load<uint8_t>(h, 0) != f.record.chest_family) return false;
            auto* rec = load<uint8_t*>(h, f.at.record_block) + f.at.block_first + load<uint16_t>(h, f.at.record_place) * f.record.size;
            const auto c = contents(rec, f.record);
            const Rules* r = f.rules();
            if (!c || !r || r->boxes.size() > kMaxBoxes) return false;
            if (!c->needs_box(r->titles)) return true;
            std::array<Box, kMaxBoxes> room;
            auto boxes = std::span(room).first(r->boxes.size());
            std::copy(r->boxes.begin(), r->boxes.end(), boxes.begin());
            const auto* world = load<const uint8_t*>(piece, f.at.piece_world);
            for (auto& b : boxes) b.place = f.place_of(world, b.guid);
            boxed_now = write_as_box(rec, f.record, boxes, c->pages);
            if (boxed_now) f.counts.boxed.fetch_add(1, std::memory_order_relaxed);
            return boxed_now;
        }
    };

    static bool same(const Rules& a, const Rules& b) {
        const auto piece = [](const Piece& x, const Piece& y) { return x.item == y.item && x.guid == y.guid && x.slots == y.slots && x.title == y.title; };
        return a.kept == b.kept && a.titles == b.titles && a.items == b.items &&
               std::equal(a.rules.begin(), a.rules.end(), b.rules.begin(), b.rules.end(),
                          [&](const Rule& x, const Rule& y) { return piece(x.piece, y.piece) && x.parts == y.parts && x.setup == y.setup && x.slots_at == y.slots_at && x.state == y.state && x.empty_at == y.empty_at; }) &&
               std::equal(a.boxes.begin(), a.boxes.end(), b.boxes.begin(), b.boxes.end(),
                          [](const Box& x, const Box& y) { return x.guid == y.guid && x.slots == y.slots; });
    }

    std::mutex mu_, places_mu_;
    std::vector<std::unique_ptr<const Rules>> all_;
    std::atomic<const Rules*> rules_{nullptr};
    std::vector<Known> places_;
};

}  // namespace ksaves::furniture
