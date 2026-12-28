// SPDX-License-Identifier: MIT
// kiln.ui's drawing slots that are plain Dear ImGui calls (native/core/abi/services/kiln_ui.h): shared by the service
// table (ui.cpp) and the headless preview shim (tools/ui-preview/shim.cpp), so the preview draws with the same code
// the game does. Every slot does nothing (returns false / zeros) outside a frame callback (kui::in_frame()).
#pragma once
#include <algorithm>
#include <cfloat>
#include <cstdint>
#include <cstring>
#include <string>
#include <unordered_map>

#include "imgui.h"
#include "glyph_pictures.h"
#include "imgui_errors.h"
#include "imgui_internal.h"
#include "kiln_api.h"
#include "password_fields.h"
#include "popup_back.h"
#include "services/kiln_ui.h"
#include "services/kiln_ui_blocks.h"
#include "slider.h"
#include "text_glyphs.h"
#include "text_strike.h"

namespace kui {
bool in_frame();
void style_push(uint32_t style);
void style_pop();
bool style_push_font(uint32_t font);  // KILN_UI_FONT_*: pushes it at the current size; false = not loaded, nothing pushed
bool theme_push(KilnHandle theme);    // a mod's theme (0.2.0-dev.29.16); false = no such theme, nothing pushed
bool style_push_font_handle(KilnHandle font);  // a mod font (0.2.0-dev.29.16); false = not in the atlas, nothing pushed
void image_draw(KilnHandle h, float w, float hgt);
bool image_button(const char* id, KilnHandle h, float w, float hgt);
}  // namespace kui

namespace kui_draw {

// These ABI flags are passed straight through to the ImGui build we ship.
#define KUI_FLAG(abi, imgui) static_assert(static_cast<int>(abi) == static_cast<int>(imgui), #abi " must match ImGui")
KUI_FLAG(KILN_UI_WINDOW_NO_TITLE_BAR, ImGuiWindowFlags_NoTitleBar);
KUI_FLAG(KILN_UI_WINDOW_NO_RESIZE, ImGuiWindowFlags_NoResize);
KUI_FLAG(KILN_UI_WINDOW_NO_MOVE, ImGuiWindowFlags_NoMove);
KUI_FLAG(KILN_UI_WINDOW_NO_SCROLLBAR, ImGuiWindowFlags_NoScrollbar);
KUI_FLAG(KILN_UI_WINDOW_NO_COLLAPSE, ImGuiWindowFlags_NoCollapse);
KUI_FLAG(KILN_UI_WINDOW_ALWAYS_AUTO_RESIZE, ImGuiWindowFlags_AlwaysAutoResize);
KUI_FLAG(KILN_UI_WINDOW_NO_BACKGROUND, ImGuiWindowFlags_NoBackground);
KUI_FLAG(KILN_UI_WINDOW_NO_INPUTS, ImGuiWindowFlags_NoInputs);
KUI_FLAG(KILN_UI_WINDOW_NO_SAVED_SETTINGS, ImGuiWindowFlags_NoSavedSettings);
KUI_FLAG(KILN_UI_WINDOW_NO_BRING_TO_FRONT, ImGuiWindowFlags_NoBringToFrontOnFocus);
KUI_FLAG(KILN_UI_WINDOW_ALWAYS_VERTICAL_SCROLLBAR, ImGuiWindowFlags_AlwaysVerticalScrollbar);
KUI_FLAG(KILN_UI_COND_ALWAYS, ImGuiCond_Always);
KUI_FLAG(KILN_UI_COND_ONCE, ImGuiCond_Once);
KUI_FLAG(KILN_UI_COND_FIRST_USE, ImGuiCond_FirstUseEver);
KUI_FLAG(KILN_UI_COND_APPEARING, ImGuiCond_Appearing);
KUI_FLAG(KILN_UI_CHILD_BORDERS, ImGuiChildFlags_Borders);
KUI_FLAG(KILN_UI_CHILD_ALWAYS_PADDING, ImGuiChildFlags_AlwaysUseWindowPadding);
KUI_FLAG(KILN_UI_CHILD_AUTO_RESIZE_Y, ImGuiChildFlags_AutoResizeY);
KUI_FLAG(KILN_UI_CHILD_FRAME_STYLE, ImGuiChildFlags_FrameStyle);
KUI_FLAG(KILN_UI_CHILD_NAV_FLATTENED, ImGuiChildFlags_NavFlattened);
KUI_FLAG(KILN_UI_SELECTABLE_SPAN_ALL_COLUMNS, ImGuiSelectableFlags_SpanAllColumns);
KUI_FLAG(KILN_UI_SELECTABLE_ALLOW_DOUBLE_CLICK, ImGuiSelectableFlags_AllowDoubleClick);
KUI_FLAG(KILN_UI_SELECTABLE_DISABLED, ImGuiSelectableFlags_Disabled);
KUI_FLAG(KILN_UI_SELECTABLE_ALLOW_OVERLAP, ImGuiSelectableFlags_AllowOverlap);
KUI_FLAG(KILN_UI_SELECTABLE_HIGHLIGHT, ImGuiSelectableFlags_Highlight);
KUI_FLAG(KILN_UI_MOUSE_LEFT, ImGuiMouseButton_Left);
KUI_FLAG(KILN_UI_MOUSE_RIGHT, ImGuiMouseButton_Right);
KUI_FLAG(KILN_UI_MOUSE_MIDDLE, ImGuiMouseButton_Middle);
#undef KUI_FLAG

namespace {  // internal linkage: one copy per table that includes this

#define IN_FRAME(ret) \
    if (!kui::in_frame()) return ret

// KilnStr -> NUL-terminated (labels); a few rotating buffers per thread. Every label and text is noted for its glyphs
// (text_glyphs.h): a mod's Chinese label makes the overlay load a CJK font.
const char* z(KilnStr s) {
    kui::note_text(s.ptr, s.len);
    thread_local std::string buf[8];
    thread_local int i = 0;
    std::string& b = buf[i++ & 7];
    b.assign(s.ptr ? s.ptr : "", s.ptr ? s.len : 0);
    return b.c_str();
}

// Immediate drawing (draw_rect, draw_text and their layered forms) follows the look's global alpha, the player's opacity
// (0.2.0-dev.29.16), as ImGui's own widgets do.
ImU32 col(uint32_t rgba) {
    const float a = static_cast<float>(rgba & 0xFF) * std::clamp(ImGui::GetStyle().Alpha, 0.0f, 1.0f);
    return IM_COL32((rgba >> 24) & 0xFF, (rgba >> 16) & 0xFF, (rgba >> 8) & 0xFF, static_cast<int>(a + 0.5f));
}
ImVec4 col4(uint32_t rgba) {
    return ImVec4(((rgba >> 24) & 0xFF) / 255.f, ((rgba >> 16) & 0xFF) / 255.f, ((rgba >> 8) & 0xFF) / 255.f, (rgba & 0xFF) / 255.f);
}



bool KILN_CALL t_begin(KilnStr title, bool* open, uint32_t flags) {
    IN_FRAME(false);
    return ImGui::Begin(z(title), open, static_cast<ImGuiWindowFlags>(flags));
}
// An End or EndChild that would end a window begun outside the drawing (Kiln's own around a mod's) is refused and logged
// once (imgui_errors.h end_allowed, 0.2.0-dev.32.17): ImGui would end it, and everything after would draw in the wrong window.
void KILN_CALL t_end() {
    IN_FRAME();
    if (kui::imerr::end_allowed(false)) ImGui::End();
}
// TextUnformatted; struck (text_strike.h) over the lines ImGui lays out from here, in the text's own colour.
void text_here(const char* begin, const char* end) {
    if (!kui::striking()) {
        ImGui::TextUnformatted(begin, end);
        return;
    }
    ImGuiWindow* w = ImGui::GetCurrentWindow();
    if (w->SkipItems) return;
    const ImVec2 pos(w->DC.CursorPos.x, w->DC.CursorPos.y + w->DC.CurrLineTextBaseOffset);
    const float wrap = w->DC.TextWrapPos >= 0.0f ? ImGui::CalcWrapWidthForPos(w->DC.CursorPos, w->DC.TextWrapPos) : 0.0f;
    ImGui::TextUnformatted(begin, end);
    kui::strike_lines(w->DrawList, ImGui::GetFont(), ImGui::GetFontSize(), pos, ImGui::GetColorU32(ImGuiCol_Text), begin, end, wrap);
}
void KILN_CALL t_text(KilnStr s) { IN_FRAME(); kui::note_text(s.ptr, s.len); text_here(s.ptr, s.ptr + s.len); }
void KILN_CALL t_text_colored(uint32_t rgba, KilnStr s) {
    IN_FRAME();
    kui::note_text(s.ptr, s.len);
    ImGui::PushStyleColor(ImGuiCol_Text, col4(rgba));
    text_here(s.ptr, s.ptr + s.len);
    ImGui::PopStyleColor();
}
void KILN_CALL t_text_wrapped(KilnStr s) {
    IN_FRAME();
    kui::note_text(s.ptr, s.len);
    ImGui::PushTextWrapPos(0.0f);
    text_here(s.ptr, s.ptr + s.len);
    ImGui::PopTextWrapPos();
}
void KILN_CALL t_text_disabled(KilnStr s) {
    IN_FRAME();
    kui::note_text(s.ptr, s.len);
    ImGui::PushStyleColor(ImGuiCol_Text, ImGui::GetStyle().Colors[ImGuiCol_TextDisabled]);
    text_here(s.ptr, s.ptr + s.len);
    ImGui::PopStyleColor();
}
bool KILN_CALL t_button(KilnStr l, float w, float h) { IN_FRAME(false); return ImGui::Button(z(l), ImVec2(w, h)); }
bool KILN_CALL t_small_button(KilnStr l) { IN_FRAME(false); return ImGui::SmallButton(z(l)); }
bool KILN_CALL t_checkbox(KilnStr l, bool* v) { IN_FRAME(false); return v && ImGui::Checkbox(z(l), v); }
bool KILN_CALL t_slider_float(KilnStr l, float* v, float a, float b) { IN_FRAME(false); return v && kui::slider_float(z(l), v, a, b); }
bool KILN_CALL t_slider_int(KilnStr l, int32_t* v, int32_t a, int32_t b) { IN_FRAME(false); return v && ImGui::SliderInt(z(l), v, a, b); }
bool KILN_CALL t_input_text(KilnStr l, char* buf, size_t cap, uint32_t flags) {
    IN_FRAME(false);
    if (buf && cap) kui::note_text(buf, strnlen(buf, cap));
    return buf && cap && ImGui::InputText(z(l), buf, cap, static_cast<ImGuiInputTextFlags>(flags));
}
bool KILN_CALL t_collapsing_header(KilnStr l, uint32_t flags) { IN_FRAME(false); return ImGui::CollapsingHeader(z(l), static_cast<ImGuiTreeNodeFlags>(flags)); }
bool KILN_CALL t_tree_node(KilnStr l) { IN_FRAME(false); return ImGui::TreeNode(z(l)); }
void KILN_CALL t_tree_pop() { IN_FRAME(); ImGui::TreePop(); }
bool KILN_CALL t_selectable(KilnStr l, bool sel) { IN_FRAME(false); return ImGui::Selectable(z(l), sel); }
void KILN_CALL t_separator() { IN_FRAME(); ImGui::Separator(); }
void KILN_CALL t_separator_text(KilnStr s) { IN_FRAME(); ImGui::SeparatorText(z(s)); }
void KILN_CALL t_same_line(float off, float sp) { IN_FRAME(); ImGui::SameLine(off, sp); }
void KILN_CALL t_spacing() { IN_FRAME(); ImGui::Spacing(); }
void KILN_CALL t_push_id(KilnStr id) { IN_FRAME(); ImGui::PushID(id.ptr, id.ptr + id.len); }
void KILN_CALL t_pop_id() { IN_FRAME(); ImGui::PopID(); }
void KILN_CALL t_set_next_window_pos(float x, float y, uint32_t cond, float px, float py) {
    IN_FRAME();
    ImGui::SetNextWindowPos(ImVec2(x, y), static_cast<ImGuiCond>(cond), ImVec2(px, py));
}
void KILN_CALL t_set_next_window_size(float w, float h, uint32_t cond) { IN_FRAME(); ImGui::SetNextWindowSize(ImVec2(w, h), static_cast<ImGuiCond>(cond)); }
void KILN_CALL t_set_next_window_size_constraints(float min_w, float min_h, float max_w, float max_h) {
    IN_FRAME();
    ImGui::SetNextWindowSizeConstraints(ImVec2(min_w, min_h), ImVec2(max_w, max_h));
}
void KILN_CALL t_set_next_window_bg_alpha(float a) { IN_FRAME(); ImGui::SetNextWindowBgAlpha(a); }
void KILN_CALL t_progress_bar(float f, float w, float h, KilnStr overlay) {
    IN_FRAME();
    ImGui::ProgressBar(f, ImVec2(w, h), overlay.len ? z(overlay) : nullptr);
}
bool KILN_CALL t_begin_table(KilnStr id, int32_t cols, uint32_t flags) {
    IN_FRAME(false);
    return cols > 0 && cols <= 64 && ImGui::BeginTable(z(id), cols, static_cast<ImGuiTableFlags>(flags));
}
void KILN_CALL t_table_setup_column(KilnStr l, uint32_t flags, float w) { IN_FRAME(); ImGui::TableSetupColumn(z(l), static_cast<ImGuiTableColumnFlags>(flags), w); }
void KILN_CALL t_table_headers_row() { IN_FRAME(); ImGui::TableHeadersRow(); }
void KILN_CALL t_table_next_row() { IN_FRAME(); ImGui::TableNextRow(); }
bool KILN_CALL t_table_next_column() { IN_FRAME(false); return ImGui::TableNextColumn(); }
void KILN_CALL t_end_table() { IN_FRAME(); ImGui::EndTable(); }
// The sort each table instance (the same id drawn twice in one frame is one ImGui table with two instances) answered last,
// and the frame it was new in. table_sort_specs' changed is "not the sort this instance answered last", for every read in
// that frame, so no read has a side effect another read can see. Dear ImGui's own SpecsDirty is neither used nor cleared
// (nothing in ImGui reads it): it is one flag for all instances and all readers, and it is also set when the sort is the
// same as before. Nothing here depends on the mod's EndTable (the draw scope's recovery can end the table instead), and a
// frame without a read loses nothing. One entry for each instance ever read, as ImGui keeps its ImGuiTable.
struct SortRead {
    int column = -1;       // the sort answered last; -1: none yet
    int direction = 0;
    int frame = -1;        // the frame of the last read
    bool changed = false;  // what the reads in that frame answer
};
inline std::unordered_map<ImGuiID, SortRead>& sort_reads() {  // by table instance id; frame callbacks only (one thread)
    static std::unordered_map<ImGuiID, SortRead> m;
    return m;
}
// A sortable table's current sort (ImGui's TableGetSortSpecs): the sorted column and its direction, and whether this
// frame is the one the table (this instance of it) first answers that sort in.
bool KILN_CALL t_table_sort_specs(KilnUiTableSort* out) {
    IN_FRAME(false);
    if (!out || out->size < sizeof(KilnUiTableSort)) return false;
    ImGuiTableSortSpecs* specs = ImGui::TableGetSortSpecs();  // null: no current table, or one that is not sortable
    if (!specs) return false;
    ImGuiTable* table = ImGui::GetCurrentTable();
    // A sort on a column that no longer sorts (NoSort since, or the player's sort in imgui.ini from before): ImGui keeps
    // it, without an arrow. Dropped, so the table goes to its first sort like one that never had another.
    while (specs->SpecsCount > 0 && (table->Columns[specs->Specs[0].ColumnIndex].Flags & ImGuiTableColumnFlags_NoSort)) {
        table->Columns[specs->Specs[0].ColumnIndex].SortOrder = -1;
        table->IsSortSpecsDirty = true;
        ImGui::TableSortSpecsBuild(table);
    }
    if (specs->SpecsCount <= 0) return false;  // every column NoSort: no sort
    const ImGuiTableColumnSortSpecs& s = specs->Specs[0];
    SortRead& r = sort_reads()[ImGui::TableGetInstanceID(table, table->InstanceCurrent)];
    if (const int frame = ImGui::GetFrameCount(); r.frame != frame) r.changed = false, r.frame = frame;
    if (r.column != s.ColumnIndex || r.direction != s.SortDirection) {
        r.changed = true;
        r.column = s.ColumnIndex;
        r.direction = s.SortDirection;
    }
    out->column = static_cast<uint32_t>(s.ColumnIndex);
    out->direction = s.SortDirection == ImGuiSortDirection_Descending ? KILN_UI_SORT_DESCENDING : KILN_UI_SORT_ASCENDING;
    out->changed = r.changed ? 1u : 0u;
    return true;
}
bool KILN_CALL t_begin_tab_bar(KilnStr id) { IN_FRAME(false); return ImGui::BeginTabBar(z(id)); }
bool KILN_CALL t_begin_tab_item(KilnStr l) { IN_FRAME(false); return ImGui::BeginTabItem(z(l)); }
void KILN_CALL t_end_tab_item() { IN_FRAME(); ImGui::EndTabItem(); }
void KILN_CALL t_end_tab_bar() { IN_FRAME(); ImGui::EndTabBar(); }
bool KILN_CALL t_begin_child(KilnStr id, float w, float h, uint32_t flags) {
    IN_FRAME(false);
    return ImGui::BeginChild(z(id), ImVec2(w, h), ImGuiChildFlags_Borders, static_cast<ImGuiWindowFlags>(flags));
}
void KILN_CALL t_end_child() {
    IN_FRAME();
    if (kui::imerr::end_allowed(true)) ImGui::EndChild();
}
bool KILN_CALL t_is_item_hovered() { IN_FRAME(false); return ImGui::IsItemHovered(); }
void KILN_CALL t_set_tooltip(KilnStr s) {
    IN_FRAME();
    const char* p = s.ptr ? s.ptr : "";
    const size_t n = s.ptr ? s.len : 0;
    kui::note_text(p, n);
    if (ImGui::BeginTooltipEx(ImGuiTooltipFlags_OverridePrevious, ImGuiWindowFlags_None)) {
        const float font_wrap = ImGui::GetFontSize() * 30.0f;
        const float display_w = ImGui::GetIO().DisplaySize.x;
        const float wrap_w = display_w > 0.0f ? std::min(font_wrap, std::max(1.0f, display_w * 0.45f)) : font_wrap;
        ImGui::PushTextWrapPos(ImGui::GetCursorPosX() + wrap_w);
        ImGui::TextUnformatted(p, p + n);
        ImGui::PopTextWrapPos();
        ImGui::EndTooltip();
    }
}
void KILN_CALL t_draw_text(float x, float y, uint32_t rgba, float size, KilnStr s) {
    IN_FRAME();
    ImDrawList* dl = ImGui::GetForegroundDrawList();
    const float fs = size > 0 ? size : ImGui::GetFontSize();
    kui::note_text(s.ptr, s.len);
    ImFont* font = ImGui::GetFont();
    for (const float at : {1.0f, 0.0f}) {  // the shadow, then the text; each with its own bar when struck
        const ImU32 color = at > 0 ? col((rgba & 0xFF) * 3 / 4) : col(rgba);
        dl->AddText(font, fs, ImVec2(x + at, y + at), color, s.ptr, s.ptr + s.len);
        if (kui::striking()) kui::strike_lines(dl, font, fs, ImVec2(x + at, y + at), color, s.ptr, s.ptr + s.len, 0.0f);
    }
}
void KILN_CALL t_draw_rect(float x0, float y0, float x1, float y1, uint32_t rgba, float rounding, int32_t filled) {
    IN_FRAME();
    ImDrawList* dl = ImGui::GetForegroundDrawList();
    if (filled) dl->AddRectFilled(ImVec2(x0, y0), ImVec2(x1, y1), col(rgba), rounding);
    else dl->AddRect(ImVec2(x0, y0), ImVec2(x1, y1), col(rgba), rounding);
}
void KILN_CALL t_text_size(KilnStr s, float size, float* w, float* h) {
    if (!kui::in_frame()) {
        if (w) *w = 0;
        if (h) *h = 0;
        return;
    }
    const float fs = size > 0 ? size : ImGui::GetFontSize();
    kui::note_text(s.ptr, s.len);
    const ImVec2 v = ImGui::GetFont()->CalcTextSizeA(fs, FLT_MAX, 0.0f, s.ptr, s.ptr + s.len);
    if (w) *w = v.x;
    if (h) *h = v.y;
}

void KILN_CALL t_push_style(uint32_t s) { IN_FRAME(); kui::style_push(s); }
void KILN_CALL t_pop_style() { IN_FRAME(); kui::style_pop(); }
void KILN_CALL t_image(KilnHandle h, float w, float hh) { IN_FRAME(); kui::image_draw(h, w, hh); }
bool KILN_CALL t_image_button(KilnStr id, KilnHandle h, float w, float hh) { IN_FRAME(false); return kui::image_button(z(id), h, w, hh); }
void KILN_CALL t_set_next_window_focus() { IN_FRAME(); ImGui::SetNextWindowFocus(); }
bool KILN_CALL t_combo(KilnStr l, int32_t* index, const char* items) {
    IN_FRAME(false);
    if (items)  // the items: texts each ended by a NUL, the list by a second one
        for (const char* it = items; *it; it += std::strlen(it) + 1) kui::note_text(it, std::strlen(it));
    return index && items && ImGui::Combo(z(l), index, items);
}
bool KILN_CALL t_input_multiline(KilnStr l, char* buf, size_t cap, float w, float h) {
    IN_FRAME(false);
    if (buf && cap) kui::note_text(buf, strnlen(buf, cap));
    return buf && cap && ImGui::InputTextMultiline(z(l), buf, cap, ImVec2(w, h), kui::glyphs::take_wrap());
}
void KILN_CALL t_dummy(float w, float h) { IN_FRAME(); ImGui::Dummy(ImVec2(w, h)); }
// The window being drawn, not the child region inside it (ImGui's RootWindow; a popup is its own root).
void KILN_CALL t_outer_window_rect(float* x, float* y, float* w, float* h) {
    ImVec2 p(0, 0), s(0, 0);
    if (kui::in_frame()) {
        const ImGuiWindow* root = ImGui::GetCurrentWindowRead()->RootWindow;
        p = root->Pos;
        s = root->Size;
    }
    if (x) *x = p.x;
    if (y) *y = p.y;
    if (w) *w = s.x;
    if (h) *h = s.y;
}
void KILN_CALL t_window_rect(float* x, float* y, float* w, float* h) {
    ImVec2 p(0, 0), s(0, 0);
    if (kui::in_frame()) {
        p = ImGui::GetWindowPos();
        s = ImGui::GetWindowSize();
    }
    if (x) *x = p.x;
    if (y) *y = p.y;
    if (w) *w = s.x;
    if (h) *h = s.y;
}
bool KILN_CALL t_is_item_clicked(uint32_t button) {
    IN_FRAME(false);
    return button < 3 && ImGui::IsItemClicked(static_cast<ImGuiMouseButton>(button));
}

#include "draw_slots_v3.inl"
#include "draw_slots_v4.inl"
#include "draw_slots_looks.inl"
#include "draw_slots_blocks.inl"
#include "draw_slots_pointer.inl"
#include "draw_slots_window.inl"

}  // namespace
}  // namespace kui_draw
