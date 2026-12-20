// SPDX-License-Identifier: MIT
// kiln.content: live fog (Kiln 1.0), the render route of game:fog's WorldLoad and live edits (registry/fog_render.h).
//
// The live back-end (registry_live.cpp) reaches it only through this table, which fog_live.cpp fills in the content service.
// Without the table (every host test that does not install one) game:fog behaves as before: its fields are read at game start
// (RestartRequired) and the height pair is refused. With it, on a process that is not the client, every hook refuses and the
// back-end behaves as before too.
#pragma once
#include <cstdint>
#include <map>
#include <string>

#include "registry/compose.h"
#include "registry/regmap.h"

namespace kc {

// game:fog's outcomes by field name (registry::Result::fields of registry "fog", its single entry)
using FogFields = std::map<std::string, const registry::FieldOutcome*>;

struct FogLiveHooks {
    // Parse side (including off-thread preparation, takes the recursive store lock): why the render route cannot carry `field` of game:fog on this process
    // and build now; empty: it can. rm: the start's regmap (its fog rows name each field's member path in the fog resource).
    std::string (*refusal)(const std::string& field, const registry::map::RegMap* rm);
    // Bind side, before anything is written: the fields the route would own but cannot carry (a composed value that is no
    // finite 32-bit float, a row it cannot evaluate, a render link that could not be placed), by name, with why. Places the
    // render link on first need.
    void (*check)(const FogFields& fields, std::map<std::string, std::string>* refused);
    // After the write: the composition handed to the renderer for `world` (0: no world, so everything Kiln owns goes back).
    // Returns the newest snapshot's number (0: none published); an unchanged composition publishes nothing new.
    uint64_t (*publish)(const FogFields& fields, uint64_t world, std::map<std::string, std::string>* refused);
    // The newest published snapshot's number, and the newest one the renderer has read (an update of the fog ran with it).
    void (*progress)(uint64_t* published, uint64_t* read);
    // Gate receipts require a newer update of this field in this world, including for an unchanged snapshot.
    uint64_t (*updates)() = nullptr;
    enum class Sample { Waiting, Applied, Failed };
    Sample (*sample)(const std::string& field, uint64_t world, uint64_t after, float* value) = nullptr;
};

// Set by fog_live.cpp in the content service; null elsewhere.
extern const FogLiveHooks* g_fog_live;

// The client world has its own lifetime even while a hosted server drives the registry.
inline bool fog_client_subscribed = false;  // set during content service initialization
void fog_client_event(uint32_t event, uint32_t session);
void fog_client_pre();

}  // namespace kc
