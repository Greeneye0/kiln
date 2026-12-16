// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// gate: raw-function resolves non-function code/rdata anchors chatui/MarkupCloseFound, chatui/NameStyleSelf, chatui/NameStyleOther via api->symbol; all 3 mid-hooks use kiln::gate::functions
// kiln.ui's chat colours (GitHub #44 phase 5, owner OK 12-02; out/chat-design/DESIGN.md 6; sigdb client.d/chatui-colors.json;
// the rules and the pure parts: chat_colors.h). Three mid hooks, each acting only for Kiln's own names and passing
// everything else through untouched:
//  - chatui/MarkupTagMiss (the markup's bare tag missed its alias table): an extra style's name gets that style's
//    identifier as the found path (rax/rbx), so <redText> draws in the game's redText style;
//  - chatui/MarkupCloseMiss (the closing tag missed): an extra style's </name> continues at the found branch (rip);
//  - chatui/NameStyleReturn (LineRender, a player's typed line): a speaker the server gave a colour gets the build's alias
//    of the nearest style colour in place of chatNameSelf / chatNameOther.
// The extra styles come from the running build (kiln.types field names, the keen::FbUiBundle resource, sigdb's style
// list): extend() adds only the ones the game's text system registered under the identifier the hook answers.
//
// Off, each with one kiln.log line (the Caps flag NAMECOLOR follows the name hook): kiln.json "ui": {"chatColors": false}
// or KILN_CHAT_COLORS=0 (both pieces); rich lines off (chat_rich.cpp: nothing here installs); a build without feature
// chat.ui.colors (no extra colours: spans and names use the 16 builtin aliases) or chat.ui.namecolor (no name colours);
// the crash guard (kiln/state/chat-colors.trying found at start: both off for that start); a fault or a frame not laid out
// as the build says (that piece off for the process). Nothing of a line, a name or an account is logged.
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <memory>
#include <mutex>
#include <string>

#include "chat_colors.h"
#include "chat_colors_api.h"
#include "chat_rich_cache.h"
#include "chat_setting.h"
#include "game_functions/chat.g.h"
#include "ui.h"

namespace kui {
namespace {

namespace cc = chat_colors;
namespace cr = chat_rich;

constexpr uintptr_t kNullPageLimit = uintptr_t{1} << 16;  // not a game value: Windows' lowest valid address

__declspec(noinline) bool seh_copy(void* dst, const void* src, size_t n) {
    if (!dst || !src || reinterpret_cast<uintptr_t>(dst) < kNullPageLimit || reinterpret_cast<uintptr_t>(src) < kNullPageLimit)
        return false;
    __try {
        std::memcpy(dst, src, n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

struct GameMem final : cr::Mem {
    bool read(uintptr_t at, void* out, size_t n) const override { return seh_copy(out, reinterpret_cast<const void*>(at), n); }
    bool write(uintptr_t at, const void* in, size_t n) const override { return seh_copy(reinterpret_cast<void*>(at), in, n); }
};
const GameMem kMem;

cc::Layout L;
cc::Sheet g_sheet;
struct ChatColorsSubs {
    kiln::gate::functions::Subscription open;
    kiln::gate::functions::Subscription close;
    kiln::gate::functions::Subscription name;
};
ChatColorsSubs& colors_subs() {
    static auto* s = new ChatColorsSubs;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* colors_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
std::atomic<bool> g_markup_live{false}, g_names_live{false};
std::atomic<uint32_t> g_changes{0};
std::atomic<bool> g_said_open{false}, g_said_close{false}, g_said_name{false};

// The extra styles' aliases: published once by the colours' worker, never freed (the hooks may run on any thread).
std::atomic<const cc::Aliases*> g_aliases{nullptr};

// The name colour table (Kiln.Ui on any thread puts it, the UI thread reads it).
std::mutex g_names_mu;
std::shared_ptr<const cc::NameMap> g_names = std::make_shared<const cc::NameMap>();
std::atomic<uint32_t> g_names_refused{0};

// The crash guard (the hooks' threads and the UI frame)
std::mutex g_guard_mu;
cr::Guard g_guard;
std::atomic<bool> g_guard_active{false};  // fast-bail for chat_colors_after_frame when guard is idle
std::wstring g_trying;

void bump() { g_changes.fetch_add(1, std::memory_order_acq_rel); }

void markup_off(const char* why) {
    if (!g_markup_live.exchange(false)) return;
    bump();
    logf(KILN_LOG_WARN, "ui: chat colours: the extra colours are off for this game: %s; Kiln's lines use the game's 16 "
                        "named styles", why);
}
void names_off(const char* why) {
    if (!g_names_live.exchange(false)) return;
    bump();
    logf(KILN_LOG_WARN, "ui: chat colours: players' name colours are off for this game: %s (the server is told)", why);
}

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

int env_switch(const char* name) {
    char env[8]{};
    const DWORD n = GetEnvironmentVariableA(name, env, sizeof env);
    if (n != 1) return -1;
    return env[0] == '1' ? 1 : env[0] == '0' ? 0 : -1;
}

bool kiln_json_option(const char* key, bool fallback) {
    char buffer[4096]{};
    size_t length = 0;
    if (g_api->path(KILN_PATH_KILN, buffer, sizeof buffer, &length) != KILN_OK || !length || length >= sizeof buffer)
        return fallback;
    try {
        const std::u8string utf8(reinterpret_cast<const char8_t*>(buffer), length);
        std::ifstream in(std::filesystem::path(utf8) / "kiln.json", std::ios::binary);
        if (!in) return fallback;
        const std::string text((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        return chat_setting(text, key, fallback);
    } catch (...) {
        return fallback;
    }
}

std::wstring state_file(const wchar_t* name) {
    char b[4096];
    size_t n = 0;
    if (g_api->path(KILN_PATH_STATE, b, sizeof b, &n) != KILN_OK || n == 0 || n >= sizeof b) return {};
    try {
        const std::u8string utf8(reinterpret_cast<const char8_t*>(b), n);
        return (std::filesystem::path(utf8) / name).wstring();
    } catch (...) {
        return {};
    }
}
bool write_marker() {
    const HANDLE h = CreateFileW(g_trying.c_str(), GENERIC_WRITE, 0, nullptr, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (h == INVALID_HANDLE_VALUE) return false;
    static const char kText[] = "kiln.ui chat colours: being drawn (an end of the game now turns them off for one start)\n";
    DWORD wrote = 0;
    const bool ok = WriteFile(h, kText, sizeof kText - 1, &wrote, nullptr) && wrote == sizeof kText - 1;
    CloseHandle(h);
    return ok;
}
void delete_marker() {
    if (!g_trying.empty()) DeleteFileW(g_trying.c_str());
}
// Before a hook changes what the game parses or draws: the marker is on the disk first.
bool guard_before() {
    // Parser hooks can run on different threads. Neither another hook nor a frame's deletion may overtake this write.
    std::lock_guard lk(g_guard_mu);
    if (!g_markup_live.load(std::memory_order_acquire) && !g_names_live.load(std::memory_order_acquire)) return false;
    const bool need_write = cr::guard_begin(g_guard);
    if (g_guard.busy || g_guard.on_disk) g_guard_active.store(true, std::memory_order_release);
    if (!need_write || write_marker()) return true;
    markup_off("its crash guard could not write kiln/state/chat-colors.trying");
    names_off("its crash guard could not write kiln/state/chat-colors.trying");
    return false;
}

// ---- the three mid hooks ----
void on_open_miss(kiln::gate::functions::chat::markupParser::tap_tagMiss::ModifyEvent& ev) {
    if (!g_markup_live.load(std::memory_order_relaxed)) return;
    const cc::Aliases* a = g_aliases.load(std::memory_order_acquire);
    if (!a) return;
    uintptr_t rax = reinterpret_cast<uintptr_t>(ev.resolvedView);
    uintptr_t rbx = static_cast<uintptr_t>(ev.tagNameLen);
    switch (cc::open_miss(kMem, L, *a, reinterpret_cast<uintptr_t>(ev.frameBase), &rax, &rbx)) {
        case cc::Act::pass: return;
        case cc::Act::frame: return markup_off("the markup's tag parser is not as this build's sigdb says (alias miss)");
        case cc::Act::fault: return markup_off("reading the markup's tag name faulted");
        case cc::Act::done: break;
    }
    if (!guard_before()) return;
    ev.resolvedView = reinterpret_cast<void*>(rax);
    ev.tagNameLen = static_cast<uint64_t>(rbx);
    if (!g_said_open.exchange(true)) logf(KILN_LOG_INFO, "ui: chat colours: the first extra colour tag resolved");
}

void on_close_miss(kiln::gate::functions::chat::markupParser::tap_closeMiss::ModifyEvent& ev) {
    if (!g_markup_live.load(std::memory_order_relaxed)) return;
    const cc::Aliases* a = g_aliases.load(std::memory_order_acquire);
    if (!a) return;
    uintptr_t rip = static_cast<uintptr_t>(ev.curIp);
    switch (cc::close_miss(kMem, L, *a, reinterpret_cast<uintptr_t>(ev.frameBase), &rip)) {
        case cc::Act::pass: return;
        case cc::Act::frame:
        case cc::Act::fault: return markup_off("reading the markup's closing tag name faulted");
        case cc::Act::done: break;
    }
    if (!guard_before()) return;
    ev.curIp = static_cast<uint64_t>(rip);
    if (!g_said_close.exchange(true)) logf(KILN_LOG_INFO, "ui: chat colours: the first extra colour closing tag resolved");
}

void on_name_style(const kiln::gate::functions::chat::lineRender::tap_nameStyleReturn::Event& ev) {
    if (!g_names_live.load(std::memory_order_relaxed) || !chat_rich_live()) return;
    std::shared_ptr<const cc::NameMap> names;
    {
        std::lock_guard lk(g_names_mu);
        names = g_names;
    }
    if (names->empty()) return;
    const auto v = chat_rich_vocabulary();
    if (!v) return;
    // a write happens only for a speaker with a colour some style is near; the guard's marker goes first
    const bool extensions = g_markup_live.load(std::memory_order_relaxed);
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    const uintptr_t rbx = reinterpret_cast<uintptr_t>(ev.chatLine);
    uint64_t account = 0;
    if (!kMem.read(rbx + L.account, &account, sizeof account)) return names_off("reading the chat line's speaker faulted");
    const auto it = account ? names->find(account) : names->end();
    if (it == names->end() || cc::name_style(*v, it->second, extensions) < 0) return;
    if (!guard_before()) return;
    switch (cc::name_swap(kMem, L, rbp, rbx, *names, *v, extensions)) {
        case cc::Act::pass: return;
        case cc::Act::frame: return names_off("the chat line renderer's frame is not as this build's sigdb says (name style)");
        case cc::Act::fault: return names_off("writing the speaker name's style faulted");
        case cc::Act::done: break;
    }
    if (!g_said_name.exchange(true)) logf(KILN_LOG_INFO, "ui: chat colours: the first player name drawn in a server's colour");
}

bool install_markup(std::string* why) {
    if (!feat("chat.ui.colors")) return *why = "this game build lacks feature chat.ui.colors", false;
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = colors_gf_api();
    uintptr_t found = 0;
    int64_t tag_name = 0, close_name = 0, count_at = 0, stride = 0;
    if (!gf::chat::markupParser::tap_tagMiss::is_resolved(gf_api) ||
        !gf::chat::markupParser::tap_closeMiss::is_resolved(gf_api) || !sym("chatui/MarkupCloseFound", &found) ||
        !cst("chatui/markup.tag_name", &tag_name) || !cst("chatui/markup.close_name", &close_name) ||
        !cst("chatui/bundle.styles_count", &count_at) || !cst("chatui/style.size", &stride) ||
        !cc::layout_markup(tag_name, close_name, found, &L) || count_at < 4 || count_at > 64 || stride <= 0 || stride > 4096)
        return *why = "chat.ui.colors' layout is not usable on this build", false;
    g_sheet.count_at = static_cast<uint64_t>(count_at);
    g_sheet.stride = static_cast<uint64_t>(stride);
    auto close_sub = gf::chat::markupParser::tap_closeMiss::modify(
        gf_api, g_owner, &on_close_miss, 0, KILN_GF_SUB_CHECKED, "chatui/MarkupCloseMiss");
    if (!close_sub)
        return *why = "the closing tag's hook failed (" + std::to_string(static_cast<int>(close_sub.status())) + ")", false;
    auto open_sub = gf::chat::markupParser::tap_tagMiss::modify(
        gf_api, g_owner, &on_open_miss, 0, KILN_GF_SUB_CHECKED, "chatui/MarkupTagMiss");
    if (!open_sub) {
        *why = "the tag's hook failed (" + std::to_string(static_cast<int>(open_sub.status())) + ")";
        close_sub.reset();
        return false;
    }
    auto& subs = colors_subs();
    subs.close = std::move(close_sub);
    subs.open = std::move(open_sub);
    return true;
}

bool install_names(std::string* why) {
    if (!feat("chat.ui.namecolor")) return *why = "this game build lacks feature chat.ui.namecolor", false;
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = colors_gf_api();
    uintptr_t self = 0, other = 0;
    int64_t name_style = 0, name_style_len = 0, account = 0;
    if (!gf::chat::lineRender::tap_nameStyleReturn::is_resolved(gf_api) || !sym("chatui/NameStyleSelf", &self) ||
        !sym("chatui/NameStyleOther", &other) || !cst("chatui/lr.name_style", &name_style) ||
        !cst("chatui/lr.name_style_len", &name_style_len) || !cst("chatui/line.account", &account) ||
        !cc::layout_names(name_style, name_style_len, account, self, other, &L))
        return *why = "chat.ui.namecolor's layout is not usable on this build", false;
    auto name_sub = gf::chat::lineRender::tap_nameStyleReturn::observe(
        gf_api, g_owner, &on_name_style, 0, KILN_GF_SUB_CHECKED, "chatui/NameStyleReturn");
    if (!name_sub)
        return *why = "its hook failed (" + std::to_string(static_cast<int>(name_sub.status())) + ")", false;
    colors_subs().name = std::move(name_sub);
    return true;
}

}  // namespace

void chat_colors_install() {
    const int forced = env_switch("KILN_CHAT_COLORS");
    if (!cr::switch_on(forced, forced >= 0 || kiln_json_option("chatColors", true))) {
        logf(KILN_LOG_INFO, "ui: chat colours off (%s): no extra colours, no players' name colours",
             forced == 0 ? "KILN_CHAT_COLORS=0" : "kiln.json ui.chatColors");
        return;
    }
    g_trying = state_file(L"chat-colors.trying");
    if (g_trying.empty()) {
        logf(KILN_LOG_WARN, "ui: chat colours off: no kiln/state folder for their crash guard");
        return;
    }
    if (GetFileAttributesW(g_trying.c_str()) != INVALID_FILE_ATTRIBUTES) {
        delete_marker();
        logf(KILN_LOG_WARN, "ui: chat colours off for this start: the game ended while they were being drawn "
                            "(kiln/state/chat-colors.trying); the next start tries again");
        return;
    }
    std::string markup_why, names_why;
    const bool markup = install_markup(&markup_why);
    const bool names = install_names(&names_why);
    g_markup_live.store(markup);
    g_names_live.store(names);
    bump();
    logf(KILN_LOG_INFO, "ui: chat colours: extra colours %s%s; players' name colours %s%s", markup ? "on" : "off: ",
         markup ? "" : markup_why.c_str(), names ? "on" : "off: ", names ? "" : names_why.c_str());
}

void chat_colors_extend(cr::Vocabulary& v, const cc::Bundle& b, const KilnTypesApi* tp) {
    if (!g_markup_live.load(std::memory_order_acquire) || g_aliases.load(std::memory_order_acquire)) return;
    // the flat list's entries are keen::UiCharacterStyle (sigdb's stride must be the reflection's size); the identifier's
    // place in a style from the builtins' own fields
    static const char kStyle[] = "keen::UiCharacterStyle";
    const KilnType* style = tp && tp->type_by_name ? tp->type_by_name(KilnStr{kStyle, sizeof kStyle - 1}) : nullptr;
    KilnTypeInfo si{};
    si.size = sizeof si;
    if (!style || tp->type_info(style, &si) != KILN_OK || si.type_size != g_sheet.stride) {
        logf(KILN_LOG_WARN, "ui: chat colours: no extra colours: the bundle's style list is not of keen::UiCharacterStyle");
        return;
    }
    cc::Sheet sheet = g_sheet;
    bool have = false;
    for (const cr::Style& s : v.styles) {
        uint64_t base = 0, id = 0;
        if (s.extension || !b.fields->offset(s.field, &base) || !b.fields->offset(s.field + ".identifier", &id) || id < base ||
            id - base + 8 > sheet.stride)
            continue;
        sheet.ident = id - base;
        have = true;
        break;
    }
    if (!have) {
        logf(KILN_LOG_WARN, "ui: chat colours: no extra colours: no style identifier in the reflection");
        return;
    }
    auto* aliases = new cc::Aliases();  // published once, never freed (the hooks may still read it at exit)
    std::string why;
    const size_t n = cc::extend(v, b, sheet, aliases, &why);
    if (!n) {
        delete aliases;
        logf(KILN_LOG_WARN, "ui: chat colours: no extra colours: %s", why.c_str());
        return;
    }
    g_aliases.store(aliases, std::memory_order_release);
    logf(KILN_LOG_INFO, "ui: chat colours: %zu extra colours of the game's styles", n);
}

void chat_colors_after_frame() {
    if (!g_guard_active.load(std::memory_order_acquire)) return;
    std::lock_guard lk(g_guard_mu);
    if (cr::guard_frame(g_guard)) delete_marker();
    if (!g_guard.busy && !g_guard.on_disk) g_guard_active.store(false, std::memory_order_release);
}

void chat_colors_exit() {
    std::lock_guard lk(g_guard_mu);
    if (cr::guard_exit(g_guard)) delete_marker();
    g_guard_active.store(false, std::memory_order_release);
}

KilnResult chat_colors_io(KilnUiChatLines* io) {
    if (!io || io->size < sizeof(KilnUiChatLines)) return KILN_ERR_INVALID_ARGUMENT;
    io->reason = 0;
    if (io->data_len > cc::kMaxNamesBytes) {
        io->reason = static_cast<uint32_t>(cc::NamesError::too_many);
        return KILN_ERR_INVALID_ARGUMENT;
    }
    auto table = std::make_shared<cc::NameMap>();
    if (io->data_len) {
        const cc::NamesError e = cc::decode_names(io->data, io->data_len, table.get());
        if (e != cc::NamesError::none) {
            io->reason = static_cast<uint32_t>(e);
            if (g_names_refused.fetch_add(1, std::memory_order_relaxed) < 4)
                logf(KILN_LOG_WARN, "ui: chat colours: a name colour table was refused (%s); the old one stays",
                     cc::names_error_name(e));
            return KILN_ERR_INVALID_ARGUMENT;
        }
    }
    {
        std::lock_guard lk(g_names_mu);
        g_names = std::move(table);
    }
    if (io->data_len) chat_rich_want_vocabulary();  // the style colours, if no RichLine asked for them yet
    return g_names_live.load(std::memory_order_acquire) ? KILN_OK : KILN_ERR_UNAVAILABLE;
}

uint32_t chat_colors_features() {
    return cc::features(chat_rich_live(), g_names_live.load(std::memory_order_acquire));
}

uint32_t chat_colors_changes() { return g_changes.load(std::memory_order_acquire); }
bool chat_colors_markup_live() { return g_markup_live.load(std::memory_order_acquire); }

}  // namespace kui
