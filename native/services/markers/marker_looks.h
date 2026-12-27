// SPDX-License-Identifier: MIT
// How the map draws one marker a rule changes (kiln.markers.map v5; GitHub issue 453). The game draws each marker of the
// map through markers/MapIconDraw (canvas, entry, item); the item names the type's record, the picture and the size. For
// an entry a rule changes, kiln.markers' before writes the rule's picture, size and colour into that item for the one
// draw and pushes the opacity, and its after puts everything back, also when the draw threw. The entry is found by its
// address: the list's rows lie in one block, so its slot is a division, and a table the last client step filled says
// what the slot gets. That table is written and read on the client's main thread: no lock, no allocation, no call into a
// mod. No game data, setting or save is written. Guided by Worst Map (GreeneyeDS, worst-map-mod-enshrouded, MIT).
// docs/re/map.md, "One marker's look". The pure parts are here (tests/marker_looks_test.cpp).
#ifndef KILN_MARKERS_MARKER_LOOKS_H
#define KILN_MARKERS_MARKER_LOOKS_H
#include <array>
#include <cstddef>
#include <cstdint>
#include <vector>

#include "kiln_api.h"
#include "marker_rules.h"

namespace kmk {

// The looks the draw gives; HIDE and TITLE are the list's (game_rows.h), COLOR is both.
inline constexpr uint32_t kDrawLooks = KILN_MARKER_LOOK_ICON | KILN_MARKER_LOOK_IMAGE | KILN_MARKER_LOOK_KEEP_ICON |
                                       KILN_MARKER_LOOK_COLOR | KILN_MARKER_LOOK_FADE | KILN_MARKER_LOOK_SIZE;

// What the draw of one marker changes.
struct DrawLook {
    enum : uint32_t { Picture = 1, Color = 2, Fade = 4, Size = 8 };
    uint32_t what = 0;
    std::array<uint8_t, 16> image{};
    uint32_t dot = 0;  // 0xAABBGGRR as the type's record holds it: the dot of a marker that is drawn small
    float opacity = 1, scale = 1;
};

// The picture of a marker type (the catalog's or a kind's). False: none known, the game's stays.
using PictureOf = bool (*)(uint32_t type, std::array<uint8_t, 16>* image, void* user);

// By slot of the map's list: what its draw changes.
class DrawLooks {
public:
    // The rows of a list at `data`; types[slot] is the type the entry has now (KEEP_ICON's picture).
    void publish(const uint8_t* data, uint32_t entry_size, const std::vector<const MarkerLook*>& slots,
                 const std::vector<uint32_t>& types, PictureOf picture, void* user);
    void clear();
    bool any() const { return n_ != 0; }
    const DrawLook* find(const void* entry) const {
        const uintptr_t off = reinterpret_cast<uintptr_t>(entry) - data_;  // before the block: a huge number
        if (off >= bytes_ || off % entry_size_) return nullptr;
        const uint16_t at = slots_[off / entry_size_];
        return at ? &looks_[at - 1u] : nullptr;
    }
    size_t count() const { return n_; }

private:
    uintptr_t data_ = 0, bytes_ = 0;
    uint32_t entry_size_ = 1;
    size_t n_ = 0;
    std::vector<uint16_t> slots_;  // 1-based index into looks_, 0: the game's own look (the list holds 1024 rows)
    std::vector<DrawLook> looks_;
};

// Where the draw's item and the type's record have what a look changes (sigdb markers/item.* and markers/type.*).
struct DrawLookLayout {
    uint32_t item_record = 0;  // the type's record (pointer)
    uint32_t item_scope = 0;   // the draw's UI scope (pointer)
    uint32_t item_icon = 0;    // the picture's reference, 16 bytes
    uint32_t item_size = 0;    // the icon size (f32)
    uint32_t type_custom = 0;  // the record's custom-pin byte: drawn on a pin in the entry's colour
    uint32_t type_dot = 0;     // the record's colour of the small dot
    uint32_t type_size = 0;    // the record's size
};
inline constexpr size_t kTypeRecordMax = 0x80;

// One draw that is under way.
struct DrawLookFrame {
    uint8_t* item = nullptr;  // null: nothing to put back
    uint32_t what = 0;
    std::array<uint8_t, 16> image{};
    float size = 0;
    const void* record = nullptr;
    void* faded = nullptr;    // the UI context the opacity was pushed on
    alignas(8) std::array<uint8_t, kTypeRecordMax> copy{};
};
// Writes the look into the item (the opacity is the caller's: it needs the game). False: nothing changed.
bool draw_look_begin(const DrawLookLayout& layout, const DrawLook& look, uint8_t* item, DrawLookFrame* frame);
void draw_look_end(const DrawLookLayout& layout, DrawLookFrame* frame);

DrawLooks& draw_looks();  // the process's (never destroyed); the client's main thread only

// ---- the glue (marker_looks.cpp; surfaces.cpp calls it) ---------------------------------------------------------------
// surfaces_ready on a game client: the guards and the capability row markers.marker_looks.
void marker_looks_setup();
// The end of a client step with draw looks in the table: the hook goes in at the first one.
void marker_looks_step();
bool marker_looks_on();

}  // namespace kmk
#endif
