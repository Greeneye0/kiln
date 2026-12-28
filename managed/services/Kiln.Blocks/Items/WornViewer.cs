// SPDX-License-Identifier: MIT
// The service tick runs on a host's server thread or a joined client's world thread. The drawing
// and equipment masks belong to this viewer. Never send Vfx.PlayOn from the host's server thread.
using System.Buffers.Binary;

namespace Kiln;

internal sealed class WornViewer : IWornViewer, IDisposable
{
    internal readonly record struct Layout(int Size, int Mask, int First, int Stride)
    {
        internal static Layout? Equipment()
        {
            if (GameTypes.Find("keen::ecs::Equipment") is not { } type ||
                type.Field("visualMask") is not { Type.Size: 4 } mask ||
                type.Field("equipmentVisuals") is not { } field ||
                field.Type.Resolved is not { ArrayLength: 24, Inner: { } visual } ||
                visual.Resolved.Field("itemInstance") is not { } instance ||
                instance.Type.Resolved.Field("itemId") is not { Type.Size: 4 } item) return null;
            return new(type.Size, mask.Offset, field.Offset + instance.Offset + item.Offset, visual.Size);
        }

        internal uint Hidden(ReadOnlySpan<byte> data) => Word(data, Mask);
        internal uint Visual(ReadOnlySpan<byte> data, CosmeticSlot place) => Word(data, First + Index(place) * Stride);
        private static uint Word(ReadOnlySpan<byte> data, int at) =>
            at >= 0 && at <= data.Length - 4 ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : 0;
    }

    // VisualEquippedItems has the fifteen body parts before the five worn places (docs/re/building.md, 3.2).
    private static int Index(CosmeticSlot place) => (int)BodyPart.ArmorHead + (int)place;
    private static readonly PlayerGearSlots[] Flags =
        [PlayerGearSlots.Helmet, PlayerGearSlots.UpperBody, PlayerGearSlots.Gloves, PlayerGearSlots.LowerBody, PlayerGearSlots.Feet];

    internal static uint Visible(CosmeticSlot place, PlayerGearSlots shown, uint hidden, uint vanity, uint? armor,
        uint visual, VisualOverride? changed)
    {
        if ((shown & Flags[(int)place]) == 0 || (hidden & (1u << Index(place))) != 0 || changed is { Hidden: true }) return 0;
        // A viewer without access to another player's inventories still has the replicated visual.
        // A known empty slot wins over a stale visual left from the last draw.
        var item = vanity != 0 ? vanity : armor ?? visual;
        if (changed is { Item: { } replacement } over && (item != 0 || (over.Flags & VisualOverrideFlags.ApplyWhenEmpty) != 0))
            return replacement.Value;
        return item;
    }

    private readonly record struct Sample(PlayerEquipment Slots, PlayerGearSlots Shown, ulong ConfirmAt);
    private readonly Dictionary<EntityId, Sample> _equipment = [];
    private readonly HashSet<EntityId> _seen = [];
    private readonly List<IDisposable> _subscriptions = [];
    private Layout? _layout;
    private (int Size, int Mask)? _renderLayout;
    private byte[] _bytes = [];
    private byte[] _render = [];
    private uint _session;
    private bool _changed;
    private Action? _clear;
    private IDisposable? _tick;
    private int _subscription;
    private ulong _nextCheck;
    public bool IsClient => Client.IsClient;
    public uint Session => Client.InGame ? Client.ClientWorldSession : 0;

    public IDisposable Watch(Action<ulong> tick, Action clear)
    {
        _clear = clear;
        var subscription = ++_subscription;
        _tick = BlocksBridge.AddTick("kiln blocks worn effects", OnStep);
        return this;

        void OnStep(ulong step)
        {
            lock (WornVfx.Gate)
            {
                if (_tick == null || subscription != _subscription) return;
                // These belong to the service, independent of the mod that registered first.
                if (_subscriptions.Count == 0)
                {
                    _subscriptions.Add(Events.On<PlayerEquipmentChangedEvent>(e =>
                    {
                        if (e.Slot <= PlayerEquipSlot.ArmourFeet) Changed(e.Player.Entity);
                    }));
                    _subscriptions.Add(Events.On<PlayerStateChangedEvent>(e =>
                    {
                        if (e.State is PlayerStateId.Dead or PlayerStateId.Invisible or PlayerStateId.HideHelmet or
                            PlayerStateId.HideUpperbodyArmour or PlayerStateId.HideGloves or PlayerStateId.HideLowerbodyArmour or PlayerStateId.HideFeetArmour)
                            Changed(e.Player.Entity);
                    }));
                    _subscriptions.Add(Events.On<ServerStoppingEvent>(_ => EndWorld()));
                    if (Network.Available) Network.Disconnected += Disconnected;
                    _changed = true;
                }
                // No event for a change of the visual mask, loading a remote body or an attachment ending.
                if (!_changed && step < _nextCheck && _nextCheck - step <= 6) return;
                _nextCheck = step + 6;
                _changed = false;
                tick(step);
            }
        }
    }

    private void Changed(EntityId who)
    {
        lock (WornVfx.Gate)
        {
            _equipment.Remove(who);
            _changed = true;
        }
    }

    private void Disconnected(NetPeer peer)
    {
        if (peer.IsServer) EndWorld();
    }

    private void EndWorld()
    {
        lock (WornVfx.Gate)
        {
            _clear?.Invoke();
            _equipment.Clear();
            _session = 0;
            _changed = true;
        }
    }

    public void Dispose()
    {
        _tick?.Dispose();
        _tick = null;
        foreach (var sub in _subscriptions) sub.Dispose();
        if (_subscriptions.Count != 0) Network.Disconnected -= Disconnected;
        _subscriptions.Clear();
        _clear = null;
        EndWorld();
    }

    // 33.x has no remote player list on a joined client. Only bodies in this client's world will open.
    internal static ReadOnlySpan<EntityId> JoinedPlayers(EntityId local, Span<EntityId> players)
    {
        var count = 0;
        if (!local.IsNone) players[count++] = local;
        for (var id = 1u; id <= 16; id++)
            if (id != local.Value) players[count++] = new EntityId(id);
        return players[..count];
    }

    public void Read(ulong owner, ulong step, Dictionary<(EntityId, CosmeticSlot), uint> visible)
    {
        if (!GameTypes.Available || !PlayerStates.Available || (_layout ??= Layout.Equipment()) is not { } layout) return;
        var session = Session;
        if (_session != session)
        {
            _session = session;
            _equipment.Clear();
            _renderLayout = GameTypes.Find("keen::ecs::RenderEquipment") is { } render &&
                render.Field("hideMask") is { Type.Size: 4 } hide && hide.Offset >= 0 && hide.Offset <= render.Size - 4
                    ? (render.Size, hide.Offset) : null;
            if (_renderLayout is { } rl) _render = new byte[rl.Size];
        }
        if (session == 0) return;
        if (_bytes.Length != layout.Size) _bytes = new byte[layout.Size];
        _seen.Clear();
        var local = Client.LocalPlayer;
        var host = Client.IsHosting;
        if (host && Players.Available)
        {
            foreach (var player in Players.All)
                if (player.InGame && (!player.IsInGameplayKnown || player.IsInGameplay)) Visit(player.Entity);
        }
        else
        {
            foreach (var who in JoinedPlayers(local, stackalloc EntityId[17])) Visit(who);
        }
        if (_equipment.Count > _seen.Count || _equipment.Keys.Any(id => !_seen.Contains(id)))
            foreach (var id in _equipment.Keys.ToArray())
                if (!_seen.Contains(id)) _equipment.Remove(id);

        void Visit(EntityId who)
        {
            if (who.IsNone || !_seen.Add(who)) return;
            var body = WorldConcurrent.OpenForService(owner, who, WorldKind.Client);
            if (!body.IsOk) { _equipment.Remove(who); return; }
            // PlayerStateWatch covers the host's roster and a guest's local player. Its first
            // sample is silent. Confirm once after its roster (60 steps) and gear (4) have warmed up.
            var watched = host || who == local;
            var cached = _equipment.TryGetValue(who, out var sample);
            PlayerEquipment? slots;
            PlayerGearSlots shown;
            if (cached && step < sample.ConfirmAt)
            {
                slots = sample.Slots;
                shown = sample.Shown;
            }
            else
            {
                _equipment.Remove(who);
                // A guest's game may not know another player's state. What it draws of them (the masks below) says what
                // shows then; only their own body, and a host's roster, waits until it can be read.
                var state = PlayerStates.Read(who);
                if (watched ? state?.Check(PlayerStateId.Dead) != false : state?.Check(PlayerStateId.Dead) == true) return;
                if (state != null && (state.Is(PlayerStateId.Invisible) || state.Health == 0)) return;
                var flags = PlayerStates.GearVisibilityOf(who);
                shown = flags?.Shown ?? (watched ? PlayerGearSlots.None : PlayerGearSlots.All);
                slots = PlayerStates.EquipmentOf(who);
                if (watched && slots != null && flags != null)
                    _equipment[who] = new(slots, shown, cached ? ulong.MaxValue : step + 64);
            }
            if (shown == PlayerGearSlots.None) return;
            var read = WorldConcurrent.ReadBytesForService(owner, body.Value, "Equipment", _bytes);
            var hasVisuals = read.Status == ReadStatus.Ok && read.Written == layout.Size;
            if (!hasVisuals && host && World.Available) hasVisuals = World.TryReadAt(who, "Equipment", 0, _bytes);
            uint mask = hasVisuals ? layout.Hidden(_bytes) : 0;
            // RenderEquipment.hideMask includes looks replaced on this client, including previews.
            if (_renderLayout is { } render)
            {
                var copy = WorldConcurrent.ReadBytesForService(owner, body.Value, "RenderEquipment", _render);
                if (copy.Status == ReadStatus.Ok && copy.Written == render.Size)
                    mask |= BinaryPrimitives.ReadUInt32LittleEndian(_render.AsSpan(render.Mask));
                else if (!hasVisuals) return;
            }
            else if (!hasVisuals) return;
            for (var n = 0; n < Flags.Length; n++)
            {
                var place = (CosmeticSlot)n;
                var vanity = slots?[(PlayerEquipSlot)n].Id ?? 0;
                var armor = slots?[(PlayerEquipSlot)(n + Flags.Length)].Id;
                // A remote inventory may be private even when its SlotSelection is replicated.
                if (!watched && armor == 0) armor = null;
                var item = Visible(place, shown, mask, vanity, armor, hasVisuals ? layout.Visual(_bytes, place) : 0,
                    Visuals.Effective(who, (VisualSlot)n));
                if (item != 0) visible[(who, place)] = item;
            }
        }
    }

    public VfxHandle Play(Guid effect, EntityId wearer, Slot slot, Offset offset, VfxParams? parameters) =>
        VfxCore.PlayLocal(effect, VfxNative.On, default, null, 1, wearer, slot, offset, -1, parameters);

    public VfxEndReason End(VfxHandle handle) => Vfx.IsPlaying(handle) ? VfxEndReason.None :
        Vfx.Info(handle)?.Reason ?? VfxEndReason.Finished;

    public void Stop(VfxHandle handle) => Vfx.Stop(handle, immediate: true);
}
