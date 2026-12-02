// SPDX-License-Identifier: MIT
#include "../rider_fall_book.h"
#include <cassert>

using namespace kw::rider_fall;

int main() {
    Book book;
    const Key first{4, 16, 0, 101};
    const Key same_slot{4, 16, 8, 102};
    const Key another{4, 15, 7, 103};
    float record{}, other_record{};
    const auto handle = book.begin(first);
    assert(handle && !book.begin(first) && !book.begin(same_slot));
    assert(book.begin(another));
    assert(book.valid(handle) && !book.arm(0, first, &record, 10));
    assert(book.arm(handle, first, &record, 10));
    assert(book.matches(16, 4, 101, &record, 10));
    assert(!book.matches(16, 5, 101, &record, 10));
    assert(!book.matches(16, 4, 102, &record, 10));
    assert(!book.matches(16, 4, 101, &other_record, 10));
    assert(!book.matches(16, 4, 101, &record, 11));
    assert(!book.arm(handle, same_slot, &record, 11));
    assert(!book.matches(15, 4, 103, &record, 10));
    assert(book.release(handle) && !book.valid(handle));
    assert(!book.matches(16, 4, 101, &record, 10));
    assert(!book.release(handle));
    const auto second = book.begin(same_slot);
    assert(second && second != handle && !book.arm(handle, first, &record, 11));
    assert(book.arm(second, same_slot, &record, 11));
    assert(book.matches(16, 4, 102, &record, 11));
    book.clear();
    assert(!book.valid(second) && !book.matches(16, 4, 102, &record, 11));
    assert(book.begin(same_slot) != second);
}
