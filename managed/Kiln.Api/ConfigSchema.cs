// SPDX-License-Identifier: MIT
// The schema of a typed mod config (reflection over its class), value conversion with validation, and the JSONC
// writer. Used by Config.cs.
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kiln;

internal enum ConfigValueKind
{
    Bool,
    Int,
    Float,
    String,
    Enum,
    Duration,
    List,
    Section,
}

/// <summary>One entry or section of a config class.</summary>
internal sealed class ConfigNode
{
    public required string Key { get; init; }
    public required string Path { get; init; }
    public required Type ClrType { get; init; }
    public required ConfigValueKind Kind { get; init; }
    public ConfigValueKind ElementKind { get; init; }
    public Type? ElementType { get; init; }
    public string? Comment { get; init; }
    /// <summary>What [Comment] said in earlier Kiln versions ([EarlierComment]).</summary>
    public string[] Earlier { get; init; } = [];
    /// <summary>Its default in earlier Kiln versions, with [Comment] as it was then ([EarlierDefault]).</summary>
    public (object? Value, string Comment)[] EarlierDefaults { get; init; } = [];
    public double? Min { get; init; }
    public double? Max { get; init; }
    /// <summary>The slider step of [Range(min, max, step)], only when it suits the entry (<see cref="ConfigSchema.SliderStep"/>).</summary>
    public double? Step { get; init; }
    /// <summary>[Range(..., SoftMin = true)]: <see cref="Min"/> ends the slider only, it does not bound values.</summary>
    public bool SoftMin { get; init; }
    /// <summary>[Range(..., SoftMax = true)]: <see cref="Max"/> ends the slider only, it does not bound values.</summary>
    public bool SoftMax { get; init; }
    /// <summary>The low bound values are checked against: <see cref="Min"/> unless it is soft.</summary>
    public double? HardMin => SoftMin ? null : Min;
    /// <summary>The high bound values are checked against: <see cref="Max"/> unless it is soft.</summary>
    public double? HardMax => SoftMax ? null : Max;
    public bool RequiresRestart { get; init; }
    public bool Synced { get; init; }
    /// <summary>The author's [Personal] hint on the entry, a section around it or the config class: null when none, "" when
    /// marked without a reason, else the reason. A hint for a server's admin only (locked settings).</summary>
    public string? Personal { get; init; }
    /// <summary>The innermost [Personal] around the entry has ServerReads: its value goes to the server a player joins.</summary>
    public bool ServerReads { get; init; }
    public string[] Options { get; init; } = [];
    /// <summary>[Range(..., Unit = "m")] of an int or float entry, when valid (<see cref="ConfigSchema.UnitOf"/>); else null.</summary>
    public string? Unit { get; init; }
    /// <summary>Per option of <see cref="Options"/>: its [Swatch] colour as "#RRGGBB" (null: none or not valid); empty when
    /// no option has one.</summary>
    public string?[] OptionColors { get; init; } = [];
    /// <summary>Per option of <see cref="Options"/>: its [ItemIcon] item text (null: none or not valid); empty when no option
    /// has one.</summary>
    public string?[] OptionItems { get; init; } = [];
    /// <summary>[ItemPicker] on an entry that can hold items: its categories (empty: every item); else null.</summary>
    public string[]? ItemCategories { get; init; }
    /// <summary>The entry (or its list) holds uint values: item ids as numbers.</summary>
    public bool ItemIds => (Kind == ConfigValueKind.List ? ElementType : ClrType) == typeof(uint);
#pragma warning disable KILNX033 // setting preview metadata (KILNX033)
    /// <summary>[PreviewImage] on this entry, when valid (<see cref="ConfigSchema.PreviewOf"/>); else null.</summary>
    public ConfigPreview? Preview { get; init; }
    /// <summary>Per option of <see cref="Options"/>: its [PreviewImage] metadata (null: none or not valid); empty when no
    /// option has one.</summary>
    public ConfigPreview?[] OptionPreviews { get; init; } = [];
#pragma warning restore KILNX033
    /// <summary>The member's C# name ([ShowWhen] names it).</summary>
    public string Member { get; init; } = "";
    /// <summary>[ShowWhen] on this entry or section, when valid (<see cref="ConfigSchema.ResolveConditions"/>); else null.</summary>
    public ConfigCondition? Condition { get; set; }
    /// <summary>The entry's conditions including its sections, in display order. Shared by successive reads.</summary>
    public IReadOnlyList<ConfigCondition> Conditions { get; set; } = [];
    /// <summary>A section that starts closed: [Collapsed] on it, its class or a section around it.</summary>
    public bool Collapsed { get; init; }
    public List<ConfigNode> Children { get; } = new();
    public required Func<object, object?> Get { get; init; }
    public required Action<object, object?> Set { get; init; }
    public object? Default { get; set; }

    public bool IsSection => Kind == ConfigValueKind.Section;

    public string TypeName => Kind switch
    {
        ConfigValueKind.List => $"list<{ConfigSchema.KindName(ElementKind)}>",
        _ => ConfigSchema.KindName(Kind),
    };

    public IEnumerable<ConfigNode> Values() =>
        IsSection ? Children.SelectMany(c => c.Values()) : [this];
}

internal static class ConfigSchema
{
    internal static readonly JsonSerializerOptions JsonText = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    internal static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static string KindName(ConfigValueKind k) => k switch
    {
        ConfigValueKind.Bool => "bool",
        ConfigValueKind.Int => "int",
        ConfigValueKind.Float => "float",
        ConfigValueKind.String => "string",
        ConfigValueKind.Enum => "enum",
        ConfigValueKind.Duration => "duration",
        ConfigValueKind.List => "list",
        _ => "section",
    };

    /// <summary>The schema of <paramref name="type"/>: its public read-write properties and fields.</summary>
    public static List<ConfigNode> Build(Type type, object defaults, string prefix = "", bool synced = false, int depth = 0) =>
        Build(type, defaults, null, prefix, synced, depth);

    /// <summary><see cref="Build(Type, object, string, bool, int)"/>, with what is wrong with the entries' display tags
    /// ([Swatch], [ItemIcon], [ItemPicker], a [Range] unit) added to <paramref name="tagWarnings"/> (the tags are dropped, never thrown).</summary>
    public static List<ConfigNode> Build(Type type, object defaults, List<string>? tagWarnings, string prefix = "", bool synced = false, int depth = 0,
        string? personal = null, bool serverReads = false, bool collapsed = false)
    {
        if (depth > 8) throw new ArgumentException($"config sections nested deeper than 8 levels at '{prefix}'");
        if (depth == 0 && type.GetCustomAttribute<PersonalAttribute>() is { } whole)
        {
            personal ??= whole.Why;
            serverReads |= whole.ServerReads;
        }
        var nodes = new List<ConfigNode>();
        var members = type.GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(p => p.CanRead && p.GetSetMethod() is not null && p.GetIndexParameters().Length == 0)
            .OrderBy(p => p.MetadataToken).Cast<MemberInfo>()
            .Concat(type.GetFields(BindingFlags.Instance | BindingFlags.Public)
                .Where(f => !f.IsInitOnly && !f.IsLiteral).OrderBy(f => f.MetadataToken));
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(ConfigNode Node, ShowWhenAttribute Tag)>? conditions = null;
        foreach (var m in members)
        {
            if (m.GetCustomAttribute<ConfigIgnoreAttribute>() is not null) continue;
            if (m.GetCustomAttributes().Any(a => a.GetType().Name == "JsonIgnoreAttribute")) continue;
            var memberType = m is PropertyInfo pi ? pi.PropertyType : ((FieldInfo)m).FieldType;
            var key = m.GetCustomAttribute<ConfigKeyAttribute>()?.Key ?? CamelCase(m.Name);
            if (!keys.Add(key)) throw new ArgumentException($"config key '{key}' appears twice in {type.Name}");
            var path = prefix.Length == 0 ? key : prefix + "." + key;
            Func<object, object?> get = m is PropertyInfo p1 ? o => p1.GetValue(o) : o => ((FieldInfo)m).GetValue(o);
            Action<object, object?> set = m is PropertyInfo p2 ? (o, v) => p2.SetValue(o, v) : (o, v) => ((FieldInfo)m).SetValue(o, v);
            var kind = KindOf(memberType, out var elementType, out var elementKind);
            var comment = m.GetCustomAttribute<CommentAttribute>()?.Text;
            var earlier = m.GetCustomAttributes<EarlierCommentAttribute>().Select(a => a.Text).ToArray();
            var isSynced = synced || m.GetCustomAttribute<SyncedAttribute>() is not null;
            var mark = m.GetCustomAttribute<PersonalAttribute>();
            var isPersonal = mark?.Why ?? personal;
            var isRead = mark?.ServerReads ?? serverReads;
            if (kind == ConfigValueKind.Section)
            {
                _ = ItemCategoriesOf(m, memberType, false, path, tagWarnings);
                comment ??= memberType.GetCustomAttribute<CommentAttribute>()?.Text;
                isSynced |= memberType.GetCustomAttribute<SyncedAttribute>() is not null;
                mark ??= memberType.GetCustomAttribute<PersonalAttribute>();
                isPersonal = mark?.Why ?? personal;
                isRead = mark?.ServerReads ?? serverReads;
                var section = get(defaults);
                if (section is null)
                {
                    section = Activator.CreateInstance(memberType)!;
                    set(defaults, section);
                }
                var isCollapsed = collapsed || m.IsDefined(typeof(CollapsedAttribute)) || memberType.IsDefined(typeof(CollapsedAttribute));
                var node = new ConfigNode
                {
                    Key = key, Path = path, ClrType = memberType, Kind = kind, Comment = comment, Earlier = earlier, Synced = isSynced,
                    Personal = isPersonal, ServerReads = isRead, Get = get, Set = set, Member = m.Name, Collapsed = isCollapsed,
                };
                node.Children.AddRange(Build(memberType, section, tagWarnings, path, isSynced, depth + 1, isPersonal, isRead, isCollapsed));
                if (ShowWhenOf(m, path, tagWarnings) is { } sectionTag) (conditions ??= []).Add((node, sectionTag));
                nodes.Add(node);
                continue;
            }
            if (m.IsDefined(typeof(CollapsedAttribute)))
                tagWarnings?.Add($"entry '{path}': [Collapsed] only applies to a section; it is ignored");
            var (min, max) = RangeOf(m.GetCustomAttributes());
            if ((min is not null || max is not null) && kind is not (ConfigValueKind.Int or ConfigValueKind.Float or ConfigValueKind.Duration) &&
                !(kind == ConfigValueKind.List && elementKind is ConfigValueKind.Int or ConfigValueKind.Float))
                throw new ArgumentException($"[Range] on '{path}' needs a number or duration");
            var (softMin, softMax) = SoftOf(m.GetCustomAttributes());
            var enumType = kind == ConfigValueKind.Enum ? memberType
                : kind == ConfigValueKind.List && elementKind == ConfigValueKind.Enum ? elementType! : null;
            var options = enumType is null ? [] : Enum.GetNames(enumType);
            var (colors, items) = enumType is null ? ([], []) : OptionTags(enumType, options, path, tagWarnings);
#pragma warning disable KILNX033 // setting preview metadata (KILNX033)
            var preview = PreviewOf(m, path, tagWarnings);
            var optionPreviews = enumType is null ? [] : OptionPreviews(enumType, options, path, tagWarnings);
#pragma warning restore KILNX033
            var value = new ConfigNode
            {
                Key = key, Path = path, ClrType = memberType, Kind = kind, ElementKind = elementKind, ElementType = elementType,
                Comment = comment, Earlier = earlier,
                EarlierDefaults = [.. m.GetCustomAttributes<EarlierDefaultAttribute>().Select(a => ((object?)a.Value, a.Comment))],
                Min = min, Max = max, Options = options, Synced = isSynced, Personal = isPersonal, ServerReads = isRead,
                OptionColors = colors, OptionItems = items,
                ItemCategories = ItemCategoriesOf(m, kind == ConfigValueKind.List ? elementType! : memberType, min is not null || max is not null, path, tagWarnings),
#pragma warning disable KILNX033
                Preview = preview, OptionPreviews = optionPreviews,
#pragma warning restore KILNX033
                Unit = kind is ConfigValueKind.Int or ConfigValueKind.Float ? UnitOf(m.GetCustomAttributes(), path, tagWarnings) : null,
                Step = SliderStep(KindName(kind), min, max, StepOf(m.GetCustomAttributes())),
                SoftMin = softMin && min is not null, SoftMax = softMax && max is not null,
                RequiresRestart = m.GetCustomAttribute<RequiresRestartAttribute>() is not null,
                Get = get, Set = set, Member = m.Name,
            };
            value.Default = Copy(value, get(defaults));
            if (ShowWhenOf(m, path, tagWarnings) is { } tag) (conditions ??= []).Add((value, tag));
            nodes.Add(value);
        }
        if (conditions is not null) ResolveConditions(type, nodes, conditions, tagWarnings);
        return nodes;
    }

    private static ShowWhenAttribute? ShowWhenOf(MemberInfo member, string path, List<string>? warnings)
    {
        try
        {
            return member.GetCustomAttribute<ShowWhenAttribute>();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            warnings?.Add($"entry '{path}': [ShowWhen] could not be read ({e.GetType().Name}: {Short(e.Message)}); it is ignored");
            return null;
        }
    }

    /// <summary>The [ShowWhen] tags of one class's entries and sections as conditions: the named member's path and the values as
    /// that entry holds them. One that is wrong is left out (its entry shows as without it) with one warning, never thrown.</summary>
    private static void ResolveConditions(Type type, List<ConfigNode> nodes, List<(ConfigNode Node, ShowWhenAttribute Tag)> tags, List<string>? warnings)
    {
        foreach (var (node, tag) in tags)
        {
            void Wrong(string why) => warnings?.Add($"entry '{node.Path}': [ShowWhen(\"{Short(tag.Setting ?? "")}\")] {why}; it is ignored");
            var other = nodes.Find(n => n.Member == tag.Setting);
            if (other is null)
            {
                Wrong($"names no setting of {type.Name} (use nameof)");
                continue;
            }
            if (ReferenceEquals(other, node))
            {
                Wrong("names the setting itself");
                continue;
            }
            if (other.Kind is ConfigValueKind.Section or ConfigValueKind.List)
            {
                Wrong($"names a {KindName(other.Kind)}, and it needs a bool, an enum, a number or a text");
                continue;
            }
            if (tag.MissingValues)
            {
                Wrong("has a null value");
                continue;
            }
            IReadOnlyList<object> given = tag.Values.Count > 0 ? tag.Values : [true];
            var values = new List<object>(given.Count);
            foreach (var input in given)
            {
                if (ConditionValue(other, input, out var v))
                {
                    values.Add(v!);
                    continue;
                }
                var text = input is null ? "null" : Short(Convert.ToString(input, CultureInfo.InvariantCulture) ?? "");
                Wrong($"needs the value {text}, which '{other.Path}' ({KindName(other.Kind)}) cannot have");
                break;
            }
            if (values.Count == given.Count) node.Condition = new ConfigCondition(other.Path, values.AsReadOnly(), tag.Greyed);
        }
        // a circle: every condition in it goes. An entry has one condition and it names an entry of the same class, so walking on
        // from an entry either ends or comes back to one already seen.
        foreach (var (start, _) in tags)
        {
            var walk = new List<ConfigNode>();
            var at = start;
            while (at is { Condition: { } c } && !walk.Contains(at))
            {
                walk.Add(at);
                at = nodes.Find(n => n.Path == c.Path);
            }
            if (at is not { Condition: not null }) continue;
            var circle = walk[walk.IndexOf(at)..];
            foreach (var n in circle) n.Condition = null;
            warnings?.Add($"entries {string.Join(", ", circle.Select(n => $"'{n.Path}'"))}: their [ShowWhen]s need each other in a circle; they are ignored");
        }
    }

    // a [ShowWhen] value as the entry holds it: of the entry's own kind only (the text "true" is not a bool)
    private static bool ConditionValue(ConfigNode other, object? given, out object? value)
    {
        value = null;
        var fits = other.Kind switch
        {
            ConfigValueKind.Bool => given is bool,
            // Only named choices can make a round trip through the file, including for [Flags].
            ConfigValueKind.Enum => given is string || given?.GetType() == other.ClrType && Enum.IsDefined(other.ClrType, given),
            ConfigValueKind.Int => given is sbyte or byte or short or ushort or int or uint or long or ulong,
            ConfigValueKind.Float => given is sbyte or byte or short or ushort or int or uint or long or ulong or float or double,
            _ => given is string,  // a text, a duration
        };
        if (!fits) return false;
        try
        {
            return FromObject(other, given, out value, out _) && value is not null;
        }
        catch (Exception e) when (e is ArgumentException or OverflowException or FormatException)
        {
            return false;
        }
    }

    /// <summary>Whether a condition's value <paramref name="need"/> (of its entry's type) is <paramref name="value"/>, which is
    /// of that type too or as a form holds it (<see cref="ConfigCondition.Holds"/>).</summary>
    internal static bool SameValue(object need, object? value)
    {
        if (value is null) return false;
        if (Equals(need, value)) return true;
        switch (need)
        {
            case bool or string:
                return false;
            case Enum e:
                // Enum.TryParse also accepts numbers and comma-separated combinations, even on non-flags enums.
                // The editor and ParseText accept one option name, including an alias with the same value.
                if (value is not string name) return false;
                var choice = name.AsSpan().Trim();
                return !choice.IsEmpty && choice[0] is not ('+' or '-') && !char.IsAsciiDigit(choice[0]) && !choice.Contains(',')
                    && Enum.TryParse(e.GetType(), choice, ignoreCase: true, out var option) && Equals(option, need);
            case TimeSpan t:
                return value is string text && Durations.TryParse(text, out var duration) && duration == t;
        }
        if (value is not (sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal or string)) return false;
        // Compare at the precision of the declared type. A relative tolerance can make adjacent integers equal.
        if (need is float f)
            return value is string fs ? float.TryParse(fs, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) && parsed == f
                : Convert.ToSingle(value, CultureInfo.InvariantCulture) == f;
        if (need is double d)
            return value is string ds ? double.TryParse(ds, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number == d
                : Convert.ToDouble(value, CultureInfo.InvariantCulture) == d;
        try
        {
            var v = value is string s ? decimal.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture) : Convert.ToDecimal(value, CultureInfo.InvariantCulture);
            return v == Convert.ToDecimal(need, CultureInfo.InvariantCulture);
        }
        catch (Exception x) when (x is FormatException or OverflowException or InvalidCastException)
        {
            return false;
        }
    }

    /// <summary>[Range] from Kiln, or any attribute named RangeAttribute with Minimum/Maximum (DataAnnotations).</summary>
    internal static (double? Min, double? Max) RangeOf(IEnumerable<Attribute> attributes)
    {
        foreach (var a in attributes)
        {
            if (a is RangeAttribute r) return (r.Min, r.Max);
            if (a.GetType().Name != "RangeAttribute") continue;
            var t = a.GetType();
            var min = t.GetProperty("Minimum")?.GetValue(a);
            var max = t.GetProperty("Maximum")?.GetValue(a);
            if (min is IConvertible cmin && max is IConvertible cmax)
                return (cmin.ToDouble(CultureInfo.InvariantCulture), cmax.ToDouble(CultureInfo.InvariantCulture));
        }
        return (null, null);
    }

    /// <summary>The step given to Kiln's [Range(min, max, step)]; null for any other range attribute.</summary>
    internal static double? StepOf(IEnumerable<Attribute> attributes)
    {
        foreach (var a in attributes)
            if (a is RangeAttribute r) return r.Step;
        return null;
    }

    /// <summary>The soft sides of Kiln's [Range(..., SoftMin = true, SoftMax = true)]; none for any other range
    /// attribute (DataAnnotations' bounds are always enforced).</summary>
    internal static (bool SoftMin, bool SoftMax) SoftOf(IEnumerable<Attribute> attributes)
    {
        foreach (var a in attributes)
            if (a is RangeAttribute r) return (r.SoftMin, r.SoftMax);
        return (false, false);
    }

#pragma warning disable KILNX033 // the display tags of mod API 0.2.35, read here
    /// <summary>The longest <see cref="RangeAttribute.Unit"/> kept.</summary>
    internal const int UnitMaxLength = 12;

    /// <summary>The unit of Kiln's [Range(..., Unit = "m")], trimmed; null when there is none, or it is blank, longer than
    /// <see cref="UnitMaxLength"/> or has a control character (then a warning).</summary>
    internal static string? UnitOf(IEnumerable<Attribute> attributes, string path, List<string>? warnings)
    {
        foreach (var a in attributes)
        {
            if (a is not RangeAttribute { Unit: { } raw }) continue;
            var unit = raw.Trim();
            if (unit.Length == 0) return null;
            if (unit.Length <= UnitMaxLength && !unit.Any(char.IsControl)) return unit;
            warnings?.Add($"entry '{path}': the unit \"{Short(raw)}\" of its [Range] is not shown (at most {UnitMaxLength} characters, no control characters)");
            return null;
        }
        return null;
    }

    /// <summary>A [Swatch] colour as "#RRGGBB" (upper case), or null when it is not one.</summary>
    internal static string? SwatchColor(string? text)
    {
        var s = text?.Trim();
        if (s is not { Length: 7 } || s[0] != '#') return null;
        for (var i = 1; i < 7; i++)
            if (!char.IsAsciiHexDigit(s[i])) return null;
        return s.ToUpperInvariant();
    }

    /// <summary>A [ItemIcon] item text, trimmed, or null when it cannot name an item (blank, over 128 characters, a control
    /// character).</summary>
    internal static string? ItemText(string? text)
    {
        var s = text?.Trim();
        return s is { Length: > 0 and <= 128 } && !s.Any(char.IsControl) ? s : null;
    }

    /// <summary>The [Swatch] and [ItemIcon] tags of an enum's options, in <paramref name="options"/>' order: each array is
    /// empty when no option has that tag, else one per option (null for an option without it or with a bad one, which is
    /// added to <paramref name="warnings"/>).</summary>
    internal static (string?[] Colors, string?[] Items) OptionTags(Type enumType, string[] options, string path, List<string>? warnings)
    {
        string?[]? colors = null, items = null;
        List<string>? noColor = null, noItem = null;
        for (var i = 0; i < options.Length; i++)
        {
            var field = enumType.GetField(options[i], BindingFlags.Public | BindingFlags.Static);
            SwatchAttribute? swatchTag;
            ItemIconAttribute? iconTag;
            try
            {
                swatchTag = field?.GetCustomAttribute<SwatchAttribute>();
                iconTag = field?.GetCustomAttribute<ItemIconAttribute>();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                // Kiln before 0.2.35 never read an enum option's attributes: one this Kiln cannot read (a tag with a property
                // of a later Kiln, an attribute whose assembly is not there) leaves the option untagged, never fails the load
                warnings?.Add($"entry '{path}', option {options[i]}: its tags could not be read ({e.GetType().Name}: {Short(e.Message)}); " +
                              "the setting shows a list");
                continue;
            }
            if (swatchTag is null) (noColor ??= []).Add(options[i]);
            if (iconTag is null) (noItem ??= []).Add(options[i]);
            if (swatchTag is { } swatch)
            {
                colors ??= new string?[options.Length];
                colors[i] = SwatchColor(swatch.Color);
                if (colors[i] is null)
                    warnings?.Add($"entry '{path}', option {options[i]}: [Swatch(\"{Short(swatch.Color ?? "")}\")] is not a colour like \"#F5C558\"; the setting shows a list instead of swatches");
            }
            if (iconTag is { } icon)
            {
                items ??= new string?[options.Length];
                items[i] = ItemText(icon.Item);
                if (items[i] is null)
                    warnings?.Add($"entry '{path}', option {options[i]}: [ItemIcon] names no item (blank or not a name); the setting shows a list instead of item slots");
            }
        }
        // a partly tagged enum is a list: say which options lack the tag
        if (colors is not null && noColor is { Count: > 0 })
            warnings?.Add($"entry '{path}': option{(noColor.Count > 1 ? "s" : "")} {string.Join(", ", noColor)} {(noColor.Count > 1 ? "have" : "has")} no [Swatch]; the setting shows a list instead of swatches");
        if (items is not null && noItem is { Count: > 0 })
            warnings?.Add($"entry '{path}': option{(noItem.Count > 1 ? "s" : "")} {string.Join(", ", noItem)} {(noItem.Count > 1 ? "have" : "has")} no [ItemIcon]; the setting shows a list instead of item slots");
        return (colors ?? [], items ?? []);
    }

    /// <summary>The categories of an entry's [ItemPicker] (trimmed, blank ones left out; empty: every item), or null when it has
    /// none, or one that does not suit it (<paramref name="holds"/>, the entry's or its list's type, is neither string nor uint,
    /// or it has a [Range]) or cannot be read; both add to <paramref name="warnings"/>, never thrown.</summary>
    internal static string[]? ItemCategoriesOf(MemberInfo member, Type holds, bool ranged, string path, List<string>? warnings)
    {
        ItemPickerAttribute? tag;
        try
        {
            tag = member.GetCustomAttribute<ItemPickerAttribute>();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            warnings?.Add($"entry '{path}': [ItemPicker] could not be read ({e.GetType().Name}: {Short(e.Message)}); it is ignored");
            return null;
        }
        if (tag is null) return null;
        if (holds == typeof(string) || holds == typeof(uint) && !ranged)
            return [.. tag.Categories.Select(c => c?.Trim() ?? "").Where(c => c.Length > 0)];
        warnings?.Add($"entry '{path}': [ItemPicker] needs a string or uint entry without a [Range], or a list of them; it is ignored");
        return null;
    }

    /// <summary>The longest <see cref="PreviewImageAttribute.Path"/> kept.</summary>
    internal const int PreviewMaxPathLength = 260;

    /// <summary>The largest sprite-sheet frame width or height accepted (matching the overlay's 4096 px texture cap).</summary>
    internal const int PreviewMaxDimension = 4096;

    /// <summary>A normalized mod-relative <c>.png</c> path for <see cref="PreviewImageAttribute"/>, or null when blank,
    /// too long, rooted, containing traversal/control/non-portable characters, or not ending in <c>.png</c>.</summary>
    internal static string? PreviewPath(string? text)
    {
        if (text is null) return null;
        var s = text.Trim();
        if (s.Length is 0 or > PreviewMaxPathLength || s.Any(char.IsControl)) return null;
        s = s.Replace('\\', '/');
        if (!s.EndsWith(".png", StringComparison.OrdinalIgnoreCase)) return null;
        var slash = s.LastIndexOf('/');
        if (s.Length - (slash + 1) <= 4) return null;
        return s.Split('/').All(ModFiles.PortablePart) ? s : null;
    }

    internal static ConfigPreview? PreviewFrom(PreviewImageAttribute tag, string label, List<string>? warnings)
    {
        var path = PreviewPath(tag.Path);
        if (path is null)
        {
            warnings?.Add($"{label}: [PreviewImage(\"{Short(tag.Path ?? "")}\")] must be a mod-relative .png path without traversal; preview ignored");
            return null;
        }
        if (!tag.HasSheet) return new ConfigPreview(path);
        if (tag.FrameWidth is <= 0 or > PreviewMaxDimension ||
            tag.FrameHeight is <= 0 or > PreviewMaxDimension ||
            tag.FrameCount <= 0 ||
            !double.IsFinite(tag.FramesPerSecond) || tag.FramesPerSecond <= 0)
        {
            warnings?.Add($"{label}: [PreviewImage(\"{Short(path)}\")] has invalid sprite-sheet settings (frame size 1..{PreviewMaxDimension}, frame count > 0, fps > 0); preview ignored");
            return null;
        }
        return new ConfigPreview(path)
        {
            FrameWidth = tag.FrameWidth,
            FrameHeight = tag.FrameHeight,
            FrameCount = tag.FrameCount,
            FramesPerSecond = tag.FramesPerSecond,
        };
    }

    internal static ConfigPreview? PreviewOf(MemberInfo member, string path, List<string>? warnings)
    {
        PreviewImageAttribute? tag;
        try
        {
            tag = member.GetCustomAttribute<PreviewImageAttribute>();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            warnings?.Add($"entry '{path}': [PreviewImage] could not be read ({e.GetType().Name}: {Short(e.Message)}); preview ignored");
            return null;
        }
        return tag is null ? null : PreviewFrom(tag, $"entry '{path}'", warnings);
    }

    /// <summary>The [PreviewImage] tags of an enum's options, in <paramref name="options"/>' order: empty when no option
    /// declares one, else one per option (null for an option without one or with an invalid one). Partial coverage is
    /// valid and emits no warning: untagged options inherit the setting's preview when present.</summary>
    internal static ConfigPreview?[] OptionPreviews(Type enumType, string[] options, string path, List<string>? warnings)
    {
        ConfigPreview?[]? previews = null;
        for (var i = 0; i < options.Length; i++)
        {
            var field = enumType.GetField(options[i], BindingFlags.Public | BindingFlags.Static);
            PreviewImageAttribute? tag;
            try
            {
                tag = field?.GetCustomAttribute<PreviewImageAttribute>();
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                warnings?.Add($"entry '{path}', option {options[i]}: [PreviewImage] could not be read ({e.GetType().Name}: {Short(e.Message)}); preview ignored");
                continue;
            }
            if (tag is null) continue;
            if (PreviewFrom(tag, $"entry '{path}', option {options[i]}", warnings) is { } preview)
            {
                previews ??= new ConfigPreview?[options.Length];
                previews[i] = preview;
            }
        }
        return previews ?? [];
    }
#pragma warning restore KILNX033

    /// <summary>A slider step that suits an entry, else null (the editor then moves as without one): an "int" or
    /// "float" entry with both bounds, max above min, a positive finite step no larger than max - min that changes a
    /// value at either end of the range, and for "int" a whole step and a whole min. One rule for the schema, the
    /// in-game editor and (mirrored) the launcher.</summary>
    internal static double? SliderStep(string type, double? min, double? max, double? step)
    {
        if (type is not ("int" or "float") || step is not { } s || min is not { } lo || max is not { } hi) return null;
        if (!double.IsFinite(s) || !double.IsFinite(lo) || !double.IsFinite(hi) || s <= 0 || hi <= lo || s > hi - lo) return null;
        if (lo + s == lo || hi - s == hi) return null;
        if (type == "int" && (Math.Floor(s) != s || Math.Floor(lo) != lo)) return null;
        return s;
    }

    public static string CamelCase(string name) =>
        name.Length == 0 || char.IsLower(name[0]) ? name : char.ToLowerInvariant(name[0]) + name[1..];

    public static ConfigValueKind KindOf(Type t, out Type? elementType, out ConfigValueKind elementKind)
    {
        elementType = null;
        elementKind = ConfigValueKind.String;
        if (Scalar(t) is { } k) return k;
        Type? et = t.IsArray ? t.GetElementType() : null;
        if (et is null && t.IsGenericType)
        {
            var def = t.GetGenericTypeDefinition();
            if (def == typeof(List<>) || def == typeof(IList<>) || def == typeof(IReadOnlyList<>) ||
                def == typeof(IEnumerable<>) || def == typeof(ICollection<>) || def == typeof(IReadOnlyCollection<>))
                et = t.GetGenericArguments()[0];
        }
        if (et is not null)
        {
            elementKind = Scalar(et) ?? throw new ArgumentException($"config lists hold numbers, text, bools, enums or durations, not {et.Name}");
            elementType = et;
            return ConfigValueKind.List;
        }
        if (t.IsClass && !t.IsAbstract && t.GetConstructor(Type.EmptyTypes) is not null && !typeof(IEnumerable).IsAssignableFrom(t))
            return ConfigValueKind.Section;
        throw new ArgumentException($"config entries cannot be of type {t.Name}");
    }

    private static ConfigValueKind? Scalar(Type t)
    {
        if (t == typeof(bool)) return ConfigValueKind.Bool;
        if (t == typeof(string)) return ConfigValueKind.String;
        if (t == typeof(TimeSpan)) return ConfigValueKind.Duration;
        if (t.IsEnum) return ConfigValueKind.Enum;
        if (t == typeof(int) || t == typeof(long) || t == typeof(short) || t == typeof(byte) || t == typeof(sbyte) ||
            t == typeof(ushort) || t == typeof(uint) || t == typeof(ulong))
            return ConfigValueKind.Int;
        if (t == typeof(double) || t == typeof(float) || t == typeof(decimal)) return ConfigValueKind.Float;
        return null;
    }

    // ------------------------------------------------------------------------------------------ values ---------

    /// <summary>A file value: converted, clamped into range (with a warning); null when unusable (warning given).</summary>
    public static bool FromJson(ConfigNode node, JsonElement el, out object? value, List<string> warnings)
    {
        if (node.Kind == ConfigValueKind.List)
        {
            value = null;
            if (el.ValueKind != JsonValueKind.Array)
            {
                warnings.Add($"\"{node.Path}\" must be a list ([...]); using the default");
                return false;
            }
            var items = new List<object?>();
            var i = 0;
            foreach (var item in el.EnumerateArray())
            {
                if (ScalarFromJson(node, node.ElementKind, node.ElementType!, item, $"{node.Path}[{i}]", true, out var v, out var problem))
                {
                    if (problem is not null) warnings.Add(problem);
                    items.Add(v);
                }
                else warnings.Add($"{problem}; dropped");
                i++;
            }
            value = MakeList(node, items);
            return true;
        }
        if (ScalarFromJson(node, node.Kind, node.ClrType, el, node.Path, true, out value, out var why))
        {
            if (why is not null) warnings.Add(why);
            return true;
        }
        warnings.Add($"{why}; using the default {Format(node, node.Default)}");
        return false;
    }

    /// <summary>A value set through the API (or the dashboard): any CLR value, JSON or text. Out of range is an error.</summary>
    public static bool FromObject(ConfigNode node, object? input, out object? value, out string error)
    {
        error = "";
        value = null;
        if (input is JsonNode jn) input = JsonSerializer.SerializeToElement(jn);
        if (input is JsonElement je)
        {
            var warnings = new List<string>();
            if (node.Kind == ConfigValueKind.List)
            {
                if (!FromJson(node, je, out value, warnings) || warnings.Count > 0)
                {
                    error = warnings.Count > 0 ? warnings[0] : $"\"{node.Path}\" must be a list";
                    return false;
                }
                return true;
            }
            if (!ScalarFromJson(node, node.Kind, node.ClrType, je, node.Path, false, out value, out var why))
            {
                error = why ?? "invalid value";
                return false;
            }
            return true;
        }
        if (node.Kind == ConfigValueKind.List)
        {
            if (input is string s)
            {
                try
                {
                    using var doc = JsonDocument.Parse(s.TrimStart().StartsWith('[') ? s : "[" + s + "]", ReadOptions);
                    return FromObject(node, doc.RootElement.Clone(), out value, out error);
                }
                catch (JsonException e)
                {
                    error = $"\"{node.Path}\": not a list: {e.Message}";
                    return false;
                }
            }
            if (input is not IEnumerable seq)
            {
                error = $"\"{node.Path}\" must be a list";
                return false;
            }
            var items = new List<object?>();
            foreach (var item in seq)
            {
                if (!ScalarFromObject(node, node.ElementKind, node.ElementType!, item, out var v, out error)) return false;
                items.Add(v);
            }
            value = MakeList(node, items);
            return true;
        }
        return ScalarFromObject(node, node.Kind, node.ClrType, input, out value, out error);
    }

    private static bool ScalarFromObject(ConfigNode node, ConfigValueKind kind, Type type, object? input, out object? value, out string error)
    {
        value = null;
        error = "";
        string? why;
        switch (input)
        {
            case null:
                error = $"\"{node.Path}\" needs a value";
                return false;
            case string s:
                if (!ParseText(node, kind, type, s, false, out value, out why))
                {
                    error = why ?? "invalid value";
                    return false;
                }
                return true;
            case TimeSpan ts when kind == ConfigValueKind.Duration:
                return CheckDuration(node, ts, false, out value, out error);
            case Enum e when kind == ConfigValueKind.Enum:
                if (e.GetType() != type)
                {
                    error = $"\"{node.Path}\" takes {type.Name}, not {e.GetType().Name}";
                    return false;
                }
                value = e;
                return true;
            case bool b when kind == ConfigValueKind.Bool:
                value = b;
                return true;
            case IConvertible c when kind is ConfigValueKind.Int or ConfigValueKind.Float or ConfigValueKind.Duration && input is not bool:
                double d;
                try
                {
                    d = c.ToDouble(CultureInfo.InvariantCulture);
                }
                catch (Exception)
                {
                    error = $"\"{node.Path}\" needs a number";
                    return false;
                }
                if (kind == ConfigValueKind.Duration) return CheckDuration(node, TimeSpan.FromSeconds(d), false, out value, out error);
                return CheckNumber(node, kind, type, d, false, out value, out error);
            default:
                return ParseText(node, kind, type, Convert.ToString(input, CultureInfo.InvariantCulture) ?? "", false, out value, out why)
                    || Fail(why, out error);
        }
    }

    private static bool Fail(string? why, out string error)
    {
        error = why ?? "invalid value";
        return false;
    }

    private static bool ScalarFromJson(ConfigNode node, ConfigValueKind kind, Type type, JsonElement el, string path, bool clamp,
        out object? value, out string? problem)
    {
        value = null;
        problem = null;
        switch (el.ValueKind)
        {
            case JsonValueKind.True or JsonValueKind.False when kind == ConfigValueKind.Bool:
                value = el.GetBoolean();
                return true;
            case JsonValueKind.Number when kind is ConfigValueKind.Int or ConfigValueKind.Float:
            {
                var d = el.GetDouble();
                if (!CheckNumber(node, kind, type, d, clamp, out value, out var error, path))
                {
                    problem = error;
                    return false;
                }
                if (clamp && error.Length > 0) problem = error;
                return true;
            }
            case JsonValueKind.Number when kind == ConfigValueKind.Duration:
            {
                if (!CheckDuration(node, TimeSpan.FromSeconds(el.GetDouble()), clamp, out value, out var error, path))
                {
                    problem = error;
                    return false;
                }
                if (clamp && error.Length > 0) problem = error;
                return true;
            }
            case JsonValueKind.String:
                return ParseText(node, kind, type, el.GetString()!, clamp, out value, out problem, path);
            case JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False when kind == ConfigValueKind.String:
                value = el.GetRawText();
                return true;
            case JsonValueKind.Number when kind == ConfigValueKind.Enum:
            {
                var raw = el.TryGetInt64(out var n) ? Enum.ToObject(type, n) : null;
                if (raw is not null && Enum.IsDefined(type, raw))
                {
                    value = raw;
                    return true;
                }
                problem = $"\"{path}\" = {el.GetRawText()} is not one of {string.Join(", ", Enum.GetNames(type))}";
                return false;
            }
            default:
                problem = $"\"{path}\" = {Short(el.GetRawText())} is not a {KindName(kind)}";
                return false;
        }
    }

    private static bool ParseText(ConfigNode node, ConfigValueKind kind, Type type, string s, bool clamp, out object? value,
        out string? problem, string? path = null)
    {
        path ??= node.Path;
        value = null;
        problem = null;
        var t = s.Trim();
        switch (kind)
        {
            case ConfigValueKind.String:
                value = s;
                return true;
            case ConfigValueKind.Bool:
                switch (t.ToLowerInvariant())
                {
                    case "true" or "on" or "yes" or "1":
                        value = true;
                        return true;
                    case "false" or "off" or "no" or "0":
                        value = false;
                        return true;
                }
                problem = $"\"{path}\" = \"{Short(s)}\" is not true/false";
                return false;
            case ConfigValueKind.Int or ConfigValueKind.Float:
            {
                if (!double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                {
                    problem = $"\"{path}\" = \"{Short(s)}\" is not a number";
                    return false;
                }
                if (!CheckNumber(node, kind, type, d, clamp, out value, out var error, path))
                {
                    problem = error;
                    return false;
                }
                if (clamp && error.Length > 0) problem = error;
                return true;
            }
            case ConfigValueKind.Enum:
            {
                foreach (var name in Enum.GetNames(type))
                    if (string.Equals(name, t, StringComparison.OrdinalIgnoreCase))
                    {
                        value = Enum.Parse(type, name);
                        return true;
                    }
                problem = $"\"{path}\" = \"{Short(s)}\" is not one of {string.Join(", ", Enum.GetNames(type))}";
                return false;
            }
            case ConfigValueKind.Duration:
            {
                if (!Durations.TryParse(t, out var ts))
                {
                    problem = $"\"{path}\" = \"{Short(s)}\" is not a duration (e.g. \"90s\", \"5m\", \"1h30m\", \"00:05:00\")";
                    return false;
                }
                if (!CheckDuration(node, ts, clamp, out value, out var error, path))
                {
                    problem = error;
                    return false;
                }
                if (clamp && error.Length > 0) problem = error;
                return true;
            }
        }
        problem = $"\"{path}\": unsupported type";
        return false;
    }

    /// <summary>Range and CLR-type checks. With <paramref name="clamp"/>, out-of-range values are clamped and
    /// <paramref name="error"/> holds the warning; without, they fail.</summary>
    private static bool CheckNumber(ConfigNode node, ConfigValueKind kind, Type type, double d, bool clamp, out object? value,
        out string error, string? path = null)
    {
        path ??= node.Path;
        value = null;
        error = "";
        if (!double.IsFinite(d))
        {
            error = $"\"{path}\" must be a finite number";
            return false;
        }
        var (lo, hi) = TypeRange(type);
        var min = Math.Max(node.HardMin ?? double.NegativeInfinity, lo);
        var max = Math.Min(node.HardMax ?? double.PositiveInfinity, hi);
        if (kind == ConfigValueKind.Int)
        {
            if (Math.Abs(d - Math.Round(d)) > 1e-9)
            {
                if (!clamp)
                {
                    error = $"\"{path}\" must be a whole number";
                    return false;
                }
                error = $"\"{path}\" = {d.ToString(CultureInfo.InvariantCulture)} is not a whole number; using {Math.Round(d)}";
                d = Math.Round(d);
            }
            min = Math.Ceiling(min);
            max = Math.Floor(max);
        }
        if (d < min || d > max)
        {
            var range = $"{Num(node.HardMin ?? lo)}..{Num(node.HardMax ?? hi)}";
            if (!clamp)
            {
                error = $"\"{path}\" must be in {range} (got {Num(d)})";
                return false;
            }
            var c = Math.Clamp(d, min, max);
            error = $"\"{path}\" = {Num(d)} is outside {range}; using {Num(c)}";
            d = c;
        }
        value = type == typeof(double) ? d
            : type == typeof(float) ? (float)d
            : type == typeof(decimal) ? (decimal)d
            : Convert.ChangeType(Math.Round(d), type, CultureInfo.InvariantCulture);
        return true;
    }

    private static bool CheckDuration(ConfigNode node, TimeSpan ts, bool clamp, out object? value, out string error, string? path = null)
    {
        path ??= node.Path;
        error = "";
        value = ts;
        var s = ts.TotalSeconds;
        if (node.HardMin is { } min && s < min || node.HardMax is { } max && s > max)
        {
            var lo = node.HardMin is { } a ? TimeSpan.FromSeconds(a) : TimeSpan.Zero;
            var hi = node.HardMax is { } b ? TimeSpan.FromSeconds(b) : TimeSpan.MaxValue;
            var range = $"{Durations.Format(lo)}..{(node.HardMax is null ? "" : Durations.Format(hi))}";
            if (!clamp)
            {
                error = $"\"{path}\" must be in {range} (got {Durations.Format(ts)})";
                value = null;
                return false;
            }
            var c = ts < lo ? lo : ts > hi ? hi : ts;
            error = $"\"{path}\" = {Durations.Format(ts)} is outside {range}; using {Durations.Format(c)}";
            value = c;
        }
        return true;
    }

    private static (double, double) TypeRange(Type t) =>
        t == typeof(int) ? (int.MinValue, int.MaxValue)
        : t == typeof(long) ? (-9.2e18, 9.2e18)
        : t == typeof(short) ? (short.MinValue, short.MaxValue)
        : t == typeof(byte) ? (0, 255)
        : t == typeof(sbyte) ? (-128, 127)
        : t == typeof(ushort) ? (0, ushort.MaxValue)
        : t == typeof(uint) ? (0, uint.MaxValue)
        : t == typeof(ulong) ? (0, 1.8e19)
        : t == typeof(float) ? (float.MinValue, float.MaxValue)
        // decimal.MaxValue is 7.92e28: past a soft side (or with no range) a larger double must not reach the cast
        : t == typeof(decimal) ? (-7.9e28, 7.9e28)
        : (double.MinValue, double.MaxValue);

    private static object MakeList(ConfigNode node, List<object?> items)
    {
        var et = node.ElementType!;
        if (node.ClrType.IsArray)
        {
            var arr = Array.CreateInstance(et, items.Count);
            for (var i = 0; i < items.Count; i++) arr.SetValue(items[i], i);
            return arr;
        }
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(et))!;
        foreach (var i in items) list.Add(i);
        return list;
    }

    /// <summary>A copy of a value (lists are copied so the running value and the default never share one).</summary>
    public static object? Copy(ConfigNode node, object? v)
    {
        if (node.Kind != ConfigValueKind.List || v is not IEnumerable seq) return v;
        return MakeList(node, seq.Cast<object?>().ToList());
    }

    public static bool ValueEquals(object? a, object? b)
    {
        if (a is IEnumerable ea && a is not string && b is IEnumerable eb && b is not string)
            return ea.Cast<object?>().SequenceEqual(eb.Cast<object?>());
        return Equals(a, b);
    }

    // ------------------------------------------------------------------------------------------ text -----------

    /// <summary>A value as JSON text.</summary>
    public static string Format(ConfigNode node, object? v)
    {
        if (v is null) return "null";
        if (node.Kind == ConfigValueKind.List)
        {
            var items = ((IEnumerable)v).Cast<object?>().Select(i => FormatScalar(node.ElementKind, i)).ToList();
            return "[" + string.Join(", ", items) + "]";
        }
        return FormatScalar(node.Kind, v);
    }

    private static string FormatScalar(ConfigValueKind kind, object? v) => v switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        string s => JsonSerializer.Serialize(s, JsonText),
        TimeSpan ts => JsonSerializer.Serialize(Durations.Format(ts), JsonText),
        Enum e => JsonSerializer.Serialize(e.ToString(), JsonText),
        float f => f.ToString("R", CultureInfo.InvariantCulture),
        double d => d.ToString("R", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => JsonSerializer.Serialize(v.ToString(), JsonText),
    };

    /// <summary>A value as a JSON node (schema export).</summary>
    public static JsonNode? ToJson(ConfigNode node, object? v) => JsonNode.Parse(Format(node, v));

    private static string Num(double d) => d switch
    {
        >= 9e18 => "max",
        <= -9e18 => "min",
        _ => d.ToString("0.######", CultureInfo.InvariantCulture),
    };

    private static string Short(string s) => s.Length > 40 ? s[..40] + "..." : s;

    /// <summary>The comment lines written above an entry. <paramref name="defaultText"/>: its default as written, when the
    /// node holds no typed one (<see cref="SnapshotLines"/>) or an earlier one is asked for; <paramref name="comment"/>: the
    /// text in place of the node's.</summary>
    public static IEnumerable<string> CommentLines(ConfigNode node, string? defaultText = null, string? comment = null)
    {
        if ((comment ?? node.Comment) is { Length: > 0 } c)
            foreach (var line in TextLines(c))
                yield return line;
        if (node.IsSection)
        {
            if (node.Synced) yield return "Synced to clients.";
            yield break;
        }
        var meta = new List<string> { $"Default: {defaultText ?? Format(node, node.Default)}" };
        // a soft side: the range is where a slider runs (int and float entries; a duration or a list has a text field)
        var slider = node.Kind is ConfigValueKind.Int or ConfigValueKind.Float ? "slider; " : "";
        if (node.Min is not null || node.Max is not null)
            meta.Add((node.Kind == ConfigValueKind.Duration
                ? $"Range: {(node.Min is { } a ? Durations.Format(TimeSpan.FromSeconds(a)) : "0s")} .. {(node.Max is { } b ? Durations.Format(TimeSpan.FromSeconds(b)) : "any")}"
                : $"Range: {(node.Min is { } lo ? Num(lo) : "any")} .. {(node.Max is { } hi ? Num(hi) : "any")}")
                + (node.SoftMin && node.SoftMax ? $" ({slider}lower and higher values allowed)"
                    : node.SoftMin ? $" ({slider}lower values allowed)"
                    : node.SoftMax ? $" ({slider}higher values allowed)" : ""));
        if (node.Options.Length > 0) meta.Add($"One of: {string.Join(", ", node.Options)}");
        if (node.Kind == ConfigValueKind.Duration) meta.Add("e.g. \"90s\", \"5m\", \"1h30m\"");
        if (node.RequiresRestart) meta.Add("Requires a restart");
        if (node.Synced) meta.Add("Synced to clients");
        yield return string.Join(" | ", meta);
    }

    private static IEnumerable<string> TextLines(string comment) => comment.Replace("\r\n", "\n").Split('\n').Select(l => l.TrimEnd());

    /// <summary>What earlier releases wrote above the entries of Kiln's own configs (<see cref="EarlierCommentAttribute"/>,
    /// <see cref="EarlierDefaultAttribute"/>).</summary>
    public static IEnumerable<(string Path, string[] Block)> EarlierLines(IEnumerable<ConfigNode> nodes) =>
        nodes.SelectMany(n => n.Earlier.Select(text => (n.Path, TextLines(text).ToArray()))
            .Concat(n.EarlierDefaults.Select(e => (n.Path, EarlierBlock(n, e)))).Concat(EarlierLines(n.Children)));

    /// <summary>All of what the release with the default <paramref name="earlier"/> wrote above the entry.</summary>
    public static string[] EarlierBlock(ConfigNode node, (object? Value, string Comment) earlier) =>
        [.. CommentLines(node, Format(node, earlier.Value), earlier.Comment)];

    /// <summary>What Kiln wrote above the entries and sections of an earlier schema (<see cref="ConfigFile.SchemaSnapshot"/>).</summary>
    public static IEnumerable<(string Path, string[] Block)> SnapshotLines(JsonNode snapshot)
    {
        foreach (var e in snapshot["entries"]?.AsArray() ?? [])
        {
            var type = (string)e!["type"]!;
            var list = type.StartsWith("list<", StringComparison.Ordinal);
            var node = SnapshotNode(e, list ? ConfigValueKind.List : Enum.Parse<ConfigValueKind>(type, ignoreCase: true));
            var value = e["default"];
            var text = value is JsonArray items ? "[" + string.Join(", ", items.Select(Raw)) + "]" : Raw(value);
            yield return (node.Path, [.. CommentLines(node, text)]);
        }
        foreach (var s in snapshot["sections"]?.AsArray() ?? [])
        {
            var node = SnapshotNode(s!, ConfigValueKind.Section);
            yield return (node.Path, [.. CommentLines(node)]);
        }

        static string Raw(JsonNode? v) => v?.ToJsonString(JsonText) ?? "null";

        static ConfigNode SnapshotNode(JsonNode e, ConfigValueKind kind) => new()
        {
            Key = (string)e["path"]!, Path = (string)e["path"]!, ClrType = typeof(object), Kind = kind, Comment = (string?)e["comment"],
            Min = (double?)e["min"], Max = (double?)e["max"], SoftMin = (bool?)e["softMin"] ?? false, SoftMax = (bool?)e["softMax"] ?? false,
            Options = e["options"] is JsonArray o ? [.. o.Select(x => (string)x!)] : [],
            RequiresRestart = (bool?)e["requiresRestart"] ?? false, Synced = (bool?)e["synced"] ?? false,
            Get = static _ => null, Set = static (_, _) => { },
        };
    }

    /// <summary>Writes a section's entries (values read from <paramref name="target"/>), then the keys the file had
    /// that the mod does not know, kept as written.</summary>
    public static void WriteSection(StringBuilder sb, IReadOnlyList<ConfigNode> nodes, object target, int indent,
        Func<ConfigNode, object, object?> valueOf, IReadOnlyDictionary<string, List<(string Key, string Raw)>> unknown, string sectionPath)
    {
        var pad = new string(' ', indent * 2);
        unknown.TryGetValue(sectionPath, out var extra);
        var count = nodes.Count + (extra?.Count ?? 0);
        var i = 0;
        foreach (var node in nodes)
        {
            i++;
            if (i > 1) sb.Append('\n');
            foreach (var line in CommentLines(node)) sb.Append(pad).Append("// ").Append(line).Append('\n');
            sb.Append(pad).Append(JsonSerializer.Serialize(node.Key, JsonText)).Append(": ");
            if (node.IsSection)
            {
                var child = node.Get(target) ?? Activator.CreateInstance(node.ClrType)!;
                sb.Append("{\n");
                WriteSection(sb, node.Children, child, indent + 1, valueOf, unknown, node.Path);
                sb.Append(pad).Append('}');
            }
            else sb.Append(Format(node, valueOf(node, target)));
            sb.Append(i < count ? ",\n" : "\n");
        }
        if (extra is null) return;
        foreach (var (key, raw) in extra)
        {
            i++;
            sb.Append('\n').Append(pad).Append("// Unknown key: not used by the mod, kept as written.\n");
            sb.Append(pad).Append(JsonSerializer.Serialize(key, JsonText)).Append(": ").Append(raw);
            sb.Append(i < count ? ",\n" : "\n");
        }
    }
}

/// <summary>Durations as text: "250ms", "90s", "5m", "1h30m", "2d", "1.5h", "00:05:00", or a number of seconds.</summary>
internal static class Durations
{
    public static bool TryParse(string? text, out TimeSpan value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim().ToLowerInvariant();
        if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
        {
            if (!double.IsFinite(secs) || secs < 0 || secs > 1e10) return false;
            value = TimeSpan.FromSeconds(secs);
            return true;
        }
        if (s.Contains(':'))
            return TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out value) && value >= TimeSpan.Zero;
        var total = 0.0;
        var i = 0;
        var any = false;
        while (i < s.Length)
        {
            var start = i;
            while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
            if (i == start) return false;
            if (!double.TryParse(s.AsSpan(start, i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return false;
            var u = i;
            while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
            var unit = s[u..i];
            var factor = unit switch
            {
                "ms" => 0.001,
                "s" or "sec" or "secs" or "second" or "seconds" => 1,
                "m" or "min" or "mins" or "minute" or "minutes" => 60,
                "h" or "hr" or "hrs" or "hour" or "hours" => 3600,
                "d" or "day" or "days" => 86400,
                _ => double.NaN,
            };
            if (double.IsNaN(factor)) return false;
            total += n * factor;
            any = true;
            while (i < s.Length && s[i] == ' ') i++;
        }
        if (!any || total > 1e10) return false;
        value = TimeSpan.FromSeconds(total);
        return true;
    }

    public static string Format(TimeSpan t)
    {
        if (t == TimeSpan.MaxValue) return "max";
        if (t < TimeSpan.Zero) return "-" + Format(-t);
        if (t == TimeSpan.Zero) return "0s";
        if (t.TotalSeconds < 1) return $"{t.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)}ms";
        var sb = new StringBuilder();
        if (t.Days > 0) sb.Append(t.Days).Append('d');
        if (t.Hours > 0) sb.Append(t.Hours).Append('h');
        if (t.Minutes > 0) sb.Append(t.Minutes).Append('m');
        var s = t.Seconds + t.Milliseconds / 1000.0;
        if (s > 0) sb.Append(s.ToString("0.###", CultureInfo.InvariantCulture)).Append('s');
        return sb.ToString();
    }
}
