// SPDX-License-Identifier: MIT
// kiln:server-ui in the game (docs/kiln/services/server-ui.md): the channel on every side that has kiln.net, the server's
// key (kiln/data/kiln-network/server-ui-key, made at first use), the host fed from Kiln.Network's end-of-dispatch callback,
// the client fed from its handlers and Client.Tick, and the rows ui.server_windows / ui.server_windows.client /
// client.open_url. A game that hosts runs both halves: its own player is a connection like any other (machine slot 0), so
// it gets its own nonce and keys and the same checks.
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace Kiln;

/// <summary>Started by Kiln's service autostart (ServiceTick.AutoStart, after Kiln.Network), as kiln:ui-command is.</summary>
internal static class ServerUiStartup
{
    static ServerUiStartup() => ServerUiChannel.Start();
}

internal static class ServerUiChannel
{
    private static NetChannel? _channel;
    private static int _started;
    private static ServerUiHost? _host;
    private static string? _why = "kiln:server-ui has not started yet (it opens at Kiln.Blocks' start, the first service tick)";
    private static readonly List<(object, EntityId)> Live = new();
    private static readonly ConcurrentQueue<Action> TickWork = new();
    private static readonly object HostLock = new();

    /// <summary>The player of a connection: the one the game gave it. Lab test mods may stand a lab peer in for a player
    /// (a lab transport peer has none); nothing a client sends can.</summary>
    internal static Func<NetPeer, EntityId> PlayerOf = static p => p.Player;

    /// <summary>The viewer of a connection's player (the server's records). Lab test mods may stand a name and a Steam id in
    /// for a lab peer's synthetic player, as with <see cref="PlayerOf"/>; nothing a client sends can.</summary>
    internal static Func<object, EntityId, ServerUiViewer> ViewerOf = Viewer;

    /// <summary>The key file (tests point it elsewhere).</summary>
    internal static string KeyFile => KeyFileOverride ?? Path.Combine(KilnPaths.Root, "data", "kiln-network", "server-ui-key");
    internal static string? KeyFileOverride;

    /// <summary>The server half can run here: before the start, whether kiln.net is here; after, whether the channel opened
    /// and the server key could be read or made.</summary>
    internal static bool ServerAvailable
    {
        get
        {
            if (Volatile.Read(ref _started) == 0)
            {
                try { return Network.Available; }
                catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { return false; }
            }
            // no side effect: the key is made at the first window or connection, not by asking
            return _channel is not null && (Volatile.Read(ref _host) is not null || _why is null);
        }
    }
    internal static string WhyUnavailable => _why ?? "kiln:server-ui is not open";

    /// <summary>The server half, made with the server's key at first need (a joined game never needs one).</summary>
    internal static ServerUiHost? Host
    {
        get
        {
            if (Volatile.Read(ref _host) is { } h) return h;
            if (Volatile.Read(ref _started) == 0 || _channel is null) return null;
            lock (HostLock)
            {
                if (_host is not null) return _host;
                byte[]? key = null;
                try
                {
                    key = LoadOrCreateKey(KeyFile, out var made);
                    var host = new ServerUiHost(key)
                    {
                        Send = static (conn, msg) => conn is NetPeer p && _channel is { } ch && ch.SendTo(p, msg),
                        CurrentPlayer = static conn => conn is NetPeer { State: NetPeerState.Ready } p && p.HasChannel(ServerUiWire.ChannelName) ? PlayerOf(p) : EntityId.None,
                        ViewerOf = static (conn, player) => ViewerOf(conn, player),
                        Log = static (level, text) => BlocksBridge.Log(level, text),
                    };
                    BlocksBridge.Log(LogLevel.Info, made ? $"server-ui: a new server key was made ({KeyFile})" : "server-ui: the server key is loaded");
                    Volatile.Write(ref _host, host);
                    ServiceCaps.Report(ServerUi.Capability, CapabilityState.Available);
                    _why = null;
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    _why = $"the server key could not be read or written: {e.Message}";
                    BlocksBridge.Log(LogLevel.Warn, "server-ui: " + _why);
                    ServiceCaps.Report(ServerUi.Capability, CapabilityState.Unavailable, CapabilityReason.Faulted, _why);
                }
                finally
                {
                    if (key is not null) CryptographicOperations.ZeroMemory(key);
                }
                return _host;
            }
        }
    }

    /// <summary>Runs on the tick thread now, or at the next server dispatch when called from elsewhere.</summary>
    internal static void OnTick(Action work)
    {
        bool tick;
        try { tick = Backend.Current.IsTickThread; }
        catch (Exception) { tick = false; }
        if (tick) work();
        else TickWork.Enqueue(work);
    }

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) return;
        bool client;
        try { client = Client.Available && Client.IsClient; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { client = false; }
        if (!Network.Available)
        {
            _why = "kiln.net is not here: no server window reaches a player";
            ServiceCaps.Report(ServerUi.Capability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, _why);
            ServiceCaps.Report(ServerUi.ClientCapability, CapabilityState.Unavailable, CapabilityReason.ServiceMissing, _why);
            return;
        }
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own channel and handlers, not a mod's
        try
        {
            using var noModFlow = ModAttribution.WithoutModFlow();  // Kiln's own, never a mod's
            _channel = Network.Channel(ServerUiWire.ChannelName, ServerUiWire.ChannelVersion, required: false, maxMessageBytes: ServerUiWire.MaxChannelBytes);
            var c = ServerUiClient.Shared;
            Register<ServerUiWire.Hello>(ServerUiWire.HelloId, static (m, _) => ServerUiClient.Shared.OnHello(m), NetDirection.ToClient);
            Register<ServerUiWire.HelloAck>(ServerUiWire.HelloAckId, static (m, ctx) => Host?.OnHelloAck(ctx.Sender, m), NetDirection.ToServer);
            Register<ServerUiWire.List>(ServerUiWire.ListId, static (m, _) => ServerUiClient.Shared.OnList(m), NetDirection.ToClient);
            Register<ServerUiWire.Open>(ServerUiWire.OpenId, static (m, ctx) => Host?.OnOpen(ctx.Sender, m), NetDirection.ToServer);
            Register<ServerUiWire.Close>(ServerUiWire.CloseId, static (m, ctx) => Host?.OnClose(ctx.Sender, m), NetDirection.ToServer);
            Register<ServerUiWire.Page>(ServerUiWire.PageId, static (m, _) => ServerUiClient.Shared.OnPage(m), NetDirection.ToClient);
            Register<ServerUiWire.Submit>(ServerUiWire.SubmitId, static (m, ctx) => Host?.OnSubmit(ctx.Sender, m), NetDirection.ToServer);
            Register<ServerUiWire.Reply>(ServerUiWire.ReplyId, static (m, _) => ServerUiClient.Shared.OnReply(m), NetDirection.ToClient);
            Register<ServerUiWire.Hint>(ServerUiWire.HintId, static (m, _) => ServerUiClient.Shared.OnHint(m), NetDirection.ToClient);
            // since 0.2.0-dev.33.4 (kiln#284): an older server has no type under this id, and kiln.net drops it there unread
            Register<ServerUiWire.ListAck>(ServerUiWire.ListAckId, static (m, ctx) => Host?.OnListAck(ctx.Sender, m), NetDirection.ToServer);
            Register<ServerUiWire.ReplyAck>(ServerUiWire.ReplyAckId, static (m, ctx) => Host?.OnReplyAck(ctx.Sender, m), NetDirection.ToServer);
            NetEngine.AfterServerDispatch += OnServerDispatched;
            c.Send = static msg => _channel is { } ch && ch.SendToServer(msg);
            c.Log = static text => BlocksBridge.Log(LogLevel.Info, text);
            if (client)
            {
                c.OwnSteamId = static () =>
                {
                    try { return SteamMessages.Status is { Answered: true } s && (s.Flags & SteamMessagesFlags.HasIdentity) != 0 ? s.LocalSteamId : 0; }
                    catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException or TypeLoadException) { return 0; }
                };
                c.Allowed = ServerUiSettings.AllowedHere;
                c.Toast = static text => Hud.Toast(text, ToastKind.Info, 6);
                ServerUiView.Install();  // the Kiln menu's Server section
                Network.Disconnected += static _ => ServerUiClient.Shared.OnLinkLost();
                Client.Tick += static (in TickInfo _) => ServerUiClient.Shared.Pump();
            }
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or KilnUnavailableException or TypeInitializationException)
        {
            _channel = null;
            _why = $"{ServerUiWire.ChannelName} could not be opened: {e.Message}";
            BlocksBridge.Log(LogLevel.Warn, "server-ui: " + _why);
            ServiceCaps.Report(ServerUi.Capability, CapabilityState.Unavailable, CapabilityReason.Faulted, _why);
            return;
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
        _why = null;
        ServiceCaps.Report(ServerUi.Capability, CapabilityState.Pending, CapabilityReason.Session, "the server key is made or read at the first window or connection");
        ReportClientRows();
        BlocksBridge.Log(LogLevel.Info, $"server-ui: {ServerUiWire.ChannelName} v{ServerUiWire.ChannelVersion} open: server windows reach players with Kiln 0.2.0-dev.31.33 or later" +
                                        (client ? "; this game draws the windows of the server it joins or hosts (Kiln menu > Server)" : ""));
    }

    private static void Register<T>(ushort id, Action<T, NetContext> handler, NetDirection direction) where T : class =>
        _channel!.Register<T>(id, static (m, w) => w.Raw(ServerUiWire.Encode(m)), static (ref NetReader r) => ServerUiWire.Decode<T>(r.Rest()), handler, direction);

    /// <summary>The client rows: the renderer needs the overlay and masked text fields; the link dialog needs the overlay;
    /// the clipboard (Client.CopyToClipboard) only a game client.</summary>
    internal static void ReportClientRows()
    {
        bool client;
        try { client = Client.Available && Client.IsClient; }
        catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { client = false; }
        if (!client)
        {
            ServiceCaps.Report(ServerUi.ClientCapability, CapabilityState.Unavailable, CapabilityReason.WrongSide, "a dedicated server draws no windows: it offers them (ui.server_windows)");
            ServiceCaps.Report(Client.OpenUrlCapability, CapabilityState.Unavailable, CapabilityReason.WrongSide, "a dedicated server opens no browser");
            ServiceCaps.Report(Client.ClipboardCapability, CapabilityState.Unavailable, CapabilityReason.WrongSide, "a dedicated server has no player's clipboard");
            return;
        }
        bool overlay, masked;
        try
        {
            overlay = UiRuntime.Active;
            masked = overlay && UiDraw.PasswordFieldsSupported;
        }
        catch (Exception e) when (e is TypeLoadException or FileNotFoundException or InvalidOperationException) { overlay = masked = false; }
        ServiceCaps.Report(ServerUi.ClientCapability, masked ? CapabilityState.Available : CapabilityState.Unavailable,
            masked ? CapabilityReason.None : overlay ? CapabilityReason.ServiceOlder : CapabilityReason.ServiceMissing,
            masked ? null : overlay ? "kiln.ui.blocks has no masked text fields here (an older kiln-ui.dll): server windows are not drawn" : "no overlay on this game: server windows are not drawn");
        var prompt = overlay && UrlOpener.Prompt is not null;
        ServiceCaps.Report(Client.OpenUrlCapability, prompt ? CapabilityState.Available : CapabilityState.Unavailable,
            prompt ? CapabilityReason.None : CapabilityReason.ServiceMissing, prompt ? null : "no overlay on this game to ask the player");
        // Client.CopyToClipboard (0.2.0-dev.32.12): the system clipboard, no overlay needed
        var clipboard = Client.ClipboardAvailable;
        ServiceCaps.Report(Client.ClipboardCapability, clipboard ? CapabilityState.Available : CapabilityState.Unavailable,
            clipboard ? CapabilityReason.None : CapabilityReason.ServiceMissing, clipboard ? null : "no system clipboard Kiln can write here");
    }

    private static long _dispatchedAt;  // Environment.TickCount64 of the hosted world's last step here (0: none yet)

    /// <summary>How long without a step before the world this game hosts counts as paused (Kiln.Host's HostedPause has the same).</summary>
    internal const long PausedMs = 1_000;

    /// <summary>The world this game hosts stands still: the pause menu of a world hosted offline stops both worlds, so nothing
    /// is sent to or answered by a server window until it goes on. A no-step heuristic for the window's words only.</summary>
    internal static bool WorldPaused
    {
        get
        {
            bool hosting;
            try { hosting = Client.Available && Client.IsHosting; }
            catch (Exception e) when (e is InvalidOperationException or TypeLoadException or FileNotFoundException) { return false; }
            return PausedAt(hosting, Volatile.Read(ref _dispatchedAt), Environment.TickCount64, PreTiming.Holding() is not null);
        }
    }

    /// <summary><paramref name="held"/>: Kiln's or a mod's own part of a step runs long (that is no pause).</summary>
    internal static bool PausedAt(bool hosting, long lastStep, long now, bool held) =>
        hosting && lastStep != 0 && !held && now - lastStep >= PausedMs;

    // Kiln.Network's end of a server step's dispatch (tick thread): every message delivered so far is in; now the
    // associations, then the queued submits, refreshes and lists.
    private static void OnServerDispatched()
    {
        Volatile.Write(ref _dispatchedAt, Environment.TickCount64);
        while (TickWork.TryDequeue(out var work)) work();
        Live.Clear();
        foreach (var p in NetEngine.ServerPeers())
            if (p.State == NetPeerState.Ready && p.HasChannel(ServerUiWire.ChannelName)) Live.Add((p, PlayerOf(p)));
        if (Live.Count == 0 && Volatile.Read(ref _host) is null) return;  // no window offered and nobody to offer one to: no key
        if (Host is not { } host) return;
        host.Sync(Live);
        host.Drain();
    }

    /// <summary>The viewer of a connection's player, from the server's own records.</summary>
    private static ServerUiViewer Viewer(object conn, EntityId player)
    {
        var peer = conn as NetPeer;
        Player? p = null;
        try { p = Players.Find(player); }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { }
        var hosted = peer is not null && NetAdmission.IsLocalMachine(peer);
        return new ServerUiViewer(player, p?.Name is { Length: > 0 } n ? n : peer?.Name ?? "", p?.SteamId ?? 0, p?.AccountId is { } a and not 0 ? a : peer?.AccountId ?? 0, hosted);
    }

    /// <summary>The server key's file: 32 random bytes, written once, read after. A file of another size is replaced (clients
    /// take the key fresh at every connection). Owner-only from the moment it exists: file mode 0600 where .NET has Unix file
    /// modes; on Windows, and in a server under Wine, a protected ACL made with the file (<see cref="KeyFileAcl"/>). Where
    /// that ACL cannot be made the file has its folder's permissions and kiln.log says so once.</summary>
    internal static byte[] LoadOrCreateKey(string path, out bool made)
    {
        made = false;
        if (File.Exists(path))
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length == X25519.KeySize) return bytes;
            CryptographicOperations.ZeroMemory(bytes);
            BlocksBridge.Log(LogLevel.Warn, $"server-ui: {path} is not a 32-byte key: a new key replaces it");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var key = RandomNumberGenerator.GetBytes(X25519.KeySize);
        var tmp = path + ".tmp-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        try
        {
            using (var f = CreateKeyFile(tmp))
            {
                f.Write(key);
                f.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        made = true;
        return key;
    }

    /// <summary>Tests: stands in for the Windows ACL step on any OS (it may throw, as an ACL step that cannot be done would).</summary>
    internal static Func<string, FileStream>? RestrictForTests;
    internal static Action<string> Warn = static text => BlocksBridge.Log(LogLevel.Warn, text);
    private static int _aclWarned;

    private static FileStream CreateKeyFile(string tmp)
    {
        if (RestrictForTests is { } restrict)
        {
            try { return restrict(tmp); }
            catch (Exception e) when (e is not OutOfMemoryException) { NotRestricted(e, tmp); }
        }
        else if (OperatingSystem.IsWindows())
        {
            try { return KeyFileAcl.Create(tmp); }
            catch (Exception e) when (e is not OutOfMemoryException) { NotRestricted(e, tmp); }
        }
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        return new FileStream(tmp, options);
    }

    private static void NotRestricted(Exception e, string tmp)
    {
        try { File.Delete(tmp); }
        catch (Exception d) when (d is IOException or UnauthorizedAccessException) { }
        if (Interlocked.Exchange(ref _aclWarned, 1) == 0)
            Warn($"server-ui: the server key file could not be limited to this user ({e.GetType().Name}: {e.Message}): it has its folder's permissions (kiln/data/kiln-network)");
    }

    internal static void ResetForTests()
    {
        RestrictForTests = null;
        Volatile.Write(ref _aclWarned, 0);
        Volatile.Write(ref _host, null);
        KeyFileOverride = null;
    }
}

/// <summary>The server key file's ACL on Windows (and on Wine, which maps it onto the file's Unix mode: this user and its
/// group, never others): made together with the file, so the key is never readable by anyone else, not even for a
/// moment. Protected (nothing inherited from kiln/data), full control for the process's user, SYSTEM and Administrators.</summary>
[SupportedOSPlatform("windows")]
internal static class KeyFileAcl
{
    /// <summary>Who the ACL lets in.</summary>
    public static SecurityIdentifier[] Allowed(SecurityIdentifier user) =>
        [user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null)];

    // apart, so that a host without the ACL assemblies fails here (caught: the folder's permissions then), not in its caller
    [MethodImpl(MethodImplOptions.NoInlining)]
    public static FileStream Create(string path)
    {
        var user = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("the process has no user id");
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in Allowed(user)) security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, security);
    }
}
