// SPDX-License-Identifier: MIT
// Process-private view for Kiln services that take declarations directly during OnBoot.
// owner_state remains STAGED after finish_owner. Only kiln.boot knows whether the frame is still open.
#pragma once
#include "kiln_api.h"

namespace kiln::boot_svc {
inline constexpr char author_service[] = "kiln.internal.boot.author";
inline constexpr uint32_t author_version = 1;
struct AuthorApi {
    KilnServiceHeader header;
    // True only on the boot thread inside this mod's begin_owner/finish_owner interval.
    bool(KILN_CALL* open)(KilnStr mod_id, uint64_t generation);
};
const AuthorApi* author_table();
}  // namespace kiln::boot_svc
