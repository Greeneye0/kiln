// SPDX-License-Identifier: MIT
// on_chat's queue of waiting lines in the production commands.cpp against a fake kiln.chat: at most 256 lines wait for the
// server world's step, and the overflow warning is logged once per burst (again after the step drained the lines).
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <sstream>

#include "emf_internal.h"

static int checks = 0, failures = 0;
#define CHECK(x) do { ++checks; if (!(x)) { ++failures; std::printf("FAIL %d: %s\n", __LINE__, #x); } } while (0)

namespace kemf {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 7;
uint32_t g_side = KILN_SIDE_SERVER;
Services S;
Paths P;
thread_local Context t_ctx;
std::vector<std::unique_ptr<Mod>> g_mods;
static Mod mod;
static std::vector<std::string> g_log;  // what kiln-emf logged
Mod* caller_mod(const void*) { return &mod; }
Mod* mod_of_address(const void*) { return &mod; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
void refuse(const Mod*, const char*, const char*, bool) {}
uint64_t now_ms() { return 1000; }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) {
    fn(ctx);
    return true;
}
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
std::string settings_summary(const Mod*) { return {}; }
bool settings_set_text(const char*, const char*, const char*, std::string*) { return false; }
// the portable helpers of util.cpp (the rest of that file is Win32)
std::string vformat(const char* fmt, va_list ap) {
    char buf[1024];
    std::vsnprintf(buf, sizeof buf, fmt, ap);
    return buf;
}
std::string format(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    std::string s = vformat(fmt, ap);
    va_end(ap);
    return s;
}
std::string lower(std::string_view s) {
    std::string o(s);
    for (char& c : o)
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    return o;
}
bool iequals(std::string_view a, std::string_view b) { return lower(a) == lower(b); }
bool read_file(const std::filesystem::path& p, std::string* out) {
    std::ifstream f(p, std::ios::binary);
    if (!f) return false;
    std::ostringstream ss;
    ss << f.rdbuf();
    *out = ss.str();
    return true;
}
void logf(int, const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    g_log.push_back(vformat(fmt, ap));
    va_end(ap);
}
}  // namespace kemf
using namespace kemf;

static KilnChatReceiveFn g_receive = nullptr;  // the subscription kiln-emf registered with kiln.chat
static std::vector<std::string> heard;

static void hear(EmfWorld*, uint64_t, uint32_t, const char* text, void*) { heard.push_back(text); }
static KilnResult KILN_CALL subscribe(KilnOwner, KilnChatReceiveFn fn, void*, KilnHandle* out) {
    g_receive = fn;
    *out = 1;
    return KILN_OK;
}
static KilnResult KILN_CALL status(KilnChatStatus* out) {
    out->receive_hooked = 1;
    return KILN_OK;
}
static void say(const std::string& text, bool consumed = false) {
    KilnChatMessage m{};
    m.size = sizeof m;
    m.sender.size = sizeof m.sender;
    m.sender.entity = 3;
    m.sender.account = 0xA1;
    m.text = kstr(text);
    CHECK(g_receive(&m, nullptr) == consumed);
}
static void step() { commands_after_step(reinterpret_cast<EmfWorld*>(uintptr_t{0x1000}), EMF_WORLD_SERVER); }
static unsigned overflow_lines() {
    unsigned n = 0;
    for (const auto& l : g_log)
        if (l.find("more than 256") != std::string::npos) ++n;
    return n;
}

int main() {
    KilnApi api{};
    KilnChatApi chat{};
    EmfApi table{};
    P.config = P.emf = std::filesystem::temp_directory_path() / "kiln-emf-commands-test";  // not the CWD
    g_api = &api;
    api.on_tick_thread = [] { return true; };
    chat.header = {sizeof chat, KILN_CHAT_VERSION};
    chat.subscribe = &subscribe;
    chat.status = &status;
    S.chat = &chat;
    fill_commands(&table);
    commands_on_ready();
    CHECK(g_receive != nullptr);
    CHECK(table.on_chat(hear, nullptr));
    g_log.clear();

    // at most 256 lines wait for the step; the rest is dropped and the warning is logged once for the burst
    for (int i = 0; i < 300; ++i) say("burst one " + std::to_string(i));
    CHECK(overflow_lines() == 1);
    step();
    CHECK(heard.size() == 256 && heard.front() == "burst one 0" && heard.back() == "burst one 255");

    // the lines are drained: the next overflow burst is logged again, and only once
    heard.clear();
    for (int i = 0; i < 300; ++i) say("burst two " + std::to_string(i));
    CHECK(overflow_lines() == 2);
    step();
    CHECK(heard.size() == 256 && heard.front() == "burst two 0");

    // a step that finds nothing waiting does not make the next burst log twice
    heard.clear();
    step();
    for (int i = 0; i < 257; ++i) say("burst three " + std::to_string(i));
    CHECK(overflow_lines() == 3);
    say("one more");
    CHECK(overflow_lines() == 3);
    step();
    CHECK(heard.size() == 256);

    // a burst that fits is never logged
    heard.clear();
    for (int i = 0; i < 256; ++i) say("fits " + std::to_string(i));
    step();
    CHECK(heard.size() == 256 && overflow_lines() == 3);

    // Without kiln.chat.commands, the subscription also queues the player command itself.
    // Both carry an entity from this server world. A client-world stop leaves both intact.
    int runs = 0;
    EmfCommandDef ping{sizeof ping, EMF_COMMAND_PLAYERS, "ping", "",
                       [](EmfWorld*, int, const char* const*, void* p) { ++*static_cast<int*>(p); }, &runs};
    CHECK(table.register_command_ex(&ping));
    heard.clear();
    say("old world");
    say("/ping", true);
    commands_world_stopping(KILN_WORLD_SERVER);
    step();
    CHECK(heard.empty());
    CHECK(runs == 0);
    say("new world");
    say("/ping", true);
    commands_world_stopping(KILN_WORLD_CLIENT);
    step();
    CHECK(heard.size() == 1 && heard.front() == "new world");
    CHECK(runs == 1);

    std::printf("commands_test (on_chat overflow log): %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
