// SPDX-License-Identifier: MIT
// EntityRef's serial for the entities Kiln's identity sources leave at stamp 0 (1.0): kiln.world's incarnation of the id
// (world.entity_incarnation; docs/re/entity-lifetime.md, native/services/world/lifetime_ledger.h) with the server world's
// session, read through kiln.world's own entity open (WorldConcurrent.OpenForService), whose generation is that
// incarnation once the ledger runs. Tick thread (EntityRef.Of and IsAlive assert it before they ask).

namespace Kiln;

/// <summary>kiln.world's incarnation stamps for <see cref="EntityRef"/> (<see cref="IdentitySources.Incarnations"/>).
/// The server world only: the ledger counts server storage alone, and a client or prediction world is never asked. No
/// answer (0) whenever kiln.world cannot give one, never an exception and never a wait.</summary>
internal sealed class WorldIncarnationStamps : IEntityIncarnationSource
{
    internal static readonly WorldIncarnationStamps Instance = new();

    /// <summary>The ledger's capability row (lifetime.cpp kRow).</summary>
    internal const string Capability = "world.entity_incarnation";

    /// <summary>Opens per answer: the first and up to three more while the open says Unreadable (the ledger busy through
    /// its own 1,024 tries, or the entity moved during the read) or Stale (the generation moved between the open's two
    /// reads). Bounded, no sleep: the tick never waits here.</summary>
    internal const int Tries = 4;

    /// <summary>One open of the server world's entity: its status, the id it names, the world session and the generation
    /// (the incarnation once the ledger runs).</summary>
    internal readonly record struct Opened(ReadStatus Status, EntityId Id, ulong Session, uint Generation);

    // ---- seams (the defaults are the game) ----
    /// <summary>Both rows on: the ledger covers the server world (without it the open's generation is the engine field,
    /// the parent id, never an incarnation) and kiln.world's reads work on this build.</summary>
    internal Func<bool> Covered = static () => Capabilities.Is(Capability) && Capabilities.Is(WorldConcurrent.Capability);

    /// <summary>Opens the entity in the given world under the reader owner.</summary>
    internal Func<WorldKind, EntityId, Opened> Open;

    /// <summary>The server world's session now (kiln.world's context, no incarnation needed); 0 when it cannot tell.</summary>
    internal Func<ulong> ServerSession = static () => WorldConcurrent.ServerSessionForService();

    private ulong _reader;
    private long _readerBinding;

    internal WorldIncarnationStamps() => Open = OpenInGame;

    public ulong StampOf(EntityId entity)
    {
        if (entity.IsNone) return 0;
        try
        {
            if (!Covered()) return 0;
            for (var attempt = 0; attempt < Tries; attempt++)
            {
                var o = Open(WorldKind.Server, entity);
                switch (o.Status)
                {
                    case ReadStatus.Ok:
                        // generation 0: the id has no incarnation (born before the hooks, forgotten, or the ledger stopped)
                        return o.Id == entity && o.Session != 0 && o.Generation != 0
                            ? IdentitySources.IncarnationStamp(o.Session, o.Generation) : 0;
                    case ReadStatus.Unreadable or ReadStatus.Stale:
                        continue;  // no answer this time, never another entity: ask again
                    default:
                        return 0;  // Absent, Unavailable (no server world, no exact profile), anything else
                }
            }
            return 0;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return 0;  // kiln.world refused the read: no answer, as before 1.0
        }
    }

    public ulong Session()
    {
        try
        {
            return ServerSession();
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return 0;
        }
    }

    // Kiln.World's own reader: EntityRef has no calling mod to own the open (as Kiln.Taming's), one per capability binding.
    private Opened OpenInGame(WorldKind world, EntityId entity)
    {
        var binding = Capabilities.CurrentBinding.Epoch;
        if (_reader == 0 || _readerBinding != binding)
        {
            _reader = Backend.Current.OwnerCreate("kiln.world.entity_ref");
            _readerBinding = binding;
            if (_reader == 0) return new(ReadStatus.Unavailable, entity, 0, 0);
        }
        var read = WorldConcurrent.OpenForService(_reader, entity, world);
        return read.IsOk && !read.Value.IsNone
            ? new(ReadStatus.Ok, read.Value.Id, read.Value.Session, read.Value.Generation)
            : new(read.IsOk ? ReadStatus.Absent : read.Status, entity, 0, 0);
    }
}
