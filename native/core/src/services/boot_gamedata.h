// SPDX-License-Identifier: MIT
// gate: binder definitions (boot: the definitions read of OnBoot, before the registry stage: Kiln's own offline game-data snapshot files, never game memory; from resources-ready on the registries and their views answer, G3)
// kiln.boot's offline game-data view (kiln_boot.h read_resource; Kiln.IReadOnlyGameData.Read): a reader of the boot
// game-data snapshot, format 1 (docs/kiln/modding/boot-gamedata.md). The snapshot is made before the start by
// `kiln boot-snapshot`; this reads it and nothing else: never a live registry, never the game's archive beyond the
// 64 KiB that hold its version string, never a directory whose name is not the key computed here, and it never writes.
//
// Header-only and free of the core's other headers but sha256_blocks.h beside it, so boot_service.cpp and its host test compile it as it is.
// Threads: open() and read() are boot-thread calls (kiln_boot.h); a mutex of the reader's own guards its indexes all
// the same, and no caller's lock is needed or held across its file IO.
//
// Paths: a file name is always "<kind>.index.json" or "<kind>.data" of the four fixed kinds below, or
// "resources.index.json"; the query's text is only ever a key into a loaded index, never part of a path.
#pragma once
#include <algorithm>
#include <map>
#include <array>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>
#include <string_view>
#include <tuple>
#include <unordered_map>
#include <utility>
#include <vector>

#include "kiln_api.h"
#include "nlohmann/json.hpp"
#include "sha256_blocks.h"

namespace kiln::boot_gd {

constexpr size_t kKfcHeadMax = 64u << 10;      // bytes of <exe stem>.kfc read for its version string
constexpr uint64_t kIndexMax = 32ull << 20;    // bytes of one <kind>.index.json (and of index.json): larger is refused; the producer writes none larger (snapshot.py INDEX_MAX)
constexpr uint64_t kOffsetMax = 1ull << 53;    // offsets and lengths are below this (the contract)
constexpr size_t kWrapperMax = 256;            // bytes of {"resourceId",...} around a value
constexpr const char* kKinds[4] = {"items", "templates", "skills", "materials"};
constexpr const char* kHint =
    "no game-data snapshot for this game build: start through the Kiln launcher, or run `kiln boot-snapshot --game <dir>`";
// Every resource of the archive by type (kiln-bootsnap 2 on): optional, a snapshot of an older producer serves the rest
constexpr const char* kResources = "resources.index.json";
constexpr const char* kResourcesData = "resources.data";
constexpr const char* kNoResources =
    "this snapshot predates the resource list: start through the Kiln launcher or run `kiln boot-snapshot --game <dir> --force`";
constexpr size_t kTypeNameMax = 160;

/// 32-bit FNV-1a of a name's bytes: the game's type hash of a qualified type name (tools/bootsnap kinds.fnv1a32).
inline uint32_t fnv1a32(std::string_view s) {
    uint32_t h = 0x811C9DC5u;
    for (const char c : s) h = (h ^ static_cast<uint8_t>(c)) * 0x01000193u;
    return h;
}

/// A qualified type name as a query may give it: "keen::SceneResource". Letters, digits, '_' and ':', at least one
/// "::", at most 160 bytes.
inline bool type_name_ok(std::string_view s) {
    if (s.empty() || s.size() > kTypeNameMax || s.find("::") == std::string_view::npos) return false;
    for (const char c : s)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == ':')) return false;
    return true;
}

// ---- SHA-256 (FIPS 180-4), for the key and the files' checksums: the core's own hash is the OS's and the host test has
// none. Streaming, so a data file of hundreds of MiB is hashed in blocks (sha256_blocks.h: the processor's own SHA
// instructions where it has them).
class Sha256 {
   public:
    Sha256& update(const void* data, size_t n) {
        const auto* p = static_cast<const uint8_t*>(data);
        bytes_ += n;
        while (n) {
            if (!fill_ && n >= sizeof block_) {  // whole blocks from where they are
                const size_t blocks = n / sizeof block_;
                sha256_blocks::run(h_, p, blocks);
                p += blocks * sizeof block_, n -= blocks * sizeof block_;
                continue;
            }
            const size_t take = std::min(n, sizeof block_ - fill_);
            std::memcpy(block_ + fill_, p, take);
            fill_ += take, p += take, n -= take;
            if (fill_ == sizeof block_) sha256_blocks::run(h_, block_, 1), fill_ = 0;
        }
        return *this;
    }
    Sha256& update(std::string_view s) { return update(s.data(), s.size()); }
    std::array<uint8_t, 32> final() {
        const uint64_t bits = bytes_ * 8;
        const uint8_t one = 0x80, zero = 0;
        update(&one, 1);
        while (fill_ != 56) update(&zero, 1);
        uint8_t len[8];
        for (int i = 0; i < 8; ++i) len[i] = static_cast<uint8_t>(bits >> (56 - i * 8));
        update(len, 8);
        std::array<uint8_t, 32> out{};
        for (int i = 0; i < 8; ++i)
            for (int j = 0; j < 4; ++j) out[static_cast<size_t>(i * 4 + j)] = static_cast<uint8_t>(h_[i] >> (24 - j * 8));
        return out;
    }

   private:
    uint32_t h_[8] = {0x6a09e667, 0xbb67ae85, 0x3c6ef372, 0xa54ff53a, 0x510e527f, 0x9b05688c, 0x1f83d9ab, 0x5be0cd19};
    uint8_t block_[64] = {};
    size_t fill_ = 0;
    uint64_t bytes_ = 0;
};

inline std::array<uint8_t, 32> sha256(std::string_view data) { return Sha256().update(data).final(); }

inline std::string hex_of(const std::array<uint8_t, 32>& d) {
    static constexpr char digits[] = "0123456789abcdef";
    std::string out;
    for (const uint8_t b : d) out += digits[b >> 4], out += digits[b & 15];
    return out;
}

/// The SHA-256 of a whole file as lower-case hex, read in 1 MiB blocks; empty when it cannot be read.
inline std::string file_sha256(const std::filesystem::path& file) {
    std::ifstream in(file, std::ios::binary);
    if (!in) return {};
    Sha256 h;
    std::string block(1u << 20, '\0');
    while (in) {
        in.read(block.data(), static_cast<std::streamsize>(block.size()));
        const auto got = in.gcount();
        if (got > 0) h.update(block.data(), static_cast<size_t>(got));
    }
    if (in.bad() || !in.eof()) return {};
    return hex_of(h.final());
}

inline bool lower_hex(std::string_view s, size_t n) {
    if (s.size() != n) return false;
    for (const char c : s)
        if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
    return true;
}

inline std::string lowered(std::string_view s) {
    std::string out(s);
    for (char& c : out)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return out;
}

/// The key of the snapshot for a game build: the first 32 hex digits of SHA-256("<exe sha256 hex>\n<kfc version>").
inline std::string key_of(std::string_view exe_sha256, std::string_view kfc_version) {
    std::string text(exe_sha256);
    text += '\n';
    text += kfc_version;
    static constexpr char digits[] = "0123456789abcdef";
    std::string key;
    const auto digest = sha256(text);
    for (size_t i = 0; i < 16; ++i) {
        key += digits[digest[i] >> 4];
        key += digits[digest[i] & 15];
    }
    return key;
}

/// Up to `max` bytes of `file` from `offset`. False when it cannot be opened or holds fewer than `want` bytes there
/// (want 0: whatever is there, at most max).
inline bool read_at(const std::filesystem::path& file, uint64_t offset, size_t max, size_t want, std::string* out) {
    std::ifstream in(file, std::ios::binary);
    if (!in) return false;
    if (offset && !in.seekg(static_cast<std::streamoff>(offset))) return false;
    out->resize(max);
    in.read(out->data(), static_cast<std::streamsize>(max));
    out->resize(static_cast<size_t>(in.gcount()));
    return want == 0 || out->size() >= want;
}

/// The version string of a KFC4 file: header 0x10 holds {u32 rel, u32 len}, the string is the len bytes at 0x10 + rel.
/// One read of at most 64 KiB. False with *why when the file is missing, short, not KFC4 or the string lies outside
/// what was read.
inline bool kfc_version(const std::filesystem::path& kfc, std::string* version, std::string* why) {
    std::string head;
    if (!read_at(kfc, 0, kKfcHeadMax, 0, &head)) return *why = "the game's .kfc file could not be opened", false;
    if (head.size() < 0x18) return *why = "the game's .kfc file is shorter than its header", false;
    if (std::memcmp(head.data(), "KFC4", 4) != 0) return *why = "the game's .kfc file does not start with KFC4", false;
    auto u32 = [&](size_t at) {
        const auto* p = reinterpret_cast<const uint8_t*>(head.data() + at);
        return static_cast<uint32_t>(p[0]) | static_cast<uint32_t>(p[1]) << 8 | static_cast<uint32_t>(p[2]) << 16 |
               static_cast<uint32_t>(p[3]) << 24;
    };
    const uint64_t at = 0x10ull + u32(0x10), len = u32(0x14);
    if (len == 0 || at + len > head.size())
        return *why = "the version string of the game's .kfc file lies outside its first 64 KiB", false;
    version->assign(head.data() + at, static_cast<size_t>(len));
    return true;
}

class Reader {
   public:
    /// Looks for the snapshot of this game build under `root` (kiln/data/boot-gamedata). True: it is there and passed
    /// every test of the contract. False: *why names the first test that failed; nothing is read afterwards.
    bool open(const std::filesystem::path& root, std::string_view exe_sha256, const std::filesystem::path& kfc, std::string* why) {
        std::lock_guard lk(mutex_);
        open_ = false;
        for (auto& k : kinds_) k = Kind{};
        resources_loaded_ = false;
        resources_.clear();
        by_component_.clear();  // answers of another snapshot
        drop_resource_list();
        has_resource_list_ = false;
        if (!lower_hex(exe_sha256, 64)) return *why = "the game executable's SHA-256 is not known", false;
        std::string version;
        if (!kfc_version(kfc, &version, why)) return false;
        key_ = key_of(exe_sha256, version);
        dir_ = root / key_;  // the only directory ever opened: 32 hex digits computed here
        std::error_code ec;
        if (!std::filesystem::is_directory(dir_, ec)) return *why = "there is no snapshot directory " + key_, false;
        const auto index = dir_ / "index.json";
        const auto size = std::filesystem::file_size(index, ec);
        if (ec) return *why = "the snapshot " + key_ + " has no index.json (it was not finished)", false;
        std::string text;
        if (size > kIndexMax || !read_at(index, 0, static_cast<size_t>(size), static_cast<size_t>(size), &text))
            return *why = "the snapshot's index.json could not be read", false;
        const auto j = nlohmann::json::parse(text, nullptr, false);
        if (!j.is_object()) return *why = "the snapshot's index.json is not a JSON object", false;
        const auto format = j.find("format");
        if (format == j.end() || !format->is_number_integer() || *format != 1)
            return *why = "the snapshot's format is not 1 (this Kiln reads format 1)", false;
        const auto key = j.find("key");
        if (key == j.end() || !key->is_string() || key->get_ref<const std::string&>() != key_)
            return *why = "the snapshot's index.json names another key than its directory " + key_, false;
        for (const char* kind : kKinds)
            for (const char* ext : {".index.json", ".data"})
                if (!std::filesystem::is_regular_file(dir_ / (std::string(kind) + ext), ec))
                    return *why = "the snapshot " + key_ + " has no " + kind + ext, false;
        // the producer's checksums of the eight files (since the 08b review): checked by verify() before anything is
        // served; a snapshot written before them has none and is read as before
        checksums_.clear();
        verified_ = false;
        damaged_.clear();
        if (const auto sums = j.find("checksums"); sums != j.end()) {
            for (const char* kind : kKinds)
                for (const char* ext : {".index.json", ".data"}) {
                    const std::string name = std::string(kind) + ext;
                    const auto it = sums->is_object() ? sums->find(name) : sums->end();
                    if (it == sums->end() || !it->is_string() || !lower_hex(it->get_ref<const std::string&>(), 64))
                        return *why = "the snapshot " + key_ + " is damaged: index.json has no valid checksum of " + name, false;
                    checksums_.emplace_back(name, it->get<std::string>());
                }
            // resources.index.json and resources.data (kiln-bootsnap 2): optional; listed, each is checked with the others
            // and has to be there, and the list serves only with both
            int listed = 0;
            for (const char* name : {kResources, kResourcesData}) {
                const auto it = sums->is_object() ? sums->find(name) : sums->end();
                if (it == sums->end()) continue;
                if (!it->is_string() || !lower_hex(it->get_ref<const std::string&>(), 64))
                    return *why = "the snapshot " + key_ + " is damaged: index.json has no valid checksum of " + name, false;
                if (!std::filesystem::is_regular_file(dir_ / name, ec))
                    return *why = "the snapshot " + key_ + " is damaged: index.json lists " + name + ", which is missing", false;
                checksums_.emplace_back(name, it->get<std::string>());
                ++listed;
            }
            has_resource_list_ = listed == 2;
        } else {
            // a snapshot from before checksums: the list is read when it is there
            has_resource_list_ = std::filesystem::is_regular_file(dir_ / kResources, ec) && std::filesystem::is_regular_file(dir_ / kResourcesData, ec);
        }
        open_ = true;
        ++opens_;
        return true;
    }

    /// Checks every file against index.json's checksums, once per process (a boot profile does it before any read; a
    /// read does it at the latest). True: they match, or the snapshot predates checksums. False: *why says which file is
    /// damaged, and the reader is closed (nothing of it is served).
    bool verify(std::string* why) {
        std::lock_guard lk(mutex_);
        return verify_locked(why);
    }
    bool has_checksums() const {
        std::lock_guard lk(mutex_);
        return !checksums_.empty();
    }
    size_t checksum_count() const {  // the files index.json's checksums cover (8, or 10 with the resource list)
        std::lock_guard lk(mutex_);
        return checksums_.size();
    }
    /// The boot generation is over (published or aborted): nothing reads the snapshot any more in this process, so the
    /// parsed resource list (several MB of maps on a client) is let go. A later read would load it again.
    void release_resource_list() {
        std::lock_guard lk(mutex_);
        drop_resource_list();
    }

    bool is_open() const {
        std::lock_guard lk(mutex_);
        return open_;
    }
    std::string key() const {
        std::lock_guard lk(mutex_);
        return key_;
    }

    // For a digest of what the snapshot serves (boot_archive_view.h): the files it serves and where they are.
    /// index.json's checksums, file name -> SHA-256 hex, in index.json's order; empty for a snapshot written before them.
    std::vector<std::pair<std::string, std::string>> checksums() const {
        std::lock_guard lk(mutex_);
        return checksums_;
    }
    /// The files a read can open: the eight of the four kinds, and the two of the resource list when it serves.
    std::vector<std::string> files() const {
        std::lock_guard lk(mutex_);
        std::vector<std::string> out;
        for (const char* kind : kKinds)
            for (const char* ext : {".index.json", ".data"}) out.push_back(std::string(kind) + ext);
        if (has_resource_list_) out.insert(out.end(), {kResources, kResourcesData});
        return out;
    }
    std::filesystem::path dir() const {
        std::lock_guard lk(mutex_);
        return dir_;
    }
    /// How many times open() found a snapshot: a digest cached for one opening is stale after the next.
    uint64_t opens() const {
        std::lock_guard lk(mutex_);
        return opens_;
    }

    /// One query of the grammar kiln.boot checked (item:, template:, skill:, material:, resource:, names:<kind>,
    /// names:templates/<component type>, names:resources/<qualified type name>).
    ///   KILN_OK              *json holds {"resourceId","typeHash","part","value"}; *value_bytes the value's length
    ///   KILN_ERR_BUFFER_TOO_SMALL  capacity (which counts the NUL) is too small: *required is set, no data is read
    ///   KILN_ERR_NOT_FOUND   no such record in the snapshot
    ///   KILN_ERR_UNAVAILABLE no snapshot, an index or entry that is broken, a value over `result_max` or one that
    ///                        would take the author over `budget_left`; *why says which
    KilnResult read(std::string_view query, size_t capacity, size_t result_max, uint64_t budget_left, std::string* json,
                    size_t* required, size_t* value_bytes, std::string* why) {
        std::lock_guard lk(mutex_);
        if (!open_) return *why = damaged_.empty() ? "no snapshot" : damaged_, KILN_ERR_UNAVAILABLE;
        if (!verify_locked(why)) return KILN_ERR_UNAVAILABLE;
        const auto colon = query.find(':');
        if (colon == std::string_view::npos) return KILN_ERR_INVALID_ARGUMENT;
        const std::string_view form = query.substr(0, colon), arg = query.substr(colon + 1);
        const Entry* e = nullptr;
        size_t kind = 0;
        if (form == "names" && arg.substr(0, 10) == "resources/")
            return read_resource_list(arg.substr(10), capacity, result_max, budget_left, json, required, value_bytes, why);
        if (form == "names") {
            // names:<kind>: the names of one kind's index, sorted, as {"names": [...]} (no resource of its own)
            // names:templates/<component type>: the templates whose record has a component of that type
            std::string component;
            std::string_view which = arg;
            if (const auto slash = arg.find('/'); slash != std::string_view::npos) {
                component = std::string(arg.substr(slash + 1));
                which = arg.substr(0, slash);
            }
            kind = which == "items" ? 0 : which == "templates" ? 1 : which == "skills" ? 2 : which == "materials" ? 3 : 4;
            if (kind == 4 || (!component.empty() && kind != 1)) return KILN_ERR_INVALID_ARGUMENT;
            if (!load(kind, why)) return KILN_ERR_UNAVAILABLE;
            std::vector<std::string> names;
            if (component.empty()) {
                names.reserve(kinds_[kind].entries.size());
                for (const auto& [name, _] : kinds_[kind].entries) names.push_back(name);
            } else if (const auto hit = by_component_.find(component); hit != by_component_.end()) {
                names = hit->second;
            } else {
                // one pass over templates.data. The producer writes compact JSON, a variant as {"$type":"<name>",...}: a
                // record that has the text at all is read as JSON, and only its own "components" count (a variant of
                // that type nested in a component's data is not one of the template's components)
                const auto data = dir_ / "templates.data";
                std::ifstream in(data, std::ios::binary);
                if (!in) return *why = "templates.data could not be read", KILN_ERR_UNAVAILABLE;
                const std::string needle = "\"$type\":\"" + component + "\"";
                std::string value;
                for (const auto& [name, e] : kinds_[kind].entries) {
                    if (e.length > (64u << 20)) continue;
                    value.resize(static_cast<size_t>(e.length));
                    in.seekg(static_cast<std::streamoff>(e.offset));
                    if (!in.read(value.data(), static_cast<std::streamsize>(value.size()))) return *why = "templates.data could not be read", KILN_ERR_UNAVAILABLE;
                    if (value.find(needle) == std::string::npos) continue;
                    const auto record = nlohmann::json::parse(value, nullptr, false);
                    const auto list = record.is_object() ? record.find("components") : record.end();
                    if (list == record.end() || !list->is_array()) continue;
                    for (const auto& c : *list)
                        if (c.is_object() && c.contains("$type") && c["$type"].is_string() && c["$type"].get_ref<const std::string&>() == component) {
                            names.push_back(name);
                            break;
                        }
                }
                // kept for the process; a mod that asks for many types does not grow it past kComponentQueriesKept
                if (by_component_.size() >= kComponentQueriesKept) by_component_.clear();
                by_component_[component] = names;
            }
            std::sort(names.begin(), names.end());
            const std::string value = nlohmann::json{{"names", names}}.dump();
            const std::string head = "{\"resourceId\":\"00000000-0000-0000-0000-000000000000\",\"typeHash\":\"00000000\",\"part\":0,\"value\":";
            if (value.size() > result_max || head.size() + value.size() + 2 > result_max)
                return *why = "the list of names is larger than one result may be", KILN_ERR_UNAVAILABLE;
            if (value.size() > budget_left) return *why = "the mod's game-data budget is spent", KILN_ERR_UNAVAILABLE;
            const size_t need = head.size() + value.size() + 2;
            if (capacity < need) return *required = need, KILN_ERR_BUFFER_TOO_SMALL;
            *json = head + value + "}";
            *value_bytes = value.size();
            return KILN_OK;
        }
        if (form == "resource") {
            if (!load_resources(why)) return KILN_ERR_UNAVAILABLE;
            // <GUID>/<8 hex type hash>/<part>, or <GUID>/<qualified type name>/<part>: the name stands for its FNV-1a hash
            std::string key = lowered(arg);
            const auto a = arg.find('/'), b = arg.rfind('/');
            if (a != std::string_view::npos && b > a && !lower_hex(lowered(arg.substr(a + 1, b - a - 1)), 8)) {
                char hash[9];
                std::snprintf(hash, sizeof hash, "%08x", fnv1a32(arg.substr(a + 1, b - a - 1)));
                key = lowered(arg.substr(0, a)) + "/" + hash + std::string(arg.substr(b));
            }
            const auto it = resources_.find(key);
            if (it != resources_.end()) {
                kind = it->second.first;
                e = it->second.second;
            } else {
                // any other resource: its value in resources.data (from the list, loaded once). A snapshot without the
                // list still knows every item and template: a miss of those two types is not found, not unavailable
                if (!has_resource_list_ && (key.find("/" + hex8(fnv1a32("keen::ItemInfo")) + "/") != std::string::npos ||
                                            key.find("/" + hex8(fnv1a32("keen::ecs::TemplateResource")) + "/") != std::string::npos))
                    return *why = "not in the boot snapshot", KILN_ERR_NOT_FOUND;
                if (!load_resource_list(why)) return KILN_ERR_UNAVAILABLE;
                const auto hit = res_values_.find(key);
                if (hit == res_values_.end()) return *why = "not in the boot snapshot", KILN_ERR_NOT_FOUND;
                if (hit->second.length == 0)
                    return *why = "the boot snapshot lists this resource but does not hold its value (index.json's skipped says why)",
                           KILN_ERR_UNAVAILABLE;
                kind = 4;
                e = &hit->second;
            }
        } else {
            kind = form == "item" ? 0 : form == "template" ? 1 : form == "skill" ? 2 : form == "material" ? 3 : 4;
            if (kind == 4) return KILN_ERR_INVALID_ARGUMENT;
            if (!load(kind, why)) return KILN_ERR_UNAVAILABLE;
            const auto it = kinds_[kind].entries.find(kind == 2 ? lowered(arg) : std::string(arg));
            if (it == kinds_[kind].entries.end()) return *why = "not in the boot snapshot", KILN_ERR_NOT_FOUND;
            e = &it->second;
        }
        const std::string head = "{\"resourceId\":\"" + e->guid + "\",\"typeHash\":\"" + e->type + "\",\"part\":" + std::to_string(e->part) +
                                 ",\"value\":";
        // the whole result with its '}' and its NUL is at most result_max
        if (e->length > result_max || head.size() + e->length + 2 > result_max)
            return *why = "the record is larger than one result may be", KILN_ERR_UNAVAILABLE;
        if (e->length > budget_left) return *why = "the mod's game-data budget is spent", KILN_ERR_UNAVAILABLE;
        const size_t need = head.size() + static_cast<size_t>(e->length) + 2;
        if (capacity < need) return *required = need, KILN_ERR_BUFFER_TOO_SMALL;  // the only answer that sets it
        // the entry has to lie inside its data file: never read past it, never answer with a short read
        const std::string file_kind = kind == 4 ? "resources" : kKinds[kind];
        const auto data = dir_ / (file_kind + ".data");
        std::error_code ec;
        const auto size = std::filesystem::file_size(data, ec);
        if (ec || e->offset > size || e->length > size - e->offset)
            return *why = std::string("an entry of ") + file_kind + ".index.json points outside " + file_kind + ".data",
                   KILN_ERR_UNAVAILABLE;
        std::string value;
        if (!read_at(data, e->offset, static_cast<size_t>(e->length), static_cast<size_t>(e->length), &value))
            return *why = std::string(file_kind) + ".data could not be read", KILN_ERR_UNAVAILABLE;
        // one complete JSON object, as the contract says: anything else would break the result around it
        const auto first = value.find_first_not_of(" \t\r\n");
        if (first == std::string::npos || value[first] != '{' || !nlohmann::json::accept(value))
            return *why = std::string("an entry of ") + file_kind + ".data is not one JSON object", KILN_ERR_UNAVAILABLE;
        *json = head;
        *json += value;
        *json += '}';
        *value_bytes = value.size();
        return KILN_OK;
    }

   private:
    // names:resources/<qualified type name>: every resource of that type, from resources.index.json
    KilnResult read_resource_list(std::string_view type, size_t capacity, size_t result_max, uint64_t budget_left, std::string* json,
                                  size_t* required, size_t* value_bytes, std::string* why) {
        if (!type_name_ok(type)) return KILN_ERR_INVALID_ARGUMENT;
        if (!load_resource_list(why)) return KILN_ERR_UNAVAILABLE;
        auto it = res_types_.find(std::string(type));
        if (it == res_types_.end()) {
            // a type the producer's reflection lacked is listed under its hash: the name's hash finds it
            char hash[9];
            std::snprintf(hash, sizeof hash, "%08x", fnv1a32(type));
            if (const auto h = res_by_hash_.find(hash); h != res_by_hash_.end()) it = res_types_.find(h->second);
        }
        if (it == res_types_.end() || it->second.entries.empty()) return *why = "no resource of this type in the boot snapshot", KILN_ERR_NOT_FOUND;
        const ResType& t = it->second;
        nlohmann::ordered_json names = nlohmann::ordered_json::array(), list = nlohmann::ordered_json::array();
        std::vector<std::string_view> distinct;
        distinct.reserve(t.entries.size());
        for (const auto& e : t.entries) {
            distinct.push_back(e.name.empty() ? std::string_view(e.guid) : std::string_view(e.name));
            list.push_back(nlohmann::ordered_json{{"resourceId", e.guid}, {"part", e.part}, {"name", e.name}});
        }
        std::sort(distinct.begin(), distinct.end());
        distinct.erase(std::unique(distinct.begin(), distinct.end()), distinct.end());
        for (const auto n : distinct) names.push_back(std::string(n));
        const std::string value = nlohmann::ordered_json{{"names", std::move(names)}, {"resources", std::move(list)}}.dump();
        const std::string head = "{\"resourceId\":\"00000000-0000-0000-0000-000000000000\",\"typeHash\":\"" + t.hash + "\",\"part\":0,\"value\":";
        if (value.size() > result_max || head.size() + value.size() + 2 > result_max)
            return *why = "the list of resources is larger than one result may be", KILN_ERR_UNAVAILABLE;
        if (value.size() > budget_left) return *why = "the mod's game-data budget is spent", KILN_ERR_UNAVAILABLE;
        const size_t need = head.size() + value.size() + 2;
        if (capacity < need) return *required = need, KILN_ERR_BUFFER_TOO_SMALL;
        *json = head + value + "}";
        *value_bytes = value.size();
        return KILN_OK;
    }

    struct Res {
        std::string guid, name;
        uint32_t part = 0;
    };
    struct ResType {
        std::string hash;          // 8 lower hex digits
        std::vector<Res> entries;  // sorted by (name, GUID, part)
    };

    static std::string hex8(uint32_t v) {
        char b[9];
        std::snprintf(b, sizeof b, "%08x", v);
        return b;
    }

    void drop_resource_list() {
        res_loaded_ = res_ok_ = false;
        res_why_.clear();
        res_types_.clear();
        res_by_hash_.clear();
        res_values_.clear();
    }

    // resources.index.json, loaded once at the first names:resources query; a broken file stays broken (and says why)
    bool load_resource_list(std::string* why) {
        if (!has_resource_list_) return *why = kNoResources, false;
        if (!res_loaded_) {
            res_loaded_ = true;
            res_ok_ = parse_resource_list();
            if (!res_ok_) res_types_.clear(), res_by_hash_.clear(), res_values_.clear();
        }
        if (!res_ok_) *why = res_why_;
        return res_ok_;
    }

    bool parse_resource_list() {
        const std::string name = kResources;
        const auto file = dir_ / kResources;
        std::error_code ec;
        const auto size = std::filesystem::file_size(file, ec);
        if (ec) return res_why_ = name + " could not be opened", false;
        if (size > kIndexMax) return res_why_ = name + " is larger than 32 MiB", false;
        std::string text;
        if (!read_at(file, 0, static_cast<size_t>(size), static_cast<size_t>(size), &text)) return res_why_ = name + " could not be read", false;
        const auto j = nlohmann::json::parse(text, nullptr, false);
        text = std::string();
        if (!j.is_object() || !j.contains("format") || !j["format"].is_number_integer() || j["format"] != 1 || !j.contains("kind") ||
            !j["kind"].is_string() || j["kind"].get_ref<const std::string&>() != "resources" || !j.contains("types") || !j["types"].is_object())
            return res_why_ = name + " is not a format 1 list of resources", false;
        for (const auto& [type, v] : j["types"].items()) {
            const auto bad = [&] {
                return res_why_ = name + ": the type " + type.substr(0, 64) + " is not {hash, entries [[guid, part, name, offset, length]...]}", false;
            };
            if (!v.is_object() || !v.contains("hash") || !v["hash"].is_string() || !lower_hex(v["hash"].get_ref<const std::string&>(), 8) ||
                !v.contains("entries") || !v["entries"].is_array())
                return bad();
            ResType t;
            t.hash = v["hash"].get<std::string>();
            t.entries.reserve(v["entries"].size());
            for (const auto& e : v["entries"]) {
                if (!e.is_array() || e.size() != 5 || !e[0].is_string() || !guid_ok(e[0].get_ref<const std::string&>()) || !e[1].is_number_unsigned() ||
                    e[1].get<uint64_t>() > 0x7fffffffu || !e[2].is_string() || !e[3].is_number_integer() || !e[4].is_number_unsigned())
                    return bad();
                // offset -1, length 0: no value in resources.data (an item or template read through its kind, or not stored)
                const bool none = e[3].is_number_integer() && !e[3].is_number_unsigned() && e[3].get<int64_t>() == -1;
                if (none ? e[4].get<uint64_t>() != 0
                         : (!e[3].is_number_unsigned() || e[3].get<uint64_t>() >= kOffsetMax || e[4].get<uint64_t>() == 0 || e[4].get<uint64_t>() >= kOffsetMax))
                    return bad();
                t.entries.push_back(Res{e[0].get<std::string>(), e[2].get<std::string>(), static_cast<uint32_t>(e[1].get<uint64_t>())});
                Entry v;
                v.offset = none ? 0 : e[3].get<uint64_t>();
                v.length = none ? 0 : e[4].get<uint64_t>();
                v.guid = t.entries.back().guid;
                v.type = t.hash;
                v.part = t.entries.back().part;
                res_values_[v.guid + "/" + v.type + "/" + std::to_string(v.part)] = std::move(v);
            }
            std::sort(t.entries.begin(), t.entries.end(), [](const Res& a, const Res& b) {
                return std::tie(a.name, a.guid, a.part) < std::tie(b.name, b.guid, b.part);
            });
            res_by_hash_.emplace(t.hash, type);
            res_types_.emplace(type, std::move(t));
        }
        return true;
    }

    static constexpr size_t kComponentQueriesKept = 64;              // names:templates/<component> answers kept at most
    std::map<std::string, std::vector<std::string>> by_component_;  // names:templates/<component> answers (mutex_)
    bool verify_locked(std::string* why) {
        if (!open_) return *why = damaged_.empty() ? "no snapshot" : damaged_, false;
        if (verified_) return true;
        for (const auto& [name, want] : checksums_)
            if (file_sha256(dir_ / name) != want) {
                damaged_ = "the snapshot " + key_ + " is damaged: " + name + " does not match its checksum in index.json";
                open_ = false;
                for (auto& k : kinds_) k = Kind{};
                resources_loaded_ = false;
                by_component_.clear();
                resources_.clear();
                drop_resource_list();
                return *why = damaged_, false;
            }
        verified_ = true;
        return true;
    }

    struct Entry {
        uint64_t offset = 0, length = 0;
        std::string guid, type;
        uint32_t part = 0;
    };
    struct Kind {
        bool loaded = false, ok = false;
        std::string why;
        std::unordered_map<std::string, Entry> entries;
    };

    // One kind's index, loaded once per process; a broken index stays broken (and says why each time).
    bool load(size_t kind, std::string* why) {
        Kind& k = kinds_[kind];
        if (!k.loaded) {
            k.loaded = true;
            k.ok = parse(kind, &k);
        }
        if (!k.ok) *why = k.why;
        return k.ok;
    }

    bool parse(size_t kind, Kind* k) {
        const std::string name = std::string(kKinds[kind]) + ".index.json";
        const auto file = dir_ / name;
        std::error_code ec;
        const auto size = std::filesystem::file_size(file, ec);
        if (ec) return k->why = name + " could not be opened", false;
        if (size > kIndexMax) return k->why = name + " is larger than 32 MiB", false;
        std::string text;
        if (!read_at(file, 0, static_cast<size_t>(size), static_cast<size_t>(size), &text)) return k->why = name + " could not be read", false;
        const auto j = nlohmann::json::parse(text, nullptr, false);
        if (!j.is_object() || !j.contains("format") || !j["format"].is_number_integer() || j["format"] != 1 || !j.contains("kind") ||
            !j["kind"].is_string() || j["kind"].get_ref<const std::string&>() != kKinds[kind] || !j.contains("entries") ||
            !j["entries"].is_object())
            return k->why = name + " is not a format 1 index of " + kKinds[kind], false;
        for (const auto& [key, v] : j["entries"].items()) {
            // [offset, length, "<guid>", "<8 hex>", part]; an entry of another shape breaks the index: a producer's defect
            if (!v.is_array() || v.size() != 5 || !v[0].is_number_unsigned() || !v[1].is_number_unsigned() || !v[2].is_string() ||
                !v[3].is_string() || !v[4].is_number_unsigned())
                return k->why = name + ": the entry " + key.substr(0, 64) + " is not [offset, length, guid, type hash, part]", false;
            Entry e;
            e.offset = v[0].get<uint64_t>();
            e.length = v[1].get<uint64_t>();
            e.guid = v[2].get<std::string>();
            e.type = v[3].get<std::string>();
            const uint64_t part = v[4].get<uint64_t>();
            if (e.offset >= kOffsetMax || e.length >= kOffsetMax || e.length == 0 || !guid_ok(e.guid) || !lower_hex(e.type, 8) || part > 0x7fffffffu)
                return k->why = name + ": the entry " + key.substr(0, 64) + " has an offset, length, GUID, type hash or part out of range", false;
            e.part = static_cast<uint32_t>(part);
            k->entries.emplace(key, std::move(e));
        }
        return true;
    }

    static bool guid_ok(std::string_view g) {
        if (g.size() != 36) return false;
        for (size_t i = 0; i < g.size(); ++i) {
            const bool dash = i == 8 || i == 13 || i == 18 || i == 23;
            if (dash ? g[i] != '-' : !lower_hex(g.substr(i, 1), 1)) return false;
        }
        return true;
    }

    // "<guid>/<type>/<part>" -> the item or template entry it backs, built at the first resource: query. Items first:
    // a resource is one or the other.
    bool load_resources(std::string* why) {
        if (!load(0, why) || !load(1, why)) return false;
        if (resources_loaded_) return true;
        for (size_t kind = 0; kind < 2; ++kind)
            for (const auto& [name, e] : kinds_[kind].entries)
                resources_.emplace(e.guid + "/" + e.type + "/" + std::to_string(e.part), std::make_pair(kind, &e));
        resources_loaded_ = true;
        return true;
    }

    mutable std::mutex mutex_;
    bool open_ = false;
    uint64_t opens_ = 0;
    bool verified_ = false;
    std::string damaged_;                                      // why verify() closed the reader
    std::vector<std::pair<std::string, std::string>> checksums_;  // file name -> SHA-256 hex (empty: an older snapshot)
    std::string key_;
    std::filesystem::path dir_;
    Kind kinds_[4];
    bool resources_loaded_ = false;
    std::unordered_map<std::string, std::pair<size_t, const Entry*>> resources_;
    bool has_resource_list_ = false;  // resources.index.json is there (and checked, when index.json has checksums)
    bool res_loaded_ = false, res_ok_ = false;
    std::string res_why_;
    std::unordered_map<std::string, ResType> res_types_;     // qualified type name (or "0x<hash>") -> its resources
    std::unordered_map<std::string, std::string> res_by_hash_;  // 8 hex type hash -> its key in res_types_
    std::unordered_map<std::string, Entry> res_values_;         // "<guid>/<8 hex>/<part>" -> its value in resources.data (length 0: none)
};

}  // namespace kiln::boot_gd
