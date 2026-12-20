// SPDX-License-Identifier: MIT
// kiln.ui.theme's names for the game's UI art and sounds: each KILN_UI_ART_* and KILN_UI_SOUND_* is a field of the game's
// UI configuration (keen::FbUiBundle), found at run time through the game's reflection by its path, never by a fixed
// resource id (game_art.cpp reads them). Pure tables and the decoding of what a field holds; tests/theme_test.cpp checks
// them. The paths are the game's own field names (docs: the reference pack's INDEX.md); nothing of the art is here.
#pragma once
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <string>
#include <string_view>

#include "services/kiln_ui_theme.h"

namespace kui::art {

// KILN_UI_ART_* -> the configuration's field (a keen::UiTexture or keen::UiNineSliceTexture: `.image` holds the texture's
// reference, `.border` a nine-slice texture's borders).
inline constexpr const char* kArtPaths[KILN_UI_ART_COUNT] = {
    "menu.fancyBox.frameFull",
    "menu.fancyBox.frame",
    "menu.fancyBox.frameFullSimple",
    "menu.fancyBox.frameTopMinimal",
    "menu.fancyBox.backgroundShape",
    "menu.fancyBox.backgroundShapeFrameFull",
    "menu.fancyBox.backgroundPattern",
    "menu.button.standalone.background",
    "menu.button.standalone.backGlow",
    "menu.button.standalone.ornament",
    "menu.button.standalone.backgroundDestructive",
    "menu.button.standaloneSmall.background",
    "menu.button.standaloneSmall.backGlow",
    "menu.button.standaloneSmall.backgroundDestructive",
    "menu.toggle.toggleOn",
    "menu.toggle.toggleOff",
    "menu.toggle.backGlow",
    "menu.button.sliderKnob",
    "menu.settings.sliderWidgetVerticalLine",
    "menu.scrollbar.slider",
    "menu.scrollbar.range",
    "menu.tabHighlight",
    "menu.topTabBackground",
    "preGame.mainMenuEntryHighlightBackground",
    "primitives.gradients.alphaToRight",
    "primitives.gradients.alphaToBottom",
    "primitives.boxInnerGlow",
    "primitives.glowBoxSmall",
    "primitives.glowBoxLarge",
    "primitives.separatorLineHorizontal",
    "primitives.separatorLineHorizontalLeftHeavy",
    "primitives.separatorLineHorizontalThinConstant",
    "primitives.separatorLineVertical",
    "primitives.roundedBoxSmall",
    "primitives.roundedBoxSmallOutline",
    "primitives.circle",
    "primitives.circleOutline",
    "primitives.diamond",
    "primitives.triangle",
    "primitives.circleSoftGlow",
    "itemSlot.backpack.shapeBase",
    "itemSlot.backpack.outline",
    "menu.basicWidgetBackground",
    "menu.basicWidgetHighlightOutline",
    "hud.headlineBackground",
    "menu.loadingBar.background",
    "menu.loadingBar.bar",
    "inputAssets.holdProgressRange",
    "inputAssets.holdProgressFill",
    "itemSlot.properties.isNew",
};

// KILN_UI_SOUND_* -> the configuration's sound event (a keen::SoundContainerReference: the container's GUID).
inline constexpr const char* kSoundPaths[KILN_UI_SOUND_COUNT] = {
    "sounds.menu.mouseHover",
    "sounds.menu.highlightChange",
    "sounds.menu.mouseClickGeneric",
    "sounds.menu.entryTrigger",
    "sounds.menu.back",
    "sounds.menu.entryCancel",
    "sounds.menu.entryTriggerFailed",
    "sounds.menu.open",
    "sounds.menu.close",
    "sounds.menu.tabChange",
    "sounds.menu.columnChange",
    "sounds.menu.settingWidgetToggle",
    "sounds.menu.sliderValueChange",
    "sounds.events.menuUpdateNotification",
    "sounds.menu.textEnter",
    "sounds.menu.textDelete",
    "sounds.menu.sideMenuFadeIn",
    "sounds.menu.sideMenuFadeOut",
};

// The game's controller glyphs: inputAssets.gamepadButtons.<family>.<button> (KILN_UI_PAD_FAMILY x KILN_UI_PAD_*).
inline constexpr const char* kPadFamilies[KILN_UI_PAD_FAMILY_COUNT] = {"xbox", "playstation", "nintendoSwitch"};  // 1..3
inline constexpr const char* kPadButtons[KILN_UI_PAD_BUTTON_COUNT] = {
    "faceBottom", "faceRight", "faceLeft", "faceTop", "shoulderLeftUpper", "shoulderRightUpper", "shoulderLeftLower",
    "shoulderRightLower", "systemLeft", "systemRight", "dpad", "dpadUp", "dpadDown", "dpadLeft", "dpadRight", "dpadVertical",
    "dpadHorizontal", "leftStick", "leftStickPress", "leftStickDirectionalVertical", "leftStickDirectionalHorizontal",
    "rightStick", "rightStickPress", "rightStickDirectionalVertical", "rightStickDirectionalHorizontal",
};
// family: KILN_UI_PAD_XBOX..SWITCH (1..3); empty for anything else (KILN_UI_PAD_CURRENT is resolved by the caller). The
// paths are made once.
inline std::string_view pad_path(uint32_t family, uint32_t button) {
    static const auto paths = [] {
        std::array<std::string, size_t(KILN_UI_PAD_FAMILY_COUNT) * size_t(KILN_UI_PAD_BUTTON_COUNT)> p;
        for (uint32_t f = 0; f < KILN_UI_PAD_FAMILY_COUNT; ++f)
            for (uint32_t b = 0; b < KILN_UI_PAD_BUTTON_COUNT; ++b)
                p[f * KILN_UI_PAD_BUTTON_COUNT + b] = std::string("inputAssets.gamepadButtons.") + kPadFamilies[f] + "." + kPadButtons[b];
        return p;
    }();
    if (family < KILN_UI_PAD_XBOX || family > KILN_UI_PAD_FAMILY_COUNT || button >= KILN_UI_PAD_BUTTON_COUNT) return {};
    return paths[(family - 1) * KILN_UI_PAD_BUTTON_COUNT + button];
}

// A variant of a texture made when it is decoded (a path ending "#grey"): what a multiplying tint cannot do. "grey" keeps
// 12 % of the colour's saturation (the design's secondary stone: CSS saturate(.12)).
enum class Variant { none, grey };
inline Variant variant_of(std::string_view p, std::string_view* field) {
    const size_t hash = p.rfind('#');
    if (field) *field = hash == std::string_view::npos ? p : p.substr(0, hash);
    if (hash == std::string_view::npos) return Variant::none;
    return p.substr(hash + 1) == "grey" ? Variant::grey : Variant::none;
}
// Applies a variant to RGBA8 pixels in place (straight alpha; the luma of Rec. 709 on the stored values).
inline void apply_variant(Variant v, uint8_t* rgba, size_t pixels) {
    if (v != Variant::grey) return;
    for (size_t i = 0; i < pixels; ++i) {
        uint8_t* p = rgba + i * 4;
        const float y = 0.2126f * p[0] + 0.7152f * p[1] + 0.0722f * p[2];
        for (int k = 0; k < 3; ++k) p[k] = static_cast<uint8_t>(std::lround(std::clamp(y + 0.12f * (p[k] - y), 0.0f, 255.0f)));
    }
}

// A path a caller may ask for: dotted identifiers ([A-Za-z0-9_] segments), at most 255 bytes, optionally ending in a
// variant ("#grey"). Kiln appends ".image" and ".border.*" itself.
inline bool valid_path(std::string_view full) {
    if (full.size() > 255 + std::string_view("#grey").size()) return false;
    std::string_view p;
    const Variant v = variant_of(full, &p);
    if (p.size() != full.size() && v == Variant::none) return false;  // an unknown variant
    if (p.empty() || p.size() > 255 || p.front() == '.' || p.back() == '.') return false;
    char prev = 0;
    for (char c : p) {
        const bool ident = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_';
        if (!ident && c != '.') return false;
        if (c == '.' && prev == '.') return false;
        prev = c;
    }
    return true;
}

// A 16-byte reference is a GUID in the game's byte order; all zero means none.
inline bool empty_guid(const uint8_t g[16]) {
    for (int i = 0; i < 16; ++i)
        if (g[i]) return false;
    return true;
}

// A nine-slice border read from the configuration: four fractions; anything outside 0..1 (or not finite) is no border.
inline bool sane_border(const float b[4]) {
    for (int i = 0; i < 4; ++i)
        if (!std::isfinite(b[i]) || b[i] < 0 || b[i] > 1) return false;
    return b[0] + b[2] <= 1.0001f && b[1] + b[3] <= 1.0001f;
}

// The GUID as text, for logs (the game's byte order is .NET's: the first three groups little-endian).
inline std::string guid_text(const uint8_t g[16]) {
    static const int order[16] = {3, 2, 1, 0, 5, 4, 7, 6, 8, 9, 10, 11, 12, 13, 14, 15};
    std::string s;
    static const char* hex = "0123456789abcdef";
    for (int i = 0; i < 16; ++i) {
        if (i == 4 || i == 6 || i == 8 || i == 10) s += '-';
        s += hex[g[order[i]] >> 4];
        s += hex[g[order[i]] & 15];
    }
    return s;
}

// ---- the sounds' cooldowns: the game's 1 s for hover (sounds.menu.mouseHoverTimeout), and a gap for the sounds a held
// key, a stick or a drag repeats so they do not stack into noise: focus moves and slider steps one per 100 ms (ImGui repeats
// a held key 20 times a second, a dragged slider changes every frame; their clips last 0.43 to 0.55 s: at 16 a second they
// stacked seven deep), typing one per 60 ms (one press each) ----
inline constexpr uint64_t kRepeatGapMs = 100;
inline constexpr uint64_t kTypingGapMs = 60;
inline uint64_t cooldown_ms(uint32_t sound, uint64_t hover_ms) {
    switch (sound) {
        case KILN_UI_SOUND_HOVER: return hover_ms;
        case KILN_UI_SOUND_FOCUS:
        case KILN_UI_SOUND_SLIDER: return kRepeatGapMs;
        case KILN_UI_SOUND_TEXT_ENTER:
        case KILN_UI_SOUND_TEXT_DELETE: return kTypingGapMs;
        default: return 0;
    }
}

// Per sound, when it last played; play() says whether a sound may play now and records it.
struct Limiter {
    uint64_t last[KILN_UI_SOUND_COUNT] = {};
    bool played[KILN_UI_SOUND_COUNT] = {};
    bool play(uint32_t sound, uint64_t now_ms, uint64_t hover_ms) {
        if (sound >= KILN_UI_SOUND_COUNT) return false;
        const uint64_t gap = cooldown_ms(sound, hover_ms);
        if (played[sound] && gap && now_ms - last[sound] < gap) return false;
        played[sound] = true;
        last[sound] = now_ms;
        return true;
    }
};

}  // namespace kui::art
