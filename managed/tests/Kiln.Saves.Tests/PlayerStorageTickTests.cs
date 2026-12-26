// SPDX-License-Identifier: MIT
// kiln#436, second half: CharacterSync's own service tick, with players and connections as it reads them.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace Kiln;

public sealed partial class PlayerStorageStoreTests
{
    /// <summary>A server at 60 steps a second whose players and connections a test chooses. Stands in for kiln.players and
    /// kiln.characters: only the calls the tick makes (layouts: kiln_players.h, kiln_characters.h).</summary>
    private sealed unsafe class Ticking : IDisposable
    {
        /// <summary>Who is in game: entity to character.</summary>
        private static readonly SortedDictionary<uint, Guid> InGame = [];
        private static readonly nint* PlayersTable = (nint*)NativeMemory.AllocZeroed(256), CharactersTable = (nint*)NativeMemory.AllocZeroed(256);
        private static ulong _scans;

        private readonly InstanceHarness _h = new();
        private readonly HostedSession _paths = new();  // Kiln's folder and the started flag; its own session goes at once
        private readonly IKilnBackend _backend = Backend.Current;
        private readonly Func<TimeSpan> _clock = CharacterSync.Clock;
        private readonly Func<NetPeer, CharHello, bool> _hello = CharacterSync.HelloSender;
        private readonly Func<NetPeer, CharUpdate, bool> _update = CharacterSync.UpdateSender;
        private readonly ServerPhase _phase = Lifecycle.Phase;
        private readonly TickHandler _tick = typeof(CharacterSync).GetMethod("Tick", Hidden)!.CreateDelegate<TickHandler>();
        private readonly NetChannel _channel = (NetChannel)Activator.CreateInstance(typeof(NetChannel), Hidden, null, ["kiln:character", "1", false, null, 256 * 1024], null)!;
        private readonly List<NetPeer> _peers = [];
        private long _steps;

        internal readonly Tap Log = new();
        internal readonly Persist Native = new() { JoinWitness = "server" };
        internal readonly List<(double At, uint Peer, Guid Character)> Hellos = [];
        internal readonly List<(uint Peer, CharUpdate Update)> Updates = [];

        private static System.Reflection.FieldInfo Of(Type type, string name) => type.GetField(name, Hidden)!;
        private static readonly Type Engine = typeof(NetPeer).Assembly.GetType("Kiln.NetEngine")!;

        internal Ticking()
        {
            HostedSession.Sessions.Clear();
            InGame.Clear();
            PlayersTable[1] = (nint)(delegate* unmanaged[Cdecl]<byte*, int>)&Status;
            PlayersTable[2] = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, uint, uint*, int>)&List;
            PlayersTable[3] = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, int>)&Get;
            CharactersTable[1] = (nint)(delegate* unmanaged[Cdecl]<uint*, int>)&CharacterStatus;
            CharactersTable[2] = (nint)(delegate* unmanaged[Cdecl]<uint, byte*, int>)&ByHandle;
            Table(typeof(Players), (nint)PlayersTable);
            Table(typeof(PlayerCharacters), (nint)CharactersTable);
            _channel.RegisterJson<CharResult>();
            Of(typeof(CharacterSync), "_channel").SetValue(null, _channel);
            Backend.Current = Log;
            Lifecycle.Phase = ServerPhase.Running;
            CharacterSync.Clock = () => TimeSpan.FromHours(1) + TimeSpan.FromSeconds(Seconds);
            CharacterSync.HelloSender = (peer, hello) =>
            {
                Hellos.Add((Seconds, peer.Id, hello.Character));
                return true;
            };
            CharacterSync.UpdateSender = (peer, update) =>
            {
                Updates.Add((peer.Id, update));
                return true;
            };
            InstanceHarness.Store.Storage.Native = Native;
        }

        private static void Table(Type type, nint table)
        {
            var field = Of(type, "_table");
            field.SetValue(null, System.Reflection.Pointer.Box((void*)table, field.FieldType));
            Of(type, "_looked").SetValue(null, table != 0);
        }

        internal double Seconds => _steps / 60.0;

        internal void Run(double seconds)
        {
            for (var end = _steps + (long)Math.Round(seconds * 60); _steps < end;)
            {
                _steps++;
                _tick(default);
            }
        }

        /// <summary>A player with Kiln is in game with <paramref name="character"/> on a connection of their own.</summary>
        internal void Join(uint entity, Guid character, uint peer)
        {
            InGame[entity] = character;
            _peers.RemoveAll(p => p.Player.Value == entity);
            var p = (NetPeer)Activator.CreateInstance(typeof(NetPeer), Hidden, null, [peer], null)!;
            typeof(NetPeer).GetProperty("State")!.SetValue(p, NetPeerState.Ready);
            typeof(NetPeer).GetProperty("Player")!.SetValue(p, new EntityId(entity));
            Of(typeof(NetPeer), "Channels").SetValue(p, new Dictionary<string, ushort> { ["kiln:character"] = 1 });
            _peers.Add(p);
            Connected();
        }

        internal NetPeer PeerOf(uint entity) => _peers.Single(p => p.Player.Value == entity);

        internal void Leave(uint entity)
        {
            InGame.Remove(entity);
            _peers.RemoveAll(p => p.Player.Value == entity);
            Connected();
        }

        private void Connected() => Of(Engine, "_serverSnapshot").SetValue(null, _peers.ToArray());

        /// <summary>What the player's game answers a hello with.</summary>
        internal void Offer(NetPeer from, Guid character, long revision, PlayerStorageDocument storage)
        {
            var ctx = Activator.CreateInstance(typeof(NetContext), Hidden, null, [_channel, from, NetDirection.ToServer], null)!;
            var mods = new Dictionary<string, Dictionary<string, JsonElement>>
            {
                ["kiln-items"] = new() { ["storage"] = JsonDocument.Parse(storage.Write(8)).RootElement },
            };
            typeof(CharacterSync).GetMethod("OnOffer", Hidden)!.Invoke(null, [new CharOffer(character, revision, mods), ctx]);
        }

        internal void Save(uint number, string witness, int item)
        {
            Native.Frozen = new(witness, Holds(item));
            CharacterSync.OnWorldSaving(SaveReason.Request);  // as at the game's saving and world-written events
            _h.Save(number);
            CharacterSync.OnWorldSaving(SaveReason.Request);
        }

        public void Dispose()
        {
            Table(typeof(Players), 0);
            Table(typeof(PlayerCharacters), 0);
            _peers.Clear();
            Connected();
            Of(typeof(CharacterSync), "_channel").SetValue(null, null);
            ((System.Collections.IList)Of(typeof(CharacterSync), "Leaving").GetValue(null)!).Clear();
            Lifecycle.Phase = _phase;
            Backend.Current = _backend;
            CharacterSync.Clock = _clock;
            CharacterSync.HelloSender = _hello;
            CharacterSync.UpdateSender = _update;
            InstanceHarness.Store.Storage.Native = null;
            _paths.Dispose();
            _h.Dispose();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Status(byte* status)
        {
            ((uint*)status)[1] = 1;                    // Source: the game's records
            ((uint*)status)[5] = (uint)InGame.Count;   // InGame
            ((ulong*)status)[5] = ++_scans;            // Scans: every read is a new one, so no list is remembered
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int List(uint flags, byte* rows, uint capacity, uint* count)
        {
            *count = (uint)InGame.Count;
            var i = 0;
            foreach (var id in InGame.Keys) Fill(rows + 224 * i++, id);
            return 0;
        }

        private static void Fill(byte* player, uint id)
        {
            var row = (uint*)player;
            (row[1], row[2], row[3], row[7]) = (id, id - 1, 2, 64 + id);  // Entity, Slot, State: in game, Handle
            ((ulong*)row)[5] = 1;                                         // AccountId
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int Get(uint entity, byte* player)
        {
            if (!InGame.ContainsKey(entity)) return 2;  // not found
            Fill(player, entity);
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int CharacterStatus(uint* status)
        {
            (status[1], status[2]) = (Ids ? 1u : 0u, 1);  // Resolved, Records
            return 0;
        }

        /// <summary>The build has character ids (a player's own can still be on its way: <see cref="Guid.Empty"/>).</summary>
        internal static bool Ids = true;

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ByHandle(uint handle, byte* info)
        {
            if (!InGame.TryGetValue(handle - 64, out var character)) return 1;
            character.TryWriteBytes(new Span<byte>(info + 24, 16));
            return 0;
        }
    }

    // ---- the service tick ----

    [Fact]
    public void The_tick_of_a_server_at_sixty_steps_a_second_asks_until_the_late_offer_and_then_updates_the_copy()
    {
        using var t = new Ticking();
        var who = PlayerStorageDocumentTests.Character;
        InstanceHarness.Store.GetBundleRaw(PlayerStorageStore.Prefix + new CharacterKey(1, who).Text, "kiln-items").Keys["storage"] =
            new WorldStore.Slot { Json = Copy("server", 10, item: 7).Write(32) };
        t.Join(1, who, peer: 7);
        t.Run(80);
        Assert.All(t.Hellos, h => Assert.Equal((7u, who), (h.Peer, h.Character)));
        var at = t.Hellos.Select(h => h.At).ToList();
        Assert.Equal(5, at.Count(s => s < 15.5));                              // every three seconds in the window
        Assert.InRange(at[5] - at[4], 30, 30.5);                               // then every thirty
        Assert.InRange(at[6] - at[5], 30, 30.5);
        Assert.Equal(7, at.Count);
        Assert.Equal(7, ItemIn(t.Native.Restored!));                           // decided without the offer
        t.Save(1, "played", item: 8);
        Assert.Empty(t.Updates);

        t.Offer(t.PeerOf(1), who, 4, Copy("server", 10, item: 7));
        t.Run(400);
        Assert.Equal(7, t.Hellos.Count);
        Assert.Empty(t.Updates);                                               // nothing before the next world save
        t.Save(2, "played", item: 8);
        var update = Assert.Single(t.Updates.Select(u => u.Update.Revision).Distinct());
        Assert.Equal(4, update);                                               // newer than this server's: it keeps its number
        Assert.Equal(8, ItemIn(System.Text.Json.Nodes.JsonNode.Parse(
            t.Updates[^1].Update.Changes["kiln-items"]["storage"]!.Value.GetRawText())!["current"]!["storages"]!));
    }

    private static int ItemIn(System.Text.Json.Nodes.JsonNode bags) =>
        System.Text.Json.Nodes.JsonNode.Parse(bags.ToJsonString())!["mod:bag"]!["records"]![0]!["item"]!.GetValue<int>();

    [Fact]
    public void Nothing_of_the_last_visits_storage_goes_out_before_this_ones_join()
    {
        using var t = new Ticking();
        var who = PlayerStorageDocumentTests.Character;
        t.Join(1, who, peer: 7);
        t.Run(1);
        t.Offer(t.PeerOf(1), who, 1, Copy("server", 10, item: 7));
        t.Save(1, "played", item: 8);
        Assert.Contains(t.Updates, u => u.Update.Changes.ContainsKey("kiln-items"));
        t.Leave(1);
        t.Run(1);
        var before = t.Updates.Count;

        // Back from elsewhere with other storage; the game has not read their inventory yet, so the join waits.
        t.Native.JoinWitness = null!;
        t.Join(1, who, peer: 8);
        t.Run(1);
        t.Offer(t.PeerOf(1), who, 1, Copy("elsewhere", 99, item: 5));
        Assert.DoesNotContain(t.Updates.Skip(before), u => u.Update.Changes.ContainsKey("kiln-items"));
        t.Native.JoinWitness = "elsewhere";
        t.Run(1);
        Assert.Equal(5, ItemIn(t.Native.Restored!));
    }

    [Fact]
    public void The_tick_forgets_a_leaver_who_joins_again_and_asks_each_visit_for_its_own_offer()
    {
        using var t = new Ticking();
        var who = PlayerStorageDocumentTests.Character;
        t.Join(1, who, peer: 7);
        t.Run(1);
        var old = t.PeerOf(1);
        t.Offer(old, who, 4, Copy("server", 10, item: 7));
        t.Save(1, "played", item: 8);
        Assert.NotEmpty(t.Updates);

        t.Leave(1);
        t.Run(1);
        Assert.Single(t.Log.With(" left;"));
        t.Offer(old, who, 4, Copy("server", 10, item: 7));                     // an answer that crossed the leave
        t.Join(1, who, peer: 8);
        var (hellos, updates) = (t.Hellos.Count, t.Updates.Count);
        t.Run(4);
        Assert.Single(t.Log.With("no acknowledgement"));                       // the visit before is closed for good
        Assert.Equal(hellos + 2, t.Hellos.Count);                              // its answer did not count for this one
        Assert.All(t.Hellos.Skip(hellos), h => Assert.Equal(8u, h.Peer));
        t.Save(2, "more", item: 6);
        Assert.Equal(updates, t.Updates.Count);                                // nothing goes to a game that offered nothing

        // Another character on the same connection and entity: its own visit. The first one's answer is not taken.
        var other = Guid.Parse("00000000-0000-4000-8000-000000000436");
        t.Join(1, other, peer: 8);
        hellos = t.Hellos.Count;
        t.Run(1);
        t.Offer(t.PeerOf(1), who, 4, Copy("server", 10, item: 7));
        t.Run(3);
        Assert.Equal([other, other], t.Hellos.Skip(hellos).Select(h => h.Character));
        Assert.Equal(updates, t.Updates.Count);
    }
}
