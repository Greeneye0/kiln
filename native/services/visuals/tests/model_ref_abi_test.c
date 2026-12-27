/* SPDX-License-Identifier: MIT
 * kiln.internal.model_ref's records (kiln_model_ref.h) from C11: the layout appearance and scene consume. */
#include <stddef.h>
#include "services/kiln_model_ref.h"

_Static_assert(KILN_MODEL_REF_NONE == 0 && KILN_MODEL_REF_ITEM == 1 && KILN_MODEL_REF_PROP == 2 &&
                   KILN_MODEL_REF_LIVE == 3 && KILN_MODEL_REF_TEMPLATE == 4,
               "kinds (the managed GameModelRefKind mirrors 0..3)");
_Static_assert(sizeof(KilnModelRef) == 184, "KilnModelRef size");
_Static_assert(offsetof(KilnModelRef, kind) == 4 && offsetof(KilnModelRef, item_id) == 8 &&
                   offsetof(KilnModelRef, entity) == 12 && offsetof(KilnModelRef, serial) == 16 &&
                   offsetof(KilnModelRef, session) == 24 && offsetof(KilnModelRef, world_kind) == 32 &&
                   offsetof(KilnModelRef, template_guid) == 40 && offsetof(KilnModelRef, key) == 56,
               "KilnModelRef fields");
_Static_assert(sizeof(KilnModelDescriptor) == 96, "KilnModelDescriptor size");
_Static_assert(offsetof(KilnModelDescriptor, flags) == 4 && offsetof(KilnModelDescriptor, source) == 8 &&
                   offsetof(KilnModelDescriptor, reason) == 12 && offsetof(KilnModelDescriptor, generation) == 16 &&
                   offsetof(KilnModelDescriptor, template_guid) == 24 && offsetof(KilnModelDescriptor, model_guid) == 40 &&
                   offsetof(KilnModelDescriptor, local_min) == 56 && offsetof(KilnModelDescriptor, local_max) == 68 &&
                   offsetof(KilnModelDescriptor, mesh_count) == 80 && offsetof(KilnModelDescriptor, item_id) == 92,
               "KilnModelDescriptor fields");
_Static_assert(sizeof(KilnModelRefStatus) == 184 && offsetof(KilnModelRefStatus, generation) == 16 &&
                   offsetof(KilnModelRefStatus, detail) == 40,
               "KilnModelRefStatus fields");
_Static_assert(offsetof(KilnModelRefApi, resolve) == 8 && offsetof(KilnModelRefApi, generation) == 16 &&
                   offsetof(KilnModelRefApi, status) == 24 && offsetof(KilnModelRefApi, describe) == 32 &&
                   sizeof(KilnModelRefApi) == 40,
               "KilnModelRefApi v1");
_Static_assert(KILN_MODEL_HAS_TEMPLATE == 0x01u && KILN_MODEL_HAS_MODEL == 0x02u && KILN_MODEL_NO_MODEL == 0x04u &&
                   KILN_MODEL_NO_RESOURCE == 0x08u && KILN_MODEL_HAS_BOUNDS == 0x10u &&
                   KILN_MODEL_HAS_GEOMETRY == 0x20u && KILN_MODEL_EMPTY == 0x40u && KILN_MODEL_SKINNED == 0x80u &&
                   KILN_MODEL_LIVE == 0x100u,
               "descriptor flags");
_Static_assert(KILN_MODEL_REASON_NONE == 0 && KILN_MODEL_REASON_NO_MODEL_DATA == 1 && KILN_MODEL_REASON_LAYOUT == 2 &&
                   KILN_MODEL_REASON_NOT_READY == 3 && KILN_MODEL_REASON_STALE == 4 &&
                   KILN_MODEL_REASON_NOT_FOUND == 5 && KILN_MODEL_REASON_MODEL_MISSING == 6,
               "reasons");

int main(void) { return 0; }
