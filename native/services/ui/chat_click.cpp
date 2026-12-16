// SPDX-License-Identifier: MIT
// gate: binder localRender (kiln.ui's own drawing and the game client's window, UI, render and upscaler memory it
// hooks or reads: the client-owned kind localRender, schema/registry/localRender.json (outlines, the overlay, Kiln's
// menu lines; nothing of it reaches another player); DESIGN 8.1 G15)
// gate: raw-function resolves non-function return-address anchors chatui/HudLineReturn and chatui/SocialLineReturn via api->symbol; ui/UiNodeRect call and chatui/LineTextReturn tap use kiln::gate::functions
// Clickable Kiln lines in the game's own chat (GitHub issue 44 phase 3, slice S3.1; out/chat-design/DESIGN.md 4.2 and 10;
// sigdb client.d/chatui-rich.json features chat.ui.click and chat.ui.lognames). The rules and the checks are
// chat_click.h (host test tests/chat_click_test.cpp); this file installs the one mid hook, reads game memory under SEH,
// and publishes the lines to Kiln.Ui (kiln.ui's internal chat_lines slot, op 5), whose overlay highlights the hovered
// line, shows what a click does and takes the mouse only over it (Kiln.Ui ChatLineOverlay.cs).
//
// The hook: a mid hook at chatui/LineTextReturn, its own link beside chat_rich.cpp's (kiln.hooks chains them; neither
// writes what the other reads). For each line LineRender drew it records the text object's node, the line's Kiln id and
// the chat that drew it; for the chat log (chat_log.cpp) it also reads, while the log has lines waiting for them, the
// line's speaker's name, its own-line byte and the text the game drew. Nothing of a line is logged.
//
// Off, each with one kiln.log line: kiln.json "ui": {"chatClicks": false} or KILN_CHAT_CLICKS=0; a build without
// chat.ui.click; no chat field geometry (Tab completion and the history's search both off); a fault or a frame not laid
// out as the build says (all clicks, for the rest of the game). The server is told through Caps
// (KILN_UI_CHAT_FEATURE_CLICK). A frame whose line rectangles break chat_click.h's checks takes no clicks in that chat
// (logged a few times per game) and the next frame is checked again: lines scrolled out of the log or off the screen are
// normal and are clipped, never a reason to turn clicks off (until 32.11 one such frame turned the HUD chat's clicks off
// for the game, and a click on a line then reached the game, which closed the chat).
#include <windows.h>

#include <atomic>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <mutex>
#include <string>
#include <string_view>

#include "chat_click.h"
#include "chat_log.h"
#include "game_functions/chat.g.h"
#include "game_functions/ui.g.h"
#include "ui.h"

namespace kui {
std::atomic<uint32_t> g_chat_click_demand{0};
namespace {

namespace cc = chat_click;

constexpr uintptr_t kNullPageLimit = uintptr_t{1} << 16;  // not a game value: Windows' lowest valid address
constexpr size_t kMaxRawText = 1024;   // the game's line limit (ChatLogAdd refuses more)
constexpr size_t kMaxRawName = 256;
constexpr size_t kMaxMarkup = 4096;    // the drawn text: Kiln's own markup is at most 2 KiB, the game's lines less
constexpr uint32_t kCleanupFrames = 3; // frames the overlay keeps drawing after the last clickable line (hover state)

// ---- game memory, guarded (no C++ objects in the __try frames) ----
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
struct GameMem final : cc::Mem {
    bool read(uintptr_t at, void* out, size_t n) const override { return seh_copy(out, reinterpret_cast<const void*>(at), n); }
    bool write(uintptr_t, const void*, size_t) const override { return false; }  // nothing of the game is written here
};
const GameMem kMem;

bool g_rect_ready = false;
bool g_rect_faulted = false;  // UI thread: ui/UiNodeRect faulted this frame (clicks go off for the game)
// ui/UiNodeRect(node): the node's laid-out rectangle (UI units), as chat_input_probe.cpp reads the chat field's.
bool node_rect(uintptr_t node, float raw[4]) {
    if (!g_rect_ready || node < kNullPageLimit) return false;
    const auto res = kiln::gate::functions::ui::nodeRect::call(g_owner, reinterpret_cast<void*>(node));
    if (!res.ok()) {
        if (res.status == KILN_GF_ERR_FAULTED) g_rect_faulted = true;
        return false;
    }
    return res.value && seh_copy(raw, res.value, 4 * sizeof(float));
}

// ---- state ----
cc::Layout L;
uintptr_t g_hud_ret = 0, g_social_ret = 0;
int64_t g_frame_arg = 0, g_viewport = 0, g_ppu = 0;
kiln::gate::functions::Subscription& chat_click_sub() {
    static auto* s = new kiln::gate::functions::Subscription;  // never destroyed: static dtors must not call into kiln-core at process exit
    return *s;
}
const KilnGateFunctionsApi* chat_click_gf_api() noexcept {
    if (const auto* t = kiln::gate::functions::bound()) return t;
    if (g_api && g_api->size >= offsetof(KilnApi, service) + sizeof(g_api->service) && g_api->service) {
        return kiln::gate::functions::bind_from(g_api);
    }
    return nullptr;
}
std::atomic<bool> g_installed{false};       // the hook is in (clicks, the log's names, or both)
std::atomic<bool> g_clicks{false};           // clicks installed
std::atomic<bool> g_hud_on{false}, g_social_on{false};
std::atomic<uint32_t> g_changes{0};
std::atomic<uint32_t> g_last_flags{0};

// The chat log's reads of a drawn line (chat.ui.lognames).
struct Names {
    uint32_t name = 0, text = 0, type = 0, account = 0, own = 0;
    int32_t text_arg = 0;
} N;
std::atomic<bool> g_names{false};

// UI thread only
cc::Collector g_seen;
uint32_t g_cleanup = 0;
bool g_pub_nonempty = false;
cc::RefusalLog g_refusals;  // refused frames logged, per chat

// The last frame's lines (UI thread writes, any thread reads)
std::mutex g_pub_mu;
KilnUiChatLineRects g_pub{};

bool sym(const char* n, uintptr_t* out) { return g_api->symbol(KilnStr{n, std::strlen(n)}, out) == KILN_OK && *out; }
bool cst(const char* n, int64_t* out) { return g_api->constant(KilnStr{n, std::strlen(n)}, out) == KILN_OK; }
bool feat(const char* n) { return g_api->feature(KilnStr{n, std::strlen(n)}); }

void surface_off(uint8_t surface, const char* why) {
    std::atomic<bool>& on = surface == cc::kHud ? g_hud_on : g_social_on;
    if (!on.exchange(false)) return;
    g_changes.fetch_add(1, std::memory_order_acq_rel);
    logf(KILN_LOG_WARN, "ui: clickable chat lines off in the %s for this game: %s",
         surface == cc::kHud ? "HUD chat" : "Social tab's chat", why ? why : "?");
}
void clicks_off(const char* why) {
    surface_off(cc::kHud, why);
    surface_off(cc::kSocial, why);
}
// A frame whose rectangles chat_click.h's checks refused: no clicks in that chat for this frame only (UI thread).
void refused(uint8_t surface, const char* why) {
    bool final = false;
    if (!g_refusals.take(surface, why, &final)) return;
    logf(KILN_LOG_INFO, "ui: clickable chat lines: a frame of the %s took no clicks: %s (checked again every frame%s)",
         surface == cc::kHud ? "HUD chat" : "Social tab's chat", why ? why : "?",
         final ? "; not logged again this game" : "");
}
void names_off(const char* why) {
    if (g_names.exchange(false))
        logf(KILN_LOG_WARN, "ui: chat log: speakers' names and drawn notices off for this game: %s", why);
}

// A {data, length} string view of the game's (the line's name and text, LineRender's drawn GameText), copied whole or
// not at all: at most `cap` bytes.
bool view(uintptr_t at, size_t cap, std::string* out) {
    struct View {
        const char* data;
        uint64_t length;
    } v{};
    if (!seh_copy(&v, reinterpret_cast<const void*>(at), sizeof v) || v.length > cap) return false;
    out->resize(static_cast<size_t>(v.length));
    return v.length == 0 || seh_copy(out->data(), v.data, static_cast<size_t>(v.length));
}

// The chat log's read of the line LineRender just drew (UI thread).
void capture_drawn(uintptr_t line, uintptr_t rsp) {
    uint8_t type = 0, own = 0;
    uint32_t tag1 = 0, tag2 = 0;
    uint64_t account = 0;
    if (!seh_copy(&type, reinterpret_cast<const void*>(line + N.type), 1) ||
        !seh_copy(&own, reinterpret_cast<const void*>(line + N.own), 1) ||
        !seh_copy(&tag1, reinterpret_cast<const void*>(line + L.tag1), 4) ||
        !seh_copy(&tag2, reinterpret_cast<const void*>(line + L.tag2), 4) ||
        !seh_copy(&account, reinterpret_cast<const void*>(line + N.account), 8))
        return names_off("the chat line could not be read where this build keeps its fields");
    std::string text, name, markup;
    if (!view(line + N.text, kMaxRawText, &text)) return;  // longer than the game's limit: not a line the log has
    if (chat_log::spoken(type) && !view(line + N.name, kMaxRawName, &name)) name.clear();
    if (tag1 != 0) {
        const uintptr_t arg = rsp + static_cast<uintptr_t>(static_cast<intptr_t>(N.text_arg));
        if (!view(arg, kMaxMarkup, &markup)) markup.clear();
    }
    try {
        chat_log_drawn(type, tag1, tag2, account, own != 0, text, name, markup);
    } catch (...) {
    }
}

// The mid hook at chatui/LineTextReturn (UI thread). Every line passes; nothing is written.
void on_line(const kiln::gate::functions::chat::lineRender::tap_textReturn::Event& ev) {
    const uintptr_t rbp = reinterpret_cast<uintptr_t>(ev.frameBase);
    const uintptr_t rbx = reinterpret_cast<uintptr_t>(ev.chatLine);
    const uintptr_t rsp = reinterpret_cast<uintptr_t>(ev.stackPtr);
    if (g_hud_on.load(std::memory_order_relaxed) || g_social_on.load(std::memory_order_relaxed)) {
        cc::Seen s;
        switch (cc::observe(kMem, L, rbp, rbx, g_hud_ret, g_social_ret, &s)) {
            case cc::Observe::recorded: g_seen.add(s); break;
            case cc::Observe::frame:
                clicks_off("the chat line renderer was called by neither chat (its frame is not as this build's sigdb says)");
                break;
            case cc::Observe::fault: clicks_off("the chat line or its renderer's frame could not be read"); break;
        }
    }
    if (g_names.load(std::memory_order_relaxed) && chat_log_pending() > 0) capture_drawn(rbx, rsp);
}

bool metrics(uintptr_t sys10, cc::Metrics* m) {
    if (!sys10 || sys10 <= static_cast<uintptr_t>(g_frame_arg)) return false;
    const uintptr_t sys = sys10 - static_cast<uintptr_t>(g_frame_arg);
    float vp[4] = {0, 0, 0, 0}, ppu = 0;
    if (!seh_copy(vp, reinterpret_cast<const void*>(sys + g_viewport), sizeof vp) ||
        !seh_copy(&ppu, reinterpret_cast<const void*>(sys + g_ppu), sizeof ppu))
        return false;
    *m = cc::Metrics{vp[0], vp[1], vp[2], vp[3], ppu};
    return cc::usable(*m);
}

uint32_t flags_now() {
    const bool on = g_clicks.load(std::memory_order_acquire) && overlay_draws() &&
                    (g_hud_on.load(std::memory_order_acquire) || g_social_on.load(std::memory_order_acquire));
    return on ? static_cast<uint32_t>(KILN_UI_CHAT_FEATURE_CLICK) : 0u;
}

}  // namespace

// game_install: clickable lines unless the player switched them off; the chat log's reads of drawn lines when the log is
// on. One mid hook serves both.
bool chat_click_install() {
    const int forced = chat_env_switch("KILN_CHAT_CLICKS");
    bool clicks = forced >= 0 ? forced == 1 : chat_kiln_json_option("chatClicks", true);
    const char* why = nullptr;
    if (!clicks) why = forced == 0 ? "KILN_CHAT_CLICKS=0" : "kiln.json ui.chatClicks";
    else if (!feat("chat.ui.click")) why = "this game build lacks feature chat.ui.click";
    else if (!chat_field_geometry()) why = "the chat field's rectangle is not followed (Tab completion and the history's search are off)";
    namespace gf = kiln::gate::functions;
    const KilnGateFunctionsApi* gf_api = chat_click_gf_api();
    if (!why) {
        int64_t tag1 = 0, tag2 = 0, node = 0, entry = 0;
        const bool rect_ok = gf::ui::nodeRect::is_resolved(gf_api);
        if (!cst("chatui/line.tag1", &tag1) || !cst("chatui/line.tag2", &tag2) || !cst("chatui/lr.textobj_node", &node) ||
            !cst("chatui/lr.entry", &entry) || !cc::layout_click(tag1, tag2, node, entry, &L) ||
            !sym("chatui/HudLineReturn", &g_hud_ret) || !sym("chatui/SocialLineReturn", &g_social_ret) ||
            g_hud_ret == g_social_ret || !rect_ok || !cst("ui/sys.frame_arg", &g_frame_arg) ||
            !cst("ui/sys.viewport", &g_viewport) || !cst("ui/sys.px_per_unit", &g_ppu) || g_frame_arg < 0 || g_viewport < 0 ||
            g_ppu < 0 || g_frame_arg >= 0x10000 || g_viewport >= 0x10000 || g_ppu >= 0x10000)
            why = "chat.ui.click's layout is not usable on this build";
        else
            g_rect_ready = true;
    }
    clicks = !why;
    if (!clicks) logf(KILN_LOG_INFO, "ui: clickable chat lines off (%s)", why);

    // the chat log's names and drawn notices (chat.ui.lognames)
    bool names = chat_log_on() && feat("chat.ui.lognames");
    if (names) {
        int64_t name = 0, text = 0, type = 0, account = 0, own = 0, arg = 0, tag1 = 0, tag2 = 0;
        names = cst("chatui/line.name", &name) && cst("chatui/line.text", &text) && cst("chatui/line.type", &type) &&
                cst("chatui/line.account", &account) && cst("chatui/line.own", &own) && cst("chatui/lr.text_arg", &arg) &&
                cst("chatui/line.tag1", &tag1) && cst("chatui/line.tag2", &tag2);
        auto field = [](int64_t v, int64_t width) { return v >= 0 && v + width <= cc::kFieldLimit; };
        names = names && field(name, 16) && field(text, 16) && field(type, 1) && field(account, 8) && field(own, 1) &&
                field(tag1, 4) && field(tag2, 4) && arg > 0 && arg < 0x1000;
        if (names) {
            N = Names{static_cast<uint32_t>(name), static_cast<uint32_t>(text), static_cast<uint32_t>(type),
                      static_cast<uint32_t>(account), static_cast<uint32_t>(own), static_cast<int32_t>(arg)};
            if (!clicks) L.tag1 = static_cast<uint32_t>(tag1), L.tag2 = static_cast<uint32_t>(tag2);
        } else {
            logf(KILN_LOG_WARN, "ui: chat log: speakers' names and drawn notices off: chat.ui.lognames' layout is not usable");
        }
    } else if (chat_log_on()) {
        logf(KILN_LOG_INFO, "ui: chat log: speakers' names and drawn notices off (this game build lacks feature "
                            "chat.ui.lognames); players' lines show a stand-in name");
    }
    if (!clicks && !names) return false;

    if (!gf::chat::lineRender::tap_textReturn::is_resolved(gf_api)) {
        logf(KILN_LOG_WARN, "ui: clickable chat lines and the chat log's names off: the hook in the chat line renderer failed (unresolved)");
        return false;
    }
    auto line_sub = gf::chat::lineRender::tap_textReturn::observe(
        gf_api, g_owner, &on_line, 0, KILN_GF_SUB_CHECKED, "kiln.ui/chat lines (LineTextReturn)");
    if (!line_sub) {
        logf(KILN_LOG_WARN, "ui: clickable chat lines and the chat log's names off: the hook in the chat line renderer failed (%d)",
             static_cast<int>(line_sub.status()));
        return false;
    }
    chat_click_sub() = std::move(line_sub);
    g_names.store(names, std::memory_order_release);
    g_hud_on.store(clicks, std::memory_order_release);
    g_social_on.store(clicks, std::memory_order_release);
    g_clicks.store(clicks, std::memory_order_release);
    g_installed.store(true, std::memory_order_release);
    if (clicks)
        logf(KILN_LOG_INFO, "ui: clickable chat lines on (%s): Kiln's lines with actions react to the mouse while the chat is open",
             forced == 1 ? "KILN_CHAT_CLICKS=1" : "kiln.json ui.chatClicks");
    if (names) logf(KILN_LOG_INFO, "ui: chat log: speakers' names and drawn notices are read as the game draws its lines");
    return true;
}

// After each UI frame, after chat_input_frame_end (game.cpp after_frame).
void chat_click_after_frame(uintptr_t sys10) {
    if (!g_installed.load(std::memory_order_acquire) || !g_clicks.load(std::memory_order_relaxed)) {
        g_seen.clear();
        if (g_chat_click_demand.load(std::memory_order_relaxed) != 0)
            g_chat_click_demand.store(0, std::memory_order_relaxed);
        return;
    }
    const bool hud = g_hud_on.load(std::memory_order_relaxed), social = g_social_on.load(std::memory_order_relaxed);
    cc::FrameResult fr;
    cc::Metrics m;
    if ((hud || social) && g_seen.count > 0 && overlay_draws() && metrics(sys10, &m)) {
        cc::Field hud_field, social_field;
        uint32_t field = 0;
        float px[4] = {0, 0, 0, 0};
        if (chat_field_focus(&field, px)) {
            const cc::Field f{true, cc::Rect{px[0], px[1], px[2], px[3]}};
            if (field == cc::kHud) hud_field = f;
            else if (field == cc::kSocial) social_field = f;
        }
        g_rect_faulted = false;
        fr = cc::frame_end(g_seen, &node_rect, m, hud_field, social_field, hud, social);
        if (g_rect_faulted) {
            clicks_off("reading a chat line's laid-out rectangle faulted");
            fr = cc::FrameResult{};
        } else {
            if (!fr.hud.ok) refused(cc::kHud, fr.hud.why);
            if (!fr.social.ok) refused(cc::kSocial, fr.social.why);
        }
    }
    g_seen.clear();
    const bool nonempty = fr.count > 0 || fr.surfaces != 0;
    if (nonempty || g_pub_nonempty) {
        std::lock_guard lk(g_pub_mu);
        g_pub.count = static_cast<uint32_t>(fr.count);
        g_pub.surfaces = fr.surfaces;
        g_pub.frame = game_frames();
        for (size_t i = 0; i < fr.count; ++i) {
            const cc::Published& p = fr.lines[i];
            g_pub.lines[i] = KilnUiChatLineRect{p.r.x, p.r.y, p.r.w, p.r.h, p.id, p.surface};
        }
        g_pub_nonempty = nonempty;
    }
    if (fr.count > 0) g_cleanup = kCleanupFrames;
    else if (g_cleanup > 0) --g_cleanup;
    const uint32_t want = fr.count > 0 || g_cleanup > 0 ? 1u : 0u;
    if (g_chat_click_demand.load(std::memory_order_relaxed) != want)
        g_chat_click_demand.store(want, std::memory_order_relaxed);
}

// chat_lines op 5. Any thread.
KilnResult chat_click_io(KilnUiChatLines* io) {
    if (!io->data || io->data_len < sizeof(KilnUiChatLineRects)) return KILN_ERR_INVALID_ARGUMENT;
    auto* out = reinterpret_cast<KilnUiChatLineRects*>(const_cast<uint8_t*>(io->data));
    if (out->size < sizeof(KilnUiChatLineRects)) return KILN_ERR_INVALID_ARGUMENT;
    if (!flags_now()) {
        out->count = 0;
        out->surfaces = 0;
        return KILN_ERR_UNAVAILABLE;
    }
    std::lock_guard lk(g_pub_mu);
    const uint32_t size = out->size;
    *out = g_pub;
    if (out->count == 0 && out->surfaces == 0) out->frame = game_frames();
    out->size = size;
    return KILN_OK;
}

uint32_t chat_click_features() {
    const uint32_t now = flags_now();
    if (g_last_flags.exchange(now, std::memory_order_acq_rel) != now) g_changes.fetch_add(1, std::memory_order_acq_rel);
    return now;
}
uint32_t chat_click_changes() { return g_changes.load(std::memory_order_acquire); }

static_assert(sizeof(KilnUiChatLineRect) == 24 && sizeof(KilnUiChatLineRects) == 792 &&
                  offsetof(KilnUiChatLineRects, frame) == 16 && offsetof(KilnUiChatLineRects, lines) == 24,
              "kiln_ui.h KilnUiChatLineRects (chat_lines op 5; Kiln.Ui ChatLineOverlay.cs mirrors it)");
static_assert(cc::kMaxPublished == KILN_UI_CHAT_RECTS_MAX &&
                  static_cast<uint32_t>(cc::kHud) == static_cast<uint32_t>(KILN_UI_CHAT_SURFACE_HUD) &&
                  static_cast<uint32_t>(cc::kSocial) == static_cast<uint32_t>(KILN_UI_CHAT_SURFACE_SOCIAL),
              "chat_click.h's limits and surfaces are kiln_ui.h's");

}  // namespace kui
