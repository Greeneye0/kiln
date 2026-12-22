// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;

namespace Kiln;

/// <summary>
/// Which 256 m scene cells a player keeps loaded, sampled once a second. The game's cell loader (docs/re/entity-lifetime.md,
/// "Area unload") loads a cell while one of its corners is within 242 m of a player's streaming point (x and z) and unloads
/// it when all four are over 258 m from every one. A cell that the same player has held since a moment has not been asked to
/// unload since then, so what is still missing from it was destroyed.
/// </summary>
internal sealed class LoadedAreas
{
    /// <summary>A player's streaming point: what the game streams the world around.</summary>
    internal readonly record struct Viewer(int Slot, WorldPosition At);

    private const double Cell = 256, LoadsWithin = 242;
    private Dictionary<(int X, int Z), (uint Slots, int Since)> _now = [], _before = [];

    /// <summary>Samples taken; it never goes back.</summary>
    internal int Turn { get; private set; }

    /// <summary>Forgets what was held (nothing could be sampled): every hold starts again.</summary>
    internal void Reset()
    {
        _now.Clear();
        _before.Clear();
    }

    internal void Sample(IReadOnlyList<Viewer> viewers)
    {
        (_now, _before) = (_before, _now);
        _now.Clear();
        Turn++;
        foreach (var v in viewers)
        {
            if (v.Slot is < 0 or > 31 || !double.IsFinite(v.At.X) || !double.IsFinite(v.At.Z)) continue;
            for (var x = (int)Math.Ceiling((v.At.X - LoadsWithin) / Cell); x * Cell <= v.At.X + LoadsWithin; x++)
                for (var z = (int)Math.Ceiling((v.At.Z - LoadsWithin) / Cell); z * Cell <= v.At.Z + LoadsWithin; z++)
                {
                    var (dx, dz) = (x * Cell - v.At.X, z * Cell - v.At.Z);
                    if (dx * dx + dz * dz > LoadsWithin * LoadsWithin) continue;
                    Hold((x - 1, z - 1), 1u << v.Slot);  // the four cells this corner belongs to
                    Hold((x, z - 1), 1u << v.Slot);
                    Hold((x - 1, z), 1u << v.Slot);
                    Hold((x, z), 1u << v.Slot);
                }
        }
    }

    // A hold goes on only through a player who had the cell at the last sample too: when one leaves as another comes, the
    // game may have begun to unload it in between, and an unload that has begun runs to its end.
    private void Hold((int X, int Z) cell, uint slot)
    {
        var (slots, since) = _now.TryGetValue(cell, out var held) ? held : (0u, Turn);
        if (_before.TryGetValue(cell, out var before) && (before.Slots & slot) != 0) since = Math.Min(since, before.Since);
        _now[cell] = (slots | slot, since);
    }

    /// <summary>The sample since which every cell within <paramref name="margin"/> metres of the place has been held without
    /// a break; null when one is not held now.</summary>
    internal int? HeldSince(WorldPosition place, double margin)
    {
        var since = 0;
        for (var x = (int)Math.Floor((place.X - margin) / Cell); x * Cell <= place.X + margin; x++)
            for (var z = (int)Math.Floor((place.Z - margin) / Cell); z * Cell <= place.Z + margin; z++)
            {
                if (!_now.TryGetValue((x, z), out var held)) return null;
                since = Math.Max(since, held.Since);
            }
        return since;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Focus  // keen::ecs::PlayerFocus: a WorldPosition, 32.32 fixed point
    {
        public long X, Y, Z;
    }

    /// <summary>The streaming point of every player in game. As the loader takes it: the player's PlayerFocus when the
    /// entity has one (in the building fly mode it leaves with the spark and the body stays behind), else where the body
    /// is, alive or dead. Tick thread. A player who cannot be read holds nothing.</summary>
    internal static IReadOnlyList<Viewer> ViewersNow()
    {
        var viewers = new List<Viewer>();
        try
        {
            if (!Players.Available || !World.Available) return viewers;
            foreach (var p in Players.All)
            {
                if (!p.InGame) continue;
                if (World.TryRead<Focus>(p.Entity, "PlayerFocus", out var f))
                    viewers.Add(new Viewer(p.Slot, new WorldPosition(f.X / 4294967296.0, f.Y / 4294967296.0, f.Z / 4294967296.0)));
                else if (!World.Has(p.Entity, "PlayerFocus") && Players.PositionOf(p.Entity) is { } at)
                    viewers.Add(new Viewer(p.Slot, at));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or NotSupportedException or KilnUnavailableException)
        {
            // nobody can be placed: nothing shows that an area is loaded
        }
        return viewers;
    }
}
