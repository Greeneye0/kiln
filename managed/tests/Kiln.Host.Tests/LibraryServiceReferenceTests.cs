// SPDX-License-Identifier: MIT
using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Xunit;

namespace Kiln.Host.Tests;

// A library's own Kiln.Blocks or Kiln.Hooks reference, crossed against the host's verified service. Kiln stamps its
// assemblies with the product version (X.Y.Z.0) and every 0.2.0 build stamped 0.2.0.0.
internal static class LibraryServiceReferences
{
    internal static readonly Version Legacy = new(0, 2, 0, 0);

    // Written independently of LibraryTarget: what a qualified installed host with this service must bind.
    // The exact identity, the legacy 0.2.0.0 on a 1.x service, or an earlier 1.x product reference.
    internal static bool Binds(Version reference, Version service) =>
        reference == service ||
        (service.Major == 1 && service.Revision == 0 && (reference == Legacy ||
            (reference.Major == 1 && reference.Revision == 0 && reference < service)));

    // A later 1.x product reference than the service: the refusal names the host the library needs.
    internal static bool NeedsLaterHost(Version reference, Version service) =>
        reference.Major == 1 && reference.Revision == 0 && !Binds(reference, service) &&
        (service.Major != 1 || reference > service);

    // References around a service: exact, the packed one, legacy, earlier and later 1.x, other 0.x
    // identities, other majors and a non-product revision.
    internal static IReadOnlyList<Version> Around(Version service, Version packed)
    {
        var set = new List<Version>
        {
            service, packed, Legacy, new(0, 2, 0, 1), new(0, 1, 0, 0), new(0, 3, 0, 0), new(1, 0, 0, 0), new(1, 0, 0, 1),
            new(2, 0, 0, 0), new(service.Major, service.Minor, service.Build + 1, 0), new(service.Major, service.Minor + 1, 0, 0),
            new(service.Major + 1, 0, 0, 0), new(service.Major, service.Minor, service.Build, 1),
        };
        if (service.Build > 0) set.Add(new(service.Major, service.Minor, service.Build - 1, 0));
        if (service.Minor > 0) set.Add(new(service.Major, service.Minor - 1, 0, 0));
        return set.Distinct().ToArray();
    }

    // Changes only the four version numbers of one AssemblyRef row, then reads them back with the loader's reader.
    internal static byte[] Rewrite(byte[] image, string assembly, Version version)
    {
        var copy = (byte[])image.Clone();
        using (var pe = new PEReader(new MemoryStream(image, writable: false)))
        {
            var metadata = pe.GetMetadataReader();
            var handle = Assert.Single(metadata.AssemblyReferences,
                h => metadata.StringComparer.Equals(metadata.GetAssemblyReference(h).Name, assembly));
            var at = pe.PEHeaders.MetadataStartOffset + metadata.GetTableMetadataOffset(TableIndex.AssemblyRef) +
                (MetadataTokens.GetRowNumber(handle) - 1) * metadata.GetTableRowSize(TableIndex.AssemblyRef);
            foreach (var part in new[] { version.Major, version.Minor, version.Build, version.Revision })
            {
                BinaryPrimitives.WriteUInt16LittleEndian(copy.AsSpan(at, 2), checked((ushort)part));
                at += 2;
            }
        }
        using var check = new PEReader(new MemoryStream(copy, writable: false));
        var reader = check.GetMetadataReader();
        Assert.Equal(version, reader.AssemblyReferences.Select(reader.GetAssemblyReference)
            .Single(r => reader.StringComparer.Equals(r.Name, assembly)).Version);
        return copy;
    }

    // Copies a real archive entry by entry, rewriting the entry assembly's reference to the service.
    internal static void Repack(string source, string destination, string entryAssembly, string assembly, Version version)
    {
        var rewritten = 0;
        using (var input = ZipFile.OpenRead(source))
        using (var output = ZipFile.Open(destination, ZipArchiveMode.Create))
        {
            foreach (var entry in input.Entries)
            {
                using var buffer = new MemoryStream();
                using (var src = entry.Open()) src.CopyTo(buffer);
                var bytes = buffer.ToArray();
                if (string.Equals(entry.FullName, entryAssembly, StringComparison.OrdinalIgnoreCase))
                {
                    bytes = Rewrite(bytes, assembly, version);
                    rewritten++;
                }
                using var dst = output.CreateEntry(entry.FullName).Open();
                dst.Write(bytes);
            }
        }
        Assert.Equal(1, rewritten);
    }

    // Optional evidence from a cross-version rehearsal: the packed reference and the host service it must meet.
    internal static void Expect(string kind, Version packed, Version service)
    {
        if (Environment.GetEnvironmentVariable($"KILN_EXPECT_{kind}_REFERENCE") is { Length: > 0 } reference)
            Assert.Equal(Version.Parse(reference), packed);
        if (Environment.GetEnvironmentVariable($"KILN_EXPECT_{kind}_SERVICE") is { Length: > 0 } host)
            Assert.Equal(Version.Parse(host), service);
    }
}

public sealed class LibraryServiceReferenceTests
{
    private const string Pin = LibraryManifest.LocalPin;
    private static LibraryTarget Installed(string api) => LibraryInstallation.Match(api, Pin, Pin)!;

    [Theory]
    // A library compiled against an earlier 1.x release on an equal or newer verified 1.x service.
    // The mod API of the target can lag the product: product and API patch versions are independent.
    [InlineData("1.0.0.0", "1.0.1.0", "1.0.0", true)]
    [InlineData("1.0.0.0", "1.0.1.0", "1.0.1", true)]
    [InlineData("1.0.0.0", "1.1.0.0", "1.0.0", true)]
    [InlineData("1.0.0.0", "1.1.0.0", "1.1.0", true)]
    [InlineData("1.0.1.0", "1.1.0.0", "1.0.0", true)]
    [InlineData("1.0.9.0", "1.1.0.0", "1.1.0", true)]
    [InlineData("1.0.0.0", "1.0.0.0", "1.0.0", true)]
    [InlineData("1.1.0.0", "1.1.0.0", "1.0.0", true)]
    // The legacy 0.x identity, on any verified 1.x service.
    [InlineData("0.2.0.0", "1.0.0.0", "1.0.0", true)]
    [InlineData("0.2.0.0", "1.0.1.0", "1.0.0", true)]
    [InlineData("0.2.0.0", "1.1.0.0", "1.1.0", true)]
    // A future service requested on an older host, by patch, minor or revision.
    [InlineData("1.0.1.0", "1.0.0.0", "1.0.0", false)]
    [InlineData("1.1.0.0", "1.0.0.0", "1.0.0", false)]
    [InlineData("1.1.0.0", "1.0.9.0", "1.0.0", false)]
    [InlineData("1.1.0.0", "1.0.1.0", "1.0.1", false)]
    [InlineData("1.0.0.1", "1.0.0.0", "1.0.0", false)]
    // Other majors in either direction, and a 1.x reference on a 0.x host.
    [InlineData("2.0.0.0", "1.1.0.0", "1.1.0", false)]
    [InlineData("0.2.0.0", "2.0.0.0", "1.0.0", false)]
    [InlineData("1.0.0.0", "2.0.0.0", "1.0.0", false)]
    [InlineData("1.0.0.0", "0.2.0.0", "0.2.69", false)]
    [InlineData("1.0.0.0", "0.2.0.0", "0.2.63", false)]
    // Other 0.x identities across the boundary.
    [InlineData("0.2.0.1", "1.0.0.0", "1.0.0", false)]
    [InlineData("0.1.0.0", "1.0.1.0", "1.0.0", false)]
    [InlineData("0.3.0.0", "1.0.1.0", "1.0.0", false)]
    [InlineData("0.9.0.0", "1.0.0.0", "1.0.0", false)]
    [InlineData("0.0.0.0", "1.0.0.0", "1.0.0", false)]
    // A 0.x host keeps the exact identity only.
    [InlineData("0.2.0.0", "0.2.0.0", "0.2.69", true)]
    [InlineData("0.2.0.1", "0.2.0.0", "0.2.69", false)]
    [InlineData("0.1.0.0", "0.2.0.0", "0.2.69", false)]
    // Version data Kiln never stamps: a revision, or an incomplete number on either side.
    [InlineData("1.0.0.1", "1.0.1.0", "1.0.0", false)]
    [InlineData("1.0.0.0", "1.0.1.1", "1.0.0", false)]
    [InlineData("1.0", "1.0.1.0", "1.0.0", false)]
    [InlineData("1.0.0", "1.0.1.0", "1.0.0", false)]
    [InlineData("1.0.0.0", "1.0.1", "1.0.0", false)]
    [InlineData("1.0", "1.0", "1.0.0", false)]
    [InlineData("0.2", "0.2", "0.2.69", false)]
    public void AnEarlierOrEqualVerified1xReferenceBindsAndNothingElseCrosses(string requested, string service, string api, bool binds)
    {
        var target = Installed(api);
        Assert.Equal(binds, LibraryTarget.ServiceReferenceMatches(Version.Parse(requested), Version.Parse(service), target));
        if (Version.Parse(requested) is { Build: >= 0, Revision: >= 0 } r && Version.Parse(service) is { Build: >= 0, Revision: >= 0 } s)
            Assert.Equal(binds, LibraryServiceReferences.Binds(r, s));
    }

    [Fact]
    public void ACrossedReferenceNeedsTheQualifiedTargetEvidence()
    {
        var earlier = new Version(1, 0, 0, 0);
        var service = new Version(1, 1, 0, 0);
        var target = Installed("1.0.0");
        Assert.True(LibraryTarget.ServiceReferenceMatches(earlier, service, target));
        Assert.True(LibraryTarget.ServiceReferenceMatches(LibraryServiceReferences.Legacy, service, target));
        var unqualified = new LibraryTarget?[]
        {
            null,
            target with { BindingPin = null },
            target with { BindingPin = "csharp/1/1/1.0.0" },
            target with { Format = 2 },
            target with { Binding = 2 },
            target with { Api = SemVersion.Parse("1.1.0-rc.1") },
            target with { Api = SemVersion.Parse("1.1.0+build.7") },
            target with { Api = SemVersion.Parse("2.0.0") },
            target with { Api = SemVersion.Parse("0.2.69") },
            LibraryTarget.Fixture,
            LibraryTarget.Fixture with { Api = SemVersion.Parse("1.0.0") },
        };
        foreach (var other in unqualified)
        {
            Assert.False(LibraryTarget.ServiceReferenceMatches(earlier, service, other), other?.ToString() ?? "no target");
            Assert.False(LibraryTarget.ServiceReferenceMatches(LibraryServiceReferences.Legacy, service, other), other?.ToString() ?? "no target");
        }
        // No service, no binding, on any target.
        Assert.False(LibraryTarget.ServiceReferenceMatches(earlier, null, target));
        Assert.False(LibraryTarget.ServiceReferenceMatches(LibraryServiceReferences.Legacy, null, target));
        // The exact identity stays as it was on every build. The target, format and binding are the
        // resolver's and loader's own checks, and the service still has to be the verified host assembly.
        Assert.True(LibraryTarget.ServiceReferenceMatches(LibraryServiceReferences.Legacy, LibraryServiceReferences.Legacy, LibraryTarget.Fixture));
        Assert.True(LibraryTarget.ServiceReferenceMatches(service, service, target));
    }

    [Fact]
    public void ARefusedLaterReferenceNamesTheHostTheLibraryNeeds()
    {
        var target = LibraryInstallation.Installed! with { BlockService = LibraryBlocksService.ResolveInstalled() };
        var blocks = target.BlockService!.GetName().Version!;
        var hooks = target.HooksService!.GetName().Version!;
        Assert.Equal(blocks, hooks);
        // A library compiled with a later 1.x release than this host, whatever its apiVersion floor.
        var later = blocks.Major == 1 ? new Version(1, blocks.Minor + 1, 0, 0) : new Version(1, 0, 0, 0);
        var release = later.ToString(3);
        foreach (var (refusal, service, use) in new[]
        {
            (LibraryTarget.BlockRefusal(later, target), "Kiln.Blocks", "product queries"),
            (LibraryTarget.HooksRefusal(later, target), "Kiln.Hooks", "game function adapters"),
        })
        {
            Assert.NotNull(refusal);
            Assert.StartsWith($"Unavailable: {service} {later} {use} require the matching host service.", refusal);
            Assert.Contains($"compiled with Kiln {release}", refusal);
            Assert.Contains($"needs a verified Kiln {release} or later 1.x host", refusal);
            Assert.Contains("even when its apiVersion is 0.2.63 or 0.2.64", refusal);
            Assert.Contains($"This host provides {service} {blocks}.", refusal);
        }
        // The exact identity binds. Other refusals keep their established text.
        Assert.Null(LibraryTarget.BlockRefusal(blocks, target));
        Assert.Null(LibraryTarget.HooksRefusal(hooks, target));
        foreach (var other in new[] { new Version(0, 2, 0, 1), new Version(2, 0, 0, 0), new Version(0, 3, 0, 0) })
        {
            Assert.Equal($"Unavailable: Kiln.Blocks {other} product queries require the matching host service. Use a qualified target and restart.",
                LibraryTarget.BlockRefusal(other, target));
            Assert.Equal($"Unavailable: Kiln.Hooks {other} game function adapters require the matching host service. Use a qualified target and restart.",
                LibraryTarget.HooksRefusal(other, target));
        }
        // Without a verified service there is nothing to compare: the established text.
        var bare = target with { BlockService = null, HooksService = null };
        Assert.Equal($"Unavailable: Kiln.Blocks {later} product queries require the matching host service. Use a qualified target and restart.",
            LibraryTarget.BlockRefusal(later, bare));
        Assert.Equal($"Unavailable: Kiln.Hooks {later} game function adapters require the matching host service. Use a qualified target and restart.",
            LibraryTarget.HooksRefusal(later, bare));
    }

    [Fact]
    public void TheRewrittenReferenceIsTheOnlyChange()
    {
        // A built library entry with a service reference: the fixture provider references this host's Kiln.Hooks.
        var dll = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "samples.txt"))
            .Single(l => Path.GetFileNameWithoutExtension(l) == "OrchardEngine");
        var image = File.ReadAllBytes(dll);
        var target = new Version(1, 2, 3, 0);
        var rewritten = LibraryServiceReferences.Rewrite(image, "Kiln.Hooks", target);
        Assert.Equal(image.Length, rewritten.Length);
        var changed = Enumerable.Range(0, image.Length).Where(i => image[i] != rewritten[i]).ToArray();
        Assert.InRange(changed.Length, 1, 8);
        Assert.True(changed[^1] - changed[0] < 8);
    }
}
