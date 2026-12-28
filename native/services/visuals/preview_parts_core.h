// SPDX-License-Identifier: MIT
// The parts of the body on the figure in the game's own character preview (kiln.visuals, preview_parts.cpp): the rules,
// without the game (tests/preview_parts_test.cpp runs them).
//
// The game makes that figure from a table of preset records: preview/AppearancePrefix looks the character's preset up and
// takes the item of every body part from the record, hair and beard from the character's own setup first. Kiln hands the one
// call a registry with a single record in it, a copy of the character's with the mod's items: what is worn over a part, the
// model for a fit, the second model and the colours are then the game's own work, as for its own parts.
#pragma once
#include <algorithm>
#include <cstdint>
#include <cstring>
#include <vector>

#include "body_places_core.h"

namespace kpp {

using kpl::Guid;

// kiln-game-value: not a game value: room for the copied head of the registry and for one preset record
constexpr uint32_t kMaxRegistry = 0x100, kMaxPreset = 0x400;
// kiln-game-value: record keen::VisualEquippedItems: the body's slots come first, BodyPart_Feet (14) is the last of them;
// checked against kiln.types and the build's own numbers (preview_parts.cpp)
constexpr uint32_t kBodySlots = 15;

struct Layout {
    // the registry of presets: its list {i32 from the list to the records, u32 how many}, and as much of its head as the call reads
    uint32_t list = 0, registry_bytes = 0;
    uint32_t preset_stride = 0, preset_id = 0;
    uint32_t preset_head = 0, preset_hair = 0, preset_beard = 0;  // items; the slots after the beard follow it
    uint32_t setup_preset = 0, setup_hair = 0, setup_beard = 0, setup_bytes = 0;
    uint32_t hair = 0, beard = 0, eyebrow = 0;  // slots
    // the records the call writes
    uint32_t stride = 0, slots = 0, guid = 0, color[3]{}, colored = 0;
    bool fits() const {
        const uint32_t last = preset_beard + (kBodySlots - 1 - beard) * 4 + 4;
        return registry_bytes && registry_bytes <= kMaxRegistry && list + 8 <= registry_bytes && preset_stride <= kMaxPreset &&
               preset_id + 4 <= preset_stride && preset_head + 4 <= preset_stride && preset_hair + 4 <= preset_stride &&
               beard < kBodySlots && last <= preset_stride && setup_preset + 4 <= setup_bytes && setup_hair + 4 <= setup_bytes &&
               setup_beard + 4 <= setup_bytes && hair < kBodySlots && eyebrow < kBodySlots && eyebrow < beard && slots >= kBodySlots &&
               guid + 16 <= stride && colored < stride && color[0] + 4 <= stride && color[1] + 4 <= stride && color[2] + 4 <= stride;
    }
};

// What the figure wears in the game's 15 body slots in place of the game's own.
struct Worn {
    bool set = false;         // false: the game's part stays
    uint32_t item = 0;        // 0: nothing is drawn there
    bool when_empty = false;  // also where the game has no part
    bool operator==(const Worn&) const = default;
};
using Outfit = Worn[kBodySlots];

inline uint32_t u32(const uint8_t* at) {
    uint32_t v = 0;
    std::memcpy(&v, at, sizeof v);
    return v;
}
inline void put(uint8_t* at, uint32_t v) { std::memcpy(at, &v, sizeof v); }

// The item of a slot in a preset record; null for the one slot no preset has (the eyebrows).
inline uint8_t* item_of(uint8_t* preset, const Layout& l, uint32_t slot) {
    if (slot == l.eyebrow || slot >= kBodySlots) return nullptr;
    if (slot == 0) return preset + l.preset_head;
    if (slot == l.hair) return preset + l.preset_hair;
    return slot < l.beard ? nullptr : preset + l.preset_beard + (slot - l.beard) * 4;
}

// The registry for one call.
struct Table {
    alignas(16) uint8_t registry[kMaxRegistry];
    struct {
        int32_t records;
        uint32_t count;
    } list;
    alignas(16) uint8_t preset[kMaxPreset];

    // `read`: copies game memory (false: unreadable). False: the call keeps the game's registry.
    template <class Read>
    bool fill(const Layout& l, const void* game, uint32_t preset_number, Read&& read) {
        uintptr_t head = 0;
        int32_t from = 0;
        uint32_t count = 0;
        if (!game || !read(reinterpret_cast<uintptr_t>(game), registry, l.registry_bytes)) return false;
        std::memcpy(&head, registry + l.list, sizeof head);
        // kiln-game-value: sigdb @preview/PresetFind.records (a list: int32 offset of the records from here, uint32 count)
        if (!head || !read(head, &from, sizeof from) || !read(head + 4, &count, sizeof count) || !from || count > 0xffff) return false;
        const uintptr_t records = head + static_cast<intptr_t>(from);
        for (uint32_t i = 0; i < count; ++i) {
            uint32_t number = 0;
            const uintptr_t at = records + uintptr_t{i} * l.preset_stride;
            if (!read(at + l.preset_id, &number, sizeof number)) return false;
            if (number != preset_number) continue;
            if (!read(at, preset, l.preset_stride)) return false;
            list.records = static_cast<int32_t>(preset - reinterpret_cast<uint8_t*>(&list));
            list.count = 1;
            const void* mine = &list;
            std::memcpy(registry + l.list, &mine, sizeof mine);
            return true;
        }
        return false;
    }
    // Hair and beard: the setup's come first, so they go there.
    void wear(const Layout& l, uint8_t* setup, uint32_t slot, const Worn& w) {
        uint8_t* at = item_of(preset, l, slot);
        uint8_t* own = slot == l.hair ? setup + l.setup_hair : slot == l.beard ? setup + l.setup_beard : nullptr;
        if (!at || !w.set) return;
        const uint32_t has = own ? u32(own) : u32(at);
        if (w.item && !has && !w.when_empty) return;
        put(own ? own : at, w.item);
    }
};

inline Guid guid_of(const uint8_t* records, const Layout& l, uint32_t slot) { return Guid::of(records + size_t{slot} * l.stride + l.guid); }

// The eyebrows' record, which the game leaves empty: the model, in the colours of the rest of the body.
inline void draw_eyebrow(uint8_t* records, const Layout& l, const Guid& model) {
    uint8_t* r = records + size_t{l.eyebrow} * l.stride;
    model.put(r + l.guid);
    for (uint32_t s = 0; s < kBodySlots; ++s) {
        const uint8_t* from = records + size_t{s} * l.stride;
        if (s == l.eyebrow || !from[l.colored] || guid_of(records, l, s).zero()) continue;
        for (const uint32_t c : l.color) std::memcpy(r + c, from + c, 4);
        r[l.colored] = 1;
        return;
    }
}
inline void hide_slots(uint8_t* records, const Layout& l, uint32_t slots) {
    for (uint32_t s = 0; s < l.slots && s < 32; ++s) {
        if (!(slots >> s & 1u)) continue;
        uint8_t* r = records + size_t{s} * l.stride;
        std::memset(r + l.guid, 0, 16);
        r[l.colored] = 0;
    }
}

// The models of the parts in the game's slots: a part is shown once its model is loaded, until then the game's own part is.
// want() from the call that fills the records, the rest from the preview's update.
class Loads {
public:
    // Whether this model can be drawn; asks for it.
    bool want(const Guid& model) {
        for (Model& m : models_)
            if (m.guid == model) {
                m.asked = round_;
                return m.ready;
            }
        models_.push_back({model, round_});
        return false;
    }
    // One update of the preview: loads what was asked for, lets go of what no one asked for lately. `failed`: called with a
    // model that did not load, once.
    template <class Game, class Failed>
    void step(Game& game, Failed&& failed) {
        ++round_;
        for (auto m = models_.begin(); m != models_.end();) {
            if (m->asked + kKeep < round_) {
                if (m->held) game.release(m->held);
                m = models_.erase(m);
                continue;
            }
            load(*m, game, failed);
            ++m;
        }
    }
    template <class Game>
    void drop(Game& game, bool replacing = false) {
        // The new figure's prefix can already have asked for some of the same models.
        std::erase_if(models_, [&](const Model& m) {
            if (replacing && m.asked == round_) return false;
            if (m.held) game.release(m.held);
            return true;
        });
    }
    // Without a call: the models' manager is not known any more.
    void forget() { models_.clear(); }
    bool any() const { return !models_.empty(); }

private:
    // kiln-game-value: not a game value: updates without a call for a model before it is let go; updates between two tries
    static constexpr uint64_t kKeep = 30, kAgain = 120;
    struct Model {
        Guid guid;
        uint64_t asked = 0;
        const void* held = nullptr;
        bool ready = false, said = false;
        uint64_t again = 0;
    };
    template <class Game, class Failed>
    void load(Model& m, Game& game, Failed& failed) {
        if (m.ready || round_ < m.again) return;
        bool bad = false;
        if (!m.held) m.held = game.acquire(m.guid);
        if (m.held) m.ready = game.ready(m.held, &bad);
        if (m.ready || (m.held && !bad)) return;
        if (m.held) game.release(m.held);
        m.held = nullptr;
        m.again = round_ + kAgain;
        if (!m.said) failed(m.guid);
        m.said = true;
    }
    std::vector<Model> models_;
    uint64_t round_ = 0;
};

}  // namespace kpp
