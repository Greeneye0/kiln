// SPDX-License-Identifier: MIT
using System.Numerics;

namespace Kiln;

// Server and host share the latest tick's choices. A joined client fills the same table from complete server
// messages. Previews are folded in only at the final client write, never in the look store or a network snapshot.
internal static partial class PlayerModels
{
    private sealed record Choice(ModContext Owner, PlayerAttachment? Part, Quaternion Turn);
    private readonly record struct Key(EntityId Player, uint Place, bool Local);
    private const string Channel = "kiln:player-models";
    private static readonly object Gate = new();
    private static readonly Dictionary<Key, List<Choice>> Choices = [];
    private static readonly HashSet<ModContext> Watched = [];
    private static readonly Dictionary<EntityId, PlayerModelRow[]> Latest = [];
    private static readonly Dictionary<EntityId, byte[]> Published = [];
    private static readonly Dictionary<EntityId, PlayerModelRow[]> Incoming = [];
    private static readonly Dictionary<(uint Item, bool Wing), Guid> Models = [];
    private static NetChannel? _channel;
    private static uint _session;
    private static readonly HashSet<EntityId> RetrySend = [];
    internal static Func<EntityId, PlayerAttachment, (ItemId Item, Guid Model)>? ResolveOverride;
    internal static Func<EntityId, Guid>? WingOverride;
    internal static Action<byte[]>? SendOverride;

    internal static string Label(ItemId item, string joint)
    {
        if (item.IsNone) return joint;
        try { if (Items.DisplayName(item) is { Length: > 0 } name) return name; }
        catch (Exception ex) when (Unavailable(ex)) { }
        return item.ToString();
    }

    private static bool Unavailable(Exception ex) =>
        ex is ArgumentException or InvalidOperationException or NotSupportedException or KeyNotFoundException or InvalidDataException;

    private static uint Place(string name) => !string.IsNullOrWhiteSpace(name) && BodyPlaceCatalog.FindPlace(name) is { } p
        ? BodyPlaceCatalog.NumberOf(p.Key) : 0;

    internal static bool Change(ModContext? mod, EntityId player, string place, PlayerAttachment? a, bool local)
    {
        var number = Place(place);
        if (mod == null || !player.IsPlayer || number == 0) return false;
        if (local && !AppearanceRuntime.IsClient) return false;
        if (!local) VisualsRuntime.RequireServerTick("PlayerAttachments");
        if (a != null && (string.IsNullOrEmpty(a.Joint) || BodyBoneNames.Of(a.Joint) is not { Count: 1 } ||
            (a.Slot is { } slot && (!Enum.IsDefined(slot) || !a.Item.IsNone)) ||
            !PlayerModelRow.Part(1, a, a.Item, null).Valid)) return false;
        var key = new Key(player, number, local);
        lock (Gate)
        {
            if (local && a != null && a.Item.IsNone &&
                !Current(player).Any(r => r.Place == key.Place && r.Source == PlayerModelRow.SourceOf(a))) return false;
            return Put(key, mod, a == null ? null : new(mod, a, default));
        }
    }

    internal static bool Turn(ModContext? mod, EntityId player, Quaternion? turn)
    {
        if (mod == null || !player.IsPlayer || (turn.HasValue && !PlayerModelRow.Unit(turn.Value))) return false;
        VisualsRuntime.RequireServerTick("GliderWing");
        lock (Gate) return Put(new(player, 0, false), mod, turn.HasValue ? new(mod, null, turn.Value) : null);
    }

    private static bool Put(Key key, ModContext mod, Choice? value)
    {
        if (value != null && !Watched.Contains(mod))
        {
            if (!mod.TryOnRetiring(() => Retire(mod))) return false;
            Watched.Add(mod);
        }
        if (!Choices.TryGetValue(key, out var stack))
        {
            if (value == null || (key.Place != 0 && Choices.Keys.Count(k => k.Player == key.Player &&
                k.Local == key.Local && k.Place != 0) >= 255)) return false;
            Choices[key] = stack = [];
        }
        var removed = stack.RemoveAll(row => row.Owner == mod);
        if (value != null) stack.Add(value);
        if (stack.Count == 0) Choices.Remove(key);
        if (key.Local) Dirty.Add(key.Player);
        return value != null || removed != 0;
    }

    private static void Retire(ModContext mod)
    {
        lock (Gate)
        {
            Watched.Remove(mod);
            foreach (var key in Choices.Keys.ToArray()) Put(key, mod, null);
        }
    }

    private static PlayerModelRow[] Current(EntityId player) => Latest.GetValueOrDefault(player) ?? [];

    internal static Quaternion? Wing(EntityId player)
    {
        lock (Gate)
            foreach (var r in Current(player))
                if (r.Place == 0) return r.Rotation;
        return null;
    }

    internal static PlayerAttachmentState? Read(EntityId player, string name, bool local)
    {
        var place = Place(name);
        if (place == 0) return null;
        lock (Gate)
        {
            var rows = local ? Visible.GetValueOrDefault(player) ?? [] : Current(player);
            foreach (var r in rows)
                if (r.Place == place) return new(r.Choice, new ItemId(r.Item), Model(r));
            return null;
        }
    }

    /// <summary>Follow the spawn's check of the current placed template, even for a glider whose wing a mod removed.</summary>
    internal static bool HasWing(ItemId item)
    {
        if (StandInItems.Has(item.Value)) return false;
        try
        {
            if (Content.GameDataAvailable)
                return Content.ItemData.Get(item.Value) is { } row && row.Get("equipment.placedEntity").Guid != Guid.Empty;
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return GliderSlots.IsGlider(item);
    }

    private static Guid Model(in PlayerModelRow r)
    {
        if (r.Item == 0 || StandInItems.Has(r.Item)) return default;
        var key = (r.Item, r.Place == 0);
        if (Models.TryGetValue(key, out var known)) return known;
        try
        {
            if (Content.ItemData.Get(r.Item) is not { } item) return default;
            Guid ReadField(string name)
            {
                try { return item.Get(name).Guid; }
                catch (Exception ex) when (Unavailable(ex)) { return default; }
            }
            var model = Guid.Empty;
            if (r.Place == 0) model = ReadField("equipment.placedEntity");
            else
            {
                var template = ReadField("equipment.visualEntity");
                try
                {
                    if (template != default && Content.Templates.Get(template.ToString("D")) is { } visual)
                        model = visual.Get("ModelResource.model").Guid;
                }
                catch (Exception ex) when (Unavailable(ex)) { }
                if (model == default) model = ReadField("equipment.equipmentEntityModelSetup.model");
                if (model == default) model = ReadField("iconModel");
            }
            if (model != default) Models[key] = model;
            return model;
        }
        catch (Exception ex) when (Unavailable(ex)) { return default; }
    }

    /// <summary>The template of a glider item's wing; empty when the item has none or can't be read. Since 1.0.</summary>
    internal static Guid WingOf(ItemId glider)
    {
        lock (Gate) return Model(new(0, glider.Value, 0, 0, 0, 0, Quaternion.Identity, default, 0, 0, 0, 0));
    }

    private static readonly Dictionary<Guid, ItemId> Gliders = [];
    private static int _glidersOf, _gliderStandIns;

    /// <summary>A glider item that opens this wing; None when no item does, or the items can't be listed here (a joined
    /// client). Since 1.0.</summary>
    internal static ItemId GliderOf(Guid wing)
    {
        if (wing == default) return default;
        try
        {
            var all = Items.All;
            lock (Gate)
            {
                var version = StandInItems.Version;
                if ((all.Count != _glidersOf || version != _gliderStandIns) && all.Count != 0 &&
                    GameTypes.Find("keen::EquipmentSlotType") is { } slots)
                {
                    _glidersOf = all.Count;
                    _gliderStandIns = version;
                    Gliders.Clear();
                    foreach (var (name, value) in slots.EnumValues)
                    {
                        if (name != "Glider") continue;
                        foreach (var item in all)
                            if (item.EquipSlot == (byte)value && WingOf(item.Id) is var its && its != default) Gliders.TryAdd(its, item.Id);
                    }
                }
                return Gliders.GetValueOrDefault(wing);
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { return default; }
    }

    private static PlayerModelRow Resolve(Key key, Choice choice)
    {
        if (choice.Part is not { } a)
        {
            ItemId glider = default;
            try
            {
                if (WingOverride != null)
                {
                    glider = new ItemId(1);
                    Models[(glider.Value, true)] = WingOverride(key.Player);
                }
                else glider = VisualsRuntime.ServerGlider(key.Player) ??
                    Items.Equipped(key.Player, EquipmentSlot.Glider).Item;
            }
            catch (Exception ex) when (Unavailable(ex)) { }
            return new(0, glider.Value, 0, 0, 0, 0, choice.Turn, default, 0, 0, 0, 0);
        }
        var item = a.Item;
        VisualColors? dyes = null;
        try
        {
            if (ResolveOverride != null)
            {
                var fake = ResolveOverride(key.Player, a);
                item = fake.Item;
                Models[(item.Value, false)] = fake.Model;
            }
            else if (item.IsNone)
            {
                var instance = a.Slot is { } slot ? Items.Equipped(key.Player, slot) : Items.Held(key.Player);
                if (!instance.IsNone)
                {
                    item = instance.Item;
                    dyes = Visuals.ItemColors(instance);
                }
            }
        }
        catch (Exception ex) when (Unavailable(ex)) { }
        return PlayerModelRow.Part(key.Place, a, item, dyes);
    }

    internal static void Open()
    {
        if (_channel != null) return;
        var channel = Network.Channel(Channel, "1", required: false, maxMessageBytes: VisualsWire.MaxMessageBytes);
        channel.OnRaw(static (ctx, id, body) =>
        {
            if (id == 1) Receive(ctx.Direction != NetDirection.ToServer && ctx.Sender.IsServer &&
                !VisualsRuntime.ModelHost.IsHosting, body);
        });
        channel.Ready += static peer =>
        {
            if (peer.IsServer) return;
            var host = VisualsRuntime.ModelHost;
            if (VisualsRuntime.IsLocalHostPeer(peer, host.IsHosting, host.LocalPlayer)) return;
            foreach (var frame in Snapshot()) Send(peer, frame);
        };
        _channel = channel;
    }

    internal static bool Receive(bool fromServer, ReadOnlySpan<byte> body)
    {
        if (!fromServer || !PlayerModelWire.Decode(body, out var player, out var rows) || !player.IsPlayer) return false;
        lock (Gate) Incoming[player] = rows;
        return true;
    }

    internal static byte[][] Snapshot() { lock (Gate) return [.. Published.Values]; }

    private static void Send(NetPeer peer, byte[] frame)
    {
        if (_channel == null || _channel.SendRaw(peer, 1, frame)) return;
        var id = new EntityId(System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(frame));
        lock (Gate) RetrySend.Add(id); // including a failed clear, which no longer appears in Published
    }

    private static void Replace(EntityId player, PlayerModelRow[] rows)
    {
        if (rows.Length == 0) Latest.Remove(player);
        else Latest[player] = rows;
        Dirty.Add(player);
    }

    internal static void Pump(uint session)
    {
        List<byte[]>? changed = null;
        lock (Gate)
        {
            if (_session != 0 && _session != session) StopServer();
            _session = session;
            if (session == 0 || (Choices.Count == 0 && Published.Count == 0 && RetrySend.Count == 0)) return;
            var players = Choices.Keys.Where(k => !k.Local).Select(k => k.Player).Union(Published.Keys).Union(RetrySend).ToArray();
            foreach (var player in players)
            {
                var rows = Choices.Where(p => p.Key.Player == player && !p.Key.Local)
                    .Select(p => Resolve(p.Key, p.Value[^1])).Where(r => !StandInItems.Has(r.Item)).ToArray();
                var retry = RetrySend.Remove(player);
                if (!rows.AsSpan().SequenceEqual(Current(player))) Replace(player, rows);
                else if (!retry) continue;
                var frame = PlayerModelWire.Encode(player, rows);
                if (rows.Length == 0) Published.Remove(player);
                else Published[player] = frame;
                (changed ??= []).Add(frame);
            }
        }
        if (changed == null) return;
        foreach (var frame in changed)
        {
            if (SendOverride != null) { SendOverride(frame); continue; }
            if (_channel == null) continue;
            var host = VisualsRuntime.ModelHost;
            foreach (var peer in Network.Peers)
                if (!peer.IsServer && peer.State == NetPeerState.Ready && peer.HasChannel(Channel) &&
                    !VisualsRuntime.IsLocalHostPeer(peer, host.IsHosting, host.LocalPlayer)) Send(peer, frame);
        }
    }

    internal static void Purge(EntityId player)
    {
        lock (Gate)
        {
            foreach (var key in Choices.Keys.Where(k => k.Player == player).ToArray())
            {
                Choices.Remove(key);
                if (key.Local) Dirty.Add(player);
            }
            Incoming.Remove(player);
            if (Latest.ContainsKey(player) && !Published.ContainsKey(player)) Replace(player, []);
        }
    }

    internal static void StopServer()
    {
        lock (Gate)
        {
            foreach (var key in Choices.Keys.Where(k => !k.Local).ToArray()) Choices.Remove(key);
            foreach (var player in Published.Keys) Replace(player, []);
            Published.Clear();
            RetrySend.Clear();
            Models.Clear();
            _session = 0;
        }
    }
}
