// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln.Blocks.Tests;

/// <summary>Places (since 0.2.0-dev.31.35; Living Legends #35) without a game: the world's global chunk, templates and
/// playable areas in the game's layouts (built here), the place spaces (spheres, turned boxes with offsets, the big dungeons'
/// boxes), the most specific place, the packed orientation, and the watch behind PlaceChangedEvent. With KILN_PLACES_RAW set
/// to a folder of the game's own bytes (chunk1600.bin, scene.bin, templates/&lt;guid&gt;.bin, never committed) it also reads
/// those.</summary>
public sealed class PlacesTests : IDisposable
{
    private const uint Village = 0xb5d01766, Area = 0x7b87ef66, Search = 0xafce0c5f, Dungeon = 0xb824ea45, Unknown = 0x12345678;
    private static readonly Guid TVillage = new("11111111-0000-0000-0000-000000000001"), TArea = new("11111111-0000-0000-0000-000000000002"),
        TSearch = new("11111111-0000-0000-0000-000000000003"), TProp = new("11111111-0000-0000-0000-000000000004"),
        TUnnamed = new("11111111-0000-0000-0000-000000000005"), TOdd = new("11111111-0000-0000-0000-000000000006");

    public PlacesTests()
    {
        DisplayNames.EnglishOverride = tag => tag == Tag("Thornhold") ? "<location>Thornhold</location>" : null;
        Places.Forget();
        // the read runs where it is started: a test sees its answer at once (TheTickThreadNeverReadsOrWaitsForThePlaces
        // queues it instead)
        Places.Background = static work =>
        {
            work();
            return Task.CompletedTask;
        };
    }

    public void Dispose()
    {
        DisplayNames.EnglishOverride = null;
        PlaceTable.TypeOf = PlaceTable.RefIdOf;
        Places.Read = static key => Assets.ReadResource(key);
        Places.Background = Places.OnThePool;
        Places.Forget();
    }

    // ---- the game's layouts, built ----

    private static byte[] Guid16(string text) => new Guid(text).ToByteArray();
    private static uint Tag(string name) => PlaceTable.Fnv(TagGuid(name));
    private static byte[] TagGuid(string name)
    {
        var b = new byte[16];
        var h = System.Text.Encoding.UTF8.GetBytes(name);
        for (var i = 0; i < h.Length; i++) b[i % 16] ^= h[i];
        b[15] |= 1;
        return b;
    }

    private sealed class Blob
    {
        public readonly List<byte> B = [];
        public int Pos => B.Count;
        public void Pad(int n) => B.AddRange(new byte[n]);
        public void At(int at, byte[] v) { for (var i = 0; i < v.Length; i++) B[at + i] = v[i]; }
        public void Array(int field, byte[] items, int count)
        {
            var start = Pos;
            B.AddRange(items);
            At(field, BitConverter.GetBytes(start - field));
            At(field + 4, BitConverter.GetBytes((uint)count));
        }
    }

    // keen::ecs::TemplateResource: name, components (Location, MapMarker {name tag, type}, LocaTagComponent)
    private static byte[] Template(string name, bool location, byte[]? nameTag, uint? type, byte[]? loca = null)
    {
        var t = new Blob();
        t.Pad(24);
        t.Array(0, System.Text.Encoding.UTF8.GetBytes(name), name.Length);
        var comps = new List<(uint Hash, byte[] Data)>();
        if (location) comps.Add((PlaceTable.LocationHash, new byte[1]));
        if (nameTag != null || type != null)
        {
            var mm = new byte[40];
            (nameTag ?? new byte[16]).CopyTo(mm, 0);
            BitConverter.GetBytes(type ?? 0).CopyTo(mm, 16);  // read through the seam below as the type id
            comps.Add((PlaceTable.MapMarkerHash, mm));
        }
        if (loca != null) comps.Add((PlaceTable.LocaTagHash, loca));
        var headers = t.Pos;
        t.Pad(12 * comps.Count);
        t.At(16, BitConverter.GetBytes(headers - 16));
        t.At(20, BitConverter.GetBytes((uint)comps.Count));
        for (var i = 0; i < comps.Count; i++)
        {
            var data = t.Pos;
            t.B.AddRange(comps[i].Data);
            var h = headers + 12 * i;
            t.At(h, BitConverter.GetBytes(comps[i].Hash));
            t.At(h + 4, BitConverter.GetBytes(data - (h + 4)));
            t.At(h + 8, BitConverter.GetBytes((uint)comps[i].Data.Length));
        }
        return t.B.ToArray();
    }

    private sealed record Ent(int Template, double X, double Y, double Z, uint Orientation = 0xC0000000u, float[]? Range = null);

    // keen::SceneEntityChunkResource: templates, entities, spawn entries / trigger ranges / indices
    private static byte[] Chunk(Guid[] templates, Ent[] ents)
    {
        var c = new Blob();
        c.Pad(140);
        c.Array(PlaceTable.ChunkTemplates, templates.SelectMany(g => g.ToByteArray()).ToArray(), templates.Length);
        var e = new List<byte>();
        foreach (var x in ents)
        {
            e.AddRange(BitConverter.GetBytes((ushort)x.Template));
            foreach (var v in new[] { x.X, x.Y, x.Z })
            {
                var f = (uint)Math.Round(v * 65536);
                e.AddRange(BitConverter.GetBytes((ushort)(f & 0xffff)));
                e.AddRange(BitConverter.GetBytes((ushort)(f >> 16)));
            }
            e.AddRange(BitConverter.GetBytes((ushort)(x.Orientation & 0xffff)));
            e.AddRange(BitConverter.GetBytes((ushort)(x.Orientation >> 16)));
            e.AddRange(BitConverter.GetBytes((ushort)8192));
        }
        c.Array(PlaceTable.ChunkEntities, e.ToArray(), ents.Length);
        var entries = new List<byte>();
        var ranges = new List<byte>();
        var ix = new List<byte>();
        var nr = 0;
        foreach (var x in ents)
        {
            if (x.Range is null)
            {
                entries.AddRange(BitConverter.GetBytes((ushort)0));
                entries.AddRange(BitConverter.GetBytes((ushort)0));
                continue;
            }
            entries.AddRange(BitConverter.GetBytes((ushort)1));             // TriggerRange
            entries.AddRange(BitConverter.GetBytes((ushort)ix.Count));
            ix.Add(1);                                                      // one spawn component
            ix.AddRange(BitConverter.GetBytes((ushort)0));                  // its first
            ix.AddRange(BitConverter.GetBytes((ushort)nr++));               // the trigger range
            var r = new float[13];
            x.Range.CopyTo(r, 0);
            r[12] = 1;
            foreach (var f in r) ranges.AddRange(BitConverter.GetBytes(f));
        }
        c.Array(PlaceTable.SpawnEntries, entries.ToArray(), ents.Length);
        c.Array(PlaceTable.SpawnTriggers, ranges.ToArray(), nr);
        c.Array(PlaceTable.SpawnIndices, ix.ToArray(), ix.Count);
        return c.B.ToArray();
    }

    private static byte[] Scene(params (double[] Min, double[] Max, uint Tag)[] areas)
    {
        var s = new Blob();
        s.Pad(208);
        var a = new List<byte>();
        foreach (var (min, max, tag) in areas)
        {
            foreach (var v in min.Concat(max)) a.AddRange(BitConverter.GetBytes((long)(v * 4294967296.0)));
            a.AddRange(BitConverter.GetBytes(1u));
            a.AddRange(BitConverter.GetBytes(tag));
        }
        s.Array(PlaceTable.PlayableAreas, a.ToArray(), areas.Length);
        return s.B.ToArray();
    }

    // 90 degrees about the up axis: the largest component y (index 1), then x, z, w = 0, 0, +511
    private const uint Yaw90 = (1u << 30) | 511u;

    private static (byte[] Chunk, byte[] Scene, Dictionary<Guid, byte[]> Templates) Bytes()
    {
        var templates = new Dictionary<Guid, byte[]>
        {
            [TVillage] = Template("8kMapLabel_deepforest_Town_04_Peasap", true, TagGuid("Thornhold"), Village),
            [TArea] = Template("8kMapLabel_deepforest_town_market", true, TagGuid("Market"), Area),
            [TSearch] = Template("8kMapLabel_quest_searchmarker", true, TagGuid("Search"), Search),
            [TProp] = Template("Prop_Barrel", false, null, null),
            [TUnnamed] = Template("location_zone_castle", true, null, null),
            [TOdd] = Template("8kMapLabel_new_thing", true, TagGuid("Odd"), Unknown),
        };
        var chunk = Chunk([TVillage, TArea, TSearch, TProp, TUnnamed, TOdd],
        [
            new(0, 1000, 50, 1000, Range: [50]),                                       // a sphere of 50 m
            new(1, 1000, 50, 1000, Yaw90, [20, 10, 5, 30, 0, 0]),                      // a box 40 x 20 x 10, turned, 30 m off along its x
            new(2, 1000, 50, 1000, Range: [10]),                                       // a quest search area: no place
            new(3, 1001, 50, 1000),                                                    // a prop
            new(4, 1002, 50, 1000, Range: [60]),                                       // no name
            new(5, 3000, 50, 3000, Range: [20]),                                       // an unknown marker type
            new(0, 5000, 50, 5000),                                                    // no trigger range
        ]);
        var scene = Scene(([4000, 0, 4000], [4100, 100, 4300], Tag("Hollow Halls")));
        return (chunk, scene, templates);
    }

    private static PlaceTable World()
    {
        var (chunk, scene, templates) = Bytes();
        // the tests' marker type ids are written raw where the game has a GUID (FNV-1a of it): read them back as written
        PlaceTable.TypeOf = static g => BitConverter.ToUInt32(g, 0);
        Assert.True(PlaceTable.Parse(chunk, scene, g => templates.GetValueOrDefault(g), out var t, out var problem), problem);
        return t;
    }

    [Fact]
    public void TheNamedPlacesWithASpaceOfTheirOwnAreRead()
    {
        var t = World();
        Assert.Equal(4, t.All.Count);  // the village, the market, the unknown type, the big dungeon
        var v = t.All.Single(p => p.Category == "village");
        Assert.Equal(PlaceKind.PointOfInterest, v.Kind);
        Assert.Equal("8kMapLabel_deepforest_Town_04_Peasap", v.DebugName);
        Assert.Equal(new WorldPosition(1000, 50, 1000), v.Position);
        Assert.Equal(50, v.Radius);
        Assert.Equal("Thornhold", v.DisplayName);  // the game's text, markup gone
        Assert.Equal(DisplayNameSource.Game, v.DisplayNameSource);
        var m = t.All.Single(p => p.Category == "area");
        Assert.Equal(PlaceKind.Region, m.Kind);
        Assert.Equal("Deepforest Town Market", m.DisplayName);  // no text: made from the debug name
        Assert.Equal(DisplayNameSource.Derived, m.DisplayNameSource);
        Assert.Equal((PlaceKind.PointOfInterest, "other"), t.All.Where(p => p.DebugName == "8kMapLabel_new_thing").Select(p => (p.Kind, p.Category)).Single());
        var hh = t.All.Single(p => p.Kind == PlaceKind.Dungeon);
        Assert.Equal(("hollow-halls", "BigDungeon"), (hh.Category, hh.DebugName));
        Assert.Equal(new WorldPosition(4050, 50, 4150), hh.Position);
    }

    [Fact]
    public void DungeonBoxesCannotMaskAnUnreadableChunk()
    {
        var (chunk, scene, _) = Bytes();
        Assert.False(PlaceTable.Parse(chunk, scene, _ => [0], out _, out var why));
        Assert.Contains("no named place", why);
    }

    [Fact]
    public void ATurnedBoxIsTestedInItsOwnFrameWithItsOffset()
    {
        var m = World().All.Single(p => p.Category == "area");
        // turned 90 degrees about y: its x runs along the world's -z, so its middle is 30 m along -z, 40 m (its x) along z
        Assert.True(m.Contains(new WorldPosition(1000, 50, 970)));
        Assert.True(m.Contains(new WorldPosition(1000, 50, 951)));   // 19 m along its x
        Assert.False(m.Contains(new WorldPosition(1000, 50, 949)));  // 21 m
        Assert.True(m.Contains(new WorldPosition(1004.9, 59, 970))); // its z (5 m) runs along the world's x; y 10 m
        Assert.False(m.Contains(new WorldPosition(1006, 50, 970)));
        Assert.False(m.Contains(new WorldPosition(1000, 61, 970)));
        Assert.False(m.Contains(new WorldPosition(1030, 50, 1000)));  // unturned it would be there
        Assert.False(m.Contains(new WorldPosition(double.NaN, 50, 970)));
    }

    [Fact]
    public void AtGivesTheMostSpecificPlaceAndAllAtTheOthersAfterIt()
    {
        var t = World();
        Places.Read = Reader(t);
        Assert.True(Places.Available);
        Assert.Equal("area", Places.At(new WorldPosition(1000, 50, 970))!.Category);  // inside both: the smaller
        Assert.Equal(["area", "village"], Places.AllAt(new WorldPosition(1000, 50, 970)).Select(p => p.Category));
        Assert.Equal("village", Places.At(new WorldPosition(1040, 50, 1000))!.Category);
        Assert.Null(Places.At(new WorldPosition(2000, 50, 2000)));
        Assert.Equal(PlaceKind.Dungeon, Places.At(new WorldPosition(4050, 20, 4200))!.Kind);
        Assert.Equal("village", Places.Nearest(new WorldPosition(1200, 0, 1000), 300)!.Category);
        Assert.Null(Places.Nearest(new WorldPosition(1200, 0, 1000), 100));
        Assert.Throws<ArgumentOutOfRangeException>(() => Places.Nearest(new WorldPosition(0, 0, 0), double.NaN));
        Assert.Equal(4, Places.All.Count);
    }

    [Fact]
    public void WithoutTheWorldsDataTheCapabilityIsOffWithTheReason()
    {
        Places.Read = static _ => null;
        Assert.False(Places.Available);
        var e = Assert.Throws<KilnUnavailableException>(() => Places.At(new WorldPosition(0, 0, 0)));
        Assert.Contains("global chunk", e.Message);
    }

    // Another game build: data of another shape is read once and the capability stays off (PlaceChangedEvent's watch asks
    // twice a second on the tick thread; a failed parse must not run again every 10 s), and a reader that throws is a reason
    [Fact]
    public void DataOfAnotherShapeIsReadOnceAndAThrowIsAReason()
    {
        var reads = 0;
        Places.Read = key => { reads++; return key.Type == PlaceTable.ChunkType ? new byte[64] : null; };
        Assert.False(Places.Available);
        var once = reads;
        Places.ExpireRetry();  // as if 10 s went by
        Assert.False(Places.Available);
        Assert.Equal(once, reads);
        Assert.Contains("not the shape", Assert.Throws<KilnUnavailableException>(() => Places.At(new WorldPosition(0, 0, 0))).Message);
        // the chunk there but none of its templates yet (resources still loading): tried again after the wait
        Places.Forget();
        var (chunk, scene, _) = Bytes();
        reads = 0;
        Places.Read = key => { reads++; return key.Type == PlaceTable.ChunkType ? chunk : key.Type == PlaceTable.SceneType ? scene : null; };
        Assert.False(Places.Available);
        once = reads;
        Places.ExpireRetry();
        Assert.False(Places.Available);
        Assert.True(reads > once);
        Places.Forget();
        Places.Read = static _ => throw new IndexOutOfRangeException("a layout this Kiln does not know");
        Assert.False(Places.Available);
        Assert.Contains("layout this Kiln does not know", Assert.Throws<KilnUnavailableException>(() => Places.All).Message);
    }

    // Living Legends' ask (PR #47 review): the first Places.At read the place table (the global chunk and about 600 templates)
    // on the tick thread, a hitch mid-play. Kiln reads it off the tick thread from the world's start and publishes it whole;
    // the tick thread never reads it and never waits for it: before it is ready a call there says so (world.places, pending),
    // and Places.WhenReady completes when it is.
    [Fact]
    public void TheTickThreadNeverReadsOrWaitsForThePlaces()
    {
        var queued = new List<Action>();
        Places.Background = work =>
        {
            queued.Add(work);
            return Task.CompletedTask;
        };
        var reads = 0;
        var inner = Reader(World());
        Places.Read = key =>
        {
            reads++;
            return inner(key);
        };
        Assert.True(Game.IsTickThread);
        Assert.False(Places.Ready);
        var ready = Places.WhenReady;
        var e = Assert.Throws<KilnUnavailableException>(() => Places.At(new WorldPosition(1000, 50, 970)));
        Assert.Equal(Places.Capability, e.Capability);
        Assert.Contains("WhenReady", e.Message);
        Assert.False(Places.Available);
        Assert.Throws<KilnUnavailableException>(() => Places.All);
        Assert.Equal(0, reads);  // nothing read on this thread
        Assert.Single(queued);   // one read, however many calls
        Assert.False(ready.IsCompleted);
        queued[0]();             // the read, off the tick thread
        Assert.True(Places.Ready);
        Assert.True(ready.IsCompletedSuccessfully && ready.Result);
        Assert.Equal("area", Places.At(new WorldPosition(1000, 50, 970))!.Category);
        Assert.Single(queued);
    }

    private sealed class OffTick : IKilnBackend
    {
        public string Version => "test";
        public bool IsTickThread => false;
        public bool HasFeature(string name) => false;
        public void Log(ulong owner, LogLevel level, string text) { }
        public nint Service(string name, uint minVersion) => 0;
    }

    // a mod's worker thread may wait: there a call before the read is done waits for it, as every call did before
    [Fact]
    public void OffTheTickThreadACallWaitsForTheRead()
    {
        Places.Background = Places.OnThePool;
        Places.Read = Reader(World());
        var backend = Backend.Current;
        Backend.Current = new OffTick();
        try
        {
            Assert.Equal("area", Places.At(new WorldPosition(1000, 50, 970))!.Category);
            Assert.True(Places.Ready);
        }
        finally
        {
            Backend.Current = backend;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StartupWaitsForMissingTemplatesAndSceneBeforePublishing(bool template)
    {
        var inner = Reader(World());
        var loaded = false;
        Places.Read = key => !loaded && (template
            ? key.Type == PlaceTable.TemplateType && key.Guid == TVillage
            : key.Type == PlaceTable.SceneType) ? null : inner(key);
        var ready = Places.WhenReady;
        Assert.False(Places.Ready);
        Assert.False(ready.IsCompleted);
        loaded = true;
        Places.ExpireRetry();
        Places.Warm();
        Assert.True(ready.Result);
        Assert.Equal(4, Places.All.Count);
    }

    [Fact]
    public void WhenReadyIsFalseForDataOfAnotherShape()
    {
        Places.Read = static key => key.Type == PlaceTable.ChunkType ? new byte[64] : null;
        var ready = Places.WhenReady;
        Assert.True(ready.IsCompletedSuccessfully);
        Assert.False(ready.Result);
    }

    // Kiln's own step starts the read when a world is there (a server world starting or running: a dedicated server, a game
    // that hosts; a joined game), never in the main menu
    [Fact]
    public void TheReadStartsWithTheWorld()
    {
        Assert.False(PlacesWarmup.WorldIsThere(ServerPhase.Booting, clientInGame: false));
        Assert.True(PlacesWarmup.WorldIsThere(ServerPhase.Starting, clientInGame: false));
        Assert.True(PlacesWarmup.WorldIsThere(ServerPhase.Running, clientInGame: false));
        Assert.False(PlacesWarmup.WorldIsThere(ServerPhase.Idle, clientInGame: false));
        Assert.True(PlacesWarmup.WorldIsThere(ServerPhase.Idle, clientInGame: true));
    }

    [Fact]
    public void TheWarmupResetsPlacesBetweenWorlds()
    {
        Places.Read = Reader(World());
        using var lifecycle = new ServerPhaseScope();
        var world = typeof(PlacesWarmup).GetField("_world", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var previous = world.GetValue(null);
        var step = typeof(PlacesWarmup).GetMethod("Step", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        try
        {
            Lifecycle.Phase = ServerPhase.Starting;
            step.Invoke(null, null);
            Assert.True(Places.Ready);
            Lifecycle.Phase = ServerPhase.Idle;
            step.Invoke(null, null);
            Assert.False(Places.Ready);
            Lifecycle.Phase = ServerPhase.Booting;
            Lifecycle.Phase = ServerPhase.Starting;
            step.Invoke(null, null);
            Assert.True(Places.Ready);
        }
        finally
        {
            world.SetValue(null, previous);
        }
    }

    [Fact]
    public void AReadFromThePreviousWorldCannotPublishOrStrandItsWaiter()
    {
        var queued = new List<Action>();
        Places.Background = work => { queued.Add(work); return Task.CompletedTask; };
        Places.Read = Reader(World());
        var previous = Places.WhenReady;
        Places.Forget();
        Assert.True(previous.IsCompletedSuccessfully);
        Assert.False(previous.Result);
        var current = Places.WhenReady;
        Assert.NotSame(previous, current);
        queued[0](); // the previous world's delayed read
        Assert.False(Places.Ready);
        Assert.False(current.IsCompleted);
        queued[1]();
        Assert.True(Places.Ready);
        Assert.True(current.Result);
    }

    [Fact]
    public void TheListOfPlacesCannotBeChangedByAMod()
    {
        var t = World();
        Places.Read = Reader(t);
        Assert.False(Places.All is List<Place>);
        Assert.Throws<NotSupportedException>(() => ((IList<Place>)Places.All).Clear());
    }

    [Fact]
    public void ThePackedOrientationIsTheLargestComponentsIndexThenTheOtherThree()
    {
        Assert.Equal((0, 0, 0, 1), Round(PlaceTable.Orientation(0xC0000000u)));             // (0, 49152): none
        Assert.Equal((0, 0.7071, 0, 0.7071), Round(PlaceTable.Orientation(Yaw90)));         // (511, 16384): 90 degrees
        Assert.Equal((0, 0.7071, 0, 0.7071), Round(PlaceTable.Orientation(0xC007FC00u)));   // (64512, 49159): y = +511
        Assert.Equal((0, 1, 0, 0), Round(PlaceTable.Orientation(0x40000000u)));             // (0, 16384): 180 degrees
        var (x, y, z, w) = PlaceTable.Orientation(0x600803FFu);                              // any packing: a unit quaternion
        Assert.Equal(1, x * x + y * y + z * z + w * w, 6);
    }

    // Each of the three is sign and magnitude (bit 9 the sign, bits 8-0 over 1/sqrt 2), not two's complement: the game's
    // packings hold a "-0" (0x200) 267 times, and read as two's complement 106 of the 804 places' turns would not be a valid
    // packing (the dropped component smaller than another) and 90 would stand upside down (docs/re/map.md 5b).
    [Fact]
    public void ANegativeComponentIsItsSignBitAndItsMagnitude()
    {
        // (1023, 24584), the elixir wells' labels: x and z a "-0", w -511: a quarter turn the other way about the up axis
        Assert.Equal((0, 0.7071, 0, -0.7071), Round(PlaceTable.Orientation(0x600803FFu)));
        // (64512, 49167), a Hollow Halls entrance: y -511 with w the largest
        Assert.Equal((0, -0.7071, 0, 0.7071), Round(PlaceTable.Orientation(0xC00FFC00u)));
        // a small negative turn: y = -(0x0bb = 187) / 511 / sqrt 2, about -30 degrees, not the -53 degrees two's complement reads
        var (_, y, _, w) = PlaceTable.Orientation(0xC0000000u | (0x2bbu << 10));
        Assert.Equal(-30, Math.Round(2 * Math.Atan2(y, w) * 180 / Math.PI), 0);
    }

    private static (double, double, double, double) Round((double X, double Y, double Z, double W) q) =>
        (Math.Round(q.X, 4), Math.Round(q.Y, 4), Math.Round(q.Z, 4), Math.Round(q.W, 4));

    [Fact]
    public void TheWatchPostsAChangeOfPlaceAndLearnsFirst()
    {
        var t = World();
        Places.Read = Reader(t);
        var last = new Dictionary<EntityId, Place?>();
        EntityId a = new(3), b = new(4);
        WorldPosition village = new(1040, 50, 1000), market = new(1000, 50, 970), nowhere = new(2000, 50, 2000);
        Assert.Empty(PlaceVisits.Diff(last, [(a, village), (b, nowhere)], Places.At, first: true));  // learns
        Assert.Empty(PlaceVisits.Diff(last, [(a, village), (b, nowhere)], Places.At, first: false));
        var c = Assert.Single(PlaceVisits.Diff(last, [(a, market), (b, nowhere)], Places.At, first: false));
        Assert.Equal((a, "village", "area"), (c.Player, c.From!.Category, c.To!.Category));
        Assert.Equal(market, c.Position);
        c = Assert.Single(PlaceVisits.Diff(last, [(a, market), (b, village)], Places.At, first: false));
        Assert.Equal((b, (Place?)null), (c.Player, c.From));
        Assert.Empty(PlaceVisits.Diff(last, [(b, village)], Places.At, first: false, unseen: [a]));  // a has no position: nothing
        c = Assert.Single(PlaceVisits.Diff(last, [(a, nowhere), (b, village)], Places.At, first: false));
        Assert.Null(c.To);
        Assert.Empty(PlaceVisits.Diff(last, [(b, village)], Places.At, first: false));  // a left: forgotten, nothing posted
        Assert.False(last.ContainsKey(a));
        Assert.Empty(PlaceVisits.Diff(last, [(a, market), (b, village)], Places.At, first: false));  // a joins: learnt
    }

    // Places reads the game's resources through its seam: the same bytes
    private static Func<AssetKey, byte[]?> Reader(PlaceTable _)
    {
        var (chunk, scene, templates) = Bytes();
        return key => key.Type == PlaceTable.ChunkType && key.Part == Places.GlobalChunkPart ? chunk
            : key.Type == PlaceTable.SceneType ? scene
            : key.Type == PlaceTable.TemplateType ? templates.GetValueOrDefault(key.Guid)
            : null;
    }

    [Fact]
    public void TheGamesOwnBytesWhenGiven()
    {
        var dir = Environment.GetEnvironmentVariable("KILN_PLACES_RAW");
        if (string.IsNullOrEmpty(dir) || !File.Exists(Path.Combine(dir, "chunk1600.bin")))
            Assert.Skip("KILN_PLACES_RAW is not set (a folder of the game's own bytes, never committed)");
        PlaceTable.TypeOf = PlaceTable.RefIdOf;
        var chunk = File.ReadAllBytes(Path.Combine(dir, "chunk1600.bin"));
        var scene = File.ReadAllBytes(Path.Combine(dir, "scene.bin"));
        Assert.True(PlaceTable.Parse(chunk, scene, g =>
        {
            var f = Path.Combine(dir, "templates", g + ".bin");
            return File.Exists(f) ? File.ReadAllBytes(f) : null;
        }, out var t, out var problem), problem);
        var line = string.Join(", ", t.All.GroupBy(p => p.Category).OrderByDescending(g => g.Count()).Select(g => $"{g.Key} {g.Count()}"));
        TestContext.Current.TestOutputHelper?.WriteLine($"{t.All.Count} places: {line}");
        Assert.InRange(t.All.Count, 600, 900);
        Assert.Equal(14, t.All.Count(p => p.DebugName == "BigDungeon"));
        Assert.DoesNotContain(t.All, p => p.Category == "other");
        var thornhold = t.All.Single(p => p.DebugName == "8kMapLabel_deepforest_Town_04_Peasap");
        Assert.Equal(("village", 55.7), (thornhold.Category, Math.Round(thornhold.Radius, 1)));
        var pikes = t.All.Single(p => p.DebugName == "8kMapLabel_deepforest_town_01_capital_03_harbor");
        Assert.Equal(PlaceKind.Region, pikes.Kind);
        Assert.True(pikes.Contains(pikes.Center));
    }
}
