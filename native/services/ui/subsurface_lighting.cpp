// SPDX-License-Identifier: MIT
#include "subsurface_lighting.h"
#include "spirv_graft.h"
#include "shaders/subsurface_spv.h"
#include "../vfx/cook/subsurface.h"
#include <array>
#include <bit>
#include <cstdio>
#include <cstring>

namespace kui::subsurface {
namespace {
using namespace spirv::graft;
using namespace spirv::op_use;

// kiln-game-value: kept: DeferredLighting's set 2 interface. Require the corresponding
// image reads, matrix transform and diffuse chains too, before making any edit.
constexpr uint32_t normals = 5, material = 6, glow = 7, view = 24, shadows = 29, depth = 33;
constexpr uint32_t bindings[] = {normals, material, glow, view, shadows, depth};
constexpr uint32_t model = 5, localSize = 17;           // GLCompute, LocalSize
constexpr uint32_t mix = 46, normalize = 69, nmin = 79, nmax = 80; // GLSL.std.450
constexpr uint32_t bits(float f) { return std::bit_cast<uint32_t>(f); }

struct Light {
    Id diffuse = 0, before = 0, albedo = 0, source = 0, factor = 0, nl = 0;
};

struct Match {
    const Module& m;
    Id u = m.type(TypeInt, 32), f = m.type(TypeFloat, 32), b = m.type(TypeBool);
    Id v = m.type(TypeVector, f, 3), v4 = m.type(TypeVector, f, 4), u2 = m.type(TypeVector, u, 2);
    Id f0 = m.literal(f, 0), u0 = m.literal(u, 0);
    Id flags = 0, word = 0, thin = 0, pixel = 0, size = 0, clip = 0;
    Id sunDir = 0, cloud = 0, shadow = 0, atmosphere = 0, sunTest = 0, cutA = 0, cutB = 0;
    std::array<Id, 4> images{}, rows{};
    Light sun{}, point{};

    // Only redirect a comparison used by the expected selection, or a
    // diffuse sum carried once to the enclosing merge. No other consumer.
    bool sole_use(Id id, uint32_t op) const {
        unsigned count = 0;
        for (size_t i = m.body; i < m.code.size(); ++i) {
            auto x = m.code[i];
            bool unexpected = false;
            spirv::for_each_ssa_use_slot(x.op, x.wc, [&](uint32_t k) {
                if (x[k] != id) return;
                ++count;
                if (x.op != op || x.w <= m[id].w)
                    unexpected = true;
                else if (op == OpBranchConditional && m.code[i - 1].op != OpSelectionMerge)
                    unexpected = true;
                else if (op == OpPhi && x[k + 1] != m[id].block)
                    unexpected = true;
            });
            if (unexpected) return false;
        }
        return count == 1;
    }

    Id resource(uint32_t binding) const {
        return m.one(OpVariable,
                     [&](Inst x) { return m.decoration(x.id(), Set) == 2 && m.decoration(x.id(), Binding) == binding; });
    }
    Id extract(Id source, uint32_t index, Id type) const {
        return m.one(OpCompositeExtract,
                     [&](Inst x) { return x.wc == 5 && x.type() == type && x[3] == source && x[4] == index; });
    }
    Id fetch(uint32_t binding, Id type) const {
        Id var = resource(binding);
        if (!var || m[var][3] != 0) return 0;
        Id rgba = m.type(TypeVector, type, 4);
        return m.one(OpImageFetch, [&](Inst x) {
            auto load = m[x[3]], t = m[load.type()];
            return x.wc == 7 && x[5] == 2 && m.number(x[6], 0) && load.is(OpLoad, 4) && load[3] == var && t.is(TypeImage, 9) &&
                   t[2] == type && t[3] == 1 && !t[5] && !t[6] && t[7] == 1 && x.type() == rgba && t[8] == 0;
        });
    }
    // Check both the declared byte offset and the member reached by the load.
    bool member(Id type, uint32_t index, uint32_t offset) const {
        auto t = m[type];
        if (t.op != TypeStruct || index >= t.wc - 2) return false;
        unsigned found = 0;
        for (auto x : m.code) {
            if (!x.is(MemberDecorate, 5) || x[1] != type || x[3] != Offset) continue;
            if ((x[2] == index) != (x[4] == offset)) return false;
            if (x[2] == index) ++found;
        }
        return found == 1;
    }
    bool uniform(Id id, Id base, uint32_t offset) const {
        auto load = m[id];
        if (load.op == CopyLogical) load = m[load[3]];
        auto ptr = m[load[3]], index = m[ptr[4]], t = m[m[m[base].type()][3]];
        return load.is(OpLoad, 4) && ptr.is(Access, 5) && ptr[3] == base && index.op == Constant &&
               member(t.id(), index[3], offset) && t[2 + index[3]] == load.type();
    }

    // The material, shadow and depth fetches denote this same pixel. The
    // game packs the integer coordinates into two different intermediates.
    bool coords(Id mat, Id sh, Id ownDepth) const {
        auto p = m[mat], q = m[sh];
        if (m[pixel].type() != u2 || p.type() != m.type(TypeVector, m.type(TypeInt, 32, 1), 2) || q.type() != u2) return false;
        auto component = [&](Id id, uint32_t axis) {
            return m[id].is(OpCompositeExtract, 5) && m[id][3] == pixel && m[id][4] == axis;
        };
        if (!(p.is(Bitcast, 4) && p[3] == pixel)) {
            auto xy = m[p[3]];
            if (!p.is(OpVectorShuffle, 7) || p[3] != p[4] || p[5] != 0 || p[6] != 1 || !xy.is(Construct, 6) ||
                !m.number(xy[5], 0))
                return false;
            for (unsigned j = 0; j < 2; ++j) {
                auto c = m[xy[3 + j]];
                if (!c.is(Bitcast, 4) || !component(c[3], j)) return false;
            }
        }
        if (sh == pixel) return true;
        auto take = m[q[3]], xy = m[take[3]];
        if (!q.is(ConvertFToU, 4) || !take.is(OpVectorShuffle, 7) || take[3] != take[4] || take[5] || take[6] != 1 ||
            !xy.is(Construct, 7) || xy[5] != ownDepth || xy[6] != m.literal(f, bits(1)))
            return false;
        for (unsigned j = 0; j < 2; ++j) {
            auto c = m[xy[3 + j]];
            if (!c.is(ConvertUToF, 4) || !component(c[3], j)) return false;
        }
        return true;
    }

    bool gbuffer() {
        Id n = fetch(normals, f), mat = fetch(material, u), g = fetch(glow, u), z = fetch(depth, f), sh = fetch(shadows, f);
        if (!n || !mat || !g || !z || !sh || m[n][4] != m[mat][4] || m[n][4] != m[g][4]) return false;
        images = {m[n][3], m[mat][3], m[z][3], m[sh][3]};
        pixel = m[z][4];
        flags = extract(mat, 3, u);
        word = extract(g, 0, u);
        shadow = extract(sh, 0, f);
        auto t = extract(mat, 2, u);
        Id one = m.literal(f, bits(1)), byte = m.literal(f, bits(255));
        thin = m.one(FMul, [&](Inst x) {
            auto cvt = m[x[3]], scale = m[x[4]];
            return x.type() == f && cvt.is(ConvertUToF, 4) && cvt[3] == t && scale.is(FDiv, 5) && scale[3] == one &&
                   scale[4] == byte && cvt.type() == f && scale.type() == f;
        });
        if (!flags || !word || !thin || !t || !shadow || m[pixel].type() != u2) return false;
        auto ownDepth = extract(z, 0, f);
        clip = m.one(Construct, [&](Inst x) {
            return x.type() == v && x.wc == 6 && x[5] == ownDepth && m[x[4]].op == FNegate; // -Y
        });
        if (!ownDepth || !clip || !coords(m[mat][4], m[sh][4], ownDepth) || m[thin].block != m[word].block ||
            m[thin].block != m[flags].block || m[flags].w >= m[thin].w || m[word].w >= m[thin].w)
            return false;
        // The first read of the word tests for glow, after the byte decode.
        for (auto x : m.code) {
            if (x.w > m[thin].w) return x.is(INotEqual, 5) && x[3] == word && x[4] == u0;
            if (x.block == m[word].block && x.w > m[word].w) {
                bool early = false;
                spirv::for_each_ssa_use_slot(x.op, x.wc, [&](uint32_t k) {
                    if (x[k] == word) early = true;
                });
                if (early) return false;
            }
        }
        return false;
    }

    bool camera() {
        // kiln-game-value: kept: DeferredLightingConstants.outputSize, clipSpaceToCameraCenteredMatrix.
        Id c = resource(view);
        if (!c || m[c][3] != 2) return false;
        size = m.one(OpLoad, [&](Inst x) { return x.type() == u2 && uniform(x.id(), c, 32); });
        Id matrix = m.one(CopyLogical, [&](Inst x) { return x.block == m[clip].block && uniform(x.id(), c, 176); });
        if (!size || !matrix || !m.one(UGreaterEqual, [&](Inst x) { return x[3] == pixel && x[4] == size; })) return false;
        Id rowType = m[m[matrix][3]].type();
        for (uint32_t i = 0; i < 4; ++i) {
            rows[i] = extract(matrix, i, v4);
            if (!rows[i] || !member(rowType, i, 16 * i) || m[rowType][2 + i] != v4 || !m.one(Dot, [&](Inst x) {
                    auto row = m[x[3]];
                    return x[4] == clip && row.is(OpVectorShuffle, 8) && row[3] == rows[i] && row[4] == rows[i] &&
                           row[5] == 0 && row[6] == 1 && row[7] == 2 && row.type() == v && x.type() == f;
                }))
                return false;
        }
        return true;
    }

    // Both lights end their ordinary and translucent paths at a phi.
    // Trace ordinary diffuse = before + phi(0, albedo/pi) * incident.
    bool diffuse(Inst phi, Light& l) const {
        auto sum = m[phi[3]], other = m[phi[5]], mul = m[sum[4]];
        auto brdf = m[mul[3]], lambert = m[brdf[5]], incident = m[mul[4]];
        if (!phi.is(OpPhi, 7) || phi.type() != v || !sum.is(FAdd, 5) || !other.is(FAdd, 5) || sum[3] != other[3] ||
            !mul.is(FMul, 5) || !brdf.is(OpPhi, 7) || !lambert.is(Scale, 5) || !incident.is(Scale, 5) ||
            lambert[4] != m.literal(f, bits(0.31830988618f)))
            return false;
        auto albedo = m[lambert[3]];
        if (albedo.op != OpExtInst || albedo[4] != mix || albedo.type() != v) return false;
        l.diffuse = phi.id();
        l.before = sum[3];
        l.albedo = albedo.id();
        auto cosine = m[incident[4]];
        if (cosine.op == OpExtInst && cosine[4] == nmax) {
            auto radiance = m[incident[3]];
            if (!radiance.is(Scale, 5)) return false;
            l.factor = radiance[4];
            l.source = radiance[3];
        } else {
            auto lit = m[incident[3]];
            if (!lit.is(Scale, 5)) return false;
            l.factor = incident[4];
            l.source = lit[3];
            cosine = m[lit[4]];
        }
        l.nl = cosine[5];
        return cosine.is(OpExtInst, 7) && cosine.type() == f && cosine[4] == nmax && cosine[6] == f0 && m[l.nl].type() == f &&
               m[l.source].type() == v && m[l.factor].type() == f && m[l.before].type() == v;
    }

    bool lights() {
        for (auto x : m.code) {
            Light l;
            if (x.op != OpPhi || !diffuse(x, l)) continue;
            auto& target = m[l.nl].op == Dot ? sun : point;
            if (target.diffuse) return false;
            target = l;
        }
        if (!sun.diffuse || !point.diffuse || sun.albedo != point.albedo) return false;
        auto product = m[sun.source], attenuated = m[product[3]], mask = m[attenuated[4]], fog = m[mask[3]];
        if (!product.is(FMul, 5) || !attenuated.is(Scale, 5) || !mask.is(OpPhi, 7) || !fog.is(FMul, 5) || fog[3] != shadow ||
            m[mask[5]].op != FMul || m[mask[5]][3] != fog.id())
            return false;
        sun.source = attenuated[3];
        atmosphere = product[4];
        cloud = fog[4];
        sunDir = m[sun.nl][4];
        auto direction = m[sunDir], factor = m[sun.factor];
        // kiln-game-value: kept: light factors and sun in DeferredLightingConstants.
        Id c = resource(view);
        if (m[sun.source].type() != v || m[atmosphere].type() != v || m[cloud].type() != f ||
            !direction.is(OpCompositeExtract, 5) || direction.type() != v || direction[4] || !uniform(direction[3], c, 1760) ||
            !factor.is(OpCompositeExtract, 5) || factor[4] || !uniform(factor[3], c, 0))
            return false;
        auto pointProduct = m[point.source], pointScale = m[pointProduct[3]], pointFactor = m[pointScale[4]];
        auto normal = m[m[sun.nl][3]];
        if (!pointProduct.is(FMul, 5) || !pointScale.is(Scale, 5) || !pointFactor.is(OpCompositeExtract, 5) ||
            pointFactor[3] != factor[3] || pointFactor[4] != 1 || pointFactor.type() != f || !normal.is(OpPhi, 7) ||
            normal.type() != v || m[normal[3]].op != OpExtInst || m[normal[3]][4] != normalize ||
            !member(m[m[direction[3]][3]].type(), 0, 0) || !member(m[m[factor[3]][3]].type(), 0, 0) ||
            !member(m[m[factor[3]][3]].type(), 1, 4))
            return false;
        sunTest = m.one(FGreater, [&](Inst x) { return x.type() == b && x[3] == mask.id() && x[4] == f0; });
        auto nl = m[point.nl];
        if (nl.op != OpPhi) return false;
        Id raw = 0;
        for (uint32_t i = 3; i < nl.wc; i += 2) {
            if (m[nl[i]].op == ConstantNull) continue;
            if (raw || m[nl[i]].op != Dot || m[nl[i]][4] != m[sun.nl][3]) return false;
            raw = nl[i];
        }
        auto cull = [&](Id cosine) {
            return m.one(FLessEqual, [&](Inst x) { return x.type() == b && x[3] == cosine && x[4] == f0; });
        };
        cutA = cull(raw);
        cutB = cull(point.nl);
        return raw && sunTest && cutA && cutB && sole_use(sunTest, OpBranchConditional) &&
               sole_use(cutA, OpBranchConditional) && sole_use(cutB, OpBranchConditional) && sole_use(sun.diffuse, OpPhi) &&
               sole_use(point.diffuse, OpPhi);
    }
};

enum class ModeOfLight { full, noNeighbours, unmarked };

bool rewrite(const Match& a, Words& result, ModeOfLight mode) {
    const auto& m = a.m;
    Graft g(m);
    Words uses(m.defs.size()), labels(m.defs.size());
    Id marked = 0;
    Id cutoff = 0, rejected = 0;
    // 256 cannot match any marker byte. Reserve it for the timing probe.
    Id markBit = g.constant(a.u, mode == ModeOfLight::unmarked ? 256u : kvb::subsurface::kPixelMark);
    Id mask = g.constant(a.u, kvb::subsurface::kPixelMark | kvb::subsurface::kPixelKeepsGameLight);
    Id gather = g.constant(a.u, mode == ModeOfLight::noNeighbours ? 0 : 1);
    // Guard the actual half-float stores, after exposure, highlights and the second view's
    // brightness add. NMax takes the numeric operand for NaN. Never clamp the game's side.
    // kiln-game-value: not a game value: the largest finite IEEE 754 binary16 value
    Id high = g.constant(a.f, bits(65504.0f)), high4 = g.fresh(), zero4 = g.fresh();
    emit(g.globals, Composite, {a.v4, high4, high, high, high, high});
    emit(g.globals, Composite, {a.v4, zero4, a.f0, a.f0, a.f0, a.f0});
    for (size_t i = m.body; i < m.code.size(); ++i) {
        auto x = m.code[i];
        Id id = x.id();
        Id store = 0;
        if (marked && x.op == OpImageWrite) {
            constexpr uint32_t rgba16f = 2, r16f = 9;  // SPIR-V Image Format
            auto image = m[m[x[1]].type()];
            if (image.is(TypeImage, 9) && (image[8] == rgba16f || image[8] == r16f)) {
                const bool rgba = image[8] == rgba16f;
                Id type = rgba ? a.v4 : a.f;
                if (x[2] != a.pixel || m[x[3]].type() != type) return false;
                Id positive = g.fresh(), finite = g.fresh();
                store = g.fresh();
                emit(g.body, OpExtInst, {type, positive, g.glsl, nmax, x[3], rgba ? zero4 : a.f0});
                emit(g.body, OpExtInst, {type, finite, g.glsl, nmin, positive, rgba ? high4 : high});
                emit(g.body, Select, {type, store, marked, finite, x[3]});
            }
        }
        // Split these two blocks just before their branch, after all the game's phis.
        if (x.op == OpBranch && (x.block == m[a.sun.diffuse].block || x.block == m[a.point.diffuse].block)) {
            bool sun = x.block == m[a.sun.diffuse].block;
            const Light& l = sun ? a.sun : a.point;
            Id args[] = {a.word,   a.thin,  l.nl,    l.before, l.albedo,  l.source,  l.factor,  a.atmosphere, a.cloud,
                         a.shadow, a.pixel, a.size,  a.sunDir, a.clip,   a.rows[0], a.rows[1], a.rows[2], a.rows[3],    gather};
            Id value = l.diffuse;
            if (!g.block(sun ? std::span<const Id>(kSUN) : std::span<const Id>(kPOINT), args, a.images, {&value, 1}, x.block,
                         marked))
                return false;
            labels[x.block] = g.merge;
            uses[l.diffuse] = value;
        }
        size_t start = g.body.size();
        g.body.insert(g.body.end(), x.w, x.w + x.wc);
        spirv::for_each_ssa_use_slot(x.op, x.wc, [&](uint32_t k) {
            if (x[k] < uses.size() && uses[x[k]]) g.body[start + k] = uses[x[k]];
        });
        if (store) g.body[start + 3] = store;
        if (x.op == OpPhi)
            for (uint32_t k = 4; k < x.wc; k += 2)
                if (x[k] < labels.size() && labels[x[k]]) g.body[start + k] = labels[x[k]];
        if (id == a.thin) {
            Id tag = g.fresh();
            marked = g.fresh();
            emit(g.body, And, {a.u, tag, a.flags, mask});
            emit(g.body, IEqual, {a.b, marked, tag, markBit});
            uses[a.word] = g.fresh();
            uses[a.thin] = g.fresh();
            emit(g.body, Select, {a.u, uses[a.word], marked, a.u0, a.word});
            emit(g.body, Select, {a.f, uses[a.thin], marked, a.f0, a.thin});
        }
        if (id == a.sunTest) {
            Id args[] = {a.word, a.thin};
            cutoff = a.f0;
            if (!g.block(kPREPARE, args, {}, {&cutoff, 1}, x.block, marked)) return false;
            // The game sends a zero cosine to the second test for lights already
            // outside the radius or below the first cutoff. Keep those rejected
            // even when the marked pixel accepts light from behind the surface.
            auto angle = m[a.point.nl];
            for (unsigned k = 3; k < angle.wc; k += 2) {
                if (m[angle[k]].op != ConstantNull) continue;
                rejected = g.fresh();
                emit(g.body, Select, {a.f, rejected, marked, cutoff, angle[k]});
                break;
            }
            labels[x.block] = g.merge;
            uses[id] = g.fresh();
            emit(g.body, LogicalOr, {a.b, uses[id], id, marked});
        }
        if (id == a.point.nl)
            for (unsigned k = 3; k < x.wc; k += 2)
                if (m[x[k]].op == ConstantNull) g.body[start + k] = rejected;
        if (id == a.cutA || id == a.cutB) g.body[start + 4] = cutoff;
    }
    if (!uses[a.sun.diffuse] || !uses[a.point.diffuse]) return false;
    result.insert(result.end(), m.code.front().w - 5, m.code[m.body].w);
    result[3] = g.next;
    result.insert(result.end(), g.globals.begin(), g.globals.end());
    result.insert(result.end(), g.body.begin(), g.body.end());
    return true;
}

Verdict patch(const uint32_t* w, size_t n, Words* out, Info* info, ModeOfLight mode) {
    auto done = [&](Verdict verdict, const char* why) {
        if (info) {
            info->verdict = verdict;
            std::snprintf(info->why, sizeof(info->why), "%s", why);
        }
        return verdict;
    };
    if (!out || !header(w, n)) return done(Verdict::malformed, "invalid SPIR-V header or output");
    if (!lighting_candidate(w, n)) return done(Verdict::not_candidate, "not DeferredLighting");
    Module m;
    if (!m.parse(w, n)) return done(Verdict::malformed, "broken SPIR-V instruction or id");
    if (!valid_ssa(m)) return done(Verdict::refused, "invalid shader control flow or SSA values");
    Match a{m};
    if (!a.u || !a.f || !a.b || !a.v || !a.v4 || !a.u2 || !a.f0 || !a.u0 || !a.gbuffer())
        return done(Verdict::refused, "missing or ambiguous G-buffer, depth or shadow reads");
    if (!a.camera()) return done(Verdict::refused, "unknown view size or projection");
    if (!a.lights()) return done(Verdict::refused, "unknown sun or local diffuse lighting");
    Words result;
    if (!rewrite(a, result, mode)) return done(Verdict::refused, "could not link scattering blocks");
    Module linked;
    if (!linked.parse(result.data(), result.size()) || !valid_ssa(linked))
        return done(Verdict::refused, "invalid control flow or values after linking");
    *out = std::move(result);
    return done(Verdict::patched, "");
}
} // namespace

bool lighting_candidate(const uint32_t* w, size_t n) {
    if (!header(w, n)) return false;
    Id entry = 0;
    bool local = false;
    unsigned seen = 0;
    for (size_t i = 5; i < n;) {
        Inst x{w + i, w[i] & 65535, w[i] >> 16};
        if (!x.wc || x.wc > n - i) return false;
        if (x.op == Entry) {
            if (entry || x[1] != model || x.wc < 5 || std::memcmp(x.w + 3, "cs_main", 8)) return false;
            entry = x[2];
        }
        if (x.is(Mode, 6) && x[1] == entry && x[2] == localSize && x[3] == 8 && x[4] == 8 && x[5] == 1) local = true;
        if (x.is(Decorate, 4) && x[2] == Binding)
            for (unsigned k = 0; k < std::size(bindings); ++k)
                if (x[3] == bindings[k]) seen |= 1u << k;
        if (x.op == OpFunction) return entry && x[2] == entry && local && seen == (1u << std::size(bindings)) - 1;
        i += x.wc;
    }
    return false;
}

// Used by the host timing harness only.
Verdict lighting_probe(const uint32_t* w, size_t n, Words* out, Info* info, bool unmarked) {
    return patch(w, n, out, info, unmarked ? ModeOfLight::unmarked : ModeOfLight::noNeighbours);
}

Verdict patch_lighting(const uint32_t* w, size_t n, Words* out, Info* info) {
    return patch(w, n, out, info, ModeOfLight::full);
}

} // namespace kui::subsurface
