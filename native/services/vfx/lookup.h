// SPDX-License-Identifier: MIT
// What a definition from code needs of its mod's other files: the materials its particles name (cook_code in boot.cpp). A mod can
// define thousands of effects one by one, so its files are not read again for each: a definition that names no material reads none,
// the materials of the mod's data files are kept until one of the files changes, and of the pending files only the named ones are
// opened. Plain functions: the host test runs them (native/services/vfx/tests/test_lookup.cpp).
#pragma once
#include <algorithm>
#include <cstdint>
#include <filesystem>
#include <optional>
#include <set>
#include <string>
#include <utility>
#include <vector>

namespace kvx_lookup {
namespace fs = std::filesystem;

template <class J>
void add_named(const J& v, std::set<std::string>* out) {
    if (v.is_array())
        for (const auto& x : v) add_named(x, out);
    if (!v.is_object()) return;
    for (auto it = v.begin(); it != v.end(); ++it) {
        if (it.key() == "material" && it.value().is_string()) out->insert(it.value().template get<std::string>());
        else add_named(it.value(), out);
    }
}

// The materials the effects of a blocks document name and the document doesn't define itself.
template <class J>
std::set<std::string> named(const J& doc) {
    std::set<std::string> out;
    if (!doc.is_object() || !doc.contains("vfx")) return out;
    add_named(doc["vfx"], &out);
    if (doc.contains("materials") && doc["materials"].is_object())
        for (auto it = doc["materials"].begin(); it != doc["materials"].end(); ++it) out.erase(it.key());
    return out;
}

// The materials of a blocks document as a document of their own; empty: it has none.
template <class J>
std::string materials_of(const J& doc) {
    if (!doc.is_object() || !doc.contains("materials") || !doc["materials"].is_object() || doc["materials"].empty()) return {};
    J only = J::object();
    only["materials"] = doc["materials"];
    return only.dump();
}

// The file a material defined from code is kept in for the next start; nullopt: a name no file has.
inline std::optional<std::string> pending_file(const std::string& name) {
    if (name.empty()) return std::nullopt;
    for (const char c : name)
        if (static_cast<unsigned char>(c) < 0x20 || c == '/' || c == '\\' || c == ':') return std::nullopt;
    return "material-" + name + ".json";
}

// Name, size and time of every JSON file of the folders. Empty: one of them can't be told.
inline std::string stamp(const std::vector<fs::path>& folders) {
    std::string out;
    for (const fs::path& folder : folders) {
        out += "/\n";
        std::error_code ec;
        if (!fs::is_directory(folder, ec)) continue;
        std::vector<std::string> files;
        for (auto it = fs::directory_iterator(folder, ec); !ec && it != fs::directory_iterator(); it.increment(ec)) {
            if (it->path().extension() != ".json") continue;
            std::error_code e2, e3;
            const auto size = fs::file_size(it->path(), e2);
            const auto time = fs::last_write_time(it->path(), e3);
            if (e2 || e3) return {};
            const auto name = it->path().filename().u8string();
            files.push_back(std::string(name.begin(), name.end()) + "|" + std::to_string(size) + "|" +
                            std::to_string(static_cast<int64_t>(time.time_since_epoch().count())) + "\n");
        }
        if (ec) return {};
        std::sort(files.begin(), files.end());
        for (const std::string& f : files) out += f;
    }
    return out;
}

// The materials of the last mod asked for, one document per data file that has any. `read(dir)` gives them.
class Files {
  public:
    template <class Read>
    const std::vector<std::string>& of(const std::string& dir, const std::vector<fs::path>& folders, Read&& read) {
        // taken before the read: a file that changes during it is read again the next time
        std::string now = stamp(folders);
        if (now.empty() || now != stamp_ || dir != dir_) {
            stamp_.clear();  // a read that throws leaves nothing kept
            documents_ = read(dir);
            dir_ = dir;
            stamp_ = std::move(now);
        }
        return documents_;
    }

  private:
    std::string dir_, stamp_;
    std::vector<std::string> documents_;
};

}  // namespace kvx_lookup
