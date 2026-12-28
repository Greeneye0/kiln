// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    private HarnessPlacedTexts? _placedTexts;

    /// <summary>Signs and other placed things with text on them: put one into the test's world, type as a player
    /// (<see cref="HarnessPlacedTexts.Type"/>). Since 1.0.</summary>
    public HarnessPlacedTexts PlacedTexts => _placedTexts ??= new HarnessPlacedTexts(this);
}

/// <summary>A text window that opened for a player (<see cref="HarnessPlacedTexts.Windows"/>). Since 1.0.</summary>
/// <param name="Player">The player's entity.</param>
/// <param name="Title">What stands over it.</param>
/// <param name="Text">What it opened with; empty for a bare sign.</param>
/// <param name="MaxLetters">How many letters it takes; tags do not count.</param>
/// <param name="Lines">How many lines it takes.</param>
/// <param name="Formatting">It has the buttons that put tags in (<see cref="TextPlace.Formatting"/>).</param>
public sealed record FakeTextWindow(EntityId Player, string Title, string Text, int MaxLetters, int Lines, bool Formatting);

/// <summary>Placed things with text (<see cref="KilnHarness.PlacedTexts"/>). Kiln's own code sets, checks, cuts and keeps the texts and
/// posts the events; the test says which thing has text places and is the player who types. Since 1.0.</summary>
public sealed class HarnessPlacedTexts
{
    private readonly KilnHarness _harness;

    internal HarnessPlacedTexts(KilnHarness harness) => _harness = harness;

    private PlacedTextsState State => KitFakes.State<PlacedTextsState>(_harness);

    /// <summary>Puts a thing with these text places into the world, as if a block of <paramref name="mod"/> had been built there.</summary>
    /// <param name="mod">The mod whose block it is: with its unload the texts go, as in the game.</param>
    /// <param name="position">Where it stands.</param>
    /// <param name="places">Its text places, at least one.</param>
    /// <returns>The placed thing.</returns>
    /// <exception cref="ArgumentException">A text place the game's block would be refused for, or none.</exception>
    public EntityId Place(ModHandle mod, WorldPosition position, params TextPlace[] places)
    {
        ArgumentNullException.ThrowIfNull(mod);
        ArgumentNullException.ThrowIfNull(places);
        if (places.Length == 0) throw new ArgumentException("a thing with text needs a text place", nameof(places));
        foreach (var p in places)
            if (p is null || p.Problem() is not null)
                throw new ArgumentException(p?.Problem() is { } wrong ? $"{wrong.Field}: {wrong.Why}" : "a text place is null", nameof(places));
        if (places.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() != places.Length)
            throw new ArgumentException("two text places have the same name", nameof(places));
        var entity = _harness.Entities.Create(position);
        _harness.Run(() =>
        {
            var id = Guid.NewGuid();
            State.Things[entity.Value] = id;
            PlacedTextRules.SetKind(mod.Id, id, 0, "sign", places);
        });
        return entity;
    }

    /// <summary>Whether players may build where the signs stand. True unless the test says.</summary>
    public bool MayBuild { get => State.MayBuild; set => State.MayBuild = value; }

    /// <summary>Whether the players' games have Kiln 1.0, and with it the text window. True unless the test says.</summary>
    public bool HasKiln { get => State.HasKiln; set => State.HasKiln = value; }

    /// <summary>The text windows that opened, the oldest first.</summary>
    public IReadOnlyList<FakeTextWindow> Windows => _harness.Run(() => (IReadOnlyList<FakeTextWindow>)[.. State.Windows]);

    /// <summary>What players were told: why they may not write, or what their game lacks.</summary>
    public IReadOnlyList<string> Told => _harness.Run(() => (IReadOnlyList<string>)[.. State.Told]);

    /// <summary>The player types into the window that is open for them and confirms.</summary>
    /// <param name="player">The player.</param>
    /// <param name="text">What they typed, with the tags the window's buttons put in, such as <c>[b]..[/b]</c>.</param>
    /// <returns>Null: it stands on the thing now, and the window closed. Else the line the window shows: it stays open.</returns>
    /// <exception cref="InvalidOperationException">No window is open for this player.</exception>
    public string? Type(FakePlayer player, string text)
    {
        ArgumentNullException.ThrowIfNull(player);
        ArgumentNullException.ThrowIfNull(text);
        return _harness.Run(() =>
        {
            if (!State.Open.TryGetValue(player.Entity.Value, out var ask)) throw new InvalidOperationException($"no text window is open for {player.Name}");
            PlacedTextRules.Written(player.Entity, new TextWrite(ask.Token, text));
            return State.Answer is { Ok: false } no ? no.Text : null;
        });
    }
}
