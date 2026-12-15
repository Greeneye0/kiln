// SPDX-License-Identifier: MIT
using System.IO.Compression;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryContributorImageTests : ModsFixture
{
    private static string Local(string name, [CallerFilePath] string path = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(path)!, "../../../mods/samples/Community/Local",
            name, Manifest.FileName));

    [Fact]
    public void AValidLocalContractDoesNotHideAnUnconstructablePackageEntry()
    {
        // Compile through the SDK so the contract pins and platform references
        // are the same ones a portable mod supplies outside the test harness.
        const string assembly = "EntrySelection.dll";
        var folder = Install("EntrySelection", "entries");
        var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(folder, Manifest.FileName)))!;
        var image = File.ReadAllBytes(Path.Combine(folder, assembly));
        LibraryImage Inspect(string? type)
        {
            if (type is null) node.AsObject().Remove("entryType");
            else node["entryType"] = type;
            var package = Manifest.Parse(node.ToJsonString());
            return LibraryImage.Read(package, [assembly], _ => image, _ => throw new InvalidOperationException());
        }

        Assert.NotNull(Inspect("Community.Market"));
        foreach (var type in new[] { "Community.Missing", "Community.Closed", null })
        {
            var error = Assert.Throws<InvalidDataException>(() => Inspect(type));
            Assert.Contains("entryType", error.Message);
            Assert.Contains(assembly, error.Message);
        }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unreadable")]
    [InlineData("renamed")]
    [InlineData("changed")]
    public void OnlyTheNamedEditArchiveIsReopenedAndItsEntryMustMatch(string fault)
    {
        var file = Path.Combine(ModsDir, "rates.kiln");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open())) writer.Write(Local("Rates"));
            if (fault != "missing")
            {
                using var dll = zip.CreateEntry("Rates.dll").Open();
                if (fault == "renamed") dll.Write(File.ReadAllBytes(typeof(Mod).Assembly.Location));
                else dll.Write("broken code"u8);
            }
        }
        var provider = new ModCandidate { Directory = "provider", Manifest = Manifest.Parse(Local("MarketPrices")) };
        var contributor = ModCandidate.Read(file);
        Assert.Null(contributor.Error);
        var hash = contributor.Package!.Hash;
        var checks = new List<string>();
        string? Archive(string id)
        {
            checks.Add(id);
            return fault == "changed" ? new string('0', 64) : hash;
        }
        LibraryImage.VerifyRegistryContributors([contributor], Archive);
        Assert.Empty(checks);
        var failure = Assert.Throws<InvalidDataException>(() =>
            LibraryImage.VerifyRegistryContributors([contributor, provider], Archive));
        Assert.Equal(["rates"], checks);
        Assert.Contains("Rates.dll", failure.Message);
    }

    [Theory]
    [InlineData("single", null, true)]
    [InlineData("single", "Community.Missing", false)]
    [InlineData("ambiguous", null, false)]
    [InlineData("ambiguous", "Community.Second", true)]
    [InlineData("hidden", null, false)]
    [InlineData("hidden", "Community.Rates", true)]
    [InlineData("abstract", null, false)]
    [InlineData("private-ctor", "Community.Rates", false)]
    [InlineData("nested", "Community.Container+Rates", true)]
    [InlineData("nested", null, true)]
    public void ManagedReviewFindsTheEntryThatTheModLoaderCanCreate(string shape, string? entryType, bool valid)
    {
        var builder = new PersistedAssemblyBuilder(new AssemblyName("Rates"), typeof(object).Assembly);
        var module = builder.DefineDynamicModule("Rates");
        var outer = shape == "nested" ? module.DefineType("Community.Container", TypeAttributes.Public) : null;
        var entry = outer?.DefineNestedType("Rates", TypeAttributes.NestedPublic, typeof(Mod)) ??
            module.DefineType("Community.Rates", shape switch
            {
                "hidden" => TypeAttributes.NotPublic,
                "abstract" => TypeAttributes.Public | TypeAttributes.Abstract,
                _ => TypeAttributes.Public
            }, typeof(Mod));
        entry.DefineDefaultConstructor(shape == "private-ctor" ? MethodAttributes.Private : MethodAttributes.Public);
        entry.CreateType();
        outer?.CreateType();
        if (shape == "ambiguous")
        {
            var second = module.DefineType("Community.Second", TypeAttributes.Public, typeof(Mod));
            second.DefineDefaultConstructor(MethodAttributes.Public);
            second.CreateType();
        }
        using var bytes = new MemoryStream();
        builder.Save(bytes);
        var file = Path.Combine(ModsDir, "rates.kiln");
        using (var zip = ZipFile.Open(file, ZipArchiveMode.Create))
        {
            var manifest = System.Text.Json.Nodes.JsonNode.Parse(Local("Rates"))!;
            if (entryType is not null) manifest["entryType"] = entryType;
            using (var writer = new StreamWriter(zip.CreateEntry(Manifest.FileName).Open())) writer.Write(manifest.ToJsonString());
            using var dll = zip.CreateEntry("Rates.dll").Open();
            dll.Write(bytes.ToArray());
        }
        var provider = new ModCandidate { Directory = "provider", Manifest = Manifest.Parse(Local("MarketPrices")) };
        var contributor = ModCandidate.Read(file);
        Assert.Null(contributor.Error);
        void Verify() => LibraryImage.VerifyRegistryContributors([provider, contributor], _ => contributor.Package!.Hash);
        if (valid) Verify();
        else Assert.Contains("Rates.dll", Assert.Throws<InvalidDataException>(Verify).Message);
    }
}
