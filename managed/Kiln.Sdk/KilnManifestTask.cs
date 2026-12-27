// SPDX-License-Identifier: MIT
using System.Text;
using System.Text.Json;
using Kiln.Host;
using Microsoft.Build.Framework;
using Microsoft.Build.Utilities;

namespace Kiln.Sdk;

/// <summary>
/// Writes <see cref="Output"/> (obj/kiln.mod.json): generated from the project's properties and items, or, when the
/// project has its own <see cref="Source"/> kiln.mod.json, that file after validation. Either way the result is
/// parsed with the loader's own <c>Manifest.Parse</c>, so a manifest that builds is one Kiln accepts.
/// Errors: KILN001 invalid manifest, KILN002 entry assembly mismatch, KILN042 a library contract the assembly does not match.
/// Warnings: KILN003, KILN044 (a contract that needs a newer Kiln than the manifest asks for).
/// Both get <c>"kilnBuild"</c>: the Kiln build of the Kiln.Api the mod compiled against (<see cref="KilnApiPath"/>), so Kiln.Host and
/// the launcher can say when a game's runtime is older than the mod, and its mod API version (<c>"api"</c>, Kiln.Api's
/// <c>Mods.ApiVersion</c>). Both get <c>"gate": 1</c> (the Gate, 0.2.0-dev.32 round 3, DESIGN 3.3): a mod built with this SDK is
/// built for the Gate, so its relative registry and content ops stack on the value beneath them instead of the game's value
/// (<see cref="Gate"/> 0, or <c>"gate": 0</c> in the project's own kiln.mod.json, keeps the older base). Both get <c>"built"</c>
/// (0.2.0-dev.32.17): when the mod was built, the newest of <see cref="AssemblyPath"/> and the project's own
/// <c>sigdb/client.json</c> and <c>sigdb/server.json</c> (UTC, to the second; omitted when none is there). This dates the
/// artifacts, not game compatibility: rebuilding unchanged files does not assert that they were checked on a new game.
/// </summary>
public sealed class KilnManifest : Microsoft.Build.Utilities.Task
{
    [Required] public string Output { get; set; } = "";
    public string Source { get; set; } = "";
    public bool TestProvider { get; set; }
    [Required] public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    [Required] public string Version { get; set; } = "";
    [Required] public string ApiVersion { get; set; } = "";
    public string Side { get; set; } = "server";
    public string Clients { get; set; } = "";
    /// <summary>Used when neither <see cref="Clients"/> nor the assembly says.</summary>
    public string ClientsFallback { get; set; } = "";
    /// <summary>The built assembly: what its blocks ask of players' games is in its metadata (written at compile time).</summary>
    public string AssemblyPath { get; set; } = "";
    /// <summary>The mod's blocks/ folder: what its data files ask of players' games (<see cref="DataClients"/>; the other data folders are beside it).</summary>
    public string BlocksDirectory { get; set; } = "";
    public string Authors { get; set; } = "";
    public string Description { get; set; } = "";
    public string License { get; set; } = "";
    public string Url { get; set; } = "";
    /// <summary><c>$(KilnIcon)</c>: <c>"icon"</c>, the mod's icon as a path in the mod folder (<c>icons/mod.png</c>). Empty: no
    /// <c>"icon"</c> (a <c>mod-icon.png</c> in the mod folder is the icon without it).</summary>
    public string Icon { get; set; } = "";
    /// <summary>The project's folder: the manifest's <c>"icon"</c> is looked for there (a missing file or one that is not a PNG
    /// is KILN003: the mod would show the default emblem). Empty: not checked.</summary>
    public string ProjectDirectory { get; set; } = "";
    [Required] public string EntryAssembly { get; set; } = "";
    public string EntryType { get; set; } = "";
    /// <summary><c>true</c> or <c>required</c>: <c>"boot"</c> (the mod has boot content, Mod.OnBoot); empty or <c>false</c>: none.
    /// Another value is written as it is, so the loader's own parse names it (KILN001).</summary>
    public string Boot { get; set; } = "";
    // Accepted by older MSBuild targets. New manifests omit this legacy field.
    public string Advanced { get; set; } = "";
    /// <summary><c>true</c>: <c>"steamMessages": true</c> (the mod opens its own Steam peer message leases; since 0.2.0-dev.30.3).</summary>
    public string SteamMessages { get; set; } = "";
    /// <summary>Qualified profile entry whose settings this mod provides, e.g. greeneye:radiance.</summary>
    public string SettingsFor { get; set; } = "";
    public string Features { get; set; } = "";
    public string Exports { get; set; } = "";
    public ITaskItem[] Dependencies { get; set; } = [];
    public ITaskItem[] LoadBefore { get; set; } = [];
    public ITaskItem[] LoadAfter { get; set; } = [];
    public ITaskItem[] Incompatible { get; set; } = [];
    public string TestsAutoRun { get; set; } = "";
    public string TestTimeoutSeconds { get; set; } = "";
    /// <summary><c>"updates"</c>: where new versions are published. <c>github</c> or <c>nexus</c>; empty: github when
    /// <see cref="UpdatesRepository"/> is set, nexus when <see cref="UpdatesNexusModId"/> is, else no <c>"updates"</c>.</summary>
    public string UpdatesProvider { get; set; } = "";
    /// <summary>GitHub: <c>owner/repo</c>.</summary>
    public string UpdatesRepository { get; set; } = "";
    /// <summary>GitHub: the release tag with <c>{version}</c> once (default <c>v{version}</c>).</summary>
    public string UpdatesTagPattern { get; set; } = "";
    /// <summary>GitHub: the zip's file name in a release, with <c>{version}</c> at most once.</summary>
    public string UpdatesAsset { get; set; } = "";
    /// <summary>GitHub: <c>stable</c> (default) or <c>prerelease</c>.</summary>
    public string UpdatesChannel { get; set; } = "";
    /// <summary>Nexus Mods: the number of the mod's page.</summary>
    public string UpdatesNexusModId { get; set; } = "";
    /// <summary>Nexus Mods: the id of the file whose versions are followed.</summary>
    public string UpdatesNexusFileChainId { get; set; } = "";
    /// <summary>The Kiln.Api assembly the mod compiled against (its reference): its Kiln.Build metadata becomes <c>"kilnBuild"</c>.</summary>
    public string KilnApiPath { get; set; } = "";
    /// <summary><c>$(KilnGate)</c>: the Gate's generation the manifest says (<c>"gate"</c>): 1 (default, built for the Gate: relative
    /// ops stack on the value beneath) or 0 (the older base: a relative op on the game's value, as a mod built before the Gate).
    /// A project's own kiln.mod.json that says <c>"gate"</c> keeps its value.</summary>
    public string Gate { get; set; } = "";

    [Output] public string ModId { get; private set; } = "";
    [Output] public string ModVersion { get; private set; } = "";

    public override bool Execute()
    {
        var own = Source.Length > 0 && File.Exists(Source);
        string json;
        var stamp = StampOf(KilnApiPath);
        var gate = Gate.Trim() switch
        {
            "" or "1" or "true" => 1,
            "0" or "false" => 0,
            _ => -1,
        };
        if (gate < 0)
        {
            Log.LogError(null, "KILN001", null, own ? Source : null, 0, 0, 0, 0, $"KilnGate must be 1 (built for the Gate) or 0 (the older base), not '{Gate}'");
            return false;
        }
        try
        {
            var built = BuiltTime();
            json = own ? WithBuilt(WithGate(WithStamp(File.ReadAllText(Source), stamp), gate), built) : Generate(stamp, gate, built);
        }
        catch (IOException e)
        {
            Log.LogError(null, "KILN001", null, Source, 0, 0, 0, 0, $"cannot read {Source}: {e.Message}");
            return false;
        }
        Manifest manifest;
        try
        {
            manifest = Manifest.Parse(json);
        }
        catch (InvalidDataException e)
        {
            if (own) Log.LogError(null, "KILN001", null, Source, 0, 0, 0, 0, e.Message);
            else Log.LogError(null, "KILN001", null, null, 0, 0, 0, 0, $"{e.Message} (from the project's Kiln properties)");
            return false;
        }
        if (!manifest.HasCode)
        {
            // a manifest without entryAssembly is a mod of data only; a project that builds code must name its assembly
            Log.LogError(null, "KILN001", null, own ? Source : null, 0, 0, 0, 0,
                $"kiln.mod.json: 'entryAssembly' is required (the project builds '{EntryAssembly}')");
            return false;
        }
        if (!string.Equals(manifest.EntryAssembly, EntryAssembly, StringComparison.OrdinalIgnoreCase))
        {
            Log.LogError(null, "KILN002", null, own ? Source : null, 0, 0, 0, 0,
                $"kiln.mod.json names entryAssembly '{manifest.EntryAssembly}' but the project builds '{EntryAssembly}'");
            return false;
        }
        if (manifest.Libraries is not null)
        {
            try { WarnOlderKiln(manifest, LibraryImage.VerifyEntry(manifest, File.ReadAllBytes(AssemblyPath), TestProvider)); }
            catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
            {
                Log.LogError(null, "KILN042", null, Source, 0, 0, 0, 0, e.Message);
                return false;
            }
        }
        if (own && manifest.Id != Id)
            Log.LogWarning(null, "KILN003", null, Source, 0, 0, 0, 0, $"kiln.mod.json has id '{manifest.Id}'; KilnModId is '{Id}' (the file wins)");
        foreach (var w in manifest.Warnings) Log.LogWarning(null, "KILN003", null, own ? Source : null, 0, 0, 0, 0, w);
        if (manifest.Icon is { } icon && ProjectDirectory.Length > 0 && IconProblem(Path.Combine(ProjectDirectory, icon)) is { } why)
            Log.LogWarning(null, "KILN003", null, own ? Source : null, 0, 0, 0, 0,
                $"kiln.mod.json: icon '{icon}' {why}: the mod shows the default Kiln emblem (docs/kiln/modding/manifest.md, \"icon\")");
        // before 1.0 an item's PNG icon made the build say "mod": a mod rebuilt since then is no longer one players are asked to install. That is what most
        // mods want, so it's no warning: -warnaserror would stop their builds over an SDK update. A side server mod never loads in a game that joins.
        if (!own && Clients.Trim().Length == 0 && manifest is { Clients: ManifestClients.Kiln, Side: not ManifestSide.Server } && ItemPng())
            Log.LogMessage(MessageImportance.High,
                "kiln.mod.json: clients is \"kiln\": players can join without this mod, and then see another icon in place of its items' PNG icons. Before Kiln 1.0 such an icon made it \"mod\". " +
                "<KilnClients>mod</KilnClients> has every player install the mod, <KilnClients>kiln</KilnClients> ends this message (docs/kiln/modding/blocks.md, \"A PNG icon of your own\")");
        // MAJOR.MINOR.PATCH before any pre-release or build metadata (both may hold dots: 1.0.0-rc.1+build.5)
        if (!SemVersion.TryParse(manifest.Version, out var v) || manifest.Version.Split('+')[0].Split('-')[0].Split('.').Length != 3)
            Log.LogWarning(null, "KILN003", null, own ? Source : null, 0, 0, 0, 0,
                $"version '{manifest.Version}' is not a full semantic version (MAJOR.MINOR.PATCH); Kiln reads it as {v}");

        ModId = manifest.Id;
        ModVersion = manifest.Version;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(Output))!);
        if (!File.Exists(Output) || File.ReadAllText(Output) != json) File.WriteAllText(Output, json);
        Log.LogMessage(MessageImportance.Low, $"kiln.mod.json: {manifest.Id} {manifest.Version} ({(own ? "validated" : "generated")})");
        return true;
    }

    // A Kiln before 0.2.0-dev.33.27 refuses a mod with a contract that uses these services. Its kiln minimum has to say so, or a
    // player with an older Kiln gets a mod that never loads. Written for kiln.mod.json: a mod with a contract has its own.
    private void WarnOlderKiln(Manifest manifest, LibraryImage image)
    {
        const string first = KilnServiceAssemblies.FirstKilnForContracts;
        var services = image.NewServices.ToList();
        if (services.Count == 0 || TestProvider) return;
        var kiln = manifest.Dependencies.FirstOrDefault(d => d is { Id: Manifest.KilnId, Optional: false });
        if (kiln is not null && !kiln.Range.AdmitsKilnBefore(SemVersion.Parse(first))) return;
        Log.LogWarning(null, "KILN044", null, Source, 0, 0, 0, 0,
            $"{manifest.Id} has a libraries contract and uses {string.Join(", ", services)}. Kiln before {first} refuses to load such a mod" +
            (kiln is null ? "" : $", and \"kiln\": \"{kiln.RangeText}\" still allows one") +
            $". Set this in \"dependencies\" in kiln.mod.json: \"kiln\": \">={first}\"");
    }

    // What keeps the icon file from showing: missing, or not a PNG (the size and the rest are kiln lint's KL506).
    private static string? IconProblem(string file)
    {
        if (!File.Exists(file)) return $"is not in the project ({file})";
        try
        {
            using var f = File.OpenRead(file);
            Span<byte> head = stackalloc byte[8];
            return f.Read(head) == 8 && head.SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? null : "is not a PNG file";
        }
        catch (IOException e)
        {
            return $"cannot be read ({e.Message})";
        }
    }

    // Kiln.Api's [assembly: AssemblyMetadata("Kiln.Build", ...)] and ("Kiln.BuildCreated", ...) (managed/Directory.Build.targets).
    // None: a Kiln.Api built without git, or no reference found; the manifest then has no stamp and nothing is compared.
    private KilnBuild? StampOf(string path)
    {
        path = path.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        if (path.Length == 0 || !File.Exists(path)) return null;
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path));
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            string? version = null, created = null;
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var ca = md.GetCustomAttribute(h);
                if (ca.Constructor.Kind != System.Reflection.Metadata.HandleKind.MemberReference) continue;
                var parent = md.GetMemberReference((System.Reflection.Metadata.MemberReferenceHandle)ca.Constructor).Parent;
                if (parent.Kind != System.Reflection.Metadata.HandleKind.TypeReference ||
                    md.GetString(md.GetTypeReference((System.Reflection.Metadata.TypeReferenceHandle)parent).Name) != "AssemblyMetadataAttribute") continue;
                var blob = md.GetBlobReader(ca.Value);
                if (blob.ReadUInt16() != 1) continue;  // the custom attribute prolog
                var key = blob.ReadSerializedString();
                var value = blob.ReadSerializedString();
                if (key == KilnBuild.VersionKey) version = value;
                else if (key == KilnBuild.CreatedKey) created = value;
            }
            return KilnBuild.From(version, created) is { } b ? b with { Api = ApiOf(md) } : null;
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException)
        {
            Log.LogMessage(MessageImportance.Low, $"kiln.mod.json: cannot read {path}: {e.Message}");
            return null;
        }
    }

    // Kiln.Api's mod API version: the constant Kiln.Mods.ApiVersion in its metadata (a const field: its value is in the assembly).
    // Null when Kiln.Api has none (older than the field).
    private static string? ApiOf(System.Reflection.Metadata.MetadataReader md)
    {
        foreach (var th in md.TypeDefinitions)
        {
            var t = md.GetTypeDefinition(th);
            if (md.GetString(t.Name) != "Mods" || md.GetString(t.Namespace) != "Kiln") continue;
            foreach (var fh in t.GetFields())
            {
                var f = md.GetFieldDefinition(fh);
                if (md.GetString(f.Name) != "ApiVersion") continue;
                var c = f.GetDefaultValue();
                if (c.IsNil) return null;
                var constant = md.GetConstant(c);
                if (constant.TypeCode != System.Reflection.Metadata.ConstantTypeCode.String) return null;
                var blob = md.GetBlobReader(constant.Value);
                var text = blob.ReadUTF16(blob.Length);
                return SemVersion.TryParse(text, out _) ? text : null;
            }
        }
        return null;
    }

    private static readonly JsonSerializerOptions Plain = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static string StampJson(KilnBuild stamp) =>
        $"{{ \"version\": {JsonSerializer.Serialize(stamp.Version, Plain)}" +
        (stamp.Created is { } c ? $", \"created\": {JsonSerializer.Serialize(c, Plain)}" : "") +
        (stamp.Api is { } a ? $", \"api\": {JsonSerializer.Serialize(a, Plain)}" : "") + " }";

    // The Gate: a project's own kiln.mod.json gets "gate" as its first key unless it says it (its text otherwise as written).
    private static string WithGate(string text, int gate)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object || doc.RootElement.TryGetProperty("gate", out _)
                || doc.RootElement.TryGetProperty("libraries", out _)) return text;
        }
        catch (JsonException)
        {
            return text;  // the error comes from the validation that follows
        }
        var at = text.IndexOf('{');
        return at < 0 ? text : text[..(at + 1)] + $"\n  \"gate\": {gate}," + text[(at + 1)..];
    }

    // "built": the newest of the assembly and the project's own signature fragments (Kiln.Sigs.targets ships them with the mod),
    // so a build that changes neither writes the same manifest. Without inputs, omit it rather than invent a wall-clock time.
    private string? BuiltTime()
    {
        var files = new List<string>();
        if (AssemblyPath.Length > 0) files.Add(AssemblyPath);
        if (ProjectDirectory.Length > 0)
            foreach (var side in new[] { "client", "server" }) files.Add(Path.Combine(ProjectDirectory, "sigdb", side + ".json"));
        DateTime? newest = null;
        foreach (var f in files.Where(File.Exists))
        {
            var t = File.GetLastWriteTimeUtc(f);
            if (newest is null || t > newest) newest = t;
        }
        return newest?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
    }

    // A project's own kiln.mod.json gets "built" as its first key unless it says it (its text otherwise as written); one that
    // says another time is kept, with KILN003. One that is not a time is the loader's own warning (Manifest.BuiltWarning).
    private string WithBuilt(string text, string? built)
    {
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return text;
            if (doc.RootElement.TryGetProperty("built", out _))
            {
                if (built is not null && Manifest.Parse(text).Built is { } t && t != built)
                    Log.LogWarning(null, "KILN003", null, Source, 0, 0, 0, 0,
                        $"kiln.mod.json says built {t}, but this build is from {built}: leave built out, the build writes it");
                return text;
            }
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            return text;  // the error comes from the validation that follows
        }
        var at = text.IndexOf('{');
        return at < 0 || built is null ? text : text[..(at + 1)] + $"\n  \"built\": \"{built}\"," + text[(at + 1)..];
    }

    // A project's own kiln.mod.json, with the stamp as its first key (its text otherwise as written).
    private string WithStamp(string text, KilnBuild? stamp)
    {
        if (stamp == null) return text;
        try
        {
            if (Manifest.Parse(text).BuiltWith is { } theirs)
            {
                if (theirs with { Api = stamp.Api } != stamp)  // the version and time; "api" is not the author's to keep in step
                    Log.LogWarning(null, "KILN003", null, Source, 0, 0, 0, 0,
                        $"kiln.mod.json says kilnBuild {theirs.Version}, but this build compiles against Kiln {stamp.Version}: leave kilnBuild out, the build writes it");
                return text;
            }
        }
        catch (InvalidDataException)
        {
            return text;  // the error comes from the validation that follows
        }
        var at = text.IndexOf('{');
        return at < 0 ? text : text[..(at + 1)] + $"\n  \"kilnBuild\": {StampJson(stamp)}," + text[(at + 1)..];
    }

    // [assembly: AssemblyMetadata("Kiln.Clients", "kiln")], from Kiln.Analyzers. The manifest is written after the assembly is built.
    private string? ClientsOfAssembly() => OfAssembly("Kiln.Clients", "none", "kiln", "mod");

    // An item's PNG icon: the mod's code says so the same way, its data files themselves.
    private bool ItemPng() => OfAssembly("Kiln.ItemIcon", "png") != null || DataDirectory() is { } dir && DataClients.ItemPng(dir);

    private string? OfAssembly(string key, params string[] values)
    {
        if (AssemblyPath.Length == 0 || !File.Exists(AssemblyPath)) return null;
        try
        {
            using var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(AssemblyPath));
            var md = System.Reflection.Metadata.PEReaderExtensions.GetMetadataReader(pe);
            foreach (var h in md.GetAssemblyDefinition().GetCustomAttributes())
            {
                var value = md.GetBlobBytes(md.GetCustomAttribute(h).Value);
                var text = Encoding.UTF8.GetString(value);
                var at = text.IndexOf(key, StringComparison.Ordinal);
                if (at < 0) continue;
                foreach (var v in values)
                    if (text.IndexOf(v, at + key.Length, StringComparison.Ordinal) >= 0) return v;
            }
        }
        catch (Exception e) when (e is IOException or BadImageFormatException or InvalidOperationException)
        {
            Log.LogMessage(MessageImportance.Low, $"kiln.mod.json: cannot read {AssemblyPath}: {e.Message}");
        }
        return null;
    }

    // What the mod's data files ask for (DataClients): blocks/*.json beside the project, and the other data folders there.
    private string? ClientsOfData() =>
        DataDirectory() is { } dir ? DataClients.OfFolder(dir, text => Log.LogMessage(MessageImportance.Low, $"kiln.mod.json: {text}")) : null;

    private string? DataDirectory() => BlocksDirectory.Length == 0 ? null : Path.GetDirectoryName(Path.GetFullPath(BlocksDirectory.TrimEnd('/', '\\')));

    // The higher of what the code and the data files ask for.
    private string? ClientsNeeded() => DataClients.Max(ClientsOfAssembly(), ClientsOfData());

    private static List<string> List(string value) =>
        value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    private static bool Flag(string value) => value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase);

    private string Generate(KilnBuild? stamp, int gate, string? built)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("id", Id);
            w.WriteString("name", Name.Length > 0 ? Name : Id);
            w.WriteString("version", Version);
            if (Description.Length > 0) w.WriteString("description", Description);
            var authors = List(Authors);
            if (authors.Count > 0)
            {
                w.WriteStartArray("authors");
                foreach (var a in authors) w.WriteStringValue(a);
                w.WriteEndArray();
            }
            if (License.Length > 0) w.WriteString("license", License);
            if (Url.Length > 0) w.WriteString("url", Url);
            if (Icon.Trim().Length > 0) w.WriteString("icon", Icon.Trim().Replace('\\', '/'));
            w.WriteString("apiVersion", ApiVersion);
            w.WriteString("side", Side.Length > 0 ? Side : "server");
            // what the code and data ask players for (ClientsNeeded, the blocks fallback) is about a mod that runs where they join;
            // a side client mod changes its own player's game only, so it says "clients" only when its author sets KilnClients
            // (0.2.0-dev.33.17: Kiln.Network advertises a client mod as one players need only when it states clients "mod")
            var clients = Clients.Trim().Length > 0 ? Clients.Trim()
                : Side.Trim() == "client" ? "" : ClientsNeeded() ?? ClientsFallback.Trim();
            if (clients.Length > 0) w.WriteString("clients", clients);
            w.WriteString("entryAssembly", EntryAssembly);
            if (EntryType.Length > 0) w.WriteString("entryType", EntryType);
            var boot = Boot.Trim();
            if (boot.Equals("true", StringComparison.OrdinalIgnoreCase)) w.WriteBoolean("boot", true);
            else if (boot.Length > 0 && !boot.Equals("false", StringComparison.OrdinalIgnoreCase)) w.WriteString("boot", boot.ToLowerInvariant());
            if (Dependencies.Length > 0)
            {
                w.WriteStartObject("dependencies");
                foreach (var d in Dependencies)
                {
                    var range = d.GetMetadata("Version") is { Length: > 0 } r ? r : "*";
                    if (Flag(d.GetMetadata("Optional")))
                    {
                        w.WriteStartObject(d.ItemSpec);
                        w.WriteString("version", range);
                        w.WriteBoolean("optional", true);
                        w.WriteEndObject();
                    }
                    else w.WriteString(d.ItemSpec, range);
                }
                w.WriteEndObject();
            }
            WriteIds(w, "loadBefore", LoadBefore);
            WriteIds(w, "loadAfter", LoadAfter);
            if (Incompatible.Length > 0)
            {
                w.WriteStartObject("incompatible");
                foreach (var x in Incompatible) w.WriteString(x.ItemSpec, x.GetMetadata("Version") is { Length: > 0 } r ? r : "*");
                w.WriteEndObject();
            }
            WriteStrings(w, "features", List(Features));
            WriteStrings(w, "exports", List(Exports));
            if (Flag(SteamMessages)) w.WriteBoolean("steamMessages", true);
            if (!string.IsNullOrWhiteSpace(SettingsFor))
            {
                var pair = SettingsFor.Trim().Split(':', 2);
                w.WriteStartObject("settingsFor");
                w.WriteString("engine", pair[0]);
                w.WriteString("id", pair.Length == 2 ? pair[1] : "");
                w.WriteEndObject();
            }
            if (Flag(TestsAutoRun) || TestTimeoutSeconds.Trim().Length > 0)
            {
                w.WriteStartObject("tests");
                w.WriteBoolean("autoRun", Flag(TestsAutoRun));
                if (int.TryParse(TestTimeoutSeconds, out var t) && t > 0) w.WriteNumber("timeoutSeconds", t);
                w.WriteEndObject();
            }
            WriteUpdates(w);
            if (stamp != null)
            {
                w.WriteStartObject("kilnBuild");
                w.WriteString("version", stamp.Version);
                if (stamp.Created != null) w.WriteString("created", stamp.Created);
                if (stamp.Api != null) w.WriteString("api", stamp.Api);
                w.WriteEndObject();
            }
            if (built is not null) w.WriteString("built", built);
            w.WriteNumber("gate", gate);
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(buffer.ToArray()) + "\n";
    }

    // "updates" from the KilnUpdates* properties, written as they are: Manifest.Parse reads the result, and what it
    // cannot read comes back as a build warning (KILN003) naming the property's key.
    private void WriteUpdates(Utf8JsonWriter w)
    {
        var provider = UpdatesProvider.Trim();
        if (provider.Length == 0)
            provider = UpdatesRepository.Trim().Length > 0 ? "github" : UpdatesNexusModId.Trim().Length > 0 ? "nexus" : "";
        if (provider.Length == 0) return;
        w.WriteStartObject("updates");
        w.WriteString("provider", provider);
        if (provider == "nexus")
        {
            w.WriteNumber("gameId", 5811);
            // a number when it is one; else the text, so the reader names what is wrong with it
            if (long.TryParse(UpdatesNexusModId.Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var mod))
                w.WriteNumber("modId", mod);
            else w.WriteString("modId", UpdatesNexusModId.Trim());
            w.WriteString("fileChainId", UpdatesNexusFileChainId.Trim());
        }
        else
        {
            w.WriteString("repository", UpdatesRepository.Trim());
            if (UpdatesTagPattern.Trim().Length > 0) w.WriteString("tagPattern", UpdatesTagPattern.Trim());
            if (UpdatesAsset.Trim().Length > 0) w.WriteString("asset", UpdatesAsset.Trim());
            if (UpdatesChannel.Trim().Length > 0) w.WriteString("channel", UpdatesChannel.Trim());
        }
        w.WriteEndObject();
    }

    private static void WriteIds(Utf8JsonWriter w, string name, ITaskItem[] items) =>
        WriteStrings(w, name, items.Select(i => i.ItemSpec).ToList());

    private static void WriteStrings(Utf8JsonWriter w, string name, List<string> values)
    {
        if (values.Count == 0) return;
        w.WriteStartArray(name);
        foreach (var v in values) w.WriteStringValue(v);
        w.WriteEndArray();
    }
}
