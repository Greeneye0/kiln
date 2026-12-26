// SPDX-License-Identifier: MIT
// What the whole-character overlay runtime needs from the process: the side and sessions, kiln.render's overlay calls,
// the client's own copy of a mod's files and the kiln:visuals_overlay channel. Tests replace it.
using System.Runtime.InteropServices;

namespace Kiln;

internal interface IOverlayHost
{
    bool IsClient { get; }
    bool IsHosting { get; }
    bool InGame { get; }
    /// <summary>The server's part works (a dedicated server needs no shader and no renderer).</summary>
    bool ServerAvailable { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    EntityId LocalPlayer { get; }
    bool WorldAvailable { get; }
    bool WorldExists(EntityId entity);
    /// <summary>The entity's incarnation in the server's world (kiln.world); 0 when it isn't there or this game can't say.</summary>
    uint Generation(EntityId entity) => 0;
    /// <summary>Milliseconds on GetTickCount64's clock, the one kiln.render fades on.</summary>
    long Now { get; }

    /// <summary>kiln.render's overlay_status; when it is off, why (<paramref name="reason"/>, a row reason).</summary>
    bool TryStatus(out bool available, out CapabilityReason reason, out string detail);
    ulong CreateOwner();
    int ImageCreate(ulong owner, ReadOnlySpan<byte> png, out ulong image);
    int Set(ulong owner, uint entity, ReadOnlySpan<VisualsOverlayNative.Layer> layers);
    int ImageDestroy(ulong owner, ulong image);
    int ClearOwner(ulong owner);

    /// <summary>This process's own copy of the mod with this id: its files, and a token that changes when they may
    /// have (a reload).</summary>
    bool TryModContent(string modId, out ModFiles? files, out object? token);

    int MaxWireMessageBytes { get; }
    bool HasReadyPeers { get; }
    void Send(object peer, ushort messageId, byte[] body);
    void Broadcast(ushort messageId, byte[] body);

    /// <summary>Runs work on another thread (a test: when it says).</summary>
    void Background(Action work);

    void Log(LogLevel level, string message);
}

internal sealed unsafe class LiveOverlayHost : IOverlayHost
{
    public static readonly LiveOverlayHost Instance = new();

    public bool IsClient => Client.Available && Client.IsClient;
    public bool IsHosting => Client.Available && Client.IsHosting;
    public bool InGame => Client.Available && Client.InGame;
    public bool ServerAvailable => VisualsNative.T != null || Network.Available;
    public uint ClientWorldSession => Client.Available ? Client.ClientWorldSession : 0u;
    public uint ServerWorldSession => !Client.Available ? 1u : Client.IsClient && !Client.IsHosting ? 0u : Client.ServerWorldSession;
    public EntityId LocalPlayer => VisualsRuntime.LocalPlayerOverride ?? (Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None);
    public bool WorldAvailable => World.Available;
    public bool WorldExists(EntityId entity) => World.Available && World.Exists(entity);
    public uint Generation(EntityId entity) =>
        LiveModelColorsHost.Instance.Look(entity, out var generation) == ModelColorsLook.Alive ? generation : 0;
    public long Now => Environment.TickCount64;

    public bool TryStatus(out bool available, out CapabilityReason reason, out string detail)
    {
        available = false;
        if (!VisualsOverlayNative.TryStatus(out var status))
        {
            reason = VisualsOverlayNative.Table == null ? CapabilityReason.ServiceOlder : CapabilityReason.Faulted;
            detail = VisualsOverlayNative.Table == null
                ? "kiln.render is missing or older than 1.0 (character overlays)"
                : "kiln.render overlay status could not be queried";
            return false;
        }
        available = status.Available != 0;
        reason = (CapabilityReason)status.Reason;
        detail = VisualsOverlayNative.DetailText(in status);
        return true;
    }

    public ulong CreateOwner() => Backend.Current.OwnerCreate("kiln.visuals.overlay");

    public int ImageCreate(ulong owner, ReadOnlySpan<byte> png, out ulong image)
    {
        image = 0;
        var tail = VisualsOverlayNative.Table;
        if (tail == null) return VisualsNative.ErrUnavailable;
        ulong made = 0;
        int rc;
        fixed (byte* p = png) rc = tail->ImageCreate(owner, p, (nuint)png.Length, &made);
        image = made;
        return rc;
    }

    public int ImageDestroy(ulong owner, ulong image)
    {
        var tail = VisualsOverlayNative.Table;
        return tail == null ? VisualsNative.ErrUnavailable : tail->ImageDestroy(owner, image);
    }

    public int Set(ulong owner, uint entity, ReadOnlySpan<VisualsOverlayNative.Layer> layers)
    {
        var tail = VisualsOverlayNative.Table;
        if (tail == null) return VisualsNative.ErrUnavailable;
        fixed (VisualsOverlayNative.Layer* p = layers) return tail->Set(owner, entity, p, (uint)layers.Length);
    }

    public int ClearOwner(ulong owner)
    {
        var tail = VisualsOverlayNative.Table;
        return tail == null ? VisualsNative.ErrUnavailable : tail->ClearOwner(owner);
    }

    public bool TryModContent(string modId, out ModFiles? files, out object? token)
    {
        files = null;
        token = null;
        if (Mods.Get(modId) is not { Directory.Length: > 0 } entry) return false;
        files = ModFiles.OfDirectory(entry.Directory);
        token = (object?)entry.Info ?? entry.Directory;
        return true;
    }

    public int MaxWireMessageBytes => VisualsOverlayRuntime.Channel?.MaxMessageBytes ?? VisualsWire.MaxMessageBytes;

    private static IEnumerable<NetPeer> ReadyPeers()
    {
        if (VisualsOverlayRuntime.Channel is null || !Network.Available) yield break;
        var hosting = Client.Available && Client.IsHosting;
        var local = Instance.LocalPlayer;
        foreach (var peer in Network.Peers)
        {
            if (peer.IsServer || peer.State != NetPeerState.Ready) continue;
            if (VisualsRuntime.IsLocalHostPeer(peer, hosting, local)) continue;
            if (peer.HasChannel(VisualsOverlayWire.ChannelName)) yield return peer;
        }
    }

    public bool HasReadyPeers => ReadyPeers().Any();

    public void Send(object peer, ushort messageId, byte[] body)
    {
        if (peer is NetPeer p && VisualsOverlayRuntime.Channel is { } channel) channel.SendRaw(p, messageId, body);
    }

    public void Broadcast(ushort messageId, byte[] body)
    {
        if (VisualsOverlayRuntime.Channel is not { } channel) return;
        foreach (var peer in ReadyPeers()) channel.SendRaw(peer, messageId, body);
    }

    public void Background(Action work) => ThreadPool.UnsafeQueueUserWorkItem(static state =>
    {
        var (host, run) = ((LiveOverlayHost, Action))state!;
        try { run(); }
        catch (Exception e) { host.Log(LogLevel.Error, $"overlay image: {e}"); }  // never out of a pool thread
    }, (this, work));

    public void Log(LogLevel level, string message) => Backend.Current.Log(0, level, "visuals: " + message);
}
