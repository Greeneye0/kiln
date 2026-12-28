// SPDX-License-Identifier: MIT
// gate: binder hosted (queued environment observations supplied entirely by kiln.combat)
#include "emf_internal.h"
#include <algorithm>
namespace kemf {
namespace {
std::mutex bind_mutex, queue_mutex;
KilnHandle subscription = 0;
bool stopping = false;
struct Pending {
    EmfWorld *world;
    KilnEnvironmentDamage damage;
};
std::vector<Pending> pending;
uint32_t session() {
    KilnSessionInfo info{};
    info.size = sizeof info;
    return g_api && g_api->session && g_api->session(&info) == KILN_OK ? info.sessions[KILN_WORLD_SERVER] : 0;
}
void KILN_CALL observed(const KilnEnvironmentDamage *event, void *) {
    if (!event || event->size < sizeof *event || event->kind < 1 || event->kind > 4 || !event->session ||
        event->session != session())
        return;
    auto *w = reinterpret_cast<EmfWorld *>(g_api->world(KILN_WORLD_SERVER));
    if (!w)
        return;
    std::lock_guard lock(queue_mutex);
    pending.push_back({w, *event});
}
} // namespace
void environment_hits_bind() {
    std::lock_guard lock(bind_mutex);
    if (stopping || subscription)
        return;
    if (!S.combat ||
        S.combat->header.size <
            offsetof(KilnCombatApi, environment_unsubscribe) + sizeof(S.combat->environment_unsubscribe) ||
        !S.combat->environment_subscribe || !S.combat->environment_unsubscribe)
        return;
    const auto rc = S.combat->environment_subscribe(g_owner, &observed, nullptr, &subscription);
    if (rc != KILN_OK)
        subscription = 0;
}
void environment_hits_after_step(EmfWorld *w, uint8_t kind) {
    if (kind != EMF_WORLD_SERVER)
        return;
    if(!hits_observing()){environment_hits_world_stopping();return;}
    environment_hits_bind(); // retry after a service or world finished starting
    std::vector<Pending> work;
    {
        std::lock_guard lock(queue_mutex);
        work.swap(pending);
    }
    const auto current = session();
    for (const auto &p : work) {
        const auto &e = p.damage;
        if (p.world != w || !current || e.session != current)
            continue;
        EmfHit h{};
        h.size = sizeof h;
        h.kind = static_cast<uint8_t>(e.kind);
        h.target = h.part = e.entity;
        h.amount = e.amount;
        h.health_before = e.health_before;
        h.health_after = std::max(0, e.health_after);
        if (e.flags & KILN_ENV_DAMAGE_KILLED)
            h.flags |= EMF_HIT_KILLED;
        if (e.flags & KILN_ENV_DAMAGE_INSTANT)
            h.flags |= EMF_HIT_INSTANT;
        // EMF resolves the target's position at delivery, not on the impact worker.
        KilnVec3 pos{};
        if (S.world && S.world->header.size >= offsetof(KilnWorldApi, position) + sizeof(S.world->position) &&
            S.world->position && S.world->position(e.entity, &pos) == KILN_OK) {
            h.position[0] = static_cast<float>(pos.x);
            h.position[1] = static_cast<float>(pos.y);
            h.position[2] = static_cast<float>(pos.z);
        }
        hits_deliver(w, h);
    }
}
void environment_hits_world_stopping() {
    std::lock_guard lock(queue_mutex);
    pending.clear();
}
void environment_hits_shutdown() {
    KilnHandle h = 0;
    {
        std::lock_guard lock(bind_mutex);
        stopping = true;
        h = subscription;
        subscription = 0;
    }
    if (h && S.combat && S.combat->environment_unsubscribe){
        const auto rc=S.combat->environment_unsubscribe(g_owner,h);
        // NOT_FOUND: at the end of the process the combat service has let go of every subscription before EMF does
        if(rc!=KILN_OK&&rc!=KILN_ERR_NOT_FOUND)logf(KILN_LOG_ERROR,"environment hit subscription could not drain (%d)",rc);
    }
    environment_hits_world_stopping();
}
} // namespace kemf
