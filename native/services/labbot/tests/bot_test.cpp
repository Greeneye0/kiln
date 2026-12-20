// SPDX-License-Identifier: MIT
// host tests of kiln.labbot's portable part (bot.cpp), no game: test-labbot-host.sh. Numbered:
//  1 FNV-1a and the character upload, chunk, ack and final-request bytes as the game's Save2 receive reads them;
//  2 the Login message at the reader's offsets; a name too long is refused;
//  3 names, derived character ids and accounts (stable, distinct, GUID-shaped), handles;
//  4 the published state: entries written, a full player array asks for room, a slot or machine the session uses is
//    never overwritten, rewriting is idempotent;
//  5 a join on a fake GameServer that moves records and saves as the game does: login, upload, ready, entity, in game;
//  6 saves acknowledged once per version while in game;
//  7 a clean leave: final request, the record ends its game, the final save is acked, the record frees: Left;
//  8 a drop, and a leave before the bot is in game (always a drop);
//  9 failures, each with its reason: never in the published state, the login refused, the upload refused, no spawn
//    position, the record taken over; the game removing an in-game bot is Left with the record's state;
// 10 a leave whose record never frees is dropped after the limit;
// 11 logged_in: whether the game made the bot's record (it knows the bot's character from then on);
// 12 the publisher: listed bots in every publish, a left bot cleared from the next ones even when another bot takes its
//    place at once;
// 13 the bot's client input: PlayerInput's camera and readiness found by the game's reflection (server f0d824be's
//    layout), refused when a part is missing or of another type or size; written part by part, nothing else touched;
// 14 machine indices: a bot gets the highest free index no bot held before in this server session (a left bot's machine
//    index keeps its never-acknowledged backlog: lab p1), slots the highest free one;
// 16 the character upload in several Save2 chunks;
// 17 saved rejoins: a keeping join copies each save before acknowledging it and keeps the confirmed final save; a saved
//    join logs in as a saved character and uploads it; missing, live, stale, incomplete (drop, no final save) and refused
//    (no copy, another version) are told apart; an ordinary join copies nothing and stays a new character.
#include <cstdio>
#include <cstring>
#include <map>
#include <string>
#include <vector>

#include "../bot.h"
#include "../input_services.h"

using namespace labbot;

namespace {

int g_checks = 0, g_failures = 0;
#define CHECK(cond, ...)                                                   \
    do {                                                                   \
        ++g_checks;                                                        \
        if (!(cond)) {                                                     \
            ++g_failures;                                                  \
            std::printf("FAIL line %d: %s: ", __LINE__, #cond);            \
            std::printf(__VA_ARGS__);                                      \
            std::printf("\n");                                             \
        }                                                                  \
    } while (0)

uint32_t rd32(const uint8_t* p) { return p[0] | p[1] << 8 | p[2] << 16 | uint32_t(p[3]) << 24; }
uint16_t rd16(const uint8_t* p) { return uint16_t(p[0] | p[1] << 8); }

// ---- 1 ----
void t_wire() {
    CHECK(fnv1a32(nullptr, 0) == 0x811c9dc5u, "empty");
    const uint8_t a[] = {'a'};
    CHECK(fnv1a32(a, 1) == 0xe40c292cu, "'a' = %08x", fnv1a32(a, 1));
    const auto up = new_character_upload();
    // u8 not compressed, u8 new character 1 (0 = the section is a saved entity: Save2 stores +0x14c = byte == 0 and the
    // spawn then deserializes it, 0x7a93a0), u32 38 + the character creator's 38 bytes (u8, 9 x u32, u8: what the spawn of
    // a new character reads, 0x6ff580), u32 knowledge size 4, u32 no knowledge entries (lab s2-s4: "Could not spawn Player
    // Entity" with byte 1 = 0, the game reading our bytes as a saved entity)
    std::vector<uint8_t> want = {0, 1, 38, 0, 0, 0};
    want.insert(want.end(), 38, 0);
    for (uint8_t b : {4, 0, 0, 0, 0, 0, 0, 0}) want.push_back(b);
    CHECK(up == want, "upload is %zu bytes", up.size());
    CHECK(up.size() == 52 && kCharacterBytes == 38, "52 bytes, a 38-byte character section");
    const auto c = save_chunk(up);
    CHECK(c.size() == 1 + 4 + 4 + 4 + 2 + up.size(), "chunk size %zu", c.size());
    if (c.size() >= 15) {
        CHECK(c[0] == 1, "chunk type");
        CHECK(rd32(&c[1]) == fnv1a32(up.data(), up.size()) && rd32(&c[1]) != 0, "hash");
        CHECK(rd32(&c[5]) == up.size(), "total");
        CHECK(rd32(&c[9]) == 0, "offset");
        CHECK(rd16(&c[13]) == up.size(), "length");
        CHECK(std::memcmp(&c[15], up.data(), up.size()) == 0, "bytes");
    }
    CHECK(save_chunk(std::vector<uint8_t>(70000, 1)).empty(), "a body over one chunk is refused");
    const auto k = save_ack(0x01020304);
    CHECK(k.size() == 6 && k[0] == 0 && k[1] == 4 && rd32(&k[2]) == 0x01020304, "ack");
    const auto f = save_final_request();
    CHECK(f.size() == 2 && f[0] == 0 && f[1] == 2, "final request");
}

// ---- 2 ----
void t_login() {
    LoginLayout L;
    uint8_t id[16];
    for (int i = 0; i < 16; ++i) id[i] = uint8_t(0xa0 + i);
    std::vector<uint8_t> m(L.size, 0xcc);
    CHECK(write_login(L, "Bot Alder", id, true, m.data(), m.size()), "written");
    CHECK(m[L.type] == 0, "type Login");
    CHECK(rd32(&m[L.name_len]) == 9 && std::memcmp(&m[L.name], "Bot Alder", 9) == 0, "name");
    CHECK(m[L.character_present] == 1 && std::memcmp(&m[L.character], id, 16) == 0, "character");
    CHECK(m[L.toggle_present] == 1, "the receive requires inputToggleConfig");
    CHECK(m[L.version_present] == 0, "no build version: the server skips its check");
    CHECK(m[L.new_present] == 1 && m[L.is_new] == 1, "new character");
    size_t other = 0;
    for (size_t i = L.name + 9; i < L.character_present; ++i) other += m[i] != 0;
    CHECK(other == 0, "the rest of the name field is zero");
    CHECK(!write_login(L, std::string(0x101, 'x'), id, true, m.data(), m.size()), "a name over the field");
    CHECK(!write_login(L, "x", id, true, m.data(), L.size - 1), "a buffer smaller than the message");
}

// ---- 3 ----
void t_identity() {
    std::string why;
    CHECK(valid_name("labbot-1", &why), "%s", why.c_str());
    CHECK(valid_name("Bot Alder_2.b", &why), "%s", why.c_str());
    CHECK(!valid_name("", &why), "empty");
    CHECK(!valid_name(std::string(33, 'a'), &why), "too long");
    CHECK(!valid_name(" a", &why) && !valid_name("a ", &why), "edge spaces");
    CHECK(!valid_name("a\nb", &why) && !valid_name("a/b", &why) && !valid_name("\xc3\xa9", &why), "bad characters");
    uint8_t a[16], b[16], c[16];
    derive_character("alder", a);
    derive_character("alder", b);
    derive_character("birch", c);
    CHECK(std::memcmp(a, b, 16) == 0, "stable");
    CHECK(std::memcmp(a, c, 16) != 0, "distinct");
    CHECK((a[6] >> 4) == 5 && (a[8] & 0xc0) == 0x80, "version 5, RFC 4122 variant: %02x %02x", a[6], a[8]);
    CHECK(derive_account("alder") == derive_account("alder") && derive_account("alder") != derive_account("birch"), "accounts");
    CHECK(derive_account("alder") != 0, "nonzero account");
    CHECK(machine_handle(16) == (0x55u << 7 | 16) && (machine_handle(16) & 0x7f) == 16, "machine handle");
    CHECK(player_handle(15) == (0x55u << 6 | 15) && (player_handle(15) & 0x3f) == 15, "player handle");
}

// ---- 4: a buffer with the snapshot's layout; each machine's player array points at storage of the test's own ----
struct Snap {
    SnapLayout L;
    std::vector<uint8_t> buf;
    std::vector<std::vector<uint32_t>> arrays;
    Snap() : buf(L.size, 0), arrays(L.machine_count) {}
    uint8_t* m(uint32_t i) { return &buf[L.machines + i * L.machine_stride]; }
    uint8_t* p(uint32_t s) { return &buf[L.players + s * L.player_stride]; }
    void give(uint32_t i, size_t cap) {  // the game's reserve: room for `cap` handles
        arrays[i].assign(cap, 0);
        uint8_t* a = m(i) + L.m_players;
        uint32_t* data = arrays[i].data();
        uint64_t c = cap;
        std::memcpy(a, &data, sizeof data);
        std::memcpy(a + 16, &c, 8);
    }
    uint64_t count(uint32_t i) {
        uint64_t n;
        std::memcpy(&n, m(i) + L.m_players + 8, 8);
        return n;
    }
};

void t_snapshot() {
    Snap s;
    CHECK(s.L.valid(), "default layout");
    SnapEntry e;
    e.machine_index = 16;
    e.slot = 15;
    e.machine = machine_handle(16);
    e.player = player_handle(15);
    e.group = 0x1234;
    e.account = 0x1122334455667788ull;
    CHECK(put_entries(s.buf.data(), s.L, e) == Put::NeedCapacity, "no room in the machine's player array");
    CHECK(!has_entries(s.buf.data(), s.L, e), "not listed yet");
    s.give(16, 1);
    CHECK(put_entries(s.buf.data(), s.L, e) == Put::Ok, "written");
    CHECK(has_entries(s.buf.data(), s.L, e), "listed");
    CHECK(rd32(s.p(15)) == e.player && rd32(s.p(15) + s.L.p_machine) == e.machine && rd32(s.p(15) + s.L.p_group) == 0x1234,
          "player entry");
    CHECK(rd32(s.p(15) + s.L.p_remote) != 0, "a remote player");
    uint64_t acct;
    std::memcpy(&acct, s.p(15) + s.L.p_account, 8);
    CHECK(acct == e.account, "account");
    CHECK(rd32(s.m(16)) == e.machine && s.m(16)[s.L.m_remote] == 1, "machine entry");
    CHECK(s.count(16) == 1 && s.arrays[16][0] == e.player, "the machine lists the player");
    CHECK(put_entries(s.buf.data(), s.L, e) == Put::Ok && s.count(16) == 1, "idempotent");
    CHECK(player_in(s.buf.data(), s.L, 15) == e.player && machine_in(s.buf.data(), s.L, 16) == e.machine, "readers");
    // the session uses the slot (a real player joined there): nothing of the bot's is written
    Snap t;
    t.give(16, 4);
    const uint32_t real = 0x40 | 15;
    std::memcpy(t.p(15), &real, 4);
    CHECK(put_entries(t.buf.data(), t.L, e) == Put::Taken, "slot taken");
    CHECK(rd32(t.m(16)) == 0 && t.count(16) == 0, "machine untouched when the slot is taken");
    Snap u;
    u.give(16, 4);
    const uint32_t realm = 0x80 | 16;
    std::memcpy(u.m(16), &realm, 4);
    CHECK(put_entries(u.buf.data(), u.L, e) == Put::Taken && rd32(u.p(15)) == 0, "machine taken: player untouched");
    SnapEntry bad = e;
    bad.slot = 16;
    CHECK(put_entries(s.buf.data(), s.L, bad) == Put::Bad, "slot out of range");
    // the bot left: its entries go from the buffer the session copies forward; a real connection's never do
    CHECK(clear_entries(s.buf.data(), s.L, e), "cleared");
    CHECK(!has_entries(s.buf.data(), s.L, e) && player_in(s.buf.data(), s.L, 15) == 0 && machine_in(s.buf.data(), s.L, 16) == 0,
          "no entries left");
    CHECK(s.count(16) == 0 && s.m(16)[s.L.m_remote] == 0 && rd32(s.p(15) + s.L.p_remote) == 0, "machine list and remote marks reset");
    std::memcpy(&acct, s.p(15) + s.L.p_account, 8);
    CHECK(acct == 0 && rd32(s.p(15) + s.L.p_group) == 0, "account and group reset");
    CHECK(!clear_entries(s.buf.data(), s.L, e), "nothing left to clear");
    CHECK(!clear_entries(t.buf.data(), t.L, e) && rd32(t.p(15)) == real, "a real player's slot is never cleared");
    CHECK(!clear_entries(u.buf.data(), u.L, e) && rd32(u.m(16)) == realm, "a real machine is never cleared");
    CHECK(!clear_entries(s.buf.data(), s.L, bad), "slot out of range: nothing");
}

// ---- 5..10: a fake GameServer ----
struct FakeGame : Engine {
    LoginLayout L;
    bool visible = true;           // the published state shows the bot
    int visible_after = 0;         // ... from this many in_snapshot calls on
    int snapshot_calls = 0;
    bool refuse_login = false;     // record state 6 at login (version / full)
    bool refuse_upload = false;    // Save2 status 9
    bool no_spawn = false;         // the spawn search fails: record state 6
    bool never_free = false;       // a leaving record never frees
    int load_frames = 3;           // spawn search
    uint64_t upload_capacity = 0x40000;  // Save2's upload buffer (save +0x110 {data, size, capacity})
    int save_after = 0;            // frames after the login until Save2 takes the player (waits for its upload)
    struct Rec { uint32_t handle = 0, peer = 0, entity = 0; uint8_t state = 0, perms = 0x3f; int wait = 0; };
    struct Sav {
        uint32_t handle = 0, version = 0;
        uint8_t state = 0, status = 3, has_entity = 0;
        bool final = false;
        int since = 0;
        bool sending_final = false;     // the save going out is the final one (the record is leaving)
        std::vector<uint8_t> recv;      // the upload's chunks so far
    };
    // Save2 takes the player: waits for its upload
    static Sav taken(uint32_t handle) {
        Sav r;
        r.handle = handle;
        r.state = 1;
        return r;
    }
    Rec rec[16];
    Sav sav[16];
    int pending_save[16] = {};
    std::vector<std::string> calls;
    std::string login_name;
    uint8_t login_char[16] = {};
    int login_new = -1;                  // the login's new-character byte
    std::vector<uint8_t> uploaded;       // the whole character upload the game took
    bool creator_instead = false, repeat_generation = false;
    bool final_rollback = false, periodic_copy_fails = false, ignore_final_request = false, cancel_upload = false;
    bool copy_fails = false;             // save_copy: this build copies nothing
    uint32_t copy_skew = 0;              // save_copy: the copy is of another version
    // the character the fake server saves: a body tagged with its version and final flag (a test stand-in for the
    // converted Save2 save; labbot.cpp makes the real one with server_wire.h)
    static std::vector<uint8_t> body_of(uint32_t version, bool final, size_t extra = 0) {
        std::vector<uint8_t> b = {0, 0, 'S', '2', 'B', 'H', uint8_t(version), uint8_t(version >> 8), uint8_t(final ? 1 : 0)};
        b.insert(b.end(), extra, uint8_t(version));
        return b;
    }
    size_t body_extra = 0;               // bytes added to each saved body (a big character)
    int ready_types = 0;
    uint64_t frame_no = 0;

    bool in_snapshot(const SnapEntry&) override { return visible && ++snapshot_calls > visible_after; }
    bool add_player(uint32_t machine, const uint8_t* m) override {
        calls.push_back("add_player");
        const uint32_t slot = machine == machine_handle(16) ? 15 : 14;
        const uint32_t n = rd32(m + L.name_len);
        login_name.assign(reinterpret_cast<const char*>(m + L.name), n);
        std::memcpy(login_char, m + L.character, 16);
        login_new = m[L.new_present] ? m[L.is_new] : -1;
        if (m[L.type] != 0 || !m[L.character_present] || !m[L.toggle_present]) return true;  // the game ignores it
        rec[slot] = Rec{player_handle(slot), machine, 0, uint8_t(refuse_login ? 6 : 1), 0x3f, load_frames};
        if (save_after) pending_save[slot] = save_after;
        else sav[slot] = taken(player_handle(slot));
        return true;
    }
    RecordView record(uint32_t s) override {
        RecordView v;
        v.readable = true;
        v.handle = rec[s].handle;
        v.peer = rec[s].peer;
        v.entity = rec[s].entity;
        v.state = rec[s].state;
        v.permissions = rec[s].perms;
        return v;
    }
    SaveView save(uint32_t s, bool read_generation = false) override {
        SaveView v;
        v.readable = true;
        v.generation_read = read_generation && !generation_unreadable;
        v.generation = generation(sav[s]) + (change_at_ack && sav[s].state == 5 ? 1 : 0);
        v.handle = sav[s].handle;
        v.version = sav[s].version;
        v.state = sav[s].state;
        v.status = sav[s].status;
        v.has_entity = sav[s].has_entity;
        v.upload_capacity = upload_capacity;
        return v;
    }
    bool save_receive(uint32_t player, const std::vector<uint8_t>& m, bool* fin) override {
        *fin = false;
        Sav& r = sav[player & 0x3f];
        if (r.handle != player || m.empty()) return true;
        if (m[0] == 1) {
            calls.push_back("upload");
            if (r.state != 1 || m.size() < 15) return true;
            // the receive reassembles the chunks by offset and checks the hash over the whole
            const uint32_t total = rd32(&m[5]), offset = rd32(&m[9]);
            if (offset == 0) r.recv.clear();
            if (offset != r.recv.size() || m.size() != 15u + rd16(&m[13])) return true;
            r.recv.insert(r.recv.end(), m.begin() + 15, m.end());
            if (r.recv.size() < total) return true;
            const std::vector<uint8_t> body = std::move(r.recv);
            r.recv.clear();
            if (body.size() != total || rd32(&m[1]) != fnv1a32(body.data(), body.size())) return true;
            uploaded = body;
            r.state = cancel_upload ? 6 : 2;
            r.status = refuse_upload ? 9 : 0;
            r.has_entity = !creator_instead && body.size() > 1 && body[1] == 0;  // +0x14c: the section is a saved entity
        } else if (m[0] == 0 && m.size() >= 2) {
            if (m[1] & 2) {
                calls.push_back("final");
                r.final = true;
                *fin = !ignore_final_request;
                if (ignore_final_request) rec[player & 0x3f].state = 4;  // removal for a different reason
            }
            if ((m[1] & 4) && m.size() >= 6 && rd32(&m[2]) == r.version && r.state == 4) {
                calls.push_back("ack " + std::to_string(r.version));
                r.state = r.final ? 5 : 2;
            }
        }
        return true;
    }
    bool machine_login(uint32_t machine, uint8_t type) override {
        calls.push_back("ready " + std::to_string(type));
        ++ready_types;
        if (type == 2)
            for (Rec& x : rec)
                if (x.peer == machine && x.state == 2) x.state = 3;
        return true;
    }
    bool end_game(uint32_t slot) override {
        calls.push_back("end");
        if (rec[slot].state == 3) rec[slot].state = 4;
        return true;
    }
    bool generation_unreadable = false, change_at_ack = false;
    uint32_t generation(const Sav& r) const {
        return repeat_generation || (final_rollback && r.sending_final) ? 1 : r.version;
    }
    SaveCopy save_copy(const Bot& bot) override {
        const auto slot = bot.entry.slot, player = bot.entry.player;
        calls.push_back("copy");
        SaveCopy c;
        const Sav& r = sav[slot];
        if (copy_fails || (periodic_copy_fails && !r.sending_final)) {
            c.why = "the test build copies no saves";
            return c;
        }
        if (r.handle != player || r.state != 4) {
            c.why = "not sending";
            return c;
        }
        c.ok = true;
        c.version = r.version + copy_skew;
        c.generation = generation(r);
        c.final = r.sending_final;
        c.upload = body_of(r.version, r.sending_final, body_extra);
        c.entity_bytes = uint32_t(c.upload.size());
        return c;
    }
    // one server frame of the game's own update (before the bot's step)
    void frame() {
        ++frame_no;
        for (uint32_t s = 0; s < 16; ++s) {
            Rec& x = rec[s];
            Sav& r = sav[s];
            if (pending_save[s] && --pending_save[s] == 0) r = taken(player_handle(s));
            if (!x.handle) continue;
            if (x.state == 1 && r.state != 1 && r.handle && --x.wait <= 0) x.state = no_spawn ? 6 : 2;
            if (x.state == 3 && !x.entity && r.status == 0) x.entity = s + 1;
            if (x.state == 3 && frame_no % 50 == 0 && r.state == 2) {  // a world save goes out
                ++r.version;
                r.state = 4;
                r.since = 0;
                r.sending_final = false;
            }
            if (r.state == 4 && ++r.since > 300) r.state = r.final ? 6 : 2;  // the 5 s ack timeout
            if (x.state == 4) {  // remove the entity, send the final save
                x.entity = 0;
                x.state = 5;
                ++r.version;
                r.state = 4;
                r.since = 0;
                r.sending_final = true;
            } else if (x.state == 5 && (r.state == 5 || r.state == 6) && !never_free) {
                x = Rec{};
                r = Sav{};
            }
        }
    }
};

Bot make_bot() {
    Bot b;
    b.name = "Bot Alder";
    derive_character(b.name, b.character);
    b.account = derive_account(b.name);
    b.entry.machine_index = 16;
    b.entry.slot = 15;
    b.entry.machine = machine_handle(16);
    b.entry.player = player_handle(15);
    b.entry.group = 7;
    b.entry.account = b.account;
    b.phase = Phase::Connecting;
    return b;
}

// runs frames until `until` holds or `max` frames pass; returns the frames used
int run(FakeGame& g, Bot& b, int max, bool (*until)(const Bot&), uint64_t* step) {
    for (int i = 0; i < max; ++i) {
        g.frame();
        b.step(g, ++*step, g.L);
        if (until(b)) return i + 1;
    }
    return -1;
}
bool in_game(const Bot& b) { return b.phase == Phase::InGame; }
bool ended(const Bot& b) { return b.phase == Phase::Left || b.phase == Phase::Failed; }

void t_join() {
    FakeGame g;
    g.visible_after = 2;
    Bot b = make_bot();
    uint64_t step = 100;
    const int n = run(g, b, 200, in_game, &step);
    CHECK(n > 0, "in game: phase %s, reason %s", phase_name(b.phase), b.reason.c_str());
    CHECK(b.entity == 16, "entity %u", b.entity);
    CHECK(g.login_name == "Bot Alder" && std::memcmp(g.login_char, b.character, 16) == 0, "the login named the bot's character");
    CHECK(g.calls.size() >= 4 && g.calls[0] == "add_player" && g.calls[1] == "upload" && g.calls[2] == "ready 1" && g.calls[3] == "ready 2",
          "order: %s %s %s %s", g.calls.size() > 0 ? g.calls[0].c_str() : "", g.calls.size() > 1 ? g.calls[1].c_str() : "",
          g.calls.size() > 2 ? g.calls[2].c_str() : "", g.calls.size() > 3 ? g.calls[3].c_str() : "");
    int adds = 0, uploads = 0;
    for (auto& c : g.calls) adds += c == "add_player", uploads += c == "upload";
    CHECK(adds == 1 && uploads == 1, "one login (%d), one upload (%d)", adds, uploads);
    CHECK(b.injected(), "listed while in game");
    CHECK(b.in_game > b.joined && b.permissions == 0x3f && b.record_state == 3, "in game at %llu, perms %02x",
          (unsigned long long)b.in_game, b.permissions);
}

void t_acks() {
    FakeGame g;
    Bot b = make_bot();
    uint64_t step = 0;
    run(g, b, 200, in_game, &step);
    for (int i = 0; i < 400; ++i) {
        g.frame();
        b.step(g, ++step, g.L);
    }
    int acks = 0;
    for (auto& c : g.calls) acks += c.rfind("ack ", 0) == 0;
    CHECK(acks >= 7 && acks == int(b.saves_acked), "acks %d, counted %u", acks, b.saves_acked);
    CHECK(g.sav[15].state != 4 || g.sav[15].since < 5, "no save left waiting for its ack");
    CHECK(b.phase == Phase::InGame, "still in game: %s", phase_name(b.phase));
}

void t_leave() {
    FakeGame g;
    Bot b = make_bot();
    uint64_t step = 0;
    run(g, b, 200, in_game, &step);
    b.leave(false);
    const int n = run(g, b, 400, ended, &step);
    CHECK(n > 0 && b.phase == Phase::Left, "left: %s (%s)", phase_name(b.phase), b.reason.c_str());
    bool fin = false, end = false, final_ack = false;
    for (auto& c : g.calls) fin |= c == "final", end |= c == "end", final_ack |= c.rfind("ack ", 0) == 0 && g.sav[15].handle == 0;
    CHECK(fin && end, "final request and end of game");
    CHECK(g.rec[15].handle == 0, "the record is free");
    CHECK(!b.injected(), "no longer listed");
    CHECK(b.reason.find("logged out") != std::string::npos, "reason %s", b.reason.c_str());
}

void t_drop() {
    FakeGame g;
    Bot b = make_bot();
    uint64_t step = 0;
    run(g, b, 200, in_game, &step);
    b.leave(true);
    g.frame();
    b.step(g, ++step, g.L);
    CHECK(b.phase == Phase::Left && !b.injected(), "dropped at once: %s", phase_name(b.phase));
    CHECK(b.reason.find("dropped") != std::string::npos, "reason %s", b.reason.c_str());
    FakeGame h;
    h.visible = false;
    Bot c = make_bot();
    c.step(h, 1, h.L);
    c.leave(false);
    c.step(h, 2, h.L);
    CHECK(c.phase == Phase::Left && !c.injected(), "a leave before the game: a drop (%s)", phase_name(c.phase));
}

void t_failures() {
    struct Case {
        const char* what;
        void (*setup)(FakeGame&);
        const char* reason;
    } cases[] = {
        {"never published", [](FakeGame& g) { g.visible = false; }, "published"},
        {"login refused", [](FakeGame& g) { g.refuse_login = true; }, "refused the login"},
        {"upload refused", [](FakeGame& g) { g.refuse_upload = true; }, "upload"},
        {"no spawn position", [](FakeGame& g) { g.no_spawn = true; }, "spawn"},
    };
    for (const Case& c : cases) {
        FakeGame g;
        c.setup(g);
        Bot b = make_bot();
        uint64_t step = 0;
        Limits lim;
        lim.connect = lim.login = lim.load = lim.spawn = 100;
        for (int i = 0; i < 400 && !ended(b); ++i) {
            g.frame();
            b.step(g, ++step, g.L, lim);
        }
        CHECK(b.phase == Phase::Failed && !b.injected(), "%s: %s", c.what, phase_name(b.phase));
        CHECK(b.reason.find(c.reason) != std::string::npos, "%s: reason '%s'", c.what, b.reason.c_str());
    }
    // the server's upload buffer is smaller than the character: refused before anything is sent, with both sizes
    {
        FakeGame g;
        g.upload_capacity = 8;
        Bot b = make_bot();
        uint64_t step = 0;
        for (int i = 0; i < 20 && !ended(b); ++i) {
            g.frame();
            b.step(g, ++step, g.L);
        }
        bool uploaded = false;
        for (auto& c : g.calls) uploaded |= c == "upload";
        CHECK(b.phase == Phase::Failed && !uploaded, "too big: %s, uploaded %d", phase_name(b.phase), uploaded);
        const std::string size = "(" + std::to_string(new_character_upload().size()) + " bytes)";
        CHECK(b.reason.find(size) != std::string::npos && b.reason.find("(8 bytes)") != std::string::npos, "reason '%s'", b.reason.c_str());
        FakeGame h;
        h.upload_capacity = 0;  // not known on this build: the bot sends it and the game decides
        Bot c = make_bot();
        step = 0;
        CHECK(run(h, c, 200, in_game, &step) > 0, "unknown capacity: in game (%s)", c.reason.c_str());
    }
    // Save2 takes the player some frames after the login: the upload waits for it and goes once (an early one is dropped)
    {
        FakeGame g;
        g.save_after = 6;
        Bot b = make_bot();
        uint64_t step = 0;
        const int n = run(g, b, 200, in_game, &step);
        int uploads = 0;
        for (auto& c : g.calls) uploads += c == "upload";
        CHECK(n > 0 && uploads == 1, "late save slot: %s, %d upload(s), reason '%s'", phase_name(b.phase), uploads, b.reason.c_str());
    }
    // taken over: the record names another handle while the bot logs in
    {
        FakeGame g;
        g.load_frames = 50;
        Bot b = make_bot();
        uint64_t step = 0;
        for (int i = 0; i < 5; ++i) {
            g.frame();
            b.step(g, ++step, g.L);
        }
        g.rec[15].handle = 0x40 | 15;
        g.frame();
        b.step(g, ++step, g.L);
        CHECK(b.phase == Phase::Failed && b.reason.find("record") != std::string::npos, "taken over: %s '%s'", phase_name(b.phase), b.reason.c_str());
    }
    // the game removes an in-game bot (a kick): Left, with the record's state
    {
        FakeGame g;
        Bot b = make_bot();
        uint64_t step = 0;
        run(g, b, 200, in_game, &step);
        g.rec[15] = FakeGame::Rec{};
        g.frame();
        b.step(g, ++step, g.L);
        CHECK(b.phase == Phase::Left && b.reason.find("removed") != std::string::npos, "kicked: %s '%s'", phase_name(b.phase), b.reason.c_str());
    }
}

// 11: the limits are wall-clock milliseconds (labbot.cpp passes GetTickCount64): the GameServer's receive step runs
// hundreds of times a second (lab p1: 3600 steps in 5.5 s), so a slow spawn search (a rejoin) must not fail at 5 s
void t_limits_are_time() {
    FakeGame g;
    g.load_frames = 1000000;  // the spawn search does not end in this test
    Bot b = make_bot();
    uint64_t ms = 1000;
    for (int i = 0; i < 6000 && !ended(b); ++i) {  // 6 s, one step a millisecond
        g.frame();
        b.step(g, ++ms, g.L);
    }
    CHECK(b.phase == Phase::Loading, "6 s of 1 ms steps: still loading (%s: %s)", phase_name(b.phase), b.reason.c_str());
    for (int i = 0; i < 60 && !ended(b); ++i) {  // then a step a second up to the limit
        g.frame();
        ms += 1000;
        b.step(g, ms, g.L);
    }
    CHECK(b.phase == Phase::Failed && b.reason.find("state 1") != std::string::npos, "the load limit: %s '%s'", phase_name(b.phase), b.reason.c_str());
    Limits lim;
    CHECK(lim.connect >= 10000 && lim.load >= 60000 && lim.leave >= 20000, "limits in ms");
}

void t_leave_timeout() {
    FakeGame g;
    g.never_free = true;
    Bot b = make_bot();
    uint64_t step = 0;
    run(g, b, 200, in_game, &step);
    b.leave(false);
    Limits lim;
    lim.leave = 120;
    for (int i = 0; i < 400 && !ended(b); ++i) {
        g.frame();
        b.step(g, ++step, g.L, lim);
    }
    CHECK(b.phase == Phase::Left && !b.injected(), "ended: %s", phase_name(b.phase));
    CHECK(b.reason.find("dropped") != std::string::npos, "reason '%s'", b.reason.c_str());
}

// ---- 11: a character that logged in on this server is remembered (kiln.labbot refuses its next join at once: the game
// never spawns it again after its logout while the server runs, lab p1, p2, s6) ----
void t_logged_in() {
    FakeGame g;
    Bot b = make_bot();
    uint64_t step = 0;
    b.step(g, ++step, g.L);
    CHECK(b.phase == Phase::LoggingIn && b.logged_in, "the login made its record: logged in (%s)", phase_name(b.phase));
    FakeGame h;
    h.visible = false;
    Bot c = make_bot();
    c.step(h, 1, h.L);
    c.leave(true);
    c.step(h, 2, h.L);
    CHECK(c.phase == Phase::Left && !c.logged_in, "never in the published state: the game never saw its character");
    FakeGame r;
    r.refuse_login = true;
    Bot d = make_bot();
    d.step(r, 1, r.L);
    CHECK(d.phase == Phase::Failed && d.logged_in, "a record the game refused (state 6) still names the character");
}

// ---- 12: the publisher: a left bot's entries are cleared from the next publishes even when another bot is listed in
// its place at once (a drop, then a join: the old per-index clear was dropped by the join and the session kept copying
// the left bot forward, so the game kept its record: a ghost player) ----
struct SnapOps : Publisher::Ops {
    Snap& s;
    std::vector<std::string> log;
    explicit SnapOps(Snap& snap) : s(snap) {}
    Put put(const SnapEntry& e) override {
        log.push_back("put " + std::to_string(e.slot));
        return put_entries(s.buf.data(), s.L, e);
    }
    bool grow(const SnapEntry& e) override {
        log.push_back("grow " + std::to_string(e.machine_index));
        s.give(e.machine_index, 1);
        return true;
    }
    bool clear(const SnapEntry& e) override {
        log.push_back("clear " + std::to_string(e.slot));
        return clear_entries(s.buf.data(), s.L, e);
    }
};

SnapEntry entry_of(uint32_t slot, uint32_t machine_index) {
    SnapEntry e;
    e.slot = slot;
    e.machine_index = machine_index;
    e.player = player_handle(slot);
    e.machine = machine_handle(machine_index);
    e.group = 7;
    e.account = 0x99;
    return e;
}

void t_publisher() {
    const SnapEntry a = entry_of(15, 16), b = entry_of(14, 15);
    {   // a bot is listed in every publish, its machine's array grown once through the game's reserve
        Publisher p;
        CHECK(p.idle(), "idle at first");
        Snap s;
        SnapOps ops(s);
        p.list(0, a);
        CHECK(!p.idle() && p.apply(ops) && has_entries(s.buf.data(), s.L, a), "listed");
        CHECK(ops.log.size() == 3 && ops.log[1] == "grow 16", "grown once (%zu calls)", ops.log.size());
        p.list(0, a);  // the GameServer step says it again each frame
        CHECK(p.apply(ops) && has_entries(s.buf.data(), s.L, a), "still listed");
        // it leaves: cleared from the next kClears publishes, then the publisher is idle
        p.unlist(0);
        for (int i = 0; i < Publisher::kClears; ++i) {
            put_entries(s.buf.data(), s.L, a);  // a buffer in flight still holds it (the session's copy forward)
            CHECK(!p.apply(ops) && !has_entries(s.buf.data(), s.L, a), "cleared in publish %d", i + 1);
        }
        CHECK(p.idle(), "idle after %u clears", Publisher::kClears);
        put_entries(s.buf.data(), s.L, a);
        p.apply(ops);
        CHECK(has_entries(s.buf.data(), s.L, a), "no clear after the last");
    }
    {   // A drops and B joins in A's place at once (the same index, another slot): A is still cleared every publish
        Publisher p;
        Snap s;
        SnapOps ops(s);
        p.list(0, a);
        p.apply(ops);
        p.unlist(0);
        p.list(0, b);
        for (int i = 0; i < Publisher::kClears; ++i) {
            put_entries(s.buf.data(), s.L, a);  // the session copied A forward
            CHECK(p.apply(ops), "B listed");
            CHECK(!has_entries(s.buf.data(), s.L, a) && player_in(s.buf.data(), s.L, 15) == 0, "A cleared in publish %d", i + 1);
            CHECK(has_entries(s.buf.data(), s.L, b), "B listed in publish %d", i + 1);
        }
    }
    {   // B gets A's slot and machine (the same handles) while A's clears run: the clear runs first, B ends listed
        Publisher p;
        Snap s;
        SnapOps ops(s);
        p.list(1, a);
        p.apply(ops);
        p.unlist(1);
        p.list(0, a);  // a lower index, as t_join picks the first free one
        for (int i = 0; i < 3; ++i) CHECK(p.apply(ops) && has_entries(s.buf.data(), s.L, a), "the new bot listed (%d)", i + 1);
    }
    {   // more left bots than one per index: every one is cleared
        Publisher p;
        Snap s;
        SnapOps ops(s);
        std::vector<SnapEntry> gone;
        for (uint32_t k = 0; k < 6; ++k) {
            const SnapEntry e = entry_of(15 - k, 16 - k);
            gone.push_back(e);
            p.list(0, e);
            p.apply(ops);
            p.unlist(0);
        }
        for (const SnapEntry& e : gone) put_entries(s.buf.data(), s.L, e);
        p.apply(ops);
        bool any = false;
        for (const SnapEntry& e : gone) any = any || has_entries(s.buf.data(), s.L, e);
        CHECK(!any, "six left bots of one index all cleared");
    }
    {   // the session took the slot (a real connection): counted, nothing written
        Publisher p;
        Snap s;
        s.give(16, 1);
        const uint32_t real = 0x40 | 15;
        std::memcpy(s.p(15), &real, 4);
        SnapOps ops(s);
        p.list(0, a);
        CHECK(!p.apply(ops) && p.taken() == 1 && rd32(s.p(15)) == real, "taken: counted, the real entry kept");
    }
}

}  // namespace

// ---- 13 ----
// keen::ecs::PlayerInput and the types under it as server f0d824be reflects them (tests/fixtures/player-storage/
// client-input-types.json; the crosshair spawn 0x40580 reads the component's +0x28 position, +0x40 orientation and
// +0x50 distance)
struct FakeFields final : Fields {
    struct F {
        int64_t off;
        std::string type;
        uint32_t size;
    };
    std::map<std::string, std::map<std::string, F>> types;
    std::map<std::string, uint32_t> sizes;
    std::map<std::string, int64_t> actions;
    FakeFields() {
        sizes = {{"keen::ecs::PlayerInput", 1472}, {"keen::ecs::ClientPlayerInputData", 952}, {"keen::ecs::ClientCamera", 64},
                 {"keen::WorldPosition", 24}, {"keen::Quaternion", 16}, {"keen::float32", 4}, {"keen::bool", 1}, {"keen::Time", 8}};
        types["keen::ecs::PlayerInput"] = {{"serverTime", {0, "keen::Time", 8}},
                                           {"fromClient", {8, "keen::ecs::ClientPlayerInputData", 952}},
                                           {"fromClientIsReadyForGameplay", {1464, "keen::bool", 1}}};
        types["keen::ecs::ClientPlayerInputData"] = {{"camera", {32, "keen::ecs::ClientCamera", 64}}};
        types["keen::ecs::ClientCamera"] = {{"position", {0, "keen::WorldPosition", 24}},
                                            {"orientation", {24, "keen::Quaternion", 16}},
                                            {"distance", {40, "keen::float32", 4}},
                                            {"fovY", {44, "keen::float32", 4}}};
    }
    bool field(std::string_view type, std::string_view name, int64_t* offset, std::string* field_type, uint32_t* field_size) override {
        auto t = types.find(std::string(type));
        if (t == types.end()) return false;
        auto f = t->second.find(std::string(name));
        if (f == t->second.end()) return false;
        *offset = f->second.off;
        *field_type = f->second.type;
        *field_size = f->second.size;
        return true;
    }
    bool enum_value(std::string_view type, std::string_view name, int64_t* value) override {
        if (type != "keen::ecs::PlayerInputType") return false;
        const auto a = actions.find(std::string(name));
        if (a == actions.end()) return false;
        *value = a->second;
        return true;
    }
    uint32_t size_of(std::string_view type) override {
        auto i = sizes.find(std::string(type));
        return i == sizes.end() ? 0 : i->second;
    }
};

void t_input_services() {
    KilnTypesApi types{};
    types.header.size = sizeof types;
    KilnWorldApi world{};
    world.header.size = sizeof world;
    CHECK(input_service_error(&types, &world), "a full-size empty types table cannot resolve input");
    types.type_by_name = [](KilnStr) -> const KilnType* { return nullptr; };
    types.type_info = [](const KilnType*, KilnTypeInfo*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    types.type_field = [](const KilnType*, uint32_t, KilnTypeField*) -> KilnResult { return KILN_ERR_NOT_FOUND; };
    CHECK(input_service_error(&types, &world), "a full-size empty world table cannot accept input");
    world.component_hash = [](KilnStr) -> uint32_t { return 1; };
    world.component = [](KilnEntity, uint32_t, uint32_t*) -> const void* { return nullptr; };
    CHECK(!input_service_error(&types, &world), "legacy camera input does not require enum reflection");
    world.header.size = offsetof(KilnWorldApi, component);
    CHECK(input_service_error(&types, &world), "a truncated world table cannot accept input");

    KilnApi api{};
    api.size = sizeof api;
    CHECK(!subscribe_drive(&api, 1, [](const KilnTickInfo*, void*) {}), "a missing Pre callback keeps drive off");
    api.subscribe_tick = [](KilnOwner, int32_t, KilnTickFn, void*, KilnHandle* out) -> KilnResult {
        *out = 123;
        return KILN_ERR_UNAVAILABLE;
    };
    CHECK(!subscribe_drive(&api, 1, [](const KilnTickInfo*, void*) {}), "a failed Pre subscription cannot enable drive");
    api.subscribe_tick = [](KilnOwner, int32_t phase, KilnTickFn, void*, KilnHandle* out) -> KilnResult {
        *out = 123;
        return phase == KILN_TICK_PRE ? KILN_OK : KILN_ERR_INVALID_ARGUMENT;
    };
    CHECK(subscribe_drive(&api, 1, [](const KilnTickInfo*, void*) {}) == 123, "an accepted Pre subscription enables drive");
}

void t_input() {
    t_input_services();
    FakeFields f;
    InputLayout L;
    std::string why;
    CHECK(resolve_input(f, &L, &why), "resolves: %s", why.c_str());
    CHECK(L.size == 1472 && L.camera_position == 0x28 && L.camera_orientation == 0x40 && L.camera_distance == 0x50 && L.ready == 1464,
          "the layout the crosshair spawn reads: size %u position %lld orientation %lld distance %lld ready %lld", L.size,
          (long long)L.camera_position, (long long)L.camera_orientation, (long long)L.camera_distance, (long long)L.ready);
    CHECK(L.valid(), "valid");

    // refusals, each with its reason
    {
        FakeFields g;
        g.types["keen::ecs::ClientCamera"].erase("orientation");
        InputLayout M;
        std::string w;
        CHECK(!resolve_input(g, &M, &w) && w.find("orientation") != std::string::npos, "a missing part: %s", w.c_str());
    }
    {
        FakeFields g;
        g.types["keen::ecs::ClientCamera"]["position"] = {0, "keen::float3", 12};
        InputLayout M;
        std::string w;
        CHECK(!resolve_input(g, &M, &w) && w.find("position") != std::string::npos, "a part of another type: %s", w.c_str());
    }
    {
        FakeFields g;
        g.types["keen::ecs::PlayerInput"]["fromClientIsReadyForGameplay"] = {1472, "keen::bool", 1};
        InputLayout M;
        std::string w;
        CHECK(!resolve_input(g, &M, &w), "a part past the component's end is refused (%s)", w.c_str());
    }
    {
        FakeFields g;
        g.sizes.erase("keen::ecs::PlayerInput");
        InputLayout M;
        std::string w;
        CHECK(!resolve_input(g, &M, &w) && w.find("PlayerInput") != std::string::npos, "no PlayerInput: %s", w.c_str());
    }
    CHECK(!InputLayout{}.valid(), "an unresolved layout is not valid");
    CHECK(!L.drive_valid(), "legacy layouts preserve camera and readiness without drive");
    // A current-build-shaped fake with the held enum intentionally moved to show the port uses reflection.
    auto& client = f.types["keen::ecs::ClientPlayerInputData"];
    client["movementStick"] = {696, "keen::float2", 8};
    client["digitalInput"] = {936, "keen::ecs::PlayerDigitalInput", 8};
    f.actions = {{"Jump", 12}, {"Sprint", 53}, {"Sneak", 60}, {"Glider", 29}};
    InputLayout movement;
    CHECK(resolve_input(f, &movement, &why) && movement.drive_valid(), "reflects drive: %s", why.c_str());
    CHECK(movement.stick == 704 && movement.digital == 944 && movement.held[0] == (uint64_t{1} << 12) &&
              movement.held[1] == (uint64_t{1} << 53) && movement.held[2] == (uint64_t{1} << 60) &&
              movement.held[3] == (uint64_t{1} << 29),
          "movement fields and enum values follow the build");
    {
        auto other = f;
        InputLayout bad;
        // The camera also contains fovY at +44 and fields we never write.
        other.types["keen::ecs::ClientPlayerInputData"]["digitalInput"].off = 32 + 44;
        CHECK(resolve_input(other, &bad, &why) && bad.valid() && !bad.drive_valid(),
              "drive cannot alias the rest of the camera, legacy input remains available");
        other = f;
        other.types["keen::ecs::ClientCamera"]["distance"].off = 64;
        CHECK(!resolve_input(other, &bad, &why), "a camera write cannot spill into the enclosing client input");
        other = f;
        other.types["keen::ecs::ClientCamera"]["orientation"].off = 23;
        CHECK(!resolve_input(other, &bad, &why), "overlapping camera writes are refused");
        other = f;
        other.types["keen::ecs::PlayerInput"]["fromClientIsReadyForGameplay"].off = 48;
        CHECK(!resolve_input(other, &bad, &why), "readiness cannot overwrite the camera");
    }
    auto unsupported = f;
    unsupported.actions["Sneak"] = 64;
    InputLayout unsupported_layout;
    CHECK(resolve_input(unsupported, &unsupported_layout, &why) && !unsupported_layout.drive_valid(),
          "out-of-range enum declines drive but leaves legacy input available");
    std::vector<uint8_t> player(1472, 0);
    ClientInput drive;
    drive.drive = true;
    drive.x = 0.5f;
    drive.y = -0.25f;
    drive.buttons = 5;
    uint64_t original = uint64_t{1} << 25;
    std::memcpy(player.data() + movement.digital, &original, sizeof original);
    CHECK(!write_input(player.data(), player.size(), L, drive), "drive refuses a missing layout");
    const auto before = player;
    for (int64_t field : {movement.camera_position, movement.camera_orientation, movement.camera_distance, movement.ready}) {
        auto overlap = movement;
        overlap.stick = field - 1;
        CHECK(!write_input(player.data(), player.size(), overlap, drive) && player == before && !overlap.drive_valid(),
              "a stick overlapping another client field cannot change any bytes");
        player = before;
        overlap = movement;
        overlap.digital = field - 1;
        CHECK(!write_input(player.data(), player.size(), overlap, drive) && player == before && !overlap.drive_valid(),
              "a button mask overlapping another client field cannot change any bytes");
        player = before;
    }
    CHECK(write_input(player.data(), player.size(), movement, drive), "write drive input");
    float stick[2];
    uint64_t actions;
    std::memcpy(stick, player.data() + movement.stick, sizeof stick);
    std::memcpy(&actions, player.data() + movement.digital, sizeof actions);
    CHECK(stick[0] == 0.5f && stick[1] == -0.25f, "move axes are local and signed");
    CHECK(actions == (original | movement.held[0] | movement.held[2]), "held bits preserve other inputs");
    drive.x = drive.y = 0.f;
    drive.buttons = 0;
    CHECK(write_input(player.data(), player.size(), movement, drive), "write neutral after release");
    std::memcpy(stick, player.data() + movement.stick, sizeof stick);
    std::memcpy(&actions, player.data() + movement.digital, sizeof actions);
    CHECK(stick[0] == 0.f && stick[1] == 0.f && actions == original, "release clears only owned inputs");
    movement.digital = movement.size - 7;
    CHECK(!movement.drive_valid(), "truncated digital input cannot be written");

    // writes: only the parts the input sets
    std::vector<uint8_t> pi(1472, 0xcc);
    ClientInput in;
    CHECK(!in.any() && !write_input(pi.data(), pi.size(), L, in), "nothing to write");
    in.ready = 1;
    CHECK(write_input(pi.data(), pi.size(), L, in), "ready");
    CHECK(pi[1464] == 1, "ready byte %u", pi[1464]);
    size_t other = 0;
    for (size_t i = 0; i < pi.size(); ++i) other += i != 1464 && pi[i] != 0xcc;
    CHECK(other == 0, "ready alone touches %zu other bytes", other);
    in.ready = -1;
    in.camera = true;
    in.position[0] = int64_t(3841) << 32 | 0x80000000;  // 3841.5 m
    in.position[1] = int64_t(837) << 32;
    in.position[2] = -(int64_t(12) << 32);
    in.orientation[0] = 0.f;
    in.orientation[1] = 0.70710677f;
    in.orientation[2] = 0.f;
    in.orientation[3] = 0.70710677f;
    in.distance = 2.5f;
    CHECK(write_input(pi.data(), pi.size(), L, in), "camera");
    int64_t pos[3];
    float q[4], d;
    std::memcpy(pos, pi.data() + 0x28, 24);
    std::memcpy(q, pi.data() + 0x40, 16);
    std::memcpy(&d, pi.data() + 0x50, 4);
    CHECK(pos[0] == in.position[0] && pos[1] == in.position[1] && pos[2] == in.position[2], "position");
    CHECK(q[1] == in.orientation[1] && q[3] == in.orientation[3] && q[0] == 0.f && q[2] == 0.f, "orientation");
    CHECK(d == 2.5f, "distance %f", d);
    CHECK(pi[1464] == 1, "the camera leaves the readiness as it was");
    CHECK(pi[0x27] == 0xcc && pi[0x54] == 0xcc && pi[0x56] == 0xcc, "nothing around the camera's parts (fovY stays the game's)");
    in.ready = 0;
    in.camera = false;
    CHECK(write_input(pi.data(), pi.size(), L, in) && pi[1464] == 0, "not ready again");
    std::memcpy(pos, pi.data() + 0x28, 24);
    CHECK(pos[0] == (int64_t(3841) << 32 | 0x80000000), "the camera stays as last said");
    in.ready = 1;
    CHECK(!write_input(pi.data(), 1000, L, in), "a component smaller than the layout is left alone");
    CHECK(!write_input(nullptr, 1472, L, in), "no component");
    CHECK(!write_input(pi.data(), pi.size(), InputLayout{}, in), "an unresolved layout");
}

// ---- 14 ----
void t_indices() {
    std::vector<bool> free17(17, false);
    SpentMachines spent;
    CHECK(pick_index(17, 1, free17, &spent) == 16, "the highest machine index: %d", pick_index(17, 1, free17, &spent));
    spent.add(16);
    spent.add(16);
    CHECK(spent.size() == 1 && spent.has(16) && !spent.has(15), "spent once");
    // lab p1: after 'Exp Alder' left machine 16, 'Exp Birch' on 16 stayed in state 1; 'Fresh Cedar' on 15 spawned
    CHECK(pick_index(17, 1, free17, &spent) == 15, "a left bot's index is not given again: %d", pick_index(17, 1, free17, &spent));
    auto busy = free17;
    busy[15] = true;  // a real client or a live bot
    CHECK(pick_index(17, 1, busy, &spent) == 14, "a busy index is skipped: %d", pick_index(17, 1, busy, &spent));
    CHECK(pick_index(17, 1, busy, nullptr) == 16, "without a spent set (player slots) only busy counts");
    for (uint32_t m = 1; m < 17; ++m) spent.add(m);
    CHECK(pick_index(17, 1, free17, &spent) == -1, "every index spent: none (restart the lab)");
    std::vector<bool> only0(17, true);
    only0[0] = false;
    CHECK(pick_index(17, 1, only0, nullptr) == -1, "machine 0 (the server's own) is never given");
    std::vector<bool> slots(16, false);
    slots[15] = true;
    CHECK(pick_index(16, 0, slots, nullptr) == 14, "player slots: the highest free one");
    CHECK(pick_index(16, 0, std::vector<bool>(3, false), nullptr) == -1, "a busy list shorter than the count is refused");
}

// ---- 15 ----
// gu-altarcrash (server 27054986): the voxel store's per-peer array holds 16 machine indices (0..15). The lab bot on
// machine 16 ended the server ~50 ms after the first stored chunk (a Flame Altar's base); on 15 the same spawn held.
void t_store_peers() {
    std::vector<bool> free17(17, false);
    const uint32_t fixed = machine_limit(17, StorePeers::Fixed, 16);
    CHECK(fixed == 16, "27054986: the store's 16 slots bound the bot's indices: %u", fixed);
    CHECK(pick_index(fixed, 1, free17, nullptr) == 15, "27054986: the first bot takes machine 15, never 16: %d",
          pick_index(fixed, 1, free17, nullptr));
    SpentMachines spent;
    spent.add(15);
    CHECK(pick_index(fixed, 1, free17, &spent) == 14, "27054986: the next bot after 15 was spent takes 14");
    const uint32_t grows = machine_limit(17, StorePeers::Growable, 0);
    CHECK(grows == 17, "26430253: the store's array grows, the session's 17 indices stay: %u", grows);
    CHECK(pick_index(grows, 1, free17, nullptr) == 16, "26430253: the first bot keeps machine 16 (unchanged)");
    CHECK(machine_limit(17, StorePeers::Fixed, 64) == 17, "room above the session's count changes nothing");
    CHECK(machine_limit(17, StorePeers::Fixed, 0) == 0, "a fixed array with no room: no index is safe");
    const uint32_t unknown = machine_limit(17, StorePeers::Unknown, 0);
    CHECK(unknown == 0, "an unknown shape: no index is known safe: %u", unknown);
    CHECK(pick_index(unknown, 1, free17, nullptr) == -1, "an unknown shape: the join is refused");
}

// ---- 16 ----
// The character upload in Save2 chunks: a body of 65535 bytes or less is the one message save_chunk makes; a bigger one
// goes in order, each chunk with the whole body's hash and total and its own offset and length.
void t_chunks() {
    const auto up = new_character_upload();
    const auto one = save_chunks(up);
    CHECK(one.size() == 1 && one[0] == save_chunk(up), "a small body: save_chunk's one message");
    std::vector<uint8_t> big(140000);
    for (size_t i = 0; i < big.size(); ++i) big[i] = uint8_t(i * 7);
    const auto many = save_chunks(big);
    CHECK(many.size() == 3, "140000 bytes: %zu chunks", many.size());
    std::vector<uint8_t> joined;
    for (size_t i = 0; i < many.size(); ++i) {
        const auto& c = many[i];
        CHECK(c.size() >= 15 && c[0] == 1, "chunk %zu type", i);
        if (c.size() < 15) continue;
        CHECK(rd32(&c[1]) == fnv1a32(big.data(), big.size()), "chunk %zu: the whole body's hash", i);
        CHECK(rd32(&c[5]) == big.size(), "chunk %zu: total", i);
        CHECK(rd32(&c[9]) == joined.size(), "chunk %zu: offset %u", i, rd32(&c[9]));
        CHECK(rd16(&c[13]) == c.size() - 15 && c.size() - 15 <= 0xffff, "chunk %zu: length", i);
        joined.insert(joined.end(), c.begin() + 15, c.end());
    }
    CHECK(joined == big, "the chunks are the body in order");
    CHECK(save_chunks({}).empty() && save_chunks(up, 0).empty() && save_chunks(up, 0x10000).empty(), "no body, no room: nothing");
    CHECK(save_chunks(big, 1000).size() == 140, "1000-byte chunks: 140");
}

// a keeping bot's whole join on a fake game: in game, `acks` frames, then a logout (or drop); the store sees it as
// labbot.cpp's join and step do (joined at the join, ended when it ends)
Bot keeping_join(FakeGame& g, KeptSaves& kept, bool drop, std::vector<uint8_t> upload = {}, uint32_t upload_version = 0) {
    Bot b = make_bot();
    b.keep = true;
    b.new_character = upload.empty();
    b.upload = std::move(upload);
    b.upload_version = upload_version;
    kept.joined(7, b.character, b.account, true);
    uint64_t step = 0;
    run(g, b, 200, in_game, &step);
    for (int i = 0; i < 120; ++i) {
        g.frame();
        b.step(g, ++step, g.L);
    }
    b.leave(drop);
    run(g, b, 400, ended, &step);
    kept.ended(7, b);
    return b;
}

// ---- 17 ----
// Saved rejoins (KILN_LABBOT_JOIN_KEEP_SAVES / SAVED_CHARACTER): what is kept, what a saved join uploads, and every
// refusal. The ordinary join is the new character it always was and never copies a save.
void t_kept_saves() {
    // the original path: a bot that keeps nothing never asks for a copy; its login and upload are a new character's
    {
        FakeGame g;
        Bot b = make_bot();
        uint64_t step = 0;
        run(g, b, 200, in_game, &step);
        for (int i = 0; i < 120; ++i) {
            g.frame();
            b.step(g, ++step, g.L);
        }
        b.leave(false);
        run(g, b, 400, ended, &step);
        int copies = 0;
        for (auto& c : g.calls) copies += c == "copy";
        CHECK(copies == 0 && !b.kept.ok, "a new character keeps nothing (%d copies)", copies);
        CHECK(g.login_new == 1 && g.uploaded == new_character_upload(), "a new character's login and upload (new %d)", g.login_new);
        KeptSaves kept;
        kept.joined(7, b.character, b.account, false);
        kept.ended(7, b);
        std::string why;
        CHECK(kept.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Missing && kept.size() == 0,
              "a join that keeps nothing leaves its character unknown: %s", why.c_str());
    }
    // missing: no keeping join of this character in this server session
    {
        KeptSaves kept;
        Bot b = make_bot();
        std::string why;
        CHECK(kept.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Missing && !why.empty(), "missing: %s", why.c_str());
    }
    // a keeping join, logged out: its final save (copied before the acknowledgement the game took) is kept
    FakeGame g1;
    KeptSaves kept;
    const Bot a = keeping_join(g1, kept, false);
    CHECK(a.phase == Phase::Left && a.final_acked && a.final_confirmed && a.kept.ok && a.kept.final,
          "the logout's final save is confirmed (%s, acked %d, kept %d)", a.reason.c_str(), a.final_acked, a.kept.ok);
    int copies = 0, acks = 0;
    for (auto& c : g1.calls) copies += c == "copy", acks += c.rfind("ack ", 0) == 0;
    CHECK(copies == acks && copies >= 3, "one copy before each acknowledgement (%d copies, %d acks)", copies, acks);
    std::vector<uint8_t> up;
    uint32_t version = 0;
    std::string why;
    CHECK(kept.find(7, a.character, a.account, &up, &version, &why) == Kept::Ok, "kept: %s", why.c_str());
    CHECK(version == a.kept.version && up == FakeGame::body_of(version, true), "the final save's version %u and bytes", version);
    // the saved rejoin: the same name and identity, a saved character's login, the kept bytes as its upload
    {
        FakeGame g;
        const Bot b = keeping_join(g, kept, false, up, version);
        CHECK(g.login_new == 0, "a saved character's login (new %d)", g.login_new);
        CHECK(g.uploaded == up && g.sav[15].handle == 0, "the upload is the kept character");
        CHECK(std::memcmp(g.login_char, a.character, 16) == 0 && g.login_name == a.name, "the same bot's identity");
        CHECK(b.reason.find("logged out") != std::string::npos, "it played and logged out: %s", b.reason.c_str());
        std::vector<uint8_t> up2;
        uint32_t v2 = 0;
        CHECK(kept.find(7, b.character, b.account, &up2, &v2, &why) == Kept::Ok && v2 == b.kept.version && up2 == FakeGame::body_of(v2, true),
              "the saved join's own final save replaces the kept one (%u)", v2);
        up = up2;
        version = v2;
    }
    {
        // in game, the reason names the kept save; the game took the section as a saved entity
        FakeGame g;
        Bot b = make_bot();
        b.keep = true;
        b.new_character = false;
        b.upload = up;
        b.upload_version = version;
        uint64_t step = 0;
        CHECK(run(g, b, 200, in_game, &step) > 0, "saved join in game: %s", b.reason.c_str());
        CHECK(g.sav[15].has_entity == 1 && b.reason == "in game (its kept character, save version " + std::to_string(version) + ")",
              "has entity %u, reason '%s'", g.sav[15].has_entity, b.reason.c_str());
    }
    // The game accepted a creator section instead or reused an old ready state. Neither proves an upload.
    for (int wrong = 0; wrong < 3; ++wrong) {
        FakeGame g;
        Bot b = make_bot();
        b.keep = true;
        b.new_character = false;
        if (wrong != 0) b.upload = up;
        b.upload_version = version;
        uint64_t step = 0;
        run(g, b, 20, [](const Bot& bot) { return bot.phase == Phase::LoggingIn || ended(bot); }, &step);
        if (wrong == 1) {
            g.sav[15].state = 2;
            g.sav[15].status = 0;
            g.sav[15].has_entity = 1;
        }
        if (wrong == 2) g.creator_instead = true;
        run(g, b, 30, ended, &step);
        CHECK(b.phase == Phase::Failed && !b.ready_sent, "saved join %d failed before ready: %s", wrong, b.reason.c_str());
    }
    {
        FakeGame g;
        Bot b = make_bot();
        b.keep = true;
        uint64_t step = 0;
        run(g, b, 200, in_game, &step);
        g.rec[15].peer = machine_handle(2);
        g.sav[15].state = 4;
        ++g.sav[15].version;
        b.step(g, ++step, g.L);
        CHECK(b.phase == Phase::Failed && !b.kept.ok, "the same slot on another machine cannot supply the save");
    }
    // a big kept character goes in several chunks; the game reassembles it
    {
        FakeGame g;
        g.body_extra = 100000;
        KeptSaves big;
        const Bot b = keeping_join(g, big, false);
        std::vector<uint8_t> bup;
        uint32_t bv = 0;
        CHECK(big.find(7, b.character, b.account, &bup, &bv, &why) == Kept::Ok && bup.size() > 0xffff, "a big save is kept (%zu)", bup.size());
        FakeGame h;
        Bot c = make_bot();
        c.keep = true;
        c.new_character = false;
        c.upload = bup;
        c.upload_version = bv;
        uint64_t step = 0;
        const int n = run(h, c, 200, in_game, &step);
        int uploads = 0;
        for (auto& x : h.calls) uploads += x == "upload";
        CHECK(n > 0 && h.uploaded == bup && uploads == 2, "in game after %d upload messages (%s)", uploads, c.reason.c_str());
        // ... and is refused before anything is sent when the server's upload buffer cannot hold it
        FakeGame s;
        s.upload_capacity = 0x10000;
        Bot d = make_bot();
        d.keep = true;
        d.new_character = false;
        d.upload = bup;
        step = 0;
        for (int i = 0; i < 40 && !ended(d); ++i) {
            s.frame();
            d.step(s, ++step, s.L);
        }
        bool sent = false;
        for (auto& x : s.calls) sent |= x == "upload";
        CHECK(d.phase == Phase::Failed && !sent && d.reason.find("does not fit") != std::string::npos, "too big: %s", d.reason.c_str());
    }
    // live: a keeping join that has not ended holds the character
    {
        KeptSaves k2 = kept;
        k2.joined(7, a.character, a.account, true);
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) == Kept::Incomplete && why.find("live") != std::string::npos,
              "live: %s", why.c_str());
    }
    // stale: a join that keeps nothing (a new character) played the character after its kept save
    {
        KeptSaves k2 = kept;
        k2.joined(7, a.character, a.account, false);
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) == Kept::Stale && why.find("new character") != std::string::npos,
              "stale: %s", why.c_str());
        Bot fresh = make_bot();
        k2.ended(7, fresh);  // the fresh join ending changes nothing
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) == Kept::Stale, "still stale after it ended");
    }
    // incomplete: a keeping join that dropped (no final save) replaces the earlier kept save
    {
        KeptSaves k2 = kept;
        FakeGame g;
        const Bot d = keeping_join(g, k2, true);
        CHECK(d.kept.ok && !d.final_acked && !d.final_confirmed, "the drop: saves kept, none final");
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) == Kept::Incomplete && why.find("no confirmed final save") != std::string::npos,
              "incomplete after a drop: %s", why.c_str());
    }
    // incomplete: a logout whose final save never goes out (the record never frees, the leave times out)
    {
        KeptSaves k2;
        FakeGame g;
        g.never_free = true;
        Bot b = make_bot();
        b.keep = true;
        k2.joined(7, b.character, b.account, true);
        uint64_t step = 0;
        run(g, b, 200, in_game, &step);
        for (int i = 0; i < 120; ++i) {
            g.frame();
            b.step(g, ++step, g.L);
        }
        b.leave(false);
        Limits lim;
        lim.leave = 120;
        for (int i = 0; i < 400 && !ended(b); ++i) {
            g.frame();
            if (g.sav[15].sending_final) g.sav[15].state = 2;  // the game never sends the final save
            b.step(g, ++step, g.L, lim);
        }
        k2.ended(7, b);
        CHECK(b.kept.ok && !b.final_acked, "periodic saves kept, no final one");
        CHECK(k2.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Incomplete && why.find("no confirmed final save") != std::string::npos,
              "no final save: %s", why.c_str());
    }
    {
        KeptSaves k2;
        FakeGame g;
        g.repeat_generation = true;
        const Bot b = keeping_join(g, k2, false);
        CHECK(b.final_acked && !b.final_confirmed && k2.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Refused,
              "a new wire version of the previous generation cannot confirm a final save");
    }
    {
        FakeGame g;
        g.cancel_upload = true;
        Bot b = make_bot();
        b.keep = true;
        b.new_character = false;
        b.upload = up;
        uint64_t step = 0;
        run(g, b, 150, ended, &step);
        CHECK(b.phase == Phase::Failed && !b.ready_sent, "a cancelled saved upload cannot enter the game");
    }
    for (int fault = 0; fault < 5; ++fault) {
        FakeGame g;
        KeptSaves k;
        g.final_rollback = fault == 0;
        g.periodic_copy_fails = g.repeat_generation = fault == 1;
        g.ignore_final_request = fault == 2;
        g.generation_unreadable = fault == 3;
        g.change_at_ack = fault == 4;
        const Bot b = keeping_join(g, k, false);
        CHECK(b.final_acked && !b.final_confirmed && k.find(7, b.character, b.account, nullptr, nullptr, &why) != Kept::Ok,
              "refuse an unconfirmed generation or logout (fault %d)", fault);
    }
    {
        FakeGame g;
        KeptSaves k;
        g.periodic_copy_fails = true;
        const Bot b = keeping_join(g, k, false);
        CHECK(b.final_confirmed && k.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Ok,
              "a fresh final publication can recover from a failed periodic copy");
    }
    // refused: the final save was acknowledged but this build copies nothing (or a copy of another version)
    {
        KeptSaves k2;
        FakeGame g;
        g.copy_fails = true;
        const Bot b = keeping_join(g, k2, false);
        CHECK(b.final_acked && !b.kept.ok && !b.keep_why.empty(), "acked, not copied: %s", b.keep_why.c_str());
        CHECK(k2.find(7, b.character, b.account, nullptr, nullptr, &why) == Kept::Refused && why.find("copies no saves") != std::string::npos,
              "refused: %s", why.c_str());
        KeptSaves k3;
        FakeGame h;
        h.copy_skew = 1;
        const Bot c = keeping_join(h, k3, false);
        CHECK(k3.find(7, c.character, c.account, nullptr, nullptr, &why) == Kept::Refused && why.find("version") != std::string::npos,
              "a copy of another version is refused: %s", why.c_str());
    }
    {
        KeptSaves k2 = kept;
        std::vector<uint8_t> foreign;
        CHECK(k2.find(8, a.character, a.account, &foreign, nullptr, &why) == Kept::Missing && foreign.empty(),
              "a different mod cannot resume the same name");
        k2.retire(7);
        CHECK(k2.size() == 0, "unloading the owning mod forgets the character");
        auto incomplete = a;
        incomplete.logged_out = false;
        k2.joined(7, a.character, a.account, true);
        k2.ended(7, incomplete);
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) != Kept::Ok, "an ack without logout does not qualify");
    }
    // another character's kept save is not this one's; clear() (the world stopped) leaves nothing
    {
        Bot other = make_bot();
        derive_character("Bot Birch", other.character);
        other.account = derive_account("Bot Birch");
        CHECK(kept.find(7, other.character, other.account, nullptr, nullptr, &why) == Kept::Missing, "another name: missing");
        CHECK(kept.find(7, a.character, a.account + 1, nullptr, nullptr, &why) == Kept::Missing, "another account: missing");
        KeptSaves k2 = kept;
        k2.clear();
        CHECK(k2.find(7, a.character, a.account, nullptr, nullptr, &why) == Kept::Missing && k2.size() == 0, "cleared: missing");
    }
    CHECK(std::string(kept_name(Kept::Ok)) == "ok" && std::string(kept_name(Kept::Incomplete)) == "incomplete" &&
              std::string(kept_name(Kept::Stale)) == "stale" && std::string(kept_name(Kept::Refused)) == "refused" &&
              std::string(kept_name(Kept::Missing)) == "missing",
          "names");
}

int main() {
    t_wire();
    t_login();
    t_identity();
    t_snapshot();
    t_join();
    t_acks();
    t_leave();
    t_drop();
    t_failures();
    t_leave_timeout();
    t_limits_are_time();
    t_logged_in();
    t_publisher();
    t_input();
    t_indices();
    t_store_peers();
    t_chunks();
    t_kept_saves();
    std::printf("labbot host: %d checks, %d failed\n", g_checks, g_failures);
    return g_failures ? 1 : 0;
}
