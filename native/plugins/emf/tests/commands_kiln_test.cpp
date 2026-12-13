// SPDX-License-Identifier: MIT
// EMF commands through kiln.chat.commands: the production commands.cpp against the core's real registry (chat_commands_registry.h)
// and a fake Kiln.Chat that dispatches into it. Declaration (built-ins, a mod's commands, owners), the queued run that answers
// after the step with any number of lines and a final done / refused / failed, the lists of emf_core.ini on top of Kiln's rule,
// a fault, a stopping world, and the chat subscription that no longer claims the lines.
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <sstream>

#include "chat_commands_registry.h"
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
static Mod mod, bare;
static Mod* current = &mod;
static std::vector<std::string> g_log;  // what kiln-emf logged
static bool g_fault = false;
Mod* caller_mod(const void*) { return current; }
Mod* mod_of_address(const void*) { return current; }
Mod* find_mod(std::string_view) { return nullptr; }
const char* mod_name(const Mod*) { return "mod"; }
void refuse(const Mod*, const char*, const char*, bool) {}
uint64_t now_ms() { return 1000; }
bool guarded(Mod*, const char*, ThunkFn fn, void* ctx) {
    if (g_fault) return false;
    fn(ctx);
    return true;
}
std::string path_utf8(const std::filesystem::path& p) { return p.string(); }
std::string settings_summary(const Mod*) { return {}; }
bool settings_set_text(const char*, const char*, const char* value, std::string* why) {
    if (std::string_view(value) == "valid") return true;
    *why = "invalid setting";
    return false;
}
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

static kiln::chat_commands::Registry registry;
static KilnChatReceiveFn g_receive = nullptr;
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
static KilnResult KILN_CALL kset(KilnOwner owner, const KilnChatCommandSpec* s, KilnChatCommandFn fn, void* u) {
    return registry.set(owner, "emf:" + std::to_string(owner), s, fn, u);
}
static KilnResult KILN_CALL kremove(KilnOwner owner, KilnStr name) { return registry.remove(owner, name); }
static KilnChatCommandsApi table_svc{{sizeof table_svc, KILN_CHAT_COMMANDS_VERSION}, kset, kremove, nullptr, nullptr};
static bool present = true;
static const void* KILN_CALL service(KilnStr s, uint32_t) { return present && sv(s) == KILN_CHAT_COMMANDS_SERVICE ? &table_svc : nullptr; }

// What Kiln.Chat does: look the command up and hand it a run with a reply path.
struct Answers {
    std::vector<std::pair<uint32_t, std::string>> got;  // kind, text
    bool ended() const { return !got.empty() && got.back().first != KILN_CHAT_COMMAND_REPLY_LINE; }
};
static void KILN_CALL on_reply(const KilnChatCommandReply* r, void* user) {
    static_cast<Answers*>(user)->got.push_back({r->kind, std::string(sv(r->text))});
}
static KilnResult run_command(KilnOwner owner, const char* name, const char* args, Answers* a, uint32_t source = KILN_CHAT_COMMAND_SOURCE_PLAYER,
                              uint32_t admin = 0, uint32_t entity = 3, uint64_t account = 0xA1) {
    auto e = registry.find(owner, kstr(name));
    if (!e) return KILN_ERR_NOT_FOUND;
    KilnChatCommandRequest r{sizeof r, source, entity, admin, account, kstr(e->name), kstr(args)};
    e->fn(&r, &on_reply, a, e->user);
    return KILN_OK;
}
static std::vector<std::string> names_of(KilnOwner owner) {
    uint64_t rev;
    std::vector<std::string> out;
    for (auto& e : registry.snapshot(&rev))
        if (e->owner == owner) out.push_back(e->name);
    return out;
}

static void step() { commands_after_step(reinterpret_cast<EmfWorld*>(uintptr_t{0x1000}), EMF_WORLD_SERVER); }

static EmfCommandSender g_seen = [] {
    EmfCommandSender s{};
    s.size = sizeof s;
    return s;
}();
static int g_calls = 0;
static EmfApi table{};
static void heal_cb(EmfWorld*, int argc, const char* const* argv, void*) {
    ++g_calls;
    table.command_sender(&g_seen);
    table.command_reply("healed %s (%d args)", argc > 1 ? argv[1] : "nobody", argc);
}
static void many_cb(EmfWorld*, int, const char* const*, void*) {
    for (int i = 0; i < 15; ++i) table.command_reply("line %d", i);
}
static void quiet_cb(EmfWorld*, int, const char* const*, void*) { ++g_calls; }
static bool has_line(const Answers& a, const std::string& text) {
    for (auto& g : a.got)
        if (g.first == KILN_CHAT_COMMAND_REPLY_LINE && g.second == text) return true;
    return false;
}

int main() {
    KilnApi api{};
    KilnChatApi chat{};
    P.config = P.emf = std::filesystem::temp_directory_path() / "kiln-emf-commands-kiln-test";
    std::filesystem::create_directories(P.config / "emf");
    {
        std::ofstream ini(P.config / "emf" / "emf_core.ini");
        ini << "[chat]\nadmins = 0xB2\ndeny = quiet\n";
    }
    g_api = &api;
    api.on_tick_thread = [] { return true; };
    api.service = &service;
    chat.header = {sizeof chat, KILN_CHAT_VERSION};
    chat.subscribe = &subscribe;
    chat.status = &status;
    S.chat = &chat;
    mod.id = "alpha";
    mod.owner = 21;
    bare.id = "bare";
    g_mods.push_back(std::make_unique<Mod>());
    g_mods[0]->id = "alpha";
    g_mods[0]->version = "1.0";
    g_mods[0]->status = EMF_MOD_LOADED;
    fill_commands(&table);
    commands_on_ready();

    // the built-ins are declared, under kiln-emf's own owner: the prefixed forms only; emf.help is for every player
    CHECK(names_of(7).size() == 4);
    CHECK(registry.find(7, kstr("emf.help")) && (registry.find(7, kstr("emf.help"))->flags & KILN_CHAT_COMMAND_PLAYERS));
    CHECK(registry.find(7, kstr("emf.mods")) && !registry.find(7, kstr("emf.mods"))->flags);
    CHECK(!registry.find(7, kstr("help")) && !registry.find(7, kstr("mods")) && !registry.find(7, kstr("set")) && !registry.find(7, kstr("settings")));
    CHECK(g_receive != nullptr);
    CHECK(table.on_chat(hear, nullptr));

    // a mod's commands (C API; Lua goes through register_command_ex): the mod's own owner, its help as description, the flag
    EmfCommandDef heal{sizeof heal, EMF_COMMAND_PLAYERS, "Heal", "<player>: heals", &heal_cb, nullptr};
    CHECK(table.register_command_ex(&heal));
    CHECK(table.register_command("quiet", "does nothing", &quiet_cb, nullptr));
    EmfCommandDef many{sizeof many, 0, "many", "fifteen lines", &many_cb, nullptr};
    CHECK(table.register_command_ex(&many));
    CHECK(registry.find(21, kstr("heal")) != nullptr);  // not case sensitive
    {
        auto e = registry.find(21, kstr("Heal"));
        CHECK(e && e->name == "Heal" && e->description == "<player>: heals" && e->flags == KILN_CHAT_COMMAND_PLAYERS && e->owner_id == "emf:21");
        auto q = registry.find(21, kstr("quiet"));
        CHECK(q && q->flags == 0);
    }
    current = &bare;  // a mod without an owner declares under kiln-emf's
    CHECK(table.register_command("orphan", "no owner", &quiet_cb, nullptr));
    current = &mod;
    CHECK(registry.find(7, kstr("orphan")) != nullptr);
    // the same registration again replaces the declaration, another callback for the name is refused as before
    CHECK(table.register_command_ex(&heal));
    CHECK(names_of(21).size() == 3);
    CHECK(!table.register_command("heal", "x", &quiet_cb, nullptr));
    CHECK(!table.register_command("emf.help", "x", &quiet_cb, nullptr));

    // the chat subscription no longer claims the line (Kiln.Chat's takes it) and keeps it from on_chat; others reach on_chat
    auto say = [&](const std::string& text, bool expect_consumed) {
        KilnChatMessage m{};
        m.size = sizeof m;
        m.sender.size = sizeof m.sender;
        m.sender.entity = 3;
        m.sender.account = 0xA1;
        m.text = kstr(text);
        CHECK(g_receive(&m, nullptr) == expect_consumed);
    };
    say("/Heal 5", false);
    say("/emf.mods", false);
    say("hello there", false);
    step();
    CHECK(g_calls == 0);
    CHECK(heard.size() == 1 && heard[0] == "hello there");

    // a run: nothing happens before the step, then the lines (as many as the mod gives, no prefix) and done
    Answers a;
    CHECK(run_command(21, "Heal", "Alder", &a) == KILN_OK);
    CHECK(a.got.empty() && g_calls == 0);
    step();
    CHECK(g_calls == 1 && a.got.size() == 2);
    CHECK(has_line(a, "healed Alder (2 args)") && a.ended() && a.got.back().first == KILN_CHAT_COMMAND_REPLY_DONE);
    CHECK(g_seen.entity == 3 && g_seen.account == 0xA1 && g_seen.from_chat == 1 && g_seen.admin == 0);

    // fifteen lines all arrive; the 10-line cap and the prefix belong to the chat subscription only
    Answers m;
    CHECK(run_command(21, "many", "", &m, KILN_CHAT_COMMAND_SOURCE_PLAYER, 1) == KILN_OK);
    step();
    CHECK(m.got.size() == 16 && m.got[0].second == "line 0" && m.got[14].second == "line 14" && m.got[15].first == KILN_CHAT_COMMAND_REPLY_DONE);

    // Kiln's admin flag, the [chat] admins list and the console make the sender an admin to the mod
    Answers b, c, d;
    run_command(21, "Heal", "x", &b, KILN_CHAT_COMMAND_SOURCE_PLAYER, 1);
    step();
    CHECK(g_seen.admin == 1);
    run_command(21, "Heal", "x", &c, KILN_CHAT_COMMAND_SOURCE_PLAYER, 0, 4, 0xB2);
    step();
    CHECK(g_seen.admin == 1 && g_seen.account == 0xB2);
    run_command(21, "Heal", "x", &d, KILN_CHAT_COMMAND_SOURCE_CONSOLE, 1, 0, 0);
    step();
    CHECK(g_seen.admin == 1 && g_seen.entity == 0 && g_seen.from_chat == 0);

    // the lists keep working on top of Kiln's rule: a command in `deny` is refused to a sender who is no admin
    // Make quiet player-callable first. Its original admin-only flag would refuse the same request on its own.
    EmfCommandDef quiet{sizeof quiet, EMF_COMMAND_PLAYERS, "quiet", "does nothing", &quiet_cb, nullptr};
    CHECK(table.register_command_ex(&quiet));
    auto player_quiet = registry.find(21, kstr("quiet"));
    CHECK(player_quiet && player_quiet->flags == KILN_CHAT_COMMAND_PLAYERS);
    g_calls = 0;
    Answers dn, dok;
    run_command(21, "quiet", "", &dn, KILN_CHAT_COMMAND_SOURCE_PLAYER, 0);
    step();
    CHECK(g_calls == 0 && dn.got.size() == 1 && dn.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED && dn.got[0].second == "you may not run quiet");
    run_command(21, "quiet", "", &dok, KILN_CHAT_COMMAND_SOURCE_PLAYER, 1);  // an admin may
    step();
    CHECK(g_calls == 1 && dok.got.size() == 1 && dok.got[0].first == KILN_CHAT_COMMAND_REPLY_DONE);

    // the built-ins: emf.mods answers lines to an admin, is refused to a player who is none; emf.help lists what is allowed
    Answers mods, nomods, help;
    run_command(7, "emf.mods", "", &mods, KILN_CHAT_COMMAND_SOURCE_PLAYER, 1);
    run_command(7, "emf.mods", "", &nomods, KILN_CHAT_COMMAND_SOURCE_PLAYER, 0);
    run_command(7, "emf.help", "", &help, KILN_CHAT_COMMAND_SOURCE_PLAYER, 0);
    step();
    CHECK(mods.got.size() == 2 && mods.got[0].second.rfind("alpha 1.0: loaded", 0) == 0 && mods.got[1].first == KILN_CHAT_COMMAND_REPLY_DONE);
    CHECK(nomods.got.size() == 1 && nomods.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED && nomods.got[0].second == "you may not run emf.mods");
    CHECK(help.got.size() >= 3 && help.got.back().first == KILN_CHAT_COMMAND_REPLY_DONE && help.got[0].second.find("page 1 of 1") != std::string::npos);
    CHECK(has_line(help, "Heal <player>: heals"));
    CHECK(!has_line(help, "quiet does nothing"));
    for (auto& g : help.got) CHECK(g.second.rfind("[EMF]", 0) != 0);

    // Automation needs the terminal status, including for invalid arguments, with no duplicate error line.
    Answers invalid, missing, unknown, saved;
    run_command(7, "emf.set", "alpha key invalid", &invalid, KILN_CHAT_COMMAND_SOURCE_CONSOLE);
    run_command(7, "emf.set", "alpha key", &missing, KILN_CHAT_COMMAND_SOURCE_CONSOLE);
    run_command(7, "emf.settings", "unknown", &unknown, KILN_CHAT_COMMAND_SOURCE_CONSOLE);
    run_command(7, "emf.set", "alpha key valid", &saved, KILN_CHAT_COMMAND_SOURCE_CONSOLE);
    step();
    CHECK(invalid.got.size() == 1 && invalid.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED &&
          invalid.got[0].second == "not changed: invalid setting");
    CHECK(missing.got.size() == 1 && missing.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED);
    CHECK(unknown.got.size() == 1 && unknown.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED);
    CHECK(saved.got.size() == 2 && saved.got[0].second == "alpha.key = valid (saved)" && saved.got[1].first == KILN_CHAT_COMMAND_REPLY_DONE);

    // a world that stops: what waits for the next step answers refused, with the reason, and the step runs nothing of it
    g_calls = 0;
    Answers gone;
    run_command(21, "Heal", "late", &gone);
    commands_world_stopping(KILN_WORLD_SERVER);
    CHECK(gone.got.size() == 1 && gone.got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED &&
          gone.got[0].second == "the world it was meant for is gone");
    step();
    CHECK(g_calls == 0 && gone.got.size() == 1);
    Answers client;
    run_command(21, "Heal", "late", &client);
    commands_world_stopping(KILN_WORLD_CLIENT);  // another world's stop is not this run's
    CHECK(client.got.empty());
    step();
    CHECK(client.ended());

    // at most 256 runs wait; the next is refused at once
    std::vector<Answers> crowd(257);
    for (size_t i = 0; i < crowd.size(); ++i) run_command(21, "quiet", "", &crowd[i], KILN_CHAT_COMMAND_SOURCE_PLAYER, 1);
    CHECK(crowd[256].got.size() == 1 && crowd[256].got[0].first == KILN_CHAT_COMMAND_REPLY_REFUSED && crowd[256].got[0].second == "too many commands are waiting");
    step();
    CHECK(crowd[0].ended() && crowd[255].ended() && crowd[255].got.back().first == KILN_CHAT_COMMAND_REPLY_DONE);
    // no 5-in-10-seconds limit for a player who is no admin on this path
    Answers rapid[8];
    for (auto& r : rapid) run_command(21, "Heal", "r", &r);
    step();
    for (auto& r : rapid) CHECK(r.got.size() == 2 && r.got.back().first == KILN_CHAT_COMMAND_REPLY_DONE);

    // a fault ends the run failed, switches the command off and takes its declaration back
    Answers f;
    run_command(21, "Heal", "boom", &f);
    g_fault = true;
    step();
    g_fault = false;
    CHECK(f.got.size() == 1 && f.got[0].first == KILN_CHAT_COMMAND_REPLY_FAILED && f.got[0].second == "Heal faulted and was switched off");
    CHECK(!registry.find(21, kstr("Heal")) && registry.find(21, kstr("many")));

    // commands.txt style runs (no Kiln reply) are as before: replies go to the log, the run ends silently
    {
        auto run = std::make_shared<CommandRun>();
        run->line = "many";
        run->sender.size = sizeof(EmfCommandSender);
        run->sender.admin = 1;
        CHECK(run_builtin_or_mod_command(reinterpret_cast<EmfWorld*>(uintptr_t{0x1000}), run));
    }

    std::printf("commands_kiln_test (EMF commands through kiln.chat.commands): %d checks, %d failures\n", checks, failures);
    return failures ? 1 : 0;
}
