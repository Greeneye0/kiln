// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// kiln.ui.theme's one UI scale: the game's canvas, read after each game UI frame (game.cpp after_frame, the game's UI
// thread) from the UI system's fields menu_page.cpp and menu_footer.cpp read too (sigdb ui/sys.canvas_w, canvas_h,
// viewport, px_per_unit, frame_arg; docs/re/game-ui.md "Canvas"), published for any thread (ui_scale.h's rules).
#include <windows.h>

#include <atomic>
#include <cstring>

#include "seq_snap.h"
#include "theme.h"
#include "ui.h"
#include "ui_scale.h"

namespace kui {
namespace {

struct Offsets {
    int64_t frame_arg = 0, canvas_w = 0, canvas_h = 0, viewport = 0, ppu = 0;
};
Offsets O;
std::atomic<int> g_resolved{0};  // 0 not yet, 1 on, 2 off on this build

struct ScaleSnap {
    uiscale::Metrics metrics{};
    uint32_t have = 0;
    uint64_t read_ms = 0;
    uint64_t read_frame = 0;
};
static_assert(sizeof(ScaleSnap) == 48, "ScaleSnap stays tightly packed with zero padding bytes");  // kiln-game-value: not a game value: Kiln's private SeqSnap payload layout
SeqSnap<ScaleSnap> g_scale_snap;

bool read_metrics(uintptr_t sys, uiscale::Metrics* m) {
    __try {
        float vp[4] = {0, 0, 0, 0};
        std::memcpy(&m->canvas_w, reinterpret_cast<const void*>(sys + O.canvas_w), 4);
        std::memcpy(&m->canvas_h, reinterpret_cast<const void*>(sys + O.canvas_h), 4);
        std::memcpy(&m->ppu, reinterpret_cast<const void*>(sys + O.ppu), 4);
        std::memcpy(vp, reinterpret_cast<const void*>(sys + O.viewport), sizeof vp);
        m->vx = vp[0], m->vy = vp[1], m->vw = vp[2], m->vh = vp[3];
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

bool cst(const char* n, int64_t* out) { return g_api && g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }

bool resolve() {
    const int r = g_resolved.load(std::memory_order_acquire);
    if (r) return r == 1;
    const bool ok = cst("ui/sys.frame_arg", &O.frame_arg) && cst("ui/sys.canvas_w", &O.canvas_w) &&
                    cst("ui/sys.canvas_h", &O.canvas_h) && cst("ui/sys.viewport", &O.viewport) && cst("ui/sys.px_per_unit", &O.ppu);
    g_resolved.store(ok ? 1 : 2, std::memory_order_release);
    logf(ok ? KILN_LOG_INFO : KILN_LOG_WARN, ok ? "ui: the game's UI scale is read each UI frame (kiln.ui.theme)"
                                                : "ui: the game's UI canvas constants are missing on this build: Kiln's game-look UI "
                                                  "scales by the window (min(width / 1920, height / 1080))");
    return ok;
}

}  // namespace

void scale_after_frame(uintptr_t sys10, uint64_t frame) {
    if (!sys10 || !resolve()) return;
    const uintptr_t sys = sys10 - static_cast<uintptr_t>(O.frame_arg);
    uiscale::Metrics m;
    if (!read_metrics(sys, &m) || !uiscale::plausible(m)) return;
    ScaleSnap next{};
    next.metrics = m;
    next.read_ms = now_ms();
    next.read_frame = frame;
    next.have = 1;
    g_scale_snap.write(next);
}

KilnUiScale scale_now(float overlay_w, float overlay_h, float text_scale) {
    const ScaleSnap s = g_scale_snap.read();
    const uint64_t now = now_ms();
    return uiscale::compute(s.have != 0, s.metrics, now >= s.read_ms ? now - s.read_ms : 0, s.read_frame, overlay_w, overlay_h,
                            user_scale(), text_scale);
}

}  // namespace kui
