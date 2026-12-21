/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with the build stamp, never an ABI promise.
 *
 * kiln.internal.pets.state v1 (1.0, R2-4 F3): what kiln.pets' petState binder (pet_state.h) keeps for Kiln.Taming beyond
 * the Gate's own fields. A Kiln.Taming list write replaces the whole held-refunds list, and the Gate can apply the load's
 * restore and such a write in one turn (the restore first): the saved list is gone from the field before anyone read it.
 * So the binder keeps, per key, the list the load of the server world session now handed back (BIND_ONCE |
 * KILN_GATE_BIND_F_SAVED), and Kiln.Taming adopts from that copy as well as from the field. Not a Gate key, and nothing a
 * mod can read: published by kiln-creature-control.dll (a Kiln service of this build), resolved only through the services'
 * KilnApi and the managed host's (the core's allow-list of service tables the managed host reads), never the plugins'.
 * A consumer takes the table only with header.version == KILN_PETS_STATE_INTERNAL_VERSION and header.size covering what
 * it calls; without it, it reads the field alone (as before 1.0's F3 fix).
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_PETS_STATE_INTERNAL_SERVICE "kiln.internal.pets.state"
#define KILN_PETS_STATE_INTERNAL_VERSION 1u

extern "C" {

typedef struct KilnPetsStateInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnPetsStateInternalApi), KILN_PETS_STATE_INTERNAL_VERSION } */
    /* The held-refunds list (petState[pet:<key>].taming.heldRefunds, `key` the key's 64-bit word) that the load of the
     * server world session running now handed back, as the binder took it: a JSON array, "[]" for an empty one, under
     * 64 KiB (a longer one is refused at the load, as every write of the list). Kept for the whole session, whatever was
     * written to the list since; a later saved list of the same key in the session replaces it. It starts anew with each
     * server world session (the binder's rows do), and session 0 (no world) or a call that read an older session than the
     * rows' answers NOT_FOUND. KILN_OK: written to buf, NUL-terminated, *len without the NUL. KILN_ERR_NOT_FOUND: none yet
     * in this session (the load has not handed one back, or the save had none for the key). KILN_ERR_BUFFER_TOO_SMALL:
     * *len is the length without the NUL (cap > *len needed); nothing written. KILN_ERR_UNAVAILABLE: the binder is not a
     * kind of the Gate here. Any thread (the binder's leaf lock; no Gate call under it). */
    KilnResult(KILN_CALL* saved_list)(uint64_t key, char* buf, size_t cap, size_t* len);
} KilnPetsStateInternalApi;
}
static_assert(sizeof(KilnPetsStateInternalApi) == 16, "kiln.internal.pets.state v1 (Kiln-internal)");
