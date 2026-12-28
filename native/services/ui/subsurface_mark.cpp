// SPDX-License-Identifier: MIT
// Add the mark immediately before the six model output stores. See vfx/cook/subsurface.h for the reference.
#include "subsurface_mark.h"
#include "mesh_glow_patch.h"
#include "../vfx/cook/subsurface.h"

#include <algorithm>
#include <bit>
#include <cstdio>
#include <cstring>
#include <initializer_list>

namespace kui::subsurface {
namespace {

using namespace kvb::subsurface;
using Words = std::vector<uint32_t>;
using Id = uint32_t;
using Inst = const uint32_t*;

// kiln-game-value: kept: keen::PbrRfxRenderMaterial, checked against the shader's layout before any rewrite.
constexpr uint32_t kStride = 244, kFlags = 240, kTranslucency = 160;
constexpr uint32_t kMagic = 0x07230203, kMaxWords = 1u << 22, kMaxBound = 1u << 18;
constexpr uint32_t kStorageBuffer = 12, kOutput = 3, kFragment = 4;
// kiln-game-value: not a game value: SPIR-V decoration and GLSL.std.450 numbers
constexpr uint32_t kArrayStride = 6, kLocation = 30, kOffset = 35, kNClamp = 81;

enum : uint32_t {
    OpExtInstImport = 11, OpExtInst = 12, OpEntryPoint = 15, OpTypeVoid = 19, OpTypeBool = 20,
    OpTypeInt = 21, OpTypeFloat = 22, OpTypeVector = 23, OpTypeArray = 28, OpTypeRuntimeArray = 29,
    OpTypeStruct = 30, OpTypePointer = 32, OpTypeFunction = 33, OpConstant = 43, OpFunction = 54,
    OpFunctionEnd = 56, OpVariable = 59, OpLoad = 61, OpStore = 62, OpAccessChain = 65,
    OpDecorate = 71, OpMemberDecorate = 72, OpCompositeConstruct = 80, OpCompositeExtract = 81,
    OpCompositeInsert = 82, OpConvertFToU = 109, OpConvertUToF = 112, OpBitcast = 124, OpIAdd = 128,
    OpFAdd = 129, OpFSub = 131, OpFMul = 133, OpLogicalAnd = 167, OpSelect = 169, OpIEqual = 170,
    OpINotEqual = 171, OpShiftRightLogical = 194, OpShiftLeftLogical = 196, OpBitwiseOr = 197,
    OpBitwiseAnd = 199, OpPhi = 245, OpLabel = 248, OpKill = 252, OpReturn = 253, OpReturnValue = 254,
    OpCopyLogical = 400,
};

uint32_t op(Inst x) { return x[0] & 0xffff; }
uint32_t count(Inst x) { return x[0] >> 16; }
bool is(Inst x, uint32_t code, uint32_t size) { return x && op(x) == code && count(x) == size; }

bool header(Inst w, size_t n) {
    // Selecting a vector on a scalar condition requires SPIR-V 1.4.
    return w && n >= 5 && n <= kMaxWords && w[0] == kMagic && w[1] >= 0x10400 && w[1] <= 0x10600 &&
           w[3] && w[3] <= kMaxBound && !w[4];
}

struct Site {
    Inst function = nullptr, stores = nullptr;
    Id glsl = 0, boolean = 0, u = 0, f = 0, u4 = 0;
    Id material = 0, pair = 0, flags = 0, t = 0, bytes = 0, glow = 0;
};

struct Match {
    Inst begin, end;
    std::vector<Inst> defs;
    Site s;
    Inst first_block_end = nullptr;
    Id array = 0, instances = 0;

    Match(Inst w, size_t n) : begin(w + 5), end(w + n), defs(w[3]) {}

    Inst def(Id id) const { return id < defs.size() ? defs[id] : nullptr; }

    // Index types and the values we follow. Ignore unrelated arithmetic. Every later walk is over checked lengths.
    bool index() {
        Id entry = 0;
        unsigned labels = 0, returns = 0;
        for (Inst x = begin; x < end; x += count(x)) {
            const auto n = count(x), code = op(x);
            if (!n || n > size_t(end - x)) return false;
            if (code == OpEntryPoint) {
                if (entry || n < 5 || x[1] != kFragment || std::memcmp(x + 3, "fs_main", 8)) return false;
                entry = x[2];
            }
            if (code == OpFunction) {
                if (s.function || n != 5 || !entry || x[2] != entry) return false;
                s.function = x;
            }
            if (code == OpLabel) {
                if (!s.function || n != 2) return false;
                if (++labels == 2) first_block_end = x;
            }
            if (code == OpFunctionEnd && (n != 1 || x != end - 1)) return false;
            if (code == OpReturn) ++returns;
            if (code == OpKill || code == OpReturnValue || (code == OpStore && n < 3)) return false;

            Id id = 0;
            if ((code >= OpTypeVoid && code <= OpTypeFunction) || code == OpExtInstImport || code == OpLabel) {
                if (n < 2) return false;
                id = x[1];
            } else if ((code >= 41 && code <= 46) || code == OpFunction || code == OpVariable || code == OpLoad ||
                       code == OpAccessChain || code == OpCopyLogical || code == OpCompositeExtract ||
                       code == OpCompositeConstruct || code == OpConvertFToU || code == OpConvertUToF ||
                       code == OpFAdd || code == OpFMul || code == OpPhi) {
                if (n < 4 && !(n == 3 && code >= 41 && code <= 46)) return false;
                id = x[2];
            } else {
                continue;
            }
            if (!id || id >= defs.size() || defs[id]) return false;
            defs[id] = x;
        }
        if (!s.function || !labels || returns != 1 || end - s.function < 20 || !is(end - 1, OpFunctionEnd, 1) ||
            !is(end - 2, OpReturn, 1)) return false;
        s.stores = end - 20;
        if (!first_block_end) first_block_end = s.stores;
        return true;
    }

    bool types() {
        for (Inst x = begin; x < s.function; x += count(x)) {
            Id* dst = nullptr;
            if (is(x, OpTypeBool, 2)) dst = &s.boolean;
            if (is(x, OpTypeFloat, 3) && x[2] == 32) dst = &s.f;
            if (is(x, OpTypeInt, 4) && x[2] == 32 && !x[3]) dst = &s.u;
            if (is(x, OpExtInstImport, 6) && !std::memcmp(x + 2, "GLSL.std.450", 13)) dst = &s.glsl;
            if (is(x, OpDecorate, 4) && x[2] == kArrayStride && x[3] == kStride) dst = &array;
            if (is(x, OpDecorate, 4) && x[2] == kArrayStride && x[3] == mesh_glow::kInstanceStride) dst = &instances;
            if (dst) {
                if (*dst || !x[1]) return false;
                *dst = x[1];
            }
        }
        return s.boolean && s.u && s.f && s.glsl && is(def(array), OpTypeRuntimeArray, 3) &&
               is(def(instances), OpTypeRuntimeArray, 3);
    }

    bool pointer(Id ptr, uint32_t storage, Id pointee) const {
        Inst p = def(ptr);
        return is(p, OpTypePointer, 4) && p[2] == storage && p[3] == pointee;
    }

    bool float_pair(Id type) const {
        Inst a = def(type);
        if (!is(a, OpTypeArray, 4) || a[2] != s.f) return false;
        Inst len = def(a[3]);
        return is(len, OpConstant, 4) && len[1] == s.u && len[3] == 2;
    }

    // Return the index of a whole element loaded from a StorageBuffer's runtime array.
    Id index_of(Inst load, Id runtime) const {
        const Id element = def(runtime)[2];
        if (!is(load, OpLoad, 4) || load[1] != element || load >= first_block_end) return 0;
        Inst chain = def(load[3]);
        if (!is(chain, OpAccessChain, 6) || !pointer(chain[1], kStorageBuffer, element)) return 0;
        Inst var = def(chain[3]), zero = def(chain[4]);
        if (!is(var, OpVariable, 4) || var[3] != kStorageBuffer || !is(zero, OpConstant, 4) || zero[3]) return 0;
        Inst ptr = def(var[1]);
        if (!is(ptr, OpTypePointer, 4) || ptr[2] != kStorageBuffer) return 0;
        Inst root = def(ptr[3]);
        return is(root, OpTypeStruct, 3) && root[2] == runtime ? chain[5] : 0;
    }

    // Both detail scattering shaders pack the same outputs. Neither loads a RenderInstanceData.
    bool instance() const {
        const Id element = def(instances)[2];
        Inst st = def(element);
        if (!st || op(st) != OpTypeStruct) return false;
        unsigned loads = 0;
        for (Inst x = s.function; x < s.stores; x += count(x)) {
            if (op(x) == OpLoad && x[1] == element) {
                if (!index_of(x, instances)) return false;
                ++loads;
            }
        }
        return loads == 1;
    }

    bool material() {
        const Id block = def(array)[2];
        Inst st = def(block);
        if (!st || op(st) != OpTypeStruct) return false;
        uint32_t pair = UINT32_MAX, flags = UINT32_MAX, strength = UINT32_MAX;
        for (Inst x = begin; x < s.function; x += count(x)) {
            if (!is(x, OpMemberDecorate, 5) || x[1] != block || x[3] != kOffset) continue;
            if (x[2] >= count(st) - 2) return false;
            auto* member = x[4] == kFlags ? &flags : x[4] == kMaterialWordOffset ? &pair :
                           x[4] == kTranslucency ? &strength : nullptr;
            if (member) {
                if (*member != UINT32_MAX) return false;
                *member = x[2];
            }
        }
        if (pair == UINT32_MAX || flags == UINT32_MAX || strength == UINT32_MAX || !float_pair(st[2 + pair]) ||
            st[2 + flags] != s.u || st[2 + strength] != s.f) return false;
        unsigned strides = 0;
        for (Inst x = begin; x < s.function; x += count(x)) {
            if (is(x, OpDecorate, 4) && x[1] == st[2 + pair] && x[2] == kArrayStride && x[3] == 4) ++strides;
        }
        if (strides != 1) return false;
        s.pair = pair;

        // The only whole load and its logical copy must be in the entry block. They dominate the six stores.
        Id loaded = 0;
        for (Inst x = s.function; x < s.stores; x += count(x)) {
            if (op(x) == OpLoad && x[1] == block) {
                if (loaded || !index_of(x, array)) return false;
                loaded = x[2];
            }
            if (loaded && op(x) == OpCopyLogical && x[3] == loaded) {
                if (s.material || count(x) != 4 || x >= first_block_end) return false;
                Inst copy = def(x[1]);
                if (!is(copy, OpTypeStruct, count(st)) || !float_pair(copy[2 + pair]) ||
                    copy[2 + flags] != s.u || copy[2 + strength] != s.f) return false;
                s.material = x[2];
            }
            if (s.material && is(x, OpCompositeExtract, 5) && x[3] == s.material && x[4] == flags) {
                if (s.flags || x[1] != s.u || x >= first_block_end) return false;
                s.flags = x[2];
            }
        }
        if (!s.flags) return false;
        // Require the phi's unmapped arm to be this material's translucencyStrength, even if another
        // channel happens to have exactly the same scale and rounding.
        Inst t = def(s.t);
        if (!is(t, OpPhi, 7) || t[1] != s.f) return false;
        Inst raw = def(t[3]), mapped = def(t[5]);
        return is(raw, OpCompositeExtract, 5) && raw[1] == s.f && raw[3] == s.material && raw[4] == strength &&
               is(mapped, OpFMul, 5) && mapped[1] == s.f && mapped[3] == t[3];
    }

    bool outputs() {
        // Exactly one store to each output. Other stores (texture feedback and debug) stay where they are.
        Id vars[6] = {};
        unsigned outputs = 0, stores = 0;
        for (Inst x = begin; x < s.function; x += count(x)) {
            if (is(x, OpVariable, 4) && x[3] == kOutput) ++outputs;
            if (!is(x, OpDecorate, 4) || x[2] != kLocation) continue;
            Inst var = def(x[1]);
            if (!is(var, OpVariable, 4) || var[3] != kOutput) continue;
            if (x[3] >= 6 || vars[x[3]]) return false;
            vars[x[3]] = x[1];
        }
        if (outputs != 6) return false;
        for (Inst x = s.function; x < end; x += count(x)) {
            if (op(x) != OpStore) continue;
            for (unsigned i = 0; i < 6; ++i) {
                if (!vars[i] || vars[i] != x[1]) continue;
                if (x != s.stores + i * 3 || count(x) != 3 || !x[2]) return false;
                ++stores;
            }
        }
        if (stores != 6) return false;
        s.bytes = s.stores[8];
        s.glow = s.stores[11];
        Inst bytes = def(s.bytes), glow = def(s.glow);
        if (!is(bytes, OpConvertFToU, 4) || !glow || (op(glow) != OpPhi && op(glow) != OpConstant) ||
            glow[1] != s.u) return false;
        s.u4 = bytes[1];
        Inst vec = def(s.u4);
        return is(vec, OpTypeVector, 4) && vec[2] == s.u && vec[3] == 4 &&
               pointer(def(vars[2])[1], kOutput, s.u4) && pointer(def(vars[3])[1], kOutput, s.u);
    }

    bool translucency() {
        // uint4(float4(metal, reflectance, t * 255 + .5, float(markers))). Follow z, never instruction order.
        Inst pack = def(def(s.bytes)[3]);
        if (!is(pack, OpCompositeConstruct, 7)) return false;
        Inst v = def(pack[1]), add = def(pack[5]), w = def(pack[6]);
        if (!is(v, OpTypeVector, 4) || v[2] != s.f || v[3] != 4 || !is(w, OpConvertUToF, 4) || w[1] != s.f ||
            !is(add, OpFAdd, 5) || add[1] != s.f) return false;
        auto constant = [&](Id id, float value) {
            Inst c = def(id);
            return is(c, OpConstant, 4) && c[1] == s.f && c[3] == std::bit_cast<uint32_t>(value);
        };
        Inst mul = def(add[3]);
        if (!constant(add[4], 0.5f) || !is(mul, OpFMul, 5) || mul[1] != s.f || !constant(mul[4], 255.f)) return false;
        s.t = mul[3];
        return true;
    }
};

// One straight-line expression. Neither the control flow nor any of the game's computations change.
struct Mark {
    const Site& s;
    Id next;
    Words constants, code;

    Id constant(Id type, uint32_t bits) {
        for (size_t i = 0; i < constants.size(); i += 4)
            if (constants[i + 1] == type && constants[i + 3] == bits) return constants[i + 2];
        constants.insert(constants.end(), {(4u << 16) | OpConstant, type, next, bits});
        return next++;
    }
    Id u(uint32_t v) { return constant(s.u, v); }
    Id f(float v) { return constant(s.f, std::bit_cast<uint32_t>(v)); }

    Id value(uint32_t opcode, Id type, std::initializer_list<Id> args) {
        code.insert(code.end(), {(uint32_t(args.size() + 3) << 16) | opcode, type, next});
        code.insert(code.end(), args);
        return next++;
    }
    Id mask(Id x, uint32_t m) { return value(OpBitwiseAnd, s.u, {x, u(m)}); }
    Id shift(Id x, uint32_t by) { return value(OpShiftLeftLogical, s.u, {x, u(by)}); }
    Id join(Id a, Id b) { return value(OpBitwiseOr, s.u, {a, b}); }
    Id both(Id a, Id b) { return value(OpLogicalAnd, s.boolean, {a, b}); }
    Id nz(Id x) { return value(OpINotEqual, s.boolean, {x, u(0)}); }
    Id unit(Id x) { return value(OpExtInst, s.f, {s.glsl, kNClamp, x, f(0), f(1)}); }
    Id mul(Id a, Id b) { return value(OpFMul, s.f, {a, b}); }
    Id rounded(Id x) { return value(OpConvertFToU, s.u, {value(OpFAdd, s.f, {x, f(0.5f)})}); }

    Id pixel_word(Id payload) {
        const Id low = mask(payload, 0xff);
        const Id mid = shift(mask(payload, 0xff00), 1);
        const Id high = shift(mask(payload, 0xff0000), 2);
        const Id exponent = value(OpIAdd, s.u, {u(1), value(OpShiftRightLogical, s.u, {payload, u(24)})});
        return join(join(low, mid), join(high, shift(exponent, 27)));
    }

    Words rewrite(Inst w, size_t n) {
        const Id param = value(OpCompositeExtract, s.f, {s.material, s.pair, 0});
        const Id bits = value(OpBitcast, s.u, {param});
        const Id map = nz(mask(bits, kWordHasMap));
        const Id v = mul(s.t, f(1.f / kMapStrength));
        const Id part = value(OpSelect, s.f, {map, unit(mul(v, f(1.f / kMapFull))), f(1)});
        const Id strength = mask(value(OpShiftRightLogical, s.u, {bits, u(kStrengthShift)}), kStrengthMask);
        const Id scaled = rounded(mul(value(OpConvertUToF, s.f, {strength}), part));
        const Id payload = join(mask(bits, kPayloadMask & ~(kStrengthMask << kStrengthShift)), shift(scaled, kStrengthShift));

        const Id w0 = value(OpCompositeExtract, s.u, {s.bytes, 3});
        const Id z0 = value(OpCompositeExtract, s.u, {s.bytes, 2});
        const Id plain = value(OpIEqual, s.boolean, {join(s.glow, mask(w0, kPixelKeepsGameLight)), u(0)});
        const Id mark = both(plain, both(nz(mask(s.flags, kMaterialFlag)), nz(scaled)));
        const Id thin = unit(mul(value(OpFSub, s.f, {v, f(kMapThin)}), f(1.f / (1.f - kMapThin))));
        const Id z = value(OpSelect, s.u, {map, rounded(mul(thin, f(255))), z0});
        const Id with_z = value(OpCompositeInsert, s.u4, {z, s.bytes, 2});
        const Id marked = value(OpCompositeInsert, s.u4, {join(w0, u(kPixelMark)), with_z, 3});
        const Id bytes = value(OpSelect, s.u4, {mark, marked, s.bytes});
        const Id word = value(OpSelect, s.u, {mark, pixel_word(payload), s.glow});

        Words result;
        result.reserve(n + constants.size() + code.size());
        result.insert(result.end(), w, s.function);
        result[3] = next;
        result.insert(result.end(), constants.begin(), constants.end());
        result.insert(result.end(), s.function, s.stores);
        result.insert(result.end(), code.begin(), code.end());
        const size_t row = result.size();
        result.insert(result.end(), s.stores, w + n);
        result[row + 8] = bytes;
        result[row + 11] = word;
        return result;
    }
};

}  // namespace

bool mark_candidate(const uint32_t* w, size_t n) {
    if (!header(w, n)) return false;
    bool fragment = false, array = false, instances = false;
    unsigned outputs = 0;
    for (Inst x = w + 5; x < w + n; x += count(x)) {
        if (!count(x) || count(x) > size_t(w + n - x)) return false;
        if (op(x) == OpFunction) return fragment && array && instances && outputs == 6;
        if (is(x, OpVariable, 4) && x[3] == kOutput) ++outputs;
        if (op(x) == OpEntryPoint && count(x) >= 5 && x[1] == kFragment && !std::memcmp(x + 3, "fs_main", 8))
            fragment = true;
        if (is(x, OpDecorate, 4) && x[2] == kArrayStride) {
            if (x[3] == kStride) array = true;
            if (x[3] == mesh_glow::kInstanceStride) instances = true;
        }
    }
    return false;
}

Verdict patch_mark(const uint32_t* w, size_t n, Words* out, Info* info) {
    auto done = [&](Verdict verdict, const char* why) {
        if (info) {
            info->verdict = verdict;
            std::snprintf(info->why, sizeof(info->why), "%s", why);
        }
        return verdict;
    };
    if (!out || !header(w, n)) return done(Verdict::malformed, "invalid module header or no destination");
    if (!mark_candidate(w, n)) return done(Verdict::not_candidate, "no six-output model fragment entry or material and instance strides");
    Match m(w, n);
    if (!m.index()) return done(Verdict::malformed, "expected one complete fragment function and one final return");
    if (!m.types()) return done(Verdict::refused, "missing or duplicate scalar type, GLSL import or material array");
    if (!m.outputs()) return done(Verdict::refused, "expected six unique output stores with uint4 and uint at 2 and 3");
    if (!m.translucency()) return done(Verdict::refused, "target 2 does not pack translucency into z as a rounded byte");
    if (!m.instance()) return done(Verdict::refused, "expected one instance load");
    if (!m.material()) return done(Verdict::refused, "expected one material load and copy, flag, float pair and matching translucency");
    *out = Mark{m.s, w[3], {}, {}}.rewrite(w, n);
    return done(Verdict::patched, "");
}

}  // namespace kui::subsurface
