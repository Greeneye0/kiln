// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Runtime.InteropServices;
using Kiln;

namespace ActionHoldsTest;

public sealed class ActionHoldsTestMod : Mod
{
    private static readonly Vector2 Stick = new(0, 1);
    private static readonly Guid Greet = new("13fd798d-033a-494b-95e8-76fe817202b5");
    private const PlayerActions Move = PlayerActions.Movement, Glide = PlayerActions.Glider;
    private int _bot;
    private EntityRef _session;
    private EntityId _builder;
    private readonly List<BuildEvent> _observedBuild = [];

    [Subscribe]
    private void ObserveBuild(BuildEvent observed)
    {
        if (!_builder.IsNone && observed.Player == _builder) _observedBuild.Add(observed);
    }

    public override void OnLoad() => _ = Run();

    private async Task Run()
    {
        var failures = 0;
        try
        {
            await Until(() => File.Exists(Path.Combine(Context.DataDirectory, "run")), 2000, "fixture did not start");
            var mode = File.ReadAllText(Path.Combine(Context.DataDirectory, "run")).Trim();
            var red = mode == "red";
            _bot = LabBots.Join("Action Hold Driver");
            await Until(() => LabBots.Info(_bot) is { InGame: true } or { Ended: true }, 600, "the bot did not join");
            Require(LabBots.Info(_bot) is { InGame: true }, LabBots.Info(_bot)?.Reason ?? "the bot did not join");
            var entity = LabBots.Info(_bot)!.Entity;
            LabBots.SetReady(_bot);
            await Until(() => Players.Find(entity) is { InGame: true }, 180, "the roster did not see the bot");
            Require(LabBots.Info(_bot) is { InGame: true } bot && bot.Entity == entity, "bot left during roster setup");
            _session = EntityRef.Of(entity);
            Require(_session.HasSerial, "bot has no session stamp");
            var player = Players.Find(entity)!;
            var ground = await Ground(entity);
            if (mode is "building" or "voxel" or "building-held" or "voxel-held")
            {
                await FinishSpawn(entity);
                var prop = mode.StartsWith("building", StringComparison.Ordinal);
                _builder = entity;
                try
                {
                    await Check(prop ? "prop placement and removal" : "voxel placement and undo",
                        () => BuildingProbe(player, prop, mode.EndsWith("-held", StringComparison.Ordinal)));
                }
                finally
                {
                    _builder = default;
                    _observedBuild.Clear();
                }
                return;
            }
            await Check("movement", () => Movement(player, red));
            await FinishSpawn(entity);
            await Check("dodge", () => Dodge(player, red));
            await Check("glider", () => Glider(player, ground, red));
        }
        catch (Exception e)
        {
            failures++;
            Log.Error($"action-holds-test setup: {e}");
        }
        finally
        {
            if (_bot != 0 && LabBots.Info(_bot) is { Ended: false }) LabBots.Leave(_bot);
            Log.Info($"action-holds-test done: {failures} FAIL");
        }

        async Task Check(string operation, Func<Task<string>> test)
        {
            try { Log.Info($"action-holds-test PASS {operation}: {await test()}"); }
            catch (Exception e) { failures++; Log.Error($"action-holds-test FAIL {operation}: {e}"); }
        }
    }

    private async Task<string> Movement(Player player, bool red)
    {
        var input = Field("PlayerInput", "fromClient.movementStick");
        var local = Field("ActorInput", "desiredLocalMoveInput");
        var actions = player.GetActionHoldAvailability(Move | Glide);
        Require(actions.Available == (Move | Glide) && actions.Held == 0 && actions.Reason.Length == 0,
            $"unexpected independent gate availability {actions}");
        try
        {
            using var first = red ? null : player.HoldActions(Move);
            using var second = red ? null : player.HoldActions(Move);
            first?.Dispose();
            first?.Dispose();
            if (!red) Require(first?.IsInstalled == false && second?.IsInstalled == true,
                "native install readiness did not follow the two local handles");
            var before = World.Transform(player.Entity)!.Value.Position;
            try
            {
                for (var i = 0; i < 22; i++)
                {
                    Write(player.Entity, "PlayerInput", input, Stick);
                    await NextTick();
                }
                Require(Read<Vector2>(player.Entity, "PlayerInput", input) == Stick, "hold changed the raw stick");
                var held = Read<Vector3>(player.Entity, "ActorInput", local);
                var stop = World.Transform(player.Entity)!.Value.Position;
                Require(held.Length() < 0.01f && Flat(before, stop) < 0.05, $"held move travelled {Flat(before, stop):F3} m from local input {held}");
                second?.Dispose();
                for (var i = 0; i < 22; i++)
                {
                    Write(player.Entity, "PlayerInput", input, Stick);
                    await NextTick();
                    if (Read<Vector3>(player.Entity, "ActorInput", local).Length() > 0.9f) break;
                }
                Require(Read<Vector3>(player.Entity, "ActorInput", local).Length() > 0.9f, "first input after final release did not drive the body");
                return $"raw stick 1, held mover input {held}, displacement {Flat(before, stop):F3} m, then native mover saw the held stick after release";
            }
            finally { Write(player.Entity, "PlayerInput", input, Vector2.Zero); }
        }
        finally { await NextTick(); }
    }

    private async Task FinishSpawn(EntityId entity)
    {
        // Lab bots have no client to finish their respawn sequence. Use an ordinary, unrelated sequence
        // to leave the initial action before measuring the stock glider path.
        if (PlayerStates.Is(Live(entity), PlayerStateId.Spawning))
        {
            Require(Abilities.PlaySequence(entity, Greet), "could not start the fixture's post-spawn action");
            await Until(() => PlayerStates.Is(entity, PlayerStateId.ActionExternalAbortAndOverride), 90,
                "the native actor did not leave its spawn sequence");
            await Until(() => !PlayerStates.Is(entity, PlayerStateId.ActionExternalAbortAndOverride), 240,
                "the fixture's post-spawn action did not finish");
        }
    }

    private async Task<string> Dodge(Player player, bool red)
    {
        var entity = Live(player.Entity);
        var input = Field("PlayerInput", "fromClient.digitalInput");
        var evade = Button("Evade");
        bool Dodged() => PlayerStates.Is(entity, PlayerStateId.ActionEvade) || PlayerStates.Is(entity, PlayerStateId.Dodging);
        int Stamina() => PlayerStates.Read(entity)?.Stamina ?? throw new InvalidOperationException("unreadable stamina");
        await Until(() => PlayerStates.Is(entity, PlayerStateId.Grounded) && PlayerStates.Is(entity, PlayerStateId.AbilityCanEvade),
            90, "the stock actor is not ready to dodge");
        var stamina = Stamina();
        using var hold = red ? null : player.HoldActions(PlayerActions.Dodge);
        try
        {
            Write(entity, "PlayerInput", input, evade);
            if (!red)
            {
                for (var i = 0; i < 24; i++)
                {
                    await NextTick();
                    Require(!Dodged() && Stamina() >= stamina, "dodge started or charged stamina while held");
                }
                Require((Read<ulong>(entity, "PlayerInput", input) & evade) == evade, "dodge hold changed raw intent");
                hold!.Dispose();
                await NextTick();
                Require(!Dodged(), "release replayed the held dodge");
                Write(entity, "PlayerInput", input, 0UL);
                await NextTick();
                Write(entity, "PlayerInput", input, evade);
            }
            await Until(Dodged, 36, "ready actor did not consume the first legitimate stock dodge");
            var dodged = PlayerStates.Read(entity);
            Write(entity, "PlayerInput", input, 0UL);
            var after = Stamina();
            for (var i = 0; i < 36; i++)
            {
                await NextTick();
                after = Math.Min(Stamina(), after);
            }
            Require(after < stamina, "the stock dodge control had no observable stamina charge");
            Require(!red, $"unheld control started stock dodge, stamina {stamina} → {after}, [{string.Join(", ", dodged?.Active ?? [])}]");
            return $"raw Evade retained and held effect suppressed at stamina {stamina}, then fresh stock dodge gave stamina {after}";
        }
        finally { Write(entity, "PlayerInput", input, 0UL); }
    }

    private async Task<string> Glider(Player player, WorldPosition ground, bool red)
    {
        var entity = Live(player.Entity);
        var bits = Field("PlayerInput", "fromClient.digitalInput");
        var jump = Button("Jump");
        var glide = Button("Glider");
        var equipped = Items.Lookup("Tool_Glider_T1") ?? throw new InvalidOperationException("the stock tier 1 glider was not found");
        var result = await Items.GiveEquip(Live(entity), equipped.Id, 1, EquipmentSlot.Glider);
        Require(result.Ok, result.Reason ?? "cannot equip a stock glider on the bot");

        await Until(() => !PlayerStates.Is(entity, PlayerStateId.Dodging) && !PlayerStates.Is(entity, PlayerStateId.ActionEvade),
            150, "the stock dodge did not end");

        // Establish a real candidate before applying a hold. A fixture that cannot glide cannot qualify a gate.
        var airborne = await Teleport.To(Live(entity), ground with { Y = ground.Y + 18 }, new TeleportOptions { FindGround = false });
        Require(airborne.Ok, airborne.Reason ?? "cannot move the bot into the air");
        _ = Live(entity);
        for (var i = 0; i < 60 && !PlayerStates.Is(entity, PlayerStateId.CanTriggerGlider); i++)
        {
            if (i % 15 == 0)
            {
                var snapshot = PlayerStates.Read(entity);
                Log.Info($"action-holds-test glide candidate at {World.Transform(entity)?.Position}: stamina {snapshot?.Stamina}, [{string.Join(", ", snapshot?.Active ?? [])}]");
            }
            await NextTick();
        }
        Require(PlayerStates.Is(entity, PlayerStateId.CanTriggerGlider), "the unheld bot cannot trigger a glide");
        using var hold = red ? null : player.HoldActions(Glide);
        var stamina = PlayerStates.Read(entity)?.Stamina ?? throw new InvalidOperationException("unreadable stamina");
        Write(entity, "PlayerInput", bits, red ? glide : jump | glide);
        try
        {
            if (red)
            {
                await Until(() => PlayerStates.Is(entity, PlayerStateId.Gliding), 12, "the no-hold control did not deploy");
                await Until(() => PlayerStates.Read(entity)?.Stamina < stamina, 16, "the no-hold control did not spend stamina");
                throw new InvalidOperationException($"unheld control deployed the glider and spent stamina {stamina} → {PlayerStates.Read(entity)?.Stamina}");
            }
            for (var i = 0; i < 4; i++)
            {
                await NextTick();
                Require(!PlayerStates.Is(entity, PlayerStateId.Gliding), "glider deployed while held");
            }
            Require((Read<ulong>(entity, "PlayerInput", bits) & (jump | glide)) == (jump | glide), "glider hold changed raw Jump/Glider intent");
            Require(!PlayerStates.Is(entity, PlayerStateId.CanTriggerGlider), "the game still reports the glider hint");
            var heldStamina = PlayerStates.Read(entity)?.Stamina ?? -1;
            Require(heldStamina >= stamina, $"held glider charged stamina {stamina} → {heldStamina}");

            hold?.Dispose();
            await NextTick();
            Require(!PlayerStates.Is(entity, PlayerStateId.Gliding), "release replayed an already-held glide");
            Write(entity, "PlayerInput", bits, 0UL);
            await NextTick();
            Write(entity, "PlayerInput", bits, glide);
            await Until(() => PlayerStates.Is(entity, PlayerStateId.Gliding), 12, "first fresh glide after release did not deploy");
            await Until(() => PlayerStates.Read(entity)?.Stamina < heldStamina, 16, "ordinary gliding did not charge stamina");
            return $"kept raw Jump and Glider, hint and deployment suppressed, stamina {stamina} → {heldStamina} while held, then paid for fresh glide";
        }
        finally { Write(entity, "PlayerInput", bits, 0UL); }
    }

    private async Task<string> BuildingProbe(Player player, bool isProp, bool held)
    {
        var entity = Live(player.Entity);
        var at = World.Transform(entity)!.Value.Position;
        var deck = at with { X = at.X + 96, Y = at.Y + 42, Z = at.Z - 48 };
        var platform = Build.BoxBetween(deck with { X = deck.X - 2, Z = deck.Z - 3 },
            deck with { X = deck.X + 6, Z = deck.Z + 3, Y = deck.Y + 0.5 });
        var target = Enumerable.Repeat(Voxel.Of(128), checked((int)platform.Count)).ToArray();
        var staged = await Build.WriteAsync(platform, target, new BuildOptions { Flags = BuildFlags.Transient, Journal = false });
        Require(staged.Ok, staged.Reason ?? "cannot stage a temporary deck above the shroud");
        var landing = await Teleport.To(Live(entity), deck with { Y = deck.Y + 2 }, new TeleportOptions { FindGround = false });
        Require(landing.Ok, landing.Reason ?? "cannot reach the fixture deck");
        LabBots.SetCamera(_bot, deck with { Y = deck.Y + 2 }, Quaternion.Identity);
        await Until(() => World.Transform(entity)?.Position.Y >= deck.Y && PlayerStates.Is(entity, PlayerStateId.Grounded) &&
            !PlayerStates.Is(entity, PlayerStateId.InFog), 210, "the bot did not land on the deck above the fog");
        at = World.Transform(entity)!.Value.Position;
        var altarAt = at with { X = at.X + 4 };
        var altar = EntityRef.Of(await Spawn.Entity("Home_Base_FlameAltar", altarAt, 0, new SpawnOptions { Flags = SpawnFlags.Transient }));
        Require(altar.HasSerial, "fixture altar did not spawn with a serial");
        try
        {
            await Until(() => altar.IsAlive && Build.Bases.Any(b => b.Altar == altar.Id), 300, "the stock altar had no build zone");
            const string stockMaterial = "Block_T1_Stone_Rough_CRAFTING";
            var name = isProp ? "Prop_Decoration_Comfort1_T0_Table_Medium" : "Blueprint_Voxel_Block_Wall_Straight_4m";
            var prop = Items.Lookup(name) ?? throw new InvalidOperationException($"no stock {name}");
            var bar = new EntityId(Read<uint>(entity, "SlotSelection", Field("SlotSelection", "actionbarEntityIds")));
            var slot = SlotId.Of(bar, 3);
            var gave = await Items.Give(Live(entity), prop.Id, isProp ? 20 : 1, slot: slot);
            Require(gave.Ok, $"could not give the stock builder: {gave.Status}");
            var material = isProp ? prop.Id : Items.Lookup(stockMaterial)!.Id;
            using var zone = Rules.Apply(Live(entity), new PlayerRules { IgnoreNoBuildZones = true });
            if (!isProp)
            {
                Require((await Items.Give(Live(entity), material, 250)).Ok, "could not give the stock building material");
                var selectMaterial = Field("PlayerInput", "fromClient.buildingStockCycleAction");
                Write(entity, "PlayerInput", selectMaterial + Field("BuildingStockCycleAction", "blueprintMaterialDefaultItemId"), material.Value);
                Write(entity, "PlayerInput", selectMaterial, Read<uint>(entity, "PlayerInput", selectMaterial) + 1);
            }
            var action = Field("PlayerInput", "fromClient.actionbarSelectionAction");
            async Task Select(SlotId chosen)
            {
                Write(entity, "PlayerInput", action + Field("ActionbarSelectionAction", "selectedIndex"), (byte)chosen.Index);
                Write(entity, "PlayerInput", action, Read<uint>(entity, "PlayerInput", action) + 1);
                await Until(() => PlayerStates.EquipmentOf(entity)?.HotbarIndex == chosen.Index, 60, "could not select the building hotbar slot");
            }
            await Select(slot);
            var place = at with { X = at.X + 2, Y = at.Y + 1.21 };
            var primary = Field("PlayerInput", "fromClient.cursorInput.primaryTransform");
            var secondary = Field("PlayerInput", "fromClient.cursorInput.secondaryTransform");
            var pos = Field("WorldTransform", "position");
            var rot = Field("WorldTransform", "orientation");
            var scale = Field("WorldTransform", "scale");
            var bits = Field("PlayerInput", "fromClient.digitalInput");
            var flags = Field("ServerCursor", "primaryFlags");

            void Aim()
            {
                foreach (var transform in new[] { primary, secondary })
                {
                    Write(entity, "PlayerInput", transform + pos, (long)Math.Round(place.X * (1L << 32)));
                    Write(entity, "PlayerInput", transform + pos + 8, (long)Math.Round(place.Y * (1L << 32)));
                    Write(entity, "PlayerInput", transform + pos + 16, (long)Math.Round(place.Z * (1L << 32)));
                    Write(entity, "PlayerInput", transform + rot, Quaternion.Identity);
                    Write(entity, "PlayerInput", transform + scale, Vector3.One);
                }
            }

            var voxels = Build.BoxAround(place, 8, 8, 8);
            var empty = await Build.ReadAsync(voxels);
            int Inventory() => Items.Read(entity)?.Slots.Where(s => s.Item == material).Sum(s => s.Count) ?? 0;
            var inventory = Inventory();
            var primaryInput = Button("MainhandAction") | Button("MainhandAction_Tap");
            var primaryRelease = Button("MainhandAction_Release");
            var contextual = Button("ContextualAction");
            var dismantle = contextual | Button("ContextualAction_Hold");
            var undo = Button("BuildingUndo");
            var done = new List<string>();
            EntityRef selectedTable = default;
            var tableTemplate = Guid.Empty;

            // A table the bot placed. The game's prop placement gives it no SpawnTime (docs/re/build.md, section 6) and
            // kiln.spawn does not track it, so EntityRef.Of carries no stamp for it and IsAlive alone only says that some
            // entity has its id, which the game may hand to the next entity it makes. The table stands while its id is
            // alive and still names an entity of the table's template.
            bool Stands(EntityRef table) =>
                table.IsAlive && (table.HasSerial || Spawn.Inspect(table.Id)?.Template == tableTemplate);

            async Task<bool> Feed(ulong pressed, ulong release, int frames, bool keepDown = false)
            {
                var pressFrames = pressed == dismantle ? 40 : 4;
                var dismantling = false;
                for (var i = 0; i < frames; i++)
                {
                    // End both input and observation when the selected prop is gone.
                    if ((pressed & dismantle) != 0 && !Stands(selectedTable)) pressed = 0;
                    Aim();
                    Write(entity, "PlayerInput", bits, keepDown || i < pressFrames ? pressed : i == pressFrames ? release : 0UL);
                    await NextTick();
                    if ((pressed & dismantle) != 0) dismantling |= PlayerStates.Is(entity, PlayerStateId.ActionDismantle);
                }
                return dismantling;
            }

            async Task Operation(string label, ulong pressed, ulong release, Func<bool> changed)
            {
                var previous = Inventory();
                var area = Build.Read(voxels);
                var events = _observedBuild.Count;
                if (held)
                {
                    using var hold = player.HoldActions(PlayerActions.Building);
                    Require(hold.IsInstalled, "the local building hold was not installed");
                    // A long contextual hold can arrive as a different bit after dismissal of the Kiln hold.
                    var initial = pressed == dismantle ? contextual : pressed;
                    var started = await Feed(initial, 0, 35, keepDown: true);
                    Require((Read<ulong>(entity, "PlayerInput", bits) & initial) == initial, $"the {label} hold changed raw input");
                    Require(!started && Inventory() == previous && _observedBuild.Count == events && Build.Read(voxels).SequenceEqual(area),
                        $"held {label} started or reached a stock effect");
                    hold.Dispose();
                    started = await Feed(pressed, 0, 35, keepDown: true);
                    Require(!started && Inventory() == previous && _observedBuild.Count == events && Build.Read(voxels).SequenceEqual(area),
                        $"releasing the hold replayed {label}");
                    if (release != 0)
                    {
                        Aim();
                        Write(entity, "PlayerInput", bits, release);
                        await NextTick();
                    }
                    await Feed(0, 0, 16);
                    Require(Inventory() == previous && _observedBuild.Count == events && Build.Read(voxels).SequenceEqual(area),
                        $"the physical release after a hold replayed {label}");
                }
                var actionStarted = await Feed(pressed, release, 70);
                var outcomes = _observedBuild.Skip(events).Where(e => e.Player == entity).ToArray();
                Require(changed() && (pressed != dismantle || actionStarted),
                    $"stock {label} did not take effect, inventory {previous} → {Inventory()}, cursor " +
                    $"{Read<uint>(entity, "ServerCursor", flags):x8}, [{string.Join(", ", outcomes.Select(e => $"{e.Kind} {e.Outcome}"))}]");
                var receipt = $"{label} {previous} → {Inventory()}";
                done.Add(receipt);
                Log.Info($"building {receipt}, held comparison {held}");
            }

            var kind = isProp ? BuildKind.PlaceProp : BuildKind.PlaceBlock;
            bool Placed() => _observedBuild.Any(e => e.Player == entity && e.Kind == kind && e.Outcome == BuildOutcome.Done)
                && Inventory() < inventory && (isProp || !Build.Read(voxels).SequenceEqual(empty));

            await Feed(0, 0, 20);
            await Operation(isProp ? "prop placement" : "blueprint", primaryInput, primaryRelease, Placed);
            if (isProp)
            {
                var template = Content.Templates.Get("Prop_Furniture_Comfort1_Table_A_Wood")
                    ?? throw new InvalidOperationException("could not resolve the stock table template");
                tableTemplate = template.Guid;
                EntityRef PlacedTable()
                {
                    var placed = EntityRef.Of(Spawn.Find(template.Guid, place, 2).Single());
                    Require(Stands(placed), $"the placed table {placed} is not there");
                    return placed;
                }
                var table = PlacedTable();
                var placeTableAt = place;
                var shape = Items.Lookup("Blueprint_Voxel_Block_Wall_Straight_4m")!.Id;
                var stones = Items.Lookup(stockMaterial)!.Id;
                Require((await Items.Give(Live(entity), stones, 250)).Ok, "could not give the stock building material");
                var stock = Field("PlayerInput", "fromClient.buildingStockCycleAction");
                Write(entity, "PlayerInput", stock + Field("BuildingStockCycleAction", "blueprintMaterialDefaultItemId"), stones.Value);
                Write(entity, "PlayerInput", stock, Read<uint>(entity, "PlayerInput", stock) + 1);
                var shapeSlot = SlotId.Of(bar, 4);
                Require((await Items.Give(Live(entity), shape, slot: shapeSlot)).Ok, "could not give a stock construction shape");
                var mask = Field("PlayerInput", "fromClient.mask");
                var buildingMenu = GameTypes.Find("ClientPlayerFlags")!.EnumValues.Single(v => v.Name == "IsInMultiToolBuildingMenu").Value;
                var openMenu = (ushort)(1 << (int)buildingMenu);
                var select = Field("PlayerInput", "fromClient.cursorInput.selectObjectAction");
                var selected = select + Field("CursorSelectObjectAction", "selectedObjectId");
                var value = Field("GameObjectId", "value");
                var entityKind = (byte)GameTypes.Find("GameObjectType")!.EnumValues.Single(v => v.Name == "Entity").Value;
                var cursorSelection = Field("ServerCursor", "selectedObjectId.value");
                var cursorMethod = Field("ServerCursor", "selectedObjectDismantleMethod");
                var pickUp = (byte)GameTypes.Find("DismantleMethod")!.EnumValues.Single(v => v.Name == "PickUp").Value;

                async Task AimToDismantle(EntityRef targetEntity)
                {
                    await Select(shapeSlot);
                    Require(Stands(targetEntity), "placed table disappeared before selection");
                    selectedTable = targetEntity;
                    Write(entity, "PlayerInput", mask, (ushort)(Read<ushort>(entity, "PlayerInput", mask) | openMenu));
                    var placedAt = World.Transform(targetEntity)!.Value.Position;
                    place = placedAt with { Y = placedAt.Y + 0.7 };
                    Write(entity, "PlayerInput", selected + value, (ulong)targetEntity.Id.Value);
                    Write(entity, "PlayerInput", selected + Field("GameObjectId", "type"), entityKind);
                    Write(entity, "PlayerInput", select + Field("CursorSelectObjectAction", "isRangeQueryFallback"), (byte)1);
                    Write(entity, "PlayerInput", select, Read<uint>(entity, "PlayerInput", select) + 1);
                    await Feed(0, 0, 10);
                    Require(Stands(targetEntity) && Read<ulong>(entity, "ServerCursor", cursorSelection) == targetEntity.Id.Value &&
                        Read<byte>(entity, "ServerCursor", cursorMethod) == pickUp, "stock cursor did not select the placed table for pickup");
                }

                await AimToDismantle(table);
                var beforeRemoval = Inventory();
                await Operation("dismantle prop", dismantle, 0, () => !Stands(table) && Inventory() == beforeRemoval + 1 &&
                    _observedBuild.Any(e => e.Player == entity && e.Kind == BuildKind.PickUpProp && e.Target == table.Id &&
                        e.Outcome == BuildOutcome.Done));

                if (held)
                {
                    place = placeTableAt;
                    await Select(slot);
                    await Feed(primaryInput, primaryRelease, 70);
                    var next = PlacedTable();
                    await AimToDismantle(next);
                    Require(await Feed(dismantle, 0, 2, keepDown: true), "the ordinary dismantle sequence did not start");
                    var paid = Inventory();
                    var beforeEvents = _observedBuild.Count;
                    using var late = player.HoldActions(PlayerActions.Building);
                    await Feed(dismantle, 0, 60, keepDown: true);
                    Require(late.IsInstalled && Stands(next) && Inventory() == paid && _observedBuild.Count == beforeEvents,
                        "an in-flight stock dismantle reached its effect after a hold was acquired");
                    late.Dispose();
                    Require(!await Feed(dismantle, 0, 35, keepDown: true) &&
                        Stands(next) && Inventory() == paid && _observedBuild.Count == beforeEvents,
                        "disposing a late hold replayed the in-flight dismantle");
                    await Feed(0, 0, 16);
                    Require(await Feed(dismantle, 0, 70) && !Stands(next) && Inventory() == paid + 1 &&
                        _observedBuild.Any(e => e.Player == entity && e.Kind == BuildKind.PickUpProp &&
                            e.Target == next.Id && e.Outcome == BuildOutcome.Done),
                        "the first fresh input did not start and complete the stock dismantle after a late hold");
                    Log.Info("building blocked an in-flight dismantle and let a fresh press pick up the prop and refund it");
                }
            }
            else await Operation("undo", undo, 0, () => Inventory() == inventory && Build.Read(voxels).SequenceEqual(empty));
            return (held ? "raw input retained, effects and cost held, fresh actions succeeded: " : "stock effects and inventory: ") +
                string.Join(", ", done);
        }
        finally { Spawn.DestroyIfAlive(altar); }
    }

    private async Task<WorldPosition> Ground(EntityId entity)
    {
        var center = new WorldPosition(3845.25, 835, 1480.25);
        await Build.Load(Build.BoxAround(center, 20, 60, 20));
        var box = Build.BoxAround(center with { Y = center.Y - 28 }, 0.1, 128, 0.1);
        Require(Build.TryRead(box, out var cells) && cells is { Length: > 0 }, "terrain cells unavailable");
        var grid = Build.Grid ?? throw new InvalidOperationException("terrain grid unavailable");
        var groundCell = Array.FindLastIndex(cells!, c => !c.IsAir);
        Require(groundCell >= 0, "fixture floor unavailable");
        var y = Build.CornerOf(new CellPos(box.X, box.Y + groundCell / (box.SizeX * box.SizeZ), box.Z)).Y + grid.CellSize;
        var moved = await Teleport.To(Live(entity), center with { Y = y + 1 }, new TeleportOptions { FindGround = true });
        Require(moved.Ok, moved.Reason ?? "cannot stage the bot");
        LabBots.SetCamera(_bot, moved.Position with { Y = moved.Position.Y + 2 }, Quaternion.Identity);
        await Until(() => PlayerStates.Is(entity, PlayerStateId.Grounded), 150, "the bot did not reach the fixture floor");
        return moved.Position;
    }

    private EntityId Live(EntityId player) =>
        _session.HasSerial && _session.Id == player && _session.IsAlive
            ? player : throw new InvalidOperationException("action hold bot session ended");

    private async Task NextTick()
    {
        await Context.Scheduler.NextTick();
        if (_session.HasSerial) _ = Live(_session.Id);
    }

    private async Task Until(Func<bool> condition, int steps, string error)
    {
        if (_session.HasSerial) _ = Live(_session.Id);
        while (!condition() && steps-- > 0) await NextTick();
        Require(condition(), error);
    }

    private static int Field(string component, string path)
    {
        var type = GameTypes.Find(component) ?? throw new InvalidOperationException($"missing {component}");
        var offset = 0;
        foreach (var name in path.Split('.'))
        {
            var field = type.Field(name) ?? throw new InvalidOperationException($"missing {component}.{path}");
            offset += field.Offset;
            type = field.Type.Resolved;
        }
        return offset;
    }

    private static ulong Button(string button) =>
        1UL << (int)GameTypes.Find("PlayerInputType")!.EnumValues.Single(x => x.Name == button).Value;
    private T Read<T>(EntityId player, string component, int offset) where T : unmanaged =>
        MemoryMarshal.Read<T>(World.ReadBytes(Live(player), component)!.AsSpan(offset));
    private void Write<T>(EntityId player, string component, int offset, T value) where T : unmanaged =>
        Require(World.WriteRaw(Live(player), component, offset, value), $"write refused for {player} {component}");
    private static double Flat(WorldPosition before, WorldPosition after) =>
        double.Hypot(before.X - after.X, before.Z - after.Z);
    private static void Require(bool result, string error)
    {
        if (!result) throw new InvalidOperationException(error);
    }
}
