// SPDX-License-Identifier: MIT
// Production mesh recorder over a strict substitute for the game graphics device.
#include "../mesh_space.h"
#include <cassert>
#include <cstdio>
using namespace kui::mesh;

#include <thread>
#include <string>
#ifdef KILN_COUNT_NEW
// Count scalar operator new in this executable. Keep the allocator and sanitizer interceptors intact.
static thread_local size_t allocations;
extern "C" void* __real__Znwm(size_t);
extern "C" void* __wrap__Znwm(size_t n) {
    ++allocations;
    return __real__Znwm(n);
}
#endif
namespace {
struct Fake {
    enum Fail { none, device, bindings_, layout_, vertices_, stride_, pipeline_, image_, pressure,
                preflight_, range_, bytes_, offset_, buffer_, descriptor_, declare_, begin_, flush_, truncate_ } fail{};
    alignas(8) uint8_t out[160]{};
    uint8_t memory[128]{};
    Block chunk{nullptr, out, out + sizeof out, 0};
    unsigned starts{}, ends{}, binds{}, layouts{}, pipelines{}, images{}, uploads{}, sampled{}, read{}, freed{};
    bool inside{};
    uint64_t next_image{70};
    std::string order;
    bool current(const Target&) { ++read; return fail != device; }
    Space space() { return {{reserve + spare + 128,0,0,16,spare}, 1, fail == pressure ? 130u : 131u, 130}; }
    bool preflight(uint64_t size) { return fail != preflight_ && chunk.room(size); }
    Word bindings(std::span<const Entry> e) {
        assert(e.size() == 1 && e[0].type == 3 && e[0].stages == 2);
        if (fail == bindings_) return 0;
        ++binds; return 11;
    }
    Word layout(const Layout& d) {
        assert(d.data[0] == 11 && d.data[32] == 1);
        if (fail == layout_) return 0;
        ++layouts; return 12;
    }
    Word vertices(std::span<const Attribute> a) {
        assert(a.size() == 3 && a[1].type == 1 && a[2].slot == 2);
        return fail == vertices_ ? 0 : 13;
    }
    size_t stride(Word v) { assert(v == 13); return fail == stride_ ? 255 : sizeof(Vertex); }
    Word pipeline(const Pipeline& p) {
        assert(p.data[120] == 97 && p.data[96] == 13 && p.data[88] == 12 && p.data[124] == 5);
        if (fail == pipeline_) return 0;
        ++pipelines; return 14;
    }
    Image image(const Pixels* px) {
        if (fail == image_) return {};
        if (px) assert(px->valid());
        ++images;
        return {3,++next_image};
    }
    void release_image(Image i) { assert(i.graph == 3 && i.id > 70 && images); --images; ++freed; }
    Image sample(Image i) { return i; }
    void defer(Word obj) {
        if (obj == 14) { assert(pipelines); --pipelines; }
        else { assert(obj == 12 && layouts); --layouts; }
    }
    void release_bindings(Word b) { assert(b == 11 && binds); --binds; }
    Range upload(uint64_t n) {
        assert(n <= sizeof memory);
        ++uploads;
        return {3,15,fail == offset_ ? UINT64_MAX : 128,n - (fail == bytes_),fail == range_ ? nullptr : memory,0};
    }
    uint64_t buffer(const Range& r) { assert(r.id == 15); return fail == buffer_ ? 0 : 16; }
    Word descriptor(Word b, Image i) { assert(b == 11); sampled = unsigned(i.id); return fail == descriptor_ ? 0 : 17; }
    bool declare(Image i) { assert(!inside && i.id == sampled); order += 'D'; return fail != declare_; }
    bool begin(Image i) { assert(i.id == 4 && !inside); if (fail == begin_) return false;
        order += 'B'; ++starts; return inside = true; }
    bool flush() { assert(inside); order += 'F'; return fail != flush_; }
    Block* block() { assert(inside); if (fail == truncate_) chunk.end = out + sizeof(Packet) + 7; return &chunk; }
    void end() { assert(inside && chunk.room(8)); order += 'E'; inside = false; ++ends; }
    void clear() { chunk = {nullptr,out,out + sizeof out,0}; order.clear(); std::memset(out,0,sizeof out); }
    void clean() { assert(!binds && !layouts && !pipelines && !images && starts == ends && !inside); }
};
const uint32_t shader[] = {1}; // these stand in for the cooked stages behind a fake factory
const Program stock{shader,shader};
Target target{1,2,3,10,7,{3,4},1280,720,1,97,true};
auto triangle(int colour = 0, std::shared_ptr<Geometry> data = std::make_shared<Geometry>()) {
    auto m = std::make_shared<Model>();
    data->vertices = {{{-1,-1,0,1},{0,0},{1,1,1,1}},{{1,-1,0,1},{1,0},{1,1,1,1}},{{0,1,0,1},{0,1},{1,1,1,1}}};
    data->indices = {2,0,1};
    m->geometry = std::move(data);
    m->pixels = std::make_shared<Pixels>(Pixels{1,1,{uint8_t(colour),0,0,255}});
    return m;
}
constexpr auto drop = [](auto, auto) { return false; };
void idle() {
    Fake g;
    Recorder recorder;
    Queue q;
    const auto run = [&](const Draw& d) { recorder.record(g,d,target,stock); };
    q.each(1,run);
    assert(!q.active() && !recorder.pending() && !g.read);
    assert(!q.submit(0,triangle(),0) && !q.submit(1,{},0));
    q.each(2,run);
    assert(!q.active() && !recorder.pending() && !g.read && !g.uploads && !g.starts && !g.sampled);
    g.clean();
    std::puts("mesh: no device checks, allocations, calls or copies without a draw");
}
void check_inputs() {
    Queue many;
    auto big = std::make_shared<Geometry>();
    auto large = triangle(0,big);
    big->indices.resize(3 * 131072);
    for (size_t i=0; i<65; ++i) assert(many.submit(i < 17 ? 11 : 22,large,0));
    assert(many.usage(11).owner == 17 && many.usage(11).total == 65);
    many.clear();
    assert(!many.active());
    std::array<uint64_t,12> heap{}, graph{}, ring{};
    auto get = [](Word at, uint64_t* out) { std::memcpy(out, reinterpret_cast<void*>(at), 8); return true; };
    UploadFields positions{16,8,24,16,24,32,8,24,16,8,32,40,48};
    heap[1] = Word(ring.data()); heap[2] = 2; heap[3] = 1; heap[4] = 4; heap[5] = 16;
    heap[6] = spare; heap[11] = 64;
    graph[1] = 9; graph[2] = 140; graph[3] = 130;
    ring[5] = 48; ring[6] = 0; ring[7] = reserve + spare + 128;
    auto inspect = [&](unsigned bit) { return positions.inspect(Word(graph.data()),Word(heap.data()),bit,get); };
    assert(inspect(0).ring.alignment == 16 && inspect(6).ring.alignment == 64);
    assert(inspect(0).room(120,1) && !inspect(6).room(120,1));
    heap[3] = heap[2];
    assert(!inspect(0).room(1,1));
    heap[3] = 1; heap[1] = UINTPTR_MAX - 7;
    assert(!inspect(6).room(1,1));
    auto data = std::make_shared<Geometry>();
    auto model = triangle(0,data);
    assert(model->valid());
    Projection camera;
    camera.view.v[12] = -20;
    camera.projection.v[0] = 2;
    model->transform.v[12] = 21;
    Vertex projected{};
    assert(camera.project(model->transform,data->vertices[1],projected));
    assert(projected.clip[0] == 4 && projected.clip[3] == 1 && projected.uv[0] == 1);
    camera.projection.v[0] = std::numeric_limits<float>::max();
    assert(!camera.project(model->transform,data->vertices[1],projected));
    model->transform.v[12] = NAN; assert(!model->valid()); model->transform = Matrix::identity();
    data->indices[2] = UINT32_MAX; assert(!model->valid());
    data->indices.clear(); assert(!model->valid());
    data->indices = {0,1,2}; data->vertices[1].clip[2] = NAN; assert(!model->valid());
    data->vertices[1].clip[2] = 1; data->vertices[0].uv[1] = INFINITY; assert(!model->valid());
    data->vertices[0].uv[1] = 0; data->vertices[0].tint[3] = NAN; assert(!model->valid());
    Ring r{1024,1020,0,16,1024};
    assert(r.consume(32) && r.live == 36);
    r = {1024,240,1024,16,1024}; assert(!r.consume(1));
    r = {1024,512,0,3,1024}; assert(!r.consume(3));
    r = {1024,40,0,16,1024}; assert(!r.consume(UINT64_MAX));
    Space s{{reserve+spare+128,0,0,16,spare}, 1,131};
    s.free_buffers = 129;
    assert(!s.room(120,2));
    s.free_buffers = 130;
    assert(s.room(120,2)); --s.ring.capacity; assert(!s.room(120,2));
    s.ring.capacity = UINT64_MAX; s.used = UINT64_MAX; assert(!s.room(120,2));
}
void faults() {
    for (unsigned k=Fake::device; k<=Fake::truncate_; ++k) {
        Fake g; g.fail = Fake::Fail(k);
        Draw d(1,1,1,0,triangle());
        Recorder r;
        auto t = target;
        assert(r.record(g,d,t,stock) != Reason::ready);
        assert(g.chunk.count == 0 && g.chunk.write == g.out && !g.inside && g.starts == g.ends);
        for (auto b : g.out) assert(!b);
        t.completed = t.number++;
        r.collect(g,t,drop); g.clean(); assert(!r.pending());
    }
    Fake g;
    Recorder r;
    Draw d(1,1,1,0,triangle());
    for (int i=0;i<4;++i) {
        auto t=target;
        if (!i) t.samples = 4;
        if (i==1) t.format = 78;
        if (i==2) t.writable = false;
        if (i==3) t.colour.graph++;
        assert(r.record(g,d,t,stock) == Reason::target);
    }
    g.chunk.next = &g.chunk; assert(r.record(g,d,target,stock) == Reason::command);
    g.clear(); g.chunk.count = UINT64_MAX; assert(r.record(g,d,target,stock) == Reason::command);
    g.clean();
}
void final_frame() {
    Fake g;
    Recorder r;
    Draw d(11,1,1,0,triangle());
    assert(r.record(g,d,target,stock) == Reason::ready);
#ifdef KILN_COUNT_NEW
    g.clear();
    const auto before = allocations;
    assert(r.record(g,d,target,stock) == Reason::ready);
    assert(allocations == before);
#endif
    d.live = false;
    r.collect(g,target,drop);
    r.closing(g,0,1,2);
    r.closing(g,4,1,2);
    r.closing(g,3,2,1);
    assert(g.images == 1 && g.pipelines == 1);
    r.closing(g,3,1,2);
    r.closing(g,3,1,2);
    assert(!r.pending() && g.freed == 1);
    g.clean();
}
void replacement() {
    Fake g;
    Recorder r;
    Queue q;
    auto t = target;
    const auto m=triangle();
    const auto a=q.submit(11,m,2), b=q.submit(22,m,1);
    assert(a && b && a!=b && !q.submit(22,m,0,a) && !q.erase(11,b));
    std::vector<unsigned> ids;
    auto run = [&](const Draw& d) {
        g.clear();
        assert(r.record(g,d,t,stock) == Reason::ready && g.order=="DBFE");
        ids.push_back(g.sampled);
        assert(g.chunk.count == 4 && g.chunk.write == g.out + 128);
        assert(g.out[0]==16 && g.out[2]==5 && g.out[8]==14);
        assert(g.out[16]==56 && g.out[18]==7 && g.out[24]==12 && g.out[32]==17 && g.out[64]==1);
        assert(g.out[72]==32 && g.out[74]==9 && g.out[80]==16 && g.out[88]==128 && g.out[96]==120);
        assert(g.out[104]==24 && g.out[106]==13 && g.out[108]==3 && g.out[112]==1);
        assert(!std::memcmp(g.memory,&m->geometry->vertices[2],sizeof(Vertex)));
    };
    q.each(t.number,run);
    assert((ids==std::vector<unsigned>{71,72}));
    ++t.number;
    q.each(t.number,[&](const Draw& d){
        if (d.id==a) {
            std::thread update([&]{ assert(q.submit(11,triangle(1),1,a)==a); });
            update.join();
            assert(!d.live && r.record(g,d,t,stock)==Reason::dead);
        }
    });
    q.each(t.number,run);
    assert((ids==std::vector<unsigned>{71,72,73,71}));
    assert(q.erase(11) && q.erase(22) && !q.active());
    unsigned calls = g.read;
    q.each(t.number,run);
    assert(g.read==calls && r.pending());
    r.collect(g,t,drop); assert(!g.freed);
    t.completed=10; r.collect(g,t,drop); assert(g.freed==1 && g.images==2);
    t.completed=11; ++t.number;
    auto wrong=t; ++wrong.backend; r.collect(g,wrong,drop); assert(g.freed==1);
    r.collect(g,t,drop); assert(g.freed==3 && !r.pending()); g.clean();
}
}
int main() {
    idle(); check_inputs(); faults(); replacement(); final_frame();
    std::puts("mesh: 128 byte draw, 18 failure sites, concurrent replacement, ordered owners and completion passed");
}
