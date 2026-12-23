// SPDX-License-Identifier: MIT
// A whole refresh of kiln.AimPoint's cache without a game: a fake kiln.world table (the creatures, their places, which
// calls were made) under the real Kiln.World, and one player with a fixed camera and fixed voxel rays. The table's
// functions and the reads allocate nothing, so the bytes a step allocates are the cache's own and Kiln.World's.
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.AbilitiesTests;

/// <summary>Never beside another test: it puts its own backend and kiln.world table in place (both the process's).</summary>
[CollectionDefinition("aim step", DisableParallelization = true)]
public sealed class AimStepCollection;

internal sealed unsafe class AimStepWorld : IDisposable
{
    private sealed class FakeBackend(nint world) : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => true;
        public bool OnServerWorldThread => true;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) => Lines.Add(text);
        public nint Service(string name, uint minVersion) => name == WorldNative.Name ? world : 0;
    }

    internal const uint Caster = 1;

    // the table's functions are static: the world they answer for is the one test's that runs
    private static readonly Dictionary<uint, WorldPosition> Entities = [];
    private static uint _faction, _health;
    private static readonly WorldNative.Table* Table = Create();
    internal static int Finds, Places, Lookups;
    /// <summary>What the world's find answers instead of its creatures (0: them).</summary>
    internal static int FindRefuses;
    internal static readonly List<string> Lines = [];
    /// <summary>Which world of this process runs.</summary>
    internal static long Session;

    private readonly IKilnBackend _saved = Backend.Current;
    private readonly bool _auto = AimCache.AutoStart;
    private readonly Func<EntityId, AimBody?>? _bodyOf = AimEntities.BodyOf;
    private ulong _step;
    internal long Now = 100_000;

    internal static readonly Player Person = new() { Entity = new EntityId(Caster), State = PlayerState.InGame };
    private static readonly Player[] People = [Person];
    // the camera 4 m behind the chest, level, looking +Z
    private static readonly PlayerAim Camera = new(new WorldPosition(0, 1.5, -4), Vector3.UnitZ, Quaternion.Identity, 4, 1, default);
    private static readonly VoxelRayResult Miss = new(true, null, null);
    private static readonly VoxelRayResult Floor = new(true, null, new VoxelRayHit(new WorldPosition(0, 0, 20), 1.5, 0, 0));

    internal AimStepWorld()
    {
        Entities.Clear();
        Backend.Current = new FakeBackend((nint)Table);
        WorldNative.Reset();
        _faction = World.ComponentHash("Faction");
        _health = World.ComponentHash("Health");
        AimEntities.BodyOf = null;  // the default body for an entity with Health and Faction
        AimCache.AutoStart = false;
        AimCache.Reset();
        AimCache.Clock = () => Now;
        Entities[Caster] = new WorldPosition(0, 0, 0);
        FindRefuses = 0;
        Session = 1;
        Lines.Clear();
        ResetCounts();
    }

    public void Dispose()
    {
        AimCache.Clock = null;
        AimCache.Reset();
        AimCache.AutoStart = _auto;
        AimEntities.BodyOf = _bodyOf;
        Entities.Clear();
        Backend.Current = _saved;
        WorldNative.Reset();
    }

    internal static void ResetCounts() => Finds = Places = Lookups = 0;

    internal static void Set(uint id, WorldPosition at) => Entities[id] = at;

    internal static void Remove(uint id) => Entities.Remove(id);

    /// <summary><paramref name="count"/> creatures (ids from 100) spread evenly over a disc round the player.</summary>
    internal static void Scatter(int count, double radius)
    {
        var random = new Random(1);
        for (var i = 0; i < count; i++)
        {
            var r = radius * Math.Sqrt(random.NextDouble());
            var a = random.NextDouble() * Math.Tau;
            Set((uint)(100 + i), new WorldPosition(r * Math.Sin(a), 0, r * Math.Cos(a)));
        }
    }

    /// <summary>One player standing at the origin; the view meets nothing, every range has ground below its end.</summary>
    internal static AimReads Reads { get; } = new(
        static () => true,
        static () => Session,
        static () => People,
        static _ => Camera,
        static _ => new WorldPosition(0, 0, 0),
        static _ => false,
        static _ => null,
        new AimQueries(static (_, _) => Miss, static _ => Floor, static (_, _, _, _) => null));

    /// <summary>One Pre, 16 ms after the one before.</summary>
    internal void Step()
    {
        Now += 16;
        AimCache.Refresh(++_step, previousPreComplete: true, Reads);
    }

    private static WorldNative.Table* Create()
    {
        var t = (WorldNative.Table*)NativeMemory.AllocZeroed((nuint)sizeof(WorldNative.Table));  // for the process's life
        t->Header.Size = (uint)sizeof(WorldNative.Table);
        t->Header.Version = 1;
        t->Component = &Component;
        t->GetPosition = &GetPosition;
        t->Find = &Find;
        return t;
    }

    private static readonly nint Bytes = (nint)NativeMemory.AllocZeroed(64);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void* Component(uint entity, uint hash, uint* size)
    {
        Lookups++;
        if ((hash != _faction && hash != _health) || !Entities.ContainsKey(entity)) return null;
        *size = 8;
        return (void*)Bytes;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int GetPosition(uint entity, WorldNative.Vec3* into)
    {
        Places++;
        if (!Entities.TryGetValue(entity, out var p)) return WorldNative.NotFound;
        into->X = p.X;
        into->Y = p.Y;
        into->Z = p.Z;
        return WorldNative.Ok;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int Find(uint hash, uint* into, uint capacity, uint* count)
    {
        Finds++;
        if (FindRefuses != 0) return FindRefuses;
        if (hash != _faction) return WorldNative.NotFound;
        *count = (uint)Entities.Count;
        if (capacity < Entities.Count) return WorldNative.BufferTooSmall;
        var n = 0;
        foreach (var kv in Entities) into[n++] = kv.Key;
        return WorldNative.Ok;
    }
}
