// SPDX-License-Identifier: MIT
// Puts receive_store.h's size into the game: the session is made with a store of 8 MiB for received messages. A function hook
// on the one call that makes the session, not a patch of the constant: the size is read as the game passes it, so another
// mod's change of it is seen and left alone, and no byte of the game's code that such a mod patches is touched.
#pragma once
#include <cstdint>

#include "kiln_api.h"

namespace knet::rstore {

// Writes a line into kiln.log (level: KILN_LOG_*).
using Log = void (*)(int level, const char* text);

// kiln_plugin_main on a game client, before the game's first instruction (its app makes the session once, later). wanted:
// the switch (config/network.json "receiveStore"). Nothing is hooked without it or on a build sigdb cannot place it.
void install(const KilnApi* api, KilnOwner owner, bool wanted, Log log);

// What the session's store was made with (0: not made through the hook).
uint64_t store_size() noexcept;

}  // namespace knet::rstore
