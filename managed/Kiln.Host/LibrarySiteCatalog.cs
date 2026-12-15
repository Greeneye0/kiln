// SPDX-License-Identifier: MIT
using System.Collections.Immutable;

namespace Kiln.Host;

/// <summary>Host-owned, per-image reservations for contributed functions.
/// No offsets, slots, resolver handles or private names cross the mod API.</summary>
internal sealed class LibrarySiteCatalog(LibrarySiteCatalog.IResolver resolver, int capacity, bool syntheticActions = false)
{
    internal interface IResolver
    {
        string Image { get; }
        long Revision { get; }
        Proof? Resolve(Request request);
    }

    // A staged capability belongs to this specific request object. Recreating the same descriptor
    // text for a replacement or the next instance does not transfer evidence.
    internal sealed record Request(string Owner, string Version, long Instance, string Fragment, bool Advanced,
        LibraryFunctionMap.Entry Entry, ImmutableArray<string> Taps, LibraryActionShape? Action = null)
    {
        internal string Id => Entry.Id;
        internal string Label => $"{Id} ({Owner} {Version})";
        internal bool CanResolve => Entry.WeatherTimestamp || Advanced;
    }

    // Abstract half-open extents supplied by a trusted resolver. The fixture uses integer cells.
    internal readonly record struct Extent(uint First, uint Size)
    {
        internal bool Valid => First != 0 && Size != 0 && First <= uint.MaxValue - Size;
        internal bool Overlaps(Extent other) => First < other.First + other.Size && other.First < First + Size;
    }
    internal sealed record Endpoint(string Symbol, string Capability, Extent Span, string Prerequisite);
    internal sealed record Proof(Request Source, long Revision, string Image, Endpoint Entry, ImmutableArray<Endpoint> Taps,
        string Abi = "win64(u32):void", string Side = "server", string Thread = "serverTick",
        string Modes = "observe", string Guard = "checked")
    {
        private volatile bool _held;
        internal void Hold() => _held = true;
        internal bool Held => _held;
        internal bool Supported => Abi == (Source.Entry.WeatherTimestamp ? "weather.sampleAt/now/i64" : "win64(u32):void")
            && Side == "server" && Thread == "serverTick"
            && Modes == "observe" && Guard == "checked" && Taps.IsEmpty;
    }

    // The local capability spelling is used for proof, then discarded for equivalence. The
    // prerequisite is the resolver's normalized physical requirement, independent of publisher.
    private readonly record struct SitePart(Extent Span, string Prerequisite);
    private sealed class Shape(Proof proof)
    {
        private readonly string _abi = proof.Abi, _side = proof.Side, _thread = proof.Thread,
            _modes = proof.Modes, _guard = proof.Guard;
        private readonly SitePart _entry = new(proof.Entry.Span, proof.Entry.Prerequisite);
        private readonly SitePart[] _taps = proof.Taps.OrderBy(t => t.Span.First)
            .Select(t => new SitePart(t.Span, t.Prerequisite)).ToArray();

        internal bool Overlaps(Extent extent) => _entry.Span.Overlaps(extent) || _taps.Any(t => t.Span.Overlaps(extent));
        internal bool Overlaps(Shape other) => Overlaps(other._entry.Span) || other._taps.Any(t => Overlaps(t.Span));
        internal string? Difference(Shape other)
        {
            if (!_taps.AsSpan().SequenceEqual(other._taps)) return "tap set or tap overlap";
            if (_entry.Span != other._entry.Span) return "entry extent";
            if (_abi != other._abi) return "ABI";
            if (_side != other._side) return "side";
            if (_thread != other._thread) return "thread";
            if (_guard != other._guard) return "guard";
            if (_modes != other._modes) return "mode";
            return _entry.Prerequisite != other._entry.Prerequisite ? "capability" : null;
        }
    }

    private sealed class Site(Shape shape, int slot)
    {
        internal readonly Shape Shape = shape;
        internal readonly int Slot = slot;
        internal readonly HashSet<Grant> Aliases = [];
        internal bool Blocked;
        internal int Inside;
    }

    private readonly object _gate = new();
    private readonly string _image = resolver.Image;
    private readonly List<Site> _sites = [];
    private readonly Dictionary<string, Grant> _active = new(StringComparer.Ordinal);
    private readonly Dictionary<Extent, string> _occupied = [];
    private bool SameImage => _image == resolver.Image;
    internal int Used { get { lock (_gate) return _sites.Count; } }
    internal int Capacity => capacity;

    internal sealed class Grant(LibrarySiteCatalog catalog, Proof proof, int slot)
    {
        internal readonly LibrarySiteCatalog Catalog = catalog;
        internal readonly Proof Proof = proof;
        internal readonly int Slot = slot;
        internal Request Request => Proof.Source;
        internal bool Committed, Closed;
        private int _inside;

        private bool Live => Committed && !Closed && !Proof.Held && !Catalog._sites[Slot].Blocked && Catalog.SameImage;
        internal bool Ready { get { lock (Catalog._gate) return Live; } }
        internal bool TryEnter()
        {
            lock (Catalog._gate)
            {
                if (!Live) return false;
                ++_inside;
                ++Catalog._sites[Slot].Inside;
                return true;
            }
        }

        internal void Exit()
        {
            lock (Catalog._gate)
            {
                if (_inside == 0) throw new InvalidOperationException("Unbalanced contributed invocation");
                --_inside;
                --Catalog._sites[Slot].Inside;
            }
        }

        internal void Close()
        {
            lock (Catalog._gate)
            {
                if (Closed) return;
                Closed = true;
                if (Catalog._active.GetValueOrDefault(Request.Id) == this) Catalog._active.Remove(Request.Id);
                Catalog._sites[Slot].Aliases.Remove(this);
                Proof.Hold();
            }
        }
    }

    internal sealed class Batch
    {
        internal readonly SortedDictionary<string, Grant> Accepted = new(StringComparer.Ordinal);
        internal readonly SortedDictionary<string, string> Refused = new(StringComparer.Ordinal);
    }

    private sealed class Group(Shape shape)
    {
        internal readonly Shape Shape = shape;
        internal readonly List<Proof> Claims = [];
        internal string Label => string.Join(", ", Claims.Select(p => p.Source.Label));
        internal Site? Incumbent;
        internal bool Rejected;
    }

    private bool Supported(Proof proof) => proof.Source.Action is { } action
        ? syntheticActions && action.Accepts(proof)
        : !syntheticActions && proof.Supported;

    private bool Valid(Request request, Proof? proof, long revision)
    {
        if (!request.CanResolve || request.Instance <= 0 || string.IsNullOrEmpty(request.Fragment)
            || !request.Id.StartsWith(request.Owner + ":", StringComparison.Ordinal)
            || proof is null || !ReferenceEquals(proof.Source, request) || proof.Held
            || proof.Image != _image || proof.Revision != revision || revision <= 0
            || request.Taps.Length != proof.Taps.Length || proof.Taps.Length > 16) return false;
        if (request.Entry.WeatherTimestamp)
            return request.Action is null && request.Taps.IsEmpty && proof.Supported &&
                request.Entry.Symbol.StartsWith(request.Owner + "/", StringComparison.Ordinal) &&
                request.Entry.Symbol == proof.Entry.Symbol && request.Entry.Units == "sampleTimestamp" &&
                request.Entry.Capability == LibraryFunctionMap.WeatherCapability &&
                proof.Entry.Capability == LibraryFunctionMap.WeatherCapability && proof.Entry.Span.Valid &&
                proof.Entry.Prerequisite == LibraryFunctionMap.WeatherCatalog;
        bool EndpointMatches(Endpoint e, string name) => name.StartsWith(request.Owner + "/", StringComparison.Ordinal)
            && e.Symbol == name && e.Capability == "sig/" + name && e.Span.Valid
            && !string.IsNullOrWhiteSpace(e.Prerequisite);
        if (!EndpointMatches(proof.Entry, request.Entry.Symbol) || proof.Entry.Capability != request.Entry.Capability) return false;
        var names = new HashSet<string>(StringComparer.Ordinal) { request.Entry.Symbol };
        var extents = new List<Extent> { proof.Entry.Span };
        foreach (var name in request.Taps)
        {
            var endpoint = proof.Taps.FirstOrDefault(e => e.Symbol == name);
            if (!names.Add(name) || endpoint is null || !EndpointMatches(endpoint, name)
                || extents.Any(s => s.Overlaps(endpoint.Span))) return false;
            extents.Add(endpoint.Span);
        }
        return true;
    }

    internal Batch Reserve(IReadOnlyCollection<Request> requests)
    {
        var result = new Batch();
        var revision = resolver.Revision;
        var groups = new List<Group>();
        // A detached lookup can be slow. The source must still be current inside the writer lock.
        foreach (var set in requests.GroupBy(r => r.Id).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var request = set.First();
            if (set.Skip(1).Any())
            {
                result.Refused.Add(request.Id, $"Duplicate {request.Id}. Keep one admitted provider.");
                continue;
            }
            var proof = request.CanResolve ? resolver.Resolve(request) : null;
            if (!Valid(request, proof, revision))
            {
                result.Refused.Add(request.Id, request.Entry.WeatherTimestamp
                    ? $"Unavailable: {request.Label} needs weather.sample on a verified dedicated server. Review the running Kiln build and restart."
                    : $"Unavailable: {request.Label} needs independent, current Native mapping evidence. Check the provider and server build.");
                continue;
            }
            var shape = new Shape(proof!);
            var group = groups.Find(g => g.Shape.Difference(shape) is null);
            if (group is null) groups.Add(group = new(shape));
            group.Claims.Add(proof!);
        }
        void Refuse(Group group, string why)
        {
            group.Rejected = true;
            foreach (var proof in group.Claims)
                result.Refused.TryAdd(proof.Source.Id, $"{proof.Source.Label} — {why}");
        }

        lock (_gate)
        {
            foreach (var group in groups)
            {
                if (resolver.Revision != revision || !SameImage || group.Claims.Any(p => p.Held))
                    Refuse(group, "Unavailable: resolution changed. Retry the batch.");
                group.Claims.RemoveAll(claim =>
                {
                    if (!_active.TryGetValue(claim.Source.Id, out var active)) return false;
                    result.Refused[claim.Source.Id] = $"Conflict with active {active.Request.Label}. Retire it before publishing a replacement.";
                    return true;
                });
                if (group.Claims.Count == 0) { group.Rejected = true; continue; }
                foreach (var (where, who) in _occupied)
                    if (group.Shape.Overlaps(where)) Refuse(group, $"Conflict with {who}. Leave the reserved function to its owner.");
                foreach (var site in _sites.Where(s => s.Shape.Overlaps(group.Shape)))
                {
                    if (site.Shape.Difference(group.Shape) is { } difference)
                    {
                        var incumbent = string.Join(", ", site.Aliases.Select(a => a.Request.Label).Order(StringComparer.Ordinal));
                        Refuse(group, incumbent.Length == 0
                            ? $"RestartRequired: pinned {difference} conflict. Restart with compatible mappings."
                            : $"Conflict with active {incumbent} ({difference}). Keep the active provider or update the competing mapping.");
                    }
                    else group.Incumbent = site;
                }
            }

            var eligible = groups.Where(g => !g.Rejected && g.Incumbent is null).ToArray();
            for (var i = 0; i < eligible.Length; ++i)
                for (var j = 0; j < i; ++j)
                {
                    var a = eligible[i];
                    var b = eligible[j];
                    if (!a.Shape.Overlaps(b.Shape)) continue;
                    var why = $"Competing claims {a.Label} and {b.Label} ({a.Shape.Difference(b.Shape)}). Use compatible mappings.";
                    Refuse(a, why);
                    Refuse(b, why);
                }
            if (eligible.Count(g => !g.Rejected) > capacity - _sites.Count)
                foreach (var group in groups.Where(g => !g.Rejected))
                    Refuse(group, $"Permanent function capacity {_sites.Count}/{capacity} cannot fit the batch. Reduce the set and restart.");

            foreach (var group in groups.Where(g => !g.Rejected))
            {
                var site = group.Incumbent;
                if (site is null) _sites.Add(site = new(group.Shape, _sites.Count));
                foreach (var proof in group.Claims)
                    result.Accepted.Add(proof.Source.Id, new(this, proof, site.Slot));
            }
        }
        return result;
    }

    // Check an update while the old grant still serves calls. Never transfer this detached
    // proof to the next instance. Staging resolves its exact selected bytes again after drain.
    internal bool CanReplace(Grant current, Request candidate)
    {
        if (current.Catalog != this || current.Request.Id != candidate.Id ||
            current.Request.Instance == candidate.Instance || !candidate.CanResolve) return false;
        var revision = resolver.Revision;
        var proof = resolver.Resolve(candidate);
        lock (_gate)
        {
            if (revision != resolver.Revision || !SameImage || current.Closed ||
                _active.GetValueOrDefault(candidate.Id) != current || _sites[current.Slot].Blocked ||
                proof == null || !Supported(proof) || !Valid(candidate, proof, revision)) return false;
            return _sites[current.Slot].Shape.Difference(new(proof)) is null;
        }
    }

    internal bool Publish(IReadOnlyCollection<Grant> grants)
    {
        lock (_gate)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var grant in grants)
                if (grant.Catalog != this || grant.Closed || grant.Committed || _sites[grant.Slot].Blocked
                    || !seen.Add(grant.Request.Id) || _active.ContainsKey(grant.Request.Id)
                    || !SameImage || !Supported(grant.Proof) || !Valid(grant.Request, grant.Proof, resolver.Revision)) return false;
            foreach (var grant in grants)
            {
                _active.Add(grant.Request.Id, grant);
                _sites[grant.Slot].Aliases.Add(grant);
                grant.Committed = true;
            }
            return true;
        }
    }

    // Both paths reserve before answering. Retry on a later control tick while an admission
    // drains. A new core result can never race a subscriber into the old physical claim.
    internal bool FindCore(Extent target) => ReserveExisting(target, "Kiln");
    internal bool RefreshCore(Extent target) => ReserveExisting(target, "Kiln");
    internal bool ReserveExisting(Extent target, string publicOwner)
    {
        if (!target.Valid) return false;
        lock (_gate)
        {
            _occupied[target] = publicOwner;
            var drained = true;
            foreach (var site in _sites.Where(s => s.Shape.Overlaps(target)))
            {
                site.Blocked = true;
                foreach (var grant in site.Aliases.ToArray()) grant.Close();
                drained &= site.Inside == 0;
            }
            return drained;
        }
    }
}
