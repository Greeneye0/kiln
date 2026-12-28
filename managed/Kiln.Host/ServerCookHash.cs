// SPDX-License-Identifier: MIT
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Kiln.Host;

/// <summary>Matches <c>crates/kiln-manage/src/hash.rs</c> (<c>kdh1:</c> mod identity), <c>cook::game_build</c>,
/// <c>cook::check_receipts</c>, and <c>kiln/state/cooked.json</c> so server-side cooks and <c>kiln cook</c> / launcher
/// cooks share one exact record format.</summary>
internal static class ServerCookHash
{
    internal const string Kdh1Prefix = "kdh1:";
    private const string CookedRel = "assets/cooked";
    private const long MaxReceiptBytes = 4L << 20;
    private static readonly object StateLock = new();
    private static readonly Regex SteamBuildRx = new(@"""buildid""\s+""([^""]+)""", RegexOptions.CultureInvariant);

    private static readonly JsonSerializerOptions StateJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Computes a Kiln mod's identity (<c>kdh1:...</c>): every regular file except dot-entries and (when
    /// <c>kiln.mod.json</c> is a plain file at the root) <c>assets/cooked</c>. Refuses symlinks/reparse points below
    /// <paramref name="root"/> and duplicate NFC keys.</summary>
    internal static string ModIdentity(string root, ServerCookInputs? inputs = null)
    {
        if (!Directory.Exists(root)) throw new IOException($"{root}: not a folder");
        var skipCooked = IsKilnMod(root);
        var items = new List<(byte[] Key, long Size, string Sha256)>();
        Walk(root, "", items, skipCooked, inputs);
        items.Sort(static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key.AsSpan()));
        for (var i = 1; i < items.Count; i++)
            if (items[i - 1].Key.AsSpan().SequenceEqual(items[i].Key.AsSpan()))
                throw new InvalidDataException($"two files are the same path after NFC normalization: {Encoding.UTF8.GetString(items[i].Key)}");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var (key, size, digest) in items)
        {
            sha.AppendData(key);
            sha.AppendData("\0"u8);
            sha.AppendData(Encoding.ASCII.GetBytes(size.ToString(CultureInfo.InvariantCulture)));
            sha.AppendData("\0"u8);
            sha.AppendData(Encoding.ASCII.GetBytes(digest));
            sha.AppendData("\n"u8);
        }
        inputs?.Save();
        return Kdh1Prefix + Convert.ToHexStringLower(sha.GetHashAndReset());
    }

    internal static bool IsKilnMod(string root)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(root))
            {
                var name = Path.GetFileName(file);
                if (name.Normalize(NormalizationForm.FormC) == Manifest.FileName && !IsLinkOrReparse(file))
                    return true;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return false;
    }

    internal static bool IsLinkOrReparse(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="target"/> stays below <paramref name="root"/> with no symlink/reparse point
    /// at any path component from <paramref name="root"/> down (links above <paramref name="root"/> are allowed).</summary>
    internal static bool PlainPathUnder(string root, string target)
    {
        var fullRoot = Path.GetFullPath(root);
        var fullTarget = Path.GetFullPath(target);
        if (IsLinkOrReparse(fullRoot)) return false;
        var rel = Path.GetRelativePath(fullRoot, fullTarget);
        if (rel == "." || string.IsNullOrEmpty(rel)) return !IsLinkOrReparse(fullRoot);
        if (rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal) || Path.IsPathRooted(rel))
            return false;
        var cur = fullRoot;
        foreach (var part in rel.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            cur = Path.Combine(cur, part);
            if (IsLinkOrReparse(cur)) return false;
        }
        return true;
    }

    internal static (string Hex, long Size) Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var hash = SHA256.HashData(stream);
        return (Convert.ToHexStringLower(hash), stream.Length);
    }

    internal static string Sha256Hex(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data));

    private static string? KeyOf(string rel)
    {
        var parts = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || Array.Exists(parts, static p => p.StartsWith('.'))) return null;
        return string.Join('/', parts.Select(static p => p.Normalize(NormalizationForm.FormC)));
    }

    private static void Walk(string dir, string prefix, List<(byte[] Key, long Size, string Sha256)> items, bool skipCooked,
        ServerCookInputs? inputs)
    {
        using var buffer = new OnCores.Buffer();
        var pending = new Stack<(string Dir, string Prefix)>();
        pending.Push((dir, prefix));
        while (pending.TryPop(out var current))
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(current.Dir))
            {
                var name = Path.GetFileName(entry);
                if (name.StartsWith('.')) continue;
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"{entry}: symlinks are not allowed in a mod folder");
                var rel = current.Prefix.Length == 0 ? name : current.Prefix + "/" + name;
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (skipCooked && rel == CookedRel) continue;
                    pending.Push((entry, rel));
                }
                else
                {
                    if (KeyOf(rel) is not { } key) continue;
                    var (hex, size) = inputs?.Digest(rel, entry, buffer) ?? Sha256File(entry);
                    items.Add((Encoding.UTF8.GetBytes(key), size, hex));
                }
            }
        }
    }

    /// <summary>Matches <c>kiln_manage::cook::game_build</c>: <c>steam:&lt;buildid&gt;</c> when under a Steam library with
    /// <c>appmanifest_2278520.acf</c>, else <c>file:&lt;name&gt;:&lt;size&gt;:&lt;mtime_unix_secs&gt;</c>.</summary>
    internal static string GameBuild(string gameDir)
    {
        try
        {
            var full = Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(full);
            var grand = parent is null ? null : Path.GetDirectoryName(parent);
            if (parent is not null && grand is not null &&
                Path.GetFileName(parent).Equals("common", StringComparison.OrdinalIgnoreCase))
            {
                var acf = Path.Combine(grand, "appmanifest_2278520.acf");
                if (File.Exists(acf))
                {
                    var text = File.ReadAllText(acf);
                    var m = SteamBuildRx.Match(text);
                    if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
                        return "steam:" + m.Groups[1].Value.Trim();
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }

        foreach (var name in new[] { "enshrouded_server.kfc", "enshrouded_server.exe" })
        {
            var path = Path.Combine(gameDir, name);
            if (!File.Exists(path)) continue;
            try
            {
                var info = new FileInfo(path);
                var secs = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds();
                if (secs < 0) secs = 0;
                return $"file:{name}:{info.Length}:{secs}";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return "unknown";
    }

    internal static string ReceiptsDir(string gameDir) => Path.Combine(gameDir, "kiln", "state", "cook-receipts");
    internal static string StateFile(string gameDir) => Path.Combine(gameDir, "kiln", "state", "cooked.json");

    internal sealed record CookReceipt(string FilePath, string Tool, string ModFolder, string Recipe, string? Kiln, string? ToolId,
        IReadOnlyDictionary<string, string> Files);

    internal static List<CookReceipt> ReceiptsOf(string gameDir, string modDir, string? staged = null)
    {
        var outList = new List<CookReceipt>();
        var dir = staged ?? ReceiptsDir(gameDir);
        if (!Directory.Exists(dir) || !PlainPathUnder(gameDir, dir)) return outList;
        string normMod;
        try { normMod = NormalizeFolderKey(modDir); }
        catch { return outList; }
        try
        {
            foreach (var file in Directory.EnumerateFiles(dir, "*.json").Order(StringComparer.Ordinal))
            {
                if (IsLinkOrReparse(file)) continue;
                var info = new FileInfo(file);
                if (info.Length > MaxReceiptBytes) continue;
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(file));
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) continue;
                    if (!root.TryGetProperty("format", out var fmt) || fmt.ValueKind != JsonValueKind.Number || !fmt.TryGetInt32(out var format) || format != 1) continue;
                    var mod = root.TryGetProperty("mod", out var mv) && mv.ValueKind == JsonValueKind.String ? mv.GetString() : null;
                    if (string.IsNullOrEmpty(mod) || !SameFolder(mod, normMod)) continue;
                    var tool = root.TryGetProperty("tool", out var tv) && tv.ValueKind == JsonValueKind.String ? tv.GetString()! : "";
                    var recipe = root.TryGetProperty("recipe", out var rv) && rv.ValueKind == JsonValueKind.String ? rv.GetString()! : "";
                    var kiln = root.TryGetProperty("kiln", out var kv) && kv.ValueKind == JsonValueKind.String ? kv.GetString() : null;
                    var toolId = root.TryGetProperty("tool_id", out var tid) && tid.ValueKind == JsonValueKind.String ? tid.GetString() : null;
                    var files = new Dictionary<string, string>(StringComparer.Ordinal);
                    if (root.TryGetProperty("files", out var fv) && fv.ValueKind == JsonValueKind.Object)
                        foreach (var prop in fv.EnumerateObject())
                            if (prop.Value.ValueKind == JsonValueKind.String)
                                files[prop.Name] = prop.Value.GetString()!;
                    outList.Add(new CookReceipt(file, tool, mod, recipe, kiln, toolId, files));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return outList;
    }

    internal static (int Listed, bool Intact) CheckReceipts(string gameDir, string modDir)
    {
        var listed = 0;
        var intact = true;
        foreach (var r in ReceiptsOf(gameDir, modDir))
        {
            listed += r.Files.Count;
            if (intact) intact = AsMade(modDir, r);
        }
        return (listed, intact);
    }

    internal static bool AsMade(string modDir, CookReceipt receipt)
    {
        foreach (var (rel, want) in receipt.Files)
            if (!IsAsMade(modDir, rel, want)) return false;
        return true;
    }

    internal static bool SafeListed(string rel)
    {
        if (string.IsNullOrEmpty(rel) || rel.StartsWith('/') || rel.Contains('\\') || rel.Contains(':') || rel.Contains('\0')) return false;
        var parts = rel.Split('/');
        if (parts[0] != "cooked") return false;
        return Array.TrueForAll(parts, static p => !string.IsNullOrEmpty(p) && p != "." && p != "..");
    }

    internal static bool IsAsMade(string modDir, string rel, string wantSha256)
    {
        if (!SafeListed(rel)) return false;
        var file = Path.Combine(modDir, "assets", rel.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(file) || !PlainPathUnder(modDir, file)) return false;
        try
        {
            var (have, _) = Sha256File(file);
            return have.Equals(wantSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static bool HasCookedFiles(string modDir)
    {
        var cooked = Path.Combine(modDir, "assets", "cooked");
        if (!Directory.Exists(cooked)) return false;
        return WalkHasAny(cooked, 0);

        static bool WalkHasAny(string dir, int depth)
        {
            if (depth >= 16) return false;
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
                {
                    var attrs = File.GetAttributes(entry);
                    if ((attrs & FileAttributes.ReparsePoint) != 0) return true;
                    if ((attrs & FileAttributes.Directory) != 0)
                    {
                        if (WalkHasAny(entry, depth + 1)) return true;
                    }
                    else return true;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            return false;
        }
    }

    internal static string NormalizeFolderKey(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return OperatingSystem.IsWindows() ? full.ToLowerInvariant() : full;
    }

    private static bool SameFolder(string a, string normalizedB)
    {
        try
        {
            // A native launcher on Linux writes /... . Wine presents the same path under Z:,
            // even when the server's current directory is on a different drive.
            if (OperatingSystem.IsWindows() && normalizedB.StartsWith("z:\\", StringComparison.Ordinal)
                && a.StartsWith('/') && !a.StartsWith("//", StringComparison.Ordinal))
                a = "Z:" + a;
            return NormalizeFolderKey(a) == normalizedB;
        }
        catch { return false; }
    }

    internal sealed class CookedStateDoc
    {
        public int Format { get; set; } = 1;
        public SortedDictionary<string, CookedModRecord> Mods { get; set; } = new(StringComparer.Ordinal);
    }

    internal sealed class CookedModRecord
    {
        public string Identity { get; set; } = "";
        public string GameBuild { get; set; } = "";
        public string At { get; set; } = "";
        public bool Ok { get; set; }
        public bool Files { get; set; }
        public string? Error { get; set; }
        public string? Kiln { get; set; }
        public string? RetryKey { get; set; }
    }

    internal static CookedStateDoc ReadCookedState(string gameDir)
    {
        var file = StateFile(gameDir);
        if (!File.Exists(file) || !PlainPathUnder(gameDir, file)) return new CookedStateDoc();
        try
        {
            using var input = File.OpenRead(file);
            var doc = JsonSerializer.Deserialize<CookedStateDoc>(input, StateJsonOptions);
            if (doc is { Format: 1 })
            {
                doc.Mods ??= new(StringComparer.Ordinal);
                return doc;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new CookedStateDoc();
    }

    internal static void RecordCookedMod(string gameDir, string modId, CookedModRecord record)
    {
        lock (StateLock)
        {
            var file = StateFile(gameDir);
            var dir = Path.GetDirectoryName(file)!;
            if (!PlainPathUnder(gameDir, file))
                throw new IOException($"{file}: refuses writing through a symlink");
            Directory.CreateDirectory(dir);
            // A different server can finish an unrelated mod in the same game folder.
            using var writer = ServerCookPool.PlacesLock.TryAcquireFolder(gameDir)
                ?? throw new IOException("another server is writing the cook state");
            var state = ReadCookedState(gameDir);
            state.Format = 1;
            state.Mods[modId] = record;
            var json = JsonSerializer.Serialize(state, StateJsonOptions) + "\n";
            var tmp = file + ".tmp." + Environment.ProcessId + "." + RandomNumberGenerator.GetHexString(8, lowercase: true);
            try
            {
                File.WriteAllText(tmp, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, file, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }
    }
}
