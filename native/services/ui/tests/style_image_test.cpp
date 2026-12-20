// SPDX-License-Identifier: MIT
// kiln.ui's image calls in the real style.cpp on a headless ImGui context, over the render harness's glue
// (render_harness/harness.cpp: the fake KilnApi, a frame, and raster.h's update_textures, which changes each texture's
// status and id after the frame as the Vulkan backend does in vk.cpp's draw). style_image_test.sh builds it with ASan/UBSan,
// or ThreadSanitizer (--tsan). No game, GPU or Wine. What it proves:
//  - off the render thread, image_state, image_size and image_opaque_rect never read what the backend writes: under TSan
//    a thread asking while frames load, draw, upload and free images reports no race (style.cpp before the registry
//    read each texture's status and id there, under its own lock only; KILN_STYLE_RACE_ONLY builds just this case for
//    that older file, the red run);
//  - a reloadable image (game_art's pictures) parks only when idle, keeps its handle, size and opaque bounds, draws
//    nothing while parked (image_draw keeps its place, image_texture has none), tells its owner, refills only with the
//    same pixels, and draws those again from its own texture; ImGui's list loses and regains exactly its textures;
//  - a lost device (ImGui_ImplVulkan_Shutdown: every texture destroyed, a live one created again from its pixels) leaves
//    every handle drawing its own picture again;
//  - freed images leave ImGui's texture list (no leak under ASan).
#define main harness_main
#include "render_harness/harness.cpp"
#undef main

#include <mutex>
#include <random>

#include "image_budget.h"
#if defined(__SANITIZE_ADDRESS__)
#include <sanitizer/lsan_interface.h>
#endif

#ifndef KILN_STYLE_RACE_ONLY
#include "image_registry.h"
#endif

namespace {

int g_fails = 0;
void expect(bool ok, const char* what) {
    if (ok) return;
    ++g_fails;
    std::fprintf(stderr, "FAIL: %s\n", what);
}

std::vector<uint8_t> pixels(int w, int h, uint8_t seed) {
    std::vector<uint8_t> v(static_cast<size_t>(w) * h * 4);
    for (size_t i = 0; i < v.size(); ++i) v[i] = (i % 4 == 3) ? 255 : static_cast<uint8_t>(seed * 31 + i * 7);
    return v;
}

// One frame drawing these images (image_draw: a texture when drawable, else its place)
void draw_frame(const std::vector<KilnHandle>& hs) {
    frame([&] {
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(800, 600));
        ImGui::Begin("images", nullptr, ImGuiWindowFlags_NoDecoration);
        for (const KilnHandle h : hs) kui::image_draw(h, 8, 8);
        ImGui::End();
    });
}

int user_textures() { return GImGui->UserTextures.Size; }

// The device goes, as ImGui_ImplVulkan_Shutdown has it (imgui_impl_vulkan.cpp DestroyDeviceObjects): every texture of
// this context destroyed; SetStatus(Destroyed) asks again for one that still has its pixels.
void lose_device() {
    for (ImTextureData* t : ImGui::GetPlatformIO().Textures)
        if (t->RefCount == 1) {
            t->SetTexID(ImTextureID_Invalid);
            t->BackendUserData = nullptr;
            t->SetStatus(ImTextureStatus_Destroyed);
        }
}

// ---- off-frame questions while the render thread loads, draws, uploads and frees ----
void race() {
    constexpr size_t kSlots = 32;
    std::vector<std::atomic<KilnHandle>> slots(kSlots);
    for (auto& s : slots) s = 0;
    std::atomic<bool> stop{false};
    std::thread loader([&] {  // a mod's thread: loads and frees
        std::mt19937 rng(3);
        while (!stop) {
            const auto px = pixels(4, 4, static_cast<uint8_t>(rng()));
            const KilnHandle h = kui::image_load_rgba(kui::g_owner, px.data(), 4, 4);
            if (const KilnHandle old = slots[rng() % kSlots].exchange(h)) kui::image_free(old);
            std::this_thread::sleep_for(std::chrono::microseconds(400));
        }
    });
    std::atomic<size_t> asked{0}, ready{0};
    std::thread asker([&] {  // image_state's callers: any thread
        while (!stop)
            for (auto& s : slots) {
                const KilnHandle h = s.load();
                if (kui::image_state(h) == kui::img::kReady) ++ready;
                uint32_t w = 0, hh = 0, x = 0, y = 0;
                kui::image_size(h, &w, &hh);
                kui::image_opaque_rect(h, &x, &y, &w, &hh);
                ++asked;
            }
    });
    const auto end = std::chrono::steady_clock::now() + std::chrono::milliseconds(2500);
    int frames = 0;
    while (std::chrono::steady_clock::now() < end) {
        std::vector<KilnHandle> draws;
        for (size_t i = 0; i < kSlots; i += 2) draws.push_back(slots[i].load());
        draw_frame(draws);
        ++frames;
        // the rest of the game's frame (vk.cpp's present, the game's own rendering) before the next one
        std::this_thread::sleep_for(std::chrono::microseconds(300));
    }
    stop = true;
    loader.join();
    asker.join();
    for (auto& s : slots)
        if (const KilnHandle h = s.exchange(0)) kui::image_free(h);
    for (int i = 0; i < 6; ++i) draw_frame({});
    expect(asked > 0 && ready > 0, "images became ready while other threads asked");
    std::printf("  race: %d frames, %zu questions, %zu answered ready\n", frames, asked.load(), ready.load());
}

#ifndef KILN_STYLE_RACE_ONLY
std::mutex g_wake_mu;
std::vector<KilnHandle> g_woke;
void on_wake(KilnHandle h) {
    std::lock_guard lk(g_wake_mu);
    g_woke.push_back(h);
}
size_t woke(KilnHandle h) {
    std::lock_guard lk(g_wake_mu);
    return static_cast<size_t>(std::count(g_woke.begin(), g_woke.end(), h));
}
// What image_texture gives inside a frame (kiln.render and the theme's nine-slice draw through it): its pixels, if any
bool texture_of(KilnHandle h, std::vector<uint8_t>* px) {
    bool got = false;
    frame([&] {
        ImTextureRef ref;
        got = kui::image_texture(h, &ref);
        if (got && px && ref._TexData && ref._TexData->Pixels) {  // a live texture keeps ImGui's copy of its pixels
            const ImTextureData* t = ref._TexData;
            px->assign(t->Pixels, t->Pixels + static_cast<size_t>(t->Width) * t->Height * 4);
        }
    });
    return got;
}
kui::imgreg::Residency residency(KilnHandle h) { return kui::image_peek(h).residency; }

// Count the requests ImGui actually hands to the backend, including those
// left by a skipped recording pass and a device change. A frame can finish
// building its draw list before the swapchain fence wait times out.
void upload_backlog() {
    constexpr size_t limit = kui::img::kUploadsPerFrame;
    std::vector<KilnHandle> hs;
    auto add = [&](size_t n) {
        while (hs.size() < n) {
            const auto px = pixels(4, 4, static_cast<uint8_t>(hs.size()));
            hs.push_back(kui::image_load_rgba_reloadable(kui::g_owner, px.data(), 4, 4, &on_wake));
        }
    };
    auto pump = [](bool record) {
        kui::style_frame_begin();
        ImGui::NewFrame();
        kui::style_frame_end();
        ImGui::Render();
        size_t requests = 0;
        for (auto* t : *ImGui::GetDrawData()->Textures)
            if (t->Status == ImTextureStatus_WantCreate && GImGui->UserTextures.contains(t)) ++requests;
        if (record) update_textures(ImGui::GetDrawData());
        return requests;
    };
    add(2 * limit + 1);
    expect(pump(false) == limit, "first batch waits for recording");
    expect(pump(true) == limit, "skipped backend pass shares the next frame's upload budget");
    for (int i = 0; i < 3; ++i) pump(true);
    expect(kui::image_state(hs.back()) == kui::img::kReady, "the backlog drains");
    lose_device();
    add(3 * limit);
    expect(pump(true) == limit, "recreation and new images share one upload budget");
    expect(kui::image_state(hs[2 * limit]) == kui::img::kWaiting, "deferred recreation cannot draw");
    kui::image_free(hs[2 * limit]);  // freed while still waiting for recreation
    lose_device();  // another restart before this batch could finish
    for (int i = 0; i < 5; ++i)
        expect(pump(true) <= limit, "device restart keeps the upload limit");
    for (size_t i = 0; i < hs.size(); ++i) {
        if (i == 2 * limit) continue;
        std::vector<uint8_t> got;
        expect(texture_of(hs[i], &got) && got == pixels(4, 4, static_cast<uint8_t>(i)), "same pixels after repeated restart");
        kui::image_free(hs[i]);
    }
    for (int i = 0; i < 4; ++i) pump(true);
    expect(!user_textures() && !kui::image_stats().slots, "all deferred and uploaded textures released");
}

void residency_and_reload() {
    using kui::imgreg::Refill;
    using kui::imgreg::Residency;
    const int users0 = user_textures();
    const auto pa = pixels(8, 8, 1), pb = pixels(8, 8, 2), pc = pixels(8, 8, 3);
    const KilnHandle a = kui::image_load_rgba_reloadable(kui::g_owner, pa.data(), 8, 8, &on_wake);
    const KilnHandle b = kui::image_load_rgba_reloadable(kui::g_owner, pb.data(), 8, 8, &on_wake);
    const KilnHandle c = kui::image_load_rgba_reloadable(kui::g_owner, pc.data(), 8, 8, &on_wake);
    expect(a && b && c, "three reloadable images");
    expect(!kui::image_load_rgba_reloadable(kui::g_owner, pa.data(), 8, 8, nullptr), "a reloadable image needs its wake");
    for (int i = 0; i < 3; ++i) draw_frame({a, b, c});
    expect(kui::image_state(a) == kui::img::kReady && kui::image_state(b) == kui::img::kReady, "uploaded and ready");
    expect(user_textures() == users0 + 3, "three textures in ImGui's list");
    expect(kui::image_park_idle(kui::g_owner) == 0, "nothing idle yet");
    // a stays in use; b and c idle past kIdleMs and kIdleFrames
    const auto idle_until = std::chrono::steady_clock::now() + std::chrono::milliseconds(kui::imgreg::kIdleMs + 150);
    for (int n = 0; std::chrono::steady_clock::now() < idle_until || n <= static_cast<int>(kui::imgreg::kIdleFrames); ++n) {
        draw_frame({a});
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    const KilnHandle p1 = kui::image_park_idle(kui::g_owner), p2 = kui::image_park_idle(kui::g_owner);
    expect((p1 == b && p2 == c) || (p1 == c && p2 == b), "the idle ones park");
    expect(kui::image_park_idle(kui::g_owner) == 0 && residency(a) == Residency::resident, "the one in use does not");
    for (int i = 0; i < 4; ++i) draw_frame({a});
    expect(residency(b) == Residency::parked && residency(c) == Residency::parked, "parked once the backend destroyed them");
    expect(user_textures() == users0 + 1, "their textures left ImGui's list");
    // parked: handle, size and opaque bounds stay; it draws nothing and tells its owner
    uint32_t w = 0, h = 0, x = 0, y = 0;
    expect(kui::image_size(b, &w, &h) && w == 8 && h == 8 && kui::image_opaque_rect(b, &x, &y, &w, &h), "its records stay");
    expect(kui::image_state(b) == kui::img::kWaiting && woke(b) == 1, "asked: waiting, and its owner is told");
    std::vector<uint8_t> got;
    expect(texture_of(a, &got) && got == pa, "the image in use draws its own pixels");
    expect(!texture_of(b, nullptr), "a parked image has no texture to draw");
    // the draw itself: its place kept (as an upload still waiting), no texture command for it
    draw_frame({b});
    bool b_cmd = false;
    for (ImDrawList* dl : ImGui::GetDrawData()->CmdLists)
        for (const ImDrawCmd& cmd : dl->CmdBuffer) b_cmd = b_cmd || (cmd.TexRef._TexData && cmd.TexRef._TexData->Width == 8);
    expect(!b_cmd, "image_draw of a parked image emits no texture");
    // refill: other pixels are refused for good, the same ones go in under the same handle
    expect(kui::image_refill_rgba(b, pc.data(), 8, 8) == Refill::mismatch, "another picture's pixels are refused");
    expect(kui::image_refill_rgba(b, pb.data(), 4, 4) == Refill::mismatch, "another size is refused");
    expect(kui::image_refill_rgba(b, pb.data(), 8, 8) == Refill::ok, "its own pixels go in");
    for (int i = 0; i < 2; ++i) draw_frame({a, b});
    expect(kui::image_state(b) == kui::img::kReady && texture_of(b, &got) && got == pb, "and it draws them again");
    expect(user_textures() == users0 + 2, "one texture more in ImGui's list");
    // the device goes, with c parked and a freed image's texture not destroyed yet
    const auto pd = pixels(8, 8, 4);
    const KilnHandle d = kui::image_load_rgba(kui::g_owner, pd.data(), 8, 8);
    for (int i = 0; i < 2; ++i) draw_frame({a, b, d});
    ImTextureRef retired;
    frame([&] { expect(kui::image_texture(d, &retired) && retired._TexData, "d has a texture before device loss"); });
    kui::image_free(d);
    lose_device();
    // d lost its descriptor before the registry saw its free. This is also the state of a
    // deferred WantCreate upload. Inspect after ImGui's NewFrame, before the fake backend
    // accepts an upload unconditionally (the Vulkan backend needs real pixels).
    frame([] {
        for (const ImTextureData* t : GImGui->UserTextures)
            expect(t->Status != ImTextureStatus_WantCreate || t->Pixels, "never recreate a retired texture without pixels");
    });
    frame([&] {
        expect(!GImGui->UserTextures.contains(retired._TexData), "the destroyed texture is released");
        expect(!ImGui::GetPlatformIO().Textures.contains(retired._TexData), "shutdown cannot visit a released texture before EndFrame");
    });
    for (int i = 0; i < 6; ++i) draw_frame({a, b});
    expect(kui::image_state(a) == kui::img::kReady && texture_of(a, &got) && got == pa, "after a lost device a draws its own");
    expect(kui::image_state(b) == kui::img::kReady && texture_of(b, &got) && got == pb, "and b its own");
    expect(residency(c) == Residency::parked && kui::image_refill_rgba(c, pc.data(), 8, 8) == Refill::ok, "c refills");
    for (int i = 0; i < 2; ++i) draw_frame({c});
    expect(texture_of(c, &got) && got == pc, "and draws its own");
    expect(user_textures() == users0 + 3, "the freed image's texture went, the three stay");
    // Only a is sampled by a pending submission. Empty frames alone may
    // retire b and c, but cannot release a while its draw is in flight.
    kui::img::overlay_frame = {1, 0};
    draw_frame({a});
    kui::image_free(a);
    expect(kui::image_park_idle(kui::g_owner) == 0, "nothing idle");
    kui::image_free(b);
    kui::image_free(c);
    for (int i = 0; i < 6; ++i) {
        ++kui::img::overlay_frame.serial;
        draw_frame({});
    }
    expect(user_textures() == users0 + 1 && kui::image_stats().dying == 1,
           "style retains the single sampled texture until its draw completes");
    kui::img::overlay_frame.completed = 1;
    for (int i = 0; i < 6; ++i) draw_frame({});
    kui::img::overlay_frame = {};
    expect(user_textures() == users0, "every texture left ImGui's list");
    expect(kui::image_state(a) == kui::img::kUnknown && residency(c) == Residency::unknown, "freed handles are unknown");
    const auto st = kui::image_stats();
    std::printf("  residency: %zu parks, %zu refills, %zu wakes, %zu uploads\n", static_cast<size_t>(st.parks),
                static_cast<size_t>(st.refills), static_cast<size_t>(st.wakes), static_cast<size_t>(st.uploads));
}
#endif

}  // namespace

int main(int argc, char** argv) {
    const std::string only = argc > 1 ? argv[1] : "";
    kui::g_quiet = true;
    load_placeholders(art_paths(), sound_paths());
    install_api();
    setup_imgui();
    kui::style_apply_base(1.0f);
    set_size(1280, 720, 1.0f);
    for (int i = 0; i < 3; ++i) draw_frame({});  // the font atlas uploaded
#ifndef KILN_STYLE_RACE_ONLY
    if (only.empty() || only == "residency") {
        upload_backlog();
        residency_and_reload();
        std::printf("%s  reloadable images park, reload and survive a lost device\n", g_fails ? "FAIL" : "ok  ");
    }
#endif
    if (only.empty() || only == "race") {
        const int before = g_fails;
        race();
        std::printf("%s  off-frame image questions while frames upload and free\n", g_fails == before ? "ok  " : "FAIL");
    }
    std::printf("style_image_test: %s (%d failed checks)\n", g_fails ? "FAILED" : "passed", g_fails);
    std::fflush(stdout);
    std::fflush(stderr);
#if defined(__SANITIZE_ADDRESS__)
    __lsan_do_leak_check();  // _Exit skips LeakSanitizer's own check: a leaked record or texture fails here
#endif
    std::_Exit(g_fails ? 1 : 0);  // kiln.ui's detached workers: no static destructors under them (harness finish())
}
