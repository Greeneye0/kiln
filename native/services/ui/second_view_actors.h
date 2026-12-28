// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, group tables, model chains and cloth checks)
// gate: binder localRender (posed copies in the owned scene only)
#pragma once
#include "second_view_plants.h"

namespace kui::wview::content {
struct Pose {
    Address skeleton;
    uint32_t start, count, allocation;
    uint8_t pad[52];
    Address first;
    bool operator==(const Pose& other) const {
        return skeleton == other.skeleton && start == other.start && count == other.count &&
               allocation == other.allocation && first == other.first;
    }
};
struct Groups {
    Pages pages{};
    Address locals{};
    uint64_t joints{};
    bool load(Mem& m, Address scene) {
        // kiln-game-value: sigdb @items/PosePages, @items/JointStorage, @items/Joints
        return range(scene, 0x8d0) && pages.load(m, scene + 0x3c0) && m.get(scene + 0x8c0, &locals) &&
               m.get(scene + 0x8c8, &joints) && joints <= UINT32_MAX && (!pages.count || (joints && range(locals, joints * 48)));
    }
    bool unchanged(Mem& m, Address scene) const {
        Groups g;
        return g.load(m, scene) && g.pages == pages && g.locals == locals && g.joints == joints;
    }
    bool away(const Groups& b) const {
        return !pages.count || !b.pages.count ||
               (separate(pages.pages, pages.count * 64, b.pages.pages, b.pages.count * 64) &&
                separate(locals, joints * 48, b.locals, b.joints * 48));
    }
    Address entry(Mem& m, Id id) const {
        // kiln-game-value: sigdb @items/PoseEntry, anim/scene.entry_pose
        return pages.entry(m, id, 0x98);
    }
    bool read(Mem& m, Id id, Pose& p, Guid& guid, Address expected = 0) const {
        const auto e = entry(m, id);
        return e && (!expected || expected == e) && m.get(e + 8, &p) && p.allocation && p.count && p.count <= 1024 &&
               p.start <= joints && p.count <= joints - p.start &&
               range(p.skeleton, sizeof guid) && m.get(p.skeleton, &guid) && bool(guid);
    }
};
enum class Cloth { ready, unreadable, broken };
inline Cloth cloth_state(Mem& m, const Instance& part) {
    if (!part.pieces) return Cloth::ready;
    if (part.pieces > 64 || !range(part.cloth, part.pieces * 104)) return Cloth::broken;
    for (uint32_t i = 0; i != part.pieces; ++i) {
        Address simulation;
        // kiln-game-value: sigdb @items/Cloth, Town Portals OwnedClothSound, one simulation per piece
        if (!m.get(part.cloth + i * 0x68, &simulation)) return Cloth::unreadable;
        if (!range(simulation, 8)) return Cloth::broken;
        uint64_t header;
        if (!m.get(simulation, &header)) return Cloth::unreadable;
    }
    return Cloth::ready;
}

struct Actor {
    Twin group;
    double d;
    uint32_t start, count;
    // Keep just the identity, without the intervening bytes of the game record.
    struct Snapshot {
        Address skeleton, first;
        uint32_t start, count, allocation, owned_start, owned_allocation;
        bool matches(const Pose& p, const Pose& owned) const {
            return skeleton == p.skeleton && first == p.first && start == p.start && count == p.count &&
                   allocation == p.allocation && owned_start == owned.start && owned_allocation == owned.allocation;
        }
    } pose;
    uint64_t last;
    Address owned_entry;  // Identity only. Re-resolve through today's page directory before use.
};
struct Actors {
    Queue q;
    std::vector<Actor> live;
    std::vector<Twin> parts;
    std::vector<Id> ids;
    std::array<Id, capacity> present{};
    struct Bad { Id group, part; Guid guid; };
    std::unique_ptr<Bad[]> bad{new Bad[capacity]};
    std::array<uint64_t, capacity / 64> blocked{};
    alignas(16) uint8_t joints[1024 * 48];
    uint32_t page = 0, cursor = 0, missed = 0;
    Actors() {
        live.reserve(capacity);
        parts.reserve(capacity);
        ids.reserve(capacity);
        q.candidates.reserve(capacity);
    }
    static Id handle(Step& s, Address at) {
        if (at < s.from.rows || at - s.from.rows >= s.from.size * sizeof(Instance)) return 0;
        const auto index = uint32_t((at - s.from.rows) / sizeof(Instance));
        return s.from.at(index) == at ? s.from.id_at(s.m, index) : 0;
    }
    static bool within_range(Step& s, const Pose& p, double& d, double metres) {
        Instance part;
        if (!s.from.read(s.m, handle(s, p.first), part)) return false;
        d = part.transform.distance(s.shot);
        return d <= squared(metres);
    }
    void ban(Id group, const Twin& t) {
        const auto i = group & 65535;
        blocked[i / 64] |= uint64_t(1) << (i % 64);
        bad[i] = {group, t.source, t.guid};
    }
    bool cloth(Mem& m, Id group, const Twin& t, const Instance& y) {
        const auto state = cloth_state(m, y);
        if (state == Cloth::broken) ban(group, t);
        return state == Cloth::ready;
    }
    bool banned(Step& s, Id group) {
        const auto i = group & 65535;
        auto& word = blocked[i / 64];
        const auto mask = uint64_t(1) << (i % 64);
        if (!(word & mask)) return false;
        Instance a;
        Guid guid;
        const auto& e = bad[i];
        if (e.group == group && s.from.read(s.m, e.part, a) && a.group == group && s.model(a, guid) && e.guid == guid) return true;
        word &= ~mask;
        return false;
    }
    static bool owns(Step& s, const Groups& to, const Actor& a) {
        Groups current;
        return a.owned_entry && current.load(s.m, s.to.scene) && current.pages == to.pages &&
               current.entry(s.m, a.group.own) == a.owned_entry;
    }
    // Removing a bound part also unlinks it from the group. Verify its page before both calls.
    void drop(Step& s, const Groups& to, const Actor& a) {
        if (!s.safe || (a.group.own && !owns(s, to, a))) { s.safe = false; return; }
        ids.clear();
        for (uint32_t i = 0; i < a.count; ++i) {
            const auto id = parts[a.start + i].own;
            if (s.removable(id)) ids.push_back(id);
            if (!s.safe) return;
        }
        if (!ids.empty()) {
            const Span batch{ids.data(), ids.size()};
            s.call.remove(s.scene(), &batch);
            if (!s.recheck()) return;
        }
        if (a.group.own) {
            if (!owns(s, to, a)) { s.safe = false; return; }
            s.call.destroy(s.scene(), a.group.own);
            if (!s.recheck()) return;
        }
        present[a.group.source & 65535] = 0;
    }
    void clear(Step& s, const Groups& to, Count& c) {
        for (auto& a : live) {
            drop(s, to, a);
            if (!s.safe) return;
        }
        c.removed += uint32_t(live.size());
        live.clear();
        parts.clear();
        q.reset();
        page = cursor = missed = 0;
    }
    bool valid(Step& s, const Groups& from, const Groups& to, const Actor& a, Pose& p, Pose& other) const {
        Guid guid;
        if (!from.unchanged(s.m, s.from.scene) || !to.unchanged(s.m, s.to.scene) || !from.away(to) ||
            !from.read(s.m, a.group.source, p, guid) || guid != a.group.guid ||
            !to.read(s.m, a.group.own, other, guid, a.owned_entry) || guid != a.group.guid || other.count != p.count) return false;
        const auto size = size_t(p.count) * 48;
        return separate(from.locals + size_t(p.start) * 48, size, to.locals + size_t(other.start) * 48, size);
    }
    // On admission and again every drawing. A changed chain is rebuilt, never posed by a partly matching skeleton.
    uint32_t pose(Step& s, const Groups& from, const Groups& to, Actor& a, uint64_t now, bool refresh) {
        Pose p, owned;
        if (!valid(s, from, to, a, p, owned)) return KILN_RENDER_VIEW_POSE;
        if (a.count > s.opt.parts) return KILN_RENDER_VIEW_PARTS;
        Address current = p.first;
        for (uint32_t i = 0; i < a.count; ++i) {
            const auto& part = parts[a.start + i];
            Instance x, y;
            Guid guid;
            if (current != s.from.at(part.source) || !s.from.read(s.m, part.source, x) || x.group != a.group.source ||
                !s.model(x, guid) || part.guid != guid || !s.same(part, x, y) || y.group != a.group.own) return KILN_RENDER_VIEW_INVALID;
            if (!i && (a.d = x.transform.distance(s.shot)) > squared(double(s.opt.actor_range) + 20))
                return KILN_RENDER_VIEW_DISTANCE;
            if (!cloth(s.m, a.group.source, part, y)) return KILN_RENDER_VIEW_CLOTH;
            if (refresh && !s.apply(part, x, y, true)) return KILN_RENDER_VIEW_INVALID;
            current = x.next;
        }
        if (current || !a.count) return KILN_RENDER_VIEW_PARTS;
        // Deferring a pose never defers safety checks. Never feed bad cloth to the next scene step.
        if (!refresh) return a.pose.matches(p, owned) && now - a.last <= 500 ? 0u : uint32_t(KILN_RENDER_VIEW_POSE);
        // Borrow no source pointer across a game call. A failed read never passes a truncated pose to the renderer.
        Pose check;
        if (!valid(s, from, to, a, check, owned) || !(check == p) ||
            !s.m.read(joints, from.locals + size_t(p.start) * 48, size_t(p.count) * 48) ||
            !valid(s, from, to, a, check, owned) || !(check == p)) return KILN_RENDER_VIEW_POSE;
        const Span span{joints, p.count};
        s.call.pose(s.scene(), a.group.own, &span);
        if (!s.recheck()) return KILN_RENDER_VIEW_INVALID;
        a.pose = {p.skeleton, p.first, p.start, p.count, p.allocation, owned.start, owned.allocation};
        a.last = now;
        return 0;
    }
    uint32_t create(Step& s, const Groups& from, Groups& to, Actor& a, Limit limit, uint64_t now) {
        Guid model;
        Pose p;
        if (!from.read(s.m, a.group.source, p, a.group.guid)) return KILN_RENDER_VIEW_POSE;
        if (!within_range(s, p, a.d, s.opt.actor_range)) return KILN_RENDER_VIEW_DISTANCE;
        // Validate the complete chain before making anything. The count bounds even a cycle of non-drawable rows.
        ids.clear();
        for (auto at = p.first; at;) {
            if (ids.size() >= s.opt.parts || ids.size() >= s.from.size || parts.size() + ids.size() >= s.to.size)
                return KILN_RENDER_VIEW_PARTS;
            Instance x;
            const auto id = handle(s, at);
            if (!s.from.read(s.m, id, x) || x.group != a.group.source || !s.model(x, model)) return KILN_RENDER_VIEW_INVALID;
            ids.push_back(id);
            at = x.next;
            if (limit.spent()) return KILN_RENDER_VIEW_BUDGET;
        }
        if (ids.empty() || !from.entry(s.m, a.group.source)) return KILN_RENDER_VIEW_INVALID;
        // Preflight can wait. Once started, finish this one validated group even if a call overruns.
        a.group.own = s.call.make_group(s.scene(), &a.group.guid);
        // The first group can allocate the first page. A later one can move the page list.
        Pose check, owned;
        if (!s.recheck()) return KILN_RENDER_VIEW_INVALID;
        if (!a.group.own) return KILN_RENDER_VIEW_ALLOCATION;
        Groups grown;
        if (!grown.load(s.m, s.to.scene) || !grown.away(from)) {
            // The storage changed under us. Leave the unverified allocation to the scene's destructor.
            s.safe = false;
            a.group.own = 0;
            return KILN_RENDER_VIEW_INVALID;
        }
        to = grown;
        a.owned_entry = to.entry(s.m, a.group.own);
        if (!a.owned_entry || !from.unchanged(s.m, s.from.scene) ||
            a.owned_entry == from.entry(s.m, a.group.source)) {
            s.safe = false;
            return KILN_RENDER_VIEW_INVALID;
        }
        if (!valid(s, from, to, a, check, owned) || !(p == check)) return KILN_RENDER_VIEW_POSE;
        for (auto& id : ids) {
            Instance x, y;
            if (!s.from.read(s.m, id, x) || x.group != a.group.source || !s.model(x, model)) return KILN_RENDER_VIEW_INVALID;
            const auto made = s.call.create(s.scene(), &model, &x.transform);
            if (!s.recheck()) return KILN_RENDER_VIEW_INVALID;
            if (!made) return KILN_RENDER_VIEW_ALLOCATION;
            parts.push_back({id, made, model});
            ++a.count;
            if (!s.same(parts.back(), x, y) || y.group) return KILN_RENDER_VIEW_INVALID;
            if (!cloth(s.m, a.group.source, parts.back(), y)) return KILN_RENDER_VIEW_CLOTH;
            id = made;
        }
        for (auto id : ids) if (!s.to.live(s.m, id)) return KILN_RENDER_VIEW_INVALID;
        if (!to.unchanged(s.m, s.to.scene) || to.entry(s.m, a.group.own) != a.owned_entry) return KILN_RENDER_VIEW_POSE;
        const Span batch{ids.data(), ids.size()};
        s.call.bind(s.scene(), &batch, a.group.own);
        if (!s.recheck()) return KILN_RENDER_VIEW_INVALID;
        return pose(s, from, to, a, now, true);
    }
    void discover(Step& s, Groups& from, Limit limit, Count& c, Id local) {
        while (page < from.pages.count && !limit.spent()) {
            Address rows;
            uint64_t slots;
            if (!from.pages.page(s.m, page, rows, slots)) {
                fail(c, KILN_RENDER_VIEW_INVALID);
                ++page;
                q.cursor = 0;
                continue;
            }
            while (q.cursor < slots) {
                // kiln-game-value: sigdb @items/PoseEntry, same stride as Groups::entry
                const Address entry = rows + q.cursor * 0x98;
                const auto index = (page << from.pages.shift) | q.cursor++;
                ++c.scanned;
                uint32_t generation;
                if (s.m.get(entry, &generation) && generation && generation <= 65535) {
                    const auto id = Id(generation << 16 | index);
                    Pose p;
                    Guid guid;
                    double d;
                    if (id && present[index] != id && from.read(s.m, id, p, guid) && p.first) {
                        if (id == local) omit(c, KILN_RENDER_VIEW_LOCAL);
                        else if (banned(s, id)) omit(c, KILN_RENDER_VIEW_CLOTH);
                        else if (within_range(s, p, d, s.opt.actor_range)) q.push({d, id});
                        else omit(c, KILN_RENDER_VIEW_DISTANCE);
                    }
                }
                if ((q.cursor & 7) == 0 && limit.spent()) return;
            }
            ++page;
            q.cursor = 0;
        }
        q.ready = page >= from.pages.count;
    }
    // Refresh whole poses in rotation. Keep the dense part ranges in storage order for one compaction pass.
    void update(Step& s, Groups& from, Groups& to, Limit limit, Count& c, Id local, uint64_t now) {
        if (q.begin(s.shot, s.opt.actor_range, page)) page = 0;
        // Reserve the last fifth for the final handle/cloth check between the step and recording.
        limit.stop *= 0.8;
        // If updates repeatedly leave no time to search or admit, give discovery a turn.
        // Older poses keep priority. A deferred actor still has its parts and cloth checked.
        const bool search = missed >= 3;
        const auto size = uint32_t(live.size());
        uint32_t next = size;
        for (uint32_t n = 0; n < size; ++n) {
            const auto i = (cursor + n) % size;
            auto& a = live[i];
            const bool refresh = (!search || now - a.last >= 400) && !limit.spent();
            const auto reason = a.group.source == local ? uint32_t(KILN_RENDER_VIEW_LOCAL) :
                pose(s, from, to, a, now, refresh);
            if (reason) {
                if (reason == KILN_RENDER_VIEW_LOCAL || reason == KILN_RENDER_VIEW_DISTANCE) omit(c, reason);
                else fail(c, reason);
                drop(s, to, a);
                if (!s.safe) return;
                a.count = 0;
                ++c.removed;
            } else if (!refresh) {
                if (next == size) next = i;
                ++c.waiting;
                c.reasons |= KILN_RENDER_VIEW_BUDGET;
            }
        }
        // A smaller maximum keeps the closest survivors, even if they moved since admission.
        Candidate cutoff{};
        const bool trim = size - c.removed > s.opt.actors;
        if (trim) {
            q.reset();
            page = 0;
            for (const auto& a : live) if (a.count) q.candidates.push_back({a.d, a.group.source});
            auto at = q.candidates.begin() + s.opt.actors;
            std::nth_element(q.candidates.begin(), at, q.candidates.end(), [](auto& x, auto& y) { return y < x; });
            cutoff = *at;
            q.reset();
        }
        cursor = 0;
        if (c.removed || trim) {
            uint32_t n = 0, write = 0;
            for (uint32_t i = 0; i < size; ++i) {
                auto& a = live[i];
                if (!a.count) continue;
                if (trim && !(cutoff < Candidate{a.d, a.group.source})) {
                    drop(s, to, a);
                    if (!s.safe) return;
                    omit(c, KILN_RENDER_VIEW_FULL);
                    ++c.removed;
                    continue;
                }
                if (i == next) cursor = n;
                if (write != a.start) std::memmove(parts.data() + write, parts.data() + a.start, a.count * sizeof(Twin));
                a.start = write;
                write += a.count;
                live[n++] = a;
            }
            parts.resize(write);
            live.resize(n);
        } else if (next < size) cursor = next;
        bool deferred = limit.spent();
        if (!q.ready) discover(s, from, limit, c, local);
        // The nearest new group gets one attempt. Leave the rest in distance order for the next drawing.
        while (q.ready && !q.candidates.empty() && !limit.spent()) {
            Actor a{};
            a.group.source = q.pop();
            if (a.group.source == local || present[a.group.source & 65535] || banned(s, a.group.source)) continue;
            uint32_t replace = uint32_t(live.size());
            if (live.size() >= s.opt.actors) {
                Pose p;
                Guid guid;
                if (!from.read(s.m, a.group.source, p, guid) || !within_range(s, p, a.d, s.opt.actor_range)) continue;
                auto farthest = std::max_element(live.begin(), live.end(), [](auto& x, auto& y) { return x.d < y.d; });
                if (farthest == live.end() || farthest->d <= a.d) {
                    omit(c, KILN_RENDER_VIEW_FULL, uint32_t(q.candidates.size() + 1));
                    q.candidates.clear();
                    break;
                }
                replace = uint32_t(farthest - live.begin());
            }
            a.start = uint32_t(parts.size());
            const auto why = create(s, from, to, a, limit, now);
            if (why) {
                drop(s, to, a);
                parts.resize(a.start);
                if (why == KILN_RENDER_VIEW_BUDGET) {
                    q.push({a.d, a.group.source});
                    deferred = true;
                } else fail(c, why);
            } else {
                // Keep a working actor if a closer candidate was invalid or could not be made.
                if (replace < live.size()) {
                    auto victim = live.begin() + replace;
                    drop(s, to, *victim);
                    if (!s.safe) return;
                    ++c.removed;
                    parts.erase(parts.begin() + victim->start, parts.begin() + victim->start + victim->count);
                    a.start -= victim->count;
                    for (auto i = victim + 1; i != live.end(); ++i) i->start -= victim->count;
                    live.erase(victim);
                    if (cursor > replace) --cursor;
                }
                live.push_back(a);
                present[a.group.source & 65535] = a.group.source;
            }
            break;
        }
        missed = !search && deferred ? missed + 1 : 0;
        c.shown = uint32_t(live.size());
        q.report(c);
        if (!q.ready && !q.cursor && q.candidates.empty() && page >= from.pages.count) page = 0;
    }
};
}  // namespace kui::wview::content
