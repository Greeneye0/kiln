// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, graph bindings and pass)
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, finished colour and vertex stream)
// gate: binder localRender (the caller supplies a matched primary pass and GPU frame clock)
#pragma once
#include <windows.h>
#include "mesh_space.h"
#include "frame_stages.h"
#include "game_functions/render.g.h"
#include "ui.h"
#include "vk_work_gate.h"

namespace kui::mesh {
namespace game = kiln::gate::functions::render;
struct EarlyFields {
    uint32_t selector{}, viewport{}, render{}, exposure{}, motion{}, half{};
    bool resolve() {
        auto feature = [](const char* k) { return g_api->feature({k,std::strlen(k)}); };
        auto field = [](const char* k,uint32_t& at) {
            int64_t v{};
            if (g_api->constant({k,std::strlen(k)},&v)!=KILN_OK || v<=0 || v>=(1<<20) || v%4) return false;
            at=uint32_t(v);
            return true;
        };
        if (feature("render.mesh_half")) field("mesh/state.half",half);
        if (feature("render.mesh_motion")) field("mesh/input.motion",motion);
        return feature("render.mesh_depth") && game::meshDepth::is_resolved() &&
               field("mesh/state.depth_index",selector) && field("mesh/state.viewport",viewport) &&
               field("upscale/client.in.render",render) && field("mesh/input.exposure",exposure);
    }
};
struct Fields {
    UploadFields upload;
    uint32_t device{}, backend{}, heap{}, view{}, projection{}, writer{}, chunk{}, width{}, height{},
             type{}, samples{}, layers{}, mips{}, format{}, usage{}, backing{}, vertex_stride{};
    bool resolve() {
        auto feature = [](const char* k) { return g_api->feature({k,std::strlen(k)}); };
        auto field = [](const char* k, uint32_t& out) {
            int64_t v{};
            if (g_api->constant({k,std::strlen(k)},&v) != KILN_OK || v <= 0 || v >= (1 << 20)) return false;
            out = uint32_t(v);
            return true;
        };
        uint32_t wp{}, end{}, count{};
        return g_api && g_api->feature && g_api->constant && feature("render.mesh_device") &&
            feature("render.mesh_space") && feature("render.frame_output") &&
            upload.load(field) && field("preview/owner.device", device) &&
            field("preview/device.backend", backend) && field("mesh/scope.heap", heap) &&
            field("mesh/state.view", view) && field("mesh/state.projection", projection) && view + sizeof(Matrix) <= projection &&
            field("upscale/client.ctx.writer", writer) && field("upscale/client.writer.chunk", chunk) &&
            field("upscale/client.chunk.write", wp) && wp == offsetof(Block,write) &&
            field("upscale/client.chunk.end", end) && end == offsetof(Block,end) &&
            field("upscale/client.chunk.count", count) && count == offsetof(Block,count) &&
            field("preview/texture.width", width) && field("preview/texture.height", height) &&
            field("preview/texture.type", type) && field("preview/texture.format", format) &&
            field("preview/texture.layers", layers) && field("preview/texture.mips", mips) &&
            field("preview/texture.samples", samples) && field("preview/texture.usage", usage) &&
            field("preview/texture.image", backing) && field("mesh/vertices.stride", vertex_stride) &&
            game::meshLayoutCreate::address() && game::meshPipelineCreate::address() &&
            game::bindingLayoutCreate::is_resolved() && game::bindingLayoutRelease::is_resolved() &&
            game::vertexLayoutCreate::is_resolved() && game::meshObjectRelease::is_resolved() &&
            game::meshBuffer::is_resolved() && game::uploadRange::is_resolved() && game::descriptorSet::is_resolved() &&
            game::resolveHandle::is_resolved() && game::passBegin::is_resolved() && game::passDeclareUse::is_resolved() &&
            game::passFlushBarriers::is_resolved() && game::passEnd::is_resolved() && game::graphClose::is_resolved();
    }
};
template<class T> bool fetch(Word p, Word offset, T& out) {
    if (!p || offset > UINTPTR_MAX - sizeof out || p > UINTPTR_MAX - sizeof out - offset) return false;
    __try { std::memcpy(&out,reinterpret_cast<void*>(p+offset),sizeof out); return true; }
    __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}
struct Graphics {
    const Fields& l;
    Target target{};
    Word scope{}, container{}, pool{}, heap{}, target_image{}, depth_image{}, picture_image{};
    uint8_t depth_format{}, depth_usage{};
    Image borrowed{};
    bool broken{};
    bool device(Word graph) {
        Word vtbl{}, layout{}, pipeline{};
        target.graph = graph;
        // Both constructor addresses must be the measured Vulkan backend's own entries.
        return fetch(graph,l.device,target.graphics) && fetch(target.graphics,l.backend,target.backend) &&
               fetch(target.backend,0,vtbl) && fetch(vtbl,7 * sizeof(Word),layout) && layout &&
               fetch(vtbl,8 * sizeof(Word),pipeline) && pipeline &&
               layout == game::meshLayoutCreate::address() && pipeline == game::meshPipelineCreate::address();
    }
    bool texture(Image h, uint8_t expected, uint8_t required, Word& backing, uint32_t& w, uint32_t& height,
                 uint8_t* format = nullptr, uint8_t* usage = nullptr) {
        if (!h || h.graph != target.graph) return false;
        auto result = game::resolveHandle::call(g_owner,&h);
        if (!result.ok()) return false;
        const Word p = Word(result.value);
        uint16_t layers{};
        uint8_t type{}, samples{}, mips{}, fmt{}, use{};
        if (!fetch(p,l.format,fmt) || (expected && fmt != expected) ||
            !fetch(p,l.usage,use) || (use & required) != required) return false;
        if (format) *format = fmt;
        if (usage) *usage = use;
        return fetch(p,l.width,w) && w && fetch(p,l.height,height) && height && fetch(p,l.backing,backing) && backing &&
               fetch(p,l.type,type) && type == 1 && fetch(p,l.samples,samples) && samples == 1 &&
               fetch(p,l.layers,layers) && layers == 1 && fetch(p,l.mips,mips) && mips == 1;
    }
    bool prepare(const stages::Frame& f, const stages::Stage& s) {
        scope = Word(s.scope);
        target.number = f.number;
        target.completed = f.completed;
        target.colour = {s.colour.graph,s.colour.id};
        target.samples = 1;
        target.format = 97;
        Word graph{};
        if (f.kind != stages::Kind::primary || !(s.bit & stages::all) ||
            !device(f.graph) || target.graphics != f.device || !fetch(scope,0,container) ||
            !fetch(container,0,graph) || graph != f.graph || !fetch(container,2*sizeof(Word),pool) || !pool ||
            !fetch(scope,l.heap,heap) || !heap ||
            !texture(target.colour,97,8,target_image,target.width,target.height) ||
            !fetch(f.state,l.view,target.camera.view) || !fetch(f.state,l.projection,target.camera.projection) ||
            !target.camera.view.valid() || !target.camera.projection.valid()) return false;
        auto& p = target.camera.projection.v;
        // After AA only. Remove just the temporal sampling offsets of a symmetric view.
        if (s.bit == KILN_RENDER_AFTER_SCENE && p[11] == 1 && !p[15] && std::abs(p[8]) < .01f &&
            std::abs(p[9]) < .01f) p[8] = p[9] = 0;
        target.writable = true;
        return true;
    }
    Reason early(const EarlyFields& e, const stages::Frame& f, const stages::Stage& s, float previous) {
        auto& p = target.camera.projection.v;
        const auto w = target.width, h = target.height;
        struct Size { uint32_t x,y; } size{};
        if (!fetch(f.state,e.viewport,size) || size.x!=w || size.y!=h ||
            (s.bit==KILN_RENDER_BEFORE_AA && (!fetch(Word(s.description),e.render,size) ||
             size.x!=w || size.y!=h))) return Reason::viewport;
        if (p[0]<=0 || p[5]==0 || p[10]>0 || p[11]!=1 || p[14]<=0 || p[15]!=0 ||
            std::abs(p[8])*w>2.01f || std::abs(p[9])*h>2.01f) return Reason::projection;
        target.exposure = previous;
        if (s.bit==KILN_RENDER_BEFORE_AA &&
            !fetch(Word(s.description),e.exposure,target.exposure)) return Reason::exposure;
        if (!(target.exposure>0) || !std::isfinite(target.exposure)) return Reason::exposure;
        return Reason::ready;
    }
    bool select_depth(const EarlyFields& e, Word state) {
        uint32_t i{}, w{}, h{};
        if (!fetch(state,e.selector,i) || i>1) return false;
        Image ref{};
        auto selected=game::meshDepth::call(g_owner,&ref,reinterpret_cast<void*>(state));
        if (!selected.ok() || selected.value!=&ref || ref==target.colour ||
            !texture(ref,0,4,depth_image,w,h,&depth_format,&depth_usage) || w!=target.width || h!=target.height ||
            depth_image==target_image || (depth_format!=124 && depth_format!=126 && depth_format!=100)) return false;
        target.depth=ref;
        return true;
    }
    bool depth_target(bool half, const EarlyFields& e, Word state) {
        Image ref=target.depth;
        uint32_t w{},h{};
        Word backing{};
        uint8_t fmt{};
        if (half && (!e.half || !fetch(state,e.half,ref) || ref==target.depth)) return false;
        if (ref==target.colour || ref==borrowed || !texture(ref,0,16,backing,w,h,&fmt) ||
            (fmt!=124 && fmt!=126) || backing==picture_image || backing==target_image ||
            (half ? backing==depth_image : backing!=depth_image) ||
            w!=(half ? (target.width+1)/2 : target.width) || h!=(half ? (target.height+1)/2 : target.height))
            return false;
        target.colour=ref;
        target.depth={};
        target.pass=Pass::write;
        target.format=fmt;
        target.width=w; target.height=h;
        return true;
    }
    bool motion_target(const EarlyFields& e, Word input) {
        Image ref{};
        uint32_t w{},h{};
        Word backing{};
        if (!e.motion || !fetch(input,e.motion,ref) || ref==target.depth || ref==target.colour || ref==borrowed ||
            !texture(ref,78,8,backing,w,h) || backing==depth_image || backing==target_image || backing==picture_image ||
            w!=target.width || h!=target.height) return false;
        target.colour=ref;
        target.pass=Pass::motion;
        target.format=78;
        return true;
    }
    bool current(const Target& t) const {
        Word graph{}, graphics{}, backend{}, active{};
        return !broken && !vkwork::gate.stopped() && fetch(scope,0,active) && active == container &&
               fetch(active,0,graph) && graph == t.graph && fetch(graph,l.device,graphics) && graphics == t.graphics &&
               fetch(graphics,l.backend,backend) && backend == t.backend;
    }
    Space space() const {
        return l.upload.inspect(target.graph,heap,6,[](Word p,uint64_t* v){ return fetch(p,0,*v); });
    }
    Block* block() const {
        Word writer{};
        Block* chunk{};
        Block copy{};
        if (!fetch(scope,l.writer,writer) || !fetch(writer,l.chunk,chunk) ||
            !fetch(Word(chunk),0,copy) || !copy.room(8)) return nullptr;
        return chunk;
    }
    bool preflight(uint64_t bytes) const {
        auto* head = block();
        return head && head->room(bytes);
    }
    struct Span { const void* values; uint64_t count; };
    template<class T> Word object(T result) {
        if (!result.ok()) broken = true;
        return result.ok() ? Word(result.value) : 0;
    }
    void* graphics() const { return reinterpret_cast<void*>(target.graphics); }
    void* context() const { return reinterpret_cast<void*>(scope); }
    Word bindings(std::span<const Entry> entries) {
        Span span{entries.data(),entries.size()};
        return object(game::bindingLayoutCreate::call(g_owner,graphics(),&span));
    }
    Word vertices(std::span<const Attribute> attrs) {
        Span span{attrs.data(),attrs.size()};
        return object(game::vertexLayoutCreate::call(g_owner,graphics(),&span));
    }
    size_t stride(Word layout) const { uint8_t v{}; return fetch(layout,l.vertex_stride,v) ? v : 0; }
    Word layout(const Layout& d) {
        return object(game::meshLayoutCreate::call(g_owner,reinterpret_cast<void*>(target.backend),&d));
    }
    Word pipeline(const Pipeline& d) {
        return object(game::meshPipelineCreate::call(g_owner,reinterpret_cast<void*>(target.backend),&d));
    }
    void defer(Word obj) { if (!game::meshObjectRelease::call(g_owner,graphics(),&obj).ok()) broken = true; }
    void release_bindings(Word obj) { if (!game::bindingLayoutRelease::call(g_owner,graphics(),&obj).ok()) broken = true; }
    // The pool owns the graph image. Its clock stamp is renewed by graph_picture every frame.
    Image image(const Pixels*) const { return borrowed; }
    Image sample(Image) const { return borrowed; }
    void release_image(Image) const {}
    bool picture(uint64_t id) {
        uint32_t w{}, h{};
        borrowed = {target.graph,id};
        return borrowed != target.colour && borrowed != target.depth &&
               texture(borrowed,37,4,picture_image,w,h) && picture_image != target_image && picture_image != depth_image;
    }
    Range upload(uint64_t bytes) {
        Range range{};
        alignas(8) uint32_t options[4]{};
        return object(game::uploadRange::call(g_owner,context(),&range,6,bytes,options)) == Word(&range) ? range : Range{};
    }
    Word buffer(const Range& range) { return object(game::meshBuffer::call(g_owner,&range)); }
    Word descriptor(Word bindings, Image img) {
        Record<40> binding[2]{};
        const uint64_t count = target.samples_depth() ? 2 : 1;
        for (uint64_t i=0; i<count; ++i) {
            binding[i].data[0] = 3;
            binding[i].put<8>(i ? target.depth : img);
            binding[i].data[24] = 7;
        }
        Record<32> set{};
        set.data[0] = 3;
        set.put<8>(bindings);
        set.put<16>(binding);
        set.put<24>(count);
        return object(game::descriptorSet::call(g_owner,reinterpret_cast<void*>(target.graph),
                                                  reinterpret_cast<void*>(pool),&set));
    }
    bool declare(Image img) {
        const uint64_t access = 0x400;
        if (!game::passDeclareUse::call(g_owner,context(),&img,7,&access).ok()) broken = true;
        return !broken;
    }
    bool begin(Image img) {
        const uint8_t load[]{1,1,0};
        if (target.pass==Pass::write) {
            if (!game::depthPassBegin::call(g_owner,context(),&img,load,"Kiln mesh depth").ok()) broken = true;
        } else if (!game::passBegin::call(g_owner,context(),&img,load,"Kiln mesh").ok()) broken = true;
        return !broken;
    }
    bool flush() {
        if (!game::passFlushBarriers::call(g_owner,context(),0x7ffffffffULL).ok()) broken = true;
        return !broken;
    }
    void end() { if (!game::passEnd::call(g_owner,context()).ok()) broken = true; }
};
} // namespace kui::mesh
