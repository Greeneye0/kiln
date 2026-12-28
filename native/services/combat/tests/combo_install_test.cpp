// SPDX-License-Identifier: MIT
// Actual combo setter and status over a link that can fail once per process.
#include "../speed_core.h"
#include <cassert>
using namespace kc::speed;

static std::mutex g_mu;
static std::atomic<bool> g_active, g_follow_up_active, g_check_wraps;
static bool g_follow_up_on;
static ComboHandoverTable g_combo;
static ComboCounters g_combo_counters;
static uint32_t g_parts = KILN_SPEED_COMBO_HANDOVER | KILN_SPEED_WRAPS;
static std::string g_combo_detail, g_classes_why;
static struct { bool ready() { return false; } } g_classes, g_item_kinds;
static int g_owner, g_api, g_follow_up_site = 1, installs;
static void hk_follow_up() {}
static bool in_program_now() { return false; }
static void try_wraps() {}
static uint32_t combo_wrap_bits() { return 0; }
static struct {
    bool install_checked(int, int, int, void (*)(), const char*) { return ++installs == 2; }
} g_follow_up;
#define LOGI(...)
#define LOGW(...)
#include "combo_setter.h"

int main() {
    KilnComboHandoverStatus status{};
    status.size = sizeof status;
    KilnComboHandoverRule rule{0, 0, KILN_COMBO_RULE_PLAYER, 0, KILN_COMBO_TRIGGER_PRIMARY, 0, 1};
    assert(t_set_combo_handover(&rule, 1) == KILN_OK && !installs && !g_check_wraps);
    rule.factor = 0.5f;
    assert(t_set_combo_handover(&rule, 1) == KILN_ERR_UNAVAILABLE);
    assert(t_set_combo_handover(&rule, 1) == KILN_ERR_UNAVAILABLE);
    assert(installs == 1 && !g_check_wraps);
    assert(t_combo_handover_status(&status) == KILN_OK && !status.active && !(status.parts & KILN_SPEED_COMBO_HANDOVER));
    assert(t_set_combo_handover(nullptr, 0) == KILN_OK);

    g_follow_up_active = false;  // next start, with a working link
    assert(t_set_combo_handover(&rule, 1) == KILN_OK && g_check_wraps);
    assert(t_combo_handover_status(&status) == KILN_OK && status.active && (status.parts & KILN_SPEED_COMBO_HANDOVER));
    assert(t_set_combo_handover(nullptr, 0) == KILN_OK && !g_check_wraps);
    assert(t_set_combo_handover(&rule, 1) == KILN_OK && g_check_wraps && installs == 2);
    g_active = true;  // ordinary speed still needs its wraps
    assert(t_set_combo_handover(nullptr, 0) == KILN_OK && g_check_wraps);
}
