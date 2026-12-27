// SPDX-License-Identifier: MIT
// The public face of a character's look (KILNX037): Appearance.Of / GameLook / Set and the CharacterLookChanging /
// CharacterLookChanged events. The runtime is AppearanceRuntime.cs.
using System.Diagnostics.CodeAnalysis;

namespace Kiln;

/// <summary>What changed a character's look (<see cref="CharacterLookChangingEvent.Source"/>). Since 0.2.0-dev.33.17
/// (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public enum LookChangeSource
{
    /// <summary>A player came into the world with the look of their character (the first look Kiln reads for them), or
    /// their character's carried look layer arrived after that look.</summary>
    Join = 0,

    /// <summary>The barber (the game's ingame customization menu) changed it, or anything outside Kiln that rewrote the
    /// game's look of a player in game.</summary>
    Barber = 1,

    /// <summary>The character creator finished a new character. Reserved: not raised yet (the creator runs on a client
    /// with no world; phase 2 of the character editor).</summary>
    Creator = 2,

    /// <summary>A mod set it (<see cref="Appearance.Set"/>, <c>Barber.Wear</c>).</summary>
    Mod = 3,
}

/// <summary>A character's look on the server world: what the game draws (<see cref="CharacterLook"/>) and Kiln's look
/// overlay for what the game's own lists don't have. Server or host, tick thread. Since 0.2.0-dev.33.17 (experimental).</summary>
/// <remarks>
/// <para>The game keeps a character's look in its <c>CharacterSetup</c> and sends it to every player. Kiln keeps those
/// bytes a look every game can draw: <see cref="Set"/> writes the game's presets, colours and styles there, and puts
/// what no game list has (a mod's hairstyle or beard, custom body parts in <see cref="CharacterLook.Parts"/>, any other
/// id the game doesn't know, a body type other than Female or Male) in the overlay instead, with a game value in the
/// bytes (the character's current one, or its preset's hairstyle and beard). The overlay travels with
/// a player's character (<c>CharacterData.Carried</c> of Kiln's owner <c>kiln-looks</c>); a villager's lasts for the
/// session. Kiln clients draw the overlay's hairstyle, beard and custom body parts (through <see cref="Visuals"/>' base
/// layer, so any mod's <see cref="VisualSlot"/> override wins over it, and a hair recolour colours it); players without
/// Kiln see the game's vanilla look. Other overlay fields (a mod preset or colour, a body type) are kept and returned by
/// <see cref="Of"/>, but nothing draws them yet.</para>
/// <para>While a character's <see cref="CharacterLookChangingEvent"/> is raised, <see cref="Of"/> and <see cref="GameLook"/>
/// give the look before the change, and <see cref="Set"/> (or <c>Barber.Wear</c>) on that character edits the change being
/// decided, as setting <see cref="CharacterLookChangingEvent.Look"/> does: no second event is raised.</para>
/// <para>Tints that aren't one of the game's colours (any skin, eye or hair colour) are visual overrides:
/// <see cref="VisualOverride.Recolor"/> on <see cref="VisualSlot.Skin"/> and the other body slots.</para>
/// </remarks>
/// <example><code>
/// var look = Appearance.Of(player.Entity)!;
/// var hero = CharacterCatalog.FindPreset("Preset 07")!;
/// Appearance.Set(player.Entity, look.WithPreset(hero.Id));
///
/// [Subscribe] void OnLook(CharacterLookChangingEvent e)
/// {
///     if (e.Source == LookChangeSource.Barber &amp;&amp; e.Look.Body != e.Old!.Body) e.Cancel();   // no body change at the barber
/// }
/// </code></example>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public static class Appearance
{
    /// <summary>The character's look as players with Kiln see it: the game's look with the overlay over it. Null when the
    /// entity has no character setup (or it isn't set up yet). During the character's <see cref="CharacterLookChangingEvent"/>:
    /// the look before the change.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <returns>The look, or null.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [ServerOnly, TickThreadOnly]
    public static CharacterLook? Of(EntityId character) => AppearanceRuntime.Of(character);

    /// <summary>The look the game's bytes hold (what players without Kiln see). Null as <see cref="Of"/>.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <returns>The look, or null.</returns>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [ServerOnly, TickThreadOnly]
    public static CharacterLook? GameLook(EntityId character) => AppearanceRuntime.GameLook(character);

    /// <summary>The look the player's own game holds for a character: the local player's or any other the game draws, also
    /// for a player who joined a server that has neither Kiln nor the mod (the game sends every character's look to every
    /// player). Its <see cref="CharacterLook.Voice"/> is the voice that character speaks with. The game's look only, without
    /// Kiln's overlay (<see cref="Of"/> on the server has that). Read when asked, nothing is kept. Since 1.0.</summary>
    /// <param name="character">A player's or a villager's entity, e.g. <c>Client.LocalPlayer</c>.</param>
    /// <returns>The look; null when this game cannot tell: no such character here, not set up yet, a dedicated server, or a
    /// game build on which its entities cannot be read. Not seen in a running game yet.</returns>
    /// <exception cref="InvalidOperationException">Not in a mod's code on the game's main thread (<see cref="Client.Tick"/>,
    /// <see cref="Client.Post"/>) or on the tick, and not in a Kiln task.</exception>
    [ClientOnly]
    public static CharacterLook? ClientOf(EntityId character)
    {
        if (character.IsNone || !Client.IsClient) return null;
        Span<byte> setup = stackalloc byte[CharacterLook.ComponentSize];
        var read = WorldConcurrent.TryReadClient("Appearance.ClientOf", character, "CharacterSetup", setup);
        return Seen(read, setup);
    }

    // all zero is a setup the game has not filled yet, not a look
    internal static CharacterLook? Seen(bool read, ReadOnlySpan<byte> setup) =>
        read && setup.Length == CharacterLook.ComponentSize && setup.IndexOfAnyExcept((byte)0) >= 0
            ? CharacterLook.DecodeComponent(setup)
            : null;

    /// <summary>Gives the character <paramref name="look"/>: <see cref="CharacterLookChangingEvent"/> (source
    /// <see cref="LookChangeSource.Mod"/>) first, then the game's bytes and the overlay, then
    /// <see cref="CharacterLookChangedEvent"/>. Every game client sees the change; Kiln clients see the overlay too. The
    /// bytes go through the game's write tracking (<c>world.tracked_writes</c>), as the barber's do, so the save and
    /// replication learn of them; they land in the next sim step, and <see cref="Of"/> reads the new look meanwhile. Called
    /// from a handler of the character's own <see cref="CharacterLookChangingEvent"/>, it edits that change instead (as
    /// setting its <see cref="CharacterLookChangingEvent.Look"/>) and returns true unless the change is canceled already.</summary>
    /// <param name="character">A player's or a villager's entity.</param>
    /// <param name="look">The look. Any ids: what the game's lists don't have goes into the overlay. A preset of
    /// <see cref="CharacterPresetRef.None"/> keeps the character's own (the game draws no body without one).</param>
    /// <returns>False when the entity has no character setup, the bytes can't be written (tracked writes off on this
    /// build, or kiln.visuals' write of <c>CharacterSetup</c> not taken), or a handler canceled the change.</returns>
    /// <exception cref="ArgumentException"><paramref name="character"/> is <see cref="EntityId.None"/>.</exception>
    /// <exception cref="InvalidOperationException">Not on the tick thread, or on a joined client.</exception>
    [ServerOnly, TickThreadOnly]
    public static bool Set(EntityId character, CharacterLook look) => AppearanceRuntime.Set(character, look, "Appearance.Set");
}

/// <summary>A character's look is about to change. Tick thread, on the server world. <see cref="Look"/> can be edited (or
/// set with <see cref="Appearance.Set"/> on the same character); <see cref="CancelableEvent.Cancel"/> refuses the change: at
/// the barber the old look goes back (the player's game may show the new one for a moment), <see cref="Appearance.Set"/>
/// returns false, at a join the character keeps the look it came with (edits are dropped; the
/// <see cref="CharacterLookChangedEvent"/> of the join is still raised, with that look), and when the carried look layer
/// arrives late the character keeps the layer it had, for this visit: the one that arrived stays saved, and at the next
/// join it is part of the look the character comes with. While it is raised, <see cref="Appearance.Of"/> gives
/// <see cref="Old"/>. Since 0.2.0-dev.33.17 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterLookChangingEvent : CancelableEvent
{
    private CharacterLook _look;

    internal CharacterLookChangingEvent(EntityId character, LookChangeSource source, CharacterLook? old, CharacterLook look)
    {
        Character = character;
        Source = source;
        Old = old;
        _look = look;
    }

    /// <summary>The player's or villager's entity.</summary>
    public EntityId Character { get; }

    /// <summary>What is changing the look.</summary>
    public LookChangeSource Source { get; }

    /// <summary>The look before the change (with the overlay); null at a player's first <see cref="LookChangeSource.Join"/>
    /// (not when the carried layer arrives later).</summary>
    public CharacterLook? Old { get; }

    /// <summary>The look the character gets. Set it to change what is applied (any ids, as <see cref="Appearance.Set"/>).</summary>
    /// <exception cref="ArgumentNullException">Set to null.</exception>
    public CharacterLook Look
    {
        get => _look;
        set => _look = value ?? throw new ArgumentNullException(nameof(value));
    }

    /// <summary>A short description, never empty: the source and the new look.</summary>
    public string DisplayName => $"{Source}: {Look.DisplayName}";
}

/// <summary>A character's look changed (after <see cref="CharacterLookChangingEvent"/>, with what was applied). Tick thread,
/// on the server world. Raised at every join, a canceled one too (with the look the character keeps), and again when the
/// character's carried overlay arrives after the look. Since 0.2.0-dev.33.17 (experimental).</summary>
[Experimental(LookApi.Id, UrlFormat = LookApi.Url)]
public sealed class CharacterLookChangedEvent : KilnEvent
{
    internal CharacterLookChangedEvent(EntityId character, LookChangeSource source, CharacterLook? old, CharacterLook look)
    {
        Character = character;
        Source = source;
        Old = old;
        Look = look;
    }

    /// <summary>The player's or villager's entity.</summary>
    public EntityId Character { get; }

    /// <summary>What changed the look.</summary>
    public LookChangeSource Source { get; }

    /// <summary>The look before (with the overlay); null at a player's first <see cref="LookChangeSource.Join"/>.</summary>
    public CharacterLook? Old { get; }

    /// <summary>The look now (with the overlay).</summary>
    public CharacterLook Look { get; }

    /// <summary>A short description, never empty: the source and the look.</summary>
    public string DisplayName => $"{Source}: {Look.DisplayName}";
}
