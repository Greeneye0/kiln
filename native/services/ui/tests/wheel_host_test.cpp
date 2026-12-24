// SPDX-License-Identifier: MIT
// Runs the real radial wheel (wheel.cpp) on a headless Dear ImGui context, with OS stand-ins, under ASan/UBSan: the open
// refusals, a pick by click, cancel by Esc and by right click, the hold key (a flick, a hold, a tap), paging with the mouse
// wheel, wheel_close (also against an ending frame), the overlay turning off, a callback that opens another wheel, that windows below get no pointer, and that drawing makes
// geometry without tripping ImGui's asserts; and wheel_open_tree: its refusals, rings opening and closing, back, picks.
#include <algorithm>
#include <cassert>
#include <chrono>
#include <condition_variable>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <future>
#include <string>
#include <thread>
#include <vector>

#include "../wheel.cpp"

#undef NDEBUG
namespace kui {
std::atomic<uint32_t> g_interactive{0};
std::atomic<bool> g_menu_open{false};
std::atomic<bool> g_page_capture{false};
std::atomic<bool> g_overlay_failed{false};  // ui.cpp: the overlay turned off during the session
std::atomic<bool> g_menu_fell_back{false};  // overlay_guard.cpp: Kiln's menu fell back to the game's own Mods rows
std::atomic<bool> g_text_input{false};      // ui.cpp: ImGui's text field flag of the last frame
static uint64_t g_now = 1000;
static bool g_attached = true, g_swapchain = true;
static bool g_held[256];
static std::vector<std::string> g_errors;
static std::vector<std::pair<int, std::string>> g_logs;
uint64_t now_ms() { return g_now; }
void logf(int level, const char* fmt, ...) {
    char buf[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    va_end(ap);
    g_logs.emplace_back(level, buf);
}
static std::vector<KilnOwner> g_log_owners;  // of the lines written in a mod's name
static void KILN_CALL log_as(KilnOwner owner, int32_t level, KilnStr text) {
    g_log_owners.push_back(owner);
    g_logs.emplace_back(level, std::string(text.ptr, text.len));
}
static const KilnApi g_fake_api = [] { KilnApi a{}; a.size = sizeof a; a.log = log_as; return a; }();
const KilnApi* g_api = &g_fake_api;
void set_error(const char* fmt, ...) { g_errors.push_back(fmt); }
bool fail_open_allocation = false;
KilnHandle next_handle() { if (fail_open_allocation) throw std::bad_alloc{}; static std::atomic<KilnHandle> h{1}; return h++; }
bool input_attached() { return g_attached; }
bool input_key_held(uint32_t vk) { return vk < 256 && g_held[vk]; }
static bool g_rings = true;  // kiln.json "ui": {"wheelRings": ...}
bool chat_kiln_json_live(LiveSetting&) { return g_rings; }
void key_name(uint32_t vk, char* out, size_t cap) { std::snprintf(out, cap, "Key%u", vk); }
void vk_status(KilnUiStatus* out) {
    out->width = 1920;
    out->height = 1080;
    out->dpi_scale = 1.0f;
    out->swapchain = g_swapchain ? 1 : 0;
}
}  // namespace kui

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static const float W = 1920, H = 1080, CX = W / 2, CY = H / 2;
static std::vector<int> g_results;
static void KILN_CALL on_result(int32_t choice, void*) { g_results.push_back(choice); }

// one overlay frame the way ui.cpp builds it: NewFrame, the wheel, Render
static int g_vertices = 0;
static void frame() {
    kui::g_now += 16;
    ImGui::NewFrame();
    if (kui::wheel_active()) kui::wheel_frame(W, H, 1.0f);
    ImGui::Render();
    g_vertices = ImGui::GetDrawData()->TotalVtxCount;
}
// How far the last frame's drawing leaves the screen, in pixels (Dear ImGui drops a glyph that is all outside, never one
// that crosses the edge).
static float outside(float w, float h) {
    float most = 0;
    const ImDrawData* dd = ImGui::GetDrawData();
    for (int i = 0; i < dd->CmdListsCount; ++i)
        for (const ImDrawVert& v : dd->CmdLists[i]->VtxBuffer)
            most = std::max({most, -v.pos.x, v.pos.x - w, -v.pos.y, v.pos.y - h});
    return most;
}
static void at(float deg, float r) {
    float dx, dy;
    kwheel::polar(deg * kwheel::kPi / 180.0f, r, &dx, &dy);
    ImGui::GetIO().AddMousePosEvent(CX + dx, CY + dy);
}
static void click() {
    ImGuiIO& io = ImGui::GetIO();
    io.AddMouseButtonEvent(0, true);
    frame();
    io.AddMouseButtonEvent(0, false);
}
static KilnUiKey key(uint32_t vk, bool down) {
    KilnUiKey k{};
    k.size = sizeof k;
    k.vk = vk;
    k.down = down ? 1 : 0;
    return k;
}
static KilnStr S(const char* s) { return KilnStr{s, std::strlen(s)}; }

static KilnUiWheel def(const KilnStr* items, uint32_t n, uint32_t hold = 0, const char* title = "Pets") {
    KilnUiWheel d{};
    d.size = sizeof d;
    d.title = S(title);
    d.items = items;
    d.count = n;
    d.hold_key = hold;
    return d;
}

int main() {
    kui::g_overlay_mode = kui::OverlayMode::drawing_off;
    kui::g_menu_open = true;
    kui::g_interactive = 3;
    CHECK(!kui::capturing());
    CHECK(kui::wheel_open(7, nullptr, nullptr, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);
    kui::g_menu_open = false;
    kui::g_interactive = 0;
    kui::g_overlay_mode = kui::OverlayMode::on;
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(W, H);
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);  // the legacy path: no backend to upload textures
    const KilnStr three[] = {S("Wolf"), S("Bear (level 3)"), S("Fox")};
    KilnHandle h = 0;

    // No C++ allocation exception may unwind into a native or managed mod.
    auto small = def(three, 3);
    kui::fail_open_allocation = true;
    try { CHECK(kui::wheel_open(7, &small, on_result, nullptr, &h) == KILN_ERR_INTERNAL); }
    catch (const std::bad_alloc&) { CHECK(false); }
    kui::fail_open_allocation = false;
    CHECK(!kui::wheel_active());

    // More than the old 64-entry quota is copied and rendered by the real implementation.
    const std::vector<KilnStr> over_cap(65, S("Entry"));
    KilnUiWheel large = def(over_cap.data(), static_cast<uint32_t>(over_cap.size()));
    CHECK(kui::wheel_open(7, &large, on_result, nullptr, &h) == KILN_OK);
    if (kui::wheel_active()) {
        frame();
        CHECK(g_vertices > 0);
        CHECK(kui::wheel_close(h) == KILN_OK);
    }

    // ---- refusals ----
    KilnUiWheel d = def(three, 3);
    CHECK(kui::wheel_open(1, &d, nullptr, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(kui::wheel_open(1, nullptr, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    KilnUiWheel bad = d;
    bad.count = 0;
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    bad.count = UINT32_MAX;
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    bad = d;
    bad.items = nullptr;
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    for (uint32_t vk : {1u, 2u, 4u, 5u, 6u, 0xA0u, 0xA5u, 0x100u}) {
        bad = d;
        bad.hold_key = vk;
        CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    }
    bad = d;
    bad.flags = 1;
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    bad = d;
    bad.size = 8;
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    const KilnStr broken[] = {KilnStr{nullptr, 4}};
    bad = def(broken, 1);
    CHECK(kui::wheel_open(1, &bad, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(!kui::wheel_active());
    kui::g_menu_open = true;
    CHECK(kui::wheel_open(1, &d, on_result, nullptr, &h) == KILN_ERR_UNAVAILABLE && !kui::wheel_active());
    kui::g_menu_open = false;
    kui::g_attached = false;
    CHECK(kui::wheel_open(1, &d, on_result, nullptr, &h) == KILN_ERR_UNAVAILABLE);
    kui::g_attached = true;
    kui::g_swapchain = false;
    CHECK(kui::wheel_open(1, &d, on_result, nullptr, &h) == KILN_ERR_UNAVAILABLE);
    kui::g_swapchain = true;
    CHECK(kui::wheel_close(12345) == KILN_ERR_NOT_FOUND);

    // ---- open, highlight, pick by a click ----
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK && h != 0 && kui::wheel_active() && kui::capturing());
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, nullptr) == KILN_ERR_UNAVAILABLE);  // one at a time
    at(0, 400);
    frame();
    CHECK(g_vertices > 100);  // the ring, the labels, the middle
    CHECK(g_results.empty());
    // a click on the very first frame is not a pick (it may be the click that opened the wheel): the wheel here already
    // drew once, so click now at 90 degrees (three sectors: 60..180 is the second, "Bear")
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1});
    CHECK(!kui::wheel_active() && !kui::capturing());
    frame();  // nothing left to draw: the frame callback is not even asked
    CHECK(g_results.size() == 1);

    // ---- a click in the first frame after opening does not pick ----
    g_results.clear();
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK);
    at(90, 220);
    io.AddMouseButtonEvent(0, true);
    frame();
    io.AddMouseButtonEvent(0, false);
    CHECK(g_results.empty() && kui::wheel_active());
    // a click in the centre does nothing either
    at(0, 20);
    frame();
    click();
    CHECK(g_results.empty() && kui::wheel_active());
    // cancel by a right click
    io.AddMouseButtonEvent(1, true);
    frame();
    io.AddMouseButtonEvent(1, false);
    CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());

    // ---- cancel by Esc (the window thread's key) ----
    g_results.clear();
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK);
    frame();
    CHECK(kui::wheel_on_key(key(VK_ESCAPE, true)));  // consumed: the game does not open its pause menu
    CHECK(!kui::wheel_on_key(key('A', true)));
    frame();
    CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());
    CHECK(!kui::wheel_on_key(key(VK_ESCAPE, true)));  // no wheel: not ours

    // ---- the hold key: a flick over an entry picks ----
    g_results.clear();
    kui::g_held[0x10] = true;
    KilnUiWheel held = def(three, 3, 0x10);
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    at(200, 220);  // 180..300: the third, "Fox"
    frame();
    kui::g_held[0x10] = false;
    CHECK(!kui::wheel_on_key(key(0x10, false)));  // releases always reach the game
    frame();
    CHECK(g_results == std::vector<int>{2});

    // ... a release in the middle after a hold cancels ...
    g_results.clear();
    kui::g_held[0x10] = true;
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    at(0, 10);
    frame();
    kui::g_now += 500;
    kui::g_held[0x10] = false;
    kui::wheel_on_key(key(0x10, false));
    frame();
    CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());

    // ... a quick tap leaves it open, and a click then picks ...
    g_results.clear();
    kui::g_held[0x10] = true;
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    at(0, 10);
    frame();
    kui::g_now += 100;
    kui::g_held[0x10] = false;
    kui::wheel_on_key(key(0x10, false));
    frame();
    CHECK(g_results.empty() && kui::wheel_active());
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1});

    // ... the key's down reaches the wheel just after it opened (the opener knew of the key first): hold mode all the
    // same, so the release over an entry picks
    g_results.clear();
    kui::g_held[0x10] = false;
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    kui::g_now += 20;
    CHECK(!kui::wheel_on_key(key(0x10, true)));  // the game gets the key too
    at(200, 220);
    frame();
    kui::g_now += 500;
    kui::wheel_on_key(key(0x10, false));
    frame();
    CHECK(g_results == std::vector<int>{2});

    // ... a press of that key long after the opening is not: the wheel stays open for a click
    g_results.clear();
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    at(0, 10);
    frame();
    kui::g_now += 600;
    kui::wheel_on_key(key(0x10, true));
    frame();
    kui::g_now += 600;
    kui::wheel_on_key(key(0x10, false));
    frame();
    CHECK(g_results.empty() && kui::wheel_active());
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1});

    // ... a key that is not held as the wheel opens is no hold key: its release means nothing, a click picks
    g_results.clear();
    kui::g_held[0x10] = false;
    CHECK(kui::wheel_open(7, &held, on_result, nullptr, &h) == KILN_OK);
    at(0, 10);
    frame();
    kui::g_now += 600;
    kui::wheel_on_key(key(0x10, false));
    frame();
    CHECK(g_results.empty() && kui::wheel_active());
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1});

    // ---- paging: 20 entries are three pages; the mouse wheel turns them ----
    g_results.clear();
    std::vector<std::string> names;
    std::vector<KilnStr> many;
    for (int i = 0; i < 20; ++i) names.push_back("Entry " + std::to_string(i) + (i % 3 ? " (details)" : ""));
    for (const auto& n : names) many.push_back(KilnStr{n.data(), n.size()});
    KilnUiWheel big = def(many.data(), 20);
    CHECK(kui::wheel_open(7, &big, on_result, nullptr, &h) == KILN_OK);
    at(0, 220);
    frame();
    io.AddMouseWheelEvent(0, -1);  // down: the next page
    frame();
    at(0, 221);
    frame();
    click();
    CHECK(g_results == std::vector<int>{8});
    g_results.clear();
    CHECK(kui::wheel_open(7, &big, on_result, nullptr, &h) == KILN_OK);
    at(0, 220);
    frame();
    io.AddMouseWheelEvent(0, 1);  // up from the first page wraps to the last (4 entries)
    frame();
    at(90, 220);  // four sectors of 90 degrees: the second is entry 17
    frame();
    click();
    CHECK(g_results == std::vector<int>{17});

    // ---- wheel_close: no callback; a callback that opens another wheel ----
    g_results.clear();
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK);
    frame();
    CHECK(kui::wheel_close(h) == KILN_OK && !kui::wheel_active() && !kui::capturing());
    CHECK(kui::wheel_close(h) == KILN_ERR_NOT_FOUND);
    frame();
    CHECK(g_results.empty());
    static KilnHandle second = 0;
    static const KilnStr one[] = {S("sub")};
    static KilnUiWheel sub = def(one, 1);
    auto reopen = [](int32_t choice, void*) {
        g_results.push_back(choice);
        CHECK(kui::wheel_open(7, &sub, on_result, nullptr, &second) == KILN_OK);  // the first is closed before the call
    };
    CHECK(kui::wheel_open(7, &d, reopen, nullptr, &h) == KILN_OK);
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1} && kui::wheel_active() && second != 0);
    CHECK(kui::wheel_close(second) == KILN_OK);
    // a callback that closes its own wheel's handle is harmless (the gate is recursive)
    g_results.clear();
    static KilnHandle self = 0;
    auto self_close = [](int32_t choice, void*) {
        g_results.push_back(choice);
        CHECK(kui::wheel_close(self) == KILN_ERR_NOT_FOUND);
    };
    CHECK(kui::wheel_open(7, &d, self_close, nullptr, &self) == KILN_OK);
    at(90, 220);
    frame();
    click();
    CHECK(g_results == std::vector<int>{1});

    // ---- a window below gets no pointer while the wheel is open ----
    g_results.clear();
    auto below = [&](bool* clicked) {
        ImGui::SetNextWindowPos(ImVec2(CX + 300, CY - 20));
        ImGui::SetNextWindowSize(ImVec2(300, 100));
        if (ImGui::Begin("below")) *clicked = ImGui::Button("press me", ImVec2(250, 60)) || *clicked;
        ImGui::End();
    };
    bool pressed = false;
    at(0, 800);  // hover the button's place without the wheel
    ImGui::GetIO().AddMousePosEvent(CX + 400, CY + 10);
    for (int i = 0; i < 2; ++i) {
        kui::g_now += 16;
        ImGui::NewFrame();
        below(&pressed);
        ImGui::Render();
    }
    ImGui::GetIO().AddMouseButtonEvent(0, true);
    for (int i = 0; i < 2; ++i) {
        kui::g_now += 16;
        ImGui::NewFrame();
        below(&pressed);
        ImGui::Render();
    }
    ImGui::GetIO().AddMouseButtonEvent(0, false);
    kui::g_now += 16;
    ImGui::NewFrame();
    below(&pressed);
    ImGui::Render();
    CHECK(pressed);  // the button works when nothing covers it
    pressed = false;
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK);
    auto frame_with_below = [&] {
        kui::g_now += 16;
        ImGui::NewFrame();
        below(&pressed);
        if (kui::wheel_active()) kui::wheel_frame(W, H, 1.0f);
        ImGui::Render();
    };
    ImGui::GetIO().AddMousePosEvent(CX + 400, CY + 10);  // over the button, in a sector
    frame_with_below();
    frame_with_below();
    ImGui::GetIO().AddMouseButtonEvent(0, true);
    frame_with_below();
    frame_with_below();
    ImGui::GetIO().AddMouseButtonEvent(0, false);
    frame_with_below();
    CHECK(!pressed);              // the wheel took the pointer
    CHECK(!g_results.empty());    // and the click picked an entry instead
    if (kui::wheel_active()) kui::wheel_close(h);

    // ---- exactly once: a wheel_close that wins against an ending frame leaves no callback ----
    g_results.clear();
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK);
    std::shared_ptr<kui::Wheel> taken;
    {
        std::lock_guard<std::mutex> lk(kui::g_mu);
        taken = kui::g_wheel;  // what the render thread holds while it steps the model
    }
    CHECK(kui::wheel_close(h) == KILN_OK);
    kui::finish(taken, 1);  // the frame's pick arrives after the close
    CHECK(g_results.empty() && !kui::wheel_active());

    // ---- per-wheel close isolation: a blocked wheel callback does not block closing another wheel or an unrelated handle ----
    // The callback stays held for kHeld at most (a failed check never hangs the run); what must get past it has kThrough:
    // on a slow machine that comes late, held up it never comes.
    {
        static constexpr std::chrono::seconds kHeld{60}, kThrough{30};
        struct BlockCtx {
            std::mutex mu;
            std::condition_variable cv;
            bool entered = false;
            bool release = false;
            std::atomic<bool> finished{false};
            int choice = -99;
        };
        auto blocking_cb = [](int32_t choice, void* user) {
            auto* ctx = static_cast<BlockCtx*>(user);
            ctx->choice = choice;
            std::unique_lock<std::mutex> lk(ctx->mu);
            ctx->entered = true;
            ctx->cv.notify_all();
            ctx->cv.wait_for(lk, kHeld, [&] { return ctx->release; });
            ctx->finished.store(true, std::memory_order_release);
        };
        // Case 1: wheel 1's callback blocks; wheel 2 opens and closes without waiting on wheel 1.
        {
            BlockCtx ctx;
            KilnHandle h1 = 0, h2 = 0;
            CHECK(kui::wheel_open(7, &d, blocking_cb, &ctx, &h1) == KILN_OK);
            std::shared_ptr<kui::Wheel> w1;
            {
                std::lock_guard<std::mutex> lk(kui::g_mu);
                w1 = kui::g_wheel;
            }
            std::thread render([&] { kui::finish(w1, 1); });
            {
                std::unique_lock<std::mutex> lk(ctx.mu);
                CHECK(ctx.cv.wait_for(lk, kThrough, [&] { return ctx.entered; }));
            }
            CHECK(kui::wheel_open(8, &d, on_result, nullptr, &h2) == KILN_OK);
            std::promise<KilnResult> close_p;
            auto close_f = close_p.get_future();
            std::thread closer([&] { close_p.set_value(kui::wheel_close(h2)); });
            const bool fast = close_f.wait_for(kThrough) == std::future_status::ready;
            CHECK(fast);
            {
                std::lock_guard<std::mutex> lk(ctx.mu);
                ctx.release = true;
                ctx.cv.notify_all();
            }
            render.join();
            closer.join();
            if (fast) CHECK(close_f.get() == KILN_OK);
            CHECK(!kui::wheel_active() && ctx.choice == 1);
        }
        // Case 2: wheel 1's callback blocks; closing an unrelated / already-retired handle does not wait on wheel 1.
        {
            BlockCtx ctx;
            KilnHandle h1 = 0, h2 = 0;
            CHECK(kui::wheel_open(7, &d, blocking_cb, &ctx, &h1) == KILN_OK);
            std::shared_ptr<kui::Wheel> w1;
            {
                std::lock_guard<std::mutex> lk(kui::g_mu);
                w1 = kui::g_wheel;
            }
            std::thread render([&] { kui::finish(w1, 2); });
            {
                std::unique_lock<std::mutex> lk(ctx.mu);
                CHECK(ctx.cv.wait_for(lk, kThrough, [&] { return ctx.entered; }));
            }
            CHECK(kui::wheel_open(9, &d, on_result, nullptr, &h2) == KILN_OK);
            kui::wheel_owner_retired(9);  // clears g_wheel without calling h2's callback
            std::promise<KilnResult> close_p;
            auto close_f = close_p.get_future();
            std::thread closer([&] { close_p.set_value(kui::wheel_close(h2)); });
            const bool fast = close_f.wait_for(kThrough) == std::future_status::ready;
            CHECK(fast);
            {
                std::lock_guard<std::mutex> lk(ctx.mu);
                ctx.release = true;
                ctx.cv.notify_all();
            }
            render.join();
            closer.join();
            if (fast) CHECK(close_f.get() == KILN_ERR_NOT_FOUND);
        }
        // Case 3: closing wheel 1's OWN handle still waits for wheel 1's running callback to return.
        {
            BlockCtx ctx;
            KilnHandle h1 = 0;
            CHECK(kui::wheel_open(7, &d, blocking_cb, &ctx, &h1) == KILN_OK);
            std::shared_ptr<kui::Wheel> w1;
            {
                std::lock_guard<std::mutex> lk(kui::g_mu);
                w1 = kui::g_wheel;
            }
            std::thread render([&] { kui::finish(w1, 0); });
            {
                std::unique_lock<std::mutex> lk(ctx.mu);
                CHECK(ctx.cv.wait_for(lk, kThrough, [&] { return ctx.entered; }));
            }
            std::promise<KilnResult> close_p;
            auto close_f = close_p.get_future();
            std::thread closer([&] { close_p.set_value(kui::wheel_close(h1)); });
            CHECK(close_f.wait_for(std::chrono::milliseconds(50)) == std::future_status::timeout);
            CHECK(!ctx.finished.load(std::memory_order_acquire));
            {
                std::lock_guard<std::mutex> lk(ctx.mu);
                ctx.release = true;
                ctx.cv.notify_all();
            }
            CHECK(close_f.wait_for(kThrough) == std::future_status::ready);
            CHECK(ctx.finished.load(std::memory_order_acquire));
            render.join();
            closer.join();
            CHECK(close_f.get() == KILN_ERR_NOT_FOUND);
        }
    }

    // ---- sub-entries (wheel_open_tree): Pets{Wolf{Call, Dismiss}, Bear, Fox}, Tools{Axe}, Orders ----
    {
        g_results.clear();
        const KilnUiWheelItem tree[] = {{S("Pets"), -1, 0}, {S("Tools"), -1, 0}, {S("Orders"), -1, 0}, {S("Wolf (level 3)"), 0, 0},
                                        {S("Bear"), 0, 0},  {S("Fox"), 0, 0},    {S("Axe"), 1, 0},     {S("Call"), 3, 0},
                                        {S("Dismiss"), 3, 0}};
        KilnUiWheelTree t{};
        t.size = sizeof t;
        t.title = S("Summons");
        t.items = tree;
        t.count = 9;
        t.item_size = sizeof(KilnUiWheelItem);
        // refusals: a parent that is itself or later, a fourth ring, reserved, a bad label, the size, flags
        KilnUiWheelItem wrong[9];
        KilnUiWheelTree bt = t;
        bt.items = wrong;
        std::memcpy(wrong, tree, sizeof wrong);
        wrong[3].parent = 3;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        wrong[3].parent = 8;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        wrong[3].parent = -2;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        std::memcpy(wrong, tree, sizeof wrong);
        wrong[8].parent = 7;  // Dismiss under Call: a fourth ring
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        std::memcpy(wrong, tree, sizeof wrong);
        wrong[2].flags = 1;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        wrong[2] = {KilnStr{nullptr, 3}, -1, 0};
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        bt = t;
        bt.size = 16;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        bt = t;
        bt.flags = 2;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        bt = t;
        bt.reserved = 1;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        for (uint32_t bad_size : {0u, 16u, 23u, 28u}) {
            bt = t;
            bt.item_size = bad_size;
            CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        }
        bt = t;
        bt.count = 0;
        CHECK(kui::wheel_open_tree(7, &bt, on_result, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT);
        CHECK(kui::wheel_open_tree(7, &t, nullptr, nullptr, &h) == KILN_ERR_INVALID_ARGUMENT && !kui::wheel_active());

        const kwheel::RingSet rs = kwheel::ring_set(W, H, 1.0f, 3);
        const float r0 = (rs.r[0] + rs.r[1]) / 2, r1 = (rs.r[1] + rs.r[2]) / 2, r2 = (rs.r[2] + rs.r[3]) / 2;
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK && kui::wheel_active() && kui::capturing());
        at(240, r0);  // Orders: one ring
        frame();
        const int one_ring = g_vertices;
        at(0, r0);  // Pets: its three show
        frame();
        const int two_rings = g_vertices;
        CHECK(two_rings > one_ring);
        click();  // a click on an entry with sub-entries picks nothing
        CHECK(g_results.empty() && kui::wheel_active());
        frame();  // the button's release (ImGui hands out a button event and a pointer move in separate frames)
        at(-36, r1);  // Wolf: the third ring
        frame();
        CHECK(g_vertices > two_rings);
        // Esc closes the third ring, and it stays closed with the pointer still on Wolf
        CHECK(kui::wheel_on_key(key(VK_ESCAPE, true)));
        frame();
        CHECK(g_results.empty() && kui::wheel_active());
        frame();
        CHECK(g_vertices < two_rings + (two_rings - one_ring) && kui::wheel_active());
        // over Bear and back onto Wolf, out to Dismiss (the second of two, a fourteenth of the circle each): entry 8
        at(0, r1);
        frame();
        at(-36, r1);
        frame();
        at(-36 + 360.0f / 28, r2);
        frame();
        click();
        CHECK(g_results == std::vector<int>{8} && !kui::wheel_active() && !kui::capturing());

        // a right click steps back, then cancels
        g_results.clear();
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
        at(0, r0);
        frame();
        at(0, r1);
        frame();
        io.AddMouseButtonEvent(1, true);
        frame();
        io.AddMouseButtonEvent(1, false);
        CHECK(g_results.empty() && kui::wheel_active());
        frame();
        io.AddMouseButtonEvent(1, true);
        frame();
        io.AddMouseButtonEvent(1, false);
        CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());

        // the hold key: let go on Pets leaves the wheel open, a click on Fox then picks entry 5
        g_results.clear();
        kui::g_held['Q'] = true;
        t.hold_key = 'Q';
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
        at(0, r0);
        frame();
        kui::g_now += 2000;
        kui::g_held['Q'] = false;
        kui::wheel_on_key(key('Q', false));
        frame();
        CHECK(g_results.empty() && kui::wheel_active());
        at(36, r1);
        frame();
        click();
        CHECK(g_results == std::vector<int>{5} && !kui::wheel_active());
        // held: let go on Bear picks entry 4
        g_results.clear();
        kui::g_held['Q'] = true;
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
        at(0, r0);
        frame();
        at(0, r1);
        frame();
        kui::g_now += 2000;
        kui::g_held['Q'] = false;
        kui::wheel_on_key(key('Q', false));
        frame();
        CHECK(g_results == std::vector<int>{4} && !kui::wheel_active());
        // three rings with long names, on the screens and at the interface scales Kiln has: all of it stays on the screen
        {
            const std::string longest(250, 'W');
            std::vector<KilnUiWheelItem> many;
            for (int i = 0; i < 9; ++i) many.push_back({KilnStr{longest.data(), longest.size()}, -1, 0});
            const std::string both = std::string(120, 'W') + " (" + std::string(120, 'M') + ")";
            for (int i = 0; i < 9; ++i) many.push_back({KilnStr{both.data(), both.size()}, 0, 0});
            for (int i = 0; i < 9; ++i) many.push_back({KilnStr{both.data(), both.size()}, 9, 0});
            KilnUiWheelTree lt = t;
            lt.items = many.data();
            lt.count = static_cast<uint32_t>(many.size());
            const float font_was = ImGui::GetStyle().FontScaleMain;
            const struct { float w, h, scale; } screens[] = {{1280, 800, 0.8f}, {1280, 800, 1}, {1280, 800, 2}, {1920, 1080, 0.8f},
                                                             {1920, 1080, 1}, {1920, 1080, 2}, {3840, 2160, 1}, {3840, 2160, 2}, {3840, 2160, 4}};
            for (const auto& sc : screens) {
                g_results.clear();
                lt.hold_key = 'Q';
                kui::g_held['Q'] = true;  // the longest help text
                CHECK(kui::wheel_open_tree(7, &lt, on_result, nullptr, &h) == KILN_OK);
                io.DisplaySize = ImVec2(sc.w, sc.h);
                ImGui::GetStyle().FontScaleMain = 16.0f / 13.0f * sc.scale;
                const kwheel::RingSet r = kwheel::ring_set(sc.w, sc.h, sc.scale, 3);
                auto step = [&](float deg, float radius) {
                    float dx, dy;
                    kwheel::polar(deg * kwheel::kPi / 180.0f, radius, &dx, &dy);
                    io.AddMousePosEvent(sc.w / 2 + dx, sc.h / 2 + dy);
                    kui::g_now += 16;
                    ImGui::NewFrame();
                    kui::wheel_frame(sc.w, sc.h, sc.scale);
                    ImGui::Render();
                    const float out = outside(sc.w, sc.h);
                    if (out > 1.5f) std::printf("  %.0fx%.0f scale %.1f at %.0f degrees: %.0f pixels outside\n", sc.w, sc.h, sc.scale, deg, out);
                    CHECK(out <= 1.5f);
                };
                step(0, (r.r[0] + r.r[1]) / 2);
                step(-18 - 36 * 3, (r.r[1] + r.r[2]) / 2);  // the first of the second ring: its nine open to the lower left
                step(-18 - 36 * 3, (r.r[2] + r.r[3]) / 2);
                CHECK(kui::wheel_active() && kui::wheel_close(h) == KILN_OK);
                kui::g_held['Q'] = false;
            }
            io.DisplaySize = ImVec2(W, H);
            ImGui::GetStyle().FontScaleMain = font_was;
        }
        // a mod built with a later header, whose items have grown: this kiln.ui reads the part it knows
        {
            struct Later { KilnUiWheelItem item; uint64_t icon; } later[3] = {
                {{S("Pets"), -1, 0}, ~0ull}, {{S("Wolf"), 0, 0}, ~0ull}, {{S("Orders"), -1, 0}, ~0ull}};
            KilnUiWheelTree lt = t;
            lt.items = &later[0].item;
            lt.count = 3;
            lt.item_size = sizeof(Later);
            lt.hold_key = 0;
            g_results.clear();
            CHECK(kui::wheel_open_tree(7, &lt, on_result, nullptr, &h) == KILN_OK);
            const kwheel::RingSet two = kwheel::ring_set(W, H, 1.0f, 2);
            at(0, (two.r[0] + two.r[1]) / 2);
            frame();
            at(0, (two.r[1] + two.r[2]) / 2);
            frame();
            click();
            CHECK(g_results == std::vector<int>{1} && !kui::wheel_active());
            frame();
        }
        // labels that are not UTF-8, empty or null, and thousands of entries: copied, drawn, closed
        {
            const std::string junk = "\xFF\xC3\x80\xF0\x9F (\x80)", tail(400, '\x80');
            std::vector<KilnUiWheelItem> lots;
            for (int i = 0; i < 6000; ++i)
                lots.push_back({i % 3 == 0 ? KilnStr{junk.data(), junk.size()} : i % 3 == 1 ? KilnStr{tail.data(), tail.size()} : KilnStr{nullptr, 0}, i == 0 ? -1 : 0, 0});
            KilnUiWheelTree lt = t;
            lt.items = lots.data();
            lt.count = static_cast<uint32_t>(lots.size());
            lt.hold_key = 0;
            const kwheel::RingSet two = kwheel::ring_set(W, H, 1.0f, 2);
            CHECK(kui::wheel_open_tree(7, &lt, on_result, nullptr, &h) == KILN_OK);
            at(0, (two.r[0] + two.r[1]) / 2);
            frame();
            for (float deg : {-126.0f, -90.0f, -54.0f, -18.0f, 18.0f}) {
                at(deg, (two.r[1] + two.r[2]) / 2);
                frame();
            }
            CHECK(kui::wheel_active() && kui::wheel_close(h) == KILN_OK);
        }
        // two owners one after the other: the second waits its turn, and an owner that goes takes its wheel with it, uncalled
        {
            g_results.clear();
            KilnUiWheelTree lt = t;
            lt.hold_key = 0;
            KilnHandle second = 0;
            CHECK(kui::wheel_open_tree(7, &lt, on_result, nullptr, &h) == KILN_OK);
            CHECK(kui::wheel_open_tree(8, &lt, on_result, nullptr, &second) == KILN_ERR_UNAVAILABLE);
            at(0, r0);
            frame();
            at(-36, r1);
            frame();  // three rings open
            kui::wheel_owner_retired(8);
            CHECK(kui::wheel_active());
            kui::wheel_owner_retired(7);
            CHECK(!kui::wheel_active() && !kui::capturing() && g_results.empty());
            CHECK(kui::wheel_open_tree(8, &lt, on_result, nullptr, &second) == KILN_OK);
            at(0, r0);
            frame();
            kui::wheel_cancel_undrawable();  // the overlay turns off with an outer ring open: one -1
            CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());
            kui::wheel_cancel_undrawable();
            CHECK(g_results.size() == 1);
        }
        // wheel_close serves it as it does wheel_open's
        g_results.clear();
        t.hold_key = 0;
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK && kui::wheel_close(h) == KILN_OK && g_results.empty());

        // the player's switch off (kiln.json "ui": {"wheelRings": false}): one ring of the entries without sub-entries, in
        // the rings' order (Call, Dismiss, Bear, Fox, Axe, Orders); a pick is still the index into the caller's array
        CHECK(kui::wheel_rings_shown());
        kui::g_rings = false;
        CHECK(!kui::wheel_rings_shown());
        const kwheel::RingSet one = kwheel::ring_set(W, H, 1.0f, 1);
        const float rf = (one.r[0] + one.r[1]) / 2;
        const int want[][2] = {{0, 7}, {60, 8}, {120, 4}, {180, 5}, {240, 6}, {300, 2}};
        for (const auto& w : want) {
            g_results.clear();
            CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
            at(static_cast<float>(w[0]), rf);
            frame();
            click();
            CHECK(g_results == std::vector<int>{w[1]} && !kui::wheel_active());
            frame();
        }
        const auto labels_of = [](size_t i) {
            const kui::Wheel& w = *kui::g_wheel;
            return kwheel::with_group(w.groups[i].nearest, w.items[i]) + " | " + kwheel::with_group(w.groups[i].all, w.items[i]);
        };
        g_results.clear();
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
        CHECK(labels_of(0) == "Wolf (level 3): Call | Pets: Wolf (level 3): Call" && labels_of(2) == "Pets: Bear | Pets: Bear" &&
              labels_of(5) == "Orders | Orders");
        // the switch goes back on: this wheel stays as it is, the next one has its rings
        kui::g_rings = true;
        at(60, rf);
        frame();
        CHECK(kui::g_wheel->rings == 1);
        click();
        CHECK(g_results == std::vector<int>{8} && !kui::wheel_active());
        frame();
        CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK && kui::g_wheel->rings == 3 && kui::g_wheel->groups.empty());
        // and off while rings are open: they stay
        kui::g_rings = false;
        at(0, r0);
        frame();
        at(0, r1);
        frame();
        click();
        g_results.erase(g_results.begin());
        CHECK(g_results == std::vector<int>{4} && !kui::wheel_active());
        frame();
        // cancel: Esc and a right click end the one ring at once (no ring to step back to)
        for (const bool esc : {true, false}) {
            g_results.clear();
            CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
            at(0, rf);
            frame();
            if (esc) CHECK(kui::wheel_on_key(key(VK_ESCAPE, true)));
            else io.AddMouseButtonEvent(1, true);
            frame();
            io.AddMouseButtonEvent(1, false);
            CHECK(g_results == std::vector<int>{-1} && !kui::wheel_active());
            frame();
        }
        // the hold key: let go over a slice picks it; a tap leaves the wheel open for a click
        t.hold_key = 'Q';
        for (const bool tap : {false, true}) {
            g_results.clear();
            kui::g_held['Q'] = true;
            CHECK(kui::wheel_open_tree(7, &t, on_result, nullptr, &h) == KILN_OK);
            if (tap) at(0, 0);
            else at(240, rf);
            frame();
            kui::g_now += tap ? 50 : 2000;
            kui::g_held['Q'] = false;
            kui::wheel_on_key(key('Q', false));
            frame();
            if (tap) {
                CHECK(g_results.empty() && kui::wheel_active());
                at(240, rf);
                frame();
                click();
            }
            CHECK(g_results == std::vector<int>{6} && !kui::wheel_active());
            frame();
        }
        t.hold_key = 0;
        // 300 entries in 3 groups (more than Lua's 256 and a flat wheel of 64), two of them with the same text, one group
        // whose entries have no text: every page picks the caller's index
        {
            std::vector<std::string> text;
            for (int i = 0; i < 303; ++i) text.push_back(i == 0 ? "Pets" : i == 1 ? "Mounts" : i == 2 ? "Blank" : i % 3 == 2 ? "" : "Wolf");
            std::vector<KilnUiWheelItem> many;
            for (int i = 0; i < 303; ++i) many.push_back({S(text[static_cast<size_t>(i)].c_str()), i < 3 ? -1 : i % 3, 0});
            KilnUiWheelTree mt = t;
            mt.items = many.data();
            mt.count = 303;
            for (const int shown : {0, 7, 8, 64, 100, 199, 200, 257, 299}) {  // by group: 100 each, in the caller's order
                g_results.clear();
                CHECK(kui::wheel_open_tree(7, &mt, on_result, nullptr, &h) == KILN_OK);
                CHECK(kui::g_wheel->items.size() == 300);
                CHECK(labels_of(0) == "Pets: Wolf | Pets: Wolf" && labels_of(100) == "Mounts: Wolf | Mounts: Wolf" && labels_of(200) == "Blank | Blank");
                at(0, 0);
                frame();
                for (int p = 0; p < shown / 8; ++p) {
                    io.AddMouseWheelEvent(0, -1);
                    frame();
                }
                frame();
                const int on_page = shown / 8 == 299 / 8 ? 300 % 8 : 8;
                at(360.0f / static_cast<float>(on_page) * static_cast<float>(shown % 8), rf);
                frame();
                click();
                CHECK(g_results == std::vector<int>{3 + shown % 100 * 3 + shown / 100} && !kui::wheel_active());
                frame();
            }
        }
        // kiln-emf's group wheel (emf.wheel_group with two sections): the sections' titles, their entries, a group in one
        {
            const KilnUiWheelItem group[] = {{S("Pets"), -1, 0}, {S("Tools"), -1, 0}, {S("Wolf (out)"), 0, 0}, {S("Dismiss"), 2, 0},
                                             {S("Attack"), 2, 0}, {S("Bear"), 0, 0}, {S("Axe"), 1, 0}};
            KilnUiWheelTree gt = t;
            gt.items = group;
            gt.count = 7;
            const char* const slices[] = {"Wolf (out): Dismiss | Pets: Wolf (out): Dismiss", "Wolf (out): Attack | Pets: Wolf (out): Attack",
                                          "Pets: Bear | Pets: Bear", "Tools: Axe | Tools: Axe"};
            const int picks[] = {3, 4, 5, 6};
            for (int i = 0; i < 4; ++i) {
                g_results.clear();
                CHECK(kui::wheel_open_tree(7, &gt, on_result, nullptr, &h) == KILN_OK && labels_of(static_cast<size_t>(i)) == slices[i]);
                at(90.0f * static_cast<float>(i), rf);
                frame();
                click();
                CHECK(g_results == std::vector<int>{picks[i]});
                frame();
            }
        }
        // the longest labels, Latin and not, on a Steam Deck: the path under the wheel stays on the screen
        for (const char* letter : {"W", "\xE9\xAD\x94"}) {
            std::string longest;
            while (longest.size() + std::strlen(letter) <= 250) longest += letter;
            KilnUiWheelItem deep[3];
            for (int i = 0; i < 3; ++i) deep[i] = {KilnStr{longest.data(), longest.size()}, i - 1, 0};
            KilnUiWheelTree dt = t;
            dt.items = deep;
            dt.count = 3;
            g_results.clear();
            CHECK(kui::wheel_open_tree(7, &dt, on_result, nullptr, &h) == KILN_OK);
            io.DisplaySize = ImVec2(1280, 800);
            io.AddMousePosEvent(640, 400 - (one.r[0] + one.r[1]) / 2 * 800 / H);
            kui::g_now += 16;
            ImGui::NewFrame();
            kui::wheel_frame(1280, 800, 1.0f);
            ImGui::Render();
            CHECK(outside(1280, 800) <= 1.5f);
            io.DisplaySize = ImVec2(W, H);
            CHECK(kui::wheel_active() && kui::wheel_close(h) == KILN_OK);
        }
        g_results.clear();
        kui::g_rings = true;

        // U05: wheel_open_tree warns once per owner when a title (> 64 B) or label (> 256 B) is cut; wheel_open stays silent
        {
            kui::g_logs.clear();
            kui::g_log_owners.clear();  // cases above cut labels too
            const std::string long_title(80, 'T');
            const std::string long_label(300, 'L');
            const KilnUiWheelItem cut_items[] = {{KilnStr{long_label.data(), long_label.size()}, -1, 0}, {S("Short"), -1, 0}};
            KilnUiWheelTree ct = t;
            ct.title = KilnStr{long_title.data(), long_title.size()};
            ct.items = cut_items;
            ct.count = 2;
            ct.hold_key = 0;
            CHECK(kui::wheel_open_tree(19, &ct, on_result, nullptr, &h) == KILN_OK && kui::wheel_close(h) == KILN_OK);
            CHECK(kui::wheel_open_tree(19, &ct, on_result, nullptr, &h) == KILN_OK && kui::wheel_close(h) == KILN_OK);
            size_t title_warns = 0, label_warns = 0;
            for (const auto& [lvl, msg] : kui::g_logs) {
                if (lvl == KILN_LOG_WARN && msg.find("title") != std::string::npos && msg.find("64") != std::string::npos) ++title_warns;
                if (lvl == KILN_LOG_WARN && msg.find("label") != std::string::npos && msg.find("256") != std::string::npos) ++label_warns;
            }
            CHECK(title_warns == 1 && label_warns == 1);
            CHECK((kui::g_log_owners == std::vector<KilnOwner>{19, 19}));  // in the mod's name
            // wheel_open is untouched (no truncation warning logged)
            kui::g_logs.clear();
            const KilnStr flat_items[] = {KilnStr{long_label.data(), long_label.size()}};
            KilnUiWheel flat = def(flat_items, 1);
            flat.title = KilnStr{long_title.data(), long_title.size()};
            CHECK(kui::wheel_open(20, &flat, on_result, nullptr, &h) == KILN_OK && kui::wheel_close(h) == KILN_OK);
            size_t flat_warns = 0;
            for (const auto& [lvl, msg] : kui::g_logs)
                if (lvl == KILN_LOG_WARN) ++flat_warns;
            CHECK(flat_warns == 0);
            kui::wheel_owner_retired(19);
        }
    }

    // ---- the overlay turned off with a wheel open: cancelled once, the input released ----
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_OK && kui::capturing());
    kui::wheel_cancel_undrawable();
    CHECK(g_results.size() == 1 && g_results[0] == -1 && !kui::wheel_active() && !kui::capturing());
    kui::wheel_cancel_undrawable();  // nothing open: nothing happens
    CHECK(g_results.size() == 1 && kui::wheel_close(h) == KILN_ERR_NOT_FOUND);
    // after the overlay turned off during the session (0.2.0-dev.29.18): no wheel opens, nothing captures the input, even
    // with Kiln's menu or a window open
    kui::g_overlay_failed = true;
    kui::g_menu_open = true;
    kui::g_interactive = 1;
    CHECK(!kui::capturing());
    CHECK(kui::wheel_open(7, &d, on_result, nullptr, &h) == KILN_ERR_UNAVAILABLE && !kui::wheel_active());
    // what the last drawn frame left set lets go too (overlay_turned_off): a Kiln text field that had the keyboard
    // (key bindings would take every press for typing) and Kiln's menu (Escape would close it unseen)
    kui::g_text_input = true;
    kui::release_input_after_turn_off();
    CHECK(!kui::g_text_input.load() && !kui::g_menu_open.load() && !kui::capturing());
    kui::g_overlay_failed = false;
    kui::g_menu_open = false;
    kui::g_interactive = 0;

    CHECK(kui::g_errors.empty());
    ImGui::DestroyContext();
    if (g_fail == 0) std::printf("wheel_host: %d checks passed\n", g_checks);
    return g_fail == 0 ? 0 : 1;
}
