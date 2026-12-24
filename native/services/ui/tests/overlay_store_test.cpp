// SPDX-License-Identifier: MIT
// Host tests for the overlay's images, table pages and bindless slots (overlay_store_core.h) over a fake game. The fake
// holds the lifetime rules on every call, so a random run of changes checks them as much as the written cases do:
//   - nothing is bound before the frame that carried its copy has completed;
//   - an image is never written while a slot shows it, or while a frame that could read it is in flight;
//   - an image is never released while a slot shows it, or while a frame that could read it is in flight.
#include <algorithm>
#include <atomic>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <map>
#include <mutex>
#include <new>
#include <string>
#include <thread>
#include <vector>

#include "overlay_store_core.h"

using namespace kui::ovstore;

namespace {

std::atomic<int> g_checks{0};
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++g_checks;                                                              \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            std::exit(1);                                                        \
        }                                                                        \
    } while (0)

constexpr uintptr_t kOwner = 0x1000, kDevice = 0x2000;

struct Image {
    uint32_t w = 0, h = 0, mips = 0, format = 0;
    std::vector<uint8_t> memory;
    uint64_t pitch = 0;
    uint64_t copied_at = 0;    // the frame its newest copy was queued in (0: never)
    uint64_t unbound_at = 0;   // the frame it last left a slot
    int shown = 0;             // slots showing it
    bool released = false;
};

struct Fake final : Engine {
    std::mutex mu;
    uint64_t next = 10, completed = 9;
    std::map<uint64_t, Image> images;
    std::map<uint32_t, uint64_t> slots;  // bindless slot -> image
    uint64_t serial = 0;
    uint32_t range_base = 26632, ranges = 0, binds = 0, allocations = 0, releases = 0;  // allocations: asked for
    bool full = false, no_room = false, no_image = false, fault_bind = false;
    uint32_t room = ~0u, used = 0;  // colour images one frame's upload heap holds
    int logs = 0;
    std::vector<std::pair<int, std::string>> log_lines;
    bool no_memory = false;  // decode finds none

    void frame(uint64_t lag = 1) {  // the render thread's clock moves on
        std::lock_guard lk(mu);
        used = 0;
        ++next;
        if (next - 1 > completed + lag) completed = next - 1 - lag;
    }
    bool clock(uint64_t* n, uint64_t* c) override {
        std::lock_guard lk(mu);
        *n = next;
        *c = completed;
        return true;
    }
    // a "PNG" of this test: 'F', width, height, then the fill colour
    bool decode(const void* png, size_t size, std::vector<uint8_t>* rgba, uint32_t* w, uint32_t* h) override {
        const auto* b = static_cast<const uint8_t*>(png);
        if (size < 8 || b[0] != 'F') return false;
        if (no_memory) throw std::bad_alloc();
        uint16_t side[2];
        std::memcpy(side, b + 1, 4);
        *w = side[0];
        *h = side[1];
        rgba->resize(size_t{*w} * *h * 4);
        for (size_t i = 0; i < rgba->size(); ++i) (*rgba)[i] = b[5 + (i & 3) % (size - 5)];
        return true;
    }
    Call allocate(uintptr_t owner, uint32_t w, uint32_t h, uint32_t mips, uint32_t format, ImageRef* out) override {
        std::lock_guard lk(mu);
        CHECK(owner != 0 && w && h && mips);
        ++allocations;
        if (no_image) return Call::failed;
        Image& i = images[++serial];
        i.w = w;
        i.h = h;
        i.mips = mips;
        i.format = format;
        size_t bytes = 0;
        for (uint32_t k = 0; k < mips; ++k) bytes += size_t{std::max(1u, w >> k)} * std::max(1u, h >> k) * (format == kFormatTable ? 16 : 4);
        // one level: rows may be padded, as the game's answer may be; more: tight, and the pitch reads 0
        i.pitch = mips == 1 ? (size_t{w} * (format == kFormatTable ? 16 : 4) + 255) / 256 * 256 : 0;
        i.memory.assign(mips == 1 ? i.pitch * h : bytes, 0xCD);
        out->lo = serial;
        return Call::ok;
    }
    Call upload(uintptr_t, const ImageRef& ref, Mapped* out) override {
        std::lock_guard lk(mu);
        Image& i = images.at(ref.lo);
        CHECK(!i.released);
        CHECK(!i.shown);                     // never written while a slot shows it
        CHECK(completed >= i.unbound_at);    // or while a frame that could still read it is in flight
        i.copied_at = next;
        if (no_room || (i.format == kFormatSrgb && used++ >= room)) return out->data = nullptr, Call::ok;
        out->data = i.memory.data();
        out->bytes = i.memory.size();
        out->pitch = i.pitch;
        return Call::ok;
    }
    Call release(uintptr_t, ImageRef* ref) override {
        std::lock_guard lk(mu);
        Image& i = images.at(ref->lo);
        CHECK(!i.released && !i.shown);
        CHECK(completed >= i.unbound_at);
        i.released = true;
        ++releases;
        *ref = {};
        return Call::ok;
    }
    Call range(uintptr_t device, uint32_t count, uint32_t* base, uint32_t* got) override {
        std::lock_guard lk(mu);
        CHECK(device == kDevice && count == kRangeSlots);
        ++ranges;
        if (full) return *base = 0, *got = 0, Call::ok;
        *base = range_base;
        *got = count;
        range_base += count;
        return Call::ok;
    }
    Call bind(uintptr_t owner, uint32_t slot, const ImageRef& ref) override {
        std::lock_guard lk(mu);
        CHECK(owner != 0);
        if (fault_bind) return Call::faulted;
        Image& i = images.at(ref.lo);
        CHECK(!i.released);
        CHECK(i.copied_at && completed >= i.copied_at);  // its copy has run
        if (const auto it = slots.find(slot); it != slots.end()) {
            Image& old = images.at(it->second);
            --old.shown;
            old.unbound_at = next;
        }
        slots[slot] = ref.lo;
        ++i.shown;
        ++binds;
        return Call::ok;
    }
    void log(int level, const char* msg) override {
        ++logs;
        std::lock_guard lk(mu);
        log_lines.emplace_back(level, msg ? msg : "");
    }

    const Image& at(uint32_t slot) const { return images.at(slots.at(slot)); }
    // a table image's texel, as the shader fetches it
    std::vector<float> texel(uint32_t slot, uint32_t x, uint32_t row) const {
        const Image& i = at(slot);
        CHECK(i.format == kFormatTable && i.w == kRowTexels && i.h == kRows && i.mips == 1);
        std::vector<float> out(4);
        std::memcpy(out.data(), i.memory.data() + i.pitch * row + x * 16, 16);
        return out;
    }
};

std::vector<uint8_t> png(uint16_t w, uint16_t h, uint8_t fill) {
    std::vector<uint8_t> out{'F', 0, 0, 0, 0, fill, fill, fill, 255};
    std::memcpy(out.data() + 1, &w, 2);
    std::memcpy(out.data() + 3, &h, 2);
    return out;
}

struct Rig {
    Fake game;
    Core core{game};
    uint64_t now = 1000;
    uintptr_t owner = kOwner;
    uint64_t heap = 0;
    Rig() { core.set_available(true, ""); }
    void step(int frames = 1, uint64_t ms = 16) {
        for (int k = 0; k < frames; ++k) {
            now += ms;
            core.pump({owner, kDevice, heap, now});
            core.ui_frame();
            game.frame();
        }
    }
    uint64_t image(KilnOwner who, const std::vector<uint8_t>& bytes) {
        uint64_t id = 0;
        CHECK(core.image_create(who, bytes.data(), bytes.size(), &id) == KILN_OK && id);
        return id;
    }
    bool settle(uint64_t key, uint32_t* slot, uint32_t* row) {
        for (int k = 0; k < 16 && !core.ref(key, slot, row); ++k) step();
        const bool ready = core.ref(key, slot, row);
        step(4);
        return ready;
    }
    // the layers of a character as the shader walks them
    std::vector<std::vector<float>> walk(uint32_t slot, uint32_t row) {
        const auto head = game.texel(slot, 0, row);
        std::vector<std::vector<float>> layers;
        int left = int(head[0]), at = 1, r = int(row), next = int(head[1]);
        for (; left > 0; --left) {
            if (at + 3 > int(kRowTexels)) {
                r = next;
                next = int(game.texel(slot, 0, r)[1]);
                at = 1;
            }
            std::vector<float> values;
            for (int t = 0; t < 3; ++t) {
                const auto v = game.texel(slot, at + t, r);
                values.insert(values.end(), v.begin(), v.end());
            }
            layers.push_back(values);
            at += 3;
        }
        return layers;
    }
};

Layer layer(uint64_t image, float strength = 1) {
    Layer l;
    l.image = image;
    l.from = l.to = strength;
    return l;
}

void mips_case() {
    // 4x2: an opaque red pair next to a transparent green pair. A smaller level keeps the red red.
    std::vector<uint8_t> px;
    for (int y = 0; y < 2; ++y)
        for (int x = 0; x < 4; ++x) {
            const bool red = x < 2;
            px.insert(px.end(), {uint8_t(red ? 200 : 0), uint8_t(red ? 0 : 255), 0, uint8_t(red ? 255 : 0)});
        }
    const Mips m = build_mips(px.data(), 4, 2);
    CHECK(m.levels == 3 && m.bytes.size() == 4 * 2 * 4 + 2 * 1 * 4 + 4);
    CHECK(m.offset(1) == 32 && m.offset(2) == 40);
    const uint8_t* l1 = m.bytes.data() + m.offset(1);
    CHECK(l1[0] == 200 && l1[1] == 0 && l1[3] == 255);  // the red half
    CHECK(l1[4] == 0 && l1[5] == 255 && l1[7] == 0);    // the transparent half keeps its colour, at no coverage
    const uint8_t* l2 = m.bytes.data() + m.offset(2);
    CHECK(l2[0] == 200 && l2[1] == 0 && l2[3] == 128);  // half covered, all red: the green doesn't bleed in
    const Mips one = build_mips(px.data(), 1, 1);
    CHECK(one.levels == 1 && one.bytes.size() == 4);
}

void order_and_contents() {
    Rig r;
    uint32_t slot = 0, row = 0;
    const uint64_t blood = r.image(1, png(8, 8, 200));
    Layer l = layer(blood, 0.5f);
    l.rgb[0] = 0.25f;
    l.opacity = 0.75f;
    l.cover = 0.6f;
    l.roughness = 0.2f;
    l.tile = 2.0f;
    l.softness = 0.1f;
    r.core.set(7, {l});
    CHECK(!r.core.ref(7, &slot, &row));
    r.core.pump({r.owner, kDevice, 0, r.now});  // the copies go into this frame
    r.core.ui_frame();
    CHECK(r.game.binds == 0);  // not before that frame has completed
    CHECK(r.settle(7, &slot, &row));
    const auto layers = r.walk(slot, row);
    CHECK(layers.size() == 1);
    const auto& v = layers[0];
    const Image& tex = r.game.at(uint32_t(v[0]));
    CHECK(tex.w == 8 && tex.h == 8 && tex.mips == 4 && tex.format == kFormatSrgb && tex.memory[0] == 200);
    CHECK(v[1] == 0.5f && v[2] == 0.5f && v[3] == 0.1f);
    CHECK(v[4] == 0.25f && v[5] == 1.0f && v[7] == 0.75f);
    CHECK(v[8] == 0.6f && v[9] == 0.2f && v[10] == 1.0f);
    CHECK(slot >= 26632 && uint32_t(v[0]) >= 26632 && uint32_t(v[0]) != slot);

    // a change rewrites another image of the ring and rebinds the same slot: the reference never changes
    const uint64_t first = r.game.slots.at(slot);
    for (int k = 0; k < 12; ++k) {
        l.from = l.to = 0.05f * float(k + 1);
        r.core.set(7, {l});
        r.step(4);
        uint32_t s2 = 0, r2 = 0;
        CHECK(r.core.ref(7, &s2, &r2) && s2 == slot && r2 == row);
        CHECK(r.walk(slot, row)[0][1] == l.to);
    }
    CHECK(r.game.slots.at(slot) != 0 && first != 0);
    size_t tables = 0;
    for (const auto& [id, image] : r.game.images) tables += image.format == kFormatTable;
    CHECK(tables <= kRing && tables >= 2);

    // a plain colour layer is a white image fading evenly
    Layer flat = layer(0, 1);
    r.core.set(7, {l, flat});
    r.step(8);
    const auto two = r.walk(slot, row);
    CHECK(two.size() == 2 && two[1][10] == 0.0f);
    CHECK(r.game.at(uint32_t(two[1][0])).w == 1);

    // cleared: its rows are written empty, so a mark that is left behind draws nothing
    r.core.set(7, {});
    r.step(8);
    CHECK(!r.core.ref(7, &slot, &row));
    CHECK(r.game.texel(slot, 0, row)[0] == 0.0f);
}

void fades() {
    Rig r;
    uint32_t slot = 0, row = 0;
    Layer l = layer(r.image(1, png(4, 4, 10)), 1);
    l.from = 0;
    l.to = 1;
    l.start_ms = r.now;
    l.fade_ms = 1000;
    r.core.set(1, {l});
    CHECK(r.settle(1, &slot, &row));
    const uint32_t before = r.game.binds;
    float last = 0;
    for (int k = 0; k < 100; ++k) {
        r.step(1, 16);
        const auto layers = r.walk(slot, row);
        const float s = layers.empty() ? 0.0f : layers[0][1];
        CHECK(s >= last);
        last = s;
    }
    CHECK(last == 1.0f);
    CHECK(r.game.binds - before <= 100 * 16 / kFadeStepMs + 2);  // at most about 30 table writes a second
    const uint32_t quiet = r.game.binds;
    r.step(20);
    CHECK(r.game.binds == quiet);  // a fade that ended writes nothing
}

void many_layers_and_owners() {
    Rig r;
    uint32_t slot = 0, row = 0;
    const uint64_t a = r.image(1, png(4, 4, 1)), b = r.image(2, png(4, 4, 2));
    std::vector<Layer> layers;
    for (int k = 0; k < 23; ++k) layers.push_back(layer(k % 2 ? b : a, float(k + 1) / 64.0f));
    r.core.set(5, layers);
    CHECK(r.settle(5, &slot, &row));
    auto got = r.walk(slot, row);
    CHECK(got.size() == 23);
    for (int k = 0; k < 23; ++k) CHECK(got[k][1] == float(k + 1) / 64.0f);
    // growing and shrinking keeps the first row, so the reference holds
    uint32_t s2 = 0, r2 = 0;
    layers.resize(9);
    r.core.set(5, layers);
    r.step(6);
    CHECK(r.core.ref(5, &s2, &r2) && s2 == slot && r2 == row && r.walk(slot, row).size() == 9);
    layers.resize(41, layer(a, 1));
    r.core.set(5, layers);
    r.step(6);
    CHECK(r.core.ref(5, &s2, &r2) && s2 == slot && r2 == row && r.walk(slot, row).size() == 41);
    // another owner's image goes with its owner; the layers that used it are no longer drawn
    r.core.owner_retired(2);
    r.step(12);
    for (const auto& v : r.walk(slot, row)) CHECK(r.game.at(uint32_t(v[0])).memory[0] == 1);
    CHECK(r.core.status().images == 1);
}

void sharing_and_release() {
    Rig r;
    uint32_t slot = 0, row = 0;
    const uint64_t a = r.image(1, png(16, 16, 9)), again = r.image(2, png(16, 16, 9));
    CHECK(a != again && r.core.status().images == 1);
    r.core.set(1, {layer(a)});
    CHECK(r.settle(1, &slot, &row));
    const uint32_t tex = uint32_t(r.walk(slot, row)[0][0]);
    const uint64_t image = r.game.slots.at(tex);
    CHECK(r.core.image_destroy(2, a) == KILN_ERR_NOT_FOUND);  // not its handle
    CHECK(r.core.image_destroy(1, a) == KILN_OK);
    r.core.set(2, {layer(again)});  // the other handle keeps the texture
    r.step(12);
    CHECK(!r.game.images.at(image).released && r.core.status().images == 1);
    CHECK(r.core.image_destroy(2, again) == KILN_OK);
    CHECK(r.core.image_destroy(2, again) == KILN_ERR_NOT_FOUND);
    r.step(24);
    CHECK(r.game.images.at(image).released && r.core.status().images == 0);
    CHECK(r.game.at(tex).w == 1);  // the slot shows the white texel, not a dead image
    CHECK(r.walk(slot, row).empty());
    // and the slot is used again
    const uint64_t c = r.image(1, png(2, 2, 3));
    r.core.set(1, {layer(c)});
    r.step(12);
    CHECK(uint32_t(r.walk(slot, row)[0][0]) == tex);
    uint64_t id = 0;
    CHECK(r.core.image_create(1, "not a png", 9, &id) == KILN_ERR_INVALID_ARGUMENT && !id);
}

void full_table_and_heap() {
    Rig r;
    r.game.full = true;
    uint32_t slot = 0, row = 0;
    r.core.set(1, {layer(r.image(1, png(64, 64, 4)))});
    r.step(40);
    CHECK(!r.core.ref(1, &slot, &row) && r.core.status().table_full);
    CHECK(r.game.ranges == 1 && r.game.logs == 1);  // not asked every frame, and said once
    r.game.full = false;
    r.step(int(kRetryFrames) + 8);
    CHECK(r.core.ref(1, &slot, &row) && !r.core.status().table_full);

    // a chain over half the upload heap loses its largest levels
    r.heap = 64 * 1024;
    const uint64_t big = r.image(1, png(256, 256, 8));
    r.core.set(2, {layer(big)});
    CHECK(r.settle(2, &slot, &row));
    const Image& t = r.game.at(uint32_t(r.walk(slot, row)[0][0]));
    CHECK(t.w == 64 && t.h == 64 && t.mips == 7);

    // no room in the upload heap this frame: a new image later, the old one released
    r.game.no_room = true;
    const uint64_t c = r.image(1, png(8, 8, 5));
    r.core.set(3, {layer(c)});
    r.step(6);
    r.game.no_room = false;
    CHECK(r.settle(3, &slot, &row));
    r.step(int(kRetryFrames));
    CHECK(!r.walk(slot, row).empty());

    // the game makes no image: said once, tried again later
    r.game.no_image = true;
    const uint64_t d = r.image(1, png(8, 8, 6));
    r.core.set(4, {layer(d)});
    const uint32_t asked = r.game.allocations;
    r.step(30);
    CHECK(r.game.allocations == asked + 1);  // not every frame
    // the tables that exist are still written while new images wait
    r.core.set(3, {layer(c, 0.25f)});
    r.step(6);
    CHECK(r.core.ref(3, &slot, &row) && r.walk(slot, row)[0][1] == 0.25f);
    r.game.no_image = false;
    r.step(int(kRetryFrames) + 8);
    CHECK(r.core.ref(4, &slot, &row) && !r.walk(slot, row).empty());
}

// An upload that never works must not make and drop an image every frame for the rest of the session.
void uploads_that_keep_failing() {
    Rig r;
    uint32_t slot = 0, row = 0;
    r.core.set(1, {layer(r.image(1, png(4, 4, 1)))});
    CHECK(r.settle(1, &slot, &row));
    r.game.no_room = true;
    r.core.set(1, {layer(r.image(1, png(8, 8, 2)))});
    const uint32_t asked = r.game.allocations;
    r.step(int(kRetryFrames));
    CHECK(r.game.allocations - asked <= 16);
    CHECK(r.game.logs == 1);
    r.game.no_room = false;
    r.step(int(kRetryFrames) + 8);
    CHECK(r.core.ref(1, &slot, &row));
    const auto layers = r.walk(slot, row);
    CHECK(layers.size() == 1 && r.game.at(uint32_t(layers[0][0])).w == 8);
}

// More images at once than one frame's upload heap holds: they arrive over the next frames, without that wait.
void more_images_than_a_frame_holds() {
    Rig r;
    r.game.room = 2;
    std::vector<Layer> layers;
    for (uint8_t k = 1; k <= 12; ++k) layers.push_back(layer(r.image(1, png(4, 4, k))));
    r.core.set(1, layers);
    r.step(40);
    uint32_t slot = 0, row = 0;
    CHECK(r.core.ref(1, &slot, &row));
    CHECK(r.walk(slot, row).size() == 12);
    CHECK(r.game.logs == 0);
}

// The renderer can't be read (the graphics device is being made again or goes away): nothing is bound through the
// pointers of the last frame.
void no_renderer_no_binds() {
    Rig r;
    uint32_t slot = 0, row = 0;
    r.core.set(1, {layer(r.image(1, png(4, 4, 1)))});
    CHECK(r.settle(1, &slot, &row));
    r.core.set(1, {layer(r.image(1, png(8, 8, 2)))});
    r.core.pump({r.owner, kDevice, 0, r.now});  // copies queued, to be bound soon
    r.game.frame();
    r.game.frame();
    const uint32_t binds = r.game.binds;
    r.core.pump({0, 0, 0, r.now});
    r.core.ui_frame();
    CHECK(r.game.binds == binds);
    r.step(12);  // it is back: the change arrives
    const auto layers = r.walk(slot, row);
    CHECK(layers.size() == 1 && r.game.at(uint32_t(layers[0][0])).w == 8);
}

void rows_reused_late() {
    Rig r;
    uint32_t slot = 0, row = 0;
    const uint64_t a = r.image(1, png(4, 4, 1));
    for (uint64_t key = 1; key <= kRows; ++key) r.core.set(key, {layer(a)});  // one page, full
    CHECK(r.settle(1, &slot, &row) && r.core.status().pages == 1);
    r.core.set(1, {});
    r.core.set(500, {layer(a)});  // at once: not the row the instances may still carry
    uint32_t s2 = 0, r2 = 0;
    CHECK(r.settle(500, &s2, &r2) && s2 != slot && r.core.status().pages == 2);
    r.step(8);
    r.core.set(501, {layer(a)});  // later: it is used again
    CHECK(r.settle(501, &s2, &r2) && s2 == slot && r2 == row);
    CHECK(r.walk(s2, r2).size() == 1);
}

void renderer_change_and_fault() {
    Rig r;
    uint32_t slot = 0, row = 0;
    r.core.set(1, {layer(r.image(1, png(32, 32, 7)))});
    CHECK(r.settle(1, &slot, &row));
    r.owner = kOwner + 1;
    r.game.slots.clear();  // the old renderer's table is gone with it
    for (auto& [id, image] : r.game.images) image.shown = 0, image.unbound_at = 0;
    const uint32_t before = r.game.releases;
    r.step(1);
    CHECK(!r.core.ref(1, &slot, &row));
    CHECK(r.settle(1, &slot, &row));
    CHECK(r.walk(slot, row).size() == 1 && r.game.at(uint32_t(r.walk(slot, row)[0][0])).w == 32);
    CHECK(r.game.releases == before);  // nothing of the old renderer's is released into the new one

    r.game.fault_bind = true;
    r.core.set(1, {layer(0)});
    r.step(8);
    char why[160] = "";
    CHECK(r.core.take_fault(why) && std::strstr(why, "faulted"));
    CHECK(!r.core.take_fault(why) && !r.core.available() && !r.core.ref(1, &slot, &row) && !r.core.busy());
    const auto bytes = png(2, 2, 2);
    uint64_t id = 0;
    CHECK(r.core.image_create(1, bytes.data(), bytes.size(), &id) == KILN_ERR_UNAVAILABLE);
}

// Random changes against the fake's rules, with the GPU running 1 to 3 frames behind.
void random_run() {
    Rig r;
    uint64_t state = 0x1234567;
    auto rnd = [&](uint32_t n) {
        state ^= state << 13, state ^= state >> 7, state ^= state << 17;
        return uint32_t(state % n);
    };
    std::vector<std::pair<KilnOwner, uint64_t>> handles;
    for (int k = 0; k < 40000; ++k) {
        const uint32_t what = rnd(100);
        if (what < 12) {
            const KilnOwner who = 1 + rnd(3);
            handles.push_back({who, r.image(who, png(uint16_t(1 + rnd(16)), uint16_t(1 + rnd(16)), uint8_t(rnd(12))))});
        } else if (what < 20 && !handles.empty()) {
            const size_t at = rnd(uint32_t(handles.size()));
            r.core.image_destroy(handles[at].first, handles[at].second);
            handles.erase(handles.begin() + at);
        } else if (what < 55) {
            std::vector<Layer> layers;
            for (uint32_t n = rnd(5) ? rnd(4) : rnd(30); n; --n) {
                Layer l = layer(handles.empty() || !rnd(6) ? 0 : handles[rnd(uint32_t(handles.size()))].second, 0.5f);
                if (!rnd(4)) l.from = 0, l.start_ms = r.now, l.fade_ms = rnd(500);
                layers.push_back(l);
            }
            r.core.set(1 + rnd(40), layers);
        } else if (what == 99 && !rnd(20)) {
            r.core.owner_retired(1 + rnd(3));
        }
        r.now += rnd(40);
        r.core.pump({r.owner, kDevice, 0, r.now});
        if (rnd(3)) r.core.ui_frame();
        if (rnd(3)) r.game.frame(1 + rnd(3));
        uint32_t slot = 0, row = 0;
        const uint64_t key = 1 + rnd(40);
        if (r.core.ref(key, &slot, &row)) r.walk(slot, row);  // every reference reads a table with a sane chain
    }
    CHECK(r.game.releases > 100 && r.game.binds > 1000);
}

// Any thread, the render thread and the UI thread at once (TSan).
void threads() {
    Rig r;
    std::atomic<bool> stop{false};
    std::thread render([&] {
        uint64_t now = 0;
        while (!stop) {
            r.core.pump({r.owner, kDevice, 0, now += 16});
            r.game.frame();
            std::this_thread::yield();
        }
    });
    std::thread ui([&] {
        while (!stop) {
            r.core.ui_frame();
            std::this_thread::yield();
        }
    });
    for (int k = 0; k < 3000; ++k) {
        const auto bytes = png(uint16_t(1 + k % 5), 2, uint8_t(k % 7));
        uint64_t id = 0;
        r.core.image_create(1 + k % 2, bytes.data(), bytes.size(), &id);
        r.core.set(1 + k % 9, {layer(id)});
        uint32_t slot = 0, row = 0;
        r.core.ref(1 + k % 9, &slot, &row);
        r.core.status();
        if (k % 3 == 0) r.core.image_destroy(1 + k % 2, id);
        if (k % 500 == 499) r.core.owner_retired(1 + k % 2);
    }
    stop = true;
    render.join();
    ui.join();
    CHECK(r.core.status().available);
}

void oversized_png_warns_above_4096_and_refuses_above_16384() {
    Rig r;
    const auto big = png(8192, 4, 9);
    uint64_t h1 = 0, h2 = 0, bad = 0;
    CHECK(r.core.image_create(1, big.data(), big.size(), &h1) == KILN_OK && h1 != 0);
    const auto big2 = png(8192, 4, 11);
    CHECK(r.core.image_create(1, big2.data(), big2.size(), &h2) == KILN_OK && h2 != 0);
    size_t warns = 0;
    for (const auto& [lvl, msg] : r.game.log_lines)
        if (lvl == KILN_LOG_WARN && msg.find("4096") != std::string::npos) ++warns;
    CHECK(warns == 1);
    const auto too_big = png(16385, 4, 1);
    CHECK(r.core.image_create(1, too_big.data(), too_big.size(), &bad) == KILN_ERR_INVALID_ARGUMENT && bad == 0);
}

// A small file can ask for more memory than there is: an answer at the call, a line and no picture on the render thread.
void a_picture_there_is_no_memory_for() {
    Rig r;
    uint32_t slot = 0, row = 0;
    r.core.set(1, {layer(r.image(1, png(32, 32, 7)))});
    CHECK(r.settle(1, &slot, &row));
    r.game.no_memory = true;
    const auto bytes = png(16, 16, 3);
    uint64_t id = 0;
    CHECK(r.core.image_create(1, bytes.data(), bytes.size(), &id) == KILN_ERR_INTERNAL && !id);
    r.owner = kOwner + 1;  // a new renderer: the picture is unpacked again, in pump
    r.game.slots.clear();
    for (auto& [n, image] : r.game.images) image.shown = 0, image.unbound_at = 0;
    r.step(8);
    size_t said = 0;
    for (const auto& [lvl, msg] : r.game.log_lines) said += lvl == KILN_LOG_WARN && msg.find("memory") != std::string::npos;
    CHECK(said == 1 && r.core.available());
    r.game.no_memory = false;
    CHECK(r.core.image_create(1, bytes.data(), bytes.size(), &id) == KILN_OK && id);
    r.core.set(2, {layer(id)});
    CHECK(r.settle(2, &slot, &row));
}

}  // namespace

int main() {
    mips_case();
    order_and_contents();
    fades();
    many_layers_and_owners();
    sharing_and_release();
    full_table_and_heap();
    uploads_that_keep_failing();
    more_images_than_a_frame_holds();
    no_renderer_no_binds();
    rows_reused_late();
    renderer_change_and_fault();
    oversized_png_warns_above_4096_and_refuses_above_16384();
    a_picture_there_is_no_memory_for();
    random_run();
    threads();
    std::printf("overlay_store_test: %d checks passed\n", g_checks.load());
    return 0;
}
