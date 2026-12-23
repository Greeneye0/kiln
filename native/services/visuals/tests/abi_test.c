/* SPDX-License-Identifier: MIT */
#include <stddef.h>
#include <string.h>
#include "services/kiln_visuals.h"

_Static_assert(KILN_VISUAL_HEAD == 0, "HEAD slot enum");
_Static_assert(KILN_VISUAL_UPPER_BODY == 1, "UPPER_BODY slot enum");
_Static_assert(KILN_VISUAL_ARMS == 2, "ARMS slot enum");
_Static_assert(KILN_VISUAL_LOWER_BODY == 3, "LOWER_BODY slot enum");
_Static_assert(KILN_VISUAL_FEET == 4, "FEET slot enum");
_Static_assert(KILN_VISUAL_SHIELD == 5, "SHIELD slot enum");
_Static_assert(KILN_VISUAL_MAIN_HAND == 6, "MAIN_HAND slot enum");
_Static_assert(KILN_VISUAL_GLIDER == 7, "GLIDER slot enum");
_Static_assert(KILN_VISUAL_SKIN == 8, "SKIN slot enum");
_Static_assert(KILN_VISUAL_EYEBROWS == 9, "EYEBROWS slot enum");
_Static_assert(KILN_VISUAL_EYES == 10, "EYES slot enum");
_Static_assert(KILN_VISUAL_HAIR == 11, "HAIR slot enum");
_Static_assert(KILN_VISUAL_BEARD == 12, "BEARD slot enum");
_Static_assert(KILN_VISUAL_BODY_HEAD == 13, "BODY_HEAD slot enum");
_Static_assert(KILN_VISUAL_BODY_EYEBROW == 14, "BODY_EYEBROW slot enum");
_Static_assert(KILN_VISUAL_BODY_NECK == 15, "BODY_NECK slot enum");
_Static_assert(KILN_VISUAL_BODY_COLLAR == 16, "BODY_COLLAR slot enum");
_Static_assert(KILN_VISUAL_BODY_CHEST == 17, "BODY_CHEST slot enum");
_Static_assert(KILN_VISUAL_BODY_WAIST == 18, "BODY_WAIST slot enum");
_Static_assert(KILN_VISUAL_BODY_CROTCH == 19, "BODY_CROTCH slot enum");
_Static_assert(KILN_VISUAL_BODY_UPPER_ARMS == 20, "BODY_UPPER_ARMS slot enum");
_Static_assert(KILN_VISUAL_BODY_LOWER_ARMS == 21, "BODY_LOWER_ARMS slot enum");
_Static_assert(KILN_VISUAL_BODY_HANDS == 22, "BODY_HANDS slot enum");
_Static_assert(KILN_VISUAL_BODY_UPPER_LEGS == 23, "BODY_UPPER_LEGS slot enum");
_Static_assert(KILN_VISUAL_BODY_LOWER_LEGS == 24, "BODY_LOWER_LEGS slot enum");
_Static_assert(KILN_VISUAL_BODY_FEET == 25, "BODY_FEET slot enum");
_Static_assert(KILN_VISUAL_SLOT_COUNT == 26, "SLOT_COUNT");

_Static_assert(KILN_VISUAL_NONE == 0, "NONE mode");
_Static_assert(KILN_VISUAL_ITEM == 1, "ITEM mode");
_Static_assert(KILN_VISUAL_HIDE == 2, "HIDE mode");
_Static_assert(KILN_VISUAL_KEEP == 3, "KEEP mode (v2)");

_Static_assert(KILN_VISUAL_FLAG_NONE == 0, "FLAG_NONE");
_Static_assert(KILN_VISUAL_FLAG_APPLY_WHEN_EMPTY == 1u, "APPLY_WHEN_EMPTY");
_Static_assert(KILN_VISUAL_FLAG_OVERRIDE_DYE == 2u, "OVERRIDE_DYE");
_Static_assert(KILN_VISUAL_FLAG_CLEAR_DYE == 4u, "CLEAR_DYE");
_Static_assert(KILN_VISUAL_FLAG_PRESERVE_ANIM_SETS == 8u, "PRESERVE_ANIM_SETS");
_Static_assert(KILN_VISUAL_FLAG_LOCAL_PREVIEW == 16u, "LOCAL_PREVIEW");
_Static_assert(KILN_VISUAL_FLAG_COLORS == 32u, "COLORS (v2)");
_Static_assert(KILN_VISUAL_FLAG_BASE_LAYER == 64u, "BASE_LAYER (v2)");

_Static_assert(sizeof(KilnVisualOverride) == 32, "KilnVisualOverride size == 32");
_Static_assert(sizeof(KilnVisualsStatus) == 148, "KilnVisualsStatus size == 148");
_Static_assert(sizeof(KilnVisualColors) == 16, "KilnVisualColors size == 16");
_Static_assert(offsetof(KilnVisualColors, color0) == 0, "color0");
_Static_assert(offsetof(KilnVisualColors, color1) == 4, "color1");
_Static_assert(offsetof(KilnVisualColors, color2) == 8, "color2");
_Static_assert(offsetof(KilnVisualColors, reserved) == 12, "reserved");
_Static_assert(sizeof(KilnVisualsApi) == 160 && offsetof(KilnVisualsApi, creature_drawables) == 96 &&
               offsetof(KilnVisualsApi, attachment_current) == 104 && offsetof(KilnVisualsApi, hide_attachments) == 112,
               "v2 with the independent visibility tail");
_Static_assert(offsetof(KilnVisualsApi, model_bounds) == 120 && sizeof(KilnVisualsModelBox) == 24 &&
               offsetof(KilnVisualsModelBox, local_max) == 12, "portable model box");
_Static_assert(sizeof(KilnVisualsAttachmentHide) == 240, "attachment plus expiry");
_Static_assert(offsetof(KilnVisualsApi, body_shapes) == 128, "body_shapes slot (char-1b-body)");
_Static_assert(offsetof(KilnVisualsApi, creature_models) == 136 && offsetof(KilnVisualsApi, creature_model_state) == 144 &&
               offsetof(KilnVisualsApi, model_guid) == 152, "creature model slots (0.2.0-dev.33.28)");
_Static_assert(sizeof(KilnVisualsCreatureModel) == 36 && offsetof(KilnVisualsCreatureModel, template_guid) == 4 &&
               offsetof(KilnVisualsCreatureModel, model_guid) == 20, "creature model row");
_Static_assert(sizeof(KilnVisualsCreatureModelState) == 48 && offsetof(KilnVisualsCreatureModelState, state) == 4 &&
               offsetof(KilnVisualsCreatureModelState, own_model) == 16 &&
               offsetof(KilnVisualsCreatureModelState, drawn_model) == 32, "creature model state");
_Static_assert(sizeof(KilnVisualsBodyShape) == 16 && offsetof(KilnVisualsBodyShape, height) == 4 &&
               offsetof(KilnVisualsBodyShape, width) == 8 && offsetof(KilnVisualsBodyShape, labels) == 12,
               "KilnVisualsBodyShape layout");
_Static_assert(KILN_VISUALS_BODY_REPLACE == 1u, "BODY_REPLACE flag");
_Static_assert(offsetof(KilnVisualsApi, creature_attachments) == 88, "creature_attachments slot (33.x)");
_Static_assert(sizeof(KilnVisualsAttachment) == 232, "KilnVisualsAttachment size == 232");
_Static_assert(offsetof(KilnVisualsAttachment, child) == 4, "child");
_Static_assert(offsetof(KilnVisualsAttachment, slot) == 20, "slot");
_Static_assert(offsetof(KilnVisualsAttachment, session) == 32, "session");
_Static_assert(offsetof(KilnVisualsAttachment, template_guid) == 40, "template_guid");
_Static_assert(offsetof(KilnVisualsAttachment, model_guid) == 56, "model_guid");
_Static_assert(offsetof(KilnVisualsAttachment, point) == 72, "point");
_Static_assert(offsetof(KilnVisualsAttachment, template_name) == 104, "template_name");
_Static_assert(sizeof(KilnVisualsAttachmentList) == 24, "KilnVisualsAttachmentList size == 24");
_Static_assert(KILN_VISUALS_ATTACH_SERVER_SLOT == 16u && KILN_VISUALS_ATTACH_MODEL == 8, "attachment flag and reason values");

_Static_assert(offsetof(KilnVisualsApi, set) == 8, "set slot");
_Static_assert(offsetof(KilnVisualsApi, set_batch) == 16, "set_batch slot");
_Static_assert(offsetof(KilnVisualsApi, clear_slot) == 24, "clear_slot slot");
_Static_assert(offsetof(KilnVisualsApi, clear_entity) == 32, "clear_entity slot");
_Static_assert(offsetof(KilnVisualsApi, clear_owner) == 40, "clear_owner slot");
_Static_assert(offsetof(KilnVisualsApi, get_effective) == 48, "get_effective slot");
_Static_assert(offsetof(KilnVisualsApi, status) == 56, "status slot");
_Static_assert(offsetof(KilnVisualsApi, set_ex) == 64, "set_ex slot (v2 tail)");
_Static_assert(offsetof(KilnVisualsApi, set_batch_ex) == 72, "set_batch_ex slot (v2 tail)");
_Static_assert(offsetof(KilnVisualsApi, get_effective_ex) == 80, "get_effective_ex slot (v2 tail)");

int main(void) {
    if (strcmp(KILN_VISUALS_SERVICE, "kiln.visuals") != 0) return 1;
    if (KILN_VISUALS_VERSION != 2u) return 2;
    return 0;
}
