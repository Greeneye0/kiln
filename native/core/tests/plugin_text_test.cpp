// SPDX-License-Identifier: MIT
#include "kiln_api.h"
#include <algorithm>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <string>
namespace guard {
size_t read_size;
bool copy(void* out, uintptr_t src, size_t n) {
    read_size = n;
    if (src < 4096) return false;
    std::memcpy(out, reinterpret_cast<const void*>(src), n);
    return true;
}
}
#include "plugin_text.inc"
int main() {
    std::string s;
    assert(plugin_text({}, 256, &s) && s.empty());
    std::string id(300, 'x');
    assert(plugin_text({id.data(), id.size()}, 256, &s) && guard::read_size == 256);
    id.clear();
    assert(s == std::string(256, 'x'));
    assert(!plugin_text({reinterpret_cast<const char*>(1), SIZE_MAX}, 128, &s));
    assert(guard::read_size == 128 && s.empty());
    std::puts("plugin identity: missing, long, owned copy and failed guarded read passed");
}
