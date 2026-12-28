// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.ComponentModel;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;

namespace Kiln.Host;

internal enum PythonResolutionStatus
{
    Ok,
    NotFound,
    SpawnForbidden,
    HashMismatch,
    DownloadFailed,
    CookToolsMissing,
}

internal sealed record ResolvedCookTools(
    string Root,
    string? Version,
    string? ToolId,
    string? SoundHelper);

internal sealed record ResolvedPython(
    string Program,
    int Major,
    int Minor,
    string ZstdBackend,
    string Source,
    string? Unpacked = null,
    FileStream? Lease = null) : IDisposable
{
    public void Dispose()
    {
        if (Unpacked is not null)
            try { Directory.Delete(Unpacked, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        Lease?.Dispose();
    }
}

internal sealed record PythonResolution(
    PythonResolutionStatus Status,
    ResolvedCookTools? Tools,
    ResolvedPython? Python,
    string Message);

internal sealed record PinnedPythonSpec(
    string Version,
    string Url,
    string Sha256,
    bool RequireWindowsEmbedEntries = true);

/// <summary>Locates Kiln's cook tools (<c>kiln/cooktools</c> or <c>KILN_REPO</c>) and a verified Python interpreter
/// (&gt;= 3.10 with a zstd decoder): <c>KILN_PYTHON</c> → config <c>python</c> → <c>kiln/python/python.exe</c> →
/// uploaded <c>kiln/cook/python.zip</c> → shipped <c>kiln/cooktools/python.zip</c> → verified cache →
/// <c>PATH</c> → opt-in verified HTTPS download (<c>"download": true</c> only).</summary>
internal static class ServerCookPython
{
    internal static readonly (string Name, string Script, string Verb)[] Tools =
    [
        ("modelcook", "tools/modelcook/modelcook.py", "recipe"),
        ("impact", "tools/impact/impact.py", "cook"),
        ("soundcook", "tools/soundcook/soundcook.py", "recipe"),
        ("animcook", "tools/animcook/animcook.py", "recipe"),
    ];

    private const string ProbeCode =
        "import sys\n" +
        "sys.path.insert(0, sys.argv[1])\n" +
        "from kfc import archive\n" +
        "print('kiln-python', sys.version_info[0], sys.version_info[1], archive.zstd_backend() or '-')";

    private const long MaxDownloadBytes = 32L << 20;
    private const long MaxUnpackedBytes = 128L << 20;
    private const int MaxZipEntries = 512;

    internal static readonly PinnedPythonSpec DefaultPin = new(
        ServerCookConfig.PinnedPythonVersion,
        ServerCookConfig.PinnedPythonUrl,
        ServerCookConfig.PinnedPythonSha256,
        RequireWindowsEmbedEntries: true);

    internal delegate Task DownloadDelegate(string url, string destinationPath, long maxBytes, CancellationToken ct);
    internal delegate ProbeOutcome ProbeDelegate(string program, string toolsRoot, TimeSpan timeout);

    internal sealed record ProbeOutcome(bool Ok, int Major, int Minor, string? Zstd, bool SpawnForbidden, string? Error);

    internal sealed class EnvironmentOverrides
    {
        public string? EnvPython { get; init; }
        public string? EnvRepo { get; init; }
        public string? PathEnv { get; init; }
        public PinnedPythonSpec? Pin { get; init; }
        public DownloadDelegate? Downloader { get; init; }
        public ProbeDelegate? Prober { get; init; }
        public IReadOnlyDictionary<string, string?>? ExtraToolEnv { get; init; }
    }

    internal static ResolvedCookTools? LocateCookTools(string gameDir, string? envRepo = null)
    {
        var shipped = Path.Combine(gameDir, "kiln", "cooktools");
        if (ServerCookHash.PlainPathUnder(gameDir, shipped) && HasTools(shipped)) return DescribeTools(shipped);
        var repo = envRepo ?? Environment.GetEnvironmentVariable("KILN_REPO");
        if (!string.IsNullOrWhiteSpace(repo) && Path.IsPathFullyQualified(repo) && HasTools(repo)) return DescribeTools(repo);
        return null;
    }

    internal static bool HasTools(string root)
    {
        if (!Directory.Exists(root)) return false;
        foreach (var (_, script, _) in Tools)
            if (!File.Exists(Path.Combine(root, script.Replace('/', Path.DirectorySeparatorChar)))) return false;
        return File.Exists(Path.Combine(root, "tools", "kfc", "kfc", "archive.py"));
    }

    private static ResolvedCookTools DescribeTools(string root)
    {
        string? version = null, toolId = null;
        var versionFile = Path.Combine(root, "VERSION");
        if (File.Exists(versionFile))
        {
            try
            {
                var lines = File.ReadAllLines(versionFile);
                if (lines.Length > 0 && !string.IsNullOrWhiteSpace(lines[0])) version = lines[0].Trim();
                if (lines.Length > 1 && lines[1].StartsWith("tool_id=", StringComparison.Ordinal))
                    toolId = lines[1]["tool_id=".Length..].Trim();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        toolId ??= ComputeToolId(root);
        var helperName = OperatingSystem.IsWindows() ? "kiln-soundcook.exe" : "kiln-soundcook";
        var helperPath = Path.Combine(root, "bin", helperName);
        return new ResolvedCookTools(root, version, toolId, File.Exists(helperPath) ? helperPath : null);
    }

    /// <summary>Same length-prefixed SHA-256 fingerprint over the Python cook tools as
    /// <c>crates/kiln-manage/src/cooktools.rs::tool_id</c>.</summary>
    internal static string? ComputeToolId(string root)
    {
        string[] dirs = ["tools/animcook", "tools/impact", "tools/kfc", "tools/modelcook", "tools/soundcook"];
        HashSet<string> skip = ["tests", "lab", "samples", "native", "__pycache__", "node_modules"];
        var files = new List<(string Rel, string Full)>();
        try
        {
            foreach (var relDir in dirs)
            {
                var fullDir = Path.Combine(root, relDir.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(fullDir)) continue;
                Walk(fullDir, relDir);
            }
            files.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Rel, b.Rel));
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            Span<byte> lenBuf = stackalloc byte[8];
            foreach (var (rel, full) in files)
            {
                var nameBytes = Encoding.UTF8.GetBytes(rel);
                BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)nameBytes.Length);
                sha.AppendData(lenBuf);
                sha.AppendData(nameBytes);
                var data = File.ReadAllBytes(full);
                BinaryPrimitives.WriteUInt64LittleEndian(lenBuf, (ulong)data.Length);
                sha.AppendData(lenBuf);
                sha.AppendData(data);
            }
            return Convert.ToHexStringLower(sha.GetHashAndReset())[..16];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }

        void Walk(string dir, string relPrefix)
        {
            foreach (var entry in Directory.EnumerateFileSystemEntries(dir))
            {
                var name = Path.GetFileName(entry);
                if (name.StartsWith('.')) continue;
                var attrs = File.GetAttributes(entry);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                if ((attrs & FileAttributes.Directory) != 0)
                {
                    if (!skip.Contains(name)) Walk(entry, relPrefix + "/" + name);
                }
                else if (!name.EndsWith(".pyc", StringComparison.OrdinalIgnoreCase) && !name.EndsWith(".sh", StringComparison.OrdinalIgnoreCase))
                {
                    files.Add((relPrefix + "/" + name, entry));
                }
            }
        }
    }

    // Hold the sibling file exclusively from before extraction until all tools exit. A simultaneous
    // start may scavenge an interrupted extraction, but never another live server's interpreter.
    private static FileStream Lease(string folder) => new(folder + ".lock", FileMode.OpenOrCreate,
        FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    internal static void CleanInterrupted(string gameDir)
    {
        var parent = Path.Combine(gameDir, "kiln", "cook");
        if (!Directory.Exists(parent) || !ServerCookHash.PlainPathUnder(gameDir, parent)) return;
        try
        {
            foreach (var path in Directory.EnumerateDirectories(parent, ".*"))
            {
                var name = Path.GetFileName(path);
                if (!(name.StartsWith(".python-", StringComparison.Ordinal) || name.StartsWith(".unpack-", StringComparison.Ordinal))
                    || !Guid.TryParseExact(name.AsSpan(8), "N", out _)) continue;
                var folder = Path.Combine(parent, ".python-" + name[8..]);
                if (ServerCookHash.IsLinkOrReparse(path) || ServerCookHash.IsLinkOrReparse(folder + ".lock")) continue;
                try
                {
                    using var unused = Lease(folder);
                    Directory.Delete(path, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static PythonResolution Resolve(
        string gameDir,
        string dataDir,
        ServerCookConfig config,
        Action<LogLevel, string> log,
        EnvironmentOverrides? overrides = null)
    {
        var tools = LocateCookTools(gameDir, overrides?.EnvRepo);
        if (tools is null)
        {
            return new PythonResolution(PythonResolutionStatus.CookToolsMissing, null, null,
                $"no cook tools in {Path.Combine(gameDir, "kiln", "cooktools")} (update Kiln's server pack or runtime)");
        }

        var pin = overrides?.Pin ?? DefaultPin;
        var prober = overrides?.Prober ?? DefaultProbe;
        var downloader = overrides?.Downloader ?? DefaultDownloadAsync;
        var probeTimeout = TimeSpan.FromSeconds(Math.Clamp(config.QuietTimeoutSeconds, 15, 60));

        var candidates = new List<(string Path, string Source, bool Explicit)>();
        var envPy = overrides is not null ? overrides.EnvPython : Environment.GetEnvironmentVariable("KILN_PYTHON");
        if (!string.IsNullOrWhiteSpace(envPy)) candidates.Add((envPy.Trim(), "KILN_PYTHON", true));
        if (!string.IsNullOrWhiteSpace(config.Python)) candidates.Add((config.Python.Trim(), "cook.json python", true));

        var exeName = OperatingSystem.IsWindows() ? "python.exe" : "python3";
        var bundled = Path.Combine(gameDir, "kiln", "python", exeName);
        if (File.Exists(bundled) && ServerCookHash.PlainPathUnder(gameDir, bundled)) candidates.Add((bundled, "kiln/python", false));

        // Cache only the zip outside per-mod data. Each start extracts a private copy from verified bytes.
        var parent = Path.Combine(gameDir, "kiln", "cook");
        var uploaded = Path.Combine(parent, "python.zip");
        var saved = Path.Combine(parent, pin.Sha256 + ".zip");
        var shipped = Path.Combine(gameDir, "kiln", "cooktools", "python.zip");
        PythonResolution Pinned(string zip, string label, bool download)
        {
            var unpacked = Path.Combine(parent, ".python-" + Guid.NewGuid().ToString("N"));
            FileStream? lease = null;
            var keep = false;
            var safePath = false;
            try
            {
                if (!ServerCookHash.PlainPathUnder(gameDir, zip) || !ServerCookHash.PlainPathUnder(gameDir, parent))
                    throw new IOException("the Python archive or work folder crosses a link");
                Directory.CreateDirectory(parent);
                lease = Lease(unpacked);
                safePath = true;
                if (download)
                {
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    downloader(pin.Url, zip, MaxDownloadBytes, limit.Token).GetAwaiter().GetResult();
                }
                var error = VerifyAndUnpackZip(zip, unpacked, pin, log, label);
                if (error is not null)
                    return new(PythonResolutionStatus.HashMismatch, tools, null, error);
                if (download) File.Move(zip, saved, overwrite: true);
                var exe = Path.Combine(unpacked, "python.exe");
                var probe = prober(exe, tools.Root, probeTimeout);
                if (probe.SpawnForbidden)
                    return new(PythonResolutionStatus.SpawnForbidden, tools, null, probe.Error ?? "the host refused to start Python");
                if (!probe.Ok || probe.Major < 3 || (probe.Major == 3 && probe.Minor < 10) || string.IsNullOrEmpty(probe.Zstd))
                    return new(PythonResolutionStatus.DownloadFailed, tools, null, probe.Error ?? "pinned Python could not read game files");
                keep = true;
                return new(PythonResolutionStatus.Ok, tools,
                    new(exe, probe.Major, probe.Minor, probe.Zstd, label, unpacked, lease), $"using Python {pin.Version} from {label}");
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
            {
                return new(PythonResolutionStatus.DownloadFailed, tools, null, $"could not prepare Python {pin.Version}: {e.Message}");
            }
            finally
            {
                if (safePath && download) try { File.Delete(zip); } catch { }
                if (!keep && lease is not null)
                {
                    try { Directory.Delete(unpacked, recursive: true); } catch { }
                    lease.Dispose();
                }
            }
        }

        string? firstProblem = null;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var pathEnv = overrides is not null ? overrides.PathEnv : Environment.GetEnvironmentVariable("PATH");
        PythonResolution? ProbePrograms(IEnumerable<(string Path, string Source, bool Explicit)> programs)
        {
            var probeClock = System.Diagnostics.Stopwatch.StartNew();
            foreach (var (candidate, source, isExplicit) in programs)
            {
                if (probeClock.Elapsed >= probeTimeout) break;
                if (!seen.Add(candidate)) continue;
                if (source != "kiln/python" && !IsSystemInterpreter(candidate, gameDir, dataDir))
                {
                    if (isExplicit) firstProblem ??= $"{source} must name an absolute interpreter outside the game and mod folders";
                    continue;
                }
                if (!File.Exists(candidate))
                {
                    if (isExplicit) firstProblem ??= $"{source} ({candidate}) does not exist";
                    continue;
                }
                var remaining = probeTimeout - probeClock.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                var probe = prober(candidate, tools.Root, remaining);
                if (probe.SpawnForbidden)
                    return new PythonResolution(PythonResolutionStatus.SpawnForbidden, tools, null,
                        probe.Error ?? $"this host forbids starting another program ({candidate})");
                if (!probe.Ok)
                {
                    firstProblem ??= $"{candidate} ({source}) did not answer as Python: {probe.Error ?? "probe failed"}";
                    continue;
                }
                if (probe.Major < 3 || (probe.Major == 3 && probe.Minor < 10))
                {
                    firstProblem ??= $"{candidate} is Python {probe.Major}.{probe.Minor} (need 3.10 or newer)";
                    continue;
                }
                if (string.IsNullOrEmpty(probe.Zstd))
                {
                    firstProblem ??= $"Python {probe.Major}.{probe.Minor} at {candidate} has no zstd decoder (install libzstd/zstandard or use Python 3.14+)";
                    continue;
                }
                return new PythonResolution(PythonResolutionStatus.Ok, tools,
                    new ResolvedPython(candidate, probe.Major, probe.Minor, probe.Zstd, source),
                    $"using Python {probe.Major}.{probe.Minor} ({probe.Zstd}) from {source}");
            }
            return null;
        }

        if (ProbePrograms(candidates) is { } named) return named;
        PythonResolution? failed = null;
        foreach (var (zip, source) in new[] { (uploaded, "kiln/cook/python.zip"), (shipped, "kiln/cooktools/python.zip"), (saved, "cached Python") })
        {
            if (!File.Exists(zip)) continue;
            var result = Pinned(zip, source, false);
            if (result.Status is PythonResolutionStatus.Ok or PythonResolutionStatus.SpawnForbidden) return result;
            failed = result;
            log(LogLevel.Warn, $"cook: {source} could not be used. {result.Message}");
        }
        if (ProbePrograms(FindOnPath(pathEnv).Select(p => (p, "PATH", false))) is { } system) return system;
        if (failed is not null && (!config.Download || failed.Status != PythonResolutionStatus.HashMismatch)) return failed;
        if (config.Download)
            return Pinned(Path.Combine(parent, ".download-" + Guid.NewGuid().ToString("N")), pin.Url, true);

        return new(PythonResolutionStatus.NotFound, tools, null,
            (firstProblem is null ? "" : firstProblem + ". ") +
            $"No Python with zstd. Install the complete server pack or upload python-{pin.Version}-embed-amd64.zip as kiln/cook/python.zip.");
    }

    private static bool IsSystemInterpreter(string path, string game, string data)
    {
        if (!Path.IsPathFullyQualified(path)) return false;
        try
        {
            if (!File.Exists(path)) return false;
            var resolved = new FileInfo(path).ResolveLinkTarget(true)?.FullName ?? Path.GetFullPath(path);
            foreach (var file in new[] { Path.GetFullPath(path), resolved })
            {
                for (var dir = Path.GetDirectoryName(file); dir is not null; dir = Path.GetDirectoryName(dir))
                {
                    if (ServerCookHash.IsLinkOrReparse(dir) ||
                        ServerCookHash.NormalizeFolderKey(dir) == ServerCookHash.NormalizeFolderKey(game) ||
                        ServerCookHash.NormalizeFolderKey(dir) == ServerCookHash.NormalizeFolderKey(data) ||
                        File.Exists(Path.Combine(dir, Manifest.FileName))) return false;
                }
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    internal static string? VerifyAndUnpackZip(string zipPath, string cacheRoot, PinnedPythonSpec pin, Action<LogLevel, string> log, string sourceLabel)
    {
        try
        {
            // The archive we unpack must be the bytes we hashed, even if an FTP upload replaces the file.
            using var input = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var size = input.Length;
            if (size > MaxDownloadBytes)
                return $"{sourceLabel}: archive exceeds {MaxDownloadBytes >> 20} MiB limit ({size} bytes)";
            var bytes = new byte[(int)size];
            input.ReadExactly(bytes);
            var got = ServerCookHash.Sha256Hex(bytes);
            if (!got.Equals(pin.Sha256, StringComparison.OrdinalIgnoreCase))
                return $"{sourceLabel}: sha256 mismatch (got {got}, expected pinned {pin.Sha256}); nothing was unpacked";

            var parent = Path.GetDirectoryName(cacheRoot)!;
            Directory.CreateDirectory(parent);
            var tmpDir = Path.Combine(parent, ".unpack-" + Path.GetFileName(cacheRoot)[8..]);
            try
            {
                Directory.CreateDirectory(tmpDir);
                using (var archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read))
                {
                    if (archive.Entries.Count > MaxZipEntries)
                        return $"{sourceLabel}: zip has too many entries ({archive.Entries.Count})";
                    long totalWritten = 0;
                    var hasExe = false;
                    var hasLicense = false;
                    var hasZstd = false;
                    var hasStdlib = false;
                    var hasPth = false;
                    foreach (var entry in archive.Entries)
                    {
                        var norm = entry.FullName.Replace('\\', '/');
                        if (string.IsNullOrEmpty(norm) || norm.EndsWith('/')) continue;
                        if (norm.StartsWith('/') || norm.Contains(':') || norm.Split('/').Any(static p => p is "" or "." or ".."))
                            return $"{sourceLabel}: unsafe zip path '{entry.FullName}'";
                        if (((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                            return $"{sourceLabel}: symlink entry '{entry.FullName}' refused";
                        var dest = Path.Combine(tmpDir, norm.Replace('/', Path.DirectorySeparatorChar));
                        var destFull = Path.GetFullPath(dest);
                        var tmpFull = Path.GetFullPath(tmpDir) + Path.DirectorySeparatorChar;
                        if (!destFull.StartsWith(tmpFull, StringComparison.OrdinalIgnoreCase))
                            return $"{sourceLabel}: zip entry escapes target folder: '{entry.FullName}'";
                        Directory.CreateDirectory(Path.GetDirectoryName(destFull)!);
                        using var src = entry.Open();
                        using var dst = new FileStream(destFull, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                        var buf = new byte[65536];
                        int n;
                        while ((n = src.Read(buf, 0, buf.Length)) > 0)
                        {
                            totalWritten += n;
                            if (totalWritten > MaxUnpackedBytes)
                                return $"{sourceLabel}: unpacked archive exceeds {MaxUnpackedBytes >> 20} MiB limit";
                            dst.Write(buf, 0, n);
                        }
                        if (norm.Equals("python.exe", StringComparison.OrdinalIgnoreCase)) hasExe = true;
                        else if (norm.Equals("LICENSE.txt", StringComparison.OrdinalIgnoreCase)) hasLicense = true;
                        else if (norm.Equals("_zstd.pyd", StringComparison.OrdinalIgnoreCase)) hasZstd = true;
                        else if (!norm.Contains('/') && norm.StartsWith("python3", StringComparison.OrdinalIgnoreCase) && norm.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) hasStdlib = true;
                        else if (!norm.Contains('/') && norm.StartsWith("python3", StringComparison.OrdinalIgnoreCase) && norm.EndsWith("._pth", StringComparison.OrdinalIgnoreCase)) hasPth = true;
                    }
                    if (!hasExe) return $"{sourceLabel}: archive is missing python.exe";
                    if (pin.RequireWindowsEmbedEntries && (!hasLicense || !hasZstd || !hasStdlib || !hasPth))
                        return $"{sourceLabel}: archive is incomplete (missing LICENSE.txt, _zstd.pyd, python3*.zip or python3*._pth)";
                }
                Directory.Move(tmpDir, cacheRoot);
                log(LogLevel.Info, $"cook: verified and unpacked pinned Python {pin.Version} into {cacheRoot}");
                return null;
            }
            finally
            {
                try { if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return $"{sourceLabel}: could not unpack pinned Python: {e.Message}";
        }
    }

    private static async Task DefaultDownloadAsync(string url, string destinationPath, long maxBytes, CancellationToken ct)
    {
        if (url != ServerCookConfig.PinnedPythonUrl)
            throw new InvalidDataException($"refused non-HTTPS download URL: {url}");
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(30) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Kiln-ServerCook/1.0");
        using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is { } cl && cl > maxBytes)
            throw new InvalidDataException($"download exceeds {maxBytes >> 20} MiB limit ({cl} bytes)");
        await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        var buf = new byte[65536];
        long total = 0;
        int n;
        while ((n = await src.ReadAsync(buf, ct).ConfigureAwait(false)) > 0)
        {
            total += n;
            if (total > maxBytes) throw new InvalidDataException($"download exceeded {maxBytes >> 20} MiB limit");
            await dst.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
        }
    }

    private static IEnumerable<string> FindOnPath(string? pathEnv)
    {
        if (string.IsNullOrWhiteSpace(pathEnv)) yield break;
        string[] names = OperatingSystem.IsWindows() ? ["python3.exe", "python.exe"] : ["python3.14", "python3", "python"];
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = dir.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed)) continue;
            foreach (var name in names)
            {
                var candidate = Path.Combine(trimmed, name);
                if (File.Exists(candidate)) yield return candidate;
            }
        }
    }

    internal static ProbeOutcome DefaultProbe(string program, string toolsRoot, TimeSpan timeout)
    {
        var kfcDir = Path.Combine(toolsRoot, "tools", "kfc");
        var res = ServerCookJobRunner.RunProcess(
            program,
            ["-B", "-I", "-X", "utf8", "-c", ProbeCode, kfcDir],
            workingDirectory: toolsRoot,
            env: null,
            runTimeout: timeout,
            quietTimeout: timeout,
            memoryLimitBytes: 0,
            onLine: null,
            ct: CancellationToken.None);
        if (res.SpawnForbidden)
            return new ProbeOutcome(false, 0, 0, null, true, res.StoppedReason);
        if (!res.Succeeded)
            return new ProbeOutcome(false, 0, 0, null, false, res.StoppedReason ?? res.FirstErrorLine ?? $"exit code {res.ExitCode}");
        return ParseProbeOutput(res.Stdout);
    }

    internal static ProbeOutcome ParseProbeOutput(string stdout)
    {
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].Trim();
            if (!line.StartsWith("kiln-python ", StringComparison.Ordinal)) continue;
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4 && int.TryParse(parts[1], out var major) && int.TryParse(parts[2], out var minor))
            {
                var zstd = parts[3] == "-" ? null : parts[3];
                return new ProbeOutcome(true, major, minor, zstd, false, null);
            }
        }
        return new ProbeOutcome(false, 0, 0, null, false, "unexpected probe output");
    }

    internal static bool IsSpawnForbidden(Win32Exception e)
    {
        // Windows: ERROR_ACCESS_DENIED (5), ERROR_VIRUS_INFECTED (225), ERROR_ELEVATION_REQUIRED (740),
        // ERROR_CANCELLED (1223), ERROR_ACCESS_DISABLED_BY_POLICY (1260), ERROR_CANT_ACCESS_FILE (1920)
        // Linux/macOS: EACCES (13), EPERM (1)
        return OperatingSystem.IsWindows()
            ? e.NativeErrorCode is 5 or 225 or 740 or 1223 or 1260 or 1920
            : e.NativeErrorCode is 1 or 13;
    }
}
