// SPDX-License-Identifier: MIT
// Copyright (c) 2026 GreeneyeDS (Town Portals 2.0.14, bindings, pipeline and descriptor packets)
// Copyright (c) 2026 Greeneye0 (The Worst Map Mod 1.4.7, ring accounting and vertex commands)
#pragma once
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
struct Model {
    Matrix transform{Matrix::identity()};
    std::vector<Vertex> vertices;
    std::vector<uint32_t> indices;
    std::shared_ptr<const Pixels> pixels;
    std::shared_ptr<const uint64_t> picture;
    bool valid() const {
        if (!transform.valid() || vertices.empty() || indices.empty() || indices.size() % 3 ||
            indices.size() > UINT32_MAX || indices.size() > SIZE_MAX / sizeof(Vertex) ||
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
        if (auto p = snapshot()) for (const auto& d : *p)
            if (d->live && d->id == id && d->revision == revision) return true;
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
    uint64_t submit(uint64_t owner, std::shared_ptr<const Model> model, int32_t priority, uint64_t id = 0) {
        if (!owner || !model || !model->valid()) return 0;
        for (;;) {
            auto prev = snapshot();
            auto next = prev ? std::make_shared<List>(*prev) : std::make_shared<List>();
            std::shared_ptr<Draw> old;
            uint64_t key = id;
            if (id) {
                auto it = by_id(*next, owner, id);
                if (it == next->end() || (*it)->revision == UINT64_MAX) return 0;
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

enum class Reason { ready, dead, input, device, target, space, pipeline, image, upload, binding, command, pass };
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
struct Target {
    Word graphics{}, backend{}, graph{};
    uint64_t number{}, completed{};
    Image colour;
    uint32_t width{}, height{}, samples{}, format{};
    bool writable{};
    Projection camera{};
};
struct Objects {
    Word bindings{}, layout{}, vertices{}, pipeline{};
    Image image{};
    Word graphics{}, backend{}, graph{};
    uint32_t format{};
    uint64_t key{}, revision{}, last{};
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
struct Program { std::span<const uint32_t> vertex, fragment; };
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
    if (!draw.model->picture) { o.key = draw.id; o.revision = draw.revision; }
    constexpr Entry entries[]{{0,3,2}}; // samplerless sampled image, addressed in integer texels
    o.bindings = g.bindings(std::span{entries});
    if (!o.bindings) return Reason::pipeline;
    Layout layout{};
    layout.put<0>(o.bindings);
    layout.put<32>(uint32_t{1});
    o.layout = g.layout(layout);
    if (!o.layout) return Reason::pipeline;
    constexpr Attribute attributes[]{{0,3},{1,1},{2,3}};
    o.vertices = g.vertices(std::span{attributes});
    if (!o.vertices || g.stride(o.vertices) != sizeof(Vertex)) return Reason::pipeline;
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
    }
    template<class Graphics, class Keep> void collect(Graphics& g, const Target& t, Keep keep) {
        std::erase_if(resources, [&](Objects& o) {
            if (!same(t, o) || o.last > t.completed || keep(o.key, o.revision)) return false;
            release(g, o);
            return true;
        });
    }
    template<class Graphics> Reason record(Graphics& g, const Draw& draw, const Target& t, const Program& prog) {
        if (!draw.live) return Reason::dead;
        if (!draw.model || !draw.model->valid()) return Reason::input;
        if (!t.graphics || !t.backend || !t.graph || !t.number || t.completed >= t.number || !g.current(t))
            return Reason::device;
        if (t.graph != t.colour.graph || !t.colour || !t.writable || !t.width || !t.height ||
            t.samples != 1 || t.format != 97) return Reason::target;
        const auto& model = *draw.model;
        if (!t.camera.view.valid() || !t.camera.projection.valid()) return Reason::target;
        const uint64_t bytes = model.indices.size() * sizeof(Vertex);
        auto it = std::find_if(resources.begin(), resources.end(), [&](const Objects& o) {
            const bool match = model.picture ? !o.key : (o.key == draw.id && o.revision == draw.revision);
            return match && same(t,o) && o.format == t.format;
        });
        constexpr uint64_t room = sizeof(Packet) + 8;
        const bool make = it == resources.end();
        if (!g.space().room(bytes, make && !model.picture ? 2 : 1)) return Reason::space;
        if (!g.preflight(room)) return Reason::command;
        std::vector<Vertex> projected;
        try { projected.resize(model.vertices.size()); }
        catch (...) { return Reason::space; }
        for (size_t i = 0; i < projected.size(); ++i)
            if (!t.camera.project(model.transform, model.vertices[i], projected[i])) return Reason::input;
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
        if (!picture || picture.graph != t.graph || picture == t.colour) return Reason::target;
        if (g.stride(o.vertices) != sizeof(Vertex)) return Reason::pipeline;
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
        for (auto idx : model.indices) {
            std::memcpy(dst, &projected[idx], sizeof(Vertex));
            dst += sizeof(Vertex);
        }
        const auto set = g.descriptor(o.bindings, picture);
        if (!set) return Reason::binding;
        Packet p{};
        p.pipeline.pipeline = o.pipeline;
        p.sets.layout = o.layout; p.sets.sets[0] = set;
        p.bind.buffer = buffer; p.bind.offset = range.offset; p.bind.bytes = bytes;
        p.draw.vertices = uint32_t(model.indices.size());
        if (!g.current(t)) return Reason::device;
        if (!draw.live) return Reason::dead;
        o.last = std::max(o.last, t.number);
        if (!g.declare(picture)) return Reason::binding;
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
