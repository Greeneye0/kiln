// SPDX-License-Identifier: MIT
// The channel kiln:ui.entityscreens v1 (0.2.0-dev.32.3, EMBER #14d v2): the server's yes before a client opens a storage
// chest, a factory or a Flame Altar screen (Ui.OpenEntityScreen's v2 kinds). The server checks almost nothing per action on
// those screens, so it runs the game's own interaction checks for the asking player first (kiln-core's
// kiln.ui.entitycheck) and the client opens only on its yes. Not required: a server without it (vanilla, an older Kiln)
// leaves these kinds SERVER_MISSING, never a client-only open.
// The channel kiln:ui.entitycheck v1 (0.2.0-dev.32.17, EMBER #14d follow-ups): the same messages for every kind
// (kiln.ui.entityscreens v4: also an NPC's and a station's crafting screen and the altar's pages). A client asks there when
// the server has it, else kiln:ui.entityscreens for the v2 kinds only (a Kiln server of 0.2.0-dev.32.3 to 32.16); a
// server answers on the channel it was asked on. With no such channel a crafting kind opens on the client's own
// checks as before (the result says so). An unready connection or a server whose check is off refuses NOT_CONFIRMED.
// Messages (integers little-endian):
//   1 client -> server  ask:     u64 id (the client's request), u32 target, u32 kind
//   2 server -> client  answer:  u64 id, u32 why (KILN_UI_ENTITY_SCREEN_WHY_*, 0 = yes), str reason
// The client's kiln-core asks through the link Kiln.Ui sets (kiln.ui.entityscreens v2 link/answer): sent to the server, or
// on a host checked in process by its own server world (the same native check, the host's player). The server's check
// runs in its next step that queries the player and answers on its tick.
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

internal sealed record EntityScreenAsk(ulong Id, uint Target, uint Screen)
{
    internal const ushort MessageId = 1;
    internal static void Encode(EntityScreenAsk m, NetWriter w) => w.UInt64(m.Id).UInt32(m.Target).UInt32(m.Screen);
    internal static EntityScreenAsk Decode(ref NetReader r) => new(r.UInt64(), r.UInt32(), r.UInt32());
}

internal sealed record EntityScreenAnswer(ulong Id, uint Why, string Reason)
{
    internal const ushort MessageId = 2;
    internal static void Encode(EntityScreenAnswer m, NetWriter w) => w.UInt64(m.Id).UInt32(m.Why).String(m.Reason);
    internal static EntityScreenAnswer Decode(ref NetReader r) => new(r.UInt64(), r.UInt32(), r.String(UiEntityScreensNet.ReasonBytes));
}

internal static unsafe class UiEntityScreensNet
{
    internal const string ChannelName = "kiln:ui.entityscreens";
    internal const string ChannelVersion = "1";
    internal const string CheckChannelName = "kiln:ui.entitycheck";  // since 0.2.0-dev.32.17: every kind
    internal const string CheckChannelVersion = "1";
    internal const string CheckService = "kiln.ui.entitycheck";
    internal const uint CheckVersion = 1;
    internal const int ReasonBytes = 191;  // a reason fits kiln-core's 192-byte field with its NUL
    internal const uint WhyNone = 0, WhyServerMissing = 16, WhyNotConfirmed = 17;
    internal const uint StorageChest = 3, FlameAltar = 5;
    internal const uint NpcCrafting = 1, StationCrafting = 2, AltarItemPickup = 10;  // 0.2.0-dev.32.17: kinds 1..10

    [StructLayout(LayoutKind.Sequential)]
    internal struct CheckStatus
    {
        public uint Size, Available, Pending, Screens;  // Screens since 0.2.0-dev.32.17 (was reserved, 0)
        public fixed byte Reason[UiEntityScreens.ReasonBytes];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CheckTable
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<CheckStatus*, int> Status;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, uint, delegate* unmanaged[Cdecl]<ulong, uint, byte*, void*, void>,
            void*, ulong*, int> Check;
    }

    private static Lazy<nint> _check = new(FindCheck);
    private static nint FindCheck()
    {
        try { return (nint)Services.Get<CheckTable>(CheckService, CheckVersion); }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or DllNotFoundException) { return 0; }
    }

    internal static CheckTable* Checks
    {
        get
        {
            var t = (CheckTable*)Volatile.Read(ref _check).Value;
            return t != null && t->Header.Size >= sizeof(CheckTable) && t->Status != null && t->Check != null ? t : null;
        }
    }

    private static readonly object Gate = new();
    private static NetChannel? _channel, _checkChannel;
    private static bool _started, _linked;
    // server side (and a host's own asks): a check's key -> who gets its answer (null peer: this host's own client) and
    // on which channel (Wide: kiln:ui.entitycheck)
    private static readonly Dictionary<long, (NetPeer? Peer, ulong Id, bool Wide)> Waiting = new();
    private static long _next;

    // ---- seams (tests): the session, the server link and the sends ----
    internal static Func<bool> IsHosting = static () => Client.IsHosting && Client.HasLocalPlayer;
    internal static Func<EntityId> LocalPlayer = static () => Client.LocalPlayer;
    internal static Func<bool> ServerHasChannel = static () =>
        Network.Server is { State: NetPeerState.Ready } s && s.HasChannel(ChannelName);
    internal static Func<EntityScreenAsk, bool> SendToServer = static m => _channel?.SendToServer(m) == true;
    internal static Func<NetPeer, EntityScreenAnswer, bool> SendToClient = static (p, m) => _channel?.SendTo(p, m) == true;
    // kiln:ui.entitycheck (0.2.0-dev.32.17)
    internal static Func<bool> ServerHasCheckChannel = static () =>
        Network.Server is { State: NetPeerState.Ready } s && s.HasChannel(CheckChannelName);
    internal static Func<EntityScreenAsk, bool> SendCheckToServer = static m => _checkChannel?.SendToServer(m) == true;
    internal static Func<NetPeer, EntityScreenAnswer, bool> SendCheckToClient = static (p, m) =>
        _checkChannel?.SendTo(p, m) == true;

    /// <summary>Both sides at Kiln.Ui's start, before any hello (a hello lists the channels): the channel, and on a client
    /// kiln-core's link to the server.</summary>
    internal static void Start()
    {
        lock (Gate)
        {
            if (_started) return;
            _started = true;
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // the channel is Kiln's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            if (Network.Available)
            {
                _channel = Network.Channel(ChannelName, ChannelVersion, required: false)
                    .Register<EntityScreenAsk>(EntityScreenAsk.MessageId, EntityScreenAsk.Encode,
                        static (ref NetReader r) => EntityScreenAsk.Decode(ref r),
                        static (m, ctx) => OnServerAsk(ctx.Sender, ctx.Player, m), NetDirection.ToServer)
                    .Register<EntityScreenAnswer>(EntityScreenAnswer.MessageId, EntityScreenAnswer.Encode,
                        static (ref NetReader r) => EntityScreenAnswer.Decode(ref r),
                        static (m, _) => OnAnswer(m), NetDirection.ToClient);
                _checkChannel = Network.Channel(CheckChannelName, CheckChannelVersion, required: false)
                    .Register<EntityScreenAsk>(EntityScreenAsk.MessageId, EntityScreenAsk.Encode,
                        static (ref NetReader r) => EntityScreenAsk.Decode(ref r),
                        static (m, ctx) => OnServerCheckAsk(ctx.Sender, ctx.Player, m), NetDirection.ToServer)
                    .Register<EntityScreenAnswer>(EntityScreenAnswer.MessageId, EntityScreenAnswer.Encode,
                        static (ref NetReader r) => EntityScreenAnswer.Decode(ref r),
                        static (m, _) => OnAnswer(m), NetDirection.ToClient);
                Network.Disconnected += static peer =>
                {
                    lock (Gate)
                        foreach (var (k, w) in Waiting.ToArray())
                            if (w.Peer is not null && ReferenceEquals(w.Peer, peer)) Waiting.Remove(k);
                };
            }
            Link();
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or NotSupportedException)
        {
            UiEngine.Log(LogLevel.Warn, $"channel {ChannelName}: {e.Message}");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    /// <summary>On a client: kiln-core's v2 link (its questions come here on the UI tick).</summary>
    internal static bool Link()
    {
        var t = UiEntityScreens.T2;
        if (t == null) return false;
        lock (Gate)
        {
            if (_linked) return true;
            _linked = t->Link(&OnAsk, null) == UiEntityScreens.Ok;
            return _linked;
        }
    }

    // ---- client ----

    /// <summary>kiln-core's question about request <paramref name="id"/> (the game's main thread, after a UI frame):
    /// 1 asked, 0 no server to ask.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static uint OnAsk(ulong id, uint target, uint screen, void* user)
    {
        try
        {
            return Ask(id, target, screen) ? 1u : 0u;
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"Ui.OpenEntityScreen: asking the server failed: {e}");
            // A transport/check fault is not an absent channel: never turn it into an unchecked crafting open.
            Answer(id, WhyNotConfirmed, "asking the server failed; the screen was not opened");
            return 1;
        }
    }

    /// <summary>The question: a host checks in process with its own server world; a joined client sends it on
    /// kiln:ui.entitycheck when the server has it (every kind), else on kiln:ui.entityscreens for a chest, factory or altar
    /// (a server with neither, or only the older channel for another kind: no server to ask).</summary>
    internal static bool Ask(ulong id, uint target, uint screen)
    {
        if (IsHosting())
        {
            var player = LocalPlayer();
            Check(null, player, id, target, screen, wide: true);
            return true;  // answered by the check (or at once with its refusal)
        }
        // Connecting/rejected/closed is not a negotiated absence of the channel. In particular, a new server
        // must not be bypassed by opening before its welcome arrives.
        if (Network.Server is { State: not (NetPeerState.Ready or NetPeerState.Vanilla) })
        {
            Answer(id, WhyNotConfirmed, "the server connection is not ready for a screen check: try again after joining");
            return true;
        }
        var m = new EntityScreenAsk(id, target, screen);
        if (ServerHasCheckChannel())
        {
            if (!SendCheckToServer(m)) Answer(id, WhyNotConfirmed, "could not send the screen check to the server: try again");
            return true;  // the server can check it, even if this send failed
        }
        return screen >= StorageChest && screen <= FlameAltar && ServerHasChannel() && SendToServer(m);
    }

    /// <summary>The server's answer: handed to kiln-core, which opens on a yes.</summary>
    internal static void OnAnswer(EntityScreenAnswer m)
    {
        if (IsHosting()) return;  // a host answers its own questions in process
        Answer(m.Id, m.Why, m.Reason);
    }

    internal static Action<ulong, uint, string> Answer = static (id, why, reason) =>
    {
        var t = UiEntityScreens.T2;
        if (t == null) return;
        var bytes = Encoding.UTF8.GetBytes(reason + "\0");
        fixed (byte* p = bytes) t->Answer(id, why, p);
    };

    // ---- server (and a host's own questions) ----

    /// <summary>A question on kiln:ui.entityscreens (a chest, factory or altar; clients of 0.2.0-dev.32.3 to 32.16 too).</summary>
    internal static void OnServerAsk(NetPeer peer, EntityId player, EntityScreenAsk m) =>
        Check(peer, player, m.Id, m.Target, m.Screen, wide: false);

    /// <summary>A question on kiln:ui.entitycheck (every kind; 0.2.0-dev.32.17).</summary>
    internal static void OnServerCheckAsk(NetPeer peer, EntityId player, EntityScreenAsk m) =>
        Check(peer, player, m.Id, m.Target, m.Screen, wide: true);

    /// <summary>Runs kiln-core's check for <paramref name="player"/> and answers <paramref name="peer"/> (null: this host's
    /// own client, in process) on the server tick, on the channel it asked on (<paramref name="wide"/>:
    /// kiln:ui.entitycheck); a check that cannot start answers NOT_CONFIRMED at once, for every kind. Advertising a
    /// checking channel and then failing to check is not an older/vanilla server's absence of the channel.</summary>
    internal static void Check(NetPeer? peer, EntityId player, ulong id, uint target, uint screen, bool wide = false)
    {
        void Reply(uint why, string reason)
        {
            if (peer is null) Answer(id, why, reason);
            else if (wide) SendCheckToClient(peer, new EntityScreenAnswer(id, why, Clip(reason)));
            else SendToClient(peer, new EntityScreenAnswer(id, why, Clip(reason)));
        }
        var known = wide ? screen >= NpcCrafting && screen <= AltarItemPickup : screen >= StorageChest && screen <= FlameAltar;
        if (player.IsNone || target == 0 || !known)
        {
            Reply(WhyNotConfirmed, "the server could not tell the player or the entity");
            return;
        }
        var t = Checks;
        if (t == null)
        {
            Reply(WhyNotConfirmed, "this server's Kiln has no kiln.ui.entitycheck");
            return;
        }
        var key = Interlocked.Increment(ref _next);
        lock (Gate) Waiting[key] = (peer, id, wide);
        ulong cid = 0;
        int rc;
        try
        {
            rc = t->Check(UiValueBridge.OwnerOf(null), player.Value, target, screen, &OnChecked, (void*)key, &cid);
        }
        catch
        {
            lock (Gate) Waiting.Remove(key);
            throw;
        }
        if (rc == UiEntityScreens.Ok) return;
        lock (Gate) Waiting.Remove(key);
        Reply(WhyNotConfirmed, rc switch
        {
            UiEntityScreens.BufferTooSmall =>
                "the server is checking another entity screen for this player, or too many now: try again",
            UiEntityScreens.ErrUnavailable => "the server's check is not available: " + Status(t),
            _ => $"the server's check refused the question ({rc})",
        });
    }

    private static string Status(CheckTable* t)
    {
        CheckStatus s = default;
        s.Size = (uint)sizeof(CheckStatus);
        if (t->Status(&s) != UiEntityScreens.Ok) return "no status";
        var n = 0;
        while (n < UiEntityScreens.ReasonBytes && s.Reason[n] != 0) n++;
        return Encoding.UTF8.GetString(s.Reason, n);
    }

    /// <summary>kiln-core's decision (the server tick thread): the answer goes to the asker.</summary>
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnChecked(ulong cid, uint why, byte* reason, void* user)
    {
        try
        {
            Decided((long)user, why, reason == null ? "" : Marshal.PtrToStringUTF8((nint)reason) ?? "");
        }
        catch (Exception e)
        {
            UiEngine.Log(LogLevel.Error, $"Ui.OpenEntityScreen: the server's answer could not be sent: {e}");
        }
    }

    internal static void Decided(long key, uint why, string reason)
    {
        (NetPeer? Peer, ulong Id, bool Wide) w;
        lock (Gate)
        {
            if (!Waiting.Remove(key, out w)) return;  // the asker left
        }
        if (w.Peer is null) Answer(w.Id, why, reason);
        else if (w.Wide) SendCheckToClient(w.Peer, new EntityScreenAnswer(w.Id, why, Clip(reason)));
        else SendToClient(w.Peer, new EntityScreenAnswer(w.Id, why, Clip(reason)));
    }

    private static string Clip(string text)
    {
        if (Encoding.UTF8.GetByteCount(text) <= ReasonBytes) return text;
        Span<byte> bytes = stackalloc byte[ReasonBytes];
        Encoding.UTF8.GetEncoder().Convert(text, bytes, true, out var chars, out _, out _);
        return text[..chars];
    }

    /// <summary>Checks this process has waiting for kiln-core's decision (tests).</summary>
    internal static int WaitingCount { get { lock (Gate) return Waiting.Count; } }

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            Waiting.Clear();
            _linked = false;
        }
        Volatile.Write(ref _check, new Lazy<nint>(FindCheck));
        IsHosting = static () => Client.IsHosting && Client.HasLocalPlayer;
        LocalPlayer = static () => Client.LocalPlayer;
        ServerHasChannel = static () => Network.Server is { State: NetPeerState.Ready } s && s.HasChannel(ChannelName);
        SendToServer = static m => _channel?.SendToServer(m) == true;
        SendToClient = static (p, m) => _channel?.SendTo(p, m) == true;
        ServerHasCheckChannel = static () => Network.Server is { State: NetPeerState.Ready } s && s.HasChannel(CheckChannelName);
        SendCheckToServer = static m => _checkChannel?.SendToServer(m) == true;
        SendCheckToClient = static (p, m) => _checkChannel?.SendTo(p, m) == true;
        Answer = static (id, why, reason) =>
        {
            var t = UiEntityScreens.T2;
            if (t == null) return;
            var bytes = Encoding.UTF8.GetBytes(reason + "\0");
            fixed (byte* p = bytes) t->Answer(id, why, p);
        };
    }
}
