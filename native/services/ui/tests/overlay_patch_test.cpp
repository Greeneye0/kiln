// SPDX-License-Identifier: MIT
// Host tests for the whole-character overlay's SPIR-V linker (overlay_patch.h). argv[1], when given, is a folder that
// gets the linked modules for spirv-val.
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <string>
#include <vector>

#include "mesh_glow_patch.h"
#include "overlay_fixture.h"
#include "overlay_patch.h"
#include "shaders/model_overlay_spv.h"

using kui::overlay_patch::Info;
using kui::overlay_patch::Verdict;
using kui::overlay_patch::kBlockSpv;
using overlay_fixture::Opts;

namespace {

int g_checks = 0;
#define CHECK(cond)                                                              \
    do {                                                                         \
        ++g_checks;                                                              \
        if (!(cond)) {                                                           \
            std::fprintf(stderr, "FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            std::exit(1);                                                        \
        }                                                                        \
    } while (0)

using Words = std::vector<uint32_t>;
const Words kBlock(std::begin(kBlockSpv), std::end(kBlockSpv));

Verdict link(const Words& game, Words* out, Info* info = nullptr, const Words& block = kBlock) {
    return kui::overlay_patch::link(game.data(), game.size(), block.data(), block.size(), out, info);
}

struct Ins {
    uint32_t op;
    Words words;  // without the header word
};
std::vector<Ins> split(const Words& w) {
    std::vector<Ins> out;
    for (size_t i = 5; i < w.size();) {
        const uint32_t wc = w[i] >> 16;
        CHECK(wc && i + wc <= w.size());
        out.push_back({w[i] & 0xffffu, Words(w.begin() + i + 1, w.begin() + i + wc)});
        i += wc;
    }
    return out;
}

// The game's own instructions all survive, in order; only the value stored to targets 0..2 changes, to an OpPhi.
void check_preserved(const Words& game, const Words& linked) {
    const uint32_t old_bound = game[3];
    CHECK(linked[0] == game[0] && linked[1] == game[1] && linked[2] == game[2] && linked[4] == 0);
    CHECK(linked[3] > old_bound);
    const auto a = split(game), b = split(linked);
    size_t at = 0, replaced = 0;
    Words phis;
    for (const Ins& i : b)
        if (i.op == 245 && i.words[1] >= old_bound) phis.push_back(i.words[1]);
    for (const Ins& i : a) {
        for (;; ++at) {
            CHECK(at < b.size());
            if (b[at].op == i.op && b[at].words == i.words) break;
            if (b[at].op == 62 && i.op == 62 && b[at].words.size() == 2 && b[at].words[0] == i.words[0] &&
                b[at].words[1] >= old_bound) {
                bool phi = false;
                for (uint32_t p : phis) phi |= p == b[at].words[1];
                CHECK(phi);
                ++replaced;
                break;
            }
        }
        ++at;
    }
    CHECK(replaced == 3);
}

void save(const char* dir, const char* name, const Words& w) {
    if (!dir) return;
    std::ofstream f(std::string(dir) + "/" + name, std::ios::binary);
    f.write(reinterpret_cast<const char*>(w.data()), std::streamsize(w.size() * 4));
    CHECK(f.good());
}

void linked_cases(const char* dir) {
    const Words game = overlay_fixture::build();
    Words out;
    Info info;
    const Verdict v = link(game, &out, &info);
    if (v != Verdict::linked) std::fprintf(stderr, "fixture refused: %s\n", info.why);
    CHECK(v == Verdict::linked && info.verdict == Verdict::linked && !info.why[0]);
    check_preserved(game, out);
    save(dir, "fixture.spv", game);
    save(dir, "linked.spv", out);
    Words again;
    CHECK(link(game, &again) == Verdict::linked && again == out);  // the same module every time: it is recorded by hash
    CHECK(link(game, nullptr) == Verdict::linked);

    // on the glow copy, as the swap links it
    Words glow;
    kui::mesh_glow::Info glow_info;
    CHECK(kui::mesh_glow::patch(game.data(), game.size(), &glow, &glow_info) == kui::mesh_glow::Verdict::patched);
    Words both;
    CHECK(link(glow, &both, &info) == Verdict::linked);
    check_preserved(glow, both);
    save(dir, "glow.spv", glow);
    save(dir, "glow_linked.spv", both);

    // tint read for its RGB bytes through the loaded struct
    Opts o;
    o.tint_composite_rgb = true;
    Words rgb;
    CHECK(link(overlay_fixture::build(o), &rgb, &info) == Verdict::linked);
    save(dir, "linked_rgb.spv", rgb);

    // the bindless table declared twice at the same set and binding
    Opts twice;
    twice.second_bindless = true;
    Words aliased;
    CHECK(link(overlay_fixture::build(twice), &aliased, &info) == Verdict::linked);
    save(dir, "linked_alias.spv", aliased);
}

// What the block reads through a slot it computes: the slot differs from pixel to pixel, so the operand of every image
// instruction (the image, and the image with its sampler) and the image it was made from carry NonUniform. Without it AMD
// reads the whole wave through one pixel's slot.
void check_nonuniform(const Words& module) {
    std::vector<uint32_t> marked, op(module[3], 0), first(module[3], 0);
    const auto all = split(module);
    for (const Ins& i : all) {
        if (i.op == 71 && i.words.size() == 2 && i.words[1] == 5300) marked.push_back(i.words[0]);  // OpDecorate NonUniform
        if ((i.op == 61 || i.op == 86 || i.op == 65) && i.words.size() >= 3) {  // OpLoad, OpSampledImage, OpAccessChain
            op[i.words[1]] = i.op;
            first[i.words[1]] = i.words[2];
        }
    }
    const auto has = [&](uint32_t id) {
        for (uint32_t m : marked)
            if (m == id) return true;
        return false;
    };
    uint32_t sampled = 0, fetched = 0;
    for (const Ins& i : all) {
        if (i.op != 88 && i.op != 95) continue;  // OpImageSampleExplicitLod, OpImageFetch
        const uint32_t operand = i.words[2];
        const uint32_t image = i.op == 88 ? first[operand] : operand;
        CHECK(op[image] == 61);
        if (op[first[image]] != 65) continue;  // not an element of an array
        CHECK(has(operand) && has(image) && has(first[image]));
        ++(i.op == 88 ? sampled : fetched);
    }
    CHECK(sampled == 3 && fetched >= 4);
}

void refused(const char* what, const Opts& o, const char* why) {
    const Words game = overlay_fixture::build(o);
    Words out{1, 2, 3};
    Info info;
    const Verdict v = link(game, &out, &info);
    if (v != Verdict::refused || !std::strstr(info.why, why)) {
        std::fprintf(stderr, "FAIL %s: verdict %d, why '%s' (wanted '%s')\n", what, int(v), info.why, why);
        std::exit(1);
    }
    CHECK(out == (Words{1, 2, 3}));
}

// One refusal per rule of overlay_patch.cpp.
void refusal_cases() {
    auto with = [](auto set) {
        Opts o;
        set(o);
        return o;
    };
    refused("old version", with([](Opts& o) { o.version = 0x00010300; }), "older than 1.4");
    refused("capability", with([](Opts& o) { o.sampled_nonuniform_cap = false; }), "non-uniform");
    refused("entry name", with([](Opts& o) { o.fs_main = false; }), "not fragment fs_main");
    refused("small array", with([](Opts& o) { o.bindless_length = 1024; }), "bindless");
    refused("3d array", with([](Opts& o) { o.bindless_3d = true; }), "bindless");
    refused("two samplers", with([](Opts& o) { o.second_sampler = true; }), "one sampler");
    refused("sampler unlisted", with([](Opts& o) { o.sampler_listed = false; }), "does not list");
    refused("stride", with([](Opts& o) { o.stride = 64; }), "instance struct");
    refused("uint[4]", with([](Opts& o) { o.tint_four = true; }), "instance struct");
    refused("loaded twice", with([](Opts& o) { o.second_load = true; }), "exactly once");
    refused("alpha read", with([](Opts& o) { o.tint_alpha_read = true; }), "can't follow");
    refused("whole word", with([](Opts& o) { o.tint_whole_use = true; }), "can't follow");
    refused("alpha via struct", with([](Opts& o) { o.tint_composite_alpha = true; }), "can't follow");
    refused("struct stored", with([](Opts& o) { o.instance_stored = true; }), "can't follow");
    refused("input shape", with([](Opts& o) { o.wet_vec2 = true; }), "last four inputs");
    refused("position twice", with([](Opts& o) { o.second_position_load = true; }), "position or normal input");
    refused("position in a branch", with([](Opts& o) { o.late_position = true; }), "every path");
    refused("stored twice", with([](Opts& o) { o.double_store = true; }), "one row");
    refused("stores apart", with([](Opts& o) { o.store_gap = true; }), "one row");
    refused("discard", with([](Opts& o) { o.discard = true; }), "discard");
    refused("early return", with([](Opts& o) { o.early_return = true; }), "one row");
    refused("five outputs", with([](Opts& o) { o.five_outputs = true; }), "locations 0..5");

    // no room for the new ids
    Words game = overlay_fixture::build();
    game[3] = 0x3FFFFF - 4;
    Words out;
    Info info;
    CHECK(link(game, &out, &info) == Verdict::refused && std::strstr(info.why, "bound") && out.empty());
}

void block_cases() {
    const Words game = overlay_fixture::build();
    Words out;
    Info info;
    check_nonuniform(kBlock);
    CHECK(link(game, &out, &info) == Verdict::linked);
    check_nonuniform(out);
    out.clear();

    // a local variable left in the block (put one right after its first label)
    Words local = kBlock;
    for (size_t i = 5; i < local.size(); i += local[i] >> 16)
        if ((local[i] & 0xffffu) == 248) {
            const uint32_t var[4] = {4u << 16 | 59u, 1u, local[3], 7u};
            local.insert(local.begin() + i + 2, var, var + 4);
            ++local[3];
            break;
        }
    CHECK(link(game, &out, &info, local) == Verdict::refused && std::strstr(info.why, "local variable"));

    // a second function left in it (not inlined)
    Words two = kBlock;
    const uint32_t id = two[3];
    two.insert(two.end(), {5u << 16 | 54u, 1u, id, 0u, 1u, 2u << 16 | 248u, id + 1, 1u << 16 | 253u, 1u << 16 | 56u});
    two[3] += 2;
    CHECK(link(game, &out, &info, two) == Verdict::refused && std::strstr(info.why, "not one function"));
    CHECK(out.empty());

    // every prefix of the block: refused, never read past the end
    for (size_t n = 0; n < kBlock.size(); ++n) {
        const Words cut(kBlock.begin(), kBlock.begin() + n);
        CHECK(link(game, &out, &info, cut) != Verdict::linked);
    }
    CHECK(out.empty());
}

// Broken input never crashes and a cut-off shader never links. Run under ASan and UBSan.
void hostile_cases() {
    const Words game = overlay_fixture::build();
    Words out;
    for (size_t n = 0; n < game.size(); ++n) {
        const Words cut(game.begin(), game.begin() + n);
        CHECK(link(cut, &out) != Verdict::linked);
    }
    uint64_t state = 0x9e3779b97f4a7c15ull;
    auto rnd = [&] {
        state ^= state << 13, state ^= state >> 7, state ^= state << 17;
        return uint32_t(state >> 16);
    };
    for (int k = 0; k < 30000; ++k) {
        Words bad = game;
        for (uint32_t m = 1 + rnd() % 3; m; --m) {
            const size_t at = rnd() % bad.size();
            const uint32_t how = rnd() % 4;
            if (how == 0) bad[at] = rnd();
            if (how == 1) bad[at] ^= 1u << (rnd() % 32);
            if (how == 2) bad[at] = bad[rnd() % bad.size()];
            if (how == 3) bad[at] = rnd() % (game[3] + 8);
        }
        link(bad, &out);
    }
    for (int k = 0; k < 30000; ++k) {
        Words bad = kBlock;
        for (uint32_t m = 1 + rnd() % 3; m; --m) {
            const size_t at = rnd() % bad.size();
            const uint32_t how = rnd() % 3;
            if (how == 0) bad[at] = rnd();
            if (how == 1) bad[at] ^= 1u << (rnd() % 32);
            if (how == 2) bad[at] = rnd() % (kBlock[3] + 8);
        }
        link(game, &out, nullptr, bad);
    }
    for (int k = 0; k < 5000; ++k) {
        Words noise{0x07230203u, 0x00010500u, 0u, 1u + rnd() % 4096, 0u};
        for (uint32_t n = rnd() % 200; n; --n) noise.push_back(rnd() % 3 ? rnd() % 4096 : (1 + rnd() % 8) << 16 | rnd() % 256);
        CHECK(link(noise, &out) != Verdict::linked);
    }
}

}  // namespace

int main(int argc, char** argv) {
    linked_cases(argc > 1 ? argv[1] : nullptr);
    refusal_cases();
    block_cases();
    hostile_cases();
    std::printf("overlay_patch_test: %d checks passed\n", g_checks);
    return 0;
}
