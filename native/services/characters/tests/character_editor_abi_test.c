/* SPDX-License-Identifier: MIT
 * C11 ABI check for native/core/abi/services/kiln_character_editor.h. */
#include <stddef.h>
#include <stdint.h>

#include "services/kiln_character_editor.h"

int main(void) {
    KilnCharEditorStatus st = {0};
    st.size = sizeof(st);
    KilnCharEditorState state = {0};
    state.size = sizeof(state);
    KilnCharEditorItem item = {0};
    item.size = sizeof(item);
    KilnCharEditorRow row = {0};
    row.size = sizeof(row);
    KilnCharEditorTab tab = {0};
    tab.size = sizeof(tab);
    KilnCharEditorPreview prev = {0};
    prev.size = sizeof(prev);
    KilnCharEditorEvent ev = {0};
    ev.size = sizeof(ev);
    return (st.size == 184u && state.size == 232u && item.size == 32u && row.size == 88u && tab.size == 72u &&
            prev.size == 80u && ev.size == 256u && sizeof(KilnCharEditorPresetTile) == 48u && sizeof(KilnCharacterEditorApi) == 128u)
               ? 0
               : 1;
}
