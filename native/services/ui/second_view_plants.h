// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, plant cells, build zones and visibility)
// gate: binder localRender (plants in the owned scene only)
#pragma once
#include "second_view_content.h"

namespace kui::wview::content {
// kiln-game-value: kept: view-content.json @items/Chunk and @items/PosePages. Both stores use the same page descriptors.
struct Pages {
    Address pages;
    uint64_t count, shift, mask;
    bool operator==(const Pages&) const = default;
    bool load(Mem& m, Address base) {
        return range(base, 64) && m.get(base, &pages) && m.get(base + 8, &count) && count <= 256 &&
               m.get(base + 40, &shift) && shift <= 16 && m.get(base + 56, &mask) &&
               mask == (uint64_t(1) << shift) - 1 && count <= (capacity >> shift) && (!count || range(pages, count * 64));
    }
    bool page(Mem& m, uint32_t n, Address& rows, uint64_t& size) const {
        const Address p = pages + n * 64;
        // kiln-game-value: sigdb @items/Chunk, the larger of these stores
        return n < count && m.get(p + 8, &rows) && m.get(p + 16, &size) && size <= mask + 1 &&
               (!size || range(rows, size * 0x110));
    }
    Address entry(Mem& m, Id id, size_t stride) const {
        uint64_t size;
        Address rows;
        const uint32_t i = id & 65535, slot = i & uint32_t(mask);
        if (!id || !page(m, i >> shift, rows, size) || slot >= size) return 0;
        const Address at = rows + slot * stride;
        uint32_t header;
        return m.get(at, &header) && header == id >> 16 ? at : 0;
    }
};

// The game owns the plant data in each cell. Only apply missing visibility changes, using the game's checked setter
// so its dirty bits and dirty count change together. Keep a cursor, never a pointer into yesterday's cell.
// kiln-game-value: kept: view-content.json @items/Boxes, @items/Cells, @items/Chunk and @items/Bits.
struct Plants {
    struct Zones {
        uint64_t count = 0;
        alignas(16) uint8_t bytes[256 * 32];
        bool get(Mem& m, Address at) {
            Address p;
            return m.get(at, &p) && m.get(at + 8, &count) && count <= 256 &&
                   (!count || (range(p, count * 32) && m.read(bytes, p, count * 32)));
        }
        bool operator==(const Zones& b) const { return count == b.count && !std::memcmp(bytes, b.bytes, count * 32); }
        void keep(const Zones& b) { count = b.count; std::memcpy(bytes, b.bytes, count * 32); }
    };
    struct Chunk {
        Id id;
        uint32_t first, count;
        bool operator==(const Chunk&) const = default;
    };
    struct Grid {
        Address loader, chunks, cells, bits, marks;
        uint32_t x, y;
        Pages pages;
        uint64_t bit_count, mark_count;
        bool operator==(const Grid&) const = default;
        static uint64_t bytes(uint64_t n) { return ((n + 63) / 64) * 8; }
        // kiln-game-value: sigdb @items/Cells, the grid has one 72-byte row per cell.
        bool away(const Grid& b) const {
            return x == b.x && y == b.y && loader != b.loader && chunks != b.chunks &&
                   separate(cells, x * y * 0x48, b.cells, x * y * 0x48) &&
                   (!pages.count || !b.pages.count || separate(pages.pages, pages.count * 64, b.pages.pages, b.pages.count * 64)) &&
                   separate(bits, bytes(bit_count), b.bits, bytes(b.bit_count)) &&
                   separate(bits, bytes(bit_count), b.marks, bytes(b.mark_count)) &&
                   separate(marks, bytes(mark_count), b.bits, bytes(b.bit_count)) &&
                   separate(marks, bytes(mark_count), b.marks, bytes(b.mark_count));
        }
        bool load(Mem& m, Address scene) {
            Address back;
            // kiln-game-value: sigdb render/PlantZones, items/SetPlant, @items/Boxes, @items/Cells and @items/Bits
            return range(scene, 0xb00) && m.get(scene + 0xa90, &loader) && range(loader, 0x2050) && m.get(loader + 0x10, &back) && back == scene &&
                   m.get(loader + 0x28, &x) && m.get(loader + 0x2c, &y) && x && y && uint64_t(x) * y <= 16384 &&
                   m.get(loader + 0x20, &cells) && range(cells, x * y * 0x48) && m.get(scene + 0xa30, &chunks) &&
                   // kiln-game-value: sigdb @items/PlantStorage and @items/MarkStorage. Both lengths count bits.
                   range(chunks, 0x584) && pages.load(m, chunks + 0x18) && m.get(chunks + 0x550, &bits) &&
                   m.get(chunks + 0x558, &bit_count) && bit_count && bit_count <= UINT32_MAX &&
                   m.get(chunks + 0x568, &marks) && m.get(chunks + 0x570, &mark_count) &&
                   mark_count >= (bit_count + 127) / 128 && mark_count <= UINT32_MAX &&
                   separate(bits, bytes(bit_count), marks, bytes(mark_count));
        }
        bool read(Mem& m, uint32_t cell, Chunk& chunk) const {
            // kiln-game-value: sigdb @items/Cells, 256 m cell
            const auto p = cells + cell * 0x48;
            Address data;
            uint32_t kind;
            // kiln-game-value: sigdb @items/Cells and @items/Chunk, loaded data and its handle
            if (!m.get(p + 0x18, &data)) return false;
            if (!data) { chunk = {}; return true; }  // no loaded cell here
            // kiln-game-value: sigdb @items/Cells, Town Portals PlantChunk handle in a loaded cell on client 27410447
            if (!m.get(p + 0x40, &chunk.id)) return false;
            const auto e = pages.entry(m, chunk.id, 0x110);
            // kiln-game-value: sigdb @items/Chunk, @items/ChunkKind and @items/Bits, fields relative to the entry
            return e && m.get(e + 0xf0, &kind) && kind == 1 && m.get(e + 0xe4, &chunk.first) &&
                   m.get(e + 0xe8, &chunk.count) && chunk.count <= 200000 && chunk.first <= bit_count &&
                   chunk.count <= bit_count - chunk.first;
        }
    };
    Zones build, excluded;
    uint64_t next = 0;
    Address sent = 0;
    uint32_t cell = 0, bit = 0;
    Id source = 0, destination = 0;
    uint32_t matched = 0, last = 0;

    void reset() {
        cell = bit = matched = last = 0;
        sent = next = 0;
    }
    void update(Step& s, uint64_t now, Limit limit, Count& c) {
        if (s.opt.omit & KILN_RENDER_VIEW_NO_OBJECTS) {
            reset();
            c.reasons = KILN_RENDER_VIEW_DISABLED;
            return;
        }
        c.shown = last;
        if (now < next) return;
        if (limit.spent()) { c.reasons = KILN_RENDER_VIEW_BUDGET; c.waiting = 1; return; }
        Grid a, b;
        auto& m = s.m;
        auto grids = [&] {
            return a.load(m, s.from.scene) && b.load(m, s.to.scene) && a.away(b);
        };
        if (!grids()) {
            cell = bit = matched = last = c.shown = 0;
            next = now + 500;
            return fail(c, KILN_RENDER_VIEW_INVALID);
        }
        if (!cell && !bit) {
            Zones boxes, no_build;
            // kiln-game-value: sigdb @items/Boxes
            if (!boxes.get(m, a.loader + 0x30) || !no_build.get(m, a.loader + 0x2040)) {
                next = now + 500;
                return fail(c, KILN_RENDER_VIEW_INVALID);
            }
            if (sent != b.loader || !(boxes == build) || !(no_build == excluded)) {
                build.keep(boxes);
                excluded.keep(no_build);
                const Span x{build.bytes, build.count}, y{excluded.bytes, excluded.count};
                s.call.zones(s.scene(), &x, &y);
                sent = b.loader;
                if (!grids() || sent != b.loader) {
                    reset();
                    next = now + 500;
                    return fail(c, KILN_RENDER_VIEW_INVALID);
                }
            }
        }
        const auto cells = a.x * a.y;
        while (cell < cells) {
            if (limit.spent()) { c.reasons |= KILN_RENDER_VIEW_BUDGET; c.waiting = cells - cell; return; }
            Chunk x, y;
            ++c.scanned;
            const bool valid = a.read(m, cell, x) && b.read(m, cell, y);
            if (valid && (!x.id || !y.id || (!x.count && !y.count))) {
                ++cell;
                bit = 0;
                continue;
            }
            if (!valid || x.count != y.count) {
                ++cell;
                bit = 0;
                ++c.omitted;
                c.reasons |= KILN_RENDER_VIEW_INVALID;
                continue;
            }
            if (source != x.id || destination != y.id) bit = 0;
            source = x.id;
            destination = y.id;
            while (bit < x.count) {
                const auto i = x.first + bit, j = y.first + bit;
                const auto n = std::min({64 - i % 64, 64 - j % 64, x.count - bit});
                uint64_t desired, have;
                if (!m.get(a.bits + (i / 64) * 8, &desired) || !m.get(b.bits + (j / 64) * 8, &have)) {
                    fail(c, KILN_RENDER_VIEW_INVALID);
                    break;
                }
                desired >>= i % 64;
                uint64_t changes = (desired ^ (have >> (j % 64))) & (UINT64_MAX >> (64 - n));
                while (changes) {
                    const auto k = std::countr_zero(changes);
                    Chunk from, to;
                    if (!a.read(m, cell, from) || from != x || !b.read(m, cell, to) || to != y) {
                        fail(c, KILN_RENDER_VIEW_INVALID);
                        break;
                    }
                    uint64_t mark;
                    if (!m.get(b.marks + ((j + k) / 8192) * 8, &mark)) {
                        fail(c, KILN_RENDER_VIEW_INVALID);
                        break;
                    }
                    s.call.plant(s.scene(), y.id, bit + k, uint8_t((desired >> k) & 1));
                    // Reload owner, pages and both bit spans before using any saved word or pointer again.
                    const Grid old_a = a, old_b = b;
                    if (!grids() || a != old_a || b != old_b || !a.read(m, cell, from) || from != x ||
                        !b.read(m, cell, to) || to != y) {
                        reset();
                        c.shown = 0;
                        next = now + 500;
                        return fail(c, KILN_RENDER_VIEW_INVALID);
                    }
                    changes &= changes - 1;
                    if (changes && limit.spent()) { c.waiting = cells - cell; c.reasons |= KILN_RENDER_VIEW_BUDGET; return; }
                }
                if (changes) break;  // the cell changed under us
                bit += n;
                if (bit < x.count && limit.spent()) { c.waiting = cells - cell; c.reasons |= KILN_RENDER_VIEW_BUDGET; return; }
            }
            if (bit == x.count) ++matched;
            bit = 0;
            ++cell;
        }
        last = c.shown = matched;
        cell = matched = 0;
        next = now + 500;
    }
};
}  // namespace kui::wview::content
