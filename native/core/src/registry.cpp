// SPDX-License-Identifier: MIT
#include "registry.h"

#include <cstring>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>

#include "guard.h"
#include "log.h"
#include "tick_hold.h"

namespace kiln::hooks::seh {
// hooks_seh.cpp: the observer call under a structured-exception guard (false = it faulted).
bool call_owner_retiring(void(KILN_CALL* fn)(KilnOwner, void*), KilnOwner retiring, void* user, unsigned long* code);
}  // namespace kiln::hooks::seh

namespace kiln::reg {
namespace {

struct RetiringSub {
    KilnHandle handle;
    KilnOwner owner;  // the observer
    OwnerRetiringFn fn;
    void* user;
    std::atomic<bool> live{true};
    bool suspended = false;  // under g_mutex
};

struct Task {
    KilnOwner owner;
    KilnTaskFn fn;
    void* user;
};

std::mutex g_mutex;
std::unordered_map<KilnOwner, std::string> g_owners;  // live owners
std::unordered_set<KilnOwner> g_host_owners;          // the live ones owner_create_managed_host made
std::unordered_set<KilnOwner> g_host_made;            // every one it made, also once revoked (ids are never reused)
std::unordered_set<KilnOwner> g_external_owners;      // the live ones owner_create_external made
std::unordered_map<KilnOwner, uint32_t> g_grants;     // KILN_OWNER_GRANT_* of live owners that hold any
KilnOwner g_next_owner = 1;
KilnHandle g_next_handle = 1;
std::vector<std::shared_ptr<TickSub>> g_tick[2];
std::vector<std::shared_ptr<LogSub>> g_log;
std::atomic<uint64_t> g_version{1};
std::atomic<size_t> g_log_count{0};
std::vector<std::shared_ptr<RetiringSub>> g_retiring;  // under g_mutex

struct ReloadWatch {
    KilnOwner observer;
    KilnOwnerReloadFn fn;
    void* user;
};
std::vector<ReloadWatch> g_reload_watches;

KilnResult KILN_CALL watch_reload(KilnOwner observer, KilnOwnerReloadFn fn, void* user) {
    if (!observer || !fn) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (!g_owners.count(observer)) return KILN_ERR_REVOKED;
    g_reload_watches.push_back({observer, fn, user});
    return KILN_OK;
}

void notify_reload(KilnOwner owner, uint32_t event) {
    std::vector<ReloadWatch> watches;
    {
        std::lock_guard lock(g_mutex);
        watches = g_reload_watches;
    }
    for (const auto& w : watches)
        if (owner_alive(w.observer)) w.fn(owner, event, w.user);
}

std::mutex g_task_mutex;
std::vector<Task> g_tasks;
std::unordered_set<KilnOwner> g_suspended_task_owners;  // under g_task_mutex

void bump() { g_version.fetch_add(1, std::memory_order_acq_rel); }

}  // namespace

KilnOwner owner_create(std::string_view id) {
    std::lock_guard lock(g_mutex);
    const KilnOwner o = g_next_owner++;
    g_owners.emplace(o, std::string(id));
    return o;
}

KilnOwner owner_create_managed_host(std::string_view id) {
    std::lock_guard lock(g_mutex);
    const KilnOwner o = g_next_owner++;
    g_owners.emplace(o, std::string(id));
    g_host_owners.insert(o);
    g_host_made.insert(o);
    return o;
}

bool owner_managed_host(KilnOwner owner) {
    std::lock_guard lock(g_mutex);
    return g_host_owners.count(owner) != 0;
}

bool owner_made_by_managed_host(KilnOwner owner) {
    if (owner == 0) return false;
    std::lock_guard lock(g_mutex);
    return g_host_made.count(owner) != 0;
}

KilnOwner owner_create_external(std::string_view id) {
    std::lock_guard lock(g_mutex);
    const KilnOwner o = g_next_owner++;
    g_owners.emplace(o, std::string(id));
    g_external_owners.insert(o);
    return o;
}

bool owner_external(KilnOwner owner) {
    std::lock_guard lock(g_mutex);
    return g_external_owners.count(owner) != 0;
}

std::string owner_name(KilnOwner owner) {
    if (owner == 0) return "kiln";
    std::lock_guard lock(g_mutex);
    auto it = g_owners.find(owner);
    return it == g_owners.end() ? "(revoked)" : it->second;
}

bool owner_alive(KilnOwner owner) {
    if (owner == 0) return true;
    std::lock_guard lock(g_mutex);
    return g_owners.count(owner) != 0;
}

KilnOwner owner_find(std::string_view id) {
    if (id.empty()) return 0;
    std::lock_guard lock(g_mutex);
    KilnOwner best = 0;  // owner numbers only grow: the highest is the newest
    for (const auto& [o, name] : g_owners)
        if (o > best && name == id) best = o;
    return best;
}

void owner_revoke(KilnOwner owner) {
    if (owner == 0) return;
    size_t removed = 0;
    std::vector<std::shared_ptr<RetiringSub>> observers;  // called below, outside the locks
    {
        std::lock_guard lock(g_mutex);
        // Invalidate positive owner and service lookups before removing the
        // owner. A miss for this revision must reacquire g_mutex, so it sees
        // the completed retirement even if task cleanup has to wait.
        bump();
        const bool was_alive = g_owners.erase(owner) != 0;
        g_host_owners.erase(owner);
        g_external_owners.erase(owner);
        g_grants.erase(owner);  // grants go with the owner
        std::erase_if(g_reload_watches, [owner](const auto& w) { return w.observer == owner; });
        std::erase_if(g_retiring, [&](const std::shared_ptr<RetiringSub>& s) {
            if (s->owner != owner) return false;
            s->live.store(false, std::memory_order_release);
            ++removed;
            return true;
        });
        if (was_alive) observers = g_retiring;  // a second revoke of the same owner tells nobody again
        for (auto& list : g_tick) {
            std::erase_if(list, [&](const std::shared_ptr<TickSub>& s) {
                if (s->owner != owner) return false;
                s->live.store(false, std::memory_order_release);
                ++removed;
                return true;
            });
        }
        std::erase_if(g_log, [&](const std::shared_ptr<LogSub>& s) {
            if (s->owner != owner) return false;
            s->live.store(false, std::memory_order_release);
            ++removed;
            return true;
        });
        g_log_count.store(g_log.size());
    }
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.erase(owner);
        std::erase_if(g_tasks, [&](const Task& t) { return t.owner == owner; });
    }
    KLOG_D("owner %llu revoked (%zu subscriptions)", static_cast<unsigned long long>(owner), removed);
    for (const auto& s : observers) {
        if (!s->live.load(std::memory_order_acquire)) continue;  // unsubscribed (perhaps by an earlier callback)
        unsigned long code = 0;
        if (hooks::seh::call_owner_retiring(s->fn, owner, s->user, &code)) continue;
        KLOG_E("an owner-retiring observer of owner %llu faulted (0x%08lx) and was removed",
               static_cast<unsigned long long>(s->owner), code);
        remove_owner_retiring(s->handle);
    }
}

size_t suspend_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    size_t paused = 0;
    {
        std::lock_guard lock(g_mutex);
        for (auto& list : g_tick) {
            for (const auto& s : list) {
                if (s->owner == owner && s->live.load(std::memory_order_acquire)) {
                    s->suspended = true;
                    s->live.store(false, std::memory_order_release);
                    ++paused;
                }
            }
        }
        for (const auto& s : g_log) {
            if (s->owner == owner && s->live.load(std::memory_order_acquire)) {
                s->suspended = true;
                s->live.store(false, std::memory_order_release);
                ++paused;
            }
        }
        for (const auto& s : g_retiring) {
            if (s->owner == owner && s->live.exchange(false, std::memory_order_acq_rel)) {
                s->suspended = true;
                ++paused;
            }
        }
        if (paused) bump();
    }
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.insert(owner);
    }
    notify_reload(owner, KILN_OWNER_PAUSE);
    return paused;
}

size_t resume_owner(KilnOwner owner) {
    if (owner == 0) return 0;
    size_t restored = 0;
    {
        std::lock_guard lock(g_mutex);
        for (auto& list : g_tick) {
            for (const auto& s : list) {
                if (s->owner == owner && s->suspended) {
                    s->suspended = false;
                    s->live.store(true, std::memory_order_release);
                    ++restored;
                }
            }
        }
        for (const auto& s : g_log) {
            if (s->owner == owner && s->suspended) {
                s->suspended = false;
                s->live.store(true, std::memory_order_release);
                ++restored;
            }
        }
        for (const auto& s : g_retiring) {
            if (s->owner == owner && s->suspended) {
                s->suspended = false;
                s->live.store(true, std::memory_order_release);
                ++restored;
            }
        }
        if (restored) bump();
    }
    {
        std::lock_guard lock(g_task_mutex);
        g_suspended_task_owners.erase(owner);
    }
    notify_reload(owner, KILN_OWNER_RESUME);
    return restored;
}

void commit_suspended_owner(KilnOwner owner) {
    if (owner == 0) return;
    {
        std::lock_guard lock(g_task_mutex);
        std::erase_if(g_tasks, [owner](const Task& task) { return task.owner == owner; });
        g_suspended_task_owners.erase(owner);
    }
    notify_reload(owner, KILN_OWNER_DISCARD);
}

KilnResult owner_grant(KilnOwner owner, uint32_t grants) {
    if (owner == 0 || grants == 0 || (grants & ~static_cast<uint32_t>(KILN_OWNER_GRANTS_KNOWN)) != 0)
        return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (!g_owners.count(owner)) return KILN_ERR_REVOKED;
    g_grants[owner] |= grants;
    return KILN_OK;
}

KilnResult owner_grants(KilnOwner owner, uint32_t* out) {
    if (owner == 0 || !out) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (!g_owners.count(owner)) return KILN_ERR_REVOKED;
    const auto it = g_grants.find(owner);
    *out = it == g_grants.end() ? 0u : it->second;
    return KILN_OK;
}

namespace {
KilnResult KILN_CALL api_owner_grant(KilnOwner owner, uint32_t grants) { return owner_grant(owner, grants); }
KilnResult KILN_CALL api_owner_grants(KilnOwner owner, uint32_t* out) { return owner_grants(owner, out); }
KilnResult KILN_CALL api_owner_id(KilnOwner owner, char* buf, size_t cap, size_t* out_len) {
    if (owner == 0 || (!buf && cap)) return KILN_ERR_INVALID_ARGUMENT;
    // Take one snapshot. A revoke between owner_alive and owner_name would return the log placeholder
    // "(revoked)" as a successful ID, e.g. for a native mod registering a HUD panel.
    std::string id;
    {
        std::lock_guard lock(g_mutex);
        const auto it = g_owners.find(owner);
        if (it == g_owners.end()) return KILN_ERR_REVOKED;
        id = it->second;
    }
    if (out_len) *out_len = id.size();
    if (cap) {
        const size_t n = id.size() < cap - 1 ? id.size() : cap - 1;
        std::memcpy(buf, id.data(), n);
        buf[n] = 0;
    }
    return id.size() + 1 > cap ? KILN_ERR_BUFFER_TOO_SMALL : KILN_OK;
}
uint32_t KILN_CALL api_owner_managed_host(KilnOwner owner) { return owner_made_by_managed_host(owner) ? 1u : 0u; }
const KilnOwnersInternalApi g_owners_internal = {
    {sizeof(KilnOwnersInternalApi), KILN_OWNERS_INTERNAL_VERSION}, &api_owner_grant, &api_owner_grants, &api_owner_id,
    &api_owner_managed_host, &watch_reload};
}  // namespace

const KilnOwnersInternalApi* owners_internal_table() { return &g_owners_internal; }

KilnResult add_owner_retiring(KilnOwner observer, OwnerRetiringFn fn, void* user, KilnHandle* out) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (observer != 0 && !g_owners.count(observer)) return KILN_ERR_REVOKED;
    auto s = std::make_shared<RetiringSub>();
    s->handle = g_next_handle++;
    s->owner = observer;
    s->fn = fn;
    s->user = user;
    g_retiring.push_back(s);
    if (out) *out = s->handle;
    return KILN_OK;
}

KilnResult remove_owner_retiring(KilnHandle handle) {
    std::lock_guard lock(g_mutex);
    const size_t n = std::erase_if(g_retiring, [&](const std::shared_ptr<RetiringSub>& s) {
        if (s->handle != handle) return false;
        s->live.store(false, std::memory_order_release);
        return true;
    });
    return n ? KILN_OK : KILN_ERR_NOT_FOUND;
}

size_t owner_retiring_count() {
    std::lock_guard lock(g_mutex);
    return g_retiring.size();
}

KilnResult add_tick(KilnOwner owner, int phase, KilnTickFn fn, void* user, KilnHandle* out) {
    if (!fn || (phase != KILN_TICK_PRE && phase != KILN_TICK_POST)) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    std::string_view owner_id = "kiln";
    if (owner != 0) {
        const auto it = g_owners.find(owner);
        if (it == g_owners.end()) return KILN_ERR_REVOKED;
        owner_id = it->second;
    }
    auto s = std::make_shared<TickSub>();
    s->handle = g_next_handle++;
    s->owner = owner;
    s->phase = phase;
    s->fn = fn;
    s->user = user;
    s->hold_label = tick::hold::format_sub_hold_label(owner_id);
    g_tick[phase].push_back(s);
    if (out) *out = s->handle;
    bump();
    return KILN_OK;
}

KilnResult add_log(KilnOwner owner, KilnLogLineFn fn, void* user, KilnHandle* out) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    std::lock_guard lock(g_mutex);
    if (owner != 0 && !g_owners.count(owner)) return KILN_ERR_REVOKED;
    auto s = std::make_shared<LogSub>();
    s->handle = g_next_handle++;
    s->owner = owner;
    s->fn = fn;
    s->user = user;
    g_log.push_back(s);
    g_log_count.store(g_log.size());
    if (out) *out = s->handle;
    bump();
    return KILN_OK;
}

KilnResult remove(KilnHandle handle) {
    bool found = false;
    {
        std::lock_guard lock(g_mutex);
        for (auto& list : g_tick) {
            std::erase_if(list, [&](const std::shared_ptr<TickSub>& s) {
                if (s->handle != handle) return false;
                s->live.store(false, std::memory_order_release);
                found = true;
                return true;
            });
        }
        std::erase_if(g_log, [&](const std::shared_ptr<LogSub>& s) {
            if (s->handle != handle) return false;
            s->live.store(false, std::memory_order_release);
            found = true;
            return true;
        });
        g_log_count.store(g_log.size());
    }
    if (found) bump();
    return found ? KILN_OK : KILN_ERR_NOT_FOUND;
}

uint64_t version() { return g_version.load(std::memory_order_acquire); }

std::vector<std::shared_ptr<TickSub>> tick_subs(int phase, KilnHandle* out_next_handle) {
    std::lock_guard lock(g_mutex);
    if (out_next_handle) *out_next_handle = g_next_handle;
    return g_tick[phase];
}

bool has_tick_sub(KilnHandle handle, int phase) {
    if (handle == 0 || (phase != KILN_TICK_PRE && phase != KILN_TICK_POST)) return false;
    std::lock_guard lock(g_mutex);
    for (const auto& s : g_tick[phase]) {
        if (s->handle == handle && s->live.load(std::memory_order_acquire)) return true;
    }
    return false;
}

std::vector<std::shared_ptr<LogSub>> log_subs() {
    std::lock_guard lock(g_mutex);
    return g_log;
}

bool log_subs_empty_hint() { return g_log_count.load(std::memory_order_relaxed) == 0; }

size_t tick_sub_count(int phase) {
    std::lock_guard lock(g_mutex);
    return g_tick[phase].size();
}

KilnResult post(KilnOwner owner, KilnTaskFn fn, void* user) {
    if (!fn) return KILN_ERR_INVALID_ARGUMENT;
    if (!owner_alive(owner)) return KILN_ERR_REVOKED;
    std::lock_guard lock(g_task_mutex);
    g_tasks.push_back(Task{owner, fn, user});
    return KILN_OK;
}

size_t drain_posts() {
    std::vector<Task> tasks;
    {
        std::lock_guard lock(g_task_mutex);
        if (g_tasks.empty()) return 0;
        if (g_suspended_task_owners.empty()) {
            tasks.swap(g_tasks);
        } else {
            std::vector<Task> kept;
            for (Task& t : g_tasks) {
                if (g_suspended_task_owners.count(t.owner) != 0) kept.push_back(t);
                else tasks.push_back(t);
            }
            g_tasks.swap(kept);
        }
    }
    if (tasks.empty()) return 0;
    for (const Task& t : tasks) {
        if (!owner_alive(t.owner)) continue;
        unsigned long code = 0;
        if (!guard::task(t.fn, t.user, &code))
            KLOG_E("posted task of '%s' faulted (0x%08lx)", owner_name(t.owner).c_str(), code);
    }
    return tasks.size();
}

}  // namespace kiln::reg
