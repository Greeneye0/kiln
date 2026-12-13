// SPDX-License-Identifier: MIT
#pragma once
#include "restore_policy.h"
#include "nlohmann/json.hpp"
#include <charconv>
#include <map>
#include <set>

namespace ksaves::restore {
namespace fs = std::filesystem;
using Json = nlohmann::json;

inline void require(bool ok, const std::string& why) {
    if (!ok) throw std::runtime_error(why);
}

inline std::string digest(const std::string& bytes) {
    kui::Sha256 hash;
    hash.update(bytes.data(), bytes.size());
    return hash.hex();
}

// nlohmann defaults to the last value of a duplicate property. Match the managed reader instead.
inline Json object(const std::string& bytes) {
    std::vector<std::set<std::string>> keys;
    auto check = [&](int depth, Json::parse_event_t event, Json& value) {
        using E = Json::parse_event_t;
        if (event == E::object_start || event == E::array_start) require(depth < 64, "restore document too deep");
        if (event == E::object_start) keys.emplace_back();
        if (event == E::object_end) keys.pop_back();
        if (event == E::key) require(keys.back().insert(value.get<std::string>()).second, "duplicate restore property");
        return true;
    };
    auto doc = Json::parse(bytes, check);
    require(doc.is_object(), "expected restore object");
    return doc;
}

inline Json document(const fs::path& path, const std::string& expected = {}) {
    std::ifstream in(path, std::ios::binary);
    require(in.good(), "cannot open restore document");
    const std::string bytes{std::istreambuf_iterator<char>(in), {}};
    require(expected.empty() || digest(bytes) == expected, "restore document changed since staging");
    return object(bytes);
}

inline bool present(const fs::path& path) {
    const auto status = fs::symlink_status(path);
    require(!fs::is_symlink(status), "linked restore path");
#ifdef _WIN32
    if (fs::exists(status)) {
        const DWORD attr = GetFileAttributesW(path.c_str());
        require(attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_REPARSE_POINT), "unreadable or linked restore path");
    }
#endif
    return fs::exists(status);
}

inline uint64_t number(const Json& v, uint64_t limit = UINT32_MAX) {
    require(v.is_number_unsigned() && v.get<uint64_t>() <= limit, "invalid restore number");
    return v.get<uint64_t>();
}

inline bool hex(std::string_view value, size_t length) {
    return value.size() == length && value.find_first_not_of("0123456789abcdef") == std::string_view::npos;
}
inline bool slot_name(std::string_view name) {
    return name.size() == 10 && name.starts_with("world") && name[5] >= '0' && name[5] <= '9' && name.ends_with(".ksd");
}
inline bool character_name(std::string_view name) {
    if (name.ends_with(".1") || name.ends_with(".2") || name.ends_with(".3")) name.remove_suffix(2);
    if (!name.ends_with(".ksc")) return false;
    name.remove_suffix(4);
    return hex(name, 32) || (name.starts_with("account-") && hex(name.substr(8), 16));
}
inline std::string compact_guid(std::string value) {
    if (value.size() == 36) {
        for (size_t pos : {23, 18, 13, 8}) {
            require(value[pos] == '-', "invalid GUID");
            value.erase(pos, 1);
        }
    }
    for (auto& c : value) if (c >= 'A' && c <= 'F') c += 'a' - 'A';
    require(hex(value, 32), "invalid GUID");
    return value;
}

// ServerCharacterStore writes a one-line header followed by the binary upload.
// Older requests have no pin, so also check the upload's own identity and digest.
inline void character_copy(const fs::path& file, std::string_view name) {
    require(character_name(name), "unexpected character filename");
    std::ifstream in(file, std::ios::binary);
    std::string line;
    require(std::getline(in, line).good(), "missing character header");
    const auto h = object(line);
    const auto id = compact_guid(h.at("characterId").get<std::string>());
    const auto account = h.at("account").get<std::string>();
    uint64_t key = 0;
    auto parsed = std::from_chars(account.data(), account.data() + account.size(), key);
    require(parsed.ec == std::errc{} && parsed.ptr == account.data() + account.size() && key &&
            id != std::string(32, '0') && number(h.at("format")) == 1 && number(h.at("revision"), INT32_MAX) &&
            h.at("name").is_string() && !h.at("profile").get<std::string>().empty() &&
            h.at("created").is_string() && h.at("lastSaved").is_string(), "invalid character header");
    if (name.starts_with("account-")) {
        uint64_t disk = 0;
        const auto digits = name.substr(8, 16);
        require(std::from_chars(digits.data(), digits.data() + digits.size(), disk, 16).ec == std::errc{} && disk == key,
                "wrong character account");
    } else require(name.starts_with(id), "wrong character id");
    kui::Sha256 hash;
    char bytes[32768];
    require(in.peek() != std::char_traits<char>::eof(), "missing character upload");
    while (in.read(bytes, sizeof bytes) || in.gcount()) hash.update(bytes, static_cast<size_t>(in.gcount()));
    require(in.eof() && !in.bad() && h.at("sha256") == hash.hex(), "damaged character upload");
}
inline bool safe_leaf(std::string_view s) {
    return !s.empty() && s.front() != '.' && s.back() != '.' &&
           s.find_first_not_of("0123456789abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ-_.") == std::string_view::npos;
}
inline std::string revision_text(uint32_t rev) {
    const auto text = std::to_string(rev);
    return std::string(10 - text.size(), '0') + text;
}
inline uint32_t manifest_time(std::string_view name, uint32_t revision) {
    const auto prefix = revision_text(revision) + "-";
    require(name.starts_with(prefix) && name.ends_with(".json"), "wrong manifest generation");
    name.remove_prefix(prefix.size());
    name.remove_suffix(5);
    uint32_t time = 0;
    const auto r = std::from_chars(name.data(), name.data() + name.size(), time);
    require(r.ec == std::errc{} && name == std::to_string(time), "invalid manifest date");
    return time;
}

// A matching digest can still identify truncated JSON records from a partial
// export. Check the fixed layouts used by the managed entity and item decoders.
inline void position(const Json& pos) {
    require(pos.is_array() && pos.size() == 3, "invalid position");
    for (const auto& v : pos) require(v.is_number(), "invalid coordinate");
}
inline void item_fields(const Json& fields, size_t offset) {
    require(fields.is_array() && fields.size() >= 12 + offset, "truncated item fields");
    for (size_t i = 0; i < 12 + offset; ++i) {
        const auto& v = fields.at(i);
        if (i == offset || i == 7 + offset || i == 10 + offset) number(v);
        else if (v.is_number_unsigned()) number(v, INT32_MAX);
        else require(v.is_number_integer() && v.get<int64_t>() >= INT32_MIN && v.get<int64_t>() <= INT32_MAX,
                     "invalid item field");
    }
}
inline void records(const Json& list, bool entities) {
    require(list.is_array(), "missing records");
    for (const auto& row : list) {
        if (entities) {
            position(row.at("pos"));
            require(row.at("keys").is_object(), "missing entity keys");
            continue;
        }
        const auto& holder = row.at("holder");
        if (holder.value("kind", "") != "character") {
            position(holder.at("pos"));
            require(holder.at("template").is_string(), "missing holder template");
        }
        const auto& items = row.at("records");
        require(items.is_array(), "missing item records");
        for (const auto& item : items) {
            require(item.at("keys").is_object() && item.at("slot").is_number_integer(), "incomplete item");
            item_fields(item.at("rec"), 0);
            if (item.contains("alt"))
                for (const auto& alt : item.at("alt"))
                    require(alt.is_array() && alt.size() >= 2 && alt.at(0).is_number_unsigned() && alt.at(1).is_number_integer(),
                            "incomplete item observation");
        }
        if (row.contains("witness"))
            for (const auto& node : row.at("witness")) {
                const auto& entries = node.is_array() ? node : node.at("items");
                require(entries.is_array(), "missing witness items");
                for (const auto& entry : entries) item_fields(entry, 1);
            }
    }
}

struct Backup {
    std::string name, slot, world, manifest;
    uint32_t revision = 0, time = 0;
    std::map<std::string, std::string> hashes;
    std::string side() const { return "worlds/" + world + "/"; }
};

// Only paths discovered in the backup itself can reach a copy, and every one must have a role
// in this generation. A correct file list alone cannot make a partial manifest restorable.
template<class ReadHeader>
Backup validate(const fs::path& backups, const Json& request, ReadHeader header) {
    Backup b;
    b.name = request.at("backup").get<std::string>();
    require(safe_leaf(b.name) && !b.name.starts_with('_') && !b.name.ends_with(".partial"), "bad backup name");
    const auto dir = backups / b.name;
    require(present(dir) && present(dir / "backup.json"), "backup unavailable");
    // Older requests have no index digest. They still need a complete, verified inventory.
    const auto pin = request.value("indexSha256", std::string{});
    require(!request.contains("indexSha256") || hex(pin, 64), "bad index digest");
    const auto doc = document(dir / "backup.json", pin);
    const auto& saves = doc.at("saveFiles");
    require(number(doc.at("format")) == 1 && saves.is_array() && saves.size() == 1, "incomplete world backup");
    b.slot = saves.at(0).get<std::string>();
    b.world = doc.at("worldId").get<std::string>();
    b.revision = static_cast<uint32_t>(number(doc.at("revision")));
    b.time = static_cast<uint32_t>(number(doc.at("worldUnix")));
    require(slot_name(b.slot) && b.revision && request.at("worldId") == b.world &&
            number(request.at("revision")) == b.revision, "restore request does not match backup");
    const auto& rows = doc.at("files");
    require(rows.is_array(), "missing backup inventory");
    std::map<std::string, uint64_t> sizes;
    for (const auto& row : rows) {
        const auto path = row.at("path").get<std::string>();
        const auto sha = row.at("sha256").get<std::string>();
        require(hex(sha, 64) && b.hashes.emplace(path, sha).second, "invalid or duplicate backup entry");
        sizes.emplace(path, number(row.at("size"), INT64_MAX));
    }
    uint64_t total = 0;
    for (auto it = fs::recursive_directory_iterator(dir); it != fs::recursive_directory_iterator(); ++it) {
        require(it.depth() <= 4 && present(it->path()), "unexpected backup path");
        if (it->is_directory()) continue;
        require(it->is_regular_file(), "unexpected backup entry");
        const auto path = it->path().lexically_relative(dir).generic_string();
        if (path == "backup.json") continue;
        const auto size = it->file_size();
        require(sizes.contains(path) && sizes.at(path) == size && file_sha256(it->path()) == b.hashes.at(path),
                "unexpected or damaged backup file " + path);
        sizes.erase(path);
        total += size;
    }
    require(sizes.empty() && number(doc.at("bytes"), INT64_MAX) == total, "incomplete backup inventory");
    const std::string save = "savegame/" + b.slot;
    const auto h = header(dir / save);
    require(b.hashes.contains(save) && !h.id.empty() && h.id == b.world && h.revision == b.revision && h.time == b.time,
            "wrong world header");
    b.manifest = doc.at("dataManifest").get<std::string>();
    const bool pending = b.manifest == revision_text(b.revision) + ".pending.json";
    const auto time = pending ? 0 : manifest_time(b.manifest, b.revision);
    require(!time || !b.time || time == b.time, "mismatched manifest date");
    const auto path = b.side() + "manifests/" + b.manifest;
    const auto man = document(dir / path, b.hashes.at(path));
    require((!man.contains("world") || man.at("world") == b.world) &&
            (!man.contains("format") || number(man.at("format")) == 1) &&
            (!man.contains("revision") || number(man.at("revision")) == b.revision) &&
            (!man.contains("worldUnix") || number(man.at("worldUnix")) == time) &&
            (!man.contains("state") || man.at("state") == (pending ? "pending" : "committed")), "wrong sidecar manifest");
    const auto& bundles = man.at("bundles");
    require(bundles.is_object() && bundles.size() == number(doc.at("dataBundles")), "incomplete sidecar manifest");
    std::set<std::string> used{save, path};
    for (const auto& [scope, entry] : bundles.items()) {
        const auto sha = entry.at("sha256").template get<std::string>();
        require(hex(sha, 64), "invalid blob hash");
        const auto rel = b.side() + "blobs/" + sha.substr(0, 2) + "/" + sha + ".json";
        require(b.hashes.at(rel) == sha && (!entry.contains("size") || number(entry.at("size"), INT32_MAX) == fs::file_size(dir / rel)),
                "blob index mismatch");
        const auto blob = document(dir / rel, sha);
        if (!scope.starts_with("gate/")) {
            require(!blob.contains("scope") || blob.at("scope") == scope, "wrong blob scope");
            const bool entities = scope.starts_with("entity/");
            const bool instances = scope.starts_with("instances/") || scope.starts_with("character-instances/");
            if (entities || instances) records(blob.at(entities ? "entities" : "holders"), entities);
            else require(blob.at("keys").is_object(), "incomplete bundle");
        }
        used.insert(rel);
    }
    const auto chars = b.side() + "server-characters/";
    for (const auto& [rel, _] : b.hashes) {
        if (used.contains(rel)) continue;
        require(rel.starts_with(chars), "unexpected file in restore inventory");
        character_copy(dir / rel, rel.substr(chars.size()));
    }
    return b;
}
}  // namespace ksaves::restore
