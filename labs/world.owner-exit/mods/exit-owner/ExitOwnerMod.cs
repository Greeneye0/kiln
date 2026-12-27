// SPDX-License-Identifier: MIT
using Kiln;

namespace ExitOwner;

public sealed class ExitOwnerMod : Mod
{
    public override void OnLoad() => _ = Start();

    private async Task Start()
    {
        try
        {
            // Exchange only framework objects. No reference to the other mod or its assembly.
            var domain = AppDomain.CurrentDomain;
            while (domain.GetData("exit-lab.start") is not true)
                await Context.Scheduler.NextTick();

            Time.SetSpeed(3);
            Rules.Apply(RuleScope.Everyone, new PlayerRules
            {
                AirJumps = 3, UpdraftsPerFlight = 3, NoLandingRoll = true,
                GlideBoost = new() { MinSpeed = 14, DiveThrust = 10, DiveMaxSpeed = 55 },
                GlideSteer = new() { PullUpFactor = 12 }, // unusual, still accepted
                GlideTurn = new() { Factor = 1.5, FactorWhileBack = 3, DiveOnHeldForward = true },
            }, label: "flight probe");

            var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var result = Task.Run(async () =>
            {
                // Start in this owner's context. The observer opens the gate only after unload returns.
                if (!await resume.Task.WaitAsync(TimeSpan.FromSeconds(100))) return "cancelled";
                try
                {
                    int ended = 0;
                    for (int i = 0; i < 2; i++)
                    {
                        Time.SetSpeed(9);
                        if (!Rules.Apply(RuleScope.Everyone, PlayerRules.Creative, label: "late").Active) ended++;
                    }
                    return $"{ended} inactive";
                }
                catch (Exception e) { return e.ToString(); }
            });
            domain.SetData("exit-lab.worker", (resume, result));
        }
        catch (Exception e) { Log.Warn($"exit-owner: FAILED {e}"); }
    }
}
