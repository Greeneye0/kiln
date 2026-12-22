// SPDX-License-Identifier: MIT
// Kiln.ServerUi (mod API 0.2.30; docs/kiln/services/server-ui.md): windows a server mod offers its players, drawn by each
// player's Kiln in the Kiln menu's Server section. The server half (ServerUiHost) runs on a dedicated server and in a game
// that hosts; ServerUiChannel opens kiln:server-ui, keeps the server key and feeds the host from Kiln.Network.
namespace Kiln;

/// <summary>Server windows. Server side (dedicated server, or a game that hosts). Since mod API 0.2.30.</summary>
[ServerOnly]
public static class ServerUi
{
    internal const string Capability = "ui.server_windows", ClientCapability = "ui.server_windows.client";

    /// <summary>The server half runs here (capability <c>ui.server_windows</c>).</summary>
    [AnyThread] public static bool Available => ServerUiChannel.ServerAvailable;

    /// <summary>Offers a window. Disposing (or the mod's unload) withdraws it: open copies close with a notice.
    /// A late call (code of a mod that already unloaded) offers nothing and gets a handle that does nothing.</summary>
    /// <exception cref="ArgumentException">A bad id, a repeated id, a title out of range.</exception>
    [TickThreadOnly]
    public static IDisposable Register(ServerWindow window)
    {
        // A late call (code of a mod that already unloaded) offers nothing: nothing would withdraw the window, and the next
        // load's Register of its id would throw. The unloading instance's own call gets 0.2.0-dev.33.23's checks first.
        if (!ModContext.TryCallerOrRetired("ServerUi.Register", out var mod)) return NotOffered.Instance;
        Services.RequireTickThread("ServerUi.Register");
        ArgumentNullException.ThrowIfNull(window);
        if (!ServerUiWire.IsWindowId(window.Id)) throw new ArgumentException($"\"{window.Id}\" is not a window id: [a-z][a-z0-9-]{{0,63}}", nameof(window));
        if (window.Title is not { Length: >= 1 and <= ServerUiWire.MaxTitle }) throw new ArgumentException($"a window's title is 1 to {ServerUiWire.MaxTitle} characters", nameof(window));
        if (window.Visible is null || window.Page is null || window.Submit is null) throw new ArgumentException("a window has Visible, Page and Submit", nameof(window));
        if (window.RefreshEvery is { } every && (every < TimeSpan.FromSeconds(1) || every > TimeSpan.FromSeconds(60)))
            throw new ArgumentException("RefreshEvery is 1 to 60 seconds (or null)", nameof(window));
        ServerUiChannel.Start();  // in a mod's OnLoad, before the first service tick: open the channel now
        var host = ServerUiChannel.Host ?? throw new KilnUnavailableException(Capability, ServerUiChannel.WhyUnavailable);
        host.RequireFree(mod?.Info.Id ?? "kiln", window);
        if (ModContext.LateCall("ServerUi.Register", mod)) return NotOffered.Instance;
        var entry = host.Add(mod?.Info.Id ?? "kiln", mod, window);
        var handle = new Registration(host, entry);
        if (mod is null || mod.TryOnRetiring(handle.Dispose)) return handle;
        handle.Dispose();  // it went meanwhile
        return NotOffered.Instance;
    }

    /// <summary>Rebuilds the open pages of this mod's window, for one player or (null) all.</summary>
    [TickThreadOnly]
    public static void Refresh(string windowId, EntityId? player = null)
    {
        Services.RequireTickThread("ServerUi.Refresh");
        if (ServerUiChannel.Host is { } host && Own(host, windowId) is { } e) host.Refresh(e, player);
    }

    /// <summary>The player's game draws server windows: it has Kiln 0.2.0-dev.31.33 or later, the channel is up, and the
    /// player did not turn server windows off.</summary>
    [TickThreadOnly]
    public static bool CanShow(EntityId player)
    {
        Services.RequireTickThread("ServerUi.CanShow");
        return ServerUiChannel.Host is { } host && host.CanShow(player);
    }

    /// <summary>A toast on the player's game: "<paramref name="text"/> (Kiln menu > Server)". It never opens a window;
    /// at most one per window and player every 60 s.</summary>
    [TickThreadOnly]
    public static bool Hint(EntityId player, string windowId, string text)
    {
        Services.RequireTickThread("ServerUi.Hint");
        ArgumentNullException.ThrowIfNull(text);
        return ServerUiChannel.Host is { } host && Own(host, windowId) is { } e && host.Hint(e, player, text);
    }

    private static ServerUiHost.Entry? Own(ServerUiHost host, string windowId)
    {
        var mod = ModContext.CurrentMod?.Info.Id ?? "kiln";
        return host.Entries.FirstOrDefault(e => e.ModId == mod && e.Window.Id == windowId);
    }

    private sealed class NotOffered : IDisposable
    {
        internal static readonly NotOffered Instance = new();
        public void Dispose() { }
    }

    private sealed class Registration(ServerUiHost host, ServerUiHost.Entry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            if (entry.Mod is { } mod) mod.Retiring -= Dispose;
            ServerUiChannel.OnTick(() => host.Remove(entry));
        }
    }
}
