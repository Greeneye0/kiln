// SPDX-License-Identifier: MIT
// Kiln.Vfx's server -> client relay: the Kiln channel "kiln:vfx" v1 (required: false, so it never blocks a join; vanilla clients have no
// channel and see nothing new). The server has no VFX: server-side calls become messages to the Kiln clients that should see them,
// and a hosting client plays them itself. A client without the VFX (a mod's, not installed there) ignores it: the guard's rule.
//
// Entity ids: as in Kiln.Audio. On a client joined to a remote server the ids aren't proven to match, so PlayOn sends the entity's id AND
// its position: the client attaches to its entity of that id only when it stands within 10 m of the position (KILN_VFX_VERIFY), else plays at
// the position. Not for joiners: data routes (entities, sequences, buffs) are what reach them (docs/kiln/services/vfx.md).
// A body in fast flight (FastBody, since 0.2.0-dev.33.31): the check and the default send radius grow with its speed, the message ends
// with the metres to allow (an older client doesn't read them), and an effect that lasts is tied to the body or not played at all. An older
// client would leave that one hanging at the place in the message, so past the usual radius it goes out as MsgFar, which such a client drops.
using System.Numerics;

namespace Kiln;

internal static class VfxRelay
{
    public const string ChannelName = "kiln:vfx";
    public const string ChannelVersion = "1";

    // PlayMsg.Kind
    public const byte KindAt = 1, KindOn = 2, KindFor = 3;

    // MsgMove since 0.2.0-dev.32.12: a message id an older client does not know is dropped by kiln.net (the effect stays where it is)
    private const ushort MsgPlay = 1, MsgStop = 2, MsgParam = 3, MsgMove = 4, MsgFar = 5;
    private const float VerifyRadius = 10f;
    private const float DefaultRadius = 120f;  // most VFX cull at 75 m (docs/re/vfx.md section 2)

    internal sealed record PlayMsg(byte Kind, Guid Vfx, WorldPosition At, Quaternion Rotation, float Scale, EntityId Entity, byte Slot,
        Vector3 Local, Vector3 World, Quaternion OffsetRotation, long LifetimeNs, uint Token, IReadOnlyList<VfxParam> Params, float Check = 0);
    internal sealed record FarMsg(PlayMsg Play);  // since 0.2.0-dev.33.31
    internal sealed record StopMsg(uint Token, bool Immediate);
    internal sealed record ParamMsg(uint Token, VfxParam Param);
    internal sealed record MoveMsg(uint Token, WorldPosition At, Quaternion? Rotation);

    private static readonly object Lock = new();
    private static NetChannel? _channel;
    private static uint _nextToken;
    private static readonly Dictionary<uint, VfxHandle> HostLocal = new();   // server token -> the host's own VFX
    private static readonly Dictionary<uint, VfxHandle> Received = new();    // client: server token -> local VFX
    private static int _pruneReceived = 1024;                                  // client: past this many, what ended is dropped
    private static readonly Dictionary<uint, ModContext?> Loops = new();     // server: tokens with no end of their own, by owner
    private static readonly Dictionary<uint, Sent_> Tokens = new();          // server: what Vfx.TryGet reads of a relayed effect (since 0.2.0-dev.33.28)
    private static long _sent, _received, _seq;

    /// <summary>Server: a relayed effect while the server can know it plays, with the last value it gave under each name (the play's
    /// parameters, then each <see cref="Vfx.Set(VfxHandle,string,float)"/>) for <see cref="Vfx.TryGet(VfxHandle,string,out float)"/>.
    /// Since 0.2.0-dev.33.28.</summary>
    private sealed class Sent_(ModContext? owner, double? ends, long seq)
    {
        public ModContext? Owner { get; } = owner;
        public double? Ends { get; } = ends;  // its lifetime, or 60 s for a one-shot without one; null: until stopped
        public long Seq { get; } = seq;
        public readonly List<VfxParam> Values = [];  // the last value per name, oldest set first (under Lock)
    }

    /// <summary>How many relayed effects that run until stopped the server keeps at least for TryGet: no client tells the server
    /// an effect ended, so this bounds its memory. It matches the 16,384 live effects a client's kiln.vfx holds. Past twice as many,
    /// the oldest beyond it are forgotten (TryGet false; a Set or Stop of one still goes to every client).</summary>
    internal const int KeepUnended = 16384;

    /// <summary>The most names one relayed effect's record keeps: a VFX has at most 32 parameters kiln.vfx reads. Past it, the name
    /// set longest ago is forgotten.</summary>
    internal const int KeepNames = 32;

    /// <summary>How long the server takes a one-shot without a lifetime to play: the longest kiln.vfx lets a game VFX's one-shot
    /// run (1 to 60 s, from its resource); the server has no VFX to ask.</summary>
    internal const double OneShotSeconds = 60;

    /// <summary>Tests: the clock in seconds in place of the process's (null: the real one).</summary>
    internal static double? NowOverride;

    private static double Now => NowOverride ?? Environment.TickCount64 / 1000.0;

    /// <summary>Tests: a body's velocity in place of the world's (null: the real one).</summary>
    internal static Func<EntityId, Vector3?>? VelocityOverride;

    /// <summary>Tests: what <see cref="Play"/> would send to those near (within the first metres as <see cref="PlayMsg"/>, from there
    /// to the second as <see cref="FarMsg"/>), in place of the send (null: the channel).</summary>
    internal static Action<float, float, PlayMsg>? NearOverride;

    // Tick thread. The speed a body is counted at (FastBody): 0 when it stands, walks, runs, or says nothing.
    private static float Speed(EntityId e)
    {
        try
        {
            if (VelocityOverride is { } fake) return fake(e) is { } f ? FastBody.Speed(f) : 0;
            return World.TryRead<Vector3>(e, "Velocity", out var v) ? FastBody.Speed(v) : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    public static bool Open => _channel is not null;
    public static long Sent => Interlocked.Read(ref _sent);
    public static long ReceivedCount => Interlocked.Read(ref _received);

    /// <summary>A Kiln client with the relay channel is connected (server side), or this host's own client can play.</summary>
    public static bool HasListeners
    {
        get
        {
            if (_channel is null) return Client.IsHosting && VfxCore.LocalAvailable;
            try
            {
                return (Client.IsHosting && VfxCore.LocalAvailable) ||
                       Network.Peers.Any(p => p.State == NetPeerState.Ready && p.HasChannel(ChannelName));
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>Opens the channel (Kiln's own, not the calling mod's). Idempotent; fails soft without kiln.net.</summary>
    public static void Start()
    {
        lock (Lock)
        {
            if (_channel is not null || !Network.Available) return;
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = null;
            try
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<PlayMsg>(MsgPlay, EncodePlay, DecodePlay, static (m, ctx) => { if (!FromOwnServer()) OnPlay(m, ctx); }, NetDirection.ToClient)
                    .Register<StopMsg>(MsgStop, static (m, w) => w.UInt32(m.Token).Bool(m.Immediate),
                        static (ref NetReader r) => new StopMsg(r.UInt32(), r.Bool()), static (m, ctx) => { if (!FromOwnServer()) OnStop(m, ctx); },
                        NetDirection.ToClient)
                    .Register<ParamMsg>(MsgParam, static (m, w) => WriteParam(w.UInt32(m.Token), m.Param),
                        static (ref NetReader r) => new ParamMsg(r.UInt32(), ReadParam(ref r)), static (m, ctx) => { if (!FromOwnServer()) OnParam(m, ctx); },
                        NetDirection.ToClient)
                    .Register<MoveMsg>(MsgMove, EncodeMove, DecodeMove, static (m, ctx) => { if (!FromOwnServer()) OnMove(m, ctx); },
                        NetDirection.ToClient)
                    .Register<FarMsg>(MsgFar, static (m, w) => EncodePlay(m.Play, w), static (ref NetReader r) => new FarMsg(DecodePlay(ref r)),
                        static (m, ctx) => { if (!FromOwnServer()) OnPlay(m.Play, ctx); }, NetDirection.ToClient);
            }
            catch (Exception e)
            {
                VfxLog.Warn($"relay channel {ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    private static NetWriter WriteQuat(NetWriter w, Quaternion q) => w.Single(q.X).Single(q.Y).Single(q.Z).Single(q.W);
    private static Quaternion ReadQuat(ref NetReader r) => new(r.Single(), r.Single(), r.Single(), r.Single());
    private static NetWriter WriteVec(NetWriter w, Vector3 v) => w.Single(v.X).Single(v.Y).Single(v.Z);
    private static Vector3 ReadVec(ref NetReader r) => new(r.Single(), r.Single(), r.Single());
    private static NetWriter WriteParam(NetWriter w, VfxParam p) => w.UInt32(p.Hash).UInt32(p.Type).Bytes(p.Data);
    private static VfxParam ReadParam(ref NetReader r) => new(r.UInt32(), r.UInt32(), r.Bytes(16));

    internal static void EncodePlay(PlayMsg m, NetWriter w)
    {
        w.Byte(m.Kind).Guid(m.Vfx).Position(m.At);
        WriteQuat(w, m.Rotation);
        w.Single(m.Scale).Entity(m.Entity).Byte(m.Slot);
        WriteVec(w, m.Local);
        WriteVec(w, m.World);
        WriteQuat(w, m.OffsetRotation);
        w.Int64(m.LifetimeNs).UInt32(m.Token).Byte((byte)m.Params.Count);
        foreach (var p in m.Params) WriteParam(w, p);
        if (m.Check > 0) w.Single(m.Check);  // last: a client from before it stops reading here
    }

    internal static PlayMsg DecodePlay(ref NetReader r)
    {
        var kind = r.Byte();
        var vfx = r.Guid();
        var at = r.Position3();
        var rot = ReadQuat(ref r);
        var scale = r.Single();
        var entity = r.Entity();
        var slot = r.Byte();
        var local = ReadVec(ref r);
        var world = ReadVec(ref r);
        var orot = ReadQuat(ref r);
        var life = r.Int64();
        var token = r.UInt32();
        var n = Math.Min((int)r.Byte(), 16);
        var ps = new List<VfxParam>(n);
        for (var i = 0; i < n; i++) ps.Add(ReadParam(ref r));
        var check = r.Remaining >= 4 ? r.Single() : 0;
        return new PlayMsg(kind, vfx, at, rot, scale, entity, slot, local, world, orot, life, token, ps, check);
    }

    // token, position, then a rotation flag and the rotation when there is one
    internal static void EncodeMove(MoveMsg m, NetWriter w)
    {
        w.UInt32(m.Token).Position(m.At).Bool(m.Rotation.HasValue);
        if (m.Rotation is { } q) WriteQuat(w, q);
    }

    internal static MoveMsg DecodeMove(ref NetReader r)
    {
        var token = r.UInt32();
        var at = r.Position3();
        return new MoveMsg(token, at, r.Bool() ? ReadQuat(ref r) : null);
    }

    private static uint NextToken()
    {
        lock (Lock)
        {
            _nextToken = (_nextToken + 1) & ~VfxCore.RemoteBit;
            if (_nextToken == 0) _nextToken = 1;
            return _nextToken | VfxCore.RemoteBit;
        }
    }

    // ---- server side (tick thread) ----

    public static VfxHandle Play(byte kind, Guid vfx, WorldPosition at, Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset,
        long lifetimeNs, VfxParams? parameters, float radius, EntityId player)
    {
        Start();
        var token = NextToken();
        var owner = VfxCore.Caller();  // watched: its loops stop and its records go when it unloads, also on a dedicated server
        var ps = parameters?.Items.Take(16).ToList() ?? [];
        var speed = kind == KindOn ? Speed(entity) : 0;
        var check = FastBody.Check(speed, VerifyRadius);
        var m = new PlayMsg(kind, vfx, at, rotation ?? Quaternion.Identity, scale, entity, (byte)slot, offset.Local, offset.World,
            offset.Rotation ?? Quaternion.Identity, lifetimeNs, token, ps, check);
        // Who is near: with no radius given, a fast body's effect also goes to those it reaches within seconds. A given radius is the mod's.
        var far = radius > 0 ? radius : DefaultRadius + speed * FastBody.ReachLead;
        var near = radius > 0 || lifetimeNs == 0 ? far : DefaultRadius;  // from there on, what lasts is a FarMsg
        var n = 0;
        if (NearOverride is { } fake && kind != KindFor && radius >= 0) fake(near, far, m);
        else if (_channel is { } ch)
        {
            Services.RequireTickThread("Vfx (server relay)");
            n = kind == KindFor ? (ch.SendTo(player, m) ? 1 : 0)
                : radius < 0 ? ch.SendToAll(m)
                : ch.SendNear(at, near, m) + (far > near ? SendFar(ch, m, near, far) : 0);
            Interlocked.Add(ref _sent, n);
        }
        if (lifetimeNs < 0)
            lock (Lock) Loops[token] = owner;
        Remember(token, owner, lifetimeNs, ps);
        // a hosting client plays the server's VFX itself, at once; the copy the channel sends its own player is dropped on arrival (FromOwnServer)
        if (Client.IsHosting && VfxCore.LocalAvailable && (kind != KindFor || player == Client.LocalPlayer))
        {
            var local = PlayHere(kind, vfx, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters, check);
            if (!local.IsNone)
                lock (Lock) HostLocal[token] = local;
        }
        VfxLog.Debug($"relay {KindName(kind)} {vfx} -> {n} Kiln client(s){(Client.IsHosting ? " + the host" : "")} (token {token & ~VfxCore.RemoteBit})");
        return new VfxHandle(token);
    }

    private static int SendFar(NetChannel ch, PlayMsg m, float near, float far)
    {
        var n = 0;
        foreach (var p in Network.Peers)
        {
            if (p.State != NetPeerState.Ready || p.Player.IsNone) continue;
            double d;
            try
            {
                d = World.Transform(p.Player)?.Position.DistanceTo(m.At) ?? 0;
            }
            catch (Exception)
            {
                continue;
            }
            if (d > near && d <= far && ch.SendTo(p, new FarMsg(m))) n++;
        }
        return n;
    }

    private static VfxHandle PlayHere(byte kind, Guid vfx, WorldPosition at, Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset,
        long lifetimeNs, VfxParams? parameters, float check = 0)
    {
        if (kind != KindOn) return VfxCore.PlayLocal(vfx, VfxNative.At, at, rotation, scale, EntityId.None, Slot.Root, default, lifetimeNs, parameters);
        // Without its body the effect plays at the place in the message. A fast body has left that place: what lasts is not left there.
        var stays = check > 0 && lifetimeNs != 0 ? 0 : VfxNative.At;
        return VfxCore.PlayLocal(vfx, VfxNative.On | VfxNative.Verify | stays, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters,
            FastBody.Allowed(check, VerifyRadius));
    }

    public static void Stop(VfxHandle h, bool immediate)
    {
        VfxHandle local;
        lock (Lock)
        {
            HostLocal.Remove(h.Value, out local);
            Loops.Remove(h.Value);
        }
        if (!local.IsNone) Vfx.Stop(local, immediate);
        SendStop(h.Value, immediate);
        lock (Lock) Tokens.Remove(h.Value);  // once the stop went out: a stop that threw (off the tick thread) leaves it playing on the clients
    }

    private static void SendStop(uint token, bool immediate)
    {
        if (_channel is { } ch && !Client.IsClientThread)
        {
            Services.RequireTickThread("Vfx.Stop (server relay)");
            Interlocked.Add(ref _sent, ch.SendToAll(new StopMsg(token, immediate)));
        }
    }

    public static void Set(VfxHandle h, VfxParam param)
    {
        VfxHandle local;
        lock (Lock) HostLocal.TryGetValue(h.Value, out local);
        if (!local.IsNone) VfxCore.SetLocal(local, param);
        if (_channel is { } ch && !Client.IsClientThread)
        {
            Services.RequireTickThread("Vfx.Set (server relay)");
            Interlocked.Add(ref _sent, ch.SendToAll(new ParamMsg(h.Value, param)));
        }
        lock (Lock)
            if (Tokens.TryGetValue(h.Value, out var s) && Plays(s)) Note(s, param);
    }

    // ---- the server's record of a relayed effect (Vfx.TryGet; since 0.2.0-dev.33.28) ----

    private static void Remember(uint token, ModContext? owner, long lifetimeNs, IReadOnlyList<VfxParam> values)
    {
        double? ends = lifetimeNs switch
        {
            < 0 => null,
            0 => Now + OneShotSeconds,
            _ => Now + lifetimeNs / 1e9,
        };
        lock (Lock)
        {
            var s = new Sent_(owner, ends, ++_seq);
            foreach (var v in values) Note(s, v);
            Tokens[token] = s;
            if (Tokens.Count > 2 * KeepUnended) PruneTokens();
        }
    }

    // Under Lock: the last value per name, the newest last; the name set longest ago goes past KeepNames.
    private static void Note(Sent_ s, VfxParam v)
    {
        s.Values.RemoveAll(p => p.Hash == v.Hash);
        if (s.Values.Count >= KeepNames) s.Values.RemoveAt(0);
        s.Values.Add(v);
    }

    // Under Lock: forgets what has run out, then the oldest of more than KeepUnended without a known end.
    private static void PruneTokens()
    {
        var now = Now;
        foreach (var k in Tokens.Where(kv => kv.Value.Ends is { } end && end <= now).Select(kv => kv.Key).ToList()) Tokens.Remove(k);
        var unended = Tokens.Where(kv => kv.Value.Ends is null).OrderBy(kv => kv.Value.Seq).Select(kv => kv.Key).ToList();
        for (var i = 0; i < unended.Count - KeepUnended; i++) Tokens.Remove(unended[i]);
    }

    private static bool Plays(Sent_ s) => s.Ends is not { } end || end > Now;

    /// <summary>Server: the last value given under <paramref name="hash"/> to a relayed effect, while the server can know it
    /// plays, when it is of <paramref name="type"/> and <paramref name="into"/>'s size; else false. Any thread.</summary>
    public static bool TryRead(uint token, uint hash, uint type, Span<byte> into)
    {
        lock (Lock)
        {
            if (!Tokens.TryGetValue(token, out var s) || !Plays(s)) return false;
            var v = s.Values.FindLast(p => p.Hash == hash);
            if (v.Data is null || v.Type != type || v.Data.Length != into.Length) return false;
            v.Data.CopyTo(into);
            return true;
        }
    }

    /// <summary>Tests: how many relayed effects the server keeps a record of.</summary>
    internal static int Recorded
    {
        get
        {
            lock (Lock) return Tokens.Count;
        }
    }

    /// <summary>Server side: moves the host's own copy and sends the move to every Kiln client (the clients that play the effect
    /// move theirs). <see cref="VfxMoveResult.Unavailable"/> without the channel and without a copy here.</summary>
    public static VfxMoveResult Move(VfxHandle h, WorldPosition to, Quaternion? rotation)
    {
        VfxHandle local;
        lock (Lock) HostLocal.TryGetValue(h.Value, out local);
        var here = local.IsNone ? VfxMoveResult.NotFound : VfxCore.MoveLocal(local, to, rotation);
        if (_channel is { } ch && !Client.IsClientThread)
        {
            Services.RequireTickThread("Vfx.Move (server relay)");
            Interlocked.Add(ref _sent, ch.SendToAll(new MoveMsg(h.Value, to, rotation)));
            // the host's copy knows when the effect follows an entity: so does every client's
            return here == VfxMoveResult.Attached ? here : VfxMoveResult.Sent;
        }
        return local.IsNone ? VfxMoveResult.Unavailable : here;
    }

    /// <summary>A mod unloads: its loops on clients stop too; nothing else would ever end them.</summary>
    public static void Retire(ModContext mod)
    {
        List<uint> tokens;
        lock (Lock)
        {
            tokens = Loops.Where(kv => ReferenceEquals(kv.Value, mod)).Select(kv => kv.Key).ToList();
            foreach (var t in tokens) Loops.Remove(t);
            // its records go at once, also of one-shots that may still play: TryGet reads false for them from now on
            foreach (var t in Tokens.Where(kv => ReferenceEquals(kv.Value.Owner, mod)).Select(kv => kv.Key).ToList()) Tokens.Remove(t);
        }
        if (tokens.Count == 0) return;
        try
        {
            foreach (var t in tokens) Stop(new VfxHandle(t), false);
        }
        catch (Exception e)
        {
            VfxLog.Warn($"{mod.Info.Id} unloaded: its relayed loops could not be stopped here: {e.Message}");
        }
    }

    // ---- client side ----

    /// <summary>A hosting client is connected only to its own server, which has already played the VFX here (<see cref="Play"/>): its own
    /// player is a network peer as well, so the message would play it a second time.</summary>
    private static bool FromOwnServer()
    {
        if (!Client.IsHosting) return false;
        Interlocked.Increment(ref _received);
        return true;
    }

    private static void OnPlay(PlayMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        VfxParams? ps = null;
        if (m.Params.Count > 0)
        {
            ps = new VfxParams();
            ps.Items.AddRange(m.Params);
        }
        // The wire byte is a stable Kiln id. PlayLocal resolves its name on this client, or refuses it.
        var slot = (Slot)m.Slot;
        var h = PlayHere(m.Kind, m.Vfx, m.At, m.Rotation, m.Scale, m.Entity, slot, new Offset(m.Local, m.World, m.OffsetRotation), m.LifetimeNs, ps,
            m.Check);
        lock (Lock)
        {
            if (Received.Count > _pruneReceived)
            {
                Prune();
                _pruneReceived = Math.Max(1024, 2 * Received.Count);   // thousands running: don't look at each of them for every message
            }
            if (!h.IsNone) Received[m.Token] = h;
        }
        VfxLog.Debug($"server VFX {KindName(m.Kind)} {m.Vfx} -> {h}");
    }

    private static void OnStop(StopMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        VfxHandle h;
        lock (Lock) Received.Remove(m.Token, out h);
        if (!h.IsNone) Vfx.Stop(h, m.Immediate);
    }

    private static void OnParam(ParamMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        VfxHandle h;
        lock (Lock) Received.TryGetValue(m.Token, out h);
        if (!h.IsNone) VfxCore.SetLocal(h, m.Param);
    }

    private static void OnMove(MoveMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        VfxHandle h;
        lock (Lock) Received.TryGetValue(m.Token, out h);
        if (h.IsNone) return;
        if (!VfxCore.UsableMovePosition(m.At)) return;
        VfxCore.MoveLocal(h, m.At, m.Rotation is { } q && VfxCore.UsableRotation(q) ? q : null);
    }

    // ---- test seam: the receive side in one process ----

    public static VfxHandle Loopback(Guid vfx, WorldPosition at, float scale, EntityId entity, Slot slot, Offset offset, long lifetimeNs, VfxParams? parameters,
        float check = 0)
    {
        var token = NextToken();
        var w = new NetWriter();
        EncodePlay(new PlayMsg(KindOn, vfx, at, Quaternion.Identity, scale, entity, (byte)slot, offset.Local, offset.World, offset.Rotation ?? Quaternion.Identity,
            lifetimeNs, token, parameters?.Items.Take(16).ToList() ?? [], check), w);
        var r = new NetReader(w.WrittenSpan);
        OnPlay(DecodePlay(ref r), default!);
        lock (Lock) return Received.TryGetValue(token, out var h) ? h : VfxHandle.None;
    }

    public static void LoopbackStop(VfxHandle local)
    {
        uint token;
        lock (Lock) token = Received.FirstOrDefault(kv => kv.Value == local).Key;
        var w = new NetWriter();
        w.UInt32(token).Bool(false);
        var r = new NetReader(w.WrittenSpan);
        OnStop(new StopMsg(r.UInt32(), r.Bool()), default!);
    }

    private static void Prune()
    {
        foreach (var k in Received.Where(kv => !Vfx.IsPlaying(kv.Value)).Select(kv => kv.Key).ToList()) Received.Remove(k);
    }

    private static string KindName(byte k) => k switch { KindAt => "at", KindOn => "on", KindFor => "for-player", _ => "?" };
}

/// <summary>Started by the service autostart (or the first use of Kiln.Vfx): opens the relay channel so a client receives server VFX even
/// when none of its mods touched Kiln.Vfx.</summary>
internal static class VfxStartup
{
    private static int _started;

    static VfxStartup() => Ensure();

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            VfxRelay.Start();
            ScreenRelay.Start();
            NightLightRelay.Start();
            VfxCaps.Rows.Ensure();
            ServiceTick.Add("kiln vfx names", VfxNames.Drain);
            // the budget's CapacityChangedEvent and the VFX definitions' DefinitionRegistrationChangedEvent: read every 25 steps while
            // someone listens, nothing otherwise
            ServiceTick.Add("kiln vfx budget", static (in TickInfo t) => VfxBudgetWatch.Tick(t.Step));
            unsafe
            {
                VfxLog.Info($"Kiln.Vfx up: {(VfxNative.T != null ? "kiln.vfx present (client playback)" : "no kiln.vfx (server: relay only)")}, " +
                            $"relay channel {(VfxRelay.Open ? VfxRelay.ChannelName + " v" + VfxRelay.ChannelVersion + " open" : "off (no kiln.net)")}");
            }
        }
        catch (Exception e)
        {
            VfxLog.Warn($"startup: {e.Message}");
        }
    }
}
