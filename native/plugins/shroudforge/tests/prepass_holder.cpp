// SPDX-License-Identifier: MIT
// Test helper exe simulating a running kiln-prepass.exe holding prepass.lock + .kiln-eml.lock + an optional
// half-committed .shroudforge-stage/pending.json. Used by tests/prepass_wine_test.py under Wine.
#include <windows.h>

#include <cstdio>
#include <cstring>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <string>

#include "prepass_guard.h"

namespace fs = std::filesystem;

namespace {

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

uint64_t own_create_time() {
    FILETIME ct{}, et{}, kt{}, ut{};
    if (!GetProcessTimes(GetCurrentProcess(), &ct, &et, &kt, &ut)) return 0;
    return (static_cast<uint64_t>(ct.dwHighDateTime) << 32) | static_cast<uint64_t>(ct.dwLowDateTime);
}

HANDLE lock_exclusive(const fs::path& path) {
    std::error_code ec;
    fs::create_directories(path.parent_path(), ec);
    HANDLE h = CreateFileW(path.c_str(), GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return INVALID_HANDLE_VALUE;
    OVERLAPPED ov{};
    if (!LockFileEx(h, LOCKFILE_EXCLUSIVE_LOCK | LOCKFILE_FAIL_IMMEDIATELY, 0, MAXDWORD, MAXDWORD, &ov)) {
        CloseHandle(h);
        return INVALID_HANDLE_VALUE;
    }
    return h;
}

bool write_text(const fs::path& path, const std::string& body) {
    std::error_code ec;
    fs::create_directories(path.parent_path(), ec);
    auto tmp = path;
    tmp += L".tmp";
    {
        std::ofstream out(tmp, std::ios::binary | std::ios::trunc);
        if (!out) return false;
        out.write(body.data(), static_cast<std::streamsize>(body.size()));
        out.flush();
    }
    return MoveFileExW(tmp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH) != 0;
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc < 4) return 2;
    const fs::path game = fs::absolute(fs::path(argv[1]));
    const std::string stem = to_utf8(argv[2]);
    const std::string mode = to_utf8(argv[3]);  // coop | hung | finish-clean | kill-me
    const int64_t assets_completed_at = argc >= 5 ? std::stoll(to_utf8(argv[4])) : 0;

    std::error_code ec;
    const fs::path canonical = fs::canonical(game, ec);
    const fs::path root = ec ? game : canonical;

    HANDLE prepass_lock = lock_exclusive(root / ksf::prepass_guard::kLockRel);
    if (prepass_lock == INVALID_HANDLE_VALUE) return 10;
    HANDLE eml_lock = INVALID_HANDLE_VALUE;
    if (mode != "no-eml-lock") {
        eml_lock = lock_exclusive(root / L".kiln-eml.lock");
        if (eml_lock == INVALID_HANDLE_VALUE) {
            CloseHandle(prepass_lock);
            return 10;
        }
    }

    const std::wstring ev_name = to_wide(ksf::prepass_guard::stop_event_name_utf8(to_utf8(root.wstring())));
    HANDLE stop_ev = CreateEventW(nullptr, TRUE, FALSE, ev_name.c_str());

    ksf::prepass_guard::Record rec;
    rec.status = "running";
    rec.pid = GetCurrentProcessId();
    rec.create_time = own_create_time();
    rec.started_at = static_cast<int64_t>(std::time(nullptr));
    rec.target = stem;
    rec.side = stem == "enshrouded_server" ? "server" : "client";
    rec.host = "kiln-prepass";
    rec.kiln_version = "0.2.0-dev.33.30";
    write_text(root / ksf::prepass_guard::kStateRel, ksf::prepass_guard::serialize_record(rec));

    // For coop, hung, and kill-me modes, stage a half-committed pending.json and corrupt the live .kfc_resources
    // to prove settle() always repairs back to rollback bytes before the game starts.
    if (mode == "coop" || mode == "hung" || mode == "kill-me") {
        const fs::path stage = root / ("." + stem + ".shroudforge-stage");
        fs::create_directories(stage, ec);
        write_text(stage / (stem + ".kfc.rollback"), "ORIGINAL-KFC-BYTES");
        write_text(stage / (stem + ".kfc_resources.rollback"), "ORIGINAL-RESOURCES-BYTES");
        write_text(stage / "pending.json",
                   "[[\"" + stem + ".kfc_resources\",true],[\"" + stem + ".kfc\",true]]");
        write_text(root / (stem + ".kfc"), "ORIGINAL-KFC-BYTES");
        write_text(root / (stem + ".kfc_resources"), "HALF-WRITTEN-CORRUPT");
    }

    write_text(root / L"holder.ready", std::to_string(rec.pid) + "\n");

    const fs::path stop_file = root / ksf::prepass_guard::kStopRel;
    const auto deadline = GetTickCount64() + 30000;
    while (GetTickCount64() < deadline) {
        if (mode == "coop" || mode == "finish-clean") {
            const bool ev_signaled = stop_ev && WaitForSingleObject(stop_ev, 0) == WAIT_OBJECT_0;
            const bool file_signaled = fs::exists(stop_file, ec);
            if (ev_signaled || file_signaled) {
                if (mode == "finish-clean") {
                    rec.status = "done";
                    rec.applied = true;
                    rec.completed_at = assets_completed_at > 0 ? assets_completed_at : static_cast<int64_t>(std::time(nullptr));
                    rec.assets_completed_at = rec.completed_at;
                    rec.took_ms = 4200;
                    rec.mods = 2;
                    write_text(root / ksf::prepass_guard::kStateRel, ksf::prepass_guard::serialize_record(rec));
                    if (stop_ev) CloseHandle(stop_ev);
                    if (eml_lock != INVALID_HANDLE_VALUE) CloseHandle(eml_lock);
                    CloseHandle(prepass_lock);
                    return 0;
                }
                // Cooperative stop: release locks and exit cleanly with code 11 (leave stage for settle() to repair).
                if (stop_ev) CloseHandle(stop_ev);
                if (eml_lock != INVALID_HANDLE_VALUE) CloseHandle(eml_lock);
                CloseHandle(prepass_lock);
                return 11;
            }
        }
        Sleep(25);
    }

    if (stop_ev) CloseHandle(stop_ev);
    if (eml_lock != INVALID_HANDLE_VALUE) CloseHandle(eml_lock);
    CloseHandle(prepass_lock);
    return 0;
}
