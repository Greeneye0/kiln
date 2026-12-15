// SPDX-License-Identifier: MIT
using System.Reflection;

[assembly: AssemblyMetadata("Kiln.Library.Runtime.v1", Kiln.Host.LibraryManifest.LocalPin)]

namespace Kiln.Host;

// The application config can opt in to an installed binding. It cannot
// supply a version, replace a component or grant any operation.
internal static class LibraryInstallation
{
    internal static LibraryTarget? Installed { get; } = Match(Kiln.Mods.RuntimeApiVersion,
        ReadPin(typeof(LibraryInstallation).Assembly), ReadPin(typeof(Kiln.Mods).Assembly));

    internal static LibraryTarget? Select(HostConfig config) => config.CommunityLibraries ? Installed : null;

    internal static unsafe LibraryTarget? Select(HostConfig config, KilnApi* api, in KilnBuildInfo build) =>
        Select(config) is { } target ? LibraryBlocksService.Attach(target, api, in build) : null;

    internal static unsafe LibraryTarget? SelectForPreflight(HostConfig config, KilnApi* api) =>
        Select(config) is { } target ? LibraryBlocksService.AttachForPreflight(target, api) : null;

    internal static LibraryTarget? Match(string api, string? host, string? projection)
    {
        if (host != LibraryManifest.LocalPin || projection != host ||
            !SemVersion.TryParse(api, out var version) || version.IsPrerelease || version.Release.ToString() != api ||
            version.Major != 0 || version < SemVersion.Parse(LibraryManifest.LocalApi)) return null;
        return new(version, 1, 1) { BindingPin = host };
    }

    internal static string? ReadPin(Assembly component)
    {
        var rows = component.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(row => row.Key == "Kiln.Library.Runtime.v1").Take(2).ToArray();
        return rows.Length == 1 ? rows[0].Value : null;
    }
}
