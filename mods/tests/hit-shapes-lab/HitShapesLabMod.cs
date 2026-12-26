// SPDX-License-Identifier: MIT
// Self-contained bot-runnable lab probe for Part 1 (joint-attached creature hit shapes).
//
// Auto-runs on a server once a player or lab bot joins (no human-typed admin command required), spawning
// `hitshape-dummy` (24 hit shapes across 15 joints, 0 attachment slots, initial scale 1.5) and `plain-dummy`
// (same model, no hitShapes), and verifies:
//   1. All 24 shapes compile & bind with 0 slots; initially enabled parts active, `claw_r` disabled, child scale == 1.5.
//   2. Live animation pose tracking (`Bend` locomotion state moves child hit-shape world positions via anim/ExportJoints).
//   3. Baseline plain creature takes normal damage (`HitShapeName == null, HitShapeDamageFactor == 1.0`).
//   4. Per-shape DamageFactor (head 2.0x, shell 0.25x), event metadata on Hurt / Knockback / Damaged, and single-hit
//      multi-part deduplication (overlapping blast keeps highest-damage head 2.0x; hook override preserves head on Damaged).
//   5. 0.0x damageFactor: 0 damage with no EntityHurtEvent hook; fires EntityHurtEvent (OriginalAmount=0) with hook and
//      honors hook override (Amount=17).
//   6. Runtime toggle by shared name ("shell" -> 3 parts) and distinct name ("claw_r" enabled on demand).
//   7. Runtime scale change (1.5 -> 2.5) + same-step toggle-off ("guard" stays OFF while "head" rebuilds at higher Y).
//   8. Live Faction sync on taming (Faction.PlayerAlly propagates to children; player-owned blast spares tamed dummy).
//   9. Teleport (+30 m X) moves all child colliders with the parent.
//  10. Death cleanup: killing parent despawns all child collider entities and clears CreatureHitShapes.Get.
//
// Also registers interactive `/hitshapes run | inspect | toggle | state | scale | override` commands.
using Kiln;

namespace HitShapesLab;

public sealed class HitShapesLabMod : Mod
{
    private const string Tag = "hit-shapes-lab";

    private int? _overrideAmount;
    private bool _waiting;
    private bool _autoStarted;
    private int _pass, _fail;

    private readonly List<IDisposable> _subs = [];
    private IDisposable? _hurtSub;
    private readonly List<EntityHurtEvent> _hurts = [];
    private readonly List<EntityKnockbackEvent> _kbs = [];
    private readonly List<EntityDamagedEvent> _damaged = [];
    private readonly List<EntityId> _spawned = [];

    public override void OnLoad()
    {
        SubscribeHurt();

        _subs.Add(Events.On<EntityKnockbackEvent>(e =>
        {
            _kbs.Add(e);
            Log.Info($"[{Tag}] KB target={e.Target.Value} part={e.Part.Value} shape={e.HitShapeName ?? "<none>"} factor={e.HitShapeDamageFactor:F2}");
        }));

        _subs.Add(Events.On<EntityDamagedEvent>(e =>
        {
            _damaged.Add(e);
            Log.Info($"[{Tag}] DAMAGED target={e.Target.Value} root={e.RootTarget.Value} shape={e.HitShapeName ?? "<none>"} " +
                     $"factor={e.HitShapeDamageFactor:F2} amt={e.Amount}");
        }));

        Commands.Register("hitshapes", OnCommand,
            usage: "run | inspect <id> | toggle <id> <name> <on|off> | state <id> <name> | scale <id> <factor> | override <amount|off>",
            description: "Inspect, toggle, scale, or run automated checks on custom creature hit shapes");

        _subs.Add(Events.On<ServerStartedEvent>(_ => StartAutoWait()));
        if (Mods.Side == ModSide.Server || Lifecycle.IsServerRunning)
            StartAutoWait();
    }

    private void StartAutoWait()
    {
        if (_waiting || _autoStarted) return;
        _waiting = true;
        _ = WaitForPlayerAndRunAsync();
    }

    public override void OnUnload()
    {
        _hurtSub?.Dispose();
        _hurtSub = null;
        foreach (var s in _subs) s.Dispose();
        _subs.Clear();
        CleanupSpawned();
    }

    private void SubscribeHurt()
    {
        if (_hurtSub != null) return;
        _hurtSub = Events.On<EntityHurtEvent>(e =>
        {
            _hurts.Add(e);
            Log.Info($"[{Tag}] HURT target={e.Target.Value} part={e.Part.Value} shape={e.HitShapeName ?? "<none>"} " +
                     $"factor={e.HitShapeDamageFactor:F2} orig={e.OriginalAmount} amt={e.Amount}");
            if (_overrideAmount is { } forced && e.HitShapeName != null)
            {
                e.Amount = forced;
                Log.Info($"[{Tag}] HURT hook overrode amount -> {e.Amount}");
            }
        });
    }

    private void UnsubscribeHurt()
    {
        _hurtSub?.Dispose();
        _hurtSub = null;
    }

    private void Check(bool ok, string what)
    {
        if (ok) _pass++;
        else _fail++;
        Log.Info($"{Tag}: {(ok ? "PASS" : "FAIL")} {what}");
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static WorldPosition LivePos(EntityId entity, WorldPosition fallback) =>
        World.Position(entity) ?? fallback;

    private async Task<WorldPosition> WaitSettledAsync(EntityId entity, WorldPosition fallback, int maxSamples = 60)
    {
        var last = LivePos(entity, fallback);
        var stable = 0;
        for (var i = 0; i < maxSamples; i++)
        {
            await Steps(5);
            var now = LivePos(entity, last);
            if (Math.Abs(now.Y - last.Y) < 0.02 && now.DistanceTo(last) < 0.05)
            {
                if (++stable >= 6) return now;
            }
            else
            {
                stable = 0;
            }
            last = now;
        }
        return last;
    }

    // ImpactItemConfig {usedItem, ammunitionItem, perk} with bow and arrow, by reflection.
    private static SpawnComponent BuildItemConfig(ItemId weapon, ItemId ammo)
    {
        var t = GameTypes.Find("keen::ecs::ImpactItemConfig")!;
        var id = GameTypes.Find("keen::ItemInstanceInfo")!.Field("itemId")!.Value.Offset;
        var b = new byte[t.Size];
        BitConverter.TryWriteBytes(b.AsSpan(t.Field("usedItem")!.Value.Offset + id), weapon.Value);
        BitConverter.TryWriteBytes(b.AsSpan(t.Field("ammunitionItem")!.Value.Offset + id), ammo.Value);
        return SpawnComponent.Of("ImpactItemConfig", b);
    }

    // keen::ecs::LastTransform {transform: WorldTransform {position 32.32, orientation, scale}, velocity} by reflection.
    private static SpawnComponent BuildLastTransform(WorldPosition at, byte[] velocity)
    {
        var lt = GameTypes.Find("keen::ecs::LastTransform")!;
        var wt = GameTypes.Find("keen::WorldTransform")!;
        var b = new byte[lt.Size];
        var t = lt.Field("transform")!.Value.Offset;
        var pos = t + wt.Field("position")!.Value.Offset;
        BitConverter.TryWriteBytes(b.AsSpan(pos), (long)(at.X * 4294967296.0));
        BitConverter.TryWriteBytes(b.AsSpan(pos + 8), (long)(at.Y * 4294967296.0));
        BitConverter.TryWriteBytes(b.AsSpan(pos + 16), (long)(at.Z * 4294967296.0));
        var rot = t + wt.Field("orientation")!.Value.Offset;
        BitConverter.TryWriteBytes(b.AsSpan(rot + 12), 1f);
        var scale = t + wt.Field("scale")!.Value.Offset;
        for (var i = 0; i < 3; i++) BitConverter.TryWriteBytes(b.AsSpan(scale + 4 * i), 1f);
        velocity.CopyTo(b.AsSpan(lt.Field("velocity")!.Value.Offset));
        return SpawnComponent.Of("LastTransform", b);
    }

    private static (double Fx, double Fz) ForwardXZ(EntityId entity)
    {
        var tf = World.ReadBytes(entity, "CurrentTransform");
        if (tf != null && tf.Length >= 40)
        {
            var qx = BitConverter.ToSingle(tf, 24);
            var qy = BitConverter.ToSingle(tf, 28);
            var qz = BitConverter.ToSingle(tf, 32);
            var qw = BitConverter.ToSingle(tf, 36);
            var fx = 2.0 * (qx * qz + qw * qy);
            var fz = 1.0 - 2.0 * (qx * qx + qy * qy);
            var len = Math.Sqrt(fx * fx + fz * fz);
            if (len > 1e-4) return (fx / len, fz / len);
        }
        return (0.0, 1.0);
    }

    private static EntityId FindFirstPlayer()
    {
        foreach (var p in Players.All)
            if (p.InGame && !p.Entity.IsNone && World.Position(p.Entity) is not null)
                return p.Entity;
        return EntityId.None;
    }

    private async Task WaitForPlayerAndRunAsync()
    {
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 300)
            {
                if (_autoStarted) return;
                if (Lifecycle.IsServerRunning && Spawn.WorldRunning && !FindFirstPlayer().IsNone)
                {
                    _autoStarted = true;
                    await Steps(180);  // let player/bot settle for ~3 s
                    var player = FindFirstPlayer();
                    if (!player.IsNone) await RunAutomatedTrialAsync(player);
                    return;
                }
                await Steps(30);
            }
        }
        catch (Exception ex)
        {
            Log.Info($"{Tag}: FAIL WaitForPlayerAndRunAsync threw: {ex}");
        }
    }

    private async Task RunAutomatedTrialAsync(EntityId player)
    {
        _pass = 0;
        _fail = 0;
        _overrideAmount = null;
        SubscribeHurt();
        Log.Info($"{Tag}: starting automated live trial with player {player.Value}");
        try
        {
            var dummyHandle = Blocks.Find("hitshape-dummy", "hit-shapes-lab") as CreatureHandle;
            var plainHandle = Blocks.Find("plain-dummy", "hit-shapes-lab") as CreatureHandle;
            Check(dummyHandle != null && plainHandle != null,
                "both hitshape-dummy and plain-dummy blocks compiled (run build-assets.py first if missing)");
            if (dummyHandle == null || plainHandle == null) return;

            Check(dummyHandle.HitShapes.Count == 24 && dummyHandle.AttachmentPoints.Count == 0,
                $"hitshape-dummy has 24 hit shapes and 0 attachment points (shapes={dummyHandle.HitShapes.Count})");

            if (World.Position(player) is not { } pPos)
            {
                Check(false, "player position available");
                return;
            }

            var dummyPos = new WorldPosition(pPos.X + 8.0, pPos.Y + 0.2, pPos.Z);
            var plainPos = new WorldPosition(pPos.X - 8.0, pPos.Y + 0.2, pPos.Z);
            var dummy = await dummyHandle.Spawn(dummyPos);
            await Context.Scheduler.NextTick();
            var plain = await plainHandle.Spawn(plainPos);
            await Context.Scheduler.NextTick();
            _spawned.Add(dummy);
            _spawned.Add(plain);

            // Wait until both creatures settle on the ground (spawned above terrain) and child colliders finish first_sync.
            var dummyGround = await WaitSettledAsync(dummy, dummyPos);
            var plainGround = await WaitSettledAsync(plain, plainPos);
            await Steps(20);
            Log.Info($"[{Tag}] settled dummy={dummy.Value} at ({dummyGround.X:F2},{dummyGround.Y:F2},{dummyGround.Z:F2}) " +
                     $"plain={plain.Value} at ({plainGround.X:F2},{plainGround.Y:F2},{plainGround.Z:F2})");

            // 1. Inspect parts: 24 shapes -> 24 child parts (head's sphere and box differ in HitShapeKind), initial scale 1.5, claw_r disabled.
            var parts = CreatureHitShapes.Get(dummy);
            var headParts = parts.Where(p => p.Name == "head").ToList();
            var headPart = headParts.FirstOrDefault();
            var headIds = headParts.Select(p => p.PartEntity).ToHashSet();
            var guardPart = parts.FirstOrDefault(p => p.Name == "guard");
            var clawPart = parts.FirstOrDefault(p => p.Name == "claw_r");
            var shellParts = parts.Where(p => p.Name == "shell").ToList();
            var shellIds = shellParts.Select(p => p.PartEntity).ToHashSet();
            Check(parts.Count == 24 && headPart != null && guardPart != null && clawPart != null && shellParts.Count == 3,
                $"child hit-shape parts bound (count={parts.Count}, shell={shellParts.Count})");
            if (headPart == null || guardPart == null || clawPart == null) return;

            Check(headPart.Enabled && headPart.Active && guardPart.Enabled && guardPart.Active,
                $"initially enabled shapes are active (head={headPart.Active}, guard={guardPart.Active})");
            Check(!clawPart.Enabled && !clawPart.Active,
                $"initially disabled claw_r starts inactive (enabled={clawPart.Enabled}, active={clawPart.Active})");
            Check(CreatureHitShapes.Get(plain).Count == 0, "plain-dummy has 0 custom hit shapes");

            // 1b. Child entities are internal colliders: must NOT pollute Spawn.Tracked or Creatures.Near!
            var partSet = parts.Select(p => p.PartEntity).ToHashSet();
            var trackedLeak = Spawn.Tracked.Count(t => partSet.Contains(t.Entity));
            var nearLeak = Creatures.Near(LivePos(dummy, dummyGround), 20.0).Count(e => partSet.Contains(e));
            Check(trackedLeak == 0 && nearLeak == 0,
                $"child hit-shape entities excluded from Spawn.Tracked and Creatures.Near (trackedLeak={trackedLeak}, nearLeak={nearLeak})");

            // Check child scale == 1.5 (initial scale != 1.0 propagated to CurrentTransform)
            var headTfBytes = World.ReadBytes(headPart.PartEntity, "CurrentTransform");
            var childScaleX = headTfBytes != null && headTfBytes.Length >= 52 ? BitConverter.ToSingle(headTfBytes, 40) : 0f;
            Check(MathF.Abs(childScaleX - 1.5f) < 0.05f,
                $"initial scale 1.5 propagated to child CurrentTransform (scaleX={childScaleX:F2})");

            // 2. Animation pose tracking: pause still AI (which otherwise overwrites DynamicNetworkLocomotion every step),
            //    switch to Bend state, and verify head child position moves via anim/ExportJoints!
            var headIdlePos = World.Position(headPart.PartEntity);
            var stateBefore = ActorAnimations.GraphStateOf(dummy);
            Creatures.Of(dummy).AiEnabled = false;
            await Steps(4);
            AnimationLease? bendLease = null;
            string bendInfo = "no bend state";
            if (dummyHandle.States.TryGetValue("bend", out var bendId))
            {
                var req = ActorAnimations.OverrideLocomotionStates(dummy, bendId, bendId, priority: 10);
                bendLease = req.Lease;
                bendInfo = $"ok={req.Ok} reason={req.Reason ?? "none"} bendId=0x{bendId:x8}";
            }
            await Steps(30);
            var stateDuring = ActorAnimations.GraphStateOf(dummy);
            var headBendPos = World.Position(headPart.PartEntity);
            if (bendLease != null) ActorAnimations.Release(bendLease);
            Creatures.Of(dummy).AiEnabled = true;
            await Steps(20);
            var movedDist = headIdlePos is { } a && headBendPos is { } b ? a.DistanceTo(b) : 0.0;
            Log.Info($"[{Tag}] bend check: {bendInfo} stateBefore={stateBefore} stateDuring={stateDuring} " +
                     $"idle={headIdlePos} bend={headBendPos} delta={movedDist:F3} m");
            Check(movedDist > 0.05, $"anim/ExportJoints moves child hit shape during Bend clip (delta={movedDist:F3} m)");

            // Helper: fire a REAL Jolt physics carrier explosion (ExactRadius = false, no crater) owned by player.
            // Using real Jolt colliders exercises ServerToggleState=0 removal AND parent Combat collider stripping.
            async Task<(List<EntityHurtEvent> Hurts, List<EntityKnockbackEvent> Kbs, List<EntityDamagedEvent> Dmg, int HealthDelta)>
                FireBlastAsync(EntityId target, WorldPosition at, float radius, ExplosionLook look, int bluntDamage = 100)
            {
                var before = Combat.GetHealth(target)?.Current ?? 0;
                _hurts.Clear();
                _kbs.Clear();
                _damaged.Clear();
                var res = await Explosions.Explode(at, new ExplosionSpec
                {
                    Owner = player,
                    Radius = radius,
                    ExactRadius = false,
                    Damage = new DamageSetup { Blunt = bluntDamage },
                    Look = look,
                    Reaction = HitReaction.Medium,
                    PushBack = PushBack.Small,
                });
                await Context.Scheduler.NextTick();
                await Steps(12);
                var after = Combat.GetHealth(target)?.Current ?? 0;
                Log.Info($"[{Tag}] blast target={target.Value} at=({at.X:F2},{at.Y:F2},{at.Z:F2}) look={look} r={radius:F1} " +
                         $"exploded={res.Exploded} carrier={res.Carrier} hurts={_hurts.Count(h => h.Target == target)} dmg={_damaged.Count(d => d.RootTarget == target || d.Target == target)} hp={before}->{after}");
                return (
                    _hurts.Where(h => h.Target == target).ToList(),
                    _kbs.Where(k => k.Target == target).ToList(),
                    _damaged.Where(d => d.RootTarget == target || d.Target == target).ToList(),
                    before - after);
            }

            // 3. Baseline plain creature (no hitShapes): HitShapeName null, factor 1.0, part == plain
            var plainNow = LivePos(plain, plainGround);
            var plainHit = await FireBlastAsync(plain, plainNow with { Y = plainNow.Y + 1.2 }, 2.6f, ExplosionLook.Fireball, 100);
            var baseDmg = plainHit.Dmg.FirstOrDefault()?.Amount ?? 0;
            Check(plainHit.Hurts.Count == 1 && plainHit.Dmg.Count == 1 && baseDmg > 0 &&
                  plainHit.Hurts[0].Part == plain &&
                  plainHit.Hurts[0].HitShapeName == null && plainHit.Hurts[0].HitShapeDamageFactor == 1f &&
                  plainHit.Dmg[0].HitShapeName == null && plainHit.Dmg[0].HitShapeDamageFactor == 1f,
                $"plain-dummy baseline unchanged (amt={baseDmg}, part={plainHit.Hurts.FirstOrDefault()?.Part.Value}, hurts={plainHit.Hurts.Count}, dmg={plainHit.Dmg.Count})");

            // 4a. Overlapping Jolt blast across whole hitshape-dummy: single hit (NO double damage!), head (2.0x) wins!
            var dummyNow = LivePos(dummy, dummyGround);
            var multiHit = await FireBlastAsync(dummy, dummyNow with { Y = dummyNow.Y + 1.5 }, 5.0f, ExplosionLook.Fireball, 100);
            var headAmt = multiHit.Dmg.FirstOrDefault()?.Amount ?? 0;
            Check(multiHit.Hurts.Count == 1 && multiHit.Dmg.Count == 1 &&
                  headIds.Contains(multiHit.Hurts[0].Part) &&
                  multiHit.Hurts[0].HitShapeName == "head" && MathF.Abs(multiHit.Hurts[0].HitShapeDamageFactor - 2.0f) < 0.01f &&
                  multiHit.Dmg[0].HitShapeName == "head" && MathF.Abs(multiHit.Dmg[0].HitShapeDamageFactor - 2.0f) < 0.01f &&
                  baseDmg > 0 && Math.Abs(headAmt - baseDmg * 2) <= 2,
                $"multi-part blast deduplicates to 1 hit on head 2.0x (amt={headAmt}, base={baseDmg}, part={multiHit.Hurts.FirstOrDefault()?.Part.Value}, hurts={multiHit.Hurts.Count}, dmg={multiHit.Dmg.Count})");
            Check(multiHit.Kbs.Any(k => headIds.Contains(k.Part) && k.HitShapeName == "head" && MathF.Abs(k.HitShapeDamageFactor - 2.0f) < 0.01f),
                $"EntityKnockbackEvent carries HitShapeName=head, factor=2.0 (kbs={multiHit.Kbs.Count})");

            // 4b. Multi-part hook override (equalizes group members): Damaged MUST still report leader "head"!
            _overrideAmount = 123;
            dummyNow = LivePos(dummy, dummyGround);
            var overrideMulti = await FireBlastAsync(dummy, dummyNow with { Y = dummyNow.Y + 1.5 }, 5.0f, ExplosionLook.Fireball, 100);
            _overrideAmount = null;
            Check(overrideMulti.Dmg.Count == 1 && overrideMulti.Dmg[0].Amount == 123 &&
                  overrideMulti.Dmg[0].HitShapeName == "head" && MathF.Abs(overrideMulti.Dmg[0].HitShapeDamageFactor - 2.0f) < 0.01f,
                $"multi-part hook override preserves leader head on EntityDamagedEvent (amt={overrideMulti.Dmg.FirstOrDefault()?.Amount}, shape={overrideMulti.Dmg.FirstOrDefault()?.HitShapeName})");

            // 4c. Toggle everything except "shell" off -> hit shell (0.25x)!
            var allNames = parts.Select(p => p.Name).Where(n => !string.IsNullOrEmpty(n)).Distinct().ToList();
            foreach (var nm in allNames)
                if (nm != "shell") CreatureHitShapes.SetEnabled(dummy, nm!, false);
            await Steps(6);
            var shellPos = LivePos(shellParts[0].PartEntity, LivePos(dummy, dummyGround));
            var shellHit = await FireBlastAsync(dummy, shellPos, 1.0f, ExplosionLook.IceBolt, 100);
            var shellAmt = shellHit.Dmg.FirstOrDefault()?.Amount ?? 0;
            Check(shellHit.Hurts.Count == 1 && shellHit.Dmg.Count == 1 &&
                  shellIds.Contains(shellHit.Hurts[0].Part) &&
                  shellHit.Hurts[0].HitShapeName == "shell" && MathF.Abs(shellHit.Hurts[0].HitShapeDamageFactor - 0.25f) < 0.01f &&
                  shellHit.Dmg[0].HitShapeName == "shell" && MathF.Abs(shellHit.Dmg[0].HitShapeDamageFactor - 0.25f) < 0.01f &&
                  baseDmg > 0 && Math.Abs(shellAmt - Math.Round(baseDmg * 0.25)) <= 2,
                $"shell hit scales to 0.25x (amt={shellAmt}, expected~{Math.Round(baseDmg * 0.25)}, part={shellHit.Hurts.FirstOrDefault()?.Part.Value})");

            // 5. 0.0x damageFactor: isolate "guard" (0.0x)
            var shellMatched = CreatureHitShapes.SetEnabled(dummy, "shell", false);
            CreatureHitShapes.SetEnabled(dummy, "guard", true);
            await Steps(6);
            Check(shellMatched == 3 && CreatureHitShapes.IsEnabled(dummy, "shell") == false,
                $"shared name 'shell' disabled all 3 parts (matched={shellMatched})");

            // 5a. Without EntityHurtEvent hook: 0x deals 0 damage!
            UnsubscribeHurt();
            await Steps(4);
            var guardPos = LivePos(guardPart.PartEntity, LivePos(dummy, dummyGround));
            var zeroNoHook = await FireBlastAsync(dummy, guardPos, 1.0f, ExplosionLook.IceBolt, 100);
            Check(zeroNoHook.HealthDelta == 0 && zeroNoHook.Dmg.Count == 0,
                $"0.0x damageFactor without EntityHurtEvent hook deals 0 damage (delta={zeroNoHook.HealthDelta}, dmg={zeroNoHook.Dmg.Count})");

            // 5b. With EntityHurtEvent hook: fires with OriginalAmount=0, override to 17 lands!
            SubscribeHurt();
            await Steps(4);
            _overrideAmount = 17;
            guardPos = LivePos(guardPart.PartEntity, LivePos(dummy, dummyGround));
            var zeroWithHook = await FireBlastAsync(dummy, guardPos, 1.0f, ExplosionLook.IceBolt, 100);
            _overrideAmount = null;
            Check(zeroWithHook.Hurts.Count == 1 && zeroWithHook.Hurts[0].Part == guardPart.PartEntity &&
                  zeroWithHook.Hurts[0].HitShapeName == "guard" &&
                  zeroWithHook.Hurts[0].HitShapeDamageFactor == 0f && zeroWithHook.Hurts[0].OriginalAmount == 0 &&
                  zeroWithHook.Dmg.Count == 1 && zeroWithHook.Dmg[0].Amount == 17 &&
                  zeroWithHook.Dmg[0].HitShapeName == "guard",
                $"0.0x with EntityHurtEvent hook fires (orig=0, part={zeroWithHook.Hurts.FirstOrDefault()?.Part.Value}) and honors override -> 17 (hurts={zeroWithHook.Hurts.Count}, dmg={zeroWithHook.Dmg.FirstOrDefault()?.Amount})");

            // 5c. Disabling guard (all shapes now disabled) and firing the SAME 5.0 m Jolt Fireball directly at dummy's
            //     live position where Tests 4a/4b landed: 0 hits proves ServerToggleState=0 removes child Jolt colliders
            //     AND parent root Combat collider was really stripped!
            CreatureHitShapes.SetEnabled(dummy, "guard", false);
            await Steps(6);
            dummyNow = LivePos(dummy, dummyGround);
            var allOffHit = await FireBlastAsync(dummy, dummyNow with { Y = dummyNow.Y + 1.5 }, 5.0f, ExplosionLook.Fireball, 100);
            Check(allOffHit.Hurts.Count == 0 && allOffHit.Dmg.Count == 0 && allOffHit.HealthDelta == 0,
                $"disabling all hit shapes yields 0 hits at live dummy pos and proves parent root Combat collider was stripped (hurts={allOffHit.Hurts.Count}, delta={allOffHit.HealthDelta})");

            // 6. Enable initially-disabled claw_r -> active and hittable (0.0x shape still raises HURT!)
            var clawMatched = CreatureHitShapes.SetEnabled(dummy, "claw_r", true);
            await Steps(6);
            var clawState = CreatureHitShapes.Get(dummy).First(p => p.Name == "claw_r");
            var clawHit = await FireBlastAsync(dummy, LivePos(clawPart.PartEntity, dummyNow), 1.0f, ExplosionLook.IceBolt, 100);
            Check(clawMatched == 1 && clawState.Enabled && clawState.Active &&
                  clawHit.Hurts.Count == 1 && clawHit.Hurts[0].Part == clawPart.PartEntity && clawHit.Hurts[0].HitShapeName == "claw_r",
                $"initially disabled claw_r enabled at runtime and hittable (active={clawState.Active}, hurts={clawHit.Hurts.Count})");

            // 7. Runtime scale change (1.5 -> 2.5) + same-step toggle-off ("claw_r" OFF, "head" ON):
            //    toggle-off MUST win and stay OFF, while head rebuilds at scale 2.5, higher Y, and takes a hit!
            CreatureHitShapes.SetEnabled(dummy, "head", true);
            await Steps(6);
            var headYAt15 = World.Position(headPart.PartEntity)?.Y ?? 0.0;
            Creatures.Of(dummy).Scale = 2.5f;
            CreatureHitShapes.SetEnabled(dummy, "claw_r", false);  // same step as scale change!
            await Steps(12);
            var afterScale = CreatureHitShapes.Get(dummy);
            var headAfter = afterScale.First(p => p.Name == "head");
            var clawAfter = afterScale.First(p => p.Name == "claw_r");
            var headAfterPos = World.Position(headPart.PartEntity);
            var headYAt25 = headAfterPos?.Y ?? 0.0;
            var headAfterTf = World.ReadBytes(headPart.PartEntity, "CurrentTransform");
            var headScale25 = headAfterTf != null && headAfterTf.Length >= 52 ? BitConverter.ToSingle(headAfterTf, 40) : 0f;
            var scaledHit = await FireBlastAsync(dummy, headAfterPos ?? LivePos(dummy, dummyGround), 1.0f, ExplosionLook.IceBolt, 100);
            Check(headAfter.Enabled && headAfter.Active && headYAt25 > headYAt15 + 0.5 && MathF.Abs(headScale25 - 2.5f) < 0.05f &&
                  scaledHit.Hurts.Count == 1 && headIds.Contains(scaledHit.Hurts[0].Part) && scaledHit.Hurts[0].HitShapeName == "head",
                $"runtime scale 1.5 -> 2.5 rebuilt head at scale {headScale25:F2}, Y {headYAt15:F2} -> {headYAt25:F2}, and kept it hittable (hurts={scaledHit.Hurts.Count})");
            Check(!clawAfter.Enabled && !clawAfter.Active,
                $"same-step toggle-off during scale change won and stayed OFF (enabled={clawAfter.Enabled}, active={clawAfter.Active})");

            // Top off dummy's health before projectile and melee checks so it stays alive through tests 8-10.
            if (Combat.GetHealth(dummy) is { Max: > 0 } hpDummy) Combat.SetHealth(dummy, hpDummy.Max);
            await Steps(3);

            // 7b. Real arrow projectile (Projectile_Player_ArrowT2_Bone) flying into head (2.0x):
            {
                var bow = Items.Lookup("Weapon_T1_2H_Bow_01")?.Id ?? ItemId.None;
                var arrow = Items.Lookup("Ammo_T1_Arrow_Flint_lvl5")?.Id ?? ItemId.None;
                var targetHeadPos = LivePos(headPart.PartEntity, LivePos(dummy, dummyGround));
                var arrowStart = targetHeadPos with { X = targetHeadPos.X + 2.5 };
                var vel = new byte[12];
                BitConverter.TryWriteBytes(vel.AsSpan(0), -35f);
                var castSize = GameTypes.Find("keen::ecs::CastColliderShape")?.Size ?? 0;
                _hurts.Clear();
                _kbs.Clear();
                _damaged.Clear();
                if (!bow.IsNone && !arrow.IsNone && castSize > 0)
                {
                    _ = await Abilities.RunImpact("Projectile_Player_ArrowT2_Bone", arrowStart, new ImpactOptions
                    {
                        Root = player,
                        Components =
                        [
                            BuildItemConfig(bow, arrow),
                            SpawnComponent.Of("Velocity", vel),
                            SpawnComponent.Of("CastColliderShape", new byte[castSize]),
                            BuildLastTransform(arrowStart, vel),
                        ],
                    });
                    await Context.Scheduler.NextTick();
                    await Steps(25);
                }
                var arrowHurts = _hurts.Where(h => h.Target == dummy).ToList();
                var arrowDmg = _damaged.Where(d => d.RootTarget == dummy || d.Target == dummy).ToList();
                Check(arrowHurts.Count >= 1 && arrowDmg.Count >= 1 &&
                      headIds.Contains(arrowHurts[0].Part) &&
                      arrowHurts[0].HitShapeName == "head" && MathF.Abs(arrowHurts[0].HitShapeDamageFactor - 2.0f) < 0.01f &&
                      arrowDmg[0].HitShapeName == "head" && arrowDmg[0].Amount > 0,
                    $"arrow projectile hit reports head 2.0x (hurts={arrowHurts.Count}, dmg={arrowDmg.FirstOrDefault()?.Amount}, part={arrowHurts.FirstOrDefault()?.Part.Value}, shape={arrowHurts.FirstOrDefault()?.HitShapeName ?? "<none>"})");
            }

            // 7c. Real melee attack (unarmed fist chain) hitting shell (0.25x):
            {
                // Ensure labbot reports fromClientIsReadyForGameplay = 1 so melee attack impacts activate cleanly.
                try
                {
#pragma warning disable KILNX001
                    var bot = LabBots.All().FirstOrDefault(b => b.Entity == player && b.Phase == LabBotPhase.InGame);
                    if (bot != null) LabBots.SetReady(bot.Id, true);
#pragma warning restore KILNX001
                }
                catch (Exception ex)
                {
                    Log.Info($"[{Tag}] LabBots.SetReady skipped: {ex.Message}");
                }
                // The game says a player is ready only once the voxel tiles around them are there: seconds, not steps.
                for (var i = 0; i < 1200 && !PlayerStates.Is(player, PlayerStateId.IsReadyForGameplay); i++) await Steps(1);

                // Scale dummy to 1.0 so its Solid capsule (r=0.45 m) does not push the player out of unarmed fist reach.
                Creatures.Of(dummy).Scale = 1.0f;
                CreatureHitShapes.SetEnabled(dummy, "head", false);
                CreatureHitShapes.SetEnabled(dummy, "shell", true);
                await Steps(12);
                // Once it is ready the game puts the bot back where it joined and lets it fall to the ground there, whatever
                // moved it before: the dummy goes to the bot, not the bot to the dummy. The plain dummy, which walks up to
                // the bot, would catch the swings.
                _ = await Combat.Kill(plain, player);
                await Steps(20);
                for (var i = 0; i < 200 && LivePos(player, pPos).Y > pPos.Y - 0.5; i++) await Steps(1);
                var standPos = await WaitSettledAsync(player, pPos);
                var (fx, fz) = ForwardXZ(player);
                var dMelee = new WorldPosition(standPos.X + fx * 0.95, standPos.Y, standPos.Z + fz * 0.95);
                _ = await Teleport.To(dummy, dMelee);
                await Context.Scheduler.NextTick();
                await Steps(8);
                var pAfterTp = LivePos(player, standPos);
                var dAfterTp = LivePos(dummy, dMelee);
                var shellPosNow = LivePos(shellParts[0].PartEntity, dAfterTp);
                Log.Info($"[{Tag}] melee setup: ready={PlayerStates.Is(player, PlayerStateId.IsReadyForGameplay)} " +
                         $"player=({pAfterTp.X:F2},{pAfterTp.Y:F2},{pAfterTp.Z:F2}) dummy=({dAfterTp.X:F2},{dAfterTp.Y:F2},{dAfterTp.Z:F2}) " +
                         $"shell=({shellPosNow.X:F2},{shellPosNow.Y:F2},{shellPosNow.Z:F2}) dist={pAfterTp.DistanceTo(dAfterTp):F2} fwd=({fx:F2},{fz:F2})");
                _hurts.Clear();
                _kbs.Clear();
                _damaged.Clear();
                // Attack_Player_Unarmed_Fists_LightChain01 (1.68 s; melee sequence needs no keep-alive or weapon item)
                var played = false;
                var swings = 0;
                for (; swings < 3 && !_hurts.Any(h => h.Target == dummy); swings++)
                {
                    played |= Abilities.PlaySequence(player, new Guid("06cb777d-8ee2-4e2c-bb2b-c5626cc01b9e"));
                    await Steps(110);
                }
                var meleeHurts = _hurts.Where(h => h.Target == dummy).ToList();
                var meleeDmg = _damaged.Where(d => d.RootTarget == dummy || d.Target == dummy).ToList();
                // A swing that reaches nothing says nothing about the part it would have hit.
                if (meleeHurts.Count == 0)
                    Check(false, $"the bot's fist swings hit nothing (played={played}, swings={swings})");
                else
                    Check(played && meleeHurts.Count >= 1 && meleeDmg.Count >= 1 &&
                      shellIds.Contains(meleeHurts[0].Part) &&
                      meleeHurts[0].HitShapeName == "shell" && MathF.Abs(meleeHurts[0].HitShapeDamageFactor - 0.25f) < 0.01f &&
                      meleeDmg[0].HitShapeName == "shell" && meleeDmg[0].Amount > 0,
                    $"melee fist swing reports shell 0.25x (played={played}, hurts={meleeHurts.Count}, dmg={meleeDmg.FirstOrDefault()?.Amount}, part={meleeHurts.FirstOrDefault()?.Part.Value}, shape={meleeHurts.FirstOrDefault()?.HitShapeName ?? "<none>"})");
                Creatures.Of(dummy).Scale = 1.5f;
                CreatureHitShapes.SetEnabled(dummy, "head", true);
                await Steps(8);
            }

            // 8. Faction / Taming live sync: switch dummy to PlayerAlly -> children get PlayerAlly & player blast spares it!
            Creatures.Of(dummy).Faction = Faction.PlayerAlly;
            await Steps(10);
            var childFac = World.ReadBytes(headPart.PartEntity, "Faction");
            var parentFac = World.ReadBytes(dummy, "Faction");
            var facSynced = childFac != null && parentFac != null && childFac.Length >= 1 && parentFac.Length >= 1 && childFac[0] == parentFac[0];
            var tamedHit = await FireBlastAsync(dummy, LivePos(headPart.PartEntity, LivePos(dummy, dummyGround)), 1.0f, ExplosionLook.IceBolt, 100);
            Check(facSynced && tamedHit.Hurts.Count == 0 && tamedHit.HealthDelta == 0,
                $"taming/faction change synced to child colliders and spared player blast (facMatch={facSynced}, hurts={tamedHit.Hurts.Count})");
            Creatures.Of(dummy).Faction = Faction.Vukah;
            await Steps(6);

            // 9. Teleport: move dummy +30 m X -> child follows!
            var tpBase = LivePos(dummy, dummyGround);
            var tpDest = tpBase with { X = tpBase.X + 30.0 };
            _ = await Teleport.To(dummy, tpDest);
            await Context.Scheduler.NextTick();
            await Steps(10);
            var headAfterTp = World.Position(headPart.PartEntity);
            Check(headAfterTp is { } tp && Math.Abs(tp.X - tpDest.X) < 3.0,
                $"teleport moved child hit shapes with parent (headX={headAfterTp?.X:F1}, targetX={tpDest.X:F1})");

            // 10. Death cleanup: kill dummy -> all child entities despawn and CreatureHitShapes.Get empties!
            var partIds = parts.Select(p => p.PartEntity).ToList();
            _ = await Combat.Kill(dummy, player);
            await Context.Scheduler.NextTick();
            await Steps(30);
            var leftovers = partIds.Count(id => World.Exists(id));
            var afterDeath = CreatureHitShapes.Get(dummy);
            Check(leftovers == 0 && afterDeath.Count == 0,
                $"killing parent removed all child hit-shape entities and cleared binding (leftovers={leftovers}, bound={afterDeath.Count})");
        }
        catch (Exception ex)
        {
            Check(false, $"exception during automated trial: {ex}");
        }
        finally
        {
            _overrideAmount = null;
            SubscribeHurt();
            CleanupSpawned();
            Log.Info($"{Tag} done: {_pass} PASS, {_fail} FAIL");
        }
    }

    private void CleanupSpawned()
    {
        foreach (var e in _spawned)
            try { if (World.Exists(e)) Spawn.Destroy(e); } catch { }
        _spawned.Clear();
    }

    private void OnCommand(CommandContext ctx)
    {
        var args = ctx.Args;
        if (args.Count == 0)
        {
            ctx.Reply("Usage: /hitshapes run | inspect <id> | toggle <id> <name> <on|off> | state <id> <name> | scale <id> <factor> | override <amount|off>");
            return;
        }
        switch (args[0].ToLowerInvariant())
        {
            case "run":
            {
                var p = ctx.Source.IsPlayer && !ctx.Source.Player.IsNone ? ctx.Source.Player : FindFirstPlayer();
                if (p.IsNone) { ctx.Reply("no in-game player available"); return; }
                _autoStarted = true;
                _ = RunAutomatedTrialAsync(p);
                ctx.Reply($"running automated hit-shapes trial with player {p.Value}...");
                break;
            }
            case "inspect" when args.Count >= 2 && uint.TryParse(args[1], out var id):
            {
                var parts = CreatureHitShapes.Get(new EntityId(id));
                ctx.Reply($"Entity {id}: {parts.Count} hit shape part(s)");
                foreach (var p in parts)
                    Log.Info($"[{Tag}] PART parent={id} part={p.PartEntity.Value} joint={p.Joint ?? $"#{p.JointIndex}"} " +
                             $"name={p.Name ?? "<unnamed>"} factor={p.DamageFactor:F2} enabled={p.Enabled} active={p.Active}");
                break;
            }
            case "toggle" when args.Count >= 4 && uint.TryParse(args[1], out var id):
            {
                var on = args[3].Equals("on", StringComparison.OrdinalIgnoreCase) || args[3] == "1" || args[3].Equals("true", StringComparison.OrdinalIgnoreCase);
                var n = Creatures.Of(new EntityId(id)).SetHitShapeEnabled(args[2], on);
                var now = Creatures.Of(new EntityId(id)).IsHitShapeEnabled(args[2]);
                var msg = $"toggle entity={id} name={args[2]} -> matched={n} now={now}";
                Log.Info($"[{Tag}] {msg}");
                ctx.Reply(msg);
                break;
            }
            case "state" when args.Count >= 3 && uint.TryParse(args[1], out var id):
            {
                var now = Creatures.Of(new EntityId(id)).IsHitShapeEnabled(args[2]);
                ctx.Reply($"state entity={id} name={args[2]} -> {(now is { } b ? b.ToString() : "none")}");
                break;
            }
            case "scale" when args.Count >= 3 && uint.TryParse(args[1], out var id) && float.TryParse(args[2], out var scale):
            {
                Creatures.Of(new EntityId(id)).Scale = scale;
                var msg = $"scale entity={id} -> {scale:F2}";
                Log.Info($"[{Tag}] {msg}");
                ctx.Reply(msg);
                break;
            }
            case "override" when args.Count >= 2:
            {
                if (args[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                {
                    _overrideAmount = null;
                    ctx.Reply("hurt amount override off");
                }
                else if (int.TryParse(args[1], out var amt) && amt >= 0)
                {
                    _overrideAmount = amt;
                    ctx.Reply($"hurt amount override = {amt}");
                }
                break;
            }
            default:
                ctx.Reply("Unknown /hitshapes subcommand");
                break;
        }
    }
}
