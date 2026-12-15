// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

[assembly: System.Reflection.AssemblyMetadata("Kiln.Library.Runtime.v1", "csharp/1/1/0.2.63")]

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
                major.GetRawText() == revision.ToString(CultureInfo.InvariantCulture) &&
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
        return Limit("min", ref lo) && Limit("max", ref hi) && fields > 1 && fields == type.EnumerateObject().Count() &&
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

public static partial class Blocks
{
    /// <summary>Ask the applied block's authority query with its frozen input. Use a binding
    /// made by the block's own consumer in OnLoad. While content waits or replays, wait
    /// for application before trying again. This does not submit, edit or remove blocks.</summary>
    [Experimental("KILNX036"), TickThreadOnly, RequiresCapability("blocks.compile")]
    public static LibraryResult<int> Query(BlockHandle block, LibraryBinding<int, int> binding, LibraryWorld world)
    {
        ArgumentNullException.ThrowIfNull(block);
        if (!KindApply.OnTickThread() || LibraryExecution.InObservation) return new(LibraryStatus.WrongThread);
        if (!LibraryExecution.Verified || ModContext.CurrentMod is not { } caller) return new(LibraryStatus.UnauthorizedOrigin);
        try
        {
            KindCapabilities.Require(KindCapabilities.Compile);
            KindCapabilities.Require(KindCapabilities.Apply);
        }
        catch (KilnUnavailableException) { return new(LibraryStatus.Unavailable); }
        var status = KindApply.AppliedQuery(block, caller, out var query, out var proof);
        // No plan, registry or compilation locks across a provider call.
        return status == LibraryStatus.Success ? binding.QueryProduct(world, query!.Request, proof!) : new(status);
    }
}

internal static partial class KindApply
{
    private const int MaxQueryApplications = 32;

    // A posted continuation may keep this evidence until a later tick. Never make it
    // a root for the block's mod, compiler, serializer, products or service instance.
    private readonly record struct Stamp(WeakReference<KindApplication> Source, ulong Generation);

    // Keep one snapshot of the frozen dependency graph per application. Retaining a
    // proof cannot retain any of the applications. A hit still checks every stamp
    // and capability before handoff, then the host checks it across the callback.
    private static readonly ConditionalWeakTable<KindApplication, ProductProof> QueryProofs = new();

    private static bool QueryCapabilitiesAvailable(string[] primaries, string[] requires)
    {
        try
        {
            KindCapabilities.Require(KindCapabilities.Compile);
            KindCapabilities.Require(KindCapabilities.Apply);
            foreach (var primary in primaries) KindCapabilities.Require(primary);
        }
        catch (KilnUnavailableException) { return false; }
        foreach (var need in requires)
            if (!CapabilityIs(need)) return false;
        return true;
    }

    private sealed class ProductProof(KindQuery query, ulong content, Stamp[] inputs, string[] primaries, string[] requires)
        : ILibraryProduct
    {
        internal bool For(KindQuery operation) => ReferenceEquals(operation, query);

        public bool Matches(ModContext consumer, string id, string contract) =>
            query.Id == id && query.Contract == contract && inputs[0].Source.TryGetTarget(out var app) &&
            ReferenceEquals(app.Plan.Consumer.Token, consumer);

        public bool Current
        {
            get
            {
                if (!OnTickThread() || LibraryExecution.InObservation ||
                    !QueryCapabilitiesAvailable(primaries, requires) || ReadContent() != content) return false;
                lock (Gate)
                    foreach (var stamp in inputs)
                        if (!stamp.Source.TryGetTarget(out var app) || app.Generation != stamp.Generation ||
                            Readiness(app, content) != LibraryStatus.Success) return false;
                return true;
            }
        }
    }

    private static ulong? ReadContent()
    {
        try { return ContentGeneration(); }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or NotSupportedException) { return null; }
    }

    // Called under Gate. Check identity as well as the published snapshot. An old
    // handle may still exist after a reload, even for an identical name and hash.
    private static LibraryStatus Readiness(KindApplication app, ulong? content)
    {
        var plan = app.Plan;
        if (!Apps.TryGetValue((plan.Consumer.Token, plan.Name), out var live) || !ReferenceEquals(app, live)
            || !plan.Consumer.Alive() || plan.Consumer.Token is ModContext { Unloading: true }
            || plan.Kind.Retired || !plan.Kind.Provider.Alive() || plan.Kind.Provider.Token is ModContext { Unloading: true }
            || app.State is BlockApplyState.Refused or BlockApplyState.Removed) return LibraryStatus.StaleGeneration;
        if (app.State != BlockApplyState.Applied || app.Generation == 0 || app.Settling || app.Replay != null ||
            app.ContentGeneration != content) return LibraryStatus.Pending;
        return app.Target.Handles.TryGetValue(plan.Name, out var handle) && ReferenceEquals(handle, app.Handle)
            ? LibraryStatus.Success : LibraryStatus.StaleGeneration;
    }

    internal static LibraryStatus AppliedQuery(BlockHandle block, object consumer, out KindQuery? query, out ILibraryProduct? proof)
    {
        query = null;
        proof = null;
        if (!ByHandle.TryGetValue(block, out var root)) return LibraryStatus.Unavailable;
        if (!ReferenceEquals(consumer, root.Plan.Consumer.Token)) return LibraryStatus.UnauthorizedOrigin;
        if (root.Plan.Query is not { } operation) return LibraryStatus.Unavailable;
        if (QueryProofs.TryGetValue(root, out var warm) && warm.For(operation) && warm.Current)
        {
            query = operation;
            proof = warm;
            return LibraryStatus.Success;
        }
        if (!OnTickThread() || LibraryExecution.InObservation) return LibraryStatus.WrongThread;
        string[] primaries = [KindCapabilities.ApplyRow(root.Plan.Primary.Kind)];
        if (!QueryCapabilitiesAvailable(primaries, [])) return LibraryStatus.Unavailable;
        var content = ReadContent();
        Stamp[] stamps;
        string[] requires;
        lock (Gate)
        {
            List<KindApplication> inputs = [root];
            HashSet<string>? needed = null;
            for (int i = 0; i < inputs.Count; i++)
            {
                var app = inputs[i];
                var state = Readiness(app, content);
                if (state != LibraryStatus.Success) return state;
                foreach (var need in app.Plan.Requires) (needed ??= new(StringComparer.Ordinal)).Add(need);
                foreach (var dependency in app.Plan.Dependencies)
                {
                    if (dependency.Source is not { } source) return LibraryStatus.Unavailable;
                    if (inputs.Contains(source)) continue;
                    if (inputs.Count == MaxQueryApplications) return LibraryStatus.DepthExceeded;
                    inputs.Add(source);
                }
            }
            stamps = inputs.ConvertAll(a => new Stamp(new(a), a.Generation)).ToArray();
            if (inputs.Count > 1)
                primaries = inputs.Select(a => a.Plan.Primary.Kind).Distinct().Select(KindCapabilities.ApplyRow).ToArray();
            requires = needed is null ? [] : [.. needed];
        }
        if (!QueryCapabilitiesAvailable(primaries, requires)) return LibraryStatus.Unavailable;
        var snapshot = new ProductProof(operation, content!.Value, stamps, primaries, requires);
        QueryProofs.AddOrUpdate(root, snapshot);
        query = operation;
        proof = snapshot;
        return LibraryStatus.Success;
    }
}
