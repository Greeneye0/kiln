// SPDX-License-Identifier: MIT
// gate: binder localRender (the pregame UI's own queue, only inside its menu draw)
#pragma once
#include <unordered_map>
#include "menu_play.h"

namespace kui::sessions {

inline uint32_t session() {
    KilnSessionInfo info{};
    info.size = sizeof info;
    return g_api->session(&info) == KILN_OK ? info.state : UINT32_MAX;
}

struct Outcome { uint8_t result = KILN_MENU_IDLE, error{}; };
enum class Step { Idle, Selecting, Joining, Starting };
struct Request {
    Step step{};
    KilnOwner owner{};
    Selection want{};
    uint64_t since{}, accepted{}, callback_id{};
    Address app{};
    uint32_t used{};
    unsigned count{};
    uint8_t initial = KILN_ACCESS_UNKNOWN, wish = KILN_ACCESS_UNKNOWN;
};

inline bool posted(gf::CallResult<bool> r) { return r.ok() && r.value; }

// Write the secret once, straight to the game's own text storage. Neither a typed call nor a notification
// ever receives it. On failure or same-callback cancellation scrub the storage before returning it.
inline bool fill_password(Address a, KilnStr secret) noexcept {
    if (!a) return false;
    __try {
        // kiln-game-value: sigdb menu/text.length is verified at 1026, immediately after the 1024-byte text buffer.
        auto dst = reinterpret_cast<volatile char*>(a + 2);
        for (size_t i = 0; i < secret.len; ++i) dst[i] = secret.ptr[i];
        for (size_t i = secret.len; i < 1024; ++i) dst[i] = 0;
        return put(a + layout.text_length, static_cast<uint16_t>(secret.len)) &&
               put(a, static_cast<uint8_t>(layout.password));
    } __except (EXCEPTION_EXECUTE_HANDLER) { return false; }
}

struct Requests {
    History history;
    Address pregame{};
    bool seen{}, ready{}, busy{}, error{}, dismissed_latch{}, need_list{};
    uint8_t option{};
    bool have_option{};
    Selection candidate{};
    Endpoint destination{};
    uint64_t refresh{};
    std::array<KilnMenuSlot, 52> slots{};
    uint8_t worlds{}, characters{};
    std::unordered_map<KilnOwner, Outcome> outcomes;
    Request pending;
    uint8_t access = KILN_ACCESS_UNKNOWN, candidate_access = KILN_ACCESS_UNKNOWN;
    struct Change {
        uint8_t before = KILN_ACCESS_UNKNOWN, after = KILN_ACCESS_UNKNOWN;
        bool pending() const { return before != KILN_ACCESS_UNKNOWN; }
    } change;

    // Called only on the menu thread with an empty queue. The game's poster borrows no arguments.
    bool save_access(const Menu& m, uint8_t value) {
        if (!layout.can_save() || !ui::postSaveSettings::is_resolved() || !m.capacity || !m.count_is(0)) return false;
        const auto byte = m.access_byte();
        if (!byte || !put(byte, value)) return false;
        if (!posted(ui::postSaveSettings::call(g_owner, m.context())) ||
            !m.count_is(1) || !m.command(0, layout.save_settings)) {
            m.rewind(1);
            put(byte, access);
            return false;
        }
        access = value;
        return true;
    }

    // After an asynchronous failure the old menu may already be gone. Reopen on its next draw.
    // A player edit takes precedence, even if the request's owner has since unloaded.
    void restore(const Menu& m) {
        if (!change.pending() || pending.step == Step::Starting || access == KILN_ACCESS_UNKNOWN) return;
        if (access != change.after || save_access(m, change.before)) change = {};
    }

    void finish(uint8_t result, uint8_t reason = 0) {
        if (result == KILN_MENU_STARTED) change = {};
        if (pending.owner && !owner_gone(pending.owner)) outcomes[pending.owner] = {result, reason};
        pending = {};
        candidate = {};
        candidate_access = KILN_ACCESS_UNKNOWN;
        destination = {};
    }
    bool occupied() const { return busy || pending.step != Step::Idle || change.pending(); }
    uint32_t start(KilnOwner owner, Selection selected, uint8_t wish = KILN_ACCESS_UNKNOWN) {
        if (!selected.valid() || (wish != KILN_ACCESS_UNKNOWN &&
            (wish < KILN_ACCESS_INVITE_ONLY || wish > KILN_ACCESS_PUBLIC))) return KILN_MENU_INVALID;
        if (occupied()) return KILN_MENU_BUSY;
        if (!ready || error) return KILN_MENU_NOT_READY;
        pending = {Step::Selecting, owner, selected, now_ms()};
        pending.initial = access;
        pending.wish = wish;
        outcomes[owner] = {KILN_MENU_PENDING};
        return KILN_MENU_PENDING;
    }
    uint32_t join(KilnOwner owner, KilnStr address, KilnStr secret) {
        if (!callback) return KILN_MENU_WRONG_THREAD;
        Endpoint target;
        if (!address.ptr || !address.len || address.len >= 64 || !target.parse({address.ptr, address.len}) ||
            secret.len > 1024 || (secret.len && (!secret.ptr || std::memchr(secret.ptr, 0, secret.len)))) return KILN_MENU_INVALID;
        Menu m;
        if (occupied()) return KILN_MENU_BUSY;
        if (!ready || error || !m.open() || !layout.verified()) return KILN_MENU_NOT_READY;
        unsigned prefix = secret.len ? 1 : 0;
        if ((m.latch && !dismissed_latch) || !m.count_is(0) || m.capacity < prefix + 2) return KILN_MENU_BUSY;

        // A server target is the game's packed 34-byte variant. Keep only the public endpoint fields,
        // including the server id if we saw the browser resolve this address.
        if (target.ip && target.ip == history.server.ip && target.port == history.server.port)
            target.steam = history.server.steam;
        alignas(16) uint8_t info[34]{};
        std::memcpy(info + 1, &target.steam, sizeof target.steam);
        std::memcpy(info + 9, &target.ip, sizeof target.ip);
        std::memcpy(info + 13, &target.port, sizeof target.port);
        const Label blank{"*", 1, 0};
        Address text{};
        if ((prefix && (!posted(ui::pushTextCommand::call(g_owner, m.context(), &blank)) || !m.count_is(1) ||
                        !(text = m.command(0, layout.text)))) ||
            !posted(ui::closeServerBrowser::call(g_owner, m.context())) || !m.count_is(prefix + 1) ||
            !m.command(prefix, layout.close) || !ui::joinServer::call(g_owner, m.context(), info) ||
            !m.count_is(prefix + 2) || !m.command(prefix + 1, layout.join) ||
            (prefix && (m.command(0, layout.text) != text || !fill_password(text, secret)))) {
            if (text) fill_password(text, {});
            m.rewind(prefix + 2);
            return KILN_MENU_UNAVAILABLE;
        }
        pending = {Step::Joining, owner, {}, now_ms(), 0, callback, 0, m.used, prefix + 2};
        destination = target;
        dismissed_latch = false;
        outcomes[owner] = {KILN_MENU_PENDING};
        return KILN_MENU_PENDING;
    }
    uint32_t cancel(KilnOwner owner) {
        if (pending.owner != owner || !owner) return KILN_MENU_TOO_LATE;
        if (pending.step == Step::Joining && callback && pending.callback_id == callback) {
            Menu m;
            const unsigned n = pending.count;
            if (!m.open() || !m.count_is(n) || !m.command(n - 1, layout.join) || !m.command(n - 2, layout.close) ||
                (n == 3 && !fill_password(m.command(0, layout.password), {}))) return KILN_MENU_TOO_LATE;
            m.latch = 0;
            m.used = pending.used;
            if (!m.rewind(n)) return KILN_MENU_TOO_LATE;
        } else if (pending.step != Step::Selecting) return KILN_MENU_TOO_LATE;
        finish(KILN_MENU_CANCELLED);
        return KILN_MENU_CANCELLED;
    }

    void advance(const Menu& m, const Saves& saves, uint64_t now) {
        auto& p = pending;
        if (p.step != Step::Selecting) return;
        if (!ready || busy || error || owner_gone(p.owner) || now - p.since > 15000) return finish(KILN_MENU_NOT_READY);
        const bool hosted = p.want.mode == KILN_MENU_HOSTED;
        if (hosted && p.initial != access) return finish(KILN_MENU_CHANGED);
        if (hosted && layout.access_offset && access == KILN_ACCESS_UNKNOWN) return finish(KILN_MENU_ACCESS_UNAVAILABLE);
        if (!saves.loaded() || !m.count_is(0) || m.capacity < 2) return;
        KilnMenuSlot tmp;
        if (!saves.record(layout.worlds, p.want.world, tmp) || !saves.record(layout.characters, p.want.character, tmp))
            return finish(KILN_MENU_INVALID);
        if (!p.count) {
            if (!posted(ui::postSelectCharacter::call(g_owner, m.context(), 0, p.want.character)) ||
                !m.count_is(1) || !m.command(0, layout.choose_char) ||
                !posted(ui::postSelectWorld::call(g_owner, m.context(), p.want.world)) ||
                !m.count_is(2) || !m.command(1, layout.choose_world)) {
                m.rewind(2);
                return finish(KILN_MENU_UNAVAILABLE);
            }
            p.count = 2;
            p.since = now;
            return;
        }
        // Never reseat a player who chose something else while the menu was loading.
        if (!saves.matches(p.want)) {
            if (p.accepted || now - p.since > 3000) finish(KILN_MENU_CHANGED);
            return;
        }
        if (!p.accepted) p.accepted = now;
        if (now - p.since < 1000) return;
        uint8_t original{};
        if (!get(m.data + layout.option, original)) return finish(KILN_MENU_NOT_READY);
        unsigned prefix = 0;
        if (hosted) {
            uint8_t desired = p.wish;
            if (desired == KILN_ACCESS_UNKNOWN)
                desired = access == KILN_ACCESS_OFFLINE ? uint8_t{KILN_ACCESS_FRIENDS} : access;
            if (desired != access) {
                if (access == KILN_ACCESS_UNKNOWN || !layout.can_save()) return finish(KILN_MENU_ACCESS_UNAVAILABLE);
                if (m.capacity < 3) return;
                if (!save_access(m, desired)) return finish(KILN_MENU_ACCESS_UNAVAILABLE);
                change = {p.initial, desired};
                prefix = 1;
            }
        }
        if (!posted(ui::postSessionArea::call(g_owner, m.context(), p.want.mode)) ||
            !m.count_is(prefix + 1) || !m.command(prefix, layout.area) || !posted(ui::postStart::call(g_owner, m.context())) ||
            !m.count_is(prefix + 2) || !m.command(prefix + 1, layout.play) ||
            !put(m.data + layout.option, have_option ? option : original) || !put(m.data + layout.starting, uint8_t{1})) {
            // The save is queued, not consumed. Withdraw the whole batch and undo the in-memory edit.
            if (m.rewind(prefix + 2) && change.pending() && put(m.access_byte(), change.before)) {
                access = change.before;
                change = {};
            }
            put(m.data + layout.option, original);
            return finish(KILN_MENU_UNAVAILABLE);
        }
        candidate = p.want;
        candidate_access = access;
        p.step = Step::Starting;
        p.since = now;
        p.app = saves.app;
        dismissed_latch = false;
    }

    void menu() {
        seen = true;
        Menu m;
        Saves s;
        const auto now = now_ms();
        const bool open = session() == KILN_SESSION_NONE && m.open() && layout.verified();
        if (open) {
            access = m.access();
            restore(m);
        }
        const bool loaded = open && s.open(pregame) && s.lobby() && s.loaded();
        if (!m.latch) dismissed_latch = false;
        busy = open && m.latch && !dismissed_latch;
        ready = open && !error && !busy && (!pregame || s.lobby());
        if (!loaded) worlds = characters = 0;
        if (loaded && need_list) {
            worlds = s.list(layout.worlds, 10, slots.data());
            characters = s.list(layout.characters, 16, slots.data() + worlds);
            need_list = false;
        }
        if (ready && !loaded && (need_list || pending.step == Step::Selecting) && now >= refresh && m.count_is(0) && m.capacity) {
            if (!posted(ui::postListWorlds::call(g_owner, m.context(), 0, layout.page)) ||
                !m.count_is(1) || !m.command(0, layout.list)) m.rewind(1);
            refresh = now + 2000;
        }
        if (pending.step == Step::Selecting) advance(m, s, now);
        else if (pending.owner && !busy && now - pending.since > 30000) {
            finish(KILN_MENU_NOT_READY);
            if (open) restore(m);
        }
    }

    void frame() {
        const auto state = session();
        if (!seen || state != KILN_SESSION_NONE) {
            ready = false;
            worlds = characters = 0;
            if (pending.step == Step::Selecting) finish(KILN_MENU_NOT_READY);
        }
        seen = false;
        if (state == KILN_SESSION_HOST || state == KILN_SESSION_REMOTE) {
            pregame = 0;
            busy = false;
            const bool own = state == KILN_SESSION_HOST && candidate.valid();
            const bool remote = state == KILN_SESSION_REMOTE && (destination.ip || destination.steam);
            if (own) history.last = candidate;
            if (own && candidate.mode == KILN_MENU_HOSTED) history.last_access = candidate_access;
            if (remote) history.server = destination;
            if (own || remote) history.store();
            if (pending.owner || own || remote)
                finish((pending.step == Step::Joining ? remote : own) ? KILN_MENU_STARTED : KILN_MENU_CHANGED);
        }
    }
};
}  // namespace kui::sessions
