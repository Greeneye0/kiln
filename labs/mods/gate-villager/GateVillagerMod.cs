// SPDX-License-Identifier: MIT
// Does a villager do what a mod asks of it, and when it does not, does anybody know why? In 0.2.0-dev.33.33's own lab one stood still for about
// 45 s while its request only said "Waiting": it was busy with an action that the request did not begin, and nothing told so.
//   villagers ask   puts a townsfolk beside the player and asks it twice for an attack of this mod: as it stands there, and in the middle of an
//                   action of 8 s. A villager's own actions come by chance (12 were asked in 33.34's lab, and none had to wait), so this mod begins
//                   that one itself, past Kiln's requests: for the second request it is as one of the game's
// Each request is one line ASKED { n, busy, refused, end, waited_s, silent_s, busy_with, reason }: whether the villager was busy then, how the
// request ended, how long it waited, for how much of that at a stretch Kiln gave no reason, and which other action the villager had then.
// At the end DONE, or FAILED and why.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using Kiln;

namespace GateVillager;

public sealed class GateVillagerMod : Mod
{
    private const string Townsfolk = "8f86c68d-363a-4c6f-91c9-91c35056bbeb", State = "shout", Sequence = "gate-shout", Busy = "gate-busy";
    private const string Clip = "b198a7fe-6893-47a9-84d9-4a39518513d1", Like = "SM_Attack_Sword_Shield_FullBody/Attack_Sword_Shield_01";  // the game's own
    private const double LongestS = 30, ActionS = 1.5, BusyS = 8;
    // The game puts players on a line along Z, on ground that holds; three metres to its side there are drops
    private static readonly (double X, double Z)[] Round = [(2, 0), (-2, 0), (0, 8), (2, 8), (-2, 8), (0, 3), (0, -3)];

    public override void OnBoot(BootContext boot)
    {
        var r = PlayerAnimStates.Define(new(State, Clip, Like) { Villagers = true });
        Log.Info($"BOOT the state: {r.Status} {r.Reason}");
        foreach (var (name, seconds) in new[] { (Sequence, ActionS), (Busy, BusyS) })
            if (!ActorAnimations.DefineSequence(boot, name, PlayerAnimStates.GuidOf(Context.Info.Id, State), TimeSpan.FromSeconds(seconds)))
                Log.Info($"BOOT the action {name} was not declared");
    }

    public override void OnLoad() => Commands.Register("villagers", c =>
    {
        if (c.Count != 1 || c.Args[0] != "ask" || !c.Source.IsPlayer) throw new CommandException("villagers ask, by a player");
        _ = Run(c.Source.Player);
    }, CommandPermission.Everyone, "ask", "lab: asks a villager for an action");

    private async Task Run(EntityId player)
    {
        var villager = EntityId.None;
        try
        {
            villager = await Stand(World.Position(player) ?? throw new InvalidOperationException("the player stands nowhere"));
            await Ask(villager, 1);
            await MakeBusy(villager);
            await Ask(villager, 2);
            Log.Info("DONE");
        }
        catch (Exception e) { Log.Info($"FAILED {e.GetType().Name}: {e.Message.ReplaceLineEndings(" ")}"); }
        finally
        {
            if (!villager.IsNone && World.Exists(villager)) Spawn.Destroy(villager);
        }
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    /// <summary>A townsfolk on ground that holds it. One at a time: with a second one the first is gone.</summary>
    private async Task<EntityId> Stand(WorldPosition home)
    {
        List<string> gone = [];
        foreach (var (x, z) in Round)
        {
            var at = home with { X = home.X + x, Z = home.Z + z };
            var e = await Spawn.Entity(new Guid(Townsfolk), at, 0, new SpawnOptions { Tag = "gate-villager", Flags = SpawnFlags.Transient });
            Villagers.Of(e)?.Stay();
            await Steps(60);
            var p = World.Exists(e) ? World.Position(e) : null;
            if (p is { } now && at.DistanceTo(now) < 3) return e;
            gone.Add(p is { } far ? string.Create(CultureInfo.InvariantCulture, $"by {far.X - at.X:0.0} {far.Y - at.Y:0.0} {far.Z - at.Z:0.0}") : "gone");
            if (p is not null) Spawn.Destroy(e);
        }
        throw new InvalidOperationException($"no place beside the player holds a townsfolk: {string.Join(", ", gone)}");
    }

    /// <summary>The villager is in the middle of an action that no request of ActorAnimations began.</summary>
    private async Task MakeBusy(EntityId villager)
    {
        var action = PlayerAnimStates.GuidOf(Context.Info.Id, "actor-animation/" + Busy);  // as DefineSequence names it
        var said = SequencePlayResult.Busy;
        for (var n = 0; n < 600 && (said = Abilities.TryPlaySequence(villager, action, SequenceOptions.Default)) == SequencePlayResult.Busy; n++) await Steps(1);
        if (said != SequencePlayResult.Started) throw new InvalidOperationException($"the villager could not be made busy: {said}");
        for (var n = 0; n < 60 && Own(villager).Length == 0; n++) await Steps(1);
        if (Own(villager).Length == 0) throw new InvalidOperationException("the villager was made busy and has no action");
    }

    private async Task Ask(EntityId villager, int n)
    {
        var had = Own(villager);
        var request = ActorAnimations.Play(villager, Sequence);
        if (request.Lease is not { } lease)
        {
            Log.Info("ASKED " + new JsonObject { ["n"] = n, ["busy"] = had.Length > 0, ["refused"] = request.Reason ?? "without a reason" }.ToJsonString());
            return;
        }
        var watch = Stopwatch.StartNew();
        double waited = 0, silent = 0, since = 0;
        string busy = had, reason = "";
        while (lease.Status is AnimationPlaybackStatus.Waiting or AnimationPlaybackStatus.Playing && watch.Elapsed.TotalSeconds < LongestS)
        {
            await Steps(1);
            var now = watch.Elapsed.TotalSeconds;
            if (lease.Status != AnimationPlaybackStatus.Waiting) { since = now; continue; }
            waited = now;
            var own = Own(villager);
            if (own.Length > 0) busy = own;
            if (lease.Reason is { Length: > 0 } why) (reason, since) = (why, now);
            silent = Math.Max(silent, now - since);
        }
        Log.Info("ASKED " + new JsonObject
        {
            ["n"] = n, ["busy"] = had.Length > 0, ["refused"] = null, ["end"] = lease.Status.ToString(), ["waited_s"] = Math.Round(waited, 1), ["silent_s"] = Math.Round(silent, 1),
            ["busy_with"] = busy, ["reason"] = reason,
        }.ToJsonString());
        ActorAnimations.Release(lease);
        await Steps(10);
    }

    /// <summary>The action of the game's own that the villager is busy with, as its number, or "".</summary>
    private static string Own(EntityId villager)
    {
        if (Reflected.Component(villager, "Actor") is not { } actor) return "";
        var flags = $"{actor["currentAction.playbackContext.state"]}";
        var number = actor["sequenceRuntimeId.sequenceId"] is ReflectedValue whole ? Convert.ToHexString(whole.Bytes) : $"{actor["sequenceRuntimeId.sequenceId"]}";
        return number.Trim('0').Length > 0 && flags is not ("" or "0") ? $"{number} ({flags})" : "";
    }
}
