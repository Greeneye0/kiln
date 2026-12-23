// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Kiln;

namespace ResourceRulesTest;

// The labs. Expected values come from the labs' definitions (PART-B-DESIGN.md, REVIEW-B1..B4.md) and
// docs/kiln/services/gamedata.md, never from what the code happens to do.
public sealed partial class ResourceRulesTestMod
{
    private static string F(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    // Lab 1: one field edited before the world (viewConeHalfAngle), another during play (uniformScale); the pack's x2 on viewRange.
    // The next spawned creature has both edits and x2. Lab 2 (reload: true): the rule is reloaded with x3 during play; the edited
    // creature's next spawn has x3 (and both edits still).
    private async Task Lab1And2(bool reload)
    {
        if (!RequirePreWorld("the edit before the world")) return;
        Note($"edit before the world: {_preEditMessage}");
        await WorldUp();
        var v = Template(Vukah);
        var scaleP = P(v, ScaleComp, Scale);
        var r = v.Set(scaleP, 1.25f);
        Check(r.Ok, $"the edit during play {ScaleComp}.{Scale} = 1.25 was made: {r}");
        await Steps(10);
        var want = 2 * _baseSight;
        Check(Near(Num(v[P(v, Brain, Sight)]), want) && Near(Num(v[P(v, Brain, Cone)]), _preCone) && Near(Num(v[scaleP]), 1.25),
            $"{Vukah} serves viewRange {F(Num(v[P(v, Brain, Sight)]))} (want 2 x {F(_baseSight)} = {F(want)}), viewConeHalfAngle " +
            $"{F(Num(v[P(v, Brain, Cone)]))} (want the edit {F(_preCone)}; game {F(_baseCone)}), uniformScale {F(Num(v[scaleP]))} (want 1.25)");
        var e = await SpawnOne(Vukah);
        try
        {
            var live = ReadLive(e, v);
            Note($"spawned {Vukah}: {live}");
            Check(Near(live.Sight, want), $"the next spawned {Vukah} reads viewRange {F(live.Sight)}: the rule's x2 over the bytes without rules (want 2 x {F(_baseSight)} = {F(want)})");
            Check(Near(live.Cone, _preCone), $"the next spawned {Vukah} has the edit made before the world: viewConeHalfAngle {F(live.Cone)} (want {F(_preCone)}; game {F(_baseCone)})");
            Check(Near(live.Scale, 1.25), $"the next spawned {Vukah} has the edit made during play: uniformScale {F(live.Scale)} (want 1.25; game {F(_baseScale)})");
        }
        finally { Spawn.Destroy(e); }
        if (!reload) return;

        var file = Path.Combine(Context.Info.Directory, "content", PackFile);
        var text = File.ReadAllText(file);
        if (!text.Contains(SightRuleX2, StringComparison.Ordinal))
        {
            Fail($"the pack {file} has no line {SightRuleX2} to turn into x3");
            return;
        }
        try
        {
            File.WriteAllText(file, text.Replace(SightRuleX2, SightRuleX3, StringComparison.Ordinal));
            _dog.Arm("lab 2: Content.ReloadPacks with the x3 rule", 120);
            Content.ReloadPacks();
            _dog.Arm("lab 2", 600);
            await Reloaded(v, scaleP);
        }
        finally { File.WriteAllText(file, text); }   // only now: Kiln watches the file and applies the x2 again
    }

    private async Task Reloaded(ReflectedResource v, string scaleP)
    {
        await Steps(15);
        var want3 = 3 * _baseSight;
        Check(Near(Num(v[P(v, Brain, Sight)]), want3),
            $"after the reload with x3, {Vukah} serves viewRange {F(Num(v[P(v, Brain, Sight)]))} (want 3 x {F(_baseSight)} = {F(want3)})");
        var e2 = await SpawnOne(Vukah);
        try
        {
            var live = ReadLive(e2, v);
            Note($"spawned {Vukah} after the reload: {live}");
            Check(Near(live.Sight, want3), $"after the reload, the edited creature's next spawn reads viewRange {F(live.Sight)}: x3 (want 3 x {F(_baseSight)} = {F(want3)})");
            Check(Near(live.Cone, _preCone) && Near(live.Scale, 1.25),
                $"after the reload, both edits stay: viewConeHalfAngle {F(live.Cone)} (want {F(_preCone)}), uniformScale {F(live.Scale)} (want 1.25)");
        }
        finally { Spawn.Destroy(e2); }
    }

    // Lab 4: a Gate asset override names another asset whose list a rule made longer. The copy reads right, or the write is refused
    // with a gate:refused: reason that names the list.
    private async Task Lab4()
    {
        await WorldUp();
        var ids = ConfigIds();
        if (!ids.TryGetValue("PushBackStrength", out var push))
        {
            Fail("kiln.gamedata's config vocabulary has no PushBackStrength");
            return;
        }
        var src = Template(Burst1);
        var dst = Template(Burst2);
        var srcCfgs = Configs(src);
        var dstBefore = Configs(dst);
        Note($"{Burst1} serves {srcCfgs.Count} config(s): {Show(srcCfgs)}; {Burst2} serves {dstBefore.Count}: {Show(dstBefore)}");
        Check(srcCfgs.Any(c => c.Id == push) && (_preBurstCount < 0 || srcCfgs.Count > _preBurstCount),
            $"precondition: {Burst1} serves the list the rule made longer (PushBackStrength 0x{push:x8} in it; {srcCfgs.Count} config(s), {_preBurstCount} before the world)");
        var hash = GameTypes.Find(TemplateType)!.Hash;
        var key = $"game:resource.{hash:x8}/{dst.Guid}";
        var source = $"game:resource.{hash:x8}/{src.Guid}";
        var logAt = LogSize();
        var result = await GateWrite(key, source);
        Note($"Gate write assets[{key}].override = {source}: {result.Outcome} {result.Reason}");
        if (result.Ok)
        {
            await Steps(10);
            var copy = Configs(Template(Burst2));
            Note($"{Burst2} now serves {copy.Count} config(s): {Show(copy)}");
            Check(copy.Any(c => c.Id == push), $"the copy reads the rule's longer list: PushBackStrength 0x{push:x8} is in {Burst2}'s served configs");
            var same = copy.Count == srcCfgs.Count &&
                       copy.Zip(srcCfgs).All(p => p.First.Id == p.Second.Id && (double.IsNaN(p.Second.Value) ? double.IsNaN(p.First.Value) : Near(p.First.Value, p.Second.Value)));
            Check(same, $"the copy's configs are the source's as served at the write ({copy.Count} vs {srcCfgs.Count})");
        }
        else if (result.Outcome == GateOutcome.Refused)
        {
            var named = result.Reason.StartsWith("gate:refused:", StringComparison.Ordinal) && result.Reason.Contains("cannot be copied", StringComparison.Ordinal) &&
                        Regex.IsMatch(result.Reason, @"\blist\b|configValues|simple|scaled", RegexOptions.IgnoreCase);
            Check(named, $"the override was refused with the list named: {result.Reason}");
            await Steps(10);
            var lines = LogSince(logAt).Where(l => l.Contains("gate:refused:", StringComparison.Ordinal)).ToList();
            Check(lines.Count > 0, $"kiln.log has the gate:refused: line ({lines.Count}): {string.Join(" | ", lines.Take(3))}");
        }
        else Fail($"the override was neither applied nor refused: {result.Outcome} {result.Reason}");
    }

    private async Task<GateResult> GateWrite(string asset, string source)
    {
        var ticket = Gate.Write(AssetRegistry.Override, GateKey.Id(asset), JsonSerializer.Serialize(source));
        if (!ticket.Ok) return await ticket.Result;
        _dog.Arm($"lab {_lab}: the Gate's result for {asset}", 120);
        for (var i = 0; i < 1800; i++)
        {
            var r = ticket.Poll();
            if (r.Outcome is not (GateOutcome.Queued or GateOutcome.Pending)) { _dog.Arm($"lab {_lab}", 600); return r; }
            await Steps(1);
        }
        _dog.Arm($"lab {_lab}", 600);
        return ticket.Poll();
    }

    // Lab 5: in the world, with the x2 rule, Set(viewRange, Original(viewRange) * 1.5) twice. Both times "(was <x2 value>)", and
    // the creature has 1.5 x the x2 value.
    private async Task Lab5()
    {
        await WorldUp();
        var v = Template(Vukah);
        var path = P(v, Brain, Sight);
        var served = Num(v[path]);
        if (!double.IsNaN(_baseSight))
            Check(Near(served, 2 * _baseSight), $"precondition: {Vukah} serves viewRange {F(served)} = the rule's x2 (2 x {F(_baseSight)}, read before the world)");
        else Note($"the value without rules was not read before the world ({_preWhy}); the x2 value is what {Vukah} serves now: {F(served)}");
        var x2 = served;
        for (var round = 1; round <= 2; round++)
        {
            var original = Num(v.Original(path));
            Check(Near(original, x2), $"Set {round}: Original(viewRange) = {F(original)} (want the x2 value {F(x2)})");
            var r = v.Set(path, (float)(original * 1.5));
            Check(r.Ok && Near(Was(r), x2), $"Set {round}: {r} (want applied and \"(was {F(x2)})\")");
        }
        await Steps(10);
        Check(Near(Num(v[path]), 1.5 * x2), $"{Vukah} serves viewRange {F(Num(v[path]))} (want 1.5 x {F(x2)} = {F(1.5 * x2)})");
        var e = await SpawnOne(Vukah);
        try
        {
            var live = ReadLive(e, v);
            Note($"spawned {Vukah}: {live}");
            Check(Near(live.Sight, 1.5 * x2), $"the spawned {Vukah} reads viewRange {F(live.Sight)} (want 1.5 x the x2 value {F(x2)} = {F(1.5 * x2)})");
        }
        finally { Spawn.Destroy(e); }
    }

    // Lab 6: an edit made before the world inside the list a rule then makes longer. The rule's list keeps the edit, and kiln.log
    // has no "which a data rule replaced" line.
    private async Task Lab6()
    {
        if (!RequirePreWorld("the edit before the world inside the config list")) return;
        Note($"edit before the world: {_preCfgPath} 0x{_preCfgId:x8} {F(_preCfgBase)} -> {F(_preCfgEdit)}: {_preEditMessage}");
        await WorldUp();
        var ids = ConfigIds();
        ids.TryGetValue("PushBackStrength", out var push);
        var b = Template(Burst1);
        void CheckList(string when)
        {
            var cfgs = Configs(b);
            Note($"{when}: {Burst1} serves {cfgs.Count} config(s): {Show(cfgs)}");
            Check(push != 0 && cfgs.Any(c => c.Id == push) && cfgs.Count > _preBurstCount,
                $"{when}: the rule's longer list is served (PushBackStrength 0x{push:x8} in it; {cfgs.Count} config(s), {_preBurstCount} before the world)");
            var mine = cfgs.LastOrDefault(c => c.Id == _preCfgId);   // the last copy is the one a program reads
            Check(mine is not null && Near(mine.Value, _preCfgEdit),
                $"{when}: the rule's list keeps the edit made before the world: config 0x{_preCfgId:x8} = {(mine is null ? "absent" : F(mine.Value))} (want {F(_preCfgEdit)}; game {F(_preCfgBase)})");
        }
        CheckList("in the world");
        var dpath = P(b, Impact, "damageDistributionIsSet");
        var r = b.Set(dpath, b[dpath]);
        Check(r.Ok, $"an edit during play outside the list was made: {r}");
        await Steps(10);
        CheckList("after an edit during play");
        await Steps(20);
        var lines = LogSince(0).Where(l => l.Contains("which a data rule replaced", StringComparison.Ordinal)).ToList();
        Check(lines.Count == 0, $"kiln.log has no \"which a data rule replaced\" line ({lines.Count}){(lines.Count > 0 ? ": " + lines[0] : "")}");
    }

    // Lab 7: a Gate override written during play sets asset A (the Vukah) to kiln.content's clone B, which has its own scale and
    // the base's viewRange (18) x3 by its rule: a clone's originals are the base's values, so its rule wins over its own 7
    // (gamedata.md, "Clones"). x3, because A's own rule gives x2. kiln.assets serves B's bytes for A at once, and says once that the
    // game's registries hold the ones they read at the world's start: A's next spawn in this world is still the game's own Vukah. From
    // the next world on it is B's.
    private async Task Lab7()
    {
        await WorldUp();
        var bRes = Template(CloneB);
        var bSight = Num(bRes[P(bRes, Brain, Sight)]);
        var bScale = Num(bRes[P(bRes, ScaleComp, Scale)]);
        Check(Near(bSight, 54) && Near(bScale, 1.4f),
            $"precondition: the clone {CloneB} serves viewRange 3 x 18 = {F(bSight)} (want 54) and its own uniformScale {F(bScale)} (want 1.4)");
        var a = Template(Vukah);
        var aSight = Num(a[P(a, Brain, Sight)]);
        var aScale = Num(a[P(a, ScaleComp, Scale)]);
        Check(!Near(aScale, bScale) && !Near(aSight, bSight), $"precondition: {Vukah}'s own values differ: viewRange {F(aSight)}, uniformScale {F(aScale)}");
        var logAt = LogSize();
        var hash = GameTypes.Find(TemplateType)!.Hash;
        var key = $"game:resource.{hash:x8}/{a.Guid}";
        GateResult? result = null;
        foreach (var ns in new[] { "game", "resource-rules-test", "kiln" })
        {
            var source = $"{ns}:resource.{hash:x8}/{CloneBGuid}";
            result = await GateWrite(key, source);
            Note($"Gate write assets[{key}].override = {source}: {result.Outcome} {result.Reason}");
            if (result.Ok || !result.Reason.StartsWith("gate:no_key", StringComparison.Ordinal)) break;
        }
        Check(result is { Ok: true }, $"the override of {Vukah} by the clone {CloneB} was applied: {result?.Outcome} {result?.Reason}");
        if (result is not { Ok: true }) return;
        await Steps(10);
        var aNow = Template(Vukah);
        Check(Near(Num(aNow[P(aNow, ScaleComp, Scale)]), bScale) && Near(Num(aNow[P(aNow, Brain, Sight)]), bSight),
            $"{Vukah} is served with B's values: viewRange {F(Num(aNow[P(aNow, Brain, Sight)]))}, uniformScale {F(Num(aNow[P(aNow, ScaleComp, Scale)]))}");
        var said = LogSince(logAt).Count(l => l.Contains("replaced the whole resource", StringComparison.Ordinal) &&
                                               l.Contains("from the next world on", StringComparison.Ordinal));
        Check(said == 1, $"kiln.log says once that it counts from the next world on ({said})");
        var e = await SpawnOne(Vukah);
        try
        {
            var live = ReadLive(e, aNow);
            Note($"spawned {Vukah}: {live}");
            Check(Near(live.Scale, aScale), $"{Vukah}'s next spawn in this world keeps its own scale: uniformScale {F(live.Scale)} (want {F(aScale)})");
            Check(Near(live.Sight, aSight), $"{Vukah}'s next spawn in this world keeps its own viewRange: {F(live.Sight)} (want {F(aSight)})");
        }
        finally { Spawn.Destroy(e); }
    }

    // ------------------------------------------------------------------------------ the section (labs 9 and 12) --

    private volatile int _sectionMode;
    private ReflectedResource? _sec9Res;
    private string? _sec9Path;
    private int _sectionReads;
    private string? _sectionError;
    private ManualResetEventSlim? _sectionEntered;
    private string? _holder;
    private long _holderMs = -1;
    private const string Target12 = "resource-rules-test:lab12";
    private const string Section12 = "resource-rules-test:lab12-section";

    private ContentSectionResult OnSection(ContentSectionCall call)
    {
        try
        {
            switch (_sectionMode)
            {
                case 9:
                    for (var i = 0; i < 40; i++)
                    {
                        _ = _sec9Res!.Original(_sec9Path!);
                        _sectionReads++;
                        Thread.Sleep(2);
                    }
                    break;
                case 12:
                    _sectionEntered!.Set();
                    var sw = Stopwatch.StartNew();
                    _holder = Overrides.Claim(Section12, () => { }, () => { }).ToString();   // a claim waits for Overrides; a pure read (HolderOf) no longer does
                    _holderMs = sw.ElapsedMilliseconds;
                    break;
            }
        }
        catch (Exception ex)
        {
            _sectionError = ex.ToString();
            return new ContentSectionResult(0, [ex.Message], []);
        }
        return ContentSectionResult.Ok(1);
    }

    private sealed class Setter
    {
        public int Applied, Refused;
        public string? FirstRefusal, Error;
        public volatile bool Stop;
        public Thread? Thread;

        public static Setter Start(ReflectedResource res, string path, string name)
        {
            var s = new Setter();
            s.Thread = new Thread(() =>
            {
                try
                {
                    for (var i = 0; !s.Stop; i++)
                    {
                        var r = res.Set(path, i % 2 == 0 ? 1.1f : 1.2f);
                        if (r.Ok) Interlocked.Increment(ref s.Applied);
                        else
                        {
                            Interlocked.Increment(ref s.Refused);
                            s.FirstRefusal ??= r.ToString();
                        }
                        Thread.Sleep(1);
                    }
                }
                catch (Exception ex) { s.Error = ex.ToString(); }
            }) { IsBackground = true, Name = name };
            s.Thread.Start();
            return s;
        }

        public bool WaitFirst(int ms)
        {
            var sw = Stopwatch.StartNew();
            while (Volatile.Read(ref Applied) + Volatile.Read(ref Refused) == 0 && Error is null && sw.ElapsedMilliseconds < ms) Thread.Sleep(1);
            return Applied + Refused > 0;
        }

        public bool Finish(int ms)
        {
            Stop = true;
            return Thread!.Join(ms);
        }

        public override string ToString() =>
            $"{Applied} applied, {Refused} refused{(FirstRefusal is null ? "" : $" (first: {FirstRefusal})")}{(Error is null ? "" : $", threw: {Error}")}";
    }

    // Lab 9: a section reads ReflectedResource.Original during a pack reload while a background thread sets a field in a loop.
    // No freeze; both finish.
    private async Task Lab9()
    {
        await WorldUp();
        var v = Template(Vukah);
        _sec9Res = v;
        _sec9Path = P(v, Brain, Sight);
        var setter = Setter.Start(v, P(v, ScaleComp, Scale), "resource-rules-test lab 9 setter");
        Check(setter.WaitFirst(5000), $"the background setter is running ({setter})");
        _sectionReads = 0;
        _sectionError = null;
        _sectionMode = 9;
        _dog.Arm("lab 9: Content.ReloadPacks (a section reads Original while a background thread sets a field)", 120);
        var sw = Stopwatch.StartNew();
        try { Content.ReloadPacks(); }
        finally { _sectionMode = 0; }
        var ms = sw.ElapsedMilliseconds;
        _dog.Arm("lab 9: the background setter's end", 60);
        var joined = setter.Finish(30000);
        _dog.Arm("lab 9", 600);
        Check(_sectionReads == 40 && _sectionError is null,
            $"the reload finished in {ms} ms; its section read ReflectedResource.Original {_sectionReads} of 40 times{(_sectionError is null ? "" : $", threw: {_sectionError}")}");
        Check(joined && setter.Error is null && setter.Applied > 0 && setter.Refused == 0, $"the background setter finished: {setter}");
    }

    // Lab 10: at ready, a Claim's apply on the tick thread registers an item through Content while a background thread sets a
    // creature field in a loop. No freeze, both finish, no "refused" in kiln.log.
    private static readonly Guid Lab10ItemGuid = Guid.Parse("8a3f1c52-6e0b-4d97-a1c4-3b5e7f9d2c18");
    private const string Lab10Item = "Kiln_RR_Lab10_Item", Lab10Target = "resource-rules-test:lab10";
    private Setter? _lab10Setter;
    private long _lab10Log;

    private void Lab10AtReady()
    {
        _lab10Log = LogSize();
        var v = Template(Vukah);
        var setter = _lab10Setter = Setter.Start(v, P(v, ScaleComp, Scale), "resource-rules-test lab 10 setter");
        // kiln.content may still hold its store lock around the ready callbacks: the setter's first Set may wait for it
        Note($"at ready: the background setter {(setter.WaitFirst(2000) ? "is running" : "waits for its first Set")} ({setter})");
        ContentDefinition? def = null;
        string? applyError = null;
        var stackBefore = -1;
        _dog.Arm("lab 10: the Claim's apply at ready (registers an item while a background thread sets a field)", 120);
        var sw = Stopwatch.StartNew();
        var claim = Overrides.Claim(Lab10Target, () =>
        {
            try
            {
                def = Content.Items.Register(new ItemDefinition { Guid = Lab10ItemGuid, Name = Lab10Item, BaseOn = "Tool_Quickbuilder_Hammer", DisplayName = "Resource rules lab 10" });
                if (Content.Items.Get("Tool_Quickbuilder_Hammer") is { } hammer)
                {
                    stackBefore = hammer.MaxStack;
                    hammer.MaxStack = 7;
                }
                Thread.Sleep(300);   // the background setter waits for Overrides meanwhile
            }
            catch (Exception ex) { applyError = ex.ToString(); }
        }, () => { });
        _dog.Arm("lab 10", 600);
        Check(claim.Ok && applyError is null, $"the Claim's apply ran at ready in {sw.ElapsedMilliseconds} ms: {claim}{(applyError is null ? "" : $"; the apply threw: {applyError}")}");
        Check(def is not null, $"the apply registered {Lab10Item} through Content: {(def is null ? "no definition" : $"{def.State} {def.Name} 0x{def.Id:x8}")} (hammer stack {stackBefore} -> 7)");
    }

    private async Task Lab10After()
    {
        var setter = _lab10Setter;
        if (setter is null) return;
        await Steps(30);
        _dog.Arm("lab 10: the background setter's end", 60);
        var joined = setter.Finish(30000);
        _dog.Arm("lab 10", 600);
        Check(joined && setter.Error is null && setter.Applied > 0 && setter.Refused == 0, $"the background setter finished: {setter}");
        Overrides.Release(Lab10Target);
        await Steps(10);
        var lines = LogSince(_lab10Log).Where(l => !l.Contains(" 0 refused", StringComparison.Ordinal) &&  // the setter's own count
            (l.Contains("refused", StringComparison.OrdinalIgnoreCase) || l.Contains("was not changed", StringComparison.Ordinal) ||
             l.Contains("waits for Overrides", StringComparison.Ordinal)) &&
            (l.Contains("overrides", StringComparison.OrdinalIgnoreCase) || l.Contains("resource-rules-test", StringComparison.Ordinal) ||
             l.Contains(Lab10Item, StringComparison.Ordinal) || l.Contains("content", StringComparison.OrdinalIgnoreCase))).ToList();
        Check(lines.Count == 0, $"kiln.log has no \"refused\" line from the claim, the registration or the setter ({lines.Count}){(lines.Count > 0 ? ": " + string.Join(" | ", lines.Take(3)) : "")}");
        Template(Vukah).RestoreAll();
    }

    // Lab 11: a mod built for the Gate (resource-rules-gate) has Content writes waiting while this code mod sets fields in a loop
    // in the same tick: one landing per tick (kiln.log's registry turn count), not one per Set, and the frame time unchanged.
    private async Task Lab11()
    {
        await WorldUp();
        for (var i = 0; i < 300 && _gateCtx is null; i++) await Steps(1);
        if (_gateCtx is not { } gate)
        {
            Fail("the helper mod resource-rules-gate (built for the Gate) did not send its context: run the lab with --mod mods/tests/resource-rules-test/gate-writer too");
            return;
        }
        var items = new List<(ContentEntry Entry, int Stack)>();
        for (var i = 0; i < Content.Items.Count && items.Count < 80; i++)
        {
            try
            {
                var e = Content.Items[i];
                var s = e.MaxStack;
                if (s is >= 1 and <= 60000) items.Add((e, s));
            }
            catch { }
        }
        if (items.Count < 80)
        {
            Fail($"only {items.Count} item(s) with a stack size to write (want 80)");
            return;
        }
        var v = Template(Vukah);
        var scaleP = P(v, ScaleComp, Scale);
        var logAt = LogSize();
        var idle = new List<double>();
        var a = new List<double>();
        var b = new List<double>();
        var c = new List<double>();
        var refusals = new List<string>();
        void Set(int i)
        {
            var r = v.Set(scaleP, i % 2 == 0 ? 1.1f : 1.2f);
            if (!r.Ok) refusals.Add(r.ToString());
        }
        for (var round = 1; round <= 3; round++)
        {
            var add = 2 * round;
            idle.Add(await Frame(null));
            a.Add(await Frame(() => RunAs(gate, () => { foreach (var (e, s) in items) e.MaxStack = s + add - 1; }, "resource-rules-gate lab 11 writes")));
            b.Add(await Frame(() =>
            {
                for (var i = 0; i < items.Count; i++)
                {
                    var (e, s) = items[i];
                    RunAs(gate, () => e.MaxStack = s + add, "resource-rules-gate lab 11 write");
                    Set(i);
                }
            }));
            c.Add(await Frame(() => { for (var i = 0; i < items.Count; i++) Set(i); }));
        }
        await Steps(20);
        RunAs(gate, () => Content.Revert(), "resource-rules-gate lab 11 revert");
        v.RestoreAll();
        await Steps(10);
        // resource-rules-gate is the lab's only mod built for the Gate: every landing line in the window is its
        var landing = new Regex(@"content: (.+?) \(built for the Gate\): (\d+) deferred Content write\(s\) landed in (\d+) registry turn\(s\), (\d+) in the code band, in ([\d.]+) ms");
        var lines = LogSince(logAt).Select(l => landing.Match(l)).Where(m => m.Success).ToList();
        Note($"landings: {string.Join(" | ", lines.Select(m => m.Value))}");
        Check(refusals.Count == 0, $"every Set of this code mod was applied ({refusals.Count} refused{(refusals.Count > 0 ? ": " + refusals[0] : "")})");
        var ok = lines.Count == 6 && lines.All(m => m.Groups[2].Value == "80" && m.Groups[3].Value == "1" && m.Groups[4].Value == "0");
        Check(ok, $"one landing per tick: {lines.Count} kiln.log landing line(s) of resource-rules-gate, want 6 (3 ticks of writes alone, 3 with this mod's Sets " +
                  "between them), each \"80 deferred Content write(s) landed in 1 registry turn(s), 0 in the code band\"");
        static double Med(List<double> x) => x.OrderBy(d => d).ElementAt(x.Count / 2);
        var (mi, ma, mb, mc) = (Med(idle), Med(a), Med(b), Med(c));
        Check(mb <= ma + mc - mi + 30,
            $"frame time unchanged: a tick with the writes and the Sets between them took {F(mb)} ms (median of 3), the writes alone {F(ma)} ms, " +
            $"the Sets alone {F(mc)} ms, an idle tick {F(mi)} ms (want at most {F(ma + mc - mi + 30)} ms)");
    }

    // One tick's time, from its start (this mod's tick) to the next tick's: the work, the step and the landings at its end.
    private async Task<double> Frame(Action? work)
    {
        await Steps(1);
        var t0 = Stopwatch.GetTimestamp();
        work?.Invoke();
        await Steps(1);
        return Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    // Lab 12 (H'): a section calls Overrides.HolderOf during a pack reload while a background Overrides.Claim's apply sets a field.
    // No freeze; the nested Set returns Unavailable with the "waits for Overrides" message; the reload finishes. kiln.log has one Warn
    // line per refused change naming the field and the resource; a RestoreAll in the same apply names its fields.
    private async Task Lab12()
    {
        await WorldUp();
        var v = Template(Vukah);
        var sightP = P(v, Brain, Sight);
        var scaleP = P(v, ScaleComp, Scale);
        var scaleBefore = Num(v[scaleP]);
        var pre = v.Set(sightP, (float)(Num(v[sightP]) + 1));
        Check(pre.Ok, $"before the claim, this mod holds {sightP}: {pre}");
        var applyEntered = new ManualResetEventSlim();
        _sectionEntered = new ManualResetEventSlim();
        _holder = null;
        _holderMs = -1;
        _sectionError = null;
        OverrideResult? nested = null, claim = null;
        bool? restored = null;
        int? restoredAll = null;
        string? bgError = null, waitError = null;
        var ctx = Context;
        var logAt = LogSize();
        var th = new Thread(() =>
        {
            try
            {
                var ran = RunAs(ctx, () =>
                {
                    claim = Overrides.Claim(Target12, () =>
                    {
                        applyEntered.Set();
                        if (!_sectionEntered.Wait(20000)) waitError = "the section did not run while the apply held Overrides (20 s)";
                        Thread.Sleep(500);   // the section's Claim now waits for Overrides, under kiln.content's store lock
                        nested = v.Set(scaleP, 1.3f);
                        restored = v.Restore(sightP);
                        restoredAll = v.RestoreAll();
                    }, () => { });
                }, "resource-rules-test lab 12 background claim");
                if (!ran) bgError ??= "ModInvoke.Run returned false (the claim threw; see kiln.log)";
            }
            catch (Exception ex) { bgError = ex.ToString(); }
            finally { applyEntered.Set(); }
        }) { IsBackground = true, Name = "resource-rules-test lab 12 claim" };
        th.Start();
        if (!applyEntered.Wait(10000) || bgError is not null)
        {
            Fail($"the background Claim's apply did not start: {bgError ?? "10 s passed"}");
            return;
        }
        _sectionMode = 12;
        _dog.Arm("lab 12: Content.ReloadPacks (its section waits for Overrides, held by a background Claim's apply)", 60);
        var sw = Stopwatch.StartNew();
        try { Content.ReloadPacks(); }
        finally { _sectionMode = 0; }
        var ms = sw.ElapsedMilliseconds;
        _dog.Arm("lab 12: the background claim's end", 60);
        var joined = th.Join(30000);
        _dog.Arm("lab 12", 600);
        Check(joined && bgError is null && waitError is null && claim is not null,
            $"the reload finished in {ms} ms and the background Claim ended: {claim?.ToString() ?? "no result"}{(bgError is null ? "" : $"; threw: {bgError}")}{(waitError is null ? "" : $"; {waitError}")}");
        Check(Overrides.HolderOf(Section12) == "resource-rules-test" && _holderMs >= 100 && _sectionError is null,
            $"the section's Overrides.Claim waited for the background one: {_holder ?? "null"} after {_holderMs} ms (want claimed, after some 500 ms){(_sectionError is null ? "" : $"; threw: {_sectionError}")}");
        Check(nested is { Status: OverrideStatus.Unavailable } && nested.Message.Contains("waits for Overrides", StringComparison.Ordinal),
            $"the nested Set returned Unavailable with the \"waits for Overrides\" message: {nested?.ToString() ?? "no result"}");
        Check(restored == false && restoredAll == 0, $"Restore and RestoreAll in the same apply gave nothing back: Restore {restored?.ToString() ?? "-"}, RestoreAll {restoredAll?.ToString() ?? "-"}");
        Check(Near(Num(v[scaleP]), scaleBefore) && v.HeldBy(sightP) == "resource-rules-test",
            $"nothing changed: uniformScale {F(Num(v[scaleP]))} (was {F(scaleBefore)}), {sightP} still held by {v.HeldBy(sightP) ?? "nobody"}");
        await Steps(20);
        var guid = v.Guid.ToString();
        var lines = LogSince(logAt).Where(l => l.Contains("waits for Overrides", StringComparison.Ordinal)).ToList();
        Note($"kiln.log lines with \"waits for Overrides\": {string.Join(" | ", lines)}");
        var notChanged = lines.Count(l => l.Contains($"{scaleP} of", StringComparison.Ordinal) && l.Contains(guid, StringComparison.OrdinalIgnoreCase) &&
                                          l.Contains("was not changed for mod 'resource-rules-test'", StringComparison.Ordinal));
        var notGiven = lines.Count(l => l.Contains($"{sightP} of", StringComparison.Ordinal) && l.Contains(guid, StringComparison.OrdinalIgnoreCase) &&
                                        l.Contains("not given back", StringComparison.Ordinal));
        Check(notChanged == 1, $"kiln.log has one line for the refused Set naming {scaleP} and {guid}: {notChanged}");
        Check(notGiven == 2, $"kiln.log has one line each for the refused Restore and RestoreAll naming {sightP} and {guid}: {notGiven} (want 2)");
        Check(lines.Count == 3, $"three refusals, three lines with \"waits for Overrides\": {lines.Count}");
        Overrides.Release(Target12);
        Overrides.Release(Section12);
        v.RestoreAll();
    }
}
