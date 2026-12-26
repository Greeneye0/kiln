// SPDX-License-Identifier: MIT
// Who hangs on which moving point, for the screens around them. The server tells every Kiln near a held line ten times a second
// (message 2 on kiln:grapple-points) and once when it ends. The point on a slot is drawn where this screen draws the slot.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;

namespace Kiln;

/// <summary>A player on the line to a moving point, as this screen sees it. Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
public readonly record struct GrappleLine
{
    /// <summary>The player on the line.</summary>
    public EntityId Player { get; init; }
    /// <summary>The body the point is on, or none for a free point.</summary>
    public EntityId Body { get; init; }
    /// <summary>Where the point is now, in metres.</summary>
    public WorldPosition Point { get; init; }
    /// <summary>True: <see cref="Point"/> goes with the body as this screen draws it, in every frame. False: it is worked out
    /// from the server's last word, which on a fast body is a few metres ahead of its picture. Only a point made with
    /// <see cref="GrappleAnchorOptions.Slot"/> can be drawn, from the second read on.</summary>
    public bool Drawn { get; init; }
    /// <summary>Whether the game was asked to draw its own rope to the body (<see cref="GrappleAnchorOptions.GameRope"/>).</summary>
    public bool GameRope { get; init; }
    /// <summary>A short name for logs.</summary>
    public string DisplayName => $"Player {Player} on a line to {(Body.IsNone ? "a free point" : Body.ToString())}";
}

/// <summary>The players on a line to a moving point, on this player's screen: for a rope, a sound or a picture of your own.
/// The server tells it to everyone with Kiln within 250 m, whichever mod made the point. Ordinary hooks are not in it.
/// Since mod API 0.2.80 (0.2.0-dev.33.37).</summary>
[ClientOnly, AnyThread]
public static class GrappleLines
{
    /// <summary>Everyone on a line now. Read it in every frame you draw. Empty on a dedicated server, on a server without this
    /// Kiln, and while nobody is near.</summary>
    public static IReadOnlyList<GrappleLine> All =>
        Running.IsEmpty ? [] : Running.Values.Select(Now).OfType<GrappleLine>().ToArray();

    /// <summary>The line this player is on, or null.</summary>
    /// <param name="player">The player.</param>
    public static GrappleLine? Of(EntityId player) => Running.TryGetValue(player, out var told) ? Now(told) : null;

    private sealed record Told(GrappleNews News, long At);
    private static readonly ConcurrentDictionary<EntityId, Told> Running = new();
    // A server that stopped talking has no lines. It speaks every tenth of a second.
    private const double Silence = 1, Ahead = .5;

    internal static void Heard(GrappleNews news)
    {
        if (!news.Sound) return;
        if (news.Held) Running[news.Player] = new(news, Stopwatch.GetTimestamp());
        else Running.TryRemove(news.Player, out _);
    }

    internal static void Clear() => Running.Clear();

    private static GrappleLine? Now(Told told)
    {
        var (news, at) = told;
        var age = Stopwatch.GetElapsedTime(at).TotalSeconds;
        if (age > Silence)
        {
            Running.TryRemove(new(news.Player, told));  // only this word, not a newer one
            return null;
        }
        var line = new GrappleLine { Player = news.Player, Body = news.Body, GameRope = news.GameRope };
        if (news.Slot != BodySlots.None && ScreenSlotsNative.Read(news.Body, news.Slot, default, out var slot) &&
            slot.State == ScreenSlotsNative.Drawn)
        {
            var beside = Vector3.Transform(news.InSlot, slot.Turn);
            return line with { Point = new(slot.X + beside.X, slot.Y + beside.Y, slot.Z + beside.Z), Drawn = true };
        }
        return line with { Point = GrappleAnchors.Ahead(news.Point, news.Velocity, Math.Min(age, Ahead)) };
    }
}

/// <summary>The server to everyone near: this player hangs on a point, or no longer.</summary>
internal readonly record struct GrappleNews(EntityId Player, bool Held, EntityId Body, bool GameRope, byte Slot, Vector3 InSlot,
    WorldPosition Point, Vector3 Velocity)
{
    internal static GrappleNews Of(GrappleAnchor a, EntityId player) => new(player, true, a.Entity.Id, a.ShowsRope,
        a.Spot.Slot is { } slot && a.Live ? BodySlots.Number(slot.Name) ?? BodySlots.None : BodySlots.None,
        a.Spot.InSlot, a.Position, a.Velocity);

    internal static GrappleNews End(EntityId player) => new(player, false, default, false, BodySlots.None, default, default, default);

    internal bool Sound => Player.IsPlayer && GrappleAnchors.Valid(Point) &&
        float.IsFinite(InSlot.LengthSquared()) && float.IsFinite(Velocity.LengthSquared());

    internal void Encode(NetWriter w) => w.Entity(Player).Byte((byte)((Held ? 1 : 0) | (GameRope ? 2 : 0))).Entity(Body).Byte(Slot)
        .Single(InSlot.X).Single(InSlot.Y).Single(InSlot.Z).Position(Point).Single(Velocity.X).Single(Velocity.Y).Single(Velocity.Z);

    internal static GrappleNews Decode(ref NetReader r)
    {
        var (player, how, body, slot) = (r.Entity(), r.Byte(), r.Entity(), r.Byte());
        Vector3 inSlot = new(r.Single(), r.Single(), r.Single());
        var point = r.Position3();
        return new(player, (how & 1) != 0, body, (how & 2) != 0, slot, inSlot, point, new(r.Single(), r.Single(), r.Single()));
    }
}
