// SPDX-License-Identifier: MIT
// gate: exempt kiln record (a compiled copy of Kiln shader words, no engine pointers)
// Cook two typed straight-line stages. Callers supply only operations and four floats.
// A stage is one exact spirv-val checked template with four scalar defaults specialized.
// No instruction, id, type, resource, access chain or entry point comes from a mod.
#pragma once
#include "../vfx/cook/module_check.h"
#include "shaders/mesh_spv.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <memory>
#include <span>
#include <vector>

namespace kui::mesh {
using Ops = std::array<uint32_t,4>;
struct Source {
    Ops vertex{}, fragment{};
    bool depth{}, ground{};
    bool operator==(const Source&) const = default;
};
struct Artifact {
    Source source;
    uint64_t revision{};
    std::vector<uint32_t> vertex, fragment;
};
struct Material {
    std::shared_ptr<const Artifact> code;
    std::array<float,4> parameters{};
    uint64_t shared{}; // Kiln's own program for a picture of the world: one for every mesh that shows one (0: a mod's)
};
// Keys of the shared programs in the recorder's cache, above every draw's number.
inline constexpr uint64_t shared_keys = UINT64_MAX - 1;
// Only the exclusive recorder promotes or rejects. A publisher can take the last
// successful artifact during recording. No previous slot or draw is retained.
struct Selection {
    std::shared_ptr<const Material> requested;
    std::atomic<std::shared_ptr<const Material>> good;
    std::atomic<bool> rejected{};
    bool keep(uint64_t revision) const {
        const auto p=good.load();
        return (p && p->code->revision==revision) || (!rejected && requested->code->revision==revision);
    }
};
namespace cook {
using Words = std::span<const uint32_t>;
inline Words fragment(const Source& s) {
    if (s.ground) return kGround;
    if (s.depth) return kProgramDepth;
    return kProgramColour;
}
inline const char* validate(const Source& s) {
    if (s.ground) {
        if (!s.depth || s.vertex!=Ops{} || s.fragment!=Ops{}) return "Ground light requires tested scene depth and fixed stages.";
        return nullptr;
    }
    for (auto op:s.vertex) if (op>6) return "The vertex stage takes only UV operations.";
    for (auto op:s.fragment) {
        if (op && (op<16 || op>23)) return "The fragment stage takes only RGB operations.";
        if (op==22 && !s.depth) return "Depth fade needs a matched scene depth binding.";
    }
    return nullptr;
}
// Map SpecId decorations to scalar constants. The caller can never supply the
// template. Recheck the result against that exact interface after specialization.
inline bool slots(Words w, std::array<size_t,4>& offsets) {
    Ops ids{};
    for (size_t i=5; i<w.size();) {
        const auto n=w[i]>>16, op=w[i]&65535;
        if (!n || n>w.size()-i) return false;
        if (op==71 && n==4 && w[i+2]==1) {
            if (w[i+3]>=4 || ids[w[i+3]] || !w[i+1]) return false;
            ids[w[i+3]]=w[i+1];
        }
        if (op==50) {
            if (n!=4) return false;
            auto id=std::find(ids.begin(),ids.end(),w[i+2]);
            if (id==ids.end() || offsets[id-ids.begin()]) return false;
            offsets[id-ids.begin()]=i+3;
        }
        i+=n;
    }
    return std::find(offsets.begin(),offsets.end(),size_t{})==offsets.end();
}
inline bool matches(Words w, Words base, const Ops* ops, kvb::module::Stage stage) {
    if (w.size()!=base.size() || !kvb::module::check(reinterpret_cast<const uint8_t*>(w.data()),
        w.size_bytes(),stage,32,true).empty()) return false;
    std::array<size_t,4> offsets{};
    if (ops && !slots(base,offsets)) return false;
    for (size_t i=0;i<w.size();++i) {
        if (w[i]==base[i]) continue;
        const auto it=std::find(offsets.begin(),offsets.end(),i);
        if (!ops || it==offsets.end() || w[i]!=(*ops)[it-offsets.begin()]) return false;
    }
    if (ops) for (size_t i=0;i<4;++i) if (w[offsets[i]]!=(*ops)[i]) return false;
    return true;
}
inline bool linked(const Artifact& a) {
    using kvb::module::Stage;
    const auto& s=a.source;
    return !validate(s) && matches(a.vertex,kProgramVertex,&s.vertex,Stage::vertex) &&
           matches(a.fragment,fragment(s),s.ground ? nullptr : &s.fragment,Stage::fragment);
}
inline bool stage(std::vector<uint32_t>& out, Words base, const Ops* ops) {
    out.assign(base.begin(),base.end());
    if (!ops) return true;
    std::array<size_t,4> offsets{};
    if (!slots(base,offsets)) return false;
    for (size_t i=0;i<4;++i) out[offsets[i]]=(*ops)[i];
    return true;
}
inline std::shared_ptr<const Artifact> make(const Source& s, uint64_t revision) {
    if (!revision || validate(s)) return {};
    auto a=std::make_shared<Artifact>();
    a->source=s;
    a->revision=revision;
    if (!stage(a->vertex,kProgramVertex,&s.vertex) ||
        !stage(a->fragment,fragment(s),s.ground ? nullptr : &s.fragment) || !linked(*a)) return {};
    return a;
}
} // namespace cook
// No operations: the picture as it is, with the model's tint. The plain programs have no place for the size used.
inline const std::shared_ptr<const Material>& picture_material(bool depth) {
    static const auto* made=[] {
        auto* two=new std::array<std::shared_ptr<const Material>,2>; // never destroyed: a frame may still hold it at exit
        for (unsigned i=0;i<2;++i) {
            auto m=std::make_shared<Material>();
            m->code=cook::make({{},{},i!=0,false},1);
            m->shared=shared_keys+i;
            if (m->code) (*two)[i]=std::move(m);
        }
        return two;
    }();
    return (*made)[depth];
}
} // namespace kui::mesh
