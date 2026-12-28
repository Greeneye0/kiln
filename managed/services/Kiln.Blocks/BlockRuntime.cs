// SPDX-License-Identifier: MIT
// What blocks need while the game runs:
//  - config values and tooltip rows of items they made (a pack document, applied at every content application)
//  - weapons' OnHit: a program that follows the wielder. The game starts an item's own program only from equipment.impactEntity,
//    which every weapon needs for its stats (Base_Impact_Equipment), and perk programs only once an enhancement is unlocked; so Kiln
//    runs it beside them, for as long as the item is in an equipment slot, reading the game's own OnHit stream.
using System.Text.Json.Nodes;

namespace Kiln;

/// <summary>What the content-ready pass of a mod's blocks asks of the game: kiln.content's readiness and definitions, the late programs' game
/// values, rules. The game's own by default; the tests of a kind's plan replace it (managed/tests/Kiln.Blocks.Tests/KindApplyTests.cs).</summary>
internal interface IReadyHost
{
    /// <summary>Runs <paramref name="run"/> on the tick once content is ready, and again for each content application or while
    /// <paramref name="again"/> says so; <paramref name="run"/> returns false to be tried again.</summary>
    void OnReady(Func<bool> run, Func<bool> again);
    /// <summary>Runs <paramref name="run"/> once, <paramref name="steps"/> steps from now, on the tick thread.</summary>
    void After(int steps, Action run);
    bool ModLoaded(string mod);
    IReadOnlyList<GameDataDefinition> GameDataDefinitions();
    IReadOnlyList<ContentDefinition> ContentDefinitions();
    IReadOnlyList<ContentDefinition> Placeholders();
    /// <summary>The GUID a late program's reference to the game's data stands for, or null when the game has no such entry.</summary>
    Guid? ResolveLate(LateRef r);
    /// <summary>Serves a finished program under <paramref name="owner"/>.</summary>
    void RegisterProgram(ulong owner, Guid guid, byte[] blob);
    /// <summary>Programs were served: kiln.abilities looks again.</summary>
    void ProgramsChanged();
    /// <summary>Applies a rules document under <paramref name="owner"/>; what could not be applied, one line each.</summary>
    IReadOnlyList<string> ApplyRules(ulong owner, string json, string source);
    void CheckBalancing();
    /// <summary>An item's tooltip rows as kiln.gamedata reads them (its <c>uiValues</c>), or null when the item is not there.</summary>
    JsonArray? ItemRows(string item) => null;
    /// <summary>An item's 32-bit id by its game name, or null when the item is not there.</summary>
    uint? ItemId(string item) => null;
}

internal static class BlockRuntime
{
    private static readonly object Gate = new();
    private static readonly Dictionary<uint, (Guid Program, string Name)> Weapons = new();
    private static Dictionary<uint, (Guid Program, string Name)>? _weaponSnapshot;
    private static uint[] _equippedActors = [];
    private static readonly HashSet<(uint, uint)> SeenWeapons = [];
    private static readonly List<CloakRuntime.Wanted> CloakPrograms = [];
    private static readonly Dictionary<uint, ModBlocks> WeaponOwners = new();
    // the OnHit program entity of each held weapon, with its serial: the program can die first (its area, its wielder) and
    // the game hands its id out again
    private static readonly Dictionary<(uint Actor, uint Item), EntityRef> Running = new();
    private static readonly HashSet<(uint Actor, uint Item)> Starting = new();
    private static IDisposable? _tick;
    private static bool _checked;

    /// <summary>The game, for the content-ready pass. Tests replace it.</summary>
    internal static IReadyHost Host = new GameReadyHost();

    private sealed class GameReadyHost : IReadyHost
    {
        public void OnReady(Func<bool> run, Func<bool> again) => BlocksBridge.OnReady(run, again);
        public void After(int steps, Action run) => BlocksBridge.After(steps, run);
        public bool ModLoaded(string mod) => Mods.IsLoaded(mod);
        public IReadOnlyList<GameDataDefinition> GameDataDefinitions() => Content.GameDataDefinitions();
        public IReadOnlyList<ContentDefinition> ContentDefinitions() => NewContent.Definitions();
        public IReadOnlyList<ContentDefinition> Placeholders() => NewContent.Placeholders();
        public Guid? ResolveLate(LateRef r) => BlockRuntime.ResolveLate(r);
        public void RegisterProgram(ulong owner, Guid guid, byte[] blob) => Assets.RegisterAs(owner, new AssetKey(guid, 0xd4922d88u), blob);
        public void ProgramsChanged()
        {
            if (Abilities.Available) Abilities.Programs.Refresh();
        }
        public IReadOnlyList<string> ApplyRules(ulong owner, string json, string source) => BlocksBridge.ApplyAs(owner, json, source).Errors;
        public void CheckBalancing() => BlockRuntime.CheckBalancing();
        public JsonArray? ItemRows(string item)
        {
            try { return Content.ItemData.Get(item)?.GetJson("uiValues")?["value"] as JsonArray; }
            catch (KeyNotFoundException) { return null; }
        }
        public uint? ItemId(string item) => Content.ItemData.Get(item)?.Id;
    }

    private const int EquipmentSlots = 11, SlotStride = 0x48;

    public static void AddWeapon(ModBlocks mod, uint itemId, Guid program, string name)
    {
        lock (Gate)
        {
            WeaponOwners[itemId] = mod.Authored;
            Weapons[itemId] = (program, name);
            _weaponSnapshot = null;
            _tick ??= BlocksBridge.AddTick("kiln blocks", OnTick);
        }
    }

    /// <summary>The equipment pass runs from now on (a worn cloak's programs: CloakRuntime.cs).</summary>
    internal static void EnsureTick()
    {
        lock (Gate) _tick ??= BlocksBridge.AddTick("kiln blocks", OnTick);
    }

    /// <summary>The weapons as they are, in a copy the equipment pass keeps until one is added or taken away.</summary>
    internal static IReadOnlyDictionary<uint, (Guid Program, string Name)> WeaponsNow()
    {
        lock (Gate) return _weaponSnapshot ??= new(Weapons);
    }

    // The next equipment pass ends programs already running, just as when the wielder puts the weapon away.
    public static void ForgetWeapons(ModBlocks mod)
    {
        lock (Gate)
            foreach (var (item, owner) in WeaponOwners.ToArray())
                if (ReferenceEquals(owner, mod))
                {
                    WeaponOwners.Remove(item);
                    Weapons.Remove(item);
                    _weaponSnapshot = null;
                }
    }

    public static void AddRules(ModBlocks mod, string section, string entry, JsonObject rules)
    {
        lock (Gate) mod.ReadyRules.Add((section, entry, rules));
        Hook(mod);
    }

    /// <summary>A program with values only the running game knows: finished and registered when content is ready.</summary>
    public static void AddLate(ModBlocks mod, Guid program)
    {
        lock (Gate) mod.LatePending.Add(program);
        Hook(mod);
    }

    /// <summary>A clone's reference to such a program: set once the program is there.</summary>
    public static void AddLateRule(ModBlocks mod, string section, string entry, string path, Guid program)
    {
        lock (Gate) mod.LateRules.Add((section, entry, path, program));
        Hook(mod);
    }

    /// <summary>A game VFX named by a block: what it stands for is the game's data, read when content is ready.</summary>
    public static void AddVfxLate(ModBlocks mod, VfxLate late)
    {
        lock (Gate) mod.VfxLates.Add(late);
        Hook(mod);
    }

    /// <summary>A status with the icon of a game status: the icon is the game's data, read when content is ready.</summary>
    public static void AddIcon(ModBlocks mod, string buff, string source, string block) => AddIcon(mod, "buffs", buff, Content.Buffs, source, block);

    /// <summary>A block with the icon of a game entry of the same section.</summary>
    public static void AddIcon(ModBlocks mod, string section, string entry, GameDataRegistry registry, string source, string block)
    {
        lock (Gate) mod.Icons.Add((section, entry, registry, source, block));
        Hook(mod);
    }

    /// <summary>A status's or a perk's own PNG icon: served on a client, named on both sides, once content is ready.</summary>
    public static void AddOwnIcon(ModBlocks mod, OwnIcon icon)
    {
        lock (Gate) mod.OwnIcons.Add(icon);
        // at once: the UI cache learns the key a few frames after this, and the sooner the less a buff bar shows the starter's
        BlockIcons.Serve(mod, icon, text => { lock (mod.Errors) mod.Errors.Add(text); BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {text}"); });
        Hook(mod);
    }

    /// <summary>Something to look at once content is ready: what a block names is known then, and what is wrong with it goes to <paramref name="check"/>'s argument, by name.</summary>
    public static void AddReady(ModBlocks mod, Action<Action<string>> check)
    {
        lock (Gate) mod.ReadyChecks.Add(check);
        Hook(mod);
    }

    internal static void Hook(ModBlocks mod)
    {
        mod.RulesDirty = true;
        // a kind's plan that is only staged runs nothing yet: its pass starts when the plan is applied (Promote)
        if (mod.StagesFor != null && !mod.Promoted)
        {
            mod.HookWanted = true;
            return;
        }
        lock (Gate)
        {
            if (mod.ReadyHooked) return;
            mod.ReadyHooked = true;
        }
        Host.OnReady(() =>
        {
            try { return ApplyRules(mod); }
            catch (Exception e) when (e is not OutOfMemoryException && mod.Settle != null)
            {
                // a plan that waits for this pass is told: it does not stay pending for a pass that will not come again
                if (Interlocked.Exchange(ref mod.Settle, null) is { } settle) settle([$"its pass at content ready failed: {e.Message}"]);
                throw;
            }
        }, () => mod.RulesDirty || MoveApplications.NeedsReady(mod));
    }

    internal static Guid? ResolveLate(LateRef r)
    {
        if (r.Kind != "status") return Content.Templates.Get(r.Value)?.Guid;
        // the game's data has only a buff's id; its GUID is known when something refers to it. The natives only ever hash the reference to the id
        // (applyBuff [dis]: FNV-1a of the 16 bytes, then getBuffType), so any 16 bytes with that hash are the reference to it.
        if (Content.Buffs.Get(r.Value) is not { } buff) return null;
        return buff.Guid != Guid.Empty ? buff.Guid : BlockIds.WithFnv(buff.Id);
    }

    private static void FinishLate(ModBlocks mod, Action<string> problem)
    {
        List<Guid> todo;
        lock (Gate)
        {
            todo = mod.LatePending.ToList();
            mod.LatePending.Clear();
        }
        foreach (var guid in todo)
        {
            if (!mod.LateBuilders.TryGetValue(guid, out var b)) continue;
            var blob = b.Finish(guid, Host.ResolveLate, out var failed);
            if (blob == null)
            {
                lock (Gate) mod.LateFailed.Add(guid);
                problem($"block {failed!.Block}, {failed.Path}: {RunningGame.NoNamed(failed.Noun, failed.Value)}");  // b-332: names the build
                continue;
            }
            if (mod.Programs.TryGetValue(guid, out var had)) mod.Programs[guid] = (had.Key, blob, had.Listing);
            Host.RegisterProgram(mod.Owner, guid, blob);
            BlocksBridge.Log(LogLevel.Info, $"blocks: {mod.Id}: program {had.Key} finished with the game's values");
        }
        if (todo.Count > 0) Host.ProgramsChanged();
    }


    // What a game VFX's name stands for, and a client's first play of each VFX of this mod: nothing shows until a VFX's pipelines exist, and what an effect spawns may be gone by then.
    private static void FinishVfx(ModBlocks mod, Action<string> problem)
    {
        List<VfxLate> lates;
        lock (Gate) lates = mod.VfxLates.Where(l => !l.Done).ToList();
        foreach (var late in lates)
        {
            late.Done = true;
            var v = late.Vfx;
            if (VfxData.ResolveGame(v.GameName!) is { } resolved)
            {
                // a game VFX's parameters are checked against its layout once its name says which VFX it is
                try { late.Fill(resolved); }
                catch (ArgumentException e) { problem($"block {v.Owner}, {v.Path}.parameters: {e.Message}"); }
            }
            else problem($"block {v.Owner}, {v.Path}: {RunningGame.NoNamed("VFX", v.GameName!)}; a VFX is named by a template that carries one, a sequence that plays one, or a GUID");
        }
        if (mod.VfxPreloaded || !BlocksBridge.HasService("kiln.vfx", 1)) return;
        mod.VfxPreloaded = true;
        foreach (var h in mod.Handles.Values.OfType<VfxBlockHandle>().Where(h => h.Status == VfxBlockStatus.Registered)) Vfx.Preload(h);
    }

    // Done once every clone of the mod is in the world: a rule can then name a clone.
    /// <summary>A kind's plan was applied: its ledger takes part from now on.</summary>
    internal static void Promote(ModBlocks plan)
    {
        plan.Promoted = true;
        if (plan.HookWanted) Hook(plan);
    }

    private static bool ApplyRules(ModBlocks mod)
    {
        if (mod.Revoked) return true;   // a plan that was taken back: nothing of it is applied again
        if (!Host.ModLoaded(mod.Id)) return true;
        var prefix = mod.Id + ".";
        var clones = Host.GameDataDefinitions().Where(d => d.Name.StartsWith(prefix, StringComparison.Ordinal)).ToList();
        if (clones.Any(d => d.State is "pending" or "waiting")) return false;
        mod.RulesDirty = false;
        var pass = ++mod.Passes;
        Host.CheckBalancing();
        void Problem(string text)
        {
            BlocksBridge.Log(LogLevel.Error, $"blocks: {mod.Id}: {text}");
            lock (mod.Errors) mod.Errors.Add(text);
            mod.ReportDirty = true;
        }
        FinishLate(mod, Problem);
        FinishVfx(mod, Problem);
        List<Action<Action<string>>> checks;
        lock (Gate)
        {
            checks = mod.ReadyChecks.ToList();
            mod.ReadyChecks.Clear();
        }
        foreach (var check in checks) check(Problem);
        MoveApplications.Ready(mod, Problem);
        var doc = new JsonObject { ["format"] = 1 };
        GearRuntime.Ready(mod, doc, Problem);
        lock (Gate)
        {
            foreach (var (section, entry, rules) in mod.ReadyRules)
            {
                if (rules.Count == 0) continue;     // a game VFX's name that stands for nothing, which has its own error
                var sec = (doc[section] ??= new JsonObject()).AsObject();
                if (sec[entry] is JsonObject have)
                    foreach (var (k, v) in rules) have[k] = v?.DeepClone();
                else sec[entry] = rules.DeepClone();
            }
            foreach (var (section, entry, path, program) in mod.LateRules)
            {
                if (mod.LateFailed.Contains(program)) continue;
                var sec = (doc[section] ??= new JsonObject()).AsObject();
                ((sec[entry] ??= new JsonObject()).AsObject())[path] = program.ToString();
            }
        }
        List<(string Section, string Entry, GameDataRegistry Registry, string Source, string Block)> icons;
        lock (Gate) icons = mod.Icons.ToList();
        foreach (var (section, entry, registry, source, block) in icons)
        {
            if (registry.Get(source)?.GetJson("icon")?["value"] is not { } icon)
            {
                var text = $"block {block}, icon: {RunningGame.NoNamed(section == "buffs" ? "status" : "perk", source)}";  // b-332
                bool known;
                lock (mod.Errors) known = mod.Errors.Contains(text);
                if (!known) Problem(text);
                continue;
            }
            var sec = (doc[section] ??= new JsonObject()).AsObject();
            ((sec[entry] ??= new JsonObject()).AsObject())["icon"] = icon.DeepClone();
        }
        List<OwnIcon> own;
        lock (Gate) own = mod.OwnIcons.ToList();
        foreach (var icon in own)
        {
            BlockIcons.Serve(mod, icon, Problem);
            if (BlockIcons.Rule(mod, icon, Problem) is not { } named) continue;
            var sec = (doc[icon.Section] ??= new JsonObject()).AsObject();
            ((sec[icon.Entry] ??= new JsonObject()).AsObject())["icon"] = named;
        }
        // A big document goes in parts: each holds the store lock while it applies, and a game thread that needs the lock (a drop table the
        // game loads) waits for one part at most.
        foreach (var part in Parts(doc, 500))
        {
            foreach (var e in Host.ApplyRules(mod.Owner, part.ToJsonString(), $"blocks of {mod.Id}")) Problem(e);
        }
        // routed weapons: each applied generation is written again in a content transaction of its own and read back; one that does not hold
        // is taken back and says so in its status
        MoveApplications.Replay(mod, Problem);
        // what kiln.content and kiln.gamedata could not take of a definition: a block's author reads it here, by name. An item's reference
        // to a clone is retried every 2 s: look when that has passed.
        // A kind's plan looks at its own definitions only (its ledger shares the mod's id), takes their warnings as warnings, and is told
        // once what its pass found: then it is applied, or refused and taken back (KindApply).
        var plan = mod.PlanDefinitions;
        bool Mine(string name) => plan == null ? name.StartsWith(prefix, StringComparison.Ordinal) : plan.Contains(name);
        void Warn(string text)
        {
            if (plan == null)
            {
                Problem(text);
                return;
            }
            lock (mod.Warnings)
            {
                if (mod.Warnings.Contains(text)) return;
                mod.Warnings.Add(text);
            }
            mod.ReportDirty = true;
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
        }
        Host.After(150, () =>
        {
            foreach (var d in Host.GameDataDefinitions().Where(d => Mine(d.Name)))
            {
                if (d.Error is { Length: > 0 } err) Problem($"{d.Name}: {err}");
                foreach (var w in d.Warnings) Warn($"{d.Name}: {w}");
            }
            foreach (var d in Host.ContentDefinitions().Where(d => !d.IsPlaceholder && Mine(d.Name)))
            {
                if (d.Problem is { Length: > 0 } err) Problem($"{d.Name}: {err}");
                foreach (var w in d.Warnings) Warn($"{d.Name}: {w}");
            }
            if (plan == null) WarnRenames(mod, prefix);
            if (pass >= mod.SettleFrom && Interlocked.Exchange(ref mod.Settle, null) is { } settle)
            {
                List<string> errors;
                lock (mod.Errors) errors = [.. mod.Errors];
                settle(errors);
            }
        });
        return true;
    }

    // A rules document in parts of at most `entries` entries, each entry whole (the document's own nodes move into the parts).
    private static IEnumerable<JsonObject> Parts(JsonObject doc, int entries)
    {
        var part = new JsonObject { ["format"] = 1 };
        int n = 0, made = 0;
        foreach (var (section, body) in doc.ToList())
        {
            if (body is not JsonObject of) continue;
            foreach (var (entry, rules) in of.ToList())
            {
                if (n == entries)
                {
                    yield return part;
                    made++;
                    part = new JsonObject { ["format"] = 1 };
                    n = 0;
                }
                of.Remove(entry);
                ((part[section] ??= new JsonObject()).AsObject())[entry] = rules;
                n++;
            }
        }
        if (n > 0 || made == 0) yield return part;
    }

    // A block's ids come from its name, so a rename without Was is a new block: stacks of the old item stay as a placeholder, and what was placed
    // of it is gone from the world with its next save (Kiln.Content's GameDataMissing.Placed.cs copies the world before that).
    private static void WarnRenames(ModBlocks mod, string prefix)
    {
        var missing = Host.Placeholders().Where(d => MissingContent.ForThisWorld(d) && d.Mod == mod.Id && d.Name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(d => (Name: d.Name[prefix.Length..], Places: d.DefinitionJson is { } json && GameDataMissing.PlacedEntity(json) is not null))
            .OrderBy(x => x.Name, StringComparer.Ordinal).ToList();
        if (missing.Count == 0) return;
        var text = MissingText(mod.Id, [.. missing.Select(m => m.Name)], [.. missing.Where(m => m.Places).Select(m => m.Name)]);
        lock (mod.Warnings)
        {
            if (mod.Warnings.Contains(text)) return;
            mod.Warnings.Add(text);
        }
        mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: {text}");
    }

    internal static string MissingText(string mod, IReadOnlyList<string> gone, IReadOnlyList<string> places)
    {
        static string List(IReadOnlyList<string> names) => string.Join(", ", names.Take(8)) + (names.Count > 8 ? $" and {names.Count - 8} more" : "");
        var text = $"this world holds items no block of {mod} makes any more: {List(gone)}. Stacks of them stay as [Missing: ...]. ";
        if (places.Count > 0)
            text += $"What was placed in the world from {List(places)} does not stay: the game leaves it out, with what is in it, and the world's next save makes " +
                    "that final (\"missing gamedata\" in kiln.log says whether the world is copied before that, and where). If a block has an error, repair it before you play on. ";
        return text + $"If you renamed the block, say Was = \"{gone[0]}\" on it (\"was\" in JSON)" +
               (places.Count > 0 ? " and restore that copy: stacks and placed things then belong to it again" : ": saves keep it");
    }

    // The two numbers a spell's and a weapon's power follow from are the game's. A game update that changes them must not silently
    // change what authors wrote: they are read once, through the balance registry (balance.gear, the Gate's one reader), and a
    // change is reported; later computations follow the game's numbers (GearMath.Follow).
    internal static void CheckBalancing()
    {
        if (_checked) return;
        _checked = true;
        CheckCurve(damage: true, armor: false);
    }

    /// <summary>Reads balance.gear through the registry and reports what differs from the numbers Kiln shipped. On the tick
    /// thread before the registry's values are prepared the read is made again on a worker (it never waits on the tick).</summary>
    internal static void CheckCurve(bool damage, bool armor)
    {
        var c = GearMath.FromRegistry(out var why, out var preparing);
        if (c is null && preparing)
        {
            ThreadPool.UnsafeQueueUserWorkItem(_ => CheckCurve(damage, armor), null);
            return;
        }
        if (c is not { } curve)
        {
            if (damage) BlocksBridge.Log(LogLevel.Warn, $"blocks: cannot read the game's damage curve: {why}");
            if (armor) BlocksBridge.Log(LogLevel.Warn, $"blocks: cannot read the game's armour curve: {why}");
            return;
        }
        var shipped = GearMath.Curve.Shipped;
        if (damage && !curve.DamageAsShipped)
            BlocksBridge.Log(LogLevel.Warn, $"blocks: the game's damage curve changed (seed {curve.Seed}, creep {curve.Creep}; Kiln.Blocks was made for {shipped.Seed}, {shipped.Creep}): tooltips of blocks lowered before this are off; Kiln follows the game's numbers from here");
        if (armor && !curve.ArmorAsShipped)
            BlocksBridge.Log(LogLevel.Warn, $"blocks: the game's armour curve changed (offset {curve.ArmorOffset}, gradient {curve.ArmorGradient}; Kiln.Blocks was made for {shipped.ArmorOffset}, {shipped.ArmorGradient}): tooltips of armor blocks lowered before this are off; Kiln follows the game's numbers from here");
        if (!GearMath.Follow(curve))
            BlocksBridge.Log(LogLevel.Warn, $"blocks: the game's damage seed {curve.Seed} is not a whole number: Kiln keeps {shipped.Seed}");
    }

    // What `kiln blocks` reads: each mod's blocks as they were lowered, with their programs as listings and what went wrong.
    internal static void WriteReports()
    {
        foreach (var mod in Blocks.AllMods)
        {
            if (!mod.ReportDirty) continue;
            mod.ReportDirty = false;
            try
            {
                var blocks = new JsonObject();
                foreach (var (name, lowered) in mod.Lowered.OrderBy(x => x.Key, StringComparer.Ordinal)) blocks[name] = lowered.DeepClone();
                var programs = new JsonObject();
                foreach (var (guid, (key, _, listing)) in mod.Programs.OrderBy(x => x.Value.Key, StringComparer.Ordinal))
                    programs[guid.ToString()] = new JsonObject { ["key"] = key, ["listing"] = listing };
                JsonArray Texts(List<string> list)
                {
                    lock (list) return new JsonArray(list.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                }
                var doc = new JsonObject { ["format"] = 1, ["mod"] = mod.Id, ["blocks"] = blocks, ["programs"] = programs, ["errors"] = Texts(mod.Errors), ["warnings"] = Texts(mod.Warnings) };
                var file = BlocksBridge.BlockReportFile(mod.Id);
                var id = mod.Id;
                // off the tick (HTR, 2026-12-10: a write on the server tick waits for the disk); a report that waits is replaced
                OffTickWriter.Write(file, doc.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }),
                    e => BlocksBridge.Log(LogLevel.Warn, $"blocks: {id}: the report for `kiln blocks` was not written: {e.Message}"));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: {mod.Id}: the report for `kiln blocks` was not written: {e.Message}");
            }
        }
    }

    /// <summary>What the content sync sends a Kiln client. For tests.</summary>
    internal static string? SyncExport() => BlocksBridge.SyncExport();

    // ---- sounds: a program says kiln.Signal(position, tag), the server relays the cue to Kiln clients near it ------------------------------------

    private static readonly Dictionary<uint, (string Mod, string Sound)> Sounds = new();
    private static IDisposable? _signals;
    private const uint SoundTagBit = SignalTags.Sound;

    public static uint SoundTag(string mod, string sound)
    {
        var tag = SoundTagBit | (BlockIds.Fnv(System.Text.Encoding.UTF8.GetBytes($"{mod}|{sound}")) & 0xFFFF);
        lock (Gate)
        {
            Sounds[tag] = (mod, sound);
        }
        return tag;
    }

    // From the service's own tick, so that the subscription is the service's: a mod's would end with the mod, and other mods' sounds with it.
    internal static void SubscribeSignals()
    {
        lock (Gate)
            if (Sounds.Count > 0) _signals ??= Events.On<ImpactSignalEvent>(OnSignal);
    }

    private static void OnSignal(ImpactSignalEvent e)
    {
        if (e.Value.Length < 12) return;
        if ((e.Tag & 0xFFFF0000) != SoundTagBit) return;
        (string Mod, string Sound) s;
        lock (Gate)
            if (!Sounds.TryGetValue(e.Tag, out s)) return;
        try
        {
            if (!Sound.Available) return;
            var colon = s.Sound.IndexOf(':');
            var cue = Guid.TryParse(s.Sound, out var guid) ? SoundId.Of(guid)
                : colon > 0 ? SoundId.Named(s.Sound[..colon], s.Sound[(colon + 1)..]) : SoundId.Named(s.Mod, s.Sound);
            Sound.PlayAt(cue, new WorldPosition(BitConverter.ToSingle(e.Value, 0), BitConverter.ToSingle(e.Value, 4), BitConverter.ToSingle(e.Value, 8)));
        }
        catch (Exception ex)
        {
            BlocksBridge.Log(LogLevel.Warn, $"blocks: {s.Mod}: the sound \"{s.Sound}\" did not play: {ex.Message}");
        }
    }

    private static void OnTick(ulong step)
    {
        if (step % 6 != 2 || !Spawn.WorldRunning) return;
        CheckProgramWorld(Lifecycle.ServerSession);
        var weapons = WeaponsNow();
        if (weapons.Count == 0 && Running.Count == 0 && !CloakRuntime.Any) return;
        var seen = SeenWeapons;
        seen.Clear();
        var count = weapons.Count == 0 ? 0 : World.FindInto("Equipment", ref _equippedActors);
        Span<byte> eq = stackalloc byte[16 + (EquipmentSlots - 1) * SlotStride + sizeof(uint)];
        for (var i = 0; i < count; i++)
        {
            var actor = new EntityId(_equippedActors[i]);
            var full = World.TryReadAt(actor, "Equipment", 0, eq);
            for (var slot = 0; slot < EquipmentSlots; slot++)
            {
                var at = 8 + slot * SlotStride + 8;
                var bytes = eq.Slice(at, sizeof(uint));
                if (!full && !World.TryReadAt(actor, "Equipment", at, bytes)) break;
                var item = BitConverter.ToUInt32(bytes);
                if (item == 0 || !weapons.TryGetValue(item, out var w)) continue;
                var key = (actor.Value, item);
                seen.Add(key);
                if (!Running.ContainsKey(key) && Starting.Add(key)) _ = Start(actor, key, w.Program, w.Name);
            }
        }
        if (CloakRuntime.Any)
        {
            CloakPrograms.Clear();
            CloakRuntime.Collect(CloakPrograms);
            foreach (var w in CloakPrograms)
            {
                var key = (w.Wearer.Value, w.Key);
                seen.Add(key);
                if (!Running.ContainsKey(key) && Starting.Add(key)) _ = Start(w.Wearer, key, w.Program, w.Name);
            }
        }
        Sweep(Running, seen, Alive, e =>
        {
            // A missing incarnation may leave IsAlive true. Destruction requires a positive match.
            if (RefOf(e.Id) == e) Spawn.Destroy(e.Id);
        });
    }

    /// <summary>The programs of weapons no longer held go, the live ones destroyed (never an entity that has the id now);
    /// a program gone while its weapon is held is forgotten, so the next pass starts it again.</summary>
    internal static void Sweep(Dictionary<(uint, uint), EntityRef> running, IReadOnlySet<(uint, uint)> seen, Func<EntityRef, bool> alive,
        Action<EntityRef> destroy)
    {
        // Dictionary permits removal during enumeration. Defer the destroy callbacks until
        // afterwards, so they can start new programs without invalidating this pass.
        List<EntityRef>? remove = null;
        foreach (var (key, program) in running)
        {
            var held = seen.Contains(key);
            var live = alive(program);
            if (held && live) continue;
            running.Remove(key);
            if (!held && live && program.HasSerial) (remove ??= []).Add(program);
        }
        if (remove is null) return;
        foreach (var program in remove)
        {
            try { destroy(program); }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or SpawnException)
            {
                BlocksBridge.Log(LogLevel.Warn, $"blocks: could not remove OnHit program {program}: {e.Message}");
            }
        }
    }

    private static long _programWorld;

    internal static void CheckProgramWorld(long session)
    {
        if (_programWorld == session) return;
        _programWorld = session;
        Starting.Clear();
        Running.Clear();
    }

    private static bool Alive(EntityRef r)
    {
        try { return r.IsAlive; }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException) { return true; }
    }

    private static async Task Start(EntityId actor, (uint, uint) key, Guid program, string name)
    {
        var world = _programWorld;
        try
        {
            var at = World.Position(actor);
            if (at is null) return;
            var e = await Abilities.RunProgram(program, at.Value, new ImpactOptions { Root = actor, Tag = "blocks-onhit" });
            if (world == Lifecycle.ServerSession) Running[key] = RefOf(e);
        }
        catch (Exception ex)
        {
            BlocksBridge.Log(LogLevel.Error, $"blocks: {name}: the OnHit program did not start on {actor}: {ex.Message}");
        }
        finally
        {
            if (world == _programWorld) Starting.Remove(key);
        }
    }

    private static EntityRef RefOf(EntityId e)
    {
        try { return EntityRef.Of(e) is { IsNone: false } r ? r : new EntityRef(e, 0); }
        catch (Exception ex) when (ex is KilnUnavailableException or InvalidOperationException) { return new EntityRef(e, 0); }
    }

    /// <summary>For tests: the entity running a weapon's OnHit for an actor, or none.</summary>
    public static EntityId OnHitEntity(EntityId actor, uint item) => Running.TryGetValue((actor.Value, item), out var e) ? e.Id : EntityId.None;
}
