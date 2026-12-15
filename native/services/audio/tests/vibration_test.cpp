// SPDX-License-Identifier: MIT
// Link the real vibration implementation beside retire_test.cpp. Supply valid in-process
// request data, without installing the game hook or attempting to emulate Windows faults.
#include "../audio.h"
inline uint64_t GetTickCount64() { return kau::now_ms(); }
#define __except(condition) catch (...)
#include "../vibration.cpp"

bool vibration_container_test() {
    using namespace kau;
    struct Container {
        float intensity;
        int32_t extra;
    } a{4.503f, 0}, b{0.92f, 0};
    L.entry_sound = 0;
    L.intensity = offsetof(Container, intensity);
    L.extra = offsetof(Container, extra);
    L.skip = 1;
    uint8_t clip[16] = {1};
    uint8_t request = 0;
    std::vector<KilnAudioVibration> heard;
    auto sub = std::make_shared<Sub>();
    sub->fn = [](const KilnAudioVibration* v, void* user) {
        static_cast<std::vector<KilnAudioVibration>*>(user)->push_back(*v);
    };
    sub->user = &heard;
    g_subs.push_back(sub);
    g_live = 1;
    on_vibration({&a, clip, &request, 1, 0}); // the game's skip flag
    on_vibration({&a, clip, &request, 0, 0});
    on_vibration({&b, clip, &request, 0, 0});
    clip[0] = 2;
    on_vibration({&a, clip, &request, 0, 0});
    remove_locked(sub);
    on_vibration({&a, clip, &request, 0, 0});
    return heard.size() == 3 && heard[0].size == 160 && heard[0].reserved0 && heard[1].reserved0 &&
           heard[0].sound[0] == 1 && heard[1].sound[0] == 1 && heard[2].sound[0] == 2 &&
           heard[0].reserved0 != heard[1].reserved0 && heard[0].reserved0 == heard[2].reserved0 &&
           heard[0].intensity == a.intensity && heard[1].intensity == b.intensity;
}

bool vibration_lifecycle_test() {
    using namespace kau;
    struct ExtraContainer {
        float intensity;
        int32_t extra;
        uint8_t extra_clip[16];
    } c{2.5f, 0, {}};
    c.extra_clip[0] = 9;
    L.entry_sound = 0;
    L.intensity = offsetof(ExtraContainer, intensity);
    L.extra = offsetof(ExtraContainer, extra);
    L.skip = 1;
    uint8_t clip[16] = {3};
    uint8_t request = 0;

    // 1. extraRumble shares the same container token as the main clip and sets EXTRA_RUMBLE.
    std::vector<KilnAudioVibration> heard;
    auto sub1 = std::make_shared<Sub>();
    sub1->handle = ++g_next;
    sub1->fn = [](const KilnAudioVibration* v, void* user) {
        static_cast<std::vector<KilnAudioVibration>*>(user)->push_back(*v);
    };
    sub1->user = &heard;
    {
        std::lock_guard lk(g_mu);
        g_subs.push_back(sub1);
        g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
    }
    on_vibration({&c, clip, &request, 0, 0});
    c.extra = static_cast<int32_t>(offsetof(ExtraContainer, extra_clip) - offsetof(ExtraContainer, extra));
    on_vibration({&c, clip, &request, 0, 0});
    if (heard.size() != 2 || !heard[0].reserved0 || heard[0].reserved0 != heard[1].reserved0 ||
        heard[0].sound[0] != 3 || heard[1].sound[0] != 9 ||
        (heard[0].flags & KILN_AUDIO_VIBRATION_EXTRA_RUMBLE) != 0 ||
        (heard[1].flags & KILN_AUDIO_VIBRATION_EXTRA_RUMBLE) == 0)
        return false;
    const uint32_t token_before_clear = heard[0].reserved0;

    // 2. Self-unsubscribe inside dispatch (t_dispatch > 0) must arm g_release_due so vibration_sweep clears g_containers.
    auto sub2 = std::make_shared<Sub>();
    sub2->handle = ++g_next;
    sub2->fn = [](const KilnAudioVibration*, void* user) {
        vibration_unsubscribe(*static_cast<KilnHandle*>(user));
    };
    sub2->user = &sub2->handle;
    {
        std::lock_guard lk(g_mu);
        remove_locked(sub1);
        g_subs.push_back(sub2);
        g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
        g_release_due.store(false, std::memory_order_release);
    }
    on_vibration({&c, clip, &request, 0, 0});
    if (!g_subs.empty() || !g_release_due.load(std::memory_order_acquire)) return false;
    vibration_sweep();
    if (g_release_due.load(std::memory_order_acquire) || !g_containers.empty()) return false;

    // 3. Faulting subscriber must also arm g_release_due and clear g_containers on sweep; next token stays monotonic (never reuses 1).
    auto sub3 = std::make_shared<Sub>();
    sub3->handle = ++g_next;
    sub3->fn = [](const KilnAudioVibration*, void*) { throw 1; };
    {
        std::lock_guard lk(g_mu);
        g_subs.push_back(sub3);
        g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
        g_release_due.store(false, std::memory_order_release);
    }
    on_vibration({&c, clip, &request, 0, 0});
    if (!g_subs.empty() || !g_release_due.load(std::memory_order_acquire)) return false;
    vibration_sweep();
    if (g_release_due.load(std::memory_order_acquire) || !g_containers.empty()) return false;

    heard.clear();
    auto sub4 = std::make_shared<Sub>();
    sub4->handle = ++g_next;
    sub4->fn = sub1->fn;
    sub4->user = &heard;
    {
        std::lock_guard lk(g_mu);
        g_subs.push_back(sub4);
        g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
    }
    on_vibration({&c, clip, &request, 0, 0});
    if (heard.size() != 1 || heard[0].reserved0 == 0 || heard[0].reserved0 <= token_before_clear) return false;
    vibration_unsubscribe(sub4->handle);
    if (!g_containers.empty()) return false;

    // 4. Revoked owner removed by sweep_locked inside on_vibration must not increment g_reported.
    constexpr KilnOwner kRevoked = 7;  // already revoked by retire_test main()
    auto sub5 = std::make_shared<Sub>();
    sub5->handle = ++g_next;
    sub5->owner = kRevoked;
    sub5->fn = sub1->fn;
    sub5->user = &heard;
    {
        std::lock_guard lk(g_mu);
        g_subs.push_back(sub5);
        g_live.store(static_cast<uint32_t>(g_subs.size()), std::memory_order_release);
        g_epoch_swept.store(0, std::memory_order_relaxed);
    }
    const uint64_t reported_before = g_reported.load(std::memory_order_relaxed);
    on_vibration({&c, clip, &request, 0, 0});
    if (g_reported.load(std::memory_order_relaxed) != reported_before || !g_release_due.load(std::memory_order_acquire))
        return false;
    vibration_sweep();
    if (g_release_due.load(std::memory_order_acquire) || !g_containers.empty()) return false;

    // 5. Token wrap skips zero, and hitting kMaxContainers clears the cache while keeping tokens monotonic and nonzero.
    {
        std::lock_guard lk(g_mu);
        g_next_container = UINT32_MAX;
        if (container_token_locked(&c) != 1u) return false;
        g_containers.clear();
        g_next_container = 100;
        for (size_t i = 1; i <= kMaxContainers; ++i)
            g_containers.emplace(reinterpret_cast<const void*>(i * 16), static_cast<uint32_t>(i));
        const uint32_t bounded = container_token_locked(&c);
        if (bounded != 101u || g_containers.size() != 1) return false;
        g_containers.clear();
    }
    return true;
}
