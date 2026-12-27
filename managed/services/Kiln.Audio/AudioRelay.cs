// SPDX-License-Identifier: MIT
// Kiln.Audio's server -> client relay: the Kiln channel "kiln:audio" v1 (required: false, so it never blocks a join;
// vanilla clients have no channel and get nothing). The server has no sound system: server-side Sound / Voiceover
// calls become messages to the Kiln clients that should hear them, and a hosting client plays them itself.
//
// Entity ids. A client's world replicates the server's entities; on a host both worlds use the same ids (EMF; Kiln's
// local-player id works in both). On a client joined to a remote server the ids are not proven to match, so
// PlayOn sends the entity's id AND its position: the client follows its entity of that id only when it stands within
// 10 m of the sent position (kiln.audio KILN_AUDIO_VERIFY), else it plays at the position without following. Voice-
// over lines relayed to a remote client play at the speaker's position (no speaker entity).
//
// Since 0.2.0-dev.33.28 the channel also carries a relayed sound's volume (4) and position (5): messages added to v1, so the
// channel's version (and with it every older peer's channel) stays; an older client has no handler for them and
// Kiln.Network drops a message id its channel did not register (NetEngine's receive path), so it plays on as before.
// The pitch (6, since 0.2.0-dev.33.28) is the same. A PlayLoopOn sound is no new message: the server sends the ordinary
// play to each client that comes near and the ordinary stop to one that goes far.
// A body in fast flight (FastBody, since 0.2.0-dev.33.31): the check grows with its speed, and so does the radius of a sound
// that ends by itself; a play ends with the metres to allow (an older client doesn't read them).
using System.Numerics;

namespace Kiln;

internal static partial class AudioRelay
{
    public const string ChannelName = "kiln:audio";
    public const string ChannelVersion = "1";

    // PlayMsg.Kind
    public const byte Kind2D = 0, KindAt = 1, KindOn = 2, KindMusic = 3, KindAll2D = 4;
    // VoiceMsg.Kind
    public const byte VoiceLine = 1, VoiceNarrate = 2, VoiceStopAll = 3;

    private const ushort MsgPlay = 1, MsgStop = 2, MsgVoice = 3, MsgVolume = 4, MsgPosition = 5, MsgPitch = 6;
    private const float VerifyRadius = 10f;

    internal sealed record PlayMsg(byte Kind, byte Scene, Guid Cue, WorldPosition At, EntityId Entity, float Volume, long FadeNs, uint Token,
        float Check = 0);
    internal sealed record StopMsg(uint Token, long FadeNs);
    internal sealed record VoiceMsg(byte Kind, Guid Line, EntityId Speaker, bool HasPosition, WorldPosition At, uint Token, long FadeNs);
    internal sealed record VolumeMsg(uint Token, float Volume, long FadeNs);  // since 0.2.0-dev.33.28
    internal sealed record PositionMsg(uint Token, WorldPosition At);         // since 0.2.0-dev.33.28
    internal sealed record PitchMsg(uint Token, float Pitch, long FadeNs);    // since 0.2.0-dev.33.28

    /// <summary>Server: a relayed sound while the server can know it plays (VolumeOf, and who a later set goes to).</summary>
    private sealed class Sent_(ModContext? owner, byte kind, EntityId player, float volume, double? ends, bool loop, long seq, long session,
        bool endsWithWorld, int ms)
    {
        public ModContext? Owner { get; } = owner;
        public byte Kind { get; } = kind;
        public EntityId Player { get; } = player;  // Kind2D: the one player it went to
        public double? Ends = ends;                // a cooked one-shot: its length and the clients' margin (a lower pitch: later); null: until stopped
        public bool Loop { get; } = loop;          // a mod's cue cooked with loop, or the music track: plays until stopped
        public long Seq { get; } = seq;
        public long Session { get; } = session;    // the server world it played in (Lifecycle.ServerSession)
        public bool EndsWithWorld { get; } = endsWithWorld;  // a Game or Ambience sound, or one that follows its entity
        public float Volume = volume;              // the last volume sent: the play's, then each SetVolume's (under Lock)
        public float Pitch;                        // the last pitch sent; 0: none (under Lock)
        public int Ms { get; } = ms;               // a cooked one-shot's length, else 0
        public double Started { get; } = Now;
        public Near_? Near;                        // PlayLoopOn: what a client that comes near gets, and who hears it
    }

    /// <summary>Server: a sound that stays for whoever comes near (<see cref="Sound.PlayLoopOn"/>).</summary>
    private sealed class Near_(PlayMsg play, float radius)
    {
        public PlayMsg Play = play;                       // what a client coming near gets: the volume and place as last set
        public float Radius { get; } = radius;
        public HashSet<object> Hearing { get; } = [];     // the listeners told to play it (Listener.Key)
        public bool Fast;                                 // on a body in fast flight at the last look (FastBody; under Lock)
        public ulong Serial;                              // the creature's when it began (EntityRef); 0: can't be told
    }

    /// <summary>A client a loop can be sent to, and where its player is.</summary>
    internal readonly record struct Listener(object Key, WorldPosition At);

    private const long LoopGapNs = 100_000_000;  // the stop of a loop left behind, or whose entity went
    private const double LoopCheckSeconds = 0.5, LoopLeave = 1.5;  // leaves past 1.5 x the radius, so the edge doesn't flicker
    // On a fast body: in half a second it is through a loop's radius. The radius stays the same: a client told to play before
    // its game shows the body would leave the loop hanging where the body was.
    private const double FastLoopCheckSeconds = 0.1;
    private static double _loopsAt, _fastLoopsAt = double.MaxValue;

    /// <summary>Tests: the Kiln clients and their players' places, an entity's place, and a send to one of them, in place
    /// of kiln.net's and kiln.world's (null: the real ones).</summary>
    internal static Func<IReadOnlyList<Listener>>? ListenersOverride;
    internal static Func<EntityId, WorldPosition?>? PlaceOverride;
    /// <summary>Tests: an entity's serial (EntityRef); 0 when it can't be told.</summary>
    internal static Func<EntityId, ulong>? SerialOverride;
    internal static Action<object, object>? TellOverride;


    /// <summary>How many relayed sounds without a known end (loops, the game's own cues) the server keeps at least, for
    /// VolumeOf: no client tells the server a sound ended, so this bounds the server's memory. It matches the 4096 live
    /// sounds a client's kiln.audio holds. Once the server holds twice as many records (or twice as many as after its last
    /// clean-up), it forgets what has run out and, beyond 4096 without a known end, the game's own cues first (oldest first)
    /// and a known loop (a mod's cue cooked with loop, the music track) last (VolumeOf null; a set for one still goes to
    /// every client; an unload no longer stops it there). A <see cref="Sound.PlayLoopOn"/> sound is never forgotten while its
    /// world runs: that would take it from everyone who comes near later.</summary>
    internal const int KeepUnended = 4096;

    /// <summary>How many stops of an unloaded mod's relayed sounds go out per server tick. A mod that played thousands of
    /// sounds the server can't see end must not send all their stops in one step: kiln.net's queue of frames the game
    /// refuses for now holds 8192 for all clients together, and other mods' messages wait in it too.</summary>
    internal const int StopsPerTick = 256;

    private static readonly object Lock = new();
    private static NetChannel? _channel;
    private static uint _nextToken;
    private static long _seq;
    private static readonly Dictionary<uint, SoundHandle> HostLocal = new();   // server token -> the host's own sound

    /// <summary>Tests: the host's own copies noted, and the count past which the ended ones are forgotten.</summary>
    internal static int HostLocalCount
    {
        get { lock (Lock) return HostLocal.Count; }
    }

    internal const int HostLocalPruneAt = 1024;
    private static int _hostPruneAt = HostLocalPruneAt;   // under Lock: HostLocal.Count that makes a note clean up

    // Under Lock: notes the host's own copy of a relayed sound. A one-shot's copy is forgotten only by a stop: past the
    // bound, the copies that ended go (a stop or a set of one does nothing then anyway); what still plays is kept, and the
    // bound moves to twice that.
    private static void NoteHostLocalLocked(uint token, SoundHandle local)
    {
        HostLocal[token] = local;
        if (HostLocal.Count <= _hostPruneAt) return;
        foreach (var k in HostLocal.Where(kv => !Sound.IsPlaying(kv.Value)).Select(kv => kv.Key).ToList()) HostLocal.Remove(k);
        _hostPruneAt = Math.Max(HostLocalPruneAt, 2 * HostLocal.Count);
    }
    private static readonly Dictionary<uint, SoundHandle> Received = new();    // client: server token -> local sound
    private static readonly Dictionary<uint, Sent_> Tokens = new();            // server: relayed sounds (Sent_)
    private static readonly Queue<(object Message, EntityId Player)> Outbox = new();  // server: sets made off the tick thread
    private static readonly Queue<uint> UnloadStops = new();  // server: an unloaded mod's relayed sounds, StopsPerTick a tick
    private static int _pruneAt = 2 * KeepUnended;            // under Lock: Tokens.Count that makes Remember clean up
    private static IDisposable? _tick, _stopping;
    private static long _sent, _received;

    public static bool Open => _channel is not null;
    public static long Sent => Interlocked.Read(ref _sent);
    public static long ReceivedCount => Interlocked.Read(ref _received);

    /// <summary>A Kiln client that has the relay channel is connected (server side).</summary>
    public static bool HasListeners
    {
        get
        {
            if (_channel is null) return Client.IsHosting && AudioCore.LocalAvailable;
            try
            {
                return (Client.IsHosting && AudioCore.LocalAvailable) ||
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
                _tick ??= ServiceTick.Add("kiln audio relay", static (in TickInfo _) =>
                {
                    Flush();
                    Loops();
                });
                _stopping ??= WatchStop();
                Network.Disconnected += static _ => ServerLinkLost();
            }
            catch (Exception e)
            {
                AudioLog.Warn($"relay channel {ChannelName} unavailable: {e.Message}");
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
        }
    }

    /// <summary>kiln:audio's messages, on the channel <see cref="Start"/> opens (tests: on one of their own).</summary>
    internal static NetChannel Register(NetChannel ch) => ch
        .Register<PlayMsg>(MsgPlay, EncodePlay, DecodePlay, static (m, ctx) => { if (!FromOwnServer()) OnPlay(m, ctx); }, NetDirection.ToClient)
        .Register<StopMsg>(MsgStop, static (m, w) => w.UInt32(m.Token).Int64(m.FadeNs),
            static (ref NetReader r) => new StopMsg(r.UInt32(), r.Int64()), static (m, ctx) => { if (!FromOwnServer()) OnStop(m, ctx); },
            NetDirection.ToClient)
        .Register<VoiceMsg>(MsgVoice, EncodeVoice, DecodeVoice, static (m, ctx) => { if (!FromOwnServer()) OnVoice(m, ctx); }, NetDirection.ToClient)
        .Register<VolumeMsg>(MsgVolume, EncodeVolume, DecodeVolume, static (m, ctx) => { if (!FromOwnServer()) OnVolume(m, ctx); }, NetDirection.ToClient)
        .Register<PositionMsg>(MsgPosition, EncodePosition, DecodePosition, static (m, ctx) => { if (!FromOwnServer()) OnPosition(m, ctx); },
            NetDirection.ToClient)
        .Register<PitchMsg>(MsgPitch, EncodePitch, DecodePitch, static (m, ctx) => { if (!FromOwnServer()) OnPitch(m, ctx); },
            NetDirection.ToClient)
        .Register<MusicMsg>(7, EncodeMusic, DecodeMusic, static (m, _) => { if (!FromOwnServer()) ReceiveMusic(m); },
            NetDirection.ToClient);

    internal static void EncodePlay(PlayMsg m, NetWriter w)
    {
        w.Byte(m.Kind).Byte(m.Scene).Guid(m.Cue).Position(m.At).Entity(m.Entity).Single(m.Volume).Int64(m.FadeNs).UInt32(m.Token);
        if (m.Check > 0) w.Single(m.Check);  // last: a client from before it stops reading here
    }
    internal static PlayMsg DecodePlay(ref NetReader r)
    {
        var m = new PlayMsg(r.Byte(), r.Byte(), r.Guid(), r.Position3(), r.Entity(), r.Single(), r.Int64(), r.UInt32());
        return r.Remaining >= 4 ? m with { Check = r.Single() } : m;
    }
    private static void EncodeVoice(VoiceMsg m, NetWriter w) =>
        w.Byte(m.Kind).Guid(m.Line).Entity(m.Speaker).Bool(m.HasPosition).Position(m.At).UInt32(m.Token).Int64(m.FadeNs);
    private static VoiceMsg DecodeVoice(ref NetReader r) =>
        new(r.Byte(), r.Guid(), r.Entity(), r.Bool(), r.Position3(), r.UInt32(), r.Int64());
    internal static void EncodeVolume(VolumeMsg m, NetWriter w) => w.UInt32(m.Token).Single(m.Volume).Int64(m.FadeNs);
    private static VolumeMsg DecodeVolume(ref NetReader r) => new(r.UInt32(), r.Single(), r.Int64());
    internal static void EncodePosition(PositionMsg m, NetWriter w) => w.UInt32(m.Token).Position(m.At);
    private static PositionMsg DecodePosition(ref NetReader r) => new(r.UInt32(), r.Position3());
    internal static void EncodePitch(PitchMsg m, NetWriter w) => w.UInt32(m.Token).Single(m.Pitch).Int64(m.FadeNs);
    private static PitchMsg DecodePitch(ref NetReader r) => new(r.UInt32(), r.Single(), r.Int64());

    /// <summary>Tests: the clock in seconds in place of the process's (null: the real one).</summary>
    internal static double? NowOverride;

    private static double Now => NowOverride ?? Environment.TickCount64 / 1000.0;

    /// <summary>Tests: a body's velocity in place of the world's (null: the real one).</summary>
    internal static Func<EntityId, Vector3?>? VelocityOverride;

    /// <summary>Tests: what <see cref="Play"/> would send to those near, in place of the send (null: the channel).</summary>
    internal static Action<float, PlayMsg>? NearOverride;

    // Tick thread. The speed a body is counted at (FastBody): 0 when it stands, walks, runs, or says nothing.
    private static float Speed(EntityId e)
    {
        if (e.IsNone) return 0;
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

    private static uint NextToken()
    {
        lock (Lock)
        {
            _nextToken = (_nextToken + 1) & ~AudioCore.RemoteBit;
            if (_nextToken == 0) _nextToken = 1;
            return _nextToken | AudioCore.RemoteBit;
        }
    }

    // ---- server side (tick thread) ----

    public static SoundHandle Play(byte kind, SoundId cue, SoundScene scene, WorldPosition at, EntityId entity, float volume,
        float radius, long fadeNs, EntityId player)
    {
        if (cue.IsNone) return SoundHandle.None;
        // a late call of an unloaded mod plays nothing: no unload would stop it on the clients any more, and its record would
        // keep the gone mod (as Kiln.Vfx's relay; docs/kiln/services/README.md, "Late calls")
        if (!ModContext.TryCallerOrRetired(PlayApi(kind), out var owner)) return SoundHandle.None;
        Start();
        if (owner is { Alive: false })
        {
            // the retired instance's own play (Kiln running its code as it unloads) keeps 0.2.0-dev.33.23's tick refusal of
            // an open relay, then plays nothing, logged once (R6, For R6 B2, rule (b): 33.23 relayed a sound no unload stopped)
            if (_channel is not null) Services.RequireTickThread("Sound (server relay)");
            ModContext.LateCall(PlayApi(kind), owner);
            return SoundHandle.None;
        }
        if (owner is not null) AudioCore.Owner();  // its sounds stop on the clients too when it unloads (Retire)
        var token = NextToken();
        var speed = kind == KindOn ? Speed(entity) : 0;
        var check = FastBody.Check(speed, VerifyRadius);
        var m = new PlayMsg(kind, (byte)scene, cue.Cue, at, entity, Math.Clamp(volume, 0f, 1f), fadeNs, token, check);
        // A fast body's sound also goes to those it reaches within seconds. Not a looping one: a client without the body would
        // hear it at the place in the message until it is stopped.
        var near = radius > 0 ? radius : 60;
        if (speed > 0 && !CueLoops(cue)) near += speed * FastBody.ReachLead;
        var n = 0;
        if (NearOverride is { } fake && kind is KindAt or KindOn) fake(near, m);
        else if (_channel is { } ch)
        {
            Services.RequireTickThread("Sound (server relay)");
            n = kind switch
            {
                KindAt or KindOn => ch.SendNear(at, near, m),
                Kind2D => ch.SendTo(player, m) ? 1 : 0,
                _ => ch.SendToAll(m),
            };
            Interlocked.Add(ref _sent, n);
        }
        // a hosting client plays the server's sounds itself, at once; the copy the channel sends its own player is dropped on arrival (FromOwnServer)
        if (Client.IsHosting && AudioCore.LocalAvailable)
        {
            var local = kind switch
            {
                KindAt => AudioCore.PlayLocal(cue, scene, AudioNative.At, EntityId.None, at, volume, 0),
                KindOn => AudioCore.PlayLocal(cue, scene, AudioNative.Follow | AudioNative.Verify | AudioNative.At, entity, at, volume, 0,
                    FastBody.Allowed(check, VerifyRadius)),
                KindMusic => AudioCore.PlayLocal(cue, scene, AudioNative.MusicSlot, EntityId.None, default, volume, fadeNs),
                Kind2D => player == Client.LocalPlayer ? AudioCore.PlayLocal(cue, scene, 0, EntityId.None, default, volume, 0) : SoundHandle.None,
                _ => AudioCore.PlayLocal(cue, scene, 0, EntityId.None, default, volume, 0),
            };
            if (!local.IsNone)
                lock (Lock) NoteHostLocalLocked(token, local);
        }
        Remember(token, owner, kind, player, m.Volume, cue, scene);
        AudioLog.Debug($"relay {KindName(kind)} {cue} -> {n} Kiln client(s){(Client.IsHosting ? " + the host" : "")} (token {token & ~AudioCore.RemoteBit})");
        return new SoundHandle(token);
    }

    // The server's record of a relayed sound: its last volume sent, while it can know the sound plays.
    private static void Remember(uint token, ModContext? owner, byte kind, EntityId player, float volume, SoundId cue, SoundScene scene,
        Near_? near = null)
    {
        var info = CookIndex.Cue(cue.Cue);
        double? ends = null;
        var ms = 0;
        if (info is { Loop: false, DurationMs: > 0 } c)
        {
            var longest = Lengths.LongestMs(cue.Cue, c.DurationMs);  // a low pitch plays it slower
            ends = Now + (longest + (double)Lengths.MarginMs(longest)) / 1000.0;  // the clients end it there at the latest (Lengths)
            ms = c.DurationMs;
        }
        var loop = kind == KindMusic || info is { Loop: true };
        lock (Lock)
        {
            if (kind == KindMusic)  // it replaces the Kiln track on every client (KILN_AUDIO_MUSIC_SLOT)
                foreach (var k in Tokens.Where(kv => kv.Value.Kind == KindMusic).Select(kv => kv.Key).ToList()) Tokens.Remove(k);
            // a client's world end stops its Game and Ambience sounds and every sound that follows an entity (kiln.audio's
            // WorldEnded); Music and Ui ones play on into its menu, so the server can't know those ended with the world
            var endsWithWorld = kind == KindOn || scene is SoundScene.Game or SoundScene.Ambience;
            Tokens[token] = new Sent_(owner, kind, player, volume, ends, loop, ++_seq, Lifecycle.ServerSession, endsWithWorld, ms) { Near = near };
            if (Tokens.Count > _pruneAt)
            {
                Prune();
                // what is left past 2 x KeepUnended has a known end still to come: look again once there are twice as many,
                // not at every play
                _pruneAt = Math.Max(2 * KeepUnended, 2 * Tokens.Count);
            }
        }
    }

    // Under Lock: forgets what has run out (or ended with its world), then of more than KeepUnended without a known end the
    // game's own cues first (most of them ended long ago on the clients), oldest first, and known loops last: one mod's
    // ambient loop must not be pushed out by every mod's hit sounds. A PlayLoopOn sound is not among them: forgetting it would
    // take it from everyone who comes near later.
    private static void Prune()
    {
        foreach (var k in Tokens.Where(kv => !Plays(kv.Value)).Select(kv => kv.Key).ToList()) Tokens.Remove(k);
        var unended = Tokens.Where(kv => kv.Value.Ends is null && kv.Value.Near is null).OrderBy(kv => kv.Value.Loop).ThenBy(kv => kv.Value.Seq)
            .Select(kv => kv.Key).ToList();
        for (var i = 0; i < unended.Count - KeepUnended; i++) Tokens.Remove(unended[i]);
    }

    // It may still play on a client: not past a cooked one-shot's length, and not a sound its server world's end stopped (a
    // hosted world closed: a mod for both sides stays loaded, so no unload ends its records; as Kiln.Vfx's relay's records).
    private static bool Plays(Sent_ s) =>
        (s.Ends is not { } end || end > Now) &&
        !(s.EndsWithWorld && (s.Session != Lifecycle.ServerSession || Lifecycle.Phase == ServerPhase.Idle));

    /// <summary>The last volume sent for a relayed sound, while the server can know it plays; else null. Any thread.</summary>
    public static float? VolumeOf(uint token)
    {
        lock (Lock) return Tokens.TryGetValue(token, out var s) && Plays(s) ? s.Volume : null;
    }

    public static void Stop(SoundHandle h, TimeSpan fade)
    {
        var fadeNs = Math.Max(0, fade.Ticks * 100);
        // off the tick thread with the relay open it throws before anything changes: the server still holds what the
        // clients still play (VolumeOf), and the host's own copy plays on as theirs do
        var send = _channel is not null && !Client.IsClientThread;
        if (send) Services.RequireTickThread("Sound.Stop (server relay)");
        SoundHandle local;
        bool known;
        lock (Lock)
        {
            HostLocal.Remove(h.Value, out local);
            known = Tokens.Remove(h.Value);
        }
        if (!local.IsNone) Sound.Stop(local, fade);
        // after the sets made off the tick thread before it; a host's client thread: with the next server tick
        if (send || known) Send(new StopMsg(h.Value, fadeNs), EntityId.None);
    }

    /// <summary>Server: a relayed sound's new volume: kept for VolumeOf, set on the host's own copy, and sent to the clients
    /// (to its one player for a PlayFor). Any thread: off the tick thread it is sent with the next tick.</summary>
    public static void SetVolume(SoundHandle h, float volume, TimeSpan fade)
    {
        var player = EntityId.None;
        SoundHandle local;
        lock (Lock)
        {
            if (Tokens.TryGetValue(h.Value, out var s))
            {
                s.Volume = volume;
                if (s.Near is { } l) l.Play = l.Play with { Volume = volume };
                if (s.Kind == Kind2D) player = s.Player;
            }
            HostLocal.TryGetValue(h.Value, out local);
        }
        if (!local.IsNone) Sound.SetVolume(local, volume, fade);
        Send(new VolumeMsg(h.Value, volume, AudioCore.FadeNs(fade)), player);
    }

    /// <summary>Server: moves a relayed sound: on the host's own copy, and on the clients (as <see cref="SetVolume"/>).</summary>
    public static void SetPosition(SoundHandle h, WorldPosition at)
    {
        var player = EntityId.None;
        SoundHandle local;
        lock (Lock)
        {
            if (Tokens.TryGetValue(h.Value, out var s))
            {
                if (s.Kind == Kind2D) player = s.Player;
                if (s.Near is { } l) l.Play = l.Play with { Kind = KindAt, Entity = EntityId.None, At = at };  // ends following
            }
            HostLocal.TryGetValue(h.Value, out local);
        }
        if (!local.IsNone) Sound.SetPosition(local, at);
        Send(new PositionMsg(h.Value, at), player);
    }

    /// <summary>Server: a relayed sound's new pitch: kept for PitchOf, set on the host's own copy, and sent to the clients
    /// (as <see cref="SetVolume"/>).</summary>
    public static void SetPitch(SoundHandle h, float pitch, TimeSpan fade)
    {
        var player = EntityId.None;
        SoundHandle local;
        lock (Lock)
        {
            if (Tokens.TryGetValue(h.Value, out var s))
            {
                s.Pitch = pitch;
                if (s.Kind == Kind2D) player = s.Player;
                if (s.Ends is { } end && pitch < 1)  // a one-shot played slower ends later
                {
                    var longest = (int)Math.Min(1e9, Math.Ceiling(s.Ms / pitch));
                    s.Ends = Math.Max(end, s.Started + (longest + (double)Lengths.MarginMs(longest)) / 1000.0);
                }
            }
            HostLocal.TryGetValue(h.Value, out local);
        }
        if (!local.IsNone) Sound.SetPitch(local, pitch, fade);
        Send(new PitchMsg(h.Value, pitch, AudioCore.FadeNs(fade)), player);
    }

    /// <summary>The last pitch sent for a relayed sound, while the server can know it plays; else null. Any thread.</summary>
    public static float? PitchOf(uint token)
    {
        lock (Lock) return Tokens.TryGetValue(token, out var s) && Plays(s) && s.Pitch > 0 ? s.Pitch : null;
    }

    /// <summary>Server: <see cref="Sound.PlayLoopOn"/>. Tick thread.</summary>
    public static SoundHandle PlayLoop(SoundId cue, EntityId entity, WorldPosition at, float volume, float radius)
    {
        if (cue.IsNone) return SoundHandle.None;
        // a late call plays nothing, as Play: no unload would ever end the loop
        if (!ModContext.TryCallerOrRetired("Sound.PlayLoopOn", out var owner)) return SoundHandle.None;
        if (ModContext.LateCall("Sound.PlayLoopOn", owner)) return SoundHandle.None;
        if (!(radius > 0)) radius = 60;  // a cue cooked with a range of 0, as PlayAt and PlayOn take it
        if (!CueLoops(cue)) return Play(KindOn, cue, SoundScene.Game, at, entity, volume, radius, 0, EntityId.None);
        Start();
        if (owner is not null) AudioCore.Owner();  // Retire ends it
        var token = NextToken();
        var play = new PlayMsg(KindOn, (byte)SoundScene.Game, cue.Cue, at, entity, Math.Clamp(volume, 0f, 1f), 0, token);
        Remember(token, owner, KindOn, EntityId.None, play.Volume, cue, SoundScene.Game, new Near_(play, radius) { Serial = SerialOf(entity) });
        Hear(token, Listeners());
        AudioLog.Debug($"relay loop {cue} on entity {entity} within {radius} m (token {token & ~AudioCore.RemoteBit})");
        return new SoundHandle(token);
    }

    // A cue that doesn't loop is over in a moment: sent once, as PlayOn does. One Kiln can't read is taken at the call's word.
    private static bool CueLoops(SoundId cue)
    {
        if (CookIndex.Cue(cue.Cue) is { } cooked) return cooked.Loop;
        try
        {
            return ReflectedResources.Get(cue.Cue, "keen::SoundContainerResource")?.Get<bool>("loop") ?? true;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            return true;
        }
    }

    /// <summary>The service tick: twice a second, every PlayLoopOn sound is matched against who is near it now; one on a body in
    /// fast flight ten times a second.</summary>
    internal static void Loops()
    {
        var now = Now;
        uint[] due;
        lock (Lock)
        {
            var all = now >= _loopsAt;
            if (!all && now < _fastLoopsAt) return;
            if (all) _loopsAt = now + LoopCheckSeconds;
            _fastLoopsAt = double.MaxValue;  // Hear sets it for a loop that is still on a fast body
            due = Tokens.Where(kv => kv.Value.Near is { } l && (all || l.Fast)).Select(kv => kv.Key).ToArray();
        }
        if (due.Length == 0) return;
        var listeners = Listeners();
        foreach (var token in due)
        {
            try
            {
                Hear(token, listeners);
            }
            catch (Exception e)
            {
                AudioLog.Warn($"relayed loop (token {token & ~AudioCore.RemoteBit}): {e.Message}");
            }
        }
    }

    // Tick thread. One loop against its listeners: the entity's place, who starts to hear it, who is gone too far.
    private static void Hear(uint token, IReadOnlyList<Listener> listeners)
    {
        Near_ loop;
        Sent_? sent;
        PlayMsg play;
        float pitch;
        lock (Lock)
        {
            if (!Tokens.TryGetValue(token, out sent) || sent.Near is not { } l) return;
            loop = l;
            play = l.Play;
            pitch = sent.Pitch;
        }
        if (sent.Session != Lifecycle.ServerSession)  // its world ended: the clients stopped it with theirs
        {
            Forget(token);
            return;
        }
        if (!play.Entity.IsNone)
        {
            // the creature went, or another one got its id since the last look (the place alone can't tell)
            if (Place(play.Entity) is not { } at || !SameOne(play.Entity, loop))
            {
                var local = Forget(token);
                if (!local.IsNone) Sound.Stop(local, TimeSpan.FromTicks(LoopGapNs / 100));
                foreach (var key in loop.Hearing) Tell(key, new StopMsg(token, LoopGapNs));
                return;
            }
            var speed = Speed(play.Entity);
            play = play with { At = at, Check = FastBody.Check(speed, VerifyRadius) };
            lock (Lock)
            {
                if (loop.Play.Entity == play.Entity) loop.Play = loop.Play with { At = at };  // else a SetPosition came meanwhile
                loop.Fast = speed > 0;
                if (loop.Fast) _fastLoopsAt = Math.Min(_fastLoopsAt, Now + FastLoopCheckSeconds);
            }
        }
        foreach (var listener in listeners)
        {
            var d = listener.At.DistanceTo(play.At);
            if (d <= loop.Radius && loop.Hearing.Add(listener.Key))
            {
                Tell(listener.Key, play);
                if (pitch > 0) Tell(listener.Key, new PitchMsg(token, pitch, 0));
            }
            else if (d > loop.Radius * LoopLeave && loop.Hearing.Remove(listener.Key))
                Tell(listener.Key, new StopMsg(token, LoopGapNs));
        }
        // Left the game, or has no place for now (a respawn): told to stop, since a client that has a place again is told to
        // play again.
        foreach (var key in loop.Hearing.Where(key => !listeners.Any(x => ReferenceEquals(x.Key, key))).ToList())
        {
            loop.Hearing.Remove(key);
            Tell(key, new StopMsg(token, LoopGapNs));
        }
        HearAsHost(token, loop, play, pitch);
    }

    // A hosting client's own copy, by the same rule (its client may also have dropped the entity and with it the sound).
    private static void HearAsHost(uint token, Near_ loop, PlayMsg play, float pitch)
    {
        if (!Client.IsHosting || !AudioCore.LocalAvailable || Place(Client.LocalPlayer) is not { } me) return;
        SoundHandle local;
        ModContext? owner;
        lock (Lock)
        {
            if (!Tokens.TryGetValue(token, out var s)) return;  // ended meanwhile
            HostLocal.TryGetValue(token, out local);
            owner = s.Owner;
        }
        var playing = !local.IsNone && Sound.State(local) is SoundState.Pending or SoundState.Playing;
        var d = me.DistanceTo(play.At);
        if (d <= loop.Radius && !playing)
        {
            var outer = ModContext.CurrentMod;
            ModContext.CurrentMod = owner;
            try
            {
                var flags = play.Entity.IsNone ? AudioNative.At : AudioNative.Follow | AudioNative.Verify | AudioNative.At;
                local = AudioCore.PlayLocal(new SoundId(play.Cue), SoundScene.Game, flags, play.Entity, play.At, play.Volume, 0,
                    FastBody.Allowed(play.Check, VerifyRadius));
            }
            finally
            {
                ModContext.CurrentMod = outer;
            }
            if (local.IsNone) return;
            if (pitch > 0) Sound.SetPitch(local, pitch);
            bool ended;
            lock (Lock)
            {
                ended = !Tokens.ContainsKey(token);  // its mod unloaded on another thread since
                if (!ended) NoteHostLocalLocked(token, local);
            }
            if (ended) Sound.Stop(local);
        }
        else if (d > loop.Radius * LoopLeave && playing)
        {
            Sound.Stop(local, TimeSpan.FromTicks(LoopGapNs / 100));
            lock (Lock) HostLocal.Remove(token);
        }
    }

    // Drops a loop's record; the host's own copy, for the caller to stop outside the lock.
    private static SoundHandle Forget(uint token)
    {
        lock (Lock)
        {
            Tokens.Remove(token);
            return HostLocal.Remove(token, out var local) ? local : SoundHandle.None;
        }
    }

    private static ulong SerialOf(EntityId e)
    {
        if (e.IsNone) return 0;
        if (SerialOverride is { } fake) return fake(e);
        try
        {
            return Game.IsTickThread && EntityRef.Of(e) is { IsNone: false } r ? r.Serial : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static bool SameOne(EntityId e, Near_ loop)
    {
        var now = SerialOf(e);
        if (loop.Serial == 0) loop.Serial = now;
        return now == 0 || now == loop.Serial;
    }

    internal static WorldPosition? Place(EntityId e)
    {
        if (e.IsNone) return null;
        if (PlaceOverride is { } fake) return fake(e);
        try
        {
            return World.Transform(e)?.Position;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static IReadOnlyList<Listener> Listeners()
    {
        if (ListenersOverride is { } fake) return fake();
        var list = new List<Listener>();
        if (_channel is null) return list;
        foreach (var p in Network.Peers)
        {
            // a host's own player is a peer too; it is served by HearAsHost
            if (p.State != NetPeerState.Ready || p.Player.IsNone || !p.HasChannel(ChannelName) ||
                (Client.IsHosting && p.Player == Client.LocalPlayer)) continue;
            if (Place(p.Player) is { } at) list.Add(new Listener(p, at));
        }
        return list;
    }

    private static void Tell(object key, object message)
    {
        if (TellOverride is { } fake)
        {
            fake(key, message);
            return;
        }
        if (_channel is not { } ch || key is not NetPeer peer) return;
        var sent = message switch
        {
            PlayMsg m => ch.SendTo(peer, m),
            PitchMsg m => ch.SendTo(peer, m),
            StopMsg m => ch.SendTo(peer, m),
            _ => false,
        };
        if (sent) Interlocked.Increment(ref _sent);
    }

    // On the tick thread: now, after the sets queued before it. Elsewhere (thread-aware, so SetVolume, SetPitch and SetPosition
    // stay any-thread): with the next tick, in call order. A token a client does not have (it never got the sound, or it ended)
    // is ignored there.
    private static void Send(object m, EntityId player)
    {
        var ch = _channel;
        if (ch is null) return;
        if (!Game.IsTickThread)
        {
            lock (Lock) Outbox.Enqueue((m, player));
            return;
        }
        FlushOutbox(ch);
        SendNow(ch, m, player);
    }

    private static void SendNow(NetChannel ch, object m, EntityId player)
    {
        var n = m switch
        {
            VolumeMsg v => player.IsNone ? ch.SendToAll(v) : ch.SendTo(player, v) ? 1 : 0,
            PositionMsg p => player.IsNone ? ch.SendToAll(p) : ch.SendTo(player, p) ? 1 : 0,
            PitchMsg p => player.IsNone ? ch.SendToAll(p) : ch.SendTo(player, p) ? 1 : 0,
            MusicMsg music => ch.SendTo(player, music) ? 1 : 0,
            StopMsg x => ch.SendToAll(x),
            _ => 0,
        };
        Interlocked.Add(ref _sent, n);
    }

    /// <summary>The service tick (tick thread): sends the sets made off it since, then at most <see cref="StopsPerTick"/>
    /// of the stops unloaded mods left.</summary>
    internal static void Flush() => Flush(StopsPerTick);

    private static void Flush(int stops)
    {
        if (_channel is not { } ch) return;
        FlushOutbox(ch);
        for (var i = 0; i < stops; i++)
        {
            uint token;
            lock (Lock)
            {
                if (!UnloadStops.TryDequeue(out token)) return;
            }
            SendNow(ch, new StopMsg(token, UnloadFadeNs), EntityId.None);
        }
    }

    private static void FlushOutbox(NetChannel ch)
    {
        while (true)
        {
            (object Message, EntityId Player) next;
            lock (Lock)
            {
                if (!Outbox.TryDequeue(out next)) return;
            }
            SendNow(ch, next.Message, next.Player);
        }
    }

    /// <summary>A mod unloads: its relayed sounds stop on the clients too (50 ms, as its own sounds do), a host's own copies
    /// with them, and the server forgets them. The clients' stops go out from the next server tick, at most
    /// <see cref="StopsPerTick"/> a tick, and only for sounds that may still play (a cooked one-shot past its length has
    /// ended there). When the server stops (or a hosted world ends) no tick follows: on the tick thread they go out at once,
    /// with any still waiting. Kiln's cleanup, not the mod's call: any thread, and it never throws.</summary>
    public static void Retire(ModContext mod)
    {
        try
        {
            List<(uint Token, bool Plays, SoundHandle Local)> mine;
            lock (Lock)
            {
                mine = Tokens.Where(kv => ReferenceEquals(kv.Value.Owner, mod))
                    .Select(kv => (kv.Key, Plays(kv.Value), HostLocal.Remove(kv.Key, out var local) ? local : SoundHandle.None))
                    .ToList();
                foreach (var (t, plays, _) in mine)
                {
                    Tokens.Remove(t);
                    if (plays && _channel is not null) UnloadStops.Enqueue(t);
                }
            }
            foreach (var (_, _, local) in mine)
                if (!local.IsNone) Sound.Stop(local, UnloadFade);
            // the server stops (Lifecycle: its mods unload in its last step): no tick sends the queue later, and the session
            // ends with this step, so kiln.net's queue of refused frames no longer matters (a music-scene sound would
            // otherwise play on in a client's menu)
            if (Lifecycle.Phase == ServerPhase.Stopping && Game.IsTickThread) Flush(int.MaxValue);
        }
        catch (Exception e)
        {
            AudioLog.Warn($"{mod.Info.Id} unloaded: its relayed sounds could not all be stopped: {e.Message}");
        }
    }

    private static readonly TimeSpan UnloadFade = TimeSpan.FromMilliseconds(50);
    private const long UnloadFadeNs = 50_000_000;  // UnloadFade

    /// <summary>The server stops (or a hosted world ends): no tick follows, so the stops an earlier unload left waiting go out
    /// now, before the mods unload (each of those unloads sends its own at once: <see cref="Retire"/>). Kiln's own handler:
    /// <see cref="Start"/> subscribes it with no mod current.</summary>
    internal static EventSubscription WatchStop() =>
        Events.On<ServerStoppingEvent>(static _ =>
        {
            try
            {
                if (Game.IsTickThread) Flush(int.MaxValue);
            }
            catch (Exception e)
            {
                AudioLog.Warn($"server stopping: the relayed stops still waiting could not all be sent: {e.Message}");
            }
        }, EventPriority.Lowest);

    public static SoundHandle Voice(byte kind, VoiceoverId line, EntityId speaker, WorldPosition? at, EntityId player, float radius)
    {
        Start();
        var token = NextToken();
        var m = new VoiceMsg(kind, line.Value, speaker, at is not null, at ?? default, token, 0);
        if (_channel is { } ch)
        {
            Services.RequireTickThread("Voiceover (server relay)");
            var n = !player.IsNone ? (ch.SendTo(player, m) ? 1 : 0)
                : at is { } p && radius > 0 ? ch.SendNear(p, radius, m)
                : ch.SendToAll(m);
            Interlocked.Add(ref _sent, n);
        }
        if (Client.IsHosting && (player.IsNone || player == Client.LocalPlayer))
        {
            var local = kind == VoiceNarrate ? Voiceover.Narrate(line) : Voiceover.PlayLocal(line, speaker, speaker.IsNone ? at : null, null);
            if (!local.IsNone)
                lock (Lock) NoteHostLocalLocked(token, local);
        }
        return new SoundHandle(token);
    }

    public static unsafe void VoiceStop(TimeSpan fade)
    {
        var fadeNs = Math.Max(0, fade.Ticks * 100);
        if (Client.IsHosting)
        {
            var t = AudioNative.T;
            if (t != null) t->VoiceoverStop(fadeNs);
        }
        if (_channel is { } ch)
        {
            Services.RequireTickThread("Voiceover.Stop (server relay)");
            Interlocked.Add(ref _sent, ch.SendToAll(new VoiceMsg(VoiceStopAll, Guid.Empty, EntityId.None, false, default, 0, fadeNs)));
        }
    }

    // ---- client side (main thread) ----

    /// <summary>A hosting client is connected only to its own server, which has already played the sound here (<see cref="Play"/>, <see cref="Voice"/>):
    /// its own player is a network peer as well, so the message would play it a second time.</summary>
    private static bool FromOwnServer()
    {
        if (!Client.IsHosting) return false;
        Interlocked.Increment(ref _received);
        return true;
    }

    private static void OnPlay(PlayMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        var scene = (SoundScene)m.Scene;
        if (!Enum.IsDefined(scene)) scene = SoundScene.Game;
        var cue = new SoundId(m.Cue);
        var h = m.Kind switch
        {
            KindAt => AudioCore.PlayLocal(cue, scene, AudioNative.At, EntityId.None, m.At, m.Volume, 0),
            KindOn => AudioCore.PlayLocal(cue, scene, AudioNative.Follow | AudioNative.Verify | AudioNative.At, m.Entity, m.At, m.Volume, 0,
                FastBody.Allowed(m.Check, VerifyRadius)),
            KindMusic => AudioCore.PlayLocal(cue, scene, AudioNative.MusicSlot, EntityId.None, default, m.Volume, m.FadeNs),
            _ => AudioCore.PlayLocal(cue, scene, 0, EntityId.None, default, m.Volume, 0),
        };
        SoundHandle before;
        lock (Lock)
        {
            if (Received.Count > 1024) PruneReceived();
            Received.Remove(m.Token, out before);
            if (!h.IsNone) Received[m.Token] = h;
        }
        if (!before.IsNone) Sound.Stop(before);  // the same sound sent again (a loop): one of it plays
        AudioLog.Debug($"server sound {KindName(m.Kind)} {cue} -> {h}");
    }

    private static void OnStop(StopMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        SoundHandle h;
        lock (Lock) Received.Remove(m.Token, out h);
        if (!h.IsNone) Sound.Stop(h, TimeSpan.FromTicks(m.FadeNs / 100));
    }

    private static void OnVolume(VolumeMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        SoundHandle h;
        lock (Lock) Received.TryGetValue(m.Token, out h);
        if (!h.IsNone) Sound.SetVolume(h, m.Volume, TimeSpan.FromTicks(Math.Max(0, m.FadeNs) / 100));  // not a number: ignored there
    }

    private static void OnPosition(PositionMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        SoundHandle h;
        lock (Lock) Received.TryGetValue(m.Token, out h);
        if (!h.IsNone) Sound.SetPosition(h, m.At);  // a position that is not finite: ignored there
    }

    private static void OnPitch(PitchMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        SoundHandle h;
        lock (Lock) Received.TryGetValue(m.Token, out h);
        if (!h.IsNone) Sound.SetPitch(h, m.Pitch, TimeSpan.FromTicks(Math.Max(0, m.FadeNs) / 100));  // not above 0: ignored there
    }

    private static void OnVoice(VoiceMsg m, NetContext ctx)
    {
        Interlocked.Increment(ref _received);
        if (m.Kind == VoiceStopAll)
        {
            Voiceover.Stop(TimeSpan.FromTicks(m.FadeNs / 100));
            return;
        }
        var line = new VoiceoverId(m.Line);
        // remote client: the speaker's id is not proven to match here; play at the speaker's position instead
        var h = m.Kind == VoiceNarrate
            ? Voiceover.Narrate(line)
            : Voiceover.PlayLocal(line, EntityId.None, m.HasPosition ? m.At : null, null);
        lock (Lock)
            if (!h.IsNone) Received[m.Token] = h;
    }

    /// <summary>Client: the link to the server is gone. The game ends world, ambience and following sounds itself; what the
    /// server played in another scene (its music, an interface loop, a narration) would play on in the menu and the next
    /// world: it ends here, and its tokens are forgotten.</summary>
    internal static void ServerLinkLost()
    {
        List<SoundHandle> playing;
        lock (Lock)
        {
            playing = [.. Received.Values];
            Received.Clear();
        }
        foreach (var h in playing)
        {
            try
            {
                Sound.Stop(h, UnloadFade);
            }
            catch (Exception e)
            {
                AudioLog.Warn($"left the server: one of its sounds could not be stopped: {e.Message}");
            }
        }
        if (playing.Count > 0) AudioLog.Debug($"left the server: {playing.Count} of its sounds stopped");
    }

    private static void PruneReceived()
    {
        foreach (var k in Received.Where(kv => !Sound.IsPlaying(kv.Value)).Select(kv => kv.Key).ToList()) Received.Remove(k);
    }

    // ---- test seam: the receive side in one process, through the wire codecs ----

    internal static void Loopback(object m)
    {
        var w = new NetWriter();
        switch (m)
        {
            case PlayMsg p:
                EncodePlay(p, w);
                OnPlay(Decode(w, DecodePlay), default!);
                break;
            case StopMsg s:
                w.UInt32(s.Token).Int64(s.FadeNs);
                var r = new NetReader(w.WrittenSpan);
                OnStop(new StopMsg(r.UInt32(), r.Int64()), default!);
                break;
            case VolumeMsg v:
                EncodeVolume(v, w);
                OnVolume(Decode(w, DecodeVolume), default!);
                break;
            case PositionMsg p:
                EncodePosition(p, w);
                OnPosition(Decode(w, DecodePosition), default!);
                break;
            case PitchMsg p:
                EncodePitch(p, w);
                OnPitch(Decode(w, DecodePitch), default!);
                break;
        }
    }

    private delegate T Decoder<T>(ref NetReader r);

    private static T Decode<T>(NetWriter w, Decoder<T> decode)
    {
        var r = new NetReader(w.WrittenSpan);
        return decode(ref r);
    }

    internal static SoundHandle ReceivedFor(uint token)
    {
        lock (Lock) return Received.TryGetValue(token, out var h) ? h : SoundHandle.None;
    }

    /// <summary>Tests: what waits for the next server tick (sets made off the tick thread, and unloaded mods' stops).</summary>
    internal static int Queued
    {
        get
        {
            lock (Lock) return Outbox.Count + UnloadStops.Count;
        }
    }

    private static string KindName(byte k) => k switch
    {
        Kind2D => "2D-for-player", KindAt => "at", KindOn => "on", KindMusic => "music", KindAll2D => "2D", _ => "?",
    };

    // the Sound member a relayed play of this kind comes from, as a late call's log line names it
    private static string PlayApi(byte k) => k switch
    {
        Kind2D => "Sound.PlayFor", KindAt => "Sound.PlayAt", KindOn => "Sound.PlayOn", KindMusic => "Sound.PlayMusic", _ => "Sound.Play2D",
    };
}

/// <summary>Started by the service autostart (or the first use of Kiln.Audio): opens the relay channel so a client
/// receives server sounds even when none of its mods touched Kiln.Audio.</summary>
internal static class AudioStartup
{
    private static int _started;

    static AudioStartup() => Ensure();

    public static void Ensure()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        try
        {
            AudioRelay.Start();
            AudioCaps.Rows.Ensure();
            CookIndex.ScanLoadedModsOffTick();  // on the pool (HTR 32.36: no first reads on the tick)
            GameRumble.Start();  // the player's "Controller rumble" (0.2.0-dev.32.37): the game's vibration sounds as rumble
            unsafe
            {
                AudioLog.Info($"Kiln.Audio up: {(AudioNative.T != null ? "kiln.audio present (client playback)" : "no kiln.audio (server: relay only)")}, " +
                              $"relay channel {(AudioRelay.Open ? AudioRelay.ChannelName + " v" + AudioRelay.ChannelVersion + " open" : "off (no kiln.net)")}");
            }
        }
        catch (Exception e)
        {
            AudioLog.Warn($"startup: {e.Message}");
        }
    }
}
