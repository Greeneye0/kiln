// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.render v7's world faces (0.2.0-dev.32.16): the depth tap. The game's scene depth, read where its upscaler pass
// reads it (sigdb feature ui.world_faces.depth, client.d/world-faces.json; docs/kiln/render.md "World faces").
//
// PassRecord(pass context, upscaler state, inputs) records the game's upscaler pass (FSR 3, DLSS/DLAA or the game's third
// kind; state byte 0: no upscaler pass). Kiln's link runs the game's pass first, then:
//  - declares the depth texture (the inputs' handle) with the use the FSR 3 branch gives its inputs (DeclareUse with the
//    captured kind and use: SHADER_READ_ONLY_OPTIMAL, proven for the depth by the upscaler swap's spike B0), so the
//    game's own barrier tracker knows the state and the game's next use declares its own;
//  - flushes the pending barriers (FlushBarriers, the DLSS branch's mask) and writes a 32-byte command of Kiln's, type
//    0xF1 (above the game's last type and apart from the upscaler swap's 0xF0), into the pass context's writer the way the
//    DLSS branch writes its command (a new chunk from the game's CmdChunkAlloc when the current one is full).
// Kiln's CmdExecute link takes that command when the game's executor reaches it (the same thread, the frame's command
// buffer, after the flushed barriers) and records the copy of the depth into Kiln's image (faces.cpp copy_depth); every
// other command goes on to the game. Nothing here writes game memory but the command chunk the game's own writer owns.
//
// The links are installed on demand: the first batch whose depth mode wants depth (faces.cpp calls want()) or the first
// world capture (render_texture.cpp); nothing is hooked for a player whose mods never ask. Each read of game memory and
// each game call is guarded: a fault stops the tap for the session (the row says why) and the faces draw as their depth
// mode says without depth.
//
// World captures (kiln.render render textures, KILN_RENDER_CAPTURE_WORLD, 0.2.0-dev.33.x; sigdb feature
// render.capture_world, client.d/scene-capture.json): the same pass and the same command also carry the upscaler's colour
// input (the inputs' handle at upscale/client.in.color), the picture of the world before the game draws its HUD. The link
// declares it as it declares the depth (the FSR 3 branch declares both with the same kind and use: scripts of the dev.33
// scene study) and the executor link has render_texture.cpp copy it into a Kiln image (record_world). The tap writes a
// command only while a batch wants depth or a world capture is due.
#include <windows.h>

#include <atomic>
#include <cstdio>
#include <cstring>
#include <mutex>

#include "cmd_window.h"
#include "faces.h"
#include "game_functions/render.g.h"
#include "render_texture_core.h"
#include "render_texture_vk.h"
#include "frame_stages.h"
#include "photo_draw.h"
#include "ui.h"
#include "vk_work_gate.h"

namespace {

using kfaces::TapLayout;

TapLayout L;
struct FacesDepthSubs {
    kiln::gate::functions::Subscription record;
    kiln::gate::functions::Subscription exec;
};
FacesDepthSubs& depth_subs() {
    static auto* s = new FacesDepthSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* depth_gf_api(const KilnApi* api) noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (api && api->size >= offsetof(KilnApi, service) + sizeof(api->service) && api->service) {
        return kiln::gate::functions::bind_from(api);
    }
    return nullptr;
}

std::mutex g_mu;  // g_state, g_skip, the install
kfaces::DepthState g_state;
char g_skip[128] = "no frame has asked for the depth yet";
std::atomic<bool> g_on{false};         // the links are in and the tap runs
std::atomic<bool> g_installed{false};  // want() finished setting depth_subs()
std::atomic<bool> g_tried{false};      // want() tried to install once
std::atomic<bool> g_wanted{false};     // a drawable batch wants depth now (faces.cpp): without one the links pass through
std::atomic<bool> g_surfaces{false};  // scene surfaces (scene_surface.cpp) test against the depth now
std::atomic<bool> g_depth_ok{false};  // the depth part may run (ui.world_faces.depth, its layout)
std::atomic<bool> g_world_ok{false};  // the colour part may run (render.capture_world, its layout)
bool g_world_feature = false;         // render.capture_world resolved (g_mu)
std::atomic<uint32_t> g_seq{0};
// CmdExecute's gate (cmd_window.h): PassRecord moves its clock, tap() marks it before writing a command, and the
// executor's link reads a command's type only while a depth command marked in the last CmdWindow::kWindow recorded
// passes may be waiting. Nothing counts it down or resets it (a world stop, a failed write, a device going), so a
// command in flight always finds it open, and the link is dropped only once the window has closed.
kui::CmdWindow g_window;
// depth_subs().exec: want() sets it; PassRecord's link subscribes it again and drops it when idle (ensure_exec,
// drop_idle_exec). The link is one Subscription, so it is never changed from two threads at once.
std::mutex g_exec_mu;
std::atomic<bool> g_exec_live{false};  // depth_subs().exec is in (set under g_exec_mu; a hint for the idle check)

// The frames recorded, for the executor (a small ring keyed by the command's slot; g_rec_mu: the executor may run on
// another thread than the pass's recording).
struct Recorded {
    uint32_t seq = 0;
    VkImageView view = VK_NULL_HANDLE;  // the depth's (null: no depth this frame)
    kfaces::DepthFrame frame;
    kui::rtex::WorldSource color;       // the colour's (view null: no world capture this frame)
};
constexpr uint32_t kRecords = 8;
Recorded g_rec[kRecords];
std::mutex g_rec_mu;

void skip(const char* why) {
    std::lock_guard lk(g_mu);
    kfaces::copy_text(g_skip, sizeof g_skip, why);
}
void stop(const char* why) {
    g_on.store(false);
    bool world_feature;
    {
        std::lock_guard lk(g_mu);
        g_state.faulted = true;
        kfaces::copy_text(g_state.why, sizeof g_state.why, why);
        kfaces::copy_text(g_skip, sizeof g_skip, why);
        world_feature = g_world_feature;
    }
    kui::logf(KILN_LOG_ERROR, "render: world faces: %s: the scene depth and world captures are off for this session", why);
    kui::faces::depth_changed();
    if (g_world_ok.load()) kui::rtex::world_source(world_feature, false, why);
}

// ---- guarded game memory reads (no C++ objects in these frames: SEH); game calls go through kiln.gate.functions ----
bool copy_guarded(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool write_chunk_head(void* ctx, uint8_t** out_writer, uint8_t** out_chunk, uint8_t** out_wp, uint8_t** out_end) {
    __try {
        uint8_t* writer = *reinterpret_cast<uint8_t**>(static_cast<uint8_t*>(ctx) + L.writer);
        uint8_t* chunk = *reinterpret_cast<uint8_t**>(writer + L.chunk);
        *out_writer = writer;
        *out_chunk = chunk;
        *out_wp = *reinterpret_cast<uint8_t**>(chunk + L.chunk_write);
        *out_end = *reinterpret_cast<uint8_t**>(chunk + L.chunk_end);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool read_writer_alloc(uint8_t* writer, void** out_alloc) {
    __try {
        *out_alloc = *reinterpret_cast<void**>(writer);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool link_fresh_chunk(uint8_t* writer, uint8_t* old_chunk, uint8_t* fresh, uint8_t** out_wp, uint8_t** out_end) {
    __try {
        *reinterpret_cast<uint8_t**>(old_chunk) = fresh;
        *reinterpret_cast<uint8_t**>(writer + L.chunk) = fresh;
        *out_wp = *reinterpret_cast<uint8_t**>(fresh + L.chunk_write);
        *out_end = *reinterpret_cast<uint8_t**>(fresh + L.chunk_end);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
bool commit_chunk_cmd(uint8_t* chunk, uint8_t* wp, const uint8_t* cmd) {
    __try {
        std::memcpy(wp, cmd, kfaces::kTapBytes);
        *reinterpret_cast<uint8_t**>(chunk + L.chunk_write) = wp + kfaces::kTapBytes;
        ++*reinterpret_cast<uint64_t*>(chunk + L.chunk_count);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
// The command into the pass context's writer: its current chunk (the chunk's next pointer at +0 and the writer's
// allocator at +0 as the DLSS branch's code has them: pinned by sigdb's pattern upscale/client.DlssChunkAdvance).
bool write_guarded(void* ctx, const uint8_t* cmd) {
    uint8_t *writer = nullptr, *chunk = nullptr, *wp = nullptr, *end = nullptr;
    if (!write_chunk_head(ctx, &writer, &chunk, &wp, &end)) return false;
    if (!kfaces::tap_room(reinterpret_cast<uintptr_t>(wp), reinterpret_cast<uintptr_t>(end))) {
        void* allocator = nullptr;
        if (!read_writer_alloc(writer, &allocator)) return false;
        const auto alloc_res = kiln::gate::functions::render::cmdChunkAlloc::call(kui::g_owner, allocator);
        uint8_t* fresh = alloc_res.ok() ? static_cast<uint8_t*>(alloc_res.value) : nullptr;
        if (!fresh) return false;
        if (!link_fresh_chunk(writer, chunk, fresh, &wp, &end)) return false;
        chunk = fresh;
        if (!kfaces::tap_room(reinterpret_cast<uintptr_t>(wp), reinterpret_cast<uintptr_t>(end))) return false;
    }
    return commit_chunk_cmd(chunk, wp, cmd);
}

// A texture of this frame's inputs by its handle: its view, size and format. False: it did not resolve or read.
bool read_texture(const uint8_t (&handle)[16], uint64_t* view, uint32_t* w, uint32_t* h, uint8_t* format) {
    const auto resolved = kiln::gate::functions::render::resolveHandle::call(kui::g_owner, handle);
    const uint8_t* tex = resolved.ok() ? static_cast<const uint8_t*>(resolved.value) : nullptr;
    return tex && copy_guarded(view, tex + L.tex_view, sizeof *view) && copy_guarded(w, tex + L.tex_width, sizeof *w) &&
           copy_guarded(h, tex + L.tex_height, sizeof *h) && copy_guarded(format, tex + L.tex_format, sizeof *format) && *view;
}

// The colour texture of this frame's inputs (world captures): its view, the render size and its size and format. False:
// no world picture this frame, `why` says so.
bool read_color(const uint8_t* inputs, uint8_t (&handle)[16], kui::rtex::WorldSource* src, const char** why) {
    std::memcpy(handle, inputs + L.in_color, sizeof handle);
    uint32_t render[2] = {};
    std::memcpy(render, inputs + L.in_render, sizeof render);
    uint64_t v = 0;
    uint32_t w = 0, h = 0;
    uint8_t format = 0;
    if (!read_texture(handle, &v, &w, &h, &format)) return *why = "the upscaler's colour input could not be read", false;
    if (!krtex::world_source_format(format))
        return *why = "the upscaler's colour input is in a format the copy does not read", false;
    if (!render[0] || !render[1] || render[0] > w || render[1] > h)
        return *why = "the upscaler's render size does not fit its colour input", false;
    *src = kui::rtex::WorldSource{reinterpret_cast<VkImageView>(v), render[0], render[1], w, h, format};
    return true;
}

// The depth texture of this frame's inputs: its view, sizes, planes and sub-pixel render jitter. False: skipped, `why` says so.
bool read_frame(const uint8_t* inputs, uint8_t (&handle)[16], VkImageView* view, kfaces::DepthFrame* df, const char** why) {
    std::memcpy(handle, inputs + L.in_depth, sizeof handle);
    uint32_t render[2] = {};
    float plane_a = 0, plane_b = 0;
    std::memcpy(render, inputs + L.in_render, sizeof render);
    std::memcpy(&plane_a, inputs + L.in_near, sizeof plane_a);
    std::memcpy(&plane_b, inputs + L.in_far, sizeof plane_b);
    // The client writes an optional pair. Only tag 1 denotes a value. A missing pair may contain stale floats.
    // The tag itself is not pinned by DlssFlushCall, so ignore an unfamiliar tag or an overlapping layout.
    constexpr int64_t end = kfaces::kInJitterBytes;
    float jx = 0, jy = 0;
    if (L.in_depth >= end && L.in_render >= end && L.in_near >= end && L.in_far >= end &&
        (L.in_color < 0 || L.in_color >= end) && inputs[end - 1] == 1) {
        std::memcpy(&jx, inputs, sizeof jx);
        std::memcpy(&jy, inputs + sizeof jx, sizeof jy);
    }
    uint64_t v = 0;
    uint32_t w = 0, h = 0;
    uint8_t format = 0;
    if (!read_texture(handle, &v, &w, &h, &format)) return *why = "the depth texture could not be read", false;
    if (!kfaces::depth_frame(render[0], render[1], plane_a, plane_b, w, h, format, df, jx, jy))
        return *why = "this frame's depth is not one Kiln reads (its format, size or planes)", false;
    *view = reinterpret_cast<VkImageView>(v);
    return true;
}

KilnResult ensure_exec();

// `depth`: a batch or a scene surface wants the depth; `world`: a world capture is due.
void tap(void* ctx, const uint8_t* state, const uint8_t* in, bool depth, bool world) {
    auto* f = kui::stages::current;
    const uint64_t id = f ? f->photo : 0;
    auto* visit = id ? kui::photo::visiting : nullptr;
    if (world && f && f->kind == kui::stages::Kind::photo) {
        const auto& pass = kui::stages::photo_pass;
        world = id && pass.frame == f && pass.scope == ctx && pass.state == state && pass.input == in &&
                (visit ? &visit->frame == f && visit->inside && visit->projected && !visit->failed :
                         kui::rtex::photo_pass(id, f->session, f->number, f->area_ready));
        if (!world && !depth) return;
    }
    uint8_t mode = 0;
    if (!copy_guarded(&mode, state, 1)) return stop("the upscaler state could not be read");
    if (!kfaces::upscaler_on(mode)) {
        if (world) kui::rtex::world_no_source("the game's anti-aliasing does not upscale (no upscaler pass)", id);
        return skip("the game's anti-aliasing does not upscale (turn on DLSS, FSR or another upscaler): no scene depth");
    }
    uint8_t inputs[kfaces::kInMax] = {};
    if (!copy_guarded(inputs, in, kfaces::inputs_read(L))) return skip("the upscaler inputs could not be read");
    Recorded rec;
    uint8_t depth_handle[16], color_handle[16];
    const char* why = "";
    if (depth && !read_frame(inputs, depth_handle, &rec.view, &rec.frame, &why)) {
        skip(why);
        depth = false;
    }
    if (world && !read_color(inputs, color_handle, &rec.color, &why)) {
        kui::rtex::world_no_source(why, id);
        world = false;
    }
    if (world && id) {
        rec.color.photo = id;
        rec.color.frame = f->number;
        if (visit) {
            const auto& colour = kui::stages::photo_pass.colour;
            static_assert(sizeof colour == sizeof color_handle);
            if (std::memcmp(&colour, color_handle, sizeof colour) != 0) visit->failed = true;
            if (visit->failed || !kui::rtex::camera_source(*visit, rec.color)) {
                world = false;
                rec.color = {};
            }
        }
    }
    if (!depth && !world) return;
    // each with the kind and use the FSR 3 branch declares it with; KILN_ERR_REVOKED: kiln.ui is going (its owner
    // retired, its links not yet removed): no command, and no fault
    struct Declare {
        const uint8_t* handle;
        int64_t kind, use;
    };
    const Declare declares[] = {{depth ? depth_handle : nullptr, L.input_kind, L.input_use},
                                {world ? color_handle : nullptr, L.color_kind, L.color_use}};
    for (const Declare& d : declares) {
        if (!d.handle) continue;
        const uint64_t use = static_cast<uint64_t>(d.use);
        const auto declared =
            kiln::gate::functions::render::passDeclareUse::call(kui::g_owner, ctx, d.handle, static_cast<uint8_t>(d.kind), &use);
        if (declared.status == KILN_ERR_REVOKED) return;
        if (!declared.ok()) return stop("a fault in the game's DeclareUse");
    }
    const auto flushed = kiln::gate::functions::render::passFlushBarriers::call(kui::g_owner, ctx, L.flush_mask);
    if (flushed.status == KILN_ERR_REVOKED) return;
    if (!flushed.ok()) return stop("a fault in the game's FlushBarriers");
    const uint32_t seq = g_seq.fetch_add(1) + 1;
    const uint32_t slot = seq % kRecords;
    rec.seq = seq;
    {
        std::lock_guard lk(g_rec_mu);
        g_rec[slot] = rec;
    }
    uint8_t cmd[kfaces::kTapBytes];
    kfaces::make_tap(L, seq, slot, cmd);
    // The window first, then the executor's link, both before the write. An idle drop (drop_idle_exec, under
    // g_exec_mu) on another thread either sees this mark and keeps the link, or ran before ensure_exec below, which then
    // subscribes again.
    g_window.emitting();
    switch (ensure_exec()) {
    case KILN_OK:
        break;
    case KILN_ERR_REVOKED:
        return;  // as above: kiln.ui is going
    default:
        return stop("re-subscribing upscale/client.CmdExecute failed");
    }
    if (!write_guarded(ctx, cmd)) return stop("Kiln's command could not be written into the game's command chunk");
    if (depth) skip("");
}

void on_exec_before(kiln::gate::functions::render::cmdExecute::BeforeEvent& ev);

// The executor's link, subscribed again when it was dropped. KILN_OK: it is in.
KilnResult ensure_exec() {
    std::lock_guard lk(g_exec_mu);
    if (depth_subs().exec.ok()) return KILN_OK;
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = depth_gf_api(kui::g_api);
    auto exec_sub = gf::render::cmdExecute::before<&on_exec_before>(
        gf_api, kui::g_owner, /*priority=*/0, /*flags=*/0, "kiln.render/world faces (CmdExecute)");
    if (!exec_sub) return exec_sub.status() != KILN_OK ? exec_sub.status() : KILN_ERR_INTERNAL;
    depth_subs().exec = std::move(exec_sub);
    g_exec_live.store(true, std::memory_order_release);
    return KILN_OK;
}

// No batch wants depth and the last command's window has closed: CmdExecute goes back to the game alone.
void drop_idle_exec() {
    std::lock_guard lk(g_exec_mu);
    if (g_window.open()) return;  // a command was marked since the caller looked
    depth_subs().exec.reset();
    g_exec_live.store(false, std::memory_order_release);
}

void on_record_after(const kiln::gate::functions::render::passRecord::AfterEvent& ev) {
    if (!g_installed.load(std::memory_order_acquire)) return;
    g_window.recorded();
    // only while a batch that draws wants depth: once the last one goes, the game's pass is left as it is (no declare,
    // flush, command or copy) and CmdExecute is unsubscribed once the last command's window has closed.
    const bool depth = g_depth_ok.load(std::memory_order_relaxed) &&
                       (g_wanted.load(std::memory_order_acquire) || g_surfaces.load(std::memory_order_acquire));
    const bool world = g_world_ok.load(std::memory_order_relaxed) && kui::rtex::world_wanted();
    if (g_on.load(std::memory_order_acquire) && (depth || world) && !kui::vkwork::gate.stopped()) {
        tap(ev.ctx, static_cast<const uint8_t*>(ev.state), static_cast<const uint8_t*>(ev.input), depth, world);
    } else if (g_exec_live.load(std::memory_order_acquire) && !g_window.open()) {
        drop_idle_exec();
    }
}

// Kiln's copy into the game's command buffer under a fault guard (the image view came from the game's memory): -1 a
// fault, 0 nothing recorded, 1 recorded. No C++ object in this frame (SEH); /EHa unwinds copy_depth's lock.
int record_copy_guarded(VkCommandBuffer cb, VkImageView view, const kfaces::DepthFrame* frame, uint32_t seq) {
    __try {
        return kui::faces::copy_depth(cb, view, *frame, seq) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
// The world captures due now, copied from the colour (render_texture.cpp record_world) the same way: -1 a fault, else
// the number recorded.
int record_world_guarded(VkCommandBuffer cb, const kui::rtex::WorldSource* src) {
    __try {
        return static_cast<int>(kui::rtex::record_world(cb, *src));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

void on_exec_before(kiln::gate::functions::render::cmdExecute::BeforeEvent& ev) {
    if (!g_window.open()) return;  // no depth command can be waiting: skip the type read
    const auto* cmd = static_cast<const uint8_t*>(ev.cmd);
    uint8_t c[kfaces::kTapBytes];
    kfaces::Tap t;
    if (cmd && copy_guarded(c, cmd, L.type_at + 1) && c[L.type_at] == kfaces::kTapType && copy_guarded(c, cmd, sizeof c) &&
        kfaces::read_tap(L, c, &t)) {
        Recorded r;
        {
            std::lock_guard lk(g_rec_mu);
            r = g_rec[t.slot % kRecords];
        }
        const bool run = g_on.load(std::memory_order_relaxed) && !kui::vkwork::gate.stopped() && r.seq == t.seq;
        if (run && r.view) {
            const int rc = record_copy_guarded(static_cast<VkCommandBuffer>(ev.cmdBuf), r.view, &r.frame, t.seq);
            if (rc < 0) stop("a fault while recording Kiln's depth copy in the game's command buffer");
            else if (!rc) skip("the depth copy was not recorded (no overlay device yet, or an image)");
        }
        if (run && r.color.view && g_on.load(std::memory_order_relaxed) &&
            record_world_guarded(static_cast<VkCommandBuffer>(ev.cmdBuf), &r.color) < 0)
            stop("a fault while recording Kiln's world copy in the game's command buffer");
        ev.cancel();  // Kiln's: never the game's
    }
}

bool cst(const char* n, int64_t* out) { return kui::g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return kui::g_api->feature(KilnStr{n, std::strlen(n)}); }

}  // namespace

namespace kui::faces_depth {

void start(const KilnApi* api, KilnOwner) {
    if (!api || !api->constant || !api->feature) return;
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = depth_gf_api(api);
    int64_t lo = 0, hi = 0;
    // the tap's common part: the pass, the executor, the game's calls and every offset but the colour's
    const bool base = gf::render::passRecord::is_resolved(gf_api) &&
                    gf::render::cmdExecute::is_resolved(gf_api) && gf::render::passDeclareUse::is_resolved(gf_api) &&
                    gf::render::passFlushBarriers::is_resolved(gf_api) && gf::render::cmdChunkAlloc::is_resolved(gf_api) &&
                    gf::render::resolveHandle::is_resolved(gf_api) && cst("upscale/client.in.depth", &L.in_depth) &&
                    cst("upscale/client.in.render", &L.in_render) && cst("upscale/client.in.near", &L.in_near) &&
                    cst("upscale/client.in.far", &L.in_far) && cst("upscale/client.fsr.input_kind", &L.input_kind) &&
                    cst("upscale/client.fsr.input_use", &L.input_use) && cst("upscale/client.flush.mask_lo", &lo) &&
                    cst("upscale/client.flush.mask_hi", &hi) && cst("upscale/client.chunk.write", &L.chunk_write) &&
                    cst("upscale/client.chunk.end", &L.chunk_end) && cst("upscale/client.chunk.count", &L.chunk_count) &&
                    cst("upscale/client.cmd.type_at", &L.type_at) && cst("upscale/client.cmd.last", &L.cmd_last) &&
                    cst("upscale/client.ctx.writer", &L.writer) && cst("upscale/client.writer.chunk", &L.chunk) &&
                    cst("upscale/client.tex.view", &L.tex_view) && cst("upscale/client.tex.width", &L.tex_width) &&
                    cst("upscale/client.tex.height", &L.tex_height) && cst("upscale/client.tex.format", &L.tex_format);
    L.flush_mask = (static_cast<uint64_t>(hi) << 32) | static_cast<uint32_t>(lo);
    const bool depth_feature = base && feat("ui.world_faces.depth");
    // render.capture_world requires ui.world_faces.depth in sigdb (the tap's other names are that feature's)
    const bool world_feature = depth_feature && feat("render.capture_world") && cst("upscale/client.in.color", &L.in_color) &&
                               cst("upscale/client.fsr.color_kind", &L.color_kind) && cst("upscale/client.fsr.color_use", &L.color_use);
    char world_why[160] = "";
    bool world = false;
    {
        std::lock_guard lk(g_mu);
        g_state.feature = depth_feature;
        g_world_feature = world_feature;
        const bool layout = base && kfaces::tap_layout_ok(L, g_state.why);
        if (base && !layout) {
            g_state.layout_ok = false;
            logf(KILN_LOG_WARN, "render: world faces: the depth tap's layout check failed (%s): faces draw without the scene depth and world captures are off", g_state.why);
            kfaces::copy_text(world_why, sizeof world_why, g_state.why);
        }
        g_depth_ok.store(depth_feature && layout);
        world = world_feature && layout && kfaces::world_layout_ok(L, world_why);
        if (world_feature && layout && !world)
            logf(KILN_LOG_WARN, "render: world captures: the colour input's layout check failed (%s): world captures are off", world_why);
        g_world_ok.store(world);
    }
    kui::rtex::world_source(world_feature, world, world_why);
}

void want() {
    if (!g_depth_ok.load() && !g_world_ok.load()) return;  // nothing to install for (checked before the one try)
    if (g_tried.exchange(true)) return;
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = depth_gf_api(g_api);
    // the executor first (it must know Kiln's command before one is written), the record side last
    auto exec_sub = gf::render::cmdExecute::before<&on_exec_before>(
        gf_api, g_owner, /*priority=*/0, /*flags=*/0, "kiln.render/world faces (CmdExecute)");
    if (!exec_sub) {
        std::lock_guard lk(g_mu);
        g_state.hook_failed = true;
        std::snprintf(g_state.why, sizeof g_state.why, "hooking upscale/client.CmdExecute failed (%d)",
                      static_cast<int>(exec_sub.status()));
    } else {
        {
            std::lock_guard el(g_exec_mu);
            depth_subs().exec = std::move(exec_sub);
            g_exec_live.store(true, std::memory_order_release);
        }
        auto record_sub = gf::render::passRecord::after<&on_record_after>(
            gf_api, g_owner, /*priority=*/0, /*flags=*/0, "kiln.render/world faces (PassRecord)");
        if (!record_sub) {
            {
                std::lock_guard el(g_exec_mu);
                depth_subs().exec.reset();
                g_exec_live.store(false, std::memory_order_release);
            }
            std::lock_guard lk(g_mu);
            g_state.hook_failed = true;
            std::snprintf(g_state.why, sizeof g_state.why, "hooking upscale/client.PassRecord failed (%d)",
                          static_cast<int>(record_sub.status()));
        } else {
            depth_subs().record = std::move(record_sub);
            g_on.store(true, std::memory_order_release);
            g_installed.store(true, std::memory_order_release);
            logf(KILN_LOG_INFO, "render: world faces: the scene depth tap is in (links on the game's upscaler pass and command executor)");
        }
    }
    bool failed;
    char why[160];
    {
        std::lock_guard lk(g_mu);
        failed = g_state.hook_failed;
        kfaces::copy_text(why, sizeof why, g_state.why);
        if (failed) logf(KILN_LOG_ERROR, "render: world faces: %s: faces draw without the scene depth; world captures are off", g_state.why);
    }
    kui::faces::depth_changed();
    if (failed && g_world_ok.load()) {
        bool world_feature;
        {
            std::lock_guard lk(g_mu);
            world_feature = g_world_feature;
        }
        kui::rtex::world_source(world_feature, false, why);
    }
}

void wanted(bool on) { g_wanted.store(on, std::memory_order_release); }
void surfaces_wanted(bool on) { g_surfaces.store(on, std::memory_order_release); }

kfaces::DepthState state() {
    std::lock_guard lk(g_mu);
    return g_state;
}

void last_skip(char (&out)[128]) {
    std::lock_guard lk(g_mu);
    kfaces::copy_text(out, sizeof out, g_skip);
}

}  // namespace kui::faces_depth
