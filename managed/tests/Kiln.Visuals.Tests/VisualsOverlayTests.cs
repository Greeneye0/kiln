// SPDX-License-Identifier: MIT
// Tests for whole-character overlays (1.0): the ABI mirror, the kiln:visuals_overlay v1 codec, layer order across mods,
// fades (also from a running one, and for a late joiner), previews, missing and differing files, sessions, unload and
// late calls.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Kiln;
using Kiln.TestKit;
using Xunit;

namespace VisualsTests;

[Collection("VisualsRuntime")]
public sealed unsafe class VisualsOverlayTests : IDisposable
{
    private sealed class Host : IOverlayHost
    {
        private ulong _nextOwner = 9000, _nextImage = 100;
        public bool IsClient { get; set; }
        public bool IsHosting { get; set; }
        public bool InGame { get; set; } = true;
        public bool ServerAvailable { get; set; } = true;
        public uint ClientWorldSession { get; set; } = 1;
        public uint ServerWorldSession { get; set; } = 1;
        public EntityId LocalPlayer { get; set; } = new(10);
        public bool WorldAvailable { get; set; } = true;
        public HashSet<uint> Alive { get; } = [10, 20, 30];
        public long Now { get; set; } = 100_000;

        public bool NativeOn { get; set; } = true;
        public CapabilityReason Why { get; set; } = CapabilityReason.Policy;
        public string Detail { get; set; } = "no installed mod uses character overlays";
        public int Asked { get; private set; }  // calls while overlays are off, which count as asking for them
        public int SetResult { get; set; } = VisualsNative.Ok;
        public Dictionary<uint, VisualsOverlayNative.Layer[]> Native { get; } = [];
        public Dictionary<ulong, byte[]> Images { get; } = [];
        public int ImagesMade { get; private set; }
        public int ClearOwnerCalls { get; private set; }
        public Dictionary<string, (ModFiles Files, object Token)> Installed { get; } = [];

        public int MaxWireMessageBytes { get; set; } = VisualsWire.MaxMessageBytes;
        public bool HasReadyPeers { get; set; } = true;
        public List<(object? Peer, ushort Id, byte[] Body)> Sent { get; } = [];
        public List<string> Logs { get; } = [];

        public Action? OnWorldExists { get; set; }
        public bool WorldExists(EntityId entity)
        {
            OnWorldExists?.Invoke();
            return Alive.Contains(entity.Value);
        }
        public Dictionary<uint, uint> Generations { get; } = [];
        public uint Generation(EntityId entity) => Alive.Contains(entity.Value) ? Generations.GetValueOrDefault(entity.Value) : 0;

        public bool TryStatus(out bool available, out CapabilityReason reason, out string detail)
        {
            available = NativeOn;
            reason = NativeOn ? CapabilityReason.None : Why;
            detail = NativeOn ? "" : Detail;
            return true;
        }

        public List<Action>? Deferred { get; set; }  // work for another thread; null runs it at once
        public void Background(Action work)
        {
            if (Deferred is null) work();
            else Deferred.Add(work);
        }

        public ulong CreateOwner() => _nextOwner++;

        public int ImageCreate(ulong owner, ReadOnlySpan<byte> png, out ulong image)
        {
            image = 0;
            if (!NativeOn) return Ask();
            image = _nextImage++;
            ImagesMade++;
            Images[image] = png.ToArray();
            return VisualsNative.Ok;
        }

        public int ImageDestroy(ulong owner, ulong image) => Images.Remove(image) ? VisualsNative.Ok : VisualsNative.ErrInvalidArgument;

        public int Set(ulong owner, uint entity, ReadOnlySpan<VisualsOverlayNative.Layer> layers)
        {
            if (SetResult != VisualsNative.Ok) return SetResult;
            if (!NativeOn && layers.Length > 0) return Ask();
            if (layers.Length == 0) Native.Remove(entity);
            else Native[entity] = layers.ToArray();
            return VisualsNative.Ok;
        }

        public bool InTime { get; set; }  // the game has not made its shaders yet

        // As kiln.render: a call that comes too late is remembered for the next start.
        private int Ask()
        {
            Asked++;
            if (InTime)
            {
                NativeOn = true;
                return VisualsNative.Ok;
            }
            if (Why == CapabilityReason.Policy) Detail = "restart the game: no mod used overlays when it started";
            return VisualsNative.ErrUnavailable;
        }

        public int ClearOwner(ulong owner)
        {
            ClearOwnerCalls++;
            Native.Clear();
            Images.Clear();
            return VisualsNative.Ok;
        }

        public bool TryModContent(string modId, out ModFiles? files, out object? token)
        {
            var found = Installed.TryGetValue(modId, out var mod);
            files = mod.Files;
            token = mod.Token;
            return found;
        }

        public void Send(object peer, ushort messageId, byte[] body) => Sent.Add((peer, messageId, body));
        public void Broadcast(ushort messageId, byte[] body) => Sent.Add((null, messageId, body));
        public void Log(LogLevel level, string message) => Logs.Add($"{level}: {message}");
    }

    private readonly VisualsRuntimeTests.MockVisualsHost _visuals = new();
    private readonly Host _host = new();
    private readonly string _root = Directory.CreateTempSubdirectory("kiln-overlay").FullName;
    private readonly List<ModContext> _mods = [];

    public VisualsOverlayTests()
    {
        VisualsRuntime.Reset(_visuals);
        VisualsOverlayRuntime.Reset(_host);
        VisualsRuntime.TickThreadCheckOverride = () => true;
    }

    public void Dispose()
    {
        ModContext.CurrentMod = null;
        VisualsOverlayRuntime.Reset();
        VisualsRuntime.Reset();
        foreach (var mod in _mods.Where(m => m.Alive)) mod.Retire();
        Directory.Delete(_root, recursive: true);
    }

    // A PNG's signature and IHDR (the native side decodes it, not the managed one); `tail` makes files differ.
    private static byte[] Png(int size = 16, byte tail = 0)
    {
        var png = new byte[40];
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R' }.CopyTo(png, 0);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(16), size);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(png.AsSpan(20), size);
        png[39] = tail;
        return png;
    }

    private ModContext Mod(string id, ulong owner, byte tail = 0)
    {
        var directory = Path.Combine(_root, $"{id}-{owner}");
        Directory.CreateDirectory(Path.Combine(directory, "overlays"));
        File.WriteAllBytes(Path.Combine(directory, "overlays", "blood.png"), Png(tail: tail));
        File.WriteAllText(Path.Combine(directory, "overlays", "not.png"), "not a picture");
        var mod = new ModContext(new ModInfo(id, id, "1.0.0", directory), new Logger(owner), Path.Combine(_root, "data")) { Owner = owner };
        _mods.Add(mod);
        _host.Installed[id] = (mod.Files, mod.Info);
        return mod;
    }

    private static void As(ModContext? mod) => ModContext.CurrentMod = mod;

    // Two client ticks: an image the first one asks for is drawn by the second.
    private static void Pump()
    {
        VisualsOverlayRuntime.ClientPump();
        VisualsOverlayRuntime.ClientPump();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Set(EntityId entity, OverlayLayer layer) => Visuals.SetOverlay(entity, layer);

    private static readonly EntityId Player = new(20);
    private static readonly OverlayLayer Blood = new() { Texture = "overlays/blood.png", Key = "blood" };

    // What the host sent, decoded as a joined client would.
    private static List<OverlayWireEntity> Entities(IEnumerable<(object? Peer, ushort Id, byte[] Body)> sent)
    {
        var all = new List<OverlayWireEntity>();
        foreach (var (_, id, body) in sent)
        {
            if (id != VisualsOverlayWire.MsgEntities) continue;
            Assert.True(VisualsOverlayWire.TryDecodeEntities(body, VisualsWire.MaxMessageBytes, out _, out var entities));
            all.AddRange(entities);
        }
        return all;
    }

    // ---- ABI ----

    [Fact]
    public void Native_mirror_matches_kiln_render_h()
    {
        var repo = typeof(VisualsOverlayTests).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().Single(a => a.Key == "KilnRepository").Value!;
        var header = File.ReadAllText(Path.Combine(repo, "native", "core", "abi", "services", "kiln_render.h"));
        Assert.Contains("offsetof(KilnRenderApi, overlay_image_create) == 384", header);
        Assert.Contains("offsetof(KilnRenderApi, model_colors_set) == 424", header);  // the overlay tail ends there
        Assert.Contains("sizeof(KilnRenderOverlayLayer) == 64", header);
        Assert.Contains("sizeof(KilnRenderOverlayStatus) == 192", header);
        Assert.Contains("offsetof(KilnRenderOverlayStatus, reason) == 32", header);

        Assert.Equal(64, sizeof(VisualsOverlayNative.Layer));
        Assert.Equal(48, (int)Marshal.OffsetOf<VisualsOverlayNative.Layer>(nameof(VisualsOverlayNative.Layer.StartMs)));
        Assert.Equal(192, sizeof(VisualsOverlayNative.StatusData));
        Assert.Equal(24, (int)Marshal.OffsetOf<VisualsOverlayNative.StatusData>(nameof(VisualsOverlayNative.StatusData.Uploads)));
        Assert.Equal(32, (int)Marshal.OffsetOf<VisualsOverlayNative.StatusData>(nameof(VisualsOverlayNative.StatusData.Reason)));
        Assert.Equal(40, sizeof(VisualsOverlayNative.Tail));
        Assert.Equal(424u, VisualsOverlayNative.TailOffset + (uint)sizeof(VisualsOverlayNative.Tail));
        Assert.Equal(VisualsOverlayNative.TableSize, VisualsOverlayNative.TailOffset + (uint)sizeof(VisualsOverlayNative.Tail));
    }

    // ---- Codec ----

    private static OverlayStyle Style(string owner, string key, string path = "overlays/blood.png") => new(
        owner, key, path, path.Length > 0 ? new string('A', 64) : "", OverlayGrowth.Spread, 0x123456, 0.5f, 0.25f, -1f, 0.1f, 2f, -3);

    [Fact]
    public void Codec_round_trips_and_splits_long_lists()
    {
        var styles = new[] { (1u, Style("blood", "")), (2u, Style("mud", "légende", "") with { Roughness = 0.75f }) };
        var chunks = VisualsOverlayWire.EncodeStyles(styles, 120);  // one style each
        Assert.Equal(2, chunks.Count);
        var read = new List<(uint, OverlayStyle)>();
        foreach (var chunk in chunks)
        {
            Assert.True(VisualsOverlayWire.TryDecodeStyles(chunk, 120, out var some));
            read.AddRange(some);
        }
        Assert.Equal(styles, read);

        // 20 layers on one entity don't fit 200 bytes: the block goes on in the next messages with the append flag
        var layers = Enumerable.Range(1, 20).Select(i => new OverlayWireLayer((uint)i, 0f, 1f, 5, 10, i % 2 == 0)).ToList();
        var entities = VisualsOverlayWire.EncodeEntities([new(7, false, layers), new(8, false, [])], reset: true, 200);
        Assert.True(entities.Count > 2);
        var joined = new List<OverlayWireLayer>();
        for (var i = 0; i < entities.Count; i++)
        {
            Assert.True(entities[i].Length <= 200);
            Assert.True(VisualsOverlayWire.TryDecodeEntities(entities[i], 200, out var reset, out var blocks));
            Assert.Equal(i == 0, reset);
            foreach (var block in blocks.Where(b => b.Entity == 7))
            {
                Assert.Equal(joined.Count > 0, block.Append);
                joined.AddRange(block.Layers);
            }
        }
        Assert.Equal(layers, joined);

        var empty = Assert.Single(VisualsOverlayWire.EncodeEntities([], reset: true, 200));
        Assert.True(VisualsOverlayWire.TryDecodeEntities(empty, 200, out var r, out var none));
        Assert.True(r);
        Assert.Empty(none);

        var gone = Assert.Single(VisualsOverlayWire.EncodeStylesGone([3, 4], 200));
        Assert.True(VisualsOverlayWire.TryDecodeStylesGone(gone, 200, out var ids));
        Assert.Equal([3u, 4u], ids);
    }

    [Fact]
    public void Codec_refuses_malformed_input()
    {
        var max = VisualsWire.MaxMessageBytes;
        var styles = VisualsOverlayWire.EncodeStyles([(1u, Style("blood", "k"))], max)[0];
        var entities = VisualsOverlayWire.EncodeEntities([new(7, false, [new(1, 0f, 1f, 0, 0, false)])], false, max)[0];
        var gone = VisualsOverlayWire.EncodeStylesGone([1], max)[0];

        for (var n = 0; n < styles.Length; n++) Assert.False(VisualsOverlayWire.TryDecodeStyles(styles.AsSpan(0, n), max, out _));
        for (var n = 0; n < entities.Length; n++) Assert.False(VisualsOverlayWire.TryDecodeEntities(entities.AsSpan(0, n), max, out _, out _));
        for (var n = 0; n < gone.Length; n++) Assert.False(VisualsOverlayWire.TryDecodeStylesGone(gone.AsSpan(0, n), max, out _));
        Assert.False(VisualsOverlayWire.TryDecodeStylesGone([.. gone, 1], max, out _));

        static byte[] With(byte[] body, int at, params byte[] bytes)
        {
            var copy = (byte[])body.Clone();
            bytes.CopyTo(copy, at);
            return copy;
        }
        var nan = BitConverter.GetBytes(float.NaN);
        var two = BitConverter.GetBytes(2f);
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 0, 2), max, out _));          // version
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 1, 1), max, out _));          // header flag
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 6, 0, 0, 0, 0), max, out _)); // id 0
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 10, 9), max, out _));         // growth
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 11, 8), max, out _));         // style flag
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 18, nan), max, out _));       // opacity
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 34, nan), max, out _));       // tile
        Assert.False(VisualsOverlayWire.TryDecodeStyles(With(styles, 42, 0xFF, 0xFF), max, out _)); // owner length
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 1, 2), max, out _, out _));
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 6, 0, 0, 0, 0), max, out _, out _));   // entity 0
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 12, 2), max, out _, out _));          // block flag
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 14, 0, 0, 0, 0), max, out _, out _)); // style 0
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 18, two), max, out _, out _));        // from
        Assert.False(VisualsOverlayWire.TryDecodeEntities(With(entities, 34, 2), max, out _, out _));          // layer flag
        Assert.False(VisualsOverlayWire.TryDecodeStyles(styles, styles.Length - 1, out _));        // over the limit
    }

    // ---- Server state ----

    [Fact]
    public void Every_mods_layers_are_drawn_by_priority_then_owner_then_key()
    {
        var low = Mod("zeta", 50);
        var high = Mod("alpha", 70);
        As(high);
        Set(Player, new OverlayLayer { Key = "b" });
        Set(Player, new OverlayLayer { Key = "a" });
        As(low);
        Set(Player, new OverlayLayer { Key = "z" });
        Set(Player, new OverlayLayer { Key = "under", Priority = -1 });
        As(high);
        Set(Player, new OverlayLayer { Key = "top", Priority = 5 });

        string[] Order() => [.. Visuals.OverlaysOf(Player).Select(s => s.Mod + "." + s.Key)];
        Assert.Equal(["zeta.under", "zeta.z", "alpha.a", "alpha.b", "alpha.top"], Order());

        // the same key replaces, and the list is per mod
        Set(Player, new OverlayLayer { Key = "a", Priority = 9 });
        Assert.Equal(["zeta.under", "zeta.z", "alpha.b", "alpha.top", "alpha.a"], Order());
        Assert.Equal(9, Visuals.OverlayOf(Player, "a")!.Layer.Priority);
        Assert.Null(Visuals.OverlayOf(Player, "z"));

        // whose each is: the reading mod's own are Mine, and every layer has a name to show
        Assert.Equal([false, false, true, true, true], Visuals.OverlaysOf(Player).Select(s => s.Mine));
        Assert.Equal((true, "alpha: a"), (Visuals.OverlayOf(Player, "a")!.Mine, Visuals.OverlayOf(Player, "a")!.DisplayName));
        Assert.Equal("Kiln: overlay", new OverlayState().DisplayName);

        Assert.False(Visuals.ClearOverlay(Player, "z"));  // zeta's, not alpha's
        Assert.True(Visuals.ClearOverlay(Player, "a"));
        Assert.True(Visuals.ClearOverlays(Player));
        Assert.False(Visuals.ClearOverlays(Player));
        Assert.Equal(["zeta.under", "zeta.z"], Order());
    }

    [Fact]
    public void A_fade_starts_from_the_strength_shown_and_a_cleared_layer_goes_when_it_ends()
    {
        As(Mod("blood", 50));
        var changes = new List<EntityId>();
        Visuals.OverlaysChanged += changes.Add;

        Set(Player, new OverlayLayer { Strength = 1f, FadeTime = 10f });
        var state = Visuals.OverlayOf(Player)!;
        Assert.Equal((0f, 10f), (state.CurrentStrength, state.FadeRemaining));
        _host.Now += 4000;
        state = Visuals.OverlayOf(Player)!;
        Assert.Equal(0.4f, state.CurrentStrength, 3);
        Assert.Equal(6f, state.FadeRemaining, 3);

        var sent = _host.Sent.Count;
        Set(Player, new OverlayLayer { Strength = 1f, FadeTime = 10f });  // the same call again: the fade goes on
        Assert.Equal(sent, _host.Sent.Count);
        Assert.Single(changes);

        Set(Player, new OverlayLayer { Strength = 0.2f, FadeTime = 2f });  // from the running fade
        var layer = Assert.Single(Entities(_host.Sent.Skip(sent))).Layers[0];
        Assert.Equal(0.4f, layer.From, 3);
        Assert.Equal((0.2f, 0u, 2000u), (layer.To, layer.ElapsedMs, layer.DurationMs));

        _host.Now += 1000;
        Assert.True(Visuals.ClearOverlay(Player, fadeTime: 4f));
        state = Visuals.OverlayOf(Player)!;
        Assert.Equal(0.3f, state.CurrentStrength, 3);
        Assert.Equal((0f, 4f, 4f), (state.Layer.Strength, state.Layer.FadeTime, state.FadeRemaining));  // as a joined client reads it
        Assert.True(Visuals.ClearOverlay(Player, fadeTime: 4f));  // again: it keeps its end
        _host.Now += 3999;
        VisualsOverlayRuntime.ServerPump();
        Assert.NotNull(Visuals.OverlayOf(Player));
        _host.Now += 1;
        sent = _host.Sent.Count;
        changes.Clear();
        VisualsOverlayRuntime.ServerPump();
        Assert.Null(Visuals.OverlayOf(Player));
        Assert.Empty(Assert.Single(Entities(_host.Sent.Skip(sent))).Layers);
        Assert.Equal([Player], changes);

        // strength 0 without a clear keeps the layer
        Set(Player, new OverlayLayer { Strength = 0f });
        _host.Now += 60_000;
        VisualsOverlayRuntime.ServerPump();
        Assert.NotNull(Visuals.OverlayOf(Player));
    }

    [Fact]
    public void A_late_joiner_gets_the_fade_where_it_is_and_one_style_for_everybody()
    {
        _host.HasReadyPeers = false;
        As(Mod("blood", 50));
        foreach (var entity in new uint[] { 10, 20, 30 })
            Set(new EntityId(entity), Blood with { FadeTime = 8f });
        Assert.Empty(_host.Sent);
        _host.Now += 2000;

        VisualsOverlayRuntime.SendSnapshot("peer");
        var styles = _host.Sent.Single(m => m.Id == VisualsOverlayWire.MsgStyles);
        Assert.True(VisualsOverlayWire.TryDecodeStyles(styles.Body, VisualsWire.MaxMessageBytes, out var read));
        Assert.Equal("blood", Assert.Single(read).Style.Owner);
        var entities = Entities(_host.Sent);
        Assert.Equal([10u, 20u, 30u], entities.Select(e => e.Entity));
        Assert.All(entities, e => Assert.Equal((2000u, 8000u), (e.Layers[0].ElapsedMs, e.Layers[0].DurationMs)));

        // the joiner: its own clock, its own copy of the mod
        var sent = _host.Sent.ToList();
        var installed = _host.Installed["blood"];
        var client = new Host { IsClient = true, Now = 5_000_000 };
        client.Installed["blood"] = installed;
        VisualsOverlayRuntime.Reset(client);
        foreach (var (_, id, body) in sent)
            Assert.True(VisualsOverlayRuntime.OnWireMessage(false, id, body));
        Pump();
        var layer = Assert.Single(client.Native[20]);
        Assert.Equal((5_000_000UL - 2000, 8000u, 0f, 1f), (layer.StartMs, layer.FadeMs, layer.From, layer.To));
        Assert.Equal(3, client.Native.Count);
        Assert.Equal(1, client.ImagesMade);
        var state = Assert.Single(Visuals.OverlaysOf(new EntityId(20)));
        Assert.Equal(0.25f, state.CurrentStrength, 3);
        Assert.Equal("overlays/blood.png", state.Layer.Texture);
        Assert.Equal(("blood", true, "blood: blood"), (state.Mod, state.Mine, state.DisplayName));  // by the mod's id: the joiner's own copy of it
    }

    [Fact]
    public void A_mod_that_unloads_takes_its_layers_and_handlers()
    {
        var mod = Mod("blood", 50);
        var other = Mod("mud", 60);
        As(other);
        Set(Player, new OverlayLayer { Key = "mud" });
        As(mod);
        Set(Player, Blood);
        var raised = 0;
        Visuals.OverlaysChanged += _ => raised++;
        var sent = _host.Sent.Count;
        As(null);

        mod.Retire();

        var after = _host.Sent.Skip(sent).ToList();
        Assert.Single(Assert.Single(Entities(after)).Layers);
        Assert.Contains(after, m => m.Id == VisualsOverlayWire.MsgStylesGone);
        Assert.Equal(0, raised);  // its own handler went with it
        As(other);
        Assert.Equal("mud", Assert.Single(Visuals.OverlaysOf(Player)).Mod);
    }

    [Fact]
    public void An_unloaded_mods_late_calls_do_nothing()
    {
        var old = Mod("blood", 50);
        var live = Mod("mud", 60);
        _host.IsClient = true;
        _host.IsHosting = true;
        As(live);
        Set(Player, new OverlayLayer { Key = "mud" });
        As(null);

        object State() => (string.Join(",", VisualsOverlayRuntime.All(Player, typeof(int).Assembly).Select(s => s.Mod + s.CurrentStrength)),
            _host.Sent.Count);

        LateCalls.LateCall(old, () => Set(Player, Blood), State);
        LateCalls.LateCall(old, () => Set(EntityId.None, Blood with { Strength = 7f }), State);
        LateCalls.LateCall(old, () => Assert.False(Visuals.ClearOverlay(Player)), State);
        LateCalls.LateCall(old, () => Assert.False(Visuals.ClearOverlays(Player)), State);
        LateCalls.LateCall(old, () => Assert.Null(Visuals.OverlayOf(Player)), State);
        LateCalls.LateCall(old, () => Assert.Empty(Visuals.OverlaysOf(Player)), State);
        LateCalls.LateCall(old, () => Visuals.OverlaysChanged += _ => Assert.Fail("a late handler ran"), State);
        LateCalls.LateCall(old, () => Visuals.SetLocalOverlayPreview(Blood), State);
        LateCalls.LateCall(old, () => Visuals.ClearLocalOverlayPreview(), State);
        LateCalls.LateCall(old, () => Assert.Null(Visuals.LocalOverlayPreview()), State);

        As(live);
        Set(Player, new OverlayLayer { Key = "mud", Strength = 0.5f });  // raises: no late handler is there
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference Unloaded(VisualsOverlayTests test)
    {
        var mod = test.Mod("gone", 80);
        As(mod);
        Set(Player, Blood);
        Visuals.OverlaysChanged += _ => { };
        As(null);
        mod.Retire();
        test._mods.Remove(mod);
        test._host.Installed.Remove("gone");
        return new WeakReference(mod);
    }

    [Fact]
    public void Nothing_keeps_an_unloaded_mod_alive()
    {
        var weak = Unloaded(this);
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference UnloadedWhileItSets(VisualsOverlayTests test)
    {
        var mod = test.Mod("gone", 80);
        test._host.OnWorldExists = mod.Retire;  // SetOverlay is past its own check by then
        As(mod);
        Set(Player, Blood);
        As(null);
        test._host.OnWorldExists = null;
        test._mods.Remove(mod);
        test._host.Installed.Remove("gone");
        return new WeakReference(mod);
    }

    [Fact]
    public void A_mod_that_unloads_while_it_sets_a_layer_leaves_nothing()
    {
        var weak = UnloadedWhileItSets(this);
        Assert.Empty(VisualsOverlayRuntime.All(Player, typeof(int).Assembly));
        Assert.All(Entities(_host.Sent), e => Assert.Empty(e.Layers));
        for (var i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.False(weak.IsAlive);
    }

    [Fact]
    public void An_overlay_for_the_new_entity_before_the_poll_survives_it()
    {
        As(Mod("blood", 50));
        var npc = new EntityId(30);
        _host.Generations[npc.Value] = 5;
        Set(npc, Blood);
        _host.Generations[npc.Value]++;
        Set(npc, Blood);
        for (var i = 0; i < 30; i++) VisualsOverlayRuntime.ServerPump();
        Assert.Single(Visuals.OverlaysOf(npc));
    }

    [Fact]
    public void An_entity_that_gets_a_gone_ones_id_before_the_poll_has_none_of_its_layers()
    {
        As(Mod("blood", 50));
        var npc = new EntityId(30);
        _host.Generations[npc.Value] = 5;
        Set(npc, Blood);
        for (var i = 0; i < 30; i++) VisualsOverlayRuntime.ServerPump();
        Assert.NotEmpty(Visuals.OverlaysOf(npc));  // the same one: kept
        _host.Generations[npc.Value] = 6;  // it went and another one has the id
        for (var i = 0; i < 30; i++) VisualsOverlayRuntime.ServerPump();
        Assert.Empty(Visuals.OverlaysOf(npc));
    }

    [Fact]
    public void Entities_that_go_and_worlds_that_end_drop_their_layers()
    {
        As(Mod("blood", 50));
        Set(Player, Blood);
        Set(new EntityId(30), Blood);
        var sent = _host.Sent.Count;
        _host.Alive.Remove(30);
        for (var i = 0; i < 30; i++) VisualsOverlayRuntime.ServerPump();
        Assert.Empty(Visuals.OverlaysOf(new EntityId(30)));
        Assert.Empty(Assert.Single(Entities(_host.Sent.Skip(sent))).Layers);
        Assert.NotEmpty(Visuals.OverlaysOf(Player));

        sent = _host.Sent.Count;
        _host.ServerWorldSession = 2;
        VisualsOverlayRuntime.ServerPump();
        Assert.Empty(Visuals.OverlaysOf(Player));
        Assert.Equal(sent, _host.Sent.Count);

        Set(Player, Blood);
        VisualsOverlayRuntime.OnServerStopping();
        Assert.Empty(Visuals.OverlaysOf(Player));
        Set(Player, Blood);
        VisualsOverlayRuntime.Purge(Player);  // the player left
        Assert.Empty(Visuals.OverlaysOf(Player));
    }

    [Fact]
    public void A_wrong_argument_names_what_is_wrong_and_changes_nothing()
    {
        As(Mod("blood", 50));
        Assert.Equal("entity", Assert.Throws<ArgumentException>(() => Set(EntityId.None, Blood)).ParamName);
        foreach (var bad in new[]
        {
            Blood with { Strength = 1.5f }, Blood with { FadeTime = float.NaN }, Blood with { TileSize = 0f },
            Blood with { Opacity = -0.1f }, Blood with { Cover = 2f }, Blood with { Roughness = 1.1f },
            Blood with { Softness = -1f }, Blood with { Growth = (OverlayGrowth)7 },
        })
            Assert.Equal("layer", Assert.Throws<ArgumentOutOfRangeException>(() => Set(Player, bad)).ParamName);
        foreach (var path in new[] { "overlays/missing.png", "overlays/not.png", "../x.png", "" })
            Assert.Throws<ArgumentException>(() => Set(Player, Blood with { Texture = path }));
        Assert.Throws<ArgumentException>(() => Set(Player, Blood with { Key = new string('k', 257) }));
        Assert.Equal("fadeTime", Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.ClearOverlay(Player, "", -1f)).ParamName);
        Assert.Empty(Visuals.OverlaysOf(Player));
        As(null);
        Assert.Contains("mod code", Assert.Throws<InvalidOperationException>(() => Set(Player, Blood)).Message);
    }

    // ---- The client ----

    [Fact]
    public void A_host_draws_its_own_server_and_frees_an_image_nobody_uses()
    {
        _host.IsClient = true;
        _host.IsHosting = true;
        As(Mod("blood", 50));
        Set(Player, Blood with { Color = new Color(10, 20, 30), Growth = OverlayGrowth.Fade, Roughness = 0.25f });
        Set(new EntityId(30), Blood);
        Pump();
        var layer = Assert.Single(_host.Native[20]);
        Assert.Equal((64u, VisualsOverlayNative.FlagFade, 0x0A141Eu, 0.25f), (layer.Size, layer.Flags, layer.Rgb, layer.Roughness));
        Assert.Equal(-1f, Assert.Single(_host.Native[30]).Roughness);
        Assert.Equal(layer.Image, _host.Native[30][0].Image);
        Assert.Equal(1, _host.ImagesMade);

        Visuals.ClearOverlay(Player, "blood");
        Visuals.ClearOverlay(new EntityId(30), "blood");
        Pump();
        Assert.Empty(_host.Native);
        Assert.Single(_host.Images);  // kept a while: a layer set again doesn't decode it again
        _host.Now += 4 * 60_000;
        Pump();
        Assert.Single(_host.Images);  // the next fight comes minutes later
        _host.Now += 60_000;
        Pump();
        Assert.Empty(_host.Images);
        Set(Player, Blood);
        Pump();
        Assert.Equal(2, _host.ImagesMade);
    }

    [Fact]
    public void An_image_is_decoded_off_the_tick_and_what_is_drawn_stays_until_it_is_there()
    {
        _host.IsClient = true;
        _host.IsHosting = true;
        As(Mod("blood", 50));
        Set(Player, new OverlayLayer { Key = "ash" });
        Pump();
        Assert.Single(_host.Native[20]);

        _host.Deferred = [];
        Set(Player, Blood);
        Set(new EntityId(30), Blood);
        Visuals.ClearOverlay(Player, "ash");
        Pump();
        Assert.Equal(0, _host.ImagesMade);
        Assert.Single(_host.Deferred);  // read once for both
        Assert.Equal(0UL, Assert.Single(_host.Native[20]).Image);  // the ash, not a clean character for a moment
        _host.Deferred[0]();
        Pump();
        Assert.Equal(1, _host.ImagesMade);
        Assert.Equal(_host.Images.Keys.Single(), Assert.Single(_host.Native[20]).Image);
        Assert.Single(_host.Native[30]);

        // two more worlds before the first one's image is there: only the last world's is kept
        _host.Deferred.Clear();
        _host.ClientWorldSession = 2;
        Pump();
        _host.ClientWorldSession = 3;
        Pump();
        Assert.Equal(2, _host.Deferred.Count);
        foreach (var work in _host.Deferred.ToList()) work();
        Pump();
        Assert.Equal(_host.Images.Keys.Single(), Assert.Single(_host.Native[20]).Image);

        // and none after a disconnect
        _host.Deferred.Clear();
        _host.ClientWorldSession = 4;
        Pump();
        VisualsOverlayRuntime.OnClientDisconnected();
        Assert.Single(_host.Deferred)();
        Assert.Empty(_host.Images);
    }

    [Fact]
    public void Nothing_is_pushed_while_overlays_are_off_and_everything_again_in_a_new_world()
    {
        _host.IsClient = true;
        _host.IsHosting = true;
        _host.NativeOn = false;
        As(Mod("blood", 50));
        Assert.False(Visuals.OverlayAvailable);
        Assert.Throws<KilnUnavailableException>(() => Set(Player, Blood));

        _host.NativeOn = true;
        Set(Player, Blood);
        _host.NativeOn = false;
        Pump();
        Assert.Empty(_host.Native);
        _host.NativeOn = true;
        Pump();
        Assert.Single(_host.Native);

        var cleared = _host.ClearOwnerCalls;
        _host.ClientWorldSession = 2;
        Pump();
        Assert.Equal(cleared + 1, _host.ClearOwnerCalls);
        Assert.Single(_host.Native);
        Assert.Single(_host.Images);
    }

    [Fact]
    public void A_hosts_mod_that_Kiln_did_not_find_asks_with_its_first_call()
    {
        _host.IsClient = true;
        _host.IsHosting = true;
        _host.NativeOn = false;
        As(Mod("blood", 50));
        Assert.False(Visuals.OverlayAvailable);
        Assert.Equal(0, _host.Asked);  // a look asks for nothing
        Assert.Contains("restart the game", Assert.Throws<KilnUnavailableException>(() => Set(Player, Blood)).Message);
        Assert.Equal(1, _host.Asked);
        Assert.Contains("restart the game", Assert.Throws<KilnUnavailableException>(() => Visuals.SetLocalOverlayPreview(Blood)).Message);
        Assert.Equal(2, _host.Asked);

        _host.InTime = true;  // the game has not made its shaders yet: drawn at once
        Set(Player, Blood);
        Assert.Empty(_host.Native);
        Pump();
        Assert.Equal(20u, Assert.Single(_host.Native).Key);
        Assert.Equal(3, _host.Asked);

        _host.NativeOn = _host.InTime = false;  // refused is no reason to ask
        _host.Why = CapabilityReason.Faulted;
        Assert.Throws<KilnUnavailableException>(() => Set(new EntityId(30), Blood));
        Assert.Equal(3, _host.Asked);
    }

    [Fact]
    public void A_missing_mod_or_file_is_not_drawn_and_a_differing_file_is_said_once()
    {
        As(Mod("blood", 50));
        Set(Player, Blood);
        Set(Player, new OverlayLayer { Key = "tint", Color = new Color(90, 0, 0) });
        VisualsOverlayRuntime.SendSnapshot("peer");
        var sent = _host.Sent.Where(m => m.Peer is not null).ToList();

        Host Joiner()
        {
            var client = new Host { IsClient = true };
            VisualsOverlayRuntime.Reset(client);
            foreach (var (_, id, body) in sent)
                Assert.True(VisualsOverlayRuntime.OnWireMessage(false, id, body));
            return client;
        }

        var without = Joiner();
        Pump();
        Assert.Equal(0UL, Assert.Single(without.Native[20]).Image);  // the plain layer only
        Assert.Contains("not installed", Assert.Single(without.Logs));
        Assert.Contains("install it", without.Logs[0]);

        var other = Mod("blood", 51, tail: 9);
        var differs = Joiner();
        differs.Installed["blood"] = (other.Files, other.Info);
        Pump();
        Assert.Equal(2, differs.Native[20].Length);
        Assert.Contains("differs", Assert.Single(differs.Logs));
        Assert.Equal(Png(tail: 9), Assert.Single(differs.Images).Value);

        var empty = new ModContext(new ModInfo("blood", "blood", "1.0.0", Path.Combine(_root, "none")), new Logger(1), _root);
        var fileless = Joiner();
        fileless.Installed["blood"] = (empty.Files, empty.Info);
        Pump();
        Pump();
        Assert.Single(fileless.Native[20]);
        Assert.Contains("is not drawn", Assert.Single(fileless.Logs));
        empty.Retire();

        // a disconnect drops everything, and says so once
        var gone = new List<(EntityId, int)>();
        Visuals.OverlaysChanged += e => gone.Add((e, Visuals.OverlaysOf(e).Count));
        VisualsOverlayRuntime.OnClientDisconnected();
        Assert.Empty(fileless.Native);
        Assert.Empty(Visuals.OverlaysOf(Player));
        Assert.Equal([(Player, 0)], gone);
        Pump();
        VisualsOverlayRuntime.OnClientDisconnected();
        Assert.Single(gone);
    }

    // What a client with these mods of the server's sees and is told, when its game started without overlays.
    private Host JoinWithOverlaysOff(CapabilityReason why, string detail, params ModContext[] installed)
    {
        VisualsOverlayRuntime.SendSnapshot("peer");
        var sent = _host.Sent.Where(m => m.Peer is not null).ToList();
        var client = new Host { IsClient = true, NativeOn = false, Why = why, Detail = detail };
        foreach (var mod in installed) client.Installed[mod.Info.Id] = (mod.Files, mod.Info);
        VisualsOverlayRuntime.Reset(client);
        foreach (var (_, id, body) in sent) Assert.True(VisualsOverlayRuntime.OnWireMessage(false, id, body));
        for (var i = 0; i < 20; i++)
        {
            Pump();
            client.Now += 1000;
        }
        return client;
    }

    [Fact]
    public void A_joined_player_without_the_mod_is_told_once_what_to_do()
    {
        As(Mod("blood", 50));
        Set(Player, Blood);
        As(Mod("ash", 60));
        Set(new EntityId(30), new OverlayLayer { Key = "ash" });

        var client = JoinWithOverlaysOff(CapabilityReason.Policy, "no installed mod uses character overlays");
        var line = Assert.Single(client.Logs);
        Assert.Contains("ash, blood", line);
        Assert.Contains("restart the game", line);
        Assert.Contains("install blood", line);  // a plain colour needs no file
        Assert.True(client.Asked > 0);  // so a restart does help
        Assert.True(client.Asked < 3);

        // it is drawn as soon as it can be
        client.NativeOn = true;
        Pump();
        Assert.Single(client.Native[30]);
        Assert.Empty(client.Native.Where(n => n.Key == 20));

        // another server: said again
        VisualsOverlayRuntime.OnClientDisconnected();
        client.NativeOn = false;
        foreach (var (_, id, body) in _host.Sent.Where(m => m.Peer is not null)) VisualsOverlayRuntime.OnWireMessage(false, id, body);
        client.Logs.Clear();
        for (var i = 0; i < 20; i++, client.Now += 1000) Pump();
        Assert.Single(client.Logs);
    }

    [Fact]
    public void A_joined_player_whose_game_refuses_overlays_is_told_why()
    {
        var blood = Mod("blood", 50);
        As(blood);
        Set(Player, Blood);
        var client = JoinWithOverlaysOff(CapabilityReason.Faulted, "the graphics driver refused the character shader", blood);
        var line = Assert.Single(client.Logs);
        Assert.Contains("the graphics driver refused the character shader", line);
        Assert.DoesNotContain("install", line);
    }

    [Fact]
    public void One_texture_that_cannot_be_read_costs_no_other_layer_and_the_log_has_an_end()
    {
        As(Mod("blood", 50));
        Set(Player, Blood);
        Set(new EntityId(30), new OverlayLayer { Key = "tint" });
        VisualsOverlayRuntime.SendSnapshot("peer");
        var sent = _host.Sent.Where(m => m.Peer is not null).ToList();
        var client = new Host { IsClient = true };
        client.Installed["blood"] = (new ModFiles("", "blood", _ => throw new NotSupportedException("no such stream")), new object());
        VisualsOverlayRuntime.Reset(client);
        foreach (var (_, id, body) in sent) Assert.True(VisualsOverlayRuntime.OnWireMessage(false, id, body));
        Pump();
        Assert.Single(client.Native[30]);
        Assert.Contains("no such stream", Assert.Single(client.Logs));

        // a server with any number of mods this client lacks
        var styles = Enumerable.Range(1000, 500).Select(i => ((uint)i, Style("mod" + i, ""))).ToList();
        foreach (var body in VisualsOverlayWire.EncodeStyles(styles, VisualsWire.MaxMessageBytes))
            Assert.True(VisualsOverlayRuntime.OnWireMessage(false, VisualsOverlayWire.MsgStyles, body));
        var layers = styles.Select(s => new OverlayWireLayer(s.Item1, 0f, 1f, 0, 0, false)).ToList();
        foreach (var body in VisualsOverlayWire.EncodeEntities([new(20, false, layers)], false, VisualsWire.MaxMessageBytes))
            Assert.True(VisualsOverlayRuntime.OnWireMessage(false, VisualsOverlayWire.MsgEntities, body));
        Pump();
        Assert.InRange(client.Logs.Count, 2, 100);
    }

    [Fact]
    public void A_preview_takes_its_own_layers_place_for_this_client_only()
    {
        _host.IsClient = true;
        _host.IsHosting = true;
        var mine = Mod("blood", 50);
        var other = Mod("mud", 60);
        var me = new EntityId(10);
        As(other);
        Set(me, new OverlayLayer { Key = "mud", Color = new Color(1, 1, 1) });
        Set(me, new OverlayLayer { Key = "over", Color = new Color(2, 2, 2), Priority = 3 });
        As(mine);
        Set(me, new OverlayLayer { Key = "tint", Color = new Color(3, 3, 3) });
        var sent = _host.Sent.Count;

        uint[] Drawn()
        {
            Pump();
            return [.. _host.Native[10].Select(l => l.Rgb)];
        }

        Visuals.SetLocalOverlayPreview(new OverlayLayer { Key = "tint", Color = new Color(4, 4, 4) });
        Assert.Equal([0x010101u, 0x040404u, 0x020202u], Drawn());  // above the others of its priority, under the higher
        Assert.Equal(4, Visuals.LocalOverlayPreview("tint")!.Color.R);
        Assert.Equal(3, Visuals.OverlayOf(me, "tint")!.Layer.Color.R);  // the server's layer is what it was
        Assert.Equal(sent, _host.Sent.Count);

        Visuals.ClearLocalOverlayPreview("tint");
        Assert.Equal([0x030303u, 0x010101u, 0x020202u], Drawn());
        Assert.Null(Visuals.LocalOverlayPreview("tint"));

        Visuals.SetLocalOverlayPreview(new OverlayLayer { Key = "tint", Color = new Color(5, 5, 5) });
        _host.ClientWorldSession = 2;  // another world
        Assert.Equal([0x030303u, 0x010101u, 0x020202u], Drawn());

        Visuals.SetLocalOverlayPreview(new OverlayLayer { Key = "tint", Color = new Color(5, 5, 5) });
        As(null);
        mine.Retire();
        Assert.Equal([0x010101u, 0x020202u], Drawn());
    }

    [Fact]
    public void Fade_above_86400_and_png_above_4096_warn_once_while_wire_and_format_caps_refuse()
    {
        var mod = Mod("giant", 90);
        File.WriteAllBytes(Path.Combine(mod.Info.Directory, "overlays", "huge.png"), Png(size: 8192));
        File.WriteAllBytes(Path.Combine(mod.Info.Directory, "overlays", "too_huge.png"), Png(size: 65536));
        As(mod);

        Set(Player, Blood with { FadeTime = 100_000f });
        Assert.Equal(100_000f, Visuals.OverlayOf(Player, "blood")!.FadeRemaining);
        Assert.True(Visuals.ClearOverlay(Player, "blood", 120_000f));
        Assert.Single(_host.Logs, l => l.Contains("Warn:", StringComparison.Ordinal) && l.Contains("86400", StringComparison.Ordinal));
        Assert.Equal("layer", Assert.Throws<ArgumentOutOfRangeException>(() => Set(Player, Blood with { FadeTime = 5_000_000f })).ParamName);
        Assert.Equal("fadeTime", Assert.Throws<ArgumentOutOfRangeException>(() => Visuals.ClearOverlay(Player, "blood", 5_000_000f)).ParamName);

        Set(Player, Blood with { Key = "h1", Texture = "overlays/huge.png" });
        Set(Player, Blood with { Key = "h2", Texture = "overlays/huge.png" });
        Assert.Single(_host.Logs, l => l.Contains("Warn:", StringComparison.Ordinal) && l.Contains("4096", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => Set(Player, Blood with { Key = "too", Texture = "overlays/too_huge.png" }));
    }
}
