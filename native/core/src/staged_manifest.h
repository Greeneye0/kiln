// SPDX-License-Identifier: MIT
// File-only, before the CLR is available. Look up the exact root kiln.mod.json in a ZIP without
// extracting an archive or opening any path it names. This is a refusal check, never an admission
// verdict. The regular package reader still checks the full archive. Use the existing bounded raw
// DEFLATE decoder. No image formats, exported symbols, dynamic dependency or unbounded output.
#pragma once
#include "staged.h"
#include <algorithm>
#include <fstream>
#include <string_view>

#if defined(__GNUC__)
#pragma GCC diagnostic push
#pragma GCC diagnostic ignored "-Wunused-function"
#pragma GCC diagnostic ignored "-Wunused-parameter"
#endif
#define STB_IMAGE_IMPLEMENTATION
#define STB_IMAGE_STATIC
#define STBI_ONLY_ZLIB
#define STBI_SUPPORT_ZLIB
#define STBI_NO_LINEAR
#define STBI_NO_STDIO
#define STBI_NO_SIMD
#include "stb/stb_image.h"
#if defined(__GNUC__)
#pragma GCC diagnostic pop
#endif

namespace kiln::staged::detail {

enum class Probe { Opaque, Manifest, Unknown };

inline uint32_t word(std::string_view b, size_t off) {
    return uint8_t(b[off]) | (uint32_t(uint8_t(b[off + 1])) << 8);
}
inline uint32_t dword(std::string_view b, size_t off) {
    return word(b, off) | (word(b, off + 2) << 16);
}
inline uint64_t qword(std::string_view b, size_t off) {
    return dword(b, off) | (uint64_t(dword(b, off + 4)) << 32);
}

// Match ModPackage.Zip64. Only sentinel fields consume a value, in this
// order. The root entry can use these even with a conventional end record.
inline bool zip64_entry(std::string_view extra, uint64_t& bytes, uint64_t& packed, uint64_t& at) {
    while (extra.size() >= 4) {
        const auto tag = word(extra, 0), size = word(extra, 2);
        extra.remove_prefix(4);
        if (size > extra.size()) return false;
        if (tag == 1) {
            auto fields = extra.substr(0, size);
            for (auto* field : {&bytes, &packed, &at}) {
                if (*field != 0xffffffffu) continue;
                if (fields.size() < 8) return false;
                *field = qword(fields, 0);
                fields.remove_prefix(8);
            }
            return true;
        }
        extra.remove_prefix(size);
    }
    return false;
}

inline Probe package_manifest(const std::filesystem::path& path, std::string& text) {
    std::ifstream file(path, std::ios::binary | std::ios::ate);
    if (!file || file.tellg() < 0) return Probe::Unknown;
    const auto length = uint64_t(file.tellg());
    auto read = [&](uint64_t offset, size_t n, std::string& bytes) {
        if (offset > length || n > length - offset || n > 2 * kMaxManifest) return false;
        bytes.resize(n);
        return bool(file.seekg(std::streamoff(offset)).read(bytes.data(), std::streamsize(n)));
    };
    // Files without a ZIP end record cannot be admitted by ModPackage. Leave their existing
    // validation to the normal updater, including installations of older package formats.
    if (length < 22) return Probe::Opaque;
    const size_t tail_size = size_t(std::min<uint64_t>(length, 65535 + 22));
    std::string tail;
    if (!read(length - tail_size, tail_size, tail)) return Probe::Unknown;
    size_t e = tail_size - 22;
    while (dword(tail, e) != 0x06054b50 || e + 22 + word(tail, e + 20) != tail_size) {
        if (!e) return Probe::Opaque;
        --e;
    }
    uint64_t end = length - tail_size + e;
    uint64_t count = word(tail, e + 10), size = dword(tail, e + 12), pos = dword(tail, e + 16);
    if (count == 0xffff || size == 0xffffffff || pos == 0xffffffff) {
        // The ZIP64 locator immediately precedes the end of central directory record.
        constexpr uint64_t locator_size = 20;
        std::string z;
        if (end < locator_size || !read(end - locator_size, locator_size, z)) return Probe::Unknown;
        if (dword(z, 0) == 0x07064b50) {
            const auto loc = qword(z, 8);
            if (loc > end - locator_size || !read(loc, 56, z) || dword(z, 0) != 0x06064b50) return Probe::Unknown;
            count = qword(z, 32);
            size = qword(z, 40);
            pos = qword(z, 48);
            end = loc;
        }
    }
    if (pos > end || end - pos != size || count > size / 46) return Probe::Unknown;
    constexpr std::string_view root = "kiln.mod.json";
    std::string header, name, local, compressed;
    for (uint64_t i = 0; i < count; ++i) {
        if (end - pos < 46 || !read(pos, 46, header) || dword(header, 0) != 0x02014b50) return Probe::Unknown;
        const auto names = word(header, 28);
        const auto step = 46 + names + word(header, 30) + word(header, 32);
        if (step > end - pos) return Probe::Unknown;
        pos += step;
        if (names != root.size()) continue;
        if (!read(pos - step + 46, names, name)) return Probe::Unknown;
        if (name != root) continue;
        const auto method = word(header, 10);
        uint64_t packed = dword(header, 20), bytes = dword(header, 24), at = dword(header, 42);
        if (bytes == 0xffffffffu || packed == 0xffffffffu || at == 0xffffffffu) {
            std::string extra;
            if (!read(pos - step + 46 + names, word(header, 30), extra) ||
                !zip64_entry(extra, bytes, packed, at)) return Probe::Unknown;
        }
        if (!bytes || bytes > kMaxManifest || !packed || packed > 2 * kMaxManifest || at >= end
            || !read(at, 30, local) || dword(local, 0) != 0x04034b50 || word(local, 8) != method)
            return Probe::Unknown;
        const auto data = at + 30 + word(local, 26) + word(local, 28);
        if (data > end || packed > end - data || !read(data, packed, compressed)) return Probe::Unknown;
        if (method == 0 && packed == bytes) text = std::move(compressed);
        else if (method == 8) {
            text.resize(bytes);
            if (stbi_zlib_decode_noheader_buffer(text.data(), int(bytes), compressed.data(), int(packed)) != int(bytes))
                return Probe::Unknown;
        } else return Probe::Unknown;
        return Probe::Manifest;
    }
    return Probe::Opaque;
}

}  // namespace kiln::staged::detail
