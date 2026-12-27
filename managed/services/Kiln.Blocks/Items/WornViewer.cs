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

    internal static uint Visible(CosmeticSlot place, PlayerGearSlots shown, uint hidden, uint vanity, uint armor,
        uint visual, VisualOverride? changed)
    {
        if ((shown & Flags[(int)place]) == 0 || (hidden & (1u << Index(place))) != 0 || changed is { Hidden: true }) return 0;
        // A viewer without access to another player's inventories still has the replicated visual.
        var item = vanity != 0 ? vanity : armor != 0 ? armor : visual;
        if (changed is { Item: { } replacement } over && (item != 0 || (over.Flags & VisualOverrideFlags.ApplyWhenEmpty) != 0))
            return replacement.Value;
        return item;
    }

    private readonly Dictionary<EntityId, PlayerEquipment> _equipment = [];
    private readonly HashSet<EntityId> _seen = [];
    private readonly List<IDisposable> _subscriptions = [];
    private Layout? _layout;
    private byte[] _bytes = [];
    private uint _session;
    private bool _changed;
    private Action? _clear;
    private IDisposable? _tick;
    public bool IsClient => Client.IsClient;
    public uint Session => Client.InGame ? Client.ClientWorldSession : 0;

    public IDisposable Watch(Action<ulong> tick, Action clear)
    {
        _clear = clear;
        _tick = BlocksBridge.AddTick("kiln blocks worn effects", step =>
        {
            // Subscribe as the service, not the first mod to define an effect.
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
                        _changed = true;
                }));
                _subscriptions.Add(Events.On<ServerStoppingEvent>(_ => EndWorld()));
                if (Network.Available) Network.Disconnected += Disconnected;
                _changed = true;
            }
            // No event for a change of the visual mask, loading a remote body or an attachment ending.
            if (!_changed && step % 6 != 0) return;
            _changed = false;
            tick(step);
        });
        return this;
    }

    private void Changed(EntityId who)
    {
        _equipment.Remove(who);
        _changed = true;
    }

    private void Disconnected(NetPeer peer)
    {
        if (peer.IsServer) EndWorld();
    }

    private void EndWorld()
    {
        _clear?.Invoke();
        _equipment.Clear();
        _session = 0;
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

    public void Read(ulong owner, ulong step, Dictionary<(EntityId, CosmeticSlot), uint> visible)
    {
        if (_session != Session)
        {
            _session = Session;
            _equipment.Clear();
        }
        if (!GameTypes.Available || !PlayerStates.Available || (_layout ??= Layout.Equipment()) is not { } layout) return;
        if (_bytes.Length != layout.Size) _bytes = new byte[layout.Size];
        _seen.Clear();
        var local = Client.LocalPlayer;
        var host = Client.IsHosting;
        if (host && Players.Available)
        {
            foreach (var player in Players.All)
                if (!player.IsInGameplayKnown || player.IsInGameplay) Visit(player.Entity);
        }
        else
        {
            Visit(local);
            if (Client.TryGetOtherPlayers(out var others))
                foreach (var other in others)
                    if (other.IsLoaded) Visit(other.Entity);
        }
        if (_equipment.Count > _seen.Count || _equipment.Keys.Any(id => !_seen.Contains(id)))
            foreach (var id in _equipment.Keys.ToArray())
                if (!_seen.Contains(id)) _equipment.Remove(id);

        void Visit(EntityId who)
        {
            if (who.IsNone || !_seen.Add(who)) return;
            var body = WorldConcurrent.OpenForService(owner, who, WorldKind.Client);
            if (!body.IsOk) return;
            if (PlayerStates.Read(who) is not { } state || state.Check(PlayerStateId.Dead) != false ||
                state.Is(PlayerStateId.Invisible) || state.Health == 0) return;
            var shown = PlayerStates.GearVisibilityOf(who)?.Shown ?? PlayerGearSlots.All;
            if (shown == PlayerGearSlots.None) return;
            var read = WorldConcurrent.ReadBytesForService(owner, body.Value, "Equipment", _bytes);
            var hasVisuals = read.Status == ReadStatus.Ok && read.Written == layout.Size;
            if (!hasVisuals && host) hasVisuals = World.TryReadAt(who, "Equipment", 0, _bytes);
            uint mask = hasVisuals ? layout.Hidden(_bytes) : 0;
            // RenderEquipment.hideMask includes looks replaced on this client, including previews.
            if (GameTypes.Find("keen::ecs::RenderEquipment") is { } render && render.Field("hideMask") is { Type.Size: 4 } hide)
            {
                if (_render.Length != render.Size) _render = new byte[render.Size];
                var copy = WorldConcurrent.ReadBytesForService(owner, body.Value, "RenderEquipment", _render);
                if (copy.Status == ReadStatus.Ok && copy.Written == render.Size && hide.Offset >= 0 && hide.Offset <= render.Size - 4)
                    mask |= BinaryPrimitives.ReadUInt32LittleEndian(_render.AsSpan(hide.Offset));
                else if (!hasVisuals) return;
            }
            else if (!hasVisuals) return;
            // The equipment change watch covers a host's players and the local player on a joined
            // client. It has no roster of the others on that client, and no event for its initial sample.
            if (!_equipment.TryGetValue(who, out var slots))
            {
                slots = PlayerStates.EquipmentOf(who);
                if (slots != null && (host || who == local)) _equipment[who] = slots;
            }
            for (var n = 0; n < Flags.Length; n++)
            {
                var place = (CosmeticSlot)n;
                var item = Visible(place, shown, mask, slots?[(PlayerEquipSlot)n].Id ?? 0,
                    slots?[(PlayerEquipSlot)(n + Flags.Length)].Id ?? 0, hasVisuals ? layout.Visual(_bytes, place) : 0,
                    Visuals.Effective(who, (VisualSlot)n));
                if (item != 0) visible[(who, place)] = item;
            }
        }
    }

    private byte[] _render = [];

    public VfxHandle Play(Guid effect, EntityId wearer, Slot slot, Offset offset, VfxParams? parameters) =>
        VfxCore.PlayLocal(effect, VfxNative.On, default, null, 1, wearer, slot, offset, -1, parameters);

    public VfxEndReason End(VfxHandle handle) => Vfx.IsPlaying(handle) ? VfxEndReason.None :
        Vfx.Info(handle)?.Reason ?? VfxEndReason.Finished;

    public void Stop(VfxHandle handle) => Vfx.Stop(handle, immediate: true);
}
