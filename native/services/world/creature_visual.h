// SPDX-License-Identifier: MIT
#pragma once
#include <algorithm>
#include <mutex>
#include "attachment_core.h"
#include "../visuals/seh.h"

namespace kw::attachments {

using VisualGuid = std::array<uint8_t, 16>;

// Private v1 table shared with Kiln.Blocks. Only the server's tick thread, outside a Kiln
// program, may request transitions. The attachment program applies them when it next runs.
struct VisualRig {
    Key key;
    VisualGuid graph;
    uint64_t slots;
};
static_assert(sizeof(VisualRig) == 48);  // kiln-game-value: not a game value: Kiln's own creature_visuals v1 rig

struct VisualApi {
    KilnServiceHeader header;
    KilnResult (KILN_CALL* probe)(KilnOwner, KilnEntity, VisualRig*);
    KilnHandle (KILN_CALL* set)(KilnOwner, const VisualRig*, const VisualGuid*, uint32_t slot, KilnHandle replace);
    uint32_t (KILN_CALL* status)(KilnOwner, KilnHandle);
    uint32_t (KILN_CALL* remove)(KilnOwner, KilnHandle);
};

static_assert(sizeof(VisualApi) == 40);  // kiln-game-value: not a game value: Kiln's own creature_visuals v1 table

struct DeathLink {
    uint32_t parent;
    uint8_t on_death, pad[3];
};

inline Identity visual_identity(KilnResult opened, uint32_t generation, uint32_t expected) {
    if (opened == KILN_ERR_NOT_FOUND) return Identity::Gone;
    // A busy or stale open is retryable. A successful read with no incarnation
    // has lost coverage. The next serial for this ID would describe a new birth.
    if (opened != KILN_OK) return Identity::Unknown;
    if (!generation || (expected && expected != generation)) return Identity::Gone;
    return Identity::Alive;
}

inline bool matches_create(Key parent, const VisualGuid& model, const VisualGuid& guid,
                           const DeathLink& link, uint32_t size) {
    return guid == model && size == sizeof link && link.parent == parent.entity && link.on_death;
}

// Keep the buffers alive through the command's synchronous copy. The parent and
// template are the two selectors carried in the engine's replicated create.
template<class Send>
uint32_t create_visual(Key parent, const VisualGuid& visual, uint32_t link_hash, uint32_t range_hash,
                       uint32_t transient_hash, Send send) {
    const DeathLink link{parent.entity, 1, {}};
    const uint8_t range = 0, transient = 0;
    const kvis::seh::CreateEntityComp components[] = {
        {link_hash, 0, &link, sizeof link}, {range_hash, 0, &range, sizeof range},
        {transient_hash, 0, &transient, sizeof transient},
    };
    kvis::seh::CreateEntitySpec spec{};
    spec.parent_entity_id = parent.entity;
    std::copy(visual.begin(), visual.end(), spec.template_guid);
    spec.comps = components;
    spec.comp_count = std::size(components);
    return send(spec);
}

// The child is a visual, not a simulated body. Its template carries the whole
// SlotAttachment recipe. The engine creates it in the parent's replication tree.
// The program steps the table on a job worker. Tick-thread code can request in the
// middle of the step (a wrap stage or a system hook callback), so one lock guards it.
class CreatureVisuals {
    struct Child {
        Key key{};
        VisualGuid model{};
        uint32_t slot{};
        bool discard = false;
    };
    struct Row {
        KilnOwner owner;
        VisualRig rig;
        Child live{}, pending{};
        bool ending = false;
    };
    mutable std::mutex mutex_;
    std::map<KilnHandle, Row> rows_;
    KilnHandle next_ = 1;

    // Once a create has run, wait for its exact template and DespawnLink before
    // accepting a generation. A queued destroy is not a receipt: retry until gone.
    template<class Host>
    static Identity inspect(Host& host, Child& child, Key parent) {
        if (!child.key.entity) return Identity::Gone;
        const auto state = host.identify(child.key, parent, child.model);
        if (state == Identity::Gone) child = {};
        return state;
    }

    template<class Host>
    static bool advance(Host& host, Row& row) {
        auto& [owner, rig, live, pending, ending] = row;
        const bool had_live = live.key.entity != 0;
        const auto current = inspect(host, live, rig.key);
        const auto proposed = inspect(host, pending, rig.key);
        if (had_live && current == Identity::Gone && pending.model == VisualGuid{}) ending = true;
        uint64_t slots = 0;
        if (!ending) {
            const auto parent = host.slots(owner, rig, slots);
            if (parent == Identity::Unknown) return true; // retry without issuing a create or destroy
            if (parent != Identity::Alive) ending = true;
        }
        const auto initialized = [slots](const Child& c) { return slots & (uint64_t{1} << c.slot); };
        if (!ending && (pending.discard || !initialized(pending.model != VisualGuid{} ? pending : live))) {
            // A replacement can lose just its own slot between admission and
            // confirmation. Keep the old look and finish withdrawing any create,
            // even if the new slot comes back before the destroy is confirmed.
            if (pending.model != VisualGuid{} && live.key.entity && initialized(live)) {
                if (!pending.key.entity) pending = {};
                else {
                    pending.discard = true;
                    if (proposed == Identity::Alive) host.destroy(pending.key, rig.key);
                }
                return true;
            }
            ending = true;
        }
        if (ending) {
            if (current == Identity::Alive) host.destroy(live.key, rig.key);
            if (proposed == Identity::Alive) host.destroy(pending.key, rig.key);
            return live.key.entity || pending.key.entity;
        }
        if (pending.model == VisualGuid{}) return live.key.entity != 0;
        if (!pending.key.entity) {
            pending.key = {host.create(rig.key, pending.model), 0, rig.key.world, 0};
            if (!pending.key.entity) pending = {};
            return live.key.entity || pending.key.entity;
        }
        if (proposed == Identity::Alive) {
            if (current == Identity::Alive) host.destroy(live.key, rig.key);
            if (current == Identity::Gone) {
                live = pending;
                pending = {};
            }
        }
        return true;
    }

public:
    template<class Host>
    KilnHandle set(Host& host, KilnOwner owner, const VisualRig& rig, VisualGuid model, uint32_t slot, KilnHandle replace) {
        uint64_t slots = 0;
        if (!owner || !rig.key.entity || !rig.key.generation || !rig.key.world || rig.key.player_session ||
            model == VisualGuid{} || slot >= kSlotCount || host.slots(owner, rig, slots) != Identity::Alive ||
            !(slots & (uint64_t{1} << slot))) return 0;
        std::lock_guard lock(mutex_);
        if (replace) {
            auto it = rows_.find(replace);
            if (it == rows_.end()) return 0;
            auto& row = it->second;
            if (row.owner != owner || row.ending || !same(row.rig.key, rig.key) || row.rig.graph != rig.graph ||
                row.pending.model != VisualGuid{}) return 0;
            row.pending = {{}, model, slot};
            return replace;
        }
        if (!next_) return 0;
        auto id = next_++;
        rows_.emplace(id, Row{owner, rig, {}, {{}, model, slot}});
        return id;
    }

    uint32_t status(KilnOwner owner, KilnHandle handle) const {
        std::lock_guard lock(mutex_);
        auto it = rows_.find(handle);
        if (it == rows_.end() || it->second.owner != owner) return KILN_ATTACH_ENDED;
        if (it->second.ending) return KILN_ATTACH_ENDING;
        return it->second.pending.model != VisualGuid{} ? KILN_ATTACH_PENDING : KILN_ATTACH_ACTIVE;
    }

    bool remove(KilnOwner owner, KilnHandle handle) {
        std::lock_guard lock(mutex_);
        auto it = rows_.find(handle);
        if (it == rows_.end() || it->second.owner != owner || it->second.ending) return false;
        it->second.ending = true;
        return true;
    }

    template<class Host>
    void step(Host& host) {
        std::lock_guard lock(mutex_);
        for (auto it = rows_.begin(); it != rows_.end();)
            if (advance(host, it->second)) ++it;
            else it = rows_.erase(it);
    }

    void world_stopping() {
        std::lock_guard lock(mutex_);
        rows_.clear();
    }
};

} // namespace kw::attachments
