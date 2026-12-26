// SPDX-License-Identifier: MIT
// On-disk VfxResource format as written by vfx/cook/build.cpp (docs/re/vfx.md 2, 3.5).
// A root always gets one live state, even at maxCount zero. Remove its program from
// the particle and state tables instead. The parameter stream and patch points stay put.
#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <string>
#include <vector>

namespace kc::rescopy {

inline bool finish_vfx(const uint8_t* base, size_t len, std::vector<uint8_t>& data, const std::vector<uint32_t>& omit,
                       size_t& changes, std::string& why) {
    constexpr size_t particle = 104, state = 12;
    auto fail = [&](const std::string& message) { why = message; return false; };
    if (len < 216 || data.size() < 216) return fail("VfxResource header changed");
    auto read = [](const uint8_t* at) {
        uint32_t x;
        std::memcpy(&x, at, 4);
        return x;
    };
    auto word = [&](size_t at) { return read(data.data() + at); };
    auto write = [&](size_t at, uint32_t x) { std::memcpy(data.data() + at, &x, 4); };
    auto array = [&](size_t field, size_t stride, size_t& start) {
        start = field + size_t(word(field));
        return !word(field + 4) || (start >= 216 && start <= data.size() && word(field + 4) <= (data.size() - start) / stride);
    };
    size_t particles, states, gpu;
    const uint32_t n = word(0x18);
    // kiln-game-value: kiln.types VfxResource.particles and gpuResourceData counts, verified by kiln.types in gamedata_bootpatch.cpp.
    if (!array(0x14, particle, particles) || !array(0x1c, state, states) || !array(0x2c, 1, gpu) ||
        n > 64 || n != word(0x20) || n != read(base + 0x18) || word(0x30) < read(base + 0x30))
        return fail("particles, stateInfos or gpuResourceData no longer fit the effect; use omitVfxLayers to remove a layer");
    if (n && particles < states + n * state && states < particles + n * particle)
        return fail("particles and stateInfos overlap");
    // Avoid changing the layout the game and the inherited parameter catalog read.
    // kiln-game-value: kiln.types VfxResource.parameters count, checked by field_at in gamedata_bootpatch.cpp.
    if (word(0x70) != read(base + 0x70)) return fail("parameters: cannot change a copied effect's layout");
    std::vector<uint8_t> skip(n);
    for (uint32_t index : omit) {
        if (index >= n) return fail("omitVfxLayers: particles[" + std::to_string(index) + "] is past the last layer");
        skip[index] = 1;
    }
    uint64_t memory = 0;
    uint32_t emitters = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const auto p = particles + i * particle;
        const uint32_t depth = word(p + 8) & 0xffff, bytes = word(p + 8) >> 16;
        const uint32_t parent = word(p + 12), child = word(p + 16);
        if (depth > 1 || (depth && !i) || (depth == 0 ? parent != UINT32_MAX :
                (child || parent >= n || word(particles + parent * particle + 16) != i)) ||
            (child && (child >= n || word(particles + child * particle + 12) != i)))
            return fail("particles[" + std::to_string(i) + "]: broken emitter link");
        if (child) {
            ++emitters;
            if (skip[i] || skip[child]) skip[i] = skip[child] = 1;
        }
        if (!skip[i]) {
            // The game's allocator multiplies in 32 bits. An overflow gives Init a short free list.
            const uint64_t count = depth ? word(p + 20) : 1;
            const auto aligned = [](uint64_t x) { return (x + 15) & ~uint64_t{15}; };
            memory += aligned(count * bytes) + 3 * aligned(count * 4);
            if (memory > UINT32_MAX || bytes < 20 || bytes != word(states + state * i + 8))
                return fail("particles[" + std::to_string(i) + "]: maxCount or state size does not fit the particle allocator");
        }
    }
    if (emitters != word(12)) return fail("emitterCount does not match the particle links");
    if (omit.empty()) return true;

    std::vector<uint32_t> index(n, UINT32_MAX);
    uint32_t kept = 0;
    for (uint32_t i = 0; i < n; ++i)
        if (!skip[i]) index[i] = kept++;
    // Stable compaction into the original tables. Only these three inline BlobArray/BlobString
    // headers move. Their payloads (including all nested member names) do not.
    auto move = [&](size_t from, size_t to, size_t stride) {
        if (from != to) std::memmove(data.data() + to, data.data() + from, stride);
    };
    auto relocate = [&](size_t from, size_t to, size_t stride) {
        if (!word(to + 4)) return true;
        const size_t start = from + size_t(word(to));
        if (start > data.size() || word(to + 4) > (data.size() - start) / stride ||
            start < to || start - to > INT32_MAX) return false;
        write(to, uint32_t(start - to));
        return true;
    };
    for (uint32_t i = 0; i < n; ++i) {
        const size_t p = particles + particle * i, s = states + state * i;
        const auto parent = word(p + 12), child = word(p + 16);
        if (skip[i]) {
            if (child) --emitters;
            continue;
        }
        const size_t q = particles + particle * index[i], t = states + state * index[i];
        move(p, q, particle);
        move(s, t, state);
        if (!relocate(p, q, 1) || !relocate(p + 88, q + 88, 1) || !relocate(s, t, 20))
            return fail("omitVfxLayers: a particle or state array no longer fits");
        // kiln-game-value: kiln.types VfxParticleSystem.parent, checked by field_at before compaction.
        if (parent != UINT32_MAX) write(q + 12, index[parent]);
        if (child) {
            if (!index[child]) return fail("omitVfxLayers: a child cannot occupy particle zero");
            // kiln-game-value: kiln.types VfxParticleSystem.child, checked by field_at before compaction.
            write(q + 16, index[child]);
        }
    }
    write(0x18, kept);
    write(0x20, kept);
    write(12, emitters);
    changes += n - kept;
    return true;
}

}  // namespace kc::rescopy
