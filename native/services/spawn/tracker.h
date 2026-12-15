// SPDX-License-Identifier: MIT
// kiln.spawn tracker: what Kiln spawned, per world, in <kiln>/data/spawn/<world-guid>.json. Spawned entities can be
// written to the save and come back with new ids after a restart. Matching uses a SpawnTime marker or, for
// eligible templates, a position check (see docs/kiln/services/spawn.md).
#pragma once
#include <cstdint>
#include <filesystem>
#include <mutex>
#include <string>
#include <vector>

#include "game.h"

namespace kspawn::tracker {

struct Record {
    uint64_t serial = 0;
    uint32_t entity = 0;  // this session's id; 0 = not found (yet)
    Guid tmpl;
    std::string name;
    int64_t spawn_time = 0;  // the SpawnTime value Kiln gave it (0 = none)
    double pos[3]{}, spawn_pos[3]{};
    int64_t spawned_unix = 0;
    uint32_t flags = 0;
    std::string tag, origin;
    uint32_t missed_sessions = 0;  // server sessions in which it was never found (dropped at 3)
    bool live = false;
    bool counted = false;          // this session's miss is counted (not saved)
};

// Sets the sidecar file and world key, then loads it (records start not live: ids are per session).
void open(const std::filesystem::path& file, const std::string& world_key, const std::string& save_file);
bool opened();
// Moves the records to another sidecar (the world got its first save after boot) and deletes the old file.
void rekey(const std::filesystem::path& file, const std::string& world_key, const std::string& save_file);
std::string world_key();
std::filesystem::path file();

uint64_t next_serial();
void add(Record r);                 // and save
bool remove_entity(uint32_t id);    // drops the live record for this id (and saves); false if none
void remove_serial(uint64_t serial);
std::vector<Record> snapshot();     // copy, thread-safe
bool find_live(uint32_t id, Record* out);
size_t count();
bool at(size_t i, Record* out);

// Replaces the records with `list` (after refresh/cleanup on the tick thread) and saves if `dirty`.
void replace(std::vector<Record>&& list, bool dirty);
void save_now();  // not paced (a world's close): written as soon as the disk thread is free

// The sidecar goes to disk on the tracker's own thread (0.2.0-dev.29.17): every call above returns without waiting for
// the disk. flush waits (at most timeout_ms) until every queued write is on disk; false on timeout.
bool flush(uint64_t timeout_ms);
// The sidecar's writes are paced (0.2.0-dev.32.37): the next write comes no sooner than this after the last one ended
// (four times the last write's time when that is longer, at most 30 s); waiting texts are replaced by newer ones. 2000
// by default; flush, save_now and rekey end a wait at once. A crash or a kill (no on_unload) loses at most the records of
// that last gap (tracker.cpp, DiskState).
void set_write_gap_ms(uint64_t ms);
uint64_t write_gap_ms();
// Told (on the disk thread) when one write or removal took over 1 s.
using SlowDiskFn = void (*)(const char* what, double ms);
void on_slow_disk(SlowDiskFn fn);

}  // namespace kspawn::tracker
