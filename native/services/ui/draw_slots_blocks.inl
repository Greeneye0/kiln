// SPDX-License-Identifier: MIT
// kiln.ui.blocks v1 drawing slots (kiln_ui_blocks.h): controlled tabs and trees, the last item's edit state and a text
// field with Kiln's own flags, for the richer UI blocks (dossier 09); masked fields (KUI_INPUT_PASSWORD, mod API 0.2.30);
// aligned table header labels (table_header_label, 0.2.0-dev.33, GitHub issue 276). Included by draw_slots.h inside its namespace;
// plain Dear ImGui calls. Kiln's flag values are mapped to ImGui's by name, never passed through.

bool KILN_CALL t_begin_tab_item_ex(KilnStr l, uint32_t flags) {
    IN_FRAME(false);
    return ImGui::BeginTabItem(z(l), nullptr, (flags & KUI_TAB_SELECT) ? ImGuiTabItemFlags_SetSelected : ImGuiTabItemFlags_None);
}
void KILN_CALL t_set_next_item_open(bool open, uint32_t condition) {
    IN_FRAME();
    if (condition != KUI_COND_ALWAYS) return;  // v1: Always only
    ImGui::SetNextItemOpen(open, ImGuiCond_Always);
}
uint32_t KILN_CALL t_item_state() {
    IN_FRAME(0u);
    uint32_t s = 0;
    if (ImGui::IsItemActive()) s |= KUI_ITEM_ACTIVE;
    if (ImGui::IsItemDeactivated()) s |= KUI_ITEM_DEACTIVATED;
    if (ImGui::IsItemDeactivatedAfterEdit()) s |= KUI_ITEM_DEACTIVATED_AFTER_EDIT;
    if (ImGui::IsItemEdited()) s |= KUI_ITEM_EDITED;
    return s;
}
// ImGui sizes its own copy of a field's text when an editable field is activated (InputTextState::TextA = buf_size + 1),
// and bounds what it inserts by each frame's buf_size: a capacity that grows while the field has the keyboard would let
// typed bytes land past that copy. While this field is the active one, keep the capacity it was activated with; it gets
// the new one when it is activated again. A smaller capacity is ImGui's own bound. Never in a frame where ImGui sizes the
// copy again from this frame's capacity (it re-initialises the field): when the field changes between read-only and
// editable, or between one line and several, or reloads the caller's buffer. A field activated read-only keeps another
// field's copy (read-only never resizes it), so forcing that size on its first editable frame would overflow it.
size_t active_text_cap(const char* label, size_t cap, bool read_only, bool multiline) {
    const ImGuiContext& g = *GImGui;
    const ImGuiInputTextState& st = g.InputTextState;
    const ImGuiID id = ImGui::GetID(label);
    if (id == 0 || g.ActiveId != id || st.ID != id || st.TextA.Size <= 0) return cap;
    // the flags it was drawn with last (ImGui compares them, and its stb state's single_line, to decide on a re-init)
    const bool was_read_only = (st.Flags & ImGuiInputTextFlags_ReadOnly) != 0;
    const bool was_multiline = (st.Flags & ImGuiInputTextFlags_Multiline) != 0;
    if (read_only || was_read_only || was_multiline != multiline || st.WantReloadUserBuf) return cap;
    return std::min(cap, static_cast<size_t>(st.TextA.Size - 1));
}
bool KILN_CALL t_input_text_ex(KilnStr l, char* buf, size_t cap, uint32_t flags, float w, float h) {
    IN_FRAME(false);
    if (!buf || !cap) return false;
    const bool masked = (flags & KUI_INPUT_PASSWORD) != 0;
    if (masked && (flags & KUI_INPUT_MULTILINE)) return false;  // a masked field is one line: refused, nothing drawn
    if (!masked) kui::note_text(buf, strnlen(buf, cap));  // a masked field draws no glyph of its text
    const char* label = z(l);
    cap = active_text_cap(label, cap, (flags & KUI_INPUT_READ_ONLY) != 0, (flags & KUI_INPUT_MULTILINE) != 0);
    ImGuiInputTextFlags f = ImGuiInputTextFlags_None;
    if (flags & KUI_INPUT_READ_ONLY) f |= ImGuiInputTextFlags_ReadOnly;
    if (masked) {
        // ImGui's password mode (a mask, no copy or cut); no undo shortcuts either. password_fields.h wipes ImGui's copies.
        f |= ImGuiInputTextFlags_Password | ImGuiInputTextFlags_NoUndoRedo;
        if (flags & KUI_INPUT_ENTER_RETURNS) f |= ImGuiInputTextFlags_EnterReturnsTrue;
        if (w > 0.0f) ImGui::SetNextItemWidth(w);
        const ImGuiID id = ImGui::GetID(label);
        kui::password_drawn(id);
        ImGuiInputTextDeactivatedState& ds = GImGui->InputTextDeactivatedState;
        const bool deactivated = ds.ID == id;
        const bool r = ImGui::InputText(label, buf, cap, f);
        if (GImGui->InputTextState.ID == id) kui::g_password_ids.owner = id;
        // a field that lost the keyboard earlier in this frame (to a field drawn above it) gets its last text back here, and
        // ImGui then forgets whose copy that was (its id goes to 0): the copy goes now, while it is still known to be ours
        if (deactivated && ds.ID != id) kui::wipe_vector(ds.TextA);
        return r;
    }
    if (kui::password_any()) kui::password_forget(ImGui::GetID(label));  // drawn plain: not a masked field any more
    if (flags & KUI_INPUT_MULTILINE) return ImGui::InputTextMultiline(label, buf, cap, ImVec2(w, h), f);
    if (flags & KUI_INPUT_ENTER_RETURNS) f |= ImGuiInputTextFlags_EnterReturnsTrue;
    if (w > 0.0f) ImGui::SetNextItemWidth(w);
    return ImGui::InputText(label, buf, cap, f);
}
uint32_t KILN_CALL t_input_flags() { return KUI_INPUT_ENTER_RETURNS | KUI_INPUT_READ_ONLY | KUI_INPUT_MULTILINE | KUI_INPUT_PASSWORD; }

// A header cell's label placed by align (0 left .. 1 right) in the cell, for a column whose ImGui header label is off
// (ImGuiTableColumnFlags_NoHeaderLabel): TableHeader always draws its label at the cell's left (0.2.0-dev.33, issue 276).
// Mirrors TableHeader (imgui_tables.cpp, 1.93.0): the same line and font, cut with an ellipsis at the cell's edge (before a
// sort arrow), the full width fed to the column's fit-to-contents width without moving the cursor. Draw list only: the
// header item ImGui submitted for this cell stays the one that is clicked, hovered and opens the context menu.
float header_label_x(float min_x, float max_x, float width, float align) {
    if (!(align > 0.0f)) align = 0.0f;  // not a number: left
    if (align > 1.0f) align = 1.0f;
    return min_x + std::max(0.0f, (max_x - min_x - width) * align);
}
bool KILN_CALL t_table_header_label(int32_t column, KilnStr l, float align) {
    IN_FRAME(false);
    ImGuiContext& g = *GImGui;
    ImGuiTable* table = g.CurrentTable;
    if (!table || table->HostSkipItems || !table->IsInsideRow || !(table->RowFlags & ImGuiTableRowFlags_Headers)) return false;
    if (column < 0 || column >= table->ColumnsCount) return false;
    ImGuiWindow* window = g.CurrentWindow;
    ImGuiTableColumn* c = &table->Columns[column];
    if (table->CurrentColumn < 0 || !c->IsRequestOutput || c->IsSkipItems) return false;
    const char* label = z(l);
    const char* end = ImGui::FindRenderedTextEnd(label);
    const ImVec2 size = ImGui::CalcTextSize(label, end, false);
    const ImRect cell = ImGui::TableGetCellBgRect(table, column);
    const float y = table->RowPosY1 + table->RowCellPaddingY;  // TableBeginCell's cursor: where TableHeader put its label
    const float h = std::max(size.y, table->RowMinHeight - table->RowCellPaddingY * 2.0f);
    // the sort arrow (and order) TableHeader drew at the cell's right, as it reserves them
    float reserved = 0.0f;
    if ((table->Flags & ImGuiTableFlags_Sortable) && !(c->Flags & ImGuiTableColumnFlags_NoSort) && c->SortOrder != -1) {
        reserved = ImTrunc(g.FontSize * 0.65f + g.Style.FramePadding.x);
        if (c->SortOrder > 0) {
            char suffix[4] = "";
            ImFormatString(suffix, IM_COUNTOF(suffix), "%d", c->SortOrder + 1);
            reserved += g.Style.ItemInnerSpacing.x + ImGui::CalcTextSize(suffix).x;
        }
    }
    const float ellipsis_max = std::max(cell.Max.x - reserved, c->WorkMinX);
    const float x = header_label_x(c->WorkMinX, std::min(c->WorkMaxX, ellipsis_max), size.x, align);
    c->ContentMaxXHeadersUsed = std::max(c->ContentMaxXHeadersUsed, std::min(c->WorkMinX + size.x + reserved, cell.Max.x));
    c->ContentMaxXHeadersIdeal = std::max(c->ContentMaxXHeadersIdeal, c->WorkMinX + size.x + reserved);
    const ImVec2 bottom_right(cell.Max.x, std::max(cell.Max.y, cell.Min.y + h + g.Style.CellPadding.y * 2.0f));  // TableHeader's bb
    // ImGui excludes NoHeaderLabel names when computing the row height. Reserve the lines we actually draw.
    table->RowPosY2 = std::max(table->RowPosY2, bottom_right.y);
    // Select just the draw channel and clip, leaving TableHeadersRow's cursor on the last column.
    // Otherwise the caller's first TableNextColumn can append to the header instead of starting a body row.
    ImGui::TablePushColumnChannel(column);
    ImGui::RenderTextEllipsis(window->DrawList, ImVec2(x, y), ImVec2(ellipsis_max, bottom_right.y), ellipsis_max, label, end, &size);
    // a cut label shows in full when the player points at it, as TableHeader's does
    if (size.x > ellipsis_max - x && g.ActiveId == 0 && ImGui::IsWindowHovered() && ImGui::IsMouseHoveringRect(cell.Min, bottom_right))
        ImGui::SetTooltip("%.*s", static_cast<int>(end - label), label);
    ImGui::TablePopColumnChannel();
    return true;
}
