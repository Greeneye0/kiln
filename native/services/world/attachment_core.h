// SPDX-License-Identifier: MIT
#pragma once

#include <array>
#include <cmath>
#include <deque>
#include <map>
#include <mutex>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "attachment_safety.h"
#include "attachment_lab_rider.h"
#include "rider_pairs.h"

namespace kw::attachments {

using Key = KilnAttachmentKey;
using Request = KilnAttachmentRequest;
using State = KilnAttachmentState;
using Offset = KilnAttachmentOffset;

inline bool same(const Key& a, const Key& b) {
    return a.entity == b.entity && a.generation == b.generation && a.world == b.world &&
           a.player_session == b.player_session;
}

inline constexpr float kTestedOffsetMetres = 1000000.0f;
// Game WorldPosition is signed 32.32 fixed-point (±2^31 m).
inline constexpr float kMaxOffsetMetres = 2147483648.0f;

inline bool valid_offset(const Offset& offset) {
    double norm = 0;
    for (float n : offset.position)
        if (!std::isfinite(n) || std::abs(n) >= kMaxOffsetMetres) return false;
    for (float q : offset.orientation) norm += static_cast<double>(q) * q;
    return std::abs(norm - 1.0) <= 0.001;
}

inline bool far_offset(const Offset& offset) {
    for (float n : offset.position)
        if (std::abs(n) > kTestedOffsetMetres) return true;
    return false;
}

// Byte-for-byte form of the qualified root component. Reflected names, sizes and offsets are checked before use.
struct Root {
    uint32_t parent;
    std::array<float, 3> local;
    std::array<float, 3> world;
    std::array<float, 4> rotation;
    bool operator==(const Root&) const = default;
};
// kiln-game-value: kiln.types verifies the local mirror size and named offsets in root_layout before enabling writes.
static_assert(sizeof(Root) == 44 && offsetof(Root, local) == 4 &&
              offsetof(Root, world) == 16 && offsetof(Root, rotation) == 28);

// Only the first 48 bytes are the requested relation. The game's two
// programs share the remainder as scratch, including its updated flag.
struct SlotRecipe {
    std::array<float, 3> local, world;
    std::array<float, 4> rotation;
    uint8_t target, slot, ignore_orientation, pad;
    uint32_t parent;
    bool operator==(const SlotRecipe&) const = default;

    Root root() const { return {parent, local, world, rotation}; }
};
struct SlotComponent {
    SlotRecipe recipe;
    std::array<uint8_t, 64> scratch;
};
// kiln-game-value: kiln.types verifies the slot component size and named recipe offsets in point_layout before enabling writes.
static_assert(sizeof(SlotRecipe) == 48 && offsetof(SlotRecipe, parent) == 44 &&
              sizeof(SlotComponent) == 112);
inline constexpr uint32_t kSlotCount = 36;

enum class Identity { Alive, Gone, Disconnected, Unknown };
enum class Component { Absent, Present, Unknown };

struct Body {
    Identity identity = Identity::Unknown;
    bool known = false;
    bool player = false;
    bool dead = false;
    bool has_transform = false;
    bool slot_link = false;
    Component root = Component::Unknown;
    Root bytes{};
    Component point = Component::Absent;
    SlotRecipe slot{};
    bool moving_platform = false;

    Component component(bool animated) const { return animated ? point : root; }
};

// What Kiln knows of a teleport for a rider.
struct Call {
    bool teleport = false;   // one waits for the step about to run
    bool kiln = false;       // and it was asked for through kiln.world: a mod or a command
    bool returning = false;  // the game sends this player home now, and the rider is to stay in the seat all the same
};
// A seated rider whom the step about to run may teleport away.
struct Leaving {
    Key child;
    KilnEntity parent = 0;
    bool point = false;
};
// The parent of a seat whose rider was teleported away. The game's seat programs leave a child whose parent they don't find
// where it is, and no entity can have this id: a player's is at most 64, the game counts the others up from 1024, and those
// of the world's own objects have the top bit. 0 won't do: a slot seat takes the child's own parent for it.
inline constexpr KilnEntity kNobody = 1023;

struct Game {
    virtual ~Game() = default;
    virtual Call call(Key) { return {}; }
    virtual uint64_t world() = 0;
    virtual bool available() = 0;
    virtual bool point_ready(Key, uint32_t) { return false; }
    // The body's own scale, upwards: a root seat on it inherits it. False when it cannot be read.
    virtual bool body_scale(Key, float*) { return false; }
    virtual bool rider_ready(Key, AdmittedRider&, bool worker = false) = 0;
    virtual bool owner_alive(KilnOwner owner) = 0;
    virtual Body inspect(Key key) = 0;
    virtual const KilnAttachmentSafetyApi* safety() = 0;
    virtual bool invoke(KilnAttachmentWatchFn callback, uint32_t phase, const State& state, void* user) {
        return callback(phase, &state, user);
    }
    virtual void warn(const char*) {}
};

enum class Operation { Add, Write, Remove };
struct Work {
    Operation operation;
    KilnHandle handle;
    Key child, parent;
    Root before{}, after{};
    bool player = false;
    uint64_t revision = 0;
    bool point = false;
    uint8_t before_slot = 0, after_slot = 0;
};
struct Result {
    KilnHandle handle;
    Operation operation;
    bool submitted;
};

class Lifecycle {
public:
    explicit Lifecycle(Game& game) : game_(game) {}

    State attach(KilnOwner owner, Request request);
    State update(KilnOwner owner, KilnHandle handle, const Offset& offset);
    State query(KilnOwner owner, KilnHandle handle);
    State end(KilnOwner owner, KilnHandle handle);
    // end, with the exit a mod chose (KILN_ATTACH_EXIT_*): watches can veto it as they veto end.
    State end_as(KilnOwner owner, KilnHandle handle, uint32_t exit);
    State force_end(KilnOwner owner, KilnHandle handle);
    bool observed_point(KilnEntity child, KilnAttachmentPointObservation& out);

    KilnHandle watch(KilnOwner owner, KilnAttachmentWatchFn callback, void* user);
    bool unwatch(KilnOwner owner, KilnHandle handle);
    std::vector<Work> advance(const std::vector<Result>& results);
    // After advance: the seated riders whose teleport is to take them away, if the step applies it. In a step the game
    // puts the riders on their seats after it has teleported, so their seats have to let go in between
    // (rider_departures.h). `clock` is the game's 60 Hz clock.
    std::vector<Leaving> leaving(uint32_t clock);
    // Before advance: the last step teleported this rider, and the seat's component has kNobody as its parent since. The
    // relation ends like one the rider got off of: protected until they stand, and never moved by the recovery.
    void left(KilnEntity child);
    void world_stopping();
    bool can_execute(const Work& work);
    bool idle() const { return rows_.empty(); }
    // The players whose seat was in the engine when advance() last looked: who sits on whom in this step.
    const std::vector<kw::pairs::Pair>& seated() const { return seated_; }

private:
    struct Link {
        State state{};
        Root bytes{};
        const KilnAttachmentSafetyApi* safety = nullptr;
        KilnHandle guard = 0;
        uint64_t confirmed = 0;
        AdmittedRider rider{};
    };
    struct Row {
        Link current;
        Link pending;
        bool submitted = false;
        bool installed = false;
        bool deferred_prepare = false;
        unsigned tries = 0;
        uint64_t revision = 0;
        bool left = false;       // a teleport took the rider off this seat
        bool returning = false;  // the game's return home was under way at `returned_at`
        uint32_t returned_at = 0;
    };
    struct Watch {
        KilnOwner owner;
        KilnAttachmentWatchFn callback;
        void* user;
    };

    uint32_t validate(const Request& request, const Row* old, bool* player, AdmittedRider& rider, bool worker = false);
    uint32_t check_parent(const Request& request);
    float seat_height(const Request& seat);
    bool notify(uint32_t phase, const State& state);
    void retire(Row& row, uint32_t reason);
    static bool ours(const Row& row, const Body& child);
    void terminal(Link& link, uint32_t reason, std::vector<State>& events);
    Row* row_for(KilnHandle handle);
    Row* child_row(KilnEntity child);
    bool unchanged(KilnEntity child, KilnHandle handle, uint64_t revision);
    void warn_once(KilnOwner owner, uint32_t kind, const char* fmt, ...);

    // The tick thread owns the graph. During a step the program worker also
    // reads it in can_execute. Serialize tick-side mutations with that read,
    // keeping mod callbacks outside the lock. Pre and STOPPING run after jobs drain.
    std::mutex graph_mutex_;
    Game& game_;
    std::map<KilnEntity, Row> rows_;
    std::unordered_map<KilnHandle, KilnEntity> by_handle_;
    std::unordered_set<uint64_t> warned_;
    std::vector<kw::pairs::Pair> seated_;
    std::map<KilnHandle, State> terminal_;
    std::deque<KilnHandle> terminal_order_;
    std::map<KilnHandle, Watch> watches_;
    uint64_t next_ = 1;
    unsigned notifying_ = 0;
};

}  // namespace kw::attachments
