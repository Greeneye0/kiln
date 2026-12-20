// SPDX-License-Identifier: MIT
// Explicit fixture DLL for a disposable lab server: drives kiln.internal.rider_recovery.drill (registered only on a lab
// with the data switch file) from request lines a lab script writes to <kiln data>/rider-recovery-lab.request.
// Never built by default, never staged by a release.
#include <array>
#include <cstddef>
#include <cmath>
#include <cstdarg>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>
#include <string_view>

#include "../../../core/src/entity_stamp.h"
#include "../rider_landing.h"
#include "../rider_landing_checks.h"
#include "../rider_recovery_drill.h"
#include "../../../core/src/services/rider_realm.h"
#include "services/kiln_attachments.h"
#include "services/kiln_combat.h"
#include "services/kiln_labbot.h"
#include "services/kiln_spawn.h"
#include "services/kiln_world.h"

namespace {

using kw::landing::Candidate;
using kw::landing::Seam;

const KilnApi* api;
KilnOwner owner;
kiln::entitystamp::Source players;
const KilnWorldApi* world;
const KilnCombatApi* combat;
const KilnSpawnApi* spawner;
const KilnLabBotApi* bots;
const RiderRecoveryDrillApi* drill;
std::filesystem::path request_path;

void say(const char* fmt, ...) {
    char line[900];
    int n = std::snprintf(line, sizeof line, "rider-recovery-lab ");
    va_list args;
    va_start(args, fmt);
    std::vsnprintf(line + n, sizeof line - n, fmt, args);
    va_end(args);
    api->log(owner, KILN_LOG_INFO, {line, std::strlen(line)});
}

template <class T>
const T* service(std::string_view id, uint32_t version) {
    const auto* p = static_cast<const T*>(api->service({id.data(), id.size()}, version));
    return p && p->header.size >= sizeof(T) ? p : nullptr;
}

uint64_t step_now() {
    KilnTickInfo tick{sizeof(KilnTickInfo)};
    return api->tick_info(&tick) == KILN_OK ? tick.step : 0;
}

double meters(int64_t fixed) { return static_cast<double>(fixed) / 4294967296.0; }

struct Bot {
    uint32_t id = 0;
    KilnAttachmentKey key{};
};

bool bot_named(const std::string& name, Bot* out) {
    KilnLabBotInfo entries[KILN_LABBOT_MAX]{};
    for (auto& e : entries) e.size = sizeof e;
    uint32_t count = 0;
    if (!bots || bots->list(entries, KILN_LABBOT_MAX, &count) != KILN_OK) return false;
    for (uint32_t i = 0; i < count && i < KILN_LABBOT_MAX; ++i) {
        if (entries[i].phase != KILN_LABBOT_IN_GAME || name != entries[i].name || !entries[i].entity) continue;
        const auto session = world->game_world_session(KILN_WORLD_SERVER);
        KilnObjectRef ref{sizeof(KilnObjectRef)};
        uint64_t player = 0;
        if (world->entity_open(owner, 1, KILN_WORLD_SERVER, session, entries[i].entity, &ref) != KILN_OK ||
            !players.now(entries[i].entity, kiln::entitystamp::kPlayers, &player)) return false;
        out->id = entries[i].id;
        out->key = {entries[i].entity, ref.generation, session, player};
        return true;
    }
    return false;
}

// ---- seam rules: what the fixture does to the world at an exact point of a guarded move ----
enum class Act { Spawn, Destroy, Drop, Kill, Starve };
struct Rule {
    Seam event{};
    uint32_t nth = 0;  // 0: every time
    uint32_t seen = 0;
    Act act = Act::Spawn;
    std::string text;  // template name (Spawn) or bot name (Drop, Kill)
    KilnEntity target = 0;
    double offset[3]{};
};
std::array<Rule, 8> rules;
uint32_t rule_count = 0;

const char* seam_name(Seam e) {
    return e == Seam::Submitted ? "submitted" : e == Seam::Revalidated ? "revalidated" : e == Seam::Moved ? "moved" : "?";
}

void apply(Rule& r, const Candidate& c) {
    switch (r.act) {
    case Act::Spawn: {
        KilnSpawnRequest q{};
        q.size = sizeof q;
        q.flags = KILN_SPAWN_TRANSIENT;
        q.template_name = {r.text.data(), r.text.size()};
        q.position = {meters(c.feet[0]) + r.offset[0], meters(c.feet[1]) - kw::landing::kGroundGap + r.offset[1],
                      meters(c.feet[2]) + r.offset[2]};
        q.tag = {"rider-recovery-lab", 18};
        KilnEntity e = 0;
        const auto rc = spawner ? spawner->spawn_by(owner, &q, &e) : KILN_ERR_UNAVAILABLE;
        say("seam action spawn %s rc=%d entity=%u at=%.3f,%.3f,%.3f step=%llu", r.text.c_str(), rc, e, q.position.x,
            q.position.y, q.position.z, static_cast<unsigned long long>(step_now()));
        break;
    }
    case Act::Destroy: {
        const auto rc = spawner ? spawner->destroy_by(owner, r.target) : KILN_ERR_UNAVAILABLE;
        say("seam action destroy entity=%u rc=%d step=%llu", r.target, rc, static_cast<unsigned long long>(step_now()));
        break;
    }
    case Act::Drop: {
        Bot b{};
        const auto rc = bot_named(r.text, &b) ? bots->leave(b.id, KILN_LABBOT_LEAVE_DROP) : KILN_ERR_NOT_FOUND;
        say("seam action drop bot=%s rc=%d step=%llu", r.text.c_str(), rc, static_cast<unsigned long long>(step_now()));
        break;
    }
    case Act::Starve: {
        // The next r.target final revalidations refuse with OriginBudget (a transient refusal).
        const bool ok = drill->header.size >= offsetof(RiderRecoveryDrillApi, starve) + sizeof(drill->starve) && drill->starve;
        if (ok) drill->starve(static_cast<uint32_t>(r.target));
        say("seam action starve count=%u ok=%d step=%llu", static_cast<uint32_t>(r.target), ok ? 1 : 0,
            static_cast<unsigned long long>(step_now()));
        break;
    }
    case Act::Kill: {
        Bot b{};
        KilnDamageRequest q{};
        q.size = sizeof q;
        q.flags = KILN_DAMAGE_KILL;
        uint64_t hit = 0;
        KilnResult rc = KILN_ERR_NOT_FOUND;
        if (bot_named(r.text, &b)) {
            q.target = b.key.entity;
            rc = combat->damage(owner, &q, &hit);
        }
        say("seam action kill bot=%s rc=%d hit=%llu step=%llu", r.text.c_str(), rc, static_cast<unsigned long long>(hit),
            static_cast<unsigned long long>(step_now()));
        break;
    }
    }
}

void on_seam(Seam event, const Candidate& c, void*) {
    say("seam %s rider=%u route=%u feet=%.3f,%.3f,%.3f voxel=%d prop=%d step=%llu", seam_name(event), c.rider.entity,
        static_cast<unsigned>(c.route), meters(c.feet[0]), meters(c.feet[1]), meters(c.feet[2]), c.voxel_support,
        c.prop_support, static_cast<unsigned long long>(step_now()));
    for (uint32_t i = 0; i < rule_count; ++i) {
        auto& r = rules[i];
        if (r.event != event) continue;
        ++r.seen;
        if (!r.nth || r.seen == r.nth) apply(r, c);
    }
}

// ---- watched recoveries and hits ----
struct Watch {
    KilnHandle token = 0;
    uint32_t outcome = 99, moves = 99;
    bool faulted = false;
};
std::array<Watch, 64> watches;
struct Hit {
    uint64_t id = 0;
    uint32_t request = 0;
};
std::array<Hit, 16> hits;

void watch(KilnHandle token) {
    for (auto& w : watches)
        if (!w.token) {
            w = {token};
            return;
        }
}

const char* outcome_name(uint32_t o) {
    static constexpr const char* names[] = {"None", "Standing", "Ended", "LateStanding", "Stranded", "Released"};
    return o < 6 ? names[o] : "?";
}

void poll_watches() {
    for (auto& w : watches) {
        if (!w.token) continue;
        uint32_t moves = 0;
        const auto o = drill->outcome(w.token, &moves);
        const bool faulted = drill->faulted();
        if (o == w.outcome && moves == w.moves && faulted == w.faulted) continue;
        w.outcome = o, w.moves = moves, w.faulted = faulted;
        say("outcome token=%llu outcome=%s moves=%u faulted=%d step=%llu", static_cast<unsigned long long>(w.token),
            outcome_name(o), moves, faulted, static_cast<unsigned long long>(step_now()));
    }
    for (auto& h : hits) {
        if (!h.id) continue;
        KilnHitStatus s{sizeof(KilnHitStatus)};
        if (combat->hit_status(h.id, &s) != KILN_OK || s.state == KILN_HIT_QUEUED) continue;
        say("%u hit state=%u before=%d after=%d killing=%d steps=%u", h.request, s.state, s.health_before, s.health_after,
            s.killing_blow, s.steps);
        h = {};
    }
}

// ---- riders of real (admitted) rides: their recovery tokens are watched as soon as admission creates them ----
std::array<std::string, 4> riders;

void poll_riders() {
    const bool has = drill->header.size >= offsetof(RiderRecoveryDrillApi, rider_token) + sizeof(drill->rider_token) &&
                     drill->rider_token;
    for (const auto& name : riders) {
        Bot b{};
        if (name.empty() || !has || !bot_named(name, &b)) continue;
        const KilnHandle token = drill->rider_token(&b.key);
        if (!token) continue;
        bool known = false;
        for (const auto& w : watches) known |= w.token == token;
        if (known) continue;
        watch(token);
        say("rider name=%s entity=%u token=%llu step=%llu", name.c_str(), b.key.entity,
            static_cast<unsigned long long>(token), static_cast<unsigned long long>(step_now()));
    }
}

// The server world's entity count (the origin scanner refuses above its own limit).
uint32_t entities() {
    return world && world->header.size >= offsetof(KilnWorldApi, entity_count) + sizeof(world->entity_count) &&
                   world->entity_count
               ? world->entity_count()
               : 0;
}

void probe(uint32_t request, const Bot& b, uint32_t mode) {
    kw::landing::Probe p{};
    const char* why = "";
    const auto v = drill->probe(&b.key, mode, &p, &why);
    static constexpr const char* verdicts[] = {"Clear", "Blocked", "Pending", "Unresolved"};
    if (mode) {
        say("%u probe mode=%u verdict=%s why=%s entities=%u", request, mode, v < 4 ? verdicts[v] : "?", why, entities());
        return;
    }
    say("%u probe mode=0 verdict=%s why=%s here=%.3f,%.3f,%.3f set=%u contact=%u walkable=%u spheroid=%u pspheroid=%u "
        "emergency=%u prevent=%u distance=%.3f stuck=%.3f attach=%u grounded=%d falling=%d dead=%d origin=%u/%u volume=%u "
        "entities=%u",
        request, v < 4 ? verdicts[v] : "?", why, p.here.x, p.here.y, p.here.z, p.result_set, p.contact, p.walkable,
        p.spheroid, p.player_spheroid, p.emergency, p.prevent_fall, p.ground_distance, p.stuck_timer, p.attachment,
        static_cast<int>(p.state & 1), static_cast<int>((p.state >> 32) & 1), static_cast<int>((p.state >> 7) & 1),
        p.origin_checked, p.origin_hit, p.volume_checked, entities());
}

// ---- spawn watches ----
// reg: a prop spawned 3 m from the bot; each step the pre-move collider check on that spot until it reports the prop
// (the collider registration latency), and the pre-move origin check once on the first step.
// into: a prop spawned into or beside the bot; each step a native verification of the bot (what the resolver does).
struct SpawnWatch {
    bool active = false, into = false;
    uint32_t request = 0;
    Bot bot{};
    uint64_t start = 0, limit = 0;
    KilnEntity entity = 0;
} spawned;

void poll_spawn(uint64_t step) {
    if (!spawned.active || step <= spawned.start) return;
    kw::landing::Probe p{};
    const char* why = "";
    const auto n = static_cast<unsigned long long>(step - spawned.start);
    if (!spawned.into) {
        if (n == 1) {
            const char* owhy = "";
            const auto o = drill->probe(&spawned.bot.key, 7, &p, &owhy);
            say("%u origin entity=%u verdict=%u why=%s steps=%llu", spawned.request, spawned.entity, o, owhy, n);
        }
        const auto v = drill->probe(&spawned.bot.key, 6, &p, &why);
        if (v == static_cast<uint32_t>(kw::landing::Verdict::Blocked) || n >= spawned.limit) {
            say("%u registration entity=%u verdict=%u why=%s steps=%llu", spawned.request, spawned.entity, v, why, n);
            spawned.active = false;
        }
        return;
    }
    const auto v = drill->probe(&spawned.bot.key, 0, &p, &why);
    say("%u trace n=%llu verdict=%u why=%s y=%.3f set=%u contact=%u walk=%u sph=%u psph=%u emer=%u dist=%.3f "
        "stuck=%.3f attach=%u state=%u", spawned.request, n, v, why, p.here.y, p.result_set, p.contact, p.walkable,
        p.spheroid, p.player_spheroid, p.emergency, p.ground_distance, p.stuck_timer, p.attachment, p.state);
    if (n >= spawned.limit) spawned.active = false;
}

// ---- requests ----
void run(uint32_t request, std::istringstream& in, const std::string& cmd) {
    std::string name;
    Bot b{};
    if (cmd == "start") {
        uint32_t attached = 0;
        in >> name >> attached;
        if (!bot_named(name, &b)) return say("%u error no bot %s", request, name.c_str());
        KilnHandle token = 0;
        const auto rc = drill->start(&b.key, attached, &token);
        say("%u start rc=%d token=%llu rider=%u gen=%u session=%llu step=%llu entities=%u", request, rc,
            static_cast<unsigned long long>(token), b.key.entity, b.key.generation,
            static_cast<unsigned long long>(b.key.player_session), static_cast<unsigned long long>(step_now()), entities());
        if (rc == KILN_OK) watch(token);
    } else if (cmd == "exit" || cmd == "detached" || cmd == "outcome") {
        unsigned long long token = 0;
        uint32_t reason = KILN_ATTACH_FORCED;
        in >> token >> reason;
        if (cmd == "outcome") {
            uint32_t moves = 0;
            const auto o = drill->outcome(token, &moves);
            return say("%u outcome token=%llu outcome=%s moves=%u faulted=%d", request, token, outcome_name(o), moves,
                       drill->faulted());
        }
        const auto rc = cmd == "exit" ? drill->exit(token, reason) : drill->detached(token);
        say("%u %s token=%llu reason=%u rc=%d step=%llu", request, cmd.c_str(), token, cmd == "exit" ? reason : 0, rc,
            static_cast<unsigned long long>(step_now()));
    } else if (cmd == "reset") {
        const auto rc = drill->reset();  // before reading the seal (argument order is unspecified)
        say("%u reset rc=%d faulted=%d", request, rc, drill->faulted());
    } else if (cmd == "faulted") {
        say("%u faulted=%d", request, drill->faulted());
    } else if (cmd == "rule") {
        // rule <submitted|revalidated|moved> <nth> spawn <template> <dx> <dy> <dz> | destroy <entity> | drop <bot> | kill <bot>
        std::string event, act;
        Rule r{};
        in >> event >> r.nth >> act;
        r.event = event == "submitted" ? Seam::Submitted : event == "revalidated" ? Seam::Revalidated : Seam::Moved;
        if (act == "spawn") r.act = Act::Spawn, in >> r.text >> r.offset[0] >> r.offset[1] >> r.offset[2];
        else if (act == "destroy") r.act = Act::Destroy, in >> r.target;
        else if (act == "drop") r.act = Act::Drop, in >> r.text;
        else if (act == "kill") r.act = Act::Kill, in >> r.text;
        else if (act == "starve") r.act = Act::Starve, in >> r.target;
        else return say("%u error rule action %s", request, act.c_str());
        if (rule_count == rules.size()) return say("%u error too many rules", request);
        rules[rule_count++] = r;
        say("%u rule %s nth=%u %s %s", request, event.c_str(), r.nth, act.c_str(), r.text.c_str());
    } else if (cmd == "clear") {
        rule_count = 0;
        rules = {};
        say("%u rules cleared", request);
    } else if (cmd == "realm") {
        // realm <bot>: the lab's key against the attachment service's, and the rider realm proof for each
        in >> name;
        if (!bot_named(name, &b)) return say("%u error no bot %s", request, name.c_str());
        const auto* att = service<KilnAttachmentsApi>(KILN_ATTACHMENTS_SERVICE, KILN_ATTACHMENTS_VERSION);
        const auto* realm = service<KilnRiderRealmApi>(KILN_RIDER_REALM_SERVICE, KILN_RIDER_REALM_VERSION);
        KilnAttachmentKey open{};
        const auto rc = att && att->open ? att->open(owner, b.key.entity, &open) : -1;
        uint32_t r1 = 99, r2 = 99;
        const bool lab_ok = realm && realm->resolve(&b.key, &r1);
        const bool open_ok = realm && rc == KILN_OK && realm->resolve(&open, &r2);
        KilnTickInfo t{};
        t.size = sizeof t;
        api->tick_info(&t);
        say("%u realm lab=%u/%u/%llx/%llx open rc=%d %u/%u/%llx/%llx resolve lab=%d(%u) open=%d(%u) step=%llu world=%u",
            request, b.key.entity, b.key.generation, static_cast<unsigned long long>(b.key.world),
            static_cast<unsigned long long>(b.key.player_session), rc, open.entity, open.generation,
            static_cast<unsigned long long>(open.world), static_cast<unsigned long long>(open.player_session),
            lab_ok, r1, open_ok, r2, static_cast<unsigned long long>(t.step), t.world_kind);
    } else if (cmd == "probe") {
        uint32_t mode = 0;
        in >> name >> mode;
        if (!bot_named(name, &b)) return say("%u error no bot %s", request, name.c_str());
        probe(request, b, mode);
    } else if (cmd == "damage") {
        int32_t amount = 0;
        in >> name >> amount;
        if (!bot_named(name, &b)) return say("%u error no bot %s", request, name.c_str());
        KilnDamageRequest q{};
        q.size = sizeof q;
        q.target = b.key.entity;
        q.amount = amount;
        uint64_t hit = 0;
        const auto rc = combat->damage(owner, &q, &hit);
        say("%u damage rc=%d hit=%llu", request, rc, static_cast<unsigned long long>(hit));
        if (rc == KILN_OK && hit)
            for (auto& h : hits)
                if (!h.id) {
                    h = {hit, request};
                    break;
                }
    } else if (cmd == "regwatch" || cmd == "intowatch") {
        // regwatch <bot> <template> <steps>: spawn 3 m along +x at the bot's feet; intowatch <bot> <template> <dx> <dy>
        // <dz> <steps>: spawn at the bot's feet + offset and trace the bot's native verification every step
        std::string tmpl;
        double d[3]{3.0, 0.0, 0.0};
        uint64_t limit = 0;
        in >> name >> tmpl;
        if (cmd == "intowatch") in >> d[0] >> d[1] >> d[2];
        in >> limit;
        KilnVec3 at{};
        if (!bot_named(name, &b) || world->position(b.key.entity, &at) != KILN_OK)
            return say("%u error no bot %s", request, name.c_str());
        KilnSpawnRequest q{};
        q.size = sizeof q;
        q.flags = KILN_SPAWN_TRANSIENT;
        q.template_name = {tmpl.data(), tmpl.size()};
        q.position = {at.x + d[0], at.y - kw::landing::kGroundGap + d[1], at.z + d[2]};
        q.tag = {"rider-recovery-lab", 18};
        KilnEntity e = 0;
        const auto rc = spawner->spawn_by(owner, &q, &e);
        spawned = {rc == KILN_OK, cmd == "intowatch", request, b, step_now(), limit, e};
        say("%u %s spawn rc=%d entity=%u step=%llu", request, cmd.c_str(), rc, e,
            static_cast<unsigned long long>(step_now()));
    } else if (cmd == "watchrider") {
        // watchrider <bot>: follow the recovery token of the bot's admitted rides (logged as "rider name=..."), and
        // their outcomes as "outcome token=..."
        in >> name;
        for (auto& r : riders)
            if (r.empty() || r == name) {
                r = name;
                return say("%u watchrider %s", request, name.c_str());
            }
        say("%u error too many riders", request);
    } else if (cmd == "health") {
        in >> name;
        if (!bot_named(name, &b)) return say("%u error no bot %s", request, name.c_str());
        KilnHealth hp{sizeof(KilnHealth)};
        const auto rc = combat->health(b.key.entity, &hp);
        say("%u health rc=%d current=%d max=%d dead=%u invulnerable=%u", request, rc, hp.current, hp.max, hp.dead,
            hp.invulnerable);
    } else {
        say("%u error unknown %s", request, cmd.c_str());
    }
}

void read_requests() {
    std::error_code ec;
    if (!std::filesystem::is_regular_file(request_path, ec)) return;
    std::ifstream file(request_path);
    std::stringstream all;
    all << file.rdbuf();
    file.close();
    std::filesystem::remove(request_path, ec);
    std::string line;
    while (std::getline(all, line)) {
        std::istringstream in(line);
        uint32_t request = 0;
        std::string cmd;
        if (!(in >> request >> cmd)) continue;
        run(request, in, cmd);
    }
}

bool ready = false;

void KILN_CALL pre(const KilnTickInfo* tick, void*) {
    if (!tick || tick->world_kind != KILN_WORLD_SERVER) return;
    if (!ready) {
        world = service<KilnWorldApi>(KILN_WORLD_SERVICE, 4);
        combat = service<KilnCombatApi>(KILN_COMBAT_SERVICE, KILN_COMBAT_VERSION);
        spawner = static_cast<const KilnSpawnApi*>(api->service({KILN_SPAWN_SERVICE, sizeof(KILN_SPAWN_SERVICE) - 1}, 1));
        bots = service<KilnLabBotApi>(KILN_LABBOT_SERVICE, KILN_LABBOT_VERSION);
        drill = service<RiderRecoveryDrillApi>(kRiderRecoveryDrillService, kRiderRecoveryDrillVersion);
        if (!world || !combat || !spawner || !bots || !drill) return;
        drill->seam(&on_seam, nullptr);
        ready = true;
        say("ready: drill v%u, request file %s", kRiderRecoveryDrillVersion, request_path.string().c_str());
    }
    poll_riders();
    poll_watches();
    poll_spawn(tick->step);
    if (tick->step % 4 == 0) read_requests();
}

}  // namespace

extern "C" KILN_EXPORT KilnResult KILN_CALL kiln_plugin_main(const KilnApi* host, KilnOwner id, KilnPluginInfo* info) {
    if (host->side() != KILN_SIDE_SERVER) return KILN_ERR_UNAVAILABLE;
    api = host;
    owner = id;
    players.init(api);
    info->id = {"kiln.rider-recovery-lab", 23};
    info->version = {"1", 1};
    char buf[1024];
    size_t n = 0;
    if (api->path(KILN_PATH_DATA, buf, sizeof buf, &n) != KILN_OK || !n || n > sizeof buf) return KILN_ERR_UNAVAILABLE;
    request_path = std::filesystem::path(std::u8string(reinterpret_cast<const char8_t*>(buf), n)) / "rider-recovery-lab.request";
    // Subscribe at ready, after every service's init: kiln.world's Pre (it opens the rider realm proofs for the step)
    // must run before this Pre, because tick subscribers run in subscription order.
    if (info->size < offsetof(KilnPluginInfo, on_ready) + sizeof(info->on_ready)) return KILN_ERR_UNAVAILABLE;
    info->on_ready = [](void*) {
        KilnHandle sub = 0;
        if (api->subscribe_tick(owner, KILN_TICK_PRE, &pre, nullptr, &sub) != KILN_OK) say("no tick subscription");
    };
    return KILN_OK;
}
