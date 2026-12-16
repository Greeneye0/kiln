// SPDX-License-Identifier: MIT
using System.Runtime.CompilerServices;

namespace Kiln.Host;

// A host-owned view of one staged declared field. The adapter compares the digest of the
// declaration that reached the composer, not a second read of a mod folder. It must revoke
// Current before notifying anyone, including on replacement by an equal value.
internal interface ILibraryNumberSource
{
    ILibraryNumberWatch? Attach(LibraryNumber field, string declaredDigest);
}

internal interface ILibraryNumberWatch
{
    AppliedNumber? Read();
    bool Current(ulong revision);
}

internal sealed record AppliedNumber(ulong Revision, int Value, SemVersion Version, int Minimum, int Maximum,
    int Fallback, string Ops, string Applies, ulong Contributor, bool Accepted, bool Effective);

internal sealed partial class LibraryRuntime
{
    // A registry stage outlives a participant. Keep only cold source identities and host data
    // here. A later reload, disable/enable or client role switch is never a restart.
    private readonly Dictionary<string, FrozenNumber> _numbers = new(StringComparer.Ordinal);
    private bool _frozen;

    // A hosting client stages server registry files in the menu. Its first runtime resolution
    // intentionally omits those packages, so freeze the process selection, not the menu subset.
    internal void FreezeNumbers(IReadOnlyList<ModCandidate> order, Dictionary<string, LibraryDataPack>? packs = null)
    {
        if (_numberSource is null) return;
        lock (_gate)
        {
            if (_frozen) return;
            var selected = packs is { Count: > 0 } ? order.ToDictionary(c => c.Id, StringComparer.Ordinal) : null;
            foreach (var c in order)
            {
                if (c.Manifest?.Libraries is not { Numbers.Count: > 0 } library ||
                    c.LibraryDigest is not { } identity) continue;
                foreach (var (id, spec) in library.Numbers)
                {
                    LibraryDataPack? pack = null;
                    var digest = c.LibraryImage?.Registries.GetValueOrDefault(spec.Registry);
                    if (spec.DataPack is { } owner)
                    {
                        pack = packs?.GetValueOrDefault(id);
                        if (pack is null || selected?.GetValueOrDefault(owner) is not { } source || !pack.Matches(source)) continue;
                        digest = pack.Schema;
                    }
                    if (digest is null) continue;
                    var field = new FrozenNumber(identity, spec, _numberSource.Attach(spec, digest)) { Pack = pack };
                    _numbers.Add(id, field);
                    if (spec.Applies == "restart") field.Apply();
                }
            }
            _frozen = true;
        }
    }

    private void PrepareNumbers(IReadOnlyList<ModCandidate> order, Dictionary<string, Publication> sets)
    {
        if (_numberSource is null) return;
        FreezeNumbers(order);
        foreach (var c in order)
            if (c.Manifest?.Libraries is { Numbers.Count: > 0 } library && sets.TryGetValue(c.Id, out var set) && set.Refusal is null)
                foreach (var (id, spec) in library.Numbers)
                    if (_numbers.TryGetValue(id, out var frozen) && frozen.Identity == c.LibraryDigest && frozen.Spec == spec)
                        set.Numbers.Add(id, frozen);
    }

    private void ApplyNumbers(string phase)
    {
        foreach (var input in _numbers.Values)
            if (input.Spec.Applies == phase && input.Apply() && _owners.Count > 0) Changed();
    }

    internal sealed class FrozenNumber(string identity, LibraryNumber spec, ILibraryNumberWatch? watch)
    {
        internal LibraryDataPack? Pack { get; init; }
        internal readonly string Identity = identity;
        internal readonly LibraryNumber Spec = spec;
        internal AppliedNumber? Applied { get; private set; }
        internal string? Problem { get; private set; } = watch is null ? "field" : spec.Applies;

        internal bool Current(ulong revision) => revision != 0 && watch?.Current(revision) == true;

        internal bool Apply()
        {
            if (watch is null || Applied is { } prior && Current(prior.Revision)) return false;
            var next = watch.Read();
            var problem = next is null || !Current(next.Revision) ? "field"
                : !Spec.Compatible(next.Version) ? "version"
                : next.Minimum != Spec.Minimum || next.Maximum != Spec.Maximum || next.Fallback != Spec.Fallback
                  || next.Ops != Spec.Ops || next.Applies != Spec.Applies || next.Value < Spec.Minimum || next.Value > Spec.Maximum
                    ? "field"
                : Spec.Contributor is not null && (!next.Accepted || next.Contributor == 0 || Spec.Effective && !next.Effective)
                    ? "requiredEdit" : null;
            bool changed = next != Applied || problem != Problem;
            Applied = next;
            Problem = problem;
            return changed;
        }
    }

    // Captured once for the participant. An optional, incompatible or retiring contributor
    // does not prevent other operations loading and cannot be substituted by a same-id edit.
    internal sealed class NumberBinding(FrozenNumber? input, WeakReference<LoadedMod>? contributor, bool fromPack)
    {
        private NumberPass? _cached;
        internal bool Current(AppliedNumber stamp) => input?.Current(stamp.Revision) == true
            && (!fromPack && input.Spec.Contributor is null || contributor is not null && contributor.TryGetTarget(out var mod)
                && (fromPack || mod.Owner == stamp.Contributor) && mod.Loaded && !mod.Disabled && mod.ModContext.Alive && !mod.ModContext.Unloading
                && (mod.Library is null || mod.Library.Ready));

        internal string? Problem
        {
            get
            {
                if (fromPack)
                    return input?.Applied is { } value && input.Problem is null && Current(value) ? null : "dataPack";
                if (input is null) return "restart";
                if (input.Applied is not { } stamp) return input.Problem;
                if (!input.Current(stamp.Revision)) return input.Spec.Applies;
                return input.Problem ?? (Current(stamp) ? null : "requiredEdit");
            }
        }

        internal LibraryStatus Effective => Problem switch
        {
            null => LibraryStatus.Success,
            "now" or "worldLoad" or "restart" => LibraryStatus.Pending,
            _ => LibraryStatus.Unavailable,
        };

        internal NumberPass? Acquire(InputPass? parent)
        {
            if (input?.Applied is not { } stamp || input.Problem is not null || !Current(stamp)) return null;
            if (parent is not null) return new(this, stamp, parent);
            if (!ReferenceEquals(_cached?.Stamp, stamp)) _cached = new(this, stamp, null);
            return _cached;
        }
    }

    // A nested notice, modifier or next-turn callback inherits the whole evidence chain.
    // The normal single-input path reuses one immutable ticket until the revision changes.
    internal abstract class InputPass(InputPass? parent)
    {
        internal readonly int Depth = (parent?.Depth ?? 0) + 1;
        internal bool Current => Valid && (parent?.Current ?? true);
        protected abstract bool Valid { get; }
    }

    internal sealed class NumberPass(NumberBinding binding, AppliedNumber stamp, InputPass? parent) : InputPass(parent)
    {
        internal readonly AppliedNumber Stamp = stamp;
        protected override bool Valid => binding.Current(Stamp);
    }

    private sealed class ProductPass(ILibraryProduct product, InputPass? parent) : InputPass(parent)
    {
        // Only the wrapper is reusable. Each admission, result and continuation
        // still asks the service about the exact applied generation. Never key
        // by a contract name or keep a retired plan alive through the cache.
        private static readonly ConditionalWeakTable<ILibraryProduct, ProductPass> Roots = new();

        internal static ProductPass Acquire(ILibraryProduct product, InputPass? parent) =>
            parent is null ? Roots.GetValue(product, static proof => new(proof, null)) : new(product, parent);

        protected override bool Valid => product.Current;
    }
}
