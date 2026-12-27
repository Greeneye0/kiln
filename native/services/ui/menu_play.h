// SPDX-License-Identifier: MIT
// gate: binder localRender (Play screen scopes and their focus group)
#pragma once
#include <atomic>
#include <bit>
#include <cmath>
#include <memory>
#include <mutex>
#include <unordered_set>
#include <vector>
#include "game_functions/ui.g.h"
#include "menu_session_data.h"
#include "native_images.h"
#include "services/kiln_types.h"

namespace kui::sessions {
namespace gf = kiln::gate::functions;
namespace ui = gf::ui;

// Pointers carried by a game label may outlive the callback. As for the Settings rows, intern only UI text.
struct Label { const char* text; uint64_t length, hash; };
inline Label label(std::string s) {
    static std::unordered_set<std::string> labels;
    auto& stable = *labels.emplace(std::move(s)).first;
    uint64_t hash = 14695981039346656037ull;
    for (int8_t ch : stable) hash = (hash ^ static_cast<uint64_t>(ch)) * 1099511628211ull;
    return {stable.c_str(), stable.size(), hash};
}

// A request with a password must finish while its caller is still on the menu thread.
inline thread_local uint64_t callback{}, serial{};
struct Item {
    KilnOwner owner;
    KilnHandle handle, picture;
    uint32_t location, slide;
    int32_t order;
    Label key, title, description;
    KilnMenuAction run;
    std::atomic<bool> live{true};

    bool visible() const { return live.load() && !owner_gone(owner); }
    void invoke() const noexcept {
        if (!visible()) return;
        const auto outer = callback;
        callback = ++serial;
        __try { run(handle); }
        __except (EXCEPTION_EXECUTE_HANDLER) {}
        callback = outer;
    }
};
using Items = std::vector<std::shared_ptr<Item>>;
using Image = std::array<uint8_t, 16>;

// Resolve the intro's array through the game's type descriptors, so a changed slide size never moves the next read.
struct Slideshow {
    uint32_t array{}, stride{}, image{};

    void resolve(const KilnTypesApi* t) {
        if (!t || !t->type_by_name || !t->type_info || !t->type_field) return;
        const auto* type = t->type_by_name({"keen::FbUiBundle", 16});
        KilnTypeInfo info{};
        auto describe = [&] {
            info.size = sizeof info;
            return type && t->type_info(type, &info) == KILN_OK && info.type_size;
        };
        auto member = [&](std::string_view name, uint32_t& offset) {
            const auto size = info.type_size;
            for (uint32_t i = 0; i < info.field_count; ++i) {
                KilnTypeField f{};
                if (t->type_field(type, i, &f) || !f.name.ptr || name != std::string_view(f.name.ptr, f.name.len)) continue;
                type = f.type;
                if (!describe() || f.offset >= size || info.type_size > size - f.offset) return false;
                offset += static_cast<uint32_t>(f.offset);
                return true;
            }
            return false;
        };
        if (!describe() || !member("loreIntro", array) || !member("allSlides", array) ||
            info.kind != KILN_TYPE_BLOB_ARRAY || info.type_size != 8) return;
        type = info.inner;
        if (!describe()) return;
        const auto step = info.type_size;
        if (member("slideImage", image) && info.type_size == sizeof(Image)) stride = step;
    }
    bool read(Address bundle, uint32_t slide, Image& out) const {
        struct Blob { int32_t relative; uint32_t count; } blob{};
        const Address a = bundle + array;
        if (!stride || !get(a, blob) || slide >= blob.count || !blob.relative) return false;
        const Address first = a + static_cast<intptr_t>(blob.relative);
        const uint64_t off = uint64_t(slide) * stride + image;
        return off <= UINTPTR_MAX - first && get(first + off, out);
    }
};
inline Slideshow intro;

struct Size { float width, height; };
struct Row {
    Items items;
    Address bundle{};
    Size base{};
    float gap{}, original_gap{};
    float spacing(float normal) {
        original_gap = normal;
        // Preserve the native gap on normal rows. Even with many contributors, leave at least
        // three quarters of the row for the actual buttons. The wide tile below is unaffected.
        if (items.empty() || !(normal > 0)) return gap = normal;
        return gap = (std::min)(normal, (2 * base.width + normal) / (4 * (1 + static_cast<float>(items.size()))));
    }
    Size fit(Size size) const {
        if (!items.empty()) {
            const float n = static_cast<float>(items.size());
            size.width = (2 * size.width + original_gap - gap * (n + 1)) / (n + 2);
        }
        return size;
    }
    bool prepare(Address config, Items buttons) {
        items.clear();
        original_gap = gap = 0;
        Address app{};
        uint32_t mode{};
        uint64_t columns{};
        // The focus group's stack descriptor has a mode word and a trailing column count. In nearest-neighbour
        // mode the count excludes the single wide tile below. Zero is not a valid divisor in the game.
        const Address column = config + 24;
        if (buttons.empty() || !config || !get(config, mode) || mode != 4 || !get(column, columns) || columns != 2 ||
            !get(layout.root, app) || !app || !get(app + layout.config, bundle) || !bundle ||
            !get(bundle + layout.size, base) || !std::isfinite(base.width) || !std::isfinite(base.height) ||
            base.width <= 0 || base.height <= 0) return false;
        if (!put(column, uint64_t{1})) return false;
        if (!put(config, uint32_t{6})) {
            put(column, columns);
            return false;
        }
        items = std::move(buttons);
        return true;
    }
};
inline thread_local Row row;

using EntryFn = bool (*)(void*, const void*);
using FocusFn = void* (*)(void*, void*);
using RowFn = void* (*)(void*, const void*, float);
using SizeFn = void (*)(void*, uint64_t);
using BoxFn = void (*)(void*, void*);
using ImageFn = void* (*)(void*, void*, const void*);
inline std::atomic<EntryFn> next_entry{};
inline std::atomic<FocusFn> next_focus{};
inline std::atomic<RowFn> next_row{};
inline std::atomic<SizeFn> next_start_size{}, next_join_size{};
inline std::atomic<BoxFn> next_box{};
inline std::atomic<ImageFn> next_image{};
inline thread_local uint32_t tile_image{};

inline void* tile_picture(void* ctx, void* scratch, const void* ref) {
    // Only the image lookup in our own tile, only on this thread. The game takes the first word of the result.
    if (tile_image && scratch) {
        std::memcpy(scratch, &tile_image, sizeof tile_image);
        return scratch;
    }
    return next_image.load()(ctx, scratch, ref);
}
inline void* tile_row(void* scope, const void* name, float gap) {
    return next_row.load()(scope, name, row.spacing(gap));
}
inline void start_size(void* node, uint64_t packed) {
    next_start_size.load()(node, std::bit_cast<uint64_t>(row.fit(std::bit_cast<Size>(packed))));
}
void end_row();
inline void join_size(void* node, uint64_t packed) {
    next_join_size.load()(node, std::bit_cast<uint64_t>(row.fit(std::bit_cast<Size>(packed))));
    end_row();
}

inline bool draw_tile(const Item& item, Size size) {
    Image ref{};
    if (!intro.read(row.bundle, item.slide, ref) && !get(row.bundle + layout.background, ref)) return false;
    alignas(16) uint8_t scope[256]{};
    Label key = item.key;
    if (!ui::uiScopeOpen::call(g_owner, scope, &key)) return false;
    Address node{};
    bool clicked = false;
    if (get(reinterpret_cast<Address>(scope) + layout.node, node) && node &&
        ui::frameSetSize::call(g_owner, reinterpret_cast<void*>(node), std::bit_cast<uint64_t>(size))) {
        tile_image = item.picture ? native_images::picture_resolve(item.owner, item.picture, scope) : 0;
        auto selected = ui::playSelectTile::call(g_owner, ref.data(), 300.f, true, false);
        tile_image = 0;
        clicked = selected.ok() && selected.value;
        const Label empty{"", 0, 14695981039346656037ull};
        ui::playSelectTileTexts::call(g_owner, &item.title, &item.description, &empty, false);
    }
    ui::frameEnd::call(g_owner, scope);
    return clicked;
}

inline void tile_box(void* scope, void* name) {
    const auto size = row.fit(row.base);
    for (const auto& item : row.items)
        if (item->visible() && draw_tile(*item, size)) item->invoke();
    next_box.load()(scope, name);
}

inline void above_play(void* state, const void* desc, const Items& entries) {
    struct Button { Label label; uint8_t flags[8]; } button{};
    if (!get(reinterpret_cast<Address>(desc), button)) return;
    for (auto& item : entries) {
        if (!item->visible()) continue;
        button.label = item->title;
        const auto pressed = ui::mainMenuEntry::call(g_owner, state, &button);
        if (pressed.ok() && pressed.value) item->invoke();
    }
}
}  // namespace kui::sessions
