// SPDX-License-Identifier: MIT
// kiln.ui.native v1 portable pass engine (native_pass_core.h): zero-cost idle, per-part lazy hooking,
// ordered multi-owner dispatch, LIFO unwind of open layers/boxes/scroll areas/draw-order overrides,
// UI owner key-hint count restoration (16-entry SmallDynamicArray guard), text-input cleanup,
// recorded-list native replay, strict thread/active-pass enforcement, and owner retirement safety
// (including self-retirement inside a callback).
//
// After Greeneye's MIT mods (Copyright (c) 2026 Greeneye0: Air Time 1.0.3, Radiance 1.3.2,
// Deshrouded 1.0.7, Find 1.2.27, Auto Loot 1.3.0, Worst Map 1.4.7).
#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cmath>
#include <cstddef>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_set>
#include <utility>
#include <vector>

#include "services/kiln_ui_native.h"

namespace kui::native_pass {

inline constexpr uint8_t kHintCapacity = 16u;
inline constexpr size_t kMaxLayerScopes = 16u;
inline constexpr size_t kMaxBoxScopes = 64u;
inline constexpr size_t kMaxScrollScopes = 8u;
inline constexpr size_t kMaxOrderScopes = 32u;
inline constexpr size_t kLayerSlotBytes = 0x400u;
inline constexpr size_t kRootSlotBytes = 0x80u;
inline constexpr size_t kBoxSlotBytes = 0x80u;
inline constexpr size_t kScrollSlotBytes = 0xc00u;  // layout + inner + outer + params + bar
inline constexpr size_t kOrderSlotBytes = 0x40u;

inline bool valid_part(uint32_t part) noexcept {
    return part >= KILN_UI_NATIVE_PART_PLAY && part <= KILN_UI_NATIVE_PART_COUNT;
}

inline bool valid_phase(uint32_t phase) noexcept {
    return phase == KILN_UI_NATIVE_BEFORE || phase == KILN_UI_NATIVE_AFTER;
}

inline bool finite_rect(float x, float y, float w, float h) noexcept {
    return std::isfinite(x) && std::isfinite(y) && std::isfinite(w) && std::isfinite(h) && w >= 0.0f && h >= 0.0f;
}

inline std::string_view sv(KilnStr s) noexcept {
    return s.ptr && s.len ? std::string_view(s.ptr, s.len) : std::string_view{};
}

// One immutable command copied into a recorded list.
struct OwnedCmd {
    KilnUiNativeCmd raw{};
    std::string text;
};

struct RecordedList {
    std::vector<OwnedCmd> cmds;
};

// Frame information supplied by a hooked UI part.
struct FrameInfo {
    uint64_t frame = 0;
    uint32_t flags = 0;
    float canvas_width = 1920.0f;
    float canvas_height = 1080.0f;
    float pixels_per_unit = 1.0f;
};

// Game/host backend injected into Core. Every pointer/buffer passed to begin_*/end_* is owned by Core's PassScratch.
struct Backend {
    virtual ~Backend() = default;

    virtual bool available(std::string& reason_out) const {
        reason_out.clear();
        return true;
    }
    virtual uint32_t status_flags() const {
        return KILN_UI_NATIVE_STATUS_AVAILABLE | KILN_UI_NATIVE_STATUS_HINT_GUARD |
               KILN_UI_NATIVE_STATUS_DRAW_ORDER | KILN_UI_NATIVE_STATUS_TEXT_FIELD |
               KILN_UI_NATIVE_STATUS_OPTION;
    }

    // Optional thread check when no pass has run yet: -1 unknown, 0 not UI thread, 1 UI thread.
    virtual int on_ui_thread() const { return -1; }
    virtual bool is_owner_gone(KilnOwner) const { return false; }

    virtual void forget_edit() {}
    virtual bool hook_part(uint32_t part) = 0;
    virtual void unhook_part(uint32_t part) = 0;

    virtual void log(int level, const char* msg) {
        (void)level;
        (void)msg;
    }
    virtual uint64_t now_ns() const {
        const auto now = std::chrono::steady_clock::now().time_since_epoch();
        return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::nanoseconds>(now).count());
    }

    // Invokes a mod callback under SEH / C++ exception guard. Returns false if the callback faulted or threw.
    virtual bool invoke_guarded(KilnUiNativeDrawFn fn, const KilnUiNativePass* pass, void* user) {
        try {
            fn(pass, user);
            return true;
        } catch (...) {
            return false;
        }
    }

    // Key-hint count byte on the UI owner (16-entry SmallDynamicArray).
    virtual bool hint_count_read(uint8_t& out) = 0;
    virtual bool hint_count_write(uint8_t value) = 0;

    // Scoped primitives (tracked on unwind stack).
    virtual bool begin_layer(void* layer_buf, void* root_buf, std::string_view name, uint8_t full_screen,
                             uint32_t layer_order) = 0;
    virtual void end_layer(void* layer_buf, void* root_buf) = 0;
    virtual bool begin_box(void* box_buf, float x, float y, float w, float h, uint64_t key, float out_rect[4]) = 0;
    virtual void end_box(void* box_buf) = 0;
    virtual bool begin_scroll(void* scroll_buf, uint64_t state_key, float x, float y, float w, float h, float speed,
                              float* in_out_offset) = 0;
    virtual void end_scroll(void* scroll_buf) = 0;
    virtual bool push_draw_order(void* order_buf, const KilnUiNativeDrawOrder& order) = 0;
    virtual void pop_draw_order(void* order_buf) = 0;

    // Immediate widget/draw primitives.
    virtual KilnResult draw_rect(float x, float y, float w, float h, uint32_t rgba, float brightness) = 0;
    virtual KilnResult draw_fancy_box(float x, float y, float w, float h, uint32_t style, float alpha) = 0;
    virtual KilnResult draw_nine_slice(float x, float y, float w, float h, const KilnUiNativeImageRef& ref,
                                       const float borders[4], uint32_t rgba, float brightness) = 0;
    virtual KilnResult read_bundle(uint32_t kind, std::string_view path, KilnUiNativeBundleValue& out) = 0;
    virtual KilnResult draw_text(float x, float y, float w, float h, std::string_view text,
                                 const KilnUiNativeTextStyle& style) = 0;
    virtual KilnResult measure_text(std::string_view text, float width, const KilnUiNativeTextStyle& style,
                                    float out[2]) = 0;
    virtual KilnResult draw_image(float x, float y, float w, float h, uint32_t image_id, uint32_t rgba,
                                  float brightness) = 0;
    virtual KilnResult draw_image_ref(float x, float y, float w, float h, const KilnUiNativeImageRef& ref,
                                      const float* uv_rect, uint32_t rgba, float brightness) = 0;
    virtual KilnResult resolve_image(const KilnUiNativeImageRef& ref, uint32_t& out_image_id) = 0;
    virtual KilnResult draw_picture(KilnOwner owner, KilnHandle picture, float x, float y, float w, float h,
                                    uint32_t rgba, float brightness) = 0;
    virtual KilnResult draw_button(float x, float y, float w, float h, std::string_view label, uint32_t flags,
                                   uint8_t& out_clicked) = 0;
    virtual KilnResult draw_slider(float x, float y, float w, float h, std::string_view label, float min_v, float max_v,
                                   float& in_out_value, int32_t& in_out_state, uint32_t flags,
                                   uint8_t& out_changed) = 0;
    virtual KilnResult draw_toggle(float x, float y, float w, float h, std::string_view label,
                                   std::string_view off_label, std::string_view on_label, uint8_t& in_out_value,
                                   uint32_t flags, uint8_t& out_changed) = 0;
    virtual KilnResult draw_text_field(const KilnUiNativeTextField& field, char* buf, size_t buf_cap,
                                       size_t& in_out_len, uint32_t& out_event) = 0;
    virtual KilnResult set_text_field_value(std::string_view text) = 0;
    virtual KilnResult release_text_input() = 0;
    virtual KilnResult draw_key_hint(uint32_t vk, uint32_t mods, std::string_view label, uint8_t divider_before) = 0;
};

class Core {
public:
    explicit Core(Backend& backend) : backend_(backend) {}

    ~Core() = default;
    Core(const Core&) = delete;
    Core& operator=(const Core&) = delete;

    // ---- lifecycle & registration (any thread) ----

    KilnResult status(KilnUiNativeStatus* out) {
        if (!out || out->size < sizeof(KilnUiNativeStatus)) return KILN_ERR_INVALID_ARGUMENT;
        std::memset(out, 0, sizeof(*out));
        out->size = sizeof(KilnUiNativeStatus);

        std::string reason;
        const bool avail = backend_.available(reason);
        uint32_t flags = avail ? backend_.status_flags() : 0u;
        {
            std::lock_guard lk(mu_);
            uint32_t passes = 0, lists = 0;
            for (const auto& e : entries_) {
                if (!e->active.load(std::memory_order_relaxed)) continue;
                if (e->is_list) ++lists;
                else ++passes;
            }
            out->active_passes = passes;
            out->active_lists = lists;
            out->hooked_parts = hooked_mask_;
            if (hooked_mask_ != 0) flags |= KILN_UI_NATIVE_STATUS_HOOKED;
            else flags &= ~KILN_UI_NATIVE_STATUS_HOOKED;
        }
        out->flags = flags;
        out->callback_runs = callback_runs_.load(std::memory_order_relaxed);
        out->list_replays = list_replays_.load(std::memory_order_relaxed);
        out->callback_ns_total = callback_ns_total_.load(std::memory_order_relaxed);
        out->list_ns_total = list_ns_total_.load(std::memory_order_relaxed);
        out->faults = faults_.load(std::memory_order_relaxed);
        out->auto_closed = auto_closed_.load(std::memory_order_relaxed);
        out->hints_restored = hints_restored_.load(std::memory_order_relaxed);
        if (!reason.empty()) {
            const size_t n = std::min(reason.size(), sizeof(out->reason) - 1);
            std::memcpy(out->reason, reason.data(), n);
            out->reason[n] = '\0';
        }
        return KILN_OK;
    }

    KilnResult subscribe(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order, KilnUiNativeDrawFn fn,
                         void* user, KilnUiNativeReleaseFn release, KilnHandle* out_handle) {
        if (!fn || !out_handle || !valid_part(part) || !valid_phase(phase)) return KILN_ERR_INVALID_ARGUMENT;
        *out_handle = 0;
        std::string why;
        if (!backend_.available(why)) return KILN_ERR_UNAVAILABLE;

        auto entry = std::make_shared<Entry>();
        entry->owner = owner;
        entry->part = part;
        entry->phase = phase;
        entry->order = order;
        entry->is_list = false;
        entry->fn = fn;
        entry->user = user;
        return add_entry(std::move(entry), out_handle, release);
    }

    KilnResult unsubscribe(KilnHandle handle) {
        if (!handle) return KILN_ERR_INVALID_ARGUMENT;
        return remove_handle(handle, /*want_list=*/-1);
    }

    KilnResult list_set(KilnOwner owner, uint32_t part, uint32_t phase, int32_t order, const KilnUiNativeCmd* cmds,
                        uint32_t cmd_count, KilnHandle* out_handle) {
        if (!out_handle || !valid_part(part) || !valid_phase(phase)) return KILN_ERR_INVALID_ARGUMENT;
        if (cmd_count > 0 && !cmds) return KILN_ERR_INVALID_ARGUMENT;
        *out_handle = 0;
        std::string why;
        if (!backend_.available(why)) return KILN_ERR_UNAVAILABLE;

        auto owned = copy_cmds(cmds, cmd_count);
        if (!owned) return KILN_ERR_INVALID_ARGUMENT;

        auto entry = std::make_shared<Entry>();
        entry->owner = owner;
        entry->part = part;
        entry->phase = phase;
        entry->order = order;
        entry->is_list = true;
        entry->cmds = std::move(owned);

        return add_entry(std::move(entry), out_handle);
    }

    KilnResult list_update(KilnHandle handle, const KilnUiNativeCmd* cmds, uint32_t cmd_count) {
        if (!handle) return KILN_ERR_INVALID_ARGUMENT;
        if (cmd_count > 0 && !cmds) return KILN_ERR_INVALID_ARGUMENT;
        auto owned = copy_cmds(cmds, cmd_count);
        if (!owned) return KILN_ERR_INVALID_ARGUMENT;

        std::lock_guard lk(mu_);
        for (const auto& e : entries_) {
            if (e->handle == handle && e->is_list && e->active.load(std::memory_order_acquire)) {
                e->cmds = std::move(owned);
                e->disabled.store(false, std::memory_order_release);
                return KILN_OK;
            }
        }
        return KILN_ERR_NOT_FOUND;
    }

    KilnResult list_remove(KilnHandle handle) {
        if (!handle) return KILN_ERR_INVALID_ARGUMENT;
        return remove_handle(handle, /*want_list=*/1);
    }

    KilnResult list_count(KilnHandle handle, uint32_t* out_count) {
        if (!handle || !out_count) return KILN_ERR_INVALID_ARGUMENT;
        std::lock_guard lk(mu_);
        for (const auto& e : entries_) {
            if (e->handle == handle && e->is_list && e->active.load(std::memory_order_acquire)) {
                *out_count = e->cmds ? static_cast<uint32_t>(e->cmds->cmds.size()) : 0u;
                return KILN_OK;
            }
        }
        return KILN_ERR_NOT_FOUND;
    }

    KilnResult list_passes(KilnOwner filter_owner, KilnUiNativePassInfo* out, uint32_t cap, uint32_t* out_count) {
        if (!out_count) return KILN_ERR_INVALID_ARGUMENT;
        if (cap > 0 && !out) return KILN_ERR_INVALID_ARGUMENT;
        std::vector<KilnUiNativePassInfo> rows;
        {
            std::lock_guard lk(mu_);
            for (const auto& e : entries_) {
                if (!e->active.load(std::memory_order_relaxed)) continue;
                if (filter_owner && e->owner != filter_owner) continue;
                KilnUiNativePassInfo info{};
                info.size = sizeof(KilnUiNativePassInfo);
                info.part = e->part;
                info.phase = e->phase;
                info.order = e->order;
                info.handle = e->handle;
                info.owner = e->owner;
                info.is_list = e->is_list ? 1u : 0u;
                info.cmd_count = (e->is_list && e->cmds) ? static_cast<uint32_t>(e->cmds->cmds.size()) : 0u;
                info.disabled = e->disabled.load(std::memory_order_relaxed) ? 1u : 0u;
                rows.push_back(info);
            }
        }
        std::sort(rows.begin(), rows.end(), [](const KilnUiNativePassInfo& a, const KilnUiNativePassInfo& b) {
            if (a.part != b.part) return a.part < b.part;
            if (a.phase != b.phase) return a.phase < b.phase;
            if (a.order != b.order) return a.order < b.order;
            return a.handle < b.handle;
        });
        *out_count = static_cast<uint32_t>(rows.size());
        const uint32_t copy_n = std::min(cap, static_cast<uint32_t>(rows.size()));
        for (uint32_t i = 0; i < copy_n; ++i) out[i] = rows[i];
        return rows.size() > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
    }

    // Safe from any thread, including from INSIDE the retiring owner's own callback. Never blocks/deadlocks.
    void owner_retired(KilnOwner owner) {
        if (!owner) return;
        std::vector<std::shared_ptr<Entry>> removed;
        std::vector<uint32_t> unhook_now;
        {
            std::lock_guard lk(mu_);
            retired_owners_.insert(owner);
            for (auto it = entries_.begin(); it != entries_.end();) {
                if ((*it)->owner == owner) {
                    (*it)->active.store(false, std::memory_order_release);
                    decrement_part_locked((*it)->part, unhook_now);
                    if ((*it)->uses_dialog) decrement_part_locked(KILN_UI_NATIVE_PART_TEXT_DIALOG, unhook_now);
                    removed.push_back(std::move(*it));
                    it = entries_.erase(it);
                } else {
                    ++it;
                }
            }
        }
        for (uint32_t p : unhook_now) maybe_unhook_part(p);
        // `removed` drops here outside `mu_`: if an entry is currently running on the UI thread, dispatch holds a
        // shared_ptr and the entry's destructor runs once that callback returns and unwinds.
    }

    // ---- UI-thread dispatch (called by hooked game UI parts) ----

    void dispatch(uint32_t part, uint32_t phase, const FrameInfo& frame) {
        if (!valid_part(part) || !valid_phase(phase)) return;

        // Record the UI thread identity on first dispatch so off-thread calls always receive KILN_ERR_WRONG_THREAD.
        // A mod's own text dialog can reach our hook synchronously. Never enter another
        // owner with the outer callback's scopes, input or scratch still live.
        if (tls_active() || backend_.on_ui_thread() == 0) return;
        record_ui_thread();
        if (ui_thread_id_ != std::this_thread::get_id()) return;

        std::vector<std::pair<std::shared_ptr<Entry>, std::shared_ptr<const RecordedList>>> batch;
        {
            std::lock_guard lk(mu_);
            ++dispatch_depth_;
            for (const auto& e : entries_) {
                if (e->part != part || e->phase != phase) continue;
                if (!e->active.load(std::memory_order_acquire) || e->disabled.load(std::memory_order_acquire)) continue;
                batch.emplace_back(e, e->is_list ? e->cmds : nullptr);
            }
        }

        if (!batch.empty()) {
            std::sort(batch.begin(), batch.end(), [](const auto& a, const auto& b) {
                if (a.first->order != b.first->order) return a.first->order < b.first->order;
                return a.first->seq < b.first->seq;
            });

            for (const auto& [entry, cmds] : batch) {
                if (!entry->active.load(std::memory_order_acquire) || entry->disabled.load(std::memory_order_acquire))
                    continue;
                if (owner_is_retired(entry->owner)) continue;
                run_one(entry, cmds, frame);
            }
        }

        std::vector<uint32_t> unhook_candidates;
        {
            std::lock_guard lk(mu_);
            if (dispatch_depth_ > 0) --dispatch_depth_;
            if (dispatch_depth_ == 0 && !pending_unhooks_.empty()) {
                unhook_candidates.swap(pending_unhooks_);
            }
        }
        for (uint32_t p : unhook_candidates) maybe_unhook_part(p);
    }

    // ---- UI-thread drawing & widget operations (inside active pass ONLY) ----

    KilnResult begin_layer(KilnStr name, uint8_t full_screen, uint32_t layer_order) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!name.ptr || !name.len) return KILN_ERR_INVALID_ARGUMENT;
        if (p->depth >= KILN_UI_NATIVE_MAX_NESTING || p->layer_used >= kMaxLayerScopes) return KILN_UI_NATIVE_ERR_NESTING;
        const size_t slot = p->layer_used;
        void* layer_buf = scratch_.layers[slot].data();
        void* root_buf = scratch_.roots[slot].data();
        if (!backend_.begin_layer(layer_buf, root_buf, sv(name), full_screen, layer_order)) return KILN_ERR_UNAVAILABLE;
        p->stack[p->depth++] = ScopeRef{ScopeKind::Layer, slot};
        p->layer_used = slot + 1;
        return KILN_OK;
    }

    KilnResult end_layer() {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        return pop_scope(p, ScopeKind::Layer);
    }

    KilnResult begin_box(float x, float y, float w, float h, uint64_t key, float out_rect[4]) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h)) return KILN_ERR_INVALID_ARGUMENT;
        if (p->depth >= KILN_UI_NATIVE_MAX_NESTING || p->box_used >= kMaxBoxScopes) return KILN_UI_NATIVE_ERR_NESTING;
        const size_t slot = p->box_used;
        void* box_buf = scratch_.boxes[slot].data();
        float rect[4] = {x, y, w, h};
        if (!backend_.begin_box(box_buf, x, y, w, h, key, rect)) return KILN_ERR_UNAVAILABLE;
        if (out_rect) std::memcpy(out_rect, rect, sizeof(rect));
        p->stack[p->depth++] = ScopeRef{ScopeKind::Box, slot};
        p->box_used = slot + 1;
        return KILN_OK;
    }

    KilnResult end_box() {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        return pop_scope(p, ScopeKind::Box);
    }

    KilnResult draw_rect(float x, float y, float w, float h, uint32_t rgba, float brightness) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h) || !std::isfinite(brightness)) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.draw_rect(x, y, w, h, rgba, brightness);
    }

    KilnResult draw_fancy_box(float x, float y, float w, float h, uint32_t style, float alpha) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h) || !std::isfinite(alpha)) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.draw_fancy_box(x, y, w, h, style, alpha);
    }

    KilnResult draw_nine_slice(float x, float y, float w, float h, const KilnUiNativeImageRef* ref,
                               const float borders[4], uint32_t rgba, float brightness) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!ref || !borders || !finite_rect(x, y, w, h) || !std::isfinite(brightness))
            return KILN_ERR_INVALID_ARGUMENT;
        for (int i = 0; i < 4; ++i)
            if (!std::isfinite(borders[i]) || borders[i] < 0.0f) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.draw_nine_slice(x, y, w, h, *ref, borders, rgba, brightness);
    }

    KilnResult read_bundle(uint32_t kind, KilnStr path, KilnUiNativeBundleValue* out) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!out || !path.ptr || !path.len || path.len > 160 || kind < KILN_UI_NATIVE_STYLE ||
            kind > KILN_UI_NATIVE_IMAGE) return KILN_ERR_INVALID_ARGUMENT;
        *out = {};
        return backend_.read_bundle(kind, sv(path), *out);
    }

    static KilnResult text_style(const KilnUiNativeTextStyle* style, KilnUiNativeTextStyle& st) {
        st.size = sizeof(st);
        st.rgba = 0xffffffffu;
        st.alpha = 1.0f;
        st.align = KILN_UI_NATIVE_ALIGN_LEFT;
        if (style) {
            if (style->size < sizeof(KilnUiNativeTextStyle)) return KILN_ERR_INVALID_ARGUMENT;
            st = *style;
            if (st.rgba == 0 && st.alpha <= 0.0f) {
                st.rgba = 0xffffffffu;
                st.alpha = 1.0f;
            }
            if (!std::isfinite(st.alpha)) return KILN_ERR_INVALID_ARGUMENT;
            if (st.align > KILN_UI_NATIVE_ALIGN_RIGHT) return KILN_ERR_INVALID_ARGUMENT;
        }
        return KILN_OK;
    }

    KilnResult draw_text(float x, float y, float w, float h, KilnStr text, const KilnUiNativeTextStyle* style) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h)) return KILN_ERR_INVALID_ARGUMENT;
        KilnUiNativeTextStyle st{};
        if (const auto err = text_style(style, st); err != KILN_OK) return err;
        return backend_.draw_text(x, y, w, h, sv(text), st);
    }

    KilnResult measure_text(KilnStr text, float width, const KilnUiNativeTextStyle* style, float out[2]) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!out || (!text.ptr && text.len) || !std::isfinite(width) || width <= 0) return KILN_ERR_INVALID_ARGUMENT;
        out[0] = out[1] = 0;
        KilnUiNativeTextStyle st{};
        if (const auto err = text_style(style, st); err != KILN_OK) return err;
        if (!text.len) return KILN_OK;
        return backend_.measure_text(sv(text), width, st, out);
    }

    KilnResult draw_picture(float x, float y, float w, float h, KilnHandle picture, uint32_t rgba, float brightness) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!picture || !finite_rect(x, y, w, h) || !std::isfinite(brightness)) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.draw_picture(p->owner, picture, x, y, w, h, rgba, brightness);
    }

    KilnResult draw_image(float x, float y, float w, float h, uint32_t image_id, uint32_t rgba, float brightness) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h) || !std::isfinite(brightness)) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.draw_image(x, y, w, h, image_id, rgba, brightness);
    }

    KilnResult draw_image_ref(float x, float y, float w, float h, const KilnUiNativeImageRef* ref,
                              const float uv_rect[4], uint32_t rgba, float brightness) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!ref || !finite_rect(x, y, w, h) || !std::isfinite(brightness)) return KILN_ERR_INVALID_ARGUMENT;
        if (uv_rect) {
            for (int i = 0; i < 4; ++i)
                if (!std::isfinite(uv_rect[i])) return KILN_ERR_INVALID_ARGUMENT;
        }
        return backend_.draw_image_ref(x, y, w, h, *ref, uv_rect, rgba, brightness);
    }

    KilnResult resolve_image(const KilnUiNativeImageRef* ref, uint32_t* out_image_id) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!ref || !out_image_id) return KILN_ERR_INVALID_ARGUMENT;
        return backend_.resolve_image(*ref, *out_image_id);
    }

    KilnResult draw_button(float x, float y, float w, float h, KilnStr label, uint32_t flags, uint8_t* out_clicked) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h)) return KILN_ERR_INVALID_ARGUMENT;
        uint8_t clicked = 0;
        const KilnResult rc = backend_.draw_button(x, y, w, h, sv(label), flags, clicked);
        if (out_clicked) *out_clicked = clicked;
        return rc;
    }

    KilnResult draw_slider(float x, float y, float w, float h, KilnStr label, float min_v, float max_v,
                           float* in_out_value, int32_t* in_out_state, uint32_t flags, uint8_t* out_changed) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!in_out_value || !finite_rect(x, y, w, h) || !std::isfinite(min_v) || !std::isfinite(max_v) ||
            !(max_v > min_v) || !std::isfinite(*in_out_value))
            return KILN_ERR_INVALID_ARGUMENT;
        uint8_t before = 0;
        if (const auto rc = hint_room(p, before); rc != KILN_OK) return rc;
        int32_t local_state = in_out_state ? *in_out_state : 0;
        uint8_t changed = 0;
        const KilnResult rc =
            backend_.draw_slider(x, y, w, h, sv(label), min_v, max_v, *in_out_value, local_state, flags, changed);
        restore_hints(before);
        if (in_out_state) *in_out_state = local_state;
        if (out_changed) *out_changed = changed;
        return rc;
    }

    KilnResult draw_toggle(float x, float y, float w, float h, KilnStr label, KilnStr off_label, KilnStr on_label,
                           uint8_t* in_out_value, uint32_t flags, uint8_t* out_changed) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!in_out_value || !finite_rect(x, y, w, h)) return KILN_ERR_INVALID_ARGUMENT;
        uint8_t changed = 0;
        uint8_t before = 0;
        if (const auto rc = hint_room(p, before); rc != KILN_OK) return rc;
        const KilnResult rc = backend_.draw_toggle(x, y, w, h, sv(label), sv(off_label), sv(on_label), *in_out_value,
                                                   flags, changed);
        restore_hints(before);
        if (out_changed) *out_changed = changed;
        return rc;
    }

    KilnResult draw_text_field(const KilnUiNativeTextField* field, char* buf, size_t buf_cap, size_t* in_out_len,
                               uint32_t* out_event) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!field || field->size < sizeof(KilnUiNativeTextField) || !buf || buf_cap == 0 || !in_out_len)
            return KILN_ERR_INVALID_ARGUMENT;
        if (*in_out_len >= buf_cap || (field->max_chars && *in_out_len > field->max_chars) || !std::isfinite(field->width)) return KILN_ERR_INVALID_ARGUMENT;
        if ((field->flags & KILN_UI_NATIVE_TEXT_INLINE) != 0 &&
            !finite_rect(field->x, field->y, field->width, field->height))
            return KILN_ERR_INVALID_ARGUMENT;
        if (!(field->flags & KILN_UI_NATIVE_TEXT_INLINE) && !ensure_dialog(p->handle))
            return KILN_ERR_UNAVAILABLE;
        p->touched_text_field = true;
        uint32_t ev = KILN_UI_NATIVE_TEXT_NONE;
        const KilnResult rc = backend_.draw_text_field(*field, buf, buf_cap, *in_out_len, ev);
        if (out_event) *out_event = ev;
        if (rc == KILN_OK &&
            ((field->flags & KILN_UI_NATIVE_TEXT_RELEASE) != 0 || ev == KILN_UI_NATIVE_TEXT_CANCELLED ||
             ev == KILN_UI_NATIVE_TEXT_CONFIRMED)) {
            (void)backend_.release_text_input();
        }
        return rc;
    }

    KilnResult set_text_field_value(KilnStr text) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        p->touched_text_field = true;
        return backend_.set_text_field_value(sv(text));
    }

    KilnResult release_text_input() {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        return backend_.release_text_input();
    }

    KilnResult begin_scroll(uint64_t state_key, float x, float y, float w, float h, float scroll_speed,
                            float* in_out_offset) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!finite_rect(x, y, w, h) || !std::isfinite(scroll_speed) || scroll_speed < 0.0f)
            return KILN_ERR_INVALID_ARGUMENT;
        if (p->depth >= KILN_UI_NATIVE_MAX_NESTING || p->scroll_used >= kMaxScrollScopes)
            return KILN_UI_NATIVE_ERR_NESTING;
        const size_t slot = p->scroll_used;
        void* scroll_buf = scratch_.scrolls[slot].data();
        // The caller may pass a temporary or a pinned managed local. Only pass storage
        // owned by the scope to the backend, even on automatic unwind.
        float& offset = scratch_.offsets[slot];
        offset = in_out_offset ? *in_out_offset : 0.0f;
        if (!std::isfinite(offset)) return KILN_ERR_INVALID_ARGUMENT;
        if (!backend_.begin_scroll(scroll_buf, state_key, x, y, w, h, scroll_speed, &offset))
            return KILN_ERR_UNAVAILABLE;
        if (in_out_offset) *in_out_offset = offset;
        p->stack[p->depth++] = ScopeRef{ScopeKind::Scroll, slot};
        p->scroll_used = slot + 1;
        return KILN_OK;
    }

    KilnResult end_scroll() {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        return pop_scope(p, ScopeKind::Scroll);
    }

    KilnResult push_draw_order(const KilnUiNativeDrawOrder* order) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        if (!order || order->size < sizeof(KilnUiNativeDrawOrder)) return KILN_ERR_INVALID_ARGUMENT;
        if (order->mode > KILN_UI_NATIVE_ORDER_UNDER_LAYER) return KILN_ERR_INVALID_ARGUMENT;
        if (order->mode == KILN_UI_NATIVE_ORDER_UNDER_LAYER && (!order->target_layer.ptr || !order->target_layer.len))
            return KILN_ERR_INVALID_ARGUMENT;
        if (p->depth >= KILN_UI_NATIVE_MAX_NESTING || p->order_used >= kMaxOrderScopes)
            return KILN_UI_NATIVE_ERR_NESTING;
        const size_t slot = p->order_used;
        void* order_buf = scratch_.orders[slot].data();
        if (!backend_.push_draw_order(order_buf, *order)) return KILN_ERR_UNAVAILABLE;
        p->stack[p->depth++] = ScopeRef{ScopeKind::DrawOrder, slot};
        p->order_used = slot + 1;
        return KILN_OK;
    }

    KilnResult pop_draw_order() {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        return pop_scope(p, ScopeKind::DrawOrder);
    }

    KilnResult draw_key_hint(uint32_t vk, uint32_t mods, KilnStr label, uint8_t divider_before) {
        ActivePass* p = nullptr;
        if (const KilnResult err = require_active_pass(p); err != KILN_OK) return err;
        // Guard the game's 16-entry settings key-hint SmallDynamicArray before emitting another hint.
        uint8_t before = 0;
        if (const auto rc = hint_room(p, before); rc != KILN_OK) return rc;
        return backend_.draw_key_hint(vk, mods, sv(label), divider_before);
    }

private:
    enum class ScopeKind : uint8_t { Layer, Box, Scroll, DrawOrder };

    struct ScopeRef {
        ScopeKind kind = ScopeKind::Box;
        size_t slot = 0;
    };

    struct Entry {
        KilnHandle handle = 0;
        KilnOwner owner = 0;
        uint32_t part = 0;
        uint32_t phase = 0;
        int32_t order = 0;
        uint64_t seq = 0;
        bool is_list = false;
        bool uses_dialog = false;
        KilnUiNativeDrawFn fn = nullptr;
        void* user = nullptr;
        KilnUiNativeReleaseFn release = nullptr;
        std::shared_ptr<const RecordedList> cmds;
        std::atomic<bool> active{true};
        std::atomic<bool> disabled{false};
        std::atomic<bool> leak_logged{false};

        ~Entry() {
            if (release) {
                try { release(user); } catch (...) { /* do not unwind through the game */ }
            }
        }
    };

    struct ActivePass {
        Core* core = nullptr;
        ActivePass* prev = nullptr;
        KilnOwner owner = 0;
        KilnHandle handle = 0;
        ScopeRef stack[KILN_UI_NATIVE_MAX_NESTING]{};
        size_t depth = 0;
        size_t layer_base = 0, layer_used = 0;
        size_t box_base = 0, box_used = 0;
        size_t scroll_base = 0, scroll_used = 0;
        size_t order_base = 0, order_used = 0;
        bool hints_guarded = false;
        uint8_t hints_before = 0;
        bool touched_text_field = false;
    };

    struct PassScratch {
        std::array<float, kMaxScrollScopes> offsets{};
        alignas(16) std::array<std::array<uint8_t, kLayerSlotBytes>, kMaxLayerScopes> layers{};
        alignas(16) std::array<std::array<uint8_t, kRootSlotBytes>, kMaxLayerScopes> roots{};
        alignas(16) std::array<std::array<uint8_t, kBoxSlotBytes>, kMaxBoxScopes> boxes{};
        alignas(16) std::array<std::array<uint8_t, kScrollSlotBytes>, kMaxScrollScopes> scrolls{};
        alignas(16) std::array<std::array<uint8_t, kOrderSlotBytes>, kMaxOrderScopes> orders{};
    };

    KilnResult hint_room(const ActivePass* pass, uint8_t& count) {
        if (!pass->hints_guarded || !backend_.hint_count_read(count)) return KILN_ERR_UNAVAILABLE;
        return count < kHintCapacity ? KILN_OK : KILN_UI_NATIVE_ERR_HINTS_FULL;
    }

    void restore_hints(uint8_t before) {
        uint8_t count = 0;
        if (backend_.hint_count_read(count) && count > before && count <= kHintCapacity &&
            backend_.hint_count_write(before))
            hints_restored_.fetch_add(1, std::memory_order_relaxed);
    }

    static ActivePass*& tls_active() noexcept {
        static thread_local ActivePass* cur = nullptr;
        return cur;
    }

    void record_ui_thread() {
        const auto tid = std::this_thread::get_id();
        if (!ui_thread_known_.load(std::memory_order_acquire)) {
            std::lock_guard lk(thread_mu_);
            if (!ui_thread_known_.load(std::memory_order_relaxed)) {
                ui_thread_id_ = tid;
                ui_thread_known_.store(true, std::memory_order_release);
            }
        }
    }

    KilnResult require_active_pass(ActivePass*& out) {
        ActivePass* cur = tls_active();
        if (cur && cur->core == this) {
            out = cur;
            return KILN_OK;
        }
        // Distinguish wrong thread from right thread outside an active pass.
        if (in_pass_count_.load(std::memory_order_acquire) > 0) return KILN_ERR_WRONG_THREAD;
        if (ui_thread_known_.load(std::memory_order_acquire)) {
            std::thread::id expected;
            {
                std::lock_guard lk(thread_mu_);
                expected = ui_thread_id_;
            }
            if (std::this_thread::get_id() != expected) return KILN_ERR_WRONG_THREAD;
            return KILN_UI_NATIVE_ERR_OUTSIDE_PASS;
        }
        const int on_ui = backend_.on_ui_thread();
        if (on_ui == 0) return KILN_ERR_WRONG_THREAD;
        return KILN_UI_NATIVE_ERR_OUTSIDE_PASS;
    }

    bool owner_is_retired(KilnOwner owner) {
        if (!owner) return false;
        if (backend_.is_owner_gone(owner)) return true;
        std::lock_guard lk(mu_);
        return retired_owners_.count(owner) > 0;
    }

    std::shared_ptr<RecordedList> copy_cmds(const KilnUiNativeCmd* cmds, uint32_t count) {
        auto out = std::make_shared<RecordedList>();
        out->cmds.reserve(count);
        for (uint32_t i = 0; i < count; ++i) {
            const KilnUiNativeCmd& c = cmds[i];
            if (c.size < sizeof(KilnUiNativeCmd)) return nullptr;
            if (c.kind < KILN_UI_NATIVE_CMD_BEGIN_LAYER || c.kind > KILN_UI_NATIVE_CMD_PICTURE) return nullptr;
            OwnedCmd oc{};
            oc.raw = c;
            if (c.text.ptr && c.text.len) oc.text.assign(c.text.ptr, c.text.len);
            oc.raw.text = KilnStr{nullptr, 0};  // bound to oc.text on replay
            out->cmds.push_back(std::move(oc));
        }
        return out;
    }

    KilnResult add_entry(std::shared_ptr<Entry> entry, KilnHandle* out_handle, KilnUiNativeReleaseFn release = nullptr) {
        const uint32_t part = entry->part;
        // Serialize hook installation with hook_mu_ (lock order: always hook_mu_ -> mu_; dispatch never holds hook_mu_).
        std::lock_guard hook_lk(hook_mu_);

        bool need_hook = false;
        KilnHandle h = 0;
        {
            std::lock_guard lk(mu_);
            if (entry->owner && (retired_owners_.count(entry->owner) > 0 || backend_.is_owner_gone(entry->owner))) {
                return KILN_ERR_REVOKED;
            }
            need_hook = (hooked_mask_ & (1u << part)) == 0;
        }
        if (need_hook) {
            if (!backend_.hook_part(part)) return KILN_ERR_UNAVAILABLE;
        }
        {
            std::unique_lock lk(mu_);
            if (entry->owner && (retired_owners_.count(entry->owner) > 0 || backend_.is_owner_gone(entry->owner))) {
                if (need_hook && part_counts_[part] == 0 && (hooked_mask_ & (1u << part)) == 0) {
                    // Undo hook we just installed for a racingly-retired owner.
                    lk.unlock();
                    backend_.unhook_part(part);
                }
                return KILN_ERR_REVOKED;
            }
            if (need_hook) hooked_mask_ |= (1u << part);
            h = next_handle_++;
            entry->handle = h;
            entry->release = release;  // ownership transfers only on success
            entry->seq = next_seq_++;
            entries_.push_back(entry);
            ++part_counts_[part];
        }
        *out_handle = h;
        return KILN_OK;
    }

    // A modal field can be drawn from any part. Its named field-state calls must
    // remain captured until this particular pass leaves, including self-removal.
    bool ensure_dialog(KilnHandle handle) {
        constexpr uint32_t part = KILN_UI_NATIVE_PART_TEXT_DIALOG;
        std::lock_guard hooks(hook_mu_);
        std::unique_lock lk(mu_);
        for (const auto& candidate : entries_) {
            if (candidate->handle != handle) continue;
            if (candidate->part == part || candidate->uses_dialog) return true;
            auto entry = candidate;
            if (!(hooked_mask_ & (1u << part))) {
                lk.unlock();
                if (!backend_.hook_part(part)) return false;
                lk.lock();
                hooked_mask_ |= 1u << part;
            }
            ++part_counts_[part];
            if (!entry->active.load()) {
                // We are inside dispatch, so teardown is deferred until after unwind.
                decrement_part_locked(part, pending_unhooks_);
                return false;
            }
            entry->uses_dialog = true;
            return true;
        }
        return false;
    }

    void maybe_unhook_part(uint32_t part) {
        std::lock_guard hook_lk(hook_mu_);
        bool do_unhook = false;
        {
            std::lock_guard lk(mu_);
            if (dispatch_depth_ == 0 && part_counts_[part] == 0 && (hooked_mask_ & (1u << part)) != 0) {
                hooked_mask_ &= ~(1u << part);
                do_unhook = true;
            }
        }
        if (do_unhook) backend_.unhook_part(part);
    }

    void decrement_part_locked(uint32_t part, std::vector<uint32_t>& unhook_now) {
        if (part_counts_[part] > 0) --part_counts_[part];
        if (part_counts_[part] == 0 && (hooked_mask_ & (1u << part)) != 0) {
            if (dispatch_depth_ == 0) {
                unhook_now.push_back(part);
            } else if (std::find(pending_unhooks_.begin(), pending_unhooks_.end(), part) == pending_unhooks_.end()) {
                pending_unhooks_.push_back(part);
            }
        }
    }

    KilnResult remove_handle(KilnHandle handle, int want_list) {
        std::shared_ptr<Entry> removed;
        std::vector<uint32_t> unhook_now;
        {
            std::lock_guard lk(mu_);
            for (auto it = entries_.begin(); it != entries_.end(); ++it) {
                if ((*it)->handle != handle) continue;
                if (want_list >= 0 && ((*it)->is_list ? 1 : 0) != want_list) return KILN_ERR_INVALID_ARGUMENT;
                (*it)->active.store(false, std::memory_order_release);
                decrement_part_locked((*it)->part, unhook_now);
                if ((*it)->uses_dialog) decrement_part_locked(KILN_UI_NATIVE_PART_TEXT_DIALOG, unhook_now);
                removed = std::move(*it);
                entries_.erase(it);
                break;
            }
        }
        for (uint32_t p : unhook_now) maybe_unhook_part(p);
        return removed ? KILN_OK : KILN_ERR_NOT_FOUND;
    }

    KilnResult pop_scope(ActivePass* p, ScopeKind kind) {
        if (p->depth == 0 || p->stack[p->depth - 1].kind != kind) return KILN_UI_NATIVE_ERR_NESTING;
        const ScopeRef ref = p->stack[--p->depth];
        close_scope(ref, p);
        return KILN_OK;
    }

    void close_scope(const ScopeRef& ref, ActivePass* p) {
        switch (ref.kind) {
            case ScopeKind::Layer:
                backend_.end_layer(scratch_.layers[ref.slot].data(), scratch_.roots[ref.slot].data());
                if (p->layer_used > p->layer_base) --p->layer_used;
                break;
            case ScopeKind::Box:
                backend_.end_box(scratch_.boxes[ref.slot].data());
                if (p->box_used > p->box_base) --p->box_used;
                break;
            case ScopeKind::Scroll:
                backend_.end_scroll(scratch_.scrolls[ref.slot].data());
                if (p->scroll_used > p->scroll_base) --p->scroll_used;
                break;
            case ScopeKind::DrawOrder:
                backend_.pop_draw_order(scratch_.orders[ref.slot].data());
                if (p->order_used > p->order_base) --p->order_used;
                break;
        }
    }

    void run_one(const std::shared_ptr<Entry>& entry, const std::shared_ptr<const RecordedList>& cmds,
                 const FrameInfo& frame) {
        ActivePass pass{};
        pass.core = this;
        pass.prev = tls_active();
        pass.owner = entry->owner;
        pass.handle = entry->handle;
        if (pass.prev) {
            pass.layer_base = pass.layer_used = pass.prev->layer_used;
            pass.box_base = pass.box_used = pass.prev->box_used;
            pass.scroll_base = pass.scroll_used = pass.prev->scroll_used;
            pass.order_base = pass.order_used = pass.prev->order_used;
        }

        // Even a full list may contain the game's live hints. Never overwrite its entries.
        pass.hints_guarded = backend_.hint_count_read(pass.hints_before) && pass.hints_before <= kHintCapacity;
        tls_active() = &pass;
        in_pass_count_.fetch_add(1, std::memory_order_acq_rel);

        const uint64_t t0 = backend_.now_ns();
        bool ok = true;
        if (entry->is_list) {
            replay_list(cmds);
            const uint64_t dt = backend_.now_ns() - t0;
            list_replays_.fetch_add(1, std::memory_order_relaxed);
            list_ns_total_.fetch_add(dt, std::memory_order_relaxed);
        } else {
            KilnUiNativePass info{};
            info.size = sizeof(info);
            info.part = entry->part;
            info.phase = entry->phase;
            info.flags = frame.flags;
            info.frame = frame.frame;
            info.handle = entry->handle;
            info.canvas_width = frame.canvas_width;
            info.canvas_height = frame.canvas_height;
            info.pixels_per_unit = frame.pixels_per_unit;
            ok = backend_.invoke_guarded(entry->fn, &info, entry->user);
            const uint64_t dt = backend_.now_ns() - t0;
            callback_runs_.fetch_add(1, std::memory_order_relaxed);
            callback_ns_total_.fetch_add(dt, std::memory_order_relaxed);
        }

        // Clean-up: the game's own frame ALWAYS wins.
        // 1. Unwind every unclosed scope in LIFO order.
        if (pass.depth > 0) {
            const size_t leaked = pass.depth;
            while (pass.depth > 0) {
                const ScopeRef ref = pass.stack[--pass.depth];
                close_scope(ref, &pass);
            }
            auto_closed_.fetch_add(static_cast<uint64_t>(leaked), std::memory_order_relaxed);
            if (!entry->leak_logged.exchange(true, std::memory_order_relaxed)) {
                char msg[192];
                std::snprintf(msg, sizeof(msg),
                              "ui.native: auto-closed %zu unclosed widget/layer/scroll/order scope(s) for handle %llu "
                              "(owner %llu)",
                              leaked, static_cast<unsigned long long>(entry->handle),
                              static_cast<unsigned long long>(entry->owner));
                backend_.log(KILN_LOG_WARN, msg);
            }
        }

        // 2. Restore UI owner key-hint count so mod widgets never fill the 16-entry SmallDynamicArray.
        if (pass.hints_guarded) restore_hints(pass.hints_before);

        // 3. If the callback faulted or its owner retired mid-pass while holding text input, release keyboard focus.
        const bool retired_now = !entry->active.load(std::memory_order_acquire) || owner_is_retired(entry->owner);
        if (pass.touched_text_field && (!ok || retired_now)) {
            (void)backend_.release_text_input();
        }

        backend_.forget_edit();

        // 4. Disable a faulting callback so the game's own frame keeps running smoothly.
        if (!ok) {
            faults_.fetch_add(1, std::memory_order_relaxed);
            entry->disabled.store(true, std::memory_order_release);
            char msg[192];
            std::snprintf(msg, sizeof(msg),
                          "ui.native: callback faulted and was disabled (handle %llu, owner %llu, part %u)",
                          static_cast<unsigned long long>(entry->handle),
                          static_cast<unsigned long long>(entry->owner), entry->part);
            backend_.log(KILN_LOG_ERROR, msg);
        }

        in_pass_count_.fetch_sub(1, std::memory_order_release);
        tls_active() = pass.prev;
    }

    void replay_list(const std::shared_ptr<const RecordedList>& cmds) {
        if (!cmds) return;
        for (const OwnedCmd& oc : cmds->cmds) {
            const KilnUiNativeCmd& c = oc.raw;
            const KilnStr txt{oc.text.empty() ? nullptr : oc.text.data(), oc.text.size()};
            switch (c.kind) {
                case KILN_UI_NATIVE_CMD_BEGIN_LAYER:
                    (void)begin_layer(txt, c.sub_layer, c.flags);
                    break;
                case KILN_UI_NATIVE_CMD_END_LAYER:
                    (void)end_layer();
                    break;
                case KILN_UI_NATIVE_CMD_BEGIN_BOX:
                    (void)begin_box(c.x, c.y, c.width, c.height, c.key, nullptr);
                    break;
                case KILN_UI_NATIVE_CMD_END_BOX:
                    (void)end_box();
                    break;
                case KILN_UI_NATIVE_CMD_RECT:
                    (void)draw_rect(c.x, c.y, c.width, c.height, c.rgba, c.brightness);
                    break;
                case KILN_UI_NATIVE_CMD_FANCY_BOX:
                    (void)draw_fancy_box(c.x, c.y, c.width, c.height, c.style, c.brightness);
                    break;
                case KILN_UI_NATIVE_CMD_NINE_SLICE:
                    (void)draw_nine_slice(c.x, c.y, c.width, c.height, &c.image_ref, c.borders, c.rgba, c.brightness);
                    break;
                case KILN_UI_NATIVE_CMD_TEXT: {
                    KilnUiNativeTextStyle st{};
                    st.size = sizeof(st);
                    st.rgba = c.rgba;
                    st.alpha = c.brightness;
                    st.align = c.style;
                    st.variant = c.flags;
                    st.flags = c.image_id;
                    (void)draw_text(c.x, c.y, c.width, c.height, txt, &st);
                    break;
                }
                case KILN_UI_NATIVE_CMD_PICTURE:
                    (void)draw_picture(c.x, c.y, c.width, c.height, c.key, c.rgba, c.brightness);
                    break;
                case KILN_UI_NATIVE_CMD_IMAGE:
                    (void)draw_image(c.x, c.y, c.width, c.height, c.image_id, c.rgba, c.brightness);
                    break;
                case KILN_UI_NATIVE_CMD_IMAGE_REF: {
                    const bool has_uv =
                        (c.borders[0] != 0.0f || c.borders[1] != 0.0f || c.borders[2] != 0.0f || c.borders[3] != 0.0f);
                    (void)draw_image_ref(c.x, c.y, c.width, c.height, &c.image_ref, has_uv ? c.borders : nullptr,
                                         c.rgba, c.brightness);
                    break;
                }
                case KILN_UI_NATIVE_CMD_PUSH_DRAW_ORDER: {
                    KilnUiNativeDrawOrder ord{};
                    ord.size = sizeof(ord);
                    ord.mode = c.style;
                    ord.draw_key = c.draw_key;
                    ord.sub_layer = c.sub_layer;
                    ord.window_id = static_cast<uint32_t>(c.key);
                    ord.target_layer = txt;
                    (void)push_draw_order(&ord);
                    break;
                }
                case KILN_UI_NATIVE_CMD_POP_DRAW_ORDER:
                    (void)pop_draw_order();
                    break;
                case KILN_UI_NATIVE_CMD_KEY_HINT:
                    (void)draw_key_hint(c.style, c.flags, txt, c.sub_layer);
                    break;
                default:
                    break;
            }
        }
    }

    Backend& backend_;
    PassScratch scratch_{};
    mutable std::mutex hook_mu_;
    mutable std::mutex mu_;
    std::vector<std::shared_ptr<Entry>> entries_;
    std::unordered_set<KilnOwner> retired_owners_;
    uint32_t part_counts_[KILN_UI_NATIVE_PART_COUNT + 1]{};
    uint32_t hooked_mask_ = 0;
    uint32_t dispatch_depth_ = 0;
    std::vector<uint32_t> pending_unhooks_;
    KilnHandle next_handle_ = 1;
    uint64_t next_seq_ = 1;

    std::mutex thread_mu_;
    std::thread::id ui_thread_id_{};
    std::atomic<bool> ui_thread_known_{false};
    std::atomic<uint32_t> in_pass_count_{0};

    std::atomic<uint64_t> callback_runs_{0};
    std::atomic<uint64_t> list_replays_{0};
    std::atomic<uint64_t> callback_ns_total_{0};
    std::atomic<uint64_t> list_ns_total_{0};
    std::atomic<uint64_t> faults_{0};
    std::atomic<uint64_t> auto_closed_{0};
    std::atomic<uint64_t> hints_restored_{0};
};

}  // namespace kui::native_pass
