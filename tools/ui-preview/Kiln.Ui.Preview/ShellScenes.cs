// SPDX-License-Identifier: MIT
// Scenes of the redesign's Kiln shell that are no plate of the design (preview.sh --shell-scene NAME|all): drawn exactly as
// the plates are (kiln.ui.theme, kiln.ui.widgets, the render harness's game data or placeholders, the design's review
// profile) but not scored, for what came after the plates. Today: a mod's own sections in the rail (Ui.AddMenuSection,
// 0.2.0-dev.32.3): Flame Altars' two and Hearth & Home's one under the Mods caption between Conflicts and Developer, the
// rail full (16, it scrolls), a large Kiln size (the rows give way), a controller; the Commands section (PR #169's command
// browser, on the rail in a world only) with a server's sample list, a shortened one and a server that shares none; the HUD editor's
// page and arrange mode (HudScenes.cs). The plates
// themselves have no mod section and no world (gate.sh proves they did not move). The mod UI kit's sample (KitSample.cs): a
// mod's screen made of UiKit and the widget set. Output: $KILN_OUT/preview/shell/<scene>.png.
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Kiln.UiPreview;

internal static unsafe class ShellScenes
{
    private sealed record ShellScene(int W, int H, Action<PlateRun> Draw)
    {
        public float? UiScale { get; init; }
        public string? Input { get; init; }
        // the player's text scale (Kiln settings: 80 to 140 %; null: 100 %)
        public float? TextScale { get; init; }
    }

    private static readonly Dictionary<string, ShellScene> All = new(StringComparer.Ordinal)
    {
        ["menu-sections"] = new(1920, 1080, r => Sections(r, 3, "flame-altars", "altars")),
        ["menu-sections-list"] = new(1920, 1080, r => Sections(r, 3, "flame-altars", "map")) { Input = "xbox" },
        ["menu-sections-many"] = new(1920, 1080, r => Sections(r, 16, "hearth-and-home", null)),
        // the player's Kiln size at 150 %: the canvas is 720 units tall, the rows give way and then the rail scrolls
        ["menu-sections-large"] = new(1920, 1080, r => Sections(r, 3, "flame-altars", "altars")) { UiScale = 1.5f },
        ["menu-sections-none"] = new(1920, 1080, r => Sections(r, 0, null, null)),
        ["commands"] = new(1920, 1080, r => Commands(r, SampleCommands(false), "zone")),
        ["commands-controller"] = new(1920, 1080, r => Commands(r, SampleCommands(false), "pet")) { Input = "xbox" },
        ["commands-shortened"] = new(1920, 1080, r => Commands(r, SampleCommands(true), "help")),
        ["commands-unsupported"] = new(1920, 1080, r => Commands(r, null, null)),
        // the HUD editor (HudScenes.cs): the page in a world with nothing changed, with entries moved, scaled and hidden, with a controller,
        // with the pause menu open, with the overlay off, with a mod's editor holding the lease, on a game build without the HUD parts
        // or without scaling; and the arrange mode over a stand-in HUD: a drag near the middle of the screen (the snap's guide), an
        // inner part selected, the question about unsaved changes, a controller with a hidden part selected, a player's bar dragged
        ["hud"] = new(1920, 1080, r => HudScenes.Page(r, new())),
        ["hud-mouse-en"] = new(1280, 720, r => HudScenes.Mouse(r, false, false)) { UiScale = 1 },
        ["hud-mouse-de"] = new(1280, 720, r => HudScenes.Mouse(r, true, false)) { UiScale = 1 },
        ["keys-hud-mouse-plain-en"] = new(1920, 1080, r => HudScenes.Mouse(r, false, true, clash: false)),
        ["keys-hud-mouse-plain-de"] = new(1920, 1080, r => HudScenes.Mouse(r, true, true, clash: false)),
        ["keys-hud-mouse-en"] = new(1920, 1080, r => HudScenes.Mouse(r, false, true)),
        ["keys-hud-mouse-de"] = new(1920, 1080, r => HudScenes.Mouse(r, true, true)),
        ["keys-hud-mouse-max-en"] = new(1920, 1080, r => HudScenes.Mouse(r, false, true)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-hud-mouse-max-de"] = new(1920, 1080, r => HudScenes.Mouse(r, true, true)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-hud-mouse-max-de-800"] = new(1280, 800, r => HudScenes.Mouse(r, true, true)) { UiScale = 1, TextScale = 1.4f },
        ["keys-hud-mouse-max-de-wide"] = new(3440, 1440, r => HudScenes.Mouse(r, true, true)) { UiScale = 2, TextScale = 1.4f },
        ["hud-edited"] = new(1920, 1080, r => HudScenes.Page(r, new() { Edited = true })),
        ["hud-controller"] = new(1920, 1080, r => HudScenes.Page(r, new() { Edited = true, Downs = 2 })) { Input = "xbox" },
        ["hud-paused"] = new(1920, 1080, r => HudScenes.Page(r, new() { Edited = true, Screen = ScreenKind.PauseMenu })),
        ["hud-overlay-off"] = new(1920, 1080, r => HudScenes.Page(r, new() { OverlayOff = true, Empty = true })),
        ["hud-busy"] = new(1920, 1080, r => HudScenes.Page(r, new() { Edited = true, EditorBusy = true })),
        ["hud-noparts"] = new(1920, 1080, r => HudScenes.Page(r, new() { NoParts = true })),
        ["hud-noscale"] = new(1920, 1080, r => HudScenes.Page(r, new() { NoScale = true, Downs = 1 })),
        // the player's bars on the HUD page (the group after the game's parts): a bar chosen, its colour picker, the panel and status list,
        // changes not applied yet (and Esc asking), the bar edits not available on this build or only the panel's colour
        ["hud-bars"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana" })),
        ["hud-bars-colour"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Slot = 0 })),
        ["hud-bars-code-wrong"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Slot = 0, Code = "#1E90GG" })),
        ["hud-bars-code-long"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Slot = 0, Code = "hellblau", CodeGerman = true })) { TextScale = 1.4f },
        ["hud-bars-code-board"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Slot = 0, CodeBoard = true })) { Input = "xbox" },
        ["color-picker"] = new(1920, 1080, HudScenes.ModPicker),
        ["hud-bars-panel"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:all" })),
        ["hud-bars-unsaved"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Draft = true })),
        ["hud-bars-discard"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:mana", Draft = true, Esc = true })),
        ["hud-bars-unavailable"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:health", BarsOff = true })),
        ["hud-bars-nopanel"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:all", PanelOff = true })),
        ["hud-bars-controller"] = new(1920, 1080, r => HudScenes.Page(r, new() { Row = "bar:stamina" })) { Input = "xbox" },
        // the player's layouts on the HUD page: none saved, three saved, a pasted code before it is saved, a code that was cut; and the
        // stand-in HUD before and after one is called up
        ["hud-layouts-none"] = new(1920, 1080, r => HudScenes.Layouts(r, HudScenes.Lay.None)),
        ["hud-layouts-three"] = new(1920, 1080, r => HudScenes.Layouts(r, HudScenes.Lay.Three)),
        ["hud-layouts-paste"] = new(1920, 1080, r => HudScenes.Layouts(r, HudScenes.Lay.Pasted)),
        ["hud-layouts-badcode"] = new(1920, 1080, r => HudScenes.Layouts(r, HudScenes.Lay.BadCode)),
        ["hud-layouts-controller"] = new(1920, 1080, r => HudScenes.Layouts(r, HudScenes.Lay.Three)) { Input = "xbox" },
        ["hud-layouts-before"] = new(1920, 1080, r => HudScenes.LayoutUsed(r, false)),
        ["hud-layouts-after"] = new(1920, 1080, r => HudScenes.LayoutUsed(r, true)),
        ["hud-layouts-none-800"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.None)),
        ["hud-layouts-three-800"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.Three)),
        ["hud-layouts-paste-800"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.Pasted)),
        ["hud-layouts-before-800"] = new(1280, 800, r => HudScenes.LayoutUsed(r, false)),
        ["hud-layouts-after-800"] = new(1280, 800, r => HudScenes.LayoutUsed(r, true)),
        // Kiln's UI at full size on a small screen: the foot keeps the buttons that count most, the others scroll with the text
        ["hud-layouts-none-800-large"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.None)) { UiScale = 1 },
        ["hud-layouts-three-800-large"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.Three)) { UiScale = 1 },
        ["hud-layouts-paste-800-large"] = new(1280, 800, r => HudScenes.Layouts(r, HudScenes.Lay.Pasted)) { UiScale = 1 },
        // Kiln's own settings with the row that opens the HUD page: in a world (the button is on) and outside one (greyed, with its reason)
        ["hud-settings"] = new(1920, 1080, r => HudScenes.Settings(r, true)),
        ["hud-settings-outside"] = new(1920, 1080, r => HudScenes.Settings(r, false)) { UiScale = 0.75f },  // the smallest Kiln size: the whole form shows
        ["hud-arrange"] = new(1920, 1080, r => HudScenes.Arrange(r, HudScenes.Act.DragHotbar)),
        ["hud-arrange-inner"] = new(1920, 1080, r => HudScenes.Arrange(r, HudScenes.Act.InnerPart)),
        ["hud-arrange-discard"] = new(1920, 1080, r => HudScenes.Arrange(r, HudScenes.Act.Discard)),
        ["hud-arrange-controller"] = new(1920, 1080, r => HudScenes.Arrange(r, HudScenes.Act.PadHidden)) { Input = "xbox" },
        ["hud-arrange-bar"] = new(1920, 1080, r => HudScenes.Arrange(r, HudScenes.Act.BarDrag)),
        // a mod's Settings form of 13 rows (the row density, 0.2.0-dev.32.3), at 100 % and at the player's Kiln size 150 %
        ["settings-many"] = new(1920, 1080, r => PlatesSettings.ManyScene(r)),
        // [ShowWhen] and [Collapsed]: a setting that is not used now, five sections with four closed, the focus on a closed one's caption
        ["settings-needs"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.height", search: "Height")),
        ["settings-hidden-still"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.motion")),
        ["settings-hidden-picked"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.glow", picked: true)),
        ["settings-hidden-search"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.height", search: "Height")),
        ["settings-sections"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.motion")),
        ["settings-section-focus"] = new(1920, 1080, r => PlatesSettings.SectionsScene(r, "garden.motion", "harbour")) { Input = "xbox" },
        ["settings-many-large"] = new(1920, 1080, r => PlatesSettings.ManyScene(r)) { UiScale = 1.5f },
        // the smallest canvas (1280 x 720 units) with the Needs restart badge's row in view: the badge beside the name never
        // runs into the slider
        ["settings-restart-large"] = new(1920, 1080, r => PlatesSettings.ManyScene(r, "inventoryAndCrafting.chestRange")) { UiScale = 1.5f },
        // the setting inspector with a seven-line description (HadToRegister 12-01: "the font is so large it makes description
        // need a scroll bar on occasion"), at 100 % and at the player's Kiln size 150 %
        ["settings-details"] = new(1920, 1080, r => PlatesSettings.ManyScene(r, "workshop.topUpExistingStacks")),
        ["settings-details-large"] = new(1920, 1080, r => PlatesSettings.ManyScene(r, "workshop.topUpExistingStacks")) { UiScale = 1.5f },
        // ... and at the largest Kiln size and text scale (150 % and 140 %): the name and what it does never run into each other
        ["settings-details-max"] = new(1920, 1080, r => PlatesSettings.ManyScene(r, "workshop.topUpExistingStacks")) { UiScale = 1.5f, TextScale = 1.4f },
        // a mod's settings in the player's language (its locales/de.json, Kiln's menu in German), one setting left untranslated;
        // and at the largest Kiln size and text scale, where German's long words have the least room
        ["settings-translated"] = new(1920, 1080, r => PlatesSettings.TranslatedScene(r)),
        ["settings-translated-max"] = new(1920, 1080, r => PlatesSettings.TranslatedScene(r)) { UiScale = 1.5f, TextScale = 1.4f },
        // settings that hold items ([ItemPicker]): the form's rows, a list's page with what is chosen (one item of a mod that is
        // not here), a search over every item with a controller, a search in a category (four weapons of one name), a list with
        // nothing chosen, one item's page (it starts at the item), and the rows and the page at the largest sizes
        ["settings-items"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r)),
        ["settings-items-max"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r)) { UiScale = 1.5f, TextScale = 1.4f },
        ["settings-items-list"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "neverPickUp")),
        ["settings-items-list-max"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "neverPickUp")) { UiScale = 1.5f, TextScale = 1.4f },
        ["settings-items-search"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "neverPickUp", "resin")) { Input = "xbox" },
        ["settings-items-category"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "neverPickUp", "ancestral", 3)),
        ["settings-items-empty"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "alwaysSold")),
        ["settings-items-one"] = new(1920, 1080, r => PlatesSettings.ItemsScene(r, "bait")),
        // the Settings directory with eighteen mods (Kiln's owners on one line, one-line mod rows: HadToRegister 12-01), at 100 %,
        // at the player's Kiln size 150 %, at the largest Kiln size and text scale, and on a controller (the focus on Graphics'
        // tile, moved there from Kiln's with the d-pad)
        ["settings-directory-many"] = new(1920, 1080, PlatesSettings.DirectoryScene),
        ["settings-directory-many-large"] = new(1920, 1080, PlatesSettings.DirectoryScene) { UiScale = 1.5f },
        ["settings-directory-many-max"] = new(1920, 1080, PlatesSettings.DirectoryScene) { UiScale = 1.5f, TextScale = 1.4f },
        ["settings-directory-controller"] = new(1920, 1080, r => PlatesSettings.DirectoryScene(r, ImGuiKeyRight)) { Input = "xbox" },
        // the Keys page with fifteen bindings in eight groups, three sharing F6 (HadToRegister 12-01: "a lot of vertical space in
        // each entry that causes more scrolling than necessary"), at 100 %, at the player's Kiln size 150 % (the inspector's
        // text never runs under its buttons) and at the largest Kiln size and text scale
        ["keys-many"] = new(1920, 1080, PlatesSystemPages.KeysMany),
        ["keys-many-large"] = new(1920, 1080, PlatesSystemPages.KeysMany) { UiScale = 1.5f },
        ["keys-many-max"] = new(1920, 1080, PlatesSystemPages.KeysMany) { UiScale = 1.5f, TextScale = 1.4f },
        // its filters: the marks of four keys that are not their default, only those rows (also at the largest sizes, where the
        // filters have a line of their own), only the conflicts, and the two together with nothing left
        ["keys-marks"] = new(1920, 1080, r => PlatesSystemPages.KeysFiltered(r, true, false, false)),
        ["keys-changed"] = new(1920, 1080, r => PlatesSystemPages.KeysFiltered(r, true, false, true)),
        ["keys-changed-max"] = new(1920, 1080, r => PlatesSystemPages.KeysFiltered(r, true, false, true)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-conflicts"] = new(1920, 1080, r => PlatesSystemPages.KeysFiltered(r, false, true, false)),
        // actions that say when they work (kiln#332), and at the largest sizes
        ["keys-context"] = new(1920, 1080, PlatesSystemPages.KeysContext),
        ["keys-context-large"] = new(1920, 1080, PlatesSystemPages.KeysContext) { UiScale = 1.5f },
        ["keys-context-max"] = new(1920, 1080, PlatesSystemPages.KeysContext) { UiScale = 1.5f, TextScale = 1.4f },
        // a captured key is asked about: one another mod uses, a controller combination, and at the largest sizes
        ["keys-asked"] = new(1920, 1080, r => PlatesSystemPages.KeysAsked(r, "J")),
        ["keys-asked-pad"] = new(1920, 1080, r => PlatesSystemPages.KeysAsked(r, "Pad:LB+X")) { Input = "xbox" },
        ["keys-asked-large"] = new(1920, 1080, r => PlatesSystemPages.KeysAsked(r, "J")) { UiScale = 1.5f },
        ["keys-asked-max"] = new(1920, 1080, r => PlatesSystemPages.KeysAsked(r, "J")) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-filtered-empty"] = new(1920, 1080, r => PlatesSystemPages.KeysFiltered(r, false, true, true)),
        // the Server page with 7, 12 and 64 offered windows (kiln#409: the list ended at the Open button), at 100 %, at 4K and the
        // reporter's Kiln size 80 %, and at the largest Kiln size and text scale
        ["server-windows-2"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 2)),  // the list fits: the picture stays
        ["server-windows-7"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 7)),
        ["server-windows-12"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 12)),
        ["server-windows-64"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 64)),
        ["server-windows-7-4k"] = new(3840, 2160, r => PlatesSystemPages.ServerWindows(r, 7)) { UiScale = 0.8f },
        ["server-windows-12-4k"] = new(3840, 2160, r => PlatesSystemPages.ServerWindows(r, 12)) { UiScale = 0.8f },
        ["server-windows-64-4k"] = new(3840, 2160, r => PlatesSystemPages.ServerWindows(r, 64)) { UiScale = 0.8f },
        ["server-windows-large"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 12)) { UiScale = 1.5f },
        ["server-windows-max"] = new(1920, 1080, r => PlatesSystemPages.ServerWindows(r, 12)) { UiScale = 1.5f, TextScale = 1.4f },
        // the mod UI kit's sample (0.2.0-dev.32.9, docs/kiln/modding/ui-kit.md): a mod's own screen drawn only with public API
        // (UiKit and the widget set) to look like Kiln's pages; a search with no match (the empty state), a controller (the
        // focus fill on the third row) and the largest Kiln size and text scale (the screen kept inside the display)
        ["ui-kit"] = new(1920, 1080, r => KitSample.Scene(r)),
        ["ui-kit-empty"] = new(1920, 1080, r => KitSample.Scene(r, "obsidian")),
        ["ui-kit-controller"] = new(1920, 1080, r => KitSample.Scene(r, downs: 2)) { Input = "xbox" },
        ["ui-kit-max"] = new(1920, 1080, r => KitSample.Scene(r)) { UiScale = 1.5f, TextScale = 1.4f },
        // the full-screen Equipment Manager (EquipmentScenes.cs): six slots, a controller, opened at a slot, all 32, a backpack
        // with nothing that fits, the largest Kiln size and text scale, 21:9 and 4:3; and its button in the game's menu header
        ["equipment"] = new(1920, 1080, r => EquipmentScenes.Page(r, 6)),
        ["equipment-controller"] = new(1920, 1080, r => EquipmentScenes.Page(r, 6)) { Input = "xbox" },
        ["equipment-at-slot"] = new(1920, 1080, r => EquipmentScenes.Page(r, 20, open: "mod2:slot18")),
        ["equipment-many"] = new(1920, 1080, r => EquipmentScenes.Page(r, 32)),
        ["equipment-nothing"] = new(1920, 1080, r => EquipmentScenes.Page(r, 1, fits: false)),
        ["equipment-max"] = new(1920, 1080, r => EquipmentScenes.Page(r, 32)) { UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-wide"] = new(3440, 1440, r => EquipmentScenes.Page(r, 12)),
        ["equipment-wide-max"] = new(3440, 1440, r => EquipmentScenes.Page(r, 32)) { UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-4x3-max"] = new(1024, 768, r => EquipmentScenes.Page(r, 32)) { UiScale = 1.5f, TextScale = 1.4f },
        // Kiln's slot for a glider that is only looked at (1.0), empty and with a glider: the page, and the box on the Character page
        ["equipment-glider"] = new(1920, 1080, r => EquipmentScenes.Glider(r, filled: true)),
        ["equipment-glider-empty"] = new(1920, 1080, r => EquipmentScenes.Glider(r, filled: false)),
        ["equipment-boxes-glider"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.GliderAlone(true), hover: 0)),
        ["equipment-boxes-glider-empty"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.GliderAlone(false), hover: 0)),
        ["equipment-boxes-glider-german"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.GliderAlone(true), hover: 0, german: true)),
        ["equipment-boxes-glider-and-slot"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.GliderSheet(true))),
        // Kiln's slot for a cloak (1.0), under the glider's
        ["equipment-cloak"] = new(1920, 1080, r => EquipmentScenes.Cloak(r, filled: true)),
        ["equipment-cloak-empty"] = new(1920, 1080, r => EquipmentScenes.Cloak(r, filled: false)),
        ["equipment-boxes-cloak"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.CloakAlone(true), hover: 0)),
        ["equipment-boxes-cloak-empty"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.CloakAlone(false), hover: 0)),
        ["equipment-boxes-cloak-and-glider"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, EquipmentScenes.CloakSheet(true))),
        ["equipment-button"] = new(1920, 1080, r => EquipmentScenes.Button(r)),
        ["equipment-button-controller"] = new(1920, 1080, r => EquipmentScenes.Button(r)) { Input = "xbox" },
        ["equipment-button-long"] = new(1920, 1080, r => EquipmentScenes.Button(r, "AUSRÜSTUNGSVERWALTUNG DER FLAMMENGEBORENEN")) { UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-button-wide"] = new(3440, 1440, r => EquipmentScenes.Button(r)),
        // the panel for the same slots while the Equipment Manager is off (EquipmentPanelScenes.cs)
        ["equipment-panel"] = new(1920, 1080, r => EquipmentPanelScenes.Page(r, 3)),
        ["equipment-panel-many"] = new(1920, 1080, r => EquipmentPanelScenes.Page(r, 16)),
        // the boxes for modded slots on the game's Character page (EquipmentBoxScenes.cs; kiln#408): 1, 3 and more slots than
        // room at 16:9, 21:9, 16:10, 4:3 and the largest Kiln size and text scale, the pointer on one, a controller, German
        // (the line beside the game's tool slots has the least room with one box), and the game's own UI a quarter larger
        ["equipment-boxes-1"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 1)),
        ["equipment-boxes-3"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 3)),
        ["equipment-boxes-many"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 16)),
        ["equipment-boxes-hover"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 3, hover: 1)),
        ["equipment-boxes-controller"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 3)) { Input = "xbox" },
        ["equipment-boxes-controller-on"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 16, focus: true)) { Input = "xbox" },
        ["equipment-boxes-wide-1"] = new(3440, 1440, r => EquipmentBoxScenes.Page(r, 1)),
        ["equipment-boxes-wide-3"] = new(3440, 1440, r => EquipmentBoxScenes.Page(r, 3)),
        ["equipment-boxes-wide-many"] = new(3440, 1440, r => EquipmentBoxScenes.Page(r, 32)),
        ["equipment-boxes-16x10-1"] = new(1280, 800, r => EquipmentBoxScenes.Page(r, 1)),
        ["equipment-boxes-16x10-3"] = new(1280, 800, r => EquipmentBoxScenes.Page(r, 3)),
        ["equipment-boxes-16x10-many"] = new(1280, 800, r => EquipmentBoxScenes.Page(r, 16)),
        ["equipment-boxes-4x3-1"] = new(1024, 768, r => EquipmentBoxScenes.Page(r, 1)),
        ["equipment-boxes-4x3-3"] = new(1024, 768, r => EquipmentBoxScenes.Page(r, 3)),
        ["equipment-boxes-4x3-many"] = new(1024, 768, r => EquipmentBoxScenes.Page(r, 16)),
        ["equipment-boxes-german"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 3, hover: 1, german: true)),
        ["equipment-boxes-german-controller"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 1, german: true)) { Input = "xbox" },
        ["equipment-boxes-german-4x3-max"] = new(1024, 768, r => EquipmentBoxScenes.Page(r, 1, german: true)) { Input = "xbox", UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-boxes-game-large"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 16, gameUi: 1.25f)),
        ["equipment-boxes-max-1"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 1)) { UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-boxes-max-3"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 3, hover: 1)) { UiScale = 1.5f, TextScale = 1.4f },
        ["equipment-boxes-max-many"] = new(1920, 1080, r => EquipmentBoxScenes.Page(r, 16, focus: true)) { Input = "xbox", UiScale = 1.5f, TextScale = 1.4f },
        // the creative menu (CreativeScenes.cs; Jace's report 12-01: 2560x1440, the default Kiln size, creative mode off, the
        // Items page clipped at its right edge and its list through the frame): off and on at 1440p, at the largest Kiln size and
        // text scale (150 % and 140 %), at 1080p, a controller in the item grid, the Powers and World pages, a search without a
        // match, the backpack picker and a player who is no admin
        ["creative-off"] = new(2560, 1440, r => CreativeScenes.Scene(r, new())),
        ["creative-off-max"] = new(2560, 1440, r => CreativeScenes.Scene(r, new())) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-on"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Pick = HammerEpic })),
        ["creative-on-max"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Pick = HammerEpic })) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-1080"] = new(1920, 1080, r => CreativeScenes.Scene(r, new() { On = true, Pick = "Material_T1_Wood_Logs", Reply = "Gave 999 x Wood Logs." })),
        ["creative-controller"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Downs = 2, Rights = 1 })) { Input = "xbox" },
        ["creative-powers"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Tab = 1 })),
        ["creative-powers-max"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Tab = 1 })) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-powers-off"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { Tab = 1 })),
        ["creative-world"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Tab = 2 })),
        ["creative-world-max"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Tab = 2 })) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-empty"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Search = "obsidian zz" })),
        ["creative-place"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Pick = "Material_T1_Wood_Logs", Placing = true })),
        ["creative-player"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { Admin = false })),
        // the review's: 1080p at the largest Kiln size and text scale (the tightest room), 4K, a server older than the
        // switches (its status sentence in the inspector)
        ["creative-1080-max"] = new(1920, 1080, r => CreativeScenes.Scene(r, new() { On = true, Pick = HammerEpic })) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-world-1080-max"] = new(1920, 1080, r => CreativeScenes.Scene(r, new() { On = true, Tab = 2 })) { UiScale = 1.5f, TextScale = 1.4f },
        ["creative-4k"] = new(3840, 2160, r => CreativeScenes.Scene(r, new() { On = true, Pick = HammerEpic })),
        ["creative-powers-old"] = new(2560, 1440, r => CreativeScenes.Scene(r, new() { On = true, Tab = 1, Effects = false })),
        // the panel at the Gem Forge that opens mods' recipes there (GemForgeScenes.cs)
        ["gem-forge"] = new(1920, 1080, r => GemForgeScenes.Scene(r)),
        ["gem-forge-max"] = new(1920, 1080, r => GemForgeScenes.Scene(r)) { UiScale = 1.5f, TextScale = 1.4f },
        // a mod and its Kiln settings part ("settingsFor") as one row of the Mods page (PairScenes.cs): the pair, the pair with
        // its Kiln part or both parts failed, the settings part of a mod that is off, and the pair at the largest Kiln size and text scale
        ["mods-pair"] = new(1920, 1080, r => PairScenes.Scene(r, PairScenes.Show.Pair)),
        ["mods-pair-failed"] = new(1920, 1080, r => PairScenes.Scene(r, PairScenes.Show.Failed)),
        ["mods-pair-both"] = new(1920, 1080, r => PairScenes.Scene(r, PairScenes.Show.BothFailed)),
        ["mods-pair-off"] = new(1920, 1080, r => PairScenes.Scene(r, PairScenes.Show.GameOff)),
        ["mods-pair-max"] = new(1920, 1080, r => PairScenes.Scene(r, PairScenes.Show.Pair)) { UiScale = 1.5f, TextScale = 1.4f },
        // the Keys page's clash rows as controls (PlatesSystemPages.KeysClash): nothing clashing, two and five actions on one
        // key, and a row waiting for its new key; also at the largest Kiln size and text scale
        ["keys-noclash"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 1)),
        ["keys-noclash-max"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 1)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-clash-two"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 2)),
        ["keys-clash-two-max"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 2)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-clash-five"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 5)),
        ["keys-clash-five-max"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 5)) { UiScale = 1.5f, TextScale = 1.4f },
        ["keys-clash-listen"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 2, listen: true)),
        ["keys-clash-listen-max"] = new(1920, 1080, r => PlatesSystemPages.KeysClash(r, 2, listen: true)) { UiScale = 1.5f, TextScale = 1.4f },
        // the Mods page at the sizes a player picks: the Kiln size and text scale at their most, on three displays, and in
        // the languages with the longest words (German, Russian) and the ones that break anywhere (Japanese)
        ["mods-page"] = new(1920, 1080, r => ModsSizes(r)),
        ["mods-page-800"] = new(1280, 800, r => ModsSizes(r)),
        ["mods-page-wide"] = new(3440, 1440, r => ModsSizes(r)),
        ["mods-page-large"] = new(1920, 1080, r => ModsSizes(r)) { UiScale = 1.25f, TextScale = 1.2f },
        // PlateSpec.UiScale is pixels per unit, including the display's min(w/1920, h/1080) factor.
        ["mods-page-max-800"] = new(1280, 800, r => ModsSizes(r)) { UiScale = 1f, TextScale = 1.4f },
        ["mods-page-max"] = new(1920, 1080, r => ModsSizes(r)) { UiScale = 1.5f, TextScale = 1.4f },
        ["mods-page-max-wide"] = new(3440, 1440, r => ModsSizes(r)) { UiScale = 2f, TextScale = 1.4f },
        ["mods-detail-max"] = new(1920, 1080, r => ModsSizes(r, detail: true)) { UiScale = 1.5f, TextScale = 1.4f },
        ["mods-detail-max-800"] = new(1280, 800, r => ModsSizes(r, detail: true)) { UiScale = 1f, TextScale = 1.4f },
        ["mods-page-max-de"] = new(1920, 1080, r => ModsSizes(r, "de")) { UiScale = 1.5f, TextScale = 1.4f },
        ["mods-page-max-ru"] = new(1920, 1080, r => ModsSizes(r, "ru")) { UiScale = 1.5f, TextScale = 1.4f },
        ["mods-page-max-ja"] = new(1920, 1080, r => ModsSizes(r, "ja")) { UiScale = 1.5f, TextScale = 1.4f },
        // signs players write on (SignScenes.cs): the window, a refusal in it, and texts on boards
        ["sign-window"] = new(1920, 1080, r => SignScenes.Window(r, "Smithy\nopen until dusk")),
        ["sign-window-pad"] = new(1920, 1080, SignScenes.Pad) { Input = "xbox" },
        ["sign-window-refused"] = new(1920, 1080, r => SignScenes.Window(r, "Smithy", TextTexts.NotAllowed.ToString())),
        ["sign-boards"] = new(1920, 1080, SignScenes.Boards),
        // formatted texts: the window with its buttons at the displays and sizes a player has, and boards by day, dusk and night
        ["sign-board-window"] = new(1920, 1080, r => SignScenes.Board(r, SignScenes.Menu)),
        ["sign-board-window-marked"] = new(1920, 1080, r => SignScenes.Board(r, SignScenes.Menu, (8, 32))),
        ["sign-board-window-paints"] = new(1920, 1080, r => SignScenes.Board(r, SignScenes.Menu, picker: true)),
        ["sign-board-window-dark"] = new(1920, 1080, r => SignScenes.Board(r, "[b]Smithy[/b]\nswords, [i]axes[/i], nails", surface: 0.14f)),
        ["sign-board-window-plain"] = new(1920, 1080, r => SignScenes.Board(r, "Smithy\n[b]swords[/b]", formatting: false)),
        ["sign-board-window-large"] = new(1920, 1080, r => SignScenes.Board(r, SignScenes.Menu)) { TextScale = 1.4f },
        ["sign-board-window-800"] = new(1280, 800, r => SignScenes.Board(r, SignScenes.Menu)),
        ["sign-board-window-800-large"] = new(1280, 800, r => SignScenes.Board(r, SignScenes.Menu)) { TextScale = 1.4f },
        ["sign-board-window-4k"] = new(3840, 2160, r => SignScenes.Board(r, SignScenes.Menu)),
        ["sign-board-window-click"] = new(1920, 1080, SignScenes.Click),
        ["sign-formatted"] = new(1920, 1080, SignScenes.Formatted),
        ["sign-paints"] = new(1920, 1080, SignScenes.Paints),
        // the shell's other pages at those sizes (the plates' fixtures)
        ["page-server-max"] = new(1920, 1080, PlatesSystemPages.Server) { UiScale = 1.5f, TextScale = 1.4f },
        ["page-server-setup-max"] = new(1920, 1080, PlatesSystemPages.ServerSetup) { UiScale = 1.5f, TextScale = 1.4f },
        ["page-conflicts-max"] = new(1920, 1080, PlatesSystemPages.Conflicts) { UiScale = 1.5f, TextScale = 1.4f },
        ["page-tools-max"] = new(1920, 1080, PlatesSystemPages.Tools) { UiScale = 1.5f, TextScale = 1.4f },
    };

    // The Mods page as plate 01 has it (the review profile's mods, Flame Altars chosen), Kiln's own words in a language
    private static void ModsSizes(PlateRun r, string? language = null, bool detail = false)
    {
        if (language is not null)
        {
            var folder = KilnText.Directory;
            KilnText.Directory = PlatesSettings.RuntimeLocales();
            PlayerLook.Use(PlayerLook.Current with { Language = language });
            r.Owned.Add(new Undo(() =>
            {
                KilnText.Directory = folder;
                PlayerLook.Use(PlayerLook.Current with { Language = LookSettings.Default.Language });
            }));
        }
        Sections(r, 0, null, null);
        if (detail) PlatesShell.Open(r, ShellSection.Mods, "mod:flame-altars");
    }

    private const int ImGuiKeyRight = 514;
    private const string HammerEpic = "Weapon_T6_2H_HammerEpic_01";  // Hammer Of The Piercing Gaze: gear, levels, a rarity

    /// <summary>Renders the scenes named (<paramref name="which"/>: a name or "all") that have this window size into
    /// <paramref name="outDir"/>. 0: at least one rendered.</summary>
    public static int Run(string which, string outDir, int w, int h, string? glyphs)
    {
        var mock = MockDir();
        var rendered = 0;
        foreach (var (name, scene) in All)
        {
            if (which != "all" && which != name) continue;
            if (scene.W != w || scene.H != h)
            {
                if (which == name) Console.Error.WriteLine($"shell: {name} is drawn at {scene.W}x{scene.H} (--size {scene.W}x{scene.H})");
                continue;
            }
            var work = Path.Combine(outDir, "work", name);
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            var spec = new PlateSpec(name, name, [w, h], []) { UiScale = scene.UiScale, Input = scene.Input };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using (var run = new PlateRun(spec, work, w, h, mock))
            {
                Plates.Reset(spec);
                // The HUD shortcut shares F2 with Journal. Hold its glow steady too, even with the list filtered out.
                var still = name == "keys-filtered-empty" || name.StartsWith("keys-clash-", StringComparison.Ordinal)
                    || name.StartsWith("keys-hud-mouse-", StringComparison.Ordinal);
                if (scene.TextScale.HasValue || still)
                {
                    var ts = scene.TextScale ?? 1f;
                    PlayerLook.Use(PlayerLook.Current with { TextScale = ts, ReducedMotion = still });
                    UiGameLook.SetPlayer(ts, false, still);
                }
                Plates.SetInput(Plates.Lib, glyphs ?? scene.Input ?? "keyboard");
                scene.Draw(run);
                var png = Path.Combine(outDir, name + ".png");
                Program.WritePng(png, run.Pixels, w, h);
                Console.WriteLine($"{png}  ({sw.Elapsed.TotalSeconds:0.0} s{(run.Notes.Count > 0 ? "; " + string.Join("; ", run.Notes) : "")})");
            }
            rendered++;
        }
        if (rendered == 0) Console.Error.WriteLine($"shell: no scene {which} at {w}x{h} (scenes: {string.Join(", ", All.Keys)})");
        return rendered > 0 ? 0 : 1;
    }

    // plates.json's mock_dir (the design's mock, outside the tree: the review profile's icons), or KILN_UI_MOCK
    private static string MockDir([CallerFilePath] string source = "")
    {
        if (Environment.GetEnvironmentVariable("KILN_UI_MOCK") is { Length: > 0 } m) return m;
        try
        {
            var plates = Path.Combine(Path.GetDirectoryName(source)!, "..", "plates.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(plates));
            return doc.RootElement.TryGetProperty("mock_dir", out var d) ? d.GetString() ?? "" : "";
        }
        catch (Exception) { return ""; }
    }

    private sealed class Several(List<IDisposable> all) : IDisposable
    {
        public void Dispose()
        {
            foreach (var d in all) d.Dispose();
        }
    }

    // The review profile, `count` mods' sections (Flame Altars' Altars and Altar map, Hearth & Home's Hearth, then other
    // fixture mods' pages), the shell open on `modId`'s `sectionId` (none: Mods, as plate 01).
    private static void Sections(PlateRun r, int count, string? modId, string? sectionId)
    {
        var root = Path.Combine(r.Work, "session");
        var kilnMods = PlatesFixture.Write(root, r.MockDir);
        ModCatalog.Sources = () => new CatalogSources
        {
            KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
        };
        ModCatalog.WaitForSnapshot();
        var page = ModManagerHost.Page;
        page.Section = ModManagerSection.Mods;
        page.Filter = EngineFilter.All;
        page.Search = "";
        page.Selected = PlatesFixture.CatalogId("Flame Altars");
        var added = new List<IDisposable>();
        ModIcon IconOf(string id) =>
            Directory.Exists(Path.Combine(root, "library", "kiln", id)) && Directory.GetDirectories(Path.Combine(root, "library", "kiln", id)) is [var folder, ..]
                ? ModIcons.For("kiln", folder) : ModIcons.Default("kiln");
        if (count > 0)
            added.Add(Ui.AddMenuSection("flame-altars", new UiMenuSection { Id = "altars", Title = "Altars", Icon = IconOf("flame-altars"), Draw = AltarsPage }));
        if (count > 1)
            added.Add(Ui.AddMenuSection("flame-altars", new UiMenuSection
            {
                Id = "map", Title = "Altar map", Order = 1, Icon = IconOf("flame-altars"), Draw = MapPage, Badge = () => 3,
                Hints = () => [new(UiHintAction.Alt, "Mark", "M")],
            }));
        if (count > 2)
            added.Add(Ui.AddMenuSection("hearth-and-home", new UiMenuSection { Title = "Hearth", Order = 2, Icon = IconOf("hearth-and-home"), Draw = MapPage }));
        string[] more = ["Storage", "Farming", "Bestiary", "Quests", "Trader", "Smithing", "Fishing", "Recipes", "Pets", "Journal", "Bounties",
            "Weather", "Guilds"];
        for (var i = 3; i < count; i++)
            added.Add(Ui.AddMenuSection($"sample-mod-{i}", new UiMenuSection { Title = more[(i - 3) % more.Length], Order = 3, Draw = MapPage }));
        r.Owned.Add(new Several(added));
        foreach (var d in added)
            if (d is UiMenuSectionHandle { Added: false } h) r.Notes.Add("refused: " + h.RefusedReason);
        r.Owned.Add(new Undo(() => KilnShell.Request(ShellSection.Mods)));  // the next scene starts where plate 01 does
        var slot = modId is null ? null : MenuSections.Find(modId, sectionId);
        PlatesShell.Open(r, slot ?? ShellSection.Mods);
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
    }

    private sealed class Undo(Action undo) : IDisposable
    {
        public void Dispose() => undo();
    }

    // The shell open on Commands in a world whose server answered `reply` (null: a server without kiln:commands), `selected`
    // picked. The server is the scene's: the link and the answer go in through CommandBrowser's seams.
    private static void Commands(PlateRun r, CommandIndexReply? reply, string? selected)
    {
        var root = Path.Combine(r.Work, "session");
        var kilnMods = PlatesFixture.Write(root, r.MockDir);
        ModCatalog.Sources = () => new CatalogSources
        {
            KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
        };
        ModCatalog.WaitForSnapshot();
        var (listed, link, ask, take) = (PageCommands.Listed, CommandBrowser.LinkForTests, CommandBrowser.Ask, CommandBrowser.TakeReply);
        var asked = false;
        PageCommands.Listed = () => true;
        CommandBrowser.LinkForTests = () => reply is null ? CommandIndexLink.Unsupported : CommandIndexLink.Available;
        CommandBrowser.Ask = () =>
        {
            asked = true;
            return 7;
        };
        CommandBrowser.TakeReply = () =>
        {
            if (!asked) return null;  // the server answers a request, once
            asked = false;
            return reply;
        };
        CommandBrowser.Search = "";
        CommandBrowser.Mod = null;
        r.Owned.Add(new Undo(() =>
        {
            (PageCommands.Listed, CommandBrowser.LinkForTests, CommandBrowser.Ask, CommandBrowser.TakeReply) = (listed, link, ask, take);
            CommandBrowser.Model.Update(null, 0, CommandIndexLink.NoWorld, false, Environment.TickCount64, () => 0);  // forget the scene's list
            KilnShell.Request(ShellSection.Mods);  // the next scene starts where plate 01 does
        }));
        PlatesShell.Open(r, ShellSection.Commands);
        CommandBrowser.Selected = selected;  // after the answer: a new server link forgets the pick
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(2);
    }

    // A server's list as the browser gets it (kiln:commands' IndexReply): Kiln's own commands and two mods', the arguments as
    // facts with their choices; `shortened`: the server cut it to fit.
    private static CommandIndexReply SampleCommands(bool shortened)
    {
        static CommandIndexArgument A(string name, string kind, string description = "", byte flags = 0, string fallback = "", params string[] options) =>
            new(name, kind, description, flags, fallback, options);
        CommandIndexEntry[] all =
        [
            new("altar", ["fa"], "Flame altar tools: pin, list and relight your altars.", "flame-altars", "Flame Altars",
                ["altar list", "altar pin <name>", "altar relight [radius]"],
                [A("name", "one word", "The altar's name as the ledger shows it."), A("radius", "number 1..64", "Metres around you.", 1, "32")]),
            new("ban", [], "Bans a player from this server.", "kiln", "Kiln", ["ban <player> [reason]"],
                [A("player", "player name, @s, @p or @r"), A("reason", "text to the end of the line", "", 3)]),
            new("hearth", ["home"], "Teleports you to your hearth, or sets it here.", "hearth-and-home", "Hearth & Home", ["hearth", "hearth set"], []),
            new("help", ["?"], "Lists the commands you can use, or how to use one.", "kiln", "Kiln", ["help [command]"],
                [A("command", "one word", "A command's name, without the slash.", 1)]),
            new("kick", [], "Removes a player from the server.", "kiln", "Kiln", ["kick <player> [reason]"],
                [A("player", "player name, @s, @p or @r"), A("reason", "text to the end of the line", "", 3)]),
            new("pet", ["pets"], "Calls, sends home or renames your pets.", "kiln", "Kiln", ["pet list", "pet summon <pet>", "pet rename <pet> <name>"],
                [A("pet", "one word", "Your pet's name."), A("name", "text to the end of the line", "", 2)]),
            new("time", [], "Shows or sets the time of day.", "kiln", "Kiln", ["time", "time set <time>"],
                [A("time", "time of day (7, 07:30, 7pm, noon, dusk)")]),
            new("weather", [], "Shows or sets the weather.", "kiln", "Kiln", ["weather", "weather set <kind>"],
                [A("kind", "one of", "", 0, "", "clear", "rain", "storm", "fog", "snow", "ash")]),
            new("zone", ["area", "region"], "Creates, lists and removes protected zones.", "kiln", "Kiln",
                ["zone list", "zone create <name> <shape> [radius]", "zone delete <name>"],
                [A("name", "one word", "The zone's name."), A("shape", "one of", "A sphere or a box.", 0, "", "sphere", "box"),
                 A("radius", "whole number 1..2000", "Metres from the centre.", 1, "30")]),
        ];
        return new CommandIndexReply(7, shortened, "/", shortened ? all[..6] : all);
    }

    private static bool _glow = true;
    private static float _opacity = 0.6f;
    private static readonly UiScrollList Places = new();

    // Flame Altars' overview: the widget set as a mod uses it (a divider, values, a toggle, a slider, a note, buttons).
    private static void AltarsPage(UiDraw ui, UiMenuPageContext page)
    {
        ui.SectionDivider("Flame Altars", "Overview");
        ui.ValueRow("Altars placed", "4 of 32");
        ui.ValueRow("Build radius", "32 m");
        ui.Toggle("Show the build area", ref _glow);
        ui.ValueSlider("Preview opacity", ref _opacity, 0.1f, 1f, 0.05f, "%.2f");
        ui.InfoLine("Each altar widens the area you may build in. Relight them after a world update.");
        ui.ActionButton("Relight altars", UiButtonKind.Primary);
        ui.SameLine();
        ui.ActionButton("Reset", UiButtonKind.Secondary);
    }

    // A list page (Altar map, the other samples): rows with a state.
    private static void MapPage(UiDraw ui, UiMenuPageContext page)
    {
        ui.SectionDivider("Marked places", "6");
        string[] places = ["Springlands shrine", "Ancient Spire", "Kindlewastes cave", "Revelwood camp", "Nomad Highlands tower", "Blackmire ruin"];
        if (Places.Begin(ui, "##altars.places", places.Length, 64))
        {
            foreach (var i in Places.Visible)
                ui.ListRow("##altars.place." + i, new UiRowContent
                {
                    Title = places[i], Subtitle = i % 2 == 0 ? "Lit" : "Waiting for fuel", Tone = i % 2 == 0 ? UiTone.Ok : UiTone.Warn, Chevron = true,
                });
            Places.End();
        }
    }
}
