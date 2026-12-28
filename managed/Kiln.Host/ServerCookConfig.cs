// SPDX-License-Identifier: MIT
using System.Text.Json;

namespace Kiln.Host;

/// <summary>Dedicated-server cook settings from <c>kiln/config/cook.json</c> (all keys optional).
/// <para>
/// <see cref="Download"/> defaults to <see langword="false"/>: Kiln's server runtime makes zero outbound network
/// requests at start, so nothing is ever downloaded unless the server owner explicitly sets <c>"download": true</c>
/// (or supplies Python offline via <c>kiln/cook/python.zip</c>, <c>kiln/python/python.exe</c>, <c>KILN_PYTHON</c> or
/// <c>PATH</c>).
/// </para></summary>
internal sealed record ServerCookConfig(
    bool Enabled = true,
    bool Download = false,
    string? Python = null,
    int TimeoutSeconds = ServerCookConfig.DefaultTimeoutSeconds,
    int QuietTimeoutSeconds = ServerCookConfig.DefaultQuietTimeoutSeconds,
    int MemoryLimitMb = 0,
    int MaxJobs = 0,
    bool Unreadable = false)
{
    internal const string FileName = "cook.json";
    // No pool deadline unless requested. A silent tool still has its own watchdog.
    internal const int DefaultTimeoutSeconds = 0;
    internal const int DefaultQuietTimeoutSeconds = 300;
    internal const int MinTimeoutSeconds = 30;
    internal const int MaxTimeoutSeconds = 3600;
    internal const int MinQuietTimeoutSeconds = 15;
    internal const int MaxQuietTimeoutSeconds = 1800;
    internal const int MinMemoryLimitMb = 256;
    internal const int MaxMemoryLimitMb = 65536;
    internal const int MaxJobsCap = 64;

    // Exact same pin as tools/package/fetch-python.sh (verified by ServerCookTests).
    internal const string PinnedPythonVersion = "3.14.10";
    internal const string PinnedPythonUrl = "https://www.python.org/ftp/python/3.14.10/python-3.14.10-embed-amd64.zip";
    internal const string PinnedPythonSha256 = "90905e64a840557d8c1bc4f5b74db3d7ee85e3ffb217611cac1c7813acea4159";

    internal static readonly ServerCookConfig Default = new();

    private static readonly JsonDocumentOptions JsonOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    internal static ServerCookConfig Read(string configDirectory, Action<LogLevel, string> log)
    {
        var path = Path.Combine(configDirectory, FileName);
        if (!File.Exists(path)) return Default;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > 256 * 1024)
            {
                log(LogLevel.Warn, $"cook: {path} is larger than 256 KB; server cooking disabled until corrected");
                return Default with { Enabled = false, Download = false, Unreadable = true };
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path), JsonOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                log(LogLevel.Warn, $"cook: {path} must be a JSON object; server cooking disabled until corrected");
                return Default with { Enabled = false, Download = false, Unreadable = true };
            }
            var root = doc.RootElement;
            bool Bool(string key, bool fallback)
            {
                if (!root.TryGetProperty(key, out var v)) return fallback;
                if (v.ValueKind is JsonValueKind.True or JsonValueKind.False) return v.GetBoolean();
                log(LogLevel.Warn, $"cook: {path}: \"{key}\" must be true or false; keeping {fallback.ToString().ToLowerInvariant()}");
                return fallback;
            }
            int Int(string key, int fallback, int min, int max, bool allowZero = false)
            {
                if (!root.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return fallback;
                if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n))
                {
                    if (allowZero && n <= 0) return 0;
                    return Math.Clamp(n, min, max);
                }
                log(LogLevel.Warn, $"cook: {path}: \"{key}\" must be an integer; keeping {fallback}");
                return fallback;
            }
            string? Str(string key)
            {
                if (!root.TryGetProperty(key, out var v) || v.ValueKind == JsonValueKind.Null) return null;
                if (v.ValueKind == JsonValueKind.String)
                {
                    var s = v.GetString()?.Trim();
                    return string.IsNullOrEmpty(s) ? null : s;
                }
                log(LogLevel.Warn, $"cook: {path}: \"{key}\" must be a string; ignored");
                return null;
            }

            return new ServerCookConfig(
                Enabled: Bool("enabled", true),
                Download: Bool("download", false),
                Python: Str("python"),
                TimeoutSeconds: Int("timeoutSeconds", DefaultTimeoutSeconds, MinTimeoutSeconds, MaxTimeoutSeconds, allowZero: true),
                QuietTimeoutSeconds: Int("quietTimeoutSeconds", DefaultQuietTimeoutSeconds, MinQuietTimeoutSeconds, MaxQuietTimeoutSeconds),
                MemoryLimitMb: Int("memoryLimitMb", 0, MinMemoryLimitMb, MaxMemoryLimitMb, allowZero: true),
                MaxJobs: Int("maxJobs", 0, 1, MaxJobsCap, allowZero: true));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            log(LogLevel.Warn, $"cook: {path} is unreadable ({e.Message}); server cooking disabled until corrected");
            return Default with { Enabled = false, Download = false, Unreadable = true };
        }
    }
}
