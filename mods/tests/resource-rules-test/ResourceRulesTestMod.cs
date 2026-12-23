// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kiln;

namespace ResourceRulesTest;

/// <summary>
/// Lab test of the 1.0 lane v1-assets-skipped, part B: a code mod edits a resource that data rules also change, and
/// kiln.content composes the two (the bytes without rules, then the edits made before the world, then the rules' current values,
/// then the edits made while the world runs; docs/kiln/services/gamedata.md). One lab per server run, chosen by the lab's name
/// (<c>--name rr-lab&lt;N&gt;</c>, or the environment variable <c>RESOURCE_RULES_LAB</c>). Each check prints
/// <c>PASS lab&lt;N&gt;: ...</c> or <c>FAIL lab&lt;N&gt;: ...</c>; the end is one line <c>resource-rules-test done: &lt;n&gt; PASS, &lt;m&gt; FAIL</c>,
/// also when a watchdog finds a phase that never ends (a freeze). The labs' definitions and the commands:
/// /mnt/Dongus/kiln-wave/dev33/out/v1-assets-skipped/LABS.md.
/// </summary>
public sealed partial class ResourceRulesTestMod : Mod
{
    // The labs say "damage" and "speed": on a server-side creature template these stand in.
    private const string Vukah = "Enemy_Vukah_Melee";
    private const string Brain = "Enemy01BehaviorState";
    private const string Sight = "aggroSetup.viewRange";          // the pack doubles it (x2): the labs' "damage"
    private const string Cone = "aggroSetup.viewConeHalfAngle";   // labs 1-2: the edit made before the world
    private const string ScaleComp = "ScaleComponent";
    private const string Scale = "uniformScale";                  // the labs' "speed": an edit made while the world runs
    private const string Burst1 = "Explosion_Player_Spell_Fireball_1";  // the pack adds PushBackStrength: a list a rule made longer
    private const string Burst2 = "Explosion_Player_Spell_Fireball_2";
    private const string Impact = "ImpactConfiguration";
    private const string CloneB = "Kiln_RR_Clone_B";                   // the pack's clone of the Vukah: scale 1.4; viewRange 7, but its x3 rule works on the base's 18 and wins
    private static readonly Guid CloneBGuid = Guid.Parse("4d2b7e10-93c5-4f1a-b6e8-2a7c5d9e1f03");
    private const string TemplateType = "keen::ecs::TemplateResource";
    private const string PackFile = "resource-rules-test.json";
    // lab 2 turns the Vukah rule's x2 into x3 (the clone's rule is written without spaces, so it stays)
    private const string SightRuleX2 = "\"Enemy01BehaviorState.aggroSetup.viewRange\": { \"mul\": 2 }";
    private const string SightRuleX3 = "\"Enemy01BehaviorState.aggroSetup.viewRange\": { \"mul\": 3 }";
    private const string Section = "rrtest";
    private static readonly int[] Unattended = [1, 2, 4, 5, 6, 7, 9, 10, 11, 12];
    private static readonly WorldPosition Far = new(3865.8, 833.0, 1433.8);  // the copied world's base area (gamedata-test)

    private int _lab;
    private int _pass, _fail, _done;
    private volatile bool _stop;
    private bool _ready;
    private Watchdog _dog = null!;
    private IDisposable? _gateMessages;
    private volatile ModContext? _gateCtx;      // lab 11: the Gate-built helper mod's context (gate-writer/ sends it)

    // what was read and edited before the world started (bytes without rules)
    private bool _preDone;
    private string? _preWhy;
    private double _baseSight = double.NaN, _baseCone = double.NaN, _baseScale = double.NaN, _preCone = double.NaN;
    private int _preBurstCount = -1;
    private uint _preCfgId;
    private string? _preCfgPath;
    private double _preCfgBase = double.NaN, _preCfgEdit = double.NaN;
    private string? _preEditMessage;
    private Guid? _vukahGuid, _burst1Guid;
    private int _scanTick = -1000, _preTicks;

    public override void OnLoad()
    {
        _lab = LabNumber(Context.Info.Directory);
        _dog = new Watchdog(phase =>
        {
            Fail($"watchdog: \"{phase}\" did not end in its time: a freeze (the game step or a lock never came back), or what it waits for never came");
            Done();
        });
        Note($"OnLoad: lab {_lab} (from the lab's folder name rr-lab<N>, or RESOURCE_RULES_LAB); kiln.log at {KilnLog}");
        if (!Unattended.Contains(_lab))
        {
            Fail($"no lab chosen (got {_lab}): name the lab rr-lab<N>, N one of {string.Join(", ", Unattended)}; labs 3 and 8 need a game client hosting worlds");
            Done();
            return;
        }
        if (!Content.GameDataAvailable)
        {
            Fail("kiln.gamedata is not available on this server: the pack's template rules cannot apply");
            Done();
            return;
        }
        Content.RegisterSection(Section, OnSection, (_, _) => { });
        _gateMessages = Context.Messages.On("rr-gate", m => _gateCtx = m.Payload as ModContext);
        _dog.Arm("kiln.content ready (the world's registries listed and the packs applied)", 600);
        _ = PreWorld();
        Content.OnReady(ready =>
        {
            if (_ready) return;
            _ready = true;
            _ = Run();
        });
    }

    public override void OnUnload()
    {
        _stop = true;
        _dog.Stop();
        _gateMessages?.Dispose();
        try { Content.UnregisterSection(Section); } catch { }
    }

    // ------------------------------------------------------------------------------------------ before the world --

    // Tick by tick until kiln.content is ready: kiln.content marks an edit "before the world" until world_begin, which runs in
    // the same step as the ready (content.cpp), so an edit made on the tick thread while Content.Ready is false is one.
    private async Task PreWorld()
    {
        TryPreWorld();
        while (!_preDone && !_stop && !Content.Ready)
        {
            await Context.Scheduler.NextTick();
            if (Content.Ready) break;
            TryPreWorld();
        }
        if (!_preDone) _preWhy ??= "the template resources were not served before kiln.content was ready";
    }

    private void TryPreWorld()
    {
        if (_preDone) return;
        _preTicks++;
        try
        {
            if (!ReflectedResources.Available) { _preWhy = "ReflectedResources is not available yet"; return; }
            _vukahGuid ??= GuidOf(Vukah);
            _burst1Guid ??= GuidOf(Burst1);
            if ((_vukahGuid is null || _burst1Guid is null) && _preTicks - _scanTick >= 200)
            {
                _scanTick = _preTicks;
                ScanTemplates();
            }
            if (_vukahGuid is not { } vg || _burst1Guid is not { } bg) { _preWhy = $"{Vukah} or {Burst1} not found among the served templates yet"; return; }
            var v = ReflectedResources.Get(vg, TemplateType);
            var b = ReflectedResources.Get(bg, TemplateType);
            if (v is null || b is null) { _preWhy = "the templates are not served yet"; return; }
            _baseSight = Num(v[P(v, Brain, Sight)]);
            _baseCone = Num(v[P(v, Brain, Cone)]);
            _baseScale = Num(v[P(v, ScaleComp, Scale)]);
            if (double.IsNaN(_baseSight) || double.IsNaN(_baseCone) || double.IsNaN(_baseScale))
            {
                _preWhy = $"{Vukah}'s fields could not be read before the world";
                return;
            }
            var cfgs = Configs(b);
            _preBurstCount = cfgs.Count;
            Note($"before the world (tick {_preTicks}): {Vukah} {vg} serves viewRange {_baseSight}, viewConeHalfAngle {_baseCone}, " +
                 $"uniformScale {_baseScale}; {Burst1} {bg} serves {cfgs.Count} config(s): {Show(cfgs)}");
            if (_lab is 1 or 2)
            {
                _preCone = Math.Round(_baseCone + 10);
                var r = v.Set(P(v, Brain, Cone), (float)_preCone);
                _preEditMessage = r.ToString();
                if (!r.Ok) { _preWhy = $"the edit before the world was refused: {r}"; _preDone = true; return; }
            }
            if (_lab == 6)
            {
                var c = cfgs.FirstOrDefault(x => x.IsFloat && x.Id != 0) ?? cfgs.FirstOrDefault(x => !double.IsNaN(x.Value) && x.Id != 0);
                if (c is null) { _preWhy = $"{Burst1} has no numeric config to edit"; _preDone = true; return; }
                _preCfgId = c.Id;
                _preCfgPath = c.ValuePath;
                _preCfgBase = c.Value;
                _preCfgEdit = Math.Round(c.Value + 7);
                var r = b.Set(c.ValuePath, c.IsFloat ? (object)(float)_preCfgEdit : (object)(long)_preCfgEdit);
                _preEditMessage = r.ToString();
                if (!r.Ok) { _preWhy = $"the edit before the world was refused: {r}"; _preDone = true; return; }
            }
            _preDone = true;
            _preWhy = null;
            if (_preEditMessage is not null) Note($"edit before the world: {_preEditMessage}");
        }
        catch (Exception ex)
        {
            _preWhy = $"reading or editing before the world threw: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------------------------------ the run --

    private async Task Run()
    {
        try
        {
            _dog.Arm($"lab {_lab}", 600);
            if (_lab == 10) Lab10AtReady();   // at ready, before anything is awaited
            switch (_lab)
            {
                case 1: await Lab1And2(reload: false); break;
                case 2: await Lab1And2(reload: true); break;
                case 4: await Lab4(); break;
                case 5: await Lab5(); break;
                case 6: await Lab6(); break;
                case 7: await Lab7(); break;
                case 9: await Lab9(); break;
                case 10: await Lab10After(); break;
                case 11: await Lab11(); break;
                case 12: await Lab12(); break;
            }
        }
        catch (Exception ex)
        {
            Fail($"the lab threw: {ex}");
        }
        finally
        {
            Done();
        }
    }

    // The world runs and a creature can be spawned: kiln.content is ready ~11 s before the save is read.
    private async Task WorldUp()
    {
        _dog.Arm("the world running (Spawn.WorldRunning)", 300);
        while (!Spawn.WorldRunning && !_stop) await Steps(1);
        await Steps(25);
        FindWorld();
        _anchor = FindAnchor();
        _dog.Arm($"lab {_lab}", 600);
    }

    private bool RequirePreWorld(string what)
    {
        if (_preDone && _preWhy is null) return true;
        Fail($"{what}: {_preWhy ?? "the edit before the world was not made"} (tried on {_preTicks} tick(s) before kiln.content was ready)");
        return false;
    }

    // ------------------------------------------------------------------------------------------ results --

    private void Pass(string what)
    {
        Interlocked.Increment(ref _pass);
        Log.Info($"PASS lab{_lab}: {what}");
    }

    private void Fail(string why)
    {
        Interlocked.Increment(ref _fail);
        Log.Info($"FAIL lab{_lab}: {why}");
    }

    private void Check(bool ok, string what)
    {
        if (ok) Pass(what);
        else Fail(what);
    }

    private void Note(string s) => Log.Info($"resource-rules-test: lab{_lab}: {s}");

    private void Done()
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return;
        _dog.Stop();
        Log.Info($"resource-rules-test done: {Volatile.Read(ref _pass)} PASS, {Volatile.Read(ref _fail)} FAIL");
    }

    private async Task Steps(int n)
    {
        for (var i = 0; i < n && !_stop; i++) await Context.Scheduler.NextTick();
    }

    // ------------------------------------------------------------------------------------------ helpers --

    private static int LabNumber(string dir)
    {
        if (int.TryParse(Environment.GetEnvironmentVariable("RESOURCE_RULES_LAB"), out var n)) return n;
        for (var d = new DirectoryInfo(dir); d is not null; d = d.Parent)
        {
            var m = Regex.Match(d.Name, @"(?:^|[-_])lab-?(\d+)$", RegexOptions.IgnoreCase);
            if (m.Success) return int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        }
        return 0;
    }

    private Guid? GuidOf(string name)
    {
        try { if (Spawn.Available && Spawn.Lookup(name) is { } t) return t.Id; } catch { }
        try { if (Content.Ready && Content.Templates.Get(name) is { } e) return e.Guid; } catch { }
        return null;
    }

    // Before the world, when neither kiln.spawn nor kiln.gamedata knows the names yet: the templates' own debug names.
    private void ScanTemplates()
    {
        var sw = Stopwatch.StartNew();
        var seen = 0;
        foreach (var r in ReflectedResources.All(TemplateType))
        {
            seen++;
            string? name = null;
            foreach (var field in new[] { "debugName", "name" })
            {
                try { name = r[field] as string; } catch { }
                if (name is not null) break;
            }
            if (name == Vukah) _vukahGuid ??= r.Guid;
            else if (name == Burst1) _burst1Guid ??= r.Guid;
            if (_vukahGuid is not null && _burst1Guid is not null) break;
        }
        Note($"looked through {seen} served template(s) by debug name in {sw.ElapsedMilliseconds} ms: {Vukah} {_vukahGuid?.ToString() ?? "not found"}, {Burst1} {_burst1Guid?.ToString() ?? "not found"}");
    }

    private ReflectedResource Template(string name)
    {
        var guid = name switch
        {
            Vukah => _vukahGuid ??= GuidOf(name),
            Burst1 => _burst1Guid ??= GuidOf(name),
            CloneB => CloneBGuid,
            _ => GuidOf(name),
        } ?? throw new InvalidOperationException($"the template {name} is not known (kiln.spawn and kiln.gamedata have no such name)");
        return ReflectedResources.Get(guid, TemplateType) ?? throw new InvalidOperationException($"the template {name} {guid} is not served");
    }

    private static int SlotOf(ReflectedResource r, string component)
    {
        var n = r.Count("components");
        for (var i = 0; i < n; i++)
            if (r.VariantType($"components[{i}]") is { } t && (t.Name == component || t.QualifiedName.EndsWith("::" + component, StringComparison.Ordinal)))
                return i;
        throw new InvalidOperationException($"{r} has no {component} component");
    }

    private static string P(ReflectedResource r, string component, string field) => $"components[{SlotOf(r, component)}].{field}";

    private static GameType ComponentType(ReflectedResource r, string component) =>
        r.VariantType($"components[{SlotOf(r, component)}]")!.Resolved;

    private static int OffsetIn(GameType type, string path)
    {
        var t = type.Resolved;
        var off = 0;
        foreach (var seg in path.Split('.'))
        {
            var f = t.Field(seg) ?? throw new InvalidOperationException($"{t.Name} has no field {seg}");
            off += f.Offset;
            t = f.Type.Resolved;
        }
        return off;
    }

    private static double Num(object? o)
    {
        try
        {
            return o switch
            {
                null or string or bool => double.NaN,
                float f => f,
                double d => d,
                IConvertible c => c.ToDouble(CultureInfo.InvariantCulture),
                _ => double.NaN,
            };
        }
        catch { return double.NaN; }
    }

    private static bool Near(double a, double b) => !double.IsNaN(a) && !double.IsNaN(b) && Math.Abs(a - b) <= 1e-3 * Math.Max(1, Math.Abs(b));

    private static double Was(OverrideResult r)
    {
        var m = Regex.Match(r.Message, @"\(was ([^)]*)\)");
        return m.Success && double.TryParse(m.Groups[1].Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : double.NaN;
    }

    // ---- config lists (ImpactConfiguration.configValues.simple / scaled: variants of the config types, each with a configId)

    private sealed record Cfg(string List, int Index, uint Id, string ValuePath, double Value, bool IsFloat);

    private static List<Cfg> Configs(ReflectedResource r)
    {
        var all = new List<Cfg>();
        var slot = SlotOf(r, Impact);
        foreach (var arr in new[] { "simple", "scaled" })
        {
            var list = $"components[{slot}].configValues.{arr}";
            int n;
            try { n = r.Count(list); } catch { continue; }
            for (var k = 0; k < n; k++)
            {
                var ep = $"{list}[{k}]";
                GameType? t;
                try { t = r.VariantType(ep)?.Resolved; } catch { t = null; }
                if (t is null) continue;
                var id = ConfigId(r, ep);
                string path = ep;
                double value = double.NaN;
                var isFloat = false;
                foreach (var f in t.AllFields)
                {
                    if (f.Name is "configId" or "type" or "configGuid" or "objectId" or "valueFormat") continue;   // valueFormat: an enum, not the value
                    object? v;
                    try { v = r[$"{ep}.{f.Name}"]; } catch { continue; }
                    if (v is float or double or int or uint or long or ulong or short or ushort or byte or sbyte)
                    {
                        path = $"{ep}.{f.Name}";
                        value = Num(v);
                        isFloat = v is float or double;
                        break;
                    }
                }
                all.Add(new Cfg(arr, k, id, path, value, isFloat));
            }
        }
        return all;
    }

    private static uint ConfigId(ReflectedResource r, string ep)
    {
        foreach (var p in new[] { ".configId", ".configId.value" })
        {
            try
            {
                var v = r[ep + p];
                return v switch
                {
                    uint u => u,
                    int i => unchecked((uint)i),
                    long l => unchecked((uint)l),
                    ulong ul => unchecked((uint)ul),
                    IConvertible c when v is not string => c.ToUInt32(CultureInfo.InvariantCulture),
                    _ => uint.TryParse(v?.ToString()?.Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h) ? h : 0,
                };
            }
            catch { }
        }
        return 0;
    }

    private static string Show(List<Cfg> cfgs) =>
        string.Join(", ", cfgs.Select(c => $"{c.List}[{c.Index}] 0x{c.Id:x8}={(double.IsNaN(c.Value) ? "-" : c.Value.ToString(CultureInfo.InvariantCulture))}"));

    // Config names to ids, from kiln.gamedata's vocabulary (the ids are the game's, not a hash of the name).
    private static Dictionary<string, uint> ConfigIds()
    {
        var map = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        var root = JsonNode.Parse(Content.ConfigVocabulary());
        var arr = root as JsonArray ?? (root as JsonObject)?.Select(p => p.Value).OfType<JsonArray>().FirstOrDefault();
        if (arr is null) return map;
        foreach (var n in arr)
        {
            var text = n?["id"]?.ToString();
            if (text is null) continue;
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
            if (!uint.TryParse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var id)) continue;
            if (n!["alias"]?.ToString() is { Length: > 0 } a) map.TryAdd(a, id);
            if (n["names"] is JsonArray names)
                foreach (var x in names)
                    if (x?.ToString() is { Length: > 0 } s) map.TryAdd(s, id);
        }
        return map;
    }

    // ---- kiln.log

    private string KilnLog
    {
        get
        {
            var paths = new[]
            {
                Path.GetFullPath(Path.Combine(Context.DataDirectory, "..", "..", "logs", "kiln.log")),
                Path.GetFullPath(Path.Combine(Context.Info.Directory, "..", "..", "logs", "kiln.log")),
            };
            return paths.FirstOrDefault(File.Exists) ?? paths[0];
        }
    }

    private long LogSize()
    {
        try { return new FileInfo(KilnLog).Length; } catch { return 0; }
    }

    private List<string> LogSince(long offset)
    {
        try
        {
            using var f = new FileStream(KilnLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (offset > f.Length) offset = 0;
            f.Seek(offset, SeekOrigin.Begin);
            using var reader = new StreamReader(f);
            return reader.ReadToEnd().Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0).ToList();
        }
        catch (Exception ex)
        {
            Fail($"kiln.log could not be read at {KilnLog}: {ex.Message}");
            return [];
        }
    }

    // ---- running code as another mod (labs 11 and 12): Kiln's own ModInvoke.Run, which sets ModContext.CurrentMod for the
    // call. Kiln has no public way to run code as a mod on a thread of the mod's own; the lab calls the internal one.

    private static readonly MethodInfo? InvokeAs =
        typeof(Mod).Assembly.GetType("Kiln.ModInvoke")?.GetMethod("Run", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);

    private static bool RunAs(ModContext mod, Action action, string what) =>
        InvokeAs is null
            ? throw new MissingMethodException("Kiln.ModInvoke.Run (internal) is not in Kiln.Api: the lab cannot run code as a mod")
            : (bool)InvokeAs.Invoke(null, [mod, action, what])!;

    // ---- the live world: what a spawned entity's programs read

    private nuint _world, _getTemplate;
    private WorldPosition _anchor = Far;
    private int _spawned;

    private void FindWorld()
    {
        if (_world != 0) return;
        var hook = Kiln.Hooks.Detour("GetComponent", call =>
        {
            if (_world == 0) _world = call[1];
            return call.CallOriginal();
        });
        _ = World.ReadBytes(new EntityId(1), "CurrentTransform");
        hook.Remove();
        _getTemplate = Symbols.Get("GetTemplateComponent");
        Note($"world 0x{_world:X}, GetTemplateComponent 0x{_getTemplate:X}");
    }

    private WorldPosition FindAnchor()
    {
        foreach (var filter in new[] { "FlameAltar", "Altar", "Townsfolk" })
            foreach (var id in Spawn.FindByName(filter, max: 4))
                if (Spawn.Inspect(id) is { } info)
                {
                    Note($"spawn anchor: {info.TemplateName} (entity {id}) at {info.Position}");
                    return info.Position with { X = info.Position.X + 12 };
                }
        Note($"spawn anchor: none found, using {Far}");
        return Far;
    }

    private async Task<EntityId> SpawnOne(string template)
    {
        var n = ++_spawned;
        var at = _anchor with { Z = _anchor.Z + 4 * n };
        var e = await Spawn.Entity(template, at, 0, new SpawnOptions { Tag = "resource-rules-test", Flags = SpawnFlags.Transient });
        await Steps(5);
        return e;
    }

    private unsafe nuint TemplateComponent(string component, EntityId e) =>
        _world != 0 && _getTemplate != 0 ? ((delegate* unmanaged<nuint, uint, uint, nuint>)_getTemplate)(_world, World.ComponentHash(component), e.Value) : 0;

    private static unsafe float ReadF32(nuint a) => *(float*)a;

    private sealed record Live(double Sight, double Cone, double Scale, string How)
    {
        public override string ToString() =>
            $"viewRange {Sight.ToString(CultureInfo.InvariantCulture)}, viewConeHalfAngle {Cone.ToString(CultureInfo.InvariantCulture)}, " +
            $"uniformScale {Scale.ToString(CultureInfo.InvariantCulture)} ({How})";
    }

    // The creature's AI reads its template's Enemy01BehaviorState (GetTemplateComponent: the template slot); its scale is its own
    // ScaleComponent, copied from the template at spawn.
    private Live ReadLive(EntityId e, ReflectedResource layout)
    {
        var brainType = ComponentType(layout, Brain);
        var brain = TemplateComponent(Brain, e);
        var sight = brain != 0 ? ReadF32(brain + (nuint)OffsetIn(brainType, Sight)) : double.NaN;
        var cone = brain != 0 ? ReadF32(brain + (nuint)OffsetIn(brainType, Cone)) : double.NaN;
        var own = World.ReadBytes(e, ScaleComp);
        double scale;
        string how;
        if (own is { Length: >= 4 })
        {
            scale = BitConverter.ToSingle(own, 0);
            how = $"entity {e}: GetTemplateComponent({Brain}) = 0x{brain:X}, its own {ScaleComp}";
        }
        else
        {
            var t = TemplateComponent(ScaleComp, e);
            scale = t != 0 ? ReadF32(t) : double.NaN;
            how = $"entity {e}: GetTemplateComponent({Brain}) = 0x{brain:X}, the template's {ScaleComp}";
        }
        return new Live(sight, cone, scale, how);
    }

    // ---- a phase that must end: the watchdog runs on its own thread, so a frozen tick thread still ends the run

    private sealed class Watchdog
    {
        private readonly object _gate = new();
        private readonly Action<string> _expired;
        private string _phase = "";
        private DateTime _deadline = DateTime.MaxValue;
        private volatile bool _stopped;

        public Watchdog(Action<string> expired)
        {
            _expired = expired;
            new Thread(Loop) { IsBackground = true, Name = "resource-rules-test watchdog" }.Start();
        }

        public void Arm(string phase, int seconds)
        {
            lock (_gate)
            {
                _phase = $"{phase} ({seconds} s)";
                _deadline = DateTime.UtcNow.AddSeconds(seconds);
            }
        }

        public void Stop() => _stopped = true;

        private void Loop()
        {
            while (!_stopped)
            {
                Thread.Sleep(500);
                string? phase = null;
                lock (_gate)
                {
                    if (DateTime.UtcNow > _deadline)
                    {
                        phase = _phase;
                        _deadline = DateTime.MaxValue;
                    }
                }
                if (phase is not null && !_stopped)
                {
                    try { _expired(phase); } catch { }
                    return;
                }
            }
        }
    }
}
