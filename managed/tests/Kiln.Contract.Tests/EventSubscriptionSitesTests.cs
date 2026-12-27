// SPDX-License-Identifier: MIT
// Every place in Kiln that subscribes to the event bus (about 200), read from the compiled services (Kiln 1.0, trap 1 of the
// late calls). A service often starts at its first use: inside a mod's call, on that mod's own thread, or on what is left of a
// mod that unloaded. What it subscribes there is Kiln's: filed under that mod it would go with the mod's unload, for everyone,
// and as a late call it would never be subscribed at all. With no mod on the thread Events.On keeps a subscription Kiln's when
// a service calls it (ModAttribution.IsKilnService of the calling assembly) with a handler whose code is a service's. This test
// holds every site to that and fails for a new one that is in neither group:
// - Kiln's own: a service calls with its own method or lambda, which holds no delegate that could be a mod's, or Kiln.Api
//   itself calls OnBeforeMods (internal: never a mod's, and never a late call);
// - listed below by name, with who answers for the owner: a handler passed on from a variable, one that holds a delegate, and
//   Events.Register, whose object is a mod's.
// With a mod on the thread the subscription is that mod's (one service does that on purpose), so a start inside a mod's call
// must take the mod off first. The second test reads that from the source: the method clears it before it subscribes, or the
// class is listed with why no mod can be there.
// The sites it found, with their calling and handler assemblies: EventSubscriptionSites.tsv beside the test (and its output).
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Xunit;

namespace Kiln.Contract.Tests;

public sealed class EventSubscriptionSitesTests(ITestOutputHelper output)
{
    /// <summary>Sites whose handler the compiled code does not show to be the service's own, by "assembly class event", with
    /// what makes the owner right. A new row says who the handler can belong to and which test holds that.</summary>
    private static readonly Dictionary<string, string> Listed = new(StringComparer.Ordinal)
    {
        ["Kiln.Host ModManager Register"] = "a mod's instance, registered in the mod's own entry (Invoke puts it on the thread)",
        ["Kiln.Host LibraryRuntime Register"] = "a mod's instance, registered in the mod's own frame (FrameScope)",
        ["Kiln.Gameplay MissingItemsGate T"] = "a local function over the gate's own On... methods",
        ["Kiln.Ui EmfCanvases RenderFrameEvent"] = "its own Draw, through the seam its tests replace",
        ["Kiln.Abilities LiveGemBackend ImpactSignalEvent"] = "the registry's own signal handler, through its backend seam",
        ["Kiln.Items Items ContainerContentsEvent"] = "Items.OnContentsChanged passes the mod's own delegate on: Events.On finds its mod (ContentsTests)",
        ["Kiln.Terrain BuildTerrainBackend WorldSavedEvent"] = "Kiln.Terrain's own follow-up to the next save",
        ["Kiln.Terrain BuildTerrainBackend ServerStartingEvent"] = "the end of that wait, when the world closed without a save",
        ["Kiln.Build Build ServerStoppingEvent"] = "PlaceOnce's own end of a call whose world stops, disposed with the call",
        ["Kiln.Blocks WornViewer PlayerEquipmentChangedEvent"] = "the viewer's own; the delegates it holds are WornVfx's",
        ["Kiln.Blocks WornViewer PlayerStateChangedEvent"] = "the viewer's own; the delegates it holds are WornVfx's",
        ["Kiln.Blocks WornViewer ServerStoppingEvent"] = "the viewer's own; the delegates it holds are WornVfx's",
    };

    private const string Tick = "only Kiln's service tick gets there, which runs with no mod (ServiceTick.Run)",
        Start = "a start class's: Kiln's first service tick runs it, or the host before the mods load, with no mod";

    /// <summary>Classes that subscribe in a method that does not take the mod off the thread itself, by "assembly class", with why
    /// none is there. A row may outlive its site: a start block that begins to clear the mod needs no change here.</summary>
    private static readonly Dictionary<string, string> NoModThere = new(StringComparer.Ordinal)
    {
        ["Kiln.Abilities GemCraftingGate"] = Tick,
        ["Kiln.Abilities LiveGemBackend"] = "GemRegistry's start clears it",
        ["Kiln.Audio AudioRelay"] = "Start clears it",
        ["Kiln.Blocks AbilityRuntime"] = Tick,
        ["Kiln.Blocks AreaPropRuntime"] = Tick,
        ["Kiln.Blocks BlockRuntime"] = Tick,
        ["Kiln.Blocks BlocksStartup"] = Tick,
        ["Kiln.Blocks BoneClipStates"] = Tick,
        ["Kiln.Blocks ConfigTooltip"] = "GearKeep's start clears it",
        ["Kiln.Blocks ContainerRuntime"] = Tick,
        ["Kiln.Blocks EffectActions"] = Tick,
        ["Kiln.Blocks InteractRuntime"] = Tick,
        ["Kiln.Blocks LookGame"] = Tick,
        ["Kiln.Blocks LootRuntime"] = Tick,
        ["Kiln.Blocks PlayerTriggers"] = Tick,
        ["Kiln.Blocks ScreenBlocks"] = Tick,
        ["Kiln.Blocks StationGuard"] = Tick + ", or the pump of the players' held actions, which that tick runs",
        ["Kiln.Blocks StationsCore"] = Tick,
        ["Kiln.Blocks StatusControls"] = Tick,
        ["Kiln.Blocks WornViewer"] = Tick,
        ["Kiln.Build Build"] = "PlaceOnce's, the mod's on purpose: it ends a waiting call of that mod and goes with the call or the mod",
        ["Kiln.Chat NativeCommands"] = Start,
        ["Kiln.Combat Combat"] = "the native event batch, which runs with no mod",
        ["Kiln.Content Content"] = Tick,
        ["Kiln.Creatures HealthFloors"] = "Set clears it",
        ["Kiln.Gameplay GrappleNet"] = Start,
        ["Kiln.Gameplay MissingItemsGate"] = Tick,
        ["Kiln.Host LibraryRuntime"] = "the mod's own object, with the mod on the thread",
        ["Kiln.Host ModManager"] = "the mod's own object, with the mod on the thread",
        ["Kiln.Items AmmoSelectGuard"] = Tick + ", or the pump of the players' held actions, which that tick runs",
        ["Kiln.Items Items"] = "Items.OnContentsChanged, the calling mod's on purpose: it goes with that mod",
        ["Kiln.Map MapOfferRuntime"] = "MapRuntime.EnsureStarted clears it",
        ["Kiln.Map NativeMapActionsRuntime"] = "MapRuntime.EnsureStarted clears it",
        ["Kiln.ModValues ModValuesStream"] = "the service's start clears it",
        ["Kiln.Pets PetsStartup"] = Start,
        ["Kiln.Players PlayerGearVisibilityRuntime"] = Start,
        ["Kiln.Quests NativeQuests"] = "the engine's start clears it (Start), or Kiln's service tick, which runs with no mod (PlaceNpc)",
        ["Kiln.Quests QuestCharacters"] = "the engine's start clears it",
        ["Kiln.Quests WorldProgressPump"] = Tick,
        ["Kiln.Rules RulesRuntime"] = "Start clears it (AsKiln)",
        ["Kiln.Rules RulesSkillCost"] = Start,
        ["Kiln.Rules RulesStartup"] = Start,
        ["Kiln.Rules RuleZoneRuntime"] = "Subscribe clears it (Neutral)",
        ["Kiln.Saves ServerCharacters"] = Start,
        ["Kiln.Terrain BuildTerrainBackend"] = "the mod's on purpose: a follow-up to the next save that holds the mod's plans and goes with it",
        ["Kiln.Vfx VfxRelay"] = "Start clears it",
        ["Kiln.Visuals BoneSync"] = Tick,
        ["Kiln.Visuals VisualsRuntime"] = "EnsureStarted clears it",
    };

    internal sealed record Site(string Caller, string Class, string Event, string? Handler, string HandlerText, string? Problem)
    {
        public string Key => $"{Caller} {Class} {Event}";
    }

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(c => c.Value);

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

    // ---- reading the sites ----

    internal static List<Site> Read(Assembly service)
    {
        var sites = new List<Site>();
        foreach (var type in service.GetTypes())
            foreach (var method in type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All)))
                if (method.GetMethodBody()?.GetILAsByteArray() is { } il)
                    Read(method, il, sites);
        return sites;
    }

    private static void Read(MethodBase method, byte[] il, List<Site> sites)
    {
        var typeArguments = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArguments = method.IsGenericMethodDefinition ? method.GetGenericArguments() : null;
        MethodBase? target = null;                                 // the method the last ldftn took
        (Type Delegate, MethodBase Method)? made = null;           // the last delegate made of one
        for (var at = 0; at < il.Length;)
        {
            var code = il[at] == 0xFE ? Codes[unchecked((short)(0xFE00 | il[at + 1]))] : Codes[il[at]];
            at += code.Size;
            var operand = at;
            at += code.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(il, operand),
                _ => 4,
            };
            if (code.OperandType != OperandType.InlineMethod) continue;
            var called = method.Module.ResolveMethod(BitConverter.ToInt32(il, operand), typeArguments, methodArguments)!;
            if (code == OpCodes.Ldftn || code == OpCodes.Ldvirtftn) target = called;
            else if (code == OpCodes.Newobj)
            {
                if (target is not null && typeof(Delegate).IsAssignableFrom(called.DeclaringType)) made = (called.DeclaringType!, target);
                target = null;
            }
            else if (EventOf(called) is { } subscribed)
            {
                var handler = made is { } m && m.Delegate == typeof(Action<>).MakeGenericType(subscribed) ? m.Method : null;
                sites.Add(Of(method, called.Name, subscribed.Name, handler));
                made = null;
            }
            else if (called.DeclaringType == typeof(Events) && called.Name == nameof(Events.Register))
                sites.Add(new Site(method.Module.Assembly.GetName().Name!, ClassOf(method), "Register", null, "an object's [Subscribe] methods", "hands over an object"));
        }
    }

    // The event a call subscribes to, or null. ConfigFile.Changed takes its owner by the same rule (Events.TryOwner).
    private static Type? EventOf(MethodBase called) =>
        called.DeclaringType == typeof(Events) && called.Name is "On" or "OnBeforeMods" && called is MethodInfo { IsGenericMethod: true } on ? on.GetGenericArguments()[0]
        : called.DeclaringType == typeof(ConfigFile) && called.Name == "add_Changed" ? typeof(ConfigChangedEvent) : null;

    private static Site Of(MethodBase method, string member, string ev, MethodBase? handler)
    {
        var caller = method.Module.Assembly;
        var name = caller.GetName().Name!;
        var api = caller == typeof(Events).Assembly && member == nameof(Events.OnBeforeMods);
        var problem = !api && !ModAttribution.IsKilnService(caller) ? "the caller does not count as a service of Kiln's"
            : handler is null ? "the handler comes from a variable"
            : !api && !ModAttribution.IsKilnService(handler.Module.Assembly) ? $"the handler's code is {handler.Module.Assembly.GetName().Name}'s"
            : Holds(handler.DeclaringType!, []) is { } held ? $"the handler holds a delegate ({held})" : null;
        return new Site(name, ClassOf(method), ev, handler?.Module.Assembly.GetName().Name,
            handler is null ? "?" : $"{handler.DeclaringType!.Name}.{handler.Name}", problem);
    }

    // A delegate (or something that can be one) among what a closure captured, the closures around it included. A lambda or
    // method of an ordinary class holds only its own service's object.
    private static string? Holds(Type holder, HashSet<Type> seen)
    {
        if (!holder.Name.StartsWith("<>c__DisplayClass", StringComparison.Ordinal) || !seen.Add(holder)) return null;
        foreach (var field in holder.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
        {
            if (field.Name.StartsWith("<>9__", StringComparison.Ordinal)) continue;  // where the compiler keeps the closure's own lambda once made
            if (field.FieldType.IsGenericParameter || field.FieldType == typeof(object) || typeof(Delegate).IsAssignableFrom(field.FieldType))
                return $"{field.FieldType.Name} {field.Name}";
            if (Holds(field.FieldType, seen) is { } inner) return inner;
        }
        return null;
    }

    // The class as the source names it: the outermost one around lambdas, closures and iterators.
    private static string ClassOf(MethodBase method)
    {
        var type = method.DeclaringType!;
        while (type.DeclaringType is { } outer) type = outer;
        return type.Name.Split('`')[0];
    }

    // ---- which assemblies ----

    private static string Managed([CallerFilePath] string self = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(self)!, "..", ".."));

    /// <summary>A place in the source, and whether the method around it takes the mod off the thread first.</summary>
    private sealed record Place(string Project, string Class, string Where, bool Clears);

    // The sites the source has (Kiln.TestKit is a harness: it runs with the tests and is no service).
    private static List<Place> InSource()
    {
        var managed = Managed();
        var found = new List<Place>();
        foreach (var project in Directory.GetDirectories(Path.Combine(managed, "services")).Concat(Directory.GetDirectories(managed, "Kiln.*")))
        {
            var name = Path.GetFileName(project);
            if (name is "Kiln.TestKit" or "Kiln.Analyzers") continue;
            foreach (var file in Directory.EnumerateFiles(project, "*.cs", SearchOption.AllDirectories))
            {
                var relative = Path.GetRelativePath(project, file).Replace('\\', '/');
                if (relative.Split('/')[..^1].Any(p => p is "obj" or "bin" or "tests")) continue;
                var text = File.ReadAllText(file);
                if (!text.Contains("Events.", StringComparison.Ordinal)) continue;
                found.AddRange(InSource(text).Select(s => new Place(name, s.Class, $"{relative}:{s.Line}", s.Clears)));
            }
        }
        return found;
    }

    private static IEnumerable<(string Class, int Line, bool Clears)> InSource(string text) =>
        CSharpSyntaxTree.ParseText(text, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot().DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Where(i => i.Expression is MemberAccessExpressionSyntax { Name.Identifier.Text: "On" or "OnBeforeMods" or "Register" } m &&
                        m.Expression is IdentifierNameSyntax { Identifier.Text: "Events" } or MemberAccessExpressionSyntax { Name.Identifier.Text: "Events" })
            .Select(i => (i.Ancestors().OfType<BaseTypeDeclarationSyntax>().Last().Identifier.Text,
                i.GetLocation().GetLineSpan().StartLinePosition.Line + 1, Clears(i)));

    // Whether no mod is on the thread at a site, by its own method: the site is in a lambda handed to a helper that runs it as
    // Kiln, or the last thing before it that changed the thread's mod took it off (WithoutModFlow does not: it is the flow only).
    private static bool Clears(InvocationExpressionSyntax site)
    {
        if (site.Ancestors().OfType<InvocationExpressionSyntax>().Any(AsKiln)) return true;
        if (site.Ancestors().FirstOrDefault(a => a is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax) is not { } method) return false;
        var cleared = false;
        foreach (var node in method.DescendantNodes().Where(n => n.SpanStart < site.SpanStart).OrderBy(n => n.SpanStart))
            if (node is AssignmentExpressionSyntax set && NameOf(set.Left) == "CurrentMod") cleared = IsNull(set.Right);
            else if (node is InvocationExpressionSyntax call)
                cleared = NameOf(call.Expression) switch
                {
                    "SwitchTo" => IsNull(call.ArgumentList.Arguments[0].Expression),
                    "AsKiln" when call.ArgumentList.Arguments.Count == 0 => true,  // a scope
                    "Restore" => false,
                    _ => cleared,
                };
        return cleared;
    }

    private static bool AsKiln(InvocationExpressionSyntax helper) => NameOf(helper.Expression) switch
    {
        "RunAs" or "As" => helper.ArgumentList.Arguments is [var mod, ..] && IsNull(mod.Expression),
        "Neutral" or "AsKiln" => true,
        _ => false,
    };

    private static bool IsNull(ExpressionSyntax value) => value.IsKind(SyntaxKind.NullLiteralExpression);

    private static string NameOf(ExpressionSyntax e) => e switch
    {
        MemberAccessExpressionSyntax m => m.Name.Identifier.Text,
        SimpleNameSyntax n => n.Identifier.Text,
        _ => "",
    };

    // ---- the tests ----

    [Fact]
    public void Every_subscription_Kiln_makes_is_its_own_or_is_listed_with_its_owner()
    {
        var source = InSource().CountBy(p => p.Project).OrderBy(p => p.Key, StringComparer.Ordinal).ToList();
        Assert.True(source.Sum(p => p.Value) > 150, $"only {source.Sum(p => p.Value)} sites in the source: the scan reads the wrong folder");
        var sites = new List<Site>();
        var counted = new List<string>();
        foreach (var (name, expected) in source)
        {
            var path = Path.Combine(AppContext.BaseDirectory, name + ".dll");
            if (!File.Exists(path))
            {
                counted.Add($"{name} subscribes and is not in this project's output: reference it");
                continue;
            }
            var read = Read(Assembly.LoadFrom(path));
            sites.AddRange(read);
            var bus = read.Count(s => s.Event != nameof(ConfigChangedEvent));
            if (bus != expected) counted.Add($"{name}: {expected} sites in the source, {bus} read from the assembly");
        }
        var lines = sites.Select(s => $"{s.Caller}\t{s.Class}\t{s.Event}\t{s.Handler ?? "-"}\t{s.HandlerText}\t{s.Problem ?? "Kiln's own"}")
            .Order(StringComparer.Ordinal).ToList();
        try { File.WriteAllLines(Path.Combine(AppContext.BaseDirectory, "EventSubscriptionSites.tsv"), lines); }
        catch (IOException) { }
        output.WriteLine($"{sites.Count} sites (caller, class, event, handler's assembly, handler, group):");
        foreach (var line in lines) output.WriteLine(line);
        Assert.Empty(counted);
        var open = sites.Where(s => s.Problem is not null).ToList();
        Assert.True(open.All(s => Listed.ContainsKey(s.Key)),
            "a subscription that is not plainly Kiln's own: subscribe with the service's own method, or resolve the mod and add a row to Listed:\n" +
            string.Join("\n", open.Where(s => !Listed.ContainsKey(s.Key)).Select(s => $"{s.Key}: {s.Problem}")));
        var stale = Listed.Keys.Except(open.Select(s => s.Key)).ToList();
        Assert.True(stale.Count == 0, "rows of Listed that name no site any more: " + string.Join(", ", stale));
    }

    [Fact]
    public void No_mod_is_on_the_thread_where_a_service_subscribes()
    {
        var places = InSource();
        var left = places.Where(p => !p.Clears).ToList();
        output.WriteLine($"{places.Count} places: {places.Count - left.Count} take the mod off themselves, {left.Count} are listed by class:");
        foreach (var group in left.GroupBy(p => $"{p.Project} {p.Class}").OrderBy(g => g.Key, StringComparer.Ordinal))
            output.WriteLine($"{group.Key}\t{NoModThere.GetValueOrDefault(group.Key, "?")}\t{string.Join(", ", group.Select(p => p.Where))}");
        var open = left.Where(p => !NoModThere.ContainsKey($"{p.Project} {p.Class}")).ToList();
        Assert.True(open.Count == 0,
            "a service that starts inside a mod's call subscribes as that mod, and its unload takes the handler away from everyone: set " +
            "ModContext.CurrentMod to null around the start, or say in NoModThere why no mod is there:\n" +
            string.Join("\n", open.Select(p => $"{p.Project} {p.Class}: {p.Where}")));
    }

    [Theory]
    [InlineData("ModContext.CurrentMod = null; Events.On<E>(H);", true)]
    [InlineData("var was = ModAttribution.Capture(); was.SwitchTo(null); try { Events.On<E>(H); } finally { was.Restore(); }", true)]
    [InlineData("RunAs(null, () => { Events.On<E>(H); });", true)]
    [InlineData("using var kiln = AsKiln(); Events.OnBeforeMods<E>(H);", true)]
    [InlineData("Events.On<E>(H);", false)]
    [InlineData("Events.On<E>(H); ModContext.CurrentMod = null;", false)]
    [InlineData("ModContext.CurrentMod = null; Work(); ModContext.CurrentMod = was; Events.On<E>(H);", false)]
    [InlineData("was.SwitchTo(mod); Events.On<E>(H);", false)]
    [InlineData("RunAs(mod, () => Events.On<E>(H));", false)]
    [InlineData("using var noModFlow = ModAttribution.WithoutModFlow(); Events.On<E>(H);", false)]
    public void The_source_says_whether_the_mod_is_off_the_thread(string body, bool clears)
    {
        var (name, _, found) = Assert.Single(InSource("class Outer { class Inner { void Start() { " + body + " } } }"));
        Assert.Equal(("Outer", clears), (name, found));
    }

    // The reader itself, on the shapes it must tell apart (this assembly is no service, so its rows say so first).
    private static class Shapes
    {
        internal static void Own(ServerStoppingEvent e) { }
        internal static void Method() => Events.On<ServerStoppingEvent>(Own);
        internal static void Lambda() => Events.On<ServerStoppingEvent>(static _ => { }, EventPriority.Low);
        internal static void Captures(string text) => Events.On<ServerStoppingEvent>(_ => GC.KeepAlive(text));
        internal static void Wraps(Action other) => Events.On<ServerStoppingEvent>(_ => other());
        internal static void Repeats(string text)
        {
            for (var i = 0; i < 2; i++) Events.On<ServerStoppingEvent>(_ => GC.KeepAlive(text));
        }
        internal static void PassedOn(Action<ServerStoppingEvent> handler) => Events.On(handler);
        internal static void Frameworks(List<KilnEvent> list) => Events.On<KilnEvent>(list.Add);
    }

    [Theory]
    [InlineData(nameof(Shapes.Method), "Own", null)]
    [InlineData(nameof(Shapes.Lambda), "Lambda", null)]
    [InlineData(nameof(Shapes.Captures), "Captures", null)]
    [InlineData(nameof(Shapes.Wraps), "Wraps", "Action other")]
    [InlineData(nameof(Shapes.Repeats), "Repeats", null)]
    [InlineData(nameof(Shapes.PassedOn), null, null)]
    [InlineData(nameof(Shapes.Frameworks), "Add", null)]
    public void The_reader_tells_the_shapes_apart(string shape, string? handler, string? held)
    {
        var method = typeof(Shapes).GetMethod(shape, All)!;
        var sites = new List<Site>();
        Read(method, method.GetMethodBody()!.GetILAsByteArray()!, sites);
        var site = Assert.Single(sites);
        Assert.Equal(nameof(EventSubscriptionSitesTests), site.Class);
        if (handler is null) Assert.Equal("?", site.HandlerText);
        else Assert.Contains(handler, site.HandlerText);
        Assert.Equal(shape == nameof(Shapes.Frameworks) ? "System.Private.CoreLib" : handler is null ? null : "Kiln.Contract.Tests", site.Handler);
        if (handler is null || shape == nameof(Shapes.Frameworks)) return;
        var closure = typeof(EventSubscriptionSitesTests).Assembly.GetTypes().Single(t => site.HandlerText.StartsWith(t.Name + ".", StringComparison.Ordinal) &&
            t.GetMethods(All).Any(m => site.HandlerText.EndsWith("." + m.Name, StringComparison.Ordinal)));
        Assert.Equal(held, Holds(closure, []));
    }
}
