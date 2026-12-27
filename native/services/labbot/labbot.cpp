// SPDX-License-Identifier: MIT
// kiln.labbot: bot players on dedicated LAB servers (native/core/abi/services/kiln_labbot.h). The portable part (the
// wire bytes, the published entries, join and leave step by step) is bot.cpp; this file runs it on the game.
//
//  - SessionPublish (labbot/SessionPublish, the session thread): the session makes a filled back buffer current here.
//    Before the game's own code runs, each live bot's machine and player entries go into that buffer (put_entries,
//    growing the machine's player list through the game's own ArrayReserve when it has no room), and each left bot's
//    entries come out of it (clear_entries). Every reader of the session's state (SyncSockets, the GameServer's player
//    update, AddPlayer's machine and player info) then sees the bot as a connected remote machine with one player.
//  - ServerReceive (net/ServerReceive, the GameServer thread, which is the tick thread on a dedicated server): after
//    the game's own receive step, each bot takes one step (Bot::step) on this GameServer: it calls what a client's
//    messages reach there (AddPlayer for the Login, Save2Receive for the character upload, save acks and the final
//    request, MachineLogin for SystemsReady and GameplayReady). MachineLogin is called at the game's address, so
//    kiln.net's gate sees the bot's Gameplay Ready as any client's.
//  - Lab servers only: kiln.json's policy "any" and kiln.net's lab transport (labPort), as kiln.repl's loopback harness.
//    No Steam account, ticket or password is used: the session never authenticated the bot because it never saw it.
// Engine facts and addresses: docs/re/labbot.md.
#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <mutex>
#include <string>
#include <vector>

#include "../../core/src/player_input_bits.h"
#include "../characters/server_wire.h"  // the Save2 slot layout and the save -> upload conversion (saved rejoins)
#include "bot.h"
#include "input_services.h"
#include "game_functions/characters.g.h"
#include "game_functions/labbot.g.h"
#include "game_functions/net.g.h"
#include "game_functions/saves.g.h"
#include "kiln_api.h"
#include "nlohmann/json.hpp"
#include "services/kiln_caps.h"
#include "services/kiln_hooks.h"
#include "services/kiln_labbot.h"
#include "services/kiln_net.h"
#include "services/kiln_types.h"
#include "services/kiln_world.h"

namespace {

namespace gf = kiln::gate::functions;

constexpr uint8_t kKickBanRight = 1;  // kiln_chat.h KILN_CHAT_PERM_KICK_BAN: the user group's canKickBan

using labbot::Bot;
using labbot::Phase;
using labbot::SnapEntry;

const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
const KilnCapsApi* g_caps = nullptr;

void logf(int level, const char* fmt, ...) {
    char buf[1024];
    va_list ap;
    va_start(ap, fmt);
    const int n = std::vsnprintf(buf, sizeof(buf), fmt, ap);
    va_end(ap);
    if (n <= 0) return;
    g_api->log(g_owner, level, KilnStr{buf, static_cast<size_t>(std::min(n, static_cast<int>(sizeof(buf) - 1)))});
}

KilnStr kstr(const char* s) { return KilnStr{s, std::strlen(s)}; }

// ------------------------------------------------------------------------------------------- what it resolved ------
struct Layout {
    int64_t session_current = -1, session_buffers = -1, session_stride = -1;
    int64_t gs_sockets = -1, sockets_machines = -1, machine_stride = -1;
    int64_t gs_session = -1, gs_machines = -1, gs_records = -1, rec_stride = -1, rec_state = -1, rec_peer = -1,
            rec_entity = -1, rec_perms = -1;
    int64_t gs_save2 = -1, save2_slots = -1, save_handle = -1, save_state = -1, save_status = -1, save_has_entity = -1,
            save_version = -1, save_upload = -1;
    int64_t gs_groups = -1, gs_groups_count = -1, group_stride = -1;
} Ly;
labbot::SnapLayout g_snap;
labbot::LoginLayout g_login;
// The voxel store's per-peer array on this build (bot.h StorePeers): which machine indices a bot can hold at all.
labbot::StorePeers g_store_shape = labbot::StorePeers::Unknown;
uint32_t g_store_slots = 0;

// Saved rejoins (KILN_LABBOT_JOIN_KEEP_SAVES / SAVED_CHARACTER): server characters' Save2 slot projection and character
// conversion (native/services/characters/server_wire.h), used only under the same gate that file requires (a verified
// dedicated build with characters.server and qualified/characters.server, and the labbot/save.* captures equal to its
// offsets). An ordinary join never reads any of it. What bots keep stays in this process's memory (g_kept).
bool g_saves_ok = false;
std::string g_saves_why = "not resolved";
labbot::KeptSaves g_kept;  // under g_mu
bool g_keep_characters = false;  // kiln/config/labbot.json keepCharacters: a lab's ordinary joins keep their saves too

bool g_resolved = false;
bool g_policy_any = false;
uint32_t g_lab_port = 0;
bool g_allowed = false;
std::string g_why_off = "not started";

struct LabbotSubs {
    gf::Subscription publish;
    gf::Subscription receive;
    gf::Subscription capture;
};
LabbotSubs& subs() {
    static auto* s = new LabbotSubs;
    return *s;
}

// ------------------------------------------------------------------------------------ guarded game access ----------
bool valid_ptr(uintptr_t p) { return p >= 0x10000 && p < 0x00007FFFFFFFFFFFull; }

bool read_mem(uintptr_t address, void* out, size_t n) {
    if (!valid_ptr(address) || address > UINTPTR_MAX - n) return false;
    __try {
        std::memcpy(out, reinterpret_cast<const void*>(address), n);
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}
template <class T>
T rd(uintptr_t a, T fallback = T{}) {
    T v{};
    return read_mem(a, &v, sizeof v) ? v : fallback;
}
bool write_u8(uintptr_t address, uint8_t v) {
    if (!valid_ptr(address)) return false;
    __try {
        *reinterpret_cast<volatile uint8_t*>(address) = v;
        return true;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// The game's bounded one-shot entity decoder through its typed gate binding (characters.decodeEntity), as
// server_wire.h's Snapshot::upload takes it. The gate checks the characters.server capability and the server tick
// thread and runs the call under its own fault guard; anything but a clean call is 0 = nothing decoded.
size_t decode_entity(void* dst, size_t capacity, const void* src, size_t n) {
    const auto r = gf::characters::decodeEntity::call(g_owner, dst, capacity, src, n);
    return r.ok() ? static_cast<size_t>(r.value) : 0;
}

// Keep a fault during the span reads inside the same guard as the other lab bot reads.
bool copy_saved(const server_characters::Replication& r, server_characters::Snapshot* s) {
    __try {
        return s->copy(r);
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return false;
    }
}

// Use the character service's own qualification and transport state. Never copy a server profile.
const KilnCharactersApi* traveller_service() {
    const auto* api = static_cast<const KilnCharactersApi*>(g_api->service(kstr(KILN_CHARACTERS_SERVICE), KILN_CHARACTERS_VERSION));
    KilnStr reason{};
    uint32_t enabled = 0;
    if (!api || api->header.size < offsetof(KilnCharactersApi, availability) + sizeof(api->availability) ||
        !api->availability || !api->by_handle || api->availability(&reason, &enabled) != KILN_OK || enabled)
        return nullptr;
    return api;
}

struct View {
    const uint8_t* data;
    uint64_t size;
};
// put_entries / clear_entries on a game buffer, under a guard. -1 = fault.
int guarded_put(uint8_t* buf, const SnapEntry& e) {
    __try {
        return static_cast<int>(labbot::put_entries(buf, g_snap, e));
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
int guarded_clear(uint8_t* buf, const SnapEntry& e) {
    __try {
        return labbot::clear_entries(buf, g_snap, e) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}
int guarded_has(const uint8_t* buf, const SnapEntry& e) {
    __try {
        return labbot::has_entries(buf, g_snap, e) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

uintptr_t session_of(uintptr_t gs) { return gs ? rd<uintptr_t>(gs + static_cast<uintptr_t>(Ly.gs_session)) : 0; }
// The session's current published buffer (a reader's view; the session thread may publish the next one meanwhile).
uintptr_t current_buffer(uintptr_t session) {
    if (!valid_ptr(session)) return 0;
    const uint32_t i = rd<uint32_t>(session + static_cast<uintptr_t>(Ly.session_current), 0xffffffffu);
    if (i > 1) return 0;
    return session + static_cast<uintptr_t>(Ly.session_buffers) + static_cast<uintptr_t>(Ly.session_stride) * i;
}
uintptr_t record_addr(uintptr_t gs, uint32_t slot) {
    return gs + static_cast<uintptr_t>(Ly.gs_records) + static_cast<uintptr_t>(Ly.rec_stride) * slot;
}
uint32_t machine_slot_peer(uintptr_t gs, uint32_t index) {
    return rd<uint32_t>(gs + static_cast<uintptr_t>(Ly.gs_machines) + static_cast<uintptr_t>(index) * 8);
}

// ------------------------------------------------------------------------------- the published entries --------------
// Read by the session thread in SessionPublish; written on the GameServer thread. One small lock: the hook holds it for
// a few memory writes (labbot::Publisher: the left bots' clears, then the live bots' entries).
std::mutex g_pub_mu;
labbot::Publisher g_pub;
std::atomic<bool> g_pub_active{false};  // !g_pub.idle(): the hook touches the buffer
std::atomic<uint64_t> g_publishes{0};    // publishes the bots were in
std::atomic<uint64_t> g_publish_calls{0};

// The back buffer of one publish, each write under a fault guard.
struct BufferOps final : labbot::Publisher::Ops {
    uint8_t* buf = nullptr;
    labbot::Put put(const SnapEntry& e) override {
        const int r = guarded_put(buf, e);
        return r < 0 ? labbot::Put::Bad : static_cast<labbot::Put>(r);
    }
    bool grow(const SnapEntry& e) override {
        const uintptr_t arr = reinterpret_cast<uintptr_t>(buf) + g_snap.machines +
                              static_cast<uintptr_t>(g_snap.machine_stride) * e.machine_index + g_snap.m_players;
        const auto r = gf::labbot::arrayReserve::call(g_owner, reinterpret_cast<void*>(arr), 1, 0);
        return r.ok() && r.value != 0;
    }
    bool clear(const SnapEntry& e) override { return guarded_clear(buf, e) > 0; }
};

void on_publish_before(gf::labbot::sessionPublish::BeforeEvent& ev) {
    auto* buffer = static_cast<uint8_t*>(ev.buffer);
    g_publish_calls.fetch_add(1, std::memory_order_relaxed);
    if (buffer && g_pub_active.load(std::memory_order_acquire)) {
        std::lock_guard<std::mutex> lk(g_pub_mu);
        BufferOps ops;
        ops.buf = buffer;
        if (g_pub.apply(ops)) g_publishes.fetch_add(1, std::memory_order_relaxed);
        g_pub_active.store(!g_pub.idle(), std::memory_order_release);
    }
}

// GameServer thread: list or unlist a bot's entries from the next publish on.
void pub_set(uint32_t index, const SnapEntry& e, bool listed) {
    std::lock_guard<std::mutex> lk(g_pub_mu);
    if (listed) g_pub.list(index, e);
    else g_pub.unlist(index);
    g_pub_active.store(!g_pub.idle(), std::memory_order_release);
}

// ------------------------------------------------------------------------------------- the bot's engine --------------
struct GameEngine final : labbot::Engine {
    uintptr_t gs = 0;
    std::string seen;  // what in_snapshot found (diagnostics)

    // What a client's Login finds when it arrives: the session lists its machine and player, and SyncSockets (the first
    // step of ServerReceive) made the machine's sockets. The machine slot and the player record are AddPlayer's own
    // first step (0x7abbe0: admit the machine, make the record with the login's name and character).
    bool in_snapshot(const SnapEntry& e) override {
        const uintptr_t cur = current_buffer(session_of(gs));
        const int pub = cur ? guarded_has(reinterpret_cast<const uint8_t*>(cur), e) : -1;
        const uintptr_t set = rd<uintptr_t>(gs + static_cast<uintptr_t>(Ly.gs_sockets));
        const uintptr_t table = valid_ptr(set) ? rd<uintptr_t>(set + static_cast<uintptr_t>(Ly.sockets_machines)) : 0;
        const bool sockets = valid_ptr(table) &&
                             rd<uint32_t>(table + static_cast<uintptr_t>(Ly.machine_stride) * (e.machine_index & 0x7f)) == e.machine;
        seen = std::string("published ") + (pub > 0 ? "yes" : pub == 0 ? "no" : "unreadable") + ", machine sockets " +
               (sockets ? "yes" : "no");
        return pub > 0 && sockets;
    }
    bool add_player(uint32_t machine, const uint8_t* login) override {
        return gf::labbot::addPlayer::call(g_owner, reinterpret_cast<void*>(gs), machine, login).ok();
    }
    labbot::RecordView record(uint32_t slot) override {
        labbot::RecordView v;
        uint8_t r[0x148];
        if (Ly.rec_stride > static_cast<int64_t>(sizeof r) || !read_mem(record_addr(gs, slot), r, static_cast<size_t>(Ly.rec_stride)))
            return v;
        v.readable = true;
        std::memcpy(&v.handle, r, 4);
        std::memcpy(&v.peer, r + Ly.rec_peer, 4);
        std::memcpy(&v.entity, r + Ly.rec_entity, 4);
        v.state = r[Ly.rec_state];
        v.permissions = r[Ly.rec_perms];
        return v;
    }
    uintptr_t save2() const { return rd<uintptr_t>(gs + static_cast<uintptr_t>(Ly.gs_save2)); }
    labbot::SaveView save(uint32_t slot, bool read_generation = false) override {
        labbot::SaveView v;
        const uintptr_t s2 = save2();
        if (!valid_ptr(s2)) return v;
        const uintptr_t p = rd<uintptr_t>(s2 + static_cast<uintptr_t>(Ly.save2_slots) + static_cast<uintptr_t>(slot) * 8);
        if (!valid_ptr(p)) return v;
        v.readable = read_mem(p + Ly.save_handle, &v.handle, 4) && read_mem(p + Ly.save_version, &v.version, 4) &&
                     read_mem(p + Ly.save_state, &v.state, 1) && read_mem(p + Ly.save_status, &v.status, 1) &&
                     read_mem(p + Ly.save_has_entity, &v.has_entity, 1);
        if (read_generation && g_saves_ok && v.readable)
            v.generation_read = read_mem(p + offsetof(server_characters::Replication, generation), &v.generation, sizeof v.generation);
        if (Ly.save_upload >= 0) v.upload_capacity = rd<uint64_t>(p + static_cast<uintptr_t>(Ly.save_upload) + 0x10);  // {data, size, capacity}
        return v;
    }
    bool save_receive(uint32_t player, const std::vector<uint8_t>& message, bool* final_requested) override {
        *final_requested = false;
        const uintptr_t s2 = save2();
        if (!valid_ptr(s2) || message.empty()) return false;
        const View v{message.data(), message.size()};
        uint8_t fin = 0;
        if (!gf::labbot::save2Receive::call(g_owner, &fin, reinterpret_cast<void*>(s2), player, &v).ok()) return false;
        *final_requested = fin != 0;
        return true;
    }
    bool machine_login(uint32_t machine, uint8_t type) override {
        std::vector<uint8_t> m(g_login.size, 0);
        m[g_login.type] = type;
        return gf::net::machineLogin::call(g_owner, reinterpret_cast<void*>(gs), machine, m.data()).ok();
    }
    bool end_game(uint32_t slot) override {
        // what ServerReceive does after a final request of a record in game: state 4 (its entity goes, the final save
        // follows), and a world save
        const uintptr_t st = record_addr(gs, slot) + static_cast<uintptr_t>(Ly.rec_state);
        if (rd<uint8_t>(st) != labbot::kRecInGame) return true;
        return write_u8(st, labbot::kRecRemovingEntity) && gf::saves::requestServerSave::call(g_owner, reinterpret_cast<void*>(gs)).ok();
    }
    // The save the bot's Save2 slot is sending, converted to an upload as server characters converts a published save
    // (Snapshot::upload: the entity uncompressed, the knowledge as it is; canonical() checks the result).
    labbot::SaveCopy save_copy(const Bot& bot) override {
        const auto slot = bot.entry.slot, player = bot.entry.player;
        labbot::SaveCopy c;
        if (!g_saves_ok) {
            c.why = g_saves_why;
            return c;
        }
        const auto* api = traveller_service();
        KilnCharacterInfo info{};
        info.size = sizeof info;
        if (!api || api->by_handle(player, &info) != KILN_OK || info.slot != slot || info.handle != player ||
            !(info.flags & KILN_CHARACTER_LIVE) || (info.flags & KILN_CHARACTER_SIMULATED) || info.account != bot.account ||
            std::memcmp(info.id, bot.character, sizeof info.id)) {
            c.why = "no live matching bot character with server-held characters off";
            return c;
        }
        const uintptr_t s2 = save2();
        const uintptr_t p = valid_ptr(s2) ? rd<uintptr_t>(s2 + static_cast<uintptr_t>(Ly.save2_slots) + static_cast<uintptr_t>(slot) * 8) : 0;
        server_characters::Replication r{};
        if (!valid_ptr(p) || !read_mem(p, &r, sizeof r)) {
            c.why = "the bot's Save2 slot cannot be read";
            return c;
        }
        if (r.handle != player || r.state != labbot::kSaveWaitAck) {
            c.why = "the bot's Save2 slot is not sending its save";
            return c;
        }
        server_characters::Snapshot snap;
        if (!copy_saved(r, &snap)) {
            c.why = "the character snapshot is invalid or unreadable";
            return c;
        }
        c.upload = snap.upload(&decode_entity);
        if (c.upload.empty() || !server_characters::canonical(c.upload)) {
            c.upload.clear();
            c.why = "the save could not be converted to a character upload";
            return c;
        }
        c.ok = true;
        c.version = r.version;
        c.generation = r.generation;
        c.final = r.final_save && r.final_sent;
        c.entity_bytes = server_characters::word(c.upload.data() + 2);
        c.knowledge = static_cast<uint32_t>(snap.ids.size() / sizeof(uint32_t));
        return c;
    }
};

// ------------------------------------------------------------------------------------------------ the bots ----------
struct Slot {
    bool used = false;
    uint32_t id = 0;
    KilnOwner owner = 0;
    uint32_t flags = 0;
    Bot bot;
    Phase logged = Phase::Free;
    uint64_t last_note = 0;
    uint64_t joined_step = 0, in_game_step = 0;  // server steps (KilnLabBotInfo); the bot itself counts milliseconds
    labbot::ClientInput input;                   // what its client says in its input (input()); written while in game
    uint32_t drive_command = 0;
    KilnLabBotDriveSample drive_sample{};
    bool input_written = false, input_failed = false;  // the first write's outcome was logged
    std::string logged_keep;                           // the last "not kept" reason logged (KEEP_SAVES)
};
std::recursive_mutex g_mu;  // the bots; GameServer thread steps them, any thread reads info/list
Slot g_slots[KILN_LABBOT_MAX];
labbot::SpentMachines g_spent;  // every machine index a bot held in this server session: never given again (bot.h)
uint32_t g_next_id = 1;
uint32_t g_next_generation = labbot::kFirstGeneration;
std::atomic<uintptr_t> g_gs{0};
std::atomic<uint64_t> g_step{0};
std::atomic<uint64_t> g_receive_ms{0};

bool live(const Slot& s) {
    return s.used && s.bot.phase != Phase::Free && s.bot.phase != Phase::Left && s.bot.phase != Phase::Failed;
}

void fill_info(const Slot& s, KilnLabBotInfo* out) {
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->id = s.id;
    out->phase = static_cast<uint32_t>(s.bot.phase);
    out->slot = s.bot.entry.slot;
    out->machine = s.bot.entry.machine;
    out->player = s.bot.entry.player;
    out->entity = s.bot.phase == Phase::InGame || s.bot.phase == Phase::Leaving ? s.bot.entity : 0;
    out->record_state = s.bot.record_state;
    out->permissions = s.bot.permissions;
    out->group = s.bot.entry.group;
    out->saves_acked = s.bot.saves_acked;
    out->account = s.bot.account;
    std::memcpy(out->character_id, s.bot.character, 16);
    out->joined_step = s.joined_step;
    out->in_game_step = s.in_game_step;
    std::snprintf(out->name, sizeof out->name, "%s", s.bot.name.c_str());
    std::snprintf(out->reason, sizeof out->reason, "%s", s.bot.reason.c_str());
}

// ------------------------------------------------------------------------------------- the bots' client input --------
// PlayerInput's client parts (bot.h InputLayout), from the game's reflection at on_ready; kiln.world gives the bot's
// component. A bot's PlayerInput is written by nothing else (no input message arrives for its slot).
labbot::InputLayout g_input;
bool g_input_ok = false;
KilnHandle g_drive_pre = 0;
std::string g_input_why = "not resolved yet";
const KilnWorldApi* g_world = nullptr;
uint32_t g_input_hash = 0;  // component hash of keen::ecs::PlayerInput

struct TypesFields final : labbot::Fields {
    const KilnTypesApi* t = nullptr;
    const KilnType* find(std::string_view name) const { return t->type_by_name(KilnStr{name.data(), name.size()}); }
    bool info(const KilnType* ty, KilnTypeInfo* out) const {
        std::memset(out, 0, sizeof *out);
        out->size = sizeof *out;
        return ty && t->type_info(ty, out) == KILN_OK;
    }
    bool field(std::string_view type, std::string_view name, int64_t* offset, std::string* field_type, uint32_t* field_size) override {
        const KilnType* ty = find(type);
        KilnTypeInfo ti;
        if (!info(ty, &ti)) return false;
        for (uint32_t k = 0; k < ti.field_count; ++k) {
            KilnTypeField f{};
            if (t->type_field(ty, k, &f) != KILN_OK || std::string_view(f.name.ptr ? f.name.ptr : "", f.name.ptr ? f.name.len : 0) != name)
                continue;
            KilnTypeInfo fi;
            if (!info(f.type, &fi) || (name == "digitalInput" && !kiln::player_input_mask(*t, f.type))) return false;
            *offset = static_cast<int64_t>(f.offset);
            field_type->assign(fi.qualified_name.ptr ? fi.qualified_name.ptr : "", fi.qualified_name.ptr ? fi.qualified_name.len : 0);
            *field_size = fi.type_size;
            return true;
        }
        return false;
    }
    bool enum_value(std::string_view type, std::string_view name, int64_t* value) override {
        if (t->header.size < offsetof(KilnTypesApi, type_enum) + sizeof t->type_enum || !t->type_enum) return false;
        *value = kiln::player_input_index(*t, find(type), name);
        return *value >= 0;
    }
    uint32_t size_of(std::string_view type) override {
        KilnTypeInfo ti;
        return info(find(type), &ti) ? ti.type_size : 0;
    }
};

void resolve_input() {
    const auto* types = static_cast<const KilnTypesApi*>(g_api->service(kstr(KILN_TYPES_SERVICE), 1));
    g_world = static_cast<const KilnWorldApi*>(g_api->service(kstr(KILN_WORLD_SERVICE), 1));
    if (const char* error = labbot::input_service_error(types, g_world)) {
        g_input_why = error;
    } else {
        TypesFields f;
        f.t = types;
        std::string why;
        if (!labbot::resolve_input(f, &g_input, &why)) {
            g_input_why = "PlayerInput's client parts did not resolve: " + why;
        } else {
            g_input_hash = g_world->component_hash(kstr("PlayerInput"));
            g_input_ok = g_input_hash != 0;
            g_input_why = g_input_ok ? "" : "no component hash for PlayerInput";
        }
    }
    if (g_input_ok)
        logf(KILN_LOG_INFO, "labbot: bots' client input: PlayerInput %u bytes, camera at +0x%llx, readiness at +0x%llx", g_input.size,
             static_cast<unsigned long long>(g_input.camera_position), static_cast<unsigned long long>(g_input.ready));
    else
        logf(KILN_LOG_WARN, "labbot: bots' client input is off: %s", g_input_why.c_str());
}

int guarded_write_input(uint8_t* pi, uint32_t size, const labbot::ClientInput& in) {
    __try {
        return labbot::write_input(pi, size, g_input, in) ? 1 : 0;
    } __except (EXCEPTION_EXECUTE_HANDLER) {
        return -1;
    }
}

// Write the bot's complete input after receive or, once drive is active, in server Pre.
bool send_input(Slot& s) {
    if (!g_input_ok || !g_world || !s.bot.entity) return false;
    uint32_t size = 0;
    auto* pi = static_cast<uint8_t*>(const_cast<void*>(g_world->component(s.bot.entity, g_input_hash, &size)));
    const int r = pi ? guarded_write_input(pi, size, s.input) : 0;
    if (r > 0 && !s.input_written) {
        s.input_written = true;
        logf(KILN_LOG_INFO, "labbot: bot %u '%s' sends its client input (camera %s, ready %d)", s.id, s.bot.name.c_str(),
             s.input.camera ? "set" : "not set", s.input.ready);
    } else if (r <= 0 && !s.input_failed) {
        s.input_failed = true;
        logf(KILN_LOG_WARN, "labbot: bot %u '%s': its input could not be written (%s)", s.id, s.bot.name.c_str(),
             !pi ? "its entity has no PlayerInput" : r < 0 ? "a fault" : "the component is smaller than the layout");
    }
    return r > 0;
}

// Sync the drive producer to the simulation clock. A bot gets no client packet in InputApply.
void KILN_CALL drive_pre(const KilnTickInfo* tick, void*) {
    if (!tick || !g_allowed) return;
    std::lock_guard<std::recursive_mutex> lock(g_mu);
    for (Slot& s : g_slots) {
        if (!s.used || s.bot.phase != Phase::InGame || s.bot.leave_requested || !s.input.drive || !send_input(s)) continue;
        if (s.drive_sample.command != s.drive_command)
            s.drive_sample = {sizeof(KilnLabBotDriveSample), s.drive_command, tick->step, tick->step};
        else
            s.drive_sample.producer_step = tick->step;
    }
}

void step_bots(uintptr_t gs) {
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    const uint64_t now = g_step.fetch_add(1, std::memory_order_relaxed) + 1;
    const uint64_t ms = GetTickCount64();
    GameEngine eng;
    eng.gs = gs;
    for (uint32_t i = 0; i < KILN_LABBOT_MAX; ++i) {
        Slot& s = g_slots[i];
        if (!s.used) continue;
        const Phase before = s.bot.phase;
        if (live(s)) s.bot.step(eng, ms, g_login);
        const Phase after = s.bot.phase;
        if (!s.joined_step) s.joined_step = now;
        if (after == Phase::InGame && !s.in_game_step) s.in_game_step = now;
        pub_set(i, s.bot.entry, s.bot.injected());
        if (after == Phase::InGame && !s.input.drive && !s.bot.leave_requested && s.input.any()) send_input(s);
        if (after == Phase::Loading && s.logged == Phase::LoggingIn) {
            if (s.bot.keep)
                logf(KILN_LOG_INFO, "labbot: bot %u '%s' Save2 accepted %s", s.id, s.bot.name.c_str(),
                     s.bot.new_character ? "creator" : "saved entity");
            const labbot::SaveView sv = eng.save(s.bot.entry.slot);
            logf(KILN_LOG_INFO, "labbot: bot %u '%s': the server took its character upload (its upload buffer holds %llu bytes)", s.id,
                 s.bot.name.c_str(), static_cast<unsigned long long>(sv.upload_capacity));
        }
        if (s.bot.keep && s.bot.keep_why != s.logged_keep) {
            s.logged_keep = s.bot.keep_why;
            if (!s.logged_keep.empty())
                logf(KILN_LOG_WARN, "labbot: bot %u '%s': save version %u not kept: %s", s.id, s.bot.name.c_str(), s.bot.acked,
                     s.logged_keep.c_str());
        }
        if (s.bot.keep && before != after && (after == Phase::Left || after == Phase::Failed)) {
            g_kept.ended(s.owner, s.bot);
            std::string why;
            uint32_t version = 0;
            const labbot::Kept k = g_kept.find(s.owner, s.bot.character, s.bot.account, nullptr, &version, &why);
            if (k == labbot::Kept::Ok)
                logf(KILN_LOG_INFO, "labbot: bot %u '%s' kept its final save for a saved rejoin: version %u, generation %u, %u entity "
                     "bytes, %u knowledge pairs, %zu upload bytes (memory only)", s.id, s.bot.name.c_str(), version,
                     s.bot.kept.generation, s.bot.kept.entity_bytes, s.bot.kept.knowledge, s.bot.kept.upload.size());
            else
                logf(KILN_LOG_INFO, "labbot: bot %u '%s' keeps no saved character (%s): %s", s.id, s.bot.name.c_str(),
                     labbot::kept_name(k), why.c_str());
            s.bot.kept = {};
            s.bot.upload = std::vector<uint8_t>{};
        }
        if (after != s.logged) {
            const int level = after == Phase::Failed ? KILN_LOG_ERROR : KILN_LOG_INFO;
            logf(level, "labbot: bot %u '%s' %s -> %s%s%s (slot %u, machine 0x%x, player 0x%x, entity %u, record state %u)", s.id,
                 s.bot.name.c_str(), labbot::phase_name(s.logged), labbot::phase_name(after), s.bot.reason.empty() ? "" : ": ",
                 s.bot.reason.c_str(), s.bot.entry.slot, s.bot.entry.machine, s.bot.entry.player, s.bot.entity, s.bot.record_state);
            s.logged = after;
        }
        // while it waits to be seen, say what is missing every ~5 s
        if (after == Phase::Connecting && before == Phase::Connecting && ms - s.last_note >= 5000) {
            s.last_note = ms;
            logf(KILN_LOG_INFO, "labbot: bot %u '%s' waits to be seen: %s", s.id, s.bot.name.c_str(), eng.seen.c_str());
        }
    }
}

void on_receive_after(gf::net::serverReceive::AfterEvent& ev) {
    if (ev.cancelled()) return;
    const auto gs = reinterpret_cast<uintptr_t>(ev.gameServer);
    if (g_allowed && gs) {
        g_gs.store(gs, std::memory_order_relaxed);
        g_receive_ms.store(GetTickCount64(), std::memory_order_relaxed);
        step_bots(gs);
    }
}

// The user group a join asks for: the id the GameServer looks a player's rights up by (userGroups of
// enshrouded_server.json, in the GameServer: {u32 id; u8 rights} per entry).
int bits_of(uint8_t v) {
    int n = 0;
    for (; v; v &= static_cast<uint8_t>(v - 1)) ++n;
    return n;
}
bool pick_group(uintptr_t gs, uint32_t how, uint32_t index, uint32_t* out, uint32_t* count_out) {
    const uint64_t n = rd<uint64_t>(gs + static_cast<uintptr_t>(Ly.gs_groups_count));
    const uintptr_t arr = rd<uintptr_t>(gs + static_cast<uintptr_t>(Ly.gs_groups));
    if (count_out) *count_out = static_cast<uint32_t>(std::min<uint64_t>(n, 64));
    if (!n || n > 64 || !valid_ptr(arr)) return false;
    int best = -1, best_key = 0;
    for (uint32_t i = 0; i < n; ++i) {
        const uint8_t rights = rd<uint8_t>(arr + static_cast<uintptr_t>(Ly.group_stride) * i + 4);
        int key = 0;  // higher wins
        if (how == KILN_LABBOT_GROUP_INDEX) key = i == index ? 1 : 0;
        else if (how == KILN_LABBOT_GROUP_ADMIN) key = (rights & kKickBanRight) * 16 + bits_of(rights) + 1;
        else key = 16 - bits_of(rights);
        if (key > best_key) {
            best = static_cast<int>(i);
            best_key = key;
        }
    }
    if (best < 0) return false;
    *out = rd<uint32_t>(arr + static_cast<uintptr_t>(Ly.group_stride) * best);
    return true;
}

bool slot_taken(uint32_t slot, uint32_t machine_index) {
    for (const Slot& s : g_slots)
        if (live(s) && (s.bot.entry.slot == slot || s.bot.entry.machine_index == machine_index)) return true;
    return false;
}

// ------------------------------------------------------------------------------------------------ the table ---------
bool world_running() {
    const uintptr_t gs = g_gs.load(std::memory_order_relaxed);
    return gs && GetTickCount64() - g_receive_ms.load(std::memory_order_relaxed) < 5000;
}

KilnResult KILN_CALL t_status(KilnLabBotStatus* out) {
    if (!out || out->size < sizeof(KilnLabBotStatus)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->available = g_allowed && world_running() ? 1 : 0;
    for (const Slot& s : g_slots) out->bots += live(s) ? 1 : 0;
    uint32_t groups = 0, id = 0;
    if (const uintptr_t gs = g_gs.load(std::memory_order_relaxed)) pick_group(gs, KILN_LABBOT_GROUP_LEAST, 0, &id, &groups);
    out->groups = groups;
    out->publishes = g_publishes.load(std::memory_order_relaxed);
    const char* why = !g_allowed ? g_why_off.c_str() : !world_running() ? "no server world runs (no GameServer receive step in the last 5 s)" : "";
    std::snprintf(out->why, sizeof out->why, "%s", why);
    return KILN_OK;
}

KilnResult KILN_CALL t_join(KilnOwner owner, const KilnLabBotJoin* rq, uint32_t* out_id) {
    if (!g_allowed) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (!rq || rq->size < sizeof(KilnLabBotJoin) || !out_id) return KILN_ERR_INVALID_ARGUMENT;
    constexpr uint32_t kKnownFlags = KILN_LABBOT_JOIN_KILN_CLIENT | KILN_LABBOT_JOIN_KEEP_SAVES | KILN_LABBOT_JOIN_SAVED_CHARACTER;
    if (rq->flags & ~kKnownFlags) return KILN_ERR_INVALID_ARGUMENT;
    if (rq->group > KILN_LABBOT_GROUP_INDEX) return KILN_ERR_INVALID_ARGUMENT;
    uint32_t flags = rq->flags;
    bool keep = (flags & KILN_LABBOT_JOIN_KEEP_SAVES) != 0, saved = (flags & KILN_LABBOT_JOIN_SAVED_CHARACTER) != 0;
    const std::string name(rq->name.ptr ? rq->name.ptr : "", rq->name.ptr ? rq->name.len : 0);
    std::string why;
    if (!labbot::valid_name(name, &why)) {
        logf(KILN_LOG_WARN, "labbot: join refused: %s", why.c_str());
        return KILN_ERR_INVALID_ARGUMENT;
    }
    bool zero = true;
    for (uint8_t c : rq->character_id) zero = zero && c == 0;
    if ((saved && !keep) || (keep && (!owner || !zero || rq->account))) {
        // a saved rejoin is the same bot: the identity its name derives, which its keeping join had
        logf(KILN_LOG_WARN, "labbot: join of '%s' refused: keeping or rejoining needs a mod owner, KEEP_SAVES and the identity derived from "
             "its name (no character id or account of its own)", name.c_str());
        return KILN_ERR_INVALID_ARGUMENT;
    }
    if (keep && !g_saves_ok) {
        logf(KILN_LOG_WARN, "labbot: join of '%s' refused: %s", name.c_str(), g_saves_why.c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    if (keep && !traveller_service()) {
        logf(KILN_LOG_WARN, "labbot: keeping saves needs qualified character identity and server-held characters off");
        return KILN_ERR_UNAVAILABLE;
    }
    const uintptr_t gs = g_gs.load(std::memory_order_relaxed);
    if (!world_running()) return KILN_ERR_UNAVAILABLE;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    for (const Slot& s : g_slots)
        if (live(s) && s.bot.name == name) return KILN_ERR_INVALID_ARGUMENT;
    uint8_t character[16];
    if (zero) labbot::derive_character(name, character);
    else std::memcpy(character, rq->character_id, 16);
    const uint64_t account = rq->account ? rq->account : labbot::derive_account(name);
    if (g_keep_characters && !keep && owner && zero && !rq->account) {
        // the lab asked for it in labbot.json: this join keeps its saves, and comes back with what the last one kept
        keep = true;
        saved = g_kept.find(owner, character, account, nullptr, nullptr, nullptr) == labbot::Kept::Ok;
        flags |= KILN_LABBOT_JOIN_KEEP_SAVES | (saved ? KILN_LABBOT_JOIN_SAVED_CHARACTER : 0u);
    }
    int free_slot = -1;
    for (uint32_t i = 0; i < KILN_LABBOT_MAX && free_slot < 0; ++i)
        if (!live(g_slots[i])) free_slot = static_cast<int>(i);
    if (free_slot < 0) return KILN_ERR_NOT_FOUND;
    // a saved rejoin uploads what this name's keeping join kept; without a confirmed final save it never becomes a new
    // character: the bot is FAILED at once with the reason (no slot, machine index or publish is used)
    std::vector<uint8_t> upload;
    uint32_t upload_version = 0;
    if (saved) {
        std::string kept_why;
        const labbot::Kept k = g_kept.find(owner, character, account, &upload, &upload_version, &kept_why);
        if (k != labbot::Kept::Ok) {
            Slot& f = g_slots[free_slot];
            f = Slot{};
            f.used = true;
            f.id = g_next_id++;
            if (!g_next_id) g_next_id = 1;
            f.owner = owner;
            f.flags = flags;
            f.bot.name = name;
            std::memcpy(f.bot.character, character, 16);
            f.bot.account = account;
            f.bot.new_character = false;
            f.bot.keep = true;
            f.bot.phase = Phase::Failed;
            f.bot.reason = std::string("saved character refused (") + labbot::kept_name(k) + "): " + kept_why;
            f.logged = Phase::Failed;
            *out_id = f.id;
            logf(KILN_LOG_WARN, "labbot: bot %u '%s': %s", f.id, name.c_str(), f.bot.reason.c_str());
            return KILN_OK;
        }
    }
    uint32_t group = 0;
    if (!pick_group(gs, rq->group, rq->group_index, &group, nullptr)) {
        logf(KILN_LOG_WARN, "labbot: join of '%s' refused: no such user group", name.c_str());
        return KILN_ERR_NOT_FOUND;
    }
    // the highest player slot and machine index nobody uses: real clients get the low ones from the session
    const uintptr_t cur = current_buffer(session_of(gs));
    uint8_t snap[0x2668];
    const bool have_snap = cur && g_snap.size <= sizeof snap && read_mem(cur, snap, g_snap.size);
    std::vector<bool> slot_busy(g_snap.player_count), machine_busy(g_snap.machine_count);
    for (uint32_t s = 0; s < g_snap.player_count; ++s)
        slot_busy[s] = rd<uint32_t>(record_addr(gs, s)) != 0 || (have_snap && labbot::player_in(snap, g_snap, s) != 0) ||
                       slot_taken(s, 0xffffffffu);
    for (uint32_t m = 0; m < g_snap.machine_count; ++m)
        machine_busy[m] = machine_slot_peer(gs, m) != 0 || (have_snap && labbot::machine_in(snap, g_snap, m) != 0) ||
                          slot_taken(0xffffffffu, m);
    // a machine index an earlier bot held keeps what the server sent that bot: the next bot's spawn message there is
    // refused every frame (lab p1; bot.h SpentMachines), so each bot gets one no bot held in this server session
    // ... and below the machine indices the build's voxel store replication can hold (server 27054986: 16 per stored
    // chunk, so machine 16 would end the server at the first stored chunk; gu-altarcrash)
    const uint32_t machines = labbot::machine_limit(g_snap.machine_count, g_store_shape, g_store_slots);
    if (!machines) return KILN_ERR_UNAVAILABLE;  // resolve() keeps labbot off then; never a guessed index
    const int slot = labbot::pick_index(g_snap.player_count, 0, slot_busy, nullptr);
    const int machine = labbot::pick_index(machines, 1, machine_busy, &g_spent);
    if (slot < 0 || machine < 0) {
        logf(KILN_LOG_WARN, "labbot: join of '%s' refused: %s", name.c_str(),
             slot < 0 ? "no free player slot"
                      : "no free machine index that no bot held in this server session (each bot needs a fresh one: restart the lab)");
        return KILN_ERR_NOT_FOUND;
    }
    g_spent.add(static_cast<uint32_t>(machine));
    Slot& s = g_slots[free_slot];
    s = Slot{};
    s.used = true;
    s.id = g_next_id++;
    if (!g_next_id) g_next_id = 1;
    s.owner = owner;
    s.flags = flags;
    Bot& b = s.bot;
    b.name = name;
    std::memcpy(b.character, character, 16);
    b.account = account;
    b.new_character = !saved;
    b.keep = keep;
    b.upload = std::move(upload);
    b.upload_version = upload_version;
    const uint32_t gen = labbot::next_generation(&g_next_generation);
    b.entry.slot = static_cast<uint32_t>(slot);
    b.entry.machine_index = static_cast<uint32_t>(machine);
    b.entry.player = labbot::player_handle(static_cast<uint32_t>(slot), gen);
    b.entry.machine = labbot::machine_handle(static_cast<uint32_t>(machine), gen);
    b.entry.group = group;
    b.entry.account = b.account;
    b.phase = Phase::Connecting;
    b.phase_since = 0;
    b.reason = "joining";
    pub_set(static_cast<uint32_t>(free_slot), b.entry, true);
    g_kept.joined(owner, b.character, b.account, keep);  // any join of a character decides what is kept of it next
    *out_id = s.id;
    logf(KILN_LOG_INFO, "labbot: bot %u '%s' joins: slot %u, machine %u (0x%x), player 0x%x, user group 0x%x, account %016llx", s.id,
         name.c_str(), b.entry.slot, b.entry.machine_index, b.entry.machine, b.entry.player, group,
         static_cast<unsigned long long>(b.account));
    if (keep)
        logf(KILN_LOG_INFO, "labbot: bot %u '%s' is %s and keeps its character saves in this process's memory only (lab)", s.id,
             name.c_str(), saved ? ("its kept character (save version " + std::to_string(upload_version) + ", " +
                                    std::to_string(b.upload.size()) + " upload bytes)").c_str()
                                 : "a new character");
    s.logged = Phase::Connecting;
    return KILN_OK;
}

Slot* find(uint32_t id) {
    for (Slot& s : g_slots)
        if (s.used && s.id == id) return &s;
    return nullptr;
}

KilnResult KILN_CALL t_leave(uint32_t id, uint32_t flags) {
    if (!g_allowed) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    if (flags & ~static_cast<uint32_t>(KILN_LABBOT_LEAVE_DROP)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    Slot* s = find(id);
    if (!s || !live(*s)) return KILN_ERR_NOT_FOUND;
    s->bot.leave((flags & KILN_LABBOT_LEAVE_DROP) != 0);
    logf(KILN_LOG_INFO, "labbot: bot %u '%s' leaves (%s)", s->id, s->bot.name.c_str(), (flags & KILN_LABBOT_LEAVE_DROP) ? "drop" : "logout");
    return KILN_OK;
}

KilnResult KILN_CALL t_info(uint32_t id, KilnLabBotInfo* out) {
    if (!out || out->size < sizeof(KilnLabBotInfo)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    const Slot* s = find(id);
    if (!s) return KILN_ERR_NOT_FOUND;
    fill_info(*s, out);
    return KILN_OK;
}

KilnResult KILN_CALL t_list(KilnLabBotInfo* out, uint32_t cap, uint32_t* count) {
    if (!count || (cap && !out)) return KILN_ERR_INVALID_ARGUMENT;
    for (uint32_t i = 0; i < cap; ++i)
        if (out[i].size < sizeof(KilnLabBotInfo)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    std::vector<const Slot*> all;
    for (const Slot& s : g_slots)
        if (s.used) all.push_back(&s);
    std::sort(all.begin(), all.end(), [](const Slot* a, const Slot* b) { return a->id > b->id; });
    *count = static_cast<uint32_t>(all.size());
    for (uint32_t i = 0; i < cap && i < all.size(); ++i) fill_info(*all[i], &out[i]);
    return KILN_OK;
}

KilnResult KILN_CALL t_input(uint32_t id, const KilnLabBotInput* in) {
    if (!g_allowed) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    constexpr uint32_t kKnown = KILN_LABBOT_INPUT_CAMERA | KILN_LABBOT_INPUT_READY;
    if (!in || in->size < sizeof(KilnLabBotInput) || !in->flags || (in->flags & ~kKnown)) return KILN_ERR_INVALID_ARGUMENT;
    if (in->flags & KILN_LABBOT_INPUT_CAMERA) {
        float len = 0;
        for (float c : in->camera_orientation) {
            if (!std::isfinite(c)) return KILN_ERR_INVALID_ARGUMENT;
            len += c * c;
        }
        if (len < 1e-6f || !std::isfinite(in->camera_distance) || in->camera_distance < 0) return KILN_ERR_INVALID_ARGUMENT;
    }
    if (!g_input_ok) {
        logf(KILN_LOG_WARN, "labbot: bot %u's input refused: %s", id, g_input_why.c_str());
        return KILN_ERR_UNAVAILABLE;
    }
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    Slot* s = find(id);
    if (!s || !live(*s)) return KILN_ERR_NOT_FOUND;
    if (in->flags & KILN_LABBOT_INPUT_CAMERA) {
        s->input.camera = true;
        std::memcpy(s->input.position, in->camera_position, sizeof s->input.position);
        std::memcpy(s->input.orientation, in->camera_orientation, sizeof s->input.orientation);
        s->input.distance = in->camera_distance;
    }
    if (in->flags & KILN_LABBOT_INPUT_READY) s->input.ready = in->ready ? 1 : 0;
    s->input_written = s->input_failed = false;  // the next write says how it went
    logf(KILN_LOG_INFO, "labbot: bot %u '%s' input: camera %s (%.2f, %.2f, %.2f; distance %.2f), ready %d", s->id, s->bot.name.c_str(),
         s->input.camera ? "set" : "not set", static_cast<double>(s->input.position[0]) / 4294967296.0,
         static_cast<double>(s->input.position[1]) / 4294967296.0, static_cast<double>(s->input.position[2]) / 4294967296.0,
         static_cast<double>(s->input.distance), s->input.ready);
    return KILN_OK;
}

KilnResult KILN_CALL t_drive(uint32_t id, float x, float y, uint32_t held, uint32_t* command) {
    if (!g_allowed || !g_drive_pre) return KILN_ERR_UNAVAILABLE;
    if (!g_api->on_tick_thread()) return KILN_ERR_WRONG_THREAD;
    constexpr auto known = KILN_LABBOT_HELD_JUMP | KILN_LABBOT_HELD_SPRINT | KILN_LABBOT_HELD_SNEAK | KILN_LABBOT_HELD_GLIDER;
    if (!command || !std::isfinite(x) || !std::isfinite(y) || std::abs(x) > 1 || std::abs(y) > 1 || (held & ~known))
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lock(g_mu);
    Slot* s = find(id);
    if (!s || !live(*s) || s->bot.leave_requested) return KILN_ERR_NOT_FOUND;
    if (s->drive_command == UINT32_MAX) return KILN_ERR_UNAVAILABLE;
    s->input.drive = true;
    s->input.x = x;
    s->input.y = y;
    s->input.buttons = held;
    *command = ++s->drive_command;
    return KILN_OK;
}

KilnResult KILN_CALL t_drive_sample(KilnEntity entity, uint32_t connection, KilnLabBotDriveSample* out) {
    if (!g_allowed || !g_drive_pre) return KILN_ERR_UNAVAILABLE;
    if (!entity || !connection || !out || out->size < sizeof *out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard<std::recursive_mutex> lock(g_mu);
    for (const Slot& s : g_slots) {
        if (!s.used || s.bot.phase != Phase::InGame || s.bot.leave_requested || !s.drive_sample.producer_step ||
            s.bot.entity != entity || s.bot.entry.player != connection) continue;
        *out = s.drive_sample;
        return KILN_OK;
    }
    return KILN_ERR_NOT_FOUND;
}

const KilnLabBotApi kTable = {{sizeof(KilnLabBotApi), KILN_LABBOT_VERSION}, &t_status, &t_join, &t_leave, &t_info, &t_list,
                             &t_input, &t_drive, &t_drive_sample};

// ------------------------------------------------------------------------------------------- lifecycle -------------
void KILN_CALL on_world(const KilnWorldEvent* ev, void*) {
    if (!ev || ev->kind != KILN_WORLD_SERVER || ev->event != KILN_WORLD_STOPPING) return;
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    for (uint32_t i = 0; i < KILN_LABBOT_MAX; ++i) {
        Slot& s = g_slots[i];
        s.bot.kept = {};
        s.bot.upload = std::vector<uint8_t>{};
        if (!live(s)) continue;
        s.bot.phase = Phase::Left;
        s.bot.reason = "the world ended";
        pub_set(i, s.bot.entry, false);
        logf(KILN_LOG_INFO, "labbot: bot %u '%s' left: the world ended", s.id, s.bot.name.c_str());
        s.logged = Phase::Left;
    }
    // kept characters belong to this world's session: they go with it, and nothing of them was ever written anywhere
    if (const size_t n = g_kept.size()) {
        g_kept.clear();
        logf(KILN_LOG_INFO, "labbot: the world ended: %zu kept character(s) discarded", n);
    }
    g_gs.store(0, std::memory_order_relaxed);
}

// A mod that joined bots unloads: its bots drop (the next receive step takes them out).
void KILN_CALL on_owner_retiring(KilnOwner retiring, void*) {
    std::lock_guard<std::recursive_mutex> lk(g_mu);
    g_kept.retire(retiring);
    for (Slot& s : g_slots)
        if (live(s) && s.owner == retiring) {
            s.bot.upload = std::vector<uint8_t>{};
            s.bot.kept = {};
            s.bot.leave(true);
            s.bot.reason = "the mod that joined it unloaded";
        }
}

bool policy_any_from_config() {
    try {
        char b[1024];
        size_t n = 0;
        if (g_api->path(KILN_PATH_KILN, b, sizeof b, &n) != KILN_OK) return false;
        const std::string dir(b, n);
        const std::filesystem::path p = std::filesystem::path(std::u8string(dir.begin(), dir.end())) / "kiln.json";
        std::ifstream f(p);
        if (!f) return false;
        const auto j = nlohmann::json::parse(f, nullptr, false, true);
        if (!j.is_object()) return false;
        // the core's rule (native/core/src/config.cpp): the top level, then the server section replaces it
        bool any = j.contains("policy") && j["policy"].is_string() && j["policy"].get<std::string>() == "any";
        if (j.contains("server") && j["server"].is_object() && j["server"].contains("policy") && j["server"]["policy"].is_string())
            any = j["server"]["policy"].get<std::string>() == "any";
        return any;
    } catch (...) {
        return false;
    }
}

bool keep_characters_from_config() {
    try {
        char b[1024];
        size_t n = 0;
        if (g_api->path(KILN_PATH_KILN, b, sizeof b, &n) != KILN_OK) return false;
        std::ifstream f(std::filesystem::path(std::u8string(b, b + n)) / "config" / "labbot.json");
        if (!f) return false;
        const auto j = nlohmann::json::parse(f, nullptr, false, true);
        return j.is_object() && j.contains("keepCharacters") && j["keepCharacters"].is_boolean() && j["keepCharacters"].get<bool>();
    } catch (...) {
        return false;
    }
}

void report(uint32_t state, uint32_t reason, const std::string& text) {
    if (g_caps && g_caps->header.size >= offsetof(KilnCapsApi, report) + sizeof(g_caps->report) && g_caps->report)
        g_caps->report(g_owner, kstr("labbot.join"), state, reason, KilnStr{text.data(), text.size()});
}

// Lab-only witness of the actual output, before Save2 serializes it. No pointers survive this callback.
void captured_buffs(gf::characters::capture::AfterEvent& ev) {
    if (ev.cancelled() || ev.unwinding() || rd<uint8_t>(reinterpret_cast<uintptr_t>(ev.resultOut), 1)) return;
    const auto player = rd<uint32_t>(reinterpret_cast<uintptr_t>(ev.entityRef));
    if (!player || player > 16) return;
    // kiln-game-value: sigdb characters/Capture and characters/Write, server 27410843. Character+870 is
    // the 38-entry slice, records have type at +0 and a 0x78 stride (73244b, 730354, 74ace7, 74ad32).
    struct Slice { uintptr_t data; uint64_t count, capacity; } slice{};
    if (!read_mem(reinterpret_cast<uintptr_t>(ev.character) + 0x870, &slice, sizeof slice) ||  // kiln-game-value: sigdb characters/Write, slice at 74ad3a
        slice.capacity != 38 || slice.count > slice.capacity) return;
    char ids[38 * 9 + 1]{};
    size_t used = 0;
    for (uint64_t i = 0; i < slice.count; ++i) {
        uint32_t type = 0;
        if (!read_mem(slice.data + i * 0x78, &type, sizeof type)) return;  // kiln-game-value: sigdb gamedata/BuffCaptureOne, stride at 730354
        used += static_cast<size_t>(std::snprintf(ids + used, sizeof(ids) - used, "%s%08x", i ? "," : "", type));
    }
    const auto defs = rd<uint32_t>(reinterpret_cast<uintptr_t>(ev.opaque3) + 0x1c);  // kiln-game-value: sigdb gamedata/BuffCaptureOne, definition count at 7302da
    logf(KILN_LOG_INFO, "labbot: captured definitions=%u player=%u records=%u ids=%s", defs, player, static_cast<unsigned>(slice.count), ids);
}

void KILN_CALL on_ready(void*) {
    if (!gf::bound()) gf::bind_from(g_api);
    if (!g_resolved) return;
    const auto* net = static_cast<const KilnNetApi*>(g_api->service(kstr(KILN_NET_SERVICE), 1));
    KilnNetStatus st{};
    st.size = sizeof st;
    g_lab_port = net && net->header.size >= offsetof(KilnNetApi, status) + sizeof(net->status) && net->status &&
                 net->status(&st) == KILN_OK && st.lab ? st.lab_port : 0;
    g_policy_any = policy_any_from_config();
    if (!g_policy_any || !g_lab_port) {
        g_why_off = std::string("lab servers only: needs ") + (!g_policy_any ? "kiln.json policy \"any\"" : "") +
                    (!g_policy_any && !g_lab_port ? " and " : "") +
                    (!g_lab_port ? "kiln.net's lab port (labPort in kiln/config/network.json)" : "");
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_POLICY, g_why_off);
        logf(KILN_LOG_INFO, "labbot: off (%s)", g_why_off.c_str());
        return;
    }
    // lab server: the hooks go in now, never on a server where real players join
    auto& s = subs();
    s.publish = gf::labbot::sessionPublish::before(g_owner, &on_publish_before, 0, 0, "labbot/SessionPublish");
    if (!s.publish) {
        g_why_off = "the session's publish could not be hooked: status " + std::to_string(s.publish.status());
    } else if (!(s.receive = gf::net::serverReceive::after(g_owner, &on_receive_after, 0, 0, "net/ServerReceive"))) {
        s.publish.reset();
        g_why_off = "the GameServer's receive could not be hooked: status " + std::to_string(s.receive.status());
    } else {
        if (g_api->feature(kstr("gamedata.buff_slots_layout")) && gf::characters::capture::is_resolved())
            s.capture = gf::characters::capture::after(g_owner, &captured_buffs, 0, 0, "labbot/BuffCapture");
        if (keep_characters_from_config()) {
            g_keep_characters = g_saves_ok && traveller_service();
            if (g_keep_characters)
                logf(KILN_LOG_INFO, "labbot: keepCharacters on: every bot keeps its character and comes back with it (memory only)");
            else
                logf(KILN_LOG_WARN, "labbot: keepCharacters asked for, but it stays off: %s",
                     g_saves_ok ? "it needs qualified character identity and server-held characters off" : g_saves_why.c_str());
        }
        g_allowed = true;
        g_why_off.clear();
        resolve_input();
        if (g_input_ok && g_input.drive_valid())
            g_drive_pre = labbot::subscribe_drive(g_api, g_owner, &drive_pre);
        if (g_drive_pre)
            logf(KILN_LOG_INFO, "labbot: synthetic drive input on (simulation Pre)");
        else
            logf(KILN_LOG_WARN, "labbot: synthetic drive input off (need reflected movementStick, digitalInput, Jump/Sprint/Sneak/Glider, and Pre)");
        logf(KILN_LOG_WARN, "labbot: on (lab port %u, policy any; bot players for tests only, never on a public server)", g_lab_port);
        if (const uint32_t m = labbot::machine_limit(g_snap.machine_count, g_store_shape, g_store_slots); m < g_snap.machine_count)
            logf(KILN_LOG_INFO, "labbot: bots take machine indices 1 to %u: this build's voxel store keeps %u machines per "
                 "stored chunk (a machine on index %u or above would end the server)", m - 1, g_store_slots, m);
        return;
    }
    report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_FAULTED, g_why_off);
    logf(KILN_LOG_ERROR, "labbot: off (%s)", g_why_off.c_str());
}

// The saved rejoin's prerequisites: the gate server_wire.h states for its Save2 projection (sigdb characters.server
// runtime_requirement), checked again on labbot's own captures. Only KEEP_SAVES / SAVED_CHARACTER joins depend on it.
void resolve_saves() {
    using server_characters::Replication;
    KilnBuildInfo build{};
    build.size = sizeof build;
    int64_t fin = -1;
    if (!g_api->build_info || g_api->build_info(&build) != KILN_OK || build.side != KILN_SIDE_SERVER || !build.verified || !build.hooks_enabled)
        g_saves_why = "saved characters need a verified dedicated server build";
    else if (!g_api->feature(kstr("characters.server")) || !g_api->feature(kstr("qualified/characters.server")))
        g_saves_why = "saved characters need characters.server and qualified/characters.server on this build (the Save2 layout "
                      "and character conversion of server characters)";
    else if (g_api->constant(kstr("labbot/save.final"), &fin) != KILN_OK || Ly.save_handle != static_cast<int64_t>(offsetof(Replication, handle)) ||
             Ly.save_state != static_cast<int64_t>(offsetof(Replication, state)) ||
             Ly.save_version != static_cast<int64_t>(offsetof(Replication, version)) ||
             fin != static_cast<int64_t>(offsetof(Replication, final_sent)) || Ly.save_upload != static_cast<int64_t>(offsetof(Replication, wire)))
        g_saves_why = "the Save2 slot on this build is not the layout server characters qualified";
    else if (!gf::characters::decodeEntity::is_resolved())
        g_saves_why = "no characters.decodeEntity (characters/DecodeEntity) on this build";
    else {
        g_saves_ok = true;
        g_saves_why.clear();
        return;
    }
    logf(KILN_LOG_INFO, "labbot: saved rejoins off (%s); ordinary joins are not affected", g_saves_why.c_str());
}

bool resolve() {
    auto cst = [](const char* n, int64_t* o) { return g_api->constant(kstr(n), o) == KILN_OK; };
    auto c32 = [&](const char* n, uint32_t* o) {
        int64_t v = -1;
        if (!cst(n, &v) || v < 0 || v > 0x100000) return false;
        *o = static_cast<uint32_t>(v);
        return true;
    };
    if (!g_api->feature(kstr("labbot.session")) || !g_api->feature(kstr("labbot.join"))) {
        g_why_off = std::string("feature ") + (!g_api->feature(kstr("labbot.session")) ? "labbot.session" : "labbot.join") + " is off on this build";
        return false;
    }
    const bool ok =
        gf::labbot::sessionPublish::is_resolved() && gf::net::serverReceive::is_resolved() &&
        gf::labbot::addPlayer::is_resolved() && gf::labbot::save2Receive::is_resolved() &&
        gf::net::machineLogin::is_resolved() && gf::saves::requestServerSave::is_resolved() &&
        gf::labbot::arrayReserve::is_resolved() &&
        cst("labbot/session.current", &Ly.session_current) && cst("labbot/session.buffers", &Ly.session_buffers) &&
        cst("labbot/session.stride", &Ly.session_stride) && cst("net/gs.session", &Ly.gs_session) && cst("net/gs.sockets", &Ly.gs_sockets) &&
        cst("net/sockets.machines", &Ly.sockets_machines) && cst("net/machine.stride", &Ly.machine_stride) &&
        cst("net/gs.machines", &Ly.gs_machines) && cst("net/gs.records", &Ly.gs_records) && cst("net/rec.stride", &Ly.rec_stride) &&
        cst("net/rec.state", &Ly.rec_state) && cst("net/rec.peer", &Ly.rec_peer) && cst("net/rec.entity", &Ly.rec_entity) &&
        cst("players/rec.permissions", &Ly.rec_perms) && cst("saves/inst.save2", &Ly.gs_save2) &&
        cst("labbot/save2.slots", &Ly.save2_slots) && cst("labbot/save.handle", &Ly.save_handle) &&
        cst("labbot/save.state", &Ly.save_state) && cst("labbot/save.status", &Ly.save_status) &&
        cst("labbot/save.has_entity", &Ly.save_has_entity) && cst("labbot/save.version", &Ly.save_version) &&
        (cst("labbot/save.upload", &Ly.save_upload) || true) && cst("labbot/gs.groups", &Ly.gs_groups) && cst("labbot/gs.groups_count", &Ly.gs_groups_count) &&
        cst("labbot/group.stride", &Ly.group_stride) &&
        c32("labbot/session.stride", &g_snap.size) && c32("labbot/snap.players", &g_snap.players) &&
        c32("labbot/snap.player_stride", &g_snap.player_stride) && c32("labbot/snap.player_count", &g_snap.player_count) &&
        c32("labbot/snap.machines", &g_snap.machines) && c32("labbot/snap.machine_stride", &g_snap.machine_stride) &&
        c32("labbot/snap.machine_count", &g_snap.machine_count) && c32("labbot/snap.p_remote", &g_snap.p_remote) &&
        c32("labbot/snap.p_machine", &g_snap.p_machine) && c32("labbot/snap.p_group", &g_snap.p_group) &&
        c32("labbot/snap.p_account", &g_snap.p_account) && c32("labbot/snap.m_remote", &g_snap.m_remote) &&
        c32("labbot/minfo.players", &g_snap.m_players) && c32("labbot/login.size", &g_login.size) &&
        c32("labbot/login.name_len", &g_login.name_len) && c32("labbot/login.name", &g_login.name) &&
        c32("labbot/login.character", &g_login.character) && c32("labbot/login.toggle_present", &g_login.toggle_present) &&
        c32("labbot/login.toggle", &g_login.toggle) && c32("labbot/login.version_present", &g_login.version_present) &&
        c32("labbot/login.new_present", &g_login.new_present) && c32("labbot/login.is_new", &g_login.is_new);
    if (!ok) {
        g_why_off = "a labbot symbol or constant did not resolve on this build";
        return false;
    }
    // the voxel store's per-peer array (labbot/StorePeerPush: each build captures one of the two; bot.h StorePeers)
    int64_t slots = -1, capacity_at = -1;
    if (cst("labbot/store.peer_slots", &slots) && slots > 0 && slots < 0x100) {
        g_store_shape = labbot::StorePeers::Fixed;
        g_store_slots = static_cast<uint32_t>(slots);
    } else if (cst("labbot/store.peers_capacity_at", &capacity_at)) {
        g_store_shape = labbot::StorePeers::Growable;
    }
    const uint32_t machines = labbot::machine_limit(g_snap.machine_count, g_store_shape, g_store_slots);
    if (machines < 2) {
        g_why_off = g_store_shape == labbot::StorePeers::Unknown
                        ? "the voxel store's per-machine replication on this build is of no known shape (sigdb "
                          "labbot/StorePeerPush): no machine index is known not to end the server"
                        : "the voxel store on this build keeps no machine index a bot could take (labbot/store.peer_slots)";
        return false;
    }
    // the receive's own login buffer: name_max is the room up to the character-present byte
    int64_t recv_login = -1, recv_name = -1, recv_char = -1;
    if (cst("labbot/recv.login", &recv_login) && cst("labbot/recv.login_name_len", &recv_name) &&
        cst("labbot/recv.login_character_present", &recv_char) && recv_name - recv_login == g_login.name_len &&
        recv_char - recv_login > g_login.name)
        g_login.name_max = static_cast<uint32_t>(recv_char - recv_login) - g_login.name;
    // the layouts the portable part checks, and the record and save fields this file reads
    if (!g_snap.valid() || g_snap.size > 0x2668 || Ly.rec_stride <= 0 || Ly.rec_stride > 0x148 || Ly.rec_state >= Ly.rec_stride ||
        Ly.rec_peer + 4 > Ly.rec_stride || Ly.rec_entity + 4 > Ly.rec_stride || Ly.rec_perms >= Ly.rec_stride || Ly.group_stride < 5 ||
        static_cast<int64_t>(g_snap.size) != Ly.session_stride) {
        g_why_off = "the labbot layouts on this build are not the ones Kiln knows";
        return false;
    }
    resolve_saves();
    return true;
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* api, KilnOwner owner, KilnPluginInfo* info) {
    if (api->abi_version != KILN_ABI_VERSION || api->size < offsetof(KilnApi, subscribe_world) + sizeof(api->subscribe_world))
        return KILN_ERR_UNAVAILABLE;
    g_api = api;
    g_owner = owner;
    gf::bind_from(api);
    info->id = kstr(KILN_LABBOT_SERVICE);
    info->version = KilnStr{"1", 1};
    if (api->side() != KILN_SIDE_SERVER) return KILN_ERR_UNAVAILABLE;  // dedicated lab servers only
    g_caps = static_cast<const KilnCapsApi*>(api->service(kstr(KILN_CAPS_SERVICE), 1));
    g_resolved = resolve();
    if (!g_resolved) {
        report(KILN_CAP_UNAVAILABLE, KILN_CAP_REASON_SYMBOL_MISSING, g_why_off);
        logf(KILN_LOG_INFO, "labbot: off (%s)", g_why_off.c_str());
    }
    info->on_ready = &on_ready;
    KilnHandle h = 0;
    const bool world_cleanup = api->subscribe_world(owner, &on_world, nullptr, &h) == KILN_OK && h;
    bool owner_cleanup = false;
    if (const auto* hooks = static_cast<const KilnHooksApi*>(api->service(kstr(KILN_HOOKS_SERVICE), 2));
        hooks && hooks->header.size >= offsetof(KilnHooksApi, subscribe_owner_retiring) + sizeof(void*) && hooks->subscribe_owner_retiring) {
        KilnHandle o = 0;
        owner_cleanup = hooks->subscribe_owner_retiring(owner, &on_owner_retiring, nullptr, &o) == KILN_OK && o;
    }
    if (g_saves_ok && (!world_cleanup || !owner_cleanup)) {
        g_saves_ok = false;
        g_saves_why = "the kept save cleanup callbacks could not be installed";
        logf(KILN_LOG_WARN, "labbot: saved rejoins off (%s)", g_saves_why.c_str());
    }
    return api->register_service(owner, kstr(KILN_LABBOT_SERVICE), &kTable);
}
