// SPDX-License-Identifier: MIT
// Crafting menus (Forge: container screens + ScreenEvent.Render to draw next to them):
//  - tabs and subcategories of the game's own crafting menu (kiln.craftmenu, implemented by kiln.content's hook on the
//    menu's category lookup; the game draws them itself, with its look, focus and gamepad navigation);
//  - info panels next to the open crafting menu (Kiln's overlay, game look), knowing the station, the workshop and
//    the selected recipe; their buttons take the mouse while it is over them, the keyboard stays the game's.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>Where a crafting panel sits.</summary>
public enum CraftingPanelAnchor
{
    /// <summary>Along the right edge of the screen (the crafting menu's details are on the left and centre).</summary>
    Right,
    /// <summary>Along the left edge of the screen.</summary>
    Left,
    /// <summary>Above the bottom edge, centred.</summary>
    Bottom,
}

/// <summary>Options of a crafting panel.</summary>
public sealed record CraftingPanelOptions
{
    /// <summary>Where the panel sits. Default right.</summary>
    public CraftingPanelAnchor Anchor { get; init; } = CraftingPanelAnchor.Right;
    /// <summary>Width in pixels at scale 1 (height fits the contents).</summary>
    public float Width { get; init; } = 340;
    /// <summary>The panel's look; <see cref="UiStyle.Player"/> by default (the game's look unless the player chose another;
    /// before 0.2.0-dev.29.16 the default was <see cref="UiStyle.Game"/>).</summary>
    public UiStyle Style { get; init; } = UiStyle.Player;

    /// <summary>Your own theme for the panel (<see cref="Ui.Themes.Define"/>), over <see cref="Style"/>. Since 0.2.0-dev.29.16.</summary>
    public UiTheme? Theme { get; init; }
    /// <summary>Show only when this returns true (e.g. one workshop); null = every crafting menu.</summary>
    public Func<CraftingScreen, bool>? When { get; init; }
    /// <summary>Buttons in the panel take the mouse while it is over the panel.</summary>
    public bool Interactive { get; init; } = true;
    /// <summary>Also show at a production station's screen (a kiln, smelter, loom, seed bed: <see cref="CraftingScreen.IsFactory"/>),
    /// with its <see cref="CraftingScreen.Station"/> entity. Off by default: a panel written for crafting menus (a recipe, the
    /// menu's tabs) has nothing to show there. <see cref="CraftingScreen.Workshop"/> may be 0 or another station's there.
    /// Since 0.2.0-dev.29.15.</summary>
    public bool AtFactories { get; init; }
    /// <summary>Also show at the Gem Forge's own screen (<see cref="HudScreen.ShroudForge"/>, <see cref="CraftingScreen.IsGemForge"/>), with the
    /// forge's entity in <see cref="CraftingScreen.Station"/>: the place for a mod's own action there, such as a button that opens its
    /// page. Off by default: the forge draws no crafting menu. Since 1.0.</summary>
    public bool AtGemForge { get; init; }

    /// <summary>The id the place is kept under that the player dragged the panel to, unique among your mod's crafting panels; null
    /// = the panel's title (its English one). Give one to a panel whose title you translate yourself or change. The place belongs
    /// to your mod id and this id, the same in every game start and after your mod adds the panel again; two panels of your mod
    /// with the same id still get their own places, in the order they are added. Since 1.0; before, the place belonged to a
    /// running number and was lost when the panel was added again or other mods loaded first.</summary>
    public string? PlacementId { get; init; }
}

/// <summary>A tab or subcategory Kiln added to the game's crafting menu.</summary>
public sealed class CraftingMenuAddition : IDisposable
{
    internal ulong Handle;
    internal ModContext? Owner;
    /// <summary>The <c>keen::WorkshopId</c> of the station whose menu it was added to.</summary>
    public uint Workshop { get; internal init; }
    /// <summary>True for a tab, false for a subcategory.</summary>
    public bool IsTab { get; internal init; }

    /// <summary>Its label, as given. Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    public UiText Label { get; internal init; } = new("");

    /// <summary>Its name for players: <see cref="Label"/> in the game's language; never null or empty ("Mod tab" or "Mod
    /// subcategory" when the label has no text). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    public string DisplayName => Label.ToString() is { Length: > 0 } text ? text : IsTab ? "Mod tab" : "Mod subcategory";

    /// <summary>The recipe ids it lists, as given (each once, in their first order). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    public IReadOnlyList<uint> Recipes { get; internal init; } = [];

    /// <summary>The tab it was added to with <see cref="Ui.Crafting.AddSubcategoryTo"/> (it stays in that tab, and goes when the tab
    /// is disposed); null for a tab and for a subcategory added with <see cref="Ui.Crafting.AddSubcategory"/> (where it sits:
    /// <see cref="Ui.Crafting.Tabs"/>). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
    public CraftingMenuAddition? InTab { get; internal init; }

    /// <summary>Disposed, or taken out with its tab.</summary>
    internal bool Gone => Handle == 0 || InTab is { Handle: 0 };

    /// <summary>Takes it out of the menu (the menu shows the change when it next rebuilds its lists: reopen it). A tab takes the
    /// subcategories added to it with <see cref="Ui.Crafting.AddSubcategoryTo"/> along.</summary>
    public unsafe void Dispose()
    {
        if (Handle == 0) return;
        if (UiNative.Craft != null) UiNative.Craft->Remove(Handle);
        Ui.Crafting.Forget(this);
        Handle = 0;
    }
}

/// <summary>A tab of a workshop's crafting menu, as the menu shows it once it rebuilds its lists: the game's tabs, then those mods
/// added in the order they were added (<see cref="Ui.Crafting.Tabs"/>). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
/// <param name="Workshop">The workshop whose menu it is (<c>keen::WorkshopId</c>; 0: the player's own crafting).</param>
/// <param name="Index">Its place in the menu: the <c>tab</c> <see cref="Ui.Crafting.AddSubcategory"/> takes.</param>
/// <param name="Group">Its GUID in the menu's data (<c>FbUiCraftingRecipeGroup.groupId</c>): for the game's tabs the one
/// <see cref="CraftingGroupRef.Group"/> and the <see cref="CraftingGroups"/> constants name; Kiln's own for a mod's tab.</param>
/// <param name="Label">Its label in the language asked: the game's text for the game's tabs (Kiln's English word while it is
/// not there, with the reason), the mod's text for a mod's.</param>
/// <param name="Mod">The id of the mod that added it; <c>"kiln"</c> for one Kiln or a native plugin added; null for the game's own.</param>
/// <param name="Subcategories">Its lists (the headings under it), in the menu's order.</param>
public sealed record CraftingMenuTab(uint Workshop, int Index, Guid Group, GameLabel Label, string? Mod,
    IReadOnlyList<CraftingMenuSubcategory> Subcategories)
{
    /// <summary>The tab's name for players (<see cref="GameLabel.DisplayName"/> of <see cref="Label"/>; never null or empty).</summary>
    public string DisplayName => Label.DisplayName;

    /// <summary>One of the game's own tabs.</summary>
    public bool IsGame => Mod is null;

    /// <summary>The tab in one line, for a log.</summary>
    public override string ToString() => $"[{Index}] {DisplayName}{(Mod is null ? "" : $" ({Mod})")}";
}

/// <summary>A list (subcategory) of a crafting menu tab: the game heads it "Tab — Subcategory" (<see cref="CraftingMenuTab.Subcategories"/>).
/// Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
/// <param name="Index">Its place in the tab.</param>
/// <param name="Id">Its GUID in the menu's data (<c>FbUiCraftingRecipeSet.recipeSetId</c>; <see cref="Guid.Empty"/> for a tab's unnamed
/// list): the subcategory a <see cref="CraftingGroupRef"/> names.</param>
/// <param name="Label">Its heading in the language asked: the game's text, or a mod's; for an unnamed list the game's "Unassorted".</param>
/// <param name="Mod">The id of the mod that added it (a mod's tab's unnamed list: that mod's); <c>"kiln"</c> for one Kiln or a native plugin
/// added; null for the game's own.</param>
public sealed record CraftingMenuSubcategory(int Index, Guid Id, GameLabel Label, string? Mod)
{
    /// <summary>The heading's name for players (<see cref="GameLabel.DisplayName"/> of <see cref="Label"/>; never null or empty).</summary>
    public string DisplayName => Label.DisplayName;

    /// <summary>The subcategory in one line, for a log.</summary>
    public override string ToString() => $"[{Index}] {DisplayName}{(Mod is null ? "" : $" ({Mod})")}";
}

public static unsafe partial class Ui
{
    /// <summary>The game's crafting menus: <c>Ui.Crafting.Current</c>, <c>AddPanel</c>, <c>AddTab</c>, <c>AddSubcategory</c>,
    /// <c>AddSubcategoryTo</c>, <c>Tabs</c>.</summary>
    [ClientOnly]
    public static partial class Crafting
    {
        private sealed class Panel(UiText title, Action<UiDraw, CraftingScreen> draw, CraftingPanelOptions options, ModContext? owner)
        {
            public readonly UiText Title = title;
            public readonly Action<UiDraw, CraftingScreen> Draw = draw;
            public readonly CraftingPanelOptions Options = options;
            public readonly ModContext? Owner = owner;
            // "###kiln.w." + the owner + the key + a hash (UiWindowIds.cs): imgui.ini keeps the dragged place under it
            public readonly string Id = UiWindowIds.Acquire(owner?.Info.Id ?? "kiln",
                "crafting-panel:" + UiWindowIds.KeyOf(options.PlacementId, title?.For("en") ?? ""));
            private int _idReleased;
            public volatile bool Disposed;

            /// <summary>The panel is gone: the next one of the same name gets its id, and with it the place. Once.</summary>
            public void ReleaseId()
            {
                if (Interlocked.Exchange(ref _idReleased, 1) == 0) UiWindowIds.Release(Id);
            }
        }

        private static readonly object Lock = new();
        private static Panel[] _panels = [];
        private static readonly List<CraftingMenuAddition> Additions = new();
        private static volatile bool _visible;
        private static volatile bool _factory;  // the open screen is a production station's (only AtFactories panels show)
        private static volatile bool _forge;    // the open screen is the Gem Forge's own (only AtGemForge panels show)
        private static StrongBox<CraftingScreen> _current = new(default);

        /// <summary>The crafting menu open now (station or own, workshop, selected recipe), or null.</summary>
        public static CraftingScreen? Current => Screens.Current.Crafting;

        /// <summary>The menu extension works on this build (kiln.craftmenu: the client's kiln.content).</summary>
        public static bool MenuAvailable => UiNative.Craft != null;

        /// <summary>A panel drawn next to every open crafting menu (or those <see cref="CraftingPanelOptions.When"/>
        /// picks), with the menu's <see cref="CraftingScreen"/>; at production stations' screens too with
        /// <see cref="CraftingPanelOptions.AtFactories"/>, at the Gem Forge's with <see cref="CraftingPanelOptions.AtGemForge"/>. Render thread, every frame while shown. Owned by the calling mod;
        /// Dispose removes it. A late call (your mod has unloaded: its own thread, a timer or an await that resumes after the unload)
        /// adds no panel: its handle disposes nothing (since 1.0).</summary>
        public static IDisposable AddPanel(UiText title, Action<UiDraw, CraftingScreen> draw, CraftingPanelOptions? options = null)
        {
            ArgumentNullException.ThrowIfNull(draw);
            // a late call: no panel, neither Kiln's own nor one a gone mod's code would draw
            if (!ModContext.TryCaller("Ui.Crafting.AddPanel", null, out var owner, draw)) return UiModCalls.Nothing();
            UiEngine.EnsureStarted();
            UiModCalls.Watch(owner);
            var p = new Panel(title, draw, options ?? new CraftingPanelOptions(), owner);
            lock (Lock) _panels = [.. _panels, p];
            Recount();
            var handle = new UiEngine.Handle(() =>
            {
                p.Disposed = true;
                lock (Lock) _panels = _panels.Where(x => x != p).ToArray();
                LetGo(p);  // a focused panel gives the keyboard and the controller back (UiPanelFocus.cs)
                p.ReleaseId();
                Recount();
            });
            Handles.AddOrUpdate(handle, p);
            return handle;
        }

        /// <summary>A new tab in the crafting menu of <paramref name="workshop"/> (keen::WorkshopId; 0 = the player's own
        /// crafting), with one subcategory holding <paramref name="recipes"/> (recipe ids; the player sees the ones
        /// unlocked for them). Its icon is the one of the game's tab <paramref name="iconFromTab"/> (-1, or an index past the
        /// game's tabs: the game's last). The game sizes its menu by the largest tab count in its data, so a workshop already at
        /// that count gets no new tab (null, and a warning in kiln.log naming your mod). Shown when the menu next rebuilds its
        /// lists (open it again). Owned by the calling mod. A late call
        /// (your mod has unloaded: its own thread, a timer or an await that resumes after the unload) adds nothing and returns null
        /// (since 1.0), as do <see cref="AddSubcategory"/> and <see cref="AddSubcategoryTo"/>.</summary>
        /// <remarks>The tab's own list is its first. The game knows a tab's first list by its place and never reads its label: it
        /// heads it "Unassorted", or with the tab's name alone when the tab has no other list. For a tab of headings, give it
        /// no recipes of its own and add each list with <see cref="AddSubcategoryTo"/>: the game shows nothing for the empty
        /// first list, so each of them has its own heading (read in the game's code; not yet seen in a running game).
        /// <see cref="Tabs"/> reads the menu back with the tab in, without an empty first list when the tab has others.</remarks>
        public static CraftingMenuAddition? AddTab(uint workshop, UiText label, IEnumerable<uint> recipes, int iconFromTab = -1) =>
            Add(true, workshop, iconFromTab, label, recipes, null);

        /// <summary>A new subcategory with its own label at the end of tab <paramref name="tab"/> of
        /// <paramref name="workshop"/>'s crafting menu. Recipes in it are not also placed automatically.</summary>
        /// <remarks>
        /// <para><paramref name="tab"/> is the tab's index in the menu as it shows (<see cref="CraftingMenuTab.Index"/> of
        /// <see cref="Tabs"/>): the game's tabs, then the tabs mods added, in the order they were added. -1 = the last tab now: the
        /// workshop's last mod tab when it has one (the subcategory then stays in that tab, and goes with it: when that is another
        /// mod's tab, kiln.log says so under your mod's name), else the game's last tab. For a tab your mod added,
        /// <see cref="AddSubcategoryTo"/> is surer: an index into mods' tabs moves when another mod's tab comes or goes.</para>
        /// <para>A tab that is not there (an index past the tabs, or a negative one other than -1), or a tab with the most lists the
        /// game's menu holds, is refused: null, and one warning in kiln.log naming your mod and the tab. Since 0.2.0-dev.33.23;
        /// before, an index past the game's tabs (and -1 after a mod's tab) went into the game's last tab without a word. An index
        /// taken before the game's UI is up and missing when the menu rebuilds is said in kiln.log then, once, and the subcategory
        /// is not shown.</para>
        /// <para>A late call (your mod has unloaded) adds nothing and returns null (since 1.0).</para>
        /// </remarks>
        public static CraftingMenuAddition? AddSubcategory(uint workshop, int tab, UiText label, IEnumerable<uint> recipes) =>
            Add(false, workshop, tab, label, recipes, null);

        /// <summary>A new subcategory (a heading with its own list) at the end of <paramref name="tab"/>, a tab a mod added with
        /// <see cref="AddTab"/>, wherever that tab sits in the menu; the game heads it "Tab — <paramref name="label"/>". Recipes in
        /// it are not also placed automatically. Disposing the tab takes it along. Null, with one warning in kiln.log naming your
        /// mod and the tab, when <paramref name="tab"/> is a subcategory or disposed, when the tab already has the most lists the
        /// game's menu holds, and on a Kiln whose crafting menu extension predates it. Shown when the menu next rebuilds its lists
        /// (open it again). Owned by the calling mod. A late call (your mod has unloaded) adds nothing and returns null
        /// (since 1.0). Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
        /// <param name="tab">What <see cref="AddTab"/> returned (yours or another mod's: when another mod's tab goes, your
        /// subcategory goes with it and kiln.log says so under your mod's name).</param>
        /// <param name="label">The heading.</param>
        /// <param name="recipes">The recipe ids it lists (the player sees the ones unlocked for them).</param>
        /// <example><code>
        /// var tab = Ui.Crafting.AddTab(alchemist, "Spells", [], iconFromTab: 1);   // no recipes of its own: headings only
        /// if (tab is not null)
        ///     foreach (var (school, ids) in schools) Ui.Crafting.AddSubcategoryTo(tab, school, ids);
        /// </code></example>
        public static CraftingMenuAddition? AddSubcategoryTo(CraftingMenuAddition tab, UiText label, IEnumerable<uint> recipes)
        {
            ArgumentNullException.ThrowIfNull(tab);
            return Add(false, tab.Workshop, -1, label, recipes, tab);
        }

        /// <summary>The tabs of <paramref name="workshop"/>'s crafting menu (0: the player's own crafting) as the menu shows them
        /// once it rebuilds its lists: the game's tabs, then those mods added, in the order they were added, each with its
        /// subcategories; <see cref="CraftingMenuTab.Index"/> is the index <see cref="AddSubcategory"/> takes. Labels in
        /// <paramref name="language"/> (a key the game ships, as <c>Content.ItemGroups</c> takes; null: the player's game
        /// language). Additions the menu cannot show are not in it. Empty before the game's UI has started, for a workshop the menu
        /// does not have, where the crafting menu extension is off and on a Kiln that predates it. Any thread; never waits and
        /// never throws. Since 0.2.0-dev.33.23 (mod API 0.2.71).</summary>
        /// <param name="workshop">The workshop (<c>keen::WorkshopId</c>; <c>Ui.Crafting.Current.Workshop</c> while a station's menu is
        /// open).</param>
        /// <param name="language">A language the game ships, or null for the player's game language.</param>
        /// <example><code>
        /// var ammo = CraftingGroupRef.Parse(CraftingGroups.Alchemist.Ammo).Group;
        /// var index = Ui.Crafting.Tabs(alchemist).FirstOrDefault(t => t.Group == ammo)?.Index ?? -1;
        /// </code></example>
        [AnyThread]
        public static IReadOnlyList<CraftingMenuTab> Tabs(uint workshop, string? language = null)
        {
            try
            {
                var t = UiNative.Craft;
                if (t == null || !UiNative.CraftHasV2) return [];
                var json = NativeText.Read((b, cap, len) => t->Tabs(workshop, b, cap, len), out var rc);
                return rc == UiNative.Ok ? ParseTabs(json, workshop, GameTextStore.Resolve(language)) : [];
            }
            catch (Exception)
            {
                return [];
            }
        }

        /// <summary>The menu configuration and Kiln's additions as JSON (0 = every workshop).</summary>
        public static string Describe(uint workshop = 0)
        {
            var t = UiNative.Craft;
            if (t == null) return "{\"menu\":false}";
            var text = NativeText.Read((b, cap, len) => t->Describe(workshop, b, cap, len), out var rc);
            return rc == UiNative.Ok ? text : "{}";
        }

        // kiln.craftmenu's refusals (kiln_ui.h): NOT_FOUND = the tab is not there, UNAVAILABLE = no room (or the extension is off)
        private const int NotFound = 2;

        private static CraftingMenuAddition? Add(bool tab, uint workshop, int index, UiText label, IEnumerable<uint> recipes,
            CraftingMenuAddition? into)
        {
            ArgumentNullException.ThrowIfNull(label);
            ArgumentNullException.ThrowIfNull(recipes);
            // a late call adds nothing, not even as Kiln's own (whose additions no unload takes back)
            var api = tab ? "Ui.Crafting.AddTab" : into is not null ? "Ui.Crafting.AddSubcategoryTo" : "Ui.Crafting.AddSubcategory";
            if (!UiModCalls.TryOwner(api, out var owner)) return null;
            var t = UiNative.Craft;
            if (t == null) return null;
            var ids = recipes.Distinct().ToArray();
            string What() => tab ? $"tab '{label}' for workshop 0x{workshop:x8}"
                : into is not null ? $"subcategory '{label}' for tab '{into.Label}' of workshop 0x{workshop:x8}"
                : $"subcategory '{label}' for tab {index} of workshop 0x{workshop:x8}";
            void Refused(string why) =>
                UiEngine.Log(LogLevel.Warn, $"crafting menu: mod '{owner?.Info.Id ?? "kiln"}': {What()} refused: {why}");
            if (into is not null)
            {
                if (!into.IsTab) { Refused("that is a subcategory, not a tab"); return null; }
                if (into.Gone) { Refused("that tab was disposed"); return null; }
                if (!UiNative.CraftHasV2) { Refused("this Kiln's crafting menu extension predates AddSubcategoryTo"); return null; }
            }
            ulong h = 0;
            int rc;
            var text = Utf8.Of(label.ToJson());
            var who = UiModCalls.OwnerId(owner);  // the warnings of a later rebuild name the mod
            fixed (uint* p = ids)
                rc = tab ? t->TabAdd(who, workshop, index, text, p, (uint)ids.Length, &h)
                    : into is not null ? t->SetAddTo(who, into.Handle, text, p, (uint)ids.Length, &h)
                    : t->SetAdd(who, workshop, index, text, p, (uint)ids.Length, &h);
            if (rc != UiNative.Ok)
            {
                var where = workshop == 0 ? "0" : $"0x{workshop:x8}";
                Refused(rc == NotFound
                    ? (into is not null ? "that tab is not there any more"
                        : $"that menu has no tab {index} (Ui.Crafting.Tabs({where}) lists them; -1 = the last)")
                    : rc == UiNative.Unavailable
                        ? (tab ? "that menu already has the most tabs the game's menu holds" : "that tab already has the most lists the game's menu holds")
                          + " (or the crafting menu extension is off on this game build)"
                        : $"rc {rc}");
                return null;
            }
            var a = new CraftingMenuAddition
            {
                Handle = h, Owner = owner, Workshop = workshop, IsTab = tab, Label = label, Recipes = ids, InTab = into,
            };
            UiModCalls.Watch(a.Owner);
            lock (Lock) Additions.Add(a);
            return a;
        }

        // kiln.craftmenu's tabs JSON (kiln_ui.h, tabs) as records; labels in `lang` (GameTextStore.Resolve). Tests call it directly.
        internal static IReadOnlyList<CraftingMenuTab> ParseTabs(string json, uint workshop, string lang)
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tabs", out var tabs) || tabs.ValueKind != System.Text.Json.JsonValueKind.Array) return [];
            Dictionary<ulong, CraftingMenuAddition> mine;
            lock (Lock) mine = Additions.Where(a => a.Handle != 0).GroupBy(a => a.Handle).ToDictionary(g => g.Key, g => g.First());
            string? ModOf(ulong kiln) =>
                kiln == 0 ? null : mine.TryGetValue(kiln, out var a) ? a.Owner?.Info.Id ?? "kiln" : "kiln";
            GameLabel KilnLabel(ulong kiln, System.Text.Json.JsonElement e, uint tag)
            {
                UiText? text = mine.TryGetValue(kiln, out var a) ? a.Label : null;
                if (text is null && e.TryGetProperty("label", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.String)
                    text = LabelOf(l.GetString() ?? "");
                var word = text?.For(lang);
                return string.IsNullOrEmpty(word)
                    ? new GameLabel("Mod tab", DisplayNameSource.Derived, tag, lang, "the mod gave it no text")
                    : new GameLabel(word, DisplayNameSource.Mod, tag, lang, "");
            }
            GameLabel? unassorted = null;
            GameLabel Unassorted() => unassorted ??= ItemGroupData.TryGet() is ({ } d, _)
                ? Content.TagLabel(d.Untagged, "Unassorted", lang, $"this game build's UI configuration has no text for {ItemGroupData.UntaggedPath}")
                : new GameLabel("Unassorted", DisplayNameSource.Derived, 0, lang, ItemGroupData.TryGet().Reason);
            var list = new List<CraftingMenuTab>();
            foreach (var tab in tabs.EnumerateArray())
            {
                var kiln = U64(tab, "kiln");
                var group = GuidOf(tab, "group");
                var tag = U32(tab, "labelTag");
                var label = kiln != 0 ? KilnLabel(kiln, tab, tag)
                    : Content.TagLabel(tag, ItemGroupData.TabWord(group), lang, "the game's menu gives this tab no name (it shows its icon only)");
                var subs = new List<CraftingMenuSubcategory>();
                if (tab.TryGetProperty("sets", out var sets) && sets.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var set in sets.EnumerateArray())
                    {
                        var sk = U64(set, "kiln");
                        var stag = U32(set, "labelTag");
                        var id = GuidOf(set, "id");
                        var sl = stag == 0 ? Unassorted()
                            : sk != 0 ? KilnLabel(sk, set, stag)
                            : Content.TagLabel(stag, $"Subcategory {id.ToString("N")[..8]}", lang, "");
                        subs.Add(new CraftingMenuSubcategory(subs.Count, id, sl, ModOf(sk)));
                    }
                list.Add(new CraftingMenuTab(workshop, (int)U32(tab, "index"), group, label, ModOf(kiln), subs));
            }
            return list;
        }

        private static ulong U64(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetUInt64(out var x) ? x : 0;

        private static uint U32(System.Text.Json.JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetUInt32(out var x) ? x : 0;

        // 16 GUID bytes in memory order, hex (as the game's data has them; new Guid(bytes) is CraftingGroupRef's form)
        private static Guid GuidOf(System.Text.Json.JsonElement e, string name)
        {
            if (!e.TryGetProperty(name, out var v) || v.ValueKind != System.Text.Json.JsonValueKind.String) return Guid.Empty;
            var s = v.GetString();
            return s is { Length: 32 } ? new Guid(Convert.FromHexString(s)) : Guid.Empty;
        }

        // a label as kiln.craftmenu keeps it: "text" or {"en": "...", ...}
        private static UiText LabelOf(string s)
        {
            if (s.StartsWith('{'))
                try
                {
                    var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(s);
                    if (d is { Count: > 0 }) return new UiText(d);
                }
                catch (System.Text.Json.JsonException)
                {
                }
            return new UiText(s);
        }

        internal static void Forget(CraftingMenuAddition a)
        {
            lock (Lock) Additions.Remove(a);
        }

        internal static void RemoveOwnedBy(ModContext mod)
        {
            CraftingMenuAddition[] mine;
            lock (Lock)
            {
                mine = Additions.Where(a => ReferenceEquals(a.Owner, mod)).ToArray();
                foreach (var p in _panels.Where(p => ReferenceEquals(p.Owner, mod)))
                {
                    p.Disposed = true;
                    LetGo(p);
                    p.ReleaseId();
                }
                _panels = _panels.Where(p => !ReferenceEquals(p.Owner, mod)).ToArray();
            }
            foreach (var a in mine) a.Dispose();
            Recount();
        }

        // UI thread (Screens.OnScreen)
        internal static void ScreenChanged(GameScreen prev, GameScreen cur)
        {
            // the Gem Forge's own screen has no crafting menu (GameScreen.Crafting stays null): only the panels get a CraftingScreen
            CraftingScreen? c = cur.Crafting ?? GemForgeScreen(cur);
            Volatile.Write(ref _current, new StrongBox<CraftingScreen>(c ?? default));
            bool was = _visible, wasFactory = _factory, wasForge = _forge;
            _factory = c is { IsFactory: true };
            _forge = c is { IsGemForge: true };
            _visible = c is not null;
            if (!_visible) LetGo(null);  // the screen closed: a focused panel's focus goes with it
            if (was != _visible || wasFactory != _factory || wasForge != _forge) Recount();
        }

        /// <summary>The Gem Forge's own screen as its panels see it; null at any other screen.</summary>
        internal static CraftingScreen? GemForgeScreen(GameScreen s) =>
            s.State == GameUiState.Play && s.Hud == HudScreen.ShroudForge
                ? new CraftingScreen(true, s.StationWorkshop, 0, false) { IsGemForge = true, Station = s.Target }
                : null;

        /// <summary>A crafting screen is open (a menu, a factory screen or the Gem Forge's; tests).</summary>
        internal static bool Visible => _visible;

        /// <summary>Whether a panel shows on the open screen: every one at a crafting menu, those with
        /// <see cref="CraftingPanelOptions.AtFactories"/> at a factory screen, those with
        /// <see cref="CraftingPanelOptions.AtGemForge"/> at the Gem Forge's.</summary>
        private static bool Shows(Panel p) => _factory ? p.Options.AtFactories : !_forge || p.Options.AtGemForge;

        /// <summary>The screen the panels draw with: the open one, a factory's station entity read now (the game may set it a
        /// frame after the screen opens, or name another station without closing the screen).</summary>
        internal static CraftingScreen PanelScreen
        {
            get
            {
                var c = Volatile.Read(ref _current).Value;
                return c.IsFactory || c.IsGemForge ? c with { Station = new EntityId(UiNative.ScreenTarget()) } : c;
            }
        }

        internal static int VisiblePanels
        {
            get
            {
                if (!_visible) return 0;
                Panel[] ps;
                lock (Lock) ps = _panels;
                return ps.Count(Shows);
            }
        }

        internal static int InteractivePanels
        {
            get
            {
                if (!_visible) return 0;
                Panel[] ps;
                lock (Lock) ps = _panels;
                return ps.Count(p => p.Options.Interactive && Shows(p));
            }
        }

        private static void Recount() => UiEngine.Recount();

        // render thread
        internal static void DrawPanels(UiDraw ui)
        {
            if (!_visible) { FocusFrameEnd(); return; }
            Panel[] ps;
            lock (Lock) ps = _panels;
            if (ps.Length == 0) { FocusFrameEnd(); return; }
            if ((_factory || _forge) && !ps.Any(Shows))  // no panel for factory screens or the Gem Forge's: nothing at all
            {
                FocusFrameEnd();
                return;
            }
            var c = PanelScreen;
            var y = new Dictionary<CraftingPanelAnchor, float>();
            foreach (var p in ps)
            {
                if (p.Disposed || !Shows(p)) continue;
                var o = p.Options;
                if (o.When is { } when)
                {
                    bool show;
                    try { show = when(c); }
                    catch (Exception) { show = false; }
                    if (!show) continue;
                }
                var looks = ui.LookDepth;
                // first: Ui.Scale is the look's (an older mod's panel keeps the classic look at the DPI scale; UiWindowChrome.cs)
                ui.PushWindowLook(o.Theme, o.Style, p.Owner);
                var s = ui.Scale;
                var w = o.Width * s;
                y.TryGetValue(o.Anchor, out var used);
                var (x, py, px, ppy) = o.Anchor switch
                {
                    CraftingPanelAnchor.Left => (24 * s, ui.Height * 0.18f + used, 0f, 0f),
                    CraftingPanelAnchor.Bottom => (ui.Width / 2, ui.Height - 24 * s - used, 0.5f, 1f),
                    _ => (ui.Width - 24 * s, ui.Height * 0.18f + used, 1f, 0f),
                };
                // placed once (then the player may drag it; ImGui keeps the spot in kiln/data/kiln.ui/imgui.ini)
                ui.NextWindowPos(x, py, 4 /* first use ever */, px, ppy);
                ui.NextWindowSize(w, 0, 1);
                uint flags = ImGuiFlags.NoResize | ImGuiFlags.NoCollapse | ImGuiFlags.AlwaysAutoResize | ImGuiFlags.NoFocusOnAppearing;
                if (!o.Interactive) flags |= ImGuiFlags.NoInputs;
                flags = FocusBefore(ui, p, flags);  // a panel given the keyboard and the controller takes the window focus
                var open = true;
                if (ui.BeginWindowNoClose($"{p.Title}{p.Id}", flags))
                {
                    var inner = ui.LookDepth;
                    if (!UiModCalls.Invoke(p.Owner, x2 => p.Draw(x2, c), ui, $"crafting panel '{p.Title}'")) p.Disposed = true;
                    ui.RestoreLooks(inner);  // a look the panel left on goes before its window ends
                    FocusAfter(ui, p);  // Esc / B, or a click outside it, gives them back to the game's screen
                    var (_, _, _, hh) = ui.WindowRect;
                    y[o.Anchor] = used + hh + 10 * s;
                }
                ui.EndWindow();
                ui.RestoreLooks(looks);
                _ = open;
            }
            FocusFrameEnd();  // a focused panel not drawn this frame (its When said no) lets go
        }
    }
}
