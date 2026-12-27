// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.5.0)
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14)
// Finding the two voxel neighbour rays.
// Plain values only. See docs/re/shaders.md for the unprojection and the
// reason for checking depth zero before substituting a fetched depth.
#pragma once
#include <cstddef>
#include <cstdint>
#include <vector>

namespace kui::brick {

// Separate version space inside the existing compute patch's off list.
constexpr uint32_t kPatchVersion = 1001;
constexpr bool in_range(size_t words) { return words >= 30000/4 && words <= 400000/4; }
enum class Verdict { unrelated, partial, already, patched };
struct Pair {
    size_t operand[2]{};    // Z operands of the two float3s
    uint32_t depth{}, zero{}, scalar{}, boolean{};
    size_t functions{};
};

enum : uint16_t {
    EntryPoint = 15, TypeBool = 20, TypeFloat = 22, TypeVector = 23,
    Constant = 43, ConstantNull = 46, Function = 54, FunctionEnd = 56,
    Construct = 80, Extract = 81, ImageFetch = 95, Label = 248
};

// A fetch's X is the actual pixel depth. Its first use as float3.z
// establishes the pixel. Both later neighbours must have X and Y from
// one float2 each, in the same block as that fetch (dominance). Track
// even a neighbour that another loader has already changed to depth.
inline bool find(const uint32_t* w, size_t n, Pair& pair) {
    if (!w || !in_range(n) || w[0] != 0x07230203 || w[1] > 0x10600 || w[4] ||
        w[3] < 16 || w[3] > 200000) return false;
    const auto valid = [bound = w[3]](uint32_t id) { return id && id < bound; };
    enum Kind : uint8_t { unknown, zero, two, fetch, first, x, y };
    struct Value { uint32_t from{}; Kind kind{}; };
    std::vector<Value> ids(w[3]);
    uint32_t entry{}, function{}, block{}, f{}, v2{}, v3{}, v4{}, depth{}, previous{};
    bool reached{};
    unsigned found{};
    pair = {};
    for (size_t i = 5; i < n;) {
        const uint32_t count = w[i] >> 16, op = w[i] & 0xffff;
        if (!count || count > n-i) return false;
        const auto* a = w+i;
        if (op == EntryPoint) {
            if (entry || count < 5 || a[1] != 5 || !valid(a[2]) || a[3] != 0x6d5f7363 || a[4] != 0x006e6961) return false;
            entry = a[2];
        } else if (op == Function) {
            if (function || count != 5 || !valid(a[2])) return false;
            if (!pair.functions) pair.functions = i;
            function = a[2];
            reached |= function == entry;
        } else if (op == FunctionEnd) {
            if (!function || count != 1) return false;
            function = block = depth = 0;
        } else if (op == Label) {
            if (!function || count != 2 || !valid(a[1])) return false;
            block = a[1];
            depth = 0;
        } else if (!function) {
            if (op == TypeBool && count == 2 && valid(a[1])) pair.boolean = a[1];
            if (op == TypeFloat && count == 3 && a[2] == 32 && valid(a[1])) pair.scalar = f = a[1];
            if (op == TypeVector && count == 4 && f && a[2] == f && valid(a[1])) {
                if (a[3] == 2) v2 = a[1];
                if (a[3] == 3) v3 = a[1];
                if (a[3] == 4) v4 = a[1];
            }
            if (((op == Constant && count == 4 && !a[3]) || (op == ConstantNull && count == 3)) &&
                f && a[1] == f && valid(a[2])) ids[a[2]].kind = zero;
        } else if (block && count >= 3 && valid(a[2])) {
            // Vector construction, shuffle, load and the arithmetic producers
            // of the neighbouring screen positions.
            auto& result = ids[a[2]];
            if (v2 && a[1] == v2 && (op == 61 || op == 79 || op == Construct || op == 129 || op == 131))
                result = {block, two};
            if (op == ImageFetch && count >= 5 && v4 && a[1] == v4)
                result = {block, fetch};
            if (op == Extract && count == 5 && f && a[1] == f && valid(a[3])) {
                const auto source = ids[a[3]];
                if (source.from == block && source.kind == fetch && !a[4]) result = {block, first};
                if (source.from == block && source.kind == two && a[4] < 2) result = {a[3], a[4] ? y : x};
            }
            if (op == Construct && count == 6 && v3 && a[1] == v3 &&
                valid(a[3]) && valid(a[4]) && valid(a[5])) {
                const auto u = ids[a[3]], v = ids[a[4]], z = ids[a[5]];
                if (depth && u.kind == x && v.kind == y && u.from == v.from &&
                    (z.kind == zero || a[5] == depth)) {
                    if (found == 2 || (found && (pair.depth != depth || previous == u.from))) return false;
                    previous = u.from;
                    pair.depth = depth;
                    pair.operand[found++] = i+5;
                    if (z.kind == zero) pair.zero = a[5];
                } else if (z.kind == first && z.from == block) {
                    depth = a[5];
                }
            }
        }
        i += count;
    }
    return reached && !function && found == 2;
}

inline Verdict patch(const uint32_t* w, size_t n, std::vector<uint32_t>& out) {
    Pair p;
    if (!find(w, n, p)) return Verdict::unrelated;
    const bool first = w[p.operand[0]] == p.depth, second = w[p.operand[1]] == p.depth;
    if (first != second) return Verdict::partial;
    if (first) return Verdict::already;
    out.assign(w, w+n);
    for (auto i : p.operand) out[i] = p.depth;
    return Verdict::patched;
}

} // namespace kui::brick
