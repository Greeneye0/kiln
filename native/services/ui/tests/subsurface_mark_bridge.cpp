// SPDX-License-Identifier: MIT
// The installed-game sweep and the GPU comparison both use the production rewriters and C++ reference.
#include "../mesh_glow_patch.h"
#include "../subsurface_mark.h"
#include "../../vfx/cook/subsurface.h"

#include <cstdio>
#include <cstring>

extern "C" int rewrite(int glow, const uint32_t* w, size_t n, uint32_t* out, size_t capacity, char* why) {
    std::vector<uint32_t> code;
    if (glow) {
        kui::mesh_glow::Info info;
        if (kui::mesh_glow::patch(w, n, &code, &info) != kui::mesh_glow::Verdict::patched) {
            std::snprintf(why, 160, "glow: %s", info.why);
            return -1;
        }
    } else {
        if (!kui::subsurface::mark_candidate(w, n)) return 0;
        kui::subsurface::Info info;
        if (kui::subsurface::patch_mark(w, n, &code, &info) != kui::subsurface::Verdict::patched) {
            std::snprintf(why, 160, "%s", info.why);
            return -1;
        }
    }
    if (code.size() > capacity) return -2;
    std::memcpy(out, code.data(), code.size() * 4);
    return static_cast<int>(code.size());
}

extern "C" uint64_t reference(uint32_t flags, uint32_t bits, float t, uint32_t bytes, uint32_t word) {
    auto p = kvb::subsurface::mark(flags, bits, t, {false, bytes >> 24, bytes >> 16 & 255, word});
    return (uint64_t(p.word) << 32) | (p.w << 24) | (p.z << 16) | (bytes & 0xffff);
}
