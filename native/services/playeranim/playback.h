// SPDX-License-Identifier: MIT
#pragma once
#include <string_view>

#include "kiln_api.h"
#include "blob.h"
#include "services/kiln_playeranim.h"

struct KilnAssetsApi;
struct KilnTypesApi;

namespace kpa::playback {

void bind(const KilnApi* api, KilnOwner owner, const KilnAssetsApi* assets, const KilnTypesApi* types);
void load_layouts(const TypeDb& db);
bool register_sequence(const TypeDb& db, const Guid& id, const Guid& state, uint32_t duration, std::string_view name,
                       bool allow_actions = false);
// KILN_OK while a captured target is what it was, on the server tick outside programs.
KilnResult still(const KilnPaTarget* target);
// The server world's clock in this step, in nanoseconds; what a sequence's ticket has as its time. 0 when it cannot be read.
int64_t clock();
KilnResult KILN_CALL clock_now(int64_t* now);  // the same, for the table
// The id of the number that says when the state of a served sequence began (playerstates.start_id); 0 for a sequence that is not served.
uint32_t start_number(uint32_t sequence);
// The sequence an Actor's bytes play; false when none. For a stage: reads only those bytes.
bool active_sequence(const uint8_t* actor, size_t size, KilnPaSequence* out);
KilnResult KILN_CALL capture(KilnEntity entity, KilnPaTarget* target);
KilnResult KILN_CALL locomotion(const KilnPaTarget* target, uint32_t* idle, uint32_t* moving,
                               const uint32_t* new_idle, const uint32_t* new_moving);
KilnResult KILN_CALL sequence_asset(const uint8_t guid[16], uint32_t* duration);
KilnResult KILN_CALL sequence_frame(const KilnPaTarget* target, KilnPaFrame* frame);
KilnResult KILN_CALL sequence_change(const KilnPaTarget* target, uint32_t sequence, const KilnPaSequence* expected,
                                     KilnPaSequence* queued);

}  // namespace kpa::playback
