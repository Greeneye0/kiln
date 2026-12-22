// SPDX-License-Identifier: MIT
// The creative menu (game client): a Kiln screen on F7 and in the pause menu. Items from the server's catalogue, creative
// mode's powers one by one, the time of day, the day and night cycle, the map, creative mode on or off. Every action is a
// request the server checks (CreativeServer); the menu only shows what the server answers, in plain words (CreativeText).
// A request that does not go says why on the menu's reply line. In a game hosting its world, the pause menu of a world
// hosted offline stops the world and the tick that runs the requests: the menu says so, keeps showing what was pressed,
// and the requests run when the player resumes (CreativeNet, CreativeInbox). This half holds what the server said and
// what each control asks; the window is drawn on Kiln's UI kit in CreativeMenuDraw.cs.
namespace Kiln;

internal static partial class CreativeMenu
{
    public const string KeyId = "kiln.creative";
    public const string DefaultKey = "F7";
    public const string FlightKeyId = "kiln.creative.flight";
    private static int _flightPick = (int)CharacterFlightMode.Unlimited;  // what the key turns on

    private static readonly object Lock = new();
    private static UiScreen? _screen;
    private static MenuEntry? _entry;
    private static HudLine? _hud;
    private static KeyBinding? _openKey, _flightKey;
    private static bool _started;

    // what the server said (any thread writes, the render thread reads)
    private static CreativeStateMsg? _state;
    private static string _reply = "";
    private static bool _replyOk = true;
    private static readonly List<CreativeItem> Catalog = new();
    private static int _catalogTotal = -1;
    private static HashSet<uint>? _found;      // journey mode: the items the player has found (null: not asked or unknown)
    private static IReadOnlyList<CreativeSlot> _backpack = [];  // the backpack grid (empty: not asked yet)
    private static bool _foundUnavailable;
    private static int _catalogVersion, _foundVersion, _connectionVersion;
    private static int _refreshRequested;

    // the game's categories as the player reads them (CategoryName; the Items page's category picker, CreativeMenuDraw.cs)
    private static readonly (string Key, ItemCategory Category)[] Categories =
    [
        ("creative.category.materials", ItemCategory.Materials), ("creative.category.building", ItemCategory.BuildTools),
        ("creative.category.consumables", ItemCategory.Consumables), ("creative.category.ammunition", ItemCategory.Ammunition),
        ("creative.category.weapons", ItemCategory.Weapons), ("creative.category.equipment", ItemCategory.Equipment),
        ("creative.category.tools", ItemCategory.Tools), ("creative.category.instruments", ItemCategory.Instrument),
        ("creative.category.fishing", ItemCategory.FishingRod), ("creative.category.gems", ItemCategory.WeaponGem),
        ("creative.category.palettes", ItemCategory.ColorPalette), ("creative.category.animal_food", ItemCategory.AnimalFood),
        ("creative.category.collectibles", ItemCategory.Collectibles), ("creative.category.blueprints", ItemCategory.Blueprints),
        ("creative.category.currency", ItemCategory.Currency), ("creative.category.customization", ItemCategory.Customization),
    ];

    // Kiln's language changed (KilnText.Changed, any thread): the screen's title, the pause-menu entry, the HUD line and the
    // Keys page's lines follow it.
    private static void Relabel()
    {
        try
        {
            if (_screen is { } sc) sc.Title = KilnText.T("creative.title");
            if (_entry is { } en) en.Text = KilnText.T("creative.menu");
            if (_openKey is { } k)
            {
                k.Description = KilnText.T("creative.key.open");
                k.Category = KilnText.T("creative.key.category");
            }
            if (_flightKey is { } f)
            {
                f.Description = KilnText.T("creative.key.flight");
                f.Category = KilnText.T("creative.key.category");
            }
            lock (Lock)
                if (_hud is { } h) h.Text = KilnText.T("creative.hud");
        }
        catch (Exception)
        {
            // no UI
        }
    }

    /// <summary>Game client only: the screen, its key and the pause-menu entry.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_started) return;
            _started = true;
        }
        try
        {
            if (!Ui.Available) return;
        }
        catch (Exception e) when (e is FileNotFoundException or FileLoadException or TypeLoadException)
        {
            return;  // no Kiln.Ui (a dedicated server's host folder)
        }
        if (CreativeFlame.Running)  // since 0.2.0-dev.32.37 both menus are there: the player picks which mod does what
            RulesRuntime.Log(LogLevel.Info, "creative menu: Creative Mode runs in this game too; Kiln's creative menu stays (the player picks the overlaps)");
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's, not the mod whose tick happened to start it
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _screen = Ui.Screen(KilnText.T("creative.title"), Draw, ScreenOptions());
            _screen.Opened += () =>
            {
                Interlocked.Exchange(ref _refreshRequested, 1);
                _focusOpen = true;  // the controller's focus starts on the page's list (render thread reads it)
                CreativeStateMsg? st;
                lock (Lock) st = _state;
                CreativeNet.MenuOpened(st);  // kiln.log: what the menu shows, and whether the world it asks steps
            };
            _openKey = KeyBindings.Register(KeyId, DefaultKey, () => _screen.Toggle(), KilnText.T("creative.key.open"), KilnText.T("creative.key.category"));
            _flightKey = KeyBindings.Register(FlightKeyId, "None", ToggleFlight, KilnText.T("creative.key.flight"), KilnText.T("creative.key.category"));
            _entry = Ui.Menus.Add(MenuLocation.PauseMenu, KilnText.T("creative.menu"), () => _screen.Open(), order: 900);
            KilnText.Changed += Relabel;
            lock (Lock) Apply(_state);
            RulesRuntime.Log(LogLevel.Info, $"creative menu: on {KeyBindings.All.FirstOrDefault(b => b.Id == KeyId)?.Key.ToString() ?? DefaultKey}" +
                                            (_entry != null ? " and in the pause menu" : ""));
        }
        catch (Exception e)
        {
            RulesRuntime.Log(LogLevel.Warn, $"creative menu unavailable: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    // ---------------------------------------------------------------------------------------- from the server --

    public static void OnServerReady()
    {
        CreativeNet.Ask(new CreativeRequest(CreativeAsk.State));
        Interlocked.Exchange(ref _refreshRequested, 1);
    }

    public static void OnDisconnected()
    {
        lock (Lock)
        {
            _state = null;
            Catalog.Clear();
            _catalogTotal = -1;
            _found = null;
            _foundUnavailable = false;
            _backpack = [];
            _held = 0;
            _catalogVersion++;
            _foundVersion++;
            _connectionVersion++;
            _reply = "";
            Apply(null);
        }
        CreativeMap.Reset();  // the world left: the game's range until the next load puts the kept one back
        CreativeBoost.Reset();
        _screen?.Close();
    }

    public static void OnState(CreativeStateMsg m)
    {
        lock (Lock)
        {
            _state = m;
            Apply(m);
        }
        // the map reveal's rule, checked with every state (a world load too): its own setting, not creative mode's
        CreativeMap.OnAccess((m.Access & (CreativeAccess.Admin | CreativeAccess.On)) != 0);
        CreativeBoost.OnState(m);  // the glider boost strength the player picked, asked for when the server says otherwise
    }

    public static void OnReply(CreativeReplyMsg m)
    {
        lock (Lock)
        {
            _reply = m.Text;
            _replyOk = m.Ok;
        }
    }

    public static void OnCatalog(CreativeCatalogMsg m)
    {
        if (m.Start < 0 || m.Total < 0 || m.Total > 16384 || m.Items.Count > 150 || m.Start > m.Total - m.Items.Count) return;
        var next = -1;
        lock (Lock)
        {
            if (m.Start == 0) Catalog.Clear();
            if (m.Start != Catalog.Count) return;  // an old answer
            Catalog.AddRange(m.Items);
            _catalogTotal = m.Total;
            if (Catalog.Count < m.Total && m.Items.Count > 0) next = Catalog.Count;
            _catalogVersion++;
        }
        // the next page (a poll: a refusal is in kiln.log, and the catalogue is asked for again when the menu next opens)
        if (next >= 0 && !CreativeNet.Ask(new CreativeRequest(CreativeAsk.Catalog, Count: next))) _askedCatalog = default;
    }

    public static void OnBackpack(CreativeBackpackMsg m)
    {
        lock (Lock) _backpack = m.Slots;
    }

    public static void OnFound(CreativeFoundMsg m)
    {
        lock (Lock)
        {
            _found = m.Available ? new HashSet<uint>(m.Items) : null;
            _foundUnavailable = !m.Available;
            _foundVersion++;
        }
    }

    // The pause-menu entry shows for those who may use the menu; a HUD line while creative mode is on.
    private static void Apply(CreativeStateMsg? m)
    {
        try
        {
            var access = m?.Access ?? CreativeAccess.None;
            if (_entry != null) _entry.Visible = (access & (CreativeAccess.Admin | CreativeAccess.On)) != 0;
            var on = (access & CreativeAccess.On) != 0;
            if (on && _hud is null)
            {
                var outer = ModContext.CurrentMod;
                ModContext.CurrentMod = null;
                try
                {
                    using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                    _hud = Hud.Show("kiln.creative", KilnText.T("creative.hud"), HudAnchor.TopRight, new Color(255, 196, 92));
                }
                finally
                {
                    ModContext.CurrentMod = outer;
                }
            }
            else if (!on && _hud is not null)
            {
                _hud.Dispose();
                _hud = null;
            }
        }
        catch (Exception)
        {
            // no UI (never on a dedicated server)
        }
    }

    // The menu's own polls: the state (on open, then every 2 s while the world steps), found items, the catalogue. A poll
    // that does not go is in kiln.log (CreativeNet.Send); the empty states say what is missing, and the next poll asks again.
    private static void Refresh(bool catalog)
    {
        _askedState = DateTime.UtcNow;
        CreativeNet.Ask(new CreativeRequest(CreativeAsk.State));
        if (catalog && _journey) CreativeNet.Ask(new CreativeRequest(CreativeAsk.Found));
        bool need;
        lock (Lock) need = catalog && (_catalogTotal < 0 || Catalog.Count < _catalogTotal) && DateTime.UtcNow - _askedCatalog > TimeSpan.FromSeconds(5);
        if (!need) return;
        _askedCatalog = DateTime.UtcNow;
        lock (Lock) Catalog.Clear();
        if (!CreativeNet.Ask(new CreativeRequest(CreativeAsk.Catalog, Count: 0))) _askedCatalog = default;
    }

    // ------------------------------------------------------------------------------------ what each control asks ----

    // One place for what every control sends, so the plain words on the screen can change without changing a rule (tests).
    internal static CreativeRequest EffectRequest(string effect, bool on) =>
        new(CreativeAsk.Effect, Item: CreativeEffects.Find(effect)!.Id, Count: on ? 1 : 0);
    internal static CreativeRequest TimeRequest(double hours) => new(CreativeAsk.Time, Value: hours);
    internal static CreativeRequest CycleRequest(TimeCycle cycle) => new(CreativeAsk.Cycle, Count: (int)cycle);
    internal static CreativeRequest FlightRequest(int mode) => new(CreativeAsk.Flight, Count: mode);
    internal static CreativeRequest CreativeModeRequest(bool on) => new(CreativeAsk.Creative, Count: on ? 1 : 0);

    /// <summary>The category as the player reads it ("Building", not BuildTools).</summary>
    internal static string CategoryName(ItemCategory category)
    {
        foreach (var (key, c) in Categories)
            if (c == category) return KilnText.T(key);
        return DisplayNames.FromKilnName(category.ToString());
    }

    // ---------------------------------------------------------------------------------------- drawing ----------

    internal static bool SupportsEffects { get { lock (Lock) return _state?.Effects is { Count: > 0 }; } }

    /// <summary>The screen's options (Start, and the UI preview's scenes): Kiln's book and inspector want room; Kiln keeps a
    /// screen inside the display (a 1440 x 860 one fits at the largest Kiln size), and the page lays out in what it gets.</summary>
    internal static UiScreenOptions ScreenOptions() => new() { Style = UiStyle.Player, Width = 1440, Height = 860 };

    internal const int PageSize = 100;
    internal static IEnumerable<CreativeItem> Page(IReadOnlyList<CreativeItem> items, int page) =>
        items.Skip(Math.Max(0, page) * PageSize).Take(PageSize);

    // A double click is one take: a second Take (or slot) within this time of the last is dropped. The server still bounds
    // every remote player's requests (CreativeInbox: 4 pending, 64 a second; a hosting game's own wait one per control);
    // this only keeps a double click from taking twice.
    internal const long GiveGapMs = 300;
    private static long _gaveAt = long.MinValue / 2;

    /// <summary>Whether a take asked at <paramref name="now"/> (Environment.TickCount64) goes out, the last one at
    /// <paramref name="last"/> (tests).</summary>
    internal static bool GiveDue(long now, long last) => now - last >= GiveGapMs;

    private static void Give(CreativeItem i, int count, ulong slot = 0)
    {
        if (i.Id == 0) return;
        var now = Environment.TickCount64;
        if (!GiveDue(now, _gaveAt)) return;
        _gaveAt = now;
        lock (Lock) _reply = "";
        var options = i.IsGear ? CreativeGiveOptions.Of(_upgrades, _gemSlot && i.Category == ItemCategory.Weapons, _journey) : 0;
        Send(new CreativeRequest(CreativeAsk.Give, i.Id, count, i.IsGear ? _level : -1, i.IsGear ? _rarity : -1, Options: options,
            Slot: slot));
    }

    /// <summary>Sends what a control asks for (render thread). A request that did not go shows why on the menu's reply line
    /// (and kiln.log has it); a take that took the place of one still waiting for a stopped world says that only the last
    /// one runs. True when it went.</summary>
    internal static bool Send(CreativeRequest req)
    {
        var why = CreativeNet.Send(req, out var merged);
        lock (Lock)
        {
            if (why is not null) (_reply, _replyOk) = (why, false);
            else if (merged && req.Kind == CreativeAsk.Give) (_reply, _replyOk) = (KilnText.T("creative.items.take_replaced"), true);
        }
        return why is null;
    }

    /// <summary>The line under the menu's head while this game hosts its world and the world is stopped (the pause menu of
    /// a world hosted offline): what is pressed now runs when the player resumes. Null while the world steps.</summary>
    internal static string? PausedLine(bool stopped) => stopped ? KilnText.T("creative.paused") : null;

    /// <summary>The menu's last reply line and whether it was a success (tests).</summary>
    internal static (string Text, bool Ok) Reply
    {
        get { lock (Lock) return (_reply, _replyOk); }
    }

    internal static CharacterFlightMode FlightOf(CreativeAccess a) =>
        (a & CreativeAccess.FlightUnlimited) != 0 ? CharacterFlightMode.Unlimited
        : (a & CreativeAccess.FlightBuildingArea) != 0 ? CharacterFlightMode.BuildingArea : CharacterFlightMode.Off;

    // The key: off when flying, else the mode last picked in the menu.
    private static void ToggleFlight()
    {
        CreativeStateMsg? st;
        lock (Lock) st = _state;
        if (st is not { } s || (s.Access & CreativeAccess.On) == 0) return;
        var now = FlightOf(s.Access);
        var next = now != CharacterFlightMode.Off ? CharacterFlightMode.Off : (CharacterFlightMode)Math.Clamp(_flightPick, 1, 2);
        if (CreativeNet.Send(FlightRequest((int)next), out _) is not { } why) return;
        try
        {
            Hud.Toast(KilnText.T("creative.refused", ("reason", why)), ToastKind.Warning, 4);  // the key works with the menu closed
        }
        catch (Exception)
        {
            // no HUD: kiln.log has it
        }
    }
}
