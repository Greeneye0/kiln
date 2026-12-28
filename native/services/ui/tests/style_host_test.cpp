// SPDX-License-Identifier: MIT
// Runs the real looks (style.cpp) on a headless Dear ImGui context under ASan/UBSan, with a fake kiln.types and kiln.assets
// (synthetic types and colours, no game data): the game's colours read through reflection offsets (and the neutral
// stand-in before), the player's look (game, translucent, ember, a theme; opacity, scale, clamps), themes (roles, single
// colours, spacing, rounding, background; refusals; push/pop and the end of the frame; a freed theme), look_info inside and
// outside a frame, immediate drawing's alpha, mod fonts (refusals, the budget, joining and leaving the atlas), and the pure
// rules of look_palette.h and font_budget.h; overlay images' opaque bounds and trimmed, fitted and part-of-image draws.
#include <cassert>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <fstream>
#include <string>
#include <thread>
#include <vector>

#include "../style.cpp"
#include "../display_scale.h"
#include "button_contrast.h"
#include "draw_slots.h"

#undef NDEBUG
namespace kui {
const KilnApi* g_api = nullptr;
KilnOwner g_owner = 0;
static thread_local bool t_frame = false;
bool in_frame() { return t_frame; }
uint64_t now_ms() {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::milliseconds>(std::chrono::steady_clock::now().time_since_epoch()).count());
}
static std::vector<std::string> g_logs;
static std::mutex g_log_mu;
void logf(int, const char* fmt, ...) {
    char b[512];
    va_list ap;
    va_start(ap, fmt);
    std::vsnprintf(b, sizeof b, fmt, ap);
    va_end(ap);
    std::lock_guard lk(g_log_mu);
    g_logs.emplace_back(b);
}
KilnHandle next_handle() {
    static std::atomic<KilnHandle> h{100};
    return h++;
}
// the game look's builder (window_skin.cpp: kiln.ui.theme's tokens; theme_test, window_skin_test and the render harness check
// it): here the game's colour recipe, so these checks keep seeing the game's palette through the looks, at a game UI scale
// twice the DPI scale and its own text size (as the token look at 4K on a 100 % display), so the checks tell it from the
// classic look
void skin_game_look(ImGuiStyle& st, float scale) {
    look::Palette gp;
    {
        std::lock_guard lk(g_look_mu);
        gp = g_game_pal;
    }
    make_game(st, gp, scale);
    st.FontScaleDpi = scale * 2.0f;
    st.FontSizeBase = 25.0f;
}
bool skin_look_stale(float) { return false; }
KilnResult game_screen(KilnUiScreen*) { return KILN_ERR_UNAVAILABLE; }  // no game: the game's language is not known
// kiln.preview's draw lookup (character_preview.cpp): what the fake publishes for every preview image (0: nothing yet)
static uint64_t g_preview_tex = 0;
static int g_preview_asks = 0;
bool preview_texture(KilnHandle, uint64_t* tex_id) {
    ++g_preview_asks;
    if (!g_preview_tex) return false;
    *tex_id = g_preview_tex;
    return true;
}
// kiln.render's render textures' draw lookup (render_texture.cpp): what the fake captured (0: nothing yet)
static uint64_t g_capture_tex = 0;
namespace rtex {
bool texture_sample(KilnHandle, uint64_t* tex_id) {
    if (!g_capture_tex) return false;
    *tex_id = g_capture_tex;
    return true;
}
}  // namespace rtex
}  // namespace kui

namespace look = kui::look;
namespace fonts = kui::fonts;

static int g_fail = 0, g_checks = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        ++g_checks;                                                     \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_fail;                                                   \
        }                                                               \
    } while (0)

static bool near(float a, float b, float eps = 0.004f) { return std::fabs(a - b) <= eps; }
static bool same(const ImVec4& v, uint32_t rgba) {
    return near(v.x, look::ch(rgba, 24) / 255.f) && near(v.y, look::ch(rgba, 16) / 255.f) && near(v.z, look::ch(rgba, 8) / 255.f);
}

static void check_buttons(const char* name, const ImGuiStyle& style) {
    for (int slot : {ImGuiCol_Button, ImGuiCol_ButtonHovered, ImGuiCol_ButtonActive}) {
        const double dark = kui::test::button_contrast(style, slot, 0);
        const double bright = kui::test::button_contrast(style, slot, 1);
        std::printf("%s %s contrast %.2f dark, %.2f bright\n", name, ImGui::GetStyleColorName(slot), dark, bright);
        CHECK(dark >= 4.5 && bright >= 4.5);
    }
}

static void button_contrast() {
    ImGuiStyle style;
    auto neutral = look::neutral();
    kui::make_game(style, neutral, 1);
    check_buttons("neutral", style);
    kui::set_background(style, neutral, 0.10f, look::kGameWindowAlpha);
    check_buttons("neutral minimum background", style);
    kui::set_background(style, neutral, 0.0f, 0.10f);
    check_buttons("neutral transparent theme", style);
    const uint32_t colors[look::kGameColors] = {0xffffffff, 0, 0x363246a9, 0, 0, 0xf5c558ff, 0x896828ff};
    auto game = look::game(colors, (1u << look::kRequiredGameColors) - 1);
    kui::make_game(style, game, 1);
    check_buttons("classic game", style);
    kui::set_background(style, game, 0.55f, look::kGameWindowAlpha);
    check_buttons("classic translucent", style);
    kui::set_background(style, game, 0.10f, 0.55f);
    check_buttons("classic minimum background", style);
    kui::set_background(style, game, 0.0f, 0.10f);
    check_buttons("classic transparent theme", style);
    kui::make_kiln(style, 1);
    check_buttons("ember", style);
    auto ember = look::ember();
    kui::set_background(style, ember, 0.0f, 0.94f);
    check_buttons("ember transparent theme", style);
}

// ---- a fake reflection: a few synthetic structs ----
struct FakeField {
    const char* name;
    const struct FakeType* type;
    uint64_t offset;
};
struct FakeType {
    const char* name;
    uint32_t size;
    uint32_t hash;
    uint8_t kind;
    const FakeType* inner;
    std::vector<FakeField> fields;
};
static FakeType tColor{"keen::Color", 4, 1, KILN_TYPE_U32, nullptr, {}};
static FakeType tFloat{"keen::float32", 4, 2, KILN_TYPE_F32, nullptr, {}};
static FakeType tUiColor{"keen::UiColor", 8, 3, KILN_TYPE_STRUCT, nullptr, {{"value", &tColor, 0}, {"intensity", &tFloat, 4}}};
static FakeType tMenu{"keen::FbUiMenu", 0x60, 4, KILN_TYPE_STRUCT, nullptr,
                      {{"menuTiles", &tFloat, 0x0},
                       {"tabLabelHighlightColor", &tUiColor, 0x10},
                       {"tabLabelIdleColor", &tUiColor, 0x18},
                       {"tileBackgroundColor", &tUiColor, 0x20},
                       {"basicWidgetColor", &tUiColor, 0x28},
                       {"tabHighlightColor", &tUiColor, 0x30},
                       {"tileHighlightOutlineColor", &tUiColor, 0x38},
                       {"textTabRowBgHighlightColor", &tUiColor, 0x40}}};
// no checkmarkGreen: the stand-in's OK stays
static FakeType tGlobals{"keen::FbUiGlobalColors", 0x20, 5, KILN_TYPE_STRUCT, nullptr,
                         {{"attentionColor", &tUiColor, 0x0}, {"warningColor", &tUiColor, 0x8}}};
static FakeType tUiBundle{"keen::UiBundle", 0x10, 6, KILN_TYPE_STRUCT, nullptr, {{"characterStyles", &tFloat, 0}}};
static const uint32_t kBundleHash = look::fnv1a("keen::FbUiBundle");
static FakeType tBool{"keen::bool", 1, 7, KILN_TYPE_BOOL, nullptr, {}};
static FakeType tFloat2{"keen::float2", 8, 8, KILN_TYPE_STRUCT, nullptr, {}};
static FakeType tActive{"keen::UiCharacterStyleActivePropertyFlags", 8, 9, KILN_TYPE_STRUCT, nullptr,
    {{"font", &tBool, 0}, {"size", &tBool, 1}, {"tracking", &tBool, 2}, {"variant", &tBool, 3},
     {"uppercase", &tBool, 4}, {"color", &tBool, 5}, {"outline", &tBool, 6}, {"dropShadow", &tBool, 7}}};
static FakeType tCharacterStyle{"keen::UiCharacterStyle", 88, 10, KILN_TYPE_STRUCT, nullptr,
    {{"activeProperties", &tActive, 8}, {"fontSize", &tFloat, 0x20}, {"spacing", &tFloat, 0x24},
     {"bold", &tBool, 0x28}, {"uppercase", &tBool, 0x2a}, {"color", &tUiColor, 0x2c}, {"outline", &tBool, 0x34},
     {"outlineColor", &tUiColor, 0x38}, {"outlineSize", &tFloat, 0x40}, {"dropShadow", &tBool, 0x44},
     {"dropShadowColor", &tUiColor, 0x48}, {"dropShadowOffset", &tFloat2, 0x50}}};
static FakeType tHudStyles{"keen::FbUiHudCharacterStyles", 1936, 11, KILN_TYPE_STRUCT, nullptr,
    {{"playerName", &tCharacterStyle, 0x370}, {"bossName", &tCharacterStyle, 0x420}, {"celebrationMain", &tCharacterStyle, 0}}};
static FakeType tMenuStyles{"keen::FbUiMenuCharacterStyles", 528, 12, KILN_TYPE_STRUCT, nullptr,
    {{"header1", &tCharacterStyle, 0x58}, {"buttonHint", &tCharacterStyle, 0x160}}};
static FakeType tMapStyles{"keen::FbUiMapCharacterStyles", 440, 13, KILN_TYPE_STRUCT, nullptr,
    {{"playerName", &tCharacterStyle, 0}, {"locationName", &tCharacterStyle, 0x58}, {"markerLabel", &tCharacterStyle, 0x108}}};
static FakeType tNamedStyles{"keen::FbUiCharacterStyles", 5632, 14, KILN_TYPE_STRUCT, nullptr,
    {{"hud", &tHudStyles, 0x9a0}, {"menu", &tMenuStyles, 0x1130}, {"map", &tMapStyles, 0x1340}}};
static FakeType tFontSizes{"keen::FbUiFontSizes", 44, 15, KILN_TYPE_STRUCT, nullptr,
    {{"small", &tFloat, 0xc}, {"caps_xlarge", &tFloat, 0x28}}};
static FakeType tBundle{"keen::FbUiBundle", 81976, kBundleHash, KILN_TYPE_STRUCT, &tUiBundle,
    {{"logos", &tFloat, 0x10}, {"menu", &tMenu, 0x100}, {"globalColors", &tGlobals, 0x300},
     {"fontSizes", &tFontSizes, 0x10b90}, {"namedStyles", &tNamedStyles, 0x10bbc}}};

const KilnType* KILN_CALL ty_by_name(KilnStr n) {
    const std::string s(n.ptr, n.len);
    for (const FakeType* t : {&tBundle, &tMenu, &tGlobals, &tUiColor, &tColor, &tUiBundle})
        if (s == t->name) return reinterpret_cast<const KilnType*>(t);
    return nullptr;
}
KilnResult KILN_CALL ty_info(const KilnType* type, KilnTypeInfo* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (!t || !out) return KILN_ERR_INVALID_ARGUMENT;
    const uint32_t size = out->size;
    std::memset(out, 0, sizeof *out);
    out->size = size;
    out->name = KilnStr{t->name, std::strlen(t->name)};
    out->qualified_name = out->name;
    out->type_size = t->size;
    out->kind = t->kind;
    out->hash = t->hash;
    out->field_count = static_cast<uint32_t>(t->fields.size());
    out->inner = reinterpret_cast<const KilnType*>(t->inner);
    return KILN_OK;
}
KilnResult KILN_CALL ty_field(const KilnType* type, uint32_t i, KilnTypeField* out) {
    const auto* t = reinterpret_cast<const FakeType*>(type);
    if (!t || !out || i >= t->fields.size()) return KILN_ERR_NOT_FOUND;
    out->name = KilnStr{t->fields[i].name, std::strlen(t->fields[i].name)};
    out->type = reinterpret_cast<const KilnType*>(t->fields[i].type);
    out->offset = t->fields[i].offset;
    return KILN_OK;
}

// ---- a fake kiln.assets: one bundle resource with synthetic colours (keen::Color: A B G R from the high byte) ----
static std::vector<uint8_t> g_bundle(81976, 0);
static uint32_t keen_of(uint32_t rgba) {
    return static_cast<uint32_t>(look::ch(rgba, 0)) << 24 | look::ch(rgba, 8) << 16 | look::ch(rgba, 16) << 8 | look::ch(rgba, 24);
}
static void put_color(size_t at, uint32_t rgba) {
    const uint32_t v = keen_of(rgba);
    std::memcpy(&g_bundle[at], &v, 4);
}
static std::atomic<int> g_lists{0};
KilnResult KILN_CALL as_list(uint32_t type, KilnAssetKey* out, size_t cap, size_t* n) {
    // the first ask comes before the game listed its UI bundle (a frame drawn early): kiln.ui asks again 5 s later
    const bool b = type == kBundleHash && g_lists.fetch_add(1) > 0;
    if (n) *n = b ? 1 : 0;
    if (b && out && cap) std::memset(out, 0, sizeof *out);
    return KILN_OK;
}
KilnResult KILN_CALL as_read(const KilnAssetKey*, void* buf, size_t cap, size_t* len) {
    if (len) *len = g_bundle.size();
    if (buf && cap >= g_bundle.size()) std::memcpy(buf, g_bundle.data(), g_bundle.size());
    return KILN_OK;
}

static KilnTypesApi g_types{};
static KilnAssetsApi g_assets{};
static KilnApi g_kapi{};
const void* KILN_CALL k_service(KilnStr name, uint32_t) {
    const std::string s(name.ptr, name.len);
    if (s == KILN_TYPES_SERVICE) return &g_types;
    if (s == KILN_ASSETS_SERVICE) return &g_assets;
    return nullptr;
}

// ---- frames ----
static void textures(ImDrawData* dd) {
    if (!dd->Textures) return;
    for (ImTextureData* t : *dd->Textures) {
        if (t->Status == ImTextureStatus_WantCreate || t->Status == ImTextureStatus_WantUpdates) {
            t->SetTexID(static_cast<ImTextureID>(reinterpret_cast<uintptr_t>(t)));
            t->SetStatus(ImTextureStatus_OK);
        } else if (t->Status == ImTextureStatus_WantDestroy && t->UnusedFrames > 0) {
            t->SetTexID(ImTextureID_Invalid);
            t->SetStatus(ImTextureStatus_Destroyed);
        }
    }
}
template <class F>
static void frame(F inside) {
    kui::style_frame_begin();
    ImGui::NewFrame();
    kui::t_frame = true;
    ImGui::Begin("test");  // a window drawn in the player's look
    ImGui::Text("look");
    ImGui::End();
    inside();  // between windows, as Kiln.Ui pushes looks: what a callback leaves on is taken off below
    kui_draw::v3_frame_end();
    kui::style_frame_end();
    kui::t_frame = false;
    ImGui::Render();
    textures(ImGui::GetDrawData());
}
static void frame() {
    frame([] {});
}
static KilnUiLookInfo info() {
    KilnUiLookInfo i{};
    i.size = sizeof i;
    CHECK(kui::look_info(&i) == KILN_OK);
    return i;
}
static KilnResult set(uint32_t lk, float bg = 0.55f, float op = 1.0f, float sc = 1.0f, KilnHandle th = 0) {
    KilnUiLook l{};
    l.size = sizeof l;
    l.look = lk;
    l.theme = th;
    l.background = bg;
    l.opacity = op;
    l.scale = sc;
    return kui::look_set(&l);
}
static KilnUiThemeDef theme_def(uint32_t base) {
    KilnUiThemeDef d{};
    d.size = sizeof d;
    d.base = base;
    d.background = -1;
    d.rounding = -1;
    return d;
}

// synthetic colours (not the game's)
constexpr uint32_t kLabel = 0xfafafaffu, kIdle = 0xa0b0c080u, kTile = 0x40506090u, kWidget = 0x10203040u, kTab = 0xc0a050ffu,
                   kOutline = 0xf0d060ffu, kRow = 0x806020ffu, kAttention = 0xffe000ffu, kWarning = 0xf06060ffu;

static void pure() {
    // look_palette.h
    CHECK(look::fnv1a("keen::FbUiBundle") == 0xfef918b8u);  // the hash kiln.assets lists the bundle under
    CHECK(look::from_keen(0xA9463236u) == 0x363246A9u);
    CHECK(look::mix(0x00000000u, 0xffffffffu, 0.5f) == 0x80808080u);
    CHECK(look::scaled(0x80808080u, 0.5f) == 0x40404080u);
    uint32_t c[look::kGameColors] = {kLabel, kIdle, kTile, kWidget, kTab, kOutline, kRow, kAttention, kWarning, 0};
    bool used = true;
    look::Palette p = look::game(c, (1u << look::kRequiredGameColors) - 2, &used);  // the label missing: the stand-in
    CHECK(!used && p[KILN_UI_ROLE_TEXT] == look::neutral()[KILN_UI_ROLE_TEXT]);
    p = look::game(c, (1u << look::kGameColors) - 1 - (1u << look::kOk), &used);  // every one but the check mark
    CHECK(used);
    CHECK(p[KILN_UI_ROLE_PANEL_BG] == kTile);
    CHECK(p[KILN_UI_ROLE_TEXT_MUTED] == kIdle);
    CHECK(p[KILN_UI_ROLE_ACCENT] == kOutline);
    CHECK(p[KILN_UI_ROLE_BORDER] == kTab);
    CHECK(p[KILN_UI_ROLE_HEADER] == kRow);
    CHECK(p[KILN_UI_ROLE_ATTENTION] == kAttention);
    CHECK(p[KILN_UI_ROLE_OK] == look::neutral()[KILN_UI_ROLE_OK]);
    CHECK(look::ch(p[KILN_UI_ROLE_WINDOW_BG], 0) == 230);  // the game look's 0.90
    uint32_t roles[16] = {};
    roles[KILN_UI_ROLE_ACCENT] = 0x11223300u;
    const look::Palette o = look::over(look::ember(), roles, 1u << KILN_UI_ROLE_ACCENT);
    CHECK(o[KILN_UI_ROLE_ACCENT] == 0x112233ffu);  // the theme's R, G, B; the base's alpha
    CHECK(o[KILN_UI_ROLE_TEXT] == look::ember()[KILN_UI_ROLE_TEXT]);
    CHECK(look::clamp_opacity(0.0f) == 0.3f && look::clamp_scale(9.0f) == 2.0f && look::clamp_background(NAN) == 0.55f);
    // font_budget.h
    const uint8_t ttf[16] = {0, 1, 0, 0}, otf[16] = {'O', 'T', 'T', 'O'}, ttc[16] = {'t', 't', 'c', 'f'}, png[16] = {0x89, 'P', 'N', 'G'};
    CHECK(fonts::is_font(ttf, 16) && fonts::is_font(otf, 16) && !fonts::is_font(ttc, 16) && !fonts::is_font(png, 16));
    CHECK(!fonts::is_font(ttf, 8) && !fonts::is_font(nullptr, 100));
    CHECK(fonts::admit(ttf, 16, 0, 0) == fonts::kOk);
    CHECK(fonts::admit(png, 16, 0, 0) == fonts::kNotAFont);
    CHECK(fonts::admit(ttf, fonts::kMaxFontBytes + 1, 0, 0) == fonts::kTooLarge);
    CHECK(fonts::admit(ttf, 16, fonts::kMaxFonts, 0) == fonts::kTooMany);
    CHECK(fonts::admit(ttf, fonts::kMaxFontBytes, 2, fonts::kMaxTotalBytes - fonts::kMaxFontBytes + 1) == fonts::kTooMuch);
}

// ---- images: opaque bounds found at load, trimmed / fitted / part-of-image draws (image_ex, 0.2.0-dev.29.16) ----
struct Quad {
    ImVec2 p0, p1, uv0, uv1;
};
// The last image drawn into the current window: the quad AddImage / ImageButton just wrote (top left, bottom right).
static Quad last_quad() {
    const ImDrawList* dl = ImGui::GetWindowDrawList();
    const int n = dl->VtxBuffer.Size;
    if (n < 4) return {};
    const ImDrawVert& a = dl->VtxBuffer[n - 4];
    const ImDrawVert& c = dl->VtxBuffer[n - 2];
    return {a.pos, c.pos, a.uv, c.uv};
}
static std::vector<uint8_t> icon_px(int w, int h, int x0, int y0, int x1, int y1) {
    std::vector<uint8_t> px(static_cast<size_t>(w) * h * 4, 0);
    for (int y = y0; y < y1; ++y)
        for (int x = x0; x < x1; ++x) {
            uint8_t* p = &px[(static_cast<size_t>(y) * w + x) * 4];
            p[0] = p[1] = p[2] = p[3] = 255;
        }
    return px;
}
// Since 0.2.0-dev.32.16: ImGui's ScaleAllSizes truncates the cursor scale, so below scale 1 (Windows 100 % with Kiln's Size
// at 75 % or 90 %) the software cursor Kiln menus draw had no size. Every look keeps it at least 1, the base look ImGui
// draws the cursor with included; since 32.17 it also retains fractional scales above 1.
static void cursor_scale() {
    KilnUiThemeDef d = theme_def(KILN_UI_STYLE_KILN);
    KilnHandle th = 0;
    CHECK(kui::theme_create(3, &d, &th) == KILN_OK && th != 0);
    for (uint32_t lk : {KILN_UI_LOOK_GAME, KILN_UI_LOOK_KILN, KILN_UI_LOOK_TRANSLUCENT, KILN_UI_LOOK_THEME}) {
        CHECK(set(lk, 0.55f, 1.0f, 1.0f, lk == KILN_UI_LOOK_THEME ? th : 0) == KILN_OK);
        for (float scale : {0.75f, 0.9f}) {
            kui::style_apply_base(scale);  // ui.cpp's apply_style: the display's scale times Kiln's Size
            CHECK(ImGui::GetStyle().MouseCursorScale >= 1.0f);
            frame([&] {
                for (uint32_t s : {KILN_UI_STYLE_GAME, KILN_UI_STYLE_KILN, KILN_UI_STYLE_PLAYER}) {
                    kui::style_push(s);
                    CHECK(ImGui::GetStyle().MouseCursorScale >= 1.0f);
                    kui::style_pop();
                }
                CHECK(kui::theme_push(th));
                CHECK(ImGui::GetStyle().MouseCursorScale >= 1.0f);
                kui::style_pop();
            });
            CHECK(ImGui::GetStyle().MouseCursorScale >= 1.0f);  // the base look ImGui::Render drew the cursor with
        }
    }
    kui::style_apply_base(2.0f);
    CHECK(near(ImGui::GetStyle().MouseCursorScale, 2.0f));  // above 1: the look's scale
    // Since 0.2.0-dev.32.17: no whole-number truncation (ImGui's ScaleAllSizes): a 4K screen's 1.5 drew the cursor at 1,
    // very small (Ugano27); every look's cursor is its scale
    kui::style_apply_base(1.5f);
    CHECK(near(ImGui::GetStyle().MouseCursorScale, 1.5f));
    kui::style_apply_base(1.25f);
    CHECK(near(ImGui::GetStyle().MouseCursorScale, 1.25f));
    frame([&] {
        for (uint32_t s : {KILN_UI_STYLE_KILN, KILN_UI_STYLE_PLAYER}) {
            kui::style_push(s);
            CHECK(near(ImGui::GetStyle().MouseCursorScale, 1.25f));
            kui::style_pop();
        }
    });
    CHECK(set(KILN_UI_LOOK_GAME) == KILN_OK);
    kui::style_apply_base(1.0f);
    CHECK(near(ImGui::GetStyle().MouseCursorScale, 1.0f));  // default 1080p look: unchanged
    CHECK(kui::theme_free(th) == KILN_OK);
}

// A live Windows display-scale change (0.2.0-dev.32.17): input.cpp's window procedure hands WM_DPICHANGED on
// (display_scale.h), vk.cpp works the display's scale out again at the next frame start, and ui.cpp's build_frame rebuilds
// the looks at it before that frame (apply_style -> style_apply_base when the display's scale times Kiln's Size changed).
// Every look follows from that frame, the cursor stays visible, and going through many scales and back leaves no texture
// and no font size behind: the renderer holds one texture (the font atlas) and the atlas's baked sizes stay bounded.
static void display_scale_change() {
    namespace dpi = kui::dpi;
    dpi::Watch watch;
    float display = 1.0f, style_scale = 0.0f;  // vk.cpp's g_dpi, ui.cpp's g_style_scale
    const float user = 1.0f;                   // Kiln's Size
    auto frame_start = [&] {                   // vk.cpp draw() -> refresh_display_scale, then ui.cpp build_frame
        float s = 0;
        if (watch.take(1080.0f, [] { return 96u; }, &s)) display = s;
        if (display * user != style_scale) {
            kui::style_apply_base(display * user);
            style_scale = display * user;
        }
    };
    auto wm_dpichanged = [&](uint32_t d) { dpi::on_message(watch, dpi::kDpiChanged, (uint64_t{d} << 16) | d, [] { return nullptr; }); };
    auto live_textures = [] {
        int n = 0;
        for (ImTextureData* t : ImGui::GetPlatformIO().Textures) n += t->Status != ImTextureStatus_Destroyed;
        return n;
    };
    frame_start();
    CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f));
    // the player sets Windows to 150 %, then 200 %, then back to 100 %: each frame after the message has every look at it
    for (uint32_t d : {144u, 192u, 96u, 120u}) {
        wm_dpichanged(d);
        const float want = d / 96.0f;
        CHECK(!near(ImGui::GetStyle().FontScaleDpi, want));  // not before the frame start
        frame_start();
        CHECK(near(ImGui::GetStyle().FontScaleDpi, want));  // the frame's base look (classic, at the display's scale)
        CHECK(ImGui::GetStyle().MouseCursorScale >= 1.0f);
        frame([&] {
            kui::style_push(KILN_UI_STYLE_KILN);
            CHECK(near(ImGui::GetStyle().FontScaleDpi, want));
            CHECK(near(ImGui::GetStyle().WindowPadding.x, std::trunc(8.0f * want)));  // ImGui's default 8, scaled
            kui::style_pop();
            kui::style_push(KILN_UI_STYLE_GAME);  // the stub game look: twice the scale (skin_game_look above)
            CHECK(near(ImGui::GetStyle().FontScaleDpi, 2.0f * want));
            kui::style_pop();
            kui::style_push(KILN_UI_STYLE_PLAYER);
            CHECK(near(ImGui::GetStyle().FontScaleDpi, 2.0f * want));
            kui::style_pop();
            ImGui::Begin("scaled text");
            ImGui::Text("The quick brown fox at %.2f", want);
            ImGui::End();
        });
        CHECK(near(ImGui::GetStyle().FontScaleDpi, want));
    }
    // no message, no change
    for (int n = 0; n < 3; ++n) {
        frame_start();
        frame();
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.25f));
    }
    // many scales (as a window dragged across monitors at 100 % to 300 %), each drawn for a few frames, then 100 % again
    const int textures_before = live_textures();
    int most_textures = 0, most_baked = 0;
    for (int round = 0; round < 3; ++round)
        for (uint32_t d = 96; d <= 288; d += 6) {
            wm_dpichanged(d);
            for (int n = 0; n < 3; ++n) {
                frame_start();
                frame([&] {
                    ImGui::Begin("scaled text");
                    ImGui::Text("ABCDEFGHIJKLMNOPQRSTUVWXYZ abcdefghijklmnopqrstuvwxyz 0123456789 %u", d);
                    ImGui::End();
                });
            }
            most_textures = std::max(most_textures, live_textures());
            most_baked = std::max(most_baked, ImGui::GetIO().Fonts->Builder->BakedPool.Size);
        }
    wm_dpichanged(96);
    for (int n = 0; n < 4; ++n) {
        frame_start();
        frame();
    }
    CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f));
    CHECK(textures_before == 1 && live_textures() == 1);  // the font atlas only: no texture per scale
    CHECK(most_textures <= 2);                            // a grown atlas's old texture goes the frame after
    CHECK(most_baked < 3 * 33);                           // sizes unused for two frames are dropped when the atlas needs room
    std::printf("style_host_test: display scale: %d live textures at most, %d baked font sizes at most\n", most_textures, most_baked);
    kui::style_apply_base(1.0f);
}

static void images() {
    // A preview's stable UI-image handle is a real record, but stays pixel/texture/descriptor-free and draws nothing.
    // (the registry's counts, image_registry.h: no pixels waiting, no texture made, nothing left dying)
    const kui::imgreg::Stats before = kui::image_stats();
    const KilnHandle preview = kui::image_create_preview(4, 120, 240);
    CHECK(preview != 0 && kui::image_peek(preview).residency == kui::imgreg::Residency::resident &&
          !kui::image_peek(preview).reloadable && kui::image_stats().live == before.live + 1 &&
          kui::image_stats().pending == before.pending);
    uint32_t pw = 0, ph = 0;
    CHECK(kui::image_size(preview, &pw, &ph) && pw == 120 && ph == 240);
    kui::image_preview_resize(preview, 240, 480);
    CHECK(kui::image_size(preview, &pw, &ph) && pw == 240 && ph == 480);
    frame([&] {
        ImGui::Begin("preview");
        const int vertices = ImGui::GetWindowDrawList()->VtxBuffer.Size;
        kui::image_draw(preview, 120, 240);
        CHECK(ImGui::GetWindowDrawList()->VtxBuffer.Size == vertices);
        ImTextureRef texture;
        CHECK(!kui::image_texture(preview, &texture)); // kiln.render's existing path also draws nothing
        ImGui::End();
    });
    CHECK(kui::image_stats().textured == before.textured && kui::image_stats().uploads == before.uploads); // style frame did not try uploading an empty RGBA buffer
    // kiln#167 step 3: once kiln.preview published a target, both paths draw its texture (the overlay's descriptor set)
    kui::g_preview_tex = 0x5E7;
    const int asks = kui::g_preview_asks;
    // the window's draw commands that sample a given texture id (ImGui splits commands per texture)
    const auto sampling = [](ImDrawList* dl, ImTextureID id) {
        int n = 0;
        for (const ImDrawCmd& cmd : dl->CmdBuffer) n += cmd.ElemCount && cmd.GetTexID() == id;
        return n;
    };
    frame([&] {
        ImGui::Begin("preview");
        ImDrawList* dl = ImGui::GetWindowDrawList();
        CHECK(sampling(dl, 0x5E7) == 0);
        kui::image_draw(preview, 120, 240);
        CHECK(sampling(dl, 0x5E7) == 1);
        ImTextureRef texture;
        CHECK(kui::image_texture(preview, &texture) && texture.GetTexID() == 0x5E7 && texture._TexData == nullptr);
        CHECK(kui::image_draw_ex(nullptr, preview, KILN_UI_IMAGE_DRAW_FIT, 60, 60, 0, 0, 0, 0) == false);
        CHECK(sampling(dl, 0x5E7) >= 1 && dl->VtxBuffer.Size >= 8);
        ImGui::End();
    });
    CHECK(kui::g_preview_asks >= asks + 3);
    kui::g_preview_tex = 0;
    CHECK(kui::image_stats().textured == before.textured && kui::image_stats().pending == before.pending);  // still no texture of its own
    const size_t pending = kui::image_stats().dying;
    kui::image_free(preview);
    CHECK(kui::image_stats().dying == pending && kui::image_peek(preview).residency == kui::imgreg::Residency::unknown);
    // kiln.render's render texture (0.2.0-dev.32.14): a record without pixels that draws its capture (render_texture.cpp)
    const KilnHandle captured = kui::image_create_texture(7, 320, 180);
    uint32_t cx = 1, cy = 1, cw = 0, ch = 0;
    CHECK(captured && kui::image_opaque_rect(captured, &cx, &cy, &cw, &ch) && cx == 0 && cy == 0 && cw == 320 && ch == 180);
    frame([&] {
        ImGui::Begin("capture");
        ImTextureRef texture;
        CHECK(!kui::image_texture(captured, &texture));  // nothing captured yet: nothing drawn
        kui::g_capture_tex = 0xCA7;
        CHECK(kui::image_texture(captured, &texture) && texture.GetTexID() == 0xCA7);
        kui::g_capture_tex = 0;
        ImGui::End();
    });
    CHECK(kui::image_stats().textured == before.textured && kui::image_stats().uploads == before.uploads);  // never uploaded
    kui::image_free(captured);
    CHECK(kui::image_stats().dying == pending && kui::image_peek(captured).residency == kui::imgreg::Residency::unknown);
    // a 64 x 64 icon whose art is 32 x 48 at (16, 8); one with no art at all; a PNG-less 37 x 23 opaque one
    const auto art = icon_px(64, 64, 16, 8, 48, 56);
    const KilnHandle icon = kui::image_load_rgba(3, art.data(), 64, 64);
    const auto none = icon_px(20, 10, 0, 0, 0, 0);
    const KilnHandle clear = kui::image_load_rgba(3, none.data(), 20, 10);
    const auto all = icon_px(37, 23, 0, 0, 37, 23);
    const KilnHandle solid = kui::image_load_rgba(3, all.data(), 37, 23);
    CHECK(icon && clear && solid);
    uint32_t x = 9, y = 9, w = 9, h = 9;
    CHECK(kui::image_opaque_rect(icon, &x, &y, &w, &h) && x == 16 && y == 8 && w == 32 && h == 48);  // before upload: any thread
    CHECK(kui::image_opaque_rect(clear, &x, &y, &w, &h) && x == 0 && y == 0 && w == 20 && h == 10);  // nothing opaque: whole
    CHECK(kui::image_opaque_rect(solid, &x, &y, &w, &h) && x == 0 && y == 0 && w == 37 && h == 23);
    CHECK(kui::image_opaque_rect(icon, nullptr, nullptr, nullptr, nullptr));
    CHECK(!kui::image_opaque_rect(0xdead, &x, &y, &w, &h));

    // not uploaded yet: the box is taken, nothing drawn
    frame([&] {
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(600, 700));  // every draw below in view (a clipped one adds no quad)
        ImGui::Begin("images");
        const int before = ImGui::GetWindowDrawList()->VtxBuffer.Size;
        const float y0 = ImGui::GetCursorPosY();
        CHECK(!kui::image_draw_ex(nullptr, icon, KILN_UI_IMAGE_DRAW_TRIM | KILN_UI_IMAGE_DRAW_FIT, 40, 40, 0, 0, 0, 0));
        CHECK(ImGui::GetWindowDrawList()->VtxBuffer.Size == before);
        CHECK(near(ImGui::GetItemRectSize().x, 40) && near(ImGui::GetItemRectSize().y, 40));
        CHECK(ImGui::GetCursorPosY() > y0 + 39);
        ImGui::End();
    });
    frame();  // uploaded at the end of the first frame (the fake backend), ready from here
    CHECK(kui::image_state(icon) == kui::img::kReady);
    frame([&] {
        ImGui::SetNextWindowPos(ImVec2(0, 0));
        ImGui::SetNextWindowSize(ImVec2(600, 700));  // every draw below in view (a clipped one adds no quad)
        ImGui::Begin("images");
        // trimmed and fitted: the art's 32 x 48 into 40 x 40 is 26.67 x 40, centred; only the art's UVs are sampled
        ImVec2 at = ImGui::GetCursorScreenPos();
        CHECK(!kui::image_draw_ex(nullptr, icon, KILN_UI_IMAGE_DRAW_TRIM | KILN_UI_IMAGE_DRAW_FIT, 40, 40, 0.3f, 0.3f, 0.4f, 0.4f));
        Quad q = last_quad();
        CHECK(near(q.uv0.x, 0.25f) && near(q.uv0.y, 0.125f) && near(q.uv1.x, 0.75f) && near(q.uv1.y, 0.875f));
        CHECK(near(q.p0.x - at.x, 20 / 3.f, 0.01f) && near(q.p0.y - at.y, 0) && near(q.p1.x - q.p0.x, 80 / 3.f, 0.01f) &&
              near(q.p1.y - q.p0.y, 40));
        CHECK(near(ImGui::GetItemRectSize().x, 40) && near(ImGui::GetItemRectSize().y, 40));  // the whole box is the item
        // trimmed, not fitted: stretched over the box
        at = ImGui::GetCursorScreenPos();
        kui::image_draw_ex(nullptr, icon, KILN_UI_IMAGE_DRAW_TRIM, 40, 40, 0, 0, 0, 0);
        q = last_quad();
        CHECK(near(q.p0.x, at.x) && near(q.p1.x - q.p0.x, 40) && near(q.p1.y - q.p0.y, 40) && near(q.uv0.x, 0.25f));
        // trimmed without a size: the art's own pixels
        kui::image_draw_ex(nullptr, icon, KILN_UI_IMAGE_DRAW_TRIM, 0, 0, 0, 0, 0, 0);
        CHECK(near(ImGui::GetItemRectSize().x, 32) && near(ImGui::GetItemRectSize().y, 48));
        // no flags, no UVs: the whole image over the box, as image does
        kui::image_draw_ex(nullptr, icon, 0, 40, 40, 0, 0, 0, 0);
        q = last_quad();
        CHECK(near(q.uv0.x, 0) && near(q.uv0.y, 0) && near(q.uv1.x, 1) && near(q.uv1.y, 1) && near(q.p1.x - q.p0.x, 40));
        // a source rectangle: the top-left quarter, at its own size (32 x 32)
        kui::image_draw_ex(nullptr, icon, 0, 0, 0, 0, 0, 0.5f, 0.5f);
        q = last_quad();
        CHECK(near(q.uv1.x, 0.5f) && near(q.uv1.y, 0.5f) && near(q.p1.x - q.p0.x, 32) && near(q.p1.y - q.p0.y, 32));
        // flipped
        kui::image_draw_ex(nullptr, icon, 0, 16, 16, 1, 0, 0, 1);
        q = last_quad();
        CHECK(near(q.uv0.x, 1) && near(q.uv1.x, 0) && near(q.p1.x - q.p0.x, 16));
        // nothing opaque: trimming draws it whole
        kui::image_draw_ex(nullptr, clear, KILN_UI_IMAGE_DRAW_TRIM | KILN_UI_IMAGE_DRAW_FIT, 40, 40, 0, 0, 0, 0);
        q = last_quad();
        CHECK(near(q.uv0.x, 0) && near(q.uv1.x, 1) && near(q.uv1.y, 1) && near(q.p1.x - q.p0.x, 40) && near(q.p1.y - q.p0.y, 20));
        // a button: the image fitted inside the frame of a 40 x 40 image button
        const ImVec2 pad = ImGui::GetStyle().FramePadding;
        at = ImGui::GetCursorScreenPos();
        CHECK(!kui::image_draw_ex("##trimmed", icon, KILN_UI_IMAGE_DRAW_TRIM | KILN_UI_IMAGE_DRAW_FIT, 40, 40, 0, 0, 0, 0));
        q = last_quad();
        CHECK(near(ImGui::GetItemRectSize().x, 40 + 2 * pad.x) && near(ImGui::GetItemRectSize().y, 40 + 2 * pad.y));
        CHECK(near(q.uv0.x, 0.25f) && near(q.p0.x - at.x, pad.x + 20 / 3.f, 0.01f) && near(q.p1.y - q.p0.y, 40));
        CHECK(near(ImGui::GetStyle().FramePadding.x, pad.x));  // popped
        // GitHub issue #138 (0.2.0-dev.31): Kiln.Ui draws an item icon's button scrolled out of its window with the
        // placeholder instead of the icon. An image button's place is the image's box plus the frame padding whatever image
        // it shows, shown or clipped, plain or trimmed, at any padding (the UI scale): the same rectangle and the same advance
        // as the icon's own button. A Dummy of the box (a clipped one before) was smaller by the padding.
        for (const float k : {1.0f, 2.0f}) {
            ImGui::PushStyleVar(ImGuiStyleVar_FramePadding, ImVec2(pad.x * k, pad.y * k));
            const ImVec2 kp = ImGui::GetStyle().FramePadding;
            struct Took {
                ImVec2 size;
                float advance;
            };
            auto took = [](auto draw) {
                const float y = ImGui::GetCursorPosY();
                draw();
                return Took{ImGui::GetItemRectSize(), ImGui::GetCursorPosY() - y};
            };
            const Took shown = took([&] { kui::image_button("##icon138", icon, 40, 40); });
            const Took other = took([&] { kui::image_button("##ph138", solid, 40, 40); });
            const Took trimmed = took([&] { kui::image_draw_ex("##trim138", solid, KILN_UI_IMAGE_DRAW_TRIM | KILN_UI_IMAGE_DRAW_FIT, 40, 40, 0, 0, 0, 0); });
            const Took dummy = took([&] { ImGui::Dummy(ImVec2(40, 40)); });
            CHECK(near(shown.size.x, 40 + 2 * kp.x) && near(shown.size.y, 40 + 2 * kp.y));
            CHECK(near(other.size.x, shown.size.x) && near(other.size.y, shown.size.y) && near(other.advance, shown.advance));
            CHECK(near(trimmed.size.x, shown.size.x) && near(trimmed.size.y, shown.size.y) && near(trimmed.advance, shown.advance));
            CHECK(kp.y <= 0 || dummy.advance < shown.advance - 1);
            // clipped (far below the window): nothing drawn, the same advance
            ImGui::SetCursorPosY(ImGui::GetCursorPosY() + 5000);
            const int vtx = ImGui::GetWindowDrawList()->VtxBuffer.Size;
            const Took clipped = took([&] { kui::image_button("##clip138", solid, 40, 40); });
            CHECK(ImGui::GetWindowDrawList()->VtxBuffer.Size == vtx);
            CHECK(near(clipped.advance, shown.advance));
            ImGui::SetCursorPosY(0);
            ImGui::PopStyleVar();
        }
        // no such image: nothing at all
        const int before = ImGui::GetWindowDrawList()->VtxBuffer.Size;
        CHECK(!kui::image_draw_ex(nullptr, 0xdead, KILN_UI_IMAGE_DRAW_TRIM, 40, 40, 0, 0, 0, 0));
        CHECK(!kui::image_draw_ex("##gone", 0xdead, 0, 40, 40, 0, 0, 0, 0));
        CHECK(ImGui::GetWindowDrawList()->VtxBuffer.Size == before);
        ImGui::End();
    });
    kui::image_free(icon);
    kui::image_free(clear);
    kui::image_free(solid);
    CHECK(!kui::image_opaque_rect(icon, &x, &y, &w, &h));
    frame();
    frame();
}

// image_decode_png (kiln.render's texture_set_png) on real PNG bytes: whole, cut, damaged, and one that holds less than it
// says. The writer uses stored blocks and leaves the checksums at 0, which stb does not read.
static std::vector<uint8_t> stored_png(uint32_t w, uint32_t h, uint32_t rows) {
    std::vector<uint8_t> raw, z{0x78, 0x01}, out{0x89, 'P', 'N', 'G', '\r', '\n', 0x1a, '\n'};
    for (uint32_t y = 0; y < rows; ++y) {
        raw.push_back(0);
        for (uint32_t x = 0; x < w; ++x) raw.insert(raw.end(), {uint8_t(x), uint8_t(y), 7, uint8_t(200 + x)});
    }
    const uint16_t n = static_cast<uint16_t>(raw.size()), inv = static_cast<uint16_t>(~n);
    z.insert(z.end(), {1, uint8_t(n), uint8_t(n >> 8), uint8_t(inv), uint8_t(inv >> 8)});
    z.insert(z.end(), raw.begin(), raw.end());
    z.insert(z.end(), 4, 0);
    const auto be = [&](uint32_t v) { out.insert(out.end(), {uint8_t(v >> 24), uint8_t(v >> 16), uint8_t(v >> 8), uint8_t(v)}); };
    const auto chunk = [&](const char* id, const std::vector<uint8_t>& d) {
        be(static_cast<uint32_t>(d.size()));
        out.insert(out.end(), id, id + 4);
        out.insert(out.end(), d.begin(), d.end());
        be(0);
    };
    chunk("IHDR", {uint8_t(w >> 24), uint8_t(w >> 16), uint8_t(w >> 8), uint8_t(w), uint8_t(h >> 24), uint8_t(h >> 16), uint8_t(h >> 8),
                   uint8_t(h), 8, 6, 0, 0, 0});
    chunk("IDAT", z);
    chunk("IEND", {});
    return out;
}

static void decodes_pngs() {
    std::vector<uint8_t> px;
    uint32_t w = 0, h = 0;
    const auto decode = [&](const std::vector<uint8_t>& f) { return kui::image_decode_png(f.data(), f.size(), &px, &w, &h); };
    const auto good = stored_png(5, 3, 3);
    CHECK(decode(good) && w == 5 && h == 3 && px.size() == 60);
    CHECK(px[(2 * 5 + 4) * 4] == 4 && px[(2 * 5 + 4) * 4 + 1] == 2 && px[(2 * 5 + 4) * 4 + 2] == 7 && px[(2 * 5 + 4) * 4 + 3] == 204);
    CHECK(!decode(stored_png(5, 3, 1)));          // says 5 x 3 and holds one row
    CHECK(!decode(stored_png(16384, 16384, 0)));  // says 16384 x 16384 and holds nothing
    CHECK(!decode(stored_png(16385, 1, 0)));
    for (size_t n = 0; n < good.size() - 12; ++n) CHECK(!decode({good.begin(), good.begin() + static_cast<std::ptrdiff_t>(n)}) || px.size() == 60);
    for (size_t i = 0; i < good.size(); ++i) {  // any damaged byte: refused or read, never past a buffer (ASan)
        auto bad = good;
        bad[i] ^= 0xFF;
        const bool ok = decode(bad);
        CHECK(!ok || px.size() == size_t{w} * h * 4);
    }
    CHECK(!kui::image_decode_png(nullptr, 100, &px, &w, &h) && !decode({}));
}

int main() {
    decodes_pngs();
    pure();
    button_contrast();

    // Named styles are read with the palette on that same worker, never from the frame callback.
    const size_t style_at[] = {0, 0x118cc, 0x11efc, 0x12004, 0x11f54, 0x1197c, 0x11d44, 0x1155c, 0x11e4c};
    auto put_float = [](size_t at, float v) { std::memcpy(g_bundle.data() + at, &v, 4); };
    put_float(0x10b9c, 18); put_float(0x10bb8, 46);
    for (uint32_t id = 1; id <= 8; ++id) {
        const size_t at = style_at[id];
        std::memset(g_bundle.data() + at + 8, 1, 8);
        put_float(at + 0x20, 99); put_float(at + 0x24, 0.125f);
        g_bundle[at + 0x28] = 1; g_bundle[at + 0x2a] = 1;
        put_color(at + 0x2c, 0x12345678u);
        g_bundle[at + 0x34] = 1; put_color(at + 0x38, 0xaabbccddu);
        g_bundle[at + 0x44] = 1; put_color(at + 0x48, 0x22334455u);
        put_float(at + 0x50, 2); put_float(at + 0x54, -3);
    }
    g_bundle[style_at[KILN_TEXT_STYLE_MAP_LABEL] + 13] = 0; // inactive fill is white

    put_color(0x100 + 0x10, kLabel);
    put_color(0x100 + 0x18, kIdle);
    put_color(0x100 + 0x20, kTile);
    put_color(0x100 + 0x28, kWidget);
    put_color(0x100 + 0x30, kTab);
    put_color(0x100 + 0x38, kOutline);
    put_color(0x100 + 0x40, kRow);
    put_color(0x300 + 0x0, kAttention);
    put_color(0x300 + 0x8, kWarning);
    g_types.header = {sizeof g_types, KILN_TYPES_VERSION};
    g_types.type_by_name = &ty_by_name;
    g_types.type_info = &ty_info;
    g_types.type_field = &ty_field;
    g_assets.header = {sizeof g_assets, KILN_ASSETS_VERSION};
    g_assets.resource_list = &as_list;
    g_assets.resource_read = &as_read;
    g_kapi.size = sizeof g_kapi;
    g_kapi.service = &k_service;
    kui::g_api = &g_kapi;

    IMGUI_CHECKVERSION();
    ImGui::CreateContext();
    ImGuiIO& io = ImGui::GetIO();
    io.IniFilename = nullptr;
    io.BackendFlags |= ImGuiBackendFlags_RendererHasTextures;
    io.DisplaySize = ImVec2(1280, 720);
    io.DeltaTime = 1.0f / 60;
    io.Fonts->AddFontDefault();
    kui::style_apply_base(1.0f);

    // before the read: the neutral stand-in, never ember
    KilnUiLookInfo i = info();
    CHECK(i.look == KILN_UI_LOOK_GAME && i.role_count == KILN_UI_ROLE_COUNT);
    CHECK(i.roles[KILN_UI_ROLE_ACCENT] == look::neutral()[KILN_UI_ROLE_ACCENT]);
    CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], look::neutral()[KILN_UI_ROLE_ACCENT]));
    // the first frame asks for the game's data; the bundle is not listed yet, so the stand-in stays and kiln.ui asks again
    // 5 s later; then the colours arrive (the font does not exist here: logged, system font)
    for (int n = 0; n < 20; ++n) {
        frame();
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    CHECK(!info().game_colors && g_lists.load() == 1);
    for (uint32_t id = 1; id <= 8; ++id) CHECK(!kui::style_text(id).available);
    for (int n = 0; n < 2000 && !info().game_colors; ++n) {
        frame();
        std::this_thread::sleep_for(std::chrono::milliseconds(5));
    }
    CHECK(g_lists.load() == 2);  // asked twice in all
    i = info();
    CHECK(i.game_colors == 1 && i.game_font == 0);
    CHECK(i.roles[KILN_UI_ROLE_ACCENT] == kOutline);
    CHECK(i.roles[KILN_UI_ROLE_PANEL_BG] == kTile);
    CHECK(i.roles[KILN_UI_ROLE_TEXT] == look::with_alpha(look::scaled(kLabel, 0.933f, 0.918f, 0.886f), 0xFF));
    CHECK(i.roles[KILN_UI_ROLE_WARNING] == kWarning);
    CHECK(i.roles[KILN_UI_ROLE_OK] == look::neutral()[KILN_UI_ROLE_OK]);
    CHECK(!kui::style_text(0).available && !kui::style_text(9).available);
    for (uint32_t id = 1; id <= 8; ++id) {
        const auto& st = kui::style_text(id);
        CHECK(st.available && st.bold && st.uppercase && st.outline && st.shadow);
        CHECK(near(st.size_units, id == 1 || id == 8 ? 18 : id == 6 ? 46 : 99));
        CHECK(st.fill == (id == KILN_TEXT_STYLE_MAP_LABEL ? 0xffffffffu : 0x12345678u));
        CHECK(st.outline_color == 0xaabbccddu && st.shadow_color == 0x22334455u);
    }
    CHECK(g_lists == 2); // reading cached styles does not do resource I/O
    // Paths really are reflected: move a style and the contextual sizes, then decode a fresh worker result.
    const auto original_bundle = g_bundle;
    tBundle.fields.back().offset += 0x100;
    std::memmove(g_bundle.data() + 0x11f4c, g_bundle.data() + 0x11e4c, 88); // shifted HINT
    tFontSizes.fields[0].offset = 0x10; put_float(0x10ba0, 19);
    kui::load_game_colors();
    CHECK(kui::g_colors_state == 2 && near(kui::style_text(8).size_units, 18)); // worker cannot alter the published cache
    frame();
    CHECK(near(kui::style_text(8).size_units, 19));
    tBundle.fields.back().offset -= 0x100;
    tFontSizes.fields[0].offset = 0xc;
    g_bundle = original_bundle;
    kui::load_game_colors(); frame();
    CHECK(near(kui::style_text(8).size_units, 18));
    frame([] {
        // windows that push nothing: the player's look (the game's)
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], kOutline));
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_Border], kTab));
    });
    frame([] {
        // the frame's base look is the classic one at the DPI scale, as before 0.2.0-dev.32.2: what Ui.Frame drawing, a mod's
        // Ui.Scale outside its windows and a native plugin's window that pushes nothing get. The game look (the stand-in's
        // twice the DPI scale and its own text size) only where it is pushed.
        const float base_px = ImGui::GetFontSize();
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f));
        kui::style_push(KILN_UI_STYLE_PLAYER);
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 2.0f) && near(ImGui::GetFontSize(), 50.0f));
        kui::style_pop();
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f) && near(ImGui::GetFontSize(), base_px));
        kui::style_push(KILN_UI_STYLE_GAME);
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 2.0f));
        kui::style_pop();
        // the classic looks: at the DPI scale and the text size they are pushed at, the game's colours
        kui::style_push_classic(KILN_UI_STYLE_PLAYER);
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f) && near(ImGui::GetFontSize(), base_px));
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], kOutline));
        kui::style_pop();
        kui::style_push_classic(KILN_UI_STYLE_GAME);
        CHECK(near(ImGui::GetStyle().FontScaleDpi, 1.0f) && near(ImGui::GetFontSize(), base_px));
        kui::style_pop();
        CHECK(kui::style_depth() == 0);
    });

    // ember
    CHECK(set(KILN_UI_LOOK_KILN) == KILN_OK);
    frame([] {
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_WindowBg], 0x0f0d0cffu));
        CHECK(near(ImGui::GetStyle().WindowRounding, 8.0f));
        kui::style_push(KILN_UI_STYLE_GAME);  // a window that asks for the game's look still gets it
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], kOutline));
        KilnUiLookInfo in{};
        in.size = sizeof in;
        kui::look_info(&in);
        CHECK(in.roles[KILN_UI_ROLE_ACCENT] == kOutline && in.look == KILN_UI_LOOK_KILN);  // the pushed look's palette
        kui::style_pop();
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_WindowBg], 0x0f0d0cffu));
    });
    CHECK(info().roles[KILN_UI_ROLE_ACCENT] == look::ember()[KILN_UI_ROLE_ACCENT]);

    // translucent: the windows at the background opacity, pop-ups readable
    CHECK(set(KILN_UI_LOOK_TRANSLUCENT, 0.3f) == KILN_OK);
    frame([] {
        CHECK(near(ImGui::GetStyle().Colors[ImGuiCol_WindowBg].w, 0.3f));
        CHECK(ImGui::GetStyle().Colors[ImGuiCol_PopupBg].w >= look::kMinPopupAlpha - 0.001f);
        CHECK(ImGui::GetStyle().Colors[ImGuiCol_ChildBg].w < 0.45f);
        kui::style_push(KILN_UI_STYLE_PLAYER);
        CHECK(near(ImGui::GetStyle().Colors[ImGuiCol_WindowBg].w, 0.3f));
        kui::style_pop();
    });
    CHECK(look::ch(info().roles[KILN_UI_ROLE_WINDOW_BG], 0) == 77);

    // opacity, scale and their clamps
    CHECK(set(KILN_UI_LOOK_GAME, 0.55f, 0.5f, 1.25f) == KILN_OK);
    CHECK(near(kui::user_scale(), 1.25f));
    frame([] {
        CHECK(near(ImGui::GetStyle().Alpha, 0.5f));
        CHECK(kui_draw::col(0xffffff80u) >> IM_COL32_A_SHIFT == 64);  // immediate drawing follows the opacity
    });
    CHECK(set(KILN_UI_LOOK_GAME, 0.55f, 0.0f, 9.0f) == KILN_OK);
    i = info();
    CHECK(near(i.opacity, 0.3f) && near(i.scale, 2.0f));
    CHECK(set(77) == KILN_OK && info().look == KILN_UI_LOOK_GAME);  // an unknown look: the game's
    KilnUiLook small{};
    small.size = 8;
    CHECK(kui::look_set(&small) == KILN_ERR_INVALID_ARGUMENT && kui::look_set(nullptr) == KILN_ERR_INVALID_ARGUMENT);
    CHECK(set(KILN_UI_LOOK_GAME) == KILN_OK);

    // themes: refusals
    KilnHandle h = 0;
    KilnUiThemeDef bad = theme_def(7);
    CHECK(kui::theme_create(1, &bad, &h) == KILN_ERR_INVALID_ARGUMENT);
    bad = theme_def(KILN_UI_STYLE_GAME);
    bad.rounding = NAN;
    CHECK(kui::theme_create(1, &bad, &h) == KILN_ERR_INVALID_ARGUMENT);
    bad = theme_def(KILN_UI_STYLE_GAME);
    bad.size = 16;
    CHECK(kui::theme_create(1, &bad, &h) == KILN_ERR_INVALID_ARGUMENT);
    // a game-based theme with an accent, a title colour, a spacing, rounding and a background
    KilnUiThemeDef d = theme_def(KILN_UI_STYLE_GAME);
    d.role_mask = (1u << KILN_UI_ROLE_ACCENT) | (1u << KILN_UI_ROLE_HEADER) | (1u << KILN_UI_ROLE_BUTTON);
    d.roles[KILN_UI_ROLE_BUTTON] = 0x243155ffu;
    d.roles[KILN_UI_ROLE_ACCENT] = 0x7fd4ff00u;
    d.roles[KILN_UI_ROLE_HEADER] = 0x275788ffu;
    d.color_mask = 1ull << KILN_UI_COLOR_TITLE_BG;
    d.colors[KILN_UI_COLOR_TITLE_BG] = 0x102030ffu;
    d.var_mask = 1u << KILN_UI_VAR_ITEM_SPACING;
    d.vars[KILN_UI_VAR_ITEM_SPACING][0] = 5;
    d.vars[KILN_UI_VAR_ITEM_SPACING][1] = 4;
    d.rounding = 6;
    d.background = 0.7f;
    KilnHandle frost = 0;
    CHECK(kui::theme_create(1, &d, &frost) == KILN_OK && frost != 0);
    CHECK(set(KILN_UI_LOOK_GAME, 0.55f, 1.0f, 1.5f) == KILN_OK);
    kui::style_apply_base(1.5f);  // ui.cpp does this when the scale changes
    frame([&] {
        const ImVec4 before = ImGui::GetStyle().Colors[ImGuiCol_CheckMark];
        CHECK(kui_draw::t_push_theme(frost));
        CHECK(kui::style_depth() == 1);
        const ImGuiStyle& st = ImGui::GetStyle();
        CHECK(same(st.Colors[ImGuiCol_CheckMark], 0x7fd4ffffu));
        CHECK(same(st.Colors[ImGuiCol_Button], 0x243155ffu) && near(st.Colors[ImGuiCol_Button].w, 0.85f));
        CHECK(same(st.Colors[ImGuiCol_ButtonActive], 0x7fd4ffffu));
        CHECK(same(st.Colors[ImGuiCol_ButtonHovered], 0x275788ffu) && near(st.Colors[ImGuiCol_ButtonHovered].w, 0.90f));
        CHECK(same(st.Colors[ImGuiCol_TitleBg], 0x102030ffu));
        CHECK(near(st.ItemSpacing.x, 7.5f) && near(st.ItemSpacing.y, 6.0f));
        CHECK(near(st.WindowRounding, 9.0f) && near(st.FrameRounding, 9.0f));
        CHECK(near(st.Colors[ImGuiCol_WindowBg].w, 0.7f));
        CHECK(same(st.Colors[ImGuiCol_Border], kTab));  // roles it does not set stay the game's
        KilnUiLookInfo in{};
        in.size = sizeof in;
        kui::look_info(&in);
        CHECK(in.roles[KILN_UI_ROLE_ACCENT] == 0x7fd4ffffu);
        kui::style_pop();
        CHECK(kui::style_depth() == 0);
        CHECK(near(ImGui::GetStyle().Colors[ImGuiCol_CheckMark].x, before.x));
        CHECK(!kui_draw::t_push_theme(123456));  // no such theme: nothing pushed
        CHECK(kui::style_depth() == 0);
        kui_draw::t_push_theme(frost);  // left on: the frame's end takes it off
    });
    CHECK(kui::style_depth() == 0);
    CHECK(!kui_draw::t_push_theme(frost));  // outside a frame: nothing
    // an ember-based theme
    KilnUiThemeDef e = theme_def(KILN_UI_STYLE_KILN);
    e.role_mask = 1u << KILN_UI_ROLE_ACCENT;
    e.roles[KILN_UI_ROLE_ACCENT] = 0x30ff6000u;
    e.color_mask = 1ull << KILN_UI_COLOR_BUTTON_ACTIVE;
    e.colors[KILN_UI_COLOR_BUTTON_ACTIVE] = 0x185534ffu;
    KilnHandle ember_green = 0;
    CHECK(kui::theme_create(1, &e, &ember_green) == KILN_OK);
    frame([&] {
        CHECK(kui::theme_push(ember_green));
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], 0x30ff60ffu));
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_ButtonActive], 0x185534ffu));
        CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_WindowBg], 0x0f0d0cffu));
        kui::style_pop();
    });
    // default-role themes on both bases keep readable plain buttons even at transparent background
    for (uint32_t base : {KILN_UI_STYLE_GAME, KILN_UI_STYLE_KILN}) {
        KilnUiThemeDef def = theme_def(base);
        def.background = 0.0f;
        KilnHandle th = 0;
        CHECK(kui::theme_create(1, &def, &th) == KILN_OK && th != 0);
        frame([&] {
            CHECK(kui::theme_push(th));
            check_buttons(base == KILN_UI_STYLE_KILN ? "ember theme pushed" : "game theme pushed", ImGui::GetStyle());
            kui::style_pop();
        });
        CHECK(kui::theme_free(th) == KILN_OK);
    }
    // the player picks the theme; it goes when freed
    CHECK(set(KILN_UI_LOOK_THEME, 0.55f, 1.0f, 1.0f, frost) == KILN_OK);
    frame([] { CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], 0x7fd4ffffu)); });
    i = info();
    CHECK(i.look == KILN_UI_LOOK_THEME && i.theme == frost && i.roles[KILN_UI_ROLE_ACCENT] == 0x7fd4ffffu);
    CHECK(kui::theme_free(frost) == KILN_OK && kui::theme_free(frost) == KILN_ERR_NOT_FOUND);
    frame([] { CHECK(same(ImGui::GetStyle().Colors[ImGuiCol_CheckMark], kOutline)); });
    i = info();
    CHECK(i.look == KILN_UI_LOOK_GAME && i.theme == 0);
    CHECK(kui::theme_free(ember_green) == KILN_OK);

    // mod fonts
    const uint8_t png[64] = {0x89, 'P', 'N', 'G'};
    CHECK(kui::font_load(1, png, sizeof png) == 0);
    std::vector<uint8_t> ttf;
    for (const char* path : {"/usr/share/fonts/TTF/DejaVuSans.ttf", "/usr/share/fonts/truetype/dejavu/DejaVuSans.ttf",
                             "/usr/share/fonts/noto/NotoSans-Regular.ttf"}) {
        std::ifstream f(path, std::ios::binary);
        if (f) {
            ttf.assign(std::istreambuf_iterator<char>(f), {});
            break;
        }
    }
    if (ttf.size() > 1024 && ttf.size() < fonts::kMaxTotalBytes / fonts::kMaxFonts) {
        std::vector<KilnHandle> hs;
        for (size_t k = 0; k < fonts::kMaxFonts; ++k) hs.push_back(kui::font_load(2, ttf.data(), ttf.size()));
        CHECK(std::all_of(hs.begin(), hs.end(), [](KilnHandle x) { return x != 0; }));
        CHECK(kui::font_load(2, ttf.data(), ttf.size()) == 0);  // the ninth: refused
        CHECK(!kui::style_push_font_handle(hs[0]));  // not in the atlas before the next frame
        frame([&] {
            CHECK(kui_draw::t_push_font_handle(hs[0]));
            CHECK(ImGui::GetFont() != ImGui::GetIO().Fonts->Fonts[0]);
            kui_draw::t_pop_font();
            CHECK(kui_draw::t_push_font_handle(hs[1]));  // left on: v3_frame_end takes it off
        });
        // a theme with a font: its windows' text
        KilnUiThemeDef fd = theme_def(KILN_UI_STYLE_KILN);
        fd.font = hs[2];
        KilnHandle ft = 0;
        CHECK(kui::theme_create(2, &fd, &ft) == KILN_OK);
        frame([&] {
            CHECK(kui::theme_push(ft));
            CHECK(ImGui::GetFont() == kui::mod_font(hs[2]));
            CHECK(kui::style_push_font(KILN_UI_FONT_DEFAULT));  // the current look's font
            CHECK(ImGui::GetFont() == kui::mod_font(hs[2]));
            ImGui::PopFont();
            kui::style_pop();
        });
        for (KilnHandle x : hs) kui::font_free(x);
        frame();
        frame([&] { CHECK(!kui_draw::t_push_font_handle(hs[0])); });
        CHECK(kui::font_load(2, ttf.data(), ttf.size()) != 0);  // room again
        kui::theme_free(ft);
    } else {
        std::printf("style_host_test: no system TTF found: the atlas part of the font checks is skipped\n");
    }

    cursor_scale();
    display_scale_change();
    images();

    // Draw scopes close windows before Kiln.Ui restores a mod's leaked Look records. ImGui's End() may already pop
    // the font belonging to a leaked Look inside that window; restoring the record must not pop Kiln's outer font.
    kui::imerr::configure(*GImGui);
    frame([] {
        kui::style_push(KILN_UI_STYLE_KILN);  // Kiln's look around the mod callback
        ImGui::Begin("Kiln look host");
        const int fonts = GImGui->FontStack.Size;
        ImFont* font = ImGui::GetFont();
        const float font_size = ImGui::GetFontSize();
        const size_t looks = kui::style_depth();
        const uint64_t scope = kui::imerr::scope_begin(7);
        ImGui::Begin("Mod leaked look window");
        kui::style_push(KILN_UI_STYLE_GAME);  // the mod leaves both Looks and its window open
        const uint32_t roles[16]{};
        kui::style_push_custom(ImGui::GetStyle(), ImGui::GetFont(), 37.0f, roles);
        kui::imerr::scope_end(scope);
        CHECK(GImGui->FontStack.Size == fonts);  // End() recovered both mod fonts
        kui::style_pop();  // UiDraw.RestoreLooks after UiModCalls.Invoke
        kui::style_pop();
        CHECK(kui::style_depth() == looks);
        CHECK(GImGui->FontStack.Size == fonts);
        CHECK(ImGui::GetFont() == font);
        CHECK(near(ImGui::GetFontSize(), font_size));
        ImGui::End();
        kui::style_pop();
    });

    ImGui::DestroyContext();
    std::printf("style_host_test: %d checks, %d failed\n", g_checks, g_fail);
    return g_fail ? 1 : 0;
}
