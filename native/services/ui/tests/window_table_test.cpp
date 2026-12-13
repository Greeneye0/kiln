// SPDX-License-Identifier: MIT
// Table columns for Kiln.Ui's UiDraw.BeginTable(id, showHeaders, UiTableColumn[]) (0.2.0-dev.33, GitHub issue 276) on a
// headless Dear ImGui context under ASan/UBSan: the ImGuiTableColumnFlags values Kiln.Ui passes straight through
// table_setup_column (UiTable.cs) are the ones this ImGui build has; a fixed column keeps the pixel width it was given and
// stretch columns share by weight; kiln.ui.blocks' table_header_label (draw_slots_blocks.inl) places a header label at the
// left, centre or right of its cell, cuts it with an ellipsis at the cell's edge, never draws the "##" part, feeds the
// column's fit-to-contents width, shows a cut label in full under the pointer, and draws nothing outside a frame, a table,
// the header row or the table's columns.
#include "../draw_slots.h"
#include <cmath>
#include <cstdio>
#include <cstring>
#include <functional>

namespace kui {
bool drawing = false;
bool in_frame() { return drawing; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

// UiTable.cs: ColumnWidthStretch, ColumnWidthFixed, ColumnNoResize, ColumnNoHeaderLabel and TableFlags
static_assert(ImGuiTableColumnFlags_WidthStretch == (1 << 3) && ImGuiTableColumnFlags_WidthFixed == (1 << 4) &&
              ImGuiTableColumnFlags_NoResize == (1 << 5) && ImGuiTableColumnFlags_NoHeaderLabel == (1 << 12));
static_assert(ImGuiTableFlags_Resizable == 1 && ImGuiTableFlags_RowBg == (1 << 6) && ImGuiTableFlags_BordersInnerH == (1 << 7));
static_assert(offsetof(KilnUiBlocksApi, table_header_label) == 48 && sizeof(KilnUiBlocksApi) == 56);

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)
#define NEAR(a, b, tol) CHECK(std::fabs((a) - (b)) <= (tol))

static KilnStr S(const char* s) { return KilnStr{s, std::strlen(s)}; }
static constexpr uint32_t kTable = ImGuiTableFlags_Resizable | ImGuiTableFlags_RowBg | ImGuiTableFlags_BordersInnerH;
static constexpr uint32_t kFixed = ImGuiTableColumnFlags_WidthFixed, kStretch = ImGuiTableColumnFlags_WidthStretch,
                          kNoLabel = ImGuiTableColumnFlags_NoHeaderLabel;

static void new_context() {
    if (ImGui::GetCurrentContext()) ImGui::DestroyContext();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.DisplaySize = ImVec2(800, 600);
    unsigned char* pixels = nullptr;
    int fw = 0, fh = 0;
    io.Fonts->AddFontDefault();
    io.Fonts->GetTexDataAsRGBA32(&pixels, &fw, &fh);
}

// One frame with a 600x400 window at the screen's top left; body runs inside it.
static void frame(const std::function<void()>& body) {
    ImGui::GetIO().DeltaTime = 1.0f / 60;
    ImGui::NewFrame();
    kui::drawing = true;
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(600, 400));
    ImGui::Begin("tables", nullptr, ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoSavedSettings);
    body();
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
}

// The glyph quads one call drew into the current window's draw list (channels share its vertex buffer).
struct Drawn {
    int vertices = 0;
    float min_x = 1e9f, max_x = -1e9f, min_y = 1e9f;
};
static Drawn drawn_by(const std::function<void()>& call) {
    ImDrawList* dl = ImGui::GetWindowDrawList();
    const int before = dl->VtxBuffer.Size;
    call();
    Drawn d;
    d.vertices = dl->VtxBuffer.Size - before;
    for (int i = before; i < dl->VtxBuffer.Size; ++i) {
        d.min_x = std::min(d.min_x, dl->VtxBuffer[i].pos.x);
        d.max_x = std::max(d.max_x, dl->VtxBuffer[i].pos.x);
        d.min_y = std::min(d.min_y, dl->VtxBuffer[i].pos.y);
    }
    return d;
}

// The three-column table UiDraw.BeginTable sets up for: a left label (ImGui's own), then two fixed 120 px columns
// whose labels Kiln draws (NoHeaderLabel). body runs right after the header row.
static void header_table(const char* id, const std::function<void(ImGuiTable*)>& body, float narrow = 120.0f) {
    CHECK(kui_draw::t_begin_table(S(id), 3, kTable));
    kui_draw::t_table_setup_column(S("Name"), kStretch, 0);
    kui_draw::t_table_setup_column(S("Count"), kFixed | kNoLabel, 120);
    kui_draw::t_table_setup_column(S("Mid"), kFixed | kNoLabel, narrow);
    kui_draw::t_table_headers_row();
    body(ImGui::GetCurrentTable());
    ImGui::EndTable();
}

int main() {
    // ---- outside a frame (and before any ImGui context): nothing ----
    CHECK(!kui_draw::t_table_header_label(0, S("Count"), 1.0f));

    new_context();

    // ---- fixed columns keep their pixel width; stretch columns share what is left by weight ----
    float fixed = 0, w1 = 0, w3 = 0;
    for (int i = 0; i < 3; ++i)
        frame([&] {
            CHECK(kui_draw::t_begin_table(S("widths"), 3, kTable));
            kui_draw::t_table_setup_column(S("Fixed"), kFixed | ImGuiTableColumnFlags_NoResize, 120);
            kui_draw::t_table_setup_column(S("One"), kStretch, 1);
            kui_draw::t_table_setup_column(S("Three"), kStretch, 3);
            kui_draw::t_table_headers_row();
            ImGuiTable* t = ImGui::GetCurrentTable();
            fixed = t->Columns[0].WidthGiven;
            w1 = t->Columns[1].WidthGiven;
            w3 = t->Columns[2].WidthGiven;
            CHECK((t->Columns[0].Flags & ImGuiTableColumnFlags_NoResize) != 0);
            ImGui::EndTable();
        });
    NEAR(fixed, 120.0f, 0.01f);
    CHECK(w1 > 0 && std::fabs(w3 / w1 - 3.0f) < 0.05f);

    // ---- outside a table, or a table's body row: false, nothing drawn ----
    frame([&] {
        Drawn d = drawn_by([&] { CHECK(!kui_draw::t_table_header_label(0, S("Count"), 1.0f)); });
        CHECK(d.vertices == 0);
        CHECK(kui_draw::t_begin_table(S("body"), 2, kTable));
        kui_draw::t_table_setup_column(S("A"), kStretch, 0);
        kui_draw::t_table_setup_column(S("B"), kStretch | kNoLabel, 0);
        kui_draw::t_table_next_row();  // a body row, no header row
        d = drawn_by([&] { CHECK(!kui_draw::t_table_header_label(1, S("B"), 1.0f)); });
        CHECK(d.vertices == 0);
        ImGui::EndTable();
    });

    // ---- left, centre and right in the cell; columns out of range ----
    for (int i = 0; i < 2; ++i)  // the second frame has the laid-out widths
        frame([&] {
            header_table("align", [&](ImGuiTable* t) {
                const ImGuiTableColumn& c = t->Columns[1];
                const float avail = c.WorkMaxX - c.WorkMinX;
                const float w = ImGui::CalcTextSize("Count").x;
                CHECK(avail > w);
                const Drawn left = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), 0.0f)); });
                const Drawn right = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), 1.0f)); });
                const Drawn centre = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), 0.5f)); });
                CHECK(left.vertices == 5 * 4 && right.vertices == left.vertices && centre.vertices == left.vertices);
                NEAR(left.min_x, c.WorkMinX, 2.0f);              // where ImGui's own header label starts
                NEAR(right.min_x - left.min_x, avail - w, 1.0f);  // the label's right edge on the cell's right edge
                NEAR(centre.min_x - left.min_x, (avail - w) * 0.5f, 1.0f);
                CHECK(right.max_x <= c.WorkMaxX + 0.5f);
                NEAR(left.min_y, right.min_y, 0.01f);  // the same line
                // align outside 0..1 is clamped; not a number is the left
                const Drawn far = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), 7.0f)); });
                NEAR(far.min_x, right.min_x, 0.01f);
                const Drawn nan = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), std::nanf(""))); });
                NEAR(nan.min_x, left.min_x, 0.01f);
                const Drawn neg = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), -3.0f)); });
                NEAR(neg.min_x, left.min_x, 0.01f);
                // the part after "##" is never drawn (a column's ID part, as in ImGui's own labels)
                const Drawn hashed = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count##stock"), 1.0f)); });
                CHECK(hashed.vertices == right.vertices);
                NEAR(hashed.min_x, right.min_x, 0.01f);
                // another column of the same row, then back: each label in its own cell
                const Drawn mid = drawn_by([&] { CHECK(kui_draw::t_table_header_label(2, S("Mid"), 1.0f)); });
                CHECK(mid.min_x >= t->Columns[2].WorkMinX - 0.5f && mid.max_x <= t->Columns[2].WorkMaxX + 0.5f);
                const Drawn again = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("Count"), 1.0f)); });
                NEAR(again.min_x, right.min_x, 0.01f);
                // no such column: false, nothing drawn
                Drawn none = drawn_by([&] { CHECK(!kui_draw::t_table_header_label(-1, S("Count"), 1.0f)); });
                CHECK(none.vertices == 0);
                none = drawn_by([&] { CHECK(!kui_draw::t_table_header_label(3, S("Count"), 1.0f)); });
                CHECK(none.vertices == 0);
                // an empty label draws nothing and is no error
                none = drawn_by([&] { CHECK(kui_draw::t_table_header_label(2, KilnStr{nullptr, 0}, 1.0f)); });
                CHECK(none.vertices == 0);
                // the body rows after it are ordinary rows again
                kui_draw::t_table_next_row();
                none = drawn_by([&] { CHECK(!kui_draw::t_table_header_label(1, S("Count"), 1.0f)); });
                CHECK(none.vertices == 0);
            });
        });

    // With only the middle column aligned, NextColumn must wrap to body row zero just as it does after TableHeadersRow.
    frame([&] {
        CHECK(kui_draw::t_begin_table(S("mixed-header"), 3, kTable));
        kui_draw::t_table_setup_column(S("Name"), kStretch, 0);
        kui_draw::t_table_setup_column(S("État ✓"), kFixed | kNoLabel, 30);
        kui_draw::t_table_setup_column(S("Last"), kStretch, 0);
        kui_draw::t_table_headers_row();
        ImGuiTable* t = ImGui::GetCurrentTable();
        CHECK(t->CurrentColumn == 2);
        const Drawn cut = drawn_by([&] { CHECK(kui_draw::t_table_header_label(1, S("État ✓"), 1.0f)); });
        CHECK(cut.vertices > 0 && cut.max_x <= ImGui::TableGetCellBgRect(t, 1).Max.x + 0.5f);
        CHECK(t->CurrentColumn == 2);
        CHECK(kui_draw::t_table_next_column());
        CHECK(t->CurrentColumn == 0 && (t->RowFlags & ImGuiTableRowFlags_Headers) == 0);
        ImGui::EndTable();
    });

    // NoHeaderLabel omits this name from ImGui's header height calculation.
    frame([&] {
        header_table("multi-line", [&](ImGuiTable* t) {
            const char* lines = "First\nSecond";
            const float bottom = t->RowPosY1 + t->RowCellPaddingY + ImGui::CalcTextSize(lines).y;
            CHECK(kui_draw::t_table_header_label(1, S(lines), 0.5f));
            kui_draw::t_table_next_row();
            CHECK(t->RowPosY1 >= bottom);
        });
    });

    // ---- a label wider than its cell: cut with an ellipsis at the cell's edge, from the cell's left ----
    const char* long_label = "AVeryLongHeaderLabel";
    for (int i = 0; i < 2; ++i)
        frame([&] {
            header_table("narrow", [&](ImGuiTable* t) {
                const ImGuiTableColumn& c = t->Columns[2];
                const float edge = ImGui::TableGetCellBgRect(t, 2).Max.x;
                const Drawn cut = drawn_by([&] { CHECK(kui_draw::t_table_header_label(2, S(long_label), 1.0f)); });
                CHECK(cut.vertices > 0 && cut.vertices < static_cast<int>(std::strlen(long_label)) * 4);
                CHECK(cut.max_x <= edge + 0.5f);
                NEAR(cut.min_x, c.WorkMinX, 2.0f);
            }, 30.0f);
        });

    // ---- a cut label shows in full under the pointer (as ImGui's own header does); a label that fits does not ----
    ImGuiWindow* tip = nullptr;
    const auto tooltip_shown = [&] {
        tip = ImGui::FindWindowByName("##Tooltip_00");
        return tip && tip->LastFrameActive == ImGui::GetFrameCount() && tip->Active;
    };
    float cut_x = 0, cut_y = 0, fit_x = 0;
    frame([&] {
        header_table("narrow", [&](ImGuiTable* t) {
            const ImRect cell2 = ImGui::TableGetCellBgRect(t, 2), cell1 = ImGui::TableGetCellBgRect(t, 1);
            cut_x = (cell2.Min.x + cell2.Max.x) * 0.5f;
            fit_x = (cell1.Min.x + cell1.Max.x) * 0.5f;
            cut_y = t->RowPosY1 + 4;
        }, 30.0f);
    });
    ImGui::GetIO().AddMousePosEvent(cut_x, cut_y);
    bool shown = false;
    for (int i = 0; i < 2 && !shown; ++i)
        frame([&] {
            header_table("narrow", [&](ImGuiTable*) {
                kui_draw::t_table_header_label(2, S(long_label), 1.0f);
                shown = tooltip_shown();
            }, 30.0f);
        });
    CHECK(shown);
    ImGui::GetIO().AddMousePosEvent(fit_x, cut_y);
    for (int i = 0; i < 2; ++i)
        frame([&] {
            header_table("narrow", [&](ImGuiTable*) {
                kui_draw::t_table_header_label(1, S("Count"), 1.0f);
                shown = tooltip_shown();
            }, 30.0f);
        });
    CHECK(!shown);
    ImGui::GetIO().AddMousePosEvent(-100, -100);

    // ---- fit to contents (the player's double click on a column's border) counts the label Kiln drew, as it counts
    // ImGui's own header label: 0 = no label (NoHeaderLabel, none drawn), 1 = Kiln's right-aligned label, 2 = ImGui's ----
    const auto fitted = [&](const char* id, int mode) {
        float width = 0;
        for (int i = 0; i < 6; ++i)
            frame([&] {
                CHECK(kui_draw::t_begin_table(S(id), 3, kTable));
                // the fitted column between a stretch and a fixed one: ImGui fits a right-most fixed column only as far
                // as a stretch column to its left gives way
                kui_draw::t_table_setup_column(S("Name"), kStretch, 0);
                kui_draw::t_table_setup_column(S(long_label), kFixed | (mode == 2 ? 0u : kNoLabel), 30);
                kui_draw::t_table_setup_column(S("Count"), kFixed | kNoLabel, 120);
                kui_draw::t_table_headers_row();
                ImGuiTable* t = ImGui::GetCurrentTable();
                if (mode == 1) kui_draw::t_table_header_label(1, S(long_label), 1.0f);
                if (i == 1) ImGui::TableSetColumnWidthAutoSingle(t, 1);
                width = t->Columns[1].WidthGiven;
                ImGui::EndTable();
            });
        return width;
    };
    const float bare = fitted("fit-bare", 0), labelled = fitted("fit-label", 1), own = fitted("fit-own", 2);
    std::printf("fit widths: none %.2f, Kiln's label %.2f, ImGui's label %.2f, text %.2f\n", bare, labelled, own,
                ImGui::CalcTextSize(long_label).x);
    NEAR(labelled, own, 0.5f);
    CHECK(labelled >= ImGui::CalcTextSize(long_label).x - 0.5f && labelled > bare + 30.0f);

    ImGui::DestroyContext();
    std::printf("window_table_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
