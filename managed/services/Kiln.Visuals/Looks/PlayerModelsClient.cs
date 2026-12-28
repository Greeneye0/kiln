// SPDX-License-Identifier: MIT
namespace Kiln;

internal static partial class PlayerModels
{
    private static readonly HashSet<EntityId> Dirty = [];
    private static readonly HashSet<EntityId> WatchHand = [];
    private static readonly Dictionary<EntityId, PlayerModelRow[]> Visible = [];
    private static readonly Dictionary<EntityId, PlayerModelRow> Wings = [];
    private static uint _client;
    private static int _catalog, _standIns;
    private static ulong _nativeOwner;
    private static bool _hiding, _turning, _retry;
    internal static Func<EntityId, bool>? InHandOverride;

    internal static void ForgetPreview(EntityId player)
    {
        lock (Gate)
            foreach (var key in Choices.Keys.Where(k => k.Local && k.Player == player).ToArray())
            {
                Choices.Remove(key);
                Dirty.Add(player);
            }
    }

    private static PlayerModelRow[] Local(EntityId player, out bool preview)
    {
        var rows = Current(player).ToDictionary(r => r.Place);
        preview = false;
        foreach (var (key, choices) in Choices)
        {
            if (!key.Local || key.Player != player || choices[^1].Part is not { } a) continue;
            preview = true;
            var row = PlayerModelRow.Part(key.Place, a, a.Item, null);
            if (a.Item.IsNone)
            {
                if (!rows.TryGetValue(key.Place, out var original) || original.Source != row.Source) continue;
                row = row with { Item = original.Item, Colours = original.Colours, Main = original.Main,
                    Second = original.Second, Third = original.Third };
            }
            rows[key.Place] = row;
        }
        if (rows.Remove(0, out var wing) && Model(wing) != default) Wings[player] = wing;
        else Wings.Remove(player);
        bool hide = false;
        if (rows.Values.Any(r => (r.Flags & 1) != 0))
        {
            WatchHand.Add(player);
            hide = InHandOverride?.Invoke(player) ?? Client.GetRangedWeapon(player).InHand;
        }
        else WatchHand.Remove(player);
        return [.. rows.Values.Where(r => (!hide || (r.Flags & 1) == 0) && Model(r) != default &&
            BodyPlaceCatalog.PlaceByNumber(r.Place) != null).OrderBy(r => r.Place).Take(255)];
    }

    private static PlacedRow Draw(PlayerModelRow r) =>
        new(r.Place, r.Item, r.Colours, r.Main, r.Second, r.Third)
        {
            Rigid = new(Model(r), r.Joint, r.Offset, r.Rotation, r.Scale),
        };

    internal static void ClientPump()
    {
        List<(uint Player, PlacedRow[] Parts, bool Preview)>? updates = null;
        lock (Gate)
        {
            var version = StandInItems.Version;
            var changed = version != _standIns;
            if (Incoming.Count == 0 && Latest.Count == 0 && Visible.Count == 0 && Dirty.Count == 0 &&
                WatchHand.Count == 0 && Wings.Count == 0 && !_retry && (!changed || Choices.Count == 0)) return;
            var session = VisualsRuntime.ModelHost.ClientWorldSession;
            if (session == 0) return; // a loading screen is not a disconnect
            if (_client != 0 && session != _client) Disconnect();
            _client = session;
            if (BodyPlaceCatalog.Version != _catalog)
            {
                _catalog = BodyPlaceCatalog.Version;
                Dirty.UnionWith(Latest.Keys);
                Dirty.UnionWith(Visible.Keys);
            }
            foreach (var (player, rows) in Incoming) Replace(player, rows);
            Incoming.Clear();
            if (Dirty.Count == 0 && WatchHand.Count == 0 && !_retry && !changed) return;
            var scan = Dirty.Union(WatchHand);
            if (changed)
            {
                _standIns = version;
                // Keep the received rows. A real definition can arrive without another frame from the server.
                scan = scan.Union(Latest.Keys).Union(Visible.Keys).Union(Choices.Keys.Where(k => k.Local).Select(k => k.Player));
            }
            var nativeChanged = false;
            foreach (var player in scan.ToArray())
            {
                var hadWing = Wings.TryGetValue(player, out var oldWing);
                var next = Local(player, out var preview);
                nativeChanged |= hadWing != Wings.TryGetValue(player, out var wing) || oldWing != wing;
                if (next.Length == 0 && !Visible.ContainsKey(player) && !preview &&
                    (hadWing || Wings.ContainsKey(player)) && !Current(player).Any(r => r.Place != 0)) continue;
                if (!Dirty.Contains(player) && next.AsSpan().SequenceEqual(Visible.GetValueOrDefault(player) ?? [])) continue;
                if (next.Length == 0) Visible.Remove(player);
                else Visible[player] = next;
                (updates ??= []).Add((player.Value, next.Select(Draw).ToArray(), preview));
            }
            Dirty.Clear();
            if (updates != null || nativeChanged || _retry) ApplyNative(session);
        }
        if (updates != null)
            foreach (var (player, parts, preview) in updates)
                BodyPlacesClient.Attach(player, parts, preview);
    }

    private static unsafe void ApplyNative(uint session)
    {
        _retry = false;
        var masks = new List<VisualsNative.AttachmentHide>();
        foreach (var (player, rows) in Visible)
            foreach (var row in rows)
            {
                if ((row.Flags & 2) == 0) continue;
                var mask = new VisualsNative.AttachmentHide { RemainingMs = uint.MaxValue };
                mask.Attachment.Size = (uint)sizeof(VisualsNative.AttachmentData);
                mask.Attachment.Parent = player.Value;
                mask.Attachment.Flags = 8;
                Model(row).TryWriteBytes(new Span<byte>(mask.Attachment.ModelGuid, 16));
                masks.Add(mask);
            }
        if (!_turning && !_hiding && masks.Count == 0 && Wings.Count == 0) return;
        if (_nativeOwner == 0) _nativeOwner = VisualsRuntime.ModelHost.CreateSyncOwner();
        if (_nativeOwner == 0) { _retry = true; return; }
        var visibility = VisualsNative.TVisibility;
        if (visibility != null && (_hiding || masks.Count != 0))
        {
            fixed (VisualsNative.AttachmentHide* p = masks.ToArray())
                if (visibility->HideAttachments(_nativeOwner, session, p, (uint)masks.Count) == 0) _hiding = masks.Count != 0;
                else _retry = true;
        }
        var t = VisualsNative.T;
        if (t == null || t->Header.Size < sizeof(VisualsNative.TableWings) ||
            ((VisualsNative.TableWings*)t)->Wings == null || (!_turning && Wings.Count == 0)) return;
        var wings = Wings.Select(kv => new VisualsNative.WingData { Player = kv.Key.Value,
            Template = VisualsNative.GuidBytes.Of(Model(kv.Value)), Rotation = kv.Value.Rotation }).ToArray();
        fixed (VisualsNative.WingData* p = wings)
            if (((VisualsNative.TableWings*)t)->Wings(_nativeOwner, p, (uint)wings.Length) == 0) _turning = wings.Length != 0;
            else _retry = true;
    }

    internal static void Disconnect()
    {
        lock (Gate)
        {
            foreach (var key in Choices.Keys.Where(k => k.Local).ToArray()) Choices.Remove(key);
            foreach (var player in Visible.Keys) Dirty.Add(player);
            Dirty.UnionWith(Published.Keys);
            foreach (var player in Latest.Keys.Where(p => !Published.ContainsKey(p)).ToArray()) Latest.Remove(player);
            Incoming.Clear();
            WatchHand.Clear();
            Visible.Clear();
            Wings.Clear();
            Models.Clear();
            _client = 0;
            ApplyNative(0);
        }
    }

    internal static void Reset()
    {
        lock (Gate)
        {
            StopServer();
            Disconnect();
            Watched.Clear();
            Dirty.Clear();
            ResolveOverride = null;
            WingOverride = null;
            SendOverride = null;
            InHandOverride = null;
            _channel = null;
            _nativeOwner = 0;
        }
    }
}
