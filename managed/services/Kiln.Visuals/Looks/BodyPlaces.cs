// SPDX-License-Identifier: MIT
// The public face of parts in mods' places and of hidden regions of the body (0.2.0-dev.33.34, experimental KILNX037):
// BodyPlaces, BodyRegions, the names and records they use, and the client's event. The saved look layer and what is sent is
// AppearanceRuntime.cs; the catalogue of the loaded mods' places, parts and regions is BodyPlaceCatalog.cs; what a Kiln
// client shows is BodyPlacesClient.cs.
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>A place on the character that holds one part, by its full name (<c>mod-id:name</c>). Mods make places with
/// <c>BodyPlaceBlock</c>. A string converts to it. Since 0.2.0-dev.33.34 (experimental, not yet seen in a real game).</summary>
/// <param name="Key">The full name.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
[JsonConverter(typeof(BodyPlaceRefConverter))]
public readonly record struct BodyPlaceRef(string Key)
{
    /// <summary>The place's name as players read it, never null or empty: the block's <c>Name</c>, else one made from the
    /// full name. Any thread.</summary>
    public string DisplayName => BodyPlaceCatalog.Place(Key)?.Name ?? (string.IsNullOrEmpty(Key) ? "No place" : DisplayNames.FromId(Key));

    /// <summary>The place with this full name.</summary>
    public static implicit operator BodyPlaceRef(string key) => new(key);

    /// <summary><see cref="Key"/>.</summary>
    public override string ToString() => Key ?? "";
}

internal sealed class BodyPlaceRefConverter : JsonConverter<BodyPlaceRef>
{
    public override BodyPlaceRef Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) =>
        r.TokenType == JsonTokenType.String ? new(r.GetString()!) : throw new JsonException("a place is named by a string");

    public override void Write(Utf8JsonWriter w, BodyPlaceRef v, JsonSerializerOptions o) => w.WriteStringValue(v.Key);

    public override BodyPlaceRef ReadAsPropertyName(ref Utf8JsonReader r, Type t, JsonSerializerOptions o) => new(r.GetString()!);

    public override void WriteAsPropertyName(Utf8JsonWriter w, BodyPlaceRef v, JsonSerializerOptions o) => w.WritePropertyName(v.Key);
}

/// <summary>A region of the game's own body that can be hidden, by its full name (<c>mod-id:name</c>). Mods describe regions
/// with <c>BodyRegionBlock</c>. A string converts to it. Since 0.2.0-dev.33.34 (experimental, not yet seen in a real
/// game).</summary>
/// <param name="Key">The full name.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct BodyRegionRef(string Key)
{
    /// <summary>The region's name as players read it, never null or empty. Any thread.</summary>
    public string DisplayName => BodyPlaceCatalog.Region(Key)?.Name ?? (string.IsNullOrEmpty(Key) ? "No region" : DisplayNames.FromId(Key));

    /// <summary>The region with this full name.</summary>
    public static implicit operator BodyRegionRef(string key) => new(key);

    /// <summary><see cref="Key"/>.</summary>
    public override string ToString() => Key ?? "";
}

/// <summary>A place mods can put parts in. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BodyPlaceInfo
{
    internal BodyPlaceInfo(ModPlace p)
    {
        Place = new BodyPlaceRef(p.Key);
        DisplayName = p.Name;
        Description = p.Description;
        ModId = p.Mod;
        Unlock = p.Unlock;
        Parts = [.. BodyPlaceCatalog.PartsOf(p.Key).Select(x => new PlacedPartInfo(x))];
    }

    /// <summary>The place.</summary>
    public BodyPlaceRef Place { get; }

    /// <summary>The block's <c>Name</c>.</summary>
    public string DisplayName { get; }

    /// <summary>The block's <c>Description</c>; null: none.</summary>
    public string? Description { get; }

    /// <summary>The mod that makes the place.</summary>
    public string ModId { get; }

    /// <summary>Who may pick something for it in Kiln's pickers. Mods always may.</summary>
    public LookUnlock Unlock { get; }

    /// <summary>The parts of every loaded mod that go in it, in the order their mods defined them.</summary>
    public IReadOnlyList<PlacedPartInfo> Parts { get; }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A part that goes in a place. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class PlacedPartInfo
{
    internal PlacedPartInfo(ModPlacedPart p)
    {
        Id = new LookItemRef(p.Item);
        Place = new BodyPlaceRef(BodyPlaceCatalog.ResolvePlace(p.Place));
        BlockKey = $"{p.Mod}:{p.Block}";
        DisplayName = p.Name;
        ModId = p.Mod;
    }

    /// <summary>The part's item, what <see cref="BodyPlaces.Set(EntityId, BodyPlaceRef, LookItemRef, PartColors)"/> takes.</summary>
    public LookItemRef Id { get; }

    /// <summary>The place its block names.</summary>
    public BodyPlaceRef Place { get; }

    /// <summary>Its block, <c>mod-id:name</c>.</summary>
    public string BlockKey { get; }

    /// <summary>The block's <c>Name</c>.</summary>
    public string DisplayName { get; }

    /// <summary>The mod that defines it.</summary>
    public string ModId { get; }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>Up to three colours of a part's own (sRGB). A null one is the character's: the skin, eyebrow and eye colour, in
/// that order. They show where the part's material has a tint mask: a game material's, or a material block's
/// <c>TintMask</c> (since 0.2.0-dev.33.42). A material without one keeps its own colours. Since
/// 0.2.0-dev.33.34 (experimental).</summary>
/// <param name="Main">The first colour.</param>
/// <param name="Second">The second colour.</param>
/// <param name="Third">The third colour.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record PartColors(Color? Main = null, Color? Second = null, Color? Third = null)
{
    /// <summary>A short text of the colours, never empty.</summary>
    public string DisplayName => $"{Name(Main)}, {Name(Second)}, {Name(Third)}";

    private static string Name(Color? c) => c is { } v ? $"#{v.R:x2}{v.G:x2}{v.B:x2}" : "character's";
}

/// <summary>What a place holds on one character. Since 0.2.0-dev.33.34 (experimental).</summary>
/// <param name="Part">The part.</param>
/// <param name="Colors">Colours of its own; null: the character's.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed record PlacedPart(LookItemRef Part, PartColors? Colors = null)
{
    /// <summary>The part's name, never null or empty.</summary>
    public string DisplayName => BodyPlaceCatalog.PartByItem(Part.Value)?.Name ?? Part.DisplayName;
}

/// <summary>Whether a worn part is drawn here now, and if not, why. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum PlacedPartState
{
    /// <summary>It is drawn.</summary>
    Drawn,

    /// <summary>Its own rules hide it (<c>hiddenWith</c>, <c>hiddenBy</c>, <c>hiddenFor</c>, first person) or the whole
    /// character is hidden.</summary>
    Hidden,

    /// <summary>Its model isn't loaded yet, or there is nothing in that place.</summary>
    NotLoaded,

    /// <summary>Its bones have no pose yet.</summary>
    NoPose,

    /// <summary>The game has no room for another model.</summary>
    SceneFull,

    /// <summary>This game can't draw parts in places (no client, or the capability is off).</summary>
    Unavailable,
}

/// <summary>A part's colours between the saved layer (0xRRGGBB, null: the character's), the rows for drawing and the API's
/// <see cref="PartColors"/>.</summary>
internal static class PlaceColors
{
    internal static uint? Rgb(Color? c) => c is { } v ? (uint)(v.R << 16 | v.G << 8 | v.B) : null;

    private static Color? Of(uint? c) => c is { } v ? new Color((byte)(v >> 16), (byte)(v >> 8), (byte)v) : null;

    internal static uint?[]? Saved(PartColors? c) =>
        c is null || (c.Main is null && c.Second is null && c.Third is null) ? null : [Rgb(c.Main), Rgb(c.Second), Rgb(c.Third)];

    internal static PartColors? From(uint?[]? saved)
    {
        if (saved is null) return null;
        var c = new PartColors(Of(saved.ElementAtOrDefault(0)), Of(saved.ElementAtOrDefault(1)), Of(saved.ElementAtOrDefault(2)));
        return Saved(c) is null ? null : c;
    }

    internal static PlacedRow Row(uint place, uint item, uint?[]? saved)
    {
        uint flags = 0;
        Span<uint> c = stackalloc uint[3];
        for (var i = 0; i < 3 && saved is not null && i < saved.Length; i++)
            if (saved[i] is { } v)
            {
                c[i] = v & 0xFFFFFF;
                flags |= 1u << i;
            }
        return new PlacedRow(place, item, flags, c[0], c[1], c[2]);
    }

    internal static PartColors? From(in PlacedRow r)
    {
        if ((r.Flags & 7) == 0) return null;
        return new PartColors((r.Flags & 1) != 0 ? Of(r.Color0) : null, (r.Flags & 2) != 0 ? Of(r.Color1) : null,
            (r.Flags & 4) != 0 ? Of(r.Color2) : null);
    }
}

/// <summary>
/// Parts of a mod's own on the player character, any number of them: a mod makes places (<c>BodyPlaceBlock</c>), a
/// <c>BodyPartBlock</c> with a <c>Place</c> goes in one, and every place holds one part, the last one set. A part follows the
/// character's animation, size, skin, hat and hood variants and hiding by itself. What a character wears is saved with it and
/// sent to players who have Kiln; players without Kiln, and an older Kiln, see the plain character. Hits and collision don't
/// change, and the game's own previews (paper doll, character creator, barber) don't show the parts. Since 0.2.0-dev.33.34
/// (experimental, KILNX037; not yet seen in a real game).
/// </summary>
/// <example><code>
/// var parts = BodyPlaces.PartsFor("fox:tail");                   // the catalogue, also registry kiln:bodyPlaces
/// BodyPlaces.Set(player, "fox:tail", "fox:fox-tail");            // server: saved and sent
/// BodyPlaces.TryOn(me, "fox:tail", parts[0].Id);                 // client: only on this PC, not saved
/// BodyPlaces.EndTryOn(me);
/// </code></example>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class BodyPlaces
{
    /// <summary>The capability a game client needs to draw parts in places.</summary>
    public const string Capability = "visuals.body_places";

    internal static readonly IReadOnlyDictionary<BodyPlaceRef, PlacedPart> Nothing =
        new Dictionary<BodyPlaceRef, PlacedPart>().AsReadOnly();

    /// <summary>Every place of the loaded mods, by name. Any thread.</summary>
    public static IReadOnlyList<BodyPlaceInfo> All => [.. BodyPlaceCatalog.Places().Select(p => new BodyPlaceInfo(p))];

    /// <summary>A place by its full name, or by a block name only one mod uses; null: none. Any thread.</summary>
    /// <param name="name">The name.</param>
    public static BodyPlaceInfo? Find(string name) => BodyPlaceCatalog.FindPlace(name) is { } p ? new BodyPlaceInfo(p) : null;

    /// <summary>The parts that go in a place. Empty for a place no loaded mod has. Any thread.</summary>
    /// <param name="place">The place.</param>
    public static IReadOnlyList<PlacedPartInfo> PartsFor(BodyPlaceRef place) =>
        [.. BodyPlaceCatalog.PartsOf(BodyPlaceCatalog.FindPlace(place.Key)?.Key ?? "").Select(p => new PlacedPartInfo(p))];

    /// <summary>A part for a place by its block (<c>mod-id:name</c>), or by a block name only one mod uses; null: none. Any
    /// thread.</summary>
    /// <param name="name">The name.</param>
    public static PlacedPartInfo? FindPart(string name) => BodyPlaceCatalog.FindPart(name) is { } p ? new PlacedPartInfo(p) : null;

    /// <summary>Puts a part in a place of a player or villager, over what was there: saved, and sent to players who have
    /// Kiln. It is a change of the character's look (<see cref="CharacterLookChangingEvent"/> first, which may edit
    /// <see cref="CharacterLook.Places"/> or cancel).</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="place">The place.</param>
    /// <param name="part">The part's item (<see cref="PlacedPartInfo.Id"/>). <see cref="LookItemRef.None"/>: the place empty,
    /// as <see cref="Clear"/>. A part made for another place is put there all the same, with a line in the log.</param>
    /// <param name="colors">Colours of its own; null: the character's.</param>
    /// <returns>False as <see cref="Appearance.Set"/>: no character setup, the look can't be written, or a handler canceled.</returns>
    /// <exception cref="ArgumentException">No loaded mod has the place, or the item is no part for a place.</exception>
    /// <exception cref="InvalidOperationException">Not on the server's tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static bool Set(EntityId character, BodyPlaceRef place, LookItemRef part, PartColors? colors = null)
    {
        var key = PlaceKey(place, "BodyPlaces.Set");
        if (part.IsNone) return AppearanceRuntime.SetPlace(character, key, null, "BodyPlaces.Set");
        var def = BodyPlaceCatalog.PartByItem(part.Value)
            ?? throw new ArgumentException($"BodyPlaces.Set: {part.DisplayName} is no part for a place: a BodyPartBlock with a place makes one", nameof(part));
        if (BodyPlaceCatalog.ResolvePlace(def.Place) != key)
            Backend.Current.Log(0, LogLevel.Warn, $"looks: {def.Mod}:{def.Block} is made for the place {def.Place} and is put in {key}");
        return AppearanceRuntime.SetPlace(character, key, new PlacedPart(part, colors), "BodyPlaces.Set");
    }

    /// <summary>As <see cref="Set(EntityId, BodyPlaceRef, LookItemRef, PartColors)"/>, the part by its block.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="place">The place.</param>
    /// <param name="part">The part's block (<c>mod-id:name</c>), or a block name only one mod uses.</param>
    /// <param name="colors">Colours of its own; null: the character's.</param>
    /// <returns>As the other overload.</returns>
    /// <exception cref="ArgumentException">No loaded mod has the place or the part.</exception>
    /// <exception cref="InvalidOperationException">Not on the server's tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static bool Set(EntityId character, BodyPlaceRef place, string part, PartColors? colors = null)
    {
        var found = BodyPlaceCatalog.FindPart(part)
            ?? throw new ArgumentException($"BodyPlaces.Set: no loaded mod has a part for a place named \"{part}\" (BodyPlaces.PartsFor)", nameof(part));
        return Set(character, place, new LookItemRef(found.Item), colors);
    }

    /// <summary>Empties a place of a player or villager: saved and sent. A change of the look, as <see cref="Set(EntityId, BodyPlaceRef, LookItemRef, PartColors)"/>.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="place">The place; also one of a mod that isn't loaded now.</param>
    /// <returns>False as <see cref="Appearance.Set"/>.</returns>
    [ServerOnly, TickThreadOnly]
    public static bool Clear(EntityId character, BodyPlaceRef place) => AppearanceRuntime.SetPlace(character,
        BodyPlaceCatalog.FindPlace(place.Key)?.Key ?? place.Key ?? "", null, "BodyPlaces.Clear");

    /// <summary>Empties every place of a player or villager, those of mods that aren't loaded too.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <returns>False as <see cref="Appearance.Set"/>.</returns>
    [ServerOnly, TickThreadOnly]
    public static bool ClearAll(EntityId character) => AppearanceRuntime.ClearPlacesOf(character, "BodyPlaces.ClearAll");

    /// <summary>What a character wears in mods' places: on the server (and the host) what is saved, on a joined client what
    /// the server sent. Empty for an entity with no look.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <returns>The parts by place.</returns>
    /// <exception cref="InvalidOperationException">On the server or host: not on the tick thread.</exception>
    [TickThreadOnly]
    public static IReadOnlyDictionary<BodyPlaceRef, PlacedPart> Of(EntityId character)
    {
        if (character.IsNone) return Nothing;
        return AppearanceRuntime.JoinedClient ? BodyPlacesClient.PartsOf(character.Value)
            : AppearanceRuntime.Of(character)?.Places ?? Nothing;
    }

    /// <summary>Draws a part on this PC only, over what the character wears. The latest try-on in a place shows.
    /// Since 1.0 a mod can undo its choice with <see cref="EndTryOnAt"/> and loses its choices on unload.
    /// <see cref="EndTryOn"/> or a world change clears every mod's choices. Nothing is saved or sent.</summary>
    /// <param name="character">A character's entity.</param>
    /// <param name="place">The place.</param>
    /// <param name="part">The part's item; null: the place empty.</param>
    /// <param name="colors">Colours of its own; null: the character's.</param>
    /// <returns>False without a game client that draws parts in places, or for a place or part no loaded mod has.</returns>
    /// <seealso cref="TriedOn"/>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool TryOn(EntityId character, BodyPlaceRef place, LookItemRef? part, PartColors? colors = null)
    {
        if (!ModContext.TryCaller("BodyPlaces.TryOn", Assembly.GetCallingAssembly(), out var mod)) return false;
        if (character.IsNone || !AppearanceRuntime.IsClient || BodyPlaceCatalog.FindPlace(place.Key) is not { } p) return false;
        var number = BodyPlaceCatalog.NumberOf(p.Key);
        if (part is not { IsNone: false } item) return BodyPlacesClient.TryOn(character.Value, number, null, mod);
        if (BodyPlaceCatalog.PartByItem(item.Value) is null) return false;
        return BodyPlacesClient.TryOn(character.Value, number, PlaceColors.Row(number, item.Value, PlaceColors.Saved(colors)), mod);
    }

    /// <summary>What <see cref="TryOn"/> has over what a character wears on this PC, by place: the part tried there, or null
    /// for a place tried empty. Empty when nothing is tried on. Since 1.0.</summary>
    /// <param name="character">A character's entity.</param>
    /// <returns>The places being tried.</returns>
    [ClientOnly, TickThreadOnly]
    public static IReadOnlyDictionary<BodyPlaceRef, PlacedPart?> TriedOn(EntityId character) =>
        BodyPlacesClient.TriedOn(character.Value);

    /// <summary>Takes back this mod's <see cref="TryOn"/> in one place, even a choice to show it empty.
    /// The most recent remaining choice shows, or what the character wears now. Since 1.0.</summary>
    /// <param name="character">A character's entity.</param>
    /// <param name="place">The place to restore.</param>
    /// <returns>True if this mod had a choice there and it was removed, even if another mod's choice was showing.</returns>
    [ClientOnly, TickThreadOnly, MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool EndTryOnAt(EntityId character, BodyPlaceRef place)
    {
        if (!ModContext.TryCaller("BodyPlaces.EndTryOnAt", Assembly.GetCallingAssembly(), out var mod)) return false;
        if (character.IsNone || !AppearanceRuntime.IsClient || BodyPlaceCatalog.FindPlace(place.Key) is not { } p) return false;
        return BodyPlacesClient.EndTryOnAt(character.Value, BodyPlaceCatalog.NumberOf(p.Key), mod);
    }

    /// <summary>Takes back every mod's <see cref="TryOn"/> on a character. It shows what it wears again.</summary>
    /// <param name="character">A character's entity.</param>
    [ClientOnly, TickThreadOnly]
    public static void EndTryOn(EntityId character)
    {
        if (!character.IsNone) BodyPlacesClient.EndTryOn(character.Value);
    }

    /// <summary>Whether the part in a place is drawn on this PC now, and if not, why.</summary>
    /// <param name="character">A character's entity.</param>
    /// <param name="place">The place.</param>
    /// <returns>The state; <see cref="PlacedPartState.Unavailable"/> without a game client that draws parts in places.</returns>
    [ClientOnly, TickThreadOnly]
    public static PlacedPartState StateOf(EntityId character, BodyPlaceRef place)
    {
        if (character.IsNone || !AppearanceRuntime.IsClient) return PlacedPartState.Unavailable;
        return BodyPlacesClient.StateOf(character.Value, BodyPlaceCatalog.NumberOf(BodyPlaceCatalog.FindPlace(place.Key)?.Key ?? place.Key ?? ""));
    }

    private static string PlaceKey(BodyPlaceRef place, string api) => BodyPlaceCatalog.FindPlace(place.Key)?.Key
        ?? throw new ArgumentException($"{api}: no loaded mod has a place named \"{place.Key}\" (BodyPlaces.All)", nameof(place));
}

/// <summary>The parts a character shows on this PC changed: the server's list, or a <see cref="BodyPlaces.TryOn"/>. Client,
/// tick thread. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BodyPartsShownEvent : KilnEvent
{
    internal BodyPartsShownEvent(EntityId character, IReadOnlyDictionary<BodyPlaceRef, PlacedPart> parts,
        IReadOnlyList<BodyRegionRef> hiddenRegions, bool tryOn)
    {
        Character = character;
        Parts = parts;
        HiddenRegions = hiddenRegions;
        TryOn = tryOn;
    }

    /// <summary>The character's entity.</summary>
    public EntityId Character { get; }

    /// <summary>What it shows in mods' places now.</summary>
    public IReadOnlyDictionary<BodyPlaceRef, PlacedPart> Parts { get; }

    /// <summary>The regions of its body that are hidden now.</summary>
    public IReadOnlyList<BodyRegionRef> HiddenRegions { get; }

    /// <summary>True while a <see cref="BodyPlaces.TryOn"/> of this PC is over what the character wears.</summary>
    public bool TryOn { get; }

    /// <summary>A short description, never empty.</summary>
    public string DisplayName => Parts.Count == 0 ? "No parts in places" : string.Join(", ", Parts.Values.Select(p => p.DisplayName));
}

/// <summary>A region a mod describes. Since 0.2.0-dev.33.34 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class BodyRegionInfo
{
    internal BodyRegionInfo(ModRegion r)
    {
        Region = new BodyRegionRef(r.Key);
        DisplayName = r.Name;
        Of = r.Of;
        ModId = r.Mod;
    }

    /// <summary>The region.</summary>
    public BodyRegionRef Region { get; }

    /// <summary>The block's <c>Name</c>.</summary>
    public string DisplayName { get; }

    /// <summary>The body slot it is a part of.</summary>
    public BodyPartSlot Of { get; }

    /// <summary>The mod that describes it.</summary>
    public string ModId { get; }

    /// <summary><see cref="DisplayName"/>.</summary>
    public override string ToString() => DisplayName;
}

/// <summary>A region hidden on a character, and who asks for it. Since 0.2.0-dev.33.34 (experimental).</summary>
/// <param name="Region">The region.</param>
/// <param name="By"><c>"code"</c> (<see cref="BodyRegions.Hide"/>), the block of a worn part (<c>mod-id:name</c>), or
/// <c>"server"</c> on a joined client, which isn't told who.</param>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public readonly record struct HiddenRegion(BodyRegionRef Region, string By)
{
    /// <summary>The region's name and who asks, never empty.</summary>
    public string DisplayName => $"{Region.DisplayName} ({By})";
}

/// <summary>Regions of the game's own body hidden on a character (ears under a hat of one's own, for example), with or without
/// a part. The region is described by a <c>BodyRegionBlock</c> and made on the player's PC from their game's models. Since
/// 0.2.0-dev.33.34 (experimental, KILNX037; not yet seen in a real game).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class BodyRegions
{
    /// <summary>The capability a game client needs to hide regions.</summary>
    public const string Capability = "visuals.body_regions";

    /// <summary>Every region of the loaded mods, by name. Any thread.</summary>
    public static IReadOnlyList<BodyRegionInfo> All => [.. BodyPlaceCatalog.Regions().Select(r => new BodyRegionInfo(r))];

    /// <summary>A region by its full name, or by a block name only one mod uses; null: none. Any thread.</summary>
    /// <param name="name">The name.</param>
    public static BodyRegionInfo? Find(string name) => BodyPlaceCatalog.FindRegion(name) is { } r ? new BodyRegionInfo(r) : null;

    /// <summary>Hides a region on a player or villager: saved, and sent to players who have Kiln. It stays until
    /// <see cref="Show"/>, also over a preset change.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="region">The region.</param>
    /// <returns>False when the entity has no character setup.</returns>
    /// <exception cref="ArgumentException">No loaded mod has the region.</exception>
    /// <exception cref="InvalidOperationException">Not on the server's tick thread.</exception>
    [ServerOnly, TickThreadOnly]
    public static bool Hide(EntityId character, BodyRegionRef region) =>
        AppearanceRuntime.SetRegion(character, BodyPlaceCatalog.FindRegion(region.Key)?.Key
            ?? throw new ArgumentException($"BodyRegions.Hide: no loaded mod has a region named \"{region.Key}\" (BodyRegions.All)", nameof(region)),
            true, "BodyRegions.Hide");

    /// <summary>Takes back <see cref="Hide"/>. A worn part that hides the region still does.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <param name="region">The region; also one of a mod that isn't loaded now.</param>
    /// <returns>False when the entity has no character setup.</returns>
    [ServerOnly, TickThreadOnly]
    public static bool Show(EntityId character, BodyRegionRef region) =>
        AppearanceRuntime.SetRegion(character, BodyPlaceCatalog.FindRegion(region.Key)?.Key ?? region.Key ?? "", false, "BodyRegions.Show");

    /// <summary>The regions hidden on a character, asked for by code and by worn parts, each with who asks.</summary>
    /// <param name="character">A player's or villager's entity.</param>
    /// <returns>The regions; a region asked for twice is listed twice.</returns>
    /// <exception cref="InvalidOperationException">On the server or host: not on the tick thread.</exception>
    [TickThreadOnly]
    public static IReadOnlyList<HiddenRegion> HiddenOn(EntityId character)
    {
        if (character.IsNone) return [];
        return AppearanceRuntime.JoinedClient ? BodyPlacesClient.HiddenOn(character.Value) : AppearanceRuntime.HiddenOn(character);
    }
}
