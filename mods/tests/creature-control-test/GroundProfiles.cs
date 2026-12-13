// SPDX-License-Identifier: MIT
using System.Numerics;
using System.Text.Json;
using Kiln;
using Kiln.Registry;

namespace CreatureControlTest;

public sealed partial class CreatureControlTestMod
{
    private const uint ProfileClocks = 120;
    private uint _profileClock;
    private void SampleProfileClock(in TickInfo tick) => _profileClock = tick.Clock;

    private async Task GroundProfiles(WorldPosition at)
    {
        if (!Check(Capabilities.Is("creature_control.ground"), "profile ground drive available")) return;
        var view = RegistryViews.Find("creatures") ?? throw new InvalidOperationException("creatures registry view is missing");
        var ids = ProfileBodies.Select(name => "game:" + name.ToLowerInvariant()).ToArray();
        var modRoot = Path.GetDirectoryName(Context.Info.Directory)!;
        var lower = Path.Combine(modRoot, "movement-profile-lower", "content", "ground.json");
        var upper = Path.Combine(modRoot, "movement-profile-upper", "content", "ground.json");
        if (!Check(File.Exists(lower) && File.Exists(upper), "both no-op registry sections installed at startup")) return;

        ulong ready = Content.Status() is { Ready: true } current ? current.Generation : 0;
        using var reloads = Events.On<ContentReadyEvent>(e => ready = e.Generation);
        for (var wait = 0; ready == 0 && wait < 180; wait++) await Steps(1);
        if (!Check(ready != 0, "profile registry started")) return;

        double[] Rates() => ids.Select(id => view[id].Get<double>("speed.run")).ToArray();
        var stock = Rates();
        Check(stock.All(rate => double.IsFinite(rate) && rate > 0),
            $"profile stock speeds for both compatible templates {string.Join(", ", stock)} m/s");
        var original = new double[ProfileBodies.Length];
        var parked = default(EntityId);
        var parkedLease = default(ControlLeaseSnapshot);
        for (var i = 0; i < ProfileBodies.Length; i++)
        {
            var (body, lease) = await SpawnProfileBody(i);
            original[i] = await Measure("stock", body, lease);
            if (i == 0)
            {
                parked = body;
                parkedLease = lease;
                var elsewhere = await Teleport.To(LiveFixture(body), at with { Z = at.Z + 6 });
                if (!Check(elsewhere.Ok, $"profile moved the original body clear of the test path ({elsewhere.Reason})")) return;
            }
            else await Retire(body, lease);
        }

        var slow = stock.Select(rate => rate * 0.35).ToArray();
        var fast = stock.Select(rate => rate * 1.25).ToArray();
        var originalUpper = File.ReadAllBytes(upper);
        var originalLower = File.ReadAllBytes(lower);
        try
        {
            WritePack(lower, slow);
            await Reload();
            CheckRates("lower override", slow);
            var slower = await Fresh("lower");
            for (var i = 0; i < slower.Length; i++)
                Check(slower[i] < original[i] * 0.8,
                    $"profile lower layer reduced {ProfileBodies[i]} travel {original[i]:F2} → {slower[i]:F2} m");

            WritePack(upper, fast);
            await Reload();
            CheckRates("upper priority", fast);
            var faster = await Fresh("upper");
            for (var i = 0; i < faster.Length; i++)
                Check(faster[i] > slower[i] * 1.3,
                    $"profile upper layer increased {ProfileBodies[i]} travel {slower[i]:F2} → {faster[i]:F2} m");
            Check(Content.PackReport().Contains("movement-profile-lower", StringComparison.Ordinal),
                "profile conflict report identifies the lower writer");

            File.WriteAllText(upper, "{");
            await Reload();
            CheckRates("unreadable upper preserves last good layer", fast);

            var near = await Teleport.To(LiveFixture(parked), at);
            if (Check(near.Ok, $"profile returned the original body to the start after reload ({near.Reason})"))
            {
                await Steps(35);
                var run = SpawnedRun(parked);
                Check(Math.Abs(run - stock[0]) < 0.001, $"profile original body kept its spawned run speed {run:F2} m/s");
                await Measure("kept stock spawn", parked, parkedLease!);
            }
            await Retire(parked, parkedLease!);

            // The rejected upper field leaves the lower valid field in effect and does not affect the other body.
            WritePack(upper, [-1, fast[1]]);
            await Reload();
            CheckRates("invalid upper field", [slow[0], fast[1]]);
            var reportPath = Path.GetFullPath(Path.Combine(modRoot, "..", "state", "registry.json"));
            using (var report = JsonDocument.Parse(File.ReadAllText(reportPath)))
                Check(report.RootElement.GetProperty("refused").EnumerateArray().Any(row =>
                    row.TryGetProperty("mod", out var mod) && mod.GetString() == "movement-profile-upper" &&
                    row.TryGetProperty("id", out var id) && id.GetString() == ids[0] &&
                    row.TryGetProperty("field", out var field) && field.GetString() == "speed.run"),
                    "profile invalid report names the specific creature and gait field");

            await Unload("movement-profile-upper");
            CheckRates("upper unloaded", slow);
            await Unload("movement-profile-lower");
            CheckRates("both unloaded", stock);
            await Fresh("restored");
        }
        finally
        {
            try { File.WriteAllBytes(upper, originalUpper); }
            finally { File.WriteAllBytes(lower, originalLower); }
        }

        async Task Reload()
        {
            var previous = ready;
            Content.ReloadPacks();
            for (var wait = 0; ready == previous && wait < 180; wait++) await Steps(1);
            if (ready == previous) throw new TimeoutException("movement profile pack reload did not complete");
        }

        async Task Unload(string mod)
        {
            var previous = ready;
            var result = await Mods.UnloadAsync(mod);
            if (!result.Ok) throw new InvalidOperationException($"movement profile owner {mod} did not unload: {result.Message}");
            for (var wait = 0; ready == previous && wait < 180; wait++) await Steps(1);
            if (ready == previous) throw new TimeoutException($"unloading {mod} did not recompose the registry");
        }

        void WritePack(string path, double[] rates)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var alter = ids.Select((id, i) => new { registry = "creatures", select = new { id }, field = "speed.run", op = rates[i] });
            File.WriteAllText(path, JsonSerializer.Serialize(new { format = 1, registry = new { alter } }));
        }

        void CheckRates(string phase, double[] expected)
        {
            var actual = Rates();
            Check(Enumerable.Range(0, actual.Length).All(i => Math.Abs(actual[i] - expected[i]) < 0.001),
                $"profile {phase} found {string.Join(", ", actual)} m/s, expected {string.Join(", ", expected)} m/s");
        }

        async Task<double[]> Fresh(string phase)
        {
            var movement = new double[ProfileBodies.Length];
            var expected = Rates();
            for (var i = 0; i < ProfileBodies.Length; i++)
            {
                var (body, lease) = await SpawnProfileBody(i);
                var run = SpawnedRun(body);
                Check(Math.Abs(run - expected[i]) < 0.001,
                    $"profile {phase} spawned {ProfileBodies[i]} with {run:F2} m/s, registry {expected[i]:F2} m/s");
                movement[i] = await Measure(phase, body, lease);
                await Retire(body, lease);
            }
            return movement;
        }

        float SpawnedRun(EntityId body)
        {
            // kiln-game-value: the reflected Movement dataStorage[4] is the spawned run speed.
            var bytes = World.ReadBytes(LiveFixture(body), "Movement");
            return bytes is { Length: 80 } ? BitConverter.ToSingle(bytes, 8 + 4 * sizeof(float)) : float.NaN;
        }

        async Task<(EntityId Body, ControlLeaseSnapshot Lease)> SpawnProfileBody(int index)
        {
            var body = await Creature([ProfileBodies[index]], at);
            if (body.IsNone || !Has(body, Flag_Grounded)) throw new InvalidOperationException("profile fixture did not ground");
            Combat.SetInvulnerable(body);
            var request = Acquire(body, ControlRole.PetFollow);
            if (!request.Ok || !(await CreatureControl.WaitActive(request.Lease, 5)).Ok ||
                CreatureControl.Inspect(request.Lease) is not { } lease)
                throw new InvalidOperationException("profile fixture did not gain its drive lease");
            if (!(await Teleport.To(LiveFixture(body), at)).Ok) throw new InvalidOperationException("profile body did not reach the test start");
            await Steps(35);
            return (body, lease);
        }

        async Task<double> Measure(string phase, EntityId body, ControlLeaseSnapshot lease)
        {
            var command = new GroundDriveCommand(Vector2.UnitX, Vector2.UnitX, GroundGait.Run);
            var start = Pos(LiveFixture(body));
            var began = _profileClock;
            var step = 0;
            for (; _profileClock - began < ProfileClocks && step < 120; step++)
            {
                var result = CreatureControl.DriveGround(lease, command);
                if (result != GroundDriveResult.Queued)
                    throw new InvalidOperationException($"profile ground command {step} refused: {result}");
                await Steps(1);
            }
            var elapsed = _profileClock - began;
            if (elapsed < ProfileClocks) throw new TimeoutException("profile movement clock did not advance");
            var delta = (Pos(LiveFixture(body)).X - start.X) * ProfileClocks / elapsed;
            Check(double.IsFinite(delta) && delta > 0.2,
                $"profile {phase}, {body}: {delta:F2} m east per two simulation seconds ({step} steps, {elapsed} clocks)");
            await Steps(20);
            return delta;
        }

        async Task Retire(EntityId body, ControlLeaseSnapshot lease)
        {
            var result = await CreatureControl.Release(lease.Lease);
            if (!result.Ok) throw new InvalidOperationException($"profile lease release failed: {result.Reason}");
            if (!Spawn.DestroyIfAlive(_spawned[body])) throw new InvalidOperationException("profile body retirement was refused");
            _leases.Remove(lease.Lease);
            _spawned.Remove(body);
            await Steps(3);
        }
    }
}
