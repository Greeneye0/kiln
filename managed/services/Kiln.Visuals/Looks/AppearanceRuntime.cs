// SPDX-License-Identifier: MIT
// Appearance (KILNX037, char-1a-look): a character's look on the server world. The game's CharacterSetup component (44
// bytes, replicated by the game) always holds a look every game can draw: the game's own presets, colours and styles. What it
// cannot hold (a mod's preset, colour, hairstyle or beard, an id no game list has) lives in Kiln's look overlay, carried with
// the character (CharacterData.Carried of Kiln's own owner "kiln-looks", key "look"; a villager's for the session) and drawn
// for Kiln clients through kiln.visuals base-layer entries of Kiln's owner: Hair and Beard (a mod's style, a mod's colour),
// Skin, EyeBrows and Eyes (a mod's colour). Players without Kiln see the game's bytes, where a mod's content is its Base (a
// colour's nearest game colour unless it names one; char-3-looks). Appearance.Set splits a look between the two by itself
// (owner pick D1, D2 of 2026-12-18). A barber pick of a mod's hairstyle (Kiln clients list them) is split the same way, and
// put back when the style's LookUnlock refuses the player.
// The body shape (CharacterLook.Shape, char-1b-body) is overlay only: the game's bytes have no place for it. Kiln clients
// draw it through kiln:bodies (BodyShapeSync.cs). Only an explicit choice in a barber draft changes it.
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
    // A hosted barber draft's Hair or Beard is a tile the player picked (CharacterLook.BarberHair, BarberBeard), not the
    // mod's: ApplyBarberDraft checks its unlock. Internal, so never in the carried JSON; SameAs leaves them out.
    internal bool BarberHair { get; set; }
    internal bool BarberBeard { get; set; }
    public uint HairColor { get; set; }
    public uint BeardColor { get; set; }
    public uint Skin { get; set; }
    public uint EyeBrows { get; set; }
    public uint Eyes { get; set; }
    /// <summary>The body shape; null: the game's size, and then not written, so an overlay without a shape saves exactly as
    /// before (as <see cref="Parts"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LookShapeValue? Shape { get; set; }

    // Barber drafts only, never in the carried JSON: the draft gives the character back the game's size. Without it an
    // overlay with a shape of the game's size says nothing.
    internal bool NormalShape { get; set; }

    /// <summary>Custom body-part overrides for the 13 non-Hair/non-Beard slots keyed by <see cref="BodyPartSlot"/> name
    /// (value 0 hides the slot; non-zero draws that item on Kiln clients). Null when empty, and then not written, so an
    /// overlay without parts saves exactly as before.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, uint>? Parts { get; set; }

    /// <summary>The parts in mods' places, by the place's full name. Null when empty, and then not written, so an overlay
    /// without places saves exactly as before. A place or part of a mod that isn't loaded stays and isn't drawn.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, LookPlaceValue>? Places { get; set; }

    /// <summary>The regions hidden by code (<see cref="BodyRegions.Hide"/>), by their full names; null when none, and then not
    /// written. Not part of a <see cref="CharacterLook"/>: a new look keeps them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Regions { get; set; }

    internal bool IsEmpty => (Places is null || Places.Count == 0) && (Regions is null || Regions.Count == 0) && Body is null && Preset == 0 && Voice == 0 && Hair == 0 && Beard == 0 && HairColor == 0 && BeardColor == 0 &&
                             Skin == 0 && EyeBrows == 0 && Eyes == 0 && (Parts is null || Parts.Count == 0) &&
                             (Shape is null || (Shape.ToShape().IsNormal && !NormalShape));

    internal LookOverlayValue Copy()
    {
        var copy = (LookOverlayValue)MemberwiseClone();
        copy.Shape = Shape?.Copy();
        copy.Places = Places is { Count: > 0 } ? Places.ToDictionary(kv => kv.Key, kv => kv.Value.Copy(), StringComparer.Ordinal) : null;
        copy.Regions = Regions is { Count: > 0 } ? [.. Regions] : null;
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
          BeardColor == o.BeardColor && Skin == o.Skin && EyeBrows == o.EyeBrows && Eyes == o.Eyes && SameParts(Parts, o.Parts) &&
          ShapeOf() == o.ShapeOf() && SamePlaces(Places, o.Places) &&
          (Regions ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(o.Regions ?? []);

    /// <summary>The shape the overlay holds (<see cref="BodyShape.Normal"/> without one, or with one that isn't valid).</summary>
    internal BodyShape ShapeOf() => Shape?.ToShape() ?? BodyShape.Normal;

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
        var places = new Dictionary<BodyPlaceRef, PlacedPart>();
        foreach (var (place, v) in Places ?? [])
            if (!string.IsNullOrEmpty(place) && v.Part != 0)
                places[new BodyPlaceRef(place)] = new PlacedPart(new LookItemRef(v.Part), PlaceColors.From(v.Colors));
        return game with
        {
            Places = places.Count > 0 ? places : game.Places,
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
            Shape = Shape is not null ? ShapeOf() : game.Shape,
            ShapeNamed = Shape is not null || game.ShapeNamed,
        };
    }

    internal static bool TryParsePartKey(string key, out BodyPartSlot slot)
    {
        if (LookCatalogData.TryParsePartSlot(key, out slot) && slot is not (BodyPartSlot.Hair or BodyPartSlot.Beard))
            return true;
        slot = default;
        return false;
    }

    private static bool SamePlaces(Dictionary<string, LookPlaceValue>? a, Dictionary<string, LookPlaceValue>? b)
    {
        if ((a?.Count ?? 0) != (b?.Count ?? 0)) return false;
        foreach (var (place, v) in a ?? [])
            if (b is null || !b.TryGetValue(place, out var other) || !v.SameAs(other)) return false;
        return true;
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

/// <summary>One place as the look overlay saves it: <c>{ "part": item, "colors": [0xRRGGBB or null, ...] }</c>.</summary>
internal sealed class LookPlaceValue
{
    [System.Text.Json.Serialization.JsonPropertyName("part")]
    public uint Part { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("colors")]
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public uint?[]? Colors { get; set; }

    internal LookPlaceValue Copy() => new() { Part = Part, Colors = Colors is null ? null : [.. Colors] };

    internal bool SameAs(LookPlaceValue o) => Part == o.Part && (Colors ?? []).SequenceEqual(o.Colors ?? []);
}

/// <summary>What Kiln's base layer draws in one body slot for a character's look overlay.</summary>
internal readonly record struct LookPartDraw(bool Active, bool Hidden, uint ItemId)
{
    public static readonly LookPartDraw None = default;
    public static LookPartDraw Hide => new(true, true, 0);
    public static LookPartDraw Show(uint itemId) => new(true, false, itemId);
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
    /// <summary>Since 0.2.0-dev.33.34. Not written without them, so a shape without proportions saves as before.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LookProportionsValue? Proportions { get; set; }

    internal LookShapeValue Copy()
    {
        var copy = (LookShapeValue)MemberwiseClone();
        copy.Proportions = Proportions?.Copy();
        return copy;
    }

    internal static LookShapeValue? From(BodyShape shape) => shape.IsNormal ? null : new LookShapeValue
    {
        Height = shape.Height, Width = shape.Width, Labels = shape.Labels, Colliders = shape.Colliders, Step = shape.Step,
        Camera = shape.Camera, Proportions = LookProportionsValue.From(shape.Proportions),
    };

    /// <summary>The shape; a saved factor that isn't finite and above 0 (an edited file) reads as the game's size there.</summary>
    internal BodyShape ToShape() => new()
    {
        Height = BodyShape.Valid(Height) ? Height : 1f,
        Width = Opt(Width), Labels = Opt(Labels), Colliders = Opt(Colliders), Step = Opt(Step), Camera = Opt(Camera),
        Proportions = Proportions?.ToProportions(),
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

    /// <summary>As <see cref="LoadOverlay"/>. False: one is saved and can't be read, which is not the same as none.</summary>
    bool TryLoadOverlay(CharacterKey character, out LookOverlayValue? overlay)
    {
        overlay = LoadOverlay(character);
        return true;
    }

    /// <summary>Stores the character's carried overlay (null: removes it). One that can't be read is kept beside it.</summary>
    void SaveOverlay(CharacterKey character, LookOverlayValue? value);

    /// <summary>Draws <paramref name="entry"/> in one of the entity's body slots (Hair, Beard, Skin, EyeBrows, Eyes) on Kiln
    /// clients, under every mod's entries (null: Kiln draws nothing there).</summary>
    void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry);

    /// <summary>Sends the entity's body shape to Kiln clients, which draw it (null or normal: the game's size; also when
    /// the entity went).</summary>
    void DrawShape(EntityId entity, BodyShape? shape);

    /// <summary>A new server world (or none): every drawn shape goes.</summary>
    void ClearShapes();

    /// <summary>Sends what the entity wears in mods' places and its hidden regions to Kiln clients, which draw it: the whole
    /// list each time (null: none; also when the entity went).</summary>
    void DrawPlaces(EntityId entity, PlacedDraw? draw) { }

    /// <summary>A new server world (or none): every character's places go.</summary>
    void ClearPlaces() { }

    /// <summary>A game client that joined a server: it knows what the server sent, not the saved looks.</summary>
    bool JoinedClient => false;

    /// <summary>A process that draws the world (a joined client or a host).</summary>
    bool IsClient => false;

    /// <summary>Applies or clears the entity's server-world body physics factors (colliders and step height).</summary>
    void ApplyPhysics(EntityId entity, BodyShape? shape);

    /// <summary>A new server world (or none): every server-world body physics row goes.</summary>
    void ClearPhysics();

    /// <summary>Draws, hides or clears one of the 13 extra body-part slots on Kiln clients (a base-layer entry of Kiln's own,
    /// as <see cref="Draw"/>; ApplyWhenEmpty: an empty slot such as <c>BodyPart_EyeBrow</c> still takes the part).</summary>
    void DrawPart(EntityId entity, VisualSlot slot, LookPartDraw draw) =>
        Draw(entity, slot, !draw.Active ? null
            : draw.Hidden ? VisualOverride.Hide(slot)
            : VisualOverride.Show(slot, new ItemId(draw.ItemId), flags: VisualOverrideFlags.ApplyWhenEmpty));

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
        try
        {
            var key = CharacterData.KeyOf(entity);
            // Not known yet, so a look set now waits for the saved one (SavedLooks.InitialLayer): while the world's saved data
            // isn't read (a hosted world before its load, a busy folder), finding none would count as none saved; and before
            // the character's id came, the key is their account's, whose record every character of theirs would share.
            if (key.IsNone || !SavesRuntime.WorldDataReady) return CharacterKey.None;
            return key.IsAccountOnly && PlayerCharacters.Status is { Resolved: true, Records: true } ? CharacterKey.None : key;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException) { return CharacterKey.None; }
    }

    public LookOverlayValue? LoadOverlay(CharacterKey character) => TryLoadOverlay(character, out var value) ? value : null;

    public bool TryLoadOverlay(CharacterKey character, out LookOverlayValue? overlay)
    {
        var read = As(() => (Ok: SavedLooks.TryRead(character, out var v), Value: v));
        overlay = read.Value;
        return read.Ok;
    }

    public void SaveOverlay(CharacterKey character, LookOverlayValue? value) => As(() =>
    {
        if (!SavedLooks.MakeRoom(character)) return false;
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

    public void Draw(EntityId entity, VisualSlot slot, VisualOverride? entry)
    {
        try
        {
            if (_owner == 0) _owner = Backend.Current.OwnerCreate("kiln.looks");
            if (entry is not { } e) VisualsRuntime.ClearOwned(_owner, entity, slot, Api);
            else VisualsRuntime.SetOwned(_owner, entity, e, VisualsNative.FlagBaseLayer, Api);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_drawFaultLogged) return;
            _drawFaultLogged = true;
            Log(LogLevel.Warn, $"a mod's look or body part can't be drawn for Kiln clients ({e.Message}); players see its base");
        }
    }

    public void DrawShape(EntityId entity, BodyShape? shape)
    {
        try
        {
            BodyShapeSync.Set(entity, shape);
            ProportionSync.Set(entity, shape);   // its proportions and width (kiln:body-proportions)
            CharacterEditorDraftNet.OwnShapeChanged(entity, shape);   // whole, to its own player (the barber's sliders)
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_shapeFaultLogged) return;
            _shapeFaultLogged = true;
            Log(LogLevel.Warn, $"a body shape can't be sent to Kiln clients ({e.Message}); players see the game's size");
        }
    }

    private bool _shapeFaultLogged;

    public void ClearShapes()
    {
        BodyShapeSync.ClearAll();
        ProportionSync.ClearAll();
    }

    public void DrawPlaces(EntityId entity, PlacedDraw? draw)
    {
        try
        {
            BodyPartSync.Set(entity, draw);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException)
        {
            if (_placesFaultLogged) return;
            _placesFaultLogged = true;
            Log(LogLevel.Warn, $"the parts in mods' places can't be sent to Kiln clients ({e.Message}); players don't see them");
        }
    }

    private bool _placesFaultLogged;

    public void ClearPlaces() => BodyPartSync.ClearAll();

    public bool JoinedClient => Client.Available && Client.IsClient && !Client.IsHosting;

    public bool IsClient => Client.Available && Client.IsClient;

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
    /// <summary>What Kiln sent for each character's places (under <see cref="Gate"/>).</summary>
    private static readonly Dictionary<uint, PlacedDraw> DrawnPlaces = new();

    /// <summary>A player Kiln saw in game: the component as last seen (or written), its look and the overlay drawn.</summary>
    private sealed class Seen
    {
        public required byte[] Bytes;
        public required CharacterLook Game;
        public LookOverlayValue? Overlay;
        /// <summary>The saved layer while it isn't the one that shows: it is arriving, or a handler canceled that. A change
        /// goes into it too (<see cref="SaveLocked"/>). Null: <see cref="Overlay"/> is the saved one.</summary>
        public LookOverlayValue? Kept;
        public CharacterKey Key;
        public readonly VisualOverride?[] Drawn = new VisualOverride?[DrawnSlots.Length];
        public BodyShape DrawnShape = BodyShape.Normal;
        public readonly LookPartDraw[] DrawnParts = new LookPartDraw[VisualsNative.BodyPartSlotCount];
    }

    /// <summary>A character that is not a player (a villager): its session overlay and what Kiln draws for it.</summary>
    private sealed class Other
    {
        public required LookOverlayValue Overlay;
        /// <summary>A player's, from before Kiln saw them and knew their character (<see cref="Join"/> takes it over).</summary>
        public bool Player;
        public readonly VisualOverride?[] Drawn = new VisualOverride?[DrawnSlots.Length];
        public readonly LookPartDraw[] DrawnParts = new LookPartDraw[VisualsNative.BodyPartSlotCount];
        public BodyShape DrawnShape = BodyShape.Normal;
    }

    /// <summary>The body slots Kiln draws the overlay in.</summary>
    private static readonly VisualSlot[] DrawnSlots = [VisualSlot.Hair, VisualSlot.Beard, VisualSlot.Skin, VisualSlot.EyeBrows, VisualSlot.Eyes];

    /// <summary>A character whose <see cref="CharacterLookChangingEvent"/> is being raised: the event (a Set or Barber.Wear
    /// of that character edits its Look) and the component before the change (what Of and GameLook read meanwhile; null:
    /// read as usual).</summary>
    private sealed class Decision
    {
        public CharacterLookChangingEvent? Event;  // null: only what Of and GameLook read (AsBefore)
        public byte[]? Before;
    }

    private static readonly object Gate = new();
    private static IAppearanceHost _host = LiveAppearanceHost.Instance;
    private static readonly Dictionary<uint, Seen> SeenPlayers = new();
    private static readonly Dictionary<uint, Other> Others = new();
    private static readonly HashSet<CharacterKey> Reload = [];
    /// <summary>Kiln's writes in flight, by entity: the bytes they write.</summary>
    private static readonly Dictionary<uint, (byte[] Bytes, Task<bool> Done)> Writing = new();
    /// <summary>Characters whose CharacterLookChanging is being raised, by entity.</summary>
    private static readonly Dictionary<uint, Decision> Deciding = new();
    private static uint _session;
    private static int _drawnVersion;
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
            DrawnPlaces.Clear();
            _session = 0;
            _importedSub?.Dispose();
            _importedSub = null;
        }
    }

    /// <summary>A client's carried data came in: its overlay is read again at the next pump, or before a mod's call that
    /// comes first (<see cref="ReadSaved"/>).</summary>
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
        if (_importedSub is not null) return;
        // Before every mod's handler: one that dresses the player there must find the copy that came in still to be read.
        try { _importedSub = Events.OnBeforeMods<CharacterImportedEvent>(e => OnImported(e.Character)); }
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

    // A player slot can be occupied again between pumps. Retire the old look, including an in-flight
    // setup write, before consulting it for the new character. A temporarily unavailable key proves nothing.
    // The saved layer is read here too (ReadSaved); the pump does that itself, once it has the component.
    private static CharacterKey CurrentKey(EntityId entity, bool pump = false)
    {
        var key = _host.KeyOf(entity);
        if (key.IsNone) return key;
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var old) && !old.Key.IsNone && old.Key != key)
            {
                SeenPlayers.Remove(entity.Value);
                Writing.Remove(entity.Value);
                DrawLocked(entity, null, old.Drawn, old.DrawnParts, ref old.DrawnShape);
            }
        }
        if (!pump) ReadSaved(entity, key);
        return key;
    }

    // Takes in the saved layer of a player Kiln holds a look for, when the key has just become known or a copy came from
    // their game: the pump does, and so does a mod's call that comes first, before it builds a change on the layer Kiln
    // holds and saves that over the saved one.
    private static void ReadSaved(EntityId entity, CharacterKey key)
    {
        Seen? s;
        bool first;
        lock (Gate)
        {
            // not from a handler of the character's own change: the change in hand saves at its end
            if (Deciding.ContainsKey(entity.Value) || !SeenPlayers.TryGetValue(entity.Value, out s)) return;
            first = s.Key.IsNone;   // the character became known after the look did
            if (first) s.Key = key;
            if (s.Key.IsNone || (!Reload.Remove(s.Key) && !first)) return;
        }
        Arrived(entity, s, first);
    }

    // Saves the layer a change leaves, before Seen.Overlay takes it. While another layer is saved than the one that shows
    // (Seen.Kept), only what the change changes goes into the saved one: in the layer, and in the look that shows (was and
    // has: a game value the player or a mod picked is in the game's bytes, and the saved one must not cover it later).
    private static void SaveLocked(Seen s, CharacterKey key, LookOverlayValue? now, CharacterLook? was = null, CharacterLook? has = null)
    {
        if (s.Kept is { } kept)
        {
            now = SavedLooks.WithEdits(kept, s.Overlay, now, was, has);
            s.Kept = now ?? new();
        }
        _host.SaveOverlay(key, now);
    }

    private static LookOverlayValue? OverlayOf(EntityId entity, CharacterKey key)
    {
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s)) return s.Overlay;
            // a session overlay, from before the key was known, never goes over the saved layer
            if (key.IsNone && Others.TryGetValue(entity.Value, out var o)) return o.Overlay;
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
        if (entity.IsNone) return null;
        var key = CurrentKey(entity);
        if (GameOf(ReadSetup(entity)) is not { } game) return null;
        return OverlayOf(entity, key) is { } o ? o.Over(game) : game;
    }

    /// <summary>Any thread: the shape Kiln holds for a player it saw (the game's size without one).</summary>
    internal static BodyShape HeldShape(EntityId player)
    {
        lock (Gate) return SeenPlayers.TryGetValue(player.Value, out var s) && s.Overlay is { } o ? o.ShapeOf() : BodyShape.Normal;
    }

    // ---- the split ----

    /// <summary>Splits <paramref name="look"/> into what the game's bytes hold and the overlay: every field whose id a game
    /// list has goes into the bytes; one no game list has (a mod's, a body type other than Female or Male) goes into the
    /// overlay, and the bytes keep a value every game draws: a mod's content's Base (a preset's Base, a colour's Base or the
    /// game colour of the field's kind closest to it, a style's like-style), else the current one when the game knows it,
    /// else the preset's (hair and beard). A preset of <see cref="CharacterPresetRef.None"/> keeps the current one: without a
    /// preset the game draws no body. The body shape always goes into the overlay (the bytes have no place for it).</summary>
    internal static (CharacterLook Game, LookOverlayValue Overlay) Split(CharacterLook look, CharacterLook current)
    {
        var o = new LookOverlayValue { Shape = LookShapeValue.From(look.Shape) };
        var g = look with { Shape = BodyShape.Normal, ShapeNamed = false };
        if (look.Body is not (BodyType.Female or BodyType.Male))
        {
            o.Body = (byte)look.Body;
            g = g with { Body = current.Body };
        }
        if (look.Preset.IsNone)
        {
            g = g with { Preset = current.Preset };
        }
        else if (!CharacterCatalog.IsGamePreset(look.Preset))
        {
            o.Preset = look.Preset.Value;
            var b = ModLooks.Preset(look.Preset.Value)?.Base ?? CharacterPresetRef.None;
            g = g with { Preset = CharacterCatalog.IsGamePreset(b) ? b : current.Preset };
        }
        if (!look.Voice.IsNone && !CharacterCatalog.IsGameVoice(look.Voice))
        {
            o.Voice = look.Voice.Value;
            g = g with { Voice = current.Voice };
        }
        var preset = CharacterCatalog.Preset(g.Preset) ?? CharacterCatalog.Preset(current.Preset);
        if (!CharacterCatalog.IsGameStyle(look.Hair))
        {
            o.Hair = look.Hair.Value;
            g = g with { Hair = BaseStyle(look.Hair, current.Hair, preset?.Hair) };
        }
        if (!CharacterCatalog.IsGameStyle(look.Beard))
        {
            o.Beard = look.Beard.Value;
            g = g with { Beard = BaseStyle(look.Beard, current.Beard, preset?.Beard) };
        }
        g = g with
        {
            HairColor = Color(look.HairColor, current.HairColor, CharacterColorKind.Hair, v => o.HairColor = v),
            BeardColor = Color(look.BeardColor, current.BeardColor, CharacterColorKind.Hair, v => o.BeardColor = v),
            Skin = Color(look.Skin, current.Skin, CharacterColorKind.Skin, v => o.Skin = v),
            EyeBrows = Color(look.EyeBrows, current.EyeBrows, CharacterColorKind.EyeBrows, v => o.EyeBrows = v),
            Eyes = Color(look.Eyes, current.Eyes, CharacterColorKind.Eyes, v => o.Eyes = v),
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
        if (look.Places.Count > 0)
            o.Places = look.Places.ToDictionary(kv => kv.Key.Key, kv => new LookPlaceValue { Part = kv.Value.Part.Value, Colors = PlaceColors.Saved(kv.Value.Colors) },
                StringComparer.Ordinal);
        g = g.WithoutPlaces();
        return (g, o);

        static LookItemRef BaseStyle(LookItemRef style, LookItemRef current, LookItemRef? preset) =>
            ModLooks.Style(style.Value) is { Base: not 0 } m && CharacterCatalog.IsGameStyle(new LookItemRef(m.Base)) ? new LookItemRef(m.Base)
            : CharacterCatalog.IsGameStyle(current) ? current
            : preset is { } p && CharacterCatalog.IsGameStyle(p) ? p
            : LookItemRef.None;

        static CharacterColorRef Color(CharacterColorRef want, CharacterColorRef current, CharacterColorKind field, Action<uint> overlay)
        {
            if (want.IsNone || CharacterCatalog.IsGameColor(want)) return want;
            overlay(want.Value);
            if (ModLooks.Color(want.Value) is not { } m) return current;
            // a mod's colour: its Base when it is one of the field's kind, else the field's game colour closest to it
            var same = field == CharacterColorKind.Hair ? m.Kind is CharacterColorKind.Hair or CharacterColorKind.Beard : m.Kind == field;
            var b = same ? ModLooks.BaseOf(m) : CharacterCatalog.Nearest(field, m.Color)?.Id ?? CharacterColorRef.None;
            return CharacterCatalog.IsGameColor(b) ? b : current;
        }
    }

    // ---- drawing the overlay ----

    /// <summary>What Kiln draws in <paramref name="slot"/> for an overlay: a mod's hairstyle or beard (with its mod colour),
    /// a mod's hair or beard colour alone, or a mod's skin, eyebrow or eye colour. Null: nothing (the game's bytes show).</summary>
    internal static VisualOverride? EntryFor(VisualSlot slot, LookOverlayValue? o)
    {
        if (o is null) return null;
        return slot switch
        {
            VisualSlot.Hair => Style(VisualSlot.Hair, o.Hair, o.HairColor),
            VisualSlot.Beard => Style(VisualSlot.Beard, o.Beard, o.BeardColor),
            VisualSlot.Skin => Tint(VisualSlot.Skin, o.Skin),
            VisualSlot.EyeBrows => Tint(VisualSlot.EyeBrows, o.EyeBrows),
            VisualSlot.Eyes => Tint(VisualSlot.Eyes, o.Eyes),
            _ => null,
        };

        static VisualOverride? Style(VisualSlot slot, uint item, uint color)
        {
            var m = ModLooks.Color(color);
            VisualColors? colors = m is null ? null : new VisualColors(m.Color, m.Color, m.Tips);
            var fallback = m is null ? CharacterColorRef.None
                : m.Kind is CharacterColorKind.Hair or CharacterColorKind.Beard ? ModLooks.BaseOf(m)
                : CharacterCatalog.Nearest(CharacterColorKind.Hair, m.Color)?.Id ?? CharacterColorRef.None;
            // ApplyWhenEmpty: a bald character or one without a beard has no item in that slot, and gets the mod's style too
            if (item != 0)
                return VisualOverride.Show(slot, new ItemId(item), flags: VisualOverrideFlags.ApplyWhenEmpty) with { Colors = colors, Fallback = fallback };
            return colors is { } c ? VisualOverride.Recolor(slot, c) with { Fallback = fallback } : null;
        }

        static VisualOverride? Tint(VisualSlot slot, uint color) =>
            ModLooks.Color(color) is { } m ? VisualOverride.Recolor(slot, VisualColors.All(m.Color)) : null;
    }

    /// <summary>Draws what differs from what Kiln drew for the character (under <see cref="Gate"/>): the body slots (Hair,
    /// Beard, Skin, EyeBrows, Eyes), the 13 body parts (char-3-parts) and the body shape (sent to Kiln clients and applied to
    /// the server's colliders and step height).</summary>
    private static void DrawLocked(EntityId entity, LookOverlayValue? overlay, VisualOverride?[] drawn, LookPartDraw[] drawnParts,
        ref BodyShape drawnShape)
    {
        for (var i = 0; i < DrawnSlots.Length; i++)
        {
            var want = EntryFor(DrawnSlots[i], overlay);
            if (Nullable.Equals(want, drawn[i])) continue;
            _host.Draw(entity, DrawnSlots[i], want);
            drawn[i] = want;
        }
        DrawPartsLocked(entity, overlay, drawnParts);
        DrawPlacesLocked(entity, overlay);
        var shape = overlay?.ShapeOf() ?? BodyShape.Normal;
        if (shape == drawnShape) return;
        _host.DrawShape(entity, shape);
        _host.ApplyPhysics(entity, shape);
        drawnShape = shape;
    }

    /// <summary>Sends what differs from what Kiln sent for the character's places and hidden regions (under <see cref="Gate"/>).</summary>
    private static void DrawPlacesLocked(EntityId entity, LookOverlayValue? overlay)
    {
        var want = PlacedDrawOf(overlay);
        DrawnPlaces.TryGetValue(entity.Value, out var was);
        if (PlacedDraws.Same(was, want)) return;
        _host.DrawPlaces(entity, want);
        if (want is null) DrawnPlaces.Remove(entity.Value);
        else DrawnPlaces[entity.Value] = want;
        if (BodyPlaceCatalog.CrowdOf(overlay) is { } crowd) _host.Log(LogLevel.Warn, crowd);
    }

    /// <summary>What is drawn for an overlay's places and regions: the parts whose place and block a loaded mod has, the
    /// regions code hides, and those the parts in the game's 15 slots hide (a placed part's own are in its definition).</summary>
    internal static PlacedDraw? PlacedDrawOf(LookOverlayValue? o)
    {
        if (o is null) return null;
        var rows = new List<PlacedRow>();
        foreach (var (place, v) in (o.Places ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (BodyPlaceCatalog.Place(place) is not null && BodyPlaceCatalog.PartByItem(v.Part) is not null)
                rows.Add(PlaceColors.Row(BodyPlaceCatalog.NumberOf(place), v.Part, v.Colors));
        var names = new List<string>(o.Regions ?? []);
        foreach (var item in (o.Parts?.Values.AsEnumerable() ?? []).Append(o.Hair).Append(o.Beard))
            if (item != 0 && BodyPlaceCatalog.PartByItem(item) is null) names.AddRange(BodyPlaceCatalog.RegionsOfItem(item).Regions);
        var shapes = names.Select(n => BodyPlaceCatalog.Region(n)?.Shape).Where(g => g is not null).Select(g => g!.Value)
            .Distinct().ToArray();
        return rows.Count == 0 && shapes.Length == 0 ? null : new PlacedDraw(rows, shapes);
    }

    // ---- places and regions ----

    internal static bool JoinedClient => _host.JoinedClient;

    internal static bool IsClient => _host.IsClient;

    /// <summary>BodyPlaces.Set and Clear: one place of the character's look (null: emptied). From a handler of the
    /// character's own CharacterLookChanging: an edit of that change.</summary>
    internal static bool SetPlace(EntityId entity, string place, PlacedPart? part, string api)
    {
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        CharacterLook Edit(CharacterLook l) => part is null ? l.WithoutPlace(place) : l.WithPlace(place, part);
        if (Pending(entity) is { } pending)
        {
            pending.Look = Edit(pending.Look);
            return !pending.Canceled;
        }
        if (Of(entity) is not { } current) return false;
        return SetCore(entity, Edit(current), LookChangeSource.Mod);
    }

    /// <summary>BodyPlaces.ClearAll: every place of the character's look.</summary>
    internal static bool ClearPlacesOf(EntityId entity, string api)
    {
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (Pending(entity) is { } pending)
        {
            pending.Look = pending.Look.WithoutPlaces();
            return !pending.Canceled;
        }
        if (Of(entity) is not { } current) return false;
        return SetCore(entity, current.WithoutPlaces(), LookChangeSource.Mod);
    }

    /// <summary>BodyRegions.Hide and Show: the regions code hides are Kiln's layer only, not a field of the look, so no look
    /// event is raised.</summary>
    internal static bool SetRegion(EntityId entity, string region, bool hide, string api)
    {
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        var key = CurrentKey(entity);
        if (GameOf(ReadSetup(entity)) is null) return false;
        var overlay = OverlayOf(entity, key)?.Copy() ?? new LookOverlayValue();
        var list = overlay.Regions ?? [];
        if (list.Contains(region) == hide) return true;
        if (hide) list.Add(region);
        else list.Remove(region);
        overlay.Regions = list.Count == 0 ? null : list;
        var stored = overlay.IsEmpty ? null : overlay;
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s))
            {
                // not under a key that only a handler sees yet: its saved look isn't read (ReadSaved joins the two)
                if (!key.IsNone && key == s.Key) SaveLocked(s, key, stored);
                s.Overlay = stored;
                DrawLocked(entity, s);
                return true;
            }
        }
        if (!key.IsNone)
        {
            _host.SaveOverlay(key, stored);
            return true;
        }
        var player = _host.Players.Contains(entity);
        lock (Gate)
        {
            if (!Others.TryGetValue(entity.Value, out var other)) other = new Other { Overlay = overlay, Player = player };
            other.Overlay = overlay;
            DrawLocked(entity, stored, other);
            if (stored is null) Others.Remove(entity.Value);
            else Others[entity.Value] = other;
        }
        return true;
    }

    /// <summary>BodyRegions.HiddenOn on the server.</summary>
    internal static IReadOnlyList<HiddenRegion> HiddenOn(EntityId entity)
    {
        VisualsRuntime.RequireServerTick("BodyRegions.HiddenOn");
        if (OverlayOf(entity, CurrentKey(entity)) is not { } o) return [];
        var list = new List<HiddenRegion>((o.Regions ?? []).Select(r => new HiddenRegion(new BodyRegionRef(r), "code")));
        var worn = (o.Places?.Values.Select(v => v.Part) ?? []).Concat(o.Parts?.Values.AsEnumerable() ?? []).Append(o.Hair).Append(o.Beard);
        foreach (var item in worn.Where(i => i != 0))
        {
            var (by, regions) = BodyPlaceCatalog.RegionsOfItem(item);
            list.AddRange(regions.Select(r => new HiddenRegion(new BodyRegionRef(r), by)));
        }
        return list;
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
        return SetCore(entity, look, LookChangeSource.Mod);
    }

    /// <summary>The character editor's barber draft on the host's own player (CharacterEditor.SetDraft, then Finish): the
    /// draft's overlay laid over the look Kiln holds for the character field by field (<see cref="BarberDraftLook"/>), then
    /// written as <see cref="Set"/> writes, with Source Barber (the player's barber pick: a handler that refuses barber
    /// changes refuses it too). The editor's look a mod drafts from has the game's bytes and what SetDraft staged, none of
    /// the character's stored mod content, so a whole-look write would drop a mod hairstyle, colour, custom parts or size
    /// the draft doesn't name. False: no character setup, or canceled.</summary>
    internal static bool ApplyBarberDraft(EntityId entity, LookOverlayValue draft, CharacterLook finalGame, CharacterLook? opened = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(finalGame);
        const string api = "CharacterEditor.SetDraft";
        VisualsRuntime.RequireServerTick(api);
        if (entity.IsNone) return false;
        var key = CurrentKey(entity);
        LookOverlayValue? held = null;
        CharacterLook? heldGame = null;
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s))
            {
                held = s.Overlay?.Copy();
                heldGame = s.Game;
            }
        }
        if (heldGame is null)
        {
            held = key.IsNone ? null : _host.LoadOverlay(key);
        }
        var before = heldGame ?? finalGame;
        // A tile the player picked that a mod's draft copied (CurrentLook marks it) is the player's pick, as is a mod style
        // in the game's bytes: decide both as the barber's bytes are decided, with their unlock. A mod that sets a style
        // itself gives it.
        bool Picked(bool marked, uint style) => marked && ModLooks.Style(style) is not null;
        if (Picked(draft.BarberHair, draft.Hair) || Picked(draft.BarberBeard, draft.Beard))
        {
            draft = draft.Copy();
            if (Picked(draft.BarberHair, draft.Hair))
            {
                finalGame = finalGame with { Hair = new(draft.Hair) };
                draft.Hair = 0;
            }
            if (Picked(draft.BarberBeard, draft.Beard))
            {
                finalGame = finalGame with { Beard = new(draft.Beard) };
                draft.Beard = 0;
            }
        }
        // Only a pick the look doesn't have yet is checked: the game's half of the Apply, its own Barber change, can have
        // decided it already. That half can also have taken the worn style off, so a refused pick goes back to the look
        // from when the barber opened.
        if (HoldsModContent(finalGame))
            (finalGame, _) = Unlocked(entity, held?.Over(before) ?? before, before, finalGame, finalGame, opened);
        return SetCore(entity, BarberDraftLook(held, before, draft, finalGame), LookChangeSource.Barber);
    }

    /// <summary>The look Kiln holds for a player the pump has seen (null: none yet). The character editor takes it when a
    /// hosted barber opens: a refused pick in the draft goes back to it (<see cref="ApplyBarberDraft"/>).</summary>
    internal static CharacterLook? HeldLook(EntityId entity)
    {
        lock (Gate) return SeenPlayers.TryGetValue(entity.Value, out var s) ? s.Overlay?.Over(s.Game) ?? s.Game : null;
    }

    /// <summary>The same for a player that joined this server (CharacterEditorDraftNet). <paramref name="finalGame"/> is what the
    /// game put in the character, <paramref name="draft"/> a client's word: each mod content newly in it has its unlock rule
    /// asked, as a pick at the barber. The game's half waited for it (<see cref="PumpPlayer"/>), so both are one change over the
    /// look from before the visit. Null: not now (the character isn't seen yet, or a write is on its way), ask again.</summary>
    internal static bool? ApplyJoinedBarberDraft(EntityId entity, LookOverlayValue draft, CharacterLook finalGame, long opening)
    {
        if (entity.IsNone) return false;
        var key = CurrentKey(entity);
        byte[] beforeBytes;
        CharacterLook before;
        LookOverlayValue? held;
        lock (Gate)
        {
            if (Writing.TryGetValue(entity.Value, out var w) && !w.Done.IsCompleted) return null;
            if (!SeenPlayers.TryGetValue(entity.Value, out var s)) return null;
            (beforeBytes, before, held) = (s.Bytes, s.Game, s.Overlay?.Copy());
        }
        var bytes = _host.ReadSetup(entity);
        if (GameOf(bytes) is not { } game || game != finalGame) return null;
        // Content can leave after receipt while this draft waits for the component or an earlier write.
        // In particular, merging a vanished preset would first clear every worn style and part.
        draft = CharacterEditorDraftNet.Known(draft, out _);
        if (draft.IsEmpty) return false;
        var old = held?.Over(before) ?? before;
        // The unlock rules read the character as it was before the visit.
        var (look, splitOver) = AsBefore(entity, beforeBytes, () =>
        {
            var (picked, over) = HoldsModContent(game) ? Unlocked(entity, old, before, game, game) : (game, game);
            // An explicit preset clears every held style and part. Decide it before that destructive merge,
            // so refusing it still leaves the player's other choices and the draft's independent fields.
            if (draft.Preset != 0 && draft.Preset != old.Preset.Value && Refuses(entity, ModLooks.Preset(draft.Preset)?.Unlock, "a barber draft"))
            {
                draft = draft.Copy();
                draft.Preset = 0;
                (picked, over) = (picked with { Preset = before.Preset }, over with { Preset = before.Preset });
            }
            return (UnlockedLayer(entity, old, BarberDraftLook(held, before, draft, picked)), over);
        });
        if (RaiseChanging(entity, LookChangeSource.Barber, old, look, beforeBytes) is { } ev)
        {
            if (ev.Canceled)
            {
                // The game's half goes too. Where it can't, it stays the player's own pick (the next look at the player).
                if (!bytes.AsSpan().SequenceEqual(beforeBytes) && !WriteSetup(entity, beforeBytes))
                    _host.Log(LogLevel.Warn, $"player {entity.Value}: a canceled barber draft couldn't be undone");
                return false;
            }
            look = ev.Look;
        }
        if (!Write(entity, key, bytes!, splitOver, look, old, out var effective)) return false;
        Changed(entity, LookChangeSource.Barber, old, effective);
        return true;
    }

    // Meanwhile Of and GameLook read the component as it was.
    private static T AsBefore<T>(EntityId entity, byte[] before, Func<T> ask)
    {
        lock (Gate) Deciding[entity.Value] = new Decision { Before = before };
        try { return ask(); }
        finally { lock (Gate) Deciding.Remove(entity.Value); }
    }

    /// <summary><paramref name="look"/> with each mod content that isn't in <paramref name="old"/> and that its rule refuses the
    /// player as it was in <paramref name="old"/>.</summary>
    private static CharacterLook UnlockedLayer(EntityId p, CharacterLook old, CharacterLook look)
    {
        const string what = "a barber draft";
        if (look.Hair != old.Hair && Refuses(p, ModLooks.Style(look.Hair.Value)?.Unlock, what)) look = look with { Hair = old.Hair };
        if (look.Beard != old.Beard && Refuses(p, ModLooks.Style(look.Beard.Value)?.Unlock, what)) look = look with { Beard = old.Beard };
        if (look.HairColor != old.HairColor && Refuses(p, ModLooks.Color(look.HairColor.Value)?.Unlock, what)) look = look with { HairColor = old.HairColor };
        if (look.BeardColor != old.BeardColor && Refuses(p, ModLooks.Color(look.BeardColor.Value)?.Unlock, what)) look = look with { BeardColor = old.BeardColor };
        if (look.Skin != old.Skin && Refuses(p, ModLooks.Color(look.Skin.Value)?.Unlock, what)) look = look with { Skin = old.Skin };
        if (look.EyeBrows != old.EyeBrows && Refuses(p, ModLooks.Color(look.EyeBrows.Value)?.Unlock, what)) look = look with { EyeBrows = old.EyeBrows };
        if (look.Eyes != old.Eyes && Refuses(p, ModLooks.Color(look.Eyes.Value)?.Unlock, what)) look = look with { Eyes = old.Eyes };
        // A hairstyle can be named as another part of the body, and a place has a rule of its own.
        foreach (var (slot, item) in look.Parts.ToArray())
        {
            LookItemRef? was = old.Parts.TryGetValue(slot, out var had) ? had : null;
            if (was != item && Refuses(p, ModLooks.Style(item.Value)?.Unlock, what))
                look = was is { } back ? look.WithPart(slot, back) : look.WithoutPart(slot);
        }
        foreach (var (place, part) in look.Places.ToArray())
        {
            var was = old.Places.GetValueOrDefault(place);
            if (part.Equals(was)) continue;
            // As with BodyPlaces.Set, a part may be worn in a different place. Its own place still has a say.
            var home = BodyPlaceCatalog.PartByItem(part.Part.Value) is { } def ? BodyPlaceCatalog.ResolvePlace(def.Place) : null;
            if (Refuses(p, BodyPlaceCatalog.Place(place.Key)?.Unlock, what) ||
                home is not null && home != place.Key && Refuses(p, BodyPlaceCatalog.Place(home)?.Unlock, what))
                look = was is not null ? look.WithPlace(place, was) : look.WithoutPlace(place);
        }
        return look;
    }

    /// <summary>A barber draft's look: <paramref name="held"/> (the overlay Kiln holds, over <paramref name="heldGame"/>)
    /// without each field the barber picked anew in the game's bytes (as <see cref="Barber"/>: a new preset also drops the
    /// custom parts), then each field <paramref name="draft"/> sets: a preset other than the held one replaces the held
    /// looks and parts (the size stays, as in a profile), parts merge slot by slot, a size replaces the held one. All of it
    /// over <paramref name="finalGame"/>, the draft's game bytes.</summary>
    internal static CharacterLook BarberDraftLook(LookOverlayValue? held, CharacterLook heldGame, LookOverlayValue draft,
        CharacterLook finalGame)
    {
        var o = held?.Copy() ?? new LookOverlayValue();
        if (finalGame.Body != heldGame.Body) o.Body = null;
        if (finalGame.Preset != heldGame.Preset)
        {
            o.Preset = 0;
            o.Parts = null;
            o.Places = null;
        }
        if (finalGame.Voice != heldGame.Voice) o.Voice = 0;
        if (finalGame.Hair != heldGame.Hair) o.Hair = 0;
        if (finalGame.Beard != heldGame.Beard) o.Beard = 0;
        if (finalGame.HairColor != heldGame.HairColor) o.HairColor = 0;
        if (finalGame.BeardColor != heldGame.BeardColor) o.BeardColor = 0;
        if (finalGame.Skin != heldGame.Skin) o.Skin = 0;
        if (finalGame.EyeBrows != heldGame.EyeBrows) o.EyeBrows = 0;
        if (finalGame.Eyes != heldGame.Eyes) o.Eyes = 0;

        if (draft.Preset != 0 && draft.Preset != o.Preset)
        {
            o = new LookOverlayValue { Preset = draft.Preset, Shape = o.Shape, Regions = o.Regions };
        }
        if (draft.Body is { } body) o.Body = body;
        if (draft.Voice != 0) o.Voice = draft.Voice;
        if (draft.Hair != 0) o.Hair = draft.Hair;
        if (draft.Beard != 0) o.Beard = draft.Beard;
        if (draft.HairColor != 0) o.HairColor = draft.HairColor;
        if (draft.BeardColor != 0) o.BeardColor = draft.BeardColor;
        if (draft.Skin != 0) o.Skin = draft.Skin;
        if (draft.EyeBrows != 0) o.EyeBrows = draft.EyeBrows;
        if (draft.Eyes != 0) o.Eyes = draft.Eyes;
        if (draft.Parts is { Count: > 0 } parts)
        {
            o.Parts ??= new Dictionary<string, uint>(parts.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in parts)
                if (LookOverlayValue.TryParsePartKey(k, out var slot)) o.Parts[slot.ToString()] = v;
        }
        foreach (var (place, v) in draft.Places ?? [])
            (o.Places ??= new(StringComparer.Ordinal))[place] = v.Copy();
        if (draft.Shape is { } shape) o.Shape = shape.Copy();
        return o.Over(finalGame);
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
        return SetCore(entity, beard ? current with { Beard = style } : current with { Hair = style }, LookChangeSource.Mod);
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
        return SetCore(entity, current with { Shape = shape }, LookChangeSource.Mod);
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
        return SetCore(entity, item is { } i ? current.WithPart(part, i) : current.WithoutPart(part), LookChangeSource.Mod);
    }

    private static bool SetCore(EntityId entity, CharacterLook look, LookChangeSource source)
    {
        var key = CurrentKey(entity);
        var bytes = ReadSetup(entity);
        if (GameOf(bytes) is not { } game) return false;
        var overlay = OverlayOf(entity, key);
        var old = overlay is { } o ? o.Over(game) : game;

        if (RaiseChanging(entity, source, old, look, null) is { } ev)
        {
            if (ev.Canceled) return false;
            look = ev.Look;
        }
        if (!Write(entity, key, bytes!, game, look, old, out var effective)) return false;
        Changed(entity, source, old, effective);
        return true;
    }

    /// <summary>Splits and writes <paramref name="look"/>: the component, the overlay (carried for a player, the session's
    /// for another character) and the Kiln-drawn hair and beard. <paramref name="was"/>: the look that showed before the
    /// change (null: none did); <paramref name="effective"/>: the look as it now is.</summary>
    private static bool Write(EntityId entity, CharacterKey key, byte[] bytes, CharacterLook game, CharacterLook look,
        CharacterLook? was, out CharacterLook effective)
    {
        var (newGame, overlay) = Split(look, game);
        overlay.Regions = OverlayOf(entity, key)?.Regions is { Count: > 0 } hidden ? [.. hidden] : null;   // not in a look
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
                var changed = !overlay.SameAs(s.Overlay) || (s.Kept is not null && was != effective);
                s.Bytes = newBytes;
                s.Game = newGame;
                if (changed && !key.IsNone && key == s.Key) SaveLocked(s, key, stored, was, effective);
                s.Overlay = stored;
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
        var player = _host.Players.Contains(entity);
        lock (Gate)
        {
            if (!Others.TryGetValue(entity.Value, out var other)) other = new Other { Overlay = overlay, Player = player };
            other.Overlay = overlay;
            DrawLocked(entity, overlay.IsEmpty ? null : overlay, other);
            if (overlay.IsEmpty) Others.Remove(entity.Value);
            else Others[entity.Value] = other;
        }
        return true;
    }

    private static void DrawLocked(EntityId entity, Seen s) =>
        DrawLocked(entity, s.Overlay, s.Drawn, s.DrawnParts, ref s.DrawnShape);

    private static void DrawLocked(EntityId entity, LookOverlayValue? overlay, Other o) =>
        DrawLocked(entity, overlay, o.Drawn, o.DrawnParts, ref o.DrawnShape);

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

    internal static CharacterKey BarberKey(EntityId player) => _host.KeyOf(player);

    // The shape being drawn belongs to the look we hold, even while the live key is temporarily unreadable.
    internal static CharacterKey HeldBarberKey(EntityId player)
    {
        lock (Gate) if (SeenPlayers.TryGetValue(player.Value, out var seen) && !seen.Key.IsNone) return seen.Key;
        return BarberKey(player);
    }

    // A peer can keep its player number through a change of character. Bind the draft to the server's roster.
    internal static CharacterKey? BarberIdentity(EntityId player, IReadOnlyList<EntityId>? players = null)
    {
        if (!(players ?? _host.Players).Contains(player) || CharacterEditorRuntime.Host.IsDead(player)) return null;
        var key = BarberKey(player);
        return key.IsNone ? null : key;
    }

    /// <summary>Joins, barber changes and late carried overlays of the players in game (server tick).</summary>
    internal static void Pump(uint serverSession)
    {
        if (serverSession != 0) EnsureImportWatch();
        lock (Gate)
        {
            if (serverSession != _session)
            {
                if (_session != 0) CharacterEditorDraftNet.OnServerStopping();
                SeenPlayers.Clear();
                Others.Clear();
                Reload.Clear();
                Writing.Clear();
                DrawnPlaces.Clear();
                _session = serverSession;
                _host.ClearShapes();   // the shapes drawn for the last world's characters
                _host.ClearPlaces();   // and what they wore in mods' places
                _host.ClearPhysics();  // and the server-world collider/step rows for the last world
            }
        }
        if (serverSession == 0) return;
        var players = _host.Players;
        CharacterEditorDraftNet.Pump(players, static p => GameOf(_host.ReadSetup(p)));

        // mods' look content changed (a mod reloaded): what Kiln draws follows it
        var version = ModLooks.Version + BodyPlaceCatalog.Version;
        if (version != Volatile.Read(ref _drawnVersion))
        {
            lock (Gate)
            {
                _drawnVersion = version;
                foreach (var (id, seen) in SeenPlayers) DrawLocked(new EntityId(id), seen);
                foreach (var (id, other) in Others) DrawLocked(new EntityId(id), other.Overlay, other);
            }
        }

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
                    DrawPlacesLocked(new EntityId(id), null);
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
                    if (Others.Remove(id, out var went) && !went.DrawnShape.IsNormal)
                    {
                        var goneId = new EntityId(id);
                        _host.DrawShape(goneId, null);
                        _host.ApplyPhysics(goneId, null);
                    }
                    DrawPlacesLocked(new EntityId(id), null);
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
        var key = CurrentKey(p, pump: true);
        var bytes = PumpRead(p, out var failed);
        if (GameOf(bytes) is not { } game) return;
        Seen? s;
        lock (Gate)
        {
            SeenPlayers.TryGetValue(p.Value, out s);
            if (s is not null && failed)
            {
                // Kiln's write was refused (the host logged why): the game's bytes are the look, not a barber's change
                s.Bytes = bytes!;
                s.Game = game;
            }
        }

        if (s is null)
        {
            Join(p, key, bytes!, game);
            return;
        }
        // The saved layer first: a barber's change in the same tick is made over it, not over what Kiln held before.
        var before = s.Bytes;
        ReadSaved(p, key);
        // The key can be gone for a moment. Whose change it is shows when it is back: another player may have the entity now.
        if (key.IsNone && !s.Key.IsNone) return;
        // An arrival a handler edited wrote the component: `bytes` are from before that, and are no barber's change.
        if (!s.Bytes.AsSpan().SequenceEqual(before) || bytes.AsSpan().SequenceEqual(s.Bytes)) return;
        // A joined player's draft with the rest of the choice is on its way: both become one change (ApplyJoinedBarberDraft).
        if (!CharacterEditorDraftNet.Holds(p)) Barber(p, s, bytes!, game);
    }

    private static void Join(EntityId p, CharacterKey key, byte[] bytes, CharacterLook game)
    {
        var carried = key.IsNone ? null : _host.LoadOverlay(key);
        if (carried is { IsEmpty: true }) carried = null;
        Other? early;   // what a mod set before this first look at the player, with no key to save it under
        lock (Gate) Others.Remove(p.Value, out early);
        var overlay = early is { Player: true } ? SavedLooks.InitialLayer(early.Overlay, carried) : carried;
        if (!key.IsNone && !SavedLooks.Same(overlay, carried)) _host.SaveOverlay(key, overlay);
        var s = new Seen { Bytes = bytes, Game = game, Overlay = overlay, Key = key };
        lock (Gate)
        {
            if (early is not null)
            {
                early.Drawn.CopyTo(s.Drawn, 0);
                early.DrawnParts.CopyTo(s.DrawnParts, 0);
                s.DrawnShape = early.DrawnShape;
            }
            SeenPlayers[p.Value] = s;
            DrawLocked(p, s);
        }
        var look = overlay is { } o ? o.Over(game) : game;
        // A mod's content in the game's bytes (a Kiln client's creator and barber list mods' hairstyles and beards; older Kiln
        // kept a barber's pick there): its unlock rule first (a refused one becomes the base the bytes keep for it), then the
        // split (the overlay takes it, the bytes its base), so players without Kiln never get a mod's id.
        var wanted = JoinUnlocked(p, game, overlay, look);
        var write = wanted != look || HoldsModContent(game);
        if (RaiseChanging(p, LookChangeSource.Join, null, wanted, null) is { } ev)
        {
            // canceling a join keeps the look the character came with (a mod's content in it still moves to the overlay)
            if (ev.Canceled) wanted = look;
            else if (ev.Look != wanted)
            {
                wanted = ev.Look;
                write = true;
            }
        }
        if (write && Write(p, key, bytes, game, wanted, null, out var edited)) look = edited;
        Changed(p, LookChangeSource.Join, null, look);
    }

    /// <summary><paramref name="look"/> with each mod content the joining character's game bytes name (the carried overlay's
    /// fields are Kiln's: a mod or an earlier pick put them there) that its <see cref="LookUnlock"/> refuses the player
    /// replaced by the base the bytes keep for it.</summary>
    private static CharacterLook JoinUnlocked(EntityId p, CharacterLook game, LookOverlayValue? overlay, CharacterLook look)
    {
        if (!HoldsModContent(game)) return look;
        var (b, _) = Split(look, game);
        var o = overlay ?? new LookOverlayValue();
        const string what = "a joining character's look";
        if (o.Preset == 0 && Refuses(p, ModLooks.Preset(game.Preset.Value)?.Unlock, what)) look = look with { Preset = b.Preset };
        if (o.Hair == 0 && Refuses(p, ModLooks.Style(game.Hair.Value)?.Unlock, what)) look = look with { Hair = b.Hair };
        if (o.Beard == 0 && Refuses(p, ModLooks.Style(game.Beard.Value)?.Unlock, what)) look = look with { Beard = b.Beard };
        if (o.HairColor == 0 && Refuses(p, ModLooks.Color(game.HairColor.Value)?.Unlock, what)) look = look with { HairColor = b.HairColor };
        if (o.BeardColor == 0 && Refuses(p, ModLooks.Color(game.BeardColor.Value)?.Unlock, what)) look = look with { BeardColor = b.BeardColor };
        if (o.Skin == 0 && Refuses(p, ModLooks.Color(game.Skin.Value)?.Unlock, what)) look = look with { Skin = b.Skin };
        if (o.EyeBrows == 0 && Refuses(p, ModLooks.Color(game.EyeBrows.Value)?.Unlock, what)) look = look with { EyeBrows = b.EyeBrows };
        if (o.Eyes == 0 && Refuses(p, ModLooks.Color(game.Eyes.Value)?.Unlock, what)) look = look with { Eyes = b.Eyes };
        return look;
    }

    /// <summary>The player's carried overlay arrived (or changed) after the look: a Join change from the overlay Kiln held to
    /// the carried one. Cancel keeps showing the overlay it had, and the carried one stays saved for the next join; an edit is
    /// written. <paramref name="first"/>: the character has just become known, and what was set before is joined with it.</summary>
    private static void Arrived(EntityId p, Seen s, bool first)
    {
        // one that can't be read stays saved as it is, and the look Kiln holds goes on
        if (!_host.TryLoadOverlay(s.Key, out var carried) && !first) return;
        if (carried is { IsEmpty: true }) carried = null;
        var stored = first ? SavedLooks.InitialLayer(s.Overlay, carried) : carried;
        if (!SavedLooks.Same(stored, carried)) _host.SaveOverlay(s.Key, stored);
        lock (Gate) s.Kept = null;
        if (SavedLooks.Same(stored, s.Overlay)) return;
        var old = s.Overlay is { } o ? o.Over(s.Game) : s.Game;
        var look = stored is { } n ? n.Over(s.Game) : s.Game;
        // A handler can hide or show a region meanwhile: that goes into the layer that arrives, never over it.
        lock (Gate) s.Kept = stored?.Copy() ?? new();
        if (RaiseChanging(p, LookChangeSource.Join, old, look, null) is { } ev)
        {
            if (ev.Canceled)
            {
                if (carried is not null) return;
                // nothing is saved that could be offered again: the layer it had goes back
                lock (Gate) s.Kept = null;
                _host.SaveOverlay(s.Key, s.Overlay);
                return;
            }
            stored = s.Kept is { IsEmpty: false } kept ? kept : null;
            if (ev.Look != look)
            {
                lock (Gate) (s.Kept, s.Overlay) = (null, stored);   // the carried copy as it is now: the write saves what differs from it
                if (Write(p, s.Key, s.Bytes, s.Game, ev.Look, old, out var edited))
                {
                    Changed(p, LookChangeSource.Join, old, edited);
                    return;
                }
            }
        }
        lock (Gate)
        {
            (s.Kept, s.Overlay) = (null, stored);
            DrawLocked(p, s);
        }
        Changed(p, LookChangeSource.Join, old, look);
    }

    /// <summary><paramref name="layer"/> with the regions hidden and shown between <paramref name="before"/> and
    /// <paramref name="now"/>; itself when there are none.</summary>
    internal static LookOverlayValue? WithRegionEdits(LookOverlayValue? layer, List<string>? before, List<string>? now)
    {
        var (was, has) = (before ?? [], now ?? []);
        if (was.ToHashSet(StringComparer.Ordinal).SetEquals(has)) return layer;
        var next = layer?.Copy() ?? new LookOverlayValue();
        List<string> regions = [.. (next.Regions ?? []).Except(was.Except(has)).Union(has.Except(was))];
        next.Regions = regions.Count == 0 ? null : regions;
        return next.IsEmpty ? null : next;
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
                overlay.Places = null;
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
        // A mod's content the barber put in the game's bytes (Kiln clients list mods' hairstyles and beards): its unlock rule
        // first (a refused pick goes back to what the character had), then the split (the overlay takes it, the bytes its base).
        var (wanted, splitOver) = Unlocked(p, old, s.Game, look, game);
        var refused = wanted != look;
        var write = refused || HoldsModContent(game);
        // while handlers decide, Of and GameLook read the look before the change (s.Bytes and the overlay Kiln holds)
        if (RaiseChanging(p, LookChangeSource.Barber, old, wanted, s.Bytes) is { } ev)
        {
            if (ev.Canceled)
            {
                // the old bytes go back (the overlay never changed)
                if (WriteSetup(p, s.Bytes)) return;
                _host.Log(LogLevel.Warn, $"player {p.Value}: a canceled look change couldn't be undone");
                write = false;
            }
            else if (ev.Look != wanted)
            {
                wanted = ev.Look;
                write = true;
            }
        }
        if (write)
        {
            // s.Overlay stays the stored one, so the write saves whatever differs from it; a field put back is split over
            // the bytes it had (splitOver), so players without Kiln see what they saw before too
            lock (Gate)
            {
                s.Bytes = bytes;
                s.Game = game;
            }
            if (Write(p, s.Key, bytes, splitOver, wanted, old, out var edited))
            {
                Changed(p, LookChangeSource.Barber, old, edited);
                return;
            }
            if (refused) _host.Log(LogLevel.Warn, $"player {p.Value}: a refused barber pick couldn't be put back (the look can't be written)");
        }
        lock (Gate)
        {
            // a handler can hide or show a region meanwhile, which is no edit of the look
            overlay = WithRegionEdits(overlay, overlay?.Regions, s.Overlay?.Regions);
            var changed = overlay is null ? s.Overlay is not null : !overlay.SameAs(s.Overlay);
            if ((changed || s.Kept is not null) && !s.Key.IsNone) SaveLocked(s, s.Key, overlay, old, look);
            s.Bytes = bytes;
            s.Game = game;
            s.Overlay = overlay;
            DrawLocked(p, s);
        }
        Changed(p, LookChangeSource.Barber, old, look);
    }
    /// <summary>The game's bytes name a mod's content (a mod's preset, colour, hairstyle or beard) that belongs in the overlay.</summary>
    private static bool HoldsModContent(CharacterLook game) =>
        ModLooks.Preset(game.Preset.Value) is not null || ModLooks.Style(game.Hair.Value) is not null || ModLooks.Style(game.Beard.Value) is not null ||
        ModLooks.Color(game.HairColor.Value) is not null || ModLooks.Color(game.BeardColor.Value) is not null || ModLooks.Color(game.Skin.Value) is not null ||
        ModLooks.Color(game.EyeBrows.Value) is not null || ModLooks.Color(game.Eyes.Value) is not null;

    /// <summary><paramref name="look"/> with every newly picked mod content its <see cref="LookUnlock"/> refuses the player
    /// put back to <paramref name="old"/>'s (<paramref name="back"/>'s when given), and the game's look to split it over:
    /// <paramref name="game"/> with each field put back as it was in <paramref name="oldGame"/> (the bytes before the pick), so
    /// the bytes get their old value back too.</summary>
    private static (CharacterLook Look, CharacterLook SplitOver) Unlocked(EntityId p, CharacterLook old, CharacterLook oldGame,
        CharacterLook look, CharacterLook game, CharacterLook? back = null)
    {
        back ??= old;
        if (look.Preset != old.Preset && Refuses(ModLooks.Preset(look.Preset.Value)?.Unlock))
            (look, game) = (look with { Preset = back.Preset }, game with { Preset = oldGame.Preset });
        if (look.Hair != old.Hair && Refuses(ModLooks.Style(look.Hair.Value)?.Unlock))
            (look, game) = (look with { Hair = back.Hair }, game with { Hair = oldGame.Hair });
        if (look.Beard != old.Beard && Refuses(ModLooks.Style(look.Beard.Value)?.Unlock))
            (look, game) = (look with { Beard = back.Beard }, game with { Beard = oldGame.Beard });
        if (look.HairColor != old.HairColor && Refuses(ModLooks.Color(look.HairColor.Value)?.Unlock))
            (look, game) = (look with { HairColor = back.HairColor }, game with { HairColor = oldGame.HairColor });
        if (look.BeardColor != old.BeardColor && Refuses(ModLooks.Color(look.BeardColor.Value)?.Unlock))
            (look, game) = (look with { BeardColor = back.BeardColor }, game with { BeardColor = oldGame.BeardColor });
        if (look.Skin != old.Skin && Refuses(ModLooks.Color(look.Skin.Value)?.Unlock))
            (look, game) = (look with { Skin = back.Skin }, game with { Skin = oldGame.Skin });
        if (look.EyeBrows != old.EyeBrows && Refuses(ModLooks.Color(look.EyeBrows.Value)?.Unlock))
            (look, game) = (look with { EyeBrows = back.EyeBrows }, game with { EyeBrows = oldGame.EyeBrows });
        if (look.Eyes != old.Eyes && Refuses(ModLooks.Color(look.Eyes.Value)?.Unlock))
            (look, game) = (look with { Eyes = back.Eyes }, game with { Eyes = oldGame.Eyes });
        return (look, game);

        bool Refuses(LookUnlock? rule)
        {
            if (rule is null || rule.Allows(p)) return false;
            _host.Log(LogLevel.Info, $"player {p.Value}: a barber pick was put back ({rule.DisplayName})");
            return true;
        }
    }

    /// <summary>True (and logged) when <paramref name="rule"/> refuses the player <paramref name="what"/>.</summary>
    private static bool Refuses(EntityId p, LookUnlock? rule, string what)
    {
        if (rule is null || rule.Allows(p)) return false;
        _host.Log(LogLevel.Info, $"player {p.Value}: {what} had a mod's look the player may not pick; it gets its base ({rule.DisplayName})");
        return true;
    }
}
