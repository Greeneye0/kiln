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
