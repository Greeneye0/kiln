// SPDX-License-Identifier: MIT
// gate: binder localRender (demand-scoped game graph observer, immutable models)
#include "mesh_draw.h"
#include "mesh_device.h"
#include "native_images.h"
#include "render_texture_core.h"
#include "render_texture_vk.h"
#include "scene_picture.h"
#include "work_time.h"
#include "shaders/mesh_spv.h"
#include <chrono>

namespace kui::mesh {
namespace {
namespace gf = kiln::gate::functions;
struct Links { gf::Subscription closing; };
struct Watch {
    KilnHandle id{};
    ~Watch() { if (id) stages::read(g_owner,id,nullptr); }
};
struct Picture {
    KilnOwner owner{};
    KilnHandle pool{};
    std::shared_ptr<Links> links;
    ~Picture() { if (pool) native_images::picture_release(owner,pool); }
};
Fields fields;
EarlyFields early;
std::once_flag check_early;
bool has_early{};
std::weak_ptr<Watch> watchers[stages::all+1];
std::once_flag check;
std::atomic<bool> available{};
std::atomic<bool> stopped{}, failed{};
std::atomic_flag large_count{}, large_model{};
std::atomic<uint64_t> epoch{};
std::mutex links_mu;
std::weak_ptr<Links> current_links;
Queue queue;

// Only the renderer and its synchronous graph destructor own the cache. A second recorder
// never waits for another worker. Mod threads cancel snapshots and release private pools.
struct Renderer {
    std::atomic_flag active{};
    std::shared_ptr<Links> drain;
    Recorder recorder;
    void drain_if_done() {
        if (!recorder.pending() && !native_images::graph_pending()) drain.reset();
    }
} renderer;
struct Recording {
    bool entered{!renderer.active.test_and_set()};
    ~Recording() { if (entered) renderer.active.clear(); }
};
void stop_graph() {
    if (!failed.exchange(true)) logf(KILN_LOG_WARN,"render: stopping mesh recording after a graphics call failed");
}
void close_graph(game::graphClose::BeforeEvent& ev) {
    Word graph{};
    if (!fetch(Word(ev.ownerSlot),0,graph) || !graph) return;
    Recording recording;
    if (!recording.entered) { stop_graph(); return; }
    Graphics g{fields};
    if (!g.device(graph)) return;
    renderer.recorder.closing(g,graph,g.target.graphics,g.target.backend);
    native_images::graph_close(graph);
    renderer.drain_if_done();
    if (g.broken) stop_graph();
}
std::shared_ptr<Links> demand() {
    {
        std::lock_guard lock(links_mu);
        if (auto p = current_links.lock()) return p;
    }
    auto fresh = std::make_shared<Links>();
    fresh->closing = game::graphClose::before<&close_graph>(g_owner);
    if (!fresh->closing) return {};
    std::lock_guard lock(links_mu);
    if (auto p = current_links.lock()) return p;
    current_links = fresh;
    return fresh;
}

std::shared_ptr<const uint64_t> stage_watch(uint32_t mask) {
    {
        std::lock_guard lock(links_mu);
        if (auto p=watchers[mask].lock()) return {p,&p->id};
    }
    auto fresh=std::make_shared<Watch>();
    if (stages::watch(g_owner,mask,&fresh->id)!=KILN_OK) return {};
    std::lock_guard lock(links_mu);
    if (auto p=watchers[mask].lock()) return {p,&p->id};
    watchers[mask]=fresh;
    return {fresh,&fresh->id};
}

KilnResult make_picture(KilnOwner owner, const KilnRenderMesh& d, Model& model) {
    const uint8_t white[]{255,255,255,255};
    const uint8_t* data = d.picture;
    std::vector<uint8_t> decoded;
    uint32_t w = d.width, h = d.height;
    size_t bytes = d.bytes;
    if (!data) {
        if (bytes || w || h || d.png) return KILN_ERR_INVALID_ARGUMENT;
        data = white;
        w = h = 1;
        bytes = sizeof white;
    } else if (d.png) {
        if (d.png != 1 || w || h || !krtex::png_size(data,bytes,&w,&h) ||
            w > krtex::kMaxSide || h > krtex::kMaxSide || !w || !h ||
            !image_decode_png(data,bytes,&decoded,&w,&h)) return KILN_ERR_INVALID_ARGUMENT;
        data = decoded.data();
        bytes = decoded.size();
    }
    auto picture = std::make_shared<Picture>();
    picture->owner = owner;
    const auto rc = native_images::picture_create(owner,w,h,data,bytes,&picture->pool);
    if (rc != KILN_OK) return rc;
    picture->links = demand();
    if (!picture->links) return KILN_ERR_UNAVAILABLE;
    model.picture = {picture, &picture->pool};
    return KILN_OK;
}
void publish(const Draw& d, uint64_t frame, Reason why, uint32_t effective=0) {
    const auto detail = text(why);
    if (d.publish(frame,why == Reason::ready ? effective : 0,detail,
                  why == Reason::ready ? 0 : 1u << unsigned(why)))
        logf(KILN_LOG_WARN,"render: mesh %llu skipped (%s)",static_cast<unsigned long long>(d.id),detail);
}
} // namespace

KilnResult KILN_CALL submit(KilnOwner owner, KilnHandle id, const KilnRenderMesh* d, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!owner || !d || d->size < sizeof *d || d->move>1 || d->cut>1 ||
        (!d->move && (!d->vertices || !d->indices || !d->vertex_count || !d->index_count ||
         d->index_count % 3 || (d->stage & (d->stage-1)) || d->stage>KILN_RENDER_AFTER_SCENE ||
         d->depth>KILN_MESH_DEPTH_WRITE || d->motion>1 || (d->motion && !d->depth) ||
         (d->stage==KILN_RENDER_AFTER_SCENE && d->depth)))) return KILN_ERR_INVALID_ARGUMENT;
    if (stopped || owner_gone(owner)) return KILN_ERR_REVOKED;
    auto old=queue.find(owner,id);
    if ((id || d->move) && !old) return KILN_ERR_NOT_FOUND;
    const auto request = epoch.load();
    try {
        std::call_once(check,[]{ available = fields.resolve(); });
        if (!available || failed) return KILN_ERR_UNAVAILABLE;
        if (d->move) {
            auto moved=std::make_shared<Model>(*old->model);
            std::memcpy(moved->transform.v,d->transform,sizeof d->transform);
            if (!moved->transform.valid()) return KILN_ERR_INVALID_ARGUMENT;
            if (d->cut) moved->history=std::make_shared<History>();
            if (stopped || owner_gone(owner) || request!=epoch) return KILN_ERR_REVOKED;
            *out=queue.submit(owner,moved,old->priority,id,old->revision);
            return *out ? KILN_OK : KILN_ERR_NOT_FOUND;
        }
        if (d->stage!=KILN_RENDER_AFTER_SCENE)
            std::call_once(check_early,[]{ has_early=early.resolve(); });
        auto model = std::make_shared<Model>();
        model->stage=d->stage;
        model->depth=d->depth;
        model->motion=d->motion;
        model->history=std::make_shared<History>();
        model->consumed=old ? old->model->consumed : std::make_shared<uint64_t>(0);
        std::memcpy(model->transform.v,d->transform,sizeof d->transform);
        auto geometry=std::make_shared<Geometry>();
        geometry->vertices.reserve(d->vertex_count);
        for (uint32_t i = 0; i < d->vertex_count; ++i) {
            const auto& v = d->vertices[i];
            geometry->vertices.push_back({{v.position[0],v.position[1],v.position[2],1},{v.uv[0],v.uv[1]},
                                      {v.tint[0],v.tint[1],v.tint[2],v.tint[3]}});
        }
        geometry->indices.assign(d->indices,d->indices+d->index_count);
        model->geometry=std::move(geometry);
        if (!model->valid()) return KILN_ERR_INVALID_ARGUMENT;
        const auto rc = make_picture(owner,*d,*model);
        if (rc != KILN_OK) return rc;
        if (stopped || request != epoch || owner_gone(owner)) return KILN_ERR_REVOKED;
        uint32_t mask=d->stage ? d->stage : stages::early;
        if (mask & stages::early) mask|=KILN_RENDER_BEFORE_AA;
        if (d->depth==KILN_MESH_DEPTH_WRITE && (mask & (KILN_RENDER_BEFORE_WATER|KILN_RENDER_BEFORE_EFFECTS)))
            mask|=KILN_RENDER_BEFORE_WATER|KILN_RENDER_BEFORE_EFFECTS;
        model->watch=stage_watch(mask);
        if (!model->watch) return KILN_ERR_UNAVAILABLE;
        // The texture is set apart from the model and stays: also one another thread sets meanwhile.
        uint64_t handle{};
        do {
            if (old) model->scene=old->model->scene, model->texture=old->model->texture;
            handle = queue.submit(owner,model,d->priority,id,old ? old->revision : 0);
        } while (!handle && id && (old=queue.find(owner,id)));
        if (!handle) return id ? KILN_ERR_NOT_FOUND : KILN_ERR_INTERNAL;
        if (stopped || request != epoch || owner_gone(owner)) {
            queue.erase(owner,handle);
            return KILN_ERR_REVOKED;
        }
        *out = handle;
        const auto count = queue.usage(owner);
        if ((count.owner > 16 || count.total > 64) && !large_count.test_and_set())
            logf(KILN_LOG_WARN,"render: more than 16 retained meshes for one mod or 64 in the scene");
        if (d->index_count > 3 * 131072 && !large_model.test_and_set())
            logf(KILN_LOG_WARN,"render: a mesh exceeds 131072 triangles and may run out of upload space");
        return KILN_OK;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
KilnResult KILN_CALL material(KilnOwner owner, KilnHandle id, KilnRenderMaterial* m) {
    if (!m || m->size<sizeof *m) return KILN_ERR_INVALID_ARGUMENT;
    auto refuse=[&](KilnResult rc,const char* why) {
        std::snprintf(m->detail,sizeof m->detail,"%s",why);
        return rc;
    };
    const auto request=epoch.load();
    if (!owner || stopped || owner_gone(owner)) return refuse(KILN_ERR_REVOKED,"The owner has stopped.");
    if (failed || vkwork::gate.stopped()) return refuse(KILN_ERR_UNAVAILABLE,"The renderer stopped after a graphics failure.");
    try {
        auto old=queue.find(owner,id);
        if (!old) return refuse(KILN_ERR_NOT_FOUND,"This owner has no such mesh.");
        const auto& model=*old->model;
        Source source{};
        source.depth=model.depth!=0;
        source.ground=m->kind==KILN_MATERIAL_GROUND;
        std::copy_n(m->vertex,4,source.vertex.begin());
        std::copy_n(m->fragment,4,source.fragment.begin());
        if (m->kind>KILN_MATERIAL_PROGRAM || (!m->kind && (source.vertex!=Ops{} || source.fragment!=Ops{})))
            return refuse(KILN_ERR_INVALID_ARGUMENT,"Invalid material kind or unexpected stages.");
        for (auto f:m->parameters) if (!std::isfinite(f))
            return refuse(KILN_ERR_INVALID_ARGUMENT,"Material parameters must be finite.");
        if (source.ground && (m->parameters[3]<=0 || m->parameters[0]<0 || m->parameters[1]<0 || m->parameters[2]<0))
            return refuse(KILN_ERR_INVALID_ARGUMENT,"Supply nonnegative light gain and positive reach.");
        std::shared_ptr<Selection> selection;
        if (m->kind) {
            if (model.motion || model.depth==KILN_MESH_DEPTH_WRITE)
                return refuse(KILN_ERR_INVALID_ARGUMENT,"Custom coverage requires motion and depth writes off.");
            if (const auto* why=cook::validate(source)) return refuse(KILN_ERR_INVALID_ARGUMENT,why);
            auto pick=std::make_shared<Material>();
            auto previous=model.material ? model.material->good.load() : nullptr;
            // Changing a parameter neither recompiles nor rekeys the shader pair.
            const auto same=[&](const auto& p){ return p && p->code->source==source; };
            if (same(previous)) pick->code=previous->code;
            else if (model.material && !model.material->rejected && same(model.material->requested))
                pick->code=model.material->requested->code;
            else pick->code=cook::make(source,old->revision+1);
            if (!pick->code) return refuse(KILN_ERR_UNAVAILABLE,"Material modules did not match the fixed interface.");
            std::copy_n(m->parameters,4,pick->parameters.begin());
            selection=std::make_shared<Selection>();
            selection->requested=pick;
            selection->good.store(previous);
        }
        auto next=std::make_shared<Model>(model);
        next->material=std::move(selection);
        if (stopped || owner_gone(owner) || request!=epoch ||
            !queue.submit(owner,next,old->priority,id,old->revision))
            return refuse(KILN_ERR_NOT_FOUND,"This mesh was replaced or retired while cooking.");
        *m->detail=0;
        return KILN_OK;
    } catch (...) { return refuse(KILN_ERR_INTERNAL,"Could not allocate the mesh material."); }
}
namespace {
void describe(const Model& m, KilnRenderMeshTexture* out) {
    *out={};
    out->size=sizeof *out;
    out->texture=m.texture;
    if (!m.scene) return;
    out->state=KILN_MESH_TEXTURE_WAITING;
    kpicture::Description p;
    const char* why="";
    if (!scene_pictures::latest(*m.scene,&p,&why)) {
        std::snprintf(out->detail,sizeof out->detail,"%s",why);
        return;
    }
    out->state=KILN_MESH_TEXTURE_SHOWN;
    out->frame=p.frame;
    out->session=p.session;
    out->width=p.width;
    out->height=p.height;
    out->exposure=p.exposure;
    if ((out->has_camera=p.posed)) {
        std::memcpy(out->view,p.camera.view,sizeof out->view);
        std::memcpy(out->projection,p.camera.projection,sizeof out->projection);
    }
}
}
KilnResult KILN_CALL texture(KilnOwner owner, KilnHandle id, KilnHandle source, KilnRenderMeshTexture* out) {
    if (!owner || !id || !out || out->size<sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    *out={};
    out->size=sizeof *out;
    auto refuse=[&](KilnResult rc,const char* why) {
        std::snprintf(out->detail,sizeof out->detail,"%s",why);
        return rc;
    };
    const auto request=epoch.load();
    if (stopped || owner_gone(owner)) return refuse(KILN_ERR_REVOKED,"The owner has stopped.");
    try {
        std::shared_ptr<const uint64_t> scene;
        if (source) {
            if (failed || vkwork::gate.stopped()) return refuse(KILN_ERR_UNAVAILABLE,"The renderer stopped after a graphics failure.");
            uint32_t w{},h{};
            const char* why="";
            if (!rtex::texture_size(owner,source,&w,&h)) return refuse(KILN_ERR_NOT_FOUND,"This owner has no such texture.");
            // Every mesh showing this texture shares its published picture and pending copies.
            scene=scene_pictures::keep(owner,source,w,h,false,&why);
            if (!scene) return refuse(KILN_ERR_UNAVAILABLE,why);
            // The texture may have ended before its lease was registered. From here on drop() sees the lease.
            if (!rtex::texture_size(owner,source,&w,&h)) return refuse(KILN_ERR_NOT_FOUND,"The texture has ended.");
        }
        for (;;) {
            auto old=queue.find(owner,id);
            if (!old) return refuse(KILN_ERR_NOT_FOUND,"This owner has no such mesh.");
            if (stopped || owner_gone(owner) || request!=epoch) return refuse(KILN_ERR_REVOKED,"The world changed.");
            auto next=std::make_shared<Model>(*old->model);
            // The same texture again changes nothing, so its picture stays.
            if (!source || next->texture!=source || !next->scene) next->scene=scene;
            next->texture=source;
            if (!queue.submit(owner,next,old->priority,id,old->revision)) continue;
            describe(*next,out);
            return KILN_OK;
        }
    } catch (...) { return refuse(KILN_ERR_INTERNAL,"Could not allocate the mesh texture."); }
}
KilnResult KILN_CALL texture_read(KilnOwner owner, KilnHandle id, KilnRenderMeshTexture* out) {
    if (!owner || !id || !out || out->size<sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    if (stopped || owner_gone(owner)) return KILN_ERR_REVOKED;
    const auto d=queue.find(owner,id);
    if (!d) return KILN_ERR_NOT_FOUND;
    describe(*d->model,out);
    return KILN_OK;
}
KilnResult KILN_CALL read(KilnOwner owner, KilnHandle id, KilnRenderMeshState* out) {
    if (!id || !owner || (out && out->size < sizeof *out)) return KILN_ERR_INVALID_ARGUMENT;
    if (stopped || owner_gone(owner)) return KILN_ERR_REVOKED;
    try {
        if (!out) return queue.erase(owner,id) ? KILN_OK : KILN_ERR_NOT_FOUND;
        const auto d = queue.find(owner,id);
        if (!d) return KILN_ERR_NOT_FOUND;
        KilnRenderStages stage{};
        stage.size = sizeof stage;
        if (stages::read(g_owner,*d->model->watch,&stage) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        std::lock_guard lock(d->status);
        if (!d->live) return KILN_ERR_NOT_FOUND;
        *out = {};
        out->size = sizeof *out;
        out->generation = d->revision;
        out->requested = d->model->stage;
        out->priority = d->priority;
        out->depth = d->model->depth;
        out->motion_requested = d->model->motion;
        out->frame = d->frame;
        const auto mask=out->requested ? out->requested : stages::early;
        const bool missing = !(stage.supported & mask) || (stage.frame > d->frame && !(stage.available & mask));
        const char* why = failed ? "A graphics call failed. Restart the client." :
                          missing ? stage.detail : d->detail;
        if (!failed && !missing && d->effective) {
            out->effective = d->effective;
            out->effective_depth = d->depth;
            out->half_depth = d->half;
            out->motion = d->motion;
            if (!*why && stage.frame==d->frame && out->motion_requested && !out->motion)
                why=text(Reason::motion);
            if (!*why && stage.frame==d->frame && out->effective==KILN_RENDER_BEFORE_WATER &&
                out->effective_depth==KILN_MESH_DEPTH_WRITE && !out->half_depth) why=text(Reason::half);
        }
        out->drawn = out->effective != 0;
        std::snprintf(out->detail,sizeof out->detail,"%s",why);
        return KILN_OK;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
namespace {
struct Exposure {
    uint64_t frame{};
    uint32_t session{}, width{}, height{};
    Word state{}, graph{};
    float value{};
    float previous(const stages::Frame& f,const Target& t) const {
        return state==f.state && graph==f.graph && session==f.session && frame+1==f.number &&
               width==t.width && height==t.height ? value : 0;
    }
} exposure;
void missed(const Draw& d,Reason cause) {
    bool warn{};
    {
        std::lock_guard lock(d.status);
        const unsigned bit=1u<<unsigned(cause);
        warn=!(d.warned&bit);
        d.warned|=bit;
        if (!*d.detail) d.detail=text(cause);
    }
    if (warn) logf(KILN_LOG_WARN,"render: mesh %llu partial (%s)",
                   static_cast<unsigned long long>(d.id),text(cause));
}
Reason emit(Graphics& g,const Draw& d,const Program::Scene* scene) {
    std::span<const uint32_t> frag=kFragment;
    switch (g.target.pass) {
    case Pass::colour: break;
    case Pass::test: frag=kTestDepth; break;
    case Pass::write: frag=kWriteDepth; break;
    case Pass::motion: frag=kMotion; break;
    }
    auto record=[&](const Material* m) {
        Program p=m ? Program{m->code->vertex,m->code->fragment,m} : Program{kVertex,frag};
        p.scene=scene;
        return renderer.recorder.record(g,d,g.target,p);
    };
    const auto& slot=d.model->material;
    auto chosen=slot ? (slot->rejected ? slot->good.load() : slot->requested) : nullptr;
    // The size used travels beside a material's numbers, so a picture of the world always has a program that reads it.
    const bool colours=g.target.pass==Pass::colour || g.target.pass==Pass::test;
    const auto plain=scene && colours ? picture_material(g.target.pass==Pass::test) : nullptr;
    if (scene && colours && !chosen) chosen=plain;
    if (scene && colours && !chosen) return Reason::pipeline;
    auto rc=record(chosen.get());
    if (slot && chosen && !chosen->shared && !g.broken && d.live) {
        if (rc==Reason::ready && !slot->rejected) slot->good.store(chosen);
        if (rc==Reason::pipeline && chosen && !slot->rejected) {
            // Pipeline creation precedes declarations, pass begin, and command writes.
            // A refused candidate may fall back here without blending a second time.
            slot->rejected=true;
            auto previous=slot->good.load();
            if (previous && previous->code==chosen->code) { previous.reset(); slot->good.store(nullptr); }
            rc=record(previous ? previous.get() : scene ? plain.get() : nullptr);
        }
    }
    if (g.broken) stop_graph();
    return g.broken ? Reason::device : rc;
}
}
// Inside the game's own frame nothing may escape: no memory, or a fault (/EHa), ends the meshes and not the game.
void visit(const stages::Frame& f, const stages::Stage& s) try {
    if (stopped || failed || !f.number || f.kind!=stages::Kind::primary) return;
    std::shared_ptr<Links> links;
    { std::lock_guard lock(links_mu); links = current_links.lock(); }
    if (!links) return;
    Recording recording;
    if (!recording.entered) return;
    auto lease = vkwork::gate.enter();
    if (!lease) return;
    const work_time::Own time(work_time::Part::meshes);
    const bool aa=s.bit==KILN_RENDER_BEFORE_AA;
    const bool second=s.place==stages::Place::effects2;
    const bool late=s.bit==KILN_RENDER_AFTER_SCENE;
    bool needed=false, test=false;
    queue.each(f.number,[&](const Draw& d){
        const Model& m=*d.model;
        if (!(m.stage==s.bit || (!m.stage && !late) || (aa && m.stage!=KILN_RENDER_AFTER_SCENE) ||
              (second && m.depth==KILN_MESH_DEPTH_WRITE && m.stage==KILN_RENDER_BEFORE_WATER))) return;
        needed=true;
        test|=m.depth!=0;
    });
    if (!needed) return;
    Graphics base{fields};
    auto why=base.prepare(f,s) ? Reason::ready : Reason::target;
    if (why==Reason::ready) {
        renderer.recorder.collect(base,base.target,[](auto key,auto rev){ return queue.keep(key,rev); });
        if (!late) {
            why=has_early ? base.early(early,f,s,exposure.previous(f,base.target)) : Reason::depth;
            if (aa && why==Reason::ready)
                exposure={f.number,f.session,base.target.width,base.target.height,f.state,f.graph,base.target.exposure};
            if (test && why==Reason::ready && !base.select_depth(early,f.state)) base.target.depth={};
        }
    }
    const auto now=std::chrono::steady_clock::now().time_since_epoch();
    const auto ms=uint64_t(std::chrono::duration_cast<std::chrono::milliseconds>(now).count());
    queue.each(f.number,[&](const Draw& d) {
        if (stopped || failed || !d.live || owner_gone(d.owner)) return;
        auto& model=*d.model;
        const bool used=*model.consumed==f.number;
        const bool colour=!used && (model.stage==s.bit || (!model.stage && !late));
        bool half=false, motion=false;
        if (used) {
            std::lock_guard lock(d.status);
            if (d.frame!=f.number || !d.effective) return;
            half=second && !d.half && d.depth==KILN_MESH_DEPTH_WRITE;
            motion=aa && model.motion && !d.motion;
        }
        if (!colour && !half && !motion) return;
        auto skip=[&](Reason r){ if (colour) publish(d,f.number,r); else missed(d,r); };
        if (why!=Reason::ready) return skip(why);
        if (model.depth && !base.target.depth) return skip(Reason::depth);
        Graphics g=base;
        g.target.stage=s.bit;
        renderer.drain=links;
        uint64_t id{};
        // The newest finished picture of the world. Until there is one the model keeps its own.
        kpicture::Shown shown;
        Program::Scene part;
        const Program::Scene* scene{};
        if (model.scene && scene_pictures::sample(*model.scene,f.graph,f.number,&shown,nullptr)) {
            id=shown.color.id;
            // What was copied carries the exposure of its own frame. After the game's anti-aliasing it stays as it is.
            const float then=shown.picture.exposure;
            part={shown.picture.width,shown.picture.height,!late && then>0 ? g.target.exposure/then : 1.f};
            scene=&part;
        } else if (!native_images::graph_picture(d.owner,*model.picture,f.graph,f.number,id)) {
            if (colour) d.publish(f.number,0,"Waiting for the picture upload or free space in the game graph.");
            else missed(d,Reason::image);
            return;
        }
        if (!g.picture(id)) return skip(Reason::image);
        auto& history=*model.history;
        if (!colour) {
            // A later pass may contribute only to the exact view and depth we blended.
            const auto& p=history.current;
            if (p.frame!=f.number || p.selected!=g.target.depth || p.width!=g.target.width ||
                p.height!=g.target.height || p.graph!=f.graph || p.state!=f.state || p.session!=f.session ||
                std::memcmp(&p.camera,&g.target.camera,sizeof p.camera)) return missed(d,Reason::depth);
        }
        if (colour) {
            Graphics depth=g;
            const bool write=model.depth==KILN_MESH_DEPTH_WRITE;
            if (write && (!game::depthPassBegin::is_resolved() || !depth.depth_target(false,early,f.state)))
                return skip(Reason::depth);
            g.target.pass=model.depth ? Pass::test : Pass::colour;
            const auto rc=emit(g,d,scene);
            if (rc!=Reason::ready) return skip(rc);
            *model.consumed=f.number;
            history.previous=history.current;
            history.current={f.state,f.graph,f.number,ms,f.session,g.target.width,g.target.height,
                             g.target.camera,model.transform,g.target.exposure,g.target.depth};
            publish(d,f.number,Reason::ready,s.bit);
            if (model.material && model.material->rejected) missed(d,Reason::rejected);
            {
                std::lock_guard lock(d.status);
                d.depth=model.depth ? KILN_MESH_DEPTH_TEST : KILN_MESH_DEPTH_OFF;
                d.motion=d.half=false;
            }
            if (write) {
                auto result=emit(depth,d,scene);
                if (result!=Reason::ready) return missed(d,result);
                std::lock_guard lock(d.status);
                d.depth=KILN_MESH_DEPTH_WRITE;
                half=second;
            }
            motion=aa && model.motion;
        }
        if (half) {
            if (!f.water_returned || !g.depth_target(true,early,f.state)) return missed(d,Reason::half);
            const auto rc=emit(g,d,scene);
            if (rc!=Reason::ready) return missed(d,rc);
            std::lock_guard lock(d.status);
            d.half=true;
        }
        if (motion) {
            if (!history.current.follows(history.previous) || ms-history.previous.time>=200)
                return missed(d,Reason::history);
            if (!g.motion_target(early,Word(s.description))) return missed(d,Reason::motion);
            g.target.previous=history.previous.camera;
            g.target.before=history.previous.transform;
            const auto rc=emit(g,d,scene);
            if (rc!=Reason::ready) return missed(d,rc);
            std::lock_guard lock(d.status);
            d.motion=true;
        }
    });
    renderer.drain_if_done();
} catch (...) { stop_graph(); }
bool room_for_picture(uintptr_t graph, uintptr_t heap, uint64_t bytes) {
    // The mesh request already resolved these fields. A map or UI picture never needs them.
    if (!available || stopped || failed || vkwork::gate.stopped()) return false;
    Recording recording;
    if (!recording.entered ||
        !fields.upload.inspect(graph,heap,0,[](Word p,uint64_t* v){ return fetch(p,0,*v); }).room(bytes,1)) return false;
    // The very first upload can outlive the model without ever reaching a draw.
    // Keep graphClose installed until the pump commits or abandons that allocation.
    if (!renderer.drain) {
        std::lock_guard lock(links_mu);
        renderer.drain = current_links.lock();
    }
    return bool(renderer.drain);
}
void pictures_pumped(uintptr_t graph, uint64_t completed) {
    Recording recording;
    if (!recording.entered || stopped || failed || !renderer.drain) return;
    if (!renderer.recorder.pending()) return renderer.drain_if_done();
    auto lease = vkwork::gate.enter();
    Graphics g{fields};
    if (!lease || !g.device(graph)) return;
    g.target.completed = completed;
    renderer.recorder.collect(g,g.target,[](auto key,auto rev){ return queue.keep(key,rev); });
    renderer.drain_if_done();
    if (g.broken) stop_graph();
}
void retire(KilnOwner owner) {
    if (!owner) return;
    try { queue.erase(owner); }
    catch (...) { queue.each(1,[&](Draw const& d){ if (d.owner == owner) d.live = false; }); }
}
void invalidate(uint32_t) { ++epoch; queue.clear(); }
void shutdown() {
    stopped = true;
    invalidate(0);
    Recording recording;
    if (recording.entered) renderer.drain.reset();
}
} // namespace kui::mesh
