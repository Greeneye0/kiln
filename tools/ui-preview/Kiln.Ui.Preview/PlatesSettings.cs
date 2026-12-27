// SPDX-License-Identifier: MIT
// The Settings plates (02 the directory, 16 a mod's form with the radius inspected, 17 a mod's action row, 08 the form at
// 4K) drawn by lane C3's page (managed/services/Kiln.Ui/PageSettings.cs) inside C1's shell, over the design's review
// profile: Flame Altars, Hearth & Home, Cartographer's Journal and Lantern Keeper get the mock's settings (settings.js) as
// typed configs, Flame Altars with its radius saved for the next launch, Hearth & Home with one preference changed, Lantern
// Keeper with its action row. Replaces the baseline scenes of PlatesScenes.cs when the preview starts (its own file, so the
// two lanes' files never meet). Kiln's own owners show what Kiln has: more settings than the mock's illustrative counts.
using System.Runtime.CompilerServices;

#pragma warning disable CA2255 // the preview's own start: its scene table gets the Settings scenes

namespace Kiln.UiPreview;

internal static unsafe class PlatesSettings
{
    [ModuleInitializer]
    internal static void Register()
    {
        PlateScenes.Use("settings", "C3", r => Scene(r, null, null));
        PlateScenes.Use("focused-setting", "C3", r => Scene(r, "flame-altars", "flame-altars/mapAndCompass.trackingRadius"));
        // plate 08 is also the shell's (C1's PlatesShell.cs: UseShell): this page's scene replaces that shell-only one
        PlateScenes.Use("settings-4k", "C3", r => Scene(r, "flame-altars", "flame-altars/mapAndCompass.trackingRadius"));
        PlateScenes.Use("mod-actions", "C3", r => Scene(r, "lantern-keeper", "lantern-keeper/waylights.lanternLight"));
    }

    // ---- the mock's settings (settings.js), as the mods would declare them ----

    public enum PinPriority { NearestAltar, HighestLevel, PinnedAltar }
    // plate 16's swatches and item slots (lane C6): the mock's marker colours (ui.js colors) and offerings (ui.js items: the
    // game's Spark, Resin, Amber and Shroud Core, by their debug names in the catalog Kiln ships)
    public enum CompassColour { [Swatch("#F5C558")] Gold, [Swatch("#93CDDB")] Frost, [Swatch("#BE9CDB")] Heather, [Swatch("#A5C890")] Leaf }
    public enum Offering
    {
        [ItemIcon("Material_T1_Flame_Essence_Spark")] Spark,
        [ItemIcon("Material_T1_Resin")] Resin,
        [ItemIcon("Material_T2_Amber")] Amber,
        [ItemIcon("Material_T1_Fog_Core01_ShroudCore")] ShroudCore,
    }

    public sealed class AltarMap
    {
        [Comment("Mark your pinned Flame Altar on the compass.")]
        public bool ShowAltarPins { get; set; } = true;

        [Comment("Choose how far from a Flame Altar its compass pin remains visible. The ledger reads this distance when the game starts.")]
        [Range(40, 240, 10, Unit = "m"), RequiresRestart]
        public int TrackingRadius { get; set; } = 160;

        [Comment("Choose which pin takes priority when more than one altar is in range.")]
        public PinPriority PinPriority { get; set; } = PinPriority.NearestAltar;
    }

    public sealed class AltarLooks
    {
        [Comment("Choose the colour of your altar marker on the compass.")]
        public CompassColour CompassColour { get; set; } = CompassColour.Gold;

        [Comment("Choose the offering to track in the altar ledger.")]
        public Offering TrackedOffering { get; set; } = Offering.Spark;

        [Comment("The host sets how many Flame Altars the world can hold. Embervale currently allows six.")]
        [Range(1, 12), Synced]
        public int WorldAltarLimit { get; set; } = 6;
    }

    public sealed class AltarConfig
    {
        public AltarMap MapAndCompass { get; set; } = new();
        public AltarLooks AppearanceAndOfferings { get; set; } = new();
    }

    public enum SettlementOrder { ByName, ByRegion }

    public sealed class HearthLedger
    {
        [Comment("Show the name of each settlement beside its ledger entry.")]
        public bool SettlementNames { get; set; } = true;

        [Comment("Choose how settlements are ordered when you open the ledger.")]
        public SettlementOrder SortSettlements { get; set; } = SettlementOrder.ByName;
    }

    public sealed class HearthConfig
    {
        public HearthLedger SettlementLedger { get; set; } = new();
    }

    public enum JournalOrder { ByRegion, MostRecent }

    public sealed class JournalLandmarks
    {
        [Comment("Display your field notes beside discovered landmarks.")]
        public bool ShowFieldNotes { get; set; } = true;

        [Comment("Choose how to group the landmarks in your journal.")]
        public JournalOrder JournalOrder { get; set; } = JournalOrder.ByRegion;
    }

    public sealed class JournalConfig
    {
        public JournalLandmarks Landmarks { get; set; } = new();
    }

    public enum LanternLight { WarmAmber, MoonWhite, ShroudBlue }

    public sealed class LanternWaylights
    {
        [Comment("Choose the light used for newly placed lanterns. Existing lanterns keep their colour until you relight them.")]
        public LanternLight LanternLight { get; set; } = LanternLight.WarmAmber;

        [Comment("Light your waylights automatically as the sun sets.")]
        public bool KindleAtDusk { get; set; } = true;
    }

    public sealed class LanternConfig
    {
        public LanternWaylights Waylights { get; set; } = new();
    }

    // ---- a mod with many settings (the shell scenes settings-many and settings-many-large: the row density, 0.2.0-dev.32.3,
    // HadToRegister's "imagine scrolling through all the settings of Unified EML Tweaks") ----

    public enum StackRule { Vanilla, Doubled, Unlimited }

    public sealed class TweaksInventory
    {
        [Comment("Multiply how many items fit in one stack.")]
        [Range(1, 10, 0.5)]
        public double StackSize { get; set; } = 2;

        [Comment("Raise the weight you can carry before you slow down.")]
        [Range(0, 500, 10, Unit = "kg")]
        public int CarryWeight { get; set; } = 150;

        [Comment("Keep your backpack when you die.")]
        public bool KeepInventory { get; set; }

        [Comment("Choose how ammunition stacks.")]
        public StackRule AmmoStacks { get; set; } = StackRule.Doubled;

        [Comment("Take items out of nearby chests when you craft.")]
        public bool CraftFromChests { get; set; } = true;

        [Comment("How far crafting reaches for chests.")]
        [Range(5, 60, 5, Unit = "m"), RequiresRestart]
        public int ChestRange { get; set; } = 25;
    }

    public sealed class TweaksWorld
    {
        [Comment("No fall damage while gliding.")]
        public bool SafeLanding { get; set; } = true;

        [Comment("Multiply how fast the day passes.")]
        [Range(0.25, 4, 0.25)]
        public double DayLength { get; set; } = 1;

        [Comment("Keep torches lit forever.")]
        public bool EternalTorches { get; set; }

        [Comment("Multiply how much stamina sprinting costs.")]
        [Range(0, 2, 0.1)]
        public double SprintCost { get; set; } = 0.5;

        [Comment("Show the shroud timer on the HUD.")]
        public bool ShroudTimer { get; set; } = true;

        [Comment("Choose the colour of the build grid.")]
        public CompassColour GridColour { get; set; } = CompassColour.Frost;

        [Comment("The name shown over your base on the map.")]
        public string BaseName { get; set; } = "Hollow Pine";
    }

    // a setting with a long description (Busy Hands' "Top up existing stacks", seven lines in HadToRegister's screenshot of the
    // setting inspector, 12-01): the shell scenes settings-details and settings-details-large inspect it
    public sealed class TweaksWorkshop
    {
        [Comment("Finished items go first onto a stack of the same item a Magic chest already holds that has room left, then into a " +
                 "Magic chest that already holds the item, and only then into the first chest with a free slot (0.2.8). Off: as before " +
                 "0.2.8 (Kiln's own rule, which keeps no item together once its stacks are full).")]
        public bool TopUpExistingStacks { get; set; } = true;
    }

    public sealed class TweaksConfig
    {
        public TweaksInventory InventoryAndCrafting { get; set; } = new();
        public TweaksWorld WorldAndHud { get; set; } = new();
        public TweaksWorkshop Workshop { get; set; } = new();
    }

    /// <summary>A Settings form of 13 fields in two sections (Unified EML Tweaks' size), the second field inspected (or
    /// <paramref name="inspected"/>, a field of the form, which the form then scrolls to).</summary>
    internal static void ManyScene(PlateRun r, string inspected = "inventoryAndCrafting.carryWeight")
    {
        Fixture(r);
        var root = Path.Combine(r.Work, "session");
        var tweaks = Register<TweaksConfig>("unified-tweaks", "Unified Tweaks", root);
        tweaks.TrySet("inventoryAndCrafting.chestRange", 40, out _);  // one value saved for the next launch: its Needs restart badge
        Scene(r, "unified-tweaks", "unified-tweaks/" + inspected, fixture: false);
    }

    // ---- [ShowWhen] and sections that open and close (the shell scenes settings-needs, settings-sections, settings-section-focus) ----

    public enum WaterMotion { Still, Fountain, Cascade }

    public sealed class WaterSection
    {
        [Comment("Show this water.")]
        public bool Enabled { get; set; } = true;

        [Comment("How the water moves.")]
        public WaterMotion Motion { get; set; } = WaterMotion.Still;

        [Comment("How high the water rises.")]
        [ShowWhen(nameof(Motion), WaterMotion.Fountain, WaterMotion.Cascade), Range(1, 12, 0.5, Unit = "m")]
        public float Height { get; set; } = 3;

        [Comment("Water drops around it.")]
        [ShowWhen(nameof(Motion), WaterMotion.Fountain)]
        public bool Spray { get; set; } = true;

        [Comment("Make the water glow.")]
        public bool SelfGlow { get; set; }

        [Comment("How strongly the water glows.")]
        [ShowWhen(nameof(SelfGlow)), Range(0, 100, 5, Unit = "%")]
        public int Glow { get; set; } = 40;

        [Comment("How far away it can be seen.")]
        [Range(20, 200, 10, Unit = "m")]
        public int ViewDistance { get; set; } = 80;
    }

    public sealed class WaterConfig
    {
        public WaterSection Garden { get; set; } = new();
        [Collapsed] public WaterSection Harbour { get; set; } = new();
        [Collapsed] public WaterSection MarketSquare { get; set; } = new();
        [Collapsed] public WaterSection Courtyard { get; set; } = new();
        [Collapsed] public WaterSection OldMill { get; set; } = new();
    }

    /// <summary>A form of five sections of one class, four closed, one of those with a changed setting; <paramref name="caption"/>:
    /// the section whose caption has the focus (null: the inspected setting's row).</summary>
    internal static void SectionsScene(PlateRun r, string inspected, string? caption = null, bool picked = false, string? search = null)
    {
        Fixture(r);
        var water = Register<WaterConfig>("water-shows", "Water Shows", Path.Combine(r.Work, "session"));
        water.TrySet("harbour.motion", "Fountain", out _);
        if (picked)
        {
            water.TrySet("garden.motion", "Fountain", out _);
            water.TrySet("garden.selfGlow", true, out _);
        }
        Scene(r, "water-shows", "water-shows/" + inspected, fixture: false, focus: caption is null ? null : "section:water-shows/" + caption);
        if (search is not null && KilnShell.Provided(ShellSection.Settings) is PageSettings page)
        {
            page.FormTerm = search;
            r.Settle(4);
        }
    }

    /// <summary>The same form with Motion on Still and a click of the pointer on its arrow: what it controls, greyed.</summary>
    internal static void PeekScene(PlateRun r)
    {
        SectionsScene(r, "garden.motion");
        foreach (var held in (int[])[0, 1, 0])
        {
            Plates.Mouse(393, 437, held);
            r.Frame();
        }
        Plates.Mouse(-1000, -1000, 0);
        r.Settle(4);
        if (KilnShell.Provided(ShellSection.Settings) is PageSettings page && !page.Rows.Any(x => x.Key == "water-shows/garden.height" && x.Depth == 1))
            throw new InvalidOperationException("the click did not open Motion's arrow");
    }

    // ---- settings that hold items (the shell scenes settings-items*; mod API 1.0) ----

    public sealed class LootSettings
    {
        [Comment("Pick up what lies on the ground around you.")]
        public bool PickUp { get; set; } = true;

        [Comment("Items that are never picked up."), ItemPicker]
        public List<string> NeverPickUp { get; set; } =
            ["Material_T1_Resin", "Material_T2_Amber", "Material_T1_Flame_Essence_Spark", "Material_T1_Fog_Core01_ShroudCore", "OtherMod_Lantern"];

        [Comment("The bait the trap uses."), ItemPicker("Materials", "Consumables")]
        public string Bait { get; set; } = "Material_T1_Resin";

        [Comment("Always sold."), ItemPicker]
        public List<uint> AlwaysSold { get; set; } = [];

        [Comment("How far loot is picked up from.")]
        [Range(2, 40, 1, Unit = "m")]
        public int Radius { get; set; } = 20;
    }

    /// <summary>A form with settings that hold items; with <paramref name="open"/> (such a setting) its item page, searched for
    /// <paramref name="search"/> or in the view <paramref name="view"/>.</summary>
    internal static void ItemsScene(PlateRun r, string? open = null, string search = "", int view = 0)
    {
        Fixture(r);
        Register<LootSettings>("loot-rules", "Loot Rules", Path.Combine(r.Work, "session"));
        // the game's own list is read from the game: here every item Kiln ships a name for
        GameItemCatalog.TextsInOverride = () => true;
        GameItemCatalog.IdsOverride = () => ([.. ItemCatalog.ShippedDebugNames().Select(x => x.Id)], []);
        GameItemCatalog.Synchronous = true;
        _ = GameItemCatalog.Ready;
        Scene(r, "loot-rules", "loot-rules/" + (open ?? "neverPickUp"), fixture: false);
        if (open is null || KilnShell.Provided(ShellSection.Settings) is not PageSettings page) return;
        var f = SettingsOwners.Source("loot-rules")!.Owner().Fields.Single(x => x.Key == "loot-rules/" + open);
        page.OpenItems(f, f.Value);
        page.ItemRows.SetSearch(f.Items!, search);
        if (view > 0) page.ItemRows.View = view;
        r.Settle(4);
        page.Back(new ShellPageContext(KilnShell.Nav));  // the next scene starts on the form
    }

    // ---- a mod's settings in the player's language (the shell scenes settings-translated*; since 1.0.0) ----

    public enum LeftBehind { StaysThere, GoesToTheChest, IsSold }

    public sealed class PickupSettings
    {
        [Comment("Pick up what lies on the ground around you.")]
        public bool PickUp { get; set; } = true;

        [Comment("How far loot is picked up from.")]
        [Range(2, 40, 1, Unit = "m")]
        public int Radius { get; set; } = 20;
    }

    public sealed class KeepSettings
    {
        [Comment("How many of each item you keep, in your backpack and all your bases together.")]
        [Range(0, 5000, 50, SoftMax = true)]
        public int MostOfEach { get; set; } = 1000;

        [Comment("What happens to the rest.")]
        public LeftBehind TheRest { get; set; } = LeftBehind.StaysThere;

        [Comment("Say what was sold in the chat.")]
        public bool TellMe { get; set; }
    }

    public sealed class TranslatedConfig
    {
        public PickupSettings Pickup { get; set; } = new();
        public KeepSettings Keep { get; set; } = new();
    }

    // locales/de.json of the scene's mod; "keep.tellMe" has no text, so it stays as the code names it
    private const string GermanSettings = """
        { "config": {
            "pickup": {
              "name": "Aufheben",
              "pickUp": { "name": "Automatisch aufheben", "description": "Hebt auf, was um dich herum am Boden liegt." },
              "radius": { "name": "Reichweite", "description": "Aus welcher Entfernung Beute aufgehoben wird." }
            },
            "keep": {
              "name": "Behalten",
              "mostOfEach": { "name": "Höchstmenge je Gegenstand",
                "description": "So viele von jedem Gegenstand behältst du, im Rucksack und in allen deinen Basen zusammen." },
              "theRest": { "name": "Was übrig bleibt", "description": "Was mit dem Rest geschieht.",
                "options": { "StaysThere": "Bleibt liegen", "GoesToTheChest": "Kommt in die Truhe", "IsSold": "Wird verkauft" } }
            }
        } }
        """;

    /// <summary>A mod's Settings form with Kiln's menu in German and the mod's names and descriptions from its locale
    /// file.</summary>
    internal static void TranslatedScene(PlateRun r)
    {
        Fixture(r);
        var root = Path.Combine(r.Work, "session");
        Directory.CreateDirectory(Path.Combine(root, "locales"));
        File.WriteAllText(Path.Combine(root, "locales", "de.json"), GermanSettings);
        Register<TranslatedConfig>("tidy-pockets", "Tidy Pockets", root);
        var folder = KilnText.Directory;
        KilnText.Directory = RuntimeLocales();
        PlayerLook.Use(PlayerLook.Current with { Language = "de" });
        try { Scene(r, "tidy-pockets", "tidy-pockets/keep.mostOfEach", fixture: false); }
        finally
        {
            KilnText.Directory = folder;
            PlayerLook.Use(PlayerLook.Current with { Language = LookSettings.Default.Language });
        }
    }

    internal static string RuntimeLocales([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "..", "..", "..", "runtime", "locales"));

    // ---- the Settings directory with eighteen mods (the shell scenes settings-directory-many and -large: HadToRegister 12-01,
    // "only around 4-6 mods showing before you have to scroll") ----

    public sealed class FewSettings
    {
        public bool Enabled { get; set; } = true;
        public int Range { get; set; } = 10;
    }

    public sealed class SomeSettings
    {
        public bool Enabled { get; set; } = true;
        public int Range { get; set; } = 10;
        public double Speed { get; set; } = 1;
        public bool Sounds { get; set; } = true;
        public string Name { get; set; } = "Hearth";
        public bool Markers { get; set; }
        public int Limit { get; set; } = 4;
        public bool Notices { get; set; } = true;
        public double Scale { get; set; } = 1;
        public int Count { get; set; } = 3;
    }

    /// <summary>The Settings directory with the fixture's mods, Unified Tweaks and thirteen more (two of them changed, one with a
    /// long name); with <paramref name="key"/> (an ImGuiKey) pressed once when it shows (the focus starts on Kiln's tile).</summary>
    internal static void DirectoryScene(PlateRun r) => DirectoryScene(r, 0);

    internal static void DirectoryScene(PlateRun r, int key)
    {
        Fixture(r);
        var root = Path.Combine(r.Work, "session");
        Register<TweaksConfig>("unified-tweaks", "Unified Tweaks", root);
        string[] some = ["Busy Hands", "Kiln Auto Loot", "More Flame Altars", "Flamebound Ledger", "Living Legends", "Kiln Equipment",
            LongName];
        string[] few = ["Q Toggle", "Dressed to Kill", "Kilnwarden", "War Horse", "Multi Planter", "Smart Chests"];
        foreach (var n in some)
        {
            var c = Register<SomeSettings>(IdOf(n), n, root);
            if (n is "Kiln Auto Loot" or LongName) c.TrySet("range", 24, out _);  // a Modified badge in the list
        }
        foreach (var n in few) Register<FewSettings>(IdOf(n), n, root);
        // the focus as a player who opens Settings finds it (an earlier scene left it on Unified Tweaks' row): on Kiln's tile
        KilnShell.Nav.Go(ShellSection.Settings);
        KilnShell.Nav.PopToRoot();
        KilnShell.Nav.Focused("owner:" + SettingsOwners.KilnId);
        Scene(r, null, null, fixture: false);
        if (key == 0) return;
        Plates.Key(key, 1);
        r.Frame();
        Plates.Key(key, 0);
        r.Settle(4);
    }

    // a mod's name long enough to be cut in its row (the badge and the setting count beside it), with a Modified badge
    private const string LongName = "Ashen Roads: Inventory, Crafting and Storage Overhaul";

    private static string IdOf(string name) => new([.. name.ToLowerInvariant().Where(c => c is (>= 'a' and <= 'z') or ' ').Select(c => c == ' ' ? '-' : c)]);

    private static readonly Dictionary<string, ModContext> Contexts = [];
    private static IDisposable? _actions;
    private static string _relit = "Moon white";

    private static ConfigFile Register<T>(string id, string name, string folder) where T : class, new()
    {
        if (Config.Find(id) is { } done) return done;
        // the scene's own values: never what an earlier run of the preview saved
        try { File.Delete(Path.Combine(KilnPaths.Config, id + ".json")); }
        catch (IOException) { }
        if (!Contexts.TryGetValue(id, out var mod))
            Contexts[id] = mod = HostAccess.CreateContext(new ModInfo(id, name, "1.0.0", folder) { Side = ModSide.Both }, (ulong)(900 + Contexts.Count), folder);
        var outer = HostAccess.Current;
        HostAccess.Current = mod;
        try { return Config.Register<T>(); }
        finally { HostAccess.Current = outer; }
    }

    private static void Fixture(PlateRun r)
    {
        var root = Path.Combine(r.Work, "session");
        var kilnMods = PlatesFixture.Write(root, r.MockDir);
        ModCatalog.Sources = () => new CatalogSources
        {
            KilnRoot = Path.Combine(root, "kiln"), KilnMods = () => kilnMods, Side = "client", ProcessStartUtc = DateTime.UtcNow.AddMinutes(-5),
        };
        ModCatalog.WaitForSnapshot();
        var altars = Register<AltarConfig>("flame-altars", "Flame Altars", root);
        var hearth = Register<HearthConfig>("hearth-and-home", "Hearth & Home", root);
        Register<JournalConfig>("cartographers-journal", "Cartographer’s Journal", root);
        var lanterns = Register<LanternConfig>("lantern-keeper", "Lantern Keeper", root);
        // the review profile opens mid-session: one radius saved for the next launch, one personal preference
        altars.TrySet("mapAndCompass.trackingRadius", 180, out _);
        // plates 16 and 08: the world's altar limit is the server's (config sync, as on a Kiln server): a locked row
        using (var held = System.Text.Json.JsonDocument.Parse("""{ "appearanceAndOfferings": { "worldAltarLimit": 6 } }"""))
            altars.ApplyServerValues(held.RootElement, initial: true);
        hearth.TrySet("settlementLedger.sortSettlements", "ByRegion", out _);
        lanterns.TrySet("waylights.lanternLight", r.Spec.Scene == "mod-actions" ? "MoonWhite" : "WarmAmber", out _);
        _actions ??= Ui.AddSettingsActions("lantern-keeper", new UiSettingsActions
        {
            Caption = "Lantern Keeper actions",
            Description = "Relight the three nearby lanterns with your chosen light.",
            Buttons =
            [
                new("Apply to lanterns", () => _relit = "Moon white") { Kind = UiButtonKind.Primary },
                new("Restore lanterns", () => _relit = "Warm amber"),
            ],
            Status = () => "Nearby lanterns · " + _relit,
        });
        SettingsOwners.GraphicsListed = true;  // the shim has no graphics tools: list Graphics as a game client does
        ItemPictures(r);
        if (r.MockDir.Length == 0) r.Notes.Add("the mock's folder is not here: the fixture mods have no icons of their own");
    }

    // The offerings' slots: the game reads item icons from its own resources, which the shim has not; the mock's pictures of
    // the same items (its private folder: game art, read here, never copied into the tree) stand in, as the mods' icons do.
    // Without the mock the slots stay empty.
    private static readonly Dictionary<uint, UiImage?> Pictures = [];

    private static void ItemPictures(PlateRun r)
    {
        Pictures.Clear();  // a plate's own pictures (the run disposes them with the plate)
        var files = new Dictionary<uint, string>
        {
            [1536371128] = "spark.png", [4109728689] = "resin.png", [1862351329] = "amber.png", [1528590138] = "core.png",
        };
        SettingItems.Picture = id =>
        {
            if (Pictures.TryGetValue(id.Value, out var known)) return known;
            var file = r.MockDir.Length > 0 && files.TryGetValue(id.Value, out var name) ? Path.Combine(r.MockDir, "private", name) : null;
            var image = file is not null && File.Exists(file) ? Ui.LoadImage(file) : null;
            if (image is not null) r.Owned.Add(image);
            Pictures[id.Value] = image;
            return image;
        };
        if (r.MockDir.Length == 0) r.Notes.Add("the mock's folder is not here: the offerings' item slots are empty");
    }

    internal static void Scene(PlateRun r, string? owner, string? inspected, bool fixture = true, string? focus = null)
    {
        if (fixture) Fixture(r);
        var page = KilnShell.Provided(ShellSection.Settings) as PageSettings;
        if (page is null)
        {
            r.NotImplementedAll("the Settings page (PageSettings) is not in this tree");
            r.Settle();
            return;
        }
        page.Query = "";
        page.Inspected = inspected;
        // the section shown (its root: the directory), then the shell opens on it as from code; the shell opens itself. The
        // plate's field is the one the form remembers as focused (as after the player moved to it), so the inspector shows it
        KilnShell.Nav.Go(ShellSection.Settings);
        KilnShell.Nav.PopToRoot();
        if (owner is not null && inspected is not null)
        {
            KilnShell.Nav.Push("owner:" + owner);
            KilnShell.Nav.Focused(focus ?? "field:" + inspected);
            KilnShell.Nav.PopToRoot();
        }
        Plates.Mouse(-1000, -1000, 0);  // the pointer away: the inspector shows the field the plate inspects
        if (!UiWidgets.Available) r.NotImplementedAll("kiln.ui.widgets is not in this tree: the page draws today's Settings");
        // the shell as C1's scenes open it (the header's world and connection, the request, the frames for the art's reads)
        PlatesShell.Open(r, ShellSection.Settings, owner is null ? null : "owner:" + owner);
    }
}
