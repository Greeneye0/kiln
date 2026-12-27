// SPDX-License-Identifier: MIT
// CreatureBlock.VisibilityRange while the game runs (since 0.2.0-dev.33.37): what a block asks for is an intent, applied to
// kiln.world.relevance (Kiln.World) where an authoritative server world runs, and nowhere else.
//  - A dedicated server and a hosted game apply it on the tick thread once the template GUID is known; a game body's
//    GUID is resolved from the game's template catalog/gamedata and retried every 25 steps until ready (also after a
//    host starts a world later).
//  - A game that only joined a server applies nothing and reports nothing: it has no authoritative server world.
//  - An unavailable capability on a server is recorded as the block's error once, by name.
//  - Each layer is owned by the defining mod (its owner) and cleared on unload or hot reload (ModBlocks.Reset).
namespace Kiln;

internal static class VisibilityRangeRuntime
{
    internal const double WarnAboveMeters = 400.0;
    private const int UnknownTries = 40;   // about 1000 steps
    private const string Capability = World.RelevanceRangeCapability;

    private sealed class Intent(ModBlocks mod, string block, Guid templateGuid, string templateName, float rangeMeters)
    {
        public readonly ModBlocks Mod = mod;
        public readonly string Block = block;
        public readonly Guid FixedGuid = templateGuid;
        public readonly string TemplateName = templateName;
        public readonly float RangeMeters = rangeMeters;
        public ulong AppliedOwner;
        public Guid AppliedTemplate;
        public bool Done;
        public int Tries;
        public bool Said;
    }

    private static readonly object Gate = new();
    private static readonly List<Intent> Intents = [];
    private static IDisposable? _tick;

    /// <summary>A server world may run in this process: a dedicated server, or a game that hosts (tests set it).</summary>
    internal static Func<bool> ServerHere = () => !BlocksBridge.IsClient || Client.IsHosting;
    /// <summary>A capability policy holds this row here: the intent waits without becoming a block error (tests set it).</summary>
    internal static Func<bool> Held = () => Capabilities.IsHeld(Capability);
    /// <summary>Resolves a game body's template name to its GUID once content is loaded (tests set it).</summary>
    internal static Func<string, Guid?> ResolveTemplateGuid = ResolveTemplate;
    /// <summary>Sets the template's visibility range under the mod's owner (tests set it).</summary>
    internal static Action<ModBlocks, Guid, float> Set = (mod, template, range) => World.SetTemplateVisibilityRange(mod.Owner, template, range);
    /// <summary>Clears one applied template visibility layer on unload/reload (tests set it).</summary>
    internal static Action<ulong, Guid> Clear = World.ClearTemplateVisibilityRange;
    /// <summary>How the retry gets its tick (tests set it and call <see cref="Step"/> themselves).</summary>
    internal static Func<Action<ulong>, IDisposable?> AddTick = step => BlocksBridge.AddTick("kiln blocks creature visibility range", step);

    private static Guid? ResolveTemplate(string templateName)
    {
        if (Content.GameDataAvailable)
        {
            try
            {
                if (Content.Templates.Get(templateName) is { Guid: var g } && g != Guid.Empty) return g;
            }
            catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { }
        }
        if (Creatures.Available && Creatures.Template(templateName) is { Id: var cg } && cg != Guid.Empty) return cg;
        if (Spawn.Available && Spawn.Lookup(templateName) is { Id: var sg } && sg != Guid.Empty) return sg;
        return null;
    }

    public static void Add(ModBlocks mod, string block, Guid templateGuid, string templateName, float rangeMeters)
    {
        if (!(rangeMeters > 0f) || !float.IsFinite(rangeMeters)) return;
        lock (Gate)
        {
            Intents.Add(new Intent(mod, block, templateGuid, templateName, rangeMeters));
            _tick ??= AddTick(Step);
        }
    }

    /// <summary>The mod reloads or is gone: its visibility layers are cleared and its intents are forgotten.</summary>
    public static void Forget(ModBlocks mod)
    {
        List<Intent> gone;
        lock (Gate)
        {
            gone = Intents.Where(i => ReferenceEquals(i.Mod, mod)).ToList();
            Intents.RemoveAll(i => ReferenceEquals(i.Mod, mod));
        }
        foreach (var i in gone)
            if (i.AppliedTemplate != Guid.Empty)
            {
                try { Clear(i.AppliedOwner, i.AppliedTemplate); }
                catch (Exception e) when (e is InvalidOperationException or KilnUnavailableException) { }
            }
    }

    /// <summary>For tests: forget everything.</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Intents.Clear();
            _tick?.Dispose();
            _tick = null;
        }
    }

    internal static int Waiting
    {
        get { lock (Gate) return Intents.Count(i => !i.Done); }
    }

    internal static void Step(ulong step)
    {
        if (step % 25 != 1) return;
        List<Intent> todo;
        lock (Gate) todo = Intents.Where(i => !i.Done).ToList();
        if (todo.Count == 0 || !ServerHere()) return;      // a joined game: nothing to rule, nothing to say
        if (Held())
        {
            // A policy hold is temporary: say so once per block and retain the intent.
            foreach (var i in todo.Where(i => !i.Said))
            {
                i.Said = true;
                BlocksBridge.Log(LogLevel.Info, $"blocks: {i.Mod.Id}: block {i.Block}: visibilityRange waits: {Capability} is held by capability policy here");
            }
            return;
        }
        foreach (var i in todo)
        {
            var guid = i.FixedGuid != Guid.Empty ? i.FixedGuid : ResolveTemplateGuid(i.TemplateName) ?? Guid.Empty;
            if (guid == Guid.Empty)
            {
                if (++i.Tries == UnknownTries)
                {
                    var text = $"block {i.Block}, visibilityRange: the game still has no template \"{i.TemplateName}\" after {UnknownTries} tries; visibilityRange is set when it has";
                    lock (i.Mod.Warnings) i.Mod.Warnings.Add(text);
                    BlocksBridge.Log(LogLevel.Warn, $"blocks: {i.Mod.Id}: {text}");
                }
                continue;
            }
            try
            {
                Set(i.Mod, guid, i.RangeMeters);
                i.AppliedOwner = i.Mod.Owner;
                i.AppliedTemplate = guid;
                i.Done = true;
                BlocksBridge.Log(LogLevel.Info, $"blocks: {i.Mod.Id}: block {i.Block}: visibilityRange {i.RangeMeters:0.#} m on template {i.TemplateName}");
            }
            catch (KilnUnavailableException e)
            {
                // Off on a game that could run a server world: record once as the block's error.
                Problem(i, e.Message);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                Problem(i, e.Message);
            }
        }
    }

    private static void Problem(Intent i, string why)
    {
        i.Done = true;
        var text = $"block {i.Block}, visibilityRange: {why}";
        lock (i.Mod.Errors) i.Mod.Errors.Add(text);
        i.Mod.ReportDirty = true;
        BlocksBridge.Log(LogLevel.Error, $"blocks: {i.Mod.Id}: {text}");
    }
}
