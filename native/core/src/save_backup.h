// SPDX-License-Identifier: MIT
// kiln.save_backup (since 0.2.0-dev.32.14): the save backup at the first start of a game build Kiln has no verified record
// of (docs/kiln/client.md "A new game version backs up your saves first", docs/kiln/dedicated-servers.md).
//
// On such a start (a dedicated server, a launcher start, a start from Steam's Play button; whatever the answer to the
// unverified-build question) the core copies the save folders the game will use, and Kiln's own records of the worlds,
// before Kiln's proxy chain, any native mod or any hook runs: once per game exe (a marker per exe SHA-256), all or
// nothing, bounded (kiln.json "new_build_backup": a size cap, free space left on the disk, the newest N kept).
//
// Since 0.2.0-dev.33.23 the same copy is also made before a world that was saved with things from mods in it (a placed
// chest, a block, an item) is loaded without them: the game drops what it has no template for and its next save makes that
// final. Two callers, one folder, one format, marked "missingContent" in backup.json:
//   - run_idle: a start on which Kiln's managed side cannot bring the mods' content back or watch over it (Kiln idle on a
//     game version it does not know, no mods wanted, .NET off or failed). The core asks before the game reads a save; the
//     copy has every world whose last save Kiln made with mod content in it, plus the characters.
//   - run_world: Kiln.Content found, at a world's load, that mod content the world was saved with is missing from this
//     start (a mod removed, one block refused). The copy has that world, before the game's first save of it.
// Neither copies again while the same bytes are still in one of the folder's backups.
//
// Copy-only: a save file is only ever opened for reading. Nothing here moves, renames, deletes or writes anything outside
// the backup folder (<game>/kiln/backups/new-build/), and in it only its own backups, partial copies, markers and its
// .lock: kiln-manage holds that lock while it restores one of these backups (or, on a client, any backup of the game's
// saves), and a start that finds it held backs up nothing (Failed; the next start tries again).
//
// The backup is kiln-manage's save backup (crates/kiln-manage/src/saves.rs): <folder>/<id>/backup.json format 1 with
// one sub folder per source, labelled as kiln-manage labels them (steam-<account id>, local, local2, savegame,
// kiln-characters, kiln-worlds, kiln-worldtables, kiln-build-regions, kiln-terrain), each file with its size and
// SHA-256, reason "launch" and "newBuild": the exe's SHA-256. The launcher's Backups list (a client's Saves, a server's
// Backups page) lists that folder and restores from it with the code that restores its own backups: one restore story.
//
// Portable C++ (Win32 calls under _WIN32, POSIX for the host test) with no other core header than the SHA-256 of
// services/boot_gamedata.h: native/core/tests/test-save-backup.sh builds it as it is.
#pragma once
#include <cstdint>
#include <ctime>
#include <filesystem>
#include <functional>
#include <string>
#include <vector>

namespace kiln::save_backup {

enum class Level { Info, Warn, Error };

// One folder the game keeps saves in (kiln-manage's SaveDir): its label is its sub folder in a backup.
struct Folder {
    std::string label;
    std::filesystem::path path;
    bool recursive = false;  // walk its sub folders, or only the files at its top (Steam's remote/: its backup/ is the game's own)
};

// kiln.json "new_build_backup" (a side section replaces it key by key).
struct Options {
    bool enabled = true;                          // "enabled"
    uint64_t max_bytes = uint64_t{4096} << 20;    // "max_mib": a backup bigger than this is not made (1..1048576 MiB)
    uint32_t keep = 3;                            // "keep": new-version backups kept in the folder, newest first (1..50)
};

struct Env {
    std::filesystem::path root;     // <game>/kiln/backups/new-build
    std::filesystem::path data_dir; // <game>/kiln/data (optional; derived from folders/root when empty)
    std::string side;               // "client" | "server": backup.json "gameId"
    std::string exe_sha256;         // the running exe's SHA-256, 64 lower-case hex digits
    std::string kiln;               // this Kiln's version (the marker)
    std::vector<Folder> folders;    // what the game uses (client_folders, server_folders)
    Options options;
    std::function<void(Level, const std::string&)> log;  // one line, no newline
};

enum class Outcome {
    Off,      // kiln.json new_build_backup.enabled is false
    Done,     // this build's first start already ran (its marker is there): nothing copied
    Nothing,  // no save file and no world record yet: nothing to copy (marker written)
    Made,     // copied (marker written)
    TooBig,   // bigger than max_bytes: not copied (marker written: a later start says the same once more in kiln.log only)
    NoRoom,   // the disk has not enough free space: not copied, no marker (the next start tries again)
    Failed,   // a file could not be read or written, or a kiln-manage restore of these saves holds the folder's .lock: not
              // copied, no marker (the next start tries again)
};
const char* outcome_name(Outcome o);  // "off" | "done" | "nothing" | "made" | "too-big" | "no-room" | "failed"

struct Result {
    Outcome outcome = Outcome::Off;
    std::filesystem::path folder;  // Made: the backup; Done: the one its marker names (may have been deleted since)
    uint64_t files = 0, bytes = 0;  // Made, TooBig, NoRoom: what the backup holds or would hold
    std::string why;                // TooBig, NoRoom, Failed: the reason, in words
};

// The start's backup (above). Never throws; every outcome is one kiln.log line through env.log (Made, Nothing, Off,
// Done: info; TooBig, NoRoom: warning; Failed: error), plus a warning when older backups could not be deleted.
Result run(const Env& env);

// ---- before a world is loaded without the mod content it was saved with (since 0.2.0-dev.33.23, the top of this file) ----
// A start without Kiln's managed side. `without_mods`: kiln-manage's WithoutMods value, the manifest's "withoutMods"
// ("no-mods": the player's choice; "unverified": a game version Kiln does not know, without mods; "safe-idle": Kiln cannot
// run its mods), which every launcher since 0.2.0-dev.32.9 lists as a copy before a start without mods. `why`: the same in
// words, for kiln.log. A save by a Kiln before 0.2.0-dev.33.23 counts as one with mod content: placed things were not noted
// then. Outcomes as run()'s, without a marker file: Nothing when no world was last saved with mod content, Done when each
// such world is already in a copy made before a start without mods as it is now (not a new-version backup: `keep` prunes
// those). Never throws.
Result run_idle(const Env& env, const std::string& without_mods, const std::string& why);

// One loaded world, at the managed side's word. The file, and then the copy of it, must be the save the game loaded (the header
// has `world`, `revision` and, unless 0, `unix_s`), and the file must read the same a second time: the game writes it in place,
// so its next save can overtake the copy. Else Failed, and no backup is left that says otherwise.
struct WorldCopy {
    std::string world;               // the world's id as Kiln names it (a GUID, lower case, with dashes); empty: Kiln could not
                                     // tell, only the file: its header says it, and it is copied only when Kiln's record
                                     // of that save holds things from mods, or may (else Nothing)
    uint32_t revision = 0, unix_s = 0;
    std::filesystem::path file;      // the world file kiln.saves reads
    std::string note;                // the manifest's "note": why, for the player (the launcher shows it)
    std::vector<std::string> missing;  // what is missing, as "mod:name" (the manifest's record, for a support report)
    bool unknown = false;            // Kiln could not tell what is missing (its record of the world cannot be read, or the
                                     // comparison failed): copied only if Kiln's record of that save holds things from mods
                                     // (else Nothing), and its first such copy is kept (missingContent.unknown); Done only
                                     // in a copy with that mark, as a loss only in one made for each of its mods
};
Result run_world(const Env& env, const WorldCopy& w);
inline constexpr size_t kKeepPerWorld = 10;  // copies of a world these two keep, newest first (kiln-manage's KEEP), besides its
                                              // first copy, its first made for each mod's loss (a thing of no known mod
                                              // counts as one of its own; a start without mods as one more) and its first
                                              // marked unknown, which always stay

// The folders of a dedicated server in `game` (kiln-manage server_backup_dirs): its savegame folder (enshrouded_server.json
// "saveDirectory", relative to `game`, else <game>/savegame; label savegame, recursive) and Kiln's world records under
// <game>/kiln/data (kiln-worlds, kiln-worldtables, kiln-build-regions, kiln-terrain).
std::vector<Folder> server_folders(const std::filesystem::path& game);
// The folders of a game client in `game` (kiln-manage backup_dirs_in): every <steam root>/userdata/<account id>/<app id>/remote
// that is there (steam-<account id>, files at its top only; an account seen in an earlier root is not added again), the
// local folders <saved games>/keen games/Enshrouded (local) and <saved games>/Enshrouded (local2) that are there, and
// Kiln's records (kiln-characters, then the four of a server). No app id (empty, not digits, or 0): no Steam folder (Kiln
// compiles none in; Steam names the app it started, SteamAppId). No saved games folder: no local folder.
std::vector<Folder> client_folders(const std::filesystem::path& game, const std::vector<std::filesystem::path>& steam_roots,
                                   const std::string& app_id, const std::filesystem::path& saved_games);

// ---- parts the host test checks one by one ----
inline constexpr int kFormat = 1;                                // backup.json and the marker
inline constexpr uint64_t kFreeHeadroom = uint64_t{2} << 30;     // left free on the disk after the copy (staged.h's rule)
inline constexpr size_t kMaxFiles = 200000;                      // files in one backup (the walk stops past it: too big)
// A path kiln-manage's restore accepts (saves.rs backup_relative): '/'-separated, no empty, "." or ".." segment, no '\\',
// ':' or NUL, no segment ending in '.' or ' '.
bool rel_ok(const std::string& rel);
// "20261104T120000Z" (a backup's id starts with it) and "2026-11-04T12:00:00Z" (its "created"), UTC.
std::string stamp(std::time_t t);
std::string rfc3339(std::time_t t);

// A world file's header ("SV2C"; docs/re/saves.md): its id, revision and the UTC second it was written. False: not one.
struct WorldHeader {
    std::string world;
    uint32_t revision = 0, unix_s = 0;
};
bool read_world_header(const std::filesystem::path& file, WorldHeader* out);

// Tests only (null in Kiln): the free bytes of the volume holding `dir`; the time; called before each file is copied
// (a test throws from it, or changes the file, to stand for a failure or a writer at that point).
extern uint64_t (*g_free_bytes_hook)(const std::filesystem::path& dir);
extern std::time_t (*g_now_hook)();
extern void (*g_copy_hook)(const std::filesystem::path& source);

}  // namespace kiln::save_backup
