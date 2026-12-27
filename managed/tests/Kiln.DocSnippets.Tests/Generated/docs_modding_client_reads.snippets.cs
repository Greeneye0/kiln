// Made by tools/docs-site/snippets.py from docs/kiln/modding/client-reads.md: do not edit; edit the page or
// tools/docs-site/snippets.json and run python3 -I tools/docs-site/snippets.py
#pragma warning disable CS1591

namespace DocSnippets.docs_modding_client_reads_1
{
    using static DocSnippets.docs_modding_client_reads_1.Stubs;
    internal static class Stubs
    {
        public static void ShowMyHud() { }
        public static void HideMyHud() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 18 "docs/kiln/modding/client-reads.md"
var now = Client.Activity;
if (now.Kind == ClientActivityKind.Playing && now.AreaLoaded == true)
    ShowMyHud();
else if (now.Kind != ClientActivityKind.Unknown)
    HideMyHud();
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_2
{
    using static DocSnippets.docs_modding_client_reads_2.Stubs;
    internal static class Stubs
    {
        public static void Show(EntityId chest, InventoryContents? items, string? name) { }
        public static void HideStorage() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 49 "docs/kiln/modding/client-reads.md"
var where = ClientBases.Standing(out var home);
if (where == ClientBaseState.Outside)
    HideStorage();
else if (where == ClientBaseState.Inside && Capabilities.Is(ClientItems.ReadCapability))
    foreach (var chest in home!.CraftingStorage)
        Show(chest, ClientItems.Read(chest), ClientItems.ContainerName(chest));
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_3
{
    using static DocSnippets.docs_modding_client_reads_3.Stubs;
    internal static class Stubs
    {
        public static void PointAt(string label, WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 70 "docs/kiln/modding/client-reads.md"
if (ClientPlaces.TryGetGraves(out var graves))
    foreach (var grave in graves)
        PointAt("Your grave", grave);
if (ClientPlaces.TryGetAltars(out var altars))
    foreach (var altar in altars)
        PointAt(altar.IsPreferredSpawn ? "Home: " + altar.DisplayName : altar.DisplayName, altar.Position);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_4
{
    using static DocSnippets.docs_modding_client_reads_4.Stubs;
    internal static class Stubs
    {
        public static void PointAt(string label, WorldPosition at) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
            EntityId chest = default;
            WorldPosition at = default;
#line 98 "docs/kiln/modding/client-reads.md"
if (ClientPlaces.IsChestLooted(chest) == false)
    PointAt("Not looted yet", at);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_5
{
    using static DocSnippets.docs_modding_client_reads_5.Stubs;
    internal static class Stubs
    {
        public static void ShowHint(string text) { }
        public static void SetMyVolume(float volume) { }
        public static void RedrawHints() { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 112 "docs/kiln/modding/client-reads.md"
if (GameUserSettings.TryGetBinding(GameAction.Interact, out var use))
    ShowHint("Open: " + use.DisplayName);
if (GameUserSettings.TryGetVolumes(out var volume))
    SetMyVolume(volume.Master * volume.Game);
var watching = GameUserSettings.OnChanged(RedrawHints);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_6
{
    using static DocSnippets.docs_modding_client_reads_6.Stubs;
    internal static class Stubs
    {
        public static void PickLines(string voice) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 137 "docs/kiln/modding/client-reads.md"
if (Appearance.ClientOf(Client.LocalPlayer) is { Voice: { IsNone: false } voice })
    PickLines(voice.DisplayName);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_7
{
    using static DocSnippets.docs_modding_client_reads_7.Stubs;
    internal static class Stubs
    {
        public static void ShowShroud(System.TimeSpan left, int? fullSeconds) { }
        public static void ShowGlider(string name) { }
    }
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 150 "docs/kiln/modding/client-reads.md"
var me = PlayerStates.Read(Client.LocalPlayer);
if (me?.ShroudTimeLeft is { } left)
    ShowShroud(left, me.ShroudResistanceMax); // the full time, in seconds
if (Client.TryGetOtherPlayers(out var others))
    foreach (var other in others)
        if (PlayerStates.Check(other.Entity, PlayerStateId.Gliding) == true)
            ShowGlider(other.DisplayName);
#line default
        }
    }
}

namespace DocSnippets.docs_modding_client_reads_8
{
    public sealed partial class Snippet : Mod
    {
        public async Task Run()
        {
#line 178 "docs/kiln/modding/client-reads.md"
_ = Client.Sessions.Ready; // begin watching the menu and successful destinations
void PlayAgain()
{
    if (Client.Sessions.Ready && Client.Sessions.LastWorld is { } world
        && Client.Sessions.LastCharacter is { } character)
        Client.Sessions.StartWorld(world, character, WorldMode.Hosted, Client.Sessions.LastAccess);
}
Ui.Menus.AddBeforePlay("Host again", PlayAgain);
Ui.Menus.AddPlayTile("Host again", "Use my last hosting choice", PlayAgain, order: 10, slide: 2);
#line default
        }
    }
}
