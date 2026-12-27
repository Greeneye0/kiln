// SPDX-License-Identifier: MIT
// Kiln.Vfx's server -> client relay: the Kiln channel "kiln:vfx" v1 (required: false, so it never blocks a join; vanilla clients have no
// channel and see nothing new). The server has no VFX: server-side calls become messages to the Kiln clients that should see them,
// and a hosting client plays them itself. A client without the VFX (a mod's, not installed there) ignores it: the guard's rule.
//
// Entity ids: as in Kiln.Audio. On a client joined to a remote server the ids aren't proven to match, so PlayOn sends the entity's id AND
// its position: the client attaches to its entity of that id only when it stands within 10 m of the position (KILN_VFX_VERIFY), else plays at
// the position. A play is sent once, to those there at the time, and not to joiners: data routes (entities, sequences, buffs) are what reach
// them (docs/kiln/services/vfx.md). The exception since 1.0 is an effect with ground decals, which stays on the ground: the server keeps who
// got it and sends it, with its `age`, to Kiln players who come into range later (Resend). One on an entity it sends again now and then: a
// client may get the entity after the effect, and loses both when the entity goes out of its sight.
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

    // ---- ground decals: who is there to get them (since 1.0) ----

    /// <summary>A Kiln client the server can send to: its connection (a reconnect is another one) and where its player is, null when it
    /// is not known.</summary>
    internal readonly record struct Viewer(object Peer, WorldPosition? At);

    /// <summary>Who gets a decal effect again: the play's radius (0: the default, negative: everyone), and when each connection is due the
    /// next send of it (never, for one that stays where it was played).</summary>
    private sealed class Audience(float radius, bool follows)
    {
        private readonly Dictionary<object, double> _next = [];
        public float Radius { get; } = radius;
        public double? GoneSince;  // since when its entity has not been there

        public void Sent(object peer) =>
            _next[peer] = !follows ? double.PositiveInfinity : Now + (_next.ContainsKey(peer) ? FollowSeconds : FollowSoonSeconds);

        public bool Has(object peer) => _next.ContainsKey(peer);
        public bool Due(object peer) => !_next.TryGetValue(peer, out var at) || at <= Now;

        public void Keep(HashSet<object> connected)
        {
            foreach (var p in _next.Keys.Where(p => !connected.Contains(p)).ToList()) _next.Remove(p);
        }
    }

    /// <summary>The hosting client's own player among the viewers: it is sent nothing, its copy is <see cref="HostLocal"/>'s.</summary>
    private static readonly object HostPeer = new();

    /// <summary>When a client that has an effect on an entity is sent it again, in seconds: soon after the play (an entity spawned with its
    /// effect gets to the client after it), then at this pace. A client whose copy follows the entity drops it. And how long the
    /// server looks for an entity that is not there.</summary>
    internal const double FollowSoonSeconds = 1, FollowSeconds = 5, GoneSeconds = 60;

    /// <summary>How often the server looks for players who lack a running decal effect, in ticks, and how many it sends one of them at a
    /// time, what the player lacks first, nearest first: the rest follow at the next look.</summary>
    internal const int ResendEveryTicks = 30, ResendPerPeer = 32;

    /// <summary>A looping block played without a lifetime ends on a client after its kill time, which kiln-vfxcook makes 10 s or more.</summary>
    internal const double LoopKillSeconds = 10;

    private const double MaxAge = 1_000_000;  // KX_MAX_AGE
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, VfxLength> DecalLengths = new();
    private static readonly HashSet<uint> Running = [];  // server: the relayed effects with decals that players may still lack, under Lock
    private static int _ticks;

    // The server's view of its clients, the send to one of them, and where an entity is: tests replace the three.
    internal static Func<List<Viewer>> Viewers = ServerViewers;
    internal static Func<Viewer, PlayMsg, bool> SendPlay = static (v, m) => _channel is { } ch && ch.SendTo((NetPeer)v.Peer, m);
    internal static Func<EntityId, WorldPosition?> EntityAt = PositionOf;
    /// <summary>An entity's serial (EntityRef); 0 when it can't be told.</summary>
    internal static Func<EntityId, ulong> SerialOf = static e =>
    {
        try
        {
            return !e.IsNone && Game.IsTickThread && EntityRef.Of(e) is { IsNone: false } r ? r.Serial : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    };

    /// <summary>Kiln.Blocks: the VFX block <paramref name="vfx"/> draws ground decals and runs <paramref name="length"/> (null: it has
    /// none).</summary>
    internal static void NoteDecals(Guid vfx, VfxLength? length)
    {
        if (length is { } l) DecalLengths[vfx] = l;
        else DecalLengths.TryRemove(vfx, out _);
    }

    internal static VfxLength? DecalLength(Guid vfx) => DecalLengths.TryGetValue(vfx, out var l) ? l : null;

    private static WorldPosition? PositionOf(EntityId entity)
    {
        try
        {
            return World.Position(entity);
        }
        catch (Exception)
        {
            return null;
        }
    }

    // Every Ready Kiln client with this channel; the host's own player, which plays the server's VFX itself, as HostPeer.
    private static List<Viewer> ServerViewers()
    {
        List<Viewer> all = [];
        if (_channel is null) return all;
        var host = Client.IsHosting ? Client.LocalPlayer : EntityId.None;
        if (!host.IsNone && VfxCore.LocalAvailable) all.Add(new Viewer(HostPeer, EntityAt(host)));
        foreach (var p in Network.Peers)
        {
            if (p.State != NetPeerState.Ready || !p.HasChannel(ChannelName) || (!host.IsNone && p.Player == host)) continue;
            all.Add(new Viewer(p, p.Player.IsNone ? null : EntityAt(p.Player)));
        }
        return all;
    }

    // speed: a fast body's (FastBody), whose effect also goes to those it reaches within seconds; a given radius is the mod's.
    private static bool InRange(Viewer v, WorldPosition at, float radius, float speed) =>
        radius < 0 || (v.At is { } p && p.DistanceTo(at) <= Reach(radius, speed));

    private static float Reach(float radius, float speed) => radius > 0 ? radius : DefaultRadius + speed * FastBody.ReachLead;

    private static readonly object Lock = new();
    private static NetChannel? _channel;
    private static uint _nextToken;
    private static readonly Dictionary<uint, VfxHandle> HostLocal = new();   // server token -> the host's own VFX

    /// <summary>Tests: the host's own copies noted, and the count past which the ended ones are forgotten.</summary>
    internal static int HostLocalCount
    {
        get { lock (Lock) return HostLocal.Count; }
    }

    internal const int HostLocalPruneAt = 1024;
    private static int _hostPruneAt = HostLocalPruneAt;   // under Lock: HostLocal.Count that makes a note clean up

    // Under Lock: notes the host's own copy of a relayed effect. A one-shot's copy is forgotten only by a stop: past the
    // bound, the copies that ended go (a stop or a set of one does nothing then anyway); what still plays is kept, and the
    // bound moves to twice that.
    private static void NoteHostLocalLocked(uint token, VfxHandle local)
    {
        HostLocal[token] = local;
        if (HostLocal.Count <= _hostPruneAt) return;
        foreach (var k in HostLocal.Where(kv => !Vfx.IsPlaying(kv.Value)).Select(kv => kv.Key).ToList()) HostLocal.Remove(k);
        _hostPruneAt = Math.Max(HostLocalPruneAt, 2 * HostLocal.Count);
    }
    private static readonly Dictionary<uint, VfxHandle> Received = new();    // client: server token -> local VFX
    private static int _pruneReceived = 1024;                                  // client: past this many, what ended is dropped
    private static readonly Dictionary<uint, ModContext?> Loops = new();     // server: tokens with no end of their own, by owner
    private static readonly Dictionary<uint, Sent_> Tokens = new();          // server: what Vfx.TryGet, Info and State read of a relayed effect (TryGet since 0.2.0-dev.33.28, the rest since 1.0)
    private static readonly Queue<uint> UnloadStops = new();  // server: an unloaded mod's relayed loops, StopsPerTick a tick
    private static IDisposable? _tick, _stopping;
    private static long _sent, _received, _seq;

    /// <summary>How many stops of an unloaded mod's relayed effects go out per server tick. A mod that left thousands of effects
    /// running until stopped must not send all their stops in one step: kiln.net's queue of frames the game refuses for now holds
    /// 8192 for all clients together, and other mods' messages wait in it too (as Kiln.Audio's relay).</summary>
    internal const int StopsPerTick = 256;

    /// <summary>Server: a relayed effect as the server sent it, for <see cref="Vfx.Info"/> and <see cref="Vfx.State"/>: the play, the
    /// last move, and how it ended (a stop, its mod unloading, its hosted world closing, its lifetime), kept
    /// <see cref="KeepEndedSeconds"/> past its end as kiln.vfx keeps an ended handle. While the server can know it plays, the last
    /// value it gave under each name (the play's parameters, then each <see cref="Vfx.Set(VfxHandle,string,float)"/>) for <see cref="Vfx.TryGet(VfxHandle,string,out float)"/>.
    /// TryGet since 0.2.0-dev.33.28, the rest since 1.0. Every field under Lock.</summary>
    private sealed class Sent_(ModContext? owner, double? ends, long seq, long session)
    {
        public ModContext? Owner { get; set; } = owner;  // null once its mod unloaded: the record holds no unloaded mod
        public double? Ends { get; } = ends;  // its lifetime, or 60 s for a one-shot without one; null: until stopped
        public long Seq { get; } = seq;
        public long Session { get; } = session;  // the server world it played in (Lifecycle.ServerSession)
        public bool WorldEnded;  // its server world ended while it played (a hosted world closed)
        public readonly List<VfxParam> Values = [];  // the last value per name, oldest set first; emptied when it ends
        public byte Kind;
        public WorldPosition At;      // the play's position, then the last move's
        public Quaternion? Rotation;  // PlayAt's, then the last move's that gave one
        public float Scale;
        public EntityId Entity;
        public ulong EntitySerial;  // the entity's when it began (EntityRef); 0: can't be told
        public bool Replaced;
        public Slot Slot;
        public Offset Offset;
        public long LifetimeNs;
        public double? StoppedAt;  // Stop or its mod's unload; null while only its lifetime can end it
        public Guid Vfx;
        public double Started;
        public float Age0;          // the `age` the play gave, as the modules read it
        public float Speed0;        // and its `speed`: the length follows this one, whatever a Set says later
        public bool Kiln;           // a Kiln VFX: it has `age`
        public Audience? Again;     // an effect with decals, while it can still be sent to who lacks it

        /// <summary>When it ended as the server knows it, or null while it plays.</summary>
        public double? EndedAt(double now) => StoppedAt ?? (Ends is { } end && end <= now ? end : null);
    }

    /// <summary>How long the server keeps a relayed effect's record after it ended (<see cref="Vfx.State"/> answers
    /// <see cref="VfxState.Stopped"/>), as kiln.vfx keeps a client's ended handle; then it reads <see cref="VfxState.None"/>.</summary>
    internal const double KeepEndedSeconds = 60;

    /// <summary>How many relayed effects the server keeps at least for TryGet, the newest: no client tells the server an effect
    /// ended, and a play's lifetime can be as long as a mod likes, so this bounds its memory. It matches the 16,384 live effects a
    /// client's kiln.vfx holds. Past twice as many, what ran out goes first, then the oldest beyond it of any kind (TryGet false;
    /// a Set or Stop of one still goes to every client). So the record never holds more than twice this, and the prune runs at
    /// most once per this many plays.</summary>
    internal const int KeepNewest = 16384;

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
                using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
                _channel = Register(Network.Channel(ChannelName, ChannelVersion, required: false));
                _tick ??= ServiceTick.Add("kiln vfx relay", static (in TickInfo _) =>
                {
                    Flush();
                    if (++_ticks % ResendEveryTicks == 0) Resend();
                });
                _stopping ??= WatchStop();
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

    /// <summary>kiln:vfx's messages, on the channel <see cref="Start"/> opens (tests: on one of their own).</summary>
    internal static NetChannel Register(NetChannel ch) => ch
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
        var owner = VfxCore.Caller();  // watched: its loops stop and its records go when it unloads, also on a dedicated server
        // a late call of an unloaded mod plays nothing (VfxCore.Caller watches no gone mod): no unload would stop its loop on
        // the clients any more, and Loops would keep the gone mod for good (docs/kiln/services/README.md, "Late calls")
        if (owner is { Alive: false })
        {
            // the retired instance's own play (Kiln running its code as it unloads) keeps 0.2.0-dev.33.23's tick refusal of
            // an open relay first (R6, For R6 B3, rule (b))
            Start();
            if (_channel is not null) Services.RequireTickThread("Vfx (server relay)");
        }
        if (ModContext.LateCall(PlayApi(kind), owner)) return VfxHandle.None;
        Start();
        var token = NextToken();
        var ps = parameters?.Items.Take(16).ToList() ?? [];
        var speed = kind == KindOn ? Speed(entity) : 0;
        var check = FastBody.Check(speed, VerifyRadius);
        var m = new PlayMsg(kind, vfx, at, rotation ?? Quaternion.Identity, scale, entity, (byte)slot, offset.Local, offset.World,
            offset.Rotation ?? Quaternion.Identity, lifetimeNs, token, ps, check);
        // Who is near: with no radius given, a fast body's effect also goes to those it reaches within seconds. A given radius is the mod's.
        var far = Reach(radius, speed);
        var near = radius > 0 || lifetimeNs == 0 ? far : DefaultRadius;  // from there on, what lasts is a FarMsg
        var n = 0;
        var again = kind != KindFor && DecalLengths.ContainsKey(vfx);  // a decal effect is sent peer by peer, noting who got it
        if (NearOverride is { } fake && kind != KindFor && radius >= 0 && !again) fake(near, far, m);
        else if (_channel is { } ch)
        {
            Services.RequireTickThread("Vfx (server relay)");
            n = kind == KindFor ? (ch.SendTo(player, m) ? 1 : 0)
                : again ? 0
                : radius < 0 ? ch.SendToAll(m)
                : ch.SendNear(at, near, m) + (far > near ? SendFar(ch, m, near, far) : 0);
            Interlocked.Add(ref _sent, n);
        }
        if (lifetimeNs < 0)
            lock (Lock) Loops[token] = owner;
        Remember(token, owner, lifetimeNs, ps, kind, at, rotation, scale, entity, slot, offset, vfx, radius);
        if (again) n = SendFirst(token, m, speed);
        // a hosting client plays the server's VFX itself, at once; the copy the channel sends its own player is dropped on arrival (FromOwnServer)
        if (Client.IsHosting && VfxCore.LocalAvailable && (kind != KindFor || player == Client.LocalPlayer))
        {
            var local = PlayHere(kind, vfx, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters, check);
            if (!local.IsNone)
                lock (Lock) NoteHostLocalLocked(token, local);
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

    // check: the metres a fast body's message allows (FastBody), 0 for the usual ones. onlyOnEntity: nothing plays when a PlayOn's entity
    // is not here, instead of the effect at the position.
    private static VfxHandle PlayHere(byte kind, Guid vfx, WorldPosition at, Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset,
        long lifetimeNs, VfxParams? parameters, float check = 0, bool onlyOnEntity = false)
    {
        if (kind != KindOn) return VfxCore.PlayLocal(vfx, VfxNative.At, at, rotation, scale, EntityId.None, Slot.Root, default, lifetimeNs, parameters);
        // Without its body the effect plays at the place in the message. A fast body has left that place: what lasts is not left there.
        var stays = onlyOnEntity || (check > 0 && lifetimeNs != 0) ? 0 : VfxNative.At;
        return VfxCore.PlayLocal(vfx, VfxNative.On | VfxNative.Verify | stays, at, rotation, scale, entity, slot, offset, lifetimeNs, parameters,
            FastBody.Allowed(check, VerifyRadius));
    }

    private static VfxHandle PlayHere(PlayMsg m, bool onlyOnEntity)
    {
        VfxParams? ps = null;
        if (m.Params.Count > 0)
        {
            ps = new VfxParams();
            ps.Items.AddRange(m.Params);
        }
        // The wire byte is a stable Kiln id. PlayLocal resolves its name on this client, or refuses it.
        return PlayHere(m.Kind, m.Vfx, m.At, m.Rotation, m.Scale, m.Entity, (Slot)m.Slot, new Offset(m.Local, m.World, m.OffsetRotation), m.LifetimeNs, ps,
            m.Check, onlyOnEntity);
    }

    // An effect on an entity that the server sent again (Resend). A copy that follows the entity, or has yet to start, stays. One that was
    // left at the position, as the entity was not here when it started, would stay behind: it goes. The next copy starts on the entity or not
    // at all, and the server's next send tries again.
    private static VfxHandle PlayAgain(PlayMsg m, VfxHandle had)
    {
        if (!had.IsNone && Vfx.IsPlaying(had))
        {
            if (Vfx.Info(had) is not { State: VfxState.Playing, Attached: false }) return had;
            Vfx.Stop(had, immediate: true);
        }
        return PlayHere(m, onlyOnEntity: true);
    }

    // Stop, Set and Move: off the tick thread with the relay open they throw before anything changes (as Kiln.Audio's Stop and
    // the screen relay's): the host's own copy stays as the clients have it, and an unload still stops the loop on them.
    public static void Stop(VfxHandle h, bool immediate)
    {
        var ch = SendsFrom("Vfx.Stop (server relay)");
        VfxHandle local;
        lock (Lock)
        {
            HostLocal.Remove(h.Value, out local);
            Loops.Remove(h.Value);
        }
        if (!local.IsNone) Vfx.Stop(local, immediate);
        if (ch is not null) Interlocked.Add(ref _sent, ch.SendToAll(new StopMsg(h.Value, immediate)));
        lock (Lock)
            if (Tokens.TryGetValue(h.Value, out var s)) End(Current(s));  // it reads stopped (Stopped) for KeepEndedSeconds
    }

    // The channel when this call sends to the clients (server code), after the tick-thread check; null when it sends nothing (no
    // relay, or a hosting client's own thread, which plays only its own copy).
    private static NetChannel? SendsFrom(string api)
    {
        if (_channel is not { } ch || Client.IsClientThread) return null;
        Services.RequireTickThread(api);
        return ch;
    }

    public static void Set(VfxHandle h, VfxParam param)
    {
        var ch = SendsFrom("Vfx.Set (server relay)");
        if (VfxCore.IsAge(param))
        {
            bool kiln;
            lock (Lock) kiln = Tokens.TryGetValue(h.Value, out var r) && r.Kiln && Plays(r);
            if (kiln)
            {
                VfxCore.RefuseAge();
                return;
            }
        }
        VfxHandle local;
        lock (Lock) HostLocal.TryGetValue(h.Value, out local);
        if (!local.IsNone) VfxCore.SetLocal(local, param);
        if (ch is not null) Interlocked.Add(ref _sent, ch.SendToAll(new ParamMsg(h.Value, param)));
        lock (Lock)
            if (Tokens.TryGetValue(h.Value, out var s) && Plays(s)) Note(s, param);
    }

    // ---- the server's record of a relayed effect (Vfx.TryGet since 0.2.0-dev.33.28; Info, State since 1.0) ----

    // Under Lock after the add, a record whose mod went gone since Play's late-call check (its unload ended the mod's records before
    // this one was there: a play on a Kiln worker while the tick unloads it) ends at once and lets go of the mod, as the unload would
    // have, and so does the loop Play noted for that unload. Retire marks the mod gone before it takes Lock, so one of the two always
    // sees the other.
    internal static void Remember(uint token, ModContext? owner, long lifetimeNs, IReadOnlyList<VfxParam> values, byte kind, WorldPosition at,
        Quaternion? rotation, float scale, EntityId entity, Slot slot, Offset offset, Guid vfx = default, float radius = 0)
    {
        var age = StartAge(values);
        var speed = StartSpeed(values);
        var decals = DecalLengths.TryGetValue(vfx, out var length);
        double? ends = lifetimeNs switch
        {
            < 0 => null,
            // a decal effect's own length at the play's speed is known, and what its `age` says it has lived comes off it
            0 => Now + (decals ? Math.Max(length.At(speed) - age, 0) : OneShotSeconds),
            _ => Now + lifetimeNs / 1e9,
        };
        lock (Lock)
        {
            var s = new Sent_(owner, ends, ++_seq, Lifecycle.ServerSession)
            {
                Kind = kind, At = at, Rotation = rotation, Scale = scale, Entity = entity, Slot = slot, Offset = offset, LifetimeNs = lifetimeNs,
                EntitySerial = kind == KindOn ? SerialOf(entity) : 0,
                Vfx = vfx, Started = Now, Age0 = age, Speed0 = speed, Kiln = VfxLayouts.IsKilns(vfx),
            };
            if (decals && kind != KindFor)
            {
                s.Again = new Audience(radius, follows: kind == KindOn);
                Running.Add(token);
            }
            foreach (var v in values) Note(s, v);
            Tokens[token] = s;
            if (owner is { Gone: true })
            {
                End(s);
                Loops.Remove(token);
            }
            if (Tokens.Count > 2 * KeepNewest) PruneTokens();
        }
    }

    // The `age` among a play's values, finite >= 0 (values above MaxAge warn once and pass through).
    private static float StartAge(IReadOnlyList<VfxParam> values)
    {
        foreach (var v in values.Reverse())
            if (VfxCore.IsAge(v) && v.Data.Length == 4)
            {
                var a = BitConverter.ToSingle(v.Data);
                if (!float.IsFinite(a) || a <= 0) return 0;
                if (a > MaxAge)
                    SoftLimits.WarnOnce("VfxRelay.age",
                        () => $"VfxRelay: play age {a:G} s exceeds the tested {MaxAge:0} s (long ages lose float32 precision and starter GPU modules clamp at {MaxAge:0} s); relaying as asked");
                return a;
            }
        return 0;
    }

    // The `speed` among a play's values: 1 without one, or when it is not a number (kPlayFactor). VfxLength holds it in its bounds.
    private static float StartSpeed(IReadOnlyList<VfxParam> values)
    {
        foreach (var v in values.Reverse())
            if (VfxCore.IsSpeed(v) && v.Data.Length == 4)
                return BitConverter.ToSingle(v.Data) is var s && float.IsFinite(s) ? s : 1;
        return 1;
    }

    // Under Lock: how far into its life a relayed effect is.
    private static float AgeOf(Sent_ s)
    {
        var age = s.Age0 + Math.Max(Now - s.Started, 0);
        return age >= float.MaxValue ? float.MaxValue : (float)age;
    }

    // The play of a decal effect, to each client in range, noting who got it. The host has its own copy from the play (Play).
    private static int SendFirst(uint token, PlayMsg m, float speed)
    {
        Audience? audience;
        lock (Lock) audience = Tokens.TryGetValue(token, out var s) ? s.Again : null;
        if (audience is null) return 0;
        var n = 0;
        foreach (var v in Viewers())
        {
            var host = v.Peer == HostPeer;
            if (!host && (!InRange(v, m.At, audience.Radius, speed) || !SendPlay(v, m))) continue;
            lock (Lock) audience.Sent(v.Peer);
            if (!host) n++;
        }
        Interlocked.Add(ref _sent, n);
        return n;
    }

    /// <summary>The server's look for players who lack a running decal effect (tick thread, every <see cref="ResendEveryTicks"/> ticks):
    /// each gets the play as it is now (the last values and position, its <c>age</c>, what is left of a given lifetime), nearest first,
    /// at most <see cref="ResendPerPeer"/> a look. An effect on an entity goes again to those who have it, every <see cref="FollowSeconds"/>.
    /// Nothing while no decal effect runs.</summary>
    internal static void Resend()
    {
        List<(uint Token, Sent_ Sent, Audience Audience)> running = [];
        lock (Lock)
        {
            if (Running.Count == 0) return;
            foreach (var token in Running.ToList())
                if (Tokens.TryGetValue(token, out var s) && Plays(s) && s.Again is { } audience && s.Owner is not { Alive: false })
                    running.Add((token, s, audience));
                else
                    Running.Remove(token);
        }
        var viewers = Viewers();
        var connected = viewers.Select(v => v.Peer).ToHashSet();
        lock (Lock)
            foreach (var r in running) r.Audience.Keep(connected);
        if (viewers.Count == 0) return;
        // where each is now: an effect on an entity is where the entity is, and goes with it (another entity that got its id
        // is not it: the place alone can't tell)
        var places = running.OrderBy(r => r.Sent.Seq)
            .Select(r => (r.Token, r.Sent, r.Audience, At: r.Sent.Kind == KindOn ? (SameEntity(r.Sent) ? EntityAt(r.Sent.Entity) : null) : r.Sent.At,
                Speed: r.Sent.Kind == KindOn ? Speed(r.Sent.Entity) : 0)).ToList();
        lock (Lock)
            foreach (var r in places)
                if (r.At is not null) r.Audience.GoneSince = null;
                else if (Now - (r.Audience.GoneSince ??= Now) >= GoneSeconds) Running.Remove(r.Token);
        places.RemoveAll(r => r.At is null);
        foreach (var v in viewers)
        {
            List<(uint Token, PlayMsg Message, Audience Audience)> due = [];
            lock (Lock)
                foreach (var r in places.Where(r => r.Audience.Due(v.Peer) && InRange(v, r.At!.Value, r.Audience.Radius, r.Speed))
                             .OrderBy(r => r.Audience.Has(v.Peer)).ThenBy(r => v.At is { } p ? p.DistanceTo(r.At!.Value) : 0))
                {
                    if (PlayNow(r.Token, r.Sent, r.At!.Value, r.Speed) is { } m) due.Add((r.Token, m, r.Audience));
                    if (due.Count == ResendPerPeer) break;
                }
            foreach (var (_, m, audience) in due)
            {
                if (v.Peer == HostPeer) HostAgain(m);
                else if (SendPlay(v, m)) Interlocked.Increment(ref _sent);
                else continue;
                lock (Lock) audience.Sent(v.Peer);
            }
        }
    }

    private static bool SameEntity(Sent_ s)
    {
        if (s.Replaced) return false;
        var now = SerialOf(s.Entity);
        if (s.EntitySerial == 0) s.EntitySerial = now;
        // Once a different bearer is known, a later unreadable serial cannot put the old decal back.
        s.Replaced = now != 0 && now != s.EntitySerial;
        return !s.Replaced;
    }

    // The host's own copy of an effect on an entity. One on the ground plays from the start, wherever the host's player is.
    private static void HostAgain(PlayMsg m)
    {
        if (m.Kind != KindOn) return;
        VfxHandle had;
        ModContext? owner;
        lock (Lock)
        {
            HostLocal.TryGetValue(m.Token, out had);
            owner = Tokens.TryGetValue(m.Token, out var s) ? s.Owner : null;
        }
        // still its mod's: it ends when the mod unloads
        ModInvoke.Run(owner, () =>
        {
            var h = PlayAgain(m, had);
            if (!h.IsNone)
                lock (Lock) NoteHostLocalLocked(m.Token, h);
        }, "a decal effect on the host");
    }

    // Under Lock: the play as it stands now, or null when nothing is left of a given lifetime.
    private static PlayMsg? PlayNow(uint token, Sent_ s, WorldPosition at, float speed)
    {
        var lifetime = s.LifetimeNs;
        if (lifetime > 0 && (lifetime -= (long)(Math.Max(Now - s.Started, 0) * 1e9)) <= 0) return null;
        // Its speed was set since: the client would take its length at the new one, but it ends for everybody when the play said.
        if (lifetime == 0 && s.Ends is { } end && DecalLength(s.Vfx) is { } length && length.At(StartSpeed(s.Values)) != length.At(s.Speed0) &&
            (lifetime = (long)((end - Now) * 1e9)) <= 0) return null;
        List<VfxParam> values = [VfxParam.Of("age", AgeOf(s))];
        values.AddRange(s.Values.Where(p => !VfxCore.IsAge(p)).Take(15));  // a play carries 16
        return new PlayMsg(s.Kind, s.Vfx, at, s.Rotation ?? Quaternion.Identity, s.Scale, s.Entity, (byte)s.Slot, s.Offset.Local, s.Offset.World,
            s.Offset.Rotation ?? Quaternion.Identity, lifetime, token, values, FastBody.Check(speed, VerifyRadius));
    }

    // Under Lock: the last value per name, the newest last; the name set longest ago goes past KeepNames.
    private static void Note(Sent_ s, VfxParam v)
    {
        s.Values.RemoveAll(p => p.Hash == v.Hash);
        if (s.Values.Count >= KeepNames) s.Values.RemoveAt(0);
        s.Values.Add(v);
    }

    // Under Lock: forgets what has ended (stopped, its mod unloaded, run out), then the oldest of any kind past KeepNewest (a loop, or an
    // effect with a long lifetime: timed records must not pile up either, or every play past the bound would scan them all again).
    private static void PruneTokens()
    {
        var now = Now;
        foreach (var k in Tokens.Where(kv => Current(kv.Value).EndedAt(now) is not null).Select(kv => kv.Key).ToList()) Tokens.Remove(k);
        if (Tokens.Count <= KeepNewest) return;
        var oldest = Tokens.OrderBy(kv => kv.Value.Seq).Select(kv => kv.Key).ToList();
        for (var i = 0; i < oldest.Count - KeepNewest; i++) Tokens.Remove(oldest[i]);
    }

    private static bool Plays(Sent_ s) => Current(s).EndedAt(Now) is null;

    // Under Lock: a record of a server world that has ended (a hosted world closed: its "both" mods stay loaded, so nothing unloads
    // them, and its effects went with the world) ends when it is next looked at, with reason WorldEnded, as kiln.vfx ends a
    // client's handles when its world ends. Else a loop of the world before would read Playing in the next one.
    private static Sent_ Current(Sent_ s)
    {
        if ((s.Session != Lifecycle.ServerSession || Lifecycle.Phase == ServerPhase.Idle) && s.EndedAt(Now) is null)
        {
            End(s);
            s.WorldEnded = true;
        }
        return s;
    }

    // Under Lock: a stop or its mod's unload ended it. Its values go (TryGet reads false from now on); Info and State read it stopped.
    // One its lifetime already ended keeps that end and reads finished.
    private static void End(Sent_ s)
    {
        var now = Now;
        if (s.EndedAt(now) is null) s.StoppedAt = now;
        s.Values.Clear();
        s.Owner = null;
        s.Again = null;
    }

    // Under Lock: the record, unless it ended more than KeepEndedSeconds ago (then it goes).
    private static Sent_? Find(uint token)
    {
        if (!Tokens.TryGetValue(token, out var s)) return null;
        var now = Now;
        if (Current(s).EndedAt(now) is not { } ended || now < ended + KeepEndedSeconds) return s;
        Tokens.Remove(token);
        return null;
    }

    /// <summary>Server: a relayed effect's state as the server knows it: <see cref="VfxState.Playing"/> until <see cref="Vfx.Stop"/>,
    /// its mod unloading, its hosted world closing or its lifetime (60 s for a one-shot without one), then <see cref="VfxState.Stopped"/> for
    /// <see cref="KeepEndedSeconds"/>; <see cref="VfxState.None"/> for one never relayed or forgotten. Any thread.</summary>
    public static VfxState StateOf(uint token)
    {
        lock (Lock) return Find(token) is { } s ? (s.EndedAt(Now) is null ? VfxState.Playing : VfxState.Stopped) : VfxState.None;
    }

    /// <summary>Server: <see cref="Vfx.Info"/> of a relayed effect, from what the server sent: the play, the last move, how it ended.
    /// The game's side of it (its FxController handle, instance, thread, start delay, whether a client attached it) is each
    /// client's own: 0, false or null here. Null as <see cref="StateOf"/> answers None. Any thread.</summary>
    public static VfxInfo? InfoOf(VfxHandle h)
    {
        lock (Lock)
        {
            if (Find(h.Value) is not { } s) return null;
            var now = Now;
            var reason = s.EndedAt(now) is null ? VfxEndReason.None : s.WorldEnded ? VfxEndReason.WorldEnded
                : s.StoppedAt is not null ? VfxEndReason.Stopped : VfxEndReason.Finished;
            var on = s.Kind == KindOn;
            return new VfxInfo(h, reason == VfxEndReason.None ? VfxState.Playing : VfxState.Stopped, reason, 0, 0, 0,
                on ? s.Entity : EntityId.None, false, false, null,
                s.LifetimeNs > 0 ? TimeSpan.FromTicks(s.LifetimeNs / 100) : s.LifetimeNs < 0 ? Vfx.UntilStopped : null, s.At)
            {
                Rotation = on ? null : s.Rotation,
                Scale = on ? null : s.Scale,
                Slot = on ? s.Slot : null,
                Offset = on ? s.Offset : null,
            };
        }
    }

    // Under Lock (Move): a move the server sent, or made on its host's own copy, is where the record says it plays now. A PlayOn's
    // record keeps the entity's position at the play: the effect follows the entity.
    private static void Moved(uint token, WorldPosition to, Quaternion? rotation)
    {
        if (!Tokens.TryGetValue(token, out var s) || s.Kind == KindOn || Current(s).EndedAt(Now) is not null) return;
        s.At = to;
        if (rotation is { } q) s.Rotation = q;
    }

    /// <summary>Tests: forgets every relayed effect's record, as a new process.</summary>
    internal static void ForgetRecords()
    {
        lock (Lock)
        {
            Tokens.Clear();
            Running.Clear();
            HostLocal.Clear();
            _hostPruneAt = HostLocalPruneAt;
        }
    }

    /// <summary>Server: the last value given under <paramref name="hash"/> to a relayed effect, while the server can know it
    /// plays, when it is of <paramref name="type"/> and <paramref name="into"/>'s size; else false. Any thread.</summary>
    public static bool TryRead(uint token, uint hash, uint type, Span<byte> into)
    {
        lock (Lock)
        {
            if (!Tokens.TryGetValue(token, out var s) || !Plays(s)) return false;
            // `age` of a Kiln VFX is the age it has now, whether or not the play gave one
            var asked = new VfxParam(hash, type, []);
            if (s.Kiln && VfxCore.IsAge(asked) && into.Length == 4) return BitConverter.TryWriteBytes(into, AgeOf(s));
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
        var ch = SendsFrom("Vfx.Move (server relay)");
        VfxHandle local;
        lock (Lock) HostLocal.TryGetValue(h.Value, out local);
        var here = local.IsNone ? VfxMoveResult.NotFound : VfxCore.MoveLocal(local, to, rotation);
        if (ch is not null)
        {
            Interlocked.Add(ref _sent, ch.SendToAll(new MoveMsg(h.Value, to, rotation)));
            lock (Lock) Moved(h.Value, to, rotation);
            // the host's copy knows when the effect follows an entity: so does every client's
            return here == VfxMoveResult.Attached ? here : VfxMoveResult.Sent;
        }
        if (here == VfxMoveResult.Moved)
            lock (Lock) Moved(h.Value, to, rotation);
        return local.IsNone ? VfxMoveResult.Unavailable : here;
    }

    /// <summary>A mod unloads: its loops on clients stop too, as nothing else would ever end them, and its effects with decals that still
    /// run, which can last as long as their block says. A host's own copies stop at once;
    /// the clients' stops go out from the next server tick (<see cref="Flush"/>), at most <see cref="StopsPerTick"/> a tick. When
    /// the server stops (or a hosted world ends) no tick follows: on the tick thread they go out at once, with any still waiting
    /// (as Kiln.Audio's). Kiln's cleanup, not the mod's call: any thread, and it never throws.</summary>
    public static void Retire(ModContext mod)
    {
        try
        {
            var locals = new List<VfxHandle>();
            lock (Lock)
            {
                // a decal effect ends by itself, but its block may say in a day: those that still run are stopped as the loops are
                var decals = Tokens.Where(kv => ReferenceEquals(kv.Value.Owner, mod) && DecalLengths.ContainsKey(kv.Value.Vfx) && Plays(kv.Value))
                    .Select(kv => kv.Key).ToList();
                foreach (var t in Loops.Where(kv => ReferenceEquals(kv.Value, mod)).Select(kv => kv.Key).Union(decals).ToList())
                {
                    Loops.Remove(t);
                    if (HostLocal.Remove(t, out var local)) locals.Add(local);
                    if (_channel is not null) UnloadStops.Enqueue(t);
                }
                // its records end at once, also of one-shots that may still play: TryGet reads false for them from now on, State
                // stopped; and they let go of the mod. One of a world that ended before keeps that end (WorldEnded).
                foreach (var s in Tokens.Values.Where(s => ReferenceEquals(s.Owner, mod))) End(Current(s));
            }
            foreach (var local in locals) Vfx.Stop(local);
            // the server stops (its mods unload in its last step): no tick sends the queue later (as AudioRelay.Retire)
            if (Lifecycle.Phase == ServerPhase.Stopping && Game.IsTickThread) Flush(int.MaxValue);
        }
        catch (Exception e)
        {
            VfxLog.Warn($"{mod.Info.Id} unloaded: its relayed loops could not all be stopped: {e.Message}");
        }
    }

    /// <summary>The server stops (or a hosted world ends): no tick follows, so the stops an earlier unload left waiting go out
    /// now, before the mods unload (each of those unloads sends its own at once: <see cref="Retire"/>; as Kiln.Audio's). Kiln's own
    /// handler: <see cref="Start"/> subscribes it with no mod current.</summary>
    internal static EventSubscription WatchStop() =>
        Events.On<ServerStoppingEvent>(static _ =>
        {
            try
            {
                if (Game.IsTickThread) Flush(int.MaxValue);
            }
            catch (Exception e)
            {
                VfxLog.Warn($"server stopping: the relayed loops' stops still waiting could not all be sent: {e.Message}");
            }
        }, EventPriority.Lowest);

    /// <summary>The service tick (tick thread): at most <see cref="StopsPerTick"/> of the stops unloaded mods left.</summary>
    internal static void Flush() => Flush(StopsPerTick);

    private static void Flush(int stops)
    {
        if (_channel is not { } ch) return;
        for (var i = 0; i < stops; i++)
        {
            uint token;
            lock (Lock)
            {
                if (!UnloadStops.TryDequeue(out token)) return;
            }
            Interlocked.Add(ref _sent, ch.SendToAll(new StopMsg(token, false)));
        }
    }

    /// <summary>Tests: the unloaded mods' stops still to go out.</summary>
    internal static int QueuedStops
    {
        get
        {
            lock (Lock) return UnloadStops.Count;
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

    /// <summary>Tests: a play as it arrives from the server, and the local effect it stands for.</summary>
    internal static VfxHandle Deliver(PlayMsg m)
    {
        OnPlay(m, default!);
        lock (Lock) return Received.TryGetValue(m.Token, out var h) ? h : VfxHandle.None;
    }

    private static void OnPlay(PlayMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        VfxHandle had, h;
        lock (Lock) Received.TryGetValue(m.Token, out had);
        // An effect with decals that has run for a while: the server sent it again. The one on an entity must follow it.
        if (m.Kind == KindOn && DecalLength(m.Vfx) is not null && StartAge(m.Params) > 0) h = PlayAgain(m, had);
        else if (!had.IsNone && Vfx.IsPlaying(had)) return;  // it plays here already
        else h = PlayHere(m, onlyOnEntity: false);
        if (!h.IsNone && h == had) return;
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

    // the Vfx member a relayed play of this kind comes from, as a late call's log line names it
    private static string PlayApi(byte k) => k switch { KindOn => "Vfx.PlayOn", KindFor => "Vfx.PlayFor", _ => "Vfx.PlayAt" };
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

/// <summary>How long a VFX block runs, for a play at any speed (PlayLength in native/services/vfx/cook/vfxcook.h): <paramref name="Fixed"/> seconds
/// at least; the emitters whose clock follows the play's speed take <paramref name="Emission"/> seconds of that clock, and
/// <paramref name="After"/> more until their last particle is gone.</summary>
internal readonly record struct VfxLength(double Fixed, double Emission = 0, double After = 0)
{
    private const double MaxFactor = 16;  // KX_MAX_FACTOR

    /// <summary>Seconds at the speed the play starts with.</summary>
    public double At(float speed) => Emission <= 0 && After <= 0
        ? Fixed
        : Math.Max(Fixed, Emission / (float.IsFinite(speed) ? Math.Clamp(speed, 1 / MaxFactor, MaxFactor) : 1) + After);
}
