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
    check(kc::hit_amount(INT_MIN) == INT_MAX && kc::health_delta(0, 30) == -30, "hit amounts fit and heals keep their sign");
    check(kc::health_delta(INT_MAX, INT_MIN) == INT_MAX, "attribute gains and regeneration room saturate");
    check(corrected_health(INT_MAX, INT_MAX, 0, int64_t{INT_MAX} - INT_MIN) == 1, "cancel uses the whole gain");
    check(corrected_health(85, 100, 25, 25) == 85, "the handlers want what the game gave: no change");
    check(corrected_health(85, 100, 10, 25) == 70, "a smaller heal takes the difference back");
    check(corrected_health(85, 100, 0, 25) == 60, "a canceled heal takes it all back");
    check(corrected_health(85, 100, 40, 25) == 100, "a bigger heal stops at max");
    check(corrected_health(5, 100, 0, 25) == 1, "taking a heal back never leaves a living target at 0");
    check(corrected_health(85, 100, INT_MAX, 25) == 100, "Amount = int.MaxValue (heal to full) ends at max, not 1");
    check(corrected_health(1, 100, INT_MAX, 0) == 100, "int.MaxValue on a target at 1 health ends at max");
    check(corrected_health(INT_MAX - 5, INT_MAX, INT_MAX, 0) == INT_MAX, "near the int range: no wrap either way");
    check(corrected_health(10, 0, 0, 20) == 1, "a missing maximum never inverts the clamp or kills a living target");
    check(corrected_health(85, 100, 15, 25) == 75, "a later handler's amount is the final correction");
    // damage(): the request's amount (negative heals); INT32_MIN cannot be negated, so it would stay a 2^31 damage hit
    // marked as healing
    using kc::damage_amount_ok;
    check(damage_amount_ok(false, 25) && damage_amount_ok(false, -25) && damage_amount_ok(false, INT_MAX) &&
              damage_amount_ok(false, -INT_MAX),
          "damage(): an amount either way is taken, up to the int range");
    check(!damage_amount_ok(false, 0), "damage(): amount 0 is refused (no kill flag)");
    check(!damage_amount_ok(false, INT_MIN), "damage(): amount INT32_MIN is refused (its heal cannot be negated)");
    check(damage_amount_ok(true, 0) && damage_amount_ok(true, INT_MIN), "damage(): a kill ignores the amount");
    std::printf("heal math: %d failure(s)\n", failures);
    return failures ? 1 : 0;
}
