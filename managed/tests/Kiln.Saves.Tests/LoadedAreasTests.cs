// SPDX-License-Identifier: MIT
// Which 256 m cells the game keeps loaded for a player (docs/re/entity-lifetime.md, "Area unload"): the distances of its cell
// loader, a hold that needs the same player from one second to the next, and the point it streams around (PlayerFocus, else
// the body).
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Xunit;
using Viewer = Kiln.LoadedAreas.Viewer;

namespace Kiln;

[Collection("entity identity")]
public sealed unsafe class LoadedAreasTests
{
    private static WorldPosition At(double x, double z) => new(x, 300, z);

    private static LoadedAreas Sampled(params Viewer[][] seconds)
    {
        var areas = new LoadedAreas();
        foreach (var viewers in seconds) areas.Sample(viewers);
        return areas;
    }

    [Theory]
    [InlineData(-241, 0, true)]     // 241 m from the corner (0, 0) of the cell that starts there
    [InlineData(-243, 0, false)]    // the game loads it from 242 m on, and may not have it yet
    [InlineData(-170, -170, true)]  // 240 m, across the corner
    [InlineData(-172, -172, false)]
    [InlineData(128, 128, true)]    // its middle
    [InlineData(500, 128, false)]   // 244 m from its east edge
    [InlineData(400, 300, true)]
    public void ACellIsHeldWithin242MetresOfACorner(double x, double z, bool held)
    {
        Assert.Equal(held, Sampled([new Viewer(0, At(x, z))]).HeldSince(At(128, 128), 32) is not null);
    }

    [Fact]
    public void HeightDoesNotCount() =>
        Assert.NotNull(Sampled([new Viewer(0, new WorldPosition(128, 2000, 128))]).HeldSince(At(128, 128), 32));

    [Fact]
    public void AnObjectAtTheEdgeOfItsCellNeedsTheNextCellToo()
    {
        var areas = Sampled([new Viewer(0, At(-200, 100))]);
        Assert.NotNull(areas.HeldSince(At(-20, 100), 0));   // cell (-1, 0)
        Assert.NotNull(areas.HeldSince(At(20, 100), 32));   // (0, 0), whose corner is 224 m away, and (-1, 0)
        Assert.Null(Sampled([new Viewer(0, At(-300, 100))]).HeldSince(At(-20, 100), 32));  // (0, 0) is not held
    }

    [Fact]
    public void AHoldGoesOnWhileOnePlayerOfItStays()
    {
        Viewer a = new(0, At(10, 10)), b = new(1, At(90, 90));
        var areas = Sampled([a], [a, b], [b], [b]);
        Assert.Equal(1, areas.HeldSince(At(128, 128), 32));
        Assert.Equal(4, areas.Turn);
    }

    [Fact]
    public void OnePlayerLeavingAsAnotherComesStartsItAgain()
    {
        Viewer a = new(0, At(10, 10)), b = new(1, At(90, 90));
        var areas = Sampled([a], [a], [b], [b]);  // the game may have begun to unload it between the second and the third
        Assert.Equal(3, areas.HeldSince(At(128, 128), 32));
    }

    [Fact]
    public void ALogoutOrATeleportEndsAHold()
    {
        Viewer here = new(0, At(10, 10)), away = new(0, At(5000, 5000));
        Assert.Null(Sampled([here], [here], []).HeldSince(At(128, 128), 32));
        Assert.Null(Sampled([here], [here], [away]).HeldSince(At(128, 128), 32));
        Assert.Equal(4, Sampled([here], [here], [away], [here]).HeldSince(At(128, 128), 32));
    }

    [Fact]
    public void AResetForgetsEveryHold()
    {
        var areas = Sampled([new Viewer(0, At(10, 10))]);
        areas.Reset();
        Assert.Null(areas.HeldSince(At(128, 128), 32));
        areas.Sample([new Viewer(0, At(10, 10))]);
        Assert.Equal(2, areas.HeldSince(At(128, 128), 32));
    }

    [Fact]
    public void APlaceThatIsNoNumberHoldsNothing() =>
        Assert.Null(Sampled([new Viewer(0, At(double.NaN, 10)), new Viewer(99, At(10, 10))]).HeldSince(At(128, 128), 32));

    // ---- where the game streams the world for a player ----

    [Fact]
    public void AFlyingBuildersAreaIsWhereTheSparkIsNotWhereTheBodyStands()
    {
        using var world = new FakePlayers();
        FakePlayers.Bodies[1] = At(100, 200);      // on foot
        FakePlayers.Bodies[2] = At(100, 200);      // in the building fly mode: the body stays behind
        FakePlayers.Focuses[2] = At(900.5, -40);
        Assert.Equal([new Viewer(0, At(100, 200)), new Viewer(1, At(900.5, -40))], LoadedAreas.ViewersNow());
    }

    [Fact]
    public void APlayerWhoCannotBeReadHoldsNothing()
    {
        using var world = new FakePlayers();
        FakePlayers.Bodies[1] = At(100, 200);
        FakePlayers.Focuses[1] = At(100, 200);
        FakePlayers.FocusSize = 8;  // another layout than the one Kiln reads
        FakePlayers.Bodies[2] = null;
        Assert.Empty(LoadedAreas.ViewersNow());
        world.WithoutWorld();
        Assert.Empty(LoadedAreas.ViewersNow());
    }

    /// <summary>Stands in for kiln.players and kiln.world: only the calls ViewersNow makes (layouts: kiln_players.h, kiln_world.h).</summary>
    private sealed class FakePlayers : IDisposable
    {
        public static readonly SortedDictionary<uint, WorldPosition?> Bodies = [];
        public static readonly Dictionary<uint, WorldPosition> Focuses = [];
        public static uint FocusSize = 24;
        private static readonly nint* Players = (nint*)NativeMemory.AllocZeroed(256), Worlds = (nint*)NativeMemory.AllocZeroed(256);
        private static readonly long* Focus = (long*)NativeMemory.AllocZeroed(24);
        private readonly IKilnBackend _backend = Backend.Current;

        public FakePlayers()
        {
            Bodies.Clear();
            Focuses.Clear();
            FocusSize = 24;
            // after the 8-byte header: Status, List, Get, FindName, FindSteamId, Position
            Players[1] = (nint)(delegate* unmanaged[Cdecl]<byte*, int>)&Status;
            Players[2] = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, uint, uint*, int>)&List;
            Players[6] = (nint)(delegate* unmanaged[Cdecl]<uint, double*, int>)&Position;
            // after the header: twelve program calls, ComponentHash, Component
            Worlds[14] = (nint)(delegate* unmanaged[Cdecl]<uint, uint, uint*, void*>)&Component;
            Set(typeof(Players), "_table", (nint)Players);
            Set(typeof(World).Assembly.GetType("Kiln.WorldNative")!, "_table", (nint)Worlds);
            Backend.Current = new Tick();
        }

        public void WithoutWorld() => Set(typeof(World).Assembly.GetType("Kiln.WorldNative")!, "_table", 0);

        public void Dispose()
        {
            Set(typeof(Players), "_table", 0);
            WithoutWorld();
            Backend.Current = _backend;
        }

        private static void Set(Type type, string field, nint table)
        {
            const BindingFlags statics = BindingFlags.Static | BindingFlags.NonPublic;
            var f = type.GetField(field, statics)!;
            f.SetValue(null, Pointer.Box((void*)table, f.FieldType));
            type.GetField("_looked", statics)!.SetValue(null, true);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Status(byte* status)
        {
            ((uint*)status)[1] = 1;                     // Source: not none
            ((uint*)status)[5] = (uint)Bodies.Count;    // InGame
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int List(uint flags, byte* rows, uint capacity, uint* count)
        {
            *count = (uint)Bodies.Count;
            var i = 0;
            foreach (var id in Bodies.Keys)
            {
                var row = (uint*)(rows + 224 * i++);
                (row[1], row[2], row[3]) = (id, id - 1, 2);  // Entity, Slot, State: in game
            }
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Position(uint entity, double* at)
        {
            if (Bodies.GetValueOrDefault(entity) is not { } body) return 2;
            (at[0], at[1], at[2]) = (body.X, body.Y, body.Z);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void* Component(uint entity, uint hash, uint* size)
        {
            if (hash != 0x6ba7f22a || !Focuses.TryGetValue(entity, out var at)) return null;  // keen::ecs::PlayerFocus
            (Focus[0], Focus[1], Focus[2]) = ((long)(at.X * 4294967296.0), (long)(at.Y * 4294967296.0), (long)(at.Z * 4294967296.0));
            *size = FocusSize;
            return Focus;
        }

        private sealed class Tick : IKilnBackend
        {
            public string Version => "test";
            public bool IsTickThread => true;
            public bool HasFeature(string name) => false;
            public nint Service(string name, uint minVersion) => 0;
            public void Log(ulong owner, LogLevel level, string text) { }
        }
    }
}
