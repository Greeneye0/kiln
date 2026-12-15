// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Kiln;

// No provider instance or bound right in the plan. Only this closed query shape is
// supported. The host still checks the full generated contract on binding and use.
internal sealed record KindQuery(string Id, string Contract, int Request)
{
    internal static KindQuery Freeze(string label, LibraryCall<int, int> key, int request)
    {
        bool Valid()
        {
            if (key.Contract is not { Length: > 0 and <= 4096 } || key.Id is not { Length: > 0 and <= 193 }) return false;
            var split = key.Id.IndexOf(':');
            if (split < 1 || key.Id.Length - split - 1 > 128 ||
                !Regex.IsMatch(key.Id, @"\A[a-z0-9][a-z0-9._-]{0,63}:[a-z][a-zA-Z0-9]*(\.[a-z][a-zA-Z0-9]*)+\z", RegexOptions.NonBacktracking) ||
                key.Id[..split] is "kiln" or "game" or "native" or "enshrouded" or "permissions" ||
                key.Id.StartsWith("kiln.", StringComparison.Ordinal) || key.Id.StartsWith("native.", StringComparison.Ordinal)) return false;
            using var json = JsonDocument.Parse(key.Contract, new JsonDocumentOptions { MaxDepth = 4 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 10) return false;
            bool Is(string name, string value) => root.TryGetProperty(name, out var field) &&
                field.ValueKind == JsonValueKind.String && field.ValueEquals(value);
            return Is("id", key.Id) && Is("kind", "call") && Is("role", "authority") && Is("scope", "world")
                && Is("thread", "serverTick") && Is("effect", "query")
                && root.TryGetProperty("major", out var major) && major.ValueKind == JsonValueKind.Number &&
                major.TryGetInt32(out int revision) && revision >= 0 &&
                root.TryGetProperty("units", out var units) && units.ValueKind == JsonValueKind.String &&
                Regex.IsMatch(units.GetString()!, @"\A[a-z][a-zA-Z0-9]{0,63}\z", RegexOptions.NonBacktracking) &&
                root.TryGetProperty("input", out var input) && Accepts(input, request)
                && root.TryGetProperty("output", out var output) && Accepts(output, null);
        }
        try { if (Valid()) return new(key.Id, key.Contract, request); }
        catch (JsonException) { }
        throw new BlockError(label, "query", "use a generated authority i32 query and a request within its bounds");
    }

    private static bool Accepts(JsonElement type, int? value)
    {
        if (type.ValueKind == JsonValueKind.String) return type.ValueEquals("i32");
        if (type.ValueKind != JsonValueKind.Object || !type.TryGetProperty("type", out var atom) ||
            atom.ValueKind != JsonValueKind.String || !atom.ValueEquals("i32")) return false;
        int lo = int.MinValue, hi = int.MaxValue, fields = 1;
        bool Limit(string name, ref int bound)
        {
            if (!type.TryGetProperty(name, out var part)) return true;
            fields++;
            return part.ValueKind == JsonValueKind.String &&
                int.TryParse(part.GetString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out bound)
                && part.ValueEquals(bound.ToString(CultureInfo.InvariantCulture));
        }
        return Limit("min", ref lo) && Limit("max", ref hi) && fields == type.EnumerateObject().Count() &&
            lo <= hi && (value is null || value >= lo && value <= hi);
    }
}

public sealed partial class BlockCompileContext
{
    /// <summary>Freeze a typed authority query and an integer request alongside this plan's products.
    /// Compiling never calls the operation. The consumer must import it and bind it during setup.</summary>
    [Experimental("KILNX036"), AnyThread]
    public BlockPlan PlanQuery(string primaryKey, IReadOnlyList<BlockProduct> products, LibraryCall<int, int> query, int request)
    {
        Live();
        return MakePlan(primaryKey, products, KindQuery.Freeze(Label, query, request));
    }
}
