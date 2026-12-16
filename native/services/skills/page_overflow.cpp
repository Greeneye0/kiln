// SPDX-License-Identifier: MIT
// gate: binder localUi (the game's SKILLS page UI state block on the client: sidecar + proxy slots so the page renders,
// hovers, learns/unlearns, links, and respec-checks all nodes past the game's 256-node inline cap; kiln#274)
// gate: raw-function hooks eight internal SKILLS-page UI helpers and reads ui/UiApp + skills/TreePageHoverRadius
// (not public kiln.gate.functions; all addresses and layout constants are instruction-captured per build in
// sigdb/symbols/client.d/skills-page.json)
//
// kiln.skills page overflow (kiln#274), the game side: the eight page functions' hooks, game memory under SEH and the
// caps row. The logic, and what it does to the page, is page_overflow_logic.h (Pager).
#include "page_overflow.h"

#include <windows.h>

#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <new>

#include "kiln_hook.hpp"
#include "page_overflow_logic.h"
#include "services/kiln_caps.h"
#include "shadow.h"

namespace kiln::skills::page_overflow {
namespace {

constexpr const char* kFeature = "skills.page_overflow";

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
PageLayout g_layout;
uintptr_t g_ui_app = 0, g_hover_radius = 0;

kiln::RawHook g_hk_init;
kiln::RawHook g_hk_update;
kiln::RawHook g_hk_root_walk;
kiln::RawHook g_hk_can_unlearn;
kiln::RawHook g_hk_draw_nodes;
kiln::RawHook g_hk_draw_node;
kiln::RawHook g_hk_draw_link;
kiln::RawHook g_hk_best_node;

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }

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

void lower(uint32_t reason, const char* why) {
    const auto* caps =
        static_cast<const KilnCapsApi*>(g_api ? g_api->service(str(KILN_CAPS_SERVICE), KILN_CAPS_VERSION) : nullptr);
    if (caps && caps->report) caps->report(g_owner, str(kFeature), KILN_CAP_UNAVAILABLE, reason, str(why));
}

bool seh_copy(void* dst, const void* src, size_t n) {
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct GameMem final : Mem {
    bool read(void* dst, uintptr_t src, size_t n) override {
        return src && seh_copy(dst, reinterpret_cast<const void*>(src), n);
    }
    bool write(uintptr_t dst, const void* src, size_t n) override {
        return dst && seh_copy(reinterpret_cast<void*>(dst), src, n);
    }
};

// The originals behind the hooks, and the gamepad flag and hover radius as skills/TreePageDrawNodes reads them.
struct Originals final : GameOps {
    void init(uintptr_t state, uintptr_t records) override {
        g_hk_init.call<void>(reinterpret_cast<void*>(state), reinterpret_cast<void*>(records));
    }
    void update(uintptr_t state) override { g_hk_update.call<void>(reinterpret_cast<void*>(state)); }
    void root_walk(uintptr_t state, uintptr_t entry, uint32_t skip_id, uint16_t depth) override {
        g_hk_root_walk.call<void>(reinterpret_cast<void*>(state), reinterpret_cast<void*>(entry), skip_id, depth);
    }
    uint8_t can_unlearn(uintptr_t state, uintptr_t entry) override {
        return g_hk_can_unlearn.call<uint8_t>(reinterpret_cast<void*>(state), reinterpret_cast<void*>(entry));
    }
    void draw_nodes(uintptr_t state, void* hover_offset, uint8_t allow_hover) override {
        g_hk_draw_nodes.call<void>(reinterpret_cast<void*>(state), hover_offset, allow_hover);
    }
    void draw_node(uintptr_t state, uintptr_t entry, uint64_t index) override {
        g_hk_draw_node.call<void>(reinterpret_cast<void*>(state), reinterpret_cast<void*>(entry), index);
    }
    void draw_link(void* frame, uintptr_t state, const uint16_t* pair) override {
        g_hk_draw_link.call<void>(frame, reinterpret_cast<void*>(state), pair);
    }
    uintptr_t best_node(uintptr_t state) override {
        return reinterpret_cast<uintptr_t>(g_hk_best_node.call<void*>(reinterpret_cast<void*>(state)));
    }
    bool hover_input(bool* is_gamepad, float* radius) override {
        GameMem m;
        *is_gamepad = false;
        uintptr_t app = 0, input = 0;
        uint8_t flag = 0;
        if (!m.rd(g_ui_app, &app)) return false;
        if (app) {
            if (!m.rd(at(app, g_layout.app_input), &input)) return false;
            if (input) {
                if (!m.rd(at(input, g_layout.gamepad_flag), &flag)) return false;
                *is_gamepad = flag != 0;
            }
        }
        float r = 0.0f;
        if (!m.rd(g_hover_radius, &r) || !std::isfinite(r) || r <= 0.0f) return false;
        *radius = r;
        return true;
    }
};

GameMem g_mem;
Originals g_ops;
Pager* g_pager = nullptr;  // process lifetime, like the hooks that call it

void on_fault(const char* what) {
    char why[200];
    std::snprintf(why, sizeof why,
                  "the SKILLS page overflow faulted while %s: back to the game's 256-node page until the game restarts", what);
    logf(KILN_LOG_WARN, "skills: %s", why);
    lower(KILN_CAP_REASON_FAULTED, why);
}

// ---- hooks (the client UI thread) ----

void hk_init(void* state, void* records) {
    g_pager->on_init(reinterpret_cast<uintptr_t>(state), reinterpret_cast<uintptr_t>(records));
}
void hk_update(void* state) { g_pager->on_update(reinterpret_cast<uintptr_t>(state)); }
void hk_root_walk(void* state, void* entry, uint32_t skip_id, uint16_t depth) {
    g_pager->on_root_walk(reinterpret_cast<uintptr_t>(state), reinterpret_cast<uintptr_t>(entry), skip_id, depth);
}
uint8_t hk_can_unlearn(void* state, void* entry) {
    return g_pager->on_can_unlearn(reinterpret_cast<uintptr_t>(state), reinterpret_cast<uintptr_t>(entry));
}
void hk_draw_nodes(void* state, void* hover_offset, uint8_t allow_hover) {
    g_pager->on_draw_nodes(reinterpret_cast<uintptr_t>(state), hover_offset, allow_hover);
}
void hk_draw_node(void* state, void* entry, uint64_t index) {
    g_pager->on_draw_node(reinterpret_cast<uintptr_t>(state), reinterpret_cast<uintptr_t>(entry), index);
}
void hk_draw_link(void* frame, void* state, const uint16_t* pair) {
    g_pager->on_draw_link(frame, reinterpret_cast<uintptr_t>(state), pair);
}
void* hk_best_node(void* state) {
    return reinterpret_cast<void*>(g_pager->on_best_node(reinterpret_cast<uintptr_t>(state)));
}

void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_CLIENT || (ev->event != KILN_WORLD_STOPPING && ev->event != KILN_WORLD_STARTED))
        return;
    if (g_pager) g_pager->clear();
}

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(str(n), out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(str(n), out) == KILN_OK; }

struct Fn {
    uintptr_t init = 0, update = 0, root_walk = 0, can_unlearn = 0, draw_nodes = 0, draw_node = 0, draw_link = 0,
              best_node = 0;
};

const char* load_layout(PageLayout* L, Fn* fn) {
    struct Need {
        const char* name;
        int64_t* out;
    };
    const Need need[] = {
        {"skills/tree.state_size", &L->state_size},
        {"skills/page.entries", &L->entries},
        {"skills/page.entry_size", &L->entry_size},
        {"skills/page.node_count", &L->node_count},
        {"skills/page.node_cap", &L->node_cap},
        {"skills/page.roots", &L->roots},
        {"skills/page.root_count", &L->root_count},
        {"skills/page.root_cap", &L->root_cap},
        {"skills/page.links", &L->links},
        {"skills/page.link_count", &L->link_count},
        {"skills/page.link_cap", &L->link_cap},
        {"skills/page.visited", &L->visited},
        {"skills/page.visited_count", &L->visited_count},
        {"skills/page.ui_records", &L->ui_records},
        {"skills/page.canvas", &L->canvas},
        {"skills/page.canvas_zoom", &L->canvas_zoom},
        {"skills/page.canvas_centre", &L->canvas_centre},
        {"skills/page.canvas_size", &L->canvas_size},
        {"skills/page.min_dist", &L->min_dist},
        {"skills/page.nearest", &L->nearest},
        {"skills/page.hovered", &L->hovered},
        {"skills/page.active", &L->active},
        {"skills/page.selected", &L->selected},
        {"skills/page.none_index", &L->none_index},
        {"skills/page.entry_screen_pos", &L->entry_screen_pos},
        {"skills/page.entry_visible", &L->entry_visible},
        {"skills/page.entry_dist", &L->entry_dist},
        {"skills/page.entry_hovered", &L->entry_hovered},
        {"skills/page.entry_unlock_time", &L->entry_unlock_time},
        {"skills/page.entry_reachable", &L->entry_reachable},
        {"skills/page.entry_neighbor_count", &L->entry_neighbor_count},
        {"skills/page.entry_record", &L->entry_record},
        {"skills/page.neighbor_cap", &L->neighbor_cap},
        {"skills/page.map_bits", &L->map_bits},
        {"skills/page.map_cap", &L->map_cap},
        {"skills/page.map_values", &L->map_values},
        {"skills/page.links_ptr", &L->links_ptr},
        {"skills/page.links_count", &L->links_count},
        {"skills/page.link_from", &L->link_from},
        {"skills/page.link_to", &L->link_to},
        {"skills/page.link_stride", &L->link_stride},
        {"skills/page.rec_size", &L->rec_size},
        {"skills/page.rec_type", &L->rec_type},
        {"skills/page.rec_pos", &L->rec_pos},
        {"skills/page.rec_cost", &L->rec_cost},
        {"skills/page.rec_max_level", &L->rec_max_level},
        {"skills/page.rec_level", &L->rec_level},
        {"skills/page.rec_unlocked", &L->rec_unlocked},
        {"skills/page.app_input", &L->app_input},
        {"skills/page.gamepad_flag", &L->gamepad_flag},
    };
    for (const Need& n : need)
        if (!cst(n.name, n.out)) return "a constant of skills.page_overflow is missing";
    if (!L->ok()) return "the SKILLS page layout captures did not validate";
    if (!sym("ui/UiApp", &g_ui_app) || !sym("skills/TreePageHoverRadius", &g_hover_radius) ||
        !sym("skills/TreePageInit", &fn->init) || !sym("skills/TreePageUpdate", &fn->update) ||
        !sym("skills/TreePageRootWalk", &fn->root_walk) || !sym("skills/TreePageCanUnlearn", &fn->can_unlearn) ||
        !sym("skills/TreePageDrawNodes", &fn->draw_nodes) || !sym("skills/TreePageDrawNode", &fn->draw_node) ||
        !sym("skills/TreePageDrawLink", &fn->draw_link) || !sym("skills/TreePageBestNode", &fn->best_node))
        return "a symbol of skills.page_overflow is missing";
    return nullptr;
}

void revoke_all() {
    g_hk_best_node.revoke();
    g_hk_draw_link.revoke();
    g_hk_draw_node.revoke();
    g_hk_draw_nodes.revoke();
    g_hk_can_unlearn.revoke();
    g_hk_root_walk.revoke();
    g_hk_update.revoke();
    g_hk_init.revoke();
}

}  // namespace

void init(const KilnApi* api, KilnOwner owner) {
    g_api = api;
    g_owner = owner;
    if (!api || api->side() != KILN_SIDE_CLIENT) return;  // a dedicated server draws no SKILLS page
    if (!api->feature(str(kFeature))) return;
    if (!api->feature(str("qualified/skills.page_overflow"))) {
        const char* why = "skills.page_overflow is not qualified for this game build (its page layout was measured on others)";
        logf(KILN_LOG_INFO, "skills: the SKILLS page shows the game's 256 nodes at most: %s", why);
        lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }
    Fn fn;
    if (const char* why = load_layout(&g_layout, &fn)) {
        logf(KILN_LOG_WARN, "skills: the SKILLS page shows the game's 256 nodes at most: %s", why);
        lower(KILN_CAP_REASON_SYMBOL_MISSING, why);
        return;
    }
    g_pager = new (std::nothrow) Pager(g_mem, g_ops, g_layout, &on_fault,
                                       BridgePolicy{&shadow::shadow_to_native_blocked, &shadow::is_shadow});
    if (!g_pager) return lower(KILN_CAP_REASON_FAULTED, "out of memory");
    // every hook passes straight through until the Pager is enabled, so a partial install changes nothing
    const bool hooks_ok =
        g_hk_init.install(api, owner, fn.init, reinterpret_cast<void*>(&hk_init), "skills.page_overflow/Init") &&
        g_hk_update.install(api, owner, fn.update, reinterpret_cast<void*>(&hk_update), "skills.page_overflow/Update") &&
        g_hk_root_walk.install(api, owner, fn.root_walk, reinterpret_cast<void*>(&hk_root_walk),
                               "skills.page_overflow/RootWalk") &&
        g_hk_can_unlearn.install(api, owner, fn.can_unlearn, reinterpret_cast<void*>(&hk_can_unlearn),
                                 "skills.page_overflow/CanUnlearn") &&
        g_hk_draw_nodes.install(api, owner, fn.draw_nodes, reinterpret_cast<void*>(&hk_draw_nodes),
                                "skills.page_overflow/DrawNodes") &&
        g_hk_draw_node.install(api, owner, fn.draw_node, reinterpret_cast<void*>(&hk_draw_node),
                               "skills.page_overflow/DrawNode") &&
        g_hk_draw_link.install(api, owner, fn.draw_link, reinterpret_cast<void*>(&hk_draw_link),
                               "skills.page_overflow/DrawLink") &&
        g_hk_best_node.install(api, owner, fn.best_node, reinterpret_cast<void*>(&hk_best_node),
                               "skills.page_overflow/BestNode");
    if (!hooks_ok) {
        revoke_all();
        const char* why = "a hook of the SKILLS page did not install";
        logf(KILN_LOG_WARN, "skills: the SKILLS page shows the game's 256 nodes at most: %s", why);
        lower(KILN_CAP_REASON_FAULTED, why);
        return;
    }
    // Remain pass-through until ready() can guarantee cleanup across client world switches.
}

void ready() {
    // BestNode installs last. Only a complete hook set can reach the subscription.
    if (!g_hk_best_node || !g_pager || is_on() || g_pager->faulted()) return;
    KilnHandle h = 0;
    if (!g_api->subscribe_world || g_api->subscribe_world(g_owner, &on_world, nullptr, &h) != KILN_OK) {
        revoke_all();
        const char* why = "the SKILLS page could not subscribe to client world changes";
        logf(KILN_LOG_WARN, "skills: the SKILLS page shows the game's 256 nodes at most: %s", why);
        return lower(KILN_CAP_REASON_FAULTED, why);
    }
    g_pager->enable();
    logf(KILN_LOG_INFO, "skills: the SKILLS page shows every node of the tree, up to %u (skills.page_overflow)", kMaxPageNodes);
}

bool is_on() { return g_pager && g_pager->serving(); }

bool snapshot_nodes(uintptr_t tree, std::vector<KilnSkillsCanvasNode>* out, bool* pending) {
    *pending = false;
    return g_pager && g_pager->snapshot(tree, out, pending);
}

}  // namespace kiln::skills::page_overflow
