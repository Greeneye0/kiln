// SPDX-License-Identifier: MIT
// A mod polling a hotkey during a chat or menu frame must see both key-state bits clear.
#include <cassert>
#include <cstddef>
#include <cstdint>
#include <cstdio>
struct TestUi {
    struct { size_t size; } header;
    bool (*mod_keys_blocked)();
};
#include "../src/mod_keys.h"
int main() {
    static bool focus = true;
    TestUi ui{{sizeof(TestUi)}, [] { return focus; }};
    int calls = 0;
    auto key = [&](int vk) -> short {
        assert(vk == 65);
        ++calls;
        return static_cast<short>(0x8001);
    };
    for (int n = 0; n < 3; ++n) assert(kemf::mod_key_state(&ui, 65, key) == 0);
    assert(calls == 0);
    focus = false;
    assert(uint16_t(kemf::mod_key_state(&ui, 65, key)) == 0x8001 && calls == 1);
    focus = true;
    assert(kemf::mod_key_state(&ui, 65, key) == 0 && calls == 1);
    ui.header.size = offsetof(TestUi, mod_keys_blocked);
    assert(kemf::mod_key_state(&ui, 65, key) < 0 && calls == 2);
    ui.header.size = sizeof(TestUi);
    ui.mod_keys_blocked = nullptr;
    assert(kemf::mod_key_state(&ui, 65, key) < 0 && calls == 3);
    assert(kemf::mod_key_state(static_cast<const TestUi*>(nullptr), 65, key) < 0 && calls == 4);
    puts("EMF mod polls respect keyboard focus, preserve unblocked states and accept a short UI table");
}
