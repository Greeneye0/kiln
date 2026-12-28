// SPDX-License-Identifier: MIT
// The text on placed things as a mod reads and writes it (since 1.0). The rules live in PlacedTextRules.cs.
// docs/kiln/modding/placed-texts.md.
namespace Kiln;

/// <summary>One text on one placed thing.</summary>
/// <param name="Entity">The placed thing.</param>
/// <param name="Place">The name of its <see cref="TextPlace"/>.</param>
/// <param name="Text">What it says as it was written, tags included (<see cref="TextPlace.Formatting"/>), lines split with <c>\n</c>.
/// Never empty.</param>
/// <param name="Plain">The same without its tags: for a log, chat or a search.</param>
public sealed record PlacedText(EntityId Entity, string Place, string Text, string Plain);

/// <summary>What became of a change to a placed text, or of a player's try to write one. Since 1.0.</summary>
public enum PlacedTextOutcome
{
    /// <summary>It holds now, or the window is open.</summary>
    Done = 0,
    /// <summary>No server world runs in this process, or the calling mod has unloaded.</summary>
    NoWorld = 1,
    /// <summary>The placed thing is not in the world.</summary>
    Gone = 2,
    /// <summary>It has no <see cref="TextPlace"/> of that name.</summary>
    NoPlace = 3,
    /// <summary>A handler of <see cref="PlacedTextChangingEvent"/> canceled it.</summary>
    Canceled = 4,
    /// <summary>The player may not write there.</summary>
    NotAllowed = 5,
    /// <summary>The player stands too far away.</summary>
    TooFar = 6,
    /// <summary>The player's game cannot show the text window: no Kiln, or one before 1.0.</summary>
    NoWindow = 7,
}

/// <summary>Display names of <see cref="PlacedTextOutcome"/>.</summary>
public static class PlacedTextOutcomes
{
    /// <summary>A short name of the outcome for logs and tools. Never null.</summary>
    /// <param name="outcome">The outcome.</param>
    public static string DisplayName(this PlacedTextOutcome outcome) => outcome switch
    {
        PlacedTextOutcome.Done => "Done",
        PlacedTextOutcome.NoWorld => "No world",
        PlacedTextOutcome.Gone => "Gone",
        PlacedTextOutcome.NoPlace => "No such text place",
        PlacedTextOutcome.Canceled => "Canceled by a mod",
        PlacedTextOutcome.NotAllowed => "Not allowed",
        PlacedTextOutcome.TooFar => "Too far away",
        PlacedTextOutcome.NoWindow => "No text window",
        _ => $"Outcome {(int)outcome}",
    };
}

/// <summary>What became of a change to a placed text (<see cref="PlacedTexts"/>).</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="Text">What it says now, as far as that is known; empty: nothing.</param>
/// <param name="Kept">The text is kept with the world and there again after a restart.</param>
/// <param name="Message">What happened in words, for a log.</param>
public sealed record PlacedTextChange(PlacedTextOutcome Outcome, string? Text, bool Kept, string Message)
{
    /// <summary><see cref="Outcome"/> is <see cref="PlacedTextOutcome.Done"/>.</summary>
    public bool Ok => Outcome == PlacedTextOutcome.Done;
}

/// <summary>How a player writes in the text window (<see cref="PlacedTexts.Ask"/>). Since 1.0.</summary>
public sealed record TextWriteOptions
{
    internal static readonly TextWriteOptions Default = new();

    /// <summary>The window's title, in the player's language. Null: the name of the item that placed the thing.</summary>
    public string? Title { get; init; }
    /// <summary>Metres the player may stand from it, 1 to 64, also when they confirm. Default 10.</summary>
    public double Range { get; init; } = 10;
    /// <summary>Your own rule for who may write, in place of <see cref="TextPlace.Writers"/>: asked on the tick thread when the
    /// window opens and again when the player confirms.</summary>
    public Func<Player, bool>? MayWrite { get; init; }

    internal void Validate(string param)
    {
        if (!(Range is >= 1 and <= 64)) throw new ArgumentOutOfRangeException(param, Range, "Range is 1 to 64 metres");
    }
}

/// <summary>A text on a placed thing is about to change: a player confirmed one, a mod set one, or a blueprint brought one along.
/// Cancel it, or change <see cref="Text"/>. Posted on the server's tick thread, before anything changed; the text is plain and
/// within the place's limits already. Not posted when undo puts a text back. Since 1.0.</summary>
[ServerOnly]
public sealed class PlacedTextChangingEvent : CancelableEvent, IEntityEvent
{
    private readonly bool _formatting;
    private string _text;

    internal PlacedTextChangingEvent(EntityId entity, EntityId player, string place, string old, string text, bool formatting) =>
        (Entity, Player, Place, Old, _text, _formatting) = (entity, player, place, old, text, formatting);

    /// <summary>The placed thing.</summary>
    public EntityId Entity { get; }
    /// <summary>The player who wrote it, or for whom the blueprint is pasted; <see cref="EntityId.None"/>: a mod.</summary>
    public EntityId Player { get; }
    /// <summary>The name of the <see cref="TextPlace"/>.</summary>
    public string Place { get; }
    /// <summary>What it says until now; empty: nothing.</summary>
    public string Old { get; }
    /// <summary>What it will say, tags included; empty: nothing. What you set is cleaned and cut to the place's limits.</summary>
    public string Text { get => _text; set => _text = value ?? ""; }
    /// <summary><see cref="Text"/> without its tags: what a player reads. Look for words here.</summary>
    public string Plain => TextMarks.Plain(_text, _formatting);
    /// <summary>Why you canceled it, for the answer of <see cref="PlacedTexts.Set"/> and logs.</summary>
    public string? Reason { get; set; }
    /// <summary>True when <paramref name="entity"/> is the placed thing or the player.</summary>
    /// <param name="entity">The entity.</param>
    public bool Involves(EntityId entity) => entity == Entity || entity == Player;
    /// <summary>The event in one line, for a log. Without the text: players wrote it.</summary>
    public override string ToString() => $"text \"{Place}\" of {Entity} changes from {Old.Length} to {Text.Length} characters (player {Player})";
}

/// <summary>A text on a placed thing changed. Posted on the server's tick thread at the end of the step. Not posted when the thing
/// is demolished, or when a world loads. Since 1.0.</summary>
[ServerOnly]
public sealed class PlacedTextChangedEvent : KilnEvent, IEntityEvent
{
    private readonly bool _formatting;

    internal PlacedTextChangedEvent(EntityId entity, EntityId player, string place, string old, string text, bool formatting) =>
        (Entity, Player, Place, Old, Text, _formatting) = (entity, player, place, old, text, formatting);

    /// <summary>The placed thing.</summary>
    public EntityId Entity { get; }
    /// <summary>The player who wrote it; <see cref="EntityId.None"/>: a mod, or undo.</summary>
    public EntityId Player { get; }
    /// <summary>The name of the <see cref="TextPlace"/>.</summary>
    public string Place { get; }
    /// <summary>What it said before; empty: nothing.</summary>
    public string Old { get; }
    /// <summary>What it says now, tags included; empty: nothing.</summary>
    public string Text { get; }
    /// <summary><see cref="Text"/> without its tags: what a player reads.</summary>
    public string Plain => TextMarks.Plain(Text, _formatting);
    /// <summary>True when <paramref name="entity"/> is the placed thing or the player.</summary>
    /// <param name="entity">The entity.</param>
    public bool Involves(EntityId entity) => entity == Entity || entity == Player;
    /// <summary>The event in one line, for a log. Without the text: players wrote it.</summary>
    public override string ToString() => $"text \"{Place}\" of {Entity} changed from {Old.Length} to {Text.Length} characters (player {Player})";
}

/// <summary>The text on placed things of blocks with a <see cref="TextPlace"/>: read it, set it, and let a player type it. On the
/// server (or in a game that hosts), on the tick thread. <see cref="Drawn"/> is the client's.</summary>
/// <remarks>
/// <para>A text belongs to its placed thing: saved with the world, there again after a restart, gone when the thing is demolished.
/// A blueprint (<c>Schematic</c>) brings it along, and undo puts it back. A mod that moves a thing by placing it anew calls
/// <see cref="CopyTo"/>.</para>
/// <para>While the block's mod is not loaded the text is not shown and stays in the save.</para>
/// <para>Every text is cleaned: no control characters, at most as many letters and lines as its place takes. Tags format it:
/// <c>[b]..[/b]</c>, <c>[i]..[/i]</c>, <c>[color=#rrggbb]..[/color]</c>, and <c>[left]</c>, <c>[center]</c> or <c>[right]</c> at the start
/// of a line. They do not count as letters, and one that is broken or not closed is shown as typed.
/// <see cref="TextPlace.Formatting"/> turns them off.</para>
/// </remarks>
/// <example><code>
/// Events.On&lt;InteractionResultEvent&gt;(e =>
/// {
///     if (e.Accepted &amp;&amp; PlacedTexts.PlacesOf(e.Host).Count > 0) PlacedTexts.Ask(e.Guest, e.Host);
/// });
/// </code></example>
public static class PlacedTexts
{
    /// <summary>The name of a <see cref="TextPlace"/> that says none: <c>"text"</c>.</summary>
    public const string DefaultPlace = "text";

    /// <summary>The capability: text on placed things. On a server it can keep them; on a client it can draw them.</summary>
    public const string Capability = "blocks.placed_texts";

    /// <summary>True when texts work in this process (capability <c>blocks.placed_texts</c>).</summary>
    public static bool Available
    {
        get
        {
            PlacedTextCalls.ReportRow();
            return Capabilities.Is(Capability);
        }
    }

    private static readonly PlacedTextChange Unloaded = new(PlacedTextOutcome.NoWorld, null, false, "the calling mod has unloaded");

    private static string Name(string place)
    {
        ArgumentNullException.ThrowIfNull(place);
        return place;
    }

    /// <summary>The text places of a placed thing's block. Empty: it has none, or is not in the world.</summary>
    /// <param name="entity">The placed thing.</param>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<TextPlace> PlacesOf(EntityId entity)
    {
        if (!ModContext.TryCaller("PlacedTexts.PlacesOf", out _)) return [];
        Services.RequireTickThread("PlacedTexts.PlacesOf");
        return PlacedTextRules.PlacesOf(entity);
    }

    /// <summary>What a placed thing says, as it was written: with its tags. Null: nothing there.</summary>
    /// <param name="entity">The placed thing.</param>
    /// <param name="place">The name of its text place.</param>
    [ServerOnly, TickThreadOnly]
    public static string? Get(EntityId entity, string place = DefaultPlace)
    {
        if (!ModContext.TryCaller("PlacedTexts.Get", out _)) return null;
        Name(place);
        Services.RequireTickThread("PlacedTexts.Get");
        return PlacedTextRules.Get(entity, place);
    }

    /// <summary>What a placed thing says without the tags that format it: for a log, chat or a search. Null: nothing there.</summary>
    /// <param name="entity">The placed thing.</param>
    /// <param name="place">The name of its text place.</param>
    [ServerOnly, TickThreadOnly]
    public static string? GetPlain(EntityId entity, string place = DefaultPlace)
    {
        if (!ModContext.TryCaller("PlacedTexts.GetPlain", out _)) return null;
        Name(place);
        Services.RequireTickThread("PlacedTexts.GetPlain");
        return PlacedTextRules.GetPlain(entity, place);
    }

    /// <summary>Every text on placed things in this world whose mod is loaded.</summary>
    [ServerOnly, TickThreadOnly]
    public static IReadOnlyList<PlacedText> All()
    {
        if (!ModContext.TryCaller("PlacedTexts.All", out _)) return [];
        Services.RequireTickThread("PlacedTexts.All");
        return PlacedTextRules.All();
    }

    /// <summary>Sets what a placed thing says. No right is asked for: that is your mod's to decide.</summary>
    /// <param name="entity">The placed thing.</param>
    /// <param name="text">The text; lines split with <c>\n</c>. What its place does not take is cut. Empty: nothing.</param>
    /// <param name="place">The name of its text place.</param>
    /// <param name="player">The player it is set for, for the events. None: your mod.</param>
    /// <returns>What happened, and what it says now.</returns>
    [ServerOnly, TickThreadOnly]
    public static PlacedTextChange Set(EntityId entity, string text, string place = DefaultPlace, EntityId player = default)
    {
        if (!ModContext.TryCaller("PlacedTexts.Set", out _)) return Unloaded;
        ArgumentNullException.ThrowIfNull(text);
        Name(place);
        Services.RequireTickThread("PlacedTexts.Set");
        return PlacedTextRules.Set(entity, place, text, player);
    }

    /// <summary>Takes the text off a placed thing.</summary>
    /// <param name="entity">The placed thing.</param>
    /// <param name="place">The name of its text place.</param>
    /// <param name="player">The player it is taken off for, for the events. None: your mod.</param>
    [ServerOnly, TickThreadOnly]
    public static PlacedTextChange Clear(EntityId entity, string place = DefaultPlace, EntityId player = default)
    {
        if (!ModContext.TryCaller("PlacedTexts.Clear", out _)) return Unloaded;
        Name(place);
        Services.RequireTickThread("PlacedTexts.Clear");
        return PlacedTextRules.Set(entity, place, "", player);
    }

    /// <summary>Puts every text of one placed thing on another, for places both have: for a mod that moves a thing by placing it
    /// anew. The first keeps its own.</summary>
    /// <param name="from">The placed thing that has the texts. It still stands.</param>
    /// <param name="to">The one that gets them.</param>
    /// <param name="player">The player it is done for, for the events. None: your mod.</param>
    [ServerOnly, TickThreadOnly]
    public static PlacedTextChange CopyTo(EntityId from, EntityId to, EntityId player = default)
    {
        if (!ModContext.TryCaller("PlacedTexts.CopyTo", out _)) return Unloaded;
        Services.RequireTickThread("PlacedTexts.CopyTo");
        return PlacedTextRules.CopyTo(from, to, player);
    }

    /// <summary>Whether a player may write there now: what <see cref="Ask"/> checks before it opens the window.
    /// <see cref="PlacedTextChange.Ok"/>: yes; else why not.</summary>
    /// <param name="player">The player.</param>
    /// <param name="entity">The placed thing.</param>
    /// <param name="place">The name of its text place.</param>
    /// <param name="options">Your own rule and distance; null: the place's.</param>
    [ServerOnly, TickThreadOnly]
    public static PlacedTextChange CanWrite(EntityId player, EntityId entity, string place = DefaultPlace, TextWriteOptions? options = null)
    {
        if (!ModContext.TryCaller("PlacedTexts.CanWrite", out _)) return Unloaded;
        Name(place);
        options?.Validate(nameof(options));
        Services.RequireTickThread("PlacedTexts.CanWrite");
        return PlacedTextRules.CanWrite(player, entity, place, options ?? TextWriteOptions.Default);
    }

    /// <summary>Opens the text window for a player at a placed thing, with what it says now. What they confirm is set, when they
    /// still may write there: <see cref="PlacedTextChangingEvent"/> and <see cref="PlacedTextChangedEvent"/> tell. A player who
    /// may not write, or whose game has no such window, is told so.</summary>
    /// <param name="player">The player.</param>
    /// <param name="entity">The placed thing.</param>
    /// <param name="place">The name of its text place.</param>
    /// <param name="options">The title, your own rule and the distance; null: the place's.</param>
    /// <returns><see cref="PlacedTextChange.Ok"/>: the window is on its way; else why not.</returns>
    [ServerOnly, TickThreadOnly]
    public static PlacedTextChange Ask(EntityId player, EntityId entity, string place = DefaultPlace, TextWriteOptions? options = null)
    {
        if (!ModContext.TryCaller("PlacedTexts.Ask", out var mod)) return Unloaded;
        Name(place);
        options?.Validate(nameof(options));
        Services.RequireTickThread("PlacedTexts.Ask");
        return PlacedTextRules.Ask(player, entity, place, options ?? TextWriteOptions.Default, mod?.Info.Id);
    }

    /// <summary>What this game draws of them now: for a look at what a full market costs. All 0 on a dedicated server.</summary>
    [AnyThread]
    public static PlacedTextStats Drawn => PlacedTextCalls.Stats();
}

/// <summary>What a client draws of the texts on placed things (<see cref="PlacedTexts.Drawn"/>). Since 1.0.</summary>
/// <param name="Known">Texts the server told this game of.</param>
/// <param name="Drawn">Texts drawn now: near enough, in view and seen from the front.</param>
/// <param name="Pictures">Pictures of text kept now. Two signs that say the same share one.</param>
/// <param name="Sheets">Overlay images those pictures are packed into, of the 960 that every mod shares.</param>
/// <param name="Bytes">Graphics memory of those images.</param>
public readonly record struct PlacedTextStats(int Known, int Drawn, int Pictures, int Sheets, long Bytes);
