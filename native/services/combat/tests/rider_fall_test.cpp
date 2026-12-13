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

namespace {
using namespace kw::rider_fall;
Book book;
std::mutex book_mutex;
std::atomic<uint32_t> armed_count{0};
std::atomic<uintptr_t> armed_world{0}, g_world{42};
uint64_t step = 1;
enum class Identity { same };
Identity identity(const Key&) { return Identity::same; }
bool on_tick() { return true; }
struct Fall { float percentage; } fall;
struct Sample { Fall* fall; };
Sample sample(const Key&) { return {&fall}; }

std::atomic<const KilnRiderFallApi*> g_rider_fall{nullptr};
std::atomic<bool> g_falls_ok{true};
struct {
    std::atomic<bool> unloading{false}, fall_armed{false}, fall_store_armed{false};
} g_tap_subs;
bool fail_install = false;
bool rider_fall_armed() { return armed_count.load() != 0; }
[[maybe_unused]] void sync_mid_hooks(bool, bool) {
    // A hook can fail after symbol resolution. With no listener, only an armed book requests taps.
    if (fail_install) g_falls_ok = false;
    g_tap_subs.fall_store_armed = g_falls_ok && rider_fall_armed();
    g_tap_subs.fall_armed = g_falls_ok && rider_fall_armed();
}
#include "rider_combat_under_test.h"
const auto* combat = &table;
std::string_view blocked() { return combat->ready() ? "" : "unavailable"; }
#include "rider_begin_under_test.h"
}

int main() {
    KilnRiderFallApi riders{};
    riders.armed = &armed;
    g_rider_fall = &riders;
    KilnHandle h = 0;
    assert(combat->ready() && !g_tap_subs.fall_armed);
    assert(begin(7, 16, 2, 101, &h) == KILN_OK && h && valid(h));
    assert(g_tap_subs.fall_armed && g_tap_subs.fall_store_armed);
    assert(release(h) == KILN_OK && !armed());
    sync_mid_hooks(false, true);
    fail_install = true;
    assert(begin(7, 16, 2, 101, &h) == KILN_ERR_UNAVAILABLE);
    assert(!h && !armed() && !book.at(16).handle && !combat->ready());
    g_falls_ok = true;
    g_tap_subs.unloading = true;
    assert(!combat->ready());
    std::puts("PASS rider fall taps on first board, installation failure and unload");
}
