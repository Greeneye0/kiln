// SPDX-License-Identifier: MIT
// gate: exempt process plumbing (hashes the buffers it is given and asks the processor what it can do; no game memory)
// The block function of boot_gamedata.h's SHA-256 (FIPS 180-4), in two forms with the same result: portable C++, and the
// processor's own SHA instructions where it has them (Intel since Ice Lake, AMD since Zen; asked once, at the first use).
// A start hashes hundreds of MiB with it (the boot snapshot's files, every resource the registry base was decoded from).
// Header-only and free of other headers of the core, as boot_gamedata.h is. No state besides the answer of cpuid.
#pragma once
#include <cstddef>
#include <cstdint>

#if defined(__x86_64__) || defined(_M_X64)
#define KILN_SHA256_X86 1
#include <immintrin.h>
#if defined(_MSC_VER)
#include <intrin.h>
#if defined(__clang__)
#include <shaintrin.h>  // clang-cl's immintrin.h leaves these out unless the whole file is compiled for them
#include <smmintrin.h>
#include <tmmintrin.h>
#endif
#else
#include <cpuid.h>
#endif
#endif

namespace kiln::sha256_blocks {

alignas(16) inline constexpr uint32_t kRound[64] = {
    0x428a2f98, 0x71374491, 0xb5c0fbcf, 0xe9b5dba5, 0x3956c25b, 0x59f111f1, 0x923f82a4, 0xab1c5ed5, 0xd807aa98, 0x12835b01, 0x243185be,
    0x550c7dc3, 0x72be5d74, 0x80deb1fe, 0x9bdc06a7, 0xc19bf174, 0xe49b69c1, 0xefbe4786, 0x0fc19dc6, 0x240ca1cc, 0x2de92c6f, 0x4a7484aa,
    0x5cb0a9dc, 0x76f988da, 0x983e5152, 0xa831c66d, 0xb00327c8, 0xbf597fc7, 0xc6e00bf3, 0xd5a79147, 0x06ca6351, 0x14292967, 0x27b70a85,
    0x2e1b2138, 0x4d2c6dfc, 0x53380d13, 0x650a7354, 0x766a0abb, 0x81c2c92e, 0x92722c85, 0xa2bfe8a1, 0xa81a664b, 0xc24b8b70, 0xc76c51a3,
    0xd192e819, 0xd6990624, 0xf40e3585, 0x106aa070, 0x19a4c116, 0x1e376c08, 0x2748774c, 0x34b0bcb5, 0x391c0cb3, 0x4ed8aa4a, 0x5b9cca4f,
    0x682e6ff3, 0x748f82ee, 0x78a5636f, 0x84c87814, 0x8cc70208, 0x90befffa, 0xa4506ceb, 0xbef9a3f7, 0xc67178f2};

/// state: the eight words h0..h7; data: `blocks` blocks of 64 bytes, of any alignment.
inline void portable(uint32_t state[8], const uint8_t* data, size_t blocks) {
    auto rotr = [](uint32_t x, int n) { return (x >> n) | (x << (32 - n)); };
    for (; blocks; --blocks, data += 64) {
        const uint8_t* m = data;
        uint32_t w[64];
        for (int i = 0; i < 16; ++i)
            w[i] = static_cast<uint32_t>(m[i * 4]) << 24 | static_cast<uint32_t>(m[i * 4 + 1]) << 16 | static_cast<uint32_t>(m[i * 4 + 2]) << 8 | m[i * 4 + 3];
        for (int i = 16; i < 64; ++i) {
            const uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = state[0], b = state[1], c = state[2], d = state[3], e = state[4], f = state[5], g = state[6], hh = state[7];
        for (int i = 0; i < 64; ++i) {
            const uint32_t t1 = hh + (rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25)) + ((e & f) ^ (~e & g)) + kRound[i] + w[i];
            const uint32_t t2 = (rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22)) + ((a & b) ^ (a & c) ^ (b & c));
            hh = g, g = f, f = e, e = d + t1, d = c, c = b, b = a, a = t1 + t2;
        }
        state[0] += a, state[1] += b, state[2] += c, state[3] += d, state[4] += e, state[5] += f, state[6] += g, state[7] += hh;
    }
}

#if KILN_SHA256_X86
/// Whether this processor has the instructions x86() uses: SHA, SSE4.1 and SSSE3.
inline bool has_x86() {
    static const bool has = [] {
        unsigned leaf1_c = 0, leaf7_b = 0;
#if defined(_MSC_VER)
        int r[4]{};
        __cpuid(r, 0);
        if (r[0] < 7) return false;
        __cpuid(r, 1);
        leaf1_c = static_cast<unsigned>(r[2]);
        __cpuidex(r, 7, 0);
        leaf7_b = static_cast<unsigned>(r[1]);
#else
        unsigned a = 0, b = 0, c = 0, d = 0;
        if (__get_cpuid_max(0, nullptr) < 7 || !__get_cpuid(1, &a, &b, &c, &d)) return false;
        leaf1_c = c;
        if (!__get_cpuid_count(7, 0, &a, &b, &c, &d)) return false;
        leaf7_b = b;
#endif
        return (leaf1_c & (1u << 9)) && (leaf1_c & (1u << 19)) && (leaf7_b & (1u << 29));
    }();
    return has;
}

/// As portable(), with the processor's SHA instructions. Only where has_x86().
#if defined(__clang__) || defined(__GNUC__)
__attribute__((noinline, target("sha,sse4.1,ssse3")))
#elif defined(_MSC_VER)
__declspec(noinline)
#endif
inline void x86(uint32_t state[8], const uint8_t* data, size_t blocks) {
    const __m128i swap = _mm_set_epi64x(0x0c0d0e0f08090a0bll, 0x0405060700010203ll);
    // the instructions want the words as ABEF and CDGH
    __m128i t = _mm_shuffle_epi32(_mm_loadu_si128(reinterpret_cast<const __m128i*>(state)), 0xB1);          // CDAB
    // kiln-game-value: not a game value: words 4..7 of SHA-256's own state
    __m128i cdgh = _mm_shuffle_epi32(_mm_loadu_si128(reinterpret_cast<const __m128i*>(state + 4)), 0x1B);  // EFGH
    __m128i abef = _mm_alignr_epi8(t, cdgh, 8);
    cdgh = _mm_blend_epi16(cdgh, t, 0xF0);
    for (; blocks; --blocks, data += 64) {
        const __m128i abef0 = abef, cdgh0 = cdgh;
        __m128i w[4];
        for (int i = 0; i < 4; ++i) w[i] = _mm_shuffle_epi8(_mm_loadu_si128(reinterpret_cast<const __m128i*>(data + i * 16)), swap);
        for (int i = 0; i < 16; ++i) {  // four rounds each
            __m128i now;
            if (i < 4) {
                now = w[i];
            } else {  // w[i & 3] is the oldest of the last sixteen words, the next three follow it
                now = _mm_add_epi32(_mm_sha256msg1_epu32(w[i & 3], w[(i + 1) & 3]), _mm_alignr_epi8(w[(i + 3) & 3], w[(i + 2) & 3], 4));
                now = w[i & 3] = _mm_sha256msg2_epu32(now, w[(i + 3) & 3]);
            }
            const __m128i k = _mm_add_epi32(now, _mm_load_si128(reinterpret_cast<const __m128i*>(kRound + i * 4)));
            cdgh = _mm_sha256rnds2_epu32(cdgh, abef, k);
            abef = _mm_sha256rnds2_epu32(abef, cdgh, _mm_shuffle_epi32(k, 0x0E));
        }
        abef = _mm_add_epi32(abef, abef0);
        cdgh = _mm_add_epi32(cdgh, cdgh0);
    }
    t = _mm_shuffle_epi32(abef, 0x1B);        // FEBA
    cdgh = _mm_shuffle_epi32(cdgh, 0xB1);     // DCHG
    _mm_storeu_si128(reinterpret_cast<__m128i*>(state), _mm_blend_epi16(t, cdgh, 0xF0));         // DCBA
    // kiln-game-value: not a game value: words 4..7 of SHA-256's own state
    _mm_storeu_si128(reinterpret_cast<__m128i*>(state + 4), _mm_alignr_epi8(cdgh, t, 8));        // HGFE
}
#endif

/// The faster form this processor has.
inline void run(uint32_t state[8], const uint8_t* data, size_t blocks) {
#if KILN_SHA256_X86
    if (has_x86()) return x86(state, data, blocks);
#endif
    portable(state, data, blocks);
}

}  // namespace kiln::sha256_blocks
