// SPDX-License-Identifier: MIT
// The table of who sits on whom, as the jobs of the movement step read it.
#include "../rider_pairs.h"

#include <cmath>
#include <cstdio>
#include <vector>

namespace {
using kw::pairs::Pair;
int checks = 0, failures = 0;

void check(bool ok, const char* what) {
    ++checks;
    if (ok) return;
    ++failures;
    std::fprintf(stderr, "FAIL %s\n", what);
}

std::vector<KilnEntity> riders(KilnEntity mount) {
    std::vector<KilnEntity> out;
    for (const Pair& pair : kw::pairs::riders_of(mount)) {
        check(pair.mount == mount, "a mount's riders name that mount");
        out.push_back(pair.rider);
    }
    return out;
}
}  // namespace

int main() {
    using kw::pairs::any;
    using kw::pairs::publish;
    check(!any() && riders(100).empty(), "nobody sits before the first publish");

    const Pair three[] = {{18, 100}, {30, 200}, {16, 100}, {17, 100}};
    publish(three);
    check(any(), "somebody sits");
    check(riders(100) == std::vector<KilnEntity>{16, 17, 18}, "three riders on one mount, in the order of their ids");
    check(riders(200) == std::vector<KilnEntity>{30}, "another mount has its own rider");
    check(riders(16).empty() && riders(300).empty() && riders(0).empty(), "a rider is not a mount, nor is a stranger");

    const Pair seats[] = {{18, 100, 1.5f}, {16, 100}, {17, 100, -0.5f}};
    publish(seats);
    const auto kept = kw::pairs::riders_of(100);
    check(kept.size() == 3 && std::isinf(kept[0].seat) && kept[1].seat == -0.5f && kept[2].seat == 1.5f,
          "a seat keeps its height through the ordering, and one without a height counts as endlessly high");

    const Pair one[] = {{16, 200}};
    publish(one);
    check(riders(100).empty() && riders(200) == std::vector<KilnEntity>{16}, "a publish replaces the table");

    publish({});
    check(!any() && riders(200).empty(), "the empty table holds nobody");

    std::vector<Pair> many;
    for (KilnEntity i = 0; i < kw::pairs::Max + 8; ++i) many.push_back({1000 + i, 7});
    publish(many);
    check(riders(7).size() == kw::pairs::Max, "the table is bounded");
    publish({});

    std::printf("%d rider pair checks, %d failed\n", checks, failures);
    return failures ? 1 : 0;
}
