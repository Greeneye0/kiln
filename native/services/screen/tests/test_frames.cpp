// SPDX-License-Identifier: MIT
// kiln.screen's frames in flight on their own (frames.h): which frame slot a present records into, and the order the busy ones are looked at.
// tests/run.sh builds it with sanitizers. The same choice on a GPU: test_gpu.py "failure stuck fence" and "failure gpu behind backdrop" (fences
// that only read as not signalled) and "backdrop gpu held" (frames the GPU really has not run yet).
#include <cstdint>
#include <cstdio>
#include <vector>

#include "../frames.h"

using namespace kscreen;

static int g_fails = 0;
static void check(bool ok, const char* what) {
    printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    if (!ok) ++g_fails;
}

// The presents of a swapchain of `images` images handed out in `order` (repeated), the GPU finishing each frame `lag` presents after its own
// (a frame submitted at present t is done from present t + lag on), as pass.cpp's present chooses: how many presents found no free slot,
// so showed the game's own picture (with a backdrop: the sharp world between blurred frames). per_image 1 is the pass of 0.2.0-dev.33.18 and earlier
// (one slot per image), kSlotsPerImage the pass now.
static int skipped(const std::vector<uint32_t>& order, uint32_t images, int lag, uint32_t per_image, int presents) {
    const uint32_t n = slot_count(images);
    std::vector<uint8_t> in_flight(n, 0);
    std::vector<uint64_t> submitted(n, 0);
    std::vector<int> at(n, 0);
    int skips = 0;
    for (int t = 0; t < presents; ++t) {
        for (uint32_t s = 0; s < n; ++s)
            if (in_flight[s] && at[s] + lag <= t) in_flight[s] = 0;
        const uint32_t image = order[static_cast<size_t>(t) % order.size()];
        uint32_t slot = free_slot(image, images, in_flight.data());
        if (per_image == 1) slot = in_flight[image] ? kNoSlot : image;
        if (slot == kNoSlot) {
            ++skips;
            continue;
        }
        in_flight[slot] = 1;
        submitted[slot] = static_cast<uint64_t>(t) + 1;
        at[slot] = t;
    }
    return skips;
}

int main() {
    check(kSlotsPerImage == 2, "two frame slots per swapchain image");
    check(slot_count(3) == 6 && slot_of(0, 0, 3) == 0 && slot_of(1, 1, 3) == 4 && slot_of(2, 1, 3) == 5,
          "image i's slots are i and i + images (3 images: 6 slots, image 1 has 1 and 4)");

    {
        std::vector<uint8_t> in_flight(6, 0);
        std::vector<uint64_t> submitted(6, 0);
        uint32_t busy[kSlotsPerImage] = {kNoSlot, kNoSlot};
        check(free_slot(1, 3, in_flight.data()) == 1, "nothing on the GPU: the image's own slot");
        check(busy_slots(1, 3, in_flight.data(), submitted.data(), busy) == 0, "nothing on the GPU: no busy slot to look at");

        in_flight[1] = 1;
        submitted[1] = 7;
        check(free_slot(1, 3, in_flight.data()) == 4, "the image's last frame still on the GPU: its other slot records this one (no wait, no skip)");
        check(busy_slots(1, 3, in_flight.data(), submitted.data(), busy) == 1 && busy[0] == 1, "and the busy one is looked at");
        check(free_slot(0, 3, in_flight.data()) == 0 && free_slot(2, 3, in_flight.data()) == 2, "another image's busy slot changes nothing for the others");

        in_flight[4] = 1;
        submitted[4] = 9;
        check(free_slot(1, 3, in_flight.data()) == kNoSlot, "both of the image's slots on the GPU: none free (the present waits at most 2 ms for one)");
        check(busy_slots(1, 3, in_flight.data(), submitted.data(), busy) == 2 && busy[0] == 1 && busy[1] == 4, "busy slots oldest first (1 then 4)");
        submitted[1] = 11;  // slot 1 submitted after slot 4
        check(busy_slots(1, 3, in_flight.data(), submitted.data(), busy) == 2 && busy[0] == 4 && busy[1] == 1,
              "busy slots in submission order whatever their numbers (4 then 1): measurements come back in the order they were drawn");

        in_flight[1] = 0;
        check(free_slot(1, 3, in_flight.data()) == 1, "the own slot first again once it is done");
    }

    // The flicker (Mercelin, 3 images, FIFO): the GPU a whole swapchain of frames behind, or images handed back out of order.
    const std::vector<uint32_t> round{0, 1, 2};
    const std::vector<uint32_t> nvidia{0, 1, 0, 1, 2};  // an image back two presents after its last one
    check(skipped(round, 3, 3, 1, 300) == 0 && skipped(round, 3, 3, kSlotsPerImage, 300) == 0,
          "images in turn, the GPU done with a frame by its image's next turn: no skips, before or now");
    {
        const int before = skipped(round, 3, 4, 1, 300), now = skipped(round, 3, 4, kSlotsPerImage, 300);
        char what[200];
        std::snprintf(what, sizeof what, "images in turn, the GPU a swapchain of frames behind: one slot per image skipped %d of 300 frames, two skip %d",
                      before, now);
        check(before >= 140 && now == 0, what);
    }
    {
        const int before = skipped(nvidia, 3, 3, 1, 300), now = skipped(nvidia, 3, 3, kSlotsPerImage, 300);
        char what[200];
        std::snprintf(what, sizeof what, "images out of order (0 1 0 1 2), the GPU 3 frames behind: one slot per image skipped %d of 300 frames, two skip %d",
                      before, now);
        check(before > 50 && now == 0, what);
    }
    check(skipped(round, 3, 6, kSlotsPerImage, 300) == 0, "two slots per image: no skips up to two swapchains of frames behind");
    check(skipped(round, 3, 7, kSlotsPerImage, 300) > 0, "further behind still skips (the GPU is not keeping up; kiln.ui's overlay waits long before that)");

    printf("%s\n", g_fails ? "FAILED" : "ALL PASS");
    return g_fails ? 1 : 0;
}
