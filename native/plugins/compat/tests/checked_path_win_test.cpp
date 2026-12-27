// SPDX-License-Identifier: MIT
// Real-Windows NTFS ACL tests for kcompat::CheckedPath (../compat.h).
// Driven by checked_path_win_test.ps1 on native Windows (Wine does not enforce NTFS folder ACLs).
// Usage: checked_path_win_test.exe <temp-dir> <account-name>
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>

#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <string>
#include <vector>

// Inject only the final-name query results local NTFS cannot generate on demand.
// Every open, ACL, type check and containment comparison still runs in CheckedPath.
static DWORD first_error, second_error;
static unsigned normalized_calls, opened_calls;
static DWORD WINAPI query_name(HANDLE h, LPWSTR buf, DWORD size, DWORD flags) {
    if (flags == FILE_NAME_NORMALIZED) {
        const DWORD code = normalized_calls++ == 0 ? first_error : second_error;
        if (code) { SetLastError(code); return 0; }
    } else if (flags == FILE_NAME_OPENED) {
        ++opened_calls;
    }
    return GetFinalPathNameByHandleW(h, buf, size, flags);
}
#define GetFinalPathNameByHandleW query_name
#include "compat.h"
#undef GetFinalPathNameByHandleW

namespace fs = std::filesystem;

namespace {

int g_pass = 0;
int g_fail = 0;

void check(bool cond, const char* name, const std::string& detail = {}) {
    if (cond) {
        ++g_pass;
        std::printf("PASS: %s\n", name);
    } else {
        ++g_fail;
        std::printf("FAIL: %s%s%s\n", name, detail.empty() ? "" : " — ", detail.c_str());
    }
}

// A normal game process does not hold SeBackupPrivilege/SeRestorePrivilege; disable them in this
// test process so CreateFileW(..., FILE_FLAG_BACKUP_SEMANTICS) enforces NTFS ACLs like a game does.
void disable_backup_privileges() {
    HANDLE tok = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &tok)) return;
    for (const wchar_t* name : {L"SeBackupPrivilege", L"SeRestorePrivilege"}) {
        LUID luid{};
        if (LookupPrivilegeValueW(nullptr, name, &luid)) {
            TOKEN_PRIVILEGES tp{};
            tp.PrivilegeCount = 1;
            tp.Privileges[0].Luid = luid;
            tp.Privileges[0].Attributes = 0;
            AdjustTokenPrivileges(tok, FALSE, &tp, sizeof(tp), nullptr, nullptr);
        }
    }
    CloseHandle(tok);
}

int run_cmd(const std::wstring& cmdline) {
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    std::wstring mutable_cmd = cmdline;
    if (!CreateProcessW(nullptr, mutable_cmd.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
        return -1;
    }
    WaitForSingleObject(pi.hProcess, 30000);
    DWORD code = 1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return static_cast<int>(code);
}

int icacls(const fs::path& target, const std::wstring& args) {
    return run_cmd(L"icacls.exe \"" + target.wstring() + L"\" " + args + L" /Q");
}

bool make_junction(const fs::path& link, const fs::path& target) {
    return run_cmd(L"cmd.exe /D /C mklink /J \"" + link.wstring() + L"\" \"" + target.wstring() + L"\"") == 0;
}

bool make_file_symlink(const fs::path& link, const fs::path& target) {
    return CreateSymbolicLinkW(link.c_str(), target.c_str(), SYMBOLIC_LINK_FLAG_ALLOW_UNPRIVILEGED_CREATE) != 0 ||
           CreateSymbolicLinkW(link.c_str(), target.c_str(), 0) != 0;
}

void write_bytes(const fs::path& p, const char* data) {
    std::ofstream f(p, std::ios::binary | std::ios::trunc);
    f << data;
}

DWORD try_open_dir(const fs::path& p, DWORD access) {
    HANDLE h = CreateFileW(p.c_str(), access, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr, OPEN_EXISTING,
                           FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (h != INVALID_HANDLE_VALUE) {
        CloseHandle(h);
        return ERROR_SUCCESS;
    }
    return GetLastError();
}

struct ScopedCase {
    fs::path dir;
    std::wstring account;
    std::vector<fs::path> junctions;
    std::vector<fs::path> acl_paths;

    ScopedCase(const fs::path& base, const wchar_t* name, std::wstring acct)
        : dir(base / name), account(std::move(acct)) {
        std::error_code ec;
        fs::create_directories(dir, ec);
    }
    ~ScopedCase() {
        for (const auto& p : acl_paths) {
            icacls(p, L"/grant \"" + account + L":(OI)(CI)F\"");
            icacls(p, L"/reset");
        }
        for (auto it = junctions.rbegin(); it != junctions.rend(); ++it) {
            RemoveDirectoryW(it->c_str());
        }
        std::error_code ec;
        fs::remove_all(dir, ec);
        check(!ec, "remove ACL fixture", ec.message());
    }
};

struct Layout {
    fs::path user;
    fs::path steam;
    fs::path greeneye;
    fs::path mod;
    fs::path dll;
    fs::path outside;
    fs::path outside_dll;
};

Layout create_layout(ScopedCase& sc) {
    Layout l;
    l.user = sc.dir / L"user";
    l.steam = l.user / L"steam";
    l.greeneye = l.steam / L"game" / L"greeneye";
    l.mod = l.greeneye / L"mod";
    l.dll = l.mod / L"mod.dll";
    l.outside = sc.dir / L"outside";
    l.outside_dll = l.outside / L"escape.dll";
    fs::create_directories(l.mod / L"real_sub");
    fs::create_directories(l.outside);
    write_bytes(l.dll, "MZ");
    write_bytes(l.mod / L"real_sub" / L"inner.dll", "MZ");
    write_bytes(l.outside_dll, "MZ");
    return l;
}

void check_names(const Layout& l, DWORD root_error, DWORD file_error, bool retry, const char* label) {
    first_error = root_error;
    second_error = file_error;
    normalized_calls = opened_calls = 0;
    kcompat::CheckedPath cp;
    const bool ok = cp.open(l.mod, l.dll, true);
    check(ok == retry && normalized_calls == 2 && opened_calls == (retry ? 2u : 0u), label, cp.error);
    first_error = second_error = 0;
}

void run_refusal_checks(const char* label, ScopedCase& sc, const Layout& l) {
    const std::string pfx = std::string(label) + ": ";

    // Junction AT root
    const fs::path mod_junc = l.greeneye / L"mod_junc";
    if (make_junction(mod_junc, l.mod)) {
        sc.junctions.push_back(mod_junc);
        kcompat::CheckedPath cp;
        check(!cp.open(mod_junc, mod_junc / L"mod.dll", true) && cp.error == "symlink, junction or wrong file type",
              (pfx + "junction at root refused").c_str(), cp.error);
    } else {
        check(false, (pfx + "create junction at root").c_str(), "mklink /J failed");
    }

    // Junction BELOW root pointing outside
    const fs::path out_junc = l.mod / L"out_junc";
    if (make_junction(out_junc, l.outside)) {
        sc.junctions.push_back(out_junc);
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, out_junc / L"escape.dll", true) && cp.error == "symlink, junction or wrong file type",
              (pfx + "junction out of root refused").c_str(), cp.error);
    } else {
        check(false, (pfx + "create junction out of root").c_str(), "mklink /J failed");
    }

    // Junction BELOW root pointing inside root
    const fs::path in_junc = l.mod / L"in_junc";
    if (make_junction(in_junc, l.mod / L"real_sub")) {
        sc.junctions.push_back(in_junc);
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, in_junc / L"inner.dll", true) && cp.error == "symlink, junction or wrong file type",
              (pfx + "junction inside root refused").c_str(), cp.error);
    } else {
        check(false, (pfx + "create junction inside root").c_str(), "mklink /J failed");
    }

    // Parent traversal ("..")
    {
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, l.mod / L".." / L"mod" / L".." / L".." / L"outside" / L"escape.dll", true) &&
                  cp.error == "path outside mod folder",
              (pfx + ".. traversal refused").c_str(), cp.error);
    }

    // Alternate Data Stream (ADS) name
    {
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, fs::path(l.dll.wstring() + L":stream"), true) && cp.error == "unsafe path component",
              (pfx + "ADS name refused").c_str(), cp.error);
        kcompat::CheckedPath cp2;
        check(!cp2.open(l.mod, fs::path(l.dll.wstring() + L":$DATA"), true) && cp2.error == "unsafe path component",
              (pfx + "ADS $DATA name refused").c_str(), cp2.error);
    }

    // Trailing space component (device/path alias check)
    {
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, l.mod / L"sub " / L"mod.dll", true) && cp.error == "unsafe path component",
              (pfx + "trailing space component refused").c_str(), cp.error);
    }

    // File symlink pointing out of root (when OS allows unprivileged or elevated symlink creation)
    const fs::path file_link = l.mod / L"link_out.dll";
    if (make_file_symlink(file_link, l.outside_dll)) {
        kcompat::CheckedPath cp;
        check(!cp.open(l.mod, file_link, true) && cp.error == "symlink, junction or wrong file type",
              (pfx + "file symlink out of root refused").c_str(), cp.error);
        DeleteFileW(file_link.c_str());
    } else {
        std::printf("SKIP: %sfile symlink creation unavailable (error %lu)\n", pfx.c_str(), GetLastError());
    }
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc < 3) {
        std::fprintf(stderr, "usage: checked_path_win_test.exe <temp-dir> <account>\n");
        return 2;
    }
    disable_backup_privileges();

    const fs::path base(argv[1]);
    const std::wstring account(argv[2]);

    // (a) Unlistable ancestor: deny RD on T\user only (not inherited), allow S,X,RA,REA,RC,WDAC.
    {
        ScopedCase sc(base, L"case_a_deny_rd", account);
        const Layout l = create_layout(sc);
        sc.acl_paths.push_back(l.user);
        sc.acl_paths.push_back(l.steam);
        check(icacls(l.steam, L"/inheritance:d") == 0, "(a) decouple steam ACL inheritance");
        check(icacls(l.user, L"/inheritance:r /grant:r \"" + account + L":(S,X,RA,REA,RC,WDAC)\" /deny \"" + account + L":(RD)\"") == 0,
              "(a) set deny-RD ACL on T\\user");
        check(try_open_dir(l.user, GENERIC_READ) == ERROR_ACCESS_DENIED, "(a) precondition: GENERIC_READ on T\\user is denied (err 5)");
        check(try_open_dir(l.user, FILE_READ_ATTRIBUTES) == ERROR_SUCCESS, "(a) precondition: FILE_READ_ATTRIBUTES on T\\user succeeds");

        kcompat::CheckedPath cp_file;
        check(cp_file.open(l.mod, l.dll, true), "(a) CheckedPath accepts mod.dll below unlistable ancestor", cp_file.error);
        kcompat::CheckedPath cp_root;
        check(cp_root.open(l.mod, l.mod, false), "(a) CheckedPath accepts mod folder below unlistable ancestor", cp_root.error);
        kcompat::CheckedPath cp_sub;
        check(cp_sub.open(l.greeneye, l.mod, false), "(a) CheckedPath accepts subfolder below unlistable ancestor", cp_sub.error);

        // (c) Refusals still hold under unlistable ancestor (a)
        run_refusal_checks("(c-under-a)", sc, l);
    }

    // (b) Ancestor denying both GENERIC_READ and FILE_READ_ATTRIBUTES (only WDAC granted; traverse via SeChangeNotifyPrivilege).
    {
        ScopedCase sc(base, L"case_b_no_ra", account);
        const Layout l = create_layout(sc);
        sc.acl_paths.push_back(l.user);
        sc.acl_paths.push_back(l.steam);
        check(icacls(l.steam, L"/inheritance:d") == 0, "(b) decouple steam ACL inheritance");
        check(icacls(l.user, L"/inheritance:r /grant:r \"" + account + L":(WDAC)\"") == 0,
              "(b) set no-RD/no-RA ACL on T\\user");
        check(try_open_dir(l.user, GENERIC_READ) == ERROR_ACCESS_DENIED, "(b) precondition: GENERIC_READ on T\\user is denied (err 5)");
        check(try_open_dir(l.user, FILE_READ_ATTRIBUTES) == ERROR_ACCESS_DENIED,
              "(b) precondition: FILE_READ_ATTRIBUTES on T\\user is denied (err 5)");

        kcompat::CheckedPath cp_file;
        check(cp_file.open(l.mod, l.dll, true), "(b) CheckedPath accepts mod.dll with no FILE_READ_ATTRIBUTES on ancestor", cp_file.error);

        kcompat::CheckedPath cp_root;
        check(cp_root.open(l.mod, l.mod, false), "(b) CheckedPath accepts mod folder with no FILE_READ_ATTRIBUTES on ancestor", cp_root.error);

        check_names(l, ERROR_ACCESS_DENIED, 0, true, "(b) denied root name retries both");
        check_names(l, 0, ERROR_ACCESS_DENIED, true, "(b) denied leaf name retries both");
        check_names(l, ERROR_ACCESS_DENIED, ERROR_ACCESS_DENIED, true, "(b) two denied names retry both");
        check_names(l, ERROR_ACCESS_DENIED, ERROR_INVALID_HANDLE, false, "(b) mixed errors refuse");
        // (c) Refusals still hold under unpinned ancestor (b)
        run_refusal_checks("(c-under-b)", sc, l);
    }

    // (d) Missing ancestor, denied ROOT, denied subfolder below root, and denied file are still refused.
    {
        ScopedCase sc(base, L"case_d_refusals", account);
        const Layout l = create_layout(sc);

        // Missing ancestor
        {
            const fs::path missing_mod = sc.dir / L"no_such_user" / L"steam" / L"game" / L"greeneye" / L"mod";
            kcompat::CheckedPath cp;
            check(!cp.open(missing_mod, missing_mod / L"mod.dll", true), "(d) missing ancestor refused", cp.error);
            check(cp.error.find("cannot open") != std::string::npos, "(d) missing ancestor keeps refusal wording", cp.error);
        }

        // Denied ROOT (deny RD on root itself)
        {
            const fs::path denied_root = l.greeneye / L"denied_mod";
            const fs::path denied_root_dll = denied_root / L"mod.dll";
            fs::create_directories(denied_root);
            write_bytes(denied_root_dll, "MZ");
            sc.acl_paths.push_back(denied_root);
            sc.acl_paths.push_back(denied_root_dll);
            icacls(denied_root_dll, L"/inheritance:d");
            icacls(denied_root, L"/inheritance:r /grant:r \"" + account + L":(S,X,RA,REA,RC,WDAC)\" /deny \"" + account + L":(RD)\"");
            kcompat::CheckedPath cp;
            check(!cp.open(denied_root, denied_root_dll, true), "(d) denied root refused", cp.error);
            check(cp.error.find("error 5") != std::string::npos, "(d) denied root reports error 5", cp.error);
        }

        // Denied subfolder between root and file
        {
            const fs::path denied_sub = l.mod / L"denied_sub";
            const fs::path denied_sub_dll = denied_sub / L"mod.dll";
            fs::create_directories(denied_sub);
            write_bytes(denied_sub_dll, "MZ");
            sc.acl_paths.push_back(denied_sub);
            sc.acl_paths.push_back(denied_sub_dll);
            icacls(denied_sub_dll, L"/inheritance:d");
            icacls(denied_sub, L"/inheritance:r /grant:r \"" + account + L":(S,X,RA,REA,RC,WDAC)\" /deny \"" + account + L":(RD)\"");
            kcompat::CheckedPath cp;
            check(!cp.open(l.mod, denied_sub_dll, true), "(d) denied subfolder below root refused", cp.error);
            check(cp.error.find("error 5") != std::string::npos, "(d) denied subfolder reports error 5", cp.error);
        }

        // Denied leaf file
        {
            const fs::path denied_dll = l.mod / L"denied.dll";
            write_bytes(denied_dll, "MZ");
            sc.acl_paths.push_back(denied_dll);
            icacls(denied_dll, L"/inheritance:r /grant:r \"" + account + L":(S,RA,RC,WDAC)\" /deny \"" + account + L":(RD)\"");
            kcompat::CheckedPath cp;
            check(!cp.open(l.mod, denied_dll, true), "(d) denied file refused", cp.error);
            check(cp.error.find("error 5") != std::string::npos, "(d) denied file reports error 5", cp.error);
        }
    }

    // (e) Normal path behaves as before (including a junction ancestor above the root, and wrong-type refusals).
    {
        ScopedCase sc(base, L"case_e_normal", account);
        const Layout l = create_layout(sc);

        HANDLE busy = CreateFileW(l.user.c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, nullptr);
        kcompat::CheckedPath cp_busy;
        check(busy != INVALID_HANDLE_VALUE && !cp_busy.open(l.mod, l.dll, true) &&
              cp_busy.error.find("error 32)") != std::string::npos, "(e) sharing violation above root refused", cp_busy.error);
        if (busy != INVALID_HANDLE_VALUE) CloseHandle(busy);
        kcompat::CheckedPath cp_ok;
        check(cp_ok.open(l.mod, l.dll, true), "(e) normal file accepted", cp_ok.error);
        kcompat::CheckedPath cp_dir_ok;
        check(cp_dir_ok.open(l.mod, l.mod, false), "(e) normal root dir accepted", cp_dir_ok.error);
        kcompat::CheckedPath cp_dir_as_file;
        check(!cp_dir_as_file.open(l.mod, l.mod, true), "(e) root dir as regular file refused", cp_dir_as_file.error);
        kcompat::CheckedPath cp_file_as_dir;
        check(!cp_file_as_dir.open(l.mod, l.dll, false), "(e) regular file as dir refused", cp_file_as_dir.error);
        kcompat::CheckedPath cp_outside;
        check(!cp_outside.open(l.mod, l.outside_dll, true), "(e) path outside root refused", cp_outside.error);

        check_names(l, 0, ERROR_ACCESS_DENIED, false, "(e) unrelated final name denial still refuses");
        kcompat::CheckedPath cp_drive;
        check(cp_drive.open(l.mod.root_path(), l.mod.root_path(), false), "(e) drive root scan", cp_drive.error);
        // Junction ancestor ABOVE the root is allowed (player layout)
        const fs::path anc_junc = sc.dir / L"anc_junc";
        if (make_junction(anc_junc, l.user)) {
            sc.junctions.push_back(anc_junc);
            const fs::path jmod = anc_junc / L"steam" / L"game" / L"greeneye" / L"mod";
            kcompat::CheckedPath cp_junc_anc;
            check(cp_junc_anc.open(jmod, jmod / L"mod.dll", true), "(e) junction ancestor above root accepted", cp_junc_anc.error);
        } else {
            check(false, "(e) create junction ancestor", "mklink /J failed");
        }

        // A denied junction is not a plain traversable folder. An attributes-only
        // handle cannot substitute for the original read handle on the junction.
        const fs::path link = sc.dir / L"denied_junction";
        if (make_junction(link, l.user)) {
            sc.junctions.push_back(link);
            const fs::path jmod = link / L"steam" / L"game" / L"greeneye" / L"mod";
            check(icacls(link, L"/L /deny \"" + account + L":(RD)\"") == 0 &&
                  try_open_dir(link, GENERIC_READ) == ERROR_ACCESS_DENIED &&
                  try_open_dir(link, FILE_READ_ATTRIBUTES) == ERROR_SUCCESS, "(e) denied junction precondition");
            kcompat::CheckedPath cp;
            check(!cp.open(jmod, jmod / L"mod.dll", true), "(e) denied junction ancestor still refused", cp.error);
            check(icacls(link, L"/L /reset") == 0, "(e) restore junction ACL");
        } else {
            check(false, "(e) create denied junction ancestor");
        }

        // NTFS ancestor rename claim: with ONLY the descendant root open (no handles on solo_user or steam),
        // NTFS refuses renaming solo_user (ERROR_ACCESS_DENIED), and allows it once that handle closes.
        {
            const fs::path renamed_user = sc.dir / L"solo_user_renamed";
            const fs::path solo_dir = sc.dir / L"solo_user" / L"steam" / L"mod";
            fs::create_directories(solo_dir);
            HANDLE h = CreateFileW(solo_dir.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, nullptr,
                                   OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
            check(h != INVALID_HANDLE_VALUE, "(e) open descendant root alone");
            const BOOL while_open = MoveFileW((sc.dir / L"solo_user").c_str(), renamed_user.c_str());
            const DWORD open_err = while_open ? 0 : GetLastError();
            if (while_open) MoveFileW(renamed_user.c_str(), (sc.dir / L"solo_user").c_str());
            CloseHandle(h);
            const BOOL after_close = MoveFileW((sc.dir / L"solo_user").c_str(), renamed_user.c_str());
            if (after_close) MoveFileW(renamed_user.c_str(), (sc.dir / L"solo_user").c_str());
            check(!while_open && open_err == ERROR_ACCESS_DENIED && after_close,
                  "(e) NTFS blocks renaming unpinned real ancestor while descendant open (err 5), allows after close",
                  "while_open=" + std::to_string(while_open) + " err=" + std::to_string(open_err) +
                      " after_close=" + std::to_string(after_close));
        }
    }

    std::printf("checked_path_win_test: %d passed, %d failed\n", g_pass, g_fail);
    return g_fail == 0 ? 0 : 1;
}
