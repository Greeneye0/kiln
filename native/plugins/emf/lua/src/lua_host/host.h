#pragma once
// The Lua host: runs script mods (emf/mods/<id>/mod.json with "main": "main.lua") in one lua_State each, on the public
// EMF API only. Every call into Lua is protected, and one that runs longer than 1 s (an endless loop) is ended; the
// time it spends waiting (a disk write, a slow game call) is not running: at most 50 ms of each such wait counts. A
// failing script is paused until its files change; changed files reload the script while the game runs. Lua runs only
// inside load_all and EMF callbacks (one mutex per script).
#include <cstddef>
#include <cstdint>
#include <functional>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include "emf/emf_api.h"
#include "library_api.h"

namespace emf::lua {

struct SaveHooks;  // save_writer.h

// What one script's Lua state may allocate; past it the call fails with "not enough memory" and the script pauses.
constexpr size_t kMemoryLimit = 256u << 20;

class Host {
public:
    Host(const EmfApi* api, std::wstring mods_dir);
    ~Host();
    Host(const Host&) = delete;
    Host& operator=(const Host&) = delete;

    // From the host mod's emf_mod_load: runs every script mod the loader lists (mod_info_at, EMF_MOD_SCRIPT), then
    // subscribes the engine events and registers the event program the scripts asked for (load time only).
    void load_all();
    const LibraryApi* library_api();
    // After every world step (the host mod's on_tick): on_tick callbacks, and at most once a second a reload check.
    void tick(EmfWorld* world);
    // Reloads every script mod whose files changed since it was loaded.
    void check_reload_now();
    size_t script_count() const;
    std::vector<std::string> ids() const;  // every script mod's id, in load order
    std::string status(std::string_view id) const;  // "running", "paused: <error>", "not loaded"
    // The memory limit per script for states made from now on (default kMemoryLimit; tests use a small one).
    void set_memory_limit(size_t bytes);
    // How emf.on_key and emf.key_down read a key (default: held, with the game window in front; tests use a fake).
    void set_key_reader(std::function<bool(uint32_t vk)> down);
    // The clock (ms) of the time limit per call (default GetTickCount64; tests use a fake).
    void set_clock(std::function<uint64_t()> now_ms);
    // The clock (ms) the scripts' world-data files tell by that the server world still steps (save_world_data works
    // only within 2 s of its last step; default GetTickCount64; tests that step a fake world pass its time).
    void set_file_clock(uint64_t (*now_ms)());
    // After load_all: from now on a thread of the host's own writes the scripts' world and player data (save_writer.h),
    // so that no world step waits for the disk. Who starts it flushes it: flush_saves when the server world stops,
    // stop_saves before the process ends. Both wait at most timeout_ms and give the number of files still not on the
    // disk. False: the thread did not start, and every save is written at once, as without this call.
    bool start_saves(const SaveHooks* tests = nullptr);
    size_t flush_saves(uint32_t timeout_ms, bool closing = false);
    size_t stop_saves(uint32_t timeout_ms);
    // What writes one of those files, at once or on the thread (default emf::WorldFile::write_file; tests use their own).
    void set_file_write(bool (*write)(const std::wstring& file, const std::string& text));
    // Tests: called before each look at a script's files (a slow disk).
    void set_before_look(void (*before)());
    // Each script mod's time per world step (its world data, bus messages, keys and on_tick callbacks) and the
    // reload check's, since the last call (perf_lines: "<id> (server): 0.42 ms a step (600 steps), worst ..."),
    // largest first; then counted again. `seconds` gets the time they cover. A script step over 25 ms is logged
    // ("slow: ...") at most once a minute per script.
    std::vector<std::string> perf_report(double* seconds = nullptr);
    // The clock (ms) of that timing (default QueryPerformanceCounter; tests use a fake).
    void set_perf_clock(double (*clock_ms)());

    struct Impl;

private:
    void tick_body(EmfWorld* world);
    std::unique_ptr<Impl> impl_;
};

}  // namespace emf::lua
