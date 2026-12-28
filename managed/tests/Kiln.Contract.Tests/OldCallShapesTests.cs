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
                // Ui.OpenWheel keeps its inferred method group, the empty list and labels with an inferred callback
                // (a wheel whose entries have entries of their own is Ui.OpenWheelTree).
                var openWheel = Ui.OpenWheel;
                UiWheel? noWheel = Ui.OpenWheel([]);
                UiWheel? noWheelEither = Ui.OpenWheel([], pick => { int index = pick; }, null);
                UiWheel? wheel = Ui.OpenWheel(["Wolf", "Fox"], pick => { int index = pick; }, new UiWheelOptions { Title = "Pets" });
                _ = (openWheel, noWheel, noWheelEither, wheel);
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
    public void Ui_OpenWheel_stays_one_method_and_OpenWheelTree_takes_entries_written_in_place()
    {
        var errors = Errors("""
            using System;
            using System.Collections.Generic;
            using Kiln;

            static class WheelCallShapes
            {
                static void Shapes()
                {
                    var labels = Ui.OpenWheel;
                    var tree = Ui.OpenWheelTree;
                    UiWheel? a = labels(["Wolf"], null, null);
                    UiWheel? b = tree([new() { Label = "Wolf" }], null, null);
                    UiWheel? c = Ui.OpenWheelTree([new() { Label = "Pets", Children = [new() { Label = "Wolf" }] }], pick => { IReadOnlyList<int> path = pick.Path; });
                    UiWheel? d = Ui.OpenWheelTree([]);
                    _ = (a, b, c, d);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
        foreach (var name in new[] { nameof(Ui.OpenWheel), nameof(Ui.OpenWheelTree) })
            Assert.Single(typeof(Ui).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly), m => m.Name == name);
    }

    [Fact]
    public void StationMenus_keeps_its_shipped_method_groups_and_adds_DefineForNpc_and_LayersForNpc()
    {
        foreach (var name in new[] { nameof(StationMenus.Define), nameof(StationMenus.Layers), nameof(StationMenus.Find), nameof(StationMenus.DefineForNpc), nameof(StationMenus.LayersForNpc) })
            Assert.Single(typeof(StationMenus).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly), m => m.Name == name);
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
            // an experimental member's line starts with its diagnostic id ([KILNX001]static Kiln.Time.ResetWeather()):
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

    /// <summary>The released extension methods of every adopted service (<c>static C.M(this T x, ...)</c> in its
    /// PublicAPI.Shipped.txt), by the full name of the type they extend and their name: the part of <c>T.M</c>'s group
    /// that lives in another class.</summary>
    private static readonly Lazy<Dictionary<(string Type, string Method), int>> ShippedExtensions = new(() =>
    {
        var found = new Dictionary<(string, string), int>();
        foreach (var assembly in Adopted.Assemblies)
        {
            var file = Path.Combine(AppContext.BaseDirectory, "shipped", assembly.GetName().Name!, "PublicAPI.Shipped.txt");
            if (!File.Exists(file)) continue;
            foreach (var raw in File.ReadLines(file))
            {
                var line = raw.Trim();
                if (line.StartsWith("[KILNX", StringComparison.Ordinal) && line.IndexOf(']') is var close and > 0) line = line[(close + 1)..];
                if (!line.StartsWith("static ", StringComparison.Ordinal) || line.IndexOf("(this ", StringComparison.Ordinal) is not (var at and > 0))
                    continue;
                var head = line["static ".Length..at];
                if (head.IndexOf('<') is var lt and > 0) head = head[..lt];
                var method = head[(head.LastIndexOf('.') + 1)..];
                var receiver = line[(at + "(this ".Length)..];
                var end = receiver.IndexOfAny(['!', '?', ' ', '<', ',', ')']);
                if (end > 0) receiver = receiver[..end];
                if (receiver.StartsWith("Kiln.", StringComparison.Ordinal))
                    found[(receiver, method)] = found.GetValueOrDefault((receiver, method)) + 1;
            }
        }
        return found;
    });

    /// <summary>The public extension methods of every adopted assembly (a C# 14 <c>extension(T x)</c> block's method is one
    /// too, emitted as a static method with this attribute), by the type they extend and their name: <c>x.M(...)</c> finds
    /// them beside <c>T</c>'s own <c>M</c>, so a mod reads them as one method group.</summary>
    private static readonly Lazy<Dictionary<(Type, string), int>> Extensions = new(() =>
    {
        var found = new Dictionary<(Type, string), int>();
        foreach (var assembly in Adopted.Assemblies)
            foreach (var type in assembly.GetExportedTypes().Where(t => t is { IsAbstract: true, IsSealed: true, IsNested: false }))
                foreach (var m in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly))
                    if (!m.IsSpecialName && m.IsDefined(typeof(System.Runtime.CompilerServices.ExtensionAttribute), false) &&
                        m.GetParameters() is [var receiver, ..] && !receiver.ParameterType.IsGenericParameter)
                        found[(receiver.ParameterType, m.Name)] = found.GetValueOrDefault((receiver.ParameterType, m.Name)) + 1;
        return found;
    });

    [Fact]
    public void An_extension_method_counts_in_the_group_of_the_type_it_extends()
    {
        // GameInputPlayer.SelectAmmo(int) shipped in 0.2.0-dev.33.22 (Kiln.Client). Kiln.Ui's pick by item (0.2.0-dev.33.23)
        // is an extension of GameInputPlayer from another assembly: named SelectAmmo it was that group's second overload at
        // every call site (play.SelectAmmo(default) meant place 0), so it has a name of its own. The scan sees it.
        Assert.Equal(1, Extensions.Value.GetValueOrDefault((typeof(GameInputPlayer), "SelectAmmoItem")));
        Assert.Equal(0, Extensions.Value.GetValueOrDefault((typeof(GameInputPlayer), "SelectAmmo")));
        var errors = Errors("""
            using System;
            using System.Threading.Tasks;
            using Kiln;

            static class SelectAmmoCallShapes
            {
                static void Shapes(GameInputPlayer play)
                {
                    // 0.2.0-dev.33.22's call shapes keep their meaning with Kiln.Ui referenced
                    Task<GameInputResult> first = play.SelectAmmo(default);
                    var pick = play.SelectAmmo;
                    Func<int, Task<GameInputResult>> typed = play.SelectAmmo;
                    // the pick by item has its own group, with its own natural delegate type
                    Task<GameInputResult> byItem = play.SelectAmmoItem(default);
                    var pickItem = play.SelectAmmoItem;
                    Func<ItemId, Task<GameInputResult>> typedItem = play.SelectAmmoItem;
                    _ = (first, pick, typed, byItem, pickItem, typedItem);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void ComboHandover_methods_have_unambiguous_call_shapes()
    {
        var errors = Errors("""
            using System;
            using Kiln;

            static class ComboHandoverCallShapes
            {
                static void Shapes(EntityId player, WeaponCategory category, ItemId item)
                {
                    ComboHandover.SetDefault(0.8);
                    ComboHandover.SetDefault(0.8, ComboHandoverTrigger.Primary);
                    ComboHandover.ClearDefault();
                    double def = ComboHandover.GetDefault();
                    ComboHandover.Set(player, 0.7);
                    ComboHandover.Clear(player);
                    double p = ComboHandover.Get(player);
                    ComboHandover.SetCategoryDefault(category, 0.9);
                    ComboHandover.ClearCategoryDefault(category);
                    double cd = ComboHandover.GetCategoryDefault(category);
                    ComboHandover.SetCategory(player, category, 0.75);
                    ComboHandover.ClearCategory(player, category);
                    double c = ComboHandover.GetCategory(player, category);
                    ComboHandover.SetItem(item, 0.85);
                    ComboHandover.ClearItem(item);
                    double it = ComboHandover.GetItem(item);
                    double eff = ComboHandover.GetEffective(player, category);
                    double effItem = ComboHandover.GetEffectiveForItem(player, item);
                    bool avail = ComboHandover.Available;
                    ComboHandoverStatus st = ComboHandover.Status;
                    Action<EntityId, double, ComboHandoverTrigger> setDel = ComboHandover.Set;
                    Func<EntityId, ComboHandoverTrigger, double> getDel = ComboHandover.Get;
                    ComboHandover.Changed += e => { EntityId who = e.Player; ComboHandoverTrigger t = e.Trigger; double f = e.Factor; _ = (who, t, f); };
                    _ = (def, p, cd, c, it, eff, effItem, avail, st, setDel, getDel);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));
    }

    [Fact]
    public void Player_HoldActions_keeps_its_legacy_method_group_and_adds_HoldActionsWith()
    {
        var errors = Errors("""
            using System;
            using Kiln;

            static class PlayerActionHoldCallShapes
            {
                static void Shapes(Player player)
                {
                    // Shipped HoldActions keeps its single overload and natural delegate type.
                    var legacyHold = player.HoldActions;
                    Func<PlayerActions, PlayerActionHold> typedLegacy = player.HoldActions;
                    PlayerActionHold h1 = legacyHold(PlayerActions.Movement | PlayerActions.Glider);
                    _ = typedLegacy(PlayerActions.Attack | PlayerActions.Cast | PlayerActions.Block | PlayerActions.UseItem);

                    // New HoldActionsWith has its own distinct method group and natural delegate type.
                    var holdWith = player.HoldActionsWith;
                    Func<PlayerActions, PlayerActionHoldOptions?, PlayerActionHold> typedWith = player.HoldActionsWith;
                    PlayerActionHold h2 = holdWith(PlayerActions.All, new PlayerActionHoldOptions { InProgress = PlayerActionHoldInProgress.Cut });
                    PlayerActionHold h3 = player.HoldActionsWith(PlayerActions.Attack);
                    PlayerActions held = h2.Actions;
                    PlayerActionHoldInProgress mode = h2.InProgress;
                    _ = (h1, h2, h3, typedWith, held, mode);
                }
            }
            """);
        Assert.True(errors.Count == 0, string.Join(Environment.NewLine, errors));

        var legacyOverloads = typeof(Player)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(Player.HoldActions))
            .ToArray();
        Assert.Single(legacyOverloads);

        var withOverloads = typeof(Player)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.Name == nameof(Player.HoldActionsWith))
            .ToArray();
        Assert.Single(withOverloads);
    }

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
            // the group as a call site sees it: the type's own methods and the extension methods of any adopted service
            var now = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .Count(m => m.Name == method && !m.IsSpecialName) + Extensions.Value.GetValueOrDefault((type, method));
            var released = shipped + ShippedExtensions.Value.GetValueOrDefault((typeName, method));
            if (now > released && !Accepted.ContainsKey($"{typeName}.{method}"))
                grown.Add($"{typeName}.{method}: {released} overload(s) released, {now} now");
        }
        Assert.True(grown.Count == 0, "give the new shape a name of its own: " + string.Join("; ", grown));
    }
}
