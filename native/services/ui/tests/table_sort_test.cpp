// SPDX-License-Identifier: MIT
// kiln.ui's table_sort_specs slot (draw_slots.h; Kiln.Ui's ui.TableSort()) on a headless Dear ImGui context under
// ASan/UBSan, with real sortable tables and a real mouse clicking their headers. Played: nothing outside a frame callback,
// without a current table, on a table that is not sortable, or with a too small or missing out; the table's first sort
// (Dear ImGui sorts by the first sortable column, ascending, from the first frame; no click needed) and every read in that
// frame saying changed, the next frame none; a header click (ascending, then descending) and a click on a column that does
// not sort; a frame the mod does not read (the change is answered at its next read, also for the table's first sort); a
// table not drawn for a while; a table whose end the draw scope's recovery made (no EndTable from the mod: nothing repeats);
// nested sortable tables (a click in the inner one is the inner one's alone); two tables drawn with the same id in one
// frame (Dear ImGui's instances of one table: one sort, and each instance answers a change once, also one made in the
// other instance after it drew); the same sort again (two clicks the mod did not read, a table Dear ImGui compacted while
// it was not drawn) is no change; a sort on a column that stopped sorting goes to the first column that sorts; the player's
// sort comes back from imgui.ini; what Kiln keeps does not grow with the frames; and the table's append-only layout.
#include "../draw_slots.h"
#include <cmath>
#include <cstdio>
#include <cstring>
#include <string>

namespace kui {
bool drawing = false;
bool in_frame() { return drawing; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

static_assert(offsetof(KilnUiApi, mod_keys_blocked) == 1136 && offsetof(KilnUiApi, table_sort_specs) == 1144 &&
              sizeof(KilnUiApi) == 1152);
static_assert(sizeof(KilnUiTableSort) == 16 && offsetof(KilnUiTableSort, column) == 4 &&
              offsetof(KilnUiTableSort, direction) == 8 && offsetof(KilnUiTableSort, changed) == 12);
static_assert(static_cast<int>(KILN_UI_SORT_ASCENDING) == ImGuiSortDirection_Ascending &&
              static_cast<int>(KILN_UI_SORT_DESCENDING) == ImGuiSortDirection_Descending);

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static void move(float x, float y) { ImGui::GetIO().AddMousePosEvent(x, y); }
static void button(bool down) { ImGui::GetIO().AddMouseButtonEvent(0, down); }

// One read as Kiln.Ui's TableSort() makes it: ok false = null.
struct Read {
    bool ok = false;
    uint32_t column = 99, direction = 99, changed = 99;
};
static Read read() {
    KilnUiTableSort s{};
    s.size = sizeof s;
    Read r;
    r.ok = kui_draw::t_table_sort_specs(&s);
    if (r.ok) r.column = s.column, r.direction = s.direction, r.changed = s.changed;
    return r;
}
static bool is(const Read& r, uint32_t column, uint32_t direction, uint32_t changed) {
    return r.ok && r.column == column && r.direction == direction && r.changed == changed;
}

// The page: a window at (0, 0), 900 x 600. The tables are drawn one under the other, each with the header centres recorded
// for the clicks: "cats" (Name, Cost, Actions; Actions does not sort), "plain" (not sortable), "outer" with "inner" in its
// first cell, and "twin" drawn twice (two instances of one table).
struct Setup {
    bool cats = true, read_cats = true, twice = true;  // draw cats; read its sort; read it twice
    bool cats_unended = false;                          // leave cats open: the draw scope's recovery ends it
    bool nested = false, twins = false;
    bool name_sorts = true, cost_sorts = true;  // cats: Sortable = false on Name or Cost
};
struct Seen {
    Read cats[2], plain, outer, inner, twin[2], no_table;
};
struct Centre {
    float x = 0, y = 0;
};
static Centre g_cats[3], g_inner[2], g_twin1[2];

static void headers(Centre* at, int n) {
    // the header row is the table's first row: the centres of its cells, for a click there
    ImGuiTable* t = ImGui::GetCurrentTable();
    const float y = t->RowPosY1 + (t->RowPosY2 - t->RowPosY1) / 2;
    for (int c = 0; c < n; ++c) at[c] = Centre{(t->Columns[c].MinX + t->Columns[c].MaxX) / 2, y};
}

static Seen frame(const Setup& cfg) {
    Seen s;
    ImGui::GetIO().DeltaTime = 1.0f / 60;
    ImGui::NewFrame();
    kui::drawing = true;
    ImGui::SetNextWindowPos(ImVec2(0, 0), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(900, 600), ImGuiCond_Always);
    ImGui::Begin("Page###kiln.sort.page", nullptr,
                 ImGuiWindowFlags_NoSavedSettings | ImGuiWindowFlags_NoTitleBar | ImGuiWindowFlags_NoResize |
                     ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoScrollbar | ImGuiWindowFlags_NoCollapse);
    s.no_table = read();  // inside the frame, no table begun
    ImGuiErrorRecoveryState at_begin;
    ImGui::ErrorRecoveryStoreState(&at_begin);
    if (cfg.cats && ImGui::BeginTable("cats", 3, ImGuiTableFlags_Sortable | ImGuiTableFlags_Resizable)) {
        const auto sorts = [](bool yes) { return yes ? ImGuiTableColumnFlags_None : ImGuiTableColumnFlags_NoSort; };
        ImGui::TableSetupColumn("Name", ImGuiTableColumnFlags_WidthStretch | sorts(cfg.name_sorts));
        ImGui::TableSetupColumn("Cost", ImGuiTableColumnFlags_WidthStretch | sorts(cfg.cost_sorts));
        ImGui::TableSetupColumn("Actions", ImGuiTableColumnFlags_WidthFixed | ImGuiTableColumnFlags_NoSort, 120);
        ImGui::TableHeadersRow();
        headers(g_cats, 3);
        if (cfg.read_cats) s.cats[0] = read();
        ImGui::TableNextRow();
        ImGui::TableNextColumn();
        ImGui::Text("Ash");
        if (cfg.read_cats && cfg.twice) s.cats[1] = read();  // a second place reading the same table, rows later
        if (!cfg.cats_unended) ImGui::EndTable();
    }
    if (cfg.cats_unended) ImGui::ErrorRecoveryTryToRecoverState(&at_begin);  // what Kiln's draw scope does after a throw
    if (ImGui::BeginTable("plain", 2, ImGuiTableFlags_Resizable)) {
        ImGui::TableSetupColumn("A");
        ImGui::TableSetupColumn("B");
        ImGui::TableHeadersRow();
        s.plain = read();
        ImGui::EndTable();
    }
    if (cfg.nested && ImGui::BeginTable("outer", 2, ImGuiTableFlags_Sortable)) {
        ImGui::TableSetupColumn("Group");
        ImGui::TableSetupColumn("Count");
        ImGui::TableHeadersRow();
        s.outer = read();
        ImGui::TableNextRow();
        ImGui::TableNextColumn();
        if (ImGui::BeginTable("inner", 2, ImGuiTableFlags_Sortable, ImVec2(400, 0))) {
            ImGui::TableSetupColumn("Kind");
            ImGui::TableSetupColumn("Size");
            ImGui::TableHeadersRow();
            headers(g_inner, 2);
            s.inner = read();
            ImGui::EndTable();
        }
        ImGui::EndTable();
    }
    if (cfg.twins)
        for (int i = 0; i < 2; ++i) {
            ImGui::PushID(0);  // the same id stack both times: one table, instance 0 and instance 1
            if (ImGui::BeginTable("twin", 2, ImGuiTableFlags_Sortable)) {
                ImGui::TableSetupColumn("Left");
                ImGui::TableSetupColumn("Right");
                ImGui::TableHeadersRow();
                if (i == 1) headers(g_twin1, 2);
                s.twin[i] = read();
                ImGui::EndTable();
            }
            ImGui::PopID();
        }
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
    return s;
}

// A click at (x, y): the pointer there for a frame, the press, then the release (Dear ImGui sorts at the release).
static Seen click(Centre at, const Setup& cfg = {}) {
    move(at.x, at.y);
    frame(cfg);
    button(true);
    frame(cfg);
    button(false);
    Seen s = frame(cfg);
    move(-FLT_MAX, -FLT_MAX);
    return s;
}

// A sortable table in a window whose settings Dear ImGui saves, as a mod's UiWindow (all but FullScreen): "Left" and
// "Right" (right_sorts false: Sortable = false on it); at: the header centres.
static Read saved_frame(bool right_sorts, Centre* at = nullptr) {
    Read r;
    ImGui::GetIO().DeltaTime = 1.0f / 60;
    ImGui::NewFrame();
    kui::drawing = true;
    ImGui::SetNextWindowPos(ImVec2(0, 0), ImGuiCond_Always);
    ImGui::SetNextWindowSize(ImVec2(600, 400), ImGuiCond_Always);
    ImGui::Begin("Saved###kiln.sort.saved", nullptr, ImGuiWindowFlags_NoTitleBar);
    if (ImGui::BeginTable("kept", 2, ImGuiTableFlags_Sortable)) {
        ImGui::TableSetupColumn("Left");
        ImGui::TableSetupColumn("Right", right_sorts ? ImGuiTableColumnFlags_None : ImGuiTableColumnFlags_NoSort);
        ImGui::TableHeadersRow();
        if (at) headers(at, 2);
        r = read();
        ImGui::EndTable();
    }
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
    return r;
}

static void new_context() {
    if (ImGui::GetCurrentContext()) ImGui::DestroyContext();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(1280, 720);
    io.ConfigErrorRecoveryEnableAssert = false;  // as Kiln has it (imgui_errors.h): the unended table is a log line
    io.ConfigErrorRecoveryEnableDebugLog = true;
    io.ConfigErrorRecoveryEnableTooltip = false;
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);
    move(-FLT_MAX, -FLT_MAX);
}

int main() {
    // ---- before any ImGui context, and outside a frame callback: false, and never into ImGui ----
    KilnUiTableSort out{};
    out.size = sizeof out;
    CHECK(!kui_draw::t_table_sort_specs(&out));
    CHECK(!kui_draw::t_table_sort_specs(nullptr));

    new_context();

    // ---- the first frame: Dear ImGui's first sort (the first sortable column, ascending) with no click, and every read
    // in that frame says changed (a read has no side effect another read sees); no table, or not sortable: false ----
    Seen s = frame({});
    CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 1));
    CHECK(is(s.cats[1], 0, KILN_UI_SORT_ASCENDING, 1));
    CHECK(!s.no_table.ok);
    CHECK(!s.plain.ok);
    CHECK(!kui_draw::t_table_sort_specs(&out));  // between frames
    // ---- the next frame: the same sort, unchanged, in both reads ----
    s = frame({});
    CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 0));
    CHECK(is(s.cats[1], 0, KILN_UI_SORT_ASCENDING, 0));

    // ---- out missing or too small: false inside a table too, and the table's state untouched ----
    {
        ImGui::NewFrame();
        kui::drawing = true;
        ImGui::Begin("Page###kiln.sort.page");
        CHECK(ImGui::BeginTable("cats", 3, ImGuiTableFlags_Sortable | ImGuiTableFlags_Resizable));
        ImGui::TableSetupColumn("Name", ImGuiTableColumnFlags_WidthStretch);
        ImGui::TableSetupColumn("Cost", ImGuiTableColumnFlags_WidthStretch);
        ImGui::TableSetupColumn("Actions", ImGuiTableColumnFlags_WidthFixed | ImGuiTableColumnFlags_NoSort, 120);
        ImGui::TableHeadersRow();
        KilnUiTableSort small{};
        small.size = sizeof small - 1;
        CHECK(!kui_draw::t_table_sort_specs(&small) && small.column == 0 && small.changed == 0);
        CHECK(!kui_draw::t_table_sort_specs(nullptr));
        ImGui::EndTable();
        ImGui::End();
        kui::drawing = false;
        ImGui::Render();
    }

    // ---- a click on Cost: ascending, changed in every read of the click's frame, then not ----
    s = click(g_cats[1]);
    CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 1));
    CHECK(is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 1));
    s = frame({});
    CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0) && is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 0));
    // ---- Cost again: descending ----
    s = click(g_cats[1]);
    CHECK(is(s.cats[0], 1, KILN_UI_SORT_DESCENDING, 1) && is(s.cats[1], 1, KILN_UI_SORT_DESCENDING, 1));
    // ---- Actions does not sort: a click there changes nothing ----
    s = click(g_cats[2]);
    CHECK(is(s.cats[0], 1, KILN_UI_SORT_DESCENDING, 0) && is(s.cats[1], 1, KILN_UI_SORT_DESCENDING, 0));

    // ---- a click in a frame the mod does not read: Dear ImGui still sorts (its arrows), and the mod's next read says
    // changed once (not lost) ----
    {
        Setup quiet;
        quiet.read_cats = false;
        click(g_cats[0], quiet);
        s = frame({});
        CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 1) && is(s.cats[1], 0, KILN_UI_SORT_ASCENDING, 1));
        s = frame({});
        CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- not drawn for a while (a closed or collapsed window, BeginTable false): nothing changes meanwhile ----
    {
        Setup gone;
        gone.cats = false;
        frame(gone);
        frame(gone);
        s = frame({});
        CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 0) && is(s.cats[1], 0, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- the mod's drawing throws after the read: the draw scope's recovery ends the table, not the mod's EndTable. The
    // change was answered in its frame and is not answered again ----
    {
        Setup throws;
        throws.cats_unended = true;
        throws.twice = false;
        s = click(g_cats[1], throws);
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 1));
        s = frame({});
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0) && is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- nested sortable tables: each has its own first sort, and a click in the inner one is the inner one's alone ----
    {
        Setup nest;
        nest.nested = true;
        s = frame(nest);
        CHECK(is(s.outer, 0, KILN_UI_SORT_ASCENDING, 1) && is(s.inner, 0, KILN_UI_SORT_ASCENDING, 1));
        s = frame(nest);
        CHECK(is(s.outer, 0, KILN_UI_SORT_ASCENDING, 0) && is(s.inner, 0, KILN_UI_SORT_ASCENDING, 0));
        s = click(g_inner[1], nest);
        CHECK(is(s.inner, 1, KILN_UI_SORT_ASCENDING, 1));
        CHECK(is(s.outer, 0, KILN_UI_SORT_ASCENDING, 0));
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0));  // and the other tables keep theirs
        s = frame(nest);
        CHECK(is(s.inner, 1, KILN_UI_SORT_ASCENDING, 0) && is(s.outer, 0, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- a table whose first frame the mod does not read: its first sort is answered at the first read. "twin" is drawn
    // for the first time (both instances) with no read ----
    {
        ImGui::NewFrame();
        kui::drawing = true;
        ImGui::Begin("Page###kiln.sort.page");
        for (int i = 0; i < 2; ++i) {
            ImGui::PushID(0);
            if (ImGui::BeginTable("twin", 2, ImGuiTableFlags_Sortable)) {
                ImGui::TableSetupColumn("Left");
                ImGui::TableSetupColumn("Right");
                ImGui::TableHeadersRow();
                ImGui::EndTable();
            }
            ImGui::PopID();
        }
        ImGui::End();
        kui::drawing = false;
        ImGui::Render();
        Setup twins;
        twins.twins = true;
        s = frame(twins);
        CHECK(is(s.twin[0], 0, KILN_UI_SORT_ASCENDING, 1) && is(s.twin[1], 0, KILN_UI_SORT_ASCENDING, 1));
        s = frame(twins);
        CHECK(is(s.twin[0], 0, KILN_UI_SORT_ASCENDING, 0) && is(s.twin[1], 0, KILN_UI_SORT_ASCENDING, 0));

        // ---- two tables with one id in one frame (two instances of one table): one sort. A click in the second one's
        // header comes after the first one drew: the second answers it in the click's frame, the first in the next frame,
        // each once ----
        s = click(g_twin1[1], twins);
        CHECK(is(s.twin[0], 0, KILN_UI_SORT_ASCENDING, 0));  // drawn before the click, this frame
        CHECK(is(s.twin[1], 1, KILN_UI_SORT_ASCENDING, 1));
        s = frame(twins);
        CHECK(is(s.twin[0], 1, KILN_UI_SORT_ASCENDING, 1));
        CHECK(is(s.twin[1], 1, KILN_UI_SORT_ASCENDING, 0));
        s = frame(twins);
        CHECK(is(s.twin[0], 1, KILN_UI_SORT_ASCENDING, 0) && is(s.twin[1], 1, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- the same sort again is no change: the player turns the direction and back while the mod does not read ----
    {
        Setup quiet;
        quiet.read_cats = false;
        s = frame({});
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0));
        click(g_cats[1], quiet);  // descending
        click(g_cats[1], quiet);  // ascending again
        s = frame({});
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0) && is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- nor is a table Dear ImGui compacted while it was not drawn (ConfigMemoryCompactTimer: a minute in Kiln), which
    // marks its sort dirty again ----
    {
        Setup gone;
        gone.cats = false;
        const float timer = ImGui::GetIO().ConfigMemoryCompactTimer;
        ImGui::GetIO().ConfigMemoryCompactTimer = 0.05f;
        for (int i = 0; i < 10; ++i) frame(gone);
        ImGui::GetIO().ConfigMemoryCompactTimer = timer;
        s = frame({});
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 0) && is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 0));
    }

    // ---- the sorted column stops sorting (Sortable = false from now on): the table goes to its first sort, never the
    // column the player cannot sort by; with no column left, no sort; and it sorts again when a column does ----
    {
        Setup no_cost;
        no_cost.cost_sorts = false;
        s = frame(no_cost);
        CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 1) && is(s.cats[1], 0, KILN_UI_SORT_ASCENDING, 1));
        s = frame(no_cost);
        CHECK(is(s.cats[0], 0, KILN_UI_SORT_ASCENDING, 0));
        Setup none = no_cost;
        none.name_sorts = false;
        s = frame(none);
        CHECK(!s.cats[0].ok && !s.cats[1].ok);
        s = frame(none);
        CHECK(!s.cats[0].ok && !s.cats[1].ok);
        Setup no_name;
        no_name.name_sorts = false;
        s = frame(no_name);
        CHECK(is(s.cats[0], 1, KILN_UI_SORT_ASCENDING, 1) && is(s.cats[1], 1, KILN_UI_SORT_ASCENDING, 1));
    }

    // ---- what Kiln keeps is one entry for each table instance read, and none more for the frames ----
    {
        Setup all;
        all.nested = all.twins = true;
        frame(all);
        const size_t kept = kui_draw::sort_reads().size();
        CHECK(kept == 5);  // cats, outer, inner, twin and its second instance; plain (not sortable) has none
        for (int i = 0; i < 100; ++i) frame(all);
        CHECK(kui_draw::sort_reads().size() == kept);
    }

    // ---- the player's sort is kept in imgui.ini (a mod's UiWindow, all but FullScreen): the next game start's first frame
    // has it, and says changed; a saved sort on a column that no longer sorts goes to the first sort ----
    {
        new_context();
        Centre at[2];
        CHECK(is(saved_frame(true, at), 0, KILN_UI_SORT_ASCENDING, 1));
        move(at[1].x, at[1].y);
        saved_frame(true);
        button(true);
        saved_frame(true);
        button(false);
        CHECK(is(saved_frame(true), 1, KILN_UI_SORT_ASCENDING, 1));
        size_t n = 0;
        const char* text = ImGui::SaveIniSettingsToMemory(&n);
        const std::string ini(text, n);
        for (const bool right_sorts : {true, false}) {
            new_context();
            kui_draw::sort_reads().clear();  // another game start: Kiln has answered nothing yet
            ImGui::LoadIniSettingsFromMemory(ini.data(), ini.size());
            const uint32_t column = right_sorts ? 1 : 0;
            CHECK(is(saved_frame(right_sorts), column, KILN_UI_SORT_ASCENDING, 1));
            CHECK(is(saved_frame(right_sorts), column, KILN_UI_SORT_ASCENDING, 0));
        }
    }

    ImGui::DestroyContext();
    std::printf("table_sort: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail == 0 ? 0 : 1;
}
