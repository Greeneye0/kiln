// SPDX-License-Identifier: MIT
// The render harness's scenes of kiln.ui.chrome (window_skin.cpp): a window in the game look's frame and Kiln's notices,
// against the design's plates 09 (the default mod window, "Flame Altars") and 10 (toasts, server notice, HUD line), and an
// existing mod's plain ImGui window in the player's game look. Included by harness.cpp after its drawing helpers. What a
// scene draws inside a window is the mod's part (here the harness's helpers stand in for B1's widgets); the frame, the
// title row, the notices and the HUD line are kiln.ui.chrome's.

const KilnUiChromeApi* C() { return kui::chrome_table(); }

// Plate 09: the altar ledger, a mod window in the player's game look, over the dimmed world.
void scene_flame_altars() {
    const float s = S(), W = kui::g_w, H = kui::g_h;
    const KilnUiTokens t = tokens();
    const float ww = 830 * s, wh = 574 * s;
    kui::style_push(KILN_UI_STYLE_GAME);  // the window's look: the player's, the game look (UiEngine.DrawWindow pushes it)
    ImGui::SetNextWindowPos(ImVec2(W * 0.5f, H * 0.5f - 3 * s), ImGuiCond_Always, ImVec2(0.5f, 0.5f));
    ImGui::SetNextWindowSize(ImVec2(ww, wh), ImGuiCond_Always);
    KilnUiChromeWindow cw{};
    cw.size = sizeof cw;
    cw.flags = KILN_UI_CHROME_TITLE_ROW | KILN_UI_CHROME_CLOSE | KILN_UI_CHROME_NO_MOTION;  // the static plate: no fade
    cw.caption = ks("Mod window");
    cw.window_flags = ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoScrollbar;
    if (C()->begin(ks("Mod window###flame.altars"), &cw) & KILN_UI_CHROME_VISIBLE) {
        // the mod's own drawing (its art, its title, its table, its actions) from where the contents start
        const ImVec2 o = ImGui::GetCursorScreenPos();
        const float x0 = o.x, x1 = o.x + ImGui::GetContentRegionAvail().x;
        float y = o.y;
        const uint32_t L = KILN_UI_LAYER_WINDOW;
        // the mod's art: a stand-in (the plate shows the mod's own altar tile)
        nine(KILN_UI_ART_SOFT_GLOW, x0 + 8 * s, y + 4 * s, x0 + 110 * s, y + 100 * s, (t.colors[KILN_UI_TOKEN_EMBER] & 0xffffff00u) | 0x50u, 0,
             KILN_UI_NINE_STRETCH, L);
        nine(KILN_UI_ART_DIAMOND, x0 + 42 * s, y + 30 * s, x0 + 76 * s, y + 70 * s, t.colors[KILN_UI_TOKEN_TRIM], 0, KILN_UI_NINE_STRETCH, L);
        text(KILN_TEXT_STYLE_UI_SCREEN_TITLE, x0 + 137 * s, y + 33 * s, "Flame Altars", 42, KILN_RENDER_TEXT_CENTER_Y, L);
        text(KILN_TEXT_STYLE_UI_SECONDARY, x0 + 137 * s, y + 75 * s, "Embervale \xC2\xB7 Altar ledger", 22, KILN_RENDER_TEXT_CENTER_Y, L);
        y += 106 * s + 15 * s;  // .wintitle (106 tall) and its margin
        // the section caption, its rule and the count
        text(KILN_TEXT_STYLE_UI_CAPTION, x0, y, "Your altars", 0, 0, L);
        const float cw0 = text_size(KILN_TEXT_STYLE_UI_CAPTION, "Your altars").x;
        const float rw = text_size(KILN_TEXT_STYLE_UI_SECONDARY, "3 of 6 built", 19).x;
        text(KILN_TEXT_STYLE_UI_SECONDARY, x1, y - 1 * s, "3 of 6 built", 19, KILN_RENDER_TEXT_RIGHT, L);
        const float ry = y + 10 * s;
        ImDrawList* d = ImGui::GetWindowDrawList();
        d->AddRectFilled(ImVec2(x0 + cw0 + 22 * s, ry), ImVec2(x1 - rw - 14 * s, ry + 1 * s), IM_COL32(0x84, 0x80, 0x6e, 0xc0));
        d->AddQuadFilled(ImVec2(x0 + cw0 + 14 * s, ry - 3 * s), ImVec2(x0 + cw0 + 17 * s, ry), ImVec2(x0 + cw0 + 14 * s, ry + 3 * s),
                         ImVec2(x0 + cw0 + 11 * s, ry), IM_COL32(0xaf, 0x98, 0x71, 0xff));
        y += 43 * s;
        // the columns
        text(KILN_TEXT_STYLE_UI_CAPTION, x0 + 14 * s, y, "Altar", 14, 0, L);
        text(KILN_TEXT_STYLE_UI_CAPTION, x1 - 14 * s - 144 * s - 14 * s, y, "Level", 14, KILN_RENDER_TEXT_RIGHT, L);
        text(KILN_TEXT_STYLE_UI_CAPTION, x1 - 14 * s, y, "Build radius", 14, KILN_RENDER_TEXT_RIGHT, L);
        y += 31 * s;
        struct Row {
            const char *name, *where, *level, *radius;
            bool pinned;
        } rows[] = {{"Cinderwatch", "Springlands \xC2\xB7 Pinned", "4", "160 m", true},
                    {"Wickerbank", "Revelwood", "3", "120 m", false},
                    {"Sunspire", "Nomad Highlands", "2", "80 m", false}};
        for (const Row& r : rows) {
            const float rh = 74 * s;
            if (r.pinned) {  // the selected row: its band and the gold bar
                d->AddRectFilled(ImVec2(x0, y), ImVec2(x1, y + rh), IM_COL32(0x42, 0x44, 0x54, 0xff));
                d->AddRectFilled(ImVec2(x0, y), ImVec2(x0 + t.metrics[KILN_UI_METRIC_SELECTED_BAR] * s, y + rh), IM_COL32(0xcf, 0xb4, 0x81, 0xff));
            }
            d->AddRectFilled(ImVec2(x0, y + rh - 1 * s), ImVec2(x1, y + rh), IM_COL32(0x57, 0x57, 0x65, 0xff));
            nine(r.pinned ? KILN_UI_ART_DIAMOND : KILN_UI_ART_CIRCLE, x0 + 18 * s, y + rh * 0.5f - 8 * s, x0 + 34 * s, y + rh * 0.5f + 8 * s,
                 0xd9c7a0ffu, 0, KILN_UI_NINE_STRETCH, L);
            text(KILN_TEXT_STYLE_UI_LIST_NAME, x0 + 52 * s, y + 10 * s, r.name, 24, 0, L);
            text(KILN_TEXT_STYLE_UI_SECONDARY, x0 + 52 * s, y + 40 * s, r.where, 0, 0, L);
            text(KILN_TEXT_STYLE_UI_BODY, x1 - 14 * s - 144 * s - 14 * s, y + rh * 0.5f, r.level, 24, KILN_RENDER_TEXT_RIGHT | KILN_RENDER_TEXT_CENTER_Y, L);
            text(KILN_TEXT_STYLE_UI_BODY, x1 - 14 * s, y + rh * 0.5f, r.radius, 24, KILN_RENDER_TEXT_RIGHT | KILN_RENDER_TEXT_CENTER_Y, L);
            y += rh;
        }
        // the actions: gold "Unpin altar", stone "Settings" (B1's buttons; the harness's stand-in here)
        y += 20 * s;  // .window .actions { margin-top: 20px }
        button(x1 - 114 * s, y, 114 * s, "Settings", 1, false, t);
        button(x1 - 114 * s - 12 * s - 138 * s, y, 138 * s, "Unpin altar", 0, false, t);
        ImGui::Dummy(ImVec2(1, y + 49 * s - o.y));
    }
    C()->end();
    kui::style_pop();
}

// Plate 10: the HUD line, the server notice and the four toasts over the play view, frozen as the static plate is.
void scene_notices() {
    // the target's icon (the game's flame altar, a white mask drawn as it is), its name and the distance in bold
    KilnUiChromeLine line{};
    line.text = ks("Cinderwatch");
    line.value = ks("84 m");
    line.icon = art_path("icons.baseInfo.iconFlameAltar").image;
    C()->hud(KILN_UI_ANCHOR_TOP_LEFT, &line, 1);
    struct Msg {
        uint32_t tone;
        const char *cap, *title, *body;
    } msgs[] = {
        {KILN_UI_CHROME_TONE_INFO, "Information", "Server settings received", "Embervale has synced its world rules."},
        {KILN_UI_CHROME_TONE_OK, "Success", "Altar pinned", "Cinderwatch is marked on your compass."},
        {KILN_UI_CHROME_TONE_WARN, "Warning", "Restart needed", "The new tracking radius applies next launch."},
        {KILN_UI_CHROME_TONE_BAD, "Error", "Workshop Orders could not load", "Install Workshop Library in the launcher."},
    };
    std::vector<KilnUiChromeToast> list;
    KilnUiChromeToast n{};
    n.size = sizeof n;
    n.tone = KILN_UI_CHROME_TONE_INFO;
    n.place = KILN_UI_PLACE_TOP_CENTER;
    n.id = 1;
    n.caption = ks("Server notice");
    n.title = ks("Embervale will restart in ten minutes.");
    n.age_ms = 3000;
    n.hold_ms = 4800;
    n.delay_ms = -1;
    list.push_back(n);
    uint64_t id = 2;
    for (const Msg& m : msgs) {
        KilnUiChromeToast e{};
        e.size = sizeof e;
        e.tone = m.tone;
        e.place = KILN_UI_PLACE_STACK;
        e.id = id++;
        e.caption = ks(m.cap);
        e.title = ks(m.title);
        e.body = ks(m.body);
        e.age_ms = 3000;  // all four in, none leaving: the frozen plate
        e.hold_ms = 4800;
        e.delay_ms = -1;
        list.push_back(e);
    }
    C()->toasts(list.data(), static_cast<uint32_t>(list.size()));
}

// An existing mod's window: plain ImGui in a Ui.Window of the player's game look gets the frame and the token look (left);
// a window the player only looks at, without a title row (right, top); and a long notice that wraps (right, bottom).
void lantern_contents() {
    static bool show = true, glow = false;
    static float radius = 160, warmth = 0.6f;
    static int light = 1;
    static char greeting[64] = "";
    ImGui::TextWrapped("Keeps every lantern in your base lit. Choose the light and how far it reaches; new lanterns take it at once.");
    ImGui::SeparatorText("Light");
    ImGui::Checkbox("Show light reach", &show);
    ImGui::SameLine();
    ImGui::Checkbox("Glow at night", &glow);
    ImGui::SliderFloat("Reach (m)", &radius, 20, 300, "%.0f");
    ImGui::SliderFloat("Warmth", &warmth, 0, 1, "%.2f");
    const char* lights[] = {"Ember", "Moonlight", "Shroud lantern"};
    ImGui::Combo("Light", &light, lights, 3);
    ImGui::InputTextWithHint("Greeting", "Say hello to visitors", greeting, sizeof greeting);
    if (ImGui::BeginTable("t", 3, ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerH)) {
        ImGui::TableSetupColumn("Place");
        ImGui::TableSetupColumn("Light");
        ImGui::TableSetupColumn("On", ImGuiTableColumnFlags_WidthFixed);
        ImGui::TableHeadersRow();
        const char* rows[][2] = {{"Hearth", "Ember"}, {"Gatehouse", "Moonlight"}, {"Orchard", "Ember"}};
        for (auto& r : rows) {
            ImGui::TableNextRow();
            ImGui::TableNextColumn();
            ImGui::TextUnformatted(r[0]);
            ImGui::TableNextColumn();
            ImGui::TextDisabled("%s", r[1]);
            ImGui::TableNextColumn();
            ImGui::TextUnformatted("Yes");
        }
        ImGui::EndTable();
    }
    ImGui::ProgressBar(0.5f, ImVec2(-1, 0), "3 of 6 relit");
    ImGui::Button("Apply to lanterns");
    ImGui::SameLine();
    ImGui::Button("Restore");
}

void scene_mod_window() {
    const float s = S(), W = kui::g_w;
    kui::style_push(KILN_UI_STYLE_GAME);
    ImGui::SetNextWindowPos(ImVec2(W * 0.5f - 860 * s, 50 * s), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(760 * s, 0), ImGuiCond_Always);  // as tall as its contents
    KilnUiChromeWindow cw{};
    cw.size = sizeof cw;
    cw.flags = KILN_UI_CHROME_TITLE_ROW | KILN_UI_CHROME_CLOSE | KILN_UI_CHROME_NO_MOTION;
    cw.caption = ks("Lantern Keeper");
    cw.window_flags = ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_AlwaysAutoResize;
    if (C()->begin(ks("Lantern Keeper###lantern"), &cw) & KILN_UI_CHROME_VISIBLE) lantern_contents();
    C()->end();
    // a panel the player only looks at: no title row, no close button
    ImGui::SetNextWindowPos(ImVec2(W * 0.5f + 60 * s, 50 * s), ImGuiCond_Always);
    cw.flags = KILN_UI_CHROME_NO_MOTION;
    cw.caption = KilnStr{};
    cw.window_flags = ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_AlwaysAutoResize | ImGuiWindowFlags_NoInputs;
    if (C()->begin(ks("###lantern.panel"), &cw) & KILN_UI_CHROME_VISIBLE) {
        ImGui::TextUnformatted("Nearest lantern");
        ImGui::TextDisabled("Gatehouse, 24 m north");
        ImGui::ProgressBar(0.8f, ImVec2(300 * s, 0), "Oil 80 %");
    }
    C()->end();
    kui::style_pop();
    // a toast with a long body, wrapped at the stack's width and cut after four lines; a second HUD line at the right
    KilnUiChromeLine line{};
    line.text = ks("Lanterns lit: 3 of 6");
    C()->hud(KILN_UI_ANCHOR_MIDDLE_RIGHT, &line, 1);
    KilnUiChromeToast e{};
    e.size = sizeof e;
    e.tone = KILN_UI_CHROME_TONE_WARN;
    e.place = KILN_UI_PLACE_STACK;
    e.id = 1;
    e.caption = ks("Warning");
    e.title = ks("Lantern Keeper needs a newer Kiln for its shroud lanterns");
    e.body = ks("The shroud lantern light uses a feature this Kiln does not have yet. Every other light works. Install the newest Kiln "
                "with the launcher to light shroud lanterns, or choose another light in Settings; nothing in your world changes meanwhile.");
    e.age_ms = 3000;
    e.hold_ms = 4800;
    e.delay_ms = -1;
    C()->toasts(&e, 1);
}

// Exercise the actual table and draw lists. The fake canvas can change scale independently of the style.
template <class Req>
void chrome_hud_check(Req&& req) {
    const auto* api = C();
    const bool present = api->header.size >= sizeof(KilnUiChromeApi) && api->toasts_avoiding && api->hud_layout;
    req(present, "chrome: both HUD layout slots are published");
    if (!present) return;
    set_size(2560, 1440, 1);
    KilnUiChromeLine row{};
    row.text = ks("Altitude");
    row.value = ks("24 m");
    KilnUiChromeHudLayout l{};
    l.size = sizeof l;
    KilnUiChromeToast t{};
    t.size = sizeof t;
    t.id = 101;
    t.title = ks("Test");
    t.place = KILN_UI_PLACE_STACK;
    t.hold_ms = 3000;
    t.age_ms = 1000;
    frame([&] {
        auto* bg = ImGui::GetBackgroundDrawList();
        const int first = bg->VtxBuffer.Size;
        api->hud(KILN_UI_ANCHOR_TOP_LEFT, &row, 1);
        const int next = bg->VtxBuffer.Size;
        api->hud_layout(KILN_UI_ANCHOR_TOP_LEFT, &row, 1, &l);
        bool same = next > first && bg->VtxBuffer.Size - next == next - first;
        for (int i = first; same && i < next; ++i) {
            const ImVec2 a = bg->VtxBuffer[i].pos, b = bg->VtxBuffer[i + next - first].pos;
            same = a.x == b.x && a.y == b.y;
        }
        req(same && l.base_scale == S() && l.rect.y == 234 * S(), "chrome: no override preserves the original HUD vertices and canvas scale");

        auto toast = [&](const KilnUiRect* panel) {
            auto& vertices = ImGui::GetForegroundDrawList()->VtxBuffer;
            const int start = vertices.Size;
            if (panel) api->toasts_avoiding(&t, 1, panel, 1);
            else api->toasts(&t, 1);
            ImVec2 lo(1e6f, 1e6f);
            for (int i = start; i < vertices.Size; ++i) {
                lo.x = std::min(lo.x, vertices[i].pos.x);
                lo.y = std::min(lo.y, vertices[i].pos.y);
            }
            return lo;
        };
        const auto before = toast(nullptr);
        const KilnUiRect corner{650, 1200, 100, 200}, tall{0, 0, 750, 1440};
        const auto up = toast(&corner), beside = toast(&tall), after = toast(nullptr);
        req(before.x < 200 && up.y < before.y && beside.x > 730 && after.x == before.x && after.y == before.y,
            "chrome: a corner or whole-column panel moves the notice only for its call");

        l.flags = KILN_UI_HUD_PLACED;
        l.anchor = KILN_UI_ANCHOR_BOTTOM_LEFT;
        l.scale = 1.5f;
        l.offset_x = 80;
        l.offset_y = -108;
        const int moved = bg->VtxBuffer.Size;
        api->hud_layout(KILN_UI_ANCHOR_TOP_LEFT, &row, 1, &l);
        req(bg->VtxBuffer.Size > moved && l.rect.x == 80 * S() && l.applied_scale == 1.5f * S() &&
                std::fabs(l.rect.width / l.original.width - 1.5f) < 0.001f && toast(nullptr).y < before.y,
            "chrome: a moved group clears toasts at its current location");
        const int hidden = bg->VtxBuffer.Size;
        l.flags |= KILN_UI_HUD_HIDDEN;
        api->hud_layout(KILN_UI_ANCHOR_TOP_LEFT, &row, 1, &l);
        req(bg->VtxBuffer.Size == hidden && l.rect.width > 0 && toast(nullptr).y == before.y,
            "chrome: a hidden group measures without drawing or reserving an old position");
        t.age_ms = 5000;
        req(api->toasts_avoiding(&t, 1, &tall, 1) == 0 && t.state == KILN_UI_TOAST_DONE,
            "chrome: a blocked column does not stall expiration");
    });
    set_size(1920, 1080, 1);
    t.age_ms = 1000;
    t.flags = KILN_UI_TOAST_DISMISS;
    const KilnUiRect column{0, 0, 650, 1080};
    frame([&] {
        KilnUiChromeLine lines[32];
        for (auto& line : lines) line = row;
        l.flags = 0;
        api->hud_layout(KILN_UI_ANCHOR_BOTTOM_LEFT, lines, 32, &l);
        auto clears = [&](bool panel) {
            auto& vertices = ImGui::GetForegroundDrawList()->VtxBuffer;
            const int first = vertices.Size;
            if (panel) api->toasts_avoiding(&t, 1, &column, 1);
            else api->toasts(&t, 1);
            // The shadow extends a few pixels past the face of the toast.
            float left = FLT_MAX, top = FLT_MAX;
            for (int i = first; i < vertices.Size; ++i) {
                left = std::min(left, vertices[i].pos.x);
                top = std::min(top, vertices[i].pos.y);
            }
            return vertices.Size > first && top >= -8 && left > (panel ? column.width : l.rect.x + l.rect.width);
        };
        req(clears(false) && clears(true), "chrome: the newest notice stays on screen beside a tall default HUD group");
        // Leave a moved reservation at the bottom of the first column for the next-frame test.
        l.flags = KILN_UI_HUD_PLACED;
        api->hud_layout(KILN_UI_ANCHOR_BOTTOM_LEFT, &row, 1, &l);
    });

    ImGuiIO& io = ImGui::GetIO();
    auto click = [&](float x) {
        io.AddMousePosEvent(x, 940);
        io.AddMouseButtonEvent(ImGuiMouseButton_Left, true);
        frame([&] {
            const bool captured = io.WantCaptureMouse;
            api->toasts(&t, 1);
            const bool before = (t.flags & KILN_UI_TOAST_CLICKED) != 0;
            api->toasts_avoiding(&t, 1, &column, 1);
            const bool after = (t.flags & KILN_UI_TOAST_CLICKED) != 0;
            req(before == (x < column.width) && before != after && io.WantCaptureMouse == captured,
                "chrome: clicks follow the notice across the panel without capture or a stale HUD reservation");
        });
        io.AddMouseButtonEvent(ImGuiMouseButton_Left, false);
        frame([] {});
    };
    click(120);
    click(720);
    io.AddMousePosEvent(-FLT_MAX, -FLT_MAX);
    frame([] {});
}

// kiln.ui.chrome's begin / end against what a window's callback leaves open, as kiln.ui's own window begin / end
// (widgets_check): a callback that returns (it threw) with a panel, a list in it and its own child open leaves ImGui's
// window, style and colour stacks as they were, and the next window draws in itself. ImGui gets only the "###" id (a
// labelled name and its id alone are one window) and never the unsaved-document bullet a caller's flags carry.
template <class Req>
void chrome_check(Req&& req) {
    chrome_hud_check(req);
    const KilnUiWidgetsApi* w = W();
    ImGuiIO& io = ImGui::GetIO();
    const bool assert_before = io.ConfigErrorRecoveryEnableAssert, tip_before = io.ConfigErrorRecoveryEnableTooltip;
    io.ConfigErrorRecoveryEnableAssert = io.ConfigErrorRecoveryEnableTooltip = false;  // the game's build: no asserts
    KilnUiChromeWindow cw{};
    cw.size = sizeof cw;
    cw.flags = KILN_UI_CHROME_TITLE_ROW | KILN_UI_CHROME_CLOSE | KILN_UI_CHROME_NO_MOTION | KILN_UI_CHROME_SILENT;
    cw.caption = ks("Unwind");
    cw.window_flags = ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_UnsavedDocument;
    int stack_before = -1, stack_after = -2, vars_before = -1, vars_after = -2, colors_before = -1, colors_after = -2, lists_after = -1;
    bool next_in_itself = false, one_window = false, no_bullet = false;
    frame([&] {
        ImGuiContext& g = *GImGui;
        stack_before = g.CurrentWindowStack.Size, vars_before = g.StyleVarStack.Size, colors_before = g.ColorStack.Size;
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(600, 400));
        C()->begin(ks("Unwind###chrome.unwind.a"), &cw);
        no_bullet = !(ImGui::GetCurrentWindow()->Flags & ImGuiWindowFlags_UnsavedDocument);
        KilnUiListState ls{};
        ls.size = sizeof ls;
        if (w->panel_begin(ks("p"), KILN_UI_PANEL_PLAIN, 300, 200) && w->list_begin(ks("l"), 20, 30, &ls))
            ImGui::BeginChild("own", ImVec2(50, 50));  // ... and the callback returns (it threw)
        C()->end();
        stack_after = g.CurrentWindowStack.Size, vars_after = g.StyleVarStack.Size, colors_after = g.ColorStack.Size;
        lists_after = kui::lists_open();
        ImGui::SetNextWindowPos(ImVec2(700, 0));
        ImGui::SetNextWindowSize(ImVec2(600, 400));
        C()->begin(ks("###chrome.unwind.b"), &cw);
        w->button(ks("b"), ks("Next"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
        KilnUiWidgetState st{};
        st.size = sizeof st;
        ImGuiWindow* b = ImGui::GetCurrentWindow();
        next_in_itself = w->state(&st) == KILN_OK && st.x0 >= b->Pos.x && st.y0 >= b->Pos.y && b->ParentWindow == nullptr;
        C()->end();
        C()->begin(ks("###chrome.unwind.a"), &cw);  // the same window by its id alone
        one_window = ImGui::GetCurrentWindow() == ImGui::FindWindowByName("###chrome.unwind.a");
        C()->end();
        C()->end();  // an end without a begin ends nothing
    });
    char what[200];
    std::snprintf(what, sizeof what, "chrome end: the panel, list and child a callback left open are ended (stack %d -> %d, vars %d -> %d, colours %d -> %d)",
                  stack_before, stack_after, vars_before, vars_after, colors_before, colors_after);
    req(stack_after == stack_before && vars_after == vars_before && colors_after == colors_before && lists_after == 0, what);
    req(next_in_itself, "chrome end: the next window draws in itself");
    req(one_window, "chrome begin: ImGui gets the \"###\" id only (\"Unwind###x\" and \"###x\" are one window)");
    req(no_bullet, "chrome begin: no unsaved-document bullet in the title row");
    io.ConfigErrorRecoveryEnableAssert = assert_before, io.ConfigErrorRecoveryEnableTooltip = tip_before;
}

// The scale a game-look window draws at (0.2.0-dev.32.17, window_skin.h unit_in_window). A page in such a window lays out
// with Ui.Scale (scale_here; UiKit.Scale) and sizes its panels from the rectangles it laid out (Kiln's Creative menu, mods
// on UiKit: panel_begin(rect.Width / k.Scale, ...)). With "Match the game's UI scale" off the window follows the display's
// DPI rule, and kiln.ui.widgets turned those units back into pixels at the game's scale: the panel came out (game scale /
// DPI scale) times its rectangle (a player's Creative menu at a high Windows scale). Now a panel fills its rectangle with the
// switch on or off at Windows 100, 150 and 200 % (1080p and 2160p), what the window holds (a button, a panel in design units) is at the
// window's one scale, and with the switch on (the default) nothing changes: the scale is the game's, bit for bit.
template <class Req>
void chrome_scale_check(Req&& req) {
    const KilnUiWidgetsApi* w = W();
    const KilnUiTokens t = tokens();
    KilnUiChromeWindow cw{};
    cw.size = sizeof cw;
    cw.flags = KILN_UI_CHROME_TITLE_ROW | KILN_UI_CHROME_CLOSE | KILN_UI_CHROME_NO_MOTION | KILN_UI_CHROME_SILENT;
    cw.caption = ks("Creative");
    cw.window_flags = ImGuiWindowFlags_NoSavedSettings;
    const float slot_w = 870, slot_h = 520;  // the page's rectangle for its book panel, pixels (the screenshot's slot)
    struct Got {
        float here = 0, inside = 0, outside = 0, game = 0;  // scale_here; theme_unit_pixels in and out of the window; the game's
        ImVec2 book, design;                                 // the book panel (rect / scale_here); a 300 x 100-unit panel
        float button_h = 0;                                  // a button's height in the window
        float text_h = 0, game_text_h = 0, child_scale = 0, popup_scale = 0;
    };
    // 1080p: the game's scale (1) at or under the display's; 2160p: the game's (2) over Windows 100 and 150 %
    for (const int height : {1080, 2160}) {
        set_size(height * 16 / 9, height, 1);
        std::vector<std::pair<float, Got>> on, off;
        for (const float dpi : {1.0f, 1.5f, 2.0f})
            for (const int match : {1, 0}) {
                KilnUiChromeOptions o{};
                o.size = sizeof o;
                o.match_game_scale = static_cast<uint32_t>(match);
                req(C()->set_options(&o) == KILN_OK, "chrome set_options: the scale switch");
                kui::style_apply_base(dpi);  // ui.cpp's apply_style at the display's scale (Kiln's Size 100 %)
                Got g;
                for (int f = 0; f < 3; ++f)  // the game look built again at the switch (style_frame_begin), then drawn
                    frame([&] {
                        kui::style_push(KILN_UI_STYLE_GAME);  // UiEngine.DrawWindow: the window's look, then the chrome
                        ImGui::SetNextWindowPos(ImVec2(20, 20));
                        ImGui::SetNextWindowSize(ImVec2(1880, 1040));
                        if (C()->begin(ks("Creative###scale.check"), &cw) & KILN_UI_CHROME_VISIBLE) {
                            g.here = C()->scale_here();
                            g.inside = kui::theme_unit_pixels();
                            g.game = kui::theme_game_unit_pixels();
                            T()->text_size(KILN_TEXT_STYLE_UI_BODY, ks("Scale"), 24, nullptr, &g.text_h);
                            ImGui::BeginChild("scale.child", ImVec2(1, 1));
                            g.child_scale = kui::theme_unit_pixels();
                            ImGui::EndChild();
                            ImGui::OpenPopup("scale.popup");
                            if (ImGui::BeginPopup("scale.popup")) {
                                g.popup_scale = kui::theme_unit_pixels();
                                ImGui::CloseCurrentPopup();
                                ImGui::EndPopup();
                            }
                            const ImVec2 o0 = ImGui::GetCursorScreenPos();
                            if (w->panel_begin(ks("book"), KILN_UI_PANEL_BOOK, slot_w / g.here, slot_h / g.here)) {
                                g.book = ImGui::GetCurrentWindow()->Size;
                                w->place(o0.x + 40, o0.y + 40, o0.x + 200, o0.y + 40 + 49 * g.here);  // placed: the page's pixels
                                w->button(ks("placed"), ks("Take"), KILN_UI_BUTTON_PRIMARY, 0, 0, KilnStr{});
                                w->panel_end();
                            }
                            ImGui::SetCursorScreenPos(ImVec2(o0.x + 900, o0.y));
                            if (w->panel_begin(ks("design"), KILN_UI_PANEL_PLAIN, 300, 100)) {
                                g.design = ImGui::GetCurrentWindow()->Size;
                                w->panel_end();
                            }
                            ImGui::SetCursorScreenPos(ImVec2(o0.x + 900, o0.y + 300));
                            w->button(ks("b"), ks("Turn off"), KILN_UI_BUTTON_SECONDARY, 0, 0, KilnStr{});
                            KilnUiWidgetState st{};
                            st.size = sizeof st;
                            if (w->state(&st) == KILN_OK) g.button_h = st.y1 - st.y0;
                        }
                        C()->end();
                        kui::style_pop();
                        g.outside = kui::theme_unit_pixels();
                        T()->text_size(KILN_TEXT_STYLE_UI_BODY, ks("Scale"), 24, nullptr, &g.game_text_h);
                    });
                (match ? on : off).push_back({dpi, g});
                char what[260];
                std::snprintf(what, sizeof what, "%dp, Windows %.0f %%, Match %s: the book panel fills the page's %.0f x %.0f px rectangle "
                              "(%.1f x %.1f; Ui.Scale %.2f, the game's %.2f)", height, dpi * 100, match ? "on" : "off", slot_w, slot_h, g.book.x,
                              g.book.y, g.here, g.game);
                req(std::fabs(g.book.x - slot_w) <= 1 && std::fabs(g.book.y - slot_h) <= 1, what);
                const float s = match ? g.game : dpi;  // the window's scale: the game's, or the DPI rule
                std::snprintf(what, sizeof what, "%dp, Windows %.0f %%, Match %s: the window draws at its scale %.2f (widgets %.4f, a 300 x 100-unit "
                              "panel %.0f x %.0f, a button %.1f px tall)", height, dpi * 100, match ? "on" : "off", s, g.inside, g.design.x,
                              g.design.y, g.button_h);
                req(g.here == s && g.inside == s && std::fabs(g.design.x - std::trunc(300 * s)) <= 1 && std::fabs(g.design.y - std::trunc(100 * s)) <= 1 &&
                        std::fabs(g.button_h - std::round(t.metrics[KILN_UI_METRIC_BUTTON_HEIGHT] * s)) <= 1,
                    what);
                std::snprintf(what, sizeof what, "%dp, Windows %.0f %%, Match %s: outside the window the game's scale (%.4f)", height, dpi * 100,
                              match ? "on" : "off", g.outside);
                req(g.outside == g.game, what);
                req(g.text_h > 0 && std::fabs(g.text_h * g.game - g.game_text_h * s) < 0.01f,
                    "chrome scale: UI styled-text measurement follows the same scale as the widgets");
                req(g.child_scale == s && g.popup_scale == s,
                    "chrome scale: child windows and popups inherit their chrome window's widget/text scale");
                if (match) {
                    std::snprintf(what, sizeof what, "%dp, Windows %.0f %%, Match on (the default): the window's scale is the game's bit for bit", height,
                                  dpi * 100);
                    req(g.inside == g.game && g.here == g.game, what);
                }
            }
        for (size_t i = 0; i < on.size() && i < off.size(); ++i) {
            char what[200];
            std::snprintf(what, sizeof what, "%dp, Windows %.0f %%: the book panel is the same size with Match on and off (%.0f x %.0f, %.0f x %.0f)",
                          height, on[i].first * 100, on[i].second.book.x, on[i].second.book.y, off[i].second.book.x, off[i].second.book.y);
            req(on[i].second.book.x == off[i].second.book.x && on[i].second.book.y == off[i].second.book.y, what);
        }
    }
    KilnUiChromeOptions o{};
    o.size = sizeof o;
    o.match_game_scale = 1;
    C()->set_options(&o);
    kui::style_apply_base(g_player_scale);
    for (int f = 0; f < 2; ++f) frame([] {});
}
