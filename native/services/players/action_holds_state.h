// SPDX-License-Identifier: MIT
#pragma once

#include <array>
#include <cstdint>

namespace kiln::actionholds {

inline constexpr uint32_t Move = 1, Glide = 2, Dodge = 4, Build = 8;
inline constexpr uint32_t All = Move | Glide | Dodge | Build;

struct PlayerKey {
    uint64_t world = 0;
    uint32_t entity = 0;
    uint64_t connection = 0;
    bool operator==(const PlayerKey&) const = default;
};

// Native entry points and programs share a mutex around this store. The hot path has an independent empty check.
class Holds {
public:
    struct Hold {
        uint64_t id = 0, owner = 0;
        PlayerKey player;
        uint32_t actions = 0;
        bool remote = false;
    };

    const Hold* find(uint64_t owner, uint64_t id) const {
        if (!owner || !id) return nullptr;
        for (const auto& hold : slots_)
            if (hold.id == id && hold.owner == owner) return &hold;
        return nullptr;
    }

    uint64_t acquire(uint64_t owner, PlayerKey player, uint32_t actions, uint32_t available, bool remote = false) {
        if (!owner || !player.world || !player.entity || !player.connection || !actions || (actions & ~available))
            return 0;
        for (auto& slot : slots_) {
            if (slot.id) continue;
            if (!next_) return 0;
            slot = {next_++, owner, player, actions, remote};
            ++count_;
            return slot.id;
        }
        return 0;
    }

    bool release(uint64_t owner, uint64_t id) {
        if (!owner || !id) return false;
        for (auto& slot : slots_) {
            if (slot.id != id) continue;
            if (slot.owner != owner) return false;
            erase(slot);
            break;
        }
        return true;
    }

    uint32_t mask(PlayerKey player) const {
        uint32_t result = 0;
        for (const auto& slot : slots_)
            if (slot.id && slot.player == player) result |= slot.actions;
        return result;
    }

    struct Snapshot {
        uint64_t newest = 0;
        uint32_t actions = 0;
    };

    Snapshot snapshot(PlayerKey player) const {
        Snapshot result{};
        for (const auto& hold : slots_) {
            if (!hold.id || !hold.remote || hold.player != player) continue;
            if (hold.id > result.newest) result.newest = hold.id;
            result.actions |= hold.actions;
        }
        return result;
    }

    template <class Gone> void remove_if(Gone gone) {
        for (auto& slot : slots_)
            if (slot.id && gone(slot.player)) erase(slot);
    }

    void remove(PlayerKey player) { remove_if([&](PlayerKey key) { return player == key; }); }
    void remove_remote(uint32_t entity, uint64_t connection) {
        for (auto& slot : slots_)
            if (slot.id && slot.remote && slot.player.entity == entity && slot.player.connection == connection)
                erase(slot);
    }
    void clear_remote() {
        for (auto& slot : slots_)
            if (slot.id && slot.remote) erase(slot);
    }
    void retire(uint64_t owner) {
        for (auto& slot : slots_)
            if (slot.id && slot.owner == owner) erase(slot);
    }
    void clear() {
        slots_ = {};
        count_ = 0;
    }
    bool active() const { return count_ != 0; }

private:
    void erase(Hold& slot) {
        slot = {};
        --count_;
    }
    std::array<Hold, 256> slots_{};
    uint64_t next_ = 1;
    uint32_t count_ = 0;
};

// A confirmation covers only the same player incarnation and the holds that existed when it was sent.
struct Confirmation {
    PlayerKey player;
    uint64_t newest = 0;
    uint32_t machine = 0, actions = 0;

    bool covers(const Holds::Hold& hold, uint32_t current_machine) const {
        return hold.remote && machine == current_machine && player == hold.player &&
               hold.id <= newest && (actions & hold.actions) == hold.actions;
    }
};

// An input held during the hold is never replayed as a new press. Axes and continuous levels can resume immediately.
class InputRearm {
public:
    uint64_t filter(uint64_t raw, uint64_t suppressed, uint64_t edge_actions,
                    std::array<uint64_t, 2> groups = {}) {
        const uint64_t pending = latched_ | (suppressed & edge_actions);
        latched_ = pending & raw;
        // Tap, hold and release may arrive in later frames of the same physical press.
        for (const auto group : groups)
            if ((pending & group) && (raw & group)) latched_ |= group;
        return raw & ~(suppressed | latched_);
    }
    bool empty() const { return latched_ == 0; }

private:
    uint64_t latched_ = 0;
};

// Only the currently negotiated server link may call update. The receiver supplies its local session and link
// stamps (not properties of a packet). A zero mask remains a revision tombstone until that link or session ends.
class Projection {
public:
    bool update(uint64_t session, uint32_t entity, uint64_t link, uint64_t revision, uint32_t actions,
                uint32_t installed) {
        if (!session || !entity || !link || !revision || (actions & ~installed)) return false;
        if (session < session_ || link < link_) return false;
        if (session == session_ && link == link_ && revision <= revision_) return false;
        session_ = session;
        entity_ = entity;
        link_ = link;
        revision_ = revision;
        actions_ = actions;
        return true;
    }
    uint32_t mask(uint64_t session, uint32_t entity, uint64_t link) const {
        return session == session_ && entity == entity_ && link == link_ ? actions_ : 0;
    }
    bool matches(uint64_t session, uint32_t entity, uint64_t link, uint64_t revision, uint32_t actions) const {
        return session == session_ && entity == entity_ && link == link_ && revision == revision_ && actions == actions_;
    }
    uint32_t entity() const { return entity_; }
    void clear() { *this = {}; }

private:
    uint64_t session_ = 0, link_ = 0, revision_ = 0;
    uint32_t entity_ = 0, actions_ = 0;
};

}  // namespace kiln::actionholds
