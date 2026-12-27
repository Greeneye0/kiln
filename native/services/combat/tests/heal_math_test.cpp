// SPDX-License-Identifier: MIT
// kiln.combat's HEAL correction (heal_math.h): a handler's Amount, managed code clamps it to [0, int.MaxValue], never
// wraps the sum: "heal to full" (int.MaxValue) ends at max, not at 1 health.
#include <climits>
#include <cstdio>

#include "../heal_math.h"

static int failures = 0;
static void check(bool ok, const char* what) {
    std::printf("%s %s\n", ok ? "PASS" : "FAIL", what);
    failures += !ok;
}

int main() {
    using kc::corrected_health;
    check(corrected_health(85, 100, 25, 25) == 85, "the handlers want what the game gave: no change");
    check(corrected_health(85, 100, 10, 25) == 70, "a smaller heal takes the difference back");
    check(corrected_health(85, 100, 0, 25) == 60, "a canceled heal takes it all back");
    check(corrected_health(85, 100, 40, 25) == 100, "a bigger heal stops at max");
    check(corrected_health(5, 100, 0, 25) == 1, "taking a heal back never leaves a living target at 0");
    check(corrected_health(85, 100, INT_MAX, 25) == 100, "Amount = int.MaxValue (heal to full) ends at max, not 1");
    check(corrected_health(1, 100, INT_MAX, 0) == 100, "int.MaxValue on a target at 1 health ends at max");
    check(corrected_health(INT_MAX - 5, INT_MAX, INT_MAX, 0) == INT_MAX, "near the int range: no wrap either way");
    std::printf("heal math: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
