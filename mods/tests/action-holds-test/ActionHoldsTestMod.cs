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

    public override void OnLoad() => _ = Run();

    private async Task Run()
    {
        var failures = 0;
        try
        {
            await Until(() => File.Exists(Path.Combine(Context.DataDirectory, "run")), 2000, "fixture did not start");
            var red = File.ReadAllText(Path.Combine(Context.DataDirectory, "run")).Trim() == "red";
            _bot = LabBots.Join("Action Hold Driver");
            await Until(() => LabBots.Info(_bot) is { InGame: true } or { Ended: true }, 600, "the bot did not join");
            Require(LabBots.Info(_bot) is { InGame: true }, LabBots.Info(_bot)?.Reason ?? "the bot did not join");
            var entity = LabBots.Info(_bot)!.Entity;
            LabBots.SetReady(_bot);
            await Until(() => Players.Find(entity) is { InGame: true }, 180, "the roster did not see the bot");
            var player = Players.Find(entity)!;
            var ground = await Ground(entity);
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
        var actions = player.GetActionHoldAvailability(Move | Glide | PlayerActions.Building);
        Require(actions.Available == (Move | Glide) && actions.Held == 0 && actions.Reason.Length != 0,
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
                    await Context.Scheduler.NextTick();
                }
                Require(Read<Vector2>(player.Entity, "PlayerInput", input) == Stick, "hold changed the raw stick");
                var held = Read<Vector3>(player.Entity, "ActorInput", local);
                var stop = World.Transform(player.Entity)!.Value.Position;
                Require(held.Length() < 0.01f && Flat(before, stop) < 0.05, $"held move travelled {Flat(before, stop):F3} m from local input {held}");
                second?.Dispose();
                for (var i = 0; i < 22; i++)
                {
                    Write(player.Entity, "PlayerInput", input, Stick);
                    await Context.Scheduler.NextTick();
                    if (Read<Vector3>(player.Entity, "ActorInput", local).Length() > 0.9f) break;
                }
                Require(Read<Vector3>(player.Entity, "ActorInput", local).Length() > 0.9f, "first input after final release did not drive the body");
                return $"raw stick 1, held mover input {held}, displacement {Flat(before, stop):F3} m, then native mover saw the held stick after release";
            }
            finally { Write(player.Entity, "PlayerInput", input, Vector2.Zero); }
        }
        finally { await Context.Scheduler.NextTick(); }
    }

    private async Task FinishSpawn(EntityId entity)
    {
        // Lab bots have no client to finish their respawn sequence. Use an ordinary, unrelated sequence
        // to leave the initial action before measuring the stock glider path.
        if (PlayerStates.Is(entity, PlayerStateId.Spawning))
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
        var entity = player.Entity;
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
                    await Context.Scheduler.NextTick();
                    Require(!Dodged() && Stamina() >= stamina, "dodge started or charged stamina while held");
                }
                Require((Read<ulong>(entity, "PlayerInput", input) & evade) == evade, "dodge hold changed raw intent");
                hold!.Dispose();
                await Context.Scheduler.NextTick();
                Require(!Dodged(), "release replayed the held dodge");
                Write(entity, "PlayerInput", input, 0UL);
                await Context.Scheduler.NextTick();
                Write(entity, "PlayerInput", input, evade);
            }
            await Until(Dodged, 36, "ready actor did not consume the first legitimate stock dodge");
            var dodged = PlayerStates.Read(entity);
            Write(entity, "PlayerInput", input, 0UL);
            var after = Stamina();
            for (var i = 0; i < 36; i++)
            {
                await Context.Scheduler.NextTick();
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
        var entity = player.Entity;
        var bits = Field("PlayerInput", "fromClient.digitalInput");
        var jump = Button("Jump");
        var glide = Button("Glider");
        var equipped = Items.Lookup("Tool_Glider_T1") ?? throw new InvalidOperationException("the stock tier 1 glider was not found");
        var result = await Items.GiveEquip(entity, equipped.Id, 1, EquipmentSlot.Glider);
        Require(result.Ok, result.Reason ?? "cannot equip a stock glider on the bot");

        await Until(() => !PlayerStates.Is(entity, PlayerStateId.Dodging) && !PlayerStates.Is(entity, PlayerStateId.ActionEvade),
            150, "the stock dodge did not end");

        // Establish a real candidate before applying a hold. A fixture that cannot glide cannot qualify a gate.
        var airborne = await Teleport.To(entity, ground with { Y = ground.Y + 18 }, new TeleportOptions { FindGround = false });
        Require(airborne.Ok, airborne.Reason ?? "cannot move the bot into the air");
        for (var i = 0; i < 60 && !PlayerStates.Is(entity, PlayerStateId.CanTriggerGlider); i++)
        {
            if (i % 15 == 0)
            {
                var snapshot = PlayerStates.Read(entity);
                Log.Info($"action-holds-test glide candidate at {World.Transform(entity)?.Position}: stamina {snapshot?.Stamina}, [{string.Join(", ", snapshot?.Active ?? [])}]");
            }
            await Context.Scheduler.NextTick();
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
                await Context.Scheduler.NextTick();
                Require(!PlayerStates.Is(entity, PlayerStateId.Gliding), "glider deployed while held");
            }
            Require((Read<ulong>(entity, "PlayerInput", bits) & (jump | glide)) == (jump | glide), "glider hold changed raw Jump/Glider intent");
            Require(!PlayerStates.Is(entity, PlayerStateId.CanTriggerGlider), "the game still reports the glider hint");
            var heldStamina = PlayerStates.Read(entity)?.Stamina ?? -1;
            Require(heldStamina >= stamina, $"held glider charged stamina {stamina} → {heldStamina}");

            hold?.Dispose();
            await Context.Scheduler.NextTick();
            Require(!PlayerStates.Is(entity, PlayerStateId.Gliding), "release replayed an already-held glide");
            Write(entity, "PlayerInput", bits, 0UL);
            await Context.Scheduler.NextTick();
            Write(entity, "PlayerInput", bits, glide);
            await Until(() => PlayerStates.Is(entity, PlayerStateId.Gliding), 12, "first fresh glide after release did not deploy");
            await Until(() => PlayerStates.Read(entity)?.Stamina < heldStamina, 16, "ordinary gliding did not charge stamina");
            return $"kept raw Jump and Glider, hint and deployment suppressed, stamina {stamina} → {heldStamina} while held, then paid for fresh glide";
        }
        finally { Write(entity, "PlayerInput", bits, 0UL); }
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
        var moved = await Teleport.To(entity, center with { Y = y + 1 }, new TeleportOptions { FindGround = true });
        Require(moved.Ok, moved.Reason ?? "cannot stage the bot");
        LabBots.SetCamera(_bot, moved.Position with { Y = moved.Position.Y + 2 }, Quaternion.Identity);
        await Until(() => PlayerStates.Is(entity, PlayerStateId.Grounded), 150, "the bot did not reach the fixture floor");
        return moved.Position;
    }

    private async Task Until(Func<bool> condition, int steps, string error)
    {
        while (!condition() && steps-- > 0) await Context.Scheduler.NextTick();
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
    private static T Read<T>(EntityId player, string component, int offset) where T : unmanaged =>
        MemoryMarshal.Read<T>(World.ReadBytes(player, component)!.AsSpan(offset));
    private static void Write<T>(EntityId player, string component, int offset, T value) where T : unmanaged =>
        Require(World.WriteRaw(player, component, offset, value), $"write refused for {player} {component}");
    private static double Flat(WorldPosition before, WorldPosition after) =>
        double.Hypot(before.X - after.X, before.Z - after.Z);
    private static void Require(bool result, string error)
    {
        if (!result) throw new InvalidOperationException(error);
    }
}
