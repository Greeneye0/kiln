// SPDX-License-Identifier: MIT
#include "../rider_realm_book.h"

#include <cassert>
#include <cstdio>

int main() {
    kw::rider_realm::Book<1023> book;
    const KilnAttachmentKey rider{16, 0, 54, 123};
    assert(!book.publish(rider, 0, 918));
    book.begin(54, 918);
    assert(!book.current(rider, 0, 918));
    assert(book.publish(rider, 0, 918));
    assert(book.current(rider, 0, 918));
    assert(!book.current(rider, 1, 918));
    assert(!book.current(rider, 0, 917));
    assert(!book.current(rider, 0, 919));

    auto other = rider;
    other.entity = 15;
    assert(!book.current(other, 0, 918));
    auto new_spawn = rider;
    new_spawn.generation++;
    assert(!book.current(new_spawn, 0, 918));
    auto relog = rider;
    relog.player_session++;
    assert(!book.current(relog, 0, 918));
    assert(book.publish(other, 0, 918));
    assert(book.current(other, 0, 918) && book.current(rider, 0, 918));

    book.invalidate(16);
    assert(!book.current(rider, 0, 918) && book.current(other, 0, 918));
    assert(book.publish(relog, 0, 918));
    assert(!book.current(rider, 0, 918) && book.current(relog, 0, 918));
    book.stop();
    assert(!book.current(relog, 0, 918));

    book.begin(55, 918);
    assert(!book.current(relog, 0, 918));
    auto next_world = relog;
    next_world.world = 55;
    assert(!book.current(next_world, 0, 918));
    assert(book.publish(next_world, 0, 918));
    assert(book.current(next_world, 0, 918));
    book.begin(55, 919);
    assert(!book.current(next_world, 0, 918) && !book.current(next_world, 0, 919));

    auto nobody = rider;
    nobody.entity = 1024;
    assert(!book.publish(nobody, 0, 919));
    std::puts("PASS rider provenance: exact player, generation, world, realm and native step");
}
