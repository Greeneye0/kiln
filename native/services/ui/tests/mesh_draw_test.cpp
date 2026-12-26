// SPDX-License-Identifier: MIT
// The real demand/owner bridge, GF arguments and graph writer over synthetic renderer records.
#include <cassert>
#include <cstdio>
#include <string_view>
#include "../mesh_draw.cpp"
namespace {
using namespace kui::mesh;
namespace gf = kiln::gate::functions;
using gf::detail::read_arg;
struct Mem {
    alignas(16) uint8_t data[512]{};
    template<class T> void put(unsigned offset,T value) {
        assert(offset + sizeof value <= sizeof data);
        std::memcpy(data + offset,&value,sizeof value);
    }
    Word ptr() { return Word(data); }
};
Mem scope, graph, container, writer, backend, graphics, methods, camera, texture, picture, vertices, heap, ring, memory;
alignas(8) uint8_t bytes[512];
Block chunk;
int calls{}, links{}, watches{}, pools{}, draws{}, ended{}, released{}, checks{}, messages{}, borrows{};
uint64_t picture_serial{};
KilnGameFuncFn closing{};
void* cookie{};
bool loaded{}, deny{}, feedback{};
KilnResult field(KilnStr key,int64_t* out) {
    ++checks;
    using namespace std::literals;
    std::string_view n(key.ptr,key.len);
    static constexpr std::pair<std::string_view,int> table[]{
        {"mesh/graph.limit",32},{"mesh/graph.used",24},{"mesh/graph.free",16},{"mesh/heap.count",16},
        {"mesh/heap.current",24},{"mesh/ring.stride",32},{"mesh/heap.rings",8},{"mesh/ring.capacity",24},
        {"mesh/ring.live",16},{"mesh/ring.head",8},{"mesh/heap.align",112},{"mesh/heap.usage",48},
        {"render/heap.limit",32},{"preview/owner.device",8},{"preview/device.backend",8},{"mesh/scope.heap",16},
        {"mesh/state.view",16},{"mesh/state.projection",80},{"upscale/client.ctx.writer",8},{"upscale/client.writer.chunk",8},
        {"upscale/client.chunk.write",8},{"upscale/client.chunk.end",16},{"upscale/client.chunk.count",24},
        {"preview/texture.width",4},{"preview/texture.height",8},{"preview/texture.type",12},{"preview/texture.format",13},
        {"preview/texture.layers",14},{"preview/texture.mips",16},{"preview/texture.samples",17},{"preview/texture.usage",18},
        {"preview/texture.image",24},{"mesh/vertices.stride",34}
    };
    for (const auto& [name,v] : table) if (n == name) { *out=v; return KILN_OK; }
    return KILN_ERR_NOT_FOUND;
}
KilnResult dispatch(KilnOwner owner,uint32_t id,KilnCallFrame* f) {
    assert(owner == kui::g_owner);
    ++calls;
    auto first = read_arg<Word,0>(f);
    auto second = read_arg<Word,1>(f);
    Word ret{};
    switch (id) {
    case game::resolveHandle::kStableId: {
        const auto& h = *reinterpret_cast<const Image*>(first);
        assert(h.graph == graph.ptr());
        ret = h.id == 2 || feedback ? texture.ptr() : picture.ptr();
        break;
    }
    case game::bindingLayoutCreate::kStableId: assert(first == graphics.ptr()); ret=100; break;
    case game::meshLayoutCreate::kStableId: assert(first == backend.ptr()); ret=101; break;
    case game::vertexLayoutCreate::kStableId: assert(first == graphics.ptr()); ret=vertices.ptr(); break;
    case game::meshPipelineCreate::kStableId: assert(first == backend.ptr()); ret=102; break;
    case game::uploadRange::kStableId:
        assert((first == scope.ptr() && read_arg<uint8_t,2>(f) == 6 && read_arg<uint64_t,3>(f) == 120));
        *reinterpret_cast<Range*>(second) = Range{graph.ptr(),3,64,120,memory.data};
        ret=second;
        break;
    case game::meshBuffer::kStableId: assert(reinterpret_cast<Range*>(first)->id==3); ret=103; break;
    case game::descriptorSet::kStableId: {
        assert(first == graph.ptr() && second == 42);
        const auto* set = read_arg<const Word*,2>(f);
        assert(set[0]==3 && set[1]==100 && set[2] && set[3]==1);
        const auto* binding = reinterpret_cast<const Word*>(set[2]);
        assert(binding[0]==3 && binding[1]==graph.ptr() && binding[2]>2 && binding[3]==7);
        ret=104; break;
    }
    case game::passDeclareUse::kStableId: assert(first==scope.ptr()); break;
    case game::passBegin::kStableId: assert(first==scope.ptr()); ++draws; break;
    case game::passFlushBarriers::kStableId: assert(draws == ended+1); break;
    case game::passEnd::kStableId: assert(draws == ++ended); break;
    case game::bindingLayoutRelease::kStableId:
    case game::meshObjectRelease::kStableId: assert(first==graphics.ptr()); ++released; break;
    default: assert(false);
    }
    gf::detail::write_ret(f,ret);
    return KILN_OK;
}
void run() {
    KilnApi api{};
    KilnGateFunctionsApi functions{};
    functions.header.size=sizeof functions;
    functions.address=[](uint32_t id)->Word {return id;};
    functions.state=[](uint32_t){return KILN_GF_STATE_RESOLVED;};
    functions.call=dispatch;
    functions.subscribe=[](KilnOwner,const KilnGameFuncSubDesc* d,KilnGameFuncFn cb,void* data,KilnHandle* out)->KilnResult {
        assert(d->func_id == game::graphClose::kStableId);
        if (deny) return KILN_ERR_UNAVAILABLE;
        closing=cb; cookie=data; *out=19; ++links; return KILN_OK;
    };
    functions.unsubscribe=[](KilnHandle h)->KilnResult {assert(h==19 && links); --links; return KILN_OK;};
    gf::bind(&functions);
    kui::g_api=&api;
    api.constant=field;
    api.feature=[](KilnStr){return true;};
    kui::stages::Frame f{};
    f.kind=kui::stages::Kind::primary; f.graph=graph.ptr(); f.device=graphics.ptr(); f.state=camera.ptr();
    f.number=20; f.completed=18;
    kui::stages::Stage s{};
    s.scope=scope.data; s.bit=KILN_RENDER_AFTER_SCENE; s.colour={graph.ptr(),2};
    visit(f,s);
    assert(!room_for_picture(graph.ptr(),heap.ptr(),4));
    assert(!calls && !watches && !checks && !links && !borrows && !pools);
    KilnRenderMeshVertex v[3]{};
    uint32_t indices[]{0,1,2};
    KilnRenderMesh d{};
    d.size=sizeof d; d.stage=s.bit; d.vertices=v; d.vertex_count=3; d.indices=indices; d.index_count=3;
    for (int i=0;i<16;i+=5) d.transform[i]=1;
    KilnHandle a{}, b{};
    deny=true;
    assert(submit(11,0,&d,&a)==KILN_ERR_UNAVAILABLE && !pools && !links && !watches);
    deny=false;
    assert(submit(11,0,&d,&a)==KILN_OK && a);
    assert(submit(22,0,&d,&b)==KILN_OK && b!=a);
    assert(watches==1 && links==1 && pools==2);
    assert(read(22,a,nullptr)==KILN_ERR_NOT_FOUND);
    KilnRenderMeshState status{};
    assert(read(11,a,&status)==KILN_ERR_INVALID_ARGUMENT);
    status.size=sizeof status;
    assert(read(11,a,&status)==KILN_OK && !status.drawn && status.generation==1);
    graph.put(8,graphics.ptr()); graph.put(16,Word(1024)); graph.put(32,Word(1024));
    graphics.put(8,backend.ptr()); backend.put(0,methods.ptr());
    methods.put(56,Word(game::meshLayoutCreate::kStableId)); methods.put(64,Word(game::meshPipelineCreate::kStableId));
    scope.put(0,container.ptr()); scope.put(8,writer.ptr()); scope.put(16,heap.ptr());
    container.put(0,graph.ptr()); container.put(16,Word(42));
    camera.put(16,Matrix::identity()); camera.put(80,Matrix::identity());
    heap.put(8,ring.ptr()); heap.put(16,Word(1)); heap.put(32,spare); ring.put(24,reserve*2);
    assert(room_for_picture(graph.ptr(),heap.ptr(),4));
    ring.put(16,reserve);
    assert(!room_for_picture(graph.ptr(),heap.ptr(),4));
    ring.put(16,Word(0));
    for (auto* t:{&texture,&picture}) {
        t->put(4,1280); t->put(8,720); t->put(12,uint8_t{1}); t->put(14,uint16_t{1});
        t->put(16,uint8_t{1}); t->put(17,uint8_t{1}); t->put(24,t->ptr());
    }
    texture.put(13,uint8_t{97}); texture.put(18,uint8_t{8});
    picture.put(13,uint8_t{37}); picture.put(18,uint8_t{4});
    vertices.put(34,uint8_t{40}); writer.put(8,&chunk); chunk={nullptr,bytes,bytes+sizeof bytes,0};
    visit(f,s); assert(borrows == 2 && !draws);
    ++f.number; loaded=true; feedback=true; visit(f,s); assert(!draws);
    ++f.number; feedback=false; visit(f,s); visit(f,s);
    assert(draws==2 && ended==2 && chunk.count==8 && chunk.write==bytes+256);
    assert(read(11,a,&status)==KILN_OK && status.drawn && status.effective == s.bit);
    KilnHandle next{};
    indices[1]=UINT32_MAX;
    assert(submit(11,a,&d,&next)==KILN_ERR_INVALID_ARGUMENT && !next);
    indices[1]=1;
    assert(submit(11,a,&d,&next)==KILN_OK && next==a);
    assert(read(11,a,&status)==KILN_OK && status.generation==2 && !status.drawn);
    assert(read(22,b,&status)==KILN_OK && status.generation==1 && status.drawn);
    retire(11);
    assert(read(11,a,&status)==KILN_ERR_NOT_FOUND);
    ++f.number; visit(f,s); assert(draws==3 && ended==3 && !released);
    assert(read(22,b,nullptr)==KILN_OK && watches==1 && links==1 && !pools);
    Word owner=graph.ptr();
    KilnGameFuncCall c{}; KilnCallFrame frame{};
    gf::detail::write_arg<0>(&frame,&owner); c.frame=&frame;
    closing(&c,cookie);
    // One pipeline, layout and binding layout per graph even with two model owners.
    assert(released==3 && !links && !watches);
    auto prior=calls; visit(f,s); assert(prior==calls);
    ++f.number; chunk={nullptr,bytes,bytes+sizeof bytes,0};
    assert(submit(11,0,&d,&a)==KILN_OK);
    visit(f,s); assert(draws==4 && ended==4);
    assert(read(11,a,nullptr)==KILN_OK && watches==1 && links==1 && !pools);
    kui::mesh::pictures_pumped(graph.ptr(),f.number-1);
    assert(released==3 && links && watches);
    kui::mesh::pictures_pumped(graph.ptr(),f.number);
    assert(released==6 && !links && !watches);
    // Retired during the first allocation, before a single visit. A failed allocation
    // gives back the demand as soon as the pump has observed the empty graph.
    assert(submit(11,0,&d,&a)==KILN_OK);
    assert(room_for_picture(graph.ptr(),heap.ptr(),4));
    retire(11);
    assert(links && watches && !pools);
    pictures_pumped(graph.ptr(),f.number);
    assert(!links && !watches && !room_for_picture(graph.ptr(),heap.ptr(),4));
    shutdown();
    assert(submit(11,0,&d,&next)==KILN_ERR_REVOKED);
    gf::bind(nullptr);
    std::puts("mesh draw: zero idle work, GF arguments, aliases, 4 draws, shared pipeline, graph close and menu drain passed");
}
}
namespace kui {
const KilnApi* g_api{};
KilnOwner g_owner=77;
void logf(int,const char*,...) { ++messages; }
bool image_decode_png(const void*,size_t,std::vector<uint8_t>*,uint32_t*,uint32_t*) { return false; }
namespace stages {
KilnResult KILN_CALL watch(KilnOwner,uint32_t,KilnHandle* h){ ++watches; *h=1; return KILN_OK; }
KilnResult KILN_CALL read(KilnOwner,KilnHandle,KilnRenderStages* s) {
    if (!s) --watches; else s->supported=s->available=KILN_RENDER_AFTER_SCENE;
    return KILN_OK;
}
}
namespace native_images {
KilnResult KILN_CALL picture_create(KilnOwner,uint32_t,uint32_t,const uint8_t*,size_t,KilnHandle* out) {
    ++pools; *out=++picture_serial; return KILN_OK;
}
KilnResult KILN_CALL picture_release(KilnOwner,KilnHandle) { --pools; return KILN_OK; }
bool graph_picture(KilnOwner,KilnHandle h,uintptr_t,uint64_t,uint64_t& id) { ++borrows; id=h+10; return loaded; }
bool graph_pending() { return false; }
void graph_close(uintptr_t) {}
}
}
int main(){run();}
