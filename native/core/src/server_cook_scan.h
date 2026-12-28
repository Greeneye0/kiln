// SPDX-License-Identifier: MIT
#pragma once
#include <filesystem>
#include <fstream>
#include <string>

namespace kiln::clr {
// A host can remove the last recipe after killing a start. Let managed preflight reclaim
// abandoned interpreters in that case too. It checks the GUID and exclusive lease before deletion.
inline bool server_python_leftover(const std::filesystem::path& cook) {
    namespace fs = std::filesystem;
    std::error_code ec;
    if (fs::is_symlink(fs::symlink_status(cook, ec))) return false;
    for (auto it = fs::directory_iterator(cook, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        const auto name = it->path().filename().wstring();
        if (name.size() == 40 && (name.starts_with(L".python-") || name.starts_with(L".unpack-")) && it->is_directory(ec))
            return true;
    }
    return false;
}

// Cheap conservative filter. Let the managed parser decide for escapes, oversized and unreadable files.
inline bool dir_may_need_server_cook(const std::filesystem::path& mod_dir) {
    namespace fs = std::filesystem;
    std::error_code ec;
    if (!fs::is_directory(mod_dir, ec)) return false;
    if (fs::is_symlink(fs::symlink_status(mod_dir, ec))) return true;
    for (auto it = fs::directory_iterator(mod_dir, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        const auto name = it->path().filename().wstring();
        if (name.empty() || name[0] == L'.') continue;
        if (it->is_symlink(ec)) return true;
        if (it->is_directory(ec) && fs::is_regular_file(it->path() / L"cook.json", ec)) return true;
    }
    const auto blocks = mod_dir / L"blocks";
    if (!fs::is_directory(blocks, ec)) return false;
    for (auto it = fs::directory_iterator(blocks, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
        const auto p = it->path();
        const auto name = p.filename().wstring();
        if (name.empty() || name[0] == L'.' || !it->is_regular_file(ec)) continue;
        auto ext = p.extension().wstring();
        for (auto& c : ext) if (c >= L'A' && c <= L'Z') c += L'a' - L'A';
        if (ext != L".json") continue;
        if (it->is_symlink(ec)) return true;
        const auto sz = it->file_size(ec);
        if (ec || sz > 256u * 1024u) return true;
        std::ifstream in(p, std::ios::binary);
        if (!in) return true;
        std::string text(static_cast<size_t>(sz), '\0');
        if (!in.read(text.data(), static_cast<std::streamsize>(sz))) return true;
        if (text.find("\\u") != std::string::npos || text.find("\"animations\"") != std::string::npos || text.find("\"bodies\"") != std::string::npos ||
            text.find("\"sounds\"") != std::string::npos || text.find("\"creatures\"") != std::string::npos ||
            text.find("\"npcs\"") != std::string::npos)
            return true;
    }
    return false;
}

} // namespace kiln::clr
