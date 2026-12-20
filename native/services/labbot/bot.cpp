// SPDX-License-Identifier: MIT
// kiln.labbot's portable part: bot.h. Engine facts: docs/re/labbot.md.
#include "bot.h"

#include <algorithm>
#include <cstdio>
#include <cstring>

namespace labbot {
namespace {

void put32(std::vector<uint8_t>& v, uint32_t x) {
    for (int i = 0; i < 4; ++i) v.push_back(uint8_t(x >> (8 * i)));
}
void put16(std::vector<uint8_t>& v, uint16_t x) {
    v.push_back(uint8_t(x));
    v.push_back(uint8_t(x >> 8));
}
uint32_t get32(const uint8_t* p) {
    uint32_t x;
    std::memcpy(&x, p, 4);
    return x;
}
void set32(uint8_t* p, uint32_t x) { std::memcpy(p, &x, 4); }
uint64_t get64(const uint8_t* p) {
    uint64_t x;
    std::memcpy(&x, p, 8);
    return x;
}
void set64(uint8_t* p, uint64_t x) { std::memcpy(p, &x, 8); }
std::string hex(uint32_t x) {
    char b[12];
    std::snprintf(b, sizeof b, "%x", x);
    return b;
}

uint64_t fnv1a64(std::string_view s, uint64_t h = 0xcbf29ce484222325ull) {
    for (unsigned char c : s) {
        h ^= c;
        h *= 0x100000001b3ull;
    }
    return h;
}

}  // namespace

// ---------------------------------------------------------------------------------------------- wire ----------------
uint32_t fnv1a32(const uint8_t* p, size_t n) {
    uint32_t h = 0x811c9dc5u;
    for (size_t i = 0; i < n; ++i) {
        h ^= p[i];
        h *= 0x1000193u;
    }
    return h;
}

std::vector<uint8_t> new_character_upload() {
    std::vector<uint8_t> v;
    v.push_back(0);  // not compressed
    v.push_back(1);  // a new character: no saved entity, the server spawns from the player template (0 = the section is one)
    put32(v, uint32_t(kCharacterBytes));  // the section a saved entity would fill: here the character creator's choices
    v.insert(v.end(), kCharacterBytes, 0);  // u8, 9 x u32, u8, all the defaults
    put32(v, 4);     // knowledge sub-stream size
    put32(v, 0);     // knowledge entries
    return v;
}

std::vector<uint8_t> save_chunk(const std::vector<uint8_t>& body) {
    if (body.size() > 0xffff) return {};
    std::vector<uint8_t> v;
    v.push_back(1);
    put32(v, fnv1a32(body.data(), body.size()));
    put32(v, uint32_t(body.size()));
    put32(v, 0);
    put16(v, uint16_t(body.size()));
    v.insert(v.end(), body.begin(), body.end());
    return v;
}

std::vector<std::vector<uint8_t>> save_chunks(const std::vector<uint8_t>& body, size_t most) {
    std::vector<std::vector<uint8_t>> out;
    if (body.empty() || most == 0 || most > 0xffff || body.size() > 0xffffffffu) return out;
    const uint32_t hash = fnv1a32(body.data(), body.size());
    for (size_t at = 0; at < body.size(); at += most) {
        const size_t n = body.size() - at < most ? body.size() - at : most;
        std::vector<uint8_t> v;
        v.reserve(15 + n);
        v.push_back(1);
        put32(v, hash);
        put32(v, uint32_t(body.size()));
        put32(v, uint32_t(at));
        put16(v, uint16_t(n));
        v.insert(v.end(), body.begin() + static_cast<std::ptrdiff_t>(at), body.begin() + static_cast<std::ptrdiff_t>(at + n));
        out.push_back(std::move(v));
    }
    return out;
}

std::vector<uint8_t> save_ack(uint32_t version) {
    std::vector<uint8_t> v{0, 4};
    put32(v, version);
    return v;
}

std::vector<uint8_t> save_final_request() { return {0, 2}; }

bool write_login(const LoginLayout& L, std::string_view name, const uint8_t character[16], bool is_new, uint8_t* out,
                 size_t cap) {
    const uint32_t fields[] = {L.type, L.name_len + 4, L.name + L.name_max, L.character_present + 1, L.character + 16,
                               L.toggle_present + 1, L.toggle + 8, L.version_present + 1, L.new_present + 1, L.is_new + 1};
    for (uint32_t end : fields)
        if (end > L.size) return false;
    if (!out || cap < L.size || name.empty() || name.size() > L.name_max) return false;
    std::memset(out, 0, L.size);
    out[L.type] = 0;
    set32(out + L.name_len, uint32_t(name.size()));
    std::memcpy(out + L.name, name.data(), name.size());
    out[L.character_present] = 1;
    std::memcpy(out + L.character, character, 16);
    out[L.toggle_present] = 1;  // inputToggleConfig 0: the game's default toggles
    out[L.version_present] = 0;
    out[L.new_present] = 1;
    out[L.is_new] = is_new ? 1 : 0;
    return true;
}

// ------------------------------------------------------------------------------------------ identity ----------------
bool valid_name(std::string_view name, std::string* why) {
    auto no = [&](const char* w) {
        if (why) *why = w;
        return false;
    };
    if (name.empty() || name.size() > 32) return no("a bot name is 1 to 32 characters");
    if (name.front() == ' ' || name.back() == ' ') return no("a bot name has no leading or trailing space");
    for (unsigned char c : name) {
        const bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == ' ' || c == '_' ||
                        c == '-' || c == '.';
        if (!ok) return no("a bot name uses letters, digits, space, '_', '-' and '.' only");
    }
    return true;
}

void derive_character(std::string_view name, uint8_t out[16]) {
    const uint64_t a = fnv1a64(name, fnv1a64("kiln.labbot character "));
    const uint64_t b = fnv1a64(name, fnv1a64("kiln.labbot character 2 "));
    for (int i = 0; i < 8; ++i) {
        out[i] = uint8_t(a >> (8 * i));
        out[8 + i] = uint8_t(b >> (8 * i));
    }
    out[6] = uint8_t((out[6] & 0x0f) | 0x50);  // version 5 (name-based)
    out[8] = uint8_t((out[8] & 0x3f) | 0x80);  // RFC 4122 variant
}

uint64_t derive_account(std::string_view name) {
    const uint64_t h = fnv1a64(name, fnv1a64("kiln.labbot account "));
    return h ? h : 1;
}

// ------------------------------------------------------------------------------- the session snapshot ----------------
bool SnapLayout::valid() const {
    if (!player_stride || !machine_stride || !player_count || !machine_count) return false;
    if (uint64_t(players) + uint64_t(player_stride) * player_count > size) return false;
    if (uint64_t(machines) + uint64_t(machine_stride) * machine_count > size) return false;
    const uint32_t pmax = p_account + 8 > p_group + 4 ? p_account + 8 : p_group + 4;
    if (pmax > player_stride || p_handle + 4 > player_stride || p_remote + 4 > player_stride || p_machine + 4 > player_stride)
        return false;
    if (m_players + 24 > machine_stride || m_handle + 4 > machine_stride || m_remote + 1 > machine_stride) return false;
    return true;
}

namespace {
uint8_t* pent(uint8_t* b, const SnapLayout& L, uint32_t s) { return b + L.players + s * L.player_stride; }
uint8_t* ment(uint8_t* b, const SnapLayout& L, uint32_t m) { return b + L.machines + m * L.machine_stride; }
const uint8_t* pent(const uint8_t* b, const SnapLayout& L, uint32_t s) { return b + L.players + s * L.player_stride; }
const uint8_t* ment(const uint8_t* b, const SnapLayout& L, uint32_t m) { return b + L.machines + m * L.machine_stride; }
}  // namespace

uint32_t player_in(const uint8_t* buf, const SnapLayout& L, uint32_t slot) {
    return slot < L.player_count ? get32(pent(buf, L, slot) + L.p_handle) : 0;
}
uint32_t machine_in(const uint8_t* buf, const SnapLayout& L, uint32_t index) {
    return index < L.machine_count ? get32(ment(buf, L, index) + L.m_handle) : 0;
}

Put put_entries(uint8_t* buf, const SnapLayout& L, const SnapEntry& e) {
    if (!buf || !L.valid() || e.slot >= L.player_count || e.machine_index >= L.machine_count || e.machine_index == 0 ||
        !e.machine || !e.player)
        return Put::Bad;
    uint8_t* p = pent(buf, L, e.slot);
    uint8_t* m = ment(buf, L, e.machine_index);
    const uint32_t ph = get32(p + L.p_handle), mh = get32(m + L.m_handle);
    if ((ph && ph != e.player) || (mh && mh != e.machine)) return Put::Taken;
    // the machine's player handles: room for one, in the array the game owns (never replaced: its next copy reuses it)
    uint8_t* arr = m + L.m_players;
    uint32_t* data = nullptr;
    std::memcpy(&data, arr, sizeof data);
    const uint64_t capacity = get64(arr + 16);
    if (!data || capacity < 1) return Put::NeedCapacity;
    set32(p + L.p_handle, e.player);
    set32(p + L.p_remote, e.machine);  // nonzero: a remote player (the host's own is 0)
    set32(p + L.p_machine, e.machine);
    set32(p + L.p_group, e.group);
    set64(p + L.p_account, e.account);
    set32(m + L.m_handle, e.machine);
    m[L.m_remote] = 1;
    data[0] = e.player;
    set64(arr + 8, 1);
    return Put::Ok;
}

bool has_entries(const uint8_t* buf, const SnapLayout& L, const SnapEntry& e) {
    if (!buf || !L.valid() || e.slot >= L.player_count || e.machine_index >= L.machine_count) return false;
    const uint8_t* p = pent(buf, L, e.slot);
    const uint8_t* m = ment(buf, L, e.machine_index);
    if (get32(p + L.p_handle) != e.player || get32(m + L.m_handle) != e.machine) return false;
    const uint8_t* arr = m + L.m_players;
    const uint32_t* data = nullptr;
    std::memcpy(&data, arr, sizeof data);
    const uint64_t n = get64(arr + 8);
    for (uint64_t i = 0; data && i < n && i < 16; ++i)
        if (data[i] == e.player) return true;
    return false;
}

bool clear_entries(uint8_t* buf, const SnapLayout& L, const SnapEntry& e) {
    if (!buf || !L.valid() || e.slot >= L.player_count || e.machine_index >= L.machine_count || !e.machine || !e.player)
        return false;
    bool any = false;
    uint8_t* p = pent(buf, L, e.slot);
    if (get32(p + L.p_handle) == e.player) {
        set32(p + L.p_handle, 0);
        set32(p + L.p_remote, 0);
        set32(p + L.p_machine, 0);
        set32(p + L.p_group, 0);
        set64(p + L.p_account, 0);
        any = true;
    }
    uint8_t* m = ment(buf, L, e.machine_index);
    if (get32(m + L.m_handle) == e.machine) {
        set32(m + L.m_handle, 0);
        m[L.m_remote] = 0;
        set64(m + L.m_players + 8, 0);  // the array the game owns stays; only its count goes
        any = true;
    }
    return any;
}

// ------------------------------------------------------------------------------------------ publisher ---------------
void Publisher::list(uint32_t index, const SnapEntry& e) {
    if (index >= kBots) return;
    listed_[index].on = true;
    listed_[index].e = e;
}

void Publisher::unlist(uint32_t index) {
    if (index >= kBots || !listed_[index].on) return;
    listed_[index].on = false;
    const SnapEntry& e = listed_[index].e;
    Pending* to = nullptr;
    for (Pending& p : pending_)  // the same entries are being cleared already: from the start again
        if (p.left && p.e.slot == e.slot && p.e.machine_index == e.machine_index && p.e.player == e.player && p.e.machine == e.machine) {
            to = &p;
            break;
        }
    for (Pending& p : pending_)  // else a free one
        if (!to && !p.left) to = &p;
    if (!to) {  // else (kPending bots left within kClears publishes) the one closest to done
        to = &pending_[0];
        for (Pending& p : pending_)
            if (p.left < to->left) to = &p;
    }
    to->e = e;
    to->left = kClears;
}

bool Publisher::idle() const {
    for (const Listed& l : listed_)
        if (l.on) return false;
    for (const Pending& p : pending_)
        if (p.left) return false;
    return true;
}

bool Publisher::apply(Ops& ops) {
    // the left bots' entries first: a bot listed in the same slot and machine meanwhile goes back in below
    for (Pending& p : pending_)
        if (p.left) {
            ops.clear(p.e);
            --p.left;
        }
    bool listed = false;
    for (const Listed& l : listed_) {
        if (!l.on) continue;
        Put r = ops.put(l.e);
        if (r == Put::NeedCapacity) r = ops.grow(l.e) ? ops.put(l.e) : Put::Bad;
        if (r == Put::Ok) listed = true;
        else if (r == Put::Taken) ++taken_;
        else ++faults_;
    }
    return listed;
}

// --------------------------------------------------------------------------------------------- client input ----------
bool InputLayout::valid() const {
    auto fits = [&](int64_t off, int64_t n) { return off >= 0 && off <= int64_t(size) - n; };
    auto separate = [](int64_t a, int64_t n, int64_t b, int64_t m) { return a + n <= b || b + m <= a; };
    return size > 0 && fits(camera_position, 24) && fits(camera_orientation, 16) && fits(camera_distance, 4) && fits(ready, 1) &&
           separate(camera_position, 24, camera_orientation, 16) && separate(camera_position, 24, camera_distance, 4) &&
           separate(camera_orientation, 16, camera_distance, 4) && separate(ready, 1, camera_position, 24) &&
           separate(ready, 1, camera_orientation, 16) && separate(ready, 1, camera_distance, 4);
}

bool InputLayout::drive_valid() const {
    if (!valid()) return false;
    const auto fits = [&](int64_t off) {
        if (off < 0 || off > int64_t(size) - 8) return false;
        const auto separate = [&](int64_t field, int64_t length) { return off + 8 <= field || field + length <= off; };
        return separate(camera_position, 24) && separate(camera_orientation, 16) &&
               separate(camera_distance, 4) && separate(ready, 1);
    };
    if (!fits(stick) || !fits(digital) || (stick + 8 > digital && digital + 8 > stick)) return false;
    uint64_t mask = 0;
    for (const auto bit : held) {
        if (!bit || (mask & bit)) return false;
        mask |= bit;
    }
    return true;
}

bool write_input(uint8_t* pi, size_t size, const InputLayout& L, const ClientInput& in) {
    if (!pi || !in.any() || !L.valid() || size < L.size || (in.drive && !L.drive_valid())) return false;
    if (in.camera) {
        std::memcpy(pi + L.camera_position, in.position, 24);
        std::memcpy(pi + L.camera_orientation, in.orientation, 16);
        std::memcpy(pi + L.camera_distance, &in.distance, 4);
    }
    if (in.ready >= 0) pi[L.ready] = in.ready ? 1 : 0;
    if (in.drive) {
        const float stick[] = {in.x, in.y};
        uint64_t bits = 0;
        std::memcpy(&bits, pi + L.digital, sizeof bits);
        for (size_t i = 0; i < L.held.size(); ++i) {
            bits &= ~L.held[i];
            if (in.buttons & (1u << i)) bits |= L.held[i];
        }
        std::memcpy(pi + L.stick, stick, sizeof stick);
        std::memcpy(pi + L.digital, &bits, sizeof bits);
    }
    return true;
}

bool resolve_input(Fields& f, InputLayout* out, std::string* why) {
    auto fail = [&](std::string w) {
        if (why) *why = std::move(w);
        return false;
    };
    const char* kInput = "keen::ecs::PlayerInput";
    InputLayout L;
    L.size = f.size_of(kInput);
    if (!L.size) return fail("no keen::ecs::PlayerInput in the game's reflection");
    // one field of `type`, of the type and size expected
    auto part = [&](std::string_view type, std::string_view name, std::string_view want, uint32_t want_size, int64_t* off,
                    std::string* got_type) {
        std::string t;
        uint32_t n = 0;
        if (!f.field(type, name, off, &t, &n)) return fail(std::string(type) + " has no " + std::string(name));
        if ((!want.empty() && t != want) || (want_size && n != want_size))
            return fail(std::string(type) + "." + std::string(name) + " is " + t + " (" + std::to_string(n) + " bytes), not " +
                        std::string(want) + " (" + std::to_string(want_size) + ")");
        const auto parent = f.size_of(type);
        if (!n || n > parent || *off < 0 || *off > parent - n || (got_type && n != f.size_of(t)))
            return fail(std::string(type) + "." + std::string(name) + " has an invalid extent");
        if (got_type) *got_type = t;
        return true;
    };
    int64_t from = 0, cam = 0, off = 0;
    std::string from_type, cam_type;
    if (!part(kInput, "fromClient", "", 0, &from, &from_type) || !part(from_type, "camera", "", 0, &cam, &cam_type)) return false;
    if (!part(cam_type, "position", "keen::WorldPosition", 24, &off, nullptr)) return false;
    L.camera_position = from + cam + off;
    if (!part(cam_type, "orientation", "keen::Quaternion", 16, &off, nullptr)) return false;
    L.camera_orientation = from + cam + off;
    if (!part(cam_type, "distance", "", 4, &off, nullptr)) return false;
    L.camera_distance = from + cam + off;
    if (!part(kInput, "fromClientIsReadyForGameplay", "", 1, &L.ready, nullptr)) return false;
    const auto from_size = f.size_of(from_type);
    const auto cam_size = f.size_of(cam_type);
    if (!L.valid() || (L.ready >= from && L.ready < from + from_size))
        return fail("PlayerInput's client parts overlap or do not fit its " + std::to_string(L.size) + " bytes");
    // Legacy camera/readiness are independently useful when a build lacks drive fields.
    const auto drive_part = [&](std::string_view name, std::string_view expected, int64_t* target) {
        int64_t offset;
        std::string type;
        uint32_t size;
        // Protect the whole camera, including untouched fields such as fovY.
        if (!f.field(from_type, name, &offset, &type, &size) || type != expected || size != 8 || from_size < size ||
            offset < 0 || offset > from_size - size || (offset < cam + cam_size && offset + size > cam))
            return;
        *target = from + offset;
    };
    drive_part("movementStick", "keen::float2", &L.stick);
    drive_part("digitalInput", "keen::ecs::PlayerDigitalInput", &L.digital);
    constexpr std::string_view actions[] = {"Jump", "Sprint", "Sneak", "Glider"};
    for (size_t i = 0; i < L.held.size(); ++i) {
        int64_t bit;
        if (f.enum_value("keen::ecs::PlayerInputType", actions[i], &bit) && bit >= 0 && bit < 64)
            L.held[i] = uint64_t{1} << bit;
    }
    *out = L;
    return true;
}

// ----------------------------------------------------------------------------------------- machine indices ----------
void SpentMachines::add(uint32_t index) {
    if (!has(index)) list_.push_back(index);
}

bool SpentMachines::has(uint32_t index) const {
    for (uint32_t i : list_)
        if (i == index) return true;
    return false;
}

int pick_index(uint32_t count, uint32_t lowest, const std::vector<bool>& busy, const SpentMachines* spent) {
    if (busy.size() < count) return -1;
    for (uint32_t i = count; i-- > lowest;)
        if (!busy[i] && !(spent && spent->has(i))) return static_cast<int>(i);
    return -1;
}

uint32_t machine_limit(uint32_t machine_count, StorePeers shape, uint32_t slots) {
    switch (shape) {
        case StorePeers::Growable: return machine_count;
        case StorePeers::Fixed: return slots < machine_count ? slots : machine_count;
        case StorePeers::Unknown: break;
    }
    return 0;
}

// ---------------------------------------------------------------------------------- join and leave ----------------
const char* phase_name(Phase p) {
    switch (p) {
        case Phase::Free: return "free";
        case Phase::Connecting: return "connecting";
        case Phase::LoggingIn: return "logging in";
        case Phase::Loading: return "loading";
        case Phase::Spawning: return "spawning";
        case Phase::InGame: return "in game";
        case Phase::Leaving: return "leaving";
        case Phase::Left: return "left";
        case Phase::Failed: return "failed";
    }
    return "?";
}

void Bot::go(Phase p, uint64_t now, std::string why) {
    phase = p;
    phase_since = now;
    if (!why.empty()) reason = std::move(why);
}

void Bot::leave(bool drop_now) {
    leave_requested = true;
    drop = drop || drop_now;
}

void Bot::ack_saves(Engine& g) {
    const SaveView s = g.save(entry.slot, keep);
    if (!s.readable || s.handle != entry.player || s.state != kSaveWaitAck || s.version == acked) return;
    // a keeping bot copies the save before it acknowledges it, as a client writes its file before it answers
    SaveCopy copy;
    if (keep) copy = g.save_copy(*this);
    bool fin = false;
    if (!g.save_receive(entry.player, save_ack(s.version), &fin)) return;
    acked = s.version;
    ++saves_acked;
    if (!keep) return;
    // the game took the acknowledgement of a final save (Save2 state 5, "final ack received")
    const SaveView after = g.save(entry.slot, true);
    final_acked = after.readable && after.handle == entry.player && after.state == kSaveFinalAcked && after.version == s.version;
    final_confirmed = false;
    if (!copy.ok || copy.version != s.version) {
        keep_why = !copy.ok ? copy.why
                            : "the copy was of save version " + std::to_string(copy.version) + ", the acknowledgement of version " +
                                  std::to_string(s.version);
        kept = SaveCopy{};
        return;
    }
    // Save2 may send another version of an old publication. The last successful copy alone cannot
    // establish freshness after a missed copy. Compare with the slot at logout and across the ack.
    if (copy.final && (!logout_start.readable || logout_start.handle != entry.player || !logout_start.generation_read ||
                       !s.generation_read || !after.generation_read || s.generation != copy.generation ||
                       after.generation != copy.generation || copy.generation <= logout_start.generation ||
                       (kept.ok && copy.generation <= kept.generation))) {
        keep_why = "the final save generation did not advance at logout or changed during acknowledgement";
        kept = SaveCopy{};
        return;
    }
    keep_why.clear();
    kept = std::move(copy);
    final_confirmed = final_sent && phase == Phase::Leaving && kept.final && final_acked && !kept.upload.empty();
}

void Bot::step(Engine& g, uint64_t now, const LoginLayout& L, const Limits& lim) {
    if (phase == Phase::Free || phase == Phase::Left || phase == Phase::Failed) return;
    if (!joined) joined = now;
    if (!phase_since) phase_since = now;
    const uint64_t in_phase = now - phase_since;
    // a leave before the bot is in game, or a drop: the published state stops listing it; the game resets the record
    if (leave_requested && (drop || phase < Phase::InGame)) {
        go(Phase::Left, now, phase < Phase::InGame ? std::string("dropped before it was in game (") + phase_name(phase) + ")"
                                                   : "dropped (as a lost connection)");
        return;
    }
    RecordView r = phase >= Phase::LoggingIn ? g.record(entry.slot) : RecordView{};
    if (phase >= Phase::LoggingIn) {
        if (!r.readable) return fail(now, "the bot's player record cannot be read");
        record_state = r.state;
        permissions = r.permissions;
        entity = r.entity;
        if (r.handle != entry.player) {
            if (phase == Phase::InGame) return go(Phase::Left, now, "the game removed the bot (its record was freed)");
            if (phase == Phase::Leaving) {
                logged_out = r.handle == 0;
                return go(Phase::Left, now, "logged out (the game removed the record)");
            }
            return fail(now, "the bot's player record was reset or taken by another connection");
        }
        if (keep && r.peer != entry.machine) return fail(now, "the bot's player record belongs to another machine");
    }
    switch (phase) {
        case Phase::Connecting: {
            if (!g.in_snapshot(entry)) {
                if (in_phase > lim.connect) fail(now, "the session's published state never listed the bot (the publish hook did not run)");
                return;
            }
            std::vector<uint8_t> m(L.size);
            if (!write_login(L, name, character, new_character, m.data(), m.size())) return fail(now, "the login message does not fit");
            if (!g.add_player(entry.machine, m.data())) return fail(now, "the game's AddPlayer faulted");
            const RecordView a = g.record(entry.slot);
            if (!a.readable || a.handle != entry.player)
                return fail(now, "the game refused the login: no record was made (server full, shutting down, or the "
                                 "machine was not listed)");
            logged_in = true;  // the record names the bot's character
            if (a.state == kRecFailed) return fail(now, "the game refused the login (record state 6: version or slot)");
            record_state = a.state;
            return go(Phase::LoggingIn, now);
        }
        case Phase::LoggingIn: {
            if (r.state == kRecFailed) return fail(now, "the game refused the login (record state 6)");
            // Save2 drops an upload for a player it has not taken yet (its slot has no handle): wait until it waits for ours
            const SaveView ready = g.save(entry.slot);
            const bool waits = ready.readable && ready.handle == entry.player && ready.state == kSaveWaitUpload;
            if (!upload_sent && waits) {
                // a new character's creator choices, or (a saved rejoin) the character this name's keeping join kept
                if (!new_character && (!keep || upload.empty()))
                    return fail(now, "the saved login has no kept character to upload");
                const std::vector<uint8_t> body = new_character ? new_character_upload() : upload;
                const SaveView& cap = ready;
                if (cap.upload_capacity && body.size() > cap.upload_capacity)
                    return fail(now, "the character upload (" + std::to_string(body.size()) + " bytes) does not fit the server's upload buffer (" +
                                         std::to_string(cap.upload_capacity) + " bytes)");
                const auto chunks = save_chunks(body);
                if (chunks.empty()) return fail(now, "the character upload cannot be sent (" + std::to_string(body.size()) + " bytes)");
                for (const auto& chunk : chunks) {
                    bool fin = false;
                    if (!g.save_receive(entry.player, chunk, &fin))
                        return fail(now, "the game's save receive faulted on the character upload");
                }
                upload_sent = true;
            }
            const SaveView s = g.save(entry.slot);
            if (s.readable && s.handle == entry.player && s.state != kSaveWaitUpload) {
                if (s.status != 0)
                    return fail(now, "the game refused the character upload (save status " + std::to_string(s.status) + ")");
                if (keep && (!upload_sent || s.state != kSaveIdle || s.has_entity != (new_character ? 0 : 1)))
                    return fail(now, "Save2 did not take this bot's requested character upload");
                return go(Phase::Loading, now);
            }
            if (in_phase > lim.login)
                fail(now, !upload_sent ? "Save2 never took the bot's player (save slot handle 0x" + hex(s.handle) + ", state " + std::to_string(s.state) + ")"
                                       : "the character upload was never taken (save state " + std::to_string(s.state) + ")");
            return;
        }
        case Phase::Loading: {
            if (r.state == kRecFailed) return fail(now, "the game found no spawn position, or could not load the character (record state 6)");
            if (r.state == kRecLoaded || r.state == kRecInGame) {
                if (!ready_sent) {
                    if (!g.machine_login(entry.machine, kSystemsReady) || !g.machine_login(entry.machine, kGameplayReady))
                        return fail(now, "the game's machine login faulted");
                    ready_sent = true;
                }
                if (r.state == kRecInGame) return go(Phase::Spawning, now);
            }
            if (in_phase > lim.load)
                fail(now, "the record stayed in state " + std::to_string(r.state) + (ready_sent ? " after Gameplay Ready" : " (the spawn position search did not end)"));
            return;
        }
        case Phase::Spawning: {
            ack_saves(g);
            if (r.state == kRecFailed) return fail(now, "the game could not spawn the player entity (record state 6)");
            if (r.state == kRecInGame && r.entity) {
                in_game = now;
                return go(Phase::InGame, now, upload.empty() ? std::string("in game")
                                                             : "in game (its kept character, save version " + std::to_string(upload_version) + ")");
            }
            if (in_phase > lim.spawn) fail(now, "the record is in game but no player entity appeared");
            return;
        }
        case Phase::InGame: {
            ack_saves(g);
            if (r.state != kRecInGame) return go(Phase::Left, now, "the game removed the bot (record state " + std::to_string(r.state) + ")");
            if (!leave_requested) return;
            if (keep) logout_start = g.save(entry.slot, true);
            bool fin = false;
            if (!g.save_receive(entry.player, save_final_request(), &fin)) return go(Phase::Left, now, "the save receive faulted on the logout; dropped");
            final_sent = fin;
            if (fin && !g.end_game(entry.slot)) return go(Phase::Left, now, "ending the record's game faulted; dropped");
            return go(Phase::Leaving, now);
        }
        case Phase::Leaving: {
            ack_saves(g);
            if (in_phase > lim.leave) go(Phase::Left, now, "the logout did not finish (record state " + std::to_string(r.state) + "); dropped");
            return;
        }
        default: return;
    }
}

// ------------------------------------------------------------------------------------- kept saves (lab only) ----------
const char* kept_name(Kept k) {
    switch (k) {
        case Kept::Ok: return "ok";
        case Kept::Missing: return "missing";
        case Kept::Incomplete: return "incomplete";
        case Kept::Stale: return "stale";
        case Kept::Refused: return "refused";
    }
    return "?";
}

KeptSaves::Entry* KeptSaves::at(const uint8_t character[16], uint64_t account) {
    for (Entry& e : list_)
        if (e.account == account && std::memcmp(e.character, character, 16) == 0) return &e;
    return nullptr;
}
const KeptSaves::Entry* KeptSaves::at(const uint8_t character[16], uint64_t account) const {
    for (const Entry& e : list_)
        if (e.account == account && std::memcmp(e.character, character, 16) == 0) return &e;
    return nullptr;
}

void KeptSaves::joined(uint64_t owner, const uint8_t character[16], uint64_t account, bool keeps) {
    Entry* e = at(character, account);
    if (!e) {
        if (!keeps) return;  // never kept: stays missing
        list_.emplace_back();
        e = &list_.back();
        std::memcpy(e->character, character, 16);
        e->account = account;
    }
    // what was kept before is this join's now (a saved join copied it into its bot); this join decides what is next
    e->owner = owner;
    e->upload = {};
    e->version = 0;
    if (keeps) {
        e->live = true;
        e->state = Kept::Incomplete;
        e->why = "a keeping join of this character is still live";
    } else {
        e->live = false;
        e->state = Kept::Stale;
        e->why = "a join that kept nothing (a new character) played this character after its last kept save";
    }
}

void KeptSaves::ended(uint64_t owner, const Bot& b) {
    if (!b.keep) return;
    Entry* e = at(b.character, b.account);
    if (!e || !e->live || e->owner != owner) return;  // another join took the character over meanwhile: that one decides
    e->live = false;
    if (b.phase == Phase::Left && b.logged_out && !b.drop && b.kept.ok && b.final_confirmed) {
        e->state = Kept::Ok;
        e->upload = b.kept.upload;
        e->version = b.kept.version;
        e->why.clear();
    } else if (b.final_acked) {
        e->state = Kept::Refused;
        e->why = "its final save was acknowledged but could not be kept: " + (b.keep_why.empty() ? std::string("no copy") : b.keep_why);
    } else {
        e->state = Kept::Incomplete;
        e->why = b.kept.ok ? "its last kept save (version " + std::to_string(b.kept.version) + ") is no confirmed final save (" + b.reason + ")"
                 : b.keep_why.empty() ? "it acknowledged no save (" + b.reason + ")"
                                      : "no final save, and its last save could not be kept: " + b.keep_why + " (" + b.reason + ")";
    }
}

void KeptSaves::retire(uint64_t owner) {
    std::erase_if(list_, [owner](const Entry& e) { return e.owner == owner; });
}

Kept KeptSaves::find(uint64_t owner, const uint8_t character[16], uint64_t account, std::vector<uint8_t>* upload, uint32_t* version,
                     std::string* why) const {
    const Entry* e = at(character, account);
    if (!e || e->owner != owner) {
        if (why) *why = "no keeping join of this character in this server session";
        return Kept::Missing;
    }
    if (e->state != Kept::Ok) {
        if (why) *why = e->why;
        return e->state;
    }
    if (upload) *upload = e->upload;
    if (version) *version = e->version;
    if (why) why->clear();
    return Kept::Ok;
}

}  // namespace labbot
