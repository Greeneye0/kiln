// SPDX-License-Identifier: MIT
// ui.local_silhouette's row (local_silhouette_core.h, api-appearance S): never available on this build; held with the reason in a client,
// wrong-side elsewhere. The leases themselves compose in Kiln.Ui (LocalSilhouettes; Kiln.Ui.Tests LocalSilhouetteTests).
#include "../local_silhouette_core.h"

#include <cstdio>
#include <cstring>
#include <initializer_list>

namespace sil = kui::silhouette;

static int g_failed = 0;
#define CHECK(c)                                                                \
    do {                                                                        \
        if (!(c)) {                                                             \
            std::fprintf(stderr, "%s:%d: FAILED %s\n", __FILE__, __LINE__, #c); \
            ++g_failed;                                                         \
        }                                                                       \
    } while (0)

int main() {
    const sil::Row client = sil::capability_row(true);
    CHECK(client.state == KILN_CAP_UNAVAILABLE && client.reason == KILN_CAP_REASON_POLICY);
    CHECK(std::strncmp(client.text, "held: ", 6) == 0 && std::strstr(client.text, "no extra pass"));
    const sil::Row server = sil::capability_row(false);
    CHECK(server.state == KILN_CAP_UNAVAILABLE && server.reason == KILN_CAP_REASON_WRONG_SIDE && server.text[0] != 0);
    // never available, on either side
    for (const bool side : {false, true}) CHECK(sil::capability_row(side).state != KILN_CAP_AVAILABLE);
    if (g_failed) {
        std::fprintf(stderr, "local_silhouette: %d check(s) failed\n", g_failed);
        return 1;
    }
    std::puts("local_silhouette: all checks passed");
    return 0;
}
