// SPDX-License-Identifier: MIT
// gate: binder localMarkers (the client world's markers and the game's map kiln.markers reads on this client: here one
// marker's picture, size, colour and opacity in the draw's own item, for one draw; nothing the game keeps)
// One marker's look at the game's map icon draw (marker_looks.h). The hook is a before and an after on
// markers.mapIconDraw, outside the one that sizes the player's own pins (pin_size.cpp): the two never meet on one marker.
#include "marker_looks.h"

#include <cmath>
#include <cstring>

#include "game_functions/markers.g.h"
#include "game_functions/ui.g.h"

#include "glue.h"

namespace kmk {

// ---- the table ------------------------------------------------------------------------------------------------------------

void DrawLooks::clear() {
    data_ = bytes_ = 0;
    n_ = 0;
    slots_.clear();
    looks_.clear();
}

void DrawLooks::publish(const uint8_t* data, uint32_t entry_size, const std::vector<const MarkerLook*>& slots,
                        const std::vector<uint32_t>& types, PictureOf picture, void* user) {
    clear();
    if (!data || !entry_size || slots.size() > 0xfffe) return;
    for (size_t i = 0; i < slots.size(); ++i) {
        const MarkerLook* m = slots[i];
        if (!m || !(m->look & kDrawLooks)) continue;
        DrawLook d;
        if (const MarkerRule* p = m->picture) {
            const bool given = (p->look & KILN_MARKER_LOOK_IMAGE) != 0;
            if (given) d.image = p->image;
            const uint32_t type = (p->look & KILN_MARKER_LOOK_ICON) ? p->icon : i < types.size() ? types[i] : 0;
            if (given || (picture && picture(type, &d.image, user))) d.what |= DrawLook::Picture;
        }
        if (const MarkerRule* c = m->color) {
            const uint32_t v = c->rgba;
            d.dot = 0xff000000u | (v >> 8 & 0xffu) << 16 | (v >> 16 & 0xffu) << 8 | v >> 24;
            d.what |= DrawLook::Color;
        }
        if ((m->look & KILN_MARKER_LOOK_FADE) && m->opacity < 1) d.opacity = m->opacity, d.what |= DrawLook::Fade;
        if ((m->look & KILN_MARKER_LOOK_SIZE) && m->scale != 1) d.scale = m->scale, d.what |= DrawLook::Size;
        if (!d.what) continue;
        if (slots_.empty()) slots_.assign(slots.size(), 0);
        looks_.push_back(d);
        slots_[i] = static_cast<uint16_t>(looks_.size());
    }
    if (looks_.empty()) return;
    n_ = looks_.size();
    data_ = reinterpret_cast<uintptr_t>(data);
    entry_size_ = entry_size;
    bytes_ = static_cast<uintptr_t>(slots_.size()) * entry_size;
}

// The client step publishes to its own draw thread. Another caller cannot read a vector being rebuilt.
static thread_local DrawLooks* t_looks = nullptr;
DrawLooks& draw_looks() {
    if (!t_looks) t_looks = new DrawLooks;
    return *t_looks;
}

// ---- one draw ---------------------------------------------------------------------------------------------------------------

bool draw_look_begin(const DrawLookLayout& l, const DrawLook& look, uint8_t* item, DrawLookFrame* f) {
    f->item = nullptr;
    f->what = 0;
    f->faded = nullptr;
    if (!item) return false;
    if (look.what & DrawLook::Picture) {
        std::memcpy(f->image.data(), item + l.item_icon, 16);
        std::memcpy(item + l.item_icon, look.image.data(), 16);
        f->what |= DrawLook::Picture;
    }
    if (look.what & DrawLook::Size) {
        std::memcpy(&f->size, item + l.item_size, 4);
        const float now = f->size * look.scale;
        if (std::isfinite(now) && now > 0) {
            std::memcpy(item + l.item_size, &now, 4);
            f->what |= DrawLook::Size;
        }
    }
    if (look.what & DrawLook::Color) {
        std::memcpy(&f->record, item + l.item_record, 8);
        if (f->record && l.type_size <= f->copy.size()) {
            // a copy of the type's record that is drawn as a coloured pin: the game's record stays as it is
            std::memcpy(f->copy.data(), f->record, l.type_size);
            f->copy[l.type_custom] = 1;
            std::memcpy(f->copy.data() + l.type_dot, &look.dot, 4);
            const void* copy = f->copy.data();
            std::memcpy(item + l.item_record, &copy, 8);
            f->what |= DrawLook::Color;
        }
    }
    if (f->what) f->item = item;
    return f->what != 0;
}

void draw_look_end(const DrawLookLayout& l, DrawLookFrame* f) {
    if (!f->item) return;
    if (f->what & DrawLook::Picture) std::memcpy(f->item + l.item_icon, f->image.data(), 16);
    if (f->what & DrawLook::Size) std::memcpy(f->item + l.item_size, &f->size, 4);
    if (f->what & DrawLook::Color) std::memcpy(f->item + l.item_record, &f->record, 8);
    f->item = nullptr;
    f->what = 0;
}

// ---- the glue --------------------------------------------------------------------------------------------------------------

#ifndef KILN_MARKERS_LOOKS_PURE

namespace {

namespace gf = kiln::gate::functions;

constexpr char kLooks[] = "markers.marker_looks";
// kiln-game-value: not a game value: Kiln's link order (outside pin_size.cpp's, inside a mod's own hooks)
constexpr int32_t kLookPriority = -900;
// kiln-game-value: not a game value: Kiln's own nesting bound for reentrant draws, as pin_size.h's
constexpr size_t kMaxDepth = 16;
// kiln-game-value: not a game value: Kiln's own bound on a sane offset inside the game's draw item
constexpr int64_t kItemOffsetMax = 0x400;

DrawLookLayout g_layout;       // written once by marker_looks_setup, before g_on
uint32_t g_scope_node = 0, g_node_owner = 0, g_owner_ctx = 0;
std::atomic<bool> g_on{false};
int g_hook = 0;                // the client's main thread: 0 not asked, 1 in, -1 refused

struct Draws {
    DrawLookFrame frames[kMaxDepth];
    size_t depth = 0, over = 0;  // over: draws beyond the bound, which change nothing
};
thread_local Draws t_draws;

KilnStr str(const char* s) { return KilnStr{s, std::strlen(s)}; }
bool constant(const char* name, int64_t* out) { return g.api->constant && g.api->constant(str(name), out) == KILN_OK; }

void off(uint32_t reason, const char* why) {
    g_on = false;
    logf(KILN_LOG_WARN, "markers: %s", why);
    report(kLooks, KILN_CAP_UNAVAILABLE, reason, why);
}

const uint8_t* step_to(const uint8_t* p, uint32_t offset) {
    const uint8_t* next = nullptr;
    if (p) std::memcpy(&next, p + offset, 8);
    return next;
}

void fade(const DrawLook& look, const uint8_t* item, DrawLookFrame* f) {
    const uint8_t* node = step_to(step_to(item, g_layout.item_scope), g_scope_node);
    auto* ctx = const_cast<uint8_t*>(step_to(step_to(node, g_node_owner), g_owner_ctx));
    if (ctx && gf::ui::opacityPush::call(g.owner, ctx, look.opacity).ok()) f->faded = ctx;
}

void on_draw_before(gf::markers::mapIconDraw::BeforeEvent& ev) {
    Draws& t = t_draws;
    const DrawLook* look = g_on.load(std::memory_order_relaxed) && t_looks ? t_looks->find(ev.entry) : nullptr;
    if (!look && t.depth == 0 && t.over == 0) return;  // nothing to put back later either
    if (t.depth >= kMaxDepth) {
        ++t.over;
        return;
    }
    DrawLookFrame& f = t.frames[t.depth++];
    f.item = nullptr;
    f.faded = nullptr;
    if (!look) return;
    auto* item = static_cast<uint8_t*>(ev.item);
    const DrawLook current = *look;  // a nested game call can publish another table
    if (item && (current.what & DrawLook::Fade)) fade(current, item, &f);
    void* const faded = f.faded;
    (void)draw_look_begin(g_layout, current, item, &f);
    f.faded = faded;
}

void on_draw_after(gf::markers::mapIconDraw::AfterEvent&) {
    Draws& t = t_draws;
    if (t.over) {
        --t.over;
        return;
    }
    if (!t.depth) return;
    DrawLookFrame& f = t.frames[--t.depth];
    draw_look_end(g_layout, &f);
    if (f.faded) (void)gf::ui::opacityPop::call(g.owner, f.faded);
    f.faded = nullptr;
}

void on_draw_disabled(KilnHandle) {
    if (g_on.exchange(false, std::memory_order_acq_rel))
        off(KILN_CAP_REASON_FAULTED, "the map's icon draw hook faulted and was switched off: a marker rule's picture, colour, "
                                     "size and opacity are not drawn (markers.marker_looks)");
}

}  // namespace

bool marker_looks_on() { return g_on.load(std::memory_order_acquire); }

void marker_looks_setup() {
    int64_t record = 0, scope = 0, icon = 0, size = 0, custom = 0, dot = 0, type = 0, node = 0, owner = 0, ctx = 0;
    if (!g.client_post)
        return off(KILN_CAP_REASON_SERVICE_MISSING, "the client world's step could not be subscribed: a marker rule's "
                                                    "picture, colour, size and opacity are not drawn (markers.marker_looks)");
    if (!g.api->feature || !g.api->feature(str("qualified/markers.marker_looks")) ||
        !gf::markers::mapIconDraw::is_resolved() || !gf::ui::opacityPush::is_resolved() || !gf::ui::opacityPop::is_resolved() ||
        !constant("markers/item.record", &record) || !constant("markers/item.scope", &scope) ||
        !constant("markers/item.icon", &icon) || !constant("markers/item.size", &size) ||
        !constant("markers/type.custom", &custom) || !constant("markers/type.dot", &dot) ||
        !constant("markers/type.size", &type) || !constant("ui/scope.node", &node) || !constant("ui/node.owner", &owner) ||
        !constant("ui/owner.ctx", &ctx))
        return off(KILN_CAP_REASON_SYMBOL_MISSING, "the look of a single map marker cannot be changed on this game build "
                                                   "(markers.marker_looks): rules can still hide it and give it a title");
    const auto pointer = [](int64_t v) { return v >= 0 && v < kItemOffsetMax && v % 8 == 0; };
    if (!pointer(record) || !pointer(scope) || !pointer(node) || !pointer(owner) || !pointer(ctx) || icon <= 0 ||
        icon + 16 > kItemOffsetMax || size <= 0 || size + 4 > kItemOffsetMax || size % 4 || type <= 0 ||
        type > static_cast<int64_t>(kTypeRecordMax) || custom <= 0 || custom >= type || dot <= 0 || dot + 4 > type)
        return off(KILN_CAP_REASON_FAULTED, "the map's draw item or marker type differs from the measured one: a marker "
                                            "rule's picture, colour, size and opacity are not drawn (markers.marker_looks)");
    const auto u = [](int64_t v) { return static_cast<uint32_t>(v); };
    g_layout = {u(record), u(scope), u(icon), u(size), u(custom), u(dot), u(type)};
    g_scope_node = u(node);
    g_node_owner = u(owner);
    g_owner_ctx = u(ctx);
    g_on = true;
    report(kLooks, KILN_CAP_AVAILABLE, KILN_CAP_REASON_NONE, "");
}

void marker_looks_step() {
    if (g_hook != 0 || !g_on.load(std::memory_order_acquire) || !draw_looks().any()) return;
    // the after first, so no draw can run the before without it
    auto after = gf::markers::mapIconDraw::after(g.owner, &on_draw_after, kLookPriority, KILN_GF_SUB_NO_CALLER,
                                                 "markers/MapIconDraw looks", &on_draw_disabled);
    gf::Subscription before;
    if (after.ok())
        before = gf::markers::mapIconDraw::before(g.owner, &on_draw_before, kLookPriority, KILN_GF_SUB_NO_CALLER,
                                                  "markers/MapIconDraw looks", &on_draw_disabled);
    if (!after.ok() || !before.ok()) {
        g_hook = -1;
        return off(KILN_CAP_REASON_FAULTED, "the game's map icon draw could not be hooked: a marker rule's picture, colour, "
                                            "size and opacity are not drawn (markers.marker_looks)");
    }
    (void)after.detach();
    (void)before.detach();
    g_hook = 1;
    logf(KILN_LOG_INFO, "markers: single map markers are drawn as the mods' rules say (markers.marker_looks)");
}

#endif  // KILN_MARKERS_LOOKS_PURE

}  // namespace kmk
