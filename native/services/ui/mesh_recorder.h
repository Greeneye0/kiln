// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, bindings, pipeline and descriptor packets)
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, ring accounting and vertex commands)
#pragma once
#include "mesh_material.h"
#include <algorithm>
#include <array>
#include <atomic>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <limits>
#include <memory>
#include <mutex>
#include <span>
#include <vector>

namespace kui::mesh {
using Word = uintptr_t;
struct Image {
    Word graph{};
    uint64_t id{};
    explicit operator bool() const { return graph && id; }
    bool operator==(const Image&) const = default;
};
struct Vertex {
    float clip[4], uv[2], tint[4];
};
struct MaterialVertex {
    Vertex vertex;
    std::array<float,4> parameters, frame;
};
// kiln-game-value: kept: Kiln vertex record of five attributes consumed by mesh.vert.
static_assert(sizeof(MaterialVertex)==72);
struct Matrix {
    float v[16]{};
    bool valid() const {
        for (float f : v) if (!std::isfinite(f)) return false;
        return true;
    }
    static Matrix identity() {
        Matrix m{};
        for (unsigned i = 0; i < 16; i += 5) m.v[i] = 1;
        return m;
    }
};
// The game's view and projection and System.Numerics' row-vector transform have the
// same memory order for this multiply. Keep the products in double until clip space.
struct Projection {
    Matrix view{Matrix::identity()}, projection{Matrix::identity()};
    bool project(const Matrix& model, const Vertex& v, Vertex& out) const {
        std::array<double,4> p{v.clip[0],v.clip[1],v.clip[2],v.clip[3]};
        for (auto* m : {&model, &view, &projection}) {
            std::array<double,4> product{};
            for (unsigned r = 0; r < 4; ++r)
                for (unsigned c = 0; c < 4; ++c) product[r] += m->v[c*4+r] * p[c];
            p = product;
        }
        out = v;
        for (unsigned c = 0; c < 4; ++c) {
            if (!std::isfinite(p[c]) || std::abs(p[c]) > std::numeric_limits<float>::max()) return false;
            out.clip[c] = float(p[c]);
        }
        return true;
    }
};
struct Pixels {
    uint32_t width{}, height{};
    std::vector<uint8_t> rgba;
    bool valid() const {
        return width && height && width <= SIZE_MAX / 4 / height && rgba.size() == size_t(width) * height * 4;
    }
};
struct Pose {
    Word state{}, graph{};
    uint64_t frame{}, time{};
    uint32_t session{}, width{}, height{};
    Projection camera{};
    Matrix transform{};
    float exposure{};
    Image selected{};
    bool follows(const Pose& p) const {
        if (!p.frame || p.frame+1 != frame || !session || p.session!=session || p.graph!=graph ||
            p.state!=state || p.width!=width || p.height!=height || time<p.time || time-p.time>=200) return false;
        // A change in the lens, a teleport or a sharp turn also breaks history.
        const auto& old=p.camera;
        for (unsigned i : {0u,5u,10u,11u,14u,15u})
            if (camera.projection.v[i]!=old.projection.v[i]) return false;
        double step{};
        for (unsigned i=0;i<3;++i) {
            double delta{};
            for (unsigned j=0;j<3;++j) {
                const auto axis=i*4+j;
                if (std::abs(camera.view.v[axis]-old.view.v[axis])>.5f) return false;
                delta += double(camera.view.v[axis])*camera.view.v[12+j] -
                         double(old.view.v[axis])*old.view.v[12+j];
            }
            step+=delta*delta;
        }
        return step<64;
    }
};
// Mutated only inside the single render recorder, never by the publishing thread.
struct History { Pose current{}, previous{}; };
struct Geometry {
    std::vector<Vertex> vertices;
    std::vector<uint32_t> indices;
};
struct Model {
    Matrix transform{Matrix::identity()};
    std::shared_ptr<const Geometry> geometry;
    std::shared_ptr<const Pixels> pixels;
    std::shared_ptr<const uint64_t> picture;
    std::shared_ptr<const uint64_t> watch;
    uint32_t stage{}, depth{};
    bool motion{};
    std::shared_ptr<History> history;
    std::shared_ptr<uint64_t> consumed;
    std::shared_ptr<Selection> material;
    std::shared_ptr<const uint64_t> scene; // a kept picture of the world (scene_picture.h) in the place of `picture`
    uint64_t texture{};                    // the render texture it comes from
    bool valid() const {
        if (!geometry) return false;
        const auto& [vertices, indices]=*geometry;
        if (!transform.valid() || vertices.empty() || indices.empty() || indices.size() % 3 ||
            indices.size() > UINT32_MAX || indices.size() > SIZE_MAX / sizeof(MaterialVertex) ||
            (pixels && !pixels->valid())) return false;
        for (const auto& v : vertices) {
            for (float f : v.clip) if (!std::isfinite(f)) return false;
            for (float f : v.uv) if (!std::isfinite(f)) return false;
            for (float f : v.tint) if (!std::isfinite(f)) return false;
        }
        for (auto i : indices) if (i >= vertices.size()) return false;
        return true;
    }
};

struct Draw {
    uint64_t owner{}, id{}, revision{};
    int32_t priority{};
    std::shared_ptr<const Model> model;
    mutable std::atomic<bool> live{true};
    mutable std::mutex status;
    mutable uint64_t frame{};
    mutable const char* detail{"Waiting for a primary scene."};
    mutable uint32_t effective{};
    mutable uint32_t depth{};
    mutable bool half{}, motion{};
    mutable uint32_t warned{};
    bool publish(uint64_t number, uint32_t stage, const char* why, uint32_t cause = 0) const {
        std::lock_guard lock(status);
        if (!live || (number && frame == number && effective)) return false;
        const bool report = cause && !(warned & cause);
        detail = why;
        effective = stage;
        frame = number;
        warned |= cause;
        return report;
    }
    Draw(uint64_t o, uint64_t h, uint64_t gen, int32_t p, std::shared_ptr<const Model> m)
        : owner(o), id(h), revision(gen), priority(p), model(std::move(m)) {}
};

// Serialize publishers. Recording holds only an immutable snapshot and tests cancellation
// again before emitting. Never hold a service mutex around the allocator or game recorder.
class Queue {
    using List = std::vector<std::shared_ptr<Draw>>;
    std::shared_ptr<const List> list;
    mutable std::mutex mu;
    uint64_t serial{};
    std::shared_ptr<const List> snapshot() const {
        std::lock_guard guard(mu);
        return list;
    }
    static auto by_id(List& l, uint64_t owner, uint64_t id) {
        return std::find_if(l.begin(), l.end(), [&](const auto& d) { return d->owner == owner && d->id == id; });
    }
public:
    bool active() const { return bool(snapshot()); }
    struct Usage { size_t owner{}, total{}; };
    Usage usage(uint64_t owner) const {
        Usage u{};
        if (auto p = snapshot()) for (const auto& d : *p) if (d->live) {
            ++u.total;
            if (d->owner == owner) ++u.owner;
        }
        return u;
    }
    std::shared_ptr<Draw> find(uint64_t owner, uint64_t id) const {
        if (auto p = snapshot()) for (const auto& d : *p)
            if (d->live && d->owner == owner && d->id == id) return d;
        return {};
    }
    bool keep(uint64_t id, uint64_t revision) const {
        if (!id) return active(); // the shared stock pipeline
        if (id >= shared_keys) {  // Kiln's own program for pictures of the world
            if (auto p = snapshot()) for (const auto& d : *p) if (d->live && d->model->scene) return true;
            return false;
        }
        if (auto p = snapshot()) for (const auto& d : *p)
            if (d->live && d->id == id)
                return d->model->material ? d->model->material->keep(revision) : d->revision == revision;
        return false;
    }
    void clear() {
        std::shared_ptr<const List> old;
        {
            std::lock_guard guard(mu);
            old = std::move(list);
            if (old) for (const auto& d : *old) d->live = false;
        }
    }
    uint64_t submit(uint64_t owner, std::shared_ptr<const Model> model, int32_t priority, uint64_t id = 0,
                    uint64_t expected = 0) {
        if (!owner || !model || !model->valid()) return 0;
        for (;;) {
            auto prev = snapshot();
            auto next = prev ? std::make_shared<List>(*prev) : std::make_shared<List>();
            std::shared_ptr<Draw> old;
            uint64_t key = id;
            if (id) {
                auto it = by_id(*next, owner, id);
                if (it == next->end() || !(*it)->live || (*it)->revision == UINT64_MAX ||
                    (expected && (*it)->revision != expected)) return 0;
                old = *it;
                next->erase(it);
            } else {
                std::lock_guard guard(mu);
                if (serial == UINT64_MAX) return 0;
                key = ++serial;
            }
            next->push_back(std::make_shared<Draw>(owner, key, old ? old->revision + 1 : 1, priority, model));
            std::sort(next->begin(), next->end(), [](const auto& a, const auto& b) {
                return a->priority == b->priority ? a->id < b->id : a->priority < b->priority;
            });
            std::lock_guard guard(mu);
            if (list != prev) continue;
            if (old) old->live = false;
            list = std::move(next);
            return key;
        }
    }
    bool erase(uint64_t owner, uint64_t id = 0) {
        for (;;) {
            auto prev = snapshot();
            if (!prev) return false;
            auto matches = [&](const auto& d) { return owner == d->owner && (!id || id == d->id); };
            auto next = std::make_shared<List>();
            for (const auto& d : *prev) if (!matches(d)) next->push_back(d);
            if (next->size() == prev->size()) return false;
            std::lock_guard guard(mu);
            if (prev != list) continue;
            for (const auto& d : *prev) if (matches(d)) d->live = false;
            list = next->empty() ? nullptr : std::move(next);
            return true;
        }
    }
    template<class Visit> void each(uint64_t frame, Visit visit) const {
        if (auto p = snapshot(); frame && p) for (const auto& d : *p) if (d->live) visit(*d);
    }
};

enum class Reason { ready, dead, input, device, target, space, pipeline, image, upload, binding, command, pass,
                    depth, projection, exposure, viewport, motion, history, half, rejected };
inline const char* text(Reason why) {
    switch (why) {
    case Reason::ready: return "";
    case Reason::dead: return "This draw ended or was replaced during recording.";
    case Reason::input: return "Expected finite vertices, complete triangles and RGBA pixels.";
    case Reason::device: return "The game graphics device or its frame changed.";
    case Reason::target: return "The image does not match the active colour attachment.";
    case Reason::space: return "Waiting for space in the game's vertex upload ring or handle table.";
    case Reason::pipeline: return "The game could not prepare the pipeline or vertex layout.";
    case Reason::image: return "The game could not allocate or upload the model's texture.";
    case Reason::upload: return "The vertex upload did not return the requested range and buffer.";
    case Reason::binding: return "The game could not bind the texture for this frame.";
    case Reason::command: return "Waiting for enough contiguous space for the full draw.";
    case Reason::pass: return "The game could not start the colour pass.";
    case Reason::depth: return "Current depth is missing, incompatible or aliases another attachment.";
    case Reason::projection: return "Expected a finite reverse-Z perspective and matching camera jitter.";
    case Reason::exposure: return "Waiting for valid exposure from this view.";
    case Reason::viewport: return "The active viewport and colour dimensions differ.";
    case Reason::motion: return "The motion attachment is missing, incompatible or aliases a sampled image.";
    case Reason::history: return "No continuous previous pose less than 200 ms old.";
    case Reason::half: return "The downsampled depth was unavailable before the second effects pass.";
    case Reason::rejected: return "The device rejected the new material. The previous program is in use.";
    }
    return "Unknown drawing error.";
}

// Advance a private ring copy by exactly the cost the game will see, including tail
// padding at wrap. No addition of two unbounded counters, even on a damaged header.
struct Ring {
    uint64_t capacity{}, head{}, live{}, alignment{}, chunk{};
    bool consume(uint64_t n) {
        if (!capacity || head >= capacity || live > capacity || !alignment || (alignment & (alignment - 1)) ||
            alignment > capacity || !n || n > chunk) return false;
        const auto free = capacity - live;
        const auto at = head >= free ? head - free : head + live;
        const auto pad = (0 - at) & (alignment - 1);
        if (pad > capacity - at) return false;
        const auto cost = n > capacity - at - pad ? capacity - at : pad;
        if (cost > free || n > free - cost) return false;
        live += cost + n;
        return true;
    }
};
constexpr uint64_t reserve = 8ull * 1024 * 1024;
constexpr uint64_t spare = 65536, spare_handles = 128;
struct Space {
    Ring ring;
    uint64_t used{}, limit{}, free_buffers{};
    bool room(uint64_t bytes, uint64_t uploads) const {
        auto plan = ring;
        return uploads <= free_buffers && free_buffers - uploads >= spare_handles &&
               used <= limit && uploads <= limit - used && limit - used - uploads >= spare_handles &&
               plan.consume(bytes) && plan.consume(spare) && plan.capacity - plan.live >= reserve;
    }
};

// Native graph writer ABI. Use an initialized, private contiguous packet. The engine
// consumes four commands and an eight byte EndPass still has to fit in this block.
struct Header { uint16_t size; uint8_t op, flags; };
struct Packet {
    struct Pipeline { Header h{sizeof(Pipeline),5,0}; uint32_t zero{}; Word pipeline{}; } pipeline;
    struct Sets { Header h{sizeof(Sets),7,0}; uint32_t zero{}; Word layout{}, sets[4]{}; uint16_t count{1}, pad[3]{}; } sets;
    struct Bind { Header h{sizeof(Bind),9,0}; uint32_t slot{}; uint64_t buffer{}, offset{}, bytes{}; } bind;
    struct Draw { Header h{sizeof(Draw),13,0}; uint32_t vertices{}, instances{1}, first{}, base{}, zero{}; } draw;
};
// kiln-game-value: kept: sum of the graph packet sizes in CompositeCommand (5,7) and QueueCommand (9,13).
static_assert(sizeof(Packet) == 128 && sizeof(Packet::Pipeline) == 16 && sizeof(Packet::Sets) == 56 &&
              offsetof(Packet::Sets, count) == 48 && sizeof(Packet::Bind) == 32 && sizeof(Packet::Draw) == 24);
struct Range { Word graph{}, id{}; uint64_t offset{}, bytes{}; void* mapped{}; uint64_t remaining{}; };
// kiln-game-value: sigdb render/UploadRange (render.uploadRange) returns three 16-byte words. The last starts with the mapped pointer.
static_assert(sizeof(Range) == 48 && offsetof(Range, mapped) == 32);
struct Block {
    Block* next{};
    uint8_t *write{}, *end{};
    uint64_t count{};
    bool room(uint64_t bytes) const {
        return !next && write && Word(end) >= Word(write) && !(Word(write) & 7) &&
               Word(end) - Word(write) >= bytes && count <= UINT64_MAX - 5;
    }
};
enum class Pass { colour, test, write, motion };
struct Target {
    Word graphics{}, backend{}, graph{};
    uint64_t number{}, completed{};
    Image colour;
    uint32_t width{}, height{}, samples{}, format{};
    bool writable{};
    Projection camera{};
    Pass pass{};
    Image depth{};
    float exposure{1};
    Projection previous{};
    Matrix before{Matrix::identity()};
    uint32_t stage{};
    bool samples_depth() const { return pass == Pass::test || pass == Pass::motion; }
};
struct Objects {
    Word bindings{}, layout{}, vertices{}, pipeline{};
    Image image{};
    Word graphics{}, backend{}, graph{};
    uint32_t format{};
    uint64_t key{}, revision{}, last{};
    Pass pass{};
    uint32_t stage{};
    bool ground{};
    std::shared_ptr<const Artifact> artifact;
};

// A new set of owned resources is built before replacing the old one. Vertex layouts
// belong to the graphics cache. Upload ranges and descriptor sets belong to the frame.
// The device owns the pending GPU free queue, distinct from binding layout release.
template<class Graphics> void release(Graphics& g, Objects& o) {
    if (o.image) g.release_image(o.image);
    if (o.pipeline) g.defer(o.pipeline);
    if (o.layout) g.defer(o.layout);
    if (o.bindings) g.release_bindings(o.bindings);
    o = {};
}


// The shader provider owns these words. No binary program can be passed through the draw API.
struct Program {
    std::span<const uint32_t> vertex, fragment;
    const Material* material{};
    // A picture of the world: the used part of its image, and what brings its light back to this frame's.
    struct Scene { uint32_t width{}, height{}; float exposure{}; };
    const Scene* scene{};
    uint64_t key(uint64_t draw) const { return material && material->shared ? material->shared : draw; }
};
template<size_t N> struct alignas(8) Record {
    uint8_t data[N]{};
    template<size_t At, class T> void put(T v) {
        static_assert(At + sizeof(T) <= N);
        std::memcpy(data + At, &v, sizeof v);
    }
};
using Layout = Record<48>;
using Pipeline = Record<280>;
struct Entry { uint8_t slot{}, type{}; uint16_t stages{}; uint32_t unused[3]{}; };
struct Attribute { uint8_t slot{}, type{}; };
inline Pipeline description(const Objects& o, const Program& program) {
    Pipeline d{};
    d.put<8>(program.vertex.data()); d.put<16>(program.vertex.size_bytes());
    d.put<72>(program.fragment.data()); d.put<80>(program.fragment.size_bytes());
    d.put<88>(o.layout); d.put<96>(o.vertices);
    d.put<104>(uint32_t{0x01000000}); // triangle list
    d.data[109] = 31;
    d.data[120] = uint8_t(o.format);
    for (int i = 0; i < 7; ++i) d.data[121 + 8*i] = 15;
    const uint8_t over[]{1,1,5,1,1,5}; // premultiplied source over
    std::memcpy(d.data + 122, over, sizeof over);
    d.put<176>(uint32_t{0xff00}); d.put<180>(uint32_t{7});
    d.put<184>(uint32_t{0x070000ff}); d.put<188>(uint32_t{0x01000000}); d.put<192>(uint32_t{0x00070000});
    if (o.ground) {
        const uint8_t multiply[]{1,8,1,1,0,1}; // source * destination + destination, keep alpha
        std::memcpy(d.data + 122, multiply, sizeof multiply);
    } else if (o.pass == Pass::write) {
        std::memset(d.data + 120, 0, 56);
        d.put<176>(uint32_t{0xff00} | o.format);
        d.put<192>(uint32_t{0x01060000}); // reverse-Z, greater or equal, depth writes
    } else if (o.pass == Pass::motion) {
        std::memset(d.data + 122, 0, sizeof over);
        d.data[121] = 3;
    }
    const char* names[]{"main","tcs_main","tes_main","ms_main","main"};
    for (unsigned i=0; i<5; ++i) {
        const size_t n = std::strlen(names[i]);
        std::memcpy(d.data + 200 + i*16, &names[i], sizeof names[i]);
        std::memcpy(d.data + 208 + i*16, &n, sizeof n);
    }
    return d;
}
template<class Graphics>
Reason create(Graphics& g, const Draw& draw, const Target& t, const Program& prog, Objects& o) {
    if (prog.vertex.empty() || prog.fragment.empty()) return Reason::pipeline;
    o.graphics = t.graphics; o.backend = t.backend; o.graph = t.graph; o.format = t.format;
    // Borrowed images have their own completion clock and never live in this cache.
    // Their descriptors change per draw. All draws using the stock program can share
    // one layout and pipeline for this backend, graph and colour format.
    if (prog.material) {
        o.artifact=prog.material->code;
        o.key=prog.key(draw.id);
        o.revision=prog.material->code->revision;
        o.stage=t.stage;
        o.ground=prog.material->code->source.ground;
    } else if (!draw.model->picture) { o.key = draw.id; o.revision = draw.revision; }
    o.pass = t.pass;
    constexpr Entry entries[]{{0,3,2},{0,3,2}}; // one samplerless image per binding, in slot order
    o.bindings = g.bindings(std::span{entries}.first(t.samples_depth() ? 2 : 1));
    if (!o.bindings) return Reason::pipeline;
    Layout layout{};
    layout.put<0>(o.bindings);
    layout.put<32>(uint32_t{1});
    o.layout = g.layout(layout);
    if (!o.layout) return Reason::pipeline;
    constexpr Attribute attributes[]{{0,3},{1,1},{2,3},{3,3},{4,3}};
    o.vertices = g.vertices(std::span{attributes}.first(prog.material ? 5 : 3));
    if (!o.vertices || g.stride(o.vertices) != (prog.material ? sizeof(MaterialVertex) : sizeof(Vertex)))
        return Reason::pipeline;
    o.pipeline = g.pipeline(description(o, prog));
    if (!o.pipeline) return Reason::pipeline;
    if (!draw.model->picture) {
        o.image = g.image(draw.model->pixels.get());
        if (!o.image || o.image.graph != t.graph || o.image == t.colour) {
            if (o.image == t.colour || o.image.graph != t.graph) o.image = {};
            return Reason::image;
        }
    }
    // Texture allocation may have scheduled a copy. Even a later failed draw must keep it alive.
    o.last = t.number;
    return Reason::ready;
}

// Render thread only. All retirement nodes, the complete packet and the mapped range exist
// before opening the pass. A frame-owned descriptor or upload is never reused by another frame.
class Recorder {
    std::vector<Objects> resources;
    std::vector<Vertex> projected;  // render-thread scratch shared by successive passes and draws
    static bool same(const Target& t, const Objects& o) {
        return o.graphics == t.graphics && o.backend == t.backend && o.graph == t.graph;
    }
public:
    bool pending() const { return !resources.empty(); }
    // The graph's own close entry is the last legal release point. The engine itself
    // releases its stock references here and then destroys the slot table, so no later
    // frame can reuse these slots. Reference drops still use its deferred GPU free queue.
    template<class Graphics> void closing(Graphics& g, Word graph, Word graphics, Word backend) {
        if (!graph || !graphics || !backend) return;
        std::erase_if(resources, [&](Objects& o) {
            if (o.graph != graph || o.graphics != graphics || o.backend != backend) return false;
            release(g, o);
            return true;
        });
        if (resources.empty()) std::vector<Vertex>().swap(projected);
    }
    template<class Graphics, class Keep> void collect(Graphics& g, const Target& t, Keep keep) {
        std::erase_if(resources, [&](Objects& o) {
            if (!same(t, o) || o.last > t.completed || keep(o.key, o.revision)) return false;
            release(g, o);
            return true;
        });
        if (resources.empty()) std::vector<Vertex>().swap(projected);
    }
    template<class Graphics> Reason record(Graphics& g, const Draw& draw, const Target& t, const Program& prog) {
        if (!draw.live) return Reason::dead;
        if (!draw.model || !draw.model->valid()) return Reason::input;
        if (!t.graphics || !t.backend || !t.graph || !t.number || t.completed >= t.number || !g.current(t))
            return Reason::device;
        const bool format = t.pass == Pass::write ? t.format == 126 || t.format == 124 :
                            t.pass == Pass::motion ? t.format == 78 : t.format == 97;
        if (t.graph != t.colour.graph || !t.colour || !t.writable || !t.width || !t.height ||
            t.samples != 1 || !format) return Reason::target;
        if (t.samples_depth() && (!t.depth || t.depth.graph != t.graph || t.depth == t.colour)) return Reason::depth;
        const auto& model = *draw.model;
        if (!t.camera.view.valid() || !t.camera.projection.valid()) return Reason::target;
        const auto* material=prog.material;
        if (material && (!material->code || !model.picture || !t.stage ||
            (t.pass!=Pass::colour && t.pass!=Pass::test) ||
            t.samples_depth()!=material->code->source.depth)) return Reason::pipeline;
        const auto* scene=prog.scene;
        if (scene && (!model.picture || !scene->width || !scene->height || scene->width>4096 || scene->height>4096 ||
            !std::isfinite(scene->exposure) || scene->exposure<=0)) return Reason::image;
        // 1 + (width-1) + (height-1)*4096 is exact in a float; mesh.frag takes it apart.
        const float used=scene ? float(1+(scene->width-1)+(scene->height-1)*4096) : 0;
        const float light=scene ? scene->exposure : t.exposure;
        const auto stride=material ? sizeof(MaterialVertex) : sizeof(Vertex);
        const auto& [vertices,indices]=*model.geometry;
        const uint64_t bytes = indices.size() * stride;
        auto it = std::find_if(resources.begin(), resources.end(), [&](const Objects& o) {
            const bool match = material ? (o.key==prog.key(draw.id) && o.revision==material->code->revision && o.stage==t.stage) :
                               model.picture ? !o.key : (o.key == draw.id && o.revision == draw.revision);
            return match && same(t,o) && o.format == t.format && o.pass == t.pass;
        });
        constexpr uint64_t room = sizeof(Packet) + 8;
        const bool make = it == resources.end();
        if (!g.space().room(bytes, make && !model.picture ? 2 : 1)) return Reason::space;
        if (!g.preflight(room)) return Reason::command;
        try { projected.resize(vertices.size()); }
        catch (...) { return Reason::space; }
        for (size_t i = 0; i < projected.size(); ++i) {
            auto& v = projected[i];
            if (!t.camera.project(model.transform, vertices[i], v)) return Reason::input;
            if (t.pass == Pass::motion) {
                Vertex old{};
                if (!t.previous.project(t.before, vertices[i], old)) return Reason::history;
                for (unsigned j = 0; j < 2; ++j)
                    v.tint[j] = old.clip[j] + (t.camera.projection.v[8+j] - t.previous.projection.v[8+j]) * old.clip[3];
                v.tint[2] = old.clip[3];
            } else if (!material) for (unsigned j = 0; j < 3; ++j) v.tint[j] *= t.exposure;
            for (float c : v.tint) if (!std::isfinite(c)) return Reason::input;
            // Depth and motion only ask whether the model covers a pixel. A picture of the world does, everywhere, but
            // the plain programs know nothing of the part used: they read its first texel.
            if (scene && !material) v.uv[0]=v.uv[1]=0;
        }
        if (make) {
            try { resources.emplace_back(); }
            catch (...) { return Reason::space; }
            it = resources.end() - 1;
            const Reason r = create(g, draw, t, prog, *it);
            if (r != Reason::ready) {
                release(g, *it);
                resources.pop_back();
                return r;
            }
        }
        auto& o = *it;
        if (!g.current(t)) return Reason::device;
        const Image picture = g.sample(o.image);
        if (!picture || picture.graph != t.graph || picture == t.colour || picture == t.depth) return Reason::target;
        if (g.stride(o.vertices) != stride) return Reason::pipeline;
        const auto available = g.space();
        if (!available.room(bytes, 1)) return Reason::space;
        const auto range = g.upload(bytes);
        if (range.graph != t.graph || !range.id || !range.mapped || range.bytes != bytes ||
            range.offset > UINT64_MAX - bytes || range.offset % available.ring.alignment ||
            Word(range.mapped) > UINTPTR_MAX - bytes) return Reason::upload;
        const auto buffer = g.buffer(range);
        if (!buffer) return Reason::upload;
        if (!draw.live) return Reason::dead;
        auto* dst = static_cast<uint8_t*>(range.mapped);
        for (auto idx : indices) {
            if (material) {
                const auto& p=t.camera.projection.v;
                const MaterialVertex v{projected[idx], material->parameters, {light,p[10],p[14],used}};
                std::memcpy(dst,&v,sizeof v);
            } else std::memcpy(dst, &projected[idx], sizeof(Vertex));
            dst += stride;
        }
        const auto set = g.descriptor(o.bindings, picture);
        if (!set) return Reason::binding;
        Packet p{};
        p.pipeline.pipeline = o.pipeline;
        p.sets.layout = o.layout; p.sets.sets[0] = set;
        p.bind.buffer = buffer; p.bind.offset = range.offset; p.bind.bytes = bytes;
        p.draw.vertices = uint32_t(indices.size());
        if (!g.current(t)) return Reason::device;
        if (!draw.live) return Reason::dead;
        o.last = std::max(o.last, t.number);
        if (!g.declare(picture)) return Reason::binding;
        if (t.samples_depth() && !g.declare(t.depth)) return Reason::binding;
        if (!g.begin(t.colour)) return Reason::pass;
        struct End { Graphics& g; ~End() { g.end(); } } end{g};
        if (!g.flush()) return Reason::pass;
        if (!draw.live) return Reason::dead;
        // Begin and flush can both change the active block. Never use an earlier cursor.
        Block* block = g.block();
        if (!block || !block->room(room)) return Reason::command;
        std::memcpy(block->write, &p, sizeof p);
        block->write += sizeof p;
        block->count += 4;
        return Reason::ready;
    }
};
} // namespace kui::mesh
