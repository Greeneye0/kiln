// SPDX-License-Identifier: MIT
// Exercise the real game-UI snapshot dispatch when an earlier callback retires another owner.
#include <atomic>
#include <memory>
#include <thread>
#include "../game.cpp"

namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 1;
static std::atomic<KilnHandle> g_next_h{100};
KilnHandle next_handle() { return g_next_h.fetch_add(1, std::memory_order_relaxed); }
void logf(int, const char*, ...) {}
void set_error(const char*, ...) {}
void start_drawn(const char*) {}
void chat_input_frame_end(uintptr_t) {}
void chat_click_after_frame(uintptr_t) {}
void input_poll_window() {}
void input_set_ui_state(uint8_t) {}
void input_xinput_game_ready(const char*) {}  // game.cpp at the first UI screen (greeneye-pad-freeze)
void own_world_poll() {}
void page_after_frame(uintptr_t, uint64_t) {}
void popups_after_frame(uintptr_t, uint64_t) {}
void footer_after_frame(uintptr_t) {}
void scale_after_frame(uintptr_t, uint64_t) {}
void scroll_after_frame(uint64_t) {}
void backpack_scroll_after_frame() {}
void chat_rich_after_frame() {}
void native_images::ui_frame() {}
void overlay_store::ui_frame() {}
bool in_frame() { return false; }
KilnResult input_feed_subscribe(KilnOwner, KilnUiWindowInputFn, void*, KilnHandle*) { return KILN_ERR_UNAVAILABLE; }
void retire_test_owner(KilnOwner owner) {
    {
        auto& g = gone_owners();
        std::lock_guard lk(g.mu);
        g.owners.insert(owner);
    }
    game_owner_retired(owner);
}
}

namespace {
int entries = 0, screens = 0, ticks = 0, frames = 0, live = 0, checks = 0, failed = 0;
void check(bool ok, const char* what) {
    ++checks;
    if (!ok) { ++failed; std::printf("FAIL %s\n", what); }
}
void KILN_CALL retire_entry(KilnHandle, void*) { kui::retire_test_owner(42); }
void KILN_CALL dead_entry(KilnHandle, void*) { ++entries; }
void KILN_CALL dead_screen(const KilnUiScreen*, const KilnUiScreen*, void*) { ++screens; }
void KILN_CALL dead_tick(const KilnUiScreen*, void*) { ++ticks; }
void KILN_CALL dead_frame(uint64_t, void*) { ++frames; }
void KILN_CALL live_tick(const KilnUiScreen*, void*) { ++live; }
}

int main() {
    using namespace kui;
    const std::string text = "test";
    g_entries.push_back({1, 1, KILN_UI_MENU_MAIN, 0, 1, &retire_entry, nullptr, &text, 0, 0});
    g_entries.push_back({2, 42, KILN_UI_MENU_MAIN, 0, 2, &dead_entry, nullptr, &text, 0, 0});
    g_screen_subs.push_back({3, 42, &dead_screen, nullptr});
    g_tick_subs.push_back({4, 42, &dead_tick, nullptr});
    g_ftick_subs.push_back({5, 42, &dead_frame, nullptr});
    g_tick_subs.push_back({6, 1, &live_tick, nullptr});
    g_pending = {1, 2};
    after_frame(0);
    check(entries == 0, "a retired menu activation in the snapshot is skipped");
    check(screens == 0, "a retired screen callback in the snapshot is skipped");
    check(ticks == 0, "a retired UI-tick callback in the snapshot is skipped");
    check(frames == 0, "a retired frame-tick callback in the snapshot is skipped");
    check(live == 1 && g_entries.size() == 1 && g_tick_subs.size() == 1 && g_screen_subs.empty() && g_ftick_subs.empty(),
          "retirement removes only the dead owner's live records");
    after_frame(0);
    check(live == 2 && entries + screens + ticks + frames == 0, "later frames still call only the live owner");

    // Lock-free snapshot dispatch, re-entrant subscribe/unsubscribe safety, and concurrent SeqSnap/subscribe stress.
    L.screens = true;
    g_tick_subs.clear();
    g_ftick_subs.clear();
    g_screen_subs.clear();

    // 1. Re-entrant self-unsubscribe & sibling-unsubscribe inside after_frame() tick dispatch.
    {
        struct Ctx {
            KilnHandle self = 0;
            KilnHandle sibling = 0;
            KilnHandle added = 0;
            int self_calls = 0;
            int sibling_calls = 0;
            int added_calls = 0;
            int survivor_calls = 0;
        } ctx;
        auto on_self = [](const KilnUiScreen*, void* u) {
            auto* c = static_cast<Ctx*>(u);
            ++c->self_calls;
            // Unsubscribe self, unsubscribe later sibling before it runs, and subscribe a new callback mid-frame.
            game_unsubscribe(c->self);
            game_unsubscribe(c->sibling);
            game_subscribe_tick(1, +[](const KilnUiScreen*, void* u2) { ++static_cast<Ctx*>(u2)->added_calls; }, c, &c->added);
        };
        auto on_sibling = [](const KilnUiScreen*, void* u) { ++static_cast<Ctx*>(u)->sibling_calls; };
        auto on_survivor = [](const KilnUiScreen*, void* u) { ++static_cast<Ctx*>(u)->survivor_calls; };
        KilnHandle survivor_h = 0;
        check(game_subscribe_tick(1, on_self, &ctx, &ctx.self) == KILN_OK, "re-entrancy: subscribe self");
        check(game_subscribe_tick(1, on_sibling, &ctx, &ctx.sibling) == KILN_OK, "re-entrancy: subscribe sibling");
        check(game_subscribe_tick(1, on_survivor, &ctx, &survivor_h) == KILN_OK, "re-entrancy: subscribe survivor");
        after_frame(0);
        check(ctx.self_calls == 1 && ctx.sibling_calls == 0 && ctx.survivor_calls == 1 && ctx.added_calls == 0,
              "re-entrancy: self ran once, unsubscribed sibling skipped, survivor ran, newly added waits for next frame");
        after_frame(0);
        check(ctx.self_calls == 1 && ctx.sibling_calls == 0 && ctx.survivor_calls == 2 && ctx.added_calls == 1,
              "re-entrancy: next frame reflects refreshed lock-free snapshot (self/sibling gone, added active)");
        game_unsubscribe(survivor_h);
        game_unsubscribe(ctx.added);
    }

    // 2. Re-entrant self-unsubscribe & sibling-unsubscribe inside frame-tick dispatch + nested after_frame() safety.
    {
        struct FCtx {
            KilnHandle h1 = 0, h2 = 0, h3 = 0;
            int c1 = 0, c2 = 0, c3 = 0;
            bool recurse = true;
        } fc;
        auto f1 = [](uint64_t, void* u) {
            auto* c = static_cast<FCtx*>(u);
            ++c->c1;
            if (c->recurse) {
                c->recurse = false;
                game_unsubscribe(c->h2);
                after_frame(0);  // nested after_frame while outer iterates thread-local cache
            }
        };
        auto f2 = [](uint64_t, void* u) { ++static_cast<FCtx*>(u)->c2; };
        auto f3 = [](uint64_t, void* u) { ++static_cast<FCtx*>(u)->c3; };
        check(game_subscribe_frame_tick(1, f1, &fc, &fc.h1) == KILN_OK, "ftick re-entrancy: sub 1");
        check(game_subscribe_frame_tick(1, f2, &fc, &fc.h2) == KILN_OK, "ftick re-entrancy: sub 2");
        check(game_subscribe_frame_tick(1, f3, &fc, &fc.h3) == KILN_OK, "ftick re-entrancy: sub 3");
        after_frame(0);
        check(fc.c1 == 2 && fc.c2 == 0 && fc.c3 == 2,
              "ftick nested after_frame: unsubscribed sibling never runs and outer snapshot completes safely");
        game_unsubscribe(fc.h1);
        game_unsubscribe(fc.h3);
    }

    // 3. Concurrent game_screen() readers + concurrent subscribe/unsubscribe while after_frame() runs.
    {
        std::atomic<bool> stop{false};
        std::atomic<int> bad_reads{0};
        std::atomic<int> reads{0};
        std::atomic<int> steady_calls{0};
        KilnHandle steady_h = 0;
        check(game_subscribe_tick(
                  1, [](const KilnUiScreen*, void* u) { static_cast<std::atomic<int>*>(u)->fetch_add(1, std::memory_order_relaxed); },
                  &steady_calls, &steady_h) == KILN_OK,
              "concurrent: steady tick subscriber registered");

        std::thread reader([&] {
            uint64_t prev_frame = 0;
            while (!stop.load(std::memory_order_acquire)) {
                KilnUiScreen sc{};
                sc.size = sizeof sc;
                if (game_screen(&sc) != KILN_OK || sc.size != sizeof sc || sc.frame < prev_frame) {
                    bad_reads.fetch_add(1, std::memory_order_relaxed);
                }
                prev_frame = sc.frame;
                reads.fetch_add(1, std::memory_order_relaxed);
            }
        });
        std::thread churner([&] {
            auto noop = [](const KilnUiScreen*, void*) {};
            for (int i = 0; i < 400; ++i) {
                KilnHandle h = 0;
                if (game_subscribe_tick(1, +noop, nullptr, &h) == KILN_OK) game_unsubscribe(h);
            }
        });
        for (int i = 0; i < 800; ++i) after_frame(0);
        churner.join();
        stop.store(true, std::memory_order_release);
        reader.join();
        check(reads.load() > 0 && bad_reads.load() == 0,
              "concurrent SeqSnap<KilnUiScreen>: monotonic tear-free reads under active after_frame()");
        check(steady_calls.load() == 800,
              "concurrent subscribe/unsubscribe churn: steady tick subscriber ran every frame");
        game_unsubscribe(steady_h);
    }

    std::printf("game_retire_host_test: %d checks, %d failed\n", checks, failed);
    return failed != 0;
}
