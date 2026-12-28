// SPDX-License-Identifier: MIT
// kiln.ui: the whole-character overlay's SPIR-V linker (overlay_patch.h).
//
// What it asks of the game's shader, all by shape:
//   1. one fs_main fragment entry and one function; the ShaderNonUniform and SampledImageArrayNonUniformIndexing capabilities;
//   2. set 4 binding 0 an array of at least 32768 2D float images; exactly one sampler in set 2;
//   3. one 128-byte instance struct (stride 128, members at 40, 44, 96 = uint[3] and 124), loaded once; the three tint
//      words are read for their RGB bytes only;
//   4. the last four inputs by Location are vec4, vec2, vec3, float (bind position and normal.x, normal.yz), loaded once;
//   5. outputs 0..5 each stored once, six OpStore in a row then the only OpReturn; no OpKill.
// What it adds, before those stores: the reference's decode, `if (tagged && has overlay)` around the block, and three
// OpPhi for the values stored to targets 0..3. Only new ids, and types and constants are reused by shape.
#include "overlay_patch.h"

#include "mesh_glow_patch.h"
#include "spirv_uses.h"

#include <algorithm>
#include <cstdio>
#include <initializer_list>
#include <iterator>
#include <map>
#include <optional>
#include <unordered_map>
#include <unordered_set>
#include <utility>

namespace kui::overlay_patch {
namespace {

using kui::mesh_glow::kInstanceStride;
using kui::mesh_glow::kMember3GlowMask;
using kui::mesh_glow::kMember4GlowMask;
using kui::spirv::for_each_ssa_use_slot;

constexpr uint32_t kMagic = 0x07230203u, kMaxVersion = 0x00010600u, kMaxId = 0x3FFFFFu;
constexpr uint32_t kMinVersion = 0x00010400u;  // the block selects vectors on a scalar condition
constexpr size_t kMaxWords = size_t{1} << 22;
constexpr uint32_t kNone = UINT32_MAX;
// RenderInstanceData's byte offsets, as mesh_glow_patch.h reads members 3 and 4.
// kiln-game-value: kept: structural SPIR-V shape of keen::RenderInstanceData (highlight word at 40, flags word at 44,
//   uint[3] albedoTintDefaultColors at 96, 128 bytes) in the model G-buffer shaders; any layout change is refused.
constexpr uint32_t kOffMember3 = 40, kOffMember4 = 44, kOffTint = kTintOffset, kOffLast = 124, kTintWords = 3;
// kiln-game-value: kept: the game's bindless table size; slots Kiln writes into an instance go up to it.
constexpr uint32_t kMinBindless = 32768;

enum : uint32_t {
    OpExtInstImport = 11,
    OpExtInst = 12,
    OpMemoryModel = 14,
    OpEntryPoint = 15,
    OpExecutionMode = 16,
    OpCapability = 17,
    OpTypeVoid = 19,
    OpTypeBool = 20,
    OpTypeInt = 21,
    OpTypeFloat = 22,
    OpTypeVector = 23,
    OpTypeImage = 25,
    OpTypeSampler = 26,
    OpTypeSampledImage = 27,
    OpTypeArray = 28,
    OpTypeRuntimeArray = 29,
    OpTypeStruct = 30,
    OpTypePointer = 32,
    OpTypeFunction = 33,
    OpTypeForwardPointer = 39,
    OpConstantTrue = 41,
    OpConstantFalse = 42,
    OpConstant = 43,
    OpConstantComposite = 44,
    OpFunction = 54,
    OpFunctionParameter = 55,
    OpFunctionEnd = 56,
    OpVariable = 59,
    OpLoad = 61,
    OpStore = 62,
    OpAccessChain = 65,
    OpInBoundsAccessChain = 66,
    OpArrayLength = 68,
    OpDecorate = 71,
    OpMemberDecorate = 72,
    OpDecorationGroup = 73,
    OpGroupDecorate = 74,
    OpGroupMemberDecorate = 75,
    OpVectorShuffle = 79,
    OpCompositeConstruct = 80,
    OpCompositeExtract = 81,
    OpCopyObject = 83,
    OpSampledImage = 86,
    OpImageSampleExplicitLod = 88,
    OpImageFetch = 95,
    OpConvertFToU = 109,
    OpConvertFToS = 110,
    OpConvertUToF = 112,
    OpBitcast = 124,
    OpIAdd = 128,
    OpFAdd = 129,
    OpISub = 130,
    OpFSub = 131,
    OpFMul = 133,
    OpFDiv = 136,
    OpVectorTimesScalar = 142,
    OpLogicalAnd = 167,
    OpSelect = 169,
    OpINotEqual = 171,
    OpSGreaterThan = 173,
    OpFOrdLessThan = 184,
    OpFOrdGreaterThan = 186,
    OpShiftRightLogical = 194,
    OpShiftLeftLogical = 196,
    OpBitwiseOr = 197,
    OpBitwiseAnd = 199,
    OpBitFieldUExtract = 203,
    OpDPdx = 207,
    OpDPdy = 208,
    OpPhi = 245,
    OpLoopMerge = 246,
    OpSelectionMerge = 247,
    OpLabel = 248,
    OpBranch = 249,
    OpBranchConditional = 250,
    OpSwitch = 251,
    OpKill = 252,
    OpReturn = 253,
    OpReturnValue = 254,
    OpDecorateId = 332,
    OpCopyLogical = 400,
    OpTerminateInvocation = 4416,
    OpDecorateString = 5632,
    OpMemberDecorateString = 5633,
};

enum : uint32_t { kScUniformConstant = 0, kScInput = 1, kScOutput = 3, kScStorageBuffer = 12 };
// kiln-game-value: not a game value: SPIR-V standard decoration, capability and execution-model enumerants
constexpr uint32_t kDecArrayStride = 6, kDecLocation = 30, kDecBinding = 33, kDecSet = 34, kDecOffset = 35,
                   kDecNonUniform = 5300, kCapShaderNonUniform = 5301, kCapSampledImageNonUniform = 5307,
                   kModelFragment = 4;

constexpr uint32_t pack4(char a, char b, char c, char d) {
    return uint32_t(uint8_t(a)) | uint32_t(uint8_t(b)) << 8 | uint32_t(uint8_t(c)) << 16 | uint32_t(uint8_t(d)) << 24;
}

struct Inst {
    uint32_t off;
    uint32_t op, wc;
};

struct Decor {
    uint32_t set = kNone, binding = kNone, location = kNone, stride = kNone;
};

// The word that holds an instruction's result id, for the opcodes either module is asked about (0: none of those).
uint32_t result_word(uint32_t op) {
    if (op == OpExtInstImport || op == OpLabel || (op >= OpTypeVoid && op < OpTypeForwardPointer)) return 1;
    switch (op) {
        case OpConstantTrue: case OpConstantFalse: case OpConstant: case OpConstantComposite: case OpFunction:
        case OpVariable: case OpLoad: case OpAccessChain: case OpInBoundsAccessChain: case OpCompositeExtract:
        case OpCopyObject: case OpCopyLogical: case OpPhi: case OpSelect: case OpBitwiseAnd: case OpShiftRightLogical:
        case OpBitFieldUExtract:
            return 2;
        default:
            return 0;
    }
}

struct Module {
    const uint32_t* w = nullptr;
    size_t n = 0;
    uint32_t version = 0, bound = 0;
    std::vector<Inst> insts;
    std::unordered_map<uint32_t, uint32_t> def;  // result id -> index in insts
    std::unordered_map<uint32_t, Decor> dec;
    std::unordered_map<uint64_t, uint32_t> member_offset;  // struct << 32 | member -> bytes
    std::vector<uint32_t> caps, entries, functions;        // entries/functions: indices in insts
    uint32_t annotations_end = kNone;                      // word offset after the last decoration

    bool parse(const uint32_t* words, size_t count) {
        w = words;
        n = count;
        if (!w || n < 5 || n > kMaxWords || w[0] != kMagic || w[1] > kMaxVersion || w[4] != 0 || w[3] < 1 ||
            w[3] > kMaxId)
            return false;
        version = w[1];
        bound = w[3];
        for (size_t i = 5; i < n;) {
            const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
            if (wc == 0 || wc > n - i) return false;
            const uint32_t at = uint32_t(insts.size());
            insts.push_back({uint32_t(i), op, wc});
            const uint32_t* x = w + i;
            if (const uint32_t r = result_word(op); r) {
                if (wc <= r || x[r] == 0 || x[r] >= bound || !def.emplace(x[r], at).second) return false;
            }
            switch (op) {
                case OpCapability:
                    if (wc != 2) return false;
                    caps.push_back(x[1]);
                    break;
                case OpEntryPoint: entries.push_back(at); break;
                case OpFunction: functions.push_back(at); break;
                case OpDecorate:
                    if (wc < 3) return false;
                    if (wc == 4) {
                        if (x[2] == kDecSet) dec[x[1]].set = x[3];
                        if (x[2] == kDecBinding) dec[x[1]].binding = x[3];
                        if (x[2] == kDecLocation) dec[x[1]].location = x[3];
                        if (x[2] == kDecArrayStride) dec[x[1]].stride = x[3];
                    }
                    break;
                case OpMemberDecorate:
                    if (wc < 4) return false;
                    if (wc == 5 && x[3] == kDecOffset) member_offset[uint64_t(x[1]) << 32 | x[2]] = x[4];
                    break;
                default: break;
            }
            if (op == OpDecorate || op == OpMemberDecorate || op == OpDecorationGroup || op == OpGroupDecorate ||
                op == OpGroupMemberDecorate || op == OpDecorateId || op == OpDecorateString ||
                op == OpMemberDecorateString)
                annotations_end = uint32_t(i + wc);
            i += wc;
        }
        return true;
    }

    const uint32_t* at(uint32_t index) const { return w + insts[index].off; }

    // The instruction that defines `id` with that opcode and at least `wc` words, or null.
    const uint32_t* find(uint32_t id, uint32_t op, uint32_t wc) const {
        const auto it = def.find(id);
        if (it == def.end() || insts[it->second].op != op || insts[it->second].wc < wc) return nullptr;
        return at(it->second);
    }

    bool is_f32(uint32_t t) const {
        const uint32_t* x = find(t, OpTypeFloat, 3);
        return x && (x[0] >> 16) == 3 && x[2] == 32;
    }
    bool is_u32(uint32_t t) const {
        const uint32_t* x = find(t, OpTypeInt, 4);
        return x && x[2] == 32 && x[3] == 0;
    }
    bool is_vec(uint32_t t, bool floating, uint32_t count) const {
        const uint32_t* x = find(t, OpTypeVector, 4);
        return x && x[3] == count && (floating ? is_f32(x[2]) : is_u32(x[2]));
    }
    // A 32-bit integer OpConstant's value.
    std::optional<uint32_t> cval(uint32_t id) const {
        const uint32_t* c = find(id, OpConstant, 4);
        if (!c || (c[0] >> 16) != 4) return std::nullopt;
        const uint32_t* t = find(c[1], OpTypeInt, 4);
        if (!t || t[2] != 32) return std::nullopt;
        return c[3];
    }
    // The pointee of a variable, or 0.
    uint32_t pointee(uint32_t var) const {
        const uint32_t* v = find(var, OpVariable, 4);
        const uint32_t* p = v ? find(v[1], OpTypePointer, 4) : nullptr;
        return p ? p[3] : 0;
    }
    std::optional<uint32_t> offset_of(uint32_t type, uint32_t member) const {
        const auto it = member_offset.find(uint64_t(type) << 32 | member);
        if (it == member_offset.end()) return std::nullopt;
        return it->second;
    }
    Decor decor(uint32_t id) const {
        const auto it = dec.find(id);
        return it == dec.end() ? Decor{} : it->second;
    }
};

struct Block {
    uint32_t label;
    std::vector<uint32_t> succ;  // labels
};

// The game's shader, as far as the link needs it.
struct Game {
    Module m;
    uint32_t bindless_var = 0, bindless_ptr_type = 0, array_type = 0, image_type = 0, sampler_var = 0,
             sampler_type = 0, ext_import = 0;
    uint32_t element = 0, instances = 0, member3 = 0, member4 = 0, tint = 0;
    uint32_t loaded = 0, position = 0, normal = 0;  // results of the instance, P and N loads
    uint32_t out_var[6] = {}, stored[6] = {};
    uint32_t store_at[6] = {};  // index in insts
    uint32_t first_store = kNone;
    uint32_t label = 0;  // of the block that holds the stores
    uint32_t function = 0, function_end = 0;  // indices in insts
    std::vector<Block> blocks;
    std::unordered_map<uint32_t, uint32_t> block_of_label;
    std::vector<uint32_t> block_of_inst;  // index - function -> block index, kNone before the first label
};

struct Linker {
    Info& info;
    Game g;

    bool no(const char* why) {
        std::snprintf(info.why, sizeof info.why, "%s", why);
        return false;
    }

    bool header_shape() {
        Module& m = g.m;
        if (m.version < kMinVersion) return no("SPIR-V older than 1.4");
        for (uint32_t cap : {kCapShaderNonUniform, kCapSampledImageNonUniform})
            if (std::find(m.caps.begin(), m.caps.end(), cap) == m.caps.end())
                return no("no non-uniform image indexing capability");
        if (m.entries.size() != 1 || m.functions.size() != 1) return no("not one entry point and one function");
        const Inst& e = m.insts[m.entries[0]];
        const uint32_t* x = m.at(m.entries[0]);
        if (e.wc < 5 || x[1] != kModelFragment || x[3] != pack4('f', 's', '_', 'm') || x[4] != pack4('a', 'i', 'n', 0))
            return no("the entry point is not fragment fs_main");
        g.function = m.functions[0];
        if (m.insts[g.function].wc != 5 || m.at(g.function)[2] != x[2]) return no("fs_main is not the only function");
        for (uint32_t i = g.function + 1; i < m.insts.size(); ++i)
            if (m.insts[i].op == OpFunctionEnd) {
                g.function_end = i;
                break;
            }
        if (!g.function_end) return no("the function does not end");
        if (m.annotations_end == kNone || m.annotations_end > m.insts[g.function].off) return no("no decorations");
        return true;
    }

    // The bindless array, the sampler, the GLSL import and the instance buffer.
    bool resources() {
        const Module& m = g.m;
        uint32_t bindless = 0, samplers = 0, buffers = 0, elements = 0;
        for (uint32_t i = 0; i < g.function; ++i) {
            const Inst& in = m.insts[i];
            const uint32_t* x = m.at(i);
            if (in.op == OpExtInstImport && in.wc == 6 && x[2] == pack4('G', 'L', 'S', 'L') &&
                x[3] == pack4('.', 's', 't', 'd') && x[4] == pack4('.', '4', '5', '0') && x[5] == 0)
                g.ext_import = x[1];
            if (in.op == OpTypeRuntimeArray && in.wc == 3 && m.decor(x[1]).stride == kInstanceStride &&
                element_shape(x[2])) {
                if (g.element != x[2]) ++elements;
                g.element = x[2];
            }
            if (in.op != OpVariable || in.wc < 4) continue;
            const Decor d = m.decor(x[2]);
            const uint32_t pointee = m.pointee(x[2]);
            if (x[3] != kScUniformConstant) continue;
            if (d.set == 2 && m.find(pointee, OpTypeSampler, 2)) {
                ++samplers;
                g.sampler_var = x[2];
                g.sampler_type = pointee;
            }
            if (d.set == 4 && d.binding == 0) {
                const uint32_t* a = m.find(pointee, OpTypeArray, 4);
                const uint32_t* image = a ? m.find(a[2], OpTypeImage, 9) : nullptr;
                // sampled float, 2D, depth no or unknown, not arrayed, not multisampled, sampled, no format
                if (!image || (image[0] >> 16) != 9 || !m.is_f32(image[2]) || image[3] != 1 || image[4] == 1 ||
                    image[5] != 0 || image[6] != 0 || image[7] != 1 || image[8] != 0)
                    continue;
                const auto length = m.cval(a[3]);
                if (!length || *length < kMinBindless) continue;
                // The game declares the table more than once (two variables, one type): any of them reads it. The
                // first is taken.
                if (bindless++) continue;
                g.bindless_var = x[2];
                g.bindless_ptr_type = x[1];
                g.array_type = pointee;
                g.image_type = a[2];
            }
        }
        if (!g.ext_import) return no("no GLSL.std.450 import");
        if (!bindless) return no("no bindless 2D image array at set 4 binding 0");
        if (samplers != 1) return no("not exactly one sampler in set 2");
        if (elements != 1) return no("no single 128-byte instance struct");
        for (uint32_t i = 0; i < g.function; ++i) {
            const Inst& in = m.insts[i];
            const uint32_t* x = m.at(i);
            if (in.op != OpVariable || in.wc < 4 || x[3] != kScStorageBuffer) continue;
            const uint32_t* block = m.find(m.pointee(x[2]), OpTypeStruct, 3);
            const uint32_t* array = block ? m.find(block[2], OpTypeRuntimeArray, 3) : nullptr;
            if (!array || array[2] != g.element) continue;
            ++buffers;
            g.instances = x[2];
        }
        if (buffers != 1) return no("no single instance buffer");
        // SPIR-V 1.4 on: the entry point lists every global it uses, and the block uses these two.
        const Inst& e = m.insts[m.entries[0]];
        const uint32_t* x = m.at(m.entries[0]);
        for (uint32_t var : {g.bindless_var, g.sampler_var}) {
            uint32_t k = 5;
            while (k < e.wc && x[k] != var) ++k;
            if (k == e.wc) return no("the entry point does not list the bindless array or the sampler");
        }
        return true;
    }

    // Members at 40 and 44 are uint, at 96 a uint[3], and there is one at 124. Sets the member indices.
    bool element_shape(uint32_t type) {
        const Module& m = g.m;
        const uint32_t* s = m.find(type, OpTypeStruct, 2);
        if (!s) return false;
        uint32_t found = 0, member3 = 0, member4 = 0, tint = 0;
        for (uint32_t k = 2; k < (s[0] >> 16); ++k) {
            const auto off = m.offset_of(type, k - 2);
            if (!off) continue;
            if (*off == kOffMember3 && m.is_u32(s[k])) member3 = k - 2, found |= 1;
            if (*off == kOffMember4 && m.is_u32(s[k])) member4 = k - 2, found |= 2;
            if (*off == kOffTint) {
                const uint32_t* a = m.find(s[k], OpTypeArray, 4);
                if (a && m.is_u32(a[2]) && m.cval(a[3]) == kTintWords) tint = k - 2, found |= 4;
            }
            if (*off == kOffLast) found |= 8;
        }
        if (found != 15) return false;
        g.member3 = member3, g.member4 = member4, g.tint = tint;
        return true;
    }

    bool blocks() {
        const Module& m = g.m;
        g.block_of_inst.assign(g.function_end - g.function + 1, kNone);
        uint32_t current = kNone;
        for (uint32_t i = g.function + 1; i < g.function_end; ++i) {
            const Inst& in = m.insts[i];
            const uint32_t* x = m.at(i);
            if (in.op == OpLabel) {
                if (in.wc != 2) return no("malformed label");
                current = uint32_t(g.blocks.size());
                g.blocks.push_back({x[1], {}});
                g.block_of_label[x[1]] = current;
            }
            g.block_of_inst[i - g.function] = current;
            if (current == kNone) continue;
            std::vector<uint32_t>& succ = g.blocks[current].succ;
            if (in.op == OpBranch && in.wc == 2) succ.push_back(x[1]);
            if (in.op == OpBranchConditional && in.wc >= 4) succ.insert(succ.end(), {x[2], x[3]});
            if (in.op == OpSwitch && in.wc >= 3) {
                succ.push_back(x[2]);
                for (uint32_t k = 4; k < in.wc; k += 2) succ.push_back(x[k]);
            }
            if (in.op == OpKill || in.op == OpTerminateInvocation || in.op == OpReturnValue)
                return no("the shader can discard or leave early");
        }
        for (const Block& b : g.blocks)
            for (uint32_t label : b.succ)
                if (!g.block_of_label.count(label)) return no("a branch leaves the function");
        if (g.blocks.empty()) return no("an empty function");
        return true;
    }

    // Is the value `id` defined, on every path, before the instruction `at`?
    bool available(uint32_t id, uint32_t at) const {
        const auto it = g.m.def.find(id);
        if (it == g.m.def.end() || it->second <= g.function || it->second >= g.function_end) return false;
        const uint32_t from = g.block_of_inst[it->second - g.function], to = g.block_of_inst[at - g.function];
        if (from == kNone || to == kNone) return false;
        if (from == to) return it->second < at;
        if (from == 0) return true;
        // `from` dominates `to` when `to` can't be reached around it.
        std::vector<uint8_t> seen(g.blocks.size(), 0);
        std::vector<uint32_t> stack{0};
        seen[0] = seen[from] = 1;
        while (!stack.empty()) {
            const uint32_t b = stack.back();
            stack.pop_back();
            if (b == to) return false;
            for (uint32_t label : g.blocks[b].succ) {
                const uint32_t s = g.block_of_label.at(label);
                if (!seen[s]) seen[s] = 1, stack.push_back(s);
            }
        }
        return true;
    }

    // Every use of the instance buffer: it is loaded whole once, and the tint words are read for their RGB bytes only.
    bool instance_uses() {
        const Module& m = g.m;
        enum class Kind : uint8_t { pointer, element, tints, word, shifted };
        struct Value {
            Kind kind;
            uint32_t n;  // pointer: indices from the variable (2 = one instance, 3 = the tints); shifted: by how much
        };
        std::unordered_map<uint32_t, Value> t{{g.instances, {Kind::pointer, 0}}};
        std::unordered_set<uint32_t> loads;
        const char* bad = nullptr;
        for (size_t known = 0; known != t.size() + loads.size() && !bad;) {
            known = t.size() + loads.size();
            for (uint32_t i = g.function + 1; i < g.function_end && !bad; ++i) {
                const Inst& in = m.insts[i];
                const uint32_t* x = m.at(i);
                for_each_ssa_use_slot(in.op, in.wc, [&](uint32_t k) {
                    const auto it = bad ? t.end() : t.find(x[k]);
                    if (it == t.end()) return;
                    const Value v = it->second;
                    const uint32_t result = result_word(in.op) == 2 ? x[2] : 0;
                    const bool chain = in.op == OpAccessChain || in.op == OpInBoundsAccessChain;
                    const bool copy = in.op == OpCopyObject || in.op == OpCopyLogical;
                    bad = "the instance data is used in a way the linker can't follow";
                    switch (v.kind) {
                        case Kind::pointer:
                            if (chain && k == 3 && in.wc >= 5) {
                                const uint32_t depth = v.n + in.wc - 4;
                                if (v.n == 0 && m.cval(x[4]) != 0u) return;
                                if (v.n <= 2 && depth >= 3) {
                                    const auto member = m.cval(x[4 + 2 - v.n]);
                                    if (!member) return;
                                    if (*member != g.tint) break;  // another member: nothing to watch
                                }
                                if (depth > 4) return;
                                t.emplace(result, Value{Kind::pointer, depth});
                            } else if (in.op == OpLoad && k == 3 && v.n >= 2) {
                                if (v.n == 2) loads.insert(result);
                                t.emplace(result, Value{v.n == 2 ? Kind::element : v.n == 3 ? Kind::tints : Kind::word, 0});
                            } else if (!(in.op == OpArrayLength && v.n == 0)) {
                                return;
                            }
                            break;
                        case Kind::element:
                            if (in.op == OpCompositeExtract && k == 3 && in.wc >= 5) {
                                if (x[4] != g.tint) break;
                                if (in.wc > 6) return;
                                t.emplace(result, Value{in.wc == 5 ? Kind::tints : Kind::word, 0});
                            } else if (copy) {
                                t.emplace(result, Value{Kind::element, 0});
                            } else {
                                return;
                            }
                            break;
                        case Kind::tints:
                            if (in.op == OpCompositeExtract && k == 3 && in.wc == 5)
                                t.emplace(result, Value{Kind::word, 0});
                            else if (copy)
                                t.emplace(result, Value{Kind::tints, 0});
                            else
                                return;
                            break;
                        case Kind::word:
                            if (in.op == OpBitwiseAnd && in.wc == 5) {
                                const auto mask = m.cval(x[k == 3 ? 4 : 3]);
                                if (!mask || (*mask >> kRefShift) != 0) return;
                            } else if (in.op == OpShiftRightLogical && in.wc == 5 && k == 3) {
                                const auto by = m.cval(x[4]);
                                if (!by || *by >= 32) return;
                                t.emplace(result, Value{Kind::shifted, *by});
                            } else if (in.op == OpBitFieldUExtract && in.wc == 6 && k == 3) {
                                const auto from = m.cval(x[4]), bits = m.cval(x[5]);
                                if (!from || !bits || *from > kRefShift || *bits > kRefShift - *from) return;
                            } else if (in.op == OpPhi || in.op == OpCopyObject || (in.op == OpSelect && k != 3)) {
                                t.emplace(result, Value{Kind::word, 0});
                            } else {
                                return;
                            }
                            break;
                        case Kind::shifted: {
                            if (in.op != OpBitwiseAnd || in.wc != 5) return;
                            const auto mask = m.cval(x[k == 3 ? 4 : 3]);
                            if (!mask || (uint64_t(*mask) << v.n) >> kRefShift != 0) return;
                            break;
                        }
                    }
                    bad = nullptr;
                });
            }
        }
        if (bad) return no(bad);
        if (loads.size() != 1) return no("the instance is not loaded exactly once");
        g.loaded = *loads.begin();
        return true;
    }

    // The bind-pose inputs and the six outputs.
    bool interface() {
        const Module& m = g.m;
        std::map<uint32_t, uint32_t> in;  // location -> variable
        uint32_t outputs = 0;
        for (uint32_t i = 0; i < g.function; ++i) {
            const Inst& inst = m.insts[i];
            const uint32_t* x = m.at(i);
            if (inst.op != OpVariable || inst.wc < 4) continue;
            const uint32_t location = m.decor(x[2]).location;
            if (location == kNone) continue;
            if (x[3] == kScInput && !in.emplace(location, x[2]).second) return no("two inputs share a location");
            if (x[3] == kScOutput) {
                if (location > 5 || g.out_var[location]) return no("the outputs are not locations 0..5");
                g.out_var[location] = x[2];
                ++outputs;
            }
        }
        if (outputs != 6) return no("the outputs are not locations 0..5");
        if (in.size() < 4) return no("fewer than four inputs");
        auto it = in.end();
        std::advance(it, -4);
        const uint32_t p = it->second, n = (++it)->second, third = (++it)->second, last = (++it)->second;
        if (!m.is_vec(m.pointee(p), true, 4) || !m.is_vec(m.pointee(n), true, 2) ||
            !m.is_vec(m.pointee(third), true, 3) || !m.is_f32(m.pointee(last)))
            return no("the last four inputs are not vec4, vec2, vec3, float");
        for (uint32_t k = 0; k < 6; ++k) {
            const uint32_t type = m.pointee(g.out_var[k]);
            if (k < 2 && !m.is_vec(type, true, 4)) return no("target 0 or 1 is not a vec4");
            if (k == 2 && !m.is_vec(type, false, 4)) return no("target 2 is not a uvec4");
            if (k == 3 && !m.is_u32(type)) return no("target 3 is not a uint");
        }
        uint32_t positions = 0, normals = 0, stores = 0, returns = 0, watched = 0;
        for (uint32_t i = g.function + 1; i < g.function_end; ++i) {
            const Inst& inst = m.insts[i];
            const uint32_t* x = m.at(i);
            if (inst.op == OpReturn) ++returns;
            if (inst.op == OpLoad && inst.wc >= 4 && x[3] == p) g.position = x[2], ++positions;
            if (inst.op == OpLoad && inst.wc >= 4 && x[3] == n) g.normal = x[2], ++normals;
            for (uint32_t k = 0; k < 6; ++k) {
                if (inst.op == OpStore && inst.wc == 3 && x[1] == g.out_var[k]) {
                    g.stored[k] = x[2];
                    g.store_at[k] = i;
                    g.first_store = std::min(g.first_store, i);
                    ++stores;
                }
                // any use of an output besides that store (a chain into it, a copy, a second store) is counted here
                for_each_ssa_use_slot(inst.op, inst.wc, [&](uint32_t s) { watched += x[s] == g.out_var[k]; });
            }
        }
        if (positions != 1 || normals != 1) return no("the position or normal input is not loaded exactly once");
        bool row = stores == 6 && watched == 6 && returns == 1 && g.first_store + 6 < g.function_end &&
                   m.insts[g.first_store + 6].op == OpReturn;
        for (uint32_t k = 0; row && k < 6; ++k)
            row = g.stored[k] && g.store_at[k] >= g.first_store && g.store_at[k] < g.first_store + 6;
        if (!row) return no("outputs are not stored once each in one row before the only return");
        const uint32_t block = g.block_of_inst[g.first_store - g.function];
        if (block == kNone) return no("the stores are outside a block");
        g.label = g.blocks[block].label;
        if (!available(g.loaded, g.first_store) || !available(g.position, g.first_store) ||
            !available(g.normal, g.first_store))
            return no("the instance, position or normal is not loaded on every path to the outputs");
        return true;
    }

    bool analyse() {
        return header_shape() && resources() && blocks() && instance_uses() && interface();
    }
};

// Emits new instructions and hands out ids; types and constants the game has are reused by shape.
struct Emitter {
    uint32_t next;
    std::map<std::vector<uint32_t>, uint32_t> shapes;  // {opcode, operands without the result id} -> id
    std::vector<uint32_t> decorations, globals, code;

    static void put(std::vector<uint32_t>& to, uint32_t op, std::initializer_list<uint32_t> operands) {
        to.push_back(uint32_t(operands.size() + 1) << 16 | op);
        to.insert(to.end(), operands.begin(), operands.end());
    }

    uint32_t id() { return next++; }

    // A type (typed = false) or constant (typed = true: operands[0] is its type).
    uint32_t global(uint32_t op, bool typed, const std::vector<uint32_t>& operands) {
        std::vector<uint32_t> key{op};
        key.insert(key.end(), operands.begin(), operands.end());
        const auto [it, added] = shapes.emplace(std::move(key), 0);
        if (!added) return it->second;
        it->second = id();
        globals.push_back(uint32_t(operands.size() + 2) << 16 | op);
        if (typed) globals.push_back(operands[0]);
        globals.push_back(it->second);
        globals.insert(globals.end(), operands.begin() + (typed ? 1 : 0), operands.end());
        return it->second;
    }
    uint32_t type(uint32_t op, std::initializer_list<uint32_t> operands) { return global(op, false, operands); }
    uint32_t constant(uint32_t type, uint32_t value) { return global(OpConstant, true, {type, value}); }

    // An instruction with a result in the function body; value() hands out the id.
    void emit(uint32_t result, uint32_t op, uint32_t type, std::initializer_list<uint32_t> operands) {
        code.push_back(uint32_t(operands.size() + 3) << 16 | op);
        code.push_back(type);
        code.push_back(result);
        code.insert(code.end(), operands.begin(), operands.end());
    }
    uint32_t value(uint32_t op, uint32_t type, std::initializer_list<uint32_t> operands) {
        const uint32_t result = id();
        emit(result, op, type, operands);
        return result;
    }

    void learn(const Module& m, uint32_t end) {
        for (uint32_t i = 0; i < end; ++i) {
            const Inst& in = m.insts[i];
            const uint32_t* x = m.at(i);
            std::vector<uint32_t> key{in.op};
            if ((in.op >= OpTypeVoid && in.op <= OpTypeSampledImage) || in.op == OpTypePointer) {
                key.insert(key.end(), x + 2, x + in.wc);
                shapes.emplace(std::move(key), x[1]);
            } else if (in.op >= OpConstantTrue && in.op <= OpConstantComposite && in.wc >= 3) {
                key.push_back(x[1]);
                key.insert(key.end(), x + 3, x + in.wc);
                shapes.emplace(std::move(key), x[2]);
            }
        }
    }
};

// Which words of a block instruction are ids, and where its result type and result are. False: an instruction the
// linker doesn't know, so it can't renumber it.
struct Layout {
    bool typed = false;           // words 1 and 2 are the result type and the result
    uint32_t label = 0;           // OpLabel: word 1 is the result
    std::vector<uint32_t> ids;    // operand words that are ids
};

bool layout_of(uint32_t op, uint32_t wc, Layout& l) {
    l = Layout{};
    auto range = [&](uint32_t from, uint32_t to) {
        for (uint32_t k = from; k < to && k < wc; ++k) l.ids.push_back(k);
    };
    switch (op) {
        case OpLabel: l.label = 1; return wc == 2;
        case OpBranch: range(1, 2); return wc == 2;
        case OpBranchConditional: range(1, 4); return wc >= 4;
        case OpSelectionMerge: range(1, 2); return wc == 3;
        case OpLoopMerge: range(1, 3); return wc >= 4;
        case OpReturn: return wc == 1;
        case OpStore: range(1, 3); return wc >= 3;
        default: break;
    }
    if (wc < 4) return false;
    l.typed = true;
    switch (op) {
        case OpLoad: case OpCompositeExtract: case OpCopyObject: case OpBitcast: case OpConvertFToU:
        case OpConvertFToS: case OpConvertUToF: case OpDPdx: case OpDPdy:
            range(3, 4);
            return true;
        case OpShiftLeftLogical: case OpShiftRightLogical: case OpBitwiseAnd: case OpBitwiseOr: case OpINotEqual:
        case OpVectorShuffle: case OpSampledImage: case OpIAdd: case OpFAdd: case OpISub: case OpFSub: case OpFMul:
        case OpFDiv: case OpVectorTimesScalar: case OpSGreaterThan: case OpFOrdLessThan: case OpFOrdGreaterThan:
            range(3, 5);
            return wc >= 5;
        case OpSelect: range(3, 6); return wc == 6;
        case OpAccessChain: case OpCompositeConstruct: case OpPhi: range(3, wc); return true;
        case OpImageSampleExplicitLod: range(3, 5); range(6, wc); return wc >= 6;
        case OpImageFetch: range(3, 5); range(6, wc); return wc >= 5;
        case OpExtInst: range(3, 4); range(5, wc); return wc >= 5;
        default: return false;
    }
}

struct BlockLinker {
    Linker& link;
    Emitter& e;
    Module src;
    std::unordered_map<uint32_t, uint32_t> map;  // block id -> linked id

    bool no(const char* why) { return link.no(why); }

    // The linked id of one of the block's types or constants, adding it when the game has none of that shape.
    bool global(uint32_t id, uint32_t& out, uint32_t depth = 0) {
        if (const auto it = map.find(id); it != map.end()) {
            out = it->second;
            return true;
        }
        const auto d = src.def.find(id);
        if (depth > 16 || d == src.def.end() || d->second >= src.functions[0])
            return no("the overlay block uses something the linker can't carry over");
        const Inst& in = src.insts[d->second];
        const uint32_t* x = src.at(d->second);
        std::vector<uint32_t> operands(x + 1, x + in.wc);
        bool typed = false;
        auto resolve = [&](uint32_t at) { return at < operands.size() && global(operands[at], operands[at], depth + 1); };
        switch (in.op) {
            case OpTypeVoid: case OpTypeBool: case OpTypeSampler: case OpTypeInt: case OpTypeFloat:
                operands.erase(operands.begin());
                break;
            case OpTypeVector: case OpTypeSampledImage:
                operands.erase(operands.begin());
                if (!resolve(0)) return false;
                break;
            case OpTypePointer:
                operands.erase(operands.begin());
                if (!resolve(1)) return false;
                break;
            case OpConstantTrue: case OpConstantFalse: case OpConstant: case OpConstantComposite:
                typed = true;
                operands.erase(operands.begin() + 1);
                if (!resolve(0)) return false;
                for (uint32_t k = 1; in.op == OpConstantComposite && k < operands.size(); ++k)
                    if (!resolve(k)) return false;
                break;
            default: return no("the overlay block uses something the linker can't carry over");
        }
        out = e.global(in.op, typed, operands);
        map[id] = out;
        return true;
    }

    // The block's own globals: what becomes the game's bindless array and sampler, and which variable is which input.
    bool globals(std::unordered_map<uint32_t, uint32_t>& inputs, std::unordered_map<uint32_t, uint32_t>& outputs) {
        const Game& g = link.g;
        uint32_t uniforms = 0;
        for (uint32_t i = 0; i < src.functions[0]; ++i) {
            const Inst& in = src.insts[i];
            const uint32_t* x = src.at(i);
            if (in.op == OpExtInstImport) map[x[1]] = g.ext_import;
            if (in.op != OpVariable) continue;
            if (in.wc != 4) return no("an overlay block variable has an initializer");
            const Decor d = src.decor(x[2]);
            if (x[3] == kScInput && d.location < 8) {
                inputs[x[2]] = d.location;
            } else if (x[3] == kScOutput && d.location < 4) {
                outputs[x[2]] = d.location;
            } else if (x[3] == kScUniformConstant && d.set == 4 && d.binding == 0) {
                const uint32_t array = src.pointee(x[2]);
                const uint32_t* a = src.find(array, OpTypeArray, 4);
                if (!a || !src.find(a[2], OpTypeImage, 9)) return no("the overlay block's image array is not one");
                map[x[2]] = g.bindless_var;
                map[x[1]] = g.bindless_ptr_type;
                map[array] = g.array_type;
                map[a[2]] = g.image_type;
                uniforms |= 1;
            } else if (x[3] == kScUniformConstant && d.set == 2 && d.binding == 16 &&
                       src.find(src.pointee(x[2]), OpTypeSampler, 2)) {
                map[x[2]] = g.sampler_var;
                map[src.pointee(x[2])] = g.sampler_type;
                uniforms |= 2;
            } else {
                return no("the overlay block has a variable the linker doesn't know");
            }
        }
        if (uniforms != 3 || inputs.size() != 8 || outputs.size() != 4)
            return no("the overlay block lacks an input, output, image array or sampler");
        for (uint32_t cap : src.caps)
            if (std::find(g.m.caps.begin(), g.m.caps.end(), cap) == g.m.caps.end())
                return no("the overlay block needs a capability the game's shader lacks");
        return true;
    }

    // Appends the decode, the selection, the block and the phis to e.code. `result`: the values to store to 0..2.
    bool splice(uint32_t (&result)[4]) {
        const Game& g = link.g;
        const Module& m = g.m;
        std::unordered_map<uint32_t, uint32_t> inputs, outputs;
        if (src.functions.size() != 1 || src.entries.size() != 1) return no("the overlay block is not one function");
        if (!globals(inputs, outputs)) return false;

        const uint32_t u32 = e.type(OpTypeInt, {32, 0}), f32 = e.type(OpTypeFloat, {32}), boolean = e.type(OpTypeBool, {});
        const uint32_t v3 = e.type(OpTypeVector, {f32, 3}), v4 = e.type(OpTypeVector, {f32, 4}),
                       u4 = e.type(OpTypeVector, {u32, 4});
        const uint32_t slot = e.id(), row = e.id(), position = e.id(), normal = e.id();
        const uint32_t argument[8] = {slot, row, position, normal, g.stored[0], g.stored[1], g.stored[2], g.stored[3]};
        const uint32_t argument_type[8] = {u32, u32, v3, v3, v4, v4, u4, u32};

        // What is left of the block's function once its inputs, outputs and return are replaced.
        std::vector<uint32_t> kept;
        uint32_t stored[4] = {}, returns = 0, entry = 0, last = 0;
        const uint32_t merge = e.id();
        bool ended = false;
        for (uint32_t i = src.functions[0] + 1; i < src.insts.size() && !ended; ++i) {
            const Inst& in = src.insts[i];
            const uint32_t* x = src.at(i);
            if (in.op == OpFunctionEnd) {
                ended = true;
            } else if (in.op == OpVariable || in.op == OpFunctionParameter) {
                return no("the overlay block has a local variable or a parameter");
            } else if (in.op == OpLoad && in.wc >= 4 && inputs.count(x[3])) {
                const uint32_t at = inputs[x[3]];
                uint32_t type = 0;
                if (!global(x[1], type)) return false;
                if (type != argument_type[at]) return no("an overlay block input has another type than the game's value");
                map[x[2]] = argument[at];
            } else if (in.op == OpStore && in.wc >= 3 && outputs.count(x[1])) {
                if (stored[outputs[x[1]]]) return no("the overlay block stores an output twice");
                stored[outputs[x[1]]] = x[2];
            } else {
                if (in.op == OpReturn) ++returns;
                if (in.op == OpLabel && in.wc == 2) {
                    if (!entry) entry = x[1];
                    last = x[1];
                }
                kept.push_back(i);
            }
        }
        if (!ended || returns != 1 || !entry || kept.empty() || src.insts[kept.back()].op != OpReturn || !stored[0] ||
            !stored[1] || !stored[2] || !stored[3])
            return no("the overlay block does not end in one return after its three outputs");

        // Results first: phis and branches name ids that come later.
        Layout l;
        for (uint32_t i : kept) {
            const Inst& in = src.insts[i];
            if (!layout_of(in.op, in.wc, l)) return no("the overlay block has an instruction the linker doesn't know");
            if (const uint32_t at = l.typed ? 2 : l.label)
                if (!map.emplace(src.at(i)[at], e.id()).second) return no("the overlay block defines an id twice");
        }

        // The reference's decode (overlay_patch.h) and the branch around the block.
        auto u = [&](uint32_t literal) { return e.constant(u32, literal); };
        auto two = [&](uint32_t op, uint32_t type, uint32_t a, uint32_t c) { return e.value(op, type, {a, c}); };
        const uint32_t m3 = e.value(OpCompositeExtract, u32, {g.loaded, g.member3});
        const uint32_t m4 = e.value(OpCompositeExtract, u32, {g.loaded, g.member4});
        uint32_t tint[kTintWords];
        for (uint32_t k = 0; k < kTintWords; ++k) tint[k] = e.value(OpCompositeExtract, u32, {g.loaded, g.tint, k});
        const uint32_t tag = two(OpBitwiseOr, u32, two(OpBitwiseAnd, u32, m3, u(kMember3GlowMask)),
                                 two(OpBitwiseAnd, u32, m4, u(kMember4GlowMask)));
        const uint32_t tagged = two(OpINotEqual, boolean, tag, u(0));
        const uint32_t flag = two(OpBitwiseAnd, u32, tint[1], u(kRefHasOverlay));
        const uint32_t on = two(OpLogicalAnd, boolean, tagged, two(OpINotEqual, boolean, flag, u(0)));
        // slot = tint[0] >> 24 | (tint[1] >> 16) & 0x7F00; row = tint[2] >> 24
        const uint32_t low = two(OpShiftRightLogical, u32, tint[0], u(kRefShift));
        const uint32_t high = two(OpBitwiseAnd, u32, two(OpShiftRightLogical, u32, tint[1], u(kRefShift - 8)),
                                  u(((1u << kRefSlotBits) - 1) & ~0xFFu));
        e.emit(slot, OpBitwiseOr, u32, {low, high});
        e.emit(row, OpShiftRightLogical, u32, {tint[2], u(kRefShift)});
        // the game packs the bind position and normal.x in one vec4, normal.yz in the next input
        e.emit(position, OpVectorShuffle, v3, {g.position, g.position, 0, 1, 2});
        const uint32_t normal_x = e.value(OpCompositeExtract, f32, {g.position, 3});
        e.emit(normal, OpCompositeConstruct, v3, {normal_x, g.normal});
        Emitter::put(e.code, OpSelectionMerge, {merge, 0});
        Emitter::put(e.code, OpBranchConditional, {on, map[entry], merge});

        for (uint32_t i : kept) {
            const Inst& in = src.insts[i];
            const uint32_t* from = src.at(i);
            if (in.op == OpReturn) {
                Emitter::put(e.code, OpBranch, {merge});
                continue;
            }
            std::vector<uint32_t> words(from, from + in.wc);
            layout_of(in.op, in.wc, l);
            if (l.typed) {
                if (!global(words[1], words[1])) return false;
                words[2] = map[words[2]];
            }
            if (l.label) words[l.label] = map[words[l.label]];
            for (uint32_t k : l.ids) {
                if (const auto it = map.find(words[k]); it != map.end()) {
                    words[k] = it->second;
                } else if (!global(words[k], words[k])) {
                    return false;
                }
            }
            e.code.insert(e.code.end(), words.begin(), words.end());
        }

        Emitter::put(e.code, OpLabel, {merge});
        const uint32_t types[4] = {v4, v4, u4, u32};
        for (uint32_t k = 0; k < 4; ++k) {
            if (const auto it = map.find(stored[k]); it != map.end())
                stored[k] = it->second;
            else if (!global(stored[k], stored[k]))
                return false;
            result[k] = e.value(OpPhi, types[k], {g.stored[k], g.label, stored[k], map[last]});
        }

        // NonUniform on the indices and what they select, for the ids the block brought.
        for (uint32_t i = 0; i < src.functions[0]; ++i) {
            const Inst& in = src.insts[i];
            const uint32_t* d = src.at(i);
            if (in.op != OpDecorate || in.wc != 3 || d[2] != kDecNonUniform) continue;
            const auto it = map.find(d[1]);
            if (it != map.end() && it->second >= m.bound)
                Emitter::put(e.decorations, OpDecorate, {it->second, kDecNonUniform});
        }
        return true;
    }
};

}  // namespace

Verdict link(const uint32_t* game, size_t game_words, const uint32_t* block, size_t block_words,
             std::vector<uint32_t>* out, Info* info) {
    Info local;
    Info& I = info ? *info : local;
    I = Info{};
    Linker linker{I, {}};
    auto done = [&](Verdict v) { return I.verdict = v; };
    if (!linker.g.m.parse(game, game_words)) {
        linker.no("malformed SPIR-V");
        return done(Verdict::malformed);
    }
    if (!linker.analyse()) return done(Verdict::refused);

    const Game& g = linker.g;
    const Module& m = g.m;
    Emitter e{m.bound, {}, {}, {}, {}};
    e.learn(m, g.function);
    BlockLinker splicer{linker, e, {}, {}};
    if (!splicer.src.parse(block, block_words) || splicer.src.functions.empty()) {
        linker.no("malformed overlay block");
        return done(Verdict::refused);
    }
    uint32_t result[4] = {};
    if (!splicer.splice(result)) return done(Verdict::refused);
    if (e.next > kMaxId) {
        linker.no("the id bound would be too high");
        return done(Verdict::refused);
    }

    const size_t function = m.insts[g.function].off, stores = m.insts[g.first_store].off;
    std::vector<uint32_t> linked;
    linked.reserve(m.n + e.decorations.size() + e.globals.size() + e.code.size());
    linked.insert(linked.end(), game, game + m.annotations_end);
    linked[3] = e.next;
    linked.insert(linked.end(), e.decorations.begin(), e.decorations.end());
    linked.insert(linked.end(), game + m.annotations_end, game + function);
    linked.insert(linked.end(), e.globals.begin(), e.globals.end());
    linked.insert(linked.end(), game + function, game + stores);
    linked.insert(linked.end(), e.code.begin(), e.code.end());
    const size_t shift = linked.size() - stores;
    linked.insert(linked.end(), game + stores, game + m.n);
    for (uint32_t k = 0; k < 4; ++k) linked[m.insts[g.store_at[k]].off + shift + 2] = result[k];
    if (out) *out = std::move(linked);
    return done(Verdict::linked);
}

}  // namespace kui::overlay_patch
