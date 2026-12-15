// SPDX-License-Identifier: MIT
using System.Text.Json.Serialization;

namespace Kiln;

// Kiln.Ui owns the Installed Mods catalog and manifest reader on both sides. The host may run without it.
internal static class MetadataRefresh
{
    internal static Func<string?, Task<MetadataRefreshResult>>? Read { get; set; }
}

internal sealed record MetadataFailure(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("reason")] string Reason);

internal sealed class MetadataRefreshResult
{
    [JsonPropertyName("changed")] public List<string> Changed { get; } = [];
    [JsonPropertyName("unchanged")] public List<string> Unchanged { get; } = [];
    [JsonPropertyName("failed")] public List<MetadataFailure> Failed { get; } = [];
    [JsonPropertyName("missing")] public List<string> Missing { get; } = [];

    internal bool Ok => Failed.Count == 0 && Missing.Count == 0;
    internal string Summary => $"Installed Mods: {Changed.Count} changed, {Unchanged.Count} unchanged, {Failed.Count} failed, {Missing.Count} missing";
}
