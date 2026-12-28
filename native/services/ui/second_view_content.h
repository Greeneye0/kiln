// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, scene tables and the order of calls)
// gate: binder localRender (only models of the second scene are changed)
// gate: raw-function typed renderer calls at the scene sync point, on the owned scene only.
#pragma once

#include "second_view_scene.h"
#include <algorithm>
#include <bit>
#include <cmath>
#include <memory>
#include <vector>

namespace kui::wview::content {
using Count = KilnRenderViewCount;
using Options = KilnRenderViewContent;
using Address = uintptr_t;
using Id = uint32_t;
struct Span { const void* data; uint64_t size; };
struct Guid {
    uint64_t low, high;
    bool operator==(const Guid&) const = default;
    explicit operator bool() const { return low || high; }
};
struct Transform {
    int64_t point[3];
    float rotation[4], scale[3];
    uint32_t padding;
    double distance(const Shot& shot) const {
        double d = 0;
        for (unsigned i = 0; i != 3; ++i) {
            const double x = double(point[i]) / 4294967296.0 - shot.position[i];
            d += x * x;
        }
        return d;
    }
    bool valid() const {
        double n = 0;
        for (float x : rotation) n += double(x) * x;
        for (float x : scale) if (!std::isfinite(x)) return false;
        return n > 0.5 && n < 1.5;
    }
};
// kiln-game-value: sigdb visuals/ModelCreate copies the 56 bytes of keen::WorldTransform
static_assert(sizeof(Transform) == 56);

// kiln-game-value: kept: client.d/view-content.json, visual-attachments.json, body-places.json.
// Only the two parameter ranges, colour, blend entries, flag and transform travel. Never the binding or visibility.
struct Instance {
    uint8_t previous[56];
    Transform transform;
    uint8_t skip70[4], colour[5], skip79[3], visibility[12], parameters[16], skip98[8];
    Address cloth;
    uint64_t pieces;
    uint8_t skipb0[16];
    uint64_t chains;
    uint8_t skipc8[16];
    uint64_t other;
    uint8_t skipe0[32];
    Address next, model;
    uint32_t dirty, meshes;
    uint8_t skip118[24];
    Id group;
    uint8_t skip134[8], flag, skip13d[15], shapes[80], shape_count, skip19d[3], tint[16];
};
// kiln-game-value: sigdb @items/Lookup, @items/Flag, outline/inst.binding, body/instance.blend_count
static_assert(sizeof(Instance) == 0x1b0 && offsetof(Instance, group) == 0x130 && offsetof(Instance, model) == 0x108 &&
              offsetof(Instance, flag) == 0x13c && offsetof(Instance, shape_count) == 0x19c);

inline bool range(Address p, size_t n) { return p > 65535 && p <= UINTPTR_MAX - n; }
inline bool separate(Address a, size_t na, Address b, size_t nb) {
    return range(a, na) && range(b, nb) && (a + na <= b || b + nb <= a);
}
inline constexpr uint32_t capacity = 65536;
inline constexpr double budget = 0.30;
inline double squared(double x) { return x * x; }
inline void omit(Count& c, uint32_t why, uint32_t n = 1) { c.omitted += n; c.reasons |= why; }
inline void fail(Count& c, uint32_t why) { ++c.failed; omit(c, why); }

struct Clock {
    int64_t (*now)();
    double (*ms)(int64_t);
    double since(int64_t start) const { return ms(now() - start); }
};
struct Limit {
    Clock clock;
    int64_t start;
    double stop = budget;
    bool spent() const { return clock.since(start) >= stop; }
    float elapsed() const { return float(clock.since(start)); }
};

// The ordinary clientMain calls stay clientMain. These typed targets belong to the renderer itself.
// Only used on a private scene after the player's step and before its own step, or for synchronous teardown.
struct Calls {
    Id (*create)(void*, const Guid*, const Transform*) = nullptr;
    void (*remove)(void*, const Span*) = nullptr;
    void (*move)(void*, const Span*, const Span*, uint8_t) = nullptr;
    void (*flag)(void*, Id, uint8_t) = nullptr;
    void (*dirty)(void*, void*, uint8_t) = nullptr;
    void (*zones)(void*, const Span*, const Span*) = nullptr;
    void (*plant)(void*, Id, uint32_t, uint8_t) = nullptr;
    Id (*make_group)(void*, const Guid*) = nullptr;
    void (*bind)(void*, const Span*, Id) = nullptr;
    void (*pose)(void*, Id, const Span*) = nullptr;
    void (*destroy)(void*, Id) = nullptr;
    bool objects() const { return create && remove && move && flag && dirty; }
    bool plants() const { return zones && plant; }
    bool actors() const { return objects() && make_group && bind && pose && destroy; }
};

// kiln-game-value: kept: view-content.json @items/Lookup, @items/Stage and @items/Active.
// A table is borrowed for this one step. A saved id includes the generation, never a borrowed pointer.
struct Table {
    Address scene{}, rows{}, generations{}, active{};
    uint64_t size{};
    bool load(Mem& m, Address s) {
        scene = s;
        uint64_t bytes, words;
        // kiln-game-value: sigdb @items/RowStorage, @items/GenerationStorage, @items/ActiveStorage. The three lengths
        // are in bytes, slots and 64-bit words respectively. The bitmap can have padding past the last slot.
        return range(s, 0xb00) && m.get(s + 0x1b0, &rows) && m.get(s + 0x1b8, &bytes) &&
               m.get(s + 0x1c8, &generations) && m.get(s + 0x1d0, &size) && size && size <= capacity &&
               m.get(s + 0x208, &active) && m.get(s + 0x210, &words) && bytes == size * sizeof(Instance) &&
               words >= (size + 63) / 64 && range(rows, bytes) && range(generations, size) && range(active, ((size + 63) / 64) * 8);
    }
    bool operator==(const Table&) const = default;
    bool unchanged(Mem& m) const {
        Table now;
        return now.load(m, scene) && *this == now;
    }
    bool away(const Table& b) const {
        const auto apart = [&](Address at, size_t n) {
            return separate(at, n, b.rows, b.size * sizeof(Instance)) && separate(at, n, b.generations, b.size) &&
                   separate(at, n, b.active, ((b.size + 63) / 64) * 8);
        };
        return scene != b.scene && apart(rows, size * sizeof(Instance)) && apart(generations, size) &&
               apart(active, ((size + 63) / 64) * 8);
    }
    static uint32_t index(Id id) { return id & 0xffffffu; }
    Address at(Id id) const { return rows + index(id) * sizeof(Instance); }
    bool lookup(Mem& m, uint32_t i, Id& id) const {
        uint8_t gen;
        uint64_t bits;
        id = 0;
        if (i >= size || !m.get(active + 8 * (i / 64), &bits)) return false;
        if (!(bits >> (i % 64) & 1)) return true;
        if (!m.get(generations + i, &gen) || !gen) return false;
        id = i | uint32_t(gen) << 24;
        return true;
    }
    Id id_at(Mem& m, uint32_t i) const {
        Id id;
        return lookup(m, i, id) ? id : 0;
    }
    bool live(Mem& m, Id id) const { return id && id_at(m, index(id)) == id; }
    bool read(Mem& m, Id id, Instance& row) const { return live(m, id) && m.get(at(id), &row); }
};

struct Twin { Id source, own; Guid guid; };
struct Candidate {
    double d;
    Id id;
    bool operator<(const Candidate& b) const { return d != b.d ? d > b.d : id > b.id; }
};
struct Queue {
    std::vector<Candidate> candidates;
    uint32_t cursor = 0;
    bool ready = false;
    double origin[3]{};
    float radius = 0;
    // A move to another place or a range change invalidates the distance ordering of deferred work.
    bool begin(const Shot& shot, float metres, uint32_t page = 0) {
        double distance = 0;
        for (unsigned i = 0; i < 3; ++i) distance += squared(shot.position[i] - origin[i]);
        if (radius == metres && distance <= squared(8.) && (page || cursor || ready || !candidates.empty())) return false;
        reset();
        std::memcpy(origin, shot.position, sizeof origin);
        radius = metres;
        return true;
    }
    void push(Candidate c) {
        if (candidates.size() >= capacity) return;
        candidates.push_back(c);
        std::push_heap(candidates.begin(), candidates.end());
    }
    Id pop() {
        std::pop_heap(candidates.begin(), candidates.end());
        const Id id = candidates.back().id;
        candidates.pop_back();
        return id;
    }
    void reset() { candidates.clear(); cursor = 0; ready = false; }
    void report(Count& c) {
        if (!ready) c.reasons |= KILN_RENDER_VIEW_SCANNING;
        if (candidates.empty() && ready) return reset();
        c.waiting += uint32_t(candidates.size());
        c.reasons |= KILN_RENDER_VIEW_BUDGET;
    }
};
struct Object { Twin twin; double distance; };
struct Objects {
    Queue queue;
    std::vector<Object> shown;
    // Sparse membership. An index is meaningful only if its dense entry points back at it.
    static_assert(capacity - 1 <= UINT16_MAX);
    std::array<uint16_t, capacity> where{};
    // Refresh in dense order. Keep a separate max heap so an insertion or lower limit can evict
    // the farthest in O(log N) without changing the refresh order. Only the live prefix is initialized.
    std::unique_ptr<uint16_t[]> order{new uint16_t[capacity]}, rank{new uint16_t[capacity]};
    void place(uint32_t at, uint32_t i) {
        order[at] = uint16_t(i);
        rank[i] = uint16_t(at);
    }
    void repair(uint32_t at, uint32_t i) {
        const auto d = shown[i].distance;
        while (at && shown[order[(at - 1) / 2]].distance < d) {
            const auto parent = (at - 1) / 2;
            place(at, order[parent]);
            at = parent;
        }
        for (uint32_t child = 2 * at + 1; child < shown.size(); child = 2 * at + 1) {
            if (child + 1 < shown.size() && shown[order[child + 1]].distance > shown[order[child]].distance) ++child;
            if (shown[order[child]].distance <= d) break;
            place(at, order[child]);
            at = child;
        }
        place(at, i);
    }
    void add(const Twin& t, double d) {
        const auto i = uint16_t(shown.size());
        where[Table::index(t.source)] = i;
        shown.push_back({t, d});
        repair(i, i);
    }
    void erase(uint32_t i) {
        const auto last = uint32_t(shown.size() - 1);
        const auto hole = rank[i];
        if (i != last) {
            shown[i] = shown.back();
            where[Table::index(shown[i].twin.source)] = uint16_t(i);
            place(rank[last], i);
        }
        shown.pop_back();
        if (hole != last) repair(hole, order[last]);
    }
    uint32_t cursor = 0;
    Objects() { queue.candidates.reserve(capacity); shown.reserve(capacity); }
    bool has(Id id) const {
        const auto i = where[Table::index(id)];
        return i < shown.size() && Table::index(shown[i].twin.source) == Table::index(id);
    }
};

struct Step {
    Mem& m;
    const Calls& call;
    Table from, to;
    const Shot& shot;
    const Options& opt;
    // Creation normally pops a fixed free list. If a call replaces either table, stop using all borrowed rows.
    // A failed cleanup read is different from a confirmed stale generation. Retire the scene in the former case.
    bool safe = true;
    bool recheck() {
        return safe = safe && to.unchanged(m) && (!from.size || from.unchanged(m));
    }
    bool removable(Id id) {
        if (!safe || !id) return false;
        Id current;
        if (!to.lookup(m, Table::index(id), current)) return safe = false;
        return current == id;
    }
    void* scene() const { return reinterpret_cast<void*>(to.scene); }
    // kiln-game-value: kept: visual-attachments.json, outline.json and Town Portals' ActorPartEligible.
    bool model(const Instance& a, Guid& guid) const {
        // kiln-game-value: sigdb visuals/ModelCreate and visuals/ModelDestroy, shared model guid
        return range(a.model, 0x68) && a.meshes && a.transform.valid() && a.shape_count <= 4 &&
               m.get(a.model + 0x18, &guid) && bool(guid);
    }
    bool rigid(const Instance& a) const {
        Address data, cloth;
        uint32_t n;
        // kiln-game-value: sigdb @items/Cloth and outline/res.model, Town Portals ActorPartEligible on client 27410447
        return !a.group && !a.pieces && !a.chains && !a.other && m.get(a.model + 0x60, &cloth) && !cloth &&
               m.get(a.model + 0x38, &data) && (!data || (range(data, 0xe4) && m.get(data + 0xe0, &n) && !n));
    }
    void drop(Id id) {
        const Span ids{&id, 1};
        if (removable(id)) {
            call.remove(scene(), &ids);
            recheck();
        }
    }
    bool same(const Twin& t, const Instance& original, Instance& copy) const {
        return from.live(m, t.source) && to.read(m, t.own, copy) && original.model && copy.model == original.model;
    }
    bool follow(const Twin& t, const Instance& a) {
        Instance b;
        return same(t, a, b) && !b.group && !b.pieces && !b.chains && !b.other && apply(t, a, b, false);
    }
    bool apply(const Twin& t, const Instance& a, const Instance& b, bool animated) {
        const Span ids{&t.own, 1}, where{&a.transform, 1};
        if (std::memcmp(&a.transform, &b.transform, sizeof(Transform))) {
            call.move(scene(), &ids, &where, 0);
            if (!recheck() || !to.live(m, t.own)) return false;
        }
        if (a.flag != b.flag) {
            if (!to.live(m, t.own)) return false;
            call.flag(scene(), t.own, a.flag);
            if (!recheck() || !to.live(m, t.own)) return false;
        }
        const auto target = to.at(t.own);
        bool changed = false;
        auto set = [&](size_t offset, const auto& src, const auto& dst) {
            if (!std::memcmp(&src, &dst, sizeof src)) return true;
            changed = true;
            return to.live(m, t.own) && m.put(target + offset, src);
        };
        if (!set(offsetof(Instance, colour), a.colour, b.colour) ||
            (!animated && !set(offsetof(Instance, visibility), a.visibility, b.visibility)) ||
            !set(offsetof(Instance, parameters), a.parameters, b.parameters) ||
            !set(offsetof(Instance, tint), a.tint, b.tint) ||
            !set(offsetof(Instance, shapes), a.shapes, b.shapes) ||
            !set(offsetof(Instance, shape_count), a.shape_count, b.shape_count)) return false;
        if (changed) {
            if (!to.live(m, t.own)) return false;
            call.dirty(scene(), reinterpret_cast<void*>(target), 2);
            if (!recheck() || !to.live(m, t.own)) return false;
        }
        return true;
    }
    bool object(Id id, Instance& a, Guid& guid, double radius, double& distance, Count& c) const {
        if (!from.read(m, id, a) || a.group) return false;
        distance = a.transform.distance(shot);
        if (distance > radius) return omit(c, KILN_RENDER_VIEW_DISTANCE), false;
        if (!model(a, guid)) return omit(c, KILN_RENDER_VIEW_INVALID), false;
        if (!rigid(a)) return omit(c, KILN_RENDER_VIEW_CLOTH), false;
        return true;
    }
    void erase(Objects& o, uint32_t i, Count& c) {
        drop(o.shown[i].twin.own);
        o.erase(i);
        ++c.removed;
    }
    // When the whole set goes away, skip heap maintenance and use the engine's span operation.
    void clear(Objects& o, Count& c) {
        o.queue.reset();
        o.cursor = 0;
        std::array<Id, 256> ids;
        while (!o.shown.empty()) {
            size_t count = 0;
            const auto n = std::min(ids.size(), o.shown.size());
            for (size_t i = 0; i < n; ++i) {
                const auto id = o.shown[o.shown.size() - 1 - i].twin.own;
                if (removable(id)) ids[count++] = id;
                if (!safe) return;
            }
            if (count) {
                const Span batch{ids.data(), count};
                call.remove(scene(), &batch);
                if (!recheck()) return;
            }
            o.shown.resize(o.shown.size() - n);
            c.removed += uint32_t(n);
        }
    }
    void objects(Objects& o, Limit limit, Count& c) {
        auto& q = o.queue;
        auto& live = o.shown;
        const auto max = std::min(opt.objects, capacity);
        const auto radius = squared(opt.object_range);
        const auto keep = squared(double(opt.object_range) + 20);
        if (opt.omit & KILN_RENDER_VIEW_NO_OBJECTS) {
            c.reasons = KILN_RENDER_VIEW_DISABLED;
            clear(o, c);
            return;
        }
        q.begin(shot, opt.object_range);
        // Reserve time for discovery even when a mod has requested many thousands of models.
        Limit refresh = limit;
        refresh.stop *= 0.8;
        // A change of model or generation retires the old handle before the new one can be admitted.
        Instance a;
        Guid guid;
        double d;
        for (uint32_t n = uint32_t(live.size()); n && !live.empty(); --n) {
            if (refresh.spent()) { c.waiting += n; c.reasons |= KILN_RENDER_VIEW_BUDGET; break; }
            if (o.cursor >= live.size()) o.cursor = 0;
            auto& e = live[o.cursor];
            if (!object(e.twin.source, a, guid, keep, d, c) ||
                guid != e.twin.guid || !follow(e.twin, a)) erase(o, o.cursor, c);
            else {
                if (e.distance != d) {
                    e.distance = d;
                    o.repair(o.rank[o.cursor], o.cursor);
                }
                ++o.cursor;
            }
            if (!safe) return;
        }
        while (live.size() > max && !limit.spent()) {
            erase(o, o.order[0], c);
            if (!safe) return;
            omit(c, KILN_RENDER_VIEW_FULL);
        }
        if (live.size() > max) {
            c.shown = uint32_t(live.size());
            c.waiting += c.shown - max;
            c.reasons |= KILN_RENDER_VIEW_BUDGET | KILN_RENDER_VIEW_FULL;
            return;
        }
        // Walk active bits only. Continue an interrupted walk, then consume its nearest candidates.
        while (!q.ready && q.cursor < from.size && !limit.spent()) {
            uint64_t word;
            if (!m.get(from.active + (q.cursor / 64) * 8, &word)) { fail(c, KILN_RENDER_VIEW_INVALID); q.reset(); break; }
            const uint32_t base = q.cursor & ~63u;
            word &= UINT64_MAX << (q.cursor - base);
            while (word) {
                const auto i = base + std::countr_zero(word);
                if (i >= from.size) break;
                ++c.scanned;
                // Most active models are outside the radius. Read just their position before the full row.
                int64_t point[3];
                if (!o.has(i) && m.get(from.at(i) + offsetof(Instance, transform), &point)) {
                    d = 0;
                    for (unsigned axis = 0; axis < 3; ++axis) d += squared(double(point[axis]) / 4294967296.0 - shot.position[axis]);
                    if (d > radius) omit(c, KILN_RENDER_VIEW_DISTANCE);
                    else {
                        const Id id = from.id_at(m, i);
                        if (id && object(id, a, guid, radius, d, c)) q.push({d, id});
                    }
                }
                q.cursor = i + 1;
                word &= word - 1;
                if (word && (c.scanned & 15) == 0 && limit.spent()) break;
            }
            if (!word) q.cursor = base + 64;
            else if (base + std::countr_zero(word) >= from.size) q.cursor = base + 64;
        }
        q.ready = q.cursor >= from.size;
        for (unsigned n = 0; q.ready && !q.candidates.empty() && n < 8 && !limit.spent();) {
            const Id id = q.pop();
            if (o.has(id) || !object(id, a, guid, radius, d, c)) continue;
            if (live.size() >= max) {
                if (live.empty() || live[o.order[0]].distance <= d) {
                    omit(c, KILN_RENDER_VIEW_FULL, uint32_t(q.candidates.size() + 1));
                    q.reset();
                    q.ready = true;
                    break;
                }
                erase(o, o.order[0], c);
            }
            if (!safe) return;
            if (!from.live(m, id)) continue;
            ++n;
            const Twin t{id, call.create(scene(), &guid, &a.transform), guid};
            if (!recheck()) return;
            Instance b;
            if (!t.own || !same(t, a, b) || !rigid(b) || !apply(t, a, b, false)) {
                drop(t.own);
                if (!safe) return;
                fail(c, KILN_RENDER_VIEW_INVALID);
                continue;
            }
            o.add(t, d);
        }
        c.shown = uint32_t(live.size());
        q.report(c);
    }
};
}  // namespace kui::wview::content
