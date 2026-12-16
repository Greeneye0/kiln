// SPDX-License-Identifier: MIT
// Exercise the real map builder and cache. Log delivery is the last external call before return.
#include "assets.h"
#include <algorithm>
#include <cassert>
#include <cstdio>

namespace ka {
std::atomic<uint16_t> g_container_index{0xFFFF};
std::atomic<const ContentSnap*> g_content{nullptr};
bool tl_bypass_cmap = false, close_on_log = false;
unsigned readers = 0;
ReadGuard::ReadGuard() noexcept { ++readers; }
ReadGuard::~ReadGuard() noexcept { --readers; }
void logf(int, const char*, ...) {
    if (close_on_log) g_container_index.store(0xFFFF);
}
void catalog_changed(CatalogChange) {}
bool rd(uintptr_t p, void* dst, size_t len) {
    std::memcpy(dst, reinterpret_cast<const void*>(p), len);
    return true;
}
std::vector<std::unique_ptr<uint8_t[]>> maps;
uint8_t* keep_alloc(size_t n) {
    maps.push_back(std::make_unique<uint8_t[]>(n));
    return maps.back().get();
}
namespace gf::assets::kfcContentMap {
struct AfterEvent {
    const void* reader = nullptr;
    const void* map;
    bool cancelled() const { return false; }
    const void* result() const { return map; }
    void set_result(const void* p) {
        assert(readers);
        map = p;
    }
};
}
#include "disk_map.inc"
}

int main() {
    using namespace ka;
    // One bucket, one stock entry. The extra blob has a 48-bit byte offset.
    int32_t game[16]{24, 1, 24, 1, 32, 1, 0, 1, 2, 3, 4, 5, 777};
    ContentSnap snap;
    const uint64_t offset = (1ull << 42) + 0x4000;
    snap.entries[{7, 8, 9, 10}] = offset;
    g_content.store(&snap);
    auto lookup = [&] {
        gf::assets::kfcContentMap::AfterEvent ev{nullptr, game};
        on_cmap_after(ev);
        assert(!readers);
        return ev.map;
    };
    assert(lookup() == game && maps.empty());
    g_container_index.store(3);
    const void* first = lookup();
    MapView v;
    assert(first != game && lookup() == first && view_map(first, &v) && v.nk == 2 && v.nv == 2);
    uint64_t stock = 0, extra = 0;
    std::memcpy(&stock, v.values, 8);
    std::memcpy(&extra, v.values + 16, 8);
    assert(stock == 777 && extra == ((3ull << 48) | offset));
    const auto* previous = g_merged.load();
    ++snap.gen;
    close_on_log = true;
    const void* withdrawn = lookup();
    assert(lookup() == game);
    delete previous;
    delete g_merged.exchange(nullptr);
    if (withdrawn != game) {
        std::puts("FAIL disk.map: returned a newly built map after the game closed its reader");
        return 1;
    }
    std::puts("PASS disk.map: index, offset, cache and withdrawal during rebuild");
}
