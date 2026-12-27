// SPDX-License-Identifier: MIT
// kiln-shroudforge: coordination and crash-recovery guard between background pre-start passes (kiln-prepass.exe) and
// a game start (including a start through Steam without the Kiln launcher).
//
// Invariants:
//  1. A running pre-start pass holds kiln/state/prepass.lock (OS exclusive lock; released immediately by the kernel if
//     the process crashes or is killed) and writes kiln/state/prepass.json atomically ("status": "running", pid,
//     createTime, startedAt, target, side, host, kilnVersion).
//  2. A dead process NEVER holds anything: if prepass.lock is free while prepass.json still says "running" (or a
//     .<stem>.shroudforge-stage/pending.json or *.bak.partial remains), settle() repairs immediately with zero wait.
//  3. If prepass.lock is held when the game starts, settle() asks the pass to stop (kiln/state/prepass.stop + optional
//     event), waits up to cooperative_wait_ms, then terminates only after verifying (pid, createTime, image name) and
//     waits up to terminate_wait_ms (bounded: a start NEVER waits without an end). Then it repairs any interrupted
//     transaction stage so the game never opens half-written .kfc / .kfc_resources files.
//  4. came_from_prepass() compares a reused startup_pass against prepass.json so kiln.log can say
//     "the pass was done before this start, N s".
//
// Pure C++20 without Windows headers so tests/test-prepass-guard.sh builds and tests every branch on Linux with
// ASan/UBSan.
#pragma once
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <functional>
#include <optional>
#include <set>
#include <string>
#include <string_view>
#include <vector>

#ifdef _WIN32
#include <io.h>
#else
#include <unistd.h>
#endif

#include "nlohmann/json.hpp"
#include "startup_pass.h"

namespace ksf::prepass_guard {

inline constexpr const char* kLockRel = "kiln/state/prepass.lock";
inline constexpr const char* kStateRel = "kiln/state/prepass.json";
inline constexpr const char* kStopRel = "kiln/state/prepass.stop";

// Shared Win32 named-event name for a canonical game folder path so kiln-prepass.exe and kiln-shroudforge.dll
// agree on the exact same event without pulling SHA-256 into plugin.cpp.
inline std::string stop_event_name_utf8(std::string_view canonical_game_utf8) {
    if (canonical_game_utf8.size() >= 4 && canonical_game_utf8.substr(0, 4) == "\\\\?\\") {
        canonical_game_utf8.remove_prefix(4);
    }
    while (canonical_game_utf8.size() > 3 &&
           (canonical_game_utf8.back() == '\\' || canonical_game_utf8.back() == '/')) {
        canonical_game_utf8.remove_suffix(1);
    }
    uint64_t hash = 14695981039346656037ULL;
    for (unsigned char c : canonical_game_utf8) {
        if (c == '/') c = '\\';
        if (c >= 'A' && c <= 'Z') c = static_cast<unsigned char>(c + ('a' - 'A'));
        hash ^= c;
        hash *= 1099511628211ULL;
    }
    char hex[17];
    std::snprintf(hex, sizeof hex, "%016llx", static_cast<unsigned long long>(hash));
    return std::string("Local\\KilnPrepassStop-") + hex;
}

inline constexpr uint32_t kCooperativeWaitMs = 3000;
inline constexpr uint32_t kTerminateWaitMs = 5000;
inline constexpr uint32_t kPollStepMs = 50;
inline constexpr size_t kMaxPendingBytes = 8u << 20;
inline constexpr size_t kMaxPendingEntries = 16384;
inline constexpr uint32_t kMaxSetAside = 64;

struct Record {
    int format = 1;
    std::string status;  // running | done | already-applied | stopped | interrupted | busy | failed | skipped
    uint32_t pid = 0;
    uint64_t create_time = 0;  // Windows FILETIME 100-ns ticks (guards against PID reuse)
    int64_t started_at = 0;
    int64_t completed_at = 0;
    double took_ms = 0;
    std::string target;  // "enshrouded" or "enshrouded_server"
    std::string side;    // "client" or "server"
    std::string host;    // "kiln-prepass"
    std::string kiln_version;
    bool applied = false;
    int64_t assets_completed_at = 0;
    int mods = -1;
    std::string reason;
    bool repaired = false;
};

inline std::optional<Record> parse_record(std::optional<std::string_view> text) {
    if (!text || text->empty()) return std::nullopt;
    const auto doc = nlohmann::json::parse(text->begin(), text->end(), nullptr, false);
    if (doc.is_discarded() || !doc.is_object()) return std::nullopt;
    // checked like every field below: value("format", 0) throws on a string, null, array or object, out of the boot
    if (const auto it = doc.find("format"); it == doc.end() || !it->is_number_integer() || it->get<int64_t>() != 1)
        return std::nullopt;
    Record r;
    r.format = 1;
    if (const auto it = doc.find("status"); it != doc.end() && it->is_string()) r.status = it->get<std::string>();
    if (r.status.empty()) return std::nullopt;
    if (const auto it = doc.find("pid"); it != doc.end() && it->is_number_unsigned())
        r.pid = static_cast<uint32_t>(it->get<uint64_t>());
    if (const auto it = doc.find("createTime"); it != doc.end() && it->is_number_unsigned())
        r.create_time = it->get<uint64_t>();
    if (const auto it = doc.find("startedAt"); it != doc.end() && it->is_number_integer())
        r.started_at = it->get<int64_t>();
    if (const auto it = doc.find("completedAt"); it != doc.end() && it->is_number_integer())
        r.completed_at = it->get<int64_t>();
    if (const auto it = doc.find("tookMs"); it != doc.end() && it->is_number())
        r.took_ms = it->get<double>();
    if (const auto it = doc.find("target"); it != doc.end() && it->is_string()) r.target = it->get<std::string>();
    if (const auto it = doc.find("side"); it != doc.end() && it->is_string()) r.side = it->get<std::string>();
    if (const auto it = doc.find("host"); it != doc.end() && it->is_string()) r.host = it->get<std::string>();
    if (const auto it = doc.find("kilnVersion"); it != doc.end() && it->is_string())
        r.kiln_version = it->get<std::string>();
    if (const auto it = doc.find("applied"); it != doc.end() && it->is_boolean()) r.applied = it->get<bool>();
    if (const auto it = doc.find("assetsCompletedAt"); it != doc.end() && it->is_number_integer())
        r.assets_completed_at = it->get<int64_t>();
    if (const auto it = doc.find("mods"); it != doc.end() && it->is_number_integer()) r.mods = it->get<int>();
    if (const auto it = doc.find("reason"); it != doc.end() && it->is_string()) r.reason = it->get<std::string>();
    if (const auto it = doc.find("repaired"); it != doc.end() && it->is_boolean()) r.repaired = it->get<bool>();
    return r;
}

inline std::string serialize_record(const Record& r) {
    nlohmann::json j = {
        {"format", 1},
        {"status", r.status},
        {"pid", r.pid},
        {"createTime", r.create_time},
        {"startedAt", r.started_at},
        {"target", r.target},
        {"side", r.side},
        {"host", r.host.empty() ? std::string("kiln-prepass") : r.host},
    };
    if (!r.kiln_version.empty()) j["kilnVersion"] = r.kiln_version;
    if (r.completed_at > 0) j["completedAt"] = r.completed_at;
    if (r.took_ms > 0) j["tookMs"] = std::round(r.took_ms);
    if (r.applied) j["applied"] = true;
    if (r.assets_completed_at > 0) j["assetsCompletedAt"] = r.assets_completed_at;
    if (r.mods >= 0) j["mods"] = r.mods;
    if (!r.reason.empty()) j["reason"] = r.reason;
    if (r.repaired) j["repaired"] = true;
    return j.dump(2, ' ', false, nlohmann::json::error_handler_t::replace) + "\n";
}

namespace detail {

inline bool is_symlink_or_missing_regular(const std::filesystem::path& p, bool required, std::error_code& ec) {
    ec.clear();
    const auto st = std::filesystem::symlink_status(p, ec);
    if (st.type() == std::filesystem::file_type::not_found) {
        ec.clear();
        return !required;
    }
    if (ec) return false;
    return st.type() == std::filesystem::file_type::regular;
}

inline bool write_file_atomic(const std::filesystem::path& path, std::string_view content) {
    std::error_code ec;
    if (path.has_parent_path()) std::filesystem::create_directories(path.parent_path(), ec);
    auto tmp = path;
    tmp += ".tmp";
    {
        std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
        if (!out) return false;
        out.write(content.data(), static_cast<std::streamsize>(content.size()));
        out.flush();
        if (!out) return false;
    }
    std::filesystem::rename(tmp, path, ec);
    if (ec) {
        // On Windows, std::filesystem::rename fails if target exists on older CRT implementations; remove+rename fallback
        // is avoided when possible, but atomic replace on Windows uses MoveFileExW in WinOps.
        std::filesystem::remove(path, ec);
        ec.clear();
        std::filesystem::rename(tmp, path, ec);
        if (ec) {
            std::filesystem::remove(tmp, ec);
            return false;
        }
    }
    return true;
}

inline std::optional<std::string> read_small_file(const std::filesystem::path& path, size_t max_bytes = 1u << 20) {
    std::error_code ec;
    const auto st = std::filesystem::symlink_status(path, ec);
    if (ec || st.type() != std::filesystem::file_type::regular) return std::nullopt;
    const auto sz = std::filesystem::file_size(path, ec);
    if (ec || sz > max_bytes) return std::nullopt;
    std::ifstream in(path, std::ios::binary);
    if (!in) return std::nullopt;
    std::string out(static_cast<size_t>(sz), '\0');
    if (sz > 0) in.read(out.data(), static_cast<std::streamsize>(sz));
    if (!in && !in.eof()) return std::nullopt;
    out.resize(static_cast<size_t>(in.gcount()));
    return out;
}

inline bool copy_regular_file(const std::filesystem::path& src, const std::filesystem::path& dst) {
    std::ifstream in(src, std::ios::binary);
    if (!in) return false;
    std::FILE* out = nullptr;
#ifdef _WIN32
    out = _wfopen(dst.c_str(), L"wb");
#else
    out = std::fopen(dst.c_str(), "wb");
#endif
    if (!out) return false;
    char buf[65536];
    bool ok = true;
    while (in) {
        in.read(buf, sizeof buf);
        const auto got = static_cast<size_t>(in.gcount());
        if (got > 0 && std::fwrite(buf, 1, got, out) != got) {
            ok = false;
            break;
        }
    }
    if (ok && std::fflush(out) != 0) ok = false;
    if (ok) {
#ifdef _WIN32
        if (_commit(_fileno(out)) != 0) ok = false;
#else
        if (fsync(fileno(out)) != 0) ok = false;
#endif
    }
    if (std::fclose(out) != 0) ok = false;
    return ok;
}

inline bool valid_stem(std::string_view stem) {
    if (stem.empty() || stem.size() > 128) return false;
    return std::all_of(stem.begin(), stem.end(), [](unsigned char c) {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_' || c == '-';
    });
}

inline bool valid_asset_name(std::string_view stem, std::string_view name) {
    if (name == std::string(stem) + ".kfc" || name == std::string(stem) + ".kfc_resources") return true;
    const std::string prefix = std::string(stem) + "_";
    if (name.size() <= prefix.size() + 4) return false;
    if (name.substr(0, prefix.size()) != prefix) return false;
    if (name.substr(name.size() - 4) != ".dat") return false;
    const auto digits = name.substr(prefix.size(), name.size() - prefix.size() - 4);
    return !digits.empty() && std::all_of(digits.begin(), digits.end(), [](unsigned char c) { return c >= '0' && c <= '9'; });
}

inline std::filesystem::path stage_dir(const std::filesystem::path& game_dir, std::string_view stem) {
    return game_dir / ("." + std::string(stem) + ".shroudforge-stage");
}

}  // namespace detail

struct RepairResult {
    bool ok = true;
    bool repaired = false;
    bool had_pending = false;
    bool cleaned_stage = false;
    bool cleaned_partial = false;
    std::string error;
};

// Mirrors shroudforge_game_assets::transaction::recover + cleans partial backup copies left by a killed pre-start pass.
// Never follows symlinks. Validates every entry in pending.json and every rollback file before mutating any live file.
inline RepairResult recover_stage(const std::filesystem::path& game_dir, std::string_view stem,
                                  const std::function<bool(const std::filesystem::path&, const std::filesystem::path&)>&
                                      atomic_replace = nullptr) {
    RepairResult res;
    if (!detail::valid_stem(stem)) {
        res.ok = false;
        res.error = "invalid game target stem";
        return res;
    }
    const auto replace_file = [&](const std::filesystem::path& src, const std::filesystem::path& dst) -> bool {
        if (atomic_replace) return atomic_replace(src, dst);
        std::error_code ec;
        std::filesystem::rename(src, dst, ec);
        if (!ec) return true;
        std::filesystem::remove(dst, ec);
        ec.clear();
        std::filesystem::rename(src, dst, ec);
        return !ec;
    };

    const auto stage = detail::stage_dir(game_dir, stem);
    std::error_code ec;
    const auto stage_st = std::filesystem::symlink_status(stage, ec);
    if (stage_st.type() == std::filesystem::file_type::not_found) ec.clear();
    if (!ec && stage_st.type() != std::filesystem::file_type::not_found) {
        if (stage_st.type() != std::filesystem::file_type::directory) {
            res.ok = false;
            res.error = "ShroudForge asset stage path is not a plain directory";
            return res;
        }
        const auto pending = stage / "pending.json";
        ec.clear();
        const auto pending_st = std::filesystem::symlink_status(pending, ec);
        if (pending_st.type() == std::filesystem::file_type::not_found) ec.clear();
        if (!ec && pending_st.type() != std::filesystem::file_type::not_found) {
            if (pending_st.type() != std::filesystem::file_type::regular) {
                res.ok = false;
                res.error = "ShroudForge asset transaction journal is not a regular file";
                return res;
            }
            const auto raw = detail::read_small_file(pending, kMaxPendingBytes);
            if (!raw) {
                res.ok = false;
                res.error = "could not read ShroudForge asset transaction journal";
                return res;
            }
            const auto doc = nlohmann::json::parse(raw->begin(), raw->end(), nullptr, false);
            if (doc.is_discarded() || !doc.is_array() || doc.size() > kMaxPendingEntries) {
                res.ok = false;
                res.error = "invalid ShroudForge asset transaction journal";
                return res;
            }
            std::vector<std::pair<std::string, bool>> entries;
            entries.reserve(doc.size());
            std::set<std::string> seen;
            for (const auto& row : doc) {
                if (!row.is_array() || row.size() != 2 || !row[0].is_string() || !row[1].is_boolean()) {
                    res.ok = false;
                    res.error = "malformed entry in ShroudForge asset transaction journal";
                    return res;
                }
                const std::string name = row[0].get<std::string>();
                const bool existed = row[1].get<bool>();
                if (!detail::valid_asset_name(stem, name) || !seen.insert(name).second) {
                    res.ok = false;
                    res.error = "unsafe asset name in ShroudForge transaction journal";
                    return res;
                }
                entries.emplace_back(name, existed);
            }
            // Validate all targets and rollback files before touching any live file.
            if (!detail::is_symlink_or_missing_regular(stage / "completed.json", false, ec)) {
                res.ok = false;
                res.error = "unsafe completed.json in ShroudForge stage";
                return res;
            }
            for (const auto& [name, existed] : entries) {
                if (!detail::is_symlink_or_missing_regular(game_dir / name, false, ec)) {
                    res.ok = false;
                    res.error = "live asset target is not a plain file: " + name;
                    return res;
                }
                if (existed) {
                    if (!detail::is_symlink_or_missing_regular(stage / (name + ".rollback"), true, ec) ||
                        !detail::is_symlink_or_missing_regular(stage / (name + ".restore"), false, ec)) {
                        res.ok = false;
                        res.error = "missing or unsafe rollback copy for " + name;
                        return res;
                    }
                }
            }
            for (const auto& [name, existed] : entries) {
                const auto target = game_dir / name;
                if (existed) {
                    const auto restore = stage / (name + ".restore");
                    if (!detail::copy_regular_file(stage / (name + ".rollback"), restore) ||
                        !replace_file(restore, target)) {
                        res.ok = false;
                        res.error = "could not restore " + name + " from rollback copy";
                        return res;
                    }
                } else {
                    ec.clear();
                    const auto tst = std::filesystem::symlink_status(target, ec);
                    if (tst.type() == std::filesystem::file_type::not_found) ec.clear();
                    if (!ec && tst.type() == std::filesystem::file_type::regular) {
                        std::filesystem::remove(target, ec);
                        if (ec) {
                            res.ok = false;
                            res.error = "could not remove uncommitted asset " + name;
                            return res;
                        }
                    }
                }
            }
            if (!replace_file(pending, stage / "completed.json")) {
                res.ok = false;
                res.error = "could not mark ShroudForge transaction recovery completed";
                return res;
            }
            res.had_pending = true;
            res.repaired = true;
        }
        // Clean regular files inside stage and remove stage dir (or move aside if locked).
        bool all_regular = true;
        std::vector<std::filesystem::path> files;
        ec.clear();
        for (auto it = std::filesystem::directory_iterator(stage, ec);
             !ec && it != std::filesystem::directory_iterator(); it.increment(ec)) {
            const auto est = std::filesystem::symlink_status(it->path(), ec);
            if (ec || est.type() != std::filesystem::file_type::regular) {
                all_regular = false;
                break;
            }
            files.push_back(it->path());
        }
        bool removed = false;
        if (all_regular && !ec) {
            for (const auto& f : files) std::filesystem::remove(f, ec);
            ec.clear();
            std::filesystem::remove(stage, ec);
            removed = !ec;
        }
        if (!removed) {
            // Move aside just like game_file_transaction.rs set_aside().
            const std::string prefix = "." + std::string(stem) + ".shroudforge-stage.stale-";
            for (uint32_t n = 1; n <= kMaxSetAside; ++n) {
                const auto aside = game_dir / (prefix + std::to_string(n));
                ec.clear();
                const auto ast = std::filesystem::symlink_status(aside, ec);
                if (ast.type() == std::filesystem::file_type::not_found) ec.clear();
                if (!ec && ast.type() != std::filesystem::file_type::not_found) continue;
                ec.clear();
                std::filesystem::rename(stage, aside, ec);
                if (!ec) {
                    removed = true;
                    break;
                }
            }
        }
        if (removed) {
            res.cleaned_stage = true;
            res.repaired = true;
        }
    }

    // Clean any partial working baseline copies left behind if killed during capture_working_baseline.
    for (const char* ext : {".kfc.bak.partial", ".kfc_resources.bak.partial"}) {
        const auto partial = game_dir / (std::string(stem) + ext);
        ec.clear();
        const auto pst = std::filesystem::symlink_status(partial, ec);
        if (pst.type() == std::filesystem::file_type::not_found) ec.clear();
        if (!ec && pst.type() == std::filesystem::file_type::regular) {
            std::filesystem::remove(partial, ec);
            if (!ec) {
                res.cleaned_partial = true;
                res.repaired = true;
            }
        }
    }
    return res;
}

inline bool has_unclean_artifacts(const std::filesystem::path& game_dir, std::string_view stem) {
    if (!detail::valid_stem(stem)) return false;
    std::error_code ec;
    const auto stage = detail::stage_dir(game_dir, stem);
    const auto st = std::filesystem::symlink_status(stage, ec);
    if (st.type() == std::filesystem::file_type::not_found) ec.clear();
    if (!ec && st.type() != std::filesystem::file_type::not_found) return true;
    for (const char* ext : {".kfc.bak.partial", ".kfc_resources.bak.partial"}) {
        ec.clear();
        const auto pst = std::filesystem::symlink_status(game_dir / (std::string(stem) + ext), ec);
        if (pst.type() == std::filesystem::file_type::not_found) ec.clear();
        if (!ec && pst.type() != std::filesystem::file_type::not_found) return true;
    }
    return false;
}

enum class LockState {
    Acquired,     // exclusive lock acquired by caller
    Held,         // lock actively held by another process (sharing/lock violation)
    Unavailable,  // lock file/dir cannot be opened (e.g. read-only folder, access denied, reparse point)
};

struct Ops {
    std::function<bool()> try_acquire_lock;
    std::function<LockState()> try_acquire_lock_state;
    std::function<void()> release_lock;
    std::function<void()> signal_stop;
    std::function<bool(uint32_t pid, uint64_t create_time)> terminate_verified;
    std::function<void(uint32_t ms)> sleep_ms;
    std::function<int64_t()> now_unix;
    std::function<bool(const std::filesystem::path&, const std::filesystem::path&)> atomic_replace;
    uint32_t cooperative_wait_ms = kCooperativeWaitMs;
    uint32_t terminate_wait_ms = kTerminateWaitMs;
    uint32_t poll_step_ms = kPollStepMs;
    bool keep_lock = false;  // retain prepass.lock on success so a late prepass cannot race in
};

enum class SettleKind {
    Idle,                 // no prepass running, no dead-running record, no pending stage
    FinishedBeforeStart,  // prepass was running when game started and finished cleanly within grace wait
    StoppedRunning,       // prepass was running, stopped/terminated, and any leftovers repaired
    RepairedDead,         // prepass.lock was free (dead process), stale running record / stage repaired immediately
    TimedOut,             // prepass.lock remained held past bounded deadline (start never hangs forever)
    Error,                // repair failed on an interrupted transaction
};

struct SettleResult {
    SettleKind kind = SettleKind::Idle;
    RepairResult repair;
    uint32_t waited_ms = 0;
    uint32_t holder_pid = 0;
    int64_t holder_started_at = 0;
    bool terminated = false;
    std::string detail;
};

// Called early on every Kiln game start (before kiln-eml runs and before the game opens .kfc files).
inline SettleResult settle(const std::filesystem::path& game_dir, std::string_view stem, const Ops& ops) {
    SettleResult out;
    const auto state_path = game_dir / kStateRel;
    const auto stop_path = game_dir / kStopRel;
    const auto now = [&]() -> int64_t { return ops.now_unix ? ops.now_unix() : 0; };
    const auto try_lock = [&]() -> LockState {
        if (ops.try_acquire_lock_state) return ops.try_acquire_lock_state();
        if (ops.try_acquire_lock) return ops.try_acquire_lock() ? LockState::Acquired : LockState::Held;
        return LockState::Unavailable;
    };
    const auto remove_stop = [&]() {
        std::error_code ec;
        std::filesystem::remove(stop_path, ec);
    };
    const auto repair_stems = [&](const std::optional<Record>& rec) -> RepairResult {
        auto r = recover_stage(game_dir, stem, ops.atomic_replace);
        if (!r.ok) return r;
        if (rec && !rec->target.empty() && rec->target != stem && detail::valid_stem(rec->target) &&
            has_unclean_artifacts(game_dir, rec->target)) {
            const auto other = recover_stage(game_dir, rec->target, ops.atomic_replace);
            if (!other.ok) return other;
            r.repaired = r.repaired || other.repaired;
            r.had_pending = r.had_pending || other.had_pending;
            r.cleaned_stage = r.cleaned_stage || other.cleaned_stage;
            r.cleaned_partial = r.cleaned_partial || other.cleaned_partial;
        }
        return r;
    };
    const auto dirty_for = [&](const std::optional<Record>& rec) -> bool {
        if (has_unclean_artifacts(game_dir, stem)) return true;
        return rec && !rec->target.empty() && rec->target != stem && detail::valid_stem(rec->target) &&
               has_unclean_artifacts(game_dir, rec->target);
    };
    const auto mark_interrupted = [&](const std::optional<Record>& prev, const std::string& why, bool repaired) {
        Record rec = prev.value_or(Record{});
        rec.format = 1;
        rec.status = "interrupted";
        if (rec.target.empty()) rec.target = std::string(stem);
        if (rec.side.empty()) rec.side = stem == "enshrouded_server" ? "server" : "client";
        if (rec.host.empty()) rec.host = "kiln-prepass";
        rec.completed_at = now();
        rec.applied = false;
        rec.repaired = repaired;
        rec.reason = why;
        detail::write_file_atomic(state_path, serialize_record(rec));
    };

    struct Unlock {
        const std::function<void()>& fn;
        bool held = false;
        ~Unlock() {
            if (held && fn) fn();
        }
    } unlock{ops.release_lock, false};

    // Fast path: try to acquire prepass.lock immediately.
    const LockState initial = try_lock();
    if (initial == LockState::Unavailable) {
        const auto rec = parse_record(detail::read_small_file(state_path));
        const bool stale_running = rec && rec->status == "running";
        if (!stale_running && !dirty_for(rec)) {
            out.kind = SettleKind::Idle;
            return out;
        }
        out.kind = SettleKind::Error;
        out.detail = "prepass.lock could not be opened while an interrupted pre-start pass needs repair";
        return out;
    }
    if (initial == LockState::Acquired) {
        unlock.held = true;
        remove_stop();
        const auto rec = parse_record(detail::read_small_file(state_path));
        const bool stale_running = rec && rec->status == "running";
        const bool dirty = dirty_for(rec);
        if (!stale_running && !dirty) {
            out.kind = SettleKind::Idle;
            if (ops.keep_lock) unlock.held = false;
            return out;
        }
        if (rec) {
            out.holder_pid = rec->pid;
            out.holder_started_at = rec->started_at;
        }
        out.repair = repair_stems(rec);
        if (!out.repair.ok) {
            out.kind = SettleKind::Error;
            out.detail = out.repair.error;
            return out;
        }
        if (stale_running) {
            mark_interrupted(rec, "previous pre-start pass ended before finishing; repaired before game start",
                             out.repair.repaired);
        }
        out.kind = SettleKind::RepairedDead;
        out.detail = stale_running
                         ? "a previous pre-start pass (pid " + std::to_string(out.holder_pid) +
                               ") ended unexpectedly; repaired before game start"
                         : "repaired interrupted ShroudForge asset stage before game start";
        if (ops.keep_lock) unlock.held = false;
        return out;
    }

    // prepass.lock is actively held by a live process: ask it to stop cooperatively first.
    if (const auto rec = parse_record(detail::read_small_file(state_path))) {
        out.holder_pid = rec->pid;
        out.holder_started_at = rec->started_at;
    }
    detail::write_file_atomic(stop_path, "stop\n");
    if (ops.signal_stop) ops.signal_stop();

    const uint32_t step = ops.poll_step_ms ? ops.poll_step_ms : kPollStepMs;
    auto wait_for_lock = [&](uint32_t budget_ms) -> LockState {
        uint32_t elapsed = 0;
        while (elapsed < budget_ms) {
            const uint32_t nap = (std::min)(step, budget_ms - elapsed);
            if (ops.sleep_ms) ops.sleep_ms(nap);
            elapsed += nap;
            out.waited_ms += nap;
            const LockState st = try_lock();
            if (st == LockState::Acquired) {
                unlock.held = true;
                return LockState::Acquired;
            }
            if (st == LockState::Unavailable) return LockState::Unavailable;
        }
        return LockState::Held;
    };

    LockState st = wait_for_lock(ops.cooperative_wait_ms);
    if (st == LockState::Held) {
        // Still running after cooperative grace window: terminate only when record says "running" with a verified
        // (pid, createTime != 0) identity.
        const auto rec = parse_record(detail::read_small_file(state_path));
        if (rec && rec->status == "running" && rec->pid != 0 && rec->create_time != 0) {
            out.holder_pid = rec->pid;
            out.holder_started_at = rec->started_at;
            if (ops.terminate_verified && ops.terminate_verified(rec->pid, rec->create_time)) {
                out.terminated = true;
            }
        }
        st = wait_for_lock(ops.terminate_wait_ms);
    }

    if (st == LockState::Unavailable) {
        out.kind = SettleKind::Error;
        out.detail = "prepass.lock became unavailable while waiting for background pre-start pass";
        return out;
    }
    if (st != LockState::Acquired) {
        out.kind = SettleKind::TimedOut;
        out.detail = "background ShroudForge pre-start pass (pid " + std::to_string(out.holder_pid) +
                     ") did not release its lock within " + std::to_string(out.waited_ms) + " ms";
        return out;
    }

    remove_stop();
    const auto rec_after = parse_record(detail::read_small_file(state_path));
    const bool finished_cleanly = !out.terminated && rec_after &&
                                  (rec_after->status == "done" || rec_after->status == "already-applied") &&
                                  !dirty_for(rec_after);
    if (finished_cleanly) {
        out.kind = SettleKind::FinishedBeforeStart;
        out.detail = "background ShroudForge pre-start pass finished cleanly while this start waited (" +
                     std::to_string(out.waited_ms) + " ms)";
        if (ops.keep_lock) unlock.held = false;
        return out;
    }

    out.repair = repair_stems(rec_after);
    if (!out.repair.ok) {
        out.kind = SettleKind::Error;
        out.detail = out.repair.error;
        return out;
    }
    if (!rec_after || rec_after->status == "running") {
        mark_interrupted(rec_after,
                         out.terminated ? "terminated running pre-start pass when game started"
                                        : "stopped running pre-start pass when game started",
                         out.repair.repaired);
    }
    out.kind = SettleKind::StoppedRunning;
    out.detail = std::string(out.terminated ? "terminated" : "stopped") +
                 " running ShroudForge pre-start pass (pid " + std::to_string(out.holder_pid) + ", waited " +
                 std::to_string(out.waited_ms) + " ms)";
    if (ops.keep_lock) unlock.held = false;
    return out;
}

struct PrepassHit {
    bool from_prepass = false;
    double took_ms = 0;
    int64_t completed_at = 0;
    int mods = -1;
};

// Matches a reused startup_pass against kiln/state/prepass.json so kiln.log reports that the pass came from before
// this start (DESIGN.md section 9).
inline PrepassHit came_from_prepass(std::optional<std::string_view> prepass_json, const startup_pass::Pass& pass,
                                    std::string_view stem) {
    PrepassHit hit;
    if (pass.kind != startup_pass::Kind::Reused || pass.completed_at <= 0) return hit;
    const auto rec = parse_record(prepass_json);
    if (!rec || rec->status != "done" || !rec->applied) return hit;
    if (!rec->target.empty() && rec->target != stem) return hit;
    if (rec->assets_completed_at != pass.completed_at) return hit;
    hit.from_prepass = true;
    hit.took_ms = rec->took_ms;
    hit.completed_at = rec->completed_at > 0 ? rec->completed_at : pass.completed_at;
    hit.mods = rec->mods >= 0 ? rec->mods : pass.mods;
    return hit;
}

inline std::string hit_line(const PrepassHit& hit) {
    if (!hit.from_prepass) return {};
    return "ShroudForge startup pass: the pass was done before this start, " + startup_pass::took(hit.took_ms) +
           " (finished " + startup_pass::utc(hit.completed_at) + startup_pass::counted(hit.mods) + ")";
}

}  // namespace ksf::prepass_guard
