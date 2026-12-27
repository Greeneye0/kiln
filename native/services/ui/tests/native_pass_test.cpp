// SPDX-License-Identifier: MIT
// Host tests and microbenchmark for kiln.ui.native (native_pass_core.h): zero cost when unused,
// phase and multi-owner ordering, all widgets, thrown exceptions, unclosed widgets/layers/scrolls/draw-orders,
// 17-hint SmallDynamicArray overflow protection, owner retirement inside a callback, wrong-thread refusal,
// recorded-list native replay, TSan concurrent update/retire stress, and callback vs recorded-list timing.
#include <atomic>
#include <cassert>
#include <cmath>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <limits>
#include <mutex>
#include <stdexcept>
#include <string>
#include <thread>
#include <vector>

#include "native_pass_core.h"
#include "native_bundle.h"

#define CHECK(expr)                                                               \
    do {                                                                          \
        if (!(expr)) {                                                            \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #expr);  \
            std::exit(1);                                                         \
        }                                                                         \
    } while (0)

namespace {

using namespace kui::native_pass;

struct FakeBackend final : Backend {
    bool is_available = true;
    int hook_calls = 0;
    int unhook_calls = 0;
    uint32_t hooked_mask = 0;
    uint32_t fail_hook_part = 0;

    uint8_t hint_count = 0;
    int hint_reads = 0;
    int hint_writes = 0;
    int hint_overflows = 0;

    int open_layers = 0;
    int open_boxes = 0;
    int open_scrolls = 0;
    int open_orders = 0;
    int text_releases = 0;
    int draw_ops = 0;
    int logs = 0;
    std::string last_edit_text;
    std::vector<std::string> trace;
    bool record_trace = true;
    bool simulate_slider_hint = false;

    void emit(std::string s) {
        if (record_trace) trace.push_back(std::move(s));
    }

    bool available(std::string& reason_out) const override {
        if (!is_available) {
            reason_out = "not a client";
            return false;
        }
        reason_out.clear();
        return true;
    }

    bool hook_part(uint32_t part) override {
        ++hook_calls;
        if (part == fail_hook_part) return false;
        hooked_mask |= (1u << part);
        return true;
    }

    void unhook_part(uint32_t part) override {
        ++unhook_calls;
        hooked_mask &= ~(1u << part);
    }

    void log(int, const char*) override { ++logs; }

    bool hint_count_read(uint8_t& out) override {
        ++hint_reads;
        out = hint_count;
        return true;
    }

    bool hint_count_write(uint8_t value) override {
        ++hint_writes;
        hint_count = value;
        return true;
    }

    bool begin_layer(void*, void*, std::string_view name, uint8_t, uint32_t order) override {
        ++open_layers;
        emit("begin_layer:" + std::string(name) + ":" + std::to_string(order));
        return true;
    }
    void end_layer(void*, void*) override {
        CHECK(open_layers > 0);
        --open_layers;
        emit("end_layer");
    }

    bool begin_box(void*, float x, float y, float w, float h, uint64_t, float out_rect[4]) override {
        ++open_boxes;
        if (out_rect) {
            out_rect[0] = x;
            out_rect[1] = y;
            out_rect[2] = w;
            out_rect[3] = h;
        }
        emit("begin_box");
        return true;
    }
    void end_box(void*) override {
        CHECK(open_boxes > 0);
        --open_boxes;
        emit("end_box");
    }

    bool begin_scroll(void* buf, uint64_t, float, float, float, float, float, float* in_out_offset) override {
        ++open_scrolls;
        if (in_out_offset) *in_out_offset += 12.5f;
        std::memcpy(buf, &in_out_offset, sizeof(in_out_offset));
        emit("begin_scroll");
        return true;
    }
    void end_scroll(void* buf) override {
        CHECK(open_scrolls > 0);
        --open_scrolls;
        float* off = nullptr;
        std::memcpy(&off, buf, sizeof(off));
        if (off) *off += 1; // only owned scratch remains writable after begin
        emit("end_scroll");
    }

    bool push_draw_order(void*, const KilnUiNativeDrawOrder& ord) override {
        ++open_orders;
        emit("push_order:" + std::to_string(ord.mode));
        return true;
    }
    void pop_draw_order(void*) override {
        CHECK(open_orders > 0);
        --open_orders;
        emit("pop_order");
    }

    KilnResult draw_rect(float, float, float, float, uint32_t, float) override {
        ++draw_ops;
        emit("rect");
        return KILN_OK;
    }
    KilnResult draw_fancy_box(float, float, float, float, uint32_t, float) override {
        ++draw_ops;
        emit("fancy_box");
        return KILN_OK;
    }
    KilnResult draw_nine_slice(float, float, float, float, const KilnUiNativeImageRef&, const float[4], uint32_t,
                               float) override {
        ++draw_ops;
        emit("nine_slice");
        return KILN_OK;
    }
    uint32_t last_style = 0;
    KilnResult measure_text(std::string_view text, float width, const KilnUiNativeTextStyle& style,
                            float out[2]) override {
        CHECK(text == "Hello" && width == 35 && style.flags == 17 && style.align == KILN_UI_NATIVE_ALIGN_CENTER);
        out[0] = 30;
        out[1] = 40;
        return KILN_OK;
    }
    KilnResult read_bundle(uint32_t kind, std::string_view path, KilnUiNativeBundleValue& out) override {
        if (kind != KILN_UI_NATIVE_STYLE || path != "namedStyles.defaultStyle") return KILN_ERR_UNAVAILABLE;
        out.style = 17;
        return KILN_OK;
    }
    KilnResult draw_text(float, float, float, float, std::string_view text, const KilnUiNativeTextStyle& style) override {
        last_style = style.flags;
        ++draw_ops;
        emit("text:" + std::string(text));
        return KILN_OK;
    }
    KilnResult draw_image(float, float, float, float, uint32_t image_id, uint32_t, float) override {
        ++draw_ops;
        emit("image:" + std::to_string(image_id));
        return KILN_OK;
    }
    KilnResult draw_picture(KilnOwner owner, KilnHandle picture, float, float, float, float, uint32_t, float) override {
        return owner && picture == 123 ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    }
    KilnResult draw_image_ref(float, float, float, float, const KilnUiNativeImageRef&, const float*, uint32_t,
                              float) override {
        ++draw_ops;
        emit("image_ref");
        return KILN_OK;
    }
    KilnResult resolve_image(const KilnUiNativeImageRef& ref, uint32_t& out_image_id) override {
        out_image_id = static_cast<uint32_t>(ref.bytes[0]) + 100u;
        return KILN_OK;
    }
    KilnResult draw_button(float, float, float, float, std::string_view label, uint32_t, uint8_t& clicked) override {
        ++draw_ops;
        clicked = 1;
        emit("button:" + std::string(label));
        return KILN_OK;
    }
    KilnResult draw_slider(float, float, float, float, std::string_view label, float, float, float& val, int32_t& st,
                           uint32_t, uint8_t& changed) override {
        ++draw_ops;
        val += 1.0f;
        st = 2;
        changed = 1;
        if (simulate_slider_hint) {
            if (hint_count >= 16) ++hint_overflows;
            else ++hint_count;
        }
        emit("slider:" + std::string(label));
        return KILN_OK;
    }
    KilnResult draw_toggle(float, float, float, float, std::string_view label, std::string_view, std::string_view,
                           uint8_t& val, uint32_t, uint8_t& changed) override {
        ++draw_ops;
        val = val ? 0u : 1u;
        changed = 1;
        if (simulate_slider_hint && hint_count < 16) ++hint_count;
        emit("toggle:" + std::string(label));
        return KILN_OK;
    }
    KilnResult draw_text_field(const KilnUiNativeTextField&, char* buf, size_t cap, size_t& len,
                               uint32_t& out_event) override {
        ++draw_ops;
        static constexpr char kTyped[] = "iron";
        const size_t n = std::min(sizeof(kTyped) - 1, cap - 1);
        std::memcpy(buf, kTyped, n);
        buf[n] = '\0';
        len = n;
        out_event = KILN_UI_NATIVE_TEXT_CONFIRMED;
        emit("text_field");
        return KILN_OK;
    }
    KilnResult set_text_field_value(std::string_view text) override {
        last_edit_text.assign(text);
        emit("set_text:" + std::string(text));
        return KILN_OK;
    }
    KilnResult release_text_input() override {
        ++text_releases;
        emit("release_text_input");
        return KILN_OK;
    }
    KilnResult draw_key_hint(uint32_t, uint32_t, std::string_view label, uint8_t divider) override {
        ++draw_ops;
        if (hint_count >= 16) {
            ++hint_overflows;
            return KILN_ERR_INTERNAL;
        }
        ++hint_count;
        emit(std::string(divider ? "hint_div:" : "hint:") + std::string(label));
        return KILN_OK;
    }
};

KilnStr ks(const char* s) { return KilnStr{s, std::strlen(s)}; }

// ---- Test 1: Zero cost when unused (written FIRST per gg-common.md rule 12) ----
void test_zero_cost_when_unused() {
    FakeBackend b;
    Core c(b);

    KilnUiNativeStatus st{};
    st.size = sizeof(st);
    CHECK(c.status(&st) == KILN_OK);
    CHECK((st.flags & KILN_UI_NATIVE_STATUS_AVAILABLE) != 0);
    CHECK((st.flags & KILN_UI_NATIVE_STATUS_HOOKED) == 0);
    CHECK(st.active_passes == 0 && st.active_lists == 0 && st.hooked_parts == 0);
    CHECK(b.hook_calls == 0 && b.unhook_calls == 0 && b.hint_reads == 0 && b.hint_writes == 0 && b.draw_ops == 0);

    // Subscribe on PLAY hooks ONLY PLAY; unsubscribe returns to zero hooks.
    KilnHandle h = 0;
    auto noop = [](const KilnUiNativePass*, void*) {};
    CHECK(c.subscribe(1, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, noop, nullptr, nullptr, &h) == KILN_OK);
    CHECK(b.hook_calls == 1 && b.hooked_mask == (1u << KILN_UI_NATIVE_PART_PLAY));
    CHECK(c.unsubscribe(h) == KILN_OK);
    CHECK(b.unhook_calls == 1 && b.hooked_mask == 0);

    CHECK(c.status(&st) == KILN_OK);
    CHECK((st.flags & KILN_UI_NATIVE_STATUS_HOOKED) == 0 && st.active_passes == 0);
    std::printf("PASS test_zero_cost_when_unused\n");
}

// ---- Test 2: Ordering (before/after + two owners + read-back list_passes) ----
void test_ordering_and_two_owners() {
    FakeBackend b;
    Core c(b);

    struct Tag {
        std::vector<std::string>* log;
        const char* name;
    };
    std::vector<std::string> order_log;
    Tag t1{&order_log, "owner1_before_late"};
    Tag t2{&order_log, "owner2_before_early"};
    Tag t3{&order_log, "owner1_after_tieA"};
    Tag t4{&order_log, "owner2_after_tieB"};
    auto fn = [](const KilnUiNativePass*, void* u) {
        auto* t = static_cast<Tag*>(u);
        t->log->push_back(t->name);
    };

    KilnHandle h1 = 0, h2 = 0, h3 = 0, h4 = 0;
    CHECK(c.subscribe(10, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_BEFORE, 5, fn, &t1, nullptr, &h1) == KILN_OK);
    CHECK(c.subscribe(20, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_BEFORE, -2, fn, &t2, nullptr, &h2) == KILN_OK);
    CHECK(c.subscribe(10, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, fn, &t3, nullptr, &h3) == KILN_OK);
    CHECK(c.subscribe(20, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, fn, &t4, nullptr, &h4) == KILN_OK);
    CHECK(b.hook_calls == 1);  // only hooked PLAY once for all four passes

    FrameInfo fi{};
    fi.frame = 1;
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_BEFORE, fi);
    order_log.push_back("GAME_CONTENT");
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, fi);

    CHECK((order_log == std::vector<std::string>{"owner2_before_early", "owner1_before_late", "GAME_CONTENT",
                                                 "owner1_after_tieA", "owner2_after_tieB"}));

    // Read-back: every do has a get.
    KilnUiNativePassInfo small[2]{};
    uint32_t total = 0;
    CHECK(c.list_passes(0, small, 2, &total) == KILN_ERR_BUFFER_TOO_SMALL && total == 4);
    KilnUiNativePassInfo all[4]{};
    CHECK(c.list_passes(0, all, 4, &total) == KILN_OK && total == 4);
    KilnUiNativePassInfo only10[4]{};
    CHECK(c.list_passes(10, only10, 4, &total) == KILN_OK && total == 2);
    CHECK(only10[0].owner == 10 && only10[1].owner == 10);

    CHECK(c.unsubscribe(h1) == KILN_OK);
    CHECK(c.unsubscribe(h2) == KILN_OK);
    CHECK(b.unhook_calls == 0);  // still active passes on PLAY
    CHECK(c.unsubscribe(h3) == KILN_OK);
    CHECK(c.unsubscribe(h4) == KILN_OK);
    CHECK(b.unhook_calls == 1 && b.hooked_mask == 0);
    std::printf("PASS test_ordering_and_two_owners\n");
}

// ---- Test 3: All widgets inside a callback ----
// Fake reflection with a nested style, a base class, two malformed fields and a reference.
void test_bundle() {
    struct Type {
        const char* name;
        uint32_t size;
        uint8_t kind;
        std::vector<KilnTypeField> fields;
        const KilnType* base = nullptr;
        const KilnType* token() const { return reinterpret_cast<const KilnType*>(this); }
    };
    static const Type scalar{"keen::float32", 4, KILN_TYPE_F32, {}};
    static const Type color{"keen::Color", 4, KILN_TYPE_TYPEDEF, {}};
    static const Type tint{"keen::UiColor", 8, KILN_TYPE_STRUCT, {{ks("value"), color.token(), 0}}};
    static const Type style{"keen::UiCharacterStyle", 16, KILN_TYPE_STRUCT, {{ks("color"), tint.token(), 4}}};
    static const Type vec{"keen::float2", 8, KILN_TYPE_STRUCT, {}};
    static const Type ref{"keen::UiImageReference", 16, KILN_TYPE_TYPEDEF, {}, style.token()};
    static const Type base{"base", 4, KILN_TYPE_STRUCT, {{ks("left"), scalar.token(), 0}}};
    static const Type root{"keen::FbUiBundle", 48, KILN_TYPE_STRUCT,
        {{ks("label"), style.token(), 4}, {ks("tile"), vec.token(), 20}, {ks("icon"), ref.token(), 28},
         {ks("over"), scalar.token(), UINT64_MAX}, {ks("short"), style.token(), 40}}, base.token()};
    KilnTypesApi tp{};
    tp.type_by_name = [](KilnStr name) { return sv(name) == root.name ? root.token() : nullptr; };
    tp.type_info = [](const KilnType* token, KilnTypeInfo* info) -> KilnResult {
        const auto& t = *reinterpret_cast<const Type*>(token);
        info->qualified_name = ks(t.name);
        info->type_size = t.size;
        info->kind = t.kind;
        info->inner = t.base;
        info->field_count = static_cast<uint32_t>(t.fields.size());
        return KILN_OK;
    };
    tp.type_field = [](const KilnType* token, uint32_t i, KilnTypeField* f) -> KilnResult {
        *f = reinterpret_cast<const Type*>(token)->fields.at(i);
        return KILN_OK;
    };
    BundleFields fields;
    uint8_t bytes[48]{};
    const uint32_t paint = 0x88442211;
    const float tile[] = {51.0f, 19.5f};
    std::memcpy(bytes + 8, &paint, 4);
    std::memcpy(bytes + 20, tile, 8);
    bytes[28] = 37;
    KilnUiNativeBundleValue v{};
    auto read = [&](uint32_t kind, const char* name) {
        return fields.read(tp, reinterpret_cast<uintptr_t>(bytes), kind, name, v, [&](uintptr_t at, auto& value) {
            std::memcpy(&value, reinterpret_cast<const void*>(at), sizeof value);
            return true;
        });
    };
    uint32_t at = 0;
    CHECK(!fields.style_offset(UINT32_MAX, at));
    CHECK(read(KILN_UI_NATIVE_STYLE, "label") && v.rgba == paint && fields.style_offset(v.style, at) && at == 4);
    const auto id = v.style;
    bytes[8] = 0x23;
    CHECK(read(KILN_UI_NATIVE_STYLE, "label") && v.style == id && v.rgba == 0x88442223);
    CHECK(read(KILN_UI_NATIVE_COLOR, "label.color") && v.rgba == 0x88442223 && !fields.style_offset(2, at));
    CHECK(read(KILN_UI_NATIVE_IMAGE, "icon") && v.image.bytes[0] == 37);
    CHECK(read(KILN_UI_NATIVE_METRIC, "left") && v.x == 0);
    CHECK(read(KILN_UI_NATIVE_SIZE, "tile") && v.x == 51 && v.y == 19.5f);
    const float nan = std::numeric_limits<float>::quiet_NaN();
    std::memcpy(bytes + 20, &nan, 4);
    CHECK(!read(KILN_UI_NATIVE_SIZE, "tile"));
    CHECK(!read(KILN_UI_NATIVE_SIZE, "label.color"));
    CHECK(!read(KILN_UI_NATIVE_COLOR, "icon.color"));
    CHECK(!read(KILN_UI_NATIVE_COLOR, "label..color"));
    CHECK(!read(KILN_UI_NATIVE_METRIC, "over"));
    CHECK(!read(KILN_UI_NATIVE_STYLE, "short"));
    std::puts("PASS test_bundle");
}

void test_all_widgets() {
    FakeBackend b;
    Core c(b);

    struct Ctx {
        Core* c;
        bool ran = false;
    } ctx{&c};

    KilnHandle h = 0;
    auto fn = [](const KilnUiNativePass* pass, void* u) {
        auto* ctx = static_cast<Ctx*>(u);
        Core& c = *ctx->c;
        CHECK(pass->part == KILN_UI_NATIVE_PART_PLAY && pass->phase == KILN_UI_NATIVE_AFTER);
        CHECK(c.begin_layer(ks("myPanel"), 1, 0x16) == KILN_OK);
        float rect[4]{};
        CHECK(c.begin_box(10, 20, 400, 300, 42, rect) == KILN_OK);
        CHECK(rect[0] == 10 && rect[1] == 20 && rect[2] == 400 && rect[3] == 300);
        CHECK(c.draw_rect(0, 0, 100, 50, 0x80000000u, 1.0f) == KILN_OK);
        CHECK(c.draw_fancy_box(0, 0, 400, 300, 8, 1.0f) == KILN_OK);

        KilnUiNativeImageRef ref{{7, 1, 2, 3}};
        float borders[4] = {8, 8, 8, 8};
        CHECK(c.draw_nine_slice(0, 0, 200, 80, &ref, borders, 0xffffffffu, 1.0f) == KILN_OK);
        uint32_t img_id = 0;
        CHECK(c.resolve_image(&ref, &img_id) == KILN_OK && img_id == 107u);
        CHECK(c.draw_image(0, 0, 32, 32, img_id, 0xffffffffu, 1.0f) == KILN_OK);
        float uv[4] = {0.0f, 0.0f, 0.5f, 0.5f};
        CHECK(c.draw_image_ref(0, 0, 32, 32, &ref, uv, 0xffffffffu, 1.0f) == KILN_OK);
        CHECK(c.draw_picture(0, 0, 32, 32, 123, 0xffffffffu, 1.0f) == KILN_OK);

        KilnUiNativeTextStyle ts{sizeof(ts), 0xffffffffu, 1.0f, KILN_UI_NATIVE_ALIGN_CENTER, 0, 0};
        KilnUiNativeBundleValue v{};
        CHECK(c.read_bundle(KILN_UI_NATIVE_STYLE, ks("namedStyles.defaultStyle"), &v) == KILN_OK && v.style == 17);
        ts.flags = v.style;
        float size[2]{};
        CHECK(c.measure_text(ks("Hello"), 35, &ts, size) == KILN_OK && size[0] == 30 && size[1] == 40);
        CHECK(c.measure_text({}, 35, &ts, size) == KILN_OK && size[0] == 0 && size[1] == 0);
        CHECK(c.measure_text(ks("Hello"), -1, &ts, size) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(c.measure_text(ks("Hello"), 35, &ts, nullptr) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(c.draw_text(10, 10, 200, 30, ks("Hello"), &ts) == KILN_OK);

        uint8_t clicked = 0;
        CHECK(c.draw_button(10, 50, 140, 40, ks("Close"), 0, &clicked) == KILN_OK && clicked == 1);

        float sv = 5.0f;
        int32_t sst = 0;
        uint8_t changed = 0;
        CHECK(c.draw_slider(10, 100, 300, 40, ks("Radius"), 1.0f, 20.0f, &sv, &sst, 0, &changed) == KILN_OK);
        CHECK(changed == 1 && sv == 6.0f && sst == 2);

        uint8_t tv = 0;
        changed = 0;
        CHECK(c.draw_toggle(10, 150, 300, 40, ks("Enabled"), ks("Off"), ks("On"), &tv, 0, &changed) == KILN_OK);
        CHECK(changed == 1 && tv == 1);

        // Text field with keyboard handling (confirmed triggers automatic release_text_input).
        KilnUiNativeTextField tf{};
        tf.size = sizeof(tf);
        tf.title = ks("Search");
        tf.width = 400.0f;
        char buf[64] = "ir";
        size_t len = 2;
        uint32_t ev = 0;
        CHECK(c.draw_text_field(&tf, buf, sizeof(buf), &len, &ev) == KILN_OK);
        CHECK(ev == KILN_UI_NATIVE_TEXT_CONFIRMED && std::string_view(buf, len) == "iron");
        CHECK(c.set_text_field_value(ks("iron ore")) == KILN_OK);

        // Scroll area
        float scroll_off = 0.0f;
        CHECK(c.begin_scroll(0x1234, 0, 0, 300, 150, 40.0f, &scroll_off) == KILN_OK);
        CHECK(c.end_scroll() == KILN_OK);
        CHECK(scroll_off == 12.5f);

        // Draw order (sub-layer, explicit key, under named layer)
        KilnUiNativeDrawOrder ord{};
        ord.size = sizeof(ord);
        ord.mode = KILN_UI_NATIVE_ORDER_UNDER_LAYER;
        ord.target_layer = ks("minimapHudLayer");
        CHECK(c.push_draw_order(&ord) == KILN_OK);
        CHECK(c.pop_draw_order() == KILN_OK);

        CHECK(c.draw_key_hint('F', 0, ks("Find"), 1) == KILN_OK);

        // Invalid arguments refused
        CHECK(c.draw_rect(0, 0, -5, 10, 0, 1.0f) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(c.draw_rect(std::numeric_limits<float>::quiet_NaN(), 0, 10, 10, 0, 1.0f) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(c.draw_slider(0, 0, 100, 20, ks("Bad"), 10.0f, 5.0f, &sv, &sst, 0, &changed) ==
              KILN_ERR_INVALID_ARGUMENT);

        CHECK(c.end_box() == KILN_OK);
        CHECK(c.end_layer() == KILN_OK);
        ctx->ran = true;
    };

    CHECK(c.subscribe(1, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, fn, &ctx, nullptr, &h) == KILN_OK);
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(ctx.ran);
    CHECK(b.open_layers == 0 && b.open_boxes == 0 && b.open_scrolls == 0 && b.open_orders == 0);
    CHECK(b.text_releases == 1 && b.last_edit_text == "iron ore");
    CHECK(c.unsubscribe(h) == KILN_OK);
    std::printf("PASS test_all_widgets\n");
}

// ---- Test 4: Thrown exception in callback leaves game frame & other owners intact ----
void test_thrown_exception_cleanup() {
    FakeBackend b;
    b.hint_count = 3;  // game already has 3 hints
    Core c(b);

    struct State {
        Core* c;
        int owner2_runs = 0;
        int owner1_runs = 0;
    } st{&c};

    auto bad = [](const KilnUiNativePass*, void* u) {
        auto* st = static_cast<State*>(u);
        ++st->owner1_runs;
        CHECK(st->c->begin_layer(ks("badLayer"), 1, 0x16) == KILN_OK);
        CHECK(st->c->begin_box(0, 0, 100, 100, 0, nullptr) == KILN_OK);
        KilnUiNativeDrawOrder ord{sizeof(ord), KILN_UI_NATIVE_ORDER_KEY, 0x0180, 0, 0, 0, {}};
        CHECK(st->c->push_draw_order(&ord) == KILN_OK);
        CHECK(st->c->begin_scroll(99, 0, 0, 100, 100, 20.0f, nullptr) == KILN_OK);
        CHECK(st->c->set_text_field_value(ks("wip")) == KILN_OK);
        CHECK(st->c->draw_key_hint('G', 0, ks("ModHint"), 0) == KILN_OK);
        throw std::runtime_error("mod exploded");
    };
    auto good = [](const KilnUiNativePass*, void* u) {
        auto* st = static_cast<State*>(u);
        ++st->owner2_runs;
        CHECK(st->c->draw_rect(0, 0, 20, 20, 0xffffffffu, 1.0f) == KILN_OK);
    };

    KilnHandle h1 = 0, h2 = 0;
    CHECK(c.subscribe(10, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, bad, &st, nullptr, &h1) == KILN_OK);
    CHECK(c.subscribe(20, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 1, good, &st, nullptr, &h2) == KILN_OK);

    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(st.owner1_runs == 1 && st.owner2_runs == 1);
    CHECK(b.open_layers == 0 && b.open_boxes == 0 && b.open_scrolls == 0 && b.open_orders == 0);
    CHECK(b.hint_count == 3);  // restored to game's 3 hints
    CHECK(b.text_releases == 1);

    // Verify LIFO unwind order before owner 2 drew its rect!
    auto it = std::find(b.trace.begin(), b.trace.end(), "end_scroll");
    CHECK(it != b.trace.end());
    CHECK(it + 4 < b.trace.end());
    CHECK(*(it + 0) == "end_scroll");
    CHECK(*(it + 1) == "pop_order");
    CHECK(*(it + 2) == "end_box");
    CHECK(*(it + 3) == "end_layer");
    CHECK(*(it + 4) == "release_text_input");

    // Second frame: faulting pass is disabled, good owner keeps running.
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(st.owner1_runs == 1 && st.owner2_runs == 2);

    KilnUiNativeStatus s{};
    s.size = sizeof(s);
    CHECK(c.status(&s) == KILN_OK && s.faults == 1 && s.auto_closed == 4 && s.hints_restored == 1);
    std::printf("PASS test_thrown_exception_cleanup\n");
}

// ---- Test 5: Callback that never closes its box/layer/scroll/order ----
void test_unclosed_box_auto_closed() {
    FakeBackend b;
    Core c(b);
    KilnHandle h = 0;
    auto leaky = [](const KilnUiNativePass*, void* u) {
        auto* c = static_cast<Core*>(u);
        CHECK(c->begin_layer(ks("leak"), 1, 0x16) == KILN_OK);
        CHECK(c->begin_box(0, 0, 200, 100, 1, nullptr) == KILN_OK);
        CHECK(c->begin_box(10, 10, 50, 50, 2, nullptr) == KILN_OK);
        // intentionally never calls end_box or end_layer
    };
    CHECK(c.subscribe(5, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, leaky, &c, nullptr, &h) == KILN_OK);
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(b.open_layers == 0 && b.open_boxes == 0);
    KilnUiNativeStatus s{};
    s.size = sizeof(s);
    CHECK(c.status(&s) == KILN_OK && s.auto_closed == 3 && s.faults == 0);
    // Log warning emitted only once even across multiple frames.
    const int logs_after_first = b.logs;
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(b.logs == logs_after_first && b.open_layers == 0 && b.open_boxes == 0);
    std::printf("PASS test_unclosed_box_auto_closed\n");
}

// ---- Test 6: 17 hints (SmallDynamicArray capacity 16 guard + restore with a nearly full game list) ----
void test_seventeen_hints() {
    FakeBackend b;
    b.hint_count = 2;  // game has 2 hints already
    b.simulate_slider_hint = true;
    Core c(b);

    struct State {
        Core* c;
        int ok_count = 0;
        int full_count = 0;
    } st{&c};

    auto fn = [](const KilnUiNativePass*, void* u) {
        auto* st = static_cast<State*>(u);
        for (int i = 0; i < 17; ++i) {
            const KilnResult rc = st->c->draw_key_hint('A' + (i % 26), 0, ks("ModHint"), 0);
            if (rc == KILN_OK) ++st->ok_count;
            else if (rc == KILN_UI_NATIVE_ERR_HINTS_FULL) ++st->full_count;
            else CHECK(false);
        }
    };

    KilnHandle h = 0;
    CHECK(c.subscribe(9, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, fn, &st, nullptr, &h) == KILN_OK);
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});

    // 2 pre-existing + 14 allowed = 16 max; remaining 3 refused with KILN_UI_NATIVE_ERR_HINTS_FULL; zero game overflow!
    CHECK(st.ok_count == 14 && st.full_count == 3);
    CHECK(b.hint_overflows == 0);
    CHECK(b.hint_count == 2);  // game's original 2 hints preserved, mod's 14 removed!

    // A crowded bar still belongs to the game.
    b.hint_count = 10;
    st.ok_count = st.full_count = 0;
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(st.ok_count == 6 && st.full_count == 11);
    CHECK(b.hint_overflows == 0);
    CHECK(b.hint_count == 10);

    // Even when slider/toggle widgets implicitly add hints (like game's settings rows), they are cleaned up!
    CHECK(c.unsubscribe(h) == KILN_OK);
    b.hint_count = 1;
    auto sliders = [](const KilnUiNativePass*, void* u) {
        auto* c = static_cast<Core*>(u);
        float v = 1.0f;
        int32_t s = 0;
        uint8_t ch = 0;
        for (int i = 0; i < 20; ++i)
            CHECK(c->draw_slider(0, 0, 200, 30, ks("S"), 0, 10, &v, &s, 0, &ch) == KILN_OK);
    };
    CHECK(c.subscribe(9, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, sliders, &c, nullptr, &h) == KILN_OK);
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(b.hint_count == 1 && !b.hint_overflows);
    std::printf("PASS test_seventeen_hints\n");
}

// ---- Test 7: Owner that ends inside its own callback ----
void test_owner_ends_inside_callback() {
    FakeBackend b;
    b.hint_count = 1;
    Core c(b);

    struct State {
        Core* c;
        int p1_runs = 0;
        int p2_runs = 0;
        int other_runs = 0;
        int releases = 0;
    } st{&c};

    auto on_release = [](void* u) { ++static_cast<State*>(u)->releases; };
    auto p1 = [](const KilnUiNativePass*, void* u) {
        auto* st = static_cast<State*>(u);
        ++st->p1_runs;
        CHECK(st->c->begin_layer(ks("selfRetire"), 1, 0x16) == KILN_OK);
        CHECK(st->c->begin_box(0, 0, 100, 100, 0, nullptr) == KILN_OK);
        CHECK(st->c->set_text_field_value(ks("abc")) == KILN_OK);
        CHECK(st->c->draw_key_hint('X', 0, ks("Gone"), 0) == KILN_OK);
        // Owner retires right in the middle of its own callback with open widgets & hints!
        st->c->owner_retired(77);
    };
    auto p2 = [](const KilnUiNativePass*, void* u) { ++static_cast<State*>(u)->p2_runs; };
    auto other = [](const KilnUiNativePass*, void* u) { ++static_cast<State*>(u)->other_runs; };

    KilnHandle h1 = 0, h2 = 0, h3 = 0;
    CHECK(c.subscribe(77, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 1, p1, &st, on_release, &h1) == KILN_OK);
    CHECK(c.subscribe(77, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 2, p2, &st, on_release, &h2) == KILN_OK);
    CHECK(c.subscribe(88, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 3, other, &st, nullptr, &h3) == KILN_OK);

    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(st.p1_runs == 1);
    CHECK(st.p2_runs == 0);     // second pass of retiring owner skipped!
    CHECK(st.other_runs == 1);  // other owner still ran!
    CHECK(st.releases == 2);    // both entries destroyed cleanly outside locks!
    CHECK(b.open_layers == 0 && b.open_boxes == 0);
    CHECK(b.hint_count == 1 && b.text_releases == 1);
    CHECK(b.hooked_mask == (1u << KILN_UI_NATIVE_PART_PLAY));  // owner 88 still active

    // Revoked owner cannot subscribe again.
    KilnHandle h_again = 0;
    CHECK(c.subscribe(77, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, p2, &st, nullptr, &h_again) ==
          KILN_ERR_REVOKED);

    // Now test sole owner retiring inside its own callback -> unhooks cleanly after dispatch ends!
    CHECK(c.unsubscribe(h3) == KILN_OK);
    CHECK(b.hooked_mask == 0);
    auto sole = [](const KilnUiNativePass*, void* u) { static_cast<Core*>(u)->owner_retired(99); };
    KilnHandle hs = 0;
    CHECK(c.subscribe(99, KILN_UI_NATIVE_PART_MAP, KILN_UI_NATIVE_BEFORE, 0, sole, &c, nullptr, &hs) == KILN_OK);
    CHECK(b.hooked_mask == (1u << KILN_UI_NATIVE_PART_MAP));
    c.dispatch(KILN_UI_NATIVE_PART_MAP, KILN_UI_NATIVE_BEFORE, FrameInfo{});
    CHECK(b.hooked_mask == 0);  // deferred unhook executed when dispatch finished!
    std::printf("PASS test_owner_ends_inside_callback\n");
}

// ---- Test 8: Wrong thread and outside-pass refusal ----
void test_thread_discipline() {
    FakeBackend b;
    Core c(b);

    // Outside any pass before first dispatch.
    KilnUiNativeBundleValue v{};
    CHECK(c.read_bundle(KILN_UI_NATIVE_STYLE, ks("label"), &v) == KILN_UI_NATIVE_ERR_OUTSIDE_PASS);
    float measured[2]{};
    CHECK(c.measure_text(ks("Hello"), 35, nullptr, measured) == KILN_UI_NATIVE_ERR_OUTSIDE_PASS);
    CHECK(c.draw_rect(0, 0, 10, 10, 0xffffffffu, 1.0f) == KILN_UI_NATIVE_ERR_OUTSIDE_PASS);

    std::mutex m;
    std::condition_variable cv;
    bool in_pass = false;
    bool worker_checked = false;
    KilnResult worker_during = KILN_OK;
    KilnResult worker_after = KILN_OK;

    struct Sync {
        Core* c;
        std::mutex* m;
        std::condition_variable* cv;
        bool* in_pass;
        bool* worker_checked;
    } sync{&c, &m, &cv, &in_pass, &worker_checked};

    auto pass_fn = [](const KilnUiNativePass*, void* u) {
        auto* s = static_cast<Sync*>(u);
        {
            std::lock_guard lk(*s->m);
            *s->in_pass = true;
        }
        s->cv->notify_all();
        std::unique_lock lk(*s->m);
        s->cv->wait(lk, [&] { return *s->worker_checked; });
        CHECK(s->c->draw_rect(0, 0, 10, 10, 0xffffffffu, 1.0f) == KILN_OK);
    };

    KilnHandle h = 0;
    CHECK(c.subscribe(1, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, pass_fn, &sync, nullptr, &h) == KILN_OK);

    std::thread worker([&] {
        {
            std::unique_lock lk(m);
            cv.wait(lk, [&] { return in_pass; });
        }
        CHECK(c.read_bundle(KILN_UI_NATIVE_STYLE, ks("label"), &v) == KILN_ERR_WRONG_THREAD);
        worker_during = c.draw_rect(0, 0, 10, 10, 0xffffffffu, 1.0f);
        {
            std::lock_guard lk(m);
            worker_checked = true;
        }
        cv.notify_all();
    });

    c.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{});
    worker.join();
    CHECK(worker_during == KILN_ERR_WRONG_THREAD);

    // After dispatch: UI thread gets OUTSIDE_PASS, other thread gets WRONG_THREAD.
    CHECK(c.draw_rect(0, 0, 10, 10, 0xffffffffu, 1.0f) == KILN_UI_NATIVE_ERR_OUTSIDE_PASS);
    std::thread worker2([&] { worker_after = c.draw_rect(0, 0, 10, 10, 0xffffffffu, 1.0f); });
    worker2.join();
    CHECK(worker_after == KILN_ERR_WRONG_THREAD);
    std::printf("PASS test_thread_discipline\n");
}

// ---- Test 9: Recorded draw list + auto-unwind + TSan concurrent update ----
void test_recorded_list_and_concurrency() {
    FakeBackend b;
    b.record_trace = false;
    Core c(b);

    auto make_cmd = [](uint32_t kind) {
        KilnUiNativeCmd cmd{};
        cmd.size = sizeof(cmd);
        cmd.kind = kind;
        return cmd;
    };

    std::vector<KilnUiNativeCmd> cmds;
    {
        auto c0 = make_cmd(KILN_UI_NATIVE_CMD_BEGIN_LAYER);
        c0.text = ks("staticHud");
        c0.sub_layer = 1;
        c0.flags = 0x16;
        cmds.push_back(c0);

        auto c1 = make_cmd(KILN_UI_NATIVE_CMD_BEGIN_BOX);
        c1.x = 20; c1.y = 20; c1.width = 200; c1.height = 60;
        cmds.push_back(c1);

        auto c2 = make_cmd(KILN_UI_NATIVE_CMD_FANCY_BOX);
        c2.width = 200; c2.height = 60; c2.style = 8; c2.brightness = 1.0f;
        cmds.push_back(c2);

        auto c3 = make_cmd(KILN_UI_NATIVE_CMD_TEXT);
        c3.x = 10; c3.y = 10; c3.width = 180; c3.height = 30;
        c3.rgba = 0xffffffffu; c3.brightness = 1.0f; c3.style = KILN_UI_NATIVE_ALIGN_CENTER;
        c3.text = ks("Retained");
        c3.image_id = 19;
        cmds.push_back(c3);
        // Intentionally leave box & layer unclosed in first version to prove auto-unwind guards recorded lists too!
    }

    KilnHandle lh = 0;
    CHECK(c.list_set(33, KILN_UI_NATIVE_PART_SPATIAL_HUD, KILN_UI_NATIVE_AFTER, 0, cmds.data(),
                     static_cast<uint32_t>(cmds.size()), &lh) == KILN_OK);
    uint32_t cnt = 0;
    CHECK(c.list_count(lh, &cnt) == KILN_OK && cnt == 4);

    c.dispatch(KILN_UI_NATIVE_PART_SPATIAL_HUD, KILN_UI_NATIVE_AFTER, FrameInfo{});
    CHECK(b.open_layers == 0 && b.open_boxes == 0 && b.draw_ops == 2);
    CHECK(b.last_style == 19);

    // Concurrent updates & status reads from worker thread while UI thread replays 2,000 frames (TSan stress).
    std::vector<KilnUiNativeCmd> balanced = cmds;
    balanced.push_back(make_cmd(KILN_UI_NATIVE_CMD_END_BOX));
    balanced.push_back(make_cmd(KILN_UI_NATIVE_CMD_END_LAYER));
    CHECK(c.list_update(lh, balanced.data(), static_cast<uint32_t>(balanced.size())) == KILN_OK);

    std::atomic<bool> stop{false};
    std::thread updater([&] {
        for (int i = 0; i < 400 && !stop.load(std::memory_order_relaxed); ++i) {
            std::string dynamic = "Frame_" + std::to_string(i);
            auto copy = balanced;
            copy[3].text = KilnStr{dynamic.data(), dynamic.size()};
            (void)c.list_update(lh, copy.data(), static_cast<uint32_t>(copy.size()));
            KilnUiNativeStatus s{};
            s.size = sizeof(s);
            (void)c.status(&s);
        }
    });
    for (int f = 0; f < 2000; ++f) {
        c.dispatch(KILN_UI_NATIVE_PART_SPATIAL_HUD, KILN_UI_NATIVE_AFTER, FrameInfo{static_cast<uint64_t>(f)});
    }
    stop.store(true, std::memory_order_relaxed);
    updater.join();

    CHECK(b.open_layers == 0 && b.open_boxes == 0);
    CHECK(c.list_remove(lh) == KILN_OK);
    CHECK(b.hooked_mask == 0);
    std::printf("PASS test_recorded_list_and_concurrency\n");
}

// ---- Test 10: Measured comparison: callback vs recorded list (zero per-frame callback) ----
void bench_callback_vs_recorded_list() {
    constexpr int kFrames = 20000;

    // 1. Callback pass (simulating 8 commands issued per frame through the C ABI callback boundary).
    FakeBackend b_cb;
    b_cb.record_trace = false;
    Core c_cb(b_cb);
    auto cb = [](const KilnUiNativePass*, void* u) {
        auto* c = static_cast<Core*>(u);
        (void)c->begin_layer(ks("bench"), 1, 0x16);
        (void)c->begin_box(10, 10, 300, 120, 1, nullptr);
        (void)c->draw_fancy_box(0, 0, 300, 120, 8, 1.0f);
        (void)c->draw_rect(8, 8, 284, 28, 0x40ffffffu, 1.0f);
        KilnUiNativeTextStyle ts{sizeof(ts), 0xffffffffu, 1.0f, KILN_UI_NATIVE_ALIGN_LEFT, 0, 0};
        (void)c->draw_text(12, 12, 260, 24, ks("Static Label"), &ts);
        (void)c->draw_image(12, 44, 32, 32, 42, 0xffffffffu, 1.0f);
        (void)c->end_box();
        (void)c->end_layer();
    };
    KilnHandle h_cb = 0;
    CHECK(c_cb.subscribe(1, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, cb, &c_cb, nullptr, &h_cb) == KILN_OK);
    for (int i = 0; i < kFrames; ++i)
        c_cb.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{static_cast<uint64_t>(i)});
    KilnUiNativeStatus s_cb{};
    s_cb.size = sizeof(s_cb);
    CHECK(c_cb.status(&s_cb) == KILN_OK);

    // 2. Recorded list (identical 8 commands replayed purely in native C++).
    FakeBackend b_list;
    b_list.record_trace = false;
    Core c_list(b_list);
    auto mk = [](uint32_t k) {
        KilnUiNativeCmd cmd{};
        cmd.size = sizeof(cmd);
        cmd.kind = k;
        return cmd;
    };
    std::vector<KilnUiNativeCmd> cmds;
    {
        auto x = mk(KILN_UI_NATIVE_CMD_BEGIN_LAYER);
        x.text = ks("bench"); x.sub_layer = 1; x.flags = 0x16;
        cmds.push_back(x);
    }
    {
        auto x = mk(KILN_UI_NATIVE_CMD_BEGIN_BOX);
        x.x = 10; x.y = 10; x.width = 300; x.height = 120; x.key = 1;
        cmds.push_back(x);
    }
    {
        auto x = mk(KILN_UI_NATIVE_CMD_FANCY_BOX);
        x.width = 300; x.height = 120; x.style = 8; x.brightness = 1.0f;
        cmds.push_back(x);
    }
    {
        auto x = mk(KILN_UI_NATIVE_CMD_RECT);
        x.x = 8; x.y = 8; x.width = 284; x.height = 28; x.rgba = 0x40ffffffu; x.brightness = 1.0f;
        cmds.push_back(x);
    }
    {
        auto x = mk(KILN_UI_NATIVE_CMD_TEXT);
        x.x = 12; x.y = 12; x.width = 260; x.height = 24; x.rgba = 0xffffffffu; x.brightness = 1.0f;
        x.text = ks("Static Label");
        cmds.push_back(x);
    }
    {
        auto x = mk(KILN_UI_NATIVE_CMD_IMAGE);
        x.x = 12; x.y = 44; x.width = 32; x.height = 32; x.image_id = 42; x.rgba = 0xffffffffu; x.brightness = 1.0f;
        cmds.push_back(x);
    }
    cmds.push_back(mk(KILN_UI_NATIVE_CMD_END_BOX));
    cmds.push_back(mk(KILN_UI_NATIVE_CMD_END_LAYER));

    KilnHandle h_list = 0;
    CHECK(c_list.list_set(1, KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, 0, cmds.data(),
                          static_cast<uint32_t>(cmds.size()), &h_list) == KILN_OK);
    for (int i = 0; i < kFrames; ++i)
        c_list.dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, FrameInfo{static_cast<uint64_t>(i)});
    KilnUiNativeStatus s_list{};
    s_list.size = sizeof(s_list);
    CHECK(c_list.status(&s_list) == KILN_OK);

    CHECK(b_cb.draw_ops == b_list.draw_ops && b_cb.draw_ops == kFrames * 4);
    const double cb_ns = static_cast<double>(s_cb.callback_ns_total) / static_cast<double>(kFrames);
    const double list_ns = static_cast<double>(s_list.list_ns_total) / static_cast<double>(kFrames);
    std::printf("BENCH native (%d frames, 8 cmds): callback=%.1f ns/frame, recorded_list=%.1f ns/frame (zero C# calls)\n",
                kFrames, cb_ns, list_ns);
}

}  // namespace

void test_dispatch_boundaries() {
    FakeBackend b;
    Core c(b);
    struct State {
        Core* core;
        int runs = 0, releases = 0;
        float offset = 4;
    } s{&c};
    const auto pass = [](const KilnUiNativePass*, void* user) {
        auto& t = *static_cast<State*>(user);
        if (++t.runs > 1) return;
        CHECK(t.core->begin_scroll(1, 0, 0, 4, 4, 1, &t.offset) == KILN_OK);
        t.offset = 91;  // storage no longer belongs to BeginScroll after the call
        t.core->dispatch(KILN_UI_NATIVE_PART_PLAY, KILN_UI_NATIVE_AFTER, {});
        for (int i = 0; i < 22; ++i) {
            float v = 0;
            (void)t.core->draw_slider(0, 0, 5, 5, ks("S"), 0, 1, &v, nullptr, 0, nullptr);
        }
    };
    KilnHandle h = 0;
    b.fail_hook_part = KILN_UI_NATIVE_PART_MAP;
    CHECK(c.subscribe(1, b.fail_hook_part, 1, 0, pass, &s,
                      [](void* p) { ++static_cast<State*>(p)->releases; }, &h) == KILN_ERR_UNAVAILABLE);
    b.hint_count = 12;
    b.simulate_slider_hint = true;
    CHECK(c.subscribe(1, KILN_UI_NATIVE_PART_PLAY, 1, 0, pass, &s, nullptr, &h) == KILN_OK);
    c.dispatch(KILN_UI_NATIVE_PART_PLAY, 1, {});
    std::thread worker([&]{ c.dispatch(KILN_UI_NATIVE_PART_PLAY, 1, {}); });
    worker.join();
    std::printf("boundaries: failed-subscribe releases=%d runs=%d offset=%g hints=%d overflow=%d\n",
                s.releases, s.runs, s.offset, b.hint_count, b.hint_overflows);
    CHECK(s.releases == 0 && s.runs == 1 && s.offset == 91 && b.hint_count == 12 && !b.hint_overflows);
    CHECK(!b.open_scrolls);
    std::puts("PASS test_dispatch_boundaries");
}

int main() {
    test_dispatch_boundaries();
    test_zero_cost_when_unused();
    test_ordering_and_two_owners();
    test_bundle();
    test_all_widgets();
    test_thrown_exception_cleanup();
    test_unclosed_box_auto_closed();
    test_seventeen_hints();
    test_owner_ends_inside_callback();
    test_thread_discipline();
    test_recorded_list_and_concurrency();
    bench_callback_vs_recorded_list();
    std::printf("PASS native_pass_test: all 12 suites passed\n");
    return 0;
}
