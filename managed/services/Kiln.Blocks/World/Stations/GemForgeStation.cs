// SPDX-License-Identifier: MIT
// Mods' recipes at the game's Gem Forges (1.0; docs/kiln/services/stations.md "Recipes at the Gem Forge", docs/re/gems-forge.md).
// Server: every Gem Forge of the game is a crafting station already, but of the Workbench's workshop, which nothing opens there.
// While a recipe names the station "gem-forge", each forge gets Kiln's shared workshop in its place (Crafting.workshopId, which the
// server's craft check compares with the recipe's, and CraftingInteraction.workshopId, which the game copies to the players' games
// every step). The last recipe gone, they get the Workbench's back. The game does the rest of a craft itself.
// Client: the forge's own menu never reads that workshop, so its four actions stay as they are. When the open forge has Kiln's
// workshop, a small panel beside its screen opens the game's crafting screen for it; the server checks that open.
// Without such a recipe: no tick, no panel, no key, no read.
using System.Buffers.Binary;

namespace Kiln;

internal static class GemForgeStation
{
    internal const string KeyId = "kiln.gemforge.craft", Key = "F5", Pad = "Pad:LS+Y";
    internal const ulong EverySteps = 50;  // about 2 s: a forge placed or loaded meanwhile is given the workshop then

    private const string Crafting = "Crafting", Interaction = "CraftingInteraction", Forge = "ShroudForge", Field = "workshopId";
    // kiln-game-value: kept: GameWorkshops' Workbench, the workshop the game's own data gives every Gem Forge
    internal static readonly uint Bench = Convert.ToUInt32(GemForgeRecipes.Menu, 16);

    /// <summary>The server world's Gem Forges, as this class needs them (tests: a list).</summary>
    internal interface IForges
    {
        /// <summary>The server world runs.</summary>
        bool Running { get; }
        /// <summary>Every Gem Forge whose workshop is <paramref name="workshop"/>.</summary>
        List<EntityId> With(uint workshop);
        /// <summary>Gives a forge a workshop.</summary>
        bool Set(EntityId forge, uint workshop);
    }

    private static readonly object Gate = new();
    private static bool _started, _saidOff;
    private static IDisposable? _tick, _panel;
    private static KeyBinding? _key;
    private static ulong? _last;
    private static int _opening;

    /// <summary>Test hooks.</summary>
    internal static IForges Forges = new WorldForges();
    internal static Func<EntityId, Task<EntityScreenOpenResult>>? OpenHook;
    internal static Func<bool>? ClientHook;

    /// <summary>The server's tick runs, the client's panel is there (tests).</summary>
    internal static (bool Tick, bool Panel) Active => (_tick is not null, _panel is not null);

    /// <summary>Registered at the first service tick, with the crafting stock's channel. It only waits for a recipe.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }
        GemForgeRecipes.Changed += Moved;
        if (GemForgeRecipes.Count > 0) Moved();
    }

    private static void Moved()
    {
        var any = GemForgeRecipes.Count > 0;
        lock (Gate)
        {
            _last = null;  // at the next step
            if (any) _tick ??= ServiceTick.Add("recipes at the gem forge", static (in TickInfo t) => Pump(t.Step));
        }
        if (ClientHook?.Invoke() ?? Client.IsClient) ClientMoved(any);
    }

    // ================================================================ server ====

    internal static void Pump(ulong step)
    {
        if (_last is { } last && step >= last && step - last < EverySteps) return;
        _last = step;
        var any = GemForgeRecipes.Count > 0;
        try
        {
            if (Forges.Running)
            {
                var (from, to) = any ? (Bench, GemForgeRecipes.WorkshopId) : (GemForgeRecipes.WorkshopId, Bench);
                foreach (var forge in Forges.With(from)) Forges.Set(forge, to);
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Off(e.Message);
        }
        if (any) return;
        lock (Gate)
        {
            _tick?.Dispose();
            _tick = null;
        }
    }

    private static void Off(string why)
    {
        if (_saidOff) return;
        _saidOff = true;
        ModLog.Warn($"kiln.stations: recipes at the Gem Forge can't be crafted here: {why}");
    }

    private sealed class WorldForges : IForges
    {
        private uint[] _found = [];
        private (int Crafting, int Interaction)? _at;

        public bool Running => Lifecycle.IsServerRunning;

        public List<EntityId> With(uint workshop)
        {
            var list = new List<EntityId>();
            if (Layout() is not { } at) return list;
            var n = World.FindInto(Interaction, ref _found);
            for (var i = 0; i < n; i++)
            {
                var e = new EntityId(_found[i]);
                // the workshop first: only benches and forges come as far as the look at the template
                if (Read(e, Crafting, at.Crafting) != workshop && Read(e, Interaction, at.Interaction) != workshop) continue;
                if (World.ReadTemplateBytes(e, Forge) is not null) list.Add(e);
            }
            return list;
        }

        // A plain store is the right one: both are values the server's own programs read again every step. The copy players
        // get (ClientCraftingInteraction) is the game's own write, made when it differs (docs/re/gems-forge.md).
        public bool Set(EntityId forge, uint workshop) =>
            Layout() is { } at && World.WriteRaw(forge, Crafting, at.Crafting, workshop) && World.WriteRaw(forge, Interaction, at.Interaction, workshop);

        private static uint Read(EntityId e, string component, int offset)
        {
            Span<byte> b = stackalloc byte[4];
            return World.TryReadAt(e, component, offset, b) ? BinaryPrimitives.ReadUInt32LittleEndian(b) : 0;
        }

        // Where the running game keeps the two ids, from its own type data.
        private (int Crafting, int Interaction)? Layout()
        {
            if (_at is { } known) return known;
            if (At(Crafting) is { } c && At(Interaction) is { } i) return _at = (c, i);
            Off("the game's type data has no workshopId of a station as Kiln knows it");
            return null;

            static int? At(string component) =>
                GameTypes.Find("keen::ecs::" + component)?.Field(Field) is { } f && f.Type.Size == 4 ? f.Offset : null;
        }
    }

    // ================================================================ client ====

    /// <summary>The open Gem Forge crafts for mods' recipes: its server gave it the workshop, and this game has recipes of it.</summary>
    internal static bool Offered(CraftingScreen s) =>
        s.IsGemForge && s.Workshop == GemForgeRecipes.WorkshopId && GemForgeRecipes.Count > 0;

    private static void ClientMoved(bool any)
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own panel and key, not a mod's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();
            lock (Gate)
            {
                if (any == _panel is not null) return;
                if (any)
                {
                    AddPanel();
                    _key ??= KeyBindings.RegisterSlots(KeyId, Key, new Dictionary<string, string> { ["controller"] = Pad }, Craft, KilnText.T("gemforge.craft.key"));
                    _key.OnGameScreens = true;
                    _key.Enabled = false;
                    Ui.Screens.Changed += ScreenChanged;
                    KilnText.Changed += Words;
                    ScreenChanged(GameScreen.None, Ui.Screens.Current);
                }
                else
                {
                    Ui.Screens.Changed -= ScreenChanged;
                    KilnText.Changed -= Words;
                    _panel!.Dispose();
                    _panel = null;
                    _key?.Dispose();
                    _key = null;
                }
            }
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or TypeInitializationException)
        {
            ModLog.Warn($"kiln.stations: the Gem Forge shows no way to mods' recipes on this client: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static void AddPanel() => _panel = Ui.Crafting.AddPanel(KilnText.T("gemforge.craft.title"), Draw,
        new CraftingPanelOptions { AtGemForge = true, Width = 220, When = Offered, PlacementId = "gemforge" });

    // Kiln's language changed: the title is the panel's, so it is made again.
    private static void Words()
    {
        lock (Gate)
        {
            if (_panel is null) return;
            _panel.Dispose();
            AddPanel();
            if (_key is { } key) key.Description = KilnText.T("gemforge.craft.key");
        }
    }

    // The key is the game's own everywhere but at a forge that offers crafting.
    private static void ScreenChanged(GameScreen before, GameScreen now)
    {
        if (_key is { } key) key.Enabled = Ui.Crafting.GemForgeScreen(now) is { } s && Offered(s);
    }

    private static void Draw(UiDraw ui, CraftingScreen screen)
    {
        if (ui.Button(KilnText.T("gemforge.craft.button"), -1)) Craft();
        if (_key is not { } key) return;
        var (keyboard, pad) = (key.KeyboardKey, key.PadKey);
        var hint = keyboard.IsNone ? "" : keyboard.ToString();
        if (!pad.IsNone) hint += (hint.Length > 0 ? "  /  " : "") + pad.ToString()["Pad:".Length..];
        if (hint.Length > 0) ui.TextDisabled(hint);
    }

    /// <summary>Opens the game's crafting screen for the forge whose screen is open (the button and the key). The server checks
    /// it; what it refuses leaves the forge's screen as it is and says why.</summary>
    internal static void Craft()
    {
        if (Ui.Crafting.GemForgeScreen(Ui.Screens.Current) is not { } s || !Offered(s) || s.Station.IsNone) return;
        if (Interlocked.Exchange(ref _opening, 1) != 0) return;
        Task<EntityScreenOpenResult> open;
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();
            open = OpenHook?.Invoke(s.Station) ?? Ui.OpenEntityScreen(s.Station, EntityScreenKind.StationCrafting);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException)
        {
            Volatile.Write(ref _opening, 0);
            Refused(e.Message);
            return;
        }
        open.ContinueWith(static t =>
        {
            Volatile.Write(ref _opening, 0);
            if (t.IsCompletedSuccessfully && t.Result.Ok) return;
            // the player closed the forge or opened something else meanwhile: nothing to say
            if (t.IsCanceled || (t.IsCompletedSuccessfully && t.Result.Refusal == EntityScreenRefusal.Replaced)) return;
            Refused(t.IsCompletedSuccessfully ? t.Result.Reason ?? "" : t.Exception?.GetBaseException().Message ?? "");
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void Refused(string why) =>
        Hud.Toast(KilnText.T("gemforge.craft.refused", ("reason", why)), ToastKind.Warning, 6);

    internal static void ResetForTests()
    {
        if (_panel is not null) ClientMoved(false);
        lock (Gate)
        {
            GemForgeRecipes.Changed -= Moved;
            _tick?.Dispose();
            _tick = null;
            _started = _saidOff = false;
            _last = null;
            _opening = 0;
        }
        Forges = new WorldForges();
        OpenHook = null;
        ClientHook = null;
    }
}
