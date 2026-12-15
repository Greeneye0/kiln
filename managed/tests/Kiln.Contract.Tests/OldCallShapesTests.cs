// SPDX-License-Identifier: MIT
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Xunit;

namespace Kiln.Contract.Tests;

/// <summary>The API is additive in source too: code that compiled against dev.26 compiles now. A new overload in an old
/// method group can break that without the binary gate noticing (<c>var d = Spawn.Destroy;</c> loses its delegate type,
/// <c>Chat.Tell(default, "hi")</c> turns ambiguous), so an identity entry point gets a name of its own
/// (docs/kiln/modding/contract.md, "Additive in source").</summary>
public sealed class OldCallShapesTests
{
    /// <summary>Call shapes of dev.26 that a new overload would break. Add the shapes of a method group before giving
    /// it an overload.</summary>
    private const string Legacy = """
        using System;
        using System.Threading.Tasks;
        using Kiln;

        static class WrittenForDev26
        {
            static void Shapes(Player player, ChatPlayer chatter, ContentEntry entry, CreatureRef creature)
            {
                // NoClip keeps ordinary calls, inferred method groups and explicitly typed delegates.
                NoClipResult clip = NoClip.Set(default, true);
                var toggle = NoClip.Set;
                Func<EntityId, bool, NoClipResult> typedToggle = NoClip.Set;
                // Ui.CreateCharacterPreview keeps ordinary calls, inferred method groups and explicitly typed delegates.
                UiCharacterPreview localPreview = Ui.CreateCharacterPreview(256, 384);
                var createLocalPreview = Ui.CreateCharacterPreview;
                Func<int, int, UiCharacterPreview> typedLocalPreview = Ui.CreateCharacterPreview;
                // a one-overload group has a natural delegate type
                var destroy = Spawn.Destroy;
                Func<EntityId, bool> destroy2 = Spawn.Destroy;
                var tell = Chat.Tell;
                var broadcast = Chat.Broadcast;
                // default and null arguments that bound to exactly one overload
                Chat.Tell(default, "hello");
                Chat.Say(default, "hello");
                Spawn.Destroy(default);
                Permissions.Has(null!, "node");
                PermissionSubject.ForPlayer(null!);
                bool alive = Spawn.Exists(default);
                var inspect = Spawn.Inspect;
                Func<EntityId, EntityInfo?> typedInspect = Spawn.Inspect;
                EntityInfo? seen = Spawn.Inspect(default);
                var built = new EntityInfo(default, null, "Prop_Crate", default, 0f, false, 0UL, null, EntityId.None);
                var (ent, tmpl, tname, pos, yaw, tracked, serial, spawnTime, parent) = built;
                var copied = built with { TemplateName = "Prop_Barrel" };
                string name = built.DisplayName;
                DisplayNameSource source = built.DisplayNameSource;
                uint itemId = built.ItemId;
                Task<EntityId> spawned = Spawn.Entity("Enemy_Vukah_Melee", default);
                var reset = entry.Reset;
                var revert = Content.Revert;
                var level = creature.Level;
                creature.Level = level;
                var creatureReset = creature.Reset;
                _ = (inspect, typedInspect, seen, ent, tmpl, tname, pos, yaw, tracked, serial, spawnTime, parent, copied, name, source, itemId, alive, spawned, destroy, destroy2, tell, broadcast, clip, toggle, typedToggle, reset, revert, creatureReset);
            }
        }
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
        [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Where(p => p.Length > 0 && File.Exists(p)).Select(p => MetadataReference.CreateFromFile(p))]);

    private static IReadOnlyList<string> Errors(string source)
    {
        var compilation = CSharpCompilation.Create("OldCallShapes",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Latest))], References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        return [.. compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString())];
    }

    [Fact]
    public void Code_written_for_dev26_still_compiles()
    {
        var errors = Errors(Legacy);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void The_compile_check_sees_an_overload_break()
    {
        // the check itself: a group with two overloads has no natural delegate type, and default is ambiguous
        var errors = Errors("""
            static class Two { public static void M(int a) { } public static void M(string a) { } }
            static class Use { static void U() { var m = Two.M; Two.M(default); } }
            """);
        Assert.Contains(errors, e => e.Contains("CS8917", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.Contains("CS0121", StringComparison.Ordinal));
    }

    [Fact]
    public void Ui_character_preview_keeps_its_legacy_method_group_and_adds_CreateEntityPreview()
    {
        var errors = Errors("""
            using System;
            using Kiln;

            static class PreviewCallShapes
            {
                static (UiCharacterPreview, UiCharacterPreview) Shapes(EntityId subject)
                {
                    // Legacy local preview: ordinary call, inferred method group and typed delegate stay unambiguous.
                    var localFactory = Ui.CreateCharacterPreview;
                    Func<int, int, UiCharacterPreview> typedLocal = Ui.CreateCharacterPreview;
                    UiCharacterPreview local = localFactory(256, 384);
                    _ = typedLocal(256, 384);
                    string localCap = Ui.CharacterPreviewCapability;
                    string localLabel = local.DisplayName;
                    EntityId? localSubject = local.Subject;

                    // Additive entity preview: distinct method group with its own natural delegate type.
                    var entityFactory = Ui.CreateEntityPreview;
                    Func<EntityId, int, int, UiCharacterPreview> typedEntity = Ui.CreateEntityPreview;
                    UiCharacterPreview entity = entityFactory(subject, 256, 384);
                    _ = typedEntity(default, 256, 384);
                    string entityCap = Ui.CharacterPreviewEntityCapability;
                    string entityLabel = entity.DisplayName;
                    EntityId? entitySubject = entity.Subject;

                    _ = (localCap, localLabel, localSubject, entityCap, entityLabel, entitySubject);
                    return (local, entity);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));

        var legacyOverloads = typeof(Ui)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(Ui.CreateCharacterPreview))
            .ToArray();
        Assert.Single(legacyOverloads);
        Assert.Equal([typeof(int), typeof(int)], legacyOverloads[0].GetParameters().Select(p => p.ParameterType).ToArray());

        var entityOverloads = typeof(Ui)
            .GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(Ui.CreateEntityPreview))
            .ToArray();
        Assert.Single(entityOverloads);
        Assert.Equal([typeof(EntityId), typeof(int), typeof(int)], entityOverloads[0].GetParameters().Select(p => p.ParameterType).ToArray());
    }

    [Fact]
    public void Dropdown_and_ConfigEntry_keep_their_legacy_call_shapes_alongside_setting_previews()
    {
        var errors = Errors("""
            #pragma warning disable KILNX033
            using System;
            using System.Collections.Generic;
            using Kiln;

            static class SettingsPreviewCallShapes
            {
                static void Shapes(UiDraw ui, ref int selected, IReadOnlyList<string> choices)
                {
                    bool changed = ui.Dropdown("##border", ref selected, choices);
                    bool changed2 = ui.Dropdown("##border2", ref selected, choices, new UiWidgetOptions { Compact = true });
                    int? highlighted = ui.LastWidget.HighlightedChoice;
                    var entry = new ConfigEntry("border", "enum", null, "Solid", "Solid", "Solid", null, null, choices, false, false);
                    var (path, type, _, _, _, _, _, _, opts, _, _) = entry;
                    ConfigPreview? p = entry.Preview;
                    ConfigPreview? c = entry.PreviewFor("Solid");
                    _ = (changed, changed2, highlighted, path, type, opts, p, c);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));

        var dropdownOverloads = typeof(UiDraw)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(UiDraw.Dropdown))
            .ToArray();
        Assert.Single(dropdownOverloads);
    }

    /// <summary>The released method groups (PublicAPI.Shipped.txt) of the adopted services, with their overload count.</summary>
    private static Dictionary<(string Type, string Method), int> ShippedGroups(string assembly)
    {
        var groups = new Dictionary<(string, string), int>();
        var file = Path.Combine(AppContext.BaseDirectory, "shipped", assembly, "PublicAPI.Shipped.txt");
        if (!File.Exists(file)) return groups;
        foreach (var raw in File.ReadLines(file))
        {
            var line = raw.Trim();
            // an experimental member's line starts with its diagnostic id ([KILNX002]static Kiln.NativeTaming.PetStep(...)):
            // it is a shipped overload all the same
            if (line.StartsWith("[KILNX", StringComparison.Ordinal) && line.IndexOf(']') is var close and > 0) line = line[(close + 1)..];
            foreach (var prefix in (string[])["static ", "virtual ", "abstract ", "override ", "const ", "readonly "])
                if (line.StartsWith(prefix, StringComparison.Ordinal)) line = line[prefix.Length..];
            var paren = line.IndexOf('(');
            if (paren < 0 || line.StartsWith('#') || line.Contains("operator", StringComparison.Ordinal)) continue;
            var head = line[..paren];
            if (head.IndexOf('<') is var lt and > 0) head = head[..lt];  // Of<T>: one more overload of Of
            var dot = head.LastIndexOf('.');
            if (dot < 0) continue;
            var (type, method) = (head[..dot], head[(dot + 1)..]);
            if (type.EndsWith("." + method, StringComparison.Ordinal) || method is "Deconstruct" or "Equals" or "GetHashCode" or "ToString" or "<Clone>$" or "PrintMembers")
                continue;  // constructors and what records generate
            groups[(type, method)] = groups.GetValueOrDefault((type, method)) + 1;
        }
        return groups;
    }

    private static Type? Resolve(Assembly assembly, string name)
    {
        // PublicAPI files write nested types with dots: Kiln.Ui.Screens is Kiln.Ui+Screens
        for (var candidate = name; ;)
        {
            if (assembly.GetType(candidate) is { } t) return t;
            var dot = candidate.LastIndexOf('.');
            if (dot <= "Kiln".Length) return null;
            candidate = candidate[..dot] + "+" + candidate[(dot + 1)..];
        }
    }

    /// <summary>Groups that took a new overload which no dev.26 call can meet, and why.</summary>
    private static readonly Dictionary<string, string> Accepted = new(StringComparer.Ordinal)
    {
        // nine overloads in dev.26: `var d = Blocks.Define;` and `Blocks.Define(null)` were ambiguous already; the two
        // new ones take AffixBlock and AffixPoolBlock, types new in dev.27 (affix-blocks, the owner's decision)
        ["Kiln.Blocks.Define"] = "the two typed affix overloads of dev.27",
        // two overloads in dev.26 (GameDataClone, JsonObject): `var d = Content.Buffs.Define;` and `Define(null)` were
        // ambiguous already; the two of dev.29 take a second argument, DefinitionRegistrationOptions (chapter 17 I1: result-
        // bearing overloads with an options argument), so no one-argument call can meet them
        ["Kiln.GameDataRegistry.Define"] = "the two result-bearing overloads of dev.29 (chapter 17 I1)",
        // four overloads in dev.26 (float, Vector3, Color, int): `var s = p.Set;` was ambiguous already; the four of 0.2.0-dev.32.37 take bool,
        // Vector2, Vector4 and Quaternion, which none of the old argument types converts to (K12: the types of the game's VFX parameters)
        ["Kiln.VfxParams.Set"] = "the bool, Vector2, Vector4 and Quaternion overloads of 0.2.0-dev.32.37 (K12)",
    };

    [Theory]
    [MemberData(nameof(Adopted.Names), MemberType = typeof(Adopted))]
    public void A_method_group_released_in_dev26_gains_no_overload(string service)
    {
        var assembly = Adopted.Named(service);
        var grown = new List<string>();
        foreach (var ((typeName, method), shipped) in ShippedGroups(service))
        {
            var type = Resolve(assembly, typeName);
            if (type is null) continue;  // a type forwarded elsewhere (ItemId): its own assembly is checked
            var now = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Count(m => m.Name == method && !m.IsSpecialName);
            if (now > shipped && !Accepted.ContainsKey($"{typeName}.{method}"))
                grown.Add($"{typeName}.{method}: {shipped} overload(s) in dev.26, {now} now");
        }
        Assert.True(grown.Count == 0, "give the new shape a name of its own: " + string.Join("; ", grown));
    }
}
