// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Text;
using Xunit;
using static Kiln.Host.Tests.LibraryVectorTests;

namespace Kiln.Host.Tests;

public sealed class LibraryFunctionMapTests : ModsFixture
{
    internal static string Functions => Fixture("observation/gameFunctions");
    internal static string Fragment => Fixture("observation/sigdb/server");

    internal static LibraryFunctionMap Read(string? functions = null, string? fragment = null, string? manifest = null)
        => LibraryFunctionMap.Read(Manifest.Parse(manifest ?? Fixture("voyager")), path => new MemoryStream(Encoding.UTF8.GetBytes(path switch
        {
            "gameFunctions.json" => functions ?? Functions,
            "sigdb/server.json" => fragment ?? Fragment,
            _ => throw new InvalidOperationException("unexpected mapping read"),
        })));

    [Fact]
    public void ThePrivateDescriptorIsPartOfTheSourceSnapshotButNotThePublicIdentity()
    {
        var map = Read();
        var row = Assert.Single(map.Entries).Value;
        Assert.Equal("voyager:api.depart", row.Id);
        Assert.Equal("voyager/depart", row.Symbol);
        Assert.Equal("sig/voyager/depart", row.Capability);
        Assert.Equal("Departure", row.Display);
        var fallback = Read(Functions.Replace(", \"displayName\": \"Departure\"", ""));
        Assert.Equal(row.Id, Assert.Single(fallback.Entries).Value.Display);
        Assert.NotEqual(map.Digest, fallback.Digest);
        Assert.NotEqual(map.Digest, Read(fragment: Fragment + " ").Digest);
        var renamed = Read(Functions.Replace("voyager/depart", "voyager/leave"),
            Fragment.Replace("voyager/depart", "voyager/leave"),
            Fixture("voyager").Replace("\"mapping\":\"depart\"", "\"mapping\":\"leave\""));
        Assert.Equal(row.Id, Assert.Single(renamed.Entries).Value.Id);
        Assert.NotEqual(map.Digest, renamed.Digest);
    }

    [Theory]
    [InlineData("id", "stableId")]
    [InlineData("advanced", "service")]
    [InlineData("serverTick", "any")]
    [InlineData("observe", "cancel")]
    [InlineData("depart\", \"capability", "other\", \"capability")]
    [InlineData("sig/voyager/depart", "sig/other/depart")]
    [InlineData("rcx", "rdx")]
    [InlineData("u32", "opaquePtr")]
    [InlineData("destination", "different")]
    [InlineData("void", "u32")]
    [InlineData("api.depart", "other.member")]
    [InlineData("\"registrySchema\"", "\"registrySchema\":1,\"registrySchema\"")]
    [InlineData("\"id\"", "\"trusted\":true,\"id\"")]
    [InlineData("\"id\"", "\"order\":{},\"id\"")]
    [InlineData("\"id\"", "\"stableId\":4,\"id\"")]
    [InlineData("\"id\"", "\"address\":5,\"id\"")]
    [InlineData("\"id\"", "\"taps\":[],\"id\"")]
    public void APrivateMappingCannotEscalateOrDrift(string before, string after)
    {
        var broken = Functions.Replace(before, after);
        Assert.NotEqual(Functions, broken);
        Assert.Throws<InvalidDataException>(() => Read(broken));
    }

    [Theory]
    [InlineData("voyager/depart", "other/depart")]
    [InlineData("server", "client")]
    [InlineData("rcx", "rdx")]
    [InlineData("u32", "u64")]
    [InlineData("none", "any")]
    [InlineData("win64", "other")]
    [InlineData("\"stack\": []", "\"stack\": [0]")]
    [InlineData("\"sigs\"", "\"rva\": 1, \"sigs\"")]
    [InlineData("\"sigs\"", "\"sigs\":{}, \"sigs\"")]
    public void AFragmentMustIndependentlyDescribeTheClaim(string before, string after)
    {
        var broken = Fragment.Replace(before, after);
        Assert.NotEqual(Fragment, broken);
        Assert.Throws<InvalidDataException>(() => Read(fragment: broken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheSelectedPackageIsValidatedBeforeAnyAssemblyRead(bool archive)
    {
        var root = WriteManifest("voyager", Fixture("voyager"));
        Directory.CreateDirectory(Path.Combine(root, "sigdb"));
        File.WriteAllText(Path.Combine(root, "gameFunctions.json"), Functions);
        File.WriteAllText(Path.Combine(root, "sigdb", "server.json"), Fragment.Replace("voyager/depart", "other/depart"));
        File.WriteAllBytes(Path.Combine(root, "Voyager.dll"), []);
        if (archive) ZipFile.CreateFromDirectory(root, root + ".kiln");
        Assert.Contains("sigdb/server.json", ModCandidate.Read(archive ? root + ".kiln" : root).Error);
    }

    [Fact]
    public void RejectMalformedOrUnboundedMappingInput()
    {
        Assert.Throws<InvalidDataException>(() => Read("{"));
        Assert.Throws<InvalidDataException>(() => Read(fragment: Fragment + new string(' ', 256 * 1024)));
        Assert.Throws<InvalidDataException>(() => Read(Functions.Replace("Departure", new string('a', 129))));
        Assert.Throws<InvalidDataException>(() => Read(Functions.Replace("Departure", "x\\ny")));
        Assert.Throws<InvalidDataException>(() => Read(manifest: Fixture("voyager").Replace("\"u32\"", "\"i32\"")));
    }
}
