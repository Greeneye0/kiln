// SPDX-License-Identifier: MIT
// The production table, call wrappers and menu command sequence over an in-memory game.
#include <cassert>
#include <cstdio>
#include "../sessions.cpp"
namespace kui {
const KilnApi* g_api{};
KilnOwner g_owner = 77;
uint64_t now_ms() { return 132; }
namespace native_images { uint32_t picture_resolve(KilnOwner, KilnHandle, const void*) { return 0; } }
}

int main() {
    // Publishing the table must be completely inert. There isn't even a gate to look up at boot.
    const auto* t = kui::sessions_table();
    assert(t && t->header.size == sizeof(KilnUiSessionsApi));
    assert(!kui::sessions::active());
    puts("menu sessions: idle publication passed");
}
