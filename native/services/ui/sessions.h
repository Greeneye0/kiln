// SPDX-License-Identifier: MIT
#pragma once
#include "services/kiln_ui_sessions.h"

namespace kui {
const KilnUiSessionsApi* sessions_table();
void sessions_owner_retired(KilnOwner owner);
void sessions_unload();
}
