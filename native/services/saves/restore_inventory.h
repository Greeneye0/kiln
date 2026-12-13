// SPDX-License-Identifier: MIT
#pragma once
#include "restore_policy.h"
#include "nlohmann/json.hpp"
#include <charconv>
#include <chrono>
#include <cmath>
#include <limits>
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

// Match WorldStore.ModValueDepth. Service records, inventory metadata, manifests
// and the transaction journal have no opaque mod values.
inline int mod_value_depth(std::string_view scope) {
    if (scope.starts_with("world/") || scope.starts_with("player/") || scope.starts_with("character/") ||
        scope.starts_with("carried/") || scope.starts_with("server-character/") || scope.starts_with("server-carried/")) return 2;
    if (scope.starts_with("entity/")) return 4;
    if (scope.starts_with("instances/") || scope.starts_with("character-instances/")) return 6;
    return 0;
}

inline Json object(const std::string& bytes, int value_depth = 0) {
    require(bytes.find('\0') == std::string::npos, "unexpected NUL in restore document");
    std::vector<std::set<std::string>> keys;
    bool in_key_map = false;
    auto check = [&](int depth, Json::parse_event_t event, Json& value) {
        using E = Json::parse_event_t;
        if (event == E::object_start || event == E::array_start) require(depth < 64 + value_depth, "restore document too deep");
        if (event == E::object_start) keys.emplace_back();
        if (event == E::object_end) keys.pop_back();
        if (event == E::key) {
            // Only values inside "keys" can repeat names. Restore copies their
            // original bytes, never the parser's last-property representation.
            const auto& name = value.get_ref<const std::string&>();
            if (depth < value_depth) in_key_map = depth == value_depth - 1 && name == "keys";
            if (!in_key_map || depth <= value_depth)
                require(keys.back().insert(name).second, "duplicate restore property");
        }
        return true;
    };
    auto doc = Json::parse(bytes, check);
    require(doc.is_object(), "expected restore object");
    return doc;
}

inline Json document(const fs::path& path, const std::string& expected = {}, int value_depth = 0) {
    std::ifstream in(path, std::ios::binary);
    require(in.good(), "cannot open restore document");
    const std::string bytes{std::istreambuf_iterator<char>(in), {}};
    require(expected.empty() || digest(bytes) == expected, "restore document changed since staging");
    return object(bytes, value_depth);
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

// DateTimeOffset as written by System.Text.Json, including fractional seconds
// and non-UTC offsets. Invalid dates would strand the character at next join.
inline void character_time(std::string_view s) {
    auto digits = [&](size_t at, size_t length) {
        unsigned n = 0;
        require(at + length <= s.size(), "truncated character date");
        const auto end = s.data() + at + length;
        const auto r = std::from_chars(s.data() + at, end, n);
        require(r.ec == std::errc{} && r.ptr == end, "invalid character date");
        return n;
    };
    require(s.size() >= 20 && s[4] == '-' && s[7] == '-' && s[10] == 'T' && s[13] == ':' && s[16] == ':',
            "invalid character timestamp");
    using namespace std::chrono;
    const auto y = digits(0, 4);
    const auto date = year(static_cast<int>(y)) / month(digits(5, 2)) / day(digits(8, 2));
    const auto h = digits(11, 2), m = digits(14, 2), sec = digits(17, 2);
    require(y && date.ok() && h < 24 && m < 60 && sec < 60, "invalid character date or time");
    s.remove_prefix(19);
    bool fraction = false;
    if (s.starts_with('.')) {
        const auto end = s.find_first_not_of("0123456789", 1);
        require(end >= 2 && end <= 8, "invalid character timestamp fraction");
        fraction = digits(1, end - 1) != 0;
        s.remove_prefix(end);
    }
    int offset = 0;
    if (s != "Z") {
        require(s.size() == 6 && (s[0] == '+' || s[0] == '-') && s[3] == ':', "invalid character offset");
        const auto mins = digits(4, 2);
        offset = static_cast<int>(digits(1, 2) * 60 + mins);
        require(mins < 60 && offset <= 14 * 60, "invalid character offset");
        if (s[0] == '-') offset = -offset;
    }
    const auto utc = sys_days(date) + hours(h) + minutes(m) + seconds(sec) - minutes(offset);
    const auto start = sys_days(year(1) / 1 / 1);
    require((utc > start || (utc == start && fraction)) && utc < sys_days(year(10000) / 1 / 1), "invalid character date range");
}

inline void signed_field(const Json& v);
inline void character_metadata(const Json& h) {
    auto profile = [](const Json& node) {
        require(node.at("profile").get<std::string>().find_first_not_of(" \t\r\n\f\v") != std::string::npos,
                "missing character profile");
    };
    auto guid = [](const Json& node) {
        const auto value = node.get<std::string>();
        require(value.size() == 36, "invalid character header GUID");
        compact_guid(value);
    };
    profile(h);
    character_time(h.at("created").get<std::string>());
    character_time(h.at("lastSaved").get<std::string>());
    if (h.contains("playSeconds")) number(h.at("playSeconds"), INT64_MAX);
    if (h.contains("level") && !h.at("level").is_null()) signed_field(h.at("level"));
    if (h.contains("definition") && !h.at("definition").is_null()) require(h.at("definition").is_string(), "bad character definition");
    if (h.contains("respawnScene") && !h.at("respawnScene").is_null()) number(h.at("respawnScene"));
    if (h.contains("origins")) {
        const auto& origins = h.at("origins");
        require(origins.is_object(), "invalid item origins");
        for (auto key : {"inventory", "equipment"}) if (origins.contains(key)) guid(origins.at(key));
    }
    if (h.contains("pending") && !h.at("pending").is_null()) {
        const auto& change = h.at("pending");
        profile(change);
        if (change.contains("recreate")) require(change.at("recreate").is_boolean(), "invalid recreate flag");
        const auto& parts = change.at("parts");
        require(parts.is_array() && !parts.empty(), "missing character parts");
        std::set<uint64_t> seen;
        // CharacterPart.Quests through CharacterPart.ModData.
        for (const auto& part : parts) require(seen.insert(number(part, 9)).second, "duplicate character part");
    }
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
            h.at("name").is_string() && h.at("characterId").get<std::string>().size() == 36, "invalid character header");
    character_metadata(h);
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
inline void signed_field(const Json& v) {
    if (v.is_number_unsigned()) number(v, INT32_MAX);
    else require(v.is_number_integer() && v.get<int64_t>() >= INT32_MIN && v.get<int64_t>() <= INT32_MAX,
                 "invalid signed field");
}
inline void item_fields(const Json& fields, size_t offset) {
    require(fields.is_array() && fields.size() >= 12 + offset, "truncated item fields");
    for (size_t i = 0; i < 12 + offset; ++i) {
        const auto& v = fields.at(i);
        if (i == offset || i == 7 + offset || i == 10 + offset) number(v);
        else signed_field(v);
    }
}
inline bool has(const Json& obj, const char* key) { return obj.contains(key) && !obj.at(key).is_null(); }
inline void metadata(const Json& obj, std::initializer_list<const char*> strings, std::initializer_list<const char*> flags,
                     std::initializer_list<const char*> signedFields, std::initializer_list<const char*> unsignedFields) {
    for (auto key : strings) if (has(obj, key)) require(obj.at(key).is_string(), "bad record text");
    for (auto key : flags) if (has(obj, key)) require(obj.at(key).is_boolean(), "bad record flag");
    for (auto key : signedFields) if (has(obj, key)) signed_field(obj.at(key));
    for (auto key : unsignedFields) if (has(obj, key)) number(obj.at(key));
}
inline void records(const Json& blob, std::string_view scope, bool entities) {
    const bool player = scope.starts_with("character-instances/");
    const bool server = scope.starts_with("character-instances/server/");
    std::string_view owner;
    if (player) {
        scope.remove_prefix(server ? sizeof("character-instances/server/") - 1 : sizeof("character-instances/") - 1);
        const auto slash = scope.find('/');
        require(slash != std::string_view::npos && slash + 1 < scope.size(), "invalid character scope");
        owner = scope.substr(0, slash);
        require(owner.size() > 17 && hex(owner.substr(0, 16), 16) && owner[16] == '.' &&
                ((server && owner.substr(17) == "account") || hex(owner.substr(17), 32)), "invalid character key");
        if (server) {
            compact_guid(blob.at("inventory").get<std::string>());
            compact_guid(blob.at("equipment").get<std::string>());
        }
    }
    if (entities) metadata(blob, {}, {"strict"}, {}, {});
    const auto& list = blob.at(entities ? "entities" : "holders");
    require(list.is_array(), "missing records");
    for (const auto& row : list) {
        if (entities) {
            position(row.at("pos"));
            require(row.at("keys").is_object(), "missing entity keys");
            metadata(row, {"name", "waiting"}, {}, {"missed"}, {});
            if (has(row, "template")) compact_guid(row.at("template").get<std::string>());
            if (has(row, "yaw"))
                require(row.at("yaw").is_number() && std::abs(row.at("yaw").get<double>()) <= (std::numeric_limits<float>::max)(),
                        "invalid entity yaw");
            continue;
        }
        const auto& holder = row.at("holder");
        metadata(row, {"aside"}, {"crowded"}, {"missed"}, {"last", "joins"});
        metadata(holder, {"name"}, {"mobile"}, {}, {});
        if (player) {
            const auto actual = holder.value("character", std::string(owner));
            require(holder.at("kind") == "character" && actual.size() == 49 && actual.starts_with(owner.substr(0, 17)) &&
                    hex(actual.substr(17), 32) && actual.substr(17) != std::string(32, '0') &&
                    (owner.ends_with(".account") || owner == actual), "wrong character holder");
        } else {
            require(!has(holder, "kind") || holder.at("kind") == "world", "wrong world holder");
            position(holder.at("pos"));
            compact_guid(holder.at("template").get<std::string>());
        }
        const auto& items = row.at("records");
        require(items.is_array(), "missing item records");
        for (const auto& item : items) {
            require(item.at("keys").is_object(), "incomplete item");
            signed_field(item.at("slot"));
            metadata(item, {"id", "state", "why"}, {"gone", "partOnly"}, {"missed", "lastSlot"}, {"seen", "since"});
            item_fields(item.at("rec"), 0);
            if (has(item, "alt")) {
                require(item.at("alt").is_array(), "invalid item observations");
                for (const auto& alt : item.at("alt")) {
                    require(alt.is_array() && alt.size() >= 2, "incomplete item observation");
                    number(alt.at(0));
                    signed_field(alt.at(1));
                }
            }
        }
        if (has(row, "witness")) {
            require(row.at("witness").is_object(), "invalid witness map");
            for (const auto& [obs, node] : row.at("witness").items()) {
                uint32_t gen = 0;
                auto parsed = std::from_chars(obs.data(), obs.data() + obs.size(), gen);
                require(parsed.ec == std::errc{} && parsed.ptr == obs.data() + obs.size(), "invalid witness generation");
                metadata(node, {}, {"settled"}, {}, {});
                const auto& entries = node.is_array() ? node : node.at("items");
                require(entries.is_array(), "missing witness items");
                for (const auto& entry : entries) item_fields(entry, 1);
            }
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
        const auto blob = document(dir / rel, sha, mod_value_depth(scope));
        if (!scope.starts_with("gate/")) {
            require(!blob.contains("format") || number(blob.at("format")) == 1, "unsupported bundle format");
            require(!blob.contains("scope") || blob.at("scope") == scope, "wrong blob scope");
            const bool entities = scope.starts_with("entity/");
            const bool instances = scope.starts_with("instances/") || scope.starts_with("character-instances/");
            if (entities || instances) records(blob, scope, entities);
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
