// SPDX-License-Identifier: MIT
// SPIR-V instruction facts shared by kiln.ui's shader matchers (mesh_glow_patch.cpp, overlay_patch.cpp).
#pragma once
#include <cstdint>

namespace kui::spirv {
namespace op_use {
enum : uint32_t {
    OpNop = 0,
    OpLine = 8,
    OpExtInst = 12,
    OpFunction = 54,
    OpFunctionParameter = 55,
    OpFunctionEnd = 56,
    OpVariable = 59,
    OpLoad = 61,
    OpStore = 62,
    OpCopyMemory = 63,
    OpCopyMemorySized = 64,
    OpArrayLength = 68,
    OpVectorShuffle = 79,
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
}  // namespace op_use

// Visits every operand word offset k in [1, wc) of a function-body instruction that holds an SSA value-use ID
// (never result type, result ID, literal operands, or OpPhi incoming block labels).
template <typename Fn>
void for_each_ssa_use_slot(uint32_t op, uint32_t wc, Fn&& fn) {
    using namespace op_use;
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

}  // namespace kui::spirv
