// SPDX-License-Identifier: MIT
// kiln.nightlight's arithmetic (../night.h) over plain buffers laid out as client 27410447 lays its blocks out. No game.
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdio>
#include <cstring>
#include <limits>
#include <tuple>

#include "night.h"

namespace {

int g_failed = 0;
#define CHECK(x)                                                    \
    do {                                                            \
        if (!(x)) {                                                 \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #x); \
            ++g_failed;                                             \
        }                                                           \
    } while (0)

bool near(float a, float b) { return std::fabs(a - b) <= 1e-5f * std::max(1.0f, std::fabs(b)); }

knl::Offsets offsets() {
    knl::Offsets o;
    o.light_active = 0x0c, o.light_clouds = 0x58, o.light_moon = 0x40, o.light_sun_fade = 0x70, o.light_moon_fade = 0x80;
    o.factors_sky = 0x24;
    o.eye_bins = 0x60, o.eye_average = 0x24, o.eye_main = 0x3c, o.eye_second = 0x40, o.eye_inverse = 0x44, o.eye_automatic = 0x461;
    o.fog_glow = 0xe4;
    return o;
}

// The game's memory as one buffer: addresses are offsets into it plus kBase. `fail_reads` / `fail_writes` from that call on.
struct Memory {
    static constexpr uintptr_t kBase = 0x100000;
    std::array<uint8_t, 0x1000> bytes{};
    int reads = 0, writes = 0, fail_reads = -1, fail_writes = -1;

    bool read(uintptr_t at, void* out, size_t n) {
        if (reads++ == fail_reads || at < kBase || at - kBase + n > bytes.size()) return false;
        std::memcpy(out, bytes.data() + (at - kBase), n);
        return true;
    }
    bool write(uintptr_t at, const void* in, size_t n) {
        if (writes == fail_writes || at < kBase || at - kBase + n > bytes.size()) return false;
        ++writes;
        std::memcpy(bytes.data() + (at - kBase), in, n);
        return true;
    }
    void f(size_t at, float v) { std::memcpy(bytes.data() + at, &v, 4); }
    float f(size_t at) const {
        float v;
        std::memcpy(&v, bytes.data() + at, 4);
        return v;
    }
    void u(size_t at, uint32_t v) { std::memcpy(bytes.data() + at, &v, 4); }
    uint32_t u(size_t at) const {
        uint32_t v;
        std::memcpy(&v, bytes.data() + at, 4);
        return v;
    }
    void colour(size_t at, float r, float g, float b) { f(at, r), f(at + 4, g), f(at + 8, b); }
};

// A light block with every float it has set to something, then the parts Kiln reads.
Memory light(float sun_fade, float moon_fade) {
    Memory m;
    for (size_t at = 0; at < 0x90; at += 4) m.f(at, 0.5f + static_cast<float>(at) / 1000);
    m.colour(0x0c, 0.1f, 0.2f, 0.4f);   // active
    m.colour(0x40, 0.8f, 0.6f, 0.2f);   // the moon's, without its fade
    m.colour(0x58, 1.0f, 2.0f, 3.0f);   // the clouds'
    m.f(0x70, sun_fade);
    m.f(0x80, moon_fade);
    return m;
}

knl::Values values(float moon, float sky, float ambient, float fog, float eye_limit = 0) {
    knl::Values v;
    CHECK(knl::target(moon, sky, ambient, fog, eye_limit, &v));
    return v;
}

bool same_but(const Memory& a, const Memory& b, std::initializer_list<std::pair<size_t, size_t>> changed) {
    for (size_t i = 0; i < a.bytes.size(); ++i) {
        bool allowed = false;
        for (const auto& [at, n] : changed) allowed |= i >= at && i < at + n;
        if (!allowed && a.bytes[i] != b.bytes[i]) {
            std::printf("  byte %#zx changed\n", i);
            return false;
        }
    }
    return true;
}

void targets() {
    knl::Values v;
    const float nan = std::numeric_limits<float>::quiet_NaN(), inf = std::numeric_limits<float>::infinity();
    for (const float bad : {nan, inf, -inf, -0.5f}) {
        CHECK(!knl::target(bad, 1, 1, 1, 0, &v));
        CHECK(!knl::target(1, bad, 1, 1, 0, &v));
        CHECK(!knl::target(1, 1, bad, 1, 0, &v));
        CHECK(!knl::target(1, 1, 1, bad, 0, &v));
    }
    CHECK(!knl::target(1, 1, 1, 1, nan, &v));
    CHECK(!knl::target(1, 1, 1, 1, inf, &v));
    CHECK(knl::target(3, 4, 5, 6, 0, &v));  // brighter nights are allowed
    CHECK(v.moon == 3 && v.sky == 4 && v.ambient == 5 && v.fog_glow == 6);
    CHECK(v.eye_share == 0);  // nothing is darkened: the eye is left alone
    CHECK(v.eye_limit == knl::kDefaultEyeLimit);
    CHECK(knl::target(1, 1, 1, 1, -1, &v) && v.eye_share == 0 && v.eye_limit == knl::kDefaultEyeLimit);
    CHECK(knl::changes_nothing(v));
    CHECK(knl::target(1, 1, 1, 1, 1.5f, &v) && v.eye_limit == 1.5f && v.eye_share == 1);  // a named limit applies in full
    CHECK(!knl::changes_nothing(v));

    CHECK(v.eye_least == 0);

    // Kiln's own limit leaves the part of the exposure that the darkest part of the picture keeps of its light
    CHECK(values(1, 1, 1, 1).eye_share == 0 && values(1, 1, 1, 1).eye_least == 1);
    for (const knl::Values& one : {values(0.75f, 1, 1, 1), values(1, 0.75f, 1, 1), values(1, 1, 0.75f, 1)})
        CHECK(one.eye_share == 1 && one.eye_least == 0.75f);
    CHECK(values(1, 0.5f, 0.5f, 1).eye_least == 0.25f);  // the ambient light is made from the sky's
    CHECK(values(3, 0.5f, 1, 1).eye_least == 0.5f && values(0.5f, 3, 1, 1).eye_least == 0.5f);
    CHECK(values(0, 0, 0, 0).eye_share == 1 && values(0, 0, 0, 0).eye_least == 0);
    CHECK(values(1, 1, 1, 0).eye_share == 0);  // the fog's glow alone does not hold the eye back
}

void easing() {
    knl::Ease e;
    CHECK(knl::changes_nothing(e.at(0)));
    e.set(values(0, 0.5f, 1, 1), 10, 4);
    CHECK(knl::changes_nothing(e.at(10)));
    CHECK(near(e.at(12).moon, 0.5f) && near(e.at(12).sky, 0.75f) && e.at(12).ambient == 1);
    CHECK(e.at(14).moon == 0 && e.at(14).sky == 0.5f && e.at(100).moon == 0);
    // a new target half way starts from the values drawn then
    e.set(values(1, 1, 1, 1), 12, 2);
    CHECK(near(e.at(12).moon, 0.5f));
    CHECK(near(e.at(13).moon, 0.75f));
    CHECK(knl::changes_nothing(e.at(14)));  // exactly: a released night is the game's, byte for byte
    e.set(values(0.3f, 0.3f, 1, 1), 20, 0);
    CHECK(e.at(20).moon == 0.3f);
    // the same night again (a retry until the hooks are placed) does not start the way over
    e = knl::Ease{};
    e.set(values(0, 1, 1, 1), 0, 10);
    for (double t = 0.5; t <= 9.5; t += 0.5) e.set(values(0, 1, 1, 1), t, 10);
    CHECK(near(e.at(5).moon, 0.5f) && e.at(10).moon == 0);
    // but asked for quicker, it gets there quicker
    e = knl::Ease{};
    e.set(values(0, 1, 1, 1), 0, 10);
    e.set(values(0, 1, 1, 1), 5, 1);
    CHECK(near(e.at(5).moon, 0.5f) && near(e.at(5.5).moon, 0.25f) && e.at(6).moon == 0);
    e.set(values(0, 1, 1, 1), 7, 0);
    CHECK(e.at(7).moon == 0);
}

void moon_light() {
    const knl::Offsets o = offsets();
    const knl::Values v = values(0.5f, 0.25f, 1, 1);
    knl::Frame frame;
    float night = -1;
    {  // full night: the active light and the clouds are the moon's
        Memory m = light(0, 1);
        const Memory before = m;
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Ok);
        CHECK(night == 1 && frame.night == 1 && frame.sky_pending && frame.eye_pending);
        CHECK(near(m.f(0x0c), 0.05f) && near(m.f(0x10), 0.1f) && near(m.f(0x14), 0.2f));
        CHECK(near(m.f(0x40), 0.2f) && near(m.f(0x44), 0.15f) && near(m.f(0x48), 0.05f));
        CHECK(near(m.f(0x58), 0.5f) && near(m.f(0x5c), 1.0f) && near(m.f(0x60), 1.5f));
        CHECK(same_but(before, m, {{0x0c, 12}, {0x40, 12}, {0x58, 12}}));
    }
    {  // inside the 3 degrees: the active light is the faded moon, the clouds still have the sun, the sky goes part of the way
        Memory m = light(0, 0.5f);
        const Memory before = m;
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Ok);
        CHECK(near(m.f(0x0c), 0.05f));
        CHECK(near(m.f(0x40), 0.8f * 0.625f));  // half way from 1 to 0.25
        CHECK(same_but(before, m, {{0x0c, 12}, {0x40, 12}}));
    }
    for (const float sun : {1.0f, 0.4f, 0.0f}) {  // the day: nothing
        Memory m = light(sun, 0);
        const Memory before = m;
        CHECK(knl::on_light(m, Memory::kBase, o, values(0, 0, 0, 0), &frame, &night) == knl::Result::Ok);
        CHECK(night == 0 && m.writes == 0 && m.bytes == before.bytes);
        CHECK(frame.eye_pending);  // the eye's numbers are read by day too
    }
    {  // the game's fades never overlap; where both were above 0 the active light is still the sun's and stays
        Memory m = light(0.4f, 0.5f);
        const Memory before = m;
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Ok);
        CHECK(same_but(before, m, {{0x40, 12}}));
    }
    {  // the game's own values at night: byte for byte, and nothing read that isn't needed
        Memory m = light(0, 1);
        const Memory before = m;
        CHECK(knl::on_light(m, Memory::kBase, o, values(1, 1, 1, 1), &frame, &night) == knl::Result::Ok);
        CHECK(m.writes == 0 && m.bytes == before.bytes && night == 1);
    }
    {  // a strength far above 1 is allowed (Kiln warns once): what is written stays a colour, never infinite
        Memory m = light(0, 1);
        CHECK(knl::on_light(m, Memory::kBase, o, values(1e35f, 1e35f, 1e35f, 1e35f), &frame, &night) == knl::Result::Ok);
        for (const size_t at : {0x0cu, 0x10u, 0x14u, 0x40u, 0x44u, 0x48u, 0x58u, 0x5cu, 0x60u})
            CHECK(std::isfinite(m.f(at)) && m.f(at) <= 1e7f);
        Memory sky;
        sky.colour(0x24, 0.2f, 0.4f, 0.6f);
        CHECK(knl::on_sky(sky, Memory::kBase, o, &frame) == knl::Result::Ok);
        for (const size_t at : {0x24u, 0x28u, 0x2cu}) CHECK(std::isfinite(sky.f(at)) && sky.f(at) <= 1e7f);
    }
    for (const float bad : {1.5f, -0.1f, std::numeric_limits<float>::quiet_NaN()}) {  // not a fade: not this block
        Memory m = light(0, bad);
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Strange);
        CHECK(m.writes == 0 && !frame.sky_pending && !frame.eye_pending);
        Memory s = light(bad, 0);
        CHECK(knl::on_light(s, Memory::kBase, o, v, &frame, &night) == knl::Result::Strange);
    }
    for (const size_t at : {0x0cu, 0x44u, 0x60u}) {  // a colour that can't be one: nothing is written
        Memory m = light(0, 1);
        m.f(at, std::numeric_limits<float>::infinity());
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Strange);
        CHECK(m.writes == 0);
    }
    for (int i = 0; i < 5; ++i) {  // each read failing
        Memory m = light(0, 1);
        m.fail_reads = i;
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Fault);
        CHECK(m.writes == 0);
    }
    for (int i = 0; i < 3; ++i) {  // each write failing
        Memory m = light(0, 1);
        m.fail_writes = i;
        CHECK(knl::on_light(m, Memory::kBase, o, v, &frame, &night) == knl::Result::Fault);
    }
}

void sky_light() {
    const knl::Offsets o = offsets();
    float night = 0;
    auto factors = [] {
        Memory m;
        for (size_t at = 0; at < 0x44; at += 4) m.f(at, 1.0f);
        m.colour(0x24, 0.2f, 0.4f, 0.6f);
        return m;
    };
    Memory block = light(0, 0.5f);
    knl::Frame frame;
    CHECK(knl::on_light(block, Memory::kBase, o, values(1, 1, 0.5f, 1), &frame, &night) == knl::Result::Ok);
    Memory m = factors();
    const Memory before = m;
    CHECK(knl::on_sky(m, Memory::kBase, o, &frame) == knl::Result::Ok);
    CHECK(near(m.f(0x24), 0.15f) && near(m.f(0x28), 0.3f) && near(m.f(0x2c), 0.45f));
    CHECK(same_but(before, m, {{0x24, 12}}));
    Memory again = factors();  // once per picture: factors without a world light before them are left alone
    CHECK(knl::on_sky(again, Memory::kBase, o, &frame) == knl::Result::Ok);
    CHECK(again.writes == 0 && again.reads == 0);
    knl::Frame none;
    CHECK(knl::on_sky(again, Memory::kBase, o, &none) == knl::Result::Ok && again.reads == 0);
    // a picture of the world without an eye (the game skips a missing one), then an icon's: the icon's eye is not the night's
    block = light(0, 1);
    CHECK(knl::on_light(block, Memory::kBase, o, values(0, 0, 1, 1), &frame, &night) == knl::Result::Ok);
    CHECK(knl::on_sky(again, Memory::kBase, o, &frame) == knl::Result::Ok && frame.eye_pending);
    CHECK(knl::on_sky(again, Memory::kBase, o, &frame) == knl::Result::Ok && !frame.eye_pending);

    block = light(1, 0);  // by day
    CHECK(knl::on_light(block, Memory::kBase, o, values(1, 1, 0, 1), &frame, &night) == knl::Result::Ok);
    CHECK(knl::on_sky(again, Memory::kBase, o, &frame) == knl::Result::Ok && again.writes == 0);
    block = light(0, 1);
    CHECK(knl::on_light(block, Memory::kBase, o, values(0, 0, 1, 1), &frame, &night) == knl::Result::Ok);
    CHECK(knl::on_sky(again, Memory::kBase, o, &frame) == knl::Result::Ok && again.writes == 0);  // ambient 1

    block = light(0, 1);
    CHECK(knl::on_light(block, Memory::kBase, o, values(1, 1, 0, 1), &frame, &night) == knl::Result::Ok);
    Memory bad = factors();
    bad.f(0x28, -1);
    CHECK(knl::on_sky(bad, Memory::kBase, o, &frame) == knl::Result::Strange && bad.writes == 0);
}

knl::Frame picture(const knl::Values& v, float night) {
    Memory block = light(night > 0 ? 0.0f : 1.0f, night);
    knl::Frame frame;
    float seen = 0;
    CHECK(knl::on_light(block, Memory::kBase, offsets(), v, &frame, &seen) == knl::Result::Ok);
    return frame;
}

void shelter() {
    const auto dim = values(0, 0, 1, 0), named = values(0, 0, 1, 0, knl::kDefaultEyeLimit);
    CHECK(!knl::same(dim, named));  // same numbers outdoors, different requests under a roof
    CHECK(knl::limit_for(dim, -1) == knl::kDefaultEyeLimit);
    CHECK(knl::limit_for(dim, 1) == knl::kDefaultEyeLimit);
    CHECK(near(knl::limit_for(dim, 0), 12.4f));
    CHECK(knl::limit_for(named, 0) == knl::kDefaultEyeLimit);
    knl::Ease ease;
    ease.set(dim, 0, 2);
    CHECK(near(knl::limit_for(ease.at(1), 0), 12.4f));
    ease.set({}, 2, 2);
    CHECK(near(knl::limit_for(ease.at(3), 0), 12.4f));
    ease.set(dim, 4, 0);
    ease.set(named, 5, 2);
    CHECK(near(knl::limit_for(ease.at(6), 0), (12.4f + knl::kDefaultEyeLimit) / 2));
    CHECK(near(knl::limit_for(ease.at(7), 0), knl::kDefaultEyeLimit));
}

void histogram() {
    const knl::Offsets o = offsets();
    auto eye = [] {
        Memory m;
        for (size_t i = 0; i < 256; ++i) m.u(0x60 + 4 * i, static_cast<uint32_t>(10 + i));
        m.u(0x60, 1000);
        return m;
    };
    {
        Memory m = eye();
        const Memory before = m;
        float black = -1;
        CHECK(knl::on_eye_histogram(m, Memory::kBase, o, picture(values(0, 0, 1, 1), 1), &black) == knl::Result::Ok);
        CHECK(near(black, 1000.0f / 36190.0f));  // as the game counted it
        CHECK(m.u(0x60) == 0 && m.u(0x64) == 1011);
        CHECK(same_but(before, m, {{0x60, 8}}));
    }
    {  // A vault keeps the game's bins even during a fade. A mod's own limit keeps its old behaviour.
        knl::Ease ease;
        ease.set(values(0, 0, 1, 0), 0, 2);
        for (const auto& v : {ease.at(1), ease.at(2), values(0, 0, 1, 0, 5)}) {
            Memory m = eye();
            float black = -1;
            auto frame = picture(v, 1);
            frame.open_sky = 0;
            CHECK(knl::on_eye_histogram(m, Memory::kBase, o, frame, &black) == knl::Result::Ok);
            CHECK(m.u(0x60) == (v.by_sky > 0 ? 1000u : 0u));
        }
    }
    {  // part of the way with the night and with the darkening
        Memory m = eye();
        float black = -1;
        CHECK(knl::on_eye_histogram(m, Memory::kBase, o, picture(values(0, 0, 1, 1), 0.5f), &black) == knl::Result::Ok);
        CHECK(m.u(0x60) == 500 && m.u(0x64) == 511);
        Memory part = eye();
        CHECK(knl::on_eye_histogram(part, Memory::kBase, o, picture(values(0.75f, 1, 1, 1), 1), &black) == knl::Result::Ok);
        CHECK(part.u(0x60) == 750 && part.u(0x64) == 261);
    }
    for (const auto& frame : {picture(values(1, 1, 1, 1), 1), picture(values(0, 0, 0, 0), 0), picture(values(2, 2, 2, 2), 1),
                              picture(values(1, 1, 1, 1, 1.0f), 1), knl::Frame{}}) {
        Memory m = eye();
        float black = -1;
        CHECK(knl::on_eye_histogram(m, Memory::kBase, o, frame, &black) == knl::Result::Ok);
        CHECK(m.writes == 0 && (black >= 0) == frame.eye_pending);
    }
    float black = -1;
    Memory empty;  // the game leaves it out as well
    CHECK(knl::on_eye_histogram(empty, Memory::kBase, o, picture(values(0, 0, 0, 0), 1), &black) == knl::Result::Ok);
    CHECK(empty.writes == 0 && black == -1);
    Memory full = eye();
    full.u(0x60, 10), full.u(0x64, UINT32_MAX - 5);
    CHECK(knl::on_eye_histogram(full, Memory::kBase, o, picture(values(0, 0, 0, 0), 1), &black) == knl::Result::Strange);
    CHECK(full.writes == 0);
    Memory broken = eye();
    broken.fail_reads = 0;
    CHECK(knl::on_eye_histogram(broken, Memory::kBase, o, picture(values(0, 0, 0, 0), 1), &black) == knl::Result::Fault);
    broken = eye();
    broken.fail_writes = 0;
    CHECK(knl::on_eye_histogram(broken, Memory::kBase, o, picture(values(0, 0, 0, 0), 1), &black) == knl::Result::Fault);
}

Memory exposure(float average, float main, float second, uint8_t automatic = 1) {
    Memory m;
    m.f(0x24, average);
    m.f(0x3c, main);
    m.f(0x40, second);
    m.f(0x44, 1.0f / main);
    m.bytes[0x461] = automatic;
    return m;
}

void eye_done() {
    const knl::Offsets o = offsets();
    CHECK(knl::limited(8, 2, 0, 0) == 8);
    CHECK(knl::limited(8, 2, 1, 0) == 2);
    CHECK(near(knl::limited(8, 2, 0.5f, 0), 4));  // half way in stops
    CHECK(knl::limited(1, 2, 1, 0) == 1);         // never above the game's
    CHECK(knl::limited(8, 0, 1, 0) == 8);
    CHECK(knl::limited(8, 2, 1, 0.5f) == 4 && knl::limited(8, 2, 1, 0.1f) == 2);  // at least that part of the game's
    CHECK(knl::limited(8, 2, 1, 1) == 8 && knl::limited(1, 2, 1, 0.5f) == 1);
    {  // Kiln's own limit starts without a jump: a hold just under 1 changes next to nothing, however dark the place
        knl::Frame frame = picture(values(0.98f, 0.98f, 1, 1), 1);
        Memory m = exposure(-10, 12.4f, 3.6f);
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(near(seen.used, 12.4f * 0.98f) && near(m.f(0x44), 1 / (12.4f * 0.98f)) && m.f(0x40) == 3.6f);
        // and comes in with the night: half of it at half the moon's fade
        frame = picture(values(0.5f, 0.5f, 1, 1), 0.5f);
        m = exposure(-10, 12.4f, 3.6f);
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok && near(seen.used, 12.4f * 0.75f));
    }
    {  // a limit next to nothing: the inverse is the game's 1, not infinite
        knl::Frame frame = picture(values(1, 1, 1, 1, 1e-39f), 1);
        Memory m = exposure(-8, 6.71f, 3.62f);
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(m.f(0x3c) == 1e-39f && m.f(0x44) == 1);
    }
    {
        knl::Frame frame = picture(values(0.25f, 0.25f, 1, 1), 1);
        Memory m = exposure(-8, 6.71f, 3.62f);
        const Memory before = m;
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(m.f(0x3c) == knl::kDefaultEyeLimit && m.f(0x40) == 3.62f);  // the second is the game's own already
        CHECK(near(m.f(0x44), 1.0f / knl::kDefaultEyeLimit));
        CHECK(same_but(before, m, {{0x3c, 4}, {0x44, 4}}));
        CHECK(seen.known && seen.average == -8 && seen.exposure == 6.71f && seen.used == knl::kDefaultEyeLimit);
        // once per picture
        Memory again = exposure(-8, 6.71f, 3.62f);
        knl::EyeSeen nothing;
        CHECK(knl::on_eye_done(again, Memory::kBase, o, &frame, &nothing) == knl::Result::Ok);
        CHECK(again.reads == 0 && !nothing.known);
    }
    {  // a named limit, and an exposure already under it
        knl::Frame frame = picture(values(1, 1, 1, 1, 5.0f), 1);
        Memory m = exposure(-7, 3.62f, 8.0f);
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(m.f(0x3c) == 3.62f && m.f(0x40) == 5.0f && seen.used == 3.62f);
        CHECK(m.writes == 1);
    }
    for (const float night : {0.0f, 1.0f}) {  // the day, and the game's own night: read, never written
        knl::Frame frame = picture(night > 0 ? values(1, 1, 1, 1) : values(0, 0, 0, 0), night);
        Memory m = exposure(-6, 1.96f, 1.96f);
        const Memory before = m;
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(m.writes == 0 && m.bytes == before.bytes && seen.known && seen.exposure == 1.96f && seen.used == 1.96f);
    }
    {  // a fixed exposure is not the eye's
        knl::Frame frame = picture(values(0, 0, 0, 0), 1);
        Memory m = exposure(-9, 12.4f, 3.6f, 0);
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Ok);
        CHECK(m.writes == 0 && seen.used == 12.4f);
    }
    const std::tuple<float, float, float, uint8_t> strange[] = {
        {std::numeric_limits<float>::quiet_NaN(), 1.0f, 1.0f, 1}, {-500.0f, 1.0f, 1.0f, 1}, {-7.0f, 0.0f, 1.0f, 1},
        {-7.0f, -2.0f, 1.0f, 1}, {-7.0f, 1.0f, std::numeric_limits<float>::infinity(), 1}, {-7.0f, 1.0f, 1.0f, 7}};
    for (const auto& [average, main, second, flag] : strange) {
        knl::Frame frame = picture(values(0, 0, 0, 0), 1);
        Memory m = exposure(average, main ? main : 1, second, flag);
        if (!main) m.f(0x3c, 0);
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Strange);
        CHECK(m.writes == 0 && !seen.known);
    }
    for (int i = 0; i < 4; ++i) {
        knl::Frame frame = picture(values(0, 0, 0, 0), 1);
        Memory m = exposure(-9, 12.4f, 3.6f);
        m.fail_reads = i;
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Fault && m.writes == 0);
    }
    for (int i = 0; i < 3; ++i) {
        knl::Frame frame = picture(values(0, 0, 0, 0), 1);
        Memory m = exposure(-9, 12.4f, 5.0f);  // a second one above the limit, so all three are written
        m.fail_writes = i;
        knl::EyeSeen seen;
        CHECK(knl::on_eye_done(m, Memory::kBase, o, &frame, &seen) == knl::Result::Fault);
    }
}

void fog() {
    const knl::Offsets o = offsets();
    auto object = [] {
        Memory m;
        for (size_t at = 0; at < 0x200; at += 4) m.f(at, 1.0f);
        m.colour(0xe4, 0.4f, 0.8f, 1.2f);
        return m;
    };
    Memory m = object();
    const Memory before = m;
    CHECK(knl::on_fog_glow(m, Memory::kBase, o, 1, 0.5f) == knl::Result::Ok);
    CHECK(near(m.f(0xe4), 0.2f) && near(m.f(0xe8), 0.4f) && near(m.f(0xec), 0.6f));
    CHECK(same_but(before, m, {{0xe4, 12}}));
    Memory day = object();
    CHECK(knl::on_fog_glow(day, Memory::kBase, o, 0, 0) == knl::Result::Ok && day.reads == 0);
    CHECK(knl::on_fog_glow(day, Memory::kBase, o, -1, 0) == knl::Result::Ok && day.reads == 0);  // no picture seen
    CHECK(knl::on_fog_glow(day, Memory::kBase, o, 1, 1) == knl::Result::Ok && day.reads == 0);
    Memory bad = object();
    bad.f(0xe8, std::numeric_limits<float>::quiet_NaN());
    CHECK(knl::on_fog_glow(bad, Memory::kBase, o, 1, 0) == knl::Result::Strange && bad.writes == 0);
    Memory broken = object();
    broken.fail_reads = 0;
    CHECK(knl::on_fog_glow(broken, Memory::kBase, o, 1, 0) == knl::Result::Fault);
}

void offsets_check() {
    CHECK(knl::light_offsets_ok(offsets()) && knl::fog_offsets_ok(offsets()));
    for (uint32_t knl::Offsets::*field :
         {&knl::Offsets::light_active, &knl::Offsets::light_clouds, &knl::Offsets::light_moon, &knl::Offsets::light_sun_fade,
          &knl::Offsets::light_moon_fade, &knl::Offsets::factors_sky, &knl::Offsets::eye_bins, &knl::Offsets::eye_average,
          &knl::Offsets::eye_main, &knl::Offsets::eye_second, &knl::Offsets::eye_inverse}) {
        knl::Offsets o = offsets();
        o.*field += 1;  // not where a float is
        CHECK(!knl::light_offsets_ok(o));
        o = offsets();
        o.*field = 0x4000;
        CHECK(!knl::light_offsets_ok(o));
    }
    knl::Offsets o = offsets();
    o.fog_glow = 0;
    CHECK(!knl::fog_offsets_ok(o));
}

}  // namespace

int main() {
    targets();
    easing();
    moon_light();
    sky_light();
    shelter();
    histogram();
    eye_done();
    fog();
    offsets_check();
    if (g_failed) {
        std::printf("test_night: %d check(s) FAILED\n", g_failed);
        return 1;
    }
    std::printf("test_night: all checks passed\n");
    return 0;
}
