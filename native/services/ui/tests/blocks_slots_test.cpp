// SPDX-License-Identifier: MIT
// kiln.ui.blocks v1's drawing slots (draw_slots_blocks.inl, 0.2.0-dev.31, dossier 09 §5.1) on a headless Dear ImGui
// context under ASan/UBSan: nothing outside a frame; begin_tab_item_ex's KUI_TAB_SELECT makes its tab the shown one (and
// the player's own pick stays once it is no longer passed); set_next_item_open opens and closes a tree node with
// KUI_COND_ALWAYS and ignores any other condition; item_state of a text field (active, edited, deactivated after an edit on
// Enter); input_text_ex's flags (ENTER_RETURNS true only on Enter, READ_ONLY never changes the text, MULTILINE takes Enter
// as a new line and stays active), a field cut to its capacity at a UTF-8 boundary, no buffer; button_ex's repeat mode
// (KUI_BUTTON_REPEAT, 0.2.0-dev.33.17) with the mouse and with Enter held, and a plain button beside it; the table's layout.
#include "../draw_slots.h"
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>

namespace kui {
bool drawing = false;
bool in_frame() { return drawing; }
void style_push(uint32_t) {}
void style_pop() {}
bool style_push_font(uint32_t) { return false; }
void image_draw(KilnHandle, float, float) {}
bool image_button(const char*, KilnHandle, float, float) { return false; }
}  // namespace kui

static_assert(offsetof(KilnUiBlocksApi, begin_tab_item_ex) == 8 && offsetof(KilnUiBlocksApi, set_next_item_open) == 16 &&
              offsetof(KilnUiBlocksApi, item_state) == 24 && offsetof(KilnUiBlocksApi, input_text_ex) == 32 &&
              offsetof(KilnUiBlocksApi, input_flags) == 40 && offsetof(KilnUiBlocksApi, button_ex) == 48 &&
              sizeof(KilnUiBlocksApi) == 56);
static_assert(KUI_TAB_SELECT == 1 && KUI_COND_ALWAYS == 0 && KUI_ITEM_ACTIVE == 1 && KUI_ITEM_DEACTIVATED == 2 &&
              KUI_ITEM_DEACTIVATED_AFTER_EDIT == 4 && KUI_ITEM_EDITED == 8 && KUI_INPUT_ENTER_RETURNS == 1 &&
              KUI_INPUT_READ_ONLY == 2 && KUI_INPUT_MULTILINE == 4 && KUI_INPUT_PASSWORD == 8 && KUI_BUTTON_REPEAT == 1);

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static KilnStr S(const char* s) { return KilnStr{s, std::strlen(s)}; }

static float g_dt = 1.0f / 60;  // one frame's time; a click after a long frame is never a double click
static void begin_frame() {
    ImGui::GetIO().DeltaTime = g_dt;
    g_dt = 1.0f / 60;
    ImGui::NewFrame();
    kui::password_sweep();  // as ui.cpp's frame does, right after NewFrame
    kui::drawing = true;
    ImGui::SetNextWindowPos(ImVec2(0, 0));
    ImGui::SetNextWindowSize(ImVec2(500, 400));
    ImGui::Begin("blocks", nullptr, ImGuiWindowFlags_NoMove | ImGuiWindowFlags_NoSavedSettings);
}
static void end_frame() {
    ImGui::End();
    kui::drawing = false;
    ImGui::Render();
}
static void move(float x, float y) { ImGui::GetIO().AddMousePosEvent(x, y); }
static void button(bool down) { ImGui::GetIO().AddMouseButtonEvent(0, down); }
static void key(ImGuiKey k) {
    ImGui::GetIO().AddKeyEvent(k, true);
}
static void key_up(ImGuiKey k) { ImGui::GetIO().AddKeyEvent(k, false); }

// ---- tabs: which tab's contents were drawn this frame ----
static int tabs_frame(int select) {
    begin_frame();
    int shown = -1;
    if (ImGui::BeginTabBar("tabs")) {
        const char* names[] = {"Bag", "Quests", "Map"};
        for (int i = 0; i < 3; ++i) {
            if (kui_draw::t_begin_tab_item_ex(S(names[i]), i == select ? uint32_t{KUI_TAB_SELECT} : 0u)) {
                shown = i;
                ImGui::EndTabItem();
            }
        }
        ImGui::EndTabBar();
    }
    end_frame();
    return shown;
}

// ---- trees: whether the node opened this frame; set < 0 calls no set_next_item_open ----
static bool tree_frame(int set, uint32_t condition = KUI_COND_ALWAYS) {
    begin_frame();
    if (set >= 0) kui_draw::t_set_next_item_open(set == 1, condition);
    const bool open = ImGui::TreeNode("Eastern hills");
    if (open) ImGui::TreePop();
    end_frame();
    return open;
}

// ---- a text field at 20..220 x 40..~60: its return and item_state ----
struct Field {
    bool changed = false;
    uint32_t state = 0;
};
static Field field_frame(char* buf, size_t cap, uint32_t flags, float h = 0) {
    begin_frame();
    ImGui::SetCursorScreenPos(ImVec2(20, 40));
    Field f;
    f.changed = kui_draw::t_input_text_ex(S("##note"), buf, cap, flags, 200, h);
    f.state = kui_draw::t_item_state();
    end_frame();
    return f;
}
static void click_field(char* buf, size_t cap, uint32_t flags, float h = 0) {
    move(60, 48);
    g_dt = 1.0f;  // a second since the last click: this one is a single click (a double click selects the word)
    field_frame(buf, cap, flags, h);
    button(true);
    field_frame(buf, cap, flags, h);
    button(false);
    field_frame(buf, cap, flags, h);
}
static void click_away(char* buf, size_t cap, uint32_t flags, float h = 0) {
    move(400, 350);
    g_dt = 1.0f;
    button(true);
    field_frame(buf, cap, flags, h);
    button(false);
    field_frame(buf, cap, flags, h);
}

// True when no byte of ImGui's own text copies (the active-field state, its revert copy and undo store, the
// deactivated copy) holds `secret` (looked for as a substring of each buffer's whole capacity).
static bool imgui_holds(const char* secret) {
    const ImGuiContext& g = *GImGui;
    auto has = [&](const char* data, int cap) {
        if (!data || cap <= 0) return false;
        const size_t n = std::strlen(secret);
        for (int i = 0; i + static_cast<int>(n) <= cap; ++i)
            if (std::memcmp(data + i, secret, n) == 0) return true;
        return false;
    };
    const ImGuiInputTextState& st = g.InputTextState;
    if (has(st.TextA.Data, st.TextA.Capacity) || has(st.TextToRevertTo.Data, st.TextToRevertTo.Capacity)) return true;
    if (st.Stb && has(st.Stb->undostate.undo_char, IMSTB_TEXTEDIT_UNDOCHARCOUNT)) return true;
    return has(g.InputTextDeactivatedState.TextA.Data, g.InputTextDeactivatedState.TextA.Capacity);
}

// The masked field of field_frame and, under it at 20..220 x 100.., a plain one: both drawn in the same frame.
static void both_frame(char* pw, size_t pw_cap, char* buf, size_t cap) {
    begin_frame();
    ImGui::SetCursorScreenPos(ImVec2(20, 40));
    kui_draw::t_input_text_ex(S("##note"), pw, pw_cap, KUI_INPUT_PASSWORD, 200, 0);
    ImGui::SetCursorScreenPos(ImVec2(20, 100));
    kui_draw::t_input_text_ex(S("##other"), buf, cap, 0, 200, 0);
    end_frame();
}

// A fresh Dear ImGui context (its shared text copy starts empty, so ASan sees a write past it).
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

int main() {
    // ---- outside a frame (and before any ImGui context): nothing, and never into ImGui ----
    CHECK(!kui_draw::t_begin_tab_item_ex(S("Bag"), KUI_TAB_SELECT));
    kui_draw::t_set_next_item_open(true, KUI_COND_ALWAYS);
    CHECK(kui_draw::t_item_state() == 0);
    char outside[8] = "keep";
    CHECK(!kui_draw::t_input_text_ex(S("f"), outside, sizeof outside, 0, 0, 0));
    CHECK(std::strcmp(outside, "keep") == 0);

    new_context();

    // ---- tabs ----
    CHECK(tabs_frame(-1) == 0);  // the first tab by default
    int shown = tabs_frame(2);   // SELECT on Map: shown from this frame or the next
    if (shown != 2) shown = tabs_frame(2);
    CHECK(shown == 2);
    CHECK(tabs_frame(-1) == 2);  // the selection stays when SELECT is no longer passed
    CHECK(tabs_frame(-1) == 2);
    shown = tabs_frame(1);
    if (shown != 1) shown = tabs_frame(1);
    CHECK(shown == 1);
    CHECK(tabs_frame(1) == 1);  // passing it every frame keeps it

    // ---- trees ----
    CHECK(!tree_frame(-1));  // closed by default
    CHECK(tree_frame(1));    // opened by Kiln
    CHECK(tree_frame(-1));   // and stays open (ImGui's own state)
    CHECK(!tree_frame(0));   // closed by Kiln
    CHECK(!tree_frame(1, 1u));  // a condition other than Always: ignored (v1)
    CHECK(!tree_frame(-1));

    // ---- a text field: click, type, Enter ----
    char note[32] = "";
    Field f = field_frame(note, sizeof note, 0);
    CHECK(!f.changed && f.state == 0);
    click_field(note, sizeof note, 0);
    f = field_frame(note, sizeof note, 0);
    CHECK(f.state & KUI_ITEM_ACTIVE);
    ImGui::GetIO().AddInputCharactersUTF8("ab");
    f = field_frame(note, sizeof note, 0);
    CHECK(f.changed && (f.state & KUI_ITEM_EDITED) && (f.state & KUI_ITEM_ACTIVE));
    CHECK(std::strcmp(note, "ab") == 0);
    f = field_frame(note, sizeof note, 0);
    CHECK(!f.changed && !(f.state & KUI_ITEM_EDITED) && (f.state & KUI_ITEM_ACTIVE));  // edited is only that frame
    key(ImGuiKey_Enter);
    uint32_t seen = field_frame(note, sizeof note, 0).state;
    key_up(ImGuiKey_Enter);
    const uint32_t after = field_frame(note, sizeof note, 0).state;
    // Enter ends the edit: deactivated after an edit, once (in the Enter frame or the one after), then idle
    CHECK(((seen | after) & KUI_ITEM_DEACTIVATED_AFTER_EDIT) != 0);
    CHECK(!((seen & after) & KUI_ITEM_DEACTIVATED_AFTER_EDIT));
    f = field_frame(note, sizeof note, 0);
    CHECK(f.state == 0);
    CHECK(std::strcmp(note, "ab") == 0);

    // ---- ENTER_RETURNS: typing returns false, Enter returns true ----
    click_field(note, sizeof note, KUI_INPUT_ENTER_RETURNS);
    ImGui::GetIO().AddInputCharactersUTF8("c");
    f = field_frame(note, sizeof note, KUI_INPUT_ENTER_RETURNS);
    CHECK(!f.changed && (f.state & KUI_ITEM_EDITED));
    CHECK(std::strcmp(note, "abc") == 0 || !std::printf("  note is \"%s\"\n", note));
    key(ImGuiKey_Enter);
    f = field_frame(note, sizeof note, KUI_INPUT_ENTER_RETURNS);
    key_up(ImGuiKey_Enter);
    CHECK(f.changed);
    field_frame(note, sizeof note, KUI_INPUT_ENTER_RETURNS);

    // ---- blur also ends an edit (the field loses the keyboard when the player clicks elsewhere) ----
    click_field(note, sizeof note, 0);
    ImGui::GetIO().AddInputCharactersUTF8("d");
    field_frame(note, sizeof note, 0);
    move(400, 350);
    g_dt = 1.0f;
    button(true);
    seen = field_frame(note, sizeof note, 0).state;
    button(false);
    seen |= field_frame(note, sizeof note, 0).state;
    CHECK(seen & KUI_ITEM_DEACTIVATED_AFTER_EDIT);
    CHECK(std::strcmp(note, "abcd") == 0 || !std::printf("  note is \"%s\"\n", note));

    // ---- READ_ONLY: active, but typing changes nothing ----
    char shown_only[16] = "fixed";
    click_field(shown_only, sizeof shown_only, KUI_INPUT_READ_ONLY);
    ImGui::GetIO().AddInputCharactersUTF8("zz");
    f = field_frame(shown_only, sizeof shown_only, KUI_INPUT_READ_ONLY);
    CHECK(!f.changed && !(f.state & KUI_ITEM_EDITED));
    CHECK(std::strcmp(shown_only, "fixed") == 0);
    click_away(shown_only, sizeof shown_only, KUI_INPUT_READ_ONLY);

    // ---- MULTILINE: Enter is a new line and the field stays active; ENTER_RETURNS is ignored there ----
    char lines[64] = "one";
    const uint32_t ml = KUI_INPUT_MULTILINE | KUI_INPUT_ENTER_RETURNS;
    click_field(lines, sizeof lines, ml, 60);
    key(ImGuiKey_End);
    field_frame(lines, sizeof lines, ml, 60);
    key_up(ImGuiKey_End);
    key(ImGuiKey_Enter);
    f = field_frame(lines, sizeof lines, ml, 60);
    key_up(ImGuiKey_Enter);
    CHECK(f.changed && (f.state & KUI_ITEM_ACTIVE));
    CHECK(std::strchr(lines, '\n') != nullptr);
    f = field_frame(lines, sizeof lines, ml, 60);
    CHECK(f.state & KUI_ITEM_ACTIVE);
    click_away(lines, sizeof lines, ml, 60);

    // ---- capacity: the text is cut to capacity - 1 bytes, never inside a character ----
    char small[6] = "";
    click_field(small, sizeof small, 0);
    ImGui::GetIO().AddInputCharactersUTF8("ab\xc3\xa9\xc3\xa9");  // "abéé": 6 bytes, room for 5
    field_frame(small, sizeof small, 0);
    CHECK(std::strcmp(small, "ab\xc3\xa9") == 0);
    click_away(small, sizeof small, 0);

    // ---- a capacity that grows while the field is active (review S4, the reviewer's repro): ImGui sized its own copy of
    // the text when the field was activated, so typing past that size would write past its buffer. The slot keeps the
    // activation's capacity until the field lets go of the keyboard; the next activation takes the new one. ----
    std::vector<char> big(4097, 0);
    click_field(big.data(), 8, 0);
    CHECK(ImGui::GetActiveID() != 0);
    const int activated = GImGui->InputTextState.TextA.Size;
    for (int i = 0; i < 64; ++i) {
        ImGui::GetIO().AddInputCharacter('a' + (i % 26));
        field_frame(big.data(), big.size(), 0);
    }
    CHECK(GImGui->InputTextState.TextA.Size == activated);
    CHECK(GImGui->InputTextState.TextLen <= activated - 1);
    CHECK(std::strlen(big.data()) == 7);  // the capacity at activation, 8 bytes with the NUL
    click_away(big.data(), big.size(), 0);
    click_field(big.data(), big.size(), 0);  // activated again: the whole new capacity
    ImGui::GetIO().AddInputCharactersUTF8("xyz");
    field_frame(big.data(), big.size(), 0);
    CHECK(std::strlen(big.data()) == 10);
    click_away(big.data(), big.size(), 0);
    // a capacity that shrinks while active is ImGui's own bound: never more than it is given
    std::memset(big.data(), 0, big.size());
    click_field(big.data(), 64, 0);
    for (int i = 0; i < 20; ++i) {
        ImGui::GetIO().AddInputCharacter('k');
        field_frame(big.data(), 6, 0);
    }
    CHECK(std::strlen(big.data()) <= 5);
    click_away(big.data(), 6, 0);

    // ---- re-initialised while active (review recheck N1): ImGui resizes its shared copy of the text only when an editable
    // field is activated, and again (to this frame's capacity) when an active field changes between read-only and
    // editable or between one line and several. The activation capacity must not be forced in such a frame: a field
    // clicked while read-only inherits another field's small copy, and turning editable would copy its text past it. ----
    new_context();
    char tiny[8] = "";
    click_field(tiny, sizeof tiny, 0);  // an editable 8-byte field: ImGui's copy is now 9 bytes
    ImGui::GetIO().AddInputCharactersUTF8("abc");
    field_frame(tiny, sizeof tiny, 0);
    click_away(tiny, sizeof tiny, 0);
    std::vector<char> flip(4097, 0);
    std::memset(flip.data(), 'a', 300);
    click_field(flip.data(), flip.size(), KUI_INPUT_READ_ONLY);  // a long value shown read-only, clicked: active
    CHECK(ImGui::GetActiveID() != 0);
    std::memset(flip.data(), 0, flip.size());
    std::memset(flip.data(), 'b', 100);
    field_frame(flip.data(), flip.size(), 0);  // the value fits now: editable while it still has the keyboard
    CHECK(GImGui->InputTextState.TextA.Size >= 101);
    CHECK(std::strlen(flip.data()) == 100);
    ImGui::GetIO().AddInputCharactersUTF8("c");
    field_frame(flip.data(), flip.size(), 0);
    CHECK(std::strlen(flip.data()) == 101);
    click_away(flip.data(), flip.size(), 0);
    // one line to several while active: re-initialised too
    std::vector<char> lines2(4097, 0);
    click_field(lines2.data(), 8, 0);  // activated with 8 bytes
    std::memset(lines2.data(), 'm', 100);
    field_frame(lines2.data(), lines2.size(), KUI_INPUT_MULTILINE, 60);
    CHECK(GImGui->InputTextState.TextA.Size >= 101);
    CHECK(std::strlen(lines2.data()) == 100);
    click_away(lines2.data(), lines2.size(), KUI_INPUT_MULTILINE, 60);

    // ---- masked fields (KUI_INPUT_PASSWORD, mod API 0.2.30) ----
    CHECK(kui_draw::t_input_flags() == (KUI_INPUT_ENTER_RETURNS | KUI_INPUT_READ_ONLY | KUI_INPUT_MULTILINE | KUI_INPUT_PASSWORD));
    new_context();
    {
        char pw[64] = {};
        click_field(pw, sizeof pw, KUI_INPUT_PASSWORD);
        ImGui::GetIO().AddInputCharactersUTF8("hunter2x");
        CHECK(field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD).changed);
        CHECK(std::strcmp(pw, "hunter2x") == 0);  // the caller's buffer has the text
        // Backspace: the deleted character goes into stb's undo store
        key(ImGuiKey_Backspace);
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        key_up(ImGuiKey_Backspace);
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        CHECK(std::strcmp(pw, "hunter2") == 0);
        // no copy, no cut: Ctrl+A, Ctrl+C, Ctrl+X leave the clipboard empty and the text in place (ImGui trickles input
        // events, so each change gets a frame of its own)
        auto chord = [](ImGuiKey k, auto&& draw) {
            key(ImGuiMod_Ctrl);
            draw();
            key(k);
            draw();
            key_up(k);
            draw();
            key_up(ImGuiMod_Ctrl);
            draw();
        };
        ImGui::SetClipboardText("");
        for (ImGuiKey k : {ImGuiKey_A, ImGuiKey_C, ImGuiKey_X}) chord(k, [&] { field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD); });
        CHECK(std::strcmp(ImGui::GetClipboardText(), "") == 0);
        CHECK(std::strcmp(pw, "hunter2") == 0);
        // the active state is ImGui's password mode without undo: ImGui's own copy and cut refuse on that flag
        // (imgui_widgets.cpp is_copy / is_cut: !is_password), and no undo store keeps deleted characters
        CHECK((GImGui->InputTextState.Flags & ImGuiInputTextFlags_Password) != 0);
        CHECK((GImGui->InputTextState.Flags & ImGuiInputTextFlags_NoUndoRedo) != 0);
        char plain[32] = "visible";
        click_field(plain, sizeof plain, 0);
        CHECK((GImGui->InputTextState.Flags & ImGuiInputTextFlags_Password) == 0);  // the same id drawn plain: plain
        click_away(plain, sizeof plain, 0);
        // back in the masked field: while it has the keyboard ImGui holds its text; once it lost it, nothing of it is left
        click_field(pw, sizeof pw, KUI_INPUT_PASSWORD);
        key(ImGuiKey_End);  // the click put the cursor inside the text
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        key_up(ImGuiKey_End);
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        ImGui::GetIO().AddInputCharactersUTF8("9");
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        CHECK(imgui_holds("hunter29"));
        click_away(pw, sizeof pw, KUI_INPUT_PASSWORD);
        begin_frame();
        end_frame();  // a frame after it let go
        CHECK(!imgui_holds("hunter2"));
        CHECK(!imgui_holds("hunter"));
        CHECK(std::strcmp(pw, "hunter29") == 0);  // the caller's own buffer is the caller's to clear

        // not drawn for a frame while it has the keyboard (its window closed): ImGui lets the field go, and its text with it
        std::memset(pw, 0, sizeof pw);
        click_field(pw, sizeof pw, KUI_INPUT_PASSWORD);
        ImGui::GetIO().AddInputCharactersUTF8("opensesame");
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        CHECK(imgui_holds("opensesame"));
        begin_frame();
        end_frame();
        begin_frame();
        end_frame();
        CHECK(GImGui->ActiveId == 0);
        CHECK(!imgui_holds("opensesame"));

        // another field takes the keyboard straight from the masked one: what is left past its text is zeros
        std::memset(pw, 0, sizeof pw);
        click_field(pw, sizeof pw, KUI_INPUT_PASSWORD);
        ImGui::GetIO().AddInputCharactersUTF8("longsecretvalue");
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        key(ImGuiKey_Backspace);
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        key_up(ImGuiKey_Backspace);
        field_frame(pw, sizeof pw, KUI_INPUT_PASSWORD);
        char other[64] = "ab";
        both_frame(pw, sizeof pw, other, sizeof other);
        move(60, 108);
        g_dt = 1.0f;
        button(true);
        both_frame(pw, sizeof pw, other, sizeof other);  // the click lands on the plain field: it takes the state over
        button(false);
        both_frame(pw, sizeof pw, other, sizeof other);
        both_frame(pw, sizeof pw, other, sizeof other);
        CHECK(GImGui->ActiveId != 0 && GImGui->InputTextState.ID == GImGui->ActiveId);
        CHECK(!imgui_holds("longsecret"));
        CHECK(!imgui_holds("secretvalu"));

        // the same with the plain field drawn first (a name above the password, the usual form): the plain field takes the
        // state over before the masked one is drawn in that frame
        click_away(pw, sizeof pw, KUI_INPUT_PASSWORD);
        begin_frame();
        end_frame();
        std::memset(pw, 0, sizeof pw);
        char name[64] = "ab";
        auto plain_first = [&] {
            begin_frame();
            ImGui::SetCursorScreenPos(ImVec2(20, 40));
            kui_draw::t_input_text_ex(S("##other"), name, sizeof name, 0, 200, 0);
            ImGui::SetCursorScreenPos(ImVec2(20, 100));
            kui_draw::t_input_text_ex(S("##note"), pw, sizeof pw, KUI_INPUT_PASSWORD, 200, 0);
            end_frame();
        };
        auto click_at = [&](float x, float y, auto&& draw) {
            move(x, y);
            g_dt = 1.0f;
            draw();
            button(true);
            draw();
            button(false);
            draw();
        };
        click_at(60, 108, plain_first);  // into the masked field
        ImGui::GetIO().AddInputCharactersUTF8("topsecretwordx");
        plain_first();
        key(ImGuiKey_Backspace);
        plain_first();
        key_up(ImGuiKey_Backspace);
        plain_first();
        CHECK(std::strcmp(pw, "topsecretword") == 0);
        CHECK(imgui_holds("topsecretword"));
        click_at(60, 48, plain_first);  // onto the name above it
        plain_first();
        CHECK(GImGui->ActiveId != 0 && GImGui->InputTextState.ID == GImGui->ActiveId);  // the name field has the state
        CHECK(!imgui_holds("topsecret"));
        CHECK(!imgui_holds("secretword"));

        // from one masked field straight into another (password, then password again)
        click_away(name, sizeof name, 0);
        begin_frame();
        end_frame();
        char pw1[64] = {}, pw2[64] = {};
        auto two_masked = [&] {
            begin_frame();
            ImGui::SetCursorScreenPos(ImVec2(20, 40));
            kui_draw::t_input_text_ex(S("##pw1"), pw1, sizeof pw1, KUI_INPUT_PASSWORD, 200, 0);
            ImGui::SetCursorScreenPos(ImVec2(20, 100));
            kui_draw::t_input_text_ex(S("##pw2"), pw2, sizeof pw2, KUI_INPUT_PASSWORD, 200, 0);
            end_frame();
        };
        click_at(60, 48, two_masked);
        ImGui::GetIO().AddInputCharactersUTF8("firstfieldsecret");
        two_masked();
        CHECK(imgui_holds("firstfieldsecret"));
        click_at(60, 108, two_masked);
        ImGui::GetIO().AddInputCharactersUTF8("ab");
        two_masked();
        two_masked();
        CHECK(std::strcmp(pw2, "ab") == 0);
        CHECK(!imgui_holds("firstfield"));
        CHECK(!imgui_holds("fieldsecret"));

        // a masked field of several lines is refused: false, nothing drawn
        begin_frame();
        char ml[16] = "abc";
        CHECK(!kui_draw::t_input_text_ex(S("##ml"), ml, sizeof ml, KUI_INPUT_PASSWORD | KUI_INPUT_MULTILINE, 100, 40));
        CHECK(GImGui->LastItemData.ID != ImGui::GetID("##ml"));
        end_frame();
    }

    // ---- button_ex (0.2.0-dev.33.17): without flags kiln.ui's button (true on the release, never again while held);
    // KUI_BUTTON_REPEAT true on the press, then at the key repeat's rate while the mouse holds it over the button, none
    // while the pointer is off it, none on the release; Space held while it has the focus repeats too, Enter presses once;
    // item_state says ACTIVE while it is held ----
    {
        CHECK(!kui_draw::t_button_ex(S("-##outside"), 0, 0, KUI_BUTTON_REPEAT));  // outside a frame
        ImGuiIO& io = ImGui::GetIO();
        io.KeyRepeatDelay = 0.25f;
        io.KeyRepeatRate = 0.05f;
        struct Btn {
            bool pressed;
            uint32_t state;
        };
        auto btn = [&](uint32_t flags, bool focus = false) {
            begin_frame();
            ImGui::SetCursorScreenPos(ImVec2(20, 200));
            if (focus) ImGui::SetKeyboardFocusHere();
            Btn b{kui_draw::t_button_ex(S("-##step"), 40, 30, flags), kui_draw::t_item_state()};
            end_frame();
            return b;
        };
        auto count = [&](uint32_t flags, int frames) {
            int n = 0;
            for (int i = 0; i < frames; ++i) n += btn(flags).pressed ? 1 : 0;
            return n;
        };
        move(40, 215);
        btn(0);
        btn(0);
        button(true);
        Btn b = btn(0);
        CHECK(!b.pressed && (b.state & KUI_ITEM_ACTIVE));
        CHECK(count(0, 60) == 0);  // held a second: a plain button does not repeat
        button(false);
        CHECK(btn(0).pressed);
        CHECK(!(btn(0).state & KUI_ITEM_ACTIVE));

        button(true);
        b = btn(KUI_BUTTON_REPEAT);
        CHECK(b.pressed && (b.state & KUI_ITEM_ACTIVE));  // on the press
        CHECK(count(KUI_BUTTON_REPEAT, 14) == 0);         // not before the delay (0.25 s)
        const int held = count(KUI_BUTTON_REPEAT, 46);    // to 1 s held: one each 0.05 s from 0.25 s
        CHECK(held >= 14 && held <= 17);
        move(300, 320);
        CHECK(count(KUI_BUTTON_REPEAT, 12) == 0);  // off the button: paused
        move(40, 215);
        CHECK(count(KUI_BUTTON_REPEAT, 12) >= 2);  // back on it, still held: repeats again
        button(false);
        b = btn(KUI_BUTTON_REPEAT);
        CHECK(!b.pressed);  // the release after repeats is no extra press
        CHECK(!(btn(KUI_BUTTON_REPEAT).state & KUI_ITEM_ACTIVE));
        CHECK(kui_draw::t_button_ex(S("-##outside"), 0, 0, 0) == false);

        // the keyboard: the focus on the button with its cursor shown (as after an arrow key). Space held repeats (Dear
        // ImGui keeps a held Space's activation); Enter presses once however long it is held (it activates on the press
        // only), with the flag or without; Space without the flag presses once
        io.ConfigFlags |= ImGuiConfigFlags_NavEnableKeyboard;
        move(-FLT_MAX, -FLT_MAX);
        btn(KUI_BUTTON_REPEAT, true);
        btn(KUI_BUTTON_REPEAT);  // the focus request's own activation lands here
        ImGui::SetNavCursorVisible(true);
        btn(KUI_BUTTON_REPEAT);
        auto held_presses = [&](ImGuiKey k, uint32_t flags, bool* active) {
            key(k);
            int n = 0;
            for (int i = 0; i < 61; ++i) n += btn(flags).pressed ? 1 : 0;
            if (active) *active = (btn(flags).state & KUI_ITEM_ACTIVE) != 0;
            key_up(k);
            btn(flags);
            return n;
        };
        bool active = false;
        int pressed = held_presses(ImGuiKey_Space, KUI_BUTTON_REPEAT, &active);
        CHECK(pressed >= 15 && pressed <= 18);  // the press, then one each 0.05 s from 0.25 s
        CHECK(active);
        CHECK(count(KUI_BUTTON_REPEAT, 10) == 0);  // let go: no more
        CHECK(held_presses(ImGuiKey_Enter, KUI_BUTTON_REPEAT, nullptr) == 1);
        CHECK(held_presses(ImGuiKey_Space, 0, &active) == 1);
        CHECK(active);  // held, it is still the active item
        CHECK(held_presses(ImGuiKey_Enter, 0, nullptr) == 1);
        io.ConfigFlags &= ~ImGuiConfigFlags_NavEnableKeyboard;
        io.KeyRepeatDelay = 0.275f;
        io.KeyRepeatRate = 0.050f;
    }

    // ---- no buffer: false, nothing drawn into ----
    begin_frame();
    CHECK(!kui_draw::t_input_text_ex(S("##none"), nullptr, 16, 0, 0, 0));
    char one[1] = {'x'};
    CHECK(!kui_draw::t_input_text_ex(S("##zero"), one, 0, 0, 0, 0));
    CHECK(one[0] == 'x');
    end_frame();

    ImGui::DestroyContext();
    std::printf("blocks_slots: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
