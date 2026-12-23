// SPDX-License-Identifier: MIT
// Where a mod reads a body's slots on its own screen (../drawn_slots.h): from copies made each step, never from the game.
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <vector>

#include "../drawn_slots.h"

using namespace kw;

namespace {

int failed = 0, checks = 0;
#define CHECK(c)                                                  \
    do {                                                          \
        ++checks;                                                 \
        if (!(c)) {                                               \
            ++failed;                                             \
            std::printf("CHECK failed: line %d: %s\n", __LINE__, #c); \
        }                                                         \
    } while (0)

client_attachment_slots::SlotComponentLayout layout() {
    client_attachment_slots::SlotComponentLayout l;
    l.slots_initialized_offset = 0;
    for (unsigned i = 0; i < 3; ++i) l.origin_offset[i] = 8 + 8 * i;
    l.local_slots_offset = 32;
    l.slot_stride = 48;
    l.slot_count = 36;
    l.anim_slot_size = 32 + 36 * 48;
    l.valid = true;
    return l;
}

// A body at (x, y, z) metres whose slot 3 is 2 m above it and 1 m ahead, turned a quarter about up, at `scale`.
std::vector<uint8_t> body(double x, double y, double z, float scale = 1) {
    std::vector<uint8_t> out(layout().anim_slot_size, 0);
    const uint64_t mask = 1u << 3;
    std::memcpy(out.data(), &mask, sizeof mask);
    const double at[3] = {x, y, z};
    for (int i = 0; i < 3; ++i) {
        const int64_t fixed = static_cast<int64_t>(at[i] * 4294967296.0);
        std::memcpy(out.data() + 8 + 8 * i, &fixed, sizeof fixed);
    }
    // columns: right, up, forward, place (from the body, in the world's axes)
    const float m[12] = {0, 0, -scale, 0, scale, 0, scale, 0, 0, 0, 2 * scale, 1 * scale};
    std::memcpy(out.data() + 32 + 3 * 48, m, sizeof m);
    return out;
}

constexpr float kNone[3] = {0, 0, 0};

bool near(double a, double b, double by = 0.001) { return std::abs(a - b) <= by; }

void copy(drawn_slots::Book& book, uint32_t id, const std::vector<uint8_t>& bytes, double now) {
    book.copied(id, bytes.data(), layout(), now);
}

}  // namespace

int main() {
    using drawn_slots::Book;
    {  // the first ask waits for a copy; then the body is here or isn't; a slot it lacks is said
        Book book;
        CHECK(book.count() == 0);
        CHECK(book.read(7, 3, kNone, 1.0).state == drawn_slots::kWaiting);
        CHECK(book.count() == 1);
        CHECK(book.read(7, 3, kNone, 1.001).state == drawn_slots::kWaiting);
        std::vector<uint32_t> wanted;
        book.wanted(1.016, &wanted);
        CHECK(wanted == std::vector<uint32_t>{7});
        book.copied(7, nullptr, layout(), 1.016);
        CHECK(book.read(7, 3, kNone, 1.017).state == drawn_slots::kNotHere);
        copy(book, 7, body(100, 5, -20), 1.032);
        CHECK(book.read(7, 4, kNone, 1.033).state == drawn_slots::kNoSlot);
        CHECK(book.read(7, 35, kNone, 1.033).state == drawn_slots::kNoSlot);
        CHECK(book.read(7, 900, kNone, 1.033).state == drawn_slots::kNoSlot);
        const auto a = book.read(7, 3, kNone, 1.052);
        CHECK(a.state == drawn_slots::kDrawn && a.size == sizeof a);
        CHECK(near(a.at[0], 100) && near(a.at[1], 7) && near(a.at[2], -19));
        CHECK(near(a.age, 0.020));
        CHECK(a.velocity[0] == 0 && a.velocity[1] == 0 && a.velocity[2] == 0);  // one copy: no speed
        // a quarter turn about up: right is -z, forward is +x, so the turn is +90 degrees about y
        CHECK(near(a.turn[0], 0) && near(a.turn[1], std::sqrt(0.5)) && near(a.turn[2], 0) && near(a.turn[3], std::sqrt(0.5)));
    }
    {  // an offset goes along the joint's axes, and with the body's scale
        Book book;
        book.read(7, 3, kNone, 1.0);
        copy(book, 7, body(0, 0, 0, 2), 1.0);
        const float off[3] = {0.5f, 0.25f, 0.125f};  // right (-z), up (+y), forward (+x)
        const auto a = book.read(7, 3, off, 1.0);
        CHECK(near(a.at[0], 0.25) && near(a.at[1], 4.5) && near(a.at[2], 2 - 1.0));
    }
    {  // a speed is what the point moved over the last 50 to 100 ms; a body put elsewhere has none; neither has one long unseen
        Book book;
        book.read(7, 3, kNone, 0.0);
        double t = 0;
        for (int i = 0; i <= 30; ++i, t = i * 0.016) copy(book, 7, body(10 * t, 0, 0), t);  // 10 m/s along x
        auto a = book.read(7, 3, kNone, t);
        CHECK(near(a.velocity[0], 10, 0.01) && near(a.velocity[1], 0) && near(a.velocity[2], 0));
        copy(book, 7, body(10 * t + 300, 0, 0), t);  // teleported
        a = book.read(7, 3, kNone, t);
        CHECK(near(a.at[0], 10 * t + 300) && a.velocity[0] == 0);
        copy(book, 7, body(10 * t + 300.16, 0, 0), t + 0.016);
        a = book.read(7, 3, kNone, t + 0.016);
        CHECK(near(a.velocity[0], 10, 0.01));
        copy(book, 7, body(10 * t + 310, 0, 0), t + 1.0);  // a second without a copy
        a = book.read(7, 3, kNone, t + 1.0);
        CHECK(a.velocity[0] == 0);
        // a fast flier is not a teleport: 60 m/s at 30 steps a second
        for (int i = 1; i <= 4; ++i) copy(book, 7, body(10 * t + 310 + 2.0 * i, 0, 0), t + 1.0 + i / 30.0);
        CHECK(near(book.read(7, 3, kNone, t + 1.2).velocity[0], 60, 0.1));
        // gone and back: no speed from where it was before
        book.copied(7, nullptr, layout(), t + 1.2);
        CHECK(book.read(7, 3, kNone, t + 1.2).state == drawn_slots::kNotHere);
        copy(book, 7, body(0, 0, 0), t + 1.216);
        CHECK(book.read(7, 3, kNone, t + 1.216).velocity[0] == 0);
    }
    {  // a body nobody asks about is dropped; a full list gives up the one asked longest ago
        Book book;
        std::vector<uint32_t> wanted;
        for (uint32_t id = 1; id <= Book::kBodies; ++id) book.read(id, 3, kNone, 10.0 + id * 0.001);
        CHECK(book.count() == Book::kBodies);
        book.read(1, 3, kNone, 11.0);
        book.read(500, 3, kNone, 11.0);  // 2 was asked longest ago
        book.wanted(11.0, &wanted);
        CHECK(wanted.size() == Book::kBodies);
        CHECK(std::find(wanted.begin(), wanted.end(), 2u) == wanted.end());
        CHECK(std::find(wanted.begin(), wanted.end(), 1u) != wanted.end());
        book.wanted(12.9, &wanted);
        CHECK((wanted == std::vector<uint32_t>{1, 500}));
        book.wanted(13.1, &wanted);
        CHECK(wanted.empty() && book.count() == 0);
        book.copied(1, body(0, 0, 0).data(), layout(), 13.1);  // a late copy of a dropped body: nothing
        CHECK(book.count() == 0);
        book.read(3, 3, kNone, 14.0);
        book.clear();
        CHECK(book.count() == 0);
    }
    std::printf("drawn slots: %d checks, %d failed\n", checks, failed);
    return failed ? 1 : 0;
}
