// SPDX-License-Identifier: MIT
// ShroudForge's helper windows, started the way its bootstrap starts them. Ported from ShroudForge's
// modules/entrypoints/windows-bootstrap/module_processes.cpp (MIT, Copyright (c) bonsaibauer and ShroudForge
// contributors; licenses/ShroudForge-LICENSE.txt). Each helper is `shroudforge.exe --<mode> --root <game> --game-pid
// <pid> --stop-event <name>`; it closes when the named event is set. Skipped on dedicated servers and when the module
// is switched off in ShroudForge's settings, as in ShroudForge, and when the installed app is older than the runtime Kiln
// runs (src/helper_version.h). Each starts with the game's own rights, even when Windows is set to run shroudforge.exe as
// administrator (src/elevation.h).
#include <atomic>
#include <fstream>
#include <vector>

#include "elevation.h"
#include "helper_version.h"
#include "nlohmann/json.hpp"
#include "sf_internal.h"

namespace ksf {

namespace {

nlohmann::json read_config(const std::filesystem::path& root) {
    try {
        std::ifstream in(root / L"shroudforge" / L"config" / L"modloader-config.json");
        if (in) return nlohmann::json::parse(in);
    } catch (...) {
    }
    return nlohmann::json::object();
}

struct Helper {
    const char* module;   // modloader-config.json modules.<module>.enabled
    const wchar_t* flag;  // shroudforge.exe mode
    const wchar_t* event_prefix;
    const char* what;
    HANDLE stop = nullptr;
    HANDLE process = nullptr;
};

Helper g_helpers[] = {
    {"modloaderUi", L"--module-ui", L"Local\\ShroudForge.ModloaderUI.", "Modloader window"},
    {"worldEditor", L"--world-editor-ui", L"Local\\ShroudForge.WorldEditorUI.", "World Editor window"},
};
HANDLE g_menu = nullptr;
bool g_menu_enabled = false, g_server = true;

// This process's environment with __COMPAT_LAYER=RunAsInvoker (and the game's own layers, elevation.h): the block a
// helper gets, so that a "Run this program as an administrator" box on shroudforge.exe (or an administrator manifest)
// cannot stop it with error 740. Its children inherit it as children do. Empty when Windows gives no block (out of
// memory): the helper then inherits the game's environment as before.
std::vector<wchar_t> helper_environment() {
    wchar_t* current = GetEnvironmentStringsW();
    if (!current) return {};
    std::vector<wchar_t> block;
    try {
        const std::wstring layers = elevation::invoker_layers(elevation::environment_value(current, elevation::kCompatLayer));
        block = elevation::environment_with(current, elevation::kCompatLayer, layers);
    } catch (...) {
        block.clear();
    }
    FreeEnvironmentStringsW(current);
    return block;
}

// Set by invoker_environment_begin, for invoker_environment_end (the worker only)
bool g_layer_set = false, g_layer_had = false;
std::wstring g_layer_before, g_layer_mine;

// The variable's value now; *had: it is set (an empty value counts). Read again when it grew in between.
std::wstring current_layer(bool* had) {
    std::wstring v(64, L'\0');
    for (;;) {
        SetLastError(ERROR_SUCCESS);
        const DWORD n = GetEnvironmentVariableW(elevation::kCompatLayer.data(), v.data(), static_cast<DWORD>(v.size()));
        if (n == 0) {
            *had = GetLastError() != ERROR_ENVVAR_NOT_FOUND;
            v.clear();
            return v;
        }
        if (n < v.size()) {
            *had = true;
            v.resize(n);
            return v;
        }
        v.assign(n, L'\0');  // n: the size it needs, with the terminating NUL
    }
}

// kiln.log's line for a helper that could not start with error 740: the advice (elevation.h) the first time in this
// process, a short line after that, whichever helper comes first.
std::string needs_elevation_line(std::string_view what, const std::filesystem::path& exe) {
    static std::atomic<bool> advised{false};
    if (advised.exchange(true)) return elevation::advice_again(what);
    return elevation::advice(what, to_utf8(exe.wstring()));
}

}  // namespace

// ShroudForge's runtime starts its keyboard helper (shroudforge.exe --keyboard-input) itself, inside shroudforge_create
// when a mod with a shortcut loads, with Rust's Command and no environment of its own: CreateProcessW without a block,
// so the child gets this process's environment as it is at that moment (what SetEnvironmentVariableW changes). The
// runtime is the fork's code (third_party/shroudforge, modules/hotkeys/observe_keyboard.rs read_input_process). Since
// 0.2.0-dev.33.17 the bundled fork (1.8.5) sets __COMPAT_LAYER=RunAsInvoker with .env() on that Command itself
// (invoker_compat_layers, shroudforge-compat.md section 11b); an installed ShroudForge 1.7.8 to 1.8.4 that Kiln hosts
// does not. So Kiln still sets __COMPAT_LAYER in this process for as long as shroudforge_create runs (the helper is
// started and has answered, or failed, before it returns) and puts the old value back after: exactly the old value, or
// none when there was none, and only when nobody changed it in between. With the bundled runtime the window changes
// nothing for the helper (the same value both ways). Clients only. What else it touches, and why that is harmless:
//   - Whatever else this process starts in that time (about half a second in MrIngramm's start; longer when ShroudForge
//     scans a new game build, or up to 10 s more while it waits for a slow helper) gets the layer too, and keeps it for its life, as its own children do. Kiln starts nothing else
//     then: its only CreateProcess is the helpers' below, with their own block, and its link opener (Kiln.Client
//     OpenUrl, ShellExecute of a web link) runs when a mod asks. The game is not known to start a process at boot. The
//     plugin step may load other mods while ShroudForge's runtime starts; one that starts a program then is the case.
//   - RunAsInvoker changes one thing: Windows does not ask for administrator rights for that program. Started with
//     CreateProcess, as programs start programs, it could never get them from a game without them (Windows answers
//     740), so the only change is that it starts. Started with ShellExecute (a shell "open"), Windows would have shown
//     its administrator prompt; now it starts without the rights instead. No known program does that at boot.
//   - The game's own layers stay in the value. A game that runs as administrator is unchanged: its children inherit that.
// Never throws: the window must close on every path (plugin.cpp opens it as a scope guard around the call).
void invoker_environment_begin() {
    if (g_layer_set) return;
    try {
        g_layer_before = current_layer(&g_layer_had);
        g_layer_mine = elevation::invoker_layers(g_layer_before);
        g_layer_set = SetEnvironmentVariableW(elevation::kCompatLayer.data(), g_layer_mine.c_str()) != 0;
    } catch (...) {
        g_layer_set = false;
    }
}

void invoker_environment_end() {
    if (!g_layer_set) return;
    g_layer_set = false;
    try {
        bool had = false;
        if (current_layer(&had) != g_layer_mine) return;  // someone else changed it since: theirs stays
    } catch (...) {
        // could not read it back: put the old value back anyway, the window must not stay open
    }
    SetEnvironmentVariableW(elevation::kCompatLayer.data(), g_layer_had ? g_layer_before.c_str() : nullptr);
}

void say_helper_needs_elevation(const std::filesystem::path& root) {
    static std::atomic<bool> said{false};
    if (said.exchange(true)) return;  // ShroudForge says it twice (its [hotkeys] and [runtime] lines)
    logf(KILN_LOG_WARN, "%s; Kiln passes the game's own keys to ShroudForge's mod shortcuts when it can (the \"key state "
                        "from\" line says)",
         needs_elevation_line("ShroudForge's keyboard helper", root / L"shroudforge" / L"shroudforge.exe").c_str());
}

bool sf_module_enabled(const std::filesystem::path& root, const char* name) {
    try {
        return read_config(root).at("modules").at(name).value("enabled", true);
    } catch (...) {
        return true;
    }
}

std::filesystem::path sf_directory(const std::filesystem::path& root, const char* name, const char* fallback) {
    try {
        const auto paths = read_config(root).value("paths", nlohmann::json::object());
        const auto value = paths.value(name, std::string{});
        if (!value.empty()) {
            const std::filesystem::path configured(to_wide(value));
            return configured.is_absolute() ? configured : root / configured;
        }
    } catch (...) {
    }
    return root / to_wide(fallback);
}

// Same auto-reset event as SF's public shroudforge.ui.toggle_modloader(). Only Kiln.Ui waits on it, and only
// after we know no helper is running. In self-hosted mode start_helper_processes is never called.
const char* helper_menu() {
    if (g_server) return "server";
    if (!g_menu_enabled) return "off";
    auto& h = g_helpers[0];
    if (h.process && WaitForSingleObject(h.process, 0) == WAIT_OBJECT_0) {
        CloseHandle(h.process);
        h.process = nullptr;
        if (h.stop) CloseHandle(h.stop), h.stop = nullptr;
        logf(KILN_LOG_INFO, "ShroudForge's Modloader window exited; its shortcut now opens Kiln's ShroudForge page");
    }
    if (h.process) return "helper";
    if (!g_menu) {
        const auto name = L"Local\\ShroudForge.ModMenu.Open." + std::to_wstring(GetCurrentProcessId());
        g_menu = CreateEventW(nullptr, FALSE, FALSE, name.c_str());
        if (!g_menu) {
            logf(KILN_LOG_WARN, "ShroudForge menu event could not be created (error %lu); use Kiln's Mods entry", GetLastError());
            return "unavailable";
        }
    }
    return "kiln";
}

// modules.modloaderUi.toggleKey: missing is ShroudForge's default (SDL:66, F9) and "" is no key. Any other value (null,
// a number) ShroudForge itself refuses ("Hotkey must be an SDL binding string"): no key then either, never F9 for a
// player who may have meant none.
std::string helper_menu_key(const std::filesystem::path& root) {
    try {
        const auto config = read_config(root);
        const auto& ui = config.at("modules").at("modloaderUi");
        const auto key = ui.find("toggleKey");
        if (key == ui.end()) return "SDL:66";
        if (key->is_string()) return key->get<std::string>();
        logf(KILN_LOG_WARN, "ShroudForge's modloaderUi.toggleKey is %s, not a key (ShroudForge refuses it too): no key opens "
                            "its menu; set one in ShroudForge's settings, or use Kiln's Mods entry", key->type_name());
        return "";
    } catch (...) { return "SDL:66"; }
}

void start_helper_processes(const std::filesystem::path& root, bool server, const std::string& runtime_version,
                            const std::string& app_version) {
    g_server = server;
    g_menu_enabled = !server && sf_module_enabled(root, "modloaderUi");
    if (server) return;  // ShroudForge shows no windows in the dedicated server process
    const auto exe = root / L"shroudforge" / L"shroudforge.exe";
    std::error_code ec;
    if (!std::filesystem::is_regular_file(exe, ec)) {
        logf(KILN_LOG_INFO, "shroudforge.exe is not installed: use Kiln's Mods > ShroudForge for switches and settings (no World Editor window)");
        helper_menu();
        return;
    }
    const DWORD pid = GetCurrentProcessId();
    // An app older than the runtime refuses the settings that runtime writes, so its windows would fail: none starts,
    // said once; Kiln's ShroudForge page takes the shortcut (helper_menu) and the mods load as they do. One whose version
    // cannot be read starts them as before, said once too, since they fail if it is older.
    const std::string refusal = helper_windows_refusal(app_version, runtime_version);
    const std::string note = refusal.empty() ? helper_windows_note(app_version, runtime_version) : std::string();
    bool said = false;
    std::vector<wchar_t> environment;  // helper_environment(), made for the first helper that starts
    for (auto& h : g_helpers) {
        if (!sf_module_enabled(root, h.module)) {
            logf(KILN_LOG_INFO, "%s: switched off in ShroudForge's settings", h.what);
            continue;
        }
        if (!said && !refusal.empty()) logf(KILN_LOG_WARN, "%s", refusal.c_str());
        if (!said && !note.empty()) logf(KILN_LOG_INFO, "%s", note.c_str());
        said = true;
        if (!refusal.empty()) continue;
        const std::wstring event_name = std::wstring(h.event_prefix) + std::to_wstring(pid);
        h.stop = CreateEventW(nullptr, TRUE, FALSE, event_name.c_str());
        if (!h.stop) continue;
        std::wstring command = L"\"" + exe.wstring() + L"\" " + h.flag + L" --root \"" + root.wstring() +
                               L"\" --game-pid " + std::to_wstring(pid) + L" --stop-event \"" + event_name + L"\"";
        std::vector<wchar_t> line(command.begin(), command.end());
        line.push_back(0);
        if (environment.empty()) environment = helper_environment();  // empty: none to give, the game's is inherited
        STARTUPINFOW si{sizeof si};
        PROCESS_INFORMATION pi{};
        if (!CreateProcessW(exe.c_str(), line.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
                            environment.empty() ? nullptr : environment.data(), root.c_str(), &si, &pi)) {
            const DWORD error = GetLastError();
            if (error == elevation::kElevationRequired)
                logf(KILN_LOG_WARN, "%s", needs_elevation_line(h.what, exe).c_str());
            else
                logf(KILN_LOG_WARN, "%s could not be started (error %lu)", h.what, error);
            CloseHandle(h.stop);
            h.stop = nullptr;
            continue;
        }
        CloseHandle(pi.hThread);
        h.process = pi.hProcess;
        logf(KILN_LOG_INFO, "%s started (pid %lu); ShroudForge's shortcut toggles it", h.what, pi.dwProcessId);
    }
    helper_menu();
}

void stop_helper_processes() {
    g_menu_enabled = false;
    if (g_menu) CloseHandle(g_menu), g_menu = nullptr;
    for (auto& h : g_helpers) {
        if (h.stop) SetEvent(h.stop);
        if (h.process) {
            if (WaitForSingleObject(h.process, 3000) != WAIT_OBJECT_0) TerminateProcess(h.process, 1);
            CloseHandle(h.process);
            h.process = nullptr;
        }
        if (h.stop) CloseHandle(h.stop), h.stop = nullptr;
    }
}

}  // namespace ksf
