// SPDX-License-Identifier: MIT
// The boot order around kiln.launch's freeze: boot.cpp's boot(), from its first line up to the signatures step, cut out
// of the file as it is (test-launch.sh) and run against stubs that record each call. A fake native mod of phase
// "early" and a fake early plugin read kiln.launch through the core's table (src/launch.cpp, as it is) and must see it
// frozen. An idle start skips the chain, native mods and early plugins.
// LP1b: they also read build_verified, which is boot's own build_verified answer handed to the freeze (0 for backend
// none), under each verified x policy combination, hosted and kiln. Staged mod updates (staged.h) are applied once
// kiln.log is open and before kiln.json, the profile or any native mod is read, in safe idle too.
// The launcher's Continue (kiln/unverified-start.json, config.cpp launcher_allowed_unverified) is read on every client
// start, after the build check; on an unverified ask client it answers for the dialog, which then does not show.
// Servers never read it, and play-once no-mods or a side opt-out (verified-only) still win.
// (0.2.0-dev.32.14) The save backup at an unverified build's first start (save_backup.h): every start of an unverified
// build asks for it, once, whatever the answer and on either side, after the build check and the launcher's answer and
// before the question (which names the backup it made), the proxy chain, the freeze, native mods, early hooks and early
// plugins; a verified build's start never does.
// (0.2.0-dev.33.23) The copy before a start without Kiln's mods (save_backup.h run_idle): asked for when the game image
// cannot be parsed and after a boot that threw, once; boot.cpp's unwatched (cut out as it is) says yes for every start on
// which the managed side cannot compare a loaded world with its record, and no for one on which it can.
// The proxy chain: boot.cpp's start_proxy_chain and kiln_boot_with_chain (cut out as they are) ask the proxy for the
// player's chained DLLs once per start; a boot that throws before that point still loads them after the error (as the
// proxy did before the core decided them), and never a second time when boot() had already asked.
#include <algorithm>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <stdexcept>
#include <string>
#include <string_view>
#include <vector>

#include "boot_with_chain.h"
#include "launch.h"
#include "services/kiln_content.h"
#include "services/kiln_profile.h"
#include "services/kiln_saves.h"

namespace {
int checks = 0, failures = 0;
void check(bool ok, const std::string& what) {
    ++checks;
    if (!ok) {
        ++failures;
        std::fprintf(stderr, "FAIL %s\n", what.c_str());
    }
}
std::vector<std::string> calls;
bool g_image_ok = true, g_verified = true, g_policy_any = false, g_kiln = false;
std::string g_safe_idle_seen;
bool g_ask = false, g_yes = false, g_server = false, g_no_mods = false;
bool g_launcher_yes = false;  // kiln/unverified-start.json names this build (the player pressed Continue in the launcher)
bool g_verified_seen = false;  // the verified boot handed to the freeze
int g_freezes = 0;
std::string g_throw_at;       // the stub that throws (an exception in boot()), empty: none
bool g_throw_other = false;   // throw something that is no std::exception
bool g_profile_seen = false;  // allow_profile of the last chain call
bool g_error_log_fails = false;
bool g_native_never = false;  // kiln.json native.policy never

void maybe_throw(const char* at) {
    if (g_throw_at != at) return;
    calls.push_back(std::string("throw at ") + at);
    if (g_throw_other) throw 42;
    throw std::runtime_error(at);
}

// What a plugin sees when it asks kiln.launch at this moment.
std::string read_launch(const char* who) {
    KilnLaunchStatus st{};
    st.size = sizeof st;
    const KilnResult rc = kiln::launch::table()->status(&st);
    return std::string(who) + (rc == KILN_OK && st.frozen == 1 ? ": frozen " + std::string(kiln::launch::backend_name(st.backend)) +
                                                                     ", verified " + std::to_string(st.build_verified)
                                                             : ": not frozen");
}
}  // namespace

#define KLOG_I(...) (void)0
#define KLOG_W(...) (void)0
#define KLOG_E(...) (void)0
#define KILN_BUILD "+test"
using DWORD = unsigned long;
using LPWSTR = wchar_t*;
std::vector<std::wstring> command_args;
std::vector<LPWSTR> command_argv;
const wchar_t* GetCommandLineW() { return L"test command"; }
LPWSTR* CommandLineToArgvW(const wchar_t*, int* count) {
    command_argv.clear();
    for (auto& arg : command_args) command_argv.push_back(arg.data());
    *count = static_cast<int>(command_argv.size());
    return command_argv.empty() ? nullptr : command_argv.data();
}
void LocalFree(LPWSTR*) {}
inline DWORD GetCurrentProcessId() { return 1; }
inline int SetEnvironmentVariableW(const wchar_t*, const wchar_t*) { return 1; }  // boot.cpp drops EMF's handoff when it ends

namespace kiln {
enum class BuildPolicy { Ask, VerifiedOnly, Any };
enum class NativePolicy { Always, VerifiedOnly, Never };
constexpr std::string_view kVersion = "0.2.0-dev";
struct BootFacts {
    double started_ms = 0;
    std::string started;
    std::string boot_id, boot_started;  // boot.json "bootId", "bootStarted" (0.2.0-dev.32.17)
    bool image_ok = false, verified = false, hooks = false, unverified_allowed = false;
    std::string safe_idle;
    bool clr_started = false;
    std::string clr_error;
    std::vector<std::string> errors;
};
void without_mods_backup(uint32_t, const char* without_mods, const std::string& why, BootFacts* f) {
    calls.push_back("modded worlds copied: " + std::string(without_mods) + ", " + why + (f ? "" : ", after a failure"));
}
void without_mods_backup_after_failure() { without_mods_backup(KILN_SIDE_CLIENT, "safe-idle", "failed", nullptr); }
bool g_tick = true, g_content = true, g_saves = true;
uint32_t g_saves_features = KILN_SAVES_CAN_LOAD;
namespace tick { bool installed() { return g_tick; } }
KilnResult KILN_CALL saves_status(KilnSavesStatus* st) { st->features = g_saves_features; return KILN_OK; }
const void* KILN_CALL any_service(KilnStr name, uint32_t) {
    static KilnSavesApi saves{};
    saves.status = &saves_status;
    static int content = 0;
    const std::string_view n(name.ptr, name.len);
    if (n == KILN_SAVES_SERVICE) return g_saves ? &saves : nullptr;
    return n == KILN_CONTENT_SERVICE && g_content ? &content : nullptr;
}
const KilnApi* api() {
    static KilnApi a{};
    a.service = &any_service;
    return &a;
}
struct Image {
    uint32_t side = KILN_SIDE_CLIENT;
    std::string sha256 = std::string(64, 'e');
};
const Image& image() {
    static Image i;
    i.side = g_server ? KILN_SIDE_SERVER : KILN_SIDE_CLIENT;
    return i;
}
struct Config {
    bool preview_all = false;
    BuildPolicy policy = BuildPolicy::Ask;
    NativePolicy native_policy = NativePolicy::Always;
    std::vector<std::string> preview;
    bool clr = true;
};
bool g_clr = true;
const Config& config() {
    static Config c;
    c.clr = g_clr;
    c.policy = g_policy_any ? BuildPolicy::Any : g_ask ? BuildPolicy::Ask : BuildPolicy::VerifiedOnly;
    c.native_policy = g_native_never ? NativePolicy::Never : NativePolicy::Always;
    return c;
}
struct BootInfo {
    uint64_t addon_log_size = 0;
    uint32_t play_once = KILN_PLAY_ONCE_NONE;
    uint32_t chain_count = 0;
} g_boot_info;
// boot.cpp's proxy handshake state (kiln_boot_with_chain sets it; start_proxy_chain reads it)
bool g_booted = false;
std::string g_boot_id;
bool g_chain_started = false;
bool g_chain_allowed = true;
PrepareChainFn g_prepare_chain = nullptr;
const KilnBootInfo* g_proxy_boot_info = nullptr;
void take_boot_info(const KilnBootInfo*) {}
void snapshot_entry() {}
void init_paths() {}
double now_ms() { return 0; }
std::string utc_now() { return "now"; }
void log_proxy() {}
void staged_boot() { calls.push_back("staged"); maybe_throw("staged"); }
void load_config() { calls.push_back("kiln.json"); maybe_throw("kiln.json"); }
bool init_image() { return g_image_ok; }
const char* side_by_name() { return "client"; }
std::vector<std::string> start_plan() { return {}; }
void check_entry_patch(BootFacts&) {}
void write_boot_json(const BootFacts&) {}
std::string new_boot_id() { return "0123456789abcdef0123456789abcdef"; }
void apply_side(uint32_t) {}
const char* side_name(uint32_t) { return "client"; }
// build packs (packs.h): chosen once before the record is read; none here
struct Paths {
    std::filesystem::path kiln, sigdb;
};
const Paths& paths() {
    static Paths p;
    return p;
}
std::wstring to_wide(std::string_view s) { return std::wstring(s.begin(), s.end()); }
namespace packs {
struct Skipped {
    std::string folder, reason;
};
struct Selection {
    std::string id, created;
    std::filesystem::path dir;
    std::string reason;
    std::vector<Skipped> skipped;
    bool active() const { return !id.empty(); }
};
template <class Check>
Selection select(const std::filesystem::path&, const std::filesystem::path&, uint32_t, std::string_view, std::string_view,
                 std::string_view, Check&&) {
    return {};
}
const Selection& active() {
    static Selection s;
    return s;
}
void set_active(Selection) {}
}  // namespace packs
void set_build_pack(const std::filesystem::path&) {}
bool build_verified(uint32_t, const std::string&, std::string* note) {
    *note = "not in the build records";
    calls.push_back("verified");
    maybe_throw("verified");
    return g_verified;
}
// The build record's holds (config.h, docs/kiln/sigport.md "Holds"): read under every policy, handed to the gate
// (boot.cpp's gate_holds) before any native mod or early plugin can read a held capability row.
struct BuildHold {
    std::string name, reason;
    bool capability = false;
};
std::vector<BuildHold> build_holds(uint32_t, const std::string&) {
    calls.push_back("holds");
    maybe_throw("holds");
    return {{"ai.target", "r", true}};
}
// The record's qualifications (config.h, since 0.2.0-dev.32.15): read beside the holds, handed to sigdb after resolution.
struct BuildQualification {
    std::string name;
};
std::vector<BuildQualification> build_qualifications(uint32_t, const std::string&) { return {}; }
void gate_holds(const std::vector<BuildHold>& holds, const std::vector<BuildHold>& features) {
    calls.push_back("gate holds " + std::to_string(holds.size()) + "/" + std::to_string(features.size()));
}
void allow_unverified_session() {}
bool ask_unverified_build(const std::string&, const std::string& backup) {
    calls.push_back(backup == "kiln\\backups\\new-build\\made" ? "prompt" : "prompt without the backup");
    return g_yes;
}
bool launcher_allowed_unverified(const std::string&, const std::string&) { calls.push_back("launcher answer"); return g_launcher_yes; }
void warn_unverified_build(uint32_t, const std::string&) { calls.push_back("warning"); }
std::string new_build_backup(uint32_t, BootFacts&) {
    calls.push_back("save backup");
    return "kiln\\backups\\new-build\\made";
}
namespace log {
void start() { calls.push_back("kiln.log"); }
void writef(int, const char*, const char*, ...) {
    calls.push_back("boot failed");
    if (g_error_log_fails) throw std::bad_alloc();
}
}  // namespace log
namespace profile {
struct State {
    uint32_t mode = KILN_PROFILE_ACTIVE;
    std::string file, error;
};
void load() { calls.push_back("profile"); maybe_throw("profile"); }
const State& state() {
    static State s;
    return s;
}
}  // namespace profile
namespace sigdb {
inline void code_patch_map() {}
inline bool check_overlay(const std::filesystem::path&, const std::filesystem::path&, std::string*) { return false; }
}  // namespace sigdb
namespace hooks {
void add_map_extension(void (*)()) {}
bool serve_early() { calls.push_back("early hooks"); return true; }
}  // namespace hooks
namespace compat {
void init() {}
void apply_early() { calls.push_back("compat early"); maybe_throw("compat early"); }
}  // namespace compat
namespace progress_state {
std::string utc_now_ms() { return "now"; }
void begin(const std::string&, const char*, double, const std::string&, const std::vector<std::string>&) {}
void step(const char*, std::string_view label = {}, std::string_view = {}, uint64_t = 0, uint64_t = 0) {
    if (label == "Checking build-record holds") maybe_throw("after answer");
}
void idle(const std::string&) {}
void failed(std::string_view) { calls.push_back("progress failed"); }
}  // namespace progress_state
namespace caps {
void core_rows(bool, bool, const std::string&) {}
void boot_complete() {}
void set_boot(const std::string&, const std::string&) {}
}  // namespace caps
namespace gate::game_functions { inline void annotate_map_targets() {} }
namespace emf_loader { inline constexpr wchar_t kRunningVar[] = L"KILN_INTERNAL_EMF_LOADER_RUNNING"; }
namespace gates {
void configure(uint32_t, bool, const std::vector<std::string>&) { calls.push_back("gates"); maybe_throw("gates"); }
}  // namespace gates
namespace foreign { void wait_for_scanners(uint64_t) { calls.push_back("scanners"); } }
namespace native_mods {
void discover(bool) { calls.push_back("discover"); maybe_throw("discover"); }
void run_early() { calls.push_back(read_launch("native early mod")); }
void run_late() { calls.push_back(read_launch("chain [late]")); }
}  // namespace native_mods
namespace early_plugins {
void settle_prepass() {}
void run() { calls.push_back(read_launch("early plugin")); }
}
namespace launch {
// launch_boot.cpp's freeze_at_boot reads kiln.json, the profile and the plan; here it freezes what the case expects:
// hosted unless idle (no kiln.json), or kiln for the kiln cases (a plan's selection, unless idle), with boot's verified
// as launch_boot.cpp sets it (test-launch.sh checks that line in launch_boot.cpp itself).
void freeze_at_boot(uint32_t, bool verified, const std::string& safe_idle) {
    ++g_freezes;
    g_safe_idle_seen = safe_idle;
    g_verified_seen = verified;
    Inputs in;
    set_idle(in, safe_idle, KILN_PROFILE_ACTIVE, true);
    Decision d = decide(in);
    if (g_kiln && d.backend != KILN_LAUNCH_BACKEND_NONE) d.backend = KILN_LAUNCH_BACKEND_KILN, d.reason_code = KILN_LAUNCH_REASON_PLAN;
    d.build_verified = verified ? 1u : 0u;
    freeze(d, 42, 1);
    calls.push_back("freeze");
}
}  // namespace launch

namespace {
#include "launch_boot_chain.inc"
#include "launch_boot_order.inc"
#include "launch_boot_unwatched.inc"
}  // namespace
}  // namespace kiln

#include "launch_boot_entry.inc"

namespace {
size_t at(const std::string& what) {
    for (size_t i = 0; i < calls.size(); ++i)
        if (calls[i] == what) return i;
    return calls.size();
}
size_t count(const std::string& what) {
    size_t n = 0;
    for (const auto& c : calls) n += c == what;
    return n;
}
// The proxy's prepare_chain, as kiln_boot_with_chain is handed it: each call written down.
void KILN_CALL record_chain(bool allow_mods, bool allow_profile) {
    calls.push_back(allow_mods ? "chain allowed" : "chain skipped");
    g_profile_seen = allow_profile;
}
void reset(bool image_ok, bool verified, bool policy_any, bool kiln, bool ask, bool yes, bool server, bool no_mods,
           bool launcher = false) {
    calls.clear();
    g_freezes = 0;
    g_safe_idle_seen.clear();
    g_verified_seen = !verified;
    g_image_ok = image_ok, g_verified = verified, g_policy_any = policy_any, g_kiln = kiln;
    g_ask = ask, g_yes = yes, g_server = server, g_no_mods = no_mods;
    g_launcher_yes = launcher;
    g_throw_at.clear();
    g_throw_other = false;
    g_native_never = false;
    g_error_log_fails = false;
    kiln::g_boot_info.play_once = g_no_mods ? KILN_PLAY_ONCE_NO_MODS : KILN_PLAY_ONCE_NONE;
    kiln::g_booted = false;
    kiln::g_chain_started = false;
    kiln::g_chain_allowed = true;
    kiln::g_prepare_chain = record_chain;
    kiln::launch::reset_for_tests();
}
void run_case(const char* name, bool image_ok, bool verified, bool policy_any, bool kiln = false,
              bool ask = false, bool yes = false, bool server = false, bool no_mods = false, bool launcher = false) {
    reset(image_ok, verified, policy_any, kiln, ask, yes, server, no_mods, launcher);
    kiln::boot();
    check(g_freezes == 1, std::string(name) + ": frozen exactly once");
    std::string seen;
    for (const auto& c : calls) seen += "[" + c + "] ";
    check(count("chain allowed") + count("chain skipped") == 1, std::string(name) + ": the chain is asked for once: " + seen);
    check(at("kiln.log") < at("staged") && at("staged") < at("kiln.json") && at("staged") < at("profile") &&
              at("staged") < at("discover") && at("staged") < at("freeze"),
          std::string(name) + ": staged mod updates after kiln.log opens, before kiln.json, the profile and native mods: " + seen);
    if (!image_ok) {
        check(at("chain allowed") < at("freeze") && at("freeze") < at("chain [late]: frozen none, verified 0"),
              std::string(name) + ": unreadable images retain the chain fallback");
        check(g_safe_idle_seen == "the game image cannot be parsed", std::string(name) + ": with the safe-idle reason");
        check(!g_verified_seen, std::string(name) + ": the build was never asked");
        check(count("modded worlds copied: safe-idle, the game image cannot be parsed") == 1,
              std::string(name) + ": the worlds with mod content are copied first: " + seen);
        return;
    }
    const bool prompts = !verified && ask && !server && !no_mods && !launcher;
    const bool runs = verified || policy_any || (ask && (server || ((yes || launcher) && !no_mods)));
    check(g_verified_seen == verified, std::string(name) + ": the freeze gets the actual verification result");
    check((at("prompt") < calls.size()) == prompts,
          std::string(name) + ": prompt only for unverified ask clients the launcher did not answer for: " + seen);
    check((at("launcher answer") < calls.size()) == !server && count("launcher answer") <= 1,
          std::string(name) + ": the launcher's answer is read once on every client start, never on a server: " + seen);
    if (!server)
        check(at("verified") < at("launcher answer") &&
                  at("launcher answer") < std::min(at("prompt"), at(runs ? "chain allowed" : "chain skipped")),
              std::string(name) + ": the launcher's answer is read after the build check, before the prompt and the chain: " + seen);
    if (prompts)
        check(at("verified") < at("prompt") && at("prompt") < at(runs ? "chain allowed" : "chain skipped"),
              std::string(name) + ": prompt before chained DLLs");
    check((at("warning") < calls.size()) == (!verified && runs),
          std::string(name) + ": warns whenever mods run on an unverified build");
    check(count("save backup") == (verified ? 0u : 1u),
          std::string(name) + ": the save backup is asked for once on every unverified start, never on a verified one: " + seen);
    if (!verified)
        check(at("verified") < at("save backup") && (server || at("launcher answer") < at("save backup")) &&
                  (!prompts || at("save backup") < at("prompt")) &&
                  at("save backup") < at(runs ? "chain allowed" : "chain skipped") && at("save backup") < at("freeze") &&
                  at("save backup") < at("discover") && at("save backup") < at("early hooks") &&
                  at("save backup") < at("native early mod: frozen " + std::string(kiln ? "kiln" : "hosted") + ", verified 0"),
              std::string(name) + ": the save backup after the build check and the launcher's answer, before the question, "
                                  "the chain, the freeze, native mods and every early hook: " + seen);
    check(at("verified") < at("holds") && at("holds") < at("gate holds 1/0") &&
              at("gates") < at("gate holds 1/0") && at("gate holds 1/0") < at("freeze"),
          std::string(name) + ": record holds precede native and plugin loading: " + seen);
    if (runs) {
        const std::string backend = std::string(kiln ? "kiln" : "hosted") + ", verified " + (verified ? "1" : "0");
        check(at("gate holds 1/0") < at("chain allowed") && at("chain allowed") < at("discover"),
              std::string(name) + ": the chain loads after holds and before discovery");
        check(at("compat early") < at("freeze") && at("freeze") < at("discover") && at("freeze") < at("scanners"),
              std::string(name) + ": freeze after compat rules, before native mods and scans");
        check(at("freeze") < at("native early mod: frozen " + backend) &&
                  at("early hooks") < at("early plugin: frozen " + backend) &&
                  at("early plugin: frozen " + backend) < calls.size(),
              std::string(name) + ": native mods and early plugins see the frozen decision: " + seen);
        check(g_safe_idle_seen.empty(), std::string(name) + ": no safe idle at the freeze");
    } else {
        check(at("chain skipped") < at("freeze") && at("discover") == calls.size() && at("early hooks") == calls.size() &&
                  at("early plugin: frozen none, verified 0") == calls.size(),
              std::string(name) + ": idle without chain, native mods or early hooks/plugins: " + seen);
        check(g_safe_idle_seen.find(no_mods ? "without mods" : prompts ? "declined" : "policy is verified-only") != std::string::npos,
              std::string(name) + ": idle reason reaches the freeze: " + g_safe_idle_seen);
    }
}
// kiln_boot_with_chain with boot() throwing in the stub `stage` (a std::exception, or with `other` something else):
// KILN_ERR_INTERNAL, and the chain asked for exactly once. `before`: the stage comes before boot()'s chain step, so the
// chain loads after the error, allowed (the proxy's own rules, play-once no-mods among them, still apply). `declined`:
// an unverified ask client whose player said No (the chain skipped) then fails: nothing loads after all.
void run_failure(const char* stage, bool before, bool other = false, bool declined = false, bool native_never = false, bool opted_out = false) {
    const std::string name = std::string("boot throws at ") + stage + (other ? " (not a std::exception)" : "") +
                             (declined ? " after a declined prompt" : "") + (native_never ? ", native.policy never" : "");
    if (declined) reset(true, false, false, false, true, false, false, false);
    else reset(true, !opted_out, false, false, false, false, false, false);
    g_native_never = native_never;
    g_throw_at = stage;
    g_throw_other = other;
    g_profile_seen = false;
    KilnBootInfo info{};
    const KilnResult rc = kiln_boot_with_chain(&info, record_chain);
    std::string seen;
    for (const auto& c : calls) seen += "[" + c + "] ";
    check(rc == KILN_ERR_INTERNAL, name + ": the boot failed");
    check(at("throw at " + std::string(stage)) < calls.size(), name + ": the stub threw: " + seen);
    check(count("chain allowed") + count("chain skipped") == 1, name + ": the chain is asked for exactly once: " + seen);
    check(at("progress failed") < calls.size(), name + ": progress.json says failed: " + seen);
    check(count("modded worlds copied: safe-idle, failed, after a failure") == 1 &&
              at("boot failed") < at("modded worlds copied: safe-idle, failed, after a failure"),
          name + ": the worlds with mod content are copied after the error, before the game runs: " + seen);
    if (declined || opted_out) {
        check(count("chain skipped") == 1 && count("chain allowed") == 0, name + ": the declined start loads no chain: " + seen);
    } else if (before) {
        check(at("throw at " + std::string(stage)) < at("boot failed") && at("boot failed") < at("chain allowed") &&
                  g_profile_seen == !native_never,
              name + ": the chain loads after the error, the profile's DLLs unless native.policy is never: " + seen);
    } else {
        check(at("chain allowed") < at("throw at " + std::string(stage)), name + ": the chain loaded before the error: " + seen);
    }
    // a second call of the export (the proxy calls it once; an older proxy could call kiln_boot too) changes nothing
    calls.clear();
    check(kiln_boot_with_chain(&info, record_chain) == KILN_OK && calls.empty(), name + ": a second boot call does nothing");
}
// boot.cpp's unwatched, as it is, at the end of a boot: `left_out` is what did not come up.
std::string unwatched(const char* left_out, bool no_mods = false, bool verified = true, bool allowed = false) {
    const std::string_view out(left_out);
    kiln::BootFacts f;
    f.verified = verified, f.unverified_allowed = allowed;
    f.hooks = out != "hooks";
    if (!f.hooks) f.safe_idle = "idle";
    f.clr_started = out != "net" && out != "clr";
    if (out == "net") f.clr_error = "the .NET host did not start";
    kiln::g_clr = out != "clr", kiln::g_tick = out != "tick", kiln::g_content = out != "content", kiln::g_saves = out != "saves";
    kiln::g_saves_features = out == "load" ? static_cast<uint32_t>(KILN_SAVES_CAN_WRITE) : static_cast<uint32_t>(KILN_SAVES_CAN_LOAD);
    kiln::g_boot_info.play_once = no_mods ? KILN_PLAY_ONCE_NO_MODS : KILN_PLAY_ONCE_NONE;
    const char* without = nullptr;
    const std::string why = kiln::unwatched(f, &without);
    kiln::g_clr = kiln::g_tick = kiln::g_content = kiln::g_saves = true;
    kiln::g_saves_features = KILN_SAVES_CAN_LOAD;
    return why.empty() ? "watched" : std::string(without) + ": " + why;
}
}  // namespace

int main() {
    check(unwatched("") == "watched", "everything runs: Kiln.Content watches over the worlds, no copy of them at the start");
    check(unwatched("", true) == "watched", "a no-mods start on a verified build: Kiln.Content runs, and finds what is missing");
    check(unwatched("hooks", false, false) == "unverified: idle", "idle on a build Kiln does not know");
    check(unwatched("hooks", true, false) == "no-mods: idle", "idle because the player asked for no mods");
    check(unwatched("hooks", false, true) == "safe-idle: idle", "idle on a verified build (no symbol definitions)");
    check(unwatched("hooks", false, false, true) == "safe-idle: idle", "idle although the player said Continue");
    check(unwatched("clr") == "no-mods: kiln.json \"clr\" turns .NET off", ".NET turned off");
    check(unwatched("net") == "safe-idle: the .NET host did not start", ".NET did not start");
    for (const char* part : {"tick", "content", "saves", "load"})
        check(unwatched(part).rfind("safe-idle: ", 0) == 0, std::string("without ") + part + " Kiln.Content cannot watch: " + unwatched(part));
    const std::wstring flag = L"--kiln-unverified-start=";
    const std::wstring nonce(32, L'a');
    command_args = {L"C:\\Games With Spaces\\enshrouded.exe", flag + nonce};
    check(kiln::launcher_start_nonce() == std::string(32, 'a'), "launch nonce: exact process argument");
    command_args = {flag + nonce};
    check(kiln::launcher_start_nonce().empty(), "launch nonce: argv[0] never counts");
    for (const auto& bad : {std::wstring(L"--other=") + flag + nonce, flag + nonce + L"z", flag + L"bad"}) {
        command_args = {L"enshrouded.exe", bad};
        check(kiln::launcher_start_nonce().empty(), "launch nonce: no substring, suffix or malformed match");
    }
    command_args = {L"enshrouded.exe", flag + nonce, flag + nonce};
    check(kiln::launcher_start_nonce().empty(), "launch nonce: duplicate flags refuse consent");
    command_args.clear();
    check(kiln::launcher_start_nonce().empty(), "launch nonce: argument parser failure refuses consent");
    for (const bool kiln : {false, true}) {
        run_case(kiln ? "kiln, verified build, verified-only" : "verified build", true, true, false, kiln);
        run_case(kiln ? "kiln, verified build, policy any" : "verified build, policy any", true, true, true, kiln);
        run_case(kiln ? "kiln, unverified build, policy any" : "unverified build, policy any", true, false, true, kiln);
        run_case(kiln ? "kiln, unverified build, verified-only" : "unverified build, verified-only", true, false, false, kiln);
    }
    run_case("verified ask client", true, true, false, false, true);
    run_case("unverified ask client: yes", true, false, false, true, true, true);
    run_case("unverified ask client: no", true, false, false, true, true);
    run_case("unverified ask server", true, false, false, true, true, false, true);
    run_case("unverified verified-only server", true, false, false, false, false, false, true);
    run_case("unverified play-once no-mods", true, false, false, false, true, false, false, true);
    run_case("image cannot be parsed", false, true, false);
    // the player pressed Continue in the launcher for this start (kiln/unverified-start.json names this build)
    run_case("unverified ask client, the launcher's Continue", true, false, false, false, true, false, false, false, true);
    run_case("kiln, unverified ask client, the launcher's Continue", true, false, false, true, true, false, false, false, true);
    run_case("unverified ask client, the launcher's Continue, play-once no-mods", true, false, false, false, true, false,
             false, true, true);
    run_case("unverified client opt-out (verified-only), the launcher's Continue", true, false, false, false, false, false,
             false, false, true);
    run_case("verified ask client, a launcher answer", true, true, false, false, true, false, false, false, true);
    // a boot that throws before the chain still loads it after the error; one that throws after it never again
    for (const char* stage : {"staged", "kiln.json", "profile", "gates", "verified", "holds"}) {
        run_failure(stage, true);
        run_failure(stage, true, true);
    }
    run_failure("compat early", false);
    run_failure("discover", false, true);
    run_failure("compat early", false, false, /*declined=*/true);
    run_failure("holds", true, false, /*declined=*/true);
    run_failure("holds", true, true, /*declined=*/true);
    run_failure("after answer", true, false, /*declined=*/true);
    run_failure("holds", true, false, false, false, /*opted_out=*/true);
    run_failure("gates", true, false, false, /*native_never=*/true);
    for (const bool other : {false, true}) {
        reset(true, true, false, false, false, false, false, false);
        g_throw_at = "staged";
        g_throw_other = other;
        g_error_log_fails = true;  // logging allocates; it can fail while reporting an earlier allocation failure
        bool escaped = false;
        KilnResult rc = KILN_OK;
        try { rc = kiln_boot_with_chain(nullptr, record_chain); } catch (...) { escaped = true; }
        check(!escaped && rc == KILN_ERR_INTERNAL, "boot failure reporting must not escape the bootstrap export");
        check(count("chain allowed") == 1, "a failed error log cannot prevent the early-boot chain fallback");
    }
    std::printf("launch boot order: %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
