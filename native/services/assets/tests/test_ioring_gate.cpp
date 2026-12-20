// SPDX-License-Identifier: MIT
// KR-KZRX (2026-11-28): Windows 11 players crashed in the main menu ("error loading streamed texture mip tail: eof reached")
// as soon as a mod had blobs Kiln serves, because the game read Kiln's container through the I/O ring. This compiles the
// production hk_GetProcAddress from hooks.cpp (ioring_gate.inc, cut out by run.sh) over a fake import and checks that the
// game's I/O ring lookups are not found, once logged, and that every other lookup reaches the import unchanged.
#include <atomic>
#include <cstdarg>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <iostream>
#include <string>
#include <vector>

#include "ioring_gate.h"

using DWORD = uint32_t;
using HMODULE = void*;
using LPCSTR = const char*;
using FARPROC = intptr_t (*)();
#define WINAPI
constexpr DWORD ERROR_PROC_NOT_FOUND = 127;

namespace {
DWORD last_error = 0;
std::vector<std::string> logged;
std::vector<std::string> forwarded;  // names the fake import was asked for
intptr_t found() { return 1; }
}  // namespace

void SetLastError(DWORD e) { last_error = e; }

namespace ka {
void log_line(const char* fmt, ...) {
    char b[512];
    va_list a;
    va_start(a, fmt);
    std::vsnprintf(b, sizeof b, fmt, a);
    va_end(a);
    logged.emplace_back(b);
}
}  // namespace ka
#define LOGI(...) ::ka::log_line(__VA_ARGS__)

namespace ka {
FARPROC WINAPI fake_import(HMODULE, LPCSTR name) {
    forwarded.emplace_back(reinterpret_cast<uintptr_t>(name) <= 0xFFFF ? "#ordinal" : name);
    return &found;
}
using GetProcAddressFn = FARPROC(WINAPI*)(HMODULE, LPCSTR);
GetProcAddressFn g_GetProcAddress = &fake_import;
std::atomic<uint32_t> g_ioring_refused{0};
bool g_hidden = true;  // the start's decision (assets.cpp's ioring_hidden)
bool ioring_hidden() { return g_hidden; }
#include "ioring_gate.inc"

// Run the production probe against Windows exports, including the case where Wine has ring stubs.
using HRESULT = int32_t;
bool FAILED(HRESULT hr) { return hr < 0; }
const wchar_t* command_line = L"game";
bool wine = false, has_ring = true;
int query_calls = 0;
HRESULT query_result = 0;
HRESULT query_caps(void*) { ++query_calls; return query_result; }
const wchar_t* GetCommandLineW() { return command_line; }
HMODULE GetModuleHandleW(const wchar_t* name) { return const_cast<wchar_t*>(name); }
FARPROC GetProcAddress(HMODULE m, LPCSTR name) {
    if (std::wcscmp(static_cast<const wchar_t*>(m), L"ntdll.dll") == 0)
        return wine && !std::strcmp(name, "wine_get_version") ? &found : nullptr;
    if (!has_ring) return nullptr;
    if (!std::strcmp(name, "QueryIoRingCapabilities"))
        return reinterpret_cast<FARPROC>(reinterpret_cast<void*>(&query_caps));
    return !std::strcmp(name, "CreateIoRing") ? &found : nullptr;
}
#include "ring_here.inc"
}  // namespace ka

static int failures = 0;
static void check(bool ok, const std::string& what) {
    std::cout << (ok ? "PASS " : "FAIL ") << what << "\n";
    if (!ok) ++failures;
}

int main() {
    // Every I/O ring name the game's async IO asks for (client 26430625's strings at 0x141db4368 on), and the rest of
    // ioringapi.h.
    const char* ring[] = {"QueryIoRingCapabilities", "CreateIoRing", "IsIoRingOpSupported", "GetIoRingInfo", "SubmitIoRing",
                          "CloseIoRing", "PopIoRingCompletion", "SetIoRingCompletionEvent", "BuildIoRingReadFile",
                          "BuildIoRingRegisterFileHandles", "BuildIoRingRegisterBuffers", "BuildIoRingCancelRequest",
                          "BuildIoRingWriteFile", "BuildIoRingFlushFile"};
    bool all = true;
    for (const char* n : ring) all = all && ka::ioring_api_name(n);
    check(all, "ioring.names: every I/O ring API name is refused");
    const char* other[] = {"GetProcAddress", "CreateIoCompletionPort", "ReadFile", "ReadFileEx", "GetQueuedCompletionStatus",
                           "CreateFileW", "vkGetInstanceProcAddr", "QueryIo", "ioring", "SteamAPI_Init", ""};
    bool none = true;
    for (const char* n : other) none = none && !ka::ioring_api_name(n);
    check(none && !ka::ioring_api_name(nullptr) && !ka::ioring_api_name(reinterpret_cast<const char*>(uintptr_t{7})) &&
              !ka::ioring_api_name(reinterpret_cast<const char*>(uintptr_t{0xFFFF})),
          "ioring.names: other names, null and ordinals pass");

    HMODULE kernelbase = reinterpret_cast<HMODULE>(uintptr_t{0x7ffd00000000});
    // The game's first lookup: not found, the error a missing export gives, nothing asked of the import, one kiln.log line.
    FARPROC q = ka::hk_GetProcAddress(kernelbase, "QueryIoRingCapabilities");
    check(q == nullptr && last_error == ERROR_PROC_NOT_FOUND && forwarded.empty(),
          "ioring.hook: QueryIoRingCapabilities is not found and never reaches the import");
    check(logged.size() == 1 && logged[0].find("QueryIoRingCapabilities") != std::string::npos &&
              logged[0].find("--disable-ioring") != std::string::npos,
          "ioring.hook: the first refusal is said once in kiln.log");
    last_error = 0;
    check(ka::hk_GetProcAddress(kernelbase, "CreateIoRing") == nullptr && last_error == ERROR_PROC_NOT_FOUND && logged.size() == 1 &&
              ka::g_ioring_refused.load() == 2,
          "ioring.hook: later ring lookups are refused without another line");
    // Everything else is the import's answer, as it was.
    check(ka::hk_GetProcAddress(kernelbase, "CreateFileW") == &found && forwarded.size() == 1 && forwarded[0] == "CreateFileW",
          "ioring.hook: another name reaches the import");
    check(ka::hk_GetProcAddress(kernelbase, reinterpret_cast<LPCSTR>(uintptr_t{42})) == &found && forwarded.size() == 2 &&
              forwarded[1] == "#ordinal",
          "ioring.hook: an ordinal reaches the import");

    // mel-1211b: a start with nothing for Kiln to serve leaves the game's I/O ring alone: every ring name reaches the import.
    ka::g_hidden = false;
    forwarded.clear();
    const size_t lines = logged.size();
    const uint32_t refused = ka::g_ioring_refused.load();
    check(ka::hk_GetProcAddress(kernelbase, "QueryIoRingCapabilities") == &found &&
              ka::hk_GetProcAddress(kernelbase, "CreateIoRing") == &found && forwarded.size() == 2 &&
              forwarded[0] == "QueryIoRingCapabilities" && logged.size() == lines && ka::g_ioring_refused.load() == refused,
          "ioring.keep: with nothing to serve the ring lookups reach the import, unrefused and unlogged");
    ka::g_hidden = true;

    // 0.2.0-dev.33.4 (Mel's 32.37 report): the startup line is written before any decision, so it must not say the game is "kept
    // off" the ring; it says the hook is in and the decision is pending, and the decision's own line (KA_IORING_DECISION) says
    // what this start does.
    {
        const std::string on = ka::ioring_gate_install_line(true), off = ka::ioring_gate_install_line(false);
        check(on.find("hook installed") != std::string::npos && on.find("decision pending") != std::string::npos &&
                  on.find("kept off") == std::string::npos && on.find("NOT") == std::string::npos,
              "ioring.startup-line: the installed hook is reported with the decision pending, not as a game kept off the ring");
        check(off.find("hook NOT installed") != std::string::npos && off.find("kept off") == std::string::npos &&
                  off.find("--disable-ioring") != std::string::npos && off.find("decision pending") == std::string::npos &&
                  off.find("empty file") == std::string::npos,
              "ioring.startup-line: a hook that is not installed is said as such");
        check(std::string(KA_IORING_DECISION).find("I/O ring decision") != std::string::npos &&
                  on.find("I/O ring decision") != std::string::npos,
              "ioring.startup-line: it points at the decision line, which starts \"I/O ring decision\"");
    }

    // ---- the setting: KILN_IORING wins over kiln.json "assets": {"ioRing": ...}; auto by default ----
    using ka::IoRingMode;
    check(ka::ioring_setting(nullptr, "").mode == IoRingMode::Auto && ka::ioring_setting(nullptr, "").source == "default",
          "ioring.setting: auto by default");
    check(ka::ioring_setting(nullptr, R"({"assets": {"ioRing": "off"}})").mode == IoRingMode::Off &&
              ka::ioring_setting(nullptr, R"({"assets": {"ioRing": "On"}})").mode == IoRingMode::On &&
              ka::ioring_setting(nullptr, R"({"assets": {"ioRing": "auto"}})").source == "kiln.json",
          "ioring.setting: kiln.json assets.ioRing off/on/auto (any case)");
    check(ka::ioring_setting(nullptr, "{\n  // comment\n  \"assets\": {\"ioRing\": false}\n}").mode == IoRingMode::Off &&
              ka::ioring_setting(nullptr, R"({"assets": {"ioRing": true}})").mode == IoRingMode::On,
          "ioring.setting: a comment and booleans are read");
    check(ka::ioring_setting("0", R"({"assets": {"ioRing": "on"}})").mode == IoRingMode::Off &&
              ka::ioring_setting("on", R"({"assets": {"ioRing": "off"}})").mode == IoRingMode::On &&
              ka::ioring_setting("on", "").source == "KILN_IORING",
          "ioring.setting: KILN_IORING wins over kiln.json");
    {
        const auto bad = ka::ioring_setting("maybe", R"({"assets": {"ioRing": "off"}})");
        const auto bad2 = ka::ioring_setting(nullptr, R"({"assets": {"ioRing": 3}})");
        check(bad.mode == IoRingMode::Off && bad.source == "kiln.json" && bad.ignored == "KILN_IORING=maybe" &&
                  bad2.mode == IoRingMode::Auto && bad2.ignored.find("ioRing 3") != std::string::npos &&
                  ka::ioring_setting(nullptr, "not json").mode == IoRingMode::Auto &&
                  ka::ioring_setting(nullptr, R"({"assets": 1})").mode == IoRingMode::Auto,
              "ioring.setting: an unknown value is ignored (and named); unreadable kiln.json is the default");
    }

    {
        std::string why;
        ka::wine = true;
        check(!ka::ring_here(&why) && ka::query_calls == 0 && why.find("Wine/Proton") != std::string::npos,
              "ioring.probe: Wine/Proton never calls ring exports, even when present");
        ka::wine = false;
        ka::command_line = L"game --disable-ioring";
        check(!ka::ring_here(&why) && ka::query_calls == 0, "ioring.probe: launch option wins");
        ka::command_line = L"game";
        ka::has_ring = false;
        check(!ka::ring_here(&why) && ka::query_calls == 0, "ioring.probe: older Windows without ring exports");
        ka::has_ring = true;
        ka::query_result = -1;
        check(!ka::ring_here(&why) && ka::query_calls == 1, "ioring.probe: capability query failed");
        ka::query_result = 0;
        check(ka::ring_here(&why) && ka::query_calls == 2, "ioring.probe: native ring available");
    }

    // ---- the decision ----
    {
        // Without the disk container: "auto" before 0.2.0-dev.33.20, and what a start falls back to when the file is not admitted.
        ka::IoRingInputs in;
        in.disk_default = false;
        check(!ka::decide_ioring(in).hide && ka::decide_ioring(in).needers.empty() &&
                  ka::decide_ioring(in).why == ka::IoRingWhy::Nothing,
              "ioring.decide: no mods: the ring stays");
        in.active = {"more-flame-altars"};
        in.remembered = {"icons-mod"};
        check(!ka::decide_ioring(in).hide, "ioring.decide: a remembered mod that is not loaded does not count");
        in.active.push_back("icons-mod");
        auto d = ka::decide_ioring(in);
        check(d.hide && d.needers == std::vector<std::string>{"icons-mod"} && d.why == ka::IoRingWhy::Serving,
              "ioring.decide: a loaded mod that had files to serve at an earlier start hides the ring");
        in.remembered = {"emf:big_stacks", "greeneye:shiny"};
        in.active = {"big_stacks"};
        d = ka::decide_ioring(in);
        check(d.hide && d.needers == std::vector<std::string>{"greeneye:shiny"},
              "ioring.decide: a remembered mod of a loader the profile does not list counts; an EMF mod needs its \"emf:\" id loaded");
        in.active.push_back("emf:big_stacks");
        check(ka::decide_ioring(in).needers == (std::vector<std::string>{"emf:big_stacks", "greeneye:shiny"}),
              "ioring.decide: a loaded EMF mod's remembered \"emf:<id>\" counts");
        in.remembered.clear();
        in.active = {"more-flame-altars"};
        in.serving = {"kiln.vfx", "", "glow-mod", "glow-mod"};
        d = ka::decide_ioring(in);
        check(d.hide && d.needers == (std::vector<std::string>{"glow-mod", "kiln.vfx"}),
              "ioring.decide: files registered now hide the ring (names sorted, once each, empty ones left out)");
        in.serving.clear();
        in.fresh = {"new-mod", "new-mod"};
        d = ka::decide_ioring(in);
        check(d.hide && d.why == ka::IoRingWhy::Serving && d.needers.empty() && d.fresh == std::vector<std::string>{"new-mod"},
              "ioring.decide: a new or updated mod's first start serves files as before (what it registers is not known yet)");
        in.fresh.clear();
        in.ring = false;
        d = ka::decide_ioring(in);
        check(d.hide && d.why == ka::IoRingWhy::NoRing,
              "ioring.decide: no I/O ring here (Windows 10, Wine, --disable-ioring): Kiln's container joins the queue as before");
        in.ring = true;
        in.client = false;
        d = ka::decide_ioring(in);
        check(d.hide && d.why == ka::IoRingWhy::Server, "ioring.decide: a server keeps Kiln's container in its queue as before");
        in.client = true;
        in.serving = {"glow-mod"};
        in.mode = IoRingMode::On;
        d = ka::decide_ioring(in);
        check(!d.hide && d.needers.size() == 1 && d.why == ka::IoRingWhy::On, "ioring.decide: \"on\" keeps the ring, and still names who needs Kiln");
        in.client = false;
        d = ka::decide_ioring(in);
        check(d.hide && d.why == ka::IoRingWhy::Server, "ioring.decide: a shared on setting never drops the server's files");
        in.client = true;
        in.ring = false;
        d = ka::decide_ioring(in);
        check(d.hide && d.why == ka::IoRingWhy::NoRing, "ioring.decide: on cannot drop files when the game has no ring");
        in.ring = true;
        in.mode = IoRingMode::Off;
        in.serving.clear();
        check(ka::decide_ioring(in).hide && ka::decide_ioring(in).why == ka::IoRingWhy::Off,
              "ioring.decide: \"off\" hides the ring with nothing to serve (the old behaviour)");
    }

    // ---- "disk" (assets.disk_container): the ring stays, Kiln's container is a real file; protective until observed ----
    {
        check(ka::ioring_setting(nullptr, R"({"assets": {"ioRing": "Disk"}})").mode == IoRingMode::Disk &&
                  ka::ioring_setting("disk", R"({"assets": {"ioRing": "off"}})").mode == IoRingMode::Disk &&
                  std::string(ka::ioring_mode_name(IoRingMode::Disk)) == "disk",
              "ioring.disk: \"disk\" is read from kiln.json and KILN_IORING (any case), and named");
        check(ka::kIoRingDiskByDefault && ka::ioring_wants_disk(IoRingMode::Auto, true, true) &&
                  ka::IoRingInputs{}.disk_default,
              "ioring.disk: \"auto\" asks for the disk container by default (0.2.0-dev.33.20)");
        check(ka::ioring_wants_disk(IoRingMode::Disk, true, true) && !ka::ioring_wants_disk(IoRingMode::Disk, false, true) &&
                  !ka::ioring_wants_disk(IoRingMode::Disk, true, false) && !ka::ioring_wants_disk(IoRingMode::On, true, true) &&
                  !ka::ioring_wants_disk(IoRingMode::Off, true, true) && ka::ioring_wants_disk(IoRingMode::Auto, true, true, true) &&
                  !ka::ioring_wants_disk(IoRingMode::Auto, false, true) && !ka::ioring_wants_disk(IoRingMode::Auto, true, false) &&
                  !ka::ioring_wants_disk(IoRingMode::Auto, true, true, false),
              "ioring.disk: asked for only on a client whose game takes the ring, with \"disk\" or \"auto\" (while default)");
        ka::IoRingInputs in;
        in.mode = IoRingMode::Disk;
        in.serving = {"icons-mod"};
        in.disk = true;
        auto d = ka::decide_ioring(in);
        check(!d.hide && d.disk && d.why == ka::IoRingWhy::Disk && d.needers == std::vector<std::string>{"icons-mod"},
              "ioring.disk: admitted, the ring stays and the container is the disk file (still naming who needs Kiln)");
        in.disk = false;
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::DiskFailed,
              "ioring.disk: not admitted, the start decides as \"auto\" (hidden: files to serve), and says the disk failed");
        in.serving.clear();
        d = ka::decide_ioring(in);
        check(!d.hide && !d.disk && d.why == ka::IoRingWhy::DiskFailed,
              "ioring.disk: not admitted with nothing to serve: the ring stays, as \"auto\"");
        in.disk = true;
        in.client = false;
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::Server, "ioring.disk: a server keeps the queue Kiln serves");
        in.client = true;
        in.ring = false;
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::NoRing, "ioring.disk: no ring (Windows 10, Wine, --disable-ioring): the queue Kiln serves");
        in.ring = true;
        in.mode = IoRingMode::Auto;
        in.serving = {"icons-mod"};
        in.disk_default = false;
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::Serving, "ioring.disk: \"auto\" never uses an admitted container unless it is the default");
        in.disk_default = true;
        d = ka::decide_ioring(in);
        check(!d.hide && d.disk && d.why == ka::IoRingWhy::Disk, "ioring.disk: \"auto\" uses it once it is the default");
        in.disk = false;
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::DiskFailed,
              "ioring.disk: \"auto\" (default) not admitted decides without it (hidden: files to serve), and says the disk failed");
        in.serving.clear();
        d = ka::decide_ioring(in);
        check(!d.hide && !d.disk && d.why == ka::IoRingWhy::DiskFailed,
              "ioring.disk: \"auto\" (default) not admitted with nothing to serve: the ring stays");
        in.mode = IoRingMode::Off;
        in.serving = {"icons-mod"};
        d = ka::decide_ioring(in);
        check(d.hide && !d.disk && d.why == ka::IoRingWhy::Off, "ioring.disk: \"off\" is the player's way back to the memory container");
        in.disk = true;
        in.mode = IoRingMode::On;
        d = ka::decide_ioring(in);
        check(!d.hide && !d.disk && d.why == ka::IoRingWhy::On, "ioring.disk: \"on\" never uses it");
    }

    // ---- kiln/state/ioring-mods.json ----
    {
        ka::IoRingState st;
        st.mods = {"b", "a", "b", ""};
        st.seen = {"a@1.0", "b@"};
        const std::string text = ka::ioring_state_json(st);
        const auto back = ka::parse_ioring_state(text);
        check(back.mods == (std::vector<std::string>{"a", "b"}) && back.seen == (std::vector<std::string>{"a@1.0", "b@"}),
              "ioring.state: written and read back, sorted, once each");
        const auto empty = [](const ka::IoRingState& s) { return s.mods.empty() && s.seen.empty(); };
        check(empty(ka::parse_ioring_state("")) && empty(ka::parse_ioring_state("[]")) && empty(ka::parse_ioring_state("{\"mods\": [\"a\"")) &&
                  empty(ka::parse_ioring_state(R"({"format": 2, "mods": ["a"]})")) &&
                  empty(ka::parse_ioring_state(R"({"format": "1", "mods": ["a"]})")) &&
                  empty(ka::parse_ioring_state(R"({"format": 1.5, "mods": ["a"]})")) &&
                  empty(ka::parse_ioring_state(R"({"format": 1, "mods": {"a": 1}, "seen": "a@1"})")) &&
                  ka::parse_ioring_state(R"({"format": 1, "mods": [1, "x", null, ""]})").mods == std::vector<std::string>{"x"},
              "ioring.state: an unreadable, other-format or odd file reads as nothing (a string format does not throw)");
        std::vector<std::string> many;
        for (int i = 0; i < 600; ++i) many.push_back("m" + std::to_string(1000 + i));
        ka::IoRingState big;
        big.mods = many;
        big.seen = {"m1000@1", "m1599@1"};
        check(ka::parse_ioring_state(ka::ioring_state_json(big)).mods.size() == ka::kIoRingRememberMax, "ioring.state: at most 512 mods");
        check(ka::parse_ioring_state(ka::ioring_state_json(big)).seen == std::vector<std::string>{"m1000@1"},
              "ioring.state: a mod whose files fell out of the list is learned again");

        // which mods are new or changed since an earlier start
        const std::vector<ka::IoRingMod> active = {{"a", "a@1.0"}, {"b", "b@2.0"}, {"c", "c@"}, {"", "@"}};
        check(ka::ioring_fresh(active, {"a@1.0", "b@1.0"}) == (std::vector<std::string>{"b", "c"}),
              "ioring.fresh: a new mod and an updated one are fresh; a known version is not");
        check(ka::ioring_fresh(active, {}) == (std::vector<std::string>{"a", "b", "c"}),
              "ioring.fresh: no state file (the first start of this Kiln): every mod is fresh, so the start serves as before");

        // what a start leaves: an updated mod is learned again, this start's registrations come back, the load order is seen
        ka::IoRingState was;
        was.mods = {"a", "b", "gone"};
        was.seen = {"a@1.0", "b@1.0", "gone@1"};
        const auto after = ka::ioring_state_after(was, {"b", "c"}, {"c"}, active);
        check(after.mods == (std::vector<std::string>{"a", "c", "gone"}),
              "ioring.after: a fresh mod's old entry goes; what registered this start stays; others (a removed mod) are kept");
        check(after.seen == (std::vector<std::string>{"a@1.0", "b@2.0", "c@", "gone@1"}),
              "ioring.after: only the last learned version of an updated mod counts");
        ka::IoRingInputs rollback;
        rollback.active = {"b"};
        rollback.remembered = after.mods;
        rollback.fresh = ka::ioring_fresh({{"b", "b@1.0"}}, after.seen);
        check(ka::decide_ioring(rollback).hide,
              "ioring.after: a profile switching back to a version with late files serves them on its first start");
        // the next start with the same mods: nothing fresh, and only what registered counts
        check(ka::ioring_fresh(active, after.seen).empty(), "ioring.after: the next start finds no fresh mod");
        ka::IoRingInputs next;
        next.active = {"a", "b", "c"};
        next.remembered = after.mods;
        const auto d2 = ka::decide_ioring(next);
        check(d2.hide && d2.needers == (std::vector<std::string>{"a", "c"}), "ioring.after: the next start hides the ring for the mods that registered");
        ka::IoRingState quiet;
        quiet.seen = after.seen;
        next.remembered = ka::ioring_state_after(quiet, {}, {}, active).mods;
        check(!ka::decide_ioring(next).hide, "ioring.after: mods that registered nothing keep the game's I/O ring from their second start");
        ka::IoRingState full;
        for (size_t i = 0; i < ka::kIoRingSeenMax; ++i) full.seen.push_back("x" + std::to_string(i) + "@1");
        check(ka::ioring_state_after(full, {}, {}, active).seen.size() <= active.size(), "ioring.after: at the cap the seen list starts over");
    }
    check(ka::ioring_names({"a"}) == "a" && ka::ioring_names({"a", "b", "c"}) == "a, b and c" &&
              ka::ioring_names({"a", "b", "c"}, 2) == "a, b and 1 more",
          "ioring.names: a list for kiln.log");
    return failures ? 1 : 0;
}
