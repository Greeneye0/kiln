// SPDX-License-Identifier: MIT
#include "../world_save_identity.h"

#include "../new_world.h"
#include "services/kiln_saves.h"
#include <algorithm>
#include <atomic>
#include <cassert>
#include <fstream>
#include <mutex>
#include <vector>

using Header = kiln::saves::WorldFileHeader;
namespace fs = std::filesystem;
namespace gf::saves::loadSavegameStep { struct Event { void* out; void* instance; }; }
struct { uintptr_t inst_slot_valid = 2; } O;
std::atomic<bool> g_loaded{};
std::atomic<uintptr_t> g_inst{}, g_save2{};
std::mutex g_mu;
struct LoadSeen {} g_load_seen;
KilnSavesStatus g_st{};
KilnSaveEvent loaded{};
bool g_client = true;
fs::path g_world_file, g_save_dir, g_local_dir = "local";
std::vector<fs::path> g_steam_dirs{"first", "second"};
uint16_t active_slot = 1;
template<class T> bool rd(uintptr_t, T* dest) { *dest = 0; return true; }
uintptr_t save2_of(uintptr_t) { return 1; }
bool read_save2(uintptr_t, uint8_t* guid, uint32_t* revision, uint16_t* slot) {
    guid[0] = 1;
    *revision = 42;
    *slot = active_slot;
    return true;
}
void push_event(const KilnSaveEvent& e) { loaded = e; }
void put(const fs::path& dir, Header h) {
    fs::create_directories(dir);
    char bytes[0x24] = "SV2C";
    std::memcpy(bytes + 0x0c, h.guid, 16);
    std::memcpy(bytes + 0x1c, &h.revision, 4);
    std::memcpy(bytes + 0x20, &h.unix_s, 4);
    assert(std::ofstream(dir / "world0.ksd", std::ios::binary).write(bytes, sizeof bytes));
}
#define logf(...) ((void)0)
#include "load.inc"
#undef logf

void load(uint16_t slot) {
    active_slot = slot;
    g_loaded = false;
    loaded = {};
    on_load_observe({});
    assert(loaded.world_guid[0] == 1 && loaded.revision == 42 && loaded.world_unix == g_st.world_unix);
}

int main() {
    uint8_t saved[16]{1};
    kiln::saves::WorldFileHeader file{{2}, 42, 1600000001};
    assert(kiln::saves::exact_world_time(file, saved, 42) == 0);
    file.guid[0] = 1;
    assert(kiln::saves::exact_world_time(file, saved, 43) == 0);
    assert(kiln::saves::exact_world_time(file, saved, 42) == 1600000001);

    put(g_local_dir, {{2}, 42, 900});
    load(1);
    assert(!loaded.world_unix);
    put(g_local_dir, {{1}, 40, 901});
    load(1);
    assert(!loaded.world_unix);
    put(g_local_dir, file);
    load(1);
    assert(loaded.world_unix == file.unix_s);

    put("first", file);
    put("second", {{2}, 42, 902});
    fs::last_write_time("second/world0.ksd", fs::last_write_time("first/world0.ksd") + std::chrono::seconds(1));
    load(0x101);
    assert(loaded.world_unix == file.unix_s && g_save_dir == "first");
    g_steam_dirs.push_back("first/.");
    deduplicate_steam_dirs(g_steam_dirs);
    load(0x101);
    assert(loaded.world_unix == file.unix_s && g_save_dir == "first");
    assert(g_steam_dirs.size() == 2);
    put("second", {{1}, 42, 904});
    load(0x101);
    assert(!loaded.world_unix && g_world_file.empty() && g_save_dir.empty());
    put("second", {{2}, 42, 902});
    put("first", {{3}, 42, 903});
    load(0x101);
    assert(!loaded.world_unix && g_world_file.empty());
    uint8_t empty[16]{};
    assert(world_file_for(0x102, empty, 0, true).empty());
    assert(world_file_for(0x101, saved, 42, false).empty());
    g_steam_dirs.resize(1);
    const auto new_slot = world_file_for(0x102, empty, 0, true);
    assert(new_slot == "first/world1.ksd" && kiln::saves::new_world_file(new_slot, false));
    // Proton and the registry can point to the same account even before a new slot has a file.
    g_steam_dirs.push_back("first/.");
    deduplicate_steam_dirs(g_steam_dirs);
    assert(world_file_for(0x102, empty, 0, true) == new_slot);
    assert(world_file_for(0x101, empty, 0, false) == "first/world0.ksd");
    g_steam_dirs.push_back("second");
    deduplicate_steam_dirs(g_steam_dirs);
    assert(world_file_for(0x102, empty, 0, true).empty());
    g_client = false;
    g_save_dir = "dedicated";
    put(g_save_dir, file);
    load(1);
    assert(loaded.world_unix == file.unix_s && g_world_file == "dedicated/world0.ksd");
}
