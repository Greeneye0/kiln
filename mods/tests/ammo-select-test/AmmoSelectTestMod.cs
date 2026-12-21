// SPDX-License-Identifier: MIT
using System.Diagnostics;
using Kiln;

namespace AmmoSelectTest;

/// <summary>
/// The server's side of an ammunition choice (Kiln.Items <see cref="PlayerSelectingAmmoEvent"/>, since 0.2.0-dev.33.23),
/// in a lab with no game client: a lab bot (kiln.labbot, a real player record and connection that joined through the game's
/// login) gets two kinds of arrows and says it is ready for gameplay, and the lab writes the game's own input into its
/// PlayerInput as a client's would arrive (decisions-api-test's way):
/// <c>PlayerInput.fromClient.inventoryStockCycleAction</c> {versionData u32, selectedItemId u32}, every offset from the
/// game's reflection. docs/re/game-input.md "The server's side of a choice" says what the game does with it.
/// <para>Why a bot that is ready: the game's consumer of this action runs in the program
/// <c>player_control_action_sequence</c> only for an actor whose state has <c>IsReadyForGameplay</c>, and the game sets
/// that only when the player's client says it is ready (<c>PlayerInput.fromClientIsReadyForGameplay</c>) and the terrain at
/// the character is loaded. A spawned 1_Player has no client, so the game never ran its choices (the 33.23 end-phase lab
/// on 7011a758c7: posted, never equipped, never consumed). <c>LabBots.SetReady</c> says it for the bot, as a client does.</para>
/// <list type="bullet">
/// <item>The ready gate (an INFO line, not a check): before the bot says it is ready, a choice is not run; once it is, the
/// game runs it.</item>
/// <item>AMMO-ALLOW: the event is posted once with the player, Kind Arrow, the item, the arrow before it and CanCancel,
/// and the game equips the arrow.</item>
/// <item>AMMO-CANCEL: a handler cancels; the event is posted, the arrow slot keeps the old one, and the version is
/// consumed (the game does not run it later).</item>
/// <item>AMMO-NOT-CARRIED (review of 33.23): a choice of a third arrow the player does not carry is posted with
/// Carried 0, and the game does not equip it (static reading: it clears the slot; the line logs what the slot holds).</item>
/// <item>AMMO-NONE: with no listener the game equips at once and nothing is posted.</item>
/// </list>
/// PASS and FAIL lines in kiln.log, then <c>ammo-select-test done: N PASS, M FAIL</c> (13 checks).
/// </summary>
public sealed class AmmoSelectTestMod : Mod
{
    private int _passes, _failures;
    private nuint _world;

    private void Check(bool ok, string message)
    {
        if (ok) _passes++;
        else _failures++;
        Log.Info($"ammo-select-test: {(ok ? "PASS" : "FAIL")} {message}");
    }

    public override void OnLoad() => _ = Run();

    private async Task Wait(int steps)
    {
        for (var i = 0; i < steps; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run()
    {
        try
        {
            for (var n = 0; n < 3000 && !Spawn.WorldRunning; n++) await Context.Scheduler.NextTick();
            await Wait(120);
            await Suite();
        }
        catch (Exception e)
        {
            Check(false, $"the suite threw: {e}");
        }
        Log.Info($"ammo-select-test done: {_passes} PASS, {_failures} FAIL");
    }

    // ------------------------------------------------------------------------------------------------- layout ----

    private static int Offset(string type, string field) => GameTypes.Find(type)?.Field(field) is { } f ? f.Offset : -1;

    private static unsafe nuint ComponentOf(nuint world, string comp, EntityId e)
    {
        ulong* r = stackalloc ulong[6];
        for (var i = 0; i < 6; i++) r[i] = 0;
        ((delegate* unmanaged<ulong*, nuint, uint, uint, ulong*>)Symbols.Get("GetComponent"))(r, world, World.ComponentHash(comp), e.Value);
        return (nuint)r[0];
    }

    private int _action = -1, _version = -1, _item = -1, _consumed = -1;

    /// <summary>Writes one stock-cycle choice of <paramref name="item"/> into the player's input: the item, then the next
    /// version. Returns the version written (0: no input component).</summary>
    private unsafe uint Choose(EntityId player, ItemId item)
    {
        var pi = ComponentOf(_world, "PlayerInput", player);
        if (pi == 0) return 0;
        var v = *(uint*)(pi + (nuint)(_action + _version)) + 1;
        *(uint*)(pi + (nuint)(_action + _item)) = item.Value;
        *(uint*)(pi + (nuint)(_action + _version)) = v;
        return v;
    }

    /// <summary>The version the game last consumed (ServerConsumedPlayerInput.consumedInventoryStockCycleAction).</summary>
    private uint Consumed(EntityId player) =>
        World.ReadBytes(player, "ServerConsumedPlayerInput") is { } b && b.Length >= _consumed + 4 ? BitConverter.ToUInt32(b, _consumed) : 0;

    private static uint Arrow(EntityId player) => PlayerStates.EquipmentOf(player)?[PlayerEquipSlot.Arrow].Id ?? 0;

    // ------------------------------------------------------------------------------------------------- suite ----

    private async Task Suite()
    {
        // the event's row (Kiln.Items AmmoSelectGuard.Row); a subscription says why when the event cannot be produced
        Check(Capabilities.Is("players.reflection"), $"players.reflection is on ({Capabilities.Why("players.reflection")})");
        if (!Capabilities.Is("players.reflection")) return;

        var from = Offset("keen::ecs::PlayerInput", "fromClient");
        var action = Offset("keen::ecs::ClientPlayerInputData", "inventoryStockCycleAction");
        _version = Offset("keen::ecs::InventoryStockCycleAction", "versionData");
        _item = Offset("keen::ecs::InventoryStockCycleAction", "selectedItemId");
        _consumed = Offset("keen::ecs::ServerConsumedPlayerInput", "consumedInventoryStockCycleAction");
        _action = from < 0 || action < 0 ? -1 : from + action;
        Check(_action >= 0 && _version >= 0 && _item >= 0 && _consumed >= 0,
            $"the reflection names the stock cycle: action +0x{_action:x}, version +0x{_version:x}, item +0x{_item:x}, consumed +0x{_consumed:x}");
        if (_action < 0 || _version < 0 || _item < 0 || _consumed < 0) return;

        var hook = Hooks.Detour("GetComponent", c => { if (_world == 0) _world = (nuint)c[1]; return c.CallOriginal(); });
        for (var n = 0; n < 200 && _world == 0; n++) await Wait(1);
        hook.Remove();
        Check(_world != 0, "a world pointer for the input writes");
        if (_world == 0) return;

        // three kinds of a player's arrows (not an enemy projectile's ammunition): the game puts them in the arrow slot.
        // The player gets the first two; the third is one it does not carry (AMMO-NOT-CARRIED).
        var arrows = Items.All
            .Where(i => i.Category == ItemCategory.Ammunition && !i.Name.Contains("Enemy", StringComparison.OrdinalIgnoreCase) &&
                        new PlayerItem(i.Id.Value).SlotType == "Arrow")
            .OrderBy(i => i.Name.Length).ThenBy(i => i.Name, StringComparer.Ordinal).Take(3).ToList();
        Check(arrows.Count == 3, $"three kinds of arrows: {string.Join(", ", arrows.Select(a => a.Name))}");
        if (arrows.Count < 3) return;
        ItemId a = arrows[0].Id, b = arrows[1].Id, c = arrows[2].Id;

        var bot = 0;
        var seen = new List<PlayerSelectingAmmoEvent>();
        var cancel = false;
        IDisposable? sub = null;
        try
        {
            // the player: a lab bot, joined through the game's login (a player record and its connection)
            LabBotInfo? info = null;
            var sw = Stopwatch.StartNew();
            for (var attempt = 0; attempt < 3 && info is not { InGame: true }; attempt++)
            {
                if (bot != 0) try { LabBots.Leave(bot, drop: true); } catch (ArgumentException) { }
                bot = LabBots.Join(attempt == 0 ? "Ammo Alder" : $"Ammo Alder {attempt}");
                var start = sw.Elapsed.TotalSeconds;
                while (sw.Elapsed.TotalSeconds - start < 120 && (info = LabBots.Info(bot)) is not ({ InGame: true } or { Ended: true })) await Wait(10);
                Log.Info($"ammo-select-test: join {attempt}: {info}");
            }
            Check(info is { InGame: true }, $"a lab bot is in game: {info}");
            if (info is not { InGame: true }) return;
            var p = info.Entity;
            for (var n = 0; n < 200 && Items.Read(p) is not { Initialized: true }; n++) await Wait(1);
            await Items.Give(p, a, 20);
            await Items.Give(p, b, 20);
            await Wait(12);
            Log.Info($"ammo-select-test: arrows {arrows[0].Name} 0x{a.Value:x8}, {arrows[1].Name} 0x{b.Value:x8}, not carried " +
                     $"{arrows[2].Name} 0x{c.Value:x8}; slot 0x{Arrow(p):x8}");

            // The ready gate (INFO, not a check): the game's consumer runs only for an actor ready for gameplay, which the
            // bot is not until its client says so. A choice of b made before stays pending; once ready, the game runs it.
            var early = Choose(p, b);
            await Wait(6);
            var beforeReady = $"ready {PlayerStates.Is(p, PlayerStateId.IsReadyForGameplay)}, consumed {Consumed(p)} of v{early}, slot 0x{Arrow(p):x8}";
            LabBots.SetReady(bot);
            var readyAt = sw.Elapsed.TotalSeconds;
            while (sw.Elapsed.TotalSeconds - readyAt < 120 && !PlayerStates.Is(p, PlayerStateId.IsReadyForGameplay)) await Wait(1);
            var readyIn = sw.Elapsed.TotalSeconds - readyAt;
            Check(PlayerStates.Is(p, PlayerStateId.IsReadyForGameplay),
                $"the bot is ready for gameplay (IsReadyForGameplay) {readyIn:0.0} s after LabBots.SetReady");
            if (!PlayerStates.Is(p, PlayerStateId.IsReadyForGameplay)) return;
            await Wait(6);
            Log.Info($"ammo-select-test: INFO the ready gate: a choice of 0x{b.Value:x8} before ready: {beforeReady}; " +
                     $"ready: consumed {Consumed(p)} of v{early}, slot 0x{Arrow(p):x8}");

            try
            {
                sub = Events.On<PlayerSelectingAmmoEvent>(e =>
                {
                    if (e.Player != p) return;
                    seen.Add(e);
                    if (cancel && e.CanCancel) e.Cancel();
                }, receiveCanceled: true);
            }
            catch (KilnUnavailableException e)
            {
                Check(false, $"PlayerSelectingAmmoEvent can be subscribed: {e.Message}");
                return;
            }
            await Wait(3);

            // AMMO-ALLOW: a, then b; each is posted and equipped, b names a as the one before it
            seen.Clear();
            Choose(p, a);
            await Wait(6);
            var first = seen.LastOrDefault();
            Check(first is { Kind: AmmoKinds.Arrow, CanCancel: true, Carried: 20 } && first.Item == a && Arrow(p) == a.Value,
                $"AMMO-ALLOW the first choice: {first?.ToString() ?? "no event"}, slot 0x{Arrow(p):x8}");
            seen.Clear();
            var v = Choose(p, b);
            await Wait(6);
            var second = seen.LastOrDefault();
            Check(seen.Count == 1 && second is { Kind: AmmoKinds.Arrow, CanCancel: true, Carried: 20 } && second.Item == b && second.Previous == a &&
                  second.ItemName.Length > 0 && Arrow(p) == b.Value && Consumed(p) == v,
                $"AMMO-ALLOW posted once with the previous arrow, then equipped: {seen.Count} event(s), {second?.ToString() ?? "none"}, " +
                $"previous 0x{second?.Previous?.Value:x8}, slot 0x{Arrow(p):x8}, consumed {Consumed(p)} of v{v}");

            // AMMO-CANCEL: a again, canceled: the slot keeps b, the version is consumed, the game never runs it later
            seen.Clear();
            cancel = true;
            v = Choose(p, a);
            await Wait(6);
            var refused = seen.LastOrDefault();
            Check(refused is { CanCancel: true, Canceled: true } && refused.Item == a && refused.Previous == b && Arrow(p) == b.Value && Consumed(p) == v,
                $"AMMO-CANCEL: {refused?.ToString() ?? "no event"}, slot 0x{Arrow(p):x8} (kept 0x{b.Value:x8}), consumed {Consumed(p)} of v{v}");
            await Wait(30);
            Check(Arrow(p) == b.Value, $"AMMO-CANCEL still kept 30 steps later: slot 0x{Arrow(p):x8}");
            cancel = false;

            // AMMO-NOT-CARRIED: c, which the player does not have, as a client could send it: posted with Carried 0 (the
            // server's own count), allowed by the handler, and the game equips nothing of it
            seen.Clear();
            v = Choose(p, c);
            await Wait(6);
            var forged = seen.LastOrDefault();
            Check(seen.Count == 1 && forged is { Kind: AmmoKinds.Arrow, CanCancel: true, Canceled: false, Carried: 0 } && forged.Item == c &&
                  forged.Previous == b,
                $"AMMO-NOT-CARRIED posted with the server's count: {seen.Count} event(s), {forged?.ToString() ?? "none"}");
            Check(Arrow(p) != c.Value && Consumed(p) == v,
                $"AMMO-NOT-CARRIED equips nothing of it: slot 0x{Arrow(p):x8} ({(Arrow(p) == 0 ? "cleared" : Arrow(p) == b.Value ? "kept" : "other")}), " +
                $"consumed {Consumed(p)} of v{v}");

            // AMMO-NONE: nobody listens: the game equips a at once and nothing is posted
            sub.Dispose();
            sub = null;
            await Wait(3);
            seen.Clear();
            v = Choose(p, a);
            await Wait(6);
            Check(seen.Count == 0 && Arrow(p) == a.Value && Consumed(p) == v,
                $"AMMO-NONE with no listener: {seen.Count} event(s), slot 0x{Arrow(p):x8}, consumed {Consumed(p)} of v{v}");
        }
        finally
        {
            sub?.Dispose();
            if (bot != 0) try { LabBots.Leave(bot, drop: true); } catch (ArgumentException) { }
            await Wait(3);
        }
    }
}
