// SPDX-License-Identifier: MIT
// taming.native_bait switched on (owner, December 20: on everywhere, KILNX002 kept). NativeTaming.PlaceBait runs for any
// server mod wherever a server world runs in this process, a dedicated server's or a world a game client hosts, with no
// lab mod and no lab file. A process without one (a game client in the main menu or joined to another machine's world)
// refuses with the row's exception before it reads or spawns anything. A hosted world that closes ends its pending baits,
// untouched from the menu's thread. Nothing is stubbed between the row and the call: the row is Kiln.Taming's own report
// over a made-up process (sigdb features, kiln.creatures' table, kiln.client's session), and PlaceBait reads it.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Xunit;

namespace Kiln.TamingTests;

[Collection("TamingCaps")]
public sealed unsafe class NativeBaitSwitchOnTests : IDisposable
{
    private static readonly EntityId Dog = new(2042);
    private const byte Idle = 3;
    // kiln_client.h KilnClientState: side 0 a server, 1 a game client; session 0 the menu, 1 dedicated, 2 hosting, 3 joined
    private const uint ServerSide = 0, ClientSide = 1, Menu = 0, Dedicated = 1, Hosting = 2, Joined = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct ClientTable
    {
        public uint Size, Version;
        public delegate* unmanaged[Cdecl]<uint*, int> State;
    }

    private static uint s_side, s_session;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int State(uint* s)
    {
        s[1] = s_side;
        s[2] = s_session;
        return 0;
    }

    // The process: the thread that runs the mods now (IsTickThread) is the server world's or not, as on a game client
    // (its menu's UI thread, a joined game's main thread) or a dedicated server (always).
    private sealed class Process : IKilnBackend
    {
        public readonly Dictionary<string, nint> Tables = new();
        public string Version => "test";
        public bool IsTickThread => true;
        public bool OnServerWorldThread { get; set; } = true;
        public bool HasFeature(string name) => name is "taming.native" or "world.entity_incarnation" or "world.ecs_read"
            or "spawn.create" or "spawn.destroy" or "world.find";
        public nint Service(string name, uint minVersion) => Tables.TryGetValue(name, out var t) ? t : 0;
        public void Log(ulong owner, LogLevel level, string text) { }
    }

    private readonly NativeTamingTests.FakeWorld _w = new();
    private readonly IKilnBackend _was = Kiln.Backend.Current;
    private readonly ServerPhase _phase = Lifecycle.Phase;
    private readonly Process _process = new();
    private readonly ClientTable* _client;
    private readonly ServiceHeader* _creatures;
    private readonly List<string> _said = new();
    private ModContext? _mod;

    public NativeBaitSwitchOnTests()
    {
        _client = (ClientTable*)NativeMemory.AllocZeroed((nuint)sizeof(ClientTable));
        _client->Size = (uint)sizeof(ClientTable);
        _client->Version = 1;
        _client->State = &State;
        _creatures = (ServiceHeader*)NativeMemory.AllocZeroed((nuint)sizeof(ServiceHeader));
        _creatures->Size = (uint)sizeof(ServiceHeader);
        _creatures->Version = 1;
        _process.Tables["kiln.client"] = (nint)_client;
        _process.Tables["kiln.creatures"] = (nint)_creatures;   // taming.native is not lowered for a missing kiln.creatures
        Kiln.Backend.Current = _process;
        NativeTamingRuntime.Reset();
        NativeTamingTests.InstallLayouts();
        NativeTamingRuntime.World = _w;
        NativeTamingRuntime.Sink = _ => { };
        NativeTamingRuntime.Listening = () => false;   // the bait watch runs whether anyone listens to the events or not
        NativeBaitRuntime.Owner = () => _mod;
        NativeBaitRuntime.Epoch = () => 1;
        NativeBaitRuntime.Say = (_, line) => _said.Add(line);
        _w.AddDog(Dog);
        _w.Set(Dog, Idle);
    }

    public void Dispose()
    {
        NativeTamingRuntime.Reset();
        Lifecycle.Phase = _phase;
        Kiln.Backend.Current = _was;
        NativeMemory.Free(_client);
        NativeMemory.Free(_creatures);
    }

    private static ModContext Mod(string id, ModSide side) => new(new ModInfo(id, id, "1", ".") { Side = side }, null!, ".") { Owner = 77 };

    // Where this process is: the lifecycle, whether the mods' thread is the server world's, and kiln.client's answer. Kiln's
    // rows follow the session every 25 steps of the service tick; here they are reported again at once.
    private void Here(ServerPhase phase, bool serverThread, uint side, uint session)
    {
        Lifecycle.Phase = phase;
        _process.OnServerWorldThread = serverThread;
        (s_side, s_session) = (side, session);
        TamingCaps.Rows.Refresh();
    }

    // The production path: any server mod (not the lab mod, no lab file), on a dedicated server and on a game client that
    // hosts the world (Game.IsHost), with the server world's thread running the mods. The bait counts once the animal's own
    // sensor names it, as everywhere.
    [Theory]
    [InlineData(false, "some-mod", ModSide.Server)]
    [InlineData(false, "another-mod", ModSide.Both)]
    [InlineData(true, "some-mod", ModSide.Server)]
    [InlineData(true, "another-mod", ModSide.Both)]
    public void Any_server_mod_places_a_bait_where_a_server_world_runs_dedicated_or_hosted(bool hosted, string id, ModSide side)
    {
        _mod = Mod(id, side);
        if (hosted) Here(ServerPhase.Running, serverThread: true, ClientSide, Hosting);
        else Here(ServerPhase.Running, serverThread: true, ServerSide, Dedicated);
        Assert.Equal(hosted, Game.IsHost);
        Assert.Equal(CapabilityState.Available, Capabilities.Get(NativeTaming.BaitCapability).State);

        var placed = NativeTaming.PlaceBait(Dog);
        Assert.Single(_w.Spawned);
        Assert.False(placed.IsCompleted);                           // placed is not sensed
        _w.Set(Dog, Idle, bait: 9001);                              // the game's own sensor chose exactly this entity
        NativeTamingRuntime.Tick(5);
        Assert.True(placed.IsCompletedSuccessfully);
        Assert.Equal(new EntityId(9001), placed.Result);
        Assert.Empty(_w.Destroyed);
    }

    // No server world here: a game client in the main menu or joined to another machine's world (Kiln runs the mods on its
    // UI or main thread there, where kiln.spawn answers WRONG_THREAD), and a host's main thread after its world stopped
    // stepping, before Kiln noticed. PlaceBait throws the row's exception with its reason, and reads and spawns nothing.
    [Theory]
    [InlineData(ServerPhase.Idle, false, ClientSide, Menu)]
    [InlineData(ServerPhase.Idle, false, ClientSide, Joined)]
    [InlineData(ServerPhase.Running, false, ClientSide, Hosting)]
    public void Without_a_server_world_here_placement_refuses_cleanly_and_touches_nothing(ServerPhase phase, bool serverThread, uint side, uint session)
    {
        _mod = Mod("another-mod", ModSide.Both);
        Here(phase, serverThread, side, session);
        var e = Assert.Throws<KilnUnavailableException>(() => { _ = NativeTaming.PlaceBait(Dog); });
        Assert.Equal(NativeTaming.BaitCapability, e.Capability);
        Assert.Contains("no server world runs here", e.Message);
        Assert.Empty(_w.Spawned);
        Assert.Empty(_w.GroundAsked);
        Assert.Equal(0, _w.FieldReads);                             // not even the animal was read
        if (phase != ServerPhase.Running)
        {
            var row = Capabilities.Get(NativeTaming.BaitCapability);
            Assert.Equal((CapabilityState.Pending, CapabilityReason.Session), (row.State, row.Reason));
        }
    }

    // A hosted world closes while a both-side mod's placement is pending: the mod stays loaded and Kiln's tick runs on from
    // the main menu's UI thread. The placement ends as none there without one read or destroy: the world and its transient
    // bait are gone, and kiln.world and kiln.spawn would answer WRONG_THREAD.
    [Fact]
    public void A_hosted_world_that_closes_ends_its_pending_baits_without_touching_anything_from_the_menu()
    {
        _mod = Mod("another-mod", ModSide.Both);
        Here(ServerPhase.Running, serverThread: true, ClientSide, Hosting);
        var placed = NativeTaming.PlaceBait(Dog);
        Assert.False(placed.IsCompleted);

        Here(ServerPhase.Idle, serverThread: false, ClientSide, Menu);
        _w.FailLookup = true;                                       // any identity read off the world's thread fails
        _w.DestroyThrows = new InvalidOperationException("WRONG_THREAD");
        for (ulong step = 5; step <= 50; step += 5) NativeTamingRuntime.Tick(step);
        Assert.True(placed.IsCompletedSuccessfully);
        Assert.True(placed.Result.IsNone);
        Assert.Empty(_w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
        Assert.Contains(_said, s => s.StartsWith("WorldEnded"));
        Assert.DoesNotContain(_said, s => s.Contains("Cleanup pending"));
    }

    // The game's stop event runs on the hosted world's own thread with the world intact (ServerStopping, then the server
    // mods unload): a pending bait of the unloading mod is removed there, as on a dedicated server.
    [Fact]
    public void At_the_stop_event_a_server_mod_s_pending_bait_is_removed_on_the_world_s_own_thread()
    {
        _mod = Mod("some-mod", ModSide.Server);
        Here(ServerPhase.Running, serverThread: true, ClientSide, Hosting);
        var placed = NativeTaming.PlaceBait(Dog);
        Lifecycle.Phase = ServerPhase.Stopping;                     // the stop event, on the server world's thread
        NativeBaitRuntime.Retire(_mod!);                             // the mod's unload (ModContext.Retiring)
        Assert.True(placed.Result.IsNone);
        Assert.Equal([new EntityId(9001)], _w.Destroyed);
        Assert.Equal(0, NativeBaitRuntime.Count);
    }
}
