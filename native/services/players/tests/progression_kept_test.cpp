// SPDX-License-Identifier: MIT
// kiln.progression's kept answers (progression_kept.h): what counts as changed, and when the slow re-read comes.
#include <algorithm>
#include <cstdio>
#include <set>
#include <vector>
#include "../progression_kept.h"

using namespace kiln::progression::kept;
namespace {
int pass = 0, fail = 0;
#define CHECK(x) ((x) ? ++pass : (++fail, std::printf("FAIL line %d: %s\n", __LINE__, #x)))

uint64_t print_of(const std::vector<uint8_t>& v) {
    Print p;
    p.bytes(v.data(), v.size());
    return p.value();
}
void any_changed_byte_shows() {
    // UnlockedSkillNodes' size (a tail that is no multiple of 8 or 32), PlayerSkillsUi's, and short ones
    for (const size_t n : {size_t{2316}, size_t{136}, size_t{33}, size_t{31}, size_t{7}, size_t{1}}) {
        std::vector<uint8_t> v(n, 0);
        const uint64_t base = print_of(v);
        CHECK(base && base == print_of(v));
        std::set<uint64_t> seen{base};
        for (size_t i = 0; i < n; ++i) {
            v[i] = 1;
            seen.insert(print_of(v));
            v[i] = 0x20;  // a node's level is in the high bits
            seen.insert(print_of(v));
            v[i] = 0;
        }
        CHECK(seen.size() == 2 * n + 1);
        CHECK(print_of(v) == base);
    }
    std::vector<uint8_t> a(64, 0), b(72, 0);
    CHECK(print_of(a) != print_of(b));  // zeros at the end count too
    a[0] = 1, a[8] = 2;
    std::vector<uint8_t> swapped(64, 0);
    swapped[0] = 2, swapped[8] = 1;
    CHECK(print_of(a) != print_of(swapped));
}
void the_slow_read_is_bounded_and_spread() {
    bool bounded = true, own_beat = true;
    for (uint32_t e = 1; e <= 64; ++e)
        for (uint64_t step = 0; step < 2000; ++step) {
            const uint64_t next = next_ask(step, e);
            bounded &= next > step && next <= step + kReaskSteps;
            own_beat &= (next + e * kSampleSteps) % kReaskSteps == 0 && next % kSampleSteps == 0;
        }
    CHECK(bounded);
    CHECK(own_beat);  // always on a sample step
    // all 64 asked in one step (a tree edit): at most two of them share a later sample
    std::vector<int> at(kReaskSteps + 1, 0);
    int most = 0;
    for (uint32_t e = 1; e <= 64; ++e) most = std::max(most, ++at[next_ask(800, e) - 800]);
    CHECK(most == 2);
}
void an_answer_is_kept_for_its_inputs_and_its_time() {
    Kept<int> k;
    CHECK(!k.find(5, 100));
    k.keep(5, 100, 1, 7);
    const uint64_t next = next_ask(100, 1);
    CHECK(k.find(5, 100) && *k.find(5, 100) == 7 && k.find(5, next - 1));
    CHECK(!k.find(6, 100));   // something changed
    CHECK(!k.find(5, next));  // the slow re-read
    CHECK(!k.find(5, 99));    // the steps began again: another world
    CHECK(!k.find(0, 100));
    k.forget();
    CHECK(!k.find(5, 100));
    k.keep(0, 100, 1, 9);  // the inputs did not read: nothing is kept
    CHECK(!k.find(0, 100) && !k.find(5, 100));
}
}  // namespace

int main() {
    any_changed_byte_shows();
    the_slow_read_is_bounded_and_spread();
    an_answer_is_kept_for_its_inputs_and_its_time();
    std::printf("progression_kept_test: %d PASS, %d FAIL\n", pass, fail);
    return fail ? 1 : 0;
}
