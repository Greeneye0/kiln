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
using System.Text.Json;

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
    // Hosted editor drafts only. These internal properties never enter the
    // carried JSON. A later vanilla change clears the corresponding id.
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

    // Barber drafts only, never in the carried JSON: the player took one of the game's own presets where the character has a
    // mod's. It can be that one's base, and then the game's bytes say nothing of the choice.
    internal bool GamePreset { get; set; }

    // Only the receiving server sets this. A face may have left before the
    // draft arrived, as well as during the wait for the game's setup.
    internal bool MissingPreset { get; set; }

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

    // Leave data written by a newer editor intact. Unknown slots never become
    // drawable parts, and a deliberate preset replacement clears the old slots.
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; set; }

    // Keep the game values that went with the saved choices. A mod can update
    // its bases without the player picking anything. Neither snapshot travels.
    internal (CharacterLook Game, CharacterLook Worn)? Carried { get; set; }

    // A preset or a part, those in mods' places too: what IsEmpty counts as worn.
    internal bool HasPresetOrParts => Preset != 0 || Parts is { Count: > 0 } || Places is { Count: > 0 };

    // Kiln decides every staged hosted draft as a whole. The game's half shows only the
    // bases of the mod's content (a preset, a colour, a style) and is not another pick.
    internal bool OneDecision => !IsEmpty;

    internal bool IsEmpty => Extra is not { Count: > 0 } && Regions is not { Count: > 0 } && Body is null && !HasPresetOrParts && !GamePreset &&
                             Voice == 0 && Hair == 0 && Beard == 0 && HairColor == 0 && BeardColor == 0 && Skin == 0 && EyeBrows == 0 && Eyes == 0 &&
                             (Shape is null || (Shape.ToShape().IsNormal && !NormalShape));

    internal LookOverlayValue Copy()
    {
        var copy = (LookOverlayValue)MemberwiseClone();
        copy.Shape = Shape?.Copy();
        copy.Extra = Extra is null ? null : new(Extra, StringComparer.Ordinal);
        copy.Places = Places is { Count: > 0 } ? Places.ToDictionary(kv => kv.Key, kv => kv.Value.Copy(), StringComparer.Ordinal) : null;
        copy.Regions = Regions is { Count: > 0 } ? [.. Regions] : null;
        copy.Parts = Parts is { Count: > 0 } ? NamedParts(Parts) : null;
        return copy;
    }

    // A split can represent only the fields CharacterLook knows. Carry the rest
    // through a read-modify-write without interpreting them as item selections.
    internal void KeepUnknownFrom(LookOverlayValue? previous, bool keepSlots)
    {
        if (previous is null) return;
        Extra = previous.Extra;
        if (!keepSlots || previous.Parts is null) return;
        foreach (var (name, item) in previous.Parts)
            if (!TryParsePartKey(name, out _)) (Parts ??= new(StringComparer.OrdinalIgnoreCase))[name] = item;
    }

    internal bool SameAs(LookOverlayValue? o) =>
        o is null ? IsEmpty
        : Body == o.Body && Preset == o.Preset && Voice == o.Voice && Hair == o.Hair && Beard == o.Beard && HairColor == o.HairColor &&
          BeardColor == o.BeardColor && Skin == o.Skin && EyeBrows == o.EyeBrows && Eyes == o.Eyes && SameParts(Parts, o.Parts) &&
          ShapeOf() == o.ShapeOf() && SameExtra(o.Extra) && SamePlaces(Places, o.Places) &&
          (Regions ?? []).ToHashSet(StringComparer.Ordinal).SetEquals(o.Regions ?? []);

    private bool SameExtra(Dictionary<string, JsonElement>? other)
    {
        if (ReferenceEquals(Extra, other)) return true;
        if (Extra is not { Count: > 0 }) return other is not { Count: > 0 };
        return other?.Count == Extra.Count &&
            Extra.All(kv => other.TryGetValue(kv.Key, out var value) && JsonElement.DeepEquals(kv.Value, value));
    }

    /// <summary>The items in the body slots this Kiln knows.</summary>
    internal IEnumerable<uint> KnownPartItems() =>
        (Parts ?? []).Where(kv => TryParsePartKey(kv.Key, out _)).Select(kv => kv.Value);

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
            Carried = Carried,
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

    private static Dictionary<string, uint> NamedParts(Dictionary<string, uint> parts)
    {
        var names = new Dictionary<string, uint>(parts.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, item) in parts)
            names[TryParsePartKey(name, out var slot) ? slot.ToString() : name] = item;
        return names;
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
        var mapA = NamedParts(a!);
        var mapB = NamedParts(b!);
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
    /// <summary>The live server session for accesses before the service tick. Tests can supply it via Pump alone.</summary>
    uint? ServerSession => null;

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

    /// <summary>The carried character and this connection's stamp, from the same player snapshot.</summary>
    (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity);

    /// <summary>The character's carried overlay, or null.</summary>
    LookOverlayValue? LoadOverlay(CharacterKey character);

    /// <summary>An import can clear the layer. A read failure is not a clear.</summary>
    bool TryLoadOverlay(CharacterKey character, out LookOverlayValue? overlay)
    {
        overlay = LoadOverlay(character);
        return true;
    }

    /// <summary>One is saved and was read, and there is no look in it (another Kiln's format, an edited file): it loads as
    /// none, stays saved as it is, and is kept beside the next one that is saved.</summary>
    bool Unreadable(CharacterKey character) => false;

    /// <summary>Stores the character's carried overlay (null: removes it). One that <see cref="Unreadable"/> is kept beside
    /// it first.</summary>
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

    public uint? ServerSession => Client.Available ? Client.ServerWorldSession : 1u;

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

    public (CharacterKey Key, ulong Visit) IdentityOf(EntityId entity)
    {
        try
        {
            if (entity.IsNone || !Kiln.Players.Available || Kiln.Players.Find(entity) is not { InGame: true } player) return default;
            var key = CharacterStore.KeyOf(player);
            // Not known yet, so a look set now waits for the saved one (SavedLooks.InitialLayer): while the world's saved
            // data isn't read (a hosted world before its load, a busy folder), finding none would count as none saved; and
            // before the character's id came, the key is their account's, whose record all their characters would share. Also
            // with server characters by account: that first key can name the account by its Steam id, another record.
            if (!key.IsNone && (!SavesRuntime.WorldDataReady ||
                key.IsAccountOnly && PlayerCharacters.Status is { Resolved: true, Records: true }))
                key = CharacterKey.None;
            return (key, ((PlayerRef)player).Entity.Serial);
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException) { return default; }
    }

    public LookOverlayValue? LoadOverlay(CharacterKey character) => TryLoadOverlay(character, out var value) ? value : null;

    public bool TryLoadOverlay(CharacterKey character, out LookOverlayValue? overlay)
    {
        var read = As(() =>
        {
            SavedLooks.TryRead(character, out var v);   // one that holds no look reads as none (Unreadable)
            return (Ok: true, Value: v);
        });
        overlay = read.Value;
        return read.Ok;
    }

    public bool Unreadable(CharacterKey character) => As(() => !SavedLooks.TryRead(character, out _));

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
    // One decision per hosted draft. Game identifies the update from the editor.
    // Accepted is the allowed game input if our write fails. Without it Seen.Game
    // already owns the result (cancellation, replacement or successful write).
    // Only a refusal before submission leaves the overlay itself pending.
    // Target is the game setup the handler chose. A delayed first step can
    // satisfy that edit even when the original tracked write failed.
    private sealed record DraftUpdate(long Opening, CharacterLook Game, CharacterLook? Accepted = null,
        CharacterLook? Pending = null, CharacterLook? Target = null)
    {
        // A write can also replace the base under a style that stays worn. Input
        // is the setup it read, so a chosen setup still matches once it lands.
        internal DraftUpdate EditSlots(CharacterLook before, CharacterLook after, CharacterLook game, CharacterLook? input = null) =>
            new(Opening, Game, Seen.ApplyEdits(Accepted!, before, after, game),
                Target: Target is null ? null : Seen.ApplyEdits(Seen.ApplyEdits(Target, input ?? game, game, game), before, after, game));

        // A write also holds the base under each style or colour its look keeps worn,
        // changed or not. Once that setup lands, the game's late update must not bring
        // back the draft's own field there, even if a later edit takes the style off.
        internal DraftUpdate Holding(CharacterLook look, CharacterLook setup) =>
            new(Opening, Game, Seen.ApplyEdits(Accepted!, setup, look, setup),
                Target: Target is null ? null : Seen.ApplyEdits(Target, setup, look, setup));

        // A successful server write or a matching first step does not mean the
        // game consumed Apply. Keep recognizing retries even if the result matched
        // at the time. A later server selection must survive them too.
        internal DraftUpdate Completed() => new(Opening, Game);
    }

    // ChangeCustomizationApply writes these four fields together before checking
    // knowledge for styles and colours. Those seven fields can remain unchanged
    // until a later step or permanently (docs/re/character-editor-creator.md §6).
    private static CharacterLook FirstDraftStep(CharacterLook before, CharacterLook draft) =>
        before with
        {
            Body = draft.Body, Voice = draft.Voice, Preset = draft.Preset, NewProportions = draft.NewProportions,
        };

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
        public ulong Visit;
        public bool ReplacedBy((CharacterKey Key, ulong Visit) player) =>
            (!Key.IsNone && Key != player.Key) || (Visit != 0 && Visit != player.Visit);
        // An undo or normalization can fail immediately or in the next sim step. The
        // raw ids stay visible in GameLook, but only the overlay can supply a mod pick.
        public (CharacterLook Raw, CharacterLook Restore)? Correction;
        public DraftUpdate? LateDraft;

        // The game applies its first step over the actual styles, even if a
        // failed correction left a refused one there. Match against those bytes
        // but compose the accepted step over Game, which has the allowed styles.
        public bool MatchesDraft(CharacterLook game, CharacterLook draft, out bool firstStep)
        {
            firstStep = game == FirstDraftStep(CharacterLook.DecodeComponent(Bytes), draft);
            return firstStep || game == draft;
        }

        // A later choice of another field must neither grant the discarded id nor
        // lose the parts of the accepted preset. Respect each changed field.
        public CharacterLook Accepted(CharacterLook game) =>
            Correction is { } c ? ApplyEdits(c.Restore, c.Raw, game, game) : game;

        // Compare the visible choices, but take changed fields from their
        // game setup. A mod style and its vanilla base can look different
        // to Kiln even when switching between them needs no component write.
        public static CharacterLook ApplyEdits(CharacterLook basis, CharacterLook before, CharacterLook after, CharacterLook game)
        {
            if (after == before) return basis;
            return game with
            {
                Body = after.Body == before.Body ? basis.Body : game.Body,
                Voice = after.Voice == before.Voice ? basis.Voice : game.Voice,
                NewProportions = after.NewProportions == before.NewProportions ? basis.NewProportions : game.NewProportions,
                Preset = after.Preset == before.Preset ? basis.Preset : game.Preset,
                Hair = after.Hair == before.Hair ? basis.Hair : game.Hair,
                Beard = after.Beard == before.Beard ? basis.Beard : game.Beard,
                HairColor = after.HairColor == before.HairColor ? basis.HairColor : game.HairColor,
                BeardColor = after.BeardColor == before.BeardColor ? basis.BeardColor : game.BeardColor,
                Skin = after.Skin == before.Skin ? basis.Skin : game.Skin,
                EyeBrows = after.EyeBrows == before.EyeBrows ? basis.EyeBrows : game.EyeBrows,
                Eyes = after.Eyes == before.Eyes ? basis.Eyes : game.Eyes,
            };
        }

        public readonly VisualOverride?[] Drawn = new VisualOverride?[DrawnSlots.Length];
        public BodyShape DrawnShape = BodyShape.Normal;
        public readonly LookPartDraw[] DrawnParts = new LookPartDraw[VisualsNative.BodyPartSlotCount];
    }

    /// <summary>A character that is not a player (a villager): its session overlay and what Kiln draws for it.</summary>
    private sealed class Other
    {
        public required LookOverlayValue Overlay;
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
        public required CharacterLookChangingEvent Event;
        public byte[]? Before;
    }

    private static readonly object Gate = new();
    private static IAppearanceHost _host = LiveAppearanceHost.Instance;
    private static readonly Dictionary<uint, Seen> SeenPlayers = new();
    private static readonly Dictionary<uint, Other> Others = new();
    // Null requests a fresh read. Only the visit that encountered a bad value
    // should skip repeated automatic reads, including a failure before Join.
    private static readonly Dictionary<CharacterKey, (EntityId Player, ulong Visit)?> Reload = new();
    // An unlock predicate or a look event can itself read this character.
    private static readonly HashSet<uint> Observing = [];
    // Writes submit immediately. When they overlap, the input to a later write
    // can itself be provisional. Keep its predecessor until we know which setup
    // landed. Only that setup's edits can settle a pending barber decision.
    private sealed class SetupWrite(byte[] before, byte[] bytes, Task<bool> done, SetupWrite? previous)
    {
        internal readonly byte[] Before = before;
        internal readonly byte[] Bytes = bytes;
        internal readonly Task<bool> Done = done;
        internal SetupWrite? Previous = previous;
        internal DraftUpdate? EditedDraft = previous?.EditedDraft;
        internal bool Succeeded => Done.IsCompletedSuccessfully && Done.Result;

        // The draft as this write leaves it when it lands. A write from before the
        // draft, or the decision's own, has no edit of it. Then nothing changed yet.
        internal DraftUpdate DraftFrom(DraftUpdate draft) =>
            EditedDraft is { } edited && ReferenceEquals(edited.Game, draft.Game) ? edited : draft;

        internal (SetupWrite Write, bool Pending) Latest()
        {
            var write = this;
            while (write.Done.IsCompleted)
            {
                if (write.Succeeded || write.Previous is not { } prior) return (write, false);
                write = prior;
            }
            return (write, true);
        }
    }
    private static readonly Dictionary<uint, SetupWrite> Writing = new();

    /// <summary>Tests: the setup writes kept.</summary>
    internal static int WritingCount
    {
        get { lock (Gate) return Writing.Count; }
    }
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
            Observing.Clear();
            Writing.Clear();
            Deciding.Clear();
            DrawnPlaces.Clear();
            _session = 0;
            _importedSub?.Dispose();
            _importedSub = null;
        }
    }

    /// <summary>Re-read a client's carried layer on the next appearance access or player pump.</summary>
    internal static void OnImported(CharacterKey character)
    {
        lock (Gate) Reload[character] = null;
    }

    /// <summary>A server character profile's body shape (char-1b-body, ProfileLooks): saved into the character's carried
    /// overlay as the upload commits. A player already in game gets it as a carried overlay change (Source Join, as
    /// imported carried data), so the look events see it.</summary>
    internal static void SaveCarriedShape(CharacterKey character, BodyShape shape)
    {
        if (character.IsNone) return;
        var overlay = ReadProfileLayer(character) ?? new LookOverlayValue();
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
        // CharacterSync has already replaced the store. Even the first mod handling that event
        // must read the new layer before making a partial edit.
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;
        try { _importedSub = Events.OnBeforeMods<CharacterImportedEvent>(e => OnImported(e.Character)); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { _importedSub = Disposable.Empty; }
        finally { ModContext.CurrentMod = outer; }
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
            if (Deciding.TryGetValue(entity.Value, out var d) && d.Before is { } before) return (byte[])before.Clone();
            if (Writing.GetValueOrDefault(entity.Value)?.Latest() is { Pending: true, Write: var w } &&
                (_host.ServerSession is not { } session || session == _session) &&
                (SeenPlayers.TryGetValue(entity.Value, out var s)
                    ? !s.ReplacedBy(_host.IdentityOf(entity))
                    : _host.IdentityOf(entity) == default && !_host.Players.Contains(entity)))
                return (byte[])w.Bytes.Clone();
        }
        return _host.ReadSetup(entity);
    }

    /// <summary>The component and, when the last write failed, the bytes it tried to replace.</summary>
    private static byte[]? PumpRead(EntityId entity, out byte[]? failedInput)
    {
        failedInput = null;
        lock (Gate)
        {
            if (Writing.TryGetValue(entity.Value, out var last))
            {
                var (w, pending) = last.Latest();
                SeenPlayers.TryGetValue(entity.Value, out var seen);
                if (w != last)
                {
                    Writing[entity.Value] = w;
                    if (seen is not null)
                    {
                        seen.Bytes = w.Bytes;
                        seen.Game = CharacterLook.DecodeComponent(w.Bytes);
                    }
                }
                if (pending) return (byte[])w.Bytes.Clone();
                Writing.Remove(entity.Value);
                if (!w.Succeeded) failedInput = w.Before;
                if (seen is not null && w.Succeeded)
                {
                    seen.Correction = null;
                    // A slot edit can write only the preset or style base
                    // over old fields. Only the chosen setup settles Apply.
                    if (seen.LateDraft is { Accepted: not null, Pending: null } draft)
                    {
                        draft = w.DraftFrom(draft);
                        seen.LateDraft = draft.Target == seen.Game ? draft.Completed() : draft;
                    }
                }
            }
        }
        return _host.ReadSetup(entity);
    }

    /// <summary>The submission for this component write, or null on immediate refusal.</summary>
    private static SetupWrite? WriteSetup(EntityId entity, byte[] before, byte[] bytes)
    {
        if (_host.WriteSetup(entity, bytes) is not { } done) return null;
        lock (Gate)
        {
            // Only observed players run PumpRead and compare against barber
            // changes. Session-only entities keep just their latest write.
            var previous = SeenPlayers.ContainsKey(entity.Value) ? Writing.GetValueOrDefault(entity.Value) : null;
            // Even with edits every tick, retain history only back to the last success.
            for (var w = previous; w is not null; w = w.Previous)
                if (w.Succeeded) { w.Previous = null; break; }
            var submitted = new SetupWrite(before, (byte[])bytes.Clone(), done, previous);
            Writing[entity.Value] = submitted;
            // Only a player's pump consumes completed writes. A villager needs the pending bytes
            // just until the write lands. A later write or another world may already own this id.
            if (!SeenPlayers.ContainsKey(entity.Value) && _host.IdentityOf(entity) == default && !_host.Players.Contains(entity))
            {
                if (done.IsCompleted) Writing.Remove(entity.Value);
                else _ = done.ContinueWith(_ =>
                {
                    lock (Gate)
                        if (Writing.GetValueOrDefault(entity.Value) == submitted && !SeenPlayers.ContainsKey(entity.Value))
                            Writing.Remove(entity.Value);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            return submitted;
        }
    }

    // ---- reading ----

    /// <summary>The game's look: a 44-byte component with a preset (an all-zero one is not set up yet).</summary>
    private static CharacterLook? GameOf(byte[]? bytes) =>
        bytes is { Length: CharacterLook.ComponentSize } && bytes.AsSpan().IndexOfAnyExcept((byte)0) >= 0
            ? CharacterLook.DecodeComponent(bytes) : null;

    private static LookOverlayValue? OverlayOf(EntityId entity, CharacterKey key, ref CharacterLook game)
    {
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s))
            {
                // Kiln's write in flight holds no refused field, even where a mod chose the same value.
                if (Writing.GetValueOrDefault(entity.Value)?.Latest() is not { Pending: true }) game = s.Accepted(game);
                return s.Overlay;
            }
            if (Others.TryGetValue(entity.Value, out var o)) return o.Overlay;
        }
        return key.IsNone ? null : _host.LoadOverlay(key);
    }

    /// <summary>The layer as <see cref="OverlayOf(EntityId, CharacterKey, ref CharacterLook)"/> reads it, for what is no
    /// field of a look.</summary>
    private static LookOverlayValue? OverlayOf(EntityId entity, CharacterKey key)
    {
        var unused = new CharacterLook();
        return OverlayOf(entity, key, ref unused);
    }

    /// <summary>A copy of the regions code hid on the character (null: none).</summary>
    private static List<string>? RegionsOf(EntityId entity, CharacterKey key) =>
        OverlayOf(entity, key)?.Regions is { Count: > 0 } hidden ? [.. hidden] : null;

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
        if (Pending(entity)?.Old is { } old) return old;
        if (GameOf(ReadCurrent(entity, out var key)) is not { } game) return null;
        return OverlayOf(entity, key, ref game) is { } o ? o.Over(game) : game;
    }

    /// <summary>Any thread: the shape Kiln holds for a player it saw (the game's size without one).</summary>
    internal static BodyShape HeldShape(EntityId player)
    {
        lock (Gate) return SeenPlayers.TryGetValue(player.Value, out var s) && s.Overlay is { } o ? o.ShapeOf() : BodyShape.Normal;
    }

    /// <summary>Any thread: the mod preset Kiln holds for a player it saw (0: none).</summary>
    internal static uint HeldPreset(EntityId player)
    {
        lock (Gate) return SeenPlayers.TryGetValue(player.Value, out var s) && s.Overlay is { } o ? o.Preset : 0;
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
        var g = look with { Shape = BodyShape.Normal, ShapeNamed = false, Carried = null };
        if (look.Body is not (BodyType.Female or BodyType.Male))
        {
            o.Body = (byte)look.Body;
            g = g with { Body = current.Body };
        }
        if (!CharacterCatalog.IsGamePreset(look.Preset))
        {
            o.Preset = look.Preset.Value;
            var b = ModLooks.Preset(look.Preset.Value)?.Base ?? CharacterPresetRef.None;
            // A removed preset in the layer may mask a different mod preset in the raw
            // setup. In that case the fallback itself needs splitting.
            if (!CharacterCatalog.IsGamePreset(b) && ModLooks.Preset(current.Preset.Value) is { } raw) b = raw.Base;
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
        if (look.Places.Count > 0) o.Places = SavedPlaces(look.Places);
        g = g.WithoutPlaces();
        if (look.Carried is { } saved)
        {
            // Recompute only the fields the player changed. WithPreset and an
            // explicit barber preset both start afresh, even for the same id.
            g = Seen.ApplyEdits(saved.Game, saved.Worn, look, g);
            o.Carried = (g, look with { Carried = null });
        }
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

    private static Dictionary<string, LookPlaceValue> SavedPlaces(IReadOnlyDictionary<BodyPlaceRef, PlacedPart> places) =>
        places.ToDictionary(kv => kv.Key.Key, kv => new LookPlaceValue { Part = kv.Value.Part.Value, Colors = PlaceColors.Saved(kv.Value.Colors) },
            StringComparer.Ordinal);

    // ---- drawing the overlay ----

    /// <summary>What Kiln draws in <paramref name="slot"/> for an overlay: a mod's hairstyle or beard (with its mod colour),
    /// a mod's hair or beard colour alone, or a mod's skin, eyebrow or eye colour. Null: nothing (the game's bytes show). A style
    /// whose mod is gone (<see cref="StandInItems"/>) is not drawn: the character's own from the game shows.</summary>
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
            if (item != 0 && !StandInItems.Has(item))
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
    /// regions code hides, and those the parts in the game's 15 slots hide (a placed part's own are in its definition). Nothing of
    /// an item this world only has a stand-in for.</summary>
    internal static PlacedDraw? PlacedDrawOf(LookOverlayValue? o)
    {
        if (o is null) return null;
        var rows = new List<PlacedRow>();
        foreach (var (place, v) in (o.Places ?? []).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            if (BodyPlaceCatalog.Place(place) is not null && BodyPlaceCatalog.PartByItem(v.Part) is not null && !StandInItems.Has(v.Part))
                rows.Add(PlaceColors.Row(BodyPlaceCatalog.NumberOf(place), v.Part, v.Colors));
        var names = new List<string>(o.Regions ?? []);
        foreach (var item in o.KnownPartItems().Append(o.Hair).Append(o.Beard))
            if (item != 0 && !StandInItems.Has(item) && BodyPlaceCatalog.PartByItem(item) is null) names.AddRange(BodyPlaceCatalog.RegionsOfItem(item).Regions);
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
        if (GameOf(ReadCurrent(entity, out var key)) is null) return false;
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
                if (!s.Key.IsNone) SaveLocked(s, s.Key, stored);   // not one that only a handler sees yet: its look isn't read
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
        lock (Gate)
        {
            if (!Others.TryGetValue(entity.Value, out var other)) other = new Other { Overlay = overlay };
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
        if (GameOf(ReadCurrent(entity, out var key)) is null || OverlayOf(entity, key) is not { } o) return [];
        var list = new List<HiddenRegion>((o.Regions ?? []).Select(r => new HiddenRegion(new BodyRegionRef(r), "code")));
        var worn = (o.Places?.Values.Select(v => v.Part) ?? []).Concat(o.KnownPartItems()).Append(o.Hair).Append(o.Beard);
        foreach (var item in worn.Where(i => i != 0 && !StandInItems.Has(i)))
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
    /// the draft doesn't name. Null while the setup or carried layer cannot be read. False once refused.</summary>
    internal static bool? ApplyBarberDraft(EntityId entity, LookOverlayValue draft, CharacterLook finalGame, bool retry = true, long? opening = null)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(finalGame);
        const string api = "CharacterEditor.SetDraft";
        VisualsRuntime.RequireServerTick(api);
        return entity.IsNone ? false : DecideAndWrite(entity, finalGame, LookChangeSource.Barber, draft, retry, opening ?? CharacterEditorRuntime.BarberOpening);
    }

    /// <summary>The same for a player that joined this server (CharacterEditorDraftNet). <paramref name="finalGame"/> is what the
    /// game put in the character, <paramref name="draft"/> a client's word: each mod content newly in it has its unlock rule
    /// asked, as a pick at the barber.</summary>
    internal static bool? ApplyJoinedBarberDraft(EntityId entity, LookOverlayValue draft, CharacterLook finalGame, long opening) =>
        entity.IsNone ? false : DecideAndWrite(entity, finalGame, LookChangeSource.Barber, draft, retry: true, opening, joined: true);

    private static long OpeningOf(EntityId p) => CharacterEditorDraftNet.OpeningOf(p) ?? CharacterEditorRuntime.BarberOpening;

    /// <summary><paramref name="look"/> with each mod content that isn't in <paramref name="old"/> and that its rule refuses the
    /// player as it was in <paramref name="old"/>. What the look's own preset names comes with the preset, whose rule has been
    /// asked before.</summary>
    private static CharacterLook UnlockedLayer(EntityId p, CharacterLook old, CharacterLook look, uint picked)
    {
        const string what = "a barber draft";
        // Only this draft's approved pick supplies its own locked content.
        // A previously worn face can predate both these parts and this rule.
        var preset = picked != 0 && picked == look.Preset.Value ? ModLooks.Preset(picked) : null;
        var given = preset?.Look;
        if (look.Hair != old.Hair && look.Hair != given?.Hair && Refuses(p, ModLooks.Style(look.Hair.Value)?.Unlock, what)) look = look with { Hair = old.Hair };
        if (look.Beard != old.Beard && look.Beard != given?.Beard && Refuses(p, ModLooks.Style(look.Beard.Value)?.Unlock, what)) look = look with { Beard = old.Beard };
        if (look.HairColor != old.HairColor && look.HairColor != given?.HairColor && Refuses(p, ModLooks.Color(look.HairColor.Value)?.Unlock, what)) look = look with { HairColor = old.HairColor };
        if (look.BeardColor != old.BeardColor && look.BeardColor != given?.BeardColor && Refuses(p, ModLooks.Color(look.BeardColor.Value)?.Unlock, what)) look = look with { BeardColor = old.BeardColor };
        if (look.Skin != old.Skin && look.Skin != given?.Skin && Refuses(p, ModLooks.Color(look.Skin.Value)?.Unlock, what)) look = look with { Skin = old.Skin };
        if (look.EyeBrows != old.EyeBrows && look.EyeBrows != given?.EyeBrows && Refuses(p, ModLooks.Color(look.EyeBrows.Value)?.Unlock, what)) look = look with { EyeBrows = old.EyeBrows };
        if (look.Eyes != old.Eyes && look.Eyes != given?.Eyes && Refuses(p, ModLooks.Color(look.Eyes.Value)?.Unlock, what)) look = look with { Eyes = old.Eyes };
        // A hairstyle can be named as another part of the body, and a place has a rule of its own.
        foreach (var (slot, item) in look.Parts.ToArray())
        {
            LookItemRef? was = old.Parts.TryGetValue(slot, out var had) ? had : null;
            if (was != item && !(preset is not null && preset.Parts.TryGetValue(slot, out var own) && own == item) && Refuses(p, ModLooks.Style(item.Value)?.Unlock, what))
                look = was is { } back ? look.WithPart(slot, back) : look.WithoutPart(slot);
        }
        var givenPlaces = preset is null ? BodyPlaces.Nothing : CharacterLook.PresetPlaces(look.Preset);
        foreach (var (place, part) in look.Places.ToArray())
        {
            var was = old.Places.GetValueOrDefault(place);
            if (part.Equals(was) || part.Equals(givenPlaces.GetValueOrDefault(place))) continue;
            // As with BodyPlaces.Set, a part may be worn in a different place. Its own place still has a say.
            var home = BodyPlaceCatalog.PartByItem(part.Part.Value) is { } def ? BodyPlaceCatalog.ResolvePlace(def.Place) : null;
            if (Refuses(p, BodyPlaceCatalog.Place(place.Key)?.Unlock, what) ||
                home is not null && home != place.Key && Refuses(p, BodyPlaceCatalog.Place(home)?.Unlock, what))
                look = was is not null ? look.WithPlace(place, was) : look.WithoutPlace(place);
        }
        return look;
    }

    /// <summary>The draft without its preset, and without what is that preset's own: a refused face leaves no head behind.</summary>
    private static LookOverlayValue WithoutPreset(LookOverlayValue draft)
    {
        var own = new CharacterLook().WithPreset(new(draft.Preset));
        var left = draft.Copy();
        left.Preset = 0;
        if (left.Hair == own.Hair.Value) left.Hair = 0;
        if (left.Beard == own.Beard.Value) left.Beard = 0;
        if (left.HairColor == own.HairColor.Value) left.HairColor = 0;
        if (left.BeardColor == own.BeardColor.Value) left.BeardColor = 0;
        if (left.Skin == own.Skin.Value) left.Skin = 0;
        if (left.EyeBrows == own.EyeBrows.Value) left.EyeBrows = 0;
        if (left.Eyes == own.Eyes.Value) left.Eyes = 0;
        foreach (var (key, item) in draft.Parts ?? [])
            if (LookOverlayValue.TryParsePartKey(key, out var slot) && own.Parts.TryGetValue(slot, out var part) && part.Value == item)
                left.Parts!.Remove(key);
        foreach (var (place, value) in draft.Places ?? [])
            if (own.Places.TryGetValue(new(place), out var part) && part.Part.Value == value.Part) left.Places!.Remove(place);
        return left;
    }

    /// <summary>A barber draft's look: <paramref name="held"/> (the overlay Kiln holds, over <paramref name="heldGame"/>)
    /// without each field the barber picked anew in the game's bytes (as <see cref="Barber"/>: a new preset also drops the
    /// custom parts), then each field <paramref name="draft"/> sets: even the same preset replaces the held
    /// looks and parts (the size stays, as in a profile; a draft from WithPreset carries the preset's own parts), parts
    /// merge slot by slot, a size replaces the held one. All of it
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

        // The editor starts from game bytes alone. A staged preset is an explicit pick even when its id
        // hasn't changed. In particular, an omitted slot must go back to the base instead of being merged.
        if (draft.Preset != 0 || draft.GamePreset)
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
    internal static bool WearStyle(EntityId entity, uint item, bool beard) =>
        WearPart(entity, beard ? BodyPartSlot.Beard : BodyPartSlot.Hair, new LookItemRef(item), "Barber.Wear");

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
        return SetCore(entity, item is { } i ? current.WithPart(part, i) : current.WithoutPart(part), LookChangeSource.Mod, slotEdit: true);
    }

    private static bool SetCore(EntityId entity, CharacterLook look, LookChangeSource source, bool slotEdit = false) =>
        DecideAndWrite(entity, look, source, draft: null, retry: true, slotEdit: slotEdit) == true;

    private static bool? DecideAndWrite(EntityId entity, CharacterLook look, LookChangeSource source, LookOverlayValue? draft, bool retry,
        long opening = 0, bool slotEdit = false, bool joined = false)
    {
        var bytes = ReadCurrent(entity, out var key, drafting: draft is not null, retry: retry);
        if (GameOf(bytes) is not { } game) return null;
        var presetLeft = false;
        if (joined && draft is not null)
        {
            // Content can leave after receipt while this draft waits for the component or an earlier write. A preset
            // that left must not clear every worn style and part first, nor leave what it hid behind.
            var known = CharacterEditorDraftNet.Known(draft, out _);
            presetLeft = draft.MissingPreset || draft.Preset != 0 && known.Preset == 0;
            if (presetLeft && known.Parts is { } parts)
                foreach (var hidden in parts.Where(static p => p.Value == 0).Select(static p => p.Key).ToArray()) parts.Remove(hidden);
            draft = known;
            if (draft.IsEmpty && !presetLeft) return false;
        }
        var component = game;
        var overlay = OverlayOf(entity, key, ref game);
        Seen? held = null;
        if (draft is not null)
            lock (Gate) SeenPlayers.TryGetValue(entity.Value, out held);
        var before = held?.Game ?? game;
        var old = overlay?.Over(before) ?? before;
        var submitted = look;
        var accepted = submitted;
        var awaitingGame = false;
        var mayRepeat = false;
        CharacterLook? incoming = null;
        if (draft is not null)
        {
            // The vanilla half may already be in the component. Decide the complete draft
            // against the last accepted look and restore that look if the handler cancels.
            if (held is not null) held.LateDraft = null;
            var whole = draft.OneDecision;
            var draftGame = draft.Preset != 0 ? submitted : held?.Accepted(submitted) ?? submitted;
            // SetDraft split a copied game tile into the overlay to keep the
            // live setup vanilla. Decide that tile as game input, while still
            // matching delayed updates against the actual submitted bytes.
            if (draft.BarberHair || draft.BarberBeard)
            {
                draft = draft.Copy();
                if (draft.BarberHair && ModLooks.Style(draft.Hair) is not null)
                {
                    draftGame = draftGame with { Hair = new(draft.Hair) };
                    draft.Hair = 0;
                }
                if (draft.BarberBeard && ModLooks.Style(draft.Beard) is not null)
                {
                    draftGame = draftGame with { Beard = new(draft.Beard) };
                    draft.Beard = 0;
                }
            }
            accepted = draftGame;
            // A game tile picked after SetDraft can put a mod hairstyle in
            // the bytes. Check that choice before applying the mod's own layer.
            if (HoldsModContent(draftGame))
            {
                lock (Gate) if (!Observing.Add(entity.Value)) return null;
                try
                {
                    var (allowed, splitOver) = Unlocked(entity, old, before, draftGame, draftGame);
                    draftGame = allowed;
                    accepted = Split(allowed, splitOver).Game;
                }
                finally { lock (Gate) Observing.Remove(entity.Value); }
            }
            if (presetLeft) draftGame = draftGame with { Preset = before.Preset };  // as a refused one
            // An explicit preset clears every held style and part. Decide it before that destructive merge,
            // so refusing it still leaves the player's other choices and the draft's independent fields.
            if (joined && draft.Preset != 0)
            {
                lock (Gate) if (!Observing.Add(entity.Value)) return null;
                try
                {
                    if (Refuses(entity, ModLooks.Preset(draft.Preset)?.Unlock, "a barber draft"))
                    {
                        draft = WithoutPreset(draft);
                        draftGame = draftGame with { Preset = before.Preset };
                    }
                }
                finally { lock (Gate) Observing.Remove(entity.Value); }
            }
            look = BarberDraftLook(overlay, before, draft, draftGame);
            if (joined)
            {
                // A rule can read this character. It sees the look before the draft.
                lock (Gate) if (!Observing.Add(entity.Value)) return null;
                try { look = UnlockedLayer(entity, old, look, draft.Preset); }
                finally { lock (Gate) Observing.Remove(entity.Value); }
            }
            // Compare the actual component before an old undo or a handler can change
            // the effective base. A preset can share that base and still change a colour.
            // A write in flight can hold the same setup already. The game still sends its own.
            awaitingGame = whole ? submitted != component || submitted != GameOf(_host.ReadSetup(entity)) :
                submitted.Preset != game.Preset;
            if (whole && held is not null && held.MatchesDraft(component, submitted, out var firstStep))
            {
                // When all seven styles already match, the first step looks
                // complete. The game can still repeat it while awaiting knowledge.
                mayRepeat = firstStep && !awaitingGame && component != before;
                if (!awaitingGame) incoming = accepted;
                else if (component != before) incoming = FirstDraftStep(before, accepted);
            }
        }

        if (RaiseChanging(entity, source, old, look, held?.Bytes) is { } ev)
        {
            // Two mod presets can use the same game base. The server's choice still
            // needs that update, even when it replaced the draft's overlay.
            var replacedBase = held is not null && !ev.Canceled && ev.Look.Preset != look.Preset &&
                Split(ev.Look, before).Game.Preset != submitted.Preset;
            // A finish may precede the game's own write or a retry of it.
            // Recognize that update only in this opening.
            if (held is not null && (awaitingGame && (ev.Canceled || replacedBase) || mayRepeat && ev.Canceled))
                held.LateDraft = new(opening, submitted);
            if (ev.Canceled)
            {
                if (held is not null && !bytes.AsSpan().SequenceEqual(held.Bytes)) UndoBarber(entity, held, bytes!, component);
                return false;
            }
            if (held is not null && replacedBase)
            {
                // Consume the arrived fields even if the draft shared the old base.
                // A failed replacement must still respect the game's style checks.
                if (incoming is not null || game.Preset != held.Game.Preset && game.Preset != ev.Look.Preset)
                {
                    held.Game = game = (incoming ?? game) with { Preset = held.Game.Preset };
                    held.Correction = (component, game);
                    held.Bytes = bytes!;
                }
                incoming = null;
            }
            look = ev.Look;
        }
        // SetDraft already split this preset. If its provider unloaded before
        // dispatch, its captured vanilla base is still the fallback for this pick.
        if (draft is { Preset: not 0 } && look.Preset.Value == draft.Preset && CharacterCatalog.IsGamePreset(accepted.Preset))
            game = accepted;
        var saved = Write(entity, key, bytes!, game, look, old, out var effective, out var target, incoming, slotEdit);
        if (held is not null && mayRepeat)
            held.LateDraft = new(opening, submitted);
        if (held is not null && awaitingGame && held.LateDraft is null)
        {
            // A saved overlay can mask a missing game field after a refused
            // write. Compare the actual game setup with the original split.
            lock (Gate)
                held.LateDraft = saved && held.Game == target && !Writing.ContainsKey(entity.Value)
                    ? new(opening, submitted) : new(opening, submitted, accepted, saved ? null : look, target);
        }
        if (!saved) return false;
        Changed(entity, source, old, effective);
        return true;
    }

    /// <summary>Splits and writes <paramref name="look"/>: the component, the overlay (carried for a player, the session's
    /// for another character) and the Kiln-drawn hair and beard. <paramref name="effective"/> is the resulting look.
    /// <paramref name="target"/> is the requested game setup before any fallback on refusal. <paramref name="regions"/> are
    /// the regions code hides from now on (null: those it hides already). <paramref name="was"/> is the look that showed
    /// before the change (null: none did).</summary>
    private static bool Write(EntityId entity, CharacterKey key, byte[] bytes, CharacterLook game, CharacterLook look,
        CharacterLook? was, out CharacterLook effective, out CharacterLook target, CharacterLook? incoming = null, bool slotEdit = false,
        List<string>? regions = null)
    {
        var (newGame, overlay) = Split(look, game);
        target = newGame;
        overlay.Regions = (regions ?? RegionsOf(entity, key)) is { Count: > 0 } hidden ? hidden : null;   // not in a look
        var newBytes = (byte[])bytes.Clone();
        newGame.EncodeComponent(newBytes);
        SetupWrite? submitted = null;
        (CharacterLook Raw, CharacterLook Restore)? correction = null;
        if (!newBytes.AsSpan().SequenceEqual(bytes))
        {
            // A preset that already landed has its own decision even if another
            // field needs correcting. Its fallback is the accepted input before
            // handler edits. A failed write cannot change other vanilla fields.
            if (incoming is not null)
            {
                var raw = CharacterLook.DecodeComponent(bytes);
                var fallback = incoming == look ? newGame : Split(incoming, game).Game;
                correction = (raw, fallback);
            }
            submitted = WriteSetup(entity, bytes, newBytes);
            if (submitted is null)
            {
                if (correction is not { } failed)
                {
                    effective = game;
                    return false;
                }
                _host.Log(LogLevel.Warn, $"player {entity.Value}: the preset was accepted but its game base couldn't be written");
                newGame = failed.Restore;
                newBytes = bytes;
            }
        }
        effective = overlay.Over(newGame);
        lock (Gate)
        {
            if (SeenPlayers.TryGetValue(entity.Value, out var s))
            {
                var previous = s.Overlay is { Preset: not 0 } prior ? new CharacterPresetRef(prior.Preset) : s.Game.Preset;
                overlay.KeepUnknownFrom(s.Overlay, keepSlots: previous == look.Preset);
                var changed = !overlay.SameAs(s.Overlay) || (s.Kept is not null && was != effective);
                // Keep the game base independent of the overlay. An import can
                // legitimately clear the whole overlay after a failed split.
                if (correction is { } fix) s.Correction = fix.Raw != fix.Restore ? fix : null;
                // If the accepted look already matches the component there is no
                // write completion to retire a previous undo. Pending bytes can still fail.
                else if (!Writing.ContainsKey(entity.Value)) s.Correction = null;
                // A newer preset supersedes a delayed pick even if its layer was
                // saved before the game write failed. A slot edit on that same
                // preset still needs the arriving base.
                if (s.LateDraft is { Accepted: not null } priorDraft)
                {
                    if (priorDraft.Pending is not null || previous != look.Preset)
                        s.LateDraft = priorDraft.Completed();
                    else
                    {
                        var current = s.Overlay?.Over(s.Game) ?? s.Game;
                        // A tracked edit takes precedence when the write succeeds.
                        // An overlay edit already succeeded. Keep the fields it
                        // changed while the rest of the approved setup arrives.
                        // Parts, places and the size are the layer's alone. Changing just those chooses no setup.
                        var edits = look.WithoutParts().WithoutPlaces() with { Shape = current.Shape } != current.WithoutParts().WithoutPlaces();
                        if (submitted is not null)
                            submitted.EditedDraft = edits && !slotEdit ? priorDraft with { Target = newGame } :
                                submitted.DraftFrom(priorDraft).EditSlots(current, look, newGame, CharacterLook.DecodeComponent(bytes)).Holding(look, newGame);
                        else if (edits)
                        {
                            // The layer already changed, regardless of which older
                            // setup lands. Carry just those edits through each outcome.
                            s.LateDraft = priorDraft.EditSlots(current, look, newGame);
                            for (var w = Writing.GetValueOrDefault(entity.Value); w is not null; w = w.Previous)
                            {
                                // A later write can hold the base of this edit. Without it the
                                // older setup keeps its own field, or it would look unfinished.
                                var holds = Seen.ApplyEdits(look, CharacterLook.DecodeComponent(w.Bytes), newGame, current);
                                w.EditedDraft = w.DraftFrom(priorDraft).EditSlots(current, holds, newGame);
                            }
                        }
                    }
                }
                s.Bytes = newBytes;
                s.Game = newGame;
                var layer = overlay.IsEmpty ? null : overlay;
                if (changed && !s.Key.IsNone) SaveLocked(s, s.Key, layer, was, effective);
                s.Overlay = layer;
                DrawLocked(entity, s);
                return true;
            }
        }
        if (!key.IsNone)
        {
            // a player the pump hasn't seen yet: keep the carried copy; the pump draws it when it sees the player
            var previous = ReadProfileLayer(key);
            overlay.KeepUnknownFrom(previous, keepSlots: previous?.Preset == overlay.Preset);
            if (!overlay.SameAs(previous)) _host.SaveOverlay(key, overlay.IsEmpty ? null : overlay);
            return true;
        }
        lock (Gate)
        {
            if (!Others.TryGetValue(entity.Value, out var other)) other = new Other { Overlay = overlay };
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
            // a part whose mod is gone: the character's own, not what its stand-in was made from (everybody's same head)
            var want = overlay is not null && overlay.TryGetPart(slot, out var item) && !StandInItems.Has(item)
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

    private static void BeginSession(uint serverSession)
    {
        if (serverSession != 0) EnsureImportWatch();
        var ended = false;
        lock (Gate)
        {
            if (serverSession != _session)
            {
                ended = _session != 0;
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
        // Drafts, sizes and tiles of the last world, also when its stop was missed. After the lock: the tiles' own comes first.
        if (ended) CharacterEditorDraftNet.OnServerStopping();
    }

    internal static CharacterKey BarberKey(EntityId player) => _host.IdentityOf(player).Key;

    // The shape being drawn belongs to the look we hold, even while the live key is temporarily unreadable.
    internal static CharacterKey HeldBarberKey(EntityId player)
    {
        lock (Gate) if (SeenPlayers.TryGetValue(player.Value, out var seen) && !seen.Key.IsNone) return seen.Key;
        return BarberKey(player);
    }

    // A peer can keep its player number through a change of character. Bind the draft to the server's roster.
    internal static (CharacterKey Key, ulong Visit)? BarberIdentity(EntityId player, IReadOnlyList<EntityId>? players = null)
    {
        if (!(players ?? _host.Players).Contains(player) || CharacterEditorRuntime.Host.IsDead(player)) return null;
        var id = _host.IdentityOf(player);
        return id == default ? null : id;
    }

    /// <summary>Joins, barber changes and late carried overlays of the players in game (server tick).</summary>
    internal static void Pump(uint serverSession)
    {
        BeginSession(serverSession);
        if (serverSession == 0) return;
        CharacterEditorRuntime.BeforeAppearance();
        var players = _host.Players;
        CharacterEditorDraftNet.Pump(players, static p => GameOf(_host.ReadSetup(p)));
        CharacterEditorPresets.ServerPump(players);

        // mods' look content changed (a mod reloaded, went or came back): what Kiln draws follows it
        var version = ModLooks.Version + BodyPlaceCatalog.Version + StandInItems.Version;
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
                PumpPlayer(p, _host.IdentityOf(p));
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or ArgumentException or InvalidDataException)
            {
                _host.Log(LogLevel.Warn, $"player {p.Value}: {e.Message}");
            }
        }
    }

    // A slot edit may run before the player pump. Reading raw bytes with the previous
    // overlay would turn a pending barber/creator pick into an unchecked mod grant.
    private static byte[]? ReadCurrent(EntityId p, out CharacterKey key, bool drafting = false, bool retry = true)
    {
        if (_host.ServerSession is { } session && _session != session) BeginSession(session);
        bool seen, busy;
        lock (Gate)
        {
            busy = Deciding.ContainsKey(p.Value) || Observing.Contains(p.Value);
            seen = SeenPlayers.ContainsKey(p.Value);
        }
        key = default;
        if (!busy && !drafting && !CharacterEditorRuntime.BeforeAppearance(p)) return null;
        var player = _host.IdentityOf(p);
        key = player.Key;
        if (busy || (!seen && player == default && !_host.Players.Contains(p))) return ReadSetup(p);
        return PumpPlayer(p, player, drafting, reading: retry);
    }

    // An explicit access needs the latest component after a decision. A failed
    // import read returns no look so a partial edit cannot replace the unread layer.
    private static byte[]? PumpPlayer(EntityId p, (CharacterKey Key, ulong Visit) player, bool drafting = false, bool reading = false)
    {
        lock (Gate)
        {
            if (!Observing.Add(p.Value)) return null;
        }
        try { return ObservePlayer(p, player, drafting, reading); }
        finally { lock (Gate) Observing.Remove(p.Value); }
    }

    private static byte[]? ObservePlayer(EntityId p, (CharacterKey Key, ulong Visit) player, bool drafting, bool reading)
    {
        Seen? s;
        lock (Gate)
        {
            SeenPlayers.TryGetValue(p.Value, out s);
            // Retire the previous occupant even if the new setup or carried layer
            // isn't readable yet. The visit stamp also works before a key arrives.
            if (s is not null && s.ReplacedBy(player))
            {
                SeenPlayers.Remove(p.Value);
                DrawLocked(p, null, s.Drawn, s.DrawnParts, ref s.DrawnShape);
                s = null;
            }
            // An entry made outside the player roster has no visit to identify its
            // owner. Never move those session choices or pending bytes into a save.
            if (s is null)
            {
                Writing.Remove(p.Value);
                if (Others.Remove(p.Value, out var other)) DrawLocked(p, null, other);
            }
        }
        if (player == default && !_host.Players.Contains(p)) return null;
        var bytes = PumpRead(p, out var failedInput);
        // Consume a failed write even when the component is temporarily absent.
        // On its return the input itself is not another preset selection.
        if (s is not null && failedInput is not null)
        {
            s.Bytes = failedInput;
            s.Game = s.Accepted(CharacterLook.DecodeComponent(failedInput));
        }
        if (GameOf(bytes) is not { } game) return bytes;
        if (s is null)
        {
            if (!ReadLayer(player.Key, p, player.Visit, reading, out var overlay)) return null;
            Join(p, player, bytes!, game, overlay);
            return reading || drafting ? ReadSetup(p) : null;
        }
        // Until FINISHED, a matching setup belongs to the editor. It cannot
        // retire a failed undo or change the old look used by the decision.
        var stagedUpdate = !drafting && !bytes.AsSpan().SequenceEqual(s.Bytes) &&
            (CharacterEditorRuntime.StagedBarberGame(p) is { } staged ? s.MatchesDraft(game, staged, out _) : CharacterEditorDraftNet.Holds(p));
        lock (Gate)
        {
            s.Visit = player.Visit;
            if (!stagedUpdate && s.Correction is { } prior && prior.Raw != game && !Writing.ContainsKey(p.Value))
            {
                var accepted = s.Accepted(game);
                s.Correction = accepted == game ? null : (game, accepted);
            }
        }

        var before = s.Bytes;
        if (!RefreshCarried(p, s, player.Key, reading)) return null;
        if (!before.AsSpan().SequenceEqual(s.Bytes)) return reading || drafting ? ReadSetup(p) : null;
        // The hosted draft makes its own Barber decision with the staged layer included.
        if (drafting || bytes.AsSpan().SequenceEqual(s.Bytes)) return bytes;
        if (stagedUpdate) return s.Bytes;
        Barber(p, s, bytes!, game);
        return reading ? ReadSetup(p) : null;
    }

    // A read-modify-write or editor draft can run after an import and before this tick's
    // player pump. Process the arrival once, before reading the old layer for that edit.
    private static bool RefreshCarried(EntityId p, Seen s, CharacterKey key, bool reading)
    {
        var firstKey = s.Key.IsNone;
        if (key.IsNone) return true;
        lock (Gate)
            if (!firstKey && !Reload.ContainsKey(key)) return true;
        if (!ReadLayer(key, p, s.Visit, reading, out var carried)) return false;
        s.Key = key;
        Arrived(p, s, firstKey, carried);
        return true;
    }

    // A profile commit runs after mod data is installed. A failed read must
    // abort that commit before a partial edit replaces an unread layer. One that
    // was read and holds no look counts as none, since it is kept beside what gets
    // saved. Aborting for it would refuse the player's login at every try.
    internal static LookOverlayValue? ReadProfileLayer(CharacterKey key) =>
        _host.TryLoadOverlay(key, out var layer) ? layer :
            throw new InvalidDataException("Cannot read the character's carried look. Its saved choices were kept.");

    // Saves what a change leaves, before Seen.Overlay takes it. While another layer is saved than the one that shows
    // (Seen.Kept), only what the change changes goes into the saved one: in the layer, and in the look that shows (was and
    // has: a game value the player or a mod picked is in the game's bytes, and the saved one must not cover it later).
    private static void SaveLocked(Seen s, CharacterKey key, LookOverlayValue? now, CharacterLook? was = null, CharacterLook? has = null)
    {
        if (s.Kept is { } kept)
        {
            now = SavedLooks.WithEdits(kept, s.Overlay, now, was, has);
            if (SavedLooks.Same(now, kept)) return;   // nothing of the saved one changes: it isn't written again
            s.Kept = now ?? new();
        }
        _host.SaveOverlay(key, now);
    }

    // Consume a notification only after reading the replacement. An unavailable
    // import must not be overwritten by a partial edit based on the previous copy.
    private static bool ReadLayer(CharacterKey key, EntityId player, ulong visit, bool reading, out LookOverlayValue? layer)
    {
        layer = null;
        if (key.IsNone) return true;
        // This also applies on first observation or a late first key. Only a
        // successful read of an absent value can establish an empty layer.
        lock (Gate)
        {
            if (!reading && Reload.GetValueOrDefault(key) == (player, visit)) return false;
            Reload[key] = (player, visit);
        }
        if (!_host.TryLoadOverlay(key, out layer)) return false;
        lock (Gate) Reload.Remove(key);
        if (layer is { IsEmpty: true }) layer = null;
        return true;
    }

    private static void RememberBases(LookOverlayValue? layer, CharacterLook game)
    {
        // Raw mod ids in a component still need the ordinary join split.
        if (layer is null || (layer.Preset | layer.Hair | layer.Beard | layer.HairColor | layer.BeardColor |
            layer.Skin | layer.EyeBrows | layer.Eyes) == 0) return;
        if (HoldsModContent(game) || !CharacterCatalog.IsGamePreset(game.Preset)) return;
        layer.Carried = (game, layer.Over(game) with { Carried = null });
    }

    private static void Join(EntityId p, (CharacterKey Key, ulong Visit) player, byte[] bytes, CharacterLook game, LookOverlayValue? overlay)
    {
        var key = player.Key;
        RememberBases(overlay, game);
        var s = new Seen { Bytes = bytes, Game = game, Key = key, Visit = player.Visit, Overlay = overlay };
        lock (Gate)
        {
            SeenPlayers[p.Value] = s;
            DrawLocked(p, s);
        }
        var look = overlay is { } o ? o.Over(game) : game;
        // A mod's content in the game's bytes (a Kiln client's creator and barber list mods' hairstyles and beards; older Kiln
        // kept a barber's pick there): its unlock rule first (a refused one becomes the base the bytes keep for it), then the
        // split (the overlay takes it, the bytes its base), so players without Kiln never get a mod's id.
        var wanted = JoinUnlocked(p, game, overlay, look);
        // a mod's preset the bytes hold and the layer doesn't (picked in a Kiln client's creator) gives its own parts, as
        // WithPreset does, unless the layer has parts of its own; a refused one is already the base
        if (overlay is not { Preset: not 0 } && wanted.Preset == game.Preset && ModLooks.Preset(game.Preset.Value) is not null
            && CharacterCatalog.Preset(game.Preset) is { } made)
        {
            if (overlay?.Parts is not { Count: > 0 } && made.Parts.Count > 0) wanted = wanted with { Parts = made.Parts };
            if (overlay?.Places is not { Count: > 0 } && CharacterLook.PresetPlaces(game.Preset) is { Count: > 0 } places)
                wanted = wanted with { Places = places };
        }
        var incoming = HoldsModContent(game) ? wanted : null;
        var write = wanted != look || incoming is not null;
        // Cancel drops handler edits. The allowed incoming preset still comes with its own parts.
        if (RaiseChanging(p, LookChangeSource.Join, null, wanted, null) is { Canceled: false } ev && ev.Look != wanted)
        {
            wanted = ev.Look;
            write = true;
        }
        // A handler can replace an incoming pick just as an unlock rule can.
        // Remember the accepted game fallback if the correction cannot be written.
        if (wanted.Preset != look.Preset && incoming is not null)
        {
            var allowed = Split(incoming, game).Game;
            if (ModLooks.Preset(game.Preset.Value) is not null)
                allowed = allowed with { Preset = Split(wanted, game).Game.Preset };
            s.Correction = (game, allowed);
        }
        if (write && Write(p, key, bytes, game, wanted, null, out var edited, out _, wanted.Preset == look.Preset ? incoming : null))
            look = edited;
        else if (s.Correction is not null)
        {
            s.Game = s.Accepted(game);
            look = s.Accepted(look);
        }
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
    /// the carried one. Cancel keeps showing the overlay it had, and the carried one stays saved for the next join
    /// (<see cref="Seen.Kept"/>); an edit is written. <paramref name="firstKey"/>: the character has just become known, and
    /// what was set before is joined with what is saved.</summary>
    private static void Arrived(EntityId p, Seen s, bool firstKey, LookOverlayValue? carried)
    {
        // One that holds no look stays saved as it is, and the look Kiln holds goes on.
        if (!firstKey && carried is null && _host.Unreadable(s.Key))
        {
            lock (Gate) s.Kept = null;
            return;
        }
        RememberBases(carried, s.Game);
        var stored = firstKey ? SavedLooks.InitialLayer(s.Overlay, carried) : carried;
        if (!SavedLooks.Same(stored, carried)) _host.SaveOverlay(s.Key, stored);
        lock (Gate) s.Kept = null;
        if (SavedLooks.Same(stored, s.Overlay)) return;
        var old = s.Overlay is { } o ? o.Over(s.Game) : s.Game;
        var look = stored is { } n ? n.Over(s.Game) : s.Game;
        // Until the decision, another layer is saved than the one that shows: a region a handler hides or shows goes into
        // both, never over the one that arrives.
        lock (Gate) s.Kept = stored?.Copy() ?? new();
        if (RaiseChanging(p, LookChangeSource.Join, old, look, s.Bytes) is { } ev)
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
                lock (Gate) (s.Kept, s.Overlay) = (null, stored);   // the carried copy as it is now: the write saves what differs
                if (Write(p, s.Key, s.Bytes, s.Game, ev.Look, old, out var edited, out _, regions: stored?.Regions ?? []))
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

    private static void UndoBarber(EntityId p, Seen s, byte[] bytes, CharacterLook game)
    {
        // Cancellation rejects the whole update, including the fields that
        // arrived alongside its preset. GameLook still exposes a failed undo.
        s.Correction = (game, s.Game);
        var restore = (byte[])s.Bytes.Clone();
        s.Game.EncodeComponent(restore);
        if (WriteSetup(p, bytes, restore) is not null)
        {
            s.Bytes = restore;
            return;
        }
        _host.Log(LogLevel.Warn, $"player {p.Value}: a canceled look change couldn't be undone");
        s.Bytes = bytes;
    }

    private static void Barber(EntityId p, Seen s, byte[] bytes, CharacterLook game)
    {
        if (s.LateDraft is { } draft)
        {
            s.LateDraft = null;
            // Visuals may run before the editor tick that delivers a new OPENED.
            var matches = s.MatchesDraft(game, draft.Game, out var firstStep);
            if (matches) CharacterEditorRuntime.Pump();
            if (matches && draft.Opening == OpeningOf(p))
            {
                (CharacterLook Previous, CharacterLook Applied)? notice = null;
                // Failed writes or an overlay edit can leave the chosen setup in place too.
                var settled = draft.Accepted is null || draft.Pending is null && draft.Target == s.Game;
                if (settled) UndoBarber(p, s, bytes, game);
                else
                {
                    // Complete the original split. A submitted write saved the
                    // overlay already, including any subsequent slot edits.
                    var previous = s.Overlay?.Over(s.Game) ?? s.Game;
                    var arrived = game == draft.Game ? draft.Accepted : FirstDraftStep(s.Game, draft.Accepted);
                    var pick = draft.Pending ?? s.Overlay?.Over(arrived) ?? arrived;
                    SetupWrite? prior;
                    lock (Gate) prior = Writing.GetValueOrDefault(p.Value);
                    if (Write(p, s.Key, bytes, arrived, pick, previous, out var applied, out var written, incoming: arrived) && draft.Pending is not null)
                        notice = (previous, applied);
                    // Like a mod's write, this one holds the bases under the layer's styles.
                    // The rest of the update must not replace them once it lands.
                    lock (Gate)
                        if (firstStep && Writing.GetValueOrDefault(p.Value) is { } completing && completing != prior)
                            completing.EditedDraft = (draft with { Pending = null }).Holding(pick, written);
                }
                // The styles can still arrive after the preset. Never apply
                // the pending layer or raise its change notice a second time.
                if (firstStep)
                    s.LateDraft = settled || game == draft.Game || game == draft.Target
                        ? draft.Completed() : draft with { Pending = null };
                // A Changed handler can itself select another preset. Finish
                // updating this decision before handing control back to mods.
                if (notice is { } n) Changed(p, LookChangeSource.Barber, n.Previous, n.Applied);
                return;
            }
        }
        var raw = game;
        game = s.Accepted(game);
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
        // a mod's preset the barber put in the game's bytes gives its own parts and places, as WithPreset does (the game's
        // give none)
        if (game.Preset != s.Game.Preset && CharacterCatalog.Preset(game.Preset) is { } picked)
        {
            if (picked.Parts.Count > 0)
                (overlay ??= new LookOverlayValue()).Parts = picked.Parts.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value.Value, StringComparer.OrdinalIgnoreCase);
            if (CharacterLook.PresetPlaces(game.Preset) is { Count: > 0 } places)
                (overlay ??= new LookOverlayValue()).Places = SavedPlaces(places);
        }
        var look = overlay is { } o ? o.Over(game) : game;
        // A mod's content the barber put in the game's bytes (Kiln clients list mods' hairstyles and beards): its unlock rule
        // first (a refused pick goes back to what the character had), then the split (the overlay takes it, the bytes its base).
        var (wanted, splitOver) = Unlocked(p, old, s.Game, look, game);
        var refused = wanted != look;
        if (splitOver.Preset != game.Preset) s.Correction = (raw, splitOver);
        var needsSplit = refused || raw != game || HoldsModContent(game);
        // Refusing a style or colour leaves an accepted preset and its parts intact.
        var incoming = needsSplit && splitOver.Preset == game.Preset && wanted.Preset == look.Preset ? wanted : null;
        var write = needsSplit;
        // while handlers decide, Of and GameLook read the look before the change (s.Bytes and the overlay Kiln holds)
        if (RaiseChanging(p, LookChangeSource.Barber, old, wanted, s.Bytes) is { } ev)
        {
            if (ev.Canceled)
            {
                // the old bytes go back (the overlay never changed)
                UndoBarber(p, s, bytes, raw);
                return;
            }
            if (ev.Look != wanted)
            {
                // A handler may replace a pick instead of canceling the whole change.
                // If the write fails the discarded id still isn't a mod grant.
                if (ev.Look.Preset != wanted.Preset)
                {
                    var replacement = Split(ev.Look, s.Game).Game.Preset;
                    incoming = replacement == raw.Preset ? wanted with { Preset = replacement } : null;
                    if (incoming is null && (raw.Preset != s.Game.Preset || refused))
                    {
                        // Unlocked already put back refused styles in splitOver.
                        splitOver = splitOver with { Preset = s.Game.Preset };
                        s.Correction = (raw, splitOver);
                    }
                }
                // The game preset already landed. Keep the handler's part edits
                // even if the game cannot write another field of the same look.
                else if (!needsSplit && (ev.Look.Parts.Count != 0 || wanted.Parts.Count != 0 ||
                    ev.Look.Places.Count != 0 || wanted.Places.Count != 0)) incoming = wanted;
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
            if (Write(p, s.Key, bytes, splitOver, wanted, old, out var edited, out _, incoming))
            {
                Changed(p, LookChangeSource.Barber, old, edited);
                return;
            }
            if (refused) _host.Log(LogLevel.Warn, $"player {p.Value}: a refused barber pick couldn't be put back (the look can't be written)");
        }
        if (needsSplit || s.Correction is not null)
        {
            // The game bytes could not be restored or split. They are observable, but persisting
            // the rejected preset's parts here would also overwrite the player's carried choices.
            overlay = s.Overlay;
            game = s.Accepted(game);
            look = overlay?.Over(game) ?? game;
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
    /// put back to <paramref name="old"/>'s, and the game's look to split it over: <paramref name="game"/> with each field put
    /// back as it was in <paramref name="oldGame"/> (the bytes before the pick), so the bytes get their old value back too.</summary>
    private static (CharacterLook Look, CharacterLook SplitOver) Unlocked(EntityId p, CharacterLook old, CharacterLook oldGame,
        CharacterLook look, CharacterLook game)
    {
        // a preset put back takes its parts back too: the character keeps the body it had
        if (game.Preset != oldGame.Preset && Refuses(ModLooks.Preset(look.Preset.Value)?.Unlock))
            (look, game) = (look with { Preset = old.Preset, Parts = old.Parts, Places = old.Places }, game with { Preset = oldGame.Preset });
        if (look.Hair != old.Hair && Refuses(ModLooks.Style(look.Hair.Value)?.Unlock))
            (look, game) = (look with { Hair = old.Hair }, game with { Hair = oldGame.Hair });
        if (look.Beard != old.Beard && Refuses(ModLooks.Style(look.Beard.Value)?.Unlock))
            (look, game) = (look with { Beard = old.Beard }, game with { Beard = oldGame.Beard });
        if (look.HairColor != old.HairColor && Refuses(ModLooks.Color(look.HairColor.Value)?.Unlock))
            (look, game) = (look with { HairColor = old.HairColor }, game with { HairColor = oldGame.HairColor });
        if (look.BeardColor != old.BeardColor && Refuses(ModLooks.Color(look.BeardColor.Value)?.Unlock))
            (look, game) = (look with { BeardColor = old.BeardColor }, game with { BeardColor = oldGame.BeardColor });
        if (look.Skin != old.Skin && Refuses(ModLooks.Color(look.Skin.Value)?.Unlock))
            (look, game) = (look with { Skin = old.Skin }, game with { Skin = oldGame.Skin });
        if (look.EyeBrows != old.EyeBrows && Refuses(ModLooks.Color(look.EyeBrows.Value)?.Unlock))
            (look, game) = (look with { EyeBrows = old.EyeBrows }, game with { EyeBrows = oldGame.EyeBrows });
        if (look.Eyes != old.Eyes && Refuses(ModLooks.Color(look.Eyes.Value)?.Unlock))
            (look, game) = (look with { Eyes = old.Eyes }, game with { Eyes = oldGame.Eyes });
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
