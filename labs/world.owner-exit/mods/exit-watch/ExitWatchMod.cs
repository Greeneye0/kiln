// SPDX-License-Identifier: MIT
using System.Text.Json;
using Kiln;

namespace ExitWatch;

public sealed class ExitWatchMod : Mod
{
    public override void OnLoad() => _ = Run();

    private async Task Steps(int n)
    {
        for (int i = 0; i < n; i++) await Context.Scheduler.NextTick();
    }

    private async Task Run()
    {
        var domain = AppDomain.CurrentDomain;
        TaskCompletionSource<bool>? resume = null;
        try
        {
            while (!Time.Ready || !Time.CanSetSpeed) await Steps(1);
            var baseline = Time.HeldSpeed;
            Time.SetSpeed(0.5);
            var first = Time.HeldSpeed;
            domain.SetData("exit-lab.start", true);
            while (domain.GetData("exit-lab.worker") is null) await Steps(1);
            var pair = ((TaskCompletionSource<bool> Resume, Task<string> Answer))domain.GetData("exit-lab.worker")!;
            resume = pair.Resume;
            await Steps(12);
            var during = Time.HeldSpeed;
            var owner = Time.SpeedHolder;
            var set = Rules.Active.SingleOrDefault(x => x.Owner == "exit-owner");
            var r = set?.Rules;
            var flags = Rules.Status();
            var sample = Task.Run(() => (Clock: Time.TryGetState(out _), Speed: Time.HeldSpeed,
                Steam: SteamMessages.Status.SteamReady));
            while (!sample.IsCompleted) await Steps(1);
            var worker = await sample;
            Log.Info("exit-watch: ACTIVE " + JsonSerializer.Serialize(new
            {
                baseline, first, during, owner, worker.Clock, worker.Speed, worker.Steam,
                active = set?.Active, AirJumps = r?.AirJumps, UpdraftsPerFlight = r?.UpdraftsPerFlight, NoLandingRoll = r?.NoLandingRoll,
                PullUpFactor = r?.GlideSteer?.PullUpFactor, DiveMaxSpeed = r?.GlideBoost?.DiveMaxSpeed, Factor = r?.GlideTurn?.Factor,
                available = flags is { AirJumps: true, Updrafts: true, NoLandingRoll: true,
                    GlideSteer: true, GlideTurn: true, GlideDive: true }
            }));

            var unload = await Mods.UnloadAsync("exit-owner");
            await Steps(1);
            var restored = Time.HeldSpeed;
            resume.TrySetResult(unload.Ok);
            while (!pair.Answer.IsCompleted) await Steps(1);
            var answer = await pair.Answer;
            await Steps(3);
            var after = Time.HeldSpeed;
            var holder = Time.SpeedHolder;
            Time.SetSpeed(null);
            await Steps(2);
            Log.Info("exit-watch: AFTER " + JsonSerializer.Serialize(new
            {
                unload.Ok, restored, answer, after, holder, ended = set?.Active == false,
                remaining = Rules.Active.Count(x => x.Owner == "exit-owner" || x.Label == "late"),
                final = Time.HeldSpeed, finalOwner = Time.SpeedHolder
            }));
            Log.Info("exit-watch: DONE");
        }
        catch (Exception e) { Log.Info($"exit-watch: FAILED {e}"); }
        finally
        {
            resume?.TrySetResult(false);
            domain.SetData("exit-lab.start", null);
            domain.SetData("exit-lab.worker", null);
        }
    }
}
