// SPDX-License-Identifier: MIT
#pragma once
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
KilnResult KILN_CALL capture(KilnEntity entity, KilnPaTarget* target);
KilnResult KILN_CALL locomotion(const KilnPaTarget* target, uint32_t* idle, uint32_t* moving,
                               const uint32_t* new_idle, const uint32_t* new_moving);
KilnResult KILN_CALL sequence_asset(const uint8_t guid[16], uint32_t* duration);
KilnResult KILN_CALL sequence_frame(const KilnPaTarget* target, KilnPaFrame* frame);
KilnResult KILN_CALL sequence_change(const KilnPaTarget* target, uint32_t sequence, const KilnPaSequence* expected,
                                     KilnPaSequence* queued);

}  // namespace kpa::playback
