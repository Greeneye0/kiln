// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class LibraryComponentTests
{
    private static PersistedAssemblyBuilder Component(string name, Version version, string product)
    {
        var component = new PersistedAssemblyBuilder(new AssemblyName(name) { Version = version }, typeof(object).Assembly);
        component.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyMetadataAttribute).GetConstructor([typeof(string), typeof(string)])!,
            ["Kiln.Library.Runtime.v1", LibraryManifest.LocalPin]));
        component.SetCustomAttribute(new CustomAttributeBuilder(
            typeof(AssemblyInformationalVersionAttribute).GetConstructor([typeof(string)])!, [product]));
        return component;
    }

    [Theory]
    [InlineData("1.0.1+revision", true)]
    [InlineData("1.0.1-beta.1", false)]
    [InlineData("1.0.2", false)]
    [InlineData("1.0", false)]
    [InlineData("1.0.1", false, 1)]
    public void ProductComponentsMustMatchEachOtherWhileTheModApiCanLag(string apiProduct, bool matches, int revision = 0)
    {
        var context = new AssemblyLoadContext("library-product", isCollectible: true);
        Assembly Load(string name, string product)
        {
            var component = Component(name, new Version(1, 0, 1, revision), product);
            component.DefineDynamicModule(name).DefineType(name + ".Stub", TypeAttributes.Public).CreateType();
            using var image = new MemoryStream();
            component.Save(image);
            image.Position = 0;
            return context.LoadFromStream(image);
        }
        try
        {
            var host = Load("Kiln.Host", "1.0.1");
            var api = Load("Kiln.Api", apiProduct);
            var target = LibraryInstallation.MatchComponents("1.0.0", host, api);
            Assert.Equal(matches, target is not null);
            if (matches) Assert.Equal("1.0.0", target!.Api.ToString());
            Assert.Null(LibraryInstallation.MatchComponents("1.0.0", api, host));
            Assert.Null(LibraryInstallation.MatchComponents("0.2.69", host, api));
            // A release and its release candidate have the same AssemblyVersion. The service
            // product still has to match the host, including for an exact AssemblyRef.
            foreach (var name in new[] { "Kiln.Blocks", "Kiln.Hooks" })
                Assert.Equal(matches, LibraryTarget.SameProduct(host, Load(name, apiProduct)));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void MatchingPinsCannotQualifyANewerApiAssemblyBesideAnOlderHost()
    {
        // Load another copy of this host with a minimal, later Kiln.Api in its own context.
        // Both assemblies attest binding 1. A later projection can satisfy the CLR reference
        // but must not be used to infer a compatible installed library target.
        var host = typeof(LibraryInstallation).Assembly;
        var version = host.GetName().Version!;
        var later = version.Major == 1 ? new Version(1, version.Minor + 1, 0, 0) : new Version(1, 0, 0, 0);
        var api = Component("Kiln.Api", later, later.ToString(3));
        var mods = api.DefineDynamicModule("Kiln.Api").DefineType("Kiln.Mods", TypeAttributes.Public);
        var getter = mods.DefineMethod("get_RuntimeApiVersion", MethodAttributes.Public | MethodAttributes.Static |
            MethodAttributes.SpecialName, typeof(string), Type.EmptyTypes).GetILGenerator();
        getter.Emit(OpCodes.Ldstr, "1.0.0");
        getter.Emit(OpCodes.Ret);
        mods.CreateType();
        using var image = new MemoryStream();
        api.Save(image);
        image.Position = 0;
        var context = new AssemblyLoadContext("library-component-mismatch", isCollectible: true);
        try
        {
            var projection = context.LoadFromStream(image);
            Assert.Equal(LibraryManifest.LocalPin, LibraryInstallation.ReadPin(projection));
            var loader = context.LoadFromAssemblyPath(host.Location);
            var installed = loader.GetType(typeof(LibraryInstallation).FullName!, throwOnError: true)!
                .GetProperty("Installed", BindingFlags.NonPublic | BindingFlags.Static)!;
            Assert.Null(installed.GetValue(null));
        }
        finally { context.Unload(); }
    }
}
