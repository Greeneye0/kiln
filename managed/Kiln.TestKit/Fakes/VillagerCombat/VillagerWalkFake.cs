// SPDX-License-Identifier: MIT
namespace Kiln.TestKit;

public sealed partial class KilnHarness
{
    /// <summary>Move a villager added by <see cref="VillagerCombat"/> in the fake world. WalkTo observes
    /// the new position at its next check. Large jumps can interrupt a walk as a teleport would.</summary>
    public void SetVillagerPosition(Villager villager, WorldPosition position)
    {
        if (!VillagerCombatFake.StateOf(this).Villagers.TryGetValue(villager.Entity, out var v) ||
            !ReferenceEquals(v.Villager, villager))
            throw new ArgumentException("the villager was not added to this harness", nameof(villager));
        v.At = position;
    }
}

/// <summary>The production walk controller and combat orders over the harness's virtual clock and positions.</summary>
internal sealed class VillagerWalkFake : IKitFake
{
    private VillagerWalks? _previous;
    public string Service => "kiln.villagers.walk";
    public void Register() => FakeTables.Features([Villagers.WalkCapability, Villagers.WalkFightingCapability]);

    public void Start(KilnHarness harness)
    {
        var state = VillagerCombatFake.StateOf(harness);
        ulong request = 0;
        // The first service tick can have reported the production rows before this harness was attached.
        ServiceCaps.Report(Villagers.WalkCapability, CapabilityState.Available);
        ServiceCaps.Report(Villagers.WalkFightingCapability, CapabilityState.Available);
        _previous = Villagers.Walks;
        Villagers.Walks = new VillagerWalks
        {
            Clock = () => state.NowMs, Session = () => state.Session,
            Scripted = true, HooksWorldStop = true,
            ServerThread = () => harness.Options.Side != HarnessSide.JoinedClient && Game.IsTickThread,
            ServerLive = () => Lifecycle.Phase is ServerPhase.Starting or ServerPhase.Running,
            Can = name => Capabilities.Is(name) && (name != Villagers.WalkFightingCapability || state.Off == null),
            Why = name => state.Off ?? Capabilities.Why(name),
            PositionOf = e => state.Villagers.GetValueOrDefault(e)?.At,
            IncarnationOf = e => state.Villagers.ContainsKey(e) ? e.Value : 0,
            NpcOf = e => state.Villagers.GetValueOrDefault(e)?.Villager.NpcId,
            StateOf = state.StateOf, TeleportsOf = _ => 0,
            CanSteer = w => state.Villagers.GetValueOrDefault(w.Villager.Entity) is { BrainOn: true, WorkerSkipped: true },
            FighterWalk = w => { state.Calls.Add($"{w.Villager.Entity}: walk fighter {w.Target}"); return true; },
            FighterRelease = (w, _) => state.Calls.Add($"{w.Villager.Entity}: release walk"),
            SendGoTo = (w, to) => state.Calls.Add($"{w.NpcId}: walk worker {to}"),
            StopWorker = (w, to) => state.Calls.Add($"{w.NpcId}: walk worker {to}"),
            CanPause = (_, _) => true, CivilianResume = _ => { },
            Hold = _ => { }, HeldForWalk = _ => true, Unhold = _ => { },
            HomeOf = v => state.Villagers[v.Entity].At, LeashOf = _ => 51,
            Widen = (_, _) => true, ReleaseLeash = _ => { },
            RequestPath = (_, _, _) => (++request, Task.FromResult(new QueryPathResult(true, null, request, 1,
                QueryPathStatus.Found, null, true, [], 0, 1))),
            CancelPath = _ => { },
        };
    }

    public void BeforeStep(KilnHarness harness, ulong step) => Villagers.Walks.Pump();

    public void End(KilnHarness harness)
    {
        Villagers.Walks.Clear();
        if (_previous != null) Villagers.Walks = _previous;
        _previous = null;
    }

    public void AddCoverage(List<CoverageRow> rows) => rows.Add(new CoverageRow("Villager walks", CoverageKind.RecordingFake,
        [Villagers.WalkCapability, Villagers.WalkFightingCapability],
        "WalkTo over VillagerCombat's roster. A route is assumed and steering recorded. SetVillagerPosition drives " +
        "arrival. No terrain, engine movement, native range layers or competing worker orders are simulated."));
}
