/* SPDX-License-Identifier: MIT
 * Kiln-internal (NOT core/abi, NOT kiln-abi, NOT the SDK): checked with its layout_size, never an ABI promise.
 *
 * kiln.internal.saves.furniture v1: furniture the game already has that holds items, in the world save (Kiln.Blocks'
 * GameFurnitureBlock). A filled piece is written by the chests' writer as one of the game's own storage boxes, with the item
 * that placed it; at a load with the rule in force it is that piece again. kiln.saves hands the table over through its
 * gate_table member (kiln_saves.h) by this name; nobody publishes it.
 *  - set(...): every piece that has storage from now on, and the game's storage boxes (none: the ones given before stay).
 *    The first call with a piece puts Kiln's two hooks in; nothing is hooked before. KILN_OK: it counts. Anything else:
 *    nothing does, why() says it, and no piece may be given storage. Before the world loads, or the boxes in it stay boxes.
 *    What had storage once is saved with its items until the game ends, also when a later call leaves it out.
 *  - track(entity, on): a placed piece that has storage now: the game's undo can't pick it up while it holds something.
 *  - status(out), why(buf, cap): any thread.
 */
#pragma once
#include <cstddef>
#include <cstdint>

#include "kiln_api.h"

#define KILN_SAVES_FURNITURE_INTERNAL_SERVICE "kiln.internal.saves.furniture"
#define KILN_SAVES_FURNITURE_INTERNAL_VERSION 1u

extern "C" {

/* One part (component) a piece gets when it comes out of a save as itself. */
typedef struct KilnSavesFurniturePart {
    uint32_t kind; /* the type's hash */
    uint32_t size;
    const void* bytes;
} KilnSavesFurniturePart;

typedef struct KilnSavesFurniturePiece {
    uint8_t template_guid[16];
    uint32_t item;     /* the item that places it */
    uint32_t slots;    /* 8 to 128, whole pages of 8 */
    uint32_t setup;    /* which part is the InventorySetup */
    uint32_t slots_at; /* the byte of it that says how many slots; kiln.saves writes it */
    const KilnSavesFurniturePart* parts;
    uint32_t part_count;
    uint32_t state;    /* which part is the InventoryEmptyState */
    uint32_t empty_at; /* the byte of it that says it holds nothing; kiln.saves writes it, the game only when items move */
    uint32_t reserved;
    uint64_t title;    /* the name the mod gives it until a player does: FNV-1a 64 of its UTF-8, as the game has names; 0: none. An
                          empty piece with only that name is saved as what it is */
} KilnSavesFurniturePiece;

typedef struct KilnSavesFurnitureBox {
    uint8_t template_guid[16];
    uint32_t slots;
} KilnSavesFurnitureBox;

typedef struct KilnSavesFurnitureStatus {
    uint32_t size;     /* set by the caller */
    uint32_t state;    /* 0 nothing asked yet, 1 on, 2 off (why) */
    uint64_t boxed;    /* times a piece was written as a box */
    uint64_t returned; /* boxes that came back as their piece */
    uint64_t stayed;   /* boxes that stayed boxes although a rule names their item */
    uint64_t refused;  /* times a filled piece found no box to be written as */
    uint64_t kept;     /* pick-ups of a filled piece refused */
} KilnSavesFurnitureStatus;

typedef struct KilnSavesFurnitureInternalApi {
    KilnServiceHeader header; /* { sizeof(KilnSavesFurnitureInternalApi), KILN_SAVES_FURNITURE_INTERNAL_VERSION } */
    uint32_t layout_size;     /* sizeof(KilnSavesFurnitureInternalApi) of the build that made it */
    uint32_t reserved;
    KilnResult(KILN_CALL* set)(const KilnSavesFurniturePiece* pieces, uint32_t piece_count, const KilnSavesFurnitureBox* boxes, uint32_t box_count);
    KilnResult(KILN_CALL* track)(KilnEntity entity, uint32_t on);
    KilnResult(KILN_CALL* status)(KilnSavesFurnitureStatus* out);
    size_t(KILN_CALL* why)(char* out, size_t cap);
} KilnSavesFurnitureInternalApi;

}  // extern "C"

static_assert(sizeof(KilnSavesFurniturePart) == 16 && sizeof(KilnSavesFurniturePiece) == 64 && sizeof(KilnSavesFurnitureBox) == 20 &&
                  sizeof(KilnSavesFurnitureStatus) == 48 && sizeof(KilnSavesFurnitureInternalApi) == 48,
              "kiln.internal.saves.furniture v1 (Kiln-internal; checked with layout_size, not an ABI promise)");
