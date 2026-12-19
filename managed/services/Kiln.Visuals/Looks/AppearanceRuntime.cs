// SPDX-License-Identifier: MIT
// Appearance (KILNX037, char-1a-look): a character's look on the server world. The game's CharacterSetup component (44
// bytes, replicated by the game) always holds a look every game can draw: the game's own presets, colours and styles. What it
// cannot hold (a mod's hairstyle or beard, an id no game list has) lives in Kiln's look overlay, carried with the character
// (CharacterData.Carried of Kiln's own owner "kiln-looks", key "look"; a villager's for the session) and drawn for Kiln
// clients through kiln.visuals base-layer Hair and Beard entries of Kiln's owner (players without Kiln see the game's
// bytes: the base style). Appearance.Set splits a look between the two by itself (owner pick D1, D2 of 2026-12-18).
// The body shape (CharacterLook.Shape, char-1b-body) is overlay only: the game's bytes have no place for it. Kiln clients
// draw it through kiln:bodies (BodyShapeSync.cs); the barber never changes it.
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
    /// <summary>The body shape (char-1b-body); null: the game's size.</summary>
    public LookShapeValue? Shape { get; set; }

    internal bool IsEmpty => Body is null && Preset == 0 && Voice == 0 && Hair == 0 && Beard == 0 && HairColor == 0 && BeardColor == 0 &&
                             Skin == 0 && EyeBrows == 0 && Eyes == 0 && (Shape is null || Shape.ToShape().IsNormal);

    internal LookOverlayValue Copy()
    {
        var c = (LookOverlayValue)MemberwiseClone();
        c.Shape = Shape?.Copy();
        return c;
    }

    internal bool SameAs(LookOverlayValue? o) =>
        o is null ? IsEmpty
        : Body == o.Body && Preset == o.Preset && Voice == o.Voice && Hair == o.Hair && Beard == o.Beard && HairColor == o.HairColor &&
          BeardColor == o.BeardColor && Skin == o.Skin && EyeBrows == o.EyeBrows && Eyes == o.Eyes && ShapeOf() == o.ShapeOf();

    /// <summary>The shape the overlay holds (<see cref="BodyShape.Normal"/> without one, or with one that isn't valid).</summary>
    internal BodyShape ShapeOf() => Shape?.ToShape() ?? BodyShape.Normal;

    /// <summary><paramref name="game"/> with every overlay field that is set put over it.</summary>
    internal CharacterLook Over(CharacterLook game) => IsEmpty ? game : game with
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
        Shape = Shape is not null ? ShapeOf() : game.Shape,
    };
}

/// <summary>A body shape as the look overlay saves it (<see cref="BodyShape"/>'s factors; null: follows the height).</summary>
internal sealed class LookShapeValue
{
    public float Height { get; set; } = 1f;
    public float? Width { get; set; }
    public float? Labels { get; set; }
    public float? Colliders { get; set; }
    public float? Step { get; set; }
    public float? Camera { get; set; }

    internal LookShapeValue Copy() => (LookShapeValue)MemberwiseClone();

    internal static LookShapeValue? From(BodyShape shape) => shape.IsNormal ? null : new LookShapeValue
    {
        Height = shape.Height, Width = shape.Width, Labels = shape.Labels, Colliders = shape.Colliders, Step = shape.Step,
        Camera = shape.Camera,
    };

    /// <summary>The shape; a saved factor that isn't finite and above 0 (an edited file) reads as the game's size there.</summary>
    internal BodyShape ToShape() => new()
    {
        Height = BodyShape.Valid(Height) ? Height : 1f,
        Width = Opt(Width), Labels = Opt(Labels), Colliders = Opt(Colliders), Step = Opt(Step), Camera = Opt(Camera),
    };

    private static float? Opt(float? v) => v is { } f && BodyShape.Valid(f) ? f : null;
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

    /// <summary>Sends the entity's body shape to Kiln clients, which draw it (null or normal: the game's size; also when
    /// the entity went).</summary>
    void DrawShape(EntityId entity, BodyShape? shape);

    /// <summary>A new server world (or none): every drawn shape goes.</summary>
    void ClearShapes();

    /// <summary>Applies or clears the entity's server-world body physics factors (colliders and step height).</summary>
    void ApplyPhysics(EntityId entity, BodyShape? shape);

    /// <summary>A new server world (or none): every server-world body physics row goes.</summary>
    void ClearPhysics();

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

    public void Draw(EntityId entity, VisualSlot slot, uint item)
    {
        try
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.looks");
            if (item == 0) VisualsRuntime.ClearOwned(_owner, entity, slot, Api);
            // ApplyWhenEmpty: a bald character or one without a beard has no item in that slot, and gets the mod's style too
            else VisualsRuntime.SetOwned(_owner, entity,
                VisualOverride.Show(slot, new ItemId(item), flags: VisualOverrideFlags.ApplyWhenEmpty), VisualsNative.FlagBaseLayer, Api);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_drawFaultLogged) return;
            _drawFaultLogged = true;
            Log(LogLevel.Warn, $"a mod hairstyle or beard can't be drawn for Kiln clients ({e.Message}); players see the base style");
        }
    }

    public void DrawShape(EntityId entity, BodyShape? shape)
    {
        try
        {
            BodyShapeSync.Set(entity, shape);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_shapeFaultLogged) return;
            _shapeFaultLogged = true;
            Log(LogLevel.Warn, $"a body shape can't be sent to Kiln clients ({e.Message}); players see the game's size");
        }
    }

    private bool _shapeFaultLogged;

    public void ClearShapes() => BodyShapeSync.ClearAll();

    public void ApplyPhysics(EntityId entity, BodyShape? shape)
    {
        try
        {
            BodyShapeSync.SetServerPhysics(entity, shape);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_physicsFaultLogged) return;
            _physicsFaultLogged = true;
            Log(LogLevel.Warn, $"body colliders/step can't be applied on the server ({e.Message}); characters keep the game's physics");
        }
    }

    private bool _physicsFaultLogged;

    public void ClearPhysics() => BodyShapeSync.ClearServerPhysics();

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
        public BodyShape DrawnShape = BodyShape.Normal;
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
    private static readonly Dictionary<uint, (LookOverlayValue Overlay, uint Hair, uint Beard, BodyShape Shape)> Others = new();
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

    /// <summary>A server character profile's body shape (char-1b-body, ProfileLooks): saved into the character's carried
    /// overlay as the upload commits. A player already in game gets it as a carried overlay change (Source Join, as
    /// imported carried data), so the look events see it.</summary>
    internal static void SaveCarriedShape(CharacterKey character, BodyShape shape)
    {
        if (character.IsNone) return;
        var overlay = _host.LoadOverlay(character) ?? new LookOverlayValue();
        overlay.Shape = LookShapeValue.From(shape);
        _host.SaveOverlay(character, overlay);
        OnImported(character);
    }

    /// <summary>The body shape the character's carried overlay holds (null: none or no carried data).</summary>
    internal static BodyShape? CarriedShape(CharacterKey character) =>
        character.IsNone ? null : _host.LoadOverlay(character)?.Shape?.ToShape();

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
    /// draws no body. The body shape always goes into the overlay (the bytes have no place for it).</summary>
    internal static (CharacterLook Game, LookOverlayValue Overlay) Split(CharacterLook look, CharacterLook current)
    {
        var o = new LookOverlayValue { Shape = LookShapeValue.From(look.Shape) };
        var g = look with { Shape = BodyShape.Normal };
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

    /// <summary>CharacterBody.Set: the look with <paramref name="shape"/>, through <see cref="SetCore"/>. From a handler of
    /// the character's own CharacterLookChanging: an edit of that change's shape.</summary>
    internal static bool SetShape(EntityId entity, BodyShape shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        VisualsRuntime.RequireServerTick("CharacterBody.Set");
        if (entity.IsNone) throw new ArgumentException("CharacterBody.Set: entity must not be EntityId.None", nameof(entity));
        if (Pending(entity) is { } pending)
        {
            pending.Look = pending.Look with { Shape = shape };
            return !pending.Canceled;
        }
        if (Of(entity) is not { } current) return false;
        return SetCore(entity, current with { Shape = shape });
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
            var known = Others.TryGetValue(entity.Value, out var was);
            var hair = overlay.Hair;
            var beard = overlay.Beard;
            var shape = overlay.ShapeOf();
            if (was.Hair != hair) _host.Draw(entity, VisualSlot.Hair, hair);
            if (was.Beard != beard) _host.Draw(entity, VisualSlot.Beard, beard);
            if ((known ? was.Shape : BodyShape.Normal) != shape)
            {
                _host.DrawShape(entity, shape);
                _host.ApplyPhysics(entity, shape);
            }
            if (overlay.IsEmpty) Others.Remove(entity.Value);
            else Others[entity.Value] = (overlay, hair, beard, shape);
        }
        return true;
    }

    private static void DrawLocked(EntityId entity, Seen s)
    {
        var hair = s.Overlay?.Hair ?? 0;
        var beard = s.Overlay?.Beard ?? 0;
        var shape = s.Overlay?.ShapeOf() ?? BodyShape.Normal;
        if (s.DrawnHair != hair) { _host.Draw(entity, VisualSlot.Hair, hair); s.DrawnHair = hair; }
        if (s.DrawnBeard != beard) { _host.Draw(entity, VisualSlot.Beard, beard); s.DrawnBeard = beard; }
        if (s.DrawnShape != shape)
        {
            _host.DrawShape(entity, shape);
            _host.ApplyPhysics(entity, shape);
            s.DrawnShape = shape;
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
                _host.ClearShapes();   // the shapes drawn for the last world's characters
                _host.ClearPhysics();  // and the server-world collider/step rows for the last world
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
                    // a player who left takes their drawn shape along (Kiln clients drop it); kiln.visuals drops the
                    // entity's hair and beard entries itself
                    if (SeenPlayers.Remove(id, out var left) && !left.DrawnShape.IsNormal)
                    {
                        var goneId = new EntityId(id);
                        _host.DrawShape(goneId, null);
                        _host.ApplyPhysics(goneId, null);
                    }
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
                    if (Others.Remove(id, out var went) && !went.Shape.IsNormal)
                    {
                        var goneId = new EntityId(id);
                        _host.DrawShape(goneId, null);
                        _host.ApplyPhysics(goneId, null);
                    }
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
