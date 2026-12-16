// SPDX-License-Identifier: MIT
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Kiln.Host;

// Only bounded, copied public identifiers and counters reach state, diagnostics or logs.
// No invocation, exception, world identity, package path, symbol, address or function ticket.
internal sealed record LibraryReport(int Format, string Api, string Build, string Owner, string Version,
    string Side, long Generation, bool Truncated, LibraryFact[] Members)
{
    internal const int MaxMembers = 64, MaxOrder = 32, MaxNames = 8, MaxPath = 16;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    internal JsonNode? Json() => JsonSerializer.SerializeToNode(this, Options);
}

internal sealed record LibraryOrderRow(int Position, string Owner, string Version, long Generation, string Member,
    int Priority, string[] Before, string[] After, long Calls, string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int UnmatchedBefore = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int UnmatchedAfter = 0);

internal sealed record LibraryCallRefusal(string Reason, string Caller, int Omitted, string[] Path);

internal sealed record LibraryFact(string Id, string Kind, string Direction, string Stage, string Role, string Scope,
    string Provider, string? ProviderVersion, string? PackageRange, string? ContractRange, string? ContractVersion,
    bool Optional, string[] Chain, long Generation, string Status, string? ConflictField, string? Caller, string ExecutionOwner,
    string? LastResult, long Calls, long Refusals, bool Cycle, bool Truncated, string[] Aliases, LibraryOrderRow[] Order,
    string Remedy, string Summary,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] LibraryCallRefusal? LastCallRefusal)
{
    internal bool Withdrawn { get; init; }
    internal bool PartialFailure { get; init; }
    internal bool Warn => Cycle || LastCallRefusal is not null || PartialFailure ||
        !Withdrawn && Status is not ("Ready" or "Pending");
    internal string LogLine => LastCallRefusal is not { } denied ? Summary :
        $"{Summary} {denied.Reason} from {denied.Caller}. " +
        (denied.Omitted == 0 ? "" : $"{denied.Omitted} earlier calls omitted. ") + string.Join(" > ", denied.Path)
        + ". " + (denied.Reason == nameof(LibraryStatus.Reentrant) ? LibraryReasons.ReentryRemedy : LibraryReasons.DepthRemedy);
}

internal sealed partial class LibraryRuntime
{
    private long _changeGen, _countGen;
    private long _reportedChangeGen, _reportedCountGen;
    private ulong _lastReport;
    private bool _hasLastReport;
    private const int MaxReportMembers = 1024, MaxReportLinks = 2048;

    internal readonly record struct ReportCursor(long ChangeGen, long CountGen);

    private void Changed() => Interlocked.Increment(ref _changeGen);
    private void Counted() => Interlocked.Increment(ref _countGen);

    internal ReportCursor CaptureReportCursor() =>
        new(Volatile.Read(ref _changeGen), Volatile.Read(ref _countGen));

    internal void MarkReported(ReportCursor cursor, ulong? step = null)
    {
        Advance(ref _reportedChangeGen, cursor.ChangeGen);
        Advance(ref _reportedCountGen, cursor.CountGen);
        if (step is { } s)
        {
            Volatile.Write(ref _lastReport, s);
            Volatile.Write(ref _hasLastReport, true);
        }
    }

    private static void Advance(ref long target, long value)
    {
        long current;
        while ((current = Volatile.Read(ref target)) < value)
            if (Interlocked.CompareExchange(ref target, value, current) == current) return;
    }

    // Called only on a depth or recursion refusal. Subscriber entry repeats its parent's
    // active member. Show that hop once, and keep the failed attempt even for self calls.
    private static LibraryCallRefusal CaptureRefusal(Member target, string caller, LibraryStatus status)
    {
        var path = new List<string>(LibraryReport.MaxPath) { target.Declaration.Id };
        int omitted = 0;
        Member? previous = null;
        for (var i = t_count; i > 0; i--)
        {
            var active = (i == t_count ? t_frame : t_stack![i]).Active;
            if (active is null || active == previous) continue;
            previous = active;
            if (path.Count == LibraryReport.MaxPath) omitted++;
            else path.Add(active.Declaration.Id);
        }
        path.Reverse();
        return new(status.ToString(), caller, omitted, path.ToArray());
    }

    // No file or JSON work at dispatch. State changes flush at a safe tick boundary (rate-limited to
    // 32 ticks); counter-only updates flush on the slower 256-tick cadence. Idle ticks never write.
    internal bool NeedsReport(ulong step)
    {
        var hasChange = Volatile.Read(ref _changeGen) != Volatile.Read(ref _reportedChangeGen);
        var hasCount = Volatile.Read(ref _countGen) != Volatile.Read(ref _reportedCountGen);
        if (!hasChange && !hasCount) return false;
        if (!Volatile.Read(ref _hasLastReport)) return true;
        var last = Volatile.Read(ref _lastReport);
        if (step < last) return true;
        var elapsed = step - last;
        if (hasChange) return elapsed >= 32;
        return elapsed >= 256;
    }

    private static string ShortVersion(string value) =>
        value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || ".-+_ ^~*!=|><[](),".Contains(c))
            ? value : "unknown";

    // A consumer may register multiple listeners for the same member. Report
    // surviving delivery and the fault independently of registration order.
    private static Right? ReportBinding(Participant? owner, Member? member, out bool mixed)
    {
        mixed = false;
        if (owner == null || member == null) return null;
        Right? invocation = null;
        Link? active = null, failed = null;
        foreach (var right in owner.Rights)
        {
            if (right.Target != member || right.Removed) continue;
            if (right is not Link link)
            {
                invocation = right;
                continue;
            }
            if (link.Handler == null) failed = link;
            else active = link;
        }
        mixed = failed != null && (active != null || invocation != null);
        return active ?? invocation ?? failed;
    }

    internal static Dictionary<string, LibraryReport> Reports(LibraryRuntime? runtime, List<ModRecord> records,
        string api, string build, ManifestSide side)
    {
        var current = new Dictionary<string, LibraryReport>(StringComparer.Ordinal);
        var providers = records.Where(r => r.Manifest is not null).GroupBy(r => r.Manifest!.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.FirstOrDefault(r => r.Mod is not null) ??
                (g.Skip(1).Any() ? null : g.First()), StringComparer.Ordinal);
        var membersLeft = MaxReportMembers;
        var linksLeft = MaxReportLinks;
        // Only the manager thread changes records. Callback counters and status are under
        // the runtime gate. On an unsupported host there is no callback state to read.
        lock (runtime?._gate ?? current)
        {
            foreach (var record in records)
            {
                if (record.Manifest is not { Libraries: { } declarations } manifest) continue;
                var owner = record.Mod?.Library;
                var facts = new List<LibraryFact>();
                var truncated = false;
                foreach (var declared in declarations.Members.OrderBy(d => d.Id, StringComparer.Ordinal))
                {
                    if (membersLeft == 0 || facts.Count == LibraryReport.MaxMembers) { truncated = true; break; }
                    membersLeft--;
                    var importing = manifest.Id != declared.Owner;
                    var source = importing ? providers.GetValueOrDefault(declared.Owner) : record;
                    var provider = source?.Mod?.Library;
                    var live = provider?.Members.GetValueOrDefault(declared.Id);
                    var found = source?.Manifest?.Libraries?.Provides.GetValueOrDefault(declared.Id);
                    var reach = importing ? manifest.Dependencies.First(d => d.Id == declared.Owner) : null;
                    var actualVersion = source?.Manifest is { } installed ? ShortVersion(installed.Version) : null;
                    var contractVersion = found is null ? null : ShortVersion(found.Version!.Value.ToString());
                    var range = importing ? ShortVersion(declared.Definition.GetProperty("range").GetString()!) : null;
                    var packageRange = reach is null ? null : ShortVersion(reach.RangeText);
                    var actor = ReportBinding(owner, live, out var mixed);
                    var problem = Classify(runtime, record, owner, declared, importing, reach, source, found, live, actor, out var field);
                    if ((importing && source is null && providers.ContainsKey(declared.Owner)) ||
                        (!importing && record.Mod is null && providers.GetValueOrDefault(declared.Owner) != record &&
                            record.State == ModState.Failed))
                    {
                        problem = "Ambiguous";
                        field = "package";
                    }
                    var sameSlot = live?.Grant is { } grant && runtime is not null
                        ? runtime._owners.Values.SelectMany(p => p.Members.Values)
                            .Where(m => m.Grant?.Slot == grant.Slot && m.Provider.Ready).ToArray() : [];
                    var aliases = sameSlot.Select(m => m.Declaration.Id).Order(StringComparer.Ordinal).Take(LibraryReport.MaxNames).ToArray();
                    var limit = Math.Min(linksLeft, LibraryReport.MaxOrder);
                    LibraryOrderRow[] rows = [];
                    var clipped = sameSlot.Length > aliases.Length;
                    if (!importing && live is not null)
                    {
                        // Managed rules use Points order. The observation engine orders the
                        // installed group by descending priority and registration sequence.
                        if (live.Grant is not null)
                        {
                            var observers = sameSlot.SelectMany(m => m.Rights).OfType<Observation>()
                                .Where(o => !o.Removed).OrderByDescending(o => o.Priority).ThenBy(o => o.Sequence).ToArray();
                            rows = observers.Take(limit).Select((r, i) => new LibraryOrderRow(i + 1, r.User.Id,
                                ShortVersion(r.User.Mod.Manifest.Version), r.User.Generation, r.Target.Declaration.Id,
                                r.Priority, [], [], r.Calls, r.DiagnosticState)).ToArray();
                            clipped |= observers.Length > rows.Length;
                        }
                        else
                        {
                            var links = live.Chain;
                            var counts = links.CountBy(l => l.User.Id, StringComparer.Ordinal).ToDictionary(StringComparer.Ordinal);
                            // A request need not point at an admitted listener. Unknown names
                            // are arbitrary strings, so keep their direction and count only.
                            string[] Edges(string owner, IReadOnlyList<string> edges, out int unmatched)
                            {
                                // Points excludes the requesting link, even when an author names itself.
                                bool Matches(string id) => id is not null && counts.GetValueOrDefault(id) > (id == owner ? 1 : 0);
                                var slice = edges.Take(LibraryReport.MaxNames);
                                unmatched = slice.Count(id => !Matches(id));
                                return slice.Where(Matches).Distinct(StringComparer.Ordinal).ToArray();
                            }
                            rows = links.Take(limit).Select((r, i) =>
                            {
                                var before = Edges(r.User.Id, r.Order.Before, out var unmatchedBefore);
                                var after = Edges(r.User.Id, r.Order.After, out var unmatchedAfter);
                                return new LibraryOrderRow(i + 1, r.User.Id, ShortVersion(r.User.Mod.Manifest.Version),
                                    r.User.Generation, declared.Id, r.Order.Priority, before, after, r.Calls,
                                    r.Status.ToString(), unmatchedBefore, unmatchedAfter);
                            }).ToArray();
                            clipped |= links.Length > rows.Length || links.Take(rows.Length).Any(l =>
                                l.Order.Before.Count > LibraryReport.MaxNames || l.Order.After.Count > LibraryReport.MaxNames);
                        }
                        linksLeft -= rows.Length;
                    }
                    var cycle = live?.Cycle == true;
                    string[] chain = importing ? [manifest.Id, declared.Owner] : [manifest.Id];
                    if (field == "requiredEdit" && provider?.Declarations.Numbers.GetValueOrDefault(declared.Id)?.Contributor is { } required)
                        chain = [.. chain, required];
                    else if (field == "dataPack" && provider?.Declarations.Numbers.GetValueOrDefault(declared.Id)?.DataPack is { } pack)
                        chain = [.. chain, pack];
                    else if ((problem is "Failed" or "Unavailable") && field is null &&
                        (!importing || record.BlockedBy == declared.Owner || record.Mod is not null) &&
                        source is { State: ModState.Failed, BlockedBy: not null })
                    {
                        // Reuse only actual rejection edges. A failed direct dependency
                        // can itself depend on another provider. Never parse the log text.
                        var next = source;
                        while (next is { State: ModState.Failed, BlockedBy: { } cause })
                        {
                            if (chain.Length == LibraryReport.MaxPath || chain.Contains(cause, StringComparer.Ordinal)
                                || !Manifest.IdPattern.IsMatch(cause) || cause.EndsWith('\n'))
                            {
                                clipped = true;
                                break;
                            }
                            chain = [.. chain, cause];
                            field = "dependency";
                            next = providers.GetValueOrDefault(cause);
                        }
                    }
                    var removal = owner?.LastRemoval?.GetValueOrDefault(declared.Id);
                    var removed = problem == "Unbound" && provider != null && removal?.Generation == provider.Generation;
                    var withdrawn = removed && removal is { Failed: false };
                    var localBinding = declarations.BindingPin == LibraryManifest.LocalPin;
                    var advice = withdrawn ? "The consumer removed its listener. No action is needed." :
                        removed ? "The removed listener failed. Correct the handler and reload its owner." :
                        problem == "Unavailable" && live?.Failure is { } failure ?
                            $"{failure} stopped this member. Check the provider before reloading. {LibraryReasons.UncertainRemedy}" :
                        Remedy(problem, cycle, field, chain[^1], localBinding);
                    var partialFailure = mixed && problem is ("Ready" or "Pending");
                    if (partialFailure)
                        advice = ("One listener is disabled. " + (problem == "Ready" ? "Another is still active. " : "Another is still registered. ") +
                            "Fix the handler and reload. " + advice).TrimEnd();
                    var direction = importing ? "uses" : "provides";
                    var ownerVersion = ShortVersion(manifest.Version);
                    var wanted = importing ? $" (package {packageRange}, contract {range})" : "";
                    var supply = importing ? $". Found {actualVersion ?? "no provider"}, contract {contractVersion ?? "absent"}" : "";
                    var order = rows.Length == 0 ? "" : $". Order {string.Join(" > ", rows.Select(r => r.Owner))}";
                    if (rows.Any(r => r.UnmatchedBefore != 0 || r.UnmatchedAfter != 0))
                        order += ". Some order requests have no matching listener";
                    var expected = field is null ? "" : $". Check {field}";
                    var path = field == "dependency" ? $". The required path is {string.Join(" > ", chain)}" : "";
                    var summary = $"{manifest.Id} {ownerVersion} {direction} {declared.Id}{wanted}{supply}. " +
                        $"{declared.Role}/world {problem}{expected}{path}{order}. {advice}".TrimEnd();
                    var stage = declared.Definition.TryGetProperty("stage", out var phase) ? phase.GetString()! :
                        declared.Kind == LibraryGameHooks.Kind ? "dispatch" :
                        declared.Kind == "notice" ? "final" : declared.Kind == "call" ? "invoke" : "compose";
                    var executor = removed || actor is Link or Observation ? manifest.Id : declared.Owner;
                    facts.Add(new(declared.Id, declared.Kind, direction, stage, declared.Role, "world", declared.Owner,
                        actualVersion, packageRange, range, contractVersion, declared.Optional,
                        chain, provider?.Generation ?? 0, problem, field,
                        live?.LastCaller, executor, live is { Calls: > 0 } or { Refusals: > 0 } ? live.LastStatus.ToString() : null,
                        live?.Calls ?? 0, live?.Refusals ?? 0, cycle, clipped, aliases, rows, advice, summary, live?.LastCallRefusal)
                        { Withdrawn = withdrawn, PartialFailure = partialFailure });
                }
                current[record.Directory] = new(1, ShortVersion(api), ShortVersion(build), manifest.Id, ShortVersion(manifest.Version),
                    side == ManifestSide.Client ? "client" : "server", owner?.Generation ?? 0, truncated, facts.ToArray());
            }
        }
        return current;
    }

    private static string Classify(LibraryRuntime? runtime, ModRecord record, Participant? owner, LibraryMember declaration,
        bool importing, ManifestDependency? expected, ModRecord? source, LibraryMember? actual, Member? live, Right? actor,
        out string? field)
    {
        field = null;
        if (runtime is null) return "Unsupported";
        if (importing)
        {
            if (source?.Manifest is not { } provider) return "MissingDependency";
            if (!expected!.Range.Satisfies(provider.ParsedVersion)) { field = "package"; return "RangeMismatch"; }
            if (actual is null) { field = "member"; return "ContractMismatch"; }
            if (declaration.Major != actual.Major || !declaration.Range!.Satisfies(actual.Version!.Value))
            { field = "version"; return "RangeMismatch"; }
            if (declaration.Canonical != actual.Canonical)
            { field = declaration.Difference(actual); return "ContractMismatch"; }
        }
        if (record.State is ModState.Failed) return "Failed";
        if (record.Mod is { Disabled: true }) return "Disabled";
        if (owner is null || !owner.Ready) return "Inactive";
        if (live is null || live.Faulted || !live.Provider.Ready) return "Unavailable";
        if (importing && actor is null) return "Unbound";
        if (actor is Link { Handler: null } or Observation { DiagnosticState: nameof(LibrarySubscriptionState.Disabled) }) return "Disabled";
        if (live.Grant is { Ready: false }) return "Unavailable";
        if (live.Number is { } input)
        {
            field = input.Problem;
            if (field is "worldLoad" or "restart" or "now") return "Pending";
            if (field is not null) return "Unavailable";
        }
        var status = actor is Observation observed ? observed.Effective : live.Source?.Effective ?? live.Adapter?.RegistrationStatus;
        if (status is LibraryStatus.Pending) return "Pending";
        if (status is not null and not LibraryStatus.Success) return "Unavailable";
        if (runtime.WorldFor(live.Role).Id is null) return "Pending";
        return "Ready";
    }

    private static string Remedy(string status, bool cycle, string? field, string last, bool localBinding) => status switch
    {
        "Failed" or "Unavailable" when field == "dependency" => $"Check {last} and its version, then reload the dependent mods.",
        "Unavailable" when field == "requiredEdit" => $"Restore the named edit from {last} and check for later overrides.",
        "Unavailable" when field == "dataPack" => $"Restore the verified data pack {last} and restart with its matching registry.",
        "Unavailable" when field is "field" or "version" => "Check the installed registry schema and the staged package. Restart with compatible data.",
        "Pending" when field == "restart" => "Restart with a verified registry and a compatible provider.",
        "Pending" when field == "worldLoad" => "Load the world again to apply the staged registry revision.",
        "Pending" when field == "now" => "Wait for the next authority tick to apply the registry revision.",
        "Unsupported" when localBinding => "Use matching Kiln components. If mods.community_libraries is disabled in kiln.json, turn it on and restart.",
        "Unsupported" => "Use a verified runtime that supports this binding.",
        "MissingDependency" => "Install a compatible provider and reload the integration.",
        "Ambiguous" => "Remove duplicate providers and select one compatible package.",
        "RangeMismatch" => "Choose a compatible package and contract version.",
        "ContractMismatch" => "Update the consumer or choose a compatible provider.",
        "Pending" => "Wait for installation and verified world readiness.",
        "Disabled" => "Correct the failed handler and reload its owner.",
        "Unbound" => "Reload the consumer with its integration enabled.",
        "Inactive" => "Check the selected side and enabled profile.",
        "Failed" or "Unavailable" => "Check the provider, required mappings and dependent packages.",
        _ when cycle => "Order cycle. Using priority and stable ties. Remove a conflicting before or after constraint.",
        _ => "",
    };
}

internal sealed partial class ModManager
{
    // Immutable snapshots can be read by crash reporting while another tick publishes.
    private volatile Dictionary<string, LibraryReport>? _libraryReports;

    private void OnLibraryFault(LoadedMod mod, string id, LibraryStatus status)
    {
        var listener = mod.Manifest.Libraries?.Uses.GetValueOrDefault(id) is
            { Kind: "notice" or "modifier" or "decision" or LibraryGameHooks.Kind };
        var reason = listener ? LibraryReadiness.Describe(status) : LibraryReasons.Text(status);
        Fault(mod, $"library {id}", new InvalidOperationException(reason));
    }

    // A reporting failure must not abandon an already dequeued retirement,
    // skip a disable notification or give a log sink the caller's permissions.
    private void LogLibraryDiagnostic(LogLevel level, string message)
    {
        using var suspended = new LibraryExecution.Suspension();
        try { _host.Log(level, message); }
        catch (Exception) { /* The state report is independent. Do not retry a log sink. */ }
    }

    private void RefreshLibraryReports(ulong? step = null)
    {
        var cursor = _libraries?.CaptureReportCursor();
        var previous = _libraryReports;
        if (previous is null && !_records.Exists(static r => r.Manifest?.Libraries is not null))
        {
            if (cursor is { } empty) _libraries?.MarkReported(empty, step);
            return;
        }
        var next = LibraryRuntime.Reports(_libraries, _records, _apiVersion.ToString(), _options.KilnVersion, _options.Side);
        _libraryReports = next;
        if (cursor is { } captured) _libraries?.MarkReported(captured, step);
        var remaining = 64;
        foreach (var (key, report) in next)
        {
            var prior = previous?.GetValueOrDefault(key);
            foreach (var fact in report.Members.OrderBy(m => !m.Warn))
            {
                var line = fact.LogLine;
                if (prior is not null && prior.Members.Any(p => p.Id == fact.Id && p.LogLine == line)) continue;
                if (remaining-- == 0)
                {
                    LogLibraryDiagnostic(LogLevel.Warn, "libraries: additional changes are listed in mods.json.");
                    return;
                }
                var level = fact.Warn ? LogLevel.Warn : LogLevel.Info;
                LogLibraryDiagnostic(level, "libraries: " + line);
            }
        }
    }
}
