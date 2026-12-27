// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's skill-tree page as this client draws it: a copy of its view and a glide of it, the
// client-owned kind localUi's; DESIGN 8.1 G15)
// gate: raw-function reads non-function global data pointer ui/UiApp
// kiln.skills.canvas (since 0.2.0-dev.32.14): the game's own skill-tree page on the client. ABI:
// native/core/abi/services/kiln_skills_canvas.h; pure part: canvas_logic.h (host test tests/test_canvas.cpp); symbols:
// sigdb client.d/skills-canvas.json (tests/canvas_sigdb_test.py); guide: docs/kiln/services/skills.md ("The game's
// skill-tree page").
//
// Credit: GreeneyeDS' Find (find-enshrouded, src/skills.cpp, MIT) showed every piece used here: the page's draw function
// (every way to the skill tree ends in it), the UI system behind any widget node (found through a widget of an empty
// layer of one's own), the state store's walk, the two blocks and their fields, and the glide's writes. Kiln reads and
// writes them at the same point Find does: before the page draws, on the game's UI thread.
//
//   raw link on skills/TreePage   counts the page's draws; while a caller read in the last DEMAND_MS or a glide waits:
//                                 finds the UI system once (the probe), the tree block (kept while its record header
//                                 still says so) and its canvas block, applies a waiting glide, copies the view and the
//                                 nodes; then the page draws.
// A fault turns the feature off for the session (its row lowered with the reason); the game's page is never touched
// again then. Reads and writes go through SEH guards; the probe's game calls run under one. The store's walk is bounded
// (canvas_logic.h: mask, chain, entries; nothing allocated) and a walk past its bounds is a fault; a glide writes only
// into a canvas block this frame's walk found and the store lists; a canvas block of the measured hash listed only at
// another size than the measured one refuses the feature (review-gel-skilltree).
#include "../owner_retire.h"
#include "canvas.h"

#include <windows.h>

#include <atomic>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <vector>

#include "canvas_logic.h"
#include "game_functions/skills.g.h"
#include "game_functions/ui.g.h"
#include "look.h"
#include "page_overflow.h"
#include "services/kiln_caps.h"
#include "services/kiln_skills_canvas.h"

namespace kiln::skills::canvas {
namespace {

namespace gf = kiln::gate::functions;

constexpr const char* kFeature = "skills.canvas";

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
bool g_hooked = false;
std::atomic<bool> g_on{false}, g_fault{false};
std::atomic<uint64_t> g_read_ms{0}, g_draws{0}, g_copies{0};
std::atomic<uint32_t> g_glides_done{0}, g_glides_dropped{0};
Layout L;

// the frame context global data pointer (sigdb, per build)
uintptr_t g_ui_app = 0;
int64_t g_scope_node = -1, g_probe_order = -1;
// the probe layer's other arguments and the game's text view (pointer, byte length, hash), sigdb per build
int64_t g_probe_full = -1, g_probe_index = -1, g_probe_flags = -1, g_text_len = -1, g_text_hash = -1, g_text_size = -1;

// UI-thread state (the link only)
uintptr_t g_sys = 0, g_tree = 0;
uint64_t g_probe_ms = 0;  // the last probe (one every PROBE_EVERY_MS while none worked)
// kiln-game-value: not a game value: Kiln's own pause between failed probes, milliseconds
constexpr uint64_t kProbeEveryMs = 2000;

std::mutex g_mu;  // the copy, the glide and the detail
uint64_t g_world_generation = 0;
uint64_t g_draw_ms = 0;  // check the open page and queue its glide under the same lock as a world reset
bool g_expire_tree = false;
Copy g_copy;
bool g_have = false;
uint64_t g_copy_ms = 0;
struct Glide {
    bool waiting = false;
    KilnOwner owner = 0;
    float x = 0, y = 0;
    uint64_t asked_ms = 0;
} g_glide;
char g_detail[128] = "not resolved yet";
char g_skip[128] = "the page has not been drawn since the first read";

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
uint64_t now_ms() { return GetTickCount64(); }

void logf(int level, const char* fmt, ...) {
    if (!g_api) return;
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    int n = std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    if (n < 0) return;
    if (n > static_cast<int>(sizeof buf) - 1) n = sizeof buf - 1;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(n)});
}

void set_text(char* dst, size_t cap, const char* why) {
    std::lock_guard lock(g_mu);
    std::snprintf(dst, cap, "%s", why);
}

void lower(uint32_t reason, const char* why) {
    set_text(g_detail, sizeof g_detail, why);
    const auto* caps = static_cast<const KilnCapsApi*>(g_api ? g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && caps->report) caps->report(g_owner, str(kFeature), KILN_CAP_UNAVAILABLE, reason, str(why));
}

void drop_glide_locked(const char* why);

// Off for the session (the hook passes straight through from now on); a waiting glide is dropped.
void turn_off(uint32_t reason, const char* why) {
    if (g_fault.exchange(true)) return;
    logf(KILN_LOG_WARN, "skills: %s", why);
    lower(reason, why);
    std::lock_guard lock(g_mu);
    drop_glide_locked(nullptr);
}

void fault(const char* what) {
    char why[128];
    std::snprintf(why, sizeof why, "the skill-tree page faulted while %s: off until the game restarts", what);
    turn_off(KILN_CAP_REASON_FAULTED, why);
}

// The canvas block's size is Find's (a fixed sigdb value, not captured from the code): a store that lists the canvas's
// hash only at another size is another layout on this build, so the feature refuses instead of missing every frame.
void refuse_canvas_size(uint32_t size) {
    char why[128];
    std::snprintf(why, sizeof why, "the skill-tree page's view block is %u bytes on this game build, not the %lld measured: off",
                  size, static_cast<long long>(L.canvas_size));
    turn_off(KILN_CAP_REASON_SYMBOL_MISSING, why);
}

// ---- guarded memory (no C++ objects with destructors inside __try) ----
bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct GameMem final : Mem {
    bool read(void* dst, uintptr_t src, size_t n) override { return src && seh_copy(dst, reinterpret_cast<const void*>(src), n); }
    bool write(uintptr_t dst, const void* src, size_t n) override { return dst && seh_copy(reinterpret_cast<void*>(dst), src, n); }
};

// The game's text view as the probe's layer and widget take their name: the UTF-8 pointer at +0, the byte length and
// the hash where sigdb says (skills/probe.text_*; Find's is 24 bytes). Kiln's buffer is larger than the view.
// kiln-game-value: not a game value: Kiln's buffer size, checked against skills/probe.text_size at load
constexpr size_t kTextBytes = 64;
struct GameText {
    alignas(8) uint8_t bytes[kTextBytes];
};
void make_text(const char* s, GameText* t) {
    std::memset(t->bytes, 0, sizeof t->bytes);
    const uint64_t len = std::strlen(s);
    // kiln-game-value: not a game value: the hash of Kiln's own probe name (FNV-1a 64 as Find's MakeText; the name is
    // Kiln's widget's, no game data is looked up by it)
    uint64_t hash = 14695981039346656037ull;
    for (uint64_t i = 0; i < len; ++i) hash = (hash ^ static_cast<uint8_t>(s[i])) * 1099511628211ull;
    std::memcpy(t->bytes, &s, sizeof s);
    std::memcpy(t->bytes + g_text_len, &len, sizeof len);
    std::memcpy(t->bytes + g_text_hash, &hash, sizeof hash);
}

// The probe (Find's): an empty layer of Kiln's own with one named widget; the widget's node knows the UI system. The
// buffers are Kiln's, larger than the game fills (Find's are 0x400 and 0x80 bytes).
// kiln-game-value: not a game value: Kiln's buffer sizes, larger than what the game writes into them
constexpr size_t kLayerBytes = 4096, kScopeBytes = 512;
bool probe_calls(void* layer, void* scope, const GameText* name, uint32_t order, uintptr_t* node) {
    // Find's layer arguments (sigdb: a full-screen layer, no parent index, no flags)
    if (!gf::skills::uiLayerBegin::call(g_owner, layer, const_cast<GameText*>(name), static_cast<uint8_t>(g_probe_full),
                                        order, static_cast<int32_t>(static_cast<uint32_t>(g_probe_index)),
                                        static_cast<uint32_t>(g_probe_flags))
             .ok())
        return false;
    if (!gf::ui::uiScopeOpen::call(g_owner, scope, const_cast<GameText*>(name)).ok()) return false;
    if (!seh_copy(node, static_cast<uint8_t*>(scope) + g_scope_node, sizeof *node)) return false;
    if (!gf::ui::frameEnd::call(g_owner, scope).ok()) return false;
    if (!gf::skills::uiLayerEnd::call(g_owner, layer).ok()) return false;
    return true;
}

uintptr_t probe_system(GameMem& m) {
    alignas(16) static uint8_t layer[kLayerBytes];
    alignas(16) static uint8_t scope[kScopeBytes];
    std::memset(layer, 0, sizeof layer);
    std::memset(scope, 0, sizeof scope);
    static GameText name;
    static bool named = false;
    if (!named) {
        make_text("kilnSkillCanvasProbe", &name);
        named = true;
    }
    uintptr_t node = 0, sys = 0;
    if (!probe_calls(layer, scope, &name, static_cast<uint32_t>(g_probe_order), &node)) {
        fault("the UI probe ran");
        return 0;
    }
    if (!node || !m.rd(at(node, L.node_system), &sys) || !looks_like_system(m, sys, L)) {
        logf(KILN_LOG_INFO, "skills: the skill-tree page's UI state store was not found by the probe (node %p)",
             reinterpret_cast<void*>(node));
        return 0;
    }
    logf(KILN_LOG_INFO, "skills: the skill-tree page's UI state store is found");
    return sys;
}

// The UI clock's now (ns) through the frame context UiApp holds while the game's UI frame runs; false: none.
bool ui_now(GameMem& m, uint64_t* out) {
    uintptr_t ctx = 0, clock = 0;
    return m.rd(g_ui_app, &ctx) && ctx && m.rd(at(ctx, L.app_time), &clock) && clock && m.rd(at(clock, L.time_now), out);
}

void drop_glide_locked(const char* why) {
    if (!g_glide.waiting) return;
    g_glide.waiting = false;
    g_glides_dropped.fetch_add(1);
    if (why) logf(KILN_LOG_INFO, "skills: a glide of the skill-tree view was dropped: %s", why);
}

// One read of the page (UI thread, before the page draws).
void work(bool glide, uint64_t generation) {
    GameMem m;
    const uint64_t now = now_ms();
    if (!g_sys || !looks_like_system(m, g_sys, L)) {
        g_sys = 0;
        g_tree = 0;
        if (g_probe_ms && now - g_probe_ms < kProbeEveryMs) return;
        g_probe_ms = now;
        if (!(g_sys = probe_system(m))) return set_text(g_skip, sizeof g_skip, "the UI state store was not found yet");
    }
    // The kept tree while it still says so (Find's); a walk when it does not, when its canvas is gone (a tree kept from
    // another world has none: Find's TreeWithCanvas), and always for a glide, which writes only into this frame's blocks.
    uintptr_t canvas = 0;
    bool fresh = false;
    if (!glide && g_tree && still_block(m, g_tree, L.tree_hash, L.tree_size, L)) canvas = canvas_of(m, g_tree, L);
    if (!canvas) {
        bool walk_fault = false;
        const PageBlocks b = page_blocks(m, g_sys, L, &walk_fault);
        if (walk_fault) return fault("the UI state store was walked");
        if (b.canvas_other_size) return refuse_canvas_size(b.canvas_other_size);
        g_tree = b.tree;
        fresh = true;
        canvas = g_tree ? canvas_of(m, g_tree, L) : 0;
    }
    if (!g_tree || !canvas) return set_text(g_skip, sizeof g_skip, "the page's state blocks were not found this frame");
    if (glide) {
        // the write goes only into a canvas block the store lists now (not freed memory that still looks like one);
        // one that is not listed waits for the next draw (and is dropped after the glide's wait)
        bool walk_fault = false;
        const bool live = listed(m, g_sys, canvas, L.canvas_hash, L.canvas_size, L, &walk_fault);
        if (walk_fault) return fault("the UI state store was walked");
        bool glide_fault = false;
        {
            std::lock_guard lock(g_mu);
            if (generation != g_world_generation) return;
            uint64_t ns = 0;
            if (!g_glide.waiting || !live) {
                // cancelled meanwhile, or not this frame
            } else if (!ui_now(m, &ns)) {
                drop_glide_locked("the UI clock could not be read");
            } else if (!write_glide(m, canvas, g_glide.x, g_glide.y, ns, L)) {
                g_glide.waiting = false;
                g_glides_dropped.fetch_add(1);
                glide_fault = true;
            } else {
                g_glide.waiting = false;
                g_glides_done.fetch_add(1);
            }
        }
        if (glide_fault) return fault("the glide was written");
    }
    Copy c;
    const char* why = nullptr;
    bool read_fault = false;
    bool pending = false;
    const bool expanded = page_overflow::snapshot_nodes(g_tree, &c.nodes, &pending);
    if (pending) return set_text(g_skip, sizeof g_skip, "waiting for the skill tree to refresh");
    if (!read_page(m, g_tree, canvas, L, &c, &why, &read_fault, expanded)) {
        // a failed read of this frame's blocks is a fault; of a kept tree (freed memory that still looked like one), it
        // only sends the next draw to the store again
        if (read_fault && fresh) return fault("the page was copied");
        if (read_fault) g_tree = 0;
        return set_text(g_skip, sizeof g_skip, why ? why : "no copy");
    }
    std::lock_guard lock(g_mu);
    if (generation != g_world_generation) return;
    g_copy = std::move(c);
    g_have = true;
    g_copy_ms = now;
    g_copies.fetch_add(1);
    g_skip[0] = 0;
}

void on_page_before(gf::skills::treePage::BeforeEvent&) {
    g_draws.fetch_add(1, std::memory_order_relaxed);
    const uint64_t now = now_ms();
    if (g_on.load(std::memory_order_relaxed) && !g_fault.load(std::memory_order_relaxed)) {
        bool waiting;
        uint64_t generation;
        {
            std::lock_guard lock(g_mu);
            generation = g_world_generation;
            g_draw_ms = now;
            if (g_expire_tree) {
                g_tree = 0;  // only the UI thread touches the kept block
                g_expire_tree = false;
            }
            if (g_glide.waiting && glide_expired(g_glide.asked_ms, now)) drop_glide_locked("the page was not drawn in time");
            waiting = g_glide.waiting;
        }
        if (waiting || demanded(g_read_ms.load(std::memory_order_relaxed), now)) work(waiting, generation);
    }
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_CLIENT || (ev->event != KILN_WORLD_STOPPING && ev->event != KILN_WORLD_STARTED)) return;
    std::lock_guard lock(g_mu);
    ++g_world_generation;
    g_expire_tree = true;
    g_draw_ms = 0;
    g_copy = Copy{};  // another session's page must not show
    g_have = false;
    drop_glide_locked("the client world changed");
}

bool open_now_locked() {
    return g_draw_ms && now_ms() - g_draw_ms <= KILN_SKILLS_CANVAS_OPEN_MS;
}

KilnResult gate() {
    if (!g_api || g_api->side() != KILN_SIDE_CLIENT || !g_on.load() || g_fault.load()) return KILN_ERR_UNAVAILABLE;
    g_read_ms.store(now_ms(), std::memory_order_relaxed);
    return KILN_OK;
}

KilnResult KILN_CALL t_state(KilnSkillsCanvasState* out) {
    if (!out || out->size != sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::memset(out, 0, sizeof *out);
    out->size = sizeof *out;
    const KilnResult g = gate();
    std::lock_guard lock(g_mu);
    out->on = g_on.load() && !g_fault.load();
    out->reading = out->on && g == KILN_OK;
    out->open = out->on && open_now_locked();
    out->draws = g_draws.load();
    out->copies = g_copies.load();
    // a glide the page did not draw in time is dropped here too (the page may never draw again)
    if (g_glide.waiting && glide_expired(g_glide.asked_ms, now_ms())) drop_glide_locked("the page was not drawn in time");
    out->glides_done = g_glides_done.load();
    out->glides_dropped = g_glides_dropped.load();
    out->glide_waiting = g_glide.waiting;
    std::snprintf(out->detail, sizeof out->detail, "%s", !out->on ? g_detail : g_have ? "" : g_skip);
    if (g != KILN_OK) return g;
    if (!out->on) return KILN_ERR_UNAVAILABLE;
    if (!g_have) return KILN_ERR_NOT_FOUND;
    const KilnSkillsCanvasState& v = g_copy.view;
    out->zoom = v.zoom;
    out->centre_x = v.centre_x, out->centre_y = v.centre_y;
    out->scaled_x = v.scaled_x, out->scaled_y = v.scaled_y;
    out->pivot_x = v.pivot_x, out->pivot_y = v.pivot_y;
    out->middle_x = v.middle_x, out->middle_y = v.middle_y;
    out->view_x = v.view_x, out->view_y = v.view_y;
    out->view_w = v.view_w, out->view_h = v.view_h;
    out->nodes = static_cast<uint32_t>(g_copy.nodes.size());
    out->age_ms = static_cast<int64_t>(now_ms() - g_copy_ms);
    return KILN_OK;
}

KilnResult KILN_CALL t_nodes(KilnSkillsCanvasNode* out, uint32_t capacity, uint32_t* out_count) {
    if (!out_count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *out_count = 0;
    if (KilnResult g = gate(); g != KILN_OK) return g;
    std::lock_guard lock(g_mu);
    const size_t n = g_copy.nodes.size();
    *out_count = static_cast<uint32_t>(n);
    const size_t k = n < capacity ? n : capacity;
    if (k) std::memcpy(out, g_copy.nodes.data(), k * sizeof *out);
    return n > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

KilnResult KILN_CALL t_glide(KilnOwner owner, float x, float y) {
    if (!std::isfinite(x) || !std::isfinite(y)) return KILN_ERR_INVALID_ARGUMENT;
    if (KilnResult g = gate(); g != KILN_OK) return g;
    std::lock_guard lock(g_mu);
    if (g_fault.load() || !g_on.load()) return KILN_ERR_UNAVAILABLE;
    if (kiln::retire::gone(owner)) return KILN_ERR_REVOKED;
    if (!open_now_locked()) return KILN_ERR_NOT_FOUND;
    if (g_glide.waiting) g_glides_dropped.fetch_add(1);  // replaced by the newer one
    g_glide = Glide{true, owner, x, y, now_ms()};
    return KILN_OK;
}

KilnResult KILN_CALL t_cancel(KilnOwner owner) {
    std::lock_guard lock(g_mu);
    if (g_glide.waiting && g_glide.owner == owner) drop_glide_locked(nullptr);
    return KILN_OK;
}

// v2 (kiln#283): the page's spec labels (look.cpp)
KilnResult KILN_CALL t_labels(KilnSkillsCanvasLabel* out, uint32_t capacity, uint32_t* out_count) {
    if (!out_count || (capacity && !out)) return KILN_ERR_INVALID_ARGUMENT;
    *out_count = 0;
    std::vector<KilnSkillsCanvasLabel> all;
    if (const KilnResult r = look::labels(&all); r != KILN_OK) return r;
    *out_count = static_cast<uint32_t>(all.size());
    const size_t k = all.size() < capacity ? all.size() : capacity;
    if (k) std::memcpy(out, all.data(), k * sizeof *out);
    return all.size() > capacity ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}

const KilnSkillsCanvasApi kTable = {{sizeof(KilnSkillsCanvasApi), KILN_SKILLS_CANVAS_VERSION}, &t_state, &t_nodes, &t_glide, &t_cancel,
                                    &t_labels};

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(str(n), out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(str(n), out) == KILN_OK; }

// The layout from sigdb; nullptr when it checks out, else why not.
const char* load_layout() {
    struct Need {
        const char* name;
        int64_t* out;
    };
    int64_t th_lo = 0, th_hi = 0, ch_lo = 0, ch_hi = 0;
    const Need need[] = {{"skills/canvas.node_system", &L.node_system}, {"skills/canvas.store_buckets", &L.buckets},
                         {"skills/canvas.store_mask", &L.mask},           {"skills/canvas.entry_hash", &L.entry_hash},
                         {"skills/canvas.entry_next", &L.entry_next},     {"skills/canvas.entry_record", &L.entry_record},
                         {"skills/canvas.record_hash", &L.record_hash},   {"skills/canvas.record_size", &L.record_size},
                         {"skills/canvas.record_data", &L.record_data},   {"skills/tree.hash_lo", &th_lo},
                         {"skills/tree.hash_hi", &th_hi},                 {"skills/tree.state_size", &L.tree_size},
                         {"skills/canvas.hash_lo", &ch_lo},               {"skills/canvas.hash_hi", &ch_hi},
                         {"skills/canvas.state_size", &L.canvas_size},    {"skills/tree.canvas", &L.tree_canvas},
                         {"skills/tree.entries", &L.tree_entries},        {"skills/tree.entry_size", &L.tree_entry_size},
                         {"skills/tree.count", &L.tree_count},            {"skills/tree.entry_node", &L.entry_node},
                         {"skills/node.id", &L.node_id},                  {"skills/node.type", &L.node_type},
                         {"skills/node.position", &L.node_pos},           {"skills/canvas.glide_start", &L.glide_start},
                         {"skills/canvas.zoom", &L.zoom},                 {"skills/canvas.widget", &L.widget},
                         {"skills/canvas.centre", &L.centre},             {"skills/canvas.target", &L.target},
                         {"skills/canvas.pivot", &L.pivot},               {"skills/canvas.from", &L.from},
                         {"skills/canvas.view_size", &L.view_size},       {"skills/canvas.middle", &L.middle},
                         {"skills/canvas.scaled", &L.scaled},             {"ui/node.rect", &L.node_rect},
                         {"skills/canvas.app_time", &L.app_time},         {"skills/canvas.time_now", &L.time_now},
                         {"ui/scope.node", &g_scope_node},                {"skills/canvas.probe_order", &g_probe_order},
                         {"skills/probe.layer_full", &g_probe_full},      {"skills/probe.layer_index", &g_probe_index},
                         {"skills/probe.layer_flags", &g_probe_flags},    {"skills/probe.text_len", &g_text_len},
                         {"skills/probe.text_hash", &g_text_hash},        {"skills/probe.text_size", &g_text_size}};
    for (const Need& n : need)
        if (!cst(n.name, n.out)) return "a constant of skills.canvas is missing";
    // the two hashes: their halves as the code's mov rdx, imm64 has them (d32 captures, sign-extended)
    L.tree_hash = (static_cast<uint64_t>(static_cast<uint32_t>(th_hi)) << 32) | static_cast<uint32_t>(th_lo);
    L.canvas_hash = (static_cast<uint64_t>(static_cast<uint32_t>(ch_hi)) << 32) | static_cast<uint32_t>(ch_lo);
    if (!L.ok() || g_scope_node < 0 || g_scope_node + 8 > static_cast<int64_t>(kScopeBytes) || g_probe_order < 0 || g_probe_order > 255)
        return "the page's layout does not check out";
    if (g_probe_full < 0 || g_probe_full > 255 || g_probe_index < 0 || g_probe_index > 0xffffffffll || g_probe_flags < 0 ||
        g_probe_flags > 0xffffffffll || g_text_size < 16 || g_text_size > static_cast<int64_t>(kTextBytes) || g_text_len < 8 ||
        g_text_len + 8 > g_text_size || g_text_hash < 8 || g_text_hash + 8 > g_text_size || g_text_len == g_text_hash)
        return "the probe's arguments do not check out";
    if (!gf::skills::treePage::is_resolved() || !gf::skills::uiLayerBegin::is_resolved() ||
        !gf::skills::uiLayerEnd::is_resolved() || !gf::ui::uiScopeOpen::is_resolved() ||
        !gf::ui::frameEnd::is_resolved() || !sym("ui/UiApp", &g_ui_app))
        return "a symbol of skills.canvas is missing";
    return nullptr;
}

}  // namespace

void retire(KilnOwner owner) { t_cancel(owner); }

KilnResult init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (api->side() != KILN_SIDE_CLIENT) {
        set_text(g_detail, sizeof g_detail, "a dedicated server draws no skill-tree page");
    } else if (!api->feature(str(kFeature))) {
        set_text(g_detail, sizeof g_detail, "skills.canvas did not resolve on this game build");
    } else if (!api->feature(str("qualified/skills.canvas"))) {
        const char* why = "skills.canvas is not qualified for this game build (its offsets were measured on others)";
        logf(KILN_LOG_INFO, "skills: the skill-tree page is off: %s", why);
        lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
    } else if (const char* why = load_layout()) {
        logf(KILN_LOG_WARN, "skills: the skill-tree page is off: %s", why);
        lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
    } else if (auto sub = gf::skills::treePage::before(owner, &on_page_before, 0, 0, "skills.canvas/TreePage"); !sub.ok()) {
        const char* why = "the skill-tree page's hook did not install (refused)";
        logf(KILN_LOG_WARN, "skills: %s", why);
        lower(KILN_CAP_REASON_FAULTED, why);
    } else {
        (void)sub.detach();
        g_hooked = true;  // ready() enables reads and glides after it has the client world subscription
    }
    return api->register_service(owner, str(KILN_SKILLS_CANVAS_SERVICE), &kTable);
}

void warn_if_overfull(uint32_t nodes, uint32_t roots) {
    // kiln#274: a server only notes what clients without skills.page_overflow miss; past what any page holds it warns
    const bool server = g_api && g_api->side() == KILN_SIDE_SERVER;
    const auto reach = server ? PageReach::Server : page_overflow::is_on() ? PageReach::Expanded : PageReach::Game;
    if (const auto note = page_warning(L, nodes, reach); !note.empty())
        logf(server && nodes <= KILN_SKILLS_CANVAS_MAX_NODES ? KILN_LOG_INFO : KILN_LOG_WARN, "skills: %s", note.c_str());
    // kiln#355: past the page's 32 roots (mods' Root nodes): the game's page keeps 32 and draws the rest; only its respec check misses them
    if (const auto note = page_root_note(roots, reach); !note.empty())
        logf(server ? KILN_LOG_INFO : KILN_LOG_WARN, "skills: %s", note.c_str());
}

void ready() {
    if (!g_hooked || g_on.load() || g_fault.load()) return;
    KilnHandle h = 0;
    if (!g_api->subscribe_world || g_api->subscribe_world(g_owner, &on_world, nullptr, &h) != KILN_OK)
        return turn_off(KILN_CAP_REASON_FAULTED, "the skill-tree canvas could not subscribe to client world changes");
    set_text(g_detail, sizeof g_detail, "");
    g_on = true;
    logf(KILN_LOG_INFO, "skills: the game's skill-tree page is read while a mod asks, and its view glides on request (skills.canvas)");
}

}  // namespace kiln::skills::canvas
