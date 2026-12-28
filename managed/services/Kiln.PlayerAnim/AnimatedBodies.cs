// SPDX-License-Identifier: MIT
// Room for the bodies the game animates (kiln.bodies, native/services/build/body_store.cpp).
using System.Text;
using System.Text.Json;

namespace Kiln;

/// <summary>What Kiln does with the stores of animated bodies in this process.</summary>
public enum AnimatedBodyRoom
{
    /// <summary>No mod currently requests growth for new worlds. A watched store stays watched until it closes.</summary>
    Game = 0,
    /// <summary>A store made from now on gets more memory when it is full, while the machine has some to spare.</summary>
    Grows = 1,
    /// <summary>Off: <see cref="AnimatedBodies.OffReason"/> says why.</summary>
    Off = 2,
}

/// <summary>One world's store of animated bodies, at the moment it was read.</summary>
/// <param name="Bodies">The bodies in it: players, creatures and villagers near enough to a player to be animated.</param>
/// <param name="Places">How many bodies it has places for: 2,048 (8 in <see cref="WorldKind.Prediction"/>), or more with
/// <c>limits.animatedBodies</c>. The game doesn't animate a body without a place.</param>
/// <param name="GameBytes">The game's own size of it: 44 MiB in <see cref="WorldKind.Server"/>, 25 MiB in
/// <see cref="WorldKind.Client"/>, 16 MiB in <see cref="WorldKind.Prediction"/>.</param>
/// <param name="RoomBytes">Its size now, with what Kiln added.</param>
/// <param name="UsedBytes">What is in use, with the places' own records (4,048 bytes a place).</param>
/// <param name="PeakBytes">Peak use including the space check for additional places at creation.</param>
/// <param name="AskedBytes">The <c>limits.animatedBodyMemory</c> target when the store opened, or zero.</param>
/// <param name="SpareBytes">Estimated memory available for growth, cached for up to two seconds.</param>
/// <param name="AddedPieces">How many pieces of memory Kiln added.</param>
/// <param name="Refused">Failed allocation requests since creation. One body can make several requests.</param>
public sealed record AnimatedBodyStore(int Bodies, int Places, long GameBytes, long RoomBytes, long UsedBytes, long PeakBytes,
    long AskedBytes, long SpareBytes, int AddedPieces, int Refused);

/// <summary>The bodies of one world on one animation graph.</summary>
/// <param name="Graph">The animation graph's GUID; <see cref="PlayerAnimStates.AnimationGraph"/> says whose it is.</param>
/// <param name="Count">How many bodies are on it.</param>
/// <param name="Bytes">What they take together, beside their places.</param>
/// <param name="LargestBytes">What the largest of them takes.</param>
public sealed record AnimatedBodyKind(Guid Graph, int Count, long Bytes, long LargestBytes)
{
    /// <summary>What one of them takes on average.</summary>
    public long BytesEach => Count > 0 ? Bytes / Count : 0;
}

/// <summary>A mod whose player states, villager states or animation graph made Kiln watch the stores.</summary>
/// <param name="Mod">The mod's id.</param>
/// <param name="What">What it brings, in plain words, such as <c>12 player states</c>.</param>
/// <param name="Graph">The animation graph they are in.</param>
public sealed record AnimatedBodySource(string Mod, string What, Guid Graph);

/// <summary>Room for the bodies the game animates, and what is in it (since 1.0). Each world keeps its animated bodies in one
/// store. When a mod provides player or villager states, an animation graph or a higher limit, Kiln can grow new stores.
/// Extra places cost memory at creation. A failed allocation can stop animation or end the game. Each process has its own
/// stores. Growth has only been tested outside the game.
/// Capability: <c>build.body_store_dynamic</c>. Guide: <c>docs/kiln/modding/animations.md</c>.</summary>
/// <example><code>
/// if (AnimatedBodies.Read(WorldKind.Server) is { } store)
///     Log.Info($"{store.Bodies} bodies, {store.UsedBytes >> 20} of {store.RoomBytes >> 20} MiB");
/// </code></example>
public static unsafe class AnimatedBodies
{
    /// <summary>The capability this class answers for.</summary>
    internal const string Capability = "build.body_store_dynamic";

    private const int Ok = 0, BufferTooSmall = 5;

    private static BodiesNative.Table* _table;
    private static BodiesNative.Table* T => _table != null ? _table : (_table = BodiesNative.Get());

    /// <summary>True when the native service <c>kiln.bodies</c> is here.</summary>
    [AnyThread]
    public static bool Available => T != null;

    /// <summary>What Kiln does with the stores here: <see cref="AnimatedBodyRoom.Off"/> without the service.</summary>
    [AnyThread]
    public static AnimatedBodyRoom Room
    {
        get
        {
            var t = T;
            if (t == null) return AnimatedBodyRoom.Off;
            var s = t->State();
            return s is >= 0 and <= (int)AnimatedBodyRoom.Off ? (AnimatedBodyRoom)s : AnimatedBodyRoom.Off;
        }
    }

    /// <summary>Why <see cref="Room"/> is <see cref="AnimatedBodyRoom.Off"/>, in plain words; empty otherwise.</summary>
    [AnyThread]
    public static string OffReason
    {
        get
        {
            var t = T;
            return t == null ? "kiln.bodies is not here (an older Kiln, or not a game)" : Text(t->Why);
        }
    }

    /// <summary>The watched store of <paramref name="world"/>. Returns null if the store is missing, closed or unwatched.
    /// A late request affects the next world. A dedicated server has <see cref="WorldKind.Server"/> alone, a joined player
    /// the other two and a hosting player all three.</summary>
    /// <param name="world">Which world's store.</param>
    [AnyThread]
    public static AnimatedBodyStore? Read(WorldKind world)
    {
        var t = T;
        if (t == null || !IsWorld(world)) return null;
        BodiesNative.Store s = default;
        s.Size = (uint)sizeof(BodiesNative.Store);
        if (t->ReadStore((uint)world, &s) != Ok || s.Open == 0) return null;
        return new AnimatedBodyStore((int)s.Bodies, (int)s.Places, (long)s.GameBytes, (long)s.RoomBytes, (long)s.UsedBytes,
            (long)s.PeakBytes, (long)s.AskedBytes, (long)s.SpareBytes, (int)s.AddedPieces, (int)s.Refused);
    }

    /// <summary>Estimated use by animation graph, largest share first. Reads every occupied record. Changes during
    /// the read may affect counts. Returns an empty list if the world cannot be read.</summary>
    /// <param name="world">Which world's store.</param>
    [AnyThread]
    public static IReadOnlyList<AnimatedBodyKind> Kinds(WorldKind world)
    {
        var t = T;
        if (t == null || !IsWorld(world)) return [];
        uint capacity = 64;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var rows = new BodiesNative.Kind[capacity];
            rows[0].Size = (uint)sizeof(BodiesNative.Kind);
            uint count = 0;
            int rc;
            fixed (BodiesNative.Kind* p = rows) rc = t->Kinds((uint)world, p, capacity, &count);
            if (rc != Ok) return [];
            if (count > capacity)  // more graphs than asked for: once more with room for all of them
            {
                capacity = Math.Min(count, 65536);
                continue;
            }
            var kinds = new AnimatedBodyKind[count];
            for (var i = 0; i < kinds.Length; i++)
                fixed (byte* g = rows[i].Graph)
                    kinds[i] = new AnimatedBodyKind(new Guid(new ReadOnlySpan<byte>(g, 16)), (int)rows[i].Count, (long)rows[i].Bytes,
                        (long)rows[i].LargestBytes);
            return kinds;
        }
        return [];
    }

    /// <summary>Current requests from player states, villager states and animation graphs. Excludes limits edits.</summary>
    [AnyThread]
    public static IReadOnlyList<AnimatedBodySource> Sources()
    {
        var t = T;
        if (t == null) return [];
        try
        {
            using var doc = JsonDocument.Parse(Text(t->SourcesJson));
            var list = new List<AnimatedBodySource>();
            foreach (var e in doc.RootElement.EnumerateArray())
                if (Guid.TryParse(e.GetProperty("graph").GetString(), out var graph))
                    list.Add(new AnimatedBodySource(e.GetProperty("mod").GetString() ?? "", e.GetProperty("what").GetString() ?? "", graph));
            return list;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return [];  // no answer
        }
    }

    private static bool IsWorld(WorldKind world) => world is WorldKind.Server or WorldKind.Prediction or WorldKind.Client;

    private static string Text(delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> read)
    {
        nuint capacity = 1024;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var bytes = new byte[capacity];
            nuint len = 0;
            int rc;
            fixed (byte* p = bytes) rc = read(p, capacity, &len);
            if (rc == Ok) return Encoding.UTF8.GetString(bytes, 0, (int)Math.Min(len, capacity));
            if (rc != BufferTooSmall || len <= capacity || len > 16u << 20) return "";
            capacity = len + 256;
        }
        return "";
    }
}
