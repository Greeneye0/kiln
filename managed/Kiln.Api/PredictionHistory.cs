// SPDX-License-Identifier: MIT
// What happened lately around the host's own player, for the line kiln.log writes when that player falls out of the
// game's prediction (Kiln.Host, PredictionWatch.cs): a ride, an autosave, a teleport, a creative mode change, a respawn.
using System.Globalization;

namespace Kiln;

internal enum HistoryKind { Ride, Autosave, Teleport, Mode, Respawn }

/// <summary>The latest note of each kind, not a ring of all notes: autosaves come every 30 s and would push the ride or
/// teleport the line is about out of a short ring. Notes are rare (never on a step's path); any thread.</summary>
internal sealed class PredictionHistory
{
    // Names before Shared: static fields run in the order written, and Shared's constructor reads Names.
    private static readonly string[] Names = ["ride", "autosave", "teleport", "mode change", "respawn"];

    public static readonly PredictionHistory Shared = new();

    private readonly (DateTime At, string? Detail)?[] _latest = new (DateTime, string?)?[Names.Length];

    public void Note(HistoryKind kind, string? detail, DateTime at)
    {
        lock (_latest) _latest[(int)kind] = (at, detail);
    }

    /// <summary>A note in <see cref="Shared"/>, now.</summary>
    public static void Add(HistoryKind kind, string? detail = null) => Shared.Note(kind, detail, DateTime.Now);

    /// <summary>A note in <see cref="Shared"/> when <paramref name="player"/> is the hosting player: what happens to other
    /// players says nothing about this game's own prediction.</summary>
    public static void AddForHost(HistoryKind kind, EntityId player, string? detail = null)
    {
        if (Game.IsHostPlayer(player)) Add(kind, detail);
    }

    /// <summary>A new world: what happened in the last one says nothing about it.</summary>
    public void Clear()
    {
        lock (_latest) Array.Clear(_latest);
    }

    /// <summary>"ride began 14:57:14, autosave 14:58:18, teleport none seen, ...". "none seen": Kiln noted none.</summary>
    public string Describe()
    {
        lock (_latest)
            return string.Join(", ", Names.Select((name, i) => _latest[i] is not { } n
                ? name + " none seen"
                : string.Create(CultureInfo.InvariantCulture, $"{name}{(n.Detail is null ? "" : " " + n.Detail)} {n.At:HH:mm:ss}")));
    }
}
