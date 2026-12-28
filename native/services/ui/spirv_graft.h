// SPDX-License-Identifier: MIT
// Graft one of Kiln's compiled compute blocks into a single-function SPIR-V shader.
// No function calls, resources or decorations are added to the game's module.
#pragma once
#include "spirv_uses.h"
#include <algorithm>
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
    Undef = 1, Import = 11, Entry = 15, Mode = 16, TypeVoid = 19, TypeBool = 20, TypeInt = 21, TypeFloat = 22,
    TypeVector = 23, TypeImage = 25, TypeStruct = 30, TypePointer = 32, TypeFunction = 33,
    ConstantTrue = 41, ConstantFalse = 42, Constant = 43, Composite = 44, ConstantNull = 46,
    Access = 65, Decorate = 71, MemberDecorate = 72, Construct = 80, ConvertFToU = 109, ConvertUToF = 112,
    FAdd = 129, FMul = 133, FDiv = 136, Scale = 142, Dot = 148, LogicalOr = 166, Select = 169, IEqual = 170,
    INotEqual = 171, FGreater = 186, FLessEqual = 188, And = 199, CopyLogical = 400,
    Binding = 33, Set = 34, Offset = 35,
};

inline bool header(const uint32_t* w, size_t n) {
    return w && n >= 5 && n <= (1u << 20) && w[0] == 0x07230203 && w[1] >= 0x10500 && w[1] <= 0x10600 &&
           w[3] > 0 && w[3] <= 65536 && w[4] == 0;
}

struct Inst {
    const uint32_t* w = nullptr;
    uint32_t op = 0, wc = 0;
    Id block = 0;
    uint32_t operator[](uint32_t i) const { return i < wc ? w[i] : 0; }
    bool is(uint32_t code, uint32_t len = 0) const { return op == code && (!len || wc == len); }
    uint32_t result_slot() const {
        if (op == Import || (op >= TypeVoid && op <= TypeFunction) || op == OpLabel) return 1;
        if (op == Undef || (op >= ConstantTrue && op <= ConstantNull) || op == OpFunction || op == OpVariable ||
            op == OpLoad || op == Access || op == OpExtInst || op == OpPhi || op == CopyLogical ||
            (op >= OpVectorShuffle && op <= 98) || (op >= 100 && op <= 205) || (op >= 333 && op <= 366)) return 2;
        return 0;
    }
    Id id() const { auto s = result_slot(); return s ? (*this)[s] : 0; }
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
            Inst x{w+i, w[i] & 65535, w[i] >> 16, label};
            if (!x.wc || x.wc > n-i) return false;
            if (x.op == OpFunction) {
                if (body || x.wc != 5) return false;
                body = code.size();
            }
            if (x.op == OpFunctionEnd && (i+1 != n || x.wc != 1)) return false;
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
    template<class F> Id one(uint32_t op, F match) const {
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
        return one(Constant, [&](Inst x) { return x.is(Constant,4) && x[1] == t && x[3] == bits; });
    }
    bool number(Id id, uint32_t bits) const {
        auto x = (*this)[id];
        return x.is(Constant,4) && x[3] == bits && (*this)[x.type()].op == TypeInt;
    }
    uint32_t decoration(Id id, uint32_t kind) const {
        uint32_t result = UINT32_MAX;
        for (size_t i=0; i<body; ++i) {
            auto x = code[i];
            if (!x.is(Decorate,4) || x[1] != id || x[2] != kind) continue;
            if (result != UINT32_MAX) return UINT32_MAX;
            result = x[3];
        }
        return result;
    }
};

inline void emit(Words& w, uint32_t op, std::initializer_list<uint32_t> args) {
    w.push_back((uint32_t(args.size()+1)<<16) | op);
    w.insert(w.end(), args);
}

// Kiln's templates use bindings 0 and 1 as an argument and a return tuple.
// Map them to SSA values, and the remaining bindings to loaded textures.
// Preassign the new ids so loop phis may refer to back edges.
struct Graft {
    const Module& game;
    Id next, glsl, merge = 0;
    Words globals, body;
    explicit Graft(const Module& m) : game(m), next(Id(m.defs.size())), glsl(m.one(Import, [](Inst){return true;})) {}
    Id fresh() { return next++; }
    Id constant(Id type, uint32_t bits) {
        if (auto id = game.literal(type, bits)) return id;
        Id id = fresh();
        emit(globals, Constant, {type, id, bits});
        return id;
    }

    bool block(std::span<const uint32_t> words, std::span<const Id> args, std::span<const Id> textures,
               std::span<Id> results, Id parent, Id marked) {
        Module m;
        if (!m.parse(words.data(),words.size()) || !glsl) return false;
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
                for (uint32_t k=3; k<x.wc; ++k) globals.push_back(ids[x[k]]);
            }
            if (x.block && x.id()) ids[x.id()] = fresh();
        }
        Id end = merge = fresh(), last = 0;
        emit(body, OpSelectionMerge, {end, 2}); // DontFlatten
        emit(body, OpBranchConditional, {marked, ids[m.code[m.body+1].id()], end});
        Words returned(results.size()), types(results.size());
        for (size_t i=m.body+1; i<m.code.size(); ++i) {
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
                    if (ptr.wc == 5) ids[x.id()] = args[slot];
                    else if (ptr.wc == 6 && m[ptr[5]].op == Constant)
                        emit(body, OpCompositeExtract, {ids[x[1]], ids[x.id()], args[slot], m[ptr[5]][3]});
                    else return false;
                }
                continue;
            }
            size_t start = body.size();
            body.insert(body.end(), x.w, x.w+x.wc);
            auto remap = [&](uint32_t k) { body[start+k] = ids[x[k]]; };
            if (x.type()) remap(1);
            if (x.id()) remap(x.result_slot());
            for_each_ssa_use_slot(x.op, x.wc, remap);
            switch (x.op) {
                case OpExtInst: remap(3); break;
                case OpBranch: case OpSelectionMerge: remap(1); break;
                case OpBranchConditional: remap(2); remap(3); break;
                case OpLoopMerge: remap(1); remap(2); break;
                case OpSwitch: for (uint32_t k=2; k<x.wc; k+=2) remap(k); break;
                case OpPhi: for (uint32_t k=4; k<x.wc; k+=2) remap(k); break;
            }
        }
        emit(body, OpBranch, {end});
        emit(body, OpLabel, {end});
        for (size_t i=0; i<results.size(); ++i) {
            if (!returned[i] || !types[i]) return false;
            Id id = fresh();
            emit(body, OpPhi, {types[i], id, results[i], parent, returned[i], last});
            results[i] = id;
        }
        return true;
    }
};

}  // namespace kui::spirv::graft
