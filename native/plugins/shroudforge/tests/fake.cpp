// SPDX-License-Identifier: MIT
#include <windows.h>
#include <cstdio>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <string>
#include "services/kiln_eml.h"
// One line per call. Several threads write (the mods worker, kiln.ui's window thread): an append-only handle and one
// WriteFile per line, so no line overwrites another (the CRT's "a" mode seeks to the end, then writes).
static void mark(const char* what) {
    wchar_t file[32768]{};
    GetEnvironmentVariableW(L"KILN_SF_TEST_LOG", file, 32768);
    HANDLE f = CreateFileW(file, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr,
                           OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (f == INVALID_HANDLE_VALUE) return;
    const std::string line = std::string(what) + "\n";
    DWORD written = 0;
    WriteFile(f, line.data(), static_cast<DWORD>(line.size()), &written, nullptr);
    CloseHandle(f);
}
// KILN_SF_SHOW_COMPAT: "<when>-compat <value>" with this process's __COMPAT_LAYER ("(none)" when it has none), so the
// cases see what ShroudForge's runtime would start its keyboard helper with (src/elevation.h, processes.cpp).
static void mark_compat(const char* when) {
    if (!GetEnvironmentVariableW(L"KILN_SF_SHOW_COMPAT", nullptr, 0)) return;
    char value[512] = "";
    const DWORD n = GetEnvironmentVariableA("__COMPAT_LAYER", value, sizeof value);
    mark((std::string(when) + "-compat " + (n ? value : "(none)")).c_str());
}
static void timing(const char* operation, double dt = 0) {
    if (!GetEnvironmentVariableW(L"KILN_SF_SLOW_HEARTBEAT", nullptr, 0)) return;
    char text[160];
    std::snprintf(text, sizeof text, "timing %s %llu %lu %.9f", operation, GetTickCount64(), GetCurrentThreadId(), dt);
    mark(text);
}
#if TEST_bootstrap
extern "C" __declspec(dllexport) void ShroudforgeStop() {}
#elif TEST_proxy
// A proxy DLL in the game folder (OptiScaler as version.dll, ShroudForge's own loader as winmm.dll), copied there under
// both names by run.py's game-proxies case. Loading it writes "proxy-loaded"; it exports what runtime_imports imports.
extern "C" DWORD WINAPI proxy_version_size(LPCWSTR, LPDWORD) { return 0; }
extern "C" DWORD WINAPI proxy_time() { return 0; }
#pragma comment(linker, "/export:GetFileVersionInfoSizeW=proxy_version_size")
#pragma comment(linker, "/export:timeGetTime=proxy_time")
BOOL WINAPI DllMain(HINSTANCE, DWORD why, LPVOID) {
    if (why == DLL_PROCESS_ATTACH) mark("proxy-loaded");
    return TRUE;
}
#elif TEST_runtime || TEST_runtime_feed || TEST_runtime_feed_partial || TEST_runtime_imports
#if TEST_runtime_imports
// Imports version.dll and winmm.dll by name, as shroudforge-runtime.dll 1.8.2 and 1.8.5 do (the game imports neither).
extern "C" __declspec(dllexport) void* sf_test_imports[] = {reinterpret_cast<void*>(&GetFileVersionInfoSizeW),
                                                            reinterpret_cast<void*>(&timeGetTime)};
#endif
#if TEST_runtime_feed || TEST_runtime_feed_partial
// The host key feed (the fork's kiln/abi/input_host.h): every call is written down. A call before begin, after end or
// after shroudforge_destroy is written as "feed-out-of-turn <what>". runtime_feed_partial lacks one of the seven.
// KILN_SF_FEED_VERSION, KILN_SF_FEED_BEGIN: what version() and begin() answer (default 1). KILN_SF_FEED_SLOW: each call
// takes 2 ms (teardown races).
#include <atomic>
#include <cstring>
static std::atomic<int> feed_state{0};  // 0 before begin, 1 fed, 2 ended
static std::atomic<bool> destroyed{false};
static uint32_t env_number(const wchar_t* name, uint32_t fallback) {
    wchar_t v[16] = L"";
    return GetEnvironmentVariableW(name, v, 16) ? static_cast<uint32_t>(_wtoi(v)) : fallback;
}
static void feed_mark(const char* what, bool needs_feed = true) {
    if (GetEnvironmentVariableW(L"KILN_SF_FEED_SLOW", nullptr, 0)) Sleep(2);
    if (needs_feed && (feed_state.load() != 1 || destroyed.load())) {
        char text[160];
        std::snprintf(text, sizeof text, "feed-out-of-turn %s", what);
        mark(text);
        return;
    }
    mark(what);
    char fault[16]{};
    const DWORD n = GetEnvironmentVariableA("KILN_SF_FEED_FAULT", fault, sizeof fault);
    if (n && n < sizeof fault && std::strncmp(what + 5, fault, n) == 0 &&
        (what[5 + n] == '\0' || what[5 + n] == ' '))
        RaiseException(0xC0000005, 0, 0, nullptr);
}
extern "C" __declspec(dllexport) uint32_t shroudforge_input_host_version() {
    feed_mark("feed-version", false);
    return env_number(L"KILN_SF_FEED_VERSION", 1);
}
extern "C" __declspec(dllexport) uint32_t shroudforge_input_host_begin() {
    feed_mark("feed-begin", false);
    const uint32_t took = env_number(L"KILN_SF_FEED_BEGIN", 1);
    if (took == 1) feed_state = 1;
    return took;
}
extern "C" __declspec(dllexport) void shroudforge_input_host_raw_key(uint32_t make_code, uint32_t flags, uint32_t vkey) {
    char text[64];
    std::snprintf(text, sizeof text, "feed-raw %x %x %x", make_code, flags, vkey);
    feed_mark(text);
}
extern "C" __declspec(dllexport) void shroudforge_input_host_window_key(uintptr_t wparam, intptr_t lparam) {
    char text[64];
    std::snprintf(text, sizeof text, "feed-window %llx %llx", (unsigned long long)wparam, (unsigned long long)lparam);
    feed_mark(text);
}
#if !TEST_runtime_feed_partial
extern "C" __declspec(dllexport) void shroudforge_input_host_mouse_button(uint32_t button, uint32_t down) {
    char text[64];
    std::snprintf(text, sizeof text, "feed-mouse %u %u", button, down);
    feed_mark(text);
}
#endif
extern "C" __declspec(dllexport) void shroudforge_input_host_reset() { feed_mark("feed-reset"); }
extern "C" __declspec(dllexport) void shroudforge_input_host_end() {
    feed_mark("feed-end");
    feed_state = 2;
}
#endif
#if TEST_runtime
// The fork's kiln/abi/restore_clean.h (0.2.0-dev.32.24), "Play once: Without mods": its clean copy back over its own
// last output, nothing else. The key-feed runtimes lack it, as an older runtime does. KILN_SF_RESTORE_CLEAN: its answer
// (default 1, restored); KILN_SF_RESTORE_REASON: its words; KILN_SF_RESTORE_FAULT: it faults.
extern "C" __declspec(dllexport) int32_t shroudforge_restore_clean(const wchar_t* root, char* reason, size_t size) {
    mark(root && *root ? "restore-clean" : "bad-root");
    char words[1024] = "";
    GetEnvironmentVariableA("KILN_SF_RESTORE_REASON", words, sizeof words);
    if (reason && size) std::snprintf(reason, size, "%s", words);
    if (GetEnvironmentVariableW(L"KILN_SF_RESTORE_FAULT", nullptr, 0)) RaiseException(0xc0000005, 0, 0, nullptr);
    wchar_t v[16] = L"";
    return GetEnvironmentVariableW(L"KILN_SF_RESTORE_CLEAN", v, 16) ? _wtoi(v) : 1;
}
using PassProgressCb = void(__cdecl*)(const char*, const char*, const char*, uint32_t, uint32_t, void*);
static PassProgressCb g_progress_cb = nullptr;
static void* g_progress_user = nullptr;
extern "C" __declspec(dllexport) void shroudforge_set_pass_progress(PassProgressCb cb, void* user) {
    g_progress_cb = cb;
    g_progress_user = user;
    mark(cb ? "set-pass-progress" : "clear-pass-progress");
}
using PassCancelCb = bool(__cdecl*)(void*);
extern "C" __declspec(dllexport) int32_t shroudforge_prepare_ahead(const wchar_t* root, const char* target,
                                                                   PassProgressCb progress, PassCancelCb cancel,
                                                                   void* user, char* reason, size_t size) {
    mark(root && *root && target && *target ? "prepare-ahead" : "bad-ahead");
    if (progress) {
        progress("mod", "alpha", "Alpha Stacker", 1, 2, user);
    }
    if (GetEnvironmentVariableW(L"KILN_SF_PREPASS_WAIT_CANCEL", nullptr, 0)) {
        for (int i = 0; i < 400; ++i) {
            if (cancel && cancel(user)) {
                if (reason && size) std::snprintf(reason, size, "%s", "canceled cooperatively");
                return 2;
            }
            Sleep(25);
        }
    }
    if (progress) {
        progress("mod", "beta", "Beta Tweaker", 2, 2, user);
        progress("commit", "", "", 2, 2, user);
        progress("done", "", "", 2, 2, user);
    }
    if (GetEnvironmentVariableW(L"KILN_SF_PREPASS_ALREADY", nullptr, 0)) return 0;
    return 1;
}
#endif
// KILN_SF_FAIL_PREPARE: the startup preparation fails (a startup asset mod that cannot be applied).
extern "C" __declspec(dllexport) bool shroudforge_prepare_startup(const wchar_t* root) {
    mark(root && *root ? "prepare" : "bad-root");
#if TEST_runtime
    if (root && GetEnvironmentVariableW(L"KILN_SF_PREPARE_LIVE_LOG", nullptr, 0)) {
        const std::wstring logs = std::wstring(root) + L"\\shroudforge\\logs";
        CreateDirectoryW((std::wstring(root) + L"\\shroudforge").c_str(), nullptr);
        CreateDirectoryW(logs.c_str(), nullptr);
        const wchar_t* name = GetEnvironmentVariableW(L"KILN_SF_CLIENT", nullptr, 0) ? L"\\shroudforge-client.log"
                                                                                       : L"\\shroudforge-server.log";
        if (FILE* f = _wfopen((logs + name).c_str(), L"ab")) {
            std::fprintf(f, "[I] live-pass-line-before-return\n");
            std::fclose(f);
        }
        // Hold long enough for PassTail's 250 ms polling thread to read and forward the line before return.
        Sleep(600);
    }
    if (g_progress_cb && GetEnvironmentVariableW(L"KILN_SF_PROGRESS_EVENTS", nullptr, 0)) {
        g_progress_cb("mod", "alpha", "Alpha Stacker", 1, 2, g_progress_user);
        g_progress_cb("mod", "beta", "Beta Tweaker", 2, 2, g_progress_user);
        g_progress_cb("commit", "", "", 2, 2, g_progress_user);
        g_progress_cb("done", "", "", 2, 2, g_progress_user);
    }
    if (GetEnvironmentVariableW(L"KILN_SF_PREPARE_FAULT", nullptr, 0)) {
        RaiseException(0xc0000005, 0, 0, nullptr);
    }
#endif
    return root && *root && !GetEnvironmentVariableW(L"KILN_SF_FAIL_PREPARE", nullptr, 0);
}
static std::wstring g_root;  // create's game folder, for update's log line (KILN_SF_UPDATE_FALSE)
extern "C" __declspec(dllexport) void* shroudforge_create(const wchar_t* root) {
    mark("create");
    mark_compat("create");
    if (root) g_root = root;
    // KILN_SF_LOG_740: the runtime's own two lines when its keyboard helper cannot start because Windows asks for
    // administrator rights (MrIngramm's kiln.log, 0.2.0-dev.33.16), in the client's log the adapter mirrors
    if (root && GetEnvironmentVariableW(L"KILN_SF_LOG_740", nullptr, 0)) {
        const std::wstring logs = std::wstring(root) + L"\\shroudforge\\logs";
        CreateDirectoryW((std::wstring(root) + L"\\shroudforge").c_str(), nullptr);
        CreateDirectoryW(logs.c_str(), nullptr);
        if (FILE* f = _wfopen((logs + L"\\shroudforge-client.log").c_str(), L"ab")) {
            std::fprintf(f, "[E 2026-12-18 18:43:37,209 UTC] [hotkeys] SDL input stopped error=Could not start isolated SDL "
                            "input: The requested operation requires elevation. (os error 740)\n"
                            "[W 2026-12-18 18:43:37,210 UTC] [runtime] Keyboard shortcuts unavailable: Could not start "
                            "isolated SDL input: The requested operation requires elevation. (os error 740)\n");
            std::fclose(f);
        }
    }
    // KILN_SF_SPAWN_KEYBOARD: start <root>\shroudforge\shroudforge.exe --keyboard-input the way ShroudForge's runtime
    // starts its keyboard helper inside create (Rust's Command: CreateProcessW without an environment block, so the child
    // gets this process's environment as it is now), wait for it, and write "keyboard-spawn ok" or "keyboard-spawn error
    // <n>" (740: Windows asked for administrator rights)
    if (root && GetEnvironmentVariableW(L"KILN_SF_SPAWN_KEYBOARD", nullptr, 0)) {
        const std::wstring exe = std::wstring(root) + L"\\shroudforge\\shroudforge.exe";
        std::wstring line = L"\"" + exe + L"\" --keyboard-input --parent-pid " + std::to_wstring(GetCurrentProcessId());
        STARTUPINFOW si{sizeof si};
        PROCESS_INFORMATION pi{};
        if (CreateProcessW(exe.c_str(), line.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &si, &pi)) {
            WaitForSingleObject(pi.hProcess, 10000);
            CloseHandle(pi.hThread);
            CloseHandle(pi.hProcess);
            mark("keyboard-spawn ok");
        } else {
            mark(("keyboard-spawn error " + std::to_string(GetLastError())).c_str());
        }
    }
    // KILN_SF_SLOW_CREATE: create returns after this many ms (Kiln's plugin step comes while it runs)
    wchar_t slow[16] = L"";
    if (GetEnvironmentVariableW(L"KILN_SF_SLOW_CREATE", slow, 16)) Sleep(static_cast<DWORD>(_wtoi(slow)));
    // A new line in ShroudForge's log after the adapter's start, so its [sf] mirror has something to read in the loop.
    if (root && GetEnvironmentVariableW(L"KILN_SF_SLOW_HEARTBEAT", nullptr, 0)) {
        const std::wstring logs = std::wstring(root) + L"\\shroudforge\\logs";
        CreateDirectoryW((std::wstring(root) + L"\\shroudforge").c_str(), nullptr);
        CreateDirectoryW(logs.c_str(), nullptr);
        if (FILE* f = _wfopen((logs + L"\\shroudforge-server.log").c_str(), L"ab")) {
            std::fprintf(f, "[I] fake runtime created\n");
            std::fclose(f);
        }
    }
    return reinterpret_cast<void*>(1);
}
extern "C" __declspec(dllexport) bool shroudforge_update(void* h, double dt) {
    timing("update", dt);
    mark("update");
    static bool compat_marked = false;
    if (!compat_marked) {
        compat_marked = true;
        mark_compat("update");
    }
    if (GetEnvironmentVariableW(L"KILN_SF_STALL_UPDATE", nullptr, 0)) Sleep(4400);  // past the writer's second turn (host.cpp)
    // KILN_SF_FAULT_UPDATE: an access violation raised as a bare record (no access words); =write: a real write to
    // 0x10 inside this DLL, so the record's address is in shroudforge-runtime.dll and its words say "write of 0x10"
    wchar_t fault[16] = L"";
    if (GetEnvironmentVariableW(L"KILN_SF_FAULT_UPDATE", fault, 16)) {
        if (!wcscmp(fault, L"write")) *reinterpret_cast<volatile int*>(static_cast<uintptr_t>(0x10)) = 1;
        RaiseException(0xc0000005, 0, 0, nullptr);
    }
    // KILN_SF_UPDATE_FALSE: update returns false the way a ShroudForge runtime does after it caught a Rust panic, with
    // the line the fork's runtime writes to its log first (kiln/abi/update_step.h)
    if (GetEnvironmentVariableW(L"KILN_SF_UPDATE_FALSE", nullptr, 0)) {
        const std::wstring logs = g_root + L"\\shroudforge\\logs";
        CreateDirectoryW((g_root + L"\\shroudforge").c_str(), nullptr);
        CreateDirectoryW(logs.c_str(), nullptr);
        const wchar_t* name = GetEnvironmentVariableW(L"KILN_SF_CLIENT", nullptr, 0) ? L"\\shroudforge-client.log"
                                                                                       : L"\\shroudforge-server.log";
        if (FILE* f = _wfopen((logs + name).c_str(), L"ab")) {
            std::fprintf(f, "[E 2026-12-19 16:46:44,580 UTC] [runtime] Runtime update stopped on a Rust panic in mod demo: "
                            "on_update: fake panic at src/fake.rs:1:1\n");
            std::fclose(f);
        }
        return false;
    }
    // KILN_SF_FAULT_AFTER_SUBSCRIBE: the first update waits until the host's fake kiln.ui is inside a subscribe call
    // (host.cpp, KILN_SF_STOP_IN_SUBSCRIBE), then faults: the mods worker tears down during the adapter's attach.
    if (GetEnvironmentVariableW(L"KILN_SF_FAULT_AFTER_SUBSCRIBE", nullptr, 0)) {
        HANDLE go = CreateEventW(nullptr, TRUE, FALSE,
                                 (L"Local\\Kiln.SfTest.Subscribing." + std::to_wstring(GetCurrentProcessId())).c_str());
        const bool entered = go && WaitForSingleObject(go, 10000) == WAIT_OBJECT_0;
        mark(entered ? "update-saw-subscribe" : "update-timed-out-waiting-for-subscribe");
        RaiseException(0xc0000005, 0, 0, nullptr);
    }
    return h && std::isfinite(dt) && dt >= 0;
}
// The fork's step export (kiln/abi/update_step.h): KILN_SF_UPDATE_STEP's text, "" without it. Returns the full length.
// KILN_SF_UPDATE_STEP=not-utf8: "mod caf\xE9: on_update", a Latin-1 byte a runtime must not give, but might.
extern "C" __declspec(dllexport) size_t shroudforge_kiln_update_step(char* out, size_t size) {
    char step[512] = "";
    const DWORD n = GetEnvironmentVariableA("KILN_SF_UPDATE_STEP", step, sizeof step);
    static const char not_utf8[] = "mod caf\xE9: on_update";
    if (n < sizeof step && !std::strcmp(step, "not-utf8")) std::memcpy(step, not_utf8, sizeof not_utf8);
    const size_t length = n < sizeof step ? std::strlen(step) : 0;
    if (out && size) {
        const size_t copy = length < size - 1 ? length : size - 1;
        std::memcpy(out, step, copy);
        out[copy] = 0;
    }
    return length;
}
extern "C" __declspec(dllexport) void shroudforge_destroy(void*) {
    timing("destroy");
    mark("destroy");
#if TEST_runtime_feed || TEST_runtime_feed_partial
    destroyed = true;
#endif
}
#elif TEST_eml
static KilnResult reserve(KilnStr reason) {
    mark(reason.ptr && reason.len ? "reserve" : "bad-reason");
    wchar_t v[32] = L"";
    if (!GetEnvironmentVariableW(L"KILN_SF_DENY_RESERVATION", v, 32)) return KILN_OK;
    return wcscmp(v, L"internal") == 0 ? KILN_ERR_INTERNAL : KILN_ERR_UNAVAILABLE;
}
// KILN_SF_EML_PHASE: what phase() answers (default 0, collecting: kiln-eml's run has not begun)
static uint32_t phase() {
    mark("eml-phase");
    wchar_t v[16] = L"";
    return GetEnvironmentVariableW(L"KILN_SF_EML_PHASE", v, 16) ? static_cast<uint32_t>(_wtoi(v)) : KILN_EML_COLLECTING;
}
// KILN_SF_EML_STATE: what state_json() answers (kiln/state/eml.json's text; default "{}"), sized as kiln-eml sizes it
static KilnResult state_json(char* buffer, size_t capacity, size_t* out_len) {
    char v[2048] = "{}";
    GetEnvironmentVariableA("KILN_SF_EML_STATE", v, sizeof v);
    const size_t n = std::strlen(v);
    if (out_len) *out_len = n;
    if (!buffer || capacity < n) return KILN_ERR_BUFFER_TOO_SMALL;
    std::memcpy(buffer, v, n);
    return KILN_OK;
}
static KilnEmlApi table{{sizeof(KilnEmlApi), 2}, nullptr, phase, state_json, reserve};
extern "C" __declspec(dllexport) const KilnEmlApi* kiln_eml_service(uint32_t version) {
    if (GetEnvironmentVariableW(L"KILN_SF_SHORT_EML_TABLE", nullptr, 0)) table.header.size = offsetof(KilnEmlApi, stand_aside);
    return version <= 2 ? &table : nullptr;
}
#else
extern "C" __declspec(dllexport) uint32_t KfcRuntimeAbi() { 
#if TEST_bad_kfc
return 11;
#else
return 12;
#endif
 }
#if TEST_good_kfc
// The host interface (docs/kiln/shroudforge-compat.md): what the bundled runtime does with the table the adapter offers.
struct Host {
    uint32_t size, version;
    uint32_t(__cdecl* find_signature)(const char*, const unsigned char*, size_t, uintptr_t*);
    uint64_t(__cdecl* install_hook)(const char*, uintptr_t, uint32_t, void*, uintptr_t);
    void(__cdecl* remove_hook)(uint64_t);
};
static Host host{};
static uint64_t handles[3];
static void logf2(const char* fmt, unsigned long long a, unsigned long long b, unsigned long long c) {
    char text[128];
    std::snprintf(text, sizeof text, fmt, a, b, c);
    mark(text);
}
static void __cdecl cb_plain(void* a, void* b) { logf2("cb-plain %llx %llx %llx", (unsigned long long)a, (unsigned long long)b, 0); }
static void __cdecl cb_context(void* a, void* b) { logf2("cb-context %llx %llx %llx", (unsigned long long)a, (unsigned long long)b, 0); }
static void __cdecl cb_cursor(void* a, void* b, void* c) { logf2("cb-cursor %llx %llx %llx", (unsigned long long)a, (unsigned long long)b, (unsigned long long)c); }
extern "C" __declspec(dllexport) bool __cdecl KfcRuntimeSetHost(const Host* offered) {
    if (GetEnvironmentVariableW(L"KILN_SF_REFUSE_HOST", nullptr, 0)) { mark("set-host-refused"); return false; }
    if (!offered || offered->size < sizeof(Host) || offered->version != 1) return false;
    host = *offered;
    mark("set-host");
    return true;
}
#endif
extern "C" __declspec(dllexport) bool KfcRuntimeInitialize() {
    mark("init");
#if TEST_good_kfc
    if (host.find_signature) {
        const unsigned char expected[4] = {0xAA, 0xBB, 0xCC, 0xDD}, wrong[4] = {0xAA, 0xBB, 0xCC, 0xDE};
        uintptr_t at = 0;
        const unsigned long long found = host.find_signature("AA BB CC DD EE FF", expected, 4, &at);
        logf2("find %llx %llx %llx", found, at, 0);
        logf2("find-mismatch %llx %llx %llx", host.find_signature("AA BB CC DD EE FF", wrong, 4, &at), 0, 0);
        logf2("find-ambiguous %llx %llx %llx", host.find_signature("11 22 33 44 55 66", nullptr, 0, &at), 0, 0);
        logf2("find-none %llx %llx %llx", host.find_signature("01 02 03", nullptr, 0, &at), 0, 0);
        handles[0] = host.install_hook("game_thread", at, 0, reinterpret_cast<void*>(&cb_plain), 0);
        handles[1] = host.install_hook("world_building_dispatch", at, 1, reinterpret_cast<void*>(&cb_context), 0);
        handles[2] = host.install_hook("world_cursor", at, 2, reinterpret_cast<void*>(&cb_cursor), 0x270);
        logf2("installed %llx %llx %llx", handles[0] != 0, handles[1] != 0, handles[2] != 0);
    }
#endif
    return true;
}
// KILN_SF_FAULT_TICK=<n>: the n-th tick reads 0x20 inside this DLL (kfc-runtime.dll): the mods loop stops on the
// tick, after n - 1 whole turns, and Kiln says it was the tick, not ShroudForge's update
static unsigned g_ticks = 0;
extern "C" __declspec(dllexport) void KfcRuntimeTick() {
    timing("tick");
    mark("tick");
    wchar_t at[16] = L"";
    if (GetEnvironmentVariableW(L"KILN_SF_FAULT_TICK", at, 16) && ++g_ticks >= static_cast<unsigned>(_wtoi(at))) {
        mark("tick-fault");
        (void)*reinterpret_cast<volatile int*>(static_cast<uintptr_t>(0x20));
    }
}
extern "C" __declspec(dllexport) void KfcRuntimeShutdown() {
    timing("shutdown");
    mark("shutdown");
#if TEST_good_kfc
    if (host.remove_hook)
        for (int i = 2; i >= 0; --i) if (handles[i]) { host.remove_hook(handles[i]); mark("removed"); }
#endif
}
extern "C" __declspec(dllexport) void KfcRuntimeStatus(char* p, size_t n) { timing("status"); if (n) { p[0] = 'x'; if (n > 1) p[1] = 0; } }
#endif
