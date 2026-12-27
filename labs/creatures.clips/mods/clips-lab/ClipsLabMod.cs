// SPDX-License-Identifier: MIT
// Lab probe for:
//   1. Part of a clip: a player pose (PlayerAnimPose From/To/Speed) and a creature's timed state (ActorAnimations.DefineSequencePart).
//   2. ActorAnimations.TimeOf against the server's clock (+ ScreenTimeOf Unavailable, + destroyed entity NoCreature).
//   3. A creature animation forestalled by a game action before being shown waits and plays afterwards.
//   4. A mod's own changed copy of a game effect (ResourceCopyBlock / ResourceCopies / Vfx.PlayAt).
// Lines: "BOOT_READBACK|POSE_PART|CLIP_TIME|CREATURE_PART|FORESTALLED|EFFECT_COPY|AFTER_DESTROY|DONE|FAILED ...". Judges nothing.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace ClipsLab;

public sealed class ClipsLabMod : Mod
{
    private const string Townsfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb";
    private const string Slash = "b198a7fe-6893-47a9-84d9-4a39518513d1";
    private const string Guard = "263941ec-3361-42b0-96e2-35a29f22224b";
    private const string Parry = "199d1e7e-41b3-4888-b83f-5d2ce1b0b2da";
    private const string DragonFire = "129ddc47-de2b-485d-88fb-79a861718878";
    private const string LikeAttack = "SM_Attack_Sword_Shield_FullBody/Attack_Sword_Shield_01";
    private static readonly (double X, double Z)[] Round = [(2, 0), (-2, 0), (0, 8), (2, 8), (-2, 8), (0, 3), (0, -3)];

    private void Say(string kind, JsonObject data) => Log.Info($"{kind} {data.ToJsonString()}");

    public override void OnBoot(BootContext boot)
    {
        var id = Context.Info.Id;

        // 1a. Player pose playing part of a clip.
        var poseRes = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("part-pose")
        {
            Clip = Guard,
            From = 0.15f,
            To = 0.55f,
            Speed = 0.5f,
            Loop = false,
            Villagers = true,
        });
        Log.Info($"BOOT part-pose: {poseRes.Status} {poseRes.Reason}");

        // 1b. Creature timed state + sequence part (DefineSequencePart on villager timed pose).
        var stateRes = PlayerAnimStates.DefinePlayerPose(boot, new PlayerAnimPose("v-part-state")
        {
            Clip = Parry,
            Timed = true,
            Villagers = true,
        });
        Log.Info($"BOOT v-part-state: {stateRes.Status} {stateRes.Reason}");
        var seqPartOk = ActorAnimations.DefineSequencePart(boot, "v-part-seq",
            PlayerAnimStates.GuidOf(id, "v-part-state"),
            TimeSpan.FromSeconds(2.5),
            new AnimationClipPart(Guid.Parse(Parry), 0.1f, 0.5f, 0.5f, Loop: false));
        Log.Info($"BOOT v-part-seq: {seqPartOk}");

        // 3. Sequences for the forestalled animation check.
        var afterState = PlayerAnimStates.Define(new("after-game", Slash, LikeAttack) { Villagers = true });
        Log.Info($"BOOT after-game: {afterState.Status} {afterState.Reason}");
        var afterGuid = PlayerAnimStates.GuidOf(id, "after-game");
        ActorAnimations.DefineSequence(boot, "cl-after", afterGuid, TimeSpan.FromSeconds(1.2));
        ActorAnimations.DefineSequence(boot, "cl-busy", afterGuid, TimeSpan.FromSeconds(2.0));

        // 4. Mod's own changed copy of a game VFX resource.
        BootDefinitions.For(boot).Define("lab-dragon-fire", new ResourceCopyBlock
        {
            Resource = Guid.Parse(DragonFire),
            Type = ResourceCopies.VfxType,
            Set = { ["particles[25].maxCount"] = 64 },
        });
    }

    public override void OnLoad() => Commands.Register("cl", ctx =>
    {
        if (!ctx.Source.IsPlayer) { ctx.Reply("for a player"); return; }
        _ = Run(ctx.Source.Player);
        ctx.Reply("started");
    }, CommandPermission.Everyone, "run", "lab: clip parts, TimeOf, forestalled animation, effect copy");

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private static string OwnAction(EntityId e)
    {
        if (Reflected.Component(e, "Actor") is not { } actor) return "";
        var flags = $"{actor["currentAction.playbackContext.state"]}";
        var number = actor["sequenceRuntimeId.sequenceId"] is ReflectedValue whole
            ? Convert.ToHexString(whole.Bytes)
            : $"{actor["sequenceRuntimeId.sequenceId"]}";
        return number.Trim('0').Length > 0 && flags is not ("" or "0") ? $"{number} ({flags})" : "";
    }

    private static uint StateNow(EntityId e)
    {
        try { return ActorAnimations.GraphStateOf(e) is { } s ? Convert.ToUInt32(s) : 0; }
        catch (Exception) { return 0; }
    }

    private async Task<EntityId> StandVillager(WorldPosition home)
    {
        List<string> gone = [];
        foreach (var (x, z) in Round)
        {
            var at = home with { X = home.X + x, Z = home.Z + z };
            var e = await Spawn.Entity(new Guid(Townsfolk), at, 0, new SpawnOptions { Tag = "clips-lab", Flags = SpawnFlags.Transient });
            Villagers.Of(e)?.Stay();
            await Steps(60);
            var p = World.Exists(e) ? World.Position(e) : null;
            if (p is { } now && at.DistanceTo(now) < 3) return e;
            gone.Add(p is { } far ? string.Create(CultureInfo.InvariantCulture, $"by {far.X - at.X:0.0} {far.Y - at.Y:0.0} {far.Z - at.Z:0.0}") : "gone");
            if (p is not null) Spawn.Destroy(e);
        }
        throw new InvalidOperationException($"no place beside the player holds a townsfolk: {string.Join(", ", gone)}");
    }

    // A townsfolk may begin an action of its own that loops, and a mod's animation waits for as long as that goes on (Play says so). What
    // these probes ask needs one that does nothing, so a busy one makes room for another.
    private int _taken;
    private async Task<EntityId> FreeVillager(EntityId now, WorldPosition home)
    {
        for (var turn = 0; turn < 6; turn++)
        {
            for (int step = 0, still = 0; step < 240 && still < 20; step++)
            {
                await Steps(1);
                still = OwnAction(now).Length > 0 ? 0 : still + 1;
                if (still == 20) return now;
            }
            Log.Info($"BUSY villager {now.Value}: {OwnAction(now)}");
            Spawn.Destroy(now);
            _taken++;
            await Steps(10);
            now = await StandVillager(home);
        }
        return now;
    }

    private async Task WaitFree(EntityId e, int maxSteps = 600)
    {
        for (var i = 0; i < maxSteps && OwnAction(e).Length > 0; i++) await Steps(1);
    }

    private async Task Run(EntityId bot)
    {
        var villager = EntityId.None;
        try
        {
            var id = Context.Info.Id;
            var botPos = World.Position(bot) ?? throw new InvalidOperationException("bot has no position");

            // ---- Readback of boot definitions ----
            var poseInfo = PlayerAnimStates.Find(id, "part-pose");
            var seqInfo = ActorAnimations.FindSequence(id, "v-part-seq");
            Say("BOOT_READBACK", new JsonObject
            {
                ["pose_status"] = poseInfo?.Status.ToString(),
                ["pose_villager_status"] = poseInfo?.VillagerStatus.ToString(),
                ["pose_from"] = poseInfo is not null ? Math.Round(poseInfo.From, 3) : null,
                ["pose_to"] = poseInfo?.To is { } pt ? Math.Round(pt, 3) : null,
                ["pose_speed"] = poseInfo is not null ? Math.Round(poseInfo.Speed, 3) : null,
                ["pose_loop"] = poseInfo?.Loop,
                ["pose_timed"] = poseInfo?.Timed,
                ["seq_found"] = seqInfo is not null,
                ["seq_timed"] = seqInfo?.Timed,
                ["seq_served"] = seqInfo?.Served,
                ["seq_part_clip"] = seqInfo?.Part?.Clip.ToString(),
                ["seq_part_from"] = seqInfo?.Part is { } sp1 ? Math.Round(sp1.From, 3) : null,
                ["seq_part_to"] = seqInfo?.Part?.To is { } sp2 ? Math.Round(sp2, 3) : null,
                ["seq_part_speed"] = seqInfo?.Part is { } sp3 ? Math.Round(sp3.Speed, 3) : null,
                ["seq_part_loop"] = seqInfo?.Part?.Loop,
            });

            // ---- 1a. Player pose part playback ----
            await WaitFree(bot, 180);
            await ProbePosePart(bot, poseInfo?.Id ?? 0u);

            // ---- Spawn townsfolk for creature checks ----
            villager = await StandVillager(botPos);
            await WaitFree(villager);

            // ---- 2. ActorAnimations.TimeOf against server clock ----
            await ProbeClipTime(villager);

            // ---- 1b. Creature timed sequence part playback ----
            for (var turn = 1; ; turn++)
            {
                villager = await FreeVillager(villager, botPos);
                if (await ProbeCreaturePart(villager, PlayerAnimStates.IdOf(PlayerAnimStates.GuidOf(id, "v-part-state")), "v-part-seq", "CREATURE_PART", turn == 4)) break;
                if (turn == 4) break;
                Spawn.Destroy(villager);
                await Steps(10);
                villager = await StandVillager(botPos);
            }

            // ---- 3. Forestalled animation waits then plays ----
            for (var turn = 1; ; turn++)
            {
                villager = await FreeVillager(villager, botPos);
                if (await ProbeForestalled(villager, id, turn == 4) || turn == 4) break;
                Spawn.Destroy(villager);
                await Steps(10);
                villager = await StandVillager(botPos);
            }

            // ---- 4. Effect copy readback and Vfx.PlayAt ----
            await ProbeEffectCopy(botPos, id);

            // ---- Destroy villager and check TimeOf -> NoCreature ----
            var destroyedId = villager;
            Spawn.Destroy(destroyedId);
            villager = EntityId.None;
            await Steps(15);
            var afterDestroy = ActorAnimations.TimeOf(destroyedId);
            Say("AFTER_DESTROY", new JsonObject
            {
                ["entity"] = destroyedId.Value,
                ["status"] = afterDestroy.Status.ToString(),
            });
            Log.Info("DONE");
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Say("FAILED", new JsonObject { ["why"] = $"{e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}" });
        }
        finally
        {
            if (!villager.IsNone && World.Exists(villager)) Spawn.Destroy(villager);
        }
    }

    private async Task ProbePosePart(EntityId bot, uint poseStateId)
    {
        var actionBefore = OwnAction(bot);
        var req = PlayerAnimStates.RequestPose(bot, "part-pose");
        var reachedPlaying = false;
        var matched = 0;
        double minSec = double.MaxValue, maxSec = -1;
        float? clipLen = null;
        int known = 0;
        if (req.Lease is { } lease)
        {
            for (var i = 0; i < 120; i++)
            {
                await Steps(1);
                if (lease.Status == AnimationPlaybackStatus.Playing)
                {
                    reachedPlaying = true;
                    if (poseStateId != 0 && StateNow(bot) == poseStateId) matched++;
                    var t = ActorAnimations.TimeOf(bot);
                    if (t.Known && t.Seconds is { } sec)
                    {
                        known++;
                        clipLen ??= t.Length;
                        minSec = Math.Min(minSec, sec);
                        maxSec = Math.Max(maxSec, sec);
                    }
                }
            }
            ActorAnimations.Release(lease);
            await Steps(15);
        }
        Say("POSE_PART", new JsonObject
        {
            ["ok"] = req.Ok,
            ["reason"] = req.Reason,
            ["reached_playing"] = reachedPlaying,
            ["matched_steps"] = matched,
            ["action_before"] = actionBefore,
            ["known_samples"] = known,
            ["clip_length"] = clipLen is { } cl ? Math.Round(cl, 3) : null,
            ["min_seconds"] = minSec < double.MaxValue ? Math.Round(minSec, 3) : null,
            ["max_seconds"] = maxSec >= 0 ? Math.Round(maxSec, 3) : null,
        });
    }

    private async Task ProbeClipTime(EntityId villager)
    {
        var sw = Stopwatch.StartNew();
        int samples = 0, known = 0;
        var shares = new HashSet<int>();
        var ratios = new List<double>();
        float? length = null;
        uint prevNode = 0;
        float? prevSec = null;
        double prevClock = 0;

        for (var i = 0; i < 90; i++)
        {
            await Steps(1);
            var t = ActorAnimations.TimeOf(villager);
            var now = sw.Elapsed.TotalSeconds;
            samples++;
            if (t.Known)
            {
                known++;
                length ??= t.Length;
                shares.Add((int)Math.Round(t.Share * 1000));
                if (!t.Fading && t.Node != 0 && t.Node == prevNode && t.Seconds is { } sec && prevSec is { } pSec)
                {
                    var dt = now - prevClock;
                    var ds = sec - pSec;
                    if (dt > 0.005 && ds > 0.0005 && ds < (t.Length ?? 10f) * 0.5f)
                        ratios.Add(ds / dt);
                }
                prevNode = t.Node;
                prevSec = t.Seconds;
                prevClock = now;
            }
            else
            {
                prevNode = 0;
                prevSec = null;
            }
        }

        ratios.Sort();
        double? median = ratios.Count > 0 ? Math.Round(ratios[ratios.Count / 2], 3) : null;
        var screen = ActorAnimations.ScreenTimeOf(villager);
        Say("CLIP_TIME", new JsonObject
        {
            ["samples"] = samples,
            ["known"] = known,
            ["length"] = length is { } l ? Math.Round(l, 3) : null,
            ["distinct_shares"] = shares.Count,
            ["aligned_steps"] = ratios.Count,
            ["median_ratio"] = median,
            ["screen_status"] = screen.Status.ToString(),
        });
    }

    private async Task<bool> ProbeCreaturePart(EntityId villager, uint stateId, string sequenceName, string kind, bool last)
    {
        var req = ActorAnimations.Play(villager, sequenceName);
        bool reachedPlaying = false;
        int asked = 0, known = 0;
        double minSec = double.MaxValue, maxSec = -1;
        float? clipLen = null;
        string finalStatus = "None";
        string? why = null;

        if (req.Lease is { } lease)
        {
            var watch = Stopwatch.StartNew();
            while (lease.Status is AnimationPlaybackStatus.Waiting or AnimationPlaybackStatus.Playing && watch.Elapsed.TotalSeconds < 12)
            {
                await Steps(1);
                if (lease.Status == AnimationPlaybackStatus.Playing)
                {
                    reachedPlaying = true;
                    if (stateId != 0 && StateNow(villager) == stateId) asked++;
                    var t = ActorAnimations.TimeOf(villager);
                    if (t.Known && t.Seconds is { } sec)
                    {
                        known++;
                        clipLen ??= t.Length;
                        minSec = Math.Min(minSec, sec);
                        maxSec = Math.Max(maxSec, sec);
                    }
                }
            }
            finalStatus = lease.Status.ToString();
            why = lease.Reason;
            ActorAnimations.Release(lease);
            await Steps(20);
        }

        if (!reachedPlaying && !last && finalStatus == nameof(AnimationPlaybackStatus.Waiting))
        {
            Log.Info($"BUSY villager {villager.Value} for {sequenceName}: {OwnAction(villager)}, {why}");
            return false;
        }
        Say(kind, new JsonObject
        {
            ["ok"] = req.Ok,
            ["reason"] = req.Reason,
            ["wait_reason"] = why,
            ["villagers_passed_over"] = _taken,
            ["reached_playing"] = reachedPlaying,
            ["final_status"] = finalStatus,
            ["asked_steps"] = asked,
            ["known_samples"] = known,
            ["clip_length"] = clipLen is { } cl ? Math.Round(cl, 3) : null,
            ["min_seconds"] = minSec < double.MaxValue ? Math.Round(minSec, 3) : null,
            ["max_seconds"] = maxSec >= 0 ? Math.Round(maxSec, 3) : null,
        });
        return true;
    }

    private async Task<bool> ProbeForestalled(EntityId villager, string modId, bool last)
    {
        var busyGuid = PlayerAnimStates.GuidOf(modId, "actor-animation/cl-busy");
        // Queue our mod animation, then in the same tick start a game-side sequence directly via Abilities.TryPlaySequence
        // (with AbortCurrent so it preempts even if the queue ran first) — cl-after must wait for cl-busy and then play.
        var req = ActorAnimations.Play(villager, "cl-after");
        var busyRes = Abilities.TryPlaySequence(villager, busyGuid, new SequenceOptions { AbortCurrent = true });

        bool sawWaiting = false, sawPlaying = false;
        int waitedTicks = 0, playedTicks = 0;
        var busyAction = "";
        string finalStatus = "None";

        if (req.Lease is { } lease)
        {
            var watch = Stopwatch.StartNew();
            while (lease.Status is AnimationPlaybackStatus.Waiting or AnimationPlaybackStatus.Playing && watch.Elapsed.TotalSeconds < 15)
            {
                await Steps(1);
                if (lease.Status == AnimationPlaybackStatus.Waiting)
                {
                    sawWaiting = true;
                    waitedTicks++;
                    if (busyAction.Length == 0) busyAction = OwnAction(villager);
                }
                else if (lease.Status == AnimationPlaybackStatus.Playing)
                {
                    sawPlaying = true;
                    playedTicks++;
                }
            }
            finalStatus = lease.Status.ToString();
            ActorAnimations.Release(lease);
            await Steps(15);
        }

        if (sawWaiting && !sawPlaying && !last)
        {
            Log.Info($"BUSY villager {villager.Value} after cl-busy: {OwnAction(villager)}, first {busyAction}");
            return false;
        }
        Say("FORESTALLED", new JsonObject
        {
            ["villager_stood"] = true,
            ["ok"] = req.Ok,
            ["busy_started"] = busyRes == SequencePlayResult.Started,
            ["busy_result"] = busyRes.ToString(),
            ["busy_action"] = busyAction,
            ["saw_waiting"] = sawWaiting,
            ["saw_playing"] = sawPlaying,
            ["waited_ticks"] = waitedTicks,
            ["played_ticks"] = playedTicks,
            ["final_status"] = finalStatus,
        });
        return true;
    }

    private async Task ProbeEffectCopy(WorldPosition at, string modId)
    {
        var avail = ResourceCopies.Available;
        var info = ResourceCopies.Find("lab-dragon-fire");
        var inAll = info is not null && ResourceCopies.All().Any(x => x.Mod == modId && x.Name == "lab-dragon-fire");
        var derived = ResourceCopies.DeriveGuid(modId, "lab-dragon-fire", ResourceCopies.VfxType);
        var vfxId = ResourceCopies.VfxIdOf(Context, "lab-dragon-fire");
        var handle = Vfx.PlayAt(vfxId, at, lifetime: TimeSpan.FromSeconds(2));
        await Steps(10);
        if (handle != VfxHandle.None) Vfx.Stop(handle);

        Say("EFFECT_COPY", new JsonObject
        {
            ["available"] = avail,
            ["found"] = info is not null,
            ["in_all"] = inAll,
            ["guid"] = info?.Guid.ToString(),
            ["derived"] = derived.ToString(),
            ["vfx_id_guid"] = vfxId.Guid.ToString(),
            ["base_guid"] = info?.BaseResource.ToString(),
            ["type"] = info?.Type,
            ["client_only"] = info?.ClientOnly,
            ["served"] = info?.Served,
            ["error"] = info?.Error,
            ["handle_valid"] = handle != VfxHandle.None,
        });
    }
}
