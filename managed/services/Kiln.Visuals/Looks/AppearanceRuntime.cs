// SPDX-License-Identifier: MIT
// Appearance (KILNX037, char-1a-look): a character's look on the server world. The game's CharacterSetup component (44
// bytes, replicated by the game) always holds a look every game can draw: the game's own presets, colours and styles. What it
// cannot hold (a mod's hairstyle or beard, an id no game list has) lives in Kiln's look overlay, carried with the character
// (CharacterData.Carried of Kiln's own owner "kiln-looks", key "look"; a villager's for the session) and drawn for Kiln
// clients through kiln.visuals base-layer Hair and Beard entries of Kiln's owner (players without Kiln see the game's
// bytes: the base style). Appearance.Set splits a look between the two by itself (owner pick D1, D2 of 2026-12-18).
//
// Events: on the server tick Kiln reads each player's CharacterSetup. The first readable look of a player in game is its
// join (CharacterLookChanging, Source Join); a later change Kiln didn't make is the barber's (Source Barber: the barber
// writes the component when the server applies the player's change, docs/re/character-editor-creator.md section 6); a
// cancel puts the old bytes back, an edit is written over the barber's. Appearance.Set raises Source Mod before it writes.
namespace Kiln;

/// <summary>The look fields the game's bytes cannot hold, as saved (0: none, the game's field shows).</summary>
internal sealed class LookOverlayValue
{
    public uint Preset { get; set; }
    public uint Voice { get; set; }
    public uint Hair { get; set; }
    public uint Beard { get; set; }
    public uint HairColor { get; set; }
    public uint BeardColor { get; set; }
    public uint Skin { get; set; }
    public uint EyeBrows { get; set; }
    public uint Eyes { get; set; }

    internal bool IsEmpty => Preset == 0 && Voice == 0 && Hair == 0 && Beard == 0 && HairColor == 0 && BeardColor == 0 &&
                             Skin == 0 && EyeBrows == 0 && Eyes == 0;

    internal LookOverlayValue Copy() => (LookOverlayValue)MemberwiseClone();

    internal bool SameAs(LookOverlayValue? o) =>
        o is null ? IsEmpty
        : Preset == o.Preset && Voice == o.Voice && Hair == o.Hair && Beard == o.Beard && HairColor == o.HairColor &&
          BeardColor == o.BeardColor && Skin == o.Skin && EyeBrows == o.EyeBrows && Eyes == o.Eyes;

    /// <summary><paramref name="game"/> with every overlay field that is set put over it.</summary>
    internal CharacterLook Over(CharacterLook game) => IsEmpty ? game : game with
    {
        Preset = Preset != 0 ? new(Preset) : game.Preset,
        Voice = Voice != 0 ? new(Voice) : game.Voice,
        Hair = Hair != 0 ? new(Hair) : game.Hair,
        Beard = Beard != 0 ? new(Beard) : game.Beard,
        HairColor = HairColor != 0 ? new(HairColor) : game.HairColor,
        BeardColor = BeardColor != 0 ? new(BeardColor) : game.BeardColor,
        Skin = Skin != 0 ? new(Skin) : game.Skin,
        EyeBrows = EyeBrows != 0 ? new(EyeBrows) : game.EyeBrows,
        Eyes = Eyes != 0 ? new(Eyes) : game.Eyes,
    };
}

/// <summary>The game and the stores behind <see cref="Appearance"/> (live: <see cref="LiveAppearanceHost"/>; tests: a fake).</summary>
internal interface IAppearanceHost
{
    /// <summary>The players in game now.</summary>
    IReadOnlyList<EntityId> Players { get; }

    /// <summary>A copy of the entity's CharacterSetup component (44 bytes), or null (none, or another size).</summary>
    byte[]? ReadSetup(EntityId entity);

    /// <summary>Writes the whole component. False when the entity has none (or another size).</summary>
    bool WriteSetup(EntityId entity, byte[] setup);

    /// <summary>The character a player plays (<see cref="CharacterKey.None"/>: not a player, or unknown).</summary>
    CharacterKey KeyOf(EntityId entity);

    /// <summary>The character's carried overlay, or null.</summary>
    LookOverlayValue? LoadOverlay(CharacterKey character);

    /// <summary>Stores the character's carried overlay (null: removes it).</summary>
    void SaveOverlay(CharacterKey character, LookOverlayValue? value);

    /// <summary>Draws <paramref name="item"/> as the entity's hair or beard on Kiln clients (0: Kiln draws nothing there).</summary>
    void Draw(EntityId entity, VisualSlot slot, uint item);

    void Log(LogLevel level, string text);
}

internal sealed class LiveAppearanceHost : IAppearanceHost
{
    public static readonly LiveAppearanceHost Instance = new();

    internal const string Owner = "kiln-looks";
    internal const string KeyName = "look";
    private const string Component = "CharacterSetup";
    private const string Api = "Appearance";

    private static ModContext? _context;
    private ulong _owner;
    private bool _drawFaultLogged;

    /// <summary>Kiln's owner of the carried overlay (as Kiln.Skills' "kiln-skills").</summary>
    private static ModContext Context => _context ??= HostAccess.CreateContext(
        new ModInfo(Owner, "Kiln character looks", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);

    public IReadOnlyList<EntityId> Players
    {
        get
        {
            if (!Kiln.Players.Available) return [];
            var all = Kiln.Players.All;
            var list = new List<EntityId>(all.Count);
            foreach (var p in all)
                if (!p.Entity.IsNone) list.Add(p.Entity);
            return list;
        }
    }

    public byte[]? ReadSetup(EntityId entity) =>
        World.Available && World.ReadBytes(entity, Component) is { Length: CharacterLook.ComponentSize } b ? b : null;

    public bool WriteSetup(EntityId entity, byte[] setup) =>
        setup.Length == CharacterLook.ComponentSize && World.Available && World.ComponentSize(entity, Component) == CharacterLook.ComponentSize &&
        World.TryWrite(entity, Component, 0, SetupBytes.From(setup));

    public CharacterKey KeyOf(EntityId entity)
    {
        try { return CharacterData.KeyOf(entity); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException) { return CharacterKey.None; }
    }

    public LookOverlayValue? LoadOverlay(CharacterKey character) => As(() =>
        CharacterData.Carried.TryGet<LookOverlayValue>(character, KeyName, out var v) ? v.Copy() : null);

    public void SaveOverlay(CharacterKey character, LookOverlayValue? value) => As(() =>
    {
        if (value is null || value.IsEmpty) CharacterData.Carried.Remove(character, KeyName);
        else CharacterData.Carried.Set(character, KeyName, value.Copy());
        return true;
    });

    private static T? As<T>(Func<T> f)
    {
        var outer = ModAttribution.Capture();
        outer.SwitchTo(Context);
        try
        {
            return f();
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
        {
            Backend.Current.Log(0, LogLevel.Warn, $"looks: the carried overlay is unavailable ({e.Message})");
            return default;
        }
        finally
        {
            outer.Restore();
        }
    }

    public void Draw(EntityId entity, VisualSlot slot, uint item)
    {
        try
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.looks");
            if (item == 0) VisualsRuntime.ClearOwned(_owner, entity, slot, Api);
            else VisualsRuntime.SetOwned(_owner, entity, VisualOverride.Show(slot, new ItemId(item)), VisualsNative.FlagBaseLayer, Api);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_drawFaultLogged) return;
            _drawFaultLogged = true;
            Log(LogLevel.Warn, $"a mod hairstyle or beard can't be drawn for Kiln clients ({e.Message}); players see the base style");
        }
    }

    public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);

    /// <summary>The 44 bytes as one value for <see cref="World.TryWrite{T}"/>.</summary>
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = CharacterLook.ComponentSize)]
    private unsafe struct SetupBytes
    {
        private fixed byte _b[CharacterLook.ComponentSize];

        internal static SetupBytes From(ReadOnlySpan<byte> bytes)
        {
            var s = default(SetupBytes);
            bytes[..CharacterLook.ComponentSize].CopyTo(new Span<byte>(s._b, CharacterLook.ComponentSize));
            return s;
        }
    }
}

internal static class AppearanceRuntime
{
    /// <summary>A player Kiln saw in game: the component as last seen (or written), its look and the overlay drawn.</summary>
    private sealed class Seen
    {
        public required byte[] Bytes;
        public required CharacterLook Game;
        public LookOverlayValue? Overlay;
        public CharacterKey Key;
        public uint DrawnHair, DrawnBeard;
    }

    private static readonly object Gate = new();
    private static IAppearanceHost _host = LiveAppearanceHost.Instance;
    private static readonly Dictionary<uint, Seen> SeenPlayers = new();
    private static readonly Dictionary<uint, (LookOverlayValue Overlay, uint Hair, uint Beard)> Others = new();
    private static readonly HashSet<CharacterKey> Reload = [];
    private static uint _session;
    private static IDisposable? _importedSub;

    internal static void Reset(IAppearanceHost? host = null)
    {
        lock (Gate)
        {
            _host = host ?? LiveAppearanceHost.Instance;
            SeenPlayers.Clear();
            Others.Clear();
            Reload.Clear();
            _session = 0;
            _importedSub?.Dispose();
            _importedSub = null;
        }
    }

    /// <summary>A client's carried data came in: its overlay is read again at the next pump.</summary>
    internal static void OnImported(CharacterKey character)
    {
        lock (Gate) Reload.Add(character);
    }

    private static void EnsureImportWatch()
    {
        if (_importedSub is not null || !ReferenceEquals(_host, LiveAppearanceHost.Instance)) return;
        try { _importedSub = Events.On<CharacterImportedEvent>(e => OnImported(e.Character), EventPriority.Monitor); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { _importedSub = Disposable.Empty; }
    }

    private sealed class Disposable : IDisposable
    {
        internal static readonly Disposable Empty = new();
        public void Dispose() { }
    }

    // ---- reading ----

    /// <summary>The game's look: a 44-byte component with a preset (an all-zero one is not set up yet).</summary>
    private static CharacterLook? GameOf(byte[]? bytes) =>
        bytes is { Length: CharacterLook.ComponentSize } && bytes.AsSpan().IndexOfAnyExcept((byte)0) >= 0
            ? CharacterLook.Decode(bytes) : null;

    private static LookOverlayValue? OverlayOf(EntityId entity, CharacterKey key)
    {
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s)) return s.Overlay;
            if (Others.TryGetValue(entity.Value, out var o)) return o.Overlay;
        }
        return key.IsNone ? null : _host.LoadOverlay(key);
    }

    internal static CharacterLook? GameLook(EntityId entity)
    {
        VisualsRuntime.RequireServerTick("Appearance.GameLook");
        return entity.IsNone ? null : GameOf(_host.ReadSetup(entity));
    }

    /// <summary>The game's look on any side (Barber.Of on a joined client).</summary>
    internal static CharacterLook? GameLookAnySide(EntityId entity) => entity.IsNone ? null : GameOf(_host.ReadSetup(entity));

    internal static CharacterLook? Of(EntityId entity)
    {
        VisualsRuntime.RequireServerTick("Appearance.Of");
        if (entity.IsNone || GameOf(_host.ReadSetup(entity)) is not { } game) return null;
        return OverlayOf(entity, _host.KeyOf(entity)) is { } o ? o.Over(game) : game;
    }

    // ---- the split ----

    /// <summary>Splits <paramref name="look"/> into what the game's bytes hold and the overlay: every field whose id a game
    /// list has goes into the bytes; one no game list has (a mod's) goes into the overlay, and the bytes keep a value every
    /// game draws (the current one when the game knows it, else the preset's, for hair and beard).</summary>
    internal static (CharacterLook Game, LookOverlayValue Overlay) Split(CharacterLook look, CharacterLook current)
    {
        var o = new LookOverlayValue();
        var g = look;
        if (!look.Preset.IsNone && CharacterCatalog.Preset(look.Preset) is null)
        {
            o.Preset = look.Preset.Value;
            g = g with { Preset = current.Preset };
        }
        if (!look.Voice.IsNone && CharacterCatalog.Voice(look.Voice) is null)
        {
            o.Voice = look.Voice.Value;
            g = g with { Voice = current.Voice };
        }
        var preset = CharacterCatalog.Preset(g.Preset) ?? CharacterCatalog.Preset(current.Preset);
        if (!CharacterCatalog.IsGameStyle(look.Hair))
        {
            o.Hair = look.Hair.Value;
            g = g with { Hair = BaseStyle(current.Hair, preset?.Hair) };
        }
        if (!CharacterCatalog.IsGameStyle(look.Beard))
        {
            o.Beard = look.Beard.Value;
            g = g with { Beard = BaseStyle(current.Beard, preset?.Beard) };
        }
        g = g with
        {
            HairColor = Color(look.HairColor, current.HairColor, v => o.HairColor = v),
            BeardColor = Color(look.BeardColor, current.BeardColor, v => o.BeardColor = v),
            Skin = Color(look.Skin, current.Skin, v => o.Skin = v),
            EyeBrows = Color(look.EyeBrows, current.EyeBrows, v => o.EyeBrows = v),
            Eyes = Color(look.Eyes, current.Eyes, v => o.Eyes = v),
        };
        return (g, o);

        static LookItemRef BaseStyle(LookItemRef current, LookItemRef? preset) =>
            CharacterCatalog.IsGameStyle(current) ? current
            : preset is { } p && CharacterCatalog.IsGameStyle(p) ? p
            : LookItemRef.None;

        static CharacterColorRef Color(CharacterColorRef want, CharacterColorRef current, Action<uint> overlay)
        {
            if (want.IsNone || CharacterCatalog.Color(want) is not null) return want;
            overlay(want.Value);
            return current;
        }
    }

    // ---- writing ----

    /// <summary>Appearance.Set: Changing (Source Mod), then the split write. False: no character setup, or canceled.</summary>
    internal static bool Set(EntityId entity, CharacterLook look, string api)
    {
        ArgumentNullException.ThrowIfNull(look);
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        return SetCore(entity, look);
    }

    /// <summary>Barber.Wear's way in (D2): the hairstyle or beard of the character's look; a mod's goes into the overlay.
    /// False off the server world (a joined client), with no character setup, or when a handler canceled.</summary>
    internal static bool WearStyle(EntityId entity, uint item, bool beard)
    {
        try { VisualsRuntime.RequireServerTick("Barber.Wear"); }
        catch (InvalidOperationException) { return false; }
        if (entity.IsNone || Of(entity) is not { } current) return false;
        var style = new LookItemRef(item);
        return SetCore(entity, beard ? current with { Beard = style } : current with { Hair = style });
    }

    private static bool SetCore(EntityId entity, CharacterLook look)
    {
        var bytes = _host.ReadSetup(entity);
        if (GameOf(bytes) is not { } game) return false;
        var key = _host.KeyOf(entity);
        var overlay = OverlayOf(entity, key);
        var old = overlay is { } o ? o.Over(game) : game;

        if (Events.HasSubscribers<CharacterLookChangingEvent>())
        {
            var ev = Events.Post(new CharacterLookChangingEvent(entity, LookChangeSource.Mod, old, look));
            if (ev.Canceled) return false;
            look = ev.Look;
        }
        if (!Write(entity, key, bytes!, game, look, out var effective)) return false;
        Changed(entity, LookChangeSource.Mod, old, effective);
        return true;
    }

    /// <summary>Splits and writes <paramref name="look"/>: the component, the overlay (carried for a player, the session's
    /// for another character) and the Kiln-drawn hair and beard. <paramref name="effective"/>: the look as it now is.</summary>
    private static bool Write(EntityId entity, CharacterKey key, byte[] bytes, CharacterLook game, CharacterLook look,
        out CharacterLook effective)
    {
        var (newGame, overlay) = Split(look, game);
        var newBytes = (byte[])bytes.Clone();
        newGame.EncodeComponent(newBytes);
        if (!newBytes.AsSpan().SequenceEqual(bytes) && !_host.WriteSetup(entity, newBytes))
        {
            effective = game;
            return false;
        }
        effective = overlay.Over(newGame);
        var stored = overlay.IsEmpty ? null : overlay;
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s))
            {
                var changed = !overlay.SameAs(s.Overlay);
                s.Bytes = newBytes;
                s.Game = newGame;
                s.Overlay = stored;
                if (changed && !key.IsNone) _host.SaveOverlay(key, stored);
                DrawLocked(entity, s);
                return true;
            }
        }
        if (!key.IsNone)
        {
            // a player the pump hasn't seen yet: keep the carried copy; the pump draws it when it sees the player
            if (!overlay.SameAs(_host.LoadOverlay(key))) _host.SaveOverlay(key, stored);
            return true;
        }
        lock (Gate)
        {
            Others.TryGetValue(entity.Value, out var was);
            var hair = overlay.Hair;
            var beard = overlay.Beard;
            if (was.Hair != hair) _host.Draw(entity, VisualSlot.Hair, hair);
            if (was.Beard != beard) _host.Draw(entity, VisualSlot.Beard, beard);
            if (overlay.IsEmpty) Others.Remove(entity.Value);
            else Others[entity.Value] = (overlay, hair, beard);
        }
        return true;
    }

    private static void DrawLocked(EntityId entity, Seen s)
    {
        var hair = s.Overlay?.Hair ?? 0;
        var beard = s.Overlay?.Beard ?? 0;
        if (s.DrawnHair != hair) { _host.Draw(entity, VisualSlot.Hair, hair); s.DrawnHair = hair; }
        if (s.DrawnBeard != beard) { _host.Draw(entity, VisualSlot.Beard, beard); s.DrawnBeard = beard; }
    }

    private static void Changed(EntityId entity, LookChangeSource source, CharacterLook? old, CharacterLook look)
    {
        if (Events.HasSubscribers<CharacterLookChangedEvent>())
            Events.Post(new CharacterLookChangedEvent(entity, source, old, look));
    }

    // ---- the server tick ----

    /// <summary>Joins, barber changes and late carried overlays of the players in game (server tick).</summary>
    internal static void Pump(uint serverSession)
    {
        EnsureImportWatch();
        lock (Gate)
        {
            if (serverSession != _session)
            {
                SeenPlayers.Clear();
                Others.Clear();
                Reload.Clear();
                _session = serverSession;
            }
        }
        if (serverSession == 0) return;

        var players = _host.Players;
        List<uint>? gone = null;
        lock (Gate)
        {
            foreach (var id in SeenPlayers.Keys)
            {
                var here = false;
                foreach (var p in players)
                    if (p.Value == id) { here = true; break; }
                if (!here) (gone ??= []).Add(id);
            }
            if (gone is not null)
                foreach (var id in gone) SeenPlayers.Remove(id);
        }

        foreach (var p in players)
        {
            try
            {
                PumpPlayer(p);
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
            {
                _host.Log(LogLevel.Warn, $"player {p.Value}: {e.Message}");
            }
        }
    }

    private static void PumpPlayer(EntityId p)
    {
        var bytes = _host.ReadSetup(p);
        if (GameOf(bytes) is not { } game) return;
        Seen? s;
        bool reload;
        lock (Gate)
        {
            SeenPlayers.TryGetValue(p.Value, out s);
            reload = s is not null && !s.Key.IsNone && Reload.Remove(s.Key);
        }

        if (s is null)
        {
            Join(p, bytes!, game);
            return;
        }
        if (s.Key.IsNone && _host.KeyOf(p) is { IsNone: false } key)
        {
            s.Key = key;   // the character became known after the look did
            reload = true;
        }
        if (!bytes.AsSpan().SequenceEqual(s.Bytes))
        {
            Barber(p, s, bytes!, game);
            return;
        }
        if (reload)
        {
            var stored = _host.LoadOverlay(s.Key);
            if (stored is null ? s.Overlay is null : stored.SameAs(s.Overlay)) return;
            var old = s.Overlay is { } o ? o.Over(s.Game) : s.Game;
            lock (Gate)
            {
                s.Overlay = stored is { IsEmpty: false } ? stored : null;
                DrawLocked(p, s);
            }
            Changed(p, LookChangeSource.Join, old, s.Overlay is { } n ? n.Over(s.Game) : s.Game);
        }
    }

    private static void Join(EntityId p, byte[] bytes, CharacterLook game)
    {
        var key = _host.KeyOf(p);
        var overlay = key.IsNone ? null : _host.LoadOverlay(key);
        if (overlay is { IsEmpty: true }) overlay = null;
        var s = new Seen { Bytes = bytes, Game = game, Overlay = overlay, Key = key };
        lock (Gate)
        {
            SeenPlayers[p.Value] = s;
            DrawLocked(p, s);
        }
        var look = overlay is { } o ? o.Over(game) : game;
        if (Events.HasSubscribers<CharacterLookChangingEvent>())
        {
            var ev = Events.Post(new CharacterLookChangingEvent(p, LookChangeSource.Join, null, look));
            // canceling a join keeps the look the character came with
            if (!ev.Canceled && ev.Look != look && Write(p, key, bytes, game, ev.Look, out var edited)) look = edited;
        }
        Changed(p, LookChangeSource.Join, null, look);
    }

    private static void Barber(EntityId p, Seen s, byte[] bytes, CharacterLook game)
    {
        var old = s.Overlay is { } was ? was.Over(s.Game) : s.Game;
        // a field the change picked anew in the game's bytes replaces the overlay's (the player chose a game style)
        LookOverlayValue? overlay = s.Overlay?.Copy();
        if (overlay is not null)
        {
            if (game.Preset != s.Game.Preset) overlay.Preset = 0;
            if (game.Voice != s.Game.Voice) overlay.Voice = 0;
            if (game.Hair != s.Game.Hair) overlay.Hair = 0;
            if (game.Beard != s.Game.Beard) overlay.Beard = 0;
            if (game.HairColor != s.Game.HairColor) overlay.HairColor = 0;
            if (game.BeardColor != s.Game.BeardColor) overlay.BeardColor = 0;
            if (game.Skin != s.Game.Skin) overlay.Skin = 0;
            if (game.EyeBrows != s.Game.EyeBrows) overlay.EyeBrows = 0;
            if (game.Eyes != s.Game.Eyes) overlay.Eyes = 0;
            if (overlay.IsEmpty) overlay = null;
        }
        var look = overlay is { } o ? o.Over(game) : game;
        if (Events.HasSubscribers<CharacterLookChangingEvent>())
        {
            var ev = Events.Post(new CharacterLookChangingEvent(p, LookChangeSource.Barber, old, look));
            if (ev.Canceled)
            {
                // the old bytes go back (the overlay never changed)
                if (_host.WriteSetup(p, s.Bytes)) return;
                _host.Log(LogLevel.Warn, $"player {p.Value}: a canceled look change couldn't be undone");
            }
            else if (ev.Look != look)
            {
                // s.Overlay stays the stored one, so the write saves whatever differs from it
                lock (Gate)
                {
                    s.Bytes = bytes;
                    s.Game = game;
                }
                if (Write(p, s.Key, bytes, game, ev.Look, out var edited))
                {
                    Changed(p, LookChangeSource.Barber, old, edited);
                    return;
                }
            }
        }
        lock (Gate)
        {
            var changed = overlay is null ? s.Overlay is not null : !overlay.SameAs(s.Overlay);
            s.Bytes = bytes;
            s.Game = game;
            s.Overlay = overlay;
            if (changed && !s.Key.IsNone) _host.SaveOverlay(s.Key, overlay);
            DrawLocked(p, s);
        }
        Changed(p, LookChangeSource.Barber, old, look);
    }
}
