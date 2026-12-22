// SPDX-License-Identifier: MIT
// A seeded random test of whole sessions of a world hosted offline, step by step in the game's order (docs/re/saves.md,
// "Order inside one server tick"): Kiln's own save requests before the simulation, the simulation, the snapshot staging and
// the game's snapshot after it, then the autosave timer. A session ends in one of the ways the logs show or the order allows,
// and the world is loaded again. The character may have picked an item up in another world, places may be traded before the
// match, and in some visits Kiln can read no inventory at all. Every item's value is its own identity, so no item may ever
// carry another one's (GitHub #394, 0.2.0-dev.33.25).
using Xunit;
using static Kiln.InstanceHarness;

namespace Kiln;

[Collection("instance data")]
public sealed class InstanceHostedRandomTests(ITestOutputHelper output)
{
    private static readonly InstanceFields Sword = Rec.Of(Rec.Sword, level: 5);
    private static readonly InstanceFields[] Pool = [Sword, Sword, Sword, Sword with { Durability = 40 }, Rec.Of(Rec.Ring, level: 2)];
    private static readonly int[] Slots = [256, 257, 264, 0, 1, 2, 3, 9, 304, 305, 312, 313, 320];  // links 0, 1, the backpack, 6, 7, 8

    private enum Exit { Paused, Stepping, SteppingReadOnce, InTheStepOfAModsSave, CrashAfterTheLeaveSave, Crash }

    private sealed class Session(Random rng)
    {
        private readonly InstanceHarness _h = new();
        private readonly List<string> _story = [];
        private readonly HashSet<int> _tagged = [];
        private EntityId _p;
        private uint _next = 1, _written;
        private (uint Revision, SaveReason Reason)? _pending;
        private int _identity = 1, _missed;
        private readonly bool _snapshots = rng.NextDouble() < 0.8;

        private FakeInstanceWorld W => _h.World;
        private List<FakeInstanceWorld.FakeItem> Mine => W.Items.Values.Where(i => i.Holder == _p).OrderBy(i => i.Slot).ToList();

        private void Tag()
        {
            if (W.Off) return;
            foreach (var i in Mine.Where(i => !_tagged.Contains(i.Identity) && rng.NextDouble() < 0.7))
            {
                _h.Tag(i.Ref, i.Identity);
                _tagged.Add(i.Identity);
            }
        }

        private void Swap(string when, bool seen)
        {
            var mine = Mine;
            if (mine.Count < 2) return;
            var a = mine[rng.Next(mine.Count)];
            var b = mine[rng.Next(mine.Count)];
            if (a == b) return;
            _story.Add($"{when} {a.Slot}<->{b.Slot}");
            W.Swap(a.Ref, b.Ref, seen);
        }

        private void Simulate(double chance)
        {
            while (rng.NextDouble() < chance)
            {
                var free = Slots.Except(Mine.Select(i => i.Slot)).ToArray();
                if (rng.NextDouble() < 0.7) Swap("swap", seen: rng.NextDouble() < 0.5);
                else if (free.Length > 0 && rng.NextDouble() < 0.5)
                {
                    var to = free[rng.Next(free.Length)];
                    W.Give(_p, to, Pool[rng.Next(Pool.Length)], identity: _identity++);
                    _story.Add($"new in {to}");
                }
                else if (free.Length > 0 && Mine is { Count: > 0 } mine)
                {
                    var i = mine[rng.Next(mine.Count)];
                    var to = free[rng.Next(free.Length)];
                    _story.Add($"move {i.Slot}->{to}");
                    W.Move(i.Ref, _p, to, seen: rng.NextDouble() < 0.5);
                }
            }
        }

        private void Request(SaveReason reason)
        {
            _pending = (_next++, reason);
            _story.Add($"{reason} {_pending.Value.Revision}");
            Store.Stage(_pending.Value.Revision, reason, late: false);
        }

        // the game's snapshot of the pending save: the character goes to the client, the world file is written
        private void Snapshot(bool staged, bool always = false)
        {
            if (_pending is not { } save) return;
            if (staged) Store.Stage(save.Revision, save.Reason, late: false, snapshot: true);
            Store.Commit(save.Revision, 1000 + save.Revision, save.Reason);
            _written = save.Revision;
            _pending = null;
            if (!W.Holders.ContainsKey(_p.Value)) return;
            if (!always && _missed < 3 && rng.NextDouble() < 0.15)
            {
                _missed++;
                _story.Add("missed by the client");
                return;
            }
            _missed = 0;
            W.SendCharacter(_p);
        }

        private void Step()
        {
            W.Step += 1;
            if (rng.NextDouble() < 0.5) _h.Tick();
            if (_pending is null && rng.NextDouble() < 0.1) Request(rng.NextDouble() < 0.5 ? SaveReason.Request : SaveReason.Backup);
            Simulate(0.35);
            Snapshot(_snapshots);
            if (_pending is null && rng.NextDouble() < 0.3) Request(SaveReason.Autosave);
            if (rng.NextDouble() < 0.2) Tag();
        }

        private void Leave(Exit exit)
        {
            _story.Add($"exit {exit}");
            if (exit == Exit.Crash)
            {
                W.Crash(_p);
                if (_written == 0) Request(SaveReason.Autosave);
                Snapshot(false);
                return;
            }
            if (exit == Exit.InTheStepOfAModsSave)
            {
                W.Step += 1;
                if (_pending is null) Request(SaveReason.Request);
                Simulate(0.6);
                W.SendCharacter(_p);
                W.DestroyPlayerEntityListed(_p);
                Snapshot(false);
            }
            else
            {
                Snapshot(false);                    // one still pending is finished first; nothing has stepped since its read
                Request(SaveReason.PlayerLeft);
                if (exit is Exit.Stepping or Exit.SteppingReadOnce)
                {
                    W.BeginLeave(_p);
                    W.Step += 1;
                    Simulate(0.4);
                    Snapshot(exit == Exit.Stepping, always: true);
                    W.DestroyPlayerEntity(_p);
                    if (rng.NextDouble() < 0.5)
                    {
                        W.Step += 1;
                        _h.Tick();
                        W.TearDown(_p);
                    }
                }
                else
                {
                    Snapshot(false, always: true);
                    W.DestroyPlayerEntityListed(_p);
                }
            }
            if (exit == Exit.CrashAfterTheLeaveSave) return;
            Request(SaveReason.Shutdown);
            Snapshot(false);
        }

        private void Check(List<string> failures, ref int own, ref int across, ref int without)
        {
            foreach (var i in Mine)
            {
                if (_h.Count(i.Ref) is not { } v)
                {
                    if (_tagged.Contains(i.Identity)) without++;
                    continue;
                }
                if (v != i.Identity) failures.Add($"item #{i.Identity} in slot {i.Slot} carries #{v}'s value ({string.Join("; ", _story)})");
                else
                {
                    own++;
                    if (Mine.Any(x => x != i && x.Fields.Stable == i.Fields.Stable && LoadOrder.LinkGroup(x.Slot) != LoadOrder.LinkGroup(i.Slot))) across++;
                }
            }
        }

        public void Run(List<string> failures, Dictionary<string, int> own, ref int across, ref int without)
        {
            using var _ = _h;
            W.RealLoaderOrder = true;
            var file = Slots.OrderBy(_ => rng.Next()).Take(rng.Next(3, 9)).Order().Select(s => (s, Pool[rng.Next(Pool.Length)])).ToList();
            W.CharacterFiles[Hero] = file;
            W.FileIdentities[Hero] = file.ToDictionary(f => f.s, _ => _identity++);
            _p = W.Join(Hero);
            _h.Tick();
            Tag();
            for (var visit = 0; visit < 4; visit++)
            {
                for (var n = rng.Next(0, 9); n > 0; n--) Step();
                var exit = (Exit)rng.Next(6);
                Leave(exit);
                Written();
                var identities = W.FileIdentities[Hero];
                var world = FakeInstanceWorld.Load(W.SaveGame());
                if (rng.NextDouble() < 0.15 && Slots.Except(identities.Keys).ToArray() is { Length: > 0 } free)
                {
                    var to = free[rng.Next(free.Length)];
                    world.CharacterFiles[Hero].Add((to, Pool[rng.Next(Pool.Length)]));
                    identities[to] = _identity++;
                    _story.Add($"new in {to} from another world");
                }
                _h.Restart(_written, world);
                _pending = null;
                _next = _written + 1;
                _missed = 0;
                W.RealLoaderOrder = true;
                W.FileIdentities[Hero] = identities;
                _p = W.Join(Hero);
                W.Off = rng.NextDouble() < 0.1;
                _story.Add(W.Off ? "loaded, nothing can be read" : "loaded");
                while (rng.NextDouble() < 0.2) Swap("before the match", seen: false);
                _h.Tick();
                if (W.Off) continue;
                var before = own.GetValueOrDefault(exit.ToString());
                Check(failures, ref before, ref across, ref without);
                own[exit.ToString()] = before;
                if (failures.Count > 0) return;
            }
        }
    }

    [Theory]
    [InlineData(20261221, 40)]
    [InlineData(394, 40)]
    [InlineData(5, 40)]
    [InlineData(77, 40)]
    public void NoItemEverCarriesAnotherOnesValueHoweverAHostedWorldIsLeft(int seed, int sessions)
    {
        var rng = new Random(seed);
        var failures = new List<string>();
        var own = new Dictionary<string, int>();
        int across = 0, without = 0, wrong = 0;
        for (var s = 0; s < sessions; s++)
        {
            var mine = new List<string>();
            new Session(rng).Run(mine, own, ref across, ref without);
            if (mine.Count == 0) continue;
            wrong++;
            if (failures.Count < 10) failures.Add($"session {s}: {mine[0]}");
        }
        output.WriteLine($"seed {seed}: {sessions} sessions, {wrong} with a value on the wrong item; back on their own items: " +
                         $"{string.Join(", ", own.OrderBy(x => x.Key).Select(x => $"{x.Key} {x.Value}"))}; {across} of them with a look-alike in another link; {without} tagged items without their value");
        Assert.True(failures.Count == 0, $"{wrong} of {sessions} sessions:\n{string.Join("\n", failures)}");
        Assert.True(across > 0, "no look-alikes in two links came back");
        Assert.All(Enum.GetNames<Exit>(), e => Assert.True(own.GetValueOrDefault(e) > 0, $"nothing came back after {e}"));
    }
}
