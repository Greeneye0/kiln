// SPDX-License-Identifier: MIT
// The render harness's `components` scene (lane B1): plate 13 of the approved design ("Default components",
// kiln-ui-mock/renders/13-components.png), every control of kiln.ui.widgets in its six states (normal, hover, pressed,
// focused, disabled, error), drawn through the service table as a mod would call it. The specimen states come from
// kui::widgets_specimen (no input is faked). Included by harness.cpp inside its namespace, after its helpers (S, tokens,
// text, rect, nine); no includes of its own.
//
// The plate is 2400 x 2520 CSS pixels at one pixel per unit: compare at that size with
//   run.sh --scene components --size 2400x2520 --game-ui-scale 1.25
// (the game canvas of a 2400-wide picture at UI scale 1.25 is one pixel per unit). Other sizes draw the same sheet at their
// scale, cut at the bottom.

const KilnUiWidgetsApi* W() { return kui::widgets_table(); }
KilnStr ks(const char* s) { return KilnStr{s, s ? std::strlen(s) : 0}; }

void scene_components() {
    const float s = S(), Wd = kui::g_w;
    const KilnUiTokens t = tokens();
    const KilnUiWidgetsApi* w = W();
    // the sheet's own surfaces (components.css): the page, the header and footer rules, the matrix rows
    const uint32_t page = t.colors[KILN_UI_TOKEN_BAR], head_row = t.colors[KILN_UI_TOKEN_FIELD];
    const uint32_t even = 0x292d3dffu, odd = 0x272b39ffu, row_line = 0x525460ffu, cell_line = 0x575a663du;
    const float pad_x = 56 * s, top = 35 * s, label_w = 290 * s;
    const float x0 = pad_x, x1 = std::max(x0 + 400 * s, Wd - pad_x), col_w = (x1 - x0 - label_w) / 6;
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(kui::g_w, kui::g_h));
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(0, 0));
    ImGui::PushStyleVar(ImGuiStyleVar_WindowBorderSize, 0.0f);
    ImGui::Begin("components", nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoSavedSettings |
                                            ImGuiWindowFlags_NoScrollWithMouse | ImGuiWindowFlags_NoBringToFrontOnFocus);
    ImGui::PopStyleVar(2);
    ImDrawList* d = ImGui::GetWindowDrawList();
    auto fill = [&](float a, float b, float c, float e, uint32_t rgba) {
        d->AddRectFilled(ImVec2(a, b), ImVec2(c, e), IM_COL32(rgba >> 24, (rgba >> 16) & 255, (rgba >> 8) & 255, rgba & 255));
    };
    auto draw = [&](uint32_t style, float x, float y, const char* str, uint32_t flags = 0, float units = 0) {
        T()->text(style, x, y, ks(str), units, flags, KILN_UI_LAYER_WINDOW);
    };
    fill(0, 0, kui::g_w, kui::g_h, page);
    // the title: Kiln's ember mark and the caps title, the subtitle at the right, a gold-brown rule under them
    const float mark = 46 * s, head = std::max(mark, 45 * 1.1f * s), ty = top + head * 0.5f;  // the h1's line: 1.1 em
    fill(x0, ty - mark * 0.5f, x0 + mark, ty + mark * 0.5f, t.colors[KILN_UI_TOKEN_EMBER]);
    fill(x0 + mark * 0.3f, ty - mark * 0.2f, x0 + mark * 0.7f, ty + mark * 0.5f, page);
    draw(KILN_TEXT_STYLE_UI_SCREEN_TITLE, x0 + mark + 18 * s, ty, "Default components", KILN_RENDER_TEXT_CENTER_Y, 45);
    draw(KILN_TEXT_STYLE_UI_SECONDARY, x1, ty, "Enshrouded \xc2\xb7 Game look", KILN_RENDER_TEXT_RIGHT | KILN_RENDER_TEXT_CENTER_Y, 22);
    float y = std::round(top + head + 23 * s);
    fill(x0, y, x1, y + s, 0xa38c67ffu);
    y += s + 12 * s;
    // the column heads
    const char* states[] = {"Normal", "Hover", "Pressed", "Focused", "Disabled", "Error"};
    fill(x0, y, x1, y + 56 * s, head_row);
    fill(x0, y + 55 * s, x1, y + 56 * s, row_line);
    draw(KILN_TEXT_STYLE_UI_CAPTION, x0 + 22 * s, y + 28 * s, "Widget", KILN_RENDER_TEXT_CENTER_Y, 18);
    for (int c = 0; c < 6; ++c)
        draw(KILN_TEXT_STYLE_UI_CAPTION, x0 + label_w + col_w * (c + 0.5f), y + 28 * s, states[c], KILN_RENDER_TEXT_CENTER_X | KILN_RENDER_TEXT_CENTER_Y, 18);
    y += 56 * s;

    // the rows: a label and a drawing per state; each sample is centred in its cell from its size last frame
    struct Row {
        const char* name;
        const char* error;
        bool tall;
        int kind;
    };
    enum { kPrimary, kSecondary, kDestructive, kToggleOff, kToggleOn, kCheckClear, kCheckOn, kSlider, kDropClosed, kDropOpen, kField,
           kSearch, kTabs, kListRow, kCard, kTooltip, kScrollbar, kBadge, kProgress, kSlot };
    const Row rows[] = {
        {"Primary button", "Could not open", false, kPrimary},     {"Secondary button", "Unavailable", false, kSecondary},
        {"Destructive button", "Remove failed", false, kDestructive}, {"Toggle \xc2\xb7 off", "Locked by server", false, kToggleOff},
        {"Toggle \xc2\xb7 on", "Could not save", false, kToggleOn}, {"Checkbox \xc2\xb7 clear", "Required", false, kCheckClear},
        {"Checkbox \xc2\xb7 checked", "Could not save", false, kCheckOn}, {"Slider", "Out of range", false, kSlider},
        {"Dropdown \xc2\xb7 closed", "Choice unavailable", false, kDropClosed}, {"Dropdown \xc2\xb7 open", "Choice unavailable", true, kDropOpen},
        {"Text field", "Name required", false, kField},          {"Search", "Try another name", false, kSearch},
        {"Tabs", "Page unavailable", false, kTabs},              {"List row", "Missing altar", false, kListRow},
        {"Card", "World unavailable", false, kCard},             {"Tooltip", "Check the limits", false, kTooltip},
        {"Scrollbar", "List unavailable", false, kScrollbar},    {"Badge", "Load failed", false, kBadge},
        {"Progress", "Sync interrupted", false, kProgress},      {"Item slot \xc2\xb7 rare", "Item unavailable", false, kSlot},
    };
    static float sizes[20][6][2];  // each sample's width and height (with its message) last frame
    static bool toggles[20][6];
    static float slider_v = 160;
    static int32_t drop_i = 0;
    static char field_txt[6][32], search_txt[6][32];
    static bool init = false;
    if (!init) {
        init = true;
        for (int c = 0; c < 6; ++c) {
            std::snprintf(field_txt[c], sizeof field_txt[c], "%s", c == 5 ? "\xc2\xb7 \xc2\xb7 \xc2\xb7" : "Cinderwatch");
            std::snprintf(search_txt[c], sizeof search_txt[c], "%s", c == 5 ? "No matches" : "Altar");
        }
    }
    const KilnStr choices[] = {ks("Nearest altar"), ks("Highest level")};
    const KilnStr tabs[] = {ks("Mods"), ks("Keys")};
    int ri = 0;
    for (const Row& r : rows) {
        // a row is at least 106 units (the open drop-down's 172) and grows with its tallest sample (10 units of padding
        // above and below, the 1-unit rule), as the plate's grid does
        float rh = (r.tall ? 172 : 106) * s;
        for (int c = 0; c < 6; ++c) rh = std::max(rh, std::ceil(sizes[ri][c][1] + 21 * s));
        fill(x0, y, x1, y + rh, (ri % 2 == 0) ? even : odd);
        fill(x0, y + rh - s, x1, y + rh, row_line);
        draw(KILN_TEXT_STYLE_UI_BODY, x0 + 22 * s, y + rh * 0.5f, r.name, KILN_RENDER_TEXT_CENTER_Y, 25);
        for (int c = 0; c < 6; ++c) {
            const float cx0 = x0 + label_w + col_w * c;
            fill(cx0, y, cx0 + s, y + rh - s, cell_line);
            const float cw = sizes[ri][c][0], ch = sizes[ri][c][1];
            ImGui::SetCursorScreenPos(ImVec2(cx0 + (col_w - cw) * 0.5f, y + (rh - ch) * 0.5f));
            const uint32_t flags = c == 4 ? uint32_t{KILN_UI_W_DISABLED} : c == 5 ? uint32_t{KILN_UI_W_ERROR} : 0u;
            const KilnStr err = c == 5 ? ks(r.error) : KilnStr{nullptr, 0};
            const kui::Specimen sp = c == 1 ? kui::Specimen::Hover : c == 2 ? kui::Specimen::Pressed : c == 3 ? kui::Specimen::Focused
                                                                                                                : kui::Specimen::None;
            ImGui::PushID(ri * 8 + c);
            kui::widgets_specimen(sp, r.kind == kDropOpen);
            bool measured = true;
            switch (r.kind) {
                case kPrimary: w->button(ks("b"), ks("Open ledger"), KILN_UI_BUTTON_PRIMARY, 0, flags, err); break;
                case kSecondary: w->button(ks("b"), ks("Cancel"), KILN_UI_BUTTON_SECONDARY, 0, flags, err); break;
                case kDestructive: w->button(ks("b"), ks("Remove pin"), KILN_UI_BUTTON_DESTRUCTIVE, 0, flags, err); break;
                case kToggleOff:
                case kToggleOn:
                    toggles[ri][c] = r.kind == kToggleOn;
                    w->toggle(ks("t"), KilnStr{nullptr, 0}, &toggles[ri][c], flags, err);
                    break;
                case kCheckClear:
                case kCheckOn:
                    toggles[ri][c] = r.kind == kCheckOn;
                    w->check(ks("c"), ks("Show pins"), &toggles[ri][c], flags, err);
                    break;
                case kSlider: w->slider(ks("s"), KilnStr{nullptr, 0}, &slider_v, 20, 300, 10, ks("%.0f m"), flags, err); break;
                case kDropClosed:
                case kDropOpen: w->dropdown(ks("d"), KilnStr{nullptr, 0}, &drop_i, choices, 2, flags, err); break;
                case kField: w->text_field(ks("f"), KilnStr{nullptr, 0}, field_txt[c], sizeof field_txt[c], ks("Name"), flags, err); break;
                case kSearch: w->search(ks("q"), search_txt[c], sizeof search_txt[c], ks("Search"), flags | KILN_UI_W_NO_FIND_KEYS, err); break;
                case kTabs: {
                    int32_t sel = 0;
                    w->tabs(ks("tabs"), tabs, 2, &sel, flags, err);
                    break;
                }
                case kListRow: {  // lane B2's row; a row fills its width, so it gets the plate's 215 x 46 box
                    KilnUiRow row{};
                    row.size = sizeof row;
                    row.title = ks("Cinderwatch");
                    row.row_flags = KILN_UI_ROW_CHEVRON | KILN_UI_ROW_SMALL_ICON;
                    row.error = err;
                    const ImVec2 p = ImGui::GetCursorScreenPos();
                    const float rw = 215 * s, rhh = 46 * s, ry = c == 5 ? p.y : y + (rh - rhh) * 0.5f;
                    w->place(cx0 + (col_w - rw) * 0.5f, ry, cx0 + (col_w + rw) * 0.5f, ry + rhh);
                    w->list_row(ks("r"), &row, flags);
                    break;
                }
                case kCard: {
                    KilnUiCard card{};
                    card.size = sizeof card;
                    card.caption = ks("World");
                    card.title = ks("Embervale");
                    card.error = err;
                    w->card(ks("card"), &card, flags);
                    break;
                }
                case kTooltip:
                    w->info_tip(ks(c == 5 ? "Invalid radius" : "Track this offering"), flags | KILN_UI_W_INLINE, err);
                    break;
                case kScrollbar: {  // lane B2's rail and thumb; here the game's art as the plate shows it
                    const ImVec2 p = ImGui::GetCursorScreenPos();
                    const float rw = 28 * s, rhh = 73 * s;
                    const uint32_t tint = 0xffffff00u | (c == 4 ? 0x7au : 0xffu);
                    nine(KILN_UI_ART_SCROLL_TRACK, p.x, p.y, p.x + rw, p.y + rhh, tint, 0, KILN_UI_NINE_STRETCH, KILN_UI_LAYER_WINDOW);
                    nine(KILN_UI_ART_SCROLL_THUMB, p.x + s, p.y + rhh * 0.1f, p.x + rw - s, p.y + rhh * 0.54f, tint, 0, KILN_UI_NINE_STRETCH,
                         KILN_UI_LAYER_WINDOW);
                    ImGui::Dummy(ImVec2(rw, rhh));
                    if (c == 3) w->focus_ring(p.x, p.y, p.x + rw, p.y + rhh);
                    measured = false;
                    sizes[ri][c][0] = rw, sizes[ri][c][1] = rhh + (c == 5 ? (2 + 5 + 16 * 1.2f) * s : 0);
                    if (c == 5) {
                        d->AddRect(ImVec2(p.x - 2 * s, p.y - 2 * s), ImVec2(p.x + rw + 2 * s, p.y + rhh + 2 * s), IM_COL32(0xff, 0x9c, 0x99, 0xff), 0, 0, s);
                        draw(KILN_TEXT_STYLE_UI_SECONDARY, p.x + rw * 0.5f, p.y + rhh + 7 * s, "! List unavailable", KILN_RENDER_TEXT_CENTER_X, 16);
                    }
                    break;
                }
                case kBadge:
                    w->badge(ks(c == 5 ? "Failed" : "Ready"), c == 5 ? KILN_UI_TONE_BAD : KILN_UI_TONE_OK, flags);
                    break;
                case kProgress: w->meter(ks("m"), 0.5f, ks(c == 5 ? "Paused" : "3 / 6"), flags, err); break;
                case kSlot: w->item_slot(ks("slot"), 0, 0x78a1dbffu, flags, err); break;
            }
            kui::widgets_specimen(kui::Specimen::None, false);
            if (measured) {
                KilnUiWidgetState st{};
                st.size = sizeof st;
                if (w->state(&st) == KILN_OK && st.x1 > st.x0) {
                    float hgt = st.y1 - st.y0;
                    if (c == 5 && r.kind != kBadge) hgt += (2 + 5 + 16 * 1.2f) * s;
                    if (r.kind == kTooltip) hgt += 7 * s;
                    sizes[ri][c][0] = st.x1 - st.x0;
                    sizes[ri][c][1] = hgt;
                }
            }
            ImGui::PopID();
        }
        y += rh;
        ++ri;
    }
    y += 12 * s;
    fill(x0, y, x1, y + s, 0x9f8a69ffu);
    draw(KILN_TEXT_STYLE_UI_SECONDARY, x0, y + 20 * s,
         "Gold marks focus. A red edge and a message mark validation errors. Passive components inherit their owner\xe2\x80\x99s state.", 0, 20);
    ImGui::End();
}

// ---- kiln.ui.widgets' checks (harness --check): what a mod can get wrong must not reach another window or the next frame,
// a cut list stays on screen, and what a page of widgets costs ----

void set_size(int w, int h, float game_ui_scale);  // harness.cpp

// A window for one check at (x, y), size (w, h), no decorations.
inline bool check_window(const char* name, float x, float y, float w = 600, float h = 400) {
    ImGui::SetNextWindowPos(ImVec2(x, y));
    ImGui::SetNextWindowSize(ImVec2(w, h));
    return ImGui::Begin(name, nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoSavedSettings);
}

template <class Req>
void widgets_check(Req&& req) {
    const KilnUiWidgetsApi* w = W();
    ImGuiIO& io = ImGui::GetIO();
    const bool assert_before = io.ConfigErrorRecoveryEnableAssert, log_before = io.ConfigErrorRecoveryEnableDebugLog,
               tip_before = io.ConfigErrorRecoveryEnableTooltip;
    char what[200];

    // place(): a rectangle set and never used goes with its frame and window
    KilnUiWidgetState st{};
    st.size = sizeof st;
    float later_x = -1, other_x = -1, cursor_x = -1, later_cursor = -2;
    auto drawn_x = [&](float* x) {  // the widget drawn last, when the last call drew one
        st = KilnUiWidgetState{};
        st.size = sizeof st;
        if (w->state(&st) == KILN_OK && st.x1 > st.x0) *x = st.x0;
    };
    frame([&] {
        check_window("place.a", 0, 0);
        w->place(300, 300, 500, 360);  // ... and nothing drawn after it here
        ImGui::End();
        check_window("place.b", 0, 0);
        cursor_x = ImGui::GetCursorScreenPos().x;
        w->button(ks("b"), ks("Other"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
        drawn_x(&other_x);
        ImGui::End();
        check_window("place.c", 0, 0);
        w->place(300, 300, 500, 360);
        ImGui::End();
    });
    frame([&] {
        check_window("place.c", 0, 0);
        later_cursor = ImGui::GetCursorScreenPos().x;
        w->button(ks("b"), ks("Later"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
        drawn_x(&later_x);
        ImGui::End();
    });
    req(other_x == cursor_x, "place(): another window's widget is not moved by it");
    req(later_x == later_cursor, "place(): the next frame's widget is not moved by it");

    // an empty field's hint: one longer than the box is cut off inside it (0.2.0-dev.33.27: it ran over what stood beside the field)
    auto drawn_right = [&](bool search, KilnStr hint) {  // the right edge of all the field draws, after the clip
        float right = 0;
        char buf[8] = "";
        frame([&] {
            check_window("hint.cut", 0, 0, 800, 200);
            ImDrawList* d = ImGui::GetWindowDrawList();
            const int from = d->IdxBuffer.Size;
            w->place(100, 60, 260, 104);
            if (search) w->search(ks("##cut_q"), buf, sizeof buf, hint, KILN_UI_W_NO_FIND_KEYS, KilnStr{});
            else w->text_field(ks("##cut_f"), KilnStr{}, buf, sizeof buf, hint, 0, KilnStr{});
            for (const ImDrawCmd& c : d->CmdBuffer)
                for (unsigned i = std::max<unsigned>(c.IdxOffset, from); i < c.IdxOffset + c.ElemCount; ++i)
                    right = std::max(right, std::min(d->VtxBuffer[c.VtxOffset + d->IdxBuffer[i]].pos.x, c.ClipRect.z));
            ImGui::End();
        });
        return right;
    };
    for (bool search : {false, true}) {
        const float bare = drawn_right(search, KilnStr{}), full = drawn_right(search, ks("A hint far longer than the box it stands in, by a good deal"));
        std::snprintf(what, sizeof what, "%s: a long hint ends inside the box (%.1f, without a hint %.1f)", search ? "search" : "text_field", full, bare);
        req(bare > 259 && full <= bare, what);
    }

    // panels: a mod that threw between panel_begin and panel_end (Kiln ends its window: ImGui::End on the panel's child) leaves
    // nothing behind; a stray panel_end ends neither another window's child nor a window
    io.ConfigErrorRecoveryEnableAssert = io.ConfigErrorRecoveryEnableTooltip = false;  // the game's build: no asserts
    io.ConfigErrorRecoveryEnableDebugLog = true;
    bool stray_kept = false, own_kept = false, balanced = false, next_frame = false;
    frame([&] {
        check_window("panel.a", 0, 0);
        if (w->panel_begin(ks("p"), KILN_UI_PANEL_PLAIN, 200, 100)) ImGui::End();  // the throw: Kiln's EndWindow
        ImGui::End();
        check_window("panel.b", 0, 450);
        ImGuiWindow* b = ImGui::GetCurrentWindow();
        ImGui::BeginChild("own", ImVec2(100, 50));  // the mod's own child (kiln.ui's begin_child)
        ImGuiWindow* own = ImGui::GetCurrentWindow();
        w->panel_end();  // not a panel: left alone
        own_kept = ImGui::GetCurrentWindow() == own;
        if (own_kept) ImGui::EndChild();
        w->panel_end();  // a stray one in another window
        stray_kept = ImGui::GetCurrentWindow() == b;
        if (w->panel_begin(ks("q"), KILN_UI_PANEL_FRAMED, 200, 100)) {
            w->panel_end();
            balanced = ImGui::GetCurrentWindow() == b;
        }
        ImGui::End();
    });
    frame([&] {
        check_window("panel.c", 0, 0);
        ImGuiWindow* c = ImGui::GetCurrentWindow();
        w->panel_end();
        if (w->panel_begin(ks("p"), KILN_UI_PANEL_BOOK, 0, 0)) {
            w->panel_end();
            next_frame = ImGui::GetCurrentWindow() == c;
        }
        ImGui::End();
    });
    req(own_kept, "panel_end: a mod's own child is not ended");
    req(stray_kept, "panel_end: a stray call after a faulted window ends nothing");
    req(balanced && next_frame, "panels: balanced pairs work after a fault, in the frame and the next");

    // kiln.ui's window begin / end (ui.cpp t_window_begin / t_window_end: the mark after ImGui::Begin, the unwind before
    // ImGui::End): a window callback that returns with a panel, a list in it and its own child open leaves ImGui's
    // window and style stacks as they were, and the next window draws in itself
    auto window_begin = [&](const char* name, float x, float y) {
        check_window(name, x, y);
        kui::widgets_window_begun();
    };
    auto window_end = [&] {
        kui::widgets_window_ending();
        ImGui::End();
    };
    int stack_before = -1, stack_after = -2, vars_before = -1, vars_after = -2, lists_after = -1;
    bool next_in_itself = false, ended_right = false;
    frame([&] {
        ImGuiContext& g = *GImGui;
        stack_before = g.CurrentWindowStack.Size, vars_before = g.StyleVarStack.Size;
        window_begin("unwind.a", 0, 0);
        ImGuiWindow* a = ImGui::GetCurrentWindow();
        KilnUiListState ls{};
        ls.size = sizeof ls;
        if (w->panel_begin(ks("p"), KILN_UI_PANEL_PLAIN, 300, 200) && w->list_begin(ks("l"), 20, 30, &ls))
            ImGui::BeginChild("own", ImVec2(50, 50));  // ... and the callback returns (it threw)
        ImGuiWindow* before_end = nullptr;
        kui::widgets_window_ending();
        before_end = ImGui::GetCurrentWindow();
        ImGui::End();
        ended_right = before_end == a;
        stack_after = g.CurrentWindowStack.Size, vars_after = g.StyleVarStack.Size;
        lists_after = kui::lists_open();
        window_begin("unwind.b", 700, 0);
        w->button(ks("b"), ks("Next"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
        st = KilnUiWidgetState{};
        st.size = sizeof st;
        ImGuiWindow* b = ImGui::GetCurrentWindow();
        next_in_itself = w->state(&st) == KILN_OK && st.x0 >= b->Pos.x && st.y0 >= b->Pos.y && b->ParentWindow == nullptr;
        window_end();
    });
    std::snprintf(what, sizeof what, "window end: the panel, list and child a callback left open are ended (stack %d -> %d, style %d -> %d)",
                  stack_before, stack_after, vars_before, vars_after);
    req(ended_right && stack_after == stack_before && vars_after == vars_before && lists_after == 0, what);
    req(next_in_itself, "window end: the next window draws in itself");
    // ui.cpp's unwind around a frame callback: a panel left open outside any window of its own
    int around_before = -1, around_after = -2;
    frame([&] {
        ImGuiContext& g = *GImGui;
        around_before = g.CurrentWindowStack.Size;
        const kui::WidgetsMark mark = kui::widgets_mark();
        w->panel_begin(ks("loose"), KILN_UI_PANEL_PLAIN, 100, 100);  // the callback returns here
        kui::widgets_unwind(mark);
        around_after = g.CurrentWindowStack.Size;
    });
    std::snprintf(what, sizeof what, "frame callback: a panel it left open is ended after it (stack %d -> %d)", around_before, around_after);
    req(around_after == around_before, what);
    // a window's begin and end with nothing left open change nothing (and an end without a begin is harmless)
    bool plain_ok = false;
    frame([&] {
        window_begin("unwind.c", 0, 0);
        ImGuiWindow* c = ImGui::GetCurrentWindow();
        if (w->panel_begin(ks("p"), KILN_UI_PANEL_PLAIN, 100, 100)) w->panel_end();
        plain_ok = ImGui::GetCurrentWindow() == c;
        window_end();
        kui::widgets_window_ending();
    });
    req(plain_ok, "window end: a balanced window is left alone");
    // deep nesting stops at a bound (each level an ImGui child window)
    int depth = 0;
    frame([&] {
        check_window("panel.deep", 0, 0);
        while (depth < 1000 && w->panel_begin(ks("n"), KILN_UI_PANEL_PLAIN, 0, 0)) ++depth;
        for (int i = 0; i < depth; ++i) w->panel_end();
        ImGui::End();
    });
    std::snprintf(what, sizeof what, "panels nest to a bound (%d)", depth);
    req(depth >= 8 && depth <= 64, what);
    io.ConfigErrorRecoveryEnableAssert = assert_before, io.ConfigErrorRecoveryEnableDebugLog = log_before;
    io.ConfigErrorRecoveryEnableTooltip = tip_before;

    // a slider fed nonsense draws in its box (no NaN coordinates), its text from a refused format at the step's decimals
    float nan_v = NAN;
    bool slider_in_box = true;
    frame([&] {
        check_window("slider.nan", 0, 0);
        ImDrawList* d = ImGui::GetWindowDrawList();
        const int v0 = d->VtxBuffer.Size;
        w->slider(ks("s"), KilnStr{}, &nan_v, 10, -10, -1, KilnStr{"%5\0", 3}, 0, KilnStr{});
        for (int i = v0; i < d->VtxBuffer.Size; ++i)
            if (!std::isfinite(d->VtxBuffer[i].pos.x) || !std::isfinite(d->VtxBuffer[i].pos.y)) slider_in_box = false;
        ImGui::End();
    });
    req(slider_in_box, "slider: a NaN value, a reversed range, a negative step and a bad format draw finite geometry");

    // a place()d slider's track gives way to its value text (0.2.0-dev.32.3), never below two knobs' width (a narrow
    // SetNextItemWidth's own floor, which stays as it was): the mouse drags along the track the slider draws. A drag from the
    // track's start to `to` units past it answers the value (0..500, the value text "500 kilograms").
    {
        namespace geo = kui::wstate::geo;
        const float u = S();
        auto drag = [&](const char* id, float place_w, float next_w, float to) {
            float v = 0, x0 = 0, cy = 0;
            auto draw = [&] {
                check_window("slider.track", 0, 0);
                const ImVec2 p = ImGui::GetCursorScreenPos();
                if (place_w > 0) w->place(p.x, p.y, p.x + place_w, p.y + 40 * u);
                if (next_w > 0) ImGui::SetNextItemWidth(next_w);
                w->slider(ks(id), KilnStr{}, &v, 0, 500, 0, ks("%.0f kilograms"), 0, KilnStr{});
                st = KilnUiWidgetState{};
                st.size = sizeof st;
                if (w->state(&st) == KILN_OK) x0 = st.x0, cy = (st.y0 + st.y1) * 0.5f;
                ImGui::End();
            };
            frame(draw);
            const float tx0 = x0 + geo::kSliderPad * u;
            io.AddMousePosEvent(tx0 + 1, cy);
            frame(draw);
            io.AddMouseButtonEvent(0, true);
            frame(draw);
            io.AddMousePosEvent(tx0 + to * u, cy);
            frame(draw);
            io.AddMouseButtonEvent(0, false);
            frame(draw);
            io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
            frame(draw);
            return v;
        };
        // a settings row's 218 units: the default 142-unit track would reach 95 % of the range at 135 units, the narrower one
        // has ended there
        const float row = drag("track.row", 218 * u, 0, 135);
        std::snprintf(what, sizeof what, "slider: placed 218 units wide, its track ends before the value text (%.1f at 135 units)", row);
        req(row == 500, what);
        // too narrow for the value text: two knobs' track, a drag to its middle is the range's middle
        const float knobs = geo::kKnobW * 2;
        const float tiny = drag("track.tiny", 40 * u, 0, knobs / 2), narrow = drag("track.narrow", 0, 60 * u, knobs / 2);
        std::snprintf(what, sizeof what, "slider: placed 40 units wide, a two-knob track still drags (%.1f at its middle)", tiny);
        req(std::fabs(tiny - 250) < 5, what);
        std::snprintf(what, sizeof what, "slider: SetNextItemWidth(60 units) keeps its two-knob track (%.1f at its middle)", narrow);
        req(std::fabs(narrow - 250) < 5, what);
    }

    // - / + buttons (KILN_UI_W_NUDGE, 0.2.0-dev.33.17) on a slider placed a Settings row's 274 units wide: a press steps once
    // (one gesture, ACTIVE while held), held it repeats as a held key does (io.KeyRepeatDelay, then io.KeyRepeatRate), the
    // pointer off the button pauses it, the release ends the gesture; it stops at the range's end; the track between them
    // still drags; a fractional step lands on the step. A REPEAT button answers at the press and again while held.
    {
        namespace ws = kui::wstate;
        namespace geo = kui::wstate::geo;
        const float u = S();
        float v = 50, lo = 0, hi = 100, step = 1;
        uint32_t res = 0, seen = 0;  // this frame's result, every result since the last look
        float sx0 = 0, sx1 = 0, cy = 0;
        auto draw = [&] {
            check_window("slider.nudge", 0, 0);
            const ImVec2 p = ImGui::GetCursorScreenPos();
            w->place(p.x, p.y, p.x + 274 * u, p.y + 43 * u);
            res = w->slider(ks("nudge"), KilnStr{}, &v, lo, hi, step, ks("%g"), KILN_UI_W_NUDGE, KilnStr{});
            seen |= res;
            st = KilnUiWidgetState{};
            st.size = sizeof st;
            if (w->state(&st) == KILN_OK) sx0 = st.x0, sx1 = st.x1, cy = (st.y0 + st.y1) * 0.5f;
            ImGui::End();
        };
        auto frames = [&](int n) {
            for (int i = 0; i < n; ++i) frame(draw);
        };
        frame(draw);
        // where slider_impl puts the buttons: the value text's room is at least kValueMinW for "0" .. "100"
        const float track = std::min(geo::kTrackW * u, std::max(geo::kKnobW * u * 2, (sx1 - sx0) - 2 * geo::kSliderPad * u -
                                                                     geo::kSliderGap * u - geo::kValueMinW * u - ws::nudge_room(u, true)));
        const ws::SliderPlaces at = ws::slider_places(sx0, sx1, track, u, true);
        const float minus_x = (at.minus0 + at.minus1) * 0.5f, plus_x = (at.plus0 + at.plus1) * 0.5f;
        ImGuiIO& io = ImGui::GetIO();
        const float delay = io.KeyRepeatDelay, rate = io.KeyRepeatRate;
        io.AddMousePosEvent(plus_x, cy);
        frames(2);
        seen = 0;
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        std::snprintf(what, sizeof what, "slider + button: a press steps once, one gesture begins (%.0f, result %#x)", v, res);
        req(v == 51 && (res & KILN_UI_W_CHANGED) && (res & KILN_UI_W_GESTURE_BEGIN) && (res & KILN_UI_W_ACTIVE), what);
        // held 1 s from the press: a step at the press, then one at the delay and one each period after it
        const int held = static_cast<int>(std::lround(1.0f / io.DeltaTime));
        frames(held - 1);
        const int want = ws::repeat_count(1000.0 * (held - 1) / held, delay * 1000.0, rate * 1000.0);
        std::snprintf(what, sizeof what, "slider + button: held a second it repeats at the key repeat's rate (%.0f, about %d)", v, 50 + want);
        req(std::fabs(v - (50 + want)) <= 1 && (res & KILN_UI_W_ACTIVE) && !(seen & KILN_UI_W_GESTURE_END), what);
        // the pointer onto the track, still held: no steps (and the track does not drag either)
        const float paused_at = v;
        io.AddMousePosEvent((at.tx0 + at.tx1) * 0.5f, cy);
        frames(20);
        std::snprintf(what, sizeof what, "slider + button: the pointer off it pauses the repeat (%.0f, was %.0f)", v, paused_at);
        req(v == paused_at, what);
        io.AddMousePosEvent(plus_x, cy);
        frames(12);
        std::snprintf(what, sizeof what, "slider + button: back on it, still held, it repeats again (%.0f, was %.0f)", v, paused_at);
        req(v >= paused_at + 2, what);
        seen = 0;
        io.AddMouseButtonEvent(0, false);
        frame(draw);
        const float released = v;
        frames(10);
        std::snprintf(what, sizeof what, "slider + button: the release ends the gesture and the steps (%.0f, result %#x)", v, seen);
        req(v == released && (seen & KILN_UI_W_GESTURE_END), what);
        // - : one click, one step down
        io.AddMousePosEvent(minus_x, cy);
        frames(2);
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frames(2);
        std::snprintf(what, sizeof what, "slider - button: a click steps down once (%.0f, was %.0f)", v, released);
        req(v == released - 1, what);
        // at the end of the range + does nothing
        v = hi;
        io.AddMousePosEvent(plus_x, cy);
        frames(2);
        seen = 0;
        io.AddMouseButtonEvent(0, true);
        frames(30);
        io.AddMouseButtonEvent(0, false);
        frames(2);
        std::snprintf(what, sizeof what, "slider + button: at the range's end it stays there (%.0f, result %#x)", v, seen);
        req(v == hi && !(seen & KILN_UI_W_CHANGED), what);
        // the track's middle between the buttons is still the track: a press there drags to the middle of the range
        io.AddMousePosEvent(at.tx0 + track * 0.5f, cy);
        frames(2);
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frames(2);
        std::snprintf(what, sizeof what, "slider with - / + buttons: a press on its track's middle is the range's middle (%.1f)", v);
        req(std::fabs(v - 50) <= 1, what);
        // a fractional step: 0.05 from 0.5 lands on 0.55, not 0.5500001 (the step grid)
        v = 0.5f, lo = 0, hi = 1, step = 0.05f;
        io.AddMousePosEvent(plus_x, cy);
        frames(2);
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frames(2);
        std::snprintf(what, sizeof what, "slider + button: a 0.05 step from 0.5 lands on 0.55 (%.9g)", v);
        req(v == ws::snap(0.55f, 0, 1, 0.05f) && std::fabs(v - 0.55f) < 1e-6f, what);
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frames(2);

        // a REPEAT button (ActionButton's Repeat): CLICKED at the press, then at the key repeat's rate while held; none on the
        // release. Without REPEAT: once, on the release.
        auto presses = [&](uint32_t flags, int held_frames, int* on_release) {
            float bx = 0, by = 0;
            uint32_t r = 0;
            auto bdraw = [&] {
                check_window("button.repeat", 0, 0);
                r = w->button(ks("rep"), ks("+"), KILN_UI_BUTTON_SECONDARY, 60, flags, KilnStr{});
                st = KilnUiWidgetState{};
                st.size = sizeof st;
                if (w->state(&st) == KILN_OK) bx = (st.x0 + st.x1) * 0.5f, by = (st.y0 + st.y1) * 0.5f;
                ImGui::End();
            };
            frame(bdraw);
            io.AddMousePosEvent(bx, by);
            frame(bdraw);
            frame(bdraw);
            int n = 0;
            io.AddMouseButtonEvent(0, true);
            for (int i = 0; i < held_frames; ++i) {
                frame(bdraw);
                n += (r & KILN_UI_W_CLICKED) ? 1 : 0;
            }
            io.AddMouseButtonEvent(0, false);
            frame(bdraw);
            *on_release = (r & KILN_UI_W_CLICKED) ? 1 : 0;
            io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
            frame(bdraw);
            return n;
        };
        int rel = 0;
        const int rep = presses(KILN_UI_W_REPEAT, held, &rel);
        const int want_rep = ws::repeat_count(1000.0 * (held - 1) / held, delay * 1000.0, rate * 1000.0);
        std::snprintf(what, sizeof what, "button REPEAT: held a second it answers %d times (about %d), none at the release (%d)", rep,
                      want_rep, rel);
        req(rep >= want_rep - 1 && rep <= want_rep + 1 && rel == 0, what);
        const int plain = presses(0, held, &rel);
        std::snprintf(what, sizeof what, "button without REPEAT: none while held (%d), once at the release (%d)", plain, rel);
        req(plain == 0 && rel == 1, what);
    }

    // the drop-down's list stays on the screen: under the box when there is room, above it near the bottom, cut (and
    // scrolling) when it is longer than the room
    static const char* const kNames[] = {"Alpha", "Bravo", "Charlie", "Delta", "Echo", "Foxtrot", "Golf", "Hotel"};
    KilnStr many[60];
    for (int i = 0; i < 60; ++i) many[i] = ks(kNames[i % 8]);
    float box_y0 = -1;  // the box of the drop-down opened last
    auto open_list = [&](float y, uint32_t count) -> ImRect {
        int32_t pick = 0;
        float cx = 0, cy = 0;
        box_y0 = -1;
        auto draw = [&] {
            check_window("drop", 100, y - 10, 400, 120);
            w->dropdown(ks("d"), KilnStr{}, &pick, many, count, 0, KilnStr{});
            if (w->state(&st) == KILN_OK) cx = (st.x0 + st.x1) * 0.5f, cy = (st.y0 + st.y1) * 0.5f, box_y0 = st.y0;
            ImGui::End();
        };
        frame(draw);
        io.AddMousePosEvent(cx, cy);
        frame(draw);
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frame(draw);
        frame(draw);
        ImRect r;
        ImGuiContext& g = *GImGui;
        if (!g.OpenPopupStack.empty() && g.OpenPopupStack.back().Window) {
            ImGuiWindow* p = g.OpenPopupStack.back().Window;
            r = ImRect(p->Pos, ImVec2(p->Pos.x + p->Size.x, p->Pos.y + p->Size.y));
        }
        io.AddKeyEvent(ImGuiKey_Escape, true);
        frame(draw);
        io.AddKeyEvent(ImGuiKey_Escape, false);
        frame(draw);
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame(draw);
        return r;
    };
    const float H = kui::g_h;
    const ImRect top = open_list(100, 4), low = open_list(H - 80, 4);
    const float low_box = box_y0;
    const ImRect tall = open_list(H * 0.5f, 60);
    std::snprintf(what, sizeof what, "drop-down: a short list opens under the box (%.0f..%.0f)", top.Min.y, top.Max.y);
    req(top.GetHeight() > 0 && top.Min.y >= 100, what);
    std::snprintf(what, sizeof what, "drop-down: near the bottom it opens above the box, on screen (%.0f..%.0f of %.0f)", low.Min.y,
                  low.Max.y, H);
    req(low.GetHeight() > 0 && low.Max.y <= low_box + 0.5f && low.Min.y >= 0, what);
    std::snprintf(what, sizeof what, "drop-down: 60 choices are cut to the screen (%.0f..%.0f of %.0f)", tall.Min.y, tall.Max.y, H);
    req(tall.GetHeight() > 0 && tall.Min.y >= 0 && tall.Max.y <= H + 0.5f, what);

    // the player's glyph setting reaches kiln.ui.theme's CURRENT family: pad_glyph, hint() and B2's hint bar show one family
    auto pad = [](uint32_t family, uint32_t button) {
        KilnUiArt a{};
        a.size = sizeof a;
        T()->pad_glyph(family, button, &a);
        return a;
    };
    const bool ps_set = w->set_glyphs(KILN_UI_PAD_GLYPHS_PLAYSTATION) == KILN_OK;
    const KilnUiArt cur_ps = pad(KILN_UI_PAD_CURRENT, KILN_UI_PAD_FACE_BOTTOM), ps = pad(KILN_UI_PAD_PLAYSTATION, KILN_UI_PAD_FACE_BOTTOM),
                    xb = pad(KILN_UI_PAD_XBOX, KILN_UI_PAD_FACE_BOTTOM);
    w->set_glyphs(KILN_UI_PAD_GLYPHS_AUTO);
    const KilnUiArt cur_auto = pad(KILN_UI_PAD_CURRENT, KILN_UI_PAD_FACE_BOTTOM);
    req(ps_set && ps.image && cur_ps.image == ps.image && ps.image != xb.image,
        "set_glyphs(PlayStation): pad_glyph(CURRENT, FACE_BOTTOM) is PlayStation's cross");
    req(cur_auto.image == xb.image, "set_glyphs(Auto): CURRENT is Xbox again (nothing detected)");
    req(w->set_glyphs(9) == KILN_ERR_INVALID_ARGUMENT && pad(KILN_UI_PAD_CURRENT, KILN_UI_PAD_FACE_BOTTOM).image == xb.image,
        "set_glyphs: a family that is not one changes nothing");

    // state() (ui.LastWidget) for scrolled-away / clipped widgets, SkipItems windows, and InfoTip:
    // a clipped widget still records its real screen-space rect with result 0 (never leaving the previous widget stale,
    // which pushed Busy Hands' LastWidget.MaxY layouts down on scroll and drew UiKit's stepper +/- bars over earlier
    // widgets); a SkipItems window clears state() and suppresses InfoTip.
    {
        const float u = S();
        // 1. Every widget kind scrolled above the child viewport (and one placed below it) records its own bounds & result 0.
        bool all_clipped_ok = true;
        int checked_kinds = 0;
        std::string first_bad;
        frame([&] {
            check_window("last.scroll", 0, 0, 800, 900);
            ImGui::SetCursorScreenPos(ImVec2(100, 20));
            w->button(ks("##hdr"), ks("Header"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
            KilnUiWidgetState hdr{};
            hdr.size = sizeof hdr;
            w->state(&hdr);

            ImGui::SetCursorScreenPos(ImVec2(100, 200));
            ImGui::SetNextWindowContentSize(ImVec2(0, 2400));
            ImGui::SetNextWindowScroll(ImVec2(0, 1200));
            if (ImGui::BeginChild("##clip_child", ImVec2(500, 180), ImGuiChildFlags_None, ImGuiWindowFlags_None)) {
                auto expect = [&](const char* name, float y_before, bool expect_id, uint32_t want_flags, bool above) {
                    ++checked_kinds;
                    KilnUiWidgetState cur{};
                    cur.size = sizeof cur;
                    const bool ok = w->state(&cur) == KILN_OK && std::fabs(cur.y0 - y_before) < 1.0f && cur.y1 > cur.y0 &&
                                    cur.x1 > cur.x0 && cur.result == 0 && (above ? cur.y1 < 200.0f : cur.y0 > 380.0f) &&
                                    (!expect_id || (cur.id != 0 && cur.id != hdr.id)) && cur.flags == want_flags;
                    if (!ok && first_bad.empty()) {
                        char msg[240];
                        std::snprintf(msg, sizeof msg, "%s: got (%.1f,%.1f)-(%.1f,%.1f) id=%u res=%u flags=%u (want y0=%.1f)",
                                      name, cur.x0, cur.y0, cur.x1, cur.y1, cur.id, cur.result, cur.flags, y_before);
                        first_bad = msg;
                    }
                    all_clipped_ok = all_clipped_ok && ok;
                };
                bool bv = false;
                float fv = 25.0f;
                int32_t iv = 0;
                char fbuf[32] = "abc", qbuf[32] = "xyz";
                const KilnStr ch[] = {ks("One"), ks("Two")};
                const KilnStr tb[] = {ks("A"), ks("B")};
                KilnUiRow row{};
                row.size = sizeof row;
                row.title = ks("Row");
                KilnUiCard card{};
                card.size = sizeof card;
                card.title = ks("Card");

                float y0 = ImGui::GetCursorScreenPos().y;
                w->button(ks("##b"), ks("Btn"), KILN_UI_BUTTON_SECONDARY, 0, KILN_UI_W_COMPACT, KilnStr{});
                expect("button", y0, true, KILN_UI_W_COMPACT, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->toggle(ks("##t"), KilnStr{}, &bv, 0, KilnStr{});
                expect("toggle", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->check(ks("##c"), ks("Check"), &bv, 0, KilnStr{});
                expect("check", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->slider(ks("##s"), KilnStr{}, &fv, 0, 100, 1, ks("%.0f"), 0, KilnStr{});
                expect("slider", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->dropdown(ks("##d"), KilnStr{}, &iv, ch, 2, 0, KilnStr{});
                expect("dropdown", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->text_field(ks("##f"), KilnStr{}, fbuf, sizeof fbuf, ks("Hint"), 0, KilnStr{});
                expect("text_field", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->search(ks("##q"), qbuf, sizeof qbuf, ks("Find"), KILN_UI_W_NO_FIND_KEYS, KilnStr{});
                expect("search", y0, true, KILN_UI_W_NO_FIND_KEYS, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->tabs(ks("##tabs"), tb, 2, &iv, 0, KilnStr{});
                expect("tabs", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->divider(ks("Sec"), ks("2"));
                expect("divider", y0, false, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->value_row(ks("Key"), ks("Val"), 0);
                expect("value_row", y0, false, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->badge(ks("Ready"), KILN_UI_TONE_OK, 0);
                expect("badge", y0, false, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->info_tip(ks("Line"), KILN_UI_W_INLINE, KilnStr{});
                expect("info_line", y0, false, KILN_UI_W_INLINE, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->list_row(ks("##r"), &row, 0);
                expect("list_row", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->card(ks("##card"), &card, 0);
                expect("card", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->item_slot(ks("##slot"), 0, 0, 0, KilnStr{});
                expect("item_slot", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->meter(ks("##m"), 0.5f, ks("50%"), 0, KilnStr{});
                expect("meter", y0, true, 0, true);

                y0 = ImGui::GetCursorScreenPos().y;
                w->hint(KILN_UI_HINT_CONFIRM, ks("Use"));
                expect("hint", y0, true, 0, true);

                // also scrolled below the viewport
                w->place(120, 620, 320, 660);
                w->button(ks("##below"), ks("Below"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                expect("button.below", 620.0f, true, 0, false);
            }
            ImGui::EndChild();
            ImGui::End();
        });
        std::snprintf(what, sizeof what, "state(): all %d clipped widgets record their own screen bounds and result 0 (%s)",
                      checked_kinds, first_bad.empty() ? "ok" : first_bad.c_str());
        req(all_clipped_ok && checked_kinds == 18, what);

        // 2. Layout chained from LastWidget.MaxY (Busy Hands 0.2.12 pattern) stays anchored to scroll across scroll steps.
        bool chain_ok = true;
        std::string chain_bad;
        for (float scroll : {0.0f, 100.0f, 200.0f}) {
            frame([&] {
                check_window("last.chain", 0, 0, 800, 900);
                // anchor button far below the scroll child: a stale LastWidget would jump rows down to y=740
                w->place(100, 700, 300, 740);
                w->button(ks("##anchor"), ks("Anchor"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});

                ImGui::SetCursorScreenPos(ImVec2(100, 100));
                ImGui::SetNextWindowContentSize(ImVec2(0, 800));
                ImGui::SetNextWindowScroll(ImVec2(0, scroll));
                if (ImGui::BeginChild("##chain_child", ImVec2(400, 200), ImGuiChildFlags_None, ImGuiWindowFlags_None)) {
                    float y = 100.0f - scroll;
                    for (int i = 0; i < 10; ++i) {
                        char id[24];
                        std::snprintf(id, sizeof id, "##row%d", i);
                        w->place(110, y, 310, y + 40.0f);
                        w->button(ks(id), ks("Row"), KILN_UI_BUTTON_SECONDARY, 0, KILN_UI_W_COMPACT, KilnStr{});
                        KilnUiWidgetState cur{};
                        cur.size = sizeof cur;
                        w->state(&cur);
                        const float want0 = 100.0f - scroll + i * 50.0f, want1 = want0 + 40.0f;
                        if (std::fabs(cur.y0 - want0) > 0.5f || std::fabs(cur.y1 - want1) > 0.5f) {
                            if (chain_bad.empty()) {
                                char msg[180];
                                std::snprintf(msg, sizeof msg, "scroll=%.0f row %d: got %.1f..%.1f want %.1f..%.1f",
                                              scroll, i, cur.y0, cur.y1, want0, want1);
                                chain_bad = msg;
                            }
                            chain_ok = false;
                        }
                        y = cur.y1 + 10.0f;
                    }
                }
                ImGui::EndChild();
                ImGui::End();
            });
        }
        std::snprintf(what, sizeof what, "state(): layout from LastWidget.MaxY moves cleanly with scroll (%s)",
                      chain_bad.empty() ? "ok" : chain_bad.c_str());
        req(chain_ok, what);

        // 3. Hover, hit-testing, and InfoTip: clipped widget overlapping pointer gets result 0 and no tip (stepper +/- case);
        // visible hovered widget still shows InfoTip and keeps LastWidget on that widget after InfoTip.
        uint32_t clipped_btn_res = 99, clipped_tip_res = 99, vis_btn_res = 0, vis_tip_res = 0;
        KilnUiWidgetState clipped_st{}, clipped_st_after_tip{}, vis_st_before{}, vis_st_after{};
        uint32_t top_btn_id = 0;
        auto hover_scene = [&] {
            check_window("last.hover", 0, 0, 700, 500);
            w->place(140, 40, 260, 80);
            w->button(ks("##top"), ks("Top"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
            KilnUiWidgetState top_st{};
            top_st.size = sizeof top_st;
            w->state(&top_st);
            top_btn_id = top_st.id;

            ImGui::SetCursorScreenPos(ImVec2(100, 140));
            ImGui::SetNextWindowContentSize(ImVec2(0, 600));
            ImGui::SetNextWindowScroll(ImVec2(0, 100));
            if (ImGui::BeginChild("##hover_child", ImVec2(400, 220), ImGuiChildFlags_None, ImGuiWindowFlags_None)) {
                // clipped above the child (40..80), directly behind the mouse at (180, 60)
                w->place(140, 40, 200, 80);
                clipped_btn_res = w->button(ks("##step.down"), ks(""), KILN_UI_BUTTON_SECONDARY, 0, KILN_UI_W_COMPACT, KilnStr{});
                clipped_st = KilnUiWidgetState{};
                clipped_st.size = sizeof clipped_st;
                w->state(&clipped_st);
                clipped_tip_res = w->info_tip(ks("Step down"), 0, KilnStr{});
                clipped_st_after_tip = KilnUiWidgetState{};
                clipped_st_after_tip.size = sizeof clipped_st_after_tip;
                w->state(&clipped_st_after_tip);

                // visible inside the child (180..220)
                w->place(140, 180, 260, 220);
                vis_btn_res = w->button(ks("##vis"), ks("Visible"), KILN_UI_BUTTON_SECONDARY, 0, KILN_UI_W_COMPACT, KilnStr{});
                vis_st_before = KilnUiWidgetState{};
                vis_st_before.size = sizeof vis_st_before;
                w->state(&vis_st_before);
                vis_tip_res = w->info_tip(ks("Visible tip"), 0, KilnStr{});
                vis_st_after = KilnUiWidgetState{};
                vis_st_after.size = sizeof vis_st_after;
                w->state(&vis_st_after);
            }
            ImGui::EndChild();
            ImGui::End();
        };
        // pointer over (180, 60): on the parent's top button and the clipped child button's virtual rect
        io.AddMousePosEvent(180, 60);
        for (int f = 0; f < 40; ++f) frame(hover_scene);
        req(clipped_btn_res == 0 && clipped_st.result == 0 && clipped_st.x0 == 140 && clipped_st.y0 == 40 &&
                clipped_st.x1 == 200 && clipped_st.y1 == 80 && clipped_st.id != 0 && clipped_st.id != top_btn_id,
            "state(): clipped stepper button records its own rect and result 0 even when pointer sits at its virtual coords");
        req(clipped_tip_res == 0 && clipped_st_after_tip.x0 == clipped_st.x0 && clipped_st_after_tip.y0 == clipped_st.y0 &&
                clipped_st_after_tip.x1 == clipped_st.x1 && clipped_st_after_tip.y1 == clipped_st.y1 &&
                clipped_st_after_tip.id == clipped_st.id,
            "info_tip: clipped widget shows no tip and keeps state() on the clipped widget");
        // pointer over (180, 200): the visible button inside the child
        io.AddMousePosEvent(180, 200);
        for (int f = 0; f < 40; ++f) frame(hover_scene);
        req((vis_btn_res & KILN_UI_W_HOVERED) != 0 && (vis_tip_res & KILN_UI_W_HOVERED) != 0 &&
                vis_st_after.id == vis_st_before.id && vis_st_after.result == vis_st_before.result &&
                vis_st_after.x0 == vis_st_before.x0 && vis_st_after.y0 == vis_st_before.y0 &&
                vis_st_after.x1 == vis_st_before.x1 && vis_st_after.y1 == vis_st_before.y1,
            "info_tip: visible hovered widget still shows its tip and leaves LastWidget on that widget");
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame(hover_scene);

        // 4. SkipItems (collapsed window & hidden table column) clears state() and suppresses InfoTip (no stale rect or ghost tooltip).
        auto is_zero_state = [](const KilnUiWidgetState& s) {
            return s.result == 0 && s.id == 0 && s.flags == 0 && s.x0 == 0 && s.y0 == 0 && s.x1 == 0 && s.y1 == 0;
        };
        bool skip_btn_zero = false, skip_tip_suppressed = false, skip_other_zero = true, skip_col_tip_suppressed = false;
        std::string skip_bad;
        io.AddMousePosEvent(180, 60);
        for (int f = 0; f < 40; ++f) {
            frame([&] {
                check_window("last.skip.vis", 0, 0, 400, 200);
                w->place(140, 40, 260, 80);
                w->button(ks("##vis"), ks("Visible"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                ImGui::End();

                // hidden table column: TableSetColumnIndex(1) sets window->SkipItems=true while ImGui's LastItemData
                // stays on column 0's hovered button; a skipped button + InfoTip in column 1 must clear state() and show no tip
                check_window("last.skip.tbl", 0, 0, 400, 200);
                if (ImGui::BeginTable("##skip_tbl", 2, ImGuiTableFlags_Hideable)) {
                    ImGui::TableSetupColumn("A");
                    ImGui::TableSetupColumn("B", ImGuiTableColumnFlags_DefaultHide);
                    ImGui::TableNextRow();
                    if (ImGui::TableSetColumnIndex(0)) {
                        w->place(140, 40, 260, 80);
                        w->button(ks("##col0"), ks("Col0"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                    }
                    const bool col1_vis = ImGui::TableSetColumnIndex(1);  // returns false, sets window->SkipItems = true
                    const bool col1_skip = ImGui::GetCurrentWindow()->SkipItems;
                    w->button(ks("##col1"), ks("Col1"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                    KilnUiWidgetState cs{};
                    cs.size = sizeof cs;
                    const uint32_t col_tip = w->info_tip(ks("Col1 ghost tip"), 0, KilnStr{});
                    skip_col_tip_suppressed = !col1_vis && col1_skip && col_tip == 0 && w->state(&cs) == KILN_OK && is_zero_state(cs);
                    ImGui::EndTable();
                }
                ImGui::End();

                auto check_skip = [&](const char* name, auto&& fn) {
                    // re-seed a non-zero hovered LastWidget before each skipped call
                    check_window("last.skip.vis", 0, 0, 400, 200);
                    w->place(140, 40, 260, 80);
                    w->button(ks("##vis2"), ks("Visible"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                    ImGui::End();

                    ImGui::SetNextWindowPos(ImVec2(450, 0));
                    ImGui::SetNextWindowSize(ImVec2(300, 200));
                    ImGui::SetNextWindowCollapsed(true, ImGuiCond_Always);
                    ImGui::Begin("last.skip.collapsed", nullptr, ImGuiWindowFlags_NoSavedSettings);
                    fn();
                    KilnUiWidgetState s{};
                    s.size = sizeof s;
                    const bool ok = w->state(&s) == KILN_OK && is_zero_state(s);
                    if (!ok && skip_bad.empty()) {
                        char msg[160];
                        std::snprintf(msg, sizeof msg, "%s: id=%u res=%u rect=(%.0f,%.0f)-(%.0f,%.0f)",
                                      name, s.id, s.result, s.x0, s.y0, s.x1, s.y1);
                        skip_bad = msg;
                    }
                    ImGui::End();
                    return ok;
                };

                skip_btn_zero = check_skip("button", [&] {
                    w->button(ks("##sk_b"), ks("Skipped"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                    skip_tip_suppressed = w->info_tip(ks("Ghost tip"), 0, KilnStr{}) == 0;
                });
                char tbuf[16] = "hi";
                KilnUiListState ls{};
                ls.size = sizeof ls;
                const KilnUiHint hb[] = {{KILN_UI_HINT_CONFIRM, 0, ks("OK"), {}}};
                skip_other_zero = check_skip("text_field", [&] { w->text_field(ks("##sk_f"), KilnStr{}, tbuf, sizeof tbuf, KilnStr{}, 0, KilnStr{}); }) &&
                                  check_skip("divider", [&] { w->divider(ks("Sec"), KilnStr{}); }) &&
                                  check_skip("list_begin", [&] { w->list_begin(ks("##sk_l"), 10, 40, &ls); }) &&
                                  check_skip("hint_bar", [&] { w->hint_bar(hb, 1); }) &&
                                  check_skip("hint", [&] { w->hint(KILN_UI_HINT_CONFIRM, ks("OK")); });
            });
        }
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame([] {});
        std::snprintf(what, sizeof what, "SkipItems: clears state() and suppresses InfoTip (%s)",
                      skip_bad.empty() ? (skip_col_tip_suppressed ? "ok" : "hidden table column leaked InfoTip or state") : skip_bad.c_str());
        req(skip_btn_zero && skip_tip_suppressed && skip_other_zero && skip_col_tip_suppressed, what);

        // 5. A scroll list scrolled outside a parent child records its frame rect, id, and result 0 (even if selected clamps).
        bool clipped_list_ok = false;
        io.AddMousePosEvent(220, 60);
        for (int f = 0; f < 3; ++f) {
            frame([&] {
                check_window("last.list.clip", 0, 0, 700, 500);
                ImGui::SetCursorScreenPos(ImVec2(100, 150));
                ImGui::SetNextWindowContentSize(ImVec2(0, 600));
                ImGui::SetNextWindowScroll(ImVec2(0, 150));
                if (ImGui::BeginChild("##list_host", ImVec2(460, 220), ImGuiChildFlags_None, ImGuiWindowFlags_None)) {
                    KilnUiListState ls{};
                    ls.size = sizeof ls;
                    ls.selected = 99;
                    w->place(120, 20, 420, 100);
                    const bool open = w->list_begin(ks("##clipped_list"), 20, 40, &ls);
                    if (open) w->list_end(&ls);
                    KilnUiWidgetState s{};
                    s.size = sizeof s;
                    w->state(&s);
                    clipped_list_ok = !open && s.x0 == 120 && s.y0 == 20 && s.x1 == 420 && s.y1 == 100 &&
                                      s.id != 0 && s.result == 0 && (ls.flags & KILN_UI_LIST_SELECTION_MOVED) == 0;
                }
                ImGui::EndChild();
                ImGui::End();
            });
        }
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame([] {});
        (void)u;
        req(clipped_list_ok, "list_begin: a scroll list clipped outside a parent child records its rect with result 0");

        // 6. Clipped focused widget shows no ghost InfoTip; zero-room list_begin, depth-overflow list_begin, caption_row,
        //    nested clipped list, and partially-clipped list hover clamping all behave cleanly.
        bool nav_vis_tip_shown = false, nav_clipped_tip_suppressed = false;
        for (int f = 0; f < 6; ++f) {
            frame([&] {
                check_window("last.nav.clip", 0, 0, 600, 400);
                ImGui::SetCursorScreenPos(ImVec2(50, 50));
                ImGui::SetNextWindowContentSize(ImVec2(0, 400));
                ImGui::SetNextWindowScroll(ImVec2(0, f < 3 ? 0.0f : 200.0f));
                if (ImGui::BeginChild("##nav_clip_child", ImVec2(400, 160), ImGuiChildFlags_NavFlattened, ImGuiWindowFlags_None)) {
                    w->place(70, f < 3 ? 60.0f : -140.0f, 220, f < 3 ? 100.0f : -100.0f);
                    const uint32_t bres = w->button(ks("##nav_btn"), ks("Nav"), KILN_UI_BUTTON_SECONDARY, 0,
                                                    static_cast<uint32_t>(f == 0 ? KILN_UI_W_DEFAULT_FOCUS : 0), KilnStr{});
                    if (f == 1) {
                        KilnUiWidgetState bs{};
                        bs.size = sizeof bs;
                        w->state(&bs);
                        ImGui::SetFocusID(bs.id, ImGui::GetCurrentWindow());
                        w->show_focus();
                    }
                    const uint32_t tip = w->info_tip(ks("Offscreen nav tip"), 0, KilnStr{});
                    if (f == 2 && (bres & KILN_UI_W_FOCUSED) && tip != 0) nav_vis_tip_shown = true;
                    if (f >= 4) nav_clipped_tip_suppressed = tip == 0;
                }
                ImGui::EndChild();
                ImGui::End();
            });
        }
        req(nav_vis_tip_shown && nav_clipped_tip_suppressed,
            "info_tip: a focused widget scrolled off-screen shows no ghost tooltip");

        bool partial_hover_clipped_clear = false, partial_hover_visible_set = false;
        auto partial_list_scene = [&] {
            check_window("last.part.list", 0, 0, 600, 400);
            ImGui::SetCursorScreenPos(ImVec2(80, 150));
            ImGui::SetNextWindowContentSize(ImVec2(0, 600));
            ImGui::SetNextWindowScroll(ImVec2(0, 130));
            KilnUiWidgetState ps{};
            ps.size = sizeof ps;
            bool popen = false;
            if (ImGui::BeginChild("##part_host", ImVec2(400, 200), ImGuiChildFlags_None, ImGuiWindowFlags_None)) {
                KilnUiListState pls{};
                pls.size = sizeof pls;
                w->place(100, 20, 380, 260);
                popen = w->list_begin(ks("##part_list"), 10, 40, &pls);
                if (popen) w->list_end(&pls);
                w->state(&ps);
            }
            ImGui::EndChild();
            ImGui::End();
            return std::pair<bool, KilnUiWidgetState>{popen, ps};
        };
        io.AddMousePosEvent(180, 60);  // inside ##part_list's clipped top half (20..150), above ##part_host (150..350)
        for (int f = 0; f < 3; ++f) {
            auto [popen, ps] = [&] {
                std::pair<bool, KilnUiWidgetState> res{};
                frame([&] { res = partial_list_scene(); });
                return res;
            }();
            partial_hover_clipped_clear = popen && (ps.result & KILN_UI_W_HOVERED) == 0;
        }
        io.AddMousePosEvent(180, 200);  // inside ##part_list's visible lower half (150..260)
        for (int f = 0; f < 3; ++f) {
            auto [popen, ps] = [&] {
                std::pair<bool, KilnUiWidgetState> res{};
                frame([&] { res = partial_list_scene(); });
                return res;
            }();
            partial_hover_visible_set = popen && (ps.result & KILN_UI_W_HOVERED) != 0;
        }
        req(partial_hover_clipped_clear && partial_hover_visible_set,
            "list_begin: partially clipped scroll list does not report HOVERED over its clipped region");

        bool zero_room_ok = false;
        io.AddMousePosEvent(180, 60);
        for (int f = 0; f < 40; ++f) {
            frame([&] {
                // zero-room list_begin after hovered visible button: must record frame/id/0 and suppress InfoTip on prior button
                check_window("last.zero.list", 0, 0, 600, 400);
                w->place(120, 40, 260, 80);
                w->button(ks("##vis_before_zero"), ks("Hover"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                KilnUiListState zls{};
                zls.size = sizeof zls;
                w->place(120, 120, 125, 160);  // narrower than rail + gap -> view width 0
                const bool zopen = w->list_begin(ks("##zero_list"), 10, 40, &zls);
                KilnUiWidgetState zs{};
                zs.size = sizeof zs;
                w->state(&zs);
                const uint32_t ztip = w->info_tip(ks("Zero list tip"), 0, KilnStr{});
                zero_room_ok = !zopen && zs.x0 == 120 && zs.y0 == 120 && zs.x1 == 125 && zs.y1 == 160 &&
                               zs.id != 0 && zs.result == 0 && ztip == 0;
                ImGui::End();
            });
        }

        bool max_depth_ok = false;
        io.AddMousePosEvent(180, 60);
        for (int f = 0; f < 40; ++f) {
            frame([&] {
                // nested lists: max depth overflow clears state & suppresses tip; clipped inner list preserves outer list
                check_window("last.nest.list", 0, 0, 800, 600);
                KilnUiListState nls[5]{};
                for (auto& s : nls) s.size = sizeof s;
                int opened = 0;
                for (int d = 0; d < 4; ++d) {
                    char lid[24];
                    std::snprintf(lid, sizeof lid, "##nest%d", d);
                    w->place(40, 40, 600, 400);
                    if (!w->list_begin(ks(lid), 4, 40, &nls[d])) break;
                    ++opened;
                }
                if (opened == 4) {
                    w->place(120, 40, 260, 80);
                    w->button(ks("##vis_in_d4"), ks("D4"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                    w->place(60, 100, 500, 300);
                    const bool open5 = w->list_begin(ks("##nest4"), 4, 40, &nls[4]);
                    KilnUiWidgetState ms{};
                    ms.size = sizeof ms;
                    w->state(&ms);
                    const uint32_t mtip = w->info_tip(ks("Depth 5 tip"), 0, KilnStr{});
                    max_depth_ok = !open5 && is_zero_state(ms) && mtip == 0;
                }
                for (int d = opened - 1; d >= 0; --d) w->list_end(&nls[d]);
                ImGui::End();
            });
        }

        bool caption_in_list_ok = false, nested_clip_ok = false;
        io.AddMousePosEvent(920, 60);  // inside ##outer_cap row 0 (865..1400, 42..92)
        for (int f = 0; f < 40; ++f) {
            frame([&] {
                // clipped inner list + caption_row inside open outer list
                check_window("last.outer.cap", 820, 0, 700, 500);
                KilnUiListState outer{}, inner{};
                outer.size = sizeof outer;
                inner.size = sizeof inner;
                inner.selected = 99;
                const uint32_t caps[] = {1};
                outer.captions = caps;
                outer.caption_count = 1;
                w->place(860, 40, 1420, 400);
                if (w->list_begin(ks("##outer_cap"), 4, 50, &outer)) {
                    KilnUiRow r{};
                    r.size = sizeof r;
                    r.title = ks("First");
                    w->list_row(ks("##r0"), &r, 0);
                    KilnUiRow cap{};
                    cap.size = sizeof cap;
                    cap.title = ks("Section");
                    cap.row_flags = KILN_UI_ROW_CAPTION;
                    w->list_row(KilnStr{}, &cap, 0);
                    KilnUiWidgetState cs{};
                    cs.size = sizeof cs;
                    w->state(&cs);
                    const uint32_t ctip = w->info_tip(ks("Caption tip"), 0, KilnStr{});
                    caption_in_list_ok = cs.id == 0 && cs.result == 0 && cs.x1 > cs.x0 && cs.y1 > cs.y0 && ctip == 0;

                    w->place(880, -200, 1120, -100);  // clipped above outer list viewport
                    const bool iopen = w->list_begin(ks("##inner_clip"), 4, 40, &inner);
                    KilnUiWidgetState is{};
                    is.size = sizeof is;
                    w->state(&is);
                    w->list_end(&outer);
                    KilnUiWidgetState os{};
                    os.size = sizeof os;
                    w->state(&os);
                    nested_clip_ok = !iopen && is.x0 == 880 && is.y0 == -200 && is.x1 == 1120 && is.y1 == -100 &&
                                     is.id != 0 && is.result == 0 && os.x0 == 860 && os.y0 == 40 && os.x1 == 1420 && os.y1 == 400;
                }
                ImGui::End();
            });
        }
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame([] {});
        req(zero_room_ok, "list_begin: zero-room list records frame/id/0 and suppresses InfoTip on prior widget");
        req(max_depth_ok, "list_begin: nesting beyond kMaxDepth clears state() and suppresses InfoTip");
        req(caption_in_list_ok, "list_row(CAPTION): inside a list updates state() to caption bounds and prevents stale InfoTip");
        req(nested_clip_ok, "list_begin: clipped inner list records its bounds and keeps outer list balanced");
    }

    // dropdown_highlight (kiln#304): real ImGui popup browse with mouse hover, keyboard navigation while cursor stays
    // stationary, intentional pointer takeover, Esc and outside-click cancel, confirm commit, and two openable dropdowns.
    {
        const KilnStr border_choices[] = {ks("Solid"), ks("Dotted"), ks("None")};
        const KilnStr other_choices[] = {ks("Alpha"), ks("Beta")};
        int32_t idx1 = 0, idx2 = 0;
        uint32_t id1 = 0, id2 = 0;
        uint32_t res1 = 0, res2 = 0;
        int32_t hl1 = -99, hl2 = -99, hl0 = -99;
        ImRect box1{}, box2{}, pop_rect{};
        auto draw = [&] {
            check_window("dropdown.preview", 0, 0, 700, 500);
            w->place(80, 60, 300, 96);
            res1 = w->dropdown(ks("##dd_border"), KilnStr{}, &idx1, border_choices, 3, 0, KilnStr{});
            KilnUiWidgetState s1{};
            s1.size = sizeof s1;
            if (w->state(&s1) == KILN_OK) {
                id1 = s1.id;
                box1 = ImRect(ImVec2(s1.x0, s1.y0), ImVec2(s1.x1, s1.y1));
            }
            hl1 = w->dropdown_highlight(id1);
            hl0 = w->dropdown_highlight(0);

            w->place(80, 260, 300, 296);
            res2 = w->dropdown(ks("##dd_other"), KilnStr{}, &idx2, other_choices, 2, 0, KilnStr{});
            KilnUiWidgetState s2{};
            s2.size = sizeof s2;
            if (w->state(&s2) == KILN_OK) {
                id2 = s2.id;
                box2 = ImRect(ImVec2(s2.x0, s2.y0), ImVec2(s2.x1, s2.y1));
            }
            hl2 = w->dropdown_highlight(id2);

            pop_rect = ImRect();
            if (GImGui->OpenPopupStack.Size > 0 && GImGui->OpenPopupStack.back().Window) {
                ImGuiWindow* pw = GImGui->OpenPopupStack.back().Window;
                pop_rect = ImRect(pw->Pos, ImVec2(pw->Pos.x + pw->Size.x, pw->Pos.y + pw->Size.y));
            }
            ImGui::End();
        };
        auto row_center = [&](int row, int count) {
            const float rh = (pop_rect.GetHeight() - 2.0f) / static_cast<float>(count);
            return ImVec2((pop_rect.Min.x + pop_rect.Max.x) * 0.5f, pop_rect.Min.y + 1.0f + (static_cast<float>(row) + 0.5f) * rh);
        };
        auto click_at = [&](ImVec2 p) {
            io.AddMousePosEvent(p.x, p.y);
            frame(draw);
            io.AddMouseButtonEvent(0, true);
            frame(draw);
            io.AddMouseButtonEvent(0, false);
            frame(draw);
            frame(draw);  // let ImGui settle the opened/closed popup window before the next input
        };

        // Closed state: no highlight
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame(draw);
        req(id1 != 0 && id2 != 0 && hl1 == -1 && hl2 == -1 && hl0 == -1,
            "dropdown_highlight: closed dropdowns and zero id return -1");

        // Click dropdown 1 to open; hover Dotted (1) then None (2) without committing
        click_at(box1.GetCenter());
        const bool opened1 = (res1 & KILN_UI_W_ACTIVE) != 0 && pop_rect.GetHeight() > 10.0f && idx1 == 0 && hl2 == -1;
        const ImVec2 p_row1 = row_center(1, 3);
        const ImVec2 p_row2 = row_center(2, 3);
        const ImVec2 p_row0 = row_center(0, 3);
        io.AddMousePosEvent(p_row1.x, p_row1.y);
        frame(draw);
        const int32_t seen_hl1 = hl1;
        const bool hover1_ok = hl1 == 1 && idx1 == 0 && (res1 & KILN_UI_W_CHANGED) == 0 && hl2 == -1;
        io.AddMousePosEvent(p_row2.x, p_row2.y);
        frame(draw);
        const int32_t seen_hl2 = hl1;
        const bool hover2_ok = hl1 == 2 && idx1 == 0 && (res1 & KILN_UI_W_CHANGED) == 0;
        std::snprintf(what, sizeof what, "dropdown_highlight: hovering open popup choices tracks row index without committing (open=%d hl=%d,%d idx=%d)",
                      opened1 ? 1 : 0, seen_hl1, seen_hl2, idx1);
        req(opened1 && hover1_ok && hover2_ok, what);

        // Keyboard navigation while pointer stays stationary on row 2: focus takes over and stationary pointer never steals it
        io.AddKeyEvent(ImGuiKey_DownArrow, true);
        frame(draw);
        io.AddKeyEvent(ImGuiKey_DownArrow, false);
        frame(draw);
        const int32_t after_down1 = hl1;
        io.AddKeyEvent(ImGuiKey_DownArrow, true);
        frame(draw);
        io.AddKeyEvent(ImGuiKey_DownArrow, false);
        frame(draw);
        const int32_t after_down2 = hl1;
        frame(draw);  // stationary cursor still at row 2: highlight must stay on focused row
        const bool kb_holds = after_down1 >= 0 && after_down2 >= 0 && after_down2 != after_down1 && hl1 == after_down2 && idx1 == 0;
        // Intentional pointer movement back to row 0 takes over immediately
        io.AddMousePosEvent(p_row0.x, p_row0.y);
        frame(draw);
        const bool ptr_retake = hl1 == 0 && idx1 == 0;
        req(kb_holds && ptr_retake,
            "dropdown_highlight: keyboard nav beats stationary pointer and intentional pointer move retakes highlight");

        // Escape cancels popup, clears highlight, keeps original index
        io.AddKeyEvent(ImGuiKey_Escape, true);
        frame(draw);
        const bool esc_cancelled = (res1 & KILN_UI_W_CANCELLED) != 0 && hl1 == -1 && idx1 == 0;
        io.AddKeyEvent(ImGuiKey_Escape, false);
        frame(draw);
        req(esc_cancelled && hl1 == -1 && idx1 == 0,
            "dropdown_highlight: Escape cancels popup, clears highlight, and leaves index unchanged");

        // Outside click cancels popup, clears highlight, keeps original index
        click_at(box1.GetCenter());
        io.AddMousePosEvent(p_row1.x, p_row1.y);
        frame(draw);
        const bool before_outside = hl1 == 1;
        io.AddMousePosEvent(550.0f, 40.0f);
        frame(draw);
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        bool outside_cancelled = (res1 & KILN_UI_W_CANCELLED) != 0;
        io.AddMouseButtonEvent(0, false);
        frame(draw);
        outside_cancelled = outside_cancelled || (res1 & KILN_UI_W_CANCELLED) != 0;
        const bool outside_closed = (res1 & KILN_UI_W_ACTIVE) == 0 && hl1 == -1 && idx1 == 0;
        std::snprintf(what, sizeof what, "dropdown_highlight: outside click cancels popup, clears highlight, and leaves index unchanged (pre=%d cancel=%d closed=%d hl=%d idx=%d)",
                      before_outside ? 1 : 0, outside_cancelled ? 1 : 0, outside_closed ? 1 : 0, hl1, idx1);
        req(before_outside && outside_cancelled && outside_closed, what);

        // Confirming a choice commits once, clears ACTIVE on the commit frame itself, and clears transient highlight
        click_at(box1.GetCenter());
        io.AddMousePosEvent(p_row1.x, p_row1.y);
        frame(draw);
        const bool before_commit = hl1 == 1 && idx1 == 0;
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frame(draw);
        const bool committed_ok = idx1 == 1 && hl1 == -1 && (res1 & KILN_UI_W_ACTIVE) == 0;
        std::snprintf(what, sizeof what, "dropdown_highlight: clicking a choice commits the new index and clears ACTIVE/highlight (pre=%d idx=%d hl=%d act=%d)",
                      before_commit ? 1 : 0, idx1, hl1, (res1 & KILN_UI_W_ACTIVE) != 0 ? 1 : 0);
        req(before_commit && committed_ok, what);

        // Confirming the ALREADY-SELECTED choice (idx1 == 1) clears ACTIVE and highlight on the exact release frame
        // without reporting CHANGED or CANCELLED
        click_at(box1.GetCenter());
        io.AddMousePosEvent(p_row1.x, p_row1.y);
        frame(draw);
        const bool before_same = (res1 & KILN_UI_W_ACTIVE) != 0 && hl1 == 1 && idx1 == 1;
        io.AddMouseButtonEvent(0, true);
        frame(draw);
        io.AddMouseButtonEvent(0, false);
        frame(draw);
        const bool same_closed_immediately =
            idx1 == 1 && hl1 == -1 && (res1 & (KILN_UI_W_ACTIVE | KILN_UI_W_CHANGED | KILN_UI_W_CANCELLED)) == 0;
        std::snprintf(what, sizeof what,
                      "dropdown_highlight: confirming the already-selected choice clears ACTIVE and highlight immediately without CHANGED (pre=%d res=%u hl=%d idx=%d)",
                      before_same ? 1 : 0, res1, hl1, idx1);
        req(before_same && same_closed_immediately, what);

        // Controller navigation (D-pad + B cancel) inside an open dropdown while pointer sits stationary over another choice
        {
            const ImGuiConfigFlags saved_cfg = io.ConfigFlags;
            const ImGuiBackendFlags saved_be = io.BackendFlags;
            io.ConfigFlags |= ImGuiConfigFlags_NavEnableGamepad;
            io.BackendFlags |= ImGuiBackendFlags_HasGamepad;
            click_at(box1.GetCenter());
            io.AddMousePosEvent(p_row2.x, p_row2.y);  // park pointer on row 2
            frame(draw);
            const bool pad_hover_start = hl1 == 2 && idx1 == 1;
            io.AddKeyEvent(ImGuiKey_GamepadDpadUp, true);
            frame(draw);
            io.AddKeyEvent(ImGuiKey_GamepadDpadUp, false);
            frame(draw);
            const int32_t pad_hl_up = hl1;
            frame(draw);  // stationary cursor on row 2 must NOT steal from controller focus
            const bool pad_holds = pad_hl_up >= 0 && pad_hl_up != 2 && hl1 == pad_hl_up && idx1 == 1;
            io.AddKeyEvent(ImGuiKey_GamepadFaceRight, true);  // B cancels without committing
            frame(draw);
            const bool pad_cancelled = (res1 & KILN_UI_W_CANCELLED) != 0 && (res1 & KILN_UI_W_ACTIVE) == 0 && hl1 == -1 && idx1 == 1;
            io.AddKeyEvent(ImGuiKey_GamepadFaceRight, false);
            frame(draw);
            io.ConfigFlags = saved_cfg;
            io.BackendFlags = saved_be;
            std::snprintf(what, sizeof what,
                          "dropdown_highlight: controller D-pad beats stationary pointer and B cancels cleanly (start=%d up=%d holds=%d cancel=%d hl=%d idx=%d)",
                          pad_hover_start ? 1 : 0, pad_hl_up, pad_holds ? 1 : 0, pad_cancelled ? 1 : 0, hl1, idx1);
            req(pad_hover_start && pad_holds && pad_cancelled, what);
        }

        // Long scrolling dropdown (cut == true): keyboard navigation scrolls past the visible fold while stationary cursor never steals highlight
        {
            const KilnStr long_choices[] = {
                ks("C00"), ks("C01"), ks("C02"), ks("C03"), ks("C04"), ks("C05"),
                ks("C06"), ks("C07"), ks("C08"), ks("C09"), ks("C10"), ks("C11"),
                ks("C12"), ks("C13"), ks("C14"), ks("C15"), ks("C16"), ks("C17"),
                ks("C18"), ks("C19"), ks("C20"), ks("C21"), ks("C22"), ks("C23"),
            };
            int32_t lidx = 0;
            uint32_t lid = 0, lres = 0;
            int32_t lhl = -99;
            ImRect lbox{}, lpop{};
            auto draw_long = [&] {
                check_window("dropdown.long", 0, 0, 700, 500);
                // Place near vertical middle so popup below is capped (< 24 rows -> cut == true, scrollable)
                w->place(80, 320, 300, 356);
                lres = w->dropdown(ks("##dd_long"), KilnStr{}, &lidx, long_choices, 24, 0, KilnStr{});
                KilnUiWidgetState sl{};
                sl.size = sizeof sl;
                if (w->state(&sl) == KILN_OK) {
                    lid = sl.id;
                    lbox = ImRect(ImVec2(sl.x0, sl.y0), ImVec2(sl.x1, sl.y1));
                }
                lhl = w->dropdown_highlight(lid);
                lpop = ImRect();
                if (GImGui->OpenPopupStack.Size > 0 && GImGui->OpenPopupStack.back().Window) {
                    ImGuiWindow* pw = GImGui->OpenPopupStack.back().Window;
                    lpop = ImRect(pw->Pos, ImVec2(pw->Pos.x + pw->Size.x, pw->Pos.y + pw->Size.y));
                }
                ImGui::End();
            };
            io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
            frame(draw_long);
            io.AddMousePosEvent(lbox.GetCenter().x, lbox.GetCenter().y);
            frame(draw_long);
            io.AddMouseButtonEvent(0, true);
            frame(draw_long);
            io.AddMouseButtonEvent(0, false);
            frame(draw_long);
            frame(draw_long);
            // Park stationary pointer near top of popup while stepping down 12 rows past the visible fold
            io.AddMousePosEvent((lpop.Min.x + lpop.Max.x) * 0.5f, lpop.Min.y + 18.0f);
            frame(draw_long);
            for (int step = 0; step < 12; ++step) {
                io.AddKeyEvent(ImGuiKey_DownArrow, true);
                frame(draw_long);
                io.AddKeyEvent(ImGuiKey_DownArrow, false);
                frame(draw_long);
            }
            const int32_t scrolled_hl = lhl;
            frame(draw_long);  // stationary cursor over top row must NOT steal scrolled keyboard focus
            const bool scroll_kb_ok = (lres & KILN_UI_W_ACTIVE) != 0 && scrolled_hl >= 10 && lhl == scrolled_hl && lidx == 0;
            io.AddKeyEvent(ImGuiKey_Escape, true);
            frame(draw_long);
            io.AddKeyEvent(ImGuiKey_Escape, false);
            io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
            frame(draw_long);
            std::snprintf(what, sizeof what,
                          "dropdown_highlight: scrolling long popup keeps keyboard highlight past fold over stationary cursor (ok=%d hl=%d now=%d idx=%d)",
                          scroll_kb_ok ? 1 : 0, scrolled_hl, lhl, lidx);
            req(scroll_kb_ok && lhl == -1 && lidx == 0, what);
        }

        // Second openable dropdown tracks its own highlight independently
        click_at(box2.GetCenter());
        const ImVec2 p2_row1 = row_center(1, 2);
        io.AddMousePosEvent(p2_row1.x, p2_row1.y);
        frame(draw);
        const bool second_ok = (res2 & KILN_UI_W_ACTIVE) != 0 && hl2 == 1 && hl1 == -1 && idx2 == 0;
        io.AddKeyEvent(ImGuiKey_Escape, true);
        frame(draw);
        io.AddKeyEvent(ImGuiKey_Escape, false);
        io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
        frame(draw);
        std::snprintf(what, sizeof what, "dropdown_highlight: second dropdown tracks its own highlight independently (ok=%d hl2=%d idx2=%d)",
                      second_ok ? 1 : 0, hl2, idx2);
        req(second_ok && hl2 == -1 && idx2 == 0, what);
    }

    // what a page costs: 300 widgets on screen (60 lines of a button, a toggle, a check box, a slider and a value row), per
    // widget and frame, next to plain ImGui widgets on the same page (a tall picture at UI scale 1 so none is clipped)
    static bool flags[300];
    static float values[300];
    int visible = 0;
    auto page = [&](bool kiln) {
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(kui::g_w, kui::g_h));
        ImGui::Begin("bench", nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoSavedSettings);
        visible = 0;
        for (int i = 0; i < 300; ++i) {
            ImGui::PushID(i);
            const int k = i % 5;
            if (k) ImGui::SameLine();
            if (k == 4) ImGui::SetNextItemWidth(250);
            uint32_t r = 1;
            if (kiln) {
                if (k == 0) r = w->button(ks("b"), ks("Open ledger"), KILN_UI_BUTTON_PRIMARY, 0, 0, KilnStr{});
                else if (k == 1) r = w->toggle(ks("t"), KilnStr{}, &flags[i], 0, KilnStr{});
                else if (k == 2) r = w->check(ks("c"), ks("Show pins"), &flags[i], 0, KilnStr{});
                else if (k == 3) r = w->slider(ks("s"), KilnStr{}, &values[i], 0, 100, 1, ks("%.0f m"), 0, KilnStr{});
                else w->value_row(ks("Radius"), ks("160 m"), 0);
                if (w->state(&st) == KILN_OK && st.x1 > st.x0 && st.y1 <= kui::g_h && st.x1 <= kui::g_w) ++visible;
                (void)r;
            } else {
                if (k == 0) ImGui::Button("Open ledger");
                else if (k == 1 || k == 2) ImGui::Checkbox("Show pins", &flags[i]);
                else if (k == 3) ImGui::SliderFloat("##s", &values[i], 0, 100, "%.0f m");
                else ImGui::Text("Radius 160 m");
            }
            ImGui::PopID();
        }
        ImGui::End();
    };
    const float bench_w = kui::g_w, bench_h = kui::g_h;
    set_size(1920, 4400, 1);
    auto time_page = [&](bool kiln) {
        for (int i = 0; i < 5; ++i) frame([&] { page(kiln); });
        double best = 1e30;
        for (int i = 0; i < 40; ++i) {
            double spent = 0;
            frame([&] {
                const auto t0 = std::chrono::steady_clock::now();
                page(kiln);
                spent = std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count();
            });
            best = std::min(best, spent);
        }
        return best / 300.0;
    };
    const double kiln_us = time_page(true);
    const int kiln_visible = visible;
    const double imgui_us = time_page(false);
    set_size(static_cast<int>(bench_w), static_cast<int>(bench_h), 1);
    double env_us = 1e30;  // kui::w::env(), which every widget call makes (the tokens in effect and the scale): best of 10
    for (int r = 0; r < 10; ++r)
        frame([&] {
            check_window("bench.env", 0, 0);
            const auto t0 = std::chrono::steady_clock::now();
            float sink = 0;
            for (int i = 0; i < 300; ++i) sink += kui::w::env().s;
            env_us = std::min(env_us, std::chrono::duration<double, std::micro>(std::chrono::steady_clock::now() - t0).count() / 300.0);
            ImGui::End();
            if (sink < 0) std::printf("%f\n", sink);
        });
    std::snprintf(what, sizeof what,
                  "a page of 300 widgets (%d on screen): %.2f us per widget, %.2f ms a frame (plain ImGui %.2f us; the tokens and scale "
                  "%.2f us)",
                  kiln_visible, kiln_us, kiln_us * 0.3, imgui_us, env_us);
    req(kiln_visible == 300 && kiln_us < 60, what);
}

// The `hints` scene: kiln.ui.widgets' key hints for the keyboard and the three pad families (the hint bar's pieces,
// plate 12's footer), with the game's glyphs where the game data has them (else the drawn fallback).
void scene_hints() {
    const float s = S();
    const KilnUiWidgetsApi* w = W();
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(kui::g_w, kui::g_h));
    ImGui::PushStyleVar(ImGuiStyleVar_WindowPadding, ImVec2(60 * s, 60 * s));
    ImGui::Begin("hints", nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoSavedSettings);
    ImGui::PopStyleVar();
    const struct {
        uint32_t device, glyphs;
        const char* name;
    } rows[] = {{KILN_UI_DEVICE_KEYBOARD, KILN_UI_PAD_GLYPHS_XBOX, "Keyboard and mouse"},
                {KILN_UI_DEVICE_GAMEPAD, KILN_UI_PAD_GLYPHS_XBOX, "Xbox"},
                {KILN_UI_DEVICE_GAMEPAD, KILN_UI_PAD_GLYPHS_PLAYSTATION, "PlayStation"},
                {KILN_UI_DEVICE_GAMEPAD, KILN_UI_PAD_GLYPHS_SWITCH, "Switch"}};
    const KilnUiHint bar[] = {{KILN_UI_HINT_CONFIRM, 0, ks("Select"), {}}, {KILN_UI_HINT_BACK, 0, ks("Back"), {}},
                              {KILN_UI_HINT_SEARCH, 0, ks("Search"), {}},  {KILN_UI_HINT_ALT, 0, ks("Settings"), ks("S")},
                              {KILN_UI_HINT_PREV, 0, ks("Section"), {}},   {KILN_UI_HINT_SCROLL, 0, ks("Scroll"), {}}};
    for (const auto& r : rows) {
        kui::g_harness_input.device = r.device;
        kui::g_harness_input.glyphs = r.glyphs;
        w->divider(ks(r.name), KilnStr{nullptr, 0});
        w->hint_bar(bar, sizeof bar / sizeof bar[0]);
        ImGui::Dummy(ImVec2(0, 24 * s));
    }
    kui::g_harness_input = kui::wstate::snapshot(nullptr, KILN_UI_PAD_GLYPHS_AUTO);
    ImGui::End();
}

// kiln.ui.widgets' own containers in any look: a framed panel whose contents overflow (its scrollbar), a scroll list in it and
// an open drop-down whose 60 choices are cut (its pop-up's scrollbar), drawn over the same world in the frame's base look (the
// classic one, as an older mod's window has it), the token look, the classic game look pushed, Kiln's ember look and a mod's
// theme with a wide, round, tan scrollbar and its own borders. The widgets set every style value their child and pop-up
// windows take from the tokens (widgets.h ContainerStyle): every picture is the same, pixel for pixel. The host window draws
// nothing of its own (no decoration, no background).
template <class Req>
void widgets_look_check(Req&& req) {
    const KilnUiWidgetsApi* w = W();
    KilnUiThemeDef def{};
    def.size = sizeof def;
    def.base = KILN_UI_STYLE_GAME;
    def.background = -1;
    def.rounding = 12;
    def.var_mask = 1u << KILN_UI_VAR_SCROLLBAR_SIZE;
    def.vars[KILN_UI_VAR_SCROLLBAR_SIZE][0] = 30;
    def.color_mask = (1ull << KILN_UI_COLOR_SCROLLBAR_GRAB) | (1ull << KILN_UI_COLOR_SCROLLBAR_BG) | (1ull << KILN_UI_COLOR_POPUP_BG) |
                     (1ull << KILN_UI_COLOR_BORDER);
    def.colors[KILN_UI_COLOR_SCROLLBAR_GRAB] = 0xc8a46eff;
    def.colors[KILN_UI_COLOR_SCROLLBAR_BG] = 0x5a4632ff;
    def.colors[KILN_UI_COLOR_POPUP_BG] = 0x203040ff;
    def.colors[KILN_UI_COLOR_BORDER] = 0xff0000ff;
    KilnHandle theme = 0;
    const bool have_theme = kui::theme_create(1, &def, &theme) == KILN_OK;
    std::vector<std::string> names;
    for (int i = 0; i < 60; ++i) names.push_back("Choice " + std::to_string(i + 1));
    std::vector<KilnStr> choices;
    for (const auto& n : names) choices.push_back(ks(n.c_str()));
    static const char* const kLook[] = {"the frame's base (classic) look", "the token look", "the classic game look",
                                        "Kiln's ember look", "a mod's theme"};
    std::vector<std::vector<uint8_t>> pics;
    for (int look = 0; look < 5; ++look) {
        if (look == 4 && !have_theme) break;
        int32_t index = 3;
        render([&] {
            const float s = S();
            if (look == 1) kui::style_push(KILN_UI_STYLE_GAME);
            else if (look == 2) kui::style_push_classic(KILN_UI_STYLE_GAME);
            else if (look == 3) kui::style_push(KILN_UI_STYLE_KILN);
            else if (look == 4) kui::theme_push(theme);
            ImGui::SetNextWindowPos(ImVec2(0, 0));
            ImGui::SetNextWindowSize(ImVec2(kui::g_w, kui::g_h));
            ImGui::Begin("looks.host", nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoSavedSettings |
                                                    ImGuiWindowFlags_NoBringToFrontOnFocus);
            const float x = 120 * s, y = 100 * s;
            ImGui::SetCursorScreenPos(ImVec2(x, y));
            if (w->panel_begin(ks("looks.panel"), KILN_UI_PANEL_FRAMED, 620, 520)) {
                const ImVec2 o = ImGui::GetCursorScreenPos();
                KilnUiListState ls{};
                ls.size = sizeof ls;
                w->place(o.x, o.y, o.x + 480 * s, o.y + 300 * s);
                if (w->list_begin(ks("looks.list"), 30, 56, &ls)) {
                    for (int32_t r = ls.first; r >= 0 && r <= ls.last; ++r) {
                        const std::string t = "Row " + std::to_string(r + 1);
                        KilnUiRow row{};
                        row.size = sizeof row;
                        row.title = ks(t.c_str());
                        row.subtitle = ks("A second line");
                        w->list_row(KilnStr{}, &row, 0);
                    }
                    w->list_end(&ls);
                }
                ImGui::SetCursorScreenPos(ImVec2(o.x, o.y + 1400 * s));  // past the panel's bottom: it scrolls
                ImGui::Dummy(ImVec2(10 * s, 10 * s));
                w->panel_end();
            }
            const ImGuiID popup = ImHashStr("##choices", 0, ImGui::GetID("looks.drop"));
            if (!ImGui::IsPopupOpen(popup, ImGuiPopupFlags_None)) ImGui::OpenPopupEx(popup, ImGuiPopupFlags_None);
            w->place(900 * s, 700 * s, 1260 * s, 747 * s);
            w->dropdown(ks("looks.drop"), KilnStr{}, &index, choices.data(), static_cast<uint32_t>(choices.size()), 0, KilnStr{});
            ImGui::End();
            if (look > 0) kui::style_pop();
        });
        pics.push_back(g_pic.px);
        if (look == 0) {  // the scrollbars the check is about are there: the panel's, and the cut drop-down's
            bool panel_bar = false, popup_bar = false;
            for (ImGuiWindow* win : GImGui->Windows) {
                if (!win->WasActive) continue;
                if ((win->Flags & ImGuiWindowFlags_ChildWindow) && std::strstr(win->Name, "/looks.panel_")) panel_bar |= win->ScrollbarY;  // the list inside has none
                if ((win->Flags & ImGuiWindowFlags_Popup) && win->ParentWindow && std::strcmp(win->ParentWindow->Name, "looks.host") == 0)
                    popup_bar |= win->ScrollbarY;
            }
            char b[160];
            std::snprintf(b, sizeof b, "the look check's panel and open drop-down both scroll (panel %d, drop-down %d)", panel_bar, popup_bar);
            req(panel_bar && popup_bar, b);
        }
    }
    ImGui::ClosePopupsOverWindow(nullptr, false);
    // a page that places its last widgets inside the panel's bottom padding (the Mods detail's actions, 24 units from the frame
    // in a 32-unit padding) does not make the panel scroll: no scrollbar, nothing hidden; past the panel's edge it scrolls
    bool fits_bar = true, past_bar = false;
    for (int round = 0; round < 2; ++round) {
        for (int f = 0; f < 4; ++f) {
            frame([&] {
                const float s = S();
                ImGui::SetNextWindowPos(ImVec2(0, 0));
                ImGui::SetNextWindowSize(ImVec2(kui::g_w, kui::g_h));
                ImGui::Begin("looks.pad", nullptr, ImGuiWindowFlags_NoDecoration | ImGuiWindowFlags_NoBackground | ImGuiWindowFlags_NoSavedSettings);
                const float x = 120 * s, y = 100 * s, h = 500 * s;
                ImGui::SetCursorScreenPos(ImVec2(x, y));
                if (w->panel_begin(ks(round ? "looks.pad.past" : "looks.pad.fits"), KILN_UI_PANEL_FRAMED, 600, 500)) {
                    const float bottom = round ? y + h + 40 * s : y + h - 24 * s;  // the last widget's bottom
                    w->place(x + 32 * s, bottom - 47 * s, x + 200 * s, bottom);
                    w->button(ks("act"), ks("Act"), KILN_UI_BUTTON_PRIMARY, 0, 0, KilnStr{});
                    ImGui::SetCursorScreenPos(ImVec2(x + 32 * s, bottom - 47 * s));
                    ImGui::Dummy(ImVec2(168 * s, 47 * s));  // as a page laid out by the cursor (SetCursor, then the widget)
                    ImGuiWindow* pw = ImGui::GetCurrentWindow();
                    w->panel_end();
                    (round ? past_bar : fits_bar) = pw->ScrollbarY;
                }
                ImGui::End();
            });
        }
    }
    req(!fits_bar, "a panel whose last widget ends inside its bottom padding does not scroll (no scrollbar)");
    req(past_bar, "a panel whose contents pass its edge scrolls");
    for (size_t k = 1; k < pics.size(); ++k) {
        size_t diff = 0;
        for (size_t i = 0; i < pics[0].size() && i < pics[k].size(); ++i) diff += pics[0][i] != pics[k][i];
        char what[200];
        std::snprintf(what, sizeof what, "widgets' panel, list and open drop-down look the same in %s as in %s (%zu bytes differ)", kLook[k],
                      kLook[0], diff);
        req(diff == 0 && pics[k].size() == pics[0].size(), what);
    }
    req(pics.size() == 5, "a mod's theme to draw them in");
}
