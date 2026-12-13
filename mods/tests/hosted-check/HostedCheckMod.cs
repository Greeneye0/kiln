// SPDX-License-Identifier: MIT
using System.Numerics;
using Kiln;

namespace HostedCheck;

public sealed class HostedCheckMod : Mod
{
    // Material_T1_Twigs in the stock catalog. OnLoad may be in the menu before Items.All is populated.
    private static readonly ItemId Twigs = new(1798662696);
    private ExtraEquipmentSlot? _slot;
    private CreatureVisualHandle? _look;
    private CreatureVisualAttachment? _visual;
    private Task<MoveResult>? _move;
    private EntityId _owner;
    private bool _returning, _watchVisual, _automatic = true;
    private int _ready, _requested, _age, _before;

    private void Check(string name, bool pass, string why = "") =>
        Log.Info($"hosted-check {(pass ? "PASS" : "FAIL")} {name}{(pass || why.Length == 0 ? "" : " " + why)}");

    public override void OnLoad()
    {
        try
        {
            _slot = Items.RegisterEquipmentSlot("twig", "Trail marker", Twigs, StorageFilter.Items(Twigs), "Hosted check");
            Check("slot registered", true);
        }
        catch (Exception ex) { Check("slot registered", false, ex.Message); }
        try
        {
            _look = Blocks.Define("marker", new CreatureVisualBlock
            {
                Model = "item:Material_T1_Twigs", Point = "Chest", Offset = new Vector3(0, 0.48f, 0), Scale = 2
            });
        }
        catch (Exception ex) { Check("visual definition", false, ex.Message); }

        Commands.Register("hostedcheck", c =>
        {
            if (!Game.IsHostPlayer(c.Source.Player)) { c.Reply("Run on the hosting player."); return; }
            Interlocked.Exchange(ref _requested, 1);
            c.Reply("Hosted check queued. See kiln.log.");
        });
        Events.On<ServerStoppingEvent>(_ =>
        {
            if (_move != null) Check("round trip", false, "world stopped during move");
            _move = null;
            _visual = null;
            _watchVisual = false;
            _automatic = true;
            _ready = 0;
            Interlocked.Exchange(ref _requested, 0);
            Log.Info("hosted-check RESET world stopped");
        });
        Context.Tick.Pre += Pre;
    }

    private void Pre(in TickInfo tick)
    {
        if (!Lifecycle.IsServerRunning || !Game.IsHost) return;
        if (_move == null && !_watchVisual && !_automatic && Volatile.Read(ref _requested) == 0) return;
        var player = Client.LocalPlayer;
        if (_move != null || _watchVisual)
        {
            if (player != _owner || !Game.IsHostPlayer(player) || ++_age > 600)
            {
                if (_move != null) Check("round trip", false, "owner changed or timeout");
                if (_watchVisual) Check("status Active", false, "owner changed or timeout");
                _move = null;
                _watchVisual = false;
                return;
            }
            if (_watchVisual && _visual is { Status: var status } && status != AttachmentStatus.Pending)
            {
                Check("status Active", status == AttachmentStatus.Active, status.ToString());
                _watchVisual = false;
            }
            if (_move is { IsCompleted: true })
            {
                try { FinishMove(_move.GetAwaiter().GetResult()); }
                catch (Exception ex) { _move = null; Check("round trip", false, ex.Message); }
            }
            return;
        }
        if (!Game.IsHostPlayer(player) || Players.PositionOf(player) is not { } here) return;
        if (Interlocked.Exchange(ref _requested, 0) == 0 && ++_ready < 150) return;
        _automatic = false;
        _owner = player;
        _age = 0;
        Log.Info($"hosted-check BEGIN step={tick.Step}");
        foreach (var key in new[] { "world.entity_incarnation", "attachments.visuals", "world.rider_realm",
            "world.rider_teleport", "world.rider_fall", "queries.collider_volume", "queries.collider_residency",
            "items.storage", "items.storage.persist", "saves.player_storage", "items.gear.perks", "taming.native_observe" })
            Check(key, Capabilities.Is(key), Capabilities.Why(key));
        try { Check("perk registry", Items.PerkWriteAvailable); }
        catch (Exception ex) { Check("perk registry", false, ex.Message); }
        try
        {
            var result = Queries.CheckBodyPlacement(new(here, 0.2, 0.2, 1.6) { RequiredCoverage = BodyPlacementCoverage.Sampled });
            Check("placement origins", result.Coverage.HasFlag(BodyPlacementCoverage.EntityOrigins) ||
                result.Reason == "EntityOriginInBody", result.Reason ?? result.Status.ToString());
        }
        catch (Exception ex) { Check("placement origins", false, ex.Message); }
        try { Attach(here); }
        catch (Exception ex) { Check("attach", false, ex.Message); }
        try { Equip(); }
        catch (Exception ex) { Check("round trip", false, ex.Message); }
    }

    private void Attach(WorldPosition here)
    {
        if (!CreatureVisuals.Available || _look == null)
        {
            Check("attach", false, Capabilities.Why("attachments.visuals"));
            return;
        }
        foreach (var id in Creatures.Near(here, 30).Take(24))
        {
            var body = EntityRef.Of(id);
            if (!CreatureVisuals.Points(body).Contains("Chest")) continue;
            if (Attachments.Capture(body) is not { } key) { Check("ledger capture", false); return; }
            Check("ledger capture", true);
            Log.Info($"hosted-check target world={key.World} entity={id} point=Chest");
            if (_visual is { Status: AttachmentStatus.Active or AttachmentStatus.Pending } && !_visual.Remove())
            {
                Check("attach", false, "previous marker still active");
                return;
            }
            _visual = _look.Attach(body);
            _watchVisual = _visual != null;
            Check("attach", _watchVisual, "request refused");
            return;
        }
        Check("attach", false, "no initialized Chest within 30 m");
    }

    private void Equip()
    {
        if (_slot == null || !_slot.Status(_owner).Restored || _slot.Equipped(_owner) != null)
        {
            Check("round trip", false, "need restored empty slot");
            return;
        }
        Check("local sheet", Items.LocalExtraEquipment.Any(s => s.FullId == _slot.FullId && s.Item.IsNone));
        var bag = Items.Read(_owner);
        var twig = bag?.Slots.FirstOrDefault(s => s.Item == Twigs && s.Category == InventoryCategory.Generic && !s.IsEquipped);
        if (twig == null) { Check("round trip", false, "put twigs in backpack"); return; }
        _before = bag!.Slots.Where(s => s.Item == Twigs).Sum(s => s.Count);
        _returning = false;
        _move = _slot.Equip(_owner, twig);
    }

    private void FinishMove(MoveResult result)
    {
        _move = null;
        var cell = _slot!.Equipped(_owner);
        if (!_returning)
        {
            var placed = result.Succeeded && result.Done == 1 && cell is { Count: 1 } && cell.Item == Twigs;
            Check("equip", placed, $"{result.Status} {result.Message}");
            if (!placed) { Check("round trip", false); return; }
            _returning = true;
            _move = _slot.Unequip(_owner);
            return;
        }
        Check("round trip", result.Succeeded && result.Done == 1 && cell == null &&
            Items.Read(_owner)?.Slots.Where(s => s.Item == Twigs).Sum(s => s.Count) == _before, $"{result.Status} {result.Message}");
    }
}
