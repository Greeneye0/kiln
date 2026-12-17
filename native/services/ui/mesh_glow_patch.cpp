// SPDX-License-Identifier: MIT
// kiln.ui: the held-weapon mesh glow's SPIR-V matcher and rewriter (mesh_glow_patch.h; kiln#325).
#include "mesh_glow_patch.h"

#include <bit>
#include <cstdio>
#include <cstring>
#include <iterator>
#include <optional>
#include <unordered_map>
#include <unordered_set>
#include <utility>

namespace kui::mesh_glow {
namespace {

constexpr uint32_t kMagic = 0x07230203u, kMaxVersion = 0x00010600u, kMaxId = 0x3FFFFFu;
constexpr size_t kMaxWords = size_t{1} << 26;
constexpr uint32_t kNone = UINT32_MAX;

// 17 OpConstants + 40 body/branch/label/phi result IDs = 57 new IDs.
constexpr uint32_t kNewIds = 57;

// SPIR-V opcodes and enumerants read or emitted here.
enum : uint32_t {
    OpNop = 0,
    OpLine = 8,
    OpExtInstImport = 11,
    OpExtInst = 12,
    OpEntryPoint = 15,
    OpTypeBool = 20,
    OpTypeInt = 21,
    OpTypeFloat = 22,
    OpTypeVector = 23,
    OpTypeRuntimeArray = 29,
    OpTypeStruct = 30,
    OpTypePointer = 32,
    OpConstant = 43,
    OpFunction = 54,
    OpFunctionParameter = 55,
    OpFunctionEnd = 56,
    OpVariable = 59,
    OpLoad = 61,
    OpStore = 62,
    OpCopyMemory = 63,
    OpCopyMemorySized = 64,
    OpAccessChain = 65,
    OpInBoundsAccessChain = 66,
    OpPtrAccessChain = 67,
    OpArrayLength = 68,
    OpInBoundsPtrAccessChain = 70,
    OpDecorate = 71,
    OpMemberDecorate = 72,
    OpVectorShuffle = 79,
    OpCompositeConstruct = 80,
    OpCompositeExtract = 81,
    OpCompositeInsert = 82,
    OpImageSampleImplicitLod = 87,
    OpImageSampleExplicitLod = 88,
    OpImageSampleDrefImplicitLod = 89,
    OpImageSampleDrefExplicitLod = 90,
    OpImageSampleProjImplicitLod = 91,
    OpImageSampleProjExplicitLod = 92,
    OpImageSampleProjDrefImplicitLod = 93,
    OpImageSampleProjDrefExplicitLod = 94,
    OpImageFetch = 95,
    OpImageGather = 96,
    OpImageDrefGather = 97,
    OpImageRead = 98,
    OpImageWrite = 99,
    OpConvertUToF = 112,
    OpFNegate = 127,
    OpFAdd = 129,
    OpFSub = 131,
    OpFMul = 133,
    OpVectorTimesScalar = 142,
    OpDot = 148,
    OpINotEqual = 171,
    OpShiftRightLogical = 194,
    OpBitwiseAnd = 199,
    OpEmitVertex = 218,
    OpEndPrimitive = 219,
    OpEmitStreamVertex = 220,
    OpEndStreamPrimitive = 221,
    OpControlBarrier = 224,
    OpMemoryBarrier = 225,
    OpAtomicStore = 228,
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
    OpUnreachable = 255,
    OpLifetimeStart = 256,
    OpLifetimeStop = 257,
    OpGroupIAdd = 264,
    OpGroupSMax = 271,
    OpImageSparseSampleImplicitLod = 305,
    OpImageSparseSampleExplicitLod = 306,
    OpImageSparseSampleDrefImplicitLod = 307,
    OpImageSparseSampleDrefExplicitLod = 308,
    OpImageSparseSampleProjImplicitLod = 309,
    OpImageSparseSampleProjExplicitLod = 310,
    OpImageSparseSampleProjDrefImplicitLod = 311,
    OpImageSparseSampleProjDrefExplicitLod = 312,
    OpImageSparseFetch = 313,
    OpImageSparseGather = 314,
    OpImageSparseDrefGather = 315,
    OpNoLine = 317,
    OpAtomicFlagClear = 319,
    OpImageSparseRead = 320,
    OpGroupNonUniformBallotBitCount = 342,
    OpGroupNonUniformIAdd = 349,
    OpGroupNonUniformLogicalXor = 364,
    OpCopyLogical = 400,
    OpTerminateInvocation = 4416,
    OpExtInstWithForwardRefsKHR = 4433,
    OpIgnoreIntersectionKHR = 4448,
    OpTerminateRayKHR = 4449,
    OpSDot = 4450,
    OpUDot = 4451,
    OpSUDot = 4452,
    OpSDotAccSat = 4453,
    OpUDotAccSat = 4454,
    OpSUDotAccSat = 4455,
    OpGroupIAddNonUniformAMD = 5000,
    OpGroupSMaxNonUniformAMD = 5007,
    OpDemoteToHelperInvocation = 5380,
};

constexpr uint32_t kModelFragment = 4;
constexpr uint32_t kUniform = 2;
constexpr uint32_t kOutput = 3;
constexpr uint32_t kStorageBuffer = 12;
// kiln-game-value: not a game value: SPIR-V 1.x standard decoration enumerants (ArrayStride, Location, Offset)
constexpr uint32_t kDecArrayStride = 6, kDecLocation = 30, kDecOffset = 35;

// GLSL.std.450 extended instruction opcodes.
constexpr uint32_t kGlslFAbs = 4;
constexpr uint32_t kGlslInverseSqrt = 32;
constexpr uint32_t kGlslFMix = 46;
constexpr uint32_t kGlslNormalize = 69;
constexpr uint32_t kGlslNMax = 80;
constexpr uint32_t kGlslNClamp = 81;

// Visits every operand word offset k in [1, wc) of a function-body instruction that holds an SSA value-use ID
// (never result type, result ID, literal operands, or OpPhi incoming block labels).
template <typename Fn>
void for_each_ssa_use_slot(uint32_t op, uint32_t wc, Fn&& fn) {
    auto visit = [&](uint32_t k) {
        if (k < wc) fn(k);
    };
    auto visit_range = [&](uint32_t first) {
        for (uint32_t k = first; k < wc; ++k) fn(k);
    };
    switch (op) {
        case OpNop:
        case OpLine:
        case OpNoLine:
        case OpFunction:
        case OpFunctionParameter:
        case OpFunctionEnd:
        case OpLabel:
        case OpBranch:
        case OpSelectionMerge:
        case OpLoopMerge:
        case OpKill:
        case OpReturn:
        case OpUnreachable:
        case OpTerminateInvocation:
        case OpIgnoreIntersectionKHR:
        case OpTerminateRayKHR:
        case OpDemoteToHelperInvocation:
        case OpEmitVertex:
        case OpEndPrimitive:
        case OpEmitStreamVertex:
        case OpEndStreamPrimitive:
        case OpControlBarrier:
        case OpMemoryBarrier:
        case OpLifetimeStart:
        case OpLifetimeStop:
            return;
        case OpBranchConditional:
        case OpSwitch:
        case OpReturnValue:
            visit(1);
            return;
        case OpPhi:
            for (uint32_t k = 3; k < wc; k += 2) fn(k);
            return;
        case OpExtInst:
        case OpExtInstWithForwardRefsKHR:
            visit_range(5);  // w[3]=extSet, w[4]=literal instruction opcode
            return;
        case OpLoad:
        case OpArrayLength:
        case OpCompositeExtract:
            visit(3);  // w[4..]=memory access / array member / literal indices
            return;
        case OpStore:
        case OpCopyMemory:
            visit(1);
            visit(2);  // w[3..]=memory access literals
            return;
        case OpCopyMemorySized:
        case OpAtomicFlagClear:
            visit(1);
            visit(2);
            visit(3);
            return;
        case OpAtomicStore:
            visit(1);
            visit(2);
            visit(3);
            visit(4);
            return;
        case OpVariable:
            visit(4);  // w[3]=storage class literal; w[4]=optional initializer ID
            return;
        case OpVectorShuffle:
        case OpCompositeInsert:
        case OpSDot:
        case OpUDot:
        case OpSUDot:
            visit(3);
            visit(4);  // w[5..]=literal components / indices / optional PackedVectorFormat
            return;
        case OpSDotAccSat:
        case OpUDotAccSat:
        case OpSUDotAccSat:
            visit(3);
            visit(4);
            visit(5);  // w[6]=optional PackedVectorFormat literal
            return;
        case OpGroupNonUniformBallotBitCount:
            visit(3);
            visit_range(5);  // w[4]=GroupOperation literal
            return;
        case OpImageSampleImplicitLod:
        case OpImageSampleExplicitLod:
        case OpImageSampleProjImplicitLod:
        case OpImageSampleProjExplicitLod:
        case OpImageFetch:
        case OpImageRead:
        case OpImageSparseSampleImplicitLod:
        case OpImageSparseSampleExplicitLod:
        case OpImageSparseSampleProjImplicitLod:
        case OpImageSparseSampleProjExplicitLod:
        case OpImageSparseFetch:
        case OpImageSparseRead:
            visit(3);
            visit(4);
            visit_range(6);  // w[5]=optional ImageOperands bitmask literal
            return;
        case OpImageSampleDrefImplicitLod:
        case OpImageSampleDrefExplicitLod:
        case OpImageSampleProjDrefImplicitLod:
        case OpImageSampleProjDrefExplicitLod:
        case OpImageGather:
        case OpImageDrefGather:
        case OpImageSparseSampleDrefImplicitLod:
        case OpImageSparseSampleDrefExplicitLod:
        case OpImageSparseSampleProjDrefImplicitLod:
        case OpImageSparseSampleProjDrefExplicitLod:
        case OpImageSparseGather:
        case OpImageSparseDrefGather:
            visit(3);
            visit(4);
            visit(5);
            visit_range(7);  // w[6]=optional ImageOperands bitmask literal
            return;
        case OpImageWrite:
            visit(1);
            visit(2);
            visit(3);
            visit_range(5);  // w[4]=optional ImageOperands bitmask literal
            return;
        default:
            if ((op >= OpGroupIAdd && op <= OpGroupSMax) ||
                (op >= OpGroupNonUniformIAdd && op <= OpGroupNonUniformLogicalXor) ||
                (op >= OpGroupIAddNonUniformAMD && op <= OpGroupSMaxNonUniformAMD)) {
                visit(3);
                visit_range(5);  // w[4]=GroupOperation literal
                return;
            }
            // Standard value-producing instructions: w[1]=result type, w[2]=result ID, w[3..]=operand IDs.
            visit_range(3);
            return;
    }
}

constexpr uint32_t pack4(char a, char b, char c, char d) {
    return uint32_t(uint8_t(a)) | uint32_t(uint8_t(b)) << 8 | uint32_t(uint8_t(c)) << 16 | uint32_t(uint8_t(d)) << 24;
}
constexpr uint32_t kFsMain0 = pack4('f', 's', '_', 'm');
constexpr uint32_t kFsMain1 = pack4('a', 'i', 'n', 0);
constexpr uint32_t kGlsl0 = pack4('G', 'L', 'S', 'L');
constexpr uint32_t kGlsl1 = pack4('.', 's', 't', 'd');
constexpr uint32_t kGlsl2 = pack4('.', '4', '5', '0');

constexpr uint32_t inst(uint32_t count, uint32_t op) { return (count << 16) | op; }

uint32_t f32_bits(float v) { return std::bit_cast<uint32_t>(v); }

bool header_ok(const uint32_t* w, size_t n, uint32_t max_bound = kMaxId - kNewIds) {
    return w && n >= 5 && n <= kMaxWords && w[0] == kMagic && w[1] <= kMaxVersion && w[4] == 0 && w[3] >= 1 &&
           w[3] <= max_bound;
}

bool is_glsl_std_450(const uint32_t* w, size_t i, uint32_t wc) {
    // OpExtInstImport %id "GLSL.std.450" => wc == 6 (words: header, id, "GLSL", ".std", ".450", "\0\0\0\0")
    return wc == 6 && w[i + 2] == kGlsl0 && w[i + 3] == kGlsl1 && w[i + 4] == kGlsl2 && w[i + 5] == 0u;
}

// Returns the operand offset of the result ID for any SPIR-V instruction that defines one, or 0 if none.
// Used when rewriting operand references so we never rewrite a defining result ID.
// For all instructions we rewrite (everything after OpLabel in the function body), we only ever rewrite IDs
// that equal `em_phi_id` (an SSA value) or `merge_label_id` (an OpPhi incoming block). Neither can ever be a
// result ID of any other instruction in valid SSA! Still, skipping result ID slots explicitly keeps it spotless.
struct Rec {
    uint32_t id, off, fn, block;
    uint16_t op, wc;
};

struct Block {
    uint32_t label, fn, off, end_off;  // word offsets of OpLabel and just past block's terminator
    uint32_t succ_begin, succ_count;
    uint32_t merge_label;  // from OpSelectionMerge if present, else 0
    bool has_loop_merge;   // true if OpLoopMerge appears in this block
};

struct Func {
    uint32_t begin, end, first_block, block_count;
};

struct Site {
    uint32_t fn = kNone;
    uint32_t comp_id = 0;
    uint32_t inst_var_id = 0;
    uint32_t m3_rec = kNone;
    uint32_t m4_rec = kNone;
    uint32_t pre_block = kNone;
    uint32_t then_block = kNone;
    uint32_t merge_block = kNone;
    uint32_t em_phi_rec = kNone;
    uint32_t view_vec_id = 0;
    uint32_t normal_id = 0;
    uint32_t exposure_id = 0;
    uint32_t bool_t = 0;
    uint32_t uint_t = 0;
    uint32_t float_t = 0;
    uint32_t v3float_t = 0;
    uint32_t m3_off = UINT32_MAX;
    uint32_t m4_off = UINT32_MAX;
    uint32_t insert_off = kNone;  // first non-OpPhi instruction in merge_block
};

struct Analysis {
    const uint32_t* w = nullptr;
    size_t n = 0;
    uint32_t bound = 0, first_function = kNone, glsl_ext = 0;
    std::vector<Rec> recs;
    std::unordered_map<uint32_t, uint32_t> rec_of;
    std::unordered_map<uint32_t, uint32_t> array_stride;
    std::unordered_map<uint64_t, uint32_t> member_offset;  // (uint64_t(struct_id) << 32) | member_idx -> byte offset
    std::unordered_map<uint32_t, uint32_t> label_block;
    std::vector<Func> funcs;
    std::vector<Block> blocks;
    std::vector<uint32_t> succ_label;
    std::vector<uint8_t> succ_strict;
    std::vector<std::vector<uint32_t>> edges;

    bool run(const uint32_t* words, size_t count, uint32_t max_bound = kMaxId - kNewIds);

    const Rec* find(uint32_t id) const {
        const auto it = rec_of.find(id);
        return it == rec_of.end() ? nullptr : &recs[it->second];
    }

    bool is_bool(uint32_t t) const {
        const Rec* r = find(t);
        return r && r->op == OpTypeBool && r->wc == 2;
    }

    bool is_u32(uint32_t t) const {
        const Rec* r = find(t);
        return r && r->op == OpTypeInt && r->wc == 4 && w[r->off + 2] == 32 && w[r->off + 3] == 0;
    }

    bool is_f32(uint32_t t) const {
        const Rec* r = find(t);
        return r && r->op == OpTypeFloat && r->wc >= 3 && w[r->off + 2] == 32;
    }

    bool is_v3f32(uint32_t t) const {
        const Rec* r = find(t);
        return r && r->op == OpTypeVector && r->wc == 4 && w[r->off + 3] == 3 && is_f32(w[r->off + 2]);
    }

    std::optional<uint32_t> cval_u32(uint32_t id) const {
        const Rec* r = find(id);
        const Rec* t = r && r->op == OpConstant && r->wc == 4 ? find(w[r->off + 1]) : nullptr;
        if (!t || t->op != OpTypeInt || t->wc != 4 || w[t->off + 2] != 32) return std::nullopt;
        return w[r->off + 3];
    }

    std::optional<float> cval_f32(uint32_t id) const {
        const Rec* r = find(id);
        if (!r || r->op != OpConstant || r->wc != 4 || !is_f32(w[r->off + 1])) return std::nullopt;
        return std::bit_cast<float>(w[r->off + 3]);
    }

    std::optional<uint32_t> get_member_offset(uint32_t struct_id, uint32_t member) const {
        const auto it = member_offset.find((uint64_t(struct_id) << 32) | member);
        if (it == member_offset.end()) return std::nullopt;
        return it->second;
    }

    bool add(uint32_t id, uint32_t op, uint32_t wc, uint32_t off, uint32_t fn, uint32_t block) {
        if (id == 0 || id >= bound) return false;
        if (!rec_of.emplace(id, uint32_t(recs.size())).second) return false;
        recs.push_back({id, off, fn, block, uint16_t(op), uint16_t(wc)});
        return true;
    }

    bool reach(uint32_t fn, uint32_t avoid, uint32_t target) const;

    bool dominates(uint32_t fn, uint32_t a, uint32_t b) const {
        if (a == kNone || b == kNone) return false;
        if (a == b || funcs[fn].first_block == a) return true;
        return !reach(fn, a, b);
    }

    bool def_dominates_point(uint32_t fn, uint32_t id, uint32_t target_block, uint32_t target_off) const {
        const Rec* r = find(id);
        if (!r) return false;
        if (r->fn == kNone) return true;  // module-scope constant/variable
        if (r->fn != fn) return false;
        if (r->block == target_block) return r->off < target_off;
        return dominates(fn, r->block, target_block);
    }

    // Traces an instance struct value (OpLoad or OpCopyLogical of OpLoad) back to an ArrayStride-128 StorageBuffer
    // runtime array element struct, and returns its base variable ID and member 3/4 byte offsets.
    bool is_instance_struct_value(uint32_t val_id, uint32_t* out_m3_off, uint32_t* out_m4_off,
                                  uint32_t* out_base_var = nullptr) const;

    // Verifies no instruction in the function reads reserved bits of member 3 (bits 8..23) or member 4 (bits 1..7),
    // checking every extract of member 3/4 from comp_id and any direct AccessChain into those members on inst_var_id.
    bool reserved_bits_free(uint32_t fn, uint32_t comp_id, uint32_t inst_var_id, const Rec& m3, const Rec& m4) const;

    // Finds the exposure float loaded from ubo_var that feeds FMix(1.0, exposure, _) and dominates merge_block.
    uint32_t find_exposure(uint32_t fn, uint32_t ubo_var, uint32_t merge_block, uint32_t insert_off) const;

    std::vector<Site> sites() const;
};

bool Analysis::run(const uint32_t* words, size_t count, uint32_t max_bound) {
    w = words;
    n = count;
    if (!header_ok(w, n, max_bound)) return false;
    bound = w[3];
    uint32_t fn = kNone, block = kNone;
    for (size_t i = 5; i < n;) {
        const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
        if (wc == 0 || wc > n - i) return false;
        const uint32_t off = uint32_t(i);
        const bool local = fn != kNone;
        switch (op) {
            case OpExtInstImport:
                if (!local && is_glsl_std_450(w, i, wc)) glsl_ext = w[i + 1];
                break;
            case OpDecorate:
                if (!local && wc == 4 && w[i + 2] == kDecArrayStride) array_stride[w[i + 1]] = w[i + 3];
                break;
            case OpMemberDecorate:
                if (!local && wc == 5 && w[i + 3] == kDecOffset)
                    member_offset[(uint64_t(w[i + 1]) << 32) | w[i + 2]] = w[i + 4];
                break;
            case OpTypeBool:
                if (!local && wc == 2 && !add(w[i + 1], op, wc, off, kNone, kNone)) return false;
                break;
            case OpTypeInt:
            case OpTypeVector:
            case OpTypePointer:
                if (!local && wc == 4 && !add(w[i + 1], op, wc, off, kNone, kNone)) return false;
                break;
            case OpTypeFloat:
            case OpTypeRuntimeArray:
                if (!local && wc >= 3 && !add(w[i + 1], op, wc, off, kNone, kNone)) return false;
                break;
            case OpTypeStruct:
                if (!local && wc >= 2 && !add(w[i + 1], op, wc, off, kNone, kNone)) return false;
                break;
            case OpConstant:
                if (!local && wc >= 4 && !add(w[i + 2], op, wc, off, kNone, kNone)) return false;
                break;
            case OpVariable:
                if (!local && wc >= 4 && !add(w[i + 2], op, wc, off, kNone, kNone)) return false;
                break;
            case OpFunction:
                if (local || wc != 5) return false;
                if (first_function == kNone) first_function = off;
                funcs.push_back({off, 0, uint32_t(blocks.size()), 0});
                fn = uint32_t(funcs.size() - 1);
                block = kNone;
                break;
            case OpFunctionEnd:
                if (!local) return false;
                if (block != kNone) blocks[block].end_off = off;
                funcs[fn].end = off + wc;
                fn = block = kNone;
                break;
            case OpLabel: {
                if (!local || wc != 2 || w[i + 1] == 0 || w[i + 1] >= bound) return false;
                if (block != kNone) blocks[block].end_off = off;
                if (!label_block.emplace(w[i + 1], uint32_t(blocks.size())).second) return false;
                blocks.push_back({w[i + 1], fn, off, 0, uint32_t(succ_label.size()), 0, 0, false});
                block = uint32_t(blocks.size() - 1);
                ++funcs[fn].block_count;
                break;
            }
            case OpLoopMerge:
                if (block == kNone || wc < 4) return false;
                blocks[block].has_loop_merge = true;
                break;
            case OpSelectionMerge:
                if (block == kNone || wc != 3) return false;
                blocks[block].merge_label = w[i + 1];
                break;
            case OpBranch:
            case OpBranchConditional:
            case OpSwitch: {
                if (block == kNone) return false;
                if ((op == OpBranch && wc != 2) || (op == OpBranchConditional && wc < 4) ||
                    (op == OpSwitch && wc < 3))
                    return false;
                const uint32_t first = op == OpBranch ? 1 : 2;
                const uint32_t last = op == OpBranch ? 2 : op == OpBranchConditional ? 4 : wc;
                for (uint32_t k = first; k < last; ++k) {
                    if (op == OpSwitch && k > 2 && ((k - 3) & 1u) == 0) continue;  // skip switch literals
                    succ_label.push_back(w[i + k]);
                    succ_strict.push_back(1);
                    ++blocks[block].succ_count;
                }
                break;
            }
            case OpLoad:
            case OpAccessChain:
            case OpInBoundsAccessChain:
            case OpPtrAccessChain:
            case OpInBoundsPtrAccessChain:
            case OpCopyLogical:
            case OpCompositeExtract:
            case OpExtInst:
            case OpFNegate:
            case OpFAdd:
            case OpVectorTimesScalar:
            case OpDot:
            case OpINotEqual:
            case OpShiftRightLogical:
            case OpBitwiseAnd:
            case OpPhi: {
                if (!local || block == kNone) return false;
                if (wc >= 3 && !add(w[i + 2], op, wc, off, fn, block)) return false;
                break;
            }
            default:
                break;
        }
        i += wc;
    }
    if (fn != kNone || first_function == kNone) return false;
    edges.assign(blocks.size(), {});
    for (uint32_t b = 0; b < blocks.size(); ++b) {
        for (uint32_t k = 0; k < blocks[b].succ_count; ++k) {
            const uint32_t at = blocks[b].succ_begin + k;
            const auto it = label_block.find(succ_label[at]);
            const bool same = it != label_block.end() && blocks[it->second].fn == blocks[b].fn;
            if (same)
                edges[b].push_back(it->second);
            else if (succ_strict[at])
                return false;
        }
    }
    return true;
}

bool Analysis::reach(uint32_t fn, uint32_t avoid, uint32_t target) const {
    const Func& f = funcs[fn];
    if (f.block_count == 0) return false;
    std::vector<uint8_t> seen(f.block_count, 0);
    std::vector<uint32_t> stack;
    const uint32_t entry = f.first_block;
    if (entry == avoid) return false;
    seen[0] = 1;
    stack.push_back(entry);
    while (!stack.empty()) {
        const uint32_t x = stack.back();
        stack.pop_back();
        if (x == target) return true;
        for (const uint32_t s : edges[x]) {
            if (s == avoid || seen[s - f.first_block]) continue;
            seen[s - f.first_block] = 1;
            stack.push_back(s);
        }
    }
    return false;
}

bool Analysis::is_instance_struct_value(uint32_t val_id, uint32_t* out_m3_off, uint32_t* out_m4_off,
                                        uint32_t* out_base_var) const {
    const Rec* r = find(val_id);
    if (!r) return false;
    // Unwrap OpCopyLogical if present (SPIR-V logical copy from StorageBuffer layout struct to Function struct).
    if (r->op == OpCopyLogical && r->wc == 4) r = find(w[r->off + 3]);
    if (!r || r->op != OpLoad || r->wc < 4) return false;
    const uint32_t loaded_struct_t = w[r->off + 1];
    const Rec* st = find(loaded_struct_t);
    if (!st || st->op != OpTypeStruct || st->wc < 2 + kMember4Index + 1) return false;
    if (!is_u32(w[st->off + 2 + kMember3Index]) || !is_u32(w[st->off + 2 + kMember4Index])) return false;

    const auto off3 = get_member_offset(loaded_struct_t, kMember3Index);
    const auto off4 = get_member_offset(loaded_struct_t, kMember4Index);
    if (!off3 || !off4 || *off3 == *off4) return false;
    if (*off3 + 4 > kInstanceStride || *off4 + 4 > kInstanceStride || (*off3 & 3u) != 0 || (*off4 & 3u) != 0)
        return false;

    // Verify the load comes from a StorageBuffer containing an OpTypeRuntimeArray of `loaded_struct_t` with stride 128.
    const Rec* ptr_chain = find(w[r->off + 3]);
    if (!ptr_chain || (ptr_chain->op != OpAccessChain && ptr_chain->op != OpInBoundsAccessChain) || ptr_chain->wc < 6)
        return false;
    // First index must select member 0 of the StorageBuffer block struct (the runtime array).
    if (cval_u32(w[ptr_chain->off + 4]) != 0u) return false;
    const Rec* ptr_t = find(w[ptr_chain->off + 1]);
    if (!ptr_t || ptr_t->op != OpTypePointer || w[ptr_t->off + 2] != kStorageBuffer ||
        w[ptr_t->off + 3] != loaded_struct_t)
        return false;
    const Rec* base_var = find(w[ptr_chain->off + 3]);
    if (!base_var || base_var->op != OpVariable || w[base_var->off + 3] != kStorageBuffer) return false;
    const Rec* var_ptr_t = find(w[base_var->off + 1]);
    if (!var_ptr_t || var_ptr_t->op != OpTypePointer || w[var_ptr_t->off + 2] != kStorageBuffer) return false;
    const Rec* block_st = find(w[var_ptr_t->off + 3]);
    if (!block_st || block_st->op != OpTypeStruct || block_st->wc < 3) return false;
    const Rec* rarr = find(w[block_st->off + 2]);
    if (!rarr || rarr->op != OpTypeRuntimeArray || w[rarr->off + 2] != loaded_struct_t) return false;
    const auto sit = array_stride.find(rarr->id);
    if (sit == array_stride.end() || sit->second != kInstanceStride) return false;

    *out_m3_off = *off3;
    *out_m4_off = *off4;
    if (out_base_var) *out_base_var = base_var->id;
    return true;
}

bool Analysis::reserved_bits_free(uint32_t fn_idx, uint32_t comp_id, uint32_t inst_var_id, const Rec& m3,
                                  const Rec& m4) const {
    const Func& f = funcs[fn_idx];
    // Collect EVERY extract of member 3 and member 4 from comp_id (and any other load of inst_var_id),
    // and refuse any direct or chained AccessChain/PtrAccessChain into member 3 or member 4 on inst_var_id.
    std::unordered_set<uint32_t> m3_ids{m3.id};
    std::unordered_set<uint32_t> m4_ids{m4.id};
    std::unordered_set<uint32_t> block_ptrs{inst_var_id};  // depth 0: StorageBuffer block pointer
    std::unordered_set<uint32_t> arr_ptrs;                 // depth 1: runtime-array pointer
    std::unordered_set<uint32_t> elem_ptrs;                // depth 2: RenderInstanceData element pointer

    bool grew = true;
    while (grew) {
        grew = false;
        for (const Rec& r : recs) {
            if (r.fn != fn_idx) continue;
            if (r.op == OpPtrAccessChain || r.op == OpInBoundsPtrAccessChain) {
                if (r.wc >= 4) {
                    const uint32_t base = w[r.off + 3];
                    if (block_ptrs.count(base) || arr_ptrs.count(base) || elem_ptrs.count(base)) return false;
                }
                continue;
            }
            if ((r.op != OpAccessChain && r.op != OpInBoundsAccessChain) || r.wc < 4) continue;
            const uint32_t base = w[r.off + 3];
            if (block_ptrs.count(base)) {
                if (r.wc == 4) {
                    if (block_ptrs.insert(r.id).second) grew = true;
                } else if (r.wc == 5) {
                    if (arr_ptrs.insert(r.id).second) grew = true;
                } else if (r.wc == 6) {
                    if (elem_ptrs.insert(r.id).second) grew = true;
                } else {
                    const auto mem = cval_u32(w[r.off + 6]);
                    if (!mem || *mem == kMember3Index || *mem == kMember4Index) return false;
                }
            } else if (arr_ptrs.count(base)) {
                if (r.wc == 4) {
                    if (arr_ptrs.insert(r.id).second) grew = true;
                } else if (r.wc == 5) {
                    if (elem_ptrs.insert(r.id).second) grew = true;
                } else {
                    const auto mem = cval_u32(w[r.off + 5]);
                    if (!mem || *mem == kMember3Index || *mem == kMember4Index) return false;
                }
            } else if (elem_ptrs.count(base)) {
                if (r.wc == 4) {
                    if (elem_ptrs.insert(r.id).second) grew = true;
                } else {
                    const auto mem = cval_u32(w[r.off + 4]);
                    if (!mem || *mem == kMember3Index || *mem == kMember4Index) return false;
                }
            }
        }
    }

    for (const Rec& r : recs) {
        if (r.fn != fn_idx || r.op != OpCompositeExtract || r.wc != 5) continue;
        const uint32_t src = w[r.off + 3];
        const uint32_t mem = w[r.off + 4];
        if (mem != kMember3Index && mem != kMember4Index) continue;
        uint32_t o3 = 0, o4 = 0, bvar = 0;
        bool from_inst = (src == comp_id) || (is_instance_struct_value(src, &o3, &o4, &bvar) && bvar == inst_var_id);
        if (!from_inst) {
            const Rec* sr = find(src);
            if (sr && sr->op == OpCopyLogical && sr->wc == 4) sr = find(w[sr->off + 3]);
            if (sr && sr->op == OpLoad && sr->wc >= 4 && elem_ptrs.count(w[sr->off + 3])) from_inst = true;
        }
        if (from_inst) {
            if (mem == kMember3Index)
                m3_ids.insert(r.id);
            else
                m4_ids.insert(r.id);
        }
    }

    for (size_t i = f.begin; i < f.end;) {
        const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
        bool bad = false;
        for_each_ssa_use_slot(op, wc, [&](uint32_t k) {
            if (bad) return;
            const uint32_t id = w[i + k];
            if (m3_ids.count(id)) {
                bool ok = false;
                if (op == OpBitwiseAnd && wc == 5 && (k == 3 || k == 4)) {
                    const auto mask = cval_u32(w[i + (k == 3 ? 4 : 3)]);
                    ok = mask && (*mask & kMember3GlowMask) == 0u;
                } else if (op == OpShiftRightLogical && wc == 5 && k == 3) {
                    const auto shift = cval_u32(w[i + 4]);
                    ok = shift && *shift >= 24u;
                }
                if (!ok) bad = true;
            }
            if (m4_ids.count(id)) {
                bool ok = false;
                if (op == OpShiftRightLogical && wc == 5 && k == 3) {
                    const auto shift = cval_u32(w[i + 4]);
                    ok = shift && *shift >= 8u;
                } else if (op == OpBitwiseAnd && wc == 5 && (k == 3 || k == 4)) {
                    const auto mask = cval_u32(w[i + (k == 3 ? 4 : 3)]);
                    ok = mask && (*mask & kMember4GlowMask) == 0u;
                }
                if (!ok) bad = true;
            }
        });
        if (bad) return false;
        i += wc;
    }
    return true;
}

uint32_t Analysis::find_exposure(uint32_t fn, uint32_t ubo_var, uint32_t merge_block, uint32_t insert_off) const {
    // Find OpLoad %float from an OpAccessChain rooted at ubo_var that dominates (merge_block, insert_off)
    // and is used as the `y` operand of GLSL.std.450 FMix(1.0, exposure, _).
    std::unordered_set<uint32_t> ubo_float_loads;
    for (const Rec& r : recs) {
        if (r.fn != fn || r.op != OpLoad || r.wc < 4 || !is_f32(w[r.off + 1])) continue;
        if (!def_dominates_point(fn, r.id, merge_block, insert_off)) continue;
        const Rec* ac = find(w[r.off + 3]);
        if (!ac || ac->op != OpAccessChain || ac->wc < 5) continue;
        if (w[ac->off + 3] != ubo_var) continue;
        ubo_float_loads.insert(r.id);
    }
    uint32_t found = 0;
    for (const Rec& r : recs) {
        if (r.fn != fn || r.op != OpExtInst || r.wc != 8) continue;
        if (!is_f32(w[r.off + 1]) || w[r.off + 3] != glsl_ext || w[r.off + 4] != kGlslFMix) continue;
        const auto x = cval_f32(w[r.off + 5]);
        const uint32_t y = w[r.off + 6];
        if (!x || *x != 1.0f || !ubo_float_loads.count(y)) continue;
        if (found == 0)
            found = y;
        else if (found != y)
            return 0;  // ambiguous
    }
    return found;
}

std::vector<Site> Analysis::sites() const {
    std::vector<Site> out;
    if (!glsl_ext) return out;

    // 1. Collect all (instStruct -> {m3_rec, m4_rec, m3_off, m4_off, inst_var_id}) pairs.
    struct InstPair {
        uint32_t m3 = kNone, m4 = kNone;
        uint32_t m3_off = UINT32_MAX, m4_off = UINT32_MAX;
        uint32_t inst_var_id = 0;
    };
    std::unordered_map<uint32_t, InstPair> pairs;
    for (uint32_t idx = 0; idx < recs.size(); ++idx) {
        const Rec& r = recs[idx];
        if (r.op != OpCompositeExtract || r.wc != 5 || r.fn == kNone) continue;
        if (!is_u32(w[r.off + 1])) continue;
        const uint32_t comp = w[r.off + 3];
        const uint32_t member = w[r.off + 4];
        if (member != kMember3Index && member != kMember4Index) continue;
        uint32_t o3 = 0, o4 = 0, bvar = 0;
        if (!is_instance_struct_value(comp, &o3, &o4, &bvar)) continue;
        auto& p = pairs[comp];
        p.m3_off = o3;
        p.m4_off = o4;
        p.inst_var_id = bvar;
        if (member == kMember3Index && p.m3 == kNone)
            p.m3 = idx;
        else if (member == kMember4Index && p.m4 == kNone)
            p.m4 = idx;
    }

    // 2. For each complete (m3, m4) pair, locate the highlight selection block:
    //    %hlIdx = OpBitwiseAnd %uint %m3 %uint_255
    //    %hasHl = OpINotEqual %bool %hlIdx %uint_0
    //    OpSelectionMerge %merge None
    //    OpBranchConditional %hasHl %then %merge
    for (const auto& [comp_id, p] : pairs) {
        if (p.m3 == kNone || p.m4 == kNone) continue;
        const Rec& m3 = recs[p.m3];
        const Rec& m4 = recs[p.m4];
        if (m3.fn != m4.fn) continue;
        const uint32_t fn = m3.fn;

        for (const Rec& band : recs) {
            if (band.fn != fn || band.op != OpBitwiseAnd || band.wc != 5) continue;
            uint32_t mask_id = 0;
            if (w[band.off + 3] == m3.id)
                mask_id = w[band.off + 4];
            else if (w[band.off + 4] == m3.id)
                mask_id = w[band.off + 3];
            else
                continue;
            if (cval_u32(mask_id) != 255u) continue;

            for (const Rec& neq : recs) {
                if (neq.fn != fn || neq.op != OpINotEqual || neq.wc != 5) continue;
                if (!is_bool(w[neq.off + 1])) continue;
                uint32_t zero_id = 0;
                if (w[neq.off + 3] == band.id)
                    zero_id = w[neq.off + 4];
                else if (w[neq.off + 4] == band.id)
                    zero_id = w[neq.off + 3];
                else
                    continue;
                if (cval_u32(zero_id) != 0u) continue;

                const Block& pre = blocks[neq.block];
                if (pre.merge_label == 0 || pre.succ_count != 2) continue;
                // Find the OpBranchConditional terminating `pre`.
                uint32_t then_lbl = 0, merge_lbl = 0;
                for (size_t i = pre.off; i < pre.end_off;) {
                    const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
                    if (op == OpBranchConditional && wc >= 4 && w[i + 1] == neq.id && w[i + 3] == pre.merge_label) {
                        then_lbl = w[i + 2];
                        merge_lbl = w[i + 3];
                    }
                    i += wc;
                }
                if (!then_lbl || !merge_lbl) continue;
                const auto it_then = label_block.find(then_lbl);
                const auto it_merge = label_block.find(merge_lbl);
                if (it_then == label_block.end() || it_merge == label_block.end()) continue;
                const uint32_t then_b = it_then->second;
                const uint32_t merge_b = it_merge->second;
                const Block& then_blk = blocks[then_b];
                const Block& merge_blk = blocks[merge_b];
                // Splitting a loop header would move OpLoopMerge out of the back-edge target block.
                if (merge_blk.has_loop_merge) continue;

                // Locate insertion point in merge_block (immediately after the last OpPhi, skipping intervening
                // OpLine/OpNoLine allowed by SPIR-V 2.16.1 so no OpPhi is ever moved into lbl_merge).
                uint32_t scan = merge_blk.off + 2;  // right past OpLabel
                uint32_t insert_off = scan;
                while (scan < merge_blk.end_off) {
                    const uint32_t op = w[scan] & 0xffffu;
                    const uint32_t wc = w[scan] >> 16;
                    if (op == OpPhi) {
                        scan += wc;
                        insert_off = scan;
                    } else if (op == OpLine || op == OpNoLine) {
                        scan += wc;
                    } else {
                        break;
                    }
                }
                if (insert_off >= merge_blk.end_off) continue;

                // Inside then_block:
                //  - %viewDir = Normalize(%viewVec)
                //  - %negV = OpFNegate(%viewDir)
                //  - OpDot(%shadingNormal, %negV) (or (%negV, %shadingNormal)) where %shadingNormal dominates merge_block
                //  - %hlEmis = OpFAdd(%baseEmissive, %hlScaled) where %hlScaled = OpVectorTimesScalar(_, %uboFloat)
                uint32_t view_vec = 0, view_vec_t = 0, view_dir = 0, neg_v = 0, normal_id = 0, ubo_var = 0;
                uint32_t hl_emis_id = 0, base_emis_id = 0;
                bool ok_then = true;

                for (size_t i = then_blk.off; i < then_blk.end_off;) {
                    const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
                    if (op == OpExtInst && wc == 6 && is_v3f32(w[i + 1]) && w[i + 3] == glsl_ext &&
                        w[i + 4] == kGlslNormalize) {
                        if (view_dir != 0) {
                            ok_then = false;
                            break;
                        }
                        view_vec_t = w[i + 1];
                        view_dir = w[i + 2];
                        view_vec = w[i + 5];
                    } else if (op == OpFNegate && wc == 4 && view_dir != 0 && w[i + 3] == view_dir) {
                        neg_v = w[i + 2];
                    } else if (op == OpDot && wc == 5 && neg_v != 0 && normal_id == 0) {
                        uint32_t cand = 0;
                        if (w[i + 3] == neg_v)
                            cand = w[i + 4];
                        else if (w[i + 4] == neg_v)
                            cand = w[i + 3];
                        if (cand && def_dominates_point(fn, cand, merge_b, insert_off)) normal_id = cand;
                    } else if (op == OpFAdd && wc == 5 && is_v3f32(w[i + 1])) {
                        // Check if one operand is OpVectorTimesScalar(_, OpLoad(OpAccessChain(uboVar, ...)))
                        for (uint32_t side = 0; side < 2; ++side) {
                            const uint32_t scaled_id = w[i + 3 + side];
                            const uint32_t base_id = w[i + 4 - side];
                            const Rec* sc = find(scaled_id);
                            if (!sc || sc->op != OpVectorTimesScalar || sc->wc != 5 || sc->block != then_b) continue;
                            const Rec* intensity_ld = find(w[sc->off + 4]);
                            if (!intensity_ld || intensity_ld->op != OpLoad || intensity_ld->block != then_b) continue;
                            const Rec* ac = find(w[intensity_ld->off + 3]);
                            if (!ac || ac->op != OpAccessChain || ac->wc < 5) continue;
                            const Rec* uv = find(w[ac->off + 3]);
                            if (!uv || uv->op != OpVariable || w[uv->off + 3] != kUniform) continue;
                            hl_emis_id = w[i + 2];
                            base_emis_id = base_id;
                            ubo_var = uv->id;
                        }
                    }
                    i += wc;
                }
                if (!ok_then || !view_vec || !normal_id || !hl_emis_id || !ubo_var) continue;
                if (!def_dominates_point(fn, view_vec, merge_b, insert_off)) continue;
                if (!def_dominates_point(fn, m3.id, merge_b, insert_off) ||
                    !def_dominates_point(fn, m4.id, merge_b, insert_off))
                    continue;

                // Find %emPhi in merge_block: OpPhi %v3float merging (base_emis_id, pre.label) and (hl_emis_id, then_blk.label).
                uint32_t em_phi_rec = kNone;
                for (size_t i = merge_blk.off + 2; i < insert_off;) {
                    const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
                    if (op == OpPhi && wc == 7 && is_v3f32(w[i + 1])) {
                        const bool a = (w[i + 3] == base_emis_id && w[i + 4] == pre.label && w[i + 5] == hl_emis_id &&
                                        w[i + 6] == then_blk.label);
                        const bool b = (w[i + 5] == base_emis_id && w[i + 6] == pre.label && w[i + 3] == hl_emis_id &&
                                        w[i + 4] == then_blk.label);
                        if (a || b) {
                            const auto rit = rec_of.find(w[i + 2]);
                            if (rit != rec_of.end()) em_phi_rec = rit->second;
                        }
                    }
                    i += wc;
                }
                if (em_phi_rec == kNone) continue;

                const uint32_t exposure_id = find_exposure(fn, ubo_var, merge_b, insert_off);
                if (!exposure_id) continue;

                const uint32_t v3f_t = w[recs[em_phi_rec].off + 1];
                const Rec* v3_rec = find(v3f_t);
                const Rec* exp_rec = find(exposure_id);
                if (!v3_rec || v3_rec->op != OpTypeVector || !exp_rec) continue;
                const uint32_t float_t = w[v3_rec->off + 2];
                const uint32_t uint_t = w[m3.off + 1];
                if (w[m4.off + 1] != uint_t || view_vec_t != v3f_t || w[exp_rec->off + 1] != float_t) continue;

                Site s;
                s.fn = fn;
                s.comp_id = comp_id;
                s.inst_var_id = p.inst_var_id;
                s.m3_rec = p.m3;
                s.m4_rec = p.m4;
                s.pre_block = neq.block;
                s.then_block = then_b;
                s.merge_block = merge_b;
                s.em_phi_rec = em_phi_rec;
                s.view_vec_id = view_vec;
                s.normal_id = normal_id;
                s.exposure_id = exposure_id;
                s.bool_t = w[neq.off + 1];
                s.uint_t = uint_t;
                s.float_t = float_t;
                s.v3float_t = v3f_t;
                s.m3_off = p.m3_off;
                s.m4_off = p.m4_off;
                s.insert_off = insert_off;
                out.push_back(s);
            }
        }
    }
    return out;
}

Verdict done(Info& info, Verdict v, const char* why = "") {
    info.verdict = v;
    std::snprintf(info.why, sizeof info.why, "%s", why);
    return v;
}

}  // namespace

const char* verdict_name(Verdict v) {
    switch (v) {
        case Verdict::not_candidate: return "not_candidate";
        case Verdict::patched: return "patched";
        case Verdict::no_site: return "no_site";
        case Verdict::ambiguous: return "ambiguous";
        case Verdict::reserved_bits: return "reserved_bits";
        case Verdict::malformed: return "malformed";
        case Verdict::refused: return "refused";
    }
    return "?";
}

bool candidate(const uint32_t* w, size_t n) {
    if (!header_ok(w, n)) return false;
    uint32_t entries = 0;
    bool frag_main = false, has_glsl = false, has_stride128 = false;
    // Track up to 8 variables decorated with Location >= 5 (G-buffer outputs 6 targets: Locations 0..5;
    // visibility/shadow/forward model FS shaders output fewer targets and are skipped in the preamble).
    uint32_t loc5_ids[8];
    uint32_t loc5_count = 0;
    bool has_out_loc5 = false;
    for (size_t i = 5; i < n;) {
        const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
        if (wc == 0 || wc > n - i) return false;
        if (op == OpFunction) break;
        if (op == OpEntryPoint) {
            if (++entries > 1) return false;
            frag_main = wc >= 5 && w[i + 1] == kModelFragment && w[i + 3] == kFsMain0 && w[i + 4] == kFsMain1;
            if (!frag_main) return false;
        } else if (op == OpExtInstImport) {
            if (is_glsl_std_450(w, i, wc)) has_glsl = true;
        } else if (op == OpDecorate && wc == 4) {
            if (w[i + 2] == kDecArrayStride && w[i + 3] == kInstanceStride) has_stride128 = true;
            if (w[i + 2] == kDecLocation && w[i + 3] == 5u && loc5_count < 8) loc5_ids[loc5_count++] = w[i + 1];
        } else if (op == OpVariable && wc >= 4 && w[i + 3] == kOutput) {
            for (uint32_t k = 0; k < loc5_count; ++k) {
                if (w[i + 2] == loc5_ids[k]) has_out_loc5 = true;
            }
        }
        i += wc;
    }
    return entries == 1 && frag_main && has_glsl && has_stride128 && has_out_loc5;
}

Verdict patch(const uint32_t* w, size_t n, std::vector<uint32_t>* out, Info* info) {
    Info local;
    Info& I = info ? *info : local;
    I = Info{};
    if (!candidate(w, n)) return done(I, Verdict::not_candidate);

    Analysis a;
    if (!a.run(w, n)) return done(I, Verdict::malformed, "malformed SPIR-V");

    const std::vector<Site> found = a.sites();
    I.sites = uint32_t(found.size());
    if (found.empty()) return done(I, Verdict::no_site, "no G-buffer highlight emissive site");
    if (found.size() > 1) {
        char why[sizeof I.why];
        std::snprintf(why, sizeof why, "%u highlight emissive sites", I.sites);
        return done(I, Verdict::ambiguous, why);
    }

    const Site& s = found[0];
    const Rec& m3 = a.recs[s.m3_rec];
    const Rec& m4 = a.recs[s.m4_rec];
    const Rec& em_phi = a.recs[s.em_phi_rec];
    const Block& merge_blk = a.blocks[s.merge_block];
    const Func& fn = a.funcs[s.fn];

    I.member3_offset = s.m3_off;
    I.member4_offset = s.m4_off;
    I.member3_id = m3.id;
    I.member4_id = m4.id;
    I.em_phi_id = em_phi.id;
    I.exposure_id = s.exposure_id;

    if (!a.reserved_bits_free(s.fn, s.comp_id, s.inst_var_id, m3, m4))
        return done(I, Verdict::reserved_bits, "the game reads reserved RenderInstanceData glow bits");

    // Ensure em_phi has no SSA value uses before insert_off in its function.
    for (size_t i = fn.begin; i < s.insert_off;) {
        const uint32_t wc = w[i] >> 16, op = w[i] & 0xffffu;
        bool early_use = false;
        for_each_ssa_use_slot(op, wc, [&](uint32_t k) {
            if (w[i + k] == em_phi.id) early_use = true;
        });
        if (early_use) return done(I, Verdict::refused, "emissive phi used before insertion point");
        i += wc;
    }

    // Allocate 57 fresh IDs starting at a.bound.
    uint32_t next_id = a.bound;
    const uint32_t cu0 = next_id++;
    const uint32_t cu1 = next_id++;
    const uint32_t cu8 = next_id++;
    const uint32_t cu13 = next_id++;
    const uint32_t cu19 = next_id++;
    const uint32_t cu31 = next_id++;
    const uint32_t cu63 = next_id++;
    const uint32_t cu127 = next_id++;
    const uint32_t cf0 = next_id++;
    const uint32_t cf1 = next_id++;
    const uint32_t cf_inv31 = next_id++;
    const uint32_t cf_inv63 = next_id++;
    const uint32_t cf_inv127 = next_id++;
    const uint32_t cf16 = next_id++;
    const uint32_t cf035 = next_id++;
    const uint32_t cf065 = next_id++;
    const uint32_t cf_eps = next_id++;

    const uint32_t g_shr = next_id++;
    const uint32_t g_bits = next_id++;
    const uint32_t g_on = next_id++;
    const uint32_t lbl_then = next_id++;
    const uint32_t lbl_merge = next_id++;

    const uint32_t b_shr = next_id++;
    const uint32_t b_u = next_id++;
    const uint32_t b_f = next_id++;
    const uint32_t b_srgb = next_id++;
    const uint32_t g_shr2 = next_id++;
    const uint32_t g_u = next_id++;
    const uint32_t g_f = next_id++;
    const uint32_t g_srgb = next_id++;
    const uint32_t r_shr = next_id++;
    const uint32_t r_u = next_id++;
    const uint32_t r_f = next_id++;
    const uint32_t r_srgb = next_id++;
    const uint32_t col_s = next_id++;
    const uint32_t col_lin = next_id++;

    const uint32_t int_f = next_id++;
    const uint32_t int_t = next_id++;
    const uint32_t int_t2 = next_id++;
    const uint32_t hdr = next_id++;

    const uint32_t vdot = next_id++;
    const uint32_t vdot_s = next_id++;
    const uint32_t invlen = next_id++;
    const uint32_t vdir = next_id++;
    const uint32_t ndotv = next_id++;
    const uint32_t absnv = next_id++;
    const uint32_t clnv = next_id++;
    const uint32_t rim = next_id++;
    const uint32_t rim2 = next_id++;
    const uint32_t w_rim = next_id++;
    const uint32_t weight = next_id++;
    const uint32_t scale0 = next_id++;
    const uint32_t exp_pos = next_id++;
    const uint32_t scale = next_id++;
    const uint32_t glow = next_id++;
    const uint32_t em_add = next_id++;
    const uint32_t em_final = next_id++;

    if (next_id - a.bound != kNewIds) return done(I, Verdict::refused, "id budget mismatch");

    const uint32_t constants[] = {
        inst(4, OpConstant), s.uint_t,  cu0,       0u,
        inst(4, OpConstant), s.uint_t,  cu1,       kMember4GlowShift,
        inst(4, OpConstant), s.uint_t,  cu8,       kMember3GlowShift,
        inst(4, OpConstant), s.uint_t,  cu13,      kMember3GlowShift + 5u,
        inst(4, OpConstant), s.uint_t,  cu19,      kMember3GlowShift + 11u,
        inst(4, OpConstant), s.uint_t,  cu31,      31u,
        inst(4, OpConstant), s.uint_t,  cu63,      63u,
        inst(4, OpConstant), s.uint_t,  cu127,     kMember4GlowMax,
        inst(4, OpConstant), s.float_t, cf0,       f32_bits(0.0f),
        inst(4, OpConstant), s.float_t, cf1,       f32_bits(1.0f),
        inst(4, OpConstant), s.float_t, cf_inv31,  f32_bits(1.0f / 31.0f),
        inst(4, OpConstant), s.float_t, cf_inv63,  f32_bits(1.0f / 63.0f),
        inst(4, OpConstant), s.float_t, cf_inv127, f32_bits(1.0f / float(kMember4GlowMax)),
        inst(4, OpConstant), s.float_t, cf16,      f32_bits(kMaxHdrIntensity),
        inst(4, OpConstant), s.float_t, cf035,     f32_bits(0.35f),
        inst(4, OpConstant), s.float_t, cf065,     f32_bits(0.65f),
        inst(4, OpConstant), s.float_t, cf_eps,    f32_bits(1e-12f),
    };

    const uint32_t body[] = {
        // Test intensity bits (member4 bits 1..7)
        inst(5, OpShiftRightLogical), s.uint_t, g_shr, m4.id, cu1,
        inst(5, OpBitwiseAnd), s.uint_t, g_bits, g_shr, cu127,
        inst(5, OpINotEqual), s.bool_t, g_on, g_bits, cu0,
        inst(3, OpSelectionMerge), lbl_merge, 0u,
        inst(4, OpBranchConditional), g_on, lbl_then, lbl_merge,

        inst(2, OpLabel), lbl_then,
        // Unpack RGB565 from member3 bits 8..23 (B5=8..12, G6=13..18, R5=19..23) -> sRGB -> linear (gamma 2.0)
        inst(5, OpShiftRightLogical), s.uint_t, b_shr, m3.id, cu8,
        inst(5, OpBitwiseAnd), s.uint_t, b_u, b_shr, cu31,
        inst(4, OpConvertUToF), s.float_t, b_f, b_u,
        inst(5, OpFMul), s.float_t, b_srgb, b_f, cf_inv31,
        inst(5, OpShiftRightLogical), s.uint_t, g_shr2, m3.id, cu13,
        inst(5, OpBitwiseAnd), s.uint_t, g_u, g_shr2, cu63,
        inst(4, OpConvertUToF), s.float_t, g_f, g_u,
        inst(5, OpFMul), s.float_t, g_srgb, g_f, cf_inv63,
        inst(5, OpShiftRightLogical), s.uint_t, r_shr, m3.id, cu19,
        inst(5, OpBitwiseAnd), s.uint_t, r_u, r_shr, cu31,
        inst(4, OpConvertUToF), s.float_t, r_f, r_u,
        inst(5, OpFMul), s.float_t, r_srgb, r_f, cf_inv31,
        inst(6, OpCompositeConstruct), s.v3float_t, col_s, r_srgb, g_srgb, b_srgb,
        inst(5, OpFMul), s.v3float_t, col_lin, col_s, col_s,

        // Nonlinear HDR intensity: (g_bits / 127.0)^2 * 16.0
        inst(4, OpConvertUToF), s.float_t, int_f, g_bits,
        inst(5, OpFMul), s.float_t, int_t, int_f, cf_inv127,
        inst(5, OpFMul), s.float_t, int_t2, int_t, int_t,
        inst(5, OpFMul), s.float_t, hdr, int_t2, cf16,

        // NaN-safe Fresnel core + silhouette rim:
        //   vdir = V * inversesqrt(NMax(dot(V, V), 1e-12))
        //   weight = 0.35 + 0.65 * (1 - NClamp(|dot(N, vdir)|, 0, 1))^2
        inst(5, OpDot), s.float_t, vdot, s.view_vec_id, s.view_vec_id,
        inst(7, OpExtInst), s.float_t, vdot_s, a.glsl_ext, kGlslNMax, vdot, cf_eps,
        inst(6, OpExtInst), s.float_t, invlen, a.glsl_ext, kGlslInverseSqrt, vdot_s,
        inst(5, OpVectorTimesScalar), s.v3float_t, vdir, s.view_vec_id, invlen,
        inst(5, OpDot), s.float_t, ndotv, s.normal_id, vdir,
        inst(6, OpExtInst), s.float_t, absnv, a.glsl_ext, kGlslFAbs, ndotv,
        inst(8, OpExtInst), s.float_t, clnv, a.glsl_ext, kGlslNClamp, absnv, cf0, cf1,
        inst(5, OpFSub), s.float_t, rim, cf1, clnv,
        inst(5, OpFMul), s.float_t, rim2, rim, rim,
        inst(5, OpFMul), s.float_t, w_rim, rim2, cf065,
        inst(5, OpFAdd), s.float_t, weight, cf035, w_rim,
        inst(5, OpFMul), s.float_t, scale0, hdr, weight,
        inst(7, OpExtInst), s.float_t, exp_pos, a.glsl_ext, kGlslNMax, s.exposure_id, cf0,
        inst(5, OpFMul), s.float_t, scale, scale0, exp_pos,
        inst(5, OpVectorTimesScalar), s.v3float_t, glow, col_lin, scale,
        inst(5, OpFAdd), s.v3float_t, em_add, em_phi.id, glow,
        inst(2, OpBranch), lbl_merge,

        inst(2, OpLabel), lbl_merge,
        inst(7, OpPhi), s.v3float_t, em_final, em_phi.id, merge_blk.label, em_add, lbl_then,
    };

    const size_t const_words = std::size(constants);
    const size_t body_words = std::size(body);

    std::vector<uint32_t> result;
    result.reserve(n + const_words + body_words);
    result.insert(result.end(), w, w + a.first_function);
    result.insert(result.end(), std::begin(constants), std::end(constants));
    result.insert(result.end(), w + a.first_function, w + s.insert_off);
    result.insert(result.end(), std::begin(body), std::end(body));
    result.insert(result.end(), w + s.insert_off, w + n);
    result[3] = next_id;

    // Rewrite references in the target function:
    //  1) In the original tail [s.insert_off + const_words + body_words, fn.end + const_words + body_words):
    //     replace any SSA value-use operand == em_phi.id with em_final (never touching literal operands!).
    //  2) In ANY OpPhi in the function (other than our inserted em_final):
    //     replace any incoming block label operand == merge_blk.label with lbl_merge, because the tail of merge_blk
    //     (and its terminating branch) now lives in lbl_merge.
    const size_t fn_begin_out = fn.begin + const_words;
    const size_t merge_phis_end_out = s.insert_off + const_words;
    const size_t tail_begin_out = s.insert_off + const_words + body_words;
    const size_t fn_end_out = fn.end + const_words + body_words;

    for (size_t i = fn_begin_out; i < fn_end_out;) {
        const uint32_t wc = result[i] >> 16;
        const uint32_t op = result[i] & 0xffffu;
        if (i >= merge_phis_end_out && i < tail_begin_out) {
            // Inside our inserted block — do not touch!
            i += wc;
            continue;
        }
        if (op == OpPhi && wc >= 5 && (wc & 1u) != 0) {
            // Rewrite incoming block labels (slots 4, 6, 8, ...).
            for (uint32_t k = 4; k < wc; k += 2) {
                if (result[i + k] == merge_blk.label) result[i + k] = lbl_merge;
            }
        }
        if (i >= tail_begin_out) {
            for_each_ssa_use_slot(op, wc, [&](uint32_t k) {
                if (result[i + k] == em_phi.id) result[i + k] = em_final;
            });
        }
        i += wc;
    }

    // Post-check: the rewritten module parses cleanly with valid blocks, labels, and bound.
    Analysis verify;
    if (!verify.run(result.data(), result.size(), kMaxId))
        return done(I, Verdict::refused, "post-check failed");

    if (out) *out = std::move(result);
    return done(I, Verdict::patched);
}

}  // namespace kui::mesh_glow
