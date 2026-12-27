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

    // plugin_identity, which load_plugins and the early plugins share: a long id or version is shortened and the plugin
    // is kept; one that cannot be read is refused.
    KilnPluginInfo info{};
    std::string long_id(300, 'p'), long_version(200, 'v'), shown_id, shown_version;
    bool shortened = true;
    assert(plugin_identity(info, &shown_id, &shown_version, &shortened) && !shortened && shown_id.empty());
    info.id = {long_id.data(), long_id.size()};
    info.version = {"1.0", 3};
    assert(plugin_identity(info, &shown_id, &shown_version, &shortened) && shortened);
    assert(shown_id == std::string(256, 'p') && shown_version == "1.0");
    info.id = {"early", 5};
    info.version = {long_version.data(), long_version.size()};
    assert(plugin_identity(info, &shown_id, &shown_version, &shortened) && shortened);
    assert(shown_version == std::string(128, 'v'));
    info.version = {nullptr, 7};  // a null pointer is no text, not a long one
    assert(plugin_identity(info, &shown_id, &shown_version, &shortened) && !shortened && shown_version.empty());
    info.version = {reinterpret_cast<const char*>(1), 3};
    assert(!plugin_identity(info, &shown_id, &shown_version, &shortened));
    std::puts("plugin identity: missing, long, owned copy and failed guarded read passed");
}
