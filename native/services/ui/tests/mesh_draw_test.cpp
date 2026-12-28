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
Mem inputs, z[2], small, vectors;
Mem material_vertices;
int material_builds{}, projections{};
bool reject_program{};
void (*during_flush)(){};
unsigned depth_slot{};
std::string passes;
alignas(8) uint8_t bytes[512];
Block chunk;
int calls{}, links{}, watches{}, pools{}, draws{}, ended{}, released{}, checks{}, messages{}, borrows{};
uint64_t picture_serial{};
struct GameImages final : kpicture::Engine {
    uint64_t next{50};
    int made{};
    kpicture::Call allocate(uint64_t g,uint32_t,uint32_t,bool,kpicture::Ref* out) override {
        ++made; *out={g,++next}; return kpicture::Call::ok;
    }
    kpicture::Call release(uint64_t,kpicture::Ref*) override { --made; return kpicture::Call::ok; }
} game_images;
kpicture::Core scenes(game_images);
uint64_t described{};   // the picture the last descriptor names
bool refuse_scene{}, end_during_bind{}, texture_ended{};
KilnGameFuncFn closing{};
void* cookie{};
bool loaded{}, deny{}, feedback{}, no_memory{};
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
        {"preview/texture.image",24},{"mesh/vertices.stride",34},
        {"mesh/state.depth_index",160},{"mesh/state.viewport",168},{"mesh/state.half",184},
        {"upscale/client.in.render",112},{"mesh/input.exposure",160},{"mesh/input.motion",48}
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
    case game::meshDepth::kStableId:
        assert(second==camera.ptr());
        *reinterpret_cast<Image*>(first)={graph.ptr(),4+depth_slot};
        ret=first; break;
    case game::resolveHandle::kStableId: {
        const auto& h = *reinterpret_cast<const Image*>(first);
        assert(h.graph == graph.ptr());
        ret = h.id == 2 || feedback ? texture.ptr() : h.id==4 || h.id==5 ? z[h.id-4].ptr() :
              h.id==6 ? small.ptr() : h.id==7 ? vectors.ptr() : picture.ptr();
        break;
    }
    case game::bindingLayoutCreate::kStableId: assert(first == graphics.ptr()); ret=100; break;
    case game::meshLayoutCreate::kStableId: assert(first == backend.ptr()); ret=101; break;
    case game::vertexLayoutCreate::kStableId: {
        assert(first == graphics.ptr());
        const auto count=reinterpret_cast<const Graphics::Span*>(second)->count;
        assert(count==3 || count==5);
        ret=count==3 ? vertices.ptr() : material_vertices.ptr();
        break;
    }
    case game::meshPipelineCreate::kStableId: {
        assert(first==backend.ptr());
        auto& p=*reinterpret_cast<const Pipeline*>(second);
        Word layout{};
        std::memcpy(&layout,p.data+96,sizeof layout);
        ret=102;
        if (layout==material_vertices.ptr()) {
            ++material_builds;
            if (p.data[123]==8) ++projections;
            if (reject_program) ret=0;
        }
        break;
    }
    case game::uploadRange::kStableId: {
        auto amount=read_arg<uint64_t,3>(f);
        assert((first == scope.ptr() && read_arg<uint8_t,2>(f) == 6 && (amount==120 || amount==216)));
        *reinterpret_cast<Range*>(second) = Range{graph.ptr(),3,64,amount,memory.data};
        ret=second;
        break;
    }
    case game::meshBuffer::kStableId: assert(reinterpret_cast<Range*>(first)->id==3); ret=103; break;
    case game::descriptorSet::kStableId: {
        assert(first == graph.ptr() && second == 42);
        const auto* set = read_arg<const Word*,2>(f);
        assert(set[0]==3 && set[1]==100 && set[2] && (set[3]==1 || set[3]==2));
        const auto* binding = reinterpret_cast<const Word*>(set[2]);
        assert(binding[0]==3 && binding[1]==graph.ptr() && binding[2]>2 && binding[3]==7);
        described=binding[2];
        if (set[3]==2) assert(binding[5]==3 && binding[6]==graph.ptr() &&
                             binding[7]==4+depth_slot && binding[8]==7);
        ret=104; break;
    }
    case game::passDeclareUse::kStableId: assert(first==scope.ptr()); break;
    case game::passBegin::kStableId:
        assert(first==scope.ptr()); ++draws;
        passes+=reinterpret_cast<Image*>(second)->id==7 ? 'M' : 'C'; break;
    case game::depthPassBegin::kStableId:
        assert(first==scope.ptr()); ++draws;
        assert(reinterpret_cast<Image*>(second)->id==6 || reinterpret_cast<Image*>(second)->id==4+depth_slot);
        passes+=reinterpret_cast<Image*>(second)->id==6 ? 'H' : 'Z'; break;
    case game::passFlushBarriers::kStableId:
        assert(draws == ended+1);
        if (during_flush) during_flush();
        break;
    case game::passEnd::kStableId: assert(draws == ++ended); break;
    case game::bindingLayoutRelease::kStableId:
    case game::meshObjectRelease::kStableId: assert(first==graphics.ptr()); ++released; break;
    default: assert(false);
    }
    gf::detail::write_ret(f,ret);
    return KILN_OK;
}
// A picture of the world on a model: until one is finished the model's own, then the newest finished one with the size
// it used, in every pass of the mesh. `step` starts a frame, `close` ends the game's graph.
template<class Step,class Close>
void scene_texture(kui::stages::Frame& f,kui::stages::Stage& s,KilnRenderMesh d,KilnRenderMeshState& status,Step step,Close close) {
    using kui::stages::Place;
    constexpr KilnHandle texture_id=900;
    const auto before=s;
    camera.put(160,depth_slot);
    KilnHandle mesh{},next{};
    d.move=d.cut=0; d.stage=KILN_RENDER_BEFORE_AA; d.depth=KILN_MESH_DEPTH_WRITE; d.motion=1;
    assert(submit(11,0,&d,&mesh)==KILN_OK);
    KilnRenderMeshTexture t{};
    assert(kui::mesh::texture(11,mesh,texture_id,&t)==KILN_ERR_INVALID_ARGUMENT);   // no size
    t.size=sizeof t;
    assert(texture_read(11,mesh,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_NONE && !*t.detail);
    assert(!scenes.busy());
    assert(kui::mesh::texture(22,mesh,texture_id,&t)==KILN_ERR_NOT_FOUND && *t.detail);
    t.size=sizeof t;
    assert(kui::mesh::texture(11,mesh,texture_id+1,&t)==KILN_ERR_NOT_FOUND && *t.detail);
    t.size=sizeof t;
    refuse_scene=true;
    assert(kui::mesh::texture(11,mesh,texture_id,&t)==KILN_ERR_UNAVAILABLE && *t.detail);
    refuse_scene=false;
    assert(!scenes.leased());
    end_during_bind=true;
    assert(kui::mesh::texture(11,mesh,texture_id,&t)==KILN_ERR_NOT_FOUND && !scenes.leased());
    end_during_bind=texture_ended=false;
    t.size=sizeof t;
    assert(kui::mesh::texture(11,mesh,texture_id,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_WAITING && *t.detail && t.texture==texture_id);
    auto aa=[&] {
        s.description=inputs.data; s.bit=KILN_RENDER_BEFORE_AA; s.place=Place::record; visit(f,s);
        assert(kui::mesh::read(11,mesh,&status)==KILN_OK && draws==ended);
    };
    auto capture=[&](uint32_t w,uint32_t h,float exposure) {
        kpicture::Description what;
        what.frame=f.number; what.session=f.session; what.width=w; what.height=h; what.exposure=exposure;
        kpicture::Write out;
        assert(scenes.begin(texture_id,graph.ptr(),what,&out));
        scenes.executed(out.serial);
        kpicture::Camera c;
        for (int i=0;i<16;i+=5) c.view[i]=c.projection[i]=1;
        c.view[12]=float(f.number);
        scenes.pose(0,f.number,c);
    };
    inputs.put(160,2.f);
    const int built=material_builds;
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); assert(status.drawn && passes=="CZ" && described<50 && material_builds==built);
    capture(640,360,.5f);
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); assert(status.drawn && described<50);                         // the GPU has not finished it
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); assert(passes=="CZM" && described==51 && material_builds==built+1);
    const uint64_t first=f.number-2;
    t.size=sizeof t;
    assert(texture_read(11,mesh,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_SHOWN && t.frame==first && t.width==640 &&
           t.height==360 && t.exposure==.5f && t.has_camera && t.view[12]==float(first) && !*t.detail);
    // The colour pass alone carries the size used and the light of both frames: 2.0 now over 0.5 then.
    d.motion=0; d.depth=KILN_MESH_DEPTH_TEST;
    assert(submit(11,mesh,&d,&next)==KILN_OK && next==mesh);            // a new model keeps the texture
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); assert(passes=="C" && described==51 && material_builds==built+1);
    MaterialVertex sent{};
    std::memcpy(&sent,memory.data,sizeof sent);
    assert(sent.frame[0]==4 && sent.frame[3]==float(1+639+359*4096) && sent.parameters==(std::array<float,4>{}));
    // A new size must stay hidden until the new copy finishes, even with a mod's own program.
    capture(256,256,2.f);
    KilnRenderMaterial tint{};
    tint.size=sizeof tint; tint.kind=KILN_MATERIAL_PROGRAM; tint.fragment[0]=16; tint.parameters[0]=.25f;
    assert(material(11,mesh,&tint)==KILN_OK);
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); std::memcpy(&sent,memory.data,sizeof sent);
    assert(described==51 && sent.frame[3]==float(1+639+359*4096));
    step(); scenes.pump(graph.ptr(),f.number,f.completed);
    aa(); std::memcpy(&sent,memory.data,sizeof sent);
    assert(passes=="C" && sent.frame[0]==1 && sent.frame[3]==float(1+255+255*4096) && sent.parameters[0]==.25f &&
           material_builds==built+2 && game_images.made==3 && described==52);
    // Its program is refused by the driver: Kiln's plain one shows the same picture.
    tint.fragment[0]=17; reject_program=true;
    assert(material(11,mesh,&tint)==KILN_OK);
    reject_program=true;
    step(); aa(); reject_program=false;
    assert(passes=="C" && *status.detail && described==52);
    // After the game's anti-aliasing the picture stays as it was taken.
    tint.kind=KILN_MATERIAL_STOCK; tint.fragment[0]=0; tint.parameters[0]=0;
    d.stage=KILN_RENDER_AFTER_SCENE; d.depth=0;
    assert(submit(11,mesh,&d,&next)==KILN_OK);
    step(); s.bit=KILN_RENDER_AFTER_SCENE; visit(f,s); std::memcpy(&sent,memory.data,sizeof sent);
    assert(passes=="C" && sent.frame[0]==1 && sent.frame[3]==float(1+255+255*4096));
    // A second mesh shares the image. Moving keeps the texture; clearing one gives its lease back alone.
    KilnHandle twin{};
    assert(submit(11,0,&d,&twin)==KILN_OK);
    t.size=sizeof t;
    assert(kui::mesh::texture(11,twin,texture_id,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_SHOWN && game_images.made==3);
    d.move=1; d.transform[12]=3;
    assert(submit(11,mesh,&d,&next)==KILN_OK && queue.find(11,mesh)->model->texture==texture_id);
    d.move=0;
    t.size=sizeof t;
    assert(kui::mesh::texture(11,mesh,0,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_NONE && !t.texture && scenes.leased());
    // The texture ends under the other: it falls back to its own picture and says so.
    scenes.drop(texture_id);
    step(); s.bit=KILN_RENDER_AFTER_SCENE; visit(f,s);
    assert(passes=="CC" && described<50);
    t.size=sizeof t;
    assert(texture_read(11,twin,&t)==KILN_OK && t.state==KILN_MESH_TEXTURE_WAITING && *t.detail);
    retire(11);
    f.completed=f.number;
    scenes.pump(graph.ptr(),f.number+1,f.number);
    assert(!scenes.busy() && !game_images.made);
    inputs.put(160,1.f);
    s=before;
    close();
    assert(!links && !watches && !pools && !renderer.recorder.pending());
    assert(kui::mesh::texture(11,mesh,texture_id,&t)!=KILN_OK);
    std::puts("mesh draw: pictures of the world passed");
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
    for (unsigned bit = 1; bit <= KILN_RENDER_BEFORE_AA; bit <<= 1) {
        s.bit = bit;
        visit(f,s);
    }
    assert(!calls && !watches && !checks && !links && !borrows && !pools);
    s.scope=scope.data; s.bit=KILN_RENDER_AFTER_SCENE; s.colour={graph.ptr(),2};
    visit(f,s);
    assert(!room_for_picture(graph.ptr(),heap.ptr(),4));
    assert(!calls && !watches && !checks && !links && !borrows && !pools);
    // A material cannot register a model or resolve fields, even if its program is valid.
    KilnRenderMaterial mat{};
    mat.size=sizeof mat;
    mat.kind=KILN_MATERIAL_GROUND;
    mat.parameters[0]=mat.parameters[3]=1;
    assert(material(11,1,&mat)==KILN_ERR_NOT_FOUND && *mat.detail);
    assert(!calls && !watches && !checks && !links && !borrows && !pools && !renderer.recorder.pending());
    KilnRenderMeshVertex v[3]{};
    uint32_t indices[]{0,1,2};
    KilnRenderMesh d{};
    d.size=sizeof d; d.stage=s.bit; d.vertices=v; d.vertex_count=3; d.indices=indices; d.index_count=3;
    for (int i=0;i<16;i+=5) d.transform[i]=1;
    KilnHandle a{}, b{};
    deny=true;
    assert(submit(11,0,&d,&a)==KILN_ERR_UNAVAILABLE && !pools && !links && !watches);
    deny=false;
    d.stage=KILN_RENDER_BEFORE_AA;
    assert(submit(11,0,&d,&a)==KILN_OK && watches && links);
    retire(11);
    assert(!watches && !links && !pools);
    auto after_stop = calls;
    s.bit=KILN_RENDER_BEFORE_AA;
    visit(f,s);
    assert(after_stop==calls && !borrows);
    d.stage=s.bit=KILN_RENDER_AFTER_SCENE;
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
    assert(read(22,b,nullptr)==KILN_OK && !watches && links==1 && !pools);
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
    assert(read(11,a,nullptr)==KILN_OK && !watches && links==1 && !pools);
    kui::mesh::pictures_pumped(graph.ptr(),f.number-1);
    assert(released==3 && links && !watches);
    kui::mesh::pictures_pumped(graph.ptr(),f.number);
    assert(released==6 && !links && !watches);
    // Retired during the first allocation, before a single visit. A failed allocation
    // gives back the demand as soon as the pump has observed the empty graph.
    assert(submit(11,0,&d,&a)==KILN_OK);
    assert(room_for_picture(graph.ptr(),heap.ptr(),4));
    retire(11);
    assert(links && !watches && !pools);
    pictures_pumped(graph.ptr(),f.number);
    assert(!links && !watches && !room_for_picture(graph.ptr(),heap.ptr(),4));
    for (auto* t : {&z[0],&z[1],&small,&vectors}) {
        *t=texture;
        t->put(13,uint8_t{126}); t->put(18,uint8_t{20}); t->put(24,t->ptr());
    }
    small.put(4,640); small.put(8,360);
    vectors.put(13,uint8_t{78}); vectors.put(18,uint8_t{8});
    Matrix proj{};
    proj.v[0]=proj.v[5]=proj.v[11]=1; proj.v[14]=.01f; proj.v[8]=.0002f;
    camera.put(80,proj); camera.put(168,1280); camera.put(172,720);
    camera.put(184,Image{graph.ptr(),6});
    inputs.put(48,Image{graph.ptr(),7}); inputs.put(112,1280); inputs.put(116,720); inputs.put(160,1.f);
    f.session=1;
    Pose last{1,2,3,1000,4,1280,720}, current=last;
    current.frame++; current.time=1199; assert(current.follows(last));
    current.time=1200; assert(!current.follows(last));
    current.time=1199; current.width++; assert(!current.follows(last));
    current.width--; current.camera.view.v[12]=10; assert(!current.follows(last));
    auto step=[&] {
        ++f.number; f.completed=f.number-2; depth_slot^=1; camera.put(160,depth_slot); f.water_returned=false;
        chunk={nullptr,bytes,bytes+sizeof bytes,0}; passes.clear();
    };
    using kui::stages::Place;
    auto stage=[&](uint32_t bit, Place place=Place::record) {
        s.description=inputs.data; s.bit=bit; s.place=place; visit(f,s);
        assert(read(11,a,&status)==KILN_OK && draws==ended);
    };
    auto aa=[&]{ stage(KILN_RENDER_BEFORE_AA); };
    d.stage=KILN_RENDER_BEFORE_AA; d.depth=KILN_MESH_DEPTH_WRITE; d.motion=1;
    assert(submit(11,0,&d,&a)==KILN_OK);
    step(); stage(KILN_RENDER_BEFORE_GLOW,Place::glow); assert(passes.empty()); aa(); aa();
    assert(passes=="CZ" && status.drawn && status.effective_depth==2 && !status.motion && *status.detail);
    step(); aa(); aa(); assert(passes=="CZM" && status.motion);
    d.move=1; d.transform[12]=1;
    assert(submit(11,a,&d,&next)==KILN_OK && next==a && pools==1);
    aa(); assert(passes=="CZM");
    step(); aa(); assert(passes=="CZM");
    d.cut=1; assert(submit(11,a,&d,&next)==KILN_OK);
    step(); aa(); assert(passes=="CZ" && !status.motion);
    d.move=d.cut=0;
    step(); vectors.put(13,uint8_t{97}); aa(); assert(passes=="CZ" && !status.motion && *status.detail);
    vectors.put(13,uint8_t{78});
    step(); z[depth_slot].put(4,640); aa(); assert(!status.drawn && passes.empty()); z[depth_slot].put(4,1280);
    step(); z[depth_slot].put(24,texture.ptr()); aa(); assert(!status.drawn && passes.empty());
    z[depth_slot].put(24,z[depth_slot].ptr());
    step(); inputs.put(160,0.f); aa(); assert(passes.empty()); inputs.put(160,1.f);
    step(); inputs.put(112,640); aa(); assert(passes.empty()); inputs.put(112,1280);
    step(); camera.put(160,2u); aa(); assert(passes.empty());
    step(); proj.v[10]=.1f; camera.put(80,proj); aa(); assert(passes.empty());
    proj.v[10]=0; camera.put(80,proj);
    step(); aa(); assert(passes=="CZ");
    d.stage=0; assert(submit(11,a,&d,&next)==KILN_OK);
    step(); stage(KILN_RENDER_BEFORE_WATER,Place::water); assert(passes=="CZ");
    f.water_returned=true;
    stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects1); stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects2);
    stage(KILN_RENDER_BEFORE_GLOW,Place::glow); aa();
    assert(passes=="CZH" && status.half_depth && status.effective==KILN_RENDER_BEFORE_WATER);
    step(); stage(KILN_RENDER_BEFORE_GLOW,Place::glow); aa();
    assert(passes=="CZM" && status.effective==KILN_RENDER_BEFORE_GLOW);
    step(); stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects1);
    stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects2); aa();
    assert(passes=="CZM" && !status.half_depth && *status.detail);  // no downsample
    step(); stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects1);
    f.water_returned=true;
    small.put(8,359); stage(KILN_RENDER_BEFORE_EFFECTS,Place::effects2); aa();
    assert(passes=="CZM" && !status.half_depth && *status.detail);
    step(); stage(KILN_RENDER_BEFORE_GLOW,Place::glow);
    depth_slot^=1; camera.put(160,depth_slot); aa();
    assert(passes=="CZ" && !status.motion && *status.detail);  // changed after blending
    step(); aa(); assert(passes=="CZM" && status.effective==KILN_RENDER_BEFORE_AA);
    d.depth=KILN_MESH_DEPTH_TEST; d.motion=0; d.stage=KILN_RENDER_BEFORE_AA;
    assert(submit(11,a,&d,&next)==KILN_OK);
    step(); aa(); assert(passes=="C" && status.effective_depth==1);
    material_vertices.put(34,uint8_t{72});
    assert(!material_builds && !projections);
    assert(material(22,a,&mat)==KILN_ERR_NOT_FOUND && *mat.detail);
    assert(material(11,a,&mat)==KILN_OK && !*mat.detail);
    step(); aa(); assert(passes=="C" && status.drawn && material_builds==1 && projections==1);
    mat.kind=KILN_MATERIAL_PROGRAM;
    mat.vertex[0]=16; mat.fragment[0]=1;
    assert(material(11,a,&mat)==KILN_ERR_INVALID_ARGUMENT && *mat.detail);
    mat.vertex[0]=1; mat.fragment[0]=16;
    assert(material(11,a,&mat)==KILN_OK);
    reject_program=true;
    step(); aa(); assert(passes=="C" && status.drawn && *status.detail && material_builds==2);
    step(); aa(); assert(passes=="C" && *status.detail && material_builds==2);
    reject_program=false;
    assert(material(11,a,&mat)==KILN_OK);
    step(); aa(); assert(passes=="C" && !*status.detail && material_builds==3);
    std::weak_ptr<const Artifact> last_good=queue.find(11,a)->model->material->good.load()->code;
    auto geometry=queue.find(11,a)->model->geometry;
    mat.parameters[0]=.5f;
    assert(material(11,a,&mat)==KILN_OK);
    assert(queue.find(11,a)->model->geometry==geometry);
    step(); aa(); assert(passes=="C" && material_builds==3);
    MaterialVertex sent{};
    std::memcpy(&sent,memory.data,sizeof sent);
    assert(sent.parameters[0]==.5f && sent.frame[0]>0);
    assert(submit(22,0,&d,&b)==KILN_OK && material(22,b,&mat)==KILN_OK);
    step(); aa(); assert(passes=="CC" && material_builds==4);
    retire(22);
    step(); texture.put(13,uint8_t{37}); aa(); texture.put(13,uint8_t{97});
    assert(passes.empty() && !status.drawn && *status.detail);
    step(); feedback=true; aa(); feedback=false; assert(passes.empty());
    static KilnHandle changing{};
    changing=a;
    during_flush=[] {
        KilnRenderMaterial reset{};
        reset.size=sizeof reset;
        assert(material(11,changing,&reset)==KILN_OK);
    };
    step(); aa(); during_flush=nullptr;
    assert(!chunk.count && passes=="C" && draws==ended && !last_good.expired());
    step(); aa(); assert(passes=="C" && chunk.count==4 && status.drawn);
    assert(!last_good.expired());
    step(); aa(); assert(last_good.expired());
    d.depth=0; assert(submit(11,a,&d,&next)==KILN_OK);
    mat.fragment[0]=22;
    assert(material(11,a,&mat)==KILN_ERR_INVALID_ARGUMENT && *mat.detail);
    step(); camera.put(160,2u); aa(); assert(passes=="C" && !status.effective_depth);
    retire(11); closing(&c,cookie); assert(!links && !watches && !pools);
    const auto idle=calls+checks+borrows;
    assert(material(11,a,&mat)==KILN_ERR_NOT_FOUND && *mat.detail);
    visit(f,s);
    assert(calls+checks+borrows==idle && !links && !watches && !pools && !renderer.recorder.pending());
    scene_texture(f,s,d,status,step,[&]{ closing(&c,cookie); });
    assert(submit(11,0,&d,&a)==KILN_OK);
    // No memory while a model is drawn: the meshes stop, and nothing reaches the game's frame.
    no_memory=true;
    step(); visit(f,s); no_memory=false;
    assert(passes.empty() && draws==ended && failed);
    const auto stopped_at=calls;
    step(); visit(f,s); assert(calls==stopped_at && draws==ended);
    failed=false;
    mat.fragment[0]=16;
    assert(material(11,a,&mat)==KILN_OK);
    step(); aa(); assert(passes=="C" && status.drawn);
    kui::vkwork::gate.stop();
    step(); visit(f,s); assert(passes.empty());
    assert(material(11,a,&mat)==KILN_ERR_UNAVAILABLE && *mat.detail);
    invalidate(KILN_RENDER_STAGES_DEVICE);
    assert(read(11,a,&status)==KILN_ERR_NOT_FOUND && !watches && !pools);
    closing(&c,cookie);
    assert(!links && !renderer.recorder.pending());
    shutdown();
    assert(submit(11,0,&d,&next)==KILN_ERR_REVOKED);
    gf::bind(nullptr);
    std::puts("mesh draw: zero idle work, graph close, menu drain, depth, motion, half, light, material fallback and reload passed");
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
    if (!s) --watches; else s->supported=s->available=all;
    return KILN_OK;
}
}
namespace rtex {
bool texture_size(KilnOwner owner,KilnHandle t,uint32_t* w,uint32_t* h) {
    *w=1280; *h=720;
    return owner==11 && t==900 && !texture_ended;
}
}
namespace scene_pictures {
Lease keep(KilnOwner owner,KilnHandle t,uint32_t w,uint32_t h,bool depth,const char** why) {
    if (refuse_scene) return *why="refused", Lease{};
    if (end_during_bind) { texture_ended=true; scenes.drop(t); }
    return Lease(new uint64_t(scenes.bind(owner,t,w,h,depth)),[](const uint64_t* p){ scenes.unbind(*p); delete p; });
}
bool sample(uint64_t lease,uintptr_t g,uint64_t frame,kpicture::Shown* out,const char** why) { return scenes.sample(lease,g,frame,out,why); }
bool latest(uint64_t lease,kpicture::Description* out,const char** why) { return scenes.latest(lease,out,why); }
}
namespace native_images {
KilnResult KILN_CALL picture_create(KilnOwner,uint32_t,uint32_t,const uint8_t*,size_t,KilnHandle* out) {
    ++pools; *out=++picture_serial; return KILN_OK;
}
KilnResult KILN_CALL picture_release(KilnOwner,KilnHandle) { --pools; return KILN_OK; }
bool graph_picture(KilnOwner,KilnHandle h,uintptr_t,uint64_t,uint64_t& id) {
    if (no_memory) throw std::bad_alloc();
    ++borrows; id=h+10; return loaded;
}
bool graph_pending() { return false; }
void graph_close(uintptr_t) {}
}
}
#include "work_time_stub.h"
int main(){run();}
