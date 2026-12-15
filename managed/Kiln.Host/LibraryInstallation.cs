// SPDX-License-Identifier: MIT
using System.Reflection;

[assembly: AssemblyMetadata("Kiln.Library.Runtime.v1", Kiln.Host.LibraryManifest.LocalPin)]

namespace Kiln.Host;

// The application config can opt in to an installed binding. It cannot
// supply a version, replace a component or grant any operation.
internal static class LibraryInstallation
{
    internal static LibraryTarget? Installed { get; } = Match(Kiln.Mods.RuntimeApiVersion,
        Read(typeof(LibraryInstallation).Assembly), Read(typeof(Kiln.Mods).Assembly));

    internal static LibraryTarget? Select(HostConfig config) => config.CommunityLibraries ? Installed : null;

    internal static LibraryTarget? Match(string api, string? host, string? projection)
    {
        if (host != LibraryManifest.LocalPin || projection != host ||
            !SemVersion.TryParse(api, out var version) || version.IsPrerelease || version.Release.ToString() != api ||
            version.Major != 0 || version < SemVersion.Parse(LibraryManifest.LocalApi)) return null;
        return new(version, 1, 1) { BindingPin = host };
    }

    private static string? Read(Assembly component)
    {
        var rows = component.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Where(row => row.Key == "Kiln.Library.Runtime.v1").Take(2).ToArray();
        return rows.Length == 1 ? rows[0].Value : null;
    }
}
