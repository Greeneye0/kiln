// SPDX-License-Identifier: MIT
// Mods' character presets as tiles in the first tab of the game's creator and barber (docs/re/character-editor-creator.md,
// "Mods' presets as tiles"). Pure: the game's memory comes through Mem, so a host test runs it on a copy of the page.
//
// THE RULE: an id the game doesn't know draws no body, on every client and in the save. So no id of a mod's ever stands in
// the page. A mod's tile is a copy of one of the game's option records that names its BASE; Kiln tells the tiles apart by
// their place in the list alone. Whatever the game reads out of a record (the draft, command 0x43, the change it sends, the
// component, the save) is the base's id, also in a path nobody thought of.
#pragma once

#include <algorithm>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <utility>
#include <vector>

#include "services/kiln_character_editor.h"

namespace kiln::chareditor {

struct Mem {
    bool (*read)(void* dst, uintptr_t src, size_t n);
    bool (*write)(uintptr_t dst, const void* src, size_t n);

    template <class T>
    bool get(uintptr_t at, T& out) const { return at && read(&out, at, sizeof(T)); }
    template <class T>
    bool put(uintptr_t at, const T& v) const { return at && write(at, &v, sizeof(T)); }
};

// The page's memory these tiles touch.
struct PresetLayout {
    size_t tab_stride = 0;        // ui/customization_page.tab_stride
    size_t tab_options = 0x20;    // kiln-game-value: sigdb ui/BuildCustomizationTabs (SmallDynamicArray<Option, 64>: data, count, cap)
    size_t option_stride = 0x38;  // kiln-game-value: sigdb @ui/CommitSelections.preset (the record the index picks)
    size_t option_id = 0x18;      // kiln-game-value: sigdb @ui/CommitSelections.preset
    size_t option_preview = 0x1c; // kiln-game-value: sigdb ui/CustomizationTilePictureTap (UiTexture, 16 B)
    size_t option_open = 0x2c;    // kiln-game-value: sigdb ui/CustomizationTilePictureTap (u8, 0 draws the lock)
    size_t draft_preset = 0x08;   // kiln-game-value: sigdb @ui/CommitSelections.preset (draft A's preset)
    size_t page_tab = 0;          // ui/customization_page.current_tab
    size_t page_resync = 0;       // ui/customization_page.grid_resync: the grid takes the page's index over its own
};

inline constexpr size_t kMaxOptions = 64;       // kiln-game-value: sigdb ui/BuildCustomizationTabs (a tab's inline capacity)
inline constexpr uint32_t kMaxModTiles = 39;   // kiln-game-value: sigdb ui/BuildCustomizationTabs (64 less 25 game faces)
inline constexpr size_t kOptionBytes = 0x38;    // kiln-game-value: sigdb @ui/CommitSelections.preset (the record's size)

struct PresetTile {
    uint64_t key = 0;
    uint32_t base = 0;
    uint32_t flags = 0;
    uint64_t image_key = 0;
    std::string name;
    bool locked() const { return (flags & KILN_CHAR_EDITOR_TILE_LOCKED) != 0; }
};

// What mods ask for and which tile is the character's. Any thread.
class PresetTiles {
public:
    KilnResult set(KilnOwner owner, const KilnCharEditorPresetTile* tiles, uint32_t count) {
        if (!owner || (count && !tiles)) return KILN_ERR_INVALID_ARGUMENT;
        std::vector<PresetTile> next;
        count = std::min(count, kMaxModTiles);
        next.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            const auto& t = tiles[i];
            if (t.size < sizeof(KilnCharEditorPresetTile) || !t.key || !t.base_preset) return KILN_ERR_INVALID_ARGUMENT;
            PresetTile p{t.key, t.base_preset, t.flags, t.image_key, {}};
            if (t.name.ptr && t.name.len) p.name.assign(t.name.ptr, std::min<size_t>(t.name.len, 256));
            next.push_back(std::move(p));
        }
        std::lock_guard lk(mu_);
        owner_ = owner;
        tiles_ = std::move(next);
        any_.store(!tiles_.empty(), std::memory_order_relaxed);
        return KILN_OK;
    }

    // The tile that is the draft's preset (0: none, the game's own tile is). An answer to an older pick changes nothing.
    KilnResult mark(uint64_t key, uint64_t pick, uint32_t flags) {
        std::lock_guard lk(mu_);
        if (pick != pick_) return KILN_ERR_NOT_FOUND;
        marked_ = key;
        has_more_.store((flags & KILN_CHAR_EDITOR_DRAFT_HAS_MORE) != 0, std::memory_order_relaxed);
        return KILN_OK;
    }

    // Its owner is gone, or a hook they need is: no tile is offered. nullptr: whoever's.
    void clear(const KilnOwner* of = nullptr) {
        std::lock_guard lk(mu_);
        if (of && *of != owner_) return;
        tiles_.clear();
        marked_ = 0;
        any_.store(false, std::memory_order_relaxed);
        has_more_.store(false, std::memory_order_relaxed);
    }

    // The draft differs from the character in something the game's own fields don't show.
    bool has_more() const noexcept { return has_more_.load(std::memory_order_relaxed); }

    bool any() const noexcept { return any_.load(std::memory_order_relaxed); }
    uint64_t marked() { std::lock_guard lk(mu_); return marked_; }
    uint64_t pick() { std::lock_guard lk(mu_); return pick_; }
    KilnOwner owner() { std::lock_guard lk(mu_); return owner_; }
    std::vector<PresetTile> list() { std::lock_guard lk(mu_); return tiles_; }

    // The player picked: every answer to an earlier pick is late from here on.
    uint64_t picked(uint64_t key) {
        std::lock_guard lk(mu_);
        marked_ = key;
        has_more_.store(key != 0, std::memory_order_relaxed);
        return ++pick_;
    }

private:
    std::mutex mu_;
    KilnOwner owner_ = 0;
    std::vector<PresetTile> tiles_;
    uint64_t marked_ = 0;
    uint64_t pick_ = 0;
    std::atomic<bool> any_{false}, has_more_{false};
};

struct PresetPick {
    bool any = false;       // the player picked a tile while mods' tiles stand in the list
    bool refused = false;   // a locked one: the index is back
    uint64_t key = 0;       // the mod's tile picked; 0: one of the game's
};

// One page of the game, on its UI thread: append() after the game built its tabs, before_grid() before anything reads an
// index, after_grid() between the game's grid and its commit, after_page() when the page returns.
class PresetPage {
public:
    PresetPage(Mem mem, const PresetLayout& layout) : mem_(mem), l_(layout) {}

    // A frame begins: nothing of the last list is known to hold.
    void begin() {
        options_ = 0;
        own_ = count_ = 0;
        shown_.clear();
        state_ = 0;
    }

    // Finds the preset tab (type 0, group 0) and puts the tiles after the game's. A tile that has no record to copy stays
    // out. Returns how many stand in the list.
    size_t append(uintptr_t tabs, uint64_t tab_count, const std::vector<PresetTile>& tiles) {
        if (!tabs || !l_.tab_stride) return 0;
        for (uint64_t i = 0; i < std::min<uint64_t>(tab_count, 10); ++i) {  // kiln-game-value: sigdb ui/BuildCustomizationTabs (the game's ten tabs)
            const uintptr_t tab = tabs + static_cast<uintptr_t>(i) * l_.tab_stride;
            uint8_t kind[2]{};
            if (!mem_.read(kind, tab, 2) || kind[0] != 0 || kind[1] != 0) continue;
            struct { uintptr_t data; uint64_t count, cap; } options{};
            if (!mem_.get(tab + l_.tab_options, options) || !options.data || !options.count) return 0;
            const uint64_t room = std::min<uint64_t>(options.cap, kMaxOptions);
            if (options.count > room) return 0;
            tab_ = i;
            options_ = options.data;
            own_ = count_ = options.count;
            for (const PresetTile& t : tiles) {
                if (count_ >= room || shown_.size() >= kMaxModTiles) break;
                uint8_t record[kOptionBytes]{};
                const auto from = index_of(t.base, own_);
                if (from < 0 && !(t.flags & KILN_CHAR_EDITOR_TILE_BASE_KNOWN)) continue;
                if (!mem_.read(record, at(from < 0 ? 0 : static_cast<uint64_t>(from)), sizeof(record))) break;
                std::memcpy(record + l_.option_id, &t.base, sizeof(t.base));
                record[l_.option_open] = t.locked() ? 0 : 1;
                if (!mem_.write(at(count_), record, sizeof(record))) break;
                shown_.push_back(t);
                ++count_;
            }
            // The count last: the game never sees a record that isn't whole.
            if (count_ != own_ && !mem_.put(tab + l_.tab_options + 8, count_)) {
                count_ = own_;
                shown_.clear();
            }
            return shown_.size();
        }
        return 0;
    }

    // Marks the character's tile, and takes back an index of a list that is gone: the game's commit reads the record at the
    // index without looking at the count.
    void before_grid(uintptr_t state, uintptr_t draft, uint64_t marked) {
        const bool same = state == last_state_;
        state_ = state;
        uint64_t was = 0, now = 0;
        if (!options_ || !index(was)) return;
        now = was;
        const uint64_t want = place_of(marked);
        uint32_t preset = 0, record = 0;
        // The mark holds as long as the draft still stands on that preset's base.
        if (marked && want < count_ && mem_.get(draft + l_.draft_preset, preset) && mem_.get(at(want) + l_.option_id, record) && preset == record)
            now = want;
        else if (was >= own_)
            now = own_index(draft);
        if (now != was && !mem_.put(index_at_, now)) return;
        uint64_t open = 0;
        uint8_t resync = 0;
        // Another tab's grid has nothing to follow, and the game sets this itself when the player changes the tab.
        if (!mem_.get(state_ + l_.page_tab, open) || open != tab_ || !mem_.get(state_ + l_.page_resync, resync)) return;
        // Between two frames Kiln leaves the base's index and asks the grid to follow it (after_page). The grid still has the
        // tile that is marked again now, so it need not follow, which would also scroll the list to it each frame.
        if (same && resync_ours_ && now == last_index_) resync = 0;
        else if (now != was) resync = 1;
        else return;
        mem_.put(state_ + l_.page_resync, resync);
    }

    // Any index of the game's was set by Kiln: the grid has to follow it.
    void follow() const {
        if (state_) mem_.put(state_ + l_.page_resync, uint8_t{1});
    }

    bool index(uint64_t& out) {
        struct { uintptr_t data; uint64_t count, cap; } selected{};
        if (!state_ || !mem_.get(state_, selected) || !selected.data || selected.count > selected.cap || selected.count <= tab_) return false;
        index_at_ = selected.data + static_cast<uintptr_t>(tab_) * 8;
        return mem_.get(index_at_, out);
    }

    // The game's grid ran: `before` is the index it started from. The game applies a preset only when the record's id is not
    // the draft's. From a mod's tile to its base, or between two of one base, it is: then another of the game's OWN ids goes
    // into the draft, which the commit right after this replaces.
    PresetPick after_grid(uintptr_t draft, uint64_t before) {
        PresetPick p;
        uint64_t now = 0;
        if (!options_ || shown_.empty() || !index(now) || now == before) return p;
        if (now >= count_) {  // no record there: nothing the game may read
            mem_.put(index_at_, before < count_ ? before : own_index(draft));
            follow();
            p.refused = true;
            return p;
        }
        if (now >= own_ && shown_[now - own_].locked()) {
            mem_.put(index_at_, before < count_ ? before : own_index(draft));
            follow();
            p.refused = true;
            return p;
        }
        p.any = true;
        p.key = now >= own_ ? shown_[now - own_].key : 0;
        uint32_t want = 0, has = 0;
        if (!mem_.get(at(now) + l_.option_id, want) || !mem_.get(draft + l_.draft_preset, has) || want != has) return p;
        for (uint64_t i = 0; i < own_; ++i) {
            uint32_t other = 0;
            if (mem_.get(at(i) + l_.option_id, other) && other && other != want) {
                mem_.put(draft + l_.draft_preset, other);
                break;
            }
        }
        return p;
    }

    // The game's state never keeps an index of Kiln's between two frames: if Kiln isn't there for the next one, the page
    // stands on the base's tile.
    void after_page(uintptr_t draft) {
        last_state_ = state_;
        resync_ours_ = false;
        uint64_t now = 0;
        if (!options_ || !index(now)) return;
        last_index_ = now;
        if (now < own_) return;
        mem_.put(index_at_, own_index(draft));
        uint64_t open = 0;
        uint8_t resync = 0;
        if (!mem_.get(state_ + l_.page_tab, open) || open != tab_ || !mem_.get(state_ + l_.page_resync, resync) || resync) return;
        resync_ours_ = mem_.put(state_ + l_.page_resync, uint8_t{1});
    }

    // The mod's tile at this place of the list, or null.
    const PresetTile* tile(uint64_t i) const { return i >= own_ && i < count_ ? &shown_[i - own_] : nullptr; }
    uint64_t own() const { return own_; }
    uint64_t count() const { return count_; }
    uint64_t tab() const { return tab_; }

private:
    uintptr_t at(uint64_t i) const { return options_ + static_cast<uintptr_t>(i) * l_.option_stride; }

    int64_t index_of(uint32_t id, uint64_t among) const {
        for (uint64_t i = 0; i < among; ++i) {
            uint32_t v = 0;
            if (mem_.get(at(i) + l_.option_id, v) && v == id) return static_cast<int64_t>(i);
        }
        return -1;
    }

    uint64_t own_index(uintptr_t draft) const {
        uint32_t preset = 0;
        const auto i = mem_.get(draft + l_.draft_preset, preset) ? index_of(preset, own_) : -1;
        return i < 0 ? 0 : static_cast<uint64_t>(i);
    }

    uint64_t place_of(uint64_t key) const {
        for (size_t i = 0; i < shown_.size(); ++i)
            if (shown_[i].key == key) return own_ + i;
        return UINT64_MAX;
    }

    Mem mem_;
    const PresetLayout& l_;
    uint64_t tab_ = 0;
    uintptr_t options_ = 0, state_ = 0, index_at_ = 0;
    uint64_t own_ = 0, count_ = 0;
    std::vector<PresetTile> shown_;
    uintptr_t last_state_ = 0;
    uint64_t last_index_ = 0;
    bool resync_ours_ = false;
};

}  // namespace kiln::chareditor
