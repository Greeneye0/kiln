// SPDX-License-Identifier: MIT
// kiln.content registry stage: per-resource base cache, build-time decoder fingerprint, compact binary
// serialization (KBC1 with full payload SHA-256 integrity), and atomic multi-process file I/O (B2/B3).
//
// Plain data in and out (plus optional disk helpers): no game memory, no service table, no UI.
#pragma once
#include <array>
#include <cstdint>
#include <filesystem>
#include <functional>
#include <map>
#include <optional>
#include <set>
#include <string>
#include <utility>
#include <vector>

#include "compose.h"
#include "model.h"
#include "regmap.h"

namespace kc::registry::base_parts {

// Format tag mixed into cache_family() so KBC1 caches never collide with older JSON caches.
inline constexpr const char* kFormatTag = "kbc-parts-1";
inline constexpr uint32_t kBinaryVersion = 1;

// Build-time SHA-256 fingerprint of the decoder sources, schema.g.h, schema_ir.h, ids.lock.json, and regmap/common/*.json.
// Automatically generated at build time by native/cmake/base_fingerprint.py.
const char* build_fingerprint() noexcept;

// Active fingerprint used by cache_family() and cache verification (defaults to build_fingerprint(); tests may override
// via ScopedFingerprint to exercise two fingerprints against the same game resources, e.g. 33.x <-> 1.0 switching).
std::string active_fingerprint();

class ScopedFingerprint {
   public:
    explicit ScopedFingerprint(std::string override_fp);
    ~ScopedFingerprint();
    ScopedFingerprint(const ScopedFingerprint&) = delete;
    ScopedFingerprint& operator=(const ScopedFingerprint&) = delete;

   private:
    std::string prev_;
};

// Ordered key wrapper for maps/sets.
struct AssetKeyBin {
    KilnAssetKey key{};
    bool operator==(const AssetKeyBin& o) const noexcept;
    bool operator<(const AssetKeyBin& o) const noexcept;
};

struct ReadResource {
    KilnAssetKey key{};
    std::string type;
    std::array<uint8_t, 32> sha{};
};

struct CachedResEntry {
    KilnAssetKey key{};
    std::string guid;
    std::string name;
    uint32_t num = 0;
    uint32_t key_member = 0;
    bool has_base_entry = false;
    bool was_whole = false;
    BaseModel::Entry base_entry;
};

struct CachedRegistry {
    std::string name;
    bool unavailable = false;
    bool is_resource_kind = false;
    bool in_base = false;
    std::vector<CachedResEntry> res_entries;      // populated when is_resource_kind == true
    std::vector<model::Entry> plain_entries;      // populated when is_resource_kind == false
    std::vector<BaseModel::Entry> base_entries;   // non-ledger-removed BaseModel entries when is_resource_kind == false
};

struct CacheData {
    std::string family;
    std::string fingerprint;
    std::string digest;
    std::map<std::string, std::vector<KilnAssetKey>> lists;
    std::vector<ReadResource> read_resources;
    std::map<std::string, CachedRegistry> registries;
    // name_from path -> list of (template resource key, lower-case target GUID) for templates carrying a non-empty ref
    std::map<std::string, std::vector<std::pair<KilnAssetKey, std::string>>> template_name_from;
    bool has_balance_constants = false;
    std::map<std::string, double> balance_constants;
    std::map<std::string, std::map<std::string, BaseModel::Cover>> raw_cover;
    std::map<std::string, std::map<std::string, std::string>> same_as;
    std::set<std::string> retired;
    std::map<std::string, std::string> ids;
    std::map<std::string, uint32_t> nums;
    std::set<std::string> decoded;
};

// Compact binary KBC1 serialization with full payload SHA-256 verification.
bool serialize(const CacheData& data, std::string* out);
bool deserialize(std::string_view bytes, CacheData* out, std::string* why = nullptr);

// Capture a CacheData snapshot right after a full Model::fill() (and optional list_all()).
bool capture_from_model(const std::string& family, const std::string& fingerprint, model::Source& source,
                        const std::map<std::string, std::vector<KilnAssetKey>>& lists, const model::Model& model,
                        const map::RegMap& rm, const model::Need& need, const BaseModel& base,
                        const std::map<std::string, std::string>& ids, const std::map<std::string, uint32_t>& nums,
                        const std::set<std::string>& decoded, CacheData* out);

enum class LoadStatus : uint8_t {
    Miss,         // unusable/incompatible/error -> caller must run full Model::fill()
    Hit,          // 100% cache hit (0 resources decoded)
    Incremental,  // B2 per-resource update (only changed/added/dependent resources decoded; updated_cache populated)
};

struct LoadOutput {
    LoadStatus status = LoadStatus::Miss;
    BaseModel base;
    std::map<std::string, std::string> ids;
    std::map<std::string, uint32_t> nums;
    std::set<std::string> decoded;
    std::string digest;
    std::map<std::string, std::vector<KilnAssetKey>> lists;
    size_t resources_kept = 0;
    size_t resources_decoded = 0;
    size_t resources_total = 0;
    std::optional<CacheData> updated_cache;
};

// Record-list callback: calls Inventory::list(type, out, why) so the caller's Inventory sees the exact same listings.
using ListFn = std::function<bool(const std::string& type, std::vector<KilnAssetKey>* out, std::string* why)>;

// Verify `prev` against live `source`; either reuse 100% (Hit), decode only what changed (Incremental), or fall back (Miss).
LoadOutput try_load_or_update(const CacheData& prev, const std::string& expected_family,
                              const std::string& expected_fingerprint, const map::RegMap& rm, const Schema& schema,
                              const model::Need& need, model::Source& source, const ListFn& list_fn,
                              model::Model& model);

// ---- atomic multi-process file I/O (safe against crashes, kills, read-only dirs, full disk, concurrent readers) ----
struct FileStamp {
    bool exists = false;
    uint64_t size = 0;
    int64_t mtime_ticks = 0;
    uint64_t file_id = 0;  // inode (POSIX) or NTFS file index (Windows) to catch same-size/same-tick atomic renames
    bool operator==(const FileStamp& o) const noexcept {
        return exists == o.exists && size == o.size && mtime_ticks == o.mtime_ticks && file_id == o.file_id;
    }
    bool operator!=(const FileStamp& o) const noexcept { return !(*this == o); }
};

FileStamp file_stamp(const std::filesystem::path& path);
// Write to unique sibling temp file (<path>.tmp.<pid>.<seq>), flush, verify, and atomically rename into place.
// On any error (read-only dir, full disk, sharing violation), deletes the temp file and leaves any existing target intact.
bool write_file_atomic(const std::filesystem::path& path, std::string_view bytes, std::string* why = nullptr);
// Read whole file with sharing enabled (FILE_SHARE_READ|WRITE|DELETE on Windows) and size cap.
bool read_file_shared(const std::filesystem::path& path, std::string* out, size_t max_bytes = size_t{256} << 20,
                      std::string* why = nullptr);

}  // namespace kc::registry::base_parts
