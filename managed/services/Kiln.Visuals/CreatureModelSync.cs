// SPDX-License-Identifier: MIT
// since 0.2.0-dev.33.28: which model each changed creature is drawn with. The server (a dedicated server or a host) holds
// one row per changed creature, sent to Kiln clients over kiln:models; every game that draws hands its rows to native
// kiln.visuals (creature_model.cpp), which changes the body in the game's own drawing program once the new model is
// loaded. A host writes its native table at once, so nobody there sees the old look on a body made this step. What is
// drawn is read back from the game, and CreatureModelChangedEvent follows it. Players without Kiln see the own models.
// The work is ModelSync's, which placed pieces share (PropModels, since 1.0.0).
using System.Diagnostics;

namespace Kiln;

/// <summary>Native kiln.visuals' answer about one creature.</summary>
internal readonly record struct CreatureModelDrawn(CreatureModelState State, uint Reason, uint Revision, Guid Own, Guid Drawn);

/// <summary>The game and the network behind <see cref="ModelSync"/> (live: <see cref="ModelLiveHost"/>;
/// tests: a fake).</summary>
internal interface ICreatureModelHost
{
    /// <summary>Creature models can be changed (on a dedicated server: chosen for the players).</summary>
    bool Available { get; }
    /// <summary>This game holds the list and sends it: a dedicated server, or a host.</summary>
    bool IsServer { get; }
    /// <summary>This game draws: a host or a joined client.</summary>
    bool IsClient { get; }
    uint ClientWorldSession { get; }
    uint ServerWorldSession { get; }
    int MaxMessageBytes { get; }
    void Broadcast(ushort message, byte[] body);
    void Send(object peer, ushort message, byte[] body);
    bool TrySend(object peer, ushort message, byte[] body)
    {
        Send(peer, message, body);
        return true;
    }
    /// <summary>native creature_models: a KilnResult.</summary>
    int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags);
    /// <summary>native creature_model_state: a KilnResult.</summary>
    int NativeState(uint entity, out CreatureModelDrawn state);
    /// <summary>The model GUID of an item or prop reference; null when this game has none for it.</summary>
    Guid? ModelOf(GameModelRef model);
    /// <summary>The entity's template in the server's world (server) or the client's; null when it isn't there.</summary>
    Guid? Template(EntityId entity);
    /// <summary>Server: the entity's serial (<see cref="EntityRef.Serial"/>); 0 when it isn't there or this game can't say.</summary>
    ulong Serial(EntityId entity) => 0;
    /// <summary>The entity is in this game's client world (streamed in).</summary>
    bool InClientWorld(EntityId entity);
    /// <summary>native kiln.internal.creature_model: what met the creature and what stopped its change, in words; null when
    /// this game can't say.</summary>
    string? NativeWhy(uint entity);
    void Raise(CreatureModelChangedEvent ev);
    void Raise(PropModelChangedEvent ev) => Events.Post(ev);
    void Log(LogLevel level, string text);
    long NowMs { get; }
}

/// <summary>The creatures' <see cref="ModelSync"/>.</summary>
internal static class CreatureModelSync
{
    internal static readonly ModelSync Sync = new(new ModelSyncKind
    {
        Channel = CreatureModelWire.Channel,
        Owner = "kiln.visuals.models",
        Capability = CreatureModels.Capability,
        Log = "creature model",
        Thing = "creature",
        Things = "creatures",
        OrMore = " or a variant",
        MaxRows = CreatureModelWire.MaxRows,
        TemplateName = static t => TemplateNames?.Invoke(t),
        Changed = static (host, creature, before, now) => host.Raise(new CreatureModelChangedEvent(creature, before, now)),
    });

    /// <summary>A template's name, set by Kiln.Creatures (its catalog).</summary>
    internal static Func<Guid, string?>? TemplateNames { get; set; }

    /// <inheritdoc cref="ModelSync.ServerReset"/>
    internal static event Action? ServerReset { add => Sync.ServerReset += value; remove => Sync.ServerReset -= value; }

    /// <inheritdoc cref="ModelSync.Gone"/>
    internal static event Action<EntityId, Guid>? CreatureGone { add => Sync.Gone += value; remove => Sync.Gone -= value; }

    internal static ModelLiveHost Live => Sync.Live;
    internal static void Reset(ICreatureModelHost? host = null) => Sync.Reset(host);
    internal static bool Available => Sync.Available;
    internal static void Require() => Sync.Require();
    internal static Guid ModelOf(GameModelRef model) => Sync.ModelOf(model);
    internal static IReadOnlyDictionary<uint, CreatureModelRow> Held => Sync.Held;
    internal static ulong HeldSerial(EntityId creature) => Sync.HeldSerial(creature);
    internal static IReadOnlyDictionary<uint, CreatureModelRow> ClientRows => Sync.ClientRows;
    internal static string? Publish(EntityId creature, Guid template, Guid model, string? variant, ulong serial = 0) =>
        Sync.Publish(creature, template, model, variant, serial);
    internal static void ClearAll() => Sync.ClearAll();
    internal static void ServerStopping() => Sync.ServerStopping();
    internal static void SendSnapshot(object peer) => Sync.SendSnapshot(peer);
    internal static void ServerTick() => Sync.ServerTick();
    internal static bool OnFrame(bool fromServer, ushort message, ReadOnlySpan<byte> body) => Sync.OnFrame(fromServer, message, body);
    internal static void Disconnected() => Sync.Disconnected();
    internal static void ClientTick() => Sync.ClientTick();
    internal static void EnsureStarted() => Sync.EnsureStarted();

    internal static bool TryGet(EntityId creature, out CreatureModelInfo info)
    {
        info = default;
        if (!Sync.TryGet(creature, out var look)) return false;
        info = new CreatureModelInfo(creature, look.Template, look.TemplateName, GameModelRef.Model(look.Drawn),
            GameModelRef.Model(look.Own), look.Chosen is { } chosen ? GameModelRef.Model(chosen) : GameModelRef.None, look.State,
            look.Reason, look.Variant);
        return true;
    }
}

/// <summary>The game and the network themselves, for one kind of entity.</summary>
internal sealed unsafe class ModelLiveHost(ModelSync sync, ModelSyncKind kind) : ICreatureModelHost
{
    private const int Ok = VisualsNative.Ok;
    private ulong _owner;

    private ulong Owner => _owner != 0 ? _owner : _owner = Backend.Current.OwnerCreate(kind.Owner);

    internal static EntityId LocalPlayer => Client.Available && Client.HasLocalPlayer ? Client.LocalPlayer : EntityId.None;

    public bool Available
    {
        get
        {
            VisualsCaps.Rows.Ensure();
            return VisualsNative.TCreatures != null && Capabilities.Is(kind.Capability);
        }
    }

    public bool IsServer => !Client.Available || !Client.IsClient || Client.IsHosting;
    public bool IsClient => Client.Available && Client.IsClient;
    public uint ClientWorldSession => Client.Available && Client.InGame ? Client.ClientWorldSession : 0u;
    public uint ServerWorldSession => !Client.Available ? 1u : Client.IsClient && !Client.IsHosting ? 0u : Client.ServerWorldSession;
    public int MaxMessageBytes => sync.Channel is { } ch
        ? Math.Min(ch.MaxMessageBytes, CreatureModelWire.MaxMessageBytes) : CreatureModelWire.MaxMessageBytes;
    public long NowMs => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency;

    public void Broadcast(ushort message, byte[] body)
    {
        if (sync.Channel is not { } ch || !Network.Available) return;
        var hosting = Client.Available && Client.IsHosting;
        var local = hosting ? LocalPlayer : EntityId.None;
        foreach (var p in Network.Peers)
        {
            if (p.State != NetPeerState.Ready || p.IsServer || !p.HasChannel(kind.Channel)) continue;
            if (VisualsRuntime.IsLocalHostPeer(p, hosting, local)) continue;
            ch.SendRaw(p, message, body);
        }
    }

    public void Send(object peer, ushort message, byte[] body)
    {
        if (sync.Channel is { } ch && peer is NetPeer p) ch.SendRaw(p, message, body);
    }

    public bool TrySend(object peer, ushort message, byte[] body) =>
        sync.Channel is { } ch && peer is NetPeer p && ch.SendRaw(p, message, body);

    public int NativeModels(IReadOnlyList<CreatureModelRow> rows, uint flags)
    {
        var t = VisualsNative.TCreatures;
        if (t == null) return VisualsNative.ErrUnavailable;
        var native = new VisualsNative.CreatureModelRowData[rows.Count];
        for (var i = 0; i < rows.Count; i++)
            native[i] = new VisualsNative.CreatureModelRowData
            {
                Entity = rows[i].Entity,
                Template = VisualsNative.GuidBytes.Of(rows[i].Template),
                Model = VisualsNative.GuidBytes.Of(rows[i].Model),
            };
        fixed (VisualsNative.CreatureModelRowData* p = native)
            return t->CreatureModels(Owner, p, (uint)native.Length, (uint)sizeof(VisualsNative.CreatureModelRowData),
                flags | kind.NativeFlags);
    }

    public int NativeState(uint entity, out CreatureModelDrawn state)
    {
        state = default;
        var t = VisualsNative.TCreatures;
        if (t == null) return VisualsNative.ErrUnavailable;
        var data = new VisualsNative.CreatureModelStateData { Size = (uint)sizeof(VisualsNative.CreatureModelStateData) };
        var rc = t->CreatureModelState(entity, &data);
        if (rc == Ok)
            state = new CreatureModelDrawn((CreatureModelState)data.State, data.Reason, data.Revision, data.OwnModel.ToGuid(),
                data.DrawnModel.ToGuid());
        return rc;
    }

    public Guid? ModelOf(GameModelRef model)
    {
        var t = VisualsNative.TCreatures;
        if (t == null) return null;
        NativeStr key = default;
        byte* bytes = stackalloc byte[GameModelRef.MaxPropKeyBytes];
        if (model.PropKey is { } name)
            key = new NativeStr
            {
                Ptr = bytes,
                Len = (nuint)System.Text.Encoding.UTF8.GetBytes(name, new Span<byte>(bytes, GameModelRef.MaxPropKeyBytes)),
            };
        VisualsNative.GuidBytes guid = default;
        return t->ModelGuid(model.Kind == GameModelRefKind.Item ? model.ItemId.Value : 0u, key, (byte*)&guid) == Ok
            ? guid.ToGuid()
            : null;
    }

    public Guid? Template(EntityId entity) => Template(entity, IsServer ? WorldKind.Server : WorldKind.Client);

    public ulong Serial(EntityId entity)
    {
        try
        {
            return EntityRef.Of(entity) is { IsNone: false } r ? r.Serial : 0;
        }
        catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException)
        {
            return 0;  // off the tick, or no entity source: the template alone counts
        }
    }

    public bool InClientWorld(EntityId entity) => Template(entity, WorldKind.Client) is not null;

    private Guid? Template(EntityId entity, WorldKind world)
    {
        var open = WorldConcurrent.OpenForService(Owner, entity, world);
        if (!open.IsOk) return null;
        var template = WorldConcurrent.TemplateForService(Owner, open.Value);
        return template.IsOk ? template.Value : null;
    }

    public string? NativeWhy(uint entity) => CreatureModelNative.Why(entity);

    public void Raise(CreatureModelChangedEvent ev) => Events.Post(ev);

    public void Log(LogLevel level, string text) => Backend.Current.Log(0, level, text);
}
