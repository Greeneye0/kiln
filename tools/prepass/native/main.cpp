// SPDX-License-Identifier: MIT
// kiln-prepass.exe: runs Kiln's bundled ShroudForge startup asset pass outside the game (docs/kiln/shroudforge.md).
// Pure MIT C++20; dynamically loads shroudforge-runtime.dll from the game's installed Kiln runtime via LoadLibraryExW
// and calls shroudforge_prepare_ahead (the fork's kiln/abi/prepare_ahead.h).
//
// Exit codes:
//   0  done / already-applied / skipped (nothing left to do)
//  10  busy (game running or lock held)
//  11  canceled / stopped (prepass.stop, named stop event, or game started)
//   1  failed (or bad arguments)
#include <windows.h>
#include <psapi.h>
#include <tlhelp32.h>

#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

#include "contract.h"
#include "nlohmann/json.hpp"
#include "own_skip.h"
#include "pass_progress.h"
#include "prepass_guard.h"
#include "profile_gate.h"

namespace fs = std::filesystem;

namespace {

constexpr int kExitOk = 0;
constexpr int kExitFailed = 1;
constexpr int kExitBusy = 10;
constexpr int kExitCanceled = 11;

constexpr int32_t kAheadApplied = 1;
constexpr int32_t kAheadAlreadyApplied = 0;
constexpr int32_t kAheadCanceled = 2;
constexpr int32_t kAheadBusy = -1;
constexpr int32_t kAheadFailed = -2;

using PassProgressFn = void(__cdecl*)(const char*, const char*, const char*, uint32_t, uint32_t, void*);
using PassCancelFn = bool(__cdecl*)(void*);
using PrepareAheadFn = int32_t(__cdecl*)(const wchar_t*, const char*, PassProgressFn, PassCancelFn, void*, char*, size_t);
using SkipPackagesFn = bool(__cdecl*)(const wchar_t*);

std::string to_utf8(const std::wstring& w) {
    if (w.empty()) return {};
    const int n = WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), nullptr, 0, nullptr, nullptr);
    if (n <= 0) return {};
    std::string s(static_cast<size_t>(n), '\0');
    WideCharToMultiByte(CP_UTF8, 0, w.data(), static_cast<int>(w.size()), s.data(), n, nullptr, nullptr);
    return s;
}

std::wstring to_wide(std::string_view s) {
    if (s.empty()) return {};
    const int n = MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), nullptr, 0);
    if (n <= 0) return {};
    std::wstring w(static_cast<size_t>(n), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, s.data(), static_cast<int>(s.size()), w.data(), n);
    return w;
}

// Portable SHA-256 (FIPS 180-4) with zero external library dependencies.
class Sha256 {
    uint32_t h_[8] = {0x6a09e667u, 0xbb67ae85u, 0x3c6ef372u, 0xa54ff53au,
                      0x510e527fu, 0x9b05688cu, 0x1f83d9abu, 0x5be0cd19u};
    uint8_t buf_[64]{};
    size_t len_ = 0;
    uint64_t total_ = 0;

    static uint32_t rotr(uint32_t x, uint32_t n) { return (x >> n) | (x << (32 - n)); }

    void compress(const uint8_t b[64]) {
        static constexpr uint32_t k[64] = {
            0x428a2f98u, 0x71374491u, 0xb5c0fbcfu, 0xe9b5dba5u, 0x3956c25bu, 0x59f111f1u, 0x923f82a4u, 0xab1c5ed5u,
            0xd807aa98u, 0x12835b01u, 0x243185beu, 0x550c7dc3u, 0x72be5d74u, 0x80deb1feu, 0x9bdc06a7u, 0xc19bf174u,
            0xe49b69c1u, 0xefbe4786u, 0x0fc19dc6u, 0x240ca1ccu, 0x2de92c6fu, 0x4a7484aau, 0x5cb0a9dcu, 0x76f988dau,
            0x983e5152u, 0xa831c66du, 0xb00327c8u, 0xbf597fc7u, 0xc6e00bf3u, 0xd5a79147u, 0x06ca6351u, 0x14292967u,
            0x27b70a85u, 0x2e1b2138u, 0x4d2c6dfcu, 0x53380d13u, 0x650a7354u, 0x766a0abbu, 0x81c2c92eu, 0x92722c85u,
            0xa2bfe8a1u, 0xa81a664bu, 0xc24b8b70u, 0xc76c51a3u, 0xd192e819u, 0xd6990624u, 0xf40e3585u, 0x106aa070u,
            0x19a4c116u, 0x1e376c08u, 0x2748774cu, 0x34b0bcb5u, 0x391c0cb3u, 0x4ed8aa4au, 0x5b9cca4fu, 0x682e6ff3u,
            0x748f82eeu, 0x78a5636fu, 0x84c87814u, 0x8cc70208u, 0x90befffau, 0xa4506cebu, 0xbef9a3f7u, 0xc67178f2u};
        uint32_t w[64];
        for (int i = 0; i < 16; ++i) {
            w[i] = (uint32_t(b[i * 4]) << 24) | (uint32_t(b[i * 4 + 1]) << 16) | (uint32_t(b[i * 4 + 2]) << 8) |
                   uint32_t(b[i * 4 + 3]);
        }
        for (int i = 16; i < 64; ++i) {
            const uint32_t s0 = rotr(w[i - 15], 7) ^ rotr(w[i - 15], 18) ^ (w[i - 15] >> 3);
            const uint32_t s1 = rotr(w[i - 2], 17) ^ rotr(w[i - 2], 19) ^ (w[i - 2] >> 10);
            w[i] = w[i - 16] + s0 + w[i - 7] + s1;
        }
        uint32_t a = h_[0], b0 = h_[1], c = h_[2], d = h_[3], e = h_[4], f = h_[5], g = h_[6], h = h_[7];
        for (int i = 0; i < 64; ++i) {
            const uint32_t s1 = rotr(e, 6) ^ rotr(e, 11) ^ rotr(e, 25);
            const uint32_t ch = (e & f) ^ ((~e) & g);
            const uint32_t t1 = h + s1 + ch + k[i] + w[i];
            const uint32_t s0 = rotr(a, 2) ^ rotr(a, 13) ^ rotr(a, 22);
            const uint32_t maj = (a & b0) ^ (a & c) ^ (b0 & c);
            const uint32_t t2 = s0 + maj;
            h = g;
            g = f;
            f = e;
            e = d + t1;
            d = c;
            c = b0;
            b0 = a;
            a = t1 + t2;
        }
        h_[0] += a;
        h_[1] += b0;
        h_[2] += c;
        h_[3] += d;
        h_[4] += e;
        h_[5] += f;
        h_[6] += g;
        h_[7] += h;
    }

public:
    void update(const uint8_t* data, size_t n) {
        total_ += n;
        size_t i = 0;
        if (len_ > 0) {
            const size_t take = std::min(n, 64 - len_);
            std::memcpy(buf_ + len_, data, take);
            len_ += take;
            i += take;
            if (len_ == 64) {
                compress(buf_);
                len_ = 0;
            }
        }
        while (i + 64 <= n) {
            compress(data + i);
            i += 64;
        }
        if (i < n) {
            len_ = n - i;
            std::memcpy(buf_, data + i, len_);
        }
    }

    std::string hex() {
        const uint64_t bits = total_ * 8;
        const uint8_t one = 0x80;
        update(&one, 1);
        const uint8_t zero = 0;
        while (len_ != 56) update(&zero, 1);
        uint8_t tail[8];
        for (int i = 0; i < 8; ++i) tail[i] = static_cast<uint8_t>((bits >> (56 - i * 8)) & 0xffu);
        update(tail, 8);
        static constexpr char kHex[] = "0123456789abcdef";
        std::string out;
        out.reserve(64);
        for (uint32_t v : h_) {
            for (int s = 28; s >= 0; s -= 4) out.push_back(kHex[(v >> s) & 0xfu]);
        }
        return out;
    }
};

std::wstring stop_event_name(const fs::path& canonical_game) {
    return to_wide(ksf::prepass_guard::stop_event_name_utf8(to_utf8(canonical_game.wstring())));
}

bool inside_root(const fs::path& p, const fs::path& root) {
    auto pi = p.begin();
    for (auto ri = root.begin(); ri != root.end(); ++ri, ++pi) {
        if (pi == p.end() || _wcsicmp(pi->c_str(), ri->c_str())) return false;
    }
    for (; pi != p.end(); ++pi) {
        const auto part = pi->native();
        if (part == L".." || part.find(L':') != std::wstring::npos) return false;
    }
    return true;
}

bool safe_path(const fs::path& p, const fs::path& root) {
    auto base = root, full = p;
    while (base != base.root_path() && !base.empty() && base.filename().empty()) base = base.parent_path();
    while (full != full.root_path() && !full.empty() && full.filename().empty()) full = full.parent_path();
    if (!full.is_absolute() || !base.is_absolute() || !inside_root(full, base)) return false;
    for (auto part = full; !part.empty();) {
        const DWORD a = GetFileAttributesW(part.c_str());
        if (a == INVALID_FILE_ATTRIBUTES || (a & FILE_ATTRIBUTE_REPARSE_POINT)) return false;
        if (!_wcsicmp(part.c_str(), base.c_str())) break;
        const auto parent = part.parent_path();
        if (parent == part) return false;
        part = parent;
    }
    std::error_code ec;
    const auto resolved_root = fs::canonical(base, ec);
    if (ec) return false;
    const auto resolved = fs::canonical(full, ec);
    return !ec && inside_root(resolved, resolved_root);
}

bool win_atomic_replace(const fs::path& src, const fs::path& dst) {
    return MoveFileExW(src.c_str(), dst.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
}

bool write_json_atomic(const fs::path& path, const std::string& content) {
    std::error_code ec;
    if (path.has_parent_path()) fs::create_directories(path.parent_path(), ec);
    auto tmp = path;
    tmp += L".tmp";
    HANDLE h = CreateFileW(tmp.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS,
                           FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    bool ok = true;
    const char* p = content.data();
    size_t left = content.size();
    while (left > 0) {
        const DWORD chunk = static_cast<DWORD>(std::min<size_t>(left, 1u << 20));
        DWORD written = 0;
        if (!WriteFile(h, p, chunk, &written, nullptr) || written == 0) {
            ok = false;
            break;
        }
        p += written;
        left -= written;
    }
    if (ok && !FlushFileBuffers(h)) ok = false;
    CloseHandle(h);
    if (!ok || !win_atomic_replace(tmp, path)) {
        fs::remove(tmp, ec);
        return false;
    }
    return true;
}

std::string read_text(const fs::path& p) {
    std::ifstream in(p, std::ios::binary);
    if (!in) return {};
    return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

fs::path sf_directory(const fs::path& game, const char* key, const char* fallback) {
    try {
        const auto text = read_text(game / L"shroudforge" / L"config" / L"modloader-config.json");
        if (!text.empty()) {
            const auto doc = nlohmann::json::parse(text);
            if (const auto paths = doc.find("paths"); paths != doc.end() && paths->is_object()) {
                if (const auto v = paths->find(key); v != paths->end() && v->is_string()) {
                    const auto configured = fs::path(to_wide(v->get<std::string>()));
                    if (!configured.empty()) return configured.is_absolute() ? configured : (game / configured);
                }
            }
        }
    } catch (...) {
    }
    return game / to_wide(fallback);
}

void seed_profiles(const fs::path& game, const fs::path& src) {
    const auto dst = sf_directory(game, "runtime", "shroudforge/runtime") / L"profiles";
    std::error_code ec;
    if (!safe_path(src, src)) return;
    for (auto it = fs::recursive_directory_iterator(src, ec); !ec && it != fs::recursive_directory_iterator();
         it.increment(ec)) {
        if (!it->is_regular_file(ec) || !safe_path(it->path(), src)) continue;
        const auto rel = it->path().lexically_relative(src);
        if (rel.empty() || rel.is_absolute()) continue;
        const auto target = dst / rel;
        auto parent = target.parent_path();
        while (!parent.empty() && !fs::exists(parent, ec)) parent = parent.parent_path();
        if (parent.empty() || (inside_root(parent, dst) && !safe_path(parent, dst))) continue;
        if (fs::exists(target, ec)) continue;
        fs::create_directories(target.parent_path(), ec);
        if (ec || !safe_path(target.parent_path(), dst)) continue;
        fs::copy_file(it->path(), target, ec);
    }
}

// Compute PE64 identity (sha256, TimeDateStamp, SizeOfImage) directly from <game>/<stem>.exe on disk.
std::optional<ksf::profile_gate::Image> inspect_exe_image(const fs::path& exe_path, const std::string& file_name) {
    std::ifstream in(exe_path, std::ios::binary);
    if (!in) return std::nullopt;
    Sha256 sha;
    std::vector<uint8_t> head;
    head.reserve(65536);
    uint8_t buf[65536];
    while (in) {
        in.read(reinterpret_cast<char*>(buf), sizeof buf);
        const auto got = static_cast<size_t>(in.gcount());
        if (got == 0) break;
        sha.update(buf, got);
        if (head.size() < 65536) {
            const size_t keep = std::min(got, 65536 - head.size());
            head.insert(head.end(), buf, buf + keep);
        }
    }
    ksf::profile_gate::Image img;
    img.target = file_name;
    img.sha256 = sha.hex();
    if (head.size() >= sizeof(IMAGE_DOS_HEADER)) {
        IMAGE_DOS_HEADER dos{};
        std::memcpy(&dos, head.data(), sizeof dos);
        if (dos.e_magic == IMAGE_DOS_SIGNATURE && dos.e_lfanew > 0 &&
            static_cast<size_t>(dos.e_lfanew) + sizeof(IMAGE_NT_HEADERS64) <= head.size()) {
            IMAGE_NT_HEADERS64 nt{};
            std::memcpy(&nt, head.data() + dos.e_lfanew, sizeof nt);
            if (nt.Signature == IMAGE_NT_SIGNATURE && nt.OptionalHeader.Magic == IMAGE_NT_OPTIONAL_HDR64_MAGIC) {
                img.timestamp = nt.FileHeader.TimeDateStamp;
                img.size = nt.OptionalHeader.SizeOfImage;
            }
        }
    }
    return img;
}

bool game_process_running_in(const fs::path& canonical_game) {
    HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
    if (snap == INVALID_HANDLE_VALUE) return true;  // fail safe: cannot verify stopped
    PROCESSENTRY32W entry{};
    entry.dwSize = sizeof entry;
    bool running = false;
    if (Process32FirstW(snap, &entry)) {
        do {
            if (_wcsicmp(entry.szExeFile, L"enshrouded.exe") != 0 &&
                _wcsicmp(entry.szExeFile, L"enshrouded_server.exe") != 0)
                continue;
            HANDLE proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, entry.th32ProcessID);
            if (!proc) continue;
            wchar_t path_buf[32768]{};
            DWORD len = 32768;
            const bool ok = QueryFullProcessImageNameW(proc, 0, path_buf, &len) != 0;
            CloseHandle(proc);
            if (!ok) continue;
            std::error_code ec;
            const auto parent = fs::canonical(fs::path(std::wstring(path_buf, len)).parent_path(), ec);
            if (!ec && _wcsicmp(parent.c_str(), canonical_game.c_str()) == 0) {
                running = true;
                break;
            }
        } while (Process32NextW(snap, &entry));
    }
    CloseHandle(snap);
    return running;
}

struct FileLock {
    HANDLE handle = INVALID_HANDLE_VALUE;
    ~FileLock() { release(); }
    void release() {
        if (handle != INVALID_HANDLE_VALUE) {
            OVERLAPPED ov{};
            UnlockFileEx(handle, 0, MAXDWORD, MAXDWORD, &ov);
            CloseHandle(handle);
            handle = INVALID_HANDLE_VALUE;
        }
    }
    bool acquire(const fs::path& path) {
        std::error_code ec;
        if (path.has_parent_path()) fs::create_directories(path.parent_path(), ec);
        const DWORD attrs = GetFileAttributesW(path.c_str());
        if (attrs != INVALID_FILE_ATTRIBUTES &&
            (attrs & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)))
            return false;
        HANDLE h = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                               OPEN_ALWAYS, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
        if (h == INVALID_HANDLE_VALUE) return false;
        BY_HANDLE_FILE_INFORMATION info{};
        OVERLAPPED ov{};
        if (!GetFileInformationByHandle(h, &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
            !LockFileEx(h, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, MAXDWORD, MAXDWORD, &ov)) {
            CloseHandle(h);
            return false;
        }
        handle = h;
        return true;
    }
};

uint64_t own_creation_time() {
    FILETIME create{}, exit_t{}, kernel{}, user{};
    if (!GetProcessTimes(GetCurrentProcess(), &create, &exit_t, &kernel, &user)) return 0;
    return (static_cast<uint64_t>(create.dwHighDateTime) << 32) | create.dwLowDateTime;
}

// Collects EML off-folders in addition to ShroudForge off-folders (matching kiln-eml's stand_aside skip list).
std::vector<std::string> collect_host_skips(const fs::path& game, bool server, const std::vector<std::string>& extra) {
    std::vector<std::string> out = extra;
    const auto add_unique = [&](const std::string& id) {
        if (!id.empty() && std::find(out.begin(), out.end(), id) == out.end()) out.push_back(id);
    };
    const auto profile_text = read_text(game / L"kiln" / L"profile.json");
    if (profile_text.empty()) return out;
    const auto profile = nlohmann::json::parse(profile_text, nullptr, false);
    if (profile.is_discarded() || !profile.is_object()) return out;
    const auto mods = sf_directory(game, "mods", "mods");
    const auto kiln = game / L"kiln";
    for (const auto& f : ksf::profile_off_folders(profile, mods, kiln, server)) add_unique(f.package);
    // Also skip off EML entries in profile.json that are not enabled elsewhere, matching kiln-eml's aside_outcome().
    if (const auto lists = profile.find("mods"); lists != profile.end() && lists->is_object()) {
        if (const auto eml = lists->find("eml"); eml != lists->end() && eml->is_array()) {
            nlohmann::json synthetic = profile;
            synthetic["mods"]["shroudforge"] = *eml;
            // Preserve enabled shroudforge entries inside "eml" so profile_off_folders treats them as on.
            if (const auto sf = lists->find("shroudforge"); sf != lists->end() && sf->is_array())
                synthetic["mods"]["eml"] = *sf;
            for (const auto& f : ksf::profile_off_folders(synthetic, mods, kiln, server)) add_unique(f.package);
        }
    }
    return out;
}

HMODULE load_runtime_dll(const fs::path& dll) {
    if (!safe_path(dll, dll.parent_path())) return nullptr;
    HMODULE h = LoadLibraryExW(dll.c_str(), nullptr, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!h) return nullptr;
    wchar_t actual[32768]{};
    const DWORD n = GetModuleFileNameW(h, actual, 32768);
    std::error_code ec;
    if (!n || n == 32768 || !fs::equivalent(dll, actual, ec)) {
        FreeLibrary(h);
        return nullptr;
    }
    return h;
}

struct RunCtx {
    std::atomic<bool>* stop = nullptr;
    ksf::pass_progress::Counter* counter = nullptr;
};

void __cdecl on_progress(const char* stage, const char* mod_id, const char* mod_name, uint32_t current, uint32_t total,
                         void* user) {
    auto* ctx = static_cast<RunCtx*>(user);
    if (!ctx || !ctx->counter) return;
    ctx->counter->update(stage ? stage : "", mod_id ? mod_id : "", mod_name ? mod_name : "", current, total);
    const std::string line = ksf::pass_progress::to_json_line(ctx->counter->read());
    std::fwrite(line.data(), 1, line.size(), stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

bool __cdecl on_cancel(void* user) {
    auto* ctx = static_cast<RunCtx*>(user);
    return ctx && ctx->stop && ctx->stop->load(std::memory_order_relaxed);
}

template <class F, class R, class... A>
bool invoke_seh(F fn, R* out, A... args) {
    __try {
        *out = fn(args...);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

void print_result(const ksf::prepass_guard::Record& r) {
    nlohmann::json j = {
        {"type", "result"},
        {"status", r.status},
        {"applied", r.applied},
        {"tookMs", std::round(r.took_ms)},
        {"mods", r.mods},
        {"assetsCompletedAt", r.assets_completed_at},
        {"reason", r.reason},
    };
    const std::string line = j.dump(-1, ' ', false, nlohmann::json::error_handler_t::replace);
    std::fwrite(line.data(), 1, line.size(), stdout);
    std::fputc('\n', stdout);
    std::fflush(stdout);
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    // Lock DLL search order to System32 only before loading any dependency (prevents game-folder DLL hijacking).
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    SetDllDirectoryW(L"");

    fs::path game;
    fs::path runtime_dir;
    std::string side;
    std::string kiln_version;
    std::vector<std::string> extra_skips;
    bool skip_profile_gate = false;

    for (int i = 1; i < argc; ++i) {
        const std::wstring arg = argv[i];
        if (arg == L"--game" && i + 1 < argc) game = argv[++i];
        else if (arg == L"--side" && i + 1 < argc) side = to_utf8(argv[++i]);
        else if (arg == L"--runtime-dir" && i + 1 < argc) runtime_dir = argv[++i];
        else if (arg == L"--kiln-version" && i + 1 < argc) kiln_version = to_utf8(argv[++i]);
        else if (arg == L"--skip" && i + 1 < argc) extra_skips.push_back(to_utf8(argv[++i]));
        else if (arg == L"--no-profile-gate") skip_profile_gate = true;
        else {
            std::fprintf(stderr, "kiln-prepass: unknown argument\n");
            return kExitFailed;
        }
    }

    if (game.empty() || !game.is_absolute() || (side != "client" && side != "server")) {
        std::fprintf(stderr, "usage: kiln-prepass --game <abs-dir> --side <client|server> [--runtime-dir <dir>] [--kiln-version <ver>]\n");
        return kExitFailed;
    }

    const bool is_server = side == "server";
    const std::string stem = is_server ? "enshrouded_server" : "enshrouded";
    const std::string exe_name = stem + ".exe";

    std::error_code ec;
    const fs::path canonical_game = fs::canonical(game, ec);
    if (ec || !fs::is_directory(canonical_game, ec)) {
        std::fprintf(stderr, "kiln-prepass: game directory does not exist\n");
        return kExitFailed;
    }
    const fs::path exe_path = canonical_game / to_wide(exe_name);
    if (!fs::is_regular_file(exe_path, ec)) {
        std::fprintf(stderr, "kiln-prepass: missing %s in game directory\n", exe_name.c_str());
        return kExitFailed;
    }
    const fs::path bundled_runtime_dir = canonical_game / L"kiln" / L"plugins" / L"shroudforge";
    if (runtime_dir.empty()) {
        runtime_dir = bundled_runtime_dir;
    } else if (!safe_path(runtime_dir, bundled_runtime_dir)) {
        std::fprintf(stderr, "kiln-prepass: --runtime-dir must stay inside <game>/kiln/plugins/shroudforge\n");
        return kExitFailed;
    }

    ksf::prepass_guard::Record rec;
    rec.format = 1;
    rec.pid = GetCurrentProcessId();
    rec.create_time = own_creation_time();
    rec.started_at = static_cast<int64_t>(std::time(nullptr));
    rec.target = stem;
    rec.side = side;
    rec.host = "kiln-prepass";
    rec.kiln_version = kiln_version;

    const auto t0 = std::chrono::steady_clock::now();
    const auto elapsed_ms = [&]() {
        return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now() - t0).count();
    };

    if (game_process_running_in(canonical_game)) {
        rec.status = "busy";
        rec.reason = "game process is running";
        print_result(rec);
        return kExitBusy;
    }

    const fs::path lock_path = canonical_game / L"kiln" / L"state" / L"prepass.lock";
    const fs::path state_path = canonical_game / L"kiln" / L"state" / L"prepass.json";
    const fs::path stop_path = canonical_game / L"kiln" / L"state" / L"prepass.stop";
    const fs::path eml_lock_path = canonical_game / L".kiln-eml.lock";

    FileLock prepass_lock;
    if (!prepass_lock.acquire(lock_path)) {
        rec.status = "busy";
        rec.reason = "prepass.lock is held or cannot be opened";
        print_result(rec);
        return kExitBusy;
    }
    if (fs::exists(stop_path, ec)) {
        fs::remove(stop_path, ec);
        rec.status = "stopped";
        rec.completed_at = static_cast<int64_t>(std::time(nullptr));
        rec.reason = "stop requested before start";
        write_json_atomic(state_path, ksf::prepass_guard::serialize_record(rec));
        print_result(rec);
        return kExitCanceled;
    }

    FileLock eml_lock;
    if (!eml_lock.acquire(eml_lock_path)) {
        rec.status = "busy";
        rec.reason = ".kiln-eml.lock is held or cannot be opened";
        print_result(rec);
        return kExitBusy;
    }

    // Re-check game process and stop flag AFTER acquiring both locks (closes the start race window).
    if (game_process_running_in(canonical_game)) {
        rec.status = "busy";
        rec.reason = "game process started while acquiring locks";
        print_result(rec);
        return kExitBusy;
    }
    if (fs::exists(stop_path, ec)) {
        fs::remove(stop_path, ec);
        rec.status = "stopped";
        rec.completed_at = static_cast<int64_t>(std::time(nullptr));
        rec.reason = "stop requested while acquiring locks";
        write_json_atomic(state_path, ksf::prepass_guard::serialize_record(rec));
        print_result(rec);
        return kExitCanceled;
    }

    // Publish the "running" record and arm the stop watchdog BEFORE touching or repairing any game asset files,
    // so a game start during rollback recovery sees our live PID/createTime and stop event immediately.
    rec.status = "running";
    if (!write_json_atomic(state_path, ksf::prepass_guard::serialize_record(rec))) {
        rec.status = "failed";
        rec.reason = "could not write kiln/state/prepass.json (folder not writable or disk full)";
        print_result(rec);
        return kExitFailed;
    }

    const std::wstring ev_name = stop_event_name(canonical_game);
    HANDLE stop_event = CreateEventW(nullptr, TRUE, FALSE, ev_name.c_str());

    std::atomic<bool> stop_flag{false};
    std::atomic<bool> watch_done{false};
    std::thread watchdog([&] {
        while (!watch_done.load(std::memory_order_relaxed)) {
            std::error_code wec;
            if (fs::exists(stop_path, wec) ||
                (stop_event && WaitForSingleObject(stop_event, 0) == WAIT_OBJECT_0) ||
                game_process_running_in(canonical_game)) {
                stop_flag.store(true, std::memory_order_relaxed);
                break;
            }
            if (stop_event) {
                if (WaitForSingleObject(stop_event, 100) == WAIT_OBJECT_0) {
                    stop_flag.store(true, std::memory_order_relaxed);
                    break;
                }
            } else {
                Sleep(100);
            }
        }
    });

    auto finish_watchdog = [&] {
        watch_done.store(true, std::memory_order_relaxed);
        if (stop_event) SetEvent(stop_event);
        if (watchdog.joinable()) watchdog.join();
        if (stop_event) {
            CloseHandle(stop_event);
            stop_event = nullptr;
        }
    };

    const auto finish_with = [&](const char* status, int exit_code, const std::string& reason, bool applied = false) {
        finish_watchdog();
        rec.status = status;
        rec.applied = applied;
        rec.completed_at = static_cast<int64_t>(std::time(nullptr));
        rec.took_ms = elapsed_ms();
        rec.reason = reason;
        if (applied || std::strcmp(status, "already-applied") == 0) {
            const auto sf_state_path = sf_directory(canonical_game, "state", "shroudforge") / L"state.json";
            const auto sf_text = read_text(sf_state_path);
            const auto sf_doc = nlohmann::json::parse(sf_text, nullptr, false);
            if (!sf_doc.is_discarded() && sf_doc.is_object()) {
                if (const auto assets = sf_doc.find("assets"); assets != sf_doc.end() && assets->is_object()) {
                    if (const auto at = assets->find("completedAt"); at != assets->end() && at->is_number_integer())
                        rec.assets_completed_at = at->get<int64_t>();
                    if (const auto m = assets->find("mods"); m != assets->end() && m->is_array())
                        rec.mods = static_cast<int>(m->size());
                }
            }
        }
        write_json_atomic(state_path, ksf::prepass_guard::serialize_record(rec));
        if (stop_flag.load(std::memory_order_relaxed)) fs::remove(stop_path, ec);
        print_result(rec);
        return exit_code;
    };

    // Repair any leftover interrupted transaction from a previously killed pass.
    const auto repair = ksf::prepass_guard::recover_stage(canonical_game, stem, win_atomic_replace);
    if (!repair.ok) {
        return finish_with("failed", kExitFailed, "could not repair previous interrupted stage: " + repair.error);
    }
    if (stop_flag.load(std::memory_order_relaxed)) {
        return finish_with("stopped", kExitCanceled, "stop requested before starting asset pass");
    }

    // Seed bundled profiles (same as plugin.cpp) and run exact profile gate check.
    seed_profiles(canonical_game, runtime_dir / L"profiles");
    if (!skip_profile_gate) {
        const auto img = inspect_exe_image(exe_path, exe_name);
        if (!img || !ksf::profile_gate::known(*img)) {
            return finish_with("skipped", kExitOk, "could not read game executable identity");
        }
        const auto runtime_profiles = sf_directory(canonical_game, "runtime", "shroudforge/runtime") / L"profiles";
        const auto verdict = ksf::profile_gate::find({runtime_profiles, runtime_dir / L"profiles"}, *img);
        if (!verdict.exact) {
            return finish_with("skipped", kExitOk, ksf::profile_gate::off_reason(*img));
        }
    }

    // Verify version.json and load bundled shroudforge-runtime.dll.
    std::string sf_version;
    try {
        const auto vtext = read_text(runtime_dir / L"version.json");
        if (!vtext.empty()) sf_version = nlohmann::json::parse(vtext).value("version", std::string{});
    } catch (...) {
    }
    if (!ksf::supported_version(sf_version)) {
        return finish_with("skipped", kExitOk, "unsupported or missing ShroudForge runtime version: " + sf_version);
    }

    HMODULE runtime = load_runtime_dll(runtime_dir / L"shroudforge-runtime.dll");
    if (!runtime) {
        return finish_with("failed", kExitFailed,
                           "could not load shroudforge-runtime.dll (error " + std::to_string(GetLastError()) + ")");
    }
    const auto prepare_ahead =
        reinterpret_cast<PrepareAheadFn>(reinterpret_cast<void*>(GetProcAddress(runtime, "shroudforge_prepare_ahead")));
    if (!prepare_ahead) {
        FreeLibrary(runtime);
        return finish_with("skipped", kExitOk, "shroudforge-runtime.dll does not export shroudforge_prepare_ahead");
    }

    if (const auto skip_fn = reinterpret_cast<SkipPackagesFn>(
            reinterpret_cast<void*>(GetProcAddress(runtime, "shroudforge_host_skip_packages")))) {
        for (const auto& pkg : collect_host_skips(canonical_game, is_server, extra_skips)) {
            const std::wstring wpkg = to_wide(pkg);
            bool taken = false;
            invoke_seh(skip_fn, &taken, wpkg.c_str());
        }
    }

    ksf::pass_progress::Counter counter;
    counter.begin("prepare");
    RunCtx ctx{&stop_flag, &counter};
    char reason_buf[2048]{};
    int32_t rc = kAheadFailed;
    const std::wstring game_w = canonical_game.wstring();
    const bool ok_call = invoke_seh(prepare_ahead, &rc, game_w.c_str(), stem.c_str(), &on_progress, &on_cancel, &ctx,
                                    reason_buf, sizeof reason_buf);
    counter.end();
    reason_buf[sizeof reason_buf - 1] = '\0';
    FreeLibrary(runtime);

    if (!ok_call) {
        return finish_with("failed", kExitFailed, "shroudforge_prepare_ahead faulted");
    }
    switch (rc) {
        case kAheadApplied:
            return finish_with("done", kExitOk, reason_buf, true);
        case kAheadAlreadyApplied:
            return finish_with("already-applied", kExitOk, reason_buf, false);
        case kAheadCanceled:
            return finish_with("stopped", kExitCanceled,
                               reason_buf[0] ? std::string(reason_buf) : "pre-start pass stopped");
        case kAheadBusy:
            return finish_with("busy", kExitBusy,
                               reason_buf[0] ? std::string(reason_buf) : "game running or asset lock held");
        default:
            return finish_with("failed", kExitFailed,
                               reason_buf[0] ? std::string(reason_buf) : "shroudforge_prepare_ahead failed");
    }
}
