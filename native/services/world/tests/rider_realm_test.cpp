// SPDX-License-Identifier: MIT
#include "../rider_realm_book.h"

#include <cassert>
#include <cstdio>

int main() {
    kw::rider_realm::Book<1023> book;
    const KilnAttachmentKey rider{16, 0, 54, 123};
    bool live = true;
    const auto current = [&](const auto& key, uint32_t realm, uint64_t step) {
        return book.current(key, realm, step, [&](uint64_t, uint64_t) { return live; });
    };
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_PRE));
    book.begin(54, 918);
    assert(!current(rider, 0, 918));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_PREPARING));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_AFTER_JOBS));
    assert(!book.publish(rider, 0, 918, KILN_WINDOW_POST));
    assert(book.publish(rider, 0, 918, KILN_WINDOW_PRE));
    assert(current(rider, 0, 918));
    live = false;  // disabled tick delivery does not run the Book's normal stop callback
    assert(!current(rider, 0, 918));
    live = true;
    assert(!current(rider, 1, 918));
    assert(!current(rider, 0, 917));
    assert(!current(rider, 0, 919));

    auto other = rider;
    other.entity = 15;
    assert(!current(other, 0, 918));
    auto new_spawn = rider;
    new_spawn.generation++;
    assert(!current(new_spawn, 0, 918));
    auto relog = rider;
    relog.player_session++;
    assert(!current(relog, 0, 918));
    assert(book.publish(other, 0, 918, KILN_WINDOW_PRE));
    assert(current(other, 0, 918) && current(rider, 0, 918));

    book.invalidate(16);
    assert(!current(rider, 0, 918) && current(other, 0, 918));
    assert(book.publish(relog, 0, 918, KILN_WINDOW_PRE));
    assert(!current(rider, 0, 918) && current(relog, 0, 918));
    book.stop();
    assert(!current(relog, 0, 918));

    book.begin(55, 918);
    assert(!current(relog, 0, 918));
    auto next_world = relog;
    next_world.world = 55;
    assert(!current(next_world, 0, 918));
    assert(book.publish(next_world, 0, 918, KILN_WINDOW_PRE));
    assert(current(next_world, 0, 918));
    book.begin(55, 919);
    assert(!current(next_world, 0, 918) && !current(next_world, 0, 919));

    auto nobody = rider;
    nobody.entity = 1024;
    assert(!book.publish(nobody, 0, 919, KILN_WINDOW_PRE));
    std::puts("PASS rider provenance: exact player, generation, world, realm and native step");
}
