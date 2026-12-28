// SPDX-License-Identifier: MIT
// Graft one of Kiln's compiled compute blocks into a single-function SPIR-V shader.
// No function calls, resources or decorations are added to the game's module.
#pragma once
#include "spirv_uses.h"
#include <algorithm>
#include <bitset>
#include <cstring>
#include <cstddef>
#include <cstdint>
#include <initializer_list>
#include <span>
#include <vector>

namespace kui::spirv::graft {

using namespace op_use;
using Words = std::vector<uint32_t>;
using Id = uint32_t;
enum : uint32_t {
    Undef = 1,
    Extension = 10,
    Import = 11,
    MemoryModel = 14,
    Entry = 15,
    Mode = 16,
    Capability = 17,
    TypeVoid = 19,
    TypeBool = 20,
    TypeInt = 21,
    TypeFloat = 22,
    TypeVector = 23,
    TypeImage = 25,
    TypeSampler = 26,
    TypeSampledImage = 27,
    TypeArray = 28,
    TypeRuntimeArray = 29,
    TypeStruct = 30,
    TypePointer = 32,
    TypeFunction = 33,
    ConstantTrue = 41,
    ConstantFalse = 42,
    Constant = 43,
    Composite = 44,
    ConstantNull = 46,
    Access = 65,
    Decorate = 71,
    MemberDecorate = 72,
    Construct = 80,
    ConvertFToU = 109,
    ConvertUToF = 112,
    Bitcast = 124,
    FNegate = 127,
    UGreaterEqual = 174,
    FAdd = 129,
    FMul = 133,
    FDiv = 136,
    Scale = 142,
    Dot = 148,
    LogicalOr = 166,
    Select = 169,
    IEqual = 170,
    INotEqual = 171,
    FGreater = 186,
    FLessEqual = 188,
    And = 199,
    CopyLogical = 400,
    Binding = 33,
    Set = 34,
    Offset = 35,
};

inline bool header(const uint32_t* w, size_t n) {
    return w && n >= 5 && n <= (1u << 20) && w[0] == 0x07230203 && w[1] >= 0x10500 && w[1] <= 0x10600 && w[3] > 0 &&
           w[3] <= 65536 && w[4] == 0;
}

struct Inst {
    const uint32_t* w = nullptr;
    uint32_t op = 0, wc = 0;
    Id block = 0;
    uint32_t operator[](uint32_t i) const { return i < wc ? w[i] : 0; }
    bool is(uint32_t code, uint32_t len = 0) const { return op == code && (!len || wc == len); }
    uint32_t result_slot() const {
        if (op == Import || (op >= TypeVoid && op <= TypeFunction) || op == OpLabel) return 1;
        if (op == Undef || (op >= ConstantTrue && op <= ConstantNull) || op == OpFunction || op == OpVariable || op == OpLoad ||
            op == Access || op == OpExtInst || op == OpPhi || op == CopyLogical || (op >= OpVectorShuffle && op <= 98) ||
            (op >= 100 && op <= 205) || (op >= 333 && op <= 366))
            return 2;
        return 0;
    }
    Id id() const {
        auto s = result_slot();
        return s ? (*this)[s] : 0;
    }
    Id type() const { return result_slot() == 2 ? (*this)[1] : 0; }
};

struct Module {
    std::vector<Inst> code, defs;
    size_t body = 0;
    Inst operator[](Id id) const { return id < defs.size() ? defs[id] : Inst{}; }
    bool parse(const uint32_t* w, size_t n) {
        if (!header(w, n)) return false;
        defs.resize(w[3]);
        Id label = 0;
        for (size_t i = 5; i < n;) {
            Inst x{w + i, w[i] & 65535, w[i] >> 16, label};
            if (!x.wc || x.wc > n - i) return false;
            if (x.op == OpFunction) {
                if (body || x.wc != 5) return false;
                body = code.size();
            }
            if (x.op == OpFunctionEnd && (i + 1 != n || x.wc != 1)) return false;
            if (x.op == OpLabel) x.block = label = x[1];
            if (x.result_slot()) {
                auto id = x.id();
                if (!id || id >= defs.size() || defs[id].w || (x.result_slot() == 2 && !x.type())) return false;
                defs[id] = x;
            }
            code.push_back(x);
            i += x.wc;
        }
        return body && label && code.back().op == OpFunctionEnd;
    }
    template <class F> Id one(uint32_t op, F match) const {
        Id found = 0;
        for (auto x : code) {
            if (x.op != op || !match(x)) continue;
            if (found) return 0;
            found = x.id();
        }
        return found;
    }
    Id type(uint32_t op, uint32_t a = 0, uint32_t b = 0) const {
        return one(op, [&](Inst x) { return x[2] == a && x[3] == b; });
    }
    Id literal(Id t, uint32_t bits) const {
        return one(Constant, [&](Inst x) { return x.is(Constant, 4) && x[1] == t && x[3] == bits; });
    }
    bool number(Id id, uint32_t bits) const {
        auto x = (*this)[id];
        return x.is(Constant, 4) && x[3] == bits && (*this)[x.type()].op == TypeInt;
    }
    uint32_t decoration(Id id, uint32_t kind) const {
        uint32_t result = UINT32_MAX;
        for (size_t i = 0; i < body; ++i) {
            auto x = code[i];
            if (!x.is(Decorate, 4) || x[1] != id || x[2] != kind) continue;
            if (result != UINT32_MAX) return UINT32_MAX;
            result = x[3];
        }
        return result;
    }
};

// Declarations can only use earlier definitions. The entry point, modes
// and decorations instead refer forward into the module.
inline bool globals_valid(const Module& m) {
    for (size_t i = 0; i < m.body; ++i) {
        auto x = m.code[i];
        auto prior = [&](Id id) { return m[id].w && m[id].w < x.w; };
        if (x.type() && !prior(x.type())) return false;
        switch (x.op) {
            case Capability:
            case Extension:
            case Import:
            case MemoryModel:
                break;
            case Entry:
                if (m[x[2]].op != OpFunction) return false;
                for (uint32_t j = 5; j < x.wc; ++j)
                    if (m[x[j]].op != OpVariable) return false;
                break;
            case Mode:
                if (m[x[1]].op != OpFunction) return false;
                break;
            case Decorate:
                if (!m[x[1]].w) return false;
                break;
            case MemberDecorate:
                if (m[x[1]].op != TypeStruct || x[2] >= m[x[1]].wc - 2) return false;
                break;
            case TypeVoid:
            case TypeBool:
            case TypeSampler:
                if (x.wc != 2) return false;
                break;
            case TypeFloat:
                if (x.wc != 3 || x[2] != 32) return false;
                break;
            case TypeInt:
                if (x.wc != 4 || x[2] != 32 || x[3] > 1) return false;
                break;
            case TypeVector:
            case TypeImage:
            case TypeSampledImage:
            case TypeRuntimeArray:
                if (!prior(x[2])) return false;
                break;
            case TypeArray:
                if (!prior(x[2]) || !prior(x[3])) return false;
                break;
            case TypePointer:
                if (!prior(x[3])) return false;
                break;
            case TypeStruct:
            case TypeFunction:
            case Composite:
                for (uint32_t j = x.op == Composite ? 3 : 2; j < x.wc; ++j)
                    if (!prior(x[j])) return false;
                break;
            case Undef:
            case ConstantTrue:
            case ConstantFalse:
            case ConstantNull:
                if (x.wc != 3) return false;
                break;
            case Constant:
                if (x.wc != 4) return false;
                break;
            case OpVariable:
                if (x.wc != 4 || m[x.type()].op != TypePointer || m[x.type()][2] != x[3]) return false;
                break;
            default:
                return false;
        }
    }
    return true;
}

// Check the single-function subset we splice. In particular a phi uses
// its value on the named edge, not at the start of the destination block.
inline bool valid_ssa(const Module& m) {
    if (!globals_valid(m)) return false;
    constexpr unsigned limit = 1024;
    struct Block {
        std::bitset<limit> incoming, dom;
        Words parents, children;
    };
    Words index(m.defs.size());
    std::vector<Block> blocks;
    for (auto x : m.code) {
        if (x.op == OpLabel) {
            if (x.wc != 2 || blocks.size() >= limit) return false;
            index[x.id()] = uint32_t(blocks.size());
            blocks.emplace_back();
        }
        if (x.type() && (m[x.type()].op < TypeVoid || m[x.type()].op > TypeFunction || m[x.type()].w >= x.w)) return false;
        if (x.op == OpExtInst && (x.wc < 6 || m[x[3]].op != Import)) return false;
        if (x.op == Import && (x.wc != 6 || std::memcmp(x.w + 2, "GLSL.std.450", 13))) return false;
        if (x.op == OpLoad && (x.wc != 4 || m[m[x[3]].type()].op != TypePointer || m[m[x[3]].type()][3] != x.type()))
            return false;
        if (x.op == OpFunction && (m[x[4]].op != TypeFunction || m[x[1]].op != TypeVoid)) return false;
    }
    if (blocks.empty() || m.code[m.body + 1].op != OpLabel) return false;
    bool terminated = true, phis = false;
    for (size_t i = m.body + 1; i + 1 < m.code.size(); ++i) {
        auto x = m.code[i];
        if (x.op == OpLabel) {
            if (!terminated) return false;
            terminated = false;
            phis = true;
            continue;
        }
        if (terminated || (x.op == OpPhi && !phis)) return false;
        phis = x.op == OpPhi;
        auto edge = [&](Id target) {
            if (m[target].op != OpLabel || !index[target]) return false;
            auto from = index[x.block], to = index[target];
            if (!blocks[to].incoming[from]) {
                blocks[to].incoming.set(from);
                blocks[to].parents.push_back(from);
                blocks[from].children.push_back(to);
            }
            return true;
        };
        switch (x.op) {
            case OpBranch:
                if (x.wc != 2 || !edge(x[1])) return false;
                terminated = true;
                break;
            case OpBranchConditional:
                if (x.wc != 4 || m[m[x[1]].type()].op != TypeBool || !edge(x[2]) || !edge(x[3])) return false;
                terminated = true;
                break;
            case OpSwitch:
                if (x.wc < 3 || x.wc % 2 == 0 || m[m[x[1]].type()].op != TypeInt) return false;
                for (uint32_t k = 2; k < x.wc; k += 2)
                    if (!edge(x[k])) return false;
                terminated = true;
                break;
            case OpReturn:
            case OpUnreachable:
                if (x.wc != 1) return false;
                terminated = true;
                break;
            case OpLoopMerge:
                if (x.wc != 4 || m[x[2]].op != OpLabel) return false;
                [[fallthrough]];
            case OpSelectionMerge:
                if (m[x[1]].op != OpLabel || (x.op == OpSelectionMerge && x.wc != 3)) return false;
                if (auto op = m.code[i + 1].op; op != OpBranchConditional && op != OpSwitch && op != OpBranch) return false;
                break;
            case OpStore:
            case OpImageWrite:
            case OpControlBarrier:
            case OpNop:
                break;
            default:
                if (!x.type() || x.wc < 4) return false;
        }
    }
    if (!terminated) return false;
    // Unreachable merge labels in the game's shader contain only OpUnreachable.
    Words order{0};
    std::bitset<limit> live(1);
    for (size_t i = 0; i < order.size(); ++i) {
        for (auto n : blocks[order[i]].children) {
            if (live[n]) continue;
            live.set(n);
            order.push_back(n);
        }
    }
    blocks[0].dom.set(0);
    for (size_t i = 1; i < order.size(); ++i) blocks[order[i]].dom = live;
    bool changed;
    do {
        changed = false;
        for (size_t i = 1; i < order.size(); ++i) {
            auto n = order[i];
            auto& b = blocks[n];
            auto d = live;
            for (auto parent : b.parents) d &= blocks[parent].dom;
            d.set(n);
            if (b.dom != d) {
                b.dom = d;
                changed = true;
            }
        }
    } while (changed);

    for (size_t i = m.body + 1; i + 1 < m.code.size(); ++i) {
        auto x = m.code[i];
        auto n = index[x.block];
        if (!live[n] && x.op != OpLabel && x.op != OpUnreachable) return false;
        auto available = [&](Id value, Id at) {
            auto def = m[value];
            if (!def.type() || def.op == OpFunction) return false;
            if (!def.block) return true;
            if (def.block == at) return x.op == OpPhi || def.w < x.w;
            return bool(blocks[index[at]].dom[index[def.block]]);
        };
        if (x.op == OpPhi) {
            if (x.wc < 5 || x.wc % 2 == 0) return false;
            auto missing = blocks[n].incoming;
            for (uint32_t k = 3; k < x.wc; k += 2) {
                Id from = x[k + 1];
                if (m[from].op != OpLabel || !missing[index[from]] || m[x[k]].type() != x.type() || !available(x[k], from))
                    return false;
                missing.reset(index[from]);
            }
            if (missing.any()) return false;
        } else {
            bool ok = true;
            auto use = [&](uint32_t k) {
                if (!available(x[k], x.block)) ok = false;
            };
            for_each_ssa_use_slot(x.op, x.wc, use);
            if (x.op == OpControlBarrier)
                for (uint32_t k = 1; k < x.wc; ++k) use(k);
            if (!ok) return false;
        }
    }
    return true;
}

inline void emit(Words& w, uint32_t op, std::initializer_list<uint32_t> args) {
    w.push_back((uint32_t(args.size() + 1) << 16) | op);
    w.insert(w.end(), args);
}

// Kiln's templates use bindings 0 and 1 as an argument and a return tuple.
// Map them to SSA values, and the remaining bindings to loaded textures.
// Preassign the new ids so loop phis may refer to back edges.
struct Graft {
    const Module& game;
    Id next, glsl, merge = 0;
    Words globals, body;
    explicit Graft(const Module& m) : game(m), next(Id(m.defs.size())), glsl(m.one(Import, [](Inst) { return true; })) {}
    Id fresh() { return next++; }
    Id constant(Id type, uint32_t bits) {
        if (auto id = game.literal(type, bits)) return id;
        Id id = fresh();
        emit(globals, Constant, {type, id, bits});
        return id;
    }

    // Only called on the three immutable, spirv-val checked templates shipped
    // in the binary. Their operand slots index the template's own id table.
    bool block(std::span<const uint32_t> words, std::span<const Id> args, std::span<const Id> textures, std::span<Id> results,
               Id parent, Id marked) {
        Module m;
        if (!m.parse(words.data(), words.size()) || !glsl) return false;
        Words ids(m.defs.size());
        for (auto x : m.code) {
            if (x.op == Import) ids[x.id()] = glsl;
            if (x.op >= TypeBool && x.op <= TypeVector) {
                Id t = game.type(x.op, x.op == TypeVector ? ids[x[2]] : x[2], x[3]);
                if (!t) return false;
                ids[x.id()] = t;
            }
            if (x.op == Constant) ids[x.id()] = constant(ids[x[1]], x[3]);
            if (x.op == Composite) {
                Id id = ids[x.id()] = fresh();
                globals.insert(globals.end(), {x[0], ids[x[1]], id});
                for (uint32_t k = 3; k < x.wc; ++k) globals.push_back(ids[x[k]]);
            }
            if (x.block && x.id()) ids[x.id()] = fresh();
        }
        Id end = merge = fresh(), last = 0;
        emit(body, OpSelectionMerge, {end, 2}); // DontFlatten
        emit(body, OpBranchConditional, {marked, ids[m.code[m.body + 1].id()], end});
        Words returned(results.size()), types(results.size());
        for (size_t i = m.body + 1; i < m.code.size(); ++i) {
            auto x = m.code[i];
            if (x.op == OpLabel) last = ids[x.id()];
            if (x.op == Access || x.op == OpFunctionEnd || x.op == OpReturn) continue;
            if (x.op == OpLoad || x.op == OpStore) {
                auto ptr = m[x[x.op == OpLoad ? 3 : 1]];
                if (ptr.op == OpVariable) {
                    uint32_t slot = m.decoration(ptr.id(), Binding) - 2;
                    if (slot >= textures.size()) return false;
                    ids[x.id()] = textures[slot];
                    continue;
                }
                if (ptr.op != Access || m[ptr[4]].op != Constant) return false;
                auto slot = m[ptr[4]][3];
                if (x.op == OpStore) {
                    if (slot >= returned.size() || returned[slot] || m.decoration(ptr[3], Binding) != 1) return false;
                    returned[slot] = ids[x[2]];
                    types[slot] = ids[m[x[2]].type()];
                } else {
                    if (slot >= args.size() || !args[slot] || m.decoration(ptr[3], Binding) != 0) return false;
                    if (ptr.wc == 5)
                        ids[x.id()] = args[slot];
                    else if (ptr.wc == 6 && m[ptr[5]].op == Constant)
                        emit(body, OpCompositeExtract, {ids[x[1]], ids[x.id()], args[slot], m[ptr[5]][3]});
                    else
                        return false;
                }
                continue;
            }
            size_t start = body.size();
            body.insert(body.end(), x.w, x.w + x.wc);
            auto remap = [&](uint32_t k) { body[start + k] = ids[x[k]]; };
            if (x.type()) remap(1);
            if (x.id()) remap(x.result_slot());
            for_each_ssa_use_slot(x.op, x.wc, remap);
            switch (x.op) {
                case OpExtInst:
                    remap(3);
                    break;
                case OpBranch:
                case OpSelectionMerge:
                    remap(1);
                    break;
                case OpBranchConditional:
                    remap(2);
                    remap(3);
                    break;
                case OpLoopMerge:
                    remap(1);
                    remap(2);
                    break;
                case OpSwitch:
                    for (uint32_t k = 2; k < x.wc; k += 2) remap(k);
                    break;
                case OpPhi:
                    for (uint32_t k = 4; k < x.wc; k += 2) remap(k);
                    break;
            }
        }
        emit(body, OpBranch, {end});
        emit(body, OpLabel, {end});
        for (size_t i = 0; i < results.size(); ++i) {
            if (!returned[i] || !types[i]) return false;
            Id id = fresh();
            emit(body, OpPhi, {types[i], id, results[i], parent, returned[i], last});
            results[i] = id;
        }
        return true;
    }
};

} // namespace kui::spirv::graft
