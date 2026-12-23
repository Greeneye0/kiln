// SPDX-License-Identifier: MIT
// A seated player's focus follows their body (since 0.2.0-dev.33.28), without the game: rider_focus.cpp binds this to
// the game, tests/rider_focus_test.cpp runs it on the host. No game offset is known here: they come in a Layout.
//
// Why. The server decides what a player is sent and predicts for them by distance from PlayerFocus.position. The game
// copies the body there early in a step (player_focus), and puts a seated rider on their seat later in the same step
// (server_entity_attachment, server_slot_attachment_write). A rider who is teleported, or whose mount is, ends the step
// with the body in one place and the focus in another: far enough, and the server drops the player from their own
// prediction, which nothing repairs until they leave the world (docs/re/world.md "A seated player's focus").
#pragma once
#include <cstdint>
#include <cstring>

namespace kw::rider_focus {

// The player slots the game's observer list walks (ObserverList compares the slot with 0x10 and skips the rest); a
// player's entity id is its slot + 1.
constexpr uint32_t kPlayers = 16;

// How far body and focus are let apart, in metres. The game itself leaves a seated player's focus one step behind their
// body: player_focus runs before the seat programs, so the gap is how far the seat moved in one step, and a step moves a
// body by at most 0.05 s of its speed. The fastest flight measured with a rider (90 m/s) is 4.5 m of that, and a fall
// (20 m/s) is 1 m. 8 m covers 160 m/s. A player leaves their own prediction beyond 22 m and comes back within 18 m, so
// everything that could cost prediction is far above this line; a mount faster than 160 m/s only has the focus put on
// the body every step, which is where the player is.
constexpr double kApartMetres = 8.0;  // kiln-game-value: not a game value: Kiln's own line, from the reasoning above

// Where the fields lie on the running build; -1 = missing. A position is three int64, 32.32 fixed-point metres.
struct Layout {
    int64_t focus = -1;     // PlayerFocus: position
    int64_t body = -1;      // CurrentTransform: transform.position
    int64_t spark = -1;     // PlayerState: buildingSparkEntityId (u32), set while the player is in building fly
    int64_t mask = -1;      // PlayerInput: fromClient.mask (16 bits of client flags)
    uint16_t free_cam = 0;  // the mask's IsInFreeCam bit
};
inline bool complete(const Layout& l) { return l.focus >= 0 && l.body >= 0 && l.spark >= 0 && l.mask >= 0 && l.free_cam; }

enum class Part : uint32_t { Attachment, SlotAttachment, Focus, Body, State, Input };
constexpr uint32_t kParts = 6;

// One component of one player; data is null when the player has none.
struct View {
    uint8_t* data = nullptr;
    uint64_t size = 0;
};

constexpr uint64_t kPosition = 3 * sizeof(int64_t);

inline bool holds(const View& v, int64_t at, uint64_t bytes) {
    return v.data && at >= 0 && static_cast<uint64_t>(at) <= v.size && bytes <= v.size - static_cast<uint64_t>(at);
}

inline bool apart(const uint8_t* a, const uint8_t* b) {
    int64_t x[3], y[3];
    std::memcpy(x, a, sizeof x);
    std::memcpy(y, b, sizeof y);
    double sum = 0;
    for (int i = 0; i < 3; ++i) {
        const double d = (static_cast<double>(x[i]) - static_cast<double>(y[i])) / 4294967296.0;
        sum += d * d;
    }
    return sum > kApartMetres * kApartMetres;
}

// Puts the focus of every seated player on their body where the two are apart; how many it moved. `read(player, part)`
// is that player's component. Nothing else of a player who isn't seated is read, and a player the game gives another
// focus on purpose keeps it: building fly (player_control_building_fly_mode writes the spark's position) and the free
// camera (player_focus writes the camera's).
template <class Read>
uint32_t follow(const Layout& l, Read&& read) {
    uint32_t moved = 0;
    for (uint32_t player = 1; player <= kPlayers; ++player) {
        if (!read(player, Part::Attachment).data && !read(player, Part::SlotAttachment).data) continue;
        const View focus = read(player, Part::Focus), body = read(player, Part::Body);
        if (!holds(focus, l.focus, kPosition) || !holds(body, l.body, kPosition) ||
            !apart(focus.data + l.focus, body.data + l.body))
            continue;
        const View state = read(player, Part::State);
        uint32_t spark = 0;
        if (!holds(state, l.spark, sizeof spark)) continue;
        std::memcpy(&spark, state.data + l.spark, sizeof spark);
        if (spark) continue;
        const View input = read(player, Part::Input);
        uint16_t mask = 0;
        if (holds(input, l.mask, sizeof mask)) std::memcpy(&mask, input.data + l.mask, sizeof mask);
        if (mask & l.free_cam) continue;
        std::memcpy(focus.data + l.focus, body.data + l.body, kPosition);
        ++moved;
    }
    return moved;
}

}  // namespace kw::rider_focus
