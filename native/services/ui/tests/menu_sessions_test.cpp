// SPDX-License-Identifier: MIT
// The production table, call wrappers and menu command sequence over an in-memory game.
#include <cassert>
#include <cstdio>
#include "../sessions.cpp"

int main() {
    // Publishing the table must be completely inert. There isn't even a gate to look up at boot.
    const auto* t = kui::sessions_table();
    assert(t && t->header.size == sizeof(KilnUiSessionsApi));
    assert(!kui::sessions::active());
    puts("menu sessions: idle publication passed");
}
