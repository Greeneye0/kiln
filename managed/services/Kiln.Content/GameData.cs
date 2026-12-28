// SPDX-License-Identifier: MIT
// Managed face of kiln.gamedata (native/core/abi/services/kiln_gamedata.h; guide docs/kiln/services/gamedata.md):
// templates, arsenals, sequences, buffs, perks and skill nodes as registries (Content.Templates, ...), item config
// values (item.Config("ManaCost")), and pack sections of other services (Content.RegisterSection).
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal static unsafe class GameDataNative
{
    public const string Service = "kiln.gamedata";
    public const uint Version = 1;

    [StructLayout(LayoutKind.Sequential)]
    public struct Entry  // 56 bytes
    {
        public uint Size;
        public uint Section;
        public uint Id;
        public uint Flags;
        public NativeStr Name;
        public ulong Address;
        public fixed byte Guid[16];
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Status;
        public delegate* unmanaged[Cdecl]<uint, uint> Count;
        public delegate* unmanaged[Cdecl]<uint, uint, Entry*, int> EntryAt;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, Entry*, int> Find;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeStr, ContentNative.Value*, ContentNative.Value*, int> Get;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeStr, byte*, nuint, nuint*, int> GetJson;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, NativeStr, ContentNative.Value*, int> Set;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, NativeStr, NativeStr, byte*, nuint, nuint*, int> SetJson;
        public delegate* unmanaged[Cdecl]<ulong, uint, uint, NativeStr, int> Reset;
        public delegate* unmanaged[Cdecl]<uint, uint, NativeStr, uint, byte*, nuint, nuint*, int> Fields;
        public delegate* unmanaged[Cdecl]<uint, NativeStr, NativeStr, byte*, nuint, nuint*, int> Dump;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Configs;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, delegate* unmanaged[Cdecl]<void*, NativeStr, NativeStr, NativeStr, NativeStr, ulong, uint, byte*, nuint, nuint*, int>, delegate* unmanaged[Cdecl]<void*, NativeStr, NativeStr, NativeStr, void>, void*, int> RegisterSection;
        public delegate* unmanaged[Cdecl]<NativeStr, int> UnregisterSection;
        public delegate* unmanaged[Cdecl]<ulong, uint, NativeStr, byte*, nuint, nuint*, int> Define;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Definitions;
    }

    public const uint Modified = 1, Clone = 2;

    /// <summary>The table with the members appended in 0.2.0-dev.29 (kiln_gamedata.h: buff_budget, define_buff_result,
    /// buff_registration). <see cref="Table"/> stays the v1 prefix every kiln.gamedata has.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BuffTable
    {
        public Table V1;
        public delegate* unmanaged[Cdecl]<KilnCapacityInfo*, int> BuffBudget;
        public delegate* unmanaged[Cdecl]<ulong, NativeStr, uint, KilnDefinitionReply*, byte*, nuint, nuint*, int> DefineBuffResult;
        public delegate* unmanaged[Cdecl]<ulong, byte*, KilnDefinitionReply*, byte*, nuint, nuint*, int> BuffRegistration;
    }

    /// <summary>The table with the member appended in 0.2.0-dev.33.28 (kiln_gamedata.h: creature_budget).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreatureTable
    {
        public BuffTable V1Buffs;
        public delegate* unmanaged[Cdecl]<uint, KilnCapacityInfo*, int> CreatureBudget;
    }

    /// <summary>The room left for creatures, or null when kiln.gamedata is missing or older than 0.2.0-dev.33.28.</summary>
    public static CreatureTable* Creatures(Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(CreatureTable) ? (CreatureTable*)t : null;

    /// <summary>The table with the member appended in 0.2.0-dev.33.29 (kiln_gamedata.h: waiting).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct WaitingTable
    {
        public CreatureTable V1Creatures;
        public delegate* unmanaged[Cdecl]<byte*, nuint, nuint*, int> Waiting;
    }

    /// <summary>The pack sections that wait for their service, or null when kiln.gamedata is missing or older than 0.2.0-dev.33.29.</summary>
    public static WaitingTable* Waiting(Table* t) =>
        t != null && t->Header.Size >= (uint)sizeof(WaitingTable) ? (WaitingTable*)t : null;

    /// <summary>The most bytes a define or receipt report takes (the native side asks for this much before it does anything).</summary>
    public const int AnswerReport = 4096;

    /// <summary>The appended members, or null when kiln.gamedata is missing or older than 0.2.0-dev.29.</summary>
    public static BuffTable* Buffs(Table* t) => t != null && t->Header.Size >= (uint)sizeof(BuffTable) ? (BuffTable*)t : null;

    /// <summary>Calls a JSON-returning function, growing the buffer when it reports BufferTooSmall.</summary>
    public static (int Rc, string Text) Json(Func<IntPtr, nuint, IntPtr, int> call, int cap = 1 << 16)
    {
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var buf = (byte*)NativeMemory.Alloc((nuint)cap);
            try
            {
                nuint len = 0;
                var rc = call((IntPtr)buf, (nuint)cap, (IntPtr)(&len));
                if (rc == ContentNative.BufferTooSmall && (long)len >= cap)
                {
                    cap = (int)Math.Min((long)len + 1024, int.MaxValue / 2);
                    continue;
                }
                return (rc, System.Text.Encoding.UTF8.GetString(buf, (int)Math.Min(len, (nuint)(cap - 1))));
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        }
        return (ContentNative.BufferTooSmall, "");
    }
}

/// <summary>
/// Starts the services that own pack sections a data pack uses when no mod loaded them (a data-only mod with a
/// "creatures" section): every ~2 s it asks kiln.gamedata which sections wait for a handler and runs the module
/// initializer of the service known for that section, which registers it (the waiting sections are then applied).
/// </summary>
internal static unsafe class GameDataSectionStarter
{
    private static readonly (string Section, string Type, string Assembly)[] Known =
        [("creatures", "Kiln.Creatures", "Kiln.Creatures"), ("abilities", "Kiln.Abilities", "Kiln.Abilities"),
         ("structures", "Kiln.Build", "Kiln.Build")];  // data-pack structures (since 0.2.0-dev.32.16)
    private static readonly HashSet<string> Tried = new();

    [ModuleInitializer]
    internal static void Init()
    {
        ServiceTick.Add("kiln gamedata sections", static (in TickInfo t) => Tick(t.Step));
        // the buff budget's CapacityChangedEvent: a snapshot read every 25 steps while someone listens, nothing otherwise
        ServiceTick.Add("kiln gamedata buff budget", static (in TickInfo t) => BuffBudgetWatch.Tick(t.Step));
        // drains kiln.internal.buff_room refusals and >16 saved-buff warnings into kiln.log (zero alloc when empty)
        ServiceTick.Add("kiln buff slot diagnostics", static (in TickInfo t) => BuffSlotDiagnostics.Tick(t.Step));
    }

    private static bool _blocksStarted;
    private static bool _initialBlocksChecked;

    private static void FinishContentStep()
    {
        // progress.json: nothing will apply the blocks/ folders, so the step "content" Kiln.Host began is over
        if (StartProgress.Step("content") == StartProgress.Ok)
            StartProgress.Step("game", StartProgress.GameLabel(Kiln.Client.IsClient));
    }

    // A data-only mod's blocks/*.json: nothing else would load Kiln.Blocks for it.
    internal static void StartBlocks()
    {
        if (_blocksStarted || !Mods.All.Any(m => m.IsLoaded && ModFolders.Has(m, "blocks"))) return;  // once per load of each mod, not at every look (ModFolders)
        _blocksStarted = true;
        try
        {
            var t = Type.GetType("Kiln.BlocksStartup, Kiln.Blocks");
            if (t != null) RuntimeHelpers.RunClassConstructor(t.TypeHandle);
            else FinishContentStep();
            Backend.Current.Log(0, t != null ? LogLevel.Info : LogLevel.Warn, t != null
                ? "Kiln.Content: started Kiln.Blocks for a mod's blocks/ folder"
                : "Kiln.Content: a mod has a blocks/ folder and Kiln.Blocks is not installed");
        }
        catch (Exception e)
        {
            FinishContentStep();
            try { Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Content: starting Kiln.Blocks: {e.Message}"); } catch { }
        }
    }

    internal static void ResetForTests()
    {
        _blocksStarted = false;
        _initialBlocksChecked = false;
        Tried.Clear();
    }

    internal static void Tick(ulong step)
    {
        // Check once immediately after Mods.LoadAll finishes — even on client main-menu ticks whose step starts at
        // MenuStepBase (1UL << 40), which previously missed `step < 2000` and waited up to 250 steps (~12 s) before
        // starting Kiln.Blocks and advancing progress.json to "ready". Keep the early world-step check (`step < 2000 &&
        // step % 10 == 7`) for server-only blocks mods loaded when a client starts a hosted world after the main-menu
        // check found none, and keep the 250-step poll for mods hot-loaded later.
        if (!_blocksStarted && ((!_initialBlocksChecked && Lifecycle.ModsLoaded) ||
            (step < 2000 && step % 10 == 7 && Lifecycle.ModsLoaded) || step % 250 == 17))
        {
            if (Lifecycle.ModsLoaded) _initialBlocksChecked = true;
            StartBlocks();
        }
        if (step % 50 != 13 || Tried.Count == Known.Length || !Content.GameDataAvailable) return;
        var table = GameDataNative.Waiting(Content.GD);
        if (table == null) return;
        // Only the list of what waits. "[]" at almost every look: no string, no parse.
        const int room = 512;
        var buf = stackalloc byte[room];
        nuint len = 0;
        var rc = table->Waiting(buf, room, &len);
        if (rc == ContentNative.Ok && len <= 2) return;
        var raw = rc == ContentNative.Ok ? System.Text.Encoding.UTF8.GetString(buf, (int)len)
            : GameDataNative.Json((b, c, l) => GameDataNative.Waiting(Content.GD)->Waiting((byte*)b, c, (nuint*)l), (int)len + 1024).Text;
        JsonArray? waiting;
        try
        {
            waiting = JsonNode.Parse(raw) as JsonArray;
        }
        catch (JsonException)
        {
            return;
        }
        if (waiting == null) return;
        foreach (var w in waiting)
        {
            var name = (string?)w;
            var known = Known.FirstOrDefault(k => k.Section == name);
            if (known.Section == null || !Tried.Add(known.Section)) continue;
            try
            {
                var t = Type.GetType($"{known.Type}, {known.Assembly}");
                if (t != null) RuntimeHelpers.RunModuleConstructor(t.Module.ModuleHandle);
                Backend.Current.Log(0, t != null ? LogLevel.Info : LogLevel.Warn, t != null
                    ? $"Kiln.Content: started {known.Assembly} for the waiting pack section \"{name}\""
                    : $"Kiln.Content: pack section \"{name}\" waits for {known.Assembly}, which is not installed");
            }
            catch (Exception e)
            {
                try { Backend.Current.Log(0, LogLevel.Warn, $"Kiln.Content: starting {known.Assembly} for \"{name}\": {e.Message}"); } catch { }
            }
        }
    }
}

/// <summary>The game-data registries of kiln.gamedata.</summary>
public enum GameDataSection
{
    /// <summary>Entity templates (<c>keen::ecs::TemplateResource</c>): creatures, projectiles, explosions, props.</summary>
    Templates = 1,
    /// <summary>Enemy AI arsenals (attacks and behaviour rules), by arsenal GUID or <c>template:&lt;name&gt;</c>.</summary>
    Arsenals = 2,
    /// <summary>Actor sub-sequences (timed events of casts, attacks, abilities), by name or sequence GUID.</summary>
    Sequences = 3,
    /// <summary>Buff types (<c>keen::BuffType</c>), by <c>0x</c> id.</summary>
    Buffs = 4,
    /// <summary>Perks (<c>keen::Perk</c>), by debug name.</summary>
    Perks = 5,
    /// <summary>Skill-tree nodes (<c>keen::SkillTreeNode</c>), by <c>0x</c> id or <c>item:&lt;ability item&gt;</c>.</summary>
    Skills = 6,
    /// <summary>Items, for paths kiln.content's flat schema does not have (config values, lists).</summary>
    Items = 7,
    /// <summary>The world's resident balancing table, by <c>Balance</c> or its resource GUID. Since 0.2.0-dev.32.2.</summary>
    Balance = 8,
}

/// <summary>A call of a registered pack section (see <see cref="Content.RegisterSection"/>).</summary>
/// <param name="Json">The section's value, verbatim.</param>
/// <param name="Owner"><c>pack:&lt;mod&gt;</c> for data packs, <c>mod:&lt;mod&gt;</c> for <see cref="Content.Apply"/>, <c>sync</c> for the content sync.</param>
/// <param name="Source">The pack file (<c>&lt;mod&gt;/content/&lt;file&gt;.json</c>) or the Apply source.</param>
/// <param name="Reload">Part of a re-application of every pack.</param>
/// <param name="Section">The name of the section.</param>
/// <param name="Generation">The content generation: +1 per application of the packs
/// (<see cref="ContentReadyEvent.Generation"/>).</param>
public sealed record ContentSectionCall(string Section, string Json, string Owner, string Source, ulong Generation, bool Reload);

/// <summary>What a pack section handler did.</summary>
/// <param name="Applied">How many changes the handler applied.</param>
/// <param name="Errors">What went wrong, one message each.</param>
/// <param name="Warnings">What was skipped or looked wrong, one message each.</param>
public sealed record ContentSectionResult(int Applied, IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    /// <summary>A result with <paramref name="applied"/> changes and no errors or warnings.</summary>
    public static ContentSectionResult Ok(int applied) => new(applied, [], []);
}

/// <summary>One leaf below an entry (from the game's reflection).</summary>
/// <param name="Path">The leaf's path below the entry.</param>
/// <param name="Type">The game's type of the leaf.</param>
/// <param name="Value">The current value, as JSON.</param>
/// <param name="Writable">True when a mod can set it.</param>
/// <param name="Original">The game's original value, as JSON.</param>
public sealed record GameDataField(string Path, string Type, JsonNode? Value, bool Writable, JsonNode? Original);

public static unsafe partial class Content
{
    private static GameDataNative.Table* _gd;
    private static bool _gdTried;

    internal static GameDataNative.Table* GD
    {
        get
        {
            if (_gd == null && !_gdTried)
            {
                _gd = Services.Get<GameDataNative.Table>(GameDataNative.Service, GameDataNative.Version);
                _gdTried = _gd != null;
            }
            return _gd;
        }
    }

    internal static GameDataNative.Table* RequireGD(string api)
    {
        Services.RequireTickThread(api);
        var t = GD;
        if (t == null) throw ContentCaps.Off(ContentCaps.GameData, "kiln.gamedata is not available on this build");
        return t;
    }

    /// <summary>kiln.gamedata is loaded (it is ready once <see cref="Ready"/>; see <see cref="GameDataStatus"/>).</summary>
    public static bool GameDataAvailable => GD != null;

    /// <summary>Entity templates: creatures, projectiles, explosions. Paths start with a component type:
    /// <c>Enemy01BehaviorState.aggroSetup.viewRange</c>, <c>LifeTime.lifeTime</c>.</summary>
    public static GameDataRegistry Templates { get; } = new(GameDataSection.Templates);

    /// <summary>Enemy arsenals: <c>attacks[1].description.maxRange</c>, <c>behaviors[0].settings.chance</c>.</summary>
    public static GameDataRegistry Arsenals { get; } = new(GameDataSection.Arsenals);

    /// <summary>Actor sub-sequences: <c>events[SpawnEntityEvent#0].time</c>, <c>length</c>.</summary>
    public static GameDataRegistry Sequences { get; } = new(GameDataSection.Sequences);

    /// <summary>Buff types: <c>defaultLifeTime</c>, <c>impactValues.Damage</c>.</summary>
    public static GameDataRegistry Buffs { get; } = new(GameDataSection.Buffs);

    /// <summary>Perks: <c>damageModifier.distribution.magicalIceDamage</c>, <c>impactValues.*</c>.</summary>
    public static GameDataRegistry Perks { get; } = new(GameDataSection.Perks);

    /// <summary>Skill-tree nodes: <c>costs</c>, <c>maxLevel</c>, <c>configValues.*</c>.</summary>
    public static GameDataRegistry Skills { get; } = new(GameDataSection.Skills);

    /// <summary>Items through kiln.gamedata (config values, lists): <c>impactValues.ManaCost</c>,
    /// <c>sequences[0].triggeredBy</c>. Same entries as <see cref="Items"/>.</summary>
    public static GameDataRegistry ItemData { get; } = new(GameDataSection.Items);

    private static readonly GameDataRegistry BalanceData = new(GameDataSection.Balance);

    /// <summary>The kiln.gamedata registry of <paramref name="section"/>. Throws
    /// <see cref="ArgumentOutOfRangeException"/> for another value.</summary>
    public static GameDataRegistry GameData(GameDataSection section) => section switch
    {
        GameDataSection.Templates => Templates,
        GameDataSection.Arsenals => Arsenals,
        GameDataSection.Sequences => Sequences,
        GameDataSection.Buffs => Buffs,
        GameDataSection.Perks => Perks,
        GameDataSection.Skills => Skills,
        GameDataSection.Items => ItemData,
        GameDataSection.Balance => BalanceData,
        _ => throw new ArgumentOutOfRangeException(nameof(section)),
    };

    /// <summary>kiln.gamedata's state as JSON: <c>{ready, detail, resources, sections: {name: {available, count, changed}}, externals}</c>.</summary>
    public static string GameDataStatus()
    {
        var t = GD;
        if (t == null) return "{\"ready\": false, \"detail\": \"kiln.gamedata is not loaded\"}";
        return GameDataNative.Json((b, c, l) => Content.GD->Status((byte*)b, c, (nuint*)l)).Text;
    }

    /// <summary>Every clone definition of kiln.gamedata (templates, sequences, perks, buffs; data packs, code, the
    /// content sync, placeholders). Any thread.</summary>
    public static IReadOnlyList<GameDataDefinition> GameDataDefinitions() =>
        TryGameDataDefinitions(out var definitions) ? definitions : [];

    internal static bool TryGameDataDefinitions(out IReadOnlyList<GameDataDefinition> definitions)
    {
        var t = GD;
        if (t == null || t->Definitions == null)
        {
            definitions = [];
            return false;
        }
        var (rc, text) = GameDataNative.Json((b, c, l) => t->Definitions((byte*)b, c, (nuint*)l), 1 << 16);
        if (rc != ContentNative.Ok)
        {
            definitions = [];
            return false;
        }
        var list = new List<GameDataDefinition>();
        foreach (var x in (JsonNode.Parse(text) as JsonArray) ?? [])
            if (x is JsonObject o && GameDataDefinition.From(o) is { } d) list.Add(d);
        definitions = list;
        return true;
    }

    // Per-world sequence registration is an additive field of definitions JSON; no ABI slot is required.
    internal static Func<Guid, IReadOnlyDictionary<string, (string State, string? Error)>> SequenceRegistrationReader()
    {
        var t = GD;
        if (t == null)
            return _ => new Dictionary<string, (string, string?)> { ["local"] = ("failed", "registration outcomes unavailable") };
        var snapshot = new Dictionary<Guid, IReadOnlyDictionary<string, (string, string?)>>();
        var (rc, text) = GameDataNative.Json((b, c, l) => t->Definitions((byte*)b, c, (nuint*)l));
        if (rc == ContentNative.Ok && JsonNode.Parse(text) is JsonArray all)
            foreach (var node in all.OfType<JsonObject>())
                if (Guid.TryParse((string?)node["guid"], out var g) && node["registrations"] is JsonObject worlds)
                    snapshot[g] = worlds.ToDictionary(p => p.Key, p => ((string?)p.Value?["state"] ?? "pending", (string?)p.Value?["reason"]));
        return guid => snapshot.TryGetValue(guid, out var result) ? result
            : new Dictionary<string, (string, string?)> { ["local"] = ("pending", "sequence registration not reported") };
    }

    /// <summary>The config vocabulary (config ids, their aliases from the game's Impact programs, C++-read costs).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static string ConfigVocabulary()
    {
        var t = RequireGD("Content.ConfigVocabulary");
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->Configs((byte*)b, c, (nuint*)l), 1 << 18);
        if (rc != ContentNative.Ok) throw Failure("Content.ConfigVocabulary", rc);
        return text;
    }

    // ------------------------------------------------------------------------------------------- pack sections ---

    // One handler per section name, with the mod it goes with at its unload (null: Kiln's own).
    internal sealed class PackSection(Func<ContentSectionCall, ContentSectionResult> apply, Action<string, string?> revert, ModContext? owner)
    {
        internal readonly Func<ContentSectionCall, ContentSectionResult> Apply = apply;
        internal readonly Action<string, string?> Revert = revert;
        internal readonly ModContext? Owner = owner;
        internal volatile bool AppliedOwn;  // it applied content of its own mod's code (owner "mod:<id>")
    }

    internal static readonly ConcurrentDictionary<string, PackSection> Sections = new();
    private static readonly HashSet<ModContext> SectionMods = new();  // the mods whose unload is watched; also the lock

    /// <summary>
    /// Adds a data-pack section for another service (Forge: a custom data-pack reload listener). Every pack document
    /// and <see cref="Apply"/> call with a top-level key <paramref name="name"/> calls <paramref name="apply"/> with
    /// that value; <paramref name="revert"/> runs when what an (owner, source) applied must come off: a pack file that
    /// is no longer applied at a re-application (owner, source), an owner that went away (owner, null), and the world
    /// reset ("", null). Both run on the tick thread (the active world's thread) inside kiln.content's pack
    /// application, in pack order. Registered after the packs applied, the waiting sections are applied at once.
    /// Exceptions become pack errors. Do not call <see cref="Apply"/> from a handler. Both run under kiln.content's store lock,
    /// which a field edit on another thread (<c>ReflectedResource.Set</c>, <c>Restore</c>, <c>RestoreAll</c>) takes since 1.0:
    /// a handler must not wait for a thread that is changing fields (docs/kiln/services/gamedata.md, "Field edits and data rules
    /// on one resource"). Since 1.0 the section goes when the mod that registered it unloads (its packs wait for the next
    /// registration), and a call of a mod that has unloaded registers nothing.
    /// </summary>
    [RequiresCapability("kiln.gamedata"), MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static void RegisterSection(string name, Func<ContentSectionCall, ContentSectionResult> apply, Action<string, string?> revert)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(apply);
        ArgumentNullException.ThrowIfNull(revert);
        if (!TrySectionCaller("Content.RegisterSection", Assembly.GetCallingAssembly(), apply, out var mod)) return;
        var t = GD;
        if (t == null) throw ContentCaps.Off(ContentCaps.GameData, "kiln.gamedata is not available on this build");
        lock (SectionMods)
        {
            if (mod is not null && !WatchSections(mod))
            {
                ModContext.LateCall("Content.RegisterSection", mod);
                return;
            }
            Sections[name] = new PackSection(apply, revert, mod);
        }
        using var n = new ContentNative.Utf8(name);
        var rc = t->RegisterSection(0, n.Str, &OnSectionApply, &OnSectionRevert, null);  // may run the handler: not under the lock
        if (mod is { Gone: true })
        {
            // another thread unloaded the mod between the two: its cleanup found nothing of this in kiln.content yet
            lock (SectionMods)
                if (!Sections.ContainsKey(name)) t->UnregisterSection(n.Str);
        }
        if (rc != ContentNative.Ok) throw Failure($"Content.RegisterSection({name})", rc);
    }

    /// <summary>Removes a section registered with <see cref="RegisterSection"/>. Since 1.0 a call of a mod that has unloaded
    /// removes nothing and answers false.</summary>
    [MethodImpl(MethodImplOptions.NoInlining), System.Security.DynamicSecurityMethod]
    public static bool UnregisterSection(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!TrySectionCaller("Content.UnregisterSection", Assembly.GetCallingAssembly(), null, out var mod) ||
            ModContext.LateCall("Content.UnregisterSection", mod)) return false;  // (also the retired instance's own)
        Sections.TryRemove(name, out _);
        var t = GD;
        if (t == null) return false;
        using var n = new ContentNative.Utf8(name);
        return t->UnregisterSection(n.Str) == ContentNative.Ok;
    }

    // Whose a section call is: the mod on the thread, else (a live mod's own thread) the mod whose code it hands over or
    // runs. Not the stack: Kiln's own services register with no mod on the thread, and a mod's frame may be below them.
    // False: late. The retired instance passes, for the member's own checks.
    private static bool TrySectionCaller(string api, Assembly calling, Delegate? code, out ModContext? mod)
    {
        if (!ModContext.TryCallerOrRetired(api, out mod)) return false;
        if (mod is not null) return true;
        mod = (code is null ? null : ModContext.OwnerOf(code)) ?? ModContext.OwnerOfAssembly(calling);
        return !ModContext.LateCall(api, mod);
    }

    // Under lock (SectionMods). False: the mod is gone, so it registers nothing (nothing would remove it).
    private static bool WatchSections(ModContext mod)
    {
        if (!SectionMods.Contains(mod))
        {
            if (!mod.TryOnRetiring(() => ForgetSections(mod))) return false;
            SectionMods.Add(mod);
        }
        return !mod.Gone;
    }

    // A mod's unload: its sections and its delegates go, and kiln.content keeps their packs waiting for a new handler.
    private static void ForgetSections(ModContext mod)
    {
        var own = new List<PackSection>();
        lock (SectionMods)
        {
            SectionMods.Remove(mod);
            foreach (var (name, section) in Sections)
            {
                if (!ReferenceEquals(section.Owner, mod) || !Sections.TryRemove(name, out _)) continue;
                own.Add(section);
                var t = GD;
                if (t == null) continue;
                using var n = new ContentNative.Utf8(name);
                t->UnregisterSection(n.Str);  // runs no handler: safe under the lock, so a newer registration stays
            }
        }
        // kiln.content tells a handler that an owner went away; the owner's revoke comes after this and finds none
        foreach (var section in own)
        {
            if (!section.AppliedOwn) continue;
            try { section.Revert("mod:" + mod.Info.Id, null); }
            catch (Exception e) { mod.Log.Error($"a pack section's revert threw at the unload: {e}"); }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int OnSectionApply(void* user, NativeStr section, NativeStr json, NativeStr owner, NativeStr source, ulong generation,
        uint reload, byte* report, nuint cap, nuint* len)
    {
        var name = section.ToString();
        var errors = new List<string>();
        var warnings = new List<string>();
        var applied = 0;
        try
        {
            if (Sections.TryGetValue(name, out var h))
            {
                var by = owner.ToString();
                if (h.Owner is { } m && by == "mod:" + m.Info.Id) h.AppliedOwn = true;
                var r = h.Apply(new ContentSectionCall(name, json.ToString(), by, source.ToString(), generation, reload != 0));
                applied = r.Applied;
                errors.AddRange(r.Errors);
                warnings.AddRange(r.Warnings);
            }
            else
            {
                warnings.Add("no handler");
            }
        }
        catch (Exception e)
        {
            errors.Add($"the handler threw {e.GetType().Name}: {e.Message}");
        }
        try
        {
            var text = JsonSerializer.Serialize(new { applied, errors, warnings });
            var bytes = System.Text.Encoding.UTF8.GetBytes(text);
            var n = Math.Min(bytes.Length, (int)cap - 1);
            if (n > 0) Marshal.Copy(bytes, 0, (IntPtr)report, n);
            if (cap > 0) report[Math.Max(n, 0)] = 0;
            *len = (nuint)Math.Max(n, 0);
        }
        catch
        {
        }
        return errors.Count == 0 ? ContentNative.Ok : ContentNative.InvalidArgument;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnSectionRevert(void* user, NativeStr section, NativeStr owner, NativeStr source)
    {
        try
        {
            if (Sections.TryGetValue(section.ToString(), out var h))
            {
                var s = source.ToString();
                h.Revert(owner.ToString(), s.Length == 0 ? null : s);
            }
        }
        catch (Exception e)
        {
            try { Backend.Current.Log(0, LogLevel.Error, $"Kiln.Content: section {section} revert threw: {e}"); } catch { }
        }
    }
}

/// <summary>One kiln.gamedata registry. Entries are looked up by name (exact, then ignoring case), <c>"0x"</c> id,
/// GUID, and per section aliases (<c>template:&lt;name&gt;</c> for arsenals, <c>item:&lt;name&gt;</c> for skills).</summary>
public sealed unsafe class GameDataRegistry : IReadOnlyList<GameDataEntry>
{
    internal GameDataRegistry(GameDataSection section) => Section = section;

    /// <summary>Which registry this is.</summary>
    public GameDataSection Section { get; }

    /// <summary>How many entries the registry holds.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public int Count
    {
        get
        {
            var t = Content.RequireGD("GameDataRegistry.Count");
            return (int)t->Count((uint)Section);
        }
    }

    /// <summary>The entry at <paramref name="index"/>, 0 to <see cref="Count"/> - 1. Throws
    /// <see cref="ArgumentOutOfRangeException"/> for an index outside the registry.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public GameDataEntry this[int index]
    {
        get
        {
            var t = Content.RequireGD("GameDataRegistry[]");
            GameDataNative.Entry e = default;
            e.Size = (uint)sizeof(GameDataNative.Entry);
            var rc = t->EntryAt((uint)Section, (uint)index, &e);
            if (rc != ContentNative.Ok) throw new ArgumentOutOfRangeException(nameof(index), ContentNative.Message(rc));
            return new GameDataEntry(Section, e);
        }
    }

    /// <summary>The entry for a key, or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public GameDataEntry? Get(string key)
    {
        var t = Content.RequireGD("GameDataRegistry.Get");
        GameDataNative.Entry e = default;
        e.Size = (uint)sizeof(GameDataNative.Entry);
        using var k = new ContentNative.Utf8(key);
        return t->Find((uint)Section, k.Str, &e) == ContentNative.Ok ? new GameDataEntry(Section, e) : null;
    }

    /// <summary>The entry with this id, or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public GameDataEntry? Get(uint id) => Get("0x" + id.ToString("x8"));

    /// <summary>The entry with this GUID, or null.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public GameDataEntry? Get(Guid guid) => Get(guid.ToString());

    /// <summary>The entry is a clone (an "add" definition), not one of the game's.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public bool IsClone(Guid guid) => Get(guid)?.IsClone == true;

    /// <summary>
    /// Defines a clone (templates, sequences, perks, buffs): a new entry with a fixed GUID made from <c>base</c>, with
    /// its own field values and (perks, buffs) its own name and description per language. The same as a data pack's
    /// <c>"add"</c> entry: <c>{"guid", "name", "base", "fields": {...}, "displayName", "description", "texts":
    /// {"de": {"name", "description"}}}</c>. Registered in the running world at once (and in every later world of the
    /// process); the fields are a layer of Kiln's "gamedata definitions" owner, so the calling mod's own changes and
    /// packs sit on top. Defining the same GUID again updates its fields and texts. Tick thread.
    /// </summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
    /// unload; logged once) defines nothing, not even as Kiln: the answer's <see cref="GameDataDefinition.State"/> is
    /// <c>error</c> and its <see cref="GameDataDefinition.Error"/> says why.</remarks>
    /// <exception cref="ArgumentException">The definition is refused (the message says why).</exception>
    /// <exception cref="NotSupportedException">Clones of this section are not available on this build.</exception>
    [TickThreadOnly]
    [RequiresCapability("gamedata.template_clones")]
    public GameDataDefinition Define(JsonObject definition) =>
        Content.TryOwner("GameDataRegistry.Define", out var owner, out _, retired: () =>
        {
            // the unloading instance's own call: 0.2.0-dev.33.23's checks before kiln.gamedata (Define(definition, owner))
            ArgumentNullException.ThrowIfNull(definition);
            Content.RequireGD("GameDataRegistry.Define");
        }) ? Define(definition, owner) : NotDefined(definition);

    /// <summary>The <see cref="GameDataDefinition.Error"/> of a late define.</summary>
    internal const string LateError = "the calling mod has unloaded (a late call): nothing was defined";

    // A late define's answer: nothing defined, not even as Kiln.
    private GameDataDefinition NotDefined(JsonObject? definition)
    {
        static string? Text(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        return new GameDataDefinition(Section, Guid.TryParse(Text(definition?["guid"]), out var g) ? g : Guid.Empty, 0,
            Text(definition?["name"]) ?? "", Text(definition?["base"]) ?? "", "error", "", null, false, LateError, [], "{}");
    }

    /// <summary>Defines a clone as a given owner (Kiln.Blocks: a data-only mod's blocks).</summary>
    internal GameDataDefinition Define(JsonObject definition, ulong owner)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var t = Content.RequireGD("GameDataRegistry.Define");
        using var j = new ContentNative.Utf8(definition.ToJsonString());
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->Define(owner, (uint)Section, j.Str, (byte*)b, c, (nuint*)l), 1 << 16);
        var r = JsonNode.Parse(string.IsNullOrEmpty(text) ? "{}" : text) as JsonObject;
        if (rc == ContentNative.Unavailable) throw ContentCaps.Off(ContentCaps.Clones, (string?)r?["error"] ?? $"{Section}: clones are not available");
        if (rc != ContentNative.Ok) throw new ArgumentException($"{Section} clone {(string?)definition["name"]}: {(string?)r?["error"] ?? ContentNative.Message(rc)}");
        if (Section is GameDataSection.Perks or GameDataSection.Buffs or GameDataSection.Templates && !string.Equals((string?)r?["state"], "unchanged", StringComparison.Ordinal))
            GameDataMissing.MarkDirty();
        if (Section == GameDataSection.Templates && (string?)r?["state"] == "placeholder" && definition["placeholder"] is null &&
            Guid.TryParse((string?)definition["guid"], out var stoodIn))
            GameDataMissing.DefinedLate(stoodIn);
        // the report carries the definition as Definitions() lists it: listing them all for each one makes defining many slow
        if (r?["entry"] is JsonObject entry && GameDataDefinition.From(entry) is { } listed) return listed;
        var guid = Guid.TryParse((string?)definition["guid"], out var g) ? g : Guid.Empty;
        return Content.GameDataDefinitions().FirstOrDefault(d => d.Guid == guid)
               ?? throw new InvalidOperationException($"{Section} clone {guid}: defined but not listed");
    }

    /// <inheritdoc cref="Define(JsonObject)"/>
    [TickThreadOnly]
    [RequiresCapability("gamedata.template_clones")]
    public GameDataDefinition Define(GameDataClone clone)
    {
        clone.Values.Require(Section.ToString().ToLowerInvariant(), $"{Section} clone {clone.Name}");
        return Define(clone.ToJson());
    }

    // ------------------------------------------------------------------- buff clones that answer (0.2.0-dev.29) ---

    /// <summary>
    /// <see cref="Content.Buffs"/> only: Kiln's room for buff clones, all mods together, for this process. The room is
    /// Kiln's own quota, not the game's (the game finds a buff by its 32-bit id): 4,096 clones (1,024 when the larger
    /// block could not be reserved; <see cref="CapacityInfo.Expanded"/> says which), reserved when the first world loads.
    /// <see cref="CapacityInfo.GameUsed"/> is 0 (the game's own buffs take no clone room), <see cref="CapacityInfo.KilnUsed"/>
    /// the clones of loaded mods and of Kiln, <see cref="CapacityInfo.Reserved"/> the records nothing active uses (kept for a
    /// mod that is gone, placeholders, orphans, a record whose registration failed): a record is never freed in a process.
    /// Before the first world the answer is not ready (<c>NotReady</c>). A snapshot: any thread, never a game call.
    /// </summary>
    /// <exception cref="ArgumentException">Called on another registry than <see cref="Content.Buffs"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>gamedata.buff_budget</c>: kiln.gamedata is missing or older.</exception>
    [AnyThread]
    [RequiresCapability("gamedata.buff_budget")]
    public CapacityQueryResult GetBudget()
    {
        RequireBuffs(nameof(GetBudget));
        var t = GameDataNative.Buffs(Content.GD);
        if (t == null) throw ContentCaps.Off(ContentCaps.BuffBudget, "this kiln.gamedata has no buff budget (update Kiln)");
        var n = KilnCapacityInfo.New();
        var rc = t->BuffBudget(&n);
        if (rc != ContentNative.Ok) throw new InvalidOperationException($"GameDataRegistry.GetBudget: {ContentNative.Message(rc)}");
        return BuffBudgetWatch.Seen(CapacityMapping.ToResult(n));
    }

    /// <summary>
    /// <see cref="Content.Buffs"/> only: one entity's simultaneous Buff-group slot budget and current holders (since
    /// 0.2.0-dev.33.38, mod API 0.2.81). On a server or hosting game, players have 128 Buff slots when
    /// <c>gamedata.expanded_buff_slots</c> is active (16 in the game's replicated window, 112 in Kiln's bank) and 16
    /// otherwise (the game's own window); creatures and NPCs always have 16. <see cref="BuffSlotBudgetResult.Holders"/>
    /// lists every Buff-group occupant in index order with its flags and remaining time; <see cref="BuffSlotBudgetResult.SavedCount"/>
    /// and <see cref="BuffSlotBudgetResult.SavedOver"/> count saved effects against the character file's 16-effect save limit.
    /// Works at stock 16 even when expanded buff slots are off (<c>gamedata.buff_slot_budget</c> depends only on
    /// <c>kiln.playerstate</c>). Answers <see cref="BuffSlotBudgetStatus.RemoteIncomplete"/> on a joined client and
    /// <see cref="BuffSlotBudgetStatus.NotReady"/> before a server world runs. Tick thread.
    /// </summary>
    /// <exception cref="ArgumentException">Called on another registry than <see cref="Content.Buffs"/>.</exception>
    /// <exception cref="InvalidOperationException">Called off the tick thread.</exception>
    /// <exception cref="KilnUnavailableException"><c>gamedata.buff_slot_budget</c>: <c>kiln.playerstate</c> is missing
    /// or its reflection did not resolve.</exception>
    [TickThreadOnly]
    [RequiresCapability("gamedata.buff_slot_budget")]
    public BuffSlotBudgetResult GetSlotBudget(EntityId target)
    {
        RequireBuffs(nameof(GetSlotBudget));
        Services.RequireTickThread("GameDataRegistry.GetSlotBudget");
        return BuffSlotBudgetReader.Read(target);
    }

    /// <summary>
    /// <see cref="Content.Templates"/> and <see cref="Content.Sequences"/> only: the room left for creatures in the running
    /// world. A creature definition takes one place in the world's template table, and each action sequence a mod adds
    /// (a creature with a body of its own has several) one id in the world's action sequence map. The game's own fill most
    /// of both. Since 0.2.0-dev.33.29, on a game build Kiln has checked, a world whose mods need more gets a larger template
    /// table before its first template (it does not grow after that), and its action sequence map grows whenever mods need
    /// more. <see cref="CapacityInfo.Expanded"/> says that this world has the larger table, or a map that has grown.
    /// <see cref="CapacityInfo.Capacity"/> is the room of the table this world has; for a map that can still grow it is what
    /// it can grow to. <see cref="CapacityInfo.GameUsed"/> is the game's own, <see cref="CapacityInfo.KilnUsed"/> what mods Kiln runs
    /// added, <see cref="CapacityInfo.Reserved"/> what other loaders added (EML, ShroudForge). The numbers are those of the
    /// last count: a world's tables are counted shortly after they fill and again when a count changes. Before that and
    /// between worlds the answer is not ready (<c>NotReady</c>); <c>UnknownExternal</c> when another loader changed the
    /// game's data and kept no record, so the game's own cannot be told apart. A snapshot: any thread, never a game call.
    /// </summary>
    /// <exception cref="ArgumentException">Called on another registry than <see cref="Content.Templates"/> or
    /// <see cref="Content.Sequences"/>.</exception>
    /// <exception cref="KilnUnavailableException"><c>gamedata.creature_budget</c>: kiln.gamedata is missing or older.</exception>
    [AnyThread]
    [RequiresCapability("gamedata.creature_budget")]
    public CapacityQueryResult GetCreatureBudget()
    {
        if (Section != GameDataSection.Templates && Section != GameDataSection.Sequences)
            throw new ArgumentException($"GameDataRegistry.GetCreatureBudget is for Content.Templates and Content.Sequences only, not {Section}",
                nameof(Section));
        var t = GameDataNative.Creatures(Content.GD);
        if (t == null) throw ContentCaps.Off(ContentCaps.CreatureBudget, "this kiln.gamedata does not count the room left for creatures (update Kiln)");
        var n = KilnCapacityInfo.New();
        var rc = t->CreatureBudget((uint)Section, &n);
        if (rc != ContentNative.Ok) throw new InvalidOperationException($"GameDataRegistry.GetCreatureBudget: {ContentNative.Message(rc)}");
        return CapacityMapping.ToResult(n);
    }

    /// <summary>
    /// <see cref="Content.Buffs"/> only: defines a buff clone and says what became of it (chapter 17's result-bearing
    /// definition). <see cref="DefinitionTiming.RequireRegistered"/>: registered now (its record in Kiln's collection and the
    /// world's buff registry reading it; where the game's own lookup resolves on this build, it is asked to find it), or
    /// refused: <c>NoWorld</c> / <c>NotReady</c> before a world can take it, <c>CapacityExceeded</c>,
    /// <c>IdCollision</c> (its GUID's buff id is a game buff's or another clone's), <c>NameTaken</c>, <c>UnknownBase</c>,
    /// <c>OwnerInactive</c>. A failure after allocation retains its record and reports the occupied slot.
    /// <see cref="DefinitionTiming.AllowNextStart"/>: the same when it can register now; when only
    /// the moment is wrong (no world yet) the definition is stored and registers at the next process start
    /// (<see cref="DefinitionRegistrationState.AcceptedNextStart"/>, no room taken now; not registered in this process).
    /// The same definition again answers the same, with <see cref="DefinitionRegistrationResult.SlotsConsumed"/> 1 once.
    /// A change is posted afterwards as <see cref="DefinitionRegistrationChangedEvent"/> (and
    /// <see cref="CapacityChangedEvent"/> when the budget changed), at the next step. Tick thread.
    /// </summary>
    /// <remarks>A late call (code of a mod that already unloaded: its thread, a timer, an await that resumed after the
    /// unload; logged once) defines nothing, not even as Kiln: <see cref="DefinitionRefusalCode.OwnerInactive"/>,
    /// <see cref="DefinitionRegistrationState.Refused"/>, no room taken.</remarks>
    /// <exception cref="ArgumentException">Another registry than <see cref="Content.Buffs"/>, or a malformed definition
    /// (the message says why); nothing was changed.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="clone"/> or <paramref name="options"/> is null.</exception>
    /// <exception cref="KilnUnavailableException"><c>gamedata.buff_registration</c>: kiln.gamedata is missing or older.</exception>
    [TickThreadOnly]
    [RequiresCapability("gamedata.buff_registration")]
    public DefinitionRegistrationResult Define(GameDataClone clone, DefinitionRegistrationOptions options)
    {
        RequireBuffs(nameof(Define));
        ArgumentNullException.ThrowIfNull(clone);
        clone.Values.Require("buffs", $"Buffs clone {clone.Name}");
        return Define(clone.ToJson(), options);
    }

    /// <inheritdoc cref="Define(GameDataClone, DefinitionRegistrationOptions)"/>
    /// <param name="definition">The data-pack <c>"add"</c> entry: <c>{"guid", "name", "base", "fields", "displayName",
    /// "description", "texts"}</c>.</param>
    /// <param name="options">What the call may settle for.</param>
    [TickThreadOnly]
    [RequiresCapability("gamedata.buff_registration")]
    public DefinitionRegistrationResult Define(JsonObject definition, DefinitionRegistrationOptions options)
    {
        RequireBuffs(nameof(Define));
        ArgumentNullException.ThrowIfNull(definition);
        var timing = DefinitionRegistration.Timing(options, nameof(options));
        // a late call: before any native call, on any thread. The unloading instance's own call (Kiln running its code as it
        // unloads) meets 0.2.0-dev.33.23's checks (the tick thread, kiln.gamedata's buff table), then defines nothing
        if (!ModContext.TryCallerOrRetired("GameDataRegistry.Define", out _)) return LateRefusal(definition);
        Services.RequireTickThread("GameDataRegistry.Define");
        var t = GameDataNative.Buffs(Content.GD);
        if (t == null) throw ContentCaps.Off(ContentCaps.BuffRegistration, "this kiln.gamedata has no result-bearing buff definitions (update Kiln)");
        if (!Content.TryOwner("GameDataRegistry.Define", out var owner, out var mod, "buff clones must be defined from mod code", retired: static () => { }))
            return LateRefusal(definition);  // the unloading instance, or it went meanwhile
        using var j = new ContentNative.Utf8(definition.ToJsonString());
        var reply = KilnDefinitionReply.New();
        var buf = stackalloc byte[GameDataNative.AnswerReport + 1];
        nuint len = 0;
        var rc = t->DefineBuffResult(owner, j.Str, timing, &reply, buf, (nuint)(GameDataNative.AnswerReport + 1), &len);
        var report = Report(buf, len);
        var name = definition["name"] is JsonValue nv && nv.TryGetValue<string>(out var n) ? n : "?";
        if (rc == ContentNative.InvalidArgument) throw new ArgumentException($"Buffs clone {name}: {ReasonOf(report) ?? "not a definition"}", nameof(definition));
        if (rc == ContentNative.WrongThread) throw new InvalidOperationException($"GameDataRegistry.Define: {ReasonOf(report) ?? "not on the world's thread"}");
        if (rc != ContentNative.Ok) throw new InvalidOperationException($"GameDataRegistry.Define({name}): {ContentNative.Message(rc)}");
        var result = DefinitionRegistration.ToResult(reply, report);
        if (result.State == DefinitionRegistrationState.Registered) GameDataMissing.MarkDirty();
        BuffBudgetWatch.Defined(mod.Info.Id, result);
        return result;
    }

    /// <summary><see cref="Content.Buffs"/> only: what became of a definition since its
    /// <see cref="Define(GameDataClone, DefinitionRegistrationOptions)"/> call, by its
    /// <see cref="DefinitionRegistrationResult.RegistrationId"/>: registered, superseded by a later definition of the GUID,
    /// kept for a mod that is gone (<c>OwnerInactive</c>, its room still taken), stored for the next start or settled at
    /// this one. <c>NotFound</c> for an id this process does not know (receipts are not kept across a restart, except
    /// the ones stored for it). Any thread; it never waits.</summary>
    /// <exception cref="ArgumentException">Another registry than <see cref="Content.Buffs"/>, or the empty GUID.</exception>
    /// <exception cref="KilnUnavailableException"><c>gamedata.buff_registration</c>: kiln.gamedata is missing or older.</exception>
    [AnyThread]
    [RequiresCapability("gamedata.buff_registration")]
    public DefinitionRegistrationResult GetRegistration(Guid registrationId)
    {
        RequireBuffs(nameof(GetRegistration));
        DefinitionRegistration.CheckId(registrationId, nameof(registrationId));
        var t = GameDataNative.Buffs(Content.GD);
        if (t == null) throw ContentCaps.Off(ContentCaps.BuffRegistration, "this kiln.gamedata has no result-bearing buff definitions (update Kiln)");
        var id = DefinitionRegistration.IdBytes(registrationId);
        var reply = KilnDefinitionReply.New();
        var buf = stackalloc byte[GameDataNative.AnswerReport + 1];
        nuint len = 0;
        int rc;
        fixed (byte* p = id) rc = t->BuffRegistration(0, p, &reply, buf, (nuint)(GameDataNative.AnswerReport + 1), &len);
        var report = Report(buf, len);
        if (rc == ContentNative.InvalidArgument) throw new ArgumentException(ReasonOf(report) ?? "not a registration id", nameof(registrationId));
        if (rc != ContentNative.Ok) throw new InvalidOperationException($"GameDataRegistry.GetRegistration: {ContentNative.Message(rc)}");
        return DefinitionRegistration.ToResult(reply, report);
    }

    // A late buff define's answer: refused as its owner is not active; no receipt, no room, nothing stored.
    private static DefinitionRegistrationResult LateRefusal(JsonObject definition) =>
        new(false, LateError, DefinitionRefusalCode.OwnerInactive, Guid.Empty,
            definition["guid"] is JsonValue v && v.TryGetValue<string>(out var s) && Guid.TryParse(s, out var g) ? g : Guid.Empty,
            DefinitionRegistrationKind.Buff, DefinitionRegistrationState.Refused, 0, 0, []);

    private void RequireBuffs(string member)
    {
        if (Section != GameDataSection.Buffs)
            throw new ArgumentException($"GameDataRegistry.{member} is for Content.Buffs only, not {Section}", nameof(Section));
    }

    // The report of a define or receipt answer: the buffer is the size the native side asks for before it does anything.
    private static string Report(byte* buf, nuint len) =>
        System.Text.Encoding.UTF8.GetString(buf, (int)Math.Min(len, (nuint)GameDataNative.AnswerReport));

    private static string? ReasonOf(string report)
    {
        try
        {
            return JsonNode.Parse(report)?["reason"]?.GetValue<string>();
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>This section's clone definitions (any thread).</summary>
    public IReadOnlyList<GameDataDefinition> Definitions() => Content.GameDataDefinitions().Where(d => d.Section == Section).ToList();

    /// <summary>Writes entries as JSON (key null: all of them) to <paramref name="path"/> (null:
    /// <c>kiln/data/content/gamedata-&lt;section&gt;.json</c>). Returns the path.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public string Dump(string? key = null, string? path = null)
    {
        var t = Content.RequireGD("GameDataRegistry.Dump");
        using var k = new ContentNative.Utf8(key ?? "");
        using var p = new ContentNative.Utf8(path ?? "");
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->Dump((uint)Section, k.Str, p.Str, (byte*)b, c, (nuint*)l), 4096);
        if (rc != ContentNative.Ok) throw Content.Failure("GameDataRegistry.Dump", rc);
        return text;
    }

    /// <summary>Every entry of the registry, in order. It reads each one from the game as you go.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public IEnumerator<GameDataEntry> GetEnumerator()
    {
        var n = Count;
        for (var i = 0; i < n; i++) yield return this[i];
    }

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}

/// <summary>One template, arsenal, sub-sequence, buff, perk, skill node or item. A handle: values are read from the
/// game each time; changes are layers of the calling mod (reverted when it unloads).</summary>
public sealed unsafe partial class GameDataEntry
{
    internal GameDataEntry(GameDataSection section, in GameDataNative.Entry e)
    {
        Section = section;
        Id = e.Id;
        Name = e.Name.ToString();
        Modified = (e.Flags & GameDataNative.Modified) != 0;
        IsClone = (e.Flags & GameDataNative.Clone) != 0;
        Address = e.Address;
        fixed (byte* g = e.Guid) Guid = new Guid(new ReadOnlySpan<byte>(g, 16));
    }

    /// <summary>The registry the entry belongs to.</summary>
    public GameDataSection Section { get; }
    /// <summary>The entry's id.</summary>
    public uint Id { get; }
    /// <summary>The entry's name.</summary>
    public string Name { get; }
    /// <summary>The entry's GUID.</summary>
    public Guid Guid { get; }
    /// <summary>At least one leaf differs from the game's original.</summary>
    public bool Modified { get; }
    /// <summary>The entry is a clone (an <c>"add"</c> definition), not one of the game's.</summary>
    public bool IsClone { get; }

    /// <summary>The struct in game memory (diagnostics).</summary>
    public ulong Address { get; }

    /// <summary>The section, the name and the id, for logs.</summary>
    public override string ToString() => $"{Section} {Name} (0x{Id:x8})";

    /// <summary>
    /// What players call the entry, never null or empty (since 0.2.0-dev.31.35). Buffs, perks and skill nodes: the game's
    /// text of their name (in the game's text language on a game client; English from a Kiln catalog on a server), a
    /// clone's: the name its mod's definition gives. Items: the item's name (<see cref="ItemInfo.DisplayName"/>). Templates,
    /// arsenals and sequences, which have no name for players: a name made from <see cref="Name"/>
    /// (<see cref="DisplayNames.FromDebugName"/>). <see cref="DisplayNameSource"/> says which.
    /// </summary>
    /// <remarks>Any thread; never waits.</remarks>
    public string DisplayName => ContentDisplayNames.Of(this).Name;

    /// <summary>Where <see cref="DisplayName"/> comes from. Since 0.2.0-dev.31.35.</summary>
    public DisplayNameSource DisplayNameSource => ContentDisplayNames.Of(this).Source;

    /// <summary>What players call the entry in <paramref name="language"/> (<c>"fr-fr"</c>, <c>"de"</c>; null or empty: the game's text
    /// language, as <see cref="DisplayName"/>), chosen as <see cref="DisplayName"/> is. A clone's name in that language: its mod's texts of it, of
    /// its primary language, its <c>displayName</c> (a status or perk block's <c>texts</c> and <c>name</c>, since 0.2.0-dev.33.23), on a
    /// dedicated server too. A game buff, perk or skill node: the game's text of that language once its table is read (the first call starts
    /// that), English on a server. Pass <c>Players.LanguageOf(player)</c> to name it in a player's language. Never null or empty.</summary>
    /// <remarks>Any thread; never waits. Since 0.2.0-dev.33.23.</remarks>
    public string DisplayNameIn(string? language) => ContentDisplayNames.Of(this, language).Name;

    /// <summary>The current value of a leaf.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public ContentValue Get(string path) => Read(path, false);

    /// <summary>The game's original value of a leaf.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public ContentValue Original(string path) => Read(path, true);

    /// <summary>The current value of a leaf as a number: <see cref="Get(string)"/> read as
    /// <see cref="ContentValue.AsDouble"/>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public double GetNumber(string path) => Get(path).AsDouble;

    /// <summary>Any node as JSON: <c>{path, type, value, original, writable, address}</c>, and for a config named by its alias or
    /// id (<c>impactValues.0x5e34f09b</c>: its value) <c>config</c> and <c>configType</c>, the config's own type (an array when the path
    /// fans out with <c>[*]</c>; <c>{"absent": true}</c> for a config the struct does not have yet).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public JsonNode? GetJson(string path = "")
    {
        var t = Content.RequireGD("GameDataEntry.GetJson");
        using var p = new ContentNative.Utf8(path);
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->GetJson((uint)Section, Id, p.Str, (byte*)b, c, (nuint*)l), 1 << 18);
        if (rc == ContentNative.NotFound) throw new KeyNotFoundException($"{Name}.{path}: {JsonNode.Parse(text)?["error"]}");
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{path}", rc);
        return JsonNode.Parse(text);
    }

    /// <summary>Sets a leaf as the calling mod (a layer over the original, reverted when the mod unloads).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, double value) => SetJson(path, JsonSerializer.Serialize(value));
    /// <summary>As <see cref="Set(string, double)"/>, with an integer value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, long value) => SetJson(path, JsonSerializer.Serialize(value));
    /// <summary>As <see cref="Set(string, double)"/>, with an integer value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, int value) => SetJson(path, JsonSerializer.Serialize(value));
    /// <summary>As <see cref="Set(string, double)"/>, with a boolean value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, bool value) => SetJson(path, value ? "true" : "false");
    /// <summary>As <see cref="Set(string, double)"/>, with a time (written in seconds).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, TimeSpan value) => SetJson(path, JsonSerializer.Serialize(value.TotalSeconds));

    /// <summary>An enum name, a GUID, a template / sequence name for references, or <c>"0x..."</c>.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, string value) => SetJson(path, JsonSerializer.Serialize(value));

    /// <summary>As <see cref="Set(string, string)"/>, with the GUID of a referenced resource.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string path, Guid value) => SetJson(path, JsonSerializer.Serialize(value.ToString()));

    /// <summary>Any JSON value for the path, as in data packs: numbers, names, flag lists, objects for structs,
    /// <c>{"mul": 1.5}</c>. Returns how many leaves changed.</summary>
    /// <exception cref="ArgumentException">Nothing changed (the message lists why).</exception>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public int SetJson(string path, string json)
    {
        var t = Content.RequireGD("GameDataEntry.Set");
        if (!Content.TryOwner("GameDataEntry.Set", out var owner)) return 0;  // a late call of an unloaded mod: nothing
        using var p = new ContentNative.Utf8(path);
        using var v = new ContentNative.Utf8(json);
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->SetJson(owner, (uint)Section, Id, p.Str, v.Str, (byte*)b, c, (nuint*)l), 8192);
        var r = JsonNode.Parse(string.IsNullOrEmpty(text) ? "{}" : text);
        var n = (int?)r?["applied"] ?? 0;
        var errors = (r?["errors"] as JsonArray)?.Select(x => (string?)x ?? "").ToList() ?? [];
        if (rc == ContentNative.InvalidArgument || n == 0) throw new ArgumentException($"{Name}.{path}: {string.Join("; ", errors)}");
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{path}", rc);
        return n;
    }

    /// <summary>Takes the calling mod's layers of the path (and below) off. False when it had none.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public bool Reset(string path)
    {
        var t = Content.RequireGD("GameDataEntry.Reset");
        if (!Content.TryOwner("GameDataEntry.Reset", out var owner)) return false;  // a late call of an unloaded mod: nothing
        using var p = new ContentNative.Utf8(path);
        return t->Reset(owner, (uint)Section, Id, p.Str) == ContentNative.Ok;
    }

    /// <summary>Every leaf below <paramref name="prefix"/> (null: the whole entry), from the game's reflection.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public IReadOnlyList<GameDataField> Fields(string? prefix = null, int limit = 0)
    {
        var t = Content.RequireGD("GameDataEntry.Fields");
        using var p = new ContentNative.Utf8(prefix ?? "");
        var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->Fields((uint)Section, Id, p.Str, (uint)limit, (byte*)b, c, (nuint*)l), 1 << 20);
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.fields", rc);
        var list = new List<GameDataField>();
        foreach (var x in JsonNode.Parse(text)?.AsArray() ?? [])
            list.Add(new GameDataField((string?)x?["path"] ?? "", (string?)x?["type"] ?? "", x?["value"]?.DeepClone(),
                (bool?)x?["writable"] ?? false, x?["original"]?.DeepClone()));
        return list;
    }

    /// <summary>A config value by alias or <c>0x</c> id (<c>ManaCost</c>, <c>NoiseRange</c>, <c>0xa19409b2</c>): items,
    /// perks and buffs <c>impactValues</c>, skills <c>configValues</c>, templates <c>ImpactConfiguration.configValues</c>.</summary>
    public GameDataConfig Config(string alias) => new(this, Section switch
    {
        GameDataSection.Templates => "ImpactConfiguration.configValues." + alias,
        GameDataSection.Skills => "configValues." + alias,
        _ => "impactValues." + alias,
    });

    /// <summary>Sequences: the k-th event of a type (<c>SpawnEntityEvent</c>, <c>PayUsageCost</c>, ...).</summary>
    public GameDataEvent Event(string type, int k = 0) => new(this, $"events[{type}#{k}]");

    private ContentValue Read(string path, bool original)
    {
        var t = Content.RequireGD("GameDataEntry.Get");
        ContentNative.Value cur = default, orig = default;
        using var p = new ContentNative.Utf8(path);
        var rc = t->Get((uint)Section, Id, p.Str, &cur, &orig);
        if (rc != ContentNative.Ok) throw Content.Failure($"{Name}.{path}", rc);
        var v = original ? orig : cur;
        string? name = null;
        if (v.Type == (uint)ContentValueType.Int)
        {
            var j = GetJson(path);
            var node = j?[original ? "original" : "value"];
            if (node is JsonValue jv && jv.TryGetValue<string>(out var s)) name = s;
            else if (node is JsonArray ja) name = string.Join(",", ja.Select(x => x?.ToString()));
        }
        var g = new Guid(new ReadOnlySpan<byte>(v.Guid, 16));
        return new ContentValue((ContentValueType)v.Type, v.I, v.F, g, name);
    }
}

/// <summary>A config value of an entry (<see cref="GameDataEntry.Config"/>).</summary>
public sealed class GameDataConfig
{
    private readonly GameDataEntry _entry;

    internal GameDataConfig(GameDataEntry entry, string path)
    {
        _entry = entry;
        Path = path;
    }

    /// <summary>The config value's path in the entry, such as <c>impactValues.ManaCost</c>.</summary>
    public string Path { get; }

    /// <summary>The entry has this config (else <see cref="Set(double)"/> adds it).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public bool Exists => _entry.GetJson(Path)?["absent"] is null;

    /// <summary>The config value now.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public ContentValue Get() => _entry.Get(Path);
    /// <summary>The game's original config value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public ContentValue Original() => _entry.Original(Path);
    /// <summary>Sets the config value as the calling mod; adds the config when the entry does not have it.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(double value) => _entry.Set(Path, value);
    /// <summary>As <see cref="Set(double)"/>, with an integer value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(long value) => _entry.Set(Path, value);
    /// <summary>As <see cref="Set(double)"/>, with a name or other text value.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void Set(string value) => _entry.Set(Path, value);
    /// <summary>Takes the calling mod's change of the value off. False when it had none.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public bool Reset() => _entry.Reset(Path);
    /// <summary>The entry's name and the path, for logs.</summary>
    public override string ToString() => $"{_entry.Name}.{Path}";
}

/// <summary>A sequence event (<see cref="GameDataEntry.Event"/>): time and duration in seconds, other fields by path.</summary>
public sealed class GameDataEvent
{
    private readonly GameDataEntry _entry;

    internal GameDataEvent(GameDataEntry entry, string path)
    {
        _entry = entry;
        Path = path;
    }

    /// <summary>The event's path in the entry.</summary>
    public string Path { get; }

    /// <summary>The event's <c>time</c> field.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public TimeSpan Time
    {
        get => TimeSpan.FromSeconds(_entry.Get(Path + ".time").Number);
        set => _entry.Set(Path + ".time", value);
    }

    /// <summary>The event's <c>duration</c> field.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public TimeSpan Duration
    {
        get => TimeSpan.FromSeconds(_entry.Get(Path + ".duration").Number);
        set => _entry.Set(Path + ".duration", value);
    }

    /// <summary>The current value of a field of the event.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public ContentValue Get(string field) => _entry.Get(Path + "." + field);
    /// <summary>Sets a field of the event from a JSON value, as <see cref="GameDataEntry.SetJson(string, string)"/>
    /// does.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public void SetJson(string field, string json) => _entry.SetJson(Path + "." + field, json);
    /// <summary>The entry's name and the event's path, for logs.</summary>
    public override string ToString() => $"{_entry.Name}.{Path}";
}

/// <summary>Item config values (kiln.gamedata) on kiln.content's item entries.</summary>
public static class GameDataItemExtensions
{
    /// <summary>The item as a kiln.gamedata entry (config values, lists).</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static GameDataEntry Data(this ContentEntry item) =>
        item.Kind == ContentKind.Items
            ? Content.ItemData.Get(item.Id) ?? throw new KeyNotFoundException($"{item.Name} is not in kiln.gamedata")
            : throw new ArgumentException("only items have game data paths");

    /// <summary>A config value of an item by alias (<c>ManaCost</c>, <c>StaminaCost</c>, <c>Damage</c>) or <c>0x</c>
    /// id: <c>impactValues.&lt;alias&gt;</c>; its tooltip value follows.</summary>
    [TickThreadOnly]
    [RequiresCapability("kiln.gamedata")]
    public static GameDataConfig Config(this ContentEntry item, string alias) => item.Data().Config(alias);
}

/// <summary>Texts of a perk or buff clone in one language.</summary>
/// <param name="Name">The shown name; null: not given.</param>
/// <param name="Description">The shown description; null: not given.</param>
public sealed record GameDataTexts(string? Name = null, string? Description = null);

/// <summary>
/// A length request for <see cref="GameDataClone.GrowArrays"/>: at least <see cref="Count"/> elements (1..64), and for
/// a variant list (<c>BlobArray&lt;BlobVariant&lt;T&gt;&gt;</c>, required when the list is empty) the concrete element
/// <see cref="Type"/> name (such as <c>"BoxColliderData"</c>). Implicitly convertible from <see cref="int"/>.
/// </summary>
/// <param name="Count">Minimum number of elements (1 to 64).</param>
/// <param name="Type">Concrete variant element type name when seeding or appending to a variant list; null to duplicate the last element.</param>
public readonly record struct GameDataArrayGrow(int Count, string? Type = null)
{
    /// <summary>Shorthand for <c>new GameDataArrayGrow(count)</c>.</summary>
    public static implicit operator GameDataArrayGrow(int count) => new(count);

    internal JsonNode ToJsonNode()
    {
        if (Count is < 1 or > 64)
            throw new ArgumentOutOfRangeException(nameof(Count), Count, "GrowArrays count must be between 1 and 64.");
        if (Type is not null && string.IsNullOrWhiteSpace(Type))
            throw new ArgumentException("GrowArrays variant type name cannot be empty or whitespace.", nameof(Type));
        return Type is null
            ? JsonValue.Create(Count)
            : new JsonObject { ["count"] = Count, ["type"] = Type };
    }
}

/// <summary>
/// A clone definition for <see cref="GameDataRegistry.Define(GameDataClone)"/>: the data-pack <c>"add"</c> entry as an
/// object. <see cref="Fields"/> takes any pack value per path (numbers, names, <c>{"mul": 2}</c> as JSON nodes).
/// </summary>
public sealed class GameDataClone
{
    /// <summary>The clone's fixed GUID.</summary>
    public required Guid Guid { get; init; }

    /// <summary>The clone's name (letters, digits, <c>_ - .</c>): templates and perks get it as their debug name;
    /// rules, references and lookups use it.</summary>
    public required string Name { get; init; }

    /// <summary>The entry to copy: a name, GUID or <c>0x</c> id of the same section (a clone too).</summary>
    public required string Base { get; init; }

    /// <summary>Field values by path, as the JSON values a data pack writes.</summary>
    public Dictionary<string, JsonNode?> Fields { get; init; } = new();

    /// <summary><see cref="Fields"/> by typed path: <c>Values = { { GameFields.Templates.LifeTime.LifeTime, TimeSpan.FromSeconds(5) } }</c>.</summary>
    public FieldValues Values { get; } = new();

    /// <summary>Templates: components of the base the clone leaves out.</summary>
    public List<string> RemoveComponents { get; init; } = new();

    /// <summary>Templates: components of the game's types the clone gets zeroed when its base lacks them.</summary>
    public List<string> AddComponents { get; init; } = new();

    /// <summary>Templates: component type name to donor template (name, GUID, <c>0x</c> id, or <c>item:&lt;name&gt;</c>)
    /// whose component is deep-copied whole after <see cref="AddComponents"/> and before <see cref="GrowArrays"/> and <see cref="Fields"/>.</summary>
    public Dictionary<string, string> CopyComponents { get; init; } = new();

    /// <summary>Templates: BlobArray paths to extend (or seed when empty) before <see cref="Fields"/>, in insertion order.</summary>
    public Dictionary<string, GameDataArrayGrow> GrowArrays { get; init; } = new();

    /// <summary>Templates: a new creature of a clone that has <c>Flying</c> starts on the ground, however high it appears; it
    /// flies once it is told to. Without this, one that appears more than 0.25 m above the ground starts flying by itself.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX038")]
    public bool StartsOnGround { get; init; }

    /// <summary>Perks, buffs: the shown name / description in every language (<see cref="Texts"/> per language win).</summary>
    public string? DisplayName { get; init; }
    /// <summary>Perks, buffs: the shown description in every language.</summary>
    public string? Description { get; init; }

    /// <summary>Perks, buffs: texts per language key ("en", "de", "pt-BR"; "*" = every language).</summary>
    public Dictionary<string, GameDataTexts> Texts { get; init; } = new();

    /// <summary>Sequences: events the clone gets on top of the base's, each a whole copy of a game event, placed by its time
    /// (the data pack's <c>"addEvents"</c>). What is added when the clone is first built stays for this run of the game;
    /// each entry's <see cref="GameDataEventCopy.Fields"/> can be redefined. Since 0.2.0-dev.33.42.</summary>
    public List<GameDataEventCopy> AddEvents { get; init; } = new();

    /// <summary>The clone as the data pack's <c>"add"</c> object.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["guid"] = Guid.ToString("D"), ["name"] = Name, ["base"] = Base };
        if ((Fields?.Count ?? 0) + Values.Count > 0)
        {
            var f = new JsonObject();
            if (Fields is not null)
                foreach (var (k, v) in Fields) f[k] = v?.DeepClone();
            foreach (var (k, v) in Values.Json) f[k] = v.DeepClone();
            o["fields"] = f;
        }
        if (RemoveComponents is { Count: > 0 })
            o["removeComponents"] = new JsonArray(RemoveComponents.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
        if (AddComponents is { Count: > 0 })
            o["addComponents"] = new JsonArray(AddComponents.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
        if (CopyComponents is { Count: > 0 })
        {
            var cc = new JsonObject();
            foreach (var (comp, from) in CopyComponents) cc[comp] = from;
            o["copyComponents"] = cc;
        }
        if (GrowArrays is { Count: > 0 })
        {
            var ga = new JsonObject();
            foreach (var (path, spec) in GrowArrays) ga[path] = spec.ToJsonNode();
            o["growArrays"] = ga;
        }
        if (StartsOnGround) o["startsOnGround"] = true;
        if (AddEvents is { Count: > 0 })
            o["addEvents"] = new JsonArray(AddEvents.Select(e => (JsonNode?)e.ToJson()).ToArray());
        if (!string.IsNullOrEmpty(DisplayName)) o["displayName"] = DisplayName;
        if (!string.IsNullOrEmpty(Description)) o["description"] = Description;
        if (Texts is { Count: > 0 })
        {
            var t = new JsonObject();
            foreach (var (lang, x) in Texts)
            {
                var e = new JsonObject();
                if (!string.IsNullOrEmpty(x.Name)) e["name"] = x.Name;
                if (!string.IsNullOrEmpty(x.Description)) e["description"] = x.Description;
                t[lang] = e;
            }
            o["texts"] = t;
        }
        return o;
    }
}

/// <summary>
/// One event a sequence clone gets (<see cref="GameDataClone.AddEvents"/>): a copy of an event of the game, or of another
/// sequence clone, with everything hanging on it (its lists, strings and references). An event is not made from nothing:
/// name one that exists, then change what should differ with <see cref="Fields"/>. Since 0.2.0-dev.33.42.
/// </summary>
public sealed class GameDataEventCopy
{
    /// <summary>The event to copy: its type, and which of that type counted from 0 (<c>"SpawnImpact#1"</c>;
    /// <c>"SpawnImpact"</c> is the first).</summary>
    public required string Event { get; init; }

    /// <summary>The sub-sequence to copy it from: a name, a sequence's GUID, <c>"&lt;guid&gt;#k"</c>,
    /// <c>"item:&lt;name&gt;"</c> (the sequence that item casts), another clone's name. Null: the clone's base, the same
    /// sub-sequence as <see cref="SubSequence"/>.</summary>
    public string? From { get; init; }

    /// <summary>When it happens, counted from the sub-sequence's start. Null: when the copied event happens.</summary>
    public TimeSpan? Time { get; init; }

    /// <summary>The clone's sub-sequence it goes into, counted from 0.</summary>
    public int SubSequence { get; init; }

    /// <summary>Makes the sub-sequence longer when the event would end after it. Without this, a time past the end is
    /// refused.</summary>
    public bool Extend { get; init; }

    /// <summary>Values inside the copied event, by path (<c>"duration"</c>, <c>"scaleMod.z"</c>), as a data pack writes
    /// them. The paths are the names <c>Content.Sequences.Get(name)!.GetJson("events")</c> shows.</summary>
    public Dictionary<string, JsonNode?> Fields { get; init; } = new();

    internal JsonObject ToJson()
    {
        var o = new JsonObject { ["event"] = Event };
        if (From is not null) o["from"] = From;
        if (Time is { } t) o["time"] = t.TotalSeconds;
        if (SubSequence != 0) o["subSequence"] = SubSequence;
        if (Extend) o["extend"] = true;
        if (Fields is { Count: > 0 })
        {
            var f = new JsonObject();
            foreach (var (k, v) in Fields) f[k] = v?.DeepClone();
            o["fields"] = f;
        }
        return o;
    }
}

/// <summary>One clone definition as kiln.gamedata keeps it (<see cref="Content.GameDataDefinitions"/>).</summary>
/// <param name="State"><c>registered</c>, <c>pending</c> (waiting for a world), <c>waiting</c> (the world's registry is
/// not loaded yet), <c>error</c>, <c>orphaned</c> (its data pack went away; it stays registered).</param>
/// <param name="DefinitionJson">The definition as given (what Kiln clients get through the content sync).</param>
/// <param name="Section">The registry the clone is in.</param>
/// <param name="Guid">The clone's GUID.</param>
/// <param name="Id">The clone's id.</param>
/// <param name="Name">The clone's name.</param>
/// <param name="Base">The entry it was copied from.</param>
/// <param name="Owner">The owner that defined it, as kiln.gamedata reports it.</param>
/// <param name="Mod">The id of the mod that defined it (its code or its data pack); for a placeholder, the missing
/// mod's. Null when there is none.</param>
/// <param name="IsPlaceholder">True for a placeholder "[Missing: mod:name]" that keeps saved items and buffs of a
/// clone whose mod is gone.</param>
/// <param name="Error">Why the clone is not in the registry, if it is not.</param>
/// <param name="Warnings">Parts of the definition that were skipped.</param>
public sealed record GameDataDefinition(GameDataSection Section, Guid Guid, uint Id, string Name, string Base, string State,
    string Owner, string? Mod, bool IsPlaceholder, string? Error, IReadOnlyList<string> Warnings, string DefinitionJson)
{
    /// <summary>Additive native field on buff definitions: effective saveability matching character capture
    /// (true for clones in the published capture table, including kept placeholders);
    /// null when not reported by native or for non-buff sections.</summary>
    internal bool? WillSave { get; init; }
    internal byte? SavedSlot { get; init; }
    internal bool? SavedDespawnOnDeath { get; init; }

    /// <summary>A refused buff whose placeholder is in the published capture table.</summary>
    internal bool KeptInSave { get; init; }

    internal static GameDataDefinition? From(JsonObject o)
    {
        var section = (string?)o["section"] switch
        {
            "templates" => GameDataSection.Templates,
            "sequences" => GameDataSection.Sequences,
            "perks" => GameDataSection.Perks,
            "buffs" => GameDataSection.Buffs,
            _ => (GameDataSection)0,
        };
        if (section == 0 || !Guid.TryParse((string?)o["guid"], out var g)) return null;
        var idText = (string?)o["id"] ?? "0x0";
        var id = uint.TryParse(idText.StartsWith("0x") ? idText[2..] : idText, System.Globalization.NumberStyles.HexNumber, null, out var v) ? v : 0;
        var mod = (string?)o["mod"];
        return new GameDataDefinition(section, g, id, (string?)o["name"] ?? "", (string?)o["base"] ?? "", (string?)o["state"] ?? "",
            (string?)o["owner"] ?? "", string.IsNullOrEmpty(mod) ? null : mod, (bool?)o["placeholder"] ?? false, (string?)o["error"],
            (o["warnings"] as JsonArray)?.Select(x => (string?)x ?? "").ToList() ?? [], o["definition"]?.ToJsonString() ?? "{}")
        {
            WillSave = (bool?)o["willSave"],
            SavedSlot = (byte?)o["savedSlot"],
            SavedDespawnOnDeath = (bool?)o["savedDespawnOnDeath"],
            KeptInSave = (bool?)o["placeholder"] == true && (bool?)o["willSave"] == true,
        };
    }
}

/// <summary>Effective buff saveability and placeholder lookup shared by <see cref="BuffSlotBudgetReader"/> and
/// <c>Kiln.Abilities</c> (<c>Abilities.IsBuffSaved</c>, <c>BuffGrants</c>, placeholder join cleanup). Game buffs follow
/// their live <c>BuffType.isSaved</c> byte in O(1); buff clones consult the native <c>willSave</c> definition field
/// cached per <c>(content generation, buff count, buffCapture generation)</c>.</summary>
internal static unsafe class BuffSaveability
{
    private static readonly HashSet<uint> EmptySet = [];
    private static ulong _cacheContentGen = ulong.MaxValue;
    private static int _cacheBuffCount = -1;
    private static ulong _cacheCaptureGen = ulong.MaxValue;
    private static Dictionary<(uint Id, Guid Guid), bool>? _clones;

    internal static Func<uint, bool?>? EffectiveSavedOverride;

    internal static void ResetForTests()
    {
        EffectiveSavedOverride = null;
        _cacheContentGen = ulong.MaxValue;
        _cacheBuffCount = -1;
        _cacheCaptureGen = ulong.MaxValue;
        _clones = null;
    }

    internal static bool? EffectiveSaved(uint buffId)
    {
        if (EffectiveSavedOverride is { } ov) return ov(buffId);
        if (buffId == 0 || !Content.GameDataAvailable) return null;
        try
        {
            return Content.Buffs.Get(buffId) is { } entry ? EffectiveSaved(entry) : null;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException
                                      or KeyNotFoundException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool? EffectiveSaved(GameDataEntry entry)
    {
        if (EffectiveSavedOverride is { } ov) return ov(entry.Id);
        bool rawSaved;
        try
        {
            rawSaved = entry.Get("isSaved").Bool;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException
                                      or KeyNotFoundException or ArgumentException)
        {
            return null;
        }
        if (!entry.IsClone) return rawSaved;
        if (!rawSaved) return false;
        var map = CloneMap();
        // Older native services never saved clones. A raw inherited flag alone is not evidence of capture.
        return map is null ? null : map.GetValueOrDefault((entry.Id, entry.Guid));
    }

    internal static IReadOnlySet<uint> PlaceholderBuffIds()
    {
        if (!Content.GameDataAvailable) return EmptySet;
        try
        {
            if (Content.Buffs.Count == 0) return EmptySet;
            if (TryReadStatus(out _, out var mayHavePlaceholders) && !mayHavePlaceholders) return EmptySet;
            // A mod can reclaim its placeholder without changing the count or the set of saved types.
            // Never remove from a cached listing or from the hashed ID of a refused definition.
            if (!Content.TryGameDataDefinitions(out var defs)) return EmptySet;
            HashSet<uint>? ids = null;
            foreach (var d in defs)
            {
                if (d.Section != GameDataSection.Buffs || !d.IsPlaceholder || d.KeptInSave || d.Id == 0 || d.Guid == Guid.Empty ||
                    d.State != "registered" || d.Error is not null) continue;
                if (Content.Buffs.Get(d.Id) is { IsClone: true } live && live.Guid == d.Guid)
                    (ids ??= []).Add(d.Id);
            }
            return ids ?? EmptySet;
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException
                                      or KeyNotFoundException or ArgumentException or JsonException)
        {
            return EmptySet;
        }
    }

    private static Dictionary<(uint Id, Guid Guid), bool>? CloneMap()
    {
        var contentGen = Content.Status()?.Generation ?? 0;
        var buffCount = Content.Buffs.Count;
        var hasCapGen = TryReadStatus(out var capGen, out _);
        if (hasCapGen && _clones is not null && _cacheContentGen == contentGen && _cacheBuffCount == buffCount &&
            _cacheCaptureGen == capGen)
            return _clones;

        if (!Content.TryGameDataDefinitions(out var defs)) return null;

        var map = new Dictionary<(uint, Guid), bool>();
        foreach (var d in defs)
        {
            if (d.Section != GameDataSection.Buffs || d.Id == 0 || d.Guid == Guid.Empty) continue;
            map[(d.Id, d.Guid)] = d.State == "registered" && (!d.IsPlaceholder || d.KeptInSave) && d.WillSave == true;
        }
        if (hasCapGen)
        {
            _clones = map;
            _cacheContentGen = contentGen;
            _cacheBuffCount = buffCount;
            _cacheCaptureGen = capGen;
        }
        else
        {
            _clones = null;
        }
        return map;
    }

    private static bool TryReadStatus(out ulong captureGen, out bool mayHavePlaceholders)
    {
        captureGen = 0;
        mayHavePlaceholders = true;
        var gd = Content.GD;
        if (gd == null || gd->Status == null) return false;
        var (rc, text) = GameDataNative.Json((b, c, l) => gd->Status((byte*)b, c, (nuint*)l), 4096);
        if (rc != ContentNative.Ok || string.IsNullOrEmpty(text)) return false;
        try
        {
            var clones = JsonNode.Parse(text)?["clones"];
            var copy = clones?["buffCopy"];
            if ((copy?["placeholders"] ?? copy?["clones"]) is JsonValue count && count.TryGetValue<int>(out var n))
                mayHavePlaceholders = n != 0;
            if (clones?["buffCapture"]?["generation"] is JsonValue gv && gv.TryGetValue<ulong>(out var g))
            {
                captureGen = g;
                return true;
            }
        }
        catch (JsonException)
        {
        }
        return false;
    }
}

/// <summary>
/// Missing perk and buff clones (like kiln.content's missing items, MissingContent.cs): every perk / buff clone the
/// server world registered is recorded in the world's WorldData (Kiln's bundle <c>kiln.gamedata</c>, key
/// <c>missing-gamedata</c>) with its definition. At world load (kiln.content's ready callback, before the game reads the
/// save), a recorded clone that no loaded mod or pack defines gets a placeholder under its own GUID (the same id, so
/// saved items with the perk and saved buffs keep resolving): the recorded base made inert (no program, configs or
/// VFX), named <c>[Missing: mod:name]</c>. So does one whose mod is here and which this world refused.
/// When the mod comes back its definition takes the GUID over (state
/// <c>restored</c>). Kiln clients get the placeholders through the content sync like any definition.
/// Templates of mods (what a world's placed things are made from) are recorded beside them: GameDataMissing.Placed.cs.
/// </summary>
internal static unsafe partial class GameDataMissing
{
    internal const string Key = "missing-gamedata";
    /// <summary>Kiln.Saves' bundle of the record.</summary>
    internal const string Scope = "world/" + Id;
    private const string Id = "kiln.gamedata";

    public sealed class Record
    {
        public int Format { get; set; } = 1;
        /// <summary>GUID text -> what is needed to rebuild a placeholder.</summary>
        public Dictionary<string, SeenClone> Clones { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>GUID text -> a template of a mod that was in the game at the last save, for the entities the save may hold.
        /// Since 0.2.0-dev.33.23.</summary>
        public Dictionary<string, SeenPlaced> Placed { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        /// <summary>The revision of the save <see cref="Placed"/> was recorded for; 0: last saved by a Kiln that did not record it.</summary>
        public uint PlacedAt { get; set; }
    }

    public sealed class SeenClone
    {
        public string Section { get; set; } = "";
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string Base { get; set; } = "";
        public string? Mod { get; set; }
        public string? DisplayName { get; set; }
        public string Definition { get; set; } = "{}";
        /// <summary>Capture's decision, including edits. Null for records from before 0.2.0-dev.33.42.</summary>
        public bool? Saved { get; set; }
        public byte? SavedSlot { get; set; }
        public bool? SavedDespawnOnDeath { get; set; }
        public DateTime FirstSeen { get; set; }
        public DateTime LastSeen { get; set; }
    }

    /// <summary>Fallback safety pass when kiln.internal.registry v6 export_revision is unavailable. In steps, not time:
    /// 50 s with players, two minutes on an empty server, where less changes.</summary>
    internal const ulong SafetyPassEverySteps = 3000;

    private readonly struct ProbeState(bool hasStatus, byte ready, ulong generation, uint packs, uint changed,
        bool hasCounts, uint perks, uint buffs, uint templates, bool hasExportRev, ulong exportRev)
    {
        public readonly bool HasStatus = hasStatus;
        public readonly byte Ready = ready;
        public readonly ulong Generation = generation;
        public readonly uint Packs = packs;
        public readonly uint Changed = changed;
        public readonly bool HasCounts = hasCounts;
        public readonly uint Perks = perks;
        public readonly uint Buffs = buffs;
        public readonly uint Templates = templates;
        public readonly bool HasExportRev = hasExportRev;
        public readonly ulong ExportRev = exportRev;

        public bool HasSignal => HasStatus || HasCounts || HasExportRev;

        public ProbeSnapshot ToSnapshot() =>
            new(HasStatus, Ready, Generation, Packs, Changed, HasCounts, Perks, Buffs, Templates, HasExportRev, ExportRev);
    }

    private sealed class ProbeSnapshot(bool hasStatus, byte ready, ulong generation, uint packs, uint changed,
        bool hasCounts, uint perks, uint buffs, uint templates, bool hasExportRev, ulong exportRev)
    {
        public bool Matches(in ProbeState other) =>
            hasStatus == other.HasStatus && ready == other.Ready && generation == other.Generation &&
            packs == other.Packs && changed == other.Changed &&
            hasCounts == other.HasCounts && perks == other.Perks && buffs == other.Buffs && templates == other.Templates &&
            hasExportRev == other.HasExportRev && exportRev == other.ExportRev;
    }

    private sealed record RegistryCache(IKilnBackend Backend, nint Table);

    private static ModContext? _ctx;
    private static ulong _owner, _handle;
    private static string? _world;
    private static int _lastCount = -1;
    private static ulong _lastSignature;
    private static int _dirty;
    private static volatile ProbeSnapshot? _lastProbe;
    private static volatile RegistryCache? _registryCache;
    private static readonly List<string> _placed = new();

    /// <summary>Notifies the watcher that a runtime perk/buff define or pack apply may have changed the clone list.</summary>
    internal static void MarkDirty() => Volatile.Write(ref _dirty, 1);

    internal static void ResetForTests()
    {
        _ctx = null;
        _owner = 0;
        _handle = 0;
        _world = null;
        _lastCount = -1;
        _lastSignature = 0;
        _placed.Clear();
        Volatile.Write(ref _dirty, 0);
        _lastProbe = null;
        _registryCache = null;
        ResetPlacedForTests();
        MissingStandIns.ResetForTests();
    }

    private static bool TryReadStatus(out ContentNative.Status status)
    {
        ContentNative.Status s = default;
        var ct = Content.T;
        if (ct == null || ct->GetStatus == null)
        {
            status = default;
            return false;
        }
        s.Size = (uint)sizeof(ContentNative.Status);
        var ok = ct->GetStatus(&s) == ContentNative.Ok;
        status = s;
        return ok;
    }

    internal static bool TryReadExportRevision(out ulong revision)
    {
        var backend = Backend.Current;
        var cache = _registryCache;
        if (cache is null || !ReferenceEquals(cache.Backend, backend))
        {
            var raw = (ContentSync.BalanceRevisionTable*)backend.Service(
                ContentSync.BalanceRevisionTable.Name, ContentSync.BalanceRevisionTable.Version5);
            var valid = raw != null &&
                        raw->Version >= ContentSync.BalanceRevisionTable.Version6 &&
                        raw->Size >= ContentSync.BalanceRevisionTable.SizeV6 &&
                        raw->ExportRevision != null
                ? (nint)raw
                : 0;
            cache = new RegistryCache(backend, valid);
            _registryCache = cache;
        }
        var table = (ContentSync.BalanceRevisionTable*)cache.Table;
        if (table == null)
        {
            revision = 0;
            return false;
        }
        revision = table->ExportRevision();
        return true;
    }

    private static ProbeState ReadProbe(bool hasStatus, in ContentNative.Status status)
    {
        var gd = Content.GD;
        var hasCounts = gd != null && gd->Count != null;
        var perks = hasCounts ? gd->Count((uint)GameDataSection.Perks) : 0u;
        var buffs = hasCounts ? gd->Count((uint)GameDataSection.Buffs) : 0u;
        var templates = hasCounts ? gd->Count((uint)GameDataSection.Templates) : 0u;
        var hasExportRev = TryReadExportRevision(out var exportRev);
        return new ProbeState(hasStatus, status.Ready, status.Generation, status.Packs, status.Changed,
            hasCounts, perks, buffs, templates, hasExportRev, exportRev);
    }

    private static ProbeState CaptureProbe()
    {
        var hasStatus = TryReadStatus(out var status);
        return ReadProbe(hasStatus, in status);
    }

    /// <summary>Placeholders made at the last world load ("perks mod:name (0x...)").</summary>
    public static IReadOnlyList<string> Placed => _placed;

    // Subscribed from the module initializer, before any mod's OnLoad reaches Content (whose own ready callback runs
    // the mods' OnReady handlers): native ready callbacks run in subscription order, so the placeholders exist when
    // mods' handlers run, like kiln.content's MissingContent. The tick retries if the service was not there yet.
    [ModuleInitializer]
    internal static void Init()
    {
        ServiceTick.Add("kiln gamedata missing", static (in TickInfo t) => Tick(t.Step));
        try
        {
            Subscribe();
        }
        catch (Exception)
        {
        }
    }

    private static void Log(LogLevel level, string text) => Backend.Current.Log(0, level, "missing gamedata: " + text);

    private static bool HasServerWorld => !Kiln.Client.IsClient || Kiln.Client.IsHosting;

    private static void Subscribe()
    {
        if (_handle != 0) return;
        // the tables directly: touching Content here would run its static constructor (and its subscription) first
        if (Services.Get<GameDataNative.Table>(GameDataNative.Service, GameDataNative.Version) == null) return;
        // FromService: a table without the slots appended since (dev.28's transactions) still serves this
        var t = ContentNative.FromService((nint)Backend.Current.Service(ContentNative.Service, ContentNative.Version));
        if (t == null) return;
        ulong h = 0;
        if (t->SubscribeReady(0, &OnNativeReady, null, &h) == ContentNative.Ok) _handle = h;
    }

    private static bool Ensure()
    {
        if (_ctx != null) return true;
        if (!Saves.Available) return false;
        _ctx = HostAccess.CreateContext(new ModInfo(Id, "Kiln game data", "1", AppContext.BaseDirectory), 0, AppContext.BaseDirectory);
        try
        {
            _owner = Backend.Current.OwnerCreate("gamedata-missing");
            if (Content.T != null && _owner != 0)
            {
                using var s = new ContentNative.Utf8("missing gamedata");
                Content.T->LabelOwner(_owner, s.Str);
            }
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"no owner for placeholders: {e.Message}");
        }
        MissingStandIns.Listen();
        return true;
    }

    private static T AsKiln<T>(Func<T> fn)
    {
        var prev = ModAttribution.Capture();
        prev.SwitchTo(_ctx);
        try
        {
            return fn();
        }
        finally
        {
            prev.Restore();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNativeReady(ulong generation, uint reason, void* user)
    {
        try
        {
            Watch();  // before the game loads the world
            OnReady(reason == 1);
        }
        catch (Exception e)
        {
            try { Log(LogLevel.Error, $"failed: {e}"); } catch { }
        }
    }

    /// <summary>The save the game is about to read (MissingStandIns): a placeholder for every recorded clone that nothing defines
    /// and has none yet.</summary>
    /// <param name="waitForMods">Leave out what a loaded mod had in the world and has not defined yet.</param>
    /// <returns>Something was left out so: <see cref="StandInForLoadedMods"/> is due before the game reads the save.</returns>
    internal static bool BeforeLoad(Record rec, bool waitForMods)
    {
        if (Content.GD == null || !Ensure() || !Content.TryGameDataDefinitions(out var defs)) return false;
        var waits = StandInPlaced(rec, defs, waitForMods ? ForWhom.ModsNotLoaded : ForWhom.All);
        var have = new HashSet<Guid>(defs.Where(d => d.State != "orphaned").Select(d => d.Guid));
        var todo = new List<(Guid Guid, SeenClone Seen)>();
        foreach (var (g, seen) in rec.Clones)
            if (Guid.TryParse(g, out var guid) && !have.Contains(guid)) todo.Add((guid, seen));
        var before = _placed.Count;
        PlaceAll(todo, [], []);
        if (_placed.Count > before) Log(LogLevel.Warn, KeptText(_placed.GetRange(before, _placed.Count - before)));
        return waits;
    }

    // Why they stay, and what they cost (0.2.0-dev.33): an item, a character or the world may still name the id, and an offline
    // player's character cannot be checked, so a placeholder is never dropped while the world has it. A perk placeholder takes
    // no mod's room where the game's perk list grows (gamedata.perk_room; on a build where it cannot, it holds a slot of the
    // game's own room); a buff placeholder holds a record of Kiln's buff room until its mod takes it back.
    private static string KeptText(IReadOnlyList<string> placed)
    {
        var perks = placed.Count(p => p.StartsWith("perks ", StringComparison.Ordinal));
        return $"{placed.Count} perk / buff clone(s) of mods that are not loaded are kept as placeholders " +
               $"({perks} perk(s), {placed.Count - perks} buff(s)): items, characters and the world may still " +
               "name them (a player who is offline carries theirs), so they stay and do nothing until their mod is back; " +
               "perk placeholders take no room from mods where Kiln can grow the game's perk list (gamedata.perk_room), " +
               "a buff placeholder keeps " +
               $"its record of the buff room: {string.Join(", ", placed)}";
    }

    /// <summary>World load: placeholders for recorded clones nobody defines, then the record is brought up to date.</summary>
    internal static void OnReady(bool reload)
    {
        if (Content.GD == null || !HasServerWorld || !Ensure()) return;
        _lastProbe = null;
        var world = Saves.WorldId;
        var rec = AsKiln(() => WorldData.Get<Record>(Key));
        var dirty = false;
        try
        {
            dirty = Interlocked.Exchange(ref _dirty, 0) != 0;
            var probe = CaptureProbe();
            if (!Content.TryGameDataDefinitions(out var defs))
            {
                if (dirty) Volatile.Write(ref _dirty, 1);
                return;
            }
            if (!reload || world != _world)
            {
                _world = Saves.WorldDataReady ? world : null;  // a hosted world's record is not open yet: its load asks again
                _lastCount = -1;
                _lastSignature = 0;
                _placed.Clear();
                ClearUnsure();
                var byGuid = new Dictionary<Guid, GameDataDefinition>();
                foreach (var d in defs) byGuid.TryAdd(d.Guid, d);
                var todo = new List<(Guid Guid, SeenClone Seen)>();
                var refused = new Dictionary<Guid, string>();  // their mod is here, and the world does not take them: why
                foreach (var (g, seen) in rec.Clones)
                {
                    if (!Guid.TryParse(g, out var guid)) continue;
                    if (byGuid.TryGetValue(guid, out var cur) && cur.State != "orphaned")
                    {
                        if (cur.State != "error" || cur.IsPlaceholder) continue;  // defined (or already a placeholder)
                        refused[guid] = $"{Text(seen)}: {OneLine(cur.Error)}";
                    }
                    todo.Add((guid, seen));
                }
                var failures = new Dictionary<Guid, string>();
                PlaceAll(todo, refused, failures);  // in the record's order: one may be made from another
                if (Interlocked.Exchange(ref _dirty, 0) != 0) dirty = true;
                probe = CaptureProbe();
                if (!Content.TryGameDataDefinitions(out defs))
                {
                    if (refused.Count > 0)
                    {
                        _placed.Clear();
                        Log(LogLevel.Warn, RefusedText([.. refused.Values], 0) + ". Could not check registration");
                    }
                    if (dirty) Volatile.Write(ref _dirty, 1);
                    return;
                }
                // ApplyJson can accept a request before the batch header is published, or say "defined" for a full registry.
                // Only a registered placeholder of this GUID counts. Never match a refusal by the shared name alone.
                var gone = _placed;
                if (refused.Count > 0)
                {
                    var stands = defs.Where(d => d.IsPlaceholder && d.State == "registered" && d.Error is null)
                                     .Select(d => d.Guid).ToHashSet();
                    gone = [];
                    _placed.Clear();
                    foreach (var (guid, seen) in todo)
                    {
                        if (!stands.Contains(guid))
                        {
                            if (failures.TryGetValue(guid, out var reason)) refused[guid] += $" (no placeholder: {reason})";
                            continue;
                        }
                        _placed.Add(Text(seen));
                        if (!refused.ContainsKey(guid)) gone.Add(Text(seen));
                    }
                    Log(LogLevel.Warn, RefusedText([.. refused.Values], _placed.Count - gone.Count));
                }
                if (gone.Count > 0)
                {
                    // Why they stay, and what they cost (0.2.0-dev.33): an item, a character or the world may still name the id, and
                    // an offline player's character cannot be checked, so a placeholder is never dropped while the world has it.
                    // A perk placeholder takes no mod's room where the game's perk list grows (gamedata.perk_room; on a build where
                    // it cannot, it holds a slot of the game's own room); a buff placeholder holds a record of Kiln's buff room until
                    // its mod takes it back.
                    var perks = gone.Count(p => p.StartsWith("perks ", StringComparison.Ordinal));
                    var missing = todo.Any(t => !refused.ContainsKey(t.Guid) && t.Seen.Mod is { } mod && Mods.IsLoaded(mod))
                        ? "without a current definition" : "of mods that are not loaded";
                    Log(LogLevel.Warn, $"{gone.Count} perk / buff clone(s) {missing} are kept as placeholders " +
                                       $"({perks} perk(s), {gone.Count - perks} buff(s)): items, characters and the world may still " +
                                       "name them (a player who is offline carries theirs), so they stay and do nothing until their mod is back; " +
                                       "perk placeholders take no room from mods where Kiln can grow the game's perk list (gamedata.perk_room), " +
                                       "a buff placeholder keeps " +
                                       $"its record of the buff room: {string.Join(", ", gone)}");
                }
                else if (rec.Clones.Count > 0 && todo.Count == 0 && !defs.Any(d => d.IsPlaceholder))
                    Log(LogLevel.Info, $"world {world}: {rec.Clones.Count} perk / buff clone(s) recorded, all defined");
            }
            Update(rec, defs);
            _lastProbe = probe.HasSignal ? probe.ToSnapshot() : null;
        }
        catch
        {
            if (dirty) Volatile.Write(ref _dirty, 1);
            throw;
        }
    }

    internal static void Tick(ulong step)
    {
        if (_handle == 0 && step % 25 == 5) Subscribe();
        // before the game reads a save (a hosted world's too); never on a client that only joins, which needs no Kiln.Saves
        if (step % 25 == 5 && HasServerWorld) MissingStandIns.Listen();
        try
        {
            if (_handle != 0 && !Kiln.Client.IsClient) MissingStandIns.Tick();
        }
        catch (Exception e)
        {
            Log(LogLevel.Error, $"stand-ins for the world's placed things failed: {e}");
        }
        try
        {
            PlacedTick(step);
        }
        catch (Exception e)
        {
            Log(LogLevel.Warn, $"watching over the world's placed things failed: {e.Message}");
        }
        if (step % 100 != 7 || _ctx == null || !HasServerWorld) return;
        var dirty = false;
        var safetyDue = false;
        try
        {
            if (!TryReadStatus(out var status) || status.Ready == 0)
            {
                _lastProbe = null;
                return;
            }
            var world = Saves.WorldId;
            if (world != _world)
            {
                _lastProbe = null;
                // a hosted world's registries come up before the game loads it: now its own record is there
                if (Saves.WorldDataReady && world is not null) OnReady(false);
                return;
            }
            if (_world == null) return;
            dirty = Interlocked.Exchange(ref _dirty, 0) != 0;
            var unsure = ShouldRetryUnsure(out var unsureRetry);  // kiln.spawn's template list was read before these were in the game
            dirty |= unsure;
            var probe = ReadProbe(true, in status);
            var last = _lastProbe;
            safetyDue = !probe.HasExportRev && step >= SafetyPassEverySteps && step % SafetyPassEverySteps == 7;
            if (!dirty && !safetyDue && last is not null && probe.HasSignal && last.Matches(in probe))
                return;
            if (!Content.TryGameDataDefinitions(out var defs))
            {
                if (dirty || safetyDue) Volatile.Write(ref _dirty, 1);
                return;
            }
            var sig = RecordableSignature(defs, out var count);
            if (unsure || count != _lastCount || sig != _lastSignature)
            {
                NoteUnsureRetry(unsureRetry);
                Update(AsKiln(() => WorldData.Get<Record>(Key)), defs);
            }
            _lastProbe = probe.HasSignal ? probe.ToSnapshot() : null;
        }
        catch (Exception e)
        {
            if (dirty || safetyDue) Volatile.Write(ref _dirty, 1);
            Log(LogLevel.Warn, $"record update failed: {e.Message}");
        }
    }

    private static bool IsRecordable(GameDataDefinition d) =>
        d.Section is GameDataSection.Perks or GameDataSection.Buffs && d.State == "registered" && !d.IsPlaceholder &&
        d.Owner != "server sync" && d.Owner != "sync";

    private static ulong RecordableSignature(IReadOnlyList<GameDataDefinition> defs, out int count)
    {
        count = 0;
        ulong sig = 0;
        for (var i = 0; i < defs.Count; i++)
        {
            var d = defs[i];
            if (!IsRecordable(d) && !IsPlaceable(d)) continue;
            count++;
            unchecked { sig += EntryHash(d); }
        }
        return sig;
    }

    private static ulong EntryHash(GameDataDefinition d)
    {
        const ulong offset = 14695981039346656037UL;
        const ulong prime = 1099511628211UL;
        var h = offset;
        static ulong MixUInt(ulong h, uint v) => (h ^ v) * prime;
        static ulong MixString(ulong h, string? s)
        {
            if (s is null) return (h ^ 0xffUL) * prime;
            h = (h ^ (uint)s.Length) * prime;
            for (var i = 0; i < s.Length; i++) h = (h ^ s[i]) * prime;
            return h;
        }
        h = MixUInt(h, (uint)d.Section);
        h = MixUInt(h, d.Id);
        Span<byte> guid = stackalloc byte[16];
        d.Guid.TryWriteBytes(guid);
        for (var i = 0; i < 16; i++) h = (h ^ guid[i]) * prime;
        h = MixString(h, d.Name);
        h = MixString(h, d.Base);
        h = MixString(h, d.Mod);
        h = MixString(h, d.DefinitionJson);
        h = MixUInt(h, d.WillSave == true ? 1u : 0u);
        h = MixUInt(h, d.SavedSlot ?? byte.MaxValue);
        h = MixUInt(h, d.SavedDespawnOnDeath == true ? 1u : 0u);
        return h;
    }

    private static void Update(Record rec, IReadOnlyList<GameDataDefinition> defs, bool saving = false)
    {
        var now = DateTime.UtcNow;
        var added = 0;
        var count = 0;
        ulong sig = 0;
        var placed = 0;
        _updated = rec;
        _live.Clear();
        BeginUnsure();
        for (var i = 0; i < defs.Count; i++)
        {
            var d = defs[i];
            var placeable = IsPlaceable(d);
            if (!placeable && !IsRecordable(d)) continue;
            count++;
            unchecked { sig += EntryHash(d); }
            if (placeable)
            {
                placed += UpdatePlaced(rec, d, defs, now, saving);
                continue;
            }
            var key = d.Guid.ToString("D");
            if (!rec.Clones.TryGetValue(key, out var s))
            {
                rec.Clones[key] = s = new SeenClone { FirstSeen = now };
                added++;
            }
            s.Section = d.Section == GameDataSection.Perks ? "perks" : "buffs";
            s.Id = $"0x{d.Id:x8}";
            s.Name = d.Name;
            s.Base = d.Base;
            s.Mod = d.Mod;
            s.Definition = d.DefinitionJson;
            s.DisplayName = DisplayOf(d.DefinitionJson);
            s.Saved = d.WillSave;
            s.SavedSlot = d.SavedSlot;
            s.SavedDespawnOnDeath = d.SavedDespawnOnDeath;
            s.LastSeen = now;
        }
        FinishUnsure();
        _lastCount = count;
        _lastSignature = sig;
        if (added > 0) Log(LogLevel.Info, $"world {_world}: {added} new perk / buff clone(s) recorded ({rec.Clones.Count} in all): kept as placeholders if their mod goes away");
        if (placed > 0) Log(LogLevel.Info, $"world {_world}: {placed} new template(s) of placed things recorded ({rec.Placed.Count} in all): the world is copied first if a start does not have them");
    }

    private static string? DisplayOf(string json)
    {
        try
        {
            var o = JsonNode.Parse(json) as JsonObject;
            return (string?)o?["displayName"] ?? (string?)o?["texts"]?["en"]?["name"] ?? (string?)o?["texts"]?["*"]?["name"];
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Every placeholder of a world's load in one data-pack document: kiln.gamedata registers the list as one batch and
    // publishes one buff collection header for it. A define each publishes a header per buff clone, and none of them can be
    // freed (a lab: 2,096 placeholders, 2,097 headers, 167 MB of near memory). Without kiln.content's table: one by one.
    private static void PlaceAll(List<(Guid Guid, SeenClone Seen)> todo, Dictionary<Guid, string> refused, Dictionary<Guid, string> failures)
    {
        if (todo.Count == 0) return;
        var t = Content.T;
        if (t == null)
        {
            foreach (var (g, seen) in todo) Place(g, seen, refused.ContainsKey(g), failures);
            return;
        }
        var lists = new Dictionary<string, JsonArray>();
        foreach (var (g, seen) in todo)
        {
            var (section, ph, _) = Placeholder(g, seen, refused.ContainsKey(g));
            var key = section == GameDataSection.Perks ? "perks" : "buffs";
            if (!lists.TryGetValue(key, out var list)) lists[key] = list = new JsonArray();
            list.Add(ph);
        }
        var (rc, errors) = ApplyAdds(t, lists);
        if (rc != ContentNative.Ok && rc != ContentNative.InvalidArgument)
        {
            Log(LogLevel.Warn, $"placeholders as one document: {ContentNative.Message(rc)}; one by one");
            foreach (var (g, seen) in todo) Place(g, seen, refused.ContainsKey(g), failures);
            return;
        }
        foreach (var (g, seen) in todo)
        {
            var prefix = $"{seen.Section}.add {seen.Name}: ";
            var why = errors.FirstOrDefault(e => e.StartsWith(prefix, StringComparison.Ordinal));
            if (why == null) _placed.Add(Text(seen));
            else if (refused.ContainsKey(g)) failures[g] = OneLine(why[prefix.Length..]);
            else Log(LogLevel.Warn, $"{Text(seen)}: no placeholder: {OneLine(why[prefix.Length..])}");
        }
    }

    // One data-pack document with the sections' "add" lists; what it says is wrong with each entry ("<section>.add <name>: why").
    private static (int Rc, List<string> Errors) ApplyAdds(ContentNative.Table* t, Dictionary<string, JsonArray> lists)
    {
        var doc = new JsonObject { ["format"] = 1 };
        foreach (var (key, list) in lists) doc[key] = new JsonObject { ["add"] = list };
        const int cap = 1 << 20;
        var buf = (byte*)NativeMemory.Alloc(cap);
        int rc;
        string text;
        try
        {
            nuint len = 0;
            using (var j = new ContentNative.Utf8(doc.ToJsonString()))
            using (var src = new ContentNative.Utf8("missing gamedata"))
                rc = t->ApplyJson(_owner, j.Str, src.Str, buf, cap, &len);
            text = System.Text.Encoding.UTF8.GetString(buf, (int)Math.Min(len, (nuint)(cap - 1)));
        }
        finally
        {
            NativeMemory.Free(buf);
        }
        var errors = new List<string>();
        try
        {
            if (JsonNode.Parse(text)?["errors"] is JsonArray es) errors.AddRange(es.Select(e => (string?)e ?? ""));
        }
        catch (JsonException)
        {
        }
        return (rc, errors);
    }

    private static string Text(SeenClone seen) => $"{seen.Section} {seen.Mod ?? "?"}:{seen.Name} ({seen.Id})";

    private static string OneLine(string? why) =>
        string.IsNullOrWhiteSpace(why) ? "no reason given" : string.Join(' ', why.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static string RefusedText(IReadOnlyList<string> why, int kept)
    {
        const int most = 12;
        return $"{why.Count} perk / buff clone(s) of mods that are here were refused at this start: " +
               string.Join("; ", why.Take(most)) + (why.Count > most ? $"; and {why.Count - most} more" : "") +
               (kept == 0 ? "" : $". {(kept == why.Count ? "They" : $"{kept} of them")} are kept as placeholders that do nothing until the mod can define them");
    }

    private static (GameDataSection Section, JsonObject Json, string Label) Placeholder(Guid guid, SeenClone seen, bool refused)
    {
        var mod = seen.Mod ?? "?";
        var label = $"{mod}:{seen.Name}";
        var section = seen.Section == "perks" ? GameDataSection.Perks : GameDataSection.Buffs;
        var here = refused || Mods.IsLoaded(mod);
        var of = new JsonObject { ["mod"] = mod, ["name"] = seen.Name, ["displayName"] = seen.DisplayName };
        if (refused && section == GameDataSection.Buffs && KeptInSave(seen) is { } kept) of["kept"] = kept;
        return (section, new JsonObject
        {
            ["guid"] = guid.ToString("D"),
            ["name"] = seen.Name,
            ["base"] = seen.Base,
            ["displayName"] = $"[Missing: {label}]",
            ["description"] = $"This {(section == GameDataSection.Perks ? "perk" : "effect")} ({seen.DisplayName ?? seen.Name}) comes from the mod \"{mod}\", " +
                              (here ? "which could not make it this time. It does nothing until the mod can."
                                  : "which is not installed. It does nothing until the mod is back."),
            ["placeholder"] = of,
        }, label);
    }

    // What the placeholder of a buff has to say about saves so that a character's effect is still in the next one, and ends on
    // death as it did; null: the saves had none. The placeholder of a mod that is gone never saves: its effects are taken off.
    private static JsonObject? KeptInSave(SeenClone seen)
    {
        if (seen.Saved == false) return null;  // a later edit can turn off an explicit isSaved
        JsonObject? fields = null;
        try
        {
            fields = (JsonNode.Parse(seen.Definition) as JsonObject)?["fields"] as JsonObject;
        }
        catch (JsonException)
        {
        }
        JsonNode? Field(string name) => fields?.FirstOrDefault(f => f.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value?.DeepClone();
        if ((seen.Saved == true ? JsonValue.Create(true) : Field("isSaved")) is not { } saved) return null;
        var kept = new JsonObject { ["isSaved"] = saved };
        if ((JsonValue.Create(seen.SavedDespawnOnDeath) ?? Field("despawnOnDeath")) is { } ends) kept["despawnOnDeath"] = ends;
        if ((JsonValue.Create(seen.SavedSlot) ?? Field("slot")) is { } slot) kept["slot"] = slot;
        return kept;
    }

    private static void Place(Guid guid, SeenClone seen, bool refused, Dictionary<Guid, string> failures)
    {
        var (section, ph, label) = Placeholder(guid, seen, refused);
        try
        {
            using var j = new ContentNative.Utf8(ph.ToJsonString());
            var (rc, text) = GameDataNative.Json((b, c, l) => Content.GD->Define(_owner, (uint)section, j.Str, (byte*)b, c, (nuint*)l), 4096);
            if (rc != ContentNative.Ok) throw new InvalidOperationException((string?)JsonNode.Parse(text)?["error"] ?? ContentNative.Message(rc));
            _placed.Add(Text(seen));
        }
        catch (Exception e)
        {
            if (refused) failures[guid] = OneLine(e.Message);
            else Log(LogLevel.Warn, $"{seen.Section} {label} ({guid}): no placeholder: {OneLine(e.Message)}");
        }
    }
}
