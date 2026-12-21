// SPDX-License-Identifier: MIT
// kiln.screen's backdrop on its own (backdrop.cpp): who asks, the fades, the ranges, threads against the render thread. tests/run.sh builds it with
// sanitizers. The pixels on a GPU: test_gpu.py.
#include <atomic>
#include <cmath>
#include <cstddef>
#include <cstdio>
#include <thread>
#include <vector>

#include "../backdrop.h"
#include "../core.h"

using namespace kscreen;

static int g_fails = 0;
static void check(bool ok, const char* what) {
    printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fails;
}
static bool near(float a, float b, float eps = 1e-4f) { return std::fabs(a - b) <= eps; }

static float weight_at(Backdrop& b, double t, bool can_draw = true) {
    BackdropFrame f;
    return b.compose(t, can_draw, f) ? f.weight : 0.0f;
}

int main() {
    {
        const KilnScreenBackdrop d = kiln_screen_backdrop_defaults();
        check(sizeof(KilnScreenBackdrop) == 80 && sizeof(KilnScreenBackdropStatus) == 176 && sizeof(KilnScreenApi) == 80 &&
                  offsetof(KilnScreenApi, backdrop) == 56 && offsetof(KilnScreenApi, effect_info) == 72 && sizeof(KilnScreenEffectInfo) == 24,
              "the sizes the mirrors check (effect_info appended in 1.0)");
        check(d.mode == KILN_SCREEN_BACKDROP_BLUR && near(d.tint[0], 192 / 255.0f) && near(d.darken[3], 112 / 255.0f) && near(d.fade_in, 0.22f),
              "defaults: the game's frosted-glass tint and darkener, the design's 220 ms");
        const GpuLook g = to_gpu(d);
        // tint #c0c0c0 x darkener #909090 at 112/255, in linear light: about 0.36, which is the design's brightness 0.63 in sRGB terms
        check(near(g.gain[0], 0.5271f * (1 + (0.2789f - 1) * (112 / 255.0f)), 0.002f) && near(g.gain[3], 0.72f), "gain and saturation");
        check(near(g.shape[2], 0.6f) && near(g.shape[3], 0.4f), "the soft clip is the game's: 0.6 and 0.4");
    }
    {
        KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
        b.strength = 7;
        b.fade_in = NAN;
        b.fade_out = -1;
        b.saturation = 9;
        b.tint[0] = 2;
        b.darken[3] = NAN;
        b.vignette_softness = 0;
        const KilnScreenBackdrop s = sanitize(b);
        check(s.strength == 1 && near(s.fade_in, 0.22f) && s.fade_out == 0 && s.saturation == 4 && s.tint[0] == 1 && near(s.darken[3], 112 / 255.0f) &&
                  s.vignette_softness > 0,
              "values are clamped, and a NaN reads as the default");
    }
    {
        check(soft_clip_scale(0.5f) == 1 && near(soft_clip_scale(1.0f) * 1.0f, 0.8f) && soft_clip_scale(1000.0f) * 1000.0f < 1.0f,
              "the soft clip: under 0.6 untouched, 1 becomes 0.8, nothing reaches 1");
    }
    {
        Backdrop bd;
        KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
        b.mode = 7;
        check(!bd.ask(1, b) && bd.owners() == 0, "a mode that is neither BLUR nor DIM is refused");
        b = kiln_screen_backdrop_defaults();
        b.size = 8;
        check(!bd.ask(1, b), "a struct too small is refused");
    }
    {
        Backdrop bd;
        KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
        b.fade_in = 1;
        b.fade_out = 2;
        check(!bd.active(), "nothing asked: not active");
        check(bd.ask(1, b) && bd.active() && bd.owners() == 1 && bd.asked_mode() == KILN_SCREEN_BACKDROP_BLUR, "an ask");
        check(weight_at(bd, 10.0, false) == 0 && weight_at(bd, 11.0, false) == 0, "while the pass cannot draw it its clock waits");
        check(near(weight_at(bd, 20.0), 0), "its clock starts at the first frame the pass can draw");
        check(near(weight_at(bd, 20.5), 0.5f), "half way up");
        check(near(weight_at(bd, 21.5), 1), "full");
        check(bd.let_go(1, false) && bd.active() && bd.owners() == 0 && bd.asked_mode() == KILN_SCREEN_BACKDROP_NONE, "let go: still fading");
        check(near(weight_at(bd, 22.5), 0.5f), "half way down its fade out");
        check(near(weight_at(bd, 23.5), 0) && !bd.active(), "then gone");
        check(!bd.let_go(1, false), "letting go twice says so");
        check(bd.ask(1, b) && near(weight_at(bd, 100.0), 0) && near(weight_at(bd, 100.25), 0.25f), "a new ask fades in from nothing again");
        check(bd.let_go(1, false) && near(weight_at(bd, 100.75), 0.0f) && !bd.active(), "a let go in the fade in fades from where it was");
    }
    {
        Backdrop bd;
        KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
        b.fade_in = 0;
        b.fade_out = 5;
        bd.ask(1, b);
        check(near(weight_at(bd, 1.0), 1), "no fade in: full at once");
        bd.ask(1, b);
        check(bd.owners() == 1, "the same owner asking again is one owner");
        check(bd.let_go(1, true) && !bd.active() && near(weight_at(bd, 1.1), 0), "immediate: gone at once");
    }
    {
        Backdrop bd;
        KilnScreenBackdrop a = kiln_screen_backdrop_defaults(), d = kiln_screen_backdrop_defaults();
        a.fade_in = 0;
        a.fade_out = 1;
        a.strength = 0.5f;
        d.mode = KILN_SCREEN_BACKDROP_DIM;
        d.fade_in = 0;
        d.fade_out = 1;
        bd.ask(1, a);
        bd.ask(2, d);
        BackdropFrame f;
        check(bd.compose(1, true, f) && f.mode == KILN_SCREEN_BACKDROP_DIM && near(f.weight, 1) && bd.owners() == 2, "two owners: the latest call's parameters");
        bd.let_go(2, true);
        check(bd.compose(2, true, f) && f.mode == KILN_SCREEN_BACKDROP_BLUR && near(f.weight, 0.5f), "that owner lets go: the other's again");
        bd.let_go(1, false);
        check(bd.compose(2.5, true, f) && f.mode == KILN_SCREEN_BACKDROP_BLUR, "the last one lets go: it fades out with its own parameters");
        check(!bd.compose(10, true, f) && !bd.active(), "and ends");
    }
    {
        // which showing a frame belongs to: the kept eighth (Settle) starts again with each one
        Backdrop bd;
        KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
        b.fade_in = 0.5f;
        b.fade_out = 1;
        BackdropFrame f;
        bd.ask(1, b);
        bd.compose(5.0, false, f);
        const uint64_t r0 = f.run;
        bd.compose(6.0, true, f);
        const uint64_t r1 = f.run;
        check(r1 != r0 && near(static_cast<float>(f.now), 6.0f), "the first frame it can draw starts a new showing, with the frame's time");
        bd.compose(6.25, true, f);
        check(f.run == r1, "the frames after it are the same showing");
        bd.let_go(1, false);
        bd.compose(6.5, true, f);
        bd.ask(1, b);
        bd.compose(6.6, true, f);
        check(f.run == r1, "asked again while it fades out: the same showing goes on (the world behind did not stop)");
        bd.let_go(1, true);
        bd.ask(1, b);
        bd.compose(7.0, true, f);
        check(f.run != r1, "let go at once and asked again (the menu opens again): a new showing");
        const uint64_t r2 = f.run;
        bd.let_go(1, false);
        bd.compose(7.1, true, f);
        bd.compose(9.0, true, f);  // faded out
        bd.ask(1, b);
        bd.compose(10.0, true, f);
        check(f.run != r2, "faded out and asked again: a new showing");
    }
    {
        // the temporal smoothing's blend factor (chain.cpp's kept eighth): 1 - exp(-dt / seconds), 1 = write over
        Settle s;
        const float tau = kBackdropSmoothSeconds;
        check(near(tau, 0.6f), "the smoothing's time constant is 0.6 s");
        check(s.next(10.0, 1, tau) == 1.0f, "nothing kept yet: the first frame is written over (the fade in is unchanged)");
        check(near(s.next(10.0 + tau, 1, tau), 1.0f - std::exp(-1.0f)), "a frame one time constant later: 1 - 1/e of it goes in");
        check(s.next(10.0 + tau, 1, tau) == 0.0f, "a frame at the same time adds nothing");
        // frame-rate independent: what is left of the old picture after 0.5 s is exp(-0.5 / tau) at any frame rate
        for (const int fps : {20, 60, 144, 240}) {
            Settle r;
            r.next(0.0, 7, tau);
            double left = 1.0;
            for (int i = 1; i <= fps / 2; ++i) left *= 1.0 - r.next(static_cast<double>(i) / fps, 7, tau);
            char what[96];
            std::snprintf(what, sizeof what, "at %d fps, half a second leaves exp(-0.5/0.6) of the old picture (%.4f)", fps, left);
            check(std::fabs(left - std::exp(-0.5 / tau)) < 1e-4, what);
        }
        check(s.next(11.0, 2, tau) == 1.0f, "a new showing (the menu opened again) is written over");
        check(s.next(11.5, 2, tau) < 1.0f, "and blended after that");
        s.reset();
        check(s.next(12.0, 2, tau) == 1.0f, "reset (new images, a frame drawn without the blur): written over");
        check(s.next(11.0, 2, tau) == 1.0f, "a clock that went back: written over");
        check(s.next(13.0, 2, 0.0f) == 1.0f && s.next(13.5, 2, 0.0f) == 1.0f, "smoothing off (0 s): every frame written over");
        check(near(s.next(14.0, 2, tau), 1.0f - std::exp(-0.5f / tau)), "turned on again: blended with the last frame, which was written over");
        check(s.next(1e9, 2, tau) == 1.0f, "after a long gap all of the new frame goes in");
        check(sanitize_smooth_seconds(NAN) == kBackdropSmoothSeconds && sanitize_smooth_seconds(-1) == 0 && sanitize_smooth_seconds(99) == 5 &&
                  near(sanitize_smooth_seconds(1.5f), 1.5f),
              "the configured time constant: NaN reads as 0.6, the rest into 0..5 s");
        // kiln/config/screen.json, white space removed (screen.cpp reads it so)
        check(smooth_seconds_from_config("") == kBackdropSmoothSeconds && smooth_seconds_from_config("{\"enabled\":true}") == kBackdropSmoothSeconds,
              "screen.json without backdropSmoothing: on, 0.6 s");
        check(smooth_seconds_from_config("{\"backdropSmoothing\":false}") == 0 && smooth_seconds_from_config("{\"backdropSmoothing\":0}") == 0,
              "backdropSmoothing false or 0: off");
        check(smooth_seconds_from_config("{\"backdropSmoothing\":true}") == kBackdropSmoothSeconds &&
                  near(smooth_seconds_from_config("{\"enabled\":true,\"backdropSmoothing\":1.25}"), 1.25f) &&
                  smooth_seconds_from_config("{\"backdropSmoothing\":60}") == 5 && smooth_seconds_from_config("{\"backdropSmoothing\":\"x\"}") == kBackdropSmoothSeconds,
              "backdropSmoothing true: 0.6 s; a number: its seconds, at most 5; anything else: 0.6 s");
    }
    {
        // asks and let-gos from other threads against a render thread
        Backdrop bd;
        std::atomic<bool> stop{false};
        std::thread render([&] {
            double t = 0;
            BackdropFrame f;
            while (!stop) {
                bd.compose(t, true, f);
                bd.active();
                t += 0.001;
            }
        });
        std::vector<std::thread> workers;
        for (int w = 0; w < 4; ++w)
            workers.emplace_back([&, w] {
                KilnScreenBackdrop b = kiln_screen_backdrop_defaults();
                for (int i = 0; i < 20000; ++i) {
                    bd.ask(static_cast<KilnOwner>(w + 1), b);
                    bd.asked_mode();
                    bd.let_go(static_cast<KilnOwner>(w + 1), (i & 1) != 0);
                }
            });
        for (auto& t : workers) t.join();
        stop = true;
        render.join();
        check(bd.owners() == 0, "threads against the render thread");
    }
    printf("%d failed\n", g_fails);
    return g_fails ? 1 : 0;
}
