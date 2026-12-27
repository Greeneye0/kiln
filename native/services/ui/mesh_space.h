// SPDX-License-Identifier: MIT
// gate: binder localRender (typed offsets for game upload rings and graph handle capacity)
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, upload ring)
// The UI staging allocator and render.uploadRange use the same ring code on separate heaps.
// Inspect only the current chunk. Never force the game to allocate a fresh chunk for us.
#pragma once
#include "mesh_recorder.h"

namespace kui::mesh {
struct UploadFields {
    uint32_t limit{}, used{}, free{}, count{}, current{}, stride{}, rings{}, capacity{}, live{}, head{},
             align{}, usage{}, chunk{};
    template<class Field> bool load(Field field) {
        return field("mesh/graph.limit", limit) && field("mesh/graph.used", used) && field("mesh/graph.free", free) &&
               field("mesh/heap.count", count) && field("mesh/heap.current", current) && field("mesh/ring.stride", stride) &&
               field("mesh/heap.rings", rings) && field("mesh/ring.capacity", capacity) && field("mesh/ring.live", live) &&
               field("mesh/ring.head", head) && field("mesh/heap.align", align) && field("mesh/heap.usage", usage) &&
               field("render/heap.limit", chunk) && used + 8 == limit && free < used && rings + 8 == count &&
               head + 8 == live && live + 8 == capacity && capacity + 8 <= stride && stride % 8 == 0 &&
               align > usage + 6 * 8 && current < usage;
    }
    template<class Read> Space inspect(Word graph, Word heap, unsigned bit, Read read) const {
        Space s{};
        uint64_t n{}, i{}, base{}, common{}, specific{};
        auto at = [&](Word p, Word offset, uint64_t& v) {
            return p && !(p % 8) && offset <= UINTPTR_MAX - sizeof(v) && p <= UINTPTR_MAX - offset - sizeof(v) &&
                   read(p + offset, &v);
        };
        if (!stride || (bit != 0 && bit != 6) || !at(graph,limit,s.limit) || !at(graph,used,s.used) ||
            !at(graph,free,s.free_buffers) || !at(heap,count,n) || !at(heap,current,i) || i >= n ||
            !at(heap,rings,base) || !base || i > (UINTPTR_MAX - base) / stride ||
            !at(heap,chunk,s.ring.chunk) || !at(heap,align,common) || !at(heap,usage+bit*8,specific)) return {};
        const auto ring = base + i * stride;
        if (!at(ring,capacity,s.ring.capacity) || !at(ring,head,s.ring.head) || !at(ring,live,s.ring.live) ||
            s.ring.capacity > UINT64_MAX / 2) return {};
        s.ring.alignment = std::max<uint64_t>({16,common,specific});
        return s;
    }
};
} // namespace kui::mesh
