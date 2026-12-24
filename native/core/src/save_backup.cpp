// SPDX-License-Identifier: MIT
// kiln.save_backup: the save backup at the first start of a game build Kiln has no verified record of, and (since
// 0.2.0-dev.33.23) before a world is loaded without the mod content it was saved with (save_backup.h).
// gate: exempt process plumbing (copies save files on disk before any hook; reads no game memory)
#include "save_backup.h"

#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <exception>
#include <fstream>
#include <map>
#include <set>
#include <string_view>
#include <system_error>
#include <thread>
#include <tuple>
#include <utility>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#include <windows.h>
#else
#include <fcntl.h>
#include <sys/file.h>
#include <sys/statvfs.h>
#include <unistd.h>

#include <cerrno>
#endif

#include "nlohmann/json.hpp"
#include "services/boot_gamedata.h"  // the portable SHA-256 (Sha256, file_sha256, lower_hex)

namespace kiln::save_backup {

uint64_t (*g_free_bytes_hook)(const std::filesystem::path& dir) = nullptr;
std::time_t (*g_now_hook)() = nullptr;
void (*g_copy_hook)(const std::filesystem::path& source) = nullptr;

namespace {

namespace fs = std::filesystem;
using nlohmann::json;

constexpr const char* kBuilds = "builds";  // <root>/builds/<exe sha256>.json: the markers

fs::path p8(std::string_view s) { return fs::path(std::u8string(reinterpret_cast<const char8_t*>(s.data()), s.size())); }
std::string u8(const std::u8string& s) { return std::string(reinterpret_cast<const char*>(s.data()), s.size()); }
std::string native8(const fs::path& p) { return u8(p.u8string()); }  // as the OS writes it (the manifest's "source")

std::time_t now() { return g_now_hook ? g_now_hook() : std::time(nullptr); }

std::tm utc_tm(std::time_t t) {
    std::tm g{};
#ifdef _WIN32
    gmtime_s(&g, &t);
#else
    gmtime_r(&t, &g);
#endif
    return g;
}

// A real folder or file: a link is neither (never followed below a save folder, as kiln-manage's walk).
bool real_dir(const fs::path& p) {
    std::error_code ec;
    return fs::is_directory(fs::symlink_status(p, ec));
}
bool real_file(const fs::path& p) {
    std::error_code ec;
    return fs::is_regular_file(fs::symlink_status(p, ec));
}
bool followed_dir(const fs::path& p) {
    std::error_code ec;
    return fs::is_directory(p, ec);
}
bool ends_with(std::string_view s, std::string_view e) { return s.size() >= e.size() && s.substr(s.size() - e.size()) == e; }
bool all_digits(std::string_view s) {
    return !s.empty() && std::all_of(s.begin(), s.end(), [](char c) { return c >= '0' && c <= '9'; });
}

std::string size_text(uint64_t n) {
    char b[48];
    if (n >= (uint64_t{1} << 30)) std::snprintf(b, sizeof b, "%.2f GiB", n / 1073741824.0);
    else std::snprintf(b, sizeof b, "%.1f MiB", n / 1048576.0);
    return b;
}

uint64_t free_bytes(fs::path dir) {
    while (!dir.empty() && !followed_dir(dir) && dir.has_parent_path() && dir.parent_path() != dir) dir = dir.parent_path();
    if (g_free_bytes_hook) return g_free_bytes_hook(dir);
#ifdef _WIN32
    ULARGE_INTEGER avail{}, total{}, all{};
    return GetDiskFreeSpaceExW(dir.c_str(), &avail, &total, &all) ? avail.QuadPart : UINT64_MAX;
#else
    struct statvfs v{};
    return ::statvfs(dir.c_str(), &v) == 0 ? static_cast<uint64_t>(v.f_bavail) * v.f_frsize : UINT64_MAX;
#endif
}

// <root>/.lock, the lock a kiln-manage restore of these saves holds (crates/kiln-manage saves.rs new_build_lock, and
// restore_server_new_build): Rust's File::try_lock, the whole file exclusively (LockFileEx over every byte on Windows,
// flock elsewhere). Held here from before the saves are listed until the backup is made; busy: a restore runs.
class FolderLock {
public:
    enum class State { Held, Busy, Unavailable };
    explicit FolderLock(const fs::path& file) {
#ifdef _WIN32
        h_ = CreateFileW(file.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                         OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (h_ == INVALID_HANDLE_VALUE) return;
        OVERLAPPED ov{};
        if (LockFileEx(h_, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, MAXDWORD, MAXDWORD, &ov)) {
            state_ = State::Held;
            return;
        }
        const DWORD e = GetLastError();
        if (e == ERROR_LOCK_VIOLATION || e == ERROR_IO_PENDING) state_ = State::Busy;
        CloseHandle(h_);
        h_ = INVALID_HANDLE_VALUE;
#else
        fd_ = ::open(file.c_str(), O_RDWR | O_CREAT | O_CLOEXEC, 0644);
        if (fd_ < 0) return;
        if (::flock(fd_, LOCK_EX | LOCK_NB) == 0) {
            state_ = State::Held;
            return;
        }
        if (errno == EWOULDBLOCK) state_ = State::Busy;
        ::close(fd_);
        fd_ = -1;
#endif
    }
    ~FolderLock() {
#ifdef _WIN32
        if (h_ == INVALID_HANDLE_VALUE) return;
        OVERLAPPED ov{};
        UnlockFileEx(h_, 0, MAXDWORD, MAXDWORD, &ov);
        CloseHandle(h_);
#else
        if (fd_ >= 0) ::close(fd_);
#endif
    }
    FolderLock(const FolderLock&) = delete;
    FolderLock& operator=(const FolderLock&) = delete;
    State state() const { return state_; }

private:
    State state_ = State::Unavailable;
#ifdef _WIN32
    HANDLE h_ = INVALID_HANDLE_VALUE;
#else
    int fd_ = -1;
#endif
};

bool same_place(const fs::path& a, const fs::path& b) {
    if (a.lexically_normal() == b.lexically_normal()) return true;
    std::error_code ec;
    return fs::equivalent(a, b, ec) && !ec;
}

struct File {
    std::string label, rel;
    fs::path src;
    uint64_t size = 0;
};

// The regular files of one folder (kiln-manage saves.rs walk): no link, no "*.kiln-tmp" or "*.kiln-editor-lock",
// sub folders only when recursive, and never the backup folder itself (a save folder that holds it). False with `why`.
// Stops once `out` holds more than `most` files (a saveDirectory naming a whole disk is refused as too big, not walked).
bool walk(const fs::path& dir, const std::string& prefix, bool recursive, const fs::path& skip, size_t most,
          std::vector<std::pair<std::string, fs::path>>& out, std::string* why) {
    std::error_code ec;
    fs::directory_iterator it(dir, ec);
    if (ec) {
        if (ec == std::errc::no_such_file_or_directory) return true;
        return *why = native8(dir) + " cannot be read (" + ec.message() + ")", false;
    }
    for (const fs::directory_iterator end{}; it != end && out.size() <= most; it.increment(ec)) {
        if (ec) return *why = native8(dir) + " cannot be read (" + ec.message() + ")", false;
        const fs::path p = it->path();
        const std::string name = u8(p.filename().u8string());
        const std::string rel = prefix.empty() ? name : prefix + "/" + name;
        const auto st = fs::symlink_status(p, ec);
        if (ec) return *why = native8(p) + " cannot be read (" + ec.message() + ")", false;
        if (fs::is_regular_file(st)) {
            if (!ends_with(name, ".kiln-tmp") && !ends_with(name, ".kiln-editor-lock")) out.emplace_back(rel, p);
        } else if (fs::is_directory(st) && recursive && !same_place(p, skip)) {
            if (!walk(p, rel, true, skip, most, out, why)) return false;
        }
    }
    return true;
}

bool list_files(const Env& env, std::vector<File>* files, uint64_t* bytes, std::string* why) {
    for (const Folder& f : env.folders) {
        if (!rel_ok(f.label) || f.label.find('/') != std::string::npos) return *why = "\"" + f.label + "\" is not a folder label", false;
        if (!followed_dir(f.path)) continue;
        if (same_place(f.path, env.root)) continue;
        std::vector<std::pair<std::string, fs::path>> found;
        if (!walk(f.path, "", f.recursive, env.root, kMaxFiles - files->size(), found, why)) return false;
        std::sort(found.begin(), found.end());
        for (auto& [rel, src] : found) {
            if (!rel_ok(rel))
                return *why = native8(src) + ": a file name the launcher's restore refuses (\"" + rel + "\"); rename or move it", false;
            std::error_code ec;
            const uintmax_t size = fs::file_size(src, ec);
            if (ec) return *why = native8(src) + " cannot be read (" + ec.message() + ")", false;
            files->push_back({f.label, rel, src, static_cast<uint64_t>(size)});
            *bytes += size;
            if (files->size() > kMaxFiles) return true;
        }
    }
    return true;
}

// A save file opened for reading only, and never in the game's way: while it is open the game may still write, replace or
// delete it (the copy of a loaded world runs beside the game; the C++ runtime's own open would refuse a replace).
class Source {
public:
    explicit Source(const fs::path& p) {
#ifdef _WIN32
        h_ = CreateFileW(p.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                         FILE_ATTRIBUTE_NORMAL | FILE_FLAG_SEQUENTIAL_SCAN, nullptr);
#else
        in_.open(p, std::ios::binary);
#endif
    }
    ~Source() {
#ifdef _WIN32
        if (h_ != INVALID_HANDLE_VALUE) CloseHandle(h_);
#endif
    }
    Source(const Source&) = delete;
    Source& operator=(const Source&) = delete;
#ifdef _WIN32
    bool open() const { return h_ != INVALID_HANDLE_VALUE; }
#else
    bool open() const { return in_.is_open(); }
#endif
    // Up to `n` bytes (0 at the end). False: a read error.
    bool read(char* to, size_t n, size_t* got) {
        *got = 0;
#ifdef _WIN32
        DWORD k = 0;
        if (!ReadFile(h_, to, static_cast<DWORD>(n), &k, nullptr)) return false;
        *got = k;
        return true;
#else
        in_.read(to, static_cast<std::streamsize>(n));
        *got = static_cast<size_t>(in_.gcount());
        return !in_.bad();
#endif
    }

private:
#ifdef _WIN32
    HANDLE h_ = INVALID_HANDLE_VALUE;
#else
    std::ifstream in_;
#endif
};

// Why `p` could not be written: the disk is full, or it refused.
std::string unwritable(const fs::path& p) {
    const uint64_t free = free_bytes(p.parent_path());
    return native8(p) + " cannot be written (" +
           (free != UINT64_MAX && free < (uint64_t{16} << 20) ? "the disk is full, " + size_text(free) + " free" : std::string("the disk refused it")) + ")";
}

std::string source_sha256(const fs::path& src) {
    Source in(src);
    if (!in.open()) return {};
    boot_gd::Sha256 h;
    std::string block(1u << 20, '\0');
    size_t got = 0;
    do {
        if (!in.read(block.data(), block.size(), &got)) return {};
        h.update(block.data(), got);
    } while (got != 0);
    return boot_gd::hex_of(h.final());
}

// Copies `src` to `dst` (a new file), hashing what it reads; then reads the copy back. The source is opened for reading
// only. False with `why`: it could not be read or written, its size is not the one listed (it changed meanwhile), or the
// copy on the disk is not what was read.
bool copy_one(const fs::path& src, const fs::path& dst, uint64_t listed, std::string* sha256, std::string* why) {
    if (g_copy_hook) g_copy_hook(src);
    std::error_code ec;
    fs::create_directories(dst.parent_path(), ec);
    if (ec) return *why = native8(dst.parent_path()) + " cannot be created (" + ec.message() + ")", false;
    Source in(src);
    if (!in.open()) return *why = native8(src) + " cannot be opened for reading", false;
    std::ofstream out(dst, std::ios::binary | std::ios::trunc);
    if (!out) return *why = unwritable(dst), false;
    boot_gd::Sha256 h;
    std::string block(1u << 20, '\0');
    uint64_t n = 0;
    size_t got = 0;
    do {
        if (!in.read(block.data(), block.size(), &got)) return *why = native8(src) + " could not be read to its end", false;
        h.update(block.data(), got);
        if (!out.write(block.data(), static_cast<std::streamsize>(got))) return *why = unwritable(dst), false;
        n += got;
    } while (got != 0);
    out.close();
    if (!out) return *why = unwritable(dst), false;
    if (n != listed) return *why = native8(src) + " changed while it was copied", false;
    *sha256 = boot_gd::hex_of(h.final());
    if (boot_gd::file_sha256(dst) != *sha256) return *why = native8(dst) + " differs from " + native8(src) + " after the copy", false;
    return true;
}

bool write_text(const fs::path& file, const std::string& text, std::string* why) {
    std::error_code ec;
    fs::create_directories(file.parent_path(), ec);
    const fs::path tmp = file.parent_path() / (u8(file.filename().u8string()) + ".tmp");
    {
        std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
        if (!out || !(out << text) || (out.close(), !out)) {
            *why = unwritable(file);
            fs::remove(tmp, ec);
            return false;
        }
    }
    fs::rename(tmp, file, ec);
    if (ec) {
        fs::remove(tmp, ec);
        return *why = native8(file) + " cannot be written (" + ec.message() + ")", false;
    }
    return true;
}

fs::path marker_of(const Env& env) { return env.root / kBuilds / (env.exe_sha256 + ".json"); }

bool write_marker(const Env& env, Outcome o, const std::string& backup, uint64_t files, uint64_t bytes, std::string* why) {
    const json m{{"format", kFormat},
                 {"build", env.exe_sha256},
                 {"side", env.side},
                 {"outcome", outcome_name(o)},
                 {"backup", backup.empty() ? json(nullptr) : json(backup)},
                 {"files", files},
                 {"bytes", bytes},
                 {"maxBytes", env.options.max_bytes},
                 {"written", rfc3339(now())},
                 {"kiln", env.kiln}};
    return write_text(marker_of(env), m.dump(2) + "\n", why);
}

// A crash's partial copies (.<id>.partial): copies of this folder's own, never anything of a save.
void remove_partials(const Env& env) {
    std::error_code ec;
    for (fs::directory_iterator it(env.root, ec), end; !ec && it != end; it.increment(ec)) {
        const std::string name = u8(it->path().filename().u8string());
        if (name.size() > 9 && name[0] == '.' && ends_with(name, ".partial") && real_dir(it->path())) {
            std::error_code e2;
            fs::remove_all(it->path(), e2);
        }
    }
}

// A backup of the folder: a real folder with kiln-manage's backup.json of format 1 under the backup's own id.
struct Listed {
    std::string created, id;
    fs::path dir;
    json manifest;
};

// The folder's backups, newest first. A manual one, the markers, a partial copy and anything else are not listed.
std::vector<Listed> listed_backups(const fs::path& root) {
    std::vector<Listed> out;
    std::error_code ec;
    for (fs::directory_iterator it(root, ec), end; !ec && it != end; it.increment(ec)) {
        const fs::path d = it->path();
        const std::string name = u8(d.filename().u8string());
        if (name.empty() || name[0] == '.' || name == kBuilds || !real_dir(d) || !real_file(d / "backup.json")) continue;
        std::ifstream in(d / "backup.json", std::ios::binary);
        json m = json::parse(in, nullptr, false);
        if (!m.is_object() || !m.contains("format") || m["format"] != kFormat || !m.contains("id") || !m["id"].is_string() ||
            m["id"] != name || !m.contains("reason") || !m["reason"].is_string() || m["reason"] == "manual" || !m.contains("created") ||
            !m["created"].is_string())
            continue;
        std::string created = m["created"].get<std::string>();
        out.push_back({std::move(created), name, d, std::move(m)});
    }
    std::sort(out.begin(), out.end(), [](const Listed& a, const Listed& b) { return std::tie(a.created, a.id) > std::tie(b.created, b.id); });
    return out;
}

// Made by run_idle or run_world: the copy before a world was loaded without the mod content it was saved with.
bool missing_content_kind(const json& manifest) { return manifest.contains("missingContent") && manifest["missingContent"].is_object(); }

void remove_backup(const Listed& b, std::string* failed) {
    std::error_code ec;
    fs::remove_all(b.dir, ec);
    if (ec) *failed += (failed->empty() ? "" : ", ") + native8(b.dir) + " (" + ec.message() + ")";
}

// Keeps the newest `keep` new-version backups of the folder (kiln-manage saves.rs prune_in: every reason but manual, the
// one just made always kept). Only a real folder whose backup.json is kiln-manage's format is ever removed; a manual
// backup, a copy made before mod content went missing (prune_missing has its own count: it may be the only one from before
// the loss), the markers and anything else stay. Returns what could not be removed (empty: all well).
std::string prune(const Env& env, const std::string& made) {
    const std::vector<Listed> all = listed_backups(env.root);
    size_t kept = std::count_if(all.begin(), all.end(), [&](const Listed& b) { return b.id == made; });
    std::string failed;
    for (const Listed& b : all) {
        if (b.id == made || missing_content_kind(b.manifest)) continue;
        if (kept < env.options.keep) {
            ++kept;
            continue;
        }
        remove_backup(b, &failed);
    }
    return failed;
}

// The worlds a copy made before mod content went missing has (backup.json missingContent.worlds).
std::set<std::string> copied_worlds(const json& manifest) {
    std::set<std::string> worlds;
    const json& mc = manifest["missingContent"];
    if (mc.contains("worlds") && mc["worlds"].is_array())
        for (const json& w : mc["worlds"])
            if (w.is_object() && w.contains("world") && w["world"].is_string()) worlds.insert(w["world"].get<std::string>());
    return worlds;
}

// Whether a copy was made because things from mods were going: a start without mods (withoutMods), or a world that missed
// some (missingContent.missing names them). Not the copy once after an update, which knew of nothing missing, nor one Kiln
// could not judge (could_not_judge).
bool made_for_a_loss(const json& manifest) {
    const json& mc = manifest["missingContent"];
    return manifest.contains("withoutMods") || (mc.contains("missing") && mc["missing"].is_array() && !mc["missing"].empty());
}

// Whether a copy was made because Kiln could not judge the world (missingContent.unknown: Kiln.Content could not read or
// compare its record of it, and that may repeat at every start). Only `true` counts; an older manifest has no such key.
bool could_not_judge(const json& manifest) {
    const json& mc = manifest["missingContent"];
    return mc.contains("unknown") && mc["unknown"].is_boolean() && mc["unknown"].get<bool>();
}

// The mods of "mod:name" labels (Kiln.Content's missingContent.missing), lower case. A thing of no known mod ("?:name") is
// one of its own, under its whole label: such things may come from different mods, and one key for all of them would leave
// the copy of a second one lost at a later start only among the newest ten.
std::set<std::string> mods_of(const std::vector<std::string>& labels) {
    std::set<std::string> mods;
    for (const std::string& label : labels) {
        std::string mod = label.substr(0, label.find(':'));
        std::transform(mod.begin(), mod.end(), mod.begin(), [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
        mods.insert(mod == "?" ? label : mod);
    }
    return mods;
}

// What a copy made for a loss was made for: "*" for a start without mods (every mod's things), else the mods its
// missingContent.missing names. Empty: no copy for a loss (the copy once after an update, one Kiln could not judge).
std::set<std::string> lost_in(const json& manifest) {
    if (!made_for_a_loss(manifest)) return {};
    if (manifest.contains("withoutMods")) return {"*"};
    std::vector<std::string> labels;
    for (const json& m : manifest["missingContent"]["missing"])
        if (m.is_string()) labels.push_back(m.get<std::string>());
    std::set<std::string> mods = mods_of(labels);
    if (mods.empty()) mods.insert("?");
    return mods;
}

// The backups that keep a world's file for a copy about to be made, newest first (copied_before: then it is "done"). Only
// copies of this kind: a new-version backup goes with the newest `keep` of its own (prune), so after as many game versions
// nothing would be left of what the mod took, though kiln.log named that backup as its copy. For a loss (`lost`: lost_in's
// values), only a copy made for each of them (it may name more): prune_missing keeps the first copy of each for good, and a
// copy made for another one (or Kiln could not judge, or the copy once after an update) may go with the newest ten, which
// would leave this loss without a first copy of its own. For a world Kiln could not judge (`unknown`), only a copy marked
// unknown, for the same reason: its first such copy is kept for good, and a copy of another kind that is no first of its own
// goes with the newest ten. So "done" never stands for a copy that pruning would have kept for good.
std::vector<Listed> keeping_copies(const fs::path& root, const std::set<std::string>& lost, bool unknown) {
    std::vector<Listed> all = listed_backups(root);
    std::erase_if(all, [&](const Listed& b) {
        if (!missing_content_kind(b.manifest) || (unknown && !could_not_judge(b.manifest))) return true;
        const std::set<std::string> made_for = lost_in(b.manifest);
        return !std::includes(made_for.begin(), made_for.end(), lost.begin(), lost.end());
    });
    return all;
}

// Keeps the newest kKeepPerWorld copies of each world made before mod content went missing: a copy goes only when every
// world in it has that many newer ones. The first copy of a world, its first made for a loss of each mod (lost_in: "*" for
// a start without mods) and its first made because Kiln could not judge it always stay, each on its own (one never takes
// another's place): a loss that repeats (a mod that is there at one start and not at the next) makes a copy at every start
// without it, a world Kiln cannot judge is copied at every start after a save, and only the first of them still has what the
// first such start took; a second mod missing later has things in no copy before its own. Every other backup stays.
std::string prune_missing(const Env& env, const std::string& made) {
    const std::vector<Listed> all = listed_backups(env.root);  // newest first
    std::map<std::string, std::string> first, first_unknown;
    std::map<std::pair<std::string, std::string>, std::string> first_loss;  // (world, mod)
    for (const Listed& b : all) {
        if (!missing_content_kind(b.manifest)) continue;
        const std::set<std::string> lost = lost_in(b.manifest);
        const bool unknown = could_not_judge(b.manifest);
        for (const std::string& w : copied_worlds(b.manifest)) {
            first[w] = b.id;
            for (const std::string& mod : lost) first_loss[{w, mod}] = b.id;
            if (unknown) first_unknown[w] = b.id;
        }
    }
    std::map<std::string, size_t> newer;
    std::string failed;
    for (const Listed& b : all) {
        if (!missing_content_kind(b.manifest)) continue;
        const std::set<std::string> worlds = copied_worlds(b.manifest), lost = lost_in(b.manifest);
        const bool kept_first = std::any_of(worlds.begin(), worlds.end(), [&](const std::string& w) {
            return first[w] == b.id || first_unknown[w] == b.id ||
                   std::any_of(lost.begin(), lost.end(), [&](const std::string& mod) { return first_loss[{w, mod}] == b.id; });
        });
        const bool spare = b.id != made && !kept_first && !worlds.empty() &&
                           std::all_of(worlds.begin(), worlds.end(), [&](const std::string& w) { return newer[w] >= kKeepPerWorld; });
        if (spare) remove_backup(b, &failed);
        else
            for (const std::string& w : worlds) ++newer[w];
    }
    return failed;
}

// Kiln's records of the worlds under <game>/kiln/data (kiln-manage kiln_world_dirs, server_backup_dirs).
std::vector<Folder> kiln_world_folders(const fs::path& game) {
    const fs::path data = game / "kiln" / "data";
    return {{"kiln-worlds", (data / "worlds").lexically_normal(), true},
            {"kiln-worldtables", (data / "worldtables" / "worlds").lexically_normal(), false},
            {"kiln-build-regions", (data / "kiln.build" / "regions").lexically_normal(), false},
            {"kiln-terrain", (data / "kiln.terrain").lexically_normal(), true}};
}

void say(const Env& env, Level l, const std::string& line) {
    if (env.log) env.log(l, "save backup: " + line);
}

// Per-world files stored under `backup.json` `worldFiles` (outside `entries` so 33.x restores remain compatible):
// `kiln-transient` (`kiln/data/kiln.build/transient/<world>.bin/.log`) and `kiln-spawn` (`kiln/data/spawn/<world>.json`).
constexpr const char* kWorldFileTransient = "kiln-transient";
constexpr const char* kWorldFileSpawn = "kiln-spawn";

std::string to_lower_ascii(std::string_view s) {
    std::string out(s);
    for (char& c : out)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return out;
}

bool is_hex_ascii(char c) { return (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'); }

// Normalizes a world id (36-char dashed GUID, 32-char compact hex GUID, or 8-hex legacy world slot) to lowercase
// compact hex. Rejects all-zero GUIDs and arbitrary names like `unknown-world`.
std::string normalize_world_id(std::string_view stem) {
    if (stem.size() == 36 && stem[8] == '-' && stem[13] == '-' && stem[18] == '-' && stem[23] == '-') {
        std::string out;
        out.reserve(32);
        bool all_zero = true;
        for (size_t i = 0; i < 36; ++i) {
            if (i == 8 || i == 13 || i == 18 || i == 23) continue;
            if (!is_hex_ascii(stem[i])) return {};
            const char c = (stem[i] >= 'A' && stem[i] <= 'F') ? static_cast<char>(stem[i] - 'A' + 'a') : stem[i];
            if (c != '0') all_zero = false;
            out.push_back(c);
        }
        return all_zero ? std::string() : out;
    }
    if (stem.size() == 32 && std::all_of(stem.begin(), stem.end(), is_hex_ascii)) {
        std::string out = to_lower_ascii(stem);
        return out.find_first_not_of('0') == std::string::npos ? std::string() : out;
    }
    if (stem.size() == 8 && std::all_of(stem.begin(), stem.end(), is_hex_ascii)) return to_lower_ascii(stem);
    return {};
}

std::string world_file_id(std::string_view label, std::string_view name) {
    if (name.find('/') != std::string_view::npos || !rel_ok(std::string(name))) return {};
    const std::string low = to_lower_ascii(name);
    std::string_view stem;
    if (label == kWorldFileTransient) {
        if (ends_with(low, ".bin") || ends_with(low, ".log")) stem = std::string_view(low).substr(0, low.size() - 4);
        else return {};
    } else if (label == kWorldFileSpawn) {
        if (ends_with(low, ".json")) stem = std::string_view(low).substr(0, low.size() - 5);
        else return {};
    } else {
        return {};
    }
    return normalize_world_id(stem);
}

fs::path data_dir_of(const Env& env) {
    if (!env.data_dir.empty()) return env.data_dir;
    for (const Folder& f : env.folders) {
        if (f.label == "kiln-worlds" || f.label == "kiln-terrain" || f.label == "kiln-characters") return f.path.parent_path();
        if (f.label == "kiln-worldtables" || f.label == "kiln-build-regions") return f.path.parent_path().parent_path();
    }
    // `<game>/kiln/backups/new-build` -> `<game>/kiln/data`
    if (!env.root.empty() && env.root.has_parent_path() && env.root.parent_path().has_parent_path()) {
        const fs::path cand = env.root.parent_path().parent_path() / "data";
        if (followed_dir(cand)) return cand;
    }
    return {};
}

bool list_world_files(const Env& env, const std::set<std::string>* filter_ids, std::vector<File>* out, uint64_t* bytes, size_t existing_files,
                      std::string* why) {
    const fs::path data = data_dir_of(env);
    if (data.empty()) return true;
    const std::pair<const char*, fs::path> dirs[] = {
        {kWorldFileTransient, (data / "kiln.build" / "transient").lexically_normal()},
        {kWorldFileSpawn, (data / "spawn").lexically_normal()},
    };
    for (const auto& [label, dir] : dirs) {
        if (!followed_dir(dir) || same_place(dir, env.root)) continue;
        std::error_code ec;
        fs::directory_iterator it(dir, ec);
        if (ec) {
            if (ec == std::errc::no_such_file_or_directory) continue;
            return *why = native8(dir) + " cannot be read (" + ec.message() + ")", false;
        }
        std::vector<std::pair<std::string, fs::path>> found;
        for (const fs::directory_iterator end{}; it != end && existing_files + out->size() + found.size() <= kMaxFiles; it.increment(ec)) {
            if (ec) return *why = native8(dir) + " cannot be read (" + ec.message() + ")", false;
            const fs::path p = it->path();
            const std::string name = u8(p.filename().u8string());
            const std::string wid = world_file_id(label, name);
            if (wid.empty()) continue;
            if (filter_ids && filter_ids->count(wid) == 0) continue;
            const auto st = fs::symlink_status(p, ec);
            if (ec) return *why = native8(p) + " cannot be read (" + ec.message() + ")", false;
            if (fs::is_regular_file(st)) found.emplace_back(name, p);
        }
        std::sort(found.begin(), found.end());
        for (auto& [rel, src] : found) {
            const uintmax_t size = fs::file_size(src, ec);
            if (ec) return *why = native8(src) + " cannot be read (" + ec.message() + ")", false;
            out->push_back({label, rel, src, static_cast<uint64_t>(size)});
            *bytes += size;
            if (existing_files + out->size() > kMaxFiles) return true;
        }
    }
    return true;
}

uint64_t tj_fnv64(const unsigned char* b, size_t n) {
    uint64_t h = 1469598103934665603ull;
    for (size_t i = 0; i < n; ++i) h = (h ^ b[i]) * 1099511628211ull;
    return h;
}

uint64_t read_u64_le(const unsigned char* p, size_t at) {
    uint64_t v = 0;
    for (size_t i = 0; i < 8; ++i) v |= static_cast<uint64_t>(p[at + i]) << (i * 8);
    return v;
}

uint32_t read_u32_le(const unsigned char* p, size_t at) {
    return uint32_t{p[at]} | uint32_t{p[at + 1]} << 8 | uint32_t{p[at + 2]} << 16 | uint32_t{p[at + 3]} << 24;
}

// Reads the generation number from a valid transient snapshot (`KLNTRJ02`) or log (`KLNTRL02`) header.
// Returns false for non-header or corrupt files so non-Kiln test fixtures stay unaffected.
bool read_transient_generation(const fs::path& p, bool is_snap, uint64_t* gen) {
    unsigned char h[24];
    Source in(p);
    size_t got = 0;
    if (!in.open() || !in.read(reinterpret_cast<char*>(h), sizeof h, &got) || got != sizeof h) return false;
    if (is_snap) {
        if (std::memcmp(h, "KLNTRJ02", 8) != 0 || read_u32_le(h, 8) != 2u) return false;
        *gen = read_u64_le(h, 16);
        return true;
    }
    if (std::memcmp(h, "KLNTRL02", 8) != 0) return false;
    if (read_u64_le(h, 16) != tj_fnv64(h, 16)) return false;
    *gen = read_u64_le(h, 8);
    return true;
}

bool verify_transient_pairs(const Env& env, const std::vector<File>& world_files, const json& wf_entries, std::string* why) {
    struct Part {
        fs::path src;
        uint64_t size = 0;
        std::string sha256;
        std::string stem;
    };
    std::map<std::pair<fs::path, std::string>, std::map<std::string, Part>> seen;
    for (size_t i = 0; i < world_files.size(); ++i) {
        const File& f = world_files[i];
        if (f.label != kWorldFileTransient) continue;
        const std::string low = to_lower_ascii(f.rel);
        std::string ext;
        if (ends_with(low, ".bin")) ext = "bin";
        else if (ends_with(low, ".log")) ext = "log";
        else continue;
        const std::string low_stem = low.substr(0, low.size() - 4);
        const std::string raw_stem = f.rel.substr(0, f.rel.size() - 4);
        seen[{f.src.parent_path(), low_stem}][ext] = {f.src, f.size, wf_entries[i]["sha256"].get<std::string>(), raw_stem};
    }
    for (const auto& [key, parts] : seen) {
        const fs::path& parent = key.first;
        const std::string& low_stem = key.second;
        const std::string& raw_stem = parts.begin()->second.stem;
        for (const auto& [ext, part] : parts) {
            std::error_code ec;
            const uintmax_t got_size = fs::file_size(part.src, ec);
            const std::string got_sha = ec ? std::string() : source_sha256(part.src);
            if (ec || got_size != part.size || got_sha != part.sha256)
                return *why = native8(part.src) + " changed while its transient journal pair was copied", false;
        }
        // Warn (never refuse) when a statically existing pair on disk already has a log newer than its snapshot:
        // live compaction races are caught by the SHA-256 re-check above, and Journal::load() replays newer logs.
        const auto bin_it = parts.find("bin"), log_it = parts.find("log");
        if (bin_it != parts.end() && log_it != parts.end()) {
            uint64_t bin_gen = 0, log_gen = 0;
            if (read_transient_generation(bin_it->second.src, true, &bin_gen) &&
                read_transient_generation(log_it->second.src, false, &log_gen) && log_gen > bin_gen) {
                say(env, Level::Warn, raw_stem + " has a transient log newer than its snapshot (generation " +
                                          std::to_string(log_gen) + " vs " + std::to_string(bin_gen) +
                                          "); copying it as is");
            }
        }
        for (const char* other : {"bin", "log"}) {
            if (parts.count(other) != 0) continue;
            const std::string want = low_stem + "." + other;
            std::error_code ec;
            for (fs::directory_iterator it(parent, ec), end; !ec && it != end; it.increment(ec)) {
                const std::string name = u8(it->path().filename().u8string());
                if (to_lower_ascii(name) != want) continue;
                std::error_code st_ec;
                const auto st = fs::symlink_status(it->path(), st_ec);
                if (!st_ec && fs::is_regular_file(st))
                    return *why = native8(it->path()) + " appeared while copying the transient journal pair", false;
            }
        }
    }
    return true;
}

// Copies `files` and `world_files` into a new backup <root>/<stamp>-<tail> in kiln-manage's format, all or nothing: into a partial folder
// first, renamed once every file is copied and read back, `check` (when given the entries) agrees and backup.json is written. `extra`
// joins the manifest (over its own keys). Under the folder's lock. False with `why`: nothing is left of it.
bool write_backup(const Env& env, const std::vector<File>& files, const std::vector<File>& world_files, uint64_t bytes, const std::string& tail,
                  const json& extra, const std::function<bool(const json& entries, const fs::path& partial, std::string* why)>& check, std::string* id,
                  std::string* why) {
    std::error_code ec;
    remove_partials(env);
    const std::time_t t = now();
    *id = stamp(t) + "-" + tail;
    for (int n = 2; fs::exists(fs::symlink_status(env.root / *id, ec)); ++n) *id = stamp(t) + "-" + tail + "-" + std::to_string(n);
    const fs::path partial = env.root / ("." + *id + ".partial");
    fs::remove_all(partial, ec);
    const auto fail = [&](const std::string& reason) {
        std::error_code e2;
        fs::remove_all(partial, e2);
        *why = reason;
        return false;
    };
    json entries = json::array();
    for (const File& f : files) {
        std::string sha;
        try {
            if (!copy_one(f.src, partial / p8(f.label) / p8(f.rel), f.size, &sha, why)) return fail(*why);
        } catch (const std::exception& e) {
            return fail(native8(f.src) + ": " + e.what());
        }
        entries.push_back({{"dir", f.label}, {"rel", f.rel}, {"source", native8(f.src)}, {"size", f.size}, {"sha256", sha}});
    }
    json wf_entries = json::array();
    for (const File& f : world_files) {
        std::string sha;
        try {
            if (!copy_one(f.src, partial / p8(f.label) / p8(f.rel), f.size, &sha, why)) return fail(*why);
        } catch (const std::exception& e) {
            return fail(native8(f.src) + ": " + e.what());
        }
        wf_entries.push_back({{"dir", f.label}, {"rel", f.rel}, {"source", native8(f.src)}, {"size", f.size}, {"sha256", sha}});
    }
    if (!verify_transient_pairs(env, world_files, wf_entries, why)) return fail(*why);
    if (check && !check(entries, partial, why)) return fail(*why);
    json manifest{{"format", kFormat},      {"gameId", env.side},         {"id", *id},           {"created", rfc3339(t)},
                  {"reason", "launch"},     {"profileId", nullptr},       {"fingerprint", nullptr}, {"note", nullptr},
                  {"files", files.size() + world_files.size()}, {"bytes", bytes}, {"entries", std::move(entries)},
                  {"worldFiles", std::move(wf_entries)}};
    manifest.update(extra);
    if (!write_text(partial / "backup.json", manifest.dump(2) + "\n", why)) return fail(*why);
    const fs::path folder = env.root / *id;
    fs::rename(partial, folder, ec);
    if (ec) return fail(native8(folder) + " cannot be written (" + ec.message() + ")");
    return true;
}

Result run_inner(const Env& env) {
    Result r;
    const std::string build = env.exe_sha256.substr(0, 12);
    const std::string first = "the first start of game build " + build + " (Kiln has no verified record of it)";
    if (!env.options.enabled) {
        r.outcome = Outcome::Off;
        say(env, Level::Info, first + ": not backed up, kiln.json new_build_backup.enabled is false");
        return r;
    }
    if (!boot_gd::lower_hex(env.exe_sha256, 64)) {
        r.outcome = Outcome::Failed;
        r.why = "the game executable's SHA-256 is not known";
        say(env, Level::Error, "not made: " + r.why);
        return r;
    }
    // this build's first start was already handled
    if (real_file(marker_of(env))) {
        r.outcome = Outcome::Done;
        std::ifstream in(marker_of(env), std::ios::binary);
        const json m = json::parse(in, nullptr, false);
        std::string what = "its first start was handled before";
        if (m.is_object() && m.contains("backup") && m["backup"].is_string() && rel_ok(m["backup"].get<std::string>()) &&
            m["backup"].get<std::string>().find('/') == std::string::npos) {
            r.folder = env.root / p8(m["backup"].get<std::string>());
            what = "backed up at its first start in " + native8(r.folder);
        } else if (m.is_object() && m.contains("outcome") && m["outcome"].is_string()) {
            what = "its first start made no backup (" + m["outcome"].get<std::string>() + ")";
        }
        say(env, Level::Info, "game build " + build + ": " + what + "; delete " + native8(marker_of(env)) + " to back up again");
        return r;
    }
    // kiln-manage restores these saves under <root>/.lock: none starts while this start lists and copies them, and none
    // runs now (a game started while the launcher restores a backup is backed up at its next start). A folder this start
    // cannot lock is one it cannot write either: the copy below says why.
    std::error_code ec;
    fs::create_directories(env.root, ec);
    const FolderLock lock(env.root / ".lock");
    if (lock.state() == FolderLock::State::Busy) {
        r.outcome = Outcome::Failed;
        r.why = "the launcher is restoring a backup of these saves (it holds " + native8(env.root / ".lock") + ")";
        say(env, Level::Error, first + ": not backed up, " + r.why + "; nothing in your save folders was changed; the next start tries again");
        return r;
    }
    std::vector<File> files, world_files;
    uint64_t bytes = 0;
    std::string why;
    if (!list_files(env, &files, &bytes, &why) || !list_world_files(env, nullptr, &world_files, &bytes, files.size(), &why)) {
        r.outcome = Outcome::Failed;
        r.why = why;
        say(env, Level::Error, first + ": not backed up, " + why + "; nothing in your save folders was changed; the next start tries again");
        return r;
    }
    const size_t total_files = files.size() + world_files.size();
    r.files = total_files;
    r.bytes = bytes;
    if (total_files == 0) {
        r.outcome = Outcome::Nothing;
        if (!write_marker(env, r.outcome, {}, 0, 0, &why)) say(env, Level::Warn, why);
        say(env, Level::Info, first + ": no save file and no Kiln world record yet, nothing to back up");
        return r;
    }
    if (total_files > kMaxFiles || bytes > env.options.max_bytes) {
        r.outcome = Outcome::TooBig;
        r.why = total_files > kMaxFiles ? "more than " + std::to_string(kMaxFiles) + " files"
                                        : size_text(bytes) + ", more than kiln.json new_build_backup.max_mib (" +
                                              std::to_string(env.options.max_bytes >> 20) + " MiB)";
        if (!write_marker(env, r.outcome, {}, r.files, r.bytes, &why)) say(env, Level::Warn, why);
        say(env, Level::Warn, first + ": NOT backed up: the saves and Kiln's world records are " + r.why +
                                  ". Back them up yourself before you load a world, or raise the limit and delete " +
                                  native8(marker_of(env)) + " so the next start backs them up");
        return r;
    }
    const uint64_t free = free_bytes(env.root);
    if (free != UINT64_MAX && free < bytes + kFreeHeadroom) {
        r.outcome = Outcome::NoRoom;
        r.why = size_text(free) + " free on the disk of " + native8(env.root) + "; the backup needs " + size_text(bytes) +
                " and leaves 2 GiB free for the game's own saves";
        say(env, Level::Warn, first + ": NOT backed up: " + r.why + ". Make room; the next start tries again");
        return r;
    }

    fs::create_directories(env.root, ec);
    if (ec) {
        r.outcome = Outcome::Failed;
        r.why = native8(env.root) + " cannot be created (" + ec.message() + ")";
        say(env, Level::Error, first + ": not backed up, " + r.why + "; the next start tries again");
        return r;
    }
    std::string id;
    if (!write_backup(env, files, world_files, bytes, build, json::object({{"newBuild", env.exe_sha256}}), {}, &id, &why)) {
        r.outcome = Outcome::Failed;
        r.why = why;
        say(env, Level::Error, first + ": not backed up, " + why + "; nothing in your save folders was changed; the next start tries again");
        return r;
    }
    r.folder = env.root / id;
    r.outcome = Outcome::Made;
    if (!write_marker(env, r.outcome, id, r.files, r.bytes, &why))
        say(env, Level::Warn, why + " (the backup is made; the next start of this build backs up again)");
    say(env, Level::Info, first + ": copied " + std::to_string(r.files) + " files (" + size_text(bytes) +
                              ") of the saves and Kiln's world records to " + native8(r.folder) +
                              " before any hook; the launcher's Backups list has it (\"before a new game version\")");
    const std::string left = prune(env, id);
    if (!left.empty()) say(env, Level::Warn, "older backups past the newest " + std::to_string(env.options.keep) + " could not be deleted: " + left);
    return r;
}

// ---- before a world is loaded without the mod content it was saved with ----

// `s` as a GUID's 32 lower-case hex digits ("0a1b2c3d-...", with or without dashes, up to the first '.'); empty: none.
std::string guid_key(std::string_view s) {
    std::string out;
    for (const char c : s.substr(0, s.find('.'))) {
        if (c == '-') continue;
        const char l = c >= 'A' && c <= 'F' ? static_cast<char>(c - 'A' + 'a') : c;
        if (!((l >= '0' && l <= '9') || (l >= 'a' && l <= 'f'))) return {};
        out += l;
    }
    return out.size() == 32 ? out : std::string();
}

std::string first_segment(const std::string& rel) { return rel.substr(0, rel.find('/')); }
std::string last_segment(const std::string& rel) { return rel.substr(rel.rfind('/') + 1); }

// The game's own name for a world file ("world0.ksd"); its rolling copies are "world0.ksd.backup-<n>".
bool world_name(const std::string& name) { return name.rfind("world", 0) == 0 && ends_with(name, ".ksd"); }

// What Kiln's record of a save says about things from mods in it. Not known counts as Yes: Unlisted (a Kiln before
// 0.2.0-dev.33.23 made the save, which did not note placed things) and Unreadable.
enum class Recorded { No, Yes, Unlisted, Unreadable };

// A world whose file is in the saves, and what Kiln recorded when it was last saved.
struct World {
    File file;
    WorldHeader header;
    Recorded recorded = Recorded::Yes;
};

bool parse_file(const fs::path& p, json* out) {
    std::ifstream in(p, std::ios::binary);
    if (!in) return false;
    *out = json::parse(in, nullptr, false);
    return out->is_object();
}

// Whether Kiln's record of exactly this save (Kiln.Saves' manifest of the header's revision and time, or the pending one of
// that revision) names things from mods: Kiln.Content's items (MissingContent.cs, "missing-content") or game data clones
// and placed templates (GameData.cs, "missing-gamedata"; PlacedAt says that they were noted). No manifest of it: the game saved the world without Kiln since,
// so what it did not know is gone already and a copy now would only push out the one from before.
Recorded recorded_mod_content(const fs::path& worlds, const WorldHeader& h) {
    char name[40];
    json manifest;
    const fs::path manifests = worlds / p8(h.world) / "manifests";
    bool there = false, read = false;
    for (const int kind : {0, 1, 2}) {
        if (kind == 0) std::snprintf(name, sizeof name, "%010u-%u.json", h.revision, h.unix_s);
        else if (kind == 1) std::snprintf(name, sizeof name, "%010u.pending.json", h.revision);
        else std::snprintf(name, sizeof name, "%010u-0.json", h.revision);
        if (!real_file(manifests / name)) continue;
        there = true;
        if ((read = parse_file(manifests / name, &manifest))) break;
    }
    if (!there) return Recorded::No;
    if (!read || !manifest.contains("bundles") || !manifest["bundles"].is_object()) return Recorded::Unreadable;
    struct Where {
        const char *scope, *key;
        std::vector<const char*> lists;
    };
    const Where where[] = {{"world/kiln.content", "missing-content", {"Items"}}, {"world/kiln.gamedata", "missing-gamedata", {"Clones", "Placed"}}};
    bool listed = false;
    for (const Where& w : where) {
        const json& bundles = manifest["bundles"];
        if (!bundles.contains(w.scope)) continue;
        const json& b = bundles[w.scope];
        if (!b.is_object() || !b.contains("sha256") || !b["sha256"].is_string()) return Recorded::Unreadable;
        const std::string sha = b["sha256"].get<std::string>();
        json blob;
        if (!boot_gd::lower_hex(sha, 64) || !parse_file(worlds / p8(h.world) / "blobs" / sha.substr(0, 2) / (sha + ".json"), &blob) ||
            !blob.contains("keys") || !blob["keys"].is_object())
            return Recorded::Unreadable;
        if (!blob["keys"].contains(w.key)) continue;
        const json& record = blob["keys"][w.key];
        if (!record.is_object()) return Recorded::Unreadable;
        for (const char* list : w.lists)
            if (record.contains(list) && record[list].is_object() && !record[list].empty()) return Recorded::Yes;
        listed = listed || (record.contains("PlacedAt") && record["PlacedAt"].is_number_unsigned() && record["PlacedAt"] != 0u);
    }
    return listed ? Recorded::No : Recorded::Unlisted;
}

const Folder* folder_of(const Env& env, std::string_view label) {
    for (const Folder& f : env.folders)
        if (f.label == label) return &f;
    return nullptr;
}

// The worlds among `files` whose last save Kiln made with mod content in it, or may have.
std::vector<World> modded_worlds(const Env& env, const std::vector<File>& files) {
    std::vector<World> out;
    const Folder* records = folder_of(env, "kiln-worlds");
    if (!records) return out;
    for (const File& f : files) {
        // any world file, whatever the game calls it; not the game's own rolling copies of one, nor another backup of Kiln's
        // (a server whose save folder is its game folder)
        if (f.label.rfind("kiln-", 0) == 0 || f.rel.rfind("kiln/", 0) == 0 || last_segment(f.rel).find(".backup-") != std::string::npos) continue;
        World w{f, {}};
        if (!read_world_header(f.src, &w.header)) continue;
        w.recorded = recorded_mod_content(records->path, w.header);
        if (w.recorded != Recorded::No) out.push_back(std::move(w));
    }
    return out;
}

// The folder's newest backup that has `f` and `world_key`'s current per-world files (`kiln-transient`, `kiln-spawn`)
// as they are now (same places, same bytes); empty: none. Older backups without `worldFiles` never cover a world.
fs::path copied_before(const Env& env, const std::vector<Listed>& backups, const File& f, const std::string& world_key) {
    std::vector<File> live_wf;
    uint64_t ignored = 0;
    std::string wf_why;
    if (!world_key.empty()) {
        const std::set<std::string> one{world_key};
        if (!list_world_files(env, &one, &live_wf, &ignored, 0, &wf_why)) return {};
    }
    std::string sha;
    std::vector<std::string> wf_shas(live_wf.size());
    for (const Listed& b : backups) {
        if (!b.manifest.contains("entries") || !b.manifest["entries"].is_array()) continue;
        if (!b.manifest.contains("worldFiles") || !b.manifest["worldFiles"].is_array()) continue;
        bool entry_ok = false;
        for (const json& e : b.manifest["entries"]) {
            if (!e.is_object() || !e.contains("dir") || e["dir"] != f.label || !e.contains("rel") || e["rel"] != f.rel || !e.contains("size") ||
                e["size"] != f.size || !e.contains("sha256") || !e["sha256"].is_string())
                continue;
            if (sha.empty()) sha = source_sha256(f.src);
            std::error_code ec;
            if (!sha.empty() && e["sha256"] == sha && fs::file_size(b.dir / p8(f.label) / p8(f.rel), ec) == f.size && !ec) {
                entry_ok = true;
                break;
            }
        }
        if (!entry_ok) continue;
        if (world_key.empty()) return b.dir;
        const json& wf_arr = b.manifest["worldFiles"];
        size_t backed_count = 0;
        for (const json& e : wf_arr) {
            if (!e.is_object() || !e.contains("dir") || !e["dir"].is_string() || !e.contains("rel") || !e["rel"].is_string()) continue;
            if (world_file_id(e["dir"].get<std::string>(), e["rel"].get<std::string>()) == world_key) ++backed_count;
        }
        if (backed_count != live_wf.size()) continue;
        bool wf_ok = true;
        for (size_t i = 0; i < live_wf.size(); ++i) {
            const File& wf = live_wf[i];
            bool found = false;
            for (const json& e : wf_arr) {
                if (!e.is_object() || !e.contains("dir") || e["dir"] != wf.label || !e.contains("rel") || e["rel"] != wf.rel ||
                    !e.contains("size") || e["size"] != wf.size || !e.contains("sha256") || !e["sha256"].is_string())
                    continue;
                if (wf_shas[i].empty()) wf_shas[i] = source_sha256(wf.src);
                std::error_code ec;
                if (!wf_shas[i].empty() && e["sha256"] == wf_shas[i] &&
                    fs::file_size(b.dir / p8(wf.label) / p8(wf.rel), ec) == wf.size && !ec) {
                    found = true;
                    break;
                }
            }
            if (!found) {
                wf_ok = false;
                break;
            }
        }
        if (wf_ok) return b.dir;
    }
    return {};
}

json world_entry(const World& w) {
    return {{"world", w.header.world}, {"revision", w.header.revision}, {"worldUnix", w.header.unix_s}, {"dir", w.file.label}, {"rel", w.file.rel}};
}

// The rules both copies share with run_inner: the file-count cap, the size cap and the room left on the disk. True: go on.
bool fits(const Env& env, uint64_t bytes, Result* r) {
    if (r->files > kMaxFiles) {
        r->outcome = Outcome::TooBig;
        r->why = "more than " + std::to_string(kMaxFiles) + " files";
        return false;
    }
    if (bytes > env.options.max_bytes) {
        r->outcome = Outcome::TooBig;
        r->why = size_text(bytes) + ", more than kiln.json new_build_backup.max_mib (" + std::to_string(env.options.max_bytes >> 20) + " MiB)";
        return false;
    }
    const uint64_t free = free_bytes(env.root);
    if (free != UINT64_MAX && free < bytes + kFreeHeadroom) {
        r->outcome = Outcome::NoRoom;
        r->why = size_text(free) + " free on the disk of " + native8(env.root) + "; the copy needs " + size_text(bytes) +
                 " and leaves 2 GiB free for the game's own saves";
        return false;
    }
    return true;
}

Result refused(Outcome o, const std::string& why) {
    Result r;
    r.outcome = o;
    r.why = why;
    return r;
}

Result run_idle_inner(const Env& env, const std::string& without_mods, const std::string& why_idle) {
    const std::string start = "this start runs without mods (" + why_idle + ")";
    if (!env.options.enabled) {
        say(env, Level::Info, start + ": worlds with things from mods are not copied first, kiln.json new_build_backup.enabled is false");
        return refused(Outcome::Off, {});
    }
    const auto failed = [&](const std::string& why) {
        say(env, Level::Error, start + ", and the worlds with things from mods in them are NOT copied: " + why +
                                   ". Loading one can remove those things for good; copy your saves yourself first");
        return refused(Outcome::Failed, why);
    };
    std::vector<File> all;
    uint64_t ignored = 0;
    std::string why;
    if (!list_files(env, &all, &ignored, &why)) return failed(why);
    if (modded_worlds(env, all).empty()) {
        say(env, Level::Info, start + "; no world was last saved with things from mods in it, so nothing is copied first");
        return refused(Outcome::Nothing, {});
    }
    std::error_code ec;
    fs::create_directories(env.root, ec);
    if (ec) return failed(native8(env.root) + " cannot be created (" + ec.message() + ")");
    const FolderLock lock(env.root / ".lock");
    if (lock.state() == FolderLock::State::Busy)
        return failed("the launcher is restoring a backup of these saves (it holds " + native8(env.root / ".lock") + ")");
    // again, under the lock: a restore may have ended just now
    all.clear();
    if (!list_files(env, &all, &ignored, &why)) return failed(why);
    const std::vector<World> worlds = modded_worlds(env, all);
    if (worlds.empty()) return refused(Outcome::Nothing, {});

    Result r;
    std::string names;
    std::set<std::string> ids;
    json recorded = json::array();
    bool sure = true;
    for (const World& w : worlds) {
        names += (names.empty() ? "" : ", ") + w.file.rel +
                 (w.recorded == Recorded::Unreadable ? " (Kiln's record of it cannot be read)"
                  : w.recorded == Recorded::Unlisted ? " (saved by an older Kiln that did not note them)"
                                                     : "");
        sure = sure && w.recorded == Recorded::Yes;
        ids.insert(guid_key(w.header.world));
        recorded.push_back(world_entry(w));
    }
    const std::string what = std::to_string(worlds.size()) + (worlds.size() == 1 ? " world was" : " worlds were") +
                             (sure ? " last saved with things from mods in it (" : " last saved with things from mods in it, or may have been (") + names + ")";
    const std::vector<Listed> backups = keeping_copies(env.root, {"*"}, false);  // a start without mods loses every mod's things
    bool covered = true;
    for (const World& w : worlds) {
        const fs::path dir = copied_before(env, backups, w.file, guid_key(w.header.world));
        covered = covered && !dir.empty();
        if (r.folder.empty()) r.folder = dir;
    }
    if (covered) {
        r.outcome = Outcome::Done;
        say(env, Level::Info, start + "; " + what + ", already copied as now in " + native8(r.folder));
        return r;
    }
    r.folder.clear();
    // the worlds at risk with Kiln's records of them, and beside them what is no world (the characters, whose bags lose
    // mods' items the same way). A server's save folder can be its whole game folder: only the worlds of it.
    std::vector<File> files;
    uint64_t bytes = 0;
    for (File& f : all) {
        bool take = false;
        if (f.label == "kiln-characters") take = true;
        else if (f.label.rfind("kiln-", 0) == 0) {
            const std::string id = guid_key(first_segment(f.rel));
            take = id.empty() || ids.count(id) != 0;
        } else {
            const std::string name = last_segment(f.rel);
            take = std::any_of(worlds.begin(), worlds.end(), [&](const World& w) { return w.file.label == f.label && w.file.rel == f.rel; }) ||
                   (f.label != "savegame" && !world_name(name) && name.find(".ksd.backup-") == std::string::npos);
        }
        if (!take) continue;
        bytes += f.size;
        files.push_back(std::move(f));
    }
    std::vector<File> world_files;
    if (!list_world_files(env, &ids, &world_files, &bytes, files.size(), &why)) return failed(why);
    r.files = files.size() + world_files.size();
    r.bytes = bytes;
    if (!fits(env, bytes, &r)) {
        say(env, Level::Warn, start + "; " + what + ", and they are NOT copied: " + r.why +
                                  ". Loading one can remove those things for good; copy your saves yourself first");
        return r;
    }
    const json extra{{"withoutMods", without_mods},
                     {"note", std::string("Made before a start without mods. Things from mods ") + (sure ? "were in: " : "were, or may have been, in: ") + names},
                     {"missingContent", {{"worlds", recorded}}}};
    std::string id;
    if (!write_backup(env, files, world_files, bytes, "no-mods", extra, {}, &id, &why)) return failed(why);
    r.folder = env.root / id;
    r.outcome = Outcome::Made;
    say(env, Level::Warn, start + "; " + what + ". Loading one now removes them from it, so your saves were copied first: " +
                              std::to_string(r.files) + " files (" + size_text(bytes) + ") in " + native8(r.folder) +
                              "; the launcher's Backups list has them");
    const std::string left = prune_missing(env, id);
    if (!left.empty()) say(env, Level::Warn, "older copies of these worlds could not be deleted: " + left);
    return r;
}

// Where `file` lies in the save folders: its label and the path in it. A folder is found by its identity, not its
// spelling (Proton names one folder through C: and through Z:).
bool place_of(const Env& env, const fs::path& file, std::string* label, std::string* rel) {
    std::string below = u8(file.filename().u8string());
    fs::path dir = file.parent_path();
    for (int up = 0; up < 8 && !dir.empty(); ++up) {
        for (const Folder& f : env.folders)
            if (f.label.rfind("kiln-", 0) != 0 && (up == 0 || f.recursive) && followed_dir(f.path) && same_place(dir, f.path)) {
                *label = f.label;
                *rel = below;
                return true;
            }
        if (dir.parent_path() == dir) break;
        below = u8(dir.filename().u8string()) + "/" + below;
        dir = dir.parent_path();
    }
    return false;
}

Result run_world_inner(const Env& env, const WorldCopy& w) {
    const std::string name = native8(w.file.filename());
    const auto fail = [&](const std::string& why) {
        say(env, Level::Error, name + " is NOT copied: " + why);
        return refused(Outcome::Failed, why);
    };
    if (!env.options.enabled) {
        say(env, Level::Info, name + " is not copied, kiln.json new_build_backup.enabled is false");
        return refused(Outcome::Off, {});
    }
    World at;
    if (!place_of(env, w.file, &at.file.label, &at.file.rel)) return fail(native8(w.file) + " is in none of the game's save folders Kiln knows");
    if (!rel_ok(at.file.rel)) return fail(native8(w.file) + ": a file name the launcher's restore refuses");
    at.file.src = w.file;
    std::string key = guid_key(w.world);
    uint32_t revision = w.revision;
    if (key.empty()) {
        // Kiln could not tell which world the game loaded, only its file: the file says it, and Kiln's record of that save
        // whether it holds things from mods. Nothing recorded: there is nothing the copy would keep.
        if (!w.world.empty()) return fail("\"" + w.world + "\" is no world's id");
        WorldHeader h;
        if (!read_world_header(w.file, &h)) return fail(native8(w.file) + " is no world file that can be read");
        const Folder* kept = folder_of(env, "kiln-worlds");
        if (!kept || recorded_mod_content(kept->path, h) == Recorded::No) {
            say(env, Level::Info, name + " is not copied: Kiln has no record of things from mods in its save (revision " + std::to_string(h.revision) + ")");
            return refused(Outcome::Nothing, {});
        }
        key = guid_key(h.world);
        revision = h.revision;
    }
    // the bytes the game loaded, not a later save of it
    const auto same_save = [&](const fs::path& file, std::string* why) {
        WorldHeader h;
        if (!read_world_header(file, &h)) return *why = native8(file) + " is no world file that can be read", false;
        if (guid_key(h.world) != key || h.revision != revision || (w.unix_s != 0 && h.unix_s != w.unix_s))
            return *why = native8(file) + " is not the save the game loaded any more (revision " + std::to_string(h.revision) + ", loaded " +
                          std::to_string(revision) + ")",
                   false;
        at.header = h;
        return true;
    };
    std::string why;
    if (!same_save(w.file, &why)) return fail(why);
    if (w.unknown && !w.world.empty()) {
        // Kiln.Content could not judge the world: Kiln's record of this save says whether it holds things from mods, as for a
        // world it could not tell apart. Nothing recorded: nothing from mods to keep (a world without mods is not copied at
        // every start, nor kept for good as the first copy Kiln could not judge)
        const Folder* kept = folder_of(env, "kiln-worlds");
        if (!kept || recorded_mod_content(kept->path, at.header) == Recorded::No) {
            say(env, Level::Info, name + " is not copied: Kiln has no record of things from mods in its save (revision " + std::to_string(revision) + ")");
            return refused(Outcome::Nothing, {});
        }
    }
    std::error_code ec;
    at.file.size = fs::file_size(w.file, ec);
    if (ec) return fail(native8(w.file) + " cannot be read (" + ec.message() + ")");
    fs::create_directories(env.root, ec);
    if (ec) return fail(native8(env.root) + " cannot be created (" + ec.message() + ")");
    const FolderLock lock(env.root / ".lock");
    if (lock.state() == FolderLock::State::Busy)
        return fail("the launcher is restoring a backup of these saves (it holds " + native8(env.root / ".lock") + ")");
    Result r;
    if (const fs::path before = copied_before(env, keeping_copies(env.root, mods_of(w.missing), w.unknown), at.file, key); !before.empty()) {
        r.outcome = Outcome::Done;
        r.folder = before;
        say(env, Level::Info, name + " is already copied as the game loaded it in " + native8(before));
        return r;
    }
    json mc{{"worlds", json::array({world_entry(at)})}, {"missing", w.missing}};
    if (w.unknown) mc["unknown"] = true;
    const json extra{{"note", w.note.empty() ? json(nullptr) : json(w.note)}, {"missingContent", std::move(mc)}};
    Env records = env;  // Kiln's records of this world only (the characters are not the world's)
    std::erase_if(records.folders, [](const Folder& f) { return f.label.rfind("kiln-", 0) != 0 || f.label == "kiln-characters"; });
    std::string id;
    // Kiln's own records may be written while this runs (a service that saves its table at the world's load): then once more
    const std::set<std::string> one_world{key};
    for (int attempt = 1;; ++attempt) {
        std::vector<File> listed, files{at.file}, world_files;
        uint64_t ignored = 0, bytes = at.file.size;
        bool ok = list_files(records, &listed, &ignored, &why);
        if (ok) {
            for (File& f : listed)
                if (guid_key(first_segment(f.rel)) == key) {
                    bytes += f.size;
                    files.push_back(std::move(f));
                }
            ok = list_world_files(env, &one_world, &world_files, &bytes, files.size(), &why);
        }
        if (ok) {
            r.files = files.size() + world_files.size();
            r.bytes = bytes;
            if (!fits(env, bytes, &r)) {
                say(env, Level::Warn, name + " is NOT copied: " + r.why);
                return r;
            }
            ok = write_backup(env, files, world_files, bytes, "missing-mods", extra,
                              // The game writes a world in place: it empties the file, then writes it from the start (docs/re/saves.md).
                              // A copy its save overtook could hold some of both, so the copy has to be the save that was loaded, and
                              // the file has to read the same a second time, whoever writes it and however (Steam has its own way).
                              [&](const json& entries, const fs::path& partial, std::string* reason) {
                                  if (!same_save(partial / p8(at.file.label) / p8(at.file.rel), reason)) return false;
                                  if (entries[0]["sha256"] != source_sha256(w.file)) return *reason = native8(w.file) + " changed while it was copied", false;
                                  return true;
                              },
                              &id, &why);
        }
        if (ok) break;
        std::string ended;
        if (attempt == 3 || !same_save(w.file, &ended)) return fail(why);
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
    }
    r.folder = env.root / id;
    r.outcome = Outcome::Made;
    say(env, Level::Info, name + " (revision " + std::to_string(revision) + ") and Kiln's records of it are copied: " + std::to_string(r.files) +
                              " files (" + size_text(r.bytes) + ") in " + native8(r.folder));
    const std::string left = prune_missing(env, id);
    if (!left.empty()) say(env, Level::Warn, "older copies of this world could not be deleted: " + left);
    return r;
}

}  // namespace

const char* outcome_name(Outcome o) {
    switch (o) {
        case Outcome::Off: return "off";
        case Outcome::Done: return "done";
        case Outcome::Nothing: return "nothing";
        case Outcome::Made: return "made";
        case Outcome::TooBig: return "too-big";
        case Outcome::NoRoom: return "no-room";
        case Outcome::Failed: return "failed";
    }
    return "failed";
}

bool rel_ok(const std::string& rel) {
    if (rel.empty() || rel.find_first_of(std::string_view("\\:\0", 3)) != std::string::npos) return false;
    size_t at = 0;
    while (true) {
        const size_t slash = rel.find('/', at);
        const std::string_view seg = std::string_view(rel).substr(at, slash == std::string::npos ? std::string::npos : slash - at);
        if (seg.empty() || seg == "." || seg == ".." || seg.back() == '.' || seg.back() == ' ') return false;
        if (slash == std::string::npos) return true;
        at = slash + 1;
    }
}

std::string stamp(std::time_t t) {
    const std::tm g = utc_tm(t);
    char b[32];
    std::snprintf(b, sizeof b, "%04d%02d%02dT%02d%02d%02dZ", g.tm_year + 1900, g.tm_mon + 1, g.tm_mday, g.tm_hour, g.tm_min, g.tm_sec);
    return b;
}

std::string rfc3339(std::time_t t) {
    const std::tm g = utc_tm(t);
    char b[32];
    std::snprintf(b, sizeof b, "%04d-%02d-%02dT%02d:%02d:%02dZ", g.tm_year + 1900, g.tm_mon + 1, g.tm_mday, g.tm_hour, g.tm_min, g.tm_sec);
    return b;
}

// A copy never ends the start or the load that asked for it: an exception is its failure only.
template <class Copy>
static Result guarded(const Env& env, const char* next, Copy&& copy) {
    Result r;
    r.outcome = Outcome::Failed;
    try {
        return copy();
    } catch (const std::exception& e) {
        r.why = e.what();
        say(env, Level::Error, std::string("not made: ") + e.what() + next);
    } catch (...) {
        r.why = "an unexpected error";
    }
    return r;
}

Result run(const Env& env) {
    return guarded(env, "; the next start tries again", [&] { return run_inner(env); });
}
Result run_idle(const Env& env, const std::string& without_mods, const std::string& why) {
    return guarded(env, "", [&] { return run_idle_inner(env, without_mods, why); });
}
Result run_world(const Env& env, const WorldCopy& w) {
    return guarded(env, "", [&] { return run_world_inner(env, w); });
}

bool read_world_header(const std::filesystem::path& file, WorldHeader* out) {
    unsigned char h[36];
    Source in(file);
    size_t got = 0;
    if (!in.open() || !in.read(reinterpret_cast<char*>(h), sizeof h, &got) || got != sizeof h || std::memcmp(h, "SV2C", 4) != 0) return false;
    const unsigned char* g = h + 12;  // the GUID in Windows byte order (docs/re/saves.md)
    char text[40];
    std::snprintf(text, sizeof text, "%02x%02x%02x%02x-%02x%02x-%02x%02x-%02x%02x-%02x%02x%02x%02x%02x%02x", g[3], g[2], g[1], g[0], g[5], g[4],
                  g[7], g[6], g[8], g[9], g[10], g[11], g[12], g[13], g[14], g[15]);
    const auto u32 = [&](size_t at) { return uint32_t{h[at]} | uint32_t{h[at + 1]} << 8 | uint32_t{h[at + 2]} << 16 | uint32_t{h[at + 3]} << 24; };
    out->world = text;
    out->revision = u32(28);
    out->unix_s = u32(32);
    return true;
}

std::vector<Folder> server_folders(const std::filesystem::path& game) {
    fs::path save = game / "savegame";
    std::ifstream in(game / "enshrouded_server.json", std::ios::binary);
    if (in) {
        const json cfg = json::parse(in, nullptr, false);
        if (cfg.is_object() && cfg.contains("saveDirectory") && cfg["saveDirectory"].is_string()) {
            const fs::path d = p8(cfg["saveDirectory"].get<std::string>());
            save = d.is_absolute() ? d : game / d;
        }
    }
    std::vector<Folder> out{{"savegame", save.lexically_normal(), true}};
    for (Folder& f : kiln_world_folders(game)) out.push_back(std::move(f));
    return out;
}

std::vector<Folder> client_folders(const std::filesystem::path& game, const std::vector<std::filesystem::path>& steam_roots,
                                   const std::string& app_id, const std::filesystem::path& saved_games) {
    std::vector<Folder> out;
    if (all_digits(app_id) && app_id.find_first_not_of('0') != std::string::npos) {
        for (const fs::path& root : steam_roots) {
            std::vector<fs::path> users;
            std::error_code ec;
            for (fs::directory_iterator it(root / "userdata", ec), end; !ec && it != end; it.increment(ec)) users.push_back(it->path());
            std::sort(users.begin(), users.end());
            for (const fs::path& u : users) {
                const std::string id = u8(u.filename().u8string());
                if (!all_digits(id)) continue;
                const fs::path remote = (u / p8(app_id) / "remote").lexically_normal();
                const std::string label = "steam-" + id;
                if (followed_dir(remote) && std::none_of(out.begin(), out.end(), [&](const Folder& f) { return f.label == label; }))
                    out.push_back({label, remote, false});
            }
        }
    }
    if (!saved_games.empty()) {
        const fs::path locals[] = {saved_games / "keen games" / "Enshrouded", saved_games / "Enshrouded"};
        for (size_t i = 0; i < 2; ++i)
            if (followed_dir(locals[i])) out.push_back({i == 0 ? "local" : "local" + std::to_string(i + 1), locals[i].lexically_normal(), true});
    }
    const fs::path data = game / "kiln" / "data";
    if (followed_dir(data / "characters")) out.push_back({"kiln-characters", (data / "characters").lexically_normal(), true});
    for (Folder& f : kiln_world_folders(game))
        if (followed_dir(f.path)) out.push_back(std::move(f));
    return out;
}

}  // namespace kiln::save_backup
