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
    uint32_t xy[2]{};
    uint32_t depth{}, scalar{}, boolean{}, w_xyz{}, w_offset{};
};

enum : uint16_t {
    EntryPoint = 15, TypeBool = 20, TypeFloat = 22, TypeVector = 23,
    Constant = 43, ConstantNull = 46, Function = 54, FunctionEnd = 56,
    Shuffle = 79, Construct = 80, Extract = 81, ImageFetch = 95, Add = 129,
    Divide = 136, Scale = 142, Dot = 148, And = 167, Select = 169,
    Less = 184, Greater = 186, Label = 248
};
constexpr uint32_t instruction(uint32_t words, uint32_t op) { return (words << 16) | op; }

// Starting immediately after the float3, expect four dot products plus
// translations. W comes first, then XYZ, then XYZ times the reciprocal W.
// The shaders share the W coefficients with the original pixel calculation.
inline bool unprojects(const uint32_t* a, size_t remaining, uint32_t coord, uint32_t v3, const Pair& p) {
    if (remaining < 56 || !p.w_xyz || !p.w_offset) return false;
    for (unsigned offset : {0u,15u,25u,35u}) {
        const auto* d = a+offset;
        if (d[0] != instruction(5,Dot) || d[1] != p.scalar || d[4] != coord ||
            d[5] != instruction(5,Add) || d[6] != p.scalar || d[8] != d[2]) return false;
    }
    return a[3] == p.w_xyz && a[9] == p.w_offset &&
           a[10] == instruction(5,Divide) && a[11] == p.scalar && a[14] == a[7] &&
           a[45] == instruction(6,Construct) && a[46] == v3 && a[48] == a[22] && a[49] == a[32] && a[50] == a[42] &&
           a[51] == instruction(5,Scale) && a[52] == v3 && a[54] == a[47] && a[55] == a[12];
}

// A fetch's X is the actual pixel depth. Its first use as float3.z
// establishes the pixel. Both later neighbours must have X and Y from
// one float2 each, in the same block as that fetch (dominance). Track
// even a neighbour that another loader has already changed to depth.
inline bool find(const uint32_t* w, size_t n, Pair& pair) {
    if (!w || !in_range(n) || w[0] != 0x07230203 || w[1] > 0x10600 || w[4] ||
        w[3] < 16 || w[3] > 200000) return false;
    const auto valid = [bound = w[3]](uint32_t id) { return id && id < bound; };
    enum Kind : uint8_t { unknown, zero, two, fetch, first, x, y, row_xyz, row_offset, pixel_dot };
    struct Value { uint32_t from{}; Kind kind{}; };
    std::vector<Value> ids(w[3]);
    uint32_t entry{}, function{}, block{}, f{}, v2{}, v3{}, v4{}, depth{}, previous{};
    uint32_t pixel{};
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
            function = a[2];
            reached |= function == entry;
        } else if (op == FunctionEnd) {
            if (!function || count != 1) return false;
            function = block = depth = 0;
        } else if (op == Label) {
            if (!function || count != 2 || !valid(a[1])) return false;
            block = a[1];
            pixel = depth = 0;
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
            if (v2 && a[1] == v2 && (op == 61 || op == Shuffle || op == Construct || op == Add || op == 131))
                result = {block, two};
            if (op == Shuffle && count == 8 && a[1] == v3 && valid(a[3]) &&
                a[3] == a[4] && !a[5] && a[6] == 1 && a[7] == 2) result = {a[3], row_xyz};
            if (pixel && op == Dot && count == 5 && a[1] == f && a[4] == pixel &&
                valid(a[3]) && ids[a[3]].kind == row_xyz) result = {a[3], pixel_dot};
            if (pixel && op == Add && count == 5 && a[1] == f && valid(a[3]) && valid(a[4]) &&
                ids[a[3]].kind == pixel_dot && ids[a[4]].kind == row_offset &&
                ids[ids[a[3]].from].from == ids[a[4]].from && !pair.w_xyz) {
                pair.w_xyz = ids[a[3]].from;
                pair.w_offset = a[4];
            }
            if (op == ImageFetch && count >= 5 && v4 && a[1] == v4)
                result = {block, fetch};
            if (op == Extract && count == 5 && f && a[1] == f && valid(a[3])) {
                const auto source = ids[a[3]];
                if (source.from == block && source.kind == fetch && !a[4]) result = {block, first};
                if (source.from == block && source.kind == two && a[4] < 2) result = {a[3], a[4] ? y : x};
                if (a[4] == 3) result = {a[3], row_offset};
            }
            if (op == Construct && count == 6 && v3 && a[1] == v3 &&
                valid(a[3]) && valid(a[4]) && valid(a[5])) {
                const auto u = ids[a[3]], v = ids[a[4]], z = ids[a[5]];
                if (depth && u.kind == x && v.kind == y && u.from == v.from &&
                    (z.kind == zero || a[5] == depth)) {
                    if (found == 2 || (found && (pair.depth != depth || previous == u.from)) ||
                        !unprojects(a+6,n-i-6,a[2],v3,pair)) return false;
                    previous = u.from;
                    pair.depth = depth;
                    pair.xy[found] = u.from;
                    pair.operand[found++] = i+5;
                } else if (z.kind == first && z.from == block) {
                    depth = a[5];
                    pixel = a[2];
                    if (!found) pair.w_xyz = pair.w_offset = 0;
                }
            }
        }
        i += count;
    }
    return reached && !function && found == 2 && pair.boolean;
}

inline Verdict patch(const uint32_t* w, size_t n, std::vector<uint32_t>& out) {
    Pair p;
    if (!find(w, n, p)) return Verdict::unrelated;
    const bool first = w[p.operand[0]] == p.depth, second = w[p.operand[1]] == p.depth;
    if (first != second) return Verdict::partial;
    if (first) return Verdict::already;
    // A positive W gives the same mathematical direction at every depth,
    // but changing the divide can round differently. Keep the original
    // float zero on every ordinary ray, also at infinity and for sky.
    // Evaluate W(0) with the same row used by the pixel. Do not change
    // the shader's own unprojection, division, normalization or their uses.
    std::vector<uint32_t> code;
    code.reserve(n+72);
    size_t from = 0;
    auto next = w[3];
    for (unsigned k=0; k<2; ++k) {
        const auto i = p.operand[k];
        const auto v3 = w[i-4], zero = w[i];
        const auto vec = next++, dot = next++, denom = next++, behind = next++, positive = next++, fix = next++, depth = next++;
        code.insert(code.end(), w+from, w+i-5);
        code.insert(code.end(), {
            instruction(5,Construct),v3,vec,p.xy[k],zero,
            instruction(5,Dot),p.scalar,dot,p.w_xyz,vec,
            instruction(5,Add),p.scalar,denom,dot,p.w_offset,
            instruction(5,Less),p.boolean,behind,denom,zero,
            instruction(5,Greater),p.boolean,positive,p.depth,zero,
            instruction(5,And),p.boolean,fix,behind,positive,
            instruction(6,Select),p.scalar,depth,fix,p.depth,zero
        });
        code.insert(code.end(), w+i-5,w+i);
        code.push_back(depth);
        from = i+1;
    }
    code.insert(code.end(), w+from,w+n);
    code[3] = next;
    out.swap(code);
    return Verdict::patched;
}

} // namespace kui::brick
