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

    [System.Runtime.CompilerServices.InlineArray((int)PlayerEquipSlot.ArmourFeet + 1)]
    private struct WornSlots { private uint _first; }

    private readonly record struct Sample(WornSlots Slots, PlayerGearSlots Shown, ulong ConfirmAt);
    private readonly Dictionary<EntityId, Sample> _equipment = [];
    private readonly Dictionary<EntityId, (uint Generation, ulong Joined)> _bodies = [];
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
                        if (e.State is PlayerStateId.Dead or PlayerStateId.Invisible)
                            Changed(e.Player.Entity, e.Entered);
                        else if (e.State is PlayerStateId.HideHelmet or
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

    private void Changed(EntityId who, bool hidden = false)
    {
        lock (WornVfx.Gate)
        {
            _equipment.Remove(who);
            if (hidden && _tick != null) WornVfx.Retire(who);
            _changed = true;
        }
    }

    // A player id can change hands between scans without an empty frame in between.
    internal void Observe(EntityId who, uint generation, ulong joined)
    {
        if (_bodies.TryGetValue(who, out var old) && old != (generation, joined))
        {
            _equipment.Remove(who);
            WornVfx.Retire(who);
        }
        _bodies[who] = (generation, joined);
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
            _bodies.Clear();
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

    // The client roster has at most 16 entries. Keep the local player first even if the roster is not ready.
    internal static ReadOnlySpan<EntityId> JoinedPlayers(EntityId local, IReadOnlyList<ClientPlayer> others, Span<EntityId> ids)
    {
        int count = 0;
        if (!local.IsNone) ids[count++] = local;
        for (var i = 0; i < others.Count; i++)
        {
            var player = others[i];
            if (player.IsLoaded && !player.Entity.IsNone && !ids[..count].Contains(player.Entity))
                ids[count++] = player.Entity;
        }
        return ids[..count];
    }

    public void Read(ulong owner, ulong step, Dictionary<(EntityId, CosmeticSlot), uint> visible)
    {
        if (!GameTypes.Available || !PlayerStates.Available || (_layout ??= Layout.Equipment()) is not { } layout) return;
        var session = Session;
        if (_session != session)
        {
            _session = session;
            _equipment.Clear();
            _bodies.Clear();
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
            var players = Players.InGameIdentities();
            for (var i = 0; i < players.Count; i++)
            {
                var player = players[i];
                if (player.InGame && (!player.IsInGameplayKnown || player.IsInGameplay)) Visit(player.Entity, player.JoinedStep);
            }
        }
        else
        {
            Client.TryGetOtherPlayers(out var others);
            foreach (var who in JoinedPlayers(local, others, stackalloc EntityId[others.Count + 1])) Visit(who);
        }
        foreach (var id in _bodies.Keys)
            if (!_seen.Contains(id))
            {
                _equipment.Remove(id);
                _bodies.Remove(id);
            }

        void Visit(EntityId who, ulong joined = 0)
        {
            if (who.IsNone || !_seen.Add(who)) return;
            var body = WorldConcurrent.OpenForService(owner, who, WorldKind.Client);
            if (!body.IsOk) { _equipment.Remove(who); return; }
            Observe(who, body.Value.Generation, joined);
            // Health is not part of a gear event. Only a guest looking at another body can lack its actor state.
            var watched = host || who == local;
            if (!(PlayerStates.CanShowWorn(who) ?? !watched)) { _equipment.Remove(who); return; }
            // PlayerStateWatch's first sample is silent, including after a gap in its roster.
            // Confirm after the roster (60 steps) and gear (4) have warmed up again.
            var cached = _equipment.TryGetValue(who, out var sample);
            WornSlots slots = default;
            var haveSlots = true;
            PlayerGearSlots shown;
            if (cached && step < sample.ConfirmAt)
            {
                slots = sample.Slots;
                shown = sample.Shown;
            }
            else
            {
                _equipment.Remove(who);
                var flags = PlayerStates.GearVisibilityOf(who);
                shown = flags?.Shown ?? (watched ? PlayerGearSlots.None : PlayerGearSlots.All);
                haveSlots = PlayerStates.TryGetWornItems(who, slots);
                if (watched && haveSlots && flags != null)
                    _equipment[who] = new(slots, shown, step + 64);
            }
            // Kiln draws a cloak beside the game's worn pieces: hiding those leaves it.
            if (Visuals.Effective(who, VisualSlot.Cloak) is { Hidden: false, Item: { IsNone: false } cloak }) visible[(who, CosmeticSlot.Cloak)] = cloak.Value;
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
                var vanity = slots[n];
                uint? armor = haveSlots ? slots[n + Flags.Length] : null;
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
