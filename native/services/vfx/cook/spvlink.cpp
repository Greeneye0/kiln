// SPDX-License-Identifier: MIT
// A mod's particle hooks, linked into Kiln's sprite (docs/kiln/modding/shaders.md, "How it is kept safe").
//
// The mod ships a *hook module*: SPIR-V built from kiln_hooks.hlsl + kiln_hooks_main.hlsl, with functions kiln_hook_spawn, kiln_hook_update and
// kiln_hook_draw that take KilnSprite / KilnContext / KilnLook by pointer. The bytes are untrusted (a mod can hand-write any SPIR-V), so
// nothing here trusts names, stamps or the compiler. Safety comes from what the module can express at all:
//
//  1. Memory. The hook module may declare no buffer, image, push constant, input or workgroup variable: every pointer type in it is
//     Function or Private (per-invocation memory). Its ids are renumbered into a fresh range and only its own ids are mapped, so hook
//     code can't name one of Kiln's variables; types are shared only where they are structurally identical. Pointers come only from
//     variables, parameters and access chains (no pointer phis, selects, undefs or casts); loads, stores, calls and access chains are
//     type-checked. Every dynamic array/vector index is clamped (UMin len-1) and every constant one checked, so no access leaves the object.
//     The values a hook hands back are checked by Kiln's wrapper (kSanitizeSprite, kSanitizeLook) before Kiln writes anything.
//  2. Time. No recursion (the call graph must be acyclic). Every cycle of every function's CFG must pass through a loop header (every DFS
//     back edge targets a block with OpLoopMerge); each header increments one shared per-invocation counter and, past the cap, branches
//     to its merge (the resulting graph must be acyclic). The counter is reset by Kiln's trampoline before each hook call, and the cap is the budget over the
//     hook's straight-line cost (including inserted clamps and counter operations, with callees counted at every call site), so a hook call runs at most about
//     2 x kHookBudget instructions whatever its loops say.
//  3. Shape. An allowlist of opcodes (arithmetic, logic, composites, structured control flow, GLSL.std.450 without pointer or
//     interpolation forms) and of capabilities (Shader). No barriers, atomics, images, derivatives, group operations, OpKill or extensions.
//     Sizes are bounded: the module, its id bound, the local and private memory, array lengths.
//
// What it does not do: full SPIR-V validation (an invalid module can make the driver's compiler fail when
// the pipeline is created: a crash of the game, which a mod's C# can cause anyway). kiln-vfxcook shader build also runs spirv-val on the
// linked result when it is installed.
#include <algorithm>
#include <cstring>
#include <functional>
#include <map>
#include <set>
#include <unordered_map>

#include "../shaders/kiln_vfx_params.h"
#include "vfxcook.h"

#if defined(__clang__)
#pragma clang diagnostic ignored "-Wc23-extensions"
#endif

namespace kvb {
namespace {

const uint8_t kHooked[] = {
#embed "../shaders/build/kiln_sprite_hooked.spv"
};

using Words = std::vector<uint32_t>;

// Opcodes
enum : uint32_t {
    OpNop = 0, OpUndef = 1, OpSourceContinued = 2, OpSource = 3, OpSourceExtension = 4, OpName = 5, OpMemberName = 6, OpString = 7, OpLine = 8,
    OpExtension = 10, OpExtInstImport = 11, OpExtInst = 12, OpMemoryModel = 14, OpEntryPoint = 15, OpExecutionMode = 16, OpCapability = 17,
    OpTypeVoid = 19, OpTypeBool = 20, OpTypeInt = 21, OpTypeFloat = 22, OpTypeVector = 23, OpTypeMatrix = 24, OpTypeArray = 28,
    OpTypeRuntimeArray = 29, OpTypeStruct = 30, OpTypePointer = 32, OpTypeFunction = 33, OpConstantTrue = 41, OpConstantFalse = 42, OpConstant = 43,
    OpConstantComposite = 44, OpConstantNull = 46, OpFunction = 54, OpFunctionParameter = 55, OpFunctionEnd = 56, OpFunctionCall = 57,
    OpVariable = 59, OpLoad = 61, OpStore = 62, OpAccessChain = 65, OpInBoundsAccessChain = 66, OpDecorate = 71, OpMemberDecorate = 72,
    OpDecorationGroup = 73, OpGroupDecorate = 74, OpGroupMemberDecorate = 75, OpVectorExtractDynamic = 77, OpVectorInsertDynamic = 78,
    OpVectorShuffle = 79, OpCompositeConstruct = 80, OpCompositeExtract = 81, OpCompositeInsert = 82, OpCopyObject = 83, OpTranspose = 84,
    OpConvertFToU = 109, OpFConvert = 115, OpQuantizeToF16 = 116, OpBitcast = 124, OpSNegate = 126, OpDot = 148, OpAny = 154, OpIsInf = 157,
    OpLogicalEqual = 164, OpSelect = 169, OpIEqual = 170, OpFUnordGreaterThanEqual = 191, OpShiftRightLogical = 194, OpBitCount = 205,
    OpPhi = 245, OpLoopMerge = 246, OpSelectionMerge = 247, OpLabel = 248, OpBranch = 249, OpBranchConditional = 250, OpSwitch = 251,
    OpReturn = 253, OpReturnValue = 254, OpUnreachable = 255, OpNoLine = 317, OpModuleProcessed = 330, OpExecutionModeId = 331,
    OpDecorateId = 332, OpDecorateString = 5632, OpMemberDecorateString = 5633,
};
constexpr uint32_t kFunction = 7, kPrivate = 6;  // storage classes
constexpr uint32_t kGlslUMin = 38;

// Limits on the untrusted module.
constexpr size_t kMaxHookBytes = 256 * 1024;
constexpr uint32_t kMaxHookBound = 1u << 20;
constexpr uint32_t kMaxArrayLength = 4096;
constexpr uint64_t kMaxTypeBytes = 16 * 1024;
constexpr uint64_t kMaxFunctionLocals = 16 * 1024;  // bytes of Function variables in one function
constexpr uint64_t kMaxPrivates = 4 * 1024;         // bytes of Private variables in the module
constexpr uint32_t kMaxStructMembers = 64;
constexpr uint32_t kMaxFunctionParams = 16;
constexpr uint32_t kMaxCallDepth = 64;

std::string text_of(const uint32_t* w, size_t words) {
    const char* s = reinterpret_cast<const char*>(w);
    return std::string(s, strnlen(s, words * 4));
}
// Text from the module, safe for a log line or JSON: printable ASCII, at most 64 characters.
std::string printable(std::string s) {
    if (s.size() > 64) s.resize(64);
    for (char& c : s)
        if (c < 0x20 || c > 0x7e) c = '?';
    return s;
}
bool terminated(const uint32_t* w, size_t words) { return strnlen(reinterpret_cast<const char*>(w), words * 4) < words * 4; }

bool is_terminator(uint32_t op) {
    // OpKill (252) and OpTerminateInvocation (4416) end blocks of the game's fragment shaders (the graft reads them); a hook module has neither
    return op == OpBranch || op == OpBranchConditional || op == OpSwitch || op == OpReturn || op == OpReturnValue || op == OpUnreachable || op == 252 ||
           op == 4416;
}

// The module head's instructions other than OpEntryPoint: capabilities, extensions, imports, the memory model, execution modes and the
// debug and annotation instructions. A module's copy (link, graft) keeps them as they are; the strict parse checks them by hand.
bool is_head_op(uint32_t op) {
    return op == OpCapability || op == OpExtension || op == OpExtInstImport || op == OpMemoryModel || op == OpExecutionMode || op == OpExecutionModeId ||
           op == OpString || op == OpSource || op == OpSourceContinued || op == OpSourceExtension || op == OpName || op == OpMemberName ||
           op == OpModuleProcessed || op == OpDecorate || op == OpMemberDecorate || op == OpDecorateId || op == OpDecorateString ||
           op == OpMemberDecorateString || op == OpDecorationGroup || op == OpGroupDecorate || op == OpGroupMemberDecorate;
}

// What the operands of an instruction are. T: a type id, V: a value id, L: a label, F: a function, X: an ext inst set, S: a string, R: the
// result id, l: a literal. Built per instruction by layout(); "" = this opcode isn't allowed in a hook module.
struct Layout {
    std::string kinds;  // one per word after the opcode word
};

bool value_op_generic(uint32_t op) {
    // type, result, then value ids only
    if (op == OpCopyObject || op == OpTranspose || op == OpCompositeConstruct || op == OpVectorExtractDynamic || op == OpVectorInsertDynamic) return true;
    if (op >= OpConvertFToU && op <= OpQuantizeToF16) return true;  // ConvertFToU..QuantizeToF16 (109..116)
    if (op == OpBitcast) return true;
    if (op >= OpSNegate && op <= OpDot) return true;  // 126..148
    if (op >= OpAny && op <= OpIsInf) return true;    // 154..157
    if (op >= OpLogicalEqual && op <= OpFUnordGreaterThanEqual) return true;  // 164..191
    if (op >= OpShiftRightLogical && op <= OpBitCount) return true;           // 194..205
    return false;
}

// Value operands of the generic opcodes; 0 = not allowed.
int value_op_arity(uint32_t op) {
    switch (op) {
        case 83: case 84: return 1;                       // CopyObject, Transpose
        case 77: return 2;                                // VectorExtractDynamic
        case 78: return 3;                                // VectorInsertDynamic
        case 124: return 1;                               // Bitcast
        case 126: case 127: return 1;                     // SNegate, FNegate
        case 149: case 150: case 151: case 152: return 0; // carries and extended multiplies: struct results, not used
        case 168: case 200: case 204: case 205: return 1; // LogicalNot, Not, BitReverse, BitCount
        case 169: return 3;                               // Select
        case 201: return 4;                               // BitFieldInsert
        case 202: case 203: return 3;                     // BitField[SU]Extract
        default: break;
    }
    if (op >= 109 && op <= 116) return 1;                 // conversions, QuantizeToF16
    if (op >= 154 && op <= 157) return 1;                 // Any, All, IsNan, IsInf
    if (op >= 128 && op <= 148) return 2;                 // arithmetic, products, Dot
    if (op >= 164 && op <= 167) return 2;                 // logical binary
    if (op >= 170 && op <= 191) return 2;                 // comparisons
    if (op >= 194 && op <= 199) return 2;                 // shifts and bitwise
    return 0;
}

// Fills the operand kinds of one instruction (w[0] is the opcode word). Returns "" or why not.
std::string layout(const uint32_t* w, uint32_t wc, bool in_function, std::string* k) {
    const uint32_t op = w[0] & 0xffff;
    const uint32_t n = wc - 1;  // operand words
    auto fixed = [&](const char* s) -> std::string {
        if (std::strlen(s) != n) return "a malformed instruction (opcode " + std::to_string(op) + ")";
        *k = s;
        return "";
    };
    auto at_least = [&](const char* head, char rest, uint32_t min_rest = 0) -> std::string {
        const size_t h = std::strlen(head);
        if (n < h + min_rest) return "a malformed instruction (opcode " + std::to_string(op) + ")";
        *k = head;
        k->append(n - h, rest);
        return "";
    };
    if (in_function && value_op_generic(op)) {
        if (op == OpCompositeConstruct) return at_least("TR", 'V', 1);
        const int arity = value_op_arity(op);
        if (arity <= 0) return "opcode " + std::to_string(op) + " inside a function is outside what a hook module may use";
        if (n != static_cast<uint32_t>(2 + arity)) return "a malformed instruction (opcode " + std::to_string(op) + ")";
        *k = "TR";
        k->append(static_cast<size_t>(arity), 'V');
        return "";
    }
    switch (op) {
        case OpNop: return fixed("");
        case OpLine: return fixed("Sll");
        case OpNoLine: return fixed("");
        case OpUndef: return fixed("TR");
        case OpExtInst:
            if (!in_function) break;
            return at_least("TRXl", 'V');
        case OpFunctionCall:
            if (!in_function) break;
            return at_least("TRF", 'V');
        case OpVariable:
            if (n == 3) return fixed("TRl");
            return fixed("TRlV");
        case OpLoad:
            if (!in_function) break;
            if (n == 3) return fixed("TRV");
            if (n == 4 && (w[4] & ~1u) == 0) return fixed("TRVl");          // None / Volatile
            if (n == 5 && (w[4] & ~1u) == 2) return fixed("TRVll");         // Aligned (+ Volatile)
            return "a load with memory operands a hook module doesn't use";
        case OpStore:
            if (!in_function) break;
            if (n == 2) return fixed("VV");
            if (n == 3 && (w[3] & ~1u) == 0) return fixed("VVl");
            if (n == 4 && (w[3] & ~1u) == 2) return fixed("VVll");
            return "a store with memory operands a hook module doesn't use";
        case OpAccessChain:
        case OpInBoundsAccessChain:
            if (!in_function) break;
            return at_least("TRV", 'V');
        case OpVectorShuffle:
            if (!in_function) break;
            return at_least("TRVV", 'l');
        case OpCompositeExtract:
            if (!in_function) break;
            return at_least("TRV", 'l', 1);
        case OpCompositeInsert:
            if (!in_function) break;
            return at_least("TRVV", 'l', 1);
        case OpPhi:
            if (!in_function || n < 4 || n % 2) break;
            *k = "TR";
            for (uint32_t i = 2; i < n; i += 2) *k += "VL";
            return "";
        case OpLoopMerge:
            if (!in_function) break;
            if (n != 3 || (w[3] & ~3u) != 0) return "a loop merge with loop controls a hook module doesn't use";
            return fixed("LLl");
        case OpSelectionMerge:
            if (!in_function) break;
            if (n != 2 || (w[2] & ~3u) != 0) return "a selection merge with controls a hook module doesn't use";
            return fixed("Ll");
        case OpLabel: return in_function ? fixed("R") : "a label outside a function";
        case OpBranch: return in_function ? fixed("L") : "a branch outside a function";
        case OpBranchConditional:
            if (!in_function) break;
            if (n == 3) return fixed("VLL");
            if (n == 5) return fixed("VLLll");
            return "a malformed conditional branch";
        case OpSwitch:
            if (!in_function || n < 2 || n % 2) break;
            *k = "VL";
            for (uint32_t i = 2; i < n; i += 2) *k += "lL";
            return "";
        case OpReturn: return in_function ? fixed("") : "a return outside a function";
        case OpReturnValue: return in_function ? fixed("V") : "a return outside a function";
        case OpUnreachable: return in_function ? fixed("") : "unreachable outside a function";
        // global section
        case OpTypeVoid: case OpTypeBool: return in_function ? std::string("a type or constant declared inside a function") : fixed("R");
        case OpTypeInt: return in_function ? std::string("a type or constant declared inside a function") : fixed("Rll");
        case OpTypeFloat: return in_function ? std::string("a type or constant declared inside a function") : fixed("Rl");
        case OpTypeVector: case OpTypeMatrix: return in_function ? std::string("a type or constant declared inside a function") : fixed("RTl");
        case OpTypeArray: return in_function ? std::string("a type or constant declared inside a function") : fixed("RTV");
        case OpTypeStruct: return in_function ? std::string("a type or constant declared inside a function") : at_least("R", 'T');
        case OpTypePointer: return in_function ? std::string("a type or constant declared inside a function") : fixed("RlT");
        case OpTypeFunction: return in_function ? std::string("a type or constant declared inside a function") : at_least("RT", 'T');
        case OpConstantTrue: case OpConstantFalse: case OpConstantNull: return in_function ? std::string("a type or constant declared inside a function") : fixed("TR");
        case OpConstant: return in_function ? std::string("a type or constant declared inside a function") : fixed("TRl");
        case OpConstantComposite: return in_function ? std::string("a type or constant declared inside a function") : at_least("TR", 'V', 1);
        default: break;
    }
    return "opcode " + std::to_string(op) + (in_function ? " inside a function" : " in the global section") + " is outside what a hook module may use";
}

struct Type {
    uint32_t op = 0;
    std::vector<uint32_t> w;  // operand words after the result id
};

struct Inst {
    uint32_t at = 0, wc = 0;  // word index in the module, word count
    std::string kinds;
};

struct Block {
    uint32_t label = 0;
    std::vector<Inst> body;  // after the label, the merge and terminator included
    std::vector<uint32_t> succ;
    bool header = false;  // has OpLoopMerge
};

struct Function {
    uint32_t id = 0, type = 0, ret = 0, control = 0;
    Inst def;
    std::vector<Inst> params;
    std::vector<Block> blocks;
    std::set<uint32_t> callees;
    uint64_t own = 0;  // instructions
    uint64_t locals = 0;  // bytes in this frame; check_calls also bounds the largest live call stack
};

enum class Kind : uint8_t { None, Type, Value, Label, Function, ExtSet, String };
enum class Parse { Structure, Hook, SurfaceProbe, GridFragment };
std::string fs_layout(const uint32_t* w, uint32_t wc, std::string* k);
constexpr uint32_t kInput = 1, kOutput = 3, kStorageBuffer = 12;

class SpvModule {
public:
    const uint32_t* w = nullptr;
    size_t n = 0;
    uint32_t version = 0, bound = 0;
    std::vector<Inst> caps, imports, entries, debug, annotations, globals;
    Inst memory_model;
    std::vector<Function> funcs;
    std::unordered_map<uint32_t, Kind> kind;
    std::unordered_map<uint32_t, Type> types;
    std::unordered_map<uint32_t, uint32_t> type_of;   // value id -> type id
    std::unordered_map<uint32_t, uint32_t> constant;  // OpConstant of a 32-bit int -> its value
    std::unordered_map<uint32_t, std::string> names;
    // Where a function-local id is defined: its function, block (-1: a parameter) and place in the block.
    struct Loc {
        uint32_t fn = 0;
        int32_t block = -1;
        uint32_t pos = 0;
    };
    std::unordered_map<uint32_t, Loc> loc;
    std::unordered_map<uint32_t, size_t> func_index;
    uint32_t glsl = 0;

    uint32_t word(const Inst& i, uint32_t k) const { return w[i.at + k]; }
    uint32_t op(const Inst& i) const { return w[i.at] & 0xffff; }

    // Intermediates need only their structure. Check every operand in hook inputs and again in both final outputs.
    std::string parse(const uint32_t* words, size_t count, Parse mode = Parse::Structure) {
        const bool strict = mode != Parse::Structure;
        const bool linked = mode == Parse::SurfaceProbe || mode == Parse::GridFragment;
        w = words;
        n = count;
        if (n < 5 || w[0] != 0x07230203u) return "not SPIR-V";
        version = w[1];
        bound = w[3];
        if (version < 0x00010000u || version > 0x00010500u || (version & 0xffu)) return "SPIR-V version outside 1.0..1.5";
        const uint32_t max_bound = linked ? kMaxSurfaceIdBound : kMaxHookBound;
        if (strict && (bound == 0 || bound > max_bound)) return "an id bound outside 1.." + std::to_string(max_bound);
        if (w[4] != 0) return "a nonzero schema word";
        int section = 0;  // 0 caps .. 9 functions
        Function* f = nullptr;
        Block* b = nullptr;
        bool in_params = false, may_declare = false;
        for (size_t i = 5; i < n;) {
            const uint32_t op = w[i] & 0xffff, wc = w[i] >> 16;
            if (wc == 0 || i + wc > n) return "a broken instruction";
            Inst in{static_cast<uint32_t>(i), wc, {}};
            const bool in_function = f != nullptr;
            if (strict) {
                std::string why;
                // headers and debug/annotation instructions are checked below by hand
                const bool special = is_head_op(op) || op == OpEntryPoint || op == OpFunction || op == OpFunctionParameter || op == OpFunctionEnd;
                if (!special) {
                    if (linked && !in_function && op == OpTypeRuntimeArray && wc == 3) in.kinds = "RT";
                    else if (mode == Parse::GridFragment && in_function) why = fs_layout(w + i, wc, &in.kinds);
                    else why = layout(w + i, wc, in_function, &in.kinds);
                    if (!why.empty()) return why;
                }
            }
            auto define = [&](uint32_t id, Kind k) -> std::string {
                if (id == 0 || id >= bound) return "id " + std::to_string(id) + " outside the bound";
                if (kind.count(id)) return "id " + std::to_string(id) + " defined twice";
                kind[id] = k;
                return "";
            };
            auto order = [&](int s) -> std::string {
                if (s < section) return "instructions out of the order SPIR-V requires (opcode " + std::to_string(op) + ")";
                section = s;
                return "";
            };
            std::string why;
            switch (op) {
                case OpCapability:
                    if ((why = order(0)).size()) return why;
                    if (wc != 2) return "a broken capability instruction";
                    caps.push_back(in);
                    break;
                case OpExtension:
                    if ((why = order(1)).size()) return why;
                    if (mode == Parse::Hook) return "an extension (" + printable(text_of(w + i + 1, wc - 1)) + "): a hook module uses none";
                    break;
                case OpExtInstImport:
                    if ((why = order(2)).size()) return why;
                    if (wc < 3 || !terminated(w + i + 2, wc - 2)) return "a broken import";
                    if (text_of(w + i + 2, wc - 2) != "GLSL.std.450") return "an instruction set import other than GLSL.std.450";
                    if ((why = define(w[i + 1], Kind::ExtSet)).size()) return why;
                    if (glsl) return "GLSL.std.450 imported twice";
                    glsl = w[i + 1];
                    imports.push_back(in);
                    break;
                case OpMemoryModel:
                    if ((why = order(3)).size()) return why;
                    if (wc != 3 || w[i + 1] != 0 || w[i + 2] != 1) return "a memory model other than Logical GLSL450";
                    memory_model = in;
                    section = 4;
                    break;
                case OpEntryPoint:
                    if ((why = order(4)).size()) return why;
                    entries.push_back(in);
                    break;
                case OpExecutionMode:
                case OpExecutionModeId:
                    if ((why = order(5)).size()) return why;
                    break;
                case OpString:
                    if ((why = order(6)).size()) return why;
                    if (wc < 3) return "a broken string";
                    if ((why = define(w[i + 1], Kind::String)).size()) return why;
                    debug.push_back(in);
                    break;
                case OpSource: case OpSourceContinued: case OpSourceExtension: case OpModuleProcessed:
                    if ((why = order(6)).size()) return why;
                    debug.push_back(in);
                    break;
                case OpName: case OpMemberName:
                    if ((why = order(7)).size()) return why;
                    if (op == OpName && wc >= 3) names[w[i + 1]] = text_of(w + i + 2, wc - 2);
                    debug.push_back(in);
                    break;
                case OpDecorate: case OpMemberDecorate: case OpDecorateString: case OpMemberDecorateString: case OpDecorateId:
                case OpDecorationGroup: case OpGroupDecorate: case OpGroupMemberDecorate:
                    if ((why = order(8)).size()) return why;
                    if (strict && (op == OpDecorationGroup || op == OpGroupDecorate || op == OpGroupMemberDecorate))
                        return "decoration groups: a hook module uses none";
                    if (wc < 2) return "a broken decoration";
                    if (op == OpDecorationGroup && (why = define(w[i + 1], Kind::None)).size()) return why;
                    annotations.push_back(in);
                    break;
                case OpFunction: {
                    if ((why = order(9)).size()) return why;
                    if (f) return "a function inside a function";
                    if (wc != 5) return "a broken function";
                    if ((why = define(w[i + 2], Kind::Function)).size()) return why;
                    funcs.push_back(Function{});
                    f = &funcs.back();
                    f->id = w[i + 2];
                    f->ret = w[i + 1];
                    f->control = w[i + 3];
                    f->type = w[i + 4];
                    f->def = in;
                    in_params = true;
                    b = nullptr;
                    break;
                }
                case OpFunctionParameter:
                    if (!f || !in_params) return "a parameter outside a function's head";
                    if (wc != 3) return "a broken parameter";
                    if ((why = define(w[i + 2], Kind::Value)).size()) return why;
                    type_of[w[i + 2]] = w[i + 1];
                    loc[w[i + 2]] = Loc{f->id, -1, 0};
                    f->params.push_back(in);
                    break;
                case OpFunctionEnd:
                    if (!f) return "a function end outside a function";
                    if (f->blocks.empty()) return "a function declaration without a body (imports are not allowed)";
                    if (!b || b->body.empty() || !is_terminator(op_at(b->body.back()))) return "a block without a terminator";
                    f = nullptr;
                    b = nullptr;
                    break;
                default:
                    if (!f) {  // types, constants, global variables, undefs
                        if (op == OpLine || op == OpNoLine || op == OpNop) break;
                        if ((why = order(9)).size()) return why;
                        globals.push_back(in);
                        if (op >= OpTypeVoid && op <= 39 && op != 25 && op != 26 && op != 27) {  // types
                            if (wc < 2) return "a broken type";
                            if ((why = define(w[i + 1], Kind::Type)).size()) return why;
                            Type t;
                            t.op = op;
                            t.w.assign(w + i + 2, w + i + wc);
                            types[w[i + 1]] = std::move(t);
                        } else if (wc >= 3 && (op == OpConstantTrue || op == OpConstantFalse || op == OpConstant || op == OpConstantComposite ||
                                               op == OpConstantNull || op == OpUndef || op == OpVariable || (!strict && op >= OpConstantTrue && op <= 52))) {
                            if ((why = define(w[i + 2], Kind::Value)).size()) return why;
                            type_of[w[i + 2]] = w[i + 1];
                            if (op == OpConstant && wc == 4) constant[w[i + 2]] = w[i + 3];
                        } else if (strict) {
                            return "opcode " + std::to_string(op) + " in the global section is outside what a hook module may use";
                        }
                        break;
                    }
                    in_params = false;
                    if (op == OpLabel) {
                        if (wc != 2) return "a broken label";
                        if (b && (b->body.empty() || !is_terminator(op_at(b->body.back())))) return "a block without a terminator";
                        if ((why = define(w[i + 1], Kind::Label)).size()) return why;
                        f->blocks.push_back(Block{});
                        b = &f->blocks.back();
                        b->label = w[i + 1];
                        may_declare = f->blocks.size() == 1;
                        break;
                    }
                    if (!b) return "an instruction before a function's first label";
                    if (b->body.size() && is_terminator(op_at(b->body.back()))) return "an instruction after a block's terminator";
                    if (op == OpLine || op == OpNoLine || op == OpNop) break;  // dropped
                    if (op == OpVariable) {
                        if (!may_declare) return "a function variable outside the start of the first block";
                    } else {
                        may_declare = false;
                    }
                    if (strict && in.kinds.size() >= 2 && in.kinds[1] == 'R') {
                        if ((why = define(w[i + 2], Kind::Value)).size()) return why;
                        type_of[w[i + 2]] = w[i + 1];
                        loc[w[i + 2]] = Loc{f->id, static_cast<int32_t>(f->blocks.size() - 1), static_cast<uint32_t>(b->body.size())};
                    }
                    if (op == OpLoopMerge) b->header = true;
                    b->body.push_back(in);
                    ++f->own;
                    break;
            }
            i += wc;
        }
        if (f) return "a function without an end";
        for (size_t i = 0; i < funcs.size(); ++i) func_index[funcs[i].id] = i;
        return "";
    }

    uint32_t op_at(const Inst& in) const { return w[in.at] & 0xffff; }
};

// ---- the checks on a hook module ----------------------------------------------------------------------------------------------------

class Verifier {
public:
    explicit Verifier(SpvModule& m, bool linked = false) : m_(m), linked_(linked) {}

    std::string run() {
        std::string why;
        if (linked_) {
            // check_module has already checked the target entry, execution mode, capabilities and extensions.
            if (!m_.memory_model.wc || m_.entries.size() != 1 || !m_.func_index.count(m_.word(m_.entries.front(), 2)))
                return "missing memory model or entry function";
        } else {
            for (const Inst& c : m_.caps)
                if (m_.word(c, 1) != 1) return "capability " + std::to_string(m_.word(c, 1)) + ": a hook module may use only Shader";
            if (m_.caps.empty()) return "no Shader capability";
        }
        if ((why = check_types()).size()) return why;
        if ((why = check_globals()).size()) return why;
        for (Function& f : m_.funcs)
            if ((why = check_function(f)).size()) return m_name(f) + ": " + why;
        if ((why = check_calls()).size()) return why;
        return "";
    }

    uint64_t bytes(uint32_t t) const {
        const auto it = sizes_.find(t);
        return it == sizes_.end() ? 0 : it->second;
    }

private:
    SpvModule& m_;
    const bool linked_;  // only Kiln's assembled probe and fragment, never an input hook
    std::unordered_map<uint32_t, uint64_t> sizes_;

    std::string m_name(const Function& f) const {
        const auto it = m_.names.find(f.id);
        std::string s = it == m_.names.end() ? "function %" + std::to_string(f.id) : it->second;
        if (const size_t p = s.find('('); p != std::string::npos) s.resize(p);
        return printable(s);
    }
    bool is_type(uint32_t id) const { return m_.types.count(id) != 0; }
    const Type* type(uint32_t id) const {
        const auto it = m_.types.find(id);
        return it == m_.types.end() ? nullptr : &it->second;
    }
    bool is_pointer(uint32_t t) const {
        const Type* ty = type(t);
        return ty && ty->op == OpTypePointer;
    }
    uint32_t value_type(uint32_t v) const {
        const auto it = m_.type_of.find(v);
        return it == m_.type_of.end() ? 0 : it->second;
    }

    std::string check_types() {
        // Types are declared before use, so one pass in order computes sizes.
        for (const Inst& g : m_.globals) {
            const uint32_t op = m_.op(g);
            if (!(op >= OpTypeVoid && op <= OpTypeFunction)) continue;
            const uint32_t id = m_.word(g, 1);
            const Type& t = m_.types.at(id);
            auto known = [&](uint32_t x) { return sizes_.count(x) != 0; };
            uint64_t size = 0;
            switch (op) {
                case OpTypeVoid: size = 0; break;
                case OpTypeBool: size = 4; break;
                case OpTypeInt:
                    if (t.w[0] != 32 || t.w[1] > 1) return "an integer type other than 32-bit";
                    size = 4;
                    break;
                case OpTypeFloat:
                    if (t.w[0] != 32) return "a float type other than 32-bit";
                    size = 4;
                    break;
                case OpTypeVector: {
                    const Type* c = type(t.w[0]);
                    if (!c || !known(t.w[0]) || !(c->op == OpTypeBool || c->op == OpTypeInt || c->op == OpTypeFloat) || t.w[1] < 2 || t.w[1] > 4)
                        return "a malformed vector type";
                    size = 4ull * t.w[1];
                    break;
                }
                case OpTypeMatrix: {
                    const Type* c = type(t.w[0]);
                    if (!c || !known(t.w[0]) || c->op != OpTypeVector || type(c->w[0])->op != OpTypeFloat || t.w[1] < 2 || t.w[1] > 4)
                        return "a malformed matrix type";
                    size = sizes_[t.w[0]] * t.w[1];
                    break;
                }
                case OpTypeArray: {
                    const auto len = m_.constant.find(t.w[1]);
                    if (!known(t.w[0]) || sizes_[t.w[0]] == 0 || len == m_.constant.end()) return "an array without a constant length";
                    const Type* lt = type(value_type(t.w[1]));
                    if (!lt || lt->op != OpTypeInt) return "an array length that is not an integer constant";
                    if (len->second == 0 || len->second > kMaxArrayLength) return "an array of " + std::to_string(len->second) + " elements (1.." + std::to_string(kMaxArrayLength) + ")";
                    size = sizes_[t.w[0]] * len->second;
                    break;
                }
                case OpTypeRuntimeArray:
                    if (!linked_ || !known(t.w[0]) || !sizes_[t.w[0]]) return "invalid runtime array element";
                    size = sizes_[t.w[0]];  // one element, only reached through the wrapper's storage buffer
                    break;
                case OpTypeStruct:
                    if (t.w.empty() || t.w.size() > kMaxStructMembers) return "a struct with 1.." + std::to_string(kMaxStructMembers) + " members expected";
                    for (uint32_t mbr : t.w) {
                        if (!known(mbr) || sizes_[mbr] == 0) return "a struct member of an unknown or empty type";
                        size += sizes_[mbr];
                    }
                    break;
                case OpTypePointer: {
                    if (t.w[0] != kFunction && t.w[0] != kPrivate && !(linked_ && interface_storage(t.w[0])))
                        return "a pointer to storage class " + std::to_string(t.w[0]) + ": hook code may only point at its own Function or Private memory";
                    if (!known(t.w[1]) || sizes_[t.w[1]] == 0) return "a pointer to an unknown type";
                    size = 0;
                    break;
                }
                case OpTypeFunction: {
                    if (!known(t.w[0])) return "a function type with an unknown return type";
                    if (is_pointer(t.w[0])) return "a function that returns a pointer";
                    if (!sizes_[t.w[0]] && type(t.w[0])->op != OpTypeVoid) return "a function return that isn't a data type or void";
                    if (t.w.size() - 1 > kMaxFunctionParams) return "a function with more than " + std::to_string(kMaxFunctionParams) + " parameters";
                    for (size_t i = 1; i < t.w.size(); ++i)
                        if (!known(t.w[i]) || (sizes_[t.w[i]] == 0 && !is_pointer(t.w[i]))) return "a function parameter of an unknown type";
                    size = 0;
                    break;
                }
                default: return "a type a hook module may not use";
            }
            if (size > kMaxTypeBytes) return "a type of " + std::to_string(size) + " bytes (at most " + std::to_string(kMaxTypeBytes) + ")";
            sizes_[id] = size;
        }
        return "";
    }

    // Operand kinds against definitions: every id the module names is its own, and of the right sort.
    std::string check_operands(const Inst& in, const Function* f, const std::set<uint32_t>* labels) {
        for (size_t k = 0; k < in.kinds.size(); ++k) {
            const char c = in.kinds[k];
            const uint32_t id = m_.word(in, static_cast<uint32_t>(k + 1));
            if (c == 'l' || c == 'R' || c == 'S') continue;
            const auto it = m_.kind.find(id);
            const Kind kd = it == m_.kind.end() ? Kind::None : it->second;
            switch (c) {
                case 'T': if (kd != Kind::Type) return "an operand that should be a type is not"; break;
                case 'V': {
                    if (kd != Kind::Value) return "an operand that should be a value is not (a type, label or undefined id)";
                    const auto l = m_.loc.find(id);
                    if (l != m_.loc.end() && (!f || l->second.fn != f->id)) return "a value used outside the function that defines it";
                    break;
                }
                case 'F': if (kd != Kind::Function) return "a call to something that is not a function of the module"; break;
                case 'X': if (kd != Kind::ExtSet) return "an extended instruction from an unknown set"; break;
                case 'L':
                    if (kd != Kind::Label || !labels || !labels->count(id)) return "a branch to a label outside this function";
                    break;
                default: return "an operand Kiln can't classify";
            }
        }
        (void)f;
        return "";
    }

    static bool interface_storage(uint32_t sc) { return sc == kInput || sc == kOutput || sc == kStorageBuffer; }

    std::string check_globals() {
        uint64_t privates = 0;
        std::set<uint32_t> seen;  // global ids are used only after they are declared
        for (const Inst& g : m_.globals) {
            std::string why = check_operands(g, nullptr, nullptr);
            if (!why.empty()) return why;
            for (size_t k = 0; k < g.kinds.size(); ++k) {
                const uint32_t id = m_.word(g, static_cast<uint32_t>(k + 1));
                if ((g.kinds[k] == 'T' || g.kinds[k] == 'V') && !seen.count(id)) return "a global that names an id declared after it";
                if (g.kinds[k] == 'R') seen.insert(id);
            }
            const uint32_t op = m_.op(g);
            if (op == OpVariable) {
                const uint32_t pt = m_.word(g, 1);
                const Type* p = type(pt);
                if (linked_ && p && p->op == OpTypePointer && interface_storage(p->w[0]) && p->w[0] == m_.word(g, 3) && g.wc == 4) continue;
                if (!p || p->op != OpTypePointer || p->w[0] != kPrivate || m_.word(g, 3) != kPrivate) return "a global variable that isn't Private";
                if (g.wc == 5) {
                    const uint32_t init = m_.word(g, 4);
                    const auto k = m_.kind.find(init);
                    if (k == m_.kind.end() || value_type(init) != p->w[1] || !is_constant(init)) return "a variable initialiser that isn't a constant of its type";
                }
                privates += bytes(p->w[1]);
            } else if (op == OpUndef || op == OpConstantNull) {
                if (is_pointer(m_.word(g, 1))) return "a null or undefined pointer";
                if (!bytes(m_.word(g, 1))) return "a null or undefined value that isn't a data type";
            } else if (op == OpConstant) {
                const Type* t = type(m_.word(g, 1));
                if (!t || (t->op != OpTypeInt && t->op != OpTypeFloat)) return "a constant of a type other than a 32-bit number";
            } else if (op == OpConstantTrue || op == OpConstantFalse) {
                const Type* t = type(m_.word(g, 1));
                if (!t || t->op != OpTypeBool) return "a boolean constant that isn't a bool";
            } else if (op == OpConstantComposite) {
                const Type* t = type(m_.word(g, 1));
                if (!t || !(t->op == OpTypeVector || t->op == OpTypeMatrix || t->op == OpTypeArray || t->op == OpTypeStruct)) return "a composite constant of a scalar type";
                for (uint32_t k = 3; k < g.wc; ++k)
                    if (!is_constant(m_.word(g, k))) return "a composite constant made of something that isn't a constant";
                if (std::string bad = check_composite(m_.word(g, 1), m_.w + g.at + 3, g.wc - 3); !bad.empty()) return bad;
            }
        }
        // The private-memory bound applies per input hook, before the linker adds its counters and combines hooks.
        if (!linked_ && privates > kMaxPrivates) return "Private variables of " + std::to_string(privates) + " bytes (at most " + std::to_string(kMaxPrivates) + ")";
        return "";
    }

    bool is_constant(uint32_t id) const {
        for (const Inst& g : m_.globals) {
            const uint32_t op = m_.op(g);
            if (op >= OpConstantTrue && op <= OpConstantNull && op != 45 && g.wc >= 3 && m_.word(g, 2) == id) return true;
            if (op == OpUndef && m_.word(g, 2) == id) return true;
        }
        return false;
    }

    std::string check_function(Function& f) {
        const Type* ft = type(f.type);
        if (!ft || ft->op != OpTypeFunction) return "a function whose type isn't a function type";
        if (ft->w[0] != f.ret) return "a return type that differs from its function type";
        if (ft->w.size() - 1 != f.params.size()) return "a parameter count that differs from its function type";
        for (size_t i = 0; i < f.params.size(); ++i)
            if (m_.word(f.params[i], 1) != ft->w[i + 1]) return "a parameter type that differs from its function type";
        std::set<uint32_t> labels;
        for (const Block& b : f.blocks) labels.insert(b.label);
        uint64_t locals = 0;
        for (Block& b : f.blocks) {
            // the merge instruction, if any, is second to last
            for (size_t i = 0; i < b.body.size(); ++i) {
                const Inst& in = b.body[i];
                const uint32_t op = m_.op(in);
                if ((op == OpLoopMerge || op == OpSelectionMerge) && i + 2 != b.body.size()) return "a merge instruction that isn't just before the terminator";
                if (op == OpPhi && i > 0 && m_.op(b.body[i - 1]) != OpPhi) return "a phi after other instructions";
                std::string why = check_operands(in, &f, &labels);
                if (!why.empty()) return why;
                if ((why = check_instruction(f, in, &locals)).size()) return why;
            }
            const Inst& t = b.body.back();
            const uint32_t top = m_.op(t);
            for (size_t k = 0; k < t.kinds.size(); ++k)
                if (t.kinds[k] == 'L') b.succ.push_back(m_.word(t, static_cast<uint32_t>(k + 1)));
            for (uint32_t s : b.succ)
                if (s == f.blocks.front().label) return "a branch back to the function's first block";
            if (top == OpReturnValue && value_type(m_.word(t, 1)) != f.ret) return "a return value of another type than the function's";
            if (top == OpReturn && type(f.ret)->op != OpTypeVoid) return "a plain return from a function that returns a value";
            if (top == OpReturnValue && type(f.ret)->op == OpTypeVoid) return "a return value from a void function";
            if (top == OpBranchConditional) {
                const Type* ct = type(value_type(m_.word(t, 1)));
                if (!ct || ct->op != OpTypeBool) return "a conditional branch on something that isn't a bool";
            }
            if (top == OpSwitch) {
                const Type* st = type(value_type(m_.word(t, 1)));
                if (!st || st->op != OpTypeInt) return "a switch on something that isn't a 32-bit integer";
            }
        }
        if (locals > kMaxFunctionLocals) return "local variables of " + std::to_string(locals) + " bytes (at most " + std::to_string(kMaxFunctionLocals) + ")";
        f.locals = locals;
        std::string why = check_loops(f);
        if (!why.empty()) return why;
        if ((why = check_dominance(f)).size()) return why;
        if (linked_) return "";  // these are the actual instrumented edges
        // Instrumentation can branch straight from a header to its merge. Check SSA again with those new edges: even a valid
        // original module may use a body-defined value at the merge, or have phis without values for the new predecessors.
        Function instrumented = f;
        for (Block& b : instrumented.blocks)
            if (b.header) {
                const uint32_t merge = m_.word(b.body[b.body.size() - 2], 1);
                if (std::find(b.succ.begin(), b.succ.end(), merge) == b.succ.end()) b.succ.push_back(merge);
            }
        return check_dominance(instrumented);
    }

    std::string check_instruction(Function& f, const Inst& in, uint64_t* locals) {
        const uint32_t op = m_.op(in);
        const bool has_result = in.kinds.size() >= 2 && in.kinds[1] == 'R';
        if (has_result) {
            const uint32_t rt = m_.word(in, 1);
            if (!is_type(rt)) return "a result type that isn't a type";
            const bool pointer_ok = op == OpVariable || op == OpAccessChain || op == OpInBoundsAccessChain;
            if (is_pointer(rt) && !pointer_ok) return "an instruction (opcode " + std::to_string(op) + ") that makes a pointer: only variables and access chains may";
            if (type(rt)->op == OpTypeVoid && op != OpFunctionCall) return "a value of type void";
            if (!is_pointer(rt) && !bytes(rt) && op != OpFunctionCall) return "a result that isn't a data type";
        }
        if (op == OpLoad || op == OpStore) {
            const uint32_t mask_at = op == OpLoad ? 4 : 3;
            if (in.wc > mask_at && (m_.word(in, mask_at) & 2)) {
                const uint32_t alignment = m_.word(in, mask_at + 1);
                // All allowed objects consist of 32-bit scalars. No access proves more than four-byte alignment.
                if (!alignment || (alignment & (alignment - 1)) || alignment > 4) return "an unproven memory alignment";
            }
        }
        // pointer operands of value instructions: only loads, stores, access chains and calls may take pointers
        if (op != OpLoad && op != OpStore && op != OpAccessChain && op != OpInBoundsAccessChain && op != OpFunctionCall && op != OpVariable) {
            for (size_t k = 0; k < in.kinds.size(); ++k)
                if (in.kinds[k] == 'V' && is_pointer(value_type(m_.word(in, static_cast<uint32_t>(k + 1)))))
                    return "a pointer used as a value (opcode " + std::to_string(op) + ")";
        }
        if (value_op_generic(op) && op != OpCompositeConstruct && op != OpVectorExtractDynamic && op != OpVectorInsertDynamic) {
            const std::string why = check_shapes(in);
            if (!why.empty()) return why;
        }
        switch (op) {
            case OpVariable: {
                const Type* p = type(m_.word(in, 1));
                if (!p || p->op != OpTypePointer || p->w[0] != kFunction || m_.word(in, 3) != kFunction) return "a function variable that isn't Function storage";
                if (in.wc == 5 && (value_type(m_.word(in, 4)) != p->w[1] || !is_constant(m_.word(in, 4)))) return "a variable initialiser that isn't a constant of its type";
                *locals += bytes(p->w[1]);
                break;
            }
            case OpLoad: {
                const Type* p = type(value_type(m_.word(in, 3)));
                if (!p || p->op != OpTypePointer || p->w[1] != m_.word(in, 1)) return "a load through something that isn't a pointer to its type";
                break;
            }
            case OpStore: {
                const Type* p = type(value_type(m_.word(in, 1)));
                if (!p || p->op != OpTypePointer || p->w[1] != value_type(m_.word(in, 2))) return "a store through something that isn't a pointer to the value's type";
                break;
            }
            case OpAccessChain:
            case OpInBoundsAccessChain: {
                const Type* base = type(value_type(m_.word(in, 3)));
                if (!base || base->op != OpTypePointer) return "an access chain on something that isn't a pointer";
                uint32_t t = base->w[1];
                for (uint32_t k = 4; k < in.wc; ++k) {
                    const uint32_t idx = m_.word(in, k);
                    const Type* it = type(value_type(idx));
                    if (!it || it->op != OpTypeInt) return "an index that isn't a 32-bit integer";
                    const Type* ty = type(t);
                    const auto cv = m_.constant.find(idx);
                    uint32_t count = 0, next = 0;
                    if (ty->op == OpTypeStruct) {
                        if (cv == m_.constant.end()) return "a struct member chosen by a value that isn't a constant";
                        count = static_cast<uint32_t>(ty->w.size());
                        if (cv->second >= count) return "a struct member index out of range";
                        next = ty->w[cv->second];
                    } else if (linked_ && ty->op == OpTypeRuntimeArray && base->w[0] == kStorageBuffer) {
                        t = ty->w[0];
                        continue;
                    } else if (ty->op == OpTypeArray) {
                        count = m_.constant.at(ty->w[1]);
                        next = ty->w[0];
                    } else if (ty->op == OpTypeVector || ty->op == OpTypeMatrix) {
                        count = ty->w[1];
                        next = ty->w[0];
                    } else {
                        return "an access chain into a scalar";
                    }
                    if (cv != m_.constant.end() && cv->second >= count) return "a constant index past the end of its array or vector";
                    t = next;
                }
                const Type* rt = type(m_.word(in, 1));
                if (!rt || rt->op != OpTypePointer || rt->w[0] != base->w[0] || rt->w[1] != t) return "an access chain whose result type doesn't match where it points";
                break;
            }
            case OpFunctionCall: {
                const auto fi = m_.func_index.find(m_.word(in, 3));
                if (fi == m_.func_index.end()) return "a call to an unknown function";
                const Function& callee = m_.funcs[fi->second];
                if (callee.ret != m_.word(in, 1)) return "a call whose result type isn't the callee's";
                if (callee.params.size() != in.wc - 4) return "a call with the wrong number of arguments";
                for (size_t i = 0; i < callee.params.size(); ++i)
                    if (value_type(m_.word(in, static_cast<uint32_t>(4 + i))) != m_.word(callee.params[i], 1)) return "a call argument of another type than its parameter";
                f.callees.insert(callee.id);
                break;
            }
            case OpExtInst: {
                const std::string why = check_glsl(in);
                if (!why.empty()) return why;
                break;
            }
            case OpVectorExtractDynamic:
            case OpVectorInsertDynamic: {
                const Type* v = type(value_type(m_.word(in, 3)));
                if (!v || v->op != OpTypeVector) return "a dynamic vector access on something that isn't a vector";
                const Type* it = type(value_type(m_.word(in, op == OpVectorExtractDynamic ? 4 : 5)));
                if (!it || it->op != OpTypeInt) return "a vector index that isn't a 32-bit integer";
                const uint32_t idx = m_.word(in, op == OpVectorExtractDynamic ? 4 : 5);
                if (m_.constant.count(idx) && m_.constant.at(idx) >= v->w[1]) return "a constant vector index out of range";
                if (op == OpVectorExtractDynamic && m_.word(in, 1) != v->w[0]) return "a vector extract of another type than the component";
                if (op == OpVectorInsertDynamic && (m_.word(in, 1) != value_type(m_.word(in, 3)) || value_type(m_.word(in, 4)) != v->w[0]))
                    return "a vector insert of mismatched types";
                break;
            }
            case OpVectorShuffle: {
                const Type* a = type(value_type(m_.word(in, 3)));
                const Type* b = type(value_type(m_.word(in, 4)));
                if (!a || !b || a->op != OpTypeVector || b->op != OpTypeVector) return "a shuffle of something that isn't a vector";
                for (uint32_t k = 5; k < in.wc; ++k) {
                    const uint32_t c = m_.word(in, k);
                    if (c != 0xffffffffu && c >= a->w[1] + b->w[1]) return "a shuffle component out of range";
                }
                const Type* r = type(m_.word(in, 1));
                if (!r || r->op != OpTypeVector || r->w[1] != in.wc - 5 || r->w[0] != a->w[0] || b->w[0] != a->w[0]) return "a shuffle of mismatched types";
                break;
            }
            case OpCompositeExtract:
            case OpCompositeInsert: {
                uint32_t t = value_type(m_.word(in, op == OpCompositeExtract ? 3 : 4));
                for (uint32_t k = op == OpCompositeExtract ? 4 : 5; k < in.wc; ++k) {
                    const Type* ty = type(t);
                    const uint32_t i = m_.word(in, k);
                    if (!ty) return "a composite access on something unknown";
                    if (ty->op == OpTypeStruct) {
                        if (i >= ty->w.size()) return "a composite index out of range";
                        t = ty->w[i];
                    } else if (ty->op == OpTypeArray) {
                        if (i >= m_.constant.at(ty->w[1])) return "a composite index out of range";
                        t = ty->w[0];
                    } else if (ty->op == OpTypeVector || ty->op == OpTypeMatrix) {
                        if (i >= ty->w[1]) return "a composite index out of range";
                        t = ty->w[0];
                    } else {
                        return "a composite index into a scalar";
                    }
                }
                if (op == OpCompositeExtract && m_.word(in, 1) != t) return "a composite extract of another type than the member";
                if (op == OpCompositeInsert && (m_.word(in, 1) != value_type(m_.word(in, 4)) || value_type(m_.word(in, 3)) != t))
                    return "a composite insert of mismatched types";
                break;
            }
            case OpPhi:
                for (uint32_t k = 3; k < in.wc; k += 2)
                    if (value_type(m_.word(in, k)) != m_.word(in, 1)) return "a phi value of another type than the phi";
                break;
            case OpCompositeConstruct: {
                const std::string why = check_composite(m_.word(in, 1), m_.w + in.at + 3, in.wc - 3);
                if (!why.empty()) return why;
                break;
            }
            default: break;
        }
        return "";
    }

    // ---- shapes: scalar class and component count of a value's type, for the arithmetic rules ----
    struct Shape {
        char cls = 0;  // 'F' float, 'I' int, 'B' bool, 0 other
        uint32_t count = 0;
    };
    Shape shape_of_type(uint32_t t) const {
        const Type* ty = type(t);
        if (!ty) return {};
        uint32_t count = 1;
        if (ty->op == OpTypeVector) {
            count = ty->w[1];
            ty = type(ty->w[0]);
            if (!ty) return {};
        }
        const char cls = ty->op == OpTypeFloat ? 'F' : ty->op == OpTypeInt ? 'I' : ty->op == OpTypeBool ? 'B' : 0;
        return cls ? Shape{cls, count} : Shape{};
    }
    Shape shape(uint32_t value) const { return shape_of_type(value_type(value)); }
    static bool same(Shape a, Shape b) { return a.cls && a.cls == b.cls && a.count == b.count; }

    // The operand types of the arithmetic, logic and conversion opcodes against their result: what spirv-val checks, so a driver's
    // compiler never sees an ill-typed instruction from a hook.
    std::string check_shapes(const Inst& in) const {
        const uint32_t op = m_.op(in);
        const uint32_t rt = m_.word(in, 1);
        const Shape r = shape_of_type(rt);
        auto v = [&](uint32_t k) { return m_.word(in, 2 + k); };  // k-th value operand, from 1
        const uint32_t n = in.wc - 3;
        auto all_type = [&](uint32_t from) {
            for (uint32_t k = from; k <= n; ++k)
                if (value_type(v(k)) != rt) return false;
            return true;
        };
        auto all_shape = [&](char cls, uint32_t from, uint32_t to) {
            for (uint32_t k = from; k <= to; ++k)
                if (!same(shape(v(k)), Shape{cls, r.count})) return false;
            return true;
        };
        const std::string bad = "operands of the wrong type for opcode " + std::to_string(op);
        switch (op) {
            case 127: case 129: case 131: case 133: case 136: case 140: case 141:  // float arithmetic
            case 116:                                                              // QuantizeToF16
                return r.cls == 'F' && all_type(1) ? "" : bad;
            case 126: case 128: case 130: case 132: case 134: case 135: case 137: case 138: case 139:  // int arithmetic
            case 194: case 195: case 196: case 197: case 198: case 199: case 200: case 204: case 205:  // shifts, bitwise
                return r.cls == 'I' && all_shape('I', 1, n) ? "" : bad;
            case 201:  // BitFieldInsert base insert offset count
                return r.cls == 'I' && all_shape('I', 1, 2) && same(shape(v(3)), {'I', 1}) && same(shape(v(4)), {'I', 1}) ? "" : bad;
            case 202: case 203:
                return r.cls == 'I' && all_shape('I', 1, 1) && same(shape(v(2)), {'I', 1}) && same(shape(v(3)), {'I', 1}) ? "" : bad;
            case 164: case 165: case 166: case 167: case 168:  // logical
                return r.cls == 'B' && all_type(1) ? "" : bad;
            case 154: case 155: {  // Any, All
                const Shape a = shape(v(1));
                return r.cls == 'B' && r.count == 1 && a.cls == 'B' ? "" : bad;
            }
            case 156: case 157:  // IsNan, IsInf
                return r.cls == 'B' && all_shape('F', 1, 1) ? "" : bad;
            case 169: {  // Select
                const Shape c = shape(v(1));
                return c.cls == 'B' && (c.count == 1 || c.count == r.count) && value_type(v(2)) == rt && value_type(v(3)) == rt && r.cls ? "" : bad;
            }
            case 109: case 110: return r.cls == 'I' && all_shape('F', 1, 1) ? "" : bad;  // ConvertFTo[US]
            case 111: case 112: return r.cls == 'F' && all_shape('I', 1, 1) ? "" : bad;  // Convert[SU]ToF
            case 113: case 114: return r.cls == 'I' && all_shape('I', 1, 1) ? "" : bad;  // [US]Convert
            case 115: return r.cls == 'F' && all_shape('F', 1, 1) ? "" : bad;             // FConvert
            case 124: {  // Bitcast: same width (everything is 32-bit), no pointers (checked before)
                const Shape a = shape(v(1));
                return r.cls && r.cls != 'B' && a.cls && a.cls != 'B' && a.count == r.count ? "" : bad;
            }
            case 83:  // CopyObject
                return value_type(v(1)) == rt ? "" : bad;
            case 142: {  // VectorTimesScalar
                const Shape s = shape(v(2));
                return r.cls == 'F' && r.count > 1 && value_type(v(1)) == rt && s.cls == 'F' && s.count == 1 ? "" : bad;
            }
            case 148: {  // Dot
                const Shape a = shape(v(1));
                return r.cls == 'F' && r.count == 1 && a.cls == 'F' && a.count > 1 && value_type(v(1)) == value_type(v(2)) ? "" : bad;
            }
            case 143: case 144: case 145: case 146: case 147: case 84: {  // matrix products, Transpose: float matrices and vectors
                // Dimensions are (rows, columns), with a vector treated as one column.
                auto dims = [&](uint32_t id) -> std::pair<uint32_t, uint32_t> {
                    const Type* t = type(id);
                    if (t && t->op == OpTypeMatrix) return {type(t->w[0])->w[1], t->w[1]};
                    const Shape s = shape_of_type(id);
                    return s.cls == 'F' ? std::pair{s.count, 1u} : std::pair{0u, 0u};
                };
                auto matrix = [&](uint32_t id) { return type(id)->op == OpTypeMatrix; };
                const uint32_t a = value_type(v(1));
                const auto [rr, rc] = dims(rt);
                const auto [ar, ac] = dims(a);
                if (op == 84) return matrix(rt) && matrix(a) && rr == ac && rc == ar ? "" : bad;
                const uint32_t b = value_type(v(2));
                const auto [br, bc] = dims(b);
                switch (op) {
                    case 143: return matrix(rt) && a == rt && br == 1 && bc == 1 ? "" : bad;
                    case 144: return r.cls == 'F' && rr > 1 && ac == 1 && ar > 1 && matrix(b) && ar == br && rr == bc ? "" : bad;
                    case 145: return r.cls == 'F' && rr > 1 && matrix(a) && !matrix(b) && br > 1 && ac == br && rr == ar ? "" : bad;
                    case 146: return matrix(rt) && matrix(a) && matrix(b) && ac == br && rr == ar && rc == bc ? "" : bad;
                    case 147: return matrix(rt) && !matrix(a) && !matrix(b) && ar > 1 && br > 1 && rr == ar && rc == br ? "" : bad;
                }
                return bad;
            }
            default:
                if (op >= 170 && op <= 179) return r.cls == 'B' && all_shape('I', 1, 2) ? "" : bad;   // int comparisons
                if (op >= 180 && op <= 191) return r.cls == 'B' && all_shape('F', 1, 2) ? "" : bad;   // float comparisons
                return "";
        }
    }

    // GLSL.std.450: the instructions a hook may use, with their operand count and types (no pointer forms, no interpolation, no doubles).
    std::string check_glsl(const Inst& in) const {
        const uint32_t g = m_.word(in, 4), rt = m_.word(in, 1), n = in.wc - 5;
        const Shape r = shape_of_type(rt);
        auto arg = [&](uint32_t k) { return m_.word(in, 4 + k); };  // from 1
        const std::string bad = "GLSL.std.450 instruction " + std::to_string(g) + " with operands of the wrong type or number";
        auto same_type = [&](char cls, uint32_t arity) {
            if (n != arity || r.cls != cls) return false;
            for (uint32_t k = 1; k <= n; ++k)
                if (value_type(arg(k)) != rt) return false;
            return true;
        };
        if ((g >= 1 && g <= 4) || g == 6 || (g >= 8 && g <= 24) || (g >= 27 && g <= 32) || g == 69) return same_type('F', 1) ? "" : bad;
        if (g == 5 || g == 7 || (g >= 73 && g <= 75)) return same_type('I', 1) ? "" : bad;
        if (g == 25 || g == 26 || g == 37 || g == 40 || g == 48 || g == 71 || g == 79 || g == 80) return same_type('F', 2) ? "" : bad;
        if (g == 38 || g == 39 || g == 41 || g == 42) return same_type('I', 2) ? "" : bad;
        if (g == 43 || g == 46 || g == 49 || g == 50 || g == 70 || g == 81) return same_type('F', 3) ? "" : bad;
        if (g == 44 || g == 45) return same_type('I', 3) ? "" : bad;
        switch (g) {
            case 66:  // Length
                return n == 1 && r.cls == 'F' && r.count == 1 && shape(arg(1)).cls == 'F' ? "" : bad;
            case 67:  // Distance
                return n == 2 && r.cls == 'F' && r.count == 1 && shape(arg(1)).cls == 'F' && value_type(arg(1)) == value_type(arg(2)) ? "" : bad;
            case 68:  // Cross
                return same_type('F', 2) && r.count == 3 ? "" : bad;
            case 72:  // Refract I N eta
                return n == 3 && r.cls == 'F' && value_type(arg(1)) == rt && value_type(arg(2)) == rt && same(shape(arg(3)), {'F', 1}) ? "" : bad;
            case 53:  // Ldexp x exp
                return n == 2 && r.cls == 'F' && value_type(arg(1)) == rt && same(shape(arg(2)), {'I', r.count}) ? "" : bad;
            case 58:  // PackHalf2x16
                return n == 1 && same(r, {'I', 1}) && same(shape(arg(1)), {'F', 2}) ? "" : bad;
            case 62:  // UnpackHalf2x16
                return n == 1 && same(r, {'F', 2}) && same(shape(arg(1)), {'I', 1}) ? "" : bad;
            default: break;
        }
        return "GLSL.std.450 instruction " + std::to_string(g) + " is outside what a hook module may use";
    }

    // A composite (constant or built) from parts of the right types and number.
    std::string check_composite(uint32_t rt, const uint32_t* parts, uint32_t n) const {
        const Type* r = type(rt);
        if (!r) return "a composite of an unknown type";
        if (r->op == OpTypeStruct) {
            if (n != r->w.size()) return "a struct built from the wrong number of members";
            for (uint32_t k = 0; k < n; ++k)
                if (value_type(parts[k]) != r->w[k]) return "a struct member of the wrong type";
        } else if (r->op == OpTypeArray || r->op == OpTypeMatrix) {
            const uint32_t count = r->op == OpTypeArray ? m_.constant.at(r->w[1]) : r->w[1];
            if (n != count) return "an array or matrix built from the wrong number of parts";
            for (uint32_t k = 0; k < n; ++k)
                if (value_type(parts[k]) != r->w[0]) return "an array or matrix part of the wrong type";
        } else if (r->op == OpTypeVector) {
            uint32_t total = 0;
            for (uint32_t k = 0; k < n; ++k) {
                const uint32_t t = value_type(parts[k]);
                const Type* ty = type(t);
                if (t == r->w[0]) ++total;
                else if (ty && ty->op == OpTypeVector && ty->w[0] == r->w[0]) total += ty->w[1];
                else return "a vector built from parts of the wrong type";
            }
            if (total != r->w[1]) return "a vector built from the wrong number of components";
        } else {
            return "a composite of a scalar type";
        }
        return "";
    }

    // Each use of a value is dominated by its definition (phi operands: by the end of the matching predecessor). Unreachable blocks are
    // not checked: they never run.
    std::string check_dominance(const Function& f) const {
        const size_t nb = f.blocks.size();
        std::unordered_map<uint32_t, size_t> index;
        for (size_t i = 0; i < nb; ++i) index[f.blocks[i].label] = i;
        std::vector<std::vector<size_t>> preds(nb);
        for (size_t i = 0; i < nb; ++i)
            for (uint32_t s : f.blocks[i].succ) preds[index.at(s)].push_back(i);
        // reverse postorder from the entry
        std::vector<size_t> order;
        std::vector<int> rpo(nb, -1);
        std::vector<uint8_t> seen(nb, 0);
        std::vector<std::pair<size_t, size_t>> stack{{0, 0}};
        seen[0] = 1;
        while (!stack.empty()) {
            auto& [b, next] = stack.back();
            if (next < f.blocks[b].succ.size()) {
                const size_t s = index.at(f.blocks[b].succ[next++]);
                if (!seen[s]) {
                    seen[s] = 1;
                    stack.push_back({s, 0});
                }
                continue;
            }
            order.push_back(b);
            stack.pop_back();
        }
        std::reverse(order.begin(), order.end());
        for (size_t i = 0; i < order.size(); ++i) rpo[order[i]] = static_cast<int>(i);
        // Cooper, Harvey, Kennedy: "A Simple, Fast Dominance Algorithm"
        std::vector<int> idom(nb, -1);
        idom[0] = 0;
        auto intersect = [&](int a, int b) {
            while (a != b) {
                while (rpo[a] > rpo[b]) a = idom[a];
                while (rpo[b] > rpo[a]) b = idom[b];
            }
            return a;
        };
        for (bool changed = true; changed;) {
            changed = false;
            for (size_t i = 1; i < order.size(); ++i) {
                const size_t b = order[i];
                int nd = -1;
                for (size_t p : preds[b]) {
                    if (rpo[p] < 0 || idom[p] < 0) continue;
                    nd = nd < 0 ? static_cast<int>(p) : intersect(static_cast<int>(p), nd);
                }
                if (nd >= 0 && idom[b] != nd) {
                    idom[b] = nd;
                    changed = true;
                }
            }
        }
        auto dominates = [&](int a, int b) {  // block a dominates block b (both reachable)
            for (int x = b;; x = idom[x]) {
                if (x == a) return true;
                if (x == 0) return a == 0;
            }
        };
        auto defined_before = [&](uint32_t id, int use_block, uint32_t use_pos, bool at_end) -> bool {
            const auto l = m_.loc.find(id);
            if (l == m_.loc.end() || l->second.block < 0) return true;  // a global or a parameter
            const int db = l->second.block;
            if (rpo[db] < 0) return false;                              // defined where nothing runs
            if (db == use_block) return at_end || l->second.pos < use_pos;
            return dominates(db, use_block);
        };
        for (size_t bi = 0; bi < nb; ++bi) {
            const Block& b = f.blocks[bi];
            for (size_t pos = 0; pos < b.body.size(); ++pos) {
                const Inst& in = b.body[pos];
                if (m_.op(in) == OpPhi) {
                    std::set<size_t> incoming;
                    for (uint32_t k = 3; k + 1 < in.wc; k += 2) {
                        const auto pi = index.find(m_.word(in, k + 1));
                        if (pi == index.end()) return "a phi naming a block that isn't a predecessor";
                        if (std::find(preds[bi].begin(), preds[bi].end(), pi->second) == preds[bi].end()) return "a phi naming a block that isn't a predecessor";
                        if (!incoming.insert(pi->second).second) return "a phi repeats a predecessor";
                        if (rpo[pi->second] >= 0 && !defined_before(m_.word(in, k), static_cast<int>(pi->second), 0, true))
                            return "a phi value not defined on its edge";
                    }
                    const std::set<size_t> expected(preds[bi].begin(), preds[bi].end());
                    if (incoming != expected) return "a phi without one value for each predecessor";
                    continue;
                }
                if (rpo[bi] < 0) continue;
                for (size_t k = 0; k < in.kinds.size(); ++k)
                    if (in.kinds[k] == 'V' && !defined_before(m_.word(in, static_cast<uint32_t>(k + 1)), static_cast<int>(bi), static_cast<uint32_t>(pos), false))
                        return "a value used where its definition doesn't dominate";
            }
        }
        return "";
    }

    // Every cycle passes a loop header: a DFS back edge must target a block with OpLoopMerge. Loop headers get the iteration cap.
    std::string check_loops(const Function& f) {
        std::unordered_map<uint32_t, size_t> index;
        for (size_t i = 0; i < f.blocks.size(); ++i) index[f.blocks[i].label] = i;
        std::vector<uint8_t> state(f.blocks.size(), 0);  // 0 new, 1 on the stack, 2 done
        std::vector<std::pair<size_t, size_t>> stack;     // block, next successor
        stack.push_back({0, 0});
        state[0] = 1;
        while (!stack.empty()) {
            auto& [b, next] = stack.back();
            const Block& blk = f.blocks[b];
            if (next == blk.succ.size()) {
                state[b] = 2;
                stack.pop_back();
                continue;
            }
            const size_t s = index.at(blk.succ[next++]);
            if (state[s] == 1) {
                if (!f.blocks[s].header) return "a cycle in its control flow that doesn't pass a loop header (OpLoopMerge)";
            } else if (state[s] == 0) {
                state[s] = 1;
                stack.push_back({s, 0});
            }
        }
        // Past the cap every header branches to its merge block. That ends for sure only if the graph where each header has just that one
        // edge has no cycle: true of any structured loop (its body is entered only through its header), checked here for any module.
        std::vector<std::vector<size_t>> capped(f.blocks.size());
        for (size_t i = 0; i < f.blocks.size(); ++i) {
            const Block& b = f.blocks[i];
            if (!b.header) {
                for (uint32_t s : b.succ) capped[i].push_back(index.at(s));
                continue;
            }
            const Inst& t = b.body.back();
            const uint32_t top = m_.op(t);
            const uint32_t mlabel = m_.word(b.body[b.body.size() - 2], 1);
            capped[i].push_back(index.at(mlabel));
            if (top == OpBranch) continue;
            if (top == OpBranchConditional && (m_.word(t, 2) == mlabel || m_.word(t, 3) == mlabel)) continue;
            return "a loop header whose branch Kiln can't cap (it should branch into the loop, or conditionally to its merge block)";
        }
        std::fill(state.begin(), state.end(), 0);
        for (size_t root = 0; root < f.blocks.size(); ++root) {
            if (state[root]) continue;
            stack.assign(1, {root, 0});
            state[root] = 1;
            while (!stack.empty()) {
                auto& [b, next] = stack.back();
                if (next == capped[b].size()) {
                    state[b] = 2;
                    stack.pop_back();
                    continue;
                }
                const size_t s = capped[b][next++];
                if (state[s] == 1) return "a loop whose merge block leads back into it without passing an enclosing loop's header";
                if (state[s] == 0) {
                    state[s] = 1;
                    stack.push_back({s, 0});
                }
            }
        }
        return "";
    }

    std::string check_calls() {
        // no recursion: the call graph is a DAG
        std::vector<uint8_t> state(m_.funcs.size(), 0);
        std::vector<uint32_t> depth(m_.funcs.size(), 0);
        std::vector<uint64_t> frames(m_.funcs.size(), 0);
        std::function<std::string(size_t, uint32_t)> visit = [&](size_t i, uint32_t active) -> std::string {
            if (state[i] == 1) return "recursion: a function calls itself, directly or through others";
            if (active > kMaxCallDepth) return "call depth exceeds " + std::to_string(kMaxCallDepth);
            if (state[i] == 2) return "";
            state[i] = 1;
            uint32_t child_depth = 0;
            uint64_t child_frame = 0;
            for (uint32_t c : m_.funcs[i].callees) {
                const size_t ci = m_.func_index.at(c);
                if (std::string why = visit(ci, active + 1); !why.empty()) return why;
                child_depth = std::max(child_depth, depth[ci]);
                child_frame = std::max(child_frame, frames[ci]);
            }
            depth[i] = child_depth + 1;
            frames[i] = child_frame + m_.funcs[i].locals;
            if (depth[i] > kMaxCallDepth) return "call depth exceeds " + std::to_string(kMaxCallDepth);
            if (frames[i] > kMaxFunctionLocals) return "local variables on a call stack exceed " + std::to_string(kMaxFunctionLocals) + " bytes";
            state[i] = 2;
            return "";
        };
        for (size_t i = 0; i < m_.funcs.size(); ++i)
            if (std::string why = visit(i, 1); !why.empty()) return why;
        return "";
    }
};

// ---- the link ------------------------------------------------------------------------------------------------------------------------

// A link point: a function of Kiln's module (by id, or found by its name) whose body becomes a call to the hook module's function of hook_name.
struct Slot {
    uint32_t stub = 0;
    std::string stub_name, hook_name, label;
};
// What the messages call the two modules.
struct LinkKind {
    const char* wrapper;  // "sprite"
    const char* none;     // the hook module defines none of the slots
    const char* kit;      // the kit a hook is built against
};
const LinkKind kSpriteLink{"sprite",
                           "defines none of kiln_hook_spawn, kiln_hook_update, kiln_hook_draw (define KILN_SPAWN, KILN_UPDATE or KILN_DRAW before including kiln_hooks_main.hlsl)",
                           "kiln_hooks.hlsl"};
const LinkKind kSurfaceLink{"surface module", "defines no kiln_surface_hook (define KILN_SURFACE before including kiln_surface_main.hlsl)", "kiln_surface.hlsl"};
std::vector<Slot> sprite_slots() {
    return {{0, "kiln_hook_spawn(", "kiln_hook_spawn(", "spawn"}, {0, "kiln_hook_update(", "kiln_hook_update(", "update"}, {0, "kiln_hook_draw(", "kiln_hook_draw(", "draw"}};
}
// KilnContext's members under hook ABI 1 (kiln_hooks.hlsl up to 33.27). Later ABIs only add after them.
constexpr uint32_t kContextMembersAbi1 = 12;

class Linker {
public:
    // `old_context`: how many members of KilnContext a particle hook module of an older hook ABI knows; 0 for a module of this one, and
    // for a surface hook.
    Linker(SpvModule& wrap, SpvModule& hook, uint32_t old_context = 0, std::vector<Slot> slots = sprite_slots(), const LinkKind& kind = kSpriteLink,
           size_t max_bytes = kMaxModModuleBytes)
        : w_(wrap), h_(hook), slots_(std::move(slots)), kind_(kind), max_bytes_(max_bytes), old_context_(old_context) {}

    std::string run(Bytes* out, HookLinkInfo* info) {
        next_ = w_.bound;
        std::string why;
        const size_t n_slots = slots_.size();
        // the wrapper's link points
        std::vector<uint32_t> stub(n_slots, 0);
        for (size_t s = 0; s < n_slots; ++s) stub[s] = slots_[s].stub;
        for (const Function& f : w_.funcs) {
            const auto it = w_.names.find(f.id);
            if (it == w_.names.end()) continue;
            for (size_t s = 0; s < n_slots; ++s)
                if (!slots_[s].stub && it->second.rfind(slots_[s].stub_name, 0) == 0) stub[s] = f.id;
        }
        for (size_t s = 0; s < n_slots; ++s)
            if (!stub[s] || !w_.func_index.count(stub[s])) return std::string("Kiln's linkable ") + kind_.wrapper + " has no link points (a broken build of Kiln)";
        // the hook module's entries, by name: anything verified is pure, so a name is only a lookup
        std::vector<uint32_t> hook(n_slots, 0);
        for (const Function& f : h_.funcs) {
            const auto it = h_.names.find(f.id);
            if (it == h_.names.end()) continue;
            for (size_t s = 0; s < n_slots; ++s)
                if (it->second.rfind(slots_[s].hook_name, 0) == 0) {
                    if (hook[s]) return "two functions named " + slots_[s].hook_name + ")";
                    hook[s] = f.id;
                }
        }
        if (std::all_of(hook.begin(), hook.end(), [](uint32_t id) { return id == 0; })) return kind_.none;

        // wrapper type table for dedupe
        std::set<uint32_t> decorated;
        for (const Inst& a : w_.annotations) decorated.insert(w_.word(a, 1));
        for (const Inst& g : w_.globals) {
            const uint32_t op = w_.op(g);
            if (op < OpTypeVoid || op > OpTypeFunction) continue;
            const uint32_t id = w_.word(g, 1);
            if (decorated.count(id) && (op == OpTypeStruct || op == OpTypeArray)) continue;
            type_table_[key(op, w_.w + g.at + 2, g.wc - 2)] = id;
        }
        map_[h_.glsl] = w_.glsl;
        if (!w_.glsl) return std::string("Kiln's linkable ") + kind_.wrapper + " has no GLSL.std.450 import";

        // hook globals: types deduped, constants and variables renumbered
        Words globals;
        for (const Inst& g : h_.globals) {
            const uint32_t op = h_.op(g);
            Words ins(h_.w + g.at, h_.w + g.at + g.wc);
            if (op >= OpTypeVoid && op <= OpTypeFunction) {
                for (size_t k = 1; k < g.kinds.size(); ++k)
                    if (g.kinds[k] == 'T' || g.kinds[k] == 'V') ins[k + 1] = mapped(ins[k + 1]);
                const std::string kk = key(op, ins.data() + 2, g.wc - 2);
                const auto found = type_table_.find(kk);
                if (found != type_table_.end()) {
                    map_[h_.word(g, 1)] = found->second;
                    continue;
                }
                const uint32_t id = fresh();
                map_[h_.word(g, 1)] = id;
                ins[1] = id;
                type_table_[kk] = id;
                globals.insert(globals.end(), ins.begin(), ins.end());
                continue;
            }
            remap(g, ins);
            if (op == OpVariable) privates_.push_back(ins[2]);
            globals.insert(globals.end(), ins.begin(), ins.end());
        }
        // signatures of the hooks against Kiln's link points
        for (size_t s = 0; s < n_slots; ++s) {
            if (!hook[s]) continue;
            const Function& hf = h_.funcs[h_.func_index.at(hook[s])];
            const Function& wf = w_.funcs[w_.func_index.at(stub[s])];
            if (old_context_ ? !older_signature(hf, wf) : mapped(hf.type) != wf.type)
                return slots_[s].hook_name + ") has another signature than Kiln's (built against another " + kind_.kit + "?)";
            info->hooks.push_back(slots_[s].label);
        }

        // what is reachable from the hooks, and its straight-line cost
        std::vector<uint8_t> reach(h_.funcs.size(), 0);
        std::function<void(size_t)> mark = [&](size_t i) {
            if (reach[i]) return;
            reach[i] = 1;
            for (uint32_t c : h_.funcs[i].callees) mark(h_.func_index.at(c));
        };
        for (uint32_t id : hook)
            if (id) mark(h_.func_index.at(id));
        std::vector<uint64_t> cost(h_.funcs.size(), 0);
        std::vector<uint8_t> costed(h_.funcs.size(), 0);
        std::function<uint64_t(size_t)> cost_of = [&](size_t i) -> uint64_t {
            if (costed[i]) return cost[i];
            uint64_t c = h_.funcs[i].own;
            for (const Block& b : h_.funcs[i].blocks)
                for (const Inst& in : b.body)
                    if (h_.op(in) == OpFunctionCall) c += cost_of(h_.func_index.at(h_.word(in, 3)));
                    else if (h_.op(in) == OpLoopMerge) c += 6;  // counter load/add/store/compare, plus up to two condition operations
                    else if (h_.op(in) == OpVectorExtractDynamic || h_.op(in) == OpVectorInsertDynamic) {
                        if (!h_.constant.count(h_.word(in, h_.op(in) == OpVectorExtractDynamic ? 4 : 5))) ++c;
                    } else if (h_.op(in) == OpAccessChain || h_.op(in) == OpInBoundsAccessChain) {
                        for (uint32_t k = 4; k < in.wc; ++k)
                            if (!h_.constant.count(h_.word(in, k))) ++c;  // one emitted UMin per computed index
                    }
            c = std::min<uint64_t>(c, 1ull << 40);
            costed[i] = 1;
            return cost[i] = c;
        };
        uint64_t root = 1;
        bool loops = false;
        for (uint32_t id : hook)
            if (id) root = std::max(root, cost_of(h_.func_index.at(id)));
        for (size_t i = 0; i < h_.funcs.size(); ++i)
            if (reach[i])
                for (const Block& b : h_.funcs[i].blocks)
                    if (b.header) {
                        loops = true;
                        ++info->loops;
                    }
        info->cost = root;
        if (root > kHookBudget)
            return "its hooks are " + std::to_string(root) + " instructions long counting every call (at most " + std::to_string(kHookBudget) + "): make them smaller";
        cap_ = loops ? std::max<uint64_t>(1, kHookBudget / root) : 0;
        info->loop_cap = static_cast<uint32_t>(cap_);

        // Kiln's bits: the counter and the constants the instrumentation needs
        uint_t_ = type_id(OpTypeInt, {32, 0}, &globals);
        bool_t_ = type_id(OpTypeBool, {}, &globals);
        const uint32_t ptr_uint = type_id(OpTypePointer, {kPrivate, uint_t_}, &globals);
        zero_ = constant(uint_t_, 0, &globals);
        one_ = constant(uint_t_, 1, &globals);
        if (cap_) {
            cap_c_ = constant(uint_t_, static_cast<uint32_t>(cap_), &globals);
            counter_ = fresh();
            globals.insert(globals.end(), {5u << 16 | OpVariable, ptr_uint, counter_, kPrivate, zero_});
            privates_.push_back(counter_);
        }

        // what a trampoline copies for an older module: the members it knows, out of Kiln's context into a local of its own struct
        struct Member {
            uint32_t pointer, type, index;
        };
        std::vector<Member> members;
        if (old_context_) {
            for (size_t s = 0; s < n_slots; ++s) {
                if (!hook[s]) continue;
                const Function& wf = w_.funcs[w_.func_index.at(stub[s])];
                const Type& context = w_.types.at(w_.types.at(w_.word(wf.params.back(), 1)).w[1]);
                for (uint32_t i = 0; i < old_context_; ++i)
                    members.push_back({type_id(OpTypePointer, {kFunction, context.w[i]}, &globals), context.w[i], constant(uint_t_, i, &globals)});
                break;
            }
        }

        // hook functions
        Words functions;
        for (size_t i = 0; i < h_.funcs.size(); ++i)
            if (reach[i]) {
                std::string why2 = emit_function(h_.funcs[i], &functions, &globals);
                if (!why2.empty()) return why2;
            }
        info->clamped = clamped_;

        // assemble: the wrapper with its stubs turned into trampolines, the hook globals after its own, the hook functions last
        Words o(w_.w, w_.w + 5);
        auto copy = [&](const Inst& in) { o.insert(o.end(), w_.w + in.at, w_.w + in.at + in.wc); };
        size_t head_end = 5;
        for (size_t i = 5; i < w_.n;) {
            const uint32_t op = w_.w[i] & 0xffff, wc = w_.w[i] >> 16;
            if (op == OpEntryPoint) {
                Words ep(w_.w + i, w_.w + i + wc);
                ep.insert(ep.end(), privates_.begin(), privates_.end());
                ep[0] = static_cast<uint32_t>(ep.size()) << 16 | OpEntryPoint;
                o.insert(o.end(), ep.begin(), ep.end());
            } else if (is_head_op(op)) {
                o.insert(o.end(), w_.w + i, w_.w + i + wc);
            } else {
                head_end = i;
                break;
            }
            i += wc;
        }
        (void)head_end;
        for (const Inst& g : w_.globals) copy(g);
        o.insert(o.end(), globals.begin(), globals.end());
        for (const Function& f : w_.funcs) {
            int slot = -1;
            for (size_t s = 0; s < n_slots; ++s)
                if (f.id == stub[s] && hook[s]) slot = static_cast<int>(s);
            if (slot < 0) {
                copy(f.def);
                for (const Inst& p : f.params) copy(p);
                for (const Block& b : f.blocks) {
                    o.insert(o.end(), {2u << 16 | OpLabel, b.label});
                    for (const Inst& in : b.body) copy(in);
                }
                o.push_back(1u << 16 | OpFunctionEnd);
                continue;
            }
            // trampoline: reset the loop counter, call the hook with the same arguments
            o.insert(o.end(), {5u << 16 | OpFunction, f.ret, f.id, 0u, f.type});
            Words args;
            for (const Inst& p : f.params) {
                copy(p);
                args.push_back(w_.word(p, 2));
            }
            o.insert(o.end(), {2u << 16 | OpLabel, fresh()});
            if (old_context_) {
                // the local goes first: variables open a function's first block
                const uint32_t old_type = mapped(h_.word(h_.funcs[h_.func_index.at(hook[slot])].params.back(), 1));
                const uint32_t local = fresh();
                o.insert(o.end(), {4u << 16 | OpVariable, old_type, local, kFunction});
                for (const Member& m : members) {
                    const uint32_t from = fresh(), value = fresh(), to = fresh();
                    o.insert(o.end(), {5u << 16 | OpAccessChain, m.pointer, from, args.back(), m.index});
                    o.insert(o.end(), {4u << 16 | OpLoad, m.type, value, from});
                    o.insert(o.end(), {5u << 16 | OpAccessChain, m.pointer, to, local, m.index});
                    o.insert(o.end(), {3u << 16 | OpStore, to, value});
                }
                args.back() = local;
            }
            if (cap_) o.insert(o.end(), {3u << 16 | OpStore, counter_, zero_});
            const uint32_t result = fresh();
            Words call = {static_cast<uint32_t>(4 + args.size()) << 16 | OpFunctionCall, f.ret, result, map_.at(hook[slot])};
            call.insert(call.end(), args.begin(), args.end());
            o.insert(o.end(), call.begin(), call.end());
            const auto rt = w_.types.find(f.ret);
            if (rt != w_.types.end() && rt->second.op == OpTypeVoid) o.push_back(1u << 16 | OpReturn);
            else o.insert(o.end(), {2u << 16 | OpReturnValue, result});
            o.push_back(1u << 16 | OpFunctionEnd);
        }
        o.insert(o.end(), functions.begin(), functions.end());
        o[3] = next_;
        if (o.size() * 4 > max_bytes_) return "the linked module would be larger than " + std::to_string(max_bytes_) + " bytes";
        out->resize(o.size() * 4);
        std::memcpy(out->data(), o.data(), out->size());
        return "";
    }

private:
    SpvModule& w_;
    SpvModule& h_;
    std::vector<Slot> slots_;
    const LinkKind& kind_;
    size_t max_bytes_;
    uint32_t old_context_ = 0;
    uint32_t next_ = 0;
    std::unordered_map<uint32_t, uint32_t> map_;  // hook id -> output id
    std::map<std::string, uint32_t> type_table_;
    std::map<std::pair<uint32_t, uint32_t>, uint32_t> constants_;
    std::vector<uint32_t> privates_;
    uint32_t uint_t_ = 0, bool_t_ = 0, zero_ = 0, one_ = 0, cap_c_ = 0, counter_ = 0;
    uint64_t cap_ = 0;
    uint32_t clamped_ = 0;

    uint32_t fresh() { return next_++; }
    uint32_t mapped(uint32_t hid) {
        const auto it = map_.find(hid);
        if (it != map_.end()) return it->second;
        const uint32_t id = fresh();
        map_[hid] = id;
        return id;
    }
    static std::string key(uint32_t op, const uint32_t* w, size_t n) {
        std::string k = std::to_string(op);
        for (size_t i = 0; i < n; ++i) k += "," + std::to_string(w[i]);
        return k;
    }
    uint32_t type_id(uint32_t op, std::vector<uint32_t> operands, Words* globals) {
        const std::string k = key(op, operands.data(), operands.size());
        const auto it = type_table_.find(k);
        if (it != type_table_.end()) return it->second;
        const uint32_t id = fresh();
        globals->push_back(static_cast<uint32_t>(2 + operands.size()) << 16 | op);
        globals->push_back(id);
        globals->insert(globals->end(), operands.begin(), operands.end());
        type_table_[k] = id;
        return id;
    }
    uint32_t constant(uint32_t type, uint32_t value, Words* globals) {
        const auto it = constants_.find({type, value});
        if (it != constants_.end()) return it->second;
        const uint32_t id = fresh();
        globals->insert(globals->end(), {4u << 16 | OpConstant, type, id, value});
        constants_[{type, value}] = id;
        return id;
    }
    void remap(const Inst& in, Words& ins) {
        for (size_t k = 0; k < in.kinds.size(); ++k) {
            const char c = in.kinds[k];
            if (c == 'T' || c == 'V' || c == 'L' || c == 'F' || c == 'X' || c == 'R') ins[k + 1] = mapped(ins[k + 1]);
        }
    }

    // A hook of an older ABI against Kiln's link point: the same but for its last parameter, the context, a pointer to a struct of the
    // first old_context_ members of Kiln's.
    bool older_signature(const Function& hf, const Function& wf) {
        if (hf.params.empty() || hf.params.size() != wf.params.size() || mapped(hf.ret) != wf.ret) return false;
        for (size_t i = 0; i + 1 < hf.params.size(); ++i)
            if (mapped(h_.word(hf.params[i], 1)) != w_.word(wf.params[i], 1)) return false;
        auto context = [](const SpvModule& m, const Function& f) -> const Type* {
            const auto pointer = m.types.find(m.word(f.params.back(), 1));
            if (pointer == m.types.end() || pointer->second.op != OpTypePointer || pointer->second.w.size() < 2 || pointer->second.w[0] != kFunction)
                return nullptr;
            const auto s = m.types.find(pointer->second.w[1]);
            return s == m.types.end() || s->second.op != OpTypeStruct ? nullptr : &s->second;
        };
        const Type* old = context(h_, hf);
        const Type* now = context(w_, wf);
        if (!old || !now || old->w.size() != old_context_ || now->w.size() < old_context_) return false;
        for (size_t i = 0; i < old_context_; ++i)
            if (mapped(old->w[i]) != now->w[i]) return false;
        return true;
    }

    // A dynamic index clamped to count-1, before `out` gets the instruction that uses it.
    uint32_t clamp(uint32_t hidx, uint32_t count, Words* out, Words* globals) {
        const uint32_t t = mapped(h_.type_of.at(hidx));
        const uint32_t limit = constant(t, count - 1, globals);
        const uint32_t id = fresh();
        out->insert(out->end(), {7u << 16 | OpExtInst, t, id, w_.glsl, kGlslUMin, mapped(hidx), limit});
        ++clamped_;
        return id;
    }

    std::string emit_function(const Function& f, Words* out, Words* globals) {
        Words def(h_.w + f.def.at, h_.w + f.def.at + f.def.wc);
        def[1] = mapped(def[1]);
        def[2] = mapped(def[2]);
        def[3] = 0;  // no control hints
        def[4] = mapped(def[4]);
        out->insert(out->end(), def.begin(), def.end());
        for (const Inst& p : f.params) out->insert(out->end(), {3u << 16 | OpFunctionParameter, mapped(h_.word(p, 1)), mapped(h_.word(p, 2))});
        for (const Block& b : f.blocks) {
            out->insert(out->end(), {2u << 16 | OpLabel, mapped(b.label)});
            for (size_t i = 0; i < b.body.size(); ++i) {
                const Inst& in = b.body[i];
                const uint32_t op = h_.op(in);
                Words ins(h_.w + in.at, h_.w + in.at + in.wc);
                if (op == OpLoopMerge && cap_) {
                    // counter += 1; ok = counter <= cap. Past the cap the header branches to its merge block (check_loops proved that ends).
                    const uint32_t c0 = fresh(), c1 = fresh(), ok = fresh();
                    out->insert(out->end(), {4u << 16 | OpLoad, uint_t_, c0, counter_});
                    out->insert(out->end(), {5u << 16 | 128u /*OpIAdd*/, uint_t_, c1, c0, one_});
                    out->insert(out->end(), {3u << 16 | OpStore, counter_, c1});
                    out->insert(out->end(), {5u << 16 | 178u /*OpULessThanEqual*/, bool_t_, ok, c1, cap_c_});
                    const Inst& t = b.body[i + 1];
                    const uint32_t merge = mapped(h_.word(in, 1));
                    Words branch;
                    if (h_.op(t) == OpBranch) {
                        branch = {4u << 16 | OpBranchConditional, ok, mapped(h_.word(t, 1)), merge};
                    } else {  // OpBranchConditional c A B with A or B the merge block
                        const uint32_t c = mapped(h_.word(t, 1)), ta = mapped(h_.word(t, 2)), tb = mapped(h_.word(t, 3));
                        const uint32_t joined = fresh();
                        if (tb == merge) {
                            out->insert(out->end(), {5u << 16 | 167u /*OpLogicalAnd*/, bool_t_, joined, c, ok});
                        } else {
                            const uint32_t over = fresh();
                            out->insert(out->end(), {4u << 16 | 168u /*OpLogicalNot*/, bool_t_, over, ok});
                            out->insert(out->end(), {5u << 16 | 166u /*OpLogicalOr*/, bool_t_, joined, c, over});
                        }
                        branch = {4u << 16 | OpBranchConditional, joined, ta, tb};
                    }
                    remap(in, ins);
                    out->insert(out->end(), ins.begin(), ins.end());
                    out->insert(out->end(), branch.begin(), branch.end());
                    break;  // the terminator is done
                }
                if (op == OpAccessChain || op == OpInBoundsAccessChain) {
                    uint32_t t = h_.types.at(h_.type_of.at(h_.word(in, 3))).w[1];
                    for (uint32_t k = 4; k < in.wc; ++k) {
                        const uint32_t idx = h_.word(in, k);
                        const Type& ty = h_.types.at(t);
                        const bool dynamic = !h_.constant.count(idx);
                        if (ty.op == OpTypeStruct) {
                            t = ty.w[h_.constant.at(idx)];
                            ins[k] = mapped(idx);
                            continue;
                        }
                        const uint32_t count = ty.op == OpTypeArray ? h_.constant.at(ty.w[1]) : ty.w[1];
                        ins[k] = dynamic ? clamp(idx, count, out, globals) : mapped(idx);
                        t = ty.w[0];
                    }
                    ins[1] = mapped(ins[1]);
                    ins[2] = mapped(ins[2]);
                    ins[3] = mapped(ins[3]);
                    out->insert(out->end(), ins.begin(), ins.end());
                    continue;
                }
                if (op == OpVectorExtractDynamic || op == OpVectorInsertDynamic) {
                    const uint32_t vec = h_.word(in, 3);
                    const uint32_t count = h_.types.at(h_.type_of.at(vec)).w[1];
                    const uint32_t at = op == OpVectorExtractDynamic ? 4 : 5;
                    const uint32_t idx = h_.word(in, at);
                    remap(in, ins);
                    if (!h_.constant.count(idx)) ins[at] = clamp(idx, count, out, globals);
                    else if (h_.constant.at(idx) >= count) return "a constant vector index out of range";
                    out->insert(out->end(), ins.begin(), ins.end());
                    continue;
                }
                if (op == OpUnreachable) {
                    // A capped loop leaves through its merge block, which the compiler marks unreachable after an endless loop: running
                    // OpUnreachable is undefined, so it returns instead.
                    if (h_.types.at(f.ret).op == OpTypeVoid) {
                        out->push_back(1u << 16 | OpReturn);
                    } else {
                        const uint32_t undef = fresh();
                        globals->insert(globals->end(), {3u << 16 | OpUndef, mapped(f.ret), undef});
                        out->insert(out->end(), {2u << 16 | OpReturnValue, undef});
                    }
                    continue;
                }
                remap(in, ins);
                out->insert(out->end(), ins.begin(), ins.end());
            }
        }
        out->push_back(1u << 16 | OpFunctionEnd);
        return "";
    }
};

// ---- transparent surfaces ----------------------------------------------------------------------------------------------------------
// Kiln's surface module (shaders/kiln_surface_linkable.hlsl) has one link point, kiln_surface_hook, and two functions whose bodies the cook
// writes, kiln_surface_case and kiln_surface_call: each a switch over the start's tags. SurfaceCases writes them, with one copy of the link
// point per distinct hook module; the Linker then links each hook module into its copy, one after another (a link keeps every id of the
// module it links into, so the copies keep theirs).

const uint8_t kSurface[] = {
#embed "../shaders/build/surface/kiln_surface_linkable.spv"
};

struct CaseIn {
    uint32_t tag = 0;
    const uint32_t* record = nullptr;   // kGridWords
    const float* tint = nullptr;        // 3
    const float* constants = nullptr;   // kSurfaceMaxConstants
    size_t hook = 0;                    // which distinct hook module
};

class SurfaceCases {
public:
    explicit SurfaceCases(SpvModule& m) : m_(m) {}

    // *out: the module with both bodies written and the copies appended; (*stubs)[k]: the copy hook module k links into.
    std::string run(const std::vector<CaseIn>& cases, size_t hooks, Words* out, std::vector<uint32_t>* stubs) {
        next_ = m_.bound;
        const Function* hook = find("kiln_surface_hook(");
        const Function* cas = find("kiln_surface_case(");
        const Function* call = find("kiln_surface_call(");
        const char* broken = "Kiln's surface module has another shape than its cook expects (a broken build of Kiln)";
        if (!hook || !cas || !call || hook->params.size() != 1 || cas->params.size() != 5 || call->params.size() != 2) return broken;
        // the types, read off the functions themselves: KilnSurface by pointer, the tag, the record's vectors
        const uint32_t surface_ptr = m_.word(hook->params[0], 1);
        const uint32_t surface = pointee(surface_ptr), uint_t = pointee(m_.word(cas->params[0], 1));
        const uint32_t uvec4 = pointee(m_.word(cas->params[1], 1)), uvec2 = pointee(m_.word(cas->params[3], 1));
        const uint32_t vec4 = hook->ret, bool_t = cas->ret;
        const Type* st = type(surface);
        if (!st || st->op != OpTypeStruct || st->w.size() != 7 || !is_vector(vec4, 4) || !is_vector(uvec4, 4) || !is_vector(uvec2, 2) ||
            !type(bool_t) || type(bool_t)->op != OpTypeBool || !type(uint_t) || type(uint_t)->op != OpTypeInt || call->ret != vec4 ||
            m_.word(cas->params[4], 1) != surface_ptr || m_.word(call->params[1], 1) != surface_ptr || m_.word(call->params[0], 1) != m_.word(cas->params[0], 1))
            return broken;
        const uint32_t vec3 = st->w[2], float_t = type(vec4)->w[0];
        if (!is_vector(vec3, 3) || type(vec3)->w[0] != float_t) return broken;
        for (int k = 3; k < 7; ++k)
            if (st->w[k] != vec4) return broken;
        for (const Inst& g : m_.globals) index(g);

        Words globals;
        const uint32_t ptr_v3 = value_or_type(OpTypePointer, 0, {kFunction, vec3}, &globals);
        const uint32_t ptr_v4 = value_or_type(OpTypePointer, 0, {kFunction, vec4}, &globals);
        const uint32_t yes = value_or_type(OpConstantTrue, bool_t, {}, &globals), no = value_or_type(OpConstantFalse, bool_t, {}, &globals);
        const uint32_t null4 = value_or_type(OpConstantNull, vec4, {}, &globals);
        auto u = [&](uint32_t v) { return value_or_type(OpConstant, uint_t, {v}, &globals); };
        auto f = [&](float v) {
            uint32_t bits;
            std::memcpy(&bits, &v, 4);
            return value_or_type(OpConstant, float_t, {bits}, &globals);
        };
        auto v4 = [&](const float* x) { return value_or_type(OpConstantComposite, vec4, {f(x[0]), f(x[1]), f(x[2]), f(x[3])}, &globals); };

        // the copies of the link point: the Linker turns each into a call of its hook
        Words copies;
        stubs->clear();
        for (size_t k = 0; k < hooks; ++k) {
            const uint32_t id = fresh(), p = fresh(), l = fresh();
            copies.insert(copies.end(), {5u << 16 | OpFunction, hook->ret, id, 2u /* DontInline */, hook->type});
            copies.insert(copies.end(), {3u << 16 | OpFunctionParameter, surface_ptr, p});
            copies.insert(copies.end(), {2u << 16 | OpLabel, l, 2u << 16 | OpReturnValue, null4, 1u << 16 | OpFunctionEnd});
            stubs->push_back(id);
        }

        // kiln_surface_case(tag, r0, r1, r2, s): the record and the material's tint and constants for its tag
        Words case_fn = head(*cas);
        {
            const uint32_t tag = m_.word(cas->params[0], 2), r0 = m_.word(cas->params[1], 2), r1 = m_.word(cas->params[2], 2),
                           r2 = m_.word(cas->params[3], 2), s = m_.word(cas->params[4], 2);
            std::vector<uint32_t> labels;
            for (size_t i = 0; i < cases.size(); ++i) labels.push_back(fresh());
            Words body;
            const uint32_t miss = open_switch(tag, uint_t, cases, labels, &body);
            for (size_t i = 0; i < cases.size(); ++i) {
                const CaseIn& c = cases[i];
                const float* k = c.constants;
                const uint32_t rec0 = value_or_type(OpConstantComposite, uvec4, {u(c.record[0]), u(c.record[1]), u(c.record[2]), u(c.record[3])}, &globals);
                const uint32_t rec1 = value_or_type(OpConstantComposite, uvec4, {u(c.record[4]), u(c.record[5]), u(c.record[6]), u(c.record[7])}, &globals);
                const uint32_t rec2 = value_or_type(OpConstantComposite, uvec2, {u(c.record[8]), u(c.record[9])}, &globals);
                const uint32_t tint = value_or_type(OpConstantComposite, vec3, {f(c.tint[0]), f(c.tint[1]), f(c.tint[2])}, &globals);
                const uint32_t cs[4] = {v4(k), v4(k + 4), v4(k + 8), v4(k + 12)};
                body.insert(body.end(), {2u << 16 | OpLabel, labels[i]});
                body.insert(body.end(), {3u << 16 | OpStore, r0, rec0, 3u << 16 | OpStore, r1, rec1, 3u << 16 | OpStore, r2, rec2});
                const uint32_t pt = fresh();
                body.insert(body.end(), {5u << 16 | OpAccessChain, ptr_v3, pt, s, u(2), 3u << 16 | OpStore, pt, tint});
                for (uint32_t j = 0; j < 4; ++j) {
                    const uint32_t pc = fresh();
                    body.insert(body.end(), {5u << 16 | OpAccessChain, ptr_v4, pc, s, u(3 + j), 3u << 16 | OpStore, pc, cs[j]});
                }
                body.insert(body.end(), {2u << 16 | OpReturnValue, yes});
            }
            body.insert(body.end(), {2u << 16 | OpLabel, miss, 2u << 16 | OpReturnValue, no, 1u << 16 | OpFunctionEnd});
            case_fn.insert(case_fn.end(), body.begin(), body.end());
        }

        // kiln_surface_call(tag, s): the tag's hook, one block per hook module (the tags sharing one go to the same block)
        Words call_fn = head(*call);
        {
            const uint32_t tag = m_.word(call->params[0], 2), s = m_.word(call->params[1], 2);
            std::vector<uint32_t> per_hook(hooks), labels;
            for (uint32_t& l : per_hook) l = fresh();
            for (const CaseIn& c : cases) labels.push_back(per_hook[c.hook]);
            Words body;
            const uint32_t miss = open_switch(tag, uint_t, cases, labels, &body);
            for (size_t k = 0; k < hooks; ++k) {
                const uint32_t r = fresh();
                body.insert(body.end(), {2u << 16 | OpLabel, per_hook[k], 5u << 16 | OpFunctionCall, vec4, r, (*stubs)[k], s, 2u << 16 | OpReturnValue, r});
            }
            body.insert(body.end(), {2u << 16 | OpLabel, miss, 2u << 16 | OpReturnValue, null4, 1u << 16 | OpFunctionEnd});
            call_fn.insert(call_fn.end(), body.begin(), body.end());
        }

        // The ids only the two old bodies defined (their labels and results): a name or decoration of one would name nothing now.
        std::set<uint32_t> gone;
        for (const Function* fn : {cas, call})
            for (const Block& b : fn->blocks) {
                gone.insert(b.label);
                for (const Inst& in : b.body)
                    for (uint32_t k = 1; k < std::min<uint32_t>(in.wc, 3); ++k)
                        if (!m_.kind.count(m_.word(in, k))) gone.insert(m_.word(in, k));
            }
        // assemble: everything up to the first function as it is (less those names), the new globals, the functions (two of them written), the copies
        if (m_.funcs.empty()) return broken;
        Words o(m_.w, m_.w + 5);
        for (size_t i = 5; i < m_.funcs.front().def.at;) {
            const uint32_t op = m_.w[i] & 0xffff, wc = m_.w[i] >> 16;
            const bool names_gone = (op == OpName || op == OpDecorate || op == OpDecorateId || op == OpDecorateString) && wc >= 2 && gone.count(m_.w[i + 1]);
            if (!names_gone) o.insert(o.end(), m_.w + i, m_.w + i + wc);
            i += wc;
        }
        o.insert(o.end(), globals.begin(), globals.end());
        for (const Function& fn : m_.funcs) {
            if (fn.id == cas->id) { o.insert(o.end(), case_fn.begin(), case_fn.end()); continue; }
            if (fn.id == call->id) { o.insert(o.end(), call_fn.begin(), call_fn.end()); continue; }
            Words copy = head(fn);
            o.insert(o.end(), copy.begin(), copy.end());
            for (const Block& b : fn.blocks) {
                o.insert(o.end(), {2u << 16 | OpLabel, b.label});
                for (const Inst& in : b.body) o.insert(o.end(), m_.w + in.at, m_.w + in.at + in.wc);
            }
            o.push_back(1u << 16 | OpFunctionEnd);
        }
        o.insert(o.end(), copies.begin(), copies.end());
        o[3] = next_;
        *out = std::move(o);
        return "";
    }

private:
    SpvModule& m_;
    uint32_t next_ = 0;
    std::map<std::string, uint32_t> known_;  // a type or constant by what it says -> its id

    uint32_t fresh() { return next_++; }
    const Function* find(const char* prefix) const {
        for (const Function& f : m_.funcs) {
            const auto it = m_.names.find(f.id);
            if (it != m_.names.end() && it->second.rfind(prefix, 0) == 0) return &f;
        }
        return nullptr;
    }
    const Type* type(uint32_t id) const {
        const auto it = m_.types.find(id);
        return it == m_.types.end() ? nullptr : &it->second;
    }
    uint32_t pointee(uint32_t ptr) const {
        const Type* t = type(ptr);
        return t && t->op == OpTypePointer && t->w.size() == 2 && t->w[0] == kFunction ? t->w[1] : 0;
    }
    bool is_vector(uint32_t id, uint32_t n) const {
        const Type* t = type(id);
        return t && t->op == OpTypeVector && t->w.size() == 2 && t->w[1] == n;
    }
    static std::string key(uint32_t op, uint32_t result_type, const std::vector<uint32_t>& operands) {
        std::string k = std::to_string(op) + ":" + std::to_string(result_type);
        for (uint32_t x : operands) k += "," + std::to_string(x);
        return k;
    }
    // The base's types and constants, so what the cases need is declared once.
    void index(const Inst& g) {
        const uint32_t op = m_.op(g);
        if (op >= OpTypeVoid && op <= OpTypeFunction) {
            known_.emplace(key(op, 0, std::vector<uint32_t>(m_.w + g.at + 2, m_.w + g.at + g.wc)), m_.word(g, 1));
        } else if (op == OpConstantTrue || op == OpConstantFalse || op == OpConstant || op == OpConstantComposite || op == OpConstantNull) {
            known_.emplace(key(op, m_.word(g, 1), std::vector<uint32_t>(m_.w + g.at + 3, m_.w + g.at + g.wc)), m_.word(g, 2));
        }
    }
    // A type (result_type 0) or constant, declared once at the end of the globals.
    uint32_t value_or_type(uint32_t op, uint32_t result_type, std::vector<uint32_t> operands, Words* globals) {
        const std::string k = key(op, result_type, operands);
        const auto it = known_.find(k);
        if (it != known_.end()) return it->second;
        const uint32_t id = fresh();
        if (result_type) globals->insert(globals->end(), {static_cast<uint32_t>(3 + operands.size()) << 16 | op, result_type, id});
        else globals->insert(globals->end(), {static_cast<uint32_t>(2 + operands.size()) << 16 | op, id});
        globals->insert(globals->end(), operands.begin(), operands.end());
        known_[k] = id;
        return id;
    }
    // A function's OpFunction and parameters.
    Words head(const Function& f) const {
        Words o(m_.w + f.def.at, m_.w + f.def.at + f.def.wc);
        for (const Inst& p : f.params) o.insert(o.end(), m_.w + p.at, m_.w + p.at + p.wc);
        return o;
    }
    // The first block: load the tag, switch on it to labels[i] for cases[i].tag. Returns the miss block (the default and the merge).
    uint32_t open_switch(uint32_t tag_ptr, uint32_t uint_t, const std::vector<CaseIn>& cases, const std::vector<uint32_t>& labels, Words* body) {
        const uint32_t entry = fresh(), tag = fresh(), miss = fresh();
        body->insert(body->end(), {2u << 16 | OpLabel, entry, 4u << 16 | OpLoad, uint_t, tag, tag_ptr, 3u << 16 | OpSelectionMerge, miss, 0u});
        body->push_back(static_cast<uint32_t>(3 + 2 * cases.size()) << 16 | OpSwitch);
        body->insert(body->end(), {tag, miss});
        for (size_t i = 0; i < cases.size(); ++i) body->insert(body->end(), {cases[i].tag, labels[i]});
        return miss;
    }
};

// A mod's hook module of either kind (a particle's, a transparent material's), held to what both are held to before their own linking:
// its size, its Kiln stamp (one OpSourceExtension "<stamp><abi>" of this kind and this Kiln's ABI; another kind's stamp is refused with
// that kind's reason), then a strict parse and the Verifier. The kinds differ only in this table.
struct StampRefusal {
    const char* stamp;
    const char* why;
};
struct HookKind {
    const char* module;  // the size refusal's noun
    const char* name;    // the stamp's and the ABI's: "hook", "surface"
    const char* stamp;   // the stamp's prefix
    uint32_t abi;
    uint32_t oldest;     // the oldest ABI that still links
    const char* build;   // the kiln-vfxcook command that builds it
    const StampRefusal* others;
    size_t n_others;
};
constexpr StampRefusal kParticleOthers[] = {
    {"kiln-vfx-abi-", "is a whole particle module from an older Kiln (kiln-vfx-abi stamp): rebuild it with this Kiln's kiln-vfxcook shader build, which builds "
                      "hook modules"},
    {"kiln-vfx-surface-", "is a transparent material's surface hook (kiln-vfx-surface stamp): a particle takes a hook module built with kiln-vfxcook shader build"},
};
constexpr const char* kNotSurface =
    "is a particle hook module: a transparent material takes a surface hook, built with kiln-vfxcook surface build from kiln_surface_main.hlsl";
constexpr StampRefusal kSurfaceOthers[] = {{"kiln-vfx-hooks-", kNotSurface}, {"kiln-vfx-abi-", kNotSurface}};
constexpr HookKind kParticleHook{"a hook module", "hook", "kiln-vfx-hooks-", KILN_HOOKS_ABI, 1, "kiln-vfxcook shader build", kParticleOthers, 2};
constexpr HookKind kSurfaceHook{"a surface hook", "surface", "kiln-vfx-surface-", KILN_SURFACE_ABI, KILN_SURFACE_ABI, "kiln-vfxcook surface build", kSurfaceOthers, 2};

// *words keeps the words *hook was parsed over; out->abi and out->instructions are set.
std::string verify_hook(const uint8_t* data, size_t size, const HookKind& kind, Words* words, SpvModule* hook, HookLinkInfo* out) {
    if (!data || size < 20 || size % 4) return "not whole SPIR-V words";
    if (size > kMaxHookBytes) return std::string(kind.module) + " of " + std::to_string(size) + " bytes (at most " + std::to_string(kMaxHookBytes) + ")";
    words->assign(size / 4, 0);
    std::memcpy(words->data(), data, size);
    const Words& hw = *words;
    for (size_t i = 5; i < hw.size();) {
        const uint32_t op = hw[i] & 0xffff, wc = hw[i] >> 16;
        if (wc == 0 || i + wc > hw.size()) return "a broken instruction";
        if (op == OpSourceExtension && wc >= 2) {
            const std::string s = text_of(hw.data() + i + 1, wc - 1);
            if (s.rfind(kind.stamp, 0) == 0) {
                if (!out->abi.empty()) return std::string("has multiple Kiln ") + kind.name + " stamps";
                out->abi = printable(s.substr(std::strlen(kind.stamp)));
            } else {
                for (size_t k = 0; k < kind.n_others; ++k)
                    if (s.rfind(kind.others[k].stamp, 0) == 0) return kind.others[k].why;
            }
        }
        i += wc;
    }
    if (out->abi.empty()) return std::string("has no Kiln ") + kind.name + " stamp: build it with " + kind.build;
    bool known = false;
    for (uint32_t abi = kind.oldest; abi <= kind.abi; ++abi) known |= out->abi == std::to_string(abi);
    if (!known)
        return std::string("was built for ") + kind.name + " ABI " + out->abi + ", and this Kiln has " + kind.name + " ABI " + std::to_string(kind.abi) +
               ": rebuild it with this Kiln's " + kind.build;
    std::string why = hook->parse(words->data(), words->size(), Parse::Hook);
    if (!why.empty()) return why;
    for (const Function& f : hook->funcs) out->instructions += static_cast<uint32_t>(f.own);
    Verifier v(*hook);
    return v.run();
}

}  // namespace

std::string hook_abi_marker() { return "kiln-vfx-hooks-" + std::to_string(KILN_HOOKS_ABI); }

const ModuleInfo& linkable_sprite() {
    static const ModuleInfo info{"kiln_sprite_hooked", kHooked, sizeof kHooked, content_hash(kHooked, sizeof kHooked)};
    return info;
}

std::string link_hook_module(const uint8_t* data, size_t size, Bytes* linked, HookLinkInfo* info) {
    HookLinkInfo local;
    HookLinkInfo& out = info ? *info : local;
    out = HookLinkInfo{};
    if (linked) linked->clear();
    Words hw;
    SpvModule hook;
    std::string why = verify_hook(data, size, kParticleHook, &hw, &hook, &out);
    if (!why.empty()) return why;
    const ModuleInfo& wi = linkable_sprite();
    Words ww(wi.size / 4);
    std::memcpy(ww.data(), wi.data, wi.size);
    SpvModule wrap;
    if ((why = wrap.parse(ww.data(), ww.size())).size()) return "Kiln's linkable sprite doesn't parse (" + why + ")";
    Bytes result;
    // a module of hook ABI 1 (33.27 and before) knows a shorter KilnContext: it is handed a copy of that much
    Linker l(wrap, hook, out.abi == "1" ? kContextMembersAbi1 : 0);
    if ((why = l.run(&result, &out)).size()) return why;
    if ((why = check_module(result.data(), result.size())).size()) return "the linked module fails Kiln's own check (" + why + ")";
    out.linked_size = result.size();
    if (linked) *linked = std::move(result);
    return "";
}

std::string surface_abi_marker() { return "kiln-vfx-surface-" + std::to_string(KILN_SURFACE_ABI); }

const ModuleInfo& linkable_surface() {
    static const ModuleInfo info{"kiln_surface_linkable", kSurface, sizeof kSurface, content_hash(kSurface, sizeof kSurface)};
    return info;
}

namespace {

// One surface hook module, read and checked as a particle hook module is (verify_hook), under its own stamp and ABI.
std::string verify_surface_hook(const uint8_t* data, size_t size, Words* words, SpvModule* hook, HookLinkInfo* out) {
    return verify_hook(data, size, kSurfaceHook, words, hook, out);
}

// Validate the emitted words, including new results, calls, control flow and SSA, before either consumer gets them.
std::string check_surface_output(const Words& words, ModuleTarget target) {
    std::string why = check_module(reinterpret_cast<const uint8_t*>(words.data()), words.size() * 4, target);
    if (!why.empty()) return why;
    SpvModule done;
    const Parse mode = target == ModuleTarget::GridFragment ? Parse::GridFragment : Parse::SurfaceProbe;
    if ((why = done.parse(words.data(), words.size(), mode)).size()) return why;
    return Verifier(done, true).run();
}

// Kiln's surface module with these cases written and hooks[k] linked into the copy for hook k. infos[k]: what linking hook k found.
// "" or why not, and which hook it was (*failed).
std::string link_cases(const std::vector<CaseIn>& cases, const std::vector<SpvModule*>& hooks, Bytes* linked, std::vector<HookLinkInfo>* infos, size_t* failed) {
    const ModuleInfo& base = linkable_surface();
    Words bw(base.size / 4);
    std::memcpy(bw.data(), base.data, base.size);
    SpvModule bm;
    std::string why = bm.parse(bw.data(), bw.size());
    if (!why.empty()) return "Kiln's surface module doesn't parse (" + why + ")";
    Words cur;
    std::vector<uint32_t> stubs;
    SurfaceCases sc(bm);
    if ((why = sc.run(cases, hooks.size(), &cur, &stubs)).size()) return why;
    infos->assign(hooks.size(), HookLinkInfo{});
    for (size_t k = 0; k < hooks.size(); ++k) {
        SpvModule wrap;
        if ((why = wrap.parse(cur.data(), cur.size())).size()) return "Kiln's surface module with its cases doesn't parse (" + why + ")";
        Bytes result;
        Linker l(wrap, *hooks[k], 0, {Slot{stubs[k], "", "kiln_surface_hook(", "surface"}}, kSurfaceLink, kMaxSurfaceModuleBytes);
        if ((why = l.run(&result, &(*infos)[k])).size()) {
            *failed = k;
            return why;
        }
        cur.assign(result.size() / 4, 0);
        std::memcpy(cur.data(), result.data(), result.size());
    }
    if (cur[3] > kMaxSurfaceIdBound) return "the linked surface module needs more ids than SPIR-V allows (" + std::to_string(cur[3]) + ")";
    if ((why = check_surface_output(cur, ModuleTarget::SurfaceProbe)).size()) return "the linked surface module failed validation (" + why + ")";
    linked->resize(cur.size() * 4);
    std::memcpy(linked->data(), cur.data(), linked->size());
    return "";
}

}  // namespace

std::string check_surface_hook(const uint8_t* data, size_t size, HookLinkInfo* info, Bytes* linked) {
    HookLinkInfo local;
    HookLinkInfo& out = info ? *info : local;
    out = HookLinkInfo{};
    if (linked) linked->clear();
    Words words;
    SpvModule hook;
    std::string why = verify_surface_hook(data, size, &words, &hook, &out);
    if (!why.empty()) return why;
    // linked alone, as the only case of tag 1: what the cook links is checked the same way
    const uint32_t record[kGridWords] = {};
    const float tint[3] = {1, 1, 1}, constants[kSurfaceMaxConstants] = {};
    std::vector<HookLinkInfo> infos;
    Bytes result;
    size_t failed = 0;
    if ((why = link_cases({CaseIn{1, record, tint, constants, 0}}, {&hook}, &result, &infos, &failed)).size()) return why;
    const std::string abi = out.abi;
    const uint32_t instructions = out.instructions;
    out = infos[0];
    out.abi = abi;
    out.instructions = instructions;
    out.linked_size = result.size();
    if (linked) *linked = std::move(result);
    return "";
}

std::string link_surface_module(const std::vector<SurfaceCase>& cases, Bytes* linked, SurfaceLinkInfo* info) {
    SurfaceLinkInfo local;
    SurfaceLinkInfo& out = info ? *info : local;
    out = SurfaceLinkInfo{};
    linked->clear();
    if (cases.empty()) return "";
    std::set<uint32_t> tags;
    for (const SurfaceCase& c : cases) {
        if (c.tag == 0 || c.tag > kGridMaxTag) return c.owner + ": tag " + std::to_string(c.tag) + " is outside 1.." + std::to_string(kGridMaxTag) + " (Kiln's bug)";
        if (!tags.insert(c.tag).second) return c.owner + ": two transparent materials with tag " + std::to_string(c.tag) + " (Kiln's bug)";
    }
    // one copy per distinct hook module, in the order the cases first name them
    std::vector<size_t> first;  // case index that names hook k first
    std::vector<CaseIn> ins;
    for (size_t i = 0; i < cases.size(); ++i) {
        size_t k = 0;
        while (k < first.size() && cases[first[k]].hook != cases[i].hook) ++k;
        if (k == first.size()) first.push_back(i);
        ins.push_back(CaseIn{cases[i].tag, cases[i].record, cases[i].tint, cases[i].constants, k});
    }
    std::vector<Words> words(first.size());
    std::vector<SpvModule> modules(first.size());
    std::vector<SpvModule*> hooks;
    out.per_hook.assign(first.size(), HookLinkInfo{});
    for (size_t k = 0; k < first.size(); ++k) {
        const SurfaceCase& c = cases[first[k]];
        const std::string why = verify_surface_hook(c.hook.data(), c.hook.size(), &words[k], &modules[k], &out.per_hook[k]);
        if (!why.empty()) return c.owner + ": " + why;
        hooks.push_back(&modules[k]);
    }
    std::vector<HookLinkInfo> infos;
    size_t failed = 0;
    if (std::string why = link_cases(ins, hooks, linked, &infos, &failed); !why.empty()) {
        linked->clear();
        return (failed < first.size() ? cases[first[failed]].owner + ": " : std::string()) + why;
    }
    for (size_t k = 0; k < first.size(); ++k) {
        const std::string abi = out.per_hook[k].abi;
        const uint32_t instructions = out.per_hook[k].instructions;
        out.per_hook[k] = infos[k];
        out.per_hook[k].abi = abi;
        out.per_hook[k].instructions = instructions;
    }
    out.cases = static_cast<uint32_t>(cases.size());
    out.hooks = static_cast<uint32_t>(first.size());
    out.linked_size = linked->size();
    return "";
}


// ---- the game's Grid fragment shader, with Kiln's surface dispatch grafted in -------------------------------------------------------
// The game's transparent pass draws every Grid record with one fragment shader (docs/re/shaders.md 3): it reads the pixel's record from
// g_rfxMaterials (set 2, binding 0, 40-byte records) by a flat material index, draws its grid lines and writes one premultiplied colour,
// discarding it at alpha 0.01 or less. The graft keeps every instruction of it and adds, in its first block (uniform control flow):
// the record's ten words (bitcast), fwidth of world X/Z, and a call of kiln_surface_dispatch, taken from this start's surface module with
// everything it calls. Right after the shader's colour is made, a select takes the dispatch's colour where it hit: the alpha test and the
// store then see that colour, and a record that isn't Kiln's (the building grid's) draws bit for bit as before. The game's code is matched
// by its interface and the shape of those few places, not by its bytes; anything else is not_grid or refused, and the game's shader stays.
namespace {

constexpr uint32_t OpKill = 252, OpTerminateInvocation = 4416, OpFwidth = 209, OpCopyLogical = 400;
constexpr uint32_t kDecBlock = 2, kDecArrayStride = 6, kDecFlat = 14, kDecLocation = 30, kDecBinding = 33, kDecDescriptorSet = 34,
                   kDecOffset = 35, kDecNoContraction = 42;
constexpr uint32_t kFragment = 4;

// Operand kinds of one instruction of the game's fragment shader: what a hook module may hold, and derivatives, OpCopyLogical and the
// invocation's end. "" or why not.
std::string fs_layout(const uint32_t* w, uint32_t wc, std::string* k) {
    const uint32_t op = w[0] & 0xffff;
    if ((op >= 207 && op <= 215) || op == OpCopyLogical) {  // OpDPdx .. OpFwidthCoarse, OpCopyLogical
        if (wc != 4) return "a malformed instruction (opcode " + std::to_string(op) + ")";
        *k = "TRV";
        return "";
    }
    if (op == OpKill || op == OpTerminateInvocation || op == 5380 /*OpDemoteToHelperInvocation*/) {
        if (wc != 1) return "a malformed instruction (opcode " + std::to_string(op) + ")";
        k->clear();
        return "";
    }
    return layout(w, wc, true, k);
}

// The words of a NUL-terminated literal string at w (at most max words), its terminator included; 0: not terminated.
size_t string_words(const uint32_t* w, size_t max) {
    for (size_t i = 0; i < max; ++i)
        for (int b = 0; b < 4; ++b)
            if (((w[i] >> (8 * b)) & 0xff) == 0) return i + 1;
    return 0;
}

class Grafter {
public:
    Grafter(SpvModule& fs, SpvModule& sm) : f_(fs), s_(sm) {}

    GridGraftInfo run(Words* out) {
        GridGraftInfo info;
        info.why = match();
        if (!info.why.empty()) {
            info.verdict = GridGraft::not_grid;
            return info;
        }
        info.verdict = GridGraft::refused;
        if ((info.why = body()).size() || (info.why = dispatch()).size() || (info.why = emit(out)).size()) {
            out->clear();
            return info;
        }
        info.verdict = GridGraft::grafted;
        info.functions = static_cast<uint32_t>(std::count(reach_.begin(), reach_.end(), 1));
        info.privates = static_cast<uint32_t>(privates_.size());
        info.bound = next_;
        return info;
    }

private:
    SpvModule& f_;
    SpvModule& s_;
    // the game's shader
    std::map<uint32_t, std::map<uint32_t, uint32_t>> dec_;                        // id -> decoration -> first operand (or 1)
    std::map<std::pair<uint32_t, uint32_t>, std::map<uint32_t, uint32_t>> mdec_;  // (struct, member) -> decoration -> operand
    std::map<uint32_t, const Inst*> var_;                                         // global variables by id
    uint32_t entry_ = 0, idx_ = 0, xz_ = 0, out_ = 0, buffer_ = 0, record_t_ = 0, f32_ = 0, v4_ = 0;
    const Function* e_ = nullptr;
    std::vector<std::vector<std::string>> kinds_;  // per block of the entry, per instruction
    uint32_t xz_value_ = 0, xz_t_ = 0, record_ = 0, color_ = 0;
    size_t insert_at_ = 0;                        // in the entry's first block: the dispatch goes before this instruction
    size_t color_block_ = 0, color_at_ = 0;       // where the colour is made
    // the surface module
    uint32_t dispatch_ = 0;
    std::vector<uint32_t> params_;                // the dispatch's parameter types (pointers to Function memory)
    std::vector<uint8_t> reach_;
    // the result
    uint32_t next_ = 0;
    std::unordered_map<uint32_t, uint32_t> map_;  // surface module id -> result id
    std::map<std::string, uint32_t> type_table_;
    std::vector<uint32_t> privates_;
    Words globals_, functions_;
    uint32_t glsl_ = 0;
    bool new_glsl_ = false;

    uint32_t fresh() { return next_++; }
    uint32_t mapped(uint32_t sid) {
        const auto it = map_.find(sid);
        if (it != map_.end()) return it->second;
        const uint32_t id = fresh();
        map_[sid] = id;
        return id;
    }
    static std::string key(uint32_t op, const uint32_t* w, size_t n) {
        std::string k = std::to_string(op);
        for (size_t i = 0; i < n; ++i) k += "," + std::to_string(w[i]);
        return k;
    }
    uint32_t type_id(uint32_t op, std::vector<uint32_t> operands) {
        const std::string k = key(op, operands.data(), operands.size());
        const auto it = type_table_.find(k);
        if (it != type_table_.end()) return it->second;
        const uint32_t id = fresh();
        globals_.push_back(static_cast<uint32_t>(2 + operands.size()) << 16 | op);
        globals_.push_back(id);
        globals_.insert(globals_.end(), operands.begin(), operands.end());
        type_table_[k] = id;
        return id;
    }

    // ---- types of a module, structurally
    static const Type* type(const SpvModule& m, uint32_t id) {
        const auto it = m.types.find(id);
        return it == m.types.end() ? nullptr : &it->second;
    }
    static bool f32(const SpvModule& m, uint32_t id) {
        const Type* t = type(m, id);
        return t && t->op == OpTypeFloat && t->w.size() == 1 && t->w[0] == 32;
    }
    static bool u32(const SpvModule& m, uint32_t id) {
        const Type* t = type(m, id);
        return t && t->op == OpTypeInt && t->w.size() == 2 && t->w[0] == 32 && t->w[1] == 0;
    }
    static bool boolean(const SpvModule& m, uint32_t id) {
        const Type* t = type(m, id);
        return t && t->op == OpTypeBool;
    }
    static bool vec(const SpvModule& m, uint32_t id, bool (*comp)(const SpvModule&, uint32_t), uint32_t n) {
        const Type* t = type(m, id);
        return t && t->op == OpTypeVector && t->w.size() == 2 && t->w[1] == n && comp(m, t->w[0]);
    }
    // the pointee of a pointer type in storage class sc, or 0
    static uint32_t pointee(const SpvModule& m, uint32_t id, uint32_t sc) {
        const Type* t = type(m, id);
        return t && t->op == OpTypePointer && t->w.size() == 2 && t->w[0] == sc ? t->w[1] : 0;
    }
    uint32_t decoration(uint32_t id, uint32_t d) const {
        const auto it = dec_.find(id);
        if (it == dec_.end()) return UINT32_MAX;
        const auto jt = it->second.find(d);
        return jt == it->second.end() ? UINT32_MAX : jt->second;
    }
    uint32_t member_decoration(uint32_t id, uint32_t member, uint32_t d) const {
        const auto it = mdec_.find({id, member});
        if (it == mdec_.end()) return UINT32_MAX;
        const auto jt = it->second.find(d);
        return jt == it->second.end() ? UINT32_MAX : jt->second;
    }

    // ---- is it the Grid shader: one fragment entry point whose interface is exactly the Grid pass's
    std::string match() {
        if (f_.entries.size() != 1) return "not one entry point";
        const Inst& ep = f_.entries[0];
        if (ep.wc < 4 || f_.word(ep, 1) != kFragment) return "not a fragment shader";
        entry_ = f_.word(ep, 2);
        const size_t nw = string_words(f_.w + ep.at + 3, ep.wc - 3);
        if (!nw) return "a broken entry point";
        std::vector<uint32_t> iface(f_.w + ep.at + 3 + nw, f_.w + ep.at + ep.wc);
        for (const Inst& a : f_.annotations) {
            const uint32_t op = f_.op(a);
            if (op == OpDecorate && a.wc >= 3) dec_[f_.word(a, 1)].emplace(f_.word(a, 2), a.wc >= 4 ? f_.word(a, 3) : 1u);
            if (op == OpMemberDecorate && a.wc >= 4) mdec_[{f_.word(a, 1), f_.word(a, 2)}].emplace(f_.word(a, 3), a.wc >= 5 ? f_.word(a, 4) : 1u);
        }
        for (const Inst& g : f_.globals)
            if (f_.op(g) == OpVariable && g.wc >= 4) var_[f_.word(g, 2)] = &g;
        if (iface.size() != 4) return "an interface of " + std::to_string(iface.size()) + " variables (the Grid shader's has 4)";
        for (uint32_t id : iface) {
            const auto it = var_.find(id);
            if (it == var_.end()) return "an interface id that is no variable";
            const uint32_t ptr = f_.word(*it->second, 1), sc = f_.word(*it->second, 3);
            const uint32_t to = pointee(f_, ptr, sc);
            if (sc == kInput && u32(f_, to) && decoration(id, kDecFlat) != UINT32_MAX && decoration(id, kDecLocation) == 0) idx_ = id;
            else if (sc == kInput && vec(f_, to, f32, 2) && decoration(id, kDecLocation) == 1) xz_ = id;
            else if (sc == kOutput && vec(f_, to, f32, 4) && decoration(id, kDecLocation) == 0) out_ = id;
            else if (sc == kStorageBuffer && decoration(id, kDecDescriptorSet) == 2 && decoration(id, kDecBinding) == 0) buffer_ = id;
            else return "an interface variable the Grid shader doesn't have";
        }
        if (!idx_ || !xz_ || !out_ || !buffer_) return "not the Grid shader's interface";
        // g_rfxMaterials: a Block of one runtime array of 40-byte records {f32 @0, f32 @4, float4 @8, float4 @24}
        const uint32_t block = pointee(f_, f_.word(*var_.at(buffer_), 1), kStorageBuffer);
        const Type* bt = type(f_, block);
        if (!bt || bt->op != OpTypeStruct || bt->w.size() != 1 || decoration(block, kDecBlock) == UINT32_MAX || member_decoration(block, 0, kDecOffset) != 0)
            return "set 2 binding 0 isn't the Grid records' block";
        const Type* rt = type(f_, bt->w[0]);
        if (!rt || rt->op != OpTypeRuntimeArray || rt->w.size() != 1 || decoration(bt->w[0], kDecArrayStride) != 40) return "set 2 binding 0 isn't 40-byte records";
        record_t_ = rt->w[0];
        const Type* r = type(f_, record_t_);
        if (!r || r->op != OpTypeStruct || r->w.size() != 4 || !f32(f_, r->w[0]) || !f32(f_, r->w[1]) || !vec(f_, r->w[2], f32, 4) || r->w[3] != r->w[2])
            return "a record that isn't the Grid material's (f32, f32, float4, float4)";
        const uint32_t offsets[4] = {0, 4, 8, 24};
        for (uint32_t k = 0; k < 4; ++k)
            if (member_decoration(record_t_, k, kDecOffset) != offsets[k]) return "a record that isn't the Grid material's layout";
        f32_ = r->w[0];
        v4_ = r->w[2];
        return "";
    }

    // ---- its code: the record's load and the colour's store, in shapes the graft knows
    std::string body() {
        const auto fi = f_.func_index.find(entry_);
        if (fi == f_.func_index.end()) return "no entry function";
        e_ = &f_.funcs[fi->second];
        if (!e_->params.empty() || !type(f_, e_->ret) || type(f_, e_->ret)->op != OpTypeVoid) return "an entry function with parameters or a result";
        kinds_.resize(e_->blocks.size());
        uint32_t stores = 0;
        for (size_t b = 0; b < e_->blocks.size(); ++b)
            for (const Inst& in : e_->blocks[b].body) {
                std::string k;
                if (std::string why = fs_layout(f_.w + in.at, in.wc, &k); !why.empty()) return "an instruction the graft doesn't read (" + why + ")";
                const uint32_t op = f_.op(in);
                if (op == OpLoopMerge) return "a loop";
                for (size_t i = 0; i < k.size(); ++i)
                    if (k[i] == 'V' && f_.word(in, static_cast<uint32_t>(i + 1)) == out_) {
                        if (op != OpStore || i != 0) return "a colour written another way than one store";
                        ++stores;
                        color_ = f_.word(in, 2);
                    }
                kinds_[b].push_back(std::move(k));
            }
        if (stores != 1) return std::to_string(stores) + " stores of the colour (the graft knows one)";
        // the first block: the index and world X/Z loaded, the record loaded through g_rfxMaterials[0][index]
        const Block& b0 = e_->blocks[0];
        uint32_t index = 0, chain = 0;
        size_t xz_at = SIZE_MAX, record_at = SIZE_MAX;
        for (size_t i = 0; i < b0.body.size(); ++i) {
            const Inst& in = b0.body[i];
            const uint32_t op = f_.op(in);
            if (op == OpLoad && in.wc == 4 && f_.word(in, 3) == idx_ && !index) index = f_.word(in, 2);
            else if (op == OpLoad && in.wc == 4 && f_.word(in, 3) == xz_ && xz_at == SIZE_MAX) xz_t_ = f_.word(in, 1), xz_value_ = f_.word(in, 2), xz_at = i;
            else if ((op == OpAccessChain || op == OpInBoundsAccessChain) && in.wc == 6 && f_.word(in, 3) == buffer_ && index && f_.word(in, 5) == index &&
                     f_.constant.count(f_.word(in, 4)) && f_.constant.at(f_.word(in, 4)) == 0 && !chain)
                chain = f_.word(in, 2);
            else if (op == OpLoad && in.wc == 4 && chain && f_.word(in, 3) == chain && f_.word(in, 1) == record_t_ && record_at == SIZE_MAX)
                record_ = f_.word(in, 2), record_at = i;
        }
        if (xz_at == SIZE_MAX || record_at == SIZE_MAX) return "no record read the graft knows in the first block";
        insert_at_ = std::max(xz_at, record_at) + 1;
        // where the colour is made: after the dispatch, and of the output's type
        bool found = false;
        for (size_t b = 0; b < e_->blocks.size() && !found; ++b)
            for (size_t i = 0; i < e_->blocks[b].body.size(); ++i)
                if (kinds_[b][i].size() >= 2 && kinds_[b][i][1] == 'R' && f_.word(e_->blocks[b].body[i], 2) == color_) {
                    if (f_.word(e_->blocks[b].body[i], 1) != v4_) return "a colour that isn't a float4";
                    if (b == 0 && i < insert_at_) return "a colour made before the record is read";
                    color_block_ = b, color_at_ = i, found = true;
                    // All phis must stay together at the start of their block. The select follows the entire group.
                    const auto& body = e_->blocks[b].body;
                    while (color_at_ + 1 < body.size() && f_.op(body[color_at_ + 1]) == OpPhi) ++color_at_;
                    break;
                }
        if (!found) return "a colour that isn't made in the shader's code";
        return "";
    }

    // ---- the surface module: kiln_surface_dispatch, its signature, what it reaches
    std::string dispatch() {
        if (s_.version > f_.version) return "Kiln's surface module is a newer SPIR-V than the game's shader";
        for (const Inst& c : s_.caps) {
            bool have = false;
            for (const Inst& fc : f_.caps) have |= f_.word(fc, 1) == s_.word(c, 1);
            if (!have) return "Kiln's surface module needs capability " + std::to_string(s_.word(c, 1)) + ", which the game's shader doesn't declare";
        }
        for (const Function& fn : s_.funcs) {
            const auto it = s_.names.find(fn.id);
            if (it != s_.names.end() && it->second.rfind("kiln_surface_dispatch(", 0) == 0) {
                if (dispatch_) return "two kiln_surface_dispatch in Kiln's surface module (Kiln's bug)";
                dispatch_ = fn.id;
            }
        }
        if (!dispatch_) return "Kiln's surface module has no kiln_surface_dispatch (Kiln's bug)";
        const Function& d = s_.funcs[s_.func_index.at(dispatch_)];
        const Type* ft = type(s_, d.type);
        if (!ft || ft->op != OpTypeFunction || ft->w.size() != 7 || !boolean(s_, ft->w[0])) return "kiln_surface_dispatch has another signature (Kiln's bug)";
        const uint32_t kFunctionSc = kFunction;
        const bool ok = vec(s_, pointee(s_, ft->w[1], kFunctionSc), u32, 4) && vec(s_, pointee(s_, ft->w[2], kFunctionSc), u32, 4) &&
                        vec(s_, pointee(s_, ft->w[3], kFunctionSc), u32, 2) && vec(s_, pointee(s_, ft->w[4], kFunctionSc), f32, 2) &&
                        vec(s_, pointee(s_, ft->w[5], kFunctionSc), f32, 2) && vec(s_, pointee(s_, ft->w[6], kFunctionSc), f32, 4);
        if (!ok) return "kiln_surface_dispatch has another signature (Kiln's bug)";
        params_.assign(ft->w.begin() + 1, ft->w.end());
        // what it calls, from the bodies (the callee is word 3 of OpFunctionCall)
        reach_.assign(s_.funcs.size(), 0);
        std::vector<size_t> todo{s_.func_index.at(dispatch_)};
        while (!todo.empty()) {
            const size_t i = todo.back();
            todo.pop_back();
            if (reach_[i]) continue;
            reach_[i] = 1;
            for (const Block& b : s_.funcs[i].blocks)
                for (const Inst& in : b.body)
                    if (s_.op(in) == OpFunctionCall && in.wc >= 4) {
                        const auto it = s_.func_index.find(s_.word(in, 3));
                        if (it == s_.func_index.end()) return "a call of no function in Kiln's surface module (Kiln's bug)";
                        todo.push_back(it->second);
                    }
        }
        return "";
    }

    std::string emit(Words* out) {
        next_ = f_.bound;
        // the game's types, for the surface module's to be found in (decorated aggregates stay its own)
        for (const Inst& g : f_.globals) {
            const uint32_t op = f_.op(g);
            if (op < OpTypeVoid || op > OpTypeFunction) continue;
            const uint32_t id = f_.word(g, 1);
            if (dec_.count(id) && (op == OpTypeStruct || op == OpTypeArray || op == OpTypeRuntimeArray)) continue;
            type_table_[key(op, f_.w + g.at + 2, g.wc - 2)] = id;
        }
        if (s_.glsl) {
            glsl_ = f_.glsl ? f_.glsl : fresh();
            new_glsl_ = !f_.glsl;
            map_[s_.glsl] = glsl_;
        }
        // 1. what the reached functions name, and what they define themselves
        std::set<uint32_t> needed, locals;
        std::vector<std::vector<std::vector<std::string>>> kinds(s_.funcs.size());
        for (size_t i = 0; i < s_.funcs.size(); ++i) {
            if (!reach_[i]) continue;
            const Function& fn = s_.funcs[i];
            needed.insert(fn.ret);
            needed.insert(fn.type);
            for (const Inst& p : fn.params) needed.insert(s_.word(p, 1)), locals.insert(s_.word(p, 2));
            kinds[i].resize(fn.blocks.size());
            for (size_t b = 0; b < fn.blocks.size(); ++b) {
                locals.insert(fn.blocks[b].label);
                for (const Inst& in : fn.blocks[b].body) {
                    std::string k;
                    if (std::string why = layout(s_.w + in.at, in.wc, true, &k); !why.empty())
                        return "Kiln's surface module holds what the graft doesn't read (" + why + "; Kiln's bug)";
                    for (size_t j = 0; j < k.size(); ++j) {
                        const uint32_t id = s_.word(in, static_cast<uint32_t>(j + 1));
                        if (k[j] == 'T' || k[j] == 'V') needed.insert(id);
                        if (k[j] == 'R') locals.insert(id);
                    }
                    kinds[i][b].push_back(std::move(k));
                }
            }
        }
        // 2. the globals they name, and what those name
        struct Global {
            const Inst* in;
            std::string kinds;
        };
        std::map<uint32_t, Global> sglobal;
        for (const Inst& g : s_.globals) {
            std::string k;
            if (!layout(s_.w + g.at, g.wc, false, &k).empty()) continue;  // a global the graft can't read: an error only if it is needed (below)
            const size_t r = k.find('R');
            if (r != std::string::npos) sglobal[s_.word(g, static_cast<uint32_t>(r + 1))] = Global{&g, k};
        }
        for (bool more = true; more;) {
            more = false;
            for (const auto& [id, g] : sglobal) {
                if (!needed.count(id)) continue;
                for (size_t j = 0; j < g.kinds.size(); ++j)
                    if ((g.kinds[j] == 'T' || g.kinds[j] == 'V') && needed.insert(s_.word(*g.in, static_cast<uint32_t>(j + 1))).second) more = true;
            }
        }
        for (uint32_t id : needed)
            if (!locals.count(id) && !sglobal.count(id))
                return "kiln_surface_dispatch reaches id " + std::to_string(id) + ", which the graft can't take (Kiln's bug)";
        for (const Inst& g : s_.globals) {
            std::string k;
            if (!layout(s_.w + g.at, g.wc, false, &k).empty()) continue;
            const size_t r = k.find('R');
            if (r == std::string::npos) continue;
            const uint32_t rid = s_.word(g, static_cast<uint32_t>(r + 1));
            if (!needed.count(rid)) continue;
            const uint32_t op = s_.op(g);
            Words ins(s_.w + g.at, s_.w + g.at + g.wc);
            for (size_t j = 0; j < k.size(); ++j)
                if (k[j] == 'T' || k[j] == 'V') ins[j + 1] = mapped(ins[j + 1]);
            if (op >= OpTypeVoid && op <= OpTypeFunction) {
                const std::string kk = key(op, ins.data() + 2, g.wc - 2);
                const auto found = type_table_.find(kk);
                if (found != type_table_.end() && !map_.count(rid)) {
                    map_[rid] = found->second;
                    continue;
                }
                ins[1] = mapped(rid);
                type_table_.emplace(kk, ins[1]);
                globals_.insert(globals_.end(), ins.begin(), ins.end());
                continue;
            }
            if (op == OpVariable) {
                if (s_.word(g, 3) != kPrivate) return "kiln_surface_dispatch reaches a variable that isn't private (Kiln's bug)";
                privates_.push_back(mapped(rid));
            }
            ins[r + 1] = mapped(rid);
            globals_.insert(globals_.end(), ins.begin(), ins.end());
        }
        // 3. the functions themselves
        Words fns;
        for (size_t i = 0; i < s_.funcs.size(); ++i) {
            if (!reach_[i]) continue;
            const Function& fn = s_.funcs[i];
            Words def(s_.w + fn.def.at, s_.w + fn.def.at + fn.def.wc);
            def[1] = mapped(def[1]);
            def[2] = mapped(def[2]);
            def[4] = mapped(def[4]);
            fns.insert(fns.end(), def.begin(), def.end());
            for (const Inst& p : fn.params) fns.insert(fns.end(), {3u << 16 | OpFunctionParameter, mapped(s_.word(p, 1)), mapped(s_.word(p, 2))});
            for (size_t b = 0; b < fn.blocks.size(); ++b) {
                fns.insert(fns.end(), {2u << 16 | OpLabel, mapped(fn.blocks[b].label)});
                for (size_t n = 0; n < fn.blocks[b].body.size(); ++n) {
                    const Inst& in = fn.blocks[b].body[n];
                    const std::string& k = kinds[i][b][n];
                    Words ins(s_.w + in.at, s_.w + in.at + in.wc);
                    for (size_t j = 0; j < k.size(); ++j)
                        if (k[j] == 'T' || k[j] == 'V' || k[j] == 'L' || k[j] == 'F' || k[j] == 'X' || k[j] == 'R') ins[j + 1] = mapped(ins[j + 1]);
                    fns.insert(fns.end(), ins.begin(), ins.end());
                }
            }
            fns.push_back(1u << 16 | OpFunctionEnd);
        }

        // the shader's new values: the record's words, fwidth, the call, the select
        const uint32_t u32t = type_id(OpTypeInt, {32, 0}), boolt = type_id(OpTypeBool, {});
        const uint32_t uv2 = type_id(OpTypeVector, {u32t, 2}), uv4 = type_id(OpTypeVector, {u32t, 4}), v2 = xz_t_;
        const uint32_t bv4 = type_id(OpTypeVector, {boolt, 4});
        std::vector<uint32_t> vars;
        Words head;  // the first block's variables
        for (uint32_t p : params_) {
            vars.push_back(fresh());
            head.insert(head.end(), {4u << 16 | OpVariable, mapped(p), vars.back(), kFunction});
        }
        Words call;
        const uint32_t a = fresh(), l = fresh(), c0 = fresh(), c1 = fresh(), au = fresh(), lu = fresh(), c0u = fresh(), c1u = fresh();
        const uint32_t c0xy = fresh(), w0 = fresh(), w1 = fresh(), w2 = fresh(), fw = fresh(), hit = fresh(), color = fresh(), hit4 = fresh();
        call.insert(call.end(), {5u << 16 | OpCompositeExtract, f32_, a, record_, 0u});
        call.insert(call.end(), {5u << 16 | OpCompositeExtract, f32_, l, record_, 1u});
        call.insert(call.end(), {5u << 16 | OpCompositeExtract, v4_, c0, record_, 2u});
        call.insert(call.end(), {5u << 16 | OpCompositeExtract, v4_, c1, record_, 3u});
        call.insert(call.end(), {4u << 16 | OpBitcast, u32t, au, a});
        call.insert(call.end(), {4u << 16 | OpBitcast, u32t, lu, l});
        call.insert(call.end(), {4u << 16 | OpBitcast, uv4, c0u, c0});
        call.insert(call.end(), {4u << 16 | OpBitcast, uv4, c1u, c1});
        call.insert(call.end(), {7u << 16 | OpVectorShuffle, uv2, c0xy, c0u, c0u, 0u, 1u});
        call.insert(call.end(), {6u << 16 | OpCompositeConstruct, uv4, w0, au, lu, c0xy});
        call.insert(call.end(), {9u << 16 | OpVectorShuffle, uv4, w1, c0u, c1u, 2u, 3u, 4u, 5u});
        call.insert(call.end(), {7u << 16 | OpVectorShuffle, uv2, w2, c1u, c1u, 2u, 3u});
        call.insert(call.end(), {4u << 16 | OpFwidth, v2, fw, xz_value_});
        const uint32_t args[5] = {w0, w1, w2, xz_value_, fw};
        for (int i = 0; i < 5; ++i) call.insert(call.end(), {3u << 16 | OpStore, vars[i], args[i]});
        call.insert(call.end(), {10u << 16 | OpFunctionCall, boolt, hit, mapped(dispatch_), vars[0], vars[1], vars[2], vars[3], vars[4], vars[5]});
        call.insert(call.end(), {4u << 16 | OpLoad, v4_, color, vars[5]});
        call.insert(call.end(), {7u << 16 | OpCompositeConstruct, bv4, hit4, hit, hit, hit, hit});
        const uint32_t chosen = fresh();
        const Words select = {6u << 16 | OpSelect, v4_, chosen, hit4, color, color_};
        // the dispatch's result type is the surface module's bool, mapped onto the game's (or emitted) one
        const Function& d = s_.funcs[s_.func_index.at(dispatch_)];
        if (mapped(d.ret) != boolt) return "kiln_surface_dispatch's bool didn't map onto the shader's (Kiln's bug)";

        // assemble
        Words o(f_.w, f_.w + 5);
        bool imported = false;
        for (size_t i = 5; i < f_.n;) {
            const uint32_t op = f_.w[i] & 0xffff, wc = f_.w[i] >> 16;
            if (op == OpMemoryModel && new_glsl_ && !imported) {
                o.insert(o.end(), {6u << 16 | OpExtInstImport, glsl_, 0x4c534c47u, 0x6474732eu, 0x3035342eu, 0u});  // "GLSL.std.450"
                imported = true;
            }
            if (op == OpEntryPoint) {
                Words ep(f_.w + i, f_.w + i + wc);
                if (f_.version >= 0x00010400u) ep.insert(ep.end(), privates_.begin(), privates_.end());  // 1.4: every global the entry reaches
                ep[0] = static_cast<uint32_t>(ep.size()) << 16 | OpEntryPoint;
                o.insert(o.end(), ep.begin(), ep.end());
            } else if (is_head_op(op)) {
                o.insert(o.end(), f_.w + i, f_.w + i + wc);
            } else {
                break;
            }
            i += wc;
        }
        // NoContraction on the surface module's values keeps its arithmetic as Kiln's tests ran it
        for (const Inst& an : s_.annotations)
            if (s_.op(an) == OpDecorate && an.wc == 3 && s_.word(an, 2) == kDecNoContraction && map_.count(s_.word(an, 1)))
                o.insert(o.end(), {3u << 16 | OpDecorate, map_.at(s_.word(an, 1)), kDecNoContraction});
        for (const Inst& g : f_.globals) o.insert(o.end(), f_.w + g.at, f_.w + g.at + g.wc);
        o.insert(o.end(), globals_.begin(), globals_.end());
        for (const Function& fn : f_.funcs) {
            o.insert(o.end(), f_.w + fn.def.at, f_.w + fn.def.at + fn.def.wc);
            for (const Inst& p : fn.params) o.insert(o.end(), f_.w + p.at, f_.w + p.at + p.wc);
            const bool entry = fn.id == entry_;
            bool after = false;  // past the colour: its uses take the chosen one
            for (size_t b = 0; b < fn.blocks.size(); ++b) {
                o.insert(o.end(), {2u << 16 | OpLabel, fn.blocks[b].label});
                if (entry && b == 0) o.insert(o.end(), head.begin(), head.end());
                for (size_t i = 0; i < fn.blocks[b].body.size(); ++i) {
                    const Inst& in = fn.blocks[b].body[i];
                    if (entry && b == 0 && i == insert_at_) o.insert(o.end(), call.begin(), call.end());
                    Words ins(f_.w + in.at, f_.w + in.at + in.wc);
                    if (entry && after)
                        for (size_t j = 0; j < kinds_[b][i].size(); ++j)
                            if (kinds_[b][i][j] == 'V' && ins[j + 1] == color_) ins[j + 1] = chosen;
                    o.insert(o.end(), ins.begin(), ins.end());
                    if (entry && b == color_block_ && i == color_at_) {
                        o.insert(o.end(), select.begin(), select.end());
                        after = true;
                    }
                }
            }
            o.push_back(1u << 16 | OpFunctionEnd);
        }
        o.insert(o.end(), fns.begin(), fns.end());
        o[3] = next_;
        if (next_ > kMaxSurfaceIdBound) return "the grafted shader needs more ids than SPIR-V allows (" + std::to_string(next_) + ")";
        if ((o.size() - f_.n) * 4 > kMaxSurfaceModuleBytes) return "the grafted shader would be larger than " + std::to_string(kMaxSurfaceModuleBytes) + " bytes";
        if (std::string why = check_surface_output(o, ModuleTarget::GridFragment); !why.empty()) return "the grafted shader failed validation (" + why + ")";
        *out = std::move(o);
        return "";
    }
};

}  // namespace

GridGraftInfo graft_grid_surface(const uint32_t* fs, size_t fs_words, const uint8_t* surface, size_t surface_size, std::vector<uint32_t>* out) {
    GridGraftInfo info;
    out->clear();
    try {
        SpvModule f;
        if (!fs || fs_words < 5) {
            info.why = "not SPIR-V";
            return info;
        }
        if (std::string why = f.parse(fs, fs_words); !why.empty()) {
            info.why = why;
            return info;
        }
        if (!surface || surface_size < 20 || surface_size % 4 || surface_size > kMaxSurfaceModuleBytes) {
            info.verdict = GridGraft::refused;
            info.why = "no surface module to graft";
            return info;
        }
        Words sw(surface_size / 4);
        std::memcpy(sw.data(), surface, surface_size);
        SpvModule s;
        if (std::string why = s.parse(sw.data(), sw.size()); !why.empty()) {
            // the interface decides whether this is the Grid shader at all; the module's fault is a refusal of a Grid shader only
            Grafter probe(f, s);
            Words ignored;
            info = probe.run(&ignored);
            if (info.verdict != GridGraft::not_grid) info = GridGraftInfo{GridGraft::refused, "Kiln's surface module doesn't parse (" + why + ")"};
            return info;
        }
        Grafter g(f, s);
        return g.run(out);
    } catch (const std::bad_alloc&) {
        throw;
    } catch (const std::exception& e) {
        out->clear();
        return GridGraftInfo{GridGraft::refused, std::string("the graft failed (") + e.what() + ")"};
    }
}

}  // namespace kvb
