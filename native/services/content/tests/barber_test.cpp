// SPDX-License-Identifier: MIT
// kiln.content barber.cpp on the host, no game: a new item whose base is one of the game's hair styles is listed after the game's
// styles, in a list of Kiln's near memory that the UI bundle's hairItems header is pointed at. That list is noted for the header
// (resource_read.h note_moved_list, recorded by moved_lists.h), so a view of the UI bundle reads the list the game reads.
#include "../barber.cpp"
#include "moved_lists.h"

#include <cstdio>
#include <stdexcept>

namespace kc {
void logf(int, const char*, ...) {}
bool rd(uintptr_t p, void* out, size_t n) {
    if (!p) return false;
    std::memcpy(out, reinterpret_cast<const void*>(p), n);
    return true;
}
// the UI bundle at +0: its characterCustomizationOptions (hairItems +0, beardItems +8, none), the game's one hair style at +64
// (44 bytes, its itemReference at +12); Kiln's near memory from +1024
alignas(16) uint8_t g_mem[2048];
size_t g_near = 1024;
void* near_alloc(uintptr_t, size_t n) {
    if (n > sizeof g_mem - g_near) return nullptr;
    void* p = g_mem + g_near;
    g_near += (n + 15) & ~size_t(15);
    return p;
}
size_t write_batch(std::vector<Write>& writes, uintptr_t*) {
    for (const Write& w : writes) std::memcpy(reinterpret_cast<void*>(w.addr), w.bytes, w.n);
    return writes.size();
}
namespace gd {
TType bundle_t{.name = "keen::FbUiBundle", .hash = 0xb0b0, .size = 16, .kind = K_STRUCT, .fields = {{"characterCustomizationOptions", 0, 0}}};
TType options_t{.name = "keen::CharacterCustomizationResource", .size = 16, .kind = K_STRUCT, .fields = {{"hairItems", 0, 0}, {"beardItems", 0, 8}}};
TType hair_t{.name = "keen::HairCustomizationItem", .size = 44, .kind = K_STRUCT, .fields = {{"itemReference", 0, 12}}};
TType beard_t{.name = "keen::BeardCustomizationItem", .size = 44, .kind = K_STRUCT, .fields = {{"itemReference", 0, 12}}};
const TType* type_named(const std::string& n) {
    for (const TType* t : {&bundle_t, &options_t, &hair_t, &beard_t})
        if (t->name == n) return t;
    return nullptr;
}
const TField* TType::field(const std::string& n) const {
    for (const TField& f : fields)
        if (f.name == n) return &f;
    return nullptr;
}
bool res_ready() { return true; }
bool res_list(uint32_t type, std::vector<std::array<uint8_t, 16>>* out) {
    if (type != bundle_t.hash) return false;
    out->assign(1, {});
    return true;
}
uintptr_t res_data(const uint8_t[16], uint32_t type, uint64_t* size) {
    if (size) *size = 1024;
    return type == bundle_t.hash ? reinterpret_cast<uintptr_t>(g_mem) : 0;
}
bool blob_array(uintptr_t addr, uintptr_t* data, uint32_t* count) {
    int32_t rel = 0;
    std::memcpy(&rel, reinterpret_cast<const void*>(addr), 4);
    std::memcpy(count, reinterpret_cast<const void*>(addr + 4), 4);
    *data = rel ? addr + static_cast<intptr_t>(rel) : 0;
    return true;
}
}  // namespace gd
}  // namespace kc

int main() {
    using namespace kc;
    const uintptr_t hair = reinterpret_cast<uintptr_t>(g_mem);
    const int32_t rel = 64;
    const uint32_t one = 1;
    std::memcpy(g_mem, &rel, 4), std::memcpy(g_mem + 4, &one, 4);  // hairItems: the game's style at +64
    const uint8_t style[16] = {5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5, 5}, mine[16] = {9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9, 9};
    std::memcpy(g_mem + 64 + 12, style, 16);
    BarberItem it{};
    std::memcpy(it.guid, mine, 16), std::memcpy(it.base, style, 16);
    int checks = 0;
    try {
        const auto check = [&](bool ok, const char* what) {
            if (!ok) throw std::runtime_error(what);
            ++checks;
        };
        const moved_lists::Recording moved;
        barber_sync({it});
        uint32_t n = 0;
        std::memcpy(&n, g_mem + 4, 4);
        int32_t now = 0;
        std::memcpy(&now, g_mem, 4);
        check(n == 2 && hair + now >= reinterpret_cast<uintptr_t>(g_mem + 1024) &&
                  std::memcmp(reinterpret_cast<const void*>(hair + now + 44 + 12), mine, 16) == 0,
              "the new style is listed after the game's, in a list of Kiln's near memory");
        check(moved_lists::covered(hair, 44), "that list is noted for the bundle's hairItems header (a view of the UI bundle reads it)");
        std::printf("barber-test: %d checks passed\n", checks);
        return 0;
    } catch (const std::exception& e) {
        std::printf("barber-test: FAIL: %s\n", e.what());
        return 1;
    }
}
