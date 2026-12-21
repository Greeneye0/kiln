// SPDX-License-Identifier: MIT
// Exercise the world's acquisition and the combat table together, between two combat Pre calls.
#include <atomic>
#include <cassert>
#include <cstdio>
#include <mutex>
#include <string_view>
#include "../../world/rider_fall_book.h"
#include "../../world/rider_fall_internal.h"
#include "services/kiln_world.h"
#include "services/kiln_combat.h"
#include "game_functions/combat.g.h"
#include "../fall_taps.h"

namespace {
using namespace kw::rider_fall;
Book book;
std::mutex book_mutex;
std::atomic<uint32_t> armed_count{0};
std::atomic<uintptr_t> armed_world{0}, g_world{42};
uint64_t step = 1;
enum class Identity { same };
Identity identity(const Key&) { return Identity::same; }
bool same_rider(Key, kw::rider_identity::AdmittedRider) { return false; } // no bound riders here
bool on_tick() { return true; }
struct Fall { float percentage; } fall;
struct Sample { Fall* fall; };
Sample sample(const Key&) { return {&fall}; }

std::atomic<const KilnRiderFallApi*> g_rider_fall{nullptr};
std::atomic<bool> g_falls_ok{true};
namespace gf = kiln::gate::functions;
KilnOwner g_owner = 1;
std::atomic<KilnCombatListenerFn> g_listener{nullptr};
std::atomic<uint32_t> g_interest{0}, g_fall_pending{0};
std::atomic<bool> g_regen_ok{false}, g_attr_ok{false};
uint32_t fall_restore_count() { return 0; }
void hk_fall_check(const gf::combat::fallDamageInfliction::tap_fallCheck::Event&) {}
void hk_fall_store(gf::combat::fallDamageInfliction::tap_fallStore::ModifyEvent&) {}
void hk_regen(gf::combat::regenProgram::tap_regenAdd::ModifyEvent&) {}
void hk_attr(const gf::combat::changeAttributeValue::tap_attrChangeRecord::Event&) {}
bool log_mid(const gf::Subscription& sub, const char*) { return sub.ok(); }
bool fail_install = false;
bool rider_fall_armed() { return armed_count.load() != 0; }
struct Tap { KilnGameFuncTapDesc desc; void* user; } taps[3]{};
#include "rider_combat_under_test.h"
const auto* combat = &table;
std::string_view blocked() { return combat->ready() ? "" : "unavailable"; }
#include "rider_begin_under_test.h"
}

int main() {
    KilnGateFunctionsApi api{};
    api.subscribe_tap = [](KilnOwner, const KilnGameFuncTapDesc* d, KilnGameTapFn, void* user,
                           KilnHandle* handle) -> KilnResult {
        if (fail_install) return KILN_ERR_UNAVAILABLE;
        assert(d->tap_index < 2);
        *handle = d->tap_index + 1;
        taps[*handle] = {*d, user};
        return KILN_OK;
    };
    api.unsubscribe = [](KilnHandle h) -> KilnResult {
        if (taps[h].desc.destroy_user) taps[h].desc.destroy_user(taps[h].user);
        taps[h] = {};
        return KILN_OK;
    };
    gf::bind(&api);
    KilnRiderFallApi riders{};
    riders.armed = &armed;
    g_rider_fall = &riders;
    KilnHandle h = 0;
    assert(combat->ready() && !g_tap_subs.fall_armed);
    assert(begin(7, 16, 2, 101, &h) == KILN_OK && h && valid(h));
    assert(g_tap_subs.fall_armed && g_tap_subs.fall_store_armed);
    assert(release(h) == KILN_OK && !armed());
    // Listener removal has dropped the handles but has yet to publish the new flags.
    // Admission must reconcile the actual subscriptions under the same lock.
    g_tap_subs.fall_check.reset();
    g_tap_subs.fall_store.reset();
    assert(begin(7, 16, 2, 101, &h) == KILN_OK && h);
    assert(g_tap_subs.fall_check && g_tap_subs.fall_store);
    // The Gate disables a faulting tap without resetting the service's Subscription object.
    for (int i = 0; i < 2; ++i) {
        const auto handle = i ? g_tap_subs.fall_store.handle() : g_tap_subs.fall_check.handle();
        auto& tap = taps[handle];
        if (tap.desc.on_disabled) tap.desc.on_disabled(handle, tap.user);
        assert(!combat->ready() && !valid(h));
        assert(release(h) == KILN_OK && !armed());
        sync_mid_hooks(false, true);
        g_falls_ok = true;
        if (!i) assert(begin(7, 16, 2, 101, &h) == KILN_OK && h);
    }
    fail_install = true;
    assert(begin(7, 16, 2, 101, &h) == KILN_ERR_UNAVAILABLE);
    assert(!h && !armed() && !book.at(16).handle && !combat->ready());
    g_falls_ok = true;
    g_tap_subs.unloading = true;
    assert(!combat->ready());
    std::puts("PASS rider fall taps on board, listener removal, tap faults, installation failure and unload");
}
