// SPDX-License-Identifier: MIT
// gate: binder localRender (demand-scoped game graph observer, immutable models)
#include "mesh_draw.h"
#include "mesh_device.h"
#include "native_images.h"
#include "render_texture_core.h"
#include "shaders/mesh_spv.h"

namespace kui::mesh {
namespace {
namespace gf = kiln::gate::functions;
struct Links {
    KilnHandle watch{};
    gf::Subscription closing;
    ~Links() { if (watch) stages::read(g_owner,watch,nullptr); }
};
struct Picture {
    KilnOwner owner{};
    KilnHandle pool{};
    std::shared_ptr<Links> links;
    ~Picture() { if (pool) native_images::picture_release(owner,pool); }
};
Fields fields;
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
    if (!fresh->closing || stages::watch(g_owner,KILN_RENDER_AFTER_SCENE,&fresh->watch) != KILN_OK) return {};
    std::lock_guard lock(links_mu);
    if (auto p = current_links.lock()) return p;
    current_links = fresh;
    return fresh;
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
void publish(const Draw& d, uint64_t frame, Reason why) {
    const auto detail = text(why);
    if (d.publish(frame,why == Reason::ready ? KILN_RENDER_AFTER_SCENE : 0,detail,
                  why == Reason::ready ? 0 : 1u << unsigned(why)))
        logf(KILN_LOG_WARN,"render: mesh %llu skipped (%s)",static_cast<unsigned long long>(d.id),detail);
}
} // namespace

KilnResult KILN_CALL submit(KilnOwner owner, KilnHandle id, const KilnRenderMesh* d, KilnHandle* out) {
    if (!out) return KILN_ERR_INVALID_ARGUMENT;
    *out = 0;
    if (!owner || !d || d->size < sizeof *d || !d->vertices || !d->indices || !d->vertex_count ||
        !d->index_count || d->index_count % 3 || d->stage != KILN_RENDER_AFTER_SCENE) return KILN_ERR_INVALID_ARGUMENT;
    if (stopped || owner_gone(owner)) return KILN_ERR_REVOKED;
    if (id && !queue.find(owner,id)) return KILN_ERR_NOT_FOUND;
    const auto request = epoch.load();
    try {
        std::call_once(check,[]{ available = fields.resolve(); });
        if (!available || failed) return KILN_ERR_UNAVAILABLE;
        auto model = std::make_shared<Model>();
        std::memcpy(model->transform.v,d->transform,sizeof d->transform);
        model->vertices.reserve(d->vertex_count);
        for (uint32_t i = 0; i < d->vertex_count; ++i) {
            const auto& v = d->vertices[i];
            model->vertices.push_back({{v.position[0],v.position[1],v.position[2],1},{v.uv[0],v.uv[1]},
                                      {v.tint[0],v.tint[1],v.tint[2],v.tint[3]}});
        }
        model->indices.assign(d->indices,d->indices+d->index_count);
        if (!model->valid()) return KILN_ERR_INVALID_ARGUMENT;
        const auto rc = make_picture(owner,*d,*model);
        if (rc != KILN_OK) return rc;
        if (stopped || request != epoch || owner_gone(owner)) return KILN_ERR_REVOKED;
        const auto handle = queue.submit(owner,model,d->priority,id);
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
KilnResult KILN_CALL read(KilnOwner owner, KilnHandle id, KilnRenderMeshState* out) {
    if (!id || !owner || (out && out->size < sizeof *out)) return KILN_ERR_INVALID_ARGUMENT;
    if (stopped || owner_gone(owner)) return KILN_ERR_REVOKED;
    try {
        if (!out) return queue.erase(owner,id) ? KILN_OK : KILN_ERR_NOT_FOUND;
        const auto d = queue.find(owner,id);
        if (!d) return KILN_ERR_NOT_FOUND;
        std::shared_ptr<Links> links;
        { std::lock_guard lock(links_mu); links = current_links.lock(); }
        KilnRenderStages stage{};
        stage.size = sizeof stage;
        if (!links || stages::read(g_owner,links->watch,&stage) != KILN_OK) return KILN_ERR_UNAVAILABLE;
        std::lock_guard lock(d->status);
        if (!d->live) return KILN_ERR_NOT_FOUND;
        *out = {};
        out->size = sizeof *out;
        out->generation = d->revision;
        out->requested = KILN_RENDER_AFTER_SCENE;
        out->frame = d->frame;
        const bool missing = !(stage.supported & out->requested) ||
                             (stage.frame > d->frame && !(stage.available & out->requested));
        const char* why = failed ? "A graphics call failed. Restart the client." :
                          missing ? stage.detail : d->detail;
        if (!failed && !missing) out->effective = d->effective;
        out->drawn = out->effective != 0;
        std::snprintf(out->detail,sizeof out->detail,"%s",why);
        return KILN_OK;
    } catch (...) { return KILN_ERR_INTERNAL; }
}
void visit(const stages::Frame& f, const stages::Stage& s) {
    if (s.bit != KILN_RENDER_AFTER_SCENE || stopped || failed) return;
    std::shared_ptr<Links> links;
    { std::lock_guard lock(links_mu); links = current_links.lock(); }
    if (!links) return;
    Recording recording;
    if (!recording.entered) return;
    auto lease = vkwork::gate.enter();
    if (!lease) return;
    Graphics g{fields};
    if (!g.prepare(f,s)) {
        queue.each(f.number,[&](const Draw& d){ publish(d,f.number,Reason::target); });
        return;
    }
    renderer.recorder.collect(g,g.target,[](auto key,auto rev){ return queue.keep(key,rev); });
    queue.each(f.number,[&](const Draw& d) {
        if (g.broken || stopped || failed || !d.live || owner_gone(d.owner)) return;
        {
            std::lock_guard lock(d.status);
            if (d.frame == f.number && d.effective) return;
        }
        renderer.drain = links;
        uint64_t id{};
        if (!native_images::graph_picture(d.owner,*d.model->picture,f.graph,f.number,id)) {
            d.publish(f.number,0,"Waiting for the picture upload or free space in the game graph.");
            return;
        }
        if (!g.picture(id)) return publish(d,f.number,Reason::image);
        const auto result = renderer.recorder.record(g,d,g.target,{kVertex,kFragment});
        publish(d,f.number,g.broken ? Reason::device : result);
    });
    if (g.broken) stop_graph();
    renderer.drain_if_done();
}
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
