// SPDX-License-Identifier: MIT
#include "../subsurface_mark.h"

#include <algorithm>
#include <bit>
#include <cassert>
#include <cstdio>
#include <fstream>
#include <initializer_list>

using namespace kui::subsurface;
using Words = std::vector<uint32_t>;

namespace {

// A small fragment shader with a single material load, a choice of two translucencies and six outputs.
// Numeric ids here belong only to the fixture. The member numbers differ from the game's.
struct Fixture {
    Words w = {0x07230203, 0x00010500, 0, 80, 0};
    size_t instance, stride, pair, offset, flags, array, load, copy, extract, phi, scale, pack, stores;

    size_t emit(uint32_t op, std::initializer_list<uint32_t> args) {
        const size_t at = w.size();
        w.push_back(op | (uint32_t(args.size() + 1) << 16));
        w.insert(w.end(), args);
        return at;
    }

    Fixture() {
        emit(17, {1});  // Shader
        emit(11, {1, 0x4c534c47, 0x6474732e, 0x3035342e, 0});  // GLSL.std.450
        emit(14, {0, 1});
        emit(15, {4, 40, 0x6d5f7366, 0x006e6961, 69, 30, 31, 32, 33, 34, 35, 36});
        emit(16, {40, 7});
        for (unsigned i = 0; i < 6; ++i) emit(71, {31 + i, 30, i});
        emit(71, {30, 34, 0});
        emit(71, {30, 33, 0});
        emit(71, {69, 34, 0});
        emit(71, {69, 33, 1});
        emit(72, {61, 0, 35, 12});
        instance = emit(71, {63, 6, 128});
        emit(72, {64, 0, 35, 0});
        emit(71, {64, 2});
        emit(71, {12, 6, 4});
        offset = emit(72, {14, 0, 35, 140});
        emit(72, {14, 1, 35, 160});
        flags = emit(72, {14, 2, 35, 240});
        stride = emit(71, {16, 6, 244});
        emit(72, {17, 0, 35, 0});
        emit(71, {17, 2});
        emit(19, {2});
        emit(33, {3, 2});
        emit(20, {4});
        emit(21, {5, 32, 0});
        emit(22, {6, 32});
        emit(23, {7, 6, 4});
        emit(23, {8, 5, 4});
        emit(23, {9, 6, 2});
        emit(43, {5, 10, 0});
        emit(43, {5, 11, 2});
        pair = emit(28, {12, 6, 11});
        emit(28, {13, 6, 11});
        emit(30, {14, 12, 6, 5});
        emit(30, {15, 13, 6, 5});
        array = emit(29, {16, 14});
        emit(30, {17, 16});
        emit(32, {18, 12, 17});
        emit(32, {19, 12, 14});
        emit(32, {20, 3, 7});
        emit(32, {21, 3, 8});
        emit(32, {22, 3, 5});
        emit(32, {23, 3, 9});
        emit(32, {24, 3, 6});
        emit(43, {6, 25, std::bit_cast<uint32_t>(255.f)});
        emit(43, {6, 26, std::bit_cast<uint32_t>(0.5f)});
        emit(46, {7, 27});
        emit(46, {9, 28});
        emit(30, {61, 5});
        emit(30, {62, 5});
        emit(29, {63, 61});
        emit(30, {64, 63});
        emit(32, {65, 12, 64});
        emit(32, {66, 12, 61});
        emit(59, {65, 69, 12});
        emit(59, {18, 30, 12});
        unsigned id = 31;
        for (unsigned t : {20, 20, 21, 22, 23, 24}) emit(59, {t, id++, 3});
        emit(54, {2, 40, 0, 3});
        emit(248, {41});
        emit(65, {66, 70, 69, 10, 10});
        emit(61, {61, 71, 70});
        emit(400, {62, 72, 71});
        emit(81, {5, 73, 72, 0});
        emit(65, {19, 42, 30, 10, 73});
        load = emit(61, {14, 43, 42});
        copy = emit(400, {15, 44, 43});
        extract = emit(81, {5, 45, 44, 2});
        emit(81, {6, 46, 44, 1});
        emit(171, {4, 47, 45, 10});
        emit(247, {50, 0});
        emit(250, {47, 48, 50});
        emit(248, {48});
        emit(133, {6, 49, 46, 26});
        emit(249, {50});
        emit(248, {50});
        phi = emit(245, {6, 51, 46, 41, 49, 48});
        scale = emit(133, {6, 52, 51, 25});
        emit(129, {6, 53, 52, 26});
        emit(112, {6, 54, 10});
        pack = emit(80, {7, 55, 26, 26, 53, 54});
        emit(109, {8, 56, 55});
        emit(133, {6, 57, 26, 25});  // decoy after the right scale
        stores = emit(62, {31, 27});
        emit(62, {32, 27});
        emit(62, {33, 56});
        emit(62, {34, 10});
        emit(62, {35, 28});
        emit(62, {36, 26});
        emit(253, {});
        emit(56, {});
    }
};

void refuse(const Words& w) {
    Words out = {42};
    Info info{};
    assert(patch_mark(w.data(), w.size(), &out, &info) != Verdict::patched);
    assert(info.verdict != Verdict::patched && info.why[0] && out == Words{42});
}

void check_patch(const Fixture& f, const Words& out) {
    const size_t row = out.size() - 20;
    for (size_t i = 0; i < 20; ++i) {
        if (i != 8 && i != 11) assert(out[row + i] == f.w[f.stores + i]);
    }
    unsigned loads = 0, selects = 0;
    for (size_t i = 5; i < out.size(); i += out[i] >> 16) {
        const auto op = out[i] & 0xffff;
        assert(out[i] >> 16);
        if (op == 61) ++loads;
        if (op == 169) {
            for (size_t n : {8, 11}) {
                if (out[i + 2] == out[row + n]) {
                    assert(out[i + 5] == f.w[f.stores + n]);
                    ++selects;
                }
            }
        }
    }
    assert(loads == 2 && selects == 2);
}

}  // namespace

int main(int argc, char** argv) {
    const Fixture f;
    Info info{};
    Words out;
    assert(mark_candidate(f.w.data(), f.w.size()));
    assert(patch_mark(f.w.data(), f.w.size(), &out, &info) == Verdict::patched);
    assert(info.verdict == Verdict::patched && out.size() > f.w.size());
    check_patch(f, out);
    if (argc == 2) {
        std::ofstream file(argv[1], std::ios::binary);
        file.write(reinterpret_cast<const char*>(out.data()), out.size() * 4);
        assert(file);
    }
    refuse(out);  // never patch twice
    assert(!mark_candidate(nullptr, 10));
    assert(patch_mark(nullptr, 10, &out) != Verdict::patched);
    assert(patch_mark(f.w.data(), f.w.size(), nullptr) != Verdict::patched);
    for (size_t i = 0; i < f.w.size(); ++i) {
        const Words truncated(f.w.begin(), f.w.begin() + i);
        refuse(truncated);
    }
    auto change = [&](size_t i, uint32_t word) {
        Words w = f.w;
        w[i] = word;
        refuse(w);
    };
    change(3, UINT32_MAX);
    change(f.instance + 3, 64);  // detail scattering has no instance array
    change(f.load - 1, 0);
    change(f.stride + 3, 240);
    change(f.offset + 4, 136);
    change(f.flags + 4, 236);
    change(f.pair + 3, 10);
    change(f.array + 2, 15);
    change(f.load + 3, 30);
    change(f.copy + 3, 42);
    change(f.extract + 4, 1);
    change(f.phi + 3, 26);
    change(f.scale + 4, 26);
    change(f.pack + 5, 26);
    change(f.stores + 1, 32);
    change(f.stores + 8, 55);
    change(f.stores + 11, 27);
    change(f.stores + 18, 0x10000);
    for (size_t i : {f.offset, f.flags, f.stride, f.load, f.copy, f.extract, f.stores, f.stores + 18}) {
        Words w = f.w;
        Words duplicate(w.begin() + i, w.begin() + i + (w[i] >> 16));
        if (i == f.load || i == f.copy || i == f.extract) duplicate[2] = 60;
        w.insert(w.begin() + i, duplicate.begin(), duplicate.end());
        refuse(w);
    }
    unsigned mutations = 0;
    for (size_t i = 0; i < f.w.size(); ++i) {
        for (uint32_t v : {0u, 1u, 2u, 3u, 0xffffu, 0xffffffffu, f.w[i] ^ 0x10000u}) {
            Words w = f.w, result{42};
            w[i] = v;
            if (patch_mark(w.data(), w.size(), &result) != Verdict::patched) assert(result == Words{42});
            ++mutations;
        }
    }
    std::printf("subsurface_mark: %zu truncations, %u mutations, refusals and selects passed\n", f.w.size(), mutations);
}
