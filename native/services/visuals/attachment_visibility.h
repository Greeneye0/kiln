// SPDX-License-Identifier: MIT
// Immutable per-owner display requests. Only the dynamic render predicate's
// argument changes. With no matching request the original pointer passes through.
#pragma once
#include <algorithm>
#include <chrono>
#include <cstdint>
#include <cstring>
#include <memory>
#include <mutex>
#include <string_view>
#include <utility>
#include <vector>

#include "services/kiln_visuals.h"

namespace kav {

inline bool valid_attachment(const KilnVisualsAttachment& a) {
    constexpr uint32_t known = KILN_VISUALS_ATTACH_RIGID | KILN_VISUALS_ATTACH_DYNAMIC | KILN_VISUALS_ATTACH_SERVER_SLOT;
    constexpr uint8_t zero[16]{};
    return a.size >= sizeof a && !a.reserved && a.parent > 1023 && a.child > 1023 && a.parent != a.child &&
           a.incarnation && a.parent_incarnation && a.session && a.slot <= UINT8_MAX && !(a.flags & ~known) &&
           (!!(a.flags & KILN_VISUALS_ATTACH_RIGID) != !!(a.flags & KILN_VISUALS_ATTACH_DYNAMIC)) &&
           std::memcmp(a.template_guid, zero, sizeof zero) && std::memcmp(a.model_guid, zero, sizeof zero);
}

inline bool back_slot(std::string_view name) {
    return name == "Chest" || name == "Back" || name == "Pelvis";
}

inline bool player_back(const KilnVisualsAttachment& a) {
    constexpr uint8_t zero[16]{};
    return a.size >= sizeof a && a.flags == KILN_VISUALS_ATTACH_PLAYER_BACK && !a.reserved &&
           a.parent && a.parent <= 1023 && !a.child && !a.session && !a.incarnation && !a.parent_incarnation &&
           !a.slot && !std::memcmp(a.template_guid, zero, sizeof zero) && std::memcmp(a.model_guid, zero, sizeof zero);
}

class VisibilityPlan {
    using Clock = std::chrono::steady_clock;
    using Model = std::pair<uint64_t, uint64_t>;
    struct Entry {
        Model model;
        KilnOwner owner;
        uint32_t client;
        uint64_t world;
        KilnVisualsAttachment attachment;
        Clock::time_point expires;
    };
    using Entries = std::vector<Entry>;
    std::mutex mu_;
    std::shared_ptr<const Entries> active_;

    std::shared_ptr<const Entries> snapshot() {
        std::lock_guard lock(mu_);
        return active_;
    }

public:
    // Writers (including retirement and unload) serialized by the service.
    // Readers never hold the lock across a Kiln or engine call.
    KilnResult replace(KilnOwner owner, uint32_t client, uint64_t world, const KilnVisualsAttachmentHide* rows,
                       uint32_t count, Clock::time_point now = Clock::now()) {
        if (!owner || (count && (!client || !world || !rows))) return KILN_ERR_INVALID_ARGUMENT;
        for (uint32_t i = 0; i < count; ++i)
            if ((!valid_attachment(rows[i].attachment) && !player_back(rows[i].attachment)) ||
                rows[i].reserved || !rows[i].remaining_ms)
                return KILN_ERR_INVALID_ARGUMENT;
        const auto old = snapshot();
        if (!old && !count) return KILN_OK;
        auto next = std::make_shared<Entries>();
        if (old) {
            for (const auto& r : *old)
                if (r.owner != owner && r.expires > now) next->push_back(r);
        }
        for (uint32_t i = 0; i < count; ++i) {
            const auto& r = rows[i];
            Model model;
            std::memcpy(&model.first, r.attachment.model_guid, sizeof model.first);
            std::memcpy(&model.second, r.attachment.model_guid + sizeof model.first, sizeof model.second);
            next->push_back({model, owner, client, world, r.attachment, now + std::chrono::milliseconds(r.remaining_ms)});
        }
        std::sort(next->begin(), next->end(), [](const Entry& a, const Entry& b) { return a.model < b.model; });
        std::lock_guard lock(mu_);
        active_ = next->empty() ? nullptr : std::move(next);
        return KILN_OK;
    }

    void clear() {
        std::lock_guard lock(mu_);
        active_.reset();
    }
    bool empty() { return !snapshot(); }

    template<class Event, class Current, class Match>
    void apply(Event& event, Current current, Match match, Clock::time_point now = Clock::now()) {
        const auto rows = snapshot();
        if (!rows) return;
        const Model model{event.modelLo, event.modelHi};
        auto i = std::lower_bound(rows->begin(), rows->end(), model, [](const Entry& r, Model m) { return r.model < m; });
        if (i == rows->end() || i->model != model) return;
        // Resolve the program's current child only for matching model GUIDs.
        uint32_t child = 0;
        if (!current(event.context, &child)) return;
        for (; i != rows->end() && i->model == model; ++i) {
            if (now >= i->expires || child <= 1023 || (i->attachment.child && i->attachment.child != child)) continue;
            auto candidate = i->attachment;
            candidate.child = child;
            if (match(i->client, i->world, candidate)) {
                // IsHidden reads up to two bytes synchronously. No game memory
                // or other owner's input is retained or modified.
                static constexpr uint8_t hidden[2] = {1, 0};
                if (snapshot() == rows) event.hide = const_cast<uint8_t*>(hidden);
                return;
            }
        }
    }
};
}  // namespace kav
