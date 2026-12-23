// SPDX-License-Identifier: MIT
// The size of the player's own map pins (kiln.markers.map v4, since 1.0; GitHub #330). The game draws each item of the
// map's marker layer through markers/MapIconDraw (canvas, entry, item) and takes the icon's size from the item. While a
// mod's scale is in force, kiln.markers' before multiplies that size for an entry that carries the own-pin byte (the
// player's own pins: the game's custom-pin copier sets it; Kiln's rows and the game's other markers leave it 0), and its
// after puts the size back, also when the draw threw. Nothing is stored in game data, settings or a save. Guided by
// Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT), which scales the same draw. docs/re/map.md, "The size of the
// player's own pins". The pure parts are here (tests/pin_size_test.cpp drives them and the hook).
#ifndef KILN_MARKERS_PIN_SIZE_H
#define KILN_MARKERS_PIN_SIZE_H
#include <atomic>
#include <cstdint>
#include <mutex>
#include <unordered_set>
#include <utility>
#include <vector>

#include "kiln_api.h"

namespace kmk {

// Every owner's scale; the newest set wins, and a dropped one gives way to the one before. set and drop on any thread;
// current() is one atomic load.
class PinScales {
public:
    KilnResult set(KilnOwner owner, double scale);  // 0: drops the owner's. KILN_ERR_REVOKED for a retired owner.
    void drop(KilnOwner owner);                     // retires the owner under set's lock: no later set of its stays
    double current() const { return current_.load(std::memory_order_relaxed); }  // 1: the game's size
    bool any() const { return any_.load(std::memory_order_relaxed); }            // some owner has a scale

private:
    void publish_locked();
    std::mutex mu_;
    std::vector<std::pair<KilnOwner, double>> owned_;  // in set order: the last one is in force
    std::unordered_set<KilnOwner> retired_;
    std::atomic<double> current_{1.0};
    std::atomic<bool> any_{false};
};

// Where the two bytes the draw needs are (sigdb markers/item.size and markers/entry.own_pin).
struct PinSizeLayout {
    uint32_t item_size = 0;  // the draw item's icon size (f32)
    uint32_t own_pin = 0;    // the map entry's own-pin byte
};
struct PinSizeSaved {
    uint8_t* item = nullptr;  // the item whose size was changed; null: nothing to put back
    float value = 0;          // its size before
};

// Bounded per-thread stack of active draws so reentrant draws unwind LIFO without clobbering an outer draw's saved
// size, and draws past kMaxDepth write no byte they cannot restore.
struct PinSizeStack {
    // kiln-game-value: not a game value: Kiln's own nesting bound for reentrant pin draws
    static constexpr size_t kMaxDepth = 16;
    PinSizeSaved frames[kMaxDepth]{};
    size_t depth = 0;
    size_t overflow = 0;

    bool push(const PinSizeLayout& layout, const uint8_t* entry, uint8_t* item, double scale);
    void pop(const PinSizeLayout& layout);
};

// Before the draw: an own pin's size times `scale`, what was there into `saved` (cleared first). False, nothing written:
// not an own pin, scale 1, or a size or product that is no positive finite number.
bool pin_size_begin(const PinSizeLayout& layout, const uint8_t* entry, uint8_t* item, double scale, PinSizeSaved* saved);
// After the draw, also when it threw: the size back (nothing when begin wrote nothing).
void pin_size_end(const PinSizeLayout& layout, PinSizeSaved* saved);

PinScales& pin_scales();  // the process's (never destroyed)

// ---- the glue (pin_size.cpp; surfaces.cpp and markers.cpp call it) --------------------------------------------------
// surfaces_ready on a game client: the guards, the owners' retirement and the capability row markers.map_pin_size.
void pin_size_setup();
// Each client step: the hook goes in at the first one with a scale set (a game nobody scales is not hooked).
void pin_size_client_post();

}  // namespace kmk
#endif
