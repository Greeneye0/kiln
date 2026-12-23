// SPDX-License-Identifier: MIT
// Model colours (0.2.0-dev.33.28): the server's layers by entity and mod, which of them shows, its end, a creature that is
// gone, kiln:visuals_colors v1 to the other players, and kiln.render's model_colors_* on the clients that draw.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal static unsafe class ModelColorsNative
{
    // kiln-game-value: not a game value: Kiln's own kiln.render C ABI offsets (native/core/abi/services/kiln_render.h)
    public const uint TailOffset = 424;
    public const uint TableSize = 456;

    [StructLayout(LayoutKind.Sequential)]
    public struct Entry
    {
        public uint Size;
        public uint Entity;
        public fixed float Glow[3];
        public fixed float Tint[3];
        public uint FadeMs;
        public int Priority;
        public float PulseLow;
        public uint PulseMs;
        public uint PulsePhaseMs;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct StatusData
    {
        public uint Size;
        public byte Available;
        public byte TapInstalled;
        public byte Staged;
        public byte Reserved;
        public uint Targets;
        public uint Applied;
        public ulong Uploads;
        public ulong Marks;
        public fixed byte Detail[160];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Tail
    {
        public delegate* unmanaged[Cdecl]<ulong, Entry*, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, int> Clear;
        public delegate* unmanaged[Cdecl]<ulong, int> ClearOwner;
        public delegate* unmanaged[Cdecl]<StatusData*, int> Status;
    }

    private static Lazy<nint> _renderTable = new(Lookup);

    private static nint Lookup() => (nint)Services.Get<ServiceHeader>(VisualsGlowNative.RenderService, 1);

    internal static void Reset() => Volatile.Write(ref _renderTable, new Lazy<nint>(Lookup));

    public static Tail* Table
    {
        get
        {
            var header = (ServiceHeader*)Volatile.Read(ref _renderTable).Value;
            if (header == null || header->Size < TableSize) return null;
            var tail = (Tail*)((byte*)header + TailOffset);
            return tail->Set != null && tail->Clear != null && tail->ClearOwner != null && tail->Status != null ? tail : null;
        }
    }

    /// <summary>Null: drawing model colours works here. Else why not.</summary>
    public static string? WhyOff()
    {
        var tail = Table;
        if (tail == null) return "kiln.render is missing or older than 0.2.0-dev.33.28 (model colours)";
        var status = new StatusData { Size = (uint)sizeof(StatusData) };
        if (tail->Status(&status) != VisualsNative.Ok) return "kiln.render's model colour status could not be read";
        if (status.Available != 0) return null;
        var length = 0;
        while (length < 160 && status.Detail[length] != 0) length++;
        return length == 0 ? "kiln.render's model colours are off on this client" : Encoding.UTF8.GetString(status.Detail, length);
    }

    public static Entry From(in ModelColorsRecord record)
    {
        var entry = new Entry
        {
            Size = (uint)sizeof(Entry),
            Entity = record.EntityId,
            FadeMs = record.FadeMs,
            PulseLow = record.BeatLow / 255f,
            PulseMs = record.BeatMs,
            PulsePhaseMs = record.BeatAgeMs,
        };
        for (var i = 0; i < 3; i++)
        {
            entry.Glow[i] = ((record.Glow >> (8 * i)) & 0xFF) / 255f;
            entry.Tint[i] = ((record.Tint >> (8 * i)) & 0xFF) / 255f;
        }
        return entry;
    }
}

/// <summary>Whether a server entity is there, and which life of its id it is.</summary>
internal enum ModelColorsLook
{
    Unknown,
    Absent,
    Alive,
}

internal interface IModelColorsHost
{
    bool IsClient { get; }
    bool IsHosting { get; }
    bool InGame { get; }
    /// <summary>A dedicated server draws nothing: it can keep and send colours when Kiln's runtime is there.</summary>
    bool ServerAvailable { get; }
    /// <summary>This game can draw them.</summary>
    bool DrawAvailable { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    long NowMs { get; }
    ModelColorsLook Look(EntityId entity, out uint generation);
    int NativeSet(ulong owner, in ModelColorsNative.Entry entry);
    int NativeClear(ulong owner, uint entity, uint fadeMs);
    int NativeClearOwner(ulong owner);
    ulong CreateOwner();
    int MaxWireMessageBytes { get; }
    bool HasReadyPeers { get; }
    void SendToPeer(object peer, ushort messageId, byte[] body);
    void Broadcast(ushort messageId, byte[] body);
    void Log(LogLevel level, string message);
}

internal sealed unsafe class LiveModelColorsHost : IModelColorsHost
{
    public static readonly LiveModelColorsHost Instance = new();

    public bool IsClient => Client.Available && Client.IsClient;
    public bool IsHosting => Client.Available && Client.IsHosting;
    public bool InGame => Client.Available && Client.InGame;
    public bool ServerAvailable => VisualsNative.T != null || Network.Available;
    public bool DrawAvailable => ModelColorsNative.WhyOff() is null;
    public uint ClientWorldSession => Client.Available ? Client.ClientWorldSession : 0u;
    public uint ServerWorldSession => Client.Available ? Client.ServerWorldSession : 0u;
    public long NowMs => Environment.TickCount64;

    private ulong _readOwner;

    public ModelColorsLook Look(EntityId entity, out uint generation)
    {
        generation = 0;
        if (Capabilities.Is("world.entity_incarnation"))
        {
            if (_readOwner == 0) _readOwner = Backend.Current.OwnerCreate("kiln.visuals.colors.read");
            var read = WorldConcurrent.OpenForService(_readOwner, entity);
            if (read.IsOk)
            {
                generation = read.Value.Generation;
                return ModelColorsLook.Alive;
            }
            return read.Status == ReadStatus.Absent ? ModelColorsLook.Absent : ModelColorsLook.Unknown;
        }
        // no entity generations on this build: whether something with this id is there at all
        if (!World.Available) return ModelColorsLook.Unknown;
        return World.Exists(entity) ? ModelColorsLook.Alive : ModelColorsLook.Absent;
    }

    public int NativeSet(ulong owner, in ModelColorsNative.Entry entry)
    {
        var tail = ModelColorsNative.Table;
        if (tail == null) return VisualsNative.ErrUnavailable;
        fixed (ModelColorsNative.Entry* p = &entry)
            return tail->Set(owner, p);
    }

    public int NativeClear(ulong owner, uint entity, uint fadeMs)
    {
        var tail = ModelColorsNative.Table;
        return tail == null ? VisualsNative.ErrUnavailable : tail->Clear(owner, entity, fadeMs);
    }

    public int NativeClearOwner(ulong owner)
    {
        var tail = ModelColorsNative.Table;
        return tail == null ? VisualsNative.ErrUnavailable : tail->ClearOwner(owner);
    }

    public ulong CreateOwner() => Backend.Current.OwnerCreate("kiln.visuals.colors");

    public int MaxWireMessageBytes => VisualsRuntime.ModelColorsChannel?.MaxMessageBytes ?? VisualsWire.MaxMessageBytes;

    public bool HasReadyPeers => ReadyPeers().Any();

    private IEnumerable<NetPeer> ReadyPeers()
    {
        if (VisualsRuntime.ModelColorsChannel is null || !Network.Available) yield break;
        var hosting = IsHosting;
        var local = VisualsRuntime.LocalPlayerOverride ??
                    (Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None);
        foreach (var peer in Network.Peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready) continue;
            if (VisualsRuntime.IsLocalHostPeer(peer, hosting, local)) continue;
            if (peer.HasChannel(ModelColorsWire.ChannelName)) yield return peer;
        }
    }

    public void SendToPeer(object peer, ushort messageId, byte[] body)
    {
        if (peer is NetPeer netPeer && VisualsRuntime.ModelColorsChannel is { } channel)
            channel.SendRaw(netPeer, messageId, body);
    }

    public void Broadcast(ushort messageId, byte[] body)
    {
        if (VisualsRuntime.ModelColorsChannel is not { } channel) return;
        foreach (var peer in ReadyPeers()) channel.SendRaw(peer, messageId, body);
    }

    public void Log(LogLevel level, string message) => Backend.Current.Log(0, level, "visuals: " + message);
}

internal static unsafe partial class VisualsRuntime
{
    /// <summary>At most one change sent for one entity in this long; a later one waits and is faded to over as long.</summary>
    // kiln-game-value: not a game value: Kiln's own rate for model colours on the wire
    internal const int ModelColorsSendMs = 250;
    /// <summary>How long an entity that has never been seen is waited for (one just spawned).</summary>
    internal const int ModelColorsWaitMs = 5000;
    private const int ModelColorsLookSteps = 5;

    private sealed class ColorsEntry
    {
        public required ModelColors Colors;
        public long Until;  // 0: until cleared
        public ulong Order;
    }

    private sealed class ColorsEntity
    {
        public readonly Dictionary<ulong, ColorsEntry> Owners = new(1);
        public bool Seen;
        public uint Generation;
        public long Since;
        public ModelColorsRecord? Told;  // what the other players were last sent
        public long ToldAt = long.MinValue / 2;
        public bool Waiting;             // a change not yet sent
        public ushort WaitingFade;
    }

    private static IModelColorsHost _colorsHost = LiveModelColorsHost.Instance;
    internal static NetChannel? ModelColorsChannel;

    private static readonly Dictionary<uint, ColorsEntity> ServerColors = new();
    private static ulong _colorsOrder;
    private static uint _colorsServerSession;
    private static ulong _colorsStep;

    private static readonly Dictionary<uint, ModelColorsRecord> SyncedColors = new();
    private static uint _colorsClientSession;
    private static ulong _colorsNativeOwner;
    private static int _colorsBadPackets;

    internal static bool IsModelColorsAvailable()
    {
        return _colorsHost.IsClient ? _colorsHost.DrawAvailable : _colorsHost.ServerAvailable;
    }

    internal static void ResetModelColors(IModelColorsHost? host = null)
    {
        lock (StateLock)
        {
            try { ModelColorsChannel?.Dispose(); } catch { /* closing on reset */ }
            ModelColorsChannel = null;
            ServerColors.Clear();
            SyncedColors.Clear();
            _colorsOrder = 0;
            _colorsServerSession = 0;
            _colorsStep = 0;
            _colorsClientSession = 0;
            _colorsNativeOwner = 0;
            _colorsBadPackets = 0;
            _colorsHost = host ?? LiveModelColorsHost.Instance;
        }
        ModelColorsNative.Reset();
    }

    private static void OpenModelColorsChannel()
    {
        if (ModelColorsChannel is not null) return;
        var channel = Network.Channel(ModelColorsWire.ChannelName, ModelColorsWire.ChannelVersion, required: false,
            maxMessageBytes: VisualsWire.MaxMessageBytes);
        channel.OnRaw(OnRawModelColors);
        channel.Ready += OnModelColorsReady;
        ModelColorsChannel = channel;
    }

    // ---- the server's calls ----

    internal static void SetModelColors(EntityId entity, ModelColors colors)
    {
        const string api = "Visuals.SetModelColors";
        RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        ArgumentNullException.ThrowIfNull(colors);
        Validate(colors, api);
        EnsureStarted();
        VisualsCaps.Require(VisualsCaps.ModelColors);
        var owner = RequireOwner(api, null, out var mod);
        if (mod is { Alive: false }) throw new InvalidOperationException("the mod is unloading");
        WatchMod(mod);

        var look = _colorsHost.Look(entity, out var generation);
        List<ModelColorsRecord> send = [];
        lock (StateLock)
        {
            var now = _colorsHost.NowMs;
            if (ServerColors.TryGetValue(entity.Value, out var state) && state.Seen &&
                (look == ModelColorsLook.Absent || (look == ModelColorsLook.Alive && state.Generation != generation)))
            {
                // the id belongs to something else now: nothing of the old one stays
                ForgetColorsLocked(entity.Value, state, send);
                state = null;
            }
            if (state is null)
            {
                ServerColors[entity.Value] = state = new ColorsEntity { Since = now };
            }
            if (!state.Seen && look == ModelColorsLook.Alive)
            {
                state.Seen = true;
                state.Generation = generation;
            }
            if (state.Owners.Count == 0 && !state.Seen) state.Since = now;
            var until = colors.Duration is { } d ? now + (long)Math.Min(d.TotalMilliseconds, long.MaxValue / 4) : 0;
            state.Owners[owner] = new ColorsEntry { Colors = colors, Until = until, Order = ++_colorsOrder };
            ChangedColorsLocked(entity.Value, state, Millis(colors.FadeSeconds), now, send);
        }
        SendModelColors(send);
    }

    internal static void ClearModelColors(EntityId entity, float fadeSeconds)
    {
        const string api = "Visuals.ClearModelColors";
        RequireServerTick(api);
        if (entity.IsNone) throw new ArgumentException($"{api}: entity must not be EntityId.None", nameof(entity));
        if (!(fadeSeconds >= 0f && fadeSeconds <= 60f))
            throw new ArgumentOutOfRangeException(nameof(fadeSeconds), fadeSeconds, $"{api}: fadeSeconds must be 0 to 60");
        EnsureStarted();
        var owner = RequireOwner(api, null, out var mod);
        WatchMod(mod);
        List<ModelColorsRecord> send = [];
        lock (StateLock)
        {
            if (!ServerColors.TryGetValue(entity.Value, out var state) || !state.Owners.Remove(owner)) return;
            ChangedColorsLocked(entity.Value, state, Millis(fadeSeconds), _colorsHost.NowMs, send);
        }
        SendModelColors(send);
    }

    internal static ShownModelColors? ModelColorsOf(EntityId entity)
    {
        if (entity.IsNone) return null;
        var caller = CallerOwnerOverride?.Invoke() ?? ModContext.CurrentMod?.Owner ?? 0;
        lock (StateLock)
        {
            if (_colorsHost.IsClient && !_colorsHost.IsHosting)
                return SyncedColors.TryGetValue(entity.Value, out var r)
                    ? new ShownModelColors { Colors = ColorsOf(in r), Mine = false }
                    : null;
            if (!ServerColors.TryGetValue(entity.Value, out var state) || Winner(state) is not { } w) return null;
            var colors = w.Entry.Until == 0
                ? w.Entry.Colors with { Duration = null }
                : w.Entry.Colors with { Duration = TimeSpan.FromMilliseconds(Math.Max(0, w.Entry.Until - _colorsHost.NowMs)) };
            return new ShownModelColors { Colors = colors, Mine = caller != 0 && w.Owner == caller };
        }
    }

    private static void Validate(ModelColors c, string api)
    {
        if (!(c.FadeSeconds >= 0f && c.FadeSeconds <= 60f))
            throw new ArgumentException($"{api}: FadeSeconds must be 0 to 60", nameof(c));
        if (c.Duration is { } d && d <= TimeSpan.Zero)
            throw new ArgumentException($"{api}: Duration must be positive, or null", nameof(c));
        if (c.Pulse is { } p && !(p.Low >= 0f && p.Low <= 1f && p.Seconds >= 0.1f && p.Seconds <= 60f))
            throw new ArgumentException($"{api}: Pulse needs Low 0 to 1 and Seconds 0.1 to 60", nameof(c));
    }

    private static ushort Millis(float seconds) => (ushort)Math.Clamp(MathF.Round(seconds * 1000f), 0f, ushort.MaxValue);

    private static uint Rgb(Color c) => c.R | (uint)c.G << 8 | (uint)c.B << 16;

    private static ModelColors ColorsOf(in ModelColorsRecord r) => new()
    {
        Glow = new Color((byte)r.Glow, (byte)(r.Glow >> 8), (byte)(r.Glow >> 16)),
        Tint = new Color((byte)r.Tint, (byte)(r.Tint >> 8), (byte)(r.Tint >> 16)),
        FadeSeconds = r.FadeMs / 1000f,
        Pulse = r.BeatMs == 0 ? null : new ModelPulse(r.BeatLow / 255f, r.BeatMs / 1000f),
    };

    private static (ulong Owner, ColorsEntry Entry)? Winner(ColorsEntity state)
    {
        (ulong Owner, ColorsEntry Entry)? best = null;
        foreach (var (owner, entry) in state.Owners)
            if (best is not { } b || entry.Colors.Priority > b.Entry.Colors.Priority ||
                (entry.Colors.Priority == b.Entry.Colors.Priority && entry.Order > b.Entry.Order))
                best = (owner, entry);
        return best;
    }

    private static ModelColorsRecord RecordOf(uint entity, ColorsEntity state, ushort fadeMs, long now)
    {
        if (Winner(state) is not { } w) return ModelColorsRecord.Clear(entity, fadeMs);
        var c = w.Entry.Colors;
        ushort beat = 0, age = 0;
        byte low = 0;
        if (c.Pulse is { } pulse)
        {
            beat = Millis(pulse.Seconds);
            age = (ushort)(now % beat);  // the server's clock: everyone, and every creature of this beat, in step
            low = (byte)MathF.Round(pulse.Low * 255f);
        }
        return new ModelColorsRecord(entity, Rgb(c.Glow), Rgb(c.Tint), fadeMs, beat, age, low, IsClear: false);
    }

    /// <summary>What shows may have changed: drawn here at once, sent to the others now or in a moment.</summary>
    private static void ChangedColorsLocked(uint entity, ColorsEntity state, ushort fadeMs, long now, List<ModelColorsRecord> send)
    {
        var record = RecordOf(entity, state, fadeMs, now);
        DrawColorsLocked(in record);
        if (state.Told is { } told ? told.SameLook(record) : record.IsClear)
        {
            state.Waiting = false;
        }
        else if (now - state.ToldAt >= ModelColorsSendMs)
        {
            send.Add(record);
            state.Told = record;
            state.ToldAt = now;
            state.Waiting = false;
        }
        else
        {
            state.Waiting = true;
            state.WaitingFade = fadeMs;
        }
    }

    /// <summary>The entity is gone (or its id another's): every mod's colours go, at once.</summary>
    private static void ForgetColorsLocked(uint entity, ColorsEntity state, List<ModelColorsRecord> send)
    {
        state.Owners.Clear();
        var record = ModelColorsRecord.Clear(entity, 0);
        DrawColorsLocked(in record);
        if (state.Told is { IsClear: false }) send.Add(record);
        ServerColors.Remove(entity);
    }

    private static void SendModelColors(List<ModelColorsRecord> records)
    {
        if (records.Count == 0 || !_colorsHost.HasReadyPeers) return;
        foreach (var chunk in ModelColorsWire.Encode(records, reset: false, _colorsHost.MaxWireMessageBytes))
            _colorsHost.Broadcast(ModelColorsWire.MsgDelta, chunk);
    }

    // ---- the server's step ----

    internal static void PumpModelColors()
    {
        List<ModelColorsRecord> send = [];
        List<uint>? toLook = null;
        lock (StateLock)
        {
            var session = _colorsHost.ServerWorldSession;
            if (session != _colorsServerSession)
            {
                if (_colorsServerSession != 0 && ServerColors.Count > 0)
                {
                    ServerColors.Clear();  // another world: its entities are not these
                    DropDrawnColorsLocked();
                }
                _colorsServerSession = session;
            }
            if (ServerColors.Count == 0) return;
            var look = ++_colorsStep % ModelColorsLookSteps == 0;
            var now = _colorsHost.NowMs;
            List<uint>? done = null;
            foreach (var (entity, state) in ServerColors)
            {
                ushort? ended = null;
                foreach (var (owner, entry) in state.Owners.ToArray())
                {
                    if (entry.Until == 0 || now < entry.Until) continue;
                    state.Owners.Remove(owner);  // what shows next is faded to over the ended one's own time
                    ended = Millis(entry.Colors.FadeSeconds);
                }
                if (ended is { } fade)
                {
                    ChangedColorsLocked(entity, state, fade, now, send);
                }
                else if (state.Waiting && now - state.ToldAt >= ModelColorsSendMs)
                {
                    ChangedColorsLocked(entity, state, Math.Max(state.WaitingFade, (ushort)ModelColorsSendMs), now, send);
                }
                if (state.Owners.Count == 0 && !state.Waiting && now - state.ToldAt >= ModelColorsSendMs) (done ??= []).Add(entity);
                else if (look && state.Owners.Count > 0) (toLook ??= []).Add(entity);
            }
            if (done is not null)
                foreach (var entity in done) ServerColors.Remove(entity);
        }

        if (toLook is not null)
        {
            var seen = new List<(uint Entity, ModelColorsLook Look, uint Generation)>(toLook.Count);
            foreach (var entity in toLook)
            {
                var look = _colorsHost.Look(new EntityId(entity), out var generation);
                seen.Add((entity, look, generation));
            }
            lock (StateLock)
            {
                var now = _colorsHost.NowMs;
                foreach (var (entity, look, generation) in seen)
                {
                    if (!ServerColors.TryGetValue(entity, out var state)) continue;
                    if (look == ModelColorsLook.Alive && !state.Seen)
                    {
                        state.Seen = true;
                        state.Generation = generation;
                    }
                    else if ((look == ModelColorsLook.Alive && state.Generation != generation) ||
                             (look == ModelColorsLook.Absent && (state.Seen || now - state.Since >= ModelColorsWaitMs)))
                    {
                        ForgetColorsLocked(entity, state, send);
                    }
                }
            }
        }
        SendModelColors(send);
    }

    internal static void OnModelColorsOwnerUnloaded(ulong owner)
    {
        List<ModelColorsRecord> send = [];
        lock (StateLock)
        {
            var now = _colorsHost.NowMs;
            foreach (var (entity, state) in ServerColors)
                if (state.Owners.Remove(owner))
                    ChangedColorsLocked(entity, state, 0, now, send);
        }
        SendModelColors(send);
    }

    internal static void OnModelColorsServerStopping()
    {
        lock (StateLock)
        {
            ServerColors.Clear();
            DropDrawnColorsLocked();
        }
    }

    // ---- this client's drawing ----

    private static ulong DrawOwnerLocked()
    {
        if (_colorsNativeOwner == 0) _colorsNativeOwner = _colorsHost.CreateOwner();
        return _colorsNativeOwner;
    }

    private static void DrawColorsLocked(in ModelColorsRecord record)
    {
        if (!_colorsHost.IsClient) return;
        var owner = DrawOwnerLocked();
        if (owner == 0) return;
        if (record.IsClear)
        {
            _colorsHost.NativeClear(owner, record.EntityId, record.FadeMs);
            return;
        }
        var entry = ModelColorsNative.From(in record);
        _colorsHost.NativeSet(owner, in entry);
    }

    private static void DropDrawnColorsLocked()
    {
        if (_colorsHost.IsClient && _colorsNativeOwner != 0) _colorsHost.NativeClearOwner(_colorsNativeOwner);
    }

    private static bool HasModelColorsClientStateLocked() => SyncedColors.Count > 0;

    internal static void PumpModelColorsClient()
    {
        lock (StateLock)
        {
            if (SyncedColors.Count == 0 || !_colorsHost.InGame) return;
            var session = _colorsHost.ClientWorldSession;
            if (_colorsClientSession == 0)
            {
                _colorsClientSession = session;
            }
            else if (session != _colorsClientSession)
            {
                SyncedColors.Clear();
                _colorsClientSession = 0;
                DropDrawnColorsLocked();
            }
        }
    }

    internal static void OnModelColorsClientDisconnected()
    {
        lock (StateLock)
        {
            if (SyncedColors.Count == 0) return;
            SyncedColors.Clear();
            _colorsClientSession = 0;
            DropDrawnColorsLocked();
        }
    }

    // ---- kiln:visuals_colors v1 ----

    internal static void OnModelColorsReady(NetPeer peer)
    {
        if (peer.IsServer) return;
        if (IsLocalHostPeer(peer, _colorsHost.IsHosting, _host.LocalPlayer)) return;
        SendModelColorsSnapshot(peer);
    }

    internal static void SendModelColorsSnapshot(object peer)
    {
        var all = new List<ModelColorsRecord>();
        lock (StateLock)
        {
            var now = _colorsHost.NowMs;
            foreach (var (entity, state) in ServerColors)
                if (state.Owners.Count > 0)
                    all.Add(RecordOf(entity, state, 0, now));
        }
        foreach (var chunk in ModelColorsWire.Encode(all, reset: true, _colorsHost.MaxWireMessageBytes))
            _colorsHost.SendToPeer(peer, ModelColorsWire.MsgSnapshot, chunk);
    }

    private static void OnRawModelColors(NetContext ctx, ushort messageId, ReadOnlySpan<byte> body) =>
        OnModelColorsMessage(ctx.Direction == NetDirection.ToServer || !ctx.Sender.IsServer, messageId, body);

    internal static bool OnModelColorsMessage(bool toServer, ushort messageId, ReadOnlySpan<byte> body)
    {
        if (toServer) return false;
        if (_colorsHost.IsHosting) return true;
        if (messageId is not (ModelColorsWire.MsgSnapshot or ModelColorsWire.MsgDelta) ||
            !ModelColorsWire.TryDecode(body, out var reset, out var records))
        {
            if (Interlocked.Increment(ref _colorsBadPackets) <= MaxBadPacketLogs)
                _colorsHost.Log(LogLevel.Warn, $"kiln:visuals_colors: ignored a malformed message {messageId}");
            return false;
        }
        lock (StateLock)
        {
            if (reset)
            {
                SyncedColors.Clear();
                _colorsClientSession = 0;
                DropDrawnColorsLocked();
            }
            foreach (var record in records)
            {
                if (record.IsClear) SyncedColors.Remove(record.EntityId);
                else SyncedColors[record.EntityId] = record;
                DrawColorsLocked(in record);
            }
            if (_colorsHost.InGame) _colorsClientSession = _colorsHost.ClientWorldSession;
        }
        return true;
    }
}
