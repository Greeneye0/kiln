// SPDX-License-Identifier: MIT
#pragma once
#include "../ui/sha256.h"
#include <filesystem>
#include <fstream>
#include <stdexcept>

namespace ksaves {
inline std::string file_sha256(const std::filesystem::path& path) {
    std::ifstream in(path, std::ios::binary);
    if (!in) throw std::runtime_error("cannot open restore file");
    kui::Sha256 hash;
    char bytes[32768];
    while (in.read(bytes, sizeof bytes) || in.gcount())
        hash.update(bytes, static_cast<size_t>(in.gcount()));
    if (!in.eof() || in.bad()) throw std::runtime_error("cannot read restore file");
    return hash.hex();
}

// A matching length alone says nothing about the contents of a damaged local blob.
inline bool restore_keeps(const std::filesystem::path& rel, const std::filesystem::path& local, const std::string& sha) {
    return !rel.empty() && *rel.begin() == "blobs" && rel.filename() == sha + ".json" &&
           std::filesystem::is_regular_file(local) && file_sha256(local) == sha;
}
}  // namespace ksaves
