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
// While a character's CharacterLookChanging is raised, Appearance.Of and GameLook read the look before the change, and
// Appearance.Set or Barber.Wear on that character edit the change being decided (as setting Look) instead of starting
// another one: no second event, no stale write over the handler's (review of char-1a-look).
//
// Writes: Kiln writes the component through kiln.world's tracked writes (declared by native kiln.visuals as
// "kiln.visuals"), so the save and every player's game learn of the change as they do of the barber's. A tracked write
// lands in the next sim step: until it has, Kiln reads the component as its write will leave it, and the pump doesn't
// take its own write for the barber's.
namespace Kiln;

/// <summary>The look fields the game's bytes cannot hold, as saved (0: none, the game's field shows).</summary>
internal sealed class LookOverlayValue
{
    /// <summary>A body type the game doesn't have (not Female or Male); null: the game's.</summary>
    public byte? Body { get; set; }
    public uint Preset { get; set; }
    public uint Voice { get; set; }
    public uint Hair { get; set; }
    public uint Beard { get; set; }
    public uint HairColor { get; set; }
    public uint BeardColor { get; set; }
    public uint Skin { get; set; }
    public uint EyeBrows { get; set; }
    public uint Eyes { get; set; }

    /// <summary>Custom body-part overrides for the 13 non-Hair/non-Beard slots keyed by <see cref="BodyPartSlot"/> name
    /// (value 0 hides the slot; non-zero draws that item on Kiln clients). Null when empty, and then not written, so an
    /// overlay without parts saves exactly as before.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, uint>? Parts { get; set; }

    internal bool IsEmpty => Body is null && Preset == 0 && Voice == 0 && Hair == 0 && Beard == 0 && HairColor == 0 && BeardColor == 0 &&
                             Skin == 0 && EyeBrows == 0 && Eyes == 0 && (Parts is null || Parts.Count == 0);

    internal LookOverlayValue Copy()
    {
        var copy = (LookOverlayValue)MemberwiseClone();
        if (Parts is { Count: > 0 })
        {
            var d = new Dictionary<string, uint>(Parts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var kv in Parts)
                if (TryParsePartKey(kv.Key, out var slot)) d[slot.ToString()] = kv.Value;
            copy.Parts = d.Count > 0 ? d : null;
        }
        else
        {
            copy.Parts = null;
        }
        return copy;
    }

    internal bool SameAs(LookOverlayValue? o) =>
        o is null ? IsEmpty
        : Body == o.Body && Preset == o.Preset && Voice == o.Voice && Hair == o.Hair && Beard == o.Beard && HairColor == o.HairColor &&
          BeardColor == o.BeardColor && Skin == o.Skin && EyeBrows == o.EyeBrows && Eyes == o.Eyes && SameParts(Parts, o.Parts);

    internal bool TryGetPart(BodyPartSlot slot, out uint item)
    {
        item = 0;
        if (Parts is null || Parts.Count == 0) return false;
        var name = slot.ToString();
        if (Parts.TryGetValue(name, out item)) return true;
        foreach (var kv in Parts)
        {
            if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
            {
                item = kv.Value;
                return true;
            }
        }
        return false;
    }

    /// <summary><paramref name="game"/> with every overlay field that is set put over it.</summary>
    internal CharacterLook Over(CharacterLook game)
    {
        if (IsEmpty) return game;
        Dictionary<BodyPartSlot, LookItemRef>? parts = null;
        if (Parts is { Count: > 0 })
        {
            parts = new Dictionary<BodyPartSlot, LookItemRef>(Parts.Count);
            foreach (var kv in Parts)
                if (TryParsePartKey(kv.Key, out var slot)) parts[slot] = new LookItemRef(kv.Value);
        }
        return game with
        {
            Body = Body is { } body ? (BodyType)body : game.Body,
            Preset = Preset != 0 ? new(Preset) : game.Preset,
            Voice = Voice != 0 ? new(Voice) : game.Voice,
            Hair = Hair != 0 ? new(Hair) : game.Hair,
            Beard = Beard != 0 ? new(Beard) : game.Beard,
            HairColor = HairColor != 0 ? new(HairColor) : game.HairColor,
            BeardColor = BeardColor != 0 ? new(BeardColor) : game.BeardColor,
            Skin = Skin != 0 ? new(Skin) : game.Skin,
            EyeBrows = EyeBrows != 0 ? new(EyeBrows) : game.EyeBrows,
            Eyes = Eyes != 0 ? new(Eyes) : game.Eyes,
            Parts = parts is { Count: > 0 } ? parts : game.Parts,
        };
    }

    internal static bool TryParsePartKey(string key, out BodyPartSlot slot)
    {
        if (LookCatalogData.TryParsePartSlot(key, out slot) && slot is not (BodyPartSlot.Hair or BodyPartSlot.Beard))
            return true;
        slot = default;
        return false;
    }

    private static bool SameParts(Dictionary<string, uint>? a, Dictionary<string, uint>? b)
    {
        var aEmpty = a is null || a.Count == 0;
        var bEmpty = b is null || b.Count == 0;
        if (aEmpty && bEmpty) return true;
        if (aEmpty != bEmpty) return false;
        Dictionary<BodyPartSlot, uint> mapA = new(a!.Count);
        foreach (var kv in a)
            if (TryParsePartKey(kv.Key, out var s)) mapA[s] = kv.Value;
        Dictionary<BodyPartSlot, uint> mapB = new(b!.Count);
        foreach (var kv in b)
            if (TryParsePartKey(kv.Key, out var s)) mapB[s] = kv.Value;
        if (mapA.Count != mapB.Count) return false;
        foreach (var (s, v) in mapA)
            if (!mapB.TryGetValue(s, out var bv) || bv != v) return false;
        return true;
    }
}

/// <summary>What Kiln's base layer draws in one body slot for a character's look overlay.</summary>
internal readonly record struct LookPartDraw(bool Active, bool Hidden, uint ItemId)
{
    public static readonly LookPartDraw None = default;
    public static LookPartDraw Hide => new(true, true, 0);
    public static LookPartDraw Show(uint itemId) => new(true, false, itemId);
}

/// <summary>The game and the stores behind <see cref="Appearance"/> (live: <see cref="LiveAppearanceHost"/>; tests: a fake).</summary>
internal interface IAppearanceHost
{
    /// <summary>The players in game now.</summary>
    IReadOnlyList<EntityId> Players { get; }

    /// <summary>Whether the entity is in the server world (a villager's session overlay goes with it).</summary>
    bool Exists(EntityId entity);

    /// <summary>A copy of the entity's CharacterSetup component (44 bytes), or null (none, or another size).</summary>
    byte[]? ReadSetup(EntityId entity);

    /// <summary>Writes the whole component through the game's write tracking. Null when it can't be written (no
    /// component, another size, tracked writes off, kiln.visuals' declaration not taken); else the write, done in a later
    /// sim step: true when it was taken.</summary>
    Task<bool>? WriteSetup(EntityId entity, byte[] setup);

    /// <summary>The character a player plays (<see cref="CharacterKey.None"/>: not a player, or unknown).</summary>
    CharacterKey KeyOf(EntityId entity);

    /// <summary>The character's carried overlay, or null.</summary>
    LookOverlayValue? LoadOverlay(CharacterKey character);

    /// <summary>Stores the character's carried overlay (null: removes it).</summary>
    void SaveOverlay(CharacterKey character, LookOverlayValue? value);

    /// <summary>Draws <paramref name="item"/> as the entity's hair or beard on Kiln clients (0: Kiln draws nothing there).</summary>
    void Draw(EntityId entity, VisualSlot slot, uint item);

    /// <summary>Draws, hides or clears one of the 13 extra body-part slots on Kiln clients.</summary>
    void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw) =>
        Draw(entity, slot, draw.Active && !draw.Hidden ? draw.ItemId : 0);

    void Log(LogLevel level, string text);
}

internal sealed class LiveAppearanceHost : IAppearanceHost
{
    public static readonly LiveAppearanceHost Instance = new();

    internal const string Owner = "kiln-looks";
    internal const string KeyName = "look";
    private const string Component = "CharacterSetup";
    private const string Api = "Appearance";

    /// <summary>The writer native kiln.visuals declares for CharacterSetup (visuals.cpp, declare_look_writes).</summary>
    internal const string Who = "kiln.visuals";

    private static ModContext? _context;
    private ulong _owner;
    private bool _drawFaultLogged;
    private int _writeFaults;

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

    public bool Exists(EntityId entity) => World.Available && World.Exists(entity);

    public byte[]? ReadSetup(EntityId entity) =>
        World.Available && World.ReadBytes(entity, Component) is { Length: CharacterLook.ComponentSize } b ? b : null;

    public unsafe Task<bool>? WriteSetup(EntityId entity, byte[] setup)
    {
        if (setup.Length != CharacterLook.ComponentSize || !World.Available ||
            World.ComponentSize(entity, Component) != CharacterLook.ComponentSize) return null;
        try
        {
            var t = WorldWrites.Use(Api, entity);
            // kiln.visuals declares CharacterSetup at start (visuals.cpp, declare_look_writes). A build or a native core
            // where that wasn't taken says so here, before the write: Set returns false instead of a refusal later.
            var info = WorldWrites.Info(Component, Who);
            if (info.State is not (WorldWriteState.Ready or WorldWriteState.Pending))
            {
                WriteFault($"kiln.visuals' tracked write of {Component} is {info.State}{(string.IsNullOrEmpty(info.Reason) ? "" : $": {info.Reason}")}");
                return null;
            }
            return WorldWrites.Submit(t, entity, Component, 0, setup, whole: true, change: null, who: Who).ContinueWith(r =>
            {
                if (r.IsCompletedSuccessfully && r.Result.Ok) return true;
                WriteFault(r.IsCompletedSuccessfully ? $"{r.Result.Status}: {r.Result.Reason}" : r.Exception?.GetBaseException().Message);
                return false;
            }, TaskContinuationOptions.ExecuteSynchronously);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            WriteFault(e.Message);
            return null;
        }
    }

    // The first few faults are logged (a game build without the declaration says so once per write, not every tick).
    private void WriteFault(string? why)
    {
        if (Interlocked.Increment(ref _writeFaults) <= 3) Log(LogLevel.Warn, $"a character's look wasn't written ({why})");
    }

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

    public void Draw(EntityId entity, VisualSlot slot, uint item) =>
        DrawPart(entity, slot, item == 0 ? LookPartDraw.None : LookPartDraw.Show(item));

    public void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw)
    {
        try
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.looks");
            if (!draw.Active) VisualsRuntime.ClearOwned(_owner, entity, slot, Api);
            else if (draw.Hidden) VisualsRuntime.SetOwned(_owner, entity, VisualOverride.Hide(slot), VisualsNative.FlagBaseLayer, Api);
            // ApplyWhenEmpty: bald / no beard / empty BodyPart_EyeBrow still receive the custom part
            else VisualsRuntime.SetOwned(_owner, entity,
                VisualOverride.Show(slot, new ItemId(draw.ItemId), flags: VisualOverrideFlags.ApplyWhenEmpty), VisualsNative.FlagBaseLayer, Api);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_drawFaultLogged) return;
            _drawFaultLogged = true;
            Log(LogLevel.Warn, $"a mod body part, hairstyle or beard can't be drawn for Kiln clients ({e.Message}); players see the base look");
        }
    }

    public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "looks: " + text);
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
        public readonly LookPartDraw[] DrawnParts = new LookPartDraw[VisualsNative.BodyPartSlotCount];
    }

    private sealed class OtherState
    {
        public LookOverlayValue? Overlay;
        public uint DrawnHair, DrawnBeard;
        public readonly LookPartDraw[] DrawnParts = new LookPartDraw[VisualsNative.BodyPartSlotCount];
    }

    /// <summary>A character whose <see cref="CharacterLookChangingEvent"/> is being raised: the event (a Set or Barber.Wear
    /// of that character edits its Look) and the component before the change (what Of and GameLook read meanwhile; null:
    /// read as usual).</summary>
    private sealed class Decision
    {
        public required CharacterLookChangingEvent Event;
        public byte[]? Before;
    }

    private static readonly object Gate = new();
    private static IAppearanceHost _host = LiveAppearanceHost.Instance;
    private static readonly Dictionary<uint, Seen> SeenPlayers = new();
    private static readonly Dictionary<uint, OtherState> Others = new();
    private static readonly HashSet<CharacterKey> Reload = [];
    /// <summary>Kiln's writes in flight, by entity: the bytes they write.</summary>
    private static readonly Dictionary<uint, (byte[] Bytes, Task<bool> Done)> Writing = new();
    /// <summary>Characters whose CharacterLookChanging is being raised, by entity.</summary>
    private static readonly Dictionary<uint, Decision> Deciding = new();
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
            Writing.Clear();
            Deciding.Clear();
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

    // ---- reading and writing the component ----

    /// <summary>The component as it is, as Kiln's write in flight will leave it, or (while the character's change is being
    /// decided) as it was before that change.</summary>
    private static byte[]? ReadSetup(EntityId entity)
    {
        lock (Gate)
        {
            if (Writing.TryGetValue(entity.Value, out var w) && !w.Done.IsCompleted) return (byte[])w.Bytes.Clone();
            if (Deciding.TryGetValue(entity.Value, out var d) && d.Before is { } before) return (byte[])before.Clone();
        }
        return _host.ReadSetup(entity);
    }

    /// <summary><see cref="ReadSetup(EntityId)"/> for the pump, which forgets a landed write. <paramref name="failed"/>:
    /// Kiln's last write was refused (the bytes are the game's own still).</summary>
    private static byte[]? PumpRead(EntityId entity, out bool failed)
    {
        failed = false;
        lock (Gate)
        {
            if (Writing.TryGetValue(entity.Value, out var w))
            {
                if (!w.Done.IsCompleted) return (byte[])w.Bytes.Clone();
                Writing.Remove(entity.Value);
                failed = !(w.Done.IsCompletedSuccessfully && w.Done.Result);
            }
        }
        return _host.ReadSetup(entity);
    }

    /// <summary>Submits a write of the whole component. False when it can't be written.</summary>
    private static bool WriteSetup(EntityId entity, byte[] bytes)
    {
        if (_host.WriteSetup(entity, bytes) is not { } done) return false;
        lock (Gate) Writing[entity.Value] = ((byte[])bytes.Clone(), done);
        return true;
    }

    // ---- reading ----

    /// <summary>The game's look: a 44-byte component with a preset (an all-zero one is not set up yet).</summary>
    private static CharacterLook? GameOf(byte[]? bytes) =>
        bytes is { Length: CharacterLook.ComponentSize } && bytes.AsSpan().IndexOfAnyExcept((byte)0) >= 0
            ? CharacterLook.DecodeComponent(bytes) : null;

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
        return entity.IsNone ? null : GameOf(ReadSetup(entity));
    }

    /// <summary>The game's look on any side (Barber.Of on a joined client).</summary>
    internal static CharacterLook? GameLookAnySide(EntityId entity) => entity.IsNone ? null : GameOf(_host.ReadSetup(entity));

    internal static CharacterLook? Of(EntityId entity)
    {
        VisualsRuntime.RequireServerTick("Appearance.Of");
        if (entity.IsNone || GameOf(ReadSetup(entity)) is not { } game) return null;
        return OverlayOf(entity, _host.KeyOf(entity)) is { } o ? o.Over(game) : game;
    }

    // ---- the split ----

    /// <summary>Splits <paramref name="look"/> into what the game's bytes hold and the overlay: every field whose id a game
    /// list has goes into the bytes; one no game list has (a mod's, a body type other than Female or Male) goes into the
    /// overlay, and the bytes keep a value every game draws (the current one when the game knows it, else the preset's, for
    /// hair and beard). A preset of <see cref="CharacterPresetRef.None"/> keeps the current one: without a preset the game
    /// draws no body.</summary>
    internal static (CharacterLook Game, LookOverlayValue Overlay) Split(CharacterLook look, CharacterLook current)
    {
        var o = new LookOverlayValue();
        var g = look;
        if (look.Body is not (BodyType.Female or BodyType.Male))
        {
            o.Body = (byte)look.Body;
            g = g with { Body = current.Body };
        }
        if (look.Preset.IsNone)
        {
            g = g with { Preset = current.Preset };
        }
        else if (CharacterCatalog.Preset(look.Preset) is null)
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
        if (look.Parts.Count > 0)
        {
            var parts = new Dictionary<string, uint>(look.Parts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (slot, item) in look.Parts)
            {
                if (slot is BodyPartSlot.Hair or BodyPartSlot.Beard) continue;
                parts[slot.ToString()] = item.Value;
            }
            if (parts.Count > 0) o.Parts = parts;
        }
        g = g.WithoutParts();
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

    /// <summary>The change being decided for <paramref name="entity"/> (a handler of its CharacterLookChanging runs), or null.</summary>
    private static CharacterLookChangingEvent? Pending(EntityId entity)
    {
        lock (Gate) return Deciding.TryGetValue(entity.Value, out var d) ? d.Event : null;
    }

    /// <summary>Raises CharacterLookChanging. Meanwhile <see cref="Of"/> reads <paramref name="before"/> (null: as usual), and
    /// a Set or Barber.Wear of the entity edits this event. Null when nothing subscribes.</summary>
    private static CharacterLookChangingEvent? RaiseChanging(EntityId entity, LookChangeSource source, CharacterLook? old,
        CharacterLook look, byte[]? before)
    {
        if (!Events.HasSubscribers<CharacterLookChangingEvent>()) return null;
        var ev = new CharacterLookChangingEvent(entity, source, old, look);
        lock (Gate) Deciding[entity.Value] = new Decision { Event = ev, Before = before };
        try
        {
            return Events.Post(ev);
        }
        finally
        {
            lock (Gate) Deciding.Remove(entity.Value);
        }
    }

    /// <summary>Appearance.Set: Changing (Source Mod), then the split write. False: no character setup, or canceled. From a
    /// handler of the character's own CharacterLookChanging: an edit of that change (its Look), true unless it is canceled
    /// already.</summary>
    internal static bool Set(EntityId entity, CharacterLook look, string api)
    {
        ArgumentNullException.ThrowIfNull(look);
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (Pending(entity) is { } pending)
        {
            pending.Look = look;
            return !pending.Canceled;
        }
        return SetCore(entity, look);
    }

    /// <summary>Barber.Wear's way in (D2): the hairstyle or beard of the character's look; a mod's goes into the overlay.
    /// False off the server world (a joined client), with no character setup, or when a handler canceled. From a handler of
    /// the character's own CharacterLookChanging: an edit of that change's hairstyle or beard.</summary>
    internal static bool WearStyle(EntityId entity, uint item, bool beard)
    {
        try { VisualsRuntime.RequireServerTick("Barber.Wear"); }
        catch (InvalidOperationException) { return false; }
        if (entity.IsNone) return false;
        var style = new LookItemRef(item);
        if (Pending(entity) is { } pending)
        {
            pending.Look = beard ? pending.Look with { Beard = style } : pending.Look with { Hair = style };
            return !pending.Canceled;
        }
        if (Of(entity) is not { } current) return false;
        return SetCore(entity, beard ? current with { Beard = style } : current with { Hair = style });
    }

    /// <summary>BodyParts.Wear / Clear's way in: sets or clears one humanoid body slot on the character's look.</summary>
    internal static bool WearPart(EntityId entity, BodyPartSlot part, LookItemRef? item, string api)
    {
        try { VisualsRuntime.RequireServerTick(api); }
        catch (InvalidOperationException) { return false; }
        if (entity.IsNone) return false;
        if (Pending(entity) is { } pending)
        {
            pending.Look = item is { } id ? pending.Look.WithPart(part, id) : pending.Look.WithoutPart(part);
            return !pending.Canceled;
        }
        if (Of(entity) is not { } current) return false;
        return SetCore(entity, item is { } i ? current.WithPart(part, i) : current.WithoutPart(part));
    }

    private static bool SetCore(EntityId entity, CharacterLook look)
    {
        var bytes = ReadSetup(entity);
        if (GameOf(bytes) is not { } game) return false;
        var key = _host.KeyOf(entity);
        var overlay = OverlayOf(entity, key);
        var old = overlay is { } o ? o.Over(game) : game;

        if (RaiseChanging(entity, LookChangeSource.Mod, old, look, null) is { } ev)
        {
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
        if (!newBytes.AsSpan().SequenceEqual(bytes) && !WriteSetup(entity, newBytes))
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
            if (!Others.TryGetValue(entity.Value, out var state)) state = new OtherState();
            var hair = overlay.Hair;
            var beard = overlay.Beard;
            if (state.DrawnHair != hair) { _host.Draw(entity, VisualSlot.Hair, hair); state.DrawnHair = hair; }
            if (state.DrawnBeard != beard) { _host.Draw(entity, VisualSlot.Beard, beard); state.DrawnBeard = beard; }
            DrawPartsLocked(entity, stored, state.DrawnParts);
            state.Overlay = stored;
            if (overlay.IsEmpty) Others.Remove(entity.Value);
            else Others[entity.Value] = state;
        }
        return true;
    }

    private static void DrawLocked(EntityId entity, Seen s)
    {
        var hair = s.Overlay?.Hair ?? 0;
        var beard = s.Overlay?.Beard ?? 0;
        if (s.DrawnHair != hair) { _host.Draw(entity, VisualSlot.Hair, hair); s.DrawnHair = hair; }
        if (s.DrawnBeard != beard) { _host.Draw(entity, VisualSlot.Beard, beard); s.DrawnBeard = beard; }
        DrawPartsLocked(entity, s.Overlay, s.DrawnParts);
    }

    private static void DrawPartsLocked(EntityId entity, LookOverlayValue? overlay, LookPartDraw[] drawn)
    {
        for (var k = 0; k < VisualsNative.BodyPartSlotCount; k++)
        {
            var slot = VisualsNative.ExtraBodyPartSlots[k];
            var want = overlay is not null && overlay.TryGetPart(slot, out var item)
                ? (item == 0 ? LookPartDraw.Hide : LookPartDraw.Show(item))
                : LookPartDraw.None;
            if (drawn[k] != want)
            {
                _host.DrawPart(entity, VisualSlot.BodyHead + k, want);
                drawn[k] = want;
            }
        }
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
                Writing.Clear();
                _session = serverSession;
            }
        }
        if (serverSession == 0) return;

        var players = _host.Players;
        List<uint>? gone = null;
        uint[]? others = null;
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
                foreach (var id in gone)
                {
                    SeenPlayers.Remove(id);
                    Writing.Remove(id);
                }
            if (Others.Count > 0) others = [.. Others.Keys];
        }
        // A villager's session overlay goes with its entity (kiln.visuals drops the entity's entries itself), so a later
        // entity under the same id starts without it.
        if (others is not null)
        {
            foreach (var id in others)
            {
                if (_host.Exists(new EntityId(id))) continue;
                lock (Gate)
                {
                    Others.Remove(id);
                    Writing.Remove(id);
                }
            }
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
        var bytes = PumpRead(p, out var failed);
        if (GameOf(bytes) is not { } game) return;
        Seen? s;
        bool reload;
        lock (Gate)
        {
            SeenPlayers.TryGetValue(p.Value, out s);
            reload = s is not null && !s.Key.IsNone && Reload.Remove(s.Key);
            if (s is not null && failed)
            {
                // Kiln's write was refused (the host logged why): the game's bytes are the look, not a barber's change
                s.Bytes = bytes!;
                s.Game = game;
            }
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
        if (reload) Arrived(p, s);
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
        // canceling a join keeps the look the character came with
        if (RaiseChanging(p, LookChangeSource.Join, null, look, null) is { Canceled: false } ev && ev.Look != look &&
            Write(p, key, bytes, game, ev.Look, out var edited))
        {
            look = edited;
        }
        Changed(p, LookChangeSource.Join, null, look);
    }

    /// <summary>The player's carried overlay arrived (or changed) after the look: a Join change from the overlay Kiln held to
    /// the carried one. Cancel keeps the overlay it had (and puts it back in the carried data); an edit is written.</summary>
    private static void Arrived(EntityId p, Seen s)
    {
        var stored = _host.LoadOverlay(s.Key);
        if (stored is { IsEmpty: true }) stored = null;
        if (stored is null ? s.Overlay is null : stored.SameAs(s.Overlay)) return;
        var old = s.Overlay is { } o ? o.Over(s.Game) : s.Game;
        var look = stored is { } n ? n.Over(s.Game) : s.Game;
        if (RaiseChanging(p, LookChangeSource.Join, old, look, null) is { } ev)
        {
            if (ev.Canceled)
            {
                _host.SaveOverlay(s.Key, s.Overlay);
                return;
            }
            if (ev.Look != look)
            {
                lock (Gate) s.Overlay = stored;   // the carried copy as it is now: the write saves what differs from it
                if (Write(p, s.Key, s.Bytes, s.Game, ev.Look, out var edited))
                {
                    Changed(p, LookChangeSource.Join, old, edited);
                    return;
                }
            }
        }
        lock (Gate)
        {
            s.Overlay = stored;
            DrawLocked(p, s);
        }
        Changed(p, LookChangeSource.Join, old, look);
    }

    private static void Barber(EntityId p, Seen s, byte[] bytes, CharacterLook game)
    {
        var old = s.Overlay is { } was ? was.Over(s.Game) : s.Game;
        // a field the change picked anew in the game's bytes replaces the overlay's (the player chose a game style)
        LookOverlayValue? overlay = s.Overlay?.Copy();
        if (overlay is not null)
        {
            if (game.Body != s.Game.Body) overlay.Body = null;
            if (game.Preset != s.Game.Preset)
            {
                overlay.Preset = 0;
                overlay.Parts = null;   // a new preset at the barber replaces the character's body
            }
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
        // while handlers decide, Of and GameLook read the look before the change (s.Bytes and the overlay Kiln holds)
        if (RaiseChanging(p, LookChangeSource.Barber, old, look, s.Bytes) is { } ev)
        {
            if (ev.Canceled)
            {
                // the old bytes go back (the overlay never changed)
                if (WriteSetup(p, s.Bytes)) return;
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
