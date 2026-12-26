// SPDX-License-Identifier: MIT
// Script the game side of the actual queue, with a separately stepped mixer.
#define KILN_AUDIO_MIXER_TEST
#define main existing_fade_suite
#include "fade_test.cpp"
#undef main

int main() {
    for (int i = 0; i < KILN_AUDIO_SCENES; ++i) g_scenes[i] = i + 1;
    fade_clock = &test_clock;
    reset();
    drain_at(0);
    check(!mix::listening(), "no mixer hooks without a user");
    mix::fake = true;
    const auto a = kTable.hold_music(77, .4f, 1000 * kMs, 500 * kMs, 0, 0);
    drain_at(500 * kMs);
    check(a && near(mix::gain(), .7), "already playing at half fade");
    check(near(mix::scale(22, true, false), .7), "new game music follows the same curve");
    check(near(mix::scale(22, false, false), 1), "ambience and instruments unaffected");
    check(near(mix::scale(23, true, true), 1), "mod's own Music scene voice unaffected");
    auto b = kTable.hold_music(88, 0, 0, 0, 0, 0);
    drain_at(600 * kMs);
    check(b && mix::gain() == 0, "quietest wins");
    owner_retiring(88, nullptr);
    drain_at(700 * kMs);
    check(near(mix::gain(), .4), "revocation leaves the other hold");
    KilnWorldEvent leave{sizeof(KilnWorldEvent), KILN_WORLD_STOPPING, KILN_WORLD_CLIENT, 7, 0};
    on_world(&leave, nullptr);
    drain_at(950 * kMs);
    check(near(mix::gain(), .7), "leaving returns the music with the requested fade");
    drain_at(1200 * kMs);
    check(near(mix::gain(), 1), "fully restored");
    auto c = kTable.hold_music(77, 0, 0, 0, 100 * kMs, 1);
    on_world(&leave, nullptr);
    drain_at(1250 * kMs);
    check(kTable.music_held(c) && mix::gain() == 0, "menu opt-in");
    drain_at(1300 * kMs);
    check(!kTable.music_held(c) && mix::gain() == 1, "deadline");

    KilnAudioPlay req[3]{};
    KilnSound ids[3]{};
    for (int i = 0; i < 3; ++i) {
        req[i].size = sizeof(KilnAudioPlay);
        req[i].cue[0] = 5 - i;
        req[i].volume = .5f;
    }
    auto submit = [&](int64_t wait) {
        check(kTable.play_group(77, req, 3, wait, ids) == KILN_OK, "submitted");
        drain_at(g_ns + kMs);
    };
    submit(500 * kMs);
    check(g_entries[ids[0]].instance + 1 == g_entries[ids[1]].instance &&
          g_entries[ids[1]].instance + 1 == g_entries[ids[2]].instance &&
          g_entries[ids[0]].guid[0] == 5, "start in list order");
    mix::simulate({4, 0, 4});
    check(mix::blocked_count() == 3, "one missing take freezes every cursor");
    mix::simulate({4, 4, 4});
    drain_at(g_ns + kMs);
    check(mix::blocked_count() == 0 && api_state(ids[2]) == KILN_SOUND_PLAYING, "one mixer pass releases all three");
    api_set_volume(ids[1], .2f, 0);
    drain_at(g_ns + kMs);
    check(near(vol(ids[0]), .5) && near(vol(ids[1]), .2), "one layer changes");
    kTable.stop_group(ids[0]);
    drain_at(g_ns + kMs);
    check(g_alive.empty() && api_state(ids[0]) == KILN_SOUND_STOPPED && api_state(ids[2]) == KILN_SOUND_STOPPED,
          "stop all");
    submit(0);
    mix::simulate({4, 0, 4});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[1]].reason == KILN_AUDIO_END_TIMEOUT, "fail fast names unloaded layer");
    submit(500 * kMs);
    mix::simulate({4, -1, 4});
    mix::simulate({4, -1, 4});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[1]].reason == KILN_AUDIO_END_REFUSED, "refused layer rolls the others back");
    submit(500 * kMs);
    mix::simulate({4, 4, 3});
    drain_at(g_ns + kMs);
    check(g_alive.empty() && g_entries[ids[2]].reason == KILN_AUDIO_END_NOT_FOUND, "missing sample names third layer");
    std::printf("audio music_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail ? 1 : 0;
}
