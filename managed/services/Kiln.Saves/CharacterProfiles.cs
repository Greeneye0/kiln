// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kiln;

/// <summary>Named starting states in <c>kiln/config/character-profiles</c>. The built-in <c>fresh</c> profile
/// keeps only appearance. An omitted rule takes the corresponding fresh rule.</summary>
public static class CharacterProfiles
{
    private static string Folder => Path.Combine(KilnPaths.Config, "character-profiles");
    internal static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectNullableAnnotations = true,
        WriteIndented = true,
    };

    private sealed record Document(string Name, string DisplayName, int Revision, Dictionary<string, JsonElement> Parts);

    internal static readonly Dictionary<string, CharacterPart> Names = Enum.GetValues<CharacterPart>()
        .ToDictionary(p => JsonNamingPolicy.CamelCase.ConvertName(p.ToString()), StringComparer.Ordinal);

    internal static CharacterProfile Fresh() => new("fresh", "Fresh", 1, Names.Values.ToDictionary(p => p,
        p => new PartRule(p == CharacterPart.Appearance ? PartMode.Keep : PartMode.Reset)));

    internal static string CheckName(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 64 || name.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_')) ||
            name is "con" or "prn" or "aux" or "nul" ||
            (name.Length == 4 && name[3] is >= '1' and <= '9' && name[..3] is "com" or "lpt"))
            throw new InvalidDataException("Profile names use 1 to 64 lowercase letters, digits, '-' or '_' and must be valid file names.");
        return name;
    }

    internal static CharacterProfile Normalize(CharacterProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);
        CheckName(profile.Name);
        if (string.IsNullOrWhiteSpace(profile.DisplayName)) throw new InvalidDataException("A profile needs a displayName.");
        if (profile.Revision < 1) throw new InvalidDataException("The profile revision must be a positive integer.");
        if (profile.Parts is null) throw new InvalidDataException("A profile needs a parts object.");
        var parts = new Dictionary<CharacterPart, PartRule>(Fresh().Parts);
        foreach (var (part, rule) in profile.Parts)
        {
            if (!Enum.IsDefined(part) || rule == null || !Enum.IsDefined(rule.Mode))
                throw new InvalidDataException($"Invalid part or rule for {part}.");
            if (rule.Mode == PartMode.Set ? rule.Value is null or { ValueKind: JsonValueKind.Null or JsonValueKind.Undefined } : rule.Value != null)
                throw new InvalidDataException($"Only a set rule has a value, and it needs one ({part}).");
            if (part == CharacterPart.ModData) ServerModData.Validate(rule);
            else if (rule.Mode == PartMode.Set)
            {
                var codec = ServerCharacterParts.Codec ?? throw new NotSupportedException("The character codec is unavailable.");
                try { codec.Validate(part, rule); }
                catch (Exception e) { throw new InvalidDataException($"{part}: {e.Message}", e); }
            }
            parts[part] = rule with { Value = rule.Value?.Clone() };
        }
        return profile with { Parts = parts };
    }

    internal static CharacterProfile Parse(string json)
    {
        var doc = JsonSerializer.Deserialize<Document>(json, Json) ?? throw new InvalidDataException("A profile must be an object.");
        if (doc.Parts is null) throw new InvalidDataException("A profile needs a parts object.");
        var rules = new Dictionary<CharacterPart, PartRule>();
        foreach (var (name, value) in doc.Parts)
        {
            if (!Names.TryGetValue(name, out var part)) throw new InvalidDataException($"Unknown character part '{name}'.");
            rules.Add(part, value.ValueKind switch
            {
                JsonValueKind.String when value.ValueEquals("keep") => new(PartMode.Keep),
                JsonValueKind.String when value.ValueEquals("reset") => new(PartMode.Reset),
                JsonValueKind.Object when value.EnumerateObject().Count() == 1 && value.TryGetProperty("set", out var payload)
                    => new(PartMode.Set, payload),
                _ => throw new InvalidDataException($"'{name}' must be 'keep', 'reset' or an object with a single 'set' value."),
            });
        }
        return Normalize(new(doc.Name, doc.DisplayName, doc.Revision, rules));
    }

    internal static string Serialize(CharacterProfile profile)
    {
        var parts = new Dictionary<string, object>();
        foreach (var (name, part) in Names)
            if (profile.Parts.TryGetValue(part, out var rule))
                parts.Add(name, rule.Mode switch
                {
                    PartMode.Keep => "keep",
                    PartMode.Reset => "reset",
                    PartMode.Set => new { set = rule.Value },
                    _ => throw new InvalidDataException($"Unknown rule for {name}."),
                });
        return JsonSerializer.Serialize(new { profile.Name, profile.DisplayName, profile.Revision, parts }, Json);
    }

    /// <summary>Loads and validates a profile by name, or returns null if it does not exist.</summary>
    public static CharacterProfile? Load(string name)
    {
        if (CheckName(name) == "fresh") return Fresh();
        try
        {
            var profile = Parse(File.ReadAllText(Path.Combine(Folder, name + ".json")));
            return profile.Name == name ? profile : throw new InvalidDataException($"Profile '{name}' declares name '{profile.Name}'.");
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>Checks and atomically saves a profile. Use a new name for a variation of the built-in fresh profile.</summary>
    public static void Save(CharacterProfile profile)
    {
        var p = Normalize(profile);
        if (p.Name == "fresh") throw new InvalidDataException("The built-in fresh profile cannot be replaced. Choose a different name.");
        Directory.CreateDirectory(Folder);
        WorldStore.WriteAtomic(Path.Combine(Folder, p.Name + ".json"), System.Text.Encoding.UTF8.GetBytes(Serialize(p)));
    }

    /// <summary>Lists profile names, including the built-in fresh profile.</summary>
    public static IReadOnlyList<string> List() => !Directory.Exists(Folder) ? ["fresh"] :
        Directory.EnumerateFiles(Folder, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)).Append("fresh")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Captures all parts of the latest server save as set rules. Pass the result to <see cref="Save"/> to store it.</summary>
    [TickThreadOnly]
    public static Task<CharacterProfile> Capture(Player player, string name) => Capture(ServerCharacters.NeedKey(player), name);

    internal static Task<CharacterProfile> Capture(CharacterKey key, string name)
    {
        Game.AssertTickThread();
        var stored = ServerCharacters.NeedFile(key);
        var codec = ServerCharacterParts.Codec ?? throw new NotSupportedException("The character codec is unavailable.");
        var parts = new Dictionary<CharacterPart, PartRule>(codec.Capture(stored.Key, stored.Upload, stored.Header.RespawnScene))
        {
            [CharacterPart.ModData] = ServerModData.Capture(stored.Key),
        };
        foreach (var part in Names.Values)
            if (!parts.TryGetValue(part, out var rule) || rule.Mode != PartMode.Set)
                throw new NotSupportedException($"Cannot capture {part} from this character.");
        var rev = checked((Load(name)?.Revision ?? 0) + 1);
        return Task.FromResult(Normalize(new(name, name, rev, parts)));
    }

    internal static string ReadJson(string name) => Serialize(Need(name));
    internal static void SaveJson(string json) => Save(Parse(json));
    internal static CharacterProfile Need(string name) => Load(name) ?? throw new InvalidDataException($"Profile '{name}' was not found.");
}

internal sealed class CharacterProfileChoice
{
    public string Default { get; init; } = "fresh";
    public Dictionary<string, string> Roles { get; init; } = [];
    public Dictionary<string, string> Players { get; init; } = [];

    internal string Select(ulong account, ulong steam, IEnumerable<string> roles)
    {
        if (Players.TryGetValue(account.ToString(CultureInfo.InvariantCulture), out var accountProfile)) return accountProfile;
        if (steam != 0 && Players.TryGetValue(steam.ToString(CultureInfo.InvariantCulture), out var steamProfile)) return steamProfile;
        foreach (var role in roles)
            if (Roles.TryGetValue(role, out var profile)) return profile;
        return Default;
    }
}

internal sealed class ServerCharacterOptions
{
    public bool Enabled { get; init; }
    public CharacterProfileChoice Profile { get; init; } = new();
    public string Key { get; init; } = "character";
    public string Mode { get; init; } = "persist";

    // A stopped feature must stay stopped even if an administrator has removed a referenced profile.
    // Saving the settings through the admin API still validates every reference.
    internal static ServerCharacterOptions AtStartup(string text)
    {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { AllowDuplicateProperties = false });
        if (document.RootElement.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
            return new();
        return Parse(text, startup: true);
    }

    internal static ServerCharacterOptions Parse(string text, bool startup = false)
    {
        var config = JsonSerializer.Deserialize<ServerCharacterOptions>(text, CharacterProfiles.Json)
            ?? throw new InvalidDataException("Expected a server characters settings object.");
        if (startup && !config.Enabled) return new();
        if (config.Key is not ("character" or "account")) throw new InvalidDataException("key must be 'character' or 'account'.");
        if (config.Mode is not ("persist" or "everyJoin")) throw new InvalidDataException("mode must be 'persist' or 'everyJoin'.");
        var profile = config.Profile;
        foreach (var id in profile.Players.Keys)
            if (!ulong.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var account) || account == 0 ||
                id != account.ToString(CultureInfo.InvariantCulture))
                throw new InvalidDataException($"profile.players key '{id}' must be a decimal account or Steam ID.");
        if (profile.Roles.Keys.Any(string.IsNullOrWhiteSpace)) throw new InvalidDataException("A role name cannot be empty.");
        foreach (var name in profile.Players.Values.Concat(profile.Roles.Values).Append(profile.Default).Distinct())
            CharacterProfiles.Need(name);
        return config;
    }
}
