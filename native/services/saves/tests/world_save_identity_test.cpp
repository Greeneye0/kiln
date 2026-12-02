// SPDX-License-Identifier: MIT
#include "../world_save_identity.h"

#include <cassert>

int main() {
    uint8_t saved[16]{1};
    kiln::saves::WorldFileHeader file{{2}, 42, 1600000001};
    assert(kiln::saves::exact_world_time(file, saved, 42) == 0);
    file.guid[0] = 1;
    assert(kiln::saves::exact_world_time(file, saved, 43) == 0);
    assert(kiln::saves::exact_world_time(file, saved, 42) == 1600000001);
}
