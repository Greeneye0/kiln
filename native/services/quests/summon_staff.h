// SPDX-License-Identifier: MIT
#pragma once

#include "kiln_api.h"
#include "kiln_knowledge.h"
#include "services/kiln_caps.h"
#include "services/kiln_players.h"
#include "services/kiln_survivors.h"

namespace kiln::survivors::staff {
bool ready(const KilnApi*, KilnOwner, const KilnPlayersApi*, const KilnKnowledgeApi*);
uint32_t reason();
KilnResult KILN_CALL set_dispatcher(KilnSurvivorStaffFn);
}  // namespace kiln::survivors::staff
